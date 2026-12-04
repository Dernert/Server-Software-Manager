using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Manual pilot marks (data/pilot.json, M6-09). A manual mark wins over the OU rule.</summary>
public sealed class PilotFile
{
    public List<string> Pilot { get; set; } = new();
    public List<string> NotPilot { get; set; } = new();
}

/// <summary>Result of the pilot gate for one (app, version) on a non-pilot server.</summary>
public sealed record PilotGateResult(bool Open, string? Text);

/// <summary>Pilot group membership and the rollout gate (M6-09). The decisions are pure functions (self-test).</summary>
public static class PilotGroup
{
    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "data", "pilot.json");

    /// <summary>Compiles the OU rules from settings.json (PilotOus); broken ones are logged and skipped.</summary>
    public static List<Regex> CompileOus(IEnumerable<string>? ous)
    {
        var list = new List<Regex>();
        foreach (var o in ous ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(o)) continue;
            try { list.Add(new Regex(o, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))); }
            catch (ArgumentException ex) { Log.Error($"settings.json: ungültige PilotOus-Regex {o}", ex); }
        }
        return list;
    }

    /// <summary>"Pilot" (manual), "Pilot (OU)" (rule) or null. NotPilot wins over an OU rule.</summary>
    public static string? Source(string serverName, string? ou, IReadOnlyList<Regex> ous, PilotFile file)
    {
        if (file.NotPilot.Any(n => string.Equals(n, serverName, StringComparison.OrdinalIgnoreCase))) return null;
        if (file.Pilot.Any(n => string.Equals(n, serverName, StringComparison.OrdinalIgnoreCase))) return "Pilot";
        if (!string.IsNullOrEmpty(ou))
            foreach (var r in ous)
            {
                try { if (r.IsMatch(ou)) return "Pilot (OU)"; }
                catch (RegexMatchTimeoutException) { /* no match */ }
            }
        return null;
    }

    /// <summary>Strict read: a missing file is empty, an unreadable one throws (never overwritten, never treated as empty).</summary>
    public static PilotFile Load(string? path = null)
    {
        path ??= FilePath;
        if (!File.Exists(path)) return new PilotFile();
        try
        {
            var f = JsonSerializer.Deserialize<PilotFile>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new PilotFile();
            f.Pilot ??= new(); f.NotPilot ??= new();
            return f;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException($"pilot.json nicht lesbar ({ex.Message})", ex);
        }
    }

    public static void Save(PilotFile f, string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(f, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Manual mark: pilot on/off, removing the opposite mark. A server whose OU makes it pilot gets NotPilot.</summary>
    public static PilotFile Mark(PilotFile f, string serverName, bool pilot, bool ouSaysPilot)
    {
        var r = new PilotFile
        {
            Pilot = f.Pilot.Where(n => !string.Equals(n, serverName, StringComparison.OrdinalIgnoreCase)).ToList(),
            NotPilot = f.NotPilot.Where(n => !string.Equals(n, serverName, StringComparison.OrdinalIgnoreCase)).ToList(),
        };
        if (pilot && !ouSaysPilot) r.Pilot.Add(serverName);
        if (!pilot && ouSaysPilot) r.NotPilot.Add(serverName);
        return r;
    }

    /// <summary>
    /// What runs for one combination of ticks (M6-09 confirmation): the pre-install decision (already with the reboot
    /// and maintenance ticks) skips an item; otherwise a pilot block holds it back unless the override tick is set.
    /// </summary>
    public static (List<T> Run, List<(T Item, string Reason)> Skipped, List<(T Item, string Reason)> Locked) SplitRun<T>(
        IEnumerable<T> items, Func<T, (bool Install, string? Reason)> decide, Func<T, string?> pilotBlock, bool overridePilot)
    {
        var run = new List<T>();
        var skipped = new List<(T, string)>();
        var locked = new List<(T, string)>();
        foreach (var i in items)
        {
            var (install, reason) = decide(i);
            if (!install) { skipped.Add((i, reason ?? "übersprungen")); continue; }
            var block = pilotBlock(i);
            if (block != null && !overridePilot) { locked.Add((i, block)); continue; }
            run.Add(i);
        }
        return (run, skipped, locked);
    }

    /// <summary>
    /// One pilot server's state for an app: whether its inventory is valid, the matching inventory rows (presence decides,
    /// a row without version still counts as present) and its history records for the app (only for the message).
    /// </summary>
    public sealed record PilotApp(string Server, bool Scanned, IReadOnlyList<(string? Version, string? Arch)> Found, IReadOnlyList<InstallRecord> History);

    /// <summary>
    /// Gate for (app, <paramref name="target"/>) on a non-pilot server. The current inventory of the pilots is the evidence,
    /// judged by the same rule as the post-install check (<see cref="InstallVerify.Evaluate"/>: release line, architecture,
    /// exact version for a rollback), so an old success or a parallel major line never opens it (review M6-09).
    /// Open when no scanned pilot has the app (owner decision, with a note) or every pilot that has it is verified.
    /// An unscanned pilot blocks: it may have the app.
    /// </summary>
    public static PilotGateResult Evaluate(string target, int? compareParts, string? arch, bool exact, IEnumerable<PilotApp> pilots)
    {
        var blocking = new List<string>();
        var withApp = 0;
        foreach (var p in pilots.OrderBy(p => p.Server, StringComparer.OrdinalIgnoreCase))
        {
            if (!p.Scanned) { blocking.Add($"{p.Server} nicht gescannt"); continue; }
            if (p.Found.Count == 0) continue;
            withApp++;
            if (InstallVerify.Evaluate(true, false, true, p.Found, target, compareParts, arch, exact).Verified == true) continue;
            var last = p.History.Where(h => h.Action != "uninstall" && h.ToVersion != null && VersionUtil.Compare(h.ToVersion, target, compareParts) == 0)
                .OrderByDescending(h => h.Time).FirstOrDefault();
            blocking.Add(last == null ? (p.Found.All(f => string.IsNullOrWhiteSpace(f.Version)) ? $"{p.Server} Version unbekannt" : $"{p.Server} fehlt noch")
                : !last.Success ? $"{p.Server} fehlgeschlagen"
                : $"{p.Server} nicht bestätigt");
        }
        if (blocking.Count > 0) return new PilotGateResult(false, string.Join(", ", blocking));
        return withApp == 0 ? new PilotGateResult(true, "kein Pilot hat die App") : new PilotGateResult(true, null);
    }
}
