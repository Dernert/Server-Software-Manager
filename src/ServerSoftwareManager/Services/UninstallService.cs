using System.Diagnostics;
using System.Text;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Silent uninstall over WinRM, or on this PC when the tool runs elevated (M6-06, ADR 0004).
/// PsExec is not used: it would run the command through cmd /c "&lt;string&gt;". Never reboots.
/// </summary>
public static class UninstallService
{
    // Runs on the target server (Windows PowerShell 4/5.1). Values arrive Base64-encoded, so no text from a registry
    // ever becomes PowerShell code. The path allowlist is repeated against this server's real folders.
    internal const string RemoteScript = @"
param($ExeB64, $ArgsB64, $TimeoutMin, $KeyB64)
function Dec($b) { if ($b) { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b)) } else { '' } }
function Refuse($why) { ConvertTo-Json -Compress -InputObject @{ Refused = $why } }
# SYSTEM, Administrators, TrustedInstaller: the only principals that may write the uninstaller or its folders
$trusted = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
function Untrusted($path) {
    $acl = Get-Acl -LiteralPath $path -ErrorAction Stop
    $own = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($trusted -notcontains $own) { return ('Besitzer ' + $own) }
    foreach ($r in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($r.AccessControlType -ne 'Allow') { continue }
        if ($r.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) { continue }
        if ($trusted -contains $r.IdentityReference.Value) { continue }
        # write data / create, append, EA, delete child, delete, WRITE_DAC, WRITE_OWNER, GENERIC_ALL, GENERIC_WRITE
        if (([int64]$r.FileSystemRights -band 0x500D0056) -ne 0) { return ('Schreibrecht für ' + $r.IdentityReference.Value) }
    }
    return $null
}
# Is the original uninstall key still there (both registry views)? $null = unknown
function KeyPresent($k) {
    if (-not $k -or $k.Contains('\')) { return $null }
    try {
        foreach ($p in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall') {
            if (Test-Path -LiteralPath ($p + '\' + $k)) { return $true }
        }
        return $false
    } catch { return $null }
}
$exe = Dec $ExeB64
$arg = Dec $ArgsB64
$key = Dec $KeyB64
if ($exe -ceq 'msiexec') {
    $exe = Join-Path $env:SystemRoot 'System32\msiexec.exe'
    $wd = $env:SystemRoot
} else {
    try { $full = [IO.Path]::GetFullPath($exe) } catch { return (Refuse 'Pfad ungültig') }
    if (-not [string]::Equals($full, $exe, [StringComparison]::OrdinalIgnoreCase)) { return (Refuse 'Pfad nicht eindeutig') }
    $roots = @($env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData) | Where-Object { $_ } | ForEach-Object { $_.TrimEnd('\') + '\' }
    $root = $roots | Where-Object { $full.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
    if (-not $root) { return (Refuse 'Programm liegt auf diesem Server nicht unter Program Files oder ProgramData') }
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { return (Refuse 'Deinstallationsprogramm fehlt auf dem Server') }
    $p = $full
    while ($p -and $p.Length -gt 3) {
        try { $item = Get-Item -LiteralPath $p -Force -ErrorAction Stop } catch { return (Refuse 'Pfad nicht lesbar') }
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return (Refuse 'Verknüpfung (Junction/Symlink) im Pfad') }
        # File and every folder below the root: nobody but SYSTEM/Administrators/TrustedInstaller may change them
        # (ProgramData folders often let Users create files: replaced EXE or planted DLL; review M6-06)
        if ($p.Length -gt $root.TrimEnd('\').Length) {
            try { $u = Untrusted $p } catch { return (Refuse 'Berechtigungen nicht lesbar') }
            if ($u) { return (Refuse ('Programm oder Ordner ist für Nicht-Admins änderbar (' + $u + ')')) }
        }
        $p = Split-Path -Parent $p
    }
    $exe = $full
    $wd = Split-Path -Parent $full
}
$started = Get-Date
if ([string]::IsNullOrWhiteSpace($arg)) {
    $proc = Start-Process -FilePath $exe -PassThru -WindowStyle Hidden -WorkingDirectory $wd
} else {
    $proc = Start-Process -FilePath $exe -ArgumentList $arg -PassThru -WindowStyle Hidden -WorkingDirectory $wd
}
$null = $proc.Handle
# F-13: never end a started uninstaller (safety rule); wait until it exits
$proc.WaitForExit()
$timedOut = $false
$code = $proc.ExitCode
ConvertTo-Json -Compress -InputObject @{ ExitCode = $code; TimedOut = $timedOut; Seconds = ((Get-Date) - $started).TotalSeconds; KeyPresent = (KeyPresent $key) }
";

    public static string B64(string? s) => string.IsNullOrEmpty(s) ? "" : Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    public static async Task<InstallResult> UninstallAsync(ServerInfo srv, UninstallPlan plan, string? registryKey, AppSettings s,
        SessionCredential? cred, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!plan.CanRun) return new InstallResult(false, false, null, plan.Refusal ?? "nicht ausführbar", null, "-", sw.Elapsed);
        using var slow = new SlowNotice($"Deinstallation auf {srv.Name}", s.InstallTimeoutMinutes);   // F-13
        try
        {
            if (LocalHost.IsLocal(srv.HostName))
            {
                if (!LocalHost.IsElevated)
                    return new InstallResult(false, false, null,
                        "Das ist der Rechner, auf dem das Tool läuft. Deinstallation hier nur mit Adminrechten: Tool per \"Als Administrator ausführen\" starten.",
                        null, "Lokal", sw.Elapsed);
                return await RunAsync(LocalScript(plan, registryKey, s), "Lokal", s, null, sw, ct);
            }
            if (srv.WinRmHttp == true || srv.WinRmHttps == true)
                return await RunAsync(WinRmScript(srv, plan, registryKey, s, cred), "WinRM", s, cred, sw, ct);
            return new InstallResult(false, false, null, "Deinstallation nur über WinRM (PsExec würde den Befehl über cmd ausführen).", null, "-", sw.Elapsed);
        }
        catch (Exception ex)
        {
            Log.Error($"Deinstallation auf {srv.Name} fehlgeschlagen", ex);
            return new InstallResult(false, false, null, ex.Message.Split('\n')[0].Trim(), null, "-", sw.Elapsed);
        }
    }

    private static string Invocation(UninstallPlan plan, string? key, AppSettings s)
    {
        var q = WindowsPowerShell.Quote;
        return q(B64(plan.Exe)) + ", " + q(B64(plan.Arguments)) + ", " + Math.Max(1, s.InstallTimeoutMinutes) + ", " + q(B64(key));
    }

    private static string LocalScript(UninstallPlan plan, string? key, AppSettings s) =>
        WindowsPowerShell.Prelude(null) + "$__s = [scriptblock]::Create(@'\n" + RemoteScript + "\n'@)\n" +
        "try { $r = & $__s " + Invocation(plan, key, s).Replace(", ", " ") + "\n[Console]::Out.WriteLine('##RES##' + [string]$r) }\n" +
        "catch { [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\\s+', ' ')) }\n";

    private static string WinRmScript(ServerInfo srv, UninstallPlan plan, string? key, AppSettings s, SessionCredential? cred)
    {
        var q = WindowsPowerShell.Quote;
        var useSsl = srv.WinRmHttp != true && srv.WinRmHttps == true;
        return WindowsPowerShell.Prelude(cred) + @"
$ErrorActionPreference = 'Stop'
$__script = @'
" + RemoteScript + @"
'@
try {
    $opt = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout (" + (s.InstallTimeoutMinutes + 5) + @" * 60000)
    $sp = @{ ComputerName = " + q(srv.HostName) + @"; UseSSL = $" + (useSsl ? "true" : "false") + @"; SessionOption = $opt }
    if ($__cred) { $sp.Credential = $__cred }
    $r = Invoke-Command @sp -ScriptBlock ([scriptblock]::Create($__script)) -ArgumentList " + Invocation(plan, key, s) + @"
    [Console]::Out.WriteLine('##RES##' + [string]$r)
} catch {
    [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\s+', ' '))
}
";
    }

    private static async Task<InstallResult> RunAsync(string script, string method, AppSettings s, SessionCredential? cred, Stopwatch sw, CancellationToken ct)
    {
        string? res = null, err = null;
        var run = await WindowsPowerShell.RunAsync(script, s, cred, line =>
        {
            if (line.StartsWith("##RES##", StringComparison.Ordinal)) res = line[7..];
            else if (line.StartsWith("##ERR##", StringComparison.Ordinal)) err = line[7..];
        }, InstallService.RunLimit, ct);   // F-13: closing the session would end the uninstaller: no limit
        if (res != null) return FromJson(res, method, sw.Elapsed);
        var msg = err ?? (run.Killed ? UninstallPlanner.Interpret(null).Text : (run.StdErr.Length > 0 ? run.StdErr : "keine Antwort vom Server"));
        // The uninstaller may have started before the answer was lost (review F-13)
        return new InstallResult(false, false, null, msg.Split('\n')[0].Trim() + InstallService.OpenSuffix, null, method, sw.Elapsed);
    }

    /// <summary>Result line of the remote script (pure, self-test).</summary>
    public static InstallResult FromJson(string json, string method, TimeSpan elapsed)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.TryGetProperty("Refused", out var why) && why.ValueKind == System.Text.Json.JsonValueKind.String)
            return new InstallResult(false, false, null, "abgelehnt auf dem Server: " + why.GetString(), null, method, elapsed);
        int? code = r.TryGetProperty("ExitCode", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Number ? c.GetInt32() : null;
        var (ok, reboot, _, text) = UninstallPlanner.Interpret(code);
        bool? key = r.TryGetProperty("KeyPresent", out var k) ? k.ValueKind switch
        {
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            _ => null,
        } : null;
        return new InstallResult(ok, reboot, code, text, null, method, elapsed) { KeyPresent = key };
    }
}
