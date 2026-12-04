using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>Pilot group and rollout gate (M6-09, mockup M6-05 board 7).</summary>
public sealed partial class MainViewModel
{
    private PilotFile? _pilotFile;
    private string? _pilotFileError;
    private List<Regex>? _pilotOus;

    /// <summary>Gate on: settings.json PilotGate, always on in the demo so it can be seen.</summary>
    private bool PilotGateActive => _settings.PilotGate || IsDemo;

    private RelayCommand? _markPilotCommand, _unmarkPilotCommand, _installPilotCommand;
    public RelayCommand MarkPilotCommand => _markPilotCommand ??= new RelayCommand(() => SetPilotAsync(true), () => !IsBusy && SelectedServer is { IsPilot: false });
    public RelayCommand UnmarkPilotCommand => _unmarkPilotCommand ??= new RelayCommand(() => SetPilotAsync(false), () => !IsBusy && SelectedServer is { IsPilot: true });
    public RelayCommand InstallPilotCommand => _installPilotCommand ??= new RelayCommand(InstallPilotAsync, () => !IsBusy && Servers.Any(s => s.IsPilot));

    /// <summary>Rollout menu hints: "4 Server" and "mit Pilot-Sperre".</summary>
    public string PilotMenuText => $"{Servers.Count(s => s.IsPilot)} Server";
    public string InstallAllMenuText => PilotGateActive ? "mit Pilot-Sperre" : "mit Bestätigung";

    /// <summary>Demo manual pilot (memory only).</summary>
    private const string DemoPilotHost = "srv-dc01.demo.local";

    /// <summary>Sets PilotText on every server from settings.json PilotOus and data\pilot.json (keyed by host name).</summary>
    private void ApplyPilot(IEnumerable<ServerInfo> servers)
    {
        _pilotOus ??= PilotGroup.CompileOus(IsDemo ? new[] { "App$" } : _settings.PilotOus);
        if (_pilotFile == null)
        {
            if (IsDemo) _pilotFile = new PilotFile { Pilot = { DemoPilotHost } };
            else
            {
                try { _pilotFile = PilotGroup.Load(); _pilotFileError = null; }
                catch (System.IO.InvalidDataException ex)
                {
                    // Unknown membership: shown as an error, and the gate stays closed until the file is readable (review M6-09)
                    _pilotFile = new PilotFile();
                    _pilotFileError = ex.Message;
                    Log.Error("pilot.json", ex);
                    StatusText = ex.Message + " – Pilotgruppe unbekannt, Pilot-Sperre hält alle Nicht-Pilot-Server zurück.";
                }
            }
        }
        // M19: clients are never pilots; they get no installs and must not hold the gate (review M19-01)
        foreach (var s in servers) s.PilotText = s.IsClient ? null : PilotGroup.Source(s.HostName, s.Container, _pilotOus, _pilotFile);
        OnPropertyChanged(nameof(PilotMenuText));
        OnPropertyChanged(nameof(InstallAllMenuText));
    }

    private Task SetPilotAsync(bool pilot)
    {
        var s = SelectedServer;
        if (s == null) return Task.CompletedTask;
        PilotFile current;
        if (IsDemo) current = _pilotFile ?? new PilotFile();
        else
        {
            // Read the file again right before the change: a file damaged or edited meanwhile is never overwritten
            // with an older copy (review M6-09)
            try { current = PilotGroup.Load(); }
            catch (System.IO.InvalidDataException ex)
            {
                _pilotFileError = ex.Message;
                Dialog.Warn($"{ex.Message}{Environment.NewLine}Die Datei wird nicht überschrieben.", "Pilotgruppe");
                return Task.CompletedTask;
            }
        }
        var ouSays = PilotGroup.Source(s.HostName, s.Container, _pilotOus ?? new List<Regex>(), new PilotFile()) != null;
        var next = PilotGroup.Mark(current, s.HostName, pilot, ouSays);
        if (!IsDemo)
        {
            try { PilotGroup.Save(next); }
            catch (Exception ex)
            {
                Log.Error("pilot.json nicht gespeichert", ex);
                Dialog.Error($"Nicht gespeichert: {ex.Message}", "Pilotgruppe");
                return Task.CompletedTask;
            }
            AuditLog.Write(pilot ? "pilot-add" : "pilot-remove", s.HostName, null, "gespeichert", ouSays ? "OU-Regel überstimmt" : null);
        }
        _pilotFile = next;
        _pilotFileError = null;
        ApplyPilot(Servers);
        StatusText = pilot ? $"{s.Name} ist jetzt Pilot." : $"{s.Name} ist kein Pilot mehr.";
        return Task.CompletedTask;
    }

