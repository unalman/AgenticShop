# Task 6: A YARP gateway — the front door moves into the application

The design below is decided. Implement it, verify it, report. If something here contradicts the code or
cannot work, stop and say so instead of choosing a different design.

## Rules for this task

- Read `AGENTS.md`, `docs/DECISIONS.md` → "A real ingress: nginx on kind, an internet-facing ALB on
  EKS", `src/AgenticShop.Catalog/Program.cs` (the reference pipeline), the `AgenticShop.Shared`
  helpers it uses, `deploy/helm/agenticshop/` (all templates + the three values files),
  `.github/workflows/ci.yml`, `deploy/kind/deploy.ps1`, `deploy/aws/ecr.tf` and `docker-compose.yml` first.
- The owner lifted the YARP deferral on 2026-12-19 and decided two things: **authentication is
  pass-through** (the gateway never validates a token) and the scope is **pure routing plus
  observability parity** (no rate limiting, no caching). mTLS, service discovery, load/chaos and TLS
  stay deferred. Nothing else is lifted.
- **This task adds C#**, unlike Task 5: one new project plus two test projects. The 642-test baseline
  must stay green and untouched; the gateway's tests add to the count — report real numbers.
- **Ordering constraint:** `deploy/aws` gains the `agenticshop/gateway` repository (plan 19 → 21).
  The owner must apply it **before the commit is pushed** — CI's publish job fails on
  `RepositoryNotFoundException`, and only `ImageNotFoundException` is treated as "missing".
- `helm`/`kubectl`/`docker compose` against **kind** are fine. **Never touch EKS unless the owner has
  applied the platform.** Never run `terraform apply`/`destroy`, `docker push`, `gh secret set` or
  `git commit`.
- Never print or commit the account id, registry URLs containing it, or non-placeholder credentials.
  Do not touch `.vscode/`, `scratch/`, `.env`. Do not weaken a test to make it pass.

## Goal

North-south traffic enters through one application-tier front door; east-west traffic does not.

```text
kind: browser -> http://agenticshop.localhost/api/v1/... -> ingress-nginx -> gateway -> <service>:8080
EKS:  internet -> http://<alb>/api/v1/... -> ALB -> gateway -> <service>:8080
compose full:   browser -> http://127.0.0.1:5080/api/v1/... -> gateway -> <service>:8080
east-west (unchanged, never through the gateway): Ordering -> http://catalog:8080
```

The gateway is **behaviourally transparent**: the 642 tests, both smoke scripts, the `http/*.http`
files and the 5081–5083 side doors all keep working untouched. It adds a seam, not a behaviour —
its value is what a future task can hang on it, and the topology hiding it provides today.

## Decisions

