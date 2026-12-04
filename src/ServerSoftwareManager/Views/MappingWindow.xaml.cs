using System.IO;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.Views;

public partial class MappingWindow : Window
{
    private readonly List<MappingRow> _rows;
    private readonly WingetService _winget;
    private readonly AppSettings _settings;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _gate = new(4);

    /// <summary>Anzahl übernommener Zuordnungen und Regeln (0 = nichts geändert).</summary>
    public int Applied { get; private set; }

    public MappingWindow(List<MappingRow> rows, WingetService winget, AppSettings settings, string indexText)
    {
        InitializeComponent();
        _rows = rows;
        _winget = winget;
        _settings = settings;
        foreach (var r in rows) r.ResolveRequested += OnResolveRequested;
        MappingAssistant.Preselect(rows);
        Grid.ItemsSource = rows;
        var auto = rows.Count(r => r.Selected?.Kind == "winget");
        StatusLine.Text = $"{rows.Count} Einträge · {auto} sichere winget-Vorschläge · {indexText}";
        Closed += (_, _) => _cts.Cancel();
    }

    private async void OnResolveRequested(MappingRow row)
    {
        var opt = row.Selected;
        if (opt?.Kind != "winget") return;
        try
        {
            await _gate.WaitAsync(_cts.Token);
            LatestInfo info;
            try
            {
                info = await _winget.ResolveAsync(_settings, opt.Match!.Package.Id, row.Sample.Architecture, _cts.Token);
            }
            finally
            {
                _gate.Release();
            }
            if (!ReferenceEquals(row.Selected, opt)) return;   // inzwischen anders gewählt
            row.Resolved = info;
            var host = Uri.TryCreate(info.Uri, UriKind.Absolute, out var u) ? u.Host : "";
            row.Detail = info.Error ?? $"{info.Version} · {info.InstallerType} · {host}" +
                (MappingAssistant.Installable(info) ? " · installierbar" : " · nur Download/Prüfung") +
                $" · {opt.Match.Reason} ({opt.Match.Score} %)";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(row.Selected, opt)) row.Detail = $"winget: {ex.Message}";
        }
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        foreach (var r in _rows) r.Selected = r.Options[0];
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        var (apps, rules) = MappingAssistant.ToConfig(_rows);
        if (apps.Count + rules.Count == 0)
        {
            Close();
            return;
        }
        var pending = _rows.Count(r => r.Selected?.Kind == "winget" && r.Resolved == null);
        var text = $"{apps.Count} winget-Zuordnung(en) und {rules.Count} Kategorie-Regel(n) in config\\apps.local.json speichern?" +
                   (pending > 0 ? $"{Environment.NewLine}{Environment.NewLine}{pending} Vorschläge sind noch nicht abgefragt; sie werden vorsichtshalber nur geprüft, nicht installiert." : "");
        if (!Dialog.Ask(text, "Zuordnung übernehmen", "Speichern", owner: this))
            return;
        try
        {
            AppCatalog.SaveLocal(apps, rules);
            AuditLog.Write("mapping", null, $"{apps.Count} Zuordnung(en), {rules.Count} Regel(n)", "gespeichert",
                string.Join(", ", apps.Select(a => a.Id).Concat(rules.Select(r => $"{r.Category}:{r.Match}")).Take(20)));
            Applied = apps.Count + rules.Count;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Log.Error("apps.local.json nicht schreibbar", ex);
            Dialog.Error(ex.Message, "Speichern fehlgeschlagen", this);
        }
    }
}
