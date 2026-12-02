using WiFiGuard.Core;

namespace WiFiGuard.Windows;

public sealed class SnapshotSource(GuardOptions options, IClock clock, AdapterCatalog catalog,
    WlanMonitor wlan, ConnectivityProbe probe) : ISnapshotSource
{
    private long lastScan=long.MinValue/2;
    private long? disconnectSince;
    private bool permissionDenied;
    public void Invalidate() { wlan.Invalidate(); disconnectSince=null; lastScan=long.MinValue/2; }
    public async Task<Snapshot> CollectAsync(bool diagnosticScan, bool connectivity, CancellationToken cancellationToken)
    {
        var data=await catalog.ReadAsync(options.Identity,cancellationToken);
        var matches=data.Adapters.Where(a=>a.Identity.InterfaceGuid==options.AdapterGuid).ToArray();
        var s=new Snapshot { Target=options.Identity, Utc=clock.Utc, Tick=clock.Tick, DevicePresent=matches.Length>0,
            IdentityUnique=matches.Length==1, ServiceRunning=data.ServiceRunning, Generation=wlan.Generation };
        if (matches.Length!=1) return s;
        var adapter=matches[0];
        s=s with { IdentityMatches=RecoveryCoordinator.SameTarget(adapter.Identity,options.Identity), Enabled=adapter.Enabled };
        if (!s.IdentityMatches || !s.Enabled || !s.ServiceRunning) return s;
        var state=wlan.Read(options.AdapterGuid);
        permissionDenied |= state.Error==5;
        s=s with { Radio=state.Radio, Link=state.Link, Generation=state.Generation, QueryDenied=permissionDenied,
            QueryFailed=state.Error!=0 && state.Error!=5, DriverEvents=data.Events };
        if (state.Link is Link.Disconnected or Link.NotReady) disconnectSince ??= clock.Tick;
        else disconnectSince=null;
        if (diagnosticScan && disconnectSince.HasValue && clock.Tick-disconnectSince>=options.PollIntervalSeconds*1000L &&
            clock.Tick-lastScan>=15000 && s.Radio==Radio.On && !s.QueryDenied && !s.QueryFailed)
        {
            lastScan=clock.Tick;
            var scan=await wlan.ScanAsync(options.AdapterGuid,options.ScanTimeoutSeconds,cancellationToken);
            var latest=wlan.Read(options.AdapterGuid);
            permissionDenied |= latest.Error==5 || scan.Status==ScanStatus.AccessDenied;
            s=s with { Scan=scan, Generation=latest.Generation, Radio=latest.Radio, Link=latest.Link,
                QueryDenied=permissionDenied, QueryFailed=latest.Error!=0 && latest.Error!=5 };
        }
        var ip=await probe.ReadAsync(options.Identity,options.HttpsTargets,connectivity && s.Link==Link.Connected,cancellationToken);
        return s with { Tick=clock.Tick, Utc=clock.Utc, ValidIp=ip.ValidIp, DefaultRoute=ip.DefaultRoute,
            Probes=ip.Targets, Gateway=ip.Gateway };
    }
}
