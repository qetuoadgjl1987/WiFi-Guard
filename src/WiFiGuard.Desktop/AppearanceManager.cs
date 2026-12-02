using System.Windows;
using System.Windows.Media;
using WiFiGuard.Core;

namespace WiFiGuard.Desktop;

internal static class AppearanceManager
{
    public static void Apply(DesktopSettings settings)
    {
        var resources = System.Windows.Application.Current.Resources;
        foreach (int size in new[] { 10, 11, 12, 13, 14, 16, 17, 18, 20, 21, 25, 27 })
            resources["Font" + size] = size * settings.FontSize / 13d;
        double scale = settings.UiScalePercent / 100d;
        resources["UiScaleTransform"] = new ScaleTransform(scale, scale);
        double rowScale = Math.Max(1, settings.FontSize / 13d);
        double networkRow = Math.Ceiling(84 * rowScale), websiteRow = Math.Ceiling(62 * rowScale);
        resources["NetworkRowHeight"] = networkRow;
        resources["NetworkViewportMaxHeight"] = 5 * networkRow;
        resources["WebsiteRowHeight"] = websiteRow;
        resources["WebsiteViewportMaxHeight"] = 5 * websiteRow;
    }

    public static void SizeWindow(Window window, double width, double height, int percent)
    {
        double scale = percent / 100d;
        var area = SystemParameters.WorkArea;
        window.MinWidth = Math.Min(width * .75 * scale, area.Width * .95);
        window.MinHeight = Math.Min(height * .7 * scale, area.Height * .95);
        window.Width = Math.Min(width * scale, area.Width * .95);
        window.Height = Math.Min(height * scale, area.Height * .95);
    }
}
