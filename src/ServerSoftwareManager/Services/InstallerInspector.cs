using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace ServerSoftwareManager.Services;

/// <summary>What the wizard proposes for an installer file (M9-02). Nothing here runs the file.</summary>
public sealed class InstallerFacts
{
    public string Kind { get; set; } = "";
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Publisher { get; set; }
    public string? ProductCode { get; set; }
    public string? UpgradeCode { get; set; }

    /// <summary>inno, nsis, installshield, burn, advancedinstaller, or null (unknown).</summary>
    public string? InstallerType { get; set; }
    public string? Silent { get; set; }
    public string? DetectMatch { get; set; }
    public bool Signed { get; set; }
    public string? Signer { get; set; }
    public string? SignatureMessage { get; set; }
    public string? Error { get; set; }
}

/// <summary>
/// Reads MSI properties through msi.dll (read-only database, no install) and EXE version info,
/// detects common setup frameworks by markers in the file and proposes silent parameters.
/// </summary>
public static class InstallerInspector
{
    public static InstallerFacts Inspect(string path)
    {
        var kind = InstallService.KindOf(path) ?? "";
        var f = new InstallerFacts { Kind = kind };
        try
        {
            if (kind is "msi" or "msp")
            {
                if (kind == "msi")
                {
                    var props = MsiProperties(path);
                    f.Name = props.GetValueOrDefault("ProductName");
                    f.Version = props.GetValueOrDefault("ProductVersion");
                    f.Publisher = props.GetValueOrDefault("Manufacturer");
                    f.ProductCode = props.GetValueOrDefault("ProductCode");
                    f.UpgradeCode = props.GetValueOrDefault("UpgradeCode");
                }
                f.Silent = "/qn /norestart";
            }
            else if (kind == "exe")
            {
                var vi = FileVersionInfo.GetVersionInfo(path);
                f.Name = Clean(vi.ProductName) ?? Clean(vi.FileDescription);
                f.Version = Clean(vi.ProductVersion) ?? Clean(vi.FileVersion);
                f.Publisher = Clean(vi.CompanyName);
                f.InstallerType = DetectType(ReadSample(path));
                f.Silent = SuggestSilent(f.InstallerType);
            }
            else
            {
                f.Error = "Nur .msi, .msp und .exe werden unterstützt.";
                return f;
            }

            var sig = Authenticode.Verify(path, offline: true);   // inspection must not go online
            f.Signed = sig.Valid;
            f.Signer = sig.Signer;
            f.SignatureMessage = sig.Message;
            f.DetectMatch = string.IsNullOrWhiteSpace(f.Name) ? null : MappingAssistant.BuildMatch(f.Name);
        }
        catch (Exception ex)
        {
            f.Error = ex.Message;
        }
        return f;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ---------- Setup framework markers (pure) ----------

    private static readonly (string Type, string[] Markers)[] Markers =
    {
        ("burn", new[] { ".wixburn" }),
        ("inno", new[] { "Inno Setup Setup Data", "JR.Inno.Setup" }),
        ("nsis", new[] { "Nullsoft.NSIS.exehead", "NullsoftInst" }),
        ("advancedinstaller", new[] { "Advanced Installer" }),
        ("installshield", new[] { "InstallShield" }),
    };

    /// <summary>Setup framework from ASCII markers in the file; first match in the order above wins.</summary>
    public static string? DetectType(byte[] sample)
    {
        var text = Encoding.Latin1.GetString(sample);
        foreach (var (type, markers) in Markers)
            if (markers.Any(m => text.Contains(m, StringComparison.Ordinal)))
                return type;
        return null;
    }

    public static string? SuggestSilent(string? installerType) => installerType switch
    {
        "inno" => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-",
        "nsis" => "/S",
        "burn" => "/quiet /norestart",
        "advancedinstaller" => "/exenoui /qn /norestart",
        "installshield" => "/s /v\"/qn REBOOT=ReallySuppress\"",
        _ => null,
    };

    /// <summary>First 8 MB and last 2 MB: markers sit in the stub or in the overlay.</summary>
    private static byte[] ReadSample(string path)
    {
        const int Head = 8 << 20, Tail = 2 << 20;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length <= Head + Tail)
        {
            var all = new byte[fs.Length];
            fs.ReadExactly(all, 0, all.Length);
            return all;
        }
        var buf = new byte[Head + Tail];
        fs.ReadExactly(buf, 0, Head);
        fs.Seek(-Tail, SeekOrigin.End);
        fs.ReadExactly(buf, Head, Tail);
        return buf;
    }

