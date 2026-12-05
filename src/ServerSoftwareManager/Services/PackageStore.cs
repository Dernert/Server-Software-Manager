using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>A loaded package version and the folder it lives in.</summary>
public sealed record PackageVersion(PackageManifest Manifest, string Folder)
{
    public string InstallerPath => Path.Combine(Folder, Manifest.Installer);
}

/// <summary>
/// Own packages under Packages\&lt;Id&gt;\&lt;Version&gt;\package.json (ADR 0005, M9-01).
/// Every package becomes a catalog app with Source "package"; the newest version is "latest".
/// </summary>
public static class PackageStore
{
    public const string ManifestName = "package.json";
    public const string UriPrefix = "package:";

    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public static string Root => Path.Combine(AppContext.BaseDirectory, "Packages");

    private static List<PackageVersion> _all = new();

    /// <summary>All valid package versions, newest first per Id.</summary>
    public static IReadOnlyList<PackageVersion> All => _all;

    private static List<PackageVersion>? _demo;

    /// <summary>Demo mode: a fixed list without files replaces Packages\ (M9-04/M9-06).</summary>
    public static void UseDemo(IEnumerable<PackageVersion> list)
    {
        _demo = list.ToList();
        _all = Sort(_demo);
    }

    public static bool IsDemo => _demo != null;

