# Command and HTTP reference

Run the commands from the repository root with the .NET 10 SDK. The initial restore needs NuGet access. To build in a sandbox without MSBuild worker sockets, use `dotnet build -c Release -m:1 -p:UseSharedCompilation=false` and execute `dotnet src/Lab/bin/Release/net10.0/Lab.dll demo`. The same DLL accepts all commands below.

## Commands

| Command after `dotnet run --project src/Lab --` | Effect |
| --- | --- |
| `demo` | Seed all five designs, attempt a competing vote and recover a lost reply |
| `serve [--port 5080] [--provider http://127.0.0.1:5081]` | Open the browser host on loopback using temporary, seeded databases |
| `provider [--port 5081] [--data DIRECTORY]` | Start only the HTTP provider and its ledger |
| `run --design NAME --file PATH [--data DIRECTORY] [--provider URL]` | Execute a JSON Lines trace on an empty or reopened fund and print one observation per command |
| `bench [--rounds 5] [--csv results/benchmark.csv]` | Run 1–100 measured rounds plus one discarded warm-up round |
| `help` | Show command usage |

Design names are `script`, `layered`, `hexagonal`, `modular` and `events`. Names and member IDs are case-sensitive. With no command the app runs `demo`. The provider URL accepts IPv4 loopback HTTP only. The modular design alone consumes it.

`run` reads standard input with `--file -`. It starts empty by default, unlike the pre-seeded browser. Passing `--data` stores files under that directory and reuses them on the next invocation. Reusing a directory with the same input can trigger duplicate-command errors. Use a new one for a clean run. Keep the same provider and ledger with an existing fund for all retries.

## Trace vocabulary

Send one JSON object per line. Use the same body in `POST /api/{design}` on the lab host.

| Scope | Example | Meaning |
| --- | --- | --- |
| All | `{"op":"propose","id":"G-03","member":"Deni","amount":25}` | Open a request for 1–100 whole credits |
| All | `{"op":"vote","id":"G-03","member":"Bima","yes":true}` | Submit one Yes or No ballot |
| All | `{"op":"read"}` | Observe current state without changing it |
| Modular | `{"op":"dispatch","fault":"lostReply"}` | Call the provider and stop before local completion |
| Modular | `{"op":"dispatch","fault":"unavailable"}` | Record an attempt and simulate an outage |
| Modular | `{"op":"dispatch","fault":"decline"}` | Ask the provider to decline a new transfer |
| Modular | `{"op":"dispatch"}` | Send or retry the oldest pending message normally |
| Events | `{"op":"project"}` | Advance from the stored checkpoint |
| Events | `{"op":"rebuild"}` | Recreate the read model from the beginning |
| Events | `{"op":"replay","revision":4}` | Return an earlier state without changing the current view |
| Browser host only | `{"op":"reset"}` | Replace the selected temporary fund with the original two grants |

IDs contain 1–40 ASCII letters, digits, hyphens or underscores. Member names are `Ayu`, `Bima`, `Citra` and `Deni`. Revision 0 is an empty fund. Replay accepts complete revisions through the current one.

### Read an observation

| Field | Interpretation |
| --- | --- |
| `design`, `op`, `error` | The selected design, action and rule violation if one occurred |
| `view` | What a normal query returns. This may lag for the events design |
| `head` | The committed write-side state, exposed for teaching and diagnostics |
| `cursor`, `events` | Last projected position and ordered facts with revision numbers |
| `historical` | State selected by replay, or null for ordinary operations |
| `outbox` | Delivery key, grant, recipient, amount, attempt count and completion flag |
| `receipts` | Count of provider decisions including declines. Null with a remote provider |
| `delivery` | Worker outcome of Empty, Retry, Interrupted, Paid or Released |

`head` and other diagnostic fields are collected after command execution. Separate read transactions can observe different instants if multiple CLI processes write to one directory concurrently. The host serializes browser steps. The API returns 200 on success, 409 with an observation on rule violations, 400 for malformed or inapplicable steps, and 404 for an unknown design. The trace runner prints rule violations as data and continues. Argument and JSON errors stop the run with exit code 2. Earlier commands have already committed.

### HTTP example

With the browser host running, these calls inspect the seeded event experiment and advance the query side. Reset before repeating if you want the initial lag.

```sh
curl -s http://127.0.0.1:5080/api/events -H 'Content-Type: application/json' -d '{"op":"read"}'
curl -s http://127.0.0.1:5080/api/events -H 'Content-Type: application/json' -d '{"op":"project"}'
```

Both hosts expose `GET /health`. The provider exposes `GET /receipts/count` and `POST /receipts`. The worker sends the following structure. Use a new delivery key for a distinct transfer.

```json
{
  "transfer": {
    "key": "f2ef71d32cf349259669b050897da0f3",
    "grantId": "G-01",
    "member": "Ayu",
    "amount": 60
  },
  "simulateDecline": false
}
```

The response includes the original transfer and a Boolean `paid`. A repeated key with a changed transfer gets HTTP 409. An identical retry preserves the original result even if the simulation flag changes. A web reset with a remote provider creates new transfer keys and leaves the remote ledger intact.
