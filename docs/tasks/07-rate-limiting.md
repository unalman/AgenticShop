# Task 7: Rate limiting at the front door

The design below is decided. Implement it, verify it, report. If something here contradicts the code or
cannot work, stop and say so instead of choosing a different design.

## Rules for this task

- Read `AGENTS.md` (§2 gateway bullet, §8 gateway paragraph), `docs/DECISIONS.md` → "A YARP gateway:
  pass-through, one ingress rule, no-dependency health", `src/AgenticShop.Gateway/` (Program.cs,
  appsettings.json — this task edits both), `deploy/helm/agenticshop/templates/gateway.yaml` + the
  three values files, `tests/AgenticShop.Gateway.IntegrationTests/` (the factory, the fixture, the
  `LoopbackAddressFilter`), and `deploy/kind/kind-config.yaml` first.
- The owner lifted the §8 "a gateway feature is added only when a need is measured" rule **for rate
  limiting only** on 2026-12-22; the need is pedagogical, and the spec says so honestly. Caching,
  mTLS, service discovery, load/chaos, consumer retry and TLS stay deferred. Nothing else is lifted.
- **The 659-test baseline stays green and untouched**; this task adds tests to the count — report
  real numbers. The rate limiter is framework-built-in (`Microsoft.AspNetCore.RateLimiting`, part
  of the ASP.NET Core shared framework since .NET 7): **no new NuGet package**, no
  `Directory.Packages.props` change. Verify that claim by building, not by trusting it.
- **No Terraform change, no ECR change, no ci.yml publish change** (still seven images). The render
  gate gains assertions only. `terraform plan` in `deploy/aws` must still say **No changes** — that
  is one of the verification steps.
- `helm`/`kubectl` against **kind** are fine (the cluster may be down — Docker Desktop first, then
  the node container, then poll the API server; it answers `Forbidden` for ~a minute after start).
  **Never touch EKS unless the owner has applied the platform.** Never run `terraform apply`/`destroy`,
  `docker push`, `gh secret set` or `git commit`.
- Never print or commit the account id, registry URLs containing it, or non-placeholder credentials.
  Do not touch `.vscode/`, `scratch/`, `.env`. Do not weaken a test to make it pass.

## Goal

The gateway answers **429** when one client overruns its share, and only then. Per-client-IP fixed
window, decided by the owner 2026-12-22 (partition: per client IP · algorithm: fixed window ·
granularity: one policy for all routes).

```text
client --(XFF: real client appended by the proxy)--> nginx / ALB --> gateway:
    UseForwardedHeaders(trust list) -> correlation -> request logging -> exception handler
    -> UseRateLimiter(partition = resolved client IP; /health exempt) -> YARP -> service
```

Deliberately **not** limited: the NodePort side doors and `port-forward` (they bypass the gateway —
that is their purpose), east-west traffic (Ordering → Catalog never enters the gateway), and
`/health` (a 429 on a probe would pull the pod from Service endpoints under load — the §8
"one outage becomes two" rule; the exemption is why the partitioner, not the ingress, carries it).

## Decisions

| Question | Decision | Why |
|---|---|---|
| Partition key | The request's **resolved client IP** after forwarded-header processing | Behind nginx/ALB the raw `RemoteIpAddress` is the *proxy's*; partitioning on it puts every client in one bucket — the silent-failure mode this task exists to avoid |
| XFF trust | `UseForwardedHeaders` with `KnownNetworks` populated **only from configuration**, framework defaults **cleared** (no implicit loopback trust) | An XFF from an untrusted peer is ignored, so a spoofed header can neither mint a fresh bucket nor escape one. Trust is per environment, explicit, and testable |
| Trust list values | kind: `10.244.0.0/16` (kind's default podSubnet — `kind-config.yaml` sets no `networking:` override; **re-measure on the live cluster** at implementation, do not trust the default). EKS: `10.0.0.0/16` (the platform VPC CIDR; the ALB's ENIs live in it). compose/dev: **empty** — the direct peer is the partition key | Trust exactly the one hop that appends the real client: the nginx pod (kind), the ALB (EKS). Nothing else |
| Algorithm | `FixedWindowRateLimiter` — **PermitLimit 100 per 60 s** per partition, defaults elsewhere (auto-replenish, no queueing) | Owner's decision; two knobs. The boundary artifact (up to 2× permits across a window seam) is accepted and recorded rather than engineered away — sliding window / token bucket stay available when a need is measured |
| Granularity | One `GlobalLimiter`, partitioned per IP; **no per-route policies** | Owner's decision; per-service limits need route metadata and a measured reason to differ |
| Health exemption | Partitioner returns `RateLimitPartition.GetNoLimiter` when the path starts with `HealthEndpoint.Path` (the Shared constant, not a literal) | Probes and the compose healthcheck must never see 429 |
| 429 shape | The framework default: empty body + `Retry-After`; `X-Correlation-Id` rides because the correlation middleware already sits in front; the access log records the 429 like any status | No new ProblemDetails arm, no handler change — a limiter rejection is not an exception |
| Where the code lives | **Gateway only.** The three services gain nothing and keep no limiter | The gateway is the north-south seam; limiting internal hops would couple failures the architecture deliberately decoupled |
| Limiter state | In-memory, per pod; the chart runs `replicas: 1`. The comment says the limit is per-pod, so a replica bump multiplies effective capacity | A distributed limiter needs a shared store (Redis) — §8 declines it; revisit only when replicas do |
| Configuration | A `RateLimiting` section in the gateway's `appsettings.json` (PermitLimit, WindowSeconds, KnownNetworks); the chart feeds `KnownNetworks` per environment via `RateLimiting__KnownNetworks__N` env vars from a new `gateway.knownNetworks` values list; **startup validation** (§7): limits > 0, every entry parses as a CIDR, or the host refuses to boot | One config mechanism, environment-shaped where environments differ, failure at startup not at first request |
| Tests | The existing factory gains an optional high-limit override so the current 14 tests stay limiter-independent; limiter tests build their own factory with small limits and their own trust list. Still **no Docker** | A fixture that drifts into 429s because someone added a test would be a trap, not a guard |

