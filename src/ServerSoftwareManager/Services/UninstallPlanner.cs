using System.Linq;
using System.Text.RegularExpressions;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Services;

/// <summary>
/// How one installation would be removed (ADR 0004). <see cref="Exe"/> is <see cref="UninstallPlanner.MsiExec"/>
/// for the MSI path (the server's own %SystemRoot%\System32\msiexec.exe), otherwise an absolute local path that
/// passed <see cref="UninstallPlanner.CheckPath"/>. <see cref="Refusal"/> set = nothing is run.
/// </summary>
public sealed record UninstallPlan(string Method, string? Exe, string? Arguments, string Display, string? Refusal)
{
    public bool CanRun => Refusal == null && Exe != null;
    public bool IsMsi => Exe == UninstallPlanner.MsiExec;
}

/// <summary>Pure planning of a silent uninstall: method order, command splitting, path allowlist (M6-06, ADR 0004).</summary>
public static class UninstallPlanner
{
    /// <summary>Marker for the server's own msiexec; the remote script resolves it to %SystemRoot%\System32\msiexec.exe.</summary>
    public const string MsiExec = "msiexec";

    private static readonly Regex Guid = new(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}\z",   // \z: "$" would accept a trailing newline
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // msiexec from a QuietUninstallString: only "/x {GUID}" or "/uninstall {GUID}" right at the start counts;
    // the rest of the line is dropped and replaced by the fixed switches (no /i, no foreign package, no TRANSFORMS)
    private static readonly Regex MsiUninstallArgs = new(
        @"^/(?:x|uninstall)\s*""?(?<g>\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\})""?(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex UnquotedExe = new(@"^(?<exe>[A-Za-z]:\\[^""]*?\.exe)(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly string[] AllowedRoots = { @"Program Files\", @"Program Files (x86)\", @"ProgramData\" };

    public static bool IsProductCode(string? keyName) => keyName != null && Guid.IsMatch(keyName);

    /// <summary>The fixed MSI command: msiexec /x {GUID} /qn /norestart (never a restart, never a UI).</summary>
    public static string MsiArguments(string productCode) => $"/x {productCode.ToUpperInvariant()} /qn /norestart";

    /// <summary>Method order per ADR 0004: MSI product code → QuietUninstallString → UninstallSilent (apps.json / package).</summary>
    public static UninstallPlan Plan(SoftwareEntry e, AppDefinition? def)
    {
        if (IsProductCode(e.RegistryKey))
            return new UninstallPlan("MSI", MsiExec, MsiArguments(e.RegistryKey!), $"msiexec /x {e.RegistryKey!.ToUpperInvariant()}", null);
        if (!string.IsNullOrWhiteSpace(e.QuietUninstallString))
            return FromCommand("QuietUninstallString", e.QuietUninstallString);
        if (!string.IsNullOrWhiteSpace(def?.UninstallSilent))
            return FromCommand("apps.json", def.UninstallSilent);
        // A plain UninstallString is never run: it opens a UI on the server and would hang (ADR 0004)
        return new UninstallPlan("-", null, null, "-",
            "keine stille Deinstallation bekannt" + (string.IsNullOrWhiteSpace(e.UninstallString) ? "" : " (nur UninstallString mit Oberfläche)"));
    }

    /// <summary>Splits and checks one command line from the registry or apps.json.</summary>
    public static UninstallPlan FromCommand(string method, string command)
    {
        UninstallPlan Refuse(string why) => new(method, null, null, "-", why);
        var split = Split(command);
        if (split.Error != null) return Refuse(split.Error);
        var (exe, args) = (split.Exe!, split.Arguments ?? "");

        if (IsMsiExecName(exe))
        {
            var m = MsiUninstallArgs.Match(args);
            if (!m.Success) return Refuse("msiexec ohne /x {ProductCode} am Anfang – nicht zulässig");
            var code = m.Groups["g"].Value;
            return new UninstallPlan(method + " (MSI)", MsiExec, MsiArguments(code), $"msiexec /x {code.ToUpperInvariant()}", null);
        }

        if (CheckPath(exe) is string bad) return Refuse(bad);
        // A general-purpose interpreter would treat the registry text as code (review M6-06)
        if (IsScriptHost(exe)) return Refuse("Programm ist ein Skript-Interpreter (" + System.IO.Path.GetFileName(exe) + ") – nicht zulässig");
        if (InstallService.ForcesRestart(args)) return Refuse("Parameter erzwingen einen Neustart – nicht erlaubt");
        args = WithNoRestart(exe, args);
        return new UninstallPlan(method, exe, args.Length == 0 ? null : args, System.IO.Path.GetFileName(exe), null);
    }

    /// <summary>
    /// Program + rest of the line. Quoted program, or an unquoted absolute path up to the first ".exe" followed by a
    /// blank (registry values often hold "C:\Program Files\X\unins.exe /S" without quotes), or the first token.
    /// The rest is passed to the program as its argument string; no shell ever sees it.
    /// </summary>
    public static (string? Exe, string? Arguments, string? Error) Split(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return (null, null, "leerer Befehl");
        var s = command.Trim();
        if (s.Any(c => char.IsControl(c))) return (null, null, "Steuerzeichen im Befehl");
        string exe, rest;
        if (s[0] == '"')
        {
            var end = s.IndexOf('"', 1);
            if (end < 0) return (null, null, "Anführungszeichen nicht geschlossen");
            exe = s[1..end];
            rest = s[(end + 1)..];
            if (rest.Length > 0 && !char.IsWhiteSpace(rest[0])) return (null, null, "Anführungszeichen im Pfad");
        }
        else if (UnquotedExe.Match(s) is { Success: true } m)
        {
            exe = m.Groups["exe"].Value;
            rest = s[exe.Length..];
        }
        else if (Regex.IsMatch(s, @"^[A-Za-z]:\\[^""]*""[^""]*?\.exe", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
        {
            return (null, null, "Anführungszeichen im Pfad");
        }
        else
        {
            var sp = s.IndexOfAny(new[] { ' ', '\t' });
            exe = sp < 0 ? s : s[..sp];
            rest = sp < 0 ? "" : s[sp..];
        }
        if (exe.Length == 0) return (null, null, "kein Programm im Befehl");
        if (exe.Contains('"')) return (null, null, "Anführungszeichen im Pfad");
        return (exe, rest.Trim(), null);
    }

    private static readonly HashSet<string> ScriptHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "wscript", "cscript", "mshta", "rundll32", "regsvr32", "msbuild",
        "installutil", "regasm", "regsvcs", "bash", "wsl", "sh", "python", "pythonw", "py", "pyw", "node", "java", "javaw",
        "perl", "ruby", "php", "php-cgi", "autoit3", "wish", "tclsh", "lua", "conhost", "forfiles", "schtasks", "sc", "reg",
    };

    /// <summary>Interpreters and system tools that run code from their arguments; never accepted as an uninstaller.</summary>
    public static bool IsScriptHost(string exe)
    {
        var n = System.IO.Path.GetFileNameWithoutExtension(exe);
        return ScriptHosts.Contains(n) || System.Text.RegularExpressions.Regex.IsMatch(n, @"^(python|pythonw|ruby|perl|php|node|lua)[\d.]*$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Inno Setup uninstallers (unins000.exe …) honour /NORESTART; it is added when missing. Other EXE uninstallers
    /// have no common switch, the confirmation says so (review M6-06).
    /// </summary>
    public static string WithNoRestart(string exe, string args) =>
        Regex.IsMatch(System.IO.Path.GetFileName(exe), @"^unins\d{3}\.exe$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
        && !Regex.IsMatch(args, @"(?i)(^|\s)/NORESTART(\s|$)", RegexOptions.None, TimeSpan.FromSeconds(1))
            ? (args + " /NORESTART").Trim() : args;

    /// <summary>msiexec by name, or by the Windows system folders only (a msiexec.exe elsewhere is an ordinary program).</summary>
    public static bool IsMsiExecName(string exe)
    {
        var name = System.IO.Path.GetFileName(exe);
        if (!name.Equals("msiexec", StringComparison.OrdinalIgnoreCase) && !name.Equals("msiexec.exe", StringComparison.OrdinalIgnoreCase))
            return false;
        var dir = exe[..^name.Length].TrimEnd('\\');
        return dir.Length == 0 || Regex.IsMatch(dir, @"^[A-Za-z]:\\Windows\\(System32|SysWOW64)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Admin-PC side of the path allowlist (ADR 0004): absolute local path under Program Files, Program Files (x86)
    /// or ProgramData, ending in .exe. The server repeats the check against its real folders and refuses junctions.
    /// Returns the reason for a refusal, or null.
    /// </summary>
    public static string? CheckPath(string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return "kein Programm";
        if (exe.StartsWith(@"\\") || exe.StartsWith("//")) return "UNC-Pfad nicht zulässig";
        if (!Regex.IsMatch(exe, @"^[A-Za-z]:\\", RegexOptions.None, TimeSpan.FromSeconds(1))) return "kein absoluter lokaler Pfad";
        if (exe.Contains('~')) return "Kurzname (8.3) nicht zulässig";
        if (exe.Contains('%')) return "Umgebungsvariable im Pfad nicht zulässig";
        if (exe.Contains('/')) return "Schrägstrich im Pfad nicht zulässig";
        if (exe.IndexOf(':', 2) >= 0) return "Doppelpunkt im Pfad nicht zulässig";
        if (exe.IndexOfAny(new[] { '<', '>', '|', '*', '?', '"' }) >= 0) return "ungültiges Zeichen im Pfad";
        var parts = exe[3..].Split('\\');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.EndsWith('.') || p.EndsWith(' ')))
            return "relativer oder ungültiger Pfadteil (.., leer, Punkt/Leerzeichen am Ende)";
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "Programm ist keine .exe";
        var tail = exe[3..];
        var root = AllowedRoots.FirstOrDefault(r => tail.StartsWith(r, StringComparison.OrdinalIgnoreCase));
        if (root == null || tail.Length <= root.Length) return "Programm liegt nicht unter Program Files oder ProgramData";
        return null;
    }

    /// <summary>Exit code of an uninstaller.</summary>
    public static (bool Success, bool Reboot, bool NotInstalled, string Text) Interpret(int? code) => code switch
    {
        0 => (true, false, false, "deinstalliert"),
        3010 => (true, true, false, "deinstalliert, Neustart erforderlich"),
        1641 => (true, true, false, "deinstalliert, Deinstaller hat Neustart ausgelöst"),
        1605 => (true, false, true, "nicht (mehr) installiert (1605)"),
        1602 => (false, false, false, "abgebrochen (1602)"),
        1603 => (false, false, false, "schwerer Fehler bei der Deinstallation (1603)"),
        1618 => (false, false, false, "andere Installation läuft gerade (1618), später erneut versuchen"),
        null => (false, false, false, "kein Exit-Code (Ergebnis offen, bitte prüfen)"),
        _ => (false, false, false, $"Exit-Code {code}"),
    };

    /// <summary>
    /// True when an inventory row carries the same uninstall key. The key alone decides: a changed display name or the
    /// inventory's de-duplication must not hide a key that is still there (review M6-06). Without a key: name + hive.
    /// </summary>
    public static bool SameEntry(SoftwareEntry a, SoftwareEntry b) =>
        !string.IsNullOrEmpty(a.RegistryKey)
            ? string.Equals(a.RegistryKey, b.RegistryKey, StringComparison.OrdinalIgnoreCase)
            : string.IsNullOrEmpty(b.RegistryKey) && string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
              && string.Equals(a.Architecture ?? "", b.Architecture ?? "", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Verification (M6-06): removed only when the server reported the original uninstall key gone (both registry
    /// views, checked right after the run), the rescan worked and no row with that key is left.
    /// Verified: true = gone, false = still there / not checkable, null = uninstaller failed.
    /// </summary>
    public static InstallVerification Verify(bool success, bool reboot, bool? keyPresent, bool rescanOk, bool stillThere)
    {
        if (!success) return new InstallVerification(null, null, "fehlgeschlagen");
        if (keyPresent == true || (rescanOk && stillThere))
            return reboot
                ? new InstallVerification(false, null, "Neustart nötig, Eintrag noch vorhanden")
                : new InstallVerification(false, null, "Eintrag noch vorhanden – nicht bestätigt");
        if (keyPresent == null) return new InstallVerification(false, null, "Uninstall-Schlüssel nicht prüfbar – nicht bestätigt");
        if (!rescanOk) return new InstallVerification(false, null, "Schlüssel entfernt, Neuscan fehlgeschlagen – nicht bestätigt");
        return new InstallVerification(true, null, "entfernt (Schlüssel weg, Neuscan bestätigt)");
    }
}
