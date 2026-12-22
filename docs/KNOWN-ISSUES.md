# Known issues — global

Issues that affect the repository, the build, the shared infrastructure, or more than one service.
Service-specific items live in `src/<Service>/docs/KNOWN-ISSUES.md`.

Open items are accepted residuals with a named owner phase — not a backlog to clear
opportunistically. Resolved items are kept because *what caught them* is the instructive part.

Severity: **High** would mislead or harm if replicated · **Medium** a correctness or
observability gap · **Low** hygiene · **Info** a trade-off worth knowing.

---

## Open

### Observability

**`Microsoft.EntityFrameworkCore.Database.Command[20102]` logs at Error for a handled 409.**
*Resolved 2026-10-04.* All three services silence the category with a `Fatal` level override.

**The documented diagnosis was wrong, and the correction matters more than the fix.** This entry
claimed that "category-level filtering cannot distinguish handled from unhandled failures — only a
filter inspecting the exception can." It cannot. A Serilog `ILogEventFilter` was written to do
exactly that, its tests passed, and a live duplicate-SKU 409 still logged at Error — because
**EF Core attaches no exception to this event at all**. It logs from inside `RelationalCommand` and
rethrows separately, so the entry carries the SQL text and nothing else. Verified by reading the
real log line; the rendered `{Exception}` segment was empty.

Nothing else on the event distinguishes the cases either, and nothing could: EF writes the entry
before the handler has run, so whether the failure will be handled does not exist yet. The choice is
therefore binary — silence the category or keep a false Error on every duplicate key — and it was
silenced, extending the reasoning already accepted for `Microsoft.EntityFrameworkCore.Update`: only
the component that knows whether an error was handled should classify its severity.

**What that costs, stated plainly.** The literal SQL and parameter list for a genuine failure. Less
than the old text implied: the handler logs every failure at Error with the full exception chain, and
its `PostgresException` formatting already surfaces `SqlState` plus `table=`, `column=` and
`constraint=`. The old text also justified keeping the category by "diagnosing an EF translation
bug", but a translation failure throws before any command executes and is logged under
`Microsoft.EntityFrameworkCore.Query`, not here.

*Narrower than first thought.* In Stock's full verification run this category fired **once** — on
the deliberate duplicate reserve. The 55 `xmin` conflicts produced no SQL-level error at all,
because a zero-rows-affected `UPDATE` is not a SQL failure. So this affects unique and CHECK
violations, not concurrency conflicts — fewer lines than the `DbUpdateConcurrencyException` item
below, but each one a false alarm in the log an operator pages from.

**Validation rejections are not logged at all.** *Resolved 2026-10-04.*
`DataAnnotationValidationFilter` returns a result rather than throwing, so it never reaches the
handler; in a verified Catalog smoke run, 8 client-error responses produced 5 handler warnings and
the 3 validation ones were silent. All three services now run Serilog request logging, so each
rejected request produces one structured line carrying its status and path — the "sampled request
logging" this entry asked for, rather than a line per rejected field.

**Residual, accepted.** The line says *that* a request was rejected with 400 and where, not *which
field* failed. That detail is in the `ValidationProblemDetails` response body and is deliberately not
logged: a request with twenty bad fields would otherwise produce twenty lines, and the malformed
traffic this exists to reveal is exactly the traffic that would generate them. Distinguishing a
validation 400 from a handler 400 needs no extra field — the handler logs its own Warning, so a 400
with no accompanying Warning came from the filter.

**The 5xx log line says "Unhandled exception" even when the handler handled it.** *Low · observed
2026-10-04.* `ProblemDetailsExceptionHandler` splits severity on `statusCode >= 500`, so Ordering's
classified **502** for a dependency that failed is logged at Error with the message
`"Unhandled exception on POST /api/v1/orders"`. The level is right — a dependency being down is worth
paging on — but the wording contradicts it, and it is the only place in the repository where
"handled" and "5xx" come apart. Found by running Ordering against a dead Catalog and reading the
line; the same run corrected a draft of the Serilog decision that had assumed the handler logged a
502 at Warning.

Not changed, because the message is shared and three services' handler tests are built around the
current severity rules. The fix is one string — `"Unhandled exception"` to something like
`"Request failed with {StatusCode}"` — but it belongs with a look at invariant 4's wording in
`ARCHITECTURE.md` §4.7, which now states the split precisely rather than as handled-versus-unhandled.

