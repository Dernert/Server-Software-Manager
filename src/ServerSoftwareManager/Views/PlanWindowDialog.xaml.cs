using System.Globalization;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.Views;

/// <summary>One server in the plan dialog with its frozen items and the items that cannot be planned.</summary>
public sealed class PlanServerRow
{
    public required string Server { get; init; }
    public string Host { get; init; } = "";
    public required List<WindowItem> Items { get; init; }
    /// <summary>M15-05: the ticked Windows updates of this server (tab "Windows Updates").</summary>
    public List<WindowUpdate> Updates { get; init; } = new();
    public string? Problem { get; init; }
    public bool Selected { get; set; }
    public bool IncludeUpdates { get; set; }
    /// <summary>ADR 0006: off by default; restart only when a reboot is pending after the window's installs.</summary>
    public bool Reboot { get; set; }
    public bool HasUpdates => Updates.Count > 0;
    public bool CanSelect => Items.Count > 0 || Updates.Count > 0;
    public string UpdatesText => $"Windows Updates ({Updates.Count}): " + string.Join(", ", Updates.Take(6).Select(u => u.Kb.Length > 0 ? u.Kb : u.Title))
        + (Updates.Count > 6 ? $" +{Updates.Count - 6}" : "");
    public string ItemsText => Items.Count == 0 ? (Updates.Count > 0 ? "keine Software" : "nichts planbar")
        : string.Join(", ", Items.Select(i => $"{i.Name} {i.From ?? "neu"} → {i.To}" + (i.Architecture is { Length: > 0 } a ? $" ({a})" : "")));
}

/// <summary>M9-11: plan a one-time maintenance window. Result only after "Planen" with valid input.</summary>
public partial class PlanWindowDialog : Window
{
    public DateTime Start { get; private set; }
    public DateTime LatestEnd { get; private set; }
    public SessionCredential? Account { get; private set; }
    public List<WindowItem> Chosen { get; private set; } = new();
    public List<WindowUpdate> ChosenUpdates { get; private set; } = new();
    public List<string> RebootHosts { get; private set; } = new();

    public PlanWindowDialog(List<PlanServerRow> rows)
    {
        InitializeComponent();
        foreach (var r in rows) { r.Selected = r.CanSelect; r.IncludeUpdates = r.HasUpdates; r.Reboot = false; }
        Rows.ItemsSource = rows;
        StartDate.SelectedDate = DateTime.Today.AddDays(1);
        Loaded += (_, _) => UserBox.Focus();
    }

    /// <summary>"22:00" → time of day; null when not HH:mm.</summary>
    public static TimeSpan? ParseTime(string? text) =>
        TimeSpan.TryParseExact((text ?? "").Trim(), @"h\:mm", CultureInfo.InvariantCulture, out var t) && t < TimeSpan.FromDays(1) ? t : null;

    /// <summary>DOMAIN\user with one backslash and no blanks or quotes.</summary>
    public static bool IsAccount(string? s) =>
        s is { Length: > 2 } && s.Count(c => c == '\\') == 1 && !s.StartsWith('\\') && !s.EndsWith('\\')
        && !s.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"' or '`' or ';' or '@');

    /// <summary>End earlier than (or equal to) the start time means the next day.</summary>
    public static DateTime EndFor(DateTime start, TimeSpan end) =>
        start.Date + end <= start ? start.Date.AddDays(1) + end : start.Date + end;

    private void OnPlan(object sender, RoutedEventArgs e)
    {
        var st = ParseTime(StartTime.Text);
        var en = ParseTime(EndTime.Text);
        if (StartDate.SelectedDate is not DateTime day || st == null || en == null)
        {
            ShowError("Datum wählen, Zeiten als HH:mm eingeben.");
            return;
        }
        var start = day.Date + st.Value;
        var end = EndFor(start, en.Value);
        var picked = ((IEnumerable<PlanServerRow>)Rows.ItemsSource).Where(r => r.Selected && r.CanSelect).ToList();
        var chosen = picked.SelectMany(r => r.Items).ToList();
        var updates = picked.Where(r => r.IncludeUpdates).SelectMany(r => r.Updates).ToList();
        var reboot = picked.Where(r => r.Reboot && (r.Items.Count > 0 || r.IncludeUpdates)).Select(r => r.Host).ToList();
        if (MaintenanceWindowStore.PlanError(start, end, chosen.Count + updates.Count, DateTime.Now) is string why)
        {
            ShowError(why);
            return;
        }
        var user = UserBox.Text.Trim();
        // DOMAIN\user only: the run compares it with the identity it runs as (review M9-12)
        if (!IsAccount(user))
        {
            ShowError("Konto im Format DOMÄNE\\benutzer eingeben.");
            return;
        }
        if (PasswordBox.SecurePassword.Length == 0)
        {
            ShowError("Passwort des Kontos eingeben.");
            return;
        }
        Start = start;
        LatestEnd = end;
        Chosen = chosen;
        ChosenUpdates = updates;
        RebootHosts = reboot;
        Account = new SessionCredential(user, PasswordBox.SecurePassword);
        PasswordBox.Clear();
        DialogResult = true;
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}
