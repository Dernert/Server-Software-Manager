using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>One install the owner approved for a window, frozen at planning time (M9-11).</summary>
public sealed class WindowItem
{
    /// <summary>Stable ID of this item (8 hex); planning, selection and results use it (review M9-12).</summary>
    public string ItemId { get; set; } = "";
    public string Host { get; set; } = "";
    public string Server { get; set; } = "";
    public string AppId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? From { get; set; }
    public string To { get; set; } = "";
    /// <summary>Repo key of the installer (version, with architecture for {arch} apps); own packages: package version.</summary>
    public string RepoKey { get; set; } = "";
    /// <summary>SHA256 of the repo installer at planning; null for own packages (their pinned hashes are checked, M9-05).</summary>
    public string? Sha256 { get; set; }
    public bool IsPackage { get; set; }
    /// <summary>Own packages: SHA256 of the manifest (files with their hashes, installer, arguments, transforms) at planning.</summary>
    public string? PackageDigest { get; set; }
    public string? Architecture { get; set; }
    /// <summary>Catalog installers: InvocationSha of the effective silent arguments at planning.</summary>
    public string? InvocationSha { get; set; }
}

/// <summary>M15-05: one Windows update approved for a window, by its WUA update ID (validated GUID).</summary>
public sealed class WindowUpdate
{
    public string ItemId { get; set; } = "";
    public string Host { get; set; } = "";
    public string Server { get; set; } = "";
    public string UpdateId { get; set; } = "";
    public string Kb { get; set; } = "";
    public string Title { get; set; } = "";
}

/// <summary>Result line of a window run (M9-12).</summary>
public sealed class WindowItemResult
{
    public string ItemId { get; set; } = "";
    public string Server { get; set; } = "";
    public string AppId { get; set; } = "";
    public string To { get; set; } = "";
    /// <summary>installed / failed / skipped.</summary>
    public string Outcome { get; set; } = "";
    public string? Detail { get; set; }
}

public enum WindowStatus { Planned, Running, Done, DoneWithErrors, Failed, Missed }

/// <summary>
/// M9-11: a one-time maintenance window. Stored in data\windows\&lt;id&gt;.json; the Windows task on the admin PC
/// runs "ServerSoftwareManager.exe --window &lt;id&gt;". Installs only the frozen items, never a newer version.
/// </summary>
public sealed class MaintenanceWindow
{
    public string Id { get; set; } = "";
    public DateTime Created { get; set; }
    public string CreatedBy { get; set; } = "";
    /// <summary>Local time on the admin PC.</summary>
    public DateTime Start { get; set; }
    /// <summary>No server starts after this time (local).</summary>
    public DateTime LatestEnd { get; set; }
    public string Account { get; set; } = "";
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public WindowStatus Status { get; set; } = WindowStatus.Planned;
    public List<WindowItem> Items { get; set; } = new();
    /// <summary>M15-05: Windows updates per server (installed before the software, via the SYSTEM task of M15-03).</summary>
    public List<WindowUpdate> Updates { get; set; } = new();
    /// <summary>M15-05 / ADR 0006: hosts the owner ticked "Neustart danach"; restarted only when a reboot is pending.</summary>
    public List<string> RebootHosts { get; set; } = new();
    public DateTime? RunStarted { get; set; }
    public DateTime? RunEnded { get; set; }
    public List<WindowItemResult> Results { get; set; } = new();
    public string? Error { get; set; }
    /// <summary>SHA256 of the approved plan (see Digest); also in the audit entry "window-planned".</summary>
    public string PlanDigest { get; set; } = "";

    [JsonIgnore] public int ServerCount => Items.Select(i => i.Host).Concat(Updates.Select(u => u.Host)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    /// <summary>Software installs plus Windows updates.</summary>
    [JsonIgnore] public int TotalCount => Items.Count + Updates.Count;
    [JsonIgnore] public string TaskName => "Window-" + Id;

    [JsonIgnore]
    public string StatusText => Status switch
    {
        WindowStatus.Planned => "geplant",
        WindowStatus.Running => "läuft",
        WindowStatus.Done => "fertig",
        WindowStatus.DoneWithErrors => "mit Fehlern",
        WindowStatus.Missed => "verpasst",
        _ => "fehlgeschlagen",
    };

    [JsonIgnore]
    public string SummaryText
    {
        get
        {
            var items = $"{ServerCount} Server · {Items.Count} Software · {Updates.Count} Windows Updates" + (RebootHosts.Count > 0 ? $" · Neustart: {RebootHosts.Count}" : "");
            if (Status is WindowStatus.Planned or WindowStatus.Running) return items;
            if (Error != null && Results.Count == 0) return items + " · " + Error;
            var ok = Results.Count(r => r.Outcome == "installed");
            var total = TotalCount;
            var skipped = Results.Count(r => r.Outcome == "skipped");
            return $"{ok} von {total} installiert" + (skipped > 0 ? $" · {skipped} übersprungen" : "")
                   + (Results.Count(r => r.Outcome == "failed") is int f and > 0 ? $" · {f} Fehler" : "");
        }
    }
}

public static class MaintenanceWindowStore
{
    public static string Dir => Path.Combine(AppContext.BaseDirectory, "data", "windows");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Window IDs are 12 lower-case hex characters: the only form that reaches a task name or a command line.</summary>
    public static bool IsValidId(string? id) => id is { Length: 12 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>Name for ServerLock that serializes run and delete of one window.</summary>
    public static string LockName(string id) => "_window-" + id;   // '_' never occurs in a host name

    public static string NewItemId() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// SHA256 over everything that was approved: ID, times, account and every item with host, app, versions, repo key,
    /// architecture and hashes. Written to the audit at planning; the run refuses a plan file with another digest
    /// (review M9-11/12: the JSON file alone is no approval).
    /// </summary>
    public static string Digest(MaintenanceWindow w)
    {
        // Structured (JSON escapes every value) and in execution order: reordering items changes the digest
        // (re-review M9-11)
        var plan = new
        {
            w.Id, Start = w.Start.ToString("o"), LatestEnd = w.LatestEnd.ToString("o"), Account = w.Account.ToLowerInvariant(),
            Items = w.Items.Select(i => new[] { i.ItemId, i.Host.ToLowerInvariant(), i.AppId, i.From ?? "", i.To, i.RepoKey, i.Sha256 ?? "",
                i.IsPackage ? "pkg" : "file", i.PackageDigest ?? "", i.Architecture ?? "", i.InvocationSha ?? "" }),
            Updates = w.Updates.Select(u => new[] { u.ItemId, u.Host.ToLowerInvariant(), u.UpdateId.ToLowerInvariant(), u.Kb }),
            Reboot = w.RebootHosts.Select(h => h.ToLowerInvariant()).OrderBy(h => h, StringComparer.Ordinal),
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(plan)))).ToLowerInvariant();
    }

