using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Data;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly AdService _ad = new();
    private readonly ReachabilityService _reach = new();
    private readonly InventoryService _inventory = new();
    private InventoryStore.FileStamp? _inventoryStamp;
    private readonly EvergreenService _evergreen = new();
    private readonly DownloadService _download = new();
    private readonly WebSourceService _webSources = new();
    private readonly WingetService _winget = new();
    private readonly InstallService _installer = new();
    private AppCatalog _catalog = AppCatalog.Load();
    private readonly LatestCache _latest = LatestCache.Load();
    private readonly SqlBuildService _sqlBuilds = new();
    private readonly EolService _eol = new();
    private EventLogConfig _eventConfig = EventLogConfig.Load();

    private SessionCredential? _cred;
    private CancellationTokenSource? _cts;

    public ObservableCollection<ServerInfo> Servers { get; } = new();
    public ICollectionView ServersView { get; }

    public ObservableCollection<SoftwareGroup> SoftwareGroups { get; } = new();
    public ICollectionView SoftwareView { get; }

    public ObservableCollection<SqlRow> SqlRows { get; } = new();

    public IReadOnlyList<KeyValuePair<ServerFilterMode, string>> ServerFilterOptions { get; } = new[]
    {
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.All, "Alle"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.Outdated, "Nur mit veralteter Software"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.Errors, "Nur mit Scan-Fehlern"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.Unreachable, "Nur nicht erreichbar"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.Manual, "Nur manuell ergänzt"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.PatchCritical, "Patchstand kritisch"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.SecurityUpdates, "Sicherheitsupdates fehlen"),   // M15-02
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.RebootPending, "Neustart ausstehend"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.LowDisk, "Speicher knapp"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.SqlOutdated, "SQL Server veraltet"),
        new KeyValuePair<ServerFilterMode, string>(ServerFilterMode.Blocked, "Nur mit unerwünschter Software"),
    };

    public bool IsDemo { get; }
    public string DomainText { get; }

    public RelayCommand LoadAdCommand { get; }
    public RelayCommand CheckCommand { get; }
    public RelayCommand ScanCommand { get; }
    public RelayCommand ScanSelectedCommand { get; }
    public RelayCommand EventsCommand { get; }
    public RelayCommand EventsSelectedCommand { get; }
    public RelayCommand SearchUpdatesCommand { get; }          // M15-01
    public RelayCommand SearchUpdatesSelectedCommand { get; }
    public RelayCommand InstallUpdatesCommand { get; }                 // M15-03: checked updates of the shown server
    public RelayCommand InstallSecurityUpdatesSelectedCommand { get; } // M15-03: security updates of the selected server
    public RelayCommand InstallSecurityUpdatesAllCommand { get; }      // M15-03: security updates of all servers
    public RelayCommand HideEventCommand { get; }
    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand ReportCommand { get; }
    public RelayCommand MapCommand { get; }
    public RelayCommand InstallCommand { get; }
    public RelayCommand InstallAllCommand { get; }
    public RelayCommand InstallSoftwareCommand { get; }
    public RelayCommand DownloadSelectedCommand { get; }
    public RelayCommand DownloadAllCommand { get; }
    public RelayCommand OpenRepoCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand CredentialsCommand { get; }
    public RelayCommand AddServerCommand { get; }
    public RelayCommand RemoveServerCommand { get; }
    public RelayCommand CheckSelectedCommand { get; }
    public RelayCommand RunAllCommand { get; }
    public RelayCommand ServerReportCommand { get; }
    public RelayCommand CopyHostnameCommand { get; }
    public RelayCommand CopySysDocCommand { get; }

    public MainViewModel()
    {
        ServersView = CollectionViewSource.GetDefaultView(Servers);
        ServersView.Filter = FilterServer;
        ServersView.SortDescriptions.Add(new SortDescription(nameof(ServerInfo.Name), ListSortDirection.Ascending));

        SoftwareView = CollectionViewSource.GetDefaultView(SoftwareGroups);
        SoftwareView.Filter = FilterSoftware;

        var domain = AdService.GetComputerDomain();
        IsDemo = _settings.DemoMode?.ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => domain == null,
        };
        if (IsDemo)
        {
            // Demo packages without files (M9): same catalog path as real packages
            PackageStore.UseDemo(DemoData.Packages());
            _catalog = AppCatalog.Load();
        }
        AuditLog.EventLogEnabled = _settings.AuditEventLog && !IsDemo;
        AuditLog.EventSource = _settings.AuditEventSource;
        AuditLog.WriteFailed += msg => Application.Current?.Dispatcher.BeginInvoke(() => StatusText = msg);
        DomainText = IsDemo
            ? "demo.local (Testdaten)"
            : (domain ?? _settings.DomainController ?? "Domäne unbekannt") +
              (string.IsNullOrWhiteSpace(_settings.SearchBase) ? "" : " · " + _settings.SearchBase);

        LoadAdCommand = new RelayCommand(LoadAdAsync, () => !IsBusy);
        CheckCommand = new RelayCommand(CheckAllAsync, () => !IsBusy && Servers.Count > 0);
        ScanCommand = new RelayCommand(() => ScanAsync(Servers.ToList(), recheckAll: false), () => !IsBusy && Servers.Count > 0);
        ScanSelectedCommand = new RelayCommand(
            () => SelectedServer == null ? Task.CompletedTask : ScanAsync(new[] { SelectedServer }, recheckAll: true),
            () => !IsBusy && SelectedServer != null);
        CheckUpdatesCommand = new RelayCommand(CheckUpdatesAsync, () => !IsBusy);
        EventsCommand = new RelayCommand(() => ReadEventsAsync(Servers.ToList()), () => !IsBusy && Servers.Count > 0);
        EventsSelectedCommand = new RelayCommand(
            () => SelectedServer == null ? Task.CompletedTask : ReadEventsAsync(new[] { SelectedServer }),
            () => !IsBusy && SelectedServer != null);
        HideEventCommand = new RelayCommand(HideSelectedEventAsync, () => SelectedEvent != null);
        SearchUpdatesCommand = new RelayCommand(() => SearchUpdatesAsync(Servers.ToList()), () => !IsBusy && Servers.Count > 0);
        SearchUpdatesSelectedCommand = new RelayCommand(
            () => SelectedServer == null ? Task.CompletedTask : SearchUpdatesAsync(new[] { SelectedServer }),
            () => !IsBusy && SelectedServer != null);
        InstallUpdatesCommand = new RelayCommand(
            () => SelectedServer is { } us
                ? InstallWindowsUpdatesAsync(new[] { (us, us.WindowsUpdates?.Updates.Where(u => u.Selected && u.CanInstall).ToList() ?? new()) })
                : Task.CompletedTask,
            () => !IsBusy && SelectedServer is { IsClient: false } && UpdateSelectedCount > 0);
        InstallSecurityUpdatesSelectedCommand = new RelayCommand(
            () => SelectedServer is { } ss ? InstallWindowsUpdatesAsync(new[] { (ss, SecurityUpdates(ss)) }) : Task.CompletedTask,
            () => !IsBusy && SelectedServer is { IsClient: false } sel && SecurityUpdates(sel).Count > 0);
        InstallSecurityUpdatesAllCommand = new RelayCommand(
            () => InstallWindowsUpdatesAsync(Servers.Where(s => !s.IsClient && SecurityUpdates(s).Count > 0).Select(s => (s, SecurityUpdates(s))).ToList()),
            () => !IsBusy && Servers.Any(s => !s.IsClient && SecurityUpdates(s).Count > 0));
        ReportCommand = new RelayCommand(ReportAsync, () => !IsBusy && Servers.Count > 0);
        MapCommand = new RelayCommand(MapAsync, () => !IsBusy && Servers.Count > 0);
        InstallCommand = new RelayCommand(InstallSelectedAsync, () => !IsBusy && SelectedServer != null);
        InstallAllCommand = new RelayCommand(InstallAllAsync, () => !IsBusy && Servers.Count > 0);
        InstallSoftwareCommand = new RelayCommand(InstallSoftwareAsync, () => !IsBusy && SelectedSoftware != null);
        DownloadSelectedCommand = new RelayCommand(
            () => DownloadAsync(SelectedServer?.Software.Where(s => s.IsSelected && s.CanDownload) ?? Enumerable.Empty<SoftwareEntry>()),
            () => !IsBusy && SelectedServer != null);
        DownloadAllCommand = new RelayCommand(
            () => DownloadAsync(Servers.SelectMany(s => s.Software).Where(s => s.CanDownload)),
            () => !IsBusy && Servers.Count > 0);
        OpenRepoCommand = new RelayCommand(OpenRepoAsync);
        CancelCommand = new RelayCommand(CancelAsync, () => CanCancel);
        CredentialsCommand = new RelayCommand(EditCredentialsAsync, () => !IsBusy);
        AddServerCommand = new RelayCommand(AddServerAsync, () => !IsBusy);
        RemoveServerCommand = new RelayCommand(RemoveServerAsync, () => !IsBusy && SelectedServer?.IsManual == true);
        CheckSelectedCommand = new RelayCommand(() => SelectedServer == null ? Task.CompletedTask : CheckAsync(new List<ServerInfo> { SelectedServer }), () => !IsBusy && SelectedServer != null);
        RunAllCommand = new RelayCommand(RunAllAsync, () => !IsBusy);
        ServerReportCommand = new RelayCommand(ServerReportAsync, () => !IsBusy && SelectedServer != null);
        CopyHostnameCommand = new RelayCommand(() => Copy(SelectedServer?.HostName, "Hostname"), () => SelectedServer != null);
        CopySysDocCommand = new RelayCommand(() => Copy(SelectedServer == null ? null : SysDocText(SelectedServer), "Serverdoku"), () => SelectedServer != null);

        ServerInfo.PatchCriticalDays = Math.Max(1, _settings.PatchCriticalDays);
        ServerInfo.DiskWarnPercent = _settings.DiskWarnPercent;
        _sqlBuilds.LoadCache();
        EolService.WarnDays = Math.Max(0, _settings.EolWarnDays);
        _eol.LoadCache();

        if (!IsDemo)
        {
            foreach (var s in InventoryStore.Load(out _inventoryStamp)) Servers.Add(s);
            EventService.LoadAll(Servers, _eventConfig);
            WindowsUpdateService.LoadAll(Servers);   // M15-01
            _sqlBuilds.Apply(Servers);
            foreach (var host in ManualServers.Load())
                if (ManualServers.Validate(host, Servers) == null) Servers.Add(ManualServers.Create(host));
            ApplyCatalog(Servers);
            SelectedServer = FirstServer();
            RebuildSoftwareGroups();
        }
        Log.Info($"apps.json: {_catalog.Apps.Count} Zuordnungen");

        StatusText = IsDemo
            ? "Demo-Modus: PC ist nicht in einer Domäne. \"AD laden\" lädt Testdaten."
            : Servers.Count > 0
                ? $"Letzter Stand geladen: {Servers.Count} Server. \"AD laden\" aktualisiert die Liste."
                : "Bereit. \"AD laden\" holt die Serverliste vom Domain Controller.";
        ApplyHistoryReboot();   // pending reboots from the history right after start (review M6-04)
        RefreshKpis();
        RefreshPackages();
        Log.Info($"Start. Demo={IsDemo}, Domäne={domain ?? "-"}, Server aus Cache={Servers.Count}");
    }

    // ---------- Zustand ----------

    private ServerInfo? _selectedServer;
    public ServerInfo? SelectedServer { get => _selectedServer; set { if (Set(ref _selectedServer, value)) { RefreshEventRows(); RefreshUpdateRows(); } } }

    // ---------- Windows Updates tab (M15-02) ----------

    public sealed record UpdateFilterOption(string Key, string Label);
    public List<UpdateFilterOption> UpdateFilterOptions { get; private set; } = new();
    public List<MissingUpdate> UpdateRows { get; private set; } = new();

    private string _updateClassFilter = "";
    /// <summary>Short class name ("Sicherheit", …) or "" for all; kept when switching servers.</summary>
    public string UpdateClassFilter { get => _updateClassFilter; set { if (Set(ref _updateClassFilter, value ?? "")) RefreshUpdateRows(); } }

    public void RefreshUpdateRows()
    {
        var snap = SelectedServer?.WindowsUpdates;
        UpdateFilterOptions = WindowsUpdateService.ClassFilters(snap).Select(f => new UpdateFilterOption(f.Key, f.Label)).ToList();
        UpdateRows = WindowsUpdateService.Filter(snap, _updateClassFilter);
        OnPropertyChanged(nameof(UpdateFilterOptions));
        OnPropertyChanged(nameof(UpdateRows));
        // The chip of a class the server does not have falls back to "Alle" without losing the choice for other servers
        OnPropertyChanged(nameof(UpdateClassFilterShown));
        WatchUpdateSelection(snap);
    }

    // ---------- Windows update install (M15-03) ----------

    private List<MissingUpdate> _watchedUpdates = new();

    /// <summary>Follows the check boxes of the shown server, so "Installieren (N) …" counts along.</summary>
    private void WatchUpdateSelection(UpdateSnapshot? snap)
    {
        foreach (var u in _watchedUpdates) u.PropertyChanged -= OnUpdateSelectionChanged;
        _watchedUpdates = snap?.Updates.ToList() ?? new();
        foreach (var u in _watchedUpdates) u.PropertyChanged += OnUpdateSelectionChanged;
        OnUpdateSelectionChanged(null, null);
    }

    private void OnUpdateSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs? e)
    {
        OnPropertyChanged(nameof(UpdateSelectedCount));
        OnPropertyChanged(nameof(UpdateInstallText));
        OnPropertyChanged(nameof(ShowUpdateInstall));
        OnPropertyChanged(nameof(SelectedIsServer));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Checked and installable updates of the shown server (over all classes, not only the filtered rows).</summary>
    public int UpdateSelectedCount => SelectedServer?.WindowsUpdates?.Updates.Count(u => u.Selected && u.CanInstall) ?? 0;
    public string UpdateInstallText => $"Installieren ({UpdateSelectedCount}) …";
    /// <summary>Install entries in the server menus: hidden for clients (review M15-03).</summary>
    public bool SelectedIsServer => SelectedServer is { IsClient: false };
    /// <summary>Check boxes and the install button only for servers with a result; clients never (M19).</summary>
    public bool ShowUpdateInstall => SelectedServer is { IsClient: false, WindowsUpdates.Updates.Count: > 0 };

    /// <summary>Selected chip: the filter when this server has the class, else "Alle".</summary>
    public string UpdateClassFilterShown
    {
        get => UpdateFilterOptions.Any(o => o.Key == _updateClassFilter) ? _updateClassFilter : "";
        set { if (value != null && value != UpdateClassFilterShown) UpdateClassFilter = value; }
    }

    private SoftwareGroup? _selectedSoftware;
    public SoftwareGroup? SelectedSoftware { get => _selectedSoftware; set => Set(ref _selectedSoftware, value); }

    private string _filterText = "";
    public string FilterText
    {
        get => _filterText;
        set { if (Set(ref _filterText, value)) { ServersView.Refresh(); OnPropertyChanged(nameof(GlobalSearch)); } }
    }

    private ServerFilterMode _serverFilter = ServerFilterMode.All;
    public ServerFilterMode ServerFilter
    {
        get => _serverFilter;
        set { if (Set(ref _serverFilter, value)) ServersView.Refresh(); }
    }

    private string _softwareFilterText = "";
    public string SoftwareFilterText
    {
        get => _softwareFilterText;
        set { if (Set(ref _softwareFilterText, value)) SoftwareView.Refresh(); }
    }

    private bool _onlyOutdatedSoftware;
    public bool OnlyOutdatedSoftware
    {
        get => _onlyOutdatedSoftware;
        set { if (Set(ref _onlyOutdatedSoftware, value)) SoftwareView.Refresh(); }
    }

    private bool _onlyBlockedSoftware;
    /// <summary>Software view filter "Nur unerwünschte" (M6-08).</summary>
    public bool OnlyBlockedSoftware
    {
        get => _onlyBlockedSoftware;
        set { if (Set(ref _onlyBlockedSoftware, value)) SoftwareView.Refresh(); }
    }

    private string _statusText = "";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    private bool _isBusy;
    /// <summary>Für Menüknöpfe: kein Lauf aktiv.</summary>
    public bool IsIdle => !IsBusy;

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(IsIdle));
            if (!value) { RefreshKpis(); OnPropertyChanged(nameof(LastRunText)); }
        }
    }

    // ---------- Navigation und Kennzahlen (M13) ----------

    private string _page = "server";
    /// <summary>server | software | sql | packages</summary>
    public string Page
    {
        get => _page;
        set
        {
            if (!Set(ref _page, value)) return;
            OnPropertyChanged(nameof(IsServerPage));
            OnPropertyChanged(nameof(IsClientPage));
            OnPropertyChanged(nameof(IsServerListPage));
            if (value is "server" or "clients" && _listPage != value)
            {
                // F-12: the list follows the page; keep the selection only when it belongs to the new page
                _listPage = value;
                ServersView.Refresh();
                if (SelectedServer == null || !ServerInfo.ListedOn(value, SelectedServer))
                    SelectedServer = FirstServer();
                OnPropertyChanged(nameof(ServerFilterHint));
            }
            OnPropertyChanged(nameof(IsSoftwarePage));
            OnPropertyChanged(nameof(IsSqlPage));
            OnPropertyChanged(nameof(IsPackagesPage));
            OnPropertyChanged(nameof(IsHistoryPage));
            OnPropertyChanged(nameof(IsWindowsPage));   // M9-11
            OnPropertyChanged(nameof(PageTitle));   // F-19
        }
    }
    /// <summary>F-19: big page title in the Windows 11 page header.</summary>
    public string PageTitle => PageTitleFor(Page);
    public static string PageTitleFor(string page) => page switch
    {
        "clients" => "Clients",
        "software" => "Software",
        "packages" => "Pakete",
        "history" => "Verlauf",
        "windows" => "Wartungsfenster",
        "sql" => "SQL Server",
        _ => "Server",
    };
    public bool IsServerPage { get => Page == "server"; set { if (value) Page = "server"; } }
    public bool IsClientPage { get => Page == "clients"; set { if (value) Page = "clients"; } }   // F-12
    /// <summary>Server or Clients page: both use the same list and detail view.</summary>
    public bool IsServerListPage => Page is "server" or "clients";
    private string _listPage = "server";
    /// <summary>Which kind the list shows ("server" or "clients"); stays when another page is open.</summary>
    public string ListPage => _listPage;
    public string ServerFilterHint => _listPage == "clients" ? "Clients filtern" : "Server filtern";
    public bool IsSoftwarePage { get => Page == "software"; set { if (value) Page = "software"; } }
    public bool IsSqlPage { get => Page == "sql"; set { if (value) Page = "sql"; } }

    /// <summary>Suche in der Titelzeile: filtert Server- und Softwareliste gleichzeitig.</summary>
    public string GlobalSearch
    {
        get => FilterText;
        set
        {
            FilterText = value;
            SoftwareFilterText = value;
            OnPropertyChanged();
        }
    }

    public string KpiServers { get; private set; } = "0";
    public string KpiServersSub { get; private set; } = "";
    public string KpiOutdated { get; private set; } = "0";
    public string KpiOutdatedSub { get; private set; } = "";
    public string KpiOffline { get; private set; } = "0";
    public string KpiOfflineSub { get; private set; } = "";
    public string KpiPatch { get; private set; } = "0";
    public string KpiPatchSub { get; private set; } = "";
    public string NavServers { get; private set; } = "";
    public string NavClients { get; private set; } = "";
    public bool HasClients { get; private set; }
    public string NavSoftware { get; private set; } = "";
    public string NavSql { get; private set; } = "";
    public string NavMapping { get; private set; } = "";

    private void RefreshKpis()
    {
        var all = Servers.ToList();
        var winrm = all.Count(s => s.Status == ServerStatus.WinRm);
        var rpc = all.Count(s => s.Status == ServerStatus.RpcSmb);
        var off = all.Count(s => s.Status is ServerStatus.Offline or ServerStatus.Limited);
        var outdated = all.Sum(s => s.OutdatedCount);
        var outdatedServers = all.Count(s => s.OutdatedCount > 0);
        var patch = all.Count(s => s.PatchCritical);
        var reboot = all.Count(s => s.RebootPending);
        var eolSw = all.Sum(s => s.EolCount);
        var blocked = all.Sum(s => s.BlockedCount);
        var eolOs = all.Count(s => s.OsEolReached);
        var unmapped = all.SelectMany(s => s.Software).Where(x => x.Category == SoftwareCategory.Unmapped)
            .Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        KpiServers = all.Count.ToString();
        KpiServersSub = all.Count == 0 ? "\"AD laden\" holt die Liste" : (all.Count(s => s.IsClient) is int cl and > 0 ? $"davon {cl} Clients · " : "")   // M19
                        + $"{winrm} per WinRM erreichbar";
        KpiOutdated = outdated.ToString();
        KpiOutdatedSub = $"auf {outdatedServers} Servern" + (eolSw + eolOs > 0 ? $" · {eolSw + eolOs} ohne Support" : "")
                         + (blocked > 0 ? $" · {blocked} unerwünscht" : "");   // M6-08
        KpiOffline = off.ToString();
        KpiOfflineSub = rpc > 0 ? $"{rpc} nur RPC/SMB" : "alle anderen erreichbar";
        // M15-02: the fourth card counts missing security updates; the old patch age stays in the sub line
        var (secMissing, secDevices, searched) = WindowsUpdateService.Kpi(all.Select(s => s.WindowsUpdates));
        KpiPatch = searched == 0 ? "–" : secMissing.ToString();
        KpiPatchSub = (searched == 0 ? (all.Any(s => s.WindowsUpdates != null) ? "Suche fehlgeschlagen, keine Daten" : "noch nicht gesucht (Daten holen ▾)")
                                     : $"auf {secDevices} Geräten")
                      + (patch > 0 ? $" · {patch}× Patchstand > {ServerInfo.PatchCriticalDays} Tage" : "")
                      + (reboot > 0 ? $" · {reboot}× Neustart offen" : "");
        var clients = all.Count(s => s.IsClient);
        NavServers = all.Count - clients > 0 ? (all.Count - clients).ToString() : "";
        NavClients = clients > 0 ? clients.ToString() : "";
        HasClients = clients > 0;
        // Last client gone while the Clients page is open: back to the servers
        if (!HasClients && Page == "clients") Page = "server";
        NavSoftware = SoftwareGroups.Count > 0 ? SoftwareGroups.Count.ToString() : "";
        NavSql = SqlRows.Count > 0 ? SqlRows.Count.ToString() : "";
        NavMapping = unmapped > 0 ? $"{unmapped} offen" : "";
        UpdatePackageCounts();
        foreach (var p in new[] { nameof(KpiServers), nameof(KpiServersSub), nameof(KpiOutdated), nameof(KpiOutdatedSub),
                     nameof(KpiOffline), nameof(KpiOfflineSub), nameof(KpiPatch), nameof(KpiPatchSub),
                     nameof(NavServers), nameof(NavClients), nameof(HasClients), nameof(NavSoftware), nameof(NavSql), nameof(NavMapping) })
            OnPropertyChanged(p);
    }

    private int _progressValue, _progressMax = 1;
    public int ProgressValue { get => _progressValue; set => Set(ref _progressValue, value); }
    public int ProgressMax { get => _progressMax; set => Set(ref _progressMax, value); }

    public bool CanCancel => _cts != null && !_cts.IsCancellationRequested;

    public string IdentityText => _cred == null
        ? $"Als: {Environment.UserDomainName}\\{Environment.UserName}"
        : $"Als: {_cred.UserName}";

    public bool HasAlternateCredential => _cred != null;

    private ServerInfo? FirstServer() => Servers.Where(s => ServerInfo.ListedOn(_listPage, s))
        .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault();

    private bool FilterServer(object o)
    {
        if (o is not ServerInfo s) return false;
        if (!ServerInfo.ListedOn(ListPage, s)) return false;   // F-12: separate Server and Clients pages
        var modeOk = ServerFilter switch
        {
            ServerFilterMode.Outdated => s.OutdatedCount > 0,
            ServerFilterMode.Errors => !string.IsNullOrEmpty(s.ScanError),
            ServerFilterMode.Unreachable => s.Status is ServerStatus.Offline or ServerStatus.Limited,
            ServerFilterMode.Manual => s.IsManual,
            ServerFilterMode.PatchCritical => s.PatchCritical,
            ServerFilterMode.SecurityUpdates => s.MissingSecurity > 0,
            ServerFilterMode.RebootPending => s.RebootPending,
            ServerFilterMode.LowDisk => s.LowDisk,
            ServerFilterMode.SqlOutdated => s.SqlOutdated,
            ServerFilterMode.Blocked => s.BlockedCount > 0,
            _ => true,
        };
        if (!modeOk) return false;
        if (string.IsNullOrWhiteSpace(FilterText)) return true;
        var f = FilterText.Trim();
        return s.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
               || s.HostName.Contains(f, StringComparison.OrdinalIgnoreCase)
               || (s.OperatingSystem?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
               || (s.Container?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false)
               || s.Software.Any(x => x.Name.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    private bool FilterSoftware(object o)
    {
        if (o is not SoftwareGroup g) return false;
        if (OnlyOutdatedSoftware && g.Outdated == 0) return false;
        if (OnlyBlockedSoftware && g.Blocked == 0) return false;
        if (string.IsNullOrWhiteSpace(SoftwareFilterText)) return true;
        var f = SoftwareFilterText.Trim();
        return g.Name.Contains(f, StringComparison.OrdinalIgnoreCase)
               || (g.Publisher?.Contains(f, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private void RebuildSoftwareGroups()
    {
        var selectedName = SelectedSoftware?.Name;
        SoftwareGroups.Clear();
        foreach (var g in SoftwareGroup.Build(Servers)) SoftwareGroups.Add(g);
        SelectedSoftware = SoftwareGroups.FirstOrDefault(g => string.Equals(g.Name, selectedName, StringComparison.OrdinalIgnoreCase));

        SqlRows.Clear();
        foreach (var s in Servers.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            foreach (var i in s.SqlInstances.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                SqlRows.Add(new SqlRow(s, i));
        RefreshKpis();
    }

    /// <summary>Katalog (apps.json, Evergreen-Cache) und Supportende auf die Software übertragen. Im Demo-Modus nur Supportende.</summary>
    private void ApplyCatalog(IEnumerable<ServerInfo> servers)
    {
        var list = servers as IList<ServerInfo> ?? servers.ToList();
        if (!IsDemo) UpdateMatcher.Apply(list, _catalog, _latest);
        _eol.Apply(list, _catalog);
        // Unwanted software (M6-08); the demo brings two example rules, the shipped list stays empty
        if (IsDemo && _catalog.Blocked.Count == 0) _catalog.Blocked = AppCatalog.CompileBlocked(DemoData.BlockedRules());
        _catalog.ApplyBlocked(list);
        ApplyPilot(list);   // M6-09
    }

    /// <summary>M6-04: installs with 3010/1641 after the last boot count as "Neustart ausstehend" (display only).</summary>
    private void ApplyHistoryReboot()
    {
        if (IsDemo) return;
        // All records: a pending reboot must not drop out because other servers got newer entries (review M6-04)
        var history = RebootFromHistory.IndexByServer(InstallHistory.LoadLast(int.MaxValue));
        foreach (var s in Servers)
            s.SetHistoryReboot(RebootFromHistory.Text(RebootFromHistory.Pending(history[s.Name], s.Name, s.SysInfo?.LastBoot)));
    }

    private void RefreshViews()
    {
        ApplyHistoryReboot();
        ServersView.Refresh();
        RebuildSoftwareGroups();
        RefreshPackages();
    }

    /// <returns>false when the inventory could not be written (callers that audit a change need the real outcome).</returns>
    private async Task<bool> SaveAsync()
    {
        if (IsDemo) return true;
        InventoryStore.FileDto? snapshot = null;
        InventoryStore.ConflictException conflict;
        try
        {
            snapshot = InventoryStore.Capture(Servers);
            var expected = _inventoryStamp;
            _inventoryStamp = await Task.Run(() => InventoryStore.Save(snapshot, expected));
            return true;
        }
        catch (InventoryStore.ConflictException ex) { conflict = ex; }
        catch (Exception ex)
        {
            ReportInventorySaveFailure(ex);
            return false;
        }

        if (!ConfirmInventoryOverwrite())
        {
            ReportInventorySaveFailure(conflict);
            return false;
        }
        // Save against the stamp seen at the conflict: a writer after the question is not overwritten (review F-20)
        var seen = conflict.Actual;
        try
        {
            _inventoryStamp = await Task.Run(() => InventoryStore.Save(snapshot!, seen));
            AuditLog.Write("inventory-conflict", null, null, "überschrieben", null);
            return true;
        }
        catch (Exception ex)
        {
            AuditLog.Write("inventory-conflict", null, null, "Fehler", ex.Message);
            ReportInventorySaveFailure(ex);
            return false;
        }
    }

    /// <summary>Set once the user kept the other run's inventory: later saves fail quietly until a restart loads it.</summary>
    private bool _inventoryConflictDeclined;

    /// <summary>
    /// F-20: another run (maintenance window, command line, second window) wrote the inventory after this window loaded it.
    /// Ask once; headless runs answer No, so a scheduled run never overwrites newer data. The caller audits the outcome.
    /// </summary>
    private bool ConfirmInventoryOverwrite()
    {
        if (_inventoryConflictDeclined) return false;
        var yes = Dialog.Ask(
            "Das Inventar wurde seit dem Start von einem anderen Lauf geändert (z. B. Wartungsfenster oder geplanter Scan)." +
            $"{Environment.NewLine}{Environment.NewLine}Überschreiben speichert den Stand dieses Fensters. " +
            "Behalten lässt die Datei unverändert; dieses Fenster speichert dann nicht mehr, bis das Tool neu gestartet ist.",
            "Inventar geändert", "Überschreiben", "Behalten", DialogTone.Warn);
        if (!yes)
        {
            _inventoryConflictDeclined = true;
            AuditLog.Write("inventory-conflict", null, null, "behalten", null);
        }
        return yes;
    }

    /// <summary>
    /// Manual server list (review F-20): settle a conflict before the list file is written, so both files are written
    /// against the same known inventory state. Returns the stamp to save against, or throws when the user keeps the file.
    /// </summary>
    private InventoryStore.FileStamp? InventoryStampForWrite()
    {
        var current = InventoryStore.CurrentStamp();
        if (current == _inventoryStamp) return _inventoryStamp;
        if (!ConfirmInventoryOverwrite())
            throw new InventoryStore.ConflictException("Das Inventar wurde inzwischen von einem anderen Lauf geändert.", current);
        return current;
    }

    private void ReportInventorySaveFailure(Exception ex)
    {
        Log.Error("Inventar speichern fehlgeschlagen", ex);
        _inventorySaveFailed = true;
        StatusText = ex is InventoryStore.ConflictException
            ? "Inventar nicht gespeichert: ein anderer Lauf hat es geändert. Tool neu starten, um den neuen Stand zu laden."
            : $"Speichern fehlgeschlagen: {ex.Message}";
    }

    // ---------- Ereignisprotokolle (M18) ----------

    public static IReadOnlyList<string> EventLevelFilters { get; } = new[] { "Alle Stufen", "Kritisch und Fehler", "Warnungen", "Sicherheit" };

    private string _eventLevelFilter = "Alle Stufen";
    public string EventLevelFilter { get => _eventLevelFilter; set { if (Set(ref _eventLevelFilter, value)) RefreshEventRows(); } }

    private string _eventSearch = "";
    public string EventSearch { get => _eventSearch; set { if (Set(ref _eventSearch, value)) RefreshEventRows(); } }

    private bool _showIgnoredEvents;
    public bool ShowIgnoredEvents { get => _showIgnoredEvents; set { if (Set(ref _showIgnoredEvents, value)) RefreshEventRows(); } }

    private EventGroup? _selectedEvent;
    public EventGroup? SelectedEvent { get => _selectedEvent; set => Set(ref _selectedEvent, value); }

    /// <summary>Gruppen des gewählten Servers nach Filter: kritisch, Fehler, Sicherheit, Warnung; dann Anzahl.</summary>
    public IReadOnlyList<EventGroup> EventRows { get; private set; } = Array.Empty<EventGroup>();

    // neue Liste, damit die Übersicht nach "Ausblenden" neu zeichnet (Text ändert sich ohne eigenes PropertyChanged)
    public IReadOnlyList<EventLogSummary> EventLogs => SelectedServer?.Events?.Logs.ToList() ?? (IReadOnlyList<EventLogSummary>)Array.Empty<EventLogSummary>();

    private static int Severity(int level) => level switch { 1 => 0, 2 => 1, 0 => 2, 3 => 3, _ => 4 };

    private void RefreshEventRows()
    {
        IEnumerable<EventGroup> rows = SelectedServer?.Events?.Groups ?? new List<EventGroup>();
        if (!ShowIgnoredEvents) rows = rows.Where(g => !g.Ignored);
        rows = EventLevelFilter switch
        {
            "Kritisch und Fehler" => rows.Where(g => g.Level is 1 or 2),
            "Warnungen" => rows.Where(g => g.Level == 3),
            "Sicherheit" => rows.Where(g => g.Level == 0),
            _ => rows,
        };
        var q = EventSearch.Trim();
        if (q.Length > 0)
            rows = rows.Where(g => g.Provider.Contains(q, StringComparison.OrdinalIgnoreCase) || g.Log.Contains(q, StringComparison.OrdinalIgnoreCase)
                                   || g.Id.ToString() == q || (g.Message?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
        EventRows = rows.OrderBy(g => Severity(g.Level)).ThenByDescending(g => g.Count).ThenByDescending(g => g.Last).ToList();
        OnPropertyChanged(nameof(EventRows));
        OnPropertyChanged(nameof(EventLogs));
    }

    /// <summary>Liest die Ereignisprotokolle (prüft vorher bei Bedarf die Erreichbarkeit).</summary>
    private async Task ReadEventsAsync(IReadOnlyList<ServerInfo> targets)
    {
        IsBusy = true;
        var ct = BeginCancelable();
        List<ServerInfo> readable = new();
        try
        {
            _eventConfig = EventLogConfig.Load();
            await CheckReachabilityAsync(targets.Where(s => s.Status == ServerStatus.Unknown).ToList(), ct);
            readable = targets.Where(s => s.Status is ServerStatus.WinRm or ServerStatus.RpcSmb || LocalHost.IsLocal(s.HostName)).ToList();
            var skipped = targets.Count - readable.Count;
            int ok = 0, failed = 0, done = 0;
            foreach (var s in readable) s.IsReadingEvents = true;
            ProgressMax = Math.Max(1, readable.Count);
            ProgressValue = 0;
            StatusText = $"Lese Ereignisprotokolle ({_settings.EventDays} Tage) …";

            Task pendingSave = Task.CompletedTask;
            var progress = new Progress<(ServerInfo Server, EventSnapshot Result)>(r =>
            {
                var (srv, snap) = r;
                srv.IsReadingEvents = false;
                // Fehler ohne Daten: alten Stand behalten (auch über mehrere Fehlversuche), Fehler aber zeigen
                if (snap.Error != null && srv.Events is { } prev && (prev.Logs.Count > 0 || prev.Groups.Count > 0))
                {
                    snap.Logs = prev.Logs;
                    snap.Groups = prev.Groups;
                    snap.Days = prev.Days;
                    snap.DataFrom = prev.Error == null ? prev.Collected : prev.DataFrom;
                }
                EventService.ApplyIgnore(snap, _eventConfig);
                srv.Events = snap;
                if (!IsDemo)
                    pendingSave = pendingSave.ContinueWith(_ => EventService.Save(srv, snap),
                        CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                if (snap.Error == null) ok++; else failed++;
                ProgressValue = ++done;
                StatusText = $"Lese Ereignisprotokolle … {done}/{readable.Count}";
                if (srv == SelectedServer) RefreshEventRows();
            });

            var reported = IsDemo
                ? await DemoData.SimulateEventsAsync(readable, _settings.EventDays, progress, ct)
                : await EventService.CollectAsync(readable, _settings, _cred, _eventConfig, progress, ct);
            while (done < reported) await Task.Delay(20);
            await pendingSave;

            // Konfiguration wurde neu geladen: Rauschfilter auf alle Server anwenden, nicht nur auf die gelesenen
            foreach (var s in Servers.Where(s => s.Events != null))
            {
                EventService.ApplyIgnore(s.Events!, _eventConfig);
                s.RefreshEvents();
            }
            var crit = readable.Sum(s => s.EventCritical);
            StatusText = (ct.IsCancellationRequested ? "Ereignisse abgebrochen · " : $"Ereignisse {DateTime.Now:HH:mm} · ") +
                         $"{ok} ok · {failed} Fehler · {skipped} nicht erreichbar · {crit} kritische Einträge";
            Log.Info(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Ereignisse abgebrochen (während der Erreichbarkeitsprüfung).";
        }
        finally
        {
            foreach (var s in readable) s.IsReadingEvents = false;
            RefreshEventRows();
            ServersView.Refresh();
            EndCancelable();
            IsBusy = false;
        }
    }

    /// <summary>
    /// M15-01: searches missing Windows updates (WinRM or this PC; read-only). Clients are searched too (shown only, M19).
    /// A failed search keeps the previous list and shows the error.
    /// </summary>
    private async Task SearchUpdatesAsync(IReadOnlyList<ServerInfo> targets)
    {
        IsBusy = true;
        var ct = BeginCancelable();
        List<ServerInfo> searchable = new();
        try
        {
            await CheckReachabilityAsync(targets.Where(s => s.Status == ServerStatus.Unknown).ToList(), ct);
            searchable = targets.Where(s => s.Status == ServerStatus.WinRm || LocalHost.IsLocal(s.HostName)).ToList();
            var skipped = targets.Count - searchable.Count;
            int ok = 0, failed = 0, done = 0;
            foreach (var s in searchable) s.IsSearchingUpdates = true;
            ProgressMax = Math.Max(1, searchable.Count);
            ProgressValue = 0;
            StatusText = "Suche fehlende Windows Updates (kann einige Minuten dauern) …";

            Task pendingSave = Task.CompletedTask;
            var progress = new Progress<(ServerInfo Server, UpdateSnapshot Result)>(r =>
            {
                var (srv, snap) = r;
                srv.IsSearchingUpdates = false;
                // Keep the last good state on error, also "keine fehlenden Updates" (self-review M15-01)
                if (snap.Error != null && srv.WindowsUpdates is { HasData: true } prev)
                {
                    snap.Updates = prev.Updates;
                    snap.Source ??= prev.Source;
                    snap.WsusServer ??= prev.WsusServer;
                    snap.DataFrom = prev.Error == null ? prev.Collected : prev.DataFrom;
                }
                srv.WindowsUpdates = snap;
                if (srv == SelectedServer) RefreshUpdateRows();
                if (snap.Error == null) ok++; else failed++;
                pendingSave = pendingSave.ContinueWith(_ =>
                {
                    if (!IsDemo) WindowsUpdateService.Save(srv, snap);
                    AuditLog.Write("updates-search", srv.Name, null, snap.Error == null ? "ok" : "Fehler", WindowsUpdateService.Summary(snap));
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                ProgressValue = ++done;
                StatusText = $"Suche Windows Updates … {done}/{searchable.Count}";
            });

            var reported = IsDemo
                ? await DemoData.SimulateUpdatesAsync(searchable, progress, ct)
                : await WindowsUpdateService.SearchAsync(searchable, _settings, _cred, progress, ct);
            while (done < reported) await Task.Delay(20);
            await pendingSave;

            var missing = searchable.Sum(s => s.WindowsUpdates?.Updates.Count ?? 0);
            var security = searchable.Sum(s => s.WindowsUpdates?.SecurityCount ?? 0);
            StatusText = (ct.IsCancellationRequested ? "Windows-Update-Suche abgebrochen · " : $"Windows Updates {DateTime.Now:HH:mm} · ") +
                         $"{ok} ok · {failed} Fehler · {skipped} nicht per WinRM erreichbar · {missing} fehlend, davon {security} Sicherheit";
            Log.Info(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Windows-Update-Suche abgebrochen (während der Erreichbarkeitsprüfung).";
        }
        finally
        {
            foreach (var s in searchable) s.IsSearchingUpdates = false;
            RefreshUpdateRows();
            RefreshKpis();
            ServersView.Refresh();
            EndCancelable();
            IsBusy = false;
        }
    }

    /// <summary>History entry for M15-03; demo runs change nothing and stay out of the history (review M15-03).</summary>
    private void AuditUpdates(string action, string? server, string? target, string result, string? detail = null)
    {
        if (!IsDemo) AuditLog.Write(action, server, target, result, detail);
    }

    private static List<MissingUpdate> SecurityUpdates(ServerInfo s) =>
        s.WindowsUpdates?.Updates.Where(u => u.IsSecurity && u.CanInstall).ToList() ?? new();

    private static string UpdatesText(int n) => n == 1 ? "1 Update" : $"{n} Updates";

    private static string KbList(IEnumerable<MissingUpdate> ups, int max = 4)
    {
        var kbs = ups.Select(u => u.Kb.Length > 0 ? u.Kb : u.Title).ToList();
        return string.Join(", ", kbs.Take(max)) + (kbs.Count > max ? $" +{kbs.Count - max}" : "");
    }

    /// <summary>
    /// M15-03: pre-check, confirmation (default "Abbrechen"), install via a one-time SYSTEM task per server, audit,
    /// rescan, grouped result. Never reboots; cancel only stops servers that have not started.
    /// </summary>
    private async Task InstallWindowsUpdatesAsync(IReadOnlyList<(ServerInfo Server, List<MissingUpdate> Updates)> request)
    {
        var req = request.Where(r => r.Updates.Count > 0).ToList();
        if (req.Count == 0) return;
        var started = DateTime.Now;
        var results = new List<UpdateInstallResult>();
        var run = new List<UpdateInstallJob>();
        IsBusy = true;
        var ct = BeginCancelable();
        try
        {
            await CheckReachabilityAsync(req.Select(r => r.Server).Where(s => s.Status == ServerStatus.Unknown).ToList(), ct);
            StatusText = "Prüfe Server vor der Update-Installation …";
            var opt = new PreInstallOptions { MinFreeBytes = (long)(Math.Max(0, _settings.MinFreeGb) * 1073741824) };
            var jobs = new List<UpdateInstallJob>();
            var rebootJobs = new List<(UpdateInstallJob Job, string Reason)>();
            var skipped = new List<(ServerInfo Server, int Count, string Reason)>();
            foreach (var (srv, ups) in req)
            {
                ct.ThrowIfCancellationRequested();
                var list = ups.Where(u => u.CanInstall).ToList();
                var why = UpdateInstallService.TargetSkipReason(srv, IsDemo, LocalHost.IsElevated);
                if (why == null && list.Count == 0) why = "keine installierbaren Updates (Update-ID fehlt, erneut suchen)";
                if (why != null) { skipped.Add((srv, ups.Count, why)); continue; }
                var facts = IsDemo ? DemoData.PreInstallFacts(srv)
                    : await PreInstallCheck.CollectAsync(srv, Array.Empty<string>(), _settings, _cred, ct);
                var d = UpdateInstallService.Precheck(facts, UpdateInstallService.TotalSize(list), opt);
                var job = new UpdateInstallJob(srv, list);
                if (d.Install) jobs.Add(job);
                else if (d.RebootOnly) rebootJobs.Add((job, d.Reason ?? "Neustart ausstehend"));
                else skipped.Add((srv, list.Count, d.Reason ?? "Prüfung fehlgeschlagen"));
            }

            string Item(UpdateInstallJob j) =>
                $"{j.Server.Name} · {UpdatesText(j.Updates.Count)} ({KbList(j.Updates)})" + (j.Updates.Any(u => u.RebootRequired) ? " · Neustart möglich" : "");
            var lines = jobs.Select(j => new ResultLine(DialogTone.Info, "Wird installiert", Item(j)))
                .Concat(rebootJobs.Select(r => new ResultLine(DialogTone.Warn, r.Reason + " – nur mit Häkchen unten", Item(r.Job))))
                .Concat(skipped.Select(s => new ResultLine(DialogTone.Neutral, s.Reason, $"{s.Server.Name} · {UpdatesText(s.Count)}")))
                .ToList();
            foreach (var s in skipped) AuditUpdates("updates-install-skip", s.Server.Name, null, "übersprungen", s.Reason);

            if (jobs.Count == 0 && rebootJobs.Count == 0)
            {
                Dialog.Show(new DialogContent
                {
                    Title = "Keine Windows Updates installierbar",
                    Tone = DialogTone.Warn,
                    Groups = ResultGroups.Group(lines),
                });
                StatusText = "Windows Updates: nichts zu installieren.";
                return;
            }

            var all = jobs.Concat(rebootJobs.Select(r => r.Job)).ToList();
            var total = all.Sum(j => j.Updates.Count);
            var size = WindowsUpdateService.SizeText(all.Sum(j => UpdateInstallService.TotalSize(j.Updates)));
            var confirm = new DialogContent
            {
                Title = "Windows Updates installieren?",
                Subtitle = $"{all.Count} Server · {UpdatesText(total)}" + (size.Length > 0 ? $" · {size} Download" : ""),
                Tone = DialogTone.Question,
                Text = "Die Updates werden auf dem Server über eine einmalige geplante Aufgabe (SYSTEM) geladen und installiert. " +
                       "Das Tool startet keinen Neustart. Eine laufende Installation wird nicht abgebrochen.",
                Groups = ResultGroups.Group(lines),
                Option = rebootJobs.Count > 0 ? "Trotz ausstehendem Neustart installieren" : null,
                Yes = "Installieren",
            };
            if (!Dialog.Show(confirm))
            {
                StatusText = "Windows-Update-Installation abgebrochen.";
                return;
            }
            run = jobs.ToList();
            if (confirm.OptionChecked)
            {
                run.AddRange(rebootJobs.Select(r => r.Job));
                AuditUpdates("updates-install-reboot-override", null, string.Join(", ", rebootJobs.Select(r => r.Job.Server.Name)), "trotz Neustart");
            }
            else
                foreach (var r in rebootJobs) AuditUpdates("updates-install-skip", r.Job.Server.Name, KbList(r.Job.Updates, 50), "übersprungen", r.Reason);
            if (run.Count == 0)
            {
                StatusText = "Windows Updates: nichts installiert (alle Server mit ausstehendem Neustart).";
                return;
            }
            foreach (var j in run) AuditUpdates("updates-install-approved", j.Server.Name, KbList(j.Updates, 50), "bestätigt");

            ProgressMax = run.Count;
            ProgressValue = 0;
            StatusText = $"Installiere Windows Updates auf {run.Count} Server{(run.Count == 1 ? "" : "n")} … (kann lange dauern, kein Neustart)";
            var progress = new Progress<UpdateInstallResult>(r =>
            {
                results.Add(r);
                ProgressValue = results.Count;
                StatusText = $"Windows Updates installieren … {results.Count}/{run.Count}";
                var detail = r.Error ?? string.Join("; ", r.Items.Select(i => $"{(i.Kb.Length > 0 ? i.Kb : i.Id)}: {i.Outcome}{(i.Detail != null ? " " + i.Detail : "")}"));
                AuditUpdates("updates-install", r.Server.Name, KbList(r.Items.Select(i => new MissingUpdate { Kb = i.Kb, Title = i.Title }), 50),
                    r.NotStarted ? "nicht ausgeführt" : r.Pending ? "offen" : r.Error != null ? "Fehler" : $"{r.InstalledCount}/{r.Items.Count} installiert" + (r.RebootRequired ? ", Neustart nötig" : ""),
                    (r.RunId != null ? $"Lauf {r.RunId} · " : "") + detail);
                if (!IsDemo)
                {
                    // This run is in the history now; its result file on the server is not reported again
                    if (r.RunId != null && !r.Pending) UpdateInstallService.MarkLateSeen(r.RunId);
                    // Runs the server still keeps: written once, retried while the history lacks them (re-review M15-03)
                    foreach (var late in r.Late.Where(l => !UpdateInstallService.IsLateSeen(l.Run)))
                    {
                        AuditUpdates("updates-install-late", r.Server.Name, $"Lauf {late.Run}", "nachgetragen", late.Text);
                        UpdateInstallService.MarkLateSeen(late.Run);
                        r.LateShown.Add(late.Text);
                    }
                }
            });
            if (IsDemo) await DemoData.SimulateUpdateInstallAsync(run, progress, ct);
            else await UpdateInstallService.InstallAsync(run, _settings, _cred, progress, ct);
            while (results.Count < run.Count) await Task.Delay(20);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Windows-Update-Installation abgebrochen (vor dem Start).";
        }
        finally
        {
            EndCancelable();
            IsBusy = false;
        }
        if (results.Count == 0) return;

        // Rescan the servers that ran, so the tab shows what is still missing (M15-03)
        var ran = results.Where(r => !r.NotStarted).Select(r => r.Server).Distinct().ToList();
        if (ran.Count > 0) await SearchUpdatesAsync(ran);

        var count = results.Sum(r => r.Items.Count);
        var installed = results.Sum(r => r.InstalledCount);
        var failed = results.Sum(r => r.Items.Count(i => i.Outcome == UpdateOutcome.Failed));
        var late = results.SelectMany(r => r.LateShown.Select(l => $"{r.Server.Name} · {l}")).ToList();
        var rebootServers = results.Where(r => r.RebootRequired || r.Items.Any(i => i.Outcome == UpdateOutcome.InstalledReboot)).Select(r => r.Server).Distinct().ToList();
        var reboot = rebootServers.Select(s => s.Name).ToList();
        // M15-04: the confirmed WU result shows "Neustart ausstehend" and the reboot button at once (review M15-04)
        foreach (var s in rebootServers.Where(s => s.SysInfo != null))
        {
            s.SysInfo!.RebootReasons ??= new();
            if (!s.SysInfo.RebootReasons.Contains("Windows Update")) s.SysInfo.RebootReasons.Add("Windows Update");
            s.RefreshSysInfo();
        }
        var minutes = (DateTime.Now - started).TotalMinutes;
        var notes = new List<(string, DialogTone)>();
        if (reboot.Count > 0) notes.Add(($"Neustart nötig auf: {string.Join(", ", reboot)}. Das Tool startet keinen Neustart.", DialogTone.Warn));
        if (results.Any(r => r.NotStarted)) notes.Add(("Nicht gestartete Server wurden nicht verändert.", DialogTone.Neutral));
        if (results.Any(r => r.Pending))
            notes.Add(("„Ergebnis offen“: der Server hat das Ende nicht bestätigt. Die Neusuche zeigt, was noch fehlt; das Ergebnis wird beim nächsten Lauf auf diesem Server im Verlauf nachgetragen.", DialogTone.Warn));
        else if (results.Any(r => r.Items.Any(i => i.Outcome == UpdateOutcome.Unknown)))
            notes.Add(("„Ergebnis offen“: Windows meldet „mit Fehlern beendet“. Die Neusuche zeigt, ob das Update noch fehlt.", DialogTone.Warn));
        foreach (var l in late) notes.Add(("Nachgetragen aus einem früheren Lauf: " + l, DialogTone.Neutral));
        StatusText = $"Windows Updates {DateTime.Now:HH:mm} · {installed} von {count} installiert · {failed} Fehler" + (reboot.Count > 0 ? $" · Neustart nötig: {reboot.Count}" : "");
        Log.Info(StatusText);
        Dialog.Show(new DialogContent
        {
            Title = $"Windows Updates: {installed} von {count} installiert",
            Subtitle = $"{results.Select(r => r.Server.Name).Distinct().Count()} Server · Dauer {(minutes < 1 ? "unter 1 min" : $"{Math.Round(minutes)} min")}" +
                       (ran.Count > 0 ? " · danach neu gesucht" : ""),
            Tone = ResultGroups.Overall(failed, count - installed - failed),
            Groups = ResultGroups.Group(UpdateInstallService.ResultLines(results)),
            Notes = notes,
            LogPath = Log.TodayFile,
        });
    }

    /// <summary>Quelle + ID des gewählten Eintrags künftig ausblenden (config/eventlogs.local.json).</summary>
    private Task HideSelectedEventAsync()
    {
        if (SelectedEvent is not { } g) return Task.CompletedTask;
        var hide = Dialog.Ask(
            $"Ereignis {g.Id} der Quelle \"{g.Provider}\" auf allen Servern ausblenden?{Environment.NewLine}{Environment.NewLine}" +
            "Die Regel steht danach in config\\eventlogs.local.json und kann dort wieder entfernt werden.",
            "Ereignis ausblenden", "Ausblenden");
        if (!hide) return Task.CompletedTask;
        EventLogConfig.AddLocalIgnore(new EventIgnore { Provider = g.Provider, Id = g.Id, Note = $"ausgeblendet {DateTime.Now:dd.MM.yyyy} von {Environment.UserName}" });
        AuditLog.Write("event-ignore", null, $"{g.Provider} {g.Id}", "gespeichert", @"config\eventlogs.local.json");
        _eventConfig = EventLogConfig.Load();
        foreach (var s in Servers.Where(s => s.Events != null))
        {
            EventService.ApplyIgnore(s.Events!, _eventConfig);
            s.RefreshEvents();
        }
        RefreshEventRows();
        ServersView.Refresh();
        StatusText = $"Ausgeblendet: {g.Provider} {g.Id}";
        return Task.CompletedTask;
    }

    // ---------- Abbrechen ----------

    private CancellationToken BeginCancelable()
    {
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        OnPropertyChanged(nameof(CanCancel));
        return _cts.Token;
    }

    private void EndCancelable()
    {
        _cts?.Dispose();
        _cts = null;
        OnPropertyChanged(nameof(CanCancel));
    }

    private Task CancelAsync()
    {
        _cts?.Cancel();
        _cancelRequested = true;
        StatusText = "Abbruch angefordert … laufende Schritte werden noch beendet.";
        OnPropertyChanged(nameof(CanCancel));
        Log.Info("Abbruch durch Benutzer");
        return Task.CompletedTask;
    }

    // ---------- Bedienung: Menüs, Eckdaten, Reiter ----------

    private bool _cancelRequested;

    /// <summary>Loads AD, scans inventory and reads events in order. Cancellation or an inventory save error stops the sequence.</summary>
    private async Task RunAllAsync()
    {
        _cancelRequested = false;
        _inventorySaveFailed = false;
        await LoadAdAsync();
        if (_cancelRequested || _inventorySaveFailed || Servers.Count == 0) return;
        await ScanAsync(Servers.ToList(), recheckAll: true);
        if (_cancelRequested || _inventorySaveFailed) return;
        await ReadEventsAsync(Servers.ToList());
    }

    private Task ServerReportAsync()
    {
        if (SelectedServer is not { } srv) return Task.CompletedTask;
        var path = ReportService.Write(new[] { srv }, $"{DomainText} · {srv.Name}", _settings.ReportEventMessages);
        StatusText = $"Report {srv.Name}: {path}";
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("Report öffnen fehlgeschlagen", ex);
        }
        return Task.CompletedTask;
    }

    private Task Copy(string? text, string what)
    {
        if (string.IsNullOrEmpty(text)) return Task.CompletedTask;
        try
        {
            Clipboard.SetText(text);
            StatusText = $"{what} in die Zwischenablage kopiert.";
        }
        catch (Exception ex)
        {
            // Zwischenablage kann kurz von einem anderen Programm belegt sein
            StatusText = $"{what} nicht kopiert: {ex.Message}";
        }
        return Task.CompletedTask;
    }

    /// <summary>Kurze Serverdoku als Text (für Tickets, Wiki).</summary>
    public static string SysDocText(ServerInfo s)
    {
        var si = s.SysInfo;
        var sb = new System.Text.StringBuilder();
        void L(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) sb.AppendLine($"{k,-20}{v}"); }
        sb.AppendLine(s.Name);
        L("Hostname", s.HostName);
        L("OU", s.Container);
        L("Betriebssystem", si?.OsCaption ?? s.OperatingSystem);
        L("Version / Build", si == null ? s.OsVersion : $"{si.OsDisplayVersion} {si.OsBuildText}".Trim());
        L("OS-Support", s.OsSupportText);
        if (si != null)
        {
            L("Plattform", si.PlatformText);
            L("Hersteller / Modell", si.Manufacturer == null ? null : $"{si.Manufacturer} {si.Model}");
            L("CPU", si.CpuName == null ? null : si.CpuText);
            L("RAM", si.RamBytes == null ? null : si.RamText);
            foreach (var d in si.Disks ?? new()) L($"Laufwerk {d.Drive}", $"{d.SizeText}, frei {d.FreeText}");
            L("Letzter Start", si.LastBoot?.ToString("dd.MM.yyyy HH:mm"));
            L("Rollen", si.Features is { Count: > 0 } f ? string.Join(", ", f.Where(x => x.Type == "Role").Select(x => x.DisplayName ?? x.Name)) : null);
            foreach (var i in si.SqlInstances ?? new()) L("SQL Server", $"{i.Name}: {i.ProductName} {i.Edition} {i.Build} ({i.StatusText})");
        }
        L("Letzter Patch", s.PatchText);
        L("Neustart offen", s.RebootText);
        L("Zugriff", s.AccessText);
        L("Inventar", s.ScanText);
        L("Ereignisse", s.EventsText);
        sb.AppendLine($"Erstellt {DateTime.Now:dd.MM.yyyy HH:mm} mit ServerSoftwareManager");
        return sb.ToString();
    }

    /// <summary>Eckdaten im Serverkopf ausgeklappt (gespeichert in data\ui.json).</summary>
    public bool DetailsExpanded
    {
        get => ThemeService.Settings.DetailsExpanded;
        set
        {
            if (ThemeService.Settings.DetailsExpanded == value) return;
            ThemeService.Settings.DetailsExpanded = value;
            ThemeService.Settings.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DetailsCollapsed));
        }
    }

    public bool DetailsCollapsed => !DetailsExpanded;

    /// <summary>Wann zuletzt Inventar, Updates und Ereignisse geholt wurden.</summary>
    public string LastRunText
    {
        get
        {
            var scan = Servers.Max(s => s.LastScan);
            var ev = Servers.Where(s => s.Events is { Error: null }).Select(s => (DateTime?)s.Events!.Collected).Max();
            string T(DateTime? d) => d is DateTime x ? x.ToString("dd.MM. HH:mm") : "–";
            return $"Zuletzt: Inventar {T(scan)} · Updates {T(_latest.Checked)} · Ereignisse {T(ev)}";
        }
    }

    // ---------- Anmeldedaten und manuelle Server ----------

    private Task EditCredentialsAsync()
    {
        var dlg = new CredentialDialog(_cred) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() == true)
        {
            _cred?.Dispose();
            _cred = dlg.Result;
            AuditLog.CredentialUser = _cred?.UserName;
            OnPropertyChanged(nameof(IdentityText));
            OnPropertyChanged(nameof(HasAlternateCredential));
            StatusText = _cred == null ? "Anmeldung: aktueller Benutzer." : $"Anmeldung: {_cred.UserName} (nur für diese Sitzung).";
            Log.Info($"Anmeldedaten gewechselt: {(_cred == null ? "aktueller Benutzer" : _cred.UserName)}");
        }
        return Task.CompletedTask;
    }

    private Task AddServerAsync()
    {
        var dlg = new InputDialog("Server hinzufügen",
            "Hostname oder FQDN des Servers (nicht im AD, z. B. DMZ):",
            h => ManualServers.Validate(h, Servers)) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) return Task.CompletedTask;

        var srv = ManualServers.Create(dlg.Value);
        Servers.Add(srv);
        if (!PersistManualServers("server-add", srv.HostName))
        {
            Servers.Remove(srv);   // not saved: no change in memory either (review M6-01, round 2)
            return Task.CompletedTask;
        }
        ApplyPilot(new[] { srv });   // M6-09: pilot mark of a re-added server (review M6-09)
        SelectedServer = srv;
        StatusText = $"{srv.HostName} hinzugefügt. \"Neu scannen\" liest die Software aus.";
        return Task.CompletedTask;
    }

    /// <summary>Saves the manual server list, then writes the audit entry with the real outcome (review M6-01).</summary>
    private bool PersistManualServers(string action, string host)
    {
        try
        {
            if (!IsDemo)
            {
                InventoryStore.FileStamp? expected;
                try { expected = InventoryStampForWrite(); }
                catch (Exception ex)
                {
                    ReportInventorySaveFailure(ex);
                    throw new InvalidOperationException($"Inventar nicht gespeichert, Serverliste unverändert: {ex.Message}", ex);
                }
                var overwrite = expected != _inventoryStamp;
                var before = ManualServers.Load();
                ManualServers.Save(Servers.Where(s => s.IsManual).Select(s => s.HostName));
                // Both files or neither: a removed server must not come back from the old inventory (review M6-01, round 3)
                try
                {
                    _inventoryStamp = InventoryStore.Save(InventoryStore.Capture(Servers), expected);
                    if (overwrite) AuditLog.Write("inventory-conflict", null, null, "überschrieben", null);
                }
                catch (Exception ex)
                {
                    if (overwrite) AuditLog.Write("inventory-conflict", null, null, "Fehler", ex.Message);
                    ReportInventorySaveFailure(ex);
                    ManualServers.Save(before);
                    throw new InvalidOperationException($"Inventar nicht gespeichert, Serverliste zurückgesetzt: {ex.Message}", ex);
                }
            }
            AuditLog.Write(action, host, null, "ok", "manueller Server");
            return true;
        }
        catch (Exception ex)
        {
            AuditLog.Write(action, host, null, "fehlgeschlagen", ex.Message);
            Log.Error($"{action} {host}: Speichern fehlgeschlagen", ex);
            StatusText = $"Serverliste nicht gespeichert: {ex.Message}";
            return false;
        }
    }

    private Task RemoveServerAsync()
    {
        var srv = SelectedServer;
        if (srv is not { IsManual: true }) return Task.CompletedTask;
        if (!Dialog.Ask($"{srv.HostName} verschwindet aus der Liste. Der Verlauf bleibt.", "Server entfernen?", "Entfernen"))
            return Task.CompletedTask;

        var oldIndex = Servers.IndexOf(srv);
        Servers.Remove(srv);
        if (!PersistManualServers("server-remove", srv.HostName))
        {
            Servers.Insert(Math.Min(oldIndex, Servers.Count), srv);   // not saved: back at its old place (review M6-01, rounds 2 and 3)
            return Task.CompletedTask;
        }
        SelectedServer = FirstServer();
        RebuildSoftwareGroups();
        OnPropertyChanged(nameof(PilotMenuText));   // M6-09
        StatusText = $"{srv.HostName} entfernt.";
        return Task.CompletedTask;
    }

    // ---------- AD, Erreichbarkeit, Scan ----------

    private async Task LoadAdAsync()
    {
        IsBusy = true;
        var ct = BeginCancelable();
        StatusText = IsDemo ? "Lade Testdaten …" : "Lade Server aus AD …";
        try
        {
            var list = IsDemo ? DemoData.Servers().Where(s => _settings.IncludeClients || !s.IsClient).ToList() : await _ad.LoadServersAsync(_settings, _cred, ct);
            // M19: state is keyed by host name (FQDN), not the short name, and only carried over to the same kind of
            // device; two hosts with the same short name never share a scan (review M19-01)
            var old = Servers.GroupBy(s => s.HostName, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var selectedName = SelectedServer?.Name;

            if (!IsDemo)
            {
                // Manuelle Server behalten, wenn sie nicht (mehr) im AD stehen.
                foreach (var host in ManualServers.Load())
                    if (ManualServers.Validate(host, list) == null) list.Add(ManualServers.Create(host));
                foreach (var s in list)
                    if (old.TryGetValue(s.HostName, out var prev) && ServerInfo.StateCarriesOver(prev, s)) s.CopyStateFrom(prev);
            }

            Servers.Clear();
            foreach (var s in list) Servers.Add(s);
            ApplyRebootState();   // M15-04: a pending reboot stays guarded on the new rows
            ApplyCatalog(Servers);
            if (!IsDemo) EventService.LoadAll(Servers.Where(s => s.Events == null), _eventConfig);
            if (!IsDemo) WindowsUpdateService.LoadAll(Servers.Where(s => s.WindowsUpdates == null));   // M15-01
            SelectedServer = Servers.FirstOrDefault(s => string.Equals(s.Name, selectedName, StringComparison.OrdinalIgnoreCase)) ?? FirstServer();
            RebuildSoftwareGroups();

            var removed = old.Keys.Except(list.Select(s => s.HostName), StringComparer.OrdinalIgnoreCase).Count();
            ApplyHistoryReboot();   // after AD load too (review M6-04)
            StatusText = $"{Servers.Count} Server geladen · {DateTime.Now:dd.MM.yyyy HH:mm}" +
                         (removed > 0 ? $" · {removed} nicht mehr im AD (entfernt)" : "");
            await SaveAsync();
        }
        catch (OperationCanceledException)
        {
            StatusText = "AD laden abgebrochen.";
        }
        finally
        {
            EndCancelable();
            IsBusy = false;
        }
    }

    private Task CheckAllAsync() => CheckAsync(Servers.ToList());

    private async Task CheckAsync(List<ServerInfo> snapshot)
    {
        IsBusy = true;
        var ct = BeginCancelable();
        try
        {
            await CheckReachabilityAsync(snapshot, ct);
            int Count(ServerStatus st) => snapshot.Count(s => s.Status == st);
            StatusText = $"Geprüft {DateTime.Now:HH:mm} · WinRM {Count(ServerStatus.WinRm)} · nur RPC/SMB {Count(ServerStatus.RpcSmb)} · " +
                         $"eingeschränkt {Count(ServerStatus.Limited)} · offline {Count(ServerStatus.Offline)}";
            Log.Info(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = $"Prüfung abgebrochen. {snapshot.Count(s => s.LastChecked != null)} Server haben einen Prüfstand.";
        }
        finally
        {
            await SaveAsync();
            ServersView.Refresh();
            EndCancelable();
            IsBusy = false;
        }
    }

    private async Task CheckReachabilityAsync(IReadOnlyList<ServerInfo> targets, CancellationToken ct)
    {
        if (targets.Count == 0) return;
        ProgressMax = targets.Count;
        ProgressValue = 0;
        var progress = new Progress<int>(n =>
        {
            ProgressValue = n;
            StatusText = $"Prüfe Erreichbarkeit … {n}/{targets.Count}";
        });
        if (IsDemo)
            await DemoData.SimulateReachabilityAsync(targets, progress, ct);
        else
            await _reach.CheckAllAsync(targets, _settings, progress, ct);
    }

    /// <summary>Prüft (wenn nötig) die Erreichbarkeit und liest dann das Software-Inventar.</summary>
    private async Task ScanAsync(IReadOnlyList<ServerInfo> targets, bool recheckAll)
    {
        IsBusy = true;
        var ct = BeginCancelable();
        List<ServerInfo> scannable = new();
        try
        {
            var toCheck = recheckAll ? targets.ToList() : targets.Where(s => s.Status == ServerStatus.Unknown).ToList();
            await CheckReachabilityAsync(toCheck, ct);

            scannable = targets.Where(s => s.Status is ServerStatus.WinRm or ServerStatus.RpcSmb || LocalHost.IsLocal(s.HostName)).ToList();
            var skipped = targets.Count - scannable.Count;
            int ok = 0, failed = 0, done = 0;

            foreach (var s in scannable) s.IsScanning = true;
            ProgressMax = Math.Max(1, scannable.Count);
            ProgressValue = 0;

            var progress = new Progress<(ServerInfo Server, InventoryResult Result)>(r =>
            {
                var (srv, res) = r;
                srv.IsScanning = false;
                if (res.Sys != null) srv.SysInfo = res.Sys;
                if (res.Software != null)
                {
                    srv.ReplaceSoftware(res.Software);
                    srv.LastScan = DateTime.Now;
                    srv.ScanMethod = res.Method;
                    srv.ScanError = null;
                    ok++;
                }
                else
                {
                    srv.ScanError = res.Error;
                    failed++;
                }
                ProgressValue = ++done;
                StatusText = $"Scanne Software … {done}/{scannable.Count}";
            });

            var reported = IsDemo
                ? await DemoData.SimulateScanAsync(scannable, progress, ct)
                : await _inventory.ScanAllAsync(scannable, _settings, _cred, progress, ct);

            // Progress<T> postet asynchron; warten, bis alle gemeldeten Ergebnisse verarbeitet sind.
            while (done < reported) await Task.Delay(20);

            ApplyCatalog(scannable);
            _sqlBuilds.Apply(scannable);
            StatusText = (ct.IsCancellationRequested ? "Scan abgebrochen · " : $"Inventar {DateTime.Now:HH:mm} · ") +
                         $"{ok} ok · {failed} Fehler · {skipped} nicht erreichbar übersprungen" +
                         (ct.IsCancellationRequested ? $" · {scannable.Count - reported} nicht gescannt" : "");
            Log.Info(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Scan abgebrochen (während der Erreichbarkeitsprüfung).";
        }
        finally
        {
            foreach (var s in scannable) s.IsScanning = false;
            RefreshViews();
            await SaveAsync();
            EndCancelable();
            IsBusy = false;
        }
    }

    private Task ReportAsync()
    {
        var path = ReportService.Write(Servers.ToList(), DomainText, _settings.ReportEventMessages);
        StatusText = $"Report: {path}";
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("Report öffnen fehlgeschlagen", ex);
        }
        return Task.CompletedTask;
    }

    // ---------- Installation ----------

    private Task InstallSelectedAsync()
    {
        var srv = SelectedServer;
        if (srv == null) return Task.CompletedTask;
        return InstallAsync(new List<(ServerInfo, List<SoftwareEntry>)>
        {
            (srv, srv.Software.Where(s => s.IsSelected && s.CanUpdate).ToList()),
        }, srv.Software);
    }

    private Task InstallAllAsync() => InstallAsync(Servers
        .Select(s => (s, s.Software.Where(x => x.IsSelected && x.CanUpdate).ToList()))
        .ToList(), Servers.SelectMany(s => s.Software));

    private Task InstallSoftwareAsync()
    {
        var g = SelectedSoftware;
        if (g == null) return Task.CompletedTask;
        return InstallAsync(g.Rows
            .Where(r => r.Entry.IsSelected && r.Entry.CanUpdate)
            .GroupBy(r => r.Server)
            .Select(x => (x.Key, x.Select(r => r.Entry).ToList()))
            .ToList(), g.Rows.Select(r => r.Entry));
    }

    /// <summary>Why an install click found nothing to do: counts per reason over the servers involved (F-07).</summary>
    private static string NothingToInstallText(IEnumerable<SoftwareEntry> rows)
    {
        var all = rows.ToList();
        var outdated = all.Where(s => s.Status == SoftwareStatus.Outdated).ToList();
        var nl = Environment.NewLine;
        if (outdated.Count == 0)
            return "Es gibt hier keine veraltete Software." + nl + nl + "Erst \"Updates prüfen\", dann erscheinen veraltete Einträge mit Haken.";
        var parts = new List<string>();
        var notTicked = outdated.Count(s => s.CanUpdate && !s.IsSelected);
        var checkOnly = outdated.Count(s => s.CheckOnly);
        var sideBySide = outdated.Count(s => s.SideBySideBlock != null);   // F-05
        var noDownload = outdated.Count(s => !s.CheckOnly && !s.CanUpdate && s.SideBySideBlock == null);
        if (notTicked > 0) parts.Add($"{notTicked} veraltet, aber ohne Haken – Haken in der Spalte links setzen");
        if (checkOnly > 0) parts.Add($"{checkOnly} nur Versionsprüfung („veraltet (manuell)“) – Update von Hand oder Zuordnung ändern");
        if (sideBySide > 0) parts.Add($"{sideBySide} neue Hauptversion neben der alten – Rechtsklick → „Auf neue Hauptversion umsteigen …“, eigene Pakete: erst deinstallieren (F-05/F-10)");
        if (noDownload > 0) parts.Add($"{noDownload} ohne Download über das Tool (apps.json \"Download\": false)");
        return "Nichts ausgewählt, das das Tool installieren kann:" + nl + nl + "  " + string.Join(nl + "  ", parts);
    }

    /// <summary>Lädt fehlende Installer, fragt nach, installiert parallel pro Server und scannt danach neu.</summary>
    /// <param name="candidates">Rows the click was about (all of them, ticked or not), only to explain an empty selection (F-07).</param>
    /// <param name="rollback">M6-07: back to an older version from the repo; downgrade warning, exact verification, Action "rollback".</param>
    /// <param name="window">M9-12: maintenance window run. No dialog: the approval is the planning; only frozen items,
    /// repo hash as frozen, no reboot override, maintenance apps allowed, pilot gate stays; results go to the context.</param>
    private async Task InstallAsync(List<(ServerInfo Server, List<SoftwareEntry> Items)> request, IEnumerable<SoftwareEntry>? candidates = null,
        bool rollback = false, WindowRunContext? window = null)
    {
        if (window != null && rollback) throw new ArgumentException("Wartungsfenster ohne Rollback");
        var act = rollback ? "rollback" : "install";   // audit action prefix and history Action
        var jobs = request.Where(j => j.Items.Count > 0).ToList();
        if (jobs.Count == 0)
        {
            // Never a silent no-op: say why nothing starts (F-07, owner T5 "ein Install-Button triggerte nicht")
            StatusText = "Keine veraltete Software ausgewählt.";
            Dialog.Info(NothingToInstallText(candidates ?? request.SelectMany(r => r.Server.Software)), "Nichts zu installieren");
            return;
        }

        // M19: clients (and machines without known OS) are inventory-only; no entry point (grids, all, pilot,
        // package picker, history) installs on them
        var gate = ChangeGate.Split(jobs);
        jobs = gate.Allowed;
        if (gate.Refused.Count > 0)
        {
            Log.Info($"Installation übersprungen (nur Inventar): {string.Join(", ", gate.Refused.Select(r => $"{r.Server.Name} ({r.Reason})"))}");
            if (jobs.Count == 0)
            {
                StatusText = "Nichts installiert: nur Inventar für diese Geräte.";
                Dialog.Info("Auf diesen Geräten installiert das Tool nichts:" + Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, gate.Refused.Take(15).Select(r => $"  {r.Server.Name}: {r.Reason}")) +
                    (gate.Refused.Count > 15 ? $"{Environment.NewLine}  … und {gate.Refused.Count - 15} weitere" : ""),
                    "Nur Inventar");
                return;
            }
        }

        // F-05: never a second installation, whatever the entry point (grids, history, package picker): a blocked major upgrade is dropped
        var sbsBlocked = rollback ? new List<(ServerInfo Server, SoftwareEntry Entry)>()
            : jobs.SelectMany(j => j.Items.Where(e => e.SideBySideBlock != null || SideBySide.Block(e, DefFor(e)) != null).Select(e => (j.Server, Entry: e))).ToList();
        if (sbsBlocked.Count > 0)
        {
            jobs = jobs.Select(j => (j.Server, j.Items.Where(e => !sbsBlocked.Contains((j.Server, e))).ToList())).Where(j => j.Item2.Count > 0).ToList();
            if (jobs.Count == 0)
            {
                StatusText = "Nichts installiert: neue Hauptversion würde neben der alten liegen (F-05).";
                Dialog.Info("Nicht installiert – die neue Hauptversion installiert sich neben der alten:" + Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, sbsBlocked.Take(15).Select(x => $"  {x.Server.Name}: {x.Entry.Name} {x.Entry.InstalledVersion} → {x.Entry.LatestVersion}" +
                        $"{Environment.NewLine}      {x.Entry.SideBySideBlock ?? SideBySide.Block(x.Entry, DefFor(x.Entry))}")),
                    "Nur eine Installation je App");
                return;
            }
        }

        var unreachable = jobs.Where(j => j.Server.Status is not (ServerStatus.WinRm or ServerStatus.RpcSmb) && !LocalHost.IsLocal(j.Server.HostName)).ToList();
        jobs = jobs.Except(unreachable).ToList();
        // M6-08: never update or roll back software on the unwanted list, whatever the entry point (package picker,
        // history, grids); it can only be removed (review M6-08)
        var blockedItems = jobs.SelectMany(j => j.Items.Where(e => HitsBlocked(j.Server, e) || NewAndBlocked(e)).Select(e => (j.Server, Entry: e))).ToList();
        if (blockedItems.Count > 0)
        {
            jobs = jobs.Select(j => (j.Server, j.Items.Where(e => !HitsBlocked(j.Server, e) && !NewAndBlocked(e)).ToList())).Where(j => j.Item2.Count > 0).ToList();
            if (jobs.Count == 0)
            {
                StatusText = "Nichts installiert: Software ist als unerwünscht markiert.";
                Dialog.Info("Unerwünschte Software wird nicht installiert oder aktualisiert, nur deinstalliert:" + Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine, blockedItems.Take(15).Select(b => $"  {b.Server.Name}: {b.Entry.Name}")),
                    "Unerwünschte Software");
                return;
            }
        }
        var noDef = jobs.SelectMany(j => j.Items).Where(e => _catalog.ById(e.AppId) == null || e.LatestUri == null).ToList();
        if (!IsDemo)
            jobs = jobs.Select(j => (j.Server, j.Items.Except(noDef).ToList())).Where(j => j.Item2.Count > 0).ToList();

        if (jobs.Count == 0)
        {
            StatusText = unreachable.Count > 0
                ? $"Nicht installierbar: {string.Join(", ", unreachable.Select(u => u.Server.Name))} nicht per WinRM/SMB erreichbar. Erst Erreichbarkeit prüfen."
                : "Nichts installierbar: keine Zuordnung oder Download-URL. Erst \"Updates prüfen\".";
            Dialog.Info(StatusText, "Nichts zu installieren");   // F-07
            return;
        }

        // Prüfung vor der Installation (M6-02): ein Durchlauf je Server, Entscheidung als reine Funktion
        var nl = Environment.NewLine;
        var facts = new Dictionary<ServerInfo, PreInstallFacts>();
        IsBusy = true;
        StatusText = $"Prüfe {jobs.Count} Server vor der Installation (Speicher, Neustart, laufende Programme) …";
        var ctPre = BeginCancelable();
        try
        {
            await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ctPre }, async (j, c) =>
            {
                var names = j.Items.SelectMany(e => DefFor(e)?.Processes ?? new List<string>()).ToList();
                var f = IsDemo ? DemoData.PreInstallFacts(j.Server) : await PreInstallCheck.CollectAsync(j.Server, names, _settings, _cred, c);
                lock (facts) facts[j.Server] = f;
            });
        }
        catch (OperationCanceledException)
        {
            StatusText = "Installation abgebrochen (während der Prüfung vor der Installation).";
            return;
        }
        finally
        {
            EndCancelable();
            IsBusy = false;
        }

        var preOpt = new PreInstallOptions { MinFreeBytes = (long)(Math.Max(0, _settings.MinFreeGb) * 1073741824) };
        long ComputeSize(SoftwareEntry e)
        {
            try
            {
                if (e.IsPackage)
                {
                    // Package folder size: everything in it is copied (M9-06)
                    var pv = PackageStore.FromUri(e.LatestUri);
                    return pv == null ? 0 : InstallService.InstallSource.ForPackage(pv).Bytes;
                }
                return e.AppId != null && e.LatestVersion != null && DownloadService.FindCached(_settings, e.AppId, RepoKey(e, rollback)) is string cachedPath
                    ? new FileInfo(cachedPath).Length : 0;
            }
            // An unreadable folder only means "size unknown" here; the package check refuses it later per package
            catch (Exception) { return 0; }
        }
        // Sizes off the UI thread, once per entry (review M9-05 / M9-07, round 3)
        // Busy while sizing, so no second install can start from another entry point meanwhile (review F-06)
        IsBusy = true;
        Dictionary<SoftwareEntry, long> sizes;
        try { sizes = await Task.Run(() => jobs.SelectMany(j => j.Items).Distinct().ToDictionary(e => e, ComputeSize)); }
        finally { IsBusy = false; }
        long SizeOf(SoftwareEntry e) => sizes.TryGetValue(e, out var b) ? b : 0;
        // "Trotz Neustart installieren" counts only for the servers named in that tick; exact server objects, never names
        // (two manual servers may share a short name; review M6-02 round 3, M6-09)
        var rebootAllowed = new HashSet<ServerInfo>();
        PreInstallDecision Decide(ServerInfo s, SoftwareEntry e, long? size = null, PreInstallFacts? fresh = null)
        {
            var def = DefFor(e);
            var o = new PreInstallOptions { MinFreeBytes = preOpt.MinFreeBytes, IncludeMaintenance = preOpt.IncludeMaintenance, AllowPendingReboot = rebootAllowed.Contains(s) };
            return PreInstallCheck.Evaluate(fresh ?? facts.GetValueOrDefault(s), size ?? SizeOf(e), def?.Maintenance == true, def?.Processes, o);
        }
        var rebootInRun = new System.Collections.Concurrent.ConcurrentDictionary<ServerInfo, bool>();
        // M15-05: a reboot required by this window's Windows updates counts as pending for its software (final review)
        if (window != null) foreach (var j in jobs.Where(j => window.RebootNeeded.Contains(j.Server.HostName))) rebootInRun[j.Server] = true;

        var rebootServers = jobs.Where(j => facts.GetValueOrDefault(j.Server)?.RebootPending == true).Select(j => j.Server).Distinct().ToList();
        var maintenanceApps = jobs.SelectMany(j => j.Items).Where(e => DefFor(e)?.Maintenance == true)
            .Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // Pilot gate (M6-09): non-pilot servers wait until every pilot that has the app verified this version
        var items = jobs.SelectMany(j => j.Items.Select(e => (j.Server, Entry: e))).ToList();
        var pilotBlock = new Dictionary<(ServerInfo, SoftwareEntry), string>();
        var pilotNotes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (PilotGateActive)
        {
            IsBusy = true;
            StatusText = "Prüfe die Pilot-Sperre …";
            Dictionary<(ServerInfo, SoftwareEntry), PilotGateResult> gates;
            try { gates = await GatesForAsync(items, rollback); }
            finally { IsBusy = false; }
            foreach (var ((s, e), g) in gates)
            {
                if (!g.Open) pilotBlock[(s, e)] = $"{e.Name} {(rollback ? e.RollbackTarget ?? e.LatestVersion : e.LatestVersion)} auf {s.Name} ({g.Text})";
                else if (g.Text != null) pilotNotes.Add($"{e.Name}: {g.Text}");
            }
        }

        // One selection per tick combination; the dialog shows it live, the run uses the ticks the owner set
        var preNotes = new Dictionary<ServerInfo, string>();
        (List<(ServerInfo Server, SoftwareEntry Entry)> Run, List<((ServerInfo Server, SoftwareEntry Entry) Item, string Reason)> Skipped,
            List<((ServerInfo Server, SoftwareEntry Entry) Item, string Reason)> Locked) Select(bool reboot, bool maint, bool pilot)
        {
            rebootAllowed.Clear();
            if (reboot) rebootAllowed.UnionWith(rebootServers);
            preOpt.IncludeMaintenance = maint;
            return PilotGroup.SplitRun(items, x =>
            {
                var d = Decide(x.Server, x.Entry);
                if (d.Note != null) preNotes[x.Server] = d.Note;
                return (d.Install, d.Reason);
            }, x => pilotBlock.TryGetValue((x.Server, x.Entry), out var b) ? b : null, pilot);
        }

        void RecordSkip(ServerInfo s, SoftwareEntry e, string reason)
        {
            if (IsDemo) return;
            InstallHistory.Append(new InstallRecord
            {
                Time = DateTime.Now, User = _cred?.UserName ?? $"{Environment.UserDomainName}\\{Environment.UserName}",
                Server = s.Name, AppId = e.AppId ?? "", Software = e.Name, FromVersion = e.InstalledVersion, ToVersion = e.LatestVersion,
                Method = "-", Success = false, Message = "übersprungen: " + reason, Action = rollback ? "rollback" : null,
            });
            AuditLog.Write($"{act}-skip", s.Name, $"{e.AppId} {e.InstalledVersion} -> {e.LatestVersion}", "übersprungen", reason);
        }

        if (Select(true, true, true).Run.Count == 0)
        {
            var none = Select(false, false, false);
            var noneText = string.Join(nl, none.Skipped.Take(15).Select(x => $"  {x.Item.Server.Name}: {x.Item.Entry.Name} – {x.Reason}"));
            // History and audit for every skip, as before the new dialog (review M6-09)
            foreach (var ((s, e), reason) in none.Skipped) RecordSkip(s, e, reason);
            if (window != null) foreach (var ((s, e), reason) in none.Skipped) window.Results.Add(WindowLine(window, s, e, "skipped", reason));
            StatusText = $"Nichts installiert: alle {none.Skipped.Count} Pakete bei der Prüfung vor der Installation übersprungen.";
            Dialog.Info("Keine Installation möglich." + nl + nl + noneText, "Prüfung vor der Installation");
            return;
        }

        // Bestätigung (M6-09): one dialog, ticks for pending reboot, maintenance apps and pilot override, all off
        var warnings = new List<string> { "Es wird nicht automatisch neu gestartet.", IdentityText };
        if (jobs.Any(j => j.Server.Status == ServerStatus.RpcSmb))
            warnings.Add("PsExec legt auf dem Server kurz einen Dienst an. Virenschutz/EDR kann das blockieren.");
        if (unreachable.Count > 0)
            warnings.Add($"Übersprungen (nicht erreichbar): {string.Join(", ", unreachable.Select(u => u.Server.Name))}");
        if (sbsBlocked.Count > 0)
            warnings.Add($"Übersprungen (neue Hauptversion neben der alten, F-05): {string.Join(", ", sbsBlocked.Take(5).Select(x => $"{x.Server.Name}: {x.Entry.Name}"))}");
        if (blockedItems.Count > 0)
            warnings.Add($"Übersprungen (unerwünscht, nur Deinstallation): {string.Join(", ", blockedItems.Take(5).Select(b => $"{b.Server.Name}: {b.Entry.Name}"))}" +
                         (blockedItems.Count > 5 ? $" … (+{blockedItems.Count - 5})" : ""));
        if (noDef.Count > 0 && !IsDemo)
            warnings.Add($"Übersprungen (keine Zuordnung/URL): {noDef.Count} Einträge");
        var eolNames = jobs.SelectMany(j => j.Items).Where(e => e.SupportEnded)
            .Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (eolNames.Count > 0)
            warnings.Add($"Reihe ohne Support – Update nur innerhalb der Reihe, Umstieg auf neue Hauptversion nötig: " +
                         string.Join(", ", eolNames.Take(5)) + (eolNames.Count > 5 ? $" … (+{eolNames.Count - 5})" : ""));
        if (pilotNotes.Count > 0)
            warnings.Add("Pilot-Sperre offen: " + string.Join("; ", pilotNotes.Take(5)));
        if (rollback)
            // Downgrade warning (M6-07, ADR 0004 point 5): the tool never chains uninstall + install by itself
            warnings.Insert(0, "Ältere Version: Viele Installer verweigern eine ältere Version. Dann vorher deinstallieren " +
                               "(Rechtsklick → „Deinstallieren …“). Das Tool deinstalliert nicht automatisch. Installer aus dem Repo, SHA256 und Signatur geprüft.");

        string Line((ServerInfo Server, SoftwareEntry Entry) x) =>
            $"{x.Server.Name} ({(x.Server.Status == ServerStatus.WinRm ? "WinRM" : "PsExec")}): {x.Entry.Name}  {x.Entry.InstalledVersion ?? "neu"} → {x.Entry.LatestVersion}" +
            (preNotes.TryGetValue(x.Server, out var note) ? $"  ({note})" : "");
        InstallPreview Preview(bool reboot, bool maint, bool pilot)
        {
            var s = Select(reboot, maint, pilot);
            return new InstallPreview(s.Run.Select(Line).ToList(), s.Locked.Select(l => l.Reason).ToList(),
                s.Skipped.Select(x => $"{x.Item.Server.Name}: {x.Item.Entry.Name} – {x.Reason}").ToList());
        }
        var rebootNames = rebootServers.Select(s => s.HostName).ToList();   // host names: unambiguous (review M6-09)
        // M9-12: in a maintenance window the planning was the approval: no pending-reboot override, no pilot override,
        // apps that need a maintenance window are allowed (that is what the window is for)
        bool allowReboot = false, includeMaintenance = true, overridePilot = false;
        if (window == null)
        {
            var dlg = new InstallConfirmWindow(
                rollback ? $"Zurück auf Version {jobs[0].Items[0].LatestVersion} bestätigen" : "Installation bestätigen",
                rollback ? "Rollback(s)" : "Installation(en)",
                Preview, rebootNames, maintenanceApps, pilotBlock.Count > 0, warnings) { Owner = Application.Current.MainWindow };
            if (dlg.ShowDialog() != true)
            {
                StatusText = rollback ? "Rollback abgebrochen." : "Installation abgebrochen.";
                return;
            }
            (allowReboot, includeMaintenance, overridePilot) = (dlg.AllowReboot, dlg.IncludeMaintenance, dlg.OverridePilot);
        }

        // The run uses exactly the ticks the owner set; Decide() keeps them for the fresh checks before each package
        var final = Select(allowReboot, includeMaintenance, overridePilot);
        var skipped = final.Skipped.Select(x => (Server: x.Item.Server, Entry: x.Item.Entry, Reason: x.Reason))
            .Concat(final.Locked.Select(x => (Server: x.Item.Server, Entry: x.Item.Entry, Reason: "Pilot nicht bestätigt: " + x.Reason))).ToList();
        jobs = final.Run.GroupBy(x => x.Server).Select(g => (g.Key, g.Select(x => x.Entry).ToList())).ToList();
        if (jobs.Count == 0)
        {
            StatusText = "Nichts installiert.";
            return;
        }
        var total = final.Run.Count;

        void RecordSkips()
        {
            foreach (var (s, e, reason) in skipped) RecordSkip(s, e, reason);
        }
        var skipLines = skipped.Select(x => $"  {x.Server.Name}: {x.Entry.Name} – {x.Reason}").ToList();
        var skipText = skipLines.Count == 0 ? "" :
            $"{nl}{nl}Übersprungen ({skipLines.Count}):{nl}{string.Join(nl, skipLines.Take(15))}{(skipLines.Count > 15 ? $"{nl}  … und {skipLines.Count - 15} weitere" : "")}";

        RecordSkips();
        if (!IsDemo)
        {
            foreach (var j in jobs)
                foreach (var e in j.Items)
                {
                    AuditLog.Write($"{act}-approved", j.Server.Name, $"{e.AppId} {e.InstalledVersion} -> {e.LatestVersion}", "bestätigt",
                        window != null ? $"Wartungsfenster {window.Window.Id}, geplant {window.Window.Created:yyyy-MM-dd HH:mm} von {window.Window.CreatedBy}" : null);
                    // Pilot gate lifted for this run (M6-09): one audit line per entry that runs only because of the tick
                    if (pilotBlock.TryGetValue((j.Server, e), out var why))
                        AuditLog.Write("pilot-override", j.Server.Name, $"{e.AppId} {e.LatestVersion}", "aufgehoben", why);
                }
            if (allowReboot) AuditLog.Write($"{act}-reboot-override", null, string.Join(", ", rebootNames), "trotz Neustart");
        }

        IsBusy = true;
        var ct = BeginCancelable();
        var results = new System.Collections.Concurrent.ConcurrentBag<(ServerInfo Server, SoftwareEntry Entry, InstallResult Result)>();
        var skippedByCancel = 0;
        try
        {
            // 1. Installer bereitstellen
            var installers = new Dictionary<(string, string), (string? Path, string? Error)>();
            if (!IsDemo)
            {
                // F-08: one installer per (app, version, architecture) for {arch} apps
                var needed = jobs.SelectMany(j => j.Items).GroupBy(e => (e.AppId!, RepoKey(e, rollback))).Select(g => g.First()).ToList();
                ProgressMax = needed.Count;
                ProgressValue = 0;
                foreach (var e in needed)
                {
                    ct.ThrowIfCancellationRequested();
                    StatusText = $"Installer bereitstellen: {e.AppId} {e.LatestVersion} …";
                    if (_catalog.ById(e.AppId)?.SourceKind == "package")
                    {
                        // Own package: nothing to download, the files are checked against the pinned hashes (M9-05)
                        var check = await Task.Run(() => CheckPackage(e));   // hashing large packages off the UI thread (review M9-05)
                        installers[(e.AppId!, RepoKey(e, rollback))] = check.Ok ? (check.Package!.InstallerPath, null) : (null, check.Text);
                        ProgressValue++;
                        continue;
                    }
                    try
                    {
                        // Rollback: only the installer already in the repo, checked again; never a new download (M6-07)
                        // M9-12: a window never downloads; only the approved repo file counts (checked below)
                        // The repo file is checked like a rollback: SHA256 against download.json, signature or unsigned
                        // approval (re-review M9-12); the frozen hash follows on the private copy below
                        var r = rollback || window != null
                            ? await DownloadService.VerifyCachedAsync(_settings, e.AppId!, RepoKey(e, rollback), _catalog.ById(e.AppId)?.AllowUnsigned ?? false,
                                RepoRetention.UsesArch(_catalog.ById(e.AppId)) || RepoRetention.SplitKey(RepoKey(e, rollback)).Arch != null ? e.Architecture ?? "?" : null, ct)
                            : await _download.DownloadAsync(_settings, e.AppId!, RepoKey(e, rollback), e.LatestUri!, e.LatestSha256, null,
                                ct, _catalog.ById(e.AppId)?.AllowUnsigned ?? false, e.Architecture, RepoRetention.PerArch(_catalog.ById(e.AppId), e));
                        installers[(e.AppId!, RepoKey(e, rollback))] = (r.FilePath, r.FilePath == null ? r.Error : null);
                        if (r.FilePath != null && !r.FromCache)
                            AuditLog.Write("download", null, $"{e.AppId} {e.LatestVersion}", "ok", $"{Path.GetFileName(r.FilePath)} · {r.Signer ?? r.Note ?? "-"}");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        installers[(e.AppId!, RepoKey(e, rollback))] = (null, ex.Message);
                    }
                    ProgressValue++;
                }
            }

            // M9-12: the installer must be the file approved at planning. A private copy is hashed and used for the
            // transfer, so a repo file swapped after this check is never executed (review M9-12)
            if (window != null && !IsDemo)
            {
                // One private copy per (file, frozen hash); every item gets the copy verified against its own frozen hash
                var copies = new Dictionary<(string, string), (string? Path, string? Error)>();
                foreach (var e in jobs.SelectMany(j => j.Items).Where(x => !x.IsPackage))
                {
                    var item = window.Find(e);
                    var src = installers.GetValueOrDefault((e.AppId!, RepoKey(e, false)));
                    if (src.Path == null || item?.Sha256 == null) { window.Staged[e] = (null, src.Error ?? "kein bestätigter Installer"); continue; }
                    // Same bytes with other options must not run: silent arguments and unsigned approval as approved
                    var def = EffectiveDef(e);
                    if (!string.Equals(MaintenanceWindowStore.InvocationSha(def.Silent, def.AllowUnsigned), item.InvocationSha, StringComparison.OrdinalIgnoreCase))
                    {
                        window.Staged[e] = (null, "Installationsparameter (apps.json) geändert seit der Planung");
                        continue;
                    }
                    var ck = (src.Path, item.Sha256.ToLowerInvariant());
                    if (!copies.TryGetValue(ck, out var copy))
                        copies[ck] = copy = await Task.Run(() => StageInstaller(window.StageDir, src.Path, item.Sha256, def.AllowUnsigned, _settings.RequireSignature));
                    window.Staged[e] = copy;
                }
            }

            // M9-12: in a window a catalog item uses its own verified private copy, never the shared repo path
            (string? Path, string? Error) InstFor(SoftwareEntry x) =>
                window != null && !x.IsPackage && !IsDemo ? window.Staged.GetValueOrDefault(x) : installers.GetValueOrDefault((x.AppId!, RepoKey(x, rollback)));

            // 2. Installieren: Server parallel, pro Server nacheinander.
            // Abbruch wirkt zwischen den Paketen; eine laufende Installation wird nie abgebrochen.
            var done = 0;
            ProgressMax = total;
            ProgressValue = 0;
            IProgress<string> p = new Progress<string>(text =>
            {
                ProgressValue = done;
                StatusText = $"Installiere {done}/{total} · {text}";
            });
            var user = _cred?.UserName ?? $"{Environment.UserDomainName}\\{Environment.UserName}";

            await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = _settings.MaxParallelInstalls }, async (job, _) =>
            {
                // M9-12: one change per server across processes (GUI and maintenance window); a window starts no
                // server after its latest end. A server that already started finishes its packages.
                using var serverLock = IsDemo ? null : ServerLock.TryAcquire(job.Server.HostName);
                var jobBlock = !IsDemo && serverLock == null ? "anderer Lauf ändert diesen Server gerade (Wartungsfenster oder zweites Tool)"
                    : window != null && DateTime.Now > window.Window.LatestEnd ? "nach „Spätestens bis“ nicht mehr begonnen"
                    : null;
                var serverStarted = false;   // M9-12: first change on this server made
                foreach (var e in job.Items)
                {
                    if (jobBlock != null)
                    {
                        results.Add((job.Server, e, new InstallResult(false, false, null, "übersprungen: " + jobBlock, null, "-", TimeSpan.Zero) { Finished = DateTime.Now }));
                        Interlocked.Increment(ref done);
                        if (!IsDemo) AuditLog.Write($"{act}-skip", job.Server.Name, $"{e.AppId} {e.InstalledVersion} -> {e.LatestVersion}", "übersprungen", jobBlock);
                        continue;
                    }
                    if (ct.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref skippedByCancel);
                        if (!IsDemo) AuditLog.Write($"{act}-cancelled", job.Server.Name, $"{e.AppId} {e.InstalledVersion} -> {e.LatestVersion}", "nicht ausgeführt", "Abbruch vor dem Start");
                        continue;
                    }

                    p.Report($"{job.Server.Name}: {e.Name} …");
                    InstallResult res;
                    // A fault while preparing one package (installer file gone, …) becomes a failed result;
                    // it must not end the loop and lose the history of packages already run (review M6-03)
                    try
                    {
                    if (IsDemo)
                    {
                        await Task.Delay(600, CancellationToken.None);
                        var demoPkg = e.IsPackage ? PackageStore.FromUri(e.LatestUri) : null;
                        var demoCheck = demoPkg == null ? null : DemoData.PackageIntegrity(demoPkg);
                        res = demoCheck is { Ok: false }
                            ? new InstallResult(false, false, null, demoCheck.Summary, null, "-", TimeSpan.Zero)
                            : demoPkg != null
                                ? new InstallResult(true, false, 0, $"erfolgreich (Demo: Paketordner mit {demoPkg.Manifest.Files.Count} Dateien kopiert" +
                                    (demoPkg.Manifest.Transforms.Count > 0 ? $", TRANSFORMS={string.Join(";", demoPkg.Manifest.Transforms)}" : "") + ")",
                                    null, "Demo", TimeSpan.FromSeconds(1))
                                : new InstallResult(true, false, 0, "erfolgreich (Demo)", null, "Demo", TimeSpan.FromSeconds(1));
                    }
                    else if (InstFor(e) is { Path: not null } inst)
                    {
                        // Speicher erneut mit der echten Installer-Größe bewerten (vor dem Download war sie evtl. unbekannt)
                        var isPkg = _catalog.ById(e.AppId)?.SourceKind == "package";
                        // Fresh facts right before this package (review M6-02): an earlier package, a started
                        // program or a finished reboot must not be judged from the snapshot taken before the dialog
                        var fresh = await PreInstallCheck.CollectAsync(job.Server, DefFor(e)?.Processes ?? new List<string>(), _settings, _cred, CancellationToken.None);
                        if (rebootInRun.ContainsKey(job.Server) && fresh.Error == null)
                        {
                            fresh.RebootPending = true;
                            fresh.RebootReason = string.Join(", ", new[] { fresh.RebootReason, "voriges Paket in diesem Lauf verlangt Neustart" }.Where(x => !string.IsNullOrEmpty(x)));
                        }
                        var again = Decide(job.Server, e, isPkg ? SizeOf(e) : new FileInfo(inst.Path).Length, fresh);
                        // Cancel pressed during this last check: do not start the package (review M6-02, round 2)
                        if (ct.IsCancellationRequested && again.Install) again = new PreInstallDecision(false, "Abbruch vor dem Start", null);
                        // Own package: check every pinned hash again right before the copy to this server (M9-05)
                        // Package: checked again and staged to a private copy right before the copy to this server
                        var pkgCheck = isPkg && again.Install ? CheckPackage(e, job.Server.Name, stage: true) : null;
                        // M9-12: the staged package must be the one approved at planning (manifest with all file hashes,
                        // arguments, transforms); an edited or recreated version is not installed (review M9-11)
                        if (window != null && pkgCheck is { Ok: true, Package: { } stagedPkg }
                            && !string.Equals(MaintenanceWindowStore.ManifestDigest(stagedPkg.Manifest), window.Find(e)?.PackageDigest, StringComparison.OrdinalIgnoreCase))
                        {
                            PackageIntegrity.DeleteStage(stagedPkg.Folder);
                            pkgCheck = new PackageCheck(false, null, "Paket geändert seit der Planung – nicht installiert");
                        }
                        // M9-12: no first change on a server after the latest end; a server that started finishes
                        if (window != null && !serverStarted && DateTime.Now > window.Window.LatestEnd && again.Install)
                        {
                            if (pkgCheck is { Ok: true, Package: { } late }) PackageIntegrity.DeleteStage(late.Folder);
                            again = new PreInstallDecision(false, "nach „Spätestens bis“ nicht mehr begonnen", null);
                            pkgCheck = null;
                        }
                        // Cancel pressed during the package check or staging: do not start (review M6-02, round 3)
                        if (ct.IsCancellationRequested && again.Install)
                        {
                            if (pkgCheck is { Ok: true, Package: { } st }) PackageIntegrity.DeleteStage(st.Folder);
                            again = new PreInstallDecision(false, "Abbruch vor dem Start", null);
                            pkgCheck = null;
                        }
                        // The WinRM copy session repeats reboot, disk and process checks right before copying (M6-02, round 3)
                        var size = isPkg ? SizeOf(e) : new FileInfo(inst.Path).Length;
                        long needed;
                        try { needed = checked(Math.Max(0, size) * 3 + preOpt.MinFreeBytes); } catch (OverflowException) { needed = long.MaxValue; }
                        var guard = new InstallService.CopyGuard(!rebootAllowed.Contains(job.Server), needed, DefFor(e)?.Processes ?? new List<string>());
                        try
                        {
                            res = !again.Install
                                ? new InstallResult(false, false, null, "übersprungen: " + again.Reason, null, "-", TimeSpan.Zero)
                                : pkgCheck is { Ok: false }
                                    ? new InstallResult(false, false, null, pkgCheck.Text, null, "-", TimeSpan.Zero)
                                    : pkgCheck != null
                                        ? await _installer.InstallPackageAsync(job.Server, _catalog.ById(e.AppId)!, pkgCheck.Package!, _settings, _cred, CancellationToken.None, guard)
                                        : await _installer.InstallAsync(job.Server, EffectiveDef(e), inst.Path, _settings, _cred, CancellationToken.None, guard);
                            // History shows how the package was trusted: signer or unsigned approval (review M9-05)
                            if (pkgCheck is { Ok: true }) res = res with { Message = $"{res.Message} · {pkgCheck.Text}" };
                            // M9-12: the server counts as started only when an install was really attempted (re-review)
                            if (res.Method != "-") serverStarted = true;
                        }
                        finally
                        {
                            if (pkgCheck is { Ok: true, Package: { } staged }) PackageIntegrity.DeleteStage(staged.Folder);
                        }
                    }
                    else
                    {
                        res = new InstallResult(false, false, null, $"Kein Installer: {InstFor(e).Error}", null, "-", TimeSpan.Zero);
                    }

                    }
                    catch (Exception ex)
                    {
                        Log.Error($"Install {e.AppId} auf {job.Server.Name}: Vorbereitung fehlgeschlagen", ex);
                        res = new InstallResult(false, false, null, $"Vorbereitung fehlgeschlagen: {ex.Message}", null, "-", TimeSpan.Zero);
                    }

                    res = res with { Finished = DateTime.Now };
                    results.Add((job.Server, e, res));
                    if (res.RebootRequired) rebootInRun[job.Server] = true;
                    // M15-05: 1641 = the installer started the reboot itself; the window never adds a second one (final review)
                    if (res.RebootRequired && res.ExitCode != 1641 && window != null) lock (window.RebootNeeded) window.RebootNeeded.Add(job.Server.HostName);
                    Interlocked.Increment(ref done);
                    p.Report($"{job.Server.Name}: {e.Name} → {res.Message}");

                    if (!IsDemo)
                    {
                        // History is written after the rescan, with the verified state (M6-03)
                        AuditLog.Write(act, job.Server.Name, $"{e.AppId} {e.InstalledVersion} -> {e.LatestVersion}",
                            res.Success ? (res.RebootRequired ? "ok, Neustart nötig" : "ok") : "fehlgeschlagen",
                            $"{res.Method}, Exit {res.ExitCode?.ToString() ?? "-"}, {Path.GetFileName(installers.GetValueOrDefault((e.AppId!, RepoKey(e, rollback))).Path ?? "-")}: {res.Message}");
                        var level = res.Success ? "OK" : "FEHLER";
                        Log.Info($"Install {level} {job.Server.Name} {e.AppId} {e.InstalledVersion}->{e.LatestVersion} via {res.Method}: {res.Message}" +
                                 (res.Success || res.LogTail == null ? "" : " · " + InstallService.ErrorDigest(res.LogTail)));
                    }
                }
            });

            if (IsDemo)
            {
                foreach (var g in results.Where(r => r.Result.Success).GroupBy(r => r.Server))
                {
                    // Notepad++ "installs" with exit 0 but keeps the old version: shows "nicht bestätigt" (M6-03)
                    var updated = g.Key.Software.Select(sw =>
                    {
                        // A demo rollback (M6-07) is a copy of the row with the old version as target
                        var hit = g.FirstOrDefault(r => r.Entry == sw || (rollback && r.Entry.Name == sw.Name && r.Entry.InstalledVersion == sw.InstalledVersion)).Entry;
                        return hit != null && !sw.Name.StartsWith("Notepad++", StringComparison.OrdinalIgnoreCase)
                            ? new SoftwareEntry { Name = sw.Name, Publisher = sw.Publisher, InstalledVersion = rollback ? hit.LatestVersion : sw.LatestVersion,
                                                  LatestVersion = sw.LatestVersion, Architecture = sw.Architecture, RegistryKey = sw.RegistryKey }
                            : sw;
                    }).ToList();
                    // Package installs from the picker (M9-07): an update replaces the old row, only a new install adds one
                    // (review M9-07, round 2: no false F-05 duplicate in the demo)
                    foreach (var r in g.Where(r => !rollback && !g.Key.Software.Contains(r.Entry)))   // a demo rollback replaces its row (M6-07)
                    {
                        var row = new SoftwareEntry
                        {
                            Name = $"{r.Entry.Name} {r.Entry.LatestVersion}", Publisher = r.Entry.Publisher, InstalledVersion = r.Entry.LatestVersion,
                            LatestVersion = r.Entry.LatestVersion, AppId = r.Entry.AppId, IsPackage = r.Entry.IsPackage, LatestUri = r.Entry.LatestUri,
                            Category = SoftwareCategory.Checked, UpdateNote = "eigenes Paket (Demo)",
                        };
                        var rx = PackageStore.FromUri(r.Entry.LatestUri) is { } pvD ? PackageStatus.DetectRegex(pvD.Manifest) : null;
                        var old = r.Entry.InstalledVersion == null || rx == null ? -1
                            : updated.FindIndex(s => rx.IsMatch(s.Name) && s.InstalledVersion == r.Entry.InstalledVersion);
                        // The demo name must still match the detect pattern, or the package would look missing (review M9-07, round 3)
                        if (old >= 0 && r.Entry.InstalledVersion != null)
                            row = new SoftwareEntry
                            {
                                Name = updated[old].Name.Replace(r.Entry.InstalledVersion, r.Entry.LatestVersion ?? r.Entry.InstalledVersion),
                                Publisher = row.Publisher, InstalledVersion = row.InstalledVersion, LatestVersion = row.LatestVersion, AppId = row.AppId,
                                IsPackage = row.IsPackage, LatestUri = row.LatestUri, Category = row.Category, UpdateNote = row.UpdateNote,
                            };
                        if (rx != null && !rx.IsMatch(row.Name))
                            row = new SoftwareEntry
                            {
                                Name = r.Entry.Name, Publisher = row.Publisher, InstalledVersion = row.InstalledVersion, LatestVersion = row.LatestVersion,
                                AppId = row.AppId, IsPackage = row.IsPackage, LatestUri = row.LatestUri, Category = row.Category, UpdateNote = row.UpdateNote,
                            };
                        if (old >= 0) updated[old] = row; else updated.Add(row);
                    }
                    g.Key.ReplaceSoftware(updated);
                }
                RefreshViews();
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Installation abgebrochen, bevor ein Paket installiert wurde.";
            if (!IsDemo)
                foreach (var j in jobs)
                    foreach (var e in j.Items)
                        AuditLog.Write($"{act}-cancelled", j.Server.Name, $"{e.AppId} {e.InstalledVersion} -> {e.LatestVersion}", "nicht ausgeführt", "Abbruch beim Bereitstellen");
            return;
        }
        catch (Exception ex)
        {
            // Unexpected fault: still rescan and write the history of what already ran (below)
            Log.Error("Installationslauf mit Fehler beendet", ex);
            StatusText = $"Installationslauf mit Fehler beendet: {ex.Message}";
        }
        finally
        {
            EndCancelable();
            IsBusy = false;
        }

        // 3. Neu scannen und jedes Paket gegen das neue Inventar prüfen (M6-03)
        var touched = results.Where(r => r.Result.Success).Select(r => r.Server).Distinct().ToList();
        var scanBefore = touched.ToDictionary(s => s, s => s.LastScan);
        var verification = new Dictionary<(ServerInfo, SoftwareEntry), InstallVerification>();
        var olderLeft = new Dictionary<(ServerInfo, SoftwareEntry), List<string>>();   // F-05 warning, shown in the result (F-11 review)
        try
        {
            if (touched.Count > 0 && !IsDemo)
                await ScanAsync(touched, recheckAll: false);
        }
        finally
        {
            var histUser = _cred?.UserName ?? $"{Environment.UserDomainName}\\{Environment.UserName}";
            foreach (var r in results)
            {
                var rescanOk = IsDemo || (r.Server.LastScan != scanBefore.GetValueOrDefault(r.Server) && r.Server.ScanError == null);
                // Own packages are found by their detection regex (M9-07), vendor apps by the catalog match
                var pkgRx = r.Entry.IsPackage && PackageStore.FromUri(r.Entry.LatestUri) is { } pkgV ? PackageStatus.DetectRegex(pkgV.Manifest) : null;
                // DefFor: demo rows have no AppId (review M6-03)
                var targetId = DefFor(r.Entry)?.Id;
                List<SoftwareEntry> matches;
                InstallVerification v;
                try
                {
                    matches = r.Server.Software
                        .Where(s => pkgRx != null ? pkgRx.IsMatch(s.Name)
                            : targetId != null && (s.AppId == targetId || DefFor(s)?.Id == targetId))
                        .ToList();
                    var found = matches.Select(s => (s.InstalledVersion, s.Architecture));
                    v = InstallVerify.Evaluate(r.Result.Success, r.Result.RebootRequired, rescanOk, found,
                        rollback ? r.Entry.RollbackTarget ?? r.Entry.LatestVersion : r.Entry.LatestVersion, r.Entry.CompareParts, r.Entry.Architecture, exact: rollback || window != null);   // M9-12: exactly the approved version
                }
                catch (Exception ex)
                {
                    // e.g. a detection regex timeout: this result stays unconfirmed, the others are still written (review M6-03)
                    Log.Error($"Prüfung nach der Installation {r.Entry.AppId} auf {r.Server.Name} fehlgeschlagen", ex);
                    matches = new List<SoftwareEntry>();
                    v = r.Result.Success ? new InstallVerification(false, null, $"installiert, nicht bestätigt (Prüfung fehlgeschlagen: {ex.Message})")
                                         : new InstallVerification(null, null, "fehlgeschlagen");
                }
                // Owner rule F-05: report an old installation left next to the new one
                // F-05: report older versions of the app left next to the target (also parallel runtime lines; same-version rows are not reported)
                if (r.Result.Success && rescanOk && SideBySide.OlderLeft(matches, rollback ? r.Entry.RollbackTarget ?? r.Entry.LatestVersion : r.Entry.LatestVersion, r.Entry.CompareParts) is { Count: > 0 } older)
                {
                    v = v with { Text = v.Text + $" · alte Version noch vorhanden ({string.Join(", ", older)}, F-05)" };
                    olderLeft[(r.Server, r.Entry)] = older.Select(o => o ?? "?").ToList();
                }
                verification[(r.Server, r.Entry)] = v;
                if (IsDemo) continue;
                InstallHistory.Append(new InstallRecord
                {
                    Action = rollback ? "rollback" : null,   // M6-07
                    Time = r.Result.Finished ?? DateTime.Now,   // install end, not rescan end (review M6-04)
                    User = histUser,
                    Server = r.Server.Name,
                    AppId = r.Entry.AppId ?? "",
                    Software = r.Entry.Name,
                    FromVersion = r.Entry.InstalledVersion,
                    ToVersion = rollback ? RepoRetention.SplitKey(r.Entry.LatestVersion ?? "").Version : r.Entry.LatestVersion,   // F-08: version, not the repo folder
                    Installer = r.Entry.IsPackage ? PackageStore.FromUri(r.Entry.LatestUri)?.Folder
                        : r.Entry.AppId != null && r.Entry.LatestVersion != null ? DownloadService.FindCached(_settings, r.Entry.AppId, RepoKey(r.Entry, rollback)) : null,
                    Method = r.Result.Method,
                    ExitCode = r.Result.ExitCode,
                    Success = r.Result.Success,
                    RebootRequired = r.Result.RebootRequired,
                    Verified = v.Verified,
                    FoundVersion = v.FoundVersion,
                    Message = r.Result.Success ? $"{r.Result.Message} · {v.Text}" : r.Result.Message,
                    Seconds = Math.Round(r.Result.Duration.TotalSeconds, 1),
                });
                if (r.Result.Success)
                    AuditLog.Write($"{act}-verify", r.Server.Name, $"{r.Entry.AppId} -> {r.Entry.LatestVersion}", v.Label, v.Text);
            }
            ApplyHistoryReboot();   // the new 3010 records count right away (review M6-04)
        }

        // 4. Zusammenfassung: bestätigt / nicht bestätigt / fehlgeschlagen
        InstallVerification V((ServerInfo Server, SoftwareEntry Entry, InstallResult Result) r) =>
            verification.TryGetValue((r.Server, r.Entry), out var x) ? x : new InstallVerification(r.Result.Success ? false : null, null, r.Result.Message);
        if (window != null)
        {
            // M9-12: one line per item for the window's result file; "installed" only when the rescan confirmed it
            foreach (var r in results)
                window.Results.Add(WindowLine(window, r.Server, r.Entry,
                    V(r).Verified == true ? "installed" : r.Result.Message.StartsWith("übersprungen", StringComparison.Ordinal) ? "skipped" : "failed",
                    r.Result.Success ? V(r).Text : r.Result.Message));
            foreach (var x in skipped) window.Results.Add(WindowLine(window, x.Server, x.Entry, "skipped", x.Reason));
        }
        var ok = results.Count(r => V(r).Verified == true);
        var open = results.Count(r => V(r).Verified == false);
        var reboot = results.Where(r => r.Result.RebootRequired).Select(r => r.Server.Name).Distinct().ToList();
        var failed = results.Where(r => !r.Result.Success).ToList();
        StatusText = $"{(rollback ? "Rollback" : "Installation")}: {ok} bestätigt · {open} nicht bestätigt · {failed.Count} Fehler" +
                     (skippedByCancel > 0 ? $" · {skippedByCancel} wegen Abbruch nicht ausgeführt" : "") +
                     $" · Neustart nötig: {(reboot.Count == 0 ? "keiner" : string.Join(", ", reboot))}";

        // F-11: one group per reason (the reason once, the packages below), errors first
        var allServers = results.Select(r => r.Server.Name).Concat(skipped.Select(x => x.Server.Name)).ToList();
        var manyServers = allServers.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
        string Item(ServerInfo s, SoftwareEntry e, bool withTarget = true) =>
            (manyServers ? $"{s.Name}: " : "") + $"{e.Name} {e.InstalledVersion ?? "neu"}" + (withTarget ? $" → {e.LatestVersion}" : "");
        var lines = results.OrderBy(r => r.Server.Name).ThenBy(r => r.Entry.Name).Select(r =>
        {
            var v = V(r);
            return v.Verified switch
            {
                true when olderLeft.TryGetValue((r.Server, r.Entry), out var older) =>
                    new ResultLine(DialogTone.Warn, "Installiert, aber die alte Version ist noch vorhanden (F-05) – von Hand deinstallieren",
                        Item(r.Server, r.Entry) + $" · {r.Result.Method} · alt: {string.Join(", ", older)}"),
                true => new ResultLine(DialogTone.Ok, "Installiert und vom Neuscan bestätigt", Item(r.Server, r.Entry) + $" · {r.Result.Method}"),
                false => new ResultLine(DialogTone.Warn, "Installer meldet Erfolg, der Neuscan zeigt die Zielversion (noch) nicht", Item(r.Server, r.Entry) + $" · {v.Text}"),
                null => new ResultLine(DialogTone.Error, r.Result.Message, Item(r.Server, r.Entry) + (r.Result.Method is { Length: > 0 } m && m != "-" ? $" · {m}" : "")),
            };
        })
        // pre-check skips stay visible in the final summary (review M6-02)
        .Concat(skipped.Select(x => new ResultLine(DialogTone.Neutral, "Übersprungen: " + x.Reason, Item(x.Server, x.Entry))));
        var pills = new List<DialogPill> { new($"{ok} bestätigt", DialogTone.Ok) };
        if (open > 0) pills.Add(new($"{open} offen", DialogTone.Warn));
        if (olderLeft.Count > 0) pills.Add(new($"{olderLeft.Count} mit alter Version", DialogTone.Warn));
        if (failed.Count > 0) pills.Add(new($"{failed.Count} Fehler", DialogTone.Error));
        if (skipped.Count > 0) pills.Add(new($"{skipped.Count} übersprungen", DialogTone.Neutral));
        pills.Add(reboot.Count > 0 ? new($"Neustart nötig: {reboot.Count}", DialogTone.Warn) : new("kein Neustart nötig", DialogTone.Neutral));
        var notes = new List<(string, DialogTone)>();
        if (skippedByCancel > 0) notes.Add(($"Wegen Abbruch nicht ausgeführt: {skippedByCancel}", DialogTone.Warn));
        if (reboot.Count > 0) notes.Add(($"Neustart erforderlich (nicht ausgelöst): {string.Join(", ", reboot)}", DialogTone.Warn));
        if (failed.Count > 0) notes.Add(("Details mit MSI-Fehlernummern im Log (keine Log-Auszüge der Installer).", DialogTone.Neutral));
        Dialog.Show(new DialogContent
        {
            Title = rollback ? "Rollback abgeschlossen" : "Installation abgeschlossen",
            Subtitle = ResultGroups.Subtitle(allServers, results.Count + skipped.Count),
            Tone = ResultGroups.Overall(failed.Count, open + olderLeft.Count),
            Text = results.Count == 0 && skipped.Count == 0 ? "Nichts ausgeführt." : null,
            Pills = pills,
            Groups = ResultGroups.Group(lines),
            Notes = notes,
            LogPath = failed.Count > 0 ? Log.TodayFile : null,
        });
    }

    // ---------- Updates und Downloads ----------

    private async Task CheckUpdatesAsync()
    {
        IsBusy = true;
        var ct = BeginCancelable();
        ProgressMax = 1;
        ProgressValue = 0;
        try
        {
            // SQL Server: Build-Referenz (dbatools) – auch im Demo-Modus, sie ist öffentlich.
            StatusText = "Lade SQL-Server-Build-Referenz …";
            var sqlText = await _sqlBuilds.EnsureAsync(_settings, force: false, ct);
            _sqlBuilds.Apply(Servers);
            var sqlOutdated = Servers.SelectMany(s => s.SqlInstances).Count(i => i.Status is SqlStatus.Outdated or SqlStatus.Unsupported);
            var sqlSummary = $"{sqlText} · {sqlOutdated} SQL-Instanz(en) veraltet/ohne Support";

            // Supportende (endoflife.date) – öffentlich, auch im Demo-Modus
            StatusText = "Lade Supportende (endoflife.date) …";
            var eolText = await _eol.EnsureAsync(EolService.Needed(Servers, _catalog), _settings, force: false, ct);
            _eol.Apply(Servers, _catalog);
            var osEol = Servers.Count(s => s.OsEolReached);
            sqlSummary += $" · {eolText}" + (osEol > 0 ? $", {osEol} Server mit OS ohne Support" : "");

            if (IsDemo)
            {
                StatusText = "Demo-Modus: Software-Versionen aus Testdaten. " + sqlSummary;
                return;
            }

            var needed = UpdateMatcher.Needed(Servers, _catalog);
            if (needed.Count == 0)
            {
                if (await SaveAsync())
                    StatusText = $"Keine zugeordnete Software im Inventar. {sqlSummary}";
                return;
            }

            var custom = needed.Where(n => n.Def.SourceKind is not ("evergreen" or "winget")).ToList();
            if (custom.Count > 0)
            {
                StatusText = $"Frage Hersteller-Quellen ab ({custom.Count}) …";
                UpdateMatcher.Fill(_latest, await _webSources.QueryAsync(custom, _settings, ct));
            }

            var names = needed.Where(n => n.Def.SourceKind == "evergreen")
                .Select(n => n.Def.Evergreen).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            StatusText = $"Frage Evergreen ab ({names.Count} Apps) …";
            var result = names.Count > 0 ? await _evergreen.QueryAsync(names, _settings, ct) : new EvergreenQueryResult();
            if (result.ModuleError != null)
            {
                var moduleDir = EvergreenService.ResolvePath(_settings.EvergreenModulePath);
                Dialog.Warn(
                    "Das PowerShell-Modul Evergreen wurde nicht gefunden." + Environment.NewLine + Environment.NewLine +
                    "In Windows PowerShell auf diesem PC ausführen:" + Environment.NewLine +
                    "  Install-Module Evergreen -Scope CurrentUser" + Environment.NewLine + Environment.NewLine +
                    "oder in den Tool-Ordner speichern:" + Environment.NewLine +
                    $"  Save-Module Evergreen -Path \"{moduleDir}\"" + Environment.NewLine + Environment.NewLine +
                    $"Meldung: {result.ModuleError}" + Environment.NewLine + Environment.NewLine +
                    (_settings.UseWinget ? "Bis dahin wird, wo möglich, der winget-Katalog genutzt." : ""),
                    "Evergreen fehlt");
                Log.Error($"Evergreen-Modul fehlt: {result.ModuleError}");
                // weiter: alle Evergreen-Einträge gelten als fehlgeschlagen, winget springt ein
            }

            UpdateMatcher.Fill(_latest, needed, result);

            // winget: eigene Zuordnungen und Ersatz für Evergreen-Fehler
            var wingetText = await WingetPassAsync(needed, ct);
            _latest.Save();
            ApplyCatalog(Servers);
            var saved = await SaveAsync();

            var errors = needed.Count(n => _latest.Entries.TryGetValue(UpdateMatcher.Key(n.Def, n.Arch, n.Major), out var li) && li.Error != null);
            _lastCheckErrors = errors;   // M7-01: exit code of the command-line mode
            var outdated = Servers.Sum(s => s.OutdatedCount);
            if (saved) StatusText = $"Updates geprüft {DateTime.Now:HH:mm} (Evergreen {result.ModuleVersion}, Apps {result.CacheVersion}" +
                         $"{(result.CacheUpdated ? ", aktualisiert" : "")}) · {needed.Count - errors} ok · " +
                         $"{errors} Fehler (Tooltip in Spalte Status) · {outdated} veraltete Installationen" +
                         (result.CacheError != null ? $" · Update-Evergreen: {result.CacheError}" : "") +
                         (wingetText != null ? $" · {wingetText}" : "") +
                         $" · {sqlSummary}";
            Log.Info(StatusText);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Update-Prüfung abgebrochen.";
        }
        finally
        {
            try
            {
                ServersView.Refresh();
                RebuildSoftwareGroups();
                RefreshPackages();   // F-20: newest versions changed, the Pakete page compares against them
                ApplyHistoryReboot();   // review F-20: a scheduled run may have written new reboot records
            }
            finally
            {
                ProgressValue = 1;
                EndCancelable();
                IsBusy = false;
            }
        }
    }

    /// <summary>
    /// Fragt winget für Einträge mit "Source": "winget" ab und springt für Evergreen-Einträge ein,
    /// deren Abfrage fehlschlug (WingetId aus apps.json oder sichere automatische Zuordnung).
    /// </summary>
    private async Task<string?> WingetPassAsync(List<(AppDefinition Def, string? Arch, string? Major)> needed, CancellationToken ct)
    {
        if (!_settings.UseWinget) return null;

        var todo = new List<(string Key, string WingetId, string? Arch, bool Fallback)>();
        foreach (var (def, arch, major) in needed)
        {
            var key = UpdateMatcher.Key(def, arch, major);
            if (def.SourceKind == "winget")
            {
                todo.Add((key, EvergreenService.ResolveFilter(def.WingetId!, arch, major), arch, false));
            }
            else if (def.SourceKind == "evergreen" && _latest.Entries.TryGetValue(key, out var li) && li.Error != null)
            {
                // F-09: one fallback per installation architecture under its own key, never one shared installer
                foreach (var a in FallbackArchs(def, key))
                {
                    var id = def.WingetId != null ? EvergreenService.ResolveFilter(def.WingetId, a, major) : null;
                    todo.Add((UpdateMatcher.FallbackKey(key, a), id ?? "", a, true));
                }
            }
        }
        if (todo.Count == 0) return null;

        string indexText;
        try
        {
            StatusText = "Lade winget-Index …";
            indexText = await _winget.EnsureIndexAsync(_settings, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var t in todo.Where(t => !t.Fallback))
                _latest.Entries[t.Key] = new LatestInfo { Error = ex.Message };
            return $"winget: {ex.Message}";
        }

        int ok = 0, replaced = 0;
        foreach (var t in todo)
        {
            ct.ThrowIfCancellationRequested();
            var id = t.WingetId;
            if (id.Length == 0)
            {
                // Ersatz ohne WingetId: nur bei sicherer Zuordnung (ProductCode oder Name + Hersteller + Hauptversion)
                var appId = t.Key.Split('|')[0];
                var sample = Servers.SelectMany(s => s.Software).FirstOrDefault(sw => _catalog.MatchFor(sw.Name)?.Id == appId);
                var match = sample == null ? null : _winget.Find(sample).FirstOrDefault(m => m.Score >= MappingAssistant.AutoSelectScore);
                if (match == null) continue;
                id = match.Package.Id;
            }
            StatusText = $"winget: {id} …";
            // F-09 self-review: an old fallback must not stay valid when this run's fallback fails (Evergreen error stays visible)
            if (t.Fallback) _latest.Entries.Remove(t.Key);
            LatestInfo info;
            try
            {
                info = await _winget.ResolveAsync(_settings, id, t.Arch, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                info = new LatestInfo { Error = $"winget {id}: {ex.Message}" };
            }
            if (t.Fallback)
            {
                if (info.Error != null || info.Version == null) continue;   // Evergreen-Fehler bleibt sichtbar
                Log.Info($"winget ersetzt Evergreen-Fehler für {t.Key}: {id} {info.Version}");
                replaced++;
            }
            else if (info.Error == null) ok++;
            _latest.Entries[t.Key] = info;
        }
        return $"{indexText} · {ok} winget-Zuordnung(en) · {replaced} Evergreen-Fehler ersetzt";
    }

    /// <summary>F-09: architectures of the installations that share this Evergreen key (x64 when unknown).</summary>
    private List<string> FallbackArchs(AppDefinition def, string key) => Servers.SelectMany(s => s.Software)
        .Where(sw => _catalog.MatchFor(sw.Name)?.Id == def.Id
                     && string.Equals(UpdateMatcher.Key(def, sw.Architecture, UpdateMatcher.MajorOf(sw.InstalledVersion)), key, StringComparison.OrdinalIgnoreCase))
        .Select(sw => RepoRetention.ArchOf(sw.Architecture))
        .DefaultIfEmpty(RepoRetention.ArchOf(null))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>Zuordnungs-Assistent: Vorschläge für nicht zugeordnete Software, Ergebnis in apps.local.json.</summary>
    private async Task MapAsync()
    {
        var indexText = "winget aus (settings.json UseWinget)";
        if (_settings.UseWinget)
        {
            IsBusy = true;
            try
            {
                StatusText = "Lade winget-Index …";
                indexText = await _winget.EnsureIndexAsync(_settings, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Log.Error("winget-Index für den Assistenten nicht verfügbar", ex);
                indexText = $"winget nicht verfügbar: {ex.Message}";
            }
            finally
            {
                IsBusy = false;
            }
        }

        var rows = MappingAssistant.BuildRows(Servers, _settings.UseWinget && _winget.IsLoaded ? _winget : null);
        if (rows.Count == 0)
        {
            StatusText = "Keine nicht zugeordnete Software im Inventar.";
            return;
        }
        StatusText = $"Zuordnung: {rows.Count} offene Einträge · {indexText}";

        var w = new MappingWindow(rows, _winget, _settings, indexText) { Owner = Application.Current.MainWindow };
        if (w.ShowDialog() != true || w.Applied == 0) return;

        _catalog = AppCatalog.Load();
        ApplyCatalog(Servers);
        RefreshViews();
        Log.Info($"Zuordnungs-Assistent: {w.Applied} Einträge übernommen");
        IsBusy = true;
        try { await SaveAsync(); }
        finally { IsBusy = false; }
        await CheckUpdatesAsync();
    }

    private sealed record PackageCheck(bool Ok, PackageVersion? Package, string Text);

    /// <summary>Integrity of the package version behind an entry (M9-05); every check goes to the audit log.</summary>
    /// <param name="stage">true right before a copy to a server: the package is copied to a private staged folder
    /// and the result points there (review M9-05). The caller deletes it with PackageIntegrity.DeleteStage.</param>
    private static PackageCheck CheckPackage(SoftwareEntry e, string? server = null, bool stage = false)
    {
        var pv = PackageStore.FromUri(e.LatestUri);
        if (pv == null)
        {
            var missing = $"Paket gesperrt: {e.LatestUri ?? e.AppId} nicht (mehr) in Packages\\";
            AuditLog.Write("package-check", server, $"{e.AppId} {e.LatestVersion}", "gesperrt", missing);
            return new PackageCheck(false, null, missing);
        }
        // package.json is read again from disk: a withdrawn approval or edited hash counts now, not the cached copy
        var m = pv.Manifest;
        if (!PackageStore.IsDemo)
        {
            m = PackageStore.ReadManifest(pv.Folder, out var problem)!;
            if (m == null)
            {
                var text = $"Paket gesperrt: {problem}";
                AuditLog.Write("package-check", server, $"{pv.Manifest.Id} {pv.Manifest.Version}", "gesperrt", text);
                return new PackageCheck(false, null, text);
            }
        }
        var r = PackageIntegrity.Check(m, pv.Folder);
        var target = pv with { Manifest = m };
        var summary = r.Summary;
        if (r.Ok && stage && !PackageStore.IsDemo)
        {
            var staged = PackageIntegrity.Stage(m, pv.Folder, out var stageProblems);
            if (staged == null)
            {
                r = r with { Ok = false, Problems = stageProblems };
                summary = r.Summary;
            }
            else
            {
                // Hashes and signature again on the private copy: the logged signer belongs to the bytes that
                // are transferred, not to a live file that could be swapped in between (review M9-05, round 3)
                r = PackageIntegrity.Check(m, staged);
                summary = r.Summary;
                if (r.Ok) target = target with { Folder = staged };
                else PackageIntegrity.DeleteStage(staged);
            }
        }
        AuditLog.Write("package-check", server, $"{m.Id} {m.Version}", r.Ok ? "ok" : "gesperrt", summary);
        if (!r.Ok) Log.Error($"Paket {m.Id} {m.Version}: {string.Join("; ", r.Problems)}");
        return new PackageCheck(r.Ok, target, summary);
    }

    /// <summary>Catalog entry of an inventory row: by AppId, else by display name (demo rows have no AppId).</summary>
    private AppDefinition? DefFor(SoftwareEntry e) => _catalog.ById(e.AppId) ?? _catalog.MatchFor(e.Name);

    /// <summary>M6-08: the entry, or the installation it would update on this server, is on the unwanted list.</summary>
    /// <summary>M9-09: a new install (nothing installed yet) of software whose name the unwanted list matches.</summary>
    private bool NewAndBlocked(SoftwareEntry e) => e.InstalledVersion == null && !e.IsPackage && _catalog.BlockedFor(e.Name, e.Publisher) != null;

    private static bool HitsBlocked(ServerInfo s, SoftwareEntry e) =>
        e.Status == SoftwareStatus.Blocked || s.Software.Any(x => x.Status == SoftwareStatus.Blocked && SameInstallation(x, e));

    /// <summary>Same app on the server: same row, same app id, same display name or the package's detection pattern.</summary>
    internal static bool SameInstallation(SoftwareEntry installed, SoftwareEntry target)
    {
        if (ReferenceEquals(installed, target)) return true;
        if (!string.IsNullOrEmpty(target.AppId) && string.Equals(installed.AppId, target.AppId, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(installed.Name, target.Name, StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            return PackageStore.FromUri(target.LatestUri) is { } pv && PackageStatus.DetectRegex(pv.Manifest)?.IsMatch(installed.Name) == true;
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return true; }   // unsure = treat as the same app
    }

    /// <summary>Definition für die Installation: Silent aus winget, wenn apps.json keinen vorgibt.</summary>
    private AppDefinition EffectiveDef(SoftwareEntry e)
    {
        var def = _catalog.ById(e.AppId)!;
        return string.IsNullOrWhiteSpace(def.Silent) && !string.IsNullOrWhiteSpace(e.LatestSilent) ? def.WithSilent(e.LatestSilent) : def;
    }

    /// <summary>F-08: repo folder of the entry's installer (see <see cref="RepoRetention.InstallKey"/>).</summary>
    private string RepoKey(SoftwareEntry e, bool rollback) => RepoRetention.InstallKey(e, _catalog.ById(e.AppId), rollback);

    private async Task DownloadAsync(IEnumerable<SoftwareEntry> entries)
    {
        if (IsDemo)
        {
            StatusText = "Demo-Modus: keine echten Downloads.";
            return;
        }

        var jobs = entries
            .Where(e => e.AppId != null && e.LatestVersion != null && e.LatestUri != null)
            .GroupBy(e => (e.AppId!, RepoKey(e, false), e.LatestUri!))   // F-08: per architecture for {arch} apps
            .Select(g => g.First())
            .ToList();
        if (jobs.Count == 0)
        {
            StatusText = "Nichts herunterzuladen: keine veraltete, zugeordnete Software mit Download-URL ausgewählt.";
            return;
        }

        IsBusy = true;
        var ct = BeginCancelable();
        int ok = 0, cached = 0, failed = 0;
        var canceled = false;
        var messages = new List<(string Item, string Error)>();
        try
        {
            for (var i = 0; i < jobs.Count; i++)
            {
                var e = jobs[i];
                var label = $"[{i + 1}/{jobs.Count}] {e.AppId} {e.LatestVersion}";
                ProgressMax = 1000;
                ProgressValue = 0;
                StatusText = $"Lade {label} …";
                var progress = new Progress<(long Done, long? Total)>(p =>
                {
                    if (p.Total is long t && t > 0)
                    {
                        ProgressValue = (int)(p.Done * 1000 / t);
                        StatusText = $"Lade {label} … {p.Done / 1048576.0:0.0} / {t / 1048576.0:0.0} MB";
                    }
                    else
                    {
                        StatusText = $"Lade {label} … {p.Done / 1048576.0:0.0} MB";
                    }
                });

                try
                {
                    var r = await _download.DownloadAsync(_settings, e.AppId!, RepoKey(e, false), e.LatestUri!, e.LatestSha256, progress,
                        ct, allowUnsigned: _catalog.ById(e.AppId)?.AllowUnsigned ?? false, arch: e.Architecture, perArch: RepoRetention.PerArch(_catalog.ById(e.AppId), e));
                    if (r.FilePath == null)
                    {
                        failed++;
                        messages.Add((e.AppId + " " + e.LatestVersion, r.Error ?? ""));
                    }
                    else
                    {
                        if (r.FromCache) cached++; else ok++;
                        if (!r.FromCache)
                            AuditLog.Write("download", null, $"{e.AppId} {e.LatestVersion}", "ok", $"{Path.GetFileName(r.FilePath)} · {r.Signer ?? r.Note ?? "-"}");
                        if (r.Note != null) Log.Info($"Download {e.AppId} {e.LatestVersion}: {r.Note}");
                    }
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                    break;
                }
                catch (Exception ex)
                {
                    failed++;
                    messages.Add((e.AppId + " " + e.LatestVersion, ex.Message));
                    Log.Error($"Download {e.AppId} {e.LatestVersion} fehlgeschlagen", ex);
                }
            }
        }
        finally
        {
            EndCancelable();
            IsBusy = false;
        }

        _lastDownloadFailed = failed;   // M7-01: exit code of the command-line mode
        StatusText = (canceled ? "Downloads abgebrochen · " : "Downloads: ") +
                     $"{ok} neu · {cached} schon im Repo · {failed} Fehler · Repo: {DownloadService.RepoRoot(_settings)}";
        // Popup nur bei echten Fehlern. Hinweise (z. B. unsigniert, aber Prüfsumme ok) stehen im Log.
        if (messages.Count > 0)
            Dialog.Show(new DialogContent
            {
                Title = "Downloads fehlgeschlagen",
                Subtitle = $"{failed} Fehler · {ok} neu · {cached} schon im Repo",
                Tone = DialogTone.Warn,
                Groups = ResultGroups.Group(messages.Select(m => new ResultLine(DialogTone.Error, m.Error, m.Item))),
                LogPath = Log.TodayFile,
            });
    }

    private Task OpenRepoAsync()
    {
        var root = DownloadService.RepoRoot(_settings);
        System.IO.Directory.CreateDirectory(root);
        Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _cts?.Cancel();
        Interlocked.Increment(ref _packageRefresh);
        _inventory.Dispose();
        _download.Dispose();
        _installer.Dispose();
        _sqlBuilds.Dispose();
        _eol.Dispose();
        _cred?.Dispose();
    }
}
