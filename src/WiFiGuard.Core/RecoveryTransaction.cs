namespace WiFiGuard.Core;

public sealed record RecoveryAttempt(Guid Id, DateTimeOffset Time, string Outcome);
public sealed record PendingTransaction(Guid Id, DateTimeOffset StartedUtc, bool WasEnabled);
public sealed record RecoveryLedger
{
    public int Version { get; init; } = 1;
    public required AdapterIdentity Target { get; init; }
    public required DateTimeOffset SavedUtc { get; init; }
    public Guid BootId { get; init; }
    public long SavedTick { get; init; }
    public required List<RecoveryAttempt> Attempts { get; init; }
    public PendingTransaction? Pending { get; init; }
}
public interface IRecoveryStore
{
    RecoveryLedger Read();
    void Write(RecoveryLedger ledger);
}
public interface ISnapshotSource
{
    Task<Snapshot> CollectAsync(bool diagnosticScan, bool probe, CancellationToken cancellationToken);
    void Invalidate();
}
public sealed record CommandResult(bool Success, bool TimedOut, bool StateUnknown, bool OwnedDisabled, string Code);
public interface IRecoveryExecutor
{
    Task<CommandResult> RestartAsync(AdapterIdentity target, Guid transaction, CancellationToken cancellationToken);
    Task<CommandResult> EnableCleanupAsync(AdapterIdentity target, Guid transaction, CancellationToken cancellationToken);
}
public sealed record RecoveryResult(bool Attempted, bool WirelessRestored, bool TargetReachable, bool Locked, string Detail);

