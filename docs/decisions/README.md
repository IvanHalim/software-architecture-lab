# Architecture decision records

These records explain the decisions behind the experiments. Each is accepted for the current teaching scope.

## ADR 001 · Compare one shared policy

**Context.** Five independently written rules could drift. A difference in eligibility would make the storage comparison hard to interpret.

**Decision.** Share immutable commands, a grant view and a pure voting policy. Let the first two implementations orchestrate writes directly. Use facts in the snapshot, modular and event implementations. Compare accepted states and error codes on identical traces.

**Consequence.** A shared rule defect could pass a comparison between designs. The test suite also states expected balances, rejects self-votes and checks exact-fit reservations independently.

**Revisit when** comparing alternative policies becomes the learning objective. Introduce a policy interface and preserve the chosen policy version with each request.

## ADR 002 · Acquire the write lock before reading

**Context.** Two requests for 60 credits can both look affordable against a pool of 100. A lock scoped to each grant leaves the shared invariant unprotected.

**Decision.** Use one SQLite file per experiment and one immediate write transaction per command. Serialize the whole small fund. Use an immutable snapshot or event stream inside the same boundary.

**Consequence.** Concurrency is easy to inspect, but whole-fund scans and serialized writers become expensive as the fund grows. A busy timeout can still fail.

**Revisit when** measuring sustained write contention. Test a versioned compare-and-swap or an atomic conditional balance update, include retries in latency and prove the same contract still holds.

## ADR 003 · Keep delivery separate from reservation

**Context.** A database commit and a provider's response can fail independently. Waiting for the provider inside the vote transaction would hold the SQLite lock during network I/O.

**Decision.** Persist the outgoing transfer beside the reservation, keep its key across attempts and store a durable receipt at the provider. Treat explicit refusal as a compensation and leave uncertain outcomes pending.

**Consequence.** The API can report Reserved even after the provider has accepted a transfer. The key must survive retries on both sides. The lab deliberately exposes this intermediate state.

**Revisit when** the external service has no idempotency contract or expires receipts. Require reconciliation by transfer reference before retrying an uncertain outcome.

## ADR 004 · Move the projector by hand

**Context.** A fast background consumer makes stale reads difficult to reproduce.

**Decision.** Advance the projection only on an explicit command. Update its checkpoint atomically with the read model. Group events from one command under a revision for replay.

**Consequence.** Lag is repeatable and has no time guarantee. Explicit catch-up or rebuild is required. The read model can be replaced without rewriting original facts.

**Revisit when** studying continuous delivery. Add a hosted projector and compare lag under different batch sizes while retaining deterministic tests.

## ADR 005 · Choose when to retry

**Context.** Both grants fit when Ayu needs 60 and Bima needs 40. With HTTP 503 for G-01 alone, eight oldest-first dispatches across a restart all reach Ayu's transfer. Bima's transfer could succeed immediately. Separately, a provider can already have paid while every reply is unreadable. Repeated failures alone say nothing about whether credits can be released.

**Decision.** Keep immediate oldest-first delivery as the default for stepping through a single uncertain transfer or demonstrating blocking. Choose scheduled delivery when independent transfers should progress despite a failing predecessor. Persist the policy and a manually advanced clock. Select the earliest due transfer, breaking ties by insertion order. Record the claim and a fallback in one transaction before calling the provider. Failures at ticks 0 and 1 delay retries to 1 and 3. A third failure stops automatic retries for that transfer. The worker can still deliver other eligible rows.

**Consequence.** Immediate delivery has no wait or review limit, so repeated dispatches can overload the provider and starve later work. Scheduling adds durable state, migration, clock ownership and a review workload. Pausing the clock stalls deferred work. A crash before sending still costs one attempt. Advancing time during a slow call can permit overlapping deliveries. A late error cannot change a newer claim or undo settlement. Neither policy gives a wall-clock deadline.

**Operations.** Monitor the age, reason and reserved amount of deferred and review rows. Look up the key first. A matching explicit decision settles the grant and closes the row together. A failed lookup keeps the reservation. Once service recovers and repeat delivery is safe, resume the same key with a fresh cycle of three attempts. Lifetime attempts remain visible. Ignored review rows can hold credits indefinitely.

**Revisit when** introducing a background clock, larger queues or a provider with limited key retention. Define who handles overdue reviews and how long a retry can safely wait. Beyond the provider's retention window, verify the original transfer against independent payment history before retrying. A fresh key could pay a second time.

[Run both policies](../labs.md#7--let-a-healthy-transfer-through) · [Inspect the failure windows](../architecture.md#recovery-table)