## 1. Gateway code

- New `RateLimiting/` (or beside Program.cs — follow the thinnest shape): an options type bound from
  `RateLimiting`, and a validator called after `Build()` in the `RequireConnectionString` style —
  throw with an actionable message, no silent defaults.
- `Program.cs` pipeline order: `UseForwardedHeaders` **first** (it rewrites the identity every later
  component logs, partitions and forwards on), then correlation, request logging, exception handler,
  `UseRateLimiter`, then the endpoints. `ForwardedHeadersOptions`: `ForwardedHeaders = XForwardedFor`
  **only** (Proto/Host have no consumer — do not enable what nothing reads), `KnownProxies`/
  `KnownNetworks` cleared and repopulated from config.
- The partitioner: `/health` → no limiter; otherwise a fixed-window partition keyed on
  `Connection.RemoteIpAddress?.ToString() ?? "unknown"` — the `?? "unknown"` arm is unreachable in
  practice and exists so a null never becomes a `NullReferenceException` inside the limiter.
- Comment the per-pod state and the side-door bypass where the limiter is registered; both are
  decisions a future reader could otherwise "fix".

## 2. Chart and values

- `gateway.yaml`: env from `.Values.gateway.knownNetworks` — a `range` emitting
  `RateLimiting__KnownNetworks__{{ $i }}`; an empty list emits nothing (dev/compose shape).
- `values.yaml`: `gateway.knownNetworks: []` with the comment explaining empty = trust no proxy.
- `values-kind.yaml`: `["10.244.0.0/16"]`; `values-aws.yaml`: `["10.0.0.0/16"]`, each commented with
  *why that range* (pod CIDR / VPC CIDR).
- `NOTES.txt`: one line — the front door answers 429 above 100 req/min per client IP; side doors
  are unlimited by design.

## 3. CI render gate (extend, don't replace)

Two assertions: the kind render contains `10.244.0.0/16`, the AWS render contains `10.0.0.0/16`
(and each stays free of the other's value — cross-check both ways, the no-`localhost`-leak pattern).
`actionlint` stays clean. Publish job untouched.

## 4. Tests

- **Integration (new file, own factory):** over-limit burst → 429 with `Retry-After` and
  `X-Correlation-Id`; `/health` burst above the limit → still 200; two distinct client IPs (via XFF
  with loopback in the test trust list) get independent buckets — exhaust one, the other still 200;
  **a spoofed XFF from an untrusted peer does not move the partition** (empty trust list: random XFF
  values still share one bucket and still hit 429); invalid config (zero limit / unparseable CIDR)
  fails the host at startup.
- **Existing 14 integration tests:** factory override keeps them far from the limit; they must pass
  **unchanged** — that is itself the regression guard on "the limiter does not eat the suite".
- **Unit:** validator cases (missing, zero, negative, malformed CIDR, valid); `LoggingConfigurationTests`
  unchanged unless the limiter is *measured* to add log noise — then silence by evidence, not guess.

## 5. Documentation sweep (living docs; dated task specs stay untouched)

- `AGENTS.md`: §8's gateway paragraph — rate limiting moves out of the deferred sentence into the
  permitted clause with its two silent-failure traps (proxy-hides-client-IP; untrusted-XFF spoofing)
  and the health exemption; §2's gateway bullet gains one sentence (rate-limits per resolved client
  IP at the front door; side doors deliberately unlimited).
