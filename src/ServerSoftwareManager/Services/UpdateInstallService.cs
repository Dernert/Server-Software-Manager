using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>What happened to one update (M15-03).</summary>
/// Unknown: the server did not confirm the end state (timeout, "succeeded with errors"); never counted as installed.
public enum UpdateOutcome { Installed, InstalledReboot, Failed, Eula, NotOffered, NotRun, Unknown }

/// <summary>Result of an older run the server still had; Run is the ID the history is deduplicated by.</summary>
public sealed record LateResult(string Run, string Text);

public sealed record UpdateItemResult(string Id, string Kb, string Title, UpdateOutcome Outcome, string? Detail);

/// <summary>One server, the updates the owner confirmed.</summary>
public sealed record UpdateInstallJob(ServerInfo Server, IReadOnlyList<MissingUpdate> Updates);

public sealed class UpdateInstallResult
{
    public required ServerInfo Server { get; init; }
    public List<UpdateItemResult> Items { get; init; } = new();
    /// <summary>Error of the whole run on this server (not reachable, timeout, WUA error).</summary>
    public string? Error { get; set; }
    public bool RebootRequired { get; set; }
    public double Seconds { get; set; }
    /// <summary>The run never started (cancel before the start): nothing changed on the server.</summary>
    public bool NotStarted { get; set; }
    /// <summary>Results of runs the server still keeps (7 days); the tool writes each run ID to the history once.</summary>
    public List<LateResult> Late { get; init; } = new();
    /// <summary>Run ID on the server (wu-&lt;run&gt;), when the task was registered.</summary>
    public string? RunId { get; set; }
    /// <summary>The end state is not known yet (timeout, connection lost after a possible start): a later run reports it.</summary>
    public bool Pending { get; set; }
    /// <summary>Late results written to the history in this run (for the dialog).</summary>
    public List<string> LateShown { get; } = new();
    public int InstalledCount => Items.Count(i => i.Outcome is UpdateOutcome.Installed or UpdateOutcome.InstalledReboot);
}

/// <summary>
/// M15-03: installs chosen Windows updates on a server. The Windows Update Agent refuses download and install in a
/// remote (WinRM) session, so the tool writes a script to %windir%\Temp\SSM, registers a one-time scheduled task as
/// SYSTEM, starts it and waits for its JSON result. Update source stays as configured. Never reboots.
/// </summary>
public static class UpdateInstallService
{
    public const string TaskPath = @"\ServerSoftwareManager\";

    /// <summary>Only plain GUIDs ("D" format) reach the script: no quoting tricks are possible (no injection).</summary>
    public static bool IsValidUpdateId(string? id) => Canonical(id) != null;

    /// <summary>The ID as WUA writes it (lower-case "D" format), or null; "0x…" spellings .NET accepts are refused (review M15-03).</summary>
    public static string? Canonical(string? id) =>
        id != null && Guid.TryParseExact(id, "D", out var g) && string.Equals(g.ToString("D"), id, StringComparison.OrdinalIgnoreCase)
            ? g.ToString("D") : null;

