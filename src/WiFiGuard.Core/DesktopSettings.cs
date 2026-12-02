using System.Text.Json;
using System.Text.Json.Serialization;

namespace WiFiGuard.Core;

public sealed record DesktopSettings
{
    public Guid? AdapterGuid { get; init; }
    public string[] Websites { get; init; } = ["https://www.baidu.com/", "https://www.microsoft.com/"];
    public int IntervalSeconds { get; init; } = 60;
    public int TimeoutSeconds { get; init; } = 5;
    public bool AutomaticRecovery { get; init; } = true;
    public bool StartMonitoring { get; init; } = true;
    public bool RunInBackground { get; init; } = true;
    public bool MinimizeToTray { get; init; }
    public bool StartMinimized { get; init; }
    public bool AutoStart { get; init; }
    public bool Notifications { get; init; } = true;
    public string Theme { get; init; } = "EyeCare";
    public int UiScalePercent { get; init; } = 100;
    public int FontSize { get; init; } = 13;

    public DesktopSettings Validated()
    {
        _ = DesktopThemes.Colors(Theme);
        if (UiScalePercent is < 85 or > 125) throw new InvalidDataException("界面缩放应为 85～125%。");
        if (FontSize is < 12 or > 18) throw new InvalidDataException("字体大小应为 12～18。");
        if (IntervalSeconds is < 10 or > 3600) throw new InvalidDataException("检测间隔应为 10～3600 秒。");
        if (TimeoutSeconds is < 1 or > 30) throw new InvalidDataException("网站超时应为 1～30 秒。");
        if (Websites is null || Websites.Length is < 1 or > 20)
            throw new InvalidDataException("请设置 1～20 个检测网站。");
        if (AdapterGuid == Guid.Empty) throw new InvalidDataException("无线网卡标识无效。");
        var normalized = Websites.Select(NormalizeWebsite).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return this with { Websites = normalized };
    }

    public static string NormalizeWebsite(string input)
    {
        string value = (input ?? "").Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (value.Length > 2048 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || string.IsNullOrWhiteSpace(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidDataException("请输入网址或域名，例如 https://www.baidu.com；不支持账号、密码或 # 片段。");
        return uri.AbsoluteUri;
    }

    public static string PingHost(string input)
    {
        string value = (input ?? "").Trim();
        if (System.Net.IPAddress.TryParse(value, out _)) return value;
        string host = new Uri(NormalizeWebsite(value)).DnsSafeHost;
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new InvalidDataException("请输入可解析的主机名或 IP 地址。");
        return host;
    }

    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
}

public sealed record WebsiteCheck(string Website, bool Reachable, long ElapsedMilliseconds, string Detail);
public interface IWebsiteProbe
{
    Task<WebsiteCheck> CheckAsync(string website, int timeoutSeconds, CancellationToken cancellationToken);
}
public sealed record DesktopActionResult(bool Success, string Message);
public sealed record DesktopCycleResult(IReadOnlyList<WebsiteCheck> Checks, bool Online,
    bool RecoveryAttempted, DesktopActionResult? Recovery, int ConsecutiveOffline = 0,
    OfflineRecoveryStep Step = OfflineRecoveryStep.None, bool MonitoringStopped = false);

public sealed class DesktopMonitorCycle(IWebsiteProbe probe, OfflineRecoveryTracker? tracker = null)
{
    private readonly OfflineRecoveryTracker workflow = tracker ?? new();
    public async Task<DesktopCycleResult> RunAsync(DesktopSettings settings, Func<bool> isMonitoring, Func<bool> canModify,
        Func<OfflineRecoveryStep, Task<DesktopActionResult>> recover, Action<OfflineRecoveryStep>? onRecovery,
        Action? stopMonitoring, CancellationToken cancellationToken)
    {
        settings = settings.Validated();
        using var concurrency = new SemaphoreSlim(4);
        var tasks = settings.Websites.Select(async website =>
        {
            await concurrency.WaitAsync(cancellationToken);
            try { return await probe.CheckAsync(website, settings.TimeoutSeconds, cancellationToken); }
            finally { concurrency.Release(); }
        });
        var results = await Task.WhenAll(tasks);
        cancellationToken.ThrowIfCancellationRequested();
        bool online = results.Any(r => r.Reachable);
        // Manual checks while paused, cancelled checks and obsolete settings never advance the workflow.
        if (!isMonitoring()) return new(results, online, false, null);
        var step = workflow.Observe(online);
        bool stopped = step == OfflineRecoveryStep.StopMonitoringAndOpenWifi;
        if (stopped) stopMonitoring?.Invoke();
        if (online || step == OfflineRecoveryStep.None || !settings.AutomaticRecovery || !canModify())
            return new(results, online, false, null, workflow.ConsecutiveOffline, step, stopped);
        onRecovery?.Invoke(step);
        // A started device operation completes under its own bounded timeout.
        var recovery = await recover(step);
        return new(results, false, true, recovery, workflow.ConsecutiveOffline, step, stopped);
    }
}
