using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerSoftwareManager.Services;

/// <summary>One line of data/audit.jsonl (ADR 0003). Field order is part of the format.</summary>
public sealed class AuditEntry
{
    public string Time { get; set; } = "";
    public string User { get; set; } = "";
    public string? CredentialUser { get; set; }
    public string Machine { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Server { get; set; }
    public string? Target { get; set; }
    public string? Result { get; set; }
    public string? Detail { get; set; }
    public string Prev { get; set; } = "";
}

/// <summary>Result of <see cref="AuditLog.Verify"/>: ok, or the first broken line (1-based, 0 = anchor/file).</summary>
public sealed record AuditVerifyResult(bool Ok, int Lines, int BrokenLine, string Message);

/// <summary>
/// Append-only, hash-chained audit log (ADR 0003). Every line carries the SHA256 of the previous
/// line; data/audit.anchor holds the hash of the last line. Never contains passwords or full
/// command lines – callers pass short texts, and <see cref="Redact"/> strips secret-looking values.
/// </summary>
public sealed class AuditLog
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly Regex SecretPattern = new(
        @"(?i)(password|passwort|passwd|pwd|kennwort|token|secret|apikey|api-key|credential)\s*[=:]\s*(""[^""]*""|'[^']*'|\S+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex SecretSwitch = new(
        @"(?i)(?<=\s|^)(-p|/p|-password|/password)(\s+|:)(""[^""]*""|\S+)", RegexOptions.CultureInvariant);

    public string Dir { get; }
    public string FilePath => Path.Combine(Dir, "audit.jsonl");
    public string AnchorPath => Path.Combine(Dir, "audit.anchor");

    public AuditLog(string dir) => Dir = dir;

    /// <summary>The tool's log in data\.</summary>
    public static AuditLog Default { get; } = new(Path.Combine(AppContext.BaseDirectory, "data"));

    /// <summary>User name of the alternate login of this session (never the password), null = current user.</summary>
    public static string? CredentialUser { get; set; }

    /// <summary>Copy every entry to the Application event log (settings.json AuditEventLog).</summary>
    public static bool EventLogEnabled { get; set; }
    public static string EventSource { get; set; } = "ServerSoftwareManager";
    private static bool _eventWarned;

    /// <summary>Raised when an entry could not be written (status-bar warning). The action is not rolled back.</summary>
    public static event Action<string>? WriteFailed;

    /// <summary>Writes an entry to the default log; never throws. False = not written (M15-04: a reboot then does not start).</summary>
    public static bool Write(string action, string? server = null, string? target = null, string? result = null, string? detail = null)
        => Default.Append(action, server, target, result, detail);

    public bool Append(string action, string? server = null, string? target = null, string? result = null, string? detail = null)
    {
        var e = new AuditEntry
        {
            Time = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            User = $"{Environment.UserDomainName}\\{Environment.UserName}",
            CredentialUser = string.IsNullOrWhiteSpace(CredentialUser) ? null : CredentialUser,
            Machine = Environment.MachineName,
            Action = action,
            Server = server,
            Target = Redact(target),
            Result = Redact(result),
            Detail = Redact(detail),
        };
        try
        {
            AppendCore(e);
        }
        catch (Exception ex)
        {
            Log.Error("Audit-Log schreiben fehlgeschlagen", ex);
            WriteFailed?.Invoke($"Audit-Log nicht geschrieben: {ex.Message}");
            return false;
        }
        return true;
    }

    /// <summary>Action of the entry that records a tail/anchor mismatch found while appending.</summary>
    public const string MismatchAction = "audit-anchor-mismatch";

    /// <summary>
    /// Appends with the chain hash; Prev is taken from the file under an exclusive write lock.
    /// Before appending, the file tail is compared with audit.anchor: a mismatch (lines deleted or
    /// edited at the end) is recorded as its own chained entry first, so the next append cannot
    /// hide it (review M6-01). Returns the written line.
    /// </summary>
    public string AppendEntry(AuditEntry e) => AppendCore(e).Last();

