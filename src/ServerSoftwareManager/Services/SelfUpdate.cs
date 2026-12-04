using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ServerSoftwareManager.Services;

/// <summary>One file of a release as the signed manifest lists it.</summary>
public sealed record ReleaseFile(string Name, string Sha256, long Size);

/// <summary>Latest release as GitHub reports it (tag, page, notes, asset links by name).</summary>
public sealed record ReleaseInfo(string Version, string PageUrl, string Notes, IReadOnlyDictionary<string, string> Assets);

/// <summary>
/// F-16: built-in updater. Checks the latest GitHub release of this tool, verifies a release manifest signed with
/// the owner's release key (ECDSA P-256, public key below), checks every file by SHA256 and replaces the EXE and the
/// shipped catalogs (config\apps.json, config\eventlogs.json). settings.json and *.local.json are never touched.
/// GitHub is only the transport: without a valid signature nothing is replaced.
/// </summary>
public static class SelfUpdate
{
    public const string Repo = "Dernert/Server-Software-Manager";
    public const string LatestUrl = "https://api.github.com/repos/" + Repo + "/releases/latest";
    public const string ReleasesPage = "https://github.com/" + Repo + "/releases";
    public const string ManifestName = "release-manifest.json";
    public const string SignatureName = "release-manifest.sig";
    public const string FullExe = "ServerSoftwareManager.exe";
    public const string SmallExe = "ServerSoftwareManager-small.exe";
    public static readonly string[] ConfigFiles = { "apps.json", "eventlogs.json" };
    private const string OldSuffix = ".update-old";
    private const string NewSuffix = ".update-new";
    private const long MaxExeBytes = 300L * 1024 * 1024;
    private const long MaxMetadataBytes = 1024 * 1024;

    /// <summary>Release public key: X and Y of the P-256 point (32 + 32 bytes, Base64). Written by tools/release.ps1 -NewKey.</summary>
    internal const string PublicKey = "DhGcD5mblyb8E3vHAjWE/Rg3gp5QTZUF4w2nDoOJIymc3aWSSywDdcQ8zJg1whb6Ns/vfH7iNVBUKXywErp0jA==";

    /// <summary>
    /// F-17: recovery key, same format. Its private part exists only as a password-encrypted file kept offline by the
    /// owner (tools/release.ps1 -NewRecoveryKey); it signs a release when the primary key on the build PC is lost.
    /// </summary>
    internal const string RecoveryKey = "Ja6RJFtsHxR5ayXjX4tQ36YkUl16vaqkm54Dj2OnzgNGLsgHgtyBAuD5c5VpUaoHuSesYL56QwwFqg5hnn7X6g==";

    /// <summary>Every key a release manifest may be signed with.</summary>
    internal static readonly string[] TrustedKeys = new[] { PublicKey, RecoveryKey }.Where(k => k.Length > 0).ToArray();

