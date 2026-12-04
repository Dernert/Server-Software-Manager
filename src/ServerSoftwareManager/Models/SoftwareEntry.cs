using System.Globalization;

namespace ServerSoftwareManager.Models;

public enum SoftwareStatus { Unknown, Current, Outdated, Ignored, Eol, Blocked }

/// <summary>Wie die Software geprüft wird.</summary>
public enum SoftwareCategory
{
    /// <summary>Keine Zuordnung und keine Kategorie in apps.json.</summary>
    Unmapped,
    /// <summary>Über Evergreen geprüft.</summary>
    Checked,
    /// <summary>Laufzeit/Bestandteil (VC++, SQL-Komponenten …), wird mit der Anwendung aktualisiert.</summary>
    Component,
    /// <summary>Wird anders aktualisiert (Veeam-Server, AV-Konsole, Click-to-Run …).</summary>
    Managed,
    /// <summary>Ohne Hersteller-Support.</summary>
    Eol,
}

public sealed class SoftwareEntry : ObservableObject
{
    public required string Name { get; init; }
    public string? Publisher { get; init; }
    public string? InstalledVersion { get; init; }
    public string? Architecture { get; init; }

    /// <summary>Registry-Format yyyyMMdd.</summary>
    public string? InstallDate { get; init; }

    public string? UninstallString { get; init; }
    public string? QuietUninstallString { get; init; }
    public string? RegistryKey { get; init; }

    /// <summary>Zweite Zeile in der Tabelle: Hersteller und Installationsdatum.</summary>
    public string SubText => string.Join(" · ", new[] { Publisher, InstallDateText.Length > 0 ? "installiert " + InstallDateText : null }
        .Where(x => !string.IsNullOrWhiteSpace(x)));

