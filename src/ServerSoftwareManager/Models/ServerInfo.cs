using System.Collections.ObjectModel;

namespace ServerSoftwareManager.Models;

public enum ServerStatus { Unknown, Checking, WinRm, RpcSmb, Limited, Offline }

public enum HintKind { None, Info, Warning, Error }

public sealed class ServerInfo : ObservableObject
{
    public required string Name { get; init; }
    public required string HostName { get; init; }
    public string? OperatingSystem { get; init; }
    public string? OsVersion { get; init; }
    public string? DistinguishedName { get; init; }
    public string? Container { get; init; }
    public string? Description { get; init; }
    public DateTime? LastLogon { get; init; }

    /// <summary>Von Hand ergänzt (nicht aus dem AD).</summary>
    public bool IsManual { get; init; }

    /// <summary>
    /// M19: Windows client (Windows 10/11). Client when the scan OR the AD names a client OS, so a stale
    /// or blank name on one side never turns a client into a server (review M19-01).
    /// Clients are inventory-only: no install, uninstall or rollback (see Services.ChangeGate).
    /// </summary>
    public bool IsClient => IsClientOs(SysInfo?.OsCaption) || IsClientOs(OperatingSystem);

    /// <summary>Any OS name known (scan or AD). Without it the tool does not change the machine.</summary>
    public bool OsKnown => !string.IsNullOrWhiteSpace(SysInfo?.OsCaption) || !string.IsNullOrWhiteSpace(OperatingSystem);

    public string KindText => IsClient ? "Client" : "Server";

    /// <summary>F-12: the "Server" page lists servers only, the "Clients" page clients only (owner 2026-11-27).</summary>
    public static bool ListedOn(string page, ServerInfo s) => page switch
    {
        "clients" => s.IsClient,
        "server" => !s.IsClient,
        _ => true,
    };

