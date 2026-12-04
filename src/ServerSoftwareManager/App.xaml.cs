using System.Windows;
using System.Windows.Threading;
using ServerSoftwareManager.Services;
using ServerSoftwareManager.ViewModels;
using ServerSoftwareManager.Views;

namespace ServerSoftwareManager;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length > 0 && e.Args[0] == "--self-test")
        {
            // Offline check for tools/check.ps1: no window, exit code only.
            // Exit at once: StartupUri would still open MainWindow, and any dialog would hang a hidden run.
            Environment.Exit(SelfTest.Run());
        }

        // The window opens only without arguments; any other call is the command-line mode, which refuses what it does
        // not know with exit 2 (review M7-01: "-scan" must not open the GUI)
        if (e.Args.Length > 0 && !(e.Args.Length == 2 && e.Args[0] == "--dialog-preview"))
        {
            // M7-01: command-line mode for the Task Scheduler; no window, exit code only (MainWindow is opened in code
            // below, never here: App.xaml has no StartupUri)
            Dialog.Headless = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Dispatcher.InvokeAsync(async () => Shutdown(await RunCliAsync(e.Args)));
            return;
        }

        ThemeService.Initialize();   // Brushes "B.*" vor dem ersten Fenster setzen
        if (e.Args.Length > 1 && e.Args[0] == "--dialog-preview")
        {
            // F-11: renders sample dialogs (demo data) to PNG files for review; no main window, no network
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Environment.Exit(DialogPreview.Render(e.Args[1]));
        }
        base.OnStartup(e);
        SelfUpdate.CleanupOld();   // F-16: files of the previous version
        new MainWindow().Show();
    }

    /// <summary>One command-line run at a time on this PC (all sessions); a second one exits with code 2.</summary>
    private static async Task<int> RunCliAsync(string[] args)
    {
        var o = CliOptions.Parse(args);
        if (o.Error != null)
        {
            Log.Error("Kommandozeile: " + o.Error);
            return CliOptions.ExitNotRun;
        }
        Mutex? mtx = null;
        try
        {
            mtx = new Mutex(false, SelfUpdate.CliMutexName);   // F-16: the updater takes it too
            bool got;
            // A maintenance window waits up to 15 minutes for a scheduled scan to finish instead of being missed (M9-12)
            try { got = mtx.WaitOne(o.WindowId != null ? TimeSpan.FromMinutes(15) : TimeSpan.Zero); } catch (AbandonedMutexException) { got = true; }
            if (!got)
            {
                Log.Error("Kommandozeile: läuft bereits (anderer Aufruf), beendet ohne Arbeit");
                mtx.Dispose();
                mtx = null;
                return CliOptions.ExitNotRun;
            }
            using var vm = new MainViewModel();
            return await vm.RunCliAsync(o);
        }
        catch (Exception ex)
        {
            Log.Error("Kommandozeile abgebrochen", ex);
            return CliOptions.ExitNotRun;
        }
        finally
        {
            if (mtx != null)
            {
                try { mtx.ReleaseMutex(); } catch { /* not owned */ }
                mtx.Dispose();
            }
        }
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unbehandelter Fehler", e.Exception);
        // If the dialog itself fails (e.g. a missing resource), only log: never throw out of the handler (F-11 review)
        try { Dialog.Error(e.Exception.Message, "Fehler"); }
        catch (Exception ex) { Log.Error("Fehlerdialog fehlgeschlagen", ex); }
        e.Handled = true;
    }
}
