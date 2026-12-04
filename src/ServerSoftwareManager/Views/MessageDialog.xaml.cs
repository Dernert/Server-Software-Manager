using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.Views;

/// <summary>Themed replacement for MessageBox (F-11). Use <see cref="Dialog"/>.</summary>
public partial class MessageDialog : Window
{
    /// <summary>Items shown before "+ N weitere anzeigen".</summary>
    public const int Collapsed = 5;

    public sealed record GroupView(DialogGroup Group, bool Expanded)
    {
        public DialogTone Tone => Group.Tone;
        public string Reason => Group.Reason;
        public string CountText => $"{Group.Items.Count} ×";
        public IReadOnlyList<string> Shown => Expanded || Group.Items.Count <= Collapsed + 1 ? Group.Items : Group.Items.Take(Collapsed).ToList();
        public bool HasMore => Shown.Count < Group.Items.Count;
        public string MoreText => $"+ {Group.Items.Count - Shown.Count} weitere anzeigen";
    }

    public sealed record NoteView(string Text, DialogTone Tone);

    private readonly DialogContent _content;
    private readonly ObservableCollection<GroupView> _groups;

    public MessageDialog(DialogContent content)
    {
        InitializeComponent();
        _content = content;
        DataContext = content;
        Title = content.Title;
        Glyph.Text = content.Tone switch
        {
            DialogTone.Ok => "",        // CheckMark
            DialogTone.Warn => "",      // Warning
            DialogTone.Error => "",     // ErrorBadge
            DialogTone.Question => "",  // Unknown (question mark)
            _ => "",                    // Info
        };
        SubtitleText.Visibility = string.IsNullOrWhiteSpace(content.Subtitle) ? Visibility.Collapsed : Visibility.Visible;
        PillList.Visibility = content.Pills.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        BodyText.Visibility = string.IsNullOrWhiteSpace(content.Text) ? Visibility.Collapsed : Visibility.Visible;

        _groups = new ObservableCollection<GroupView>(content.Groups.Select(g => new GroupView(g, false)));
        GroupList.ItemsSource = _groups;
        GroupBox.Visibility = _groups.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoteList.ItemsSource = content.Notes.Select(n => new NoteView(n.Text, n.Tone)).ToList();
        NoteList.Visibility = content.Notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        LogLink.Visibility = content.LogPath == null ? Visibility.Collapsed : Visibility.Visible;
        OptionBox.Visibility = string.IsNullOrWhiteSpace(content.Option) ? Visibility.Collapsed : Visibility.Visible;
        // Copy only where there is something worth pasting (lists, long texts); short questions stay clean
        CopyButton.Visibility = content.Groups.Count > 0 || (content.Text?.Length ?? 0) > 160 ? Visibility.Visible : Visibility.Collapsed;

        if (content.Yes != null)
        {
            YesButton.Content = content.Yes;
            YesButton.Visibility = Visibility.Visible;
            NoButton.Content = content.No;
        }
        Loaded += (_, _) => NoButton.Focus();
    }

    private void OnYes(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GroupView g) return;
        var i = _groups.IndexOf(g);
        if (i >= 0) _groups[i] = g with { Expanded = true };
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_content.PlainText()); }
        catch (Exception ex) { Log.Error("Zwischenablage", ex); }   // clipboard busy (another app holds it): no crash
    }

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        var path = _content.LogPath!;
        var target = File.Exists(path) ? path : Path.GetDirectoryName(path);
        if (target == null || !(File.Exists(target) || Directory.Exists(target))) return;
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("Log öffnen", ex); }
    }
}

/// <summary>
/// Entry points for every message in the app (F-11). Questions return true only for the yes button;
/// Enter and Esc pick the safe answer.
/// </summary>
public static class Dialog
{
    /// <summary>
    /// M7-01 command-line mode: no window is ever shown. Messages go to the log and every question is answered "no"
    /// (the safe default), so a run without a person never confirms a change.
    /// </summary>
    public static bool Headless { get; set; }

    public static bool Show(DialogContent content, Window? owner = null)
    {
        if (Headless)
        {
            Log.Info($"Dialog ohne Fenster{(content.Yes != null ? " (Antwort: " + content.No + ")" : "")}: " +
                     content.PlainText().Replace(Environment.NewLine, " | "));
            return false;
        }
        var dlg = new MessageDialog(content);
        var o = owner ?? ActiveOwner();
        if (o != null) dlg.Owner = o;
        else dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dlg.ShowDialog() == true;
    }

    public static void Info(string text, string title, Window? owner = null) => Show(new DialogContent { Title = title, Text = text, Tone = DialogTone.Info }, owner);
    public static void Warn(string text, string title, Window? owner = null) => Show(new DialogContent { Title = title, Text = text, Tone = DialogTone.Warn }, owner);
    public static void Error(string text, string title, Window? owner = null) => Show(new DialogContent { Title = title, Text = text, Tone = DialogTone.Error }, owner);

    /// <summary>A yes/no question; the default button is <paramref name="no"/>.</summary>
    public static bool Ask(string text, string title, string yes, string no = "Abbrechen", DialogTone tone = DialogTone.Question, Window? owner = null) =>
        Show(new DialogContent { Title = title, Text = text, Tone = tone, Yes = yes, No = no }, owner);

    /// <summary>The active visible window of this app, else the main window, else none.</summary>
    private static Window? ActiveOwner()
    {
        var app = Application.Current;
        if (app == null) return null;
        // A minimized owner would hide the dialog until restored (F-11 review): then center on screen instead
        var active = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible && w.WindowState != WindowState.Minimized);
        if (active != null) return active;
        return app.MainWindow is { IsVisible: true } m && m.WindowState != WindowState.Minimized ? m : null;
    }
}
