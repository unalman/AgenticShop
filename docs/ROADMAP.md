# Roadmap

Each phase adds one capability, and only once the previous phase has created the problem that
justifies it. The ordering is the point: **retrying without idempotency keys double-reserves
stock; an outbox without a broker to publish to is dead weight; CQRS without read pressure is
ceremony.**

`README.md` carries a short version of this list. This file is authoritative for the phases.
Constraints on what may *not* be added early are in `AGENTS.md` §8; the reasoning behind each
deferral is in `DECISIONS.md`. Decisions taken while building a service live in that service's
`docs/DECISIONS.md`, not here — this file records only which phase owns each open problem.

---

## Phase 0 — Foundation *(complete)*

Three independently deployed hosts, synchronous HTTP between them, one database per service with
its own migrations and its own least-privilege PostgreSQL role, Testcontainers-backed integration
tests, PostgreSQL in compose.

**Catalog — done.** The reference implementation: `Product` domain, EF configuration, two
migrations, five endpoints, validation filter, exception handler, correlation id, soft delete,
paging, `xmin` concurrency. 138 tests.

**Stock — done.** The second service and the proof that the conventions transfer rather than merely
copy: `StockItem` + `StockReservation` domains, one migration, seven endpoints plus `/health`, the
reservation lifecycle (`Pending → Confirmed | Released`, both terminal), `xmin` on both entities,
`CHECK` constraints, a `RESTRICT` foreign key, natural reserve idempotency via
`UNIQUE(order_id, stock_item_id)`, and parallel overselling tests. 138 tests.

**Ordering — done.** The orchestrator, and the first service to make an outbound call: two typed
`HttpClient`s behind consumer-owned interfaces, outbound correlation-id propagation, the first real
nested request DTO, order-line snapshotting, and compensation across services. One migration, two
endpoints plus `/health`, four order statuses, `xmin` on both entities, `CHECK` constraints, a
`CASCADE` foreign key and a unique index enforcing one line per product. 150 tests.

Together **426 tests passing at the close of Phase 0**, build clean under `TreatWarningsAsErrors`,
database isolation verified 22/22, and all three integration suites proven isolated by running with
the compose database stopped.

Each service's deliberate divergences from Catalog are tabulated in its own
`docs/ARCHITECTURE.md` — Stock §8, Ordering §10. Those tables are the record of what transferred
and what did not; do not restate them here.

### What Phase 0 settled, and who owns it now

| Settled | Decision | Owner of the detail | Next phase to touch it |
|---|---|---|---|
| A reserve that fails after earlier lines were held → release everything, fail the order, **no server-side retry** | fail fast | `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O16** | Phase 1, once idempotency keys make a retry safe |
| A confirm that fails part-way → terminal `PartiallyConfirmed`, 502, classified by a reconciliation read | reconcile, never undo a confirm | `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O14**, design in that service's `ARCHITECTURE.md` §5 | **nothing** — the confirm phase was deleted with the synchronous path, so no order reaches this state from the event path and there is nothing left to resolve (Ordering **O22**) |
| Filter, exception handler and correlation middleware are copied per service | ~~third copy now, extract later~~ **extracted** | `DECISIONS.md` → "Shared infrastructure library" | **done**, first Phase 1 item |
| Order lines snapshot `ProductName` and `UnitPrice` | standing project invariant | `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O5** | never — it is what keeps order history immutable |
| `OrderNumber` is derived, not sequenced | no allocation, no sequence to reset | `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O4** | never, unless a sequence is genuinely needed |

The three-host path was also driven by hand, because no automated test can: `http/ordering.http`
provisions a product in Catalog, stock in Stock, then places an order through Ordering and reads both
databases back. That run is what proved outbound correlation-id propagation end to end — the evidence
is recorded in `src/AgenticShop.Ordering/docs/ARCHITECTURE.md` §6.

---

## Phase 1 — Reliability and observability *(complete)*

Now that a network hop exists, make its failure modes survivable and visible.

- ~~**Extract the shared infrastructure library.**~~ **Done.** `src/AgenticShop.Shared/` holds
  `DataAnnotationValidationFilter`, `CorrelationIdMiddleware`, `IRequestContract` and the
  `ProblemDetailsExceptionHandler` base class; the three services now derive from it rather than
  copy it. Ordering's two divergences were reconciled into the shared surface rather than forked:
  the `orderId` extension became data on `ExceptionClassification`, and the 502 arm stayed in
  Ordering because "a dependency failed" is only expressible where a dependency exists. The
  per-service structural guards and the test harness were **not** shared, and two of those guards
  had to be re-anchored because they had been discovering DTOs through the now-shared marker
  interface. `DECISIONS.md` → "Shared infrastructure library".
