using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>What the server reported before a reboot. Null = could not be checked.</summary>
public sealed class RebootCheck
{
    /// <summary>An update install of this tool (M15-03) is running: SSM-WU task Running/Queued or its mutex owned.</summary>
    public bool? WuBusy { get; set; }
    /// <summary>Windows Installer runs a transaction (Global\_MSIExecute owned by someone).</summary>
    public bool? MsiBusy { get; set; }
    /// <summary>Logged-on user sessions (quser), null when unreadable.</summary>
    public int? Users { get; set; }
    /// <summary>Win32_OperatingSystem.ProductType of the machine that answered: 1 workstation, 2 DC, 3 server.</summary>
    public int? ProductType { get; set; }
    /// <summary>Computer name of the machine that answered (identity, not the inventory record).</summary>
    public string? Name { get; set; }
    /// <summary>Last boot (server UTC) before the request: the wait needs a newer one when the request time is unknown.</summary>
    public DateTime? Boot { get; set; }
    public string? Error { get; set; }
}

/// <summary>Answer of the reboot request. ServerUtc: server clock at the request, the wait compares the boot time with it.</summary>
public sealed class RebootRequest
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public DateTime? ServerUtc { get; set; }
    /// <summary>The server refused before shutdown.exe ran (busy, identity): nothing changed.</summary>
    public bool Refused { get; set; }
    /// <summary>No readable answer after the request was sent: the reboot may have been requested.</summary>
    public bool Uncertain { get; set; }
}

public enum RebootWait { Waiting, Back, Timeout }

/// <summary>
/// M15-04: restarts one server on the owner's request (never automatically, safety rule). Busy and identity check,
/// then shutdown.exe /r with a 60 s warning and an event-log comment, then the tool waits for a newer boot time.
/// </summary>
public static class RebootService
{
    public const int DelaySeconds = 60;
    public const int WaitMinutes = 20;
    public const int PollSeconds = 15;
    /// <summary>Earliest "back": countdown plus two minutes.</summary>
    public static readonly TimeSpan MinWait = TimeSpan.FromSeconds(DelaySeconds) + TimeSpan.FromMinutes(2);

    /// <summary>Null = reboot allowed. Clients, unknown OS, the own PC and non-WinRM machines never.</summary>
    public static string? TargetRefusal(ServerInfo s, bool rebootRunning)
    {
        if (rebootRunning || s.IsRebooting) return "Neustart läuft bereits";
        if (ChangeGate.Refusal(s) is string why) return why;
        if (LocalHost.IsLocal(s.HostName)) return "eigener PC: das Tool startet ihn nicht neu";
        if (s.Status != ServerStatus.WinRm) return "nur per WinRM möglich (\"Erreichbarkeit prüfen\")";
        return null;
    }

    /// <summary>Null = no reason to refuse. Unknown states refuse too: a running install is never interrupted.</summary>
    public static string? BusyReason(RebootCheck c, string adminPc)
    {
        if (c.Error != null) return "Prüfung fehlgeschlagen: " + c.Error;
        // The machine that answered decides, not the inventory record (stale entry, DNS alias; review M15-04)
        if (c.ProductType == null) return "Servertyp nicht prüfbar";
        if (c.ProductType == 1) return "Client (laut Rechner selbst): kein Neustart";
        if (string.IsNullOrWhiteSpace(c.Name)) return "Rechnername nicht prüfbar";
        if (string.Equals(c.Name, adminPc, StringComparison.OrdinalIgnoreCase)) return "eigener PC: das Tool startet ihn nicht neu";
        if (c.WuBusy == true) return "Update-Installation des Tools läuft";
        if (c.WuBusy == null) return "laufende Update-Installation nicht prüfbar";
        if (c.MsiBusy == true) return "Windows Installer ist beschäftigt";
        if (c.MsiBusy == null) return "Windows Installer nicht prüfbar";
        return null;
    }

