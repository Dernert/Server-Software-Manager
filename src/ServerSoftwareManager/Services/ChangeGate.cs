using System.Linq;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// M19: which machines the tool may change (install, update, uninstall, rollback).
/// Clients are inventory-only; a machine without any known OS name is refused too,
/// because it could be a client (review M19-01).
/// </summary>
public static class ChangeGate
{
    /// <summary>Null = changes allowed, else the reason shown to the admin.</summary>
    public static string? Refusal(ServerInfo s)
    {
        if (s.IsClient) return "Client: inventory only";
        if (!s.OsKnown) return "Operating system unknown: scan first (server documentation on)";
        // M15-04: no install may start while a requested reboot is pending (review M15-04)
        if (s.IsRebooting) return "Restart running: install after the restart";
        return null;
    }

    public static bool CanChange(ServerInfo s) => Refusal(s) == null;

    /// <summary>Splits install jobs into allowed jobs and refused machines with reason.</summary>
    public static (List<(ServerInfo Server, T Items)> Allowed, List<(ServerInfo Server, string Reason)> Refused) Split<T>(
        IEnumerable<(ServerInfo Server, T Items)> jobs)
    {
        var allowed = new List<(ServerInfo, T)>();
        var refused = new List<(ServerInfo, string)>();
        foreach (var j in jobs)
        {
            if (Refusal(j.Server) is string why) refused.Add((j.Server, why));
            else allowed.Add(j);
        }
        return (allowed, refused);
    }

    /// <summary>Machines the package picker ("Installieren auf …") offers.</summary>
    public static List<ServerInfo> PackageTargets(IEnumerable<ServerInfo> servers) => servers.Where(CanChange).ToList();
}
