using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows.Data;
using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.ViewModels;

/// <summary>One server in "Installieren auf …" (M9-07, mockup M9-03 board 3).</summary>
public sealed class PackageTargetRow : ObservableObject
{
    public ServerInfo Server { get; }
    public PackageServerStatus State { get; }
    public bool Reachable { get; }

    /// <summary>Version of the package that would be installed (for the F-05 major check).</summary>
    public string? TargetVersion { get; }

    /// <summary>M9-09: extra reason from the caller (catalog app: current, not updatable); checked after reachability.</summary>
    private readonly string? _extraBlock;

    public PackageTargetRow(ServerInfo server, PackageServerStatus state, bool reachable, string? targetVersion = null, string? extraBlock = null)
    {
        Server = server;
        _extraBlock = extraBlock;
        State = state;
        Reachable = reachable;
        TargetVersion = targetVersion;
        // Preselect outdated servers only; new installs are always a conscious choice
        _isSelected = Selectable && state.State == PackageState.Outdated;
    }

    public string Name => Server.Name;
    public string Ou => Server.Container ?? "";
    public string StateText => State.Text;

    /// <summary>ok | warn | neu (colour of the "Stand" column).</summary>
    public string StateKind => State.State switch
    {
        PackageState.Outdated => "warn",
        PackageState.Current => "ok",
        _ => "neu",
    };

    public string WayText => !Reachable ? "offline" : Server.Status switch
    {
        ServerStatus.WinRm => "WinRM",
        ServerStatus.RpcSmb => "PsExec",
        _ => LocalHost.IsLocal(Server.HostName) ? "Lokal" : "–",
    };

    /// <summary>Owner rule F-05: two installations of the app on a server block another install until one is removed.</summary>
    public string? BlockReason => !Reachable ? "nicht wählbar: nicht erreichbar"
        : State.BlockedReason != null ? $"nicht wählbar: unerwünscht ({State.BlockedReason})"   // M6-08
        : _extraBlock != null ? "nicht wählbar: " + _extraBlock
        : State.Duplicate ? "nicht wählbar: mehrere Installationen – erst bereinigen (F-05)"
        : State.State == PackageState.Unknown ? "nicht wählbar: noch nicht gescannt"
        // A failed last scan: the inventory may be stale (review M9-07, round 2)
        : Server.ScanError != null ? "nicht wählbar: letzter Scan fehlgeschlagen – erst neu scannen"
        // Old inventory: the package may have been installed meanwhile outside the tool (review M9-07, round 3)
        : Server.LastScan is DateTime ls && DateTime.Now - ls > MaxScanAge ? $"nicht wählbar: Scan älter als {MaxScanAge.TotalHours:0} h – erst neu scannen"
        // F-05 before M6-06: a new major line may install next to the old one, so it is blocked until uninstall exists
        : State.State is PackageState.Outdated or PackageState.Current && TargetVersion != null   // also a higher installed major (round 3)
          && UpdateMatcher.MajorOf(InstallVerify.Normalize(State.Version)) != UpdateMatcher.MajorOf(InstallVerify.Normalize(TargetVersion))
            ? "nicht wählbar: neue Hauptversion – alte Version bliebe evtl. daneben (F-05, braucht Deinstallation M6-06)"
        : null;

    /// <summary>Inventory older than this is not trusted for a rollout decision.</summary>
    public static TimeSpan MaxScanAge { get; set; } = TimeSpan.FromHours(24);

    public bool Selectable => BlockReason == null;

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set { if (Set(ref _isSelected, value && Selectable)) SelectionChanged?.Invoke(); } }

    public event Action? SelectionChanged;

    private string _checkText = "";
    /// <summary>Pre-install check result (M6-02) or the block reason.</summary>
    public string CheckText { get => BlockReason ?? _checkText; set { if (Set(ref _checkText, value)) OnPropertyChanged(nameof(CheckKind)); } }

    private bool? _checkOk;
    public bool? CheckOk { get => _checkOk; set { if (Set(ref _checkOk, value)) OnPropertyChanged(nameof(CheckKind)); } }

    /// <summary>ok | warn | err | neu.</summary>
    public string CheckKind => BlockReason != null ? "neu" : CheckOk switch { true => _checkText.Contains("nicht prüfbar") ? "warn" : "ok", false => "err", null => "neu" };
}