    /// <summary>Windows user name for the event-log comment: letters, digits and . _ - \ @ space only, at most 64 chars.</summary>
    public static string SafeUser(string? user)
    {
        var s = new string((user ?? "").Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '\\' or '@' or ' ').ToArray()).Trim();
        if (s.Length > 64) s = s[..64];
        return s.Length == 0 ? "unbekannt" : s;
    }

    public static string Comment(string? user) => "ServerSoftwareManager: Neustart durch " + SafeUser(user);

    /// <summary>
    /// Pure: Back when the server booted after the reference (server clock both): the request time, or, when the
    /// answer was lost, the boot time seen before the request (review M15-04). Timeout after WaitMinutes.
    /// </summary>
    public static RebootWait Evaluate(DateTime? requestedServerUtc, DateTime? bootBeforeUtc, DateTime requestedLocalUtc, DateTime nowUtc, DateTime? bootServerUtc,
        TimeSpan? minWait = null)
    {
        // Never "back" before the countdown can have run out: a boot seen earlier (e.g. between check and request with a
        // lost answer) must not lift the install lock while shutdown.exe still counts down (re-review M15-04)
        if (nowUtc - requestedLocalUtc < (minWait ?? MinWait)) return RebootWait.Waiting;
        var reference = requestedServerUtc ?? bootBeforeUtc;
        if (reference is DateTime r && bootServerUtc is DateTime b && b > r) return RebootWait.Back;
        return nowUtc - requestedLocalUtc > TimeSpan.FromMinutes(WaitMinutes) ? RebootWait.Timeout : RebootWait.Waiting;
    }

    /// <summary>Remote part shared by check and request: identity and busy state of the server as a hashtable.</summary>
    private const string BusyFunc = @"
