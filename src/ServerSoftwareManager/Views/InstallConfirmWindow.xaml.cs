using System.Windows;

namespace ServerSoftwareManager.Views;

/// <summary>What the confirmation shows for one combination of ticks (M6-09).</summary>
public sealed record InstallPreview(IReadOnlyList<string> Lines, IReadOnlyList<string> Locked, IReadOnlyList<string> Skipped);

/// <summary>
/// Install confirmation with three ticks (pending reboot, maintenance apps, pilot override), all off by default.
/// The list is recomputed for every tick change, so everything that would run is listed before "Installieren".
/// </summary>
public partial class InstallConfirmWindow : Window
{
    private readonly Func<bool, bool, bool, InstallPreview> _preview;
    private readonly string _verb;

    public bool AllowReboot => RebootTick.IsChecked == true;
    public bool IncludeMaintenance => MaintTick.IsChecked == true;
    public bool OverridePilot => PilotTick.IsChecked == true;

    /// <param name="rebootServers">Servers with a pending reboot (tick hidden when empty).</param>
    /// <param name="maintenanceApps">Apps marked "only in the maintenance window" (tick hidden when empty).</param>
    /// <param name="pilotLocked">Any entry held back by the pilot gate (tick hidden when false).</param>
    public InstallConfirmWindow(string title, string verb, Func<bool, bool, bool, InstallPreview> preview,
        IReadOnlyList<string> rebootServers, IReadOnlyList<string> maintenanceApps, bool pilotLocked, IEnumerable<string> warnings)
    {
        InitializeComponent();
        Title = title;
        _verb = verb;
        _preview = preview;
        RebootLabel.Text = $"Auch mit ausstehendem Neustart installieren: {string.Join(", ", rebootServers)}";
        RebootTick.Visibility = rebootServers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MaintLabel.Text = $"Wartungs-Apps jetzt installieren: {string.Join(", ", maintenanceApps)} (sonst übersprungen)";
        MaintTick.Visibility = maintenanceApps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PilotTick.Visibility = pilotLocked ? Visibility.Visible : Visibility.Collapsed;
        Warnings.Text = string.Join(Environment.NewLine, warnings) + Environment.NewLine + "Alle Häkchen sind aus, bis du sie setzt.";
        Refresh();
    }

    private void OnTick(object sender, RoutedEventArgs e) => Refresh();

    private void Refresh()
    {
        var p = _preview(AllowReboot, IncludeMaintenance, OverridePilot);
        var nl = Environment.NewLine;
        Header.Text = p.Lines.Count == 0 ? $"Mit diesen Häkchen läuft nichts." : $"{p.Lines.Count} {_verb}:";
        Lines.Text = p.Lines.Count == 0 ? "–" : string.Join(nl, p.Lines);
        Locked.Text = p.Locked.Count == 0 ? "" : "Gesperrt: Pilot nicht bestätigt" + nl + string.Join(nl, p.Locked.Select(l => "  " + l));
        Locked.Visibility = p.Locked.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Skipped.Text = p.Skipped.Count == 0 ? "" : $"Übersprungen ({p.Skipped.Count}):" + nl + string.Join(nl, p.Skipped.Select(l => "  " + l));
        Skipped.Visibility = p.Skipped.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        OkButton.IsEnabled = p.Lines.Count > 0;
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
