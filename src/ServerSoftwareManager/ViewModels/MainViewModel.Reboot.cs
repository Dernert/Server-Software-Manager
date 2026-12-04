using System.Linq;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>
/// M15-04: "Server neu starten …" (mockup approved 2026-11-27). One server, identity and busy check, confirmation with
/// default "Abbrechen", shutdown.exe with 60 s warning, then a background wait for the new boot and a rescan. Never automatic.
/// </summary>
public sealed partial class MainViewModel
{
    private RelayCommand? _rebootSelectedCommand;

    /// <summary>Host names with a requested reboot the tool still waits for; survives an AD reload (review M15-04).</summary>
    private readonly HashSet<string> _rebootHosts = new(StringComparer.OrdinalIgnoreCase);
    private bool _rebootWatch;

    public RelayCommand RebootSelectedCommand => _rebootSelectedCommand ??= new RelayCommand(
        () => SelectedServer is { } s ? RebootAsync(s) : Task.CompletedTask,
        () => !IsBusy && SelectedServer is { IsClient: false, IsRebooting: false } s && !_rebootHosts.Contains(s.HostName));

    /// <summary>The current row of a host (rows are replaced on an AD reload).</summary>
    private ServerInfo RebootRow(ServerInfo srv) =>
        Servers.FirstOrDefault(s => string.Equals(s.HostName, srv.HostName, StringComparison.OrdinalIgnoreCase)) ?? srv;

    /// <summary>Marks new rows of hosts that are rebooting: the change gate then refuses installs on them.</summary>
    private void ApplyRebootState()
    {
        foreach (var s in Servers.Where(s => _rebootHosts.Contains(s.HostName))) s.IsRebooting = true;
    }

    private async Task RebootAsync(ServerInfo srv)
    {
        RebootRequest? req = null;
        RebootCheck? check = null;
        var requestedLocal = DateTime.UtcNow;
        IsBusy = true;
        var ct = BeginCancelable();
        try
        {
            if (srv.Status == ServerStatus.Unknown) await CheckReachabilityAsync(new[] { srv }, ct);
            if (RebootService.TargetRefusal(srv, _rebootHosts.Contains(srv.HostName)) is string why)
            {
                RefuseReboot(srv, why);
                return;
            }
            StatusText = $"Prüfe {srv.Name} vor dem Neustart …";
            check = IsDemo ? DemoData.RebootCheck(srv) : await RebootService.CheckAsync(srv, _settings, _cred, ct);
            if (RebootService.BusyReason(check, Environment.MachineName) is string busy)
            {
                RefuseReboot(srv, busy);
                return;
            }
            ct.ThrowIfCancellationRequested();

            var confirm = new DialogContent
            {
                Title = "Server neu starten?",
                // The machine that answered the check; the request must reach the same one (re-review M15-04)
                Subtitle = string.Equals(check.Name, srv.Name, StringComparison.OrdinalIgnoreCase) ? srv.Name : $"{srv.Name} (meldet sich als {check.Name})",
                Tone = DialogTone.Question,
                Text = $"Grund: {(srv.RebootPending ? srv.RebootText : "kein ausstehender Neustart bekannt")}{Environment.NewLine}" +
                       $"Angemeldet: {(check.Users is int u ? (u == 1 ? "1 Benutzer" : $"{u} Benutzer") : "unbekannt")}{Environment.NewLine}" +
                       $"Ablauf: Warnung an angemeldete Benutzer, Neustart nach {RebootService.DelaySeconds} Sekunden.",
                Notes = new[]
                {
                    ("Dienste auf dem Server sind ein paar Minuten nicht erreichbar. Ein angeforderter Neustart wird vom Tool nicht abgebrochen.", DialogTone.Warn),
                },
                Yes = "Neu starten",
            };
            if (!Dialog.Show(confirm))
            {
                StatusText = "Neustart abgebrochen.";
                return;
            }
            // No reboot without a durable approval in the history (review M15-04)
            if (!IsDemo && !AuditLog.Write("reboot-approved", srv.Name, $"Rechner {check.Name}", "bestätigt", srv.RebootPending ? srv.RebootText : null))
            {
                StatusText = $"{srv.Name}: kein Neustart – Verlauf (Audit-Log) nicht schreibbar.";
                Dialog.Show(new DialogContent
                {
                    Title = "Neustart nicht angefordert",
                    Subtitle = srv.Name,
                    Tone = DialogTone.Error,
                    Text = "Die Freigabe konnte nicht im Verlauf gespeichert werden. Ohne Eintrag startet das Tool keinen Neustart.",
                    LogPath = Log.TodayFile,
                });
                return;
            }

            // From here on nothing is cancelled (safety rule); installs on this host are refused from now on
            // M9-12: the server lock is held from the request until the server is back, so neither a maintenance window
            // nor a second tool starts an install during the countdown (review M9-12)
            if (!IsDemo)
            {
                var sl = ServerLock.TryAcquire(srv.HostName);
                if (sl == null)
                {
                    RefuseReboot(srv, "anderer Lauf ändert diesen Server gerade (Wartungsfenster oder zweites Tool)");
                    return;
                }
                _rebootLocks[srv.HostName] = sl;
            }
            if (!_rebootWatch)
            {
                // Rows added later (manual server, AD reload) get the lock too (re-review M15-04)
                Servers.CollectionChanged += (_, _) => ApplyRebootState();
                _rebootWatch = true;
            }
            _rebootHosts.Add(srv.HostName);
            ApplyRebootState();
            StatusText = $"Fordere Neustart von {srv.Name} an …";
            requestedLocal = DateTime.UtcNow;
            req = IsDemo ? DemoData.SimulateReboot(srv) : await RebootService.RequestAsync(srv, Environment.UserName, check.Name!, _settings, _cred);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Neustart abgebrochen (vor der Anforderung).";
            return;
        }
        finally
        {
            EndCancelable();
            IsBusy = false;
        }

        if (req == null || check == null) return;
        if (!req.Ok)
        {
            var result = req.Refused ? "abgelehnt" : req.Uncertain ? "offen" : "Fehler";
            AuditUpdates("reboot", srv.Name, null, result, req.Error);
            StatusText = $"{srv.Name}: Neustart {(req.Refused ? "abgelehnt" : req.Uncertain ? "unklar" : "fehlgeschlagen")}: {req.Error}";
            Log.Info(StatusText);
            // Release or start the wait before the modal dialog: an unattended dialog must not hold the server lock
            // (re-review M9-12)
            if (req.Uncertain) _ = WaitForRebootAsync(srv, req.ServerUtc, check.Boot, requestedLocal);
            else ClearRebootHost(srv);
            Dialog.Show(new DialogContent
            {
                Title = req.Refused ? "Neustart nicht möglich" : req.Uncertain ? "Neustart unklar" : "Neustart fehlgeschlagen",
                Subtitle = srv.Name,
                Tone = req.Uncertain || req.Refused ? DialogTone.Warn : DialogTone.Error,
                Text = req.Error,
                Notes = req.Uncertain
                    ? new[] { ("Keine eindeutige Antwort vom Server. Der Neustart wurde evtl. angefordert: das Tool wartet auf eine neue Startzeit.", DialogTone.Warn) }
                    : Array.Empty<(string, DialogTone)>(),
                LogPath = Log.TodayFile,
            });
            return;
        }
        AuditUpdates("reboot", srv.Name, null, "angefordert", RebootService.Comment(Environment.UserName));
        StatusText = $"{srv.Name}: Neustart angefordert (in {RebootService.DelaySeconds} s). Das Tool wartet, bis der Server zurück ist.";
        Log.Info(StatusText);
        _ = WaitForRebootAsync(srv, req.ServerUtc, check.Boot, requestedLocal);
    }

