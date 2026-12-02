using WiFiGuard.Core;
using Xunit;

namespace WiFiGuard.Tests;

public sealed class FakeClock : IClock
{
    public long Tick { get; set; } = 1000;
    public DateTimeOffset Utc { get; set; } = DateTimeOffset.Parse("2026-12-02T00:00:00Z");
    public void Advance(int seconds) { Tick += seconds * 1000L; Utc += TimeSpan.FromSeconds(seconds); }
    public Task Delay(TimeSpan delay, CancellationToken cancellationToken) { Advance((int)delay.TotalSeconds); return Task.CompletedTask; }
}
public class HealthPolicyTests
{
    internal static readonly GuardOptions Options = new() { AdapterGuid = Guid.NewGuid(), DeviceId = "PCI\\TEST" };
    internal static Snapshot Sample(FakeClock c) => new() { Target = Options.Identity, Tick = c.Tick, Utc = c.Utc,
        Radio = Radio.On, Link = Link.Connected, ValidIp = true, DefaultRoute = true,
        Probes = [new(Reachability.Reachable, "ok")] };
    internal static Snapshot Fault(FakeClock c) => Sample(c) with { Link = Link.Disconnected,
        Scan = new(Guid.NewGuid(), ScanStatus.Failed, c.Tick, 0, 31, true) };
    private static Health Eval(Snapshot s) => HealthEvaluator.Evaluate(s, Options).Health;