    /// <summary>
    /// Reads and validates one version folder's package.json straight from disk (no cache), so a
    /// withdrawn approval or changed hash counts at install time (review M9-05). Null with a reason on failure.
    /// </summary>
    public static PackageManifest? ReadManifest(string versionFolder, out string? problem)
    {
        problem = null;
        try
        {
            var file = Path.Combine(versionFolder, ManifestName);
            if (!File.Exists(file)) { problem = "package.json missing"; return null; }
            var m = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(file), Json);
            problem = m == null ? "package.json empty"
                : Validate(m, Path.GetFileName(Path.GetDirectoryName(versionFolder.TrimEnd('\\', '/'))), Path.GetFileName(versionFolder.TrimEnd('\\', '/')));
            return problem == null ? m : null;
        }
        catch (Exception ex)
        {
            problem = $"package.json not readable: {ex.Message}";
            return null;
        }
    }

    public static void Reload(string root)
    {
        if (_demo != null && string.Equals(root, Root, StringComparison.OrdinalIgnoreCase))
        {
            _all = Sort(_demo);
            return;
        }
        var list = new List<PackageVersion>();
        if (Directory.Exists(root))
        {
            foreach (var idDir in Directory.EnumerateDirectories(root))
            foreach (var verDir in Directory.EnumerateDirectories(idDir))
            {
                var file = Path.Combine(verDir, ManifestName);
                if (!File.Exists(file)) continue;
                try
                {
                    var m = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(file), Json);
                    var problem = m == null ? "leer" : Validate(m, Path.GetFileName(idDir), Path.GetFileName(verDir));
                    if (problem != null)
                    {
                        Log.Error($"Package {verDir} skipped: {problem}");
                        continue;
                    }
                    list.Add(new PackageVersion(m!, verDir));
                }
                catch (Exception ex)
                {
                    Log.Error($"Package {verDir} not readable", ex);
                }
            }
        }
        _all = Sort(list);
    }

    public static List<PackageVersion> Sort(IEnumerable<PackageVersion> list) => list
        .OrderBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
        .ThenByDescending(p => p.Manifest.Version, Comparer<string>.Create((a, b) => VersionUtil.Compare(a, b)))
        .ToList();

    public static PackageVersion? Newest(string id) =>
        _all.FirstOrDefault(p => string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

    public static PackageVersion? Find(string id, string version) =>
        _all.FirstOrDefault(p => string.Equals(p.Manifest.Id, id, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(p.Manifest.Version, version, StringComparison.OrdinalIgnoreCase));

    /// <summary>The package version behind a "package:&lt;Id&gt;/&lt;Version&gt;" URI from <see cref="Latest"/>.</summary>
    public static PackageVersion? FromUri(string? uri)
    {
        if (uri == null || !uri.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var rest = uri[UriPrefix.Length..];
        var slash = rest.IndexOf('/');
        return slash <= 0 ? null : Find(rest[..slash], rest[(slash + 1)..]);
    }

    /// <summary>A relative path that stays inside the package folder: no rooted, UNC, drive or ".." parts.</summary>
    public static bool IsSafeRelative(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Path.IsPathRooted(path) || path.Contains(':') || path.StartsWith(@"\\") || path.StartsWith("//")) return false;
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        var parts = path.Split('\\', '/');
        return parts.All(p => p.Length > 0 && p != "." && p != ".." && p.Trim() == p && !p.EndsWith('.'));
    }

    /// <summary>Null when valid, otherwise the reason (German, for the log and the UI).</summary>
    public static string? Validate(PackageManifest m, string? folderId = null, string? folderVersion = null)
    {
        if (!IdPattern.IsMatch(m.Id ?? "")) return $"invalid Id \"{m.Id}\"";
        if (folderId != null && !string.Equals(folderId, m.Id, StringComparison.OrdinalIgnoreCase)) return $"folder {folderId} does not match the Id {m.Id}";
        if (string.IsNullOrWhiteSpace(m.Version) || UpdateMatcher.MajorOf(m.Version) == null) return "version missing or without a number";
        // The version is a folder name on the admin PC and the server: no path characters (review M9-06)
        if (!Regex.IsMatch(m.Version, @"^[0-9A-Za-z][0-9A-Za-z._-]{0,31}$") || m.Version.Contains("..") || m.Version.EndsWith('.')) return $"version \"{m.Version}\" contains invalid characters";
        if (folderVersion != null && !string.Equals(folderVersion, m.Version, StringComparison.OrdinalIgnoreCase)) return $"folder {folderVersion} does not match the version {m.Version}";
        if (string.IsNullOrWhiteSpace(m.Name)) return "name missing";
        if (!IsSafeRelative(m.Installer)) return $"installer path invalid: {m.Installer}";
        var ext = Path.GetExtension(m.Installer).ToLowerInvariant();
        var kind = (m.Kind ?? "").ToLowerInvariant();
        if (kind is not ("msi" or "msp" or "exe") || ext != "." + kind) return $"Kind {m.Kind} does not match {m.Installer}";
        if (kind == "exe" && string.IsNullOrWhiteSpace(m.Silent)) return "EXE without silent parameters";
        // Transforms come only from the pinned list, never from Silent (review M9-06)
        if (m.Silent != null && Regex.IsMatch(m.Silent, @"(?i)\bTRANSFORMS\s*=")) return "TRANSFORMS belongs in the transform list, not in Silent";
        if (InstallService.ForcesRestart(m.Silent)) return "Silent forces a restart (/forcerestart, REBOOT=Force …) – not allowed";
        if (m.Transforms.Count > 0 && kind != "msi") return "Transforms only for MSI";
        foreach (var t in m.Transforms)
            if (!IsSafeRelative(t) || !t.EndsWith(".mst", StringComparison.OrdinalIgnoreCase) || t.Contains(';')) return $"transform invalid: {t}";
        if (m.Files.Count == 0) return "Dateiliste (Files) fehlt";
        foreach (var (path, hash) in m.Files)
        {
            if (!IsSafeRelative(path)) return $"path invalid: {path}";
            if (hash == null || !Regex.IsMatch(hash, "^[0-9a-fA-F]{64}$")) return $"SHA256 missing or invalid: {path}";
        }
        if (!m.Files.ContainsKey(m.Installer)) return $"installer {m.Installer} missing in Files";
        foreach (var t in m.Transforms)
            if (!m.Files.ContainsKey(t)) return $"transform {t} missing in Files";
        if (string.IsNullOrWhiteSpace(m.Detect?.Match)) return "detection (Detect.Match) missing";
        try { _ = new Regex(m.Detect.Match, RegexOptions.None, TimeSpan.FromMilliseconds(200)); }
        catch (Exception ex) { return $"Detect.Match is not a valid regex: {ex.Message}"; }
        if (m.Detect.ProductCode != null && !Regex.IsMatch(m.Detect.ProductCode, @"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$"))
            return "ProductCode invalid";
        return null;
    }

    /// <summary>Catalog entries for the newest version of every package (apps.json entries with the same Id win).</summary>
    public static IEnumerable<AppDefinition> CatalogApps() => _all
        .GroupBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
        .Select(g => g.First().Manifest)
        .Select(m => new AppDefinition
        {
            Id = AppId(m.Id),
            Match = m.Detect.Match!,
            Source = "package",
            Package = m.Id,
            Silent = m.Silent,
            UninstallSilent = m.UninstallSilent,   // checked like apps.json at uninstall time (M6-06)
            // Installed from Packages\ after the integrity check (M9-05) with folder copy (M9-06)
            CheckOnly = false,
            Download = false,   // the files are already in Packages, nothing to fetch
            Note = "own package" + (m.UnsignedApproved != null ? " · unsigned, approved" : ""),
        });

    public static string AppId(string packageId) => "pkg-" + packageId.ToLowerInvariant();

    /// <summary>"Latest" for a package app: the newest package version.</summary>
    public static LatestInfo Latest(AppDefinition def)
    {
        var p = def.Package == null ? null : Newest(def.Package);
        return p == null
            ? new LatestInfo { Error = $"Package {def.Package} not (or no longer) in Packages\\" }
            : new LatestInfo { Version = p.Manifest.Version, Uri = $"{UriPrefix}{p.Manifest.Id}/{p.Manifest.Version}" };
    }
}
