using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Versionsquellen außerhalb von Evergreen (apps.json → "Source"):
/// "url"    – fester Download-Link; Version wird aus der geladenen Datei gelesen (EXE-Version bzw. MSI ProductVersion).
/// "github" – Releases über die GitHub-API (ohne Vorabversionen); SHA256 aus dem Asset-Digest, falls vorhanden.
/// "web"    – Regex auf eine Download-Seite; höchste gefundene Version gewinnt.
/// </summary>
public sealed class WebSourceService : IDisposable
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 10,
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    public WebSourceService()
    {
        // Einige Herstellerseiten liefern Bots eine leere Seite.
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ServerSoftwareManager/0.9");
    }

    public static string CachePath => Path.Combine(AppContext.BaseDirectory, "data", "urlcache.json");

    /// <summary>Fragt alle Nicht-Evergreen-Einträge ab. Schlüssel = UpdateMatcher.Key.</summary>
    public async Task<Dictionary<string, LatestInfo>> QueryAsync(IEnumerable<(AppDefinition Def, string? Arch, string? Major)> needed,
        AppSettings settings, CancellationToken ct)
    {
        var result = new ConcurrentDictionary<string, LatestInfo>(StringComparer.OrdinalIgnoreCase);
        var githubCache = new ConcurrentDictionary<string, JsonDocument>(StringComparer.OrdinalIgnoreCase);
        var urlCache = UrlCache.Load();
        // Keep requests that share a cached release or installer sequential.
        var groups = needed.GroupBy(n => n.Def.SourceKind switch
        {
            "github" => "github:" + n.Def.Repo,
            "url" => "url:" + HttpsOnly(Resolve(n.Def.Url ?? "", n.Arch, n.Major)),
            _ => "entry:" + UpdateMatcher.Key(n.Def, n.Arch, n.Major),
        }, StringComparer.OrdinalIgnoreCase);
        try
        {
            await Parallel.ForEachAsync(groups, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (group, token) =>
            {
                foreach (var (def, arch, major) in group)
                {
                    token.ThrowIfCancellationRequested();
                    var key = UpdateMatcher.Key(def, arch, major);
                    try
                    {
                        var info = def.SourceKind switch
                        {
                            "url" => await FromUrlAsync(def, arch, major, settings, urlCache, token),
                            "github" => await FromGitHubAsync(def, arch, major, githubCache, token),
                            "web" => await FromWebAsync(def, arch, major, token),
                            "package" => PackageStore.Latest(def),
                            _ => new LatestInfo { Error = $"Quelle {def.Source} unbekannt" },
                        };
                        result[key] = info;
                        if (info.Error != null) Log.Error($"{def.Id}: {info.Error}");
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Log.Error($"{def.Id}: {def.SourceLabel} fehlgeschlagen", ex);
                        result[key] = new LatestInfo { Error = $"{def.SourceLabel}: {Unwrap(ex)}" };
                    }
                }
            });
        }
        finally
        {
            foreach (var d in githubCache.Values) d.Dispose();
            urlCache.Save();
        }
        return new Dictionary<string, LatestInfo>(result, StringComparer.OrdinalIgnoreCase);
    }

    // ---------- github ----------

    private async Task<LatestInfo> FromGitHubAsync(AppDefinition def, string? arch, string? major,
        ConcurrentDictionary<string, JsonDocument> cache, CancellationToken ct)
    {
        if (!cache.TryGetValue(def.Repo!, out var doc))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{def.Repo}/releases?per_page=100");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
                return new LatestInfo { Error = "GitHub-API: Abfragelimit erreicht (60/h ohne Anmeldung). Später erneut prüfen." };
            if (!resp.IsSuccessStatusCode)
                return new LatestInfo { Error = $"GitHub-API {def.Repo}: HTTP {(int)resp.StatusCode}" };
            doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            cache[def.Repo!] = doc;
        }

        var tagRe = string.IsNullOrWhiteSpace(def.Tag) ? null : Rx(Resolve(def.Tag, arch, major));
        var assetRe = string.IsNullOrWhiteSpace(def.Asset) ? null : Rx(Resolve(def.Asset, arch, major));

        LatestInfo? best = null;
        foreach (var rel in doc.RootElement.EnumerateArray())
        {
            if (Bool(rel, "draft") || Bool(rel, "prerelease")) continue;
            var tag = Str(rel, "tag_name") ?? "";
            if (tagRe != null && !tagRe.IsMatch(tag)) continue;
            var tagVersion = VersionFromText(tag);

            if (assetRe == null)
            {
                if (tagVersion == null) continue;
                Consider(ref best, new LatestInfo { Version = tagVersion, Uri = def.UrlTemplate!.Replace("{version}", tagVersion, StringComparison.OrdinalIgnoreCase) });
                continue;
            }

            if (!rel.TryGetProperty("assets", out var assets)) continue;
            foreach (var a in assets.EnumerateArray())
            {
                var name = Str(a, "name") ?? "";
                var m = assetRe.Match(name);
                if (!m.Success) continue;
                var version = m.Groups["version"].Success ? m.Groups["version"].Value : tagVersion;
                if (version == null) continue;
                var digest = Str(a, "digest");
                Consider(ref best, new LatestInfo
                {
                    Version = version,
                    Uri = Str(a, "browser_download_url"),
                    Sha256 = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToUpperInvariant() : null,
                });
            }
        }
        return best ?? new LatestInfo { Error = $"GitHub {def.Repo}: kein Release passt (Tag={def.Tag}, Asset={def.Asset})" };
    }

    // ---------- web ----------

    private async Task<LatestInfo> FromWebAsync(AppDefinition def, string? arch, string? major, CancellationToken ct)
    {
        // HTTPS before the first request, not only after redirects (review F-04, round 2)
        var pageUrl = HttpsOnly(Resolve(def.Url!, arch, major));
        using var resp = await _http.GetAsync(pageUrl, ct);
        if (!resp.IsSuccessStatusCode) return new LatestInfo { Error = $"{DownloadService.SafeSource(pageUrl)}: HTTP {(int)resp.StatusCode}" };
        var baseUri = resp.RequestMessage?.RequestUri ?? new Uri(pageUrl);
        if (baseUri.Scheme != Uri.UriSchemeHttps) return new LatestInfo { Error = $"Weiterleitung auf {baseUri.Scheme}: nur HTTPS erlaubt" };
        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync(ct));

        LatestInfo? best = null;
        foreach (Match m in Rx(Resolve(def.Link!, arch, major)).Matches(html))
        {
            // "3_0_5" (Dateiname) → "3.0.5"
            var version = m.Groups["version"].Success ? m.Groups["version"].Value.Replace('_', '.') : null;
            var link = m.Groups["url"].Success ? m.Groups["url"].Value : m.Value;
            if (version == null || !Uri.TryCreate(baseUri, link.Trim(), out var abs)) continue;
            Consider(ref best, new LatestInfo { Version = version, Uri = abs.ToString() });
        }
        return best ?? new LatestInfo { Error = $"{DownloadService.SafeSource(pageUrl)}: kein Download-Link passt zum Muster (Seite geändert?)" };
    }

    /// <summary>User info or a query can hold tokens.</summary>
    public static bool HasSecretParts(Uri u) => u.UserInfo.Length > 0 || u.Query.Length > 1;

    /// <summary>Cache key without secrets: plain address, or an SHA256 of it when it has user info or a query.</summary>
    public static string CacheKey(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && !HasSecretParts(u) ? url
        : "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)));

    /// <summary>http:// source addresses are requested over HTTPS (HTTPS-only rule).</summary>
    private static string HttpsOnly(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? DownloadService.UpgradeToHttps(u).ToString() : url;

    // ---------- url ----------

    private async Task<LatestInfo> FromUrlAsync(AppDefinition def, string? arch, string? major, AppSettings settings,
        UrlCache cache, CancellationToken ct)
    {
        var url = HttpsOnly(Resolve(def.Url!, arch, major));
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) return new LatestInfo { Error = $"{DownloadService.SafeSource(url)}: HTTP {(int)resp.StatusCode}" };

        var finalUri = resp.RequestMessage?.RequestUri ?? new Uri(url);
        if (finalUri.Scheme != Uri.UriSchemeHttps)   // HTTPS only (HTTPS-only rule), AllowHttp is ignored
            return new LatestInfo { Error = $"Weiterleitung auf {finalUri.Scheme}: nur HTTPS erlaubt" };

        var etag = resp.Headers.ETag?.Tag;
        var modified = resp.Content.Headers.LastModified?.ToString("O");
        var length = resp.Content.Headers.ContentLength;

        // Gleiche Datei wie beim letzten Mal? Dann nicht erneut laden.
        var cacheKey = CacheKey(url);
        if (cache.Entries.TryGetValue(cacheKey, out var known) && known.Version != null &&
            known.FinalUrl == finalUri.ToString() && known.Length == length &&
            (etag != null || modified != null) && known.ETag == etag && known.LastModified == modified)
        {
            return new LatestInfo { Version = known.Version, Uri = known.FinalUrl, Sha256 = known.Sha256 };
        }

        var fileName = resp.Content.Headers.ContentDisposition?.FileNameStar
                       ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? Uri.UnescapeDataString(Path.GetFileName(finalUri.AbsolutePath));
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var temp = Path.Combine(Path.GetTempPath(), "SSM", $"probe-{Guid.NewGuid():N}{ext}");
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        try
        {
            string hash;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(temp))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buf = new byte[81920];
                int n;
                // Headers then a stalled body must not hang "Updates prüfen" (review F-04, round 3)
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    idle.CancelAfter(DownloadService.StallTimeout);
                    try { n = await src.ReadAsync(buf, idle.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return new LatestInfo { Error = $"{DownloadService.SafeSource(url)}: Download steht seit {DownloadService.StallTimeout.TotalSeconds:0} s still" };
                    }
                    if (n <= 0) break;
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    sha.AppendData(buf, 0, n);
                }
                hash = Convert.ToHexString(sha.GetHashAndReset());
            }

            var version = ext == ".msi" ? MsiProductVersion(temp) : ExeVersion(temp);
            if (string.IsNullOrWhiteSpace(version))
                return new LatestInfo { Error = $"{fileName}: Version nicht lesbar" };

            // Signed or credential-carrying final links are never written to the cache file (review F-04, round 2)
            if (!HasSecretParts(finalUri))
                cache.Entries[cacheKey] = new UrlCacheEntry
                {
                    FinalUrl = finalUri.ToString(), ETag = etag, LastModified = modified, Length = length,
                    Version = version, Sha256 = hash, Checked = DateTime.Now,
                };
            return new LatestInfo { Version = version, Uri = finalUri.ToString(), Sha256 = hash };
        }
        finally
        {
            try { File.Delete(temp); } catch { /* best effort */ }
        }
    }

    public static string? ExeVersion(string path)
    {
        var fvi = FileVersionInfo.GetVersionInfo(path);
        var v = FirstVersion(fvi.ProductVersion) ?? FirstVersion(fvi.FileVersion);
        if (v != null) return v;
        return fvi.FileMajorPart + fvi.FileMinorPart + fvi.FileBuildPart > 0
            ? $"{fvi.FileMajorPart}.{fvi.FileMinorPart}.{fvi.FileBuildPart}.{fvi.FilePrivatePart}"
            : null;
    }

    private static string? FirstVersion(string? s) =>
        s == null ? null : Regex.Match(s, @"\d+(\.\d+)+") is { Success: true } m ? m.Value : null;

    // ---------- MSI ----------

    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabase(string path, IntPtr persist, out IntPtr handle);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenView(IntPtr db, string query, out IntPtr view);
    [DllImport("msi.dll")]
    private static extern uint MsiViewExecute(IntPtr view, IntPtr record);
    [DllImport("msi.dll")]
    private static extern uint MsiViewFetch(IntPtr view, out IntPtr record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetString(IntPtr record, uint field, StringBuilder value, ref uint size);
    [DllImport("msi.dll")]
    private static extern uint MsiCloseHandle(IntPtr handle);

    public static string? MsiProductVersion(string path)
    {
        IntPtr db = IntPtr.Zero, view = IntPtr.Zero, rec = IntPtr.Zero;
        try
        {
            if (MsiOpenDatabase(path, IntPtr.Zero /* MSIDBOPEN_READONLY */, out db) != 0) return null;
            if (MsiDatabaseOpenView(db, "SELECT `Value` FROM `Property` WHERE `Property`='ProductVersion'", out view) != 0) return null;
            if (MsiViewExecute(view, IntPtr.Zero) != 0 || MsiViewFetch(view, out rec) != 0) return null;
            uint size = 256;
            var sb = new StringBuilder((int)size);
            return MsiRecordGetString(rec, 1, sb, ref size) == 0 ? sb.ToString() : null;
        }
        finally
        {
            if (rec != IntPtr.Zero) MsiCloseHandle(rec);
            if (view != IntPtr.Zero) MsiCloseHandle(view);
            if (db != IntPtr.Zero) MsiCloseHandle(db);
        }
    }

    // ---------- Hilfen ----------

    private static void Consider(ref LatestInfo? best, LatestInfo candidate)
    {
        if (best == null || VersionUtil.Compare(candidate.Version, best.Version) > 0) best = candidate;
    }

    private static string? VersionFromText(string s) =>
        Regex.Match(s, @"\d+(\.\d+)+") is { Success: true } m ? m.Value : null;

    private static string Resolve(string s, string? arch, string? major) => EvergreenService.ResolveFilter(s, arch, major);

    private static Regex Rx(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static string Unwrap(Exception ex) => ex.InnerException != null ? $"{ex.Message} ({ex.InnerException.Message})" : ex.Message;

    public void Dispose() => _http.Dispose();

    // ---------- Cache für feste Links ----------

    private sealed class UrlCacheEntry
    {
        public string? FinalUrl { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
        public long? Length { get; set; }
        public string? Version { get; set; }
        public string? Sha256 { get; set; }
        public DateTime Checked { get; set; }
    }

    private sealed class UrlCache
    {
        public ConcurrentDictionary<string, UrlCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public static UrlCache Load()
        {
            try
            {
                if (File.Exists(CachePath))
                {
                    var c = JsonSerializer.Deserialize<UrlCache>(File.ReadAllText(CachePath));
                    if (c != null)
                    {
                        // Drop entries written before the F-04 fix that carry user info or a query (review F-04, round 3)
                        var entries = c.Entries
                            .Where(e => !(Uri.TryCreate(e.Key, UriKind.Absolute, out var k) && HasSecretParts(k))
                                     && !(e.Value.FinalUrl != null && Uri.TryCreate(e.Value.FinalUrl, UriKind.Absolute, out var f) && HasSecretParts(f)));
                        c.Entries = new ConcurrentDictionary<string, UrlCacheEntry>(entries, StringComparer.OrdinalIgnoreCase);
                        return c;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error($"urlcache.json nicht lesbar ({CachePath})", ex);
            }
            return new UrlCache();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
                File.WriteAllText(CachePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Log.Error("urlcache.json nicht schreibbar", ex);
            }
        }
    }
}
