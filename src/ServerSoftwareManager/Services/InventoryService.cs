using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Win32;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

public sealed record InventoryResult(List<SoftwareEntry>? Software, string Method, string? Error, SystemInfo? Sys = null);

/// <summary>
/// Liest installierte Software (und optional Serverdoku) agentless.
/// Weg 1: WinRM – alle Server eines Scans in einem powershell.exe-Prozess (Invoke-Command -ThrottleLimit), Ergebnisse gestreamt.
/// Weg 2: Remote-Registry über RPC/SMB (Dienst RemoteRegistry muss laufen).
/// Win32_Product wird bewusst nicht verwendet (löst MSI-Reparaturen aus).
/// </summary>
public sealed class InventoryService : IDisposable
{
    private static readonly (string Path, string Arch)[] UninstallPaths =
    {
        (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", "x64"),
        (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", "x86"),
    };

    // Läuft auf dem Zielserver (Windows PowerShell 4/5.1). Füllt $__sw.
    private const string SoftwareScript = @"
$__sw = New-Object System.Collections.ArrayList
$paths = @(
    @{ P = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall'; A = 'x64' },
    @{ P = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'; A = 'x86' }
)
foreach ($e in $paths) {
    if (-not (Test-Path $e.P)) { continue }
    foreach ($k in (Get-ChildItem $e.P -ErrorAction SilentlyContinue)) {
        $name = $k.GetValue('DisplayName')
        if (-not $name) { continue }
        if ($k.GetValue('SystemComponent') -eq 1) { continue }
        if ($k.GetValue('ParentKeyName')) { continue }
        [void]$__sw.Add(@{
            Name           = [string]$name
            Version        = [string]$k.GetValue('DisplayVersion')
            Publisher      = [string]$k.GetValue('Publisher')
            InstallDate    = [string]$k.GetValue('InstallDate')
            Uninstall      = [string]$k.GetValue('UninstallString')
            QuietUninstall = [string]$k.GetValue('QuietUninstallString')
            Arch           = $e.A
            Key            = $k.PSChildName
        })
    }
}
$__sys = $null
";

    private const string OutputScript = @"
ConvertTo-Json -InputObject @{ Software = @($__sw); System = $__sys } -Depth 6 -Compress
";

    /// <summary>Komplettes Skript, das auf dem Zielserver läuft und eine JSON-Zeile liefert.</summary>
    public static string RemoteScript(AppSettings s) =>
        SoftwareScript + (s.CollectSystemInfo ? SystemCollector.Script(s) : "") + OutputScript;

    /// <summary>Scannt alle Server. Gibt die Zahl der gemeldeten Ergebnisse zurück. Bei Abbruch ohne Ausnahme.</summary>
    public async Task<int> ScanAllAsync(IReadOnlyList<ServerInfo> servers, AppSettings settings, SessionCredential? cred,
        IProgress<(ServerInfo Server, InventoryResult Result)> progress, CancellationToken ct)
    {
        var reported = 0;
        var done = new ConcurrentDictionary<ServerInfo, bool>();
        void Report(ServerInfo s, InventoryResult r)
        {
            if (!done.TryAdd(s, true)) return;
            Interlocked.Increment(ref reported);
            progress.Report((s, r));
        }

        // 0. Eigener Rechner: lokal lesen (WinRM/Remote-Registry auf sich selbst scheitert ohne Adminrechte)
        foreach (var srv in servers.Where(s => LocalHost.IsLocal(s.HostName)).ToList())
        {
            if (ct.IsCancellationRequested) return reported;
            try
            {
                var (sw, sys) = await ScanLocalScriptAsync(settings, ct);
                if (sys != null) sys.Source = "Lokal";
                Report(srv, new InventoryResult(sw, "Lokal", null, sys));
            }
            catch (OperationCanceledException)
            {
                return reported;
            }
            catch (Exception ex)
            {
                Log.Error($"{srv.Name}: lokaler Scan fehlgeschlagen", ex);
                Report(srv, new InventoryResult(null, "-", "Lokaler Scan: " + Trim(ex.Message)));
            }
        }

        // 1. WinRM im Batch
        var winRm = servers.Where(s => !done.ContainsKey(s) && (s.WinRmHttp == true || s.WinRmHttps == true)).ToList();
        var winRmErrors = new Dictionary<ServerInfo, string>();
        if (winRm.Count > 0)
        {
            try
            {
                var errors = await RunWinRmBatchAsync(winRm, settings, cred, Report, ct);
                foreach (var kv in errors) winRmErrors[kv.Key] = kv.Value;
            }
            catch (OperationCanceledException)
            {
                return reported;
            }
        }

        // 2. Rest: Remote-Registry (auch als Fallback für fehlgeschlagenes WinRM)
        var rest = servers.Where(s => !done.ContainsKey(s)).ToList();
        foreach (var s in rest)
            if (winRmErrors.TryGetValue(s, out var e)) Log.Info($"{s.Name}: WinRM fehlgeschlagen, versuche Remote-Registry: {e}");
        try
        {
            await Parallel.ForEachAsync(rest, new ParallelOptions { MaxDegreeOfParallelism = settings.MaxParallel, CancellationToken = ct }, async (srv, token) =>
            {
                winRmErrors.TryGetValue(srv, out var winRmError);
                var result = await FallbackAsync(srv, settings, cred, winRmError, token);
                if (token.IsCancellationRequested && result.Software == null) return;
                Report(srv, result);
            });
        }
        catch (OperationCanceledException)
        {
            // Teilergebnis behalten.
        }
        return reported;
    }

    /// <summary>Ein powershell.exe für alle WinRM-Server. Liefert Fehler für Server ohne Ergebnis.</summary>
    private static async Task<Dictionary<ServerInfo, string>> RunWinRmBatchAsync(List<ServerInfo> servers, AppSettings settings,
        SessionCredential? cred, Action<ServerInfo, InventoryResult> report, CancellationToken ct)
    {
        var byHost = servers.GroupBy(s => s.HostName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        string List(IEnumerable<ServerInfo> l) => string.Join(",", l.Select(s => WindowsPowerShell.Quote(s.HostName)));
        var http = servers.Where(s => s.WinRmHttp == true).ToList();
        var https = servers.Where(s => s.WinRmHttp != true && s.WinRmHttps == true).ToList();

        var script = WindowsPowerShell.Prelude(cred) + @"
$__remote = [scriptblock]::Create(@'
" + RemoteScript(settings) + @"
'@)
$__opt = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 180000
function __run($names, $ssl) {
    if (-not $names) { return }
    $p = @{ ComputerName = $names; ScriptBlock = $__remote; SessionOption = $__opt; ThrottleLimit = " + settings.MaxParallel + @"; UseSSL = $ssl }
    if ($__cred) { $p.Credential = $__cred }
    Invoke-Command @p 2>&1 | ForEach-Object {
        if ($_ -is [System.Management.Automation.ErrorRecord]) {
            $c = [string]$_.TargetObject
            if (-not $c -and $_.OriginInfo) { $c = [string]$_.OriginInfo.PSComputerName }
            [Console]::Out.WriteLine('##ERR##' + $c + '|' + ($_.Exception.Message -replace '\s+', ' '))
        } else {
            [Console]::Out.WriteLine('##RES##' + $_.PSComputerName + '|' + [string]$_)
        }
        [Console]::Out.Flush()
    }
}
__run @(" + List(http) + @") $false
__run @(" + List(https) + @") $true
";

        var errors = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unmapped = new ConcurrentQueue<string>();
        var timeout = TimeSpan.FromMinutes(10 + servers.Count / Math.Max(1, settings.MaxParallel) * 3);

        var res = await WindowsPowerShell.RunAsync(script, settings, cred, line =>
        {
            if (TrySplit(line, "##RES##", out var host, out var payload) && byHost.TryGetValue(host, out var srv))
            {
                try
                {
                    var (sw, sys) = ParseResult(payload);
                    report(srv, new InventoryResult(sw, "WinRM", null, sys));
                }
                catch (Exception ex)
                {
                    Log.Error($"{host}: Inventar-Antwort nicht lesbar", ex);
                    errors[host] = "Antwort nicht lesbar: " + ex.Message;
                }
            }
            else if (TrySplit(line, "##ERR##", out host, out payload))
            {
                if (host.Length > 0 && byHost.ContainsKey(host)) errors.TryAdd(host, payload);
                else unmapped.Enqueue(payload);
            }
        }, timeout, ct);

        if (res.StdErr.Trim().Length > 0) Log.Error("WinRM-Batch stderr: " + res.StdErr.Trim());

        var result = new Dictionary<ServerInfo, string>();
        var fallbackMsg = unmapped.TryPeek(out var u) ? u : res.Killed ? "Zeitlimit überschritten" : "keine Antwort vom Server";
        foreach (var s in servers)
            result[s] = errors.TryGetValue(s.HostName, out var e) ? Trim(e) : Trim(fallbackMsg);
        return result;
    }

    private static bool TrySplit(string line, string marker, out string host, out string payload)
    {
        host = payload = "";
        if (!line.StartsWith(marker, StringComparison.Ordinal)) return false;
        var rest = line[marker.Length..];
        var bar = rest.IndexOf('|');
        if (bar < 0) return false;
        host = rest[..bar].Trim();
        payload = rest[(bar + 1)..];
        return true;
    }

    private static (List<SoftwareEntry> Software, SystemInfo? Sys) ParseResult(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var list = new List<SoftwareEntry>();
        if (root.TryGetProperty("Software", out var swEl))
        {
            foreach (var o in AsArray(swEl))
            {
                var name = Str(o, "Name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                list.Add(new SoftwareEntry
                {
                    Name = name.Trim(),
                    InstalledVersion = Str(o, "Version"),
                    Publisher = Str(o, "Publisher"),
                    InstallDate = Str(o, "InstallDate"),
                    UninstallString = Str(o, "Uninstall"),
                    QuietUninstallString = Str(o, "QuietUninstall"),
                    Architecture = ArchFromName(name, Str(o, "Arch")),
                    RegistryKey = Str(o, "Key"),
                });
            }
        }
        SystemInfo? sys = null;
        if (root.TryGetProperty("System", out var sysEl) && sysEl.ValueKind == JsonValueKind.Object)
            sys = SystemCollector.Parse(sysEl.GetRawText());
        return (Dedupe(list), sys);
    }

    private static IEnumerable<JsonElement> AsArray(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Array => e.EnumerateArray(),
        JsonValueKind.Object => new[] { e },
        _ => Array.Empty<JsonElement>(),
    };

    private static string? Str(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var s = v.ToString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static async Task<InventoryResult> FallbackAsync(ServerInfo srv, AppSettings settings, SessionCredential? cred,
        string? winRmError, CancellationToken ct)
    {
        if (srv.Rpc == true && srv.Smb == true)
        {
            try
            {
                var (list, sys) = await Task.Run(() => ViaRemoteRegistry(srv.HostName, cred, settings.CollectSystemInfo), ct);
                return new InventoryResult(list, winRmError == null ? "Remote-Registry" : "Remote-Registry (WinRM fehlgeschlagen)", null, sys);
            }
            catch (OperationCanceledException)
            {
                return new InventoryResult(null, "-", "abgebrochen");
            }
            catch (Exception ex)
            {
                Log.Error($"{srv.Name}: Remote-Registry fehlgeschlagen", ex);
                var msg = $"Remote-Registry: {Trim(ex.Message)} (Dienst RemoteRegistry auf dem Server gestartet?)";
                return new InventoryResult(null, "-", winRmError == null ? msg : $"WinRM: {winRmError} | {msg}");
            }
        }
        return new InventoryResult(null, "-", winRmError != null ? $"WinRM: {winRmError}" : "Keine Verwaltungsports offen.");
    }

    private static (List<SoftwareEntry>, SystemInfo?) ViaRemoteRegistry(string host, SessionCredential? cred, bool collectSystem)
    {
        using var conn = NetConnection.Open(host, cred);
        using var hklm = RegistryKey.OpenRemoteBaseKey(RegistryHive.LocalMachine, host, RegistryView.Registry64);
        var sw = ReadUninstall(hklm);
        SystemInfo? sys = null;
        if (collectSystem)
        {
            try { sys = SystemCollector.ViaRegistry(hklm, host); }
            catch (Exception ex) { Log.Error($"{host}: Systemdaten per Remote-Registry fehlgeschlagen", ex); }
        }
        return (sw, sys);
    }

    /// <summary>Diagnose: liest die Software dieses PCs mit derselben Logik wie Remote-Registry.</summary>
    public static List<SoftwareEntry> ScanLocalRegistry()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return ReadUninstall(hklm);
    }

    /// <summary>Diagnose: führt das Remote-Skript lokal in Windows PowerShell aus (ohne WinRM).</summary>
    public static async Task<(List<SoftwareEntry> Software, SystemInfo? Sys)> ScanLocalScriptAsync(AppSettings settings,
        CancellationToken ct = default)
    {
        string? json = null;
        var r = await WindowsPowerShell.RunAsync(WindowsPowerShell.Prelude(null) + RemoteScript(settings), settings, null,
            line => { if (line.TrimStart().StartsWith("{")) json = line; }, TimeSpan.FromMinutes(5), ct);
        if (json == null) throw new InvalidOperationException("Keine Ausgabe. " + r.StdErr);
        return ParseResult(json);
    }

    private static List<SoftwareEntry> ReadUninstall(RegistryKey hklm)
    {
        var list = new List<SoftwareEntry>();
        foreach (var (path, arch) in UninstallPaths)
        {
            RegistryKey? root;
            try
            {
                root = hklm.OpenSubKey(path);
            }
            catch (System.Security.SecurityException)
            {
                throw new UnauthorizedAccessException(
                    "Zugriff auf die Registry verweigert. Nötig sind lokale Adminrechte auf dem Server " +
                    "(bei aktivem UAC über das Netzwerk: Domänenkonto in der Gruppe Administratoren).");
            }
            using var _ = root;
            if (root == null) continue;
            foreach (var subName in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(subName);
                    if (k == null) continue;
                    var name = k.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (k.GetValue("ParentKeyName") != null) continue;

                    list.Add(new SoftwareEntry
                    {
                        Name = name.Trim(),
                        InstalledVersion = k.GetValue("DisplayVersion")?.ToString(),
                        Publisher = k.GetValue("Publisher")?.ToString(),
                        InstallDate = k.GetValue("InstallDate")?.ToString(),
                        UninstallString = k.GetValue("UninstallString")?.ToString(),
                        QuietUninstallString = k.GetValue("QuietUninstallString")?.ToString(),
                        Architecture = ArchFromName(name, arch),
                        RegistryKey = subName,
                    });
                }
                catch
                {
                    // Einzelner unlesbarer Key: überspringen.
                }
            }
        }
        return Dedupe(list);
    }

    private static readonly System.Text.RegularExpressions.Regex X64Marker = new(
        @"(?<![A-Za-z0-9])(x64|amd64|x86[-_]64|64[- ]?bit)(?![A-Za-z0-9])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex X86Marker = new(
        @"(?<![A-Za-z0-9])(x86(?![-_]64)|i[3-6]86|32[- ]?bit)(?![A-Za-z0-9])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Architecture of an uninstall entry. An explicit marker in the display name wins over the
    /// registry hive: Burn bundles (e.g. the .NET runtimes) register in WOW6432Node although
    /// they install a 64-bit product. Names with both markers keep the hive.
    /// </summary>
    public static string? ArchFromName(string? name, string? hiveArch)
    {
        if (string.IsNullOrWhiteSpace(name)) return hiveArch;
        var x64 = X64Marker.IsMatch(name);
        var x86 = X86Marker.IsMatch(name);
        if (x64 && !x86) return "x64";
        if (x86 && !x64) return "x86";
        return hiveArch;
    }

    internal static List<SoftwareEntry> Dedupe(List<SoftwareEntry> list) => list
        .GroupBy(s => (s.Name.ToLowerInvariant(), s.InstalledVersion ?? "", s.Architecture ?? ""))
        .Select(g => g.First())
        .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static string Trim(string s)
    {
        var line = s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? s;
        return line.Length > 300 ? line[..300] + " …" : line;
    }

    public void Dispose()
    {
        // Keine Ressourcen mehr (früher RunspacePool).
    }
}
