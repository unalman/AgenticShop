# Decisions — Stock Service

Why Stock is built the way it is. Global decisions — platform, topology, boundaries, the shared
error contract, validation, testing strategy, security — live in `../../../docs/DECISIONS.md`
and are not repeated here.

D1–D14 were approved before implementation; the numbering matches that approval. The final
section records three decisions taken during implementation. Design detail lives in
`ARCHITECTURE.md` alongside this file.

## D1 · `Reserved` is a stored column, not derived from reservations

**Alternative rejected:** `SUM(quantity)` over pending reservations.

**Why stored.** It keeps the availability check and the mutation a single-row operation guarded by
one `xmin` token. Deriving it would need an aggregate read plus a write in one transaction, and
`StockItem`'s token would no longer cover reservation changes. The reservation table is the audit
trail; `Reserved` is the counter that makes the check atomic. Both are written by the same
`SaveChangesAsync`, which preserves the outbox-readiness Phase 2 depends on.

## D2 · `UNIQUE(order_id, stock_item_id)`

Gives reserve natural idempotency, exactly as Catalog's unique SKU does — a retry conflicts
instead of double-holding. Because `stock_items.product_id` is itself unique, `stock_item_id` is
1:1 with `product_id`, so this enforces one reservation per product per order **without
denormalising `ProductId` onto the reservation**.

**Consequence accepted:** Ordering must combine duplicate product lines in an order.

## D3 · Transitions are strict, not idempotent

Confirming an already-settled reservation throws rather than returning success.

**Why.** A silent no-op would hide a double-settle from the caller.

**Known cost.** A retry after a successful confirm gets a 409. Phase 2's at-least-once delivery
requires idempotency, which is what Phase 1's idempotency keys and the Inbox exist for. Until then
**Ordering must treat "409 because already confirmed" as success.**

**Second consequence, found while planning Ordering.** Strictness plus a terminal `Confirmed` means
there is no compensating action for a confirm that already succeeded. `release` on a `Confirmed`
reservation throws — and even if it did not, it would return `Reserved` without returning
`QuantityOnHand`, leaving the counters describing stock that has already left. An order whose
confirms fail part-way therefore cannot be rolled back, only recorded. What Ordering records is its
decision: `../../AgenticShop.Ordering/docs/DECISIONS.md` → **O14**.

**Revisit:** Phase 1/2, alongside idempotency keys.

## D4 · Stock does not call Catalog — it is a leaf service

Only Ordering orchestrates. If Stock also called Catalog it would add a hop, a Stock→Catalog
coupling and a trace path that nothing in Phase 0 needs.

**Consequence accepted:** Stock cannot tell you whether a product exists, so stock can be
provisioned for a nonexistent `ProductId`. Tolerable because the only caller in the real flow is
Ordering, which validates first. Enforced by `LeafServiceBoundaryTests`.

## D5 · `CHECK` constraints on `stock_items` — **with a reversal**

The constraints were approved as defence-in-depth, and the plan said to map SQLSTATE `23514` to a
client error so a violation would not surface as a 500.

**The mapping was reversed during implementation.** Every CHECK restates an invariant `StockItem`
already guards, and `xmin` closes the concurrent path, so a violation can only mean *our* code has
a bug. Reporting it as 4xx would hide our defect inside the caller's error budget. The invariant
runs in both directions: a client error is never a 5xx, **and a server fault is never a 4xx**.

No handler arm was added — the default arm already yields 500 at Error level.
`ACheckConstraintViolation_IsAServerFaultNotACallerError` pins it so nobody "fixes" it later.

## D6 · Real foreign key `stock_reservations.stock_item_id → stock_items.id`

Both tables are in Stock's own database, so the key is legitimate; the prohibition is on keys
*crossing* a service boundary. `DeleteBehavior.Restrict` with `WithMany()` — no navigation
property, so the object graph stays flat and there is no cascade behaviour to reason about.

**Consequence for tests:** `ResetDatabaseAsync` must delete reservations before stock items.

## D7 · `POST /stock` plus `PUT /stock/{productId}`, not a single upsert

Explicit create-versus-update mirrors Catalog, and a silent upsert would hide a
duplicate-provisioning bug. The unique index on `product_id` makes the race safe.

## D8 · `/stock/{productId}/reservations`, not `/stock/{productId}/reserve`

