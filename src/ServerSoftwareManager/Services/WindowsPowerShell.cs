using System.Diagnostics;
using System.IO;
using System.Text;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Führt Skripte in Windows PowerShell 5.1 (powershell.exe) aus – auf jedem Windows vorhanden,
/// daher kein eingebettetes PowerShell SDK nötig. Das Skript liegt kurz in %TEMP%\SSM und wird danach gelöscht.
/// Ein optionales Passwort geht über stdin, nie über die Kommandozeile.
/// </summary>
public static class WindowsPowerShell
{
    public sealed record Result(int ExitCode, string StdErr, bool Killed);

    /// <summary>Gemeinsamer Kopf: UTF-8-Ausgabe, optionale Anmeldedaten aus stdin als $__cred.</summary>
    public static string Prelude(SessionCredential? cred) =>
        "$ErrorActionPreference = 'Continue'\n" +
        "$ProgressPreference = 'SilentlyContinue'\n" +
        "[Console]::OutputEncoding = [Text.Encoding]::UTF8\n" +
        (cred == null
            ? "$__cred = $null\n"
            : "$__pw = [Console]::In.ReadLine()\n" +
              "$__cred = New-Object System.Management.Automation.PSCredential(" + Quote(cred.UserName) +
              ", (ConvertTo-SecureString $__pw -AsPlainText -Force))\n" +
              "Remove-Variable __pw\n");

    /// <summary>
    /// Single-quoted PowerShell literal. PowerShell also ends a single-quoted string at the typographic quotes
    /// U+2018..U+201B, so each of them is doubled as well (M6-06: values from server registries reach scripts).
    /// </summary>
    public static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('\'');
        foreach (var c in s)
        {
            if (c is '\'' or '‘' or '’' or '‚' or '‛') sb.Append(c);
            sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    /// <param name="onLine">Jede Zeile von stdout, sobald sie kommt (aus einem Hintergrund-Thread).</param>
    public static async Task<Result> RunAsync(string script, AppSettings settings, SessionCredential? cred,
        Action<string> onLine, TimeSpan timeout, CancellationToken ct)
    {
        var dir = Path.Combine(Path.GetTempPath(), "SSM");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"{Guid.NewGuid():N}.ps1");
        // UTF-8 mit BOM, damit Windows PowerShell Umlaute korrekt liest.
        await File.WriteAllTextAsync(file, script, new UTF8Encoding(true), ct);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(settings.PowerShellExe) ? "powershell.exe" : settings.PowerShellExe,
                Arguments = $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{file}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            using var proc = new Process { StartInfo = psi };
            var stderr = new StringBuilder();
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) onLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            if (cred != null) await proc.StandardInput.WriteLineAsync(cred.PlainPassword());
            proc.StandardInput.Close();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            var killed = false;
            try
            {
                await proc.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                killed = true;
                try { proc.Kill(entireProcessTree: true); } catch { /* schon beendet */ }
                await proc.WaitForExitAsync(CancellationToken.None);
            }
            proc.WaitForExit(); // stdout/stderr vollständig leeren

            if (killed) ct.ThrowIfCancellationRequested();
            return new Result(killed ? -1 : proc.ExitCode, stderr.ToString(), killed);
        }
        finally
        {
            try { File.Delete(file); } catch { /* best effort */ }
        }
    }
}