- `docs/DECISIONS.md`: new entry — "Rate limiting at the gateway: per-IP fixed window, explicit XFF
  trust". Record: the owner lift and its honest pedagogical justification; why the partition key must
  be the *resolved* client; why trust is cleared-then-configured rather than additive; the accepted
  fixed-window boundary artifact; per-pod state and the replicas caveat; **the flip of Task 6's "no
  `ForwardedHeaders` middleware anywhere"** — the gateway is now the repository's first and only
  consumer, and the three services still read none of these headers; side doors unlimited by design.
- `docs/ROADMAP.md`: Phase 4 gateway line — rate limiting done, caching/mTLS/discovery/k6 remain.
  Root `README.md` deferred list likewise. `deploy/kind/README.md` + `deploy/eks/README.md`: the
  front door answers 429 above the limit; side doors do not. `docs/TECHNOLOGY.md`: a row for
  `Microsoft.AspNetCore.RateLimiting` (framework, 11.0.x, gateway only — no package pin, which is
  itself worth stating).
- **Stale claim found while speccing, fix it here:** `deploy/kind/kind-config.yaml`'s header still
  says the port-80 mapping exists "for `http://catalog.localhost` and friends" — Task 6 replaced
  those hosts with `agenticshop.localhost` and the sweep missed this file.

## Verify and report

1. `dotnet build` 0 warnings; `dotnet test` — real numbers (659 baseline unchanged + the new tests).
2. `helm lint` + `helm template` both values files; the two new render assertions locally; the old
   eleven still pass; `actionlint`.
3. `terraform plan` in `deploy/aws` → **"No changes"** (this task touches no AWS resource).
4. **kind, live** (start Docker Desktop and the node container first if they are down): `deploy.ps1`
   → gateway pod Ready; front-door burst past 100/min → **429 with `Retry-After`**; during the burst
   the gateway pod **stays Ready** (probes are exempt — the live form of the health rule); a burst
   carrying a spoofed `X-Forwarded-For: 8.8.8.8` still 429s (no fresh bucket); the side door
   (`localhost:5081`) under the same burst never 429s; `smoke.ps1` → `SMOKE OK` (its request count
   is far under the limit — if that ever stops being true, that is a finding, not a config change);
   re-measure the pod CIDR on the live cluster and confirm `10.244.0.0/16` before trusting it.
   Clean up any rows the checks create (the GET bursts create none; the smoke self-reports its ids).
5. compose `--profile full`: gateway healthy, one front-door request 200, empty trust list in effect
   (no env emitted) — shape check only.
6. Search the diff for the account id, registry URLs containing it, non-placeholder credentials.
7. **The EKS leg cannot be verified live** — the platform is destroyed. Verify chart/values render
   and the trust-list reasoning only; live proof (429 through the ALB, probes healthy under burst)
   happens the next platform session.

Finish with: files changed, results of each step, what could not be verified, anything odd noticed.
Do not commit — the owner decides.

## Deviations measured during implementation (folded back in, 2026-12-22)

Five facts the first red test run produced, all now guarded by a test or the build:

- **The framework's rejection status is 503 by default**, not 429. `RejectionStatusCode` is set
  explicitly; the tests assert 429.
- **`Retry-After` is not emitted on rejection by default.** The documented `OnRejected` callback
  reads the window's remaining time off the rejected lease and writes the header.
- **`ForwardedHeadersMiddleware` trusts a loopback peer implicitly**, whatever the trust lists
  say. The in-process "untrusted client" test therefore injects a TEST-NET peer (192.0.2.99) via
  the factory — with loopback it would exercise nothing.
- **An empty trust list still honours XFF** — the framework's empty-list semantics are not
  fail-closed, so `Program.cs` switches processing to `ForwardedHeaders.None` when the configured
  list is empty (the compose/dev shape). The spec's "cleared defaults" sentence is true but was
  not sufficient on its own.
- **`KnownNetworks` is deprecated on .NET 11 (ASPDEPR005)** in favour of `KnownIPNetworks`
  (`System.Net.IPNetwork`); under `TreatWarningsAsErrors` the deprecated property is a build
  error. The code uses the replacement.

The spoofing test also got stronger than specced: it now uses a NON-EMPTY list that does not
contain the peer (10.99.0.0/16 vs 192.0.2.99), which proves the list is actually consulted — the
empty-list case is covered by construction (`ForwardedHeaders.None`).

**Latent bug fixed in passing** (same class as the one Task 5 fixed in the same script): the kind
`deploy.ps1` canary loop died on its first attempt after a Docker restart recreated the
ingress-nginx admission Jobs — while the webhook is down the dry-run `kubectl` writes to stderr,
and under `$ErrorActionPreference = "Stop"` a redirected stderr line is a terminating
`NativeCommandError`, killing the retry loop at the one attempt whose failure it exists to absorb.
Earlier runs never hit it because the webhook happened to be ready immediately. The loop now
relaxes the preference around the call, like the cluster check beside it.