    /// <summary>Version of this EXE, three parts ("0.10.0").</summary>
    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    /// <summary>The small build needs the installed .NET runtime: it then runs from the shared framework folder.</summary>
    public static bool IsSmallBuild =>
        RuntimeEnvironment.GetRuntimeDirectory().Contains(@"\shared\Microsoft.NETCore.App\", StringComparison.OrdinalIgnoreCase);

    public static string ExeAssetName => IsSmallBuild ? SmallExe : FullExe;

    // ---------- pure parts (self-test) ----------

    /// <summary>"v1.2.3" / "1.2.3" → "1.2.3"; null for anything else (no pre-release suffix: those never reach "latest").</summary>
    public static string? NormalizeTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim();
        if (t.StartsWith('v') || t.StartsWith('V')) t = t[1..];
        var parts = t.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0 || p.Length > 6 || !p.All(char.IsAsciiDigit))) return null;
        return string.Join('.', parts.Select(p => int.Parse(p).ToString()));
    }

    /// <summary>True when <paramref name="candidate"/> is a newer three-part version than <paramref name="current"/>.</summary>
    public static bool IsNewer(string? candidate, string current)
    {
        var c = NormalizeTag(candidate);
        var n = NormalizeTag(current);
        return c != null && n != null && Version.Parse(c) > Version.Parse(n);
    }

    /// <summary>Response of /releases/latest; null when it is not a usable release (draft, pre-release, odd tag).</summary>
    public static ReleaseInfo? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return null;
        if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        var version = NormalizeTag(Str(r, "tag_name"));
        if (version == null) return null;
        var assets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (r.TryGetProperty("assets", out var a) && a.ValueKind == JsonValueKind.Array)
            foreach (var x in a.EnumerateArray())
            {
                var name = Str(x, "name");
                var url = Str(x, "browser_download_url");
                if (name != null && url != null && IsAllowedAssetUrl(url)) assets[name] = url;
            }
        var page = Str(r, "html_url");
        return new ReleaseInfo(version, page != null && page.StartsWith("https://github.com/" + Repo + "/", StringComparison.Ordinal) ? page : ReleasesPage,
            Str(r, "body") ?? "", assets);
    }

    /// <summary>Asset links must point at this repo's release downloads over HTTPS.</summary>
    public static bool IsAllowedAssetUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host == "github.com"
        && u.AbsolutePath.StartsWith("/" + Repo + "/releases/download/", StringComparison.Ordinal);

    /// <summary>GitHub redirects downloads to its storage hosts; anything else is refused.</summary>
    public static bool IsAllowedDownloadHost(Uri? u) =>
        u != null && u.Scheme == Uri.UriSchemeHttps
        && (u.Host == "github.com" || u.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>One P-256 public key (X + Y, Base64) verifies the signature over the exact bytes.</summary>
    private static bool Verifies(byte[] data, byte[] sig, string publicKey)
    {
        byte[] key;
        try { key = Convert.FromBase64String(publicKey); }
        catch (FormatException) { return false; }
        if (key.Length != 64) return false;
        using var ec = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = key[..32], Y = key[32..] },
        });
        return ec.VerifyData(data, sig, HashAlgorithmName.SHA256);
    }

    /// <summary>Checks the signature (primary or recovery key, F-17) over the exact manifest bytes and reads it; null when anything is off.</summary>
    public static IReadOnlyList<ReleaseFile>? VerifyManifest(byte[] manifest, string signatureBase64, string expectedVersion, params string[] publicKeys)
    {
        if (publicKeys.Length == 0) publicKeys = TrustedKeys;
        byte[] sig;
        try { sig = Convert.FromBase64String(signatureBase64.Trim()); }
        catch (FormatException) { return null; }
        if (sig.Length != 64 || !publicKeys.Any(k => Verifies(manifest, sig, k))) return null;
        try
        {
            using var doc = JsonDocument.Parse(manifest);
            var r = doc.RootElement;
            if (NormalizeTag(Str(r, "Version")) != expectedVersion) return null;   // no replay of an older signed manifest
            if (!r.TryGetProperty("Files", out var f) || f.ValueKind != JsonValueKind.Array) return null;
            var list = new List<ReleaseFile>();
            foreach (var x in f.EnumerateArray())
            {
                var name = Str(x, "Name");
                var hash = Str(x, "Sha256");
                if (name == null || hash == null || hash.Length != 64 || !hash.All(Uri.IsHexDigit)) return null;
                if (name != Path.GetFileName(name) || name.Contains("..")) return null;
                if (!x.TryGetProperty("Size", out var s) || !s.TryGetInt64(out var size) || size <= 0 || size > MaxExeBytes) return null;
                list.Add(new ReleaseFile(name, hash.ToLowerInvariant(), size));
            }
            return list;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Where a release file goes, relative to the EXE folder; null for files the updater does not install.</summary>
    public static string? TargetOf(string name, bool smallBuild) => name switch
    {
        FullExe when !smallBuild => FullExe,
        SmallExe when smallBuild => FullExe,
        _ when ConfigFiles.Contains(name) => Path.Combine("config", name),
        _ => null,
    };

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------- network ----------

    /// <summary>Hosts a request may reach: the API only api.github.com; assets github.com and its storage hosts.</summary>
    public static bool IsAllowedHop(Uri u, bool api) =>
        u.Scheme == Uri.UriSchemeHttps && (api ? u.Host == "api.github.com" : IsAllowedDownloadHost(u));

    private static HttpClient NewClient()
    {
        // Redirects by hand: every hop is checked before it is requested (review F-16)
        var h = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("ServerSoftwareManager/" + CurrentVersion);
        return h;
    }

    /// <summary>GET with checked redirects and a byte cap; the whole read runs under <paramref name="ct"/> (a deadline).</summary>
    private static async Task<byte[]> GetAsync(HttpClient http, string url, bool api, long maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await CopyAsync(http, url, api, maxBytes, buffer, ct);
        return buffer.ToArray();
    }

    private static async Task<long> CopyAsync(HttpClient http, string url, bool api, long maxBytes, Stream destination, CancellationToken ct)
    {
        var uri = new Uri(url);
        for (var hop = 0; hop <= 5; hop++)
        {
            if (!IsAllowedHop(uri, api)) throw new InvalidOperationException("Adresse nicht erlaubt: " + uri.Host);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (api) req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
            {
                uri = loc.IsAbsoluteUri ? loc : new Uri(uri, loc);
                continue;
            }
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"GitHub antwortet {(int)resp.StatusCode}");
            if (resp.Content.Headers.ContentLength > maxBytes) throw new InvalidOperationException("Datei größer als erwartet");
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[81920];
            long total = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                total += n;
                if (total > maxBytes) throw new InvalidOperationException("Datei größer als erwartet");
                await destination.WriteAsync(buf.AsMemory(0, n), ct);
            }
            return total;
        }
        throw new InvalidOperationException("zu viele Weiterleitungen");
    }

    /// <summary>Latest release when it is newer than this EXE; null when not newer, offline or anything fails (logged only).</summary>
    public static async Task<ReleaseInfo?> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            using var http = NewClient();
            var rel = ParseRelease(Encoding.UTF8.GetString(await GetAsync(http, LatestUrl, api: true, MaxMetadataBytes, deadline.Token)));
            if (rel == null || !IsNewer(rel.Version, CurrentVersion)) return null;
            Log.Info($"Update-Prüfung: Version {rel.Version} verfügbar (installiert {CurrentVersion})");
            return rel;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Info("Update-Prüfung nicht möglich: " + ex.Message.Split('\n')[0].Trim());
            return null;
        }
    }

    private static Task<byte[]> DownloadAsync(HttpClient http, string url, long maxBytes, CancellationToken ct)
    {
        if (!IsAllowedAssetUrl(url)) throw new InvalidOperationException("Download-Adresse nicht erlaubt");
        return GetAsync(http, url, api: false, maxBytes, ct);
    }

    // ---------- apply ----------

    /// <summary>
    /// Targets the signed manifest must cover, each exactly once: the EXE for this build and every shipped catalog
    /// (review F-16: an incomplete or duplicate list would leave a mixed installation). Null when not so.
    /// </summary>
    public static List<(ReleaseFile File, string Target)>? Plan(IReadOnlyList<ReleaseFile> files, bool smallBuild, string exeName)
    {
        var plan = files.Select(f => (File: f, Target: TargetOf(f.Name, smallBuild))).Where(x => x.Target != null)
            .Select(x => (x.File, Target: x.Target == FullExe ? exeName : x.Target!)).ToList();
        var required = new[] { exeName }.Concat(ConfigFiles.Select(c => Path.Combine("config", c))).ToList();
        if (plan.Count != required.Count) return null;
        foreach (var r in required)
            if (plan.Count(p => string.Equals(p.Target, r, StringComparison.OrdinalIgnoreCase)) != 1) return null;
        // Catalogs first, the EXE last: if the EXE swap fails, only the catalogs are rolled back
        return plan.OrderBy(p => p.Target == exeName ? 1 : 0).ToList();
    }

    /// <summary>
    /// Downloads, verifies and installs the release. Returns null on success (the caller restarts) or a German reason.
    /// Verified bytes go straight from memory to "*.update-new" next to each target (same folder, same permissions);
    /// nothing is replaced before every file is verified. Runs only while no command-line or window run is active on
    /// this PC and no other update runs (shared mutex, review F-16).
    /// </summary>
    public static async Task<string?> ApplyAsync(ReleaseInfo rel, IProgress<string>? progress, CancellationToken ct)
    {
        var baseDir = AppContext.BaseDirectory;
        var exePath = Environment.ProcessPath;
        if (exePath == null || !string.Equals(Path.GetDirectoryName(exePath)?.TrimEnd('\\'), baseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return "Der Pfad des Tools ist unklar; bitte die neue Version von Hand laden.";
        var exeName = Path.GetFileName(exePath);   // the running EXE keeps its name (e.g. the renamed small build)
        if (!CanWrite(baseDir) || !CanWrite(Path.Combine(baseDir, "config")))
            return "Kein Schreibrecht im Programmordner. Tool als Administrator starten oder die neue Version von Hand laden.";

        Mutex? mtx = null;
        try
        {
            try
            {
                mtx = new Mutex(false, CliMutexName);
                bool got;
                try { got = mtx.WaitOne(TimeSpan.Zero); } catch (AbandonedMutexException) { got = true; }
                if (!got)
                {
                    mtx.Dispose();
                    mtx = null;
                    return "Gerade läuft ein geplanter Lauf oder ein anderes Update auf diesem PC. Später noch einmal versuchen.";
                }
            }
            catch (UnauthorizedAccessException)
            {
                return "Gerade läuft ein geplanter Lauf (anderes Konto) auf diesem PC. Später noch einmal versuchen.";
            }

            // Another instance may have updated the files already (review F-16)
            var onDisk = NormalizeTag(System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath).ProductVersion?.Split('+')[0]);
            if (onDisk != null && onDisk != CurrentVersion)
                return $"Auf der Platte liegt schon Version {onDisk}. Bitte das Tool neu starten.";

            if (!rel.Assets.TryGetValue(ManifestName, out var mUrl) || !rel.Assets.TryGetValue(SignatureName, out var sUrl))
                return "Das Release enthält keine signierte Dateiliste.";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            using var http = NewClient();
            progress?.Report("Update: lade Dateiliste …");
            var manifest = await DownloadAsync(http, mUrl, MaxMetadataBytes, deadline.Token);
            var sig = Encoding.ASCII.GetString(await DownloadAsync(http, sUrl, MaxMetadataBytes, deadline.Token));
            var files = VerifyManifest(manifest, sig, rel.Version);
            if (files == null) return "Signatur der Dateiliste ungültig. Update abgebrochen, nichts geändert.";
            var plan = Plan(files, IsSmallBuild, exeName);
            if (plan == null) return $"Die Dateiliste des Releases ist unvollständig ({ExeAssetName}, apps.json, eventlogs.json).";

            var staged = new List<(string Target, string Temp)>();
            try
            {
                foreach (var (f, target) in plan)
                {
                    if (!rel.Assets.TryGetValue(f.Name, out var url)) return $"{f.Name} fehlt im Release.";
                    if (!IsAllowedAssetUrl(url)) throw new InvalidOperationException("Download-Adresse nicht erlaubt");
                    progress?.Report($"Update: lade {f.Name} …");
                    var dst = Path.Combine(baseDir, target);
                    RefuseReparse(dst);
                    var tmp = dst + "." + Guid.NewGuid().ToString("N") + NewSuffix;
                    using var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true);
                    staged.Add((target, tmp));
                    var size = await CopyAsync(http, url, api: false, f.Size, file, deadline.Token);
                    await file.FlushAsync(deadline.Token);
                    file.Position = 0;
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, deadline.Token));
                    if (size != f.Size || !string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase))
                        return $"{f.Name}: Prüfsumme stimmt nicht. Update abgebrochen, nichts geändert.";
                    file.Flush(true);
                }

                progress?.Report("Update: ersetze Dateien …");
                deadline.Token.ThrowIfCancellationRequested();
                return Swap(baseDir, staged);
            }
            finally
            {
                foreach (var (_, tmp) in staged)
                    try { File.Delete(tmp); } catch { /* harmless leftover */ }
            }
        }
        catch (OperationCanceledException) { return "Update abgebrochen (Zeitlimit), nichts geändert."; }
        catch (Exception ex)
        {
            Log.Error("Update fehlgeschlagen", ex);
            return "Update fehlgeschlagen, nichts geändert: " + ex.Message.Split('\n')[0].Trim();
        }
        finally
        {
            if (mtx != null)
            {
                try { mtx.ReleaseMutex(); } catch { /* not owned */ }
                mtx.Dispose();
            }
        }
    }

    /// <summary>Same name as the command-line mutex in App.xaml.cs: an update and a scheduled run never overlap.</summary>
    public const string CliMutexName = @"Global\ServerSoftwareManager-Cli";

    /// <summary>
    /// Renames each current file to "*.update-old" and moves the verified staged file into place. On error every step
    /// is undone; a failed undo is reported with its paths. The *.update-old files stay until the new version starts.
    /// </summary>
    private static string? Swap(string baseDir, List<(string Target, string Temp)> items)
    {
        var done = new List<(string Dst, bool HadOld)>();
        try
        {
            foreach (var (target, tmp) in items)
            {
                var dst = Path.Combine(baseDir, target);
                RefuseReparse(dst);
                var old = dst + OldSuffix;
                if (File.Exists(old)) File.Delete(old);
                var had = File.Exists(dst);
                if (had) File.Move(dst, old);
                done.Add((dst, had));
                File.Move(tmp, dst);
            }
            Log.Info("Update: Dateien ersetzt: " + string.Join(", ", items.Select(i => i.Target)));
            return null;
        }
        catch (Exception ex)
        {
            Log.Error("Update: Austausch fehlgeschlagen, stelle alten Stand wieder her", ex);
            var failed = new List<string>();
            foreach (var (dst, had) in Enumerable.Reverse(done))
            {
                try
                {
                    if (had)
                    {
                        if (File.Exists(dst)) File.Delete(dst);
                        File.Move(dst + OldSuffix, dst);
                    }
                    else if (File.Exists(dst)) File.Delete(dst);
                }
                catch (Exception rex)
                {
                    failed.Add(dst);
                    Log.Error($"Update: Wiederherstellen von {dst} fehlgeschlagen", rex);
                }
            }
            var why = ex.Message.Split('\n')[0].Trim();
            return failed.Count == 0
                ? $"Dateien konnten nicht ersetzt werden ({why}). Alter Stand wiederhergestellt."
                : $"Dateien konnten nicht ersetzt werden ({why}). Wiederherstellen fehlgeschlagen für: {string.Join(", ", failed)} " +
                  $"(alte Datei liegt daneben als *{OldSuffix}). Bitte von Hand prüfen.";
        }
    }

    /// <summary>The target and its folders up to the program folder must not be junctions or links (review F-16).</summary>
    private static void RefuseReparse(string path)
    {
        var p = path;
        var root = AppContext.BaseDirectory.TrimEnd('\\');
        while (p.Length >= root.Length)
        {
            if ((File.Exists(p) || Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Verknüpfung im Pfad: " + p);
            if (string.Equals(p.TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase)) break;
            p = Path.GetDirectoryName(p) ?? "";
        }
    }

    private static bool CanWrite(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".update-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Called by the new version at start: removes only the backups the updater itself creates (the running EXE and
    /// the shipped catalogs + "*.update-old", leftovers "*.update-new"). Starting is the proof that the update worked.
    /// </summary>
    public static void CleanupOld()
    {
        // Review F-20: never clean while another instance updates (staged files, rollback backups) or runs headless
        using var mtx = new Mutex(false, CliMutexName);
        bool got;
        try { got = mtx.WaitOne(TimeSpan.Zero); } catch (AbandonedMutexException) { got = true; }
        if (!got) { Log.Info("Update: Aufräumen übersprungen, ein anderer Lauf ist aktiv"); return; }
        try
        {
            var dir = AppContext.BaseDirectory;
            var exe = Environment.ProcessPath is { } p ? Path.GetFileName(p) : FullExe;
            var targets = new[] { exe }.Concat(ConfigFiles.Select(c => Path.Combine("config", c)));
            foreach (var t in targets)
            {
                foreach (var suffix in new[] { OldSuffix, NewSuffix })
                {
                    var f = Path.Combine(dir, t + suffix);
                    try { if (File.Exists(f)) File.Delete(f); } catch { /* still in use: next start */ }
                }
                // F-20: staged downloads are "<target>.<32 hex>.update-new"; a killed update leaves them behind
                var folder = Path.GetDirectoryName(Path.Combine(dir, t))!;
                var name = Path.GetFileName(t);
                if (Directory.Exists(folder))
                    foreach (var f in Directory.EnumerateFiles(folder, name + ".*" + NewSuffix))
                    {
                        var guid = Path.GetFileName(f)[(name.Length + 1)..^NewSuffix.Length];
                        if (guid.Length != 32 || !guid.All(Uri.IsHexDigit)) continue;   // only names the updater creates
                        try { File.Delete(f); } catch { /* still in use: next start */ }
                    }
            }
        }
        catch (Exception ex) { Log.Info("Update: Aufräumen nicht möglich: " + ex.Message); }
        finally { mtx.ReleaseMutex(); }
    }
}