    /// <summary>The script the scheduled task runs as SYSTEM (PowerShell 4/5.1). Writes one JSON line next to itself.</summary>
    public static string BuildTaskScript(IEnumerable<string> updateIds)
    {
        var ids = updateIds.ToList();
        if (ids.Count == 0) throw new ArgumentException("keine Updates");
        foreach (var id in ids)
            if (!IsValidUpdateId(id)) throw new ArgumentException("ungültige Update-ID: " + id);
        var list = string.Join(", ", ids.Select(i => "'" + Canonical(i) + "'"));
        return @"$ErrorActionPreference = 'Stop'
$ids = @(" + list + @")
$out = [IO.Path]::ChangeExtension($PSCommandPath, '.json')
$sw = [Diagnostics.Stopwatch]::StartNew()
$res = @{ Items = @(); Error = $null; HResult = $null; Reboot = $false; Seconds = 0 }
$items = New-Object System.Collections.ArrayList
function __item($id, $u, $phase, $code, $hr, $reboot) {
    $kb = ''; $title = ''
    if ($u) { $kb = (@($u.KBArticleIDs | ForEach-Object { 'KB' + $_ }) -join ','); $title = [string]$u.Title }
    $h = $null
    if ($hr) { $h = '0x{0:X8}' -f [int]$hr }
    [void]$items.Add(@{ Id = $id; Kb = $kb; Title = $title; Phase = $phase; Code = $code; HResult = $h; Reboot = [bool]$reboot })
}
try {
    $session = New-Object -ComObject Microsoft.Update.Session
    $session.ClientApplicationID = 'ServerSoftwareManager'
    # Same rules as the scan (M15-01): hidden updates are never installed; an incomplete search installs nothing
    $sr = $session.CreateUpdateSearcher().Search(""IsInstalled=0 and IsHidden=0 and Type='Software'"")
    if ([int]$sr.ResultCode -ne 2) { throw ""Suche vor der Installation nicht vollständig (WUA-Ergebnis $([int]$sr.ResultCode)), nichts installiert"" }
    $found = @{}
    foreach ($u in $sr.Updates) { $found[([string]$u.Identity.UpdateID).ToLowerInvariant()] = $u }
    $todo = New-Object -ComObject Microsoft.Update.UpdateColl
    $todoIds = New-Object System.Collections.ArrayList
    foreach ($id in $ids) {
        $u = $found[$id]
        if (-not $u) { __item $id $null 'notfound' $null $null $false; continue }
        # The tool never accepts a license on the owner's behalf (owner decision M15-03)
        if (-not $u.EulaAccepted) { __item $id $u 'eula' $null $null $false; continue }
        [void]$todo.Add($u); [void]$todoIds.Add($id)
    }
    if ($todo.Count -gt 0) {
        $dl = $session.CreateUpdateDownloader()
        $dl.Updates = $todo
        $dr = $dl.Download()
        $ready = New-Object -ComObject Microsoft.Update.UpdateColl
        $readyIds = New-Object System.Collections.ArrayList
        for ($i = 0; $i -lt $todo.Count; $i++) {
            $u = $todo.Item($i)
            if ($u.IsDownloaded) { [void]$ready.Add($u); [void]$readyIds.Add($todoIds[$i]) }
            else { $x = $dr.GetUpdateResult($i); __item $todoIds[$i] $u 'download' ([int]$x.ResultCode) $x.HResult $false }
        }
        if ($ready.Count -gt 0) {
            $inst = $session.CreateUpdateInstaller()
            try { $inst.AllowSourcePrompts = $false } catch { }
            $inst.Updates = $ready
            $ir = $inst.Install()
            $res.Reboot = [bool]$ir.RebootRequired
            for ($i = 0; $i -lt $ready.Count; $i++) {
                $y = $ir.GetUpdateResult($i)
                __item $readyIds[$i] $ready.Item($i) 'install' ([int]$y.ResultCode) $y.HResult $y.RebootRequired
            }
        }
    }
} catch {
    $e = $_.Exception
    while ($e.InnerException) { $e = $e.InnerException }
    $res.Error = ([string]$e.Message -replace '\s+', ' ')
    $res.HResult = '0x{0:X8}' -f $e.HResult
}
$res.Items = @($items)
$res.Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
$json = $res | ConvertTo-Json -Depth 5 -Compress
[IO.File]::WriteAllText($out + '.tmp', $json, (New-Object Text.UTF8Encoding $false))
Move-Item -Force -LiteralPath ($out + '.tmp') -Destination $out
";
    }

