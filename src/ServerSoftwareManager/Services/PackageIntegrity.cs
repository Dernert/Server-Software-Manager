using System.IO;
using System.Linq;
using System.Security.Cryptography;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Result of <see cref="PackageIntegrity.Check"/>: ok, or every problem found (German, for UI, history and audit log).</summary>
public sealed record IntegrityResult(bool Ok, IReadOnlyList<string> Problems, bool Signed, string? Signer, bool UnsignedApproved)
{
    /// <summary>One line for history, audit log and the status column.</summary>
    public string Summary => Ok
        ? (Signed ? $"Prüfung ok · signiert{(Signer != null ? " (" + Signer + ")" : "")}" : "Prüfung ok · unsigniert, freigegeben")
        : "Paket gesperrt: " + string.Join("; ", Problems.Take(5)) + (Problems.Count > 5 ? $" … (+{Problems.Count - 5})" : "");
}

/// <summary>
/// Integrity of an own package before it is copied to a server (ADR 0005 §4, §5, M9-05).
/// Every file listed in package.json must exist and match its pinned SHA256; no other file may
/// be in the folder (the whole folder is copied); the installer needs a valid Authenticode
/// signature or the stored unsigned approval. Pure apart from reading the folder.
/// </summary>
public static class PackageIntegrity
{
    /// <summary>Extensions that count as executable content (reported as such when not pinned).</summary>
    public static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".mst", ".dll", ".com", ".scr", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".hta", ".cpl", ".sys",
    };

    /// <summary>Checks the package folder. <paramref name="verify"/> replaces the Authenticode check (self-test).</summary>
    public static IntegrityResult Check(PackageManifest m, string folder, Func<string, Authenticode.Result>? verify = null)
    {
        // An unreadable folder must end as a refused package, never as an exception that stops the run (review M9-05)
        try { return CheckCore(m, folder, verify); }
        catch (Exception ex) { return new IntegrityResult(false, new[] { $"Paketordner nicht lesbar: {ex.Message}" }, false, null, false); }
    }

    private static IntegrityResult CheckCore(PackageManifest m, string folder, Func<string, Authenticode.Result>? verify)
    {
        var problems = new List<string>();
        var invalid = PackageStore.Validate(m);
        if (invalid != null) return new IntegrityResult(false, new[] { "package.json ungültig: " + invalid }, false, null, false);
        if (!Directory.Exists(folder)) return new IntegrityResult(false, new[] { "Paketordner fehlt" }, false, null, false);

        var root = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        // Junctions and symbolic links could point outside the package folder (review M9-05)
        if ((new DirectoryInfo(root).Attributes & FileAttributes.ReparsePoint) != 0)
            problems.Add("Paketordner ist eine Verknüpfung (Junction/Symlink)");
        // Also the package and Packages\ folders above it (review M9-05, round 3)
        var storeRoot = Path.GetFullPath(PackageStore.Root).TrimEnd('\\', '/');
        if (root.StartsWith(storeRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            for (var d = new DirectoryInfo(root.TrimEnd('\\', '/')).Parent; d != null && d.FullName.Length >= storeRoot.Length; d = d.Parent)
                if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                    problems.Add($"{d.FullName}: Verknüpfung (Junction/Symlink) oberhalb des Pakets nicht erlaubt");
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                problems.Add($"{Norm(Path.GetRelativePath(root, entry.FullName))}: Verknüpfung (Junction/Symlink) nicht erlaubt");
        if (problems.Count > 0) return new IntegrityResult(false, problems, false, null, false);

        foreach (var (rel, pinned) in m.Files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase))
        {
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { problems.Add($"{rel}: Pfad außerhalb des Pakets"); continue; }
            if (!File.Exists(full)) { problems.Add($"{rel}: fehlt"); continue; }
            string actual;
            try { actual = HashFile(full); }
            catch (Exception ex) { problems.Add($"{rel}: nicht lesbar ({ex.Message})"); continue; }
            if (!string.Equals(actual, pinned, StringComparison.OrdinalIgnoreCase))
                problems.Add($"{rel}: geändert (SHA256 passt nicht)");
        }

        // The whole folder goes to the server: nothing unpinned may travel with it.
        var listed = new HashSet<string>(m.Files.Keys.Select(Norm), StringComparer.OrdinalIgnoreCase) { PackageStore.ManifestName };
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Norm(Path.GetRelativePath(root, file));
            if (listed.Contains(rel)) continue;
            problems.Add(ExecutableExtensions.Contains(Path.GetExtension(file))
                ? $"{rel}: zusätzliche ausführbare Datei, nicht in Files"
                : $"{rel}: zusätzliche Datei, nicht in Files");
        }

        // Signature only matters when the installer itself is intact.
        var installer = Path.Combine(root, m.Installer);
        bool signed = false;
        string? signer = null;
        // The approval only counts for the installer bytes it was given for (review M9-04, round 2)
        var approved = m.UnsignedApproved != null && !string.IsNullOrWhiteSpace(m.UnsignedApproved.User)
            && string.Equals(m.UnsignedApproved.InstallerSha256, m.Files.GetValueOrDefault(m.Installer), StringComparison.OrdinalIgnoreCase);
        if (File.Exists(installer))
        {
            var sig = (verify ?? (p => Authenticode.Verify(p)))(installer);
            signed = sig.Valid;
            signer = sig.Signer;
            // The approval covers unsigned files only: a present but invalid signature (revoked, tampered) is refused
            if (!signed && !sig.NoSignature)
                problems.Add($"{m.Installer}: Signatur ungültig ({sig.Message}); die Freigabe gilt nur für unsignierte Installer");
            else if (!signed && !approved)
                problems.Add($"{m.Installer}: nicht gültig signiert ({sig.Message}) und keine Freigabe für unsignierte Installer");
        }

        return new IntegrityResult(problems.Count == 0, problems, signed, signer, approved && !signed);
    }

    /// <summary>
    /// Copies exactly the pinned files into a fresh private folder under %TEMP% and hashes the copies.
    /// The install transfers this copy, so a file swapped in Packages\ after the check never reaches a
    /// server (review M9-05). Returns the staged version folder, or null with problems.
    /// </summary>
    public static string? Stage(PackageManifest m, string folder, out List<string> problems)
    {
        problems = new List<string>();
        var stageRoot = Path.Combine(Path.GetTempPath(), "SSM-stage", Guid.NewGuid().ToString("N"));
        var target = Path.Combine(stageRoot, m.Version);
        try
        {
            var src = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            foreach (var (rel, pinned) in m.Files)
            {
                var from = Path.GetFullPath(Path.Combine(src, rel));
                var to = Path.GetFullPath(Path.Combine(target, rel));
                if (!from.StartsWith(src, StringComparison.OrdinalIgnoreCase) || !to.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"{rel}: Pfad außerhalb des Pakets");
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to, overwrite: false);
                if (!string.Equals(HashFile(to), pinned, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"{rel}: beim Bereitstellen geändert (SHA256 passt nicht)");
            }
        }
        catch (Exception ex)
        {
            problems.Add($"Bereitstellen fehlgeschlagen: {ex.Message}");
        }
        if (problems.Count == 0) return target;
        DeleteStage(target);
        return null;
    }

    /// <summary>Removes a staged copy (best effort, logged on failure).</summary>
    public static void DeleteStage(string? stagedVersionFolder)
    {
        if (string.IsNullOrEmpty(stagedVersionFolder)) return;
        // Only ever below %TEMP%\SSM-stage\<guid>\: never touch Packages\ or anything else
        var stageBase = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "SSM-stage")) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(stagedVersionFolder.TrimEnd('\\', '/'));
        if (!full.StartsWith(stageBase, StringComparison.OrdinalIgnoreCase)) return;
        var root = Path.GetDirectoryName(full);
        if (root == null || !root.StartsWith(stageBase, StringComparison.OrdinalIgnoreCase) || root.Length <= stageBase.Length) return;
        try { if (root != null && Directory.Exists(root)) Directory.Delete(root, true); }
        catch (Exception ex) { Log.Error($"Bereitgestellte Paketkopie nicht gelöscht: {root}", ex); }
    }

    /// <summary>SHA256 of a file as upper-case hex (same format as DownloadService).</summary>
    public static string HashFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>Hashes of every file below <paramref name="folder"/> except package.json (used when a package is built).</summary>
    public static Dictionary<string, string> HashFolder(string folder)
    {
        var root = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Norm(Path.GetRelativePath(root, file));
            if (string.Equals(rel, PackageStore.ManifestName, StringComparison.OrdinalIgnoreCase)) continue;
            result[rel] = HashFile(file);
        }
        return result;
    }

    private static string Norm(string rel) => rel.Replace('/', '\\');
}