| Question | Decision | Why |
|---|---|---|
| Auth | **Pass-through**: the gateway registers no authentication and no authorization; the `Authorization` header forwards verbatim; the three services keep validating | Owner's decision. Defence in depth: a NodePort, a port-forward or an east-west call that bypasses the gateway still meets a service that answers 401. Validating at the gateway would make every service's safety depend on its caller's route |
| Scope | Routing + observability parity only | No measured need for rate limiting or caching; §8's "ceremony" rule applies to gateway features too |
| Project | `src/AgenticShop.Gateway`, host port **5080**, image `agenticshop/gateway`, k8s Service `gateway` | Follows the service conventions; references `AgenticShop.Shared` only — the `Directory.Build.targets` boundary guard passes unchanged |
| YARP | `Yarp.ReverseProxy`, pinned in `Directory.Packages.props`. **2.3.0 was the highest stable on NuGet on 2026-12-18, re-confirmed at implementation on 2026-12-19** | Central package management; the csproj carries no `Version` |
| Routing config | The `ReverseProxy` section of `appsettings.json`: three routes `/api/v1/products|stock|orders/{**catch-all}` → clusters with in-cluster destinations (`http://catalog:8080` …). Those URLs are identical on kind, EKS and compose (same Service names), so only `appsettings.Development.json` overrides them to `localhost:5081-5083` | One config shape everywhere; host-dev inner loop keeps working |
| Ingress | **One rule in both environments**: path `/api/v1` (Prefix) → `gateway:8080`. kind adds the host `agenticshop.localhost`; AWS leaves the host empty. `ingress.hosts` (map) becomes **`ingress.host` (string, `""` = no host)** | The three-host (kind) and three-prefix (EKS) rules existed only to reach three backends; one backend needs one rule. `/health` becomes unreachable from outside on **both** legs — kind's host rules previously exposed it, this closes that |
| Gateway exposure | ClusterIP only, no NodePort, no `extraPortMappings` change | The ingress *is* the front door on both legs; the side doors stay service-direct (5081–5083), which is what keeps the smokes untouched |
| compose | gateway joins the `full` profile: `127.0.0.1:5080:8080` — a literal port like the services', because AGENTS.md §2 fixes it and compose's convention is that a second number would be a second source of truth (`.env.example` therefore unchanged); `depends_on` the three services healthy, curl `/health` healthcheck; the Development localhost destinations are overridden back to compose DNS names with `ReverseProxy__Clusters__*__Address` env vars, the same mechanism catalog's `Host=db` uses | Shape parity with k8s. `ComposeConfigurationTests` is count-agnostic (loopback-pinned mappings, env-sourced credentials) — it must pass **unchanged**, which is itself an assertion |
| Health | `/health` with an **empty** `AddHealthChecks()` — process-only. Readiness may safely be `httpGet /health` here (unlike the services, there is no database to fail); liveness stays `tcpSocket` | The gateway owns no dependency. A readiness check that probed downstreams would turn one outage into two — the §8 rule, applied |
| Errors | Downstream responses pass through byte-for-byte, including 4xx/5xx and their `X-Correlation-Id`. A connection failure to a cluster → **502** (YARP's own default, matching §4.7's failed-dependency bucket); no route matched → the framework's bare **404**, parity with the services — `AddProblemDetails` maps exceptions, and a missing route raises none | The gateway classifies nothing else |
| Tests | `Gateway.UnitTests` + `Gateway.IntegrationTests`, **no Docker**: the integration fixture runs the gateway `WebApplicationFactory` against an in-test stub downstream that echoes received headers | There is no database or broker to containerise; the header-level assertions *are* the point. `FrameworkReference Microsoft.AspNetCore.App` per §6 |
| Structural guards | `LoggingConfigurationTests` applies (its own level overrides). `RequestContractCoverageTests` / `ContractSchemaAlignmentTests` are **skipped on purpose** — no DTOs to match; a copied guard that matches nothing passes vacuously (§10). Instead one behavioural guard: **the gateway never answers 401 itself** — a tokenless request returns the downstream's answer, whatever it is | Guards must match something real |

## 1. The gateway project

- `Program.cs` = the Catalog pipeline **minus** DbContext, auth and OpenAPI/Scalar:
  `UseSerilog(AddServiceLogging + WriteToServiceConsole)` → `AddServiceTracing("AgenticShop.Gateway")`
  → `AddProblemDetails()` + a `GatewayExceptionHandler` on the shared skeleton (`ClassifyDomain`
  returns `null`; the EF/unique/concurrency arms are unreachable without a DbContext — say so in a
  comment rather than deleting base behaviour) → health → `UseCorrelationId()` **first in the
  pipeline** → `UseSerilogRequestLogging(RequestLogLevel)` → `UseExceptionHandler()` →
  `MapHealthChecks(HealthEndpoint.Path, HealthEndpoint.Liveness(...)).AllowAnonymous()` →
  `MapReverseProxy()`. Ends with `public partial class Program;`. No `UseAuthentication`, no
  `UseAuthorization`, no `AddServiceAuthentication`, no `RequireAuthSettings` — their **absence** is
  the pass-through decision and gets a comment saying so.
