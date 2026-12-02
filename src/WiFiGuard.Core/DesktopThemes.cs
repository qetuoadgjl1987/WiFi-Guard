namespace WiFiGuard.Core;

public sealed record DesktopThemeChoice(string Key, string Label);
public static class DesktopThemes
{
    public static IReadOnlyList<DesktopThemeChoice> Choices { get; } =
        [new("EyeCare", "护眼模式"), new("Light", "浅色模式"), new("Dark", "深色模式")];
    private static readonly string[] Keys =
    [
        "CanvasBrush", "PanelBrush", "InsetBrush", "BorderBrush", "TextBrush", "MutedBrush", "AccentBrush", "AccentTextBrush",
        "WarningBrush", "ButtonBrush", "BrandBrush", "BadgeBrush", "NetworkBrush", "SelectionBrush", "SwitchOffBrush",
        "SwitchKnobBrush", "SwitchOnBrush", "SwitchOnKnobBrush", "PermissionBackgroundBrush", "PermissionTextBrush",
        "ScrollTrackBrush", "ScrollThumbBrush", "ScrollHoverBrush"
    ];
    public static IReadOnlyDictionary<string, string> Colors(string theme)
    {
        string[] values = theme switch
        {
            "EyeCare" => ["#101B17", "#192820", "#122019", "#304539", "#DFE8DC", "#9FB39F", "#B6D692", "#19261A",
                "#E2BA7D", "#283C2F", "#2D4533", "#263A2D", "#203328", "#547347", "#465547", "#DDE5D8",
                "#9FBF7B", "#18271A", "#443B25", "#E8D5A3", "#122019", "#637D69", "#9FBF7B"],
            "Light" => ["#F2F4F7", "#FFFFFF", "#F5F7FA", "#D8DFE8", "#202B3A", "#58677B", "#286C4B", "#FFFFFF",
                "#925916", "#E9EEF4", "#E2EDE6", "#E4EFE8", "#F0F4F7", "#BFD8CB", "#7A8796", "#FFFFFF",
                "#347D56", "#FFFFFF", "#FFF0D2", "#704C15", "#E9EEF4", "#758497", "#286C4B"],
            "Dark" => ["#17191D", "#22252C", "#1C1F25", "#393E48", "#E3E6EB", "#A4ACBA", "#9DBBF0", "#182334",
                "#E7BD83", "#303641", "#313E55", "#2D3546", "#2A2F39", "#526B91", "#565C66", "#E2E6EC",
                "#91AED6", "#14233C", "#463B2B", "#E8D4AF", "#1C1F25", "#68768C", "#9DBBF0"],
            _ => throw new InvalidDataException("主题无效，请选择护眼、浅色或深色模式。")
        };
        return Keys.Zip(values).ToDictionary(pair => pair.First, pair => pair.Second);
    }
}
