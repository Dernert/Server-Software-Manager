using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace ServerSoftwareManager.Services;

/// <summary>Darstellung, nur für diesen PC (data\ui.json, wird beim Update nicht überschrieben).</summary>
public sealed class UiSettings
{
    /// <summary>auto | light | dim | dark | spring | summer | autumn | winter | christmas | easter | halloween</summary>
    public string Theme { get; set; } = "auto";

    /// <summary>Saisonale Themes automatisch nach Datum.</summary>
    public bool SeasonalThemes { get; set; } = true;

    /// <summary>Jahreszeiten (Frühling, Sommer, Herbst, Winter).</summary>
    public bool Seasons { get; set; } = true;

    /// <summary>Feiertage (Weihnachten, Ostern, Halloween); haben Vorrang vor den Jahreszeiten.</summary>
    public bool Holidays { get; set; } = true;

    /// <summary>Saison nur als Akzentfarbe und Deko, Grundfarben vom Basis-Theme.</summary>
    public bool SeasonalAccentOnly { get; set; }

    /// <summary>Windows-11-Hintergrund "Mica" (ab Build 22621). Fensterfläche und Navigation leicht durchscheinend.</summary>
    public bool Mica { get; set; }

    /// <summary>Eckdaten im Serverkopf ausgeklappt.</summary>
    public bool DetailsExpanded { get; set; }

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "data", "ui.json");

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(FilePath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new UiSettings();
        }
        catch (Exception ex)
        {
            Log.Error("ui.json nicht lesbar, nutze Standard", ex);
        }
        return new UiSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Log.Error("ui.json nicht schreibbar", ex);
        }
    }
}

public sealed record ThemePalette(string Key, string Name, bool IsDark, string Kind, string[] Colors)
{
    public Color this[string name] => (Color)ColorConverter.ConvertFromString(Colors[Array.IndexOf(ThemeService.Keys, name)]);
}

public sealed record ThemeChoice(string Key, string Name, Brush Swatch, string Kind);

/// <summary>Theme-Wechsel zur Laufzeit: setzt die Brushes "B.*" in den App-Ressourcen (DynamicResource).</summary>
public static class ThemeService
{
    public static readonly string[] Keys =
    {
        "Bg", "Surface", "Surface2", "Border", "Text", "Muted", "Accent", "AccentStrong", "OnAccent", "AccentSoft",
        "Nav", "NavText", "NavActive", "NavActiveText", "Title", "TitleText", "TitleMuted", "TitleBorder", "TitleInput",
        "Input", "Sel", "OkBg", "OkFg", "WarnBg", "WarnFg", "ErrBg", "ErrFg", "NeuBg", "NeuFg",
        "DotOk", "DotWarn", "DotErr", "DotNeu", "Control",
    };

