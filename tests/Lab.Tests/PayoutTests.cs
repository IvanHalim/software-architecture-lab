using Fund.Adapters;
using Fund.Application;
using Fund.Domain;
using Fund.Payouts;
using Fund.Storage;

namespace Lab.Tests;

public sealed class PayoutTests : InFolder
{
    private Experiment Seed(IProvider? provider = null)
    {
        var lab = new Experiment("modular", Folder, provider);
        lab.Seed();
        return lab;
    }

    [Fact]
    public async Task UnknownOutcomeStaysReservedUntilRetry()
    {
        var lab = Seed();
        Assert.Equal(Delivery.Retry, await lab.Worker!.Step(Fault.Unavailable));
        Assert.Equal(0, lab.Ledger!.Count);
        Assert.Equal(60, lab.Fund.Read().Reserved);
        Assert.False(lab.Queue!.Inspect().Single().Done);
        Assert.Equal(Delivery.Paid, await lab.Worker.Step());
        Assert.Equal(Delivery.Empty, await lab.Worker.Step());
        Assert.Equal(60, lab.Fund.Read().Paid);
        Assert.Equal(40, lab.Fund.Read().Available);
    }

    [Fact]
    public async Task LostReplySurvivesRestartAndCannotChangeAnExistingDecision()
    {
        var lab = Seed();
        var key = lab.Queue!.Inspect().Single().Transfer.Key;
        Assert.Equal(Delivery.Interrupted, await lab.Worker!.Step(Fault.LostReply));
        Assert.Equal(60, lab.Fund.Read().Reserved);
        Assert.Equal(1, lab.Ledger!.Count);
        var restarted = new Experiment("modular", Folder);
        // The first receipt wins even when the second attempt asks for a decline.
        Assert.Equal(Delivery.Paid, await restarted.Worker!.Step(Fault.Decline));
        Assert.Equal(1, restarted.Ledger!.Count);
        var row = Assert.Single(restarted.Queue!.Inspect());
        Assert.Equal(key, row.Transfer.Key);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.Done);
        Assert.Equal(60, restarted.Fund.Read().Paid);
    }

    [Fact]
    public async Task ExplicitDeclineCompensatesOnceAndTheBlockedVoteCanNowSucceed()
    {
        var lab = Seed();
        var vote = new Vote("G-02", "Deni", true);
        Expect("insufficient_credits", () => lab.Fund.Submit(vote));
        Assert.Equal(Delivery.Released, await lab.Worker!.Step(Fault.Decline));
        Assert.Equal(100, lab.Fund.Read().Available);
        Assert.Equal(Stage.Released, lab.Fund.Read().Require("G-01").Stage);
        var sink = (ISettlementSink)lab.Fund;
        sink.Resolve("G-01", false);
        Expect("conflicting_receipt", () => sink.Resolve("G-01", true));
        lab.Fund.Submit(vote);
        Assert.Equal(Delivery.Paid, await lab.Worker.Step());
        Assert.Equal(50, lab.Fund.Read().Available);
        Assert.Equal(2, lab.Ledger!.Count);
    }

    [Fact]
    public void LocalFailureAfterEnqueueRollsBackBothRows()
    {
        var db = new Database(Path.Combine(Folder, "fund.db"));
        var queue = new Outbox(db);
        var handler = new GrantHandler(new SqliteBookStore(db, (s, fact) =>
        {
            Outbox.OnFact(s, fact);
            if (fact.Kind == Kind.Reserved) throw new IOException("Injected before commit");
        }));
        handler.Submit(new Propose("x", "Ayu", 50));
        handler.Submit(new Vote("x", "Bima", true));
        Assert.Throws<IOException>(() => handler.Submit(new Vote("x", "Citra", true)));
        Assert.Empty(queue.Inspect());
        Assert.Single(handler.Read().Require("x").Yes);
        Assert.Equal(100, handler.Read().Available);
    }

    [Fact]
    public async Task SameKeyWithDifferentPayloadIsRejected()
    {
        var provider = new LocalProvider(new Database(Path.Combine(Folder, "remote.db")));
        var transfer = new Transfer("id", "x", "Ayu", 50);
        await provider.Send(new(transfer, false), default);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.Send(new(transfer with { Amount = 20 }, false), default));
        Assert.Equal(1, provider.Count);
    }

    [Fact]
    public async Task TwoWorkersCanDeliverTheSameEnvelopeConcurrently()
    {
        var provider = new Rendezvous(new LocalProvider(new Database(Path.Combine(Folder, "remote.db"))));
        var left = Seed(provider);
        var right = new Experiment("modular", Folder, provider);
        var results = await Task.WhenAll(left.Worker!.Step(), right.Worker!.Step());
        Assert.All(results, r => Assert.Equal(Delivery.Paid, r));
        Assert.Equal(1, provider.Count);
        Assert.Equal(60, left.Fund.Read().Paid);
        Assert.Equal(2, left.Queue!.Inspect().Single().Attempts);
    }

    private sealed class Rendezvous(LocalProvider provider) : IProvider
    {
        private int arrivals;
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Count => provider.Count;

        public Task<Receipt?> Lookup(Transfer expected, CancellationToken token) => provider.Lookup(expected, token);

        public async Task<Receipt> Send(PaymentRequest request, CancellationToken token)
        {
            if (Interlocked.Increment(ref arrivals) == 2) ready.SetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            return await provider.Send(request, token);
        }
    }
}