    /// <summary>"Windows 11 Pro" → true, "Windows Server 2022" → false, unknown → false (treated as server).</summary>
    public static bool IsClientOs(string? os) =>
        !string.IsNullOrWhiteSpace(os)
        && os.Contains("Windows", StringComparison.OrdinalIgnoreCase)
        && !os.Contains("Server", StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<SoftwareEntry> Software { get; } = new();

    private ServerStatus _status;
    public ServerStatus Status
    {
        get => _status;
        set
        {
            if (!Set(ref _status, value)) return;
            OnPropertyChanged(nameof(AccessText));
            OnPropertyChanged(nameof(HintText));
            OnPropertyChanged(nameof(HintDetail));
            OnPropertyChanged(nameof(HintKind));
        }
    }

    private bool? _ping, _winRmHttp, _winRmHttps, _rpc, _smb;
    public bool? Ping { get => _ping; set => Set(ref _ping, value); }
    public bool? WinRmHttp { get => _winRmHttp; set => Set(ref _winRmHttp, value); }
    public bool? WinRmHttps { get => _winRmHttps; set => Set(ref _winRmHttps, value); }
    public bool? Rpc { get => _rpc; set => Set(ref _rpc, value); }
    public bool? Smb { get => _smb; set => Set(ref _smb, value); }

    private DateTime? _lastChecked;
    public DateTime? LastChecked { get => _lastChecked; set => Set(ref _lastChecked, value); }

    private DateTime? _lastScan;
    public DateTime? LastScan { get => _lastScan; set { if (Set(ref _lastScan, value)) OnPropertyChanged(nameof(ScanText)); } }

    private string? _scanMethod;
    public string? ScanMethod { get => _scanMethod; set { if (Set(ref _scanMethod, value)) OnPropertyChanged(nameof(ScanText)); } }

    private string? _scanError;
    public string? ScanError { get => _scanError; set => Set(ref _scanError, value); }

    private bool _isScanning;
    public bool IsScanning { get => _isScanning; set { if (Set(ref _isScanning, value)) OnPropertyChanged(nameof(ScanText)); } }

    public string ScanText => IsScanning
        ? "scanne …"
        : LastScan is DateTime d
            ? $"{d:dd.MM.yyyy HH:mm} per {ScanMethod} · {Software.Count} Einträge"
            : "noch nicht gescannt";

    // ---------- Serverdoku (M8) ----------

    /// <summary>Grenzwerte aus settings.json, beim Start gesetzt.</summary>
    public static int PatchCriticalDays { get; set; } = 30;
    public static double DiskWarnPercent { get; set; } = 10;

    private SystemInfo? _sysInfo;
    public SystemInfo? SysInfo
    {
        get => _sysInfo;
        set
        {
            if (!Set(ref _sysInfo, value)) return;
            RefreshSysInfo();
        }
    }

    public void RefreshSysInfo()
    {
        OnPropertyChanged(nameof(SysInfo));
        OnPropertyChanged(nameof(IsClient));
        OnPropertyChanged(nameof(KindText));
        OnPropertyChanged(nameof(OsKnown));
        OnPropertyChanged(nameof(PatchCritical));
        OnPropertyChanged(nameof(PatchText)); OnPropertyChanged(nameof(PatchAgeText));
        OnPropertyChanged(nameof(RebootText));
        OnPropertyChanged(nameof(RebootPending)); OnPropertyChanged(nameof(ShowRebootButton));
        OnPropertyChanged(nameof(LowDisk));
        OnPropertyChanged(nameof(SqlOutdated));
        OnPropertyChanged(nameof(SqlInstances));
        OnPropertyChanged(nameof(AlertsText)); OnPropertyChanged(nameof(AlertsTip));
    }

    private Services.EolInfo? _osEol;
    /// <summary>Supportstand des Betriebssystems (endoflife.date windows-server).</summary>
    public Services.EolInfo? OsEol
    {
        get => _osEol;
        set
        {
            if (!Set(ref _osEol, value)) return;
            OnPropertyChanged(nameof(OsEolReached));
            OnPropertyChanged(nameof(OsEolSoon));
            OnPropertyChanged(nameof(OsSupportText));
            OnPropertyChanged(nameof(AlertsText)); OnPropertyChanged(nameof(AlertsTip));
        }
    }

    // ---------- Windows Updates (M15-01) ----------

    private UpdateSnapshot? _windowsUpdates;
    /// <summary>Last search for missing Windows updates (null = never searched).</summary>
    public UpdateSnapshot? WindowsUpdates
    {
        get => _windowsUpdates;
        set
        {
            if (!Set(ref _windowsUpdates, value)) return;
            OnPropertyChanged(nameof(WindowsUpdatesText));
            OnPropertyChanged(nameof(MissingSecurity));
            OnPropertyChanged(nameof(UpdatesTabHeader));
            OnPropertyChanged(nameof(AlertsText)); OnPropertyChanged(nameof(AlertsTip));
        }
    }

    /// <summary>Missing security updates from the last search (0 = none or never searched).</summary>
    public int MissingSecurity => WindowsUpdates?.SecurityCount ?? 0;

    /// <summary>Tab header with the number of missing updates (M15-02).</summary>
    public string UpdatesTabHeader => WindowsUpdates is { Updates.Count: > 0 } w ? $"Windows Updates {w.Updates.Count}" : "Windows Updates";

    private bool _isSearchingUpdates;
    public bool IsSearchingUpdates
    {
        get => _isSearchingUpdates;
        set { if (Set(ref _isSearchingUpdates, value)) OnPropertyChanged(nameof(WindowsUpdatesText)); }
    }

    public string WindowsUpdatesText => IsSearchingUpdates ? "Windows Updates: suche …"
        : WindowsUpdates == null ? "Windows Updates: noch nicht gesucht"
        : $"Windows Updates {WindowsUpdates.Collected:dd.MM. HH:mm}: " + Services.WindowsUpdateService.Summary(WindowsUpdates);

    // ---------- Ereignisprotokolle (M18) ----------

    private EventSnapshot? _events;
    public EventSnapshot? Events { get => _events; set { _events = value; RefreshEvents(); } }

    private bool _isReadingEvents;
    public bool IsReadingEvents { get => _isReadingEvents; set { if (Set(ref _isReadingEvents, value)) OnPropertyChanged(nameof(EventsText)); } }

    /// <summary>Nach Änderung des Rauschfilters oder neuem Stand aufrufen.</summary>
    public void RefreshEvents()
    {
        OnPropertyChanged(nameof(Events));
        OnPropertyChanged(nameof(EventCritical));
        OnPropertyChanged(nameof(EventErrors));
        OnPropertyChanged(nameof(EventsText));
        OnPropertyChanged(nameof(AlertsText)); OnPropertyChanged(nameof(AlertsTip));
    }

    private int EventCount(int level) => Events?.Groups.Where(g => g.Level == level && !g.Ignored).Sum(g => g.Count) ?? 0;

    /// <summary>Kritische Ereignisse im Zeitraum (ohne ausgeblendete).</summary>
    public int EventCritical => EventCount(1);
    public int EventErrors => EventCount(2);

    public string EventsText => IsReadingEvents ? "lese Ereignisse …"
        : Events is not { } e ? "noch nicht gelesen (\"Ereignisse lesen\")"
        : e.Error != null ? $"{e.Collected:dd.MM.yyyy HH:mm}: {e.Error}" + (e.DataFrom is DateTime df ? $" · angezeigt: Stand {df:dd.MM.yyyy HH:mm}" : "")
        : $"Stand {e.Collected:dd.MM.yyyy HH:mm} per {e.Method} · letzte {e.Days} Tage · {e.Logs.Count} Protokolle";

    public bool OsEolReached => OsEol?.Reached(DateTime.Today) == true;
    public bool OsEolSoon => OsEol?.Soon(DateTime.Today, Services.EolService.WarnDays) == true;

    /// <summary>"bis 09.01.2029", "beendet seit …" oder "unbekannt".</summary>
    public string OsSupportText => OsEol is not { } e ? "unbekannt (\"Updates prüfen\")"
        : OsEolReached ? (e.Release.EolFrom is DateTime d ? $"beendet seit {d:dd.MM.yyyy}" : "beendet")
          + (e.Release.EoesFrom is DateTime x && x.Date > DateTime.Today ? $" · ESU bis {x:dd.MM.yyyy}" : "")
        : e.Release.EolFrom is DateTime f ? $"bis {f:dd.MM.yyyy}" : "kein Ende angekündigt";

    public IReadOnlyList<SqlInstance> SqlInstances => SysInfo?.SqlInstances ?? (IReadOnlyList<SqlInstance>)Array.Empty<SqlInstance>();

    /// <summary>Nur bewertbar, wenn per WinRM erfasst (Remote-Registry liefert keine Hotfixes).</summary>
    public bool PatchCritical => SysInfo is { IsFull: true } si && (si.DaysSincePatch is not int d || d > PatchCriticalDays);

    public string PatchText => SysInfo is not { IsFull: true } si ? "unbekannt"
        : si.LastPatch is DateTime lp ? $"{lp:dd.MM.yyyy} (vor {si.DaysSincePatch} Tagen)" : "keine Hotfixes gefunden";

    /// <summary>Installs by the tool with 3010/1641 after the last boot (M6-04), set from the history.</summary>
    public string? HistoryRebootText { get; private set; }

    public void SetHistoryReboot(string? text)
    {
        if (HistoryRebootText == text) return;
        HistoryRebootText = text;
        OnPropertyChanged(nameof(HistoryRebootText));
        OnPropertyChanged(nameof(RebootPending)); OnPropertyChanged(nameof(ShowRebootButton));
        OnPropertyChanged(nameof(RebootText));
        OnPropertyChanged(nameof(AlertsText)); OnPropertyChanged(nameof(AlertsTip));
    }

    private string? _pilotText;
    /// <summary>M6-09: "Pilot" (manual), "Pilot (OU)" or null; shown as a pill in the server list.</summary>
    public string? PilotText
    {
        get => _pilotText;
        set { if (Set(ref _pilotText, value)) OnPropertyChanged(nameof(IsPilot)); }
    }
    public bool IsPilot => PilotText != null;

    private string? _rebootState;
    /// <summary>M15-04: "Neustart läuft … (3 min)", "Neustart: wieder online nach 4 min" or null. Session only.</summary>
    public string? RebootState { get => _rebootState; set => Set(ref _rebootState, value); }

    private bool _isRebooting;
    /// <summary>M15-04: a reboot was requested and the tool still waits for the server.</summary>
    public bool IsRebooting { get => _isRebooting; set => Set(ref _isRebooting, value); }

    /// <summary>M15-04: "Neu starten …" in the updates tab: servers with a pending reboot, never clients.</summary>
    public bool ShowRebootButton => !IsClient && RebootPending;

    /// <summary>Registry flags or an install of the tool that needs a reboot (M6-04). Display only.</summary>
    public bool RebootPending => SysInfo?.RebootPending == true || HistoryRebootText != null;

    /// <summary>Reasons from the registry and from the history, e.g. "ja (Windows Update; Installation 7-Zip 24.09 am …)".</summary>
    public string RebootText => HistoryRebootText == null ? SysInfo?.RebootText ?? "unbekannt"
        : "ja (" + string.Join("; ", new[] { SysInfo?.RebootPending == true ? string.Join(", ", SysInfo.RebootReasons!) : null, HistoryRebootText }.Where(x => x != null)) + ")";

    public bool LowDisk => SysInfo?.MinFreePercent is double p && p < DiskWarnPercent;

    public bool SqlOutdated => SysInfo?.SqlInstances?.Any(i => i.Status is SqlStatus.Outdated or SqlStatus.Unsupported) == true;

    /// <summary>Kurzinfo für die Serverliste.</summary>
    public string AlertsText
    {
        get
        {
            var parts = new List<string>();
            if (PatchCritical) parts.Add(SysInfo?.DaysSincePatch is int d ? $"Patch {d} T" : "Patch ?");
            if (RebootPending) parts.Add("Neustart");
            if (LowDisk) parts.Add("Speicher");
            if (SqlOutdated) parts.Add("SQL");
            if (MissingSecurity > 0) parts.Add($"Sich. {MissingSecurity}");   // M15-02: missing security updates
            if (EventCritical > 0) parts.Add($"Ereignisse {EventCritical} krit.");
            if (EolCount > 0) parts.Add($"Software ohne Support {EolCount}");   // review F-02
            if (BlockedCount > 0) parts.Add($"Unerwünscht {BlockedCount}");   // M6-08
            if (OsEolReached) parts.Add("OS-EOL");
            else if (OsEolSoon) parts.Add("OS-EOL bald");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>F-18: tooltip of the warning icon in the server list, one alert per line in full words.</summary>
    public string AlertsTip
    {
        get
        {
            var parts = new List<string>();
            if (PatchCritical) parts.Add(SysInfo?.DaysSincePatch is int d ? $"Letzter Patch vor {d} Tagen" : "Kein Patch gefunden");
            if (RebootPending) parts.Add("Neustart ausstehend");
            if (LowDisk) parts.Add("Wenig freier Speicher");
            if (SqlOutdated) parts.Add("SQL Server veraltet oder ohne Support");
            if (MissingSecurity > 0) parts.Add($"{MissingSecurity} Sicherheitsupdates fehlen");
            if (EventCritical > 0) parts.Add($"{EventCritical} kritische Ereignisse");
            if (EolCount > 0) parts.Add($"{EolCount} Programme ohne Support");
            if (BlockedCount > 0) parts.Add($"{BlockedCount} unerwünschte Programme");
            if (OsEolReached) parts.Add("Betriebssystem ohne Support");
            else if (OsEolSoon) parts.Add("Betriebssystem-Support endet bald");
            return string.Join("\n", parts);
        }
    }

    /// <summary>F-18: days since the last patch for the server list, e.g. "vor 43 T"; empty when unknown.</summary>
    public string PatchAgeText => SysInfo?.DaysSincePatch is int d ? $"vor {d} T" : "";

    public int OutdatedCount => Software.Count(s => s.Status == SoftwareStatus.Outdated);
    /// <summary>Installationen ohne Support (Software, ohne Betriebssystem).</summary>
    public int EolCount => Software.Count(s => s.SupportEnded);

    /// <summary>Installations on the list of unwanted software (M6-08).</summary>
    public int BlockedCount => Software.Count(s => s.Status == SoftwareStatus.Blocked);

    public string OutdatedBadge => OutdatedCount > 0 ? OutdatedCount.ToString() : "";

    public void RefreshCounts()
    {
        OnPropertyChanged(nameof(AlertsText)); OnPropertyChanged(nameof(AlertsTip));
        OnPropertyChanged(nameof(OutdatedCount));
        OnPropertyChanged(nameof(OutdatedBadge));
        OnPropertyChanged(nameof(EolCount));
        OnPropertyChanged(nameof(BlockedCount));
        OnPropertyChanged(nameof(ScanText));
    }

    /// <summary>Ersetzt das Inventar. Nur auf dem UI-Thread aufrufen.</summary>
    public void ReplaceSoftware(IEnumerable<SoftwareEntry> items)
    {
        var copy = items.ToList();
        Software.Clear();
        foreach (var s in copy) Software.Add(s);
        RefreshCounts();
    }

    /// <summary>
    /// M19: may the old state (scan, inventory, reachability) move to the freshly loaded entry? Same host name, and
    /// AD does not now name a different kind of device (server name reused for a client or the other way).
    /// </summary>
    public static bool StateCarriesOver(ServerInfo old, ServerInfo fresh) =>
        string.Equals(old.HostName, fresh.HostName, StringComparison.OrdinalIgnoreCase)
        && old.IsManual == fresh.IsManual   // an AD entry's scan never moves to a manual one or back (final check M19-01)
        && (string.IsNullOrWhiteSpace(fresh.OperatingSystem) || IsClientOs(fresh.OperatingSystem) == old.IsClient);

    /// <summary>Übernimmt Prüf- und Inventarstand von einem älteren Objekt (z. B. nach neuem AD-Laden).</summary>
    public void CopyStateFrom(ServerInfo old)
    {
        Ping = old.Ping;
        WinRmHttp = old.WinRmHttp;
        WinRmHttps = old.WinRmHttps;
        Rpc = old.Rpc;
        Smb = old.Smb;
        LastChecked = old.LastChecked;
        Status = old.Status == ServerStatus.Checking ? ServerStatus.Unknown : old.Status;
        LastScan = old.LastScan;
        ScanMethod = old.ScanMethod;
        ScanError = old.ScanError;
        SysInfo = old.SysInfo;
        Events = old.Events;
        WindowsUpdates = old.WindowsUpdates;   // M15-01
        ReplaceSoftware(old.Software);
    }

    public string AccessText => Status switch
    {
        ServerStatus.Checking => "prüfe …",
        ServerStatus.WinRm => "WinRM erreichbar" + (WinRmHttps == true ? " (5986/HTTPS)" : " (5985)"),
        ServerStatus.RpcSmb => "nur RPC/SMB – Inventar per Remote-Registry, Install per PsExec",
        ServerStatus.Limited => "erreichbar, aber keine Verwaltungsports offen",
        ServerStatus.Offline => "nicht erreichbar",
        _ => "nicht geprüft",
    };

    public HintKind HintKind => Status switch
    {
        ServerStatus.Unknown => HintKind.Info,
        ServerStatus.RpcSmb => HintKind.Warning,
        ServerStatus.Limited or ServerStatus.Offline => HintKind.Error,
        _ => HintKind.None,
    };

    public string? HintText => Status switch
    {
        ServerStatus.Unknown => "Noch nicht geprüft. \"Erreichbarkeit prüfen\" ausführen.",
        ServerStatus.RpcSmb => "WinRM ist aus. Inventar läuft per Remote-Registry, Installation nur per PsExec-Fallback.",
        ServerStatus.Limited => "Server antwortet, aber 5985/5986, 135 und 445 sind zu. Firewall prüfen.",
        ServerStatus.Offline => "Server antwortet nicht auf Ping, 5985, 5986, 135, 445.",
        _ => null,
    };

    /// <summary>F-19: how-to behind the InfoBar link "So aktivieren" (only when WinRM is off).</summary>
    public string? HintDetail => Status == ServerStatus.RpcSmb
        ? "Aktivierung per GPO: Computerkonfiguration > Richtlinien > Administrative Vorlagen > Windows-Komponenten > " +
          "Windows-Remoteverwaltung > WinRM-Dienst > \"Remoteserververwaltung über WinRM zulassen\", " +
          "dazu Dienst WinRM auf Automatisch und Firewall-Regel \"Windows-Remoteverwaltung (HTTP-In)\". " +
          "Lokal alternativ: Enable-PSRemoting -Force"
        : null;
}