    private readonly Dictionary<string, ServerLock> _rebootLocks = new(StringComparer.OrdinalIgnoreCase);

    private void ClearRebootHost(ServerInfo srv)
    {
        if (_rebootLocks.Remove(srv.HostName, out var sl)) sl.Dispose();
        _rebootHosts.Remove(srv.HostName);
        srv.IsRebooting = false;
        RebootRow(srv).IsRebooting = false;
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void RefuseReboot(ServerInfo srv, string why)
    {
        AuditUpdates("reboot", srv.Name, null, "abgelehnt", why);
        StatusText = $"{srv.Name}: kein Neustart – {why}";
        Dialog.Show(new DialogContent
        {
            Title = "Neustart nicht möglich",
            Subtitle = srv.Name,
            Tone = DialogTone.Warn,
            Text = why,
        });
    }

    /// <summary>Background: polls the boot time until it is newer than the reference, or WaitMinutes pass. Then a rescan.</summary>
    private async Task WaitForRebootAsync(ServerInfo srv, DateTime? requestedServerUtc, DateTime? bootBeforeUtc, DateTime requestedLocalUtc)
    {
        var row = RebootRow(srv);
        row.IsRebooting = true;
        row.RebootState = RebootService.StateText(RebootWait.Waiting, TimeSpan.Zero);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        var poll = TimeSpan.FromSeconds(IsDemo ? 3 : RebootService.PollSeconds);
        var result = RebootWait.Waiting;
        var failed = false;
        try
        {
            while (result == RebootWait.Waiting)
            {
                await Task.Delay(poll);
                var boot = IsDemo ? DemoData.DemoBootUtc(srv) : await RebootService.ReadBootAsync(srv, _settings, _cred);
                result = RebootService.Evaluate(requestedServerUtc, bootBeforeUtc, requestedLocalUtc, DateTime.UtcNow, boot,
                    IsDemo ? TimeSpan.FromSeconds(6) : null);
                row = RebootRow(srv);
                row.IsRebooting = true;
                row.RebootState = RebootService.StateText(result, DateTime.UtcNow - requestedLocalUtc);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"{srv.Name}: Warten auf Neustart", ex);
            failed = true;
            result = RebootWait.Timeout;
        }
        finally
        {
            ClearRebootHost(srv);
        }
        row = RebootRow(srv);
        if (failed) row.RebootState = "Neustart: Warten abgebrochen – bitte prüfen";
        var minutes = Math.Round((DateTime.UtcNow - requestedLocalUtc).TotalMinutes);
        AuditUpdates("reboot", srv.Name, null, result == RebootWait.Back ? "wieder online" : "nicht zurück",
            result == RebootWait.Back ? $"nach {minutes} min"
            : failed ? "Warten mit Fehler abgebrochen (Log)" : $"nach {RebootService.WaitMinutes} min keine neue Startzeit");
        Log.Info($"{srv.Name}: {row.RebootState}");
        if (result != RebootWait.Back) return;

        // Rescan (system info, reboot state) as soon as no other action runs; at most 10 min (review M15-04)
        try
        {
            for (var i = 0; i < 300 && IsBusy; i++) await Task.Delay(2000);
            var started = DateTime.Now;
            if (!IsBusy) await ScanAsync(new[] { RebootRow(srv) }, recheckAll: true);
            // ScanAsync reports failures without throwing: only fresh system data counts (re-review M15-04)
            row = RebootRow(srv);
            if (row.SysInfo is not { } si || si.Collected < started) row.RebootState += " · Status bitte neu scannen";
        }
        catch (Exception ex)
        {
            Log.Error($"{srv.Name}: Scan nach Neustart", ex);
            RebootRow(srv).RebootState += " · Status bitte neu scannen";
        }
    }
}
