using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>What the tool knows about a server right before an install (null = not checked).</summary>
public sealed class PreInstallFacts
{
    public long? FreeBytes { get; set; }
    public bool? RebootPending { get; set; }
    public string? RebootReason { get; set; }

    /// <summary>Running processes by name (lower case, without .exe) with the number of sessions; null = not checked (PsExec path).</summary>
    public Dictionary<string, int>? Processes { get; set; }

    /// <summary>Facts could not be read at all.</summary>
    public string? Error { get; set; }
}

public sealed class PreInstallOptions
{
    public long MinFreeBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public bool AllowPendingReboot { get; set; }
    public bool IncludeMaintenance { get; set; }
}

/// <summary>Result per package: install, or skip with a reason. Notes are shown but do not skip.</summary>
public sealed record PreInstallDecision(bool Install, string? Reason, string? Note);

/// <summary>
/// Pre-install checks (M6-02). Facts come from one WinRM round trip per server (or ADMIN$ and Remote
/// Registry on the PsExec path); the decision is a pure function so it can be self-tested.
/// </summary>
public static class PreInstallCheck
{
    // Literal names like "notepad++" stay; PowerShell wildcards (* ? [ ]) and anything else are dropped
    private static readonly Regex ProcessName = new(@"^[A-Za-z0-9_.\-+ ]{1,64}$", RegexOptions.CultureInvariant);

    /// <summary>Process names from apps.json, normalized; names with wildcards or odd characters are dropped.</summary>
    public static List<string> CleanProcessNames(IEnumerable<string>? names) => (names ?? Enumerable.Empty<string>())
        .Select(n => n.Trim())
        .Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n)
        .Where(n => ProcessName.IsMatch(n))
        .Select(n => n.ToLowerInvariant())
        .Distinct()
        .ToList();

    public static PreInstallDecision Evaluate(PreInstallFacts? facts, long installerBytes, bool maintenance,
        IEnumerable<string>? processNames, PreInstallOptions opt)
    {
        if (maintenance && !opt.IncludeMaintenance)
            return new(false, "only in a maintenance window (Maintenance in apps.json, not approved)", null);
        if (facts == null || facts.Error != null)
            return new(false, $"pre-install check failed: {facts?.Error ?? "no data"}", null);

        var notes = new List<string>();
        if (facts.FreeBytes is long free)
        {
            // checked arithmetic: a huge installer size must not wrap around
            long needed;
            try { needed = checked(Math.Max(0, installerBytes) * 3 + Math.Max(0, opt.MinFreeBytes)); }
            catch (OverflowException) { needed = long.MaxValue; }
            if (free < needed)
                return new(false, $"not enough space on the system drive: {Gb(free)} free, {Gb(needed)} needed", null);
        }
        // Mandatory checks need positive evidence (review M6-02); only the process check may stay open (PsExec)
        else return new(false, "free space cannot be checked", null);

        if (facts.RebootPending == true && !opt.AllowPendingReboot)
            return new(false, $"restart pending ({facts.RebootReason ?? "unknown"})", null);
        if (facts.RebootPending == null) return new(false, "pending restart cannot be checked", null);

        var wanted = CleanProcessNames(processNames);
        if (wanted.Count > 0)
        {
            if (facts.Processes == null) notes.Add("running processes not checked");
            else
            {
                var running = wanted.Where(n => facts.Processes.TryGetValue(n, out var c) && c > 0)
                    .Select(n => $"{n} ({facts.Processes[n]} session{(facts.Processes[n] == 1 ? "" : "s")})").ToList();
                if (running.Count > 0)
                    return new(false, $"program running: {string.Join(", ", running)}", null);
            }
        }
        return new(true, null, notes.Count == 0 ? null : string.Join(", ", notes));
    }

    private static string Gb(long bytes) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / 1073741824.0:0.0} GB");

    // ---------- Facts ----------

    /// <summary>Runs on the target (PowerShell 5.1); prints one JSON line.</summary>
    internal const string FactsScript = @"
