using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ServerSoftwareManager.Services;

public sealed class EvergreenAppResult
{
    public string App { get; init; } = "";
    public List<Dictionary<string, string>> Items { get; init; } = new();
    public string? Error { get; init; }
}

public sealed class EvergreenQueryResult
{
    public string? ModuleError { get; init; }
    public string? ModuleVersion { get; init; }
    public string? CacheVersion { get; init; }
    public bool CacheUpdated { get; init; }
    public string? CacheError { get; init; }
    public Dictionary<string, EvergreenAppResult> Apps { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Fragt das PowerShell-Modul Evergreen ab. Läuft in einem eigenen powershell.exe-Prozess
/// (Windows PowerShell 5.1), damit das per Install-Module installierte Modul gefunden wird.
/// Alle Apps werden in einem einzigen Prozess abgefragt.
/// </summary>
public sealed class EvergreenService
{
    private const string Script = @"
param([string[]]$Apps, [string]$ModuleDir, [string]$AppsPath, [int]$UpdateHours)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
# Einige Evergreen-Apps (z. B. MicrosoftSsms) parsen Datumswerte nur mit en-US-Kultur korrekt.
try {
    [Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::GetCultureInfo('en-US')
    [Threading.Thread]::CurrentThread.CurrentUICulture = [Globalization.CultureInfo]::GetCultureInfo('en-US')
} catch { }
try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }
if ($ModuleDir -and (Test-Path -LiteralPath $ModuleDir)) { $env:PSModulePath = $ModuleDir + ';' + $env:PSModulePath }
if ($AppsPath) {
    if (-not (Test-Path -LiteralPath $AppsPath)) { New-Item -ItemType Directory -Path $AppsPath -Force | Out-Null }
    $env:EVERGREEN_APPS_PATH = $AppsPath
}
try {
    Import-Module Evergreen -ErrorAction Stop
} catch {
    Write-Output ('##JSON##' + (ConvertTo-Json -Compress -InputObject @{ ModuleError = $_.Exception.Message }))
    exit 0
}
# Neuere Evergreen-Versionen laden die App-Definitionen separat (Update-Evergreen).
$cacheError = $null
$cacheUpdated = $false
if (Get-Command Update-Evergreen -ErrorAction SilentlyContinue) {
    $root = Get-EvergreenAppsPath
    $verFile = Join-Path $root '.evergreen_version'
    $appsDir = Join-Path $root 'Apps'
    $stale = -not (Test-Path $appsDir) -or -not (Test-Path $verFile) -or
             ((Get-Item $verFile).LastWriteTime -lt (Get-Date).AddHours(-$UpdateHours))
    if ($stale) {
        try { Update-Evergreen -Confirm:$false | Out-Null; $cacheUpdated = $true }
        catch { $cacheError = $_.Exception.Message }
    }
    if (-not (Test-Path $appsDir)) {
        Write-Output ('##JSON##' + (ConvertTo-Json -Compress -InputObject @{ ModuleError = ""Evergreen-App-Definitionen fehlen und Update-Evergreen schlug fehl: $cacheError"" }))
        exit 0
    }
}
$cacheVersion = $null
try { $cacheVersion = (Get-Content (Join-Path (Get-EvergreenAppsPath) '.evergreen_version') -Raw).Trim() } catch { }
$results = foreach ($a in $Apps) {
    try {
        $items = @(Get-EvergreenApp -Name $a -ErrorAction Stop | ForEach-Object {
            $h = @{}
            foreach ($p in $_.PSObject.Properties) { $h[$p.Name] = [string]$p.Value }
            $h
        })
        @{ App = $a; Items = $items; Error = $null }
    } catch {
        @{ App = $a; Items = @(); Error = $_.Exception.Message }
    }
}
$out = @{
    ModuleVersion = [string](Get-Module Evergreen).Version
    CacheVersion  = $cacheVersion
    CacheUpdated  = $cacheUpdated
    CacheError    = $cacheError
    Results       = @($results)
}
Write-Output ('##JSON##' + (ConvertTo-Json -Compress -Depth 6 -InputObject $out))
";

    public async Task<EvergreenQueryResult> QueryAsync(IReadOnlyCollection<string> apps, AppSettings settings, CancellationToken ct)
    {
        if (apps.Count == 0) return new EvergreenQueryResult();

        var moduleDir = ResolvePath(settings.EvergreenModulePath);
        var appsPath = ResolvePath(settings.EvergreenAppsPath);
        var full = "& {" + Script + "} -Apps @(" + string.Join(",", apps.Select(Quote)) + ")" +
                   " -ModuleDir " + Quote(moduleDir ?? "") +
                   " -AppsPath " + Quote(appsPath ?? "") +
                   " -UpdateHours " + Math.Max(1, settings.EvergreenUpdateHours);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));

        var psi = new ProcessStartInfo
        {
            FileName = string.IsNullOrWhiteSpace(settings.PowerShellExe) ? "powershell.exe" : settings.PowerShellExe,
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe konnte nicht gestartet werden.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, settings.EvergreenTimeoutMinutes)));
        try
        {
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* bereits beendet */ }
            ct.ThrowIfCancellationRequested(); // Abbruch durch Benutzer
            throw new TimeoutException($"Evergreen-Abfrage nach {settings.EvergreenTimeoutMinutes} min abgebrochen.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        var line = stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("##JSON##", StringComparison.Ordinal));
        if (line == null)
        {
            Log.Error($"Evergreen ohne Ergebnis. ExitCode={proc.ExitCode} stderr={stderr} stdout={stdout}");
            throw new InvalidOperationException("Evergreen lieferte kein Ergebnis. " + FirstLine(stderr));
        }

        return Parse(line["##JSON##".Length..]);
    }

    private static EvergreenQueryResult Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("ModuleError", out var me) && me.ValueKind == JsonValueKind.String)
            return new EvergreenQueryResult { ModuleError = me.GetString() };

        string? Str(string name) =>
            root.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v.ToString() : null;

        var result = new EvergreenQueryResult
        {
            ModuleVersion = Str("ModuleVersion"),
            CacheVersion = Str("CacheVersion"),
            CacheUpdated = root.TryGetProperty("CacheUpdated", out var cu) && cu.ValueKind == JsonValueKind.True,
            CacheError = Str("CacheError"),
        };

        if (root.TryGetProperty("Results", out var results))
        {
            foreach (var r in AsArray(results))
            {
                var app = r.TryGetProperty("App", out var a) ? a.ToString() : "";
                var items = new List<Dictionary<string, string>>();
                if (r.TryGetProperty("Items", out var itemsEl))
                {
                    foreach (var item in AsArray(itemsEl))
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var p in item.EnumerateObject())
                            d[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? "" : p.Value.ToString();
                        items.Add(d);
                    }
                }
                var err = r.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                result.Apps[app] = new EvergreenAppResult { App = app, Items = items, Error = err };
            }
        }
        return result;
    }

    // ConvertTo-Json (5.1) gibt einzelne Elemente teils ohne Array aus.
    private static IEnumerable<JsonElement> AsArray(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Array => e.EnumerateArray(),
        JsonValueKind.Object => new[] { e },
        _ => Array.Empty<JsonElement>(),
    };

    /// <summary>
    /// Wählt aus der Evergreen-Ausgabe den passenden Eintrag mit der höchsten Version.
    /// Filterwerte: exakt (ohne Groß/Klein), "re:&lt;Regex&gt;" für reguläre Ausdrücke.
    /// Platzhalter: {arch} = Architektur der Installation, {major} = erste Zahl der installierten Version.
    /// </summary>
    public static Dictionary<string, string>? Pick(IEnumerable<Dictionary<string, string>> items, AppDefinition def, string? arch, string? major = null)
    {
        var filters = def.Filter.Select(f => (f.Key, Value: ResolveFilter(f.Value, arch, major))).ToList();
        return items
            .Where(i => filters.All(f => i.TryGetValue(f.Key, out var v) && FilterMatches(v, f.Value)))
            .Where(i => i.ContainsKey("Version"))
            .OrderByDescending(i => i["Version"], VersionUtil.Comparer)
            .FirstOrDefault();
    }

    public static string ResolveFilter(string value, string? arch, string? major) => value
        .Replace("{arch}", string.IsNullOrWhiteSpace(arch) ? "x64" : arch, StringComparison.OrdinalIgnoreCase)
        .Replace("{major}", major ?? "", StringComparison.OrdinalIgnoreCase);

    private static bool FilterMatches(string actual, string wanted)
    {
        if (wanted.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return System.Text.RegularExpressions.Regex.IsMatch(actual, wanted[3..],
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
            }
            catch
            {
                return false;
            }
        }
        return string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase);
    }

    public static string? ResolvePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
    }

    private static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    private static string FirstLine(string s) =>
        s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
}
