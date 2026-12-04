using System.IO;
using System.Text.Json;

namespace ServerSoftwareManager.Services;

public sealed class InstallRecord
{
    /// <summary>null = install (older records), "uninstall" = silent uninstall (M6-06).</summary>
    public string? Action { get; set; }

    public DateTime Time { get; set; }
    public string User { get; set; } = "";
    public string Server { get; set; } = "";
    public string AppId { get; set; } = "";
    public string? Software { get; set; }
    public string? FromVersion { get; set; }
    public string? ToVersion { get; set; }
    public string? Installer { get; set; }
    public string Method { get; set; } = "";
    public int? ExitCode { get; set; }
    public bool Success { get; set; }
    public bool RebootRequired { get; set; }

    /// <summary>M6-03: true = rescan shows the target version, false = not confirmed, null = failed or an older record.</summary>
    public bool? Verified { get; set; }

    /// <summary>Version the rescan found after the install (M6-03).</summary>
    public string? FoundVersion { get; set; }
    public string Message { get; set; } = "";
    public double Seconds { get; set; }
}

/// <summary>Protokoll aller Installationen (data/install-history.jsonl, eine Zeile pro Installation).</summary>
public static class InstallHistory
{
    private static readonly object Gate = new();

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "data", "install-history.jsonl");

    public static void Append(InstallRecord r)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, JsonSerializer.Serialize(r) + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Install-Historie schreiben fehlgeschlagen", ex);
        }
    }

    /// <summary>
    /// Every record, strictly: an unreadable file or line is an error, not an empty history. Used where a missing
    /// record would remove a protection (repo cleanup, review M6-07).
    /// </summary>
    public static bool TryLoadAll(out List<InstallRecord> records, out string? error)
    {
        records = new List<InstallRecord>();
        error = null;
        try
        {
            if (!File.Exists(FilePath)) return true;
            var n = 0;
            foreach (var line in File.ReadLines(FilePath))
            {
                n++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                InstallRecord? r;
                try { r = JsonSerializer.Deserialize<InstallRecord>(line); }
                catch (JsonException) { r = null; }
                if (r == null) { error = $"Zeile {n} von install-history.jsonl nicht lesbar"; return false; }
                records.Add(r);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "install-history.jsonl nicht lesbar: " + ex.Message;
            return false;
        }
    }

    public static List<InstallRecord> LoadLast(int count)
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<InstallRecord>();
            return File.ReadLines(FilePath)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => { try { return JsonSerializer.Deserialize<InstallRecord>(l); } catch { return null; } })
                .Where(r => r != null)
                .Select(r => r!)
                .TakeLast(count)
                .Reverse()
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Error("Install-Historie lesen fehlgeschlagen", ex);
            return new List<InstallRecord>();
        }
    }
}