    /// <summary>"Nur Pilotgruppe installieren …": ticked outdated software on pilot servers only.</summary>
    private Task InstallPilotAsync() => InstallAsync(Servers.Where(s => s.IsPilot)
        .Select(s => (s, s.Software.Where(x => x.IsSelected && x.CanUpdate).ToList()))
        .ToList(), Servers.Where(s => s.IsPilot).SelectMany(s => s.Software));

    /// <summary>Snapshot of what the gate needs, taken on the UI thread; the evaluation then runs in the background.</summary>
    private sealed record GateInput(string Key, string Target, int? CompareParts, string? Arch, bool Exact, List<PilotGroup.PilotApp> Pilots);

    /// <summary>
    /// Gate input for one entry: pilot inventory rows of the same app (package: the selected manifest's detection rule,
    /// like the picker and the post-install check; review M6-09), plus the pilots' history for the message.
    /// </summary>
    private GateInput? GateInputFor(SoftwareEntry e, bool rollback, IReadOnlyList<InstallRecord> history)
    {
        var target = rollback ? e.RollbackTarget ?? e.LatestVersion : e.LatestVersion;
        if (string.IsNullOrEmpty(target)) return null;
        var pkgRx = e.IsPackage && PackageStore.FromUri(e.LatestUri) is { } pv ? PackageStatus.DetectRegex(pv.Manifest) : null;
        var appId = DefFor(e)?.Id ?? e.AppId;
        if (pkgRx == null && string.IsNullOrEmpty(appId)) return null;
        bool Same(SoftwareEntry x)
        {
            try { return pkgRx != null ? pkgRx.IsMatch(x.Name) : string.Equals(x.AppId, appId, StringComparison.OrdinalIgnoreCase) || DefFor(x)?.Id == appId; }
            catch (RegexMatchTimeoutException) { return true; }   // unsure = present, the gate stays strict
        }
        var pilots = Servers.Where(s => s.IsPilot).Select(p =>
        {
            var rows = p.Software.Where(Same).ToList();
            var names = rows.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new PilotGroup.PilotApp(p.Name, IsDemo || (p.LastScan != null && p.ScanError == null),
                rows.Select(r => (r.InstalledVersion, r.Architecture)).ToList(),
                history.Where(h => string.Equals(h.Server, p.Name, StringComparison.OrdinalIgnoreCase)
                                   && ((appId != null && string.Equals(h.AppId, appId, StringComparison.OrdinalIgnoreCase)) || (h.Software != null && names.Contains(h.Software))))
                    .ToList());
        }).ToList();
        var key = $"{(pkgRx != null ? "pkg:" + e.LatestUri : appId)}|{target}|{e.Architecture}|{rollback}";
        return new GateInput(key, target, e.CompareParts ?? DefFor(e)?.CompareParts, e.Architecture, rollback, pilots);
    }

    /// <summary>
    /// Gate results for all entries on non-pilot servers, computed once per distinct input off the UI thread.
    /// Unknown membership (unreadable pilot.json) closes the gate for every entry.
    /// </summary>
    private async Task<Dictionary<(ServerInfo, SoftwareEntry), PilotGateResult>> GatesForAsync(
        IEnumerable<(ServerInfo Server, SoftwareEntry Entry)> items, bool rollback)
    {
        var result = new Dictionary<(ServerInfo, SoftwareEntry), PilotGateResult>();
        var targets = items.Where(x => !x.Server.IsPilot).ToList();
        if (targets.Count == 0) return result;
        if (_pilotFileError != null)
        {
            foreach (var t in targets) result[t] = new PilotGateResult(false, "Pilotgruppe unbekannt: pilot.json nicht lesbar");
            return result;
        }
        var history = IsDemo ? DemoData.History() : await Task.Run(() => InstallHistory.LoadLast(int.MaxValue));
        var inputs = targets.Select(t => (t, Input: GateInputFor(t.Entry, rollback, history))).ToList();
        var distinct = inputs.Where(i => i.Input != null).Select(i => i.Input!).GroupBy(i => i.Key).Select(g => g.First()).ToList();
        var byKey = await Task.Run(() => distinct.ToDictionary(i => i.Key, i => PilotGroup.Evaluate(i.Target, i.CompareParts, i.Arch, i.Exact, i.Pilots)));
        foreach (var (t, input) in inputs)
            result[t] = input == null ? new PilotGateResult(true, null) : byKey[input.Key];
        return result;
    }
}
