using System.Collections;
using System.IO;
using System.Linq;
using System.Windows;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

/// <summary>
/// F-10: "Auf neue Hauptversion umsteigen …" for side-by-side apps (SSMS 19 → 20). Order: fresh rescan, plan with every
/// check (Services/MajorSwitch), pilot gate, installer staged and checked (download, SHA256/signature, source, silent
/// switches) and pre-install checks (disk, processes, reboot) — all BEFORE anything changes; then confirmation, normal
/// uninstall of the old version (own confirmation, default No), rescan must confirm removal, checks again, normal install.
/// Known residual risk (owner decision 2026-11-26, option B): an installation the inventory cannot see (unreadable key,
/// two registrations merged into one row) can stay next to the new one.
/// </summary>
public sealed partial class MainViewModel
{
    private RelayCommand? _majorSwitchCommand;
    /// <summary>Parameter: the grid's SelectedItems (SoftwareEntry in the server view, SoftwareRow in the software view).</summary>
    public RelayCommand MajorSwitchCommand => _majorSwitchCommand ??= new RelayCommand(MajorSwitchFromGridAsync, () => !IsBusy);

    private const int MaxSwitchesPerRun = 25;   // same limit as the uninstall dialog (every entry visible)

    private bool BlockedName(string name, string? publisher) => _catalog.BlockedFor(name, publisher) != null;