public sealed class RecoveryCoordinator(GuardOptions options, IClock clock, RecoveryPolicy policy,
    ISnapshotSource source, IRecoveryStore store, IRecoveryExecutor executor, Action<string, object> journal)
{
    private int active;

    public async Task<RecoveryResult> RecoverAsync(Snapshot trigger, Assessment assessment, bool manual,
        Func<bool> stopRequested, CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0) return new(false,false,false,false,"另一恢复操作正在运行。");
        bool begun = false;
        RecoveryLedger? ledger = null;
        try
        {
            if (stopRequested()) return Cancel("已暂停或准备退出。");
            var decision = policy.CanRecover(trigger, assessment, manual);
            if (!decision.Allowed) return Cancel(decision.Reason);
            var before = await source.CollectAsync(false, false, cancellationToken);
            if (stopRequested()) return Cancel("执行前已暂停/退出。");
            if (!SameTarget(before.Target, options.Identity)) return Cancel("执行前目标身份发生变化。");
            if (before.Generation!=trigger.Generation) { policy.ResetEvidence(); return Cancel("执行前接口代次变化，需要新的有效采样。"); }
            if (!manual && before.Link == Link.Connected && before.ValidIp) return Cancel("执行前无线已自行恢复。");
            decision = policy.CanRecover(before, assessment, manual);
            if (!decision.Allowed) return Cancel(decision.Reason);
            ledger = store.Read();
            if (ledger.Pending is not null) { policy.Lock(); return Cancel("发现未完成事务，请先检查设备管理器。"); }
            var id = Guid.NewGuid();
            ledger = ledger with { SavedUtc = clock.Utc, Pending = new(id,clock.Utc,before.Enabled),
                Attempts = [..ledger.Attempts.Where(a => a.Time > clock.Utc.AddHours(-1)), new(id,clock.Utc,"Started")] };
            store.Write(ledger); // must be durable BEFORE issuing any modifying command
            policy.BeginAttempt(); begun = true;
            journal("recovery-start", new { id, manual, target = options.AdapterGuid, decision.Reason });
            if (stopRequested() || cancellationToken.IsCancellationRequested)
                return Finish(ledger,false,false,false,"执行前已暂停/退出，未重启网卡；已持久化的尝试仍计入额度。");
            // Exit/pause never aborts a command midway. The executor has its own finite deadline.
            var result = await executor.RestartAsync(options.Identity,id,CancellationToken.None);
            source.Invalidate();
            var after = await source.CollectAsync(false,false,CancellationToken.None);
            bool same = SameTarget(after.Target, options.Identity) && after.IdentityMatches && after.IdentityUnique && after.DevicePresent;
            if (!same || result.TimedOut || result.StateUnknown)
                return Finish(ledger, false,false,true,$"命令结果不确定 ({result.Code})。请在设备管理器检查并手动启用目标网卡；不会重复操作。");
            if (!after.Enabled && result.OwnedDisabled && after.Radio!=Radio.Off && !stopRequested())
            {
                // Only an executor that can attest ownership may request this one-time cleanup.
                journal("recovery-cleanup", new { id, target = options.AdapterGuid });
                var cleanup = await executor.EnableCleanupAsync(options.Identity,id,CancellationToken.None);
                source.Invalidate();
                after = await source.CollectAsync(false,false,CancellationToken.None);
                if (!cleanup.Success || cleanup.TimedOut || !SameTarget(after.Target,options.Identity) || !after.IdentityMatches || !after.Enabled)
                    return Finish(ledger,false,false,true,"一次启用清理未成功；请使用设备管理器手动启用，恢复已锁定。");
            }
            if (!after.Enabled) return Finish(ledger,false,false,true,"网卡仍禁用且无法确认关闭来源；请使用设备管理器手动启用。");
            if (!result.Success) return Finish(ledger,false,false,false,$"恢复命令失败 ({result.Code})；本次已计入额度。");
            policy.BeginVerification();
            long deadline = clock.Tick + options.VerifyTimeoutSeconds * 1000L;
            long? connectedAt = null;
            while (clock.Tick <= deadline)
            {
                if (stopRequested() || cancellationToken.IsCancellationRequested)
                    return Finish(ledger,false,false,false,"已停止验证，网卡已启用；本轮连接恢复尚未确认。");
                var s = await source.CollectAsync(false,true,cancellationToken);
                if (!SameTarget(s.Target,options.Identity) || !s.IdentityMatches || !s.DevicePresent)
                    return Finish(ledger,false,false,true,"验证中设备身份改变，请检查设备管理器。");
                bool connected = s.Fresh && !s.QueryFailed && !s.QueryDenied && s.Enabled && s.Radio == Radio.On &&
                    s.Link == Link.Connected && s.IpKnown && s.ValidIp;
                if (connected)
                {
                    connectedAt ??= clock.Tick;
                    if (clock.Tick - connectedAt >= 5000)
                        return Finish(ledger,true,s.Probes.Any(p=>p.Status==Reachability.Reachable),false,"无线连接恢复（连续两次，有效 IP，间隔至少 5 秒）。");
                }
                else connectedAt = null;
                if (clock.Tick + 5000 > deadline) break;
                await clock.Delay(TimeSpan.FromSeconds(5),cancellationToken);
            }
            return Finish(ledger,false,false,false,"网卡已启用，但验证窗口内未确认连接恢复。");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            policy.StoreHealthy = false;
            policy.Lock();
            journal("recovery-error",new { errorType = e.GetType().Name, begun });
            // A persisted pending transaction intentionally survives uncertain completion.
            return new(begun,false,false,true,"恢复/持久化发生异常，自动恢复已停用。请检查设备管理器及未完成事务。");
        }
        finally { Volatile.Write(ref active,0); }

        RecoveryResult Cancel(string detail) => new(false,false,false,policy.Phase==RecoveryPhase.LockedOut,detail);
        RecoveryResult Finish(RecoveryLedger saved, bool wireless, bool internet, bool unknown, string detail)
        {
            var pendingId = saved.Pending!.Id;
            store.Write(saved with { SavedUtc = clock.Utc, Pending = unknown ? saved.Pending : null,
                Attempts = saved.Attempts.Select(a=>a.Id==pendingId ? a with { Outcome = unknown ? "Unknown" : wireless ? "WirelessRestored" : "Failed" } : a).ToList() });
            policy.FinishAttempt(unknown);
            journal("recovery-result",new { id = pendingId, wireless, targetReachable = internet, unknown, detail });
            return new(true,wireless,internet,policy.Phase==RecoveryPhase.LockedOut,detail);
        }
    }
    public static bool SameTarget(AdapterIdentity a, AdapterIdentity b) => a.InterfaceGuid == b.InterfaceGuid &&
        string.Equals(a.PnpDeviceId,b.PnpDeviceId,StringComparison.OrdinalIgnoreCase);
}
