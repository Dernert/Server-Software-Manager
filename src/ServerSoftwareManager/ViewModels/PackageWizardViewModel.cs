using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.ViewModels;

public enum PackageWizardMode { New, NewVersion, Edit }

/// <summary>One file in step 1/4 of the wizard.</summary>
public sealed class PackageFileRow : ObservableObject
{
    public string Source { get; init; } = "";
    public string Relative { get; init; } = "";
    public long Size { get; init; }
    public string SizeText => Size >= 1 << 20 ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Size / 1048576.0:0.0} MB") : $"{Math.Max(1, Size / 1024)} KB";
    public bool IsInstaller { get; set; }

    private string _hash = "";
    public string Hash { get => _hash; set => Set(ref _hash, value); }
}

/// <summary>
/// State of the package wizard (M9-04, mockup M9-03 board 2): 1 Datei, 2 Angaben, 3 Installation &amp; Erkennung,
/// 4 Dateien &amp; Prüfsummen, 5 Speichern. The file is only read, never run.
/// </summary>
public sealed class PackageWizardViewModel : ObservableObject
{
    private readonly Func<string, string> _detectPreview;

    public PackageWizardMode Mode { get; }
    public PackageVersion? Existing { get; }
    public bool IsDemo { get; }
    public string Root { get; }

    public PackageWizardViewModel(PackageWizardMode mode, PackageVersion? existing, bool demo, string root, Func<string, string> detectPreview)
    {
        Mode = mode;
        Existing = existing;
        IsDemo = demo;
        Root = root;
        _detectPreview = detectPreview;
        if (existing != null)
        {
            var d = PackageBuilder.FromPrevious(existing.Manifest);
            Id = d.Id; Name = d.Name; Publisher = d.Publisher; Silent = d.Silent; DetectMatch = d.DetectMatch;
            SuccessCodes = d.SuccessCodes; UninstallSilent = d.UninstallSilent; Note = d.Note;
            if (mode == PackageWizardMode.Edit)
            {
                var m = existing.Manifest;
                Version = m.Version; Kind = m.Kind; ProductCode = m.Detect.ProductCode;
                TransformsText = string.Join(";", m.Transforms);
                ApproveUnsigned = PackageStore.IsDemo ? m.UnsignedApproved != null : PackageBuilder.ApprovalValid(m);   // demo approvals carry no hash
                SourceText = existing.InstallerPath;
                foreach (var (rel, hash) in m.Files.OrderBy(f => f.Key))
                    Files.Add(new PackageFileRow { Relative = rel, Source = Path.Combine(existing.Folder, rel), Hash = hash, IsInstaller = rel == m.Installer });
                Installer = m.Installer;
                DetectedText = $"{m.Kind.ToUpperInvariant()} · {m.Name} {m.Version}" + (m.Publisher != null ? $" · company {m.Publisher}" : "");
                // Demo: signature state from the demo list, not from the approval (review M9-04, round 3)
                Signed = !DemoData.UnsignedPackages.Contains(m.Id) && m.UnsignedApproved == null;
                SignerText = "Checking signature …";
                _ = LoadSignatureAsync(existing.InstallerPath);
                ApproveUnsigned = PackageStore.IsDemo ? m.UnsignedApproved != null : PackageBuilder.ApprovalValid(m);   // demo approvals carry no hash
                Step = 3;
            }
        }
    }

    /// <summary>Signature of the existing installer, checked off the UI thread (review M9-04, round 3).</summary>
    private async Task LoadSignatureAsync(string installerPath)
    {
        var sig = await Task.Run(() => File.Exists(installerPath) ? Authenticode.Verify(installerPath) : null);
        if (sig == null) { SignerText = "File not present (demo)"; return; }
        Signed = sig.Valid;
        SignerText = sig.Valid ? $"{sig.Signer ?? "unknown"} · valid" : sig.Message;
    }

    public string Title => Mode switch
    {
        PackageWizardMode.Edit => $"Edit package – {Existing?.Manifest.Name} {Existing?.Manifest.Version}",
        PackageWizardMode.NewVersion => $"New version – {Existing?.Manifest.Name}",
        _ => "Build package",
    };

    public bool IsEdit => Mode == PackageWizardMode.Edit;
    public bool IdLocked => Mode != PackageWizardMode.New;