- ~~**Idempotency keys** on `POST /orders`.~~ **Done.** A required `Idempotency-Key` header, a claim
  row committed before the first side effect, and a completion written in the same transaction as the
  order. This closes the largest residual the repository had and is what makes the retry work below
  safe — which is why it precedes resilience rather than following it.
  `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O17**.
- ~~Retry, circuit-breaker and timeout policies on the typed clients.~~ **Done.**
  `Microsoft.Extensions.Http.Resilience` on both of Ordering's clients, with retry enabled **per
  request** rather than per client. `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O18**.

  This item expected reserve to need nothing, on the reasoning that Stock's reserve is already
  idempotent through `UNIQUE(order_id, stock_item_id)` (Stock decision D2) and that confirm's
  strictness is handled semantically by Ordering treating "already confirmed" as success (O9, O10).
  The confirm half held. **The reserve half was wrong, and it is worth recording why:** D2 makes the
  *server* idempotent, but it reports the duplicate as a 409, and Ordering's client reads a reserve
  409 as "this line cannot be held". So a retry after a first attempt that committed but whose 201 was
  lost would strand that hold and report the order out of stock. Reserve was therefore exempt from
  retry when this closed; the reads and the settles were not, because a 409 from either is resolved by
  the reconciliation read rather than interpreted.

  **That exemption no longer exists, and it was deleted rather than merely overtaken.** It existed for
  the synchronous reserve call, and Phase 2b deleted the call; the marker that expressed it —
  `DownstreamResilience.NotRetryable` and the predicate that read it — went with it, in the same change.
  Ordering now has one typed client, to Catalog, and the pipeline retries every transient failure.
  The reasoning still binds any future outbound write: retrying a non-idempotent call is how a hold
  gets stranded and then reported as out-of-stock, so the exemption must be re-earned, not inherited.
  `AGENTS.md` §8 · `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O18**.

  Note also what this did **not** fix: the contention measurement below — *historical, and now doubly
  so.* Stock's `xmin`-conflict 409 was a normal 4xx and was not retried, so retry at the HTTP layer
  left it untouched. That HTTP layer is gone with the reserve call: there is no Ordering→Stock request
  left to retry. The conflict itself moved into the consumer, which nacks with requeue on the first
  `DbUpdateConcurrencyException` and drops it on a redelivery — one bounded retry, where the endpoint
  had none. Stock `docs/KNOWN-ISSUES.md` → "One bounded retry on `xmin` conflict, in the consumer."
- ~~Serilog structured logging.~~ **Done in all three services.** Catalog went first as the
  reference implementation and the rest followed the same day; the helper now lives in
  `AgenticShop.Shared`. `docs/DECISIONS.md` → "Serilog, adopted in Catalog first". Both
  observability items that waited on it are closed, and the `Database.Command` one turned out to have
  been **diagnosed wrongly**: the plan was a filter that inspected the exception, and EF Core attaches
  no exception to that event, so no filter could ever have worked. The category is silenced by level
  instead, extending the decision already taken for `Microsoft.EntityFrameworkCore.Update`.
- ~~**OpenTelemetry** distributed tracing across the three hosts.~~ **Done**, in all three at once —
  it could not be staged per service the way Serilog was, because the correlation id lives in shared
  middleware and ASP.NET Core populates `Activity.Current` whether or not tracing is registered. The
  warning above was heeded: the correlation id **is** `Activity.Current.TraceId`, so there is one
  concept rather than two. `docs/DECISIONS.md` → "OpenTelemetry, and the correlation id became the
  trace id". Verified end to end with a caller-supplied `traceparent`: one trace id across all three
  services' logs, and Catalog's server span parented to Ordering's client span. The cost is a
  **removed public contract** — inbound `X-Correlation-Id` is no longer adopted, so a hand-run smoke
  request can no longer choose a greppable id and reads it off the response instead.
- ~~Dependency-aware health checks.~~ **Done.** All three services now check their own database —
  `/health` previously registered no checks at all and reported Healthy with PostgreSQL down. Ordering
  additionally maps `/health/ready`, which probes Catalog and Stock; `/health` deliberately does not,
  because a liveness endpoint that depends on another service turns one outage into two. Measured:
  with Catalog stopped, Ordering's `/health` answered 200 in 7 ms while `/health/ready` answered 503
  naming Catalog. `docs/ARCHITECTURE.md` §4.10.
- ~~Dockerfiles for all three services plus a `full` compose profile.~~ **Done.** One shared
  `docker/Dockerfile.service`, parameterised by project name and built against the repository root,
  behind an opt-in profile so the default `docker compose up -d` still starts PostgreSQL alone and
  the host inner loop keeps working. *(Phase 2 added RabbitMQ to the default profile, so it now
  starts PostgreSQL **and** the broker; the reasoning here is about the three APIs and is unchanged.)*
  Verified with all four containers healthy, an end-to-end
  placement driven across them, and one trace id in all three logs.
  `docs/DECISIONS.md` → "One Dockerfile for three services". Bringing the services up on the host's
  own ports also exposed a latent test-isolation defect — the readiness probe froze its target URL at
  registration, so it dialled `localhost:5081` instead of the factory's unresolvable override — now
  fixed and pinned by a guard.
- ~~CI: build, test, and `dotnet ef migrations has-pending-model-changes` as a drift gate.~~
  **Done.** One GitHub Actions workflow, one job, Release configuration: build, all 517 tests, then the
  drift gate per service. `docs/DECISIONS.md` → "CI as a drift gate, not a deployment pipeline". The
  gate earns its step for a measured reason rather than a tidy one: adding an unmapped property to
  `Product` failed **35 of Catalog's 40 integration tests**, but through EF's `PendingModelChangesWarning`
  thrown inside `MigrateAsync()` — which §4.4 confines to Development. On the production path nothing
  runs migrations at startup, so that warning never fires and the same drift surfaces much later as a
  `42703` on the first query selecting the column. The gate is what covers that path.

The extraction came first on purpose: Serilog and OpenTelemetry both touch the logging arms, so
wiring them before consolidating would have meant writing the same change three times.

Also resolves, or forces a decision on, the three observability items in `KNOWN-ISSUES.md`:
the `Database.Command` Error entry for handled 409s, the fact that validation rejections are
invisible, and the verbose `DbUpdateConcurrencyException` log line that dominated Stock's output
under contention. **All three are now resolved** — the third by the shared-handler fix the extraction
made cheap, the first two by the Serilog migration that followed it in all three services.

What the migration did *not* do is add per-field detail to a validation rejection: the request log
says that a request was rejected and where, not which field failed. That is deliberate, and recorded
as an accepted residual rather than left implicit.

**Contention was the phase's stated driver, and the phase did not dissolve it.** Stock measured a
40-way burst holding only 4 of 10 units because there is no server-side retry on `xmin` conflict
(decision D9) — the measurement and the log are in `src/AgenticShop.Stock/docs/ARCHITECTURE.md` §7.
This paragraph originally claimed that retry policies plus idempotency keys were "what turn that 409
into a transparent retry". **That was wrong, and the retry item above already said so:** Stock's
conflict 409 is a normal 4xx and is not retried, so the burst still holds 4 of 10. The item is handed
to Phase 2, where a single-consumer queue serialises reservations and the contention disappears
rather than being retried away.

Idempotency keys were still worth doing first — they closed the largest residual the repository had —
just not for that reason. Note also that Phase 2 largely dissolves the contention problem rather than
solving it, so if Phase 2 arrives quickly the retry work here is worth less than it looks.

### What closed the phase

Every item above is done, and the one open `KNOWN-ISSUES.md` item this phase owned is resolved.

**The "single 5xx observed once under three-container load" was real, reproducible on demand, and
misdiagnosed.** It was not a PostgreSQL deadlock. `SettleAsync` read the reservation and its stock
item in two statements; under READ COMMITTED each takes its own snapshot, so a winner committing
between them left the loser with a stale `Pending` reservation beside a fresh `Reserved = 0`. The
state machine passed on the stale half, the counter guard threw `InvalidOperationException` on the
fresh half, and because that happens *before* `SaveChangesAsync` the `xmin` token never ran — an
ordinary conflict reported to the caller as a 500. Measured at **7 in 10,000 parallel confirms and
6 in 10,000 parallel releases**, with the counters correct in every iteration, so it was a reporting
defect and never a safety one. Fixed with one LEFT JOIN, re-measured at **0 × 500 across 45,000
requests**, and guarded by a statement count rather than a burst, because 7 in 10,000 cannot be raced
reliably. Stock decision **D15**; full account in `docs/KNOWN-ISSUES.md`.

Two of the three claims on file were wrong in ways worth carrying into Phase 2. It needed no
three-container load to reproduce — one container was enough. And "five subsequent full-solution runs
were clean" was never evidence of absence: at that rate a single ten-request test sees it roughly once
in a hundred runs, so five clean runs is the *expected* result.

Verified at closure: `dotnet build` clean under `TreatWarningsAsErrors`; **519 tests passing**
(Shared 45 unit · Catalog 68 unit + 40 integration · Stock 82 unit + 64 integration · Ordering
142 unit + 78 integration); database isolation **22/22**.

---

## Phase 2 — Asynchronous messaging *(complete)*

- ~~RabbitMQ in compose.~~ **Done (2026-10-23).** `rabbitmq:4-alpine` in the **default** profile
  rather than behind `full`: a broker has no host-process equivalent and no port to collide with, so
  hiding it would leave `dotnet watch` — the loop this phase is developed in — with nothing to
  publish to. AMQP only on `127.0.0.1:5672`, no management plugin, a named volume so durable queues
  survive a recreate, and a `rabbitmq-diagnostics ping` probe because the alpine image ships no
  `curl`. Nothing published to it when this landed; the outbox was the next increment, and both
  publishers and both consumers now use it.
  `docs/DECISIONS.md` → "RabbitMQ, in compose's default profile".

  It surfaced two things worth carrying forward. The compose credential guard filtered on the
  literal word `PASSWORD`, which RabbitMQ's canonical `RABBITMQ_DEFAULT_PASS` does not contain — a
  literal broker password would have passed all three services' tests, and the classifier now matches
  an assignment *shape* with a regression test pinning it. And the broker user arrives with the
  `administrator` tag, because the image's env-var bootstrap cannot create a scoped one; accepted for
  a loopback-bound throwaway container and recorded as a divergence to revisit the moment it is
  reachable off-machine.
- ~~Replace synchronous reservation with events: `OrderPlaced` → Stock consumes → `StockCommitted` /
  `StockReservationRejected`.~~ **Done (2026-10-23).** The synchronous reserve and confirm are gone
  from Ordering's placement path, both consumers are registered in their services' `Program.cs`, and
  `POST /orders` answers **202** with a `Pending` order that the outcome consumer settles. Stock takes
  every line of an order or none of them and answers with a single outcome, which is why the
  transition is binary and O14's confirm-phase policy has no equivalent on this path — there is no
  partial outcome to classify. `mandatory` is `true` on both publishers now that queues are bound.
  Verified end to end through the compose stack: 202 → `Pending`, then `Confirmed` on a poll,
  `quantity_on_hand` 10 → 7 with `reserved` back to 0, one inbox row and one drained outbox row on
  each side. `src/AgenticShop.Stock/docs/DECISIONS.md` → **D16**,
  `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O20**.

  **The cleanup this deferred is done (2026-10-23).** Stock's HTTP reservation endpoints and
  Ordering's `IStockClient` are deleted along with the code only they exercised — Ordering's
  `StockReservationSnapshot`, the two exceptions nothing threw (`StockUnavailableException`,
  `OrderPlacementIncompleteException`) and their handler arms, the `DownstreamResilience.NotRetryable`
  marker, the `Services:Stock:BaseUrl` key, and Stock's `ReserveStockRequest` / `ReservationResponse`
  contracts. 40 tests went with them (34 Stock integration, 6 Ordering unit) and one replaced them, so
  the suite is 494 rather than 533. The contention measurement in Stock's `ARCHITECTURE.md` §7 is
  marked historical.

  The one replacement is worth naming, because §6 requires a parallel test for anything with a
  mutable counter and the eight deleted ones no longer had a subject: they raced the HTTP reserve
  endpoint against itself, and the consumer that replaced it holds serially (`prefetchCount: 1`,
  `consumerDispatchConcurrency: 1`), so it cannot race itself. `ConsumerStockContentionTests` races
  the consumer against `PUT /api/v1/stock/{productId}` instead — the only cross-writer contention
  left on `stock_items`. It asserts inequalities rather than counts, because a message that loses
  the `xmin` race twice is dropped without an inbox row, so how many orders commit is the
  scheduler's business: no 5xx, `reserved` never leaks, the counter agrees with the reservation
  rows, and nothing is oversold.
