# From a ballot to a receipt

The experiment has a single consistency boundary for the shared balance. Each grant on its own can attract two votes. Only the fund knows whether the last 60 credits are still available.

## Dependencies in the solution

An arrow represents a direct project reference. The host chooses concrete adapters in [Experiment.cs](../src/Lab/Experiment.cs). The [boundary tests](../tests/Lab.Tests/BoundaryTests.cs) inspect compiled assembly references so the domain cannot start calling SQLite or a sibling adapter by accident.

```mermaid
flowchart TD
    Host["Lab · CLI and HTTP"]
    Host --> Adapters["Fund.Adapters"]
    Host --> Payouts["Fund.Payouts"]
    Host --> Events["Fund.Events"]
    Adapters --> App["Fund.Application"]
    Payouts --> App
    Events --> App
    Adapters --> Storage["Fund.Storage"]
    Payouts --> Storage
    Events --> Storage
    App --> Domain["Fund.Domain"]
```

| Project | Responsibility |
| --- | --- |
| [Fund.Domain](../src/Fund.Domain) | Commands, grant state, immutable facts, vote policy and replay |
| [Fund.Application](../src/Fund.Application) | The public fund interface, atomic storage contract, settlement port and handler |
| [Fund.Storage](../src/Fund.Storage) | Connection lifetime, parameter binding and transaction boundaries |
| [Fund.Adapters](../src/Fund.Adapters) | Script, layered data access, SQLite snapshot and memory adapter |
| [Fund.Payouts](../src/Fund.Payouts) | Outbox, worker and two implementations of the provider port |
| [Fund.Events](../src/Fund.Events) | Append-only fund history, historical replay and SQL query projection |
| [Lab](../src/Lab) | Wiring, browser workbench, HTTP provider, trace runner and measurement harness |

The reference diagram describes code dependencies. At runtime a handler calls an interface whose implementation lives in a different assembly. In particular, `GrantHandler` calls `IBookStore.Update` without having a reference to the SQLite adapter.

## The state machine

```mermaid
stateDiagram-v2
    [*] --> Pending : proposal
    Pending --> Pending : nondecisive ballot
    Pending --> Rejected : two No votes
    Pending --> Reserved : two Yes votes and enough credits
    Reserved --> Paid : provider confirms
    Reserved --> Released : provider declines
```

The common contract ends at Reserved or Rejected. In the modular design, a timeout leaves the grant Reserved. Released is terminal for that request. Retrying a rejected ballot on **another** request is allowed because that ballot never committed. Any command failing a policy check leaves the previous state intact.

## 01 and 02 · Where does the transaction start?

In [TransactionScript](../src/Fund.Adapters/TransactionScript.cs) the method starts a write transaction, reads the book, applies the voting rule and writes the ballot plus any stage change. Follow the same path through [GrantService](../src/Fund.Adapters/Layered/GrantService.cs) and [GrantData](../src/Fund.Adapters/Layered/GrantData.cs). The service now speaks in terms of repository operations. Both versions use the same tables, same ordering, same policy and same lock boundary.

A repository split into independent auto-committing methods could persist a vote before discovering an insufficient balance. This lab passes one session through all repository operations. Throwing exits the transaction without committing.

## 03 · What exactly does the port promise?

The port accepts a decision function. The adapter supplies the latest state and commits all returned facts as a unit. There must be no competing write between those actions. The memory adapter holds a process-local lock. The SQLite adapter acquires an immediate write transaction before loading the snapshot. The decision function never performs network I/O.

This is a deliberately coarse solution. [Database.cs](../src/Fund.Storage/Database.cs) opens a connection per operation, disables pooling and uses a ten-second busy timeout. Independent design databases can run concurrently. SQLite serializes writers in one database. The single-user web host also orders UI steps, so the [concurrency test](../tests/Lab.Tests/ContractTests.cs) uses two independent instances directly.

## 04 · What if a reply goes missing?

The grant module changes the snapshot and writes a local message in the **same** SQLite transaction through the `Outbox.OnFact` hook. The worker starts a separate transaction to record each attempt, releases its lock, and calls a provider. The provider stores the first decision under a stable delivery key. An identical retry returns the saved decision. A different transfer using the same key is rejected.

```mermaid
sequenceDiagram
    participant G as Grants
    participant Q as Outbox
    participant W as Worker
    participant P as Provider
    G->>Q: Commit reservation and transfer together
    W->>Q: Record attempt 1
    W->>P: Submit transfer with key K
    P->>P: Persist receipt K
    P--xW: Reply lost
    W->>Q: Record attempt 2
    W->>P: Submit transfer with key K
    P-->>W: Return saved receipt
    W->>G: Resolve payment
    G->>Q: Commit Paid and Done together
```

**Delivery and effect are distinct.** Multiple delivery attempts can produce one effective payment. This depends on the provider retaining its first decision for each key and rejecting a different payload. The example models a small orchestrated saga. A durable decline triggers the compensating action of releasing the reservation. An ambiguous outcome keeps the grant Reserved.

### Two ledgers, one delivery key

In [the regression test](../tests/Lab.Tests/ReceiptTests.cs), the HTTP handler commits to a second SQLite database and omits only `paid` from the first successful response. At revision `d70ca07`, the reader filled in a missing Boolean with `false`. The worker released the 60 credits already paid to Ayu. After restart, Deni could approve another 50 for Bima.

