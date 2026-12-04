using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace ServerSoftwareManager.Services;

/// <param name="Error">Nur bei Fehlschlag (FilePath ist dann null).</param>
/// <param name="Note">Hinweis bei Erfolg, z. B. "vom Hersteller nicht signiert, Prüfsumme bestätigt".</param>
public sealed record DownloadResult(string? FilePath, bool FromCache, string? Signer, string? Error, string? Note = null);

/// <summary>
/// Lädt Installer in das Repo: &lt;RepoPath&gt;\&lt;AppId&gt;\&lt;Version&gt;\&lt;Datei&gt;.
/// Prüft SHA256 (falls Evergreen einen liefert) und die Authenticode-Signatur.
/// </summary>
public sealed class DownloadService : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 10 })
    {
        Timeout = TimeSpan.FromMinutes(30),
    };

    public DownloadService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ServerSoftwareManager/0.3");
    }

    public static string RepoRoot(AppSettings s) =>
        EvergreenService.ResolvePath(string.IsNullOrWhiteSpace(s.RepoPath) ? "Repo" : s.RepoPath)!;

    public static string VersionDir(AppSettings s, string appId, string version) =>
        Path.Combine(RepoRoot(s), Safe(appId), Safe(version));

    /// <summary>F-10: source address recorded in download.json (scheme, host, path), null when missing or unreadable.</summary>
    public static string? CachedSource(AppSettings s, string appId, string version)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(VersionDir(s, appId, version), "download.json")));
            return doc.RootElement.TryGetProperty("Source", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>F-08: download.json marks a per-architecture folder (written since F-08).</summary>
    public static bool IsArchFolder(AppSettings s, string appId, string version)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(VersionDir(s, appId, version), "download.json")));
            return doc.RootElement.TryGetProperty("ArchFolder", out var a) && a.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>F-08: architecture recorded in download.json, null when missing or unreadable.</summary>
    public static string? CachedArch(AppSettings s, string appId, string version)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(VersionDir(s, appId, version), "download.json")));
            return doc.RootElement.TryGetProperty("Arch", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or KeyNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Bereits geladener und geprüfter Installer, sonst null.</summary>
    public static string? FindCached(AppSettings s, string appId, string version)
    {
        var meta = Path.Combine(VersionDir(s, appId, version), "download.json");
        if (!File.Exists(meta)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(meta));
            var file = doc.RootElement.GetProperty("File").GetString();
            if (file == null) return null;
            var path = Path.Combine(VersionDir(s, appId, version), file);
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Installer already in the repo, checked again before a rollback (M6-07): SHA256 against the value written to
    /// download.json at download time, then Authenticode. Never downloads; a mismatch blocks the file.
    /// </summary>
    /// <param name="requiredArch">For apps whose download depends on the architecture: the file must be recorded for it (review M6-07).</param>
    public static async Task<DownloadResult> VerifyCachedAsync(AppSettings s, string appId, string version, bool allowUnsigned,
        string? requiredArch, CancellationToken ct)
    {
        var dir = VersionDir(s, appId, version);
        string? file, sha, arch;
        bool unsignedApproved;
        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "download.json"), ct));
            var root = doc.RootElement;
            file = root.TryGetProperty("File", out var f) ? f.GetString() : null;
            sha = root.TryGetProperty("Sha256", out var h) ? h.GetString() : null;
            arch = root.TryGetProperty("Arch", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            unsignedApproved = root.TryGetProperty("UnsignedApproved", out var u) && u.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new DownloadResult(null, true, null, $"Installer {appId} {version} fehlt im Repo (download.json nicht lesbar)");
        }
        if (string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(sha) || file != Safe(file))
            return new DownloadResult(null, true, null, $"download.json von {appId} {version} unvollständig – gesperrt");
        // Architecture-dependent download: older entries without "Arch" or another architecture are refused
        if (requiredArch != null && !string.Equals(arch, requiredArch, StringComparison.OrdinalIgnoreCase))
            return new DownloadResult(null, true, null, $"Installer {appId} {version} im Repo ist für {arch ?? "unbekannte Architektur"}, Server braucht {requiredArch} – gesperrt");
        var path = Path.Combine(dir, file);
        if (!File.Exists(path)) return new DownloadResult(null, true, null, $"Installer {appId} {version} fehlt im Repo");
        if (!string.Equals(await HashFileAsync(path, ct), sha.Trim(), StringComparison.OrdinalIgnoreCase))
            return new DownloadResult(null, true, null, $"Installer {appId} {version} im Repo geändert (SHA256 passt nicht zu download.json) – gesperrt");
        var sig = Authenticode.Verify(path);
        if (sig.Valid || !s.RequireSignature) return new DownloadResult(path, true, sig.Signer, null);
        // Unsigned only with the evidence written at download time (source SHA256 matched) and no signature at all,
        // never a broken one (review M6-07)
        if (allowUnsigned && unsignedApproved && sig.NoSignature) return new DownloadResult(path, true, null, null, UnsignedOkNote);
        return new DownloadResult(null, true, sig.Signer, $"{sig.Message} – Installer {appId} {version} gesperrt (RequireSignature=true)");
    }

    /// <param name="allowUnsigned">Unsigniert zulassen, aber nur mit passendem SHA256 aus Evergreen.</param>
    public async Task<DownloadResult> DownloadAsync(AppSettings s, string appId, string version, string uri, string? sha256,
        IProgress<(long Done, long? Total)>? progress, CancellationToken ct, bool allowUnsigned = false, string? arch = null, bool perArch = false)
    {
        // F-08: architecture-dependent apps are stored per architecture and always record it
        if (perArch) arch = RepoRetention.ArchOf(arch);
        // "@" separates version and architecture in the repo key; a source version with "@" would collide (re-review F-08)
        if ((perArch ? RepoRetention.SplitKey(version).Version : version).Contains('@'))
            return new DownloadResult(null, false, null, $"Version {version} von {appId} enthält \"@\" – wird nicht geladen");
        var cached = FindCached(s, appId, version);
        if (cached != null && perArch && (!string.Equals(CachedArch(s, appId, version), arch, StringComparison.OrdinalIgnoreCase) || !IsArchFolder(s, appId, version)))
            return new DownloadResult(null, true, null,
                $"Installer {appId} {version} im Repo ist für {CachedArch(s, appId, version) ?? "unbekannte Architektur"}"
                + (IsArchFolder(s, appId, version) ? "" : " (alter Ordner ohne F-08-Markierung)") + $", gebraucht {arch} – gesperrt");
        var unsignedOk = allowUnsigned && !string.IsNullOrWhiteSpace(sha256);
        if (cached != null)
        {
            // A known SHA256 must match on the cache path too, not only on a fresh download (review F-04)
            var hashOk = string.IsNullOrWhiteSpace(sha256)
                || string.Equals(await HashFileAsync(cached, ct), sha256.Trim(), StringComparison.OrdinalIgnoreCase);
            if (hashOk)
            {
                var check = Authenticode.Verify(cached);
                if (check.Valid || !s.RequireSignature)
                    return new DownloadResult(cached, true, check.Signer, null);
                if (unsignedOk)
                    return new DownloadResult(cached, true, null, null, UnsignedOkNote);
            }
            else Log.Info($"Download {appId} {version}: Datei im Repo passt nicht zum SHA256 der Quelle, wird neu geladen");
        }

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
            return new DownloadResult(null, false, null, $"Ungültige Download-URL: {SafeSource(uri)}");
        // HTTPS only, whatever AllowHttp says (HTTPS-only rule): an http:// link (SourceForge mirrors) is
        // requested at the same address over HTTPS. Never the other way round.
        var upgraded = u.Scheme == Uri.UriSchemeHttp;
        if (upgraded) u = UpgradeToHttps(u);

        var dir = VersionDir(s, appId, version);
        Directory.CreateDirectory(dir);

        HttpResponseMessage resp;
        try
        {
            resp = await _http.GetAsync(u, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            return new DownloadResult(null, false, null,
                (upgraded ? "Quelle liefert nur http://, HTTPS nicht erreichbar" : "Download fehlgeschlagen") + $" ({ex.Message}): {SafeSource(uri)}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient timeout, not the user's cancel button
            return new DownloadResult(null, false, null, $"Zeitüberschreitung beim Download: {SafeSource(uri)}");
        }
        using var _r = resp;
        if (!resp.IsSuccessStatusCode)
            return new DownloadResult(null, false, null, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}: {SafeSource(uri)}" + (upgraded ? " (über HTTPS statt http://)" : ""));

        var fileName = Safe(resp.Content.Headers.ContentDisposition?.FileNameStar
                            ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                            ?? Uri.UnescapeDataString(Path.GetFileName((resp.RequestMessage?.RequestUri ?? u).AbsolutePath)));
        if (string.IsNullOrWhiteSpace(fileName) || fileName == "_") fileName = $"{Safe(appId)}-{Safe(version)}.bin";

        var target = Path.Combine(dir, fileName);
        var part = target + ".part";
        var total = resp.Content.Headers.ContentLength;

        string hash;
        try
        {
            hash = await CopyAndHashAsync(resp, part, total, progress, ct);
        }
        catch (TimeoutException tex)
        {
            try { File.Delete(part); } catch { /* best effort */ }
            return new DownloadResult(null, false, null, $"{tex.Message}: {SafeSource(uri)}");
        }
        catch
        {
            try { File.Delete(part); } catch { /* best effort */ }
            throw;
        }

        if (!string.IsNullOrWhiteSpace(sha256) && !string.Equals(hash, sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(part);
            return new DownloadResult(null, false, null, $"SHA256 stimmt nicht (erwartet {sha256}, erhalten {hash}). Datei verworfen.");
        }

        return Finish(s, appId, version, u, fileName, dir, target, part, hash, unsignedOk, allowUnsigned, arch, perArch);
    }

    /// <summary>
    /// Source address for messages, logs and download.json: scheme, host, port and path only.
    /// User info and the query can carry tokens (signed links) and are dropped (review F-04).
    /// </summary>
    public static string SafeSource(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri)) return "";
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return "(ungültige Adresse)";
        var port = u.IsDefaultPort ? "" : $":{u.Port}";
        return $"{u.Scheme}://{u.Host}{port}{u.AbsolutePath}" + (u.Query.Length > 1 ? "?…" : "");
    }

    /// <summary>Same address over HTTPS (default port if the http link used port 80).</summary>
    public static Uri UpgradeToHttps(Uri u)
    {
        if (u.Scheme != Uri.UriSchemeHttp) return u;
        var b = new UriBuilder(u) { Scheme = Uri.UriSchemeHttps };
        if (u.IsDefaultPort) b.Port = -1;
        return b.Uri;
    }

    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromMinutes(2);

    private static async Task<string> CopyAndHashAsync(HttpResponseMessage resp, string part, long? total,
        IProgress<(long Done, long? Total)>? progress, CancellationToken ct)
    {
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buf = new byte[81920];
            long done = 0;
            int n;
            // A server that sends headers and then stalls must not hang the run: 2 minutes without data = timeout
            // (review F-04, round 2). The user's cancel stays a cancel.
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                idle.CancelAfter(StallTimeout);
                try { n = await src.ReadAsync(buf, idle.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"Download steht seit {StallTimeout.TotalSeconds:0} s still");
                }
                if (n <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                sha.AppendData(buf, 0, n);
                done += n;
                progress?.Report((done, total));
            }
            return Convert.ToHexString(sha.GetHashAndReset());
        }
    }

    private static DownloadResult Finish(AppSettings s, string appId, string version, Uri u, string fileName, string dir,
        string target, string part, string hash, bool unsignedOk, bool allowUnsigned, string? arch, bool perArch = false)
    {
        File.Move(part, target, overwrite: true);

        var sig = Authenticode.Verify(target);
        string? note = null;
        if (!sig.Valid && s.RequireSignature)
        {
            if (unsignedOk)
            {
                // SHA256 wurde oben gegen den Evergreen-Wert geprüft.
                note = UnsignedOkNote;
            }
            else
            {
                File.Delete(target);
                var hint = allowUnsigned ? " AllowUnsigned greift nicht: Evergreen liefert keinen SHA256." : "";
                return new DownloadResult(null, false, sig.Signer, $"{sig.Message}. Datei verworfen (RequireSignature=true).{hint}");
            }
        }
        else if (!sig.Valid)
        {
            note = $"nicht signiert, trotzdem behalten (RequireSignature=false). {sig.Message}";
        }

        var meta = new
        {
            File = fileName,
            AppId = appId,
            Version = version,
            Source = SafeSource(u.ToString()),
            Sha256 = hash,
            Signed = sig.Valid,
            Signer = sig.Signer,
            Downloaded = DateTime.Now,
            // M6-07: evidence a later rollback checks (architecture of this file; unsigned only with a matched source SHA256)
            Arch = arch,
            // F-08: marker of a per-architecture folder; the cache path for {arch} apps requires it
            ArchFolder = perArch,
            UnsignedApproved = !sig.Valid && unsignedOk && sig.NoSignature,
        };
        File.WriteAllText(Path.Combine(dir, "download.json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
        Log.Info($"Download {appId} {version}: {target} ({hash}, Signatur: {sig.Message}, {sig.Signer})");

        return new DownloadResult(target, false, sig.Signer, null, note);
    }

    private const string UnsignedOkNote =
        "vom Hersteller nicht signiert. Angenommen, weil die SHA256-Prüfsumme mit Evergreen übereinstimmt (AllowUnsigned).";

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
    }

    /// <summary>File or folder name as the repo stores it (invalid characters → "_").</summary>
    public static string Safe(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        return clean.Length == 0 ? "_" : clean;
    }

    public void Dispose() => _http.Dispose();
}
