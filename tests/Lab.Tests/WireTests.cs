using System.Net;
using System.Text;
using System.Text.Json;
using Fund.Domain;
using Fund.Payouts;

namespace Lab.Tests;

public sealed class WireTests : PayoutTrace
{
    public static TheoryData<string> InvalidReplies => new()
    {
        "", "{", "null", "[]", "{}", """{"transfer":T}""",
        """{"transfer":T,"paid":null}""", """{"transfer":T,"paid":"false"}""",
        """{"transfer":T,"paid":0}""", """{"transfer":T,"paid":1}""",
        """{"transfer":T,"paid":true,"paid":false}""", """{"transfer":T,"paid":false,"paid":false}""",
        """{"transfer":T,"paid":true,"pa\u0069d":false}""",
        """{"transfer":T,"Paid":true,"paid":false}""", """{"transfer":T,"transfer":T,"paid":false}""",
        """{"transfer":null,"paid":false}""", """{"paid":false}""",
        "key", "grantId", "member", "amount", "duplicateAmount", "stringAmount",
        "timeout", "network", "http-400", "http-503"
    };

    [Theory, MemberData(nameof(InvalidReplies))]
    public async Task UntrustedRepliesCannotSettleADeliveryOrLookup(string fault)
    {
        foreach (var policy in new[] { RetryPolicy.Immediate, RetryPolicy.Scheduled })
        {
            var folder = Path.Combine(Folder, policy.ToString());
            Transfer? expected = null;
            using var http = Client(new Handler(_ => Failure(fault, expected!)));
            var lab = new Experiment("modular", folder, new HttpProvider(http), policy);
            lab.Seed();
            expected = lab.Queue!.Inspect().Single().Transfer;
            foreach (var step in new[] { new Step("dispatch"), new Step("reconcile", "G-01") })
            {
                var result = await lab.Run(step);
                Assert.Equal(step.Op == "dispatch" ? Delivery.Retry : Delivery.Unresolved, result.Delivery);
                Assert.False(string.IsNullOrWhiteSpace(result.Reason));
                Assert.Equal(Stage.Reserved, result.Head.Require("G-01").Stage);
                Assert.Equal(60, result.Head.Reserved);
                var row = Assert.Single(result.Outbox);
                Assert.False(row.Done);
                Assert.Equal(expected, row.Transfer);
                Assert.Equal(1, row.Attempts);
                Assert.False(string.IsNullOrWhiteSpace(row.LastFailure));
            }
        }
    }

    private static HttpResponseMessage Failure(string fault, Transfer expected)
    {
        var transfer = fault switch
        {
            "timeout" => throw new TaskCanceledException("timeout"),
            "network" => throw new HttpRequestException("connection refused"),
            "key" => expected with { Key = "another" },
            "grantId" => expected with { GrantId = "G-02" },
            "member" => expected with { Member = "Bima" },
            "amount" => expected with { Amount = 59 },
            _ => expected
        };
        var status = fault switch
        {
            "http-400" => HttpStatusCode.BadRequest,
            "http-503" => HttpStatusCode.ServiceUnavailable,
            _ => HttpStatusCode.OK
        };
        // Even a perfectly formed decline in an error response cannot release the credits.
        var decline = JsonSerializer.Serialize(new Receipt(transfer, false), JsonSerializerOptions.Web);
        var json = fault switch
        {
            "duplicateAmount" => decline.Replace("\"amount\":60", "\"amount\":42,\"amount\":60"),
            "stringAmount" => decline.Replace("\"amount\":60", "\"amount\":\"60\""),
            _ when transfer != expected || status != HttpStatusCode.OK => decline,
            _ => fault.Replace("T", JsonSerializer.Serialize(transfer, JsonSerializerOptions.Web))
        };
        return new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    [Theory]
    [InlineData("dispatch")]
    [InlineData("reconcile")]
    public async Task CallerCancellationPropagatesAndLeavesWorkRecoverable(string op)
    {
        using var cancel = new CancellationTokenSource();
        using var http = Client(new Handler(token =>
        {
            cancel.Cancel();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Token did not reach the handler");
        }));
        var lab = new Experiment("modular", Folder, new HttpProvider(http), RetryPolicy.Scheduled);
        lab.Seed();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lab.Run(new(op, "G-01"), cancel.Token));
        Assert.Equal(60, lab.Fund.Read().Reserved);
        var reopened = new Experiment("modular", Folder, Provider);
        var row = reopened.Queue!.Inspect().Single();
        Assert.Equal(op == "dispatch" ? 1 : 0, row.Attempts);
        if (op == "dispatch")
        {
            Assert.Equal(Delivery.Deferred, await reopened.Worker!.Step());
            await reopened.Run(new("advance"));
        }
        Assert.Equal(Delivery.Paid, await reopened.Worker!.Step());
    }

    private sealed class Handler(Func<CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(token));
    }
}