**A ProblemDetails body carries the trace id twice.** *Info · observed 2026-10-04.* Since tracing
landed, an error body contains both `"correlationId":"<32 hex>"` — added by the shared handler — and
`"traceId":"00-<same 32 hex>-<span id>-01"`, added by `Results.Problem` from the ambient activity.
Same trace id, two formats, two member names.

Not a defect and not new information, but it is the kind of thing a client author will ask about, so
it is recorded rather than left to be discovered. Both existed by design: `correlationId` is this
repository's documented contract and predates tracing, `traceId` is framework behaviour that only
appears once an activity is *recorded* — which is why the body carried `correlationId` alone before
OpenTelemetry was registered, and why an earlier note claiming it "carries both today" was wrong at
the time it was written. Dropping `correlationId` would be a breaking change to a documented response
shape in exchange for removing a duplicate; if a collector is ever added and `traceId` becomes the
useful one to grep, revisiting is cheap.

**A polled health endpoint logs an Error per unhealthy check.** *Resolved 2026-10-22.* The
framework's `DefaultHealthCheckService` writes
`Health check database with status Unhealthy completed after 78ms with message 'null'` at **Error**.
While nothing polled, that appeared only when a person curled the endpoint, and the deferral was
explicit: the right level depends on a poll interval that did not exist yet. The `full` compose
profile supplied one — ten seconds — so `Microsoft.Extensions.Diagnostics.HealthChecks` is now
silenced in all three services, the same resolution the two EF categories got. Verified with
PostgreSQL stopped: three failed probes, three 503s in the access log with their durations, and no
framework Error line.

What the silence costs is narrower than the first draft of the justification claimed. It said Docker
retains the probe output, so `docker inspect` names the failing check; in fact the healthcheck runs
`curl -fsS`, and the `-f` that makes a 503 fail the probe also discards the body, so what is retained
is `curl: (22) The requested URL returned error: 503`. Which check failed is still one request away,
in the body of `/health`. Keeping `-f` is the right trade either way: without it a 503 exits 0 and
Docker counts an unhealthy service as a successful probe.

Note the `with message 'null'`: `AddDbContextCheck` leaves `Description` null and puts the exception in
`Exception`, which is why the response body carries neither. See `ARCHITECTURE.md` §4.10.

**`DbUpdateConcurrencyException` logs the least useful line under contention.** *Resolved
2026-10-04.* Each warning used to carry EF's full boilerplate including a documentation URL —
roughly 230 characters, and **55 of 144 log lines** in one verified Stock run. `DescribeForLog` was
never at fault: it walked the chain correctly and found nothing to walk to, because a
zero-rows-affected `UPDATE` is not a SQL error and there is no inner `PostgresException`. Contrast
the 2 unique violations, which logged `PostgresException 23505: duplicate key ...
(table=stock_reservations, constraint=ix_stock_reservations_order_id_stock_item_id)` — genuinely
diagnostic.

The deferral reason was that the fix belonged in **all three** handlers. That stopped being true when
the shared-library extraction landed: `Describe` now exists once, in
`AgenticShop.Shared/Errors/ProblemDetailsExceptionHandler.cs`, so the fix was one switch arm. It
emits `DbUpdateConcurrencyException: no rows updated, the concurrency token did not match`. Naming
the conflicting entities would be more useful still, but `Entries` can only be populated by real EF
internals, so that branch could not be tested without mocking EF Core — and an untested arm in the
shared error path is the one thing this file exists to prevent.
`AConcurrencyConflict_LogsOneConciseLineInsteadOfEFsBoilerplate` pins the result, in Stock alone,
because that is where the volume was measured.

### Testing

**Sequential state-machine tests do not prove concurrency safety.** *Info, but load-bearing.*
The measurements are in `ARCHITECTURE.md` §5.3 and they are unflattering: a sequential "confirm
twice → 409" test still passes with the `xmin` token deleted. Any new counter needs a parallel test.

**`ResetDatabaseAsync` truncates rows but does not reset sequences.** *Low.* Still irrelevant, and
now deliberately so: no service has an identity or sequence column, and `OrderNumber` was designed to
avoid needing one — it is derived from the order's immutable id and the placement date, so there is
no allocation to reset and no assertion on it can become order-dependent. See
`src/AgenticShop.Ordering/docs/DECISIONS.md` → O4. It will matter the moment anything else uses a
sequence. Applies to all three fixtures.

