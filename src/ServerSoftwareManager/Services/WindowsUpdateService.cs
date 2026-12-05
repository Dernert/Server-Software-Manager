using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// M15-01: searches the Windows updates a server is missing with the Windows Update Agent (COM) on the server itself,
/// over WinRM (one batch) or locally. Read-only: the update source stays as configured (WSUS or Microsoft Update),
/// nothing is downloaded or installed here.
/// </summary>
public static class WindowsUpdateService
{
    public static string StoreDir => Path.Combine(AppContext.BaseDirectory, "data", "updates");

    /// <summary>Microsoft Update service ID (registered when "updates for other Microsoft products" is on).</summary>
    public const string MicrosoftUpdateServiceId = "7971f918-a847-4430-9279-4a52d1efe18d";

    // Windows PowerShell 4/5.1, runs on the server. Software only (no drivers); hidden and installed ones excluded.
    // Preview/optional updates (BrowseOnly) are reported and dropped in C# (testable there).
    private const string Function = @"
function __wu {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $res = @{ Source = 'Windows Update'; WsusServer = $null; Updates = @(); Error = $null; HResult = $null; Seconds = 0; ResultCode = $null }
    try {
        $pol = Get-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -ErrorAction SilentlyContinue
        $au = Get-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' -ErrorAction SilentlyContinue
        if ($au -and [int]$au.UseWUServer -eq 1 -and $pol -and $pol.WUServer) { $res.Source = 'WSUS'; $res.WsusServer = [string]$pol.WUServer }
    } catch { }
    try {
        $session = New-Object -ComObject Microsoft.Update.Session
        $session.ClientApplicationID = 'ServerSoftwareManager'
        if ($res.Source -ne 'WSUS') {
            try {
                $sm = New-Object -ComObject Microsoft.Update.ServiceManager
                foreach ($s in $sm.Services) { if ([string]$s.ServiceID -eq '" + MicrosoftUpdateServiceId + @"' -and $s.IsDefaultAUService) { $res.Source = 'Microsoft Update' } }
            } catch { }
        }
        $searcher = $session.CreateUpdateSearcher()
        $r = $searcher.Search(""IsInstalled=0 and IsHidden=0 and Type='Software'"")
        $res.ResultCode = [int]$r.ResultCode
        $list = New-Object System.Collections.ArrayList
        foreach ($u in $r.Updates) {
            $rel = $null
            try { if ($u.LastDeploymentChangeTime) { $rel = ([datetime]$u.LastDeploymentChangeTime).ToString('o') } } catch { }
            $bo = $false
            try { $bo = [bool]$u.BrowseOnly } catch { }
            $reboot = $false
            try { $reboot = [int]$u.InstallationBehavior.RebootBehavior -ne 0 } catch { }
            [void]$list.Add(@{
                Kb = (@($u.KBArticleIDs | ForEach-Object { 'KB' + $_ }) -join ',')
                Title = [string]$u.Title
                Cats = @($u.Categories | ForEach-Object { [string]$_.CategoryID })
                Severity = [string]$u.MsrcSeverity
                Size = [long]$u.MaxDownloadSize
                Released = $rel
                Reboot = $reboot
                Id = [string]$u.Identity.UpdateID
                BrowseOnly = $bo
            })
        }
        $res.Updates = @($list)
    } catch {
        $e = $_.Exception
        while ($e.InnerException) { $e = $e.InnerException }
        $res.Error = ([string]$e.Message -replace '\s+', ' ')
        $res.HResult = '0x{0:X8}' -f $e.HResult
    }
    $res.Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1)
    $res | ConvertTo-Json -Depth 5 -Compress
}
";

    /// <summary>Searches all targets; returns the number of reported results. Cancel keeps the results so far.</summary>
    public static async Task<int> SearchAsync(IReadOnlyList<ServerInfo> servers, AppSettings settings, SessionCredential? cred,
        IProgress<(ServerInfo Server, UpdateSnapshot Result)> progress, CancellationToken ct)
    {
        var reported = 0;
        var done = new ConcurrentDictionary<ServerInfo, bool>();
        void Report(ServerInfo s, UpdateSnapshot r)
        {
            if (!done.TryAdd(s, true)) return;
            Interlocked.Increment(ref reported);
            progress.Report((s, r));
        }

        try
        {
            // 0. this machine directly
            foreach (var srv in servers.Where(s => LocalHost.IsLocal(s.HostName)).ToList())
            {
                ct.ThrowIfCancellationRequested();
                string? json = null;
                var r = await WindowsPowerShell.RunAsync(WindowsPowerShell.Prelude(null) + Function + "__wu\n", settings, null,
                    line => { if (line.TrimStart().StartsWith("{")) json = line; }, TimeSpan.FromMinutes(30), ct);
                Report(srv, json != null ? Build(json, "Local", DateTime.Now)
                    : Failed("Local", r.Killed ? "time limit exceeded (30 minutes)" : "No output. " + r.StdErr.Trim()));
            }

            // 1. WinRM in one batch (WUA search is allowed in a remote session; download/install are not, see M15-03)
            var winRm = servers.Where(s => !done.ContainsKey(s) && (s.WinRmHttp == true || s.WinRmHttps == true)).ToList();
            var errors = winRm.Count > 0 ? await RunWinRmAsync(winRm, settings, cred, Report, ct) : new();

            foreach (var s in servers.Where(s => !done.ContainsKey(s)))
                Report(s, Failed("-", errors.TryGetValue(s, out var e) ? e : "Only possible via WinRM (\"Check reachability\")."));
        }
        catch (OperationCanceledException)
        {
            // keep partial result
        }
        return reported;
    }

    private static UpdateSnapshot Failed(string method, string error) =>
        new() { Collected = DateTime.Now, Method = method, Error = Trim(error) };

    private static async Task<Dictionary<ServerInfo, string>> RunWinRmAsync(List<ServerInfo> servers, AppSettings settings,
        SessionCredential? cred, Action<ServerInfo, UpdateSnapshot> report, CancellationToken ct)
    {
        var byHost = servers.GroupBy(s => s.HostName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        string List(IEnumerable<ServerInfo> l) => string.Join(",", l.Select(s => WindowsPowerShell.Quote(s.HostName)));
        var http = servers.Where(s => s.WinRmHttp == true).ToList();
        var https = servers.Where(s => s.WinRmHttp != true && s.WinRmHttps == true).ToList();

        var script = WindowsPowerShell.Prelude(cred) + @"
$__remote = [scriptblock]::Create(@'
" + Function + @"
__wu
'@)
$__opt = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 1800000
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
        // A search against Microsoft Update can take many minutes per server; HTTP and HTTPS run one after the other,
        // each in waves of MaxParallel (self-review M15-01: count every wave, round up)
        int Waves(int n) => (n + Math.Max(1, settings.MaxParallel) - 1) / Math.Max(1, settings.MaxParallel);
        var timeout = TimeSpan.FromMinutes(5 + 30 * (Waves(http.Count) + Waves(https.Count)));
        var res = await WindowsPowerShell.RunAsync(script, settings, cred, line =>
        {
            if (TrySplit(line, "##RES##", out var host, out var payload) && byHost.TryGetValue(host, out var srv))
            {
                try
                {
                    report(srv, Build(payload, "WinRM", DateTime.Now));
                    got[host] = true;
                }
                catch (Exception ex)
                {
                    Log.Error($"{host}: update answer not readable", ex);
                    errors[host] = "Answer not readable: " + ex.Message;
                }
            }
            else if (TrySplit(line, "##ERR##", out host, out payload) && host.Length > 0)
            {
                errors.TryAdd(host, payload);
            }
        }, timeout, ct);
        if (res.StdErr.Trim().Length > 0) Log.Error("Windows Updates WinRM stderr: " + res.StdErr.Trim());
        ct.ThrowIfCancellationRequested();

        var result = new Dictionary<ServerInfo, string>();
        foreach (var s in servers.Where(s => !got.ContainsKey(s.HostName)))
            result[s] = errors.TryGetValue(s.HostName, out var e) ? Trim(e) : res.Killed ? "time limit exceeded" : "no answer from the server";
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

    private static string Trim(string s) => s.Length > 400 ? s[..400] + " …" : s;

    // ---------- pure part (self-test) ----------

    private sealed class RawResult
    {
        public string? Source { get; set; }
        public string? WsusServer { get; set; }
        public double Seconds { get; set; }
        public string? Error { get; set; }
        public string? HResult { get; set; }
        public int? ResultCode { get; set; }
        public List<RawUpdate>? Updates { get; set; }
    }

    private sealed class RawUpdate
    {
        public string? Kb { get; set; }
        public string? Title { get; set; }
        public List<string>? Cats { get; set; }
        public string? Severity { get; set; }
        public long Size { get; set; }
        public DateTime? Released { get; set; }
        public bool Reboot { get; set; }
        public string? Id { get; set; }
        public bool BrowseOnly { get; set; }
    }

    private static readonly JsonSerializerOptions ParseOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Turns the server's JSON into a snapshot: classification, preview filter, error hint.</summary>
    public static UpdateSnapshot Build(string json, string method, DateTime collected)
    {
        var raw = JsonSerializer.Deserialize<RawResult>(json, ParseOptions) ?? throw new InvalidDataException("leer");
        var snap = new UpdateSnapshot
        {
            Collected = collected,
            Method = method,
            Source = string.IsNullOrWhiteSpace(raw.Source) ? null : raw.Source,
            WsusServer = string.IsNullOrWhiteSpace(raw.WsusServer) ? null : raw.WsusServer,
            Seconds = raw.Seconds,
        };
        if (raw.Error != null || raw.HResult != null)
        {
            snap.Error = ErrorText(raw.HResult, raw.Error);
            return snap;
        }
        // WUA OperationResultCode: 2 succeeded, 3 succeeded with errors, 4 failed, 5 aborted (self-review M15-01)
        if (raw.ResultCode is 4 or 5)
        {
            snap.Error = raw.ResultCode == 4 ? "search failed (Windows Update reports an error)" : "search cancelled (Windows Update)";
            return snap;
        }
        if (raw.ResultCode == 3) snap.Warning = "search finished with errors, the list may be incomplete";
        foreach (var u in raw.Updates ?? new())
        {
            var title = u.Title ?? "";
            var cats = u.Cats ?? new();
            var cls = Classify(cats);
            // owner decision M15: no preview/optional updates; the title rule never drops a security update (self-review)
            if (u.BrowseOnly || (cls != "Security Update" && IsPreview(title, false))) continue;
            if (cls == "Driver") continue;   // Type='Software' already excludes them; belt and braces
            snap.Updates.Add(new MissingUpdate
            {
                Kb = u.Kb ?? "",
                Title = title,
                CategoryIds = cats,
                Classification = cls,
                Severity = string.IsNullOrWhiteSpace(u.Severity) ? null : u.Severity,
                SizeBytes = Math.Max(0, u.Size),
                Released = u.Released,
                RebootRequired = u.Reboot,
                UpdateId = string.IsNullOrWhiteSpace(u.Id) ? null : u.Id,
                IsSecurity = cls == "Security Update",
            });
        }
        // Security first, then by severity and date
        snap.Updates = snap.Updates.OrderBy(u => u.IsSecurity ? 0 : 1).ThenBy(u => SeverityRank(u.Severity))
            .ThenByDescending(u => u.Released).ThenBy(u => u.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        return snap;
    }

    private static int SeverityRank(string? s) => s switch { "Critical" => 0, "Important" => 1, "Moderate" => 2, "Low" => 3, _ => 4 };

    /// <summary>WSUS/Windows Update classification IDs (language-independent; names on the server are localized).</summary>
    private static readonly Dictionary<string, string> Classes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["0fa1201d-4330-4fa8-8ae9-b877473b6441"] = "Security Update",
        ["e6cf1350-c01b-414d-a61f-263d14d133b4"] = "Critical Update",
        ["28bc880e-0592-4cbf-8f95-c79b17911d5f"] = "Update Rollup",
        ["cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83"] = "Update",
        ["e0789628-ce08-4437-be74-2495b842f43b"] = "Definition Update",
        ["b54e7d24-7add-428f-8b75-90a396fa584f"] = "Feature Pack",
        ["68c5b0a3-d1a6-4553-ae49-01d3a7827828"] = "Service Pack",
        ["b4832bd8-e735-4761-8daf-37f882276dab"] = "Tool",
        ["3689bdc8-b205-4af4-8d4a-a63924c5e9d5"] = "Upgrade",
        ["ebfc1fc5-71a4-4f7b-9aca-3b9a503104a0"] = "Driver",
    };

    /// <summary>First known classification among the category IDs (product categories are ignored), else "Other".</summary>
    public static string Classify(IEnumerable<string> categoryIds)
    {
        foreach (var id in categoryIds)
            if (Classes.TryGetValue(id.Trim(), out var name)) return name;
        return "Other";
    }

    /// <summary>Optional (BrowseOnly) or a preview by title ("… Preview", "Vorschau").</summary>
    public static bool IsPreview(string title, bool browseOnly) =>
        browseOnly
        || title.Contains("Preview", StringComparison.OrdinalIgnoreCase)
        || title.Contains("Vorschau", StringComparison.OrdinalIgnoreCase);

    /// <summary>Hint for common Windows Update Agent error codes; unknown ones keep the code and message.</summary>
    public static string ErrorText(string? hresult, string? message)
    {
        var code = (hresult ?? "").Trim().ToUpperInvariant();
        var hint = code switch
        {
            "0X8024402C" or "0X80244022" or "0X8024401C" or "0X80244010" or "0X80072EE2" or "0X80072EFD" or "0X80072EE7" or "0X8024402F"
                => "update server not reachable (check WSUS or Microsoft Update, proxy or firewall)",
            "0X80070005" => "access denied – admin rights on the server needed",
            "0X80070422" => "service “Windows Update” is disabled",
            "0X8024002E" => "Windows Update is blocked by policy",
            "0X8024001E" => "search cancelled (service stopped or server shutting down)",
            "0X80240438" or "0X8024500C" => "access to Microsoft Update blocked by policy",
            _ => null,
        };
        var msg = string.IsNullOrWhiteSpace(message) ? "" : Trim(message!.Trim());
        if (hint != null) return $"{hint} ({hresult!.Trim()})";
        return string.IsNullOrWhiteSpace(hresult) ? (msg.Length > 0 ? msg : "search failed") : $"search failed ({hresult!.Trim()}){(msg.Length > 0 ? ": " + msg : "")}";
    }

    /// <summary>"3 missing · 2 security (1 critical) · WSUS" or the error.</summary>
    public static string Summary(UpdateSnapshot s)
    {
        // An error without an older result; with one (DataFrom set) the old state is shown with the note below
        if (s.Error != null && s.Updates.Count == 0 && s.DataFrom == null) return "Error: " + s.Error;
        var text = s.Updates.Count == 0 ? "no missing updates"
            : $"{s.Updates.Count} missing · {s.SecurityCount} security" + (s.CriticalCount > 0 ? $" ({s.CriticalCount} critical)" : "");
        if (s.Source != null) text += " · " + s.Source;
        if (s.Warning != null) text += " · " + s.Warning;
        if (s.Error != null) text += $" · last search failed, data from {s.DataFrom:MM-dd HH:mm}";
        return text;
    }

    // ---------- display helpers (M15-02, pure) ----------

    /// <summary>Short class name for filter chips and the table: "Security Update" → "Security".
    /// Snapshots saved before F-22 carry the German class names; they map to the same short names.</summary>
    public static string ShortClass(string cls) => cls switch
    {
        "Security Update" or "Sicherheitsupdate" => "Security",
        "Critical Update" or "Kritisches Update" => "Critical",
        "Definition Update" or "Definitionsupdate" => "Definition",
        "Update Rollup" or "Update-Rollup" => "Rollup",
        "Driver" or "Treiber" => "Driver",
        "Other" or "Sonstiges" or "" => "Other",
        _ => cls,
    };

    public static string SeverityText(string? severity) => severity switch
    {
        "Critical" => "critical",
        "Important" => "important",
        "Moderate" => "moderate",
        "Low" => "low",
        _ => "",
    };

    /// <summary>"up to 612 MB" / "up to 1.2 GB" / "" for unknown.</summary>
    public static string SizeText(long bytes)
    {
        if (bytes <= 0) return "";
        const double mb = 1024 * 1024;
        return bytes >= 1024 * mb
            ? $"up to {(bytes / (1024 * mb)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} GB"
            : $"up to {Math.Max(1, Math.Round(bytes / mb))} MB";
    }

    /// <summary>Filter chips: "All N" first (key ""), then the classes with their count, security first, then by count.</summary>
    public static List<(string Key, string Label)> ClassFilters(UpdateSnapshot? s)
    {
        var list = new List<(string Key, string Label)>();
        if (s == null || s.Updates.Count == 0) return list;
        list.Add(("", $"All {s.Updates.Count}"));
        foreach (var g in s.Updates.GroupBy(u => ShortClass(u.Classification))
                     .OrderBy(g => g.Key == "Security" ? 0 : 1).ThenByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase))
            list.Add((g.Key, $"{g.Key} {g.Count()}"));
        return list;
    }

    /// <summary>Updates of one class (short name); "" or an unknown key = all.</summary>
    public static List<MissingUpdate> Filter(UpdateSnapshot? s, string? key)
    {
        if (s == null) return new();
        if (string.IsNullOrEmpty(key) || !s.Updates.Any(u => ShortClass(u.Classification) == key)) return s.Updates.ToList();
        return s.Updates.Where(u => ShortClass(u.Classification) == key).ToList();
    }

    /// <summary>
    /// KPI "Security updates missing" (M15-02): missing security updates over all devices with a result,
    /// devices affected and how many were searched at all.
    /// </summary>
    public static (int Security, int Devices, int Searched) Kpi(IEnumerable<UpdateSnapshot?> snapshots)
    {
        // Only results with data count; a failed first search is "unknown", not "0 missing" (review M15-02)
        var list = snapshots.Where(s => s is { HasData: true }).Select(s => s!).ToList();
        return (list.Sum(s => s.SecurityCount), list.Count(s => s.SecurityCount > 0), list.Count);
    }

    // ---------- storage ----------

    private static string FileFor(ServerInfo s)
    {
        var name = new string(s.HostName.ToLowerInvariant().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return Path.Combine(StoreDir, (name.Length == 0 ? "_" : name) + ".json");
    }

    public static void Save(ServerInfo s, UpdateSnapshot snap)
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
            Log.Error($"{s.Name}: saving the Windows Update state failed", ex);
        }
    }

    public static void LoadAll(IEnumerable<ServerInfo> servers)
    {
        foreach (var s in servers)
        {
            try
            {
                var path = FileFor(s);
                if (!File.Exists(path)) continue;
                var snap = JsonSerializer.Deserialize<UpdateSnapshot>(File.ReadAllText(path), ParseOptions);
                if (snap == null) continue;
                snap.Updates ??= new();
                s.WindowsUpdates = snap;
            }
            catch (Exception ex)
            {
                Log.Error($"{s.Name}: Windows Update state not readable", ex);
            }
        }
    }
}
