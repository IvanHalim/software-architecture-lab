using Fund.Domain;

namespace Fund.Application;

public sealed class GrantHandler(IBookStore store) : IFund, ISettlementSink
{
    public Book Read() => store.Read();

    public void Submit(Command command) =>
        store.Update(book => Decisions.Decide(book, command));

    // A second worker may finish the same delivery. Accept an identical receipt only.
    public void Resolve(string id, bool paid) => store.Update(book =>
    {
        var grant = book.Require(id);
        if (grant.Stage == (paid ? Stage.Paid : Stage.Released)) return [];
        if (grant.Stage != Stage.Reserved) throw new RuleViolation("conflicting_receipt");
        return [new(paid ? Kind.Paid : Kind.Released, id)];
    });
}
