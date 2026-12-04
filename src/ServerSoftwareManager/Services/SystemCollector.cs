using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Win32;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Erfasst Serverdoku (M8): System, Hardware, Patchstand, Neustart-Status, Rollen, Dienste, SQL-Server-Instanzen.
/// Über WinRM vollständig (CIM + Registry), über Remote-Registry nur OS-Build und SQL-Instanzen.
/// SQL Server wird nur aus Registry und Diensten gelesen, ohne SQL-Anmeldung.
/// </summary>
public static class SystemCollector
{
    // Wird an das Inventar-Skript angehängt und füllt $__sys. Windows PowerShell 4/5.1 kompatibel.
    private const string ScriptBody = @"
$__warn = New-Object System.Collections.ArrayList
function __iso($d) { if ($d) { ([datetime]$d).ToString('o') } else { $null } }
$__sys = @{ Source = 'WinRM'; Collected = (Get-Date).ToString('o') }

try {
    $os = Get-CimInstance Win32_OperatingSystem -ErrorAction Stop
    $__sys.OsCaption = [string]$os.Caption
    $__sys.OsBuild = [string]$os.Version
    $__sys.OsInstallDate = __iso $os.InstallDate
    $__sys.LastBoot = __iso $os.LastBootUpTime
} catch { [void]$__warn.Add('Betriebssystem: ' + $_.Exception.Message) }

try {
    $cv = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction Stop
    if ($cv.UBR -ne $null) { $__sys.Ubr = [int]$cv.UBR }
    if ($cv.DisplayVersion) { $__sys.OsDisplayVersion = [string]$cv.DisplayVersion } elseif ($cv.ReleaseId) { $__sys.OsDisplayVersion = [string]$cv.ReleaseId }
    if (-not $__sys.OsCaption) { $__sys.OsCaption = [string]$cv.ProductName }
} catch { [void]$__warn.Add('CurrentVersion: ' + $_.Exception.Message) }

try {
    $cs = Get-CimInstance Win32_ComputerSystem -ErrorAction Stop
    $__sys.Manufacturer = [string]$cs.Manufacturer
    $__sys.Model = [string]$cs.Model
    $__sys.RamBytes = [long]$cs.TotalPhysicalMemory
} catch { [void]$__warn.Add('ComputerSystem: ' + $_.Exception.Message) }

try { $__sys.Serial = [string](Get-CimInstance Win32_BIOS -ErrorAction Stop).SerialNumber } catch { }

try {
    $cpu = @(Get-CimInstance Win32_Processor -ErrorAction Stop)
    $__sys.CpuName = [string]$cpu[0].Name
    $__sys.CpuSockets = $cpu.Count
    $__sys.CpuCores = [int]($cpu | Measure-Object NumberOfCores -Sum).Sum
    $__sys.CpuLogical = [int]($cpu | Measure-Object NumberOfLogicalProcessors -Sum).Sum
} catch { [void]$__warn.Add('Prozessor: ' + $_.Exception.Message) }

try {
    $__sys.Disks = @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' -ErrorAction Stop | ForEach-Object {
        @{ Drive = [string]$_.DeviceID; Label = [string]$_.VolumeName; SizeBytes = [long]$_.Size; FreeBytes = [long]$_.FreeSpace }
    })
} catch { [void]$__warn.Add('Laufwerke: ' + $_.Exception.Message) }

try {
    $__sys.Hotfixes = @(Get-HotFix -ErrorAction Stop | ForEach-Object {
        $d = $null
        try { $d = __iso $_.InstalledOn } catch { }
        @{ Id = [string]$_.HotFixID; Description = [string]$_.Description; InstalledOn = $d; InstalledBy = [string]$_.InstalledBy }
    })
} catch { [void]$__warn.Add('Hotfixes: ' + $_.Exception.Message) }

$r = @()
if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $r += 'Component Based Servicing' }
if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $r += 'Windows Update' }
try {
    if ((Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -ErrorAction Stop).PendingFileRenameOperations) { $r += 'PendingFileRenameOperations' }
} catch { }
$__sys.RebootReasons = @($r)

if (Get-Command Get-WindowsFeature -ErrorAction SilentlyContinue) {
    try {
        $__sys.Features = @(Get-WindowsFeature -ErrorAction Stop | Where-Object { $_.Installed -and $_.Depth -le 2 } | ForEach-Object {
            @{ Name = [string]$_.Name; DisplayName = [string]$_.DisplayName; Type = [string]$_.FeatureType }
        })
    } catch { [void]$__warn.Add('Rollen/Features: ' + $_.Exception.Message) }
} else {
    [void]$__warn.Add('Get-WindowsFeature nicht verfügbar (kein Server-OS oder ServerManager-Modul fehlt)')
}

