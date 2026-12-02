using System.Text.Json;
using WiFiGuard.Core;
using Xunit;

namespace WiFiGuard.Tests;

public class OfflineWorkflowTests
{
    private sealed class Probe : IWebsiteProbe
    {
        public bool Online;
        public Task<WebsiteCheck> CheckAsync(string site, int timeoutSeconds, CancellationToken cancellationToken) =>
            Task.FromResult(new WebsiteCheck(site, Online, 1, "test"));
    }
    private sealed class Device : IWifiRecoveryDevice
    {
        public List<string> Calls { get; } = [];
        public bool FailRadio;
        public Task EnableAdapterAsync() { Calls.Add("enable"); return Task.CompletedTask; }
        public Task RestartAdapterAsync() { Calls.Add("restart"); return Task.CompletedTask; }
        public Task TurnRadioOnAsync() { Calls.Add("open"); if (FailRadio) throw new IOException(); return Task.CompletedTask; }
        public Task ReconnectAsync() { Calls.Add("connect"); return Task.CompletedTask; }
    }

    [Fact]
    public async Task ThreeOfflineRoundsOpenThenRestartThenStopAndOpenWithoutFurtherActions()
    {
        var probe = new Probe(); var tracker = new OfflineRecoveryTracker(); var device = new Device();
        var cycle = new DesktopMonitorCycle(probe, tracker);
        bool monitoring = true; var steps = new List<OfflineRecoveryStep>();
        async Task<DesktopCycleResult> Check() => await cycle.RunAsync(new(), () => monitoring, () => true,
            step => { steps.Add(step); if (step == OfflineRecoveryStep.StopMonitoringAndOpenWifi) Assert.False(monitoring); return new WifiRecoverySequence(device).RunAsync(step); },
            null, () => monitoring = false, default);
        var first = await Check(); Assert.Equal(1, first.ConsecutiveOffline);
        Assert.Equal(new[] { "enable", "open", "connect" }, device.Calls); device.Calls.Clear();
        var second = await Check(); Assert.Equal(2, second.ConsecutiveOffline);
        Assert.Equal(new[] { "enable", "restart", "enable", "open", "connect" }, device.Calls); device.Calls.Clear();
        var third = await Check(); Assert.True(third.MonitoringStopped); Assert.Equal(3, third.ConsecutiveOffline);
        Assert.Equal(new[] { "enable", "open", "connect" }, device.Calls); Assert.False(monitoring);
        device.Calls.Clear(); await Check(); Assert.Empty(device.Calls);
        monitoring = true; await Check(); Assert.Empty(device.Calls); // A stale scheduler cannot bypass the three-round cap.
        Assert.Equal(new[] { OfflineRecoveryStep.OpenWifi, OfflineRecoveryStep.RestartAdapter, OfflineRecoveryStep.StopMonitoringAndOpenWifi }, steps);
    }

    [Fact]
    public async Task OnlineRoundResetsTheNextRecoveryToOpeningOnly()
    {
        var probe = new Probe(); var tracker = new OfflineRecoveryTracker(); var cycle = new DesktopMonitorCycle(probe, tracker);
        Task<DesktopCycleResult> Check() => cycle.RunAsync(new(), () => true, () => true,
            _ => Task.FromResult(new DesktopActionResult(true, "test")), null, null, default);
        await Check(); await Check(); probe.Online = true;
        var online = await Check(); Assert.Equal(0, online.ConsecutiveOffline); Assert.False(online.RecoveryAttempted);
        probe.Online = false; Assert.Equal(OfflineRecoveryStep.OpenWifi, (await Check()).Step);
    }

    [Fact]
    public async Task FailedRecoveryDoesNotSkipTheThirdRoundStop()
    {
        var tracker = new OfflineRecoveryTracker(); var cycle = new DesktopMonitorCycle(new Probe(), tracker);
        bool monitoring = true; var device = new Device { FailRadio = true };
        Task<DesktopCycleResult> Check() => cycle.RunAsync(new(), () => monitoring, () => true,
            step => new WifiRecoverySequence(device).RunAsync(step), null, () => monitoring = false, default);
        Assert.False((await Check()).Recovery!.Success); Assert.False((await Check()).Recovery!.Success);
        var third = await Check(); Assert.True(third.MonitoringStopped); Assert.False(third.Recovery!.Success); Assert.False(monitoring);
        Assert.Equal(1, device.Calls.Count(c => c == "restart"));
    }

    [Theory]
    [InlineData(false, true)] [InlineData(true, false)]
    public async Task ThirdRoundStillStopsWithoutInventingAnOpenWhenRecoveryDisabledOrUnauthorized(bool automatic, bool permission)
    {
        var cycle = new DesktopMonitorCycle(new Probe()); bool monitoring = true;
        Task<DesktopCycleResult> Check() => cycle.RunAsync(new() { AutomaticRecovery = automatic }, () => monitoring, () => permission,
            _ => throw new InvalidOperationException("must not modify"), null, () => monitoring = false, default);
        await Check(); await Check(); var result = await Check();
        Assert.True(result.MonitoringStopped); Assert.False(result.RecoveryAttempted); Assert.Null(result.Recovery); Assert.False(monitoring);
    }

    [Fact]
    public async Task PausedAndObsoleteChecksDoNotAdvanceOrClearTheWorkflow()
    {
        var tracker = new OfflineRecoveryTracker(); tracker.Observe(false);
        var probe = new Probe(); var cycle = new DesktopMonitorCycle(probe, tracker);
        foreach (bool online in new[] { false, true })
        {
            probe.Online = online;
            var result = await cycle.RunAsync(new(), () => false, () => true,
                _ => throw new InvalidOperationException(), null, () => throw new InvalidOperationException(), default);
            Assert.False(result.RecoveryAttempted); Assert.Equal(1, tracker.ConsecutiveOffline);
        }
        tracker.Reset(); Assert.Equal(OfflineRecoveryStep.OpenWifi, tracker.Observe(false));
    }

    [Fact]
    public async Task CancelledRoundDoesNotAdvanceTheCounter()
    {
        var tracker = new OfflineRecoveryTracker(); tracker.Observe(false);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DesktopMonitorCycle(new Probe(), tracker).RunAsync(
            new(), () => true, () => true, _ => throw new InvalidOperationException(), null, null, cancellation.Token));
        Assert.Equal(1, tracker.ConsecutiveOffline);
    }

    [Fact]
    public void OldSettingsUseNormalScaleAndSongFontSizeAndNewSettingsRoundTrip()
    {
        var old = JsonSerializer.Deserialize<DesktopSettings>("{}", DesktopSettings.Json)!.Validated();
        Assert.Equal(100, old.UiScalePercent); Assert.Equal(13, old.FontSize);
        var changed = old with { UiScalePercent = 125, FontSize = 18 };
        var restored = JsonSerializer.Deserialize<DesktopSettings>(JsonSerializer.Serialize(changed, DesktopSettings.Json), DesktopSettings.Json)!.Validated();
        Assert.Equal(125, restored.UiScalePercent); Assert.Equal(18, restored.FontSize);
    }

    [Theory]
    [InlineData(84, 13)] [InlineData(126, 13)] [InlineData(100, 11)] [InlineData(100, 19)]
    public void InvalidAppearanceSettingsAreRejected(int scale, int font) =>
        Assert.Throws<InvalidDataException>(() => new DesktopSettings { UiScalePercent = scale, FontSize = font }.Validated());
}
