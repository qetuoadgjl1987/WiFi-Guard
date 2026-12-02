namespace WiFiGuard.Core;

public sealed record WifiPhyRadio(uint Index, uint Software, uint Hardware);
public sealed record WifiRadioSnapshot(IReadOnlyList<WifiPhyRadio> Phys)
{
    // Any active PHY means Wi-Fi is still on; mixed/transitioning PHYs must not falsely read as off.
    public bool? On => Phys.Any(p => p.Software == 1 && p.Hardware == 1) ? true :
        Phys.Count > 0 && Phys.All(p => p.Software is 1 or 2 && p.Hardware is 1 or 2) ? false : null;
    public bool HardwareOff => Phys.Count > 0 && Phys.All(p => p.Hardware == 2);
    public bool Matches(bool on) => On == on && Phys.All(p => p.Software == (on ? 1u : 2u));
}
public sealed record RadioChangeResult(bool Confirmed, bool? ActualOn, string Message);
public interface IRadioDevice
{
    Task<WifiRadioSnapshot> ReadAsync(CancellationToken cancellationToken);
    Task WriteAsync(uint phy, bool on, CancellationToken cancellationToken);
}

public sealed class RadioSwitchController(IRadioDevice device, IClock clock, int settleMilliseconds = 5000, int pollMilliseconds = 150)
{
    public async Task<RadioChangeResult> SetAsync(bool on, CancellationToken cancellationToken)
    {
        var before = await device.ReadAsync(cancellationToken);
        if (before.Matches(on)) return new(true, before.On, on ? "Wi-Fi 已打开。" : "Wi-Fi 已关闭。");
        if (on && before.HardwareOff) return new(false, false, "硬件无线开关已关闭，请检查飞行模式或硬件开关。");
        bool requestFailed = false;
        foreach (var phy in before.Phys)
        {
            try { await device.WriteAsync(phy.Index, on, cancellationToken); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { requestFailed = true; }
        }

        long started = clock.Tick;
        WifiRadioSnapshot? observed = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                observed = await device.ReadAsync(cancellationToken);
                if (observed.Matches(on)) return new(true, observed.On, on ? "Wi-Fi 已打开。" : "Wi-Fi 已关闭。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { observed = null; }
            long remaining = settleMilliseconds - (clock.Tick - started);
            if (remaining <= 0) break;
            await clock.Delay(TimeSpan.FromMilliseconds(Math.Min(pollMilliseconds, remaining)), cancellationToken);
        } while (true);
        return new(false, observed?.On, requestFailed ? "无线请求未完成，已重新读取 Windows 状态。" :
            "无线切换仍在同步，将继续读取 Windows 的实际状态。");
    }
}
