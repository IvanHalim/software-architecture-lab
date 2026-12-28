namespace Fund.Domain;

// The stream stores decisions, including their outcomes. Replay never re-runs today's voting rules.
public enum Kind { Proposed, YesCast, NoCast, Reserved, Rejected, Paid, Released }
public sealed record Fact(Kind Kind, string Id, string? Member = null, int Amount = 0);

public static class Decisions
{
    public static IReadOnlyList<Fact> Decide(Book book, Command command)
    {
        Policy.CheckId(command.Id);
        switch (command)
        {
            case Propose p:
                Policy.CheckProposal(p, book.Grants.Any(g => g.Id == p.Id));
                return [new(Kind.Proposed, p.Id, p.Member, p.Amount)];

            case Vote v:
                var grant = book.Require(v.Id);
                var stage = Policy.AfterVote(grant, v, book.Available);
                Fact ballot = new(v.Yes ? Kind.YesCast : Kind.NoCast, v.Id, v.Member);
                return stage switch
                {
                    Stage.Reserved => [ballot, new(Kind.Reserved, v.Id, grant.Member, grant.Amount)],
                    Stage.Rejected => [ballot, new(Kind.Rejected, v.Id)],
                    _ => [ballot]
                };

            default: throw new ArgumentOutOfRangeException(nameof(command));
        }
    }

    public static Book Apply(Book before, Fact fact)
    {
        if (fact.Kind == Kind.Proposed)
            return new(before.Grants.Add(Grant.Open(fact.Id, fact.Member!, fact.Amount)));

        var g = before.Require(fact.Id);
        var next = fact.Kind switch
        {
            Kind.YesCast => g with { Yes = g.Yes.Add(fact.Member!) },
            Kind.NoCast => g with { No = g.No.Add(fact.Member!) },
            Kind.Reserved => g with { Stage = Stage.Reserved },
            Kind.Rejected => g with { Stage = Stage.Rejected },
            Kind.Paid => g with { Stage = Stage.Paid },
            Kind.Released => g with { Stage = Stage.Released },
            _ => throw new ArgumentOutOfRangeException(nameof(fact))
        };
        return new(before.Grants.Replace(g, next));
    }
}
