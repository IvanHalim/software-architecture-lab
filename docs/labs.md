# Practical labs

Run these exercises on a disposable checkout. Start with `dotnet test`. For the interactive exercises run `dotnet run --project src/Lab -- serve` and open [the workbench](http://127.0.0.1:5080). [Notebook 01](../notebooks/01_Architecture_Walkthrough.ipynb) compares the five designs with independent temporary databases.

## 1 · Find the change boundary

**Question.** Would moving SQL into a repository make a rule change cheaper?

1. Compare [TransactionScript](../src/Fund.Adapters/TransactionScript.cs) and [GrantService](../src/Fund.Adapters/Layered/GrantService.cs). Trace the second Yes vote through the write transaction.
2. On a practice branch, add a test for a new requirement that grant amounts must be multiples of five. Submit 12 and expect `invalid_increment`. Submit 15 and expect a pending request. Run the new test against all five designs.
3. Add the rule once to [Policy.CheckProposal](../src/Fund.Domain/Policy.cs), then rerun the tests. Check whether the UI also needs a change to its numeric input.
4. As a separate experiment, rename the relational votes column `yes` to `supports` in a fresh database. Trace which read queries and write sites must move together.

**Check.** A policy change can be localized even with a transaction script because policy is already shared. A persistence change affects an embedded SQL statement in the first workflow. The layered service can keep its use of `Record` intact. Restore the original rule before the next exercise.

## 2 · Race two decisive ballots

Run just the concurrency checks.

```sh
dotnet test --filter FullyQualifiedName~TwoConnectionsRace
```

Two requests for 60 have one Yes vote each. Two independent instances open the same file and attempt the second vote. Predict both legal outcomes before reading the assertions in [ContractTests](../tests/Lab.Tests/ContractTests.cs).

**Check.** Either request can win. One command fails with `insufficient_credits`. The fund has 40 available and the losing request still has one ballot. The immediate write transaction begins before either balance check. Browser clicks alone cannot exercise this race because the teaching host serializes steps.

## 3 · Reconstruct a disputed decision

Select **Event sourcing** and reset. The last two positions share revision 5. Compare the query side and write side before and after **Catch up**. Move the historical revision slider from 4 to 5. Then rebuild and compare the JSON.

**Check.** Revision 4 has 100 free and revision 5 has 40. The historical query leaves the current state untouched. Rebuilding leaves the event positions unchanged. The [fault-injection test](../tests/Lab.Tests/EventTests.cs) aborts a card update with a SQLite trigger. Both the partial read model and the checkpoint are rolled back.

**Extension.** Add a second projection counting requests per member. Give it its own checkpoint. Prove that rebuilding it changes neither the stream nor the existing grant cards.

## 4 · Model a lost reply and a refusal

Select **Modular**. Start with the **Immediate** policy and **60 + 50** opening grants. Dispatch with **Lose reply after commit**. Write down the key, attempt count and receipt count. Retry with **Provider declines**.

**Check.** The payment still succeeds because the provider recorded the original decision. The flag only controls a new decision. The completed message now has two attempts and one saved receipt.

Use **Reset design** and **Start over**. Try **Provider declines** on the first attempt. Vote Yes on G-02, then deliver that transfer normally. At the end G-01 is Released, G-02 is Paid and 50 credits remain. Compare [the compensation trace](../samples/compensation.jsonl) with [the retry trace](../samples/lost-reply.jsonl).

## 5 · Take the provider offline

Stop the original workbench with Ctrl+C. Start the lab in one terminal with the remote adapter enabled.

```sh
dotnet run --project src/Lab -- serve --provider http://127.0.0.1:5081
```

1. With no provider running, choose **Normal delivery** and dispatch. The reservation stays in place.
2. In a second terminal, start the provider with a persistent data directory.

```sh
ledger=$(mktemp -d)
dotnet run --project src/Lab -- provider --data "$ledger"
```

3. In the browser choose **Lose reply after commit** and dispatch. Read [the receipt counter](http://127.0.0.1:5081/receipts/count).
4. Stop only the provider with Ctrl+C. Repeat just the `dotnet` line to reuse the same directory.
5. Retry normally. The provider count stays unchanged and the local grant becomes Paid. A preexisting provider ledger may contain older decisions.

Run `python scripts/smoke.py` after a Release build for an automated version on ports 15960 and 15961. It also exercises both review outcomes below over HTTP. Choose another adjacent pair with `--base-port 17000`.

## 6 · Can a balanced fund pay out 110?

**Predict.** The provider saves a payment and returns HTTP 200 with the correct transfer but no `paid` field. Can Deni now approve G-02? Which ledger answers that question?

Run [the trace](../samples/missing-decision.jsonl) in two processes, reopening both SQLite files after the incomplete reply. The following shell commands start from the repository root.

```sh
dotnet build -c Release
lab=src/Lab/bin/Release/net10.0/Lab.dll
fund=$(mktemp -d)
head -n 7 samples/missing-decision.jsonl | dotnet "$lab" run --design modular --data "$fund" --file -
tail -n 2 samples/missing-decision.jsonl | dotnet "$lab" run --design modular --data "$fund" --file -
```

1. At line 6 Deni's decisive vote for 50 rolls back. At line 7 the worker keeps 60 reserved, 40 available and the same delivery key. The provider has paid 60. Find the diagnostic in `reason`.
2. After restart Deni still gets `insufficient_credits`. A normal retry retrieves the original receipt. Match the key, grant ID, member and amount across both runs. There are two attempts, one paid receipt and 40 free credits.
3. In [Notebook 02](../notebooks/02_Receipt_Recovery.ipynb), inspect the two databases. Sum amounts only where `paid` is true and the key belongs to this fund. A decline adds a receipt and zero paid credits.

**Check.** The old reader supplied `false` for a missing Boolean. It released Ayu's 60, so Bima could receive another 50. The fund showed 50 available, zero reserved and 50 paid while the provider had paid 110. The local equation always adds up because `Available` is defined as `100 − Reserved − Paid`.

When no commands are in flight, verify **local paid ≤ provider paid ≤ local paid + reserved ≤ 100**. Check each key too. Every provider payment must match a Reserved or Paid grant, and Paid and Released grants must agree with the provider's decision.

<details>
<summary>Optional · Run the regression tests against the original revision</summary>

The notebook includes the historical result. If your Git history includes `d70ca07`, you can also measure it directly. Export that revision to a disposable directory and copy in only [the regression tests](../tests/Lab.Tests/ReceiptTests.cs) and their project file. This leaves the working tree untouched.

```sh
original=$(mktemp -d)
git archive d70ca07 | tar -x -C "$original"
cp tests/Lab.Tests/Lab.Tests.csproj tests/Lab.Tests/ReceiptTests.cs "$original/tests/Lab.Tests/"
(
  cd "$original" &&
  dotnet restore --locked-mode &&
  dotnet test -c Release --no-restore -m:1 --filter FullyQualifiedName~ReceiptTests --logger "console;verbosity=detailed"
)
```

Expect one failing test, the missing decision, with local paid 50 and provider paid 110. The controls pass. The immediate dispatch test reports eight attempts for G-01 and zero for G-02. Run the same filter in the current checkout to see all four pass.

</details>

## 7 · Let a healthy transfer through

**Predict.** Reduce G-02 to 40 so both grants reserve. Only G-01 gets HTTP 503. How many attempts will each receive in eight immediate dispatches?

In **Modular → Change setup**, select **Immediate**, **60 + 40** and **Start over**. Keep **G-01 returns HTTP 503** selected. Dispatch eight times. Repeat with **Scheduled** and the same opening grants. Use **Advance 1 tick** to move time. The worker never runs on its own.

| Tick | Step in scheduled mode | What to check |
| ---: | --- | --- |
| 0 | Dispatch G-01 | Next attempt due at 1 |
| 0 | Dispatch again | G-02 paid 40, G-01 reserved 60 |
| 0 | Restart the CLI and dispatch | Deferred, attempt counts still 1 and 1 |
| 1 | Dispatch G-01 | Next attempt due at 3 |
| 2 | Inspect the queue | Deferred, no attempt |
| 3 | Dispatch G-01 | Review, attempts 3 and 1, 60 still reserved |

After a Release build, these commands run the full traces. The checker also restarts the immediate run after four dispatches and the scheduled run after two.

```sh
dotnet run --project src/Lab -c Release --no-build -- run --design modular --file samples/immediate.jsonl
dotnet run --project src/Lab -c Release --no-build -- run --design modular --file samples/scheduled.jsonl
dotnet run --project src/Lab -c Release --no-build -- run --design modular --file samples/reconcile.jsonl
python scripts/check_samples.py
```

**Check.** Immediate dispatch tried G-01 eight times and G-02 zero times. Scheduled dispatch let G-02 proceed at tick 0. Use [Notebook 03](../notebooks/03_Outbox_Scheduling.ipynb) to plot the cost in attempts and credits held. Then compare two reasons for review.

- **No decision recorded.** In the scheduled 60 + 40 run, choose **Reconcile** for G-01. The missing receipt leaves 60 reserved. Select **Resume**, then **Normal delivery** and retry. G-01 has four lifetime attempts and G-02 has one. The provider has paid 100 across two keys.
- **Decision unreadable.** Start over with **Scheduled** and **60 + 50**. Choose **Omit paid after commit** on each dispatch at ticks 0, 1 and 3. Select **Reconcile**. The worker looks up the stored payment and settles 60 without a fourth delivery. The [reconciliation trace](../samples/reconcile.jsonl) repeats the lookup and leaves the same balances.

**Extension.** Suppose the provider forgets old keys overnight. A missing receipt might now belong to a paid transfer. Keep the reservation and investigate the provider's durable payment records before sending anything again. Which evidence would make a retry safe?

## 8 · Decide whether the extra structure earned its cost

Run [the benchmark](benchmark.md) twice. Then draft a decision record using the [existing records](decisions/README.md) as examples. Name the user-visible requirement, the failure you can reproduce, the new complexity and one trigger for revisiting the decision. Test the proposed change against the same command traces. Include timing variation alongside medians.
