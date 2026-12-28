using System.Diagnostics;
using System.Globalization;
using Fund.Domain;
using Fund.Payouts;

namespace Lab;

internal static class Experiments
{
    public static async Task Demo(string root)
    {
        Console.WriteLine("Community fund  /  100 credits  /  two votes to reserve");
        Console.WriteLine("Ayu reserves 60. Bima then asks for 50. Deni casts the decisive vote.\n");
        Console.WriteLine($"{"Design",-13} {"Read free",10} {"Actual free",13} {"After sync",12}  Vote result");
        foreach (var design in Experiment.Designs)
        {
            var lab = new Experiment(design, root);
            lab.Seed();
            var outcome = await lab.Run(new("vote", "G-02", "Deni", Yes: true));
            lab.Stream?.CatchUp();
            var synced = lab.Fund.Read();
            if (outcome.Error != "insufficient_credits" || synced.Available != 40 ||
                synced.Require("G-02").Yes.Length != 1)
                throw new InvalidOperationException($"Contract failed in {design}");
            Console.WriteLine($"{design,-13} {outcome.View.Available,10} {outcome.Head.Available,13} " +
                $"{synced.Available,12}  {outcome.Error}");
        }

        Console.WriteLine("\nThe events query was behind. Only the write model authorized votes.");
        Console.WriteLine("\nModular payout  /  lose the reply, reopen both databases and retry");
        foreach (var fault in new[] { "lostReply", "none" })
        {
            var reopened = new Experiment("modular", root);
            var step = await reopened.Run(new("dispatch", Fault: fault));
            Console.WriteLine($"{step.Delivery,-12} grant={step.Head.Require("G-01").Stage,-10} " +
                $"attempts={step.Outbox.Single().Attempts} provider receipts={step.Receipts}");
            if (step.Receipts != 1 || (fault == "none" && step.Delivery != Delivery.Paid))
                throw new InvalidOperationException("Unexpected provider outcome");
        }
    }

    public static void Benchmark(string root, string csv, int rounds)
    {
        // Rotate the starting design. Each measurement gets a fresh database and identical commands.
        var designs = Experiment.Designs;
        var commands = Enumerable.Range(1, 10).SelectMany(i => new Command[]
        {
            new Propose($"case-{i}", "Ayu", 8),
            new Vote($"case-{i}", "Bima", true),
            new Vote($"case-{i}", "Citra", true)
        }).ToArray();

        var results = new List<(int Round, string Design, double Writes, double Sync, double Reads)>();
        for (int round = 0; round <= rounds; round++)
        {
            for (int index = 0; index < designs.Length; index++)
            {
                var design = designs[(index + round) % designs.Length];
                var lab = new Experiment(design, Path.Combine(root, $"round-{round}"));
                var timer = Stopwatch.StartNew();
                foreach (var c in commands) lab.Fund.Submit(c);
                var writes = timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                lab.Stream?.CatchUp();
                var sync = lab.Stream == null ? 0d : timer.Elapsed.TotalMilliseconds;
                timer.Restart();
                Book? last = null;
                for (int j = 0; j < 20; j++) last = lab.Fund.Read();
                var reads = timer.Elapsed.TotalMilliseconds;
                if (last is not { Available: 20, Reserved: 80 } || last.Grants.Length != 10)
                    throw new InvalidOperationException("Incorrect final state");
                if (round != 0) results.Add((round, design, writes, sync, reads));
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csv))!);
        using var writer = new StreamWriter(csv);
        writer.WriteLine("round,design,write_30_ms,project_ms,read_20_ms,total_ms");
        foreach (var (round, design, write, project, read) in results)
            writer.WriteLine(FormattableString.Invariant(
                $"{round},{design},{write:F4},{project:F4},{read:F4},{write + project + read:F4}"));
        Console.WriteLine("Median batch time for 30 commands, projection catch-up and 20 reads");
        foreach (var group in results.GroupBy(r => r.Design).OrderBy(g => g.Key))
        {
            var times = group.Select(r => r.Writes + r.Sync + r.Reads).Order().ToArray();
            var median = (times[(rounds - 1) / 2] + times[rounds / 2]) / 2;
            Console.WriteLine($"{group.Key,-12} {median.ToString("F2", CultureInfo.InvariantCulture),8} ms");
        }
        Console.WriteLine($"Raw samples: {csv}");
    }
}
