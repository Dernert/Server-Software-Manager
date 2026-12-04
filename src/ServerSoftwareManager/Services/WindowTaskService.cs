using System.Linq;

namespace ServerSoftwareManager.Services;

/// <summary>
/// M9-11: the Windows task on the admin PC that starts a maintenance window. The password of the run-as account goes
/// from memory over stdin into the local Windows PowerShell and straight to the Task Scheduler (credential rule); the tool
/// never writes it anywhere. No execution time limit: the scheduler must never kill a started install (safety rule);
/// the run itself stops starting servers after the latest end.
/// </summary>
public static class WindowTaskService
{
    public const string TaskPath = @"\ServerSoftwareManager\";

    /// <summary>Script that registers the task (pure, for the self-test). Values are quoted literals; the ID is validated.</summary>
    public static string RegisterScript(string exePath, MaintenanceWindow w)
    {
        if (!MaintenanceWindowStore.IsValidId(w.Id)) throw new ArgumentException("ungültige Fenster-ID");
        var at = w.Start.ToString("yyyy-MM-ddTHH:mm:ss");
        return @"
$ErrorActionPreference = 'Stop'
try {
    $exe = " + WindowsPowerShell.Quote(exePath) + @"
    $a = New-ScheduledTaskAction -Execute $exe -Argument " + WindowsPowerShell.Quote("--window " + w.Id) + @" -WorkingDirectory (Split-Path -Parent $exe)
    $t = New-ScheduledTaskTrigger -Once -At ([datetime]::ParseExact(" + WindowsPowerShell.Quote(at) + @", 'yyyy-MM-ddTHH:mm:ss', [Globalization.CultureInfo]::InvariantCulture))
    $s = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    $s.StartWhenAvailable = $false
    $p = @{ TaskPath = " + WindowsPowerShell.Quote(TaskPath) + "; TaskName = " + WindowsPowerShell.Quote(w.TaskName) + @"; Action = $a; Trigger = $t; Settings = $s; RunLevel = 'Limited' }
    # The run-as account must be the one from the dialog; never register without it (review M9-11)
    if (-not $__cred -or $__cred.UserName -ne " + WindowsPowerShell.Quote(w.Account) + @") { throw 'Konto nicht übernommen' }
    $p.User = $__cred.UserName
    $p.Password = $__cred.GetNetworkCredential().Password
    Register-ScheduledTask @p | Out-Null
    [Console]::Out.WriteLine('##OK##')
} catch {
    [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\s+', ' '))
}
";
    }

    public static string UnregisterScript(MaintenanceWindow w)
    {
        if (!MaintenanceWindowStore.IsValidId(w.Id)) throw new ArgumentException("ungültige Fenster-ID");
        return @"
try {
    # A lookup error must not count as 'task missing' (review M9-11): list all tasks, errors stop
    $t = @(Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskPath -eq " + WindowsPowerShell.Quote(TaskPath) + " -and $_.TaskName -eq " + WindowsPowerShell.Quote(w.TaskName) + @" })
    if ($t.Count -gt 0) { Unregister-ScheduledTask -TaskPath " + WindowsPowerShell.Quote(TaskPath) + " -TaskName " + WindowsPowerShell.Quote(w.TaskName) + @" -Confirm:$false -ErrorAction Stop }
    [Console]::Out.WriteLine('##OK##')
} catch {
    [Console]::Out.WriteLine('##ERR##' + ($_.Exception.Message -replace '\s+', ' '))
}
";
    }

    /// <summary>Registers the task; null = ok, else the error. The credential is the run-as account (password in memory only).</summary>
    public static Task<string?> RegisterAsync(MaintenanceWindow w, SessionCredential account, AppSettings settings) =>
        RunAsync(WindowsPowerShell.Prelude(account) + RegisterScript(Environment.ProcessPath ?? "ServerSoftwareManager.exe", w), account, settings);

    public static Task<string?> UnregisterAsync(MaintenanceWindow w, AppSettings settings) =>
        RunAsync(WindowsPowerShell.Prelude(null) + UnregisterScript(w), null, settings);

    private static async Task<string?> RunAsync(string script, SessionCredential? cred, AppSettings settings)
    {
        string? err = null;
        var ok = false;
        try
        {
            var run = await WindowsPowerShell.RunAsync(script, settings, cred, line =>
            {
                if (line.StartsWith("##OK##", StringComparison.Ordinal)) ok = true;
                else if (line.StartsWith("##ERR##", StringComparison.Ordinal)) err = line[7..];
            }, TimeSpan.FromSeconds(60), CancellationToken.None);
            if (run.StdErr.Trim().Length > 0) Log.Error("Aufgabenplanung stderr: " + run.StdErr.Trim());
        }
        catch (Exception ex)
        {
            Log.Error("Aufgabenplanung", ex);
            return ex.Message.Split('\n')[0].Trim();
        }
        return ok ? null : err ?? "keine Antwort von der Aufgabenplanung";
    }
}