Resource-oriented, matching `POST /api/v1/products`.

**Superseded 2026-10-23.** The endpoint is deleted — holds are created by the consumer, which has no
URL. Kept because the reasoning shaped the routes that remain, and because the D2 unique index it sat
beside is still what enforces one hold per product per order.

## D9 · No server-side retry on `xmin` conflict — deferred to Phase 1

**Why.** Resilience libraries are Phase 1, and the 409 is the honest signal Ordering must learn to
handle. Phase 2 largely dissolves the problem: a queue with a single consumer serialises
reservations, so contention disappears rather than being retried away.

**Measured cost.** Poor liveness under burst, quantified in `ARCHITECTURE.md` §7 — the canonical
record, now historical along with the endpoints it measured. This was the most important input to the
Ordering design, which decided to **fail fast** with no server-side retry in Phase 0:
`../../AgenticShop.Ordering/docs/DECISIONS.md` → **O16**.

**Revised 2026-10-23.** Phase 2 dissolved the problem rather than solving it, as predicted: a single
serial consumer means holds no longer race each other, so there is no burst to survive. The one
conflict left is with `PUT /api/v1/stock/{productId}`, and the consumer does retry that one — it nacks
and requeues once, then drops. The cost of dropping is tracked in `KNOWN-ISSUES.md`.

## D10 · `GET /api/v1/reservations?orderId=` is included

Cheap, supported by the `order_id` index, and needed for Phase 2 reconciliation and for debugging a
half-failed order. `orderId` is required, so omitting it is a binding failure → 400, not an
unbounded scan.

**Superseded 2026-10-23.** Deleted with the rest of the reservation surface. The reconciliation it
was included for belonged to the synchronous confirm phase, and that phase is gone; inspecting a hold
is a `psql` query now.

## D11 · A test asserts Stock registers no `HttpClient`

`LeafServiceBoundaryTests` locks in the leaf-service boundary at runtime, covering what
`Directory.Build.targets` cannot — a dependency introduced through DI rather than a project
reference.

## D12 · Do not duplicate the validation filter's recursion tests

The filter is shared code — it lives in `AgenticShop.Shared` and is specified once, in
`AgenticShop.Shared.UnitTests`. Stock asserts only that it is *wired* to its own endpoint groups.
Re-testing shared code creates a second place to update and proves nothing.

## D13 · Stock gets its own `TestPostgreSql.Image` and compose guard

Otherwise the image-drift guard has a hole. The two integration assemblies must not reference each
other, so the constant and `ComposeConfigurationTests` are duplicated deliberately.

## D14 · Status stored as a string with a `CHECK`, not an integer

So reservation state is readable in `psql`. The reason given when this was decided — that Phase 2 would
add sagas and reconciliation — did not come true; the saga was removed from the plan (Ordering **O22**).
The need is live anyway and needs no future justification: a stranded order is found on the Ordering
side by `status = 'Pending' AND updated_at_utc IS NULL`, and diagnosing a dead-lettered delivery
(**D17**) means reading which reservations its outcome refers to and what state they are in. Both are
`psql` queries, and both are questions people ask today. Cost: `HasConversion<string>()` plus a
`varchar(20)`. A new enum member without a matching CHECK update fails loudly at insert time — the
intended behaviour, since the schema and the enum are one vocabulary. `ContractSchemaAlignmentTests`
asserts the two lists agree.

## D15 · The settle path reads the reservation and its stock item in one statement

`SettleAsync` needs two rows. Reading them in two queries gave each its own READ COMMITTED
snapshot, so a winner committing in between left the loser holding a stale `Pending` reservation
next to a fresh `Reserved = 0`: the state machine passed on the stale half,
`RequireCoveredByReserved` threw on the fresh half, and because it throws *before*
`SaveChangesAsync` the `xmin` token never ran. An ordinary conflict reached the caller as a 500.

Measured on a live container: **7 × 500 in 10,000 parallel confirms, 6 × 500 in 10,000 parallel
releases**, with the counters correct in every iteration. Reserve was immune — 0 in 25,000 — because
it reads one row and `InsufficientStockException` is already classified as a 409. That asymmetry is
what identifies the two-statement read as the cause rather than something environmental.

