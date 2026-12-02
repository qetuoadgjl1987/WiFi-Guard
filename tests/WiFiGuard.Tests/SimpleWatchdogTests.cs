using WiFiGuard.Core;
using Xunit;

namespace WiFiGuard.Tests;

public class SimpleWatchdogTests
{
    private sealed class Internet(params bool[] results) : IInternetCheck
    {
        private readonly Queue<bool> remaining = new(results);
        public int Calls;
        public Action? AfterCheck;
        public Task<bool> IsOnlineAsync(CancellationToken cancellationToken)
        {
            Calls++;
            AfterCheck?.Invoke();
            return Task.FromResult(remaining.Dequeue());
        }
    }
    private sealed class Clock(Action? afterDelay = null) : IClock
    {
        public List<TimeSpan> Delays { get; } = [];
        public long Tick { get; private set; }
        public DateTimeOffset Utc => DateTimeOffset.UnixEpoch.AddMilliseconds(Tick);
        public Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            Delays.Add(delay);
            Tick += (long)delay.TotalMilliseconds;
            afterDelay?.Invoke();
            return Task.CompletedTask;
        }
    }

    [Fact] public async Task OnlineDoesNotRestart()
    {
        int restarts = 0;
        var guard = new SimpleWatchdog(new Internet(true), _ =>
        { restarts++; return Task.FromResult(new SimpleRestartResult(true, "done")); }, new Clock(), _ => { });
        var result = await guard.CheckOnceAsync(true, default);
        Assert.True(result.Online);
        Assert.False(result.Restarted);
        Assert.Equal(0, restarts);
    }

    [Fact] public async Task FirstOfflineCheckImmediatelyRestartsWithoutOldFaultEvidence()
    {
        int restarts = 0;
        var messages = new List<string>();
        var guard = new SimpleWatchdog(new Internet(false), _ =>
        { restarts++; return Task.FromResult(new SimpleRestartResult(true, "重启命令完成")); }, new Clock(), messages.Add);
        var result = await guard.CheckOnceAsync(true, default);
        Assert.False(result.Online);
        Assert.True(result.Restarted);
        Assert.False(result.Stop);
        Assert.Equal(1, restarts);
        Assert.DoesNotContain(messages, m => m.Contains("网络正常"));
    }

    [Fact] public async Task ReadOnlyCheckCannotRestartWhenOffline()
    {
        var guard = new SimpleWatchdog(new Internet(false), _ => throw new InvalidOperationException("Must not restart"),
            new Clock(), _ => { });
        var result = await guard.CheckOnceAsync(false, default);
        Assert.False(result.Online);
        Assert.False(result.Restarted);
    }

    [Fact] public async Task CancellationAfterProbePreventsRestart()
    {
        using var cancellation = new CancellationTokenSource();
        var probe = new Internet(false) { AfterCheck = cancellation.Cancel };
        var guard = new SimpleWatchdog(probe, _ => throw new InvalidOperationException("Must not restart"), new Clock(), _ => { });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => guard.CheckOnceAsync(true, cancellation.Token));
    }

    [Fact] public async Task EachOfflineCycleRestartsOnceAndWaitsFullInterval()
    {
        using var cancellation = new CancellationTokenSource();
        int waits = 0, restarts = 0;
        var clock = new Clock(() => { if (++waits == 3) cancellation.Cancel(); });
        var probe = new Internet(false, false, false);
        var guard = new SimpleWatchdog(probe, _ =>
        { Assert.Equal(restarts, waits); restarts++; return Task.FromResult(new SimpleRestartResult(true, "done")); }, clock, _ => { });
        await guard.RunAsync(cancellation.Token);
        Assert.Equal(3, restarts);
        Assert.Equal(3, probe.Calls);
        Assert.All(clock.Delays, d => Assert.Equal(TimeSpan.FromSeconds(60), d));
    }

    [Fact] public async Task NextCycleChecksInternetAgainInsteadOfAssumingRecovery()
    {
        using var cancellation = new CancellationTokenSource();
        int waits = 0, restarts = 0;
        var clock = new Clock(() => { if (++waits == 2) cancellation.Cancel(); });
        var probe = new Internet(false, true);
        var messages = new List<string>();
        var guard = new SimpleWatchdog(probe, _ =>
        { restarts++; return Task.FromResult(new SimpleRestartResult(true, "done")); }, clock, messages.Add, 120);
        await guard.RunAsync(cancellation.Token);
        Assert.Equal(2, probe.Calls);
        Assert.Equal(1, restarts);
        Assert.All(clock.Delays, d => Assert.Equal(TimeSpan.FromSeconds(120), d));
        Assert.Equal("网络正常。", messages[^1]);
    }

    [Fact] public async Task RestartFailureStopsWithoutRetryingOrWaiting()
    {
        var clock = new Clock();
        int calls = 0;
        var guard = new SimpleWatchdog(new Internet(false), _ =>
        { calls++; return Task.FromResult(new SimpleRestartResult(false, "failed")); }, clock, _ => { });
        Assert.False(await guard.RunAsync(default));
        Assert.Equal(1, calls);
        Assert.Empty(clock.Delays);
    }

    [Fact] public void DefaultEntryUsesSimpleSixtySecondLoop()
    {
        Assert.True(SimpleArguments.Handles([]));
        var args = SimpleArguments.Parse([]);
        Assert.Equal(60, args.IntervalSeconds);
        Assert.False(args.CheckOnly);
        Assert.Null(args.Adapter);
    }

    [Fact] public void ElevationKeepsSelectedAdapterAndInterval()
    {
        Guid target = Guid.NewGuid();
        var original = SimpleArguments.Parse(["--interval", "120"]);
        var elevated = SimpleArguments.Parse(original.ElevatedArguments(target));
        Assert.Equal(target, elevated.Adapter);
        Assert.Equal(120, elevated.IntervalSeconds);
        Assert.False(elevated.CheckOnly);
    }

    [Fact] public void CheckFlagSelectsReadOnlySingleCheck()
    {
        Assert.True(SimpleArguments.Handles(["--check"]));
        Assert.True(SimpleArguments.Parse(["--check"]).CheckOnly);
    }

    [Theory]
    [InlineData("--interval", "0")]
    [InlineData("--interval", "9")]
    [InlineData("--interval", "3601")]
    [InlineData("--interval", "x")]
    [InlineData("--interval")]
    [InlineData("--check", "--check")]
    [InlineData("--adapter", "invalid")]
    [InlineData("start", "--unknown")]
    public void InvalidSimpleArgumentsFailBeforeNetworkActions(params string[] args) =>
        Assert.Throws<ArgumentException>(() => SimpleArguments.Parse(args));
}
