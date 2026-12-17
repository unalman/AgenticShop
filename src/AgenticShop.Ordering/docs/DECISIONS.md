# Decisions — Ordering Service

Why Ordering is built the way it is. Global decisions — platform, topology, boundaries, the shared
error contract, validation, testing strategy, security — live in `../../../docs/DECISIONS.md` and
are not repeated here. Stock's D1–D14 govern the reservation behaviour this service depends on and
are cited where they constrain a choice below.

O1–O4 were approved by name before implementation. The rest record the decisions the plan left to
implementation plus the ones the failure-path analysis forced; **O3 was revised and O14–O16 added
on 2026-09-24**, when a failure or timeout during the reserve and confirm phases was analysed and
found to have no clean undo. Design detail lives in `ARCHITECTURE.md` alongside this file.

---

## O1 · One `OrderPlacer` collaborator, and no service layer beyond it

**Alternative rejected:** putting the orchestration in the endpoint handler, or introducing an
`Application`/`Services` layer.

**Why.** `docs/DECISIONS.md` → "No repository, service or `Application` layer" pre-authorises its own
revisit for "a use case that needs to coordinate two aggregates or an external call inside one
transaction, and names `POST /orders`". This is that case. The endpoint stays thin — bind, call,
return 201 — and everything that has to be reasoned about lives in one testable place.

**What it deliberately is not.** No interface, no second consumer, one public method, and it lives in
`Endpoints/` beside the only thing that calls it rather than in a new folder. It is a handler's
collaborator, not a layer. It cannot live in `Domain/`, because the domain must not reference EF Core
or the clients.

**Consequence.** Its logic is tested at the integration level with faked clients rather than unit
tested, because it needs a real `DbContext` and EF Core is never mocked. That is the correct split,
not a gap.

## O2 · Confirm at placement, synchronously

**Alternative rejected:** reserve at placement and settle later, from a worker or an event.

**Why.** Phase 0 has no broker and no worker, so "later" has no owner. Reserving without settling
would leave every order holding stock indefinitely and would make `Reserved` a number that only ever
grows. Settling inside the request is also what makes the confirm-phase problem visible now rather
than after a queue exists to hide it behind.

**Revisit.** Phase 2 replaces this with `OrderPlaced` → Stock consumes → `StockCommitted`, at which
point the order is written as `Pending` first and a saga drives it. **Corrected 2026-12-02:** the
first half happened, the second did not. Phase 2 deleted the synchronous path without a saga —
`StockOutcomeConsumer` settles the `Pending` row (**O20**), and one step leaves nothing to orchestrate
(**O22**). This revisit condition is met; there is no saga left to wait for.

## O3 · Statuses `Pending | Confirmed | Failed | PartiallyConfirmed` — **revised 2026-09-24**

Approved as three statuses. The fourth was added when the confirm phase was analysed, because none of
the three can truthfully describe "some lines shipped and cannot be un-shipped".

**Alternatives rejected.**

- **`Failed`.** Says nothing shipped, so a client that believes it starts over. This is the one
  genuinely dangerous answer available, and a three-status vocabulary forces it. Phase 1's
  idempotency key (O17) narrows the danger but does not remove it: the key stops a client that
  retries *the same request*, and a client told "nothing shipped" will deliberately choose a
  **fresh key** and re-order — which the key cannot and should not block.
- **`Pending`.** Phase 0 has no worker, so a `Pending` row is a row stuck forever, and it would break
  the property that a completed placement leaves the order terminal.
- **A `FailureReason` column instead of a status.** More surface, not less: consumers branch on
  `Status`, and a second vocabulary that has to stay in sync with it costs more than one enum member
  plus one `CHECK` value.

**And the constraint that follows from it: Phase 0 never persists a `Pending` order.** The row is
written exactly once, after reservation, confirmation and reconciliation have all finished, and it is
written already terminal. `Pending` stays in the enum and in the `CHECK` as the construction state and
for Phase 2's saga.

**Corrected 2026-12-02.** The final clause no longer holds, and neither does the constraint above it.
Phase 2 deleted the synchronous path instead of adding a saga (Ordering **O22**), and `Pending` became
the persisted acceptance state on its own: `OrderPlacer.WriteAsync` writes the row as `Pending` in the
same transaction as the `OrderPlaced` outbox row, `POST /orders` answers 202, and `StockOutcomeConsumer`
settles it later. No migration was needed — `Pending` was already an enum member, already in
`ck_orders_status_known` — which is why the vocabulary survived the flip untouched. Of the three tests
below, only `PendingIsTheOnlyNonTerminalStatus` still asserts what this entry recorded. The two
integration tests were removed by the flip rather than quietly kept: `NoOrderIsEverPersistedAsPending`
asserted the exact opposite of the new behaviour, and a comment at its former location in
`OrderApiTests.cs` records that it was inverted by design, not weakened, so nobody "restores" the Phase 0
rule.

**Consequence accepted.** A status that is never persisted is odd on its face, and three tests assert
the oddity rather than leaving it to be discovered: `PendingIsTheOnlyNonTerminalStatus` on the enum,
`NoOrderIsEverPersistedAsPending` over the API, and `NoOrderIsWrittenAsPendingWhateverHappens` across
the confirm-failure paths.

This entry used to cite `APersistedOrderIsAlwaysTerminalBecauseNothingWritesItAsPending`. No test of
that name has ever existed — it appears nowhere in the repository except in the sentence that cited
it. Corrected 2026-10-23 against the three above, which do exist and between them cover the enum, the
API and the failure paths.

## O4 · `OrderNumber` is derived, not sequenced

`ORD-yyyyMMdd-xxxxxxxx`, where the suffix is the first eight hex characters of the order's immutable
id. Unique-indexed.

**Alternative rejected:** a PostgreSQL sequence or an identity column.

**Why.** The number is a pure function of values that already exist, so nothing has to be allocated,
nothing can be skipped by a rolled-back transaction, and no database round trip is needed before the
reserves can start — which matters, because Stock's reservations carry the order id.

**Second reason, and the one that settled it.** `ResetDatabaseAsync` truncates rows but does not reset
sequences, an open item in `../../../docs/KNOWN-ISSUES.md`. A sequence would have made every assertion
on `OrderNumber` order-dependent across a test run. Deriving the number means that problem is never
created.

**Cost accepted.** Eight hex characters is 4 billion values per day before a collision is possible,
and a collision is a `23505` → 409 that the client cannot fix. Judged acceptable against the
alternative, and the unique index makes it detectable rather than silent.

**Also:** the date is formatted with `CultureInfo.InvariantCulture`, not optionally. This host is
Turkish-locale and a culture-sensitive format has already leaked a server-formatted value into a
response once.

## O5 · `ProductName` and `UnitPrice` are snapshotted onto the line

A standing project invariant, not a Catalog convention: a later catalog edit must not rewrite order
history. `Currency` is snapshotted onto the order because one order has one currency.

**Cost accepted.** Ordering stores data it does not own, and the two can disagree. That is the point —
the order is the record of what was agreed, and Catalog is the record of what is on sale now.
`ALineSnapshotsTheCatalogSoALaterEditCannotRewriteOrderHistory` changes the product after the order
exists and asserts the order did not move.

**Not snapshotted:** the SKU. Nothing in Phase 0 reads it, and a field nobody uses is a field that can
silently go stale.

## O6 · Duplicate product lines are combined, not rejected

**Why.** Stock's `UNIQUE(order_id, stock_item_id)` allows one hold per product per order (decision
D2), so a second line for the same product would simply be refused — and the refusal would look like
an out-of-stock error to the caller. Combining is lossless: the unit price comes from Catalog and is
identical for both lines.

**Where it happens.** Before resolution, not before persistence, so a repeated product costs one
Catalog call rather than two. `Order.Create` still guards against duplicates reaching it, so
forgetting to combine is a loud failure rather than a refused reservation.

