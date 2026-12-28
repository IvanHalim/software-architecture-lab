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

**Delivery and effect are distinct.** Multiple deliveries are possible. One effective transfer depends on the provider retaining a decision for each delivery key. The example models a small orchestrated saga. A durable decline triggers the compensating action of releasing the reservation. An ambiguous outcome stays pending.

| Interruption | Durable state | Recovery |
| --- | --- | --- |
| Before the grant transaction commits | Neither new ballot nor new outbox message | Submit the command again |
| After reservation, before delivery | Reserved grant with pending transfer | Dispatch the next item |
| Provider offline or response timeout | Attempt incremented, grant still Reserved | Retry the same key |
| Receipt committed but local completion lost | One provider receipt and an open outbox entry | Retry and apply the saved receipt |
| Explicit decline | Released grant and completed outbox entry | Other requests can reserve those credits |
| Two workers deliver at once | Both use the same key | Identical local settlements are idempotent |

The in-process provider uses a separate SQLite file. The optional HTTP host runs the same provider code in another process. It has its own data directory and lifetime. The manual worker uses oldest-pending-first ordering. A permanently failing item can block later ones. There are no leases, background scheduling, retry limits or dead-letter queues here.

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
