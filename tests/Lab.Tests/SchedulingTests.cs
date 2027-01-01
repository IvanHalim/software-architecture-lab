using System.Net.Http.Json;
using Fund.Domain;
using Fund.Payouts;
using Fund.Storage;
using Xunit.Abstractions;

namespace Lab.Tests;

public sealed class SchedulingTests(ITestOutputHelper output) : PayoutTrace
{
    [Fact]
    public async Task EarliestDeadlineWinsEvenWhenBothAreEligible()
    {
        var lab = new Experiment("modular", Folder, Provider, RetryPolicy.Scheduled);
        await Open(lab, 40);
        // The tie at zero follows insertion order. At tick 1 both are due but G-02 has waited longer.
        var failed = await lab.Run(new("dispatch", Fault: "unavailable"));
        Assert.Equal(1, failed.Outbox[0].NextTick);
        Assert.Equal(0, failed.Outbox[1].NextTick);
        await lab.Run(new("advance"));
        var paid = await lab.Run(new("dispatch"));
        Assert.Equal("G-02", Assert.Single(Receipts()).Transfer.GrantId);
        Assert.Equal("G-01", paid.NextId);
        Assert.Throws<ArgumentException>(() => lab.Queue!.Resume("G-02"));
        Assert.Throws<ArgumentException>(() => lab.Queue!.SetPolicy(RetryPolicy.Immediate));
        CheckLedgers(paid, Receipts());
    }

    [Fact]
    public async Task AHealthyGrantPassesTheDeferredOneAndReviewNeedsAnExplicitResume()
    {
        bool offline = true;
        var handler = new LedgerHandler(Provider, Provider.Find) { Offline = t => offline && t.GrantId == "G-01" };
        using var http = Client(handler);
        var remote = new HttpProvider(http);
        var lab = new Experiment("modular", Folder, remote, RetryPolicy.Scheduled);
        await Open(lab, 40);
        var original = lab.Queue!.Inspect()[0].Transfer;

        async Task<Observation> Dispatch(long tick, Delivery outcome, long? due)
        {
            var result = await lab.Run(new("dispatch"));
            Assert.Equal(tick, result.Tick);
            Assert.Equal(outcome, result.Delivery);
            Assert.Equal(due, result.Outbox[0].NextTick);
            CheckLedgers(result, Receipts());
            return result;
        }

        var first = await Dispatch(0, Delivery.Retry, 1);
        Assert.Contains("503", first.Reason);
        var healthy = await Dispatch(0, Delivery.Paid, 1);
        Assert.Equal((60, 40), (healthy.Head.Reserved, healthy.Head.Paid));
        lab = new Experiment("modular", Folder, remote);
        await Dispatch(0, Delivery.Deferred, 1);
        await lab.Run(new("advance"));
        await Dispatch(1, Delivery.Retry, 3);
        await lab.Run(new("advance"));
        await Dispatch(2, Delivery.Deferred, 3);
        await lab.Run(new("advance"));
        await Dispatch(3, Delivery.Review, null);
        lab = new Experiment("modular", Folder, remote);
        var review = await Dispatch(3, Delivery.Review, null);
        Assert.True(review.Outbox[0].Review);
        Assert.Equal(3, review.Outbox[0].Attempts);
        output.WriteLine($"Review at tick {review.Tick}: G-01={review.Outbox[0].Attempts} G-02={review.Outbox[1].Attempts}");
        Assert.Contains("503", review.Outbox[0].LastFailure);
        Assert.Equal(["G-01", "G-02", "G-01", "G-01"], handler.Posts.Select(t => t.GrantId).ToArray());
        Assert.Equal(60, review.Head.Reserved);
        var missing = await lab.Run(new("reconcile", "G-01"));
        Assert.Equal(Delivery.Unresolved, missing.Delivery);
        Assert.True(missing.Outbox[0].Review);
        Assert.Null(Provider.Find(original.Key));
        Assert.Equal(60, missing.Head.Reserved);
        var resumed = await lab.Run(new("resume", "G-01"));
        Assert.Equal(Delivery.Resumed, resumed.Delivery);
        Assert.Equal(3, resumed.Outbox[0].Attempts);
        Assert.Equal(0, resumed.Outbox[0].CycleAttempts);
        Assert.Equal(original, resumed.Outbox[0].Transfer);
        Assert.Equal(4, handler.Posts.Count);
        offline = false;
        var final = await Dispatch(3, Delivery.Paid, null);
        Assert.Equal(original, handler.Posts.Last());
        Assert.Equal(4, final.Outbox[0].Attempts);
        Assert.Equal(100, final.Head.Paid);
        Assert.Equal(2, Provider.Count);
        Assert.Equal(100, Receipts().Where(r => r.Paid).Sum(r => r.Transfer.Amount));
        Assert.Equal(Delivery.Empty, await lab.Worker!.Step());
    }

