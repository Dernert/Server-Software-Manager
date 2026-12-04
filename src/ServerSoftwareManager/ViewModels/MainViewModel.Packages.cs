using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>One version line in the package detail (mockup M9-03 board 1, "Versionen").</summary>
public sealed record PackageVersionRow(PackageVersion Package, string Version, string Built, int Servers, string Hint, bool Newest);

/// <summary>One package in the "Pakete" list (M9-04): newest version, signature/integrity, servers.</summary>
public sealed class PackageRow : ObservableObject
{
    public PackageVersion Newest { get; }
    public IReadOnlyList<PackageVersion> Versions { get; }
    public PackageManifest M => Newest.Manifest;

    public PackageRow(PackageVersion newest, IReadOnlyList<PackageVersion> versions)
    {
        Newest = newest;
        Versions = versions;
    }

    public string Name => M.Name;
    public string Id => M.Id;
    public string NewestVersion => M.Version;
    public string KindText => M.Kind.ToUpperInvariant() + (M.Transforms.Count > 0 ? $" + {M.Transforms.Count} MST" : "") +
                              (M.Files.Count > 1 + M.Transforms.Count ? $" + {M.Files.Count - 1 - M.Transforms.Count} Datei(en)" : "") + $" · {M.Id}";

    private IntegrityResult? _integrity;
    public IntegrityResult? Integrity
    {
        get => _integrity;
        set
        {
            if (!Set(ref _integrity, value)) return;
            OnPropertyChanged(nameof(SignatureText)); OnPropertyChanged(nameof(SignatureState));
            OnPropertyChanged(nameof(CheckText)); OnPropertyChanged(nameof(SignatureDetail)); OnPropertyChanged(nameof(Blocked));
        }
    }

    /// <summary>ok | warn | err | neu (pill style).</summary>
    public string SignatureState => Integrity == null ? "neu"
        : !Integrity.Ok ? "err"
        : Integrity.UnsignedApproved ? "warn" : "ok";

    public string SignatureText => Integrity == null ? "wird geprüft …"
        : !Integrity.Ok ? (Integrity.Problems.Any(p => p.Contains("Freigabe")) && Integrity.Problems.Count == 1 ? "unsigniert – gesperrt" : "Datei geändert – gesperrt")
        : Integrity.UnsignedApproved ? "unsigniert, freigegeben" : "signiert";

    public bool Blocked => Integrity is { Ok: false };

    public string CheckText => Integrity == null ? "läuft …"
        : Integrity.Ok ? (M.Files.Count == 1 ? "1 Datei ok" : $"{M.Files.Count} Dateien ok") : (Integrity.Problems.Count == 1 ? "1 Problem" : $"{Integrity.Problems.Count} Probleme");

    public string SignatureDetail => Integrity == null ? "–"
        : Integrity.Ok ? (Integrity.Signed ? $"{Integrity.Signer ?? "unbekannt"} · gültig" : $"unsigniert, freigegeben von {M.UnsignedApproved?.User} am {M.UnsignedApproved?.Time:dd.MM.yyyy HH:mm}")
        : string.Join(Environment.NewLine, Integrity.Problems);

    public string InstallerText => M.Installer + (M.Transforms.Count > 0 ? " + " + string.Join(", ", M.Transforms) : "");
    public string SilentText => (M.Silent ?? (M.Kind is "msi" or "msp" ? "/qn /norestart" : "–")) +
                                (M.Transforms.Count > 0 ? $" TRANSFORMS=\"{string.Join(";", M.Transforms)}\"" : "");
    public string DetectText => (M.Detect.ProductCode != null ? $"ProductCode {M.Detect.ProductCode} · " : "") + $"Name {M.Detect.Match}";
    public string SuccessText => "0, 3010, 1641" + (M.SuccessCodes.Count > 0 ? ", " + string.Join(", ", M.SuccessCodes) : "");
    // Order of the uninstall (M6-06): MSI key name → QuietUninstallString → this UninstallSilent
    public string UninstallText => "MSI-ProductCode bzw. QuietUninstallString vom Server, sonst " +
        (M.UninstallSilent ?? "– (kein UninstallSilent: Deinstallation nur, wenn der Server einen stillen Weg kennt)");
    public string PublisherText => M.Id + (M.Publisher != null ? " · " + M.Publisher : "");

