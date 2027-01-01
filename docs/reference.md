# Command and HTTP reference

Run the commands from the repository root with the .NET 10 SDK. The initial restore needs NuGet access. To build in a sandbox without MSBuild worker sockets, use `dotnet build -c Release -m:1 -p:UseSharedCompilation=false` and execute `dotnet src/Lab/bin/Release/net10.0/Lab.dll demo`. The same DLL accepts all commands below.

## Commands

| Command after `dotnet run --project src/Lab --` | Effect |
| --- | --- |
| `demo` | Seed all five designs, attempt a competing vote and recover a lost reply |
| `serve [--port 5080] [--provider http://127.0.0.1:5081] [--policy scheduled]` | Open the browser host on loopback using temporary, seeded databases |
| `provider [--port 5081] [--data DIRECTORY]` | Start only the HTTP provider and its ledger |
| `run --design NAME --file PATH [--data DIRECTORY] [--provider URL] [--policy scheduled]` | Execute a JSON Lines trace on an empty or reopened fund and print one observation per command |
| `bench [--rounds 5] [--csv results/benchmark.csv]` | Run 1–100 measured rounds plus one discarded warm-up round |
| `help` | Show command usage |

Design names are `script`, `layered`, `hexagonal`, `modular` and `events`. Names and member IDs are case-sensitive. With no command the app runs `demo`. The provider URL accepts IPv4 loopback HTTP only. The modular design alone consumes it.

`run` reads standard input with `--file -`. It starts empty by default, unlike the pre-seeded browser. Passing `--data` stores files under that directory and reuses them on the next invocation. Reusing a directory with the same input can trigger duplicate-command errors. Use a new one for a clean run. Keep the same provider and ledger with an existing fund for all retries.

Modular funds default to `--policy immediate`. Choose `--policy scheduled` to bound retries and let later work through. The fund remembers its policy, tick and outbox across invocations with the same `--data`. Omit the policy flag when reopening. See the [lab guide](labs.md) for runnable restart and recovery experiments.

## Trace vocabulary

Send one JSON object per line. Use the same body in `POST /api/{design}` on the lab host.

| Scope | Example | Meaning |
| --- | --- | --- |
| All | `{"op":"propose","id":"G-03","member":"Deni","amount":25}` | Open a request for 1–100 whole credits |
| All | `{"op":"vote","id":"G-03","member":"Bima","yes":true}` | Submit one Yes or No ballot |
| All | `{"op":"read"}` | Observe current state without changing it |
| Modular | `{"op":"policy","policy":"scheduled"}` | Select `immediate` or `scheduled` before the first attempt |
| Modular | `{"op":"advance"}` | Advance the logical clock by one tick without dispatching |
| Modular | `{"op":"dispatch"}` | Send the next eligible transfer normally, equivalent to fault `none` |
| Modular | `{"op":"dispatch","fault":"lostReply"}` | Call the provider and stop before local completion |
| Modular | `{"op":"dispatch","fault":"missingDecision"}` | Commit the provider decision and omit only `paid` from the response before HTTP receipt validation |
| Modular | `{"op":"dispatch","fault":"offlineFirst"}` | Simulate HTTP 503 for G-01 and deliver other grants normally |
| Modular | `{"op":"dispatch","fault":"unavailable"}` | Record an attempt and simulate an outage |
| Modular | `{"op":"dispatch","fault":"decline"}` | Ask the provider to decline a new transfer |
| Modular | `{"op":"reconcile","id":"G-01"}` | Look up this grant's original delivery key and settle a matching receipt without sending a payment |
| Modular | `{"op":"resume","id":"G-01"}` | Reopen a row in review for another cycle with its original key and payload |
| Events | `{"op":"project"}` | Advance from the stored checkpoint |
| Events | `{"op":"rebuild"}` | Recreate the read model from the beginning |
| Events | `{"op":"replay","revision":4}` | Return an earlier state without changing the current view |
| Browser host only | `{"op":"reset"}` | Replace the selected temporary fund with the original two grants |
| Browser host, modular | `{"op":"reset","policy":"scheduled","amount":40}` | Start over at tick 0 with both grants reserved. Choose 50 for the original pending G-02 |

IDs contain 1–40 ASCII letters, digits, hyphens or underscores. Member names are `Ayu`, `Bima`, `Citra` and `Deni`. Revision 0 is an empty fund. Replay accepts complete revisions through the current one.

Each fault applies to one dispatch. Repeat `offlineFirst` on every dispatch to test head-of-line blocking. Immediate dispatch always retries the oldest unfinished transfer. Scheduled dispatch selects the earliest due row, breaking ties by insertion order. After the first two unsuccessful attempts, wait one and then two ticks. A third failure leaves the row in review and its credits reserved. Neither elapsed wall time nor restarting a process advances this clock.

### Read an observation

