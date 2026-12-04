using System.Linq;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// M9-09: new install of a catalog app (vendor installer, not an own package) on servers that do not have it yet.
/// The source (version, URL, SHA256, silent switches) comes from an existing installation's "Updates prüfen" result.
/// New installs are always x64; a source that depends on the installed major version cannot be used.
/// </summary>
public static class CatalogInstall
{
    public const string NewArch = "x64";

    /// <summary>Null = the app can be installed new; otherwise the reason shown to the admin.</summary>
    public static string? Refusal(AppDefinition? def)
    {
        if (def == null) return "keine Zuordnung in apps.json";
        if (def.SourceKind == "package") return "eigenes Paket – auf der Seite „Pakete“ installieren";
        if (def.CheckOnly) return "nur Versionsprüfung (CheckOnly)";
        if (!def.Download) return "Installation über das Tool aus (\"Download\": false)";
        if (UpdateMatcher.Uses(def, "{major}")) return "Quelle hängt von der installierten Hauptversion ab ({major})";
        return null;
    }

    /// <summary>
    /// The installation whose resolved source a new x64 install uses: same app, with version and URL, installed as
    /// x64 (a fixed source of an x86-only definition is never relabelled x64), not on the unwanted list, and for winget
    /// results only an x64 or neutral installer (review M9-09). Null when none (then "Updates prüfen" first).
    /// </summary>
    public static SoftwareEntry? Template(AppDefinition def, IEnumerable<SoftwareEntry> entries, bool requireUri = true)
    {
        return entries
            .Where(e => string.Equals(e.AppId, def.Id, StringComparison.OrdinalIgnoreCase)
                        && e.Status != SoftwareStatus.Blocked
                        && !string.IsNullOrWhiteSpace(e.LatestVersion) && (!requireUri || !string.IsNullOrWhiteSpace(e.LatestUri))
                        && RepoRetention.ArchOf(e.Architecture) == NewArch
                        && (!e.LatestFromWinget || e.LatestArch is "x64" or "neutral"))
            .OrderByDescending(e => e.LatestVersion, VersionUtil.Comparer)
            .FirstOrDefault();
    }

    /// <summary>
    /// M9-09: why a picker row cannot be chosen for this catalog app (null = choosable). This dialog only installs
    /// new: a server that has the app is updated through the normal update path with its own source and
    /// architecture ("Auswahl installieren"), never with the new-install template (re-review M9-09).
    /// </summary>
    public static string? RowBlock(PackageServerStatus state) => state.State switch
    {
        PackageState.Current => "bereits aktuell",
        PackageState.Outdated => "schon installiert – Update über „Auswahl installieren“",
        _ => null,
    };

    /// <summary>Install entry for a server without the app: no installed version, x64, source from the template.</summary>
    public static SoftwareEntry NewEntry(SoftwareEntry template, AppDefinition def) => new()
    {
        Name = template.Name,
        Publisher = template.Publisher,
        AppId = def.Id,
        Architecture = NewArch,
        InstalledVersion = null,
        LatestVersion = template.LatestVersion,
        LatestUri = template.LatestUri,
        LatestSha256 = template.LatestSha256,
        LatestSilent = template.LatestSilent,
        // F-09 self-review: keep the source's origin so a winget installer is stored per architecture (@x64)
        LatestFromWinget = template.LatestFromWinget,
        LatestArch = template.LatestArch,
        CompareParts = def.CompareParts,
        Category = SoftwareCategory.Checked,
        Downloadable = true,
    };
}
