using WiFiGuard.Core;
using Xunit;
using static WiFiGuard.Tests.HealthPolicyTests;

namespace WiFiGuard.Tests;

public class RecoveryTests
{
    private sealed class Store(FakeClock c) : IRecoveryStore
    {
        public RecoveryLedger Data=new() { Target=Options.Identity, SavedUtc=c.Utc, Attempts=[] };
        public bool FailWrites;
        public Action? AfterWrite;
        public RecoveryLedger Read()=>Data;
        public void Write(RecoveryLedger ledger) { if (FailWrites) throw new IOException(); Data=ledger; AfterWrite?.Invoke(); }
    }
    private sealed class Source(FakeClock c) : ISnapshotSource
    {
        public Func<int,Snapshot> Next=_=>Sample(c);
        private int calls;
        public Task<Snapshot> CollectAsync(bool scan,bool probe,CancellationToken ct)=>Task.FromResult(Next(calls++));
        public void Invalidate() { }
    }
    private sealed class Executor(Store store) : IRecoveryExecutor
    {
        public int Restarts,Enables;
        public Func<Task>? DuringRestart;
        public CommandResult Result=new(true,false,false,false,"OK");
        public async Task<CommandResult> RestartAsync(AdapterIdentity target,Guid transaction,CancellationToken ct)
        {
            Assert.Equal(Options.Identity,target); Assert.Equal(transaction,store.Data.Pending!.Id);
            Assert.Single(store.Data.Attempts); Restarts++;
            if (DuringRestart is not null) await DuringRestart();
            return Result;
        }
        public Task<CommandResult> EnableCleanupAsync(AdapterIdentity target,Guid transaction,CancellationToken ct)
        { Enables++; return Task.FromResult(new CommandResult(true,false,false,false,"OK")); }
    }
    [Fact] public async Task R08_R09_DurableAttemptPrecedesCommandAndTwoSeparatedSamplesVerifyWireless()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store); var source=new Source(c);
        var co=new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.True(r.Attempted); Assert.True(r.WirelessRestored); Assert.True(r.TargetReachable);
        Assert.Null(store.Data.Pending); Assert.Equal(1,ex.Restarts); Assert.Equal(RecoveryPhase.Cooldown,p.Phase);
        Assert.Equal("WirelessRestored",Assert.Single(store.Data.Attempts).Outcome);
    }
    [Fact] public async Task R10_CommandSuccessAloneDoesNotProveRecovery()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store); var source=new Source(c) { Next=_=>Fault(c) };
        var co=new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.True(r.Attempted); Assert.False(r.WirelessRestored); Assert.Equal(1,ex.Restarts);
        Assert.Null(store.Data.Pending); Assert.Single(p.Attempts);
    }
    [Fact] public async Task R11_WirelessAndInternetOutcomesAreIndependent()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store);
        var source=new Source(c) { Next=_=>Sample(c) with { Probes=[new(Reachability.Failed,"upstream")] } };
        var co=new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.True(r.WirelessRestored); Assert.False(r.TargetReachable); Assert.Equal(1,ex.Restarts);
    }
    [Theory] [InlineData(true)] [InlineData(false)] public async Task R12_UnknownOrTimeoutRemainsPendingAndLocked(bool timeout)
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store) { Result=new(false,timeout,true,false,"unknown") };
        var co=new RecoveryCoordinator(Options,c,p,new Source(c),store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.True(r.Locked); Assert.NotNull(store.Data.Pending); Assert.Equal(RecoveryPhase.LockedOut,p.Phase);
        Assert.Single(p.Attempts); Assert.Equal(0,ex.Enables);
    }
    [Fact] public async Task R13_OnlyAttestedOwnedDisabledStateGetsOneCleanup()
    {
        foreach (bool owned in new[] {true,false})
        {
            var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store) { Result=new(true,false,false,owned,"disabled") };
            var source=new Source(c) { Next=i=>i==1 ? Sample(c) with { Enabled=false } : Sample(c) };
            var co=new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{});
            var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
            Assert.Equal(owned?1:0,ex.Enables); Assert.Equal(!owned,r.Locked);
        }
    }
    [Fact] public async Task R07_R16_ExecuteTimeOffPauseOrIdentityChangeCancelsWithoutAttempt()
    {
        for (int i=0;i<4;i++)
        {
            var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store);
            var s=i switch { 0=>Fault(c) with {Radio=Radio.Off},1=>Fault(c) with {IdentityMatches=false},
                2=>Fault(c) with {Target=new(Guid.NewGuid(),"replacement")},_=>Fault(c) };
            var source=new Source(c) { Next=_=>s };
            var co=new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{});
            var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>i==3,default);
            Assert.False(r.Attempted); Assert.Equal(0,ex.Restarts); Assert.Empty(store.Data.Attempts);
        }
    }
    [Fact] public async Task L05_PersistenceFailurePreventsAnyModifyingCommand()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c) {FailWrites=true}; var ex=new Executor(store);
        var co=new RecoveryCoordinator(Options,c,p,new Source(c),store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.True(r.Locked); Assert.False(r.Attempted); Assert.Equal(0,ex.Restarts);
    }
    [Fact] public async Task R07_AutoCancelsIfTheNetworkRecoversDuringFinalRecheck()
    {
        var c=new FakeClock(); var p=Policy(c);
        Feed(p,c); c.Advance(15); Feed(p,c); c.Advance(15); Feed(p,c); c.Advance(15);
        var trigger=Fault(c); Assert.True(Feed(p,c,trigger).Allowed);
        var store=new Store(c); var ex=new Executor(store);
        var co=new RecoveryCoordinator(Options,c,p,new Source(c),store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(trigger,HealthEvaluator.Evaluate(trigger,Options),false,()=>false,default);
        Assert.False(r.Attempted); Assert.Equal(0,ex.Restarts); Assert.Empty(store.Data.Attempts);
    }
    [Fact] public async Task R07_PauseDuringFinalRecheckPreventsTheCommand()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store); bool paused=false;
        var source=new Source(c) { Next=_=> { paused=true; return Fault(c); } };
        var co=new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>paused,default);
        Assert.False(r.Attempted); Assert.Equal(0,ex.Restarts);
    }
    [Fact] public async Task R08_ConcurrentRecoveryRequestNeverOverlapsTheFirstCommand()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ex=new Executor(store) { DuringRestart=()=>release.Task };
        var co=new RecoveryCoordinator(Options,c,p,new Source(c),store,ex,(_,_)=>{});
        var first=co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.Equal(1,ex.Restarts);
        var second=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.False(second.Attempted); release.SetResult(); await first; Assert.Equal(1,ex.Restarts);
    }
    [Fact] public async Task R14_PauseDuringRestartNeverPerformsCleanupAgainstUserIntent()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c); bool paused=false;
        var ex=new Executor(store) { Result=new(true,false,false,true,"disabled"),DuringRestart=()=> { paused=true; return Task.CompletedTask; } };
        var source=new Source(c) { Next=i=>i==0 ? Fault(c) : Fault(c) with {Enabled=false} };
        var co=new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{});
        var r=await co.RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>paused,default);
        Assert.True(r.Locked); Assert.Equal(0,ex.Enables); Assert.NotNull(store.Data.Pending);
    }
    [Fact] public async Task I03_GenerationChangeDuringFinalRecheckCancelsTheRequest()
    {
        var c=new FakeClock(); var p=Policy(c); var store=new Store(c); var ex=new Executor(store);
        var source=new Source(c) {Next=_=>Fault(c) with {Generation=1}};
        var r=await new RecoveryCoordinator(Options,c,p,source,store,ex,(_,_)=>{})
            .RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>false,default);
        Assert.False(r.Attempted); Assert.Equal(0,ex.Restarts); Assert.Empty(store.Data.Attempts);
    }
    [Fact] public async Task R07_PauseArrivingDuringDurableWriteStillPreventsTheCommand()
    {
        var c=new FakeClock(); var p=Policy(c); bool paused=false;
        var store=new Store(c) {AfterWrite=()=>paused=true}; var ex=new Executor(store);
        var r=await new RecoveryCoordinator(Options,c,p,new Source(c),store,ex,(_,_)=>{})
            .RecoverAsync(Fault(c),HealthEvaluator.Evaluate(Fault(c),Options),true,()=>paused,default);
        Assert.Equal(0,ex.Restarts); Assert.Null(store.Data.Pending); Assert.Single(store.Data.Attempts);
        Assert.False(r.WirelessRestored);
    }
}
