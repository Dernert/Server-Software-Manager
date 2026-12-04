using System.IO;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.ViewModels;

namespace ServerSoftwareManager.Views;

/// <summary>"Installieren auf …" (M9-07): picks servers; the install itself runs through MainViewModel's normal path.</summary>
public partial class PackageInstallWindow : Window
{
    private readonly PackageInstallViewModel _vm;
    private readonly CancellationTokenSource _cts = new();

    public PackageInstallWindow(PackageInstallViewModel vm, Func<PackageInstallViewModel, CancellationToken, Task> preCheck)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Closed += (_, _) => _cts.Cancel();
        Loaded += async (_, _) =>
        {
            try { await preCheck(vm, _cts.Token); }
            catch (OperationCanceledException) { /* dialog closed */ }
            vm.RefreshFooter();
        };
    }

    private void OnSelectAll(object sender, RoutedEventArgs e) => _vm.SelectVisible(true);
    private void OnSelectNone(object sender, RoutedEventArgs e) => _vm.SelectVisible(false);

    private void OnContinue(object sender, RoutedEventArgs e)
    {
        if (!_vm.Selected.Any())
        {
            Dialog.Info("Keinen Server ausgewählt.", Title, this);
            return;
        }
        DialogResult = true;
    }
}