- ~~**Outbox pattern.**~~ **Done on the producer side (2026-10-23).** An `outbox_messages` table, an
  `OutboxPublisher` hosted service and an `OrderPlaced` contract — carrying the stable message id
  this bullet called cheap to decide now and expensive to retrofit. The row joins the order's own
  `SaveChangesAsync`, so the two commit together or not at all. Both consumers arrived in the two
  increments after this one — Stock's `OrderPlacedConsumer` and Ordering's `StockOutcomeConsumer`, each
  registered in its own `Program.cs` — and the synchronous reserve/confirm path was deleted with them,
  so `POST /orders` answers 202 with a `Pending` order that the outcome consumer settles. See the
  completed inbox bullet below, which is the same work seen from the consumer side.
  `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O19**.
  **Correction to what this bullet used to claim:** the design was *nearly* outbox-ready, but
  placement is not a single `SaveChangesAsync`. Ordering runs two — the idempotency claim in
  `ClaimAsync`, before any reservation happens, and the order + lines + key completion in
  `WriteAsync`. An outbox row is atomic with the order only in the second, which is where it went;
  the claim transaction holds no order row to be atomic with. Both saves are cited by method name
  rather than line number now, because implementing this bullet moved them
- ~~**Inbox** for consumer-side deduplication.~~ **Done (2026-10-23).** Both consumers write an
  `InboxMessage` row in the *same* `SaveChangesAsync` as the state change it records, which is what makes
  "processed" and "answered" one fact instead of two writes that can disagree. Stock's
  `OrderPlacedConsumer.ReserveAsync` writes it with the reservations, the counter mutations and the
  outcome outbox row; Ordering's `StockOutcomeConsumer` writes it with the `Pending → Confirmed` or
  `Pending → Failed` transition. Both catch the primary-key violation on
  `InboxMessageConfiguration.PrimaryKeyName` and read it as a duplicate delivery, so the dedup is decided
  by the database rather than by a prior read. Stock's inbox is load-bearing for correctness; Ordering's
  distinguishes a duplicate delivery from a settlement the domain had already refused.
  `src/AgenticShop.Stock/docs/DECISIONS.md` → **D16** · `src/AgenticShop.Ordering/docs/DECISIONS.md` →
  **O20**. Prerequisite, settled before either consumer was written and the reason this was not left to
  the increment that needed it: the Phase 2 event contracts must carry a stable message id from the start
  — cheap to decide then, expensive to retrofit
- ~~Saga / process manager in Ordering owning the order lifecycle and compensation — including
  driving Phase 0's terminal `PartiallyConfirmed` orders to a resolved state.~~ **Removed from the plan
  (2026-12-02), not deferred to a later phase.** All three jobs it was written for lost their subject
  when the confirm phase was deleted. *Owning the lifecycle*: placement writes `Pending` and the
  outcome consumer settles it — one step, not several, because Stock takes every line or none and
  answers with a single outcome. *Compensation*: there is no partial hold to undo;
  `StockItem.ReleaseReservation` is kept but unreachable from this path. *Driving `PartiallyConfirmed`
  to a resolved state*: that status is unreachable from the event path, and it is terminal by design
  because a `Confirmed` reservation cannot be released (Stock **D3**, Ordering **O10**). What looked
  like the one remaining job — an order accepted and never settled — needs a timeout, which is Phase
  3's worker, not an orchestrator.
  Its prerequisites all landed: the outbox table, `UpdatedAtUtc`, and a live `xmin` on `Order`. The
  thing they were prerequisites *for* evaporated, which is the opposite of how a deferred item usually
  behaves. **Re-earning a saga needs a second step**, and payment is the obvious one — declined, and
  not on this roadmap. Ordering **O22**.
  The status-migration correction this bullet used to carry is kept because it was right and is still
  the reason no migration was ever needed: `Pending` was already an `OrderStatus` member, already
  listed in `ck_orders_status_known`, already emitted verbatim by the initial migration, and already
  what `Order.Create` sets. Phase 0 wrote the vocabulary and simply never persisted it;
  `ContractSchemaAlignmentTests` keeps enum and CHECK in step.
- ~~Dead-letter queues~~, retry policies, at-least-once semantics. **Dead-letter queues done
  (2026-12-02).** Both consumers nack with `requeue: false` on every path that cannot process a delivery,
  into `stock.order-placed.dlq` and `ordering.stock-outcomes.dlq`, reached through the default exchange
  with an explicit dead-letter routing key. Stock **D17** · Ordering **O21**. Nothing is discarded
  silently any more, and a conservation assertion in each suite pins that every published message ends
  as an inbox row or a dead-letter entry. **Still open at closure, and deliberately not bundled:** retry
  policies needed scheduling machinery this repository did not have, and nothing replayed or pruned
  either queue. Phase 3's first increments built bounded replay workers for both queues (Stock **D18**,
  Ordering **O23**); neither queue is pruned.
- ~~Closes the dual-write orphan residual: a process death mid-confirm currently leaves Stock holding
  reservations for an order row that was never written.~~ **Closed (2026-10-23).** Closed, not mitigated.
  The order row is now written *first*, as `Pending`, in the same transaction as the `OrderPlaced` outbox
  row, so a crash after that commit leaves an order that can still be fulfilled rather than stock held
  against an order id that exists in neither database. The mid-confirm window is gone because the confirm
  phase is gone: Ordering no longer calls Stock, and the consumer reserves and confirms in one
  transaction. `KNOWN-ISSUES.md` → "Cross-service consistency".
  **This does not mean everything is consistent now.** The exposure was replaced by a different and
  milder one — an order accepted and never settled — which is listed under "Messaging" in the same file.
  What changed is that the surviving row records exactly what is wrong, where the old shape lost a row
  entirely and needed a cross-database query to notice.

### What closed the phase

Every item above is done, or removed with its reason recorded. Two changed shape while the phase was
being built, and both are worth carrying forward.

**The synchronous path was deleted rather than left beside the events.** The consumers were built and
tested first, while `POST /orders` still reserved synchronously; one commit then registered them and
deleted the HTTP path. That ordering was deliberate — two live reservation paths would double-hold
every order — and it is why the dead-code cleanup that followed was its own commit rather than part of
the behavioural change.

**The saga was planned for a design that no longer exists.** See its bullet above. The lesson is not
"we skipped a pattern": a prerequisite list can be fully satisfied while the thing it was a
prerequisite for disappears. The outbox, `UpdatedAtUtc` and a live `xmin` all landed, and the
multi-step orchestration they were meant to serve had already been reduced to one step by Stock
becoming all-or-nothing.

**What the phase leaves open, deliberately, and where it went:**

- *An order accepted and never settled.* The dual-write orphan is closed, but this milder exposure
  replaced it. A dead-lettered delivery is now preserved rather than discarded, so the evidence
  survives. Both dead-letter queues are now replayed by bounded workers (**D18**, **O23**), and an
  outcome lost in transit with no dead-lettered evidence anywhere is re-offered by the order-timeout
  worker (**O24**). After its bound an unanswerable order waits for an operator.
- *Retry policies, and pruning either dead-letter queue.* The replay loop (**D18**) brought the first
  scheduling machinery; a retention policy and consumer retry are still unbuilt. Phase 3.
- *The double-loss and generic-fault dead-letter paths are not deterministically tested.* They need a
  seam in the consumer. Recorded in `KNOWN-ISSUES.md` rather than papered over with a flaky race.
- *Consumer-owned contract drift.* Stock and Ordering hold independent assertions on one wire format;
  the two-sided contract tests (2026-12-02) now force them to agree — a rename fails the side that
  moved. Closed in Phase 3 (`DECISIONS.md` → "Consumer-driven contract tests without a pact broker").

Verified at closure: `dotnet build` clean under `TreatWarningsAsErrors`; **505 tests passing**
(Shared 45 unit · Catalog 68 unit + 44 integration · Stock 82 unit + 49 integration · Ordering
136 unit + 81 integration); database isolation **22/22**; harness isolation re-proved by running the
whole suite with `docker compose stop db`, all 505 green.

---

## Phase 3 — Data and scale

- ~~Dead-letter replay worker~~ **done in both services (2026-12-02, Stock D18 · Ordering O23)** —
  the repository's first scheduling machinery: bounded attempts, a minimum age, rotation instead of
  discard, and a worker-owned `x-replay-count` header because the broker's `x-death.count` was measured
  not to increment across a replay. Pruning either queue is still open
- ~~Reservation-expiry background worker~~ **done as the order-timeout worker (2026-12-02, Ordering
  O24, on Stock D19)** — the `ExpiresAtUtc` concept was deliberately skipped in Phase 0, and its job
  changed when the confirm phase was deleted: there is no compensation release left to fail, so what it
  is for now is the residual the replay workers cannot reach — an order accepted and never settled with
  no dead-lettered evidence anywhere. It re-offers such an order under a new message id after an
  age-multiple threshold, bounded; Stock's D19 catch arm republishes the committed answer without taking
  stock twice. The replay loops arrived first deliberately: they recover the two principal stranding
  causes without touching Stock's reserve path
- *Deferred — doable later when earned:* read models / projections (CQRS on the read side only) —
  introduced when a real query needs it. No read pressure exists at MVP size, so building it now is
  ceremony; the condition that earns it is a query the current shape cannot serve
- ~~Consumer-driven contract tests~~ **done as two-sided independent assertions (2026-12-02)** — the
  messaging contracts in both directions and the HTTP product read (Catalog `ProductResponseContractTests`
  ↔ Ordering `CatalogProductContractTests`), so services can evolve independently and a rename fails the
  side that moved. A Pact broker was deliberately not adopted: the property was wanted, not the machinery
  (`docs/DECISIONS.md` → "Consumer-driven contract tests without a pact broker")
- *Deferred — doable later when earned:* keyset paging — if any table has grown enough to care. None
  has at MVP size
- *Deferred — doable later when earned:* DLQ retention / pruning — an exhausted delivery rotates forever
  (D18, O23), so either queue grows without bound. A preservation-compatible retention policy is the
  remaining residual; low urgency at MVP size, and D17's rejection of a blunt TTL/max-length still binds

**Phase 3's earned items are done** (replay, timeout, contract tests). The remainder above is deferred
until the problem is felt, not cut — each names the condition that earns it. The MVP target takes
priority: Phase 4 (Kubernetes) is next.

---

## Phase 4 — Platform

**Started 2026-12-02 with Kubernetes — the MVP target.** Raw manifests to a local kind cluster first;
**Helm done (2026-12-18, Kustomize deliberately not adopted)**; **a real ingress done (2026-12-18)**;
**the YARP gateway done (2026-12-19)**; **gateway rate limiting done (2026-12-22)**; mTLS,
load/chaos and TLS-behind-a-domain follow.

- Kubernetes: **kind leg complete, AWS leg verified; Helm done (2026-12-18)** — the platform
  (PostgreSQL — one instance, three databases, per-service non-superuser roles — RabbitMQ, namespaces,
  secrets) is raw kubectl manifests; the app release is a Helm chart (`deploy/helm/agenticshop`) with
  kind and AWS values: three Deployments/Services and the migration Jobs as pre-install/upgrade/rollback
  hooks (the services run Production; §4.4 confines `MigrateAsync` to Development, so the schema is
  applied explicitly via EF migration bundles). NodePort access on kind, ClusterIP on EKS, deployed
  from the images CI publishes. Deploy, smoke and a rollback proof verified on kind; the EKS leg ran
  the same chart, verified live 2026-12-18. Kustomize deliberately not adopted
  (`DECISIONS.md` → "Helm for the app release")
- Ingress: **done 2026-12-18** — one `Ingress` in the chart
  (`DECISIONS.md` → "A real ingress: nginx on kind, an internet-facing ALB on EKS"). kind routed
  `catalog.localhost` / `stock.localhost` / `ordering.localhost` through ingress-nginx on host port 80
  (NodePorts 5081-5083 stay as the side door); EKS routed the three `/api/v1/...` prefixes through one
  internet-facing ALB from the AWS Load Balancer Controller, whose Pod Identity role is Terraform's and
  whose installation is a deploy-script step. `/health` stays cluster-internal. **TLS is deferred until
  a domain exists**, so both listeners are HTTP. Both legs verified live 2026-12-18: on EKS the deploy
  ran all seven steps, the 200/401 pair held over the internet and a full authenticated smoke went
  through the ALB, then the platform was destroyed again. **The gateway task (below) collapsed both
  legs' rules into one** — `/api/v1` → gateway
- Gateway: **done 2026-12-19** — `AgenticShop.Gateway` (YARP), the application-tier single entry
  point (`DECISIONS.md` → "A YARP gateway: pass-through, one ingress rule, no-dependency health").
  One ingress rule on each leg — `agenticshop.localhost/api/v1` through nginx on kind, host-less
  `/api/v1` through the ALB on EKS — and the gateway splits the three prefixes from its own config,
  identical in every environment. Auth is **pass-through**: the services keep validating every
  token, so the side doors enforce the same policy; east-west (Ordering → Catalog) never passes
  through it. `/health` is unreachable from outside on both legs now.
- Rate limiting at the front door: **done 2026-12-22** — one fixed window per **resolved** client IP
  (100/min, then 429 + `Retry-After`), health exempt, side doors deliberately unlimited
  (`DECISIONS.md` → "Rate limiting at the gateway: per-IP fixed window, explicit XFF trust").
  Caching stays deferred until a need is measured
- AWS: **step 1 applied (2026-12-15)** — Terraform in `deploy/aws/` for a monthly budget alert and the
  ECR repositories. **Step 2 applied (2026-12-17)** — VPC, RDS and EKS in `deploy/aws/platform/`, with
  its own state so it can be destroyed between sessions, and the services in `deploy/eks/`; an order
  settled end to end there. **Since the ingress task the three APIs are reachable from the internet**
  over the ALB — every route answers 401 without a Cognito token, and Catalog reads are public by
  design; that exposure is the decision recorded above, not an oversight
- CloudWatch logging: **applied 2026-12-17** — JSON logs outside Development
  (`ServiceLogging.WriteToServiceConsole`), a Fluent Bit DaemonSet (`deploy/eks/logging.yaml`), and
  Terraform for the log group, Pod Identity role, error metric filter, SNS alarms and a dashboard
  (`deploy/aws/platform/logging.tf`). On AWS, every pod's lines arrived and one
  order was followed across Catalog and Ordering by its correlation id. Not exercised: an alarm firing
  and its email. See `DECISIONS.md` → "Fluent Bit
  alone, and JSON outside Development"
- Authentication and order ownership (Task 2): **applied 2026-12-17** — Cognito
  (`deploy/aws/cognito.tf`), JWT bearer configured once in `AgenticShop.Shared/Authentication`,
  deny-by-default with an admin group; Catalog reads public / writes admin, Stock entirely admin,
  Ordering placement any signed-in user with the order owned by the token's `sub` (another
  customer's order → 404). Idempotency key per-customer: PK `(customer_id, key)`, migration
  `AddCustomerOwnership`. Local/kind/tests use a symmetric HS256 `local_only_` key; scripts and
  smokes mint or fetch tokens. Verified locally (642 tests) and on EKS, where the
  smoke test placed an order with a real Cognito token. See `DECISIONS.md` → "Authentication: Cognito, JWT bearer in Shared, and the
  customer on the order", Ordering **O25**
- GitHub Actions publishes the images (Task 3): **applied 2026-12-18, verified end to end** — a
  `publish` job in `ci.yml` (`needs: verify`, push to `main` only) assumes an IAM role over GitHub
  OIDC (`deploy/aws/github.tf`) and pushes the images to ECR — six repositories, seven since the
  gateway task — tagged with the first 7 characters
  of the commit; re-runs skip existing tags. `deploy/eks/deploy.ps1` lost its default tag. The owner
  applied the role and set `AWS_PUBLISH_ROLE_ARN`; two consecutive `main` runs (`b3d5104`, `87e692e`)
  logged in over OIDC and published all six images, and `b3d5104` was deployed to the recreated
  platform, where the smoke settled an order with a real Cognito token. CI still deploys nothing. See
  `DECISIONS.md` → "CI publishes the images to ECR over OIDC"
- YARP API gateway as the single entry point: **done 2026-12-19** — the Gateway bullet above. Its
  first feature followed: **rate limiting done 2026-12-22** (per-client-IP fixed window at the
  door, 429 + Retry-After; `DECISIONS.md` → "Rate limiting at the gateway"). Caching stays
  deferred until a need is measured
- Service discovery and mTLS — deferred
- k6 load testing; failure and chaos injection — deferred

Note that Phase 4 is also where the Phase 0 trade-offs dissolve: one PostgreSQL container
becomes three, `container_name` and the fixed host ports stop mattering, and `AllowedHosts` gets
a real value.

---

## Phase 5 — Optional depth

Not committed to. Event sourcing on Ordering, multi-tenancy, progressive delivery.

Also: **bump to `net11.0` — done 2026-12-02.** The condition this waited on was met (.NET 11 GA, SDK
11.0.100 installed, `global.json` already pinned it) and all ten packages on the 10.0.x line had 11.x
releases, including the two that usually lag (`Npgsql.EntityFrameworkCore.PostgreSQL` and
`EFCore.NamingConventions`, both 11.0.0). The edit was what it predicted — `Directory.Build.props`, ten
`PackageVersion` lines, `dotnet-tools.json`, two Dockerfile ARGs; CI needed nothing because it reads
`global.json` rather than a hardcoded version. **Measured outcome:** `dotnet build` → 0 warnings, 0 errors
under `TreatWarningsAsErrors`; `dotnet ef migrations has-pending-model-changes --configuration Release`
→ "No changes have been made to the model since the last migration" for **all three** services, so the
drift gate passed and **no migration regeneration was needed — this was not a schema change**; the full
suite → 505 passing, 0 failed, every project reporting `(net11.0)` (Shared 45 unit · Catalog 68 unit + 44
integration · Stock 82 unit + 49 integration · Ordering 136 unit + 81 integration). Neither risk named
below materialised. See `DECISIONS.md` → "Target `net11.0`".
