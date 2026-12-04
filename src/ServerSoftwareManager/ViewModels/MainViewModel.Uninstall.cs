using System.Collections;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>Silent uninstall from the right-click menus of both software grids (M6-06, ADR 0004, mockup M6-05 board 4).</summary>
public sealed partial class MainViewModel
{
    private RelayCommand? _uninstallCommand;

    /// <summary>Upper limit per run, so every entry is listed in the confirmation.</summary>
    private const int MaxUninstallsPerRun = 25;

    /// <summary>Parameter: the grid's SelectedItems (SoftwareEntry in the server view, SoftwareRow in the software view).</summary>
    public RelayCommand UninstallCommand => _uninstallCommand ??= new RelayCommand(UninstallFromGridAsync, () => !IsBusy);

    private Task UninstallFromGridAsync(object? parameter)
    {
        var items = (parameter as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
        var rows = new List<SoftwareRow>();
        foreach (var o in items)
        {
            if (o is SoftwareRow r) rows.Add(r);
            else if (o is SoftwareEntry e && SelectedServer is { } srv && srv.Software.Contains(e)) rows.Add(new SoftwareRow(srv, e));
        }
        return UninstallAsync(rows.Distinct().ToList());
    }

    private async Task<List<SoftwareRow>> UninstallAsync(List<SoftwareRow> rows)
    {
        var nl = Environment.NewLine;
        if (rows.Count == 0)
        {
            Dialog.Info("Erst eine oder mehrere Zeilen in der Tabelle markieren, dann Rechtsklick → Deinstallieren.",
                "Nichts ausgewählt");
            return new();
        }

        // 1. Plan per row (pure); unreachable servers and refusals are listed, never run
        var planned = new List<(SoftwareRow Row, UninstallPlan Plan)>();
        var refused = new List<(SoftwareRow Row, string Reason)>();
        foreach (var r in rows)
        {
            var plan = UninstallPlanner.Plan(r.Entry, DefFor(r.Entry));
            if (ChangeGate.Refusal(r.Server) is string gateWhy) refused.Add((r, gateWhy + ", keine Deinstallation"));   // M19
            else if (!plan.CanRun) refused.Add((r, plan.Refusal ?? "nicht ausführbar"));
            else if (!IsDemo && r.Server.Status != ServerStatus.WinRm && !LocalHost.IsLocal(r.Server.HostName))
                refused.Add((r, "nicht per WinRM erreichbar (Deinstallation nur über WinRM)"));
            else planned.Add((r, plan));
        }
        var refusedText = refused.Count == 0 ? "" :
            $"{nl}{nl}Nicht möglich ({refused.Count}):{nl}" + string.Join(nl, refused.Take(15).Select(x => $"  {x.Row.Server.Name}: {x.Row.Entry.Name} – {x.Reason}")) +
            (refused.Count > 15 ? $"{nl}  … und {refused.Count - 15} weitere" : "");
        if (planned.Count == 0)
        {
            StatusText = "Keine Deinstallation möglich.";
            Dialog.Info("Keine stille Deinstallation möglich." + refusedText, "Deinstallieren");
            return new();
        }

        // Every entry that runs must be visible in the dialog (review M6-06): at most MaxPerRun per run
        if (planned.Count > MaxUninstallsPerRun)
        {
            StatusText = $"Zu viele Deinstallationen auf einmal ({planned.Count}).";
            Dialog.Info($"{planned.Count} Deinstallationen auf einmal sind zu viele: höchstens {MaxUninstallsPerRun} pro Lauf, damit jede im Dialog sichtbar ist.{nl}{nl}Weniger Zeilen markieren.",
                "Deinstallieren");
            return new();
        }

        // 2. Confirmation: server, software, version, method (program name only, never the parameters); default No
        var lines = planned.Select(p => $"  {p.Row.Server.Name}: {p.Row.Entry.Name}  {p.Row.Entry.InstalledVersion ?? "?"}" +
                                        (p.Row.Entry.Architecture != null ? $" ({p.Row.Entry.Architecture})" : "") + $"  · {p.Plan.Method}: {p.Plan.Display}").ToList();
        var shown = string.Join(nl, lines);
        var servers = planned.Select(p => p.Row.Server).Distinct().ToList();
        var exeNote = planned.Any(p => !p.Plan.IsMsi)
            ? $"{nl}EXE-Deinstaller: das Tool startet keinen Neustart, kann ihn bei EXE-Deinstallern aber nicht für jeden Hersteller unterdrücken."
            : "";
        var go = Dialog.Ask(
            $"{planned.Count} Deinstallation(en) auf {servers.Count} Server(n):{nl}{nl}{shown}{refusedText}{nl}{nl}" +
            $"Die Software wird still entfernt. Es wird nicht automatisch neu gestartet.{exeNote}{nl}{IdentityText}{nl}{nl}Jetzt deinstallieren?",
            "Deinstallation bestätigen", "Deinstallieren", "Nein", DialogTone.Warn);
        if (!go)
        {
            StatusText = "Deinstallation abgebrochen.";
            return new();
        }
        string Subject(SoftwareRow r) => $"{r.Entry.Name} {r.Entry.InstalledVersion}".Trim();
        if (!IsDemo)
            foreach (var p in planned)
                AuditLog.Write("uninstall-approved", p.Row.Server.Name, Subject(p.Row), "bestätigt", p.Plan.Method + ": " + p.Plan.Display);

        // 3. Run: servers in parallel, entries per server one after another; cancel acts between entries, never inside one
        IsBusy = true;
        var ct = BeginCancelable();
        var results = new System.Collections.Concurrent.ConcurrentBag<(SoftwareRow Row, UninstallPlan Plan, InstallResult Result)>();
        var skippedByCancel = 0;
        var done = 0;
        ProgressMax = planned.Count;
        ProgressValue = 0;
        IProgress<string> progress = new Progress<string>(t => { ProgressValue = done; StatusText = $"Deinstalliere {done}/{planned.Count} · {t}"; });
        try
        {
            var jobs = planned.GroupBy(p => p.Row.Server).ToList();
            await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _settings.MaxParallelInstalls) }, async (job, _) =>
            {
                // M9-12: one change per server across processes (maintenance window, second tool, reboot countdown)
                using var serverLock = IsDemo ? null : ServerLock.TryAcquire(job.Key.HostName);
                foreach (var (row, plan) in job)
                {
                    if (!IsDemo && serverLock == null)
                    {
                        var r0 = new InstallResult(false, false, null, "übersprungen: anderer Lauf ändert diesen Server gerade (Wartungsfenster, Neustart oder zweites Tool)", null, "-", TimeSpan.Zero) { Finished = DateTime.Now };
                        results.Add((row, plan, r0));
                        Interlocked.Increment(ref done);
                        AuditLog.Write("uninstall-skip", row.Server.Name, Subject(row), "übersprungen", r0.Message);
                        continue;
                    }
                    if (ct.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref skippedByCancel);
                        if (!IsDemo) AuditLog.Write("uninstall-cancelled", row.Server.Name, Subject(row), "nicht ausgeführt", "Abbruch vor dem Start");
                        continue;
                    }
                    progress.Report($"{row.Server.Name}: {row.Entry.Name} …");
                    InstallResult res;
                    try
                    {
                        res = IsDemo ? await DemoUninstallAsync(row, plan)
                                     : await UninstallService.UninstallAsync(row.Server, plan, row.Entry.RegistryKey, _settings, _cred, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Deinstallation {row.Entry.Name} auf {row.Server.Name}", ex);
                        res = new InstallResult(false, false, null, ex.Message, null, "-", TimeSpan.Zero);
                    }
                    res = res with { Finished = DateTime.Now };
                    results.Add((row, plan, res));
                    Interlocked.Increment(ref done);
                    progress.Report($"{row.Server.Name}: {row.Entry.Name} → {res.Message}");
                    if (!IsDemo)
                    {
                        AuditLog.Write("uninstall", row.Server.Name, Subject(row), res.Success ? (res.RebootRequired ? "ok, Neustart nötig" : "ok") : "fehlgeschlagen",
                            $"{res.Method}, {plan.Method}: {plan.Display}, Exit {res.ExitCode?.ToString() ?? "-"}: {res.Message}");
                        Log.Info($"Uninstall {(res.Success ? "OK" : "FEHLER")} {row.Server.Name} {row.Entry.Name} via {res.Method}/{plan.Method}: {res.Message}");
                    }
                }
            });
        }
        catch (Exception ex)
        {
            Log.Error("Deinstallationslauf mit Fehler beendet", ex);
            StatusText = $"Deinstallationslauf mit Fehler beendet: {ex.Message}";
        }
        finally
        {
            EndCancelable();
            IsBusy = false;
        }

        // 4. Rescan and check that each entry is gone (demo: the simulated inventory is already updated)
        var touched = results.Where(r => r.Result.Success).Select(r => r.Row.Server).Distinct().ToList();
        var scanBefore = touched.ToDictionary(s => s, s => s.LastScan);
        var verification = new Dictionary<SoftwareRow, InstallVerification>();
        try
        {
            if (touched.Count > 0 && !IsDemo) await ScanAsync(touched, recheckAll: false);
        }
        finally
        {
            var user = _cred?.UserName ?? $"{Environment.UserDomainName}\\{Environment.UserName}";
            foreach (var r in results)
            {
                var rescanOk = IsDemo || (r.Row.Server.LastScan != scanBefore.GetValueOrDefault(r.Row.Server) && r.Row.Server.ScanError == null);
                var still = r.Row.Server.Software.Any(s => UninstallPlanner.SameEntry(s, r.Row.Entry));
                var v = UninstallPlanner.Verify(r.Result.Success, r.Result.RebootRequired, r.Result.KeyPresent, rescanOk, still);
                verification[r.Row] = v;
                if (IsDemo) continue;
                InstallHistory.Append(new InstallRecord
                {
                    Action = "uninstall",
                    Time = r.Result.Finished ?? DateTime.Now,
                    User = user,
                    Server = r.Row.Server.Name,
                    AppId = r.Row.Entry.AppId ?? "",
                    Software = r.Row.Entry.Name,
                    FromVersion = r.Row.Entry.InstalledVersion,
                    ToVersion = null,
                    Installer = r.Plan.Method + ": " + r.Plan.Display,
                    Method = r.Result.Method,
                    ExitCode = r.Result.ExitCode,
                    Success = r.Result.Success,
                    RebootRequired = r.Result.RebootRequired,
                    Verified = v.Verified,
                    Message = r.Result.Success ? $"{r.Result.Message} · {v.Text}" : r.Result.Message,
                    Seconds = Math.Round(r.Result.Duration.TotalSeconds, 1),
                });
                if (r.Result.Success)
                    AuditLog.Write("uninstall-verify", r.Row.Server.Name, Subject(r.Row), v.Label, v.Text);
            }
            ApplyHistoryReboot();   // 3010 from an uninstall is a pending reboot too
        }

        // 5. Summary
        var ok = verification.Values.Count(v => v.Verified == true);
        var open = verification.Values.Count(v => v.Verified == false);
        var failed = results.Count(r => !r.Result.Success);
        var reboot = results.Where(r => r.Result.RebootRequired && r.Result.ExitCode != 1641).Select(r => r.Row.Server.Name).Distinct().ToList();
        // 1641: the uninstaller itself started a restart; never reported as "nicht ausgelöst" (review M6-06)
        var rebootStarted = results.Where(r => r.Result.ExitCode == 1641).Select(r => r.Row.Server.Name).Distinct().ToList();
        StatusText = $"Deinstallation: {ok} entfernt · {open} nicht bestätigt · {failed} Fehler" +
                     (skippedByCancel > 0 ? $" · {skippedByCancel} wegen Abbruch nicht ausgeführt" : "") +
                     $" · Neustart nötig: {(reboot.Count == 0 ? "keiner" : string.Join(", ", reboot))}" +
                     (rebootStarted.Count > 0 ? $" · Neustart vom Deinstaller ausgelöst: {string.Join(", ", rebootStarted)}" : "");
        // F-11: grouped by reason, errors first
        var allServers = results.Select(r => r.Row.Server.Name).Concat(refused.Select(x => x.Row.Server.Name)).ToList();
        var manyServers = allServers.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        string Item(SoftwareRow row) => (manyServers ? $"{row.Server.Name}: " : "") + $"{row.Entry.Name} {row.Entry.InstalledVersion}".TrimEnd();
        var resultLines = results.OrderBy(r => r.Row.Server.Name).ThenBy(r => r.Row.Entry.Name).Select(r =>
        {
            var v = verification.GetValueOrDefault(r.Row) ?? new InstallVerification(null, null, r.Result.Message);
            return v.Verified switch
            {
                true => new ResultLine(DialogTone.Ok, "Entfernt und vom Neuscan bestätigt", Item(r.Row) + $" · {r.Result.Method} · {r.Result.Message}"),
                false => new ResultLine(DialogTone.Warn, "Deinstaller meldet Erfolg, der Neuscan zeigt die Software (noch)", Item(r.Row) + $" · {v.Text}"),
                null => new ResultLine(DialogTone.Error, r.Result.Message, Item(r.Row) + $" · {r.Result.Method}"),
            };
        }).Concat(refused.Select(x => new ResultLine(DialogTone.Neutral, "Nicht möglich: " + x.Reason, Item(x.Row))));
        var pills = new List<DialogPill> { new($"{ok} entfernt", DialogTone.Ok) };
        if (open > 0) pills.Add(new($"{open} offen", DialogTone.Warn));
        if (failed > 0) pills.Add(new($"{failed} Fehler", DialogTone.Error));
        if (refused.Count > 0) pills.Add(new($"{refused.Count} nicht möglich", DialogTone.Neutral));
        var rebootServers = reboot.Union(rebootStarted, StringComparer.OrdinalIgnoreCase).Count();   // one server with 3010 and 1641 counts once
        pills.Add(rebootServers > 0 ? new($"Neustart: {rebootServers}", DialogTone.Warn) : new("kein Neustart nötig", DialogTone.Neutral));
        var notes = new List<(string, DialogTone)>();
        if (skippedByCancel > 0) notes.Add(($"Wegen Abbruch nicht ausgeführt: {skippedByCancel}", DialogTone.Warn));
        if (reboot.Count > 0) notes.Add(($"Neustart erforderlich (vom Tool nicht ausgelöst): {string.Join(", ", reboot)}", DialogTone.Warn));
        if (rebootStarted.Count > 0) notes.Add(($"ACHTUNG: Der Deinstaller hat selbst einen Neustart ausgelöst (1641): {string.Join(", ", rebootStarted)}", DialogTone.Error));
        Dialog.Show(new DialogContent
        {
            Title = "Deinstallation abgeschlossen",
            Subtitle = ResultGroups.Subtitle(allServers, results.Count + refused.Count, "Eintrag", "Einträge"),
            Tone = ResultGroups.Overall(failed, open),
            Text = results.Count == 0 ? "Nichts ausgeführt." : null,
            Pills = pills,
            Groups = ResultGroups.Group(resultLines),
            Notes = notes,
            LogPath = failed > 0 ? Log.TodayFile : null,
        });
        // F-05: rows whose removal the rescan confirmed (the major switch installs the new version only on those)
        return verification.Where(x => x.Value.Verified == true).Select(x => x.Key).ToList();
    }

    /// <summary>Demo: Java reports 1605 and stays listed; everything else is removed from the simulated inventory.</summary>
    private async Task<InstallResult> DemoUninstallAsync(SoftwareRow row, UninstallPlan plan)
    {
        await Task.Delay(500, CancellationToken.None);
        if (row.Entry.Name.StartsWith("Java", StringComparison.OrdinalIgnoreCase))
            return new InstallResult(true, false, 1605, UninstallPlanner.Interpret(1605).Text + " (Demo)", null, "Demo", TimeSpan.FromSeconds(1)) { KeyPresent = true };
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            row.Server.ReplaceSoftware(row.Server.Software.Where(s => s != row.Entry).ToList());
            RefreshViews();
        });
        return new InstallResult(true, false, 0, UninstallPlanner.Interpret(0).Text + $" (Demo, {plan.Method})", null, "Demo", TimeSpan.FromSeconds(1)) { KeyPresent = false };
    }
}
