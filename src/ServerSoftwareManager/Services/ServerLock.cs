using System.IO;
using System.Linq;

namespace ServerSoftwareManager.Services;

/// <summary>
/// M9-12: one change per server across processes on this PC (GUI and maintenance window run). An exclusive file handle
/// in data\locks; Windows releases it when the process ends, so a crash never leaves a server locked. M20-02 reuses it.
/// </summary>
public sealed class ServerLock : IDisposable
{
    /// <summary>Locks this process holds for a whole run (maintenance window), by lock file name.</summary>
    private static readonly HashSet<string> Held = new(StringComparer.OrdinalIgnoreCase);

    private readonly FileStream? _fs;
    private readonly string? _heldKey;
    private ServerLock(FileStream? fs, string? heldKey = null) { _fs = fs; _heldKey = heldKey; }

    public static string Dir => Path.Combine(AppContext.BaseDirectory, "data", "locks");

    /// <summary>File name for a host: lower case, only a-z 0-9 . - (pure, for the self-test).</summary>
    public static string FileName(string host)
    {
        var s = new string((host ?? "").Trim().ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' ? c : '_').ToArray());
        return (s.Length == 0 ? "_" : s) + ".lock";
    }

    /// <summary>
    /// The lock, or null when another run holds this server. Inside a run of this process that holds the server
    /// (<see cref="Hold"/>), a no-op lock: the steps of that run (updates, installs, reboot) are covered by it.
    /// </summary>
    public static ServerLock? TryAcquire(string host)
    {
        lock (Held) if (Held.Contains(FileName(host))) return new ServerLock(null);
        return Open(host);
    }

    /// <summary>
    /// M9-12 (final review): holds the server for a whole maintenance window run, from the scan to the end of the
    /// reboot wait, so no GUI change or reboot lands between the scan and the window's own steps. Null when held elsewhere.
    /// </summary>
    public static ServerLock? Hold(string host)
    {
        var key = FileName(host);
        lock (Held)
        {
            if (Held.Contains(key)) return null;
            var l = Open(host, key);
            if (l != null) Held.Add(key);
            return l;
        }
    }

    private static ServerLock? Open(string host, string? heldKey = null)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var fs = new FileStream(Path.Combine(Dir, FileName(host)), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            return new ServerLock(fs, heldKey);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Error($"Serversperre {host}", ex);
            return null;
        }
    }

    public void Dispose()
    {
        if (_fs == null) return;
        if (_heldKey != null) lock (Held) Held.Remove(_heldKey);
        _fs.Dispose();
    }
}
