using System.Collections.Immutable;

namespace Fund.Domain;

public abstract record Command(string Id);
public sealed record Propose(string Id, string Member, int Amount) : Command(Id);
public sealed record Vote(string Id, string Member, bool Yes) : Command(Id);

public enum Stage { Pending, Reserved, Rejected, Paid, Released }

public sealed record Grant(string Id, string Member, int Amount, Stage Stage,
    ImmutableArray<string> Yes, ImmutableArray<string> No)
{
    public static Grant Open(string id, string member, int amount) =>
        new(id, member, amount, Stage.Pending, [], []);
}

public sealed record Book(ImmutableArray<Grant> Grants)
{
    public const int Capacity = 100;
    public static Book Empty { get; } = new([]);
    public int Reserved => Grants.Where(g => g.Stage == Stage.Reserved).Sum(g => g.Amount);
    public int Paid => Grants.Where(g => g.Stage == Stage.Paid).Sum(g => g.Amount);
    public int Available => Capacity - Reserved - Paid;

    public Grant Require(string id) => Grants.FirstOrDefault(g => g.Id == id)
        ?? throw new RuleViolation("missing_grant");
}

public sealed class RuleViolation(string code) : Exception(code)
{
    public string Code { get; } = code;
}
