using System.Collections.Immutable;
using System.Text.Json;
using Fund.Domain;
using Fund.Storage;

namespace Fund.Events;

// Query-specific tables, independently replaceable. No command handler reads these rows.
internal static class Projection
{
    internal static void Initialize(Session s) => s.Execute("""
        CREATE TABLE IF NOT EXISTS cards (
          id TEXT PRIMARY KEY, member TEXT NOT NULL, amount INTEGER NOT NULL,
          stage TEXT NOT NULL, yes TEXT NOT NULL, no TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS checkpoint (id INTEGER PRIMARY KEY CHECK(id=1), position INTEGER NOT NULL);
        INSERT OR IGNORE INTO checkpoint VALUES(1,0);
        """);

    internal static long Cursor(Session s) =>
        s.Number("SELECT position FROM checkpoint WHERE id=1");

    internal static void Reset(Session s) =>
        s.Execute("DELETE FROM cards; UPDATE checkpoint SET position=0");

    internal static void Apply(Session s, Entry entry)
    {
        var f = entry.Fact;
        var count = f.Kind switch
        {
            Kind.Proposed => s.Execute("INSERT INTO cards VALUES(@p0,@p1,@p2,'Pending','[]','[]')",
                f.Id, f.Member, f.Amount),
            Kind.YesCast => s.Execute("UPDATE cards SET yes=json_insert(yes,'$[#]',@p0) WHERE id=@p1",
                f.Member, f.Id),
            Kind.NoCast => s.Execute("UPDATE cards SET no=json_insert(no,'$[#]',@p0) WHERE id=@p1",
                f.Member, f.Id),
            Kind.Reserved or Kind.Rejected or Kind.Paid or Kind.Released =>
                s.Execute("UPDATE cards SET stage=@p0 WHERE id=@p1", f.Kind.ToString(), f.Id),
            _ => throw new InvalidDataException($"Unknown fact {f.Kind}")
        };
        if (count != 1) throw new InvalidDataException($"Broken projection at {entry.Position}");
        s.Execute("UPDATE checkpoint SET position=@p0", entry.Position);
    }

    internal static Book Read(Session s) => new([.. s.Query(
        "SELECT id,member,amount,stage,yes,no FROM cards ORDER BY rowid",
        r => new Grant(r.GetString(0), r.GetString(1), r.GetInt32(2), Enum.Parse<Stage>(r.GetString(3)),
            JsonSerializer.Deserialize<ImmutableArray<string>>(r.GetString(4)),
            JsonSerializer.Deserialize<ImmutableArray<string>>(r.GetString(5))))]);
}
