using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;
using YamlDotNet.RepresentationModel;

namespace ServerSoftwareManager.Services;

public sealed record WingetPackage(long Row, string Id, string Name, string LatestVersion, string? ArpMin, string? ArpMax, string Hash);

/// <param name="Score">100 = ProductCode, 80–95 = Name (+ Hersteller/Hauptversion), darunter unsicher.</param>
public sealed record WingetMatch(WingetPackage Package, int Score, string Reason);

/// <summary>
/// Liest den winget-Community-Katalog direkt vom Microsoft-CDN, ohne winget.exe:
/// source2.msix (von Microsoft signiert) → Public/index.db (SQLite) → versionData.mszyml → Manifest (YAML) → Installer.
/// Jede Stufe ist über SHA256 an die vorige gebunden; der Installer selbst wird beim Download per SHA256 und Signatur geprüft.
/// </summary>
public sealed class WingetService : IDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(5) };

    private List<WingetPackage> _packages = new();
    private Dictionary<long, WingetPackage> _byRow = new();
    private Dictionary<string, WingetPackage> _byId = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<long>> _productCodes = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, List<long>> _names = new(StringComparer.Ordinal);
    private Dictionary<long, HashSet<string>> _publishers = new();
    private readonly Dictionary<string, LatestInfo> _resolved = new(StringComparer.OrdinalIgnoreCase);

    public WingetService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("ServerSoftwareManager/0.9");
    }

    public static string Dir => Path.Combine(AppContext.BaseDirectory, "data", "winget");
    private static string MsixPath => Path.Combine(Dir, "source2.msix");
    private static string DbPath => Path.Combine(Dir, "index.db");

    public bool IsLoaded => _packages.Count > 0;
    public DateTime? IndexDate { get; private set; }

    // ---------- Index ----------

    /// <summary>Lädt den Index, wenn er fehlt oder älter als WingetIndexHours ist, und liest ihn ein.</summary>
    public async Task<string> EnsureIndexAsync(AppSettings s, CancellationToken ct, bool force = false)
    {
        Directory.CreateDirectory(Dir);
        var stale = force || !File.Exists(DbPath) ||
                    File.GetLastWriteTime(DbPath) < DateTime.Now.AddHours(-Math.Max(1, s.WingetIndexHours));
        string? warn = null;
        if (stale)
        {
            try
            {
                await DownloadIndexAsync(s, ct);
                _packages.Clear();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error("winget index not refreshed", ex);
                if (!File.Exists(DbPath)) throw new InvalidOperationException($"winget index not available: {ex.Message}", ex);
                warn = $"Index not refreshed ({ex.Message}), using the state of {File.GetLastWriteTime(DbPath):yyyy-MM-dd HH:mm}";
            }
        }
        if (!IsLoaded) Load();
        IndexDate = File.GetLastWriteTime(DbPath);
        return warn ?? $"winget index {IndexDate:yyyy-MM-dd HH:mm}, {_packages.Count} packages";
    }

    private async Task DownloadIndexAsync(AppSettings s, CancellationToken ct)
    {
        var url = $"{s.WingetCdn.TrimEnd('/')}/source2.msix";
        // Endung .msix nötig: WinVerifyTrust wählt das Prüfverfahren nach der Dateiendung.
        var part = Path.Combine(Dir, "source2.download.msix");
        using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(part);
            await src.CopyToAsync(dst, ct);
        }

        // Paketsignatur prüfen: der Index muss von Microsoft signiert sein.
        var sig = Authenticode.Verify(part);
        if (!sig.Valid || sig.Signer == null || !sig.Signer.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(part);
            throw new InvalidOperationException($"source2.msix: signature invalid or not from Microsoft ({sig.Message}, {sig.Signer})");
        }

        var dbPart = DbPath + ".part";
        using (var zip = ZipFile.OpenRead(part))
        {
            var entry = zip.GetEntry("Public/index.db") ?? throw new InvalidOperationException("source2.msix: Public/index.db missing");
            entry.ExtractToFile(dbPart, overwrite: true);
        }
        File.Move(part, MsixPath, overwrite: true);
        File.Move(dbPart, DbPath, overwrite: true);
        Log.Info($"winget index loaded: {url} (signature {sig.Signer})");
    }

    private void Load()
    {
        var packages = new List<WingetPackage>();
        var productCodes = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        var publishers = new Dictionary<long, HashSet<string>>();

        using var db = new WinSqlite(DbPath);
        db.Query("select rowid, id, name, latest_version, arp_min_version, arp_max_version, hash from packages", r =>
            packages.Add(new WingetPackage(r.Int(0), r.Text(1) ?? "", r.Text(2) ?? "", r.Text(3) ?? "", Empty(r.Text(4)), Empty(r.Text(5)),
                Convert.ToHexString(r.Blob(6) ?? Array.Empty<byte>()).ToLowerInvariant())));
        db.Query("select productcode, package from productcodes2", r => Add(productCodes, (r.Text(0) ?? "").Trim(), r.Int(1)));
        db.Query("select norm_name, package from norm_names2", r => Add(names, StripArch(r.Text(0) ?? ""), r.Int(1)));
        db.Query("select norm_publisher, package from norm_publishers2", r =>
        {
            if (!publishers.TryGetValue(r.Int(1), out var set)) publishers[r.Int(1)] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(r.Text(0) ?? "");
        });

        _packages = packages;
        _byRow = packages.ToDictionary(p => p.Row);
        _byId = packages.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _productCodes = productCodes;
        _names = names;
        _publishers = publishers;
    }

    public WingetPackage? ById(string id) => _byId.GetValueOrDefault(id);

    // ---------- Zuordnung ----------

    /// <summary>Kandidaten für einen Registry-Eintrag, beste zuerst.</summary>
    public List<WingetMatch> Find(SoftwareEntry sw)
    {
        var found = new Dictionary<long, WingetMatch>();
        void Offer(long row, int score, string reason)
        {
            if (!_byRow.TryGetValue(row, out var p)) return;
            if (!found.TryGetValue(row, out var old) || old.Score < score) found[row] = new WingetMatch(p, score, reason);
        }

        // 1. ProductCode = Name des Uninstall-Schlüssels (MSI: {GUID}, sonst oft der Produktname)
        if (!string.IsNullOrWhiteSpace(sw.RegistryKey) && _productCodes.TryGetValue(sw.RegistryKey.Trim(), out var rows))
            foreach (var r in rows) Offer(r, 100, "ProductCode");

        // 2. normierter Anzeigename
        var norm = NormalizeName(sw.Name);
        if (norm.Length >= 3 && _names.TryGetValue(norm, out var byName))
        {
            var pub = NormalizePublisher(sw.Publisher);
            var major = UpdateMatcher.MajorOf(sw.InstalledVersion);
            foreach (var r in byName.Distinct())
            {
                var score = 70;
                var reason = "Name";
                if (pub.Length > 0 && _publishers.TryGetValue(r, out var pubs) && pubs.Any(x => x.Length > 0 && (x.StartsWith(pub) || pub.StartsWith(x))))
                {
                    score += 15;
                    reason += " + Hersteller";
                }
                if (major != null && _byRow.TryGetValue(r, out var p) && UpdateMatcher.MajorOf(p.ArpMax ?? p.LatestVersion) == major)
                {
                    score += 10;
                    reason += " + Hauptversion";
                }
                Offer(r, score, reason);
            }
        }

        // Bei mehreren Treffern (z. B. Firebird.3/.4/.5) zählt die passende Hauptversion; Gleichstand: kürzere Id.
        return found.Values
            .OrderByDescending(m => m.Score)
            .ThenBy(m => m.Package.Id.Length)
            .ToList();
    }

    /// <summary>Normalisierung ähnlich winget: Kleinbuchstaben, ohne Versionen, Architektur, Satzzeichen und Leerzeichen.</summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = name.ToLowerInvariant();
        s = Regex.Replace(s, @"\(?\b(x64|x86|x86_64|amd64|arm64|64[- ]?bit|32[- ]?bit)\b\)?", " ");
        s = Regex.Replace(s, @"\bv?\d+(\.\d+)+\S*", " ");               // Versionen wie 3.0.7.33374, V9.5.1
        s = Regex.Replace(s, @"\b(version|release|build)\b", " ");
        s = new string(s.Where(char.IsLetterOrDigit).ToArray());
        return s;
    }

    private static readonly string[] LegalSuffixes =
        { "corporation", "corp", "incorporated", "inc", "gmbh", "llc", "ltd", "limited", "coltd", "co", "kg", "ag", "sia", "sa", "bv", "ab", "oy", "srl", "spa" };

    public static string NormalizePublisher(string? publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher)) return "";
        var words = Regex.Split(publisher.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+").Where(w => w.Length > 0).ToList();
        while (words.Count > 1 && LegalSuffixes.Contains(words[^1])) words.RemoveAt(words.Count - 1);
        return string.Concat(words);
    }

    private static string StripArch(string norm) => Regex.Replace(norm, @"\((x64|x86|arm64|arm|neutral)\)$", "", RegexOptions.IgnoreCase);

    // ---------- Manifest ----------

    /// <summary>Neueste Version eines Pakets mit Installer für die Architektur. Ergebnis enthält Silent-Parameter aus dem Manifest.</summary>
    public async Task<LatestInfo> ResolveAsync(AppSettings s, string packageId, string? arch, CancellationToken ct)
    {
        var cacheKey = packageId + "|" + (arch ?? "x64");
        if (_resolved.TryGetValue(cacheKey, out var hit)) return hit;

        var pkg = ById(packageId);
        if (pkg == null) return new LatestInfo { Error = $"winget: package {packageId} not in the index" };

        var cdn = s.WingetCdn.TrimEnd('/');
        var vdBytes = await _http.GetByteArrayAsync($"{cdn}/packages/{Uri.EscapeDataString(pkg.Id)}/{pkg.Hash[..8]}/versionData.mszyml", ct);
        if (!HashEquals(vdBytes, pkg.Hash))
            return new LatestInfo { Error = $"winget {pkg.Id}: versionData does not match the index (SHA256)" };

        var vd = Yaml(Encoding.UTF8.GetString(Mszip.Decompress(vdBytes)));
        var versions = Seq(vd, "vD")
            .Select(v => (V: Scalar(v, "v"), Path: Scalar(v, "rP"), Sha: Scalar(v, "s256H")))
            .Where(v => v.V != null && v.Path != null && v.Sha != null)
            .OrderByDescending(v => v.V, VersionUtil.Comparer)
            .ToList();
        // Vorabversionen (z. B. "-rc.3") überspringen
        var latest = versions.FirstOrDefault(v => !Regex.IsMatch(v.V!, "[-+][a-z]", RegexOptions.IgnoreCase));
        if (latest.V == null) return new LatestInfo { Error = $"winget {pkg.Id}: no version in the catalog" };

        var mfBytes = await _http.GetByteArrayAsync($"{cdn}/{latest.Path}", ct);
        if (!HashEquals(mfBytes, latest.Sha!))
            return new LatestInfo { Error = $"winget {pkg.Id}: manifest does not match the index (SHA256)" };

        var info = FromManifest(Yaml(Encoding.UTF8.GetString(mfBytes)), pkg, latest.V!, arch);
        _resolved[cacheKey] = info;
        return info;
    }

    private static LatestInfo FromManifest(YamlMappingNode m, WingetPackage pkg, string version, string? arch)
    {
        var wanted = string.IsNullOrWhiteSpace(arch) ? "x64" : arch.ToLowerInvariant();
        var installers = Seq(m, "Installers").ToList();
        if (installers.Count == 0) return new LatestInfo { Error = $"winget {pkg.Id} {version}: manifest without installer" };

        string? Get(YamlMappingNode inst, string key) => Scalar(inst, key) ?? Scalar(m, key);
        string? Switch(YamlMappingNode inst, string key) =>
            Scalar(Map(inst, "InstallerSwitches"), key) ?? Scalar(Map(m, "InstallerSwitches"), key);

        int Rank(YamlMappingNode i)
        {
            var a = (Get(i, "Architecture") ?? "neutral").ToLowerInvariant();
            var type = (Get(i, "InstallerType") ?? "").ToLowerInvariant();
            var scope = (Get(i, "Scope") ?? "").ToLowerInvariant();
            var locale = (Get(i, "InstallerLocale") ?? "").ToLowerInvariant();
            // Only the wanted or a neutral installer: an x86 file for an x64 installation would be stored and installed as x64 (review F-08)
            var r = a == wanted ? 100 : a == "neutral" ? 60 : -1000;
            r += scope == "machine" ? 20 : scope == "" ? 10 : -50;      // Server: maschinenweit
            r += locale.StartsWith("de") ? 6 : locale.StartsWith("en") || locale == "" ? 5 : 0;
            r += type is "msix" or "appx" or "msstore" ? -200 : 0;      // auf Servern nicht sinnvoll
            return r;
        }

        var best = installers.OrderByDescending(Rank).First();
        if (Rank(best) < -500) return new LatestInfo { Error = $"winget {pkg.Id} {version}: no installer for {wanted}" };

        var type = (Get(best, "InstallerType") ?? "").ToLowerInvariant();
        var userScope = string.Equals(Get(best, "Scope"), "user", StringComparison.OrdinalIgnoreCase);
        var nested = (Get(best, "NestedInstallerType") ?? "").ToLowerInvariant();
        var effective = type == "zip" && nested.Length > 0 ? "zip" : type;
        var silent = Switch(best, "Silent");
        if (string.IsNullOrWhiteSpace(silent))
        {
            silent = effective switch
            {
                "inno" => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
                "nullsoft" => "/S",
                "burn" => "/quiet /norestart",
                _ => null,   // msi/wix: Standard /qn /norestart; exe ohne Angabe: keine Installation
            };
        }
        var custom = Switch(best, "Custom");
        if (silent != null && !string.IsNullOrWhiteSpace(custom)) silent += " " + custom;
        if (effective is "msi" or "wix") silent = string.IsNullOrWhiteSpace(custom) ? null : "/qn /norestart " + custom;

        // Vergleichsversion: so, wie sie in "Programme und Features" erscheint
        var arpVersion = Seq(best, "AppsAndFeaturesEntries").Concat(Seq(m, "AppsAndFeaturesEntries"))
            .Select(e => Scalar(e, "DisplayVersion")).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        // Installer nur für den angemeldeten Benutzer: auf Servern nicht über das Tool installieren
        if (userScope) silent = null;

        return new LatestInfo
        {
            Version = arpVersion ?? pkg.ArpMax ?? version,
            Uri = Get(best, "InstallerUrl"),
            Sha256 = Get(best, "InstallerSha256")?.ToUpperInvariant(),
            Silent = silent,
            InstallerType = userScope ? "user:" + effective : effective,
            WingetId = pkg.Id,
            Arch = (Get(best, "Architecture") ?? "neutral").ToLowerInvariant(),   // M9-09
        };
    }

    // ---------- YAML-Hilfen ----------

    private static YamlMappingNode Yaml(string text)
    {
        var ys = new YamlStream();
        ys.Load(new StringReader(text));
        return ys.Documents.Count > 0 && ys.Documents[0].RootNode is YamlMappingNode m ? m : new YamlMappingNode();
    }

    private static YamlNode? Child(YamlMappingNode? m, string key) =>
        m != null && m.Children.TryGetValue(new YamlScalarNode(key), out var n) ? n : null;

    private static string? Scalar(YamlMappingNode? m, string key) => (Child(m, key) as YamlScalarNode)?.Value;
    private static string? Scalar(YamlNode n, string key) => Scalar(n as YamlMappingNode, key);
    private static YamlMappingNode? Map(YamlMappingNode? m, string key) => Child(m, key) as YamlMappingNode;

    private static IEnumerable<YamlMappingNode> Seq(YamlMappingNode? m, string key) =>
        (Child(m, key) as YamlSequenceNode)?.Children.OfType<YamlMappingNode>() ?? Enumerable.Empty<YamlMappingNode>();

    private static bool HashEquals(byte[] data, string hex) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(data)), hex, StringComparison.OrdinalIgnoreCase);

    private static void Add(Dictionary<string, List<long>> d, string key, long row)
    {
        if (key.Length == 0) return;
        if (!d.TryGetValue(key, out var l)) d[key] = l = new List<long>();
        l.Add(row);
    }

    private static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    public void Dispose() => _http.Dispose();
}
