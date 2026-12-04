using System.Linq;

namespace ServerSoftwareManager.Services;

/// <summary>
/// M7-01: command-line mode for the Windows Task Scheduler. Read and download only: there is no flag that installs,
/// uninstalls or reboots, and every dialog question is answered "no" in this mode.
/// </summary>
public sealed class CliOptions
{
    public bool Ad { get; private init; }
    public bool Scan { get; private init; }
    public bool Check { get; private init; }
    public bool Report { get; private init; }
    public bool Download { get; private init; }
    /// <summary>M9-12: run this maintenance window (the only change the command line can make, approved at planning).</summary>
    public string? WindowId { get; private init; }
    /// <summary>Set when the arguments are not valid; the run then exits with code 2.</summary>
    public string? Error { get; private init; }

    public const int ExitOk = 0;
    public const int ExitPartial = 1;
    public const int ExitNotRun = 2;

    public static readonly string[] Flags = { "--ad", "--scan", "--check", "--report", "--download" };

    public const string Usage = "ServerSoftwareManager.exe [--ad] [--scan] [--check] [--report] [--download]";

    /// <summary>True when the arguments ask for the command-line mode (any of its flags).</summary>
    public static bool IsCli(string[] args) => args.Any(a => Flags.Contains(a, StringComparer.OrdinalIgnoreCase) || string.Equals(a, "--window", StringComparison.OrdinalIgnoreCase));

    public static CliOptions Parse(string[] args)
    {
        // M9-12: "--window <id>" runs one planned maintenance window and nothing else
        if (args.Length > 0 && string.Equals(args[0], "--window", StringComparison.OrdinalIgnoreCase))
            return args.Length == 2 && MaintenanceWindowStore.IsValidId(args[1])
                ? new CliOptions { WindowId = args[1] }
                : new CliOptions { Error = "Aufruf: ServerSoftwareManager.exe --window <ID> (12 Zeichen 0-9a-f), ohne weitere Parameter" };
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            // Never echo an unknown value: it could be a password typed by mistake (review M7-01)
            if (!Flags.Contains(a, StringComparer.OrdinalIgnoreCase)) return new CliOptions { Error = $"Parameter {i + 1} unbekannt. Aufruf: {Usage}" };
            if (!set.Add(a)) return new CliOptions { Error = $"Parameter doppelt: {a.ToLowerInvariant()}" };
        }
        if (set.Count == 0) return new CliOptions { Error = "kein Parameter. Aufruf: " + Usage };
        return new CliOptions
        {
            Ad = set.Contains("--ad"),
            Scan = set.Contains("--scan"),
            Check = set.Contains("--check"),
            Report = set.Contains("--report"),
            Download = set.Contains("--download"),
        };
    }

    /// <summary>0 = everything ok, 1 = errors on single servers or sources.</summary>
    public static int ExitCode(int errors) => errors > 0 ? ExitPartial : ExitOk;

    public override string ToString() => WindowId != null ? "--window " + WindowId :
        string.Join(" ", new[] { Ad ? "--ad" : null, Scan ? "--scan" : null, Check ? "--check" : null, Report ? "--report" : null, Download ? "--download" : null }.Where(x => x != null));
}
