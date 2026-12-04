using System.IO;
using System.Linq;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>Testdaten für PCs ohne Domäne. Gleiche Server wie im Mockup.</summary>
public static class DemoData
{
    private sealed record Demo(string Name, string Os, string Ou, bool WinRm, bool RpcSmb,
        (string Name, string Publisher, string Inst, string? Latest)[] Software);

    private static readonly Demo[] Items =
    {
        new("SRV-DC01", "Windows Server 2022 Standard", "Domain Controllers", true, true, new[]
        {
            ("7-Zip", "Igor Pavlov", "23.01", (string?)"24.09"),
            ("Notepad++", "Notepad++ Team", "8.6.9", "8.7.4"),
            ("Google Chrome", "Google LLC", "131.0.6778.86", "131.0.6778.86"),
        }),
        new("SRV-FS01", "Windows Server 2019 Standard", "Firma/Server/Datei", true, true, new[]
        {
            ("7-Zip", "Igor Pavlov", "24.09", (string?)"24.09"),
            ("Adobe Acrobat Reader DC", "Adobe", "24.002.21005", "24.005.20320"),
            ("VMware Tools", "VMware, Inc.", "12.4.5", "12.5.0"),
        }),
        new("SRV-SQL01", "Windows Server 2022 Datacenter", "Firma/Server/SQL", true, true, new[]
        {
            ("SQL Server Management Studio", "Microsoft", "20.1", (string?)"20.2"),
            ("Notepad++", "Notepad++ Team", "8.6.9", "8.7.4"),   // M6-09: pilot gate example (pilot SRV-DC01 not verified)
            ("Microsoft Edge", "Microsoft", "131.0.2903.70", "131.0.2903.70"),
            ("Microsoft .NET Runtime - 8.0.11 (x64)", "Microsoft Corporation", "8.0.11.34221", (string?)"8.0.22"),
            ("Custom ERP Client", "Intern", "4.2", null),
        }),
        new("SRV-APP02", "Windows Server 2016 Standard", "Firma/Server/App", false, true, new[]
        {
            ("Java 8 Update 401", "Oracle", "8.0.4010", (string?)"8.0.4310"),
            ("Eclipse Temurin JDK with Hotspot 17.0.9+9 (x64)", "Eclipse Adoptium", "17.0.9.9", (string?)"17.0.17.10"),
            ("7-Zip", "Igor Pavlov", "19.00", "24.09"),
            ("WinRAR 6.11 (64-bit)", "win.rar GmbH", "6.11.0", null),
        }),
        new("SRV-WEB01", "Windows Server 2019 Standard", "Firma/Server/DMZ", false, false,
            Array.Empty<(string, string, string, string?)>()),
        // M19: clients (inventory only, shown with IncludeClients)
        new("PC-0142", "Windows 11 Pro", "Firma/Clients", true, true, new[]
        {
            ("7-Zip", "Igor Pavlov", "23.01", (string?)"24.09"),
            ("Google Chrome", "Google LLC", "131.0.6778.86", "131.0.6778.86"),
        }),
        new("NB-0217", "Windows 10 Enterprise", "Firma/Clients/Notebooks", false, true, new[]
        {
            ("Adobe Acrobat Reader DC", "Adobe", "24.002.21005", (string?)"24.005.20320"),
        }),
    };

