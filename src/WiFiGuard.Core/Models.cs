namespace WiFiGuard.Core;

public enum RunMode { Observe, AutoRecover, Paused }
public enum RecoveryPhase { Idle, Restarting, Verifying, Cooldown, LockedOut }
public enum Health { Healthy, ConnectedUnverified, RadioOffOrDisabled, Connecting, NoVisibleNetworks,
    ConnectionIssue, InternetUnavailable, AdapterSuspectedFault, PermissionRequired, ServiceUnavailable,
    DeviceMissing, Unknown }
public enum Radio { Unknown, On, Off }
public enum Link { Unknown, NotReady, Disconnected, Connecting, Connected }
public enum ScanStatus { None, SuccessWithNetworks, SuccessEmpty, Failed, TimedOut, AccessDenied, Unavailable, Uncertain }
public enum Reachability { NotTested, Reachable, Failed, DnsFailure, TlsFailure, Redirected, Uncertain }

public sealed record AdapterIdentity(Guid InterfaceGuid, string PnpDeviceId);
public sealed record Adapter(AdapterIdentity Identity, string Name, string Description, string DriverVersion,
    bool Enabled, bool PhysicalWireless, int InterfaceIndex, int ProblemCode);
public sealed record ScanSample(Guid Id, ScanStatus Status, long CompletedAt, int Generation,
    uint ErrorCode = 0, bool DeviceFailure = false, bool Correlated = true);
public sealed record DriverEvent(long RecordId, DateTimeOffset Time, string Provider, int EventId, bool TargetMatched);
public sealed record ProbeResult(Reachability Status, string Detail);

public sealed record Snapshot
{
    public required AdapterIdentity Target { get; init; }
    public required DateTimeOffset Utc { get; init; }
    public required long Tick { get; init; } // monotonic milliseconds
    public int Generation { get; init; }
    public bool DevicePresent { get; init; } = true;
    public bool IdentityUnique { get; init; } = true;
    public bool IdentityMatches { get; init; } = true;
    public bool Enabled { get; init; } = true;
    public bool ServiceRunning { get; init; } = true;
    public bool QueryDenied { get; init; }
    public bool QueryFailed { get; init; }
    public Radio Radio { get; init; } = Radio.Unknown;
    public Link Link { get; init; } = Link.Unknown;
    public bool ValidIp { get; init; }
    public bool IpKnown { get; init; } = true;
    public bool ConnectionGraceExpired { get; init; }
    public bool DefaultRoute { get; init; }
    public bool UserDisconnected { get; init; }
    public ScanSample? Scan { get; init; }
    public IReadOnlyList<DriverEvent> DriverEvents { get; init; } = [];
    public IReadOnlyList<ProbeResult> Probes { get; init; } = [];
    public ProbeResult Gateway { get; init; } = new(Reachability.NotTested, "未探测");
    public bool Fresh { get; init; } = true;
}

public sealed record Assessment(Health Health, string Reason, string? Evidence = null);
public sealed record Decision(bool Allowed, string Reason, RecoveryPhase Phase, int Remaining);
public interface IClock
{
    long Tick { get; }
    DateTimeOffset Utc { get; }
    Task Delay(TimeSpan delay, CancellationToken cancellationToken);
}
public sealed class SystemClock : IClock
{
    public long Tick => Environment.TickCount64;
    public DateTimeOffset Utc => DateTimeOffset.UtcNow;
    public Task Delay(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);
}
