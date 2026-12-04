using System.Linq;
using System.Diagnostics;
using System.IO;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

public sealed record InstallResult(
    bool Success, bool RebootRequired, int? ExitCode, string Message, string? LogTail, string Method, TimeSpan Duration)
{
    /// <summary>When the installer finished (admin PC clock); the history uses it, not the time after the rescan (M6-04).</summary>
    public DateTime? Finished { get; init; }

    /// <summary>Uninstall only (M6-06): the original uninstall key still exists after the run (null = not checked or unreadable).</summary>
    public bool? KeyPresent { get; init; }
}

/// <summary>
/// Agentless Remote-Installation.
/// WinRM: Installer per Copy-Item -ToSession kopieren (kein Double-Hop), Start per Invoke-Command.
/// PsExec (Fallback): Kopie über \\server\ADMIN$, Start per PsExec64 als SYSTEM.
/// Es wird nie automatisch neu gestartet.
/// </summary>
/// <summary>
/// F-13: a started installer is never ended (safety rule). After <c>minutes</c> one log line says that the tool still
/// waits; disposing before that writes nothing.
/// </summary>
public sealed class SlowNotice : IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    public SlowNotice(string what, int minutes)
    {
        var m = Math.Max(1, minutes);
        _ = Task.Delay(TimeSpan.FromMinutes(m), _cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) Log.Info($"{what}: läuft seit über {m} min – wird nicht abgebrochen, das Tool wartet auf das Ende");
        }, TaskScheduler.Default);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}

public sealed class InstallService : IDisposable
{
    /// <summary>F-13: limit for the local powershell.exe that holds an install or uninstall session: none (closing it ends the installer).</summary>
    public static readonly TimeSpan RunLimit = Timeout.InfiniteTimeSpan;

    /// <summary>F-13: appended when no result came back after the installer may have started.</summary>
    public const string OpenSuffix = " – Ergebnis offen, bitte prüfen";

