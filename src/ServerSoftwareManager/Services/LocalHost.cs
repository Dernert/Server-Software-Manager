using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Erkennt den Rechner, auf dem das Tool läuft. Den eigenen Rechner per WinRM/Remote-Registry anzusprechen
/// scheitert ohne "Als Administrator ausführen" (Loopback nutzt das gefilterte UAC-Token). Er wird deshalb lokal gelesen.
/// </summary>
public static class LocalHost
{
    private static readonly Lazy<HashSet<string>> Names = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", Environment.MachineName };
        try
        {
            var p = IPGlobalProperties.GetIPGlobalProperties();
            set.Add(p.HostName);
            if (!string.IsNullOrEmpty(p.DomainName)) set.Add($"{p.HostName}.{p.DomainName}");
        }
        catch { /* optional */ }
        try { set.Add(Dns.GetHostName()); } catch { /* optional */ }
        return set;
    });

    private static readonly Lazy<HashSet<IPAddress>> Addresses = new(() =>
    {
        var set = new HashSet<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                foreach (var a in ni.GetIPProperties().UnicastAddresses)
                    set.Add(a.Address);
        }
        catch { /* optional */ }
        return set;
    });

    public static bool IsLocal(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        host = host.Trim();
        if (Names.Value.Contains(host)) return true;
        if (IPAddress.TryParse(host, out var ip)) return Addresses.Value.Contains(ip);
        var shortName = host.Split('.')[0];
        return string.Equals(shortName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
               && (host.IndexOf('.') < 0 || Names.Value.Any(n => n.Contains('.') && string.Equals(n, host, StringComparison.OrdinalIgnoreCase))
                   || IsSameDomain(host));
    }

    private static bool IsSameDomain(string fqdn)
    {
        try
        {
            var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
            return !string.IsNullOrEmpty(domain) && fqdn.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsElevated
    {
        get
        {
            try
            {
                using var id = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }
}
