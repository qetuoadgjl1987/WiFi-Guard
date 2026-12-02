using System.Text.Json;
using System.Text.Json.Serialization;

namespace WiFiGuard.Core;

public sealed record GuardOptions
{
    public required Guid AdapterGuid { get; init; }
    public required string DeviceId { get; init; }
    public string Mode { get; init; } = "Observe";
    public int PollIntervalSeconds { get; init; } = 15;
    public int FailureThreshold { get; init; } = 3;
    public int MinimumFaultDurationSeconds { get; init; } = 45;
    public int ScanTimeoutSeconds { get; init; } = 10;
    public int StartupGraceSeconds { get; init; } = 60;
    public int ResumeGraceSeconds { get; init; } = 60;
    public int ConnectionGraceSeconds { get; init; } = 60;
    public int DriverEventWindowSeconds { get; init; } = 120;
    public int CommandTimeoutSeconds { get; init; } = 30;
    public int VerifyTimeoutSeconds { get; init; } = 60;
    public int RecoveryCooldownSeconds { get; init; } = 300;
    public int MaxRestartsPerHour { get; init; } = 3;
    public string[] HttpsTargets { get; init; } = ["https://www.microsoft.com/", "https://www.baidu.com/"];
    [JsonIgnore] public AdapterIdentity Identity => new(AdapterGuid, DeviceId);

    public void Validate()
    {
        if (AdapterGuid == Guid.Empty || string.IsNullOrWhiteSpace(DeviceId) || DeviceId.Length > 512)
            throw new InvalidDataException("配置缺少有效的 GUID / PnP 设备身份。");
        if (Mode != "Observe") throw new InvalidDataException("配置默认模式必须是 Observe；自动恢复只能通过显式命令开启。");
        Check(PollIntervalSeconds, 15, 300, nameof(PollIntervalSeconds));
        Check(FailureThreshold, 3, 20, nameof(FailureThreshold));
        Check(MinimumFaultDurationSeconds, 45, 1800, nameof(MinimumFaultDurationSeconds));
        Check(ScanTimeoutSeconds, 1, 30, nameof(ScanTimeoutSeconds));
        Check(StartupGraceSeconds, 60, 1800, nameof(StartupGraceSeconds));
        Check(ResumeGraceSeconds, 60, 1800, nameof(ResumeGraceSeconds));
        Check(ConnectionGraceSeconds, 60, 600, nameof(ConnectionGraceSeconds));
        Check(DriverEventWindowSeconds, 1, 120, nameof(DriverEventWindowSeconds));
        Check(CommandTimeoutSeconds, 1, 60, nameof(CommandTimeoutSeconds));
        Check(VerifyTimeoutSeconds, 10, 180, nameof(VerifyTimeoutSeconds));
        Check(RecoveryCooldownSeconds, 300, 86400, nameof(RecoveryCooldownSeconds));
        Check(MaxRestartsPerHour, 1, 3, nameof(MaxRestartsPerHour));
        if (HttpsTargets is null || HttpsTargets.Length > 2) throw new InvalidDataException("最多配置两个 HTTPS 目标。");
        foreach (var target in HttpsTargets)
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) || target.Length > 2048)
                throw new InvalidDataException("探测目标必须是无用户凭据的 HTTPS URL。");
    }
    private static void Check(int value, int min, int max, string field)
    {
        if (value < min || value > max) throw new InvalidDataException($"{field} 必须位于 {min}～{max}。");
    }
    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = false,
        WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };
    public static GuardOptions Parse(string json)
    {
        var result = JsonSerializer.Deserialize<GuardOptions>(json, Json) ?? throw new InvalidDataException("配置为空。");
        result.Validate();
        return result;
    }
}
