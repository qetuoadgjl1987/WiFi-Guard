using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using WiFiGuard.Core;
using WiFiGuard.Windows;
using Xunit;

namespace WiFiGuard.Tests;

public class DesktopTests
{
    [Theory]
    [InlineData("www.baidu.com", "https://www.baidu.com/")]
    [InlineData(" https://example.com/test?q=1 ", "https://example.com/test?q=1")]
    [InlineData("http://example.com", "http://example.com/")]
    public void WebsiteInputsNormalizeWithoutDiscardingPaths(string input, string expected) =>
        Assert.Equal(expected, DesktopSettings.NormalizeWebsite(input));

    [Theory]
    [InlineData("")]
    [InlineData("ftp://example.com")]
    [InlineData("https://user:password@example.com/")]
    [InlineData("https://example.com/#fragment")]
    [InlineData("not a domain")]
    public void UnsafeOrInvalidWebsitesAreRejected(string input) =>
        Assert.Throws<InvalidDataException>(() => DesktopSettings.NormalizeWebsite(input));

    [Theory]
    [InlineData("https://example.com/path", "example.com")]
    [InlineData("www.baidu.com", "www.baidu.com")]
    [InlineData("1.1.1.1", "1.1.1.1")]
    [InlineData("::1", "::1")]
    public void PingAcceptsUrlsHostsAndAddresses(string input, string expected) =>
        Assert.Equal(expected, DesktopSettings.PingHost(input));

    [Fact] public void DefaultsEnableRequestedBackgroundAndAutomaticRecovery()
    {
        var settings = new DesktopSettings().Validated();
        Assert.True(settings.RunInBackground); Assert.True(settings.StartMonitoring); Assert.True(settings.AutomaticRecovery);
        Assert.False(settings.AutoStart); Assert.Equal(60, settings.IntervalSeconds);
        Assert.Equal(2, settings.Websites.Length);
    }

    [Fact] public void NormalizedDuplicateWebsitesDoNotCreateDuplicateRequests()
    {
        var settings = new DesktopSettings { Websites = ["www.baidu.com", "https://www.baidu.com/"] }.Validated();
        Assert.Single(settings.Websites);
    }

    [Theory]
    [InlineData(9, 5)] [InlineData(3601, 5)] [InlineData(60, 0)] [InlineData(60, 31)]
    public void SettingsRejectInvalidIntervalsBeforeNetworkWork(int interval, int timeout) =>
        Assert.Throws<InvalidDataException>(() => new DesktopSettings { IntervalSeconds = interval, TimeoutSeconds = timeout }.Validated());

    [Fact] public void EmptyWebsiteListCannotTriggerVacuousOfflineRecovery() =>
        Assert.Throws<InvalidDataException>(() => new DesktopSettings { Websites = [] }.Validated());

