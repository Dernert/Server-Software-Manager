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
    /// <summary>Audit target of a window. Entries written before F-22 use the German "Fenster" prefix.</summary>
    internal static bool IsWindowTarget(string? target, string id) => target == $"Window {id}" || target == $"Fenster {id}";

    /// <summary>Pure: why the approval evidence does not cover this plan, or null.</summary>
    public static string? ApprovalRefusal(MaintenanceWindow w, IReadOnlyList<AuditEntry> planned, IReadOnlyList<AuditEntry> started, string runAs,
        IReadOnlyList<AuditEntry>? deleted = null)
    {
        // A deleted window stays revoked, also when an old copy of its plan file comes back (re-review M9-11)
        if (deleted is { Count: > 0 }) return "deleted according to the history: approval withdrawn";
        var digest = MaintenanceWindowStore.Digest(w);
        if (!string.Equals(digest, w.PlanDigest, StringComparison.OrdinalIgnoreCase)) return "plan file changed since the approval";
        if (!planned.Any(e => e.Result is "confirmed" or "bestätigt" && (e.Detail ?? "").Contains("Plan " + digest, StringComparison.OrdinalIgnoreCase)))
            return "no approval for this plan in the history";
        if (started.Count > 0) return "already started according to the history: no second run";
        if (!string.Equals(runAs, w.Account, StringComparison.OrdinalIgnoreCase)) return $"runs as {runAs}, approved for {w.Account}";
        return null;
    }

    public async Task<int> RunWindowAsync(string id)
    {
        if (IsDemo)
        {
            Log.Error("Maintenance window: cannot run in demo mode");
            return CliOptions.ExitNotRun;
        }
        var target = $"Window {id}";
        // Run and delete exclude each other; the plan is read again under the lock
        using var windowLock = ServerLock.TryAcquire(MaintenanceWindowStore.LockName(id));
        if (windowLock == null)
        {
            Log.Error($"Maintenance window {id}: locked (already running or being deleted) – nothing installed");
            return CliOptions.ExitNotRun;
        }
        var w = MaintenanceWindowStore.Load(id);
        if (w == null)
        {
            Log.Error($"Maintenance window {id}: not found (deleted?) – nothing installed");
            return CliOptions.ExitNotRun;
        }
        var now = DateTime.Now;
        string? refuse = MaintenanceWindowStore.RunRefusal(w, now);
        if (refuse == null)
        {
            // A GUI append between reading the lines and the anchor can look like a mismatch: try again shortly
            var chain = AuditLog.Default.Verify();
            for (var i = 0; i < 3 && !chain.Ok; i++) { await Task.Delay(500); chain = AuditLog.Default.Verify(); }
            if (!chain.Ok) refuse = "History (audit log) damaged: " + chain.Message;
        }
        if (refuse == null)
        {
            var planned = AuditLog.Default.Find(e => e.Action == "window-planned" && IsWindowTarget(e.Target, id));
            var started = AuditLog.Default.Find(e => e.Action == "window-start" && IsWindowTarget(e.Target, id) && e.Result is "started" or "gestartet");
            using var me = WindowsIdentity.GetCurrent();
            var deleted = AuditLog.Default.Find(e => e.Action == "window-deleted" && IsWindowTarget(e.Target, id) && e.Result is "deleted" or "gelöscht");
            refuse = ApprovalRefusal(w, planned, started, me.Name, deleted);
        }
        if (refuse != null)
        {
            Log.Error($"Maintenance window {id}: {refuse} – nothing installed");
            if (w.Status == WindowStatus.Planned && now > w.LatestEnd) { w.Status = WindowStatus.Missed; w.Error = refuse; MaintenanceWindowStore.Save(w); }
            AuditLog.Write("window-start", null, $"Window {id}", "refused", refuse);
            return CliOptions.ExitNotRun;
        }
        // The claim: once this entry is written the window never runs again, whatever the file says
        if (!AuditLog.Write("window-start", null, target, "started",
                $"Plan {w.PlanDigest} · {w.ServerCount} servers, {w.Items.Count} software, {w.Updates.Count} Windows Updates, restart {w.RebootHosts.Count}, until {w.LatestEnd:HH:mm}"))
        {
            Log.Error($"Maintenance window {id}: history not writable – nothing installed");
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
            foreach (var i in w.Items.Where(i => !Known(i.Host))) ctx.Results.Add(Skip(i, "server no longer in the list"));
            foreach (var u in w.Updates.Where(u => !Known(u.Host))) ctx.Results.Add(SkipUpdate(u, "server no longer in the list"));

            // Each server is held from the scan to the end of the reboot wait: no GUI install, update or reboot lands
            // between the scan and the window's own steps (final review M9-12, M15-05)
            foreach (var s in servers.ToList())
            {
                if (ServerLock.Hold(s.HostName) is { } l) { held.Add(l); continue; }
                const string busy = "another run is changing this server right now (GUI, restart or second tool)";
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
                var why = !fresh ? "server not fully scanned (WinRM and server documentation needed)"
                    : !s.SysInfo!.OsCaption!.Contains("Server", StringComparison.OrdinalIgnoreCase) ? "not a server according to the scan"
                    : s.IsClient ? "client according to the scan" : ChangeGate.Refusal(s);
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
                foreach (var i in w.Items.Where(i => Same(i.Host, s))) ctx.Results.Add(Skip(i, "Windows Update installation without a confirmed end – server not changed further"));
                eligible.Remove(s);
            }
            // An earlier update task of this tool (lost response, also from the GUI) may still run: no software beside it
            // (final review M15-05)
            foreach (var s in eligible.Where(s => w.Items.Any(i => Same(i.Host, s))).ToList())
            {
                var busy = await RebootService.CheckAsync(s, _settings, _cred, CancellationToken.None);
                if (busy.WuBusy == false) continue;
                foreach (var i in w.Items.Where(i => Same(i.Host, s))) ctx.Results.Add(Skip(i, "the tool's update installation is running on the server, or cannot be checked"));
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
                    ctx.Results.Add(Skip(i, rows.Count > 1 ? "not unique (several installations match)"
                        : installed ? "already on the target version" : "state changed since planning (version, mapping)"));
                }
                if (list.Count > 0) request.Add((s, list));
            }
            if (request.Count > 0) await InstallAsync(request, window: ctx);

            // Every frozen item has exactly one result line
            foreach (var i in w.Items.Where(i => !ctx.Results.Any(r => r.ItemId == i.ItemId)))
                ctx.Results.Add(Skip(i, "not run (reason in the log)"));
            foreach (var u in w.Updates.Where(u => !ctx.Results.Any(r => r.ItemId == u.ItemId)))
                ctx.Results.Add(SkipUpdate(u, "not run (reason in the log)"));

            // 3. Reboot (ADR 0006): only ticked servers, only when a reboot is pending, one after another
            foreach (var s in eligible.Where(s => w.RebootHosts.Contains(s.HostName, StringComparer.OrdinalIgnoreCase)))
                ctx.Results.Add(await RebootForWindowAsync(ctx, s));
            // A ticked server left out above still gets its line (final review M15-05)
            foreach (var h in w.RebootHosts.Where(h => !ctx.Results.Any(r => r.ItemId == RebootItemId(h))))
                ctx.Results.Add(new WindowItemResult { ItemId = RebootItemId(h), Server = w.Items.FirstOrDefault(i => Same(i.Host, h))?.Server
                    ?? w.Updates.FirstOrDefault(u => Same(u.Host, h))?.Server ?? h, AppId = "Restart", To = "", Outcome = "skipped",
                    Detail = "no restart: server skipped in the window (reason at the packages)" });

            w.Results = ctx.Results;
            w.Status = ctx.Results.All(r => r.Outcome is "installed" or "rebooted" or "not-needed") ? WindowStatus.Done : WindowStatus.DoneWithErrors;
        }
        catch (Exception ex)
        {
            Log.Error($"Maintenance window {id} stopped", ex);
            w.Results = ctx.Results;
            w.Status = WindowStatus.Failed;
            w.Error = ex.Message.Split('\n')[0].Trim();
        }
        finally
        {
            foreach (var l in held) l.Dispose();
            try { if (Directory.Exists(ctx.StageDir)) Directory.Delete(ctx.StageDir, recursive: true); }
            catch (Exception ex) { Log.Error("Maintenance window: copies not deleted", ex); }
        }
        try { ReportService.Write(Servers.ToList(), DomainText, _settings.ReportEventMessages); }
        catch (Exception ex)
        {
            Log.Error("Report after maintenance window", ex);
            reportError = "Report not written: " + ex.Message.Split('\n')[0].Trim();
            w.Error = w.Error == null ? reportError : w.Error + " · " + reportError;
            if (w.Status == WindowStatus.Done) w.Status = WindowStatus.DoneWithErrors;
        }
        w.RunEnded = DateTime.Now;
        MaintenanceWindowStore.Save(w);
        var ok = w.Results.Count(r => r.Outcome == "installed");
        AuditLog.Write("window-end", null, target, w.StatusText, $"{ok} of {w.TotalCount} installed" + (w.Error != null ? " · " + w.Error : ""));
        Log.Info($"Maintenance window {id}: {w.StatusText}, {ok} of {w.TotalCount} installed");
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
            string? why = DateTime.Now > w.LatestEnd ? "not started after “Latest start”" : UpdateInstallService.TargetSkipReason(s, false, LocalHost.IsElevated);
            if (why == null)
            {
                var size = s.WindowsUpdates?.Updates.Where(m => ups.Any(u => string.Equals(u.UpdateId, m.UpdateId, StringComparison.OrdinalIgnoreCase))).Sum(m => m.SizeBytes) ?? 0;
                var facts = await PreInstallCheck.CollectAsync(s, Array.Empty<string>(), _settings, _cred, CancellationToken.None);
                var d = UpdateInstallService.Precheck(facts, size, opt);
                if (!d.Install) why = d.Reason ?? "pre-install check failed";
            }
            if (why != null)
            {
                foreach (var u in ups) ctx.Results.Add(SkipUpdate(u, why));
                AuditLog.Write("updates-install-skip", s.Name, string.Join(", ", ups.Select(u => u.Kb)), "skipped", $"Maintenance window {w.Id}: {why}");
                continue;
            }
            jobs.Add(new UpdateInstallJob(s, ups.Select(u => new MissingUpdate { UpdateId = u.UpdateId, Kb = u.Kb, Title = u.Title }).ToList()));
        }
        if (jobs.Count == 0) return;
        foreach (var j in jobs)
            AuditLog.Write("updates-install-approved", j.Server.Name, string.Join(", ", j.Updates.Select(u => u.Kb)), "confirmed",
                $"Maintenance window {w.Id}, planned {w.Created:yyyy-MM-dd HH:mm} by {w.CreatedBy}");

        var results = new List<UpdateInstallResult>();
        var progress = new Progress<UpdateInstallResult>(r => { lock (results) results.Add(r); });
        await UpdateInstallService.InstallAsync(jobs, _settings, _cred, progress, CancellationToken.None, w.LatestEnd);
        while (true) { lock (results) if (results.Count >= jobs.Count) break; await Task.Delay(50); }

        foreach (var r in results)
        {
            var ups = w.Updates.Where(u => Same(u.Host, r.Server)).ToList();
            AuditLog.Write("updates-install", r.Server.Name, string.Join(", ", ups.Select(u => u.Kb)),
                r.NotStarted ? "not run" : r.Pending ? "open" : r.Error != null ? "error" : $"{r.InstalledCount}/{r.Items.Count} installed" + (r.RebootRequired ? ", restart needed" : ""),
                $"Maintenance window {w.Id} · " + (r.RunId != null ? $"Run {r.RunId} · " : "") + (r.Error ?? string.Join("; ", r.Items.Select(i => $"{i.Kb}: {i.Outcome}"))));
            if (r.RunId != null && !r.Pending) UpdateInstallService.MarkLateSeen(r.RunId);
            foreach (var late in r.Late.Where(l => !UpdateInstallService.IsLateSeen(l.Run)))
            {
                AuditLog.Write("updates-install-late", r.Server.Name, $"Run {late.Run}", "added later", late.Text);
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
                    UpdateOutcome.InstalledReboot => ("installed", "restart needed"),
                    UpdateOutcome.Failed => ("failed", item.Detail),
                    UpdateOutcome.Unknown => ("failed", "Result open: " + (item.Detail ?? r.Error)),
                    UpdateOutcome.Eula => ("skipped", "license acceptance needed (the tool accepts no license)"),
                    UpdateOutcome.NotOffered => ("skipped", item.Detail ?? "no longer offered (already installed?)"),
                    UpdateOutcome.NotRun => ("skipped", item.Detail ?? r.Error),
                    _ => ("failed", r.Error ?? "no result"),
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
            new() { ItemId = RebootItemId(s.HostName), Server = s.Name, AppId = "Restart", To = "", Outcome = outcome, Detail = detail };
        var facts = await PreInstallCheck.CollectAsync(s, Array.Empty<string>(), _settings, _cred, CancellationToken.None);
        // Pending now (registry) or required by this window (3010, WUA); the second only while the server has not booted
        // since the start of the run (checked below against the answering machine)
        var byWindow = facts.RebootPending != true && ctx.RebootNeeded.Contains(s.HostName);
        var pending = facts.RebootPending == true || byWindow;
        if (!pending)
            return R(facts.RebootPending == null ? "skipped" : "not-needed",
                facts.RebootPending == null ? "restart status cannot be checked: no restart" : "no restart needed");
        string? why = DateTime.Now > w.LatestEnd ? "restart needed, but “Latest start” has passed – restart by hand"
            : RebootService.TargetRefusal(s, _rebootHosts.Contains(s.HostName));
        using var sl = why == null ? ServerLock.TryAcquire(s.HostName) : null;
        if (why == null && sl == null) why = "another run is changing this server right now";
        RebootCheck? check = null;
        if (why == null)
        {
            check = await RebootService.CheckAsync(s, _settings, _cred, CancellationToken.None);
            why = RebootService.BusyReason(check, Environment.MachineName);
        }
        // The window's own requirement is used up by any boot since the start (installer 1641, someone else): no second reboot
        if (why == null && byWindow
            && !(ctx.BootAtStart.GetValueOrDefault(s.HostName) is DateTime b0 && check!.Boot is DateTime b1 && Math.Abs((b1 - b0).TotalMinutes) < 1))
            return R("not-needed", "already restarted since the window began (or boot time not readable), no restart pending");
        if (why != null)
        {
            AuditLog.Write("reboot", s.Name, $"Maintenance window {w.Id}", "refused", why);
            return R("skipped", why);
        }
        if (!AuditLog.Write("reboot-approved", s.Name, $"Computer {check!.Name}", "confirmed",
                $"Maintenance window {w.Id}, restart afterwards ticked (ADR 0006), planned {w.Created:yyyy-MM-dd HH:mm} by {w.CreatedBy}"))
            return R("skipped", "history not writable: no restart");
        // The check and the audit take time: the deadline again right before the request, and on the server (final review)
        if (DateTime.Now > w.LatestEnd)
        {
            AuditLog.Write("reboot", s.Name, $"Maintenance window {w.Id}", "refused", "“Latest start” has passed");
            return R("skipped", "restart needed, but “Latest start” has passed – restart by hand");
        }
        var requestedLocal = DateTime.UtcNow;
        var req = await RebootService.RequestAsync(s, Environment.UserName + " maintenance window", check.Name!, _settings, _cred, w.LatestEnd);
        if (!req.Ok && !req.Uncertain)
        {
            AuditLog.Write("reboot", s.Name, $"Maintenance window {w.Id}", req.Refused ? "refused" : "error", req.Error);
            return R(req.Refused ? "skipped" : "failed", req.Error ?? "restart not requested");
        }
        AuditLog.Write("reboot", s.Name, $"Maintenance window {w.Id}", req.Ok ? "requested" : "open", req.Error ?? RebootService.Comment(Environment.UserName + " maintenance window"));
        var result = RebootWait.Waiting;
        while (result == RebootWait.Waiting)
        {
            await Task.Delay(TimeSpan.FromSeconds(RebootService.PollSeconds));
            var boot = await RebootService.ReadBootAsync(s, _settings, _cred);
            result = RebootService.Evaluate(req.ServerUtc, check.Boot, requestedLocal, DateTime.UtcNow, boot);
        }
        var minutes = Math.Round((DateTime.UtcNow - requestedLocal).TotalMinutes);
        AuditLog.Write("reboot", s.Name, $"Maintenance window {w.Id}", result == RebootWait.Back ? "back online" : "not back",
            result == RebootWait.Back ? $"after {minutes} min" : $"no new boot time after {RebootService.WaitMinutes} min");
        return result == RebootWait.Back ? R("rebooted", $"restarted, back online after {minutes} min")
            : R("failed", $"not back after {RebootService.WaitMinutes} min – please check");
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
                ? "installer in the repo is not the one confirmed when planning (SHA256)" : null;
            if (why == null && requireSignature && Authenticode.Verify(copy) is { Valid: false } sig && !(allowUnsigned && sig.NoSignature))
                why = $"{sig.Message} – copy of the installer locked";
            if (why == null) return (copy, null);
            File.Delete(copy);
            return (null, why);
        }
        catch (Exception ex)
        {
            Log.Error($"Maintenance window: installer {source} not copied", ex);
            return (null, "Installer not copied: " + ex.Message.Split('\n')[0].Trim());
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
