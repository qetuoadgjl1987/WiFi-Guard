using System.Net.NetworkInformation;
using WiFiGuard.Core;
using WiFiGuard.Windows;
using Xunit;
using static WiFiGuard.Tests.HealthPolicyTests;

namespace WiFiGuard.Tests;

public class CollectionTests
{
    private sealed class Catalog : IAdapterCatalog
    {
        public bool Running=true;
        public Adapter[] Adapters=[new(Options.Identity,"WLAN '& calc","AX211","test",true,true,31,0)];
        public Task<CatalogResult> ReadAsync(AdapterIdentity? target,CancellationToken ct)=>Task.FromResult(new CatalogResult(Adapters,Running,[]));
    }
    private sealed class Wlan(FakeClock c) : IWlanMonitor
    {
        public int Generation { get; private set; }
        public Link State=Link.Connected;
        public ScanStatus Result=ScanStatus.SuccessEmpty;
        public uint Error=0;
        public int Scans;
        public void Invalidate()=>Generation++;
        public WlanReading Read(Guid target)=>new(Radio.On,State,Error,Generation);
        public Task<ScanSample> ScanAsync(Guid target,int timeout,CancellationToken ct)
        { Scans++; return Task.FromResult(new ScanSample(Guid.NewGuid(),Result,c.Tick,Generation)); }
    }
    private sealed class Probe : IConnectivityProbe
    {
        public bool Fail;
        public Task<IpSummary> ReadAsync(AdapterIdentity target,string[] targets,bool probe,CancellationToken ct)
        {
            if (Fail) throw new NetworkInformationException(50);
            return Task.FromResult(new IpSummary(true,true,[new(Reachability.Reachable,"test")],new(Reachability.NotTested,"test")));
        }
    }
    [Fact] public async Task I08_OneHourConnectedNeverActivelyScans()
    {
        var c=new FakeClock(); var wlan=new Wlan(c); var source=new SnapshotSource(Options,c,new Catalog(),wlan,new Probe());
        for(int i=0;i<240;i++) { Assert.Equal(Link.Connected,(await source.CollectAsync(true,true,default)).Link); c.Advance(15); }
        Assert.Equal(0,wlan.Scans);
    }
    [Fact] public async Task ScansRequireSustainedDisconnectAndAtLeastFifteenSecondsBetweenRequests()
    {
        var c=new FakeClock(); var wlan=new Wlan(c) {State=Link.Disconnected}; var source=new SnapshotSource(Options,c,new Catalog(),wlan,new Probe());
        await source.CollectAsync(true,false,default); Assert.Equal(0,wlan.Scans);
        c.Advance(15); var s=await source.CollectAsync(true,false,default); Assert.Equal(1,wlan.Scans);
        Assert.Equal(Health.NoVisibleNetworks,HealthEvaluator.Evaluate(s,Options).Health);
        await source.CollectAsync(true,false,default); Assert.Equal(1,wlan.Scans);
        c.Advance(15); await source.CollectAsync(true,false,default); Assert.Equal(2,wlan.Scans);
    }
    [Fact] public async Task R06_PermissionDenialStaysSuppressedForTheRun()
    {
        var c=new FakeClock(); var wlan=new Wlan(c) {State=Link.Disconnected,Result=ScanStatus.AccessDenied};
        var source=new SnapshotSource(Options,c,new Catalog(),wlan,new Probe());
        await source.CollectAsync(true,false,default); c.Advance(15);
        Assert.True((await source.CollectAsync(true,false,default)).QueryDenied);
        wlan.State=Link.Connected; c.Advance(15);
        Assert.Equal(Health.PermissionRequired,HealthEvaluator.Evaluate(await source.CollectAsync(true,true,default),Options).Health);
    }
    [Fact] public async Task UnsupportedIpQueryPreservesBasicWirelessState()
    {
        var c=new FakeClock(); var source=new SnapshotSource(Options,c,new Catalog(),new Wlan(c),new Probe {Fail=true});
        var s=await source.CollectAsync(false,true,default);
        Assert.Equal(Link.Connected,s.Link); Assert.Equal(Radio.On,s.Radio); Assert.False(s.IpKnown);
        Assert.Equal(Health.ConnectedUnverified,HealthEvaluator.Evaluate(s,Options).Health);
    }
    [Fact] public async Task ServiceRestartInvalidatesHandleGeneration()
    {
        var c=new FakeClock(); var catalog=new Catalog {Running=false}; var wlan=new Wlan(c);
        var source=new SnapshotSource(Options,c,catalog,wlan,new Probe());
        Assert.False((await source.CollectAsync(true,false,default)).ServiceRunning);
        catalog.Running=true; c.Advance(15);
        Assert.Equal(1,(await source.CollectAsync(true,false,default)).Generation);
    }
    [Fact] public async Task ConnectingGraceDoesNotRestartOnRepeatedQueries()
    {
        var c=new FakeClock(); var wlan=new Wlan(c) {State=Link.Connecting}; var source=new SnapshotSource(Options,c,new Catalog(),wlan,new Probe());
        for(int i=0;i<4;i++) { Assert.Equal(Health.Connecting,HealthEvaluator.Evaluate(await source.CollectAsync(true,false,default),Options).Health); c.Advance(15); }
        var s=await source.CollectAsync(true,false,default);
        Assert.True(s.ConnectionGraceExpired); Assert.Equal(Health.ConnectionIssue,HealthEvaluator.Evaluate(s,Options).Health);
    }
    [Fact] public async Task R16_CatalogIdentityReplacementNeverUsesTheSameName()
    {
        var c=new FakeClock(); var catalog=new Catalog(); catalog.Adapters=[catalog.Adapters[0] with {Identity=new(Options.AdapterGuid,"PCI\\OTHER")}];
        var s=await new SnapshotSource(Options,c,catalog,new Wlan(c),new Probe()).CollectAsync(true,true,default);
        Assert.False(s.IdentityMatches); Assert.Equal(Health.DeviceMissing,HealthEvaluator.Evaluate(s,Options).Health);
    }
}