One LEFT JOIN means one snapshot, so the loser gets either the state machine's 409 or the `xmin` 409
and there is no third outcome. Re-measured after the fix: **0 × 500 across 45,000 requests**.

**LEFT, not inner.** The RESTRICT foreign key makes a missing stock item unreachable, and that case
is deliberately a 500 rather than the caller's 404. An inner join would collapse the two and report
data damage as a bad request.

**Why a statement-count guard instead of a bigger burst.** At 7 in 10,000, a ten-request parallel
test sees this about once in a hundred runs, so five consecutive green full-solution runs are the
*expected* outcome and not evidence of absence. `SettleReadAtomicityTests` therefore counts SQL:
exactly one SELECT naming both tables, asserted for confirm and release. It pins the mechanism
rather than racing it, and carries a non-vacuity assertion — which earned its keep immediately,
because the first wiring registered the interceptor in DI where EF Core did not pick it up, so the
capture recorded nothing and would otherwise have asserted on an empty list.

Full account: `../../../docs/KNOWN-ISSUES.md` → "The 'unexplained 5xx' was a read-skew race".

**Revised 2026-10-23 — the subject moved and the guard went.** `SettleAsync` was deleted with the rest
of the HTTP reservation surface, so the LEFT JOIN it carried no longer exists. The rule survives and
is load-bearing in exactly one place now: `OrderPlacedConsumer.ReserveAsync` reads every stock item an
order names in one statement, for the reason above, and cites this decision in its remarks.

What did not survive is the guard. `SettleReadAtomicityTests` and the `SettleSqlCapture` it drove were
deleted with the endpoint they measured — a statement-count assertion needs a request to count against,
and the consumer has none. The reasoning above about why a statement count beats a bigger burst is
unchanged and still applies; there is simply nothing running it. Tracked in `KNOWN-ISSUES.md` →
"The consumer's single-statement read has no structural guard".

## D16 · The consumer, the inbox, and the staged wiring

**Added 2026-10-23, Phase 2b-i. Revised the same day: both are registered now, and the synchronous
path they were staged against is deleted.**

**Decision.** `OrderPlacedConsumer` reads `OrderPlaced` from a durable queue Stock owns, holds every
line of the order or none of them, and publishes `StockCommitted` or `StockReservationRejected` through
an outbox of its own. An `InboxMessage` row keyed on the producer's message id makes redelivery a
no-op.

**Why it was built unwired, and what changed.** The consumer was added before it was registered, while
the synchronous `POST /api/v1/stock/{productId}/reservations` path was still the one Ordering used.
Registering both at once would have put two reservation paths live and double-held every order, so the
test host registered the consumer and production did not — which is what let it be proven against a
real broker without changing a single shipped behaviour. The increment that registered it also deleted
the synchronous reserve and moved Ordering's emission point, in one commit, so there was no state in
between where both were wired. `Program.cs` now registers both the consumer and the publisher, and the
consumer is the only way stock moves.

**Why the inbox, when `UNIQUE(order_id, stock_item_id)` already looks like deduplication.** It covers
a different case, and the gap is not hypothetical — `ARejectedMessageStaysRejectedAfterStockArrives`
reproduces it. A *refused* hold writes no reservation row, so a redelivery has nothing to collide
with; if stock arrived in between, the redelivery succeeds and publishes `StockCommitted` for an order
already answered with `StockReservationRejected`. Two contradictory outcomes for one message id. The
unique index also cannot say whether the outcome event was published, only that a hold exists. The
inbox row is written in the same transaction as the hold and the outbox row, which makes "processed"
and "answered" one fact instead of two. The unique index stays — it still catches a duplicated line
within one order — but it is no longer what produces a client-visible 409, because no client asks.

**Why all-or-nothing per order.** The synchronous path reserved line by line and released the earlier
holds when a later one failed. Here the whole order is one unit of work, so there is no intermediate
state to compensate for — which is why the rejection path can simply discard its `DbContext` and write
the refusal in a fresh one rather than undoing mutations. `OneUnfulfillableLineRollsBackTheWholeOrder`
pins that the first line's successful hold never reaches the database.

