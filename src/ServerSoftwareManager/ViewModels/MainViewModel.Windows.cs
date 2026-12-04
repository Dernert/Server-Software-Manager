using System.Linq;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>
/// M9-11: page "Wartungsfenster" (mockup approved 2026-11-27). Plans a one-time window with frozen versions and a
/// Windows task on this PC; the run itself is M9-12 (--window &lt;id&gt;).
/// </summary>
public sealed partial class MainViewModel
{
    public bool IsWindowsPage { get => Page == "windows"; set { if (value) { Page = "windows"; RefreshWindows(); } } }

    public List<MaintenanceWindow> MaintenanceWindows { get; private set; } = new();
    public bool NoWindows => MaintenanceWindows.Count == 0;

    private MaintenanceWindow? _selectedWindow;
    public MaintenanceWindow? SelectedWindow { get => _selectedWindow; set => Set(ref _selectedWindow, value); }

    private RelayCommand? _planWindowCommand, _deleteWindowCommand, _windowResultCommand;
    public RelayCommand PlanWindowCommand => _planWindowCommand ??= new RelayCommand(PlanWindowAsync, () => !IsBusy && Servers.Count > 0);
    public RelayCommand DeleteWindowCommand => _deleteWindowCommand ??= new RelayCommand(DeleteWindowAsync,
        () => !IsBusy && SelectedWindow is { Status: not WindowStatus.Running });
    public RelayCommand WindowResultCommand => _windowResultCommand ??= new RelayCommand(ShowWindowResultAsync,
        () => SelectedWindow is { Status: not (WindowStatus.Planned or WindowStatus.Running) });

    public void RefreshWindows()
    {
        var list = IsDemo ? _demoWindows.ToList() : MaintenanceWindowStore.LoadAll();
        var now = DateTime.Now;
        foreach (var w in list.Where(w => MaintenanceWindowStore.IsMissed(w, now))) w.Status = WindowStatus.Missed;
        if (!IsDemo)
            foreach (var listed in list.Where(w => w.Status == WindowStatus.Running).ToList())
            {
                // "läuft" without a live run (the run holds the window lock): the process ended. Never retried; what
                // happened per package is in the history (review M9-12)
                using var probe = ServerLock.TryAcquire(MaintenanceWindowStore.LockName(listed.Id));
                if (probe == null) continue;
                // Read again under the lock: the run may have finished in between (re-review M9-11)
                var w = MaintenanceWindowStore.Load(listed.Id);
                if (w == null || w.Status != WindowStatus.Running) { if (w != null) list[list.IndexOf(listed)] = w; continue; }
                list[list.IndexOf(listed)] = w;
                w.Status = WindowStatus.Failed;
                w.Error = "Lauf abgebrochen (Prozess beendet) – was installiert wurde, steht im Verlauf";
                w.RunEnded ??= now;
                MaintenanceWindowStore.Save(w);
                AuditLog.Write("window-end", null, $"Fenster {w.Id}", "abgebrochen", w.Error);
            }
        MaintenanceWindows = list.OrderByDescending(w => w.Start).ToList();
        OnPropertyChanged(nameof(MaintenanceWindows));
        OnPropertyChanged(nameof(NoWindows));
    }

    /// <summary>Demo mode plans in memory only: no file, no task, no audit.</summary>
    private readonly List<MaintenanceWindow> _demoWindows = new();

    private sealed record WindowPick(ServerInfo Server, SoftwareEntry Entry, string RepoKey, string? Why, string? Path, string? PackageDigest);

