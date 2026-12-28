using Fund.Application;
using Fund.Domain;
using Fund.Storage;

namespace Fund.Adapters;

// The workflow owns its SQL. Follow the entire write from top to bottom.
public sealed class TransactionScript : IFund
{
    private readonly Database db;

    public TransactionScript(Database db)
    {
        this.db = db;
        Relations.Initialize(db);
    }

    public Book Read() => db.Read(Relations.Read);

    public void Submit(Command command) => db.Write(s =>
    {
        Policy.CheckId(command.Id);
        if (command is Propose p)
        {
            Policy.CheckProposal(p, s.Number("SELECT COUNT(*) FROM requests WHERE id=@p0", p.Id) > 0);
            s.Execute("INSERT INTO requests VALUES(@p0,@p1,@p2,'Pending')", p.Id, p.Member, p.Amount);
            return;
        }

        if (command is not Vote v) throw new ArgumentOutOfRangeException(nameof(command));
        var book = Relations.Read(s);
        var grant = book.Require(v.Id);
        var stage = Policy.AfterVote(grant, v, book.Available);
        s.Execute("INSERT INTO votes VALUES(@p0,@p1,@p2)", v.Id, v.Member, v.Yes);
        if (stage != grant.Stage)
            s.Execute("UPDATE requests SET stage=@p0 WHERE id=@p1", stage.ToString(), v.Id);
    });
}