    private async Task MajorSwitchFromGridAsync(object? parameter)
    {
        var nl = Environment.NewLine;
        void Info(string text) => Dialog.Info(text, "Auf neue Hauptversion umsteigen");
        var items = (parameter as IEnumerable)?.Cast<object>().ToList() ?? new List<object>();
        var selected = new List<SoftwareRow>();
        foreach (var o in items)
        {
            if (o is SoftwareRow r) selected.Add(r);
            else if (o is SoftwareEntry e && SelectedServer is { } srv && srv.Software.Contains(e)) selected.Add(new SoftwareRow(srv, e));
        }
        selected = selected.Distinct().ToList();
        if (selected.Count == 0) { Info("Erst eine oder mehrere Zeilen markieren."); return; }
        if (selected.Count > MaxSwitchesPerRun) { Info($"Höchstens {MaxSwitchesPerRun} Umstiege pro Lauf. Weniger Zeilen markieren."); return; }

        var refused = new List<string>();
        var gated = new List<SoftwareRow>();
        foreach (var r in selected)
        {
            var why = ChangeGate.Refusal(r.Server) ?? MajorSwitch.Refusal(r.Entry, DefFor(r.Entry), IsDemo);
            if (why == null) gated.Add(r); else refused.Add($"  {r.Server.Name}: {r.Entry.Name} – {why}");
        }
        if (gated.Count == 0) { Info("Kein Umstieg möglich:" + nl + nl + string.Join(nl, refused.Take(15))); return; }

        // 1. Fresh inventory of the servers involved
        var servers = gated.Select(r => r.Server).Distinct().ToList();
        var scanBefore = servers.ToDictionary(s => s, s => s.LastScan);
        if (!IsDemo) await ScanAsync(servers, recheckAll: true);

        List<SwitchItem> plan;
        IsBusy = true;   // nothing else may change the inventory while the plan is checked (review F-10)
        try
        {
            // Find each selected installation again: exactly one row with the same key, version, app and architecture
            var candidates = new List<SwitchCandidate>();
            foreach (var r in gated)
            {
                var fresh = IsDemo || (r.Server.LastScan != scanBefore[r.Server] && r.Server.ScanError == null && r.Server.ScanMethod == "WinRM");
                var hits = r.Server.Software.Where(s => string.Equals(s.RegistryKey ?? "", r.Entry.RegistryKey ?? "", StringComparison.OrdinalIgnoreCase)
                                                        && string.Equals(s.InstalledVersion, r.Entry.InstalledVersion, StringComparison.OrdinalIgnoreCase)
                                                        && string.Equals(s.AppId, r.Entry.AppId, StringComparison.OrdinalIgnoreCase)
                                                        && string.Equals(s.Architecture ?? "", r.Entry.Architecture ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count != 1) { refused.Add($"  {r.Server.Name}: {r.Entry.Name} – nach dem Neuscan {(hits.Count == 0 ? "nicht mehr da" : "nicht eindeutig")}"); continue; }
                var now = hits[0];
                if (MajorSwitch.Refusal(now, DefFor(now), IsDemo) is string w) { refused.Add($"  {r.Server.Name}: {now.Name} – {w}"); continue; }
                candidates.Add(new SwitchCandidate(r.Server, now, DefFor(now), fresh));
            }

            // 2. Plan with every check, then the pilot gate (also across runs)
            var planned = MajorSwitch.Plan(candidates, _catalog.ById, BlockedName, (e, d) => RepoRetention.InstallKey(e, d, false), IsDemo);
            refused.AddRange(planned.Refused.Select(x => $"  {x.Candidate.Server.Name}: {x.Candidate.Old.Name} – {x.Reason}"));
            var split = MajorSwitch.SplitPilots(planned.Ok, PilotGateActive);
            refused.AddRange(split.Later.Select(x => $"  {x.Item.Server.Name}: {x.Item.Old.Name} – {x.Reason}"));
            plan = split.Run;
            if (PilotGateActive)
            {
                var pilots = Servers.Where(s => s.IsPilot).ToList();
                var history = IsDemo ? DemoData.History() : await Task.Run(() => InstallHistory.LoadLast(int.MaxValue));
                var noPilot = plan.Where(p => MajorSwitch.PilotRefusal(p, pilots, history) != null).ToList();
                refused.AddRange(noPilot.Select(p => $"  {p.Server.Name}: {p.Old.Name} – {MajorSwitch.PilotRefusal(p, pilots, history)}"));
                plan = plan.Except(noPilot).ToList();
                if (plan.Any(p => !p.Server.IsPilot))
                {
                    var gates = await GatesForAsync(plan.Select(p => (p.Server, p.New)), rollback: false);
                    var closed = plan.Where(p => gates.TryGetValue((p.Server, p.New), out var g) && !g.Open).ToList();
                    refused.AddRange(closed.Select(p => $"  {p.Server.Name}: {p.Old.Name} – Pilot-Sperre: {gates[(p.Server, p.New)].Text}"));
                    plan = plan.Except(closed).ToList();
                }
            }

            // 3. Installer and server ready BEFORE the old version is removed (review F-10)
            if (!IsDemo)
            {
                var ct = BeginCancelable();
                try
                {
                    var opt = new PreInstallOptions { MinFreeBytes = (long)(Math.Max(0, _settings.MinFreeGb) * 1073741824) };
                    foreach (var p in plan.ToList())
                    {
                        StatusText = $"Umstieg vorbereiten: {p.Server.Name} {p.New.Name} {p.New.LatestVersion} …";
                        var key = RepoRetention.InstallKey(p.New, p.Def, false);
                        var r = await _download.DownloadAsync(_settings, p.Def.Id, key, p.New.LatestUri!, p.New.LatestSha256, null, ct,
                            p.Def.AllowUnsigned, p.New.Architecture, RepoRetention.PerArch(p.Def, p.New));
                        string? why = r.FilePath == null ? "Installer nicht bereit: " + r.Error : null;
                        // M6-01: a new file in the repo is audited at once, also when the switch is declined later (re-review F-10)
                        if (r.FilePath != null && !r.FromCache)
                            AuditLog.Write("download", null, $"{p.Def.Id} {p.New.LatestVersion}", "ok", $"{Path.GetFileName(r.FilePath)} · {r.Signer ?? r.Note ?? "-"}");
                        // Without a SHA256 the repo file must come from exactly this source: no query part (redacted in download.json),
                        // same scheme/host/path, case-sensitive; http:// is compared as the HTTPS address it was loaded from
                        if (why == null && string.IsNullOrWhiteSpace(p.New.LatestSha256))
                        {
                            var src = Uri.TryCreate(p.New.LatestUri, UriKind.Absolute, out var u) ? (u.Scheme == Uri.UriSchemeHttp ? DownloadService.UpgradeToHttps(u) : u) : null;
                            if (src == null || src.Query.Length > 1
                                || !string.Equals(DownloadService.CachedSource(_settings, p.Def.Id, key), DownloadService.SafeSource(src.ToString()), StringComparison.Ordinal))
                                why = "ohne SHA256 nur mit eindeutiger Quelle – Installer im Repo nicht sicher zugeordnet";
                        }
                        if (why == null && InstallService.KindOf(r.FilePath!) is "msp")
                            why = "Patch (MSP) braucht die alte Version – kein Umstieg";
                        if (why == null && (InstallService.KindOf(r.FilePath!) is not string kind || InstallService.ArgumentsFor(EffectiveDef(p.New), kind) is not string args))
                            why = "kein Silent-Parameter für diesen Installer (apps.json)";
                        else if (why == null && InstallService.ForcesRestart(InstallService.ArgumentsFor(EffectiveDef(p.New), InstallService.KindOf(r.FilePath!)!)))
                            why = "Silent-Parameter erzwingen einen Neustart – nicht erlaubt";
                        if (why == null)
                        {
                            var size = new FileInfo(r.FilePath!).Length;
                            var facts = await PreInstallCheck.CollectAsync(p.Server, p.Def.Processes ?? new List<string>(), _settings, _cred, ct);
                            var d = PreInstallCheck.Evaluate(facts, size, p.Def.Maintenance, p.Def.Processes, opt);
                            if (!d.Install) why = "Prüfung vor der Installation: " + d.Reason;
                        }
                        if (why != null) { refused.Add($"  {p.Server.Name}: {p.Old.Name} – {why}"); plan.Remove(p); }
                    }
                }
                catch (OperationCanceledException)
                {
                    StatusText = "Umstieg abgebrochen.";
                    return;
                }
                finally { EndCancelable(); }
            }
        }
        finally { IsBusy = false; }

        var refusedText = refused.Count == 0 ? "" : $"{nl}{nl}Nicht möglich ({refused.Count}):{nl}" + string.Join(nl, refused.Take(15)) +
                                                   (refused.Count > 15 ? $"{nl}  … und {refused.Count - 15} weitere" : "");
        if (plan.Count == 0) { StatusText = "Kein Umstieg möglich."; Info("Kein Umstieg möglich." + refusedText); return; }

        var go = Dialog.Ask(
            $"Umstieg auf eine neue Hauptversion ({plan.Count}):{nl}{nl}" +
            string.Join(nl, plan.Select(p => $"  {p.Server.Name}: {p.Old.Name} {p.Old.InstalledVersion} → {p.New.LatestVersion}")) + refusedText +
            $"{nl}{nl}Installer und Server sind geprüft.{nl}1. Die alte Version wird deinstalliert (nächster Dialog, Standard Nein).{nl}" +
            $"2. Nur wo der Neuscan bestätigt, dass sie weg ist, und nichts anderes der App mehr da ist, wird die neue installiert (eigener Dialog).{nl}{nl}Weiter?",
            "Auf neue Hauptversion umsteigen", "Weiter", "Nein");
        if (!go) { StatusText = "Umstieg abgebrochen."; return; }

        // 4. Normal uninstall (plan, confirmation default No, verify by rescan, history, audit); only verified removals return
        var rows = plan.Select(p => new SoftwareRow(p.Server, p.Old)).ToList();
        var removed = (await UninstallAsync(rows)).ToHashSet();

        // 5. Checks again on the rescanned inventory, then the normal install (confirmation, checks, verify, history, audit, pilot gate)
        var (install, kept) = MajorSwitch.AfterUninstall(plan, p => removed.Contains(new SoftwareRow(p.Server, p.Old)), _catalog.ById, BlockedName);
        if (kept.Count > 0)
            Info("Neue Version hier nicht installiert:" + nl + nl + string.Join(nl, kept.Take(15).Select(k => $"  {k.Item.Server.Name}: {k.Item.Old.Name} – {k.Reason}")));
        if (install.Count > 0)
            await InstallAsync(install.Select(i => (i.Server, new List<SoftwareEntry> { i.New })).ToList());
    }
}
