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
            Dialog.Info("First select one or more rows that are not unwanted yet.", "Mark as unwanted");
            return Task.CompletedTask;
        }

        var nl = Environment.NewLine;
        var dlg = new InputDialog("Mark as unwanted",
            $"Reason (shown in the table and the report):{nl}{nl}  {string.Join(nl + "  ", names.Take(10))}" +
            (names.Count > 10 ? $"{nl}  … and {names.Count - 10} more" : "") +
            $"{nl}{nl}Applies to exactly these names on all servers. Entry in config\\apps.local.json → Blocked.",
            v => string.IsNullOrWhiteSpace(v) ? "Please enter a reason." : v.Length > 200 ? "At most 200 characters." : null)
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
                Log.Error("apps.local.json: Blocked not saved", ex);
                Dialog.Error($"Not saved: {ex.Message}", "Mark as unwanted");
                return Task.CompletedTask;
            }
            foreach (var r in rules) AuditLog.Write("blocked-add", null, r.Match, "saved", r.Reason);
            _catalog = AppCatalog.Load();
        }
        ApplyCatalog(Servers);
        RefreshViews();
        StatusText = $"{names.Count} software entries marked as unwanted.";
        return Task.CompletedTask;
    }
}
