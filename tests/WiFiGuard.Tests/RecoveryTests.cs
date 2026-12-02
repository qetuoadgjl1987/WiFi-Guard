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
        public RecoveryLedger Read()=>Data;
        public void Write(RecoveryLedger ledger) { if (FailWrites) throw new IOException(); Data=ledger; }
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
        public CommandResult Result=new(true,false,false,false,"OK");
        public Task<CommandResult> RestartAsync(AdapterIdentity target,Guid transaction,CancellationToken ct)
        {
            Assert.Equal(Options.Identity,target); Assert.Equal(transaction,store.Data.Pending!.Id);
            Assert.Single(store.Data.Attempts); Restarts++; return Task.FromResult(Result);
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
}
