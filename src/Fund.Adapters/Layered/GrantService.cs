using Fund.Application;
using Fund.Domain;
using Fund.Storage;

namespace Fund.Adapters.Layered;

// The service calls a concrete data layer. One unit of work spans all repository calls.
public sealed class GrantService : IFund
{
    private readonly GrantData data;

    public GrantService(Database db) => data = new GrantData(db);

    public Book Read() => data.Read();

    public void Submit(Command command) => data.InTransaction(repository =>
    {
        Policy.CheckId(command.Id);
        switch (command)
        {
            case Propose p:
                Policy.CheckProposal(p, repository.Exists(p.Id));
                repository.Insert(p);
                break;
            case Vote v:
                var book = repository.Load();
                var grant = book.Require(v.Id);
                var stage = Policy.AfterVote(grant, v, book.Available);
                repository.Record(v);
                if (stage != grant.Stage) repository.SetStage(v.Id, stage);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(command));
        }
    });
}
