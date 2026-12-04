using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Eine Zeile aus config/apps.json: ordnet Registry-Einträge einer Evergreen-App zu.</summary>
public sealed class AppDefinition
{
    /// <summary>Eindeutige Kennung, auch Ordnername im Repo.</summary>
    public string Id { get; set; } = "";

    /// <summary>Regex auf den Registry-DisplayName.</summary>
    public string Match { get; set; } = "";

    /// <summary>Optionale Regex: Treffer hier schließen den Eintrag aus.</summary>
    public string? Exclude { get; set; }

    /// <summary>Name für Get-EvergreenApp -Name.</summary>
    public string Evergreen { get; set; } = "";

    /// <summary>Eigenschaft = Wert auf die Evergreen-Ausgabe. "{arch}" = Architektur der Installation (x64/x86).</summary>
    public Dictionary<string, string> Filter { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nur die ersten N Zahlenblöcke der Version vergleichen.</summary>
    public int? CompareParts { get; set; }

    /// <summary>
    /// Unsignierte Installer zulassen (z. B. 7-Zip). Greift nur, wenn Evergreen einen SHA256 liefert und dieser passt.
    /// </summary>
    public bool AllowUnsigned { get; set; }

    /// <summary>Silent-Parameter für die Installation (M4). Bei MSI ohne Angabe: /qn /norestart.</summary>
    public string? Silent { get; set; }

    /// <summary>
    /// Silent uninstall command line, used when the registry has neither an MSI product code nor a
    /// QuietUninstallString (M6-06, ADR 0004). The program must lie under Program Files or ProgramData.
    /// </summary>
    public string? UninstallSilent { get; set; }

    /// <summary>Process names (without .exe) that must not run during the install, e.g. "chrome" (M6-02).</summary>
    public List<string>? Processes { get; set; }

    /// <summary>Install only when the owner ticks it in the confirmation (SQL tools, backup agents, M6-02).</summary>
    public bool Maintenance { get; set; }

    /// <summary>Nur Versionsprüfung, keine Installation über das Tool (z. B. selbst aktualisierend oder lizenzpflichtig).</summary>
    public bool CheckOnly { get; set; }

    /// <summary>Hinweis für den Tooltip.</summary>
    public string? Note { get; set; }

    /// <summary>
    /// Versionsquelle: "evergreen" (Standard), "url" (fester Link, Version aus der Datei),
    /// "github" (Releases über die GitHub-API), "web" (Regex auf eine Download-Seite).
    /// </summary>
    public string? Source { get; set; }

    /// <summary>url: Download-Link. web: Seite mit den Download-Links. Platzhalter {arch}, {major}.</summary>
    public string? Url { get; set; }

    /// <summary>github: "Besitzer/Repository".</summary>
    public string? Repo { get; set; }

    /// <summary>github: Regex auf den Release-Tag (z. B. "^v3\\.0\\."). Platzhalter {major}.</summary>
    public string? Tag { get; set; }

    /// <summary>github: Regex auf den Asset-Namen. Gruppe (?&lt;version&gt;) optional, sonst Version aus dem Tag.</summary>
    public string? Asset { get; set; }

    /// <summary>github ohne Asset: Download-URL mit Platzhalter {version}.</summary>
    public string? UrlTemplate { get; set; }

    /// <summary>web: Regex auf den Seiteninhalt mit Gruppe (?&lt;version&gt;) und optional (?&lt;url&gt;), sonst ganzer Treffer = URL.</summary>
    public string? Link { get; set; }

    /// <summary>winget: Paket-Id (z. B. "LANCOM.LANconfig"). Bei Evergreen-Einträgen optional als Ersatzquelle. Platzhalter {major}.</summary>
    public string? WingetId { get; set; }

    /// <summary>Id of an own package (Source "package", ADR 0005).</summary>
    public string? Package { get; set; }

    /// <summary>Kopie mit anderem Silent-Parameter (z. B. aus dem winget-Manifest).</summary>
    public AppDefinition WithSilent(string? silent)
    {
        var c = (AppDefinition)MemberwiseClone();
        c.Silent = silent;
        return c;
    }

    /// <summary>false = nur Versionsprüfung, kein Download (z. B. unsignierte ZIP-Archive).</summary>
    public bool Download { get; set; } = true;

    /// <summary>
    /// F-05: a new major version installs next to the old one (e.g. SSMS 19 → 20). The major upgrade is not offered;
    /// the admin removes the old one and installs the new one.
    /// </summary>
    public bool SideBySide { get; set; }

    /// <summary>F-05: product family across ids (e.g. "ssms" for SSMS 20/21/22); a new install is refused when another member is installed.</summary>
    public string? Family { get; set; }

    /// <summary>F-05: display-name regex for family members without a mapping (e.g. "^(Microsoft )?SQL Server Management Studio").</summary>
    public string? FamilyMatch { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string SourceKind => string.IsNullOrWhiteSpace(Source) ? "evergreen" : Source.Trim().ToLowerInvariant();

    /// <summary>Kurzname der Quelle für Hinweise.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string SourceLabel => SourceKind switch
    {
        "url" => "Hersteller-Link",
        "github" => $"GitHub {Repo}",
        "web" => $"Herstellerseite {(Uri.TryCreate(Url, UriKind.Absolute, out var u) ? u.Host : Url)}",
        "winget" => $"winget {WingetId}",
        "package" => $"eigenes Paket {Package}",
        _ => $"Evergreen {Evergreen}",
    };

    internal Regex? MatchRegex;
    internal Regex? ExcludeRegex;
}

/// <summary>
/// Einordnung von Software ohne Versionsprüfung (config/apps.json → "Categories"):
/// "component" = Laufzeit/Bestandteil, "managed" = wird anders aktualisiert, "eol" = ohne Hersteller-Support.
/// </summary>
public sealed class CategoryRule
{
    public string Category { get; set; } = "";
    /// <summary>Regex auf den Anzeigenamen (optional, wenn Publisher gesetzt ist).</summary>
    public string? Match { get; set; }
    /// <summary>Regex auf den Hersteller (optional).</summary>
    public string? Publisher { get; set; }
    public string? Exclude { get; set; }
    public string? Note { get; set; }

    internal Regex? MatchRegex;
    internal Regex? PublisherRegex;
    internal Regex? ExcludeRegex;
}

/// <summary>
/// Zuordnung Software → Produkt bei endoflife.date (config/apps.json → "Eol").
/// Der Zyklus kommt aus der installierten Version (längster passender Release-Name) oder aus Cycle (Regex auf den Namen, Gruppe "cycle").
/// </summary>
public sealed class EolRule
{
    /// <summary>Produktname bei endoflife.date, z. B. "dotnet", "eclipse-temurin", "veeam-backup-and-replication".</summary>
    public string Product { get; set; } = "";
    /// <summary>Regex auf den Anzeigenamen.</summary>
    public string Match { get; set; } = "";
    public string? Publisher { get; set; }
    public string? Exclude { get; set; }
    /// <summary>Optionale Regex auf den Anzeigenamen mit Gruppe (?&lt;cycle&gt;…), wenn die Version den Zyklus nicht enthält.</summary>
    public string? Cycle { get; set; }

    internal Regex? MatchRegex;
    internal Regex? PublisherRegex;
    internal Regex? ExcludeRegex;
    internal Regex? CycleRegex;
}

/// <summary>Unwanted software (config/apps.json or apps.local.json → "Blocked", M6-08). The shipped list stays empty.</summary>
public sealed class BlockedRule
{
    /// <summary>Regex on the display name.</summary>
    public string Match { get; set; } = "";
    /// <summary>Optional regex on the publisher.</summary>
    public string? Publisher { get; set; }
    public string? Exclude { get; set; }
    /// <summary>Shown in the GUI and the report, e.g. "Fernwartung nur über Jumphost".</summary>
    public string? Reason { get; set; }

    internal Regex? MatchRegex;
    internal Regex? PublisherRegex;
    internal Regex? ExcludeRegex;
}

public sealed class AppCatalog
{
    public List<AppDefinition> Apps { get; set; } = new();
    public List<CategoryRule> Categories { get; set; } = new();
    public List<EolRule> Eol { get; set; } = new();
    public List<BlockedRule> Blocked { get; set; } = new();

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config", "apps.json");

    /// <summary>Eigene Zuordnungen aus dem Zuordnungs-Assistenten. Hat Vorrang vor apps.json und wird von Updates nicht überschrieben.</summary>
    public static string LocalPath => Path.Combine(AppContext.BaseDirectory, "config", "apps.local.json");

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static AppCatalog ReadFile(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppCatalog>(File.ReadAllText(path), ReadOptions) ?? new AppCatalog();
        }
        catch (Exception ex)
        {
            Log.Error($"{Path.GetFileName(path)} nicht lesbar ({path})", ex);
        }
        return new AppCatalog();
    }

    /// <summary>Hängt Einträge an apps.local.json an (gleiche Id bzw. gleiches Match wird ersetzt).</summary>
    public static void SaveLocal(IEnumerable<AppDefinition> apps, IEnumerable<CategoryRule> rules)
    {
        var (local, raw) = ReadLocalForWrite(LocalPath);
        foreach (var a in apps)
        {
            local.Apps.RemoveAll(x => string.Equals(x.Id, a.Id, StringComparison.OrdinalIgnoreCase));
            local.Apps.Add(a);
        }
        foreach (var r in rules)
        {
            local.Categories.RemoveAll(x => x.Match == r.Match && x.Publisher == r.Publisher);
            local.Categories.Add(r);
        }
        WriteLocal(LocalPath, local, raw);
        Log.Info($"apps.local.json: {local.Apps.Count} Zuordnungen, {local.Categories.Count} Kategorie-Regeln");
    }

    /// <summary>Adds (or replaces, same Match and Publisher) one rule in apps.local.json → "Blocked" (M6-08).</summary>
    public static void AddBlocked(BlockedRule rule) => AddBlocked(rule, LocalPath);

    internal static void AddBlocked(BlockedRule rule, string path)
    {
        var (local, raw) = ReadLocalForWrite(path);
        local.Blocked ??= new();
        local.Blocked.RemoveAll(x => x.Match == rule.Match && x.Publisher == rule.Publisher);
        local.Blocked.Add(rule);
        WriteLocal(path, local, raw);
        Log.Info($"apps.local.json: unerwünscht {rule.Match} ({rule.Reason})");
    }

    /// <summary>
    /// Strict read before a write: a file that exists but cannot be read or parsed is never overwritten (that would
    /// drop the owner's mappings). Returns the typed catalog and the raw JSON object (review M6-08).
    /// </summary>
    private static (AppCatalog Local, System.Text.Json.Nodes.JsonObject Raw) ReadLocalForWrite(string path)
    {
        if (!File.Exists(path)) return (new AppCatalog(), new System.Text.Json.Nodes.JsonObject());
        try
        {
            var text = File.ReadAllText(path);
            var raw = System.Text.Json.Nodes.JsonNode.Parse(text, null,
                          new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as System.Text.Json.Nodes.JsonObject
                      ?? throw new InvalidDataException("kein JSON-Objekt");
            var local = JsonSerializer.Deserialize<AppCatalog>(text, ReadOptions) ?? new AppCatalog();
            local.Apps ??= new(); local.Categories ??= new();
            return (local, raw);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} ist nicht lesbar ({ex.Message}) – nicht überschrieben, bitte von Hand prüfen.", ex);
        }
    }

    /// <summary>
    /// apps.local.json written atomically: the four known sections are replaced, every other top-level value the
    /// owner put into the file stays as it was (review M6-08).
    /// </summary>
    private static void WriteLocal(string path, AppCatalog local, System.Text.Json.Nodes.JsonObject raw)
    {
        var opts = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        void Put<T>(string key, List<T>? value, bool keepEmpty)
        {
            foreach (var k in raw.Select(p => p.Key).Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)).ToList())
                raw.Remove(k);
            if (value is { Count: > 0 } || keepEmpty) raw[key] = JsonSerializer.SerializeToNode(value ?? new List<T>(), opts);
        }
        Put("Apps", local.Apps, keepEmpty: true);
        Put("Categories", local.Categories, keepEmpty: true);
        Put("Eol", local.Eol, keepEmpty: false);
        Put("Blocked", local.Blocked, keepEmpty: false);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, raw.ToJsonString(opts));
        File.Move(tmp, path, overwrite: true);
    }

    private static IEnumerable<AppDefinition> LoadPackages()
    {
        try
        {
            PackageStore.Reload(PackageStore.Root);
            return PackageStore.CatalogApps().ToList();
        }
        catch (Exception ex)
        {
            Log.Error("Pakete nicht geladen", ex);
            return Enumerable.Empty<AppDefinition>();
        }
    }

    public static AppCatalog Load()
    {
        var main = ReadFile(FilePath);
        var local = ReadFile(LocalPath);
        // Eigene Einträge zuerst: erste passende Regel gewinnt.
        var cat = new AppCatalog
        {
            // Own packages (ADR 0005) after apps.local.json, before the shipped apps
            Apps = local.Apps.Concat(LoadPackages()).Concat(main.Apps).ToList(),
            Categories = local.Categories.Concat(main.Categories).ToList(),
            Eol = (local.Eol ?? new()).Concat(main.Eol ?? new()).ToList(),
            Blocked = (local.Blocked ?? new()).Concat(main.Blocked ?? new()).ToList(),
        };

        var valid = new List<AppDefinition>();
        foreach (var a in cat.Apps)
        {
            var missing = a.SourceKind switch
            {
                "evergreen" => string.IsNullOrWhiteSpace(a.Evergreen) ? "Evergreen" : null,
                "url" => string.IsNullOrWhiteSpace(a.Url) ? "Url" : null,
                "github" => string.IsNullOrWhiteSpace(a.Repo) ? "Repo"
                    : string.IsNullOrWhiteSpace(a.Asset) && string.IsNullOrWhiteSpace(a.UrlTemplate) ? "Asset oder UrlTemplate" : null,
                "web" => string.IsNullOrWhiteSpace(a.Url) ? "Url" : string.IsNullOrWhiteSpace(a.Link) ? "Link" : null,
                "winget" => string.IsNullOrWhiteSpace(a.WingetId) ? "WingetId" : null,
                "package" => string.IsNullOrWhiteSpace(a.Package) ? "Package" : null,
                _ => $"gültige Source (unbekannt: {a.Source})",
            };
            if (string.IsNullOrWhiteSpace(a.Id) || string.IsNullOrWhiteSpace(a.Match) || missing != null)
            {
                Log.Error($"apps.json: Eintrag {a.Id} übersprungen (fehlt: {missing ?? "Id/Match"})");
                continue;
            }
            try
            {
                var opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
                a.MatchRegex = new Regex(a.Match, opts, TimeSpan.FromMilliseconds(200));
                a.ExcludeRegex = string.IsNullOrWhiteSpace(a.Exclude) ? null : new Regex(a.Exclude, opts, TimeSpan.FromMilliseconds(200));
                a.Filter = new Dictionary<string, string>(a.Filter ?? new(), StringComparer.OrdinalIgnoreCase);
                valid.Add(a);
            }
            catch (Exception ex)
            {
                Log.Error($"apps.json: ungültige Regex bei {a.Id}", ex);
            }
        }
        cat.Apps = valid;

        var rules = new List<CategoryRule>();
        foreach (var r in cat.Categories ?? new())
        {
            var category = r.Category?.Trim().ToLowerInvariant() ?? "";
            if (category is not ("component" or "managed" or "eol") || (string.IsNullOrWhiteSpace(r.Match) && string.IsNullOrWhiteSpace(r.Publisher)))
            {
                Log.Error($"apps.json: Kategorie-Regel übersprungen (Category={r.Category}, Match={r.Match}, Publisher={r.Publisher})");
                continue;
            }
            try
            {
                var opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
                var t = TimeSpan.FromMilliseconds(200);
                r.Category = category;
                r.MatchRegex = string.IsNullOrWhiteSpace(r.Match) ? null : new Regex(r.Match, opts, t);
                r.PublisherRegex = string.IsNullOrWhiteSpace(r.Publisher) ? null : new Regex(r.Publisher, opts, t);
                r.ExcludeRegex = string.IsNullOrWhiteSpace(r.Exclude) ? null : new Regex(r.Exclude, opts, t);
                rules.Add(r);
            }
            catch (Exception ex)
            {
                Log.Error($"apps.json: ungültige Regex in Kategorie-Regel {r.Match ?? r.Publisher}", ex);
            }
        }
        cat.Categories = rules;

        var eol = new List<EolRule>();
        foreach (var r in cat.Eol)
        {
            r.Product = r.Product?.Trim().ToLowerInvariant() ?? "";
            if (string.IsNullOrWhiteSpace(r.Product) || string.IsNullOrWhiteSpace(r.Match))
            {
                Log.Error($"apps.json: Eol-Regel übersprungen (Product={r.Product}, Match={r.Match})");
                continue;
            }
            try
            {
                var opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
                var t = TimeSpan.FromMilliseconds(200);
                r.MatchRegex = new Regex(r.Match, opts, t);
                r.PublisherRegex = string.IsNullOrWhiteSpace(r.Publisher) ? null : new Regex(r.Publisher, opts, t);
                r.ExcludeRegex = string.IsNullOrWhiteSpace(r.Exclude) ? null : new Regex(r.Exclude, opts, t);
                r.CycleRegex = string.IsNullOrWhiteSpace(r.Cycle) ? null : new Regex(r.Cycle, opts, t);
                eol.Add(r);
            }
            catch (Exception ex)
            {
                Log.Error($"apps.json: ungültige Regex in Eol-Regel {r.Product}", ex);
            }
        }
        cat.Eol = eol;
        cat.Blocked = CompileBlocked(cat.Blocked);
        return cat;
    }

    /// <summary>Compiles the Blocked rules (M6-08); a rule without Match or with a broken regex is logged and skipped.</summary>
    public static List<BlockedRule> CompileBlocked(IEnumerable<BlockedRule>? rules)
    {
        var ok = new List<BlockedRule>();
        foreach (var r in rules ?? Enumerable.Empty<BlockedRule>())
        {
            if (r == null || string.IsNullOrWhiteSpace(r.Match))
            {
                Log.Error("apps.json: Blocked-Regel ohne Match übersprungen");
                continue;
            }
            try
            {
                var opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
                var t = TimeSpan.FromMilliseconds(200);
                r.MatchRegex = new Regex(r.Match, opts, t);
                r.PublisherRegex = string.IsNullOrWhiteSpace(r.Publisher) ? null : new Regex(r.Publisher, opts, t);
                r.ExcludeRegex = string.IsNullOrWhiteSpace(r.Exclude) ? null : new Regex(r.Exclude, opts, t);
                ok.Add(r);
            }
            catch (ArgumentException ex)
            {
                Log.Error($"apps.json: ungültige Regex in Blocked-Regel {r.Match}", ex);
            }
        }
        return ok;
    }

    /// <summary>First matching Blocked rule (M6-08); a regex timeout counts as no match.</summary>
    public BlockedRule? BlockedFor(string name, string? publisher)
    {
        foreach (var r in Blocked)
        {
            try
            {
                if (r.MatchRegex == null || !r.MatchRegex.IsMatch(name)) continue;
                if (r.PublisherRegex != null && !r.PublisherRegex.IsMatch(publisher ?? "")) continue;
                if (r.ExcludeRegex?.IsMatch(name) == true) continue;
                return r;
            }
            catch (RegexMatchTimeoutException)
            {
                Log.Error($"Blocked-Regel {r.Match}: Zeitlimit");
            }
        }
        return null;
    }

    /// <summary>Marks every inventory row that matches a Blocked rule (M6-08); rows that no longer match are cleared.</summary>
    public void ApplyBlocked(IEnumerable<ServerInfo> servers)
    {
        foreach (var s in servers)
        {
            foreach (var sw in s.Software)
            {
                var rule = BlockedFor(sw.Name, sw.Publisher);
                var reason = rule == null ? null : string.IsNullOrWhiteSpace(rule.Reason) ? "auf der Liste unerwünschter Software" : rule.Reason.Trim();
                if (sw.BlockedReason != reason) { sw.BlockedReason = reason; sw.RefreshStatus(); }
            }
            s.RefreshCounts();
        }
    }

    /// <summary>Erste passende Kategorie-Regel (Reihenfolge in apps.json zählt).</summary>
    public CategoryRule? CategoryFor(string name, string? publisher)
    {
        foreach (var r in Categories)
        {
            try
            {
                if (r.MatchRegex != null && !r.MatchRegex.IsMatch(name)) continue;
                if (r.PublisherRegex != null && !r.PublisherRegex.IsMatch(publisher ?? "")) continue;
                if (r.ExcludeRegex?.IsMatch(name) == true) continue;
                return r;
            }
            catch (RegexMatchTimeoutException)
            {
                // zu teuer: als kein Treffer werten
            }
        }
        return null;
    }

    /// <summary>Erste passende Eol-Regel (Reihenfolge zählt, apps.local.json zuerst).</summary>
    public EolRule? EolFor(string name, string? publisher)
    {
        foreach (var r in Eol)
        {
            try
            {
                if (!r.MatchRegex!.IsMatch(name)) continue;
                if (r.PublisherRegex != null && !r.PublisherRegex.IsMatch(publisher ?? "")) continue;
                if (r.ExcludeRegex?.IsMatch(name) == true) continue;
                return r;
            }
            catch (RegexMatchTimeoutException)
            {
                // zu teuer: als kein Treffer werten
            }
        }
        return null;
    }

    public AppDefinition? ById(string? id) =>
        id == null ? null : Apps.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    public AppDefinition? MatchFor(string displayName)
    {
        foreach (var a in Apps)
        {
            try
            {
                if (a.MatchRegex!.IsMatch(displayName) && !(a.ExcludeRegex?.IsMatch(displayName) ?? false))
                    return a;
            }
            catch (RegexMatchTimeoutException)
            {
                // Regex zu teuer: als kein Treffer werten.
            }
        }
        return null;
    }
}
