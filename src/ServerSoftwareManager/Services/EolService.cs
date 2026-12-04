using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Ein Release-Zyklus aus endoflife.date (z. B. "2019" bei windows-server, "8" bei dotnet).</summary>
public sealed record EolRelease(string Name, string? Label, bool IsLts, bool IsEol, DateTime? EolFrom, DateTime? EoesFrom, string? Latest);

/// <summary>Supportstand einer Installation oder eines Betriebssystems.</summary>
public sealed record EolInfo(string Product, string ProductLabel, EolRelease Release)
{
    /// <summary>Ende des (Sicherheits-)Supports erreicht.</summary>
    public bool Reached(DateTime today) => Release.IsEol || Release.EolFrom is DateTime d && d.Date <= today.Date;

    /// <summary>Support endet innerhalb der Warnfrist.</summary>
    public bool Soon(DateTime today, int warnDays) =>
        !Reached(today) && Release.EolFrom is DateTime d && (d.Date - today.Date).TotalDays <= warnDays;

    /// <summary>Kurztext für Tabellen: Datum, "beendet" oder "offen".</summary>
    public string DateText => Release.EolFrom is DateTime d ? d.ToString("dd.MM.yyyy") : Release.IsEol ? "beendet" : "offen";

    public string Describe(DateTime today)
    {
        // Labels wie "8 (LTS)" ohne Produktnamen ergänzen, "Windows Server 2016 (LTSC)" bleibt
        var label = Release.Label ?? Release.Name;
        var name = char.IsDigit(label.FirstOrDefault()) ? $"{ProductLabel} {label}" : label;
        var text = Reached(today)
            ? $"{name}: Support beendet" + (Release.EolFrom is DateTime d ? $" seit {d:dd.MM.yyyy}" : "")
            : Release.EolFrom is DateTime e ? $"{name}: Support bis {e:dd.MM.yyyy}" : $"{name}: kein Supportende angekündigt";
        if (Release.EoesFrom is DateTime x && x.Date > today.Date) text += $" · erweiterter Support (kostenpflichtig) bis {x:dd.MM.yyyy}";
        return text + " · Quelle endoflife.date";
    }
}

/// <summary>
/// Supportende über die öffentliche API von endoflife.date (nur lesen).
/// Pro Produkt ein Cache data/eol/&lt;produkt&gt;.json; neu geladen, wenn älter als EolMaxAgeHours.
/// Zuordnung Software → Produkt über apps.json "Eol", Betriebssystem auf "windows-server" bzw. "windows" (Clients, M19).
/// </summary>
public sealed class EolService : IDisposable
{
    public const string WindowsServer = "windows-server";

    /// <summary>M19: Windows 10/11 clients.</summary>
    public const string WindowsClient = "windows";

    private static readonly Regex ProductName = new("^[a-z0-9][a-z0-9.+_-]{0,63}$", RegexOptions.Compiled);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly Dictionary<string, (string Label, List<EolRelease> Releases)> _products = new(StringComparer.OrdinalIgnoreCase);

    public static string CacheDir => Path.Combine(AppContext.BaseDirectory, "data", "eol");

    /// <summary>Warnfrist in Tagen (aus settings.json, beim Start gesetzt).</summary>
    public static int WarnDays { get; set; } = 180;

    public int Count => _products.Count;