**No Testcontainers reuse.** *Low.* Each `dotnet test` starts a fresh container (~3–5s). Three
services now means **three** PostgreSQL containers concurrently whenever the whole solution is
tested, and the three projects run in parallel, so the peak is three at once alongside the compose
container. Worth knowing before CI.

**`coverlet.collector` is referenced but nothing consumes it.** *Low.* In all six test projects.
No coverage report, threshold or CI step. Either wire up `--collect:"XPlat Code Coverage"` or drop
the reference.

**`CatalogApiFixture.DisposeAsync` is not exception-safe.** *Low.* If `_factory.DisposeAsync()`
throws, `_postgres.DisposeAsync()` never runs and the container leaks until Ryuk reaps it. Wants a
`try/finally`. **`StockApiFixture` and `OrderingApiFixture` both have one** — fixed forward rather
than copied, so Catalog is now the only one of three without it. Recorded here rather than in a
service file because it is a divergence *between* services, and `AGENTS.md` §10 says a later
service's improvement should be carried back to the earlier one.

**Structural guards are duplicated per service, by design.** *Info.* The full inventory, and what
each service's `ContractSchemaAlignmentTests` actually covers, is in `ARCHITECTURE.md` §5.5.
Sharing them would require the test assemblies to reference each other, which is the coupling the
design avoids — so they are excluded from the Phase 1 shared-library extraction too.

### Cross-service consistency

**The confirm phase is gone, and with it both residuals this entry used to carry.** *Closed
2026-10-23.* Stock's `Confirmed` is still terminal (Stock decision D3) and confirming still decrements
`quantity_on_hand`, but nothing outside Stock confirms anything any more: Ordering no longer calls it,
and Stock's consumer reserves and confirms in one transaction. There is no part-way-through state, so
there is nothing to strand and nothing to undo — which is also why O14's classification table and
`PartiallyConfirmed` have no equivalent on the event path.

The two residuals, and what became of each:

- *A release that fails during compensation leaves the hold in place.* There is no compensation. An
  all-or-nothing hold has no partial state to release, and Ordering has no client left to release
  with.
- *If the Ordering process dies mid-confirm there is no order row at all.* This was the dual-write
  problem, and it is **closed rather than mitigated**: the order row is now written *first*, as
  `Pending`, in the same transaction as the `OrderPlaced` outbox row. A crash after that commit leaves
  an order that can still be fulfilled instead of stock committed against an order id that exists in
  neither database's queryable surface. Discovery no longer needs a cross-database query for
  reservation order ids with no matching order.

Neither could oversell, and neither can now: reserve and confirm are one transaction, so
`reserved <= quantity_on_hand` holds on every path including the failing ones. What replaced the old
exposure is a different and milder one — an order accepted and never settled — and it is listed under
Messaging below. The old shape lost a row entirely and was invisible without joining two databases;
the new one leaves a findable row that says exactly what is wrong.

### Messaging

**A poison outbox row blocks every row behind it.** *Medium.* `OutboxPublisher.PublishPendingAsync`
reads the oldest unpublished rows and iterates them in order, so the first row whose publish throws
aborts the whole batch and the loop starts again from the same head. A row that can never be published
— a misspelled exchange, a payload that overflows a column, an exchange deleted on the broker — stops
the outbox permanently, and the symptom is that *later* events go missing rather than that one is
stuck. In production the exchange is declared on connect so the ordinary causes cannot happen, which
is exactly why this was found by reasoning about a test rather than by a failure. Needs either a
per-row attempt count with a give-up threshold or per-row error isolation; both are small, neither is
written.

**A poison delivery is dead-lettered, not dropped.** *Resolved 2026-12-02 · Phase 2.* Both consumers now
nack with `requeue: false` on every path that cannot process a delivery, so the body lands in a
dead-letter queue intact instead of being acknowledged away: `stock.order-placed.dlq` (Stock **D17**,
three paths) and `ordering.stock-outcomes.dlq` (Ordering **O21**, five). Ordering's half was the worse
one — a discarded `StockCommitted` means the units have already left `quantity_on_hand` while the order
stays `Pending`, goods shipped against an order never confirmed. Two of its five paths are about evidence
rather than processing: an outcome for an order that does not exist, and a *different* message for an
already-settled one. Both used to hide which writer was broken.

