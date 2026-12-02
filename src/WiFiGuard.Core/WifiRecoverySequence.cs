namespace WiFiGuard.Core;

public interface IWifiRecoveryDevice
{
    Task EnableAdapterAsync();
    Task RestartAdapterAsync();
    Task TurnRadioOnAsync();
    Task ReconnectAsync();
}

public sealed class WifiRecoverySequence(IWifiRecoveryDevice device)
{
    public async Task<DesktopActionResult> RunAsync(OfflineRecoveryStep step = OfflineRecoveryStep.RestartAdapter)
    {
        if (step == OfflineRecoveryStep.None) throw new ArgumentException("No recovery step was requested.", nameof(step));
        bool restartRequested = step == OfflineRecoveryStep.RestartAdapter;
        bool restarted = false;
        if (restartRequested)
        {
            try
            {
                await device.EnableAdapterAsync();
                await device.RestartAdapterAsync();
                restarted = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException) { }
        }
        try
        {
            // Always attempt to leave the adapter and software radio ON, even if restart failed.
            await device.EnableAdapterAsync();
            await device.TurnRadioOnAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { return new(false, "未能重新打开 Wi-Fi，请检查设备管理器、硬件无线开关或飞行模式。"); }
        try { await device.ReconnectAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { return new(!restartRequested || restarted, "Wi-Fi 已打开；请从 Windows 网络面板连接已保存的网络。"); }
        return new(!restartRequested || restarted, restarted ? "Wi-Fi 已重启并打开，正在等待网络重新连接。" :
            restartRequested ? "Wi-Fi 已打开，但网卡重启未完成。下一轮将重新检测。" : "Wi-Fi 已打开，未重启网卡。");
    }
}
