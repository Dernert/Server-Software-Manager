using ServerSoftwareManager.Models;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.ViewModels;

public sealed record SoftwareRow(ServerInfo Server, SoftwareEntry Entry);

/// <summary>Eine Software über alle Server (Ansicht "Software").</summary>
public sealed class SoftwareGroup
{
    public required string Name { get; init; }
    public string? Publisher { get; init; }
    public string? AppId { get; init; }
    public string? LatestVersion { get; init; }
    public required List<SoftwareRow> Rows { get; init; }

    public int Installs => Rows.Count;
    public int Outdated => Rows.Count(r => r.Entry.Status == SoftwareStatus.Outdated);
    /// <summary>Installations of this software on the unwanted list (M6-08).</summary>
    public int Blocked => Rows.Count(r => r.Entry.Status == SoftwareStatus.Blocked);
    public string OutdatedBadge => Outdated > 0 ? Outdated.ToString() : "";

    public string Versions => string.Join(", ", Rows
        .GroupBy(r => r.Entry.InstalledVersion ?? "?")
        .OrderByDescending(g => g.Key, VersionUtil.Comparer)
        .Select(g => $"{g.Key} ({g.Count()})"));

    public static List<SoftwareGroup> Build(IEnumerable<ServerInfo> servers) => servers
        .SelectMany(s => s.Software.Select(e => new SoftwareRow(s, e)))
        .GroupBy(r => r.Entry.Name, StringComparer.OrdinalIgnoreCase)
        .Select(g => new SoftwareGroup
        {
            Name = g.First().Entry.Name,
            Publisher = g.Select(r => r.Entry.Publisher).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)),
            AppId = g.Select(r => r.Entry.AppId).FirstOrDefault(a => a != null),
            LatestVersion = g.Select(r => r.Entry.LatestVersion).FirstOrDefault(v => v != null),
            Rows = g.OrderBy(r => r.Server.Name, StringComparer.OrdinalIgnoreCase).ToList(),
        })
        .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();
}

public enum ServerFilterMode { All, Outdated, Errors, Unreachable, Manual, PatchCritical, RebootPending, LowDisk, SqlOutdated, Blocked, SecurityUpdates }

/// <summary>Eine SQL-Instanz in der Übersicht "SQL Server".</summary>
public sealed record SqlRow(ServerInfo Server, SqlInstance Instance);