## O7 · Reservation ids are never persisted

**Alternative rejected:** a `ReservationId` column on `OrderLine`.

**Why.** Stock owns them. A copy here is a second source of truth that can drift, and it is not
needed: the placement path holds them in memory for the few milliseconds it uses them, and every
after-the-fact reconciliation goes through `GET /api/v1/reservations?orderId=`, which reports the
product id each line already carries. This is the same reasoning Stock applies to not storing
`product_id` on a reservation.

**Consequence.** Reconciliation matches on `ProductId`, not on a reservation id. `ReconcileAsync`
therefore works even for a hold whose 201 was lost and whose id nobody ever saw — which a persisted
column could not help with, since there would have been nothing to persist.

## O8 · One currency per order, enforced during resolution

**Why.** `TotalAmount` is a sum. Across currencies it is a meaningless number written into permanent
order history, and nothing downstream would ever detect it.

**Why at resolution.** Before the first mutation, so it costs no compensation and writes no row.

**The 400 carries `detail: null`.** A composed detail listing the clashing codes was considered and
rejected on review. The case for it was that "the request is invalid" with no indication of why is
not actionable, and that currency codes are our own vocabulary rather than an exception `Message`.
It loses because invariant three and the repository's domain-400 convention both say null, and one
service inventing a second 400 shape is a divergence with no forcing reason — Phase 1's shared
handler would have to accommodate it. The codes stay on the exception's typed property and reach the
operator through the log line.

## O9 · Ambiguous failures are resolved by a read, never by a status code or response text

**Superseded 2026-10-23.** There is no ambiguous confirm left to resolve: the confirm call is gone, and
Stock answers an order with exactly one outcome event, so nothing has to be read back to interpret it.
The *principle* survives and is load-bearing — decide from authoritative state, not from a status code
— which is what the replay path does when it derives its answer from the order's current status rather
than from a stored response code.

**Why.** Stock answers 409 on confirm both for "already confirmed" — which decision D3 says must be
treated as success — and for an xmin conflict, which must not. The shared error contract forbids
parsing another service's `detail` to tell them apart, and guessing wrong in either direction is
expensive: treating a conflict as success ships nothing and reports that it did, while treating an
applied confirm as a failure invites a re-order.

**So:** `GET /api/v1/reservations?orderId=` after any ambiguous confirm. It is authoritative, it is
keyed by order id, and it reports the product id every line can be matched on.

**This is not a retry, and does not reopen decision B.** A read mutates nothing. "No server-side retry
in Phase 0" is about re-issuing a mutation, and remains true.

**Cost accepted.** One extra round trip on the failure path only. The clean reserve-refusal path — the
hot one under contention, where Stock measured 36 of 40 requests losing the xmin race — deliberately
does *not* read: it knows exactly which holds it took and that they are still `Pending`, so it
releases them directly.

## O10 · Never release a `Confirmed` reservation

**Superseded 2026-10-23.** Ordering releases nothing. The release call is deleted, and Stock's consumer
confirms every line inside the transaction that reserves it, so a `Pending` hold never exists for
anyone to release. `StockItem.ReleaseReservation` and the `Released` status are kept in Stock for a
future cancellation path — see Stock's **D16** — not because anything here calls them.

Stock refuses it (`InvalidReservationStateException` → 409). More importantly it would be *wrong*
even if allowed: release decrements `reserved` without incrementing `quantity_on_hand`, so it would
leave counters describing inventory that has already left.

**Corollary.** A 409 from `release` is never treated as success without a read. It means either
"already released" (benign) or "xmin conflict" (the hold survives), and only the current state
distinguishes them. Both are logged; neither changes the classification.

## O11 · A 502 or 409 that wrote a row echoes the order id

Added as a ProblemDetails extension alongside `correlationId`.

**Why.** A failure body that names no order leaves the client unable to distinguish "nothing was
created" from "something was created and is broken", and that ambiguity is precisely what turns one
failure into a duplicate shipment. The extension costs one line in the handler and is the difference
between an actionable failure and a guess. It also survives O17: an idempotency key makes a *retry*
safe, but a client that cannot see the order cannot decide whether retrying is even the right move.

**Cost accepted.** The handler had to return more than a status/title/detail triple. The Phase 1
extraction resolved it by putting an optional `Extensions` dictionary on the shared
`ExceptionClassification`, so `orderId` is data on a shared type rather than a fork of it — and
neither Catalog nor Stock, which have no order to name, carries anything they do not need.

## O12 · No list endpoint, and no route that mutates a persisted order

`POST /api/v1/orders` and `GET /api/v1/orders/{id}` are the whole surface.

**Why no list.** A status-filtered list would be the operator's way into `PartiallyConfirmed` orders,
but it would need paging to be safe, and Catalog's paging is explicitly not house style — Stock has no
list endpoint for the same reason. Phase 0 does not need one: the failure bodies carry the order id. A durable work queue was expected to
arrive with Phase 2's saga; the saga was removed instead (**O22**), and what exists is a broker queue —
`ordering.stock-outcomes`, consumed by `StockOutcomeConsumer`, dead-lettered into
`ordering.stock-outcomes.dlq` (**O21**). That is delivery, and it is still a different thing from a
paginated read. What is actually missing is not an endpoint but a replay: nothing resends a
dead-lettered outcome or settles an order whose outcome never arrived. That is scheduling, and it is
Phase 3's worker.

**Consequence accepted, and it is a real one.** A `PartiallyConfirmed` order whose id the client never
recorded — the response was lost — is undiscoverable through the API. Finding it needs `psql`.
Recorded in `docs/KNOWN-ISSUES.md` rather than solved with an endpoint nothing else would use.

**Why no mutation route.** It is what makes the row write-once, `Pending` unpersisted, and an illegal
transition unreachable from outside. A cancel route would need a `Cancelled` status, a compensation
path for confirmed lines that does not exist, and an update path that would make `xmin` and
`UpdatedAtUtc` load-bearing — all of it Phase 2 work arriving early.

## O13 · `PlacedAtUtc` only, and `xmin` declared but inert

**Why no `UpdatedAtUtc`.** The status is decided before the single `SaveChangesAsync`, so an
`UpdatedAtUtc` could only ever equal `PlacedAtUtc`. A column that implies an update path which does
not exist is worse than no column: it invites code that uses it.

**Why `xmin` anyway.** Optimistic concurrency is mandatory on every entity. Adding the token later would
mean a migration and a window without protection; declaring it now costs no storage and emits no DDL. The
reason written here at the time — that Phase 2's saga would drive an order through several states — did
not come true; the saga was removed (**O22**). What needs the token is narrower and arrived anyway:
`StockOutcomeConsumer` settles a persisted order with an UPDATE, so two deliveries of different outcome
messages can race on one row. See the revision below.

**Honest about the consequence:** the token never fires in Phase 0, so the handler's
`DbUpdateConcurrencyException` arm is unreachable and untested by any real conflict. It is kept because
the arm is part of the copied skeleton and because optimistic concurrency is mandatory on every entity
whether or not a write path exists yet — and the divergence between "declared" and "exercised" is recorded
rather than hidden. The reason given here at the time, that Phase 2 would need it for a saga, did not come
true (**O22**); the arm did become reachable, but from `StockOutcomeConsumer`, as the revision below
records.

### Revised 2026-10-23, Phase 2b-ii — both halves of this entry have now been superseded

The reasoning above was correct when it was written and each of its predictions came true, which is
why the entry is kept rather than rewritten.

**`UpdatedAtUtc` now exists.** The premise was that the status is decided before the single save, so
the column could only equal `PlacedAtUtc`. Phase 2 removed the premise: `StockOutcomeConsumer`
transitions a persisted order from `Pending` to `Confirmed` or `Failed`, so there is a real update path
and a timestamp to record. The column is **nullable** rather than defaulted to `PlacedAtUtc`, which
keeps "never updated" distinguishable from "updated at the instant it was placed" — a difference that
matters when looking for a stranded order.

