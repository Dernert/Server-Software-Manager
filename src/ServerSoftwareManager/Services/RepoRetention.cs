using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>One repo folder the cleanup would delete.</summary>
public sealed record RepoCandidate(string AppId, string Version, string Folder, long Bytes);

/// <summary>
/// Repo retention and rollback availability (M6-07). Nothing is deleted automatically; the cleanup dialog
/// shows <see cref="Candidates"/> and deletes only after confirmation.
/// </summary>
public static class RepoRetention
{
    /// <summary>History window in which a FromVersion keeps its installer.</summary>
    public static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(90);

    // "@" never appears in a source version, so a legacy folder "2.0-x64" is never read as version 2.0, x64 (review F-08)
    private static readonly Regex ArchSuffix = new(@"^(?<v>.+)@(?<a>x86|x64|arm64)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    /// <summary>Architecture as the repo names it: "x64" when unknown (same default as the {arch} placeholder).</summary>
    public static string ArchOf(string? arch) => string.IsNullOrWhiteSpace(arch) ? "x64" : arch.Trim().ToLowerInvariant();

    /// <summary>
    /// F-08: repo key (version folder name) of an installer. Apps whose download depends on the architecture get one
    /// folder per architecture ("8.0.22@x64", "8.0.22@x86"); all others keep the plain version.
    /// </summary>
    public static string Key(string version, string? arch, bool perArch) => perArch ? $"{version}@{ArchOf(arch)}" : version;

    /// <summary>
    /// F-08: repo key of an install entry. Rollback entries already carry the repo folder in LatestVersion;
    /// otherwise the version, plus the architecture for apps whose download depends on it.
    /// </summary>
    public static string InstallKey(SoftwareEntry e, AppDefinition? def, bool rollback) =>
        rollback ? e.LatestVersion! : Key(e.LatestVersion!, e.Architecture, PerArch(def, e));

    /// <summary>
    /// F-09: this entry's installer is stored per architecture: the definition uses {arch}/winget, or the source is a
    /// winget result (also the fallback for Evergreen), which always picks the installer by architecture.
    /// </summary>
    public static bool PerArch(AppDefinition? def, SoftwareEntry e) => UsesArch(def) || e.LatestFromWinget;

    /// <summary>F-08: "8.0.22@x64" → ("8.0.22", "x64"); a plain or old folder → (folder, null).</summary>
    public static (string Version, string? Arch) SplitKey(string folder)
    {
        var m = ArchSuffix.Match(folder);
        return m.Success ? (m.Groups["v"].Value, m.Groups["a"].Value.ToLowerInvariant()) : (folder, null);
    }

    private static readonly Regex Numbers = new(@"\d+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Does a version as the registry shows it ("8.0.11.34221") belong to a repo folder named by the source version
    /// ("8.0.11")? Equal under <paramref name="compareParts"/>, or one number sequence is a prefix of the other. Generous
    /// on purpose: for retention a plausible match protects the folder (review M6-07).
    /// </summary>
    public static bool SameVersion(string? display, string folder, int? compareParts = null)
    {
        if (string.IsNullOrWhiteSpace(display)) return false;
        if (string.Equals(DownloadService.Safe(display), folder, StringComparison.OrdinalIgnoreCase)) return true;
        var a = Numbers.Matches(InstallVerify.Normalize(display) ?? display).Select(m => m.Value.TrimStart('0').PadLeft(1, '0')).ToList();
        var b = Numbers.Matches(InstallVerify.Normalize(folder) ?? folder).Select(m => m.Value.TrimStart('0').PadLeft(1, '0')).ToList();
        if (a.Count == 0 || b.Count == 0) return false;
        if (compareParts is int p && p > 0 && VersionUtil.Compare(display, folder, p) == 0) return true;
        var n = Math.Min(a.Count, b.Count);
        return a.Take(n).SequenceEqual(b.Take(n));
    }

    /// <summary>
    /// Pure rule for one app: keep the newest <paramref name="keepNewest"/> versions (at least 1), every version that
    /// matches an installed one and every version that matches a recent FromVersion (<see cref="SameVersion"/>).
    /// </summary>
    public static (List<string> Keep, List<string> Delete) Split(IEnumerable<string> repoVersions, int keepNewest,
        IEnumerable<string?> installed, IEnumerable<string?> recentFrom, int? compareParts = null)
    {
        var used = installed.Concat(recentFrom).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        var folders = repoVersions.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // F-08: "8.0.22-x64" and "8.0.22-x86" are one version; the rule counts and keeps them together
        var bases = folders.Select(f => SplitKey(f).Version).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(v => v, VersionUtil.Comparer).ToList();
        var newest = bases.Take(Math.Max(1, keepNewest)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keepBases = bases.Where(v => newest.Contains(v) || used.Any(u => SameVersion(u, v, compareParts))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = folders.OrderByDescending(f => SplitKey(f).Version, VersionUtil.Comparer).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var keep = ordered.Where(f => keepBases.Contains(SplitKey(f).Version)).ToList();
        return (keep, ordered.Except(keep, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Versions of an app that are still installed somewhere (inventory) or were replaced recently (history).</summary>
    public static (List<string?> Installed, List<string?> RecentFrom) Usage(string appId, IEnumerable<ServerInfo> servers,
        IEnumerable<InstallRecord> history, DateTime now)
    {
        var installed = servers.SelectMany(s => s.Software)
            .Where(e => string.Equals(e.AppId, appId, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.InstalledVersion).ToList();
        var recent = history
            .Where(h => string.Equals(h.AppId, appId, StringComparison.OrdinalIgnoreCase) && now - h.Time <= HistoryWindow)
            .Select(h => h.FromVersion).ToList();
        return (installed, recent);
    }

    /// <summary>A real repo download folder: no junction/symlink on the way and a download.json in it.</summary>
    public static bool IsDownloadFolder(string appDir, string versionDir)
    {
        try
        {
            foreach (var d in new[] { appDir, versionDir })
                if (new DirectoryInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            return File.Exists(Path.Combine(versionDir, "download.json"));
        }
        catch (Exception) { return false; }
    }

    /// <summary>Version folders of one app that hold a download (download.json), as the repo names them.</summary>
    public static List<string> RepoVersions(AppSettings s, string appId)
    {
        var appDir = Path.Combine(DownloadService.RepoRoot(s), DownloadService.Safe(appId));
        if (!Directory.Exists(appDir)) return new List<string>();
        return Directory.EnumerateDirectories(appDir).Where(d => IsDownloadFolder(appDir, d))
            .Select(d => Path.GetFileName(d)!).ToList();
    }

    /// <summary>
    /// The one repo folder that belongs to <paramref name="version"/>; null when none or more than one version matches.
    /// F-08: with <paramref name="arch"/> only folders for that architecture or old folders without one (download.json
    /// decides later) count, the architecture folder first. Without it, any architecture of the one matching version.
    /// </summary>
    public static string? FindFolder(IEnumerable<string> repoVersions, string version, int? compareParts, string? arch = null)
    {
        // The version is decided over ALL folders first (same answer for the history column and the rollback),
        // then the architecture picks the folder of that version (review F-08)
        var all = repoVersions.Select(f => (Folder: f, Key: SplitKey(f))).ToList();
        var safe = DownloadService.Safe(version);
        var exact = all.Where(x => string.Equals(x.Key.Version, safe, StringComparison.OrdinalIgnoreCase)).ToList();
        var hits = exact.Count > 0 ? exact : all.Where(x => SameVersion(version, x.Key.Version, compareParts)).ToList();
        if (hits.Select(x => x.Key.Version).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1) return null;
        var want = arch == null ? null : ArchOf(arch);
        return hits.Where(x => want == null || x.Key.Arch == null || x.Key.Arch == want)
            .OrderByDescending(x => want != null && x.Key.Arch == want).ThenBy(x => x.Folder, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Folder).FirstOrDefault();
    }

    /// <summary>
    /// Repo folders (&lt;Repo&gt;\&lt;AppId&gt;\&lt;Version&gt;) the cleanup may delete: only real download folders
    /// (download.json, no junction). Packages live elsewhere and are never touched.
    /// </summary>
    public static List<RepoCandidate> Candidates(AppSettings s, IEnumerable<ServerInfo> servers, IEnumerable<InstallRecord> history,
        DateTime now, Func<string, int?> compareParts)
    {
        var root = DownloadService.RepoRoot(s);
        var result = new List<RepoCandidate>();
        if (!Directory.Exists(root)) return result;
        var srv = servers.ToList();
        var hist = history.ToList();
        foreach (var appDir in Directory.EnumerateDirectories(root))
        {
            var appId = Path.GetFileName(appDir);
            if (new DirectoryInfo(appDir).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            var versions = Directory.EnumerateDirectories(appDir).Where(d => IsDownloadFolder(appDir, d)).Select(d => Path.GetFileName(d)!).ToList();
            if (versions.Count == 0) continue;
            var (installed, recent) = Usage(appId, srv, hist, now);
            foreach (var v in Split(versions, s.RepoKeepVersions, installed, recent, compareParts(appId)).Delete)
            {
                var folder = Path.Combine(appDir, v);
                long bytes;
                try { bytes = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); }
                catch (Exception) { bytes = 0; }
                result.Add(new RepoCandidate(appId, v, folder, bytes));
            }
        }
        return result.OrderBy(c => c.AppId, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Version, VersionUtil.Comparer).ToList();
    }

    /// <summary>The download depends on the server's architecture ("{arch}" in the catalog filter or URL).</summary>
    /// <remarks>Same rule as the source resolver (<see cref="UpdateMatcher.Key"/>): any {arch} placeholder (filter, URL, tag,
    /// asset, link, template, winget id) or a winget source, which always picks the installer by architecture (review F-08).</remarks>
    public static bool UsesArch(AppDefinition? def) => def != null && (UpdateMatcher.Uses(def, "{arch}") || def.SourceKind == "winget");

    /// <summary>
    /// Can the record be turned back? Only successful installs and rollbacks with a FromVersion.
    /// <paramref name="available"/> says whether the old installer (repo) or old package version exists,
    /// or returns the reason why not (e.g. "nur Versionsprüfung").
    /// </summary>
    public static (bool Possible, string Text) RollbackState(InstallRecord r, Func<string, string, string?> available)
    {
        if (r.Action == "uninstall" || string.IsNullOrWhiteSpace(r.FromVersion) || string.IsNullOrWhiteSpace(r.AppId) || !r.Success)
            return (false, "–");
        var why = available(r.AppId, r.FromVersion!);
        return why == null ? (true, $"rollback possible ({r.FromVersion})") : (false, why);
    }
}
