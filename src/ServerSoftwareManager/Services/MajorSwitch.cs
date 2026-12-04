using System.Linq;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>One selected old installation, after a fresh rescan of its server.</summary>
/// <param name="ScanFresh">The rescan before the switch succeeded over WinRM (Remote Registry skips unreadable keys).</param>
public sealed record SwitchCandidate(ServerInfo Server, SoftwareEntry Old, AppDefinition? Def, bool ScanFresh);

/// <summary>A switch that may start: uninstall <see cref="Old"/>, then install <see cref="New"/>.</summary>
public sealed record SwitchItem(ServerInfo Server, SoftwareEntry Old, SoftwareEntry New, AppDefinition Def);

/// <summary>
/// F-10: guided switch to a new major version for side-by-side apps (F-05, e.g. SSMS 19 → 20). Every check runs on a fresh
/// inventory BEFORE the first change, and again after the uninstall (re-review of F-05):
/// one destination per server and family, nothing else of the family on the server, target not unwanted, strictly newer,
/// one source per repo artifact. The old version is uninstalled first, so no uninstall command can hit the new one.
/// </summary>
public static class MajorSwitch
{
    /// <summary>Null = this row may be switched; otherwise the reason (row-level checks).</summary>
    public static string? Refusal(SoftwareEntry e, AppDefinition? def, bool demo)
    {
        if (def == null) return "keine Zuordnung";
        if (def.SourceKind == "package") return "eigenes Paket – erst deinstallieren, dann Paket „Installieren auf …“";
        if (!SideBySide.IsMajorUpgrade(e, def)) return "keine neue Hauptversion neben der alten";
        // Both majors must be known numbers and the target strictly higher ("-" or "Preview" never count as older, review F-10)
        if (!IsRelease(e.InstalledVersion) || !IsRelease(e.LatestVersion)
            || !int.TryParse(UpdateMatcher.MajorOf(InstallVerify.Normalize(e.InstalledVersion)), out var from)
            || !int.TryParse(UpdateMatcher.MajorOf(InstallVerify.Normalize(e.LatestVersion)), out var to))
            return "Version unbekannt – Hauptversion nicht vergleichbar";
        if (to <= from || VersionUtil.Compare(e.LatestVersion, e.InstalledVersion, e.CompareParts) <= 0) return "Ziel ist nicht neuer als die installierte Version";
        if (e.Status == SoftwareStatus.Blocked) return "unerwünscht – nur Deinstallation";
        if (e.CheckOnly || !e.Downloadable) return "keine Installation über das Tool";
        if (!demo && string.IsNullOrWhiteSpace(e.LatestUri)) return "keine Quelle – erst „Updates prüfen“";
        return null;
    }

