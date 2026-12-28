using System.Text.Json;
using Fund.Application;
using Fund.Domain;
using Fund.Storage;

namespace Fund.Adapters;

// A snapshot for one small fund. The optional hook writes local rows in this same transaction.
public sealed class SqliteBookStore : IBookStore
{
    private readonly Database db;
    private readonly Action<Session, Fact>? onFact;

    public SqliteBookStore(Database db, Action<Session, Fact>? onFact = null)
    {
        this.db = db;
        this.onFact = onFact;
        db.Write(s => s.Execute("""
            CREATE TABLE IF NOT EXISTS book (id INTEGER PRIMARY KEY CHECK(id=1), snapshot TEXT NOT NULL);
            INSERT OR IGNORE INTO book VALUES(1,@p0);
            """, JsonSerializer.Serialize(Book.Empty)));
    }

    private static Book Load(Session s) =>
        s.Query("SELECT snapshot FROM book WHERE id=1", r => JsonSerializer.Deserialize<Book>(r.GetString(0))!)
            .Single();

    public Book Read() => db.Read(Load);

    public void Update(Func<Book, IReadOnlyList<Fact>> decide) => db.Write(s =>
    {
        var before = Load(s);
        var changes = decide(before);
        if (changes.Count == 0) return;

        var after = changes.Aggregate(before, Decisions.Apply);
        s.Execute("UPDATE book SET snapshot=@p0 WHERE id=1", JsonSerializer.Serialize(after));
        foreach (var fact in changes) onFact?.Invoke(s, fact);
    });
}
