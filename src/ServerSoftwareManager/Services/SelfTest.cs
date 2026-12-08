using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Offline self-test for tools/check.ps1: <c>ServerSoftwareManager.exe --self-test</c>.
/// Read-only, no network, no servers. Exit code 0 = pass, 1 = failure.
/// The report goes to <c>data\self-test.txt</c> next to the EXE (a WinExe has no console).
/// </summary>
public static class SelfTest
{
    public static string ReportPath => Path.Combine(AppContext.BaseDirectory, "data", "self-test.txt");

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static int Run()
    {
        var log = new StringBuilder();
        int passed = 0, failed = 0;

        void Check(string name, bool ok, string? detail = null)
        {
            if (ok) passed++; else failed++;
            log.AppendLine($"{(ok ? "ok  " : "FAIL")} {name}{(ok || detail == null ? "" : " - " + detail)}");
        }

        void Guard(string name, Action body)
        {
            try { body(); }
            catch (Exception ex) { Check(name, false, ex.GetType().Name + ": " + ex.Message); }
        }

        // --- F-22: data saved before the English UI stays readable ----------
        Guard("Legacy German values (F-22)", () =>
        {
            Check("inventory source 'Lokal' still counts as full", new SystemInfo { Source = "Lokal" }.IsFull
                  && new SystemInfo { Source = "Local" }.IsFull && !new SystemInfo { Source = "Remote Registry" }.IsFull);
        });

        // --- F-26: second reachability pass after a bulk run ----------------
        Guard("Reachability second pass (F-26)", () =>
        {
            ServerInfo S(string n, ServerStatus st) => new() { Name = n, HostName = n + ".example.test", Status = st };
            var bulk = new[] { S("A", ServerStatus.WinRm), S("B", ServerStatus.RpcSmb), S("C", ServerStatus.Limited),
                               S("D", ServerStatus.Offline), S("E", ServerStatus.Unknown) };
            var picked = ReachabilityService.RetryTargets(bulk).Select(s => s.Name).ToList();
            Check("bulk: only limited and offline servers get a second pass", picked.SequenceEqual(new[] { "C", "D" }),
                  string.Join(",", picked));
            Check("single check: no second pass", ReachabilityService.RetryTargets(new[] { S("X", ServerStatus.Offline) }).Count == 0);
            Check("second pass never downgrades: WinRM > RPC/SMB > limited > offline",
                  ReachabilityService.Rank(ServerStatus.WinRm) > ReachabilityService.Rank(ServerStatus.RpcSmb)
                  && ReachabilityService.Rank(ServerStatus.RpcSmb) > ReachabilityService.Rank(ServerStatus.Limited)
                  && ReachabilityService.Rank(ServerStatus.Limited) > ReachabilityService.Rank(ServerStatus.Offline));
            var addrs = ReachabilityService.OrderAddresses(new[] { System.Net.IPAddress.Parse("fd00::1"), System.Net.IPAddress.Parse("192.0.2.1"),
                System.Net.IPAddress.Parse("fd00::2"), System.Net.IPAddress.Parse("192.0.2.2") });
            Check("resolved addresses: IPv4 first, all kept up to the limit (review F-26)",
                  addrs.Count == ReachabilityService.MaxAddresses && addrs[0].ToString() == "192.0.2.1" && addrs[1].ToString() == "192.0.2.2"
                  && addrs[2].ToString() == "fd00::1", string.Join(",", addrs));
            var d = new AppSettings();
            Check("name lookup budget above the probe timeout, second pass narrower than the bulk run",
                  ReachabilityService.DnsTimeoutMs > d.TimeoutMs && ReachabilityService.RetryParallel < d.MaxParallel);
        });

        // --- F-13: a started installer is never ended -----------------------
        Guard("Installer never ended (F-13)", () =>
        {
            foreach (var (name, script) in new[] { ("install", InstallService.RemoteInstallScript), ("uninstall", UninstallService.RemoteScript) })
            {
                Check($"{name} script: no Kill, waits without a limit",
                      !script.Contains("Kill", StringComparison.OrdinalIgnoreCase) && !script.Contains("Stop-Process", StringComparison.OrdinalIgnoreCase)
                      && script.Contains(".WaitForExit()") && !script.Contains("WaitForExit([int]"));
            }
            Check("no exit code = result open, not 'killed'", InstallService.Interpret(null).Text.Contains("result open")
                  && UninstallPlanner.Interpret(null).Text.Contains("result open"));
            Check("runner for install/uninstall sessions has no limit (review F-13)", InstallService.RunLimit == Timeout.InfiniteTimeSpan);
            using (new SlowNotice("selftest", 1)) { }   // disposed before the minute: no log line, no exception
            Check("slow notice disposes cleanly", true);
        });

        // --- F-16: updater (pure parts, no network) -------------------------
        Guard("Updater (F-16)", () =>
        {
            Check("tag v0.10.0 → 0.10.0", SelfUpdate.NormalizeTag("v0.10.0") == "0.10.0");
            Check("tag with suffix refused", SelfUpdate.NormalizeTag("v1.0.0-beta") == null && SelfUpdate.NormalizeTag("1.0") == null);
            Check("0.10.0 newer than 0.9.0", SelfUpdate.IsNewer("v0.10.0", "0.9.0"));
            Check("same or older not newer", !SelfUpdate.IsNewer("0.9.0", "0.9.0") && !SelfUpdate.IsNewer("0.8.9", "0.9.0"));
            Check("current version has three parts", SelfUpdate.NormalizeTag(SelfUpdate.CurrentVersion) != null);

            const string dl = "https://github.com/" + SelfUpdate.Repo + "/releases/download/v1.2.3/";
            var rel = SelfUpdate.ParseRelease("{\"tag_name\":\"v1.2.3\",\"html_url\":\"https://github.com/" + SelfUpdate.Repo + "/releases/tag/v1.2.3\"," +
                "\"body\":\"notes\",\"assets\":[{\"name\":\"apps.json\",\"browser_download_url\":\"" + dl + "apps.json\"}," +
                "{\"name\":\"evil.exe\",\"browser_download_url\":\"https://evil.example/x.exe\"}]}");
            Check("release parsed, foreign asset link dropped", rel != null && rel.Version == "1.2.3" && rel.Assets.ContainsKey("apps.json") && !rel.Assets.ContainsKey("evil.exe"));
            Check("draft and pre-release ignored",
                SelfUpdate.ParseRelease("{\"tag_name\":\"v9.0.0\",\"draft\":true}") == null && SelfUpdate.ParseRelease("{\"tag_name\":\"v9.0.0\",\"prerelease\":true}") == null);
            Check("asset link of another repo refused", !SelfUpdate.IsAllowedAssetUrl("https://github.com/other/repo/releases/download/v1/x.exe")
                  && !SelfUpdate.IsAllowedAssetUrl("http://github.com/" + SelfUpdate.Repo + "/releases/download/v1/x.exe"));
            Check("redirect hosts", SelfUpdate.IsAllowedDownloadHost(new Uri("https://objects.githubusercontent.com/a"))
                  && !SelfUpdate.IsAllowedDownloadHost(new Uri("https://githubusercontent.com.evil.example/a"))
                  && !SelfUpdate.IsAllowedDownloadHost(new Uri("http://objects.githubusercontent.com/a")));
            Check("targets: full build takes the full EXE and catalogs",
                SelfUpdate.TargetOf(SelfUpdate.FullExe, false) == SelfUpdate.FullExe && SelfUpdate.TargetOf(SelfUpdate.SmallExe, false) == null
                && SelfUpdate.TargetOf("apps.json", false) == Path.Combine("config", "apps.json") && SelfUpdate.TargetOf("settings.json", false) == null);
            var h64 = new string('0', 64);
            ReleaseFile Rf(string n) => new(n, h64, 1);
            var full = new[] { Rf(SelfUpdate.FullExe), Rf(SelfUpdate.SmallExe), Rf("apps.json"), Rf("eventlogs.json") };
            var plan = SelfUpdate.Plan(full, false, "SSM.exe");
            Check("plan: EXE (own name) last, catalogs first", plan != null && plan.Count == 3 && plan[^1].Target == "SSM.exe"
                  && plan[0].Target == Path.Combine("config", "apps.json"));
            Check("plan: missing catalog refused (review F-16)", SelfUpdate.Plan(full.Take(3).ToList(), false, "SSM.exe") == null);
            Check("plan: duplicate catalog refused (review F-16)", SelfUpdate.Plan(full.Append(Rf("apps.json")).ToList(), false, "SSM.exe") == null);
            Check("plan: no EXE for this build refused", SelfUpdate.Plan(new[] { Rf(SelfUpdate.FullExe), Rf("apps.json"), Rf("eventlogs.json") }, true, "SSM.exe") == null);
            Check("hops: API only api.github.com, assets only GitHub hosts",
                SelfUpdate.IsAllowedHop(new Uri("https://api.github.com/repos/x"), true) && !SelfUpdate.IsAllowedHop(new Uri("https://objects.githubusercontent.com/a"), true)
                && SelfUpdate.IsAllowedHop(new Uri("https://objects.githubusercontent.com/a"), false) && !SelfUpdate.IsAllowedHop(new Uri("https://evil.example/a"), false));
            Check("targets: small build takes the small EXE",SelfUpdate.TargetOf(SelfUpdate.SmallExe, true) == SelfUpdate.FullExe && SelfUpdate.TargetOf(SelfUpdate.FullExe, true) == null);

            // Vector signed by Windows PowerShell 5.1 (ECDsaCng, as tools/release.ps1 does) with a throwaway key
            const string vPub = "owXWZWvFbcseV1dVJTf1chsPs5tJeCy1dEdTVv1O2PwXdwPoryKdR70dHqz7athBm2G6u8WT8siIGAwTkM3XMg==";
            const string vSig = "6FH8tGwcvMdZkcRpwLvXu4u3mng3pE+1AtIgPqwBNGFUQCHHFc2Ga0s5YS8zJRv38ZWSfRP2ouEig76qGoE06A==";
            var vMan = Convert.FromBase64String("ew0KICAgICJWZXJzaW9uIjogICIxLjIuMyIsDQogICAgIkZpbGVzIjogIFsNCiAgICAgICAgICAgICAgICAgIHsNCiAgICAgICAgICAgICAgICAgICAgICAiTmFtZSI6ICAiYXBwcy5qc29uIiwNCiAgICAgICAgICAgICAgICAgICAgICAiU2hhMjU2IjogICJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiYWJhYmFiIiwNCiAgICAgICAgICAgICAgICAgICAgICAiU2l6ZSI6ICAxMA0KICAgICAgICAgICAgICAgICAgfQ0KICAgICAgICAgICAgICBdDQp9");
            var files = SelfUpdate.VerifyManifest(vMan, vSig, "1.2.3", vPub);
            Check("PowerShell-signed manifest verifies", files != null && files.Count == 1 && files[0].Name == "apps.json" && files[0].Size == 10);
            Check("other version refused (no replay)", SelfUpdate.VerifyManifest(vMan, vSig, "1.2.4", vPub) == null);
            var bad = (byte[])vMan.Clone();
            bad[^3] ^= 1;
            Check("changed manifest refused", SelfUpdate.VerifyManifest(bad, vSig, "1.2.3", vPub) == null);
            // F-17: second vector, signed with a key imported from a recovery key file (release.ps1 -KeyFile path)
            const string rPub = "gqNOjtzokD4HSkRE1mu9otPU3i4lPu5n2dIlguUMKcKDuw2dbdv17WdPBY4y8RvMyqBm7S64GqY2lkNXb8+i7Q==";
            const string rSig = "O57kkZ7ydki7Mzvn/Xc5Y+Dwvjzv/gjgGUoML8po9uCfggmvZ7/JLa0EfHla5s8w5g1n0U/RR1X4Btp6ptF60w==";
            var rMan = Convert.FromBase64String("eyJWZXJzaW9uIjoiMS4yLjMiLCJGaWxlcyI6W3siTmFtZSI6ImFwcHMuanNvbiIsIlNoYTI1NiI6ImNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2RjZGNkY2QiLCJTaXplIjo1fV19");
            Check("F-17: second trusted key verifies", SelfUpdate.VerifyManifest(rMan, rSig, "1.2.3", vPub, rPub) is { Count: 1 });
            Check("F-17: key not in the list refused", SelfUpdate.VerifyManifest(rMan, rSig, "1.2.3", vPub) == null);
            Check("F-17: primary and recovery key configured, distinct, 64 bytes",
                SelfUpdate.TrustedKeys.Length == 2 && SelfUpdate.TrustedKeys.Distinct().Count() == 2
                && SelfUpdate.TrustedKeys.All(k => { try { return Convert.FromBase64String(k).Length == 64; } catch (FormatException) { return false; } }));
            Check("release key does not verify the test vector",SelfUpdate.VerifyManifest(vMan, vSig, "1.2.3") == null);
            Check("garbage signature refused", SelfUpdate.VerifyManifest(vMan, "not base64!", "1.2.3", vPub) == null);

            using var ec = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            var q = ec.ExportParameters(false).Q;
            var pub = Convert.ToBase64String(q.X!.Concat(q.Y!).ToArray());
            byte[] Signed(string json, out string sig)
            {
                var b = System.Text.Encoding.UTF8.GetBytes(json);
                sig = Convert.ToBase64String(ec.SignData(b, System.Security.Cryptography.HashAlgorithmName.SHA256));
                return b;
            }
            var h = new string('a', 64);
            var m1 = Signed("{\"Version\":\"1.2.3\",\"Files\":[{\"Name\":\"..\\\\x.exe\",\"Sha256\":\"" + h + "\",\"Size\":1}]}", out var s1);
            Check("path in a file name refused", SelfUpdate.VerifyManifest(m1, s1, "1.2.3", pub) == null);
            var m2 = Signed("{\"Version\":\"1.2.3\",\"Files\":[{\"Name\":\"apps.json\",\"Sha256\":\"xyz\",\"Size\":1}]}", out var s2);
            Check("bad hash refused", SelfUpdate.VerifyManifest(m2, s2, "1.2.3", pub) == null);
        });

        // --- VersionUtil -----------------------------------------------------
        Guard("VersionUtil", () =>
        {
            Check("8.0.10 > 8.0.9", VersionUtil.Compare("8.0.10", "8.0.9") > 0);
            Check("24.09 == 24.9", VersionUtil.Compare("24.09", "24.9") == 0);
            Check("1.2 == 1.2.0", VersionUtil.Compare("1.2", "1.2.0") == 0);
            Check("v1.2-beta3 < 1.3", VersionUtil.Compare("v1.2-beta3", "1.3") < 0);
            Check("parts=2: 1.2.3 == 1.2.9", VersionUtil.Compare("1.2.3", "1.2.9", 2) == 0);
            Check("null < 1.0", VersionUtil.Compare(null, "1.0") < 0);
        });

        // --- UpdateMatcher ---------------------------------------------------
        Guard("UpdateMatcher", () =>
        {
            Check("MajorOf 17.4.2 = 17", UpdateMatcher.MajorOf("17.4.2") == "17");
            Check("MajorOf null = null", UpdateMatcher.MajorOf(null) == null);
        });

        // --- Architecture from display name (F-03) ---------------------------
        Guard("ArchFromName", () =>
        {
            Check(".NET Runtime (x64) in WOW6432Node = x64", InventoryService.ArchFromName("Microsoft .NET Runtime - 8.0.8 (x64)", "x86") == "x64");
            Check("ASP.NET Core (x64) = x64", InventoryService.ArchFromName("Microsoft ASP.NET Core 8.0.21 - Shared Framework (x64)", "x86") == "x64");
            Check("Desktop Runtime (x64) = x64", InventoryService.ArchFromName("Microsoft Windows Desktop Runtime - 8.0.21 (x64)", "x86") == "x64");
            Check("VC++ x86 in 64-bit hive = x86", InventoryService.ArchFromName("Microsoft Visual C++ 2015-2022 Redistributable (x86) - 14.40.33810", "x64") == "x86");
            Check("Java 32-bit = x86", InventoryService.ArchFromName("Java 8 Update 401 (32-bit)", "x64") == "x86");
            Check("Java 64-bit = x64", InventoryService.ArchFromName("Java 8 Update 401 (64-bit)", "x86") == "x64");
            Check("x86_64 = x64", InventoryService.ArchFromName("Tool x86_64", "x86") == "x64");
            Check("no marker keeps x64 hive", InventoryService.ArchFromName("7-Zip 24.08", "x64") == "x64");
            Check("no marker keeps x86 hive", InventoryService.ArchFromName("Notepad++", "x86") == "x86");
            Check("both markers keep hive", InventoryService.ArchFromName("Runtime (x86 and x64)", "x86") == "x86");
            Check("version digits are no marker", InventoryService.ArchFromName("App 64.0.1", "x86") == "x86");
            Check("word containing x64 is no marker", InventoryService.ArchFromName("Foox64bar", "x86") == "x86");
        });

        // --- http:// links are upgraded, never downgraded (F-04) -------------
        Guard("UpgradeToHttps", () =>
        {
            var sf = DownloadService.UpgradeToHttps(new Uri("http://deac-fra.dl.sourceforge.net/project/keepass/KeePass%202.x/2.62/KeePass-2.62.msi?viasf=1"));
            Check("SourceForge mirror -> https, path and query kept",
                sf.AbsoluteUri == "https://deac-fra.dl.sourceforge.net/project/keepass/KeePass%202.x/2.62/KeePass-2.62.msi?viasf=1", sf.AbsoluteUri);
            Check("https stays https", DownloadService.UpgradeToHttps(new Uri("https://example.org/a.msi")).AbsoluteUri == "https://example.org/a.msi");
            Check("explicit port kept", DownloadService.UpgradeToHttps(new Uri("http://example.org:8080/a.msi")).Port == 8080);
            Check("port 80 becomes 443", DownloadService.UpgradeToHttps(new Uri("http://example.org:80/a.msi")).IsDefaultPort);
            var safe = DownloadService.SafeSource("https://user:pw@dl.example.org/x/setup.msi?sig=TOKEN123&exp=1");
            Check("SafeSource drops user info and query (review F-04)", safe == "https://dl.example.org/x/setup.msi?…" && !safe.Contains("TOKEN123") && !safe.Contains("pw"), safe);
            Check("URL cache key without secrets (review F-04 round 2)", WebSourceService.CacheKey("https://a.example/x.msi") == "https://a.example/x.msi"
                && WebSourceService.CacheKey("https://a.example/x.msi?token=SECRET").StartsWith("sha256:") && !WebSourceService.CacheKey("https://u:pw@a.example/x").Contains("pw"));
            // Cache path: a signed file in the repo that does not match the source SHA256 is not used
            var cacheDir = Path.Combine(Path.GetTempPath(), "ssm-dl-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                // RequireSignature off isolates the hash rule: before the fix this returned the cached file
                var s = new AppSettings { RepoPath = cacheDir, RequireSignature = false };
                var vdir = Directory.CreateDirectory(Path.Combine(cacheDir, "app", "1.0")).FullName;
                File.WriteAllText(Path.Combine(vdir, "setup.msi"), "not the real file");
                File.WriteAllText(Path.Combine(vdir, "download.json"), "{\"File\":\"setup.msi\"}");
                using var ds = new DownloadService();
                var task = Task.Run(() => ds.DownloadAsync(s, "app", "1.0", "ftp://invalid/x", new string('A', 64), null, CancellationToken.None));
                var r = task.Wait(TimeSpan.FromSeconds(20)) ? task.Result : new DownloadResult("timeout", false, null, "Zeitüberschreitung im Self-Test");
                Check("cached file with wrong SHA256 is not returned", r.FilePath == null, r.Error);
            }
            finally
            {
                try { Directory.Delete(cacheDir, true); } catch { /* temp */ }
            }
        });

        // --- Updates despite support end (F-02) ------------------------------
        Guard("EolStatus", () =>
        {
            var today = DateTime.Today;
            EolInfo Ended(string cycle) => new("dotnet", ".NET", new EolRelease(cycle, null, false, true, today.AddDays(-9), null, null));
            SoftwareEntry Sw(string installed, string? latest, EolInfo? eol, SoftwareCategory cat = SoftwareCategory.Eol) =>
                new() { Name = "Microsoft .NET Runtime (x64)", InstalledVersion = installed, LatestVersion = latest, Eol = eol, Category = cat, Downloadable = true };

            var a = Sw("8.0.8", "8.0.34", Ended("8.0"));
            Check("EOL + newer in line = Outdated, installable", a.Status == SoftwareStatus.Outdated && a.CanUpdate && a.SupportEnded);
            Check("EOL + newest of line = Eol", Sw("8.0.34", "8.0.34", Ended("8.0")).Status == SoftwareStatus.Eol);
            Check("EOL + no source = Eol", Sw("8.0.8", null, Ended("8.0")).Status == SoftwareStatus.Eol);
            var b = Sw("8.0.8", "10.0.1", Ended("8.0"));
            Check("EOL + only new major = Eol, hint", b.Status == SoftwareStatus.Eol && b.NoteText!.Contains("new major version"));
            Check("user rule eol (no EolInfo, no latest) = Eol", Sw("6.2.0.0", null, null).Status == SoftwareStatus.Eol);
            Check("Evergreen line end (no EolInfo) + newer = Outdated", Sw("8.0.8", "8.0.34", null).Status == SoftwareStatus.Outdated);
            Check("Evergreen EOL without cycle: 3.8 -> 3.13 withheld (round 2)", Sw("3.8.10", "3.13.1", null).Status == SoftwareStatus.Eol);
            Check("not EOL = Outdated", Sw("8.0.8", "8.0.34", null, SoftwareCategory.Checked).Status == SoftwareStatus.Outdated && !Sw("1", "2", null, SoftwareCategory.Checked).SupportEnded);
            Check("InLine 8.0 / 8.01 = false", !EolService.InLine("8.0", "8.0.1", "8.01"));
            Check("InLine Java 1.8.0_202 / 1.8.0_421 cycle 8", EolService.InLine("8", "1.8.0_202", "1.8.0_421"));
            Check("InLine Python 3.8 -> 3.13 = false", !EolService.InLine("3.8", "3.8.10", "3.13.1"));
            Check("InLine with v prefix: v3.8.10 -> 3.13.1 = false (review F-02)", !EolService.InLine("3.8", "v3.8.10", "3.13.1"));
            Check("InLine without evidence = false", !EolService.InLine("3.8", "2024.1", "2024.5"));
            Check("Evergreen EOL + new major = Eol (review F-02)", Sw("8.0.8", "10.0.1", null).Status == SoftwareStatus.Eol);
            Check("support text 'ended' without date", Sw("8.0.8", null, null).SupportText == "ended");
            var pkgRow = new SoftwareEntry { Name = "Contoso Agent", InstalledVersion = "4.1", LatestVersion = "4.2", Category = SoftwareCategory.Checked,
                Downloadable = true, IsPackage = true, LatestUri = PackageStore.UriPrefix + "contoso/4.2" };
            Check("package row: installable, never downloadable (review M9-01)", pkgRow.CanUpdate && !pkgRow.CanDownload);
        });

        // --- Clients: detection, AD filter, Windows 10/11 support end (M19) ----
        Guard("Clients", () =>
        {
            Check("Windows 11 Pro = client", ServerInfo.IsClientOs("Windows 11 Pro"));
            Check("Microsoft Windows 10 Enterprise = client", ServerInfo.IsClientOs("Microsoft Windows 10 Enterprise"));
            Check("Windows Server 2022 = server", !ServerInfo.IsClientOs("Windows Server 2022 Standard"));
            Check("unknown OS = server", !ServerInfo.IsClientOs(null) && !ServerInfo.IsClientOs(""));
            var srv = new ServerInfo { Name = "S", HostName = "s", OperatingSystem = "Windows 11 Pro" };
            ServerInfo Dev(string? ad, string? caption) => new()
            {
                Name = "D", HostName = "d", OperatingSystem = ad,
                SysInfo = caption == null ? null : new SystemInfo { OsCaption = caption },
            };
            Check("AD client stays client with stale server scan (review M19)", Dev("Windows 11 Pro", "Microsoft Windows Server 2025").IsClient);
            Check("AD client stays client with blank scan caption (review M19)", Dev("Windows 11 Pro", "  ").IsClient);
            Check("manual host with client scan = client", Dev(null, "Microsoft Windows 10 Pro").IsClient);

            // Change gate: clients and unknown OS are inventory-only
            var server = Dev("Windows Server 2022 Standard", "Microsoft Windows Server 2022 Standard");
            var client = Dev("Windows 11 Pro", null);
            var unknown = Dev(null, null);
            Check("gate: server may change", ChangeGate.CanChange(server));
            Check("gate: client refused", ChangeGate.Refusal(client) is string r1 && r1.Contains("Client"));
            Check("gate: unknown OS refused (review M19)", !ChangeGate.CanChange(unknown) && !ChangeGate.CanChange(Dev(null, " ")));
            // F-12: separate pages; unknown OS counts as server (listed under Server, still inventory-only)
            Check("server page: servers and unknown, no clients",
                  ServerInfo.ListedOn("server", server) && ServerInfo.ListedOn("server", unknown) && !ServerInfo.ListedOn("server", client));
            Check("clients page: clients only", ServerInfo.ListedOn("clients", client) && !ServerInfo.ListedOn("clients", server) && !ServerInfo.ListedOn("clients", unknown));
            Check("other pages: everything", ServerInfo.ListedOn("software", client) && ServerInfo.ListedOn("software", server));
            var split = ChangeGate.Split(new[] { (server, 1), (client, 2), (unknown, 3) });
            Check("gate: mixed jobs keep only the server", split.Allowed.Count == 1 && split.Allowed[0].Server == server && split.Refused.Count == 2);
            var picker = ChangeGate.PackageTargets(new[] { server, client, unknown });
            Check("gate: package picker lists only the server", picker.Count == 1 && picker[0] == server);

            var fs = AdService.Filter(clients: false, includeDisabled: false);
            var fc = AdService.Filter(clients: true, includeDisabled: true);
            Check("AD server filter unchanged", fs == "(&(objectCategory=computer)(operatingSystem=*Server*)(!(userAccountControl:1.2.840.113556.1.4.803:=2)))", fs);
            Check("AD client filter excludes servers", fc == "(&(objectCategory=computer)(operatingSystem=Windows*)(!(operatingSystem=*Server*)))", fc);

            using var eol = new EolService();
            const string json = """
                {"result":{"label":"Microsoft Windows","releases":[
                {"name":"11-24h2-e-lts","label":"11 24H2 (E) (LTS)","isLts":true,"isEol":false,"eolFrom":"2029-10-09","latest":{"name":"10.0.26100"}},
                {"name":"11-24h2-e","label":"11 24H2 (E)","isLts":false,"isEol":false,"eolFrom":"2027-10-12","latest":{"name":"10.0.26100"}},
                {"name":"11-24h2-w","label":"11 24H2 (W)","isLts":false,"isEol":false,"eolFrom":"2026-10-13","latest":{"name":"10.0.26100"}},
                {"name":"10-22h2","label":"10 22H2","isLts":false,"isEol":true,"eolFrom":"2025-10-14","eoesFrom":"2028-10-10","latest":{"name":"10.0.19045"}},
                {"name":"10-21h2-iot-lts","label":"10 21H2 IoT (LTS)","isLts":true,"isEol":false,"eolFrom":"2032-01-13","latest":{"name":"10.0.19044"}},
                {"name":"10-21h2-e-lts","label":"10 21H2 (E) (LTS)","isLts":true,"isEol":false,"eolFrom":"2027-01-12","latest":{"name":"10.0.19044"}}
                ]}}
                """;
            Check("windows EOL data loads", eol.TryLoad(EolService.WindowsClient, json));
            string? Rel(string caption, string build) => eol.FindOs(caption, build)?.Release.Name;
            Check("11 Pro 26100 = 24h2-w", Rel("Microsoft Windows 11 Pro", "10.0.26100") == "11-24h2-w", Rel("Microsoft Windows 11 Pro", "10.0.26100"));
            Check("11 Enterprise 26100 = 24h2-e", Rel("Microsoft Windows 11 Enterprise", "10.0.26100") == "11-24h2-e");
            Check("11 Enterprise LTSC = e-lts", Rel("Microsoft Windows 11 Enterprise LTSC 2024", "10.0.26100") == "11-24h2-e-lts");
            Check("10 IoT Enterprise LTSC = iot-lts", Rel("Microsoft Windows 10 IoT Enterprise LTSC 2021", "10.0.19044") == "10-21h2-iot-lts");
            Check("10 Pro 22H2 from AD build = 10-22h2, ended", eol.FindOs("Windows 10 Pro", "10.0 (19045)") is { } e10
                && e10.Release.Name == "10-22h2" && e10.Reached(new DateTime(2026, 1, 1)));
            Check("EOL of AD client with stale server scan uses AD (review M19)", eol.FindOsFor(new ServerInfo { Name = "D", HostName = "d", OperatingSystem = "Windows 11 Pro", OsVersion = "10.0 (26100)", SysInfo = new SystemInfo { OsCaption = "Microsoft Windows Server 2025", OsBuild = "10.0.26100" } })?.Release.Name == "11-24h2-w");
            Check("EOL of client with blank scan caption uses AD", eol.FindOsFor(new ServerInfo { Name = "D", HostName = "d", OperatingSystem = "Windows 10 Pro", OsVersion = "10.0 (19045)", SysInfo = new SystemInfo { OsCaption = " " } })?.Release.Name == "10-22h2");

            // Reload: state moves only to the same host and kind (re-review M19-01)
            ServerInfo Host(string host, string? os) => new() { Name = "PC1", HostName = host, OperatingSystem = os };
            var oldSrv = Dev("Windows Server 2022", "Microsoft Windows Server 2022");
            var oldScanned = new ServerInfo { Name = "PC1", HostName = "pc1.a.local", SysInfo = new SystemInfo { OsCaption = "Microsoft Windows Server 2022" } };
            Check("state carries over: same host, same kind", ServerInfo.StateCarriesOver(oldScanned, Host("pc1.a.local", "Windows Server 2022")));
            Check("state not to other FQDN with same short name", !ServerInfo.StateCarriesOver(oldScanned, Host("pc1.b.local", null)));
            Check("state not to a client reusing a server name", !ServerInfo.StateCarriesOver(oldScanned, Host("pc1.a.local", "Windows 11 Pro")));
            Check("manual host (no AD OS) keeps its own state", ServerInfo.StateCarriesOver(oldScanned, Host("PC1.A.LOCAL", null)) && oldSrv.OsKnown);

            Check("state not from AD entry to manual entry (final M19)",
                !ServerInfo.StateCarriesOver(oldScanned, new ServerInfo { Name = "PC1", HostName = "pc1.a.local", IsManual = true }));
            Check("client EOL never mixes scan name with AD build (final M19)",
                eol.FindOsFor(new ServerInfo { Name = "D", HostName = "d", OperatingSystem = "Windows 10 Pro", OsVersion = "10.0 (19045)", SysInfo = new SystemInfo { OsCaption = "Microsoft Windows 11 Pro" } }) == null
                && eol.FindOsFor(new ServerInfo { Name = "D", HostName = "d", OperatingSystem = "Windows 10 Pro", OsVersion = "10.0 (19045)", SysInfo = new SystemInfo { OsCaption = "Microsoft Windows 10 Pro" } })?.Release.Name == "10-22h2"
                && eol.FindOsFor(new ServerInfo { Name = "D", HostName = "d", OperatingSystem = null, OsVersion = "10.0 (19045)", SysInfo = new SystemInfo { OsCaption = "Microsoft Windows 11 Pro" } }) == null);

            Check("unknown client build = null", Rel("Windows 11 Pro", "10.0.99999") == null);
            Check("11 Pro Education = W, not E (review M19)", Rel("Microsoft Windows 11 Pro Education", "10.0.26100") == "11-24h2-w");
            Check("11 Education = E", Rel("Microsoft Windows 11 Education", "10.0.26100") == "11-24h2-e");
            Check("10 Pro on LTSC-only build = unknown, no LTSC date (review M19)", Rel("Microsoft Windows 10 Pro", "10.0.19044") == null);
            Check("10 Enterprise LTSC 2021 = e-lts", Rel("Microsoft Windows 10 Enterprise LTSC 2021", "10.0.19044") == "10-21h2-e-lts");
            Check("server caption does not use client data", eol.FindOs("Windows Server 2025", "10.0.26100") == null);
            Check("Needed adds windows only with clients",
                EolService.Needed(new[] { srv }, new AppCatalog()).Contains(EolService.WindowsClient)
                && !EolService.Needed(new[] { new ServerInfo { Name = "X", HostName = "x", OperatingSystem = "Windows Server 2022" } }, new AppCatalog()).Contains(EolService.WindowsClient));
        });

        // --- One installation per app: side-by-side major upgrades (F-05) -------
        Guard("SideBySide", () =>
        {
            var sbs = new AppDefinition { Id = "ssms20", SideBySide = true, Family = "ssms" };
            var plain = new AppDefinition { Id = "7zip" };
            var pkg = new AppDefinition { Id = "pkg-mon", Source = "package" };
            SoftwareEntry Sw(string id, string inst, string latest) =>
                new() { Name = id, AppId = id, InstalledVersion = inst, LatestVersion = latest, Architecture = "x64", Downloadable = true, Category = SoftwareCategory.Checked };
            Check("F-05: SSMS 19 (16.0.x) -> 20.2 is a side-by-side major upgrade", SideBySide.IsMajorUpgrade(Sw("ssms20", "16.0.19061.0", "20.2.1"), sbs));
            Check("F-05: same major is no major upgrade", !SideBySide.IsMajorUpgrade(Sw("ssms20", "20.1.10", "20.2.1"), sbs));
            Check("F-05: app without SideBySide may change major", !SideBySide.IsMajorUpgrade(Sw("7zip", "19.00", "24.09"), plain));
            Check("F-05: own package changing major = side by side (same rule as the picker)", SideBySide.IsMajorUpgrade(Sw("pkg-mon", "2.0", "3.1.0"), pkg)
                && SideBySide.Block(Sw("pkg-mon", "2.0", "3.1.0"), pkg)!.Contains("package"));
            Check("F-05: new install (no installed version) never", !SideBySide.IsMajorUpgrade(new SoftwareEntry { Name = "x", InstalledVersion = null, LatestVersion = "20" }, sbs));

            var e = Sw("ssms20", "16.0.19061.0", "20.2.1");
            e.SideBySideBlock = SideBySide.Block(e, sbs);
            e.RefreshStatus();
            Check("F-05: major upgrade never installable, hint says what to do (review F-05)", e.Status == SoftwareStatus.Outdated && !e.CanUpdate
                && e.SideBySideBlock!.Contains("Switch to new major version"));

            var same = Sw("ssms20", "20.1.10", "20.2.1");
            same.SideBySideBlock = SideBySide.Block(same, sbs);
            same.RefreshStatus();
            Check("F-05: same-major update stays installable", same.CanUpdate);

            // M9-09 + F-05: another SSMS of the family counts as installed
            var ssms21 = new AppDefinition { Id = "ssms21", Family = "ssms" };
            var defs = new Dictionary<string, AppDefinition>(StringComparer.OrdinalIgnoreCase) { ["ssms20"] = sbs, ["ssms21"] = ssms21, ["7zip"] = plain };
            AppDefinition? ById(string? id) => id != null && defs.TryGetValue(id, out var d) ? d : null;
            Check("F-05: family member blocks a new install", SideBySide.FamilyMember(new[] { Sw("ssms20", "16.0.1", "20.2") }, ssms21, ById) != null
                && SideBySide.FamilyMember(new[] { Sw("7zip", "24.09", "24.09") }, ssms21, ById) == null
                && SideBySide.FamilyMember(new[] { Sw("ssms20", "16.0.1", "20.2") }, plain, ById) == null);
            var ssms21m = new AppDefinition { Id = "ssms21", Family = "ssms", FamilyMatch = "^(Microsoft )?SQL Server Management Studio" };
            Check("F-05: unmapped family member (SSMS 17) found by name (re-review)",
                SideBySide.FamilyMember(new[] { new SoftwareEntry { Name = "Microsoft SQL Server Management Studio 17", InstalledVersion = "14.0.17289.0" } }, ssms21m, ById) != null);
            Check("F-05: unknown installed version not reported as old", SideBySide.OlderLeft(new[] { new SoftwareEntry { Name = "a", InstalledVersion = null } }, "1.0", null).Count == 0);

            // "alte Version noch vorhanden": only older versions, not x86/x64 of the same version
            var after = new[] { Sw("a", "8.0.22", "8.0.22"), Sw("a", "8.0.11", "8.0.22"), new SoftwareEntry { Name = "a", InstalledVersion = "8.0.22", Architecture = "x86" } };
            Check("F-05: older left behind reported, same version not (review F-05)", SideBySide.OlderLeft(after, "8.0.22", 3).SequenceEqual(new string?[] { "8.0.11" })
                && SideBySide.OlderLeft(new[] { after[0], after[2] }, "8.0.22", 3).Count == 0);
        });

        // --- Guided switch to a new major (F-10) --------------------------------
        Guard("MajorSwitch", () =>
        {
            var ssms20 = new AppDefinition { Id = "ssms20", SideBySide = true, Family = "ssms", FamilyMatch = "^(Microsoft )?SQL Server Management Studio" };
            var ssms21 = new AppDefinition { Id = "ssms21", Family = "ssms", FamilyMatch = "^(Microsoft )?SQL Server Management Studio" };
            AppDefinition? ById(string? id) => id == "ssms20" ? ssms20 : id == "ssms21" ? ssms21 : null;
            SoftwareEntry Old(string name = "SQL Server Management Studio 19", string inst = "16.0.19061.0", string latest = "20.2.1",
                string uri = "https://x/ssms20.exe", string sha = "AA", string key = "{OLD}") =>
                new() { Name = name, AppId = "ssms20", InstalledVersion = inst, LatestVersion = latest, LatestUri = uri, LatestSha256 = sha,
                        RegistryKey = key, Architecture = "x86", Downloadable = true, Category = SoftwareCategory.Checked };
            ServerInfo Srv(string name, params SoftwareEntry[] sw)
            {
                var s = new ServerInfo { Name = name, HostName = name.ToLowerInvariant() + ".demo.local", OperatingSystem = "Windows Server 2022" };
                foreach (var e in sw) s.Software.Add(e);
                return s;
            }
            bool NotBlocked(string n, string? p) => false;
            string Key(SoftwareEntry e, AppDefinition d) => RepoRetention.InstallKey(e, d, false);
            (List<SwitchItem> Ok, List<(SwitchCandidate Candidate, string Reason)> Refused) P(params SwitchCandidate[] c) =>
                MajorSwitch.Plan(c, ById, NotBlocked, Key, false);

            var o = Old(); var s1 = Srv("SRV-A", o);
            var p1 = P(new SwitchCandidate(s1, o, ssms20, true));
            Check("F-10: single SSMS 19 on a fresh scan = one switch", p1.Ok.Count == 1 && p1.Ok[0].New.InstalledVersion == null && p1.Ok[0].New.LatestUri == "https://x/ssms20.exe");
            Check("F-10: stale or non-WinRM scan refused", P(new SwitchCandidate(s1, o, ssms20, false)).Ok.Count == 0);
            var o18 = Old("SQL Server Management Studio 18", "15.0.18424.0", key: "{OLD18}");
            var s2 = Srv("SRV-B", o, o18);
            Check("F-10: two versions of the family selected on one server = none (re-review)",
                P(new SwitchCandidate(s2, o, ssms20, true), new SwitchCandidate(s2, o18, ssms20, true)).Ok.Count == 0);
            Check("F-10: unselected other version on the server = refused before any change", P(new SwitchCandidate(s2, o, ssms20, true)).Ok.Count == 0);
            var s3 = Srv("SRV-C", o, new SoftwareEntry { Name = "Microsoft SQL Server Management Studio 17", InstalledVersion = "14.0.1" });
            Check("F-10: unmapped family member (SSMS 17) refused", P(new SwitchCandidate(s3, o, ssms20, true)).Ok.Count == 0);
            var s4 = Srv("SRV-D", o, new SoftwareEntry { Name = "SQL Server Management Studio 21", AppId = "ssms21", InstalledVersion = "21.0" });
            Check("F-10: other family id (SSMS 21) refused", P(new SwitchCandidate(s4, o, ssms20, true)).Ok.Count == 0);
            var down = Old(inst: "20.2.1", latest: "19.9"); var s5 = Srv("SRV-E", down);
            Check("F-10: downgrade never a switch (re-review)", P(new SwitchCandidate(s5, down, ssms20, true)).Ok.Count == 0);
            var blockedPlan = MajorSwitch.Plan(new[] { new SwitchCandidate(s1, o, ssms20, true) }, ById, (n, p) => n.Contains("Studio 20"), Key, false);
            Check("F-10: target name on the unwanted list refused before the uninstall (re-review)", blockedPlan.Ok.Count == 0
                && MajorSwitch.TargetNames(o).Contains("SQL Server Management Studio 20"));
            var oA = Old(uri: "https://x/a.exe", sha: "AA"); var oB = Old(uri: "https://x/b.exe", sha: "BB", key: "{B}");
            var sA = Srv("SRV-F", oA); var sB = Srv("SRV-G", oB);
            Check("F-10: different installers for one repo key refused (re-review)",
                P(new SwitchCandidate(sA, oA, ssms20, true), new SwitchCandidate(sB, oB, ssms20, true)).Ok.Count == 0);
            var oC = Old(key: "{C}"); var sC = Srv("SRV-H", oC);
            Check("F-10: same installer on two servers = both", P(new SwitchCandidate(s1, o, ssms20, true), new SwitchCandidate(sC, oC, ssms20, true)).Ok.Count == 2);

            // review F-10 (option B)
            Check("F-10: unknown installed major ('-', 'Preview') refused", MajorSwitch.Refusal(Old(inst: "-"), ssms20, false) != null
                && MajorSwitch.Refusal(Old(inst: "Preview"), ssms20, false) != null && MajorSwitch.Refusal(Old(), ssms20, false) == null);
            var preview = Old("Microsoft SQL Server Management Studio 19.0 Preview 3");
            Check("F-10: preview name maps to '… Studio 20' (review)", MajorSwitch.TargetNames(preview).Contains("Microsoft SQL Server Management Studio 20"));
            var sP = Srv("SRV-P", preview);
            Check("F-10: preview target on the unwanted list refused", MajorSwitch.Plan(new[] { new SwitchCandidate(sP, preview, ssms20, true) }, ById,
                (n, p) => System.Text.RegularExpressions.Regex.IsMatch(n, "Management Studio 20"), Key, false).Ok.Count == 0);
            var oE1 = Old(uri: "https://x/same.exe", sha: "AA", key: "{E1}"); var oE2 = Old(uri: "https://x/same.exe", sha: "BB", key: "{E2}");
            var oN1 = Old(uri: "https://x/a.exe", sha: "", key: "{N1}"); var oN2 = Old(uri: "https://x/b.exe", sha: "", key: "{N2}");
            Check("F-10: same URL, different hash = conflict", P(new SwitchCandidate(Srv("SRV-E1", oE1), oE1, ssms20, true), new SwitchCandidate(Srv("SRV-E2", oE2), oE2, ssms20, true)).Ok.Count == 0);
            Check("F-10: different URL, no hash = conflict", P(new SwitchCandidate(Srv("SRV-N1", oN1), oN1, ssms20, true), new SwitchCandidate(Srv("SRV-N2", oN2), oN2, ssms20, true)).Ok.Count == 0);

            var pilotSrv = Srv("SRV-PIL"); pilotSrv.PilotText = "Pilot";
            var prodItem = new SwitchItem(Srv("SRV-PROD"), Old(key: "{PR}"), MajorSwitch.NewEntry(Old(key: "{PR}")), ssms20);
            var pilotItem = new SwitchItem(pilotSrv, Old(key: "{PI}"), MajorSwitch.NewEntry(Old(key: "{PI}")), ssms20);
            Check("F-10: no pilot ever had the app = production allowed (like M6-09, re-review)",
                MajorSwitch.PilotRefusal(prodItem, new[] { pilotSrv }) == null);
            var removedHist = new[] { new InstallRecord { Action = "uninstall", Success = true, Server = "SRV-PIL", AppId = "ssms20", Software = "SQL Server Management Studio 19" } };
            Check("F-10: pilot that removed the old one but has no target blocks production (across runs, re-review)",
                MajorSwitch.PilotRefusal(prodItem, new[] { pilotSrv }, removedHist) != null);
            var pilot2 = Srv("SRV-PIL2", Old(key: "{P2}")); pilot2.PilotText = "Pilot";
            var pilotDone = Srv("SRV-PIL3", new SoftwareEntry { Name = "SQL Server Management Studio 20", AppId = "ssms20", InstalledVersion = "20.2.1" }); pilotDone.PilotText = "Pilot";
            Check("F-10: every participating pilot must show the target (re-review)", MajorSwitch.PilotRefusal(prodItem, new[] { pilotDone, pilot2 }) != null
                && MajorSwitch.PilotRefusal(prodItem, new[] { pilotDone }) == null);
            Check("F-10: release versions only ('Preview 3' is no release)", MajorSwitch.IsRelease("16.0.19061.0") && MajorSwitch.IsRelease("v20.2.1")
                && !MajorSwitch.IsRelease("Preview 3") && !MajorSwitch.IsRelease("-") && MajorSwitch.Refusal(Old(latest: "Preview 21"), ssms20, false) != null);
            Check("F-10: target names with and without 'Microsoft '", MajorSwitch.TargetNames(Old("SQL Server Management Studio 19.0 Preview 3")).Contains("Microsoft SQL Server Management Studio 20"));
            pilotSrv.Software.Add(new SoftwareEntry { Name = "SQL Server Management Studio 20", AppId = "ssms20", InstalledVersion = "20.2.1" });
            Check("F-10: pilot shows the target = production allowed", MajorSwitch.PilotRefusal(prodItem, new[] { pilotSrv }) == null
                && MajorSwitch.PilotRefusal(prodItem, Array.Empty<ServerInfo>()) == null && MajorSwitch.PilotRefusal(pilotItem, new[] { pilotSrv }) == null);
            var sp = MajorSwitch.SplitPilots(new[] { pilotItem, prodItem }, true);
            Check("F-10: mixed batch runs pilots only (review)", sp.Run.Count == 1 && sp.Run[0] == pilotItem && sp.Later.Count == 1
                && MajorSwitch.SplitPilots(new[] { pilotItem, prodItem }, false).Run.Count == 2);

            // Hand-over after the uninstall: only verified removals, nothing of the family left, one target per server
            var item = p1.Ok[0];
            s1.Software.Clear();
            var after = MajorSwitch.AfterUninstall(new[] { item }, _ => true, ById, NotBlocked);
            Check("F-10: verified removal and empty family = install", after.Install.Count == 1);
            Check("F-10: removal not verified (OFFEN/failed/declined) = no install (re-review)",
                MajorSwitch.AfterUninstall(new[] { item }, _ => false, ById, NotBlocked).Install.Count == 0);
            s1.Software.Add(new SoftwareEntry { Name = "Microsoft SQL Server Management Studio 17", InstalledVersion = "14.0.1" });
            Check("F-10: family member found after the rescan = no install", MajorSwitch.AfterUninstall(new[] { item }, _ => true, ById, NotBlocked).Install.Count == 0);
            s1.Software.Clear();
            var twin = new SwitchItem(s1, Old(key: "{T}"), MajorSwitch.NewEntry(Old(key: "{T}")), ssms20);
            Check("F-10: two targets for one server = nothing installed", MajorSwitch.AfterUninstall(new[] { item, twin }, _ => true, ById, NotBlocked).Install.Count == 0);
        });

        // --- Winget fallback per architecture (F-09) ----------------------------
        Guard("WingetFallbackArch", () =>
        {
            var def = new AppDefinition { Id = "app", Evergreen = "App" };   // Evergreen, no {arch}
            var key = UpdateMatcher.Key(def, "x86", null);
            Check("F-09: plain key shared by x86 and x64", key == UpdateMatcher.Key(def, "x64", null));
            Check("F-09: fallback key per arch", UpdateMatcher.FallbackKey(key, "x86") != UpdateMatcher.FallbackKey(key, "x64")
                && UpdateMatcher.FallbackKey(key, null) == UpdateMatcher.FallbackKey(key, "x64"));
            var cache = new LatestCache();
            cache.Entries[key] = new LatestInfo { Error = "Evergreen kaputt" };
            cache.Entries[UpdateMatcher.FallbackKey(key, "x86")] = new LatestInfo { Version = "2.0", Uri = "https://x/app-x86.exe", WingetId = "A.App", Arch = "x86" };
            cache.Entries[UpdateMatcher.FallbackKey(key, "x64")] = new LatestInfo { Version = "2.0", Uri = "https://x/app-x64.exe", WingetId = "A.App", Arch = "x64" };
            Check("F-09: x86 installation gets the x86 fallback", UpdateMatcher.Lookup(cache, def, "x86", null)?.Uri == "https://x/app-x86.exe");
            Check("F-09: x64 installation gets the x64 fallback", UpdateMatcher.Lookup(cache, def, "x64", null)?.Uri == "https://x/app-x64.exe");
            var onlyX64 = new LatestCache();
            onlyX64.Entries[key] = new LatestInfo { Error = "Evergreen kaputt" };
            onlyX64.Entries[UpdateMatcher.FallbackKey(key, "x64")] = new LatestInfo { Version = "2.0", Uri = "https://x/app-x64.exe", WingetId = "A.App", Arch = "x64" };
            Check("F-09: no fallback for x86 = Evergreen error, never the x64 file", UpdateMatcher.Lookup(onlyX64, def, "x86", null)?.Error == "Evergreen kaputt");
            var legacy = new LatestCache();
            legacy.Entries[key] = new LatestInfo { Version = "2.0", Uri = "https://x/app-x64.exe", WingetId = "A.App" };
            Check("F-09: old shared fallback under the plain key ignored", UpdateMatcher.Lookup(legacy, def, "x86", null) == null);
            var ok = new LatestCache();
            ok.Entries[key] = new LatestInfo { Version = "2.1", Uri = "https://x/app.exe" };
            ok.Entries[UpdateMatcher.FallbackKey(key, "x86")] = new LatestInfo { Version = "2.0", Uri = "https://x/app-x86.exe", WingetId = "A.App", Arch = "x86" };
            Check("F-09: working Evergreen wins over an old fallback", UpdateMatcher.Lookup(ok, def, "x86", null)?.Version == "2.1");
            var wdef = new AppDefinition { Id = "w", Source = "winget", WingetId = "A.App" };
            var wc = new LatestCache();
            wc.Entries[UpdateMatcher.Key(wdef, "x64", null)] = new LatestInfo { Version = "1", WingetId = "A.App" };
            Check("F-09: own winget source unchanged", UpdateMatcher.Lookup(wc, wdef, "x64", null)?.Version == "1");

            SoftwareEntry E(string arch, bool winget) => new() { Name = "App", AppId = "app", Architecture = arch, LatestVersion = "2.0", LatestFromWinget = winget };
            Check("F-09: winget fallback installers stored per arch", RepoRetention.InstallKey(E("x86", true), def, false) == "2.0@x86"
                && RepoRetention.InstallKey(E("x64", true), def, false) == "2.0@x64" && RepoRetention.InstallKey(E("x86", false), def, false) == "2.0");
            var wTemplate = E("x64", true); wTemplate.LatestArch = "x64"; wTemplate.LatestUri = "https://x/app-x64.exe";
            var wNew = CatalogInstall.NewEntry(wTemplate, def);
            Check("F-09: new install from a winget template keeps origin, stored @x64 (self-review)", wNew.LatestFromWinget && wNew.LatestArch == "x64"
                && RepoRetention.InstallKey(wNew, def, false) == "2.0@x64");
            Check("F-09: PerArch from definition or winget source", RepoRetention.PerArch(def, E("x86", true)) && !RepoRetention.PerArch(def, E("x86", false))
                && RepoRetention.PerArch(wdef, E("x86", false)));
        });

        // --- New install of catalog apps (M9-09) -------------------------------
        Guard("CatalogInstall", () =>
        {
            var plain = new AppDefinition { Id = "7zip" };
            var arch = new AppDefinition { Id = "dotnet8", Filter = { ["Architecture"] = "{arch}" } };
            Check("refuse: no mapping, CheckOnly, no download, package, {major}",
                CatalogInstall.Refusal(null) != null && CatalogInstall.Refusal(new AppDefinition { Id = "a", CheckOnly = true }) != null
                && CatalogInstall.Refusal(new AppDefinition { Id = "a", Download = false }) != null
                && CatalogInstall.Refusal(new AppDefinition { Id = "a", Source = "package" }) != null
                && CatalogInstall.Refusal(new AppDefinition { Id = "a", Url = "https://x/v{major}/setup.exe" }) != null
                && CatalogInstall.Refusal(plain) == null && CatalogInstall.Refusal(arch) == null);

            SoftwareEntry E(string id, string? arch, string? latest, string? uri = "https://x/y.exe", string inst = "1.0") =>
                new() { Name = id, AppId = id, Architecture = arch, InstalledVersion = inst, LatestVersion = latest, LatestUri = uri };
            Check("template: newest source of the app", CatalogInstall.Template(plain, new[] { E("7zip", "x86", "24.08"), E("7zip", "x64", "24.09"), E("other", "x64", "99") })?.LatestVersion == "24.09");
            Check("template: arch app needs an x64 source", CatalogInstall.Template(arch, new[] { E("dotnet8", "x86", "8.0.22") }) == null
                && CatalogInstall.Template(arch, new[] { E("dotnet8", "x86", "8.0.22"), E("dotnet8", "x64", "8.0.21") })?.Architecture == "x64");
            // review M9-09: only x64 installations, never a blocked one, winget only x64/neutral
            Check("template: x86-only inventory (e.g. vcredist-x86) = none", CatalogInstall.Template(plain, new[] { E("7zip", "x86", "24.09") }) == null);
            var blockedSrc = E("7zip", "x64", "24.09");
            blockedSrc.BlockedReason = "test";
            Check("template: blocked installation never supplies the source", CatalogInstall.Template(plain, new[] { blockedSrc }) == null);
            var wx86 = E("7zip", "x64", "24.09"); wx86.LatestFromWinget = true; wx86.LatestArch = "x86";
            var wNone = E("7zip", "x64", "24.09"); wNone.LatestFromWinget = true;
            var wNeutral = E("7zip", "x64", "24.09"); wNeutral.LatestFromWinget = true; wNeutral.LatestArch = "neutral";
            Check("template: winget x86 or unknown arch refused, neutral ok", CatalogInstall.Template(plain, new[] { wx86 }) == null
                && CatalogInstall.Template(plain, new[] { wNone }) == null && CatalogInstall.Template(plain, new[] { wNeutral }) != null);
            Check("template: no URL = none (Updates prüfen first)", CatalogInstall.Template(plain, new[] { E("7zip", "x64", "24.09", uri: null) }) == null
                && CatalogInstall.Template(plain, new[] { E("7zip", "x64", "24.09", uri: null) }, requireUri: false) != null);
            var src = E("7zip", "x64", "24.09"); src.LatestSha256 = "ABC123"; src.LatestSilent = "/S";
            var n = CatalogInstall.NewEntry(src, plain);
            Check("new entry: no installed version, x64, same source, hash and silent (review M9-09)", n.InstalledVersion == null && n.Architecture == "x64"
                && n.LatestVersion == "24.09" && n.LatestUri == "https://x/y.exe" && n.AppId == "7zip" && n.LatestSha256 == "ABC123" && n.LatestSilent == "/S");
            Check("new entry key per arch (F-08)", RepoRetention.InstallKey(CatalogInstall.NewEntry(E("dotnet8", "x64", "8.0.22"), arch), arch, false) == "8.0.22@x64");

            var inv = new[] { E("7zip", "x64", "24.09", inst: "23.01") };
            Check("status: missing / outdated / current / not scanned",
                PackageStatus.ForApp(Array.Empty<SoftwareEntry>(), true, "7zip", "24.09", null).State == PackageState.Missing
                && PackageStatus.ForApp(inv, true, "7zip", "24.09", null).State == PackageState.Outdated
                && PackageStatus.ForApp(new[] { E("7zip", "x64", "24.09", inst: "24.09") }, true, "7zip", "24.09", null).State == PackageState.Current
                && PackageStatus.ForApp(inv, false, "7zip", "24.09", null).State == PackageState.Unknown);
            Check("status: two installations = F-05 duplicate", PackageStatus.ForApp(new[] { E("7zip", "x64", "24.09"), E("7zip", "x86", "24.09") }, true, "7zip", "24.09", null).Duplicate);
            var missingRow = new ViewModels.PackageTargetRow(new ServerInfo { Name = "S", HostName = "s", LastScan = DateTime.Now },
                PackageStatus.ForApp(Array.Empty<SoftwareEntry>(), true, "7zip", "24.09", null), true, "24.09");
            Check("picker: new install selectable, never preselected", missingRow.Selectable && !missingRow.IsSelected);
            // review M9-09: new installs only; servers with the app (current or outdated) are not choosable
            var cur = PackageStatus.ForApp(new[] { E("7zip", "x64", "24.09", inst: "24.09") }, true, "7zip", "24.09", null);
            var outd = PackageStatus.ForApp(inv, true, "7zip", "24.09", null);
            Check("row: current and outdated blocked, missing free", CatalogInstall.RowBlock(cur) != null && CatalogInstall.RowBlock(outd) != null
                && CatalogInstall.RowBlock(PackageStatus.ForApp(Array.Empty<SoftwareEntry>(), true, "7zip", "24.09", null)) == null);
            var curRow = new ViewModels.PackageTargetRow(new ServerInfo { Name = "S", HostName = "s", LastScan = DateTime.Now }, cur, true, "24.09", CatalogInstall.RowBlock(cur));
            var outRow = new ViewModels.PackageTargetRow(new ServerInfo { Name = "S", HostName = "s", LastScan = DateTime.Now }, outd, true, "24.09", CatalogInstall.RowBlock(outd));
            Check("picker: current and outdated catalog rows not selectable, not preselected (re-review)",
                !curRow.Selectable && !curRow.IsSelected && !outRow.Selectable && !outRow.IsSelected);
            var blockedInst = E("7zip", "x64", "24.09", inst: "23.01"); blockedInst.BlockedReason = "verboten";
            var bst = PackageStatus.ForApp(new[] { blockedInst }, true, "7zip", "24.09", null);
            var bRow = new ViewModels.PackageTargetRow(new ServerInfo { Name = "S", HostName = "s", LastScan = DateTime.Now }, bst, true, "24.09");
            Check("picker: blocked outdated installation shown, not selectable (review M9-09)", bst.BlockedReason == "verboten" && !bRow.Selectable && !bRow.IsSelected);
        });

        // --- Audit log hash chain (M6-01, ADR 0003) ---------------------------
        Guard("AuditLog", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "ssm-audit-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                var log = new AuditLog(dir);
                Check("empty log verifies", log.Verify().Ok);

                AuditLog.CredentialUser = "DEMO\\admin";
                log.Append("install", "SRV-01", "7zip 24.08 -> 24.09", "ok", "PsExec -u x -p S3cr3t! password=Geheim1 token: abc");
                AuditLog.CredentialUser = null;
                log.Append("download", null, "7zip 24.09", "ok", "server \"x\"\nwith newline");
                log.Append("mapping", null, "1 Zuordnung", "gespeichert");
                var text = File.ReadAllText(log.FilePath);
                Check("3 lines, chain intact", log.Verify() is { Ok: true, Lines: 3 }, log.Verify().Message);
                Check("no secrets in the log", !text.Contains("S3cr3t!") && !text.Contains("Geheim1") && !text.Contains("token: abc") && text.Contains("token=***"), text);
                Check("credential user recorded, not the password", text.Contains("\"CredentialUser\":\"DEMO\\\\admin\""), text);
                Check("newline in a value stays one line", File.ReadAllLines(log.FilePath).Length == 3);

                var lines = File.ReadAllLines(log.FilePath);
                File.WriteAllLines(log.FilePath, new[] { lines[0], lines[1].Replace("7zip 24.09", "7zip 99.99"), lines[2] });
                Check("edited middle line detected", log.Verify() is { Ok: false, BrokenLine: 3 }, log.Verify().Message);

                File.WriteAllLines(log.FilePath, new[] { lines[0], lines[2] });
                Check("deleted middle line detected", log.Verify() is { Ok: false, BrokenLine: 2 }, log.Verify().Message);

                File.WriteAllLines(log.FilePath, new[] { lines[0], lines[1] });
                Check("deleted last line detected (anchor)", log.Verify() is { Ok: false }, log.Verify().Message);
                log.Append("after-tail-loss", null, null, "ok");
                Check("tail loss stays visible after the next append (review M6-01)", log.Verify() is { Ok: false, Message: var mm } && mm.Contains("while writing"), log.Verify().Message);
                File.WriteAllLines(log.FilePath, lines);
                File.WriteAllText(log.AnchorPath, AuditLog.Hash(lines[2]));
                File.Delete(log.AnchorPath);
                Check("missing anchor with a non-empty log detected", log.Verify() is { Ok: false }, log.Verify().Message);
                File.WriteAllText(log.AnchorPath, AuditLog.Hash(lines[2]));
                Check("restored file and anchor verify again", log.Verify().Ok, log.Verify().Message);
                var tdir = Path.Combine(dir, "t");
                var tlog = new AuditLog(tdir);
                tlog.Append("x", null, "app password=Hunter2 token: zz9", null, null);
                Check("secrets redacted in Target too", !File.ReadAllText(tlog.FilePath).Contains("Hunter2") && !File.ReadAllText(tlog.FilePath).Contains("zz9"));
                var digest = InstallService.ErrorDigest("MSI (s) Property(S): LICENSEKEY = ABCD-SECRET\nError 1722. There is a problem\nAction ended: Return value 3.");
                Check("installer failure digest keeps codes, drops raw values (round 2)", digest == "MSI error 1722 · Return value 3", digest);
                var spaced = File.ReadAllLines(tlog.FilePath).Select(l => l + " ").ToArray();
                File.WriteAllLines(tlog.FilePath, spaced);
                Check("trailing whitespace on a line is detected", !tlog.Verify().Ok, tlog.Verify().Message);

                File.WriteAllLines(log.FilePath, new[] { lines[1], lines[2] });
                Check("deleted first line detected", log.Verify() is { Ok: false, BrokenLine: 1 }, log.Verify().Message);

                File.WriteAllLines(log.FilePath, lines);
                Parallel.For(0, 40, i => log.Append("parallel", $"SRV-{i:00}", null, "ok"));
                Check("40 parallel appends keep the chain", log.Verify() is { Ok: true, Lines: 43 }, log.Verify().Message);
            }
            finally
            {
                AuditLog.CredentialUser = null;
                try { Directory.Delete(dir, true); } catch { /* temp */ }
            }
        });

        // --- Pre-install checks (M6-02) ----------------------------------------
        Guard("PreInstallCheck", () =>
        {
            const long Gb = 1L << 30;
            var opt = new PreInstallOptions { MinFreeBytes = 2 * Gb };
            PreInstallFacts Ok() => new() { FreeBytes = 50 * Gb, RebootPending = false, Processes = new() };
            var procs = new[] { "chrome.exe", " Chrome ", "chr*me", "bad;name" };

            Check("all fine = install", PreInstallCheck.Evaluate(Ok(), 100 << 20, false, procs, opt) is { Install: true, Note: null });
            Check("disk: 3 x size + min free", !PreInstallCheck.Evaluate(new PreInstallFacts { FreeBytes = 2 * Gb + (200L << 20), RebootPending = false, Processes = new() }, 100 << 20, false, null, opt).Install);
            Check("disk: exactly enough", PreInstallCheck.Evaluate(new PreInstallFacts { FreeBytes = 2 * Gb + 300 * (1L << 20), RebootPending = false, Processes = new() }, 100 << 20, false, null, opt).Install);
            Check("disk: huge size does not overflow", !PreInstallCheck.Evaluate(Ok(), long.MaxValue / 2, false, null, opt).Install);
            Check("reboot pending skips", PreInstallCheck.Evaluate(new PreInstallFacts { FreeBytes = 50 * Gb, RebootPending = true, RebootReason = "Windows Update", Processes = new() }, 1, false, null, opt) is { Install: false, Reason: var r1 } && r1!.Contains("Windows Update"));
            Check("reboot pending allowed by tick", PreInstallCheck.Evaluate(new PreInstallFacts { FreeBytes = 50 * Gb, RebootPending = true, Processes = new() }, 1, false, null,
                new PreInstallOptions { MinFreeBytes = 2 * Gb, AllowPendingReboot = true }).Install);
            var running = Ok(); running.Processes!["chrome"] = 2;
            Check("running process skips with sessions", PreInstallCheck.Evaluate(running, 1, false, procs, opt) is { Install: false, Reason: var r2 } && r2!.Contains("chrome (2 sessions)"));
            Check("process names cleaned (.exe, spaces, wildcards dropped)", string.Join(",", PreInstallCheck.CleanProcessNames(procs)) == "chrome");
            Check("maintenance app skipped without tick", !PreInstallCheck.Evaluate(Ok(), 1, true, null, opt).Install);
            Check("maintenance app with tick", PreInstallCheck.Evaluate(Ok(), 1, true, null, new PreInstallOptions { IncludeMaintenance = true }).Install);
            Check("notepad++ kept as literal name", PreInstallCheck.CleanProcessNames(new[] { "notepad++", "Notepad++.exe" }).SequenceEqual(new[] { "notepad++" }));
            var one = Ok(); one.Processes!["notepad++"] = 1;
            Check("one running session skips (notepad++)", !PreInstallCheck.Evaluate(one, 1, false, new[] { "notepad++" }, opt).Install);
            Check("unknown free space skips (review M6-02)", !PreInstallCheck.Evaluate(new PreInstallFacts { FreeBytes = null, RebootPending = false, Processes = new() }, 1, false, null, opt).Install);
            Check("unknown reboot state skips (review M6-02)", !PreInstallCheck.Evaluate(new PreInstallFacts { FreeBytes = 50 * Gb, RebootPending = null, Processes = new() }, 1, false, null, opt).Install);
            Check("facts error skips",!PreInstallCheck.Evaluate(new PreInstallFacts { Error = "Zugriff verweigert" }, 1, false, null, opt).Install);
            Check("no facts skips", !PreInstallCheck.Evaluate(null, 1, false, null, opt).Install);
            Check("PsExec path: processes not checked = note", PreInstallCheck.Evaluate(new PreInstallFacts { FreeBytes = 50 * Gb, RebootPending = false, Processes = null }, 1, false, procs, opt)
                is { Install: true, Note: var n1 } && n1!.Contains("processes not checked"));
            var parsed = PreInstallCheck.ParseFacts("{\"Free\":53687091200,\"Reboot\":\"Component Based Servicing\",\"Procs\":{\"Chrome\":1}}");
            Check("facts JSON parsed", parsed.FreeBytes == 50 * Gb && parsed.RebootPending == true && parsed.Processes!["chrome"] == 1);
            var parsedEmpty = PreInstallCheck.ParseFacts("{\"Free\":null,\"Reboot\":\"\",\"Procs\":{}}");
            Check("facts JSON empty values", parsedEmpty.FreeBytes == null && parsedEmpty.RebootPending == false);
            Check("registry read error = reboot unknown (round 2)", PreInstallCheck.ParseFacts("{\"Free\":1,\"Reboot\":\"\",\"RebootKnown\":false,\"Procs\":{}}").RebootPending == null);
            Check("found reboot stays true even if another key failed", PreInstallCheck.ParseFacts("{\"Free\":1,\"Reboot\":\"Windows Update\",\"RebootKnown\":false,\"Procs\":{}}").RebootPending == true);
        });

        // --- Post-install verification (M6-03) --------------------------------
        Guard("InstallVerify", () =>
        {
            (string?, string?)[] F(params (string?, string?)[] x) => x;
            Check("target found = bestätigt", InstallVerify.Evaluate(true, false, true, F(("24.09", "x64")), "24.09", null, "x64").Verified == true);
            Check("newer found = bestätigt", InstallVerify.Evaluate(true, false, true, F(("24.10", "x64")), "24.09", null, "x64").Verified == true);
            Check("exit 0, old version = nicht bestätigt", InstallVerify.Evaluate(true, false, true, F(("24.08", "x64")), "24.09", null, "x64") is { Verified: false, FoundVersion: "24.08" });
            Check("3010, old version = restart needed", InstallVerify.Evaluate(true, true, true, F(("24.08", "x64")), "24.09", null, "x64").Text.StartsWith("restart needed"));
            Check("x86 key does not confirm x64", InstallVerify.Evaluate(true, false, true, F(("24.09", "x86"), ("24.08", "x64")), "24.09", null, "x64").Verified == false);
            Check("other arch never confirms (review M6-03)", InstallVerify.Evaluate(true, false, true, F(("24.09", "x86")), "24.09", null, "x64").Verified == false);
            Check("entry without arch may confirm", InstallVerify.Evaluate(true, false, true, F(("24.09", null)), "24.09", null, "x64").Verified == true);
            Check("parallel .NET 9 does not confirm 8.0 update", InstallVerify.Evaluate(true, false, true, F(("8.0.11", "x64"), ("9.0.1", "x64")), "8.0.22", 3, "x64").Verified == false);
            Check("suffix digits do not count: 24.09 (x64) < 24.09.1", InstallVerify.Evaluate(true, false, true, F(("24.09 (x64)", "x64")), "24.09.1", null, "x64").Verified == false);
            Check("major update 23 -> 24 still confirmed", InstallVerify.Evaluate(true, false, true, F(("24.09", "x64")), "24.09", null, "x64").Verified == true);
            Check("version suffix '24.09 (x64)'", InstallVerify.Evaluate(true, false, true, F(("24.09 (x64)", "x64")), "24.09", null, "x64").Verified == true);
            Check("rescan failed = never bestätigt", InstallVerify.Evaluate(true, false, false, F(("24.09", "x64")), "24.09", null, "x64").Verified == false);
            Check("install failed = fehlgeschlagen", InstallVerify.Evaluate(false, false, true, F(("24.09", "x64")), "24.09", null, "x64").Verified == null);
            Check("entry gone = nicht bestätigt", InstallVerify.Evaluate(true, false, true, F(), "24.09", null, "x64").Verified == false);
            Check("CompareParts respected", InstallVerify.Evaluate(true, false, true, F(("8.0.34.25475", "x64")), "8.0.34", 3, "x64").Verified == true);
            Check("CompareParts decides: 8.0.33.9 vs 8.0.34 with 3 parts = not confirmed", InstallVerify.Evaluate(true, false, true, F(("8.0.33.99999", "x64")), "8.0.34", 3, "x64").Verified == false);
            Check("Java 1.8.0_202 unchanged does not confirm 1.8.0_421 (round 2)", InstallVerify.Evaluate(true, false, true, F(("1.8.0_202", "x64")), "1.8.0_421", null, "x64").Verified == false);
            Check("Java 1.8.0_421 confirms 1.8.0_421", InstallVerify.Evaluate(true, false, true, F(("1.8.0_421", "x64")), "1.8.0_421", null, "x64").Verified == true);
            var old = System.Text.Json.JsonSerializer.Deserialize<InstallRecord>("{\"Server\":\"S\",\"AppId\":\"a\",\"Success\":true}");
            Check("old history line loads (Verified null)", old != null && old.Verified == null && old.FoundVersion == null);
        });

        // --- Pilot group and gate (M6-09) --------------------------------------
        Guard("PilotGroup", () =>
        {
            var ous = PilotGroup.CompileOus(new[] { "App$", "([", "" });
            Check("broken OU regex skipped", ous.Count == 1);
            var file = new PilotFile { Pilot = { "SRV-DC01" }, NotPilot = { "SRV-APP03" } };
            Check("manual pilot", PilotGroup.Source("srv-dc01", "Firma/DC", ous, file) == "Pilot");
            Check("pilot by OU", PilotGroup.Source("SRV-APP02", "Firma/Server/App", ous, file) == "Pilot (OU)");
            Check("NotPilot wins over OU", PilotGroup.Source("SRV-APP03", "Firma/Server/App", ous, file) == null);
            Check("no rule, no mark", PilotGroup.Source("SRV-FS01", "Firma/Server/Datei", ous, file) == null);
            Check("marks are per host name: same short name, other domain = no pilot (review M6-09)", PilotGroup.Source("web.a.local", null, ous, new PilotFile { Pilot = { "web.b.local" } }) == null
                && PilotGroup.Source("WEB.B.local", null, ous, new PilotFile { Pilot = { "web.b.local" } }) == "Pilot");
            var m = PilotGroup.Mark(file, "SRV-APP02", false, ouSaysPilot: true);
            Check("remove an OU pilot = NotPilot entry", m.NotPilot.Contains("SRV-APP02") && PilotGroup.Source("SRV-APP02", "Firma/Server/App", ous, m) == null);
            m = PilotGroup.Mark(m, "SRV-APP02", true, ouSaysPilot: true);
            Check("mark it again = no entries, OU decides", !m.NotPilot.Contains("SRV-APP02") && !m.Pilot.Contains("SRV-APP02"));
            m = PilotGroup.Mark(file, "SRV-DC01", false, ouSaysPilot: false);
            Check("remove a manual pilot", !m.Pilot.Contains("SRV-DC01"));

            InstallRecord R(string srv, string to, bool ok, bool? verified, int minutes = 0) => new() { Server = srv, AppId = "npp", ToVersion = to, Success = ok, Verified = verified, Time = DateTime.Now.AddMinutes(minutes) };
            PilotGroup.PilotApp P(string srv, string? inst, params InstallRecord[] h) =>
                new(srv, true, inst == null ? Array.Empty<(string?, string?)>() : new[] { ((string?)inst, (string?)"x64") }, h);
            PilotGateResult G(string target, params PilotGroup.PilotApp[] p) => PilotGroup.Evaluate(target, null, "x64", false, p);
            Check("no pilot has the app = open with note", G("8.7.4", P("A", null)) is { Open: true, Text: "no pilot has the app" });
            Check("pilot verified by its inventory = open", G("8.7.4", P("A", "8.7.4", R("A", "8.7.4", true, true))).Open);
            Check("inventory already newer in the same line = open", G("8.7.4", P("A", "8.8.0")).Open);
            Check("one pilot failed = closed", G("8.7.4", P("A", "8.7.4"), P("B", "8.6.9", R("B", "8.7.4", false, null))) is { Open: false, Text: "B failed" });
            Check("rescan pending (success, not verified) = closed", G("8.7.4", P("A", "8.6.9", R("A", "8.7.4", true, false))) is { Open: false, Text: "A not confirmed" });
            Check("pilot without the version yet = closed", G("8.7.4", P("A", "8.6.9")) is { Open: false, Text: "A still missing" });
            // review M6-09: an old success does not open the gate when the inventory is old again
            Check("old verified success, inventory old = closed", !G("8.7.4", P("A", "8.6.9", R("A", "8.7.4", true, true, -60), R("A", "8.7.4", true, false))).Open);
            Check("parallel major line does not open it (.NET 9 beside 8.0.11)", !PilotGroup.Evaluate("8.0.22", 3, "x64", false,
                new[] { new PilotGroup.PilotApp("A", true, new[] { ((string?)"8.0.11", (string?)"x64"), ((string?)"9.0.1", (string?)"x64") }, Array.Empty<InstallRecord>()) }).Open);
            Check("rollback: pilot still on the newer version = closed", !PilotGroup.Evaluate("8.6.9", null, "x64", true, new[] { P("A", "8.7.4") }).Open
                && PilotGroup.Evaluate("8.6.9", null, "x64", true, new[] { P("A", "8.6.9") }).Open);
            Check("row without version counts as present (not 'no pilot')", G("8.7.4", new PilotGroup.PilotApp("A", true, new[] { ((string?)null, (string?)null) }, Array.Empty<InstallRecord>()))
                is { Open: false, Text: "A version unknown" });
            Check("unscanned pilot blocks", G("8.7.4", new PilotGroup.PilotApp("A", false, Array.Empty<(string?, string?)>(), Array.Empty<InstallRecord>())) is { Open: false, Text: "A not scanned" });
            Check("uninstalled on the pilot (no rows) = not counted", G("8.7.4", P("A", null, R("A", "8.7.4", true, true))).Open);
            Check("CompareParts: 8.0.11.1 counts for 8.0.11", PilotGroup.Evaluate("8.0.11", 3, "x64", false, new[] { P("A", "8.0.11.1") }).Open);

            // Selection per tick combination (dialog logic)
            var items = new[] { "ok", "reboot", "pilot", "disk" };
            (bool, string?) Decide(string i, bool reboot) => i switch { "reboot" => (reboot, "Neustart ausstehend"), "disk" => (false, "zu wenig Speicher"), _ => (true, null) };
            string? Block(string i) => i == "pilot" ? "Pilot nicht bestätigt" : null;
            var none = PilotGroup.SplitRun(items, i => Decide(i, false), Block, false);
            Check("no ticks: only the free item runs", none.Run.SequenceEqual(new[] { "ok" }) && none.Skipped.Count == 2 && none.Locked.Count == 1);
            var all = PilotGroup.SplitRun(items, i => Decide(i, true), Block, true);
            Check("reboot tick + pilot override: three run, disk never", all.Run.SequenceEqual(new[] { "ok", "reboot", "pilot" }) && all.Skipped.Single().Item == "disk");
            Check("override does not lift a pre-check skip", PilotGroup.SplitRun(new[] { "disk" }, i => Decide(i, true), _ => "x", true).Run.Count == 0);

            var tmp = Path.Combine(Path.GetTempPath(), "ssm-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tmp);
                var p = Path.Combine(tmp, "pilot.json");
                Check("missing pilot.json = empty", PilotGroup.Load(p) is { Pilot.Count: 0, NotPilot.Count: 0 });
                PilotGroup.Save(new PilotFile { Pilot = { "A" }, NotPilot = { "B" } }, p);
                Check("pilot.json round trip", PilotGroup.Load(p) is { } back && back.Pilot.SequenceEqual(new[] { "A" }) && back.NotPilot.SequenceEqual(new[] { "B" }));
                File.WriteAllText(p, "{ broken");
                var threw = false;
                try { PilotGroup.Load(p); } catch (InvalidDataException) { threw = true; }
                Check("unreadable pilot.json throws (never treated as empty)", threw);
            }
            finally { try { Directory.Delete(tmp, true); } catch { /* temp */ } }
            Check("PilotGate default off, PilotOus empty", new AppSettings() is { PilotGate: false, PilotOus.Count: 0 });
        });

        // --- Unwanted software (M6-08) -----------------------------------------
        Guard("Blocked", () =>
        {
            var cat = new AppCatalog
            {
                Blocked = AppCatalog.CompileBlocked(new List<BlockedRule>
                {
                    new() { Match = "^TeamViewer", Exclude = "Host$", Reason = "Fernwartung nur über Jumphost" },
                    new() { Match = "^Java \\d+ Update", Publisher = "^Oracle", Reason = "keine Lizenz für Oracle Java" },
                    new() { Match = "([", Reason = "kaputt" },
                    new() { Match = "", Reason = "leer" },
                    new() { Match = "^WinRAR" },
                }),
            };
            Check("broken and empty rules skipped", cat.Blocked.Count == 3);
            Check("match + reason", cat.BlockedFor("TeamViewer 15", "TeamViewer")?.Reason == "Fernwartung nur über Jumphost");
            Check("exclude wins", cat.BlockedFor("TeamViewer Host", null) == null);
            Check("publisher must match", cat.BlockedFor("Java 8 Update 401", "Oracle Corporation") != null && cat.BlockedFor("Java 8 Update 401", "Other") == null
                && cat.BlockedFor("Java 8 Update 401", null) == null);
            Check("no rule = not blocked", cat.BlockedFor("7-Zip 24.09", "Igor Pavlov") == null);

            var srv = new ServerInfo { Name = "S", HostName = "s" };
            var tv = new SoftwareEntry { Name = "TeamViewer 15", InstalledVersion = "15.40", LatestVersion = "15.60", Downloadable = true, Category = SoftwareCategory.Checked };
            var rar = new SoftwareEntry { Name = "WinRAR 6.11", InstalledVersion = "6.11", Category = SoftwareCategory.Eol };
            var zip = new SoftwareEntry { Name = "7-Zip", InstalledVersion = "24.09", LatestVersion = "24.09", Category = SoftwareCategory.Checked };
            srv.Software.Add(tv); srv.Software.Add(rar); srv.Software.Add(zip);
            Check("outdated before the rule", tv.Status == SoftwareStatus.Outdated && tv.CanUpdate);
            cat.ApplyBlocked(new[] { srv });
            Check("Blocked wins over outdated and Eol", tv.Status == SoftwareStatus.Blocked && rar.Status == SoftwareStatus.Blocked && zip.Status == SoftwareStatus.Current);
            Check("blocked: no update, no download", !tv.CanUpdate && !tv.CanDownload);
            Check("status text and tooltip", tv.StatusText == "unwanted" && tv.NoteText!.StartsWith("unwanted: Fernwartung"));
            Check("rule without reason gets a default text", rar.BlockedReason == "on the unwanted software list");
            Check("counts and alert", srv.BlockedCount == 2 && srv.OutdatedCount == 0 && srv.AlertsText.Contains("Unwanted 2"));
            // F-18: server list tooltip (one alert per line) and patch age (empty without inventory)
            Check("alert tooltip in full words", srv.AlertsTip.Split('\n').Contains("2 unwanted programs") && srv.PatchAgeText == "");
            new AppCatalog().ApplyBlocked(new[] { srv });
            Check("rule removed = status back", tv.Status == SoftwareStatus.Outdated && srv.BlockedCount == 0);

            // review M6-08: package picker and install path never update blocked software
            var pkgMan = new PackageManifest { Id = "contoso", Name = "Contoso Agent", Version = "4.2.17", Detect = new PackageDetect { Match = "^Contoso Agent" } };
            var psrv = new List<SoftwareEntry> { new() { Name = "Contoso Agent", InstalledVersion = "4.1.9", Category = SoftwareCategory.Checked } };
            Check("package status before the rule: outdated, no blocked reason", PackageStatus.For(psrv, true, pkgMan) is { State: PackageState.Outdated, BlockedReason: null });
            psrv[0].BlockedReason = "Testgrund";
            var pst = PackageStatus.For(psrv, true, pkgMan);
            Check("package status carries the blocked reason", pst.BlockedReason == "Testgrund");
            var target = new ServerSoftwareManager.ViewModels.PackageTargetRow(srv, pst, true, "4.2.17");
            Check("package picker: blocked target not selectable, not preselected", !target.Selectable && !target.IsSelected && target.BlockReason!.Contains("unwanted"));
            var dl = new SoftwareEntry { Name = "X", InstalledVersion = "1", LatestVersion = "2", LatestUri = "https://example.invalid/x.msi", Downloadable = true, Category = SoftwareCategory.Checked };
            Check("download allowed before blocking", dl.CanDownload && dl.CanUpdate);
            dl.BlockedReason = "x";
            Check("download and update off after blocking", !dl.CanDownload && !dl.CanUpdate);
            Check("same installation by app id, name or package pattern",
                ServerSoftwareManager.ViewModels.MainViewModel.SameInstallation(new SoftwareEntry { Name = "A", AppId = "a" }, new SoftwareEntry { Name = "B", AppId = "a" })
                && ServerSoftwareManager.ViewModels.MainViewModel.SameInstallation(new SoftwareEntry { Name = "Same" }, new SoftwareEntry { Name = "same" })
                && !ServerSoftwareManager.ViewModels.MainViewModel.SameInstallation(new SoftwareEntry { Name = "A", AppId = "a" }, new SoftwareEntry { Name = "B", AppId = "b" }));

            // apps.local.json: unknown sections survive, an unreadable file is never overwritten
            var ltmp = Path.Combine(Path.GetTempPath(), "ssm-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(ltmp);
                var lp = Path.Combine(ltmp, "apps.local.json");
                File.WriteAllText(lp, "{ // comment\n \"Apps\": [ { \"Id\": \"x\", \"Match\": \"^X\", \"Evergreen\": \"X\" } ], \"OwnerNotes\": { \"a\": 1 }, }");
                AppCatalog.AddBlocked(new BlockedRule { Match = "^Y$", Reason = "r" }, lp);
                var back = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(lp))!.AsObject();
                Check("add Blocked keeps Apps and unknown sections", back["OwnerNotes"]?["a"]?.GetValue<int>() == 1
                    && back["Apps"]!.AsArray().Count == 1 && back["Blocked"]!.AsArray().Count == 1);
                File.WriteAllText(lp, "{ \"Apps\": [ broken");
                var threw = false;
                try { AppCatalog.AddBlocked(new BlockedRule { Match = "^Z$" }, lp); } catch (InvalidDataException) { threw = true; }
                Check("broken apps.local.json is not overwritten", threw && File.ReadAllText(lp) == "{ \"Apps\": [ broken");
            }
            finally { try { Directory.Delete(ltmp, true); } catch { /* temp */ } }

            var exact = ServerSoftwareManager.ViewModels.MainViewModel.BlockedMatchFor("Notepad++ (64-bit x64)");
            var one = new AppCatalog { Blocked = AppCatalog.CompileBlocked(new List<BlockedRule> { new() { Match = exact, Reason = "x" } }) };
            Check("right-click rule matches exactly that name", one.BlockedFor("Notepad++ (64-bit x64)", null) != null
                && one.BlockedFor("Notepad++ (64-bit x64) Plugin", null) == null && one.BlockedFor("Notepadx (64-bit x64)", null) == null);
        });

        // --- Repo retention and rollback (M6-07) ------------------------------
        Guard("RepoRetention", () =>
        {
            var repo = new[] { "1.0", "1.1", "1.2", "1.10", "2.0", "0.9" };
            var (keep, del) = RepoRetention.Split(repo, 3, Array.Empty<string?>(), Array.Empty<string?>());
            Check("newest 3 kept by version order (1.10 > 1.2)", keep.SequenceEqual(new[] { "2.0", "1.10", "1.2" }) && del.Count == 3, string.Join(",", keep));
            (keep, del) = RepoRetention.Split(repo, 3, new string?[] { "0.9", null }, new string?[] { "1.0" });
            Check("installed and recent FromVersion kept", keep.Contains("0.9") && keep.Contains("1.0") && del.SequenceEqual(new[] { "1.1" }), string.Join(",", del));
            Check("keepNewest 0 counts as 1", RepoRetention.Split(repo, 0, Array.Empty<string?>(), Array.Empty<string?>()).Keep.SequenceEqual(new[] { "2.0" }));
            Check("version names compared as repo folder names", RepoRetention.Split(new[] { "1.0_beta", "2.0" }, 1, new string?[] { "1.0:beta" }, Array.Empty<string?>()).Delete.Count == 0);
            Check("empty repo", RepoRetention.Split(Array.Empty<string>(), 3, Array.Empty<string?>(), Array.Empty<string?>()) is { Keep.Count: 0, Delete.Count: 0 });

            var now = new DateTime(2026, 11, 20);
            var hist = new List<InstallRecord>
            {
                new() { AppId = "a", FromVersion = "1.0", Time = now.AddDays(-10) },
                new() { AppId = "a", FromVersion = "0.8", Time = now.AddDays(-91) },
                new() { AppId = "b", FromVersion = "5.0", Time = now.AddDays(-1) },
            };
            var srv = new ServerInfo { Name = "S", HostName = "s" };
            srv.Software.Add(new SoftwareEntry { Name = "A", AppId = "a", InstalledVersion = "1.1" });
            var (inst, recent) = RepoRetention.Usage("a", new[] { srv }, hist, now);
            Check("usage: installed and FromVersion within 90 days only", inst.SequenceEqual(new[] { "1.1" }) && recent.SequenceEqual(new[] { "1.0" }));

            string? Has(string app, string v) => app == "a" && v == "1.0" ? null : "Installer fehlt";
            Check("rollback possible when old installer exists", RepoRetention.RollbackState(new InstallRecord { AppId = "a", FromVersion = "1.0", Success = true }, Has) == (true, "rollback possible (1.0)"));
            Check("installer missing", RepoRetention.RollbackState(new InstallRecord { AppId = "a", FromVersion = "0.9", Success = true }, Has) == (false, "Installer fehlt"));
            Check("uninstall, failed or new install: no rollback", !RepoRetention.RollbackState(new InstallRecord { Action = "uninstall", AppId = "a", FromVersion = "1.0", Success = true }, Has).Possible
                && !RepoRetention.RollbackState(new InstallRecord { AppId = "a", FromVersion = "1.0", Success = false }, Has).Possible
                && RepoRetention.RollbackState(new InstallRecord { AppId = "a", FromVersion = null, Success = true }, Has) == (false, "–"));

            (string?, string?)[] F(params (string?, string?)[] x) => x;
            Check("rollback verify: exact target confirms", InstallVerify.Evaluate(true, false, true, F(("8.6.4", "x64")), "8.6.4", null, "x64", exact: true).Verified == true);
            Check("rollback verify: newer version still there = not confirmed", InstallVerify.Evaluate(true, false, true, F(("8.6.9", "x64")), "8.6.4", null, "x64", exact: true).Verified == false);
            Check("update verify unchanged: newer confirms", InstallVerify.Evaluate(true, false, true, F(("8.6.9", "x64")), "8.6.4", null, "x64").Verified == true);
            Check("history line with Action rollback loads", System.Text.Json.JsonSerializer.Deserialize<InstallRecord>("{\"Action\":\"rollback\",\"Server\":\"S\"}")?.Action == "rollback");
            Check("RepoKeepVersions default 3", new AppSettings().RepoKeepVersions == 3);

            // review M6-07: registry versions vs repo folders, exact rollback check, cache evidence
            Check("registry 8.0.11.34221 belongs to repo folder 8.0.11", RepoRetention.SameVersion("8.0.11.34221", "8.0.11", 3) && RepoRetention.SameVersion("8.0.11.34221", "8.0.11")
                && RepoRetention.SameVersion("24.09", "24.9") && !RepoRetention.SameVersion("8.0.12.1", "8.0.11") && !RepoRetention.SameVersion(null, "1.0"));
            Check("installed display version protects its source folder", RepoRetention.Split(new[] { "8.0.11", "8.0.20", "8.0.21", "8.0.22" }, 3, new string?[] { "8.0.11.34221" }, Array.Empty<string?>(), 3).Delete.Count == 0);
            Check("FindFolder: exact, plausible, ambiguous", RepoRetention.FindFolder(new[] { "8.0.11", "8.0.12" }, "8.0.11.34221", 3) == "8.0.11"
                && RepoRetention.FindFolder(new[] { "24.09" }, "24.09", null) == "24.09"
                && RepoRetention.FindFolder(new[] { "8.0", "8.0.11" }, "8.0.11.1", null) == null);
            Check("UsesArch: {arch} in filter", RepoRetention.UsesArch(new AppDefinition { Filter = { ["Architecture"] = "{arch}" } }) && !RepoRetention.UsesArch(new AppDefinition()));

            // F-08: repo key per architecture
            Check("F-08: key per arch, x64 default", RepoRetention.Key("8.0.22", "x86", true) == "8.0.22@x86" && RepoRetention.Key("8.0.22", null, true) == "8.0.22@x64"
                && RepoRetention.Key("8.0.22", "x86", false) == "8.0.22");
            Check("F-08: SplitKey", RepoRetention.SplitKey("8.0.22@X86") == ("8.0.22", "x86") && RepoRetention.SplitKey("1.2.3-beta") == ("1.2.3-beta", null)
                && RepoRetention.SplitKey("24.09") == ("24.09", null));
            var archSplit = RepoRetention.Split(new[] { "8.0.20@x64", "8.0.20@x86", "8.0.21@x64", "8.0.22@x64", "8.0.22@x86" }, 2,
                new string?[] { "8.0.20.1234" }, Array.Empty<string?>(), 3);
            Check("F-08: retention counts versions, not arch folders", archSplit.Delete.Count == 0 && archSplit.Keep.Count == 5);
            var archSplit2 = RepoRetention.Split(new[] { "8.0.20@x64", "8.0.20@x86", "8.0.21@x64", "8.0.22@x64" }, 1, Array.Empty<string?>(), Array.Empty<string?>());
            Check("F-08: retention deletes both arch folders of an old version", archSplit2.Delete.Count == 3 && archSplit2.Keep.SequenceEqual(new[] { "8.0.22@x64" }));
            var folders = new[] { "8.0.11@x64", "8.0.11@x86", "8.0.12@x64" };
            Check("F-08: FindFolder by arch", RepoRetention.FindFolder(folders, "8.0.11.34221", 3, "x86") == "8.0.11@x86"
                && RepoRetention.FindFolder(folders, "8.0.11.34221", 3, "x64") == "8.0.11@x64"
                && RepoRetention.FindFolder(new[] { "8.0.11@x64" }, "8.0.11", 3, "x86") == null);
            Check("F-08: FindFolder without arch: one version, any arch", RepoRetention.FindFolder(folders, "8.0.11.34221", 3) != null
                && RepoRetention.FindFolder(new[] { "8.0.11" }, "8.0.11", 3, "x86") == "8.0.11");   // old folder: download.json decides
            // review F-08: version decided once over all folders, then the architecture
            Check("F-08: exact version kept across arch filter (review H4)", RepoRetention.FindFolder(new[] { "8.0.11@x64", "8.0@x86" }, "8.0.11", null, "x86") == null);
            Check("F-08: same answer with and without arch (review H4)", RepoRetention.FindFolder(new[] { "8.0.11@x64", "8.0@x86" }, "8.0.11.1234", null) == null
                && RepoRetention.FindFolder(new[] { "8.0.11@x64", "8.0@x86" }, "8.0.11.1234", null, "x64") == null);
            Check("F-08: legacy folder '2.0-x64' is a plain version (review H3)", RepoRetention.SplitKey("2.0-x64") == ("2.0-x64", null)
                && RepoRetention.Key("2.0", "x64", true) != "2.0-x64");
            var appArch = new AppDefinition { Id = "a", Filter = { ["Architecture"] = "{arch}" } };
            SoftwareEntry Inst(string arch) => new() { Name = "A", AppId = "a", LatestVersion = "8.0.22", Architecture = arch };
            Check("F-08: install key differs per arch in one run (review M1)", RepoRetention.InstallKey(Inst("x64"), appArch, false) == "8.0.22@x64"
                && RepoRetention.InstallKey(Inst("x86"), appArch, false) == "8.0.22@x86"
                && RepoRetention.InstallKey(Inst("x86"), new AppDefinition { Id = "a" }, false) == "8.0.22"
                && RepoRetention.InstallKey(new SoftwareEntry { Name = "A", LatestVersion = "8.0.11@x86" }, appArch, true) == "8.0.11@x86");
            Check("F-08: UsesArch covers asset, link, winget (review H1)", RepoRetention.UsesArch(new AppDefinition { Asset = "app-{arch}.msi" })
                && RepoRetention.UsesArch(new AppDefinition { Link = "x_{arch}" }) && RepoRetention.UsesArch(new AppDefinition { Source = "winget" }));
            Check("rollback verify: full version, no CompareParts", InstallVerify.Evaluate(true, false, true, F(("8.0.11.34222", "x64")), "8.0.11.34221", 3, "x64", exact: true).Verified == false
                && InstallVerify.Evaluate(true, false, true, F(("8.0.11.34221", "x64")), "8.0.11.34221", 3, "x64", exact: true).Verified == true);
            Check("rollback verify: other line left beside the target = not confirmed", InstallVerify.Evaluate(true, false, true, F(("8.0.11", "x64"), ("9.0.1", "x64")), "8.0.11", null, "x64", exact: true).Verified == false);
            Check("rollback verify: other architecture ignored", InstallVerify.Evaluate(true, false, true, F(("8.0.11", "x64"), ("9.0.1", "x86")), "8.0.11", null, "x64", exact: true).Verified == true);

            var tmp = Path.Combine(Path.GetTempPath(), "ssm-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                var rs = new AppSettings { RepoPath = tmp, RequireSignature = true };
                var vdir = DownloadService.VersionDir(rs, "app", "1.0");
                Directory.CreateDirectory(vdir);
                File.WriteAllText(Path.Combine(vdir, "app.exe"), "not a real installer");
                string Sha(string p) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)));
                void Meta(string json) => File.WriteAllText(Path.Combine(vdir, "download.json"), json);
                var hash = Sha(Path.Combine(vdir, "app.exe"));
                DownloadResult V(string? arch = null) => Task.Run(() => DownloadService.VerifyCachedAsync(rs, "app", "1.0", true, arch, CancellationToken.None)).GetAwaiter().GetResult();   // Task.Run: no UI-thread deadlock
                Meta($"{{\"File\":\"app.exe\",\"Sha256\":\"{hash}\"}}");
                Check("legacy cache entry without unsigned evidence refused", V().FilePath == null);
                Meta($"{{\"File\":\"app.exe\",\"Sha256\":\"{hash}\",\"Arch\":\"x86\",\"UnsignedApproved\":true}}");
                Check("cache entry for another architecture refused", V("x64") is { FilePath: null, Error: { } e1 } && e1.Contains("x86"));
                Meta($"{{\"File\":\"app.exe\",\"Sha256\":\"{new string('0', 64)}\",\"Arch\":\"x64\",\"UnsignedApproved\":true}}");
                Check("changed repo file refused", V("x64") is { FilePath: null, Error: { } e2 } && e2.Contains("changed"));
                Meta($"{{\"File\":\"..\\\\x.exe\",\"Sha256\":\"{hash}\"}}");
                Check("download.json file name with path refused", V().FilePath == null);
                Check("cleanup counts only folders with download.json", RepoRetention.IsDownloadFolder(Path.GetDirectoryName(vdir)!, vdir)
                    && !RepoRetention.IsDownloadFolder(tmp, Directory.CreateDirectory(Path.Combine(tmp, "other", "x")).FullName));

                // F-08: per-architecture folder; a cache entry recorded for another architecture is refused, not installed
                var adir = DownloadService.VersionDir(rs, "app", "2.0@x64");
                Directory.CreateDirectory(adir);
                File.WriteAllText(Path.Combine(adir, "app.exe"), "x");
                File.WriteAllText(Path.Combine(adir, "download.json"), "{\"File\":\"app.exe\",\"Sha256\":\"00\",\"Arch\":\"x86\"}");
                using var dsa = new DownloadService();
                var mis = Task.Run(() => dsa.DownloadAsync(rs, "app", "2.0@x64", "https://invalid.example/app.exe", null, null, CancellationToken.None,
                    arch: "x64", perArch: true)).GetAwaiter().GetResult();
                Check("F-08: cached file for other arch refused, no download", mis is { FilePath: null, FromCache: true, Error: { } e3 } && e3.Contains("x86"));
                Check("F-08: CachedArch reads download.json", DownloadService.CachedArch(rs, "app", "2.0@x64") == "x86" && DownloadService.CachedArch(rs, "app", "9.9") == null);
                // review F-08 (M5): an arch folder whose download.json has no Arch is refused too
                File.WriteAllText(Path.Combine(adir, "download.json"), "{\"File\":\"app.exe\",\"Sha256\":\"00\"}");
                var noArch = Task.Run(() => dsa.DownloadAsync(rs, "app", "2.0@x64", "https://invalid.example/app.exe", null, null, CancellationToken.None,
                    arch: "x64", perArch: true)).GetAwaiter().GetResult();
                Check("F-08: cached file without Arch refused (review M5)", noArch is { FilePath: null, FromCache: true });
                // re-review F-08: a legacy folder with the same name but without the F-08 marker is never reused
                var loose = new AppSettings { RepoPath = tmp, RequireSignature = false };
                DownloadResult Get(string key) => Task.Run(() => dsa.DownloadAsync(loose, "app", key, "https://invalid.example/app.exe", null, null,
                    CancellationToken.None, arch: "x64", perArch: true)).GetAwaiter().GetResult();
                File.WriteAllText(Path.Combine(adir, "download.json"), "{\"File\":\"app.exe\",\"Sha256\":\"00\",\"Arch\":\"x64\"}");
                Check("F-08: legacy look-alike folder without marker refused (re-review)", Get("2.0@x64") is { FilePath: null, FromCache: true, Error: { } e5 } && e5.Contains("marker"));
                File.WriteAllText(Path.Combine(adir, "download.json"), "{\"File\":\"app.exe\",\"Sha256\":\"00\",\"Arch\":\"x64\",\"ArchFolder\":true}");
                Check("F-08: marked arch folder is reused", Get("2.0@x64") is { FilePath: { }, FromCache: true });
                Check("F-08: source version with @ never downloaded", Get("2.0@beta@x64") is { FilePath: null, FromCache: false, Error: { } e6 } && e6.Contains("@"));
                // review F-08 (M2): rollback verify refuses an otherwise valid entry without Arch when an arch is required
                Meta($"{{\"File\":\"app.exe\",\"Sha256\":\"{hash}\",\"UnsignedApproved\":true}}");
                Check("F-08: rollback refuses legacy entry without Arch (review M2)", V("x86") is { FilePath: null, Error: { } e4 } && e4.Contains("unknown architecture"));
            }
            finally { try { Directory.Delete(tmp, true); } catch { /* temp */ } }
        });

        // --- Silent uninstall: method order, splitting, path allowlist (M6-06, ADR 0004) ----
        Guard("UninstallPlanner", () =>
        {
            SoftwareEntry E(string? key, string? quiet = null, string? plain = null) =>
                new() { Name = "X", RegistryKey = key, QuietUninstallString = quiet, UninstallString = plain };
            var def = new AppDefinition { Id = "x", UninstallSilent = @"""C:\Program Files\X\unins000.exe"" /VERYSILENT /NORESTART" };
            const string G = "{AC76BA86-7AD7-1031-7B44-AC0F074E4100}";

            // method order
            var p = UninstallPlanner.Plan(E(G, @"""C:\Program Files\X\u.exe"" /S"), def);
            Check("GUID key wins: msiexec /x /qn /norestart", p.IsMsi && p.Arguments == $"/x {G} /qn /norestart" && p.Method == "MSI");
            Check("lowercase GUID key accepted, upper-cased", UninstallPlanner.Plan(E(G.ToLowerInvariant()), null).Arguments == $"/x {G} /qn /norestart");
            Check("{GUID}_is1 is no product code", !UninstallPlanner.IsProductCode(G + "_is1"));
            Check("GUID with extra characters is no product code", !UninstallPlanner.IsProductCode(G + " ") && !UninstallPlanner.IsProductCode("x" + G)
                && !UninstallPlanner.IsProductCode("{AC76BA86-7AD7-1031-7B44-AC0F074E410}") && !UninstallPlanner.IsProductCode(G + "\n"));
            p = UninstallPlanner.Plan(E("X_is1", @"""C:\Program Files\X\u.exe"" /S"), def);
            Check("no GUID: QuietUninstallString", p.CanRun && p.Method == "QuietUninstallString" && p.Exe == @"C:\Program Files\X\u.exe" && p.Arguments == "/S");
            p = UninstallPlanner.Plan(E("X_is1"), def);
            Check("no quiet string: UninstallSilent from apps.json", p.CanRun && p.Method == "apps.json" && p.Arguments == "/VERYSILENT /NORESTART" && p.Display == "unins000.exe");
            p = UninstallPlanner.Plan(E("X_is1", null, @"""C:\Program Files\X\u.exe"""), null);
            Check("plain UninstallString is never run", !p.CanRun && p.Refusal!.StartsWith("no silent uninstall known"));

            // splitting
            Check("unquoted path with blanks up to .exe", UninstallPlanner.Split(@"C:\Program Files\X Y\unins000.exe /SILENT") is (@"C:\Program Files\X Y\unins000.exe", "/SILENT", null));
            Check("quoted path, no arguments", UninstallPlanner.Split(@"""C:\Program Files\X\u.exe""") is (@"C:\Program Files\X\u.exe", "", null));
            Check("quote inside the path refused", UninstallPlanner.Split(@"""C:\Program Files\X\u.exe""x /S").Error == "quote in the path"
                && UninstallPlanner.FromCommand("q", @"C:\Program Files\X""\u.exe /S").Refusal == "quote in the path");
            Check("unclosed quote refused", UninstallPlanner.Split(@"""C:\Program Files\X\u.exe /S").Error != null);
            Check("control character refused", UninstallPlanner.Split("\"C:\\Program Files\\X\\u.exe\" /S\r\ncalc").Error != null);

            // review attacks (task M6-06 notes): the tail stays a plain argument string, the program stays checked
            p = UninstallPlanner.FromCommand("q", @"""C:\Program Files\X\u.exe"" /S & calc");
            Check("'& calc' stays an argument of the checked program", p.CanRun && p.Exe == @"C:\Program Files\X\u.exe" && p.Arguments == "/S & calc");
            p = UninstallPlanner.FromCommand("q", @"""; Remove-Item C:\ -Recurse; """);
            Check("'\"; Remove-Item …' refused", !p.CanRun);
            Check("UNC program refused", UninstallPlanner.FromCommand("q", @"\\evil\share\x.exe /S").Refusal == "UNC path not allowed"
                && UninstallPlanner.FromCommand("q", @"""\\evil\share\x.exe"" /S").Refusal == "UNC path not allowed");
            Check("8.3 short path refused", UninstallPlanner.CheckPath(@"C:\PROGRA~1\X\u.exe") != null && UninstallPlanner.CheckPath(@"C:\Program Files\X~1\u.exe") != null);
            Check("'..' escape refused", UninstallPlanner.CheckPath(@"C:\Program Files\..\Windows\System32\cmd.exe") != null);
            Check("other folder refused", UninstallPlanner.CheckPath(@"C:\Windows\System32\cmd.exe") != null && UninstallPlanner.CheckPath(@"C:\Users\x\u.exe") != null
                && UninstallPlanner.CheckPath(@"C:\Program Files Evil\u.exe") != null && UninstallPlanner.CheckPath(@"C:\Program Files\u.cmd") != null);
            Check("relative, %VAR%, ADS and forward slash refused", UninstallPlanner.CheckPath(@"u.exe") != null && UninstallPlanner.CheckPath(@"%ProgramFiles%\X\u.exe") != null
                && UninstallPlanner.CheckPath(@"C:\Program Files\X\u.exe:ads.exe") != null && UninstallPlanner.CheckPath(@"C:\Program Files/X/u.exe") != null
                && UninstallPlanner.CheckPath(@"C:\Program Files\X \u.exe") != null);
            Check("Program Files (x86) and ProgramData allowed", UninstallPlanner.CheckPath(@"D:\Program Files (x86)\X\u.exe") == null && UninstallPlanner.CheckPath(@"C:\ProgramData\Package Cache\{x}\setup.exe") == null);
            Check("root folder alone refused", UninstallPlanner.CheckPath(@"C:\Program Files\") != null);

            // msiexec from a QuietUninstallString: only the GUID is taken over
            p = UninstallPlanner.FromCommand("QuietUninstallString", $"MsiExec.exe /X{G} /qn");
            Check("msiexec /X{GUID} → fixed MSI line", p.IsMsi && p.Arguments == $"/x {G} /qn /norestart");
            Check("msiexec /i refused", !UninstallPlanner.FromCommand("q", @"msiexec /i \\evil\x.msi /qn").CanRun
                && !UninstallPlanner.FromCommand("q", $"msiexec.exe /i {G}").CanRun);
            Check("msiexec extra switches dropped", UninstallPlanner.FromCommand("q", $@"C:\Windows\System32\msiexec.exe /x {G} TRANSFORMS=\\evil\t.mst /forcerestart").Arguments == $"/x {G} /qn /norestart");
            Check("msiexec.exe outside the system folder is an ordinary program (refused)", !UninstallPlanner.FromCommand("q", $@"C:\Temp\msiexec.exe /x {G}").CanRun);
            Check("forced restart refused", UninstallPlanner.FromCommand("q", @"""C:\Program Files\X\u.exe"" /S /forcerestart").Refusal != null);

            // exit codes and verification
            Check("1605 = not installed, counts as done", UninstallPlanner.Interpret(1605) is (true, false, true, _));
            Check("3010 = reboot", UninstallPlanner.Interpret(3010) is (true, true, false, _) && UninstallPlanner.Interpret(1603).Success == false && UninstallPlanner.Interpret(null).Success == false);
            Check("key gone + rescan clean = confirmed", UninstallPlanner.Verify(true, false, false, true, false).Verified == true);
            Check("still in rescan = not confirmed", UninstallPlanner.Verify(true, false, false, true, true).Verified == false);
            Check("key still present on the server = not confirmed, even if the rescan misses it (review M6-06)", UninstallPlanner.Verify(true, false, true, true, false).Verified == false);
            Check("key check unknown = not confirmed", UninstallPlanner.Verify(true, false, null, true, false).Verified == false);
            Check("3010 and still there = reboot text", UninstallPlanner.Verify(true, true, true, true, true).Text.StartsWith("restart needed"));
            Check("rescan failed = never confirmed", UninstallPlanner.Verify(true, false, false, false, false).Verified == false);
            Check("uninstaller failed = failed", UninstallPlanner.Verify(false, false, false, true, false).Verified == null);
            var a = new SoftwareEntry { Name = "X", RegistryKey = G, Architecture = "x64" };
            Check("same key = same entry, even with a changed display name (review M6-06)", UninstallPlanner.SameEntry(a, new SoftwareEntry { Name = "X 2.0", RegistryKey = G.ToLowerInvariant(), Architecture = "x64" })
                && !UninstallPlanner.SameEntry(a, new SoftwareEntry { Name = "X", RegistryKey = "{00000000-0000-0000-0000-000000000000}", Architecture = "x64" }));
            Check("no key: name and hive decide", UninstallPlanner.SameEntry(new SoftwareEntry { Name = "Y", Architecture = "x64" }, new SoftwareEntry { Name = "y", Architecture = "x64" })
                && !UninstallPlanner.SameEntry(new SoftwareEntry { Name = "Y", Architecture = "x64" }, new SoftwareEntry { Name = "Y", Architecture = "x86" }));
            Check("1641 = reboot started", UninstallPlanner.Interpret(1641) is (true, true, false, _));
            Check("remote KeyPresent parsed", UninstallService.FromJson("{\"ExitCode\":0,\"KeyPresent\":true}", "WinRM", TimeSpan.Zero).KeyPresent == true
                && UninstallService.FromJson("{\"ExitCode\":0,\"KeyPresent\":false}", "WinRM", TimeSpan.Zero).KeyPresent == false
                && UninstallService.FromJson("{\"ExitCode\":0,\"KeyPresent\":null}", "WinRM", TimeSpan.Zero).KeyPresent == null);

            // script hosts and restart suppression (review M6-06)
            Check("script host under Program Files refused", !UninstallPlanner.FromCommand("q", @"""C:\Program Files\PowerShell\7\pwsh.exe"" -c calc").CanRun
                && !UninstallPlanner.FromCommand("q", @"""C:\Program Files\Python312\python.exe"" -c x").CanRun
                && !UninstallPlanner.FromCommand("q", @"""C:\Program Files\nodejs\node.exe"" x.js").CanRun
                && !UninstallPlanner.FromCommand("q", @"""C:\Program Files\X\python3.12.exe"" x").CanRun);
            Check("ordinary uninstaller is no script host", !UninstallPlanner.IsScriptHost(@"C:\Program Files\X\uninstall.exe") && !UninstallPlanner.IsScriptHost(@"C:\Program Files\X\unins000.exe"));
            Check("Inno uninstaller gets /NORESTART", UninstallPlanner.FromCommand("q", @"""C:\Program Files\X\unins000.exe"" /VERYSILENT").Arguments == "/VERYSILENT /NORESTART"
                && UninstallPlanner.FromCommand("q", @"""C:\Program Files\X\unins001.exe"" /SILENT /norestart").Arguments == "/SILENT /norestart");

            // remote result and quoting
            Check("server refusal is reported", UninstallService.FromJson("{\"Refused\":\"Pfad ungültig\"}", "WinRM", TimeSpan.Zero) is { Success: false, Message: "refused on the server: Pfad ungültig" });
            Check("remote exit 0 = deinstalliert", UninstallService.FromJson("{\"ExitCode\":0,\"TimedOut\":false}", "WinRM", TimeSpan.Zero) is { Success: true, ExitCode: 0 });
            Check("Base64 survives quotes and typographic quotes", Encoding.UTF8.GetString(Convert.FromBase64String(UninstallService.B64("a'’\"b"))) == "a'’\"b"
                && UninstallService.B64("x").All(c => char.IsLetterOrDigit(c) || c is '+' or '/' or '='));
            Check("Quote doubles ' and typographic single quotes", WindowsPowerShell.Quote("a'b’c‘d‚e‛f") == "'a''b’’c‘‘d‚‚e‛‛f'");
            Check("history line with Action loads", System.Text.Json.JsonSerializer.Deserialize<InstallRecord>("{\"Action\":\"uninstall\",\"Server\":\"S\"}")?.Action == "uninstall");
        });

        // --- Own packages: format and loader (M9-01, ADR 0005) ----------------
        Guard("PackageStore", () =>
        {
            const string H = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            PackageManifest M(string version = "1.2.0") => new()
            {
                Id = "MyTool", Name = "My Tool", Version = version, Installer = "MyTool.msi", Kind = "msi",
                Transforms = new() { "cfg\\site.mst" }, Detect = new() { Match = "^My Tool \\d" },
                Files = new(StringComparer.OrdinalIgnoreCase) { ["MyTool.msi"] = H, ["cfg\\site.mst"] = H },
            };
            Check("valid manifest", PackageStore.Validate(M()) == null, PackageStore.Validate(M()));
            foreach (var bad in new[] { "..\\x.msi", "C:\\x.msi", "\\\\evil\\share\\x.msi", "a\\..\\..\\x.msi", "x.msi:ads", "sub\\.\\x.msi" })
                Check($"path escape refused: {bad}", !PackageStore.IsSafeRelative(bad));
            Check("nested relative path ok", PackageStore.IsSafeRelative("cfg\\site.mst") && PackageStore.IsSafeRelative("bin/a.dll"));
            var m1 = M(); m1.Files.Remove("cfg\\site.mst");
            Check("transform missing in Files refused", PackageStore.Validate(m1)?.Contains("missing in Files") == true);
            var m2 = M(); m2.Kind = "exe";
            Check("kind/extension mismatch refused", PackageStore.Validate(m2) != null);
            var m3 = M(); m3.Installer = "setup.exe"; m3.Kind = "exe"; m3.Transforms.Clear(); m3.Files = new() { ["setup.exe"] = H };
            Check("exe without silent refused", PackageStore.Validate(m3)?.Contains("silent") == true);
            var m4 = M(); m4.Files["MyTool.msi"] = "abc";
            Check("bad hash refused", PackageStore.Validate(m4) != null);
            var m5 = M(); m5.Detect.Match = "([";
            Check("bad detect regex refused", PackageStore.Validate(m5) != null);
            Check("folder name must match id/version", PackageStore.Validate(M(), "Other", "1.2.0") != null && PackageStore.Validate(M(), "mytool", "1.3.0") != null);

            var dir = Path.Combine(Path.GetTempPath(), "ssm-pkg-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                foreach (var v in new[] { "1.2.0", "1.10.0", "1.9.3" })
                {
                    var d = Directory.CreateDirectory(Path.Combine(dir, "MyTool", v)).FullName;
                    File.WriteAllText(Path.Combine(d, PackageStore.ManifestName), JsonSerializer.Serialize(M(v)));
                }
                var broken = Directory.CreateDirectory(Path.Combine(dir, "MyTool", "2.0.0")).FullName;
                File.WriteAllText(Path.Combine(broken, PackageStore.ManifestName), JsonSerializer.Serialize(M("2.0.0")).Replace("MyTool.msi", "..\\\\MyTool.msi"));
                PackageStore.Reload(dir);
                Check("three valid versions loaded, broken one skipped", PackageStore.All.Count == 3);
                Check("newest = 1.10.0 (numeric order)", PackageStore.Newest("mytool")?.Manifest.Version == "1.10.0");
                var app = PackageStore.CatalogApps().Single();
                Check("catalog app per package, installable, never downloaded", app.Id == "pkg-mytool" && app.SourceKind == "package" && !app.CheckOnly && !app.Download);
                Check("latest from package", PackageStore.Latest(app).Version == "1.10.0");
            }
            finally
            {
                PackageStore.Reload(PackageStore.Root);
                try { Directory.Delete(dir, true); } catch { /* temp */ }
            }
        });

        // --- Package integrity (M9-05, ADR 0005 §4/§5) -------------------------
        Guard("PackageIntegrity", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "ssm-int-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "cfg"));
                File.WriteAllBytes(Path.Combine(dir, "Agent.msi"), Encoding.ASCII.GetBytes("fake msi payload"));
                File.WriteAllBytes(Path.Combine(dir, "cfg", "site.mst"), Encoding.ASCII.GetBytes("fake transform"));
                var m = new PackageManifest
                {
                    Id = "agent", Name = "Agent", Version = "1.0.0", Installer = "Agent.msi", Kind = "msi",
                    Transforms = new() { "cfg\\site.mst" }, Detect = new() { Match = "^Agent \\d" },
                    Files = PackageIntegrity.HashFolder(dir),
                };
                Authenticode.Result Signed(string _) => new(true, "Test CA", "Signatur gültig");
                Authenticode.Result Unsigned(string _) => new(false, null, "nicht signiert") { NoSignature = true };
                Authenticode.Result Broken(string _) => new(false, null, "Signatur ungültig (0x80096010)");

                Check("HashFolder pins both files", m.Files.Count == 2 && m.Files.ContainsKey("cfg\\site.mst"));
                var ok = PackageIntegrity.Check(m, dir, Signed);
                Check("intact signed package ok", ok.Ok && ok.Signed, string.Join("; ", ok.Problems));
                Check("unsigned without approval refused", PackageIntegrity.Check(m, dir, Unsigned) is { Ok: false } r1 && r1.Problems.Any(p => p.Contains("approval")));
                m.UnsignedApproved = new PackageApproval { User = "DEMO\\admin", Time = DateTime.Now };
                Check("approval without installer hash does not count (review M9-04 round 2)", !PackageIntegrity.Check(m, dir, Unsigned).Ok);
                m.UnsignedApproved.InstallerSha256 = new string('0', 64);
                Check("approval for other bytes does not count", !PackageIntegrity.Check(m, dir, Unsigned).Ok);
                m.UnsignedApproved.InstallerSha256 = m.Files["Agent.msi"];
                Check("unsigned with approval ok", PackageIntegrity.Check(m, dir, Unsigned) is { Ok: true, UnsignedApproved: true });
                Check("approval does not cover an unclear signature failure without signer (round 3)", !PackageIntegrity.Check(m, dir, Broken).Ok);
                m.UnsignedApproved = null;

                File.WriteAllBytes(Path.Combine(dir, "cfg", "site.mst"), Encoding.ASCII.GetBytes("fake transforM"));
                Check("changed byte detected", PackageIntegrity.Check(m, dir, Signed) is { Ok: false } r2 && r2.Problems.Single().Contains("changed"));
                File.Delete(Path.Combine(dir, "cfg", "site.mst"));
                Check("missing file detected", PackageIntegrity.Check(m, dir, Signed) is { Ok: false } r3 && r3.Problems.Single().Contains("fehlt"));
                File.WriteAllBytes(Path.Combine(dir, "cfg", "site.mst"), Encoding.ASCII.GetBytes("fake transform"));
                Check("restored file ok again", PackageIntegrity.Check(m, dir, Signed).Ok);
                File.WriteAllBytes(Path.Combine(dir, "helper.exe"), new byte[] { 0x4D, 0x5A });
                Check("extra .exe detected", PackageIntegrity.Check(m, dir, Signed) is { Ok: false } r4 && r4.Problems.Single().Contains("executable"));
                File.Delete(Path.Combine(dir, "helper.exe"));
                File.WriteAllText(Path.Combine(dir, PackageStore.ManifestName), "{}");
                Check("package.json itself is not an extra file", PackageIntegrity.Check(m, dir, Signed).Ok);
                var bad = PackageIntegrity.Check(new PackageManifest { Id = "x" }, dir, Signed);
                Check("invalid manifest refused", !bad.Ok && bad.Summary.StartsWith("Package locked"));

                // review M9-05 / M9-06 gaps
                File.WriteAllBytes(Path.Combine(dir, "cfg", "extra.txt"), new byte[] { 1 });
                Check("extra file in a subfolder detected", PackageIntegrity.Check(m, dir, Signed) is { Ok: false } r5 && r5.Problems.Any(p => p.Contains("cfg\\extra.txt")));
                File.Delete(Path.Combine(dir, "cfg", "extra.txt"));
                var lower = new PackageManifest { Id = m.Id, Name = m.Name, Version = m.Version, Installer = m.Installer, Kind = m.Kind, Transforms = m.Transforms,
                    Detect = m.Detect, Files = m.Files.ToDictionary(f => f.Key, f => f.Value.ToLowerInvariant(), StringComparer.OrdinalIgnoreCase) };
                Check("lower-case pinned hashes accepted", PackageIntegrity.Check(lower, dir, Signed).Ok);
                Authenticode.Result Revoked(string _) => new(false, "Revoked Corp", "Signatur ungültig (0x800B010C)");
                m.UnsignedApproved = new PackageApproval { User = "DEMO\\admin", Time = DateTime.Now };
                Check("approval does not cover an invalid signature", PackageIntegrity.Check(m, dir, Revoked) is { Ok: false } r6 && r6.Problems.Any(p => p.Contains("Signatur ungültig")));
                m.UnsignedApproved = null;
                var staged = PackageIntegrity.Stage(m, dir, out var stageProblems);
                Check("stage copies only pinned files and re-hashes them", staged != null && stageProblems.Count == 0
                    && Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories).Count() == m.Files.Count
                    && staged.StartsWith(Path.Combine(Path.GetTempPath(), "SSM-stage"), StringComparison.OrdinalIgnoreCase), string.Join("; ", stageProblems));
                PackageIntegrity.DeleteStage(staged);
                Check("staged copy removed", staged != null && !Directory.Exists(staged));
                PackageIntegrity.DeleteStage(dir);
                Check("DeleteStage never touches a folder outside SSM-stage", File.Exists(Path.Combine(dir, "Agent.msi")));
                var unreadable = PackageIntegrity.Check(m, Path.Combine(dir, "does-not-exist", "x"), Signed);
                Check("missing folder refused, no exception", !unreadable.Ok);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { /* temp */ }
            }
        });

        // --- Package folder transfer (M9-06) ----------------------------------
        Guard("PackageTransfer", () =>
        {
            Check("own success code 1 counts", InstallService.Interpret(1, new[] { 1 }) is { Success: true, Reboot: false });
            Check("without own codes 1 fails", !InstallService.Interpret(1, null).Success && !InstallService.Interpret(1, new[] { 2 }).Success);
            Check("3010 keeps reboot flag with own codes", InstallService.Interpret(3010, new[] { 3010 }) is { Success: true, Reboot: true });
            Check("timeout never success", !InstallService.Interpret(null, new[] { 0, 1 }).Success);
            Check("TRANSFORMS appended, quoted", InstallService.WithTransforms("/qn /norestart", new[] { @"C:\T\4.2\cfg\site.mst", @"C:\T\4.2\b.mst" })
                == "/qn /norestart TRANSFORMS=\"C:\\T\\4.2\\cfg\\site.mst;C:\\T\\4.2\\b.mst\"");
            Check("pinned transforms always appended, a property ending in TRANSFORMS cannot drop them (round 3)", InstallService.WithTransforms("/qn MYTRANSFORMS=1", new[] { "a.mst" }) == "/qn MYTRANSFORMS=1 TRANSFORMS=\"a.mst\"");
            Check("no transforms = unchanged", InstallService.WithTransforms("/qn", Array.Empty<string>()) == "/qn");

            var m = new PackageManifest
            {
                Id = "agent", Name = "Agent", Version = "4.2.17", Installer = "Agent.msi", Kind = "msi",
                Transforms = new() { "cfg/site.mst" }, SuccessCodes = new() { 1 }, Detect = new() { Match = "^Agent" },
                Files = new() { ["Agent.msi"] = new string('0', 64), ["cfg/site.mst"] = new string('0', 64) },
            };
            var src = InstallService.InstallSource.ForPackage(new PackageVersion(m, @"C:\Pkgs\agent\4.2.17\"));
            Check("package source: folder, prefixed paths", src.IsFolder && src.RemoteFile == @"4.2.17\Agent.msi" && src.Transforms.Single() == @"4.2.17\cfg\site.mst" && src.SuccessCodes.Contains(1));
            var cmd = InstallService.PsExecCommand(src, "/qn /norestart", @"%SystemRoot%\Temp\SSM\x");
            Check("PsExec command: cd, msiexec, transforms, log", cmd == "cd /d \"%SystemRoot%\\Temp\\SSM\\x\\4.2.17\" && \"%SystemRoot%\\System32\\msiexec.exe\" /i \"%SystemRoot%\\Temp\\SSM\\x\\4.2.17\\Agent.msi\" /qn /norestart " +
                "TRANSFORMS=\"%SystemRoot%\\Temp\\SSM\\x\\4.2.17\\cfg\\site.mst\" /l*v \"%SystemRoot%\\Temp\\SSM\\x\\install.log\"", cmd);
            var single = InstallService.InstallSource.ForFile(@"C:\Repo\7zip\24.09\7z.msi")!;
            Check("single file unchanged (no cd, no transforms)", InstallService.PsExecCommand(single, "/qn", @"D:\t") == "\"%SystemRoot%\\System32\\msiexec.exe\" /i \"D:\\t\\7z.msi\" /qn /l*v \"D:\\t\\install.log\"");
            Check("no credentials on the command line", !cmd.Contains("-u ") && !cmd.Contains("-p "));
            Check("restart-forcing parameters detected (round 3)", InstallService.ForcesRestart("/qn /forcerestart") && InstallService.ForcesRestart("/qn REBOOT=Force") && InstallService.ForcesRestart("/quiet /promptrestart")
                && !InstallService.ForcesRestart("/qn /norestart") && !InstallService.ForcesRestart("/qn REBOOT=ReallySuppress") && !InstallService.ForcesRestart("/VERYSILENT /NORESTART"));
            Check("MSI own parameters get /norestart", InstallService.EnsureNoRestart("/qn ALLUSERS=1") == "/qn ALLUSERS=1 /norestart"
                && InstallService.EnsureNoRestart("/qn /norestart") == "/qn /norestart" && InstallService.EnsureNoRestart("/qn REBOOT=ReallySuppress") == "/qn REBOOT=ReallySuppress");
            Check("PsExec refuses cmd.exe metacharacters", InstallService.PsExecUnsafe("/qn", "a.msi") == null
                && InstallService.PsExecUnsafe("/qn KEY=%SECRET%") != null && InstallService.PsExecUnsafe("/S & calc") != null
                && InstallService.PsExecUnsafe("/qn \"x") != null && InstallService.PsExecUnsafe("/qn", "a^b.msi") != null);
            var mBad = new PackageManifest { Id = "agent", Name = "Agent", Version = "1.0", Installer = "a.msi", Kind = "msi", Detect = new() { Match = "^A" },
                Files = new(StringComparer.OrdinalIgnoreCase) { ["a.msi"] = new string('0', 64) } };
            Check("manifest without problems is valid", PackageStore.Validate(mBad) == null, PackageStore.Validate(mBad));
            mBad.Version = "1.0\\..\\..\\x";
            Check("version with path characters refused", PackageStore.Validate(mBad) != null);
            mBad.Version = "1.0"; mBad.Silent = "/qn TRANSFORMS=C:\\evil.mst";
            Check("TRANSFORMS in Silent refused", PackageStore.Validate(mBad)?.Contains("TRANSFORMS") == true);

            var dir = Path.Combine(Path.GetTempPath(), "ssm-copy-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "src", "cfg"));
                File.WriteAllText(Path.Combine(dir, "src", "a.msi"), "a");
                File.WriteAllText(Path.Combine(dir, "src", "cfg", "site.mst"), "b");
                InstallService.CopyFolder(Path.Combine(dir, "src"), Path.Combine(dir, "dst", "4.2"));
                Check("folder copied recursively", File.ReadAllText(Path.Combine(dir, "dst", "4.2", "cfg", "site.mst")) == "b" && File.Exists(Path.Combine(dir, "dst", "4.2", "a.msi")));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { /* temp */ }
            }
        });

        // --- Pending reboot from the history (M6-04) ---------------------------
        Guard("RebootFromHistory", () =>
        {
            var boot = new DateTime(2026, 11, 20, 8, 0, 0);
            InstallRecord R(string srv, DateTime t, bool reboot = true, bool ok = true) =>
                new() { Server = srv, AppId = "7zip", Software = "7-Zip", ToVersion = "24.09", Time = t, RebootRequired = reboot, Success = ok };
            var h = new[]
            {
                R("SRV-01", boot.AddHours(2)),                // after boot: pending
                R("SRV-01", boot.AddHours(-3)),               // before boot: done
                R("SRV-01", boot.AddSeconds(30)),             // within the 1-minute clock skew: treated as before the boot
                R("SRV-01", boot.AddHours(1), reboot: false), // no 3010
                R("SRV-01", boot.AddHours(1), ok: false),     // failed install
                R("SRV-02", boot.AddHours(5)),
            };
            Check("only successful 3010 installs after boot + skew", RebootFromHistory.Pending(h, "srv-01", boot).Count == 1);
            Check("unknown last boot: every 3010 install counts", RebootFromHistory.Pending(h, "SRV-01", null).Count == 3);
            Check("other servers ignored", RebootFromHistory.Pending(h, "SRV-03", boot).Count == 0);
            var historyByServer = RebootFromHistory.IndexByServer(h);
            Check("history index keeps only successful reboot records for the matching server",
                historyByServer["srv-01"].Count() == 3 && !historyByServer["SRV-03"].Any());
            Check("indexed history preserves pending records and their order",
                RebootFromHistory.Pending(historyByServer["srv-01"], "srv-01", boot)
                    .SequenceEqual(RebootFromHistory.Pending(h, "srv-01", boot)) &&
                RebootFromHistory.Pending(historyByServer["srv-01"], "srv-01", null)
                    .SequenceEqual(RebootFromHistory.Pending(h, "srv-01", null)));
            var text = RebootFromHistory.Text(RebootFromHistory.Pending(h, "SRV-01", boot));
            Check("text names the install", text == "installation 7-Zip 24.09 on 2026-11-20 10:00", text);
            Check("a real 3010 three minutes after boot counts (review M6-04)", RebootFromHistory.Pending(new[] { R("SRV-09", boot.AddMinutes(3)) }, "SRV-09", boot).Count == 1);
            var srvR = new ServerInfo { Name = "SRV-01", HostName = "srv-01.demo.local" };
            srvR.SetHistoryReboot(text);
            Check("server shows pending with the source", srvR.RebootPending && srvR.RebootText.Contains("7-Zip") && srvR.AlertsText.Contains("Restart"));
        });

        Guard("Inventory concurrent saves", () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "ssm-inventory-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var path = Path.Combine(dir, "inventory.json");
                File.WriteAllText(path, """{"Servers":[{"Name":"SRV-OLD"}]}""");
                var old = InventoryStore.Load(out var firstReader, path);
                InventoryStore.Load(out var secondReader, path);
                Check("legacy inventory loads with a usable file stamp",
                    old.Count == 1 && old[0].HostName == "SRV-OLD" && firstReader != null);

                var replacement = InventoryStore.Capture(new[] { new ServerInfo { Name = "SRV-NEW", HostName = "srv-new.demo.local" } });
                var saved = InventoryStore.Save(replacement, firstReader, path);
                var staleRejected = false;
                try { InventoryStore.Save(InventoryStore.Capture(old), secondReader, path); }
                catch (InventoryStore.ConflictException cex) { staleRejected = cex.Actual == saved; }
                var current = InventoryStore.Load(out var currentStamp, path);
                Check("stale inventory writer cannot replace the new snapshot",
                    staleRejected && saved == currentStamp && current.Count == 1 && current[0].Name == "SRV-NEW");

                // F-20: an unreadable file must not block saving forever; a copy of it is kept
                var broken = Path.Combine(dir, "broken.json");
                File.WriteAllText(broken, "{ not json");
                var none = InventoryStore.Load(out var brokenStamp, broken);
                var repaired = false;
                try { InventoryStore.Save(replacement, brokenStamp, broken); repaired = true; }
                catch (IOException) { }
                Check("unreadable inventory: empty list, next save replaces it, copy kept (F-20)",
                    none.Count == 0 && brokenStamp != null && repaired &&
                    InventoryStore.Load(out _, broken).Count == 1 &&
                    Directory.EnumerateFiles(dir, "broken.json.broken-*").Any());

                // F-20: the conflict can be resolved by saving against the current stamp (the "Überschreiben" answer)
                var forced = InventoryStore.Save(InventoryStore.Capture(old), InventoryStore.CurrentStamp(path), path);
                Check("overwrite after conflict uses the current stamp (F-20)",
                    InventoryStore.Load(out var forcedStamp, path)[0].Name == "SRV-OLD" && forced == forcedStamp);
            }
            finally { Directory.Delete(dir, recursive: true); }
        });

        // --- Install picker rules (M9-07, round 2) -----------------------
        Guard("PackageTargetRow", () =>
        {
            ViewModels.PackageTargetRow Row(string installed, string target, string? scanError = null) =>
                new(new ServerInfo { Name = "SRV-X", HostName = "srv-x.demo.local", ScanError = scanError }, new PackageServerStatus(PackageState.Outdated, installed, 1, "veraltet"), true, target);
            Check("same major update selectable and preselected", Row("4.1.9", "4.2.17") is { Selectable: true, IsSelected: true });
            var higher = new ViewModels.PackageTargetRow(new ServerInfo { Name = "SRV-Z", HostName = "srv-z.demo.local" }, new PackageServerStatus(PackageState.Current, "5.0.1", 1, "aktuell"), true, "4.2.17");
            Check("higher installed major not selectable for an older package (round 3)", !higher.Selectable);
            Check("empty query is not a secret, a real one is", !WebSourceService.HasSecretParts(new Uri("https://a.example/x.msi?")) && WebSourceService.HasSecretParts(new Uri("https://a.example/x.msi?t=1")));
            Check("version with trailing dot refused", PackageStore.Validate(new PackageManifest { Id = "a", Name = "A", Version = "1.2.", Installer = "a.msi", Kind = "msi", Detect = new() { Match = "^A" }, Files = new(StringComparer.OrdinalIgnoreCase) { ["a.msi"] = new string('0', 64) } }) != null);
            Check("new major blocked until uninstall exists (F-05)", Row("4.1.9", "5.0.0") is { Selectable: false, BlockReason: var b1 } && b1!.Contains("F-05"));
            Check("failed last scan blocks the server", Row("4.1.9", "4.2.17", "WinRM-Fehler") is { Selectable: false, BlockReason: var b2 } && b2!.Contains("scan"));
            var oldScan = new ViewModels.PackageTargetRow(new ServerInfo { Name = "SRV-Y", HostName = "srv-y.demo.local", LastScan = DateTime.Now.AddDays(-2) },
                new PackageServerStatus(PackageState.Missing, null, 0, "fehlt"), true, "4.2.17");
            Check("inventory older than 24 h blocks a rollout (round 3)", !oldScan.Selectable && oldScan.BlockReason!.Contains("older"));
        });

        // --- Package builder (M9-04) ------------------------------------------
        Guard("PackageBuilder", () =>
        {
            Check("SuggestId", PackageBuilder.SuggestId("Contoso Agent 4.2") == "contoso-agent-4-2" && PackageBuilder.SuggestId("  ") == "paket");
            Check("ParseCodes skips standard codes", string.Join(",", PackageBuilder.ParseCodes("1, 3010;0 1 2", out _)!) == "1,2");
            Check("ParseCodes refuses text", PackageBuilder.ParseCodes("1, x", out var codeErr) == null && codeErr!.Contains("x"));

            var dir = Path.Combine(Path.GetTempPath(), "ssm-build-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                var src = Directory.CreateDirectory(Path.Combine(dir, "src", "cfg")).Parent!.FullName;
                File.WriteAllText(Path.Combine(src, "Agent.msi"), "msi bytes");
                File.WriteAllText(Path.Combine(src, "cfg", "site.mst"), "mst bytes");
                var root = Path.Combine(dir, "Packages");
                var d = new PackageDraft
                {
                    Id = "agent", Name = "Agent", Version = "1.0.0", Kind = "msi", Installer = "Agent.msi", Silent = "/qn /norestart",
                    DetectMatch = "^Agent \\d", SuccessCodes = "1", Transforms = new() { "cfg\\site.mst" },
                    Files = new() { new PackageFile(Path.Combine(src, "Agent.msi"), "Agent.msi"), new PackageFile(Path.Combine(src, "cfg", "site.mst"), "cfg\\site.mst") },
                };
                Check("draft valid", PackageBuilder.Validate(d, root) == null, PackageBuilder.Validate(d, root));
                var pv = PackageBuilder.Save(d, root, "DEMO\\admin", DateTime.Now);
                Check("saved into Packages\\<Id>\\<Version>", pv.Folder == Path.Combine(root, "agent", "1.0.0") && File.Exists(Path.Combine(pv.Folder, "cfg", "site.mst")));
                Check("saved package passes integrity", PackageIntegrity.Check(pv.Manifest, pv.Folder, _ => new Authenticode.Result(true, "T", "ok")).Ok);
                Check("no approval without tick", pv.Manifest.UnsignedApproved == null && pv.Manifest.SuccessCodes.SequenceEqual(new[] { 1 }));
                PackageStore.Reload(root);
                Check("saved package loads", PackageStore.Find("agent", "1.0.0") != null);
                Check("same version refused", PackageBuilder.Validate(d, root)?.Contains("already exists") == true);
                var approvedDraft = new PackageDraft { Id = d.Id, Name = d.Name, Version = "1.0.2", Kind = "msi", Installer = "Agent.msi", Silent = d.Silent,
                    DetectMatch = d.DetectMatch, Transforms = d.Transforms, Files = d.Files, ApproveUnsigned = true, ApprovedInstallerSha256 = new string('0', 64) };
                var refused = false;
                try { PackageBuilder.Save(approvedDraft, root, "DEMO\\admin", DateTime.Now); } catch (InvalidOperationException) { refused = true; }
                Check("approval refused when the installer changed since the wizard looked at it (review M9-04 round 2)", refused && !Directory.Exists(Path.Combine(root, "agent", "1.0.2")));
                approvedDraft.ApprovedInstallerSha256 = PackageIntegrity.HashFile(Path.Combine(src, "Agent.msi"));
                var pvA = PackageBuilder.Save(approvedDraft, root, "DEMO\\admin", DateTime.Now);
                Check("approval bound to the installer hash", pvA.Manifest.UnsignedApproved?.InstallerSha256 == pvA.Manifest.Files["Agent.msi"]
                    && PackageIntegrity.Check(pvA.Manifest, pvA.Folder, _ => new Authenticode.Result(false, null, "x") { NoSignature = true }).Ok);
                PackageBuilder.Delete(pvA);
                var bad = new PackageDraft { Id = d.Id, Name = d.Name, Version = "1.0.1", Kind = "msi", Installer = "Agent.msi", DetectMatch = d.DetectMatch, Files = d.Files.Append(new PackageFile(d.Files[0].Source, "package.json")).ToList() };
                Check("package.json as file refused", PackageBuilder.Validate(bad, root) != null);

                var edited = PackageBuilder.ToManifest(d, pv.Manifest.Files, "DEMO\\admin", DateTime.Now);
                edited.Silent = "/qn REBOOT=ReallySuppress";
                edited.UnsignedApproved = new PackageApproval { User = "DEMO\\admin", Time = DateTime.Now };
                var pv2 = PackageBuilder.SaveManifest(pv, edited);
                Check("edit keeps files and hashes", pv2.Manifest.Files.SequenceEqual(pv.Manifest.Files) && PackageIntegrity.Check(pv2.Manifest, pv2.Folder, _ => new Authenticode.Result(false, null, "x") { NoSignature = true }).Ok);

                var prev = PackageBuilder.FromPrevious(pv2.Manifest);
                Check("new version copies settings, not approval or ProductCode", prev.Silent == "/qn REBOOT=ReallySuppress" && prev.Id == "agent" && !prev.ApproveUnsigned && prev.ProductCode == null);

                PackageBuilder.Delete(pv2);
                Check("delete removes version and empty package folder", !Directory.Exists(Path.Combine(root, "agent")));

                var states = new List<SoftwareEntry>
                {
                    new() { Name = "Agent 0.9", InstalledVersion = "0.9" },
                    new() { Name = "Other", InstalledVersion = "5" },
                };
                Check("status outdated", PackageStatus.For(states, true, pv.Manifest) is { State: PackageState.Outdated, Version: "0.9" });
                Check("status missing", PackageStatus.For(new List<SoftwareEntry>(), true, pv.Manifest).State == PackageState.Missing);
                Check("status unknown without scan", PackageStatus.For(null, false, pv.Manifest).State == PackageState.Unknown);
                states.Add(new() { Name = "Agent 1.0", InstalledVersion = "1.0.0" });
                var two = PackageStatus.For(states, true, pv.Manifest);
                Check("status current + F-05 duplicate", two.State == PackageState.Current && two.Duplicate && two.Text.Contains("F-05"));
            }
            finally
            {
                PackageStore.Reload(PackageStore.Root);
                try { Directory.Delete(dir, true); } catch { /* temp */ }
            }
        });

        // --- "Installieren auf …" picker rules (M9-07) -------------------------
        Guard("PackageTargets", () =>
        {
            ServerInfo S(string n, ServerStatus st) => new() { Name = n, HostName = n.ToLowerInvariant() + ".demo.local", Status = st };
            ViewModels.PackageTargetRow R(ServerStatus st, PackageState state, int installs = 1) =>
                new(S("SRV-X", st), new PackageServerStatus(state, state == PackageState.Missing ? null : "1.0", state == PackageState.Missing ? 0 : installs, "-"), st is ServerStatus.WinRm or ServerStatus.RpcSmb);
            Check("outdated + reachable: preselected", R(ServerStatus.WinRm, PackageState.Outdated) is { Selectable: true, IsSelected: true });
            Check("missing: selectable, not preselected", R(ServerStatus.WinRm, PackageState.Missing) is { Selectable: true, IsSelected: false });
            var off = R(ServerStatus.Offline, PackageState.Outdated);
            off.IsSelected = true;
            Check("offline: never selectable", !off.Selectable && !off.IsSelected && off.CheckText.Contains("unreachable"));
            Check("two installations: blocked (F-05)", R(ServerStatus.WinRm, PackageState.Outdated, 2) is { Selectable: false } dup && dup.CheckText.Contains("F-05"));
            Check("not scanned: blocked", !R(ServerStatus.WinRm, PackageState.Unknown).Selectable);
            Check("PsExec way", R(ServerStatus.RpcSmb, PackageState.Missing).WayText == "PsExec");
        });

        // --- Installer inspector (M9-02) --------------------------------------
        Guard("InstallerInspector", () =>
        {
            byte[] B(string s) => Encoding.Latin1.GetBytes("MZ\0\0 stub " + s + " tail");
            Check("Inno detected", InstallerInspector.DetectType(B("Inno Setup Setup Data (6.2.0)")) == "inno");
            Check("NSIS detected", InstallerInspector.DetectType(B("Nullsoft.NSIS.exehead")) == "nsis");
            Check("WiX Burn detected", InstallerInspector.DetectType(B(".wixburn")) == "burn");
            Check("Burn wins over InstallShield text", InstallerInspector.DetectType(B("InstallShield .wixburn")) == "burn");
            Check("unknown = no suggestion", InstallerInspector.DetectType(B("plain")) == null && InstallerInspector.SuggestSilent(null) == null);
            Check("Inno silent", InstallerInspector.SuggestSilent("inno")!.Contains("/VERYSILENT"));
            Check("NSIS silent", InstallerInspector.SuggestSilent("nsis") == "/S");

            var dir = Path.Combine(Path.GetTempPath(), "ssm-msi-selftest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var msi = Path.Combine(dir, "fixture.msi");
                InstallerInspector.CreateFixtureMsi(msi, new Dictionary<string, string>
                {
                    ["ProductName"] = "Contoso Agent 4.2",
                    ["ProductVersion"] = "4.2.17",
                    ["Manufacturer"] = "Contoso",
                    ["ProductCode"] = "{11111111-2222-3333-4444-555555555555}",
                });
                var f = InstallerInspector.Inspect(msi);
                Check("MSI properties read via msi.dll", f.Error == null && f.Name == "Contoso Agent 4.2" && f.Version == "4.2.17" && f.Publisher == "Contoso"
                    && f.ProductCode == "{11111111-2222-3333-4444-555555555555}", f.Error ?? $"{f.Name} {f.Version}");
                Check("MSI silent default and detect regex", f.Silent == "/qn /norestart" && f.DetectMatch != null
                    && System.Text.RegularExpressions.Regex.IsMatch("Contoso Agent 4.3", f.DetectMatch));
                Check("unsigned fixture reported as unsigned", !f.Signed);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { /* temp */ }
            }
        });

        // --- M15-01: Windows update search (parsing, classes, preview filter, errors) ---
        Guard("Windows updates", () =>
        {
            const string sec = "0fa1201d-4330-4fa8-8ae9-b877473b6441", prod = "a105a108-7c9b-4518-bbbe-73f0fe30012b", drv = "ebfc1fc5-71a4-4f7b-9aca-3b9a503104a0";
            Check("class by ID, product category ignored, case-insensitive",
                  WindowsUpdateService.Classify(new[] { prod, sec.ToUpperInvariant() }) == "Security Update"
                  && WindowsUpdateService.Classify(new[] { prod }) == "Other");
            Check("preview: BrowseOnly or title", WindowsUpdateService.IsPreview("x", true)
                  && WindowsUpdateService.IsPreview("2026-10 Cumulative Update Preview for Windows", false)
                  && WindowsUpdateService.IsPreview("2026-10 Kumulatives Update Vorschau", false)
                  && !WindowsUpdateService.IsPreview("2026-11 Kumulatives Update (KB5044281)", false));
            var json = "{\"Source\":\"WSUS\",\"WsusServer\":\"http://wsus:8530\",\"Seconds\":12.5,\"Updates\":[" +
                       "{\"Kb\":\"KB2\",\"Title\":\"Tool\",\"Cats\":[\"b4832bd8-e735-4761-8daf-37f882276dab\"],\"Severity\":\"\",\"Size\":10,\"Released\":\"2026-11-01T00:00:00\",\"Reboot\":false,\"Id\":\"g2\",\"BrowseOnly\":false}," +
                       "{\"Kb\":\"KB1\",\"Title\":\"CU\",\"Cats\":[\"" + prod + "\",\"" + sec + "\"],\"Severity\":\"Critical\",\"Size\":600,\"Released\":\"2026-11-10T00:00:00\",\"Reboot\":true,\"Id\":\"g1\",\"BrowseOnly\":false}," +
                       "{\"Kb\":\"KB3\",\"Title\":\"CU Preview\",\"Cats\":[\"" + sec + "\"],\"Severity\":\"\",\"Size\":600,\"Released\":null,\"Reboot\":true,\"Id\":\"g3\",\"BrowseOnly\":true}," +
                       "{\"Kb\":\"\",\"Title\":\"Driver\",\"Cats\":[\"" + drv + "\"],\"Severity\":\"\",\"Size\":1,\"Released\":null,\"Reboot\":false,\"Id\":\"g4\",\"BrowseOnly\":false}]}";
            var snap = WindowsUpdateService.Build(json, "WinRM", new DateTime(2026, 11, 27));
            Check("preview and driver dropped, security first", snap.Updates.Count == 2 && snap.Updates[0].Kb == "KB1" && snap.Updates[0].IsSecurity
                  && snap.Updates[0].RebootRequired && snap.Updates[0].UpdateId == "g1" && snap.Updates[1].Classification == "Tool" && snap.Updates[1].Severity == null);
            Check("source and counts", snap.Source == "WSUS" && snap.WsusServer == "http://wsus:8530" && snap.SecurityCount == 1 && snap.CriticalCount == 1 && snap.RebootLikely
                  && snap.Error == null);
            Check("summary", WindowsUpdateService.Summary(snap) == "2 missing · 1 security (1 critical) · WSUS");
            var err = WindowsUpdateService.Build("{\"Source\":\"WSUS\",\"Error\":\"x\",\"HResult\":\"0x8024402C\",\"Updates\":[]}", "WinRM", DateTime.Now);
            Check("WSUS unreachable hint", err.Error != null && err.Error.StartsWith("update server not reachable") && err.Error.Contains("0x8024402C") && err.Updates.Count == 0);
            Check("access denied hint", WindowsUpdateService.ErrorText("0x80070005", "Zugriff verweigert").StartsWith("access denied – admin rights"));
            Check("unknown code keeps code and message", WindowsUpdateService.ErrorText("0x80240FFF", "boom") == "search failed (0x80240FFF): boom");
            var secPreview = WindowsUpdateService.Build("{\"Updates\":[{\"Kb\":\"KB9\",\"Title\":\"Security Update for Preview Tools\",\"Cats\":[\"" + sec + "\"],\"BrowseOnly\":false}]}", "WinRM", DateTime.Now);
            Check("title rule never drops a security update (self-review)", secPreview.Updates.Count == 1);
            Check("WUA result 3 = warning, 4 = error (self-review)",
                  WindowsUpdateService.Build("{\"ResultCode\":3,\"Updates\":[]}", "WinRM", DateTime.Now) is { Error: null, Warning: not null }
                  && WindowsUpdateService.Build("{\"ResultCode\":4,\"Updates\":[]}", "WinRM", DateTime.Now).Error != null);
            Check("failed search after a clean one keeps 'no missing'",
                  WindowsUpdateService.Summary(new UpdateSnapshot { Error = "e", DataFrom = new DateTime(2026, 11, 26, 8, 0, 0) }).StartsWith("no missing updates"));
            Check("empty search summary", WindowsUpdateService.Summary(new UpdateSnapshot { Source = "Microsoft Update" }) == "no missing updates · Microsoft Update");
            Check("error with old data says so", WindowsUpdateService.Summary(new UpdateSnapshot { Error = "e", Updates = snap.Updates, DataFrom = new DateTime(2026, 11, 26, 8, 0, 0) })
                  .Contains("last search failed, data from 11-26 08:00"));
        });

        // --- M15-02: Windows updates tab, filter chips, KPI ---
        Guard("Windows updates tab", () =>
        {
            MissingUpdate U(string cls, bool sec, string? sev = null, long size = 0) => new() { Classification = cls, IsSecurity = sec, Severity = sev, SizeBytes = size };
            var snap = new UpdateSnapshot { Updates = new() { U("Update", false), U("Sicherheitsupdate", true, "Critical"), U("Definitionsupdate", false), U("Sicherheitsupdate", true), U("Update", false) } };
            var chips = WindowsUpdateService.ClassFilters(snap);
            Check("chips: All first, security next, then by count",
                  string.Join("|", chips.Select(c => c.Label)) == "All 5|Security 2|Update 2|Definition 1" && chips[0].Key == "");
            Check("no chips without updates", WindowsUpdateService.ClassFilters(new UpdateSnapshot()).Count == 0 && WindowsUpdateService.ClassFilters(null).Count == 0);
            Check("filter by class, unknown or empty = all",
                  WindowsUpdateService.Filter(snap, "Security").Count == 2 && WindowsUpdateService.Filter(snap, "Driver").Count == 5
                  && WindowsUpdateService.Filter(snap, "").Count == 5 && WindowsUpdateService.Filter(null, "x").Count == 0);
            Check("size text 'up to'", WindowsUpdateService.SizeText(612L * 1024 * 1024) == "up to 612 MB"
                  && WindowsUpdateService.SizeText(1536L * 1024 * 1024) == "up to 1.5 GB" && WindowsUpdateService.SizeText(0) == ""
                  && WindowsUpdateService.SizeText(1000) == "up to 1 MB");
            Check("severity text", WindowsUpdateService.SeverityText("Critical") == "critical" && WindowsUpdateService.SeverityText("Important") == "important"
                  && WindowsUpdateService.SeverityText(null) == "");
            var kpi = WindowsUpdateService.Kpi(new UpdateSnapshot?[] { snap, null, new UpdateSnapshot(), new UpdateSnapshot { Updates = new() { U("Sicherheitsupdate", true) } } });
            Check("KPI: security sum, devices with security, searched", kpi == (3, 2, 3));
            // review M15-02: a failed first search is unknown, not "0 missing"; retained data keeps its own time
            var failedFirst = new UpdateSnapshot { Error = "WSUS nicht erreichbar", Collected = new DateTime(2026, 11, 27, 9, 0, 0) };
            Check("failed first search: no data, not counted", !failedFirst.HasData && WindowsUpdateService.Kpi(new UpdateSnapshot?[] { failedFirst }) == (0, 0, 0)
                  && failedFirst.HeaderText.Contains("no data") && failedFirst.HeaderText.Contains("last attempt 11-27 09:00 failed"));
            var kept = new UpdateSnapshot { Error = "e", Collected = new DateTime(2026, 11, 27, 9, 0, 0), DataFrom = new DateTime(2026, 11, 20, 8, 0, 0) };
            Check("retained empty result still has data, own time", kept.HasData && kept.DataTime == new DateTime(2026, 11, 20, 8, 0, 0)
                  && kept.HeaderText.Contains("as of 11-20 08:00") && WindowsUpdateService.Kpi(new UpdateSnapshot?[] { kept }).Searched == 1);
            Check("reboot wording 'possible'", new MissingUpdate { RebootRequired = true }.RebootText == "restart possible");
            var html = new System.Text.StringBuilder();
            ReportService.UpdateSection(html, new ServerInfo { Name = "R", HostName = "r", WindowsUpdates = new UpdateSnapshot
            {
                Collected = new DateTime(2026, 11, 27, 9, 0, 0),
                Updates = new() { new MissingUpdate { Kb = "KB1", Title = "<Sec & Co>", IsSecurity = true, Severity = "Critical" }, new MissingUpdate { Kb = "KB2", Title = "Def" } },
            }});
            var h = html.ToString();
            Check("report: per-server section lists security updates only, encoded, with date",
                  h.Contains("KB1") && h.Contains("&lt;Sec &amp; Co&gt;") && !h.Contains("KB2") && h.Contains("as of 2026-11-27 09:00") && h.Contains("pill err"));
            // re-review: the section must be in the generated report, with the attempt time of a failed first search
            var full = ReportService.Build(new[] { new ServerInfo { Name = "F", HostName = "f", WindowsUpdates = failedFirst } }, "demo", false);
            Check("report: section in the generated HTML, failed attempt time, no '0' for unknown",
                  full.Contains("<h3>Windows Updates</h3>") && full.Contains("attempt 2026-11-27 09:00 failed")
                  && full.Contains("<td>–</td>") && !full.Contains("<span class=\"pill err\">0</span>"));
            var srv = new ServerInfo { Name = "S", HostName = "s", WindowsUpdates = snap };
            Check("server: tab header, alert tag", srv.UpdatesTabHeader == "Windows Updates 5" && srv.MissingSecurity == 2 && srv.AlertsText.Contains("Sec. 2")
                  && new ServerInfo { Name = "T", HostName = "t" }.UpdatesTabHeader == "Windows Updates");
        });

        // --- M15-03: install Windows updates (script, parsing, pre-check, targets, result rows) ---
        Guard("Windows update install", () =>
        {
            const string a = "0d4bdbb7-3c4e-4d59-9a3b-6f1b2a6e7c11", b = "8f2a1c3e-5b6d-4e7f-8a9b-0c1d2e3f4a5b", c = "11111111-2222-3333-4444-555555555555";
            Check("update id: GUID only", UpdateInstallService.IsValidUpdateId(a) && !UpdateInstallService.IsValidUpdateId(null)
                  && !UpdateInstallService.IsValidUpdateId("x' ; Remove-Item C:\\ ; '") && !UpdateInstallService.IsValidUpdateId("{" + a + "}")
                  && !UpdateInstallService.IsValidUpdateId(a + "'")
                  && !UpdateInstallService.IsValidUpdateId("0x000001-2222-3333-4444-555555555555")   // .NET accepts it, WUA never (review M15-03)
                  && UpdateInstallService.Canonical(a.ToUpperInvariant()) == a);
            var script = UpdateInstallService.BuildTaskScript(new[] { a, b.ToUpperInvariant() });
            Check("task script: ids quoted, lower case, no reboot, no EULA accept",
                  script.Contains($"$ids = @('{a}', '{b}')") && !script.Contains("Restart-Computer", StringComparison.OrdinalIgnoreCase)
                  && !script.Contains("AcceptEula", StringComparison.OrdinalIgnoreCase) && script.Contains("EulaAccepted"));
            Check("task script: scan rules (no hidden updates), incomplete search installs nothing",
                  script.Contains("IsInstalled=0 and IsHidden=0 and Type='Software'") && script.Contains("[int]$sr.ResultCode -ne 2"));
            bool Throws(Action f) { try { f(); return false; } catch (ArgumentException) { return true; } }
            Check("task script: bad id or empty list refused", Throws(() => UpdateInstallService.BuildTaskScript(new[] { a, "1' + '" }))
                  && Throws(() => UpdateInstallService.BuildTaskScript(Array.Empty<string>())));
            Check("wrapper: SYSTEM task, no time limit, no reboot", UpdateInstallService.Wrapper.Contains("NT AUTHORITY\\SYSTEM")
                  && UpdateInstallService.Wrapper.Contains("-ExecutionTimeLimit ([TimeSpan]::Zero)")
                  && !UpdateInstallService.Wrapper.Contains("Restart-Computer", StringComparison.OrdinalIgnoreCase));
            Check("wrapper: one run per server (global mutex), safe staging folder (review M15-03)",
                  UpdateInstallService.Wrapper.Contains("Global\\ServerSoftwareManager-WU") && UpdateInstallService.Wrapper.Contains("$mtx.WaitOne(0)")
                  && UpdateInstallService.Wrapper.Contains("SetAccessRuleProtection($true, $false)") && UpdateInstallService.Wrapper.Contains("ReparsePoint")
                  && !UpdateInstallService.Wrapper.Contains("Temp\\SSM") && UpdateInstallService.Wrapper.Contains("$ErrorActionPreference = 'Stop'"));

            var srv = new ServerInfo { Name = "S1", HostName = "s1" };
            MissingUpdate U(string id, string kb, bool sec = true) => new() { UpdateId = id, Kb = kb, Title = kb + " title", IsSecurity = sec, SizeBytes = 100L << 20 };
            var job = new UpdateInstallJob(srv, new[] { U(a, "KB1"), U(b, "KB2"), U(c, "KB3", false) });
            var r = UpdateInstallService.Parse(
                $"{{\"Items\":[{{\"Id\":\"{a}\",\"Phase\":\"install\",\"Code\":2,\"Reboot\":true}},{{\"Id\":\"{b.ToUpperInvariant()}\",\"Phase\":\"download\",\"Code\":4,\"HResult\":\"0x80246007\"}}],\"Reboot\":true,\"Seconds\":12}}",
                job, null);
            Check("parse: installed with reboot, download error, silent = not run (never installed)",
                  r.Items.Count == 3 && r.Items[0].Outcome == UpdateOutcome.InstalledReboot && r.Items[1].Outcome == UpdateOutcome.Failed
                  && r.Items[1].Detail!.Contains("0x80246007") && r.Items[2].Outcome == UpdateOutcome.NotRun && r.InstalledCount == 1 && r.RebootRequired);
            var e = UpdateInstallService.Parse($"{{\"Items\":[{{\"Id\":\"{a}\",\"Phase\":\"eula\"}},{{\"Id\":\"{b}\",\"Phase\":\"notfound\"}},{{\"Id\":\"{c}\",\"Phase\":\"install\",\"Code\":5}}]}}", job, null);
            Check("parse: EULA, no longer offered, aborted", e.Items[0].Outcome == UpdateOutcome.Eula && e.Items[1].Outcome == UpdateOutcome.NotOffered
                  && e.Items[2].Outcome == UpdateOutcome.Failed && e.InstalledCount == 0);
            var t = UpdateInstallService.Parse(null, job, "WinRM: Zugriff verweigert");
            Check("parse: transport error fails every update", t.Error != null && t.Items.All(i => i.Outcome == UpdateOutcome.Failed && i.Detail!.Contains("Zugriff")));
            var w = UpdateInstallService.Parse("{\"Error\":\"COM\",\"HResult\":\"0x80070005\"}", job, null);
            Check("parse: server-side error with hint", w.Error!.Contains("access denied") && w.Items.All(i => i.Outcome == UpdateOutcome.Failed));
            Check("parse: unreadable JSON is an error, not success", UpdateInstallService.Parse("{nope", job, null) is { Error: not null, InstalledCount: 0 });
            var p3 = UpdateInstallService.Parse($"{{\"Items\":[{{\"Id\":\"{a}\",\"Phase\":\"install\",\"Code\":3,\"HResult\":\"0x80240022\",\"Reboot\":true}}]}}", job, null);
            Check("parse: succeeded with errors = open, not installed (review M15-03)", p3.Items[0].Outcome == UpdateOutcome.Unknown
                  && p3.Items[0].Detail!.Contains("0x80240022") && p3.InstalledCount == 0);
            string Env(object o) => System.Text.Json.JsonSerializer.Serialize(o);
            var to = UpdateInstallService.ParseEnvelope(Env(new { Timeout = true, Run = "abc", Error = "Zeitlimit (120 Minuten)", Earlier = Array.Empty<object>() }), job);
            Check("envelope: timeout = open for every update, never failed or installed", to.Items.All(i => i.Outcome == UpdateOutcome.Unknown) && to.Error!.Contains("abc"));
            var ok = UpdateInstallService.ParseEnvelope(Env(new
            {
                ResultJson = $"{{\"Items\":[{{\"Id\":\"{a}\",\"Phase\":\"install\",\"Code\":2}}]}}",
                Earlier = new[] { new { Run = "old1", Json = $"{{\"Items\":[{{\"Id\":\"{b}\",\"Kb\":\"KB9\",\"Phase\":\"install\",\"Code\":2,\"Reboot\":true}}]}}" } },
            }), job);
            Check("envelope: result plus late result of an older run", ok.Items[0].Outcome == UpdateOutcome.Installed && ok.Late.Count == 1
                  && ok.Late[0] == new LateResult("old1", "KB9 installed (restart needed)") && !ok.Pending);
            Check("envelope: timeout is pending", to.Pending && to.RunId == "abc");
            var st = UpdateInstallService.ParseEnvelope(Env(new { Error = "RPC-Server nicht verfügbar", Started = true, Run = "r2" }), job);
            Check("envelope: error after the start = open, pending, run ID kept (re-review M15-03)",
                  st.Pending && st.RunId == "r2" && st.Items.All(i => i.Outcome == UpdateOutcome.Unknown));
            var mixed = UpdateInstallService.ParseEnvelope("{\"ResultJson\":\"{\\\"Items\\\":[]}\",\"Run\":\"cur\",\"Earlier\":[null,{\"Run\":\"cur\",\"Json\":\"{}\"},{\"Run\":\"o2\",\"Json\":\"{nope\"}]}", job);
            Check("envelope: broken or own late entries never spoil the result", mixed.Error == null && mixed.Late.Count == 1
                  && mixed.Late[0] == new LateResult("o2", "result not readable"));
            Check("envelope: task ended without result = open, not seen as final (self-review M15-03)",
                  UpdateInstallService.ParseEnvelope(Env(new { Error = "Geplante Aufgabe ohne Ergebnis beendet", Started = true, Run = "r3" }), job) is { Pending: true } idle
                  && idle.Items.All(i => i.Outcome == UpdateOutcome.Unknown) && UpdateInstallService.Wrapper.Contains("@{ Error = $why; Started = $true; Run = $g"));
            Check("parse: null item ignored", UpdateInstallService.Parse($"{{\"Items\":[null,{{\"Id\":\"{a}\",\"Phase\":\"install\",\"Code\":2}}]}}", job, null).InstalledCount == 1);
            Check("late summary keeps run error and reboot flag", UpdateInstallService.LateSummary(
                    $"{{\"Items\":[{{\"Id\":\"{a}\",\"Kb\":\"KB1\",\"Phase\":\"install\",\"Code\":2}}],\"Error\":\"COM weg\",\"Reboot\":true}}")
                  == "KB1 installed; COM weg; restart needed");
            Check("wrapper: own files only, no recursive delete, confirmed scheduler state only",
                  UpdateInstallService.Wrapper.Contains("'^wu-[0-9a-f]{32}\\.(ps1|json|json\\.tmp)$'") && !UpdateInstallService.Wrapper.Contains("-Recurse")
                  && UpdateInstallService.Wrapper.Contains("if (-not $known) { continue }") && UpdateInstallService.Wrapper.Contains("GetOwner("));
            Check("envelope: busy server = error, nothing installed",
                  UpdateInstallService.ParseEnvelope(Env(new { Error = "läuft bereits" }), job) is { InstalledCount: 0, Error: not null } busy && busy.Items.All(i => i.Outcome == UpdateOutcome.Failed));
            Check("envelope: unreadable", UpdateInstallService.ParseEnvelope("x", job) is { InstalledCount: 0, Error: not null });
            Check("hr text: hint and code, unknown keeps code", UpdateInstallService.HrText("0x80240016", null, "installation failed") == "installation failed: another installation is running (0x80240016)"
                  && UpdateInstallService.HrText("0x87654321", "boom", "X") == "X (0x87654321): boom");

            var opt = new PreInstallOptions { MinFreeBytes = 2L << 30 };
            PreInstallFacts F(long freeGb, bool reboot) => new() { FreeBytes = freeGb << 30, RebootPending = reboot, RebootReason = reboot ? "Windows Update" : null, Processes = new() };
            Check("precheck: ok", UpdateInstallService.Precheck(F(50, false), 600L << 20, opt) is (true, false, null));
            Check("precheck: pending reboot only = tick can include", UpdateInstallService.Precheck(F(50, true), 600L << 20, opt) is (false, true, var r1) && r1!.Contains("restart"));
            Check("precheck: low disk never included, also with reboot", UpdateInstallService.Precheck(F(2, true), 600L << 20, opt) is (false, false, var r2) && r2!.Contains("space"));
            Check("precheck: no facts = skip", UpdateInstallService.Precheck(new PreInstallFacts { Error = "x" }, 1, opt) is (false, false, _));

            Check("targets: client never, unknown OS never, WinRM server ok, RPC only skipped",
                  UpdateInstallService.TargetSkipReason(new ServerInfo { Name = "C", HostName = "c", OperatingSystem = "Windows 11 Pro", Status = ServerStatus.WinRm }, false, true)!.Contains("Client")
                  && UpdateInstallService.TargetSkipReason(new ServerInfo { Name = "U", HostName = "u", Status = ServerStatus.WinRm }, false, true)!.Contains("unknown")
                  && UpdateInstallService.TargetSkipReason(new ServerInfo { Name = "W", HostName = "w", OperatingSystem = "Windows Server 2022 Standard", Status = ServerStatus.WinRm }, false, false) == null
                  && UpdateInstallService.TargetSkipReason(new ServerInfo { Name = "R", HostName = "r", OperatingSystem = "Windows Server 2019 Standard", Status = ServerStatus.RpcSmb }, false, true)!.Contains("WinRM"));
            var lines = UpdateInstallService.ResultLines(new[] { r });
            Check("result rows: one per server and outcome", lines.Count == 3 && lines.Any(l => l.Tone == DialogTone.Warn && l.Item == "S1 · KB1")
                  && lines.Any(l => l.Tone == DialogTone.Error && l.Item == "S1 · KB2"));
            Check("result rows: open result is a warning", UpdateInstallService.ResultLines(new[] { to }).All(l => l.Tone == DialogTone.Warn && l.Reason.StartsWith("Result open")));
            var m = U(a, "KB1");
            Check("selection: security preselected, toggles, not stored", m.Selected && !U(c, "KB3", false).Selected
                  && (m.Selected = false) == false && !m.Selected && !System.Text.Json.JsonSerializer.Serialize(m).Contains("Selected"));
            Check("total size", UpdateInstallService.TotalSize(job.Updates) == 300L << 20);
        });

        // --- M7-01: command-line mode ---
        Guard("Command-line mode", () =>
        {
            var all = CliOptions.Parse(new[] { "--ad", "--scan", "--check", "--report", "--download" });
            Check("cli: all flags", all is { Error: null, Ad: true, Scan: true, Check: true, Report: true, Download: true });
            Check("cli: case-insensitive, subset", CliOptions.Parse(new[] { "--SCAN", "--report" }) is { Error: null, Ad: false, Scan: true, Report: true, Download: false });
            var unk = CliOptions.Parse(new[] { "--scan", "--password=Geheim123" }).Error;
            Check("cli: unknown flag refused, value never echoed (review M7-01)", unk?.Contains("Parameter 2") == true && !unk.Contains("Geheim123"));
            Check("cli: no install, uninstall or reboot flag exists", !CliOptions.Flags.Any(f => f.Contains("install") || f.Contains("reboot") || f.Contains("restart")));
            Check("cli: duplicate and empty refused", CliOptions.Parse(new[] { "--ad", "--ad" }).Error != null && CliOptions.Parse(Array.Empty<string>()).Error != null);
            Check("cli: detection", CliOptions.IsCli(new[] { "--report" }) && !CliOptions.IsCli(new[] { "--self-test" }) && !CliOptions.IsCli(Array.Empty<string>()));
            Check("cli: exit codes", CliOptions.ExitCode(0) == 0 && CliOptions.ExitCode(3) == 1 && CliOptions.ExitNotRun == 2);
            Check("cli: text", all.ToString() == "--ad --scan --check --report --download");
        });

        // --- M9-11: maintenance window planning ---
        Guard("Maintenance window plan", () =>
        {
            Check("window id: 12 hex only", MaintenanceWindowStore.IsValidId("0123456789ab") && !MaintenanceWindowStore.IsValidId("0123456789AB")
                  && !MaintenanceWindowStore.IsValidId("..\\x\\123456") && !MaintenanceWindowStore.IsValidId(null) && MaintenanceWindowStore.IsValidId(MaintenanceWindowStore.NewId()));
            var now = new DateTime(2026, 11, 27, 12, 0, 0);
            Check("plan: ok", MaintenanceWindowStore.PlanError(now.AddHours(10), now.AddHours(14), 1, now) == null);
            Check("plan: start too soon / past", MaintenanceWindowStore.PlanError(now.AddMinutes(3), now.AddHours(2), 1, now) != null
                  && MaintenanceWindowStore.PlanError(now.AddHours(-1), now.AddHours(2), 1, now) != null);
            Check("plan: end before start, longer than 24 h, nothing chosen", MaintenanceWindowStore.PlanError(now.AddHours(10), now.AddHours(9), 1, now) != null
                  && MaintenanceWindowStore.PlanError(now.AddHours(10), now.AddHours(35), 1, now) != null
                  && MaintenanceWindowStore.PlanError(now.AddHours(10), now.AddHours(12), 0, now) != null);
            Check("time parse", Views.PlanWindowDialog.ParseTime("22:00") == new TimeSpan(22, 0, 0) && Views.PlanWindowDialog.ParseTime("7:05") == new TimeSpan(7, 5, 0)
                  && Views.PlanWindowDialog.ParseTime("25:00") == null && Views.PlanWindowDialog.ParseTime("abc") == null);
            var st = new DateTime(2026, 12, 6, 22, 0, 0);
            Check("end earlier than start = next day", Views.PlanWindowDialog.EndFor(st, new TimeSpan(2, 0, 0)) == new DateTime(2026, 12, 7, 2, 0, 0)
                  && Views.PlanWindowDialog.EndFor(st, new TimeSpan(23, 30, 0)) == new DateTime(2026, 12, 6, 23, 30, 0));
            var w = new MaintenanceWindow { Id = "0123456789ab", Start = st, LatestEnd = st.AddHours(4), Account = "DOM\\svc" };
            var reg = WindowTaskService.RegisterScript(@"C:\Tools\SSM it's\ServerSoftwareManager.exe", w);
            Check("task: runs --window id, one-time, no time limit, no late start", reg.Contains("'--window 0123456789ab'") && reg.Contains("-Once")
                  && reg.Contains("-ExecutionTimeLimit ([TimeSpan]::Zero)") && reg.Contains("StartWhenAvailable = $false") && reg.Contains("'2026-12-06T22:00:00'"));
            Check("task: path quoted, password only from the in-memory credential", reg.Contains(@"'C:\Tools\SSM it''s\ServerSoftwareManager.exe'")
                  && reg.Contains("$__cred.GetNetworkCredential().Password") && !reg.Contains("-Password '"));
            static bool Throws(Action f) { try { f(); return false; } catch (ArgumentException) { return true; } }
            Check("task: invalid id refused", Throws(() => WindowTaskService.RegisterScript("x.exe", new MaintenanceWindow { Id = "x'; calc" })));
            Check("cli: --window id", CliOptions.Parse(new[] { "--window", "0123456789ab" }) is { Error: null, WindowId: "0123456789ab", Ad: false }
                  && CliOptions.Parse(new[] { "--window", "0123456789ab", "--scan" }).Error != null && CliOptions.Parse(new[] { "--window", "bad" }).Error != null);
            Check("missed window", MaintenanceWindowStore.IsMissed(w, st.AddHours(5)) && !MaintenanceWindowStore.IsMissed(w, st.AddHours(1)));

            // M9-12: run admission, frozen-item lookup, per-server lock
            w.Items.Add(new WindowItem { Host = "SRV-A.demo.local", Server = "SRV-A", AppId = "7zip", To = "24.09", Sha256 = "AB" });
            Check("run: in the window ok", MaintenanceWindowStore.RunRefusal(w, st.AddMinutes(1)) == null && MaintenanceWindowStore.RunRefusal(w, st.AddMinutes(-4)) == null);
            Check("run: too early, after latest end refused", MaintenanceWindowStore.RunRefusal(w, st.AddMinutes(-30)) != null
                  && MaintenanceWindowStore.RunRefusal(w, st.AddHours(4).AddMinutes(1)) != null);
            var ran = new MaintenanceWindow { Id = w.Id, Start = st, LatestEnd = st.AddHours(4), Items = w.Items, Status = WindowStatus.Done, RunStarted = st };
            var running = new MaintenanceWindow { Id = w.Id, Start = st, LatestEnd = st.AddHours(4), Items = w.Items, RunStarted = st };
            Check("run: never twice", MaintenanceWindowStore.RunRefusal(ran, st.AddMinutes(1)) != null && MaintenanceWindowStore.RunRefusal(running, st.AddMinutes(1)) != null);
            var item = w.Items[0];
            item.ItemId = "a1b2c3d4"; item.RepoKey = "24.09|x64"; item.Architecture = "x64";
            var srvA = new ServerInfo { Name = "SRV-A", HostName = "srv-a.demo.local" };
            SoftwareEntry Row(string to, string? arch = "x64") => new() { Name = "7-Zip", AppId = "7zip", LatestVersion = to, Architecture = arch };
            Check("run: frozen item matches host, app, repo key, target and architecture only (review M9-12)",
                  ViewModels.WindowRunContext.Matches(item, srvA, Row("24.09"), "24.09|x64")
                  && !ViewModels.WindowRunContext.Matches(item, srvA, Row("25.01"), "25.01|x64")
                  && !ViewModels.WindowRunContext.Matches(item, srvA, Row("24.09", "x86"), "24.09|x86")
                  && !ViewModels.WindowRunContext.Matches(item, srvA, Row("24.09"), "24.09")
                  && !ViewModels.WindowRunContext.Matches(item, new ServerInfo { Name = "SRV-A", HostName = "srv-a.other.local" }, Row("24.09"), "24.09|x64"));

            // Approval evidence: plan digest in the audit, one-time start, run-as account (review M9-11/12)
            w.Account = "DOM\\svc";
            w.PlanDigest = MaintenanceWindowStore.Digest(w);
            var okPlan = new List<AuditEntry> { new() { Action = "window-planned", Result = "bestätigt", Detail = $"Plan {w.PlanDigest} · …" } };
            var none = new List<AuditEntry>();
            Check("approval: digest in the audit, not started, right account", ViewModels.MainViewModel.ApprovalRefusal(w, okPlan, none, "dom\\SVC") == null);
            Check("approval: no audit entry refused", ViewModels.MainViewModel.ApprovalRefusal(w, none, none, "DOM\\svc") != null);
            Check("approval: already started refused", ViewModels.MainViewModel.ApprovalRefusal(w, okPlan, okPlan, "DOM\\svc") != null);
            Check("approval: other account refused", ViewModels.MainViewModel.ApprovalRefusal(w, okPlan, none, "DOM\\other") != null);
            Check("approval: deleted window stays revoked (re-review)", ViewModels.MainViewModel.ApprovalRefusal(w, okPlan, none, "DOM\\svc",
                  new List<AuditEntry> { new() { Action = "window-deleted", Result = "deleted" } })?.Contains("deleted") == true);
            Check("run: other installed (source) version does not match", !ViewModels.WindowRunContext.Matches(
                  new WindowItem { Host = "srv-a.demo.local", AppId = "7zip", From = "24.08", To = "24.09", RepoKey = "24.09|x64", Architecture = "x64" },
                  srvA, new SoftwareEntry { Name = "7-Zip", AppId = "7zip", InstalledVersion = "23.01", LatestVersion = "24.09", Architecture = "x64" }, "24.09|x64"));
            var two = new MaintenanceWindow { Id = "0123456789ab", Start = st, LatestEnd = st.AddHours(2), Account = "DOM\\svc",
                Items = { new WindowItem { ItemId = "a", Host = "h", AppId = "x", To = "1" }, new WindowItem { ItemId = "b", Host = "h", AppId = "y|z", To = "2" } } };
            var dOrder = MaintenanceWindowStore.Digest(two);
            two.Items.Reverse();
            Check("digest: item order counts (re-review)", MaintenanceWindowStore.Digest(two) != dOrder);
            Check("invocation hash: other silent arguments or unsigned approval differ",
                  MaintenanceWindowStore.InvocationSha("/S", false) != MaintenanceWindowStore.InvocationSha("/S /D=x", false)
                  && MaintenanceWindowStore.InvocationSha("/S", false) != MaintenanceWindowStore.InvocationSha("/S", true));
            var oldTo = item.To;
            item.To = "99.0";
            Check("approval: edited plan file refused (digest)", ViewModels.MainViewModel.ApprovalRefusal(w, okPlan, none, "DOM\\svc")?.Contains("changed") == true);
            item.To = oldTo;
            var d1 = MaintenanceWindowStore.Digest(w);
            w.LatestEnd = w.LatestEnd.AddMinutes(1);
            Check("digest covers times", MaintenanceWindowStore.Digest(w) != d1);
            w.LatestEnd = w.LatestEnd.AddMinutes(-1);
            Check("account format DOMAIN\\user only", Views.PlanWindowDialog.IsAccount("DOM\\svc") && !Views.PlanWindowDialog.IsAccount("svc@dom.local")
                  && !Views.PlanWindowDialog.IsAccount("svc") && !Views.PlanWindowDialog.IsAccount("DOM\\a b") && !Views.PlanWindowDialog.IsAccount("DOM\\x'y"));
            var reg2 = WindowTaskService.RegisterScript("x.exe", w);
            Check("task: registers only with the dialog's account", reg2.Contains("$__cred.UserName -ne 'DOM\\svc'") && reg2.Contains("throw"));
            Check("task: unregister does not treat a lookup error as missing", WindowTaskService.UnregisterScript(w).Contains("Get-ScheduledTask -ErrorAction Stop"));

            // M15-05: Windows updates and the ticked reboot are part of the approved plan (ADR 0006)
            var dBase = MaintenanceWindowStore.Digest(w);
            w.Updates.Add(new WindowUpdate { ItemId = "u1u2u3u4", Host = "srv-a.demo.local", Server = "SRV-A", UpdateId = "0d4bdbb7-3c4e-4d59-9a3b-6f1b2a6e7c11", Kb = "KB5044281" });
            var dUpd = MaintenanceWindowStore.Digest(w);
            w.RebootHosts.Add("SRV-A.demo.local");
            var dReb = MaintenanceWindowStore.Digest(w);
            Check("digest covers Windows updates and the reboot tick", dBase != dUpd && dUpd != dReb);
            Check("run: plan with valid update IDs admitted", MaintenanceWindowStore.RunRefusal(w, st.AddMinutes(1)) == null);
            w.Updates[0].UpdateId = "x' ; calc";
            Check("run: invalid update ID in the plan refused", MaintenanceWindowStore.RunRefusal(w, st.AddMinutes(1)) != null);
            w.Updates.Clear(); w.RebootHosts.Clear();
            var onlyUpd = new MaintenanceWindow { Id = "0123456789ab", Start = st, LatestEnd = st.AddHours(4),
                Updates = { new WindowUpdate { ItemId = "u9", Host = "h", UpdateId = "0d4bdbb7-3c4e-4d59-9a3b-6f1b2a6e7c11" } } };
            Check("run: a window with only Windows updates is admitted", MaintenanceWindowStore.RunRefusal(onlyUpd, st.AddMinutes(1)) == null);
            var row = new Views.PlanServerRow { Server = "S", Host = "s", Items = new(), Updates = onlyUpd.Updates };
            Check("plan row: updates only can be selected, reboot off by default", row.CanSelect && row.HasUpdates && !row.Reboot);
            Check("lock: file name safe", ServerLock.FileName("SRV-A.demo.local") == "srv-a.demo.local.lock" && ServerLock.FileName(@"..\x:y") == ".._x_y.lock");
            var host = "selftest-" + Guid.NewGuid().ToString("N")[..8];
            using (var l1 = ServerLock.TryAcquire(host))
            {
                Check("lock: second holder refused while the first holds it", l1 != null && ServerLock.TryAcquire(host) == null);
            }
            using (var l2 = ServerLock.TryAcquire(host)) Check("lock: free again after release", l2 != null);
            // A window run holds the server; its own steps pass, nobody else gets it (final review)
            using (var other = ServerLock.TryAcquire(host))
                Check("lock: a window cannot hold a server someone else holds", other != null && ServerLock.Hold(host) == null);
            using (var run = ServerLock.Hold(host))
            {
                using var inner = ServerLock.TryAcquire(host);
                Check("lock: held by the window run, its own steps pass", run != null && inner != null && ServerLock.Hold(host) == null);
            }
            using (var after = ServerLock.TryAcquire(host))
            {
                using var nested = ServerLock.TryAcquire(host);
                Check("lock: after the run the server is free and exclusive again", after != null && nested == null);
            }
        });

        // --- M15-04: reboot one server ---
        Guard("Server reboot", () =>
        {
            ServerInfo S(string os, ServerStatus st, string host = "srv-r.demo.local") => new() { Name = "SRV-R", HostName = host, OperatingSystem = os, Status = st };
            var ok = S("Windows Server 2022 Standard", ServerStatus.WinRm);
            Check("target: WinRM server allowed", RebootService.TargetRefusal(ok, false) == null);
            Check("target: already rebooting refused", RebootService.TargetRefusal(ok, true) != null);
            Check("target: client refused", RebootService.TargetRefusal(S("Windows 11 Pro", ServerStatus.WinRm), false)?.Contains("Client") == true);
            Check("target: unknown OS refused", RebootService.TargetRefusal(S("", ServerStatus.WinRm), false) != null);
            Check("target: own PC refused", RebootService.TargetRefusal(S("Windows Server 2022 Standard", ServerStatus.WinRm, "localhost"), false)?.Contains("this PC") == true);
            Check("target: registry-only refused", RebootService.TargetRefusal(S("Windows Server 2022 Standard", ServerStatus.RpcSmb), false)?.Contains("WinRM") == true);

            RebootCheck Free() => new() { WuBusy = false, MsiBusy = false, ProductType = 3, Name = "SRV-R" };
            const string admin = "ADMIN-PC";
            string? Busy(Action<RebootCheck> change) { var c = Free(); change(c); return RebootService.BusyReason(c, admin); }
            Check("busy: free server", RebootService.BusyReason(Free(), admin) == null && Busy(c => c.ProductType = 2) == null);
            Check("busy: update install", Busy(c => c.WuBusy = true) != null);
            Check("busy: msi", Busy(c => c.MsiBusy = true) != null);
            Check("busy: unknown refuses", Busy(c => c.WuBusy = null) != null && Busy(c => c.MsiBusy = null) != null);
            Check("busy: error refuses", Busy(c => c.Error = "x") != null);
            Check("identity: workstation refused (review M15-04)", Busy(c => c.ProductType = 1)?.Contains("client") == true);
            Check("identity: unknown type refused", Busy(c => c.ProductType = null) != null);
            Check("identity: admin PC by its own name refused", Busy(c => c.Name = "admin-pc")?.Contains("this PC") == true
                  && Busy(c => c.Name = null) != null);
            Check("target: install refused while rebooting (review M15-04)", ChangeGate.Refusal(new ServerInfo
                  { Name = "SRV-R", HostName = "srv-r", OperatingSystem = "Windows Server 2022 Standard", IsRebooting = true })?.Contains("Restart") == true);
            var pc = RebootService.ParseCheck("{\"WuBusy\":false,\"MsiBusy\":true,\"Users\":2,\"ProductType\":3,\"Name\":\"S\",\"Boot\":\"2026-11-27T08:00:00.0000000Z\",\"Error\":null}");
            Check("check JSON parsed", pc is { WuBusy: false, MsiBusy: true, Users: 2, ProductType: 3, Name: "S", Error: null }
                  && pc.Boot == new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc));
            Check("check JSON unreadable = error", RebootService.ParseCheck("<x>").Error != null && RebootService.ParseCheck(null).Error != null);

            Check("user sanitised", RebootService.SafeUser("DOM\\adm'in\"; Restart-Computer $x`") == "DOM\\admin Restart-Computer x"
                  && RebootService.SafeUser(null) == "unknown" && RebootService.SafeUser(new string('a', 99)).Length == 64);
            Check("comment text", RebootService.Comment("DOM\\admin") == "ServerSoftwareManager: restart by DOM\\admin");
            var req = RebootService.RequestBlock();
            Check("request: param first, comment as argument", RebootService.ToScriptBlock(req).StartsWith("param($comment, $adminPc, $expected, $notAfter)")
                  && req.Contains("/c $comment") && req.Contains("/r /t 60") && req.Contains("Global\\_MSIExecute") && req.Contains("SSM-WU-*")
                  && !req.Contains("Restart-Computer", StringComparison.OrdinalIgnoreCase) && !req.Contains("/f"));
            // Every guard refuses unless the state is known to be safe (-ne $false, not -eq $true; review mutation M15-04)
            var guards = new[]
            {
                "if ($b.ProductType -ne 2 -and $b.ProductType -ne 3) { return (__refuse",
                "if (-not $b.Name -or $b.Name -eq $adminPc) { return (__refuse",
                "if ($b.WuBusy -ne $false) { return (__refuse",
                "if ($b.MsiBusy -ne $false) { return (__refuse",
                "if ($b.Name -ne $expected) { return (__refuse",
                "if ([DateTime]::UtcNow -gt $end.ToUniversalTime()) { return (__refuse",   // M15-05 window end (final review)
            };
            var shutdownAt = req.IndexOf("shutdown.exe", StringComparison.Ordinal);
            Check("request: every guard fails safe and runs before shutdown", guards.All(g => req.Contains(g) && req.IndexOf(g, StringComparison.Ordinal) < shutdownAt)
                  && req.IndexOf("$b = __busy", StringComparison.Ordinal) < shutdownAt);
            Check("mutex probe: ownership, released at once", req.Contains("$m.WaitOne(0)") && req.Contains("$m.ReleaseMutex(); return $false"));
            var r1 = RebootService.ParseRequest("{\"Ok\":true,\"ServerUtc\":\"2026-11-27T10:00:00.0000000Z\"}");
            Check("request JSON ok", r1.Ok && r1.ServerUtc == new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc) && !r1.Uncertain);
            Check("request JSON refused = refused, not uncertain", RebootService.ParseRequest("{\"Ok\":false,\"Refused\":true,\"Error\":\"busy\"}") is { Ok: false, Refused: true, Uncertain: false });
            Check("request JSON failed = failed", RebootService.ParseRequest("{\"Ok\":false,\"Error\":\"shutdown.exe Fehler 1190\"}") is { Ok: false, Refused: false, Uncertain: false });
            Check("request JSON unreadable = uncertain", RebootService.ParseRequest("garbage") is { Ok: false, Uncertain: true });
            Check("boot parsed", RebootService.ParseBoot("{\"Boot\":\"2026-11-27T10:02:00.0000000Z\"}") == new DateTime(2026, 11, 27, 10, 2, 0, DateTimeKind.Utc)
                  && RebootService.ParseBoot(null) == null && RebootService.ParseBoot("{}") == null);

            var t0 = new DateTime(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
            var srvT0 = t0.AddMinutes(-3);   // server clock 3 min behind
            var before = srvT0.AddDays(-3);  // boot seen in the check
            Check("wait: old boot = waiting", RebootService.Evaluate(srvT0, before, t0, t0.AddMinutes(1), before) == RebootWait.Waiting);
            Check("wait: offline = waiting", RebootService.Evaluate(srvT0, before, t0, t0.AddMinutes(2), null) == RebootWait.Waiting);
            Check("wait: new boot (server clock) = back", RebootService.Evaluate(srvT0, before, t0, t0.AddMinutes(3), srvT0.AddMinutes(2)) == RebootWait.Back);
            Check("wait: answer lost, boot newer than the checked one = back (review M15-04)", RebootService.Evaluate(null, before, t0, t0.AddMinutes(3), srvT0.AddMinutes(2)) == RebootWait.Back
                  && RebootService.Evaluate(null, before, t0, t0.AddMinutes(3), before) == RebootWait.Waiting
                  && RebootService.Evaluate(null, null, t0, t0.AddMinutes(3), srvT0.AddMinutes(2)) == RebootWait.Waiting);
            Check("wait: no back during the countdown, even with a newer boot (re-review M15-04)",
                  RebootService.Evaluate(null, before, t0, t0.AddMinutes(1), srvT0.AddMinutes(-1)) == RebootWait.Waiting
                  && RebootService.Evaluate(srvT0, before, t0, t0.AddSeconds(150), srvT0.AddMinutes(2)) == RebootWait.Waiting);
            Check("wait: timeout after 20 min", RebootService.Evaluate(srvT0, before, t0, t0.AddMinutes(21), null) == RebootWait.Timeout
                  && RebootService.Evaluate(srvT0, before, t0, t0.AddMinutes(19), null) == RebootWait.Waiting);
            Check("state texts", RebootService.StateText(RebootWait.Back, TimeSpan.FromMinutes(4)).Contains("after 4 min")
                  && RebootService.StateText(RebootWait.Waiting, TimeSpan.FromMinutes(3)).Contains("3 min"));
            Check("reboot button only for servers", new ServerInfo { Name = "C", HostName = "c", OperatingSystem = "Windows 11 Pro" }.ShowRebootButton == false);
        });

        // --- F-11: result groups for the themed dialog ---
        Guard("result groups", () =>
        {
            var g = ResultGroups.Group(new[]
            {
                new ResultLine(DialogTone.Ok, "Installiert", "Notepad++ 8.6 → 8.7"),
                new ResultLine(DialogTone.Error, "Nur mit Adminrechten.", "7-Zip 22.01 → 26.06"),
                new ResultLine(DialogTone.Error, "Paket gesperrt", "Virtio 0.1.271 → 0.1.302"),
                new ResultLine(DialogTone.Error, "nur  mit\r\nAdminrechten", ".NET 8.0.8 → 8.0.34"),
                new ResultLine(DialogTone.Neutral, "Übersprungen: wenig Platz", "Java 8"),
                new ResultLine(DialogTone.Warn, "Neuscan zeigt nicht", "PuTTY 0.77 → 0.85"),
            });
            Check("same reason grouped (case, spaces, line breaks, trailing dot)", g.Count == 5 && g[0].Items.Count == 2
                  && g[0].Reason == "Nur mit Adminrechten" && g[0].Items[0] == "7-Zip 22.01 → 26.06" && g[0].Items[1] == ".NET 8.0.8 → 8.0.34");
            Check("errors first, larger group first, then open, skipped, ok",
                  string.Join(",", g.Select(x => x.Tone)) == "Error,Error,Warn,Neutral,Ok" && g[1].Reason == "Paket gesperrt");
            Check("same reason, other tone: separate groups",
                  ResultGroups.Group(new[] { new ResultLine(DialogTone.Ok, "x", "a"), new ResultLine(DialogTone.Error, "x", "b") }).Count == 2);
            Check("empty reason named", ResultGroups.Normalize("  ") == "no message" && ResultGroups.Normalize(null) == "no message");
            Check("subtitle one server / many", ResultGroups.Subtitle(new[] { "SVR-DC01", "svr-dc01" }, 12) == "SVR-DC01 · 12 packages"
                  && ResultGroups.Subtitle(new[] { "A", "B" }, 1, "entry", "entries") == "2 servers · 1 entry");
            Check("overall tone", ResultGroups.Overall(1, 3) == DialogTone.Error && ResultGroups.Overall(0, 1) == DialogTone.Warn && ResultGroups.Overall(0, 0) == DialogTone.Ok);
            var c = new DialogContent { Title = "Installation abgeschlossen", Groups = g, Pills = new[] { new DialogPill("4 confirmed", DialogTone.Ok), new DialogPill("1 open", DialogTone.Warn) }, Notes = new[] { ("Neustart: A", DialogTone.Warn) }, LogPath = @"logs\app.log" };
            var text = c.PlainText();
            Check("copy text has every item, the reason once and the notes",
                  g.SelectMany(x => x.Items).All(i => text.Contains(i)) && text.Split("Nur mit Adminrechten").Length == 2
                  && text.Contains("Neustart: A") && text.Contains(@"Log: logs\app.log")
                  && text.Contains("4 confirmed · 1 open"));   // F-25: the counts are only in the copy text
        });

        // --- shipped config (strict: a broken file must fail here, not at runtime) ---
        var configDir = Path.Combine(AppContext.BaseDirectory, "config");
        Guard("apps.json", () =>
        {
            var cat = JsonSerializer.Deserialize<AppCatalog>(File.ReadAllText(Path.Combine(configDir, "apps.json")), ReadOptions)
                      ?? throw new InvalidDataException("empty");
            Check("apps.json has apps", cat.Apps.Count > 0, $"{cat.Apps.Count} apps");

            var dup = cat.Apps.GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Check("apps.json unique Id", dup.Count == 0, string.Join(", ", dup));

            var bad = new List<string>();
            void Rx(string where, string? pattern)
            {
                if (string.IsNullOrEmpty(pattern)) return;
                try { _ = new Regex(pattern); } catch (ArgumentException ex) { bad.Add($"{where}: {ex.Message}"); }
            }
            foreach (var a in cat.Apps) { Rx($"app {a.Id} Match", a.Match); Rx($"app {a.Id} Exclude", a.Exclude); }
            foreach (var r in cat.Categories) { Rx($"category {r.Category} Match", r.Match); Rx($"category {r.Category} Exclude", r.Exclude); }
            foreach (var e in cat.Eol ?? new()) { Rx($"eol {e.Product} Match", e.Match); Rx($"eol {e.Product} Exclude", e.Exclude); }
            foreach (var b in cat.Blocked ?? new()) { Rx($"blocked Match", b.Match); Rx($"blocked Publisher", b.Publisher); Rx($"blocked Exclude", b.Exclude); }
            Check("apps.json regexes compile", bad.Count == 0, string.Join("; ", bad));
            Check("shipped Blocked list is empty (owner fills it, M6-08)", cat.Blocked is null or { Count: 0 });

            // F-27: the full client never installs over a Host; only the Host gets a package
            List<string> Hits(string name) => cat.Apps.Where(a => Regex.IsMatch(name, a.Match, RegexOptions.IgnoreCase)
                && (string.IsNullOrEmpty(a.Exclude) || !Regex.IsMatch(name, a.Exclude, RegexOptions.IgnoreCase))).Select(a => a.Id).ToList();
            var host = cat.Apps.FirstOrDefault(a => a.Id == "teamviewer-host");
            Check("TeamViewer Host: own entry, installable, x64 file per {arch}",
                  host != null && !host.CheckOnly && host.SourceKind == "url" && host.Url == "https://download.teamviewer.com/download/TeamViewer_Host_Setup_{arch}.exe" && host.Silent == "/S",
                  host?.Url ?? "missing");
            Check("TeamViewer Host matches only the Host entry", Hits("TeamViewer Host").SequenceEqual(new[] { "teamviewer-host" }),
                  string.Join(",", Hits("TeamViewer Host")));
            Check("TeamViewer full client stays check-only", Hits("TeamViewer").SequenceEqual(new[] { "teamviewer" })
                  && cat.Apps.First(a => a.Id == "teamviewer").CheckOnly, string.Join(",", Hits("TeamViewer")));
        });

        foreach (var name in new[] { "settings.json", "eventlogs.json" })
        {
            Guard(name, () =>
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(configDir, name)),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                Check($"{name} is a JSON object", doc.RootElement.ValueKind == JsonValueKind.Object);
            });
        }

        log.AppendLine($"self-test: {passed} passed, {failed} failed");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ReportPath)!);
            File.WriteAllText(ReportPath, log.ToString());
        }
        catch (Exception ex)
        {
            Log.Error("self-test report not writable", ex);
        }
        return failed == 0 && passed > 0 ? 0 : 1;
    }
}