$svc = @()
try {
    $svc = @(Get-CimInstance Win32_Service -ErrorAction Stop)
    $__sys.StoppedAutoServices = @($svc | Where-Object { $_.StartMode -eq 'Auto' -and $_.State -ne 'Running' } | Where-Object {
        $n = $_.Name; -not ($__ignore | Where-Object { $n -like $_ })
    } | ForEach-Object { @{ Name = [string]$_.Name; DisplayName = [string]$_.DisplayName; State = [string]$_.State; StartMode = [string]$_.StartMode } })
    $__sys.WatchedServices = @($svc | Where-Object { $n = $_.Name; [bool]($__watch | Where-Object { $n -like $_ }) } | ForEach-Object {
        @{ Name = [string]$_.Name; DisplayName = [string]$_.DisplayName; State = [string]$_.State; StartMode = [string]$_.StartMode }
    })
} catch { [void]$__warn.Add('Dienste: ' + $_.Exception.Message) }

$sql = @()
$seen = @{}
foreach ($base in 'HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Microsoft SQL Server') {
    $ik = Join-Path $base 'Instance Names\SQL'
    if (-not (Test-Path $ik)) { continue }
    $key = Get-Item $ik
    foreach ($n in $key.GetValueNames()) {
        $id = [string]$key.GetValue($n)
        if ($seen[$id]) { continue }
        $seen[$id] = $true
        $setup = Get-ItemProperty (Join-Path $base ($id + '\Setup')) -ErrorAction SilentlyContinue
        $svcName = if ($n -eq 'MSSQLSERVER') { 'MSSQLSERVER' } else { 'MSSQL$' + $n }
        $s = $svc | Where-Object { $_.Name -eq $svcName } | Select-Object -First 1
        $sql += @{
            Name = [string]$n; InstanceId = $id
            Edition = [string]$setup.Edition; Version = [string]$setup.Version; PatchLevel = [string]$setup.PatchLevel
            ServiceName = $svcName; ServiceState = [string]$s.State; StartMode = [string]$s.StartMode
        }
    }
}
$__sys.SqlInstances = @($sql)
$__sys.Warnings = @($__warn)
";

    /// <summary>Skriptteil inklusive der Dienstlisten aus settings.json.</summary>
    public static string Script(AppSettings s) =>
        "$__watch = @(" + string.Join(",", (s.WatchedServices ?? new()).Select(Quote)) + ")\n" +
        "$__ignore = @(" + string.Join(",", (s.IgnoreStoppedServices ?? new()).Select(Quote)) + ")\n" +
        ScriptBody;

    private static string Quote(string v) => "'" + v.Replace("'", "''") + "'";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static SystemInfo? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<SystemInfo>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            Log.Error("Systemdaten nicht lesbar", ex);
            return new SystemInfo { Collected = DateTime.Now, Source = "WinRM", Warnings = new() { "Systemdaten nicht lesbar: " + ex.Message } };
        }
    }

    /// <summary>Fallback ohne WinRM: OS-Build und SQL-Instanzen aus der Registry, Dienststatus per SCM.</summary>
    public static SystemInfo ViaRegistry(RegistryKey hklm, string host)
    {
        var si = new SystemInfo { Collected = DateTime.Now, Source = "Remote-Registry", Warnings = new() };
        try
        {
            using var cv = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (cv != null)
            {
                si.OsCaption = cv.GetValue("ProductName")?.ToString();
                si.OsDisplayVersion = (cv.GetValue("DisplayVersion") ?? cv.GetValue("ReleaseId"))?.ToString();
                var build = cv.GetValue("CurrentBuild")?.ToString();
                if (build != null) si.OsBuild = $"10.0.{build}";
                if (cv.GetValue("UBR") is int ubr) si.Ubr = ubr;
            }
        }
        catch (Exception ex)
        {
            si.Warnings.Add("CurrentVersion: " + ex.Message);
        }

        var sql = new List<SqlInstance>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var basePath in new[] { @"SOFTWARE\Microsoft\Microsoft SQL Server", @"SOFTWARE\WOW6432Node\Microsoft\Microsoft SQL Server" })
        {
            try
            {
                using var names = hklm.OpenSubKey(basePath + @"\Instance Names\SQL");
                if (names == null) continue;
                foreach (var n in names.GetValueNames())
                {
                    var id = names.GetValue(n)?.ToString();
                    if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
                    using var setup = hklm.OpenSubKey($@"{basePath}\{id}\Setup");
                    var svcName = n.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "MSSQLSERVER" : "MSSQL$" + n;
                    var inst = new SqlInstance
                    {
                        Name = n,
                        InstanceId = id,
                        Edition = setup?.GetValue("Edition")?.ToString(),
                        Version = setup?.GetValue("Version")?.ToString(),
                        PatchLevel = setup?.GetValue("PatchLevel")?.ToString(),
                        ServiceName = svcName,
                    };
                    try
                    {
                        using var sc = new ServiceController(svcName, host);
                        inst.ServiceState = sc.Status.ToString();
                        inst.StartMode = sc.StartType.ToString();
                    }
                    catch
                    {
                        // Dienststatus optional.
                    }
                    sql.Add(inst);
                }
            }
            catch (Exception ex)
            {
                si.Warnings.Add("SQL-Instanzen: " + ex.Message);
            }
        }
        si.SqlInstances = sql;
        si.Warnings.Add("Nur eingeschränkt erfasst (kein WinRM): keine Hardware, Hotfixes, Rollen und Dienste.");
        return si;
    }
}