    // Server counts (PackageStatus over the inventory)
    public int Installed { get; private set; }
    public int Outdated { get; private set; }
    public int Missing { get; private set; }
    public int Duplicates { get; private set; }
    public Dictionary<string, int> PerVersion { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public string ServerText => Installed == 0 ? "0 · nirgends" : Outdated == 0 ? $"{Installed} · alle aktuell" : $"{Installed} · {Outdated} veraltet";
    public int Current => Installed - Outdated;

    public void SetCounts(IEnumerable<PackageServerStatus> states)
    {
        var list = states.ToList();
        Installed = list.Count(s => s.State is PackageState.Current or PackageState.Outdated);
        Outdated = list.Count(s => s.State == PackageState.Outdated);
        Missing = list.Count(s => s.State == PackageState.Missing);
        Duplicates = list.Count(s => s.Duplicate);
        PerVersion = list.Where(s => s.Version != null).GroupBy(s => s.Version!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var n in new[] { nameof(Installed), nameof(Outdated), nameof(Missing), nameof(ServerText), nameof(Current), nameof(Duplicates), nameof(VersionRows) })
            OnPropertyChanged(n);
    }

    public IReadOnlyList<PackageVersionRow> VersionRows => Versions.Select((v, i) => new PackageVersionRow(v, v.Manifest.Version,
        v.Manifest.Created == default ? "–" : v.Manifest.Created.ToString("dd.MM.yyyy HH:mm"),
        PerVersion.GetValueOrDefault(v.Manifest.Version),
        i == 0 ? "neueste" : "bleibt für „Zurück auf Version“ (M6-07)", i == 0)).ToList();
}

public sealed partial class MainViewModel
{
    public ObservableCollection<PackageRow> Packages { get; } = new();

    private PackageRow? _selectedPackage;
    public PackageRow? SelectedPackage
    {
        get => _selectedPackage;
        set { if (Set(ref _selectedPackage, value)) SelectedPackageVersion = value?.VersionRows.FirstOrDefault(); }
    }

    private PackageVersionRow? _selectedPackageVersion;
    /// <summary>Version for "Bearbeiten" and "Löschen" (default: newest).</summary>
    public PackageVersionRow? SelectedPackageVersion { get => _selectedPackageVersion; set => Set(ref _selectedPackageVersion, value); }

    public bool IsPackagesPage { get => Page == "packages"; set { if (value) Page = "packages"; } }
    public string NavPackages => Packages.Count > 0 ? Packages.Count.ToString() : "";
    public string PackagesCountText => Packages.Count == 1 ? "1 Paket" : $"{Packages.Count} Pakete";

    private RelayCommand? _buildPackageCommand, _newVersionCommand, _editPackageCommand, _deletePackageCommand, _openPackageFolderCommand;
    public RelayCommand BuildPackageCommand => _buildPackageCommand ??= new RelayCommand(() => OpenWizard(PackageWizardMode.New, null), () => !IsBusy);
    public RelayCommand NewVersionCommand => _newVersionCommand ??= new RelayCommand(
        () => OpenWizard(PackageWizardMode.NewVersion, SelectedPackage?.Newest), () => !IsBusy && SelectedPackage != null);
    public RelayCommand EditPackageCommand => _editPackageCommand ??= new RelayCommand(
        () => OpenWizard(PackageWizardMode.Edit, SelectedPackageVersion?.Package ?? SelectedPackage?.Newest), () => !IsBusy && SelectedPackage != null);
    public RelayCommand DeletePackageCommand => _deletePackageCommand ??= new RelayCommand(DeletePackageAsync, () => !IsBusy && SelectedPackage != null);
    public RelayCommand OpenPackageFolderCommand => _openPackageFolderCommand ??= new RelayCommand(OpenPackageFolderAsync);

    private RelayCommand? _installPackageOnCommand;
    /// <summary>"Installieren auf …" (M9-07): server picker, then the normal install path.</summary>
    public RelayCommand InstallPackageOnCommand => _installPackageOnCommand ??= new RelayCommand(InstallPackageOnAsync, () => !IsBusy && SelectedPackage != null);

    private static bool Reachable(ServerInfo s) => s.Status is ServerStatus.WinRm or ServerStatus.RpcSmb || LocalHost.IsLocal(s.HostName);

