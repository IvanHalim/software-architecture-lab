using Fund.Application;

namespace Fund.Payouts;

public enum Fault { None, Unavailable, LostReply, Decline }
public enum Delivery { Empty, Retry, Interrupted, Paid, Released }

public sealed class Worker(Outbox outbox, IProvider provider, ISettlementSink grants)
{
    // One explicit step keeps every failure window observable. A scheduler could call this method.
    public async Task<Delivery> Step(Fault fault = Fault.None, CancellationToken token = default)
    {
        var transfer = outbox.StartAttempt();
        if (transfer == null) return Delivery.Empty;
        if (fault == Fault.Unavailable) return Delivery.Retry;

        Receipt receipt;
        try
        {
            receipt = await provider.Send(new(transfer, fault == Fault.Decline), token);
        }
        catch (HttpRequestException) { return Delivery.Retry; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Delivery.Retry; }

        // Simulate stopping right after the provider commits. No local acknowledgement is written.
        if (fault == Fault.LostReply) return Delivery.Interrupted;
        if (receipt.Transfer != transfer) throw new InvalidDataException("Mismatched receipt");

        // Only an explicit decline releases the reservation. A timeout has an unknown outcome.
        grants.Resolve(transfer.GrantId, receipt.Paid);
        return receipt.Paid ? Delivery.Paid : Delivery.Released;
    }
}
