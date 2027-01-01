using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fund.Storage;

namespace Fund.Payouts;

public sealed record PaymentRequest(Transfer Transfer, bool SimulateDecline,
    bool OmitDecision = false, bool SimulateUnavailable = false)
{
    // Damage only the reply, never the persisted decision.
    public object Reply(Receipt receipt) => OmitDecision ? new { receipt.Transfer } : receipt;
}

public sealed record Receipt(Transfer Transfer, bool Paid);

public interface IProvider
{
    Task<Receipt> Send(PaymentRequest request, CancellationToken token);
    Task<Receipt?> Lookup(Transfer expected, CancellationToken token);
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

    private static Receipt? Find(Session s, string key) => s.Query("""
        SELECT delivery_key,grant_id,member,amount,paid FROM receipts WHERE delivery_key=@p0
        """, r => new Receipt(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)),
        r.GetBoolean(4)), key).SingleOrDefault();

    public Receipt? Find(string key) => ledger.Read(s => Find(s, key));

    public Task<Receipt?> Lookup(Transfer expected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Find(expected.Key));
    }

    public Receipt Record(PaymentRequest request, CancellationToken token)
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
            result = Find(s, t.Key)!;
            if (result.Transfer != t) throw new InvalidDataException("Key reused with different payload");
        });
        return result!;
    }

    public Task<Receipt> Send(PaymentRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.SimulateUnavailable)
            throw new HttpRequestException("Provider offline", null, HttpStatusCode.ServiceUnavailable);
        var receipt = Record(request, token);
        // Even the single-process exercise feeds the damaged JSON to the HTTP reader.
        if (request.OmitDecision)
            return Task.FromResult(HttpProvider.Parse(JsonSerializer.SerializeToUtf8Bytes(
                request.Reply(receipt), JsonSerializerOptions.Web), request.Transfer));
        return Task.FromResult(receipt);
    }

    public long Count => ledger.Read(s => s.Number("SELECT COUNT(*) FROM receipts"));
}

public sealed class HttpProvider(HttpClient http) : IProvider
{
    private sealed record WireReceipt(Transfer? Transfer, bool? Paid);
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static Receipt Parse(byte[] json, Transfer expected)
    {
        WireReceipt? wire;
        try { wire = JsonSerializer.Deserialize<WireReceipt>(json, Wire); }
        catch (JsonException e) { throw new InvalidDataException("Malformed or ambiguous receipt", e); }
        if (wire?.Paid is not bool paid) throw new InvalidDataException("Missing Boolean paid decision");
        if (wire.Transfer != expected) throw new InvalidDataException("Mismatched receipt transfer");
        return new(expected, paid);
    }

    private static async Task<Receipt> Read(HttpResponseMessage response, Transfer expected, CancellationToken token)
    {
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsByteArrayAsync(token), expected);
    }

    public async Task<Receipt> Send(PaymentRequest request, CancellationToken token)
    {
        using var response = await http.PostAsJsonAsync("receipts", request, token);
        return await Read(response, request.Transfer, token);
    }

    public async Task<Receipt?> Lookup(Transfer expected, CancellationToken token)
    {
        using var response = await http.GetAsync($"receipts/{Uri.EscapeDataString(expected.Key)}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return await Read(response, expected, token);
    }
}