- **Two propagation facts must be proven by test, not assumed from docs:** (a) the forwarding hop
  carries `traceparent` with the ambient trace id (the §4.8 rule says the instrumentation does this —
  verify YARP's `HttpMessageInvoker` path actually triggers it in 2.3.0); (b) YARP's default
  `X-Forwarded-For/Proto/Host/Prefix` transforms append, and on EKS the chain is client → ALB →
  gateway (two appenders). If a default does not hold, enable the transform explicitly in config —
  **never a hand-rolled `DelegatingHandler`** (§4.8). Services keep not reading these headers; no
  `ForwardedHeaders` middleware anywhere (nothing consumes it).
- csproj: `Microsoft.NET.Sdk.Web`; `PackageReference Yarp.ReverseProxy` (no version); project
  reference to Shared only. Add all three projects to `AgenticShop.slnx`.
- `Properties/launchSettings.json`: `http://localhost:5080`, `ASPNETCORE_ENVIRONMENT=Development`.

## 2. Tests (integration, stub downstream)

The stub is a minimal API inside the fixture echoing method, path and selected headers as JSON.
Assertions: per-prefix routing reaches the right cluster; unmatched path → gateway 404;
`Authorization` arrives at the stub verbatim; a tokenless request is **not** answered 401 by the
gateway; `X-Correlation-Id` response header present, equals the trace id, and the stub's received
`traceparent` carries the same trace id; `X-Forwarded-For`/`-Proto` appended; stub 500 passes
through unchanged (status + body); unreachable destination → 502; `/health` → 200 anonymous with
the shared JSON shape. Unit: the logging-configuration guard for its own `appsettings.json`.

## 3. Helm chart

- New `templates/gateway.yaml`: one Deployment + ClusterIP Service (port 8080), env only
  `ASPNETCORE_ENVIRONMENT=Production` and `ASPNETCORE_HTTP_PORTS=8080` — no secret, no configmap,
  no auth vars. Probe pattern as in `deployments.yaml` (startup httpGet /health, liveness tcpSocket,
  readiness httpGet /health — safe here because /health has no dependency; keep the comment honest
  about *why* it differs from the services). Same resource block.
- `ingress.yaml` rewrite: single rule, optional `host` from `.Values.ingress.host`, path `/api/v1`,
  backend `gateway:8080`. `values.yaml`: `ingress.host: ""`; `values-kind.yaml`:
  `agenticshop.localhost`; `values-aws.yaml`: `""` (annotations unchanged).
- `NOTES.txt`: the front door per environment; the rollback line stays.
- `deployments.yaml`, `services.yaml`, `migration-hooks.yaml`, `auth-config.yaml` unchanged.

## 4. kind, compose

- `deploy/kind/deploy.ps1`: a seventh image — build `docker/Dockerfile.service` with
  `SERVICE=AgenticShop.Gateway`, tag `agenticshop/gateway:local`, add to the `kind load` list (no
  migration bundle; keep the `$services` loop for the three). Final output gains the front door
  (`http://agenticshop.localhost/api/v1/products`) beside the unchanged side doors. Keep every
  string ASCII. `kind-config.yaml` unchanged.
- `docker-compose.yml`: the gateway block under `full` as decided above; `.env.example` gains
  `GATEWAY_PORT=5080` with a comment.

## 5. CI and ECR

- `deploy/aws/ecr.tf`: `repositories` = the six service repos **plus** `"gateway"` (no
  `-migrations` twin). Plan grows 19 → **21** (repository + lifecycle policy); owner applies before
  push (see the ordering rule).
- `ci.yml` publish: `PROJECTS` gains `[gateway]=AgenticShop.Gateway`; restructure the repo loop so
  gateway has no `-migrations` variant (either an explicit repo list or a special case); step name
  and comments say **seven** images. Verify job: the drift gate stays three services; the render
  gate swaps `host: catalog.localhost` → `host: agenticshop.localhost`,
  `path: /api/v1/products` → `path: /api/v1` with `name: gateway` in the AWS render, and gains
  `agenticshop/gateway:local` (kind) / `:ci-render` (AWS). Placeholder scan and the
  no-`localhost`-leak check stay. `actionlint` clean.

## 6. Documentation sweep (living docs only; dated task specs stay untouched)

- `AGENTS.md`: §8's deferred line loses "API gateway (YARP)"; the Phase 4 permission paragraph gains
  it (owner lift 2026-12-18, pass-through decision, one-rule ingress); §2's table gains the gateway
  row (5080, no database, no role) **plus one sentence: the gateway is the north-south seam —
  east-west calls stay direct, never through it**.
- `docs/DECISIONS.md`: new entry — "A YARP gateway: pass-through, one ingress rule, no-dependency
  health". Record: why an app-tier door when the ingress already routes (topology hiding, the seam
  for future cross-cutting work); why auth is *not* there (defence in depth via side doors); the
  hosts-map → host-string simplification; `/health` closing on kind; the ECR ordering constraint;
  the measured propagation facts from §1. The phase table row updates.