    /// <summary>
    /// Candidates: the ticked outdated software of every server the change gate allows, with the same filters as
    /// "Installieren" (F-05 side-by-side, unwanted list, mapping/URL). Never this PC (the task has no admin token).
    /// A repo installer must exist: its SHA256 is frozen; own packages: the manifest digest. Selection on the UI thread,
    /// hashing once per file off it (review M9-11).
    /// </summary>
    private async Task<List<PlanServerRow>> WindowCandidatesAsync()
    {
        var picks = new List<WindowPick>();
        var rows = new List<(ServerInfo Server, string? Problem)>();
        var updates = new Dictionary<ServerInfo, (List<MissingUpdate> List, string? Why)>();
        foreach (var s in Servers.Where(s => !s.IsClient).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase))
        {
            var picked = s.Software.Where(x => x.IsSelected && x.CanUpdate).ToList();
            // M15-05: the ticked Windows updates of the tab (security updates are preselected there)
            var ups = s.WindowsUpdates?.Updates.Where(u => u.Selected && u.CanInstall).ToList() ?? new();
            if (picked.Count == 0 && ups.Count == 0) continue;
            if (ups.Count > 0) updates[s] = (ups, UpdateInstallService.TargetSkipReason(s, IsDemo, LocalHost.IsElevated));
            var gate = ChangeGate.Refusal(s) ?? (LocalHost.IsLocal(s.HostName) ? "dieser PC: im Wartungsfenster nicht (die Aufgabe hat keine Adminrechte hier)" : null);
            rows.Add((s, gate));
            if (gate != null) continue;
            foreach (var e in picked)
            {
                string? why = null;
                if (e.SideBySideBlock != null || SideBySide.Block(e, DefFor(e)) != null) why = "neue Hauptversion neben der alten (F-05)";
                else if (HitsBlocked(s, e) || NewAndBlocked(e)) why = "unerwünscht";
                else if (!IsDemo && (_catalog.ById(e.AppId) == null || e.LatestUri == null)) why = "keine Zuordnung/URL";
                var key = e.AppId != null ? RepoKey(e, false) : "";
                string? path = null, pkg = null;
                if (why == null && !IsDemo)
                {
                    if (e.IsPackage)
                    {
                        var pv = PackageStore.FromUri(e.LatestUri);
                        var m = pv == null ? null : PackageStore.ReadManifest(pv.Folder, out _);
                        if (m == null) why = "Paket nicht lesbar";
                        else pkg = MaintenanceWindowStore.ManifestDigest(m);
                    }
                    else if ((path = DownloadService.FindCached(_settings, e.AppId!, key)) == null) why = "nicht im Repo – erst „Herunterladen“";
                }
                picks.Add(new WindowPick(s, e, key, why, path, pkg));
            }
        }
        // One hash per file, off the UI thread
        var files = picks.Where(p => p.Why == null && p.Path != null).Select(p => p.Path!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var hashes = await Task.Run(() => files.ToDictionary(f => f, MaintenanceWindowStore.Sha256Of, StringComparer.OrdinalIgnoreCase));

        var result = new List<PlanServerRow>();
        foreach (var (s, gate) in rows)
        {
            var items = new List<WindowItem>();
            var problems = new List<string>();
            foreach (var p in picks.Where(p => p.Server == s))
            {
                var sha = p.Path != null ? hashes.GetValueOrDefault(p.Path) : null;
                var why = p.Why ?? (p.Path != null && sha == null ? "Installer im Repo nicht lesbar" : null);
                if (why != null) { problems.Add($"{p.Entry.Name}: {why}"); continue; }
                items.Add(new WindowItem
                {
                    ItemId = MaintenanceWindowStore.NewItemId(), Host = s.HostName, Server = s.Name, AppId = p.Entry.AppId ?? p.Entry.Name,
                    Name = p.Entry.Name, From = p.Entry.InstalledVersion, To = p.Entry.LatestVersion ?? "", RepoKey = p.RepoKey, Sha256 = sha,
                    IsPackage = p.Entry.IsPackage, PackageDigest = p.PackageDigest, Architecture = p.Entry.Architecture,
                    InvocationSha = p.Entry.IsPackage || p.Entry.AppId == null || _catalog.ById(p.Entry.AppId) == null ? null
                        : MaintenanceWindowStore.InvocationSha(EffectiveDef(p.Entry).Silent, EffectiveDef(p.Entry).AllowUnsigned),
                });
            }
            var wu = new List<WindowUpdate>();
            if (gate == null && updates.TryGetValue(s, out var u))
            {
                if (u.Why != null) problems.Add("Windows Updates: " + u.Why);
                else wu = u.List.Select(x => new WindowUpdate
                {
                    ItemId = MaintenanceWindowStore.NewItemId(), Host = s.HostName, Server = s.Name,
                    UpdateId = UpdateInstallService.Canonical(x.UpdateId)!, Kb = x.Kb, Title = x.Title,
                }).ToList();
            }
            var problem = gate ?? (problems.Count == 0 ? null : "Nicht geplant: " + string.Join("; ", problems));
            result.Add(new PlanServerRow { Server = $"{s.Name} ({s.HostName})", Host = s.HostName, Items = items, Updates = wu, Problem = problem });
        }
        return result;
    }