    [Fact] public void SettingsPersistAllBehaviorOptionsAndFailOnCorruption()
    {
        string path = Path.Combine(Path.GetTempPath(), "WiFiGuardTests", Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            var store = new DesktopSettingsStore(path);
            var settings = new DesktopSettings
            {
                AdapterGuid = Guid.NewGuid(), Websites = ["https://example.com/check"], IntervalSeconds = 120, TimeoutSeconds = 7,
                AutomaticRecovery = false, AutoStart = true, StartMonitoring = false, RunInBackground = false,
                MinimizeToTray = true, StartMinimized = true, Notifications = false, Theme = "Dark", UiScalePercent = 115, FontSize = 16
            };
            store.Save(settings);
            Assert.Equal(JsonSerializer.Serialize(settings, DesktopSettings.Json), JsonSerializer.Serialize(store.Load(), DesktopSettings.Json));
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
            File.WriteAllText(path, "{broken");
            Assert.Throws<JsonException>(() => store.Load());
            Assert.Equal("{broken", File.ReadAllText(path));
        }
        finally { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact] public void StartupTaskUsesExactExecutableCurrentUserAndNoStoredPassword()
    {
        string executable = @"C:\Program Files\WiFiGuard & Tools\WiFiGuard.exe";
        const string sid = "S-1-5-21-123-456-789-1001";
        var xml = XDocument.Parse(AutoStartManager.BuildTaskXml(executable, sid));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal(executable, Assert.Single(xml.Descendants(ns + "Command")).Value);
        Assert.Equal("--startup", Assert.Single(xml.Descendants(ns + "Arguments")).Value);
        Assert.All(xml.Descendants(ns + "UserId"), u => Assert.Equal(sid, u.Value));
        Assert.Equal("HighestAvailable", Assert.Single(xml.Descendants(ns + "RunLevel")).Value);
        Assert.Equal("InteractiveToken", Assert.Single(xml.Descendants(ns + "LogonType")).Value);
        Assert.Equal("PT0S", Assert.Single(xml.Descendants(ns + "ExecutionTimeLimit")).Value);
        Assert.Empty(xml.Descendants(ns + "Password"));
    }

    [Fact] public void NativeWifiNetworkLayoutMatchesWindowsSdk() => Assert.Equal(628, DesktopWifi.NetworkStructureSize);

    private sealed class Probe(Func<string, CancellationToken, Task<bool>> result) : IWebsiteProbe
    {
        public async Task<WebsiteCheck> CheckAsync(string website, int timeoutSeconds, CancellationToken cancellationToken) =>
            new(website, await result(website, cancellationToken), 20, "test");
    }
    private static DesktopSettings ThreeSites => new() { Websites = ["https://one.example/", "https://two.example/", "https://three.example/"] };

    [Fact] public async Task OneReachableWebsitePreventsRecoveryEvenWhenOthersFail()
    {
        var cycle = new DesktopMonitorCycle(new Probe((site, _) => Task.FromResult(site.Contains("two"))));
        var result = await cycle.RunAsync(ThreeSites, () => true, () => true, _ => throw new InvalidOperationException(), null, null, default);
        Assert.True(result.Online); Assert.False(result.RecoveryAttempted); Assert.Equal(3, result.Checks.Count);
    }

    [Fact] public async Task AllWebsitesFailTriggersExactlyOneRecoveryWithNotificationFirst()
    {
        var order = new List<string>();
        var cycle = new DesktopMonitorCycle(new Probe((_, _) => Task.FromResult(false)));
        var result = await cycle.RunAsync(ThreeSites, () => true, () => true,
            step => { Assert.Equal(OfflineRecoveryStep.OpenWifi, step); order.Add("recover"); return Task.FromResult(new DesktopActionResult(true, "opened")); },
            _ => order.Add("notify"), null, default);
        Assert.False(result.Online); Assert.True(result.RecoveryAttempted); Assert.True(result.Recovery!.Success);
        Assert.Equal(new[] { "notify", "recover" }, order);
    }

    [Theory] [InlineData(false, true)] [InlineData(true, false)] [InlineData(false, false)]
    public async Task PausedUnprivilegedOrDisabledAutomaticModeNeverRecovers(bool auto, bool permission)
    {
        var cycle = new DesktopMonitorCycle(new Probe((_, _) => Task.FromResult(false)));
        var result = await cycle.RunAsync(ThreeSites with { AutomaticRecovery = auto }, () => true, () => permission,
            _ => throw new InvalidOperationException(), null, null, default);
        Assert.False(result.RecoveryAttempted);
    }

    [Fact] public async Task CancellationAfterChecksCannotStartRecovery()
    {
        using var cancellation = new CancellationTokenSource();
        var cycle = new DesktopMonitorCycle(new Probe((_, _) => { cancellation.Cancel(); return Task.FromResult(false); }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle.RunAsync(ThreeSites, () => true, () => true,
            _ => throw new InvalidOperationException(), null, null, cancellation.Token));
    }

    [Fact] public async Task EmptyListRejectedBeforeAnyProbeOrRecovery()
    {
        var cycle = new DesktopMonitorCycle(new Probe((_, _) => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<InvalidDataException>(() => cycle.RunAsync(new() { Websites = [] }, () => true, () => true,
            _ => throw new InvalidOperationException(), null, null, default));
    }

    [Fact] public async Task ProbeConcurrencyIsBoundedAndAllCustomSitesAreChecked()
    {
        int concurrent = 0, peak = 0, calls = 0;
        var probe = new Probe(async (_, ct) =>
        {
            int active = Interlocked.Increment(ref concurrent); Interlocked.Increment(ref calls);
            int previous;
            do { previous = peak; } while (active > previous && Interlocked.CompareExchange(ref peak, active, previous) != previous);
            await Task.Delay(25, ct); Interlocked.Decrement(ref concurrent); return true;
        });
        var settings = new DesktopSettings { Websites = Enumerable.Range(0, 12).Select(i => $"https://site{i}.example/").ToArray() };
        var result = await new DesktopMonitorCycle(probe).RunAsync(settings, () => true, () => true,
            _ => throw new InvalidOperationException(), null, null, default);
        Assert.Equal(12, calls); Assert.InRange(peak, 2, 4); Assert.Equal(12, result.Checks.Count);
    }

    private sealed class Device : IWifiRecoveryDevice
    {
        public List<string> Calls { get; } = [];
        public bool RestartFails, RadioFails;
        public Task EnableAdapterAsync() { Calls.Add("enable"); return Task.CompletedTask; }
        public Task RestartAdapterAsync() { Calls.Add("restart"); if (RestartFails) throw new IOException(); return Task.CompletedTask; }
        public Task TurnRadioOnAsync() { Calls.Add("radio-on"); if (RadioFails) throw new IOException(); return Task.CompletedTask; }
        public Task ReconnectAsync() { Calls.Add("connect"); return Task.CompletedTask; }
    }
    [Fact] public async Task RecoveryEnablesRestartsAndExplicitlyTurnsWifiBackOn()
    {
        var device = new Device(); var result = await new WifiRecoverySequence(device).RunAsync();
        Assert.True(result.Success);
        Assert.Equal(new[] { "enable", "restart", "enable", "radio-on", "connect" }, device.Calls);
    }
    [Fact] public async Task RestartFailureStillAttemptsToLeaveWifiOn()
    {
        var device = new Device { RestartFails = true }; var result = await new WifiRecoverySequence(device).RunAsync();
        Assert.False(result.Success);
        Assert.Equal(new[] { "enable", "restart", "enable", "radio-on", "connect" }, device.Calls);
    }
    [Fact] public async Task HardwareRadioFailureDoesNotClaimWifiWasOpened()
    {
        var device = new Device { RadioFails = true }; var result = await new WifiRecoverySequence(device).RunAsync();
        Assert.False(result.Success); Assert.DoesNotContain("connect", device.Calls);
        Assert.Contains("未能重新打开", result.Message);
    }

    private sealed class HttpHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(cancellationToken);
    }
    [Theory] [InlineData(200)] [InlineData(301)] [InlineData(403)] [InlineData(500)]
    public async Task HttpResponseProvesWebsiteReachabilityRegardlessOfPageError(int status)
    {
        using var probe = new WebsiteProbe(new HttpHandler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))));
        var result = await probe.CheckAsync("https://example.com/", 1, default);
        Assert.True(result.Reachable); Assert.Contains(status.ToString(), result.Detail);
    }
    [Fact] public async Task WebsiteCancellationPropagatesInsteadOfBecomingOffline()
    {
        using var ct = new CancellationTokenSource();
        using var probe = new WebsiteProbe(new HttpHandler(async token => { ct.Cancel(); await Task.Delay(Timeout.Infinite, token); return new(); }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe.CheckAsync("https://example.com/", 1, ct.Token));
    }
    [Fact] public async Task HttpNetworkFailureIsDisplayedPerWebsite()
    {
        using var probe = new WebsiteProbe(new HttpHandler(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError)));
        var result = await probe.CheckAsync("https://example.com/", 1, default);
        Assert.False(result.Reachable); Assert.Equal("域名解析失败", result.Detail);
    }
}
