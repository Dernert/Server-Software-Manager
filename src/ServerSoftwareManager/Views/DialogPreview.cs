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
        var admin = "Das ist der Rechner, auf dem das Tool läuft. Installation hier nur mit Adminrechten: Tool per \"Als Administrator ausführen\" starten.";
        var apps = new[]
        {
            "7-Zip 22.01 → 26.06", "Microsoft .NET Runtime 8.0.8 → 8.0.34", "ASP.NET Core 8.0.21 → 8.0.34", "ASP.NET Core Runtime 10.0.10 → 10.0.15",
            "Visual C++ 2015-2022 Redistributable 14.36 → 14.52", "Windows Desktop Runtime 8.0.21 → 8.0.34", "Windows Desktop Runtime 10.0.10 → 10.0.15",
            "PowerShell 7.4.1 → 7.6.10", "PuTTY 0.77 → 0.85", "Revo Uninstaller 2.4.1 → 2.7.2", "TreeSize Free 4.6.1 → 4.8.1",
        };
        var lines = apps.Select(a => new ResultLine(DialogTone.Error, admin, a))
            .Append(new ResultLine(DialogTone.Error, "Kein Installer: Paket gesperrt: virtio-win-gt-x64.msi: nicht gültig signiert (nicht signiert) und keine Freigabe für unsignierte Installer",
                "Virtio-win-driver-installer 0.1.271 → 0.1.302"));
        var install = new DialogContent
        {
            Title = "Installation abgeschlossen",
            Subtitle = ResultGroups.Subtitle(new[] { "SRV-DEMO01" }, 12),
            Tone = DialogTone.Error,
            Pills = new[] { new DialogPill("0 bestätigt", DialogTone.Ok), new DialogPill("12 Fehler", DialogTone.Error), new DialogPill("kein Neustart nötig", DialogTone.Neutral) },
            Groups = ResultGroups.Group(lines),
            Notes = new[] { ("Details mit MSI-Fehlernummern im Log (keine Log-Auszüge der Installer).", DialogTone.Neutral) },
            LogPath = Log.TodayFile,
        };
        var mixed = new DialogContent
        {
            Title = "Installation abgeschlossen",
            Subtitle = ResultGroups.Subtitle(new[] { "SRV-APP01", "SRV-APP02", "SRV-SQL01" }, 6),
            Tone = DialogTone.Warn,
            Pills = new[] { new DialogPill("4 bestätigt", DialogTone.Ok), new DialogPill("1 offen", DialogTone.Warn), new DialogPill("1 übersprungen", DialogTone.Neutral), new DialogPill("Neustart nötig: 1", DialogTone.Warn) },
            Groups = ResultGroups.Group(new[]
            {
                new ResultLine(DialogTone.Ok, "Installiert und vom Neuscan bestätigt", "SRV-APP01: Notepad++ 8.6.9 → 8.7.4 · WinRM"),
                new ResultLine(DialogTone.Ok, "Installiert und vom Neuscan bestätigt", "SRV-APP02: Notepad++ 8.6.9 → 8.7.4 · WinRM"),
                new ResultLine(DialogTone.Ok, "Installiert und vom Neuscan bestätigt", "SRV-APP02: 7-Zip 23.01 → 26.06 · WinRM"),
                new ResultLine(DialogTone.Ok, "Installiert und vom Neuscan bestätigt", "SRV-SQL01: 7-Zip 23.01 → 26.06 · PsExec"),
                new ResultLine(DialogTone.Warn, "Installer meldet Erfolg, der Neuscan zeigt die Zielversion (noch) nicht", "SRV-SQL01: Java 8 Update 401 → 8 Update 431 · Neuscan: 8.0.4010"),
                new ResultLine(DialogTone.Neutral, "Übersprungen: weniger als 2 GB frei auf C:", "SRV-APP01: SQL Server Management Studio 20.1 → 20.2"),
            }),
            Notes = new[] { ("Neustart erforderlich (nicht ausgelöst): SRV-SQL01", DialogTone.Warn) },
        };
        var ask = new DialogContent
        {
            Title = "Server entfernen?",
            Text = "SRV-TEST03 verschwindet aus der Liste. Der Verlauf bleibt.",
            Tone = DialogTone.Question,
            Yes = "Entfernen",
        };
        var info = new DialogContent
        {
            Title = "Nichts zu installieren",
            Text = "Keine veraltete Software ausgewählt. Erst Zeilen mit Status \"Update\" markieren oder \"Updates prüfen\".",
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
            .Append(("input", () => new InputDialog("Als unerwünscht markieren", "Grund (erscheint in Tabelle und Report):", _ => null)))
            .Append(("credentials", () => new CredentialDialog(null)))
            .Append(("appearance", () => new AppearanceDialog()))
            .Append(("plan-window", () => new PlanWindowDialog(new List<PlanServerRow>   // M9-11
            {
                new() { Server = "SRV-APP01", Items = new() { new WindowItem { Name = "7-Zip", From = "24.08", To = "24.09" }, new WindowItem { Name = "Notepad++", From = "8.6.9", To = "8.7.1" } },
                        Updates = new() { new WindowUpdate { Kb = "KB5044281" }, new WindowUpdate { Kb = "KB5044089" } } },
                new() { Server = "SRV-FS01", Items = new() { new WindowItem { Name = "Google Chrome", From = "130.0.6723.117", To = "131.0.6778.86" } },
                        Problem = "Nicht geplant: PuTTY: nicht im Repo – erst „Herunterladen“" },
                new() { Server = "SRV-WEB01", Items = new(), Problem = "Betriebssystem unbekannt: erst scannen (Serverdoku an)" },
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
                Log.Error("Dialog-Vorschau " + name, ex);
                rc = 1;
            }
        }
        return rc;
    }
}