Each work queue reaches its dead-letter queue through the **default exchange**
(`x-dead-letter-exchange: ""` with the queue name as the dead-letter routing key), so no dead-letter
exchange is declared or bound. **The routing-key override is required, not cosmetic:** the default
exchange routes by queue name, so leaving the original key would route the dead-lettered message to a
queue called `stock.committed` or `order.placed`, which does not exist, and the broker would drop it. The
original key survives in the broker's `x-death` header, which is what keeps a dead-lettered outcome
classifiable as a commit or a rejection; a test asserts it rather than assuming it.

**Queue arguments are immutable, so this needed a migration.** An existing queue declared without them
answers a redeclaration as `PRECONDITION_FAILED` and closes the channel, so the consumer crash-loops
against any broker whose volume predates the change — while the whole suite stays green, because
Testcontainers starts a fresh broker per collection. Both local queues held 0 messages and were deleted
with `rabbitmqctl delete_queue`; the arguments were then verified against the real broker, not only the
tests.

The original deferral's reasoning is kept because it explains the delay: nacking without a DLQ discards
the message anyway, requeueing loops forever filling the log, and `AGENTS.md` §8 deferred dead-letter
queues on the grounds that each "needs a consumer to be for". There are consumers now, so that reasoning
expired before the item was picked up.

**Neither dead-letter queue is pruned.** *Medium · Phase 3.* Both queues now have bounded replay
workers (Stock **D18**, Ordering **O23**): a dead-lettered delivery is republished under its original
message id, up to a configured attempt limit and minimum age, so the principal stranding causes
self-heal. What remains is retention: an exhausted delivery rotates forever, so the queue grows without
bound, exactly as `outbox_messages` does. A TTL or a max length would discard the deliveries this exists
to keep, so both are deliberately absent rather than overlooked. The silent loss — an outcome lost in
transit with no dead-lettered evidence — now has a resolver too, the order-timeout worker (**O24**);
what stays open is the order that exhausts its re-offer bound and waits for an operator, below.

**The double-loss and generic-fault dead-letter paths are not deterministically tested.** *Low.* Of
Stock's three paths only the malformed one is reached directly, and of Ordering's five only three
(malformed, missing order, contradiction). Provoking two consecutive `xmin` losses needs a seam in the
consumer, and the conservation assertions exercise those paths only in runs where a message actually
loses twice — in a run where none does, the dead-letter term is zero and the sum proves nothing vanished
rather than that the path ran. The same shape as the D15 residual: a rule whose guard cannot be aimed at
it reliably.

**Consumer spans are correlated but not exported.** *Low.* `OrderPlacedConsumer` creates an `Activity`
directly rather than through an `ActivitySource`, because `StartActivity` returns null when nothing is
listening and the source this would use is not registered with the tracer provider — and
`AgenticShop.Shared/Tracing` configures instrumentation for all three services, so a Stock-specific
source name does not belong there. The consequence is split: log lines carry the producer's trace id,
which is what makes a delivery grep-able end to end, but the span never reaches an OTLP collector, so
the consumer's work is absent from the trace tree. Fixing it means letting `AddServiceTracing` accept
per-service source names.

**The two publisher copies are guarded asymmetrically.** *Low.* Stock's suite asserts that an
unreachable broker does not stop the host, with a non-vacuity check that the hosted service is actually
registered — without it, "the host still answers" passes just as happily when the publisher was never
started. Ordering's suite proves delivery but not that property, so a regression which let an exception
escape `ExecuteAsync` would be caught in Stock and not in Ordering. The assembly boundary forbids one
test reading both implementations, so parity means two tests asserting the same list; only one list is
complete.

