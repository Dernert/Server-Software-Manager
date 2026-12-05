using System.DirectoryServices;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Liest Server-Computerkonten (optional auch Clients, M19) per LDAP aus dem AD. Kein RSAT nötig.</summary>
public sealed class AdService
{
    private static readonly string[] Props =
    {
        "name", "dNSHostName", "operatingSystem", "operatingSystemVersion",
        "distinguishedName", "lastLogonTimestamp", "description",
    };

    public static string? GetComputerDomain()
    {
        try
        {
            return System.DirectoryServices.ActiveDirectory.Domain.GetComputerDomain().Name;
        }
        catch
        {
            return null;
        }
    }

    public Task<List<ServerInfo>> LoadServersAsync(AppSettings settings, SessionCredential? cred, CancellationToken ct)
        => Task.Run(() => Load(settings, cred), ct);

    private static DirectoryEntry Entry(string path, SessionCredential? cred) => cred == null
        ? new DirectoryEntry(path)
        : new DirectoryEntry(path, cred.UserName, cred.PlainPassword(), AuthenticationTypes.Secure | AuthenticationTypes.Sealing);

    /// <summary>
    /// LDAP filter for enabled (or all) computer accounts. Servers: OS name contains "Server".
    /// Clients (M19): OS name starts with "Windows" and does not contain "Server".
    /// </summary>
    public static string Filter(bool clients, bool includeDisabled)
        => "(&(objectCategory=computer)"
           + (clients ? "(operatingSystem=Windows*)(!(operatingSystem=*Server*))" : "(operatingSystem=*Server*)")
           + (includeDisabled ? "" : "(!(userAccountControl:1.2.840.113556.1.4.803:=2))")
           + ")";

    private static List<ServerInfo> Load(AppSettings s, SessionCredential? cred)
    {
        var prefix = string.IsNullOrWhiteSpace(s.DomainController) ? "LDAP://" : $"LDAP://{s.DomainController.Trim()}/";

        string? defaultNc = null;
        string DefaultNc()
        {
            if (defaultNc != null) return defaultNc;
            using var rootDse = Entry(prefix + "RootDSE", cred);
            return defaultNc = rootDse.Properties["defaultNamingContext"].Value?.ToString()
                               ?? throw new InvalidOperationException("defaultNamingContext not readable.");
        }

        var baseDn = s.SearchBase?.Trim();
        if (string.IsNullOrEmpty(baseDn)) baseDn = DefaultNc();

        var list = Query(prefix, baseDn, Filter(clients: false, s.IncludeDisabled), cred);
        Log.Info($"AD: {list.Count} servers from {prefix}{baseDn}");

        if (s.IncludeClients)
        {
            var clientDn = s.ClientSearchBase?.Trim();
            if (string.IsNullOrEmpty(clientDn)) clientDn = baseDn;
            var known = new HashSet<string>(list.Select(x => x.DistinguishedName ?? x.Name), StringComparer.OrdinalIgnoreCase);
            var clients = Query(prefix, clientDn, Filter(clients: true, s.IncludeDisabled), cred)
                .Where(c => known.Add(c.DistinguishedName ?? c.Name))
                .ToList();
            list.AddRange(clients);
            Log.Info($"AD: {clients.Count} clients from {prefix}{clientDn}");
        }
        return list;
    }

    private static List<ServerInfo> Query(string prefix, string baseDn, string filter, SessionCredential? cred)
    {
        using var root = Entry(prefix + baseDn, cred);
        using var searcher = new DirectorySearcher(root, filter, Props)
        {
            PageSize = 1000,
            SearchScope = SearchScope.Subtree,
        };

        var list = new List<ServerInfo>();
        using var results = searcher.FindAll();
        foreach (SearchResult r in results)
        {
            var name = Get(r, "name");
            if (string.IsNullOrEmpty(name)) continue;
            var dn = Get(r, "distinguishedName");

            list.Add(new ServerInfo
            {
                Name = name,
                HostName = Get(r, "dNSHostName") ?? name,
                OperatingSystem = Get(r, "operatingSystem"),
                OsVersion = Get(r, "operatingSystemVersion"),
                DistinguishedName = dn,
                Container = ContainerOf(dn),
                Description = Get(r, "description"),
                LastLogon = FileTime(r, "lastLogonTimestamp"),
            });
        }
        return list;
    }

    private static string? Get(SearchResult r, string prop)
        => r.Properties.Contains(prop) && r.Properties[prop].Count > 0 ? r.Properties[prop][0]?.ToString() : null;

    private static DateTime? FileTime(SearchResult r, string prop)
    {
        if (!r.Properties.Contains(prop) || r.Properties[prop].Count == 0) return null;
        return r.Properties[prop][0] is long ft && ft > 0 ? DateTime.FromFileTimeUtc(ft).ToLocalTime() : null;
    }

    /// <summary>"CN=SRV01,OU=Server,OU=Firma,DC=corp,DC=local" wird zu "Firma/Server".</summary>
    private static string? ContainerOf(string? dn)
    {
        if (string.IsNullOrEmpty(dn)) return null;
        var parts = dn.Split(',')
            .Skip(1)
            .Where(p => p.StartsWith("OU=", StringComparison.OrdinalIgnoreCase) || p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[3..])
            .Reverse();
        var path = string.Join("/", parts);
        return path.Length > 0 ? path : null;
    }
}
