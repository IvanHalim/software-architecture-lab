using Fund.Application;
using Fund.Domain;
using Fund.Storage;

namespace Fund.Events;

public sealed record Entry(long Position, long Revision, Fact Fact);

public sealed class EventFund : IFund
{
    private readonly Database db;

    public EventFund(Database db)
    {
        this.db = db;
        db.Write(s =>
        {
            s.Execute("""
                CREATE TABLE IF NOT EXISTS events (
                  position INTEGER PRIMARY KEY, revision INTEGER NOT NULL,
                  kind TEXT NOT NULL, id TEXT NOT NULL, member TEXT, amount INTEGER NOT NULL
                )
                """);
            Projection.Initialize(s);
        });
    }

    private static List<Entry> Tail(Session s, long cursor, long revision = long.MaxValue) =>
        s.Query("""
            SELECT position,revision,kind,id,member,amount FROM events
            WHERE position > @p0 AND revision <= @p1 ORDER BY position
            """, r => new Entry(r.GetInt64(0), r.GetInt64(1),
                new Fact(Enum.Parse<Kind>(r.GetString(2)), r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.GetInt32(5))), cursor, revision);

    private static Book Fold(IEnumerable<Entry> entries) =>
        entries.Aggregate(Book.Empty, (book, e) => Decisions.Apply(book, e.Fact));

    public void Submit(Command command) => db.Write(s =>
    {
        // Read the stream under the write lock. A delayed projection must never authorize a spend.
        var log = Tail(s, 0);
        var revision = (log.LastOrDefault()?.Revision ?? 0) + 1;
        foreach (var fact in Decisions.Decide(Fold(log), command))
            s.Execute("""
                INSERT INTO events(revision,kind,id,member,amount) VALUES(@p0,@p1,@p2,@p3,@p4)
                """, revision, fact.Kind.ToString(), fact.Id, fact.Member, fact.Amount);
    });

    public List<Entry> History() => db.Read(s => Tail(s, 0));

    // A decisive vote and its reservation share a revision. Never stop between the two.
    public Book Replay(long revision = long.MaxValue) => db.Read(s => Fold(Tail(s, 0, revision)));

    public Book Read() => db.Read(Projection.Read);
    public long Cursor => db.Read(Projection.Cursor);

    public void CatchUp(bool rebuild = false) => db.Write(s =>
    {
        if (rebuild) Projection.Reset(s);
        foreach (var entry in Tail(s, Projection.Cursor(s))) Projection.Apply(s, entry);
    });
}
