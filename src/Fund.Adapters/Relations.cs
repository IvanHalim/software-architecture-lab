using Fund.Domain;
using Fund.Storage;

namespace Fund.Adapters;

// The first two designs use identical tables and the same read query.
internal static class Relations
{
    internal static void Initialize(Database db) => db.Write(s => s.Execute("""
        CREATE TABLE IF NOT EXISTS requests (
          id TEXT PRIMARY KEY, member TEXT NOT NULL, amount INTEGER NOT NULL, stage TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS votes (
          id TEXT REFERENCES requests(id), member TEXT NOT NULL, yes INTEGER NOT NULL,
          PRIMARY KEY(id, member)
        );
        """));

    internal static Book Read(Session s)
    {
        var votes = s.Query("SELECT id,member,yes FROM votes ORDER BY rowid",
            r => (Id: r.GetString(0), Member: r.GetString(1), Yes: r.GetBoolean(2)))
            .ToLookup(v => v.Id);

        var grants = s.Query("SELECT id,member,amount,stage FROM requests ORDER BY rowid", r =>
        {
            var id = r.GetString(0);
            return new Grant(id, r.GetString(1), r.GetInt32(2), Enum.Parse<Stage>(r.GetString(3)),
                [.. votes[id].Where(v => v.Yes).Select(v => v.Member)],
                [.. votes[id].Where(v => !v.Yes).Select(v => v.Member)]);
        });
        return new([.. grants]);
    }
}