function __busy {
    $o = @{ WuBusy = $null; MsiBusy = $null; Users = $null; ProductType = $null; Name = $env:COMPUTERNAME; Boot = $null; Error = $null }
    try {
        $os = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
        $o.ProductType = [int]$os.ProductType
        $o.Boot = $os.LastBootUpTime.ToUniversalTime().ToString('o')
    } catch { }
    try {
        $t = @(Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskPath -eq '\ServerSoftwareManager\' -and $_.TaskName -like 'SSM-WU-*' -and ([string]$_.State -eq 'Running' -or [string]$_.State -eq 'Queued') })
        $o.WuBusy = ($t.Count -gt 0) -or (__mutex 'Global\ServerSoftwareManager-WU')
    } catch { }
    try { $o.MsiBusy = __mutex 'Global\_MSIExecute' } catch { }
    try {
        $q = @(quser 2>$null)
        if ($LASTEXITCODE -eq 0) { $o.Users = [Math]::Max(0, $q.Count - 1) }
    } catch { }
    return $o
}
# True when someone owns the named mutex; false when it does not exist or is free (probed without waiting, released
# at once); other errors throw, the caller then reports 'not checkable' (review M15-04: an open handle is not ownership)
function __mutex($n) {
    $m = $null
    try { $m = [System.Threading.Mutex]::OpenExisting($n) }
    catch {
        $e = $_.Exception
        if ($e.InnerException) { $e = $e.InnerException }
        if ($e -is [System.Threading.WaitHandleCannotBeOpenedException]) { return $false }
        throw
    }
    try {
        $got = $false
        try { $got = $m.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $got = $true }
        if ($got) { $m.ReleaseMutex(); return $false }
        return $true
    } finally { $m.Dispose() }
}
";

    public static string CheckBlock() => BusyFunc + @"
ConvertTo-Json -Compress -InputObject (__busy)
";

    /// <summary>
    /// Checks identity and busy state again right before shutdown.exe (an install may have started since the dialog),
    /// then requests the reboot. Unknown states refuse.
    /// </summary>
    public static string RequestBlock() => BusyFunc + @"
param($comment, $adminPc, $expected, $notAfter)
function __refuse($why) { ConvertTo-Json -Compress -InputObject @{ Ok = $false; Refused = $true; Error = $why } }
$b = __busy
if ($b.ProductType -ne 2 -and $b.ProductType -ne 3) { return (__refuse 'kein Server oder Servertyp nicht prüfbar') }
if (-not $b.Name -or $b.Name -eq $adminPc) { return (__refuse 'eigener PC oder Rechnername nicht prüfbar') }
if ($b.Name -ne $expected) { return (__refuse ('anderer Rechner als geprüft: ' + $b.Name)) }
if ($b.WuBusy -ne $false) { return (__refuse 'Update-Installation des Tools läuft oder nicht prüfbar') }
if ($b.MsiBusy -ne $false) { return (__refuse 'Windows Installer ist beschäftigt oder nicht prüfbar') }
if ($notAfter) {
    $end = [DateTime]::ParseExact($notAfter, 'o', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
    if ([DateTime]::UtcNow -gt $end.ToUniversalTime()) { return (__refuse 'Spätestens bis vorbei (Uhr des Servers)') }
}
$now = [DateTime]::UtcNow.ToString('o')
$out = & shutdown.exe /r /t " + DelaySeconds + @" /d p:2:17 /c $comment 2>&1
if ($LASTEXITCODE -ne 0) { return (ConvertTo-Json -Compress -InputObject @{ Ok = $false; Error = ('shutdown.exe Fehler ' + $LASTEXITCODE + ': ' + ((@($out) -join ' ') -replace '\s+', ' ').Trim()) }) }
ConvertTo-Json -Compress -InputObject @{ Ok = $true; ServerUtc = $now }
";

    public const string BootBlock = @"
ConvertTo-Json -Compress -InputObject @{ Boot = (Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).LastBootUpTime.ToUniversalTime().ToString('o') }
";

    // `param` must be the first statement of a script block: move it in front of the functions
    public static string ToScriptBlock(string body)
    {
        var i = body.IndexOf("\nparam(", StringComparison.Ordinal);
        if (i < 0) return body;
        var end = body.IndexOf('\n', i + 1);
        return body.Substring(i + 1, end - i) + body.Remove(i, end - i);
    }

    public static async Task<RebootCheck> CheckAsync(ServerInfo s, AppSettings settings, SessionCredential? cred, CancellationToken ct)
    {
        try
        {
            var (res, err) = await RunRemoteAsync(s, CheckBlock(), null, 60000, TimeSpan.FromSeconds(90), settings, cred, ct);
            return res != null ? ParseCheck(res) : new RebootCheck { Error = err ?? "keine Antwort vom Server" };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Error($"{s.Name}: Neustart-Prüfung", ex);
            return new RebootCheck { Error = ex.Message.Split('\n')[0].Trim() };
        }
    }

    /// <param name="notAfterUtc">M15-05: the maintenance window's latest end; the server refuses after it by its own clock (final review).</param>
    public static async Task<RebootRequest> RequestAsync(ServerInfo s, string? user, string expectedName, AppSettings settings, SessionCredential? cred,
        DateTime? notAfterUtc = null)
    {
        try
        {
            // Once sent, the request is never cancelled (safety rule)
            var args = WindowsPowerShell.Quote(Comment(user)) + ", " + WindowsPowerShell.Quote(Environment.MachineName) + ", " + WindowsPowerShell.Quote(expectedName)
                       + ", " + WindowsPowerShell.Quote(notAfterUtc?.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture) ?? "");
            var (res, err) = await RunRemoteAsync(s, RequestBlock(), args, 60000, TimeSpan.FromSeconds(90), settings, cred, CancellationToken.None);
            return res != null ? ParseRequest(res) : new RebootRequest { Error = err ?? "keine Antwort vom Server", Uncertain = true };
        }
        catch (Exception ex)
        {
            // The local runner failed; whether the remote part ran is unknown
            Log.Error($"{s.Name}: Neustart anfordern", ex);
            return new RebootRequest { Error = ex.Message.Split('\n')[0].Trim(), Uncertain = true };
        }
    }

    /// <summary>Last boot time (server UTC), null while the server does not answer.</summary>
    public static async Task<DateTime?> ReadBootAsync(ServerInfo s, AppSettings settings, SessionCredential? cred)
    {
        try
        {
            var (res, _) = await RunRemoteAsync(s, BootBlock, null, 20000, TimeSpan.FromSeconds(45), settings, cred, CancellationToken.None);
            return ParseBoot(res);
        }
        catch (Exception ex)
        {
            Log.Error($"{s.Name}: Startzeit lesen", ex);
            return null;
        }
    }

    private static async Task<(string? Res, string? Err)> RunRemoteAsync(ServerInfo s, string block, string? arg, long opTimeoutMs,
        TimeSpan timeout, AppSettings settings, SessionCredential? cred, CancellationToken ct)
    {
        var useSsl = s.WinRmHttp != true && s.WinRmHttps == true;
        var script = WindowsPowerShell.Prelude(cred) + @"
$__b = [scriptblock]::Create(@'
" + ToScriptBlock(block) + @"
'@)
try {
    $p = @{ ComputerName = " + WindowsPowerShell.Quote(s.HostName) + "; UseSSL = $" + (useSsl ? "true" : "false") +
            "; ErrorAction = 'Stop'; SessionOption = (New-PSSessionOption -OpenTimeout 15000 -OperationTimeout " + opTimeoutMs + ") }\n" +
            "    if ($__cred) { $p.Credential = $__cred }\n" +
            "    $r = Invoke-Command @p -ScriptBlock $__b" + (arg != null ? " -ArgumentList " + arg : "") + @"
    [Console]::Out.WriteLine('##RES##' + [string](@($r)[-1]))
} catch {
    [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\s+', ' '))
}
";
        string? res = null, err = null;
        var run = await WindowsPowerShell.RunAsync(script, settings, cred, line =>
        {
            if (line.StartsWith("##RES##", StringComparison.Ordinal)) res = line[7..];
            else if (line.StartsWith("##ERR##", StringComparison.Ordinal)) err = line[7..];
        }, timeout, ct);
        if (run.StdErr.Trim().Length > 0) Log.Error($"{s.Name}: Neustart stderr: " + run.StdErr.Trim());
        if (res == null && err == null && run.Killed) err = "Zeitlimit überschritten";
        return (res, err);
    }

    // ---------- pure part (self-test) ----------

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static RebootCheck ParseCheck(string? json)
    {
        try
        {
            var c = JsonSerializer.Deserialize<RebootCheck>(json ?? "", Json) ?? new RebootCheck { Error = "leere Antwort" };
            if (c.Boot is DateTime b) c.Boot = b.ToUniversalTime();
            return c;
        }
        catch (JsonException)
        {
            return new RebootCheck { Error = "unlesbare Antwort" };
        }
    }

    public static RebootRequest ParseRequest(string? json)
    {
        try
        {
            var r = JsonSerializer.Deserialize<RebootRequest>(json ?? "", Json) ?? new RebootRequest { Error = "leere Antwort", Uncertain = true };
            if (r.ServerUtc is DateTime t) r.ServerUtc = t.ToUniversalTime();
            if (!r.Ok && r.Error == null) { r.Error = "ohne Meldung"; r.Uncertain = true; }
            return r;
        }
        catch (JsonException)
        {
            // The request may have reached shutdown.exe: unknown, not "failed"
            return new RebootRequest { Error = "unlesbare Antwort", Uncertain = true };
        }
    }

    public static DateTime? ParseBoot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("Boot", out var b) && b.ValueKind == JsonValueKind.String
                   && DateTime.TryParse(b.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)
                ? d.ToUniversalTime() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Row text while and after the wait.</summary>
    public static string StateText(RebootWait w, TimeSpan elapsed)
    {
        var min = Math.Max(0, (int)Math.Round(elapsed.TotalMinutes));
        return w switch
        {
            RebootWait.Back => $"Neustart: wieder online nach {min} min",
            RebootWait.Timeout => $"Neustart: nach {WaitMinutes} min keine neue Startzeit – bitte prüfen",
            _ => $"Neustart läuft … ({min} min)",
        };
    }
}
