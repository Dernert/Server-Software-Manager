using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Speichert den letzten Prüf- und Inventarstand als JSON (data/inventory.json neben der EXE).</summary>
public static class InventoryStore
{
    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "data", "inventory.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public sealed class FileDto
    {
        public DateTime Saved { get; set; }
        public List<ServerDto> Servers { get; set; } = new();
    }

    public sealed class ServerDto
    {
        public string Name { get; set; } = "";
        public string HostName { get; set; } = "";
        public string? OperatingSystem { get; set; }
        public string? OsVersion { get; set; }
        public string? DistinguishedName { get; set; }
        public string? Container { get; set; }
        public string? Description { get; set; }
        public DateTime? LastLogon { get; set; }
        public bool IsManual { get; set; }
        public ServerStatus Status { get; set; }
        public bool? Ping { get; set; }
        public bool? WinRmHttp { get; set; }
        public bool? WinRmHttps { get; set; }
        public bool? Rpc { get; set; }
        public bool? Smb { get; set; }
        public DateTime? LastChecked { get; set; }
        public DateTime? LastScan { get; set; }
        public string? ScanMethod { get; set; }
        public string? ScanError { get; set; }
        public SystemInfo? System { get; set; }
        public List<SoftwareDto> Software { get; set; } = new();
    }

    public sealed class SoftwareDto
    {
        public string Name { get; set; } = "";
        public string? Publisher { get; set; }
        public string? InstalledVersion { get; set; }
        public string? LatestVersion { get; set; }
        public string? Architecture { get; set; }
        public string? InstallDate { get; set; }
        public string? UninstallString { get; set; }
        public string? QuietUninstallString { get; set; }
        public string? RegistryKey { get; set; }
    }

    public static void Save(IEnumerable<ServerInfo> servers)
    {
        var dto = new FileDto
        {
            Saved = DateTime.Now,
            Servers = servers.Select(s => new ServerDto
            {
                Name = s.Name,
                HostName = s.HostName,
                OperatingSystem = s.OperatingSystem,
                OsVersion = s.OsVersion,
                DistinguishedName = s.DistinguishedName,
                Container = s.Container,
                Description = s.Description,
                LastLogon = s.LastLogon,
                IsManual = s.IsManual,
                Status = s.Status == ServerStatus.Checking ? ServerStatus.Unknown : s.Status,
                Ping = s.Ping,
                WinRmHttp = s.WinRmHttp,
                WinRmHttps = s.WinRmHttps,
                Rpc = s.Rpc,
                Smb = s.Smb,
                LastChecked = s.LastChecked,
                LastScan = s.LastScan,
                ScanMethod = s.ScanMethod,
                ScanError = s.ScanError,
                System = s.SysInfo,
                Software = s.Software.Select(x => new SoftwareDto
                {
                    Name = x.Name,
                    Publisher = x.Publisher,
                    InstalledVersion = x.InstalledVersion,
                    LatestVersion = x.LatestVersion,
                    Architecture = x.Architecture,
                    InstallDate = x.InstallDate,
                    UninstallString = x.UninstallString,
                    QuietUninstallString = x.QuietUninstallString,
                    RegistryKey = x.RegistryKey,
                }).ToList(),
            }).ToList(),
        };

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(dto, Options));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public static List<ServerInfo> Load()
    {
        if (!File.Exists(FilePath)) return new List<ServerInfo>();
        try
        {
            var dto = JsonSerializer.Deserialize<FileDto>(File.ReadAllText(FilePath), Options);
            if (dto == null) return new List<ServerInfo>();
            return dto.Servers.Select(d =>
            {
                var s = new ServerInfo
                {
                    Name = d.Name,
                    HostName = string.IsNullOrEmpty(d.HostName) ? d.Name : d.HostName,
                    OperatingSystem = d.OperatingSystem,
                    OsVersion = d.OsVersion,
                    DistinguishedName = d.DistinguishedName,
                    Container = d.Container,
                    Description = d.Description,
                    LastLogon = d.LastLogon,
                    IsManual = d.IsManual,
                    Ping = d.Ping,
                    WinRmHttp = d.WinRmHttp,
                    WinRmHttps = d.WinRmHttps,
                    Rpc = d.Rpc,
                    Smb = d.Smb,
                    LastChecked = d.LastChecked,
                    LastScan = d.LastScan,
                    ScanMethod = d.ScanMethod,
                    ScanError = d.ScanError,
                };
                s.SysInfo = d.System;
                s.Status = d.Status == ServerStatus.Checking ? ServerStatus.Unknown : d.Status;
                // Re-derive the architecture so inventories stored before F-03 are corrected without a rescan
                s.ReplaceSoftware(InventoryService.Dedupe(d.Software.Select(x => new SoftwareEntry
                {
                    Name = x.Name,
                    Publisher = x.Publisher,
                    InstalledVersion = x.InstalledVersion,
                    LatestVersion = x.LatestVersion,
                    Architecture = InventoryService.ArchFromName(x.Name, x.Architecture),
                    InstallDate = x.InstallDate,
                    UninstallString = x.UninstallString,
                    QuietUninstallString = x.QuietUninstallString,
                    RegistryKey = x.RegistryKey,
                }).ToList()));
                return s;
            }).ToList();
        }
        catch (Exception ex)
        {
            Log.Error($"Inventar nicht lesbar ({FilePath})", ex);
            return new List<ServerInfo>();
        }
    }
}
