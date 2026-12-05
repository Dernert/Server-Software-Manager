using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.Views;

/// <summary>
/// `--dialog-preview <folder>` (F-11): renders the themed dialog with demo data to PNG files, so the look can be
/// reviewed without servers. Names are demo names only (no-real-data rule).
/// </summary>
public static class DialogPreview
{
    public static IReadOnlyList<(string Name, DialogContent Content)> Samples()
    {
        var admin = "This is the computer the tool runs on. Installation here only with admin rights: start the tool with \"Run as administrator\".";
        var apps = new[]
        {
            "7-Zip 22.01 → 26.06", "Microsoft .NET Runtime 8.0.8 → 8.0.34", "ASP.NET Core 8.0.21 → 8.0.34", "ASP.NET Core Runtime 10.0.10 → 10.0.15",
            "Visual C++ 2015-2022 Redistributable 14.36 → 14.52", "Windows Desktop Runtime 8.0.21 → 8.0.34", "Windows Desktop Runtime 10.0.10 → 10.0.15",
            "PowerShell 7.4.1 → 7.6.10", "PuTTY 0.77 → 0.85", "Revo Uninstaller 2.4.1 → 2.7.2", "TreeSize Free 4.6.1 → 4.8.1",
        };
        var lines = apps.Select(a => new ResultLine(DialogTone.Error, admin, a))
            .Append(new ResultLine(DialogTone.Error, "No installer: package locked: virtio-win-gt-x64.msi: not validly signed (not signed) and no approval for unsigned installers",
                "Virtio-win-driver-installer 0.1.271 → 0.1.302"));
        var install = new DialogContent
        {
            Title = "Installation finished",
            Subtitle = ResultGroups.Subtitle(new[] { "SRV-DEMO01" }, 12),
            Tone = DialogTone.Error,
            Pills = new[] { new DialogPill("0 confirmed", DialogTone.Ok), new DialogPill("12 errors", DialogTone.Error), new DialogPill("no restart needed", DialogTone.Neutral) },
            Groups = ResultGroups.Group(lines),
            Notes = new[] { ("Details with MSI error numbers in the log (no log excerpts of the installers).", DialogTone.Neutral) },
            LogPath = Log.TodayFile,
        };
        var mixed = new DialogContent
        {
            Title = "Installation finished",
            Subtitle = ResultGroups.Subtitle(new[] { "SRV-APP01", "SRV-APP02", "SRV-SQL01" }, 6),
            Tone = DialogTone.Warn,
            Pills = new[] { new DialogPill("4 confirmed", DialogTone.Ok), new DialogPill("1 open", DialogTone.Warn), new DialogPill("1 skipped", DialogTone.Neutral), new DialogPill("Restart needed: 1", DialogTone.Warn) },
            Groups = ResultGroups.Group(new[]
            {
                new ResultLine(DialogTone.Ok, "Installed and confirmed by the rescan", "SRV-APP01: Notepad++ 8.6.9 → 8.7.4 · WinRM"),
                new ResultLine(DialogTone.Ok, "Installed and confirmed by the rescan", "SRV-APP02: Notepad++ 8.6.9 → 8.7.4 · WinRM"),
                new ResultLine(DialogTone.Ok, "Installed and confirmed by the rescan", "SRV-APP02: 7-Zip 23.01 → 26.06 · WinRM"),
                new ResultLine(DialogTone.Ok, "Installed and confirmed by the rescan", "SRV-SQL01: 7-Zip 23.01 → 26.06 · PsExec"),
                new ResultLine(DialogTone.Warn, "Installer reports success, the rescan does not show the target version (yet)", "SRV-SQL01: Java 8 Update 401 → 8 Update 431 · rescan: 8.0.4010"),
                new ResultLine(DialogTone.Neutral, "Skipped: less than 2 GB free on C:", "SRV-APP01: SQL Server Management Studio 20.1 → 20.2"),
            }),
            Notes = new[] { ("Restart required (not triggered): SRV-SQL01", DialogTone.Warn) },
        };
        var ask = new DialogContent
        {
            Title = "Remove server?",
            Text = "SRV-TEST03 disappears from the list. The history stays.",
            Tone = DialogTone.Question,
            Yes = "Entfernen",
        };
        var info = new DialogContent
        {
            Title = "Nothing to install",
            Text = "No outdated software selected. First select rows with status \"Update\" or run \"Check for updates\".",
            Tone = DialogTone.Info,
        };
        return new[] { ("install-errors", install), ("install-mixed", mixed), ("question", ask), ("info", info) };
    }

    /// <summary>Renders every sample in the current theme; returns 0, or 1 when a sample failed.</summary>
    public static int Render(string folder)
    {
        Directory.CreateDirectory(folder);
        var rc = 0;
        var windows = Samples().Select(s => (s.Name, Make: (Func<Window>)(() => new MessageDialog(s.Content))))
            .Append(("input", () => new InputDialog("Mark as unwanted", "Reason (shown in the table and the report):", _ => null)))
            .Append(("credentials", () => new CredentialDialog(null)))
            .Append(("appearance", () => new AppearanceDialog()))
            .Append(("plan-window", () => new PlanWindowDialog(new List<PlanServerRow>   // M9-11
            {
                new() { Server = "SRV-APP01", Items = new() { new WindowItem { Name = "7-Zip", From = "24.08", To = "24.09" }, new WindowItem { Name = "Notepad++", From = "8.6.9", To = "8.7.1" } },
                        Updates = new() { new WindowUpdate { Kb = "KB5044281" }, new WindowUpdate { Kb = "KB5044089" } } },
                new() { Server = "SRV-FS01", Items = new() { new WindowItem { Name = "Google Chrome", From = "130.0.6723.117", To = "131.0.6778.86" } },
                        Problem = "Not planned: PuTTY: not in the repo – “Download” first" },
                new() { Server = "SRV-WEB01", Items = new(), Problem = "Operating system unknown: scan first (server documentation on)" },
            })));
        foreach (var (name, make) in windows)
        {
            try
            {
                var dlg = make();
                dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                dlg.ShowActivated = false;
                dlg.Show();
                dlg.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);   // layout and bindings done
                var root = (FrameworkElement)dlg.Content;
                var dpi = VisualTreeHelper.GetDpi(dlg);
                var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
                    96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
                var bg = new DrawingVisual();
                using (var dc = bg.RenderOpen()) dc.DrawRectangle(dlg.Background is SolidColorBrush b && b.Color.A > 0 ? b : (Brush)Application.Current.Resources["B.Surface"], null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                bmp.Render(bg);
                bmp.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(Path.Combine(folder, name + ".png"))) enc.Save(fs);
                dlg.Close();
            }
            catch (Exception ex)
            {
                Log.Error("Dialog preview " + name, ex);
                rc = 1;
            }
        }
        return rc;
    }
}
