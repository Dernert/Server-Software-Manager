using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

public sealed class EventRole
{
    /// <summary>Name des Windows-Features (Get-WindowsFeature), * erlaubt.</summary>
    public string Feature { get; set; } = "";
    public List<string> Logs { get; set; } = new();
}

public sealed class EventIgnore
{
    public string Provider { get; set; } = "";
    public int Id { get; set; }
    /// <summary>Optional: nur in diesem Protokoll.</summary>
    public string? Log { get; set; }
    public string? Note { get; set; }

    public bool Matches(EventGroup g) =>
        g.Id == Id && string.Equals(g.Provider, Provider, StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrEmpty(Log) || string.Equals(g.Log, Log, StringComparison.OrdinalIgnoreCase));
}

/// <summary>config/eventlogs.json plus eventlogs.local.json (eigene Ergänzungen, z. B. "Ausblenden" per Rechtsklick).</summary>
public sealed class EventLogConfig
{
    public List<string> Standard { get; set; } = new();
    public List<EventRole> Roles { get; set; } = new();
    public List<int> SecurityIds { get; set; } = new();
    public List<EventIgnore> Ignore { get; set; } = new();

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config", "eventlogs.json");
    public static string LocalPath => Path.Combine(AppContext.BaseDirectory, "config", "eventlogs.local.json");

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static EventLogConfig? Read(string path)
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<EventLogConfig>(File.ReadAllText(path), ReadOptions);
        }
        catch (Exception ex)
        {
            Log.Error($"{Path.GetFileName(path)} nicht lesbar ({path})", ex);
        }
        return null;
    }

    public static EventLogConfig Load()
    {
        var main = Read(FilePath) ?? new EventLogConfig { Standard = new() { "System", "Application", "Setup" } };
        var local = Read(LocalPath);
        if (local != null)
        {
            main.Standard = main.Standard.Concat(local.Standard ?? new()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            main.Roles = (local.Roles ?? new()).Concat(main.Roles ?? new()).ToList();
            main.SecurityIds = main.SecurityIds.Concat(local.SecurityIds ?? new()).Distinct().ToList();
            main.Ignore = (local.Ignore ?? new()).Concat(main.Ignore ?? new()).ToList();
        }
        main.Roles = (main.Roles ?? new()).Where(r => !string.IsNullOrWhiteSpace(r.Feature) && r.Logs is { Count: > 0 }).ToList();
        main.Ignore = (main.Ignore ?? new()).Where(i => !string.IsNullOrWhiteSpace(i.Provider)).ToList();
        // FilterHashtable verträgt höchstens 23 IDs
        main.SecurityIds = (main.SecurityIds ?? new()).Where(i => i > 0).Distinct().Take(23).ToList();
        return main;
    }

    /// <summary>Hängt eine Ausblende-Regel an eventlogs.local.json an (andere Einträge bleiben erhalten).</summary>
    public static void AddLocalIgnore(EventIgnore rule)
    {
        var local = Read(LocalPath) ?? new EventLogConfig();
        local.Ignore ??= new();
        if (local.Ignore.Any(i => i.Id == rule.Id && string.Equals(i.Provider, rule.Provider, StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(i.Log ?? "", rule.Log ?? "", StringComparison.OrdinalIgnoreCase)))
            return;
        local.Ignore.Add(rule);
        Directory.CreateDirectory(Path.GetDirectoryName(LocalPath)!);
        var tmp = LocalPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new
        {
            Standard = local.Standard is { Count: > 0 } ? local.Standard : null,
            Roles = local.Roles is { Count: > 0 } ? local.Roles : null,
            SecurityIds = local.SecurityIds is { Count: > 0 } ? local.SecurityIds : null,
            local.Ignore,
        }, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        File.Move(tmp, LocalPath, overwrite: true);
    }
}

/// <summary>
/// Liest Ereignisprotokolle (M18): Standardprotokolle, rollenspezifische Protokolle und ausgewählte Security-IDs.
/// Weg 1 WinRM (Filter auf dem Server, ein powershell.exe für alle), Weg 2 RPC vom Admin-PC (Get-WinEvent -ComputerName),
/// eigener Rechner lokal. Nur lesen. Ergebnis gruppiert nach Protokoll + Quelle + ID, Ablage data/events/&lt;server&gt;.json.
/// </summary>
public static class EventService
{
    public static string StoreDir => Path.Combine(AppContext.BaseDirectory, "data", "events");

    // Windows PowerShell 4/5.1. $cfg: Days, Max, Security, Standard, Roles, SecurityIds. $features: bekannte Features (für RPC).
    private const string Function = @"
function __ev($cfg, $target, $cred, $features) {
    $since = (Get-Date).AddDays(-[int]$cfg.Days)
    $max = [int]$cfg.Max
    $common = @{}
    if ($target) { $common.ComputerName = $target; if ($cred) { $common.Credential = $cred } }
    $feat = @($features | Where-Object { $_ })
    if (-not $target -and (Get-Command Get-WindowsFeature -ErrorAction SilentlyContinue)) {
        try { $feat = @(Get-WindowsFeature -ErrorAction Stop | Where-Object { $_.Installed } | ForEach-Object { [string]$_.Name }) } catch { }
    }
    $want = New-Object System.Collections.ArrayList
    $seen = @{}
    foreach ($l in @($cfg.Standard)) { if (-not $seen[$l]) { $seen[$l] = 1; [void]$want.Add(@{ Log = [string]$l; Reason = 'Standard'; Role = $false }) } }
    foreach ($r in @($cfg.Roles)) {
        $hit = $false
        foreach ($f in $feat) { if ($f -like [string]$r.Feature) { $hit = $true; break } }
        if (-not $hit) { continue }
        foreach ($l in @($r.Logs)) { if (-not $seen[$l]) { $seen[$l] = 1; [void]$want.Add(@{ Log = [string]$l; Reason = [string]$r.Feature; Role = $true }) } }
    }
    # Security nur einmal (auch wenn es zusätzlich unter Standard steht), immer mit den SecurityIds
    if ($cfg.Security -and @($cfg.SecurityIds).Count -gt 0 -and -not $seen['Security']) { $seen['Security'] = 1; [void]$want.Add(@{ Log = 'Security'; Reason = 'Sicherheit'; Role = $false }) }
    $want = @($want | Where-Object { $_.Log -ne 'Security' -or ($cfg.Security -and @($cfg.SecurityIds).Count -gt 0) })

    $logs = New-Object System.Collections.ArrayList
    $groups = @{}
    foreach ($w in $want) {
        $s = @{ Log = $w.Log; Reason = $w.Reason; Critical = 0; Errors = 0; Warnings = 0; Audit = 0; Truncated = $false; Error = $null }
        if ($w.Role) {
            # Rollenprotokoll fehlt auf diesem Server: still überspringen; andere Fehler (z. B. Zugriff) melden
            $lerr = $null
            $li = Get-WinEvent -ListLog $w.Log @common -ErrorAction SilentlyContinue -ErrorVariable lerr
            if (-not $li) {
                if ($lerr -and (@($lerr | Where-Object { [string]$_.FullyQualifiedErrorId -notlike 'NoMatchingLogsFound*' }).Count -gt 0)) {
                    $s.Error = 'kein Zugriff: ' + ([string]$lerr[0].Exception.Message -replace '\s+', ' '); [void]$logs.Add($s)
                }
                continue
            }
        }
        $isSec = $w.Log -eq 'Security'
        $f = @{ LogName = $w.Log; StartTime = $since }
        if ($isSec) { $f.Id = @($cfg.SecurityIds | ForEach-Object { [int]$_ }) } else { $f.Level = 1, 2, 3 }
        try {
            $ev = @(Get-WinEvent -FilterHashtable $f -MaxEvents $max @common -ErrorAction Stop)
        } catch {
            if ([string]$_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { $ev = @() }
            else { $s.Error = ([string]$_.Exception.Message -replace '\s+', ' '); [void]$logs.Add($s); continue }
        }
        if ($ev.Count -eq 0) {
            # FilterHashtable meldet auch bei fehlenden Rechten nur 'keine Treffer': Zugriff mit einem Eintrag prüfen
            try { [void](Get-WinEvent -LogName $w.Log -MaxEvents 1 @common -ErrorAction Stop) }
            catch {
                if ([string]$_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound*') {
                    $s.Error = 'kein Zugriff: ' + ([string]$_.Exception.Message -replace '\s+', ' '); [void]$logs.Add($s); continue
                }
            }
        }
        if ($ev.Count -ge $max) { $s.Truncated = $true }
        foreach ($e in $ev) {
            $lv = if ($isSec) { 0 } else { [int]$e.Level }
            switch ($lv) { 1 { $s.Critical++ } 2 { $s.Errors++ } 3 { $s.Warnings++ } 0 { $s.Audit++ } }
            # Stufe gehört zum Schlüssel: gleiche ID mit Fehler und Warnung ergibt zwei Gruppen
            $k = $w.Log + '|' + $e.ProviderName + '|' + $e.Id + '|' + $lv
            $g = $groups[$k]
            if (-not $g) {
                # neuester Eintrag zuerst: sein Text steht für die Gruppe
                $msg = ''
                try { $msg = [string]$e.Message } catch { }
                if ($msg.Length -gt 1000) { $msg = $msg.Substring(0, 1000) }
                $g = @{ Log = $w.Log; Provider = [string]$e.ProviderName; Id = [int]$e.Id; Level = $lv; Count = 0; First = $e.TimeCreated; Last = $e.TimeCreated; Message = $msg }
                $groups[$k] = $g
            }
            $g.Count++
            if ($e.TimeCreated -lt $g.First) { $g.First = $e.TimeCreated }
            if ($e.TimeCreated -gt $g.Last) { $g.Last = $e.TimeCreated }
        }
        [void]$logs.Add($s)
    }
    $out = @($groups.Values | ForEach-Object {
        @{ Log = $_.Log; Provider = $_.Provider; Id = $_.Id; Level = $_.Level; Count = $_.Count; Message = $_.Message
           First = if ($_.First) { ([datetime]$_.First).ToString('o') } else { $null }
           Last = if ($_.Last) { ([datetime]$_.Last).ToString('o') } else { $null } }
    })
    @{ Collected = (Get-Date).ToString('o'); Days = [int]$cfg.Days; Logs = @($logs); Groups = $out } | ConvertTo-Json -Depth 5 -Compress
}
";

    private static string ConfigJson(EventLogConfig c, AppSettings s) => JsonSerializer.Serialize(new
    {
        Days = Math.Clamp(s.EventDays, 1, 365),
        Max = Math.Clamp(s.EventMaxPerLog, 10, 20000),
        Security = s.EventSecurity,
        c.Standard,
        Roles = c.Roles.Select(r => new { r.Feature, r.Logs }),
        c.SecurityIds,
    });

    /// <summary>Liest alle Ziele. Gibt die Zahl der gemeldeten Ergebnisse zurück; bei Abbruch ohne Ausnahme.</summary>
    public static async Task<int> CollectAsync(IReadOnlyList<ServerInfo> servers, AppSettings settings, SessionCredential? cred,
        EventLogConfig config, IProgress<(ServerInfo Server, EventSnapshot Result)> progress, CancellationToken ct)
    {
        var reported = 0;
        var done = new ConcurrentDictionary<ServerInfo, bool>();
        void Report(ServerInfo s, EventSnapshot r)
        {
            if (!done.TryAdd(s, true)) return;
            Interlocked.Increment(ref reported);
            progress.Report((s, r));
        }
        var cfg = ConfigJson(config, settings);

        try
        {
            // 0. eigener Rechner lokal
            foreach (var srv in servers.Where(s => LocalHost.IsLocal(s.HostName)).ToList())
            {
                ct.ThrowIfCancellationRequested();
                var script = WindowsPowerShell.Prelude(null) + Function +
                             $"$__cfg = ConvertFrom-Json {WindowsPowerShell.Quote(cfg)}\n__ev $__cfg $null $null @()\n";
                string? json = null;
                var r = await WindowsPowerShell.RunAsync(script, settings, null,
                    line => { if (line.TrimStart().StartsWith("{")) json = line; }, TimeSpan.FromMinutes(10), ct);
                Report(srv, json != null ? Parse(json, "Lokal") : Failed("Lokal", "Keine Ausgabe. " + r.StdErr.Trim()));
            }

            // 1. WinRM im Batch
            var winRm = servers.Where(s => !done.ContainsKey(s) && (s.WinRmHttp == true || s.WinRmHttps == true)).ToList();
            var winRmErrors = winRm.Count > 0 ? await RunWinRmAsync(winRm, settings, cred, cfg, Report, ct) : new();

            // 2. RPC vom Admin-PC (Server ohne WinRM, oder WinRM fehlgeschlagen)
            var rpc = servers.Where(s => !done.ContainsKey(s) && (s.Rpc == true || winRmErrors.ContainsKey(s))).ToList();
            if (rpc.Count > 0) await RunRpcAsync(rpc, settings, cred, cfg, winRmErrors, Report, ct);

            foreach (var s in servers.Where(s => !done.ContainsKey(s)))
                Report(s, Failed("-", winRmErrors.TryGetValue(s, out var e) ? e : "Weder WinRM noch RPC erreichbar (\"Erreichbarkeit prüfen\")."));
        }
        catch (OperationCanceledException)
        {
            // Teilergebnis behalten
        }
        return reported;
    }

    private static EventSnapshot Failed(string method, string error) =>
        new() { Collected = DateTime.Now, Method = method, Error = Trim(error) };

    private static async Task<Dictionary<ServerInfo, string>> RunWinRmAsync(List<ServerInfo> servers, AppSettings settings,
        SessionCredential? cred, string cfg, Action<ServerInfo, EventSnapshot> report, CancellationToken ct)
    {
        var byHost = servers.GroupBy(s => s.HostName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        string List(IEnumerable<ServerInfo> l) => string.Join(",", l.Select(s => WindowsPowerShell.Quote(s.HostName)));
        var http = servers.Where(s => s.WinRmHttp == true).ToList();
        var https = servers.Where(s => s.WinRmHttp != true && s.WinRmHttps == true).ToList();

        // Konfiguration als JSON-Literal im Skriptblock: Quote verdoppelt ', das ist im Here-String-Text richtig für den späteren Parser.
        var remote = Function + $"$__cfg = ConvertFrom-Json {WindowsPowerShell.Quote(cfg)}\n__ev $__cfg $null $null @()\n";
        var script = WindowsPowerShell.Prelude(cred) + @"
$__remote = [scriptblock]::Create(@'
" + remote + @"
'@)
$__opt = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 600000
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
        var got = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var timeout = TimeSpan.FromMinutes(15 + servers.Count / Math.Max(1, settings.MaxParallel) * 5);
        var res = await WindowsPowerShell.RunAsync(script, settings, cred, line =>
        {
            if (TrySplit(line, "##RES##", out var host, out var payload) && byHost.TryGetValue(host, out var srv))
            {
                try
                {
                    report(srv, Parse(payload, "WinRM"));
                    got[host] = true;
                }
                catch (Exception ex)
                {
                    Log.Error($"{host}: Ereignis-Antwort nicht lesbar", ex);
                    errors[host] = "Antwort nicht lesbar: " + ex.Message;
                }
            }
            else if (TrySplit(line, "##ERR##", out host, out payload) && host.Length > 0)
            {
                errors.TryAdd(host, payload);
            }
        }, timeout, ct);
        if (res.StdErr.Trim().Length > 0) Log.Error("Ereignisse WinRM stderr: " + res.StdErr.Trim());
        ct.ThrowIfCancellationRequested();

        var result = new Dictionary<ServerInfo, string>();
        foreach (var s in servers.Where(s => !got.ContainsKey(s.HostName)))
            result[s] = errors.TryGetValue(s.HostName, out var e) ? Trim(e) : res.Killed ? "Zeitlimit überschritten" : "keine Antwort vom Server";
        return result;
    }

    private static async Task RunRpcAsync(List<ServerInfo> servers, AppSettings settings, SessionCredential? cred, string cfg,
        Dictionary<ServerInfo, string> winRmErrors, Action<ServerInfo, EventSnapshot> report, CancellationToken ct)
    {
        var byHost = servers.GroupBy(s => s.HostName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // Rollen über RPC nicht abfragbar: Features aus der Serverdoku (letzter Scan)
        var calls = string.Join("\n", servers.Select(s =>
        {
            var feats = string.Join(",", (s.SysInfo?.Features ?? new()).Select(f => WindowsPowerShell.Quote(f.Name)));
            var h = WindowsPowerShell.Quote(s.HostName);
            return $"try {{ $__r = __ev $__cfg {h} $__cred @({feats}); [Console]::Out.WriteLine('##RES##' + {h} + '|' + $__r) }} " +
                   $"catch {{ [Console]::Out.WriteLine('##ERR##' + {h} + '|' + ([string]$_.Exception.Message -replace '\\s+', ' ')) }}\n[Console]::Out.Flush()";
        }));
        var script = WindowsPowerShell.Prelude(cred) + Function + $"$__cfg = ConvertFrom-Json {WindowsPowerShell.Quote(cfg)}\n" + calls + "\n";

        var timeout = TimeSpan.FromMinutes(10 + servers.Count * 3);
        var res = await WindowsPowerShell.RunAsync(script, settings, cred, line =>
        {
            if (TrySplit(line, "##RES##", out var host, out var payload) && byHost.TryGetValue(host, out var srv))
            {
                try { report(srv, Parse(payload, "RPC")); }
                catch (Exception ex) { report(srv, Failed("RPC", "Antwort nicht lesbar: " + ex.Message)); }
            }
            else if (TrySplit(line, "##ERR##", out host, out payload) && byHost.TryGetValue(host, out srv))
            {
                var pre = winRmErrors.TryGetValue(srv, out var w) ? $"WinRM: {w} · " : "";
                report(srv, Failed("RPC", pre + "RPC: " + payload));
            }
        }, timeout, ct);
        if (res.StdErr.Trim().Length > 0) Log.Error("Ereignisse RPC stderr: " + res.StdErr.Trim());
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

    private static readonly JsonSerializerOptions ParseOptions = new() { PropertyNameCaseInsensitive = true };

    public static EventSnapshot Parse(string json, string method)
    {
        var snap = JsonSerializer.Deserialize<EventSnapshot>(json, ParseOptions) ?? throw new InvalidDataException("leer");
        snap.Method = method;
        snap.Logs ??= new();
        snap.Groups ??= new();
        return snap;
    }

    private static string Trim(string s) => s.Length > 400 ? s[..400] + " …" : s;

    // ---------- Ablage ----------

    private static string FileFor(ServerInfo s)
    {
        // Hostname ist eindeutig (Name kann bei manuellen Servern doppelt sein); Punkte bleiben erhalten
        var name = new string(s.HostName.ToLowerInvariant().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return Path.Combine(StoreDir, (name.Length == 0 ? "_" : name) + ".json");
    }

    public static void Save(ServerInfo s, EventSnapshot snap)
    {
        try
        {
            Directory.CreateDirectory(StoreDir);
            var path = FileFor(s);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error($"{s.Name}: Ereignisse speichern fehlgeschlagen", ex);
        }
    }

    public static void LoadAll(IEnumerable<ServerInfo> servers, EventLogConfig config)
    {
        foreach (var s in servers)
        {
            try
            {
                var path = FileFor(s);
                if (!File.Exists(path)) continue;
                var snap = JsonSerializer.Deserialize<EventSnapshot>(File.ReadAllText(path), ParseOptions);
                if (snap == null) continue;
                snap.Logs ??= new();
                snap.Groups ??= new();
                ApplyIgnore(snap, config);
                s.Events = snap;
            }
            catch (Exception ex)
            {
                Log.Error($"{s.Name}: Ereignisse nicht lesbar", ex);
            }
        }
    }

    /// <summary>Markiert Gruppen nach dem Rauschfilter (nicht gespeichert, wirkt sofort nach Änderung der Regeln).</summary>
    public static void ApplyIgnore(EventSnapshot snap, EventLogConfig config)
    {
        foreach (var l in snap.Logs) l.Hidden = new int[4];
        foreach (var g in snap.Groups)
        {
            g.Ignored = config.Ignore.Any(i => i.Matches(g));
            if (g.Ignored && g.Level is >= 0 and <= 3 && snap.Logs.FirstOrDefault(l => string.Equals(l.Log, g.Log, StringComparison.OrdinalIgnoreCase)) is { } log)
                log.Hidden[g.Level] += g.Count;
        }
    }
}
