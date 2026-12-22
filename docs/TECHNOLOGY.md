# Technology

**Global** stack: what the repository builds on, where each version is pinned, and where the
non-obvious choices are argued.

The rules an agent must follow — `TreatWarningsAsErrors`, central package management, the TFM, the
LF requirement on `*.sh`, the localised CLI output — live in `AGENTS.md` §4, which is loaded on
every request. This file is the reference behind them and deliberately repeats none of them.
Rationale for individual choices is in `DECISIONS.md`; the conventions they imply in
`ARCHITECTURE.md`.

Everything here describes the verified current state.

---

## 1. The stack

| Concern | Choice | Version |
|---|---|---|
| SDK | pinned in `global.json`, `rollForward: latestFeature` | 11.0.100 |
| TFM | set once in `Directory.Build.props` | `net11.0` |
| Web | ASP.NET Core **Minimal APIs** — no controllers | 11.0.x |
| Database | PostgreSQL, image `postgres:17-alpine` | 17 |
| Broker | RabbitMQ, image `rabbitmq:4-alpine` — arrived in Phase 2 | 4 |
| Messaging | `RabbitMQ.Client` — Ordering only, the sole service that publishes. 7.x is a rewrite of 6.x (`IModel` → `IChannel`, fully async) | 7.2.2 |
| ORM / provider | EF Core / `Npgsql.EntityFrameworkCore.PostgreSQL` | 11.0.0 / 11.0.0 |
| Naming | `EFCore.NamingConventions` → snake_case | 11.0.0 |
| API docs | `Microsoft.AspNetCore.OpenApi` + `Scalar.AspNetCore` | 11.0.0 / 2.17.8 |
| Resilience | `Microsoft.Extensions.Http.Resilience` — Ordering only, the sole service with outbound calls | 11.0.1 |
| Logging | `Serilog.AspNetCore` — all three services, configured once in `AgenticShop.Shared` | 11.0.0 |
| Tracing | `OpenTelemetry.Extensions.Hosting` + AspNetCore/Http instrumentation + Console/OTLP exporters, configured once in `AgenticShop.Shared` | 1.19.1 / 1.19.0 |
| Health | ASP.NET Core health checks (framework) + `…HealthChecks.EntityFrameworkCore` for the database check | 11.0.x / 11.0.0 |
| Containers | Docker / Compose | 29.9.2 / 5.6.1 |
| App packaging | Helm chart `deploy/helm/agenticshop` — kind and AWS values; the platform stays raw manifests | 4.3.3 |
| Ingress (kind) | ingress-nginx, official provider manifest applied by `deploy/kind/deploy.ps1` | controller-v1.15.1 |
| Ingress (EKS) | AWS Load Balancer Controller, official `eks` chart installed by `deploy/eks/deploy.ps1`; internet-facing ALB | chart 3.8.0 / v3.8.0 |
| Gateway | `Yarp.ReverseProxy` — `AgenticShop.Gateway`, the app-tier front door behind the ingress; pass-through auth, routes from its own `appsettings.json` | 2.3.0 |
| Rate limiting | `Microsoft.AspNetCore.RateLimiting` — framework built-in (no package, so nothing to pin beyond the TFM), gateway only: per-client-IP fixed window, XFF trust list per environment | 11.0.x |
| Service images | `mcr.microsoft.com/dotnet/sdk` (build) → `…/aspnet` (runtime). One Dockerfile for the three services and the gateway, parameterised by project name; tags float the minor | 11.0 |
| Test DB / host | `Testcontainers.PostgreSql` + `Testcontainers.RabbitMQ` / `Mvc.Testing` | 4.15.0 / 11.0.0 |
| Tests | xunit + FluentAssertions | 2.9.3 / 8.11.0 |
| Solution | `.slnx` | — |

## 2. Where each version is actually pinned

**The table above is a reading aid, not the source of truth.** Every version is pinned in a build
file; when the two disagree, the build file is right and this document is stale.

| Pinned in | Holds |
|---|---|
| `global.json` | the SDK version and its roll-forward policy |
| `Directory.Build.props` | the TFM, `TreatWarningsAsErrors`, shared build properties |
| `Directory.Packages.props` | every `PackageReference` version, centrally — a project must omit `Version` |
| `dotnet-tools.json` | `dotnet-ef` |
| `docker-compose.yml` | the `postgres:17-alpine` and `rabbitmq:4-alpine` images |
| `docker/Dockerfile.service` | the `DOTNET_SDK_TAG` / `DOTNET_RUNTIME_TAG` defaults, the `curl` a healthcheck needs, and the explicit `USER app` |
| `.github/workflows/ci.yml` | the Helm version the render gate installs — matched to the one the deploy scripts are verified against |
| `deploy/kind/deploy.ps1` | the ingress-nginx manifest URL, tag-pinned (`controller-v1.15.1`) |
| `deploy/eks/deploy.ps1` + `deploy/aws/platform/lb_controller.tf` | the LB controller chart version (`--version 3.8.0`) and the matching official IAM policy JSON — bump the two together |

Change a version in its pinning file and update §1 in the same commit.

## 3. Where the choices are argued

`DECISIONS.md` carries the reasoning. The entries that settle a row of §1 are: "Target `net11.0`",
which supersedes the earlier "Target `net10.0`, not `net11.0`" · "Minimal APIs, not controllers" ·
"`.slnx` rather than `.sln`" · "Central package
management with transitive pinning" · "`dotnet-tools.json` at the repository root" · "One
PostgreSQL container hosting three databases" · "Testcontainers, never a mocked `DbContext`" ·
"An endpoint filter, not FluentValidation" · "Serilog, adopted in Catalog first", which supersedes
"Built-in logging, no Serilog yet" and now covers all three services · "OpenTelemetry, and the
correlation id became the trace id", which supersedes "Correlation id, not OpenTelemetry".

The tracing row is the one whose version does **not** follow the 11.0.x line: OpenTelemetry .NET
versions independently of the runtime, and its instrumentation packages lag the core ones. Both facts
are recorded in `Directory.Packages.props`, where the versions live. The same is true of
`RabbitMQ.Client`, `Scalar.AspNetCore`, Testcontainers, xunit, FluentAssertions,
`Microsoft.NET.Test.Sdk` and `coverlet.collector` — none of them moved when the TFM did.

A decision taken while building one service lives in that service's `docs/DECISIONS.md` instead. The
resilience row is such a case: `src/AgenticShop.Ordering/docs/DECISIONS.md` → **O18**, which covers
the policy values and why retry is enabled per request rather than per client. The reserve exemption
it once carried was deleted with the synchronous call — a future outbound write must re-earn it.
The app-packaging row is settled by `DECISIONS.md` → "Helm for the app release — not Kustomize, and
not the platform".