    [Fact] public void S01_S04_ReachableTargetWinsDespiteGatewayOrOtherTargetFailure()
    {
        var s = Sample(new());
        Assert.Equal(Health.Healthy, Eval(s with { Gateway = new(Reachability.Failed, "blocked"),
            Probes = [new(Reachability.Failed, "one"), new(Reachability.Reachable, "two")] }));
    }
    [Fact] public void S03_S05_InternetAndConfigurationAreNeverAdapterFaults()
    {
        var s = Sample(new());
        Assert.Equal(Health.InternetUnavailable, Eval(s with { Probes = [new(Reachability.DnsFailure, "dns")] }));
        Assert.Equal(Health.ConnectionIssue, Eval(s with { ValidIp = false }));
        Assert.Equal(Health.ConnectionIssue, Eval(s with { DefaultRoute = false }));
        Assert.Equal(Health.ConnectedUnverified, Eval(s with { Probes = [new(Reachability.Uncertain, "vpn")] }));
    }
    [Fact] public void S06_S11_S18_ProtectiveStatesOverrideFaults()
    {
        var s = Fault(new());
        Assert.Equal(Health.RadioOffOrDisabled, Eval(s with { Enabled = false }));
        Assert.Equal(Health.RadioOffOrDisabled, Eval(s with { Radio = Radio.Off }));
        Assert.Equal(Health.Unknown, Eval(s with { Radio = Radio.Unknown }));
        Assert.Equal(Health.DeviceMissing, Eval(s with { IdentityMatches = false }));
        Assert.Equal(Health.Unknown, Eval(s with { IdentityUnique = false }));
        Assert.Equal(Health.PermissionRequired, Eval(s with { QueryDenied = true }));
        Assert.Equal(Health.ServiceUnavailable, Eval(s with { ServiceRunning = false }));
        Assert.Equal(Health.Unknown, Eval(s with { QueryFailed = true }));
        Assert.Equal(Health.Unknown, Eval(s with { Fresh = false }));
    }
    [Fact] public void S08_S10_EmptyPermissionAndConnectionDoNotIndicateAdapterFault()
    {
        var c = new FakeClock(); var s = Fault(c);
        Assert.Equal(Health.Connecting, Eval(s with { Link = Link.Connecting }));
        Assert.Equal(Health.ConnectionIssue, Eval(s with { UserDisconnected = true }));
        foreach (var pair in new[] { (ScanStatus.SuccessEmpty, Health.NoVisibleNetworks),
            (ScanStatus.AccessDenied, Health.PermissionRequired), (ScanStatus.Uncertain, Health.Unknown),
            (ScanStatus.Unavailable, Health.Unknown), (ScanStatus.SuccessWithNetworks, Health.ConnectionIssue) })
            Assert.Equal(pair.Item2, Eval(s with { Scan = s.Scan! with { Status = pair.Item1 } }));
    }
    [Fact] public void S16_S17_DriverEvidenceRequiresExactDeviceAndOriginalTime()
    {
        var c = new FakeClock(); var s = Fault(c) with { Scan = null };
        var e = new DriverEvent(1, c.Utc, "Netwtw14", 5002, true);
        Assert.Equal(Health.AdapterSuspectedFault, Eval(s with { DriverEvents = [e] }));
        foreach (var bad in new[] { e with { Time = c.Utc.AddSeconds(-121) }, e with { TargetMatched = false },
            e with { EventId = 8003 }, e with { Time = c.Utc.AddSeconds(1) } })
            Assert.Equal(Health.Unknown, Eval(s with { DriverEvents = [bad] }));
        Assert.Equal(Health.Healthy, Eval(Sample(c) with { DriverEvents = [e] }));
    }
    internal static RecoveryPolicy Policy(FakeClock c, bool baseline = true)
    {
        var p = new RecoveryPolicy(Options, c) { Administrator = true, HasMutex = true, StoreHealthy = true, Mode = RunMode.AutoRecover };
        if (baseline) p.Observe(Sample(c), HealthEvaluator.Evaluate(Sample(c), Options));
        c.Advance(60); return p;
    }
    internal static Decision Feed(RecoveryPolicy p, FakeClock c, Snapshot? s = null)
    {
        s ??= Fault(c); var a = HealthEvaluator.Evaluate(s, Options); p.Observe(s, a); return p.CanRecover(s, a);
    }
    [Fact] public void S12_S14_StartOfflineAndShortFaultsCannotRecover()
    {
        foreach (bool baseline in new[] { false, true })
        {
            var c = new FakeClock(); var p = Policy(c, baseline);
            Assert.False(Feed(p,c).Allowed); c.Advance(15);
            Assert.False(Feed(p,c).Allowed); c.Advance(15);
            Assert.False(Feed(p,c).Allowed); c.Advance(15);
            Assert.Equal(baseline, Feed(p,c).Allowed);
        }
    }
    [Fact] public void S15_NewConsecutiveSamplesRequired()
    {
        foreach (var interruption in new[] { "healthy", "stale", "unknown", "generation" })
        {
            var c = new FakeClock(); var p = Policy(c); Feed(p,c); c.Advance(15); Feed(p,c); c.Advance(15);
            var s = interruption switch { "healthy" => Sample(c), "stale" => Fault(c) with { Fresh = false },
                "generation" => Fault(c) with { Generation = 1 }, _ => Fault(c) with { Radio = Radio.Unknown } };
            Feed(p,c,s); c.Advance(15); Assert.False(Feed(p,c).Allowed);
        }
    }
    [Fact] public void ReusedScanAndWrongGenerationCannotAccumulate()
    {
        var c = new FakeClock(); var p = Policy(c); var s = Fault(c); Feed(p,c,s); c.Advance(15);
        Assert.False(Feed(p,c,s with { Tick = c.Tick, Utc = c.Utc }).Allowed);
        Assert.Equal(0, p.Failures);
        Assert.Equal(Health.Unknown, Eval(s with { Generation = 1 }));
    }
    [Fact] public void R01_ObserveAndPausedModesNeverAutoRecover()
    {
        var c = new FakeClock(); var p = Policy(c); p.Mode = RunMode.Observe;
        for (int i=0;i<5;i++) { Assert.False(Feed(p,c).Allowed); c.Advance(15); }
        p.Mode = RunMode.Paused;
        Assert.False(p.CanRecover(Fault(c), HealthEvaluator.Evaluate(Fault(c),Options),true).Allowed);
    }
    [Fact] public void L01_L04_CooldownAndRollingQuotaSurviveReloadAndRequireExplicitUnlock()
    {
        var c = new FakeClock(); var p = Policy(c); p.BeginAttempt(); p.FinishAttempt();
        c.Advance(299); Assert.False(p.CanRecover(Fault(c), HealthEvaluator.Evaluate(Fault(c),Options),true).Allowed);
        c.Advance(1); Assert.True(p.CanRecover(Fault(c), HealthEvaluator.Evaluate(Fault(c),Options),true).Allowed);
        p.LoadAttempts([c.Utc, c.Utc.AddMinutes(-1), c.Utc.AddMinutes(-2)]);
        Assert.Equal(0,p.Remaining); c.Advance(3600);
        Assert.False(p.CanRecover(Fault(c), HealthEvaluator.Evaluate(Fault(c),Options),true).Allowed);
        p.ExplicitlyEnableAuto(); Assert.True(p.CanRecover(Fault(c), HealthEvaluator.Evaluate(Fault(c),Options),true).Allowed);
    }
    [Fact] public void I09_I10_ResumeClearsEvidenceAndClockJumpLocksRecovery()
    {
        var c = new FakeClock(); var p = Policy(c); Feed(p,c); c.Advance(45); p.ResumeFromSleep();
        Assert.False(Feed(p,c).Allowed); Assert.Equal(0,p.Failures);
        c.Utc = c.Utc.AddHours(-1); Feed(p,c);
        Assert.False(p.ClockValid); Assert.Equal(RecoveryPhase.LockedOut,p.Phase);
    }
    [Fact] public void L06_ConfigRejectsUnknownCommandsAndUnsafeLimits()
    {
        Options.Validate();
        Assert.Throws<InvalidDataException>(() => (Options with { RecoveryCooldownSeconds = 1 }).Validate());
        Assert.Throws<InvalidDataException>(() => (Options with { HttpsTargets = ["http://example.com"] }).Validate());
        var json = System.Text.Json.JsonSerializer.Serialize(Options, GuardOptions.Json);
        // Identity is a derived output, never accepted as a configuration field.
        Assert.Throws<System.Text.Json.JsonException>(() => GuardOptions.Parse("{\"command\":\"calc.exe\"}"));
        Assert.Contains("adapterGuid",json);
    }
}
