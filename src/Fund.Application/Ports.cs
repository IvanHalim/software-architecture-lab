using Fund.Domain;

namespace Fund.Application;

// Read may lag behind Submit in the CQRS implementation.
public interface IFund
{
    void Submit(Command command);
    Book Read();
}

// An adapter must read, decide and commit under one concurrency boundary.
// The callback is deterministic and contains no I/O.
public interface IBookStore
{
    Book Read();
    void Update(Func<Book, IReadOnlyList<Fact>> decide);
}

public interface ISettlementSink
{
    void Resolve(string id, bool paid);
}
