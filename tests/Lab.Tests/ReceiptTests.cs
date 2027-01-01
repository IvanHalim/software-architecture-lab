using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fund.Domain;
using Fund.Payouts;
using Fund.Storage;
using Xunit.Abstractions;

namespace Lab.Tests;

// These two reproductions also run against the original revision in an isolated checkout.
public sealed class ReceiptTests(ITestOutputHelper output) : PayoutTrace
{
    [Theory]
    [InlineData("payment", 40, 60, 1)]
    [InlineData("decline", 50, 50, 2)]
    [InlineData("missing", 40, 60, 1)]
    public async Task TwoLedgersAcrossRestart(string first, int free, int paid, int count)
    {
        var handler = new LedgerHandler(Provider);
        if (first == "missing")
            handler.Reply = receipt => handler.Posts.Count == 1
                ? JsonContent.Create(new { receipt.Transfer })
                : JsonContent.Create(receipt);
        using var http = Client(handler);
        var remote = new HttpProvider(http);
        var lab = new Experiment("modular", Folder, remote);
        var vote = await Open(lab, 50);
        var key = lab.Queue!.Inspect().Single().Transfer.Key;

        var dispatched = await lab.Run(new("dispatch", Fault: first == "decline" ? "decline" : null));
        var committed = Receipts();
        lab = new Experiment("modular", Folder, remote);
        var repeated = await lab.Run(vote);
        var final = await lab.Run(new("dispatch"));
        var receipts = Receipts();
        var book = final.Head;
        output.WriteLine($"{first}: available={book.Available} reserved={book.Reserved} paid={book.Paid} " +
            $"provider paid={receipts.Where(r => r.Paid).Sum(r => r.Transfer.Amount)} receipts={receipts.Count}");

        Assert.Equal((free, 0, paid), (book.Available, book.Reserved, book.Paid));
        Assert.Equal(count, receipts.Count);
        Assert.Equal(first == "decline" ? null : "insufficient_credits", repeated.Error);
        Assert.Equal(key, final.Outbox[0].Transfer.Key);
        if (first == "missing")
        {
            Assert.Equal(Delivery.Retry, dispatched.Delivery);
            Assert.Equal((40, 60, 0), (dispatched.Head.Available, dispatched.Head.Reserved, dispatched.Head.Paid));
            Assert.False(Assert.Single(dispatched.Outbox).Done);
            Assert.Equal(Delivery.Paid, final.Delivery);
            Assert.Equal([key, key], handler.Posts.Select(t => t.Key).ToArray());
        }
        CheckLedgers(dispatched, committed);
        CheckLedgers(repeated, committed);
        CheckLedgers(final, receipts);
    }

    [Fact]
    public async Task ImmediateRetriesStarveTheHealthyGrantEvenAcrossRestart()
    {
        var handler = new LedgerHandler(Provider) { Offline = t => t.GrantId == "G-01" };
        using var http = Client(handler);
        var remote = new HttpProvider(http);
        var lab = new Experiment("modular", Folder, remote);
        await Open(lab, 40);
        for (int i = 0; i < 8; i++)
        {
            if (i == 4) lab = new Experiment("modular", Folder, remote);
            var result = await lab.Run(new("dispatch"));
            Assert.Equal(Delivery.Retry, result.Delivery);
            CheckLedgers(result, Receipts());
        }
        var attempts = lab.Queue!.Inspect().Select(e => e.Attempts).ToArray();
        output.WriteLine($"G-01={attempts[0]} G-02={attempts[1]}");
        Assert.Equal([8, 0], attempts);
        Assert.Equal(8, handler.Posts.Count);
        Assert.All(handler.Posts, t => Assert.Equal("G-01", t.GrantId));
        Assert.Empty(Receipts());
    }
}

public abstract class PayoutTrace : InFolder
{
    private readonly Database ledger;
    protected LocalProvider Provider { get; }

    protected PayoutTrace()
    {
        ledger = new Database(Path.Combine(Folder, "remote.db"));
        Provider = new LocalProvider(ledger);
    }

    protected static async Task<Step> Open(Experiment lab, int second)
    {
        var opening = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "lost-reply.jsonl"))
            .Take(6).Select(line => JsonSerializer.Deserialize<Step>(line, JsonSerializerOptions.Web)!).ToArray();
        opening[2] = opening[2] with { Amount = second };
        foreach (var step in opening)
        {
            var result = await lab.Run(step);
            Assert.Equal(step == opening[^1] && second > 40 ? "insufficient_credits" : null, result.Error);
        }
        Assert.Equal(second > 40 ? 60 : 60 + second, lab.Fund.Read().Reserved);
        return opening[^1];
    }

    protected List<Receipt> Receipts() => ledger.Read(s => s.Query("""
        SELECT delivery_key,grant_id,member,amount,paid FROM receipts
        """, r => new Receipt(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)),
            r.GetBoolean(4))));

    protected static void CheckLedgers(Observation checkpoint, List<Receipt> ledger)
    {
        var book = checkpoint.Head;
        var keys = checkpoint.Outbox.ToDictionary(e => e.Transfer.Key);
        var remote = ledger.Where(r => keys.ContainsKey(r.Transfer.Key)).ToDictionary(r => r.Transfer.Key);
        int paid = remote.Values.Where(r => r.Paid).Sum(r => r.Transfer.Amount);
        Assert.InRange(paid, book.Paid, book.Paid + book.Reserved);
        Assert.InRange(book.Paid + book.Reserved, 0, Book.Capacity);
        Assert.Equal(book.Grants.Count(g => g.Stage is Stage.Reserved or Stage.Paid or Stage.Released), keys.Count);
        foreach (var (key, row) in keys)
        {
            var grant = book.Require(row.Transfer.GrantId);
            Assert.Equal(new Transfer(key, grant.Id, grant.Member, grant.Amount), row.Transfer);
            Assert.Equal(grant.Stage is Stage.Paid or Stage.Released, row.Done);
            if (remote.TryGetValue(key, out var receipt))
            {
                Assert.Equal(row.Transfer, receipt.Transfer);
                Assert.True(grant.Stage == Stage.Reserved || grant.Stage == (receipt.Paid ? Stage.Paid : Stage.Released));
            }
            else Assert.Equal(Stage.Reserved, grant.Stage);
        }
    }

    protected static HttpClient Client(HttpMessageHandler handler) =>
        new(handler) { BaseAddress = new Uri("http://127.0.0.1/") };

    protected sealed class LedgerHandler(LocalProvider provider, Func<string, Receipt?>? find = null) : HttpMessageHandler
    {
        public List<Transfer> Posts { get; } = [];
        public List<string> Lookups { get; } = [];
        public Func<Receipt, HttpContent> Reply { get; set; } = receipt => JsonContent.Create(receipt);
        public Func<Transfer, bool> Offline { get; set; } = _ => false;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                var key = request.RequestUri!.Segments.Last();
                Lookups.Add(key);
                Assert.NotNull(find);
                var saved = find(key);
                return saved == null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = Reply(saved) };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            var payment = (await request.Content!.ReadFromJsonAsync<PaymentRequest>(token))!;
            Posts.Add(payment.Transfer);
            if (Offline(payment.Transfer)) return new(HttpStatusCode.ServiceUnavailable);
            var receipt = await provider.Send(payment, token);
            return new(HttpStatusCode.OK) { Content = Reply(receipt) };
        }
    }
}
