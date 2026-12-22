# Decisions

**Global** choices: platform, topology, boundaries, the shared error contract, validation,
testing strategy, security, and what is deliberately not built yet. Why each was made and what
would reopen it.

Service-specific decisions live with the service and are not repeated here:

- `src/AgenticShop.Catalog/docs/DECISIONS.md` — soft delete, paging, money and currency
- `src/AgenticShop.Stock/docs/DECISIONS.md` — D1–D14 plus three taken during implementation
- `src/AgenticShop.Ordering/docs/DECISIONS.md` — O1–O17: the orchestrator's placement flow, the
  derived order number, the confirm-phase policy and the downstream client seam

Rules live in `AGENTS.md`; design detail in `ARCHITECTURE.md`; open problems in
`KNOWN-ISSUES.md`.

Entries are grouped by theme, not ordered by time. "Revisit" names the trigger, so a decision
is changed deliberately rather than drifted away from.

---

## Platform and toolchain

### Target `net11.0` — superseded `net10.0` on 2026-12-02

**The original decision, kept because its reasoning was right at the time.** The brief specified
.NET 11 / ASP.NET Core 11. As of September 2026 .NET 11 was still pre-release (GA November 2026) and
no 11.x SDK was installed; the newest present was 10.0.400. Targeting `net10.0`, the current LTS, was
raised with the project owner, who chose LTS over installing a preview SDK. A preview SDK means
pre-release EF Core packages, floating Docker tags and builds that can break between sessions — a
poor trade for an educational project. .NET 10 is supported to November 2028. The revisit condition
was ".NET 11 GA", and the prediction was that nothing in the codebase is 10-specific.

**Revised 2026-12-02 — the condition is met and the move is done.** .NET 11 is GA, SDK 11.0.100 is
installed and `global.json` pins it. The solution targets `net11.0`.

**What made it cheap, measured rather than assumed.** All ten packages on the 10.0.x line had 11.x
releases, including the two that usually lag — `Npgsql.EntityFrameworkCore.PostgreSQL` and
`EFCore.NamingConventions`, both 11.0.0. The edit was `Directory.Build.props`, ten `PackageVersion`
lines, `dotnet-tools.json` and two Dockerfile ARGs. CI needed nothing, because it reads
`global-json-file` rather than a hardcoded `dotnet-version`.

**The risk that did not materialise.** The concern was never the edit. It was that EF Core 11 would
want new migrations for an unchanged model — a schema change rather than a version bump — and that a
new TFM would introduce analyzer warnings under `TreatWarningsAsErrors`. Neither happened:
`dotnet build` **0 warnings, 0 errors**, and `dotnet ef migrations has-pending-model-changes
--configuration Release` answered "No changes have been made to the model since the last migration"
for **all three** services. Full suite **505 passing, 0 failed**, every project reporting `(net11.0)`.
No migration was regenerated and no schema moved, so the original prediction held.

**What did not change.** The version-independent packages were not bumped: OpenTelemetry,
`RabbitMQ.Client`, `Scalar.AspNetCore`, Testcontainers, xunit, FluentAssertions. PostgreSQL stays 17.
`UseXminAsConcurrencyToken()` still does not exist in Npgsql 11.0.0 — re-checked against its shipped
XML docs — so the manual `xmin` configuration `ARCHITECTURE.md` §4.3 prescribes is unchanged, and the
guard row in `KNOWN-ISSUES.md` now reads "Npgsql 10 or 11".

### `.slnx` rather than `.sln`

XML solution format, and the SDK 10 default. `.sln` embeds project GUIDs and is a
merge-conflict magnet when projects are added in parallel — which is the expected working mode
here. **Revisit:** never; there is no cost.

### `Directory.Build.targets` for the boundary guard, not an architecture test

**Context.** Nothing initially prevented a future `Ordering → Catalog` `ProjectReference`,
which would collapse the boundary into a distributed monolith.

**Decision.** An MSBuild target that fails the build, rather than an xunit test.

**Why.** It fails at build time instead of test time, applies to every current and future
service automatically with no test to remember to write, and needs no repo-root path walking
from a test assembly. Verified to fire using throwaway `ProbeA → ProbeB` projects, and
verified not to false-positive.

**Trade-off accepted.** It identifies services by the `/src/` path segment, so a layout change
silently disables it. An alternative would be a marker property in each service `.csproj`.

### `dotnet-tools.json` at the repository root

That is where `dotnet new tool-manifest` put it under SDK 10. Both `./dotnet-tools.json` and
`./.config/dotnet-tools.json` are valid manifest locations and `dotnet tool restore` finds
either. Moving it to `.config/` is marginally tidier but pure churn. **Revisit:** only if the
root becomes crowded.

### Central package management with transitive pinning

**Context.** `Npgsql.EntityFrameworkCore.PostgreSQL` 10.0.3 transitively pulls EF Core
Relational **10.0.4** while `Microsoft.EntityFrameworkCore.Design` pulls **10.0.12**. The test
assemblies saw both and MSBuild raised `MSB3277`.

**Decision.** `ManagePackageVersionsCentrally` plus `CentralPackageTransitivePinningEnabled`,
with `Microsoft.EntityFrameworkCore` and `.Relational` declared at 10.0.12 purely to force the
transitive version. Neither is a direct `PackageReference`.

**Why this over the alternative.** Pinning `Design` down to 10.0.4 would remove the mismatch
but forfeit EF patches 10.0.5–10.0.12, some of which are security fixes. Running the Npgsql
provider against a newer EF patch level is supported — EF Core guarantees binary compatibility
within a major.

**Trade-off accepted.** `CentralPackageTransitivePinningEnabled` is repo-wide: from now on any
`PackageVersion` entry also overrides transitive versions of that package everywhere, so its
blast radius grows with the file.

**Revisit.** When a Npgsql provider release targets a newer Relational, the pinning can be
dropped. **Partly fired 2026-12-02:** Npgsql 11.0.0 asks for Relational `[11.0.0, 12.0.0)` — a range
whose floor matches what Design 11.0.0 asks, where 10.0.3 pinned an exact lower version. The specific
mismatch that motivated this is therefore gone at the current versions. The setting is **kept**: it is
repo-wide insurance against the next provider/Design skew, and dropping it is a separate change that
needs its own build to prove `MSB3277` stays away. The second trigger recorded here has also fired:
CI exists as of 2026-10-22, and
`dotnet list package --vulnerable` was deliberately **not** added along with it — see "CI as a drift
gate, not a deployment pipeline" for what that pipeline declined and why.

### Fixed ports

5081 / 5082 / 5083, set in each service's `launchSettings.json`. Chosen over dynamic ports so
cross-service base URLs are stable configuration rather than runtime discovery. **Revisit:**
if two developers must share one machine, which `container_name` also blocks.

### One Dockerfile for three services, behind an opt-in compose profile

**Context.** Phase 0 containerised PostgreSQL alone and ran the APIs on the host. Phase 1's health
checks and tracing made the *shape* of the system worth checking as containers — does Ordering still
resolve Catalog over DNS, does a scheduled probe behave, does a graceful stop actually arrive — but
the host inner loop is faster and is where debugging happens, so it could not be replaced.

**Decision.** One `docker/Dockerfile.service`, parameterised by a `SERVICE` build arg, plus a compose
`full` profile that opts the three services in. `docker compose up -d` still starts PostgreSQL alone.

*(No longer literally true as of Phase 2: the default profile now starts PostgreSQL **and** RabbitMQ,
because a broker has no host-process equivalent and no port to collide with. The reasoning in this
entry is about the three APIs and is unchanged — see "RabbitMQ, in compose's default profile".)*

**Why one Dockerfile rather than three.** The services differ in exactly one token, the project name.
Three files would be three copies of every base-image tag, layer-ordering choice and `USER`
declaration, and the drift would stay invisible until one image behaved differently. Compose supplies
the arg per service, so the difference lives in `docker-compose.yml` — where the ports and connection
strings already differ.

**Why the build context is the repository root.** `Directory.Build.props`, `Directory.Build.targets`,
`Directory.Packages.props`, `global.json` and `.editorconfig` all sit there, and every service
`ProjectReference`s `AgenticShop.Shared`. A service-scoped context would build without central package
versions, without the boundary guard, and without the style diagnostics `TreatWarningsAsErrors` turns
into failures. `.dockerignore` pays for the larger context, and it excludes `bin/` and `obj/` for
correctness rather than speed: an `obj/project.assets.json` written by a restore on Windows records
host paths that do not describe a Linux build layer.

**Why the profile is opt-in.** Publishing a container on 5081 while `dotnet watch` holds 5081 is a bind
failure, not a merge. Making `full` the default would break the inner loop for anyone who did not know
to stop it first. Observed rather than assumed, and uglier than "a bind failure" suggests: starting host
Catalog with the container up ran migrations, logged `No migrations were applied`, and *then* died on
`System.IO.IOException: Failed to bind to address http://127.0.0.1:5081: address already in use`
(`SocketException 10048`) — as an unhandled exception, exit code `0xE0434352`, not a clean shutdown.
Two consequences are worth knowing before hitting it. The last successful line in the log is about the
database, so the real cause is a stack frame away from where a reader is looking. And because
`MigrateAsync()` runs before Kestrel binds, a port collision still executes migrations — idempotent
here, but it is why the failure reads as a database event that then crashes.

**Why the containers run as `Development`.** §4.4 confines `MigrateAsync()` to Development, so it is
the only environment in which a service can create its own schema. That is load-bearing rather than
convenient, and two consequences are accepted rather than fixed: `/openapi/v1.json` and `/scalar/v1`
are exposed on loopback, and the console span exporter writes span dumps into the container logs. Both
are part of why `full` is a shape check and not a deployment.

**Floating tags.** `DOTNET_SDK_TAG` and `DOTNET_RUNTIME_TAG` default to `10.0`, so patch releases
arrive without a repository edit — the trade `postgres:17-alpine` already makes. The SDK stays inside
the band `global.json` pins, because `global.json` is copied into the build.

**Two things the measurement changed.** A healthy probe answers in 1.4 ms, but with PostgreSQL stopped
`AddDbContextCheck` blocked for 4.0 s on every probe — which is why the healthcheck carries its own
`--max-time 8` under the 10 s timeout, so a probe ends with a real exit code instead of being
SIGKILLed. And `docker stop` took **0.63 s**, which is the evidence that `exec` in the `ENTRYPOINT`
does its job: dotnet is PID 1 and takes SIGTERM directly, rather than a shell forwarding nothing and
Docker SIGKILLing after the grace period.

**What it exposed.** Bringing the services up on the host's own ports turned a latent test-isolation
defect into a red suite: Ordering's readiness probe had frozen its target URL at registration, so it
dialled `localhost:5081` instead of the factory's unresolvable `.invalid` override, and
`/health/ready` answered 200 rather than 503. Fixed by resolving the target per probe, and pinned by
a guard; see `ARCHITECTURE.md` §5.4. The profile did not cause that defect, but it made it
unavoidable — which is the argument for having the profile.

