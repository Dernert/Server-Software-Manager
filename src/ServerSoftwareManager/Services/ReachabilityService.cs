using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Prüft parallel Ping und die Verwaltungsports 5985/5986 (WinRM), 135 (RPC), 445 (SMB).</summary>
public sealed class ReachabilityService
{
    /// <summary>Name lookup has its own budget so a slow DNS under load does not eat the probe timeout (F-26).</summary>
    internal const int DnsTimeoutMs = 5000;
    /// <summary>Second pass after a bulk run: few servers at once, double timeout (F-26).</summary>
    internal const int RetryParallel = 4;

    public async Task CheckAllAsync(IReadOnlyList<ServerInfo> servers, AppSettings settings,
        IProgress<int>? progress, CancellationToken ct)
    {
        var done = 0;
        try
        {
            await RunAsync(servers, settings.MaxParallel, settings.TimeoutMs, ct,
                () => progress?.Report(Interlocked.Increment(ref done)));

            // F-26: under bulk load single probes can time out although the server answers when checked alone.
            // Check the weak results once more with low parallelism; a single check has no second pass.
            var retry = RetryTargets(servers);
            if (retry.Count > 0)
            {
                // The bar steps back by the retried servers and fills again (review F-26).
                done = servers.Count - retry.Count;
                progress?.Report(done);
                await RunAsync(retry, RetryParallel, settings.TimeoutMs * 2, ct,
                    () => progress?.Report(Interlocked.Increment(ref done)), secondPass: true);
            }
        }
        finally
        {
            // Bei Abbruch: nichts darf auf "prüfe …" hängen bleiben.
            foreach (var s in servers)
                if (s.Status == ServerStatus.Checking) s.Status = ServerStatus.Unknown;
        }
    }

    /// <summary>Servers for the second pass: only after a bulk run, only results that are neither WinRM nor RPC/SMB.</summary>
    internal static List<ServerInfo> RetryTargets(IReadOnlyList<ServerInfo> servers) =>
        servers.Count < 2 ? new List<ServerInfo>()
            : servers.Where(s => s.Status is ServerStatus.Limited or ServerStatus.Offline).ToList();

    /// <summary>Rank of a check result; the second pass never replaces a result with a worse one.</summary>
    internal static int Rank(ServerStatus s) => s switch
    {
        ServerStatus.WinRm => 3,
        ServerStatus.RpcSmb => 2,
        ServerStatus.Limited => 1,
        _ => 0,
    };

    private static Task RunAsync(IReadOnlyList<ServerInfo> servers, int parallel, int timeoutMs, CancellationToken ct, Action? onDone, bool secondPass = false)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct };
        return Parallel.ForEachAsync(servers, options, async (srv, token) =>
        {
            await CheckAsync(srv, timeoutMs, secondPass, token);
            onDone?.Invoke();
        });
    }

    /// <summary>At most this many resolved addresses are probed per server (review F-26).</summary>
    internal const int MaxAddresses = 3;

    private sealed record Probe(bool Ping, bool WinRmHttp, bool WinRmHttps, bool Rpc, bool Smb)
    {
        public ServerStatus Status => (WinRmHttp || WinRmHttps) ? ServerStatus.WinRm
            : (Rpc && Smb) ? ServerStatus.RpcSmb
            : (Ping || Rpc || Smb) ? ServerStatus.Limited
            : ServerStatus.Offline;
    }

    private static async Task CheckAsync(ServerInfo srv, int timeoutMs, bool secondPass, CancellationToken ct)
    {
        var previous = srv.Status;
        srv.Status = ServerStatus.Checking;
        var host = srv.HostName;

        // F-26: resolve once; the probes then use the addresses. No address: probe by name as before.
        var candidates = await ResolveAsync(host, ct);
        if (ct.IsCancellationRequested)
        {
            srv.Status = previous;
            return;
        }

        // IPv4 first; a further address is tried only while the result is weak (review F-26).
        Probe? best = null;
        foreach (var ip in candidates.Count == 0 ? new IPAddress?[] { null } : candidates.Select(a => (IPAddress?)a))
        {
            var p = await ProbeAsync(host, ip, timeoutMs, ct);
            if (ct.IsCancellationRequested) break;
            if (best == null || Rank(p.Status) > Rank(best.Status)) best = p;
            if (Rank(best.Status) >= Rank(ServerStatus.RpcSmb)) break;
        }

        // Abbruch: abgebrochene Ports wären "zu" – alten Stand behalten statt fälschlich offline.
        if (ct.IsCancellationRequested || best == null)
        {
            srv.Status = previous;
            return;
        }

        // Second pass: keep the first-pass result if this one is worse.
        if (secondPass && Rank(best.Status) < Rank(previous))
        {
            srv.Status = previous;
            return;
        }

        srv.Ping = best.Ping;
        srv.WinRmHttp = best.WinRmHttp;
        srv.WinRmHttps = best.WinRmHttps;
        srv.Rpc = best.Rpc;
        srv.Smb = best.Smb;
        srv.LastChecked = DateTime.Now;
        srv.Status = best.Status;
    }

    private static async Task<Probe> ProbeAsync(string host, IPAddress? ip, int timeoutMs, CancellationToken ct)
    {
        var ping = PingAsync(host, ip, timeoutMs, ct);
        var winrm = TcpOpenAsync(host, ip, 5985, timeoutMs, ct);
        var winrms = TcpOpenAsync(host, ip, 5986, timeoutMs, ct);
        var rpc = TcpOpenAsync(host, ip, 135, timeoutMs, ct);
        var smb = TcpOpenAsync(host, ip, 445, timeoutMs, ct);
        await Task.WhenAll(ping, winrm, winrms, rpc, smb);
        return new Probe(ping.Result, winrm.Result, winrms.Result, rpc.Result, smb.Result);
    }

    /// <summary>Resolved addresses, IPv4 first, at most <see cref="MaxAddresses"/>; empty when the lookup fails.</summary>
    private static async Task<List<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return new List<IPAddress> { literal };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(DnsTimeoutMs);
        try
        {
            var all = await Dns.GetHostAddressesAsync(host, cts.Token);
            return OrderAddresses(all);
        }
        catch
        {
            return new List<IPAddress>();
        }
    }

    internal static List<IPAddress> OrderAddresses(IEnumerable<IPAddress> all) =>
        all.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).Take(MaxAddresses).ToList();

    private static async Task<bool> PingAsync(string host, IPAddress? ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var p = new Ping();
            var timeout = TimeSpan.FromMilliseconds(timeoutMs);
            var reply = ip != null ? await p.SendPingAsync(ip, timeout, cancellationToken: ct)
                                   : await p.SendPingAsync(host, timeout, cancellationToken: ct);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TcpOpenAsync(string host, IPAddress? ip, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            // Created inside the try: an unsupported address family fails only this probe (review F-26).
            using var client = ip != null ? new TcpClient(ip.AddressFamily) : new TcpClient();
            if (ip != null) await client.ConnectAsync(ip, port, cts.Token);
            else await client.ConnectAsync(host, port, cts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }
}