    // Reihenfolge wie Keys. Kontrast Text/Hintergrund mindestens 4,5:1.
    public static readonly IReadOnlyList<ThemePalette> Palettes = new[]
    {
        new ThemePalette("light", "Hell", false, "base", new[] { "#F3F3F3", "#FFFFFF", "#F9F9F9", "#E5E5E5", "#1A1A1A", "#5D5D5D", "#005FB8", "#003E92", "#FFFFFF", "#E3EEF9", "#F3F3F3", "#1A1A1A", "#EAEAEA", "#1A1A1A", "#F3F3F3", "#1A1A1A", "#5D5D5D", "#E5E5E5", "#FFFFFF", "#FFFFFF", "#EBEBEB", "#DFF6DD", "#0F7B0F", "#FFF4CE", "#9D5D00", "#FDE7E9", "#C42B1C", "#F3F3F3", "#5D5D5D", "#0F7B0F", "#C78500", "#C42B1C", "#8A8A8A", "#8A8A8A" }),
        new ThemePalette("dim", "Leicht dunkel", true, "base", new[] { "#2C2C2C", "#383838", "#3E3E3E", "#474747", "#FFFFFF", "#C5C5C5", "#60CDFF", "#99EBFF", "#000000", "#24414E", "#2C2C2C", "#FFFFFF", "#383838", "#FFFFFF", "#2C2C2C", "#FFFFFF", "#BDBDBD", "#474747", "#383838", "#3E3E3E", "#444444", "#22412A", "#7FD677", "#4A3C1E", "#FCE100", "#4B2D2C", "#FFA5AE", "#3E3E3E", "#C5C5C5", "#6CCB5F", "#FCE100", "#FF99A4", "#A0A0A0", "#9A9A9A" }),
        new ThemePalette("dark", "Dunkel", true, "base", new[] { "#202020", "#2D2D2D", "#333333", "#3A3A3A", "#FFFFFF", "#C5C5C5", "#60CDFF", "#99EBFF", "#000000", "#1E3A47", "#202020", "#FFFFFF", "#2D2D2D", "#FFFFFF", "#202020", "#FFFFFF", "#B5B5B5", "#3A3A3A", "#2D2D2D", "#323232", "#383838", "#193A1F", "#6CCB5F", "#433519", "#FCE100", "#442726", "#FF99A4", "#333333", "#C5C5C5", "#6CCB5F", "#FCE100", "#FF99A4", "#9D9D9D", "#9A9A9A" }),
        new ThemePalette("spring", "Frühling", false, "season", new[] { "#F6FAF4", "#FFFFFF", "#EEF5EB", "#DAE5D4", "#1F2A22", "#55624F", "#2F7D4F", "#24653F", "#FFFFFF", "#E2F1E6", "#F0F7EC", "#26331F", "#DCEED3", "#1E4A2C", "#FFFFFF", "#1F2A22", "#55624F", "#DAE5D4", "#F4F8F2", "#FFFFFF", "#EAF5E6", "#E3F2DF", "#2C6326", "#FBEFD3", "#7F4D00", "#FBE6EA", "#A0283E", "#EFF1EA", "#4E5547", "#3E9A4A", "#E0A52E", "#D64F6A", "#A9B0A2", "#C3D0BC" }),
        new ThemePalette("summer", "Sommer", false, "season", new[] { "#FFFAF1", "#FFFFFF", "#FFF3DE", "#EFE0C2", "#2A2216", "#665740", "#0A7BA0", "#076384", "#FFFFFF", "#E1F2F8", "#FFF6E6", "#3A2E1A", "#DDF0F7", "#075872", "#FFFFFF", "#2A2216", "#665740", "#EFE0C2", "#FFF8EC", "#FFFFFF", "#E8F5FA", "#E4F3E6", "#1D6533", "#FCEBCB", "#7E4500", "#FBE5E3", "#A0271F", "#F2EEE6", "#575043", "#2E9A4B", "#E39A12", "#D3433A", "#B0A898", "#E0CDA6" }),
        new ThemePalette("autumn", "Herbst", false, "season", new[] { "#FAF6F1", "#FFFFFF", "#F5ECE2", "#E6D8C8", "#2B1F17", "#6A5747", "#B0501A", "#913F10", "#FFFFFF", "#F8E6D8", "#3B2A20", "#F2E7DC", "#57392A", "#FFD7B0", "#3B2A20", "#F6ECE2", "#D1BEAD", "#57402F", "#4A3426", "#FFFFFF", "#FBECDF", "#E5F1E2", "#2A5F24", "#FBE9CC", "#7C4300", "#FAE3E0", "#9C2A1E", "#F1EAE2", "#574A3F", "#4A9A3E", "#D98E1E", "#C8402D", "#AA9C8E", "#D6C2AE" }),
        new ThemePalette("winter", "Winter", false, "season", new[] { "#F2F5F9", "#FFFFFF", "#ECF1F7", "#D8E1EB", "#18212B", "#52606F", "#2D5F99", "#224B7A", "#FFFFFF", "#E2ECF7", "#E8EFF7", "#1F2C3A", "#D3E2F3", "#1A3E66", "#1E3550", "#EEF3F9", "#B8C8DA", "#2E4A6A", "#28425F", "#FFFFFF", "#E5EEF8", "#E3F1E8", "#1C6236", "#FBEED6", "#7D4700", "#FAE6E8", "#A02737", "#ECEFF3", "#4A5260", "#2F9455", "#D79A22", "#D0434F", "#A0A9B5", "#C3CEDB" }),
        new ThemePalette("christmas", "Weihnachten", false, "holiday", new[] { "#FAF6F0", "#FFFFFF", "#F5EEE4", "#E7DCCD", "#2A1F1B", "#6A5A50", "#B3261E", "#951D17", "#FFFFFF", "#F8E4E1", "#17402F", "#EFE8DC", "#245A42", "#FFFFFF", "#17402F", "#F6F0E6", "#C4D6CA", "#2B5C46", "#1F4D39", "#FFFFFF", "#FBEDEA", "#E3F1E7", "#1D6236", "#FBEBCF", "#7E4600", "#FAE3E1", "#9C221B", "#F0EAE1", "#594B42", "#2E8B57", "#D4A12A", "#C8372D", "#A79C90", "#D9CBB8" }),
        new ThemePalette("easter", "Ostern", false, "holiday", new[] { "#FAF9F4", "#FFFFFF", "#F2F5EC", "#E1E6D6", "#23262A", "#5A6155", "#6E54BE", "#5A43A3", "#FFFFFF", "#EEE9FA", "#EEF5E5", "#2E3A24", "#DCEBC9", "#22301A", "#F4F0FB", "#2B2440", "#5E5675", "#E2DAF1", "#FFFFFF", "#FFFFFF", "#F3EFFC", "#E3F2DF", "#2C6326", "#FBEFD3", "#7F4D00", "#FBE6EA", "#A0283E", "#EFF1EA", "#4E5547", "#4FA84A", "#E2A93A", "#D64F6A", "#A9B0A2", "#CDD5C2" }),
        new ThemePalette("halloween", "Halloween", true, "holiday", new[] { "#15111A", "#1F1A24", "#28212F", "#3A3142", "#F1E9E2", "#B6A9BA", "#F0892A", "#FFA758", "#1C0F04", "#3A2716", "#1A1520", "#E6DDE6", "#3A2716", "#FFB46B", "#1A1520", "#F1E9E2", "#B6A9BA", "#3A3142", "#241E2A", "#1A1520", "#2E2219", "#1E3324", "#93D7A4", "#40290F", "#FFC175", "#401A1F", "#F7A0A8", "#2C2533", "#C4B8C8", "#4CB86C", "#F0892A", "#E5566A", "#7A6E80", "#4A3F54" }),
    };

