using System.Linq;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.ViewModels;

/// <summary>
/// M7-01: the command-line mode runs the same steps as the buttons, without a window (dialogs answer "no", see
/// Dialog.Headless). Read and download only. Credentials: the Windows identity of the task, nothing stored.
/// </summary>
public sealed partial class MainViewModel
{
    private int _lastCheckErrors;
    private int _lastDownloadFailed;

    /// <summary>Runs the chosen steps in a fixed order: AD, scan, check, download, report. Returns the exit code.</summary>
    public async Task<int> RunCliAsync(CliOptions o)
    {
        Log.Info($"Kommandozeile: {o} (Demo={IsDemo})");
        if (AppSettings.LastLoadError != null)
        {
            Log.Error("Kommandozeile: settings.json nicht lesbar, keine Arbeit mit Standardwerten");
            return CliOptions.ExitNotRun;
        }
        if (o.WindowId != null) return await RunWindowAsync(o.WindowId);   // M9-12
        var errors = 0;
        if (o.Ad)
        {
            await LoadAdAsync();
            Log.Info(StatusText);
        }
        if (Servers.Count == 0)
        {
            Log.Error("Kommandozeile: keine Server (erst --ad oder einmal \"AD laden\" im Tool)");
            return CliOptions.ExitNotRun;
        }
        if (o.Scan)
        {
            await ScanAsync(Servers.ToList(), recheckAll: true);
            Log.Info(StatusText);
            // Every server the scan skipped (offline, ping only) or failed counts (review M7-01)
            var bad = Servers.Where(s => s.Status is not (ServerStatus.WinRm or ServerStatus.RpcSmb) && !LocalHost.IsLocal(s.HostName)
                                         || s.ScanError != null).ToList();
            if (bad.Count > 0) Log.Info("Kommandozeile: Server mit Fehler oder nicht erreichbar: " + string.Join(", ", bad.Select(s => s.Name)));
            errors += bad.Count;
        }
        if (o.Check)
        {
            _lastCheckErrors = 0;
            await CheckUpdatesAsync();
            Log.Info(StatusText);
            // Version sources plus SQL build reference and support end (review M7-01)
            errors += _lastCheckErrors + (_sqlBuilds.LastFailed ? 1 : 0) + _eol.LastErrors;
        }
        if (o.Download)
        {
            _lastDownloadFailed = 0;
            await DownloadAsync(Servers.SelectMany(s => s.Software).Where(s => s.CanDownload));
            Log.Info(StatusText);
            errors += _lastDownloadFailed;
        }
        if (o.Report)
        {
            var path = ReportService.Write(Servers.ToList(), DomainText, _settings.ReportEventMessages);
            Log.Info($"Kommandozeile: Report {path}");
        }
        var code = CliOptions.ExitCode(errors);
        Log.Info($"Kommandozeile fertig: Exit {code}, {errors} Fehler");
        return code;
    }
}
