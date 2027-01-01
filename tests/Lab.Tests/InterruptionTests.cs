using Fund.Adapters;
using Fund.Application;
using Fund.Domain;
using Fund.Payouts;
using Fund.Storage;

namespace Lab.Tests;

public sealed class InterruptionTests : PayoutTrace
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateFailureCannotUndoACompetingSettlement(bool reconcile)
    {
        var blocked = new PausedProvider(Provider, commit: reconcile);
        var left = new Experiment("modular", Folder, blocked, RetryPolicy.Scheduled);
        left.Seed();
        var delayed = left.Worker!.Step();
        await blocked.Claimed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // A second writer can open the fund while the first worker awaits the provider.
        var right = new Experiment("modular", Folder, Provider);
        Assert.Equal(Delivery.Deferred, await right.Worker!.Step());
        Assert.Equal(1, right.Queue!.Inspect().Single().Attempts);
        if (reconcile)
            Assert.Equal(Delivery.Paid, (await right.Worker.Reconcile("G-01")).Delivery);
        else
        {
            await right.Run(new("advance"));
            Assert.Equal(Delivery.Paid, await right.Worker.Step());
        }
        blocked.Continue.SetResult();
        Assert.Equal(Delivery.Unresolved, await delayed);

        var after = await left.Run(new("read"));
        var row = Assert.Single(after.Outbox);
        Assert.True(row.Done);
        Assert.False(row.Review);
        Assert.Null(row.NextTick);
        Assert.Null(row.LastFailure);
        Assert.Equal(reconcile ? 1 : 2, row.Attempts);
        Assert.Equal(Delivery.Empty, await left.Worker.Step());
        CheckLedgers(after, Receipts());
    }

    [Fact]
    public async Task AbandonedThirdClaimGoesToReviewEvenIfNoProviderCallCompleted()
    {
        var lab = new Experiment("modular", Folder, new CrashingProvider(), RetryPolicy.Scheduled);
        lab.Seed();
        foreach (int delay in new[] { 0, 1, 2 })
        {
            for (int i = 0; i < delay; i++) await lab.Run(new("advance"));
            await Assert.ThrowsAsync<SimulatedCrash>(() => lab.Worker!.Step());
            lab = new Experiment("modular", Folder, new CrashingProvider());
        }
        var row = lab.Queue!.Inspect().Single();
        Assert.True(row.Review);
        Assert.Equal(3, row.Attempts);
        Assert.NotNull(row.LastFailure);
        Assert.Equal(60, lab.Fund.Read().Reserved);
        Assert.Equal(Delivery.Review, await lab.Worker!.Step());
        var resumed = new Experiment("modular", Folder, Provider);
        await resumed.Run(new("resume", "G-01"));
        Assert.Equal(Delivery.Paid, await resumed.Worker!.Step());
        Assert.Equal(row.Transfer, Assert.Single(Receipts()).Transfer);
    }

    [Fact]
    public async Task RollbackOfLocalSettlementAfterRemoteCommitCanBeReconciled()
    {
        var db = new Database(Path.Combine(Folder, "modular.db"));
        var lab = new Experiment("modular", Folder, Provider, RetryPolicy.Scheduled);
        lab.Seed();
        var sink = new GrantHandler(new SqliteBookStore(db, (session, fact) =>
        {
            Outbox.OnFact(session, fact);
            if (fact.Kind == Kind.Paid) throw new SimulatedCrash();
        }));
        var worker = new Worker(lab.Queue!, Provider, sink);
        await Assert.ThrowsAsync<SimulatedCrash>(() => worker.Step());
        var restarted = new Experiment("modular", Folder, Provider);
        var interrupted = await restarted.Run(new("read"));
        Assert.True(Assert.Single(Receipts()).Paid);
        Assert.False(interrupted.Outbox.Single().Done);
        Assert.Equal(60, interrupted.Head.Reserved);
        CheckLedgers(interrupted, Receipts());
        await Assert.ThrowsAsync<SimulatedCrash>(() => worker.Reconcile("G-01"));
        Assert.False(lab.Queue!.Inspect().Single().Done);
        Assert.Equal(60, lab.Fund.Read().Reserved);
        var final = await restarted.Run(new("reconcile", "G-01"));
        Assert.Equal(60, final.Head.Paid);
        Assert.Equal(1, final.Outbox.Single().Attempts);
        CheckLedgers(final, Receipts());
    }

    [Fact]
    public async Task ScheduledLostReplyRecoversWithTheSameKeyAfterRestart()
    {
        var lab = new Experiment("modular", Folder, Provider, RetryPolicy.Scheduled);
        lab.Seed();
        var lost = await lab.Run(new("dispatch", Fault: "lostReply"));
        Assert.Equal(Delivery.Interrupted, lost.Delivery);
        Assert.Equal(1, lost.Outbox.Single().NextTick);
        CheckLedgers(lost, Receipts());
        var restarted = new Experiment("modular", Folder, Provider);
        Assert.Equal(Delivery.Deferred, await restarted.Worker!.Step());
        await restarted.Run(new("advance"));
        Assert.Equal(Delivery.Paid, await restarted.Worker.Step(Fault.Decline));
        Assert.Equal(lost.Outbox.Single().Transfer, Assert.Single(Receipts()).Transfer);
    }

    private sealed class SimulatedCrash : Exception;

    private sealed class CrashingProvider : IProvider
    {
        public Task<Receipt> Send(PaymentRequest request, CancellationToken token) => throw new SimulatedCrash();
        public Task<Receipt?> Lookup(Transfer transfer, CancellationToken token) => throw new SimulatedCrash();
    }

    private sealed class PausedProvider(LocalProvider provider, bool commit) : IProvider
    {
        public readonly TaskCompletionSource Claimed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Receipt> Send(PaymentRequest request, CancellationToken token)
        {
            if (commit) await provider.Send(request, token);
            Claimed.SetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            throw new HttpRequestException("Late failure");
        }

        public Task<Receipt?> Lookup(Transfer transfer, CancellationToken token) => provider.Lookup(transfer, token);
    }
}
