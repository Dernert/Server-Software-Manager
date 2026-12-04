using System.IO;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>M9-09: "Installieren auf …" for catalog apps (vendor installers), same picker and install path as packages.</summary>
public sealed partial class MainViewModel
{
    private RelayCommand? _installAppOnCommand;
    public RelayCommand InstallAppOnCommand => _installAppOnCommand ??= new RelayCommand(InstallAppOnAsync, () => !IsBusy && SelectedSoftware != null);

    private async Task InstallAppOnAsync()
    {
        var group = SelectedSoftware;
        if (group == null) return;
        void Info(string text) => Dialog.Info(text, "Installieren auf …");

        var def = group.AppId == null ? null : _catalog.ById(group.AppId);
        if (CatalogInstall.Refusal(def) is string why) { Info($"{group.Name}: keine Neuinstallation – {why}."); return; }
        // Unwanted software is never installed new: rule on the name, or any installation of the app marked unwanted (review M9-09)
        if (group.Rows.Any(r => r.Entry.Status == SoftwareStatus.Blocked) || _catalog.BlockedFor(group.Name, group.Publisher) != null)
        { Info($"{group.Name} steht auf der Liste unerwünschter Software – keine Neuinstallation."); return; }
        var template = CatalogInstall.Template(def!, Servers.SelectMany(s => s.Software), requireUri: !IsDemo);
        if (template == null)
        {
            Info($"Für {group.Name} ist keine Quelle für {CatalogInstall.NewArch} bekannt. Erst „Updates prüfen“" +
                 (RepoRetention.UsesArch(def) ? $" (die Quelle hängt von der Architektur ab; nötig ist eine {CatalogInstall.NewArch}-Installation im Inventar)." : "."));
            return;
        }
        var version = template.LatestVersion!;

        // Only dated scans count for a new install decision (review M9-09)
        var rows = ChangeGate.PackageTargets(Servers).Select(s =>
        {
            var state = PackageStatus.ForApp(s.Software, s.LastScan != null, def!.Id, version, def.CompareParts);
            // F-05: another SSMS (same "Family") on the server counts as installed
            return new PackageTargetRow(s, state, Reachable(s), version,
                CatalogInstall.RowBlock(state) ?? (state.State == PackageState.Missing ? SideBySide.FamilyMember(s.Software, def, _catalog.ById) : null));
        }).ToList();
        long bytes = 0;
        if (!IsDemo)
        {
            var key = RepoRetention.Key(version, CatalogInstall.NewArch, RepoRetention.PerArch(def, template));
            try { bytes = DownloadService.FindCached(_settings, def!.Id, key) is string p ? new FileInfo(p).Length : 0; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { bytes = 0; }
        }
        var vm = new PackageInstallViewModel(group.Name, version, rows) { InstallerBytes = bytes };
        var win = new PackageInstallWindow(vm, PreCheckTargetsAsync) { Owner = Application.Current.MainWindow };
        if (win.ShowDialog() != true) return;

        // New installs only, on verified missing rows (review M9-09). Same path as every update: pre-checks,
        // confirmation (default No), download per architecture (F-08), verify, history, audit, pilot gate.
        var request = vm.Selected.Where(r => r.State.State == PackageState.Missing)
            .Select(r => (r.Server, new List<SoftwareEntry> { CatalogInstall.NewEntry(template, def!) }))
            .ToList();
        await InstallAsync(request);
    }
}