| First response, after repeating the vote and dispatching again | Available | Reserved | Local paid | Provider paid | Receipts |
| --- | ---: | ---: | ---: | ---: | ---: |
| Explicit payment | 40 | 0 | 60 | 60 | 1 |
| Explicit decline | 50 | 0 | 50 | 50 | 2 |
| Missing decision at `d70ca07` | 50 | 0 | 50 | 110 | 2 |
| Missing decision with strict validation | 40 | 0 | 60 | 60 | 1 |

`Book.Available` subtracts reserved and paid from 100. Adding those amounts back always gives 100, even after a mistaken release. At a stable checkpoint, join this fund's outbox to the provider by delivery key. Count every receipt, but sum only paid amounts. Check **local paid ≤ provider paid ≤ local paid + reserved ≤ 100**.

Totals can hide a payment sent to the wrong person. Also match each key's grant ID, member and amount. A provider payment needs a matching Reserved or Paid grant. Each local Paid grant needs a payment, and each Released grant needs a decline. A remote decision can precede local acknowledgement. During that interval the outbox stays open. For example, immediately after the incomplete response the corrected fund has 40 available, 60 reserved and zero paid, with 60 paid at the provider.

The [HTTP reader](../src/Fund.Payouts/Provider.cs) checks the response status, rejects duplicate properties and parses into a separate wire type with a nullable Boolean. Only an explicit decision with the expected transfer becomes a receipt. The [worker](../src/Fund.Payouts/Worker.cs) checks transfer equality again for other providers. Both dispatch and lookup call `GrantHandler.Resolve`. A conflicting terminal decision raises `conflicting_receipt`.

### Recovery table

| Interruption | Durable state | Recovery |
| --- | --- | --- |
| Before the grant transaction commits | Neither new ballot nor new outbox message | Submit the command again |
| After reservation, before delivery | Reserved grant with pending transfer | Dispatch the next item |
| After claim, before provider I/O | Count incremented, next eligibility or review already recorded | Retry when eligible or inspect the review row |
| Provider offline, HTTP error or timeout | Reservation held, cause recorded | Check the receipt or retry with the same key |
| Missing, malformed, ambiguous or mismatched receipt | Payment possible, reservation held | Look up the original key or wait for a valid retry |
| Receipt committed but reply lost | One provider receipt and an open outbox entry | Reconcile with a GET or repeat the original POST |
| Local settlement fails during commit | Both snapshot and completion roll back | Apply the provider's stored receipt again |
| Third scheduled attempt fails | Review flag, no deadline, credits held | Reconcile. If no decision can be found, investigate before resuming |
| Lookup missing, unreachable or conflicting | No new payment, existing state unchanged | Retain the key, resolve discrepancies, resume only when safe |
| Explicit decline | Released grant and completed outbox entry | Other requests can reserve those credits |
| Two workers deliver or reconcile at once | Both use the same key | Identical settlements are idempotent. A stale failure cannot reopen a finished row |

### Who gets the next attempt?

The in-process provider uses a separate SQLite file. The optional loopback host has its own directory and lifetime. Both retry policies advance by hand. Immediate delivery always chooses the oldest unfinished row. A failing row can starve every later transfer.

Scheduled delivery persists a logical clock alongside the outbox. One `advance` step increments it by one. Under the SQLite writer lock, dispatch selects the earliest eligible deadline, breaking ties by insertion order. It increments lifetime and cycle counts and saves a fallback before releasing the lock. Attempts one and two set deadlines one and two ticks ahead. Attempt three sets review. This conservative rule also counts abandoned claims. A successful settlement clears the deadline and review flag. A failure updates only its own still-open attempt. An operator can `resume` a review row without changing the payload, key or lifetime count.

A retry is safe only while the provider remembers the first decision. If it expires keys, an absent receipt can mean the first payment succeeded and was forgotten. Hold the reservation and consult durable payment history by transfer reference before another POST. See [ADR 005](decisions/README.md#adr-005--choose-when-to-retry) for the operating trade-offs.

## 05 · Who is allowed to authorize the next vote?

[EventFund](../src/Fund.Events/EventFund.cs) replays the current stream while holding the write transaction, decides and appends facts. A delayed projector reads events in order and maintains grant cards. Both cards and checkpoint advance in a single transaction. Rebuild clears only those derived rows before applying the original history.

```mermaid
flowchart TD
    Vote["Incoming vote"] --> Decide["Decide against replayed state"]
    Decide -->|accepted facts| Log[("Event stream")]
    Log -->|next command| Decide
    Log --> Project["Project after checkpoint"]
    Project --> Cards[("Cards and checkpoint")]
    Cards --> Query["Read current projection"]
    Log --> History["Replay through revision"]
```

Revision 5 in the seeded example contains positions 5 and 6, a Yes ballot and a reservation. Historical queries stop at a complete revision. This avoids displaying two Yes votes without the corresponding reservation. The projector works from stored facts, so a later policy change does not rewrite an earlier decision.

The event log and projection have separate schemas inside one file. The lab makes lag visible through explicit stepping. It does not measure throughput of separate database servers or provide long-term event format migration.