    public static UiSettings Settings { get; private set; } = new();

    /// <summary>Aktuell angezeigtes Theme (nach Automatik und Saison).</summary>
    public static ThemePalette Current { get; private set; } = Palettes[0];
    public static bool IsDark { get; private set; }
    public static event Action? Changed;

    /// <summary>Mica gibt es ab Windows 11 22H2 (Build 22621).</summary>
    public static bool MicaSupported => Environment.OSVersion.Version.Major >= 10 && Environment.OSVersion.Version.Build >= 22621;
    public static bool UseMica { get; private set; }

    public static IReadOnlyList<ThemeChoice> Choices { get; } = Palettes.Select(p =>
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        g.GradientStops.Add(new GradientStop(p["Bg"], 0.5));
        g.GradientStops.Add(new GradientStop(p["Accent"], 0.5));
        g.Freeze();
        return new ThemeChoice(p.Key, p.Name, g, p.Kind);
    }).ToList();

    private static ThemePalette Get(string key) => Palettes.FirstOrDefault(p => p.Key == key) ?? Palettes[0];

    public static void Initialize()
    {
        Settings = UiSettings.Load();
        try
        {
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && Settings.Theme == "auto")
                    Application.Current?.Dispatcher.BeginInvoke(Apply);
            };
        }
        catch (Exception ex)
        {
            Log.Error("SystemEvents nicht verfügbar", ex);
        }
        // Titelleiste jedes Fensters passend einfärben
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is Window w) ApplyTitleBar(w);
        }));
        Apply();
    }

    /// <summary>Fest gewähltes Theme (Farbkreise). Ein Basis-Theme schaltet die Saison-Automatik ab.</summary>
    public static void Choose(string key)
    {
        Settings.Theme = key;
        if (Get(key).Kind == "base") Settings.SeasonalThemes = false;
        Settings.Save();
        Apply();
    }

    public static void Update(UiSettings s)
    {
        Settings = s;
        Settings.Save();
        Apply();
    }

    /// <summary>Windows-Einstellung "App-Modus" (nur lesen).</summary>
    public static bool WindowsPrefersDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------- Saison ----------

    public static DateTime EasterSunday(int year)
    {
        // Gauß/Meeus (gregorianisch)
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4;
        int f = (b + 8) / 25, g = (b - f + 1) / 3, h = (19 * a + b - d - g + 15) % 30;
        int i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7, m = (a + 11 * h + 22 * l) / 451;
        int month = (h + l - 7 * m + 114) / 31, day = (h + l - 7 * m + 114) % 31 + 1;
        return new DateTime(year, month, day);
    }

    public static string? Holiday(DateTime date)
    {
        var d = date.Date;
        if (d.Month == 12 && d.Day <= 26) return "christmas";
        if (d.Month == 10 && d.Day >= 24) return "halloween";
        var easter = EasterSunday(d.Year);
        if (d >= easter.AddDays(-3) && d <= easter.AddDays(1)) return "easter";
        return null;
    }

    /// <summary>Meteorologisch grob nach Tag-und-Nacht-Gleiche/Sonnenwende.</summary>
    public static string Season(DateTime date)
    {
        var md = date.Month * 100 + date.Day;
        return md switch
        {
            >= 320 and <= 620 => "spring",
            >= 621 and <= 922 => "summer",
            >= 923 and <= 1220 => "autumn",
            _ => "winter",
        };
    }

    /// <summary>Basis-Theme, Saison (oder null) und ob die Saison voll oder nur als Akzent wirkt.</summary>
    public static (ThemePalette Basis, ThemePalette? Season, bool Full) Resolve(UiSettings s, DateTime date, bool windowsDark)
    {
        var chosen = s.Theme == "auto" ? (windowsDark ? "dark" : "light") : s.Theme;
        var basis = Get(chosen);
        if (basis.Kind != "base") return (basis, null, true);     // fest gewählte Saison
        if (!s.SeasonalThemes) return (basis, null, true);

        var key = (s.Holidays ? Holiday(date) : null) ?? (s.Seasons ? Season(date) : null);
        if (key == null) return (basis, null, true);
        var season = Get(key);
        // Dunkle Basis + helle Saison: nur Deko, damit es abends nicht plötzlich hell wird
        var full = !s.SeasonalAccentOnly && (!basis.IsDark || season.IsDark);
        return (basis, season, full);
    }

    public static void Apply()
    {
        var app = Application.Current;
        if (app == null) return;
        var (basis, season, full) = Resolve(Settings, DateTime.Today, WindowsPrefersDark());

        var pal = season != null && full ? season : basis;
        var colors = (string[])pal.Colors.Clone();
        if (season != null && !full && !basis.IsDark)
            foreach (var k in new[] { "Accent", "AccentStrong", "OnAccent", "AccentSoft", "Sel" })   // nur Akzent
                colors[Array.IndexOf(Keys, k)] = season.Colors[Array.IndexOf(Keys, k)];

        UseMica = Settings.Mica && MicaSupported;
        for (var i = 0; i < Keys.Length; i++)
        {
            var c = (Color)ColorConverter.ConvertFromString(colors[i]);
            if (UseMica)   // Mica scheint durch Fensterfläche, Titelzeile und Navigation; Karten bleiben deckend
                c.A = Keys[i] switch { "Bg" => 0x00, "Nav" or "Title" => 0xB4, "TitleInput" => 0xD0, _ => c.A };
            var b = new SolidColorBrush(c);
            b.Freeze();
            app.Resources["B." + Keys[i]] = b;
        }

        // Content layer (Windows 11 style): halfway between window background and card surface,
        // semi-transparent under Mica. Derived, so the palette arrays keep their shape.
        var bg = (Color)ColorConverter.ConvertFromString(colors[Array.IndexOf(Keys, "Bg")]);
        var sf = (Color)ColorConverter.ConvertFromString(colors[Array.IndexOf(Keys, "Surface")]);
        var layer = Color.FromArgb(UseMica ? (byte)0x80 : (byte)0xFF,
            (byte)((bg.R + sf.R) / 2), (byte)((bg.G + sf.G) / 2), (byte)((bg.B + sf.B) / 2));
        var lb = new SolidColorBrush(layer);
        lb.Freeze();
        app.Resources["B.Layer"] = lb;

        var decorKey = (season ?? (pal.Kind != "base" ? pal : null))?.Key;
        app.Resources["Theme.Decor"] = decorKey != null && app.TryFindResource("Decor." + decorKey) is ImageSource img ? img : null;
        app.Resources["Theme.Label"] = season == null
            ? pal.Name + (Settings.Theme == "auto" ? " (wie Windows)" : "")
            : $"{basis.Name} · {season.Name}" + (full ? "" : " (Deko)");

        Current = pal;
        IsDark = pal.IsDark;
        foreach (Window w in app.Windows) ApplyTitleBar(w);
        Changed?.Invoke();
    }

    // ---------- Titelleiste (DWM, nur dieses Fenster) ----------

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_FRAMECHANGED = 0x0020;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    /// <summary>Caption and text colors exist from Windows 11 / Server 2025 (build 22000) on.</summary>
    private static bool CaptionColorSupported => Environment.OSVersion.Version.Build >= 22000;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_NONE = 1, DWMSBT_MAINWINDOW = 2;
    private const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);

    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    public static void ApplyTitleBar(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            // Mica färbt sich nach diesem Schalter; ohne Mica richtet er sich nach der Titelzeile
            var dark = IsDark || (!UseMica && Current["Title"].R + Current["Title"].G + Current["Title"].B < 300) ? 1 : 0;
            // Builds before 18985 (Server 2019 = 17763) know the attribute only under its old number 19
            if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref dark, sizeof(int));

            if (MicaSupported)
            {
                // Mica: Rahmen in den Client-Bereich ziehen, WPF-Hintergrund durchsichtig
                var src = HwndSource.FromHwnd(hwnd);
                if (src?.CompositionTarget != null)
                    src.CompositionTarget.BackgroundColor = UseMica ? Colors.Transparent : Current["Bg"];
                var m = UseMica ? new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 } : new Margins();
                DwmExtendFrameIntoClientArea(hwnd, ref m);
                var backdrop = UseMica ? DWMSBT_MAINWINDOW : DWMSBT_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
            }

            // Windows 11: Farbe der Titelleiste wie die eigene Titelzeile (unter Windows 10 ohne Wirkung); bei Mica Systemfarbe
            var caption = UseMica ? DWMWA_COLOR_DEFAULT : ColorRef(Current["Title"]);
            var text = UseMica ? DWMWA_COLOR_DEFAULT : ColorRef(((SolidColorBrush)Application.Current.Resources["B.TitleText"]).Color);
            if (CaptionColorSupported)
            {
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
                DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
            }

            // DWM does not repaint the frame of a visible window by itself (white bar at start, F-01)
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        catch (Exception ex)
        {
            Log.Error("Titelleiste nicht einfärbbar", ex);
        }
    }
}
