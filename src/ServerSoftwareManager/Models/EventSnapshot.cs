using System.Text.Json.Serialization;

namespace ServerSoftwareManager.Models;

/// <summary>Ereignisprotokolle eines Servers (M18): letzter Stand, gruppiert nach Protokoll + Quelle + ID.</summary>
public sealed class EventSnapshot
{
    public DateTime Collected { get; set; }

    /// <summary>"WinRM", "RPC" oder "Lokal".</summary>
    public string? Method { get; set; }

    public int Days { get; set; }

    /// <summary>Bei Fehler: Stand der weiter angezeigten älteren Daten (null = keine alten Daten).</summary>
    public DateTime? DataFrom { get; set; }

    public List<EventLogSummary> Logs { get; set; } = new();
    public List<EventGroup> Groups { get; set; } = new();

    /// <summary>Fehler beim Lesen (ganzer Server). Fehler einzelner Protokolle stehen in Logs.</summary>
    public string? Error { get; set; }
}

public sealed class EventLogSummary
{
    public string Log { get; set; } = "";

    /// <summary>Grund für das Lesen: "Standard", "Sicherheit" oder die Rolle (z. B. "AD-Domain-Services").</summary>
    public string? Reason { get; set; }

    public int Critical { get; set; }
    public int Errors { get; set; }
    public int Warnings { get; set; }

    /// <summary>Treffer im Security-Protokoll (ausgewählte IDs).</summary>
    public int Audit { get; set; }

    /// <summary>MaxEvents erreicht: es gibt mehr Einträge als gelesen.</summary>
    public bool Truncated { get; set; }

    public string? Error { get; set; }

    /// <summary>Per Rauschfilter ausgeblendete Einträge je Stufe (Index = Level 0..3), beim Anzeigen gesetzt.</summary>
    [JsonIgnore]
    public int[] Hidden { get; set; } = new int[4];

    private int Shown(int count, int level) => Math.Max(0, count - Hidden[level]);

    [JsonIgnore]
    public string Text => Error != null ? $"{Log}: {Error}"
        : $"{Log}: " + string.Join(" · ", new[]
          {
              Shown(Critical, 1) > 0 ? $"{Shown(Critical, 1)} kritisch" : null,
              Shown(Errors, 2) > 0 ? $"{Shown(Errors, 2)} Fehler" : null,
              Shown(Warnings, 3) > 0 ? $"{Shown(Warnings, 3)} Warnungen" : null,
              Shown(Audit, 0) > 0 ? $"{Shown(Audit, 0)} Sicherheit" : null,
          }.Where(x => x != null).DefaultIfEmpty("keine Einträge"))
          + (Hidden.Sum() > 0 ? $" ({Hidden.Sum()} ausgeblendet)" : "") + (Truncated ? " (gekürzt)" : "");

    [JsonIgnore]
    public bool HasCritical => Shown(Critical, 1) > 0;

    [JsonIgnore]
    public bool HasErrors => Shown(Critical, 1) + Shown(Errors, 2) > 0;
}

public sealed class EventGroup
{
    public string Log { get; set; } = "";
    public string Provider { get; set; } = "";
    public int Id { get; set; }

    /// <summary>1 kritisch, 2 Fehler, 3 Warnung, 0 Sicherheit (Security-Protokoll).</summary>
    public int Level { get; set; }

    public int Count { get; set; }
    public DateTime? First { get; set; }
    public DateTime? Last { get; set; }

    /// <summary>Text des neuesten Eintrags, gekürzt.</summary>
    public string? Message { get; set; }

    /// <summary>Per Rauschfilter ausgeblendet (wird beim Anzeigen gesetzt, nicht gespeichert).</summary>
    [JsonIgnore]
    public bool Ignored { get; set; }

    [JsonIgnore]
    public string LevelText => Level switch
    {
        1 => "kritisch",
        2 => "Fehler",
        3 => "Warnung",
        0 => "Sicherheit",
        _ => "Info",
    };

    [JsonIgnore]
    public string MessageShort
    {
        get
        {
            var m = (Message ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            while (m.Contains("  ")) m = m.Replace("  ", " ");
            return m.Length > 160 ? m[..160] + " …" : m;
        }
    }
}