    [Fact]
    public async Task LookupAfterThreeUnreadableRepliesSettlesOnceWithoutPostingAgain()
    {
        var handler = new LedgerHandler(Provider, Provider.Find) { Reply = _ => new StringContent("{") };
        using var http = Client(handler);
        var remote = new HttpProvider(http);
        var lab = new Experiment("modular", Folder, remote, RetryPolicy.Scheduled);
        await Open(lab, 50);
        foreach (int delay in new[] { 0, 1, 2 })
        {
            for (int i = 0; i < delay; i++) await lab.Run(new("advance"));
            var step = await lab.Run(new("dispatch"));
            Assert.Equal(delay == 2 ? Delivery.Review : Delivery.Retry, step.Delivery);
            Assert.Equal(60, step.Head.Reserved);
            CheckLedgers(step, Receipts());
        }
        lab = new Experiment("modular", Folder, remote);
        var original = lab.Queue!.Inspect().Single().Transfer;
        handler.Reply = receipt => JsonContent.Create(new Receipt(receipt.Transfer with { Amount = 40 }, false));
        var mismatch = await lab.Run(new("reconcile", "G-01"));
        Assert.Equal(Delivery.Unresolved, mismatch.Delivery);
        Assert.True(mismatch.Outbox.Single().Review);
        Assert.Equal(60, mismatch.Head.Reserved);
        handler.Reply = receipt => JsonContent.Create(receipt);
        for (int i = 0; i < 2; i++)
        {
            var settled = await lab.Run(new("reconcile", "G-01"));
            Assert.Equal(Delivery.Paid, settled.Delivery);
            Assert.Equal(60, settled.Head.Paid);
            Assert.True(settled.Outbox.Single().Done);
            Assert.False(settled.Outbox.Single().Review);
            Assert.Equal(3, settled.Outbox.Single().Attempts);
            CheckLedgers(settled, Receipts());
        }
        Assert.Equal(3, handler.Posts.Count);
        Assert.All(handler.Posts, t => Assert.Equal(original, t));
        Assert.Equal([original.Key, original.Key, original.Key], handler.Lookups.ToArray());
        Assert.Equal(1, Provider.Count);

        handler.Reply = receipt => JsonContent.Create(receipt with { Paid = false });
        var conflict = await lab.Run(new("reconcile", "G-01"));
        Assert.Equal("conflicting_receipt", conflict.Error);
        CheckLedgers(conflict, Receipts());
    }

    [Fact]
    public async Task AStoredDeclineCanAlsoBeReconciled()
    {
        var lab = new Experiment("modular", Folder, Provider, RetryPolicy.Scheduled);
        lab.Seed();
        var transfer = lab.Queue!.Inspect().Single().Transfer;
        await Provider.Send(new(transfer, true), default);
        var declined = await lab.Run(new("reconcile", "G-01"));
        Assert.Equal(Delivery.Released, declined.Delivery);
        Assert.Equal(100, declined.Head.Available);
        Assert.Equal(0, declined.Outbox.Single().Attempts);
        CheckLedgers(declined, Receipts());
    }

    [Fact]
    public void ReopeningLegacyOutboxKeepsCompletedAndUnfinishedRows()
    {
        var db = new Database(Path.Combine(Folder, "modular.db"));
        db.Write(s => s.Execute("""
            CREATE TABLE outbox (
              delivery_key TEXT PRIMARY KEY, grant_id TEXT UNIQUE NOT NULL,
              member TEXT NOT NULL, amount INTEGER NOT NULL,
              attempts INTEGER NOT NULL DEFAULT 0, done INTEGER NOT NULL DEFAULT 0
            );
            INSERT INTO outbox VALUES ('old','G-01','Ayu',60,4,0), ('finished','G-02','Bima',40,2,1);
            """));
        for (int i = 0; i < 2; i++)
        {
            var rows = new Outbox(db).Inspect();
            Assert.Equal(new Transfer("old", "G-01", "Ayu", 60), rows[0].Transfer);
            Assert.Equal((4, false), (rows[0].Attempts, rows[0].Done));
            Assert.Equal(0, rows[0].NextTick);
            Assert.Equal((2, true), (rows[1].Attempts, rows[1].Done));
            Assert.Null(rows[1].NextTick);
        }
    }
}
