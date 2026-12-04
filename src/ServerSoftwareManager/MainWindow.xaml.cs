using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Navigation;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.ViewModels;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Closing += OnClosing;
        Closed += (_, _) => _vm.Dispose();
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += async (_, _) => await _vm.CheckForUpdateAsync();   // F-16
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_vm.IsBusy) return;

        e.Cancel = true;
        if (_vm.IsUpdating)
        {
            _vm.StatusText = "Das Update läuft und lässt sich nicht abbrechen. Bitte warten, das Tool startet danach neu.";
            return;
        }
        if (_vm.CancelCommand.CanExecute(null)) _vm.CancelCommand.Execute(null);
        _vm.StatusText = "Der laufende Vorgang wird beendet. Bitte das Fenster danach erneut schließen.";
    }

    /// <summary>Strg+K: Suche in der Titelzeile.</summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocused)
        {
            SearchBox.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty, "");
            _vm.GlobalSearch = "";
            e.Handled = true;
        }
    }

    /// <summary>Menüknöpfe ("Daten holen ▾", "Rollout ▾", "⋯"): ihr ContextMenu unter dem Knopf öffnen.</summary>
    private void OnMenuButton(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } b) return;
        menu.PlacementTarget = b;
        // Knöpfe in der rechten Fensterhälfte ("⋯"): Menü rechtsbündig unter dem Knopf, sonst linksbündig
        var right = b.TranslatePoint(new Point(0, 0), this).X > ActualWidth / 2;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Custom;
        menu.CustomPopupPlacementCallback = (popup, target, _) => new[]
        {
            new System.Windows.Controls.Primitives.CustomPopupPlacement(
                new Point(right ? target.Width - popup.Width : 0, target.Height + 4),
                System.Windows.Controls.Primitives.PopupPrimaryAxis.Horizontal),
        };
        menu.IsOpen = true;
    }

    /// <summary>
    /// Right-click on a grid row that is not marked: mark only that row first, so the context menu
    /// ("Deinstallieren …", M6-06) acts on the row under the mouse, not on an older selection.
    /// </summary>
    private void OnGridRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not System.Windows.Controls.DataGrid grid) return;
        var d = e.OriginalSource as DependencyObject;
        while (d != null && d is not System.Windows.Controls.DataGridRow)
            d = d is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        // SelectedItem works in single and extended mode (SelectedItems.Clear() throws in single mode, review M6-06)
        if (d is System.Windows.Controls.DataGridRow { IsSelected: false } row)
            grid.SelectedItem = row.Item;
    }

    private void OnAppearance(object sender, RoutedEventArgs e)
    {
        new AppearanceDialog { Owner = this }.ShowDialog();
    }

    /// <summary>KB-Links im Standardbrowser öffnen (nur https).</summary>
    private void OnLinkNavigate(object sender, RequestNavigateEventArgs e)
    {
        if (e.Uri is { Scheme: "https" })
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
