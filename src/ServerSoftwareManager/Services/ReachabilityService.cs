using System.Net.NetworkInformation;
using System.Net.Sockets;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Prüft parallel Ping und die Verwaltungsports 5985/5986 (WinRM), 135 (RPC), 445 (SMB).</summary>
public sealed class ReachabilityService
{
    public async Task CheckAllAsync(IReadOnlyList<ServerInfo> servers, AppSettings settings,
        IProgress<int>? progress, CancellationToken ct)
    {
        var done = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = settings.MaxParallel, CancellationToken = ct };
        try
        {
            await Parallel.ForEachAsync(servers, options, async (srv, token) =>
            {
                await CheckAsync(srv, settings.TimeoutMs, token);
                progress?.Report(Interlocked.Increment(ref done));
            });
        }
        finally
        {
            // Bei Abbruch: nichts darf auf "prüfe …" hängen bleiben.
            foreach (var s in servers)
                if (s.Status == ServerStatus.Checking) s.Status = ServerStatus.Unknown;
        }
    }

    private static async Task CheckAsync(ServerInfo srv, int timeoutMs, CancellationToken ct)
    {
        var previous = srv.Status;
        srv.Status = ServerStatus.Checking;
        var host = srv.HostName;

        var pingTask = PingAsync(host, timeoutMs);
        var winrm = TcpOpenAsync(host, 5985, timeoutMs, ct);
        var winrms = TcpOpenAsync(host, 5986, timeoutMs, ct);
        var rpc = TcpOpenAsync(host, 135, timeoutMs, ct);
        var smb = TcpOpenAsync(host, 445, timeoutMs, ct);
        await Task.WhenAll(pingTask, winrm, winrms, rpc, smb);

        // Abbruch: abgebrochene Ports wären "zu" – alten Stand behalten statt fälschlich offline.
        if (ct.IsCancellationRequested)
        {
            srv.Status = previous;
            return;
        }

        srv.Ping = pingTask.Result;
        srv.WinRmHttp = winrm.Result;
        srv.WinRmHttps = winrms.Result;
        srv.Rpc = rpc.Result;
        srv.Smb = smb.Result;
        srv.LastChecked = DateTime.Now;

        srv.Status = (winrm.Result || winrms.Result) ? ServerStatus.WinRm
            : (rpc.Result && smb.Result) ? ServerStatus.RpcSmb
            : (pingTask.Result || rpc.Result || smb.Result) ? ServerStatus.Limited
            : ServerStatus.Offline;
    }

    private static async Task<bool> PingAsync(string host, int timeoutMs)
    {
        try
        {
            using var p = new Ping();
            var reply = await p.SendPingAsync(host, timeoutMs);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TcpOpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, cts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }
}
