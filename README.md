# Software Architecture Lab

**One community fund. Five C# implementations. The same vote can expose a stale read, a race for the last credits, or a payout with a missing reply.**

Explore where to put a business rule, what a transaction protects and how the system recovers when another process goes offline. Each experiment includes runnable code, a shared behavioral contract and a way to inspect the resulting state.

[Walkthrough](notebooks/01_Architecture_Walkthrough.ipynb) · [Receipt recovery](notebooks/02_Receipt_Recovery.ipynb) · [Outbox scheduling](notebooks/03_Outbox_Scheduling.ipynb) · [Lab exercises](docs/labs.md) · [Architecture](docs/architecture.md) · [CLI and API](docs/reference.md) · [Measurements](docs/benchmark.md)

![The local workbench shows Ayu's 60-credit reservation, Bima's pending request and a worker ready to lose its first reply.](docs/workbench.png)

## Start in two minutes

Install the **.NET 10 SDK**. Run the following commands from this directory. The first build downloads NuGet packages. SQLite runs in the application, so there is no database server to set up.

```sh
dotnet run --project src/Lab -- demo
dotnet run --project src/Lab -- serve
```

Open **[http://127.0.0.1:5080](http://127.0.0.1:5080)**. Stop the server with Ctrl+C. Each design has its own temporary database. **Reset design** resets only the selected example. The browser shares one session across tabs.

### Try these first

1. **Lose a reply.** In **Modular**, select **Dispatch transfer** with the opening preset. The provider has one receipt, yet 60 credits remain reserved. Choose **Retry transfer**. Two attempts have now produced one payment. Compare the delivery key before and after.
2. **Reverse a reservation.** Reset Modular, select **Provider declines** and dispatch. The fund has 100 available again. Vote Yes on G-02. The previously unaffordable 50-credit grant can proceed.
3. **Read stale information.** Open **Event sourcing**. The query view shows 100 available, while the write side has 40. Vote Yes on G-02. The vote fails. Select **Catch up** and then **Replay revision** at revision 4 to see both states.

## Two investigations in v0.2

**How can a 100-credit fund pay out 110 while its books still balance?** At `d70ca07` an HTTP 200 reply without a `paid` field became a decline. The provider had paid Ayu 60, but the fund released her reservation and authorized Bima's 50. Its local totals still added up because available credits are calculated by subtraction.

In **Modular**, start with **60 + 50** and try voting Yes on G-02 as Deni. Choose **Omit paid after commit**, dispatch and repeat Deni's vote. You should still see 40 available and 60 reserved. Retry normally or choose **Reconcile** to look up the existing receipt. [Follow the same key across a restart](notebooks/02_Receipt_Recovery.ipynb) and compare both ledgers.

**How can a healthy transfer proceed when an older one keeps failing?** Under **Change setup**, choose **60 + 40** and keep **G-01 returns HTTP 503** selected. Eight immediate dispatches all reach G-01. Start over with **Scheduled** and dispatch twice at tick 0. G-02 pays 40 while G-01 waits. Advance to ticks 1 and 3 and retry at each. The third failure sends G-01 to review with 60 still reserved. [Compare attempts and recovery paths](notebooks/03_Outbox_Scheduling.ipynb).

## What changes between designs?

| Design and entry point | Persistence and boundary | Question to investigate |
| --- | --- | --- |
| [01 · Transaction script](src/Fund.Adapters/TransactionScript.cs) | Direct SQL in the command workflow | How far can one transaction and a small amount of code take us? |
| [02 · Layered service](src/Fund.Adapters/Layered/GrantService.cs) | The same tables through a concrete repository | What moves when the database schema changes? |
| [03 · Hexagonal](src/Fund.Application/GrantHandler.cs) | Application-owned storage port with [memory](src/Fund.Adapters/MemoryBookStore.cs) and [SQLite](src/Fund.Adapters/SqliteBookStore.cs) adapters | What must both adapters guarantee? |
| [04 · Modular monolith](src/Fund.Payouts/Worker.cs) | Grant snapshot, transactional outbox and separate provider ledger | How can a retry avoid paying twice? |
| [05 · Event sourcing and CQRS](src/Fund.Events/EventFund.cs) | Append-only facts and an independently advanced read model | Which version of the fund can authorize a vote? |

The common comparison ends at reservation. The modular experiment extends that path through payout and compensation. The event experiment adds history, replay and a rebuildable projection. These patterns can be combined. Each row isolates a particular design decision.

## The contract

Ayu, Bima, Citra and Deni share **100 fictional credits**. Anyone can request 1–100 credits. The requester sits out. Each other member gets one ballot. Two Yes votes reserve the full amount. Two No votes close the request. If credits are insufficient, the decisive ballot rolls back and the member may vote again later.

**Available + reserved + paid = 100** at every committed step. The [policy](src/Fund.Domain/Policy.cs) is shared. For payouts, also check **local paid ≤ provider paid ≤ local paid + reserved ≤ 100** when work is paused. Count only paid receipts for this fund's keys. [Check each transfer too](docs/architecture.md#04--what-if-a-reply-goes-missing).

## Run the experiments

```sh
# Restore the committed package graph and run the contract, race and recovery tests
dotnet restore --locked-mode
dotnet build -c Release --no-restore -m:1
dotnet test -c Release --no-build -m:1
dotnet run --project src/Lab -c Release --no-build -- demo

# Print one JSON observation per input line
dotnet run --project src/Lab -c Release --no-build -- run --design events --file samples/replay.jsonl
dotnet run --project src/Lab -c Release --no-build -- run --design modular --file samples/lost-reply.jsonl

# Inspect the two-ledger trace, then compare dispatch policies and both review outcomes
lab=src/Lab/bin/Release/net10.0/Lab.dll
dotnet "$lab" run --design modular --file samples/missing-decision.jsonl
dotnet "$lab" run --design modular --file samples/immediate.jsonl
dotnet "$lab" run --design modular --policy scheduled --file samples/scheduled.jsonl
dotnet "$lab" run --design modular --policy scheduled --file samples/reconcile.jsonl

# Warm up, rotate the design order and write raw batch times
dotnet run --project src/Lab -c Release --no-build -- bench --rounds 10 --csv results/benchmark.csv
```

For the [two-process exercise](docs/labs.md#5--take-the-provider-offline), run a second ASP.NET Core host. After the Release build, use Node.js for the JavaScript syntax check and Python 3.10+ for the end-to-end checks. Both Python scripts use the standard library.

```sh
node --check src/Lab/wwwroot/app.js
python scripts/check_samples.py
python scripts/smoke.py
```

### Walk through the code in Jupyter

Start with [the five designs](notebooks/01_Architecture_Walkthrough.ipynb) or go straight to [receipt recovery](notebooks/02_Receipt_Recovery.ipynb) or [scheduling](notebooks/03_Outbox_Scheduling.ipynb). Each notebook has saved results and can independently build and run the .NET application from the repository or notebook directory. In a Python 3.10+ virtual environment, run the following to execute each notebook in a fresh kernel and open the collection.

```sh
python -m pip install -r notebooks/requirements.txt
python -m jupyter nbconvert --to notebook --execute --inplace --ExecutePreprocessor.timeout=180 --ExecutePreprocessor.record_timing=False notebooks/*.ipynb
python -m jupyterlab notebooks
```

### Where to continue

- [Trace a command and its dependencies](docs/architecture.md) through the seven production projects.
- [Work through the exercises](docs/labs.md) and change a rule, inject a failure or extend the benchmark.
- [Read the decision records](docs/decisions/README.md) to understand what the design gives up.
- [Inspect the included benchmark](docs/benchmark.md) and its [raw data](samples/benchmark.csv).

This is a single-user teaching application. All member identities and credits are fictional. The worker advances on demand and has no external payment integration. Keep the unauthenticated hosts on loopback and use disposable data. The full-stream replay and whole-fund snapshots intentionally favor small, inspectable examples.