    /// <summary>
    /// SHA256 of how a catalog installer is started (silent arguments, unsigned approval). Only the hash is stored: silent
    /// arguments can contain license keys (re-review M9-12: same bytes with other options must not run).
    /// </summary>
    public static string InvocationSha(string? silent, bool allowUnsigned) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((silent ?? "") + "\n" + (allowUnsigned ? "unsigned-ok" : "signed")))).ToLowerInvariant();

    /// <summary>SHA256 of a package manifest as the tool reads it (all fields, file hashes included).</summary>
    public static string ManifestDigest(PackageManifest m) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(m)))).ToLowerInvariant();

    public static string PathFor(string id) =>
        IsValidId(id) ? Path.Combine(Dir, id + ".json") : throw new ArgumentException("ungültige Fenster-ID");

    public static void Save(MaintenanceWindow w)
    {
        Directory.CreateDirectory(Dir);
        var path = PathFor(w.Id);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(w, Options), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    public static MaintenanceWindow? Load(string id)
    {
        if (!IsValidId(id)) return null;
        var path = PathFor(id);
        if (!File.Exists(path)) return null;
        var w = JsonSerializer.Deserialize<MaintenanceWindow>(File.ReadAllText(path), Options);
        return w != null && w.Id == id ? w : null;
    }

    public static List<MaintenanceWindow> LoadAll()
    {
        var list = new List<MaintenanceWindow>();
        if (!Directory.Exists(Dir)) return list;
        foreach (var f in Directory.GetFiles(Dir, "*.json"))
        {
            try
            {
                if (Load(Path.GetFileNameWithoutExtension(f)) is { } w) list.Add(w);
            }
            catch (Exception ex)
            {
                Log.Error($"Wartungsfenster {Path.GetFileName(f)} unlesbar", ex);
            }
        }
        return list.OrderByDescending(w => w.Start).ToList();
    }

    public static void Delete(string id)
    {
        var p = PathFor(id);
        if (File.Exists(p)) File.Delete(p);
    }

    public static string? Sha256Of(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch (Exception ex)
        {
            Log.Error($"SHA256 {path}", ex);
            return null;
        }
    }

    /// <summary>Planning rules (pure): start in the future, end after the start and at most 24 h later, at least one item.</summary>
    public static string? PlanError(DateTime start, DateTime latestEnd, int items, DateTime now)
    {
        if (items == 0) return "nichts ausgewählt";
        if (start <= now.AddMinutes(5)) return "Start muss mindestens 5 Minuten in der Zukunft liegen";
        if (latestEnd <= start) return "„Spätestens bis“ muss nach dem Start liegen";
        if (latestEnd - start > TimeSpan.FromHours(24)) return "Fenster höchstens 24 Stunden";
        return null;
    }

    /// <summary>
    /// Pure (M9-12): null = the run may start. Only a planned window, never twice, not more than 5 minutes early and
    /// never after the latest end (a late task start must not install outside the window).
    /// </summary>
    public static string? RunRefusal(MaintenanceWindow w, DateTime now)
    {
        if (w.Status != WindowStatus.Planned || w.RunStarted != null) return $"Status „{w.StatusText}“: kein zweiter Lauf";
        if (now < w.Start.AddMinutes(-5)) return $"zu früh (Start {w.Start:dd.MM.yyyy HH:mm})";
        if (now > w.LatestEnd) return $"nach „Spätestens bis“ ({w.LatestEnd:dd.MM.yyyy HH:mm})";
        if (w.Items.Count == 0 && w.Updates.Count == 0) return "keine Installationen geplant";
        if (w.Updates.Any(u => !UpdateInstallService.IsValidUpdateId(u.UpdateId))) return "ungültige Update-ID im Plan";
        return null;
    }

    /// <summary>A planned window whose latest end passed without a run is "verpasst" (PC off, task disabled).</summary>
    public static bool IsMissed(MaintenanceWindow w, DateTime now) =>
        w.Status == WindowStatus.Planned && w.RunStarted == null && now > w.LatestEnd;
}
