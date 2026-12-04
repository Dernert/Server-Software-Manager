using System.IO;
using System.Net;
using System.Text;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Erzeugt einen eigenständigen HTML-Report (ohne externe Abhängigkeiten).</summary>
public static class ReportService
{
    public static string Directory => Path.Combine(AppContext.BaseDirectory, "Reports");

    public static string Write(IReadOnlyList<ServerInfo> servers, string domainText, bool eventMessages = true)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, $"Software-Report-{DateTime.Now:yyyyMMdd-HHmm}.html");
        File.WriteAllText(path, Build(servers, domainText, eventMessages), new UTF8Encoding(false));
        Log.Info($"Report geschrieben: {path}");
        return path;
    }

    internal static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string Date(DateTime? d) => d is DateTime x ? x.ToString("dd.MM.yyyy HH:mm") : "–";

    private static string StatusClass(ServerStatus s) => s switch
    {
        ServerStatus.WinRm => "ok",
        ServerStatus.RpcSmb => "warn",
        ServerStatus.Limited or ServerStatus.Offline => "err",
        _ => "na",
    };

    private static string SwClass(SoftwareStatus s) => s switch
    {
        SoftwareStatus.Current => "ok",
        SoftwareStatus.Outdated => "warn",
        SoftwareStatus.Eol => "err",
        SoftwareStatus.Blocked => "err",   // M6-08
        _ => "na",
    };

    /// <summary>Supportende des Betriebssystems als Pill (rot beendet, gelb bald, sonst Datum).</summary>
    private static string OsSupport(ServerInfo s)
    {
        if (s.OsEol == null) return "<span class=\"muted\">unbekannt</span>";
        var cls = s.OsEolReached ? "err" : s.OsEolSoon ? "warn" : "ok";
        return $"<span class=\"pill {cls}\" title=\"{H(s.OsEol.Describe(DateTime.Today))}\">{H(s.OsSupportText)}</span>";
    }

    private static string SwSupport(SoftwareEntry sw)
    {
        if (sw.Eol == null) return sw.SupportEnded ? "<span class=\"pill err\">beendet</span>" : "–";   // Evergreen-only EOL (review F-02)
        var text = H(sw.SupportText);
        var title = H(sw.Eol.Describe(DateTime.Today));
        return sw.Eol.Reached(DateTime.Today) || sw.SupportEnded ? $"<span class=\"pill err\" title=\"{title}\">{text}</span>"
            : sw.EolSoon ? $"<span class=\"pill warn\" title=\"{title}\">{text}</span>"
            : $"<span title=\"{title}\">{text}</span>";
    }

    /// <summary>Ereignisse (M18): Übersicht pro Protokoll und die 10 wichtigsten Gruppen (ohne ausgeblendete).</summary>
    /// <summary>M15-02: missing security updates of one server in "Details pro Server".</summary>
    internal static void UpdateSection(StringBuilder sb, ServerInfo s)
    {
        if (s.WindowsUpdates is not { } w) return;
        var sec = w.Updates.Where(u => u.IsSecurity).ToList();
        sb.Append($"<h3>Windows Updates</h3><p class=\"muted\">{H(WindowsUpdateService.Summary(w))}{(w.Error == null ? $" · Stand {w.Collected:dd.MM.yyyy HH:mm}" : $" · Versuch {w.Collected:dd.MM.yyyy HH:mm} fehlgeschlagen")}</p>");
        if (sec.Count == 0) return;
        sb.Append("<div class=\"wrap\"><table class=\"f\"><thead><tr><th>KB</th><th>Titel</th><th>Schweregrad</th><th>Datum</th><th>Neustart</th></tr></thead><tbody>");
        foreach (var u in sec)
            sb.Append("<tr>")
              .Append($"<td>{H(u.Kb)}</td><td>{H(u.Title)}</td>")
              .Append($"<td>{(u.Severity == "Critical" ? $"<span class=\"pill err\">{H(u.SeverityText)}</span>" : H(u.SeverityText))}</td>")
              .Append($"<td>{(u.Released is DateTime d ? d.ToString("dd.MM.yyyy") : "–")}</td><td>{H(u.RebootText)}</td>")
              .Append("</tr>");
        sb.Append("</tbody></table></div>");
    }

    private static void EventSection(StringBuilder sb, ServerInfo s, bool messages)
    {
        if (s.Events is not { } e) return;
        sb.Append($"<h4>Ereignisse <span class=\"muted\">{H(s.EventsText)}</span></h4>");
        if (e.Logs.Count > 0)
        {
            sb.Append("<p>");
            foreach (var l in e.Logs)
                sb.Append($"<span class=\"pill {(l.Error != null ? "na" : l.HasErrors ? "err" : l.Warnings + l.Audit > 0 ? "warn" : "ok")}\" title=\"{H(l.Reason)}\">{H(l.Text)}</span> ");
            sb.Append("</p>");
        }
        static int Sev(int level) => level switch { 1 => 0, 2 => 1, 0 => 2, 3 => 3, _ => 4 };
        var top = e.Groups.Where(g => !g.Ignored).OrderBy(g => Sev(g.Level)).ThenByDescending(g => g.Count).Take(10).ToList();
        if (top.Count == 0) return;
        sb.Append("<div class=\"wrap\"><table class=\"f\"><thead><tr><th>Stufe</th><th>Protokoll</th><th>Quelle</th><th>ID</th><th>Anzahl</th><th>Zuletzt</th>" +
                  (messages ? "<th>Meldung</th>" : "") + "</tr></thead><tbody>");
        foreach (var g in top)
        {
            var cls = g.Level switch { 1 or 2 => "err", 3 => "warn", _ => "na" };
            sb.Append("<tr>")
              .Append($"<td><span class=\"pill {cls}\">{H(g.LevelText)}</span></td><td>{H(g.Log)}</td><td>{H(g.Provider)}</td>")
              .Append($"<td>{g.Id}</td><td>{g.Count}</td><td>{(g.Last is DateTime d ? d.ToString("dd.MM.yyyy HH:mm") : "–")}</td>")
              .Append(messages ? $"<td>{H(g.MessageShort)}</td>" : "")
              .Append("</tr>");
        }
        sb.Append("</tbody></table></div>");
    }

    internal static string Build(IReadOnlyList<ServerInfo> servers, string domainText, bool eventMessages)
    {
        var ordered = servers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var allSw = ordered.SelectMany(s => s.Software.Select(sw => (Server: s, Sw: sw))).ToList();
        int Count(ServerStatus st) => ordered.Count(s => s.Status == st);

        var sb = new StringBuilder();
        sb.Append("""
<!doctype html>
<html lang="de"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Software-Report</title>
<style>
""");
        // Farben wie in der App (Hell/Dunkel); Umschalter oben rechts, sonst wie das System
        var light = CssVars("light");
        var dark = CssVars("dark");
        sb.Append($":root{{color-scheme:light;{light}}}\n");
        sb.Append($"@media (prefers-color-scheme:dark){{:root:not([data-theme=light]){{color-scheme:dark;{dark}}}}}\n");
        sb.Append($":root[data-theme=dark]{{color-scheme:dark;{dark}}}\n");
        sb.Append($"@media print{{:root,:root[data-theme=dark]{{color-scheme:light;{light}}}}}\n");
        sb.Append("""
body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.5 "Segoe UI",system-ui,sans-serif}
a{color:var(--accent)}
.top{display:flex;align-items:flex-start;gap:16px;flex-wrap:wrap}.top>div:first-child{flex:1;min-width:240px}
.mode{display:inline-flex;border:1px solid var(--line);border-radius:8px;overflow:hidden}
.mode button{font:inherit;font-size:12px;padding:5px 12px;border:0;background:var(--card);color:var(--fg);cursor:pointer;min-height:32px}
.mode button+button{border-left:1px solid var(--line)}
.mode button[aria-pressed=true]{background:var(--accent);color:var(--on-accent);font-weight:600}
@media print{.mode{display:none}}
main{max-width:1200px;margin:0 auto;padding:24px 16px}
h1{font-size:22px;font-weight:600;margin:0 0 4px}h2{font-size:17px;font-weight:600;margin:32px 0 10px}
.sub{color:var(--muted);margin:0 0 20px}
.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px}
.card{background:var(--panel);border-radius:8px;padding:12px 14px}.card b{display:block;font-size:22px;font-weight:600}
.card span{color:var(--muted);font-size:12px}
.wrap{overflow-x:auto}
table{width:100%;border-collapse:collapse;font-size:13px}
th,td{text-align:left;padding:6px 8px;border-bottom:1px solid var(--line);vertical-align:top}
th{background:var(--panel);font-weight:600;color:var(--muted);position:sticky;top:0}
.pill{display:inline-block;padding:1px 8px;border-radius:4px;font-size:12px;white-space:nowrap}
.ok{background:var(--ok-bg);color:var(--ok)}.warn{background:var(--warn-bg);color:var(--warn)}
.err{background:var(--err-bg);color:var(--err)}.na{background:var(--na-bg);color:var(--na)}
.muted{color:var(--muted)}.errtext{color:var(--err);font-size:12px}
details{border:1px solid var(--line);border-radius:8px;margin:8px 0;padding:0 12px}
summary{cursor:pointer;padding:10px 0;font-weight:600}summary span{font-weight:400;color:var(--muted);margin-left:8px}
input[type=search]{width:100%;max-width:360px;padding:7px 10px;border:1px solid var(--line);border-radius:6px;background:var(--bg);color:var(--fg);font:inherit}
@media print{input[type=search]{display:none}details{break-inside:avoid}details:not([open]) > *:not(summary){display:block}}
</style></head><body><main>
""");
        sb.Append($"<div class=\"top\"><div><h1>Software-Report</h1><p class=\"sub\">{H(domainText)} · erstellt {DateTime.Now:dd.MM.yyyy HH:mm}</p></div>");
        sb.Append("<div class=\"mode\" role=\"group\" aria-label=\"Darstellung\"><button type=\"button\" data-m=\"auto\">Automatisch</button>" +
                  "<button type=\"button\" data-m=\"light\">Hell</button><button type=\"button\" data-m=\"dark\">Dunkel</button></div></div>");

        var scanned = ordered.Count(s => s.LastScan != null);
        var outdated = allSw.Count(x => x.Sw.Status == SoftwareStatus.Outdated);
        sb.Append("<div class=\"cards\">");
        Card(sb, ordered.Count.ToString(), "Server");
        Card(sb, $"{scanned}", "mit Inventar");
        Card(sb, $"{Count(ServerStatus.WinRm)}", "WinRM");
        Card(sb, $"{Count(ServerStatus.RpcSmb)}", "nur RPC/SMB");
        Card(sb, $"{Count(ServerStatus.Limited) + Count(ServerStatus.Offline)}", "nicht erreichbar");
        Card(sb, allSw.Select(x => x.Sw.Name.ToLowerInvariant()).Distinct().Count().ToString(), "verschiedene Programme");
        Card(sb, outdated.ToString(), "veraltete Installationen");
        Card(sb, allSw.Count(x => x.Sw.SupportEnded).ToString(), "Installationen ohne Support");
        Card(sb, allSw.Count(x => x.Sw.Status == SoftwareStatus.Blocked).ToString(), "unerwünschte Installationen");   // M6-08
        Card(sb, ordered.Count(s => s.OsEolReached).ToString(), "Betriebssystem ohne Support");
        if (ordered.Any(s => s.WindowsUpdates != null))   // M15-02
            Card(sb, WindowsUpdateService.Kpi(ordered.Select(s => s.WindowsUpdates)) is { Searched: > 0 } k ? k.Security.ToString() : "–", "Sicherheitsupdates fehlen");   // unknown, not 0 (re-review)
        Card(sb, ordered.Count(s => s.EventCritical > 0).ToString(), "Server mit kritischen Ereignissen");
        Card(sb, ordered.Count(s => s.PatchCritical).ToString(), $"Patch älter {ServerInfo.PatchCriticalDays} Tage");
        Card(sb, ordered.Count(s => s.RebootPending).ToString(), "Neustart ausstehend");
        Card(sb, ordered.SelectMany(s => s.SqlInstances).Count(i => i.Status is SqlStatus.Outdated or SqlStatus.Unsupported).ToString(), "SQL veraltet / ohne Support");
        sb.Append("</div>");

        sb.Append("<h2>Suche</h2><input type=\"search\" id=\"q\" placeholder=\"Server oder Software filtern\">");

        // Server
        sb.Append("<h2>Server</h2><div class=\"wrap\"><table class=\"f\"><thead><tr><th>Server</th><th>Betriebssystem</th><th>OS-Support</th><th>OU</th>" +
                  "<th>Zugriff</th><th>Geprüft</th><th>Inventar</th><th>Programme</th><th>Veraltet</th></tr></thead><tbody>");
        foreach (var s in ordered)
        {
            sb.Append("<tr>")
              .Append($"<td><a href=\"#srv-{H(s.Name)}\">{H(s.Name)}</a>{(s.IsClient ? " <span class=\"pill na\">Client</span>" : "")}<br><span class=\"muted\">{H(s.HostName)}</span></td>")
              .Append($"<td>{H(s.OperatingSystem)}<br><span class=\"muted\">{H(s.OsVersion)}</span></td>")
              .Append($"<td>{OsSupport(s)}</td>")
              .Append($"<td>{H(s.Container)}</td>")
              .Append($"<td><span class=\"pill {StatusClass(s.Status)}\">{H(s.AccessText)}</span></td>")
              .Append($"<td>{Date(s.LastChecked)}</td>")
              .Append($"<td>{(s.LastScan != null ? $"{Date(s.LastScan)}<br><span class=\"muted\">{H(s.ScanMethod)}</span>" : "–")}")
              .Append(string.IsNullOrEmpty(s.ScanError) ? "" : $"<div class=\"errtext\">{H(s.ScanError)}</div>")
              .Append("</td>")
              .Append($"<td>{s.Software.Count}</td><td>{(s.OutdatedCount > 0 ? $"<span class=\"pill warn\">{s.OutdatedCount}</span>" : "0")}</td>")
              .Append("</tr>");
        }
        sb.Append("</tbody></table></div>");

        // System und Patchstand (M8)
        sb.Append($"<h2>System und Patchstand</h2><p class=\"muted\">Patchstand kritisch ab {ServerInfo.PatchCriticalDays} Tagen ohne Hotfix, " +
                  $"Speicher knapp unter {ServerInfo.DiskWarnPercent:0.#} % frei.</p>");
        sb.Append("<div class=\"wrap\"><table class=\"f\"><thead><tr><th>Server</th><th>OS / Build</th><th>Plattform</th><th>CPU / RAM</th>" +
                  "<th>Laufzeit</th><th>Letzter Patch</th><th>Neustart</th><th>Speicher (min. frei)</th><th>Dienste gestoppt</th></tr></thead><tbody>");
        foreach (var s in ordered)
        {
            var si = s.SysInfo;
            if (si == null)
            {
                sb.Append($"<tr><td>{H(s.Name)}</td><td colspan=\"8\" class=\"muted\">keine Systemdaten</td></tr>");
                continue;
            }
            var disk = si.MinFreePercent is double mf ? $"{mf:0.#} %" : "–";
            sb.Append("<tr>")
              .Append($"<td>{H(s.Name)}</td>")
              .Append($"<td>{H(si.OsCaption)}<br><span class=\"muted\">{H(si.OsDisplayVersion)} {H(si.OsBuildText)}</span></td>")
              .Append($"<td>{H(si.PlatformText)}<br><span class=\"muted\">{H(si.Manufacturer)} {H(si.Model)}</span></td>")
              .Append($"<td>{(si.CpuLogical is int lc ? $"{lc} Threads" : "–")} / {H(si.RamText)}</td>")
              .Append($"<td>{H(si.UptimeText)}</td>")
              .Append($"<td><span class=\"pill {(s.PatchCritical ? "err" : si.IsFull ? "ok" : "na")}\">{H(s.PatchText)}</span></td>")
              .Append($"<td>{(s.RebootPending ? $"<span class=\"pill warn\">{H(s.RebootText)}</span>" : H(s.RebootText))}</td>")
              .Append($"<td>{(s.LowDisk ? $"<span class=\"pill err\">{disk}</span>" : disk)}</td>")
              .Append($"<td>{H(string.Join(", ", (si.StoppedAutoServices ?? new()).Select(x => x.Name)))}</td>")
              .Append("</tr>");
        }
        sb.Append("</tbody></table></div>");

        // Windows Updates (M15-02): one row per device that was searched
        var searched = ordered.Where(s => s.WindowsUpdates != null).ToList();
        sb.Append("<h2>Windows Updates</h2>");
        if (searched.Count == 0)
            sb.Append("<p class=\"muted\">Noch nicht gesucht (Daten holen → Windows Updates suchen).</p>");
        else
        {
            sb.Append("<p class=\"muted\">Fehlende Updates laut Windows-Update-Dienst des Servers; nur Software, ohne Treiber und Vorschau-Updates.</p>");
            sb.Append("<div class=\"wrap\"><table class=\"f\"><thead><tr><th>Server</th><th>Quelle</th><th>Stand</th><th>Fehlend</th>" +
                      "<th>Sicherheit</th><th>Kritisch</th><th>Neustart</th></tr></thead><tbody>");
            foreach (var s in searched)
            {
                var w = s.WindowsUpdates!;
                var source = w.Source == null ? "–" : w.Source + (w.WsusServer != null ? $" ({w.WsusServer})" : "");
                sb.Append("<tr>")
                  .Append($"<td>{H(s.Name)}</td><td>{H(source)}</td>")
                  .Append($"<td>{(w.DataTime is DateTime dt ? dt.ToString("dd.MM.yyyy HH:mm") : "keine Daten")}" +
                          (w.Error != null ? $"<br><span class=\"pill err\">Versuch {w.Collected:dd.MM. HH:mm}: {H(w.Error)}</span>" : "") + "</td>")
                  // A failed first search has no counts: "–", never "0" (review M15-02)
                  .Append($"<td>{(w.HasData ? w.Updates.Count.ToString() : "–")}</td>")
                  .Append($"<td>{(!w.HasData ? "–" : w.SecurityCount > 0 ? $"<span class=\"pill err\">{w.SecurityCount}</span>" : "0")}</td>")
                  .Append($"<td>{(w.HasData ? w.CriticalCount.ToString() : "–")}</td>")
                  .Append($"<td>{(w.RebootLikely ? "möglich" : "–")}</td>")
                  .Append("</tr>");
            }
            sb.Append("</tbody></table></div>");
        }

        // SQL Server (M8)
        var sqlRows = ordered.SelectMany(s => s.SqlInstances.Select(i => (Server: s, Inst: i))).ToList();
        sb.Append("<h2>SQL Server</h2>");
        if (sqlRows.Count == 0)
        {
            sb.Append("<p class=\"muted\">Keine SQL-Server-Instanzen gefunden.</p>");
        }
        else
        {
            sb.Append("<p class=\"muted\">Bewertung über die dbatools-Build-Referenz. CUs werden nicht automatisch installiert.</p>");
            sb.Append("<div class=\"wrap\"><table class=\"f\"><thead><tr><th>Server</th><th>Instanz</th><th>Produkt / Edition</th><th>Build</th>" +
                      "<th>Stand</th><th>Neueste</th><th>Status</th><th>Dienst</th><th>Support bis</th></tr></thead><tbody>");
            foreach (var (srv, i) in sqlRows)
            {
                var cls = i.Status switch { SqlStatus.Current => "ok", SqlStatus.Outdated => "warn", SqlStatus.Unsupported => "err", _ => "na" };
                var kb = string.IsNullOrEmpty(i.LatestKb) ? "" : $" <a href=\"{H(i.LatestKbUrl)}\">KB{H(i.LatestKb)}</a>";
                sb.Append("<tr>")
                  .Append($"<td>{H(srv.Name)}</td><td>{H(i.Name)}</td>")
                  .Append($"<td>{H(i.ProductName)}<br><span class=\"muted\">{H(i.Edition)}</span></td>")
                  .Append($"<td>{H(i.Build)}</td><td>{H(i.Level)}</td><td>{H(i.LatestBuild)}{kb}</td>")
                  .Append($"<td><span class=\"pill {cls}\">{H(i.StatusText)}</span></td>")
                  .Append($"<td>{H(i.ServiceState)}</td><td>{(i.SupportedUntil is DateTime su ? su.ToString("dd.MM.yyyy") : "–")}</td>")
                  .Append("</tr>");
            }
            sb.Append("</tbody></table></div>");
        }

        // Unerwünschte Software (M6-08): eigene Liste mit Grund
        var blocked = allSw.Where(x => x.Sw.Status == SoftwareStatus.Blocked).OrderBy(x => x.Sw.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Server.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (blocked.Count > 0)
        {
            sb.Append("<h2>Unerwünschte Software</h2><div class=\"wrap\"><table class=\"f\"><thead><tr><th>Software</th><th>Server</th>" +
                      "<th>Version</th><th>Grund</th></tr></thead><tbody>");
            foreach (var x in blocked)
                sb.Append("<tr>")
                  .Append($"<td><span class=\"pill err\">unerwünscht</span> {H(x.Sw.Name)}</td><td>{H(x.Server.Name)}</td>")
                  .Append($"<td>{H(x.Sw.InstalledVersion)}</td><td>{H(x.Sw.BlockedReason)}</td>")
                  .Append("</tr>");
            sb.Append("</tbody></table></div>");
        }

        // Software gesamt
        sb.Append("<h2>Software über alle Server</h2><div class=\"wrap\"><table class=\"f\"><thead><tr><th>Software</th><th>Hersteller</th>" +
                  "<th>Installationen</th><th>Versionen (Anzahl Server)</th><th>Neueste</th><th>Veraltet</th></tr></thead><tbody>");
        foreach (var g in allSw.GroupBy(x => x.Sw.Name, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var versions = g.GroupBy(x => x.Sw.InstalledVersion ?? "?")
                .OrderByDescending(v => Version.TryParse(v.Key, out var ver) ? ver : new Version(0, 0))
                .Select(v => $"<span title=\"{H(string.Join(", ", v.Select(x => x.Server.Name)))}\">{H(v.Key)} ({v.Count()})</span>");
            var latest = g.Select(x => x.Sw.LatestVersion).FirstOrDefault(v => !string.IsNullOrEmpty(v));
            var old = g.Count(x => x.Sw.Status == SoftwareStatus.Outdated);
            sb.Append("<tr>")
              .Append($"<td>{H(g.First().Sw.Name)}</td>")
              .Append($"<td>{H(g.Select(x => x.Sw.Publisher).FirstOrDefault(p => !string.IsNullOrEmpty(p)))}</td>")
              .Append($"<td>{g.Count()}</td>")
              .Append($"<td>{string.Join(", ", versions)}</td>")
              .Append($"<td>{H(latest ?? "–")}</td>")
              .Append($"<td>{(old > 0 ? $"<span class=\"pill warn\">{old}</span>" : "0")}</td>")
              .Append("</tr>");
        }
        sb.Append("</tbody></table></div>");

        // Installationen
        var history = InstallHistory.LoadLast(200);
        sb.Append("<h2>Letzte Installationen</h2>");
        if (history.Count == 0)
        {
            sb.Append("<p class=\"muted\">Noch keine Installationen über das Tool.</p>");
        }
        else
        {
            sb.Append("<div class=\"wrap\"><table class=\"f\"><thead><tr><th>Zeit</th><th>Server</th><th>Software</th><th>Von</th><th>Nach</th>" +
                      "<th>Methode</th><th>Ergebnis</th><th>Benutzer</th></tr></thead><tbody>");
            foreach (var h in history)
            {
                // M6-03: success without a confirming rescan is "warn", older records keep the exit-code view
                var cls = !h.Success ? "err" : h.Verified == false || h.RebootRequired ? "warn" : "ok";
                sb.Append("<tr>")
                  .Append($"<td>{h.Time:dd.MM.yyyy HH:mm}</td><td>{H(h.Server)}</td><td>{H(h.Software ?? h.AppId)}</td>")
                  .Append($"<td>{H(h.FromVersion)}</td><td>{(h.Action == "uninstall" ? "Deinstallation" : h.Action == "rollback" ? "Rollback " + H(h.ToVersion) : H(h.ToVersion))}</td><td>{H(h.Method)}</td>")   // M6-06, M6-07
                  .Append($"<td><span class=\"pill {cls}\">{H(h.Message)}</span></td><td>{H(h.User)}</td>")
                  .Append("</tr>");
            }
            sb.Append("</tbody></table></div>");
        }

        // Pro Server
        sb.Append("<h2>Details pro Server</h2>");
        foreach (var s in ordered)
        {
            sb.Append($"<details id=\"srv-{H(s.Name)}\" class=\"f-block\"><summary>{H(s.Name)}<span>{s.Software.Count} Programme · {s.OutdatedCount} veraltet · {H(s.AccessText)}</span></summary>");
            if (s.Software.Count == 0)
            {
                sb.Append($"<p class=\"muted\">Kein Inventar.{(string.IsNullOrEmpty(s.ScanError) ? "" : " " + H(s.ScanError))}</p>");
            }
            else
            {
                sb.Append("<div class=\"wrap\"><table class=\"f\"><thead><tr><th>Software</th><th>Hersteller</th><th>Installiert</th>" +
                          "<th>Neueste</th><th>Status</th><th>Support bis</th><th>Arch</th><th>Installiert am</th></tr></thead><tbody>");
                foreach (var sw in s.Software.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    sb.Append("<tr>")
                      .Append($"<td>{H(sw.Name)}</td><td>{H(sw.Publisher)}</td><td>{H(sw.InstalledVersion)}</td>")
                      .Append($"<td>{H(sw.LatestVersion ?? "–")}</td>")
                      .Append($"<td><span class=\"pill {SwClass(sw.Status)}\">{H(sw.StatusText)}</span></td>")
                      .Append($"<td>{SwSupport(sw)}</td>")
                      .Append($"<td>{H(sw.Architecture)}</td><td>{H(sw.InstallDateText)}</td>")
                      .Append("</tr>");
                }
                sb.Append("</tbody></table></div>");
            }
            UpdateSection(sb, s);
            EventSection(sb, s, eventMessages);
            sb.Append("</details>");
        }

        sb.Append("""
<script>
document.getElementById('q').addEventListener('input',function(){
  var q=this.value.trim().toLowerCase();
  document.querySelectorAll('table.f tbody tr').forEach(function(tr){
    tr.style.display=!q||tr.textContent.toLowerCase().indexOf(q)>=0?'':'none';});
  document.querySelectorAll('details.f-block').forEach(function(d){
    if(!q){d.open=false;return;}
    var hit=d.textContent.toLowerCase().indexOf(q)>=0;d.style.display=hit?'':'none';d.open=hit;});
});
(function(){
  var root=document.documentElement,m='auto';
  try{m=localStorage.getItem('ssm-report-theme')||'auto';}catch(e){}
  function set(v){
    m=v;if(v==='auto')root.removeAttribute('data-theme');else root.setAttribute('data-theme',v);
    document.querySelectorAll('.mode button').forEach(function(b){b.setAttribute('aria-pressed',b.dataset.m===v?'true':'false');});
    try{localStorage.setItem('ssm-report-theme',v);}catch(e){}
  }
  document.querySelectorAll('.mode button').forEach(function(b){b.addEventListener('click',function(){set(b.dataset.m);});});
  set(m);
})();
</script>
</main></body></html>
""");
        return sb.ToString();
    }

    /// <summary>CSS-Variablen aus der App-Palette (gleiche Farben wie im Tool).</summary>
    private static string CssVars(string key)
    {
        var p = ThemeService.Palettes.First(x => x.Key == key);
        string C(string name) => p.Colors[Array.IndexOf(ThemeService.Keys, name)];
        return $"--bg:{C("Bg")};--card:{C("Surface")};--panel:{C("Surface2")};--fg:{C("Text")};--muted:{C("Muted")};--line:{C("Border")};" +
               $"--accent:{C("AccentStrong")};--on-accent:{C("Bg")};" +
               $"--ok-bg:{C("OkBg")};--ok:{C("OkFg")};--warn-bg:{C("WarnBg")};--warn:{C("WarnFg")};" +
               $"--err-bg:{C("ErrBg")};--err:{C("ErrFg")};--na-bg:{C("NeuBg")};--na:{C("NeuFg")}";
    }

    private static void Card(StringBuilder sb, string value, string label)
        => sb.Append($"<div class=\"card\"><b>{H(value)}</b><span>{H(label)}</span></div>");
}