    public string InstallDateText =>
        InstallDate != null && DateTime.TryParseExact(InstallDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("dd.MM.yyyy")
            : "";

    /// <summary>Zuordnung aus apps.json (null = nicht zugeordnet).</summary>
    public string? AppId { get; set; }

    /// <summary>Nur die ersten N Zahlenblöcke vergleichen (aus apps.json).</summary>
    public int? CompareParts { get; set; }

    /// <summary>Nur Versionsprüfung, Installation nicht über das Tool.</summary>
    public bool CheckOnly { get; set; }

    public SoftwareCategory Category { get; set; }

    /// <summary>Kategorie vor der Einstufung "ohne Support" durch EolService (null = nicht von dort gesetzt).</summary>
    public SoftwareCategory? EolCategoryBefore { get; set; }

    public string? LatestUri { get; set; }
    public string? LatestSha256 { get; set; }

    /// <summary>M9-09: architecture of the resolved installer when the source says it (winget), else null.</summary>
    public string? LatestArch { get; set; }

    /// <summary>M9-09: the latest version came from winget (own source or Evergreen fallback).</summary>
    public bool LatestFromWinget { get; set; }

    /// <summary>Rollback (M6-07): the exact version the registry showed before the update; verified in full after the run.</summary>
    public string? RollbackTarget { get; set; }

    /// <summary>Silent-Parameter aus winget, falls apps.json keinen vorgibt.</summary>
    public string? LatestSilent { get; set; }

    private string? _updateNote;
    /// <summary>Erklärung zum Versionsstatus (Tooltip), z. B. "keine Zuordnung in apps.json".</summary>
    public string? UpdateNote { get => _updateNote; set { if (Set(ref _updateNote, value)) OnPropertyChanged(nameof(NoteText)); } }

    private Services.EolInfo? _eol;
    /// <summary>Supportstand laut endoflife.date (apps.json "Eol"), null = keine Zuordnung oder noch nicht geladen.</summary>
    public Services.EolInfo? Eol
    {
        get => _eol;
        set
        {
            if (!Set(ref _eol, value)) return;
            OnPropertyChanged(nameof(NoteText));
            OnPropertyChanged(nameof(SupportText));
            OnPropertyChanged(nameof(EolSoon));
        }
    }

    /// <summary>Supportende als Datum für die Tabelle ("–" ohne Zuordnung).</summary>
    // The effective flag wins over a release record that still says "open" (review F-02, round 2)
    public string SupportText => SupportEnded && Eol?.Reached(DateTime.Today) != true
        ? "beendet"   // source stays in the tooltip (rule, Evergreen or endoflife.date), not in the cell (review F-02, round 3)
        : Eol?.DateText ?? "–";

    /// <summary>Support endet innerhalb der Warnfrist (EolWarnDays).</summary>
    /// <summary>Reason from the matching "Blocked" rule (M6-08); null = not on the list.</summary>
    public string? BlockedReason { get; set; }

    public bool EolSoon => Eol?.Soon(DateTime.Today, Services.EolService.WarnDays) == true;

    /// <summary>Tooltip: Supportstand, dann Versionshinweis.</summary>
    public string? NoteText => (BlockedReason != null ? "unerwünscht: " + BlockedReason + " · " : "") + (Eol == null ? UpdateNote
        : Eol.Describe(DateTime.Today) + (string.IsNullOrEmpty(UpdateNote) ? "" : " · " + UpdateNote))
        + (OnlyNewLine ? $" · {LatestVersion} ist eine neue Hauptversion: Umstieg manuell planen" : "");

    private string? _latestVersion;
    public string? LatestVersion
    {
        get => _latestVersion;
        set
        {
            if (!Set(ref _latestVersion, value)) return;
            RefreshStatus();
        }
    }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    /// <summary>Latest version belongs to the installed release line (no switch to a new major line).</summary>
    private bool InSameLine => Eol == null
        ? Services.EolService.SameMajor(InstalledVersion, LatestVersion)   // Evergreen "eol" without cycle data (review F-02)
        : Services.EolService.InLine(Eol.Release.Name, InstalledVersion, LatestVersion);

    /// <summary>Support ended and the only newer version is in another release line.</summary>
    private bool OnlyNewLine => SupportEnded && !InSameLine && !string.IsNullOrWhiteSpace(LatestVersion)
        && Services.VersionUtil.Compare(InstalledVersion, LatestVersion, CompareParts) < 0;

    /// <summary>Support of this release line has ended (endoflife.date, Evergreen or a user rule), whatever the status.</summary>
    public bool SupportEnded => Category == SoftwareCategory.Eol;

    public SoftwareStatus Status
    {
        get
        {
            // Unwanted software wins over every other status (M6-08)
            if (BlockedReason != null) return SoftwareStatus.Blocked;
            if (Category is SoftwareCategory.Component or SoftwareCategory.Managed) return SoftwareStatus.Ignored;
            var known = !string.IsNullOrWhiteSpace(LatestVersion) && !string.IsNullOrWhiteSpace(InstalledVersion);
            var newer = known && Services.VersionUtil.Compare(InstalledVersion, LatestVersion, CompareParts) < 0;
            // Support end is a warning, not a stop: a newer build of the same line is still offered (F-02)
            if (Category == SoftwareCategory.Eol) return newer && InSameLine ? SoftwareStatus.Outdated : SoftwareStatus.Eol;
            if (!known) return SoftwareStatus.Unknown;
            return newer ? SoftwareStatus.Outdated : SoftwareStatus.Current;
        }
    }

    public void RefreshStatus()
    {
        OnPropertyChanged(nameof(Category));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(SupportEnded));
        OnPropertyChanged(nameof(SupportText));
        OnPropertyChanged(nameof(NoteText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(CanDownload));
    }

    public string StatusText => Status switch
    {
        SoftwareStatus.Current => "aktuell",
        SoftwareStatus.Outdated => CheckOnly ? "veraltet (manuell)" : "veraltet",
        SoftwareStatus.Eol => "ohne Support",
        SoftwareStatus.Blocked => "unerwünscht",
        SoftwareStatus.Ignored => Category == SoftwareCategory.Component ? "Komponente" : "extern verwaltet",
        _ => Category == SoftwareCategory.Unmapped ? "nicht zugeordnet" : "unbekannt",
    };

    /// <summary>Download über das Tool erlaubt (apps.json "Download", Standard true).</summary>
    public bool Downloadable { get; set; }

    /// <summary>Own package (Source "package"): installed from Packages\ after the integrity check, never downloaded (M9-06).</summary>
    public bool IsPackage { get; set; }

    /// <summary>Über das Tool installierbar.</summary>
    public bool CanUpdate => Status == SoftwareStatus.Outdated && !CheckOnly && (Downloadable || IsPackage) && SideBySideBlock == null;

    /// <summary>F-05: why the update is not offered (new major would install next to the old one), else null.</summary>
    public string? SideBySideBlock { get; set; }

    /// <summary>Neuere Version kann ins Repo geladen werden (auch bei CheckOnly, für manuelle Installation).</summary>
    public bool CanDownload => Status == SoftwareStatus.Outdated && Downloadable && !IsPackage && LatestUri != null;   // packages are local (review M9-01)
}