    // ---------- Steps ----------

    private int _step = 1;
    public int Step
    {
        get => _step;
        set
        {
            if (!Set(ref _step, value)) return;
            foreach (var n in new[] { nameof(IsStep1), nameof(IsStep2), nameof(IsStep3), nameof(IsStep4), nameof(IsStep5), nameof(NextText),
                         nameof(StepChips), nameof(CanBack) })
                OnPropertyChanged(n);
            if (value == 3) RefreshDetectPreview();
            if (value == 5) OnPropertyChanged(nameof(Summary));
        }
    }

    public bool IsStep1 => Step == 1;
    public bool IsStep2 => Step == 2;
    public bool IsStep3 => Step == 3;
    public bool IsStep4 => Step == 4;
    public bool IsStep5 => Step == 5;
    public bool CanBack => Step > (IsEdit ? 3 : 1);
    public string NextText => Step == 5 ? "Save" : "Next";

    public sealed record Chip(string Text, bool Done, bool Current);

    public IReadOnlyList<Chip> StepChips => new[] { "File", "Details", "Installation & detection", "Files & checksums", "Save" }
        .Select((t, i) => new Chip($"{i + 1} {t}{(i + 1 < Step ? " ✓" : "")}", i + 1 < Step, i + 1 == Step)).ToList();

    private string? _error;
    public string? Error { get => _error; set => Set(ref _error, value); }

    // ---------- Step 1: file ----------

    public ObservableCollection<PackageFileRow> Files { get; } = new();

    private string? _sourceText;
    public string? SourceText { get => _sourceText; set => Set(ref _sourceText, value); }

    private string? _detectedText;
    public string? DetectedText { get => _detectedText; set => Set(ref _detectedText, value); }

    private string _kind = "";
    public string Kind { get => _kind; set { if (Set(ref _kind, value)) OnPropertyChanged(nameof(IsMsi)); } }
    public bool IsMsi => Kind == "msi";

    public string Installer { get; private set; } = "";

    private bool _signed = true;
    public bool Signed { get => _signed; set { if (Set(ref _signed, value)) OnPropertyChanged(nameof(IsUnsigned)); } }
    public bool IsUnsigned => !Signed;

    private string? _signerText;
    public string? SignerText { get => _signerText; set => Set(ref _signerText, value); }

    private string? _silentHint;
    public string? SilentHint { get => _silentHint; set => Set(ref _silentHint, value); }