    // ---------- msi.dll (read-only) ----------

    private const int ERROR_SUCCESS = 0, ERROR_NO_MORE_ITEMS = 259, ERROR_MORE_DATA = 234;
    private static readonly IntPtr MSIDBOPEN_READONLY = IntPtr.Zero;
    private static readonly IntPtr MSIDBOPEN_CREATE = new(3);

    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern int MsiOpenDatabase(string path, IntPtr persist, out IntPtr db);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern int MsiDatabaseOpenView(IntPtr db, string query, out IntPtr view);
    [DllImport("msi.dll")] private static extern int MsiViewExecute(IntPtr view, IntPtr record);
    [DllImport("msi.dll")] private static extern int MsiViewFetch(IntPtr view, out IntPtr record);
    [DllImport("msi.dll", CharSet = CharSet.Unicode)] private static extern int MsiRecordGetString(IntPtr record, int field, StringBuilder? value, ref int len);
    [DllImport("msi.dll")] private static extern int MsiDatabaseCommit(IntPtr db);
    [DllImport("msi.dll")] private static extern int MsiCloseHandle(IntPtr handle);

    public static Dictionary<string, string> MsiProperties(string path)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        Check(MsiOpenDatabase(path, MSIDBOPEN_READONLY, out var db), "MsiOpenDatabase");
        try
        {
            Check(MsiDatabaseOpenView(db, "SELECT `Property`, `Value` FROM `Property`", out var view), "MsiDatabaseOpenView");
            try
            {
                Check(MsiViewExecute(view, IntPtr.Zero), "MsiViewExecute");
                while (true)
                {
                    var rc = MsiViewFetch(view, out var rec);
                    if (rc == ERROR_NO_MORE_ITEMS) break;
                    Check(rc, "MsiViewFetch");
                    try
                    {
                        result[RecordString(rec, 1)] = RecordString(rec, 2);
                    }
                    finally { MsiCloseHandle(rec); }
                }
            }
            finally { MsiCloseHandle(view); }
        }
        finally { MsiCloseHandle(db); }
        return result;
    }

    private static string RecordString(IntPtr rec, int field)
    {
        var len = 0;
        var rc = MsiRecordGetString(rec, field, new StringBuilder(1), ref len);
        if (rc != ERROR_MORE_DATA && rc != ERROR_SUCCESS) Check(rc, "MsiRecordGetString");
        var sb = new StringBuilder(len + 1);
        len++;
        Check(MsiRecordGetString(rec, field, sb, ref len), "MsiRecordGetString");
        return sb.ToString();
    }

    private static void Check(int rc, string what)
    {
        if (rc != ERROR_SUCCESS) throw new InvalidOperationException($"{what} fehlgeschlagen (Fehler {rc})");
    }

    /// <summary>Self-test fixture: a minimal MSI database with only a Property table (cannot be installed).</summary>
    internal static void CreateFixtureMsi(string path, IDictionary<string, string> props)
    {
        Check(MsiOpenDatabase(path, MSIDBOPEN_CREATE, out var db), "MsiOpenDatabase(create)");
        try
        {
            Exec(db, "CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` LONGCHAR NOT NULL LOCALIZABLE PRIMARY KEY `Property`)");
            foreach (var (k, v) in props)
                Exec(db, $"INSERT INTO `Property` (`Property`, `Value`) VALUES ('{k.Replace("'", "")}', '{v.Replace("'", "")}')");
            Check(MsiDatabaseCommit(db), "MsiDatabaseCommit");
        }
        finally { MsiCloseHandle(db); }

        static void Exec(IntPtr db, string sql)
        {
            Check(MsiDatabaseOpenView(db, sql, out var view), "MsiDatabaseOpenView");
            try { Check(MsiViewExecute(view, IntPtr.Zero), "MsiViewExecute"); }
            finally { MsiCloseHandle(view); }
        }
    }
}