**An order whose outcome never arrives is re-offered, bounded — then it waits for an operator.** *Medium · Phase 3.* **This stopped
being hypothetical when the synchronous path was deleted**: every order is now written `Pending` and
depends on an outcome event to settle, so this is the live failure mode of the design rather than a
corner of it. If Stock's consumer cannot process a message — which it does after losing the
`stock_items` concurrency race twice — the delivery is now **dead-lettered rather than discarded**
(Stock **D17**), so the body survives and is replayable — and Stock's replay worker (**D18**) now does
replay it, within its bounds, so that cause self-heals. An outcome Ordering dead-letters (**O21**) is
likewise replayed now (**O23**). What still strands the order is an outcome lost in transit with no
dead-lettered evidence anywhere — and the order-timeout worker (**O24**) now re-offers exactly that
case: a fresh `OrderPlaced` under a new message id after an age-multiple threshold, which Stock's **D19**
catch arm answers without taking stock twice. It is bounded (`MaxReoffers`), so an order that cannot be
answered stops costing outbox rows and waits for an operator, findable by query (`status = 'Pending'`
and `updated_at_utc IS NULL`, which is why that column is nullable rather than defaulted to the placement
time). **What changed is which cases self-heal:** a dead-lettered delivery on either side is republished
within its bounds, and a silent loss is re-offered within its bound; only an order that exhausts both
still waits for a human. Note the asymmetry with the old residual this replaced: that one lost an order
row entirely and was invisible without a cross-database query, while this one leaves a findable row
that says exactly what is wrong.

**The outcome consumer trusts Stock's echo of the lines.** *Low.* `StockCommitted` carries the product
ids and quantities Stock held, and the consumer transitions the order without reconciling them against
the order's own lines. A mismatch — Stock held 2 of a line that asked for 3 — would settle the order as
`Confirmed` while under-fulfilled, and nothing would notice. It is only reachable through a bug in
Stock's consumer, which builds that list from the request lines verbatim and is tested against them,
so the exposure is small; the honest statement is that the check is absent rather than that the
mismatch is impossible. Reconciling costs a `Lines` include and a set comparison on every delivery.

### Data and API

**Unknown JSON fields are silently ignored.** *Info.* Verified in Catalog: `{"bogus":1}` returns
201. Framework behaviour, so it applies to every service. Good for forward compatibility, but a
client typo like `"prices": 5` is accepted and silently falls back to the default.

*Narrower and sharper between services than into them.* Ordering deserialises Catalog's product
response into a record it declares itself, with only the fields it reads. So a field Catalog *adds*
is harmless, and a field Catalog *renames* yields a default rather than an error — a product with no
name snapshotted onto an order line. That name case is now guarded two-sided: Catalog's
`ProductResponseContractTests` pins the camelCase names it emits and Ordering's
`CatalogProductContractTests` pins the names it reads, including that a renamed `Name` binds nothing
(`DECISIONS.md` → "Consumer-driven contract tests without a pact broker"). The messaging contracts are
guarded the same way. What remains unguarded is behavioural compatibility — the pairs pin field names
and casing, not meaning.

### Infrastructure

**`Directory.Build.targets` identifies services by the `/src/` path segment.** *Medium.*
Restructuring the repository silently disables the boundary guard. An alternative is a marker
property in each service `.csproj`, or a guard test asserting the target still exists.

**`ComposeConfigurationTests` matches compose text rather than parsing it.** *Low.* Reformatting
`docker-compose.yml` can break it. Chosen over taking a YAML parser dependency. Two styles are in use
and they break differently: most assertions are substring matches, but the loopback-port guard walks
each `ports:` block by **indentation**, because indentation is what separates a port mapping from the
similarly shaped `- ` entries under `volumes:`. Re-indenting a block therefore breaks that guard even
when every substring still matches, so a compose reformat needs the suite run rather than a diff read.

**`container_name: agenticshop-db` is hardcoded.** *Low.* Prevents running two stacks on one
machine — a second worktree, or a CI job alongside local development.

**`global.json` pins `11.0.100` with `rollForward: latestFeature`.** *Low.* Rejects a machine
that only has `10.x` or earlier. Deliberate for reproducibility, but it will surprise a new contributor.

**`CentralPackageTransitivePinningEnabled` is repo-wide.** *Info.* Any future `PackageVersion`
entry also overrides transitive versions of that package everywhere, so adding a direct reference
can silently shift a transitive dependency elsewhere. No longer confined to EF Core: Phase 2 added
`RabbitMQ.Client`, which pulls `System.IO.Pipelines` and `System.Threading.RateLimiting`. Adding it
raised no MSB3277 and the suite stayed green — but that was measured, not predicted, and the first
package that pulls something EF Core also pulls has not happened yet.

**The outbox never deletes a row.** *Medium · Phase 3.* `outbox_messages` grows without bound: one row
per placed order, marked published and then kept. Nothing prunes it. That is fine at this scale and
was deliberately not solved with a cleanup worker nothing has asked for — but it is a retention
decision deferred by omission rather than by choice, so it is recorded here instead of being left for
whoever first notices a slow query. Phase 3's data work is where it belongs.

