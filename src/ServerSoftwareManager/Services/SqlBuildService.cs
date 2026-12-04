using System.IO;
using System.Net.Http;
using System.Text.Json;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// SQL-Server-Patchstand über die öffentliche Build-Referenz von dbatools
/// (Build → SP/CU/KB, Release-Datum, Supportende). Zwischengespeichert in data/sqlbuilds.json.
/// Es wird nichts installiert, nur bewertet.
/// </summary>
public sealed class SqlBuildService : IDisposable
{
    public sealed record Entry(int Major, int Minor, int Build, string Version, string? Name, string? Sp, string? Cu,
        string? Kb, DateTime? ReleaseDate, DateTime? SupportedUntil, bool Retired);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private List<Entry>? _entries;

    public DateTime? LastUpdated { get; private set; }
    public int Count => _entries?.Count ?? 0;

    public static string CachePath => Path.Combine(AppContext.BaseDirectory, "data", "sqlbuilds.json");

    public SqlBuildService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ServerSoftwareManager/0.8");
    }

    /// <summary>Lädt den Cache. Ist er älter als erlaubt (oder force), wird neu heruntergeladen. Fällt bei Fehlern auf den Cache zurück.</summary>
    /// <summary>The last EnsureAsync could not download the reference (cache may still be used).</summary>
    public bool LastFailed { get; private set; }

    public async Task<string> EnsureAsync(AppSettings s, bool force, CancellationToken ct)
    {
        LastFailed = false;
        var cacheAge = File.Exists(CachePath) ? DateTime.Now - File.GetLastWriteTime(CachePath) : TimeSpan.MaxValue;
        if (!force && cacheAge < TimeSpan.FromHours(Math.Max(1, s.SqlBuildRefMaxAgeHours)) && TryLoad(File.ReadAllText(CachePath)))
            return $"SQL-Build-Referenz aus Cache (Stand {LastUpdated:dd.MM.yyyy}, {Count} Builds)";

        try
        {
            if (!Uri.TryCreate(s.SqlBuildRefUrl, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"SqlBuildRefUrl muss eine https-Adresse sein: {s.SqlBuildRefUrl}");
            var json = await _http.GetStringAsync(u, ct);
            if (!TryLoad(json)) throw new InvalidDataException("Build-Referenz hat ein unerwartetes Format.");
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            await File.WriteAllTextAsync(CachePath, json, ct);
            Log.Info($"SQL-Build-Referenz geladen: Stand {LastUpdated:yyyy-MM-dd}, {Count} Builds");
            return $"SQL-Build-Referenz aktualisiert (Stand {LastUpdated:dd.MM.yyyy}, {Count} Builds)";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastFailed = true;   // M7-01: counts as a source error for the exit code
            Log.Error("SQL-Build-Referenz laden fehlgeschlagen", ex);
            if (File.Exists(CachePath) && TryLoad(File.ReadAllText(CachePath)))
                return $"SQL-Build-Referenz: Download fehlgeschlagen ({ex.Message}), nutze Cache vom {LastUpdated:dd.MM.yyyy}";
            return $"SQL-Build-Referenz nicht verfügbar: {ex.Message}";
        }
    }

    /// <summary>Nur den Cache laden (Programmstart, kein Netzwerk).</summary>
    public void LoadCache()
    {
        try
        {
            if (File.Exists(CachePath)) TryLoad(File.ReadAllText(CachePath));
        }
        catch (Exception ex)
        {
            Log.Error("SQL-Build-Cache nicht lesbar", ex);
        }
    }

    public bool TryLoad(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("Data", out var data) || data.ValueKind != JsonValueKind.Array) return false;

            var list = new List<Entry>();
            foreach (var e in data.EnumerateArray())
            {
                var version = Str(e, "Version");
                var parts = ParseVersion(version);
                if (parts == null) continue;
                list.Add(new Entry(parts.Value.Major, parts.Value.Minor, parts.Value.Build, version!,
                    Str(e, "Name"), Str(e, "SP"), Str(e, "CU"), Kb(e),
                    Date(Str(e, "ReleaseDate")), Date(Str(e, "SupportedUntil")),
                    e.TryGetProperty("Retired", out var r) && r.ValueKind == JsonValueKind.True));
            }
            if (list.Count < 50) return false;

            _entries = list.OrderBy(x => x.Major).ThenBy(x => x.Minor).ThenBy(x => x.Build).ToList();
            LastUpdated = Date(Str(root, "LastUpdated"));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Bewertet alle SQL-Instanzen. Auf dem UI-Thread aufrufen.</summary>
    public void Apply(IEnumerable<ServerInfo> servers)
    {
        foreach (var srv in servers)
        {
            if (srv.SysInfo?.SqlInstances is not { Count: > 0 } list) continue;
            foreach (var inst in list) Evaluate(inst);
            srv.RefreshSysInfo();
        }
    }

    public void Evaluate(SqlInstance inst)
    {
        inst.ProductName = inst.Build = inst.Level = inst.Kb = inst.LatestBuild = inst.LatestLevel = inst.LatestKb = null;
        inst.ReleaseDate = inst.SupportedUntil = null;

        var b = Normalize(ParseVersion(inst.PatchLevel) ?? ParseVersion(inst.Version));
        if (b == null)
        {
            Set(inst, SqlStatus.Unknown, "Version nicht lesbar");
            return;
        }
        inst.Build = $"{b.Value.Major}.{b.Value.Minor}.{b.Value.Build}";

        if (_entries == null)
        {
            Set(inst, SqlStatus.Unknown, "Build-Referenz fehlt (\"Updates prüfen\")");
            return;
        }

        var major = _entries.Where(e => e.Major == b.Value.Major && e.Minor == b.Value.Minor).ToList();
        if (major.Count == 0)
        {
            Set(inst, SqlStatus.Unknown, "Hauptversion nicht in der Build-Referenz");
            return;
        }
        var name = major.FirstOrDefault(e => e.Name != null)?.Name;
        inst.ProductName = name != null ? $"SQL Server {name}" : $"SQL Server {b.Value.Major}.{b.Value.Minor}";

        // Durchlauf: SP- und CU-Stand für jeden Build mitführen.
        var labeled = new List<(Entry E, string Label, string Sp, bool OnCu, DateTime? Support)>();
        string sp = "RTM";
        string? cu = null;
        var supportBySp = new Dictionary<string, DateTime?>();
        foreach (var e in major)
        {
            if (e.Name != null && e.Sp == null && e.Cu == null) continue; // reiner Namenseintrag
            if (e.Sp != null) { sp = e.Sp; cu = null; }
            if (e.SupportedUntil != null) supportBySp[sp] = e.SupportedUntil;
            if (e.Cu != null) cu = e.Cu;
            var label = sp + (cu != null ? " " + cu : "");
            if (e.Sp == null && e.Cu == null) label += cu != null ? " + Update" : " GDR";
            labeled.Add((e, label, sp, cu != null, null));
        }
        labeled = labeled.Select(x => (x.E, x.Label, x.Sp, x.OnCu, supportBySp.GetValueOrDefault(x.Sp))).ToList();
        var valid = labeled.Where(x => !x.E.Retired).ToList();
        if (valid.Count == 0)
        {
            Set(inst, SqlStatus.Unknown, "Keine Builds in der Referenz");
            return;
        }

        var current = labeled.LastOrDefault(x => x.E.Build <= b.Value.Build);
        if (current.E == null)
        {
            Set(inst, SqlStatus.Unknown, "Build älter als die Referenz");
            return;
        }
        var exact = current.E.Build == b.Value.Build;
        inst.Level = (exact ? "" : "~ ") + current.Label;
        inst.Kb = current.E.Kb;
        inst.ReleaseDate = current.E.ReleaseDate;
        inst.SupportedUntil = current.Support;

        // GDR-Zweig: kein CU installiert, aber im SP-Level gibt es CUs → mit dem neuesten GDR desselben Levels vergleichen.
        var latestCu = valid.Last();
        var target = latestCu;
        var gdrNote = "";
        if (!current.OnCu)
        {
            var firstCu = valid.FirstOrDefault(x => x.Sp == current.Sp && x.OnCu);
            if (firstCu.E != null)
            {
                var gdr = valid.LastOrDefault(x => x.Sp == current.Sp && !x.OnCu && x.E.Build < firstCu.E.Build);
                if (gdr.E != null)
                {
                    target = gdr;
                    gdrNote = $" (GDR-Zweig; CU-Zweig: {latestCu.Label} {latestCu.E.Version})";
                }
            }
        }
        // Neuere SP vorhanden (z. B. SQL 2016 SP2 → SP3): immer mit dem neuesten Build vergleichen.
        if (target.Sp != latestCu.Sp) target = latestCu;

        inst.LatestBuild = target.E.Version;
        inst.LatestLevel = target.Label + gdrNote;
        inst.LatestKb = target.E.Kb;

        if (inst.SupportedUntil is DateTime su && su.Date < DateTime.Today)
        {
            Set(inst, SqlStatus.Unsupported, $"Support endete am {su:dd.MM.yyyy}");
            return;
        }
        if (b.Value.Build >= target.E.Build)
            Set(inst, SqlStatus.Current, "aktuell" + gdrNote);
        else
            Set(inst, SqlStatus.Outdated, $"veraltet · neueste: {target.Label} ({target.E.Version}, KB{target.E.Kb})" + gdrNote);
    }

    private static void Set(SqlInstance i, SqlStatus s, string text)
    {
        i.Status = s;
        i.StatusText = text;
    }

    /// <summary>
    /// Die Registry (Setup\PatchLevel) kodiert den Service Pack in der Nebenversion: 13.2.5888 = SQL 2016 SP2,
    /// 10.53.6000 = SQL 2008 R2 SP3. Die Build-Referenz nutzt 13.0.5888 bzw. 10.50.6000.
    /// </summary>
    private static (int Major, int Minor, int Build)? Normalize((int Major, int Minor, int Build)? v)
    {
        if (v is not { } x) return null;
        if (x.Major >= 11) return (x.Major, 0, x.Build);
        if (x.Major == 10) return (10, x.Minor >= 50 ? 50 : 0, x.Build);
        return x;
    }

    private static (int Major, int Minor, int Build)? ParseVersion(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var p = v.Split('.');
        if (p.Length < 3) return null;
        return int.TryParse(p[0], out var a) && int.TryParse(p[1], out var b) && int.TryParse(p[2], out var c) ? (a, b, c) : null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : null;

    private static string? Kb(JsonElement e)
    {
        if (!e.TryGetProperty("KBList", out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.ToString(),
            JsonValueKind.Array => v.EnumerateArray().Select(x => x.ToString()).LastOrDefault(),
            _ => null,
        };
    }

    private static DateTime? Date(string? s) => DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out var d) ? d : null;

    public void Dispose() => _http.Dispose();
}
