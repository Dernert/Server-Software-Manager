using System.Windows;
using ServerSoftwareManager.Services;

namespace ServerSoftwareManager.Views;

public partial class AppearanceDialog : Window
{
    public AppearanceDialog()
    {
        InitializeComponent();
        var s = ThemeService.Settings;
        // Fest gewählte Saison (Farbkreis) zählt hier als "Automatisch"; der Dialog setzt wieder ein Basis-Theme.
        (s.Theme switch { "light" => Light, "dim" => Dim, "dark" => Dark, _ => Auto }).IsChecked = true;
        Seasonal.IsChecked = s.SeasonalThemes;
        Seasons.IsChecked = s.Seasons;
        Holidays.IsChecked = s.Holidays;
        AccentOnly.IsChecked = s.SeasonalAccentOnly;
        Mica.IsChecked = s.Mica;
        if (!ThemeService.MicaSupported)
        {
            Mica.IsEnabled = false;
            MicaHint.Text = "Erst ab Windows 11 22H2 verfügbar.";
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
            Theme = Light.IsChecked == true ? "light" : Dim.IsChecked == true ? "dim" : Dark.IsChecked == true ? "dark" : "auto",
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