**`mandatory: true` makes a consumer's downtime back up the producer's outbox.** *Info.* Both
publishers now publish as mandatory, which is correct — an event with no bound queue fails loudly
instead of vanishing, and before the flip it did vanish. The cost is the mirror image: while a
consumer is down its queue is unbound, so every publish returns as `basic.return`, surfaces as a
`PublishException`, and leaves its row unpublished. Combined with the head-of-line blocking above,
that means one unrouteable row holds up everything behind it until the consumer returns. Nothing is
lost and everything drains afterwards, which is the outbox doing its job; what it looks like from the
outside is a producer logging warnings for as long as its consumer is down.

**RabbitMQ 4 rejects a transient non-exclusive queue.** *Info.* Declaring one closes the channel with
`code=541 INTERNAL_ERROR — Feature 'transient_nonexcl_queues' is deprecated`. Found by a failing test
rather than by documentation, and 2b's consumer queue hits the same wall if it is declared
`durable: false` without also being `exclusive: true`. A durable queue is the right answer anyway for
a consumer that must not lose work between restarts.

**The broker's image tag is declared in three places.** *Info.* `docker-compose.yml` plus one
`TestRabbitMq.Image` per service that has a broker container — Ordering's and Stock's. Both services'
`ComposeConfigurationTests` fail if either diverges. Catalog has no copy and must not gain one: it has
no broker container, so a guard there would assert nothing and pass vacuously. Same arrangement as the
PostgreSQL tag, which is declared in four places and guarded three times.

**PostgreSQL image tag is declared in four places.** *Info.* `docker-compose.yml` plus one
`TestPostgreSql.Image` per integration project. All three `ComposeConfigurationTests` fail if they
diverge from compose, so drift is caught rather than silent — but it is four places to edit, and a
fifth with any future service.

**No CORS policy.** *Info.* Irrelevant for service-to-service; will block a browser admin UI.

**`AllowedHosts: "*"`, no HTTPS/HSTS.** *Info.* Correct for local Phase 0. Tighten before any
non-local deployment; both wait on a real domain, which §8 defers TLS termination until.

**Rate limiting left this entry 2026-12-22, and only at the front door.** *Info.* Task 7 put one
fixed window per resolved client IP in the gateway — 429 above it, `Retry-After`, `/health` exempt.
The three services still carry no limiter, so the NodePort side doors, `port-forward` and the
east-west hop stay unlimited **by design**: they never enter the gateway
(`DECISIONS.md` → "Rate limiting at the gateway: per-IP fixed window, explicit XFF trust"). It stops
being acceptable the moment a route into a service exists that is neither the front door nor trusted,
which is why this is a recorded residual rather than a closed one.

**`UserSecretsId` is declared but unused.** *Info.* All three services declare one;
`appsettings.Development.json` holds the local placeholder instead. It is documented in
`README.md` as the mechanism for anyone wanting different local values, which makes it meaningful
rather than decorative — but nothing enforces that.

**FluentAssertions 8.x licensing.** *Info.* Free for open-source, personal and educational use;
licensed above a revenue threshold commercially. Relevant if this becomes a portfolio piece
attached to commercial work. `Shouldly` (Apache-2.0) is the drop-in alternative.

### Deliberate, not defects

**Catalog-only conventions are not house style.** Soft delete, query filters and offset paging
belong to Catalog. Stock has none of them, and Ordering has none of them either — an order must never
vanish from a list, and there is no list to page. Details in
`src/AgenticShop.Catalog/docs/DECISIONS.md`.

---

## Resolved

Kept for the lesson, not the fix. These concern shared infrastructure or the repository itself;
service-specific findings are recorded with the service.

### An exact-count assertion hid a server fault behind a tally mismatch

`ParallelConfirmsOfOneReservationShipTheGoodsExactlyOnce` asserted `Count(409) == 9` **before** its
own no-5xx assertion. When one of ten parallel confirms came back as something other than 200 or 409,
the test failed with "found 8, expected 9" — naming the symptom and discarding the cause, because the
no-5xx assertion that would have identified it never ran. The exact count also contradicted
`AGENTS.md` §6 ("parallel assertions are **inequalities**, never exact success counts") and
`DECISIONS.md`, which rejects them as testing the scheduler rather than the design.

