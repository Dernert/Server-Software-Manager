using System.Text.Json.Serialization;

namespace ServerSoftwareManager.Models;

/// <summary>Missing Windows updates of one server (M15-01): last search result.</summary>
public sealed class UpdateSnapshot
{
    public DateTime Collected { get; set; }

    /// <summary>"WinRM" or "Lokal".</summary>
    public string? Method { get; set; }

    /// <summary>"WSUS", "Microsoft Update" or "Windows Update" (as configured on the server, never changed).</summary>
    public string? Source { get; set; }

    /// <summary>WSUS address from the policy, when the source is WSUS.</summary>
    public string? WsusServer { get; set; }

    /// <summary>Duration of the search on the server, seconds.</summary>
    public double Seconds { get; set; }

    public List<MissingUpdate> Updates { get; set; } = new();

    /// <summary>Error of the whole search (German hint). Updates then hold the older result, see <see cref="DataFrom"/>.</summary>
    public string? Error { get; set; }

    /// <summary>Search finished with errors (WUA result "succeeded with errors"): the list may be incomplete.</summary>
    public string? Warning { get; set; }

    /// <summary>On error: time of the older result still shown (null = none).</summary>
    public DateTime? DataFrom { get; set; }

    /// <summary>
    /// A usable result: a successful search, or a failed one that keeps an older result (DataFrom set, also an empty list).
    /// A failed first search has no data: counts are unknown, not zero (review M15-02).
    /// </summary>
    [JsonIgnore] public bool HasData => Error == null || DataFrom != null;

    /// <summary>Time of the data shown: the search itself, or the older result kept after a failed attempt.</summary>
    [JsonIgnore] public DateTime? DataTime => Error == null ? Collected : DataFrom;

    [JsonIgnore] public int SecurityCount => Updates.Count(u => u.IsSecurity);
    [JsonIgnore] public int CriticalCount => Updates.Count(u => u.Severity is "Critical");
    [JsonIgnore] public bool RebootLikely => Updates.Any(u => u.RebootRequired);

    /// <summary>
    /// "Quelle WSUS (http://wsus:8530) · gesucht 27.11. 15:34 · 48 s · WinRM"; after a failed attempt the data time and the
    /// attempt time are named apart (review M15-02).
    /// </summary>
    [JsonIgnore]
    public string HeaderText =>
        $"Quelle {Source ?? "unbekannt"}" + (WsusServer != null ? $" ({WsusServer})" : "") +
        (Error == null
            ? $" · gesucht {Collected:dd.MM. HH:mm}" + (Seconds > 0 ? $" · {Math.Round(Seconds)} s" : "") + $" · {Method}"
            : (DataFrom is DateTime d ? $" · Stand {d:dd.MM. HH:mm}" : " · keine Daten") + $" · letzter Versuch {Collected:dd.MM. HH:mm} fehlgeschlagen");
}

public sealed class MissingUpdate : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private bool? _selected;

    /// <summary>Check box in the tab (M15-03). Not stored; security updates are preselected.</summary>
    [JsonIgnore]
    public bool Selected
    {
        get => _selected ?? IsSecurity;
        set
        {
            if (Selected == value && _selected != null) return;
            _selected = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Selected)));
        }
    }

    /// <summary>Has a valid WUA update ID: only these can be installed.</summary>
    [JsonIgnore] public bool CanInstall => Services.UpdateInstallService.IsValidUpdateId(UpdateId);

    /// <summary>"KB5041578" or empty (some definition updates have no KB).</summary>
    public string Kb { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>German classification name derived from the category ID (see WindowsUpdateService.Classify).</summary>
    public string Classification { get; set; } = "";

    /// <summary>Category IDs as reported by WUA (classification and product).</summary>
    public List<string> CategoryIds { get; set; } = new();

    /// <summary>MSRC severity: Critical, Important, Moderate, Low or null.</summary>
    public string? Severity { get; set; }

    public long SizeBytes { get; set; }
    public DateTime? Released { get; set; }

    /// <summary>InstallationBehavior.RebootBehavior is not "never".</summary>
    public bool RebootRequired { get; set; }

    /// <summary>Update ID (GUID) from WUA, needed later to install exactly this update (M15-03).</summary>
    public string? UpdateId { get; set; }

    public bool IsSecurity { get; set; }

    // ---------- display (M15-02) ----------
    [JsonIgnore] public string ClassText => Services.WindowsUpdateService.ShortClass(Classification);
    [JsonIgnore] public string SeverityText => Services.WindowsUpdateService.SeverityText(Severity);
    /// <summary>MaxDownloadSize is the largest possible package, hence "bis zu".</summary>
    [JsonIgnore] public string SizeText => Services.WindowsUpdateService.SizeText(SizeBytes);
    /// <summary>WUA only says "may need a reboot" (RebootBehavior not "never"), so "möglich" (review M15-02).</summary>
    [JsonIgnore] public string RebootText => RebootRequired ? "Neustart möglich" : "";
}
