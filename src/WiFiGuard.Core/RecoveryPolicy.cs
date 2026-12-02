namespace WiFiGuard.Core;

public sealed class RecoveryPolicy(GuardOptions options, IClock clock)
{
    private readonly long started = clock.Tick;
    private long graceUntil = clock.Tick + options.StartupGraceSeconds * 1000L;
    private long? connectingSince;
    private long? faultSince;
    private long? lastSample;
    private string? lastEvidence;
    private int failures;
    private int? generation;
    private long cooldownUntil;
    private bool seenConnected;
    private bool locked;
    private long lastTick = clock.Tick;
    private DateTimeOffset lastUtc = clock.Utc;
    public RunMode Mode { get; set; } = RunMode.Observe;
    public RecoveryPhase Phase { get; private set; } = RecoveryPhase.Idle;
    public bool ClockValid { get; private set; } = true;
    public bool Administrator { get; set; }
    public bool HasMutex { get; set; }
    public bool StoreHealthy { get; set; }
    public bool TransactionPending { get; set; }
    public List<DateTimeOffset> Attempts { get; } = [];
    public int Failures => failures;

    public void ResetEvidence() { failures = 0; faultSince = null; lastEvidence = null; lastSample = null; }
    public void ResumeFromSleep()
    {
        ResetEvidence(); connectingSince = null; generation = null;
        graceUntil = clock.Tick + options.ResumeGraceSeconds * 1000L;
    }
    public void SetPaused(bool paused)
    {
        Mode = paused ? RunMode.Paused : RunMode.Observe;
        ResetEvidence();
    }
    public void ExplicitlyEnableAuto()
    {
        if (!TransactionPending && Remaining > 0 && ClockValid) locked = false;
        Mode = RunMode.AutoRecover;
        ResetEvidence();
    }
    public void LoadAttempts(IEnumerable<DateTimeOffset> times)
    {
        Attempts.Clear(); Attempts.AddRange(times);
        var latest = Attempts.Count == 0 ? (DateTimeOffset?)null : Attempts.Max();
        if (latest > clock.Utc) { ClockValid = false; Lock(); return; }
        if (latest.HasValue)
            cooldownUntil = clock.Tick + Math.Max(0L, (long)(TimeSpan.FromSeconds(options.RecoveryCooldownSeconds) - (clock.Utc - latest.Value)).TotalMilliseconds);
        if (Remaining == 0) Lock();
    }
    public int Remaining => Math.Max(0, options.MaxRestartsPerHour - Attempts.Count(t => t > clock.Utc.AddHours(-1)));
    public void Observe(Snapshot s, Assessment assessment)
    {
        var monoElapsed = clock.Tick - lastTick;
        var utcElapsed = (clock.Utc - lastUtc).TotalMilliseconds;
        if (monoElapsed < 0 || Math.Abs(utcElapsed - monoElapsed) > 5000) { ClockValid = false; Lock(); }
        lastTick = clock.Tick; lastUtc = clock.Utc;
        if (generation.HasValue && generation != s.Generation) ResetEvidence();
        generation = s.Generation;
        if (s.Fresh && s.IdentityMatches && s.IdentityUnique && s.Enabled && s.ServiceRunning && s.Radio == Radio.On &&
            !s.QueryDenied && !s.QueryFailed && s.Link == Link.Connected && s.IpKnown && s.ValidIp) seenConnected = true;
        if (s.Link == Link.Connecting) connectingSince ??= clock.Tick;
        else connectingSince = null;
        if (Phase is RecoveryPhase.Restarting or RecoveryPhase.Verifying || Mode == RunMode.Paused ||
            clock.Tick < graceUntil || clock.Tick < cooldownUntil || assessment.Health != Health.AdapterSuspectedFault ||
            !s.Fresh || s.Tick < started || clock.Tick - s.Tick > options.PollIntervalSeconds * 1000L ||
            s.Tick > clock.Tick || (lastSample.HasValue && s.Tick <= lastSample) ||
            (assessment.Evidence?.StartsWith("scan:") == true && assessment.Evidence == lastEvidence))
        { ResetEvidence(); return; }
        if (lastSample.HasValue && s.Tick - lastSample > (options.PollIntervalSeconds + options.ScanTimeoutSeconds + 10) * 1000L)
            ResetEvidence();
        faultSince ??= s.Tick;
        failures=Math.Min(options.FailureThreshold,failures+1);
        lastSample = s.Tick; lastEvidence = assessment.Evidence;
    }
    public Decision CanRecover(Snapshot s, Assessment assessment, bool manual = false)
    {
        if (Phase==RecoveryPhase.Cooldown && clock.Tick>=cooldownUntil) Phase=RecoveryPhase.Idle;
        string? reason = null;
        if (Mode == RunMode.Paused) reason = "已暂停";
        else if (!manual && Mode != RunMode.AutoRecover) reason = "观察模式";
        else if (!Administrator || !HasMutex) reason = "需要管理员权限和独占恢复锁";
        else if (!StoreHealthy || !ClockValid) reason = "恢复记录或时钟不可信";
        else if (TransactionPending || Phase is RecoveryPhase.Restarting or RecoveryPhase.Verifying) reason = "存在尚未结束的恢复事务";
        else if (locked || Remaining == 0) { Lock(); reason = "恢复已锁定；额度允许后需显式重新开启自动模式"; }
        else if (clock.Tick < cooldownUntil) { Phase = RecoveryPhase.Cooldown; reason = "恢复冷却期"; }
        else if (!s.Fresh || s.Tick > clock.Tick || clock.Tick - s.Tick > options.PollIntervalSeconds * 1000L ||
            !s.DevicePresent || !s.IdentityUnique || !s.IdentityMatches || !s.Enabled || s.Radio != Radio.On ||
            !s.ServiceRunning || s.QueryDenied || s.QueryFailed || s.UserDisconnected) reason = "设备、开关、服务、权限或采样保护条件不满足";
        else if (!manual && (clock.Tick < graceUntil || (connectingSince.HasValue && clock.Tick - connectingSince < options.ConnectionGraceSeconds * 1000L))) reason = "启动/唤醒/连接宽限期";
        else if (!manual && (!seenConnected || assessment.Health != Health.AdapterSuspectedFault ||
            failures < options.FailureThreshold || faultSince is null || clock.Tick - faultSince < options.MinimumFaultDurationSeconds * 1000L)) reason = "未达到本次连接基线、连续异常轮数或时长";
        if (reason is null) Phase = RecoveryPhase.Idle;
        return new(reason is null, reason ?? (manual ? "明确的手动恢复请求" : "持续网卡异常且保护条件满足"), Phase, Remaining);
    }
    public void BeginAttempt()
    {
        Attempts.Add(clock.Utc); TransactionPending = true; Phase = RecoveryPhase.Restarting;
        cooldownUntil = clock.Tick + options.RecoveryCooldownSeconds * 1000L; ResetEvidence();
    }
    public void BeginVerification() => Phase = RecoveryPhase.Verifying;
    public void FinishAttempt(bool uncertain = false)
    {
        TransactionPending = uncertain;
        ResetEvidence();
        if (uncertain || Remaining == 0) Lock(); else Phase = RecoveryPhase.Cooldown;
    }
    public void Lock() { locked = true; Phase = RecoveryPhase.LockedOut; ResetEvidence(); }
}