Fixed by reordering and by strengthening rather than relaxing: no-5xx first, then "every status is
either 200 or 409" (strictly stronger than a tally, since it also excludes 400/404/422), then
`Count(200) == 1` — the safety property that must never become an inequality. The same reordering was
applied to `AParallelBurstNeverOversells`, whose `(successes + conflicts) == 25` had the identical
hiding problem.

**Caught by:** a single failing full-solution run out of six. It did not reproduce in the five runs
that followed, which is exactly why the assertion order matters — an intermittent failure that
reports the wrong thing is indistinguishable from a flaky test, and gets retried until it goes green.
The fault behind it has since been reproduced on demand and explained, in the next entry. That the
strengthened assertion was still never the thing that found it is the point of both entries.

### The "unexplained 5xx" was a read-skew race, and the diagnosis on file was wrong

*Resolved 2026-10-23.* The open item recorded a single 5xx seen once under three-container load,
guessed at "most plausibly a PostgreSQL deadlock or serialisation failure", and noted that five
subsequent full-solution runs were clean.

It was a genuine, on-demand-reproducible 5xx path, and none of the three claims about it survived
contact with a load harness. Replaying the same two bursts against a live container produced
**7 × 500 in 10,000 parallel confirms and 6 × 500 in 10,000 parallel releases** — with the counters
correct in every one of those iterations, so safety was never at risk. The exception was:

```
System.InvalidOperationException: Cannot settle 4 unit(s): only 0 are reserved.
   at StockItem.RequireCoveredByReserved(Int32)          StockItem.cs:143
   at StockItem.ConfirmReservation(Int32)                StockItem.cs:115
   at ReservationEndpoints.SettleAsync(...)              ReservationEndpoints.cs:136
```

**There is no `PostgresException` anywhere in that chain.** `SettleAsync` read the reservation and
its stock item in two statements. Under READ COMMITTED each statement takes its own snapshot, so a
winner committing between them left the loser holding a stale `Pending` reservation next to a fresh
`Reserved = 0`. The state machine passed on the stale half, the counter guard threw on the fresh
half, and because it throws *before* `SaveChangesAsync` the `xmin` token never ran — the mechanism
whose whole job is to produce the 409 was bypassed entirely.

Each wrong claim is instructive in a different way:

- **Not a deadlock.** No lock-order inversion is reachable: a confirm holds the reservation and wants
  the item, and the only thing that holds the item — a reserve — inserts a *new* reservation row and
  never touches an existing one. No cycle. Tracing the lock order was enough to doubt the diagnosis;
  reading the log was enough to refute it.
- **Not rare, not load-dependent.** 0.07% of requests, on a single container, with no three-container
  load whatsoever. "It needs the parallel load of three Testcontainers plus the compose database to
  surface" was an inference from where it happened to be *noticed*, never a measurement.
- **"Five clean runs" was not evidence of absence.** One test × ten requests per run is a ~0.7% chance
  of seeing it. Five clean runs is the *expected* result, and it was read as exoneration.

The fix is one query — a LEFT JOIN reading both rows in one statement, hence one snapshot. The loser
now gets either the state machine's 409 or the `xmin` 409; there is no third outcome. Re-measured
afterwards: **0 × 500 across 45,000 requests** (10,000 confirms, 10,000 releases, 25,000 reserves)
with every invariant intact. `src/AgenticShop.Stock/docs/DECISIONS.md` → **D15**.

Reserve was immune throughout and measured 0 × 500 in 25,000 requests: one item read, and
`InsufficientStockException` is already classified as a 409. That asymmetry is itself confirmation
that the two-statement read was the cause.

**Caught by:** a throwaway load harness against a live container, reading `docker logs` for the
correlation id carried in each 500 body. Not by the suite — and it could not have been. At 7 in
10,000, a ten-request parallel burst sees this about once in a hundred runs, which is why the guard
is a **statement count** rather than a burst: `SettleReadAtomicityTests` asserts the settle path
issues exactly one SELECT naming both tables, and pins the mechanism instead of racing it. **A race
too rare to test is not a race too rare to guard.**

Also note what the harness itself got wrong first: the capture was wired by registering an
`IInterceptor` in the container, which EF Core did not pick up, so the guard recorded no SQL at all.
Only the test's own non-vacuity assertion turned that into a red build instead of a guard that passes
having matched nothing — the same failure mode `AGENTS.md` §10 warns about for reflection-based guards.