    // Läuft auf dem Zielserver (Windows PowerShell 4/5.1). Installiert und räumt auf.
    internal const string RemoteInstallScript = @"
param($Dir, $File, $Kind, $Arguments, $TimeoutMin, $Transforms)
$path = Join-Path $Dir $File
$log = Join-Path $Dir 'install.log'
if ($Kind -eq 'msi' -and $Transforms) {   # pinned transforms always; Silent may not carry TRANSFORMS (PackageStore.Validate)
    $t = (($Transforms -split ';') | Where-Object { $_ } | ForEach-Object { Join-Path $Dir $_ }) -join ';'
    $Arguments = ($Arguments + ' TRANSFORMS=""' + $t + '""').Trim()
}
switch ($Kind) {
    'msi' { $exe = Join-Path $env:SystemRoot 'System32\msiexec.exe'; $line = '/i ""' + $path + '"" ' + $Arguments + ' /l*v ""' + $log + '""' }
    'msp' { $exe = Join-Path $env:SystemRoot 'System32\msiexec.exe'; $line = '/p ""' + $path + '"" ' + $Arguments + ' /l*v ""' + $log + '""' }
    default { $exe = $path; $line = $Arguments }
}
$started = Get-Date
$wd = Split-Path -Parent $path
if ([string]::IsNullOrWhiteSpace($line)) {
    $p = Start-Process -FilePath $exe -PassThru -WindowStyle Hidden -WorkingDirectory $wd
} else {
    $p = Start-Process -FilePath $exe -ArgumentList $line -PassThru -WindowStyle Hidden -WorkingDirectory $wd
}
$null = $p.Handle   # sonst bleibt ExitCode bei -PassThru leer
# F-13: never end a started installer (safety rule); wait until it exits, however long
$p.WaitForExit()
$timedOut = $false
$code = $p.ExitCode
$tail = ''
if (Test-Path -LiteralPath $log) { $tail = (Get-Content -LiteralPath $log -Tail 40 -ErrorAction SilentlyContinue) -join ""`n"" }
ConvertTo-Json -Compress -InputObject @{ ExitCode = $code; TimedOut = $timedOut; LogTail = $tail; Seconds = ((Get-Date) - $started).TotalSeconds }
";

    /// <summary>Läuft lokal in powershell.exe: Sitzung öffnen, Installer kopieren (kein Double-Hop), installieren, aufräumen.</summary>
    /// <summary>What the WinRM copy session checks again right before the copy (M6-02).</summary>
    public sealed record CopyGuard(bool BlockReboot, long NeededBytes, IReadOnlyList<string> Processes);

    private static string GuardNames(CopyGuard? guard, Func<string, string> q) =>
        "@(" + string.Join(", ", PreInstallCheck.CleanProcessNames(guard?.Processes).Select(q)) + ")";

    private static string WinRmScript(ServerInfo srv, InstallSource src, string args, AppSettings s, SessionCredential? cred, CopyGuard? guard)
    {
        var q = WindowsPowerShell.Quote;
        var useSsl = srv.WinRmHttp != true && srv.WinRmHttps == true;
        return WindowsPowerShell.Prelude(cred) + @"
$ErrorActionPreference = 'Stop'
$__script = @'
" + RemoteInstallScript + @"
'@
try {
    $opt = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout (" + (s.InstallTimeoutMinutes + 5) + @" * 60000)
    $sp = @{ ComputerName = " + q(srv.HostName) + @"; UseSSL = $" + (useSsl ? "true" : "false") + @"; SessionOption = $opt }
    if ($__cred) { $sp.Credential = $__cred }
    $s = New-PSSession @sp
    try {
        # Same session as the copy: reboot, free space and running programs are checked again right here,
        # so nothing that changed after the pre-check slips through (review M6-02, rounds 2 and 3)
        $chk = Invoke-Command -Session $s -ArgumentList (,(" + GuardNames(guard, q) + @")) -ScriptBlock {
            param($Names)
            $r = @()
            if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $r += 'Component Based Servicing' }
            if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $r += 'Windows Update' }
            try { if ((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -ErrorAction Stop).PendingFileRenameOperations) { $r += 'PendingFileRenameOperations' } } catch { $r += 'Session Manager nicht lesbar' }
            $free = $null
            try { $free = [long](Get-CimInstance Win32_LogicalDisk -Filter (""DeviceID='"" + $env:SystemDrive + ""'"")).FreeSpace } catch { }
            $run = @()
            foreach ($n in @($Names)) { if ($n -and @(Get-Process -Name $n -ErrorAction SilentlyContinue).Count -gt 0) { $run += $n } }
            @{ Reboot = ($r -join ', '); Free = $free; Running = ($run -join ', ') }
        }
        if ($" + (guard?.BlockReboot != false ? "true" : "false") + @" -and $chk.Reboot) { [Console]::Out.WriteLine('##SKIP##Neustart ausstehend (' + $chk.Reboot + ')'); return }
        if (" + (guard?.NeededBytes ?? 0) + @" -gt 0 -and ($chk.Free -eq $null -or $chk.Free -lt " + (guard?.NeededBytes ?? 0) + @")) { [Console]::Out.WriteLine('##SKIP##zu wenig oder nicht prüfbarer Speicher auf dem Systemlaufwerk'); return }
        if ($chk.Running) { [Console]::Out.WriteLine('##SKIP##Programm läuft: ' + $chk.Running); return }
        $dir = Invoke-Command -Session $s -ScriptBlock {
            $d = Join-Path $env:SystemRoot ('Temp\SSM\' + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $d -Force | Out-Null
            $d
        }
        try {
            Copy-Item -LiteralPath " + q(src.LocalPath) + @" -Destination $dir -ToSession $s" + (src.IsFolder ? " -Recurse" : "") + @"
            $r = Invoke-Command -Session $s -ScriptBlock ([scriptblock]::Create($__script)) -ArgumentList $dir, " +
               q(src.RemoteFile) + ", " + q(src.Kind) + ", " + q(args) + ", " + s.InstallTimeoutMinutes + ", " + q(string.Join(";", src.Transforms)) + @"
            [Console]::Out.WriteLine('##RES##' + [string]$r)
        } finally {
            $cl = Invoke-Command -Session $s -ArgumentList $dir -ScriptBlock { param($d) try { Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction Stop; '' } catch { $_.Exception.Message } }
            if ($cl) { [Console]::Out.WriteLine('##WARN##Temp-Ordner auf dem Server nicht geloescht: ' + $dir + ' (' + $cl + ')') }
        }
    } finally {
        Remove-PSSession $s
    }
} catch {
    [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\s+', ' '))
}
";
    }

    public static string? KindOf(string installerPath) => Path.GetExtension(installerPath).ToLowerInvariant() switch
    {
        ".msi" => "msi",
        ".msp" => "msp",
        ".exe" => "exe",
        _ => null,
    };

    /// <summary>Silent-Parameter: aus apps.json, bei MSI sonst /qn /norestart.</summary>
    public static string? ArgumentsFor(AppDefinition def, string kind) =>
        !string.IsNullOrWhiteSpace(def.Silent) ? (kind is "msi" or "msp" ? EnsureNoRestart(def.Silent.Trim()) : def.Silent.Trim())
        : kind is "msi" or "msp" ? "/qn /norestart"
        : null;

    /// <summary>
    /// Structured digest of a failed installer's log tail: only MSI error numbers, never the raw text,
    /// which can hold property values or vendor output with secrets (review M6-01, round 2).
    /// </summary>
    public static string? ErrorDigest(string? tail)
    {
        if (string.IsNullOrWhiteSpace(tail)) return null;
        var codes = System.Text.RegularExpressions.Regex.Matches(tail, @"(?i)\b(?:Error|Fehler|Note: 1:)\s+(\d{4,5})\b")
            .Select(m => m.Groups[1].Value).Distinct().Take(8).ToList();
        var rv3 = tail.Contains("Return value 3", StringComparison.OrdinalIgnoreCase);
        if (codes.Count == 0 && !rv3) return "Installer-Log ohne MSI-Fehlernummer (Auszug wird nicht gespeichert)";
        return "MSI-Fehler " + (codes.Count > 0 ? string.Join(", ", codes) : "-") + (rv3 ? " · Return value 3" : "");
    }

    /// <summary>Parameters that force or prompt a restart (MSI, Burn, InstallShield, Inno styles).</summary>
    public static bool ForcesRestart(string? args) => args != null &&
        System.Text.RegularExpressions.Regex.IsMatch(args, @"(?i)(^|\s)/(forcerestart|promptrestart|forcereboot)(\s|$)|REBOOT\s*=\s*""?(Force|F)\b|(^|\s)/reboot(\s|$)");

    /// <summary>MSI/MSP never restart on their own: /norestart is added when own parameters lack it (review M9-06).</summary>
    public static string EnsureNoRestart(string args) =>
        System.Text.RegularExpressions.Regex.IsMatch(args, @"(?i)(^|\s)/norestart(\s|$)|REBOOT\s*=\s*""?ReallySuppress")
            ? args : (args + " /norestart").Trim();

    /// <summary>
    /// PsExec runs the command through cmd.exe as SYSTEM: % expands even inside quotes, and &amp; | &lt; &gt; ^
    /// or unbalanced quotes change the command. Such values are refused on this path (review M9-06).
    /// </summary>
    public static string? PsExecUnsafe(params string?[] values)
    {
        foreach (var v in values)
        {
            if (string.IsNullOrEmpty(v)) continue;
            if (v.IndexOfAny(new[] { '%', '&', '|', '<', '>', '^', '\r', '\n' }) >= 0) return v;
            if (v.Count(c => c == '"') % 2 != 0) return v;
        }
        return null;
    }

    /// <summary>
    /// Single installer file (vendor download), or a whole package folder (M9-06). For a folder the copy lands in
    /// &lt;temp&gt;\&lt;folder name&gt;\, so <see cref="RemoteFile"/> and <see cref="Transforms"/> carry that prefix.
    /// </summary>
    public sealed record InstallSource(string LocalPath, bool IsFolder, string RemoteFile, string Kind,
        IReadOnlyList<string> Transforms, IReadOnlyCollection<int> SuccessCodes)
    {
        public static InstallSource? ForFile(string installerPath) => KindOf(installerPath) is string kind
            ? new InstallSource(installerPath, false, Path.GetFileName(installerPath), kind, Array.Empty<string>(), Array.Empty<int>())
            : null;

        public static InstallSource ForPackage(PackageVersion pv)
        {
            var leaf = Path.GetFileName(pv.Folder.TrimEnd('\\', '/'));
            string Rel(string p) => leaf + "\\" + p.Replace('/', '\\');
            return new InstallSource(pv.Folder, true, Rel(pv.Manifest.Installer), pv.Manifest.Kind.ToLowerInvariant(),
                pv.Manifest.Transforms.Select(Rel).ToList(), pv.Manifest.SuccessCodes.ToList());
        }

        /// <summary>Bytes that travel to the server (pre-install disk check).</summary>
        public long Bytes => IsFolder
            ? new DirectoryInfo(LocalPath).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
            : new FileInfo(LocalPath).Length;
    }

    /// <summary>Appends TRANSFORMS="a;b" (absolute paths) unless the parameters already set it (MSI only).</summary>
    public static string WithTransforms(string args, IEnumerable<string> absolutePaths)
    {
        var list = absolutePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        // Same rule as the WinRM script: pinned transforms are always appended (review M9-06, round 3)
        if (list.Count == 0) return args;
        return (args + " TRANSFORMS=\"" + string.Join(";", list) + "\"").Trim();
    }

    /// <summary>Exit code meaning; <paramref name="extraSuccess"/> are the package's own success codes (M9-06).</summary>
    public static (bool Success, bool Reboot, string Text) Interpret(int? code, IReadOnlyCollection<int>? extraSuccess) =>
        code is int c && extraSuccess != null && extraSuccess.Contains(c) && c is not (0 or 3010 or 1641)
            ? (true, false, $"erfolgreich (Exit-Code {c} laut Paket)")
            : Interpret(code);

    public static (bool Success, bool Reboot, string Text) Interpret(int? code) => code switch
    {
        0 => (true, false, "erfolgreich"),
        3010 => (true, true, "erfolgreich, Neustart erforderlich"),
        1641 => (true, true, "erfolgreich, Installer hat Neustart ausgelöst"),
        1602 => (false, false, "abgebrochen (1602)"),
        1603 => (false, false, "schwerer Fehler bei der Installation (1603), MSI-Log prüfen"),
        1618 => (false, false, "andere Installation läuft gerade (1618), später erneut versuchen"),
        1619 => (false, false, "Installationspaket nicht lesbar (1619)"),
        1625 => (false, false, "durch Richtlinie verboten (1625)"),
        1638 => (false, false, "andere Version bereits installiert (1638), ggf. erst deinstallieren"),
        null => (false, false, "kein Exit-Code vom Installer (Ergebnis offen, bitte prüfen)"),
        _ => (false, false, $"Exit-Code {code}"),
    };

    public Task<InstallResult> InstallAsync(ServerInfo srv, AppDefinition def, string installerPath, AppSettings s,
        SessionCredential? cred, CancellationToken ct, CopyGuard? guard = null)
    {
        var src = InstallSource.ForFile(installerPath);
        return src == null
            ? Task.FromResult(new InstallResult(false, false, null, $"Dateityp {Path.GetExtension(installerPath)} wird nicht unterstützt (nur .msi, .msp, .exe).", null, "-", TimeSpan.Zero))
            : InstallAsync(srv, def, src, s, cred, ct, guard);
    }

    /// <summary>Own package: copies the whole (already integrity-checked) folder and installs from there (M9-06).</summary>
    public Task<InstallResult> InstallPackageAsync(ServerInfo srv, AppDefinition def, PackageVersion pv, AppSettings s,
        SessionCredential? cred, CancellationToken ct, CopyGuard? guard = null) =>
        InstallAsync(srv, def.WithSilent(pv.Manifest.Silent), InstallSource.ForPackage(pv), s, cred, ct, guard);

    private async Task<InstallResult> InstallAsync(ServerInfo srv, AppDefinition def, InstallSource src, AppSettings s,
        SessionCredential? cred, CancellationToken ct, CopyGuard? guard)
    {
        var sw = Stopwatch.StartNew();
        var kind = src.Kind;
        var args = ArgumentsFor(def, kind);
        if (args == null)
            return new InstallResult(false, false, null, $"Kein Silent-Parameter für {def.Id} in apps.json (EXE-Installer).", null, "-", sw.Elapsed);
        // Never reboot automatically (safety rule): parameters that force or prompt a restart are refused (review M9-06, round 3)
        if (ForcesRestart(args))
            return new InstallResult(false, false, null, $"Silent-Parameter von {def.Id} erzwingen einen Neustart (/forcerestart, REBOOT=Force …) – nicht erlaubt.", null, "-", sw.Elapsed);

        // F-13: InstallTimeoutMinutes no longer ends anything; after it the log notes that the tool still waits
        using var slow = new SlowNotice($"Install {def.Id} auf {srv.Name}", s.InstallTimeoutMinutes);
        try
        {
            if (LocalHost.IsLocal(srv.HostName))
            {
                if (!LocalHost.IsElevated)
                    return new InstallResult(false, false, null,
                        "Das ist der Rechner, auf dem das Tool läuft. Installation hier nur mit Adminrechten: Tool per \"Als Administrator ausführen\" starten.",
                        null, "Lokal", sw.Elapsed);
                return await ViaLocalAsync(src, args, s, sw);
            }

            if (srv.WinRmHttp == true || srv.WinRmHttps == true)
                return await ViaWinRmAsync(srv, src, args, s, cred, sw, ct, guard);

            if (srv.Rpc == true && srv.Smb == true && !s.UsePsExecFallback)
                return new InstallResult(false, false, null, "WinRM fehlt und PsExec-Fallback ist aus (UsePsExecFallback=false).", null, "-", sw.Elapsed);

            if (srv.Rpc == true && srv.Smb == true)
                return await Task.Run(() => ViaPsExec(srv, src, args, s, cred, sw, ct), ct);

            return new InstallResult(false, false, null, "Server weder per WinRM noch per SMB/RPC erreichbar.", null, "-", sw.Elapsed);
        }
        catch (Exception ex)
        {
            Log.Error($"Install {def.Id} auf {srv.Name} fehlgeschlagen", ex);
            return new InstallResult(false, false, null, FirstLine(ex.Message), null, "-", sw.Elapsed);
        }
    }

    private static async Task<InstallResult> ViaWinRmAsync(ServerInfo srv, InstallSource src, string args, AppSettings s,
        SessionCredential? cred, Stopwatch sw, CancellationToken ct, CopyGuard? guard)
    {
        string? res = null, err = null, skip = null;
        var run = await WindowsPowerShell.RunAsync(WinRmScript(srv, src, args, s, cred, guard), s, cred, line =>
        {
            if (line.StartsWith("##RES##", StringComparison.Ordinal)) res = line[7..];
            else if (line.StartsWith("##SKIP##", StringComparison.Ordinal)) skip = line[8..];
            else if (line.StartsWith("##WARN##", StringComparison.Ordinal)) Log.Error($"{srv.Name}: {line[8..]}");   // cleanup failure is reported (review M9-06, round 3)
            else if (line.StartsWith("##ERR##", StringComparison.Ordinal)) err = line[7..];
        }, RunLimit, ct);   // F-13: closing the session would end the installer: no limit

        // Refused before the first write: method "-" = nothing ran, the server does not count as started (final review M9-12)
        if (skip != null) return new InstallResult(false, false, null, "übersprungen: " + skip, null, "-", sw.Elapsed);
        if (res != null) return FromJson(res, "WinRM", sw.Elapsed, src.SuccessCodes);
        var msg = err ?? (run.Killed ? Interpret(null).Text : FirstLine(run.StdErr.Length > 0 ? run.StdErr : "keine Antwort vom Server"));
        // The installer may have started before the answer was lost (review F-13)
        return new InstallResult(false, false, null, FirstLine(msg) + OpenSuffix, null, "WinRM", sw.Elapsed);
    }

    /// <summary>Copies a package folder recursively (M9-06). Integrity was checked right before (M9-05).</summary>
    public static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
    }

    /// <summary>Copies a single installer or a package folder (as &lt;dir&gt;\&lt;folder name&gt;\) into a local or UNC directory.</summary>
    private static void CopySource(InstallSource src, string dir)
    {
        if (src.IsFolder) CopyFolder(src.LocalPath, Path.Combine(dir, Path.GetFileName(src.LocalPath.TrimEnd('\\', '/'))));
        else File.Copy(src.LocalPath, Path.Combine(dir, src.RemoteFile), overwrite: true);
    }

    /// <summary>Installation auf dem eigenen Rechner (ohne Remoting). Voraussetzung: Tool läuft mit Adminrechten.</summary>
    private static async Task<InstallResult> ViaLocalAsync(InstallSource src, string args, AppSettings s, Stopwatch sw)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp", "SSM", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            CopySource(src, dir);
            var (code, _, tail) = await RunLocalScriptAsync(dir, src.RemoteFile, src.Kind, args, s.InstallTimeoutMinutes, string.Join(";", src.Transforms));
            var (ok, reboot, text) = Interpret(code, src.SuccessCodes);
            return new InstallResult(ok, reboot, code, text, string.IsNullOrWhiteSpace(tail) ? null : tail, "Lokal", sw.Elapsed);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (Exception ex) { Log.Error($"Temp-Ordner nicht gelöscht: {dir}", ex); }
        }
    }

    private static InstallResult FromJson(string json, string method, TimeSpan elapsed, IReadOnlyCollection<int>? extraSuccess)
    {
        var (code, _, tail) = ParseRemote(json);
        var (ok, reboot, text) = Interpret(code, extraSuccess);
        return new InstallResult(ok, reboot, code, text, string.IsNullOrWhiteSpace(tail) ? null : tail, method, elapsed);
    }

    private static (int? ExitCode, bool TimedOut, string? LogTail) ParseRemote(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var r = doc.RootElement;
        int? code = r.TryGetProperty("ExitCode", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.Number ? c.GetInt32() : null;
        var timedOut = r.TryGetProperty("TimedOut", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.True;
        var tail = r.TryGetProperty("LogTail", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.String ? l.GetString() : null;
        return (code, timedOut, tail);
    }

    /// <summary>
    /// The command PsExec runs via cmd /c (pure, self-test). cmd /c removes the outer quote pair;
    /// %SystemRoot% is resolved on the server. Package folders start in their own folder (cd /d).
    /// </summary>
    public static string PsExecCommand(InstallSource src, string args, string remoteDir)
    {
        var remoteFile = $@"{remoteDir}\{src.RemoteFile}";
        var remoteLog = $@"{remoteDir}\install.log";
        if (src.Kind == "msi") args = WithTransforms(args, src.Transforms.Select(t => $@"{remoteDir}\{t}"));
        var run = src.Kind switch
        {
            // Absolute msiexec: after "cd /d" into the package folder a msiexec.exe there must not win
            "msi" => $"\"%SystemRoot%\\System32\\msiexec.exe\" /i \"{remoteFile}\" {args} /l*v \"{remoteLog}\"",
            "msp" => $"\"%SystemRoot%\\System32\\msiexec.exe\" /p \"{remoteFile}\" {args} /l*v \"{remoteLog}\"",
            _ => $"\"{remoteFile}\" {args}",
        };
        return src.IsFolder ? $"cd /d \"{Path.GetDirectoryName(remoteFile)}\" && {run}" : run;
    }

    private static InstallResult ViaPsExec(ServerInfo srv, InstallSource src, string args, AppSettings s,
        SessionCredential? cred, Stopwatch sw, CancellationToken ct)
    {
        // SMB-Sitzung mit den Sitzungs-Anmeldedaten. PsExec nutzt sie ohne -u/-p (kein Passwort auf der Kommandozeile).
        using var conn = NetConnection.Open(srv.HostName, cred);
        var psexec = EvergreenService.ResolvePath(string.IsNullOrWhiteSpace(s.PsExecPath) ? "PsExec64.exe" : s.PsExecPath)!;
        if (!File.Exists(psexec))
            return new InstallResult(false, false, null,
                $"WinRM fehlt und PsExec nicht gefunden ({psexec}). PsExec64.exe von Sysinternals dort ablegen.", null, "PsExec", sw.Elapsed);

        if (PsExecUnsafe(new[] { args, src.RemoteFile }.Concat(src.Transforms).ToArray()) is string bad)
            // Never echo the value: vendor parameters can hold keys (review M9-06, round 3)
            return new InstallResult(false, false, null,
                $"Über PsExec nicht zulässig: {(bad == args ? "Silent-Parameter" : "Dateiname")} enthält % & | < > ^ oder ungerade Anführungszeichen. Über WinRM installieren.",
                null, "PsExec", sw.Elapsed);

        var id = Guid.NewGuid().ToString("N");
        var uncDir = $@"\\{srv.HostName}\ADMIN$\Temp\SSM\{id}";
        var remoteDir = $@"%SystemRoot%\Temp\SSM\{id}";

        Directory.CreateDirectory(uncDir);
        try
        {
            CopySource(src, uncDir);

            var inner = PsExecCommand(src, args, remoteDir);
            var psi = new ProcessStartInfo
            {
                FileName = psexec,
                Arguments = $"\\\\{srv.HostName} -accepteula -nobanner -s -h cmd.exe /c \"{inner}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // Never log the arguments: vendor parameters can hold tokens (review M6-01)
            Log.Info($"PsExec {srv.Name}: {src.Kind}, {src.RemoteFile}{(src.IsFolder ? " (Paketordner)" : "")}");

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("PsExec konnte nicht gestartet werden.");
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            // F-13: never end a started installer (safety rule): wait until PsExec returns, however long
            p.WaitForExit();

            var code = p.ExitCode;
            string? tail = null;
            var logFile = Path.Combine(uncDir, "install.log");
            if (File.Exists(logFile))
                tail = string.Join("\n", File.ReadLines(logFile).TakeLast(40)); // BOM-Erkennung (MSI-Logs oft UTF-16)
            if (tail == null)
                tail = (stdout.Result + "\n" + stderr.Result).Trim();

            var (ok, reboot, text) = Interpret(code, src.SuccessCodes);
            return new InstallResult(ok, reboot, code, text + " (Exit-Code von PsExec weitergereicht)", string.IsNullOrWhiteSpace(tail) ? null : tail, "PsExec", sw.Elapsed);
        }
        finally
        {
            try { Directory.Delete(uncDir, recursive: true); } catch (Exception ex) { Log.Error($"Temp-Ordner auf dem Server nicht gelöscht: {uncDir} (Paket und install.log bleiben dort)", ex); }
        }
    }

    /// <summary>Diagnose: führt das Remote-Installationsskript lokal in Windows PowerShell aus (ohne WinRM).</summary>
    public static async Task<(int? ExitCode, bool TimedOut, string? LogTail)> RunLocalScriptAsync(
        string dir, string file, string kind, string args, int timeoutMin, string transforms = "")
    {
        var q = WindowsPowerShell.Quote;
        var script = WindowsPowerShell.Prelude(null) + "$__s = [scriptblock]::Create(@'\n" + RemoteInstallScript + "\n'@)\n" +
                     $"$r = & $__s {q(dir)} {q(file)} {q(kind)} {q(args)} {timeoutMin} {q(transforms)}\n" +
                     "[Console]::Out.WriteLine('##RES##' + [string]$r)\n";
        string? res = null;
        var run = await WindowsPowerShell.RunAsync(script, new AppSettings(), null,
            line => { if (line.StartsWith("##RES##", StringComparison.Ordinal)) res = line[7..]; },
            RunLimit, CancellationToken.None);   // F-13: no limit
        if (res == null) throw new InvalidOperationException("keine Ausgabe: " + run.StdErr);
        return ParseRemote(res);
    }

    private static string FirstLine(string s)
    {
        var line = s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? s;
        return line.Length > 400 ? line[..400] + " …" : line;
    }

    public void Dispose()
    {
        // Keine Ressourcen mehr (früher RunspacePool).
    }
}
