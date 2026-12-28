using Fund.Domain;
using Fund.Storage;

namespace Fund.Adapters.Layered;

internal sealed class GrantData
{
    private readonly Database db;

    public GrantData(Database db)
    {
        this.db = db;
        Relations.Initialize(db);
    }

    public Book Read() => db.Read(Relations.Read);
    public void InTransaction(Action<Repository> work) =>
        db.Write(session => work(new Repository(session)));
}

internal sealed class Repository(Session sql)
{
    public bool Exists(string id) =>
        sql.Number("SELECT COUNT(*) FROM requests WHERE id=@p0", id) > 0;

    public void Insert(Propose p) =>
        sql.Execute("INSERT INTO requests VALUES(@p0,@p1,@p2,'Pending')", p.Id, p.Member, p.Amount);

    public Book Load() => Relations.Read(sql);

    public void Record(Vote v) =>
        sql.Execute("INSERT INTO votes VALUES(@p0,@p1,@p2)", v.Id, v.Member, v.Yes);

    public void SetStage(string id, Stage next) =>
        sql.Execute("UPDATE requests SET stage=@p0 WHERE id=@p1", next.ToString(), id);
}
