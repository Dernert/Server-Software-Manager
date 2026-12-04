using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Speichert den letzten Prüf- und Inventarstand als JSON (data/inventory.json neben der EXE).</summary>
public static class InventoryStore
{
    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "data", "inventory.json");

    public readonly record struct FileStamp(DateTime LastWriteUtc, long Length);

    /// <summary>The file changed since this instance loaded or saved it (maintenance window, command line, second window).</summary>
    public sealed class ConflictException(string message, FileStamp? actual) : IOException(message)
    {
        /// <summary>Stamp found at the conflict; an approved overwrite saves against exactly this one (review F-20).</summary>
        public FileStamp? Actual { get; } = actual;
    }

    /// <summary>Stamp of the file as it is now; null when it does not exist.</summary>
    internal static FileStamp? CurrentStamp(string? path = null) => ReadStamp(path ?? FilePath);

    private static FileStamp? ReadStamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new FileStamp(file.LastWriteTimeUtc, file.Length) : null;
    }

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

    internal static FileDto Capture(IEnumerable<ServerInfo> servers) =>
        new()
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

    internal static FileStamp Save(FileDto dto, FileStamp? expected, string? path = null)
    {
        path ??= FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var saveLock = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var actual = ReadStamp(path);
        if (actual != expected)
            throw new ConflictException("Das Inventar wurde inzwischen von einem anderen Lauf geändert.", actual);

        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(tmp))
                JsonSerializer.Serialize(stream, dto, Options);
            var file = new FileInfo(tmp);
            var stamp = new FileStamp(file.LastWriteTimeUtc, file.Length);
            File.Move(tmp, path, overwrite: true);
            return stamp;
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static List<ServerInfo> Load(out FileStamp? stamp, string? path = null)
    {
        path ??= FilePath;
        stamp = null;
        if (!File.Exists(path)) return new List<ServerInfo>();
        try
        {
            using var stream = File.OpenRead(path);
            var loadedStamp = ReadStamp(path);
            var dto = JsonSerializer.Deserialize<FileDto>(stream, Options);
            if (dto == null) { stamp = loadedStamp; return new List<ServerInfo>(); }
            var servers = dto.Servers.Select(d =>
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
            stamp = loadedStamp;
            return servers;
        }
        catch (JsonException ex)
        {
            Log.Error($"Inventar nicht lesbar ({path})", ex);
            // F-20: a corrupt file must not block saving forever. Only when the exact corrupt bytes are backed up and
            // the file did not change meanwhile may the next save replace it (review F-20: fail closed otherwise).
            try
            {
                var before = ReadStamp(path);
                var bytes = File.ReadAllBytes(path);
                if (before != null && ReadStamp(path) == before)
                {
                    File.WriteAllBytes(path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), bytes);
                    stamp = before;
                }
            }
            catch (Exception cex) { Log.Error("Kopie des unlesbaren Inventars fehlgeschlagen, Inventar bleibt gesperrt", cex); }
            return new List<ServerInfo>();
        }
        catch (Exception ex)
        {
            // I/O or sharing error: no stamp, so a save is a conflict and never silently replaces a valid file
            Log.Error($"Inventar nicht lesbar ({path})", ex);
            return new List<ServerInfo>();
        }
    }
}
