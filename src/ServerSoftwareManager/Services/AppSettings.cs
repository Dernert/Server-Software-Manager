using System.IO;
using System.Text.Json;

namespace ServerSoftwareManager.Services;

public sealed class AppSettings
{
    /// <summary>LDAP-Pfad ohne Präfix, z. B. "OU=Server,DC=corp,DC=local". Leer = ganze Domäne.</summary>
    public string? SearchBase { get; set; }

    /// <summary>Optional fester Domain Controller, z. B. "dc01.corp.local". Leer = automatisch.</summary>
    public string? DomainController { get; set; }

    public bool IncludeDisabled { get; set; }

    /// <summary>M19: also load Windows clients (Windows 10/11) from AD. Clients are inventory-only, no install.</summary>
    public bool IncludeClients { get; set; }

    /// <summary>M19: LDAP path for clients, e.g. "OU=Clients,DC=corp,DC=local". Empty = SearchBase (or the whole domain).</summary>
    public string? ClientSearchBase { get; set; }
    public int MaxParallel { get; set; } = 32;
    public int TimeoutMs { get; set; } = 1500;

    /// <summary>"auto" (Demo, wenn PC nicht in Domäne), "on" oder "off".</summary>
    public string DemoMode { get; set; } = "auto";

    /// <summary>Download-Ablage. Relativ zur EXE oder absolut (auch UNC).</summary>
    public string RepoPath { get; set; } = "Repo";

    /// <summary>Zusätzlicher Modulordner für Evergreen (z. B. per Save-Module befüllt). Relativ zur EXE oder absolut.</summary>
    public string EvergreenModulePath { get; set; } = "modules";

    /// <summary>PowerShell für die Evergreen-Abfrage.</summary>
    public string PowerShellExe { get; set; } = "powershell.exe";

    public int EvergreenTimeoutMinutes { get; set; } = 10;

    /// <summary>Cache der Evergreen-App-Definitionen (EVERGREEN_APPS_PATH). Relativ zur EXE oder absolut.</summary>
    public string EvergreenAppsPath { get; set; } = @"data\evergreen-apps";

    /// <summary>Update-Evergreen ausführen, wenn der App-Cache älter ist als so viele Stunden.</summary>
    public int EvergreenUpdateHours { get; set; } = 24;

    /// <summary>Downloads ohne gültige Authenticode-Signatur verwerfen.</summary>
    public bool RequireSignature { get; set; } = true;

    /// <summary>Pfad zu PsExec64.exe (Fallback ohne WinRM). Relativ zur EXE oder absolut.</summary>
    public string PsExecPath { get; set; } = "PsExec64.exe";

    /// <summary>PsExec-Fallback überhaupt verwenden.</summary>
    public bool UsePsExecFallback { get; set; } = true;

    /// <summary>Free space on the system drive that must remain after 3 x installer size (M6-02).</summary>
    public double MinFreeGb { get; set; } = 2;

    /// <summary>F-13: after this many minutes the log notes a long install; a started installer is never ended.</summary>
    public int InstallTimeoutMinutes { get; set; } = 30;

    /// <summary>Repo retention per app: keep the newest N versions (plus installed and recent rollback ones, M6-07).</summary>
    public int RepoKeepVersions { get; set; } = 3;

    /// <summary>Pilot group by OU (M6-09): regexes on the server's OU path; manual marks in data\pilot.json win.</summary>
    public List<string> PilotOus { get; set; } = new();

    /// <summary>Pilot gate (M6-09): non-pilot servers get an app version only after every pilot that has the app verified it.</summary>
    public bool PilotGate { get; set; }

    /// <summary>Wie viele Server gleichzeitig installiert werden.</summary>
    public int MaxParallelInstalls { get; set; } = 4;

    /// <summary>M15-03: how long the tool waits for a Windows update install per server (minutes, 10–720).</summary>
    public int UpdateInstallTimeoutMinutes { get; set; } = 120;

    /// <summary>Beim Scan auch System, Patches, Rollen, Dienste und SQL Server erfassen (M8).</summary>
    public bool CollectSystemInfo { get; set; } = true;

    /// <summary>Tage ohne Windows-Patch, ab denen ein Server als kritisch gilt.</summary>
    public int PatchCriticalDays { get; set; } = 30;

    /// <summary>Freier Speicher in Prozent, ab dem gewarnt wird.</summary>
    public double DiskWarnPercent { get; set; } = 10;

    /// <summary>Dienste, deren Zustand immer angezeigt wird (Namen, * erlaubt).</summary>
    public List<string> WatchedServices { get; set; } = new() { "MSSQL*", "SQLAgent*", "W3SVC", "DNS", "DHCPServer", "NTDS", "Spooler" };

