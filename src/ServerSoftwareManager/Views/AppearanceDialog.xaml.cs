using System.Windows;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.Views;

public partial class AppearanceDialog : Window
{
    /// <summary>One seasonal theme in the swatch row; IsChecked is bound two-way to its radio button.</summary>
    public sealed class SwatchItem(string key, string name, System.Windows.Media.Brush swatch)
    {
        public string Key { get; } = key;
        public string Name { get; } = name;
        public System.Windows.Media.Brush Swatch { get; } = swatch;
        public bool IsChecked { get; set; }
    }

    private readonly List<SwatchItem> _swatches;

    public AppearanceDialog()
    {
        InitializeComponent();
        var s = ThemeService.Settings;
        // F-19: base theme in the "App-Design" combo; seasonal swatches in their own group with "Keins" first.
        _swatches = new[] { new SwatchItem("none", "Keins", System.Windows.Media.Brushes.Transparent) }
            .Concat(ThemeService.Choices.Where(c => c.Kind != "base")
                .Select(c => new SwatchItem(c.Key, c.Name, c.Swatch) { IsChecked = c.Key == s.Theme }))
            .ToList();
        if (!_swatches.Any(i => i.IsChecked)) _swatches[0].IsChecked = true;
        Swatches.ItemsSource = _swatches;
        var baseKey = s.Theme is "light" or "dim" or "dark" ? s.Theme : "auto";
        BaseTheme.SelectedItem = BaseTheme.Items.Cast<System.Windows.Controls.ComboBoxItem>().First(i => (string)i.Tag == baseKey);
        Seasonal.IsChecked = s.SeasonalThemes;
        Seasons.IsChecked = s.Seasons;
        Holidays.IsChecked = s.Holidays;
        AccentOnly.IsChecked = s.SeasonalAccentOnly;
        Mica.IsChecked = s.Mica;
        if (!ThemeService.MicaSupported)
        {
            Mica.IsEnabled = false;
            MicaHint.Text = "Available from Windows 11 22H2 on.";
        }
        OnSeasonalChanged(this, new RoutedEventArgs());

        var season = ThemeService.Holiday(DateTime.Today) ?? ThemeService.Season(DateTime.Today);
        var name = ThemeService.Palettes.First(p => p.Key == season).Name;
        Preview.Text = $"Heute: {name}";
    }

    private void OnSeasonalChanged(object sender, RoutedEventArgs e)
    {
        if (SeasonalOptions != null) SeasonalOptions.IsEnabled = Seasonal.IsChecked == true;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        ThemeService.Update(new UiSettings
        {
            Theme = _swatches.FirstOrDefault(i => i.IsChecked && i.Key != "none")?.Key
                    ?? (string)((System.Windows.Controls.ComboBoxItem)BaseTheme.SelectedItem).Tag,
            SeasonalThemes = Seasonal.IsChecked == true,
            Seasons = Seasons.IsChecked == true,
            Holidays = Holidays.IsChecked == true,
            SeasonalAccentOnly = AccentOnly.IsChecked == true,
            Mica = Mica.IsChecked == true,
            DetailsExpanded = ThemeService.Settings.DetailsExpanded,
        });
        DialogResult = true;
    }
}