    /// <summary>
    /// Runs on the server in the admin session (WinRM or local). Returns one JSON envelope:
    /// { ResultJson, Error, HResult, Timeout, Started, Run, Earlier: [{ Run, Json }] }.
    /// - One run per server: a global mutex held for the whole run, and no start while an older task still runs.
    /// - Staging in %windir%\SSM-WU (only admins can create there): the folder must be a real folder owned by Administrators
    ///   or SYSTEM; its ACL is reset to those two before every run. Only regular files named wu-&lt;32 hex&gt;.* are read or
    ///   deleted, never anything else (re-review M15-03).
    /// - Results of other runs stay on the server for 7 days and are returned as Earlier every time; the tool writes each
    ///   run ID to the history once (data\updates\late-seen.txt), so a lost answer is retried, never lost.
    /// - Polling only counts a confirmed state: a scheduler query error never ends the wait or removes a task.
    /// - On timeout, or any error after the start, the task and its files stay: the install may still run.
    /// </summary>
    internal const string Wrapper = @"
function __wuinst($b64, $minutes) {
    $ErrorActionPreference = 'Stop'
    $tp = '" + TaskPath + @"'
    $earlier = New-Object System.Collections.ArrayList
    $mtx = $null
    $g = $null
    $started = $false
    try {
        $mtx = New-Object System.Threading.Mutex($false, 'Global\ServerSoftwareManager-WU')
        $got = $false
        try { $got = $mtx.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if (-not $got) { $mtx.Dispose(); $mtx = $null; return (ConvertTo-Json -Compress -InputObject @{ Error = 'Auf dem Server läuft bereits eine Update-Installation dieses Tools' }) }

        $mine = @(Get-ScheduledTask | Where-Object { $_.TaskPath -eq $tp -and $_.TaskName -like 'SSM-WU-*' })
        if (@($mine | Where-Object { [string]$_.State -eq 'Running' -or [string]$_.State -eq 'Queued' }).Count -gt 0) {
            return (ConvertTo-Json -Compress -InputObject @{ Error = 'Auf dem Server läuft noch eine frühere Update-Installation dieses Tools (Zeitlimit überschritten), später erneut versuchen' })
        }

        $adm = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-32-544'
        $sys = New-Object System.Security.Principal.SecurityIdentifier 'S-1-5-18'
        $root = Join-Path $env:windir 'SSM-WU'
        if (Test-Path -LiteralPath $root) {
            $it = Get-Item -LiteralPath $root -Force
            if (-not $it.PSIsContainer -or ($it.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                return (ConvertTo-Json -Compress -InputObject @{ Error = ""Ablageordner $root ist kein normaler Ordner (Verknüpfung?): nichts installiert"" })
            }
            $own = (Get-Acl -LiteralPath $root).GetOwner([System.Security.Principal.SecurityIdentifier])
            if ($own -ne $adm -and $own -ne $sys) {
                return (ConvertTo-Json -Compress -InputObject @{ Error = ""Ablageordner $root gehört nicht Administratoren oder SYSTEM: nichts installiert"" })
            }
        } else { New-Item -ItemType Directory -Path $root | Out-Null }
        $acl = New-Object System.Security.AccessControl.DirectorySecurity
        $acl.SetOwner($adm)
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in @($adm, $sys)) {
            $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
        }
        Set-Acl -LiteralPath $root -AclObject $acl

        # Own artifacts only: regular files named wu-<32 hex>.ps1/.json/.json.tmp, owned by Administrators or SYSTEM
        $files = @(Get-ChildItem -LiteralPath $root -Force -File | Where-Object {
            $_.Name -match '^wu-[0-9a-f]{32}\.(ps1|json|json\.tmp)$' -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
            @($adm, $sys) -contains (Get-Acl -LiteralPath $_.FullName).GetOwner([System.Security.Principal.SecurityIdentifier]) })
        foreach ($f in $files) {
            if ($f.LastWriteTime -lt (Get-Date).AddDays(-7)) { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue; continue }
            if ($f.Name -like '*.json') { [void]$earlier.Add(@{ Run = $f.Name.Substring(3, 32); Json = [IO.File]::ReadAllText($f.FullName) }) }
            elseif ($f.Name -like '*.ps1') { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction SilentlyContinue }
        }
        foreach ($t in $mine) { Unregister-ScheduledTask -TaskName $t.TaskName -TaskPath $tp -Confirm:$false }

        $g = [guid]::NewGuid().ToString('N')
        $ps1 = Join-Path $root ('wu-' + $g + '.ps1')
        $out = [IO.Path]::ChangeExtension($ps1, '.json')
        $name = 'SSM-WU-' + $g
        [IO.File]::WriteAllText($ps1, [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64)), (New-Object Text.UTF8Encoding $true))
        $exe = Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $a = New-ScheduledTaskAction -Execute $exe -Argument ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""' + $ps1 + '""')
        $p = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\SYSTEM' -LogonType ServiceAccount -RunLevel Highest
        # No time limit on the task: Windows must never stop an install half way (safety rule)
        $s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew
        Register-ScheduledTask -TaskName $name -TaskPath $tp -Action $a -Principal $p -Settings $s -Force | Out-Null
        Start-ScheduledTask -TaskName $name -TaskPath $tp | Out-Null
        $started = $true
        $end = (Get-Date).AddMinutes($minutes)
        $idle = 0
        while (-not (Test-Path -LiteralPath $out)) {
            if ((Get-Date) -gt $end) {
                return (ConvertTo-Json -Compress -Depth 4 -InputObject @{ Timeout = $true; Started = $true; Run = $g; Earlier = @($earlier)
                    Error = ""Zeitlimit ($minutes Minuten): die Installation läuft evtl. noch, das Ergebnis wird beim nächsten Lauf nachgetragen"" })
            }
            Start-Sleep -Seconds 15
            # Only a successful query counts; a scheduler error leaves the wait running (re-review M15-03)
            $known = $true
            $tk = $null
            try { $tk = @(Get-ScheduledTask | Where-Object { $_.TaskPath -eq $tp -and $_.TaskName -eq $name }) | Select-Object -First 1 } catch { $known = $false }
            if (-not $known) { continue }
            $st = if ($tk) { [string]$tk.State } else { '' }
            if ($st -ne 'Running' -and $st -ne 'Queued' -and -not (Test-Path -LiteralPath $out)) { $idle++ } else { $idle = 0 }
            if ($idle -ge 3) {
                $why = 'Geplante Aufgabe nicht mehr vorhanden'
                if ($tk) {
                    $why = 'Geplante Aufgabe ohne Ergebnis beendet'
                    try { $why += ' (0x{0:X8})' -f (Get-ScheduledTaskInfo -TaskName $name -TaskPath $tp).LastTaskResult } catch { }
                    Unregister-ScheduledTask -TaskName $name -TaskPath $tp -Confirm:$false -ErrorAction SilentlyContinue
                }
                Remove-Item -LiteralPath $ps1 -Force -ErrorAction SilentlyContinue
                # The task ran (or vanished): updates may be installed, so the result is open, never 'failed' (self-review M15-03)
                return (ConvertTo-Json -Compress -Depth 4 -InputObject @{ Error = $why; Started = $true; Run = $g; Earlier = @($earlier) })
            }
        }
        $json = [IO.File]::ReadAllText($out)
        Unregister-ScheduledTask -TaskName $name -TaskPath $tp -Confirm:$false -ErrorAction SilentlyContinue
        # The result file stays (7 days): if this answer is lost, the next run returns it as Earlier
        Remove-Item -LiteralPath $ps1 -Force -ErrorAction SilentlyContinue
        return (ConvertTo-Json -Compress -Depth 4 -InputObject @{ ResultJson = $json.Trim(); Run = $g; Earlier = @($earlier) })
    } catch {
        # After the start the task and its files stay: the end state is unknown and comes back as Earlier later
        return (ConvertTo-Json -Compress -Depth 4 -InputObject @{ Error = ([string]$_.Exception.Message -replace '\s+', ' '); HResult = ('0x{0:X8}' -f $_.Exception.HResult)
            Started = $started; Run = $g; Earlier = @($earlier) })
    } finally {
        if ($mtx) { try { $mtx.ReleaseMutex() } catch { }; $mtx.Dispose() }
    }
}
";

