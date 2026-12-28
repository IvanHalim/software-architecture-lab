using Fund.Application;
using Fund.Domain;

namespace Fund.Adapters;

public sealed class MemoryBookStore : IBookStore
{
    private readonly object gate = new();
    private Book current = Book.Empty;

    public Book Read()
    {
        lock (gate) return current;
    }

    public void Update(Func<Book, IReadOnlyList<Fact>> decide)
    {
        lock (gate) current = decide(current).Aggregate(current, Decisions.Apply);
    }
}
