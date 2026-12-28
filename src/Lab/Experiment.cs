using Fund.Adapters;
using Fund.Adapters.Layered;
using Fund.Application;
using Fund.Domain;
using Fund.Events;
using Fund.Payouts;
using Fund.Storage;

namespace Lab;

public sealed record Step(string Op, string? Id = null, string? Member = null, int? Amount = null,
    bool? Yes = null, string? Fault = null, long? Revision = null);

public sealed record Observation(string Design, string Op, string? Error, Book View, Book Head,
    long? Cursor, IReadOnlyList<Entry> Events, IReadOnlyList<Envelope> Outbox,
    long? Receipts, Delivery? Delivery, Book? Historical);

public sealed class Experiment
{
    public static readonly string[] Designs = ["script", "layered", "hexagonal", "modular", "events"];

    public IFund Fund { get; }
    public EventFund? Stream => Fund as EventFund;
    public Outbox? Queue { get; }
    public Worker? Worker { get; }
    public LocalProvider? Ledger { get; }
    public string Design { get; }

    public Experiment(string design, string folder, IProvider? remote = null)
    {
        if (!Designs.Contains(design)) throw new ArgumentException($"Unknown design '{design}'");
        Design = design;
        var db = new Database(Path.Combine(folder, $"{design}.db"));
        switch (design)
        {
            case "script": Fund = new TransactionScript(db); break;
            case "layered": Fund = new GrantService(db); break;
            case "hexagonal": Fund = new GrantHandler(new SqliteBookStore(db)); break;
            case "events": Fund = new EventFund(db); break;
            case "modular":
                Queue = new Outbox(db);
                var grants = new GrantHandler(new SqliteBookStore(db, Outbox.OnFact));
                if (remote == null) Ledger = new LocalProvider(new Database(Path.Combine(folder, "provider.db")));
                Worker = new Worker(Queue, remote ?? Ledger!, grants);
                Fund = grants;
                break;
            default: throw new ArgumentException(nameof(design));
        }
    }

    // The browser starts just after the pivotal vote. Pause the projector one command behind.
    public void Seed()
    {
        Fund.Submit(new Propose("G-01", "Ayu", 60));
        Fund.Submit(new Vote("G-01", "Bima", true));
        Fund.Submit(new Propose("G-02", "Bima", 50));
        Fund.Submit(new Vote("G-02", "Ayu", true));
        Stream?.CatchUp();
        Fund.Submit(new Vote("G-01", "Citra", true));
    }

    public async Task<Observation> Run(Step step, CancellationToken token = default)
    {
        string? error = null;
        Delivery? delivery = null;
        Book? historical = null;
        try
        {
            switch (step.Op)
            {
                case "propose" when step is { Id: not null, Member: not null, Amount: not null }:
                    Fund.Submit(new Propose(step.Id, step.Member, step.Amount.Value));
                    break;
                case "vote" when step is { Id: not null, Member: not null, Yes: not null }:
                    Fund.Submit(new Vote(step.Id, step.Member, step.Yes.Value));
                    break;
                case "dispatch" when Worker != null:
                    var fault = step.Fault switch
                    {
                        null or "none" => Fault.None,
                        "unavailable" => Fault.Unavailable,
                        "lostReply" => Fault.LostReply,
                        "decline" => Fault.Decline,
                        _ => throw new ArgumentException("Unknown fault")
                    };
                    delivery = await Worker.Step(fault, token);
                    break;
                case "project" or "rebuild" when Stream != null:
                    Stream.CatchUp(step.Op == "rebuild");
                    break;
                case "replay" when Stream != null && step.Revision is >= 0:
                    if (step.Revision > (Stream.History().LastOrDefault()?.Revision ?? 0))
                        throw new ArgumentException("Revision is beyond the stream");
                    historical = Stream.Replay(step.Revision.Value);
                    break;
                case "read": break;
                default: throw new ArgumentException($"Check '{step.Op}' and its fields for {Design}");
            }
        }
        catch (RuleViolation violation) { error = violation.Code; }

        var view = Fund.Read();
        return new(Design, step.Op, error, view, Stream?.Replay() ?? view, Stream?.Cursor,
            Stream?.History() ?? [], Queue?.Inspect() ?? [], Ledger?.Count, delivery, historical);
    }
}