**Not verified.** No Production-shaped container was ever started, so four behaviours rest on unit tests
and on reading code rather than on observation: that startup fails when `ConnectionStrings__<Service>`
is absent, that `/openapi/v1.json` and `/scalar/v1` are absent, that `MigrateAsync()` is skipped, and
that the health writer omits `description`. The OTLP export path is likewise unexercised end to end —
compose has no collector, so spans have only ever reached the console exporter. And no image was pushed
to a registry or built for a second architecture; everything measured here is local amd64. None of the
three is a gap this profile was meant to close, but "verified in a container" could otherwise be read
as covering them.

### CI as a drift gate, not a deployment pipeline

**Context.** Phase 1's last item. Three failures were possible that nothing between two commits would
catch: a warning, which `TreatWarningsAsErrors` turns into a build break but only for whoever happens
to build; a model change with no migration behind it; and a broken test.

**Decision.** One GitHub Actions workflow, `.github/workflows/ci.yml`, one job: build in Release, run
all 517 tests, then run `dotnet ef migrations has-pending-model-changes` per service. Triggers on a
push to `main` and on every pull request. Publishes nothing. *(The "publishes nothing" part is
superseded 2026-12-17 by Task 3 — see the next entry. The drift gate and the one-job verify stand.)*

**Why one job.** The suite runs in about a minute. Splitting build, unit and integration across
parallel jobs would pay for a second restore and an artifact handoff to save less than the handoff
costs.

**Why Release.** It is what `docker/Dockerfile.service` publishes, so the pipeline tests the
configuration that ships rather than the one that is convenient locally.

**Why the drift gate earns its step even though the tests already catch drift.** Measured, because the
answer is not the obvious one. Adding an unmapped property to `Product` and running Catalog's
integration suite failed **35 of 40 tests** — but not with a missing column. EF Core throws
`PendingModelChangesWarning` from inside `MigrateAsync()`, so the test host never starts. That check is
Development-only, because §4.4 confines `MigrateAsync()` to Development: in a real deployment nothing
runs migrations at startup, the warning never fires, and the same drift surfaces much later as a
`42703` on the first query selecting the column. The gate covers that path, and it names the problem —
"Add a new migration" — instead of leaving 35 host-startup failures to be read back to a cause.

**Declined, with the cost recorded.** *(Partly superseded 2026-12-17 by Task 3: the image build and
the publish now exist, on main only. The cache, the vulnerability scan and the deployment stay
declined.)* No image build, so nothing catches a broken
`docker/Dockerfile.service` — add it when a Dockerfile change has actually gone unnoticed, not before.
No NuGet cache, because `setup-dotnet`'s `cache: true` wants a lock file this repository does not
generate. No `dotnet list package --vulnerable`, even though the revisit trigger for it was "once CI
exists" and has now fired. No publish, no registry, no deployment.

**Two traps the workflow records rather than rediscovering.** In `dotnet ef`, `-c` is `--context`, the
DbContext name: `-c Release` fails with `No DbContext named 'Release' was found`, while the same `-c`
means configuration to `dotnet build` and `dotnet test`. Every flag in the workflow is long-form for
that reason. And the gate needs no database, but only because `dotnet ef` runs the app in Development
by default, where `appsettings.Development.json` supplies a connection string that is never dialled —
setting `ASPNETCORE_ENVIRONMENT` in the workflow would make `RequireConnectionString` throw at startup
and fail the gate for a reason that has nothing to do with drift.

### CI publishes the images to ECR over OIDC

**Context.** Task 3 (`docs/tasks/03-publish-images.md`, 2026-12-17). The owner built six images on a
laptop and pushed them by hand. Instead, every commit on `main` that passes CI gets its six images
in ECR, tagged with that commit. This replaces the "publishes nowhere" decision above in that scope
and no further: **CI still deploys nothing.**

**Decision.** A second job in `ci.yml`, `needs: verify`, on push to `main` only — documentation
commits included, because a path filter would skip a code change whose first run failed and was
followed by a documentation commit; ECR keeps five tags, so storage stays bounded. GitHub OIDC
assumes the IAM role `agenticshop-github-publish` (one-hour session) in `deploy/aws/github.tf` — the
state that is not destroyed. Trust policy: `StringEquals` on **both** `aud` and `sub`, no wildcard
anywhere. The role can push to the six repositories and nothing else: no delete action, no `ecr:*`;
`GetAuthorizationToken` on `*` is the one action AWS offers no narrower resource for. Tag: the first
7 characters of the commit SHA, the same as `git rev-parse --short HEAD`. `deploy/eks/deploy.ps1`
lost its default tag — a stale default pointed at an image without authentication.

**The traps, each of which fails quietly or publicly:**

- **The immutable `sub`.** Repositories created after 2026-07-15 use GitHub's immutable subject with
  numeric owner and repository ids: `repo:unalman@8218105/AgenticShop@1384010565:ref:refs/heads/main`.
  The familiar `repo:unalman/AgenticShop:...` form would never match, and the only symptom is
  `Not authorized to perform sts:AssumeRoleWithWebIdentity`. Verified against the repository with
  `gh api repos/unalman/AgenticShop/actions/oidc/customization/sub` (`sub_claim_prefix`); the prefix
  is a Terraform variable with that default.
- **No `environment:` on the job.** An environment changes the `sub` claim and the role stops
  matching.
- **Permissions on the publish job only.** The workflow default stays `contents: read`, so the job
  that runs the tests can never request an AWS identity.
- **Immutable tags on a re-run.** Before building, ask ECR whether the tag exists and skip it if it
  does. Only `ImageNotFoundException` means "missing"; any other error (denied, wrong region,
  network) fails the job instead of being read as "not there". Build all missing images first, then
  push, so a broken Dockerfile publishes nothing.
- **The repository and its Actions logs are public.** `mask-aws-account-id: true`; the role ARN is a
  GitHub secret (`AWS_PUBLISH_ROLE_ARN`) only because it contains the account id; the README's
  `gh secret set` command pipes `terraform output` straight into the secret and prints no ARN.
- **Third-party actions pinned to full commit SHAs**, version in a comment, looked up with `gh api`
  — never written from memory. A tag can be repointed; a SHA cannot.

**Out of scope, deliberately:** deploying to EKS (the platform is destroyed between sessions, so
there is usually nothing to deploy to), changing the tag retention, vulnerability gates, layer
caching, multi-architecture images.

**Status.** Code written and verified locally 2026-12-17 (`terraform plan`, `actionlint`, local
builds of all six images, the tag-exists logic against a stubbed `aws`). **Applied 2026-12-18** —
the owner ran plan/apply and set `AWS_PUBLISH_ROLE_ARN`. The first attempt failed quietly on
expired credentials in that terminal (the provider fell through to EC2 IMDS, which is the symptom
of an empty credential chain, not a network fault), and `gh secret set --body (terraform output …)`
before apply yields an empty body — the order that works is apply, then output, then the secret.
Verified live on two consecutive `main` runs (`b3d5104`, `87e692e`): the OIDC login succeeded and
all six repositories carry both tags. `b3d5104` was then deployed to the recreated platform and the
smoke settled an order with a real Cognito token — the chain CI → ECR → EKS is measured, not assumed.

---

### Helm for the app release — not Kustomize, and not the platform

**Context.** Task 4 (`docs/tasks/04-helm.md`, 2026-12-18). The deploy scripts templated manifests by
hand (`REGISTRY/`, `:TAG`, `REGION` string substitution) and kept near-duplicate kind/EKS copies. The
roadmap's "Helm/Kustomize" item is resolved as **Helm only**: for this project's needs (two environment
variants, image tags, one-command deploy) they overlap fully, and Helm adds release history and
rollback, which the scripts lacked. Kustomize's extras — patching upstream charts, GitOps overlays —
have no subject here. One tool per problem.

**Decision.** One chart, `deploy/helm/agenticshop`, with `values-kind.yaml` and `values-aws.yaml`.
It covers the **app release only**: three Deployments and Services, the three migration Jobs as hooks
(`pre-install,pre-upgrade,pre-rollback`, `before-hook-creation`), and the EKS `auth-config` ConfigMap.
`helm upgrade --install --rollback-on-failure --timeout 10m`. The platform — Postgres, RabbitMQ,
namespaces, storage class, secrets, the logging agent, database-init — stays raw and script-managed.

**The traps, each measured or load-bearing:**

- **Hook ordering is why the platform stays out.** Pre-install/pre-upgrade hooks run *before* the
  release's main resources. Migration hooks need a reachable database and broker; if Postgres and
  RabbitMQ were main resources of the same release, a fresh install would migrate against nothing.
  The scripts apply them first, exactly as before.
- **Secrets never enter the chart or `--set`.** Helm stores rendered values in its release Secret;
  a password passed through is duplicated into release metadata and an upgrade could rotate it.
  kind's published-placeholder secrets moved verbatim to `deploy/kind/secrets.yaml`; EKS keeps
  generating them once and reusing them.
- **Helm adopts nothing.** Resources already applied by `kubectl` carry no Helm ownership metadata,
  and the first `helm install` fails on them. The transition deletes the old app Deployments,
  Services and Jobs once; from then on the release owns them.
- **Helm 4 renamed `--atomic` to `--rollback-on-failure`.** The spec was written against v3; winget's
  current stable is 4.3.3, and CI pins the same version. `--atomic` still works but warns.
- **Rollback re-runs the migrations** (`pre-rollback`): EF bundles check their history table, so a
  re-run is idempotent and the ordering guarantee holds on the way back too.
- **The auth divergence is one conditional**, not a redesign: kind reads HS256 values from the
  per-service Secret; EKS reads issuer/clientId from `auth-config` and never a signing key.

**CI gate.** The verify job installs Helm (`azure/setup-helm`, SHA-pinned, version matched to the
deploy scripts) and runs `helm lint` plus `helm template` for both values files; a surviving
`REGISTRY/`/`:TAG`/`REGION` placeholder fails the job. A template that stops substituting fails CI,
not a deploy.

**Status.** Verified on kind 2026-12-18: deploy + `SMOKE OK`; upgrade `local → roll-a → roll-b` with
the running pods' images asserted at each step; `helm rollback` to the `roll-a` revision returned the
pods to `roll-a` and smoked green; two consecutive same-tag deploys succeeded (revisions 5 and 6).
**The EKS leg was verified live the same day** (owner re-applied the platform): `deploy.ps1 -Tag d307143`
installed revision 1 with the migration hooks completing before the services; smoke passed; an upgrade
to `c8d9c95` and `helm rollback 1` restored `d307143` with the pre-rollback hooks re-running; smoke
passed again.

### A real ingress: nginx on kind, an internet-facing ALB on EKS

