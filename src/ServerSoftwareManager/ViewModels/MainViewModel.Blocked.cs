using System.Collections;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>Right-click "Als unerwünscht markieren …" (M6-08, mockup M6-05 board 4/6): adds a Blocked rule to apps.local.json.</summary>
public sealed partial class MainViewModel
{
    private RelayCommand? _markBlockedCommand;

    /// <summary>Parameter: the grid's SelectedItems (SoftwareEntry or SoftwareRow), like "Deinstallieren …".</summary>
    public RelayCommand MarkBlockedCommand => _markBlockedCommand ??= new RelayCommand(MarkBlockedAsync, () => !IsBusy);

    /// <summary>Exact-name rule for one display name (escaped, anchored), so no other software is caught by accident.</summary>
    public static string BlockedMatchFor(string name) => "^" + Regex.Escape(name.Trim()) + "$";

    private Task MarkBlockedAsync(object? parameter)
    {
        var names = ((parameter as IEnumerable)?.Cast<object>() ?? Enumerable.Empty<object>())
            .Select(o => o switch { SoftwareRow r => r.Entry, SoftwareEntry e => e, _ => null })
            .Where(e => e != null && e.Status != SoftwareStatus.Blocked)
            .Select(e => e!.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0)
        {
            Dialog.Info("Erst eine oder mehrere Zeilen markieren, die noch nicht unerwünscht sind.", "Als unerwünscht markieren");
            return Task.CompletedTask;
        }

        var nl = Environment.NewLine;
        var dlg = new InputDialog("Als unerwünscht markieren",
            $"Grund (erscheint in Tabelle und Report):{nl}{nl}  {string.Join(nl + "  ", names.Take(10))}" +
            (names.Count > 10 ? $"{nl}  … und {names.Count - 10} weitere" : "") +
            $"{nl}{nl}Gilt für genau diese Namen auf allen Servern. Eintrag in config\\apps.local.json → Blocked.",
            v => string.IsNullOrWhiteSpace(v) ? "Bitte einen Grund angeben." : v.Length > 200 ? "Höchstens 200 Zeichen." : null)
            { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) return Task.CompletedTask;

        var rules = names.Select(n => new BlockedRule { Match = BlockedMatchFor(n), Reason = dlg.Value }).ToList();
        if (IsDemo)
        {
            // Demo: in memory only, no config file is written
            _catalog.Blocked.InsertRange(0, AppCatalog.CompileBlocked(rules));
        }
        else
        {
            try
            {
                foreach (var r in rules) AppCatalog.AddBlocked(r);
            }
            catch (Exception ex)
            {
                Log.Error("apps.local.json: Blocked nicht gespeichert", ex);
                Dialog.Error($"Nicht gespeichert: {ex.Message}", "Als unerwünscht markieren");
                return Task.CompletedTask;
            }
            foreach (var r in rules) AuditLog.Write("blocked-add", null, r.Match, "gespeichert", r.Reason);
            _catalog = AppCatalog.Load();
        }
        ApplyCatalog(Servers);
        RefreshViews();
        StatusText = $"{names.Count} Software als unerwünscht markiert.";
        return Task.CompletedTask;
    }
}
