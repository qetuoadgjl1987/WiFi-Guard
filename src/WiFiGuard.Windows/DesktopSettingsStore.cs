using System.Text.Json;
using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed class DesktopSettingsStore(string? path = null)
{
    public string FilePath { get; } = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WiFiGuard", "desktop-settings.json");
    public DesktopSettings Load() => !File.Exists(FilePath) ? new() :
        (JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(FilePath), DesktopSettings.Json)
            ?? throw new InvalidDataException("设置文件为空。")).Validated();
    public void Save(DesktopSettings settings)
    {
        settings = settings.Validated();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        string temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(settings, DesktopSettings.Json));
            File.Move(temporary, FilePath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