    private async Task PlanWindowAsync()
    {
        List<PlanServerRow> rows;
        IsBusy = true;
        StatusText = "Prüfe die Installer im Repo für das Wartungsfenster …";
        try { rows = await WindowCandidatesAsync(); }
        finally { IsBusy = false; }
        if (rows.Count == 0)
        {
            Dialog.Info("Keine veraltete, angehakte Software auf Servern. Erst „Updates prüfen“, dann die gewünschten Updates anhaken.", "Nichts zu planen");
            return;
        }
        var dlg = new PlanWindowDialog(rows) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true || dlg.Account == null) return;
        using var account = dlg.Account;
        var w = new MaintenanceWindow
        {
            Id = MaintenanceWindowStore.NewId(), Created = DateTime.Now,
            CreatedBy = $"{Environment.UserDomainName}\\{Environment.UserName}",
            Start = dlg.Start, LatestEnd = dlg.LatestEnd, Account = account.UserName, Items = dlg.Chosen,
            Updates = dlg.ChosenUpdates, RebootHosts = dlg.RebootHosts,
        };
        w.PlanDigest = MaintenanceWindowStore.Digest(w);
        if (IsDemo)
        {
            _demoWindows.Add(w);
            StatusText = $"Demo: Wartungsfenster {w.Start:dd.MM. HH:mm} geplant (keine Aufgabe, kein Verlauf).";
            RefreshWindows();
            return;
        }

