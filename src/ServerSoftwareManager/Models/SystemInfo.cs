using System.Text.Json.Serialization;

namespace ServerSoftwareManager.Models;

/// <summary>Serverdoku aus dem Scan (M8). Wird 1:1 als JSON gespeichert.</summary>
public sealed class SystemInfo
{
    public DateTime Collected { get; set; }

    /// <summary>"WinRM" (vollständig) oder "Remote-Registry" (nur OS-Build und SQL).</summary>
    public string? Source { get; set; }

    // Betriebssystem
    public string? OsCaption { get; set; }
    public string? OsDisplayVersion { get; set; }
    public string? OsBuild { get; set; }
    public int? Ubr { get; set; }
    public DateTime? OsInstallDate { get; set; }
    public DateTime? LastBoot { get; set; }

    // Hardware
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? Serial { get; set; }
    public string? CpuName { get; set; }
    public int? CpuSockets { get; set; }
    public int? CpuCores { get; set; }
    public int? CpuLogical { get; set; }
    public long? RamBytes { get; set; }
    public List<DiskInfo>? Disks { get; set; }

    // Patchstand
    public List<HotfixInfo>? Hotfixes { get; set; }
    public List<string>? RebootReasons { get; set; }

    // Rollen und Dienste
    public List<FeatureInfo>? Features { get; set; }
    public List<ServiceInfo>? StoppedAutoServices { get; set; }
    public List<ServiceInfo>? WatchedServices { get; set; }

    // SQL Server
    public List<SqlInstance>? SqlInstances { get; set; }

    /// <summary>Teilfehler beim Erfassen (z. B. Get-WindowsFeature nicht verfügbar).</summary>
    public List<string>? Warnings { get; set; }

    // ---------- abgeleitet ----------

    [JsonIgnore]
    public string OsBuildText => OsBuild == null ? "–" : Ubr is int u ? $"{OsBuild}.{u}" : OsBuild;

    [JsonIgnore]
    public bool IsVirtual => VirtualPlatform != null;

    [JsonIgnore]
    public string? VirtualPlatform
    {
        get
        {
            var s = $"{Manufacturer} {Model}".ToLowerInvariant();
            if (s.Contains("vmware")) return "VMware";
            if (s.Contains("virtual machine") && s.Contains("microsoft")) return "Hyper-V";
            if (s.Contains("qemu") || s.Contains("kvm")) return "KVM/QEMU";
            if (s.Contains("xen")) return "Xen";
            if (s.Contains("virtualbox")) return "VirtualBox";
            if (s.Contains("amazon ec2")) return "AWS";
            if (s.Contains("google compute")) return "GCP";
            if (s.Contains("nutanix") || s.Contains("ahv")) return "Nutanix";
            return null;
        }
    }

    [JsonIgnore]
    public string PlatformText => Manufacturer == null ? "–" : IsVirtual ? $"VM ({VirtualPlatform})" : "physisch";

    [JsonIgnore]
    public string CpuText => CpuName == null ? "–"
        : $"{CpuName.Trim()} · {CpuSockets ?? 1}× socket · {CpuCores} cores · {CpuLogical} threads";

    [JsonIgnore]
    public string RamText => RamBytes is long r ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r / 1073741824.0:0.#} GB") : "–";

    [JsonIgnore]
    public TimeSpan? Uptime => LastBoot is DateTime b ? Collected - b : null;

    [JsonIgnore]
    public string UptimeText => Uptime is TimeSpan u
        ? u.TotalDays >= 1 ? $"{(int)u.TotalDays} days {u.Hours} h" : $"{u.Hours} h {u.Minutes} min"
        : "–";

    [JsonIgnore]
    public DateTime? LastPatch => Hotfixes?.Where(h => h.InstalledOn != null).Max(h => h.InstalledOn);

    [JsonIgnore]
    public int? DaysSincePatch => LastPatch is DateTime d ? (int)(DateTime.Now.Date - d.Date).TotalDays : null;

    [JsonIgnore]
    public bool RebootPending => RebootReasons is { Count: > 0 };

    [JsonIgnore]
    public string RebootText => RebootPending ? "yes (" + string.Join(", ", RebootReasons!) + ")" : IsFull ? "no" : "unknown";

    /// <summary>Vollständig erfasst (WinRM oder lokal), nicht nur per Remote-Registry.</summary>
    [JsonIgnore]
    public bool IsFull => Source is "WinRM" or "Local" or "Lokal";   // "Lokal": inventories saved before F-22

    [JsonIgnore]
    public double? MinFreePercent => Disks is { Count: > 0 } ? Disks.Min(d => d.FreePercent) : null;

    [JsonIgnore]
    public List<HotfixInfo> HotfixesByDate =>
        (Hotfixes ?? new()).OrderByDescending(h => h.InstalledOn ?? DateTime.MinValue).ThenBy(h => h.Id).ToList();

    [JsonIgnore]
    public string WarningsText => Warnings is { Count: > 0 } ? string.Join(Environment.NewLine, Warnings) : "";
}

public sealed class DiskInfo
{
    public string Drive { get; set; } = "";
    public string? Label { get; set; }
    public long SizeBytes { get; set; }
    public long FreeBytes { get; set; }

    [JsonIgnore]
    public double FreePercent => SizeBytes > 0 ? Math.Round(FreeBytes * 100.0 / SizeBytes, 1) : 0;
    [JsonIgnore]
    public bool IsLow => FreePercent < ServerInfo.DiskWarnPercent;
    [JsonIgnore]
    public string SizeText => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{SizeBytes / 1073741824.0:0.#} GB");
    [JsonIgnore]
    public string FreeText => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{FreeBytes / 1073741824.0:0.#} GB ({FreePercent:0.#} %)");
}

public sealed class HotfixInfo
{
    public string Id { get; set; } = "";
    public string? Description { get; set; }
    public DateTime? InstalledOn { get; set; }
    public string? InstalledBy { get; set; }
}

public sealed class FeatureInfo
{
    public string Name { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? Type { get; set; }
}

public sealed class ServiceInfo
{
    public string Name { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? State { get; set; }
    public string? StartMode { get; set; }
}

public enum SqlStatus { Unknown, Current, Outdated, Unsupported }

/// <summary>Eine SQL-Server-Instanz. Felder ab ProductName werden aus der Build-Referenz berechnet.</summary>
public sealed class SqlInstance
{
    public string Name { get; set; } = "";
    public string? InstanceId { get; set; }
    public string? Edition { get; set; }
    public string? Version { get; set; }
    public string? PatchLevel { get; set; }
    public string? ServiceName { get; set; }
    public string? ServiceState { get; set; }
    public string? StartMode { get; set; }

    // aus der Build-Referenz
    public string? ProductName { get; set; }
    public string? Build { get; set; }
    public string? Level { get; set; }
    public string? Kb { get; set; }
    public DateTime? ReleaseDate { get; set; }
    public string? LatestBuild { get; set; }
    public string? LatestLevel { get; set; }
    public string? LatestKb { get; set; }
    public DateTime? SupportedUntil { get; set; }
    public SqlStatus Status { get; set; }
    public string? StatusText { get; set; }

    [JsonIgnore]
    public string LatestKbUrl => string.IsNullOrEmpty(LatestKb) ? "" : $"https://support.microsoft.com/help/{LatestKb}";
}