**Context.** Task 5 (`docs/tasks/05-ingress.md`, 2026-12-18). The MVP had no front door: kind exposed
three NodePorts, EKS exposed nothing and asked for `kubectl port-forward`. The roadmap's "a real
ingress" item follows Helm. Two questions were settled with the owner before the spec was written,
and both took the industry-standard option: **on EKS the APIs become reachable from the internet**
(an internet-facing ALB), and each environment gets **its own standard controller** rather than one
tool everywhere.

**Decision.** One `Ingress` named `agenticshop` in the Helm chart (`templates/ingress.yaml`), shaped
by values: kind renders **host-based** rules (`catalog.localhost` and friends through ingress-nginx,
the kind project's documented choice); EKS renders **one path-based** rule through the AWS Load
Balancer Controller — `alb.ingress.kubernetes.io/scheme: internet-facing`, `target-type: ip`, class
`alb`. The split follows the three disjoint route prefixes (`/api/v1/products|stock|orders`); the
controllers are installed by the **scripts** (kind: the pinned official provider manifest,
`controller-v1.15.1`; EKS: the official chart `eks/aws-load-balancer-controller` version 3.8.0), and
Terraform gains only the controller's **Pod Identity role** (`lb_controller.tf`) plus the
`kubernetes.io/role/elb = 1` tags the controller discovers ALB subnets by.

**Why internet-facing, and why now.** "Nothing is reachable from the internet" was a consequence of
having no authentication, not a goal. Task 2 earned the change: every API answers 401 without a
Cognito token, and Catalog reads — the only anonymous surface — were public by design from the start.
An internal ALB would have kept the port-forward ritual and taught nothing. The ingress's own smoke
assertion is the auth pair: `GET /api/v1/products` → 200 without a token, `GET /api/v1/stock/...` → 401.

**The traps, each measured or load-bearing:**

- **Host-vs-path is forced by DNS, not taste.** kind has no DNS name to path-split, and the ALB has
  no domain to host-split. `*.localhost` needs no hosts-file edits — but a 2026-12-19 measurement
  sharpened who resolves it: **curl and browsers special-case `.localhost` to loopback themselves**
  (Linux resolvers do too), while the **Windows OS resolver does not** — `ping` and .NET clients
  (`Invoke-WebRequest`) fail on the name. The kind hosts work from curl and browsers, which is how
  they are used; the ALB is reached by its generated DNS name until a domain exists.
- **`/health` stays off the ingress.** All three services answer on the identical path — a shared
  front door cannot route it — and publishing liveness/readiness to the internet is not a goal.
  Probes stay cluster-internal.
- **TLS is deferred with the domain.** No domain means no ACM/Let's Encrypt certificate, and a
  self-signed cert teaches nothing the deferred item won't teach better. Listeners are HTTP:80;
  kind's port 443 mapping was left out on purpose.
- **The controller's IAM is Pod Identity**, copying the fluent-bit/EBS-CSI shape (`pods.eks.amazonaws.com`
  principal, association on `kube-system`/`aws-load-balancer-controller`): no OIDC provider resource,
  no annotations, no keys in the cluster. The policy JSON is the official document for the pinned
  version, re-fetched — never hand-edited — when the chart is bumped; the two versions move together.
- **ingress-nginx's admission webhook has `failurePolicy: Fail`**, so the deploy waits for both
  admission Jobs to complete before the Helm release creates the Ingress; an early apply would be
  rejected, not queued.
- **kind's `extraPortMappings` apply only at cluster creation** — a cluster predating the port-80
  entry must be deleted once. The v1.15.1 provider manifest binds the node's ports via `hostPort`
  and needs only `kubernetes.io/os: linux`; the `ingress-ready` label older guides required is gone.
- **Windows PowerShell 5.1 reads BOM-less scripts as ANSI.** A UTF-8 em dash inside a *string*
  decodes to bytes containing U+201D — which PowerShell treats as a string delimiter — so one
  decorative dash in a `Write-Host` broke parsing of the whole file. Comments are immune (existing
  files are full of dashes). Keep deploy-script *strings* ASCII.

**Status.** kind leg verified 2026-12-18 (cluster recreated for the port mapping): ingress-nginx
rolled out, `catalog.localhost` answers, the 401 pair holds, smoke green. **The EKS leg was verified
live the same day** (the owner applied the 41-resource platform): `deploy.ps1 -Tag 208139f` passed
all seven steps first try — the controller chart installed rev 1, the app release rev 1, the
migration hooks Completed, and the Ingress ADDRESS populated inside the five-minute poll. Over the
internet: products → 200 and token-less stock → 401 on the first attempt, then the full smoke with
all three legs pointed at the ALB — order 202 `Pending` → `Confirmed`, stock 10→8 — with its rows
and the temporary Cognito user cleaned up after; the port-forward smoke ran unchanged. Teardown
added one rule: **delete the namespace before `terraform destroy`, because the ALB belongs to the
controller, not to Terraform** — the Ingress finalizer holds the deletion until the ALB is
de-provisioned, so nothing billable is orphaned (`elbv2` → `[]`).

---

### A YARP gateway: pass-through, one ingress rule, no-dependency health

**Context.** Task 5 gave each environment a real ingress, but the routing intelligence stayed in
infrastructure configuration: nginx and the ALB each split the three `/api/v1` prefixes themselves,
and each environment expressed the split differently (three host rules vs. three path rules). The
roadmap's next item was an API gateway, deferred since Phase 0. The owner lifted the deferral on
2026-12-19 with two decisions that shape everything below: authentication is **pass-through**, and
the scope is **routing plus observability parity only**.

**Decision (2026-12-19): `AgenticShop.Gateway`, a fourth deployment that is not a fourth service.**
YARP (`Yarp.ReverseProxy`, pinned 2.3.0 in `Directory.Packages.props` — verified against NuGet, not
memory) routes the same three prefixes from its own `appsettings.json`. No database, no domain, no
auth registration, no DTOs, port 5080, image `agenticshop/gateway` with no `-migrations` twin.

**Why a gateway at all, when the ingress already routes.** The split moves out of per-environment
infrastructure config and into one application config that is identical on kind, EKS and compose
(the in-cluster Service names are the same in all three), leaving the ingress exactly one rule.
That is the seam future cross-cutting work hangs on — rate limiting, mTLS, aggregation — and it
hides topology: callers know one address, not three prefixes. Both payoffs are latent today, which
is precisely why the scope is parity: a gateway that *changes* behaviour without a measured need is
the ceremony §8 exists to refuse. Every existing assertion — the test baseline, both smoke scripts,
the `http/*.http` files, the NodePort side doors — passes through this task untouched.

**Why auth is pass-through, not centralised.** Validating at the gateway would create a second
enforcement point whose absence changes meaning: the side doors (kind NodePorts 5081–5083, EKS
port-forwards) and the east-west hop (Ordering → Catalog, which never enters the gateway) do not
pass through it, so the services must keep validating every token regardless. Gateway-side
validation would therefore be duplicated work *and* an invitation to weaken the services'. The
behavioural guard `TheGatewayNeverAnswers401Itself` pins the decision: a tokenless request must be
answered by the downstream, and a challenge header from the proxy fails the suite.

**The routing shape.** One ingress rule in both environments: `/api/v1` (Prefix) → `gateway:8080`;
kind adds the host `agenticshop.localhost`, EKS leaves the host empty. The old `ingress.hosts` map
becomes a single `ingress.host` string. A side effect worth recording: kind's old per-service host
rules used path `/` and therefore exposed each service's `/health` on the host — the new `/api/v1`
path closes that, making AGENTS.md's "`/health` is never routed" true on **both** legs for the
first time. The NodePort side doors stay service-direct on purpose: they are how the smoke scripts
reach the services, and how a gateway failure is told apart from a service one.

**Health with no dependencies.** The gateway's `/health` is an empty `AddHealthChecks()` — it owns
no database and must not probe the services it routes to, or one downstream outage would take the
front door out of rotation and turn a partial failure into a total one (the §8 health rule, applied
one level up). Because the report is dependency-free, readiness *can* safely be `httpGet /health`
here — the one probe difference from the services, earned rather than copied.

**Traps measured during implementation** — the reason the tests assert propagation instead of
trusting documentation:
- `traceparent` rides the forwarding hop only because `AddServiceTracing` is called with
  `instrumentHttpClient: true`, the same flag Ordering uses. The bare runtime does not inject it;
  the OpenTelemetry HttpClient instrumentation does, and YARP's forwarding call goes through the
  same `System.Net.Http` diagnostics. Without the flag the correlation chain silently ends at the
  gateway — no error, just orphaned downstream spans.
- YARP writes two Information lines per forwarded request ("Proxying to ...", "Received HTTP
  response ..."), duplicating the access-log line — the EF-noise shape from a different direction.
  Silenced to `Yarp.ReverseProxy: Warning` in the shipped `appsettings.json`, which keeps the
  forwarder's own `ForwardingError` warning (observed on the 502 path) and any Error.
- In a `WebApplicationFactory`, `builder.Configure(...)` **replaces** the minimal-hosting pipeline:
  measured, every endpoint including `/health` answered 404. Prepending test middleware — here,
  supplying the loopback `RemoteIpAddress` an in-memory test server lacks, so YARP's
  X-Forwarded-For transform has something to append — needs an `IStartupFilter`.
- A connection failure to a cluster is YARP's own **502**, matching §4.7's failed-dependency
  bucket; an unmatched path is the framework's bare **404** — parity with the services, *not* a
  ProblemDetails document, because `AddProblemDetails` maps exceptions and a missing route raises
  none. The gateway's exception handler exists for its own faults only; its EF arms are
  unreachable and stay implemented because the shared base declares them abstract.
- **`*.localhost` is resolved by the client, not by Windows** (measured during the kind leg):
  curl and browsers special-case it to loopback — `curl http://agenticshop.localhost/...` works
  with no hosts-file edit — but `ping` and .NET's `Invoke-WebRequest`/`Dns.GetHostAddresses` fail
  with "no such host", while `nslookup` resolves it only because the configured public resolver
  (1.1.1.1) implements the RFC 6761 special case. Task 5's docs claimed blanket "Windows 10+"
  resolution; they were corrected. Verifying the kind front door from a script means curl, or
  `--resolve agenticshop.localhost:80:127.0.0.1` to pin the address and keep the Host header.

**The ordering constraint.** `deploy/aws` grows by exactly one repository plus its lifecycle policy
(19 → 21 resources), and CI's publish job fails hard on `RepositoryNotFoundException` — only
`ImageNotFoundException` means "missing" — so the owner must apply that plan **before** the first
push containing the gateway.

**Revisit:** gateway *features* when a need is measured — rate limiting came first, lifted by the
owner rather than by abuse (the next entry); caching waits on measured read pressure; TLS stays the
ingress's job until a domain exists.

---

### Rate limiting at the gateway: per-IP fixed window, explicit XFF trust

**Context.** Task 6 built the gateway as pure routing and left its features behind the "only when a
need is measured" rule. The owner lifted **rate limiting alone** on 2026-12-22 with no measured
abuse — the need is pedagogical, recorded here honestly — and chose the three shapes: partition
**per client IP**, **fixed window** (100 permits / 60 s), **one policy** for every route. Caching,
mTLS, discovery and load/chaos stay deferred.

**Decision (2026-12-22): the front door answers 429 when one client overruns its share, and only
then.** Framework built-in `Microsoft.AspNetCore.RateLimiting` — no package, no Terraform, no image
change. The limits live in the gateway's `appsettings.json`, validated at boot (§7: a limiter
running on values nobody meant is either an outage or an open door). The chart carries the one
environment-shaped value: the XFF trust list (`gateway.knownNetworks` → env).

