using WiFiGuard.Core;
using Xunit;

namespace WiFiGuard.Tests;

public class RadioSwitchTests
{
    private static WifiRadioSnapshot State(bool on) => new([new(0, on ? 1u : 2u, 1)]);

    private sealed class Clock : IClock
    {
        public long Tick { get; private set; }
        public DateTimeOffset Utc => DateTimeOffset.UnixEpoch.AddMilliseconds(Tick);
        public Action? OnDelay { get; init; }
        public Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Tick += (long)delay.TotalMilliseconds;
            OnDelay?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class Device(Func<int, WifiRadioSnapshot> read) : IRadioDevice
    {
        public int Reads { get; private set; }
        public List<(uint Phy, bool On)> Writes { get; } = [];
        public Action<uint>? OnWrite { get; init; }
        public Task<WifiRadioSnapshot> ReadAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(read(++Reads));
        }
        public Task WriteAsync(uint phy, bool on, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Writes.Add((phy, on)); OnWrite?.Invoke(phy);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedWindowsStateWaitsForActualTransition(bool desired)
    {
        var clock = new Clock();
        var device = new Device(read => State(read < 4 ? !desired : desired));
        var result = await new RadioSwitchController(device, clock).SetAsync(desired, default);
        Assert.True(result.Confirmed); Assert.Equal(desired, result.ActualOn);
        Assert.Equal(new[] { (0u, desired) }, device.Writes);
        Assert.Equal(4, device.Reads); Assert.Equal(300, clock.Tick);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlreadyCorrectStateDoesNotWrite(bool desired)
    {
        var device = new Device(_ => State(desired));
        var result = await new RadioSwitchController(device, new Clock()).SetAsync(desired, default);
        Assert.True(result.Confirmed); Assert.Equal(desired, result.ActualOn);
        Assert.Empty(device.Writes); Assert.Equal(1, device.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutReturnsObservedStateWithoutInventingRequestedState(bool actual)
    {
        var clock = new Clock(); var device = new Device(_ => State(actual));
        var result = await new RadioSwitchController(device, clock, 500, 150).SetAsync(!actual, default);
        Assert.False(result.Confirmed); Assert.Equal(actual, result.ActualOn);
        Assert.Equal(500, clock.Tick); Assert.Equal(6, device.Reads);
    }

    [Fact]
    public async Task RequestErrorStillReadsActualOffStateRatherThanRollingBackToOn()
    {
        var device = new Device(read => State(read == 1)) { OnWrite = _ => throw new IOException("driver response lost") };
        var result = await new RadioSwitchController(device, new Clock()).SetAsync(false, default);
        Assert.True(result.Confirmed); Assert.False(result.ActualOn); Assert.Equal(2, device.Reads);
    }

    [Fact]
    public async Task FailedReadAfterRequestReturnsUnknownInsteadOfStaleOnState()
    {
        var device = new Device(read => read == 1 ? State(true) : throw new IOException("temporarily unavailable"));
        var clock = new Clock();
        var result = await new RadioSwitchController(device, clock, 300).SetAsync(false, default);
        Assert.False(result.Confirmed); Assert.Null(result.ActualOn); Assert.Equal(300, clock.Tick);
    }

    [Fact]
    public async Task TemporaryReadFailureCanStillSettleSuccessfully()
    {
        var device = new Device(read => read switch { 1 => State(true), 2 => throw new IOException(), _ => State(false) });
        var result = await new RadioSwitchController(device, new Clock()).SetAsync(false, default);
        Assert.True(result.Confirmed); Assert.False(result.ActualOn);
    }

    [Fact]
    public async Task HardwareSwitchOffCannotBeEnabledBySoftware()
    {
        var device = new Device(_ => new([new(0, 2, 2)]));
        var result = await new RadioSwitchController(device, new Clock()).SetAsync(true, default);
        Assert.False(result.Confirmed); Assert.False(result.ActualOn); Assert.Empty(device.Writes);
    }

    [Fact]
    public async Task EveryPhyIsChangedEvenIfOneRequestFails()
    {
        var device = new Device(read => read == 1 ? new([new(0, 1, 1), new(1, 1, 1)]) :
            new([new(0, 2, 1), new(1, 2, 1)]))
        { OnWrite = phy => { if (phy == 0) throw new UnauthorizedAccessException(); } };
        var result = await new RadioSwitchController(device, new Clock()).SetAsync(false, default);
        Assert.Equal(new[] { (0u, false), (1u, false) }, device.Writes);
        Assert.True(result.Confirmed); Assert.False(result.ActualOn);
    }

    [Fact]
    public void MixedPhysStayOnUntilLastActiveRadioTurnsOff()
    {
        var mixed = new WifiRadioSnapshot([new(0, 2, 1), new(1, 1, 1)]);
        Assert.True(mixed.On); Assert.False(mixed.Matches(false)); Assert.False(mixed.Matches(true));
        Assert.False(new WifiRadioSnapshot([new(0, 2, 1), new(1, 1, 2)]).On);
        Assert.Null(new WifiRadioSnapshot([new(0, 0, 1)]).On);
        Assert.Null(new WifiRadioSnapshot([]).On);
    }

    [Fact]
    public async Task CancellingDuringPollingStopsFurtherReadsAndWrites()
    {
        using var cancellation = new CancellationTokenSource();
        var device = new Device(_ => State(true));
        var clock = new Clock { OnDelay = cancellation.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new RadioSwitchController(device, clock).SetAsync(false, cancellation.Token));
        Assert.Equal(2, device.Reads); Assert.Single(device.Writes);
    }
}
