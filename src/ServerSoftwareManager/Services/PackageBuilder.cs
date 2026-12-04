using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>One file of a package being built: where it comes from and where it lands in the version folder.</summary>
public sealed record PackageFile(string Source, string Relative);

/// <summary>Wizard input (M9-04). Plain data, the UI fills it.</summary>
public sealed class PackageDraft
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Publisher { get; set; }
    public string Kind { get; set; } = "";
    public string Installer { get; set; } = "";
    public string? Silent { get; set; }
    public string? DetectMatch { get; set; }
    public string? ProductCode { get; set; }
    public string SuccessCodes { get; set; } = "";
    public string? UninstallSilent { get; set; }
    public string? Note { get; set; }
    public List<string> Transforms { get; set; } = new();
    public List<PackageFile> Files { get; set; } = new();
    public bool ApproveUnsigned { get; set; }

    /// <summary>SHA256 of the installer when the owner looked at it in the wizard; the approval is bound to these bytes.</summary>
    public string? ApprovedInstallerSha256 { get; set; }
}

/// <summary>
/// Builds, edits and deletes package versions under Packages\&lt;Id&gt;\&lt;Version&gt;\ (M9-04, ADR 0005).
/// Files are copied into a temporary folder, hashed there, compared with the source, and only then the
/// folder is renamed into place, so a half-copied package never appears.
/// </summary>
public static class PackageBuilder
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>"Contoso Agent 4.2" → "contoso-agent-4-2" (valid package Id).</summary>
    public static string SuggestId(string? name)
    {
        var s = Regex.Replace((name ?? "").ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (s.Length > 64) s = s[..64].TrimEnd('-');
        return s.Length == 0 ? "paket" : s;
    }

    /// <summary>"1, 2" → [1, 2]; empty → []. Error text (German) on bad input; 0/3010/1641 are always success.</summary>
    public static List<int>? ParseCodes(string? text, out string? error)
    {
        error = null;
        var list = new List<int>();
        foreach (var part in (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part, out var c)) { error = $"\"{part}\" ist keine Zahl"; return null; }
            if (c is 0 or 3010 or 1641) continue;
            if (!list.Contains(c)) list.Add(c);
        }
        return list;
    }

    /// <summary>The manifest the draft turns into; hashes null = placeholders for validation.</summary>
    public static PackageManifest ToManifest(PackageDraft d, IReadOnlyDictionary<string, string>? hashes, string user, DateTime now)
    {
        var codes = ParseCodes(d.SuccessCodes, out _) ?? new();
        return new PackageManifest
        {
            Id = d.Id.Trim(),
            Name = d.Name.Trim(),
            Version = d.Version.Trim(),
            Publisher = string.IsNullOrWhiteSpace(d.Publisher) ? null : d.Publisher.Trim(),
            Installer = d.Installer,
            Kind = d.Kind,
            Silent = string.IsNullOrWhiteSpace(d.Silent) ? null : d.Silent.Trim(),
            Transforms = d.Transforms.ToList(),
            Detect = new PackageDetect
            {
                Match = d.DetectMatch?.Trim(),
                ProductCode = string.IsNullOrWhiteSpace(d.ProductCode) ? null : d.ProductCode.Trim(),
            },
            SuccessCodes = codes,
            UninstallSilent = string.IsNullOrWhiteSpace(d.UninstallSilent) ? null : d.UninstallSilent.Trim(),
            Files = d.Files.ToDictionary(f => f.Relative, f => hashes?.GetValueOrDefault(f.Relative) ?? new string('0', 64), StringComparer.OrdinalIgnoreCase),
            UnsignedApproved = d.ApproveUnsigned
                ? new PackageApproval { User = user, Time = now, InstallerSha256 = hashes?.GetValueOrDefault(d.Installer) ?? d.ApprovedInstallerSha256 }
                : null,
            Created = now,
            Note = string.IsNullOrWhiteSpace(d.Note) ? null : d.Note.Trim(),
        };
    }

    /// <summary>Null when the draft can be saved as a new version under <paramref name="root"/>, else the reason (German).</summary>
    public static string? Validate(PackageDraft d, string root, bool newVersion = true)
    {
        if (ParseCodes(d.SuccessCodes, out var codeError) == null) return "Erfolgs-Codes: " + codeError;
        var dup = d.Files.GroupBy(f => f.Relative, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) return $"Datei doppelt: {dup.Key}";
        if (d.Files.Any(f => string.Equals(f.Relative, PackageStore.ManifestName, StringComparison.OrdinalIgnoreCase)))
            return $"{PackageStore.ManifestName} ist reserviert";
        var problem = PackageStore.Validate(ToManifest(d, null, "-", DateTime.Now));
        if (problem != null) return problem;
        if (newVersion)
        {
            foreach (var f in d.Files)
                if (!File.Exists(f.Source)) return $"Quelldatei fehlt: {f.Source}";
            if (Directory.Exists(Path.Combine(root, d.Id.Trim(), d.Version.Trim())))
                return $"Version {d.Version} von {d.Id} gibt es schon. Andere Version wählen oder die alte löschen.";
        }
        return null;
    }

    /// <summary>Copies the files, pins their hashes and writes package.json. Throws with a German message on any problem.</summary>
    public static PackageVersion Save(PackageDraft d, string root, string user, DateTime now)
    {
        var problem = Validate(d, root);
        if (problem != null) throw new InvalidOperationException(problem);

        var idDir = Path.Combine(root, d.Id.Trim());
        var target = Path.Combine(idDir, d.Version.Trim());
        var temp = Path.Combine(idDir, ".neu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in d.Files)
            {
                var dest = Path.Combine(temp, f.Relative);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                var before = PackageIntegrity.HashFile(f.Source);
                File.Copy(f.Source, dest);
                var after = PackageIntegrity.HashFile(dest);
                if (before != after) throw new InvalidOperationException($"{f.Relative}: Kopie weicht von der Quelle ab");
                hashes[f.Relative] = after;
            }
            // The unsigned approval covers the bytes the owner saw in the wizard, nothing else (review M9-04, round 2)
            if (d.ApproveUnsigned && !string.Equals(hashes.GetValueOrDefault(d.Installer), d.ApprovedInstallerSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{d.Installer} hat sich seit der Prüfung im Assistenten geändert. Installer neu wählen und erneut freigeben.");
            var m = ToManifest(d, hashes, user, now);
            File.WriteAllText(Path.Combine(temp, PackageStore.ManifestName), JsonSerializer.Serialize(m, Json));
            Directory.Move(temp, target);
            return new PackageVersion(m, target);
        }
        catch
        {
            try { Directory.Delete(temp, true); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>An approval only counts when it is bound to the pinned installer hash (older approvals without it do not).</summary>
    public static bool ApprovalValid(PackageManifest m) => m.UnsignedApproved is { } a && !string.IsNullOrEmpty(a.InstallerSha256)
        && string.Equals(a.InstallerSha256, m.Files.GetValueOrDefault(m.Installer), StringComparison.OrdinalIgnoreCase);

    /// <summary>Rewrites package.json of an existing version (Bearbeiten): files and hashes stay as they are.</summary>
    public static PackageVersion SaveManifest(PackageVersion pv, PackageManifest updated)
    {
        updated.Files = pv.Manifest.Files;
        updated.Installer = pv.Manifest.Installer;
        updated.Kind = pv.Manifest.Kind;
        updated.Id = pv.Manifest.Id;
        updated.Version = pv.Manifest.Version;
        updated.Created = pv.Manifest.Created;
        var problem = PackageStore.Validate(updated);
        if (problem != null) throw new InvalidOperationException(problem);
        // An approval given while editing is bound to the pinned installer hash
        if (updated.UnsignedApproved != null)
            updated.UnsignedApproved.InstallerSha256 = updated.Files.GetValueOrDefault(updated.Installer);
        var file = Path.Combine(pv.Folder, PackageStore.ManifestName);
        // Atomic replace on the same volume (File.Replace): package.json is either old or new, never half written
        // (review M9-04, round 3). A crash before the replace leaves the temp file, which blocks the package
        // as an extra file - safe, and visible.
        var tmp = file + ".neu";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(updated, Json));
            File.Replace(tmp, file, null);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* reported by the integrity check as an extra file */ }
        }
        return new PackageVersion(updated, pv.Folder);
    }

    /// <summary>Deletes one version folder; the package folder goes too when it is empty afterwards.</summary>
    public static void Delete(PackageVersion pv)
    {
        Directory.Delete(pv.Folder, recursive: true);
        var idDir = Path.GetDirectoryName(pv.Folder.TrimEnd('\\', '/'));
        if (idDir != null && Directory.Exists(idDir) && !Directory.EnumerateFileSystemEntries(idDir).Any())
            Directory.Delete(idDir);
    }

    /// <summary>Draft for "Neue Version": settings of the previous version, files and approval left empty.</summary>
    public static PackageDraft FromPrevious(PackageManifest m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        Publisher = m.Publisher,
        Kind = m.Kind,
        Silent = m.Silent,
        DetectMatch = m.Detect.Match,
        ProductCode = null,   // a new MSI version has a new ProductCode; the inspector fills it
        SuccessCodes = string.Join(", ", m.SuccessCodes),
        UninstallSilent = m.UninstallSilent,
        Note = m.Note,
        ApproveUnsigned = false,
    };
}