    /// <summary>
    /// Uninstall data per demo name (M6-06): MSI key, QuietUninstallString (also a msiexec one), only a UI
    /// UninstallString (→ "keine stille Deinstallation"), and Java, which the demo answers with 1605.
    /// </summary>
    private static readonly Dictionary<string, (string? Key, string? Quiet, string? Plain)> Uninstall = new(StringComparer.OrdinalIgnoreCase)
    {
        ["7-Zip"] = ("7-Zip", @"""C:\Program Files\7-Zip\Uninstall.exe"" /S", @"""C:\Program Files\7-Zip\Uninstall.exe"""),
        ["Notepad++"] = ("Notepad++", null, @"""C:\Program Files\Notepad++\uninstall.exe"""),
        ["Google Chrome"] = ("Google Chrome", "MsiExec.exe /X{6B4B9F9E-1C2D-4A5E-9F00-1A2B3C4D5E6F} /qn", null),
        ["Adobe Acrobat Reader DC"] = ("{AC76BA86-7AD7-1031-7B44-AC0F074E4100}", null, "MsiExec.exe /I{AC76BA86-7AD7-1031-7B44-AC0F074E4100}"),
        ["VMware Tools"] = ("{3F2A1B4C-5D6E-4F70-8A9B-0C1D2E3F4A5B}", null, null),
        ["SQL Server Management Studio"] = ("{0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0}", null, null),
        ["Microsoft Edge"] = ("Microsoft Edge",
            @"""C:\Program Files (x86)\Microsoft\Edge\Application\131.0.2903.70\Installer\setup.exe"" --uninstall --msedge --system-level --force-uninstall", null),
        ["Custom ERP Client"] = ("Custom ERP Client", @"""\\fileserver\apps\erp\uninst.exe"" /quiet", null),
        ["Java 8 Update 401"] = ("{26A24AE4-039D-4CA4-87B4-2F64180401F0}", null, null),
    };

    // ---------- Unwanted software (M6-08) ----------

    /// <summary>Example Blocked rules for the demo only (the shipped apps.json list is empty).</summary>
    public static List<BlockedRule> BlockedRules() => new()
    {
        new() { Match = @"^Java \d+ Update", Publisher = "^Oracle", Reason = "keine Lizenz für Oracle Java" },
        new() { Match = @"^WinRAR\b", Reason = "7-Zip ist Standard" },
    };

    // ---------- Verlauf and rollback (M6-07) ----------

    private static readonly HashSet<(string, string)> Repo = new()
    {
        ("notepadplusplus", "8.6.4"), ("dotnet-runtime", "8.0.8"),
    };

    /// <summary>Demo repo: which old installers are "still there".</summary>
    public static bool RepoHas(string appId, string version) => Repo.Contains((appId.ToLowerInvariant(), version));

    /// <summary>Three history lines like the mockup (board 5): two can go back, one installer is missing.</summary>
    public static List<InstallRecord> History() => new()
    {
        // M6-09: the pilot SRV-DC01 got 8.7.4, but the rescan still shows 8.6.9 → the gate holds Notepad++ back on SRV-SQL01
        new() { Time = DateTime.Today.AddHours(11), User = "DEMO\\admin", Server = "SRV-DC01", AppId = "notepadplusplus", Software = "Notepad++",
                FromVersion = "8.6.9", ToVersion = "8.7.4", Method = "WinRM", ExitCode = 0, Success = true, Verified = false,
                Message = "erfolgreich · installiert, nicht bestätigt: gefunden 8.6.9, erwartet 8.7.4" },
        new() { Time = DateTime.Today.AddHours(10).AddMinutes(15), User = "DEMO\\admin", Server = "SRV-DC01", AppId = "notepadplusplus", Software = "Notepad++",
                FromVersion = "8.6.4", ToVersion = "8.6.9", Method = "WinRM", ExitCode = 0, Success = true, Verified = true, Message = "erfolgreich · bestätigt (8.6.9)" },
        new() { Time = DateTime.Today.AddHours(10).AddMinutes(14), User = "DEMO\\admin", Server = "SRV-FS01", AppId = "7zip", Software = "7-Zip",
                FromVersion = "24.08", ToVersion = "24.09", Method = "WinRM", ExitCode = 0, Success = true, Verified = true, Message = "erfolgreich · bestätigt (24.09)" },
        new() { Time = DateTime.Today.AddDays(-1).AddHours(16).AddMinutes(40), User = "DEMO\\admin", Server = "SRV-SQL01", AppId = "dotnet-runtime",
                Software = "Microsoft .NET Runtime - 8.0.11 (x64)", FromVersion = "8.0.8", ToVersion = "8.0.11", Method = "WinRM", ExitCode = 3010, Success = true,
                RebootRequired = true, Verified = false, Message = "erfolgreich, Neustart erforderlich · Neustart nötig" },
    };

    /// <summary>What "Repo aufräumen …" would list in the demo (nothing is deleted).</summary>
    public static List<RepoCandidate> RepoCandidates() => new()
    {
        new("7zip", "23.01", @"Repo\7zip\23.01", 1_572_864),
        new("notepadplusplus", "8.5.8", @"Repo\notepadplusplus\8.5.8", 4_718_592),
    };

    // ---------- Own packages (M9, ADR 0005) ----------

    private const string FakeHash = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>Installed package software per demo server: (server, display name, version).</summary>
    private static readonly (string Server, string Name, string Version)[] PackageSoftware =
    {
        ("SRV-FS01", "Contoso Agent 4.2.17", "4.2.17"),
        ("SRV-APP02", "Contoso Agent 4.1.9", "4.1.9"),
        ("SRV-APP02", "Lager-Client 2024.3", "2024.3"),
        ("SRV-SQL01", "Monitoring-Plugin 3.0.4", "3.0.4"),
        // Two installations side by side: not selectable in "Installieren auf …" (F-05)
        ("SRV-SQL01", "Contoso Agent 4.0.2", "4.0.2"),
        ("SRV-SQL01", "Contoso Agent 4.1.9", "4.1.9"),
    };

    /// <summary>Demo packages without files: a multi-file MSI with transform, an unsigned approved EXE, a package nowhere installed, a blocked one.</summary>
    public static List<PackageVersion> Packages()
    {
        PackageVersion P(string id, string name, string ver, string publisher, string installer, string kind, string? silent, string match,
            string[] extra, bool unsigned, DateTime created, string[]? transforms = null)
        {
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [installer] = FakeHash };
            foreach (var f in extra) files[f] = FakeHash;
            var m = new PackageManifest
            {
                Id = id, Name = name, Version = ver, Publisher = publisher, Installer = installer, Kind = kind, Silent = silent,
                Transforms = (transforms ?? Array.Empty<string>()).ToList(), Detect = new PackageDetect { Match = match },
                Files = files, Created = created,
                UnsignedApproved = unsigned ? new PackageApproval { User = "DEMO\\admin", Time = created } : null,
            };
            return new PackageVersion(m, System.IO.Path.Combine(PackageStore.Root, id, ver));
        }
        var now = DateTime.Now;
        return new List<PackageVersion>
        {
            P("contoso-agent", "Contoso Agent", "4.2.17", "Contoso", "Contoso-Agent-4.2.17.msi", "msi", "/qn /norestart", @"^Contoso Agent \d",
                new[] { @"cfg\site.mst", @"cfg\agent.ini" }, false, now.AddHours(-2), new[] { @"cfg\site.mst" }),
            P("contoso-agent", "Contoso Agent", "4.1.9", "Contoso", "Contoso-Agent-4.1.9.msi", "msi", "/qn /norestart", @"^Contoso Agent \d",
                new[] { @"cfg\site.mst" }, false, now.AddDays(-78), new[] { @"cfg\site.mst" }),
            P("lager-client", "Lager-Client", "2024.3", "Lager GmbH", "LagerSetup-2024.3.exe", "exe", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
                @"^Lager-Client v?\d+(\.\d+)*$", Array.Empty<string>(), true, now.AddDays(-5)),
            P("drucker-e3", "Druckertreiber Etage 3", "1.4.0", "Contoso", "Drucker-E3.msi", "msi", "/qn /norestart", @"^Druckertreiber Etage 3",
                Array.Empty<string>(), false, now.AddDays(-12)),
            P("mon-plugin", "Monitoring-Plugin", "3.1.0", "Contoso", "MonPlugin-3.1.0.exe", "exe", "/S", @"^Monitoring-Plugin \d",
                Array.Empty<string>(), false, now.AddDays(-30)),
        };
    }

    /// <summary>Integrity result in the demo (no files): one package shows a changed file.</summary>
    /// <summary>Demo packages saved from an unsigned installer (signature state kept apart from the approval, review M9-04).</summary>
    public static readonly HashSet<string> UnsignedPackages = new(StringComparer.OrdinalIgnoreCase) { "lager-client" };

    public static IntegrityResult PackageIntegrity(PackageVersion p)
    {
        if (p.Manifest.Id == "mon-plugin")
            return new IntegrityResult(false, new[] { $"{p.Manifest.Installer}: geändert (SHA256 passt nicht)" }, false, null, false);
        var unsigned = UnsignedPackages.Contains(p.Manifest.Id) || p.Manifest.UnsignedApproved != null;
        if (unsigned && p.Manifest.UnsignedApproved == null)
            return new IntegrityResult(false, new[] { $"{p.Manifest.Installer}: nicht signiert und keine Freigabe (Demo)" }, false, null, false);
        return new IntegrityResult(true, Array.Empty<string>(), !unsigned, unsigned ? null : "Contoso Ltd", unsigned);
    }

    private static void AddPackageSoftware(ServerInfo s)
    {
        foreach (var (server, name, version) in PackageSoftware.Where(x => x.Server == s.Name))
        {
            var pkg = Packages().FirstOrDefault(p => System.Text.RegularExpressions.Regex.IsMatch(name, p.Manifest.Detect.Match!));
            if (pkg == null) continue;
            var newest = Packages().Where(p => p.Manifest.Id == pkg.Manifest.Id).OrderByDescending(p => p.Manifest.Version, Comparer<string>.Create((a, b) => VersionUtil.Compare(a, b))).First();
            var e = new SoftwareEntry
            {
                Name = name, Publisher = pkg.Manifest.Publisher ?? "", InstalledVersion = version, LatestVersion = newest.Manifest.Version,
                AppId = PackageStore.AppId(pkg.Manifest.Id), IsPackage = true,
                LatestUri = $"{PackageStore.UriPrefix}{newest.Manifest.Id}/{newest.Manifest.Version}",
                Category = SoftwareCategory.Checked, UpdateNote = "eigenes Paket (Demo)",
            };
            e.IsSelected = e.CanUpdate;
            s.Software.Add(e);
        }
    }

    /// <summary>Pre-install facts for the demo: one server per skip reason (M6-02).</summary>
    public static PreInstallFacts PreInstallFacts(ServerInfo s) => s.Name switch
    {
        "SRV-FS01" => new PreInstallFacts { FreeBytes = 900L * 1024 * 1024, RebootPending = false, Processes = new() },
        "SRV-SQL01" => new PreInstallFacts { FreeBytes = 80L << 30, RebootPending = true, RebootReason = "Windows Update", Processes = new() },
        "SRV-APP02" => new PreInstallFacts { FreeBytes = 40L << 30, RebootPending = false, Processes = new() { ["chrome"] = 2, ["notepad++"] = 1, ["7zfm"] = 1 } },
        _ => new PreInstallFacts { FreeBytes = 60L << 30, RebootPending = false, Processes = new() },
    };

    // ---------- M15-04 reboot demo ----------

    /// <summary>"SERVER" → UTC time a demo reboot was requested in this session.</summary>
    private static readonly Dictionary<string, DateTime> DemoRebootAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>SRV-DC01 (WinRM): Windows Installer busy (refused); SRV-FS01: two users logged on; others free.</summary>
    public static RebootCheck RebootCheck(ServerInfo s) => new()
    {
        WuBusy = false,
        MsiBusy = s.Name == "SRV-DC01",
        Users = s.Name == "SRV-FS01" ? 2 : 0,
        ProductType = s.Name == "SRV-DC01" ? 2 : 3,
        Name = s.Name,
        Boot = s.SysInfo?.LastBoot?.ToUniversalTime(),
    };

    public static RebootRequest SimulateReboot(ServerInfo s)
    {
        var now = DateTime.UtcNow;
        lock (DemoRebootAt) DemoRebootAt[s.Name] = now;
        return new RebootRequest { Ok = true, ServerUtc = now };
    }

    /// <summary>Offline from 3 s to 8 s after the request, then booted 5 s after it; null while "offline".</summary>
    public static DateTime? DemoBootUtc(ServerInfo s)
    {
        DateTime at;
        lock (DemoRebootAt) if (!DemoRebootAt.TryGetValue(s.Name, out at)) return s.SysInfo?.LastBoot?.ToUniversalTime();
        var age = DateTime.UtcNow - at;
        return age < TimeSpan.FromSeconds(3) ? s.SysInfo?.LastBoot?.ToUniversalTime()
            : age < TimeSpan.FromSeconds(8) ? null
            : at.AddSeconds(5);
    }

    public static List<ServerInfo> Servers()
    {
        var list = new List<ServerInfo>();
        foreach (var d in Items)
        {
            var s = new ServerInfo
            {
                Name = d.Name,
                HostName = d.Name.ToLowerInvariant() + ".demo.local",
                OperatingSystem = d.Os,
                OsVersion = "10.0",
                Container = d.Ou,
                LastLogon = DateTime.Now.AddDays(-2),
            };
            foreach (var sw in d.Software)
            {
                var u = Uninstall.GetValueOrDefault(sw.Name);
                var e = new SoftwareEntry
                {
                    Name = sw.Name, Publisher = sw.Publisher, InstalledVersion = sw.Inst, Downloadable = true, LatestVersion = sw.Latest,
                    RegistryKey = u.Key ?? sw.Name, QuietUninstallString = u.Quiet, UninstallString = u.Plain,
                };
                e.IsSelected = e.CanUpdate;
                s.Software.Add(e);
            }
            AddPackageSoftware(s);
            s.RefreshCounts();
            list.Add(s);
        }
        return list;
    }

    /// <summary>Beispiel-Serverdoku: aktueller DC, Fileserver mit knappem Speicher und ausstehendem Neustart,
    /// SQL-Server mit veralteter CU, alter App-Server nur per Remote-Registry mit SQL 2016 SP2 (ohne Support).</summary>
    private static SystemInfo Sys(string name, string? os, bool winRm)
    {
        var now = DateTime.Now;
        var build = os?.Contains("2022") == true ? "10.0.20348" : os?.Contains("2019") == true ? "10.0.17763"
            : os?.Contains("Windows 11") == true ? "10.0.26100" : os?.Contains("Windows 10") == true ? "10.0.19045" : "10.0.14393";
        if (!winRm)
        {
            return new SystemInfo
            {
                Collected = now, Source = "Remote-Registry", OsCaption = "Microsoft " + os, OsBuild = build, Ubr = 7428,
                SqlInstances = name == "SRV-APP02"
                    ? new() { new SqlInstance { Name = "MSSQLSERVER", InstanceId = "MSSQL13.MSSQLSERVER", Edition = "Standard Edition", Version = "13.2.5026.0", PatchLevel = "13.2.5888.11", ServiceName = "MSSQLSERVER", ServiceState = "Running", StartMode = "Automatic" } }
                    : new(),
                Warnings = new() { "Nur eingeschränkt erfasst (kein WinRM): keine Hardware, Hotfixes, Rollen und Dienste." },
            };
        }

        var si = new SystemInfo
        {
            Collected = now, Source = "WinRM", OsCaption = "Microsoft " + os, OsBuild = build, Ubr = 3207,
            OsInstallDate = now.AddYears(-2), LastBoot = now.AddDays(-12).AddHours(-3),
            Manufacturer = "VMware, Inc.", Model = "VMware20,1", Serial = "VMware-42 1f 7c 9a",
            CpuName = "Intel(R) Xeon(R) Gold 6338 CPU @ 2.00GHz", CpuSockets = 2, CpuCores = 4, CpuLogical = 4, RamBytes = 16L * 1073741824,
            Disks = new() { new DiskInfo { Drive = "C:", Label = "System", SizeBytes = 100L * 1073741824, FreeBytes = 38L * 1073741824 } },
            Hotfixes = new()
            {
                new HotfixInfo { Id = "KB5068787", Description = "Security Update", InstalledOn = now.AddDays(-6).Date, InstalledBy = "NT AUTHORITY\\SYSTEM" },
                new HotfixInfo { Id = "KB5066131", Description = "Update", InstalledOn = now.AddDays(-36).Date, InstalledBy = "NT AUTHORITY\\SYSTEM" },
            },
            RebootReasons = new(),
            Features = new() { new FeatureInfo { Name = "FileAndStorage-Services", DisplayName = "Datei-/Speicherdienste", Type = "Role" } },
            StoppedAutoServices = new(),
            WatchedServices = new(),
            SqlInstances = new(),
            Warnings = new(),
        };

        switch (name)
        {
            case "SRV-DC01":
                si.Features.Add(new FeatureInfo { Name = "AD-Domain-Services", DisplayName = "Active Directory-Domänendienste", Type = "Role" });
                si.Features.Add(new FeatureInfo { Name = "DNS", DisplayName = "DNS-Server", Type = "Role" });
                si.WatchedServices.Add(new ServiceInfo { Name = "NTDS", DisplayName = "Active Directory-Domänendienste", State = "Running", StartMode = "Auto" });
                si.WatchedServices.Add(new ServiceInfo { Name = "DNS", DisplayName = "DNS-Server", State = "Running", StartMode = "Auto" });
                break;
            case "SRV-FS01":
                si.Disks.Add(new DiskInfo { Drive = "D:", Label = "Daten", SizeBytes = 2048L * 1073741824, FreeBytes = 96L * 1073741824 });
                si.RebootReasons.Add("Component Based Servicing");
                si.Hotfixes.RemoveAt(0); // letzter Patch vor 36 Tagen → kritisch
                si.StoppedAutoServices.Add(new ServiceInfo { Name = "VeeamDeploySvc", DisplayName = "Veeam Installer Service", State = "Stopped", StartMode = "Auto" });
                break;
            case "SRV-SQL01":
                si.RamBytes = 64L * 1073741824;
                si.CpuCores = 8; si.CpuLogical = 8;
                si.SqlInstances.Add(new SqlInstance { Name = "MSSQLSERVER", InstanceId = "MSSQL16.MSSQLSERVER", Edition = "Standard Edition", Version = "16.0.1000.6", PatchLevel = "16.0.4175.1", ServiceName = "MSSQLSERVER", ServiceState = "Running", StartMode = "Auto" });
                si.SqlInstances.Add(new SqlInstance { Name = "SQLEXPRESS", InstanceId = "MSSQL15.SQLEXPRESS", Edition = "Express Edition", Version = "15.0.2000.5", PatchLevel = "15.0.2000.5", ServiceName = "MSSQL$SQLEXPRESS", ServiceState = "Stopped", StartMode = "Manual" });
                si.WatchedServices.Add(new ServiceInfo { Name = "MSSQLSERVER", DisplayName = "SQL Server (MSSQLSERVER)", State = "Running", StartMode = "Auto" });
                si.WatchedServices.Add(new ServiceInfo { Name = "SQLAgent$SQLEXPRESS", DisplayName = "SQL Server-Agent (SQLEXPRESS)", State = "Stopped", StartMode = "Disabled" });
                si.Features.Add(new FeatureInfo { Name = "NET-Framework-45-Features", DisplayName = ".NET Framework 4.8-Funktionen", Type = "Feature" });
                break;
        }
        // M15-04: a demo reboot clears the pending flags and sets the boot time
        lock (DemoRebootAt)
            if (DemoRebootAt.TryGetValue(name, out var at))
            {
                si.RebootReasons.Clear();
                si.LastBoot = at.AddSeconds(5).ToLocalTime();
            }
        return si;
    }

    public static async Task<int> SimulateScanAsync(IReadOnlyList<ServerInfo> servers,
        IProgress<(ServerInfo Server, InventoryResult Result)> progress, CancellationToken ct)
    {
        var reported = 0;
        foreach (var s in servers)
        {
            try { await Task.Delay(300, ct); }
            catch (OperationCanceledException) { return reported; }
            reported++;
            var result = s.Status switch
            {
                ServerStatus.WinRm => new InventoryResult(s.Software.ToList(), "WinRM", null, Sys(s.Name, s.OperatingSystem, true)),
                ServerStatus.RpcSmb => new InventoryResult(s.Software.ToList(), "Remote-Registry", null, Sys(s.Name, s.OperatingSystem, false)),
                _ => new InventoryResult(null, "-", "Keine Verwaltungsports offen."),
            };
            progress.Report((s, result));
        }
        return reported;
    }

    /// <summary>M15-01: demo search for missing Windows updates (WinRM servers only, one WSUS error).</summary>
    public static async Task<int> SimulateUpdatesAsync(IReadOnlyList<ServerInfo> servers,
        IProgress<(ServerInfo Server, UpdateSnapshot Result)> progress, CancellationToken ct)
    {
        var reported = 0;
        var now = DateTime.Now;
        const string sec = "0fa1201d-4330-4fa8-8ae9-b877473b6441", upd = "cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83", def = "e0789628-ce08-4437-be74-2495b842f43b";
        string U(string kb, string title, string cat, string? sev, long mb, int daysAgo, bool reboot) =>
            $"{{\"Kb\":\"{kb}\",\"Title\":\"{title}\",\"Cats\":[\"{cat}\"],\"Severity\":\"{sev}\",\"Size\":{mb * 1024 * 1024}," +
            $"\"Released\":\"{now.AddDays(-daysAgo):o}\",\"Reboot\":{(reboot ? "true" : "false")},\"Id\":\"{Guid.NewGuid()}\",\"BrowseOnly\":false}}";
        foreach (var s in servers)
        {
            try { await Task.Delay(400, ct); }
            catch (OperationCanceledException) { return reported; }
            reported++;
            if (s.Status != ServerStatus.WinRm)
            {
                progress.Report((s, new UpdateSnapshot { Collected = now, Method = "-", Error = "Nur über WinRM möglich (\"Erreichbarkeit prüfen\")." }));
                continue;
            }
            var list = new List<string>
            {
                U("KB5044281", "2026-11 Kumulatives Update für Microsoft server operating system (KB5044281)", sec, "Critical", 612, 12, true),
                U("KB5044089", "2026-11 Kumulatives Update für .NET Framework 3.5 und 4.8 (KB5044089)", sec, "Important", 74, 12, false),
                U("KB2267602", "Security Intelligence-Update für Microsoft Defender Antivirus (KB2267602)", def, null, 95, 1, false),
                U("KB890830", "Tool zum Entfernen bösartiger Software x64 – v5.131 (KB890830)", upd, null, 68, 12, false),
                U("KB5044290", "2026-10 Kumulatives Update Vorschau für Microsoft server operating system (KB5044290)", upd, null, 600, 20, true),
            };
            if (s.Name.Contains("SQL", StringComparison.OrdinalIgnoreCase)) list.Add(U("KB5040936", "Sicherheitsupdate für SQL Server 2022 RTM CU (KB5040936)", sec, "Important", 410, 30, true));
            // M15-03: updates "installed" in this demo session are no longer missing
            list.RemoveAll(u => DemoInstalledUpdates.Any(k => k.StartsWith(s.Name + "|", StringComparison.OrdinalIgnoreCase) && u.Contains($"\"Kb\":\"{k[(s.Name.Length + 1)..]}\"")));
            var wsus = !s.Name.Contains("WEB", StringComparison.OrdinalIgnoreCase);
            var json = wsus && s.Name.Contains("FS", StringComparison.OrdinalIgnoreCase)
                ? "{\"Source\":\"WSUS\",\"WsusServer\":\"http://wsus.demo.local:8530\",\"Seconds\":31.2,\"Error\":\"Es wurde keine Verbindung hergestellt\",\"HResult\":\"0x8024402C\",\"Updates\":[]}"
                : $"{{\"Source\":\"{(wsus ? "WSUS" : "Microsoft Update")}\",\"WsusServer\":{(wsus ? "\"http://wsus.demo.local:8530\"" : "null")},\"Seconds\":47.5,\"Updates\":[{string.Join(",", list)}]}}";
            progress.Report((s, WindowsUpdateService.Build(json, "WinRM", now)));
        }
        return reported;
    }

    /// <summary>"SERVER|KB" installed in this demo session (M15-03); the next demo search leaves them out.</summary>
    private static readonly HashSet<string> DemoInstalledUpdates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// M15-03 demo: the real envelope parser on simulated server JSON. SRV-SQL01 (WinRM, pending reboot): the SQL update
    /// fails to download and .NET needs a license; the CU needs a reboot; the rest installs.
    /// </summary>
    public static async Task SimulateUpdateInstallAsync(IReadOnlyList<UpdateInstallJob> jobs, IProgress<UpdateInstallResult> progress, CancellationToken ct)
    {
        foreach (var job in jobs)
        {
            if (ct.IsCancellationRequested)
            {
                progress.Report(new UpdateInstallResult
                {
                    Server = job.Server,
                    NotStarted = true,
                    Items = job.Updates.Select(u => new UpdateItemResult(u.UpdateId ?? "", u.Kb, u.Title, UpdateOutcome.NotRun, "Abbruch vor dem Start")).ToList(),
                });
                continue;
            }
            await Task.Delay(900, CancellationToken.None);   // a started run is never cancelled
            var sql = job.Server.Name.Contains("SQL", StringComparison.OrdinalIgnoreCase);
            var items = new List<string>();
            var reboot = false;
            foreach (var u in job.Updates)
            {
                var kb = u.Kb;
                string item;
                if (sql && kb == "KB5040936") item = $"\"Phase\":\"download\",\"Code\":4,\"HResult\":\"0x80246007\"";
                else if (sql && kb == "KB5044089") item = "\"Phase\":\"eula\"";
                else
                {
                    var rb = u.RebootRequired && kb == "KB5044281";
                    reboot |= rb;
                    item = $"\"Phase\":\"install\",\"Code\":2,\"Reboot\":{(rb ? "true" : "false")}";
                    DemoInstalledUpdates.Add(job.Server.Name + "|" + kb);
                }
                items.Add($"{{\"Id\":\"{u.UpdateId}\",\"Kb\":\"{kb}\",{item}}}");
            }
            var json = $"{{\"Items\":[{string.Join(",", items)}],\"Reboot\":{(reboot ? "true" : "false")},\"Seconds\":312.4}}";
            var envelope = System.Text.Json.JsonSerializer.Serialize(new { ResultJson = json, Earlier = Array.Empty<object>() });
            progress.Report(UpdateInstallService.ParseEnvelope(envelope, job));
        }
    }

    /// <summary>Beispiel-Ereignisse: DC mit Replikationswarnung und Anmeldefehlern, SQL mit Fehlern, App-Server per RPC.</summary>
    public static async Task<int> SimulateEventsAsync(IReadOnlyList<ServerInfo> servers, int days,
        IProgress<(ServerInfo Server, EventSnapshot Result)> progress, CancellationToken ct)
    {
        var reported = 0;
        var now = DateTime.Now;
        EventGroup G(string log, string provider, int id, int level, int count, double lastHoursAgo, string msg) => new()
        {
            Log = log, Provider = provider, Id = id, Level = level, Count = count,
            Last = now.AddHours(-lastHoursAgo), First = now.AddHours(-lastHoursAgo).AddDays(-Math.Min(days - 1, count / 3.0)), Message = msg,
        };
        foreach (var s in servers)
        {
            try { await Task.Delay(250, ct); }
            catch (OperationCanceledException) { return reported; }
            reported++;
            if (s.Status is not (ServerStatus.WinRm or ServerStatus.RpcSmb))
            {
                progress.Report((s, new EventSnapshot { Collected = now, Method = "-", Error = "Weder WinRM noch RPC erreichbar." }));
                continue;
            }
            var groups = new List<EventGroup>
            {
                G("System", "Microsoft-Windows-DistributedCOM", 10016, 3, 212, 1, "Die anwendungsspezifischen Berechtigungseinstellungen gewähren keine Berechtigung für Lokal Aktivierung für die COM-Serveranwendung …"),
                G("System", "Microsoft-Windows-Time-Service", 129, 3, 4, 30, "NtpClient konnte keinen Domänenpeer als Zeitquelle festlegen …"),
                G("Application", "Microsoft-Windows-Perflib", 1008, 2, 2, 50, "Der Dienst \"BITS\" konnte nicht geöffnet werden …"),
            };
            var logs = new List<EventLogSummary>
            {
                new() { Log = "System", Reason = "Standard" },
                new() { Log = "Application", Reason = "Standard" },
                new() { Log = "Setup", Reason = "Standard" },
            };
            switch (s.Name)
            {
                case "SRV-DC01":
                    logs.Add(new() { Log = "Directory Service", Reason = "AD-Domain-Services" });
                    logs.Add(new() { Log = "DFS Replication", Reason = "AD-Domain-Services" });
                    logs.Add(new() { Log = "DNS Server", Reason = "DNS" });
                    groups.Add(G("Directory Service", "Microsoft-Windows-ActiveDirectory_DomainService", 1925, 3, 6, 5, "Der Versuch, eine Replikationsverknüpfung für die folgende beschreibbare Verzeichnispartition herzustellen, ist fehlgeschlagen …"));
                    groups.Add(G("DFS Replication", "DFSR", 2213, 3, 1, 70, "Der DFS-Replikationsdienst hat beendet …"));
                    groups.Add(G("DNS Server", "Microsoft-Windows-DNS-Server-Service", 4013, 3, 2, 80, "Der DNS-Server wartet darauf, dass Active Directory-Domänendienste die erste Synchronisierung …"));
                    groups.Add(G("Security", "Microsoft-Windows-Security-Auditing", 4625, 0, 37, 0.5, "Fehler beim Anmelden eines Kontos. Konto: svc-backup, Fehlercode 0xC000006A …"));
                    groups.Add(G("Security", "Microsoft-Windows-Security-Auditing", 4740, 0, 1, 26, "Ein Benutzerkonto wurde gesperrt. Konto: m.mueller …"));
                    break;
                case "SRV-SQL01":
                    groups.Add(G("Application", "MSSQLSERVER", 17806, 2, 14, 3, "SSPI-Handshake fehlgeschlagen mit Fehlercode 0x8009030c …"));
                    groups.Add(G("Application", "SQLSERVERAGENT", 208, 3, 3, 20, "SQL Server Scheduled Job 'Backup.Full' – Status: Fehler …"));
                    break;
                case "SRV-FS01":
                    groups.Add(G("System", "disk", 153, 3, 9, 8, "Der E/A-Vorgang an der logischen Blockadresse … wurde wiederholt."));
                    groups.Add(G("System", "Microsoft-Windows-Kernel-Power", 41, 1, 1, 100, "Das System wurde neu gestartet, ohne dass es zuvor ordnungsgemäß heruntergefahren wurde …"));
                    groups.Add(G("System", "Ntfs", 55, 2, 1, 100, "Auf dem Datenträger wurde eine Beschädigung der Dateisystemstruktur festgestellt …"));
                    break;
                case "SRV-APP02":
                    groups.Add(G("Application", "Application Error", 1000, 2, 5, 12, "Name der fehlerhaften Anwendung: erp.exe, Version: 4.2.0.0 …"));
                    break;
            }
            foreach (var l in logs)
            {
                foreach (var g in groups.Where(g => g.Log == l.Log))
                    switch (g.Level) { case 1: l.Critical += g.Count; break; case 2: l.Errors += g.Count; break; case 3: l.Warnings += g.Count; break; }
            }
            if (groups.Any(g => g.Log == "Security"))
                logs.Add(new() { Log = "Security", Reason = "Sicherheit", Audit = groups.Where(g => g.Log == "Security").Sum(g => g.Count) });
            else
                logs.Add(new() { Log = "Security", Reason = "Sicherheit" });
            progress.Report((s, new EventSnapshot
            {
                Collected = now, Method = s.Status == ServerStatus.WinRm ? "WinRM" : "RPC", Days = days, Logs = logs, Groups = groups,
            }));
        }
        return reported;
    }

    public static async Task SimulateReachabilityAsync(IReadOnlyList<ServerInfo> servers, IProgress<int>? progress, CancellationToken ct)
    {
        var done = 0;
        foreach (var s in servers)
        {
            var previous = s.Status;
            s.Status = ServerStatus.Checking;
            try
            {
                await Task.Delay(250, ct);
            }
            catch (OperationCanceledException)
            {
                s.Status = previous;
                throw;
            }
            var d = Items.FirstOrDefault(i => i.Name == s.Name);
            var winrm = d?.WinRm ?? false;
            var rpcSmb = d?.RpcSmb ?? false;
            s.Ping = rpcSmb;
            s.WinRmHttp = winrm;
            s.WinRmHttps = false;
            s.Rpc = rpcSmb;
            s.Smb = rpcSmb;
            s.LastChecked = DateTime.Now;
            s.Status = winrm ? ServerStatus.WinRm : rpcSmb ? ServerStatus.RpcSmb : ServerStatus.Offline;
            progress?.Report(++done);
        }
    }
}
