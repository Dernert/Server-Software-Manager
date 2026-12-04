using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using ServerSoftwareManager.Models;

namespace ServerSoftwareManager.Converters;

public sealed class StatusBrushConverter : IValueConverter
{
    private static SolidColorBrush B(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static readonly SolidColorBrush Green = B("#3B9B4A");
    private static readonly SolidColorBrush Amber = B("#E0A21B");
    private static readonly SolidColorBrush Red = B("#D64545");
    private static readonly SolidColorBrush Blue = B("#378ADD");
    private static readonly SolidColorBrush Gray = B("#B4B2A9");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ServerStatus.WinRm => Green,
        ServerStatus.RpcSmb => Amber,
        ServerStatus.Limited or ServerStatus.Offline => Red,
        ServerStatus.Checking => Blue,
        _ => Gray,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool? → "offen" / "zu" / "–".</summary>
public sealed class PortTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        true => "offen",
        false => "zu",
        _ => "–",
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>null → Collapsed, sonst Visible. Mit ConverterParameter=Invert umgekehrt.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var isNull = value == null || (value is string s && s.Length == 0);
        if ("Invert".Equals(parameter)) isNull = !isNull;
        return isNull ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>DateTime? → "dd.MM.yyyy HH:mm" oder "–".</summary>
public sealed class DateTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is DateTime d ? d.ToString("dd.MM.yyyy HH:mm", CultureInfo.GetCultureInfo("de-DE")) : "–";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