**Why it reserves but does not confirm — superseded 2026-10-23, it now does both.** A `Confirmed`
reservation is terminal (D3) and Ordering was forbidden from releasing one (its O10), so confirming
here would have discarded the only compensation a saga had. The holds stayed `Pending`, and confirming
them was a later increment's decision. That increment arrived the same day: the consumer now reserves
and confirms each line inside the one transaction. See "Revised 2026-10-23, the same day" below for
why the argument, though sound, answered a question this design does not have.

**Why the outbox is a copy rather than shared infrastructure.** Extracting it into
`AgenticShop.Shared` was considered and declined: it would widen what that assembly is permitted to
hold, and freezing the shape before a second consumer existed is the mistake Shared's own deferral
entry names. The project owner chose duplication plus a guard. `OutboxPublisherSafetyTests` asserts the
safety properties against Stock's copy; Ordering's suite should assert the same list against its own,
and currently asserts less — recorded in `../../../docs/KNOWN-ISSUES.md`.

**Why `prefetchCount: 1` and an explicit `consumerDispatchConcurrency: 1`.** Serial dispatch actually
comes from the client's default dispatch concurrency, not from prefetch; prefetch bounds how many
unacked deliveries the broker hands over. Both are set explicitly because this consumer mutates a row
other writers also mutate, so its correctness should not rest on two library defaults nobody pinned —
and the channel-level option does not inherit the factory value unless it is passed as `null`.

**Why the queue is durable.** RabbitMQ 4 rejects a transient non-exclusive queue outright
(`code=541, "Feature 'transient_nonexcl_queues' is deprecated"`), found by a failing test rather than
by documentation. Exclusive is not available to a consumer that must survive a restart.

**Why a poison message is logged and acknowledged.** There is no dead-letter queue — `AGENTS.md` §8
defers them. Nack without a DLQ discards the message and leaves nothing to inspect; requeue loops
forever filling the log. So the body is logged at `Error` and the delivery is acknowledged. The log
line is the only surviving copy, which is a real loss and is recorded rather than papered over.

**Verified.** Full suite **545/545**, of which Stock's integration project is 77 (68 before this
decision, plus one broker-image guard and eight messaging tests). The messaging tests run against a
real `rabbitmq:4-alpine` container and assert the round trip end to end: a published `OrderPlaced`
produces a `Pending` reservation, the counters move, an inbox row appears, and a `StockCommitted`
arrives on a queue bound to `stock.#` carrying the producer's `traceparent` across both hops.
Redelivery of one message id holds once. A refusal followed by restocking and redelivery still holds
nothing.

**What it does not do.** No saga, no confirmation of the holds, no dead-letter queue, no retry policy
on the message, and no change to any HTTP endpoint. Ordering still reserves synchronously and still
publishes `OrderPlaced` only for `Confirmed` orders.

**Revisit.** The very next increment, which registers both hosted services, deletes the synchronous
reserve, moves Ordering's emission to before reservation, and turns `POST /orders` into a 202 with a
`Pending` order.

### Revised 2026-10-23, the same day — it now commits, and the event was renamed

Two things in this entry were superseded within hours of being written, both by the same realisation.

**"Why it reserves but does not confirm" is no longer the design.** That paragraph argued that
confirming early would discard the saga's only compensation, because a `Confirmed` reservation is
terminal (D3) and Ordering may not release one (its O10). The argument was sound but it was answering a
question this design does not have: the two-phase split existed so Ordering could undo a *partial*
hold, and an all-or-nothing hold has no partial state to undo. With every line taken or none taken in
one transaction, there is nothing left to compensate for, so the consumer reserves and confirms
together and the units leave `quantity_on_hand` before the outcome event exists.

The cost is stated rather than hidden: if cancellation ever arrives there is nothing to release.
`StockItem.ReleaseReservation` and the `Released` status are kept for that conversation — which makes
them unreachable from this path, the same shape `Order.Pending` had in Phase 0.

**`StockReserved` became `StockCommitted`, and `stock.reserved` became `stock.committed`.** Not
cosmetics: a consumer reading "reserved" would reasonably assume the units were still held and could
be given back, and would design its own compensation around a guarantee Stock no longer offers.
Renaming was free here and would not have been later, which is the same argument `docs/ROADMAP.md`
makes about deciding a message id early. Note the deliberate vocabulary split — the table stays
`stock_reservations` and the entity stays `StockReservation`, because that is the audit record, while
the event is named for what happened to inventory.

