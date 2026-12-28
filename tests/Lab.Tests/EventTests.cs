using System.Text.Json;
using Fund.Domain;
using Fund.Events;
using Fund.Storage;
using Microsoft.Data.Sqlite;

namespace Lab.Tests;

public sealed class EventTests : InFolder
{
    [Fact]
    public void CommandsUseTheStreamEvenWhenProjectionIsBehind()
    {
        var lab = new Experiment("events", Folder);
        lab.Seed();
        var stream = lab.Stream!;
        Assert.Equal(100, stream.Read().Available);
        Assert.Equal(40, stream.Replay().Available);
        Assert.Equal(4, stream.Cursor);
        Expect("insufficient_credits", () => stream.Submit(new Vote("G-02", "Deni", true)));
        Assert.Equal(6, stream.History().Count);
        Assert.Equal(100, stream.Replay(4).Available);
        Assert.Equal(40, stream.Replay(5).Available);
        Assert.Equal([5L, 5L], stream.History().TakeLast(2).Select(e => e.Revision).ToArray());
    }

    [Fact]
    public void CatchUpAndFullRebuildAreIdempotentAcrossRestarts()
    {
        var lab = new Experiment("events", Folder);
        lab.Seed();
        var stream = lab.Stream!;
        stream.Submit(new Vote("G-02", "Citra", false));
        stream.Submit(new Vote("G-02", "Deni", false));
        var history = stream.History();
        foreach (var reset in new[] { false, false, true, true })
        {
            var reopened = new Experiment("events", Folder).Stream!;
            reopened.CatchUp(reset);
            Assert.Equal(history, reopened.History());
            Assert.Equal(history.Count, reopened.Cursor);
            Assert.Equal(JsonSerializer.Serialize(stream.Replay()), JsonSerializer.Serialize(reopened.Read()));
        }
    }

    [Fact]
    public void BrokenProjectionRollsBackItsCheckpointAndAllRows()
    {
        var db = new Database(Path.Combine(Folder, "stream.db"));
        var stream = new EventFund(db);
        stream.Submit(new Propose("a", "Bima", 10));
        stream.Submit(new Vote("a", "Deni", false));
        db.Write(s => s.Execute("""
            CREATE TRIGGER fail BEFORE UPDATE ON cards BEGIN SELECT RAISE(ABORT,'fail'); END
            """));
        Assert.Throws<SqliteException>(() => stream.CatchUp());
        Assert.Equal(0, stream.Cursor);
        Assert.Empty(stream.Read().Grants);
        db.Write(s => s.Execute("DROP TRIGGER fail"));
        stream.CatchUp();
        Assert.Equal(2, stream.Cursor);
        Assert.Single(stream.Read().Require("a").No);
    }
}
