using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using ServerSoftwareManager.ViewModels;

namespace ServerSoftwareManager.Views;

/// <summary>Package wizard (M9-04). Saving is done by the caller's callback (audit log, reload).</summary>
public partial class PackageWizard : Window
{
    private readonly PackageWizardViewModel _vm;
    private readonly Func<PackageWizardViewModel, Task<string?>> _save;

    public PackageWizard(PackageWizardViewModel vm, Func<PackageWizardViewModel, Task<string?>> save)
    {
        InitializeComponent();
        _vm = vm;
        _save = save;
        DataContext = vm;
    }

    private async void OnPickInstaller(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Installer (*.msi;*.msp;*.exe)|*.msi;*.msp;*.exe", Title = "Installer wählen" };
        if (dlg.ShowDialog(this) != true) return;
        Cursor = System.Windows.Input.Cursors.Wait;
        try { await _vm.UseInstallerAsync(dlg.FileName, WholeFolder.IsChecked == true); }
        catch (Exception ex) { _vm.Error = ex.Message; }
        finally { Cursor = null; }
    }

    private void OnExample(object sender, RoutedEventArgs e) => _vm.UseExample();

    private void OnAddFile(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_vm.Installer)) { _vm.Error = "Erst den Installer wählen."; return; }
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Weitere Dateien (MST, Konfiguration)" };
        if (dlg.ShowDialog(this) != true) return;
        var baseDir = Path.GetDirectoryName(_vm.SourceText ?? "") ?? "";
        foreach (var f in dlg.FileNames)
        {
            // Files below the installer's folder keep their relative path, others land next to the installer
            var rel = baseDir.Length > 0 && f.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? Path.GetRelativePath(baseDir, f) : Path.GetFileName(f);
            _vm.AddFile(f, rel);
        }
    }

    private void OnRemoveFile(object sender, RoutedEventArgs e)
    {
        if (FileGrid1.SelectedItem is PackageFileRow row) _vm.RemoveFile(row);
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        _vm.Error = null;
        if (_vm.CanBack) _vm.Step--;
    }

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        var problem = _vm.ValidateStep();
        _vm.Error = problem;
        if (problem != null) return;
        if (_vm.Step < 5)
        {
            // Edit mode never changes files: skip steps 1, 2 and 4 except for viewing hashes
            _vm.Step++;
            if (_vm.Step == 4) await _vm.HashFilesAsync();
            return;
        }
        var error = await _save(_vm);
        if (error != null) { _vm.Error = error; return; }
        DialogResult = true;
    }
}
