using System.Linq;
using System.Text.RegularExpressions;

namespace ServerSoftwareManager.Services;

/// <summary>Outcome of the check after an install. Verified: true = bestätigt, false = nicht bestätigt, null = fehlgeschlagen.</summary>
public sealed record InstallVerification(bool? Verified, string? FoundVersion, string Text)
{
    public string Label => Verified switch
    {
        true => "bestätigt",
        false => "nicht bestätigt",
        null => "fehlgeschlagen",
    };
}

/// <summary>
/// Post-install verification (M6-03): an install counts only when the rescan shows the target
/// version. Exit code 0 alone is "installiert, nicht bestätigt".
/// </summary>
public static class InstallVerify
{
    // Components may be separated by "." or "_" (Java 1.8.0_421); text after the number is dropped
    private static readonly Regex VersionToken = new(@"\d+(?:[._]\d+)*", RegexOptions.CultureInvariant);

    /// <summary>
    /// The version number only: "24.09 (x64)" → "24.09", so suffix digits never count; "1.8.0_421" →
    /// "1.8.0.421", so update numbers after "_" still count (review M6-03, round 2).
    /// </summary>
    public static string? Normalize(string? version) =>
        string.IsNullOrWhiteSpace(version) ? null
        : VersionToken.Match(version) is { Success: true } m ? m.Value.Replace('_', '.') : version.Trim();

    /// <param name="found">Entries of the same app on the server after the rescan (version, architecture).</param>
    /// <param name="exact">Rollback (M6-07): only the target version itself confirms; a newer one means the downgrade did not happen.</param>
    public static InstallVerification Evaluate(bool installSuccess, bool rebootRequired, bool rescanOk,
        IEnumerable<(string? Version, string? Arch)> found, string? target, int? compareParts, string? arch, bool exact = false)
    {
        if (!installSuccess) return new(null, null, "fehlgeschlagen");
        if (!rescanOk) return new(false, null, "installiert, nicht bestätigt (Neuscan fehlgeschlagen)");

        var targetNorm = Normalize(target);
        var targetMajor = UpdateMatcher.MajorOf(targetNorm);
        var pool = found
            .Where(f => !string.IsNullOrWhiteSpace(f.Version))
            // Another architecture never confirms (an x86 key is a different installation)
            .Where(f => string.IsNullOrEmpty(arch) || string.IsNullOrEmpty(f.Arch) || string.Equals(f.Arch, arch, StringComparison.OrdinalIgnoreCase))
            .Select(f => Normalize(f.Version)!)
            // Same release line as the target: a parallel .NET 9 must not confirm an 8.0 update
            .Where(v => targetMajor == null || UpdateMatcher.MajorOf(v) == targetMajor)
            .ToList();
        var best = pool.OrderByDescending(v => v, Comparer<string>.Create((a, b) => VersionUtil.Compare(a, b))).FirstOrDefault();
        if (exact && targetNorm != null)
        {
            // Rollback: every entry of this app (any release line, same architecture) must be exactly the target, full
            // version, no CompareParts; a newer or a left-over one = not rolled back (review M6-07)
            var all = found.Where(f => !string.IsNullOrWhiteSpace(f.Version))
                .Where(f => string.IsNullOrEmpty(arch) || string.IsNullOrEmpty(f.Arch) || string.Equals(f.Arch, arch, StringComparison.OrdinalIgnoreCase))
                .Select(f => Normalize(f.Version)!).ToList();
            var other = all.FirstOrDefault(v => VersionUtil.Compare(v, targetNorm) != 0);
            if (all.Count > 0 && other == null) return new(true, targetNorm, $"bestätigt ({targetNorm})");
            if (all.Count == 0)
                return rebootRequired ? new(false, null, "Neustart nötig, Software nach dem Neustart erneut prüfen")
                                      : new(false, null, "installiert, nicht bestätigt (nicht im Inventar gefunden)");
            return rebootRequired
                ? new(false, other, $"Neustart nötig, Version noch {other}")
                : new(false, other, $"installiert, nicht bestätigt: gefunden {other}, erwartet {target} (Installer verweigert evtl. ältere Version)");
        }

        if (best == null)
            return rebootRequired
                ? new(false, null, "Neustart nötig, Software nach dem Neustart erneut prüfen")
                : new(false, null, "installiert, nicht bestätigt (in dieser Reihe/Architektur nicht im Inventar gefunden)");
        if (targetNorm == null)
            return new(false, best, $"installiert, nicht bestätigt (Zielversion unbekannt, gefunden {best})");
        if (VersionUtil.Compare(best, targetNorm, compareParts) >= 0)
            return new(true, best, $"bestätigt ({best})");
        return rebootRequired
            ? new(false, best, $"Neustart nötig, Version noch alt ({best})")
            : new(false, best, $"installiert, nicht bestätigt: gefunden {best}, erwartet {target}");
    }
}