    private List<string> AppendCore(AuditEntry e)
    {
        var written = new List<string>();
        lock (Gate)
        {
            Directory.CreateDirectory(Dir);
            FileStream? fs = null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // Other writers (a second tool instance) are blocked; readers are allowed
                    fs = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                    break;
                }
                catch (IOException) when (attempt < 20)
                {
                    Thread.Sleep(50);
                }
            }
            using (fs)
            {
                var last = ReadLastLine(fs);
                var tailHash = last == null ? null : Hash(last);
                var anchor = File.Exists(AnchorPath) ? File.ReadAllText(AnchorPath).Trim() : null;
                if (string.IsNullOrEmpty(anchor)) anchor = null;
                if (!string.Equals(anchor, tailHash, StringComparison.OrdinalIgnoreCase))
                {
                    var m = new AuditEntry
                    {
                        Time = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                        User = $"{Environment.UserDomainName}\\{Environment.UserName}",
                        Machine = Environment.MachineName,
                        Action = MismatchAction,
                        Result = "Kette beschädigt",
                        Detail = $"audit.anchor {anchor ?? "fehlt"} passt nicht zum Dateiende {tailHash ?? "(leer)"}",
                    };
                    var mLine = WriteLine(fs, m, tailHash);
                    written.Add(mLine);
                    tailHash = Hash(mLine);
                }
                e.Prev = tailHash ?? Genesis;
                var line = WriteLine(fs, e, tailHash);
                written.Add(line);
                // Event copies inside the lock and before the anchor: same order as the file, and a failing
                // anchor write cannot drop a line that is already in the file (review M6-01, round 3)
                if (EventLogEnabled) foreach (var l in written) WriteEventLog(l);
                var tmp = AnchorPath + ".tmp";
                File.WriteAllText(tmp, Hash(line));
                File.Move(tmp, AnchorPath, overwrite: true);
                return written;
            }
        }
    }

    private static string WriteLine(FileStream fs, AuditEntry e, string? prevHash)
    {
        e.Prev = prevHash ?? Genesis;
        var line = JsonSerializer.Serialize(e, Json);
        fs.Seek(0, SeekOrigin.End);
        if (fs.Length > 0 && !EndsWithNewline(fs)) fs.WriteByte((byte)'\n');
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(true);
        return line;
    }

    /// <summary>Checks the chain and the anchor; reports the first broken line.</summary>
    public AuditVerifyResult Verify()
    {
        lock (Gate)
        {
            if (!File.Exists(FilePath))
                return File.Exists(AnchorPath) && File.ReadAllText(AnchorPath).Trim().Length > 0
                    ? new AuditVerifyResult(false, 0, 0, "audit.jsonl fehlt, audit.anchor ist vorhanden")
                    : new AuditVerifyResult(true, 0, 0, "leer");

            var lines = ReadLines();
            var prev = Genesis;
            for (var i = 0; i < lines.Count; i++)
            {
                AuditEntry? e;
                try { e = JsonSerializer.Deserialize<AuditEntry>(lines[i]); }
                catch { e = null; }
                if (e == null) return new AuditVerifyResult(false, lines.Count, i + 1, $"Zeile {i + 1}: kein gültiges JSON");
                if (!string.Equals(e.Prev, prev, StringComparison.OrdinalIgnoreCase))
                    return new AuditVerifyResult(false, lines.Count, i + 1,
                        i == 0 ? "Zeile 1: Kette beginnt nicht am Anfang (Zeilen davor gelöscht?)" : $"Zeile {i + 1}: Prev passt nicht zu Zeile {i} (Zeile {i} geändert oder Zeile dazwischen gelöscht)");
                if (e.Action == MismatchAction)
                    return new AuditVerifyResult(false, lines.Count, i + 1, $"Zeile {i + 1}: beim Schreiben festgestellt – {e.Detail}");
                prev = Hash(lines[i]);
            }

            var anchor = File.Exists(AnchorPath) ? File.ReadAllText(AnchorPath).Trim() : null;
            if (lines.Count == 0)
                return string.IsNullOrEmpty(anchor) ? new AuditVerifyResult(true, 0, 0, "leer")
                    : new AuditVerifyResult(false, 0, 0, "audit.jsonl leer, audit.anchor nicht");
            if (anchor == null) return new AuditVerifyResult(false, lines.Count, 0, "audit.anchor fehlt");
            if (!string.Equals(anchor, prev, StringComparison.OrdinalIgnoreCase))
                return new AuditVerifyResult(false, lines.Count, lines.Count, $"Letzte Zeile {lines.Count} passt nicht zu audit.anchor (letzte Zeile geändert, gelöscht oder angehängt)");
            return new AuditVerifyResult(true, lines.Count, 0, $"{lines.Count} Einträge, Kette intakt");
        }
    }

    /// <summary>Entries that match (M9-12: approval and one-time start of a maintenance window). Unreadable lines are skipped.</summary>
    public List<AuditEntry> Find(Func<AuditEntry, bool> match)
    {
        lock (Gate)
        {
            var list = new List<AuditEntry>();
            if (!File.Exists(FilePath)) return list;
            foreach (var l in ReadLines())
            {
                AuditEntry? e;
                try { e = JsonSerializer.Deserialize<AuditEntry>(l); }
                catch { continue; }
                if (e != null && match(e)) list.Add(e);
            }
            return list;
        }
    }

    /// <summary>Lines as written (without line breaks), empty lines skipped.</summary>
    private List<string> ReadLines()
    {
        using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var r = new StreamReader(fs, new UTF8Encoding(false));
        var list = new List<string>();
        while (r.ReadLine() is { } l)
            if (l.Length > 0) list.Add(l);
        return list;
    }

    public static string Hash(string line) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line.TrimEnd('\r')))).ToLowerInvariant();

    /// <summary>Removes values that look like passwords, tokens or secret switches.</summary>
    public static string? Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var t = SecretPattern.Replace(text, m => m.Groups[1].Value + "=***");
        t = SecretSwitch.Replace(t, m => m.Groups[1].Value + m.Groups[2].Value + "***");
        return t.Length > 2000 ? t[..2000] + " …" : t;
    }

    private static bool EndsWithNewline(FileStream fs)
    {
        fs.Seek(-1, SeekOrigin.End);
        var b = fs.ReadByte();
        fs.Seek(0, SeekOrigin.End);
        return b == '\n';
    }

    /// <summary>Last non-empty line, read backwards from the end (the file can grow large).</summary>
    private static string? ReadLastLine(FileStream fs)
    {
        if (fs.Length == 0) return null;
        const int Chunk = 8192;
        var buffer = new List<byte>();
        var pos = fs.Length;
        var started = false;
        while (pos > 0)
        {
            var size = (int)Math.Min(Chunk, pos);
            pos -= size;
            var chunk = new byte[size];
            fs.Seek(pos, SeekOrigin.Begin);
            fs.ReadExactly(chunk, 0, size);
            for (var i = size - 1; i >= 0; i--)
            {
                var b = chunk[i];
                if (b == '\n' || b == '\r')
                {
                    if (started) { buffer.Reverse(); return Encoding.UTF8.GetString(buffer.ToArray()); }
                    continue;
                }
                started = true;
                buffer.Add(b);
            }
        }
        if (!started) return null;
        buffer.Reverse();
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteEventLog(string line)
    {
        try
        {
            bool exists;
            try { exists = System.Diagnostics.EventLog.SourceExists(EventSource); }
            catch { exists = false; }
            if (!exists)
            {
                // The tool never creates the source: that needs admin rights on the admin PC
                if (!_eventWarned)
                {
                    _eventWarned = true;
                    Log.Error($"AuditEventLog: Ereignisquelle \"{EventSource}\" fehlt oder ist nicht lesbar. Einmalig als Admin anlegen: " +
                              $"New-EventLog -LogName Application -Source {EventSource}");
                }
                return;
            }
            // The exact line that was appended (incl. Prev, UTC time, machine): the event is the same record
            System.Diagnostics.EventLog.WriteEntry(EventSource, line, System.Diagnostics.EventLogEntryType.Information, 1000);
        }
        catch (Exception ex)
        {
            if (_eventWarned) return;
            _eventWarned = true;
            Log.Error("AuditEventLog: Schreiben ins Ereignisprotokoll fehlgeschlagen", ex);
        }
    }
}