So the "Verified" paragraph above is historical: the counters it describes moving now move further
(`quantity_on_hand` drops, `reserved` returns to zero), the reservation it calls `Pending` is written
`Confirmed`, and the suite has grown since. The current numbers are in the increment that made the
change.

### Revised again 2026-10-23, Phase 2b-iii — it is wired now

**Both hosted services are registered in `Program.cs`, and the synchronous reservation path they
replaced is deleted from Ordering.** The "Why built but not wired" paragraph above is historical: it
described a real constraint (two live reservation paths would double-hold every order) that the flip
resolved by removing one of them in the same commit that registered the other. Stock's own HTTP
reservation endpoints were *not* deleted in that commit — they still existed and had no caller, and
removing them with the tests that covered them was left as a separate cleanup so that the behavioural
change stayed reviewable on its own. **That cleanup is done** (`Delete Stock's HTTP reservation
surface`): `ReservationEndpoints.cs`, `ReserveStockRequest`, `ReservationResponse` and the reservation
API, overselling and settle-atomicity suites are gone, and the consumer is the only way stock moves.

Two consequences worth carrying forward from the wiring:

- **`mandatory` is now `true` on Stock's publisher**, because Ordering binds `ordering.stock-outcomes`.
  It had to flip in the same commit as Ordering's own flag, which is exactly the forgetting risk
  `docs/KNOWN-ISSUES.md` recorded when both were `false`.
- **Stock's startup now requires a broker URL.** `Program.cs` validates `RabbitMq:Url` the way it
  validates the connection string, so a missing value fails the boot rather than producing a warning
  from two background loops every five seconds. An *unreachable* broker does not fail startup, and
  should not: unacknowledged deliveries are redelivered and unpublished rows wait.

## D17 · A dead-letter queue, reached through the default exchange

**Added 2026-12-02, Phase 2.**

**Decision.** `stock.order-placed.dlq`, durable and consumer-owned like the work queue. The work queue
carries `x-dead-letter-exchange: ""` and `x-dead-letter-routing-key: "stock.order-placed.dlq"`, and the
three paths that cannot process a delivery nack with `requeue: false` instead of acknowledging it.

**Why now, when §8 deferred it.** The deferral's stated reason was that a dead-letter queue "needs a
consumer to be for". Both consumers arrived with the flip, so the reason expired. What made it urgent
rather than merely permitted is that the flip also made every order depend on an outcome event: a
dropped `OrderPlaced` leaves an order `Pending` with nothing to resolve it, and the only copy of the
message was an Error log line.

**Why the default exchange rather than a declared one.** It always exists and routes by queue name, so
the whole topology is one extra queue — no exchange, no binding. The requirement is that nothing is
silently discarded, not that failures form a routable bus, and a future replay worker consumes the queue
directly rather than subscribing to an exchange. The trade is recorded because **queue arguments are
immutable**: moving to a declared dead-letter exchange later needs the queue deleted, not edited.

**Why those three paths and not the others.** A successful reserve, a rejection and a duplicate delivery
are all *processed*: each has an inbox row and, for the first two, an outcome event. Dead-lettering any
of them would park answered work where an operator might replay it, and replaying a committed order
takes the stock twice. `OrderPlacedDeadLetterTests` pairs each positive case with a negative one for
exactly this reason.

**What it does not do.** No replay, no pruning, no retry backoff. The order still stays `Pending` until a
human republishes the body; a worker is Phase 3, and a TTL or max length would discard the deliveries
this exists to keep. Those residuals are in `../../../docs/KNOWN-ISSUES.md`, along with the fact that the
double-loss path is not deterministically tested.

**Revised 2026-12-02, the same day.** The replay worker arrived — **D18**. Stock's dead-letter queue is
now advanced by a bounded loop rather than waiting for a human; Ordering's still waits. Pruning remains
absent, and an exhausted delivery now rotates forever, which keeps the retention residual live.

**The migration this forces.** An existing `stock.order-placed` queue was declared without these
arguments, and AMQP answers a redeclaration with different arguments as `PRECONDITION_FAILED` and closes
the channel — so the consumer crash-loops against a broker whose volume predates this change. The queue
has to be deleted (`rabbitmqctl delete_queue`), which discards whatever is queued in it. Testcontainers
starts a fresh broker per collection, so the suite is unaffected.