/// <summary>State of the "Installieren auf …" dialog: filter, chips, selection, pre-check per server.</summary>
public sealed class PackageInstallViewModel : ObservableObject
{
    /// <summary>Own package (M9-07); null for a catalog app (M9-09).</summary>
    public PackageVersion? Package { get; }
    public ObservableCollection<PackageTargetRow> Rows { get; } = new();
    public ICollectionView View { get; }

    private readonly string _name, _version;

    /// <summary>M9-09: installer size for the pre-check when there is no package folder (repo file, 0 = unknown).</summary>
    public long InstallerBytes { get; init; }

    public PackageInstallViewModel(PackageVersion package, IEnumerable<PackageTargetRow> rows)
        : this(package.Manifest.Name, package.Manifest.Version, rows) => Package = package;

    /// <summary>M9-09: catalog app (vendor installer from the repo or its source).</summary>
    public PackageInstallViewModel(string name, string version, IEnumerable<PackageTargetRow> rows)
    {
        _name = name;
        _version = version;
        foreach (var r in rows.OrderBy(r => r.State.State switch { PackageState.Outdated => 0, PackageState.Missing => 1, PackageState.Current => 2, _ => 3 })
                     .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            r.SelectionChanged += () => OnPropertyChanged(nameof(FooterText));
            Rows.Add(r);
        }
        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = o => o is PackageTargetRow r && Matches(r);
    }

    public string Title => $"{_name} {_version} – installieren auf …";

    private string _filter = "";
    public string Filter { get => _filter; set { if (Set(ref _filter, value)) View.Refresh(); } }

    private PackageState? _stateFilter;
    /// <summary>Chip filter: null = all.</summary>
    public PackageState? StateFilter
    {
        get => _stateFilter;
        set
        {
            if (!Set(ref _stateFilter, value)) return;
            View.Refresh();
            foreach (var n in new[] { nameof(IsOutdatedChip), nameof(IsMissingChip), nameof(IsCurrentChip) }) OnPropertyChanged(n);
        }
    }

    public bool IsOutdatedChip { get => StateFilter == PackageState.Outdated; set => StateFilter = value ? PackageState.Outdated : null; }
    public bool IsMissingChip { get => StateFilter == PackageState.Missing; set => StateFilter = value ? PackageState.Missing : null; }
    public bool IsCurrentChip { get => StateFilter == PackageState.Current; set => StateFilter = value ? PackageState.Current : null; }

    public string OutdatedChip => $"Veraltet ({Rows.Count(r => r.State.State == PackageState.Outdated)})";
    public string MissingChip => $"Fehlt ({Rows.Count(r => r.State.State == PackageState.Missing)})";
    public string CurrentChip => $"Aktuell ({Rows.Count(r => r.State.State == PackageState.Current)})";

    private bool Matches(PackageTargetRow r)
    {
        if (StateFilter != null && r.State.State != StateFilter) return false;
        if (string.IsNullOrWhiteSpace(Filter)) return true;
        var f = Filter.Trim();
        return r.Name.Contains(f, StringComparison.OrdinalIgnoreCase) || r.Ou.Contains(f, StringComparison.OrdinalIgnoreCase)
               || (r.Server.OperatingSystem ?? "").Contains(f, StringComparison.OrdinalIgnoreCase)
               || (r.Server.SysInfo?.Features?.Any(x => (x.DisplayName ?? x.Name).Contains(f, StringComparison.OrdinalIgnoreCase)) ?? false);
    }

    /// <summary>Selected and still choosable at submit time (scan age can run out while the dialog is open, review M9-09).</summary>
    public IEnumerable<PackageTargetRow> Selected => Rows.Where(r => r.IsSelected && r.Selectable);

    public string FooterText
    {
        get
        {
            var sel = Selected.ToList();
            var skip = sel.Count(r => r.CheckOk == false);
            return $"{sel.Count - skip} werden installiert · {skip} übersprungen · Bestätigung folgt (Standard: Nein)";
        }
    }

    public void SelectVisible(bool on)
    {
        foreach (var r in View.Cast<PackageTargetRow>()) r.IsSelected = on;
    }

    public void RefreshFooter() => OnPropertyChanged(nameof(FooterText));
}
