using Fund.Domain;
using Fund.Storage;

namespace Fund.Payouts;

public sealed record Transfer(string Key, string GrantId, string Member, int Amount);
public sealed record Envelope(Transfer Transfer, int Attempts, bool Done);

public sealed class Outbox
{
    private readonly Database db;

    public Outbox(Database db)
    {
        this.db = db;
        db.Write(s => s.Execute("""
            CREATE TABLE IF NOT EXISTS outbox (
              delivery_key TEXT PRIMARY KEY, grant_id TEXT UNIQUE NOT NULL,
              member TEXT NOT NULL, amount INTEGER NOT NULL,
              attempts INTEGER NOT NULL DEFAULT 0, done INTEGER NOT NULL DEFAULT 0
            )
            """));
    }

    // Invoked inside the grants transaction. No network calls here.
    public static void OnFact(Session s, Fact fact)
    {
        if (fact.Kind == Kind.Reserved)
            s.Execute("""
                INSERT INTO outbox(delivery_key,grant_id,member,amount) VALUES(@p0,@p1,@p2,@p3)
                """, Guid.NewGuid().ToString("N"), fact.Id, fact.Member, fact.Amount);
        if (fact.Kind is Kind.Paid or Kind.Released)
        {
            var changed = s.Execute("UPDATE outbox SET done=1 WHERE grant_id=@p0 AND done=0", fact.Id);
            if (changed != 1) throw new InvalidOperationException("Expected one pending payout");
        }
    }

    private static List<Envelope> Rows(Session s) =>
        s.Query("SELECT delivery_key,grant_id,member,amount,attempts,done FROM outbox ORDER BY rowid",
            r => new Envelope(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)),
                r.GetInt32(4), r.GetBoolean(5)));

    public List<Envelope> Inspect() => db.Read(Rows);

    // Deliberately allow competing deliveries. The receiver must deduplicate even after a timeout.
    internal Transfer? StartAttempt()
    {
        Transfer? transfer = null;
        db.Write(s =>
        {
            transfer = Rows(s).FirstOrDefault(e => !e.Done)?.Transfer;
            if (transfer != null)
                s.Execute("UPDATE outbox SET attempts=attempts+1 WHERE delivery_key=@p0", transfer.Key);
        });
        return transfer;
    }
}