    /// <summary>Automatische Dienste, die gestoppt sein dürfen (oft Trigger-Start).</summary>
    public List<string> IgnoreStoppedServices { get; set; } = new()
    {
        "gupdate", "edgeupdate", "MapsBroker", "sppsvc", "RemoteRegistry", "CDPSvc", "tiledatamodelsvc",
        "WbioSrvc", "TrustedInstaller", "clr_optimization_*", "ShellHWDetection", "BITS", "wuauserv",
        "UsoSvc", "WaaSMedicSvc", "OneSyncSvc*", "GoogleUpdater*", "MozillaMaintenance", "DoSvc", "sppsvc",
    };

    /// <summary>Build-Referenz für SQL Server (dbatools, öffentlich auf GitHub Pages).</summary>
    public string SqlBuildRefUrl { get; set; } = "https://dataplat.github.io/assets/dbatools-buildref-index.json";

    public int SqlBuildRefMaxAgeHours { get; set; } = 24;

    /// <summary>Supportende-API (endoflife.date, nur lesen). {product} wird ersetzt.</summary>
    public string EolApiUrl { get; set; } = "https://endoflife.date/api/v1/products/{product}/";

    /// <summary>Wie lange der EOL-Cache (data/eol) gilt. Standard 7 Tage.</summary>
    public int EolMaxAgeHours { get; set; } = 168;

    /// <summary>Warnung "Support endet bald" so viele Tage vor dem Supportende.</summary>
    public int EolWarnDays { get; set; } = 180;

    /// <summary>Ereignisprotokolle (M18): Zeitraum in Tagen.</summary>
    public int EventDays { get; set; } = 14;

    /// <summary>Höchstens so viele Einträge pro Protokoll und Server (neueste zuerst).</summary>
    public int EventMaxPerLog { get; set; } = 1000;

    /// <summary>Security-Protokoll lesen (nur die SecurityIds aus config/eventlogs.json).</summary>
    public bool EventSecurity { get; set; } = true;

    /// <summary>Meldungstexte der Ereignisse in den Report übernehmen (können Benutzer- und Pfadnamen enthalten).</summary>
    public bool ReportEventMessages { get; set; } = true;

    /// <summary>Audit log entries also to the Application event log (source must exist, see README).</summary>
    public bool AuditEventLog { get; set; }

    /// <summary>Event source for AuditEventLog; created once by an admin, never by the tool.</summary>
    public string AuditEventSource { get; set; } = "ServerSoftwareManager";

    /// <summary>Ignored since the review of F-04 (2026-11-20): downloads are HTTPS only, http:// links are upgraded. Kept so old settings.json files still load.</summary>
    public bool AllowHttp { get; set; }

    /// <summary>winget-Katalog als Ersatzquelle, wenn Evergreen nichts liefert, und für Zuordnungsvorschläge.</summary>
    public bool UseWinget { get; set; } = true;

    /// <summary>Basis-URL des winget-Community-Katalogs (Microsoft-CDN).</summary>
    public string WingetCdn { get; set; } = "https://cdn.winget.microsoft.com/cache";

    /// <summary>Index (source2.msix) neu laden, wenn älter als N Stunden.</summary>
    public int WingetIndexHours { get; set; } = 24;

    /// <summary>F-16: at start, look for a newer release of this tool on GitHub and offer it (never installs on its own).</summary>
    public bool UpdateCheck { get; set; } = true;

    public static string FilePath =>Path.Combine(AppContext.BaseDirectory, "config", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<AppSettings>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                if (s != null)
                {
                    s.MaxParallel = Math.Clamp(s.MaxParallel, 1, 256);
                    s.TimeoutMs = Math.Clamp(s.TimeoutMs, 200, 30000);
                    s.MaxParallelInstalls = Math.Clamp(s.MaxParallelInstalls, 1, 32);
                    s.InstallTimeoutMinutes = Math.Clamp(s.InstallTimeoutMinutes, 1, 240);
                    s.UpdateInstallTimeoutMinutes = Math.Clamp(s.UpdateInstallTimeoutMinutes, 10, 720);
                    return s;
                }
            }
        }
        catch (Exception ex)
        {
            LastLoadError = ex.Message;
            Log.Error($"settings.json not readable ({FilePath}), using default values", ex);
        }
        return new AppSettings();
    }

    /// <summary>M7-01: settings.json existed but could not be read; the command-line mode then does not run (exit 2).</summary>
    public static string? LastLoadError { get; private set; }
}