    /// <summary>Installs per server, at most MaxParallelInstalls at once. Cancel only stops servers not yet started.</summary>
    public static async Task InstallAsync(IReadOnlyList<UpdateInstallJob> jobs, AppSettings settings, SessionCredential? cred,
        IProgress<UpdateInstallResult> progress, CancellationToken ct, DateTime? notAfter = null)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, settings.MaxParallelInstalls));
        var tasks = jobs.Select(async job =>
        {
            try { await gate.WaitAsync(ct); }
            catch (OperationCanceledException)
            {
                progress.Report(NotStarted(job, "Abbruch vor dem Start"));
                return;
            }
            try
            {
                if (ct.IsCancellationRequested) { progress.Report(NotStarted(job, "Abbruch vor dem Start")); return; }
                // The shared change gate again right before dispatch: clients and unknown OS never (review M15-03)
                if (ChangeGate.Refusal(job.Server) is string why) { progress.Report(NotStarted(job, why)); return; }
                // M9-12: one change per server across processes (maintenance window, reboot countdown, second tool)
                using var serverLock = ServerLock.TryAcquire(job.Server.HostName);
                if (serverLock == null) { progress.Report(NotStarted(job, "anderer Lauf ändert diesen Server gerade (Wartungsfenster, Neustart oder zweites Tool)")); return; }
                // M15-05: a maintenance window starts no server after its latest end, also after waiting for a slot (final review)
                if (notAfter is DateTime end && DateTime.Now > end) { progress.Report(NotStarted(job, "nach „Spätestens bis“ nicht mehr begonnen")); return; }
                // A started run is never cancelled (safety rule): CancellationToken.None from here on
                progress.Report(await RunOneAsync(job, settings, cred));
            }
            catch (Exception ex)
            {
                Log.Error($"{job.Server.Name}: Update-Installation", ex);
                progress.Report(Parse(null, job, ex.Message.Split('\n')[0].Trim()));
            }
            finally { gate.Release(); }
        }).ToList();
        await Task.WhenAll(tasks);
    }

    private static UpdateInstallResult NotStarted(UpdateInstallJob job, string reason) => new()
    {
        Server = job.Server,
        NotStarted = true,
        Items = job.Updates.Select(u => new UpdateItemResult(u.UpdateId ?? "", u.Kb, u.Title, UpdateOutcome.NotRun, reason)).ToList(),
    };

    private static async Task<UpdateInstallResult> RunOneAsync(UpdateInstallJob job, AppSettings settings, SessionCredential? cred)
    {
        var srv = job.Server;
        var minutes = Math.Clamp(settings.UpdateInstallTimeoutMinutes, 10, 720);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(BuildTaskScript(job.Updates.Select(u => u.UpdateId!))));
        var local = LocalHost.IsLocal(srv.HostName);
        var useSsl = srv.WinRmHttp != true && srv.WinRmHttps == true;
        var args = WindowsPowerShell.Quote(b64) + ", " + minutes;
        var script = WindowsPowerShell.Prelude(local ? null : cred) + @"