**What became of the fix, 2026-10-23.** `SettleAsync` was deleted with the rest of Stock's HTTP
reservation surface, so the LEFT JOIN above no longer exists and neither does `SettleReadAtomicityTests`
— a statement-count guard needs a request to count against, and the consumer has none. The rule is not
gone with them: `OrderPlacedConsumer.ReserveAsync` reads every stock item an order names in one
statement for exactly this reason. What was lost is the *automated* enforcement, so the rule is prose
again — the condition this entry was written to warn about. Tracked in
`src/AgenticShop.Stock/docs/KNOWN-ISSUES.md`. The stack trace above is kept unedited as the record of
what was diagnosed, including the file and line that no longer resolve.

### The rest, as an index

Each of these is fixed and its *mechanism* is documented where the code now lives. What is recorded
here and nowhere else is **what caught it** — which is the transferable part, because every one of
them shipped past a green test suite.

| Finding | Caught by | Mechanism now documented in |
|---|---|---|
| Minimal APIs never validated body DTOs → an 84-char SKU returned 500 | manual probing during review, **after** the suite reported green | `ARCHITECTURE.md` §4.6 |
| Four binding failures (malformed JSON, empty body, non-numeric body field, non-numeric **query** param) returned 500 | systematic probing of every error path | `DECISIONS.md` → `BadHttpRequestException` |
| Nested collections were never validated — the filter recursed by property, and `List<T>` reflects as `Count`/`Capacity` | designing a test case for two collection levels | `ARCHITECTURE.md` §4.6 |
| Integration tests ran against the developer's own database — **25 tests passed while truncating it** | an E2E smoke check finding a stray row, not the suite | `ARCHITECTURE.md` §5.4 |
| The service boundary was asserted in prose, not enforced — the bootstrap role was a superuser | running the claim instead of reading it | `ARCHITECTURE.md` §2.2 |
| PostgreSQL published on `0.0.0.0` with a committed superuser password | `docker port` during review | `DECISIONS.md` → loopback only |
| `ArgumentException.Message` leaked to clients as `detail`, live-observed as `price ('-5,00') … (Parameter 'price')` | reading an actual response body | `ARCHITECTURE.md` §4.7 invariant 3 |
| Handled rejections logged EF's "see the inner exception" wrapper instead of the `SqlState` | reading a real log line | `DECISIONS.md` → log the whole chain |
| A routine duplicate-key 409 emitted ~40 lines of Error-level stack trace | a task-notification log tail | `DECISIONS.md` → handler decides severity |
| `UseXminAsConcurrencyToken()` does not exist in Npgsql 10 or 11 | the compiler | `ARCHITECTURE.md` §4.3 |
| `UseSnakeCaseNamingConvention()` placement · no `JsonContentAs<T>()` · `HttpValidationProblemDetails` namespace · obsolete parameterless `PostgreSqlBuilder()` · inaccessible `ValidationProblemHttpResult` · read-only `PostgresException` fields | the compiler | `ARCHITECTURE.md` §5.4 |
| `dotnet run` silently overrides the environment; a smoke test ran migrations and crashed | a startup crash | `DECISIONS.md` → `launchSettings.json` |
| Cross-cutting code was copied into all three services (~500 lines each), so a fix to the skeleton had to be applied three times — and the copies had already drifted in their doc comments | the 2026-09-24 decision's own trigger, fired before the third copy was written | `DECISIONS.md` → shared infrastructure library |
| Moving `IRequestContract` into `AgenticShop.Shared` silently detached two structural guards from the DTOs they were meant to scan — `typeof(IRequestContract).Assembly` no longer named a service assembly, so `RequestContractCoverageTests` and `ContractSchemaAlignmentTests` would have matched nothing and passed | `TheCoverageCheckIsNotPassingVacuously`, during the extraction | `AGENTS.md` §10 |

Two patterns are worth more than any single row. **Not one of the original twelve was caught by the
test suite** — the suite was green for all of them, and only three surfaced mechanically at all (two
compiler errors and a startup crash); the other nine needed a human to read an actual response body,
log line, `docker port` output or stray database row, or to probe a path nobody had thought to assert
on.

The last row is the counter-example, and the more useful lesson: a guard that asserts its own
non-vacuity turned a *silent* hole into a red build at the exact moment it opened. That is why every
reflection-based guard here carries one.