    /// <summary>Installer chosen: read its properties and fill steps 2/3 (never overwrites the Id of a "Neue Version").</summary>
    public async Task UseInstallerAsync(string path, bool wholeFolder)
    {
        Error = null;
        // Reading, listing and hashing run off the UI thread (review M9-04, round 2)
        var (f, files, hash) = await Task.Run(() =>
        {
            var before = PackageIntegrity.HashFile(path);
            var facts = InstallerInspector.Inspect(path);
            // The file must not change while it is read: otherwise the approval could cover other bytes (review M9-04, round 3)
            if (facts.Error == null && PackageIntegrity.HashFile(path) != before) facts.Error = "The file changed while it was read. Please choose it again.";
            var dir0 = Path.GetDirectoryName(path)!;
            var list = wholeFolder
                ? Directory.EnumerateFiles(dir0, "*", SearchOption.AllDirectories)
                    .Where(p => !string.Equals(Path.GetFileName(p), PackageStore.ManifestName, StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<string> { path };
            return (facts, list, facts.Error == null ? before : null);
        });
        if (f.Error != null) { Error = f.Error; return; }
        ApplyFacts(f, path);
        // The unsigned approval is bound to exactly these bytes
        InspectedInstallerSha256 = hash;
        Files.Clear();
        var dir = Path.GetDirectoryName(path)!;
        foreach (var p in files.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            AddFile(p, Path.GetRelativePath(dir, p), string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        SuggestTransforms();
    }

    /// <summary>Demo without files: the inspector result of a typical unsigned Inno setup (mockup board 2).</summary>
    public void UseExample()
    {
        Error = null;
        ApplyFacts(new InstallerFacts
        {
            Kind = "exe", Name = "Stock Client", Version = "2024.4", Publisher = "Stock Ltd", InstallerType = "inno",
            Silent = InstallerInspector.SuggestSilent("inno"), DetectMatch = @"^Warehouse-Client v?\d+(\.\d+)*$", Signed = false,
            SignatureMessage = "Signature invalid or missing (demo)",
        }, @"C:\PackageSource\Stock\StockSetup-2024.4.exe");
        Files.Clear();
        Files.Add(new PackageFileRow { Source = @"C:\PackageSource\Stock\StockSetup-2024.4.exe", Relative = "StockSetup-2024.4.exe", Size = 48_300_000, IsInstaller = true });
        Files.Add(new PackageFileRow { Source = @"C:\PackageSource\Stock\stock.ini", Relative = "stock.ini", Size = 2_048 });
    }

    private void ApplyFacts(InstallerFacts f, string path)
    {
        SourceText = path;
        Kind = f.Kind;
        Installer = Path.GetFileName(path);
        DetectedText = $"{f.Kind.ToUpperInvariant()}" + (f.InstallerType != null ? $" · {TypeName(f.InstallerType)}" : "") +
                       $" · {f.Name ?? "name unknown"} {f.Version}" + (f.Publisher != null ? $" · company {f.Publisher}" : "");
        Signed = f.Signed;
        SignerText = f.Signed ? $"{f.Signer ?? "unknown"} · valid" : f.SignatureMessage;
        if (Mode == PackageWizardMode.New)
        {
            Name = f.Name ?? Path.GetFileNameWithoutExtension(path);
            Id = PackageBuilder.SuggestId(f.Name is { } n ? System.Text.RegularExpressions.Regex.Replace(n, @"\s*v?\d+([.\-]\d+)*\s*$", "") : Name);
            Publisher = f.Publisher;
            DetectMatch = f.DetectMatch;
        }
        Version = f.Version ?? "";
        ProductCode = f.ProductCode;
        if (Mode == PackageWizardMode.New || string.IsNullOrWhiteSpace(Silent) || Existing?.Manifest.Kind != f.Kind) Silent = f.Silent;
        SilentHint = f.InstallerType == null && f.Kind == "exe"
            ? "Setup type not detected: look up the silent parameters at the vendor."
            : $"Suggestion for {(f.Kind == "exe" ? TypeName(f.InstallerType) : "MSI")}. For NSIS it would be /S, for Inno /VERYSILENT, for MSI /qn /norestart.";
        ApproveUnsigned = false;
    }

    private static string TypeName(string? t) => t switch
    {
        "inno" => "Inno Setup",
        "nsis" => "NSIS",
        "burn" => "WiX Burn",
        "installshield" => "InstallShield",
        "advancedinstaller" => "Advanced Installer",
        _ => "unknown setup type",
    };

    public void AddFile(string source, string relative, bool isInstaller = false)
    {
        relative = relative.Replace('/', '\\');
        if (Files.Any(f => string.Equals(f.Relative, relative, StringComparison.OrdinalIgnoreCase))) { Error = $"{relative} is already in the list."; return; }
        Files.Add(new PackageFileRow { Source = source, Relative = relative, Size = new FileInfo(source).Length, IsInstaller = isInstaller });
        SuggestTransforms();
    }

    public void RemoveFile(PackageFileRow row)
    {
        if (row.IsInstaller) { Error = "The installer itself stays in the package."; return; }
        Files.Remove(row);
        SuggestTransforms();
    }

    private void SuggestTransforms()
    {
        if (!IsMsi) { TransformsText = ""; return; }
        TransformsText = string.Join(";", Files.Where(f => f.Relative.EndsWith(".mst", StringComparison.OrdinalIgnoreCase)).Select(f => f.Relative));
    }

    // ---------- Step 2: details ----------

    private string _id = "";
    public string Id { get => _id; set { if (Set(ref _id, value)) OnPropertyChanged(nameof(TargetText)); } }

    private string _name = "";
    public string Name { get => _name; set => Set(ref _name, value); }

    private string _version = "";
    public string Version { get => _version; set { if (Set(ref _version, value)) OnPropertyChanged(nameof(TargetText)); } }

    private string? _publisher;
    public string? Publisher { get => _publisher; set => Set(ref _publisher, value); }

    public string? ProductCode { get; set; }

    public string TargetText => string.IsNullOrWhiteSpace(Id) ? "–" : $@"Packages\{Id}\{Version}\";

    // ---------- Step 3: install and detection ----------

    private string? _silent;
    public string? Silent { get => _silent; set => Set(ref _silent, value); }

    private string? _detectMatch;
    public string? DetectMatch { get => _detectMatch; set { if (Set(ref _detectMatch, value)) RefreshDetectPreview(); } }

    private string? _detectPreviewText;
    public string? DetectPreviewText { get => _detectPreviewText; set => Set(ref _detectPreviewText, value); }

    private void RefreshDetectPreview() => DetectPreviewText = string.IsNullOrWhiteSpace(DetectMatch) ? "detection missing" : _detectPreview(DetectMatch);

    private string _successCodes = "";
    public string SuccessCodes { get => _successCodes; set => Set(ref _successCodes, value); }

    private string? _uninstallSilent;
    public string? UninstallSilent { get => _uninstallSilent; set => Set(ref _uninstallSilent, value); }

    private string _transformsText = "";
    public string TransformsText { get => _transformsText; set => Set(ref _transformsText, value); }

    private bool _approveUnsigned;
    public bool ApproveUnsigned { get => _approveUnsigned; set => Set(ref _approveUnsigned, value); }

    public string? Note { get; set; }

    // ---------- Step 4/5 ----------

    /// <summary>SHA256 of every source file (step 4). Demo example rows get a placeholder.</summary>
    public async Task HashFilesAsync()
    {
        foreach (var f in Files.Where(f => string.IsNullOrEmpty(f.Hash)).ToList())
        {
            f.Hash = "calculating …";
            f.Hash = File.Exists(f.Source) ? await Task.Run(() => PackageIntegrity.HashFile(f.Source)) : "(demo, no file)";
        }
    }

    public string Summary => string.Join(Environment.NewLine, new[]
    {
        $"{Name} {Version} ({Id}) · {Kind.ToUpperInvariant()} · {Files.Count} file(s)",
        $"Ablage: {TargetText}",
        $"Silent: {Silent}" + (IsMsi && TransformsText.Length > 0 ? $"  TRANSFORMS={TransformsText} (appended on install)" : ""),
        $"Erkennung: {DetectMatch}" + (ProductCode != null ? $" · ProductCode {ProductCode}" : ""),
        $"Success codes: 0, 3010, 1641{(string.IsNullOrWhiteSpace(SuccessCodes) ? "" : ", " + SuccessCodes)}",
        IsUnsigned ? (ApproveUnsigned ? "Unsigned – approved (user and time are recorded)" : "Unsigned – NOT approved: the package is locked on install") : $"Signature: {SignerText}",
    });

    public PackageDraft ToDraft() => new()
    {
        Id = Id, Name = Name, Version = Version, Publisher = Publisher, Kind = Kind, Installer = Installer,
        Silent = Silent, DetectMatch = DetectMatch, ProductCode = ProductCode, SuccessCodes = SuccessCodes,
        UninstallSilent = UninstallSilent, Note = Note,
        Transforms = TransformsText.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        Files = Files.Select(f => new PackageFile(f.Source, f.Relative)).ToList(),
        ApproveUnsigned = IsUnsigned && ApproveUnsigned,
        ApprovedInstallerSha256 = InspectedInstallerSha256,
    };

    /// <summary>SHA256 of the installer when it was inspected (the approval covers these bytes only).</summary>
    public string? InspectedInstallerSha256 { get; private set; }

    /// <summary>Checks the current step before "Weiter"; null = ok.</summary>
    public string? ValidateStep()
    {
        switch (Step)
        {
            case 1:
                return Files.Count == 0 || string.IsNullOrEmpty(Installer) ? "Choose an installer file first (.msi, .msp, .exe)." : null;
            case 2:
                var d = ToDraft();
                var m = PackageBuilder.ToManifest(d, null, "-", DateTime.Now);
                var p = PackageStore.Validate(m);
                return p != null && (p.Contains("Id") || p.Contains("Version") || p.Contains("Name")) ? p : null;
            case 3:
                if (PackageBuilder.ParseCodes(SuccessCodes, out var err) == null) return "Erfolgs-Codes: " + err;
                return PackageStore.Validate(PackageBuilder.ToManifest(ToDraft(), null, "-", DateTime.Now));
            default:
                return null;
        }
    }
}
