using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

public sealed class LatestInfo
{
    public string? Version { get; set; }
    public string? Uri { get; set; }
    public string? Sha256 { get; set; }
    public string? Error { get; set; }

    /// <summary>Evergreen meldet "Support = eol" für diese Reihe (z. B. .NET 8).</summary>
    public bool Eol { get; set; }

    /// <summary>Silent-Parameter aus dem winget-Manifest (nur wenn apps.json keinen vorgibt).</summary>
    public string? Silent { get; set; }

    /// <summary>winget-InstallerType (msi, wix, inno, nullsoft, burn, exe, zip …).</summary>
    public string? InstallerType { get; set; }

    /// <summary>Gesetzt, wenn das Ergebnis aus winget stammt (auch als Ersatz für Evergreen).</summary>
    public string? WingetId { get; set; }

    /// <summary>M9-09: architecture of the chosen winget installer (x64, x86, neutral …); null for other sources.</summary>
    public string? Arch { get; set; }
}

/// <summary>Letztes Evergreen-Ergebnis pro App und Architektur (data/latest.json).</summary>
public sealed class LatestCache
{
    public DateTime? Checked { get; set; }
    public string? ModuleVersion { get; set; }
    public Dictionary<string, LatestInfo> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "data", "latest.json");

    public static LatestCache Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var c = JsonSerializer.Deserialize<LatestCache>(File.ReadAllText(FilePath));
                if (c != null)
                {
                    c.Entries = new Dictionary<string, LatestInfo>(c.Entries, StringComparer.OrdinalIgnoreCase);
                    return c;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"latest.json nicht lesbar ({FilePath})", ex);
        }
        return new LatestCache();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        // Signed or credential-carrying download links stay in memory only (review F-04, round 3):
        // after a restart "Updates prüfen" fetches them again
        var disk = new LatestCache { Checked = Checked, ModuleVersion = ModuleVersion, Entries = new Dictionary<string, LatestInfo>(StringComparer.OrdinalIgnoreCase) };
        foreach (var (k, v) in Entries)
            if (v.Uri == null || !Uri.TryCreate(v.Uri, UriKind.Absolute, out var u) || !WebSourceService.HasSecretParts(u)) disk.Entries[k] = v;
        File.WriteAllText(tmp, JsonSerializer.Serialize(disk, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>Verbindet Inventar, apps.json und Evergreen-Ergebnisse.</summary>
public static class UpdateMatcher
{
    private static readonly Regex FirstNumber = new(@"\d+", RegexOptions.Compiled);

    public static string? MajorOf(string? version) => version == null ? null : FirstNumber.Match(version) is { Success: true } m ? m.Value : null;

    public static bool Uses(AppDefinition def, string placeholder) =>
        def.Filter.Values.Concat(new[] { def.Url, def.Tag, def.Asset, def.Link, def.UrlTemplate, def.WingetId })
            .Any(v => v != null && v.Contains(placeholder, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// F-09: cache key of a winget result that replaces a failed Evergreen query, always per installation architecture,
    /// so x86 and x64 installations of an app without {arch} never share one fallback installer.
    /// </summary>
    public static string FallbackKey(string key, string? arch) => key + "|winget-" + RepoRetention.ArchOf(arch);

    /// <summary>
    /// F-09: the source for one installation. A failed Evergreen query is replaced only by the winget fallback for the
    /// installation's architecture. A shared fallback stored under the plain key by older versions is ignored (stale).
    /// </summary>
    public static LatestInfo? Lookup(LatestCache cache, AppDefinition def, string? arch, string? major)
    {
        var key = Key(def, arch, major);
        var li = cache.Entries.GetValueOrDefault(key);
        if (def.SourceKind != "evergreen") return li;
        if (li is { WingetId: not null } && !Uses(def, "{arch}")) li = null;   // pre-F-09 shared fallback
        if (li == null || li.Error != null)
        {
            var fb = cache.Entries.GetValueOrDefault(FallbackKey(key, arch));
            if (fb is { Error: null } && !string.IsNullOrWhiteSpace(fb.Version)) return fb;
        }
        return li;
    }

    public static string Key(AppDefinition def, string? arch, string? major)
    {
        var key = def.Id;
        // winget wählt den Installer immer nach Architektur
        if (Uses(def, "{arch}") || def.SourceKind == "winget") key += "|" + (string.IsNullOrWhiteSpace(arch) ? "x64" : arch);
        if (Uses(def, "{major}")) key += "|v" + (major ?? "?");
        return key;
    }

    /// <summary>Alle (App, Architektur, Hauptversion)-Kombinationen, die im Inventar vorkommen.</summary>
    public static List<(AppDefinition Def, string? Arch, string? Major)> Needed(IEnumerable<ServerInfo> servers, AppCatalog catalog) =>
        servers.SelectMany(s => s.Software)
            .Select(sw => (Def: catalog.MatchFor(sw.Name), Arch: sw.Architecture, Major: MajorOf(sw.InstalledVersion)))
            .Where(x => x.Def != null)
            .Select(x => (x.Def!, x.Arch, x.Major))
            .GroupBy(x => Key(x.Item1, x.Arch, x.Major), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

    /// <summary>Überträgt die Evergreen-Antwort in den Cache.</summary>
    public static void Fill(LatestCache cache, IEnumerable<(AppDefinition Def, string? Arch, string? Major)> needed, EvergreenQueryResult result)
    {
        foreach (var (def, arch, major) in needed)
        {
            if (def.SourceKind != "evergreen") continue;
            var key = Key(def, arch, major);
            if (!result.Apps.TryGetValue(def.Evergreen, out var ar))
            {
                cache.Entries[key] = new LatestInfo { Error = $"Evergreen: keine Antwort für {def.Evergreen}" };
                continue;
            }
            if (ar.Error != null)
            {
                cache.Entries[key] = new LatestInfo { Error = $"Evergreen {def.Evergreen}: {ar.Error}" };
                continue;
            }

            var item = EvergreenService.Pick(ar.Items, def, arch, major);
            if (item == null)
            {
                var filter = string.Join(", ", def.Filter.Select(f => $"{f.Key}={EvergreenService.ResolveFilter(f.Value, arch, major)}"));
                cache.Entries[key] = new LatestInfo
                {
                    Error = $"Evergreen {def.Evergreen}: kein Eintrag passt zum Filter ({filter}). {ar.Items.Count} Einträge geliefert.",
                };
                continue;
            }

            cache.Entries[key] = new LatestInfo
            {
                Version = item.GetValueOrDefault("Version"),
                Uri = item.GetValueOrDefault("URI") ?? item.GetValueOrDefault("Uri"),
                Sha256 = NullIfEmpty(item.GetValueOrDefault("Sha256")),
                Eol = string.Equals(item.GetValueOrDefault("Support"), "eol", StringComparison.OrdinalIgnoreCase),
            };
        }
        cache.Checked = DateTime.Now;
        cache.ModuleVersion = result.ModuleVersion;
    }

    /// <summary>Überträgt Ergebnisse der Nicht-Evergreen-Quellen (WebSourceService) in den Cache.</summary>
    public static void Fill(LatestCache cache, IReadOnlyDictionary<string, LatestInfo> web)
    {
        foreach (var (key, info) in web) cache.Entries[key] = info;
        cache.Checked = DateTime.Now;
    }

    /// <summary>Setzt Kategorie, LatestVersion und Hinweis auf allen Software-Einträgen. Nur auf dem UI-Thread aufrufen.</summary>
    public static void Apply(IEnumerable<ServerInfo> servers, AppCatalog catalog, LatestCache cache)
    {
        foreach (var srv in servers)
        {
            foreach (var sw in srv.Software)
            {
                sw.AppId = null;
                sw.EolCategoryBefore = null;
                sw.CompareParts = null;
                sw.CheckOnly = false;
                sw.Downloadable = false;
                sw.IsPackage = false;
                sw.LatestSilent = null;
                sw.LatestUri = null;
                sw.LatestSha256 = null;
                sw.LatestArch = null;
                sw.LatestFromWinget = false;

                var def = catalog.MatchFor(sw.Name);
                if (def != null)
                {
                    sw.AppId = def.Id;
                    sw.CompareParts = def.CompareParts;
                    sw.CheckOnly = def.CheckOnly;
                    sw.Category = SoftwareCategory.Checked;
                    sw.Downloadable = def.Download;
                    sw.IsPackage = def.SourceKind == "package";
                    var extra = (def.CheckOnly ? " · nur Versionsprüfung, Update manuell" : "") +
                                (!def.Download && !sw.IsPackage ? " · kein Download über das Tool" : "") +
                                (def.Note != null ? " · " + def.Note : "");
                    // Own packages: the newest version in Packages is "latest", no "Updates prüfen" needed (M9-06)
                    var li = sw.IsPackage ? PackageStore.Latest(def) : Lookup(cache, def, sw.Architecture, MajorOf(sw.InstalledVersion));
                    if (li != null && !string.IsNullOrWhiteSpace(li.Version))
                    {
                        sw.LatestUri = li.Uri;
                        sw.LatestSha256 = li.Sha256;
                        sw.LatestSilent = li.Silent;
                        sw.LatestArch = li.Arch;   // M9-09
                        sw.LatestFromWinget = li.WingetId != null;
                        if (li.WingetId != null && def.SourceKind != "winget")
                            extra += $" · Evergreen lieferte nichts, Ersatz aus winget {li.WingetId}";
                        sw.LatestVersion = li.Version;
                        if (li.Eol)
                        {
                            sw.Category = SoftwareCategory.Eol;
                            sw.UpdateNote = $"Support beendet laut Evergreen (letzte Version dieser Reihe: {li.Version}){extra}";
                        }
                        else
                        {
                            sw.UpdateNote = $"{def.SourceLabel} · geprüft {cache.Checked:dd.MM.yyyy HH:mm}{extra}";
                        }
                    }
                    else
                    {
                        sw.LatestVersion = null;
                        sw.UpdateNote = (li?.Error ?? "Noch nicht geprüft (\"Updates prüfen\")") + extra;
                    }
                }
                else
                {
                    sw.LatestVersion = null;
                    var rule = catalog.CategoryFor(sw.Name, sw.Publisher);
                    if (rule != null)
                    {
                        sw.Category = rule.Category switch
                        {
                            "component" => SoftwareCategory.Component,
                            "managed" => SoftwareCategory.Managed,
                            _ => SoftwareCategory.Eol,
                        };
                        sw.UpdateNote = rule.Note ?? rule.Category;
                    }
                    else
                    {
                        sw.Category = SoftwareCategory.Unmapped;
                        sw.UpdateNote = "Keine Zuordnung in apps.json";
                    }
                }
                // F-05: a new major that would install next to the old one is never offered (also own packages)
                sw.SideBySideBlock = SideBySide.Block(sw, def);
                if (sw.SideBySideBlock != null) sw.UpdateNote = (sw.UpdateNote is { Length: > 0 } n ? n + " · " : "") + sw.SideBySideBlock;
                sw.RefreshStatus();
                sw.IsSelected = sw.CanUpdate;
            }
            srv.RefreshCounts();
        }
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