**`xmin` is no longer inert, and its first real job is not the one predicted.** This entry expected the
saga to drive an order through *several* states, which would need the token to serialise them. What
actually needs it is narrower and more immediate: two deliveries of different outcome messages racing on
one row. The inbox catches a redelivery of the *same* message, but a second message for an
already-settled order is only distinguishable because the loser gets a
`DbUpdateConcurrencyException`, requeues once, and then finds the order terminal with no inbox row of
its own — which is what turns "an event arrived late" into a logged producer bug instead of a silent
overwrite. The handler's concurrency arm is therefore reachable from the consumer, though still not
from any HTTP path.

**Still true:** an order settles exactly once, `TransitionTo` only fires from `Pending`, and
`PartiallyConfirmed` remains in the vocabulary and the CHECK constraint. The event path does not
produce it — Stock holds all lines or none — but rows written by the synchronous path carry it, so it
cannot be removed while that path exists.

## O14 · Confirm-phase policy — **added 2026-09-24**

**Superseded 2026-10-23.** There is no confirm phase, so there is no partial outcome to classify: Stock
takes every line of an order or none of them and answers with a single event. `PartiallyConfirmed`
stays in `OrderStatus` and in the `ck_orders_status_known` CHECK constraint, because rows written
before the flip carry it and narrowing the vocabulary would mean rewriting them — but nothing can
write it now. `ARCHITECTURE.md` §5 is marked historical and keeps the classification table as the
record of this reasoning.

A failure or timeout during the confirm phase ends the order in terminal `PartiallyConfirmed` and
answers 502. The classification is decided by the reconciliation read in O9, never by a status code
or response text. The step sequence and the classification table are in `ARCHITECTURE.md` §5 — that
is the canonical statement; it is not repeated here.

Three parts of it are decisions rather than mechanics:

- **A fourth status, not a reuse of the other three.** `Failed` says nothing shipped, so a client
  that believes it starts over — and the confirmed lines ship a second time. That is the one
  genuinely dangerous answer available, and the one a three-status vocabulary forces. O17's
  idempotency key does not make this safe: it blocks a repeated *request*, not a client that
  deliberately picks a new key because it was told nothing happened. `Pending` would never advance,
  because Phase 0 has no worker. A
  `FailureReason` column is more surface, not less: consumers branch on `Status`, and a second
  vocabulary that must stay in sync costs more than one enum member plus one `CHECK` value.
- **`PartiallyConfirmed` is reachable only from the confirm phase.** A reserve-phase fault cannot
  have shipped anything, so its worst case is a stranded hold and the order is `Failed` even when
  the read also failed. Without that asymmetry the fourth status would be routine rather than rare.
  The reserve-phase policy is **O16**.
- **A release that fails during compensation does not change the classification.** The status
  describes what shipped, and a stranded hold ships nothing. It is logged and left for Phase 3's
  expiry worker.

**Revisit.** Phase 2, when a saga can drive a `PartiallyConfirmed` order to a resolved state instead
of recording it. **This condition can never be met as written — corrected 2026-12-02.** The saga was
removed rather than built (**O22**), and its subject is gone too: `PartiallyConfirmed` is unreachable
from the event path and terminal by design, so there is no state to drive it to. **O22** says this
entry's confirm-phase policy table describes a shape that no longer exists at all; if a second step
ever arrives, the decision to revisit is O22's, not this one.

## O15 · Cancellation stops at the first side effect — **added 2026-09-24**

Resolution against Catalog honours the caller's token; from the first reserve onward every call uses
`CancellationToken.None`, including the final `SaveChangesAsync`.

**Why.** A client that hangs up mid-placement must not leave stock held against an order nobody
recorded. The forward calls are still bounded — by the resilience pipeline's timeouts and EF's
command timeout — so this cannot hang a request.

**Why the timeout is set at all.** Ten seconds, and it exists so that "timed out" can happen. With
the 100-second default the whole confirm-phase policy would be unreachable in practice, and the
failure mode O14 exists for would never arrive. **Superseded in mechanism, not in value:** the bound
is now the resilience pipeline's per-attempt timeout, still ten seconds — see O18 for why
`HttpClient.Timeout` had to stop being set.

## O16 · Reserve-phase failure — fail fast, compensate, never retry — **added 2026-09-24**

**Superseded 2026-10-23.** There is no reserve phase and nothing to compensate: a placement does not
call Stock, and Stock's consumer holds every line of an order or none of them in one transaction, so
the "later line fails after earlier lines were held" state this policy classified cannot arise. A
refusal is now an asynchronous outcome that settles the order `Failed`. The measurement below is still
the canonical record of *why* the synchronous design was abandoned rather than retried into shape —
Phase 2 dissolved the contention instead of surviving it.

O14 covers a *confirm* that fails. This is the *reserve* counterpart, and it is the cleaner case:
nothing has shipped and every hold is still `Pending`, so releasing them all is a complete undo.

**Decision.** If a later line's reservation fails after earlier lines were reserved, Ordering
**releases every reservation already created for that order and fails it**. There is **no
server-side retry in Phase 0.**

**Why this is a decision at all.** Stock does not retry on `xmin` conflict (decision D9), so a
reservation can fail even when stock was available — measured at 36 of 40 requests losing the race
against 10 units. Ordering must therefore *expect* a reserve to fail.

**Alternatives rejected.**

- **Retry.** Stock's reserve is idempotent per `(order_id, stock_item_id)` (decision D2), so
  re-issuing one line returns 409 rather than double-holding — but a retry loop that reorders or
  re-issues lines can still strand holds, and `AGENTS.md` §8 defers resilience libraries precisely
  because retrying without idempotency keys double-reserves stock. Retry is Phase 1 work, after keys
  exist.
- **Partial-fill.** Silently changes what the customer ordered. That is a product decision, not an
  infrastructure one, and nothing in Phase 0 asks for it.

