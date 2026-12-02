using System.Windows;
using System.Windows.Media;
using WiFiGuard.Core;

namespace WiFiGuard.Desktop;

internal static class ThemeManager
{
    public static void Apply(string theme)
    {
        foreach (var (name, value) in DesktopThemes.Colors(theme))
            System.Windows.Application.Current.Resources[name] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
    }
    public static Brush Brush(string key) => (Brush)System.Windows.Application.Current.FindResource(key);
}