    private static readonly Regex Release = new(@"^\s*v?\d+(\.\d+)*\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));

    /// <summary>A plain release version ("16.0.19061.0", "v20.2.1"); "Preview 3", "-" or text are not (re-review F-10).</summary>
    public static bool IsRelease(string? v)
    {
        try { return !string.IsNullOrWhiteSpace(v) && Release.IsMatch(v); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>The new install: the source of the offered update (version, URL, SHA256, silent, architecture), nothing installed.</summary>
    public static SoftwareEntry NewEntry(SoftwareEntry old) => new()
    {
        Name = old.Name,
        Publisher = old.Publisher,
        AppId = old.AppId,
        Architecture = old.Architecture,
        InstalledVersion = null,
        LatestVersion = old.LatestVersion,
        LatestUri = old.LatestUri,
        LatestSha256 = old.LatestSha256,
        LatestSilent = old.LatestSilent,
        LatestArch = old.LatestArch,
        LatestFromWinget = old.LatestFromWinget,
        CompareParts = old.CompareParts,
        Category = SoftwareCategory.Checked,
        Downloadable = true,
    };

    // Whole number tokens, also dotted ones ("19.0", "2019"); preview numbers are replaced too (review F-10)
    private static readonly Regex Number = new(@"\d+(\.\d+)*", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Names the new version may show, for the unwanted list: the old name; each number token replaced by the target major
    /// and by the target version; all of them replaced; and the name cut after its first number ("Microsoft SQL Server
    /// Management Studio 19.0 Preview 3" → "… Studio 20"). Known residual risk: a vendor renames the product entirely.
    /// The real name is checked again after the install (rescan marks it unwanted, the summary shows it).
    /// </summary>
    public static List<string> TargetNames(SoftwareEntry old)
    {
        var names = new List<string> { old.Name };
        var major = UpdateMatcher.MajorOf(InstallVerify.Normalize(old.LatestVersion));
        var full = InstallVerify.Normalize(old.LatestVersion);
        if (major == null) return names;
        try
        {
            var ms = Number.Matches(old.Name).Cast<Match>().ToList();
            foreach (var rep in new[] { major, full }.Where(r => !string.IsNullOrEmpty(r)).Distinct())
            {
                foreach (var m in ms) names.Add(old.Name[..m.Index] + rep + old.Name[(m.Index + m.Length)..]);
                names.Add(Number.Replace(old.Name, rep!));
                if (ms.Count > 0) names.Add(old.Name[..ms[0].Index] + rep);
            }
        }
        catch (RegexMatchTimeoutException) { /* old name only */ }
        // Vendor prefix optional in display names ("Microsoft SQL Server …" / "SQL Server …", re-review F-10)
        foreach (var n in names.ToList())
            names.Add(n.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase) ? n["Microsoft ".Length..] : "Microsoft " + n);
        return names.Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Pilot gate across runs (review F-10): a production switch needs a pilot that already shows the target version
    /// of the app (a pilot that only lost the old version, e.g. a declined install, never opens it). Null = allowed.
    /// </summary>
    public static string? PilotRefusal(SwitchItem item, IEnumerable<ServerInfo> pilots, IEnumerable<InstallRecord>? history = null)
    {
        var list = pilots.ToList();
        if (item.Server.IsPilot || list.Count == 0) return null;
        var hist = history?.ToList() ?? new List<InstallRecord>();
        bool Has(ServerInfo p) => p.Software.Any(s => string.Equals(s.AppId, item.Def.Id, StringComparison.OrdinalIgnoreCase));
        bool AtTarget(ServerInfo p) => p.Software.Any(s => string.Equals(s.AppId, item.Def.Id, StringComparison.OrdinalIgnoreCase)
                                                           && VersionUtil.Compare(s.InstalledVersion, item.New.LatestVersion, item.New.CompareParts) >= 0);
        // Participating pilots: have the app now, or uninstalled it with the tool (a switch left half done, re-review F-10)
        bool Removed(ServerInfo p) => hist.Any(h => h.Action == "uninstall" && h.Success
                                                    && string.Equals(h.Server, p.Name, StringComparison.OrdinalIgnoreCase)
                                                    && string.Equals(h.AppId, item.Def.Id, StringComparison.OrdinalIgnoreCase));
        var participating = list.Where(p => Has(p) || Removed(p)).ToList();
        if (participating.Count == 0) return null;   // no pilot ever had the app: same as the normal gate (M6-09)
        var missing = participating.Where(p => !AtTarget(p)).Select(p => p.Name).ToList();
        return missing.Count == 0 ? null : $"erst die Pilot-Server umstellen, die neue Version fehlt noch auf {string.Join(", ", missing)}";
    }

    /// <summary>Mixed pilot and production rows with the pilot gate on: only the pilots run now.</summary>
    public static (List<SwitchItem> Run, List<(SwitchItem Item, string Reason)> Later) SplitPilots(IEnumerable<SwitchItem> plan, bool gateActive)
    {
        var list = plan.ToList();
        if (!gateActive || !list.Any(p => p.Server.IsPilot) || !list.Any(p => !p.Server.IsPilot)) return (list, new());
        return (list.Where(p => p.Server.IsPilot).ToList(),
                list.Where(p => !p.Server.IsPilot).Select(p => (p, "erst die Pilot-Server umstellen, dann die übrigen (eigener Lauf)")).ToList());
    }

    /// <summary>Another installation of the app or a family member on the server, besides <paramref name="except"/>. Null = none.</summary>
    public static string? OtherInstalled(IEnumerable<SoftwareEntry> software, SoftwareEntry? except, AppDefinition def, Func<string?, AppDefinition?> byId)
    {
        var rest = software.Where(s => !ReferenceEquals(s, except)).ToList();
        var same = rest.FirstOrDefault(s => string.Equals(s.AppId, def.Id, StringComparison.OrdinalIgnoreCase));
        if (same != null) return $"{same.Name} {same.InstalledVersion} ist auch installiert – erst entfernen";
        return SideBySide.FamilyMember(rest, def, byId);
    }

    private static string GroupKey(SwitchCandidate c) => c.Server.HostName + "|" + (c.Def?.Family ?? c.Def?.Id ?? c.Old.AppId ?? c.Old.Name);

    /// <summary>
    /// Plan before the first change. <paramref name="blocked"/> = the unwanted list (name, publisher);
    /// <paramref name="repoKey"/> = the repo key the new entry would use (F-08/F-09).
    /// </summary>
    public static (List<SwitchItem> Ok, List<(SwitchCandidate Candidate, string Reason)> Refused) Plan(
        IEnumerable<SwitchCandidate> candidates, Func<string?, AppDefinition?> byId, Func<string, string?, bool> blocked,
        Func<SoftwareEntry, AppDefinition, string> repoKey, bool demo)
    {
        var list = candidates.ToList();
        var refused = new List<(SwitchCandidate, string)>();
        var ok = new List<(SwitchCandidate C, SwitchItem Item)>();
        var multi = list.GroupBy(GroupKey, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g).ToHashSet();
        foreach (var c in list)
        {
            string? why = !c.ScanFresh ? "Neuscan vor dem Umstieg fehlgeschlagen oder nicht per WinRM – Inventar unsicher"
                : Refusal(c.Old, c.Def, demo)
                ?? (multi.Contains(c) ? "mehrere Versionen dieser App auf dem Server markiert – je Server eine" : null)
                ?? OtherInstalled(c.Server.Software, c.Old, c.Def!, byId)
                ?? (TargetNames(c.Old).Any(n => blocked(n, c.Old.Publisher)) ? "neue Version steht (vermutlich) auf der Liste unerwünschter Software" : null);
            if (why != null) refused.Add((c, why));
            else ok.Add((c, new SwitchItem(c.Server, c.Old, NewEntry(c.Old), c.Def!)));
        }
        // One source per repo artifact: two release lines resolving to different files under one key are refused
        foreach (var g in ok.GroupBy(x => x.Item.Def.Id + "|" + repoKey(x.Item.New, x.Item.Def), StringComparer.OrdinalIgnoreCase).ToList())
        {
            if (g.Select(x => (x.Item.New.LatestUri ?? "", (x.Item.New.LatestSha256 ?? "").ToUpperInvariant())).Distinct().Count() <= 1) continue;
            foreach (var x in g.ToList())
            {
                ok.Remove(x);
                refused.Add((x.C, "verschiedene Installer für dieselbe Zielversion – einzeln umstellen"));
            }
        }
        return (ok.Select(x => x.Item).ToList(), refused);
    }

    /// <summary>
    /// After the uninstall: install the new version only where the rescan confirmed the old one gone (<paramref name="removed"/>)
    /// and nothing of the app or family is left. Checked on the rescanned inventory.
    /// </summary>
    public static (List<SwitchItem> Install, List<(SwitchItem Item, string Reason)> Kept) AfterUninstall(
        IEnumerable<SwitchItem> plan, Func<SwitchItem, bool> removed, Func<string?, AppDefinition?> byId, Func<string, string?, bool> blocked)
    {
        var install = new List<SwitchItem>();
        var kept = new List<(SwitchItem, string)>();
        foreach (var p in plan)
        {
            var why = !removed(p) ? "alte Version nicht bestätigt entfernt – neue nicht installiert"
                : OtherInstalled(p.Server.Software, null, p.Def, byId)
                ?? (TargetNames(p.Old).Any(n => blocked(n, p.Old.Publisher)) ? "neue Version steht auf der Liste unerwünschter Software" : null);
            if (why == null) install.Add(p); else kept.Add((p, why));
        }
        // Never two installs of one family on one server in a run
        foreach (var g in install.GroupBy(i => i.Server.HostName + "|" + (i.Def.Family ?? i.Def.Id), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList())
            foreach (var i in g) { install.Remove(i); kept.Add((i, "mehrere Ziele für einen Server – nichts installiert")); }
        return (install, kept);
    }
}