    private async Task InstallPackageOnAsync()
    {
        var row = SelectedPackage;
        if (row == null) return;
        var pv = row.Newest;
        if (row.Blocked)
        {
            Dialog.Warn($"{pv.Manifest.Name} {pv.Manifest.Version} ist gesperrt:{Environment.NewLine}{Environment.NewLine}{row.SignatureDetail}" +
                            $"{Environment.NewLine}{Environment.NewLine}Paket neu bauen oder (bei fehlender Freigabe) unter \"Bearbeiten …\" freigeben.",
                "Installieren auf …");
            return;
        }

        var rows = ChangeGate.PackageTargets(Servers).Select(s => new PackageTargetRow(s, PackageStatus.For(s.Software, Scanned(s), pv.Manifest), Reachable(s), pv.Manifest.Version)).ToList();
        var vm = new PackageInstallViewModel(pv, rows);
        var win = new PackageInstallWindow(vm, PreCheckTargetsAsync) { Owner = Application.Current.MainWindow };
        if (win.ShowDialog() != true) return;

        // Same path as updates (M6-02 checks, confirmation default No, M9-05 integrity, M6-03 verify, history, audit)
        var request = vm.Selected.Select(r => (r.Server, new List<SoftwareEntry> { EntryFor(r, pv) })).ToList();
        await InstallAsync(request);
    }

    /// <summary>Install entry for one target: carries the installed version (or none) and points at the package version.</summary>
    private static SoftwareEntry EntryFor(PackageTargetRow r, PackageVersion pv)
    {
        var existing = r.State.State is PackageState.Outdated or PackageState.Current && PackageStatus.DetectRegex(pv.Manifest) is { } rx
            ? r.Server.Software.FirstOrDefault(s => rx.IsMatch(s.Name) && s.InstalledVersion == r.State.Version)
            : null;
        return new SoftwareEntry
        {
            Name = pv.Manifest.Name,
            Publisher = pv.Manifest.Publisher,
            InstalledVersion = existing?.InstalledVersion,
            Architecture = existing?.Architecture,
            LatestVersion = pv.Manifest.Version,
            AppId = PackageStore.AppId(pv.Manifest.Id),
            IsPackage = true,
            LatestUri = $"{PackageStore.UriPrefix}{pv.Manifest.Id}/{pv.Manifest.Version}",
            Category = SoftwareCategory.Checked,
        };
    }

