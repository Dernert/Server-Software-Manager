using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Von Hand ergänzte Server (nicht im AD, z. B. DMZ). Gespeichert in config/manual-servers.json.</summary>
public static class ManualServers
{
    private static readonly Regex HostPattern = new(@"^[A-Za-z0-9]([A-Za-z0-9-]{0,62})(\.[A-Za-z0-9-]{1,63})*$", RegexOptions.Compiled);

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config", "manual-servers.json");

    public static string? Validate(string host, IEnumerable<ServerInfo> existing)
    {
        if (string.IsNullOrWhiteSpace(host)) return "Hostname eingeben.";
        if (!HostPattern.IsMatch(host)) return "Ungültiger Hostname. Erlaubt: Buchstaben, Ziffern, Bindestrich, Punkt.";
        if (existing.Any(s => string.Equals(s.Name, host, StringComparison.OrdinalIgnoreCase)
                              || string.Equals(s.HostName, host, StringComparison.OrdinalIgnoreCase)))
            return "Server ist schon in der Liste.";
        return null;
    }

    public static List<string> Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath)) ?? new List<string>();
        }
        catch (Exception ex)
        {
            Log.Error($"manual-servers.json nicht lesbar ({FilePath})", ex);
        }
        return new List<string>();
    }

    public static void Save(IEnumerable<string> hosts)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        // Temp file + move: an interrupted write never leaves a half list (review M6-01, round 3)
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(
            hosts.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).ToList(),
            new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public static ServerInfo Create(string host) => new()
    {
        Name = System.Net.IPAddress.TryParse(host, out _) ? host : host.Split('.')[0].ToUpperInvariant(),
        HostName = host,
        Container = "manuell",
        IsManual = true,
    };
}
