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
