using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

public enum PackageState { Unknown, Missing, Current, Outdated }

/// <summary>Status of one package on one server (M9-07): installiert / veraltet / fehlt, plus the F-05 hint.</summary>
public sealed record PackageServerStatus(PackageState State, string? Version, int Installs, string Text)
{
    /// <summary>Owner rule F-05: more than one installation of the same app on a server.</summary>
    public bool Duplicate => Installs > 1;

    /// <summary>M6-08: a matching installation is on the unwanted list; the package must not update it (review M6-08).</summary>
    public string? BlockedReason { get; init; }
}

/// <summary>Detection of an own package in a server's inventory (pure, self-test).</summary>
public static class PackageStatus
{
    public static Regex? DetectRegex(PackageManifest m)
    {
        try { return string.IsNullOrWhiteSpace(m.Detect?.Match) ? null : new Regex(m.Detect.Match, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { return null; }
    }

    /// <summary>
    /// <paramref name="software"/> = the server's inventory, <paramref name="scanned"/> = an inventory exists at all.
    /// The highest installed version decides; two or more installations are reported (F-05).
    /// </summary>
    /// <summary>
    /// M9-09: same states for a catalog app: installations are the inventory entries mapped to <paramref name="appId"/>.
    /// </summary>
    public static PackageServerStatus ForApp(IEnumerable<SoftwareEntry>? software, bool scanned, string appId, string latest, int? compareParts)
    {
        if (!scanned || software == null) return new PackageServerStatus(PackageState.Unknown, null, 0, "nicht gescannt");
        var found = software.Where(s => string.Equals(s.AppId, appId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0) return new PackageServerStatus(PackageState.Missing, null, 0, "fehlt");
        var best = found.Select(s => s.InstalledVersion).OrderByDescending(v => v, Comparer<string?>.Create((a, b) => VersionUtil.Compare(a, b))).First();
        var dup = found.Count > 1 ? $" · {found.Count} Installationen (F-05)" : "";
        var blocked = found.FirstOrDefault(s => s.Status == SoftwareStatus.Blocked)?.BlockedReason;
        var cmp = compareParts is int p && p > 0 ? VersionUtil.Compare(best, latest, p) : VersionUtil.Compare(best, latest);
        return cmp >= 0
            ? new PackageServerStatus(PackageState.Current, best, found.Count, $"installiert {best}{dup}") { BlockedReason = blocked }
            : new PackageServerStatus(PackageState.Outdated, best, found.Count, $"veraltet {best}{dup}") { BlockedReason = blocked };
    }

    public static PackageServerStatus For(IEnumerable<SoftwareEntry>? software, bool scanned, PackageManifest newest)
    {
        if (!scanned || software == null) return new PackageServerStatus(PackageState.Unknown, null, 0, "nicht gescannt");
        var rx = DetectRegex(newest);
        if (rx == null) return new PackageServerStatus(PackageState.Unknown, null, 0, "Erkennung ungültig");
        var found = software.Where(s => !string.IsNullOrEmpty(s.Name) && rx.IsMatch(s.Name)).ToList();
        if (found.Count == 0) return new PackageServerStatus(PackageState.Missing, null, 0, "fehlt");
        var best = found.Select(s => s.InstalledVersion).OrderByDescending(v => v, Comparer<string?>.Create((a, b) => VersionUtil.Compare(a, b))).First();
        var dup = found.Count > 1 ? $" · {found.Count} Installationen (F-05)" : "";
        var blocked = found.FirstOrDefault(s => s.Status == SoftwareStatus.Blocked)?.BlockedReason;
        return VersionUtil.Compare(best, newest.Version) >= 0
            ? new PackageServerStatus(PackageState.Current, best, found.Count, $"installiert {best}{dup}") { BlockedReason = blocked }
            : new PackageServerStatus(PackageState.Outdated, best, found.Count, $"veraltet {best}{dup}") { BlockedReason = blocked };
    }
}