**Why fail fast anyway.** It is honest about Phase 0's guarantees, and the release-all-then-fail
sequence is the synchronous prototype of saga compensation — so the shape carries into Phase 2
rather than being thrown away. **Corrected 2026-12-02:** it did not carry forward. The compensation
shape went out with the call it compensated — Stock takes every line or none, so there is no partial
hold to undo (**O22**) — and the saga that would have inherited the prototype was removed rather than
built. What survives is local: `ReleaseReservation` and `Released` are kept for a cancellation
conversation that has not happened, unreachable from this path (Stock **D16**'s revision).

**Consequences to design for.** Compensation must tolerate a release that fails, because a failed
release leaves stock held against an order that no longer exists; Stock's
`GET /api/v1/reservations?orderId=` (decision D10) exists for exactly this reconciliation. And "409
because already released" must be treated as success, mirroring the confirm rule in O9 — but only
after a read, per O10.

**Revisit.** Phase 1, once idempotency keys make a retry safe. **That prerequisite was met** — see
O17 — and the retry work is now done, see **O18**. Note what O18 did *not* change: this decision's
"no server-side retry" is about re-issuing a **reserve**, and reserve is the one outbound call O18
deliberately exempts from retry. The reserve phase still fails fast and compensates.

## O17 · Idempotency keys on `POST /orders` — **added 2026-10-03, Phase 1**

The header is **required**, and a repeated key replays the recorded outcome instead of placing again.

**Why required rather than optional.** An optional key leaves the residual open for every client
that does not send one, and the residual was the largest in the repository: a retried placement
created a second order and a second set of holds, which for a first attempt that reached
`Confirmed` meant shipping twice. Neither Stock's `UNIQUE(order_id, stock_item_id)` nor Catalog's
unique SKU could help, because a retry carries a *fresh* order id — only the caller knows that two
requests are the same request. This is a breaking contract change and it is worth it: there are no
external consumers, and a guarantee that callers can opt out of is not a guarantee.

**The claim is written after resolve and before reserve.** That position is the whole design:

- Resolve is pure reads, so an unorderable product or a mixed currency fails **before** the key is
  consumed. The caller can fix the basket and retry the same key. Claiming earlier would burn a key
  on a mistake the caller can still correct.
- Reserve is the first side effect, so the claim must be committed before it. Claiming later would
  leave a window in which two concurrent requests both hold stock for the same key.

Validation failures are earlier still — they are rejected in the endpoint filter, before the
handler — so they consume nothing either.

**The completion is written in the same `SaveChangesAsync` as the order.** One transaction, so there
is no window in which an order exists without its key pointing at it. That window is exactly what a
retry would exploit: a key written afterwards could be lost to a crash, and the next attempt would
place a second order.

**The status code is stored, not derived from `Order.Status`.** The mapping is not one-to-one: a
`Failed` order came from either a 409 (stock refused) or a 502 (Stock unreachable during reserve).
Deriving 409 from "Failed" would tell a client to fix its basket when the real problem was ours —
and would invite the retry this decision exists to prevent.

**Replay rebuilds the body rather than storing it.** The status is replayed verbatim; for a 201 the
body is byte-identical to the original, because the row is write-once and `OrderResponse.From` is a
pure function of it. For a failure the detail text differs and says that this is a replay. Storing
serialised response bodies would have created a second source of truth that could drift from the
row it describes, which is the same reason `OrderNumber` is derived and reservation ids are never
persisted.

**A claimed-but-uncompleted key answers 409, and fails closed.** If the process dies between the
claim and the write, the key is stranded: every later attempt is refused. That is deliberate. The
alternative — treating an old claim as abandoned — needs a clock threshold, and two requests can both
decide the claim is abandoned and both place, which is the exact failure the key prevents. Refusing
blocks one key and can never double-place. Phase 3's expiry worker lifts it, the same mechanism that
lifts a stranded hold.

**Rejected.**

- *Deriving the key from a hash of the body.* Cannot distinguish an intentional re-order of the same
  basket from a retry, so it would refuse legitimate repeat purchases.
- *Storing the response body.* A second source of truth; see above.
- *A separate surrogate primary key with a unique index on the key.* The row's whole purpose is that
  a given key resolves to at most one order, and a primary key on the key says that directly.
- *Blocking the second request until the first settles.* Holds a request thread for the duration of
  a placement that may already be dead, and needs a timeout whose expiry is the same ambiguity again.

**Consequence for the retry work.** This is the prerequisite O16 and `docs/ROADMAP.md` named. Retry
policies on the typed clients are now safe to add, because a retried placement that reaches Ordering
again under the key replays rather than duplicates. Note that it makes *inbound* retries safe;
the outbound calls to Stock are still covered by Stock's own natural idempotency (decision D2) and
by the reconciliation read (O9). **What that turned out to mean in practice is O18.**

## O18 · Retry is per request, and reserve is exempt — **added 2026-10-04, Phase 1**

**Revised 2026-10-23 — the exemption is deleted, not merely unused.** `StockClient` is gone, and with
it the `DownstreamResilience.NotRetryable` marker and the predicate that read it. There is one typed
client now, it only reads, and the pipeline retries every transient failure with no per-request opt-out.
**The reasoning below is retained deliberately and still binds**: it is the argument for why a future
outbound *write* must re-earn an exemption rather than inherit this pipeline's retry. Deleting the
mechanism does not delete the hazard it was built for.

`Microsoft.Extensions.Http.Resilience` on the typed clients: a per-attempt timeout, a total
timeout, retry, and a circuit breaker. Retry was enabled **per request**, not per client and not per
HTTP method, and `StockClient.ReserveAsync` opted its request out.

**Why reserve is exempt.** This is the part O17's closing note left to find out. D2 does make Stock's
reserve idempotent — a repeated `(order_id, stock_item_id)` cannot double-hold — but idempotence on
the server is not the same as a safe answer on the client. Stock reports the duplicate as a **409**
from its unique index, and `ReserveAsync` reads 409 as "this line cannot be held". So if a first
attempt committed and only its 201 was lost, a retry converts a hold that exists into a reported
refusal, and two things follow:

- the order is written `Failed` with 409 and the caller is told stock was unavailable, when it was
  in fact taken;
- the refusal path deliberately skips the reconciliation read (O9 keeps it off the contention hot
  path), so it releases only the holds it knows about — and the first attempt's hold is not one of
  them. It is stranded until Phase 3's expiry worker, which does not exist yet.

The exception path has no such problem: a timeout or a 5xx raises `DownstreamServiceException`, and
that branch already reconciles by reading `GET /api/v1/reservations?orderId=`, which finds a hold
whose 201 nobody ever saw (O7). The hazard is specific to a retry that *succeeds in getting an
answer*, because then there is no exception and no read.

**Why confirm and release are retried.** Both are POSTs and both are safe, for the reason O9 and O10
already established: a 409 from either is never interpreted, it is resolved by the reconciliation
read, and `AllConfirmed` reports the lost-response case as the success it was.

**Why not the library's `DisableForUnsafeHttpMethods`.** It is the one-liner that removes the hazard,
and it was rejected because it disables retry for *every* POST — which is exactly the confirm and
release calls where retry is both safe and worth having. Marking the one unsafe request costs a line
in `ReserveAsync` and a predicate that reads it.

**The transient predicate is wrapped, not restated.** The retry option's own `ShouldHandle` decides
what transient means — 408, 429 and 5xx, plus `HttpRequestException` and `TimeoutRejectedException` —
and the exemption is `&&`-ed onto it. Restating the status list here would create a second definition
that could drift from the library's, and would risk retrying a normal 4xx.

**`HttpClient.Timeout` is deliberately not set.** The ten seconds O15 introduced is now the
pipeline's per-attempt timeout, unchanged in value. Setting `HttpClient.Timeout` as well would not be
a redundant safety net but a bug: it bounds the entire handler pipeline including retries, so a
ten-second value would abort the sequence before a second attempt could begin. Left unset it defaults
to 100 seconds, above the 35-second total timeout, and never fires first.

**Two new exception types had to be classified.** The pipeline reports its own timeouts as
`TimeoutRejectedException` rather than the `TaskCanceledException` `HttpClient` uses, and an open
circuit as `BrokenCircuitException`. Neither existed before, and both would have fallen through to
the handler's default arm and answered **500** — reporting a dependency that failed as a bug in this
service, the exact inversion the 502 arm exists to prevent. `DownstreamClient` now maps both to
`DownstreamServiceException`.

**Values.** Attempt timeout 10s (O15's bound) · total timeout 35s, sized for three attempts plus the
delays between them · two retries, constant 500ms rather than exponential, because the caller is
waiting synchronously and stock is held throughout · circuit breaker at 10 samples and a 50% failure
ratio, since Polly's default of 100 samples would mean the breaker never opens at this project's
traffic and a breaker that cannot trip is not one.

**What this does not do.** It does not make the contention 409 transparent. Stock's `xmin`-conflict
409 (D9) is a normal 4xx and is not retried, so the 40-way burst measurement in
`src/AgenticShop.Stock/docs/ARCHITECTURE.md` §7 is unchanged. Turning that into a transparent retry
needs either Stock to retry internally or its 409 causes to be distinguishable, and the shared error
contract forbids reading another service's `detail` to tell them apart (O9).

**Revisit.** Phase 2, when the outbox and saga replace synchronous placement — at which point the
outbound reserve is a published event with at-least-once delivery and an inbox, and per-request retry
exemption stops being the mechanism that keeps it safe. **Corrected 2026-12-02:** the outbox replaced
it (**O19**, **O20**); the saga did not exist and never arrived (**O22**). The condition is met by the
half that mattered — reserve is now a published event with an inbox, and the retry exemption went with
the synchronous call.

---

## O19 · The outbox, producer side only — **added 2026-10-23, Phase 2**

**Decision.** `outbox_messages` table, an `OutboxPublisher` hosted service that drains it, and an
`OrderPlaced` contract. The row is written inside the order's own `SaveChangesAsync`
(`OrderPlacer.WriteAsync`), so the order and the event commit together or not at all. **When this
landed nothing consumed the message**, and the synchronous reserve/confirm path was untouched — that
was Phase 2b, and both changed in one commit so the two reservation paths were never live at once.
**Both have since happened:** Stock's `OrderPlacedConsumer` (its **D16**) and this service's
`StockOutcomeConsumer` (**O20**) are registered, and the synchronous path is deleted.

**Why an outbox rather than publishing inline.** Publishing after the commit loses the event if the
process dies in between; publishing before it can announce an order that never committed. Neither
ordering is safe, and there is no way to make a broker participate in a PostgreSQL transaction. The
row is what removes the choice: commit it with the order, publish it afterwards, and a crash leaves
an unpublished row instead of a lost or phantom event. This is the dual-write problem, and the outbox
is deferred infrastructure that a broker finally justified.

**Why the message id is the outbox row's id, not the order's.** A consumer's inbox deduplicates on
message identity. Keyed on the order id it would collide the moment a second event type exists for
one order — `OrderConfirmed`, `OrderCancelled` — and two different messages would look like one
delivery. The row id is also what the AMQP `messageId` property carries, set from the same value as
the payload field so the two cannot disagree. This is the decision `docs/ROADMAP.md` calls cheap now
and expensive to retrofit.

**Why the traceparent is a column.** The correlation id is the W3C trace id and ASP.NET Core makes it
ambient per request, but the publisher is a background loop with no request and therefore no
`Activity`. Captured at write time — the last moment there is a request to capture from — and put
back onto the message as a `traceparent` header. Without it the trace stops at the broker and the
consumer's work is an orphan tree. There is no AMQP instrumentation to do this the way the
`HttpClient` pipeline does it for the downstream calls, so it is explicit.

**Why publisher confirms are on.** Without them a successful `BasicPublishAsync` only proves the
bytes reached the socket, so a broker that dies before persisting would leave the row marked
published and the event gone — the outbox would have traded a dual-write bug for a quieter version of
itself. With them the call throws `PublishException` on a nack and the row stays unpublished.

**Why `mandatory` was false, temporarily — flipped to `true` 2026-10-23.** Nothing bound a queue to
the exchange until 2b, so a mandatory publish would have returned as `basic.return`, surfaced as
`PublishException`, and left the row to be retried forever. Messages published then were accepted and
discarded. 2b bound the queues and flipped the flag, where it earns its keep by turning a missing
binding into a loud failure. Recorded in `../../../docs/KNOWN-ISSUES.md` because a flag whose correct
value depends on a later increment is exactly what gets forgotten — and the cost of the flip is
recorded there too: while a consumer is down its queue is unbound, so every publish returns and the
producer's outbox backs up until it comes back.

**Why only `Confirmed` published, temporarily — inverted 2026-10-23.** Reservation had already
happened synchronously by the time `WriteAsync` ran, so a `Failed` order was never placed and a
`PartiallyConfirmed` one already held stock a consumer must not reserve twice. Reservation has now
moved behind the event and the rule inverted as predicted: the row is written `Pending` at acceptance
and the outcome consumer settles it. What survived is the contract and the row's place in the
transaction; what did not is the `if` around it. One correction to the prediction: it is the outcome
consumer that decides, not a saga — and the saga was removed from the plan rather than left unbuilt
(**O22**).

**Topology ownership.** Ordering declares the exchange; the consumer declares its own queue and binds
it. Ordering stays ignorant of who is listening, which is what lets a second consumer subscribe to
`order.*` later without a change here. The exchange is durable and the messages persistent, so
neither a broker restart nor a slow consumer loses an event.

**Why the broker URL is read per connection attempt.** Ordering's readiness probe once built its
target `Uri` at registration and froze `appsettings.Development.json`, so a test host's override never
applied — and the test passed because nothing was listening. Same trap, same fix.

**Verified.** Full suite **536/536**. The delivery path is proven against a real broker rather than a
fake: `OutboxPublisherTests` starts a `rabbitmq:4-alpine` container, binds a queue, places an order
over HTTP and asserts the message that arrives — payload fields, `messageId` matching the row id, the
`traceparent` header carrying the same trace id as the response's `X-Correlation-Id`, persistent
delivery mode — and then that the row is marked published. End to end through compose: exchange
declared `topic`/`durable`, and a real placement produced a row published **136 ms** after it was
written. The row-level assertions live in a separate broker-less collection on purpose: asserting
"still unpublished" against a reachable broker would be a race with the background loop.

**What it did not do — the state when this landed, 2026-10-23.** No consumer, no inbox, no saga, no
dead-letter queue, no retry policy on the message. Reservation was still synchronous, so a placement
behaved exactly as it did before this decision — which is what kept all 78 pre-existing Ordering
integration tests passing unchanged.

**Revised 2026-10-23, the flip — the first two of those arrived.** Stock's `OrderPlacedConsumer`
(**D16**) and this service's `StockOutcomeConsumer` (**O20**) are both registered, and each writes its
`InboxMessage` in the same `SaveChangesAsync` as the state that row records. Reservation is no longer
synchronous: the reserve and confirm calls are deleted and the order row is written `Pending` at
acceptance. A retry policy on the message is still absent, and so was a dead-letter queue at the time —
**O21** built both services' DLQs since, so of the three only the saga remains unaccounted for, and it
is removed rather than pending (**O22**). The rest of the paragraph above stands as history.

**Revisit.** Phase 2b — **done 2026-10-23**: the emission point moved to the acceptance write,
`mandatory` is `true` on both publishers, the consumer-side inbox exists, and the synchronous reserve
is deleted. **Still open**, Phase 3 retention: rows are never deleted, so the table grows without
bound.

---

## O20 · The outcome consumer, and an inbox that exists for observability rather than correctness

**Added 2026-10-23, Phase 2b-ii.**

**Decision.** `StockOutcomeConsumer` binds `ordering.stock-outcomes` to Stock's exchange on
`stock.committed` and `stock.reservation-rejected`, and settles the order the event answers:
`Pending → Confirmed` on a hold, `Pending → Failed` on a refusal. The transition and an
`InboxMessage` row commit in one `SaveChangesAsync`.

**Revised 2026-10-23, the flip — it is registered now.** `Program.cs` starts
`AddHostedService<StockOutcomeConsumer>()`, and the synchronous placement path that decided every
order's status is deleted. The rest of this entry stands.

**Why it was unwired when written.** The synchronous placement path still decided every order's
status, and two writers of one status would contradict each other — the last to save wins, and which
that is depends on timing. The increment that registered this consumer also deleted the synchronous
reserve and moved `OrderPlaced` emission to before reservation, so there was no state in between where
both were live. That is what happened.

**Why the transition is binary.** Stock holds every line of an order or none of them (its D16), so an
outcome is `StockCommitted` or `StockReservationRejected` and never a mixture. **This is why O14's
confirm-phase policy has no equivalent here.** O14 exists to classify partial outcomes — including the
"some confirmed and cannot be undone" case that produces `PartiallyConfirmed` — and the event path
cannot reach that state. `PartiallyConfirmed` stays in the enum and the CHECK constraint because rows
written by the synchronous path carry it, but nothing on this path writes one. **The synchronous path
is now deleted, so O14 is historical rather than merely unreached.**

**Why the inbox, when it is not what makes redelivery safe.** This is the part worth stating plainly,
because Stock's inbox *is* load-bearing for correctness and copying its justification across would
have produced a plausible sentence and a wrong one. Here `TransitionTo` only fires from `Pending`, so
a redelivered `StockCommitted` finds a terminal order and changes nothing — the domain already refuses
the double settlement.

What the inbox buys is the ability to **distinguish two situations that otherwise look identical**. A
consumer that finds an already-settled order is looking at either a redelivery of the message that
settled it, or a *different* message for the same order — which would mean Stock published two
outcomes for one `OrderPlaced`. The first is ordinary at-least-once behaviour and logs at
`Information`; the second is a producer bug and logs at `Error`. Without the inbox both present as "an
event arrived and the order was already terminal", and §4.7's severity split — which is load-bearing
throughout this repository — cannot be honoured. So the justification is observability, not
correctness, and `AContradictorySecondOutcomeForASettledOrderChangesNothing` asserts the row that
makes the distinction possible is absent for the message that was refused.

**Why `xmin`'s first real use is here.** Two deliveries of *different* messages racing on one order row
are separated by the concurrency token, not by the inbox: the loser gets a
`DbUpdateConcurrencyException`, requeues once, and then finds the order terminal with no inbox row of
its own. That sequence is what turns a silent overwrite into a logged contradiction. See the revision
note on **O13**.

**Why tests seed `Pending` orders straight into the database — convenient now, not necessary.** When
this was written `POST /orders` could not produce one: the synchronous path settled an order before it
saved one, so seeding through the API would have meant testing the consumer against a state production
could not reach. **The flip removed that reason.** `OrderPlacer.WriteAsync` now writes `Pending` at
acceptance, so the API produces exactly the state these tests need. The fixture still calls
`Order.Create` and saves through a scope, which keeps the domain's own guards running and isolates the
consumer under test from the placement path — no Catalog fake to script and no idempotency claim to
satisfy. Convenient rather than necessary, which is the reverse of what this paragraph used to say.

**Why the tests use a canary rather than a timeout.** Two of them assert that a delivery was *ignored*,
and "sleep three seconds then check" passes for the wrong reason on a slow machine. Each instead
publishes a second, distinct outcome afterwards and waits on that: with `prefetchCount` 1 and serial
dispatch, if the later delivery was processed then every delivery before it was too. The assertion is
about a completed state rather than an elapsed duration.

**Accepted residual: a stranded order stays `Pending` forever.** If Stock never publishes an outcome —
which it does not when it loses the `stock_items` concurrency race twice and dead-letters the
`OrderPlaced` (its **D17**) — Ordering never hears it. The message is now kept rather than discarded, but
nothing replays it, so the order still waits. Resolving that needs a timeout or a poller, and this
repository has no scheduling machinery; the reservation-expiry worker is Phase 3. Recorded in
`../../../docs/KNOWN-ISSUES.md`, along with the query that finds such an order.

**Revised 2026-12-02.** Stock's dead-letter queue now has a bounded replay worker (its **D18**), so the
dead-lettered-`OrderPlaced` cause above self-heals within its bounds. An outcome dead-lettered here
(**O21**) is likewise replayed now (**O23**). What remains is the outcome lost in transit with no
dead-lettered evidence anywhere — now re-offered by the timeout worker (**O24**), within its bounds.

**Verified.** Full suite **552/552**, Ordering's integration project 94 (87 before this decision). The
messaging tests run against a real `rabbitmq:4-alpine` container: a published `StockCommitted` settles a
seeded `Pending` order to `Confirmed` with `UpdatedAtUtc` set and one inbox row; a
`StockReservationRejected` settles it to `Failed`; a redelivery leaves both the status and the
timestamp untouched and adds no row. `StockEventContractTests` pins the wire format from the other
direction — the field names are the ones Stock's own suite asserts its serializer produces, so the two
services hold independent assertions on one format rather than a shared fixture neither can see.

**What it does not do** *(as written — see the revision below)*. No saga, no compensation, no
`OrderPlaced` emission change, no API change, and no reconciliation of `StockCommitted.Lines` against
the order's own lines. `POST /orders` still answers 201 with a terminal status.

### Revised 2026-10-23, Phase 2b-iii — everything the "Revisit" list named is done

This consumer is registered in `Program.cs`, `OrderPlaced` is emitted before any reservation exists,
the order is written `Pending`, the synchronous reserve and confirm are deleted, both publishers'
`mandatory` is `true`, and `POST /orders` answers 202. The only item from "What it does not do" that
survives is the line reconciliation, still absent and still listed in `../../../docs/KNOWN-ISSUES.md`.

Four things about the flip were not in that list and are worth recording here rather than only in the
commit:

- **The idempotency replay changed meaning.** It used to replay the recorded status verbatim; it now
  derives it from the order's current state — 202 while `Pending`, 200 once settled. Replaying a
  recorded 202 would keep telling a client that work is in flight after it finished. What the key still
  guarantees exactly is that a retry places nothing, which is the part that was always load-bearing.
  **O17's stored status code is now a constant 202 and is no longer read**; dropping the column is a
  schema change left to the cleanup.
- **Stock left the readiness check.** Ordering makes no synchronous call to it, so a Stock outage must
  not make Ordering report itself unready — it can still accept orders and the outbox buffers the
  events. `OrderApiTests` now asserts Stock's *absence* from `/health/ready`, because a check that
  quietly came back would re-couple the two services' availability. The broker is not checked at all
  yet: with an outbox a broker outage is degraded rather than down, so which endpoint it belongs on is
  a real question rather than an obvious one.
- **Entries this flip superseded, listed together because one change superseded all of them:** **O9**
  (ambiguous failures resolved by a read) — there is no read; **O10** (never release a `Confirmed`
  reservation) — Ordering releases nothing; **O14** (confirm-phase policy) — there is no confirm phase,
  and `PartiallyConfirmed` is unreachable from the event path; **O16** (fail fast and compensate) —
  there is nothing to compensate, because Stock takes every line or none; **O18**'s reserve-retry
  exemption — there is no reserve call. Each still described code that existed at the time, because
  Stock's HTTP reservation endpoints and Ordering's `IStockClient` were deliberately left for the
  cleanup commit rather than deleted inside the behavioural flip. **That code is now deleted and each
  of the five carries its own superseded marker**, so the list here is the summary and the entries are
  the authority.
- **Verified end to end through compose**, which is the only place all three services and the broker
  meet and no test covers: 202 with `status: Pending`, then `Confirmed` on a poll, `quantity_on_hand`
  10 → 7 with `reserved` back to 0, one inbox row and one drained outbox row on each side, and a
  repeated idempotency key answering 200 with the same order id.

---

## O21 · A dead-letter queue for outcomes, and the routing-key override it needs

**Added 2026-12-02, Phase 2.**

**Decision.** `ordering.stock-outcomes.dlq`, durable and consumer-owned. The work queue carries
`x-dead-letter-exchange: ""` and `x-dead-letter-routing-key: "ordering.stock-outcomes.dlq"`, and the five
paths that cannot settle a delivery nack with `requeue: false`. Same shape as Stock's **D17**, which
landed first as the reference.

**Why this half mattered more.** By the time a `StockCommitted` exists the units have left Stock's
`quantity_on_hand`. Acknowledging it away left goods shipped against an order that stays `Pending`
forever, with nothing on either side naming the order. Two of the five paths are about evidence rather
than processing: an outcome for an order that does not exist means one of the two writers is broken, and a
*different* message for an already-settled order means Stock published twice. Both used to vanish into a
log line.

**The split that is easy to get wrong.** Inside `if (order.IsTerminal)` two cases sit adjacent and differ
only by the inbox lookup: a redelivery whose id is in the inbox is **acknowledged** as recognised work, a
different id is **dead-lettered** as a producer bug. A nack on the wrong side parks answered work where an
operator might replay it. `ARedeliveredOutcomeIsAcknowledgedRatherThanDeadLettered` protects that split,
and its inbox assertions are scoped per message id because the canary writes a row of its own.

**Why the routing-key override is required, not cosmetic.** The default exchange routes by queue name.
Without the override the dead-lettered message keeps `stock.committed` and is routed to a queue of that
name, which does not exist — so the broker drops it, restoring the exact loss this queue exists to
prevent. The cost is that the delivery arrives named after the DLQ; the original key survives in the
broker's `x-death` header, which `AnOutcomeForAnOrderThatDoesNotExistIsDeadLettered` asserts. Keeping the
key on the delivery itself would need a declared dead-letter exchange, which is the topology this
increment deliberately did not build.

**What it does not do.** No replay, no pruning, no retry backoff, no saga. A dead-lettered outcome still
leaves its order `Pending` until a human republishes the body; a worker is Phase 3, and a TTL or max length
would discard what the queue exists to keep.

**Revised 2026-12-02, the same day.** The replay worker arrived — **O23**. A dead-lettered outcome is now
republished within bounded attempts and a minimum age. Pruning remains absent: an exhausted delivery
rotates forever, which keeps the retention residual live.

**Verified.** Ordering's integration project 75 → 80. The conservation test publishes five messages — two
valid settlements, one malformed body, one outcome for a missing order, one canary — and asserts
`inbox.Count + deadLetters == 5`, with the split exactly 3 and 2. That split is pinnable because the test
is sequential and deterministic; §6's inequality rule governs races, not a fixed script.

---

## O22 · No saga: the design has one step, not several

**Added 2026-12-02, at the close of Phase 2.**

**Decision.** The saga / process manager is removed from `docs/ROADMAP.md` rather than deferred to a
later phase, and is not to be added. A scope decision, not a deferral: the item's subject is gone, not
postponed.

**Context.** The bullet was written in Phase 0, when placement reserved synchronously line by line,
confirmed each hold, and reconciled ambiguous failures with a read. That shape had several steps, a
partial outcome (`PartiallyConfirmed`), and a compensation path that could itself fail. A saga was the
right answer to it, and the bullet correctly listed its prerequisites: the outbox table,
`UpdatedAtUtc`, and a live `xmin` on `Order`.

**Why it lost its subject.** All three prerequisites landed, and the thing they were prerequisites for
did not survive:

- *Owning the lifecycle.* Stock takes every line of an order or none and answers with a single outcome,
  so placement writes `Pending` and `StockOutcomeConsumer` settles it. One step — nothing to
  orchestrate.
- *Compensation.* An all-or-nothing hold has no partial state to undo. `StockItem.ReleaseReservation`
  and the `Released` status are kept for a cancellation conversation that has not happened, and are
  unreachable from this path (Stock **D16**'s revision).
- *Driving `PartiallyConfirmed` to a resolved state.* Unreachable from the event path, and terminal by
  design: a `Confirmed` reservation cannot be released (Stock **D3**, **O10**). There is no state to
  drive it to.

**What is left is not a saga.** An order accepted and never settled needs a timeout or a poller, and a
dead-lettered delivery needs something to replay it. Both are scheduling machinery — Phase 3's
reservation-expiry worker, and the same reason retry policies and DLQ retention were not bundled into
the dead-letter increment (**O21**).

**Revised 2026-12-02.** The replay half arrived as **O23** and the timeout half as **O24** (on Stock's
**D19** idempotency). Neither is a saga: both are single-step scheduling machinery.

**What would re-earn it.** A second step. Payment is the obvious one: an order that must reserve stock
*and* take payment has a partial outcome again, and compensation becomes real. Payment is declined and
is not on the roadmap, so nothing currently planned reintroduces the subject. If it arrives, this is
the decision to revisit — not O14, whose confirm-phase policy table describes a shape that no longer
exists at all.

**The lesson worth keeping.** A prerequisite list can be fully satisfied while the thing it was a
prerequisite for disappears. "Are the prerequisites done?" is not the same question as "does the
problem still exist?", and the second is the one this repository's ordering principle actually asks.

---

## O23 · The replay worker, replicated — and what Ordering's copy changes

**Added 2026-12-02, Phase 3.**

**Decision.** `DeadLetterReplay` is Stock's **D18** worker copied into Ordering, per the reference
rule: the same worker-owned `x-replay-count` header, the same batch of 20 taken with `BasicGet`, the
same rotation to the queue's tail, the same three required bounds validated at startup, the same
publish-before-ack. It polls `ordering.stock-outcomes.dlq` and republishes to the exchange and routing
key the broker's `x-death` names — here Stock's `agenticshop.stock`, with the routing key deciding
whether the outcome reads as a commit or a rejection. The preserved AMQP `MessageId` is what keeps the
inbox dedup intact: a replay is the same outcome offered again, not a new one.

**Why a copy rather than shared infrastructure.** The reason the outbox and the consumers are
per-service: extracting into `AgenticShop.Shared` would widen what that assembly may hold, and the
integration assemblies must not reference each other. What keeps the copies honest is each service's
suite asserting the same property list against its own.

**What differs from Stock's copy, and why.**

- *The origin is another service's exchange.* A replayed outcome re-enters through the same binding
  Stock's outbox uses, so the routing key — not the payload's shape — classifies it. Stock's copy
  replays to its own exchange; this one replays to a foreign one, and both are correct because the
  origin is read from the broker rather than assumed.
- *The canaries differ in kind.* Stock makes a message eligible-but-unsatisfiable with inventory;
  Ordering has no stock table, so a canary is a valid `StockCommitted` for a seeded `Pending` order.
  The bound tests assert the skipped order stays `Pending` with `UpdatedAtUtc` null — the domain-side
  evidence Stock's reservation assertion provides.
- *The attempt-limit liveness signal is a count-bearing return, not an inbox row.* The probe names a
  nonexistent order, which the consumer's missing-order path dead-letters straight back, so the replay
  round trip is observable in the queue itself. The probe is injected first and without a count, so the
  predicate can only turn true once the worker has replayed it off the head.
- *"Failed twice" is verified, not copied.* The consumer requeues an xmin conflict once before
  dead-lettering, exactly as Stock's does — checked against `StockOutcomeConsumer` rather than assumed
  from the reference, because the first draft of the config comment said "once" and was wrong.

**The measurements are broker facts, taken once.** D18's probe against a real RabbitMQ 4 showed
`x-death.count` stays at 1 across a manual republish and a second real dead-lettering, that `time`
arrives as `AmqpTimestamp`, that a crafted entry whose `queue` does not match is replaced, and that an
arbitrary header survives as `Int64`. None of that is service-specific, so it is not re-measured here;
`AReplayIncrementsTheWorkerCountAndNotTheBrokersCount` pins both counters against this service's own
real dead-lettering all the same.

**What it does not do.** No pruning — an exhausted delivery rotates forever, the retention residual
O21 records. No timeout for an outcome lost in transit with no dead-lettered evidence anywhere: that
is the reservation-expiry worker, still open, and it needs Stock order-level idempotency first. No
change to the consumer's one bounded requeue.

**Revised 2026-12-02, the same day.** The timeout worker arrived — **O24**, on Stock's **D19**. An
outcome lost in transit with no dead-lettered evidence is now re-offered, bounded. Pruning remains open.

**Known test gap, carried over deliberately.** `ARotationPreservesTheMessageAndItsHeadersAcrossPasses`
performs the rotation itself rather than starting the worker — the same gap D18 records for Stock.
Parity of the property list is the point; closing it in one copy and not the other would make the two
suites assert different things.

**Verified.** Full suite **543 passing** (Ordering 148 unit + 88 integration; Stock 94 + 56; the rest
unchanged), build 0 errors 0 warnings under `TreatWarningsAsErrors`. The seven replay tests run against
a real `rabbitmq:4-alpine` container; twelve unit tests pin the startup validation, including one that
reads the shipped `appsettings.json`. `OrderingApiFactory` strips all three hosted services and the API
collection's isolation guard names the replay loop as well.

---

## O24 · The order-timeout worker: re-offer the stranded order the replay workers cannot see

**Added 2026-12-02, Phase 3. Built on Stock's D19.**

**Decision.** `OrderTimeoutWorker` re-offers an order that is still `Pending`, has never changed state
(`UpdatedAtUtc IS NULL`), sits below `MaxReoffers`, and was placed more than
`TimeoutSeconds * (ReofferCount + 1)` ago. Each re-offer writes a fresh `OrderPlaced` outbox row under
a **new message id** and calls `Order.RecordReoffer()`, in one `SaveChangesAsync`. One new column,
`orders.reoffer_count` (int, default 0, CHECK >= 0), carries both the bound and the spacing term, so
the attempts fall at T, 2T, 3T after placement and then stop. Config `OrderTimeout:IntervalSeconds`,
`TimeoutSeconds`, `MaxReoffers` is required and validated at startup; defaults 30 / 300 / 3. Migration
`AddOrderReofferCount`.

**Why it exists — the residual O21/O23 cannot reach.** The outbox guarantees Ordering wrote the event;
the consumer's nack path guarantees a delivery it *received* and could not settle lands in the
dead-letter queue; the replay worker (O23) advances those. But an outcome lost in transit — between
Stock's publisher and Ordering's consumer, with no dead letter on either side — leaves nothing to
inspect. The order stays `Pending`, `UpdatedAtUtc` null, and every mechanism keyed on a dead letter is
silent because there is no dead letter. This loop works from the database alone, the only place that
stranding is visible.

**Why a new message id, and why it is safe.** The original outcome may have been lost, so the re-offer
must not be swallowed by Stock's inbox dedup — a fresh id gets it past. Stock's **D19** catch arm makes
that safe: if Stock already committed, the new delivery collides with the existing holds' unique
constraint and `RecoverExistingHoldsAsync` republishes `StockCommitted` without moving a counter; if
Stock never processed it, the delivery is handled as a normal first offer. Either way the order gets
answered and stock is never taken twice.

**Why age multiples with one column.** A second column storing the last re-offer time would carry the
same information less directly: T, 2T, 3T is what a fixed per-order interval produces anyway, expressed
with one integer. The count is the worker's own, like the replay worker's `x-replay-count` (O23) — not
borrowed from the broker. A young order is not a failure waiting to be retried; its fulfilment may still
arrive normally, and re-offering early would spend broker traffic on a race nobody needs to force.

**`UpdatedAtUtc` is deliberately untouched.** `RecordReoffer` guards `Status == Pending` and increments
the count without stamping `UpdatedAtUtc`, because that column means "settled or otherwise changed
state" and the eligibility query reads its null as "still waiting". Stamping it would end the order's
eligibility after its first re-offer and turn a bounded backstop into a single-shot one.

**Outbox, not a direct publish.** Routing the re-offer through `OutboxPublisher` buys the whole outbox
guarantee — atomicity with the count, retry across a broker outage — for free. The worker touches only
the database. `xmin` on `Order` guards the concurrent settlement: a conflict means the outcome consumer
won, which is the good outcome, so the pass skips it. The pass query is a loose SQL superset (older than
one T); the exact age-multiple is re-checked per order in a fresh scope, because `AddSeconds` with a
column-dependent argument may not translate.

**Accepted residual.** A delayed original outcome arriving *after* a re-offer settled the order is a
different message id on a terminal order, which O21's producer-bug split dead-letters; the replay worker
then rotates it within its bounds. Rare, bounded, inspectable — the ambiguity a timeout cannot resolve.
After `MaxReoffers` an unanswerable order stays `Pending` for an operator, findable by
`status = 'Pending' AND updated_at_utc IS NULL`.

**Verified.** Ordering 166 unit + 93 integration (five worker tests, settings validation, domain guard);
full suite **570 passing**, build 0 errors 0 warnings; `dotnet ef migrations has-pending-model-changes`
reports no drift. `ContractSchemaAlignmentTests` unaffected by the new column.

## O25 · The customer on the order, and the idempotency key that belongs to them — **added 2026-12-17, Task 2**

**Context.** The owner lifted the authentication deferral (`docs/tasks/02-authentication.md`). Cognito
issues tokens; JWT bearer is configured once in Shared (`ServiceAuthentication`). Ordering's part: an
order needs an owner, and the idempotency key — whose whole job is "the same request twice places
once" — must not become a channel between customers.

**Decision.** `Order.CustomerId` is the token's `sub`, set once in `Order.Create` and guarded like
every other argument (required, ≤ `CustomerIdMaxLength` = 128). The endpoint reads it from
`ClaimsPrincipal`, never from the body; a valid token with no `sub` is 401. `GET /orders/{id}` filters
on id **and** customer in one query: another customer's order answers **404, not 403** — a 403 would
confirm the order exists, which is exactly what ownership hides.

`OrderIdempotencyKey` gains `CustomerId`, and the primary key becomes `(customer_id, key)` under the
**unchanged** name `pk_order_idempotency_keys` — the handler branches on that name, and renaming it
would silently turn a lost race into a generic conflict. The replay lookup and the claim both carry
the customer: the same key text from two customers is two claims and two orders; the same customer
repeating their key still replays their own order. The parallel same-key guarantee is untouched —
the race is now per `(customer, key)`, which is the same race with a narrower scope.

**Migration `AddCustomerOwnership`.** Both columns arrive nullable with a `legacy-unowned` default
that backfills existing rows, are tightened to NOT NULL, and the default is dropped in the same
migration — the database has no default afterwards, and the model declares none. An INSERT that
forgot the column fails rather than silently writing an unowned row. The PK is dropped and re-added;
no row is lost, because `(legacy-unowned, key)` is unique wherever `(key)` was. A test seeds rows at
the previous migration and proves they survive with the sentinel.

**What the customer does not reach.** `OrderResponse` carries no `CustomerId`, and neither does
`OrderPlaced` or any outcome: Stock has no use for it, and echoing it would hand the identifier to
anyone who could guess an order id. The RabbitMQ contracts are byte-identical to before.

**Verified.** Ordering 178 unit + 111 integration; full suite **642 passing**, build 0 errors 0
warnings; no model drift. Ownership tests cover the 404, the two-customer key, the missing `sub`, and
the migration's row preservation.

## Not in the approval list, decided during implementation

- **Refusals are values and faults are exceptions** in both clients, so the placement path never has
  to inspect a status code to know whether the caller or a dependency is at fault. An unexpected 4xx
  from downstream is treated as *our* bug — `InvalidOperationException` → 500 — because answering 502
  would blame the other service for a contract we violated.
- **`DownstreamServiceException` never names the service in a response body.** The name is a typed
  property for the log line; disclosing dependencies to a caller discloses internal topology.
  `ADownstreamFailure_DoesNotNameTheServiceThatFailed` pins it, and
  `ADownstreamFailureStillLogsWhichServiceFailed` pins the other half.
- **`OrderLine` carries no timestamps.** It is write-once and part of an aggregate that has one clock.
  `ALineHasNoIdentityOrTimestampOfItsOwn` asserts the absence, so adding one is a decision rather
  than a drift.
- **`OrderResponse` sorts its lines.** An `Include` carries no ordering guarantee, and a response
  whose lines shuffle between two reads of the same order is harder to test and harder to read.
- **`CorrelationIdPropagatingHandler` was deleted rather than kept alongside tracing.** It forwarded
  `X-Correlation-Id` outbound; once the correlation id became the trace id, the HttpClient
  instrumentation injects `traceparent` and nothing reads the header it was sending. One lesson from it
  survives the code: `TryAddWithoutValidation` *appends* to a header that already exists rather than
  leaving it alone, so a `DelegatingHandler` — which sits in a pipeline it does not own — has to check
  before it adds, or a request built with its own value goes out with two.
- **Downstream base URLs are validated as absolute http/https at startup.** `Uri.TryCreate(...,
  UriKind.Absolute)` accepts `"localhost:5082"` — it reads `localhost` as the scheme — so the absolute
  check alone would pass a value that cannot reach anything. A test found this; the scheme check is the
  fix.
