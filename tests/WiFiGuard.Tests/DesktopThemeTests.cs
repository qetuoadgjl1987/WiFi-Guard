using System.Globalization;
using System.Text.Json;
using WiFiGuard.Core;
using Xunit;

namespace WiFiGuard.Tests;

public class DesktopThemeTests
{
    [Theory]
    [InlineData("EyeCare")]
    [InlineData("Light")]
    [InlineData("Dark")]
    public void ThemesCoverAllSurfacesWithReadableText(string theme)
    {
        var colors = DesktopThemes.Colors(theme);
        Assert.Equal(23, colors.Count);
        Assert.All(DesktopThemes.Colors("EyeCare").Keys, key => Assert.True(colors.ContainsKey(key)));
        Assert.All(colors.Values, color => Assert.Matches("^#[0-9A-F]{6}$", color));
        foreach (string surface in new[] { "CanvasBrush", "PanelBrush", "InsetBrush", "ButtonBrush", "NetworkBrush" })
        {
            Assert.True(Contrast(colors["TextBrush"], colors[surface]) >= 4.5, $"Unreadable text on {surface} in {theme}");
            Assert.True(Contrast(colors["MutedBrush"], colors[surface]) >= 4.5, $"Unreadable muted text on {surface} in {theme}");
        }
        Assert.True(Contrast(colors["AccentTextBrush"], colors["AccentBrush"]) >= 4.5);
        Assert.True(Contrast(colors["PermissionTextBrush"], colors["PermissionBackgroundBrush"]) >= 4.5);
        Assert.True(Contrast(colors["ScrollThumbBrush"], colors["ScrollTrackBrush"]) >= 3);
        Assert.Equal(theme, new DesktopSettings { Theme = theme }.Validated().Theme);
    }

    [Fact]
    public void OldSettingsDefaultToEyeCareAndThemeSurvivesJsonRoundTrip()
    {
        var legacy = JsonSerializer.Deserialize<DesktopSettings>("{\"intervalSeconds\":120}", DesktopSettings.Json)!.Validated();
        Assert.Equal("EyeCare", legacy.Theme); Assert.Equal(120, legacy.IntervalSeconds);
        foreach (var choice in DesktopThemes.Choices)
        {
            var settings = legacy with { Theme = choice.Key };
            var loaded = JsonSerializer.Deserialize<DesktopSettings>(JsonSerializer.Serialize(settings, DesktopSettings.Json), DesktopSettings.Json)!.Validated();
            Assert.Equal(choice.Key, loaded.Theme);
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData(null)]
    public void InvalidThemeIsRejectedBeforeSaving(string? theme) =>
        Assert.Throws<InvalidDataException>(() => new DesktopSettings { Theme = theme! }.Validated());

    private static double Contrast(string a, string b)
    {
        static double Luminance(string hex)
        {
            double Channel(int offset)
            {
                double value = int.Parse(hex.AsSpan(offset, 2), NumberStyles.HexNumber) / 255d;
                return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4);
            }
            return .2126 * Channel(1) + .7152 * Channel(3) + .0722 * Channel(5);
        }
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }
}