param($Names)
$drive = $env:SystemDrive
$free = $null
try { $free = [long](Get-CimInstance Win32_LogicalDisk -Filter (""DeviceID='"" + $drive + ""'"")).FreeSpace } catch { }
$r = @()
$known = $true
# A read error is 'unknown', never 'no reboot' (review M6-02, round 2)
foreach ($k in @(@('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending', 'Component Based Servicing'),
                 @('HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired', 'Windows Update'))) {
    try { $null = Get-Item -LiteralPath $k[0] -ErrorAction Stop; $r += $k[1] }
    catch [System.Management.Automation.ItemNotFoundException] { }
    catch { $known = $false }
}
try { if ((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -ErrorAction Stop).PendingFileRenameOperations) { $r += 'PendingFileRenameOperations' } }
catch { $known = $false }
$procs = @{}
foreach ($n in @($Names)) {
    if (-not $n) { continue }
    $p = @(Get-Process -Name $n -ErrorAction SilentlyContinue)
    if ($p.Count -gt 0) { $procs[$n] = @($p | Select-Object -ExpandProperty SessionId -Unique).Count }
}
ConvertTo-Json -Compress -InputObject @{ Free = $free; Reboot = ($r -join ', '); RebootKnown = $known; Procs = $procs }
";

    public static PreInstallFacts ParseFacts(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var f = new PreInstallFacts
        {
            FreeBytes = r.TryGetProperty("Free", out var fr) && fr.ValueKind == JsonValueKind.Number && fr.TryGetInt64(out var v) ? v : null,
        };
        var reboot = r.TryGetProperty("Reboot", out var rb) && rb.ValueKind == JsonValueKind.String ? rb.GetString() : "";
        var rebootKnown = !(r.TryGetProperty("RebootKnown", out var rk) && rk.ValueKind == JsonValueKind.False);
        f.RebootPending = !string.IsNullOrWhiteSpace(reboot) ? true : rebootKnown ? false : null;
        f.RebootReason = string.IsNullOrWhiteSpace(reboot) ? null : reboot;
        f.Processes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (r.TryGetProperty("Procs", out var pr) && pr.ValueKind == JsonValueKind.Object)
            foreach (var p in pr.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Number) f.Processes[p.Name.ToLowerInvariant()] = p.Value.GetInt32();
        return f;
    }

    /// <summary>One WinRM round trip (or local run) per server.</summary>
    public static async Task<PreInstallFacts> CollectAsync(ServerInfo srv, IEnumerable<string> processNames, AppSettings s,
        SessionCredential? cred, CancellationToken ct)
    {
        var names = CleanProcessNames(processNames);
        var q = WindowsPowerShell.Quote;
        var nameList = "@(" + string.Join(", ", names.Select(n => q(n))) + ")";
        try
        {
            if (LocalHost.IsLocal(srv.HostName) || srv.WinRmHttp == true || srv.WinRmHttps == true)
            {
                var local = LocalHost.IsLocal(srv.HostName);
                var useSsl = srv.WinRmHttp != true && srv.WinRmHttps == true;
                var script = WindowsPowerShell.Prelude(cred) + @"
$ErrorActionPreference = 'Stop'
$__script = @'
" + FactsScript + @"
'@
try {
" + (local
    ? "    $r = & ([scriptblock]::Create($__script)) " + nameList + "\n"
    : "    $p = @{ ComputerName = " + q(srv.HostName) + "; UseSSL = $" + (useSsl ? "true" : "false") +
      "; SessionOption = (New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 120000) }\n" +
      "    if ($__cred) { $p.Credential = $__cred }\n" +
      "    $r = Invoke-Command @p -ScriptBlock ([scriptblock]::Create($__script)) -ArgumentList (,(" + nameList + "))\n") + @"
    [Console]::Out.WriteLine('##RES##' + [string]$r)
} catch {
    [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\s+', ' '))
}
";
                string? res = null, err = null;
                var run = await WindowsPowerShell.RunAsync(script, s, cred, line =>
                {
                    if (line.StartsWith("##RES##", StringComparison.Ordinal)) res = line[7..];
                    else if (line.StartsWith("##ERR##", StringComparison.Ordinal)) err = line[7..];
                }, TimeSpan.FromMinutes(3), ct);
                if (res != null) return ParseFacts(res);
                return new PreInstallFacts { Error = err ?? (run.StdErr.Length > 0 ? run.StdErr.Split('\n')[0].Trim() : "no answer") };
            }

            if (srv.Rpc == true && srv.Smb == true)
                return await Task.Run(() => CollectViaSmb(srv, cred), ct);

            return new PreInstallFacts { Error = "server reachable neither via WinRM nor via SMB/RPC" };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new PreInstallFacts { Error = ex.Message.Split('\n')[0].Trim() };
        }
    }

    /// <summary>PsExec path: free space via ADMIN$, pending reboot via Remote Registry; processes are not checked.</summary>
    private static PreInstallFacts CollectViaSmb(ServerInfo srv, SessionCredential? cred)
    {
        using var conn = NetConnection.Open(srv.HostName, cred);
        var f = new PreInstallFacts { Processes = null };
        if (NativeDisk.GetFree($@"\\{srv.HostName}\ADMIN$\") is long free) f.FreeBytes = free;
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenRemoteBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, srv.HostName, Microsoft.Win32.RegistryView.Registry64);
            var r = new List<string>();
            using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")) if (k != null) r.Add("Component Based Servicing");
            using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) if (k != null) r.Add("Windows Update");
            var known = true;
            using (var k = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
            {
                // The key always exists: null means it could not be read = unknown (review M6-02, round 3)
                if (k == null) known = false;
                else if (k.GetValue("PendingFileRenameOperations") is string[] { Length: > 0 }) r.Add("PendingFileRenameOperations");
            }
            f.RebootPending = r.Count > 0 ? true : known ? false : null;
            f.RebootReason = r.Count > 0 ? string.Join(", ", r) : null;
        }
        catch
        {
            f.RebootPending = null;
        }
        return f;
    }
}

internal static class NativeDisk
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string dir, out ulong freeForCaller, out ulong total, out ulong totalFree);

    public static long? GetFree(string dir) =>
        GetDiskFreeSpaceEx(dir, out var free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
}