## D18 · Bounded dead-letter replay, with a worker-owned attempt counter

**Added 2026-12-02, Phase 3's first increment.**

**Decision.** `DeadLetterReplay` polls `stock.order-placed.dlq` every `Replay:IntervalSeconds` and takes
up to 20 deliveries a pass with `BasicGet` — no long-lived subscriber, so a test can assert on the
queue's depth without racing the loop, and a pass is bounded instead of driven by the broker's push
rate. Each delivery is republished to the exchange and routing key the broker's `x-death` header names,
with the AMQP `MessageId`, body and headers preserved and an `x-replay-count` header incremented. A
delivery at `Replay:MaxAttempts`, younger than `Replay:MinAgeSeconds`, or carrying no readable `x-death`
is **rotated** — republished to the tail of the same queue and acknowledged — rather than replayed,
parked or discarded. All three bounds are required configuration, validated at startup the way the
connection string and broker URL are; a defaulted `MaxAttempts` of zero would be a loop that silently
never replays.

**Why the message id is preserved.** The inbox keys on it (D16). Replaying under a fresh id would defeat
the dedup and let a delivery that had in fact been processed take the stock twice. A replay is the same
message offered again, not a new order event — so the id, the body and the origin headers travel
unchanged, and only the replay count is added.

**Measured against a real broker, and it contradicted the first design.** The first design read the
attempt limit from the broker's `x-death.count`. A probe against a real RabbitMQ 4
(`scratch/xdeathprobe/`, kept untracked) showed that after a manual republish and a second *real*
dead-lettering the count stayed at **1** while `time` did update — a limit read from it would never
fire, and a poison delivery would replay forever. Three further measurements shaped the code:

- an arbitrary custom header survives real dead-lettering intact, arriving as `Int64` — so the count
  now travels in `x-replay-count`, which the worker owns and increments;
- `x-death.time` arrives as `AmqpTimestamp`, not `DateTime` — matching only the latter yielded
  `DateTimeOffset.MinValue`, making every delivery look infinitely old and silently killing the
  minimum-age bound;
- the broker *replaces* a crafted `x-death` entry whose `queue` does not match the queue being
  dead-lettered from, so a crafted header is only trustworthy in a test that triggers no further real
  dead-lettering.

`AReplayIncrementsTheWorkerCountAndNotTheBrokersCount` pins both counters against a real broker.

**Why rotation rather than nack-requeue or a parking queue.** Nack-with-requeue on a queue this loop
polls is a hot spin; a second parking queue would add topology to say what the attempt count already
says. Rotation keeps the delivery preserved and inspectable and out of the replay path, at the cost of
one cycle through the queue per pass for an exhausted message — bounded by the batch size. Publish
before acknowledge, so a failure between the two leaves the original unacked and redelivered rather
than lost.

**Why a minimum age.** A transient condition — a broker restart, a consumer still reconnecting — may
clear on its own, and replaying immediately would spend an attempt finding that out. The default 60
seconds is longer than the consumer's five-second reconnect delay.

**What it does not do.** No Ordering copy yet — `ordering.stock-outcomes.dlq` still waits for a human
(**O21**). No pruning: an exhausted delivery rotates forever, so the queue's unbounded growth is the
retention residual D17 already records, not a new one. No retry policy on the consumer — its one bounded
requeue is unchanged, and backoff inside a delivery would hold the queue's single prefetch slot. No
database row: the count and the origin travel in the message, so a restart loses nothing.

**Revised 2026-12-02, the same day.** Ordering's copy arrived — its **O23**. Both dead-letter queues are
now replayed; pruning remains absent in both.

**Known test gap.** `ARotationPreservesTheMessageAndItsHeadersAcrossPasses` rotates through a test-local
reimplementation rather than the worker's own path, so it validates the rotation mechanism — headers and
depth survive repeated passes — but not the production call site. The two bound tests
(`ADeliveryAtTheReplayLimitIsRotatedNotReplayed`, `ADeliveryYoungerThanTheMinimumAgeIsRotatedNotReplayed`)
do exercise the real loop.

