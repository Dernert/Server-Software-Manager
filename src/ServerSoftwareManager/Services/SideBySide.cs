using System.Linq;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// F-05, owner rule 2026-11-19: there is only one installation of an app on a server. The tool never creates a second one:
/// an update to a new major that installs next to the old one ("SideBySide": true in apps.json, e.g. SSMS 19 → 20; own
/// packages always) is not offered. The admin removes the old one (Deinstallieren) and installs the new one
/// ("Installieren auf …"). Automatic removal was dropped after the review of F-05: an uninstall command is not
/// reliably tied to one installation, so it could remove the new version.
/// </summary>
public static class SideBySide
{
    /// <summary>The update would install a new major next to the old one.</summary>
    public static bool IsMajorUpgrade(SoftwareEntry e, AppDefinition? def) =>
        def != null && (def.SideBySide || def.SourceKind == "package")
        && !string.IsNullOrWhiteSpace(e.InstalledVersion) && !string.IsNullOrWhiteSpace(e.LatestVersion)
        && UpdateMatcher.MajorOf(InstallVerify.Normalize(e.InstalledVersion)) != UpdateMatcher.MajorOf(InstallVerify.Normalize(e.LatestVersion));

    /// <summary>Null = the update may run; otherwise why the major upgrade is not offered and what to do instead.</summary>
    public static string? Block(SoftwareEntry e, AppDefinition? def) =>
        IsMajorUpgrade(e, def)
            ? def!.SourceKind == "package"
                ? "neue Hauptversion installiert sich neben der alten – erst die alte deinstallieren (Rechtsklick → Deinstallieren …), dann das Paket mit „Installieren auf …“ (F-05)"
                : "neue Hauptversion installiert sich neben der alten – Rechtsklick → „Auf neue Hauptversion umsteigen …“ (erst alte entfernen, dann neue installieren, F-05/F-10)"
            : null;

    /// <summary>
    /// F-05 for new installs (M9-09): another member of the same product family ("Family" in apps.json, e.g. SSMS 18–22
    /// under different ids) is installed on the server. Null = none.
    /// </summary>
    public static string? FamilyMember(IEnumerable<SoftwareEntry> software, AppDefinition def, Func<string?, AppDefinition?> byId)
    {
        if (string.IsNullOrWhiteSpace(def.Family)) return null;
        // Mapped members by id, unmapped ones (e.g. SSMS 17) by the family's display-name rule (re-review F-05)
        System.Text.RegularExpressions.Regex? rx = null;
        try { if (!string.IsNullOrWhiteSpace(def.FamilyMatch)) rx = new(def.FamilyMatch, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { rx = null; }
        var other = software.FirstOrDefault(s => !string.Equals(s.AppId, def.Id, StringComparison.OrdinalIgnoreCase)
            && (s.AppId != null && string.Equals(byId(s.AppId)?.Family, def.Family, StringComparison.OrdinalIgnoreCase)
                || rx != null && !string.IsNullOrEmpty(s.Name) && rx.IsMatch(s.Name)));
        return other == null ? null : $"{other.Name} {other.InstalledVersion} installiert – erst deinstallieren (F-05, eine Installation je App)";
    }

    /// <summary>
    /// After an install: older versions of the app still listed next to the target version ("alte Version noch vorhanden").
    /// Same-version rows (e.g. x86 and x64) are not reported.
    /// </summary>
    public static List<string?> OlderLeft(IEnumerable<SoftwareEntry> matches, string? target, int? compareParts) =>
        matches.Where(m => !string.IsNullOrWhiteSpace(m.InstalledVersion) && VersionUtil.Compare(m.InstalledVersion, target, compareParts) < 0)
            .Select(m => m.InstalledVersion).ToList();
}
