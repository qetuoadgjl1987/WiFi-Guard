namespace WiFiGuard.Core;

public enum OfflineRecoveryStep { None, OpenWifi, RestartAdapter, StopMonitoringAndOpenWifi }

public sealed class OfflineRecoveryTracker
{
    public int ConsecutiveOffline { get; private set; }
    public bool Stopped => ConsecutiveOffline >= 3;
    public void Reset() => ConsecutiveOffline = 0;
    public OfflineRecoveryStep Observe(bool online)
    {
        if (online) { Reset(); return OfflineRecoveryStep.None; }
        if (Stopped) return OfflineRecoveryStep.None;
        return ++ConsecutiveOffline switch
        {
            1 => OfflineRecoveryStep.OpenWifi,
            2 => OfflineRecoveryStep.RestartAdapter,
            _ => OfflineRecoveryStep.StopMonitoringAndOpenWifi
        };
    }
}