**Why the partition key is the *resolved* client.** Behind nginx or the ALB the socket peer is the
proxy: partitioning on the raw `RemoteIpAddress` would put every client on the internet in one
bucket — the first script kiddie becomes everyone's outage, with nothing failing loudly. The
gateway therefore processes `X-Forwarded-For`, trusting exactly the one hop that appends the real
client, named per environment: kind's pod CIDR `10.244.0.0/16` (the nginx pods), EKS's VPC CIDR
`10.0.0.0/16` (the ALB's ENIs). This is the repository's **first and only `ForwardedHeaders`
consumer**, flipping Task 6's "nothing reads these headers"; the three services still read none,
and the render gate cross-checks that neither environment's CIDR leaks into the other's render.

**Trust is explicit and fail-closed.** `ForwardedHeadersOptions` clears the framework defaults and
trusts only what configuration names — and when the list is **empty**, `Program.cs` switches XFF
processing **off** (`ForwardedHeaders.None`). That is not stylistic: an empty list was *measured*
to still honour the header, so the compose/dev shape (no proxy in front) would have let any client
pick its own partition. With `None`, the socket peer is the client and a spoofed header is inert.

**The traps, all measured on the first red run rather than predicted:**

- The framework's rejection status defaults to **503**, not 429 — which §4.7 semantics would read
  as a dependency failure. `RejectionStatusCode` is set explicitly.
- `Retry-After` is **not** emitted on rejection by default; the documented `OnRejected` callback
  reads the window's remaining time off the rejected lease and writes the header.
- `ForwardedHeadersMiddleware` trusts a **loopback peer implicitly**, whatever the lists say — an
  in-process test of "untrusted client spoofs XFF" must move the simulated peer off loopback (the
  test factory injects a TEST-NET address), or it exercises nothing.
- An **empty trust list still honours XFF** (see above) — the framework's empty-list semantics are
  not fail-closed, so this code makes them so.
- On .NET 11, `ForwardedHeadersOptions.KnownNetworks` is deprecated (**ASPDEPR005**, superseded by
  `KnownIPNetworks` over `System.Net.IPNetwork`) — and `TreatWarningsAsErrors` turns using the
  deprecated property into a build error.

**Health is exempt inside the partitioner**, not at the ingress: Kubernetes probes the pod
directly, and a 429 on a probe would pull the pod from Service endpoints under load — one client's
burst becoming an outage (§8's rule, now applied to the limiter). The exemption is asserted by a
test that also proves the limiter around it is live, so "exempt" cannot silently degrade to "off".

**Alternatives declined.** Sliding window / token bucket: more knobs for a smoothness nobody has
needed; the fixed-window boundary artifact (up to 2× permits across a seam) is accepted and
recorded. Per-route or per-service policies: route metadata plus a measured reason to differ.
A distributed limiter: needs a shared store (Redis — §8 declines it); the state is in-memory and
per pod, honest at `replicas: 1`, and the code says so — a replica bump multiplies effective
capacity rather than breaking anything, but it changes what "100/min" means.

**Revisit:** when replicas exceed 1 (per-pod semantics), when a client legitimately needs per-route
limits, or when abuse gives a per-token or caching rule a measured reason.

---

## Topology and boundaries

### Three separate hosts, not a modular monolith

**Context.** The project owner was offered a modular monolith (one host, three modules), three
hosts, or a split-ready-contracts compromise, and chose three separate hosts.

**Why.** Real network hops from day one, so the failure modes the later phases teach actually
exist. The cost is service discovery, HTTP failure handling and three times the boilerplate —
accepted deliberately.

**Revisit:** never for this project; the point is the distribution.

### Shared infrastructure library — deferred through Phase 0, extracted at the start of Phase 1

**Context.** With three services, a shared kernel is the obvious move, and built-in
`ProblemDetails` alone is not enough to avoid one: the validation filter, the correlation
middleware, `IRequestContract` and the exception-handler skeleton were copied three times, roughly
500 lines each.

**Decision (2026-09-24): do not extract during Phase 0.** The trigger this entry's earlier form
named fired before the third copy was written and was put to the project owner, who chose to defer.
The reasoning held: a shared assembly created on day one becomes a coupling magnet and a
version-lock across independently deployable services, and extracting early freezes the handler's
shape before Serilog, OpenTelemetry and resilience policies change it. Ordering proved the point by
needing two things the other services do not — a 502 bucket and an `orderId` extension on failures —
which would have been retrofitted into a shared surface had the library existed first.

**Decision (Phase 1): extract, now.** `src/AgenticShop.Shared/` holds the filter, the middleware,
`IRequestContract` and `ProblemDetailsExceptionHandler`. It is designed against four consumers —
the three services plus the Serilog/telemetry wiring still to come — which is what the deferral
bought.

**Three problems the extraction had to solve, and how.**

- **The boundary guard forbade it.** `Directory.Build.targets` rejects any `ProjectReference` from a
  project under `src/` to another under `src/`, which is exactly what a shared library needs.
  Rather than move the library outside `src/` or blanket-disable the guard, `Directory.Build.props`
  declares `AgenticShopSharedProject` once and the target exempts that single filename. A reference
  between two services is still a build error, and this was re-verified by probing it after the
  change. The shared project is itself under `src/`, so it remains forbidden from referencing any
  service — the dependency only points one way.
- **Ordering's two divergences had to become shared surface, not forks.** `ExceptionClassification`
  carries an optional `Extensions` dictionary, so `orderId` is data rather than a subclass override;
  the 502 arm stays in Ordering's `ClassifyDomain`, because "a dependency failed" is only
  expressible where a dependency exists. The base class therefore holds the arms that mean the same
  thing everywhere and delegates the rest — `ClassifyDomain` (virtual, defaults to null),
  `UniqueViolationDetail` and `ConcurrencyDetail`.
- **Two structural guards silently stopped working.** `RequestContractCoverageTests` and
  `ContractSchemaAlignmentTests` discovered a service's DTOs via `typeof(IRequestContract).Assembly`.
  With the marker in the shared project that scans an assembly containing no DTOs, so each guard
  would have passed having matched nothing — the vacuous-guard failure mode arriving through a new
  door. Each now anchors on one of its own contract types. `TheCoverageCheckIsNotPassingVacuously`
  is what turned this from a silent hole into a red build.

**Rejected:** a marker property on each service `.csproj` to exempt the reference. It would let any
project opt itself out of the boundary guard; exempting one filename cannot.

**Still never shared, in any phase:** the per-service structural guards (`TestPostgreSql.Image`,
`ComposeConfigurationTests`, `TestHostIsolationTests`, `ContractSchemaAlignmentTests`,
`RequestContractCoverageTests`) and the test harness. Sharing them would require the integration
assemblies to reference each other, which is the coupling the whole design avoids — see "Structural
guards are re-derived per service" below.

**Cost of having waited, paid:** the filter's three copies had already drifted in their XML doc
comments, and the handler's had drifted in structure — Catalog's was a 3-tuple, Ordering's a
4-field record. Executable code was identical in the first two and nearly so in the third, so the
drift was cosmetic rather than behavioural, but it is the predicted failure mode and it is why the
extraction is not optional maintenance.

### One PostgreSQL container hosting three databases

**Context.** The alternatives were three containers, or one database with three schemas.

**Decision.** One container, three databases, one per service.

**Why.** Three containers cost three volumes, three ports and three healthchecks to buy
isolation that roles provide anyway. One database with three schemas makes accidental coupling
structurally possible. Migration to separate instances later is a `pg_dump`/`pg_restore` per
database.

**Trade-offs accepted.** Shared CPU, IO and `max_connections`; one backup unit rather than
three. Both irrelevant at this scale and both disappear in Phase 4.

**Important correction.** An earlier draft of the documentation claimed cross-service access
was impossible "even by accident". That was false and was caught in review: the bootstrap role
was a superuser that connected to any database. The claim is now true because of per-service
roles, and `verify-db-isolation.sh` proves it. **A boundary enforced only by a comment is not
a boundary.**

### Per-service roles via ownership, not grants

**Decision.** Each role *owns* its database; `REVOKE ALL ON DATABASE ... FROM PUBLIC` removes
the default public `CONNECT`.

**Why ownership.** Since PostgreSQL 15 the `public` schema is owned by `pg_database_owner`, so
the owning role can create tables — which EF Core migrations require — with no `GRANT` and no
`ALTER DEFAULT PRIVILEGES` plumbing. Fewer moving parts, and privileges cannot drift as new
tables appear.

### PostgreSQL published on loopback only

`127.0.0.1:${POSTGRES_PORT:-5432}:5432`. Binding `0.0.0.0` exposed a superuser login, with a
password published in a committed file, to every host on the local network. Found in review.
`ComposeConfigurationTests` now fails if the binding regresses.

### RabbitMQ, in compose's default profile

**Context.** Phase 2 needs a broker, and compose already had a two-profile shape: the default
profile starts infrastructure, `full` adds the containerised APIs. The obvious move was to file the
broker under `full` with the other new containers.

**Decision (2026-10-23).** `rabbitmq:4-alpine` in the **default** profile, publishing only its AMQP
port on `127.0.0.1`. Nothing published to it when it landed — Ordering's outbox was the next
increment. It carries traffic now: Ordering's `OutboxPublisher` and Stock's outcome publisher both
write to it, and both consumers (**D16**, **O20**) read from it.

**Why the default profile rather than `full`.** `full` exists for one concrete reason: a container
binding 5081 while `dotnet watch` holds 5081 is a bind failure, not a merge. That reasoning is about
the three APIs and does not transfer. A broker has no host-process equivalent, no port collision and
nothing to opt out of — and putting it behind `full` would leave `dotnet watch`, the loop Phase 2 is
developed in, with no broker to publish to. The asymmetry is deliberate and is stated in the compose
header so it does not read as an oversight.

**Why no management plugin.** It would publish a second port (`15672`) and add guard surface for a
browser UI that no code needs. Queue depth and consumer count are readable without it:
`docker compose exec rabbitmq rabbitmqctl list_queues name messages consumers`. Revisit if observing
broker state becomes a frequent enough task that the CLI is friction.

**Why the healthcheck does not look like the services'.** The alpine image ships no `curl` — the same
gap `docker/Dockerfile.service` installs it to close — so the probe uses the broker's own
`rabbitmq-diagnostics -q ping --timeout 8` rather than copying the HTTP shape. The `--timeout 8`
under Docker's `timeout: 10s` preserves the ordering the services argue for, so a slow probe exits
with a real status instead of being SIGKILLed. Verified rather than assumed: the probe logged
`exit=0 | Ping succeeded` and the container reached `healthy`.

**Accepted divergence: the broker user is `administrator`.** This is the one place where the broker
does *not* follow the least-privilege shape PostgreSQL has, where the superuser bootstraps and no
application uses it. RabbitMQ's `RABBITMQ_DEFAULT_USER` / `RABBITMQ_DEFAULT_PASS` create the default
user with the `administrator` tag and there is no environment variable that creates a scoped one; a
scoped user needs either a mounted `definitions.json` — loaded verbatim, so it cannot carry a
substituted credential without writing a literal one into a committed file, which is exactly what
`ComposeConfigurationTests` forbids — or `rabbitmqctl` calls at startup, which need `administrator`
anyway. Declaring exchanges and queues needs `configure` on the vhost, not the tag, so the privilege
is wider than the workload requires. Accepted for a loopback-bound throwaway container with published
placeholder credentials; **revisit the moment the broker is reachable off-machine.**

**Why a named volume.** Phase 2 declares durable queues, and a durable queue on an ephemeral
container loses its contents on every recreate, which would make redelivery behaviour impossible to
reason about locally. `docker compose down -v` destroys it exactly as it destroys the database.

**What this did not unblock.** A broker with nothing publishing to it is infrastructure, not a
pattern. The outbox became justified only when Ordering could write an order row and an event in one
transaction, and the inbox only when a consumer could be handed the same message twice — so the inbox
row stayed in "Deliberately not done" and the outbox was still to be written. **Both have since
landed, and the inbox row has left that table**: the outbox in O19, the inbox in D16 and O20. This
paragraph records the ordering, not the current state.

**One trap this change creates, recorded because it is silent.** Compose interpolates the whole file,
so `${RABBITMQ_DEFAULT_USER:?...}` fails on *every* compose command — including `up -d db`, which
does not use the broker — until `.env` gains the two new variables. A `.env` copied before Phase 2
must be refreshed from `.env.example`.

---

## Data

### `xmin` as the concurrency token, declared as a `uint` shadow property

**Context.** `UseXminAsConcurrencyToken()` is the documented Npgsql approach and **does not exist
in Npgsql 10** — verified against the assembly binary, not just the XML docs. **Re-checked on 11.0.0
when the TFM moved (2026-12-02): still absent**, so this decision is unchanged by the migration.

**Decision.** Declare it manually instead:

```csharp
builder.Property<uint>("xmin").IsConcurrencyToken().ValueGeneratedOnAddOrUpdate();
```

The mechanism that makes this work — and the proof that it emits no DDL — is in `ARCHITECTURE.md`
§4.3.

**Why concurrency tokens at all.** Without one, two overlapping writes both succeed and the second
silently discards the first. On `Product` that is a lost price update; on `StockItem` it is
overselling. The stakes differ per service, which is why the testing burden does too.

### Unique indexes named through a `public const`

Each service's exception handler branches on the constraint name to produce an accurate 409
message, so leaving the name to EF's convention would let a rename silently make every unique
violation report the wrong cause.

The fallback arm matters as much as the named ones: a unique index added without a matching case
reports "The value conflicts with an existing record" rather than misattributing the conflict.
Every handler is tested for that.

---

## API and error contract

### Minimal APIs, not controllers

Less ceremony, and one endpoint group per resource maps cleanly onto the eventual service
split. **Consequence that matters:** Minimal APIs do **not** validate body DTOs automatically —
that is MVC `[ApiController]` behaviour — hence `DataAnnotationValidationFilter`.

### No repository, service or `Application` layer

Handlers call the `DbContext` directly. At this size an extra layer is indirection without
benefit. **Revisit:** if a use case needs to coordinate two aggregates or an external call
inside one transaction.

**The revisit fired once.** Ordering's `OrderPlacer` is the collaborator this entry reserved room
for — no interface, one caller, one public method, in `Endpoints/` beside its caller. That is the
whole of the concession: `Application/` is still not a folder that exists, and a second
collaborator must be argued for on its own merits rather than inherited from this one. Detail in
`src/AgenticShop.Ordering/docs/DECISIONS.md` → O1.

### `BadHttpRequestException` answered with its own `StatusCode`

**Context.** Found in review: malformed JSON, an empty body, a non-numeric body field and a
non-numeric query parameter all returned **500**. All four arrive as `BadHttpRequestException`,
which carries `StatusCode = 400`, and the handler fell through to the catch-all.

**Decision.** A switch arm reading `badRequest.StatusCode`, not a hardcoded 400.

**Why not hardcode 400.** An oversized body is a 413; hardcoding would reintroduce the same
class of bug. Also note these failures occur during **binding**, before the validation filter
runs, so no filter can catch them — and they include query and route parameters, which have no
DTO at all.

### Client cancellation is not an error

`OperationCanceledException` with `RequestAborted` set logs at `Debug` and returns `false`,
handing it back to the framework. Otherwise every aborted request becomes a false-alarm Error
entry. The arm is guarded on `RequestAborted` so a genuine internal timeout still counts as a
fault.

### No exception message ever reaches the client

`detail` is `null` for domain 400s and all 500s. Those messages carry internal parameter names
and are formatted with the server's culture — observed live as `-5,00` on this Turkish-locale
host. They are logged, where the correlation id ties them to the response.

### The handler decides severity, and `Microsoft.EntityFrameworkCore.Update` is silenced

**Context.** EF logs every `SaveChanges` failure at Error with a full stack trace before
rethrowing, and cannot know whether it was handled. A routine duplicate-key 409 emitted roughly
40 lines; a genuine failure emitted two Error entries.

**Decision.** Set the category to `"None"` in `appsettings.json` (not the Development file —
the reasoning is environment-independent). All three services now say `"Fatal"` instead, because
Serilog's `LogEventLevel` has no `None` member and an unrecognised name is parsed as a level switch,
which throws at host build time; `Fatal` is the effective equivalent, as EF Core never logs there.

**Why this is not a loss.** The handler logs unhandled failures at Error *with* the exception
object, so the inner chain and stack traces survive. Only the component that knows whether an
error was handled should classify its severity.

**Rejected alternative.** A custom `ILoggerProvider` filtering by exception type. That is real
machinery, and this entry used to say Phase 1's Serilog work would replace it. **It did not, and it
could not** — the premise was wrong. A Serilog `ILogEventFilter` was built to inspect the exception
on EF Core's sibling `Database.Command` entry and suppress only the failures the handler answers as
4xx; its tests passed and it never fired, because **EF Core attaches no exception to that event**.
The information the filter needed does not exist at the moment the event is written, and cannot: EF
logs before the handler runs. See `KNOWN-ISSUES.md` → Observability, which records the correction
and the level-based answer that replaced it.

### Log the whole exception chain for handled rejections

**Context.** After the client-leak fix, the non-5xx log carried `exception.Message` — for a
`DbUpdateException`, EF's wrapper saying only "see the inner exception for details". The
useful `SqlState` and `ConstraintName` were in the inner exception and unlogged.

**Decision.** `DescribeForLog` walks the chain outermost-first, capped at depth 5, joined with
`->`. `PostgresException` gets dedicated formatting.

**Why the whole chain and not just the root.** Both ends carry different information: for a
binding failure the outer message names the parameter and only the inner one says why; for a
database failure the reverse is true.

### Correlation id replaced, not rejected

An over-long or malformed inbound `X-Correlation-Id` is discarded in favour of a freshly minted
id. Refusing the request would turn a tracing concern into an availability one, and the value is
untrusted input that ends up in a response header, the ProblemDetails body and every log line.
Accepted charset is ASCII letters, digits and `-_.`, max 128 characters — enough for a GUID, a
W3C trace id or a prefixed token.

### OpenAPI and Scalar are Development-only

A publicly reachable Scalar UI is an interactive attack surface.

### `RequireConnectionString` resolved lazily, validated eagerly

**Context.** A first attempt read `GetConnectionString("Catalog")` into a local before
`Build()`. That froze the value before `WebApplicationFactory.ConfigureAppConfiguration` could
override it, so **the integration tests silently ran against the developer's own compose
database** while the Testcontainers container sat unused. Found because an E2E check saw a stray
row.

**Decision.** Resolve inside the `AddDbContext` callback (lazy, so overrides apply) and call
`RequireConnectionString(app.Configuration)` after `Build()` (eager, so a missing value fails
at startup rather than on the first request).

**Revisit:** never. `TestHostIsolationTests` guards it.

---

## Validation

### An endpoint filter, not FluentValidation

**Context.** Minimal APIs do not validate body DTOs. Without something, `Contracts/` attributes
are decorative and an over-length SKU reached PostgreSQL, which rejected it and surfaced as a
500.

**Decision.** A ~185-line `IEndpointFilter` using `System.ComponentModel.DataAnnotations`. No
new dependency.

**Rejected alternatives.** FluentValidation (new dependency, more ceremony); moving length rules
into the domain (duplicates the EF column configuration); controllers (loses Minimal APIs).

### `IRequestContract` marker, not namespace detection

**Context.** The first implementation detected DTOs by namespace. A DTO in any other folder was
silently not validated — the same silent-failure class as the bug being fixed.

**Decision.** An explicit marker interface, plus `RequestContractCoverageTests` which reflects
over `Contracts/` and fails the build if any `*Request` type omits it. That test also asserts it
matches at least two types, so it cannot pass vacuously if the naming convention changes.

### Recursion, because `Validator.TryValidateObject` does not cascade

**Context.** Catalog has no nested DTO, so nothing broke. But Ordering's `CreateOrderRequest`
will carry a `Lines` collection, and copying a non-cascading filter would validate the top level
and silently skip every line.

**Decision.** The filter recurses into nested objects and collections, reporting full member
paths. A second bug was found while testing it: a collection must be traversed **by element**,
because reflecting over a `List<T>` yields `Count` and `Capacity`, so property-only recursion
validated nothing below the first level.

---

## Observability

### Built-in logging, no Serilog yet

Sufficient for one service, and its configuration is about to change anyway. **Revisit:**
Phase 1. **Revisited and adopted in all three services, 2026-10-04.** See the next entry.

### Serilog, adopted in Catalog first

**Context.** Phase 1's logging item. Two observability gaps were waiting on it — EF Core's
`Database.Command` Error entry for a handled 409, and validation rejections leaving no trace at all
— and both were explicitly deferred to "decide with Serilog".

**Decision.** `Serilog.AspNetCore` in all three services. Catalog went first as the reference
implementation, was reviewed, and the rest followed the same day; the helper that began as Catalog's
`CatalogLogging` now lives in `AgenticShop.Shared/Logging/ServiceLogging.cs`, because it turned out
to contain nothing Catalog-specific. Three pieces per service: a `Serilog` configuration section
replacing `Logging`, `AddServiceLogging`, and request logging in the pipeline.

**What it bought.** The shared handler's message templates already carried named placeholders, so
its `{StatusCode}`, `{Method}`, `{Path}` and `{CorrelationId}` became structured properties with no
change to the handler — the migration is additive there. Request logging is what closed the
validation gap: one structured line per completed request, so a 400 from the filter is now visible
along with its path.

**Why request logging makes no severity claim.** The library returns Error for a status above 499 or
a non-null exception. That would put a second Error beside the one the handler writes, so
`ServiceLogging.RequestLogLevel` returns Information unconditionally. Severity stays with the single
component that classified the failure — the same principle that silenced
`Microsoft.EntityFrameworkCore.Update`.

One correction this owed to observation rather than reasoning. The first draft justified the override
by saying Ordering's **handled** 502 would otherwise be logged at Error "beside the handler's single
Warning". Running Ordering against a dead Catalog showed the handler logging that 502 at **Error**,
because its split is `statusCode >= 500`, not handled-versus-unhandled. The override is still right —
it removes a duplicate — but for a plainer reason: the handler already said it, at the level it
chose.

**The trap, worth recording because it is a startup crash.** Serilog's `LogEventLevel` has no `None`
member — that is a `Microsoft.Extensions.Logging.LogLevel` value — and an unrecognised name in
`MinimumLevel:Override` is parsed as a level *switch*, which throws while the host builds. Carrying
the existing `"None"` across verbatim therefore stopped Catalog from starting. It was caught by a
configuration test, not by the build. All three services now say `"Fatal"`, the effective equivalent
since EF Core never logs there.

**The one shared component that did change.** The plan was to touch nothing in `AgenticShop.Shared`,
and the handler and the validation filter were indeed left alone. The correlation middleware was not:
it now pushes the resolved id into Serilog's ambient context, which is what makes
`ARCHITECTURE.md` §4.8's claim that the id is "written to every log line for the request" literally
true — EF Core's lines carry no id of their own. Doing it inside the middleware rather than in a
second one is deliberate. `UseCorrelationId` is registered first, so its scope necessarily wraps
everything downstream; a separate push registered *after* the request logger would already be popped
by the time the completion event is written, and the id would be missing from exactly the line that
summarises the request. That was Catalog's first shape, and the ordering constraint had to be
documented to keep it correct. Folding it in removed the constraint instead.

The cost is that `AgenticShop.Shared` now depends on Serilog. Accepted: all three services use it,
and the push is inert where Serilog is not the active provider.

**Verification.** Each service's unit tests build a logger from that service's *shipped*
`appsettings.json`, copied to the test output, rather than a mirror of it — the mirror is what let
the `"None"` crash hide. The shared policy is specified once, in `AgenticShop.Shared.UnitTests`,
including that the ambient id is popped when the request ends. Catalog and Stock were also run
against the real database: a handled 409 produces one Warning and no Error, and a validation 400
produces a request line where it previously produced nothing.

### Correlation id, not OpenTelemetry

A correlation id is 60 lines and immediately useful. Distributed tracing had nothing to trace until
a second service existed; one now makes an outbound call and the id does cross the hop. What it
still cannot answer is *which call was slow*, because there is no span tree — the gap Phase 1 closes.

**Superseded 2026-10-04** by the next entry, which closed the gap and handled the consequence this
one flagged. Two corrections to the text above, both found by running the services rather than by
reading it:

- The consequence was real and is now done: the id **is** `Activity.Current.TraceId`.
- "A ProblemDetails body carries both ids today" was **not** true when written, and became true only
  once OpenTelemetry was registered. `Results.Problem` takes its `traceId` from `Activity.Id`, which
  is populated only for a *recorded* activity; with no listener there was no `traceId` member at all.
  Both ids do appear now — the same trace id in two formats. See `KNOWN-ISSUES.md` → Observability.

### OpenTelemetry, and the correlation id became the trace id

**Context.** Phase 1's tracing item, and the last observability gap the correlation id could not
close: with no span tree, "which downstream call was slow" was a reading exercise across three logs.

**Decision.** `OpenTelemetry.Extensions.Hosting` plus the AspNetCore, HttpClient, Console and OTLP
packages, configured once in `AgenticShop.Shared/Tracing/ServiceTracing.cs` and called from all three
services. Exporters: console in Development, OTLP only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. No
collector was added to `docker-compose.yml` — that is new infrastructure, and the compose `full`
profile is a separate Phase 1 item.

**The correlation id is now the trace id.** `CorrelationIdMiddleware` resolves
`Activity.Current.TraceId` and nothing else, so the value in a log line, in the `X-Correlation-Id`
response header, in the ProblemDetails body and in a collector's index is one value. This is what the
previous entry said Phase 1 had to do; not doing it would have left two parallel concepts.

**The inbound `X-Correlation-Id` contract changed, and the sanitisation went with it.** The header is
**response-only**: an inbound value is ignored. Adoption is what required `MaxLength` and
`IsAcceptable`, because arbitrary caller text was headed for a header, a body and every log line —
and the guard is *deleted* rather than relaxed, because nothing caller-controlled is used any more.
The id echoed is either runtime-generated or taken from a `traceparent` the W3C propagator already
validated. A caller who wants to choose the id sends `traceparent`, which is the standard mechanism
and now works end to end.

**Rejected: seeding the activity from an inbound `X-Correlation-Id`.** That was the obvious way to
preserve the old contract, and it was examined and dropped for two reasons. Mechanically,
`Activity.TraceId` is read-only once started, so the only correct route is a custom
`TextMapPropagator` registered process-wide — real machinery. And it would have preserved nothing:
every inbound value in the repository (`stock-smoke`, `ordering-smoke`, `correlation-abc-123`,
`manual-smoke-test`) is a human-readable token, not a 32-hex trace id, so all of them would have been
rejected by the seeding rule anyway. The cost of that choice is real and accepted: a hand-run smoke
request can no longer pick a greppable id, and reads it off the response instead. `http/*.http` says
so.

**`CorrelationIdPropagatingHandler` was deleted**, together with the `AddHttpContextAccessor` that
existed only for it. The HttpClient instrumentation injects `traceparent` on every attempt including
retries, so outbound propagation needs no code of ours — and once Catalog stopped adopting the
header, the handler was forwarding something nothing read. Its tests went with it, as did the
resilience test asserting the header survived a retry; that assertion would now be testing
OpenTelemetry, and the reason is recorded in `DownstreamResilienceTests` so nobody reinstates it.

**What could not be done service-by-service.** The plan was Catalog first as the reference, and it did
not survive contact: the middleware is shared, and ASP.NET Core populates `Activity.Current` in a
plain host too, so the contract changed in all three at once. Verified rather than assumed — running
Stock with no tracing registered returned a 32-hex id, and the integration suites of all three
services failed on their correlation assertions before any of them had OpenTelemetry.

**Verification.** All three services run against the real database with a caller-supplied
`traceparent`: the same trace id appeared in Catalog's, Stock's and Ordering's logs; Catalog's server
span carried Ordering's client span as its `ParentSpanId`; and the direct `POST /api/v1/products` span
carried the caller's span id as parent, so joining an existing trace works. Ordering produced server
and client spans for the Catalog lookup, the Stock reserve and the Stock confirm. Polly's retry lines
carry the same id, so a retry is attributable to the request that caused it. All rows the check
created were deleted.

**Not verified.** How many client spans a *retried* outbound call produces — whether the resilience
handler's retries appear as one span or several. The smoke run had no failures to retry, and answering
it needs a collector or a failing dependency mid-trace. Recorded rather than guessed.

**Deliberately not configured:** `RecordException` and span enrichment. A `/health` span filter was on
that list too, until the compose healthcheck started calling the endpoint every ten seconds and its
spans became noise rather than signal; see `ARCHITECTURE.md` §4.9.

### Health checks, split into liveness and readiness

**Context.** `/health` existed in all three services and registered **no checks at all**, so it
answered `Healthy` with PostgreSQL down. That is worse than no endpoint: it is a signal that reads as
verified and is not.

**Decision.** `AddDbContextCheck` on each service's own context, named `database` in all three so a
consumer sees one entry name everywhere. Ordering additionally maps `/health/ready`, which probes
Catalog's and Stock's own `/health`. Catalog and Stock map `/health` only.

**Why two endpoints rather than one.** A liveness endpoint that depends on another service turns one
outage into two: Stock goes down, Ordering reports Unhealthy, an orchestrator pulls Ordering out of
rotation — and Ordering stops answering the reads it could still have served, and stops refusing
placements with an honest 502. Keeping the downstream probe behind a `ready` tag preserves the
distinction without needing an orchestrator to exist yet. Verified live: with Catalog stopped,
Ordering's `/health` answered 200 in 7 ms while `/health/ready` answered 503 and named Catalog.

**Why leaf services get no `/health/ready`.** Their readiness is their database, which is exactly what
`/health` already reports. Two endpoints returning the same thing is ceremony, and nothing consumes a
readiness path separately until Kubernetes arrives. Revisit then, when uniform probe paths across the
three become worth more than the duplication.

**Why the probe does not use the typed clients.** `ICatalogClient` runs through the resilience pipeline
whose total timeout is 35 s, so a *slow* Catalog would make `/health/ready` hang for 35 s and report a
dead Ordering. The probe uses its own `HttpClient` at 2 s with no retry: a probe should fail fast and
say so, not absorb the fault it exists to report.

**Why `Unhealthy` and not `Degraded`.** Degraded maps to HTTP 200, so a consumer would keep routing
placements that cannot succeed.

**Rejected: resolving the probe's `HttpClient` from DI inside the check.** `AddCheck` has no overload
that builds an `IHealthCheck` from the container, so the instance must exist at registration time. The
alternatives were injecting `IServiceProvider` — a service locator, to save one object — or two
subclasses of the same check. One shared client instance is smaller than either. The cost is that
probe calls get no `IHttpClientFactory` handler pooling; for two requests per readiness poll that is
nothing, and they also get no HttpClient instrumentation span, which for a probe is less noise rather
than a loss.

**Measurement that changed the documentation.** Checks run concurrently, not sequentially: Catalog
timing out at 2.02 s and Stock answering in 93 ms produced a `totalDuration` of 2.03 s — the maximum,
not the sum. So `/health/ready`'s worst case is one probe timeout. A stopped downstream on Windows
costs the *full* timeout rather than failing instantly, for the reason O18 records (`localhost` tries
`::1` first), which means the 2 s probe exceeds Kubernetes' default 1 s `timeoutSeconds` — a revisit
point, not a problem today.

**A justification I had to retract.** The response writer gates `Description` on Development, and the
first draft of that rule claimed a failed database check's description exposes host, port and database
name. Running it with the database stopped showed the body contains **no description at all**: EF puts
the exception in `Exception` and leaves `Description` null. The gate stays, because the framework's own
`UIResponseWriter` emits descriptions unconditionally and third-party checks commonly derive them from
exception messages — so the first check added for a broker or a cache could leak through a writer that
had not thought about it. But it is defence in depth, not a fix for a live leak, and the comment now
says so. What does the real work is that `Exception` is never written in any environment.

**Known cost, closed by the compose healthcheck.** The framework logs an Error line per unhealthy
check, so a polled endpoint during an outage produces one Error per poll. That was recorded as a
residual while nothing polled; the `full` profile's ten-second healthcheck made it real, and
`Microsoft.Extensions.Diagnostics.HealthChecks` is now silenced in all three services — the same
resolution the two EF categories got. Verified with PostgreSQL stopped: three failed probes, three
503s in the access log carrying their durations, and no framework Error line. See `KNOWN-ISSUES.md`.

**One justification that measurement retracted.** The first draft of that silencing claimed Docker
retains the probe output, so `docker inspect` names the failing check. It does not. The healthcheck
runs `curl -fsS`, and the `-f` that makes a 503 fail the probe at all also discards the body, so what
Docker retains is `curl: (22) The requested URL returned error: 503` and nothing else. Dropping `-f`
would keep the body and break the exit code — the worse trade, since Docker would then count a 503 as
a successful probe. The check's name is still one request away, in the body of `/health`; what the
access log preserves is the status and the duration, which is what the interval-based reader needs.

### Fluent Bit alone, and JSON outside Development

**Context.** Phase 4's first observability gap on EKS: a service's logs lived only inside its pod
and vanished with it. The goal is narrow — when a service fails, its owner finds the log in
CloudWatch and gets an email. Traces, X-Ray, Container Insights and Prometheus stay out.

**Decision.** One Fluent Bit DaemonSet (`deploy/eks/logging.yaml`), not the
`amazon-cloudwatch-observability` add-on: the add-on runs about five pods and a `t3.small` node
holds 11 total, system pods included. The services write compact JSON outside Development
(`ServiceLogging.WriteToServiceConsole`, `RenderedCompactJsonFormatter`); Development keeps the
text template unchanged. Terraform creates the log group `/agenticshop/services` with 7 days'
retention, the Pod Identity role, the error metric filter, an SNS topic, two alarms and a
dashboard (`deploy/aws/platform/logging.tf`).

**Why JSON.** CloudWatch queries fields, not prose: the metric filter counts `$.level`, and Logs
Insights follows one `CorrelationId` across the three services. The text template renders both as
fragments of a sentence. The `Service` property, enriched from the host's application name, is
what tells the three services' lines apart in one group.

**Why Terraform creates the group, not the agent.** The agent's role allows `CreateLogStream`,
`PutLogEvents` and `DescribeLogStreams` on that one group — no `CreateLogGroup`, no wildcard
resource. A wrong group name then fails loudly instead of silently creating a second group
nothing alarms on, and `terraform destroy` removes the logs with the platform.

**Measured, on the pinned image `aws-for-fluent-bit:2.34.3.20261204`.**

- The AWS image ships the **Fluent Bit 1.9.10 core**, not 2.x: the `rename` filter does not exist
  there and aborts startup ("tried to instance a plugin name that don't exists"). The
  `@l → level` and `@m → message` renames are a lua function instead. The rename itself is
  load-bearing: CloudWatch metric filters reject `@` in a field name — `{ $.@l = "Error" }`
  fails with "Invalid character(s)".
- Information lines carry no `@l` at all (the formatter omits the level at Information), so they
  have no `level` field after the rename; the error filter matches only lines that have one.
- `StatusCode` arrives as a JSON number, not a string; the probe-drop lua compares
  `tostring(record["StatusCode"]) == "200"` so it holds either way.
- The probe drop needs the AND of two fields (`RequestPath = /health` and `StatusCode = 200`),
  which grep alone cannot express; lua does. A failing probe still arrives. Verified locally
  over a crafted CRI file: five lines in, four out — only the healthy probe dropped.
- RabbitMQ's plain-text lines fail the JSON parser and pass through unchanged in `log`, rather
  than being dropped.
- The pod name reaches the stream name without the `kubernetes` filter or any RBAC: tail's
  `Tag_Regex` lifts it from the container log file name into the tag, and `log_stream_prefix`
  makes the stream name contain it.

**Alarms.** Any Error or Fatal within five minutes (Sum over one 300 s period, threshold 0), and
RDS `FreeStorageSpace` below 2 GB — a full disk fails every service at once, and RDS alarms on
nothing by default. Both `treat_missing_data = "notBreaching"`: a quiet period is health. The
metric filter's `default_value = 0` is what keeps a quiet period emitting datapoints at all.
Email goes to `alert_email` only when it is set (nullable, default null, never a real address in
the repository); AWS sends a confirmation link the recipient must click.

**Status.** Code written and verified locally 2026-12-17 — a Production container run, the Fluent
Bit config over a crafted log file, `terraform plan` (38 to add against an empty state). **Applied to
AWS the same day:** every pod's lines arrived and one correlation id followed an order across Catalog
and Ordering. Not exercised: an alarm firing, and its email.

---

## Testing

### Testcontainers, never a mocked `DbContext`

See `ARCHITECTURE.md` §5.1 for the concrete cases only a real PostgreSQL could surface — four from
Catalog, four more from Stock, three more from Ordering. This decision has paid for itself
repeatedly.

### Per-service test projects, not one shared suite

So fixtures do not multiply inside a single assembly. **Trade-off accepted:** each integration
test project spins its own container, so a full `dotnet test` with three services runs three
PostgreSQL containers concurrently.

### Structural guards as tests

Conventions enforced only by prose get violated. Guards exist for the marker interface, DTO-to-column
limit alignment, compose image drift, loopback binding, literal credentials, test-host isolation
and the service boundary. **Trade-off accepted:** `ComposeConfigurationTests` matches compose
text rather than parsing it, so reformatting `docker-compose.yml` can break it — chosen over taking a
YAML parser dependency. Two matching styles are in use and they break differently: most assertions are
substring matches, which a reformat that preserves the text survives, while the loopback-port guard
walks each `ports:` block by **indentation**, because indentation is what separates a port mapping from
the similarly shaped `- ` entries under `volumes:`. That second style is the more brittle of the two —
re-indenting a block breaks it even when every substring still matches — and it is why a compose
reformat needs the suite run rather than a diff read.

### `FrameworkReference` in the unit test project

Needed to unit-test `IEndpointFilter` and `IExceptionHandler`, which are ASP.NET Core types. It
makes the "unit" project depend on the ASP.NET Core shared framework, which is acceptable: these
are components of a web service, and the tests still perform no I/O.

### Parallel concurrency tests are mandatory for any mutable counter

**Context.** Stock's sequential state-machine tests looked thorough and proved almost nothing about
concurrency — the measurements are in `ARCHITECTURE.md` §5.3, and they are unflattering.

**Decision.** Any entity with a mutable counter gets a parallel test. Assertions are
**inequalities** (never oversold, no 5xx, counters agree with committed rows, every request
answered), the exact boundary gets its own *sequential* test, and results are asserted against the
database rather than only the API.

**Why.** `Confirm_Twice_Returns409AndDoesNotShipTwice` passes with the `xmin` declaration deleted.
A test that cannot fail when the safety mechanism is removed is not testing the mechanism.

**Rejected.** Exact-count assertions — flaky, and they test the scheduler rather than the design.
One such assertion did ship, and did hide a server fault behind a tally mismatch; see
`KNOWN-ISSUES.md` → Resolved.

### Structural guards are re-derived per service, not copied

**Decision.** Each service writes guards for the drift *it* can suffer. The three
`ContractSchemaAlignmentTests` share nothing but a name — what each covers is tabulated in
`ARCHITECTURE.md` §5.5.

**Why.** A verbatim copy of Catalog's into Stock would have matched zero properties and passed
vacuously — the exact failure mode its own non-vacuity assertion exists to catch.

**Consequence accepted.** More duplicated guard scaffolding. It is the price of the guards being
worth anything, and it is why the guards are excluded from the Phase 1 shared-library extraction.

### Consumer-driven contract tests without a pact broker

**Decision.** Cross-service wire-format drift is guarded by **two independent assertions per
contract** — the producer pins the field names it emits, the consumer pins the names it reads — not by
a shared captured fixture and not by PactNet or a pact broker. Coverage: the messaging contracts in
both directions (Ordering's `StockEventContractTests` ↔ Stock's `OrderPlacedContractTests`), and the
HTTP product read (Catalog's `ProductResponseContractTests` ↔ Ordering's `CatalogProductContractTests`).

**Why two independent assertions.** The records live in assemblies that must not reference each other,
so nothing at compile time connects them; a renamed field deserialises into a default rather than an
error, and the failure is silent. A shared captured payload both sides read would pass no matter how
the format drifted. Independent assertions mean a rename fails the side that moved, naming the field —
the property consumer-driven contract testing exists to provide.

**Why not Pact.** `ROADMAP.md` named "consumer-driven contract tests (Pact)", and the honest reading is
that the *property* was wanted, not the broker. The drift is already solvable with the pattern the
repository uses for every other structural guard; PactNet plus a pact broker plus provider-state
verification is infrastructure this MVP has not earned, in the same sense CQRS without read pressure is
ceremony. The light pattern closes the named residual — a Catalog `Name` rename read as a silent
default on an order line — without it.

**Trade-off accepted.** The guard pins field names and casing, not behavioural compatibility: there is
no provider-state verification and no can-i-deploy gate. At three services and a handful of contracts
that is proportionate. Revisit if a real behavioural drift bites, or if the contract count grows enough
that hand-maintained pairs stop being cheaper than a broker.

---

## Security and configuration

### Published placeholder credentials

`.env.example` and `appsettings.Development.json` contain literal local-only passwords
(`local_only_bootstrap`, `local_only_catalog`, `local_only_stock`, `local_only_ordering`).

**Why this is acceptable.** The container is loopback-bound, applications use least-privilege
roles, the data is disposable, and the values are named to be unmistakable. Every occurrence is
commented as local-only. Generating random credentials per clone would add friction without
protecting anything real.

**Rejected.** A secret-management system — there is no deployment to manage secrets for.

**Guards.** `ComposeConfigurationTests` fails on a literal credential in the compose file;
startup fails if a connection string is absent, so no non-Development config file needs one;
`UserSecretsId` is declared for anyone who wants different local values.

### Authentication: Cognito, JWT bearer in Shared, and the customer on the order

**Context.** The owner lifted the authentication deferral for Task 2 (`docs/tasks/02-authentication.md`,
2026-12-17). The MVP's APIs were unauthenticated, which is fine on a loopback-bound laptop and a
throwaway local cluster, and the one thing that had to exist before anything could be exposed.

**Decision.** Amazon Cognito issues tokens; no service stores a password or builds a login endpoint.
JWT bearer is configured once in `AgenticShop.Shared/Authentication/ServiceAuthentication.cs`, with a
deny-by-default fallback policy and an admin policy keyed on the Cognito group `admin`. Access:
Catalog reads public, writes admin; Stock entirely admin; Ordering placement any signed-in user,
reads owner-only. The order's owner is the token's `sub`, stored as `Order.CustomerId`; someone
else's order answers **404, not 403**, so its existence is not revealed. The idempotency key becomes
per-customer: primary key `(customer_id, key)` under the unchanged constraint name, migration
`AddCustomerOwnership` backfilling `legacy-unowned` and then dropping the default. Local runs, kind
and tests use the same code with a symmetric HS256 `local_only_` key; a real deployment validates
RS256 against the issuer's metadata, with no signing key anywhere outside Development.

**The traps, each of which fails quietly:**

- **Cognito access tokens carry no `aud`.** Audience validation is off; `OnTokenValidated` checks
  `client_id` and `token_use = "access"` instead. Without that check an ID token is accepted as an
  access token.
- **`MapInboundClaims = false`**, or `sub` arrives renamed to a long SOAP-era URI and every owner
  lookup silently finds nothing. The role claim is `cognito:groups`.
- **Pipeline order**: `UseAuthentication`/`UseAuthorization` after `UseCorrelationId`, request logging
  and `UseExceptionHandler`. Let the framework insert them and a 401 loses its correlation id.
- **The migration bundle needs no Auth values** — measured: `RequireAuthSettings` runs after
  `Build()`, which EF's design-time host intercepts, so the bundle starts without them (it fails
  later, on the database connection, as expected). The connection-string validation fires inside
  registration, which is why that one *does* need injecting.
- **A symmetric key outside Development logs one startup warning** — it is the local/test mode, not
  a real deployment.

**Guards.** Real signed tokens over HTTP, no fake authentication handler (a fake would skip exactly
the checks above); the anonymous-endpoint set is asserted against the host's own `EndpointDataSource`;
each service's unit tests assert the shipped non-Development `appsettings.json` carries no signing
key; the migration test seeds rows at the previous migration and proves they survive.

**Status.** Applied to AWS 2026-12-17: the EKS smoke test signed in through Cognito and its order was
confirmed, which is the only exercise the RS256 path has had — no automated test covers it. Cognito
lives in `deploy/aws` (not `platform`) so users survive a platform destroy.

### Fail fast on missing configuration

A service that boots, reports healthy, and then 500s on every request is worse than one that
refuses to start. See the lazy/eager resolution decision above.

### `launchSettings.json` with a single `http` profile

The generated `https` profile was dropped: the services talk plain HTTP locally and dev certs
only add friction. Fixed port 5081 is worth more than local TLS at Phase 0. **Known trap,
documented rather than fixed:** `dotnet run` always applies `launchSettings.json`, whose profile
pins `ASPNETCORE_ENVIRONMENT=Development` and overrides the command line. Use
`--no-launch-profile`.

---

## Deliberately not done

Each was considered and declined, with the phase that would justify it:

| Declined | Why not yet |
|---|---|
| Redis | No cache pressure, and the store it was meant to hold already exists: `OrderIdempotencyKey` is a PostgreSQL table in Ordering's own database, reached through `OrderingDbContext.IdempotencyKeys`. **Removed from `docs/ROADMAP.md` in December 2026 rather than deferred to a phase** — the project owner's stated target is an MVP deployed to Kubernetes for testing, and a second datastore buys nothing on the way there. It is still not to be added: `AGENTS.md` §8 moved it from "still deferred" to "do not add at this size", which is the honest reason it was declined. Re-earning it needs measured read pressure on Catalog, not a plan |
| Authentication / authorization | **Lifted 2026-12-17 by the project owner (Task 2)** — see "Authentication: Cognito, JWT bearer in Shared, and the customer on the order" under Security and configuration. The customer identity column on `Order` and the per-customer idempotency key shipped with it |
| Kubernetes / Helm, YARP gateway | Phase 4 — **all three delivered**: Helm (Task 4), a real ingress (Task 5), and the gateway, **lifted 2026-12-19 by the project owner** (Task 6) → "A YARP gateway: pass-through, one ingress rule, no-dependency health". The first gateway feature followed: **rate limiting, lifted 2026-12-22** (Task 7) → "Rate limiting at the gateway: per-IP fixed window, explicit XFF trust". Caching and mTLS / service discovery stay deferred until a need is measured |
| CQRS, DDD tactical patterns, event sourcing | No read pressure, no aggregate boundaries to enforce |
| Reservation expiry / `ExpiresAtUtc` | Phase 3. Release is an explicit call only; no background worker. The cost became concrete with Ordering: a release that fails during compensation strands the hold, and nothing lifts it. Since Phase 1 the same worker would also lift a stranded idempotency claim |
| Payment / any money movement | Not in scope at any phase. It is also what keeps the confirm-phase residual survivable — a `PartiallyConfirmed` order strands *inventory*, not money. Adding a payment step would turn it into a financial inconsistency. The prerequisite stated here was wrong twice over: the outbox has since landed (Ordering **O19**), and the saga never did and is no longer planned (Ordering **O22**) — but O22 names payment as exactly the second step that would re-earn a saga, so the decline stands for a stronger reason than the one recorded here |
| Compensating return-to-stock for a confirmed reservation | Stock's `Confirmed` is terminal by decision D3 and confirm decrements `quantity_on_hand`, so undoing one needs a new inventory-adjustment transition with its own audit trail. Ordering records a terminal `PartiallyConfirmed` order instead — see `src/AgenticShop.Ordering/docs/DECISIONS.md` → O14 |
| CORS policy | No browser client |
| HTTPS, HSTS, tightened `AllowedHosts` | No domain: §8 defers TLS termination until one exists, and HSTS and a real `AllowedHosts` are the same decision waiting on it. **Rate limiting left this row 2026-12-22** — lifted by the project owner (Task 7) → "Rate limiting at the gateway: per-IP fixed window, explicit XFF trust" |
| Stock list/paging endpoint | Nothing needed it; symmetry is not a reason |

**Polly / resilience was on this list until Phase 1 closed it.** It was declined for as long as
retrying could double-reserve stock, and the ordering held: idempotency keys landed first (Ordering
O17), then `Microsoft.Extensions.Http.Resilience` on Ordering's typed clients (Ordering **O18**).
O18 is also where the deferral's stated reasoning turned out to be incomplete — server-side
idempotence was necessary but not sufficient, because Stock reports a duplicate reserve as a 409 that
Ordering's client reads as a refusal. Stock's own D9 (no server-side retry on `xmin` conflict) was
about the HTTP reserve endpoint and is now historical — the consumer that replaced it nacks and
requeues once, then drops — but the contention it produces is still open.

**The inbox was on this list until Phase 2b closed it (2026-10-23).** Both services register their
consumer — Stock's `OrderPlacedConsumer` (**D16**) and Ordering's `StockOutcomeConsumer` (**O20**) —
and each writes its `InboxMessage` row in the same `SaveChangesAsync` as the state change that row
records, so the dedup is decided by the database rather than by a prior read. Its prerequisite was
settled well before it was needed: `OrderPlaced` has carried a stable message id since the first event
was designed, which is the part that was cheap to decide early and expensive to retrofit.

**Serilog was on this list until Phase 1 closed it.** Adopted on 2026-10-04 — in Catalog first as
the reference implementation, then in Stock and Ordering the same day. See "Serilog, adopted in
Catalog first" above, including the `"None"` level that crashes a Serilog host at startup.

**OpenTelemetry was on this list until Phase 1 closed it too.** Adopted 2026-10-04, in all three
services at once — unlike Serilog, this one could not be staged per service, because the correlation
id lives in shared middleware and ASP.NET Core populates `Activity.Current` regardless. See
"OpenTelemetry, and the correlation id became the trace id" above. It is the only item on this list
whose adoption **removed** a documented public contract: inbound `X-Correlation-Id` is no longer
adopted, and the sanitisation that existed to make adoption safe was deleted with it.

**Service Dockerfiles were on this list until Phase 1 closed them.** Added 2026-10-22 as one shared
`docker/Dockerfile.service` behind an opt-in `full` compose profile. The deferral's reasoning held
right up to the point it stopped being true: the APIs did run on the host for a fast inner loop, and
they still do unless `--profile full` is asked for. What closed it was not a change of preference but
Phase 1 itself — health checks and tracing are properties of a *running* system, and until now there
was no way to observe the three as containers rather than as three processes sharing one machine. See
"One Dockerfile for three services" above.

**CI was on this list until Phase 1 closed it too.** Added 2026-10-22 as one GitHub Actions workflow,
and it is the last item Phase 1 named. This was the easiest deferral on the list to justify and the
easiest to over-justify: with no deployment there was nothing to build a pipeline *for*, so what
arrived is a gate rather than a pipeline, and keeping that distinction is the whole decision. See "CI
as a drift gate, not a deployment pipeline" above.

**RabbitMQ was on this list until Phase 2 opened it.** Added 2026-10-23 as `rabbitmq:4-alpine` in
compose's default profile. The deferral's stated reason — "nothing is asynchronous" — stayed true
right up to the phase whose job is to make something asynchronous, which is the sequential-earning
rule working as intended rather than a change of preference. It is also the first item closed by a
phase that has only just started: the broker arrived **before** anything published to it, because the
outbox and the event contracts were the next increment and neither could be written against a broker
that did not exist. Those increments have since landed — the outbox is the paragraph below, the
consumers and their inboxes are **D16** and **O20** — so this paragraph records the ordering, not the
current state. See "RabbitMQ, in compose's default profile" for the shape it arrived in, including
the `administrator` tag it accepts and the credential guard hole it exposed.

**The outbox was on this list until Phase 2 opened it too, one increment behind the broker.** Added
2026-10-23 on Ordering's producer side only: `outbox_messages`, an `OutboxPublisher` hosted service
and an `OrderPlaced` contract — see
`src/AgenticShop.Ordering/docs/DECISIONS.md` → **O19**. Nothing consumed the message when it landed
and reservation was still synchronous, so a placement behaved exactly as it did before; both changed
in the two increments that followed, when Stock's `OrderPlacedConsumer` (**D16**) and Ordering's
`StockOutcomeConsumer` (**O20**) were registered and the synchronous reserve was deleted. The
sequencing is the interesting part: the broker landed first precisely because an outbox without
somewhere to publish is dead weight, and the outbox landed before any consumer because publishing
without one is the dual-write bug it exists to prevent. Each arrived when the increment before it
made it necessary, not before.

The correction this row carried is worth keeping now that the outbox exists, because it changed where
the row went. Placement runs **two** `SaveChangesAsync` calls: the idempotency claim in `ClaimAsync`,
before any reservation, and the order + lines + key completion in `WriteAsync`. An outbox row is
atomic with the order only in the second, which is where it is written; the claim transaction holds no
order row to be atomic with. Stock's reserve genuinely is one save, committing the counter and the
reservation row together.
