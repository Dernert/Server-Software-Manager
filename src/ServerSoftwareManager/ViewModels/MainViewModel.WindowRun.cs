using System.IO;
using System.Linq;
using System.Security.Principal;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.ViewModels;

/// <summary>What InstallAsync needs and returns in a maintenance window run (M9-12).</summary>
public sealed class WindowRunContext
{
    public required MaintenanceWindow Window { get; init; }
    /// <summary>The inventory row chosen for each frozen item (exactly one per item, by reference).</summary>
    public Dictionary<SoftwareEntry, WindowItem> ByEntry { get; } = new(ReferenceEqualityComparer.Instance);
    public List<WindowItemResult> Results { get; } = new();
    /// <summary>M15-05: hosts where an install of this window reported "reboot required".</summary>
    public HashSet<string> RebootNeeded { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Hosts whose Windows update run has no confirmed end (it may still be running): no further change there.</summary>
    public HashSet<string> UpdatesOpen { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Boot time (server UTC) of each ticked reboot host at the start of the run: a later boot means the reboot already happened.</summary>
    public Dictionary<string, DateTime?> BootAtStart { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Private copy per item, verified against that item's frozen hash (re-review M9-12).</summary>
    public Dictionary<SoftwareEntry, (string? Path, string? Error)> Staged { get; } = new(ReferenceEqualityComparer.Instance);
    /// <summary>Private copies of the approved installers (hash checked), deleted after the run.</summary>
    public string StageDir => Path.Combine(MaintenanceWindowStore.Dir, "stage", Window.Id);

    public WindowItem? Find(SoftwareEntry e) => ByEntry.TryGetValue(e, out var i) ? i : null;

    /// <summary>Pure: the frozen identity of an item matches this row (host, app, repo key, target, architecture).</summary>
    public static bool Matches(WindowItem i, ServerInfo s, SoftwareEntry e, string repoKey) =>
        string.Equals(i.Host, s.HostName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(i.AppId, e.AppId ?? e.Name, StringComparison.OrdinalIgnoreCase)
        && i.RepoKey == repoKey && i.To == (e.LatestVersion ?? "")
        && string.Equals(i.Architecture ?? "", e.Architecture ?? "", StringComparison.OrdinalIgnoreCase)
        && i.IsPackage == e.IsPackage
        && (i.From ?? "") == (e.InstalledVersion ?? "");   // the approved source version (re-review M9-12)
}

/// <summary>
/// M9-12: "--window &lt;id&gt;" runs one planned window without a window on screen. The approval is the audit entry
/// "window-planned" with the plan digest; the run claims the window once ("window-start" in the audit), installs only the
/// frozen items with the normal pre-checks, the frozen installer hash (private copy), the per-server lock and the time
/// bounds. Never a reboot (M15-05 adds the ticked one, ADR 0006).
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>Pure: why the approval evidence does not cover this plan, or null.</summary>
    public static string? ApprovalRefusal(MaintenanceWindow w, IReadOnlyList<AuditEntry> planned, IReadOnlyList<AuditEntry> started, string runAs,
        IReadOnlyList<AuditEntry>? deleted = null)
    {
        // A deleted window stays revoked, also when an old copy of its plan file comes back (re-review M9-11)
        if (deleted is { Count: > 0 }) return "laut Verlauf gelöscht: Freigabe zurückgezogen";
        var digest = MaintenanceWindowStore.Digest(w);
        if (!string.Equals(digest, w.PlanDigest, StringComparison.OrdinalIgnoreCase)) return "Plan-Datei geändert seit der Freigabe";
        if (!planned.Any(e => e.Result == "bestätigt" && (e.Detail ?? "").Contains("Plan " + digest, StringComparison.OrdinalIgnoreCase)))
            return "keine Freigabe für diesen Plan im Verlauf";
        if (started.Count > 0) return "laut Verlauf schon gestartet: kein zweiter Lauf";
        if (!string.Equals(runAs, w.Account, StringComparison.OrdinalIgnoreCase)) return $"läuft als {runAs}, freigegeben für {w.Account}";
        return null;
    }

    public async Task<int> RunWindowAsync(string id)
    {
        if (IsDemo)
        {
            Log.Error("Wartungsfenster: im Demo-Modus nicht ausführbar");
            return CliOptions.ExitNotRun;
        }
        // Run and delete exclude each other; the plan is read again under the lock
        using var windowLock = ServerLock.TryAcquire(MaintenanceWindowStore.LockName(id));
        if (windowLock == null)
        {
            Log.Error($"Wartungsfenster {id}: gesperrt (läuft schon oder wird gerade gelöscht) – nichts installiert");
            return CliOptions.ExitNotRun;
        }
        var w = MaintenanceWindowStore.Load(id);
        if (w == null)
        {
            Log.Error($"Wartungsfenster {id}: nicht gefunden (gelöscht?) – nichts installiert");
            return CliOptions.ExitNotRun;
        }
        var now = DateTime.Now;
        string? refuse = MaintenanceWindowStore.RunRefusal(w, now);
        if (refuse == null)
        {
            // A GUI append between reading the lines and the anchor can look like a mismatch: try again shortly
            var chain = AuditLog.Default.Verify();
            for (var i = 0; i < 3 && !chain.Ok; i++) { await Task.Delay(500); chain = AuditLog.Default.Verify(); }
            if (!chain.Ok) refuse = "Verlauf (Audit-Log) beschädigt: " + chain.Message;
        }
        if (refuse == null)
        {
            var target = $"Fenster {id}";
            var planned = AuditLog.Default.Find(e => e.Action == "window-planned" && e.Target == target);
            var started = AuditLog.Default.Find(e => e.Action == "window-start" && e.Target == target && e.Result == "gestartet");
            using var me = WindowsIdentity.GetCurrent();
            var deleted = AuditLog.Default.Find(e => e.Action == "window-deleted" && e.Target == target && e.Result == "gelöscht");
            refuse = ApprovalRefusal(w, planned, started, me.Name, deleted);
        }
        if (refuse != null)
        {
            Log.Error($"Wartungsfenster {id}: {refuse} – nichts installiert");
            if (w.Status == WindowStatus.Planned && now > w.LatestEnd) { w.Status = WindowStatus.Missed; w.Error = refuse; MaintenanceWindowStore.Save(w); }
            AuditLog.Write("window-start", null, $"Fenster {id}", "abgelehnt", refuse);
            return CliOptions.ExitNotRun;
        }
        // The claim: once this entry is written the window never runs again, whatever the file says
        if (!AuditLog.Write("window-start", null, $"Fenster {id}", "gestartet",
                $"Plan {w.PlanDigest} · {w.ServerCount} Server, {w.Items.Count} Software, {w.Updates.Count} Windows Updates, Neustart {w.RebootHosts.Count}, bis {w.LatestEnd:HH:mm}"))
        {
            Log.Error($"Wartungsfenster {id}: Verlauf nicht schreibbar – nichts installiert");
            return CliOptions.ExitNotRun;
        }
        w.Status = WindowStatus.Running;
        w.RunStarted = now;
        MaintenanceWindowStore.Save(w);

        var ctx = new WindowRunContext { Window = w };
        var reportError = (string?)null;
        var held = new List<ServerLock>();
        try
        {
            // Started up to 5 minutes early: wait, never change anything before the start (review M9-12)
            if (w.Start > DateTime.Now) await Task.Delay(w.Start - DateTime.Now);

            var hosts = w.Items.Select(i => i.Host).Concat(w.Updates.Select(u => u.Host)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var servers = Servers.Where(s => hosts.Contains(s.HostName, StringComparer.OrdinalIgnoreCase)).ToList();
            bool Known(string host) => servers.Any(s => string.Equals(s.HostName, host, StringComparison.OrdinalIgnoreCase));
            foreach (var i in w.Items.Where(i => !Known(i.Host))) ctx.Results.Add(Skip(i, "Server nicht mehr in der Liste"));
            foreach (var u in w.Updates.Where(u => !Known(u.Host))) ctx.Results.Add(SkipUpdate(u, "Server nicht mehr in der Liste"));

            // Each server is held from the scan to the end of the reboot wait: no GUI install, update or reboot lands
            // between the scan and the window's own steps (final review M9-12, M15-05)
            foreach (var s in servers.ToList())
            {
                if (ServerLock.Hold(s.HostName) is { } l) { held.Add(l); continue; }
                const string busy = "anderer Lauf ändert diesen Server gerade (GUI, Neustart oder zweites Tool)";
                foreach (var i in w.Items.Where(i => Same(i.Host, s))) ctx.Results.Add(Skip(i, busy));
                foreach (var u in w.Updates.Where(u => Same(u.Host, s))) ctx.Results.Add(SkipUpdate(u, busy));
                servers.Remove(s);
            }

            // Current state first. Only a server this scan read completely counts: its own OS (never a client) and its
            // installed versions, not the stored copy (review M9-12)
            var scanStart = DateTime.Now;
            if (servers.Count > 0) await ScanAsync(servers, recheckAll: true);
            var eligible = new List<ServerInfo>();
            foreach (var s in servers)
            {
                // The OS must come from this scan of the server itself, not from AD (re-review M9-12)
                var fresh = s.ScanError == null && s.LastScan >= scanStart && s.SysInfo is { IsFull: true } si && si.Collected >= scanStart
                            && !string.IsNullOrWhiteSpace(si.OsCaption);
                var why = !fresh ? "Server nicht vollständig gescannt (WinRM und Serverdoku nötig)"
                    : !s.SysInfo!.OsCaption!.Contains("Server", StringComparison.OrdinalIgnoreCase) ? "kein Server laut Scan"
                    : s.IsClient ? "Client laut Scan" : ChangeGate.Refusal(s);
                if (why == null) { eligible.Add(s); continue; }
                foreach (var i in w.Items.Where(i => Same(i.Host, s))) ctx.Results.Add(Skip(i, why));
                foreach (var u in w.Updates.Where(u => Same(u.Host, s))) ctx.Results.Add(SkipUpdate(u, why));
            }
            // The reference for "already rebooted since the start" (ADR 0006, final review M15-05)
            foreach (var s in eligible.Where(s => w.RebootHosts.Contains(s.HostName, StringComparer.OrdinalIgnoreCase)))
                ctx.BootAtStart[s.HostName] = await RebootService.ReadBootAsync(s, _settings, _cred);

            // 1. Windows updates (M15-05), via the SYSTEM task of M15-03; then 2. software
            await RunWindowUpdatesAsync(ctx, eligible);
            // A Windows update run without a confirmed end may still be active on the server: nothing else changes it
            foreach (var s in eligible.Where(s => ctx.UpdatesOpen.Contains(s.HostName)).ToList())
            {
                foreach (var i in w.Items.Where(i => Same(i.Host, s))) ctx.Results.Add(Skip(i, "Windows-Update-Installation ohne bestätigtes Ende – Server nicht weiter geändert"));
                eligible.Remove(s);
            }
            // An earlier update task of this tool (lost response, also from the GUI) may still run: no software beside it
            // (final review M15-05)
            foreach (var s in eligible.Where(s => w.Items.Any(i => Same(i.Host, s))).ToList())
            {
                var busy = await RebootService.CheckAsync(s, _settings, _cred, CancellationToken.None);
                if (busy.WuBusy == false) continue;
                foreach (var i in w.Items.Where(i => Same(i.Host, s))) ctx.Results.Add(Skip(i, "Update-Installation des Tools läuft auf dem Server oder nicht prüfbar"));
                eligible.Remove(s);
            }

            var request = new List<(ServerInfo Server, List<SoftwareEntry> Items)>();
            foreach (var s in eligible)
            {
                var list = new List<SoftwareEntry>();
                foreach (var i in w.Items.Where(i => Same(i.Host, s)))
                {
                    var rows = s.Software.Where(x => x.AppId != null || x.IsPackage).Where(x => WindowRunContext.Matches(i, s, x, RepoKey(x, false))).ToList();
                    if (rows.Count == 1 && rows[0].CanUpdate && !ctx.ByEntry.ContainsKey(rows[0]))
                    {
                        ctx.ByEntry[rows[0]] = i;
                        list.Add(rows[0]);
                        continue;
                    }
                    var installed = s.Software.Any(x => string.Equals(x.AppId ?? x.Name, i.AppId, StringComparison.OrdinalIgnoreCase) && x.InstalledVersion == i.To);
                    ctx.Results.Add(Skip(i, rows.Count > 1 ? "nicht eindeutig (mehrere Installationen passen)"
                        : installed ? "schon auf der Zielversion" : "Stand geändert seit der Planung (Version, Zuordnung)"));
                }
                if (list.Count > 0) request.Add((s, list));
            }
            if (request.Count > 0) await InstallAsync(request, window: ctx);

            // Every frozen item has exactly one result line
            foreach (var i in w.Items.Where(i => !ctx.Results.Any(r => r.ItemId == i.ItemId)))
                ctx.Results.Add(Skip(i, "nicht ausgeführt (Grund im Log)"));
            foreach (var u in w.Updates.Where(u => !ctx.Results.Any(r => r.ItemId == u.ItemId)))
                ctx.Results.Add(SkipUpdate(u, "nicht ausgeführt (Grund im Log)"));

            // 3. Reboot (ADR 0006): only ticked servers, only when a reboot is pending, one after another
            foreach (var s in eligible.Where(s => w.RebootHosts.Contains(s.HostName, StringComparer.OrdinalIgnoreCase)))
                ctx.Results.Add(await RebootForWindowAsync(ctx, s));
            // A ticked server left out above still gets its line (final review M15-05)
            foreach (var h in w.RebootHosts.Where(h => !ctx.Results.Any(r => r.ItemId == RebootItemId(h))))
                ctx.Results.Add(new WindowItemResult { ItemId = RebootItemId(h), Server = w.Items.FirstOrDefault(i => Same(i.Host, h))?.Server
                    ?? w.Updates.FirstOrDefault(u => Same(u.Host, h))?.Server ?? h, AppId = "Neustart", To = "", Outcome = "skipped",
                    Detail = "kein Neustart: Server im Fenster übersprungen (Grund bei den Paketen)" });

            w.Results = ctx.Results;
            w.Status = ctx.Results.All(r => r.Outcome is "installed" or "rebooted" or "not-needed") ? WindowStatus.Done : WindowStatus.DoneWithErrors;
        }
        catch (Exception ex)
        {
            Log.Error($"Wartungsfenster {id} abgebrochen", ex);
            w.Results = ctx.Results;
            w.Status = WindowStatus.Failed;
            w.Error = ex.Message.Split('\n')[0].Trim();
        }
        finally
        {
            foreach (var l in held) l.Dispose();
            try { if (Directory.Exists(ctx.StageDir)) Directory.Delete(ctx.StageDir, recursive: true); }
            catch (Exception ex) { Log.Error("Wartungsfenster: Kopien nicht gelöscht", ex); }
        }
        try { ReportService.Write(Servers.ToList(), DomainText, _settings.ReportEventMessages); }
        catch (Exception ex)
        {
            Log.Error("Report nach Wartungsfenster", ex);
            reportError = "Report nicht geschrieben: " + ex.Message.Split('\n')[0].Trim();
            w.Error = w.Error == null ? reportError : w.Error + " · " + reportError;
            if (w.Status == WindowStatus.Done) w.Status = WindowStatus.DoneWithErrors;
        }
        w.RunEnded = DateTime.Now;
        MaintenanceWindowStore.Save(w);
        var ok = w.Results.Count(r => r.Outcome == "installed");
        AuditLog.Write("window-end", null, $"Fenster {id}", w.StatusText, $"{ok} von {w.TotalCount} installiert" + (w.Error != null ? " · " + w.Error : ""));
        Log.Info($"Wartungsfenster {id}: {w.StatusText}, {ok} von {w.TotalCount} installiert");
        return w.Status == WindowStatus.Done ? CliOptions.ExitOk : w.Status == WindowStatus.Failed ? CliOptions.ExitNotRun : CliOptions.ExitPartial;
    }

    private static bool Same(string host, ServerInfo s) => Same(host, s.HostName);
    private static bool Same(string host, string other) => string.Equals(host, other, StringComparison.OrdinalIgnoreCase);
    private static string RebootItemId(string host) => "reboot-" + host.ToLowerInvariant();

    /// <summary>
    /// M15-05: the frozen Windows updates per server through the M15-03 service (SYSTEM task, by update ID only, never a
    /// EULA, never a reboot). Pre-check as in M15-03: a pending reboot or too little disk skips the server's updates.
    /// No server starts after the latest end.
    /// </summary>
    private async Task RunWindowUpdatesAsync(WindowRunContext ctx, List<ServerInfo> eligible)
    {
        var w = ctx.Window;
        var jobs = new List<UpdateInstallJob>();
        var opt = new PreInstallOptions { MinFreeBytes = (long)(Math.Max(0, _settings.MinFreeGb) * 1073741824) };
        foreach (var s in eligible)
        {
            var ups = w.Updates.Where(u => Same(u.Host, s)).ToList();
            if (ups.Count == 0) continue;
            string? why = DateTime.Now > w.LatestEnd ? "nach „Spätestens bis“ nicht mehr begonnen" : UpdateInstallService.TargetSkipReason(s, false, LocalHost.IsElevated);
            if (why == null)
            {
                var size = s.WindowsUpdates?.Updates.Where(m => ups.Any(u => string.Equals(u.UpdateId, m.UpdateId, StringComparison.OrdinalIgnoreCase))).Sum(m => m.SizeBytes) ?? 0;
                var facts = await PreInstallCheck.CollectAsync(s, Array.Empty<string>(), _settings, _cred, CancellationToken.None);
                var d = UpdateInstallService.Precheck(facts, size, opt);
                if (!d.Install) why = d.Reason ?? "Prüfung vor der Installation fehlgeschlagen";
            }
            if (why != null)
            {
                foreach (var u in ups) ctx.Results.Add(SkipUpdate(u, why));
                AuditLog.Write("updates-install-skip", s.Name, string.Join(", ", ups.Select(u => u.Kb)), "übersprungen", $"Wartungsfenster {w.Id}: {why}");
                continue;
            }
            jobs.Add(new UpdateInstallJob(s, ups.Select(u => new MissingUpdate { UpdateId = u.UpdateId, Kb = u.Kb, Title = u.Title }).ToList()));
        }
        if (jobs.Count == 0) return;
        foreach (var j in jobs)
            AuditLog.Write("updates-install-approved", j.Server.Name, string.Join(", ", j.Updates.Select(u => u.Kb)), "bestätigt",
                $"Wartungsfenster {w.Id}, geplant {w.Created:yyyy-MM-dd HH:mm} von {w.CreatedBy}");

        var results = new List<UpdateInstallResult>();
        var progress = new Progress<UpdateInstallResult>(r => { lock (results) results.Add(r); });
        await UpdateInstallService.InstallAsync(jobs, _settings, _cred, progress, CancellationToken.None, w.LatestEnd);
        while (true) { lock (results) if (results.Count >= jobs.Count) break; await Task.Delay(50); }

        foreach (var r in results)
        {
            var ups = w.Updates.Where(u => Same(u.Host, r.Server)).ToList();
            AuditLog.Write("updates-install", r.Server.Name, string.Join(", ", ups.Select(u => u.Kb)),
                r.NotStarted ? "nicht ausgeführt" : r.Pending ? "offen" : r.Error != null ? "Fehler" : $"{r.InstalledCount}/{r.Items.Count} installiert" + (r.RebootRequired ? ", Neustart nötig" : ""),
                $"Wartungsfenster {w.Id} · " + (r.RunId != null ? $"Lauf {r.RunId} · " : "") + (r.Error ?? string.Join("; ", r.Items.Select(i => $"{i.Kb}: {i.Outcome}"))));
            if (r.RunId != null && !r.Pending) UpdateInstallService.MarkLateSeen(r.RunId);
            foreach (var late in r.Late.Where(l => !UpdateInstallService.IsLateSeen(l.Run)))
            {
                AuditLog.Write("updates-install-late", r.Server.Name, $"Lauf {late.Run}", "nachgetragen", late.Text);
                UpdateInstallService.MarkLateSeen(late.Run);
            }
            if (r.RebootRequired || r.Items.Any(i => i.Outcome == UpdateOutcome.InstalledReboot)) ctx.RebootNeeded.Add(r.Server.HostName);
            if (r.Pending) ctx.UpdatesOpen.Add(r.Server.HostName);
            foreach (var u in ups)
            {
                var item = r.Items.FirstOrDefault(i => string.Equals(i.Id, u.UpdateId, StringComparison.OrdinalIgnoreCase));
                var (outcome, detail) = item?.Outcome switch
                {
                    UpdateOutcome.Installed => ("installed", (string?)null),
                    UpdateOutcome.InstalledReboot => ("installed", "Neustart nötig"),
                    UpdateOutcome.Failed => ("failed", item.Detail),
                    UpdateOutcome.Unknown => ("failed", "Ergebnis offen: " + (item.Detail ?? r.Error)),
                    UpdateOutcome.Eula => ("skipped", "Lizenzbestätigung nötig (das Tool bestätigt keine Lizenz)"),
                    UpdateOutcome.NotOffered => ("skipped", item.Detail ?? "nicht mehr angeboten (schon installiert?)"),
                    UpdateOutcome.NotRun => ("skipped", item.Detail ?? r.Error),
                    _ => ("failed", r.Error ?? "kein Ergebnis"),
                };
                ctx.Results.Add(new WindowItemResult { ItemId = u.ItemId, Server = u.Server, AppId = u.Kb.Length > 0 ? u.Kb : u.Title, To = "Windows Update", Outcome = outcome, Detail = detail });
            }
        }
    }

    /// <summary>
    /// M15-05 / ADR 0006: restart a ticked server only when a reboot is pending, through the M15-04 checks (identity
    /// and busy check on the server, 60 s warning, event-log comment). Holds the server lock until the server is back.
    /// Never after the latest end.
    /// </summary>
    private async Task<WindowItemResult> RebootForWindowAsync(WindowRunContext ctx, ServerInfo s)
    {
        var w = ctx.Window;
        WindowItemResult R(string outcome, string detail) =>
            new() { ItemId = RebootItemId(s.HostName), Server = s.Name, AppId = "Neustart", To = "", Outcome = outcome, Detail = detail };
        var facts = await PreInstallCheck.CollectAsync(s, Array.Empty<string>(), _settings, _cred, CancellationToken.None);
        // Pending now (registry) or required by this window (3010, WUA); the second only while the server has not booted
        // since the start of the run (checked below against the answering machine)
        var byWindow = facts.RebootPending != true && ctx.RebootNeeded.Contains(s.HostName);
        var pending = facts.RebootPending == true || byWindow;
        if (!pending)
            return R(facts.RebootPending == null ? "skipped" : "not-needed",
                facts.RebootPending == null ? "Neustart-Status nicht prüfbar: kein Neustart" : "kein Neustart nötig");
        string? why = DateTime.Now > w.LatestEnd ? "Neustart nötig, aber „Spätestens bis“ vorbei – von Hand neu starten"
            : RebootService.TargetRefusal(s, _rebootHosts.Contains(s.HostName));
        using var sl = why == null ? ServerLock.TryAcquire(s.HostName) : null;
        if (why == null && sl == null) why = "anderer Lauf ändert diesen Server gerade";
        RebootCheck? check = null;
        if (why == null)
        {
            check = await RebootService.CheckAsync(s, _settings, _cred, CancellationToken.None);
            why = RebootService.BusyReason(check, Environment.MachineName);
        }
        // The window's own requirement is used up by any boot since the start (installer 1641, someone else): no second reboot
        if (why == null && byWindow
            && !(ctx.BootAtStart.GetValueOrDefault(s.HostName) is DateTime b0 && check!.Boot is DateTime b1 && Math.Abs((b1 - b0).TotalMinutes) < 1))
            return R("not-needed", "seit Fensterbeginn schon neu gestartet (oder Startzeit nicht lesbar), kein Neustart ausstehend");
        if (why != null)
        {
            AuditLog.Write("reboot", s.Name, $"Wartungsfenster {w.Id}", "abgelehnt", why);
            return R("skipped", why);
        }
        if (!AuditLog.Write("reboot-approved", s.Name, $"Rechner {check!.Name}", "bestätigt",
                $"Wartungsfenster {w.Id}, Neustart danach angehakt (ADR 0006), geplant {w.Created:yyyy-MM-dd HH:mm} von {w.CreatedBy}"))
            return R("skipped", "Verlauf nicht schreibbar: kein Neustart");
        // The check and the audit take time: the deadline again right before the request, and on the server (final review)
        if (DateTime.Now > w.LatestEnd)
        {
            AuditLog.Write("reboot", s.Name, $"Wartungsfenster {w.Id}", "abgelehnt", "„Spätestens bis“ vorbei");
            return R("skipped", "Neustart nötig, aber „Spätestens bis“ vorbei – von Hand neu starten");
        }
        var requestedLocal = DateTime.UtcNow;
        var req = await RebootService.RequestAsync(s, Environment.UserName + " Wartungsfenster", check.Name!, _settings, _cred, w.LatestEnd);
        if (!req.Ok && !req.Uncertain)
        {
            AuditLog.Write("reboot", s.Name, $"Wartungsfenster {w.Id}", req.Refused ? "abgelehnt" : "Fehler", req.Error);
            return R(req.Refused ? "skipped" : "failed", req.Error ?? "Neustart nicht angefordert");
        }
        AuditLog.Write("reboot", s.Name, $"Wartungsfenster {w.Id}", req.Ok ? "angefordert" : "offen", req.Error ?? RebootService.Comment(Environment.UserName + " Wartungsfenster"));
        var result = RebootWait.Waiting;
        while (result == RebootWait.Waiting)
        {
            await Task.Delay(TimeSpan.FromSeconds(RebootService.PollSeconds));
            var boot = await RebootService.ReadBootAsync(s, _settings, _cred);
            result = RebootService.Evaluate(req.ServerUtc, check.Boot, requestedLocal, DateTime.UtcNow, boot);
        }
        var minutes = Math.Round((DateTime.UtcNow - requestedLocal).TotalMinutes);
        AuditLog.Write("reboot", s.Name, $"Wartungsfenster {w.Id}", result == RebootWait.Back ? "wieder online" : "nicht zurück",
            result == RebootWait.Back ? $"nach {minutes} min" : $"nach {RebootService.WaitMinutes} min keine neue Startzeit");
        return result == RebootWait.Back ? R("rebooted", $"neu gestartet, wieder online nach {minutes} min")
            : R("failed", $"nach {RebootService.WaitMinutes} min nicht zurück – bitte prüfen");
    }

    private static WindowItemResult SkipUpdate(WindowUpdate u, string why) =>
        new() { ItemId = u.ItemId, Server = u.Server, AppId = u.Kb.Length > 0 ? u.Kb : u.Title, To = "Windows Update", Outcome = "skipped", Detail = why };

    /// <summary>
    /// Copies the installer into the window's stage folder. The copy is used when its SHA256 is the frozen one and the
    /// copy itself passes the signature rule (valid signature, or no signature at all with the unsigned approval);
    /// the checks are on the bytes that are transferred, not on the repo file (final review M9-12).
    /// </summary>
    private static (string? Path, string? Error) StageInstaller(string stageDir, string source, string frozenSha, bool allowUnsigned, bool requireSignature)
    {
        try
        {
            var dir = Path.Combine(stageDir, Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var copy = Path.Combine(dir, Path.GetFileName(source));
            File.Copy(source, copy);
            string? why = !string.Equals(MaintenanceWindowStore.Sha256Of(copy), frozenSha, StringComparison.OrdinalIgnoreCase)
                ? "Installer im Repo nicht der beim Planen bestätigte (SHA256)" : null;
            if (why == null && requireSignature && Authenticode.Verify(copy) is { Valid: false } sig && !(allowUnsigned && sig.NoSignature))
                why = $"{sig.Message} – Kopie des Installers gesperrt";
            if (why == null) return (copy, null);
            File.Delete(copy);
            return (null, why);
        }
        catch (Exception ex)
        {
            Log.Error($"Wartungsfenster: Installer {source} nicht kopiert", ex);
            return (null, "Installer nicht kopiert: " + ex.Message.Split('\n')[0].Trim());
        }
    }

    private WindowItemResult WindowLine(WindowRunContext ctx, ServerInfo s, SoftwareEntry e, string outcome, string? detail)
    {
        var i = ctx.Find(e);
        return new() { ItemId = i?.ItemId ?? "", Server = s.Name, AppId = e.AppId ?? e.Name, To = e.LatestVersion ?? "", Outcome = outcome, Detail = detail };
    }

    private static WindowItemResult Skip(WindowItem i, string why) =>
        new() { ItemId = i.ItemId, Server = i.Server, AppId = i.AppId, To = i.To, Outcome = "skipped", Detail = why };
}
