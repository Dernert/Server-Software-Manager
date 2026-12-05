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
            StatusText = $"Checking {srv.Name} before the restart …";
            check = IsDemo ? DemoData.RebootCheck(srv) : await RebootService.CheckAsync(srv, _settings, _cred, ct);
            if (RebootService.BusyReason(check, Environment.MachineName) is string busy)
            {
                RefuseReboot(srv, busy);
                return;
            }
            ct.ThrowIfCancellationRequested();

            var confirm = new DialogContent
            {
                Title = "Restart server?",
                // The machine that answered the check; the request must reach the same one (re-review M15-04)
                Subtitle = string.Equals(check.Name, srv.Name, StringComparison.OrdinalIgnoreCase) ? srv.Name : $"{srv.Name} (reports as {check.Name})",
                Tone = DialogTone.Question,
                Text = $"Reason: {(srv.RebootPending ? srv.RebootText : "no pending restart known")}{Environment.NewLine}" +
                       $"Logged on: {(check.Users is int u ? (u == 1 ? "1 user" : $"{u} users") : "unknown")}{Environment.NewLine}" +
                       $"Sequence: warning to logged-on users, restart after {RebootService.DelaySeconds} seconds.",
                Notes = new[]
                {
                    ("Services on the server are unreachable for a few minutes. The tool does not cancel a requested restart.", DialogTone.Warn),
                },
                Yes = "Restart",
            };
            if (!Dialog.Show(confirm))
            {
                StatusText = "Restart cancelled.";
                return;
            }
            // No reboot without a durable approval in the history (review M15-04)
            if (!IsDemo && !AuditLog.Write("reboot-approved", srv.Name, $"Computer {check.Name}", "confirmed", srv.RebootPending ? srv.RebootText : null))
            {
                StatusText = $"{srv.Name}: no restart – history (audit log) not writable.";
                Dialog.Show(new DialogContent
                {
                    Title = "Restart not requested",
                    Subtitle = srv.Name,
                    Tone = DialogTone.Error,
                    Text = "The approval could not be saved in the history. Without an entry the tool starts no restart.",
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
                    RefuseReboot(srv, "another run is changing this server right now (maintenance window or second tool)");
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
            StatusText = $"Requesting restart of {srv.Name} …";
            requestedLocal = DateTime.UtcNow;
            req = IsDemo ? DemoData.SimulateReboot(srv) : await RebootService.RequestAsync(srv, Environment.UserName, check.Name!, _settings, _cred);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Restart cancelled (before the request).";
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
            var result = req.Refused ? "refused" : req.Uncertain ? "open" : "error";
            AuditUpdates("reboot", srv.Name, null, result, req.Error);
            StatusText = $"{srv.Name}: restart {(req.Refused ? "refused" : req.Uncertain ? "unclear" : "failed")}: {req.Error}";
            Log.Info(StatusText);
            // Release or start the wait before the modal dialog: an unattended dialog must not hold the server lock
            // (re-review M9-12)
            if (req.Uncertain) _ = WaitForRebootAsync(srv, req.ServerUtc, check.Boot, requestedLocal);
            else ClearRebootHost(srv);
            Dialog.Show(new DialogContent
            {
                Title = req.Refused ? "Restart not possible" : req.Uncertain ? "Restart unclear" : "Restart failed",
                Subtitle = srv.Name,
                Tone = req.Uncertain || req.Refused ? DialogTone.Warn : DialogTone.Error,
                Text = req.Error,
                Notes = req.Uncertain
                    ? new[] { ("No clear answer from the server. The restart may have been requested: the tool waits for a new boot time.", DialogTone.Warn) }
                    : Array.Empty<(string, DialogTone)>(),
                LogPath = Log.TodayFile,
            });
            return;
        }
        AuditUpdates("reboot", srv.Name, null, "angefordert", RebootService.Comment(Environment.UserName));
        StatusText = $"{srv.Name}: restart requested (in {RebootService.DelaySeconds} s). The tool waits until the server is back.";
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
        AuditUpdates("reboot", srv.Name, null, "refused", why);
        StatusText = $"{srv.Name}: no restart – {why}";
        Dialog.Show(new DialogContent
        {
            Title = "Restart not possible",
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
            Log.Error($"{srv.Name}: waiting for restart", ex);
            failed = true;
            result = RebootWait.Timeout;
        }
        finally
        {
            ClearRebootHost(srv);
        }
        row = RebootRow(srv);
        if (failed) row.RebootState = "Restart: waiting stopped – please check";
        var minutes = Math.Round((DateTime.UtcNow - requestedLocalUtc).TotalMinutes);
        AuditUpdates("reboot", srv.Name, null, result == RebootWait.Back ? "back online" : "not back",
            result == RebootWait.Back ? $"after {minutes} min"
            : failed ? "waiting stopped with an error (log)" : $"no new boot time after {RebootService.WaitMinutes} min");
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
            if (row.SysInfo is not { } si || si.Collected < started) row.RebootState += " · please rescan the status";
        }
        catch (Exception ex)
        {
            Log.Error($"{srv.Name}: scan after restart", ex);
            RebootRow(srv).RebootState += " · please rescan the status";
        }
    }
}