| Field | Interpretation |
| --- | --- |
| `design`, `op`, `error` | The selected design, action and rule violation if one occurred |
| `view` | What a normal query returns. This may lag for the events design |
| `head` | The committed write-side state, exposed for teaching and diagnostics |
| `cursor`, `events` | Last projected position and ordered facts with revision numbers |
| `historical` | State selected by replay, or null for ordinary operations |
| `policy`, `tick` | Modular retry policy (`Immediate` or `Scheduled`) and current logical time |
| `queueState`, `nextId` | `Ready` with the next grant ID, `Deferred` for future work, `Review` for manual intervention or `Empty` when all rows are done |
| `outbox` | One row per transfer, including completed rows. See below for details |
| `receipts` | Count of provider decisions including declines. Null with a remote provider |
| `delivery`, `reason` | Outcome of this step and a diagnostic when available |

Each outbox row has a fixed `transfer` with `key`, `grantId`, `member` and `amount`. Inspect `attempts` for lifetime claims, `cycleAttempts` for the current retry cycle and `nextTick` for eligibility. Rows in review or already done have no next tick. Check `lastFailure`, `review`, `done` and `actions` before deciding what to do next. The next row offers `dispatch`. Every row permits `reconcile`, including a completed row for repeat verification. Only a review row offers `resume`. If both deferred and review rows exist, the queue reports `Deferred` and each review flag remains visible.

`delivery` reports the action just taken. `Paid` and `Released` confirm settlement. `Retry`, `Interrupted` and `Review` can leave a transfer reserved. A dispatch with no eligible row returns `Empty`, `Deferred` or `Review` without adding an attempt. An unsuccessful lookup returns `Unresolved`. A successful resume returns `Resumed` and requires a separate dispatch. For example, a `Retry` for G-01 can leave the queue `Ready` for G-02.

`head` and other diagnostic fields are collected after command execution. Separate read transactions can observe different instants if multiple CLI processes write to one directory concurrently. The host serializes browser steps. The API returns 200 on success, 409 with an observation on rule violations, 400 for malformed or inapplicable steps, and 404 for an unknown design. The trace runner prints rule violations as data and continues. Argument and JSON errors stop the run with exit code 2. Earlier commands have already committed.

### HTTP example

With the browser host running, these calls inspect the seeded event experiment and advance the query side. Reset before repeating if you want the initial lag.

```sh
curl -s http://127.0.0.1:5080/api/events -H 'Content-Type: application/json' -d '{"op":"read"}'
curl -s http://127.0.0.1:5080/api/events -H 'Content-Type: application/json' -d '{"op":"project"}'
```

To observe the scheduled policy, start a fresh modular example and simulate the same failure rule twice. The second dispatch pays G-02. Reconciliation for G-01 leaves its 60 reserved because the provider has no decision.

```sh
url=http://127.0.0.1:5080/api/modular
curl -s "$url" -H 'Content-Type: application/json' -d '{"op":"reset","policy":"scheduled","amount":40}'
curl -s "$url" -H 'Content-Type: application/json' -d '{"op":"dispatch","fault":"offlineFirst"}'
curl -s "$url" -H 'Content-Type: application/json' -d '{"op":"dispatch","fault":"offlineFirst"}'
curl -s "$url" -H 'Content-Type: application/json' -d '{"op":"reconcile","id":"G-01"}'
```

### Provider API

Both hosts expose `GET /health`. The provider exposes `GET /receipts/count` for its entire ledger. `GET /receipts/{key}` returns the stored receipt or HTTP 404 for an unknown key. It never creates a decision. The worker sends the following structure to `POST /receipts`. Use a new delivery key for a distinct transfer.

```json
{
  "transfer": {
    "key": "f2ef71d32cf349259669b050897da0f3",
    "grantId": "G-01",
    "member": "Ayu",
    "amount": 60
  },
  "simulateDecline": false,
  "omitDecision": false,
  "simulateUnavailable": false
}
```

The optional simulation flags default to false. `simulateUnavailable` returns HTTP 503 before recording anything. `omitDecision` drops only `paid` from the HTTP 200 body after the ledger transaction commits. A lookup always reads the stored decision.

The successful response to a payment or lookup must include the original transfer and a single JSON Boolean `paid`. Only an exact match with `paid: false` releases credits. The reader expects the camel-case fields shown above for `transfer`, including a numeric amount. Missing, duplicate, null or mistyped decisions, invalid JSON, mismatches, timeouts and HTTP errors leave a pending reservation intact. Reconciliation uses the same validation as delivery.

A repeated key with a changed transfer gets HTTP 409. An identical retry preserves the original result even if the simulation flag changes. A web reset with a remote provider creates new transfer keys and leaves the remote ledger intact. Filter provider receipts by this fund's keys when comparing totals. A provider that expires keys needs an independent payment history check before an uncertain transfer can safely be retried.
