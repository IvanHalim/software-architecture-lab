using System.Net.Http.Json;
using Fund.Storage;

namespace Fund.Payouts;

public sealed record PaymentRequest(Transfer Transfer, bool SimulateDecline);
public sealed record Receipt(Transfer Transfer, bool Paid);

public interface IProvider
{
    Task<Receipt> Send(PaymentRequest request, CancellationToken token);
}

// A second database stands in for a provider-owned ledger. A decline is also a durable decision.
public sealed class LocalProvider : IProvider
{
    private readonly Database ledger;

    public LocalProvider(Database ledger)
    {
        this.ledger = ledger;
        ledger.Write(s => s.Execute("""
            CREATE TABLE IF NOT EXISTS receipts (
              delivery_key TEXT PRIMARY KEY, grant_id TEXT NOT NULL, member TEXT NOT NULL,
              amount INTEGER NOT NULL, paid INTEGER NOT NULL
            )
            """));
    }

    public Task<Receipt> Send(PaymentRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var t = request.Transfer;
        Receipt? result = null;
        ledger.Write(s =>
        {
            s.Execute("""
                INSERT INTO receipts VALUES(@p0,@p1,@p2,@p3,@p4)
                ON CONFLICT(delivery_key) DO NOTHING
                """, t.Key, t.GrantId, t.Member, t.Amount, !request.SimulateDecline);
            result = s.Query("""
                SELECT delivery_key,grant_id,member,amount,paid FROM receipts WHERE delivery_key=@p0
                """, r => new Receipt(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)),
                r.GetBoolean(4)), t.Key).Single();
            if (result.Transfer != t) throw new InvalidDataException("Key reused with different payload");
        });
        return Task.FromResult(result!);
    }

    public long Count => ledger.Read(s => s.Number("SELECT COUNT(*) FROM receipts"));
}

public sealed class HttpProvider(HttpClient http) : IProvider
{
    public async Task<Receipt> Send(PaymentRequest request, CancellationToken token)
    {
        using var response = await http.PostAsJsonAsync("receipts", request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<Receipt>(token)
            ?? throw new InvalidDataException("Missing receipt");
    }
}