- `docs/ROADMAP.md` Phase 4 bullets, root `README.md`, `deploy/kind/README.md` ("no YARP gateway"
  line), `deploy/eks/README.md` (routing description), `docs/TECHNOLOGY.md` (YARP row + where
  pinned).

## Verify and report

1. `dotnet build` 0 warnings; `dotnet test` — real numbers (642 baseline unchanged + the new
   gateway tests, all green).
2. `helm lint` + `helm template` with both values files; simulate every CI render assertion locally;
   `actionlint`.
3. **kind, live:** `deploy.ps1` → seventh image loaded, gateway Running; front-door pair through
   `agenticshop.localhost/api/v1` (products 200, stock 401); `smoke.ps1` → `SMOKE OK` **on its
   unchanged default side doors**; direct `localhost:5081` still answers; `helm rollback` clean;
   clean up any rows.
4. `terraform plan` in `deploy/aws` → **21** (+2), nothing unexpected changes; `deploy/aws/platform`
   untouched (empty state stays empty). **Do not apply** — the owner does, before the push.
5. `docker compose --profile full build gateway` + `up -d` → the 5080 front-door pair; the three
   `ComposeConfigurationTests` copies pass **unchanged**.
6. Search the diff for the account id, registry URLs containing it, non-placeholder credentials.
7. **The EKS leg cannot be verified live** unless the owner has applied the platform: verify the
   chart render and script composition only. Live proof (single ALB rule → gateway → 200/401 pair,
   authenticated order through it, smoke unchanged) happens the next platform session.

Finish with: files changed, results of each step, what could not be verified, anything odd noticed.
Do not commit — the owner decides.

## Deviations measured during implementation (folded back in, 2026-12-19)

- **`builder.Configure(...)` in a `WebApplicationFactory` replaces the minimal-hosting pipeline** —
  measured: every endpoint, `/health` included, answered 404. Prepending test middleware (here, the
  loopback `RemoteIpAddress` an in-memory server lacks, so YARP's X-Forwarded-For has something to
  append) requires an `IStartupFilter`. Recorded in `GatewayApiFactory`'s comment and AGENTS.md §8.
- **YARP writes two Information lines per forwarded request** ("Proxying to ...", "Received HTTP
  response ..."), duplicating the access log. Silenced to `Yarp.ReverseProxy: Warning` in the shipped
  `appsettings.json` — the forwarder's own `ForwardingError` warning (observed on the 502 path) and
  any Error survive. Pinned by `LoggingConfigurationTests`.
- **`instrumentHttpClient: true` is load-bearing for `traceparent`** — the propagation this task had
  to prove comes from the OpenTelemetry HttpClient instrumentation (the flag Ordering already used),
  not from the bare runtime. Both traceparent assertions passed with it on the first run.
- The compose port is the literal `5080`, not `${GATEWAY_PORT:-5080}`: compose's own convention
  (argued at the catalog block) is that §2-fixed ports are not parameterised. `.env.example` is
  therefore untouched — the decisions table above was corrected.
- An unmatched path is the framework's **bare 404**, not a ProblemDetails document (decisions table
  corrected): `AddProblemDetails` maps exceptions, and a missing route raises none. Parity with the
  services, which was the real requirement.
- **`*.localhost` is resolved by the client, not by Windows** — measured during the kind leg:
  `curl http://agenticshop.localhost/...` works (curl special-cases `.localhost`, as browsers do),
  but `ping` and .NET's `Invoke-WebRequest` fail with "no such host". The kind front-door checks
  therefore ran through `curl.exe` (plain, and with `--resolve agenticshop.localhost:80:127.0.0.1`
  to isolate DNS from routing). Task 5's blanket "Windows 10+ resolves it" claim was corrected in
  the living docs (kind README, values-kind, ingress template, NOTES) and in DECISIONS.md.