    public EolService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ServerSoftwareManager/0.14");
    }

    private static string CachePath(string product) => Path.Combine(CacheDir, product + ".json");

    /// <summary>Alle vorhandenen Caches laden (Programmstart, kein Netzwerk).</summary>
    public void LoadCache()
    {
        try
        {
            if (!Directory.Exists(CacheDir)) return;
            foreach (var f in Directory.GetFiles(CacheDir, "*.json"))
            {
                var product = Path.GetFileNameWithoutExtension(f);
                if (ProductName.IsMatch(product)) TryLoad(product, File.ReadAllText(f));
            }
        }
        catch (Exception ex)
        {
            Log.Error("EOL-Cache nicht lesbar", ex);
        }
    }

    /// <summary>Produkte, die das Inventar braucht: Windows Server plus alle Treffer der Eol-Regeln.</summary>
    public static List<string> Needed(IEnumerable<ServerInfo> servers, AppCatalog catalog)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { WindowsServer };
        if (servers.Any(s => s.IsClient)) set.Add(WindowsClient);
        foreach (var sw in servers.SelectMany(s => s.Software))
            if (catalog.EolFor(sw.Name, sw.Publisher) is { } r) set.Add(r.Product);
        return set.ToList();
    }

    /// <summary>Products that failed in the last EnsureAsync.</summary>
    public int LastErrors { get; private set; }

    /// <summary>Lädt fehlende oder veraltete Produkte nach. Bei Fehlern bleibt der alte Cache gültig.</summary>
    public async Task<string> EnsureAsync(IEnumerable<string> products, AppSettings s, bool force, CancellationToken ct)
    {
        int fresh = 0, cached = 0;
        var errors = new List<string>();
        foreach (var product in products.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!ProductName.IsMatch(product))
            {
                errors.Add($"{product}: ungültiger Produktname");
                continue;
            }
            var path = CachePath(product);
            var age = File.Exists(path) ? DateTime.Now - File.GetLastWriteTime(path) : TimeSpan.MaxValue;
            if (!force && age < TimeSpan.FromHours(Math.Max(1, s.EolMaxAgeHours)) && (_products.ContainsKey(product) || TryLoad(product, File.ReadAllText(path))))
            {
                cached++;
                continue;
            }
            try
            {
                var url = (s.EolApiUrl ?? "").Replace("{product}", Uri.EscapeDataString(product), StringComparison.OrdinalIgnoreCase);
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidOperationException($"EolApiUrl muss eine https-Adresse sein: {s.EolApiUrl}");
                using var resp = await _http.GetAsync(u, ct);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                    throw new InvalidDataException("Produkt bei endoflife.date unbekannt");
                resp.EnsureSuccessStatusCode();
                var json = await resp.Content.ReadAsStringAsync(ct);
                if (!TryLoad(product, json)) throw new InvalidDataException("unerwartetes Format");
                Directory.CreateDirectory(CacheDir);
                var tmp = path + ".tmp";
                await File.WriteAllTextAsync(tmp, json, ct);
                File.Move(tmp, path, overwrite: true);
                fresh++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error($"endoflife.date {product} laden fehlgeschlagen", ex);
                errors.Add($"{product}: {ex.Message}");
                if (!_products.ContainsKey(product) && File.Exists(path)) TryLoad(product, File.ReadAllText(path));
            }
        }
        LastErrors = errors.Count;   // M7-01: source errors for the exit code
        var text = $"Supportende: {fresh} geladen, {cached} aus Cache";
        if (errors.Count > 0) text += $", {errors.Count} Fehler ({string.Join("; ", errors)})";
        Log.Info(text);
        return text;
    }

    /// <summary>Liest das Format der API v1 (result.releases[]).</summary>
    public bool TryLoad(string product, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var result = doc.RootElement.GetProperty("result");
            var label = Str(result, "label") ?? product;
            var list = new List<EolRelease>();
            foreach (var r in result.GetProperty("releases").EnumerateArray())
            {
                var name = Str(r, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                list.Add(new EolRelease(
                    name,
                    Str(r, "label"),
                    Bool(r, "isLts"),
                    Bool(r, "isEol"),
                    Date(r, "eolFrom"),
                    Date(r, "eoesFrom"),
                    r.TryGetProperty("latest", out var l) && l.ValueKind == JsonValueKind.Object ? Str(l, "name") : null));
            }
            if (list.Count == 0) return false;
            _products[product] = (label, list);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"endoflife.date {product}: Antwort nicht lesbar", ex);
            return false;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static DateTime? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTime.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    private static string[] Parts(string v) => Regex.Matches(v, @"\d+").Select(m => m.Value.TrimStart('0').PadLeft(1, '0')).ToArray();

    /// <summary>
    /// Zyklus zu einer Version: der längste Release-Name, dessen Zahlenblöcke ein Präfix der Version sind
    /// (8.0.11 → "8" bei dotnet, 3.11.4 → "3.11" bei python). Mit cycle wird der Name direkt gesucht.
    /// </summary>
    /// <summary>
    /// True when <paramref name="latest"/> belongs to the release line <paramref name="cycle"/>
    /// (e.g. 8.0 → 8.0.34, not 10.0.1). Installed versions in another format than the cycle
    /// (Java 1.8.0_202 for cycle 8) fall back to the same first number.
    /// </summary>
    public static bool InLine(string? cycle, string? installed, string? latest)
    {
        if (string.IsNullOrWhiteSpace(cycle) || string.IsNullOrWhiteSpace(latest)) return true;
        // Compare plain version numbers: "v3.8.10" → "3.8.10" (review F-02)
        var c = cycle.Trim();
        var l = InstallVerify.Normalize(latest) ?? latest.Trim();
        var i = InstallVerify.Normalize(installed);
        static bool Starts(string v, string c) =>
            v.StartsWith(c, StringComparison.OrdinalIgnoreCase) && (v.Length == c.Length || !char.IsDigit(v[c.Length]));
        if (Starts(l, c)) return true;
        if (i != null && Starts(i, c)) return false;
        // Legacy format only: Java 8 reports 1.8.0_xxx for cycle "8"; both must sit in "1.<cycle>"
        if (i != null && Starts(i, "1." + c)) return Starts(l, "1." + c);
        // No evidence that both are in the same line: not an update
        return false;
    }

    /// <summary>Same release line without endoflife.date data (Evergreen "eol"): same first number.</summary>
    public static bool SameMajor(string? installed, string? latest) => LinePrefix(installed) is string a && a == LinePrefix(latest);

    // Without cycle data the first TWO numbers must match: 8.0.8 → 8.0.34 yes, Python 3.8 → 3.13 no (review F-02, round 2)
    private static string? LinePrefix(string? version)
    {
        var parts = InstallVerify.Normalize(version)?.Split('.');
        return parts is { Length: >= 2 } ? parts[0] + "." + parts[1] : null;
    }

    public EolInfo? Find(string product, string? version, string? cycle = null)
    {
        if (!_products.TryGetValue(product, out var p)) return null;
        if (!string.IsNullOrWhiteSpace(cycle))
        {
            var hit = p.Releases.FirstOrDefault(r => string.Equals(r.Name, cycle.Trim(), StringComparison.OrdinalIgnoreCase));
            if (hit != null) return new EolInfo(product, p.Label, hit);
            version = cycle;
        }
        if (string.IsNullOrWhiteSpace(version)) return null;
        var v = Parts(version);
        var best = Longest(p.Releases, v);
        // Alte Java-Schreibweise 1.8.0_202 → Zyklus "8"
        if (best == null && v.Length > 1 && v[0] == "1") best = Longest(p.Releases, v.Skip(1).ToArray());
        return best == null ? null : new EolInfo(product, p.Label, best);
    }

    private static EolRelease? Longest(List<EolRelease> releases, string[] v)
    {
        EolRelease? best = null;
        var bestLen = 0;
        foreach (var r in releases)
        {
            // nur rein numerische Zyklen ("10", "3.11"), keine Namen wie "23h2-ac"
            if (!Regex.IsMatch(r.Name, @"^\d+(\.\d+)*$")) continue;
            var c = Parts(r.Name);
            if (c.Length > v.Length || c.Length <= bestLen) continue;
            if (c.Select((x, i) => x == v[i]).All(b => b))
            {
                best = r;
                bestLen = c.Length;
            }
        }
        return best;
    }

    private static readonly Regex ServerYear = new(@"Server\s+(\d{4})(\s+R2)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Windows Server: zuerst Jahr aus dem Namen ("Windows Server 2019 Standard" → "2019", "2012 R2" → "2012-r2"),
    /// sonst Build-Nummer gegen latest.name der Zyklen (LTSC bevorzugt).
    /// </summary>
    public EolInfo? FindOs(string? caption, string? build)
    {
        if (ServerInfo.IsClientOs(caption)) return FindClientOs(caption, build);
        if (!_products.TryGetValue(WindowsServer, out var p)) return null;
        if (caption != null && ServerYear.Match(caption) is { Success: true } m)
        {
            var name = m.Groups[1].Value + (m.Groups[2].Success ? "-r2" : "");
            var hit = p.Releases.FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return new EolInfo(WindowsServer, p.Label, hit);
        }
        // Build = erster 4-5-stelliger Block: 10.0.20348(.2402), 6.3.9600, "10.0 (20348)" aus dem AD; die Revision dahinter zählt nicht
        var b = Regex.Match(build ?? "", @"\d{4,5}") is { Success: true } bm ? bm.Value : null;
        if (b == null) return null;
        // Gleicher Build bei LTSC und SAC (17763 = 2019 und 1809): LTSC-Namen enthalten das Jahr (oben erledigt).
        // Ein Name ohne Jahr ("Windows Server Standard") ist daher SAC; ohne Namen gilt LTSC.
        var preferLts = string.IsNullOrWhiteSpace(caption);
        var byBuild = p.Releases
            .Where(r => r.Latest != null && r.Latest.Split('.').LastOrDefault() == b)
            .OrderByDescending(r => r.IsLts == preferLts)
            .FirstOrDefault();
        return byBuild == null ? null : new EolInfo(WindowsServer, p.Label, byBuild);
    }

    /// <summary>
    /// M19: Windows 10/11 by build ("10.0.19045", "10.0 (26100)"). endoflife.date lists one release per build and
    /// edition: "-e" Enterprise/Education, "-w" Home/Pro, "-e-lts" / "-iot-lts" LTSC; no suffix = all editions.
    /// </summary>
    public EolInfo? FindClientOs(string? caption, string? build)
    {
        if (!_products.TryGetValue(WindowsClient, out var p)) return null;
        var b = Regex.Match(build ?? "", @"\d{5}") is { Success: true } bm ? bm.Value : null;
        if (b == null) return null;
        var c = caption ?? "";
        var lts = Regex.IsMatch(c, @"\bLTS[BC]?\b", RegexOptions.IgnoreCase);
        var iot = c.Contains("IoT", StringComparison.OrdinalIgnoreCase);
        // "Pro Education" belongs to the Home/Pro group (W), plain "Education" to Enterprise (E) (review M19-01)
        var ent = lts || Regex.IsMatch(c, @"Enterprise", RegexOptions.IgnoreCase)
                  || Regex.IsMatch(c, @"Education", RegexOptions.IgnoreCase) && !Regex.IsMatch(c, @"Pro\s+Education", RegexOptions.IgnoreCase);
        // 2 = edition matches, 1 = release for all editions, 0 = other edition (never used)
        int Edition(string name)
        {
            var parts = name.ToLowerInvariant().Split('-');
            if (parts.Contains("e")) return ent ? 2 : 0;
            if (parts.Contains("w")) return ent ? 0 : 2;
            return 1;
        }
        // Wrong channel (LTSC vs. normal, IoT vs. not) or wrong edition = unknown, never a guess (review M19-01)
        var hit = p.Releases
            .Where(r => r.Latest != null && r.Latest.Split('.').LastOrDefault() == b)
            .Where(r => r.IsLts == lts && Edition(r.Name) > 0)
            .Where(r => !lts || r.Name.Contains("-iot", StringComparison.OrdinalIgnoreCase) == iot)
            .OrderByDescending(r => Edition(r.Name))
            .FirstOrDefault();
        return hit == null ? null : new EolInfo(WindowsClient, p.Label, hit);
    }

    /// <summary>
    /// M19: caption and build from one source that matches the device kind: the scan, else AD.
    /// Neither fits (conflicting names) = unknown (review M19-01).
    /// </summary>
    public EolInfo? FindOsFor(ServerInfo srv)
    {
        var cap = srv.SysInfo?.OsCaption;
        if (!string.IsNullOrWhiteSpace(cap) && ServerInfo.IsClientOs(cap) == srv.IsClient)
        {
            // Clients are found by build alone: never mix the scan's name with the AD build (final check M19-01).
            // Servers keep the old fallback (the year in the name decides).
            // The AD build only counts when AD names the same OS as the scan ("Windows 11 Pro" in "Microsoft Windows 11 Pro").
            var sameAsAd = !string.IsNullOrWhiteSpace(srv.OperatingSystem) && cap.Contains(srv.OperatingSystem.Trim(), StringComparison.OrdinalIgnoreCase);
            return FindOs(cap, srv.SysInfo?.OsBuild ?? (!srv.IsClient || sameAsAd ? srv.OsVersion : null));
        }
        cap = srv.OperatingSystem;
        if (!string.IsNullOrWhiteSpace(cap) && ServerInfo.IsClientOs(cap) == srv.IsClient)
            return FindOs(cap, srv.OsVersion);
        return null;
    }

    /// <summary>Setzt Supportstand auf Software und Betriebssystem. Nach UpdateMatcher.Apply aufrufen, nur auf dem UI-Thread.</summary>
    public void Apply(IEnumerable<ServerInfo> servers, AppCatalog catalog)
    {
        var today = DateTime.Today;
        foreach (var srv in servers)
        {
            srv.OsEol = FindOsFor(srv);
            foreach (var sw in srv.Software)
            {
                EolInfo? info = null;
                if (catalog.EolFor(sw.Name, sw.Publisher) is { } rule)
                {
                    string? cycle = null;
                    if (rule.CycleRegex != null)
                    {
                        try
                        {
                            var m = rule.CycleRegex.Match(sw.Name);
                            if (m.Success) cycle = m.Groups["cycle"].Success ? m.Groups["cycle"].Value : m.Groups[1].Value;
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            // zu teuer: ohne Zyklus aus dem Namen weiter
                        }
                    }
                    info = Find(rule.Product, sw.InstalledVersion, cycle);
                }
                sw.Eol = info;
                // Supportende schlägt jede andere Einordnung: auch Laufzeiten (Komponenten) ohne Support sind ein Risiko.
                // Frühere Einstufung durch diesen Dienst zurücknehmen (z. B. korrigierte Daten), dann neu bewerten.
                if (sw.EolCategoryBefore is SoftwareCategory before) sw.Category = before;
                sw.EolCategoryBefore = null;
                if (info != null && info.Reached(today) && sw.Category != SoftwareCategory.Eol)
                {
                    sw.EolCategoryBefore = sw.Category;
                    sw.Category = SoftwareCategory.Eol;
                }
                sw.RefreshStatus();
                if (!sw.CanUpdate) sw.IsSelected = false;
            }
            srv.RefreshCounts();
        }
    }

    public void Dispose() => _http.Dispose();
}
