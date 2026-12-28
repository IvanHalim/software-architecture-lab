using System.Text.Json;
using Fund.Adapters;
using Fund.Application;
using Fund.Domain;

namespace Lab.Tests;

public abstract class InFolder : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("architecture-test-");
    protected string Folder => root.FullName;
    public void Dispose()
    {
        root.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }

    protected static void Expect(string code, Action act) =>
        Assert.Equal(code, Assert.Throws<RuleViolation>(act).Code);

    protected static Book Synced(Experiment lab)
    {
        lab.Stream?.CatchUp();
        return lab.Fund.Read();
    }
}

public sealed class ContractTests : InFolder
{
    public static TheoryData<string> Designs => new(Experiment.Designs);

    [Theory, MemberData(nameof(Designs))]
    public void InvalidProposalsAndUnknownVotesLeaveNoState(string design)
    {
        var lab = new Experiment(design, Folder);
        var f = lab.Fund;
        Expect("invalid_id", () => f.Submit(new Propose("bad id", "Ayu", 10)));
        Expect("unknown_member", () => f.Submit(new Propose("x", "Unknown", 10)));
        foreach (int amount in new[] { -1, 0, 101, int.MaxValue })
            Expect("invalid_amount", () => f.Submit(new Propose("x", "Ayu", amount)));
        Expect("missing_grant", () => f.Submit(new Vote("x", "Bima", true)));
        Assert.Empty(Synced(lab).Grants);
    }

    [Theory, MemberData(nameof(Designs))]
    public void OnlyDistinctPeersCanApproveAndFullyReserve(string design)
    {
        var lab = new Experiment(design, Folder);
        var f = lab.Fund;
        f.Submit(new Propose("a", "Ayu", 100));
        Expect("duplicate_grant", () => f.Submit(new Propose("a", "Bima", 20)));
        Expect("self_vote", () => f.Submit(new Vote("a", "Ayu", true)));
        Expect("unknown_member", () => f.Submit(new Vote("a", "Eka", true)));
        f.Submit(new Vote("a", "Bima", false));
        Expect("duplicate_vote", () => f.Submit(new Vote("a", "Bima", true)));
        f.Submit(new Vote("a", "Citra", true));
        Assert.Equal(100, Synced(lab).Available);
        f.Submit(new Vote("a", "Deni", true));
        Expect("closed", () => f.Submit(new Vote("a", "Bima", false)));
        var actual = Synced(new Experiment(design, Folder));
        Assert.Equal(Stage.Reserved, actual.Require("a").Stage);
        Assert.Equal(["Citra", "Deni"], actual.Require("a").Yes.ToArray());
        Assert.Equal(0, actual.Available);
    }

    [Theory, MemberData(nameof(Designs))]
    public void TwoNoVotesRejectWithoutSpending(string design)
    {
        var lab = new Experiment(design, Folder);
        lab.Fund.Submit(new Propose("a", "Ayu", 100));
        lab.Fund.Submit(new Vote("a", "Bima", false));
        lab.Fund.Submit(new Vote("a", "Deni", false));
        var actual = Synced(lab);
        Assert.Equal(Stage.Rejected, actual.Require("a").Stage);
        Assert.Equal(100, actual.Available);
        Assert.Empty(lab.Queue?.Inspect() ?? []);
    }

    [Theory, MemberData(nameof(Designs))]
    public void AFailedReservationDoesNotConsumeTheVote(string design)
    {
        var lab = new Experiment(design, Folder);
        lab.Seed();
        Expect("insufficient_credits", () => lab.Fund.Submit(new Vote("G-02", "Deni", true)));
        var book = Synced(lab);
        Assert.Equal(40, book.Available);
        Assert.Equal(Stage.Pending, book.Require("G-02").Stage);
        Assert.Single(book.Require("G-02").Yes);
        lab.Fund.Submit(new Vote("G-02", "Deni", false));
        Assert.Single(Synced(lab).Require("G-02").No);
    }

    [Theory, MemberData(nameof(Designs))]
    public async Task TwoConnectionsRaceForTheSameCredits(string design)
    {
        var left = new Experiment(design, Folder);
        var right = new Experiment(design, Folder);
        foreach (var id in new[] { "a", "b" })
        {
            left.Fund.Submit(new Propose(id, "Ayu", 60));
            left.Fund.Submit(new Vote(id, "Bima", true));
        }
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> TryVote(IFund f, string id)
        {
            await start.Task;
            try { f.Submit(new Vote(id, "Citra", true)); return "ok"; }
            catch (RuleViolation e) { return e.Code; }
        }
        var one = TryVote(left.Fund, "a");
        var two = TryVote(right.Fund, "b");
        start.SetResult();
        var results = await Task.WhenAll(one, two);

        Assert.Equal(["insufficient_credits", "ok"], results.Order().ToArray());
        var book = Synced(new Experiment(design, Folder));
        Assert.Equal(40, book.Available);
        Assert.Single(book.Grants, g => g.Stage == Stage.Reserved);
        Assert.Single(book.Grants, g => g.Yes.Length == 1);
    }

    [Fact]
    public void SeededCommandSequenceMatchesTheInMemoryAdapterAfterEveryStep()
    {
        var reference = new GrantHandler(new MemoryBookStore());
        var labs = Experiment.Designs.Select(name => new Experiment(name, Folder)).ToList();
        var random = new Random(1701);
        string[] members = ["Ayu", "Bima", "Citra", "Deni"];
        static string Result(IFund fund, Command command)
        {
            try { fund.Submit(command); return "ok"; }
            catch (RuleViolation e) { return e.Code; }
        }
        for (int i = 0; i < 80; i++)
        {
            string id = $"g{random.Next(10)}";
            string actor = members[random.Next(members.Length)];
            Command cmd = i < 12 || random.Next(5) == 0
                ? new Propose(id, actor, random.Next(1, 61))
                : new Vote(id, actor, random.Next(2) == 0);
            var expected = Result(reference, cmd);
            foreach (var lab in labs)
            {
                Assert.Equal(expected, Result(lab.Fund, cmd));
                Assert.Equal(JsonSerializer.Serialize(reference.Read()), JsonSerializer.Serialize(Synced(lab)));
            }
        }
    }
}
