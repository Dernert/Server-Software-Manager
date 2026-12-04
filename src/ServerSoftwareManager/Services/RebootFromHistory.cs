using System.Linq;

namespace ServerSoftwareManager.Services;

/// <summary>
/// M6-04: a server also counts as "Neustart ausstehend" when the tool itself installed something
/// with 3010/1641 after the server's last boot, even if no registry flag is set. Display only –
/// the tool never reboots (safety rule).
/// </summary>
public static class RebootFromHistory
{
    /// <summary>Clock difference between admin PC (history time) and server (last boot) that is tolerated.</summary>
    // Domain clocks are kept in sync (Kerberos), so one minute is enough (review M6-04: five minutes hid real 3010s)
    public static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

    internal static ILookup<string, InstallRecord> IndexByServer(IEnumerable<InstallRecord> history) =>
        history.Where(r => r.Success && r.RebootRequired)
            .ToLookup(r => r.Server, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Successful installs on <paramref name="server"/> that asked for a reboot and are newer than the last boot.
    /// Unknown last boot: every such install counts. An install finishing within <see cref="Skew"/> after the
    /// reported boot is treated as done before the boot (the clocks may differ by a few minutes).
    /// </summary>
    public static List<InstallRecord> Pending(IEnumerable<InstallRecord> history, string server, DateTime? lastBoot)
    {
        return history
            .Where(r => r.Success && r.RebootRequired && string.Equals(r.Server, server, StringComparison.OrdinalIgnoreCase))
            .Where(r => lastBoot is not DateTime b || r.Time > b + Skew)
            .OrderByDescending(r => r.Time)
            .ToList();
    }

    /// <summary>"Installation 7-Zip 24.09 am 20.11.2026 10:15" (newest first, at most three).</summary>
    public static string? Text(IReadOnlyList<InstallRecord> pending) => pending.Count == 0 ? null
        : string.Join(", ", pending.Take(3).Select(r => r.Action == "uninstall"
              ? $"Deinstallation {r.Software ?? r.AppId} {r.FromVersion} am {r.Time:dd.MM.yyyy HH:mm}"   // M6-06
              : $"Installation {r.Software ?? r.AppId} {r.ToVersion} am {r.Time:dd.MM.yyyy HH:mm}"))
          + (pending.Count > 3 ? $" (+{pending.Count - 3})" : "");
}
