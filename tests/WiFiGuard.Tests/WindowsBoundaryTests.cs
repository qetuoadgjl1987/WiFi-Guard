using System.Text.Json;
using System.Net;
using WiFiGuard.Core;
using WiFiGuard.Windows;
using Xunit;
using static WiFiGuard.Tests.HealthPolicyTests;

namespace WiFiGuard.Tests;

public class WindowsBoundaryTests
{
    [Fact] public void S18_RadioUsesEveryPhyAndRejectsMixedOrUnknownStates()
    {
        Assert.Equal(Radio.On,WlanMonitor.ReduceRadio([(1,1),(1,1)]));
        Assert.Equal(Radio.Off,WlanMonitor.ReduceRadio([(2,1),(2,1)]));
        Assert.Equal(Radio.Off,WlanMonitor.ReduceRadio([(1,2)]));
        Assert.Equal(Radio.Unknown,WlanMonitor.ReduceRadio([(1,1),(2,1)]));
        Assert.Equal(Radio.Unknown,WlanMonitor.ReduceRadio([(0,1)]));
    }
    [Fact] public void I01_I04_OnlyCurrentTargetGenerationAndWindowCompleteOnce()
    {
        var id=Guid.NewGuid(); var correlation=new ScanCorrelation(id,2,100);
        Assert.False(correlation.Accept(new(Guid.NewGuid(),7,101,2,0)));
        Assert.False(correlation.Accept(new(id,7,99,2,0)));
        Assert.False(correlation.Accept(new(id,7,101,1,0)));
        Assert.False(correlation.Accept(new(id,9,101,2,0)));
        Assert.True(correlation.Accept(new(id,7,101,2,0)));
        Assert.False(correlation.Accept(new(id,8,102,2,31)));
    }
    [Fact] public void AccessDeniedAndInvalidHandleAreNeverDeviceFailure()
    {
        Assert.False(WlanMonitor.IsDeviceError(5)); Assert.False(WlanMonitor.IsDeviceError(6));
        Assert.False(WlanMonitor.IsDeviceError(87)); Assert.True(WlanMonitor.IsDeviceError(31));
    }
    [Fact] public async Task R05_MachineLockIsExclusiveAcrossAsyncThreadsAndReleases()
    {
        var name=@"Local\WiFiGuard.Test."+Guid.NewGuid().ToString("N");
        using (var first=new MachineLease(Guid.NewGuid(),name))
        {
            Assert.True(first.Acquired); await Task.Yield();
            using var second=new MachineLease(Guid.NewGuid(),name); Assert.False(second.Acquired);
        }
        using var third=new MachineLease(Guid.NewGuid(),name); Assert.True(third.Acquired);
    }
    [Fact] public void L05_InitializationCorruptionMissingRecordAndClockRollbackFailClosed()
    {
        string dir=Path.Combine(Path.GetTempPath(),"WiFiGuardTests",Guid.NewGuid().ToString("N"));
        try
        {
            var c=new FakeClock(); var store=new RecoveryStore(Options.Identity,c,dir);
            Assert.Empty(store.InitializeOrRead().Attempts);
            var ledger=store.Read(); c.Utc=c.Utc.AddMinutes(-1);
            Assert.Throws<InvalidDataException>(()=>store.Read()); c.Utc=ledger.SavedUtc;
            var path=Path.Combine(dir,Options.AdapterGuid.ToString("D")+".json");
            File.WriteAllText(path,"{broken"); Assert.Throws<JsonException>(()=>store.InitializeOrRead());
            File.Delete(path); Assert.Throws<InvalidDataException>(()=>store.InitializeOrRead());
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }
    [Fact] public void L07_L08_LogRotationIsBoundedAndJsonLinesRemainValid()
    {
        string dir=Path.Combine(Path.GetTempPath(),"WiFiGuardTests",Guid.NewGuid().ToString("N"));
        try
        {
            var log=new Journal(dir,new FakeClock(),300,5);
            for (int i=0;i<100;i++) log.Write("state",new { health="Healthy",sequence=i });
            Assert.InRange(Directory.GetFiles(dir).Length,1,5);
            foreach (var file in Directory.GetFiles(dir))
            {
                Assert.InRange(new FileInfo(file).Length,1,300);
                foreach (var line in File.ReadLines(file)) using (JsonDocument.Parse(line)) { }
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir,true); }
    }
    [Theory]
    [InlineData("WLAN \" & calc.exe", "\"WLAN \\\" & calc.exe\"")]
    [InlineData("C:\\path with space\\", "\"C:\\path with space\\\\\"")]
    public void R15_UacArgumentQuotingPreservesLiteralCharacters(string value,string expected) => Assert.Equal(expected,Elevation.QuoteArgument(value));

    [Fact] public void I05_I06_LinkLocalIpv6GatewayAndKnownVirtualVpnsAreHandled()
    {
        Assert.True(ConnectivityProbe.ValidGateway(IPAddress.Parse("fe80::1%31")));
        Assert.False(ConnectivityProbe.ValidGateway(IPAddress.IPv6Any));
        Assert.True(ConnectivityProbe.KnownTunnel("WireGuard Tunnel"));
        Assert.True(ConnectivityProbe.KnownTunnel("TAP-Windows Adapter V9"));
        Assert.False(ConnectivityProbe.KnownTunnel("Intel(R) Wi-Fi 6E AX211 160MHz"));
    }
    [Fact] public void L05_ForwardTimeJumpCannotExpireQuotaByRestartingTheProcess()
    {
        string dir=Path.Combine(Path.GetTempPath(),"WiFiGuardTests",Guid.NewGuid().ToString("N"));
        try
        {
            var c=new FakeClock(); var store=new RecoveryStore(Options.Identity,c,dir); store.InitializeOrRead();
            c.Utc=c.Utc.AddHours(2);
            Assert.Throws<InvalidDataException>(()=>new RecoveryStore(Options.Identity,c,dir).InitializeOrRead());
        }
        finally { if(Directory.Exists(dir)) Directory.Delete(dir,true); }
    }
}