**Verified.** Full suite **524 passing** (Stock 94 unit + 56 integration; the other services unchanged).
The replay tests run against a real `rabbitmq:4-alpine` container: a replayed delivery is processed
under its original message id; the worker count increments while the broker's stays 1; both bounds
rotate rather than replay; a missing `x-death` rotates; an unreachable broker does not stop the host.
`DeadLetterReplaySettingsTests` pins the startup validation. `StockApiFactory` strips all three hosted
services, and the API collection's isolation guard now excludes the replay loop as well.

## D19 · Order-level idempotency: a re-offer under a new message id republishes the answer

**Added 2026-12-02, Phase 3. The prerequisite for Ordering's timeout worker (O24).**

**Decision.** `ReserveAsync` catches `DbUpdateException` on
`StockReservationConfiguration.UniqueOrderStockItemIndexName` and, in a **fresh context**, runs
`RecoverExistingHoldsAsync`: it reads the order's existing holds in one statement (joined to
`stock_items` for the product ids), verifies they cover the payload, and republishes `StockCommitted`
built from those rows — inbox row for the new message id and outbox row in one `SaveChangesAsync`.
**No counter moves.** The units already left `quantity_on_hand` on the first processing.

**Why a new id needs this, when the inbox already deduplicates.** The inbox (D16) and the replay
worker (D18) cover a delivery carrying an id Stock has seen. Ordering's timeout worker re-offers a
stranded order under a **new** id precisely because the original outcome may have been lost in
transit — the inbox must not swallow it. A new id gets past the inbox and collides with
`UNIQUE(order_id, stock_item_id)` against the holds the first processing committed. That collision is
not a failure; it is evidence the order was answered once. Without this arm the re-offer dead-letters
and the order stays stranded — the exact thing the timeout worker exists to prevent.

**Coverage is verified as a bijection, never assumed.** The existing holds must account for every
payload line: one row per line, all `Confirmed`, matching on product id **and** quantity, compared as
sorted sequences rather than "every line finds some row". A loose `Any` would let a duplicate-line
payload match two lines to one hold while another hold went unmatched, and the republished answer
would describe holds the re-offer never asked for. Two shapes fail coverage and rethrow the original
collision so `HandleAsync`'s generic catch dead-letters them: duplicate product lines in one payload,
which collide with *each other* inside the insert and roll the whole transaction back leaving nothing
to recover from; and a re-offered quantity that differs from what was held. Publishing a guessed
outcome about inventory Stock never committed is worse than admitting the delivery cannot be settled.

**A fresh context, one statement, no pre-check.** The failed scope's writes are rolled back but its
tracked entities still carry the counter mutations, so recovery reads only durably committed rows in a
new scope — the same reason the rejection path gives. The holds are read in one statement (D15): a
decision spanning several rows across two snapshots is a decision about state that never existed. The
duplicate check is the database's (§4.5), not a pre-flight `AnyAsync`.

**What it does not change.** The same-id rule stands: `ARejectedMessageStaysRejectedAfterStockArrives`
still pins that a redelivery under the *same* id stays rejected. A re-offer under a *new* id after a
rejection is a genuinely new offer — the order was never successfully answered — and may now succeed
if stock arrived; `AReofferAfterARejectionIsANewOffer` pins that distinction. No HTTP surface, no
change to the xmin requeue-once/dead-letter-twice behaviour.

**Verified.** Stock 94 unit + 60 integration (four new re-offer tests); full suite **570 passing**,
build 0 errors 0 warnings. The tests assert the counters do not move, the republished event carries a
fresh id distinct from the first answer, and the mismatch/duplicate shapes dead-letter rather than
recover.

## Not in the approval list, decided during implementation

- **Domain exceptions carry typed properties**, and the handler builds client text from them rather
  than from `Message`. Prevents a reworded exception from silently changing the public contract.
- **A diverged-counter fault is a 500.** `StockItem.RequireCoveredByReserved` throws
  `InvalidOperationException` when `Reserved` has drifted from the reservation rows. No caller
  input can produce it, so blaming the caller would be wrong. It *was* reachable with no bad input
  at all, through the read skew D15 removed — which is exactly why the classification stays at 500
  rather than being softened to a 409: with the skew closed, reaching it again means real corruption.
- **`StockApiFixture.DisposeAsync` uses `try/finally`**, unlike Catalog's. Fixed forward rather
  than copied; the divergence is tracked in `../../../docs/KNOWN-ISSUES.md`.