        IsBusy = true;
        try
        {
            // The approval goes to the history first, with the digest of the whole plan: the run only accepts a plan
            // file with exactly this digest (review M9-11/12). No window without this entry.
            if (!AuditLog.Write("window-planned", null, $"Fenster {w.Id}", "bestätigt",
                    $"Plan {w.PlanDigest} · {w.Start:yyyy-MM-dd HH:mm} bis {w.LatestEnd:yyyy-MM-dd HH:mm} · Konto {w.Account} · " +
                    $"{w.Items.Count} Software, {w.Updates.Count} Windows Updates auf {w.ServerCount} Servern" +
                    (w.RebootHosts.Count > 0 ? $" · Neustart danach falls nötig (ADR 0006): {string.Join(", ", w.RebootHosts)}" : " · kein Neustart")))
            {
                Dialog.Error("Die Freigabe konnte nicht im Verlauf gespeichert werden. Ohne Eintrag wird kein Wartungsfenster geplant.", "Nicht geplant");
                return;
            }
            // One bounded line per approved item (full host, target, architecture, hash); all must be written, else the
            // plan is not committed (re-review M9-11)
            var itemsOk = w.Items.All(i => AuditLog.Write("window-planned-item", i.Server, $"Fenster {w.Id} · {i.Host}", "bestätigt",
                              $"{i.ItemId} {i.AppId} {i.From ?? "neu"} -> {i.RepoKey} {i.Architecture} · {(i.IsPackage ? "Paket " + i.PackageDigest : "SHA256 " + i.Sha256)}"))
                          && w.Updates.All(u => AuditLog.Write("window-planned-item", u.Server, $"Fenster {w.Id} · {u.Host}", "bestätigt", $"{u.ItemId} {u.Kb} {u.UpdateId}"))
                          && w.RebootHosts.All(h => AuditLog.Write("window-planned-item", null, $"Fenster {w.Id} · {h}", "bestätigt", "Neustart danach, falls nötig (ADR 0006)"));
            if (!itemsOk)
            {
                AuditLog.Write("window-deleted", null, $"Fenster {w.Id}", "gelöscht", "Freigabe unvollständig im Verlauf: nicht geplant");
                Dialog.Error("Die Freigabe konnte nicht vollständig im Verlauf gespeichert werden. Das Wartungsfenster wird nicht geplant.", "Nicht geplant");
                return;
            }
            MaintenanceWindowStore.Save(w);
            StatusText = "Lege die geplante Aufgabe an …";
            var err = await WindowTaskService.RegisterAsync(w, account, _settings);
            if (err != null)
            {
                // The approval is revoked in the history: a restored copy of the plan file never runs (final review M9-11)
                AuditLog.Write("window-deleted", null, $"Fenster {w.Id}", "gelöscht", "Aufgabe nicht angelegt: Freigabe zurückgezogen");
                MaintenanceWindowStore.Delete(w.Id);
                AuditLog.Write("window-planned", null, $"Fenster {w.Id}", "Fehler", err);
                Dialog.Error("Die geplante Aufgabe konnte nicht angelegt werden:" + Environment.NewLine + Environment.NewLine + err +
                             Environment.NewLine + Environment.NewLine + "Häufig: Tool nicht „Als Administrator“ gestartet, oder Konto/Passwort falsch.",
                             "Wartungsfenster nicht geplant");
                StatusText = "Wartungsfenster nicht geplant: " + err;
                return;
            }
            StatusText = $"Wartungsfenster {w.Start:dd.MM. HH:mm} geplant · {w.SummaryText}.";
            Log.Info(StatusText);
        }
        finally
        {
            IsBusy = false;
            RefreshWindows();
        }
    }

    private async Task DeleteWindowAsync()
    {
        if (SelectedWindow is not { } sel) return;
        var planned = sel.Status == WindowStatus.Planned;
        if (!Dialog.Ask(planned
                ? $"Das Wartungsfenster am {sel.Start:dd.MM.yyyy HH:mm} wird gelöscht, die geplante Aufgabe entfernt. Es wird nichts installiert."
                : "Der Eintrag verschwindet aus der Liste. Der Verlauf bleibt.",
                "Wartungsfenster löschen?", "Löschen")) return;
        if (IsDemo)
        {
            _demoWindows.Remove(sel);
            RefreshWindows();
            return;
        }
        IsBusy = true;
        try
        {
            // The window lock serializes delete and run: a run that holds it is never deleted under it, and after the
            // delete a starting run finds no plan (review M9-11)
            using var wl = ServerLock.TryAcquire(MaintenanceWindowStore.LockName(sel.Id));
            if (wl == null)
            {
                Dialog.Warn("Das Wartungsfenster läuft gerade. Löschen erst nach dem Lauf.", "Nicht gelöscht");
                return;
            }
            var w = MaintenanceWindowStore.Load(sel.Id) ?? sel;
            if (w.Status == WindowStatus.Running)
            {
                Dialog.Warn("Das Wartungsfenster ist als „läuft“ markiert. Erst die Liste neu laden.", "Nicht gelöscht");
                return;
            }
            var err = await WindowTaskService.UnregisterAsync(w, _settings);
            if (err != null)
            {
                // The task may still start: keep the file so the run finds its plan and the owner sees it
                Dialog.Error("Die geplante Aufgabe konnte nicht entfernt werden:" + Environment.NewLine + err, "Nicht gelöscht");
                AuditLog.Write("window-deleted", null, $"Fenster {w.Id}", "Fehler", err);
                return;
            }
            // The revocation must be in the history before the plan goes: a restored copy of the file never runs
            if (!AuditLog.Write("window-deleted", null, $"Fenster {w.Id}", "gelöscht", $"Start {w.Start:yyyy-MM-dd HH:mm}"))
            {
                Dialog.Error("Der Widerruf konnte nicht im Verlauf gespeichert werden. Die Aufgabe ist entfernt, der Plan bleibt in der Liste.", "Nicht gelöscht");
                return;
            }
            MaintenanceWindowStore.Delete(w.Id);
            StatusText = $"Wartungsfenster {w.Start:dd.MM. HH:mm} gelöscht.";
        }
        finally
        {
            IsBusy = false;
            RefreshWindows();
        }
    }

    private Task ShowWindowResultAsync()
    {
        if (SelectedWindow is not { } w) return Task.CompletedTask;
        var lines = w.Results.Select(r => new ResultLine(
            r.Outcome == "installed" ? DialogTone.Ok : r.Outcome == "failed" ? DialogTone.Error : DialogTone.Neutral,
            r.Outcome == "installed" ? "Installiert" : (r.Detail ?? r.Outcome), $"{r.Server}: {r.AppId} {r.To}"));
        Dialog.Show(new DialogContent
        {
            Title = $"Wartungsfenster {w.Start:dd.MM.yyyy HH:mm}: {w.StatusText}",
            Subtitle = w.SummaryText + (w.RunStarted is DateTime a ? $" · gelaufen {a:HH:mm}–{w.RunEnded:HH:mm}" : ""),
            Tone = w.Status == WindowStatus.Done ? DialogTone.Ok : DialogTone.Warn,
            Text = w.Error,
            Groups = ResultGroups.Group(lines),
            LogPath = Log.TodayFile,
        });
        return Task.CompletedTask;
    }
}