    /// <summary>Pre-install check per selectable server for the picker (M6-02 rules, read-only).</summary>
    private async Task PreCheckTargetsAsync(PackageInstallViewModel vm, CancellationToken ct)
    {
        long size = 0;
        // Folder size off the UI thread (review M9-07, round 2)
        try { size = IsDemo ? 60L << 20 : vm.Package is { } pkg ? await Task.Run(() => InstallService.InstallSource.ForPackage(pkg).Bytes, ct) : vm.InstallerBytes; } catch (Exception ex) when (ex is not OperationCanceledException) { /* size unknown (unreadable folder is refused per package later) */ }
        var opt = new PreInstallOptions { MinFreeBytes = (long)(Math.Max(0, _settings.MinFreeGb) * 1073741824) };
        var targets = vm.Rows.Where(r => r.Selectable).ToList();
        foreach (var r in targets) r.CheckText = "prüfe …";
        await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (r, c) =>
        {
            var f = IsDemo ? DemoData.PreInstallFacts(r.Server) : await PreInstallCheck.CollectAsync(r.Server, new List<string>(), _settings, _cred, c);
            var d = PreInstallCheck.Evaluate(f, size, false, null, opt);
            var free = f.FreeBytes is long b ? $" · {b / 1073741824.0:0.#} GB frei" : "";
            var text = d.Install
                ? "ok" + free + (r.State.State == PackageState.Missing ? " · Neuinstallation" : "") + (d.Note != null ? " · " + d.Note : "")
                : "wird übersprungen: " + d.Reason;
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                r.CheckOk = d.Install;
                r.CheckText = text;
                vm.RefreshFooter();
            });
        });
    }

    private int _packageRefresh;

    /// <summary>Rebuilds the package list from PackageStore and the inventory; integrity runs in the background.</summary>
    private void RefreshPackages()
    {
        var keep = SelectedPackage?.Id;
        Packages.Clear();
        foreach (var g in PackageStore.All.GroupBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase))
        {
            var versions = g.ToList();
            Packages.Add(new PackageRow(versions[0], versions));
        }
        UpdatePackageCounts();
        SelectedPackage = Packages.FirstOrDefault(p => p.Id == keep) ?? Packages.FirstOrDefault();
        OnPropertyChanged(nameof(NavPackages));
        OnPropertyChanged(nameof(PackagesCountText));

        var gen = Interlocked.Increment(ref _packageRefresh);
        var rows = Packages.ToList();
        var demo = IsDemo;
        _ = Task.Run(() =>
        {
            foreach (var r in rows)
            {
                if (gen != Volatile.Read(ref _packageRefresh)) return;
                IntegrityResult res;
                try { res = demo ? DemoData.PackageIntegrity(r.Newest) : PackageIntegrity.Check(r.M, r.Newest.Folder); }
                catch (Exception ex) { res = new IntegrityResult(false, new[] { ex.Message }, false, null, false); }
                Application.Current?.Dispatcher.BeginInvoke(() => { if (gen == _packageRefresh) r.Integrity = res; });
            }
        });
    }

    private static bool Scanned(ServerInfo s) => s.LastScan != null || s.Software.Count > 0;

    /// <summary>Installed / outdated / missing per package from the current inventory (cheap, after every run).</summary>
    private void UpdatePackageCounts()
    {
        foreach (var row in Packages)
            row.SetCounts(Servers.Select(s => PackageStatus.For(s.Software, Scanned(s), row.M)));
        if (SelectedPackage != null)
        {
            var keep = SelectedPackageVersion?.Version;
            SelectedPackageVersion = SelectedPackage.VersionRows.FirstOrDefault(v => v.Version == keep) ?? SelectedPackage.VersionRows.FirstOrDefault();
        }
    }

    /// <summary>Wizard step 3: how many inventory entries the detection regex hits (mockup: "Trifft auf 4 Server …").</summary>
    private string DetectPreview(string pattern)
    {
        System.Text.RegularExpressions.Regex rx;
        try { rx = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException ex) { return "Kein gültiger Regex: " + ex.Message; }
        var hits = Servers.SelectMany(s => s.Software.Where(x => rx.IsMatch(x.Name)).Select(x => (Server: s.Name, x.Name))).ToList();
        if (hits.Count == 0) return "Trifft im Inventar auf nichts (Neuinstallation oder noch nicht gescannt).";
        var names = hits.GroupBy(h => h.Name).OrderByDescending(g => g.Count()).Take(4).Select(g => $"„{g.Key}“ ({g.Count()}×)");
        return $"Trifft auf {hits.Select(h => h.Server).Distinct().Count()} Server im Inventar: {string.Join(", ", names)}";
    }

    private Task OpenWizard(PackageWizardMode mode, PackageVersion? existing)
    {
        var vm = new PackageWizardViewModel(mode, existing, IsDemo, PackageStore.Root, DetectPreview);
        var win = new PackageWizard(vm, SavePackageAsync) { Owner = Application.Current.MainWindow };
        if (win.ShowDialog() == true) Page = "packages";
        return Task.CompletedTask;
    }

    private string UserName => _cred?.UserName ?? $"{Environment.UserDomainName}\\{Environment.UserName}";

    /// <summary>Wizard "Speichern": build or edit, audit log, reload catalog and views. Returns an error text or null.</summary>
    // File work runs off the UI thread (review M9-04, round 2)
    private async Task<string?> SavePackageAsync(PackageWizardViewModel w)
    {
        try
        {
            var draft = w.ToDraft();
            var now = DateTime.Now;
            PackageVersion saved;
            if (w.IsEdit && w.Existing != null)
            {
                var old = w.Existing.Manifest;
                var updated = PackageBuilder.ToManifest(draft, old.Files, UserName, now);
                // Keep the original approval (who/when) when it stays ticked
                // Only a hash-bound old approval is kept; an older one without hash needs a new tick (review M9-04, round 3)
                if (updated.UnsignedApproved != null && (IsDemo ? old.UnsignedApproved != null : PackageBuilder.ApprovalValid(old))) updated.UnsignedApproved = old.UnsignedApproved;
                if (IsDemo)
                {
                    updated.Files = old.Files; updated.Created = old.Created;
                    saved = new PackageVersion(updated, w.Existing.Folder);
                    PackageStore.UseDemo(PackageStore.All.Where(p => p != w.Existing).Append(saved));
                }
                else
                {
                    var existing = w.Existing;
                    saved = await Task.Run(() => PackageBuilder.SaveManifest(existing, updated));
                    AuditLog.Write("package-edit", null, $"{old.Id} {old.Version}", "ok", "package.json geändert (Dateien unverändert)");
                    if (old.UnsignedApproved == null && saved.Manifest.UnsignedApproved != null)
                        AuditLog.Write("package-approve-unsigned", null, $"{old.Id} {old.Version}", "freigegeben", $"{saved.Manifest.Installer} · {UserName}");
                    if (old.UnsignedApproved != null && saved.Manifest.UnsignedApproved == null)
                        AuditLog.Write("package-approve-unsigned", null, $"{old.Id} {old.Version}", "zurückgezogen", saved.Manifest.Installer);
                }
            }
            else if (IsDemo)
            {
                var problem = PackageStore.Validate(PackageBuilder.ToManifest(draft, null, UserName, now));
                if (problem != null) return problem;
                if (PackageStore.Find(draft.Id, draft.Version) != null) return $"Version {draft.Version} von {draft.Id} gibt es schon.";
                saved = new PackageVersion(PackageBuilder.ToManifest(draft, null, UserName, now), Path.Combine(PackageStore.Root, draft.Id, draft.Version));
                if (w.IsUnsigned) DemoData.UnsignedPackages.Add(draft.Id);
                PackageStore.UseDemo(PackageStore.All.Append(saved));
            }
            else
            {
                var user = UserName;
                saved = await Task.Run(() => PackageBuilder.Save(draft, PackageStore.Root, user, now));
                AuditLog.Write("package-build", null, $"{saved.Manifest.Id} {saved.Manifest.Version}", "ok",
                    $"{saved.Manifest.Files.Count} Datei(en), Installer {saved.Manifest.Installer}" + (w.Mode == PackageWizardMode.NewVersion ? " · neue Version" : ""));
                if (saved.Manifest.UnsignedApproved != null)
                    AuditLog.Write("package-approve-unsigned", null, $"{saved.Manifest.Id} {saved.Manifest.Version}", "freigegeben", $"{saved.Manifest.Installer} · {UserName}");
            }
            ReloadPackages();
            SelectedPackage = Packages.FirstOrDefault(p => p.Id.Equals(saved.Manifest.Id, StringComparison.OrdinalIgnoreCase));
            StatusText = IsDemo
                ? $"Demo: Paket {saved.Manifest.Name} {saved.Manifest.Version} nur in dieser Sitzung angelegt (keine Dateien)."
                : $"Paket {saved.Manifest.Name} {saved.Manifest.Version} gespeichert: {saved.Folder}";
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Paket speichern fehlgeschlagen", ex);
            return ex.Message;
        }
    }

    /// <summary>Packages changed: reload catalog (package apps), re-apply to the inventory, rebuild the list.</summary>
    private void ReloadPackages()
    {
        _catalog = AppCatalog.Load();
        ApplyCatalog(Servers);
        RefreshViews();
        RefreshKpis();
    }

    private async Task DeletePackageAsync()
    {
        var v = SelectedPackageVersion?.Package ?? SelectedPackage?.Newest;
        if (v == null) return;
        var nl = Environment.NewLine;
        var installed = SelectedPackage?.PerVersion.GetValueOrDefault(v.Manifest.Version) ?? 0;
        var delete = Dialog.Ask(
            $"Paket {v.Manifest.Name} Version {v.Manifest.Version} löschen?{nl}{nl}Der Ordner {v.Folder} wird entfernt." +
            $"{nl}Installationen auf Servern bleiben unberührt{(installed > 0 ? $" (diese Version ist auf {installed} Server(n) installiert)" : "")}." +
            $"{nl}{nl}Wirklich löschen?",
            "Paket löschen", "Löschen", "Nein", DialogTone.Warn);
        if (!delete) return;
        try
        {
            if (IsDemo) PackageStore.UseDemo(PackageStore.All.Where(p => p != v));
            else
            {
                await Task.Run(() => PackageBuilder.Delete(v));
                AuditLog.Write("package-delete", null, $"{v.Manifest.Id} {v.Manifest.Version}", "gelöscht", v.Folder);
            }
            ReloadPackages();
            StatusText = $"Paket {v.Manifest.Name} {v.Manifest.Version} gelöscht{(IsDemo ? " (Demo)" : "")}.";
        }
        catch (Exception ex)
        {
            Log.Error("Paket löschen fehlgeschlagen", ex);
            Dialog.Error(ex.Message, "Paket löschen");
        }

    }

    private Task OpenPackageFolderAsync()
    {
        var dir = SelectedPackage?.Newest.Folder is string f && Directory.Exists(f) ? f : PackageStore.Root;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText = $"Ordner nicht geöffnet: {ex.Message}";
        }
        return Task.CompletedTask;
    }
}