$__b = [scriptblock]::Create(@'
" + Wrapper + @"
__wuinst @args
'@)
try {
" + (local
    ? "    $r = & $__b " + args.Replace(", ", " ") + "\n"
    : "    $p = @{ ComputerName = " + WindowsPowerShell.Quote(srv.HostName) + "; UseSSL = $" + (useSsl ? "true" : "false") +
      "; ErrorAction = 'Stop'; SessionOption = (New-PSSessionOption -OpenTimeout 15000 -OperationTimeout " + ((minutes + 10) * 60000L) + ") }\n" +
      "    if ($__cred) { $p.Credential = $__cred }\n" +
      "    $r = Invoke-Command @p -ScriptBlock $__b -ArgumentList " + args + "\n") + @"
    [Console]::Out.WriteLine('##RES##' + [string](@($r)[-1]))
} catch {
    [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\s+', ' '))
}
";
        string? res = null, err = null;
        var run = await WindowsPowerShell.RunAsync(script, settings, local ? null : cred, line =>
        {
            if (line.StartsWith("##RES##", StringComparison.Ordinal)) res = line[7..];
            else if (line.StartsWith("##ERR##", StringComparison.Ordinal)) err = line[7..];
        }, TimeSpan.FromMinutes(minutes + 15), CancellationToken.None);
        if (run.StdErr.Trim().Length > 0) Log.Error($"{srv.Name}: Update-Installation stderr: " + run.StdErr.Trim());
        if (res != null) return ParseEnvelope(res, job);
        // No envelope: the connection broke or the observer was stopped, perhaps after the task started. The end state is
        // unknown, never "failed" (re-review M15-03); the next run returns the result as Earlier.
        var lost = Parse(null, job, run.Killed ? "Zeitlimit überschritten: die Installation läuft evtl. noch auf dem Server"
            : "Verbindung ohne Ergebnis beendet: " + (err ?? (run.StdErr.Trim().Length > 0 ? run.StdErr.Trim().Split('\n')[0].Trim() : "keine Antwort vom Server")),
            unknown: true);
        lost.Pending = true;
        return lost;
    }

    // ---------- pure part (self-test) ----------

    private sealed class RawResult
    {
        public List<RawItem>? Items { get; set; }
        public string? Error { get; set; }
        public string? HResult { get; set; }
        public bool Reboot { get; set; }
        public double Seconds { get; set; }
    }

    private sealed class RawEnvelope
    {
        public string? ResultJson { get; set; }
        public string? Error { get; set; }
        public string? HResult { get; set; }
        public bool Timeout { get; set; }
        public bool Started { get; set; }
        public string? Run { get; set; }
        public List<RawEarlier>? Earlier { get; set; }
    }

    private sealed class RawEarlier
    {
        public string? Run { get; set; }
        public string? Json { get; set; }
    }

    private sealed class RawItem
    {
        public string? Id { get; set; }
        public string? Kb { get; set; }
        public string? Title { get; set; }
        public string? Phase { get; set; }
        public int? Code { get; set; }
        public string? HResult { get; set; }
        public bool Reboot { get; set; }
    }

    private static readonly JsonSerializerOptions ParseOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// The server's JSON (or a transport error) as one result per requested update. An update the server did not
    /// mention keeps "keine Rückmeldung": nothing is counted as installed without the server saying so.
    /// </summary>
    /// <summary>The wrapper's envelope: the task result, or an error / timeout, plus results of older runs.</summary>
    public static UpdateInstallResult ParseEnvelope(string envelope, UpdateInstallJob job)
    {
        RawEnvelope? env;
        try { env = JsonSerializer.Deserialize<RawEnvelope>(envelope, ParseOptions); }
        catch (JsonException ex) { return Lost(Parse(null, job, "Antwort nicht lesbar: " + ex.Message.Split('\n')[0], unknown: true)); }
        if (env == null) return Lost(Parse(null, job, "keine Antwort vom Server", unknown: true));
        var afterStart = env.Timeout || env.Started;
        var result = env.ResultJson != null ? Parse(env.ResultJson, job, null)
            : afterStart ? Lost(Parse(null, job, HrText(env.HResult, env.Error ?? "Zeitlimit", "Fehler nach dem Start") + (env.Run != null ? $" (Lauf {env.Run})" : ""), unknown: true))
            : Parse(null, job, HrText(env.HResult, env.Error ?? "keine Antwort vom Server", "Fehler"));
        result.RunId = env.Run;
        // Each entry on its own: a broken one never spoils the current result (re-review M15-03)
        foreach (var e in env.Earlier ?? new())
        {
            if (e == null || string.IsNullOrWhiteSpace(e.Run) || e.Run == env.Run) continue;
            result.Late.Add(new LateResult(e.Run, LateSummary(e.Json)));
        }
        return result;

        static UpdateInstallResult Lost(UpdateInstallResult r) { r.Pending = true; return r; }
    }

    /// <summary>"KB1 installiert (Neustart nötig); KB2 Download fehlgeschlagen …" for an older run's result.</summary>
    public static string LateSummary(string? json)
    {
        RawResult? raw = null;
        try { if (json != null) raw = JsonSerializer.Deserialize<RawResult>(json, ParseOptions); }
        catch (JsonException) { }
        if (raw == null) return "Ergebnis nicht lesbar";
        var parts = (raw.Items ?? new()).Where(i => i != null).Select(i =>
        {
            var (o, d) = Outcome(i);
            var name = string.IsNullOrEmpty(i.Kb) ? i.Id : i.Kb;
            return o switch
            {
                UpdateOutcome.Installed => $"{name} installiert",
                UpdateOutcome.InstalledReboot => $"{name} installiert (Neustart nötig)",
                _ => $"{name} {d}",
            };
        }).ToList();
        // Run-level diagnostics too: an error after some items, the overall reboot flag (re-review M15-03)
        if (raw.Error != null || raw.HResult != null) parts.Add(HrText(raw.HResult, raw.Error, "Fehler"));
        if (raw.Reboot) parts.Add("Neustart nötig");
        return parts.Count == 0 ? "keine Updates gemeldet" : string.Join("; ", parts);
    }

    // ---------- late results already in the history (deduplicated by run ID) ----------

    private static string SeenFile => Path.Combine(WindowsUpdateService.StoreDir, "late-seen.txt");
    private static readonly object SeenLock = new();

    public static bool IsLateSeen(string run)
    {
        lock (SeenLock)
        {
            try { return File.Exists(SeenFile) && File.ReadLines(SeenFile).Any(l => l.Trim() == run); }
            catch (Exception ex) { Log.Error("late-seen lesen", ex); return false; }
        }
    }

    public static void MarkLateSeen(string run)
    {
        lock (SeenLock)
        {
            try { Directory.CreateDirectory(WindowsUpdateService.StoreDir); File.AppendAllLines(SeenFile, new[] { run }); }
            catch (Exception ex) { Log.Error("late-seen schreiben", ex); }
        }
    }

    public static UpdateInstallResult Parse(string? json, UpdateInstallJob job, string? transportError, bool unknown = false)
    {
        var result = new UpdateInstallResult { Server = job.Server };
        RawResult? raw = null;
        if (transportError == null && json != null)
        {
            try { raw = JsonSerializer.Deserialize<RawResult>(json, ParseOptions); }
            catch (JsonException ex) { transportError = "Antwort nicht lesbar: " + ex.Message.Split('\n')[0]; }
        }
        if (raw == null && transportError == null) transportError = "keine Antwort vom Server";
        if (raw != null)
        {
            result.RebootRequired = raw.Reboot;
            result.Seconds = raw.Seconds;
            if (raw.Error != null || (raw.HResult != null && (raw.Items?.Count ?? 0) == 0))
                result.Error = HrText(raw.HResult, raw.Error, "Fehler");
        }
        else result.Error = transportError;

        var byId = (raw?.Items ?? new()).Where(i => i?.Id != null)
            .GroupBy(i => i.Id!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        foreach (var u in job.Updates)
        {
            var id = u.UpdateId ?? "";
            if (!byId.TryGetValue(id, out var it))
            {
                result.Items.Add(new(id, u.Kb, u.Title,
                    unknown ? UpdateOutcome.Unknown : result.Error != null ? UpdateOutcome.Failed : UpdateOutcome.NotRun,
                    result.Error ?? "keine Rückmeldung vom Server"));
                continue;
            }
            var (outcome, detail) = Outcome(it);
            result.Items.Add(new(id, string.IsNullOrEmpty(it.Kb) ? u.Kb : it.Kb!, string.IsNullOrEmpty(it.Title) ? u.Title : it.Title!, outcome, detail));
        }
        return result;
    }

    // WUA OperationResultCode: 0 not started, 1 in progress, 2 succeeded, 3 succeeded with errors, 4 failed, 5 aborted
    private static (UpdateOutcome, string?) Outcome(RawItem it) => it.Phase switch
    {
        "notfound" => (UpdateOutcome.NotOffered, "nicht mehr angeboten (schon installiert oder ersetzt)"),
        "eula" => (UpdateOutcome.Eula, "Lizenzbestätigung nötig – über Windows Update am Server installieren"),
        "download" => (UpdateOutcome.Failed, HrText(it.HResult, null, it.Code == 5 ? "Download abgebrochen" : "Download fehlgeschlagen")),
        "install" => it.Code switch
        {
            2 => (it.Reboot ? UpdateOutcome.InstalledReboot : UpdateOutcome.Installed, null),
            // "Succeeded with errors" is not a confirmed install (review M15-03): the rescan shows the truth
            3 => (UpdateOutcome.Unknown, HrText(it.HResult, null, "mit Fehlern beendet") + (it.Reboot ? " · Neustart nötig" : "") + " – Neusuche prüfen"),
            4 => (UpdateOutcome.Failed, HrText(it.HResult, null, "Installation fehlgeschlagen")),
            5 => (UpdateOutcome.Failed, HrText(it.HResult, null, "Installation abgebrochen")),
            _ => (UpdateOutcome.NotRun, "nicht ausgeführt"),
        },
        _ => (UpdateOutcome.NotRun, "keine Rückmeldung vom Server"),
    };

    /// <summary>"Download fehlgeschlagen: Update-Server nicht erreichbar (0x8024402C)"; unknown codes keep the code.</summary>
    public static string HrText(string? hresult, string? message, string what)
    {
        var code = (hresult ?? "").Trim().ToUpperInvariant();
        var hint = code switch
        {
            "0X8024402C" or "0X80244022" or "0X8024401C" or "0X80244010" or "0X80072EE2" or "0X80072EFD" or "0X80072EE7" or "0X8024402F"
                => "Update-Server nicht erreichbar",
            "0X80246007" or "0X80246008" => "Download nicht möglich (BITS oder Proxy prüfen)",
            "0X80070070" or "0X80240037" => "zu wenig Speicher",
            "0X80240016" or "0X8024001F" => "eine andere Installation läuft gerade",
            "0X80070005" => "Zugriff verweigert",
            "0X80070422" => "Dienst „Windows Update“ ist deaktiviert",
            "0X80240022" => "alle Updates fehlgeschlagen",
            "0X8024200D" => "Update unvollständig geladen",
            "0X80242014" => "Neustart ausstehend, Installation zurückgestellt",
            _ => null,
        };
        var hr = (hresult ?? "").Trim();
        if (hint != null) return $"{what}: {hint} ({hr})";
        var msg = string.IsNullOrWhiteSpace(message) ? "" : message!.Trim();
        if (msg.Length > 300) msg = msg[..300] + " …";
        if (hr.Length > 0) return $"{what} ({hr}){(msg.Length > 0 ? ": " + msg : "")}";
        return msg.Length > 0 ? msg : what;
    }

    /// <summary>Why a device gets no install at all, or null. Clients never (M19); this PC only when the tool runs as admin.</summary>
    public static string? TargetSkipReason(ServerInfo s, bool demo, bool elevated)
    {
        if (s.IsClient) return "Client: Updates nur suchen und anzeigen, nie installieren";
        // Unknown OS (e.g. a manual host before its first scan) is refused like every other change (review M15-03)
        if (ChangeGate.Refusal(s) is string gate) return gate;
        if (LocalHost.IsLocal(s.HostName))
            return demo || elevated ? null : "dieser PC: Tool als Administrator starten";
        return s.Status == ServerStatus.WinRm ? null : "nur per WinRM möglich (\"Erreichbarkeit prüfen\")";
    }

    /// <summary>
    /// Pre-check (M6 rules: free disk for 3 × the max download plus the minimum, pending reboot). RebootOnly: the
    /// server only fails because of a pending reboot, so the owner's tick can still include it.
    /// </summary>
    public static (bool Install, bool RebootOnly, string? Reason) Precheck(PreInstallFacts? facts, long bytes, PreInstallOptions opt)
    {
        var strict = PreInstallCheck.Evaluate(facts, bytes, false, null,
            new PreInstallOptions { MinFreeBytes = opt.MinFreeBytes, AllowPendingReboot = false });
        if (strict.Install) return (true, false, null);
        var loose = PreInstallCheck.Evaluate(facts, bytes, false, null,
            new PreInstallOptions { MinFreeBytes = opt.MinFreeBytes, AllowPendingReboot = true });
        return loose.Install ? (false, true, strict.Reason) : (false, false, loose.Reason);
    }

    /// <summary>Total of the max download sizes (the pre-check needs a size; WUA only knows "up to").</summary>
    public static long TotalSize(IEnumerable<MissingUpdate> updates) => updates.Sum(u => Math.Max(0, u.SizeBytes));

    /// <summary>
    /// Result dialog rows: one row per server and outcome, "SRV-DC01 · KB1, KB2". Reasons: failure text, "Installiert ·
    /// Neustart nötig", "Installiert", or why it was not installed.
    /// </summary>
    public static List<ResultLine> ResultLines(IEnumerable<UpdateInstallResult> results)
    {
        var lines = new List<ResultLine>();
        foreach (var r in results)
            foreach (var g in r.Items.GroupBy(i => (i.Outcome, Detail: i.Detail ?? "")))
            {
                var (tone, reason) = g.Key.Outcome switch
                {
                    UpdateOutcome.Failed => (DialogTone.Error, g.Key.Detail.Length > 0 ? g.Key.Detail : "fehlgeschlagen"),
                    UpdateOutcome.InstalledReboot => (DialogTone.Warn, "Installiert · Neustart nötig"),
                    UpdateOutcome.Unknown => (DialogTone.Warn, "Ergebnis offen: " + (g.Key.Detail.Length > 0 ? g.Key.Detail : "unbekannt")),
                    UpdateOutcome.Installed => (DialogTone.Ok, "Installiert" + (g.Key.Detail.Length > 0 ? " · " + g.Key.Detail : "")),
                    _ => (DialogTone.Neutral, g.Key.Detail.Length > 0 ? g.Key.Detail : "nicht installiert"),
                };
                lines.Add(new ResultLine(tone, reason, $"{r.Server.Name} · {string.Join(", ", g.Select(i => i.Kb.Length > 0 ? i.Kb : i.Title))}"));
            }
        return lines;
    }
}
