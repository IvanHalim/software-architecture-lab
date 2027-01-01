using Fund.Domain;
using Fund.Storage;

namespace Fund.Payouts;

public enum RetryPolicy { Immediate, Scheduled }
public enum QueueState { Ready, Deferred, Review, Empty }

public sealed record Transfer(string Key, string GrantId, string Member, int Amount);
public sealed record Envelope(Transfer Transfer, int Attempts, bool Done, int CycleAttempts,
    long? NextTick, bool Review, string? LastFailure)
{
    public string[] Actions { get; init; } = [];
}

public sealed record QueueView(RetryPolicy Policy, long Tick, List<Envelope> Rows,
    QueueState State, string? NextId);

public sealed class Outbox
{
    private readonly Database db;

    public Outbox(Database db, RetryPolicy? policy = null)
    {
        this.db = db;
        db.Write(s =>
        {
            s.Execute("""
                CREATE TABLE IF NOT EXISTS outbox (
                  delivery_key TEXT PRIMARY KEY, grant_id TEXT UNIQUE NOT NULL,
                  member TEXT NOT NULL, amount INTEGER NOT NULL,
                  attempts INTEGER NOT NULL DEFAULT 0, done INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS outbox_clock (
                  id INTEGER PRIMARY KEY CHECK(id=1), tick INTEGER NOT NULL, policy TEXT NOT NULL
                );
                INSERT OR IGNORE INTO outbox_clock VALUES(1,0,@p0);
                """, (policy ?? RetryPolicy.Immediate).ToString());
            // Upgrade the original six-column table in place. DDL and backfill commit together.
            if (s.Number("SELECT COUNT(*) FROM pragma_table_info('outbox') WHERE name='next_tick'") == 0)
                s.Execute("""
                    ALTER TABLE outbox ADD COLUMN cycle_attempts INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE outbox ADD COLUMN next_tick INTEGER;
                    ALTER TABLE outbox ADD COLUMN review INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE outbox ADD COLUMN last_failure TEXT;
                    UPDATE outbox SET next_tick=0 WHERE done=0;
                    """);
            if (policy.HasValue) SetPolicy(s, policy.Value);
        });
    }

    private static void SetPolicy(Session s, RetryPolicy policy)
    {
        if (s.Execute("""
            UPDATE outbox_clock SET policy=@p0
            WHERE policy=@p0 OR NOT EXISTS(SELECT 1 FROM outbox WHERE attempts>0)
            """, policy.ToString()) != 1)
            throw new ArgumentException("Choose a retry policy before the first dispatch");
    }

    public void SetPolicy(RetryPolicy policy) => db.Write(s => SetPolicy(s, policy));
    public void Advance() => db.Write(s => s.Execute("UPDATE outbox_clock SET tick=tick+1"));

    // Invoked inside the grants transaction. No network calls here.
    public static void OnFact(Session s, Fact fact)
    {
        if (fact.Kind == Kind.Reserved)
            s.Execute("""
                INSERT INTO outbox(delivery_key,grant_id,member,amount,next_tick)
                SELECT @p0,@p1,@p2,@p3,tick FROM outbox_clock
                """, Guid.NewGuid().ToString("N"), fact.Id, fact.Member, fact.Amount);
        if (fact.Kind is Kind.Paid or Kind.Released)
        {
            var changed = s.Execute("""
                UPDATE outbox SET done=1, review=0, next_tick=NULL, last_failure=NULL
                WHERE grant_id=@p0 AND done=0
                """, fact.Id);
            if (changed != 1) throw new InvalidOperationException("Expected one pending payout");
        }
    }

    // Inspection and claiming use the same selection rule. Rows arrive in stable insertion order.
    private static QueueView Read(Session s)
    {
        var (policy, tick) = s.Query("SELECT policy,tick FROM outbox_clock",
            r => (Enum.Parse<RetryPolicy>(r.GetString(0)), r.GetInt64(1))).Single();
        var rows = s.Query("""
            SELECT delivery_key,grant_id,member,amount,attempts,done,cycle_attempts,next_tick,review,last_failure
            FROM outbox ORDER BY rowid
            """, r => new Envelope(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3)),
                r.GetInt32(4), r.GetBoolean(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetInt64(7),
                r.GetBoolean(8), r.IsDBNull(9) ? null : r.GetString(9)));
        var active = rows.Where(e => !e.Done && !e.Review);
        var next = policy == RetryPolicy.Immediate
            ? active.FirstOrDefault()
            : active.Where(e => e.NextTick <= tick).MinBy(e => e.NextTick);
        var state = next != null ? QueueState.Ready : active.Any() ? QueueState.Deferred :
            rows.Any(e => e.Review) ? QueueState.Review : QueueState.Empty;
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            rows[i] = row with
            {
                Actions = row.Review ? ["reconcile", "resume"] :
                    row == next ? ["dispatch", "reconcile"] : ["reconcile"]
            };
        }
        return new(policy, tick, rows, state, next?.Transfer.GrantId);
    }

    public QueueView Snapshot() => db.Read(Read);
    public List<Envelope> Inspect() => Snapshot().Rows;

    // Reserve the next retry (or review) BEFORE I/O. Even a process death consumes one attempt
    // and leaves a recoverable row. Immediate workers can still compete for the same transfer.
    internal (Envelope? Claim, QueueState State) StartAttempt()
    {
        Envelope? claim = null;
        QueueState state = QueueState.Empty;
        db.Write(s =>
        {
            var view = Read(s);
            state = view.State;
            if (view.NextId == null) return;
            var row = view.Rows.Single(e => e.Transfer.GrantId == view.NextId);
            int cycle = row.CycleAttempts + 1;
            bool scheduled = view.Policy == RetryPolicy.Scheduled;
            bool review = scheduled && cycle >= 3;
            long? due = review ? null : view.Tick + (scheduled ? cycle : 0);
            const string pending = "Attempt started without acknowledgement";
            s.Execute("""
                UPDATE outbox SET attempts=attempts+1, cycle_attempts=@p1, next_tick=@p2,
                    review=@p3, last_failure=@p4 WHERE delivery_key=@p0
                """, row.Transfer.Key, cycle, due, review, pending);
            claim = row with { Attempts = row.Attempts + 1, CycleAttempts = cycle, NextTick = due,
                Review = review, LastFailure = pending };
        });
        return (claim, state);
    }

    // Delayed responses cannot overwrite a newer attempt, a resumed cycle or a settlement.
    internal bool Failed(Envelope claim, string reason)
    {
        int changed = 0;
        db.Write(s => changed = s.Execute("""
            UPDATE outbox SET last_failure=@p0
            WHERE delivery_key=@p1 AND attempts=@p2 AND cycle_attempts=@p3 AND done=0
            """, reason, claim.Transfer.Key, claim.Attempts, claim.CycleAttempts));
        return changed == 1;
    }

    public void Resume(string id) => db.Write(s =>
    {
        if (s.Execute("""
            UPDATE outbox SET review=0, cycle_attempts=0, next_tick=(SELECT tick FROM outbox_clock)
            WHERE grant_id=@p0 AND review=1 AND done=0
            """, id) != 1)
            throw new ArgumentException("Only an unfinished transfer in review can resume");
    });
}
