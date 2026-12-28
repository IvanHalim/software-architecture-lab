# Practical labs

Run these exercises on a disposable checkout. Start with `dotnet test`. For the interactive exercises run `dotnet run --project src/Lab -- serve` and open [the workbench](http://127.0.0.1:5080). The [notebook](../notebooks/01_Architecture_Walkthrough.ipynb) automates the comparisons with independent temporary databases.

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

Select **Modular**. Dispatch with **Lose reply after commit**. Write down the key, attempt count and receipt count. Retry with **Provider declines** instead of normal delivery.

**Check.** The payment still succeeds because the provider recorded the original decision. The flag only controls a new decision. The pending message now has two attempts and one saved receipt.

Reset and try **Provider declines** on the first attempt. Vote Yes on G-02, then deliver that transfer normally. At the end G-01 is Released, G-02 is Paid and 50 credits remain. Compare [the compensation trace](../samples/compensation.jsonl) with [the retry trace](../samples/lost-reply.jsonl).

## 5 · Take the provider offline

Start the lab in one terminal with the remote adapter enabled.

```sh
dotnet run --project src/Lab -- serve --provider http://127.0.0.1:5081
```

1. With no provider running, choose **Normal delivery** and dispatch. The reservation stays in place.
2. In a second terminal, start the provider with a persistent data directory.

```sh
dotnet run --project src/Lab -- provider --data results/provider
```

3. In the browser choose **Lose reply after commit** and dispatch. Read [the receipt counter](http://127.0.0.1:5081/receipts/count).
4. Stop only the provider with Ctrl+C. Restart it using the same command and directory.
5. Retry normally. The provider count stays unchanged and the local grant becomes Paid. A preexisting provider ledger may contain older decisions.

Run `python scripts/smoke.py` after a Release build for an automated version on ports 15960 and 15961. Choose another adjacent pair with `--base-port 17000`.

**Extension.** Introduce a simulated permanently failing transfer and a second valid one. The current oldest-first strategy blocks the second item. Design a due-time queue with a fake clock and a bounded retry policy. Write a test for eventual progress of the second item before changing the worker.

## 6 · Decide whether the extra structure earned its cost

Run [the benchmark](benchmark.md) twice. Then draft a decision record using the [existing records](decisions/README.md) as examples. Name the user-visible requirement, the failure you can reproduce, the new complexity and one trigger for revisiting the decision. Test the proposed change against the same command traces. Include timing variation alongside medians.
