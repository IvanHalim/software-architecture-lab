using Fund.Application;

namespace Fund.Payouts;

public enum Fault { None, Unavailable, LostReply, Decline, MissingDecision, OfflineFirst }
public enum Delivery { Empty, Retry, Interrupted, Paid, Released, Deferred, Review, Unresolved, Resumed }
public sealed record DeliveryResult(Delivery Delivery, string? Reason = null);

public sealed class Worker(Outbox outbox, IProvider provider, ISettlementSink grants)
{
    public async Task<Delivery> Step(Fault fault = Fault.None, CancellationToken token = default) =>
        (await Dispatch(fault, token)).Delivery;

    public Task<DeliveryResult> Dispatch(Fault fault = Fault.None, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var (claim, state) = outbox.StartAttempt();
        if (claim == null)
            return Task.FromResult(new DeliveryResult(state switch
            {
                QueueState.Deferred => Delivery.Deferred,
                QueueState.Review => Delivery.Review,
                _ => Delivery.Empty
            }));
        return Resolve(claim.Transfer, claim, fault, token);
    }

    public Task<DeliveryResult> Reconcile(string id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var row = outbox.Inspect().SingleOrDefault(e => e.Transfer.GrantId == id)
            ?? throw new ArgumentException("No transfer for this grant");
        return Resolve(row.Transfer, null, Fault.None, token);
    }

    // A lookup never claims work, consumes attempts or submits a payment.
    private async Task<DeliveryResult> Resolve(Transfer transfer, Envelope? claim, Fault fault, CancellationToken token)
    {
        DeliveryResult Unknown(string reason, bool interrupted = false)
        {
            token.ThrowIfCancellationRequested();
            if (claim == null) return new(Delivery.Unresolved, reason);
            if (!outbox.Failed(claim, reason))
                return new(Delivery.Unresolved, $"Ignored a late response for an earlier attempt. {reason}");
            if (interrupted) return new(Delivery.Interrupted, reason);
            return new(claim.Review ? Delivery.Review : Delivery.Retry, reason);
        }

        if (fault == Fault.Unavailable) return Unknown("Provider unavailable");
        Receipt? receipt;
        try
        {
            receipt = claim == null
                ? await provider.Lookup(transfer, token)
                : await provider.Send(new(transfer, fault == Fault.Decline, fault == Fault.MissingDecision,
                    fault == Fault.OfflineFirst && transfer.GrantId == "G-01"), token);
        }
        catch (HttpRequestException e)
        {
            return Unknown(e.StatusCode is { } status ? $"Provider returned HTTP {(int)status}" : "Provider unreachable");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Unknown("Provider timeout"); }
        catch (InvalidDataException e) { return Unknown(e.Message); }
        catch (IOException) { return Unknown("Could not read provider response"); }

        token.ThrowIfCancellationRequested();
        if (receipt == null) return Unknown("No receipt for this key");
        if (receipt.Transfer != transfer) return Unknown("Mismatched receipt transfer");
        if (fault == Fault.LostReply) return Unknown("Reply lost after provider commit", interrupted: true);

        // Only a matching explicit decision reaches the atomic grant + outbox update.
        grants.Resolve(transfer.GrantId, receipt.Paid);
        return new(receipt.Paid ? Delivery.Paid : Delivery.Released);
    }
}
