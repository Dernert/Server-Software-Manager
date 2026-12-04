using System.Diagnostics;
using System.Windows;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>
/// F-16: at start (window only, never the command line) look for a newer release on GitHub. A pill in the title bar
/// offers it; the update runs only after a confirmation with default "Abbrechen" and never while a run is busy.
/// </summary>
public sealed partial class MainViewModel
{
    private RelayCommand? _updateCommand;
    private ReleaseInfo? _release;
    /// <summary>Self-update download or swap is running; it cannot be cancelled, closing must wait (review F-20).</summary>
    public bool IsUpdating { get; private set; }

    public bool UpdateAvailable => _release != null;
    public string UpdateText => _release == null ? "" : $"Update {_release.Version}";

    public RelayCommand UpdateCommand => _updateCommand ??= new RelayCommand(RunUpdateAsync, () => !IsBusy && _release != null);

    /// <summary>Called once when the main window has loaded.</summary>
    public async Task CheckForUpdateAsync()
    {
        if (!_settings.UpdateCheck) return;
        _release = await SelfUpdate.CheckAsync(CancellationToken.None);
        OnPropertyChanged(nameof(UpdateAvailable));
        OnPropertyChanged(nameof(UpdateText));
    }

    private async Task RunUpdateAsync()
    {
        if (_release is not { } rel || IsBusy) return;
        var notes = rel.Notes.Trim();
        if (notes.Length > 600) notes = notes[..600].TrimEnd() + " …";
        var text = $"Version {rel.Version} ist verfügbar (installiert: {SelfUpdate.CurrentVersion}).\n\n" +
                   "Das Tool lädt die neue Version von GitHub, prüft die Signatur und die Prüfsummen, ersetzt die EXE sowie " +
                   "config\\apps.json und config\\eventlogs.json und startet neu. settings.json und *.local.json bleiben unverändert." +
                   (notes.Length > 0 ? "\n\nÄnderungen:\n" + notes : "");
        if (!Dialog.Ask(text, "Update installieren", "Aktualisieren")) return;

        IsBusy = true;
        IsUpdating = true;
        string? error;
        try
        {
            var progress = new Progress<string>(s => StatusText = s);
            error = await SelfUpdate.ApplyAsync(rel, progress, CancellationToken.None);
        }
        finally { IsUpdating = false; IsBusy = false; }

        if (error != null)
        {
            StatusText = error;
            Dialog.Error(error + "\n\nManuell: " + rel.PageUrl, "Update");
            return;
        }
        Log.Info($"Update auf {rel.Version} installiert, starte neu");
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
        }
        catch (Exception ex)
        {
            // This window stays open (review F-16); the new files are in place, the next start uses them
            Log.Error("Neustart nach Update fehlgeschlagen", ex);
            _release = null;
            OnPropertyChanged(nameof(UpdateAvailable));
            StatusText = $"Update auf {rel.Version} installiert, Neustart fehlgeschlagen";
            Dialog.Warn($"Update auf {rel.Version} installiert, aber der Neustart hat nicht geklappt ({ex.Message}). " +
                        "Bitte das Tool schließen und neu starten.", "Update");
            return;
        }
        Application.Current.Shutdown();
    }
}
