# Task 2: authentication and order ownership

Start only after task 1 is finished and committed. The design below is decided. Implement it, verify it,
report. If something here contradicts the code or cannot work, stop and say so.

## Rules for this task

- Read `AGENTS.md`, every service's own `AGENTS.md`, and `docs/ARCHITECTURE.md` §4 and §5 first.
- The project owner has lifted the authentication deferral in `AGENTS.md` §8 for this task. That overrides
  any agent definition that still forbids it. Every other deferral stands: no gateway, no new layers.
- **Never run `terraform apply`, `terraform destroy`, `kubectl apply`, `kubectl delete` or `docker push`.**
  `terraform fmt`, `init`, `validate` and `plan` are fine.
- Never print or commit a token, password, `terraform.tfstate`, `*.tfvars` or the AWS account id.
- Do not commit, stage or push. Do not touch `.vscode/`, `scratch/` or `.env`.
- Never weaken an existing test to make it pass. Giving its client a token is fine; deleting or loosening
  an assertion is not.
- Record `dotnet test` results before you change anything.

## Goal

Every API knows who is calling. A customer sees only their own orders, and only an administrator changes
products or stock. Nothing is exposed to the internet in this task.

## Decisions

| Question | Decision |
|---|---|
| Who issues tokens | Amazon Cognito on AWS. We store no passwords and build no login endpoint |
| How services check them | JWT bearer, `Microsoft.AspNetCore.Authentication.JwtBearer` 11.0.0, configured once in `AgenticShop.Shared` |
| Local, kind and tests | The same code with a symmetric signing key instead of Cognito |
| Administrator | Membership of the Cognito group `admin` |
| Order owner | The token's `sub` claim |
| Someone else's order | **404**, not 403, so its existence is not revealed |
| Ordering to Catalog | No token needed, because reading products is public |
| RabbitMQ messages | Unchanged. Do not add the customer to any event |

## Access rules

| Endpoint | Who |
|---|---|
| Catalog `GET /api/v1/products` and `/{id}` | anyone |
| Catalog `POST`, `PUT`, `DELETE` | `admin` |
| Stock, every endpoint | `admin` |
| Ordering `POST /api/v1/orders` | any signed-in user |
| Ordering `GET /api/v1/orders/{id}` | the order's owner |
| `/health`, `/health/ready` | anyone; Kubernetes and Ordering's readiness check call them |
| OpenAPI and Scalar, Development only | anyone |

**Deny by default**: set a fallback policy that requires a signed-in user and mark public endpoints
`AllowAnonymous`, so a forgotten endpoint is closed. A side effect is that an unknown URL without a token
answers 401 rather than 404; that is accepted.

## 1. `AgenticShop.Shared/Authentication`

One registration method used by all three services, plus the policy name and claim names as constants.

| Key | Meaning |
|---|---|
| `Auth:Issuer` | required; for Cognito, `https://cognito-idp.<region>.amazonaws.com/<pool id>` |
| `Auth:ClientId` | required |
| `Auth:SigningKey` | optional; at least 32 bytes |

- No `SigningKey`: signing keys come from the issuer's metadata, and only RS256 is accepted.
- With `SigningKey`: only HS256 with that key, and no metadata request. Outside Development, log one warning
  at startup that this is not for a real deployment.
- Missing or malformed values stop startup with a message naming the key, like the existing `Require...`
  checks. Read configuration lazily, for the reason `docs/ARCHITECTURE.md` §5.4 gives.

Cognito traps, each of which fails quietly:
- **Access tokens have no `aud` claim**, so audience validation must be off. In its place, after validation,
  reject the token (401) unless `client_id` equals `Auth:ClientId` **and** `token_use` equals `access`.
  Without that, an ID token would be accepted.
- Set `MapInboundClaims = false`, or `sub` is renamed. Use `cognito:groups` as the role claim.
- Issuer, lifetime and signature checks stay on.

Call `UseAuthentication()` and `UseAuthorization()` explicitly, after `UseCorrelationId()`, request logging
and `UseExceptionHandler()`, and before the endpoints. If you leave them out, the framework inserts them
first, and rejected requests lose their correlation id. 401 and 403 may have empty bodies.

## 2. Ordering: ownership

- `Order` gets `CustomerId`: string, required, at most 128 characters, set only in `Order.Create` and
  guarded like the other arguments. Not in `OrderResponse` and not in any event.
- The endpoint reads `sub` and passes it to `OrderPlacer`. A request body must never name the customer. A
  valid token without `sub` is 401.
- `GET /{id}` filters by id **and** customer in the same query.

**The idempotency key must belong to the customer.** Today the key alone is the primary key, so a second
customer sending the same key would be shown the first customer's order.

- `OrderIdempotencyKey` gets `CustomerId`; the primary key becomes `(customer_id, key)`.
- Every lookup uses both, in `TryReplayAsync` as well as the claim in `OrderPlacer`.
- Two customers may use the same key and each get their own order.

**Migration**: one, named `AddCustomerOwnership`. Existing rows receive `legacy-unowned`, and the column
default is then removed in the same migration, so the database has no default afterwards. No
`HasDefaultValue` in the model. Replace the primary key without losing rows.

## 3. Configuration

- `appsettings.Development.json`, all three services: issuer `https://agenticshop.local`, client id
  `agenticshop-local`, and a signing key starting with `local_only_` and at least 32 bytes, commented as a
  published placeholder. The same key everywhere, so one token works on all three services.
- No other `appsettings` file may contain `Auth:SigningKey`. Add a test for that.
- `deploy/kind`: the same placeholder values, through a Secret. kind runs as Production.
- `deploy/eks`: `Auth__Issuer` and `Auth__ClientId` from a ConfigMap that `deploy.ps1` fills from Terraform
  outputs. Never `Auth__SigningKey`.
- Run each migration image without the `Auth` values. If the bundle refuses to start, give the migration
  Jobs the values too, in kind and in EKS.

## 4. Terraform: `deploy/aws/cognito.tf`

In `deploy/aws`, **not** `deploy/aws/platform`, so users survive when the platform is destroyed.

- A user pool where only administrators create users, a strong password policy, email as the sign-in name.
- An app client with no secret. Allowed flows: SRP, refresh token, and `ALLOW_ADMIN_USER_PASSWORD_AUTH`.
  Do not enable `ALLOW_USER_PASSWORD_AUTH`.
- The group `admin`. No users in Terraform: their passwords would end up in the state file.
- Outputs: `auth_issuer`, `auth_client_id`, and the pool id. Update the README and its resource count.

## 5. Scripts

- `scripts/new-dev-token.ps1`: prints an HS256 token for the local configuration. Parameters `-Subject`,
  `-Admin`, `-Minutes` (default 60). It must refuse a key that does not start with `local_only_`. Works in
  Windows PowerShell 5.1 with no modules.
- `deploy/kind/smoke.ps1`: a `-Token` parameter, sent on every request. Without one, it mints an admin
  token with the script above.
- `deploy/eks/smoke.ps1`: create a temporary Cognito user with a random password, add it to `admin`, sign in
  with `admin-initiate-auth` and pass the **access** token to the kind smoke test. Delete the user in
  `finally`, also after a failure. Never print the token or password.
- `http/*.http`: add the header with a variable, not a real token.

## 6. Tests

Use real signed tokens from a small helper, not a fake authentication handler; a fake would skip everything
that matters here. Give the existing fixtures' default client a token. The helper lives in each
integration test project, following the repository's rule that test assemblies do not share code.

For every service, over HTTP:
- no token, expired, wrong key, wrong issuer, wrong `client_id`, `token_use` of `id`, and an unsigned
  (`alg: none`) token are each 401;
- a signed-in user who is not an administrator gets 403 on administrator endpoints;
- a 401 still carries `X-Correlation-Id`;
- the complete list of endpoints that allow anonymous access equals the table above. Read it from
  `EndpointDataSource`, so a new public endpoint breaks the test.

For Ordering:
- another customer's order is 404;
- the same idempotency key from two customers creates two orders, and neither sees the other's;
- the same customer repeating a key still gets the original order;
- the parallel same-key test still holds;
- the migration keeps an order and an idempotency row that existed before it.

For Shared, unit tests: each missing or invalid configuration value stops startup.

Keep `CatalogProductContractTests` and Ordering's service-boundary tests passing: Ordering must still read
products without a token.

## 7. Documentation

- `AGENTS.md` §8: move authentication from deferred to permitted, in the style of the entries around it,
  with the traps someone would otherwise repeat. Update the test counts in §1.
- `docs/DECISIONS.md`: replace the authentication deferral row and record the decisions above. Ordering's
  `docs/` gets the ownership and idempotency change.
- `docs/ROADMAP.md`: code written, **not applied**. The READMEs of `deploy/aws`, `deploy/kind` and
  `deploy/eks` no longer say the APIs have no authentication.

The images in ECR tagged `488ce10` do not contain this code. Say in the EKS README that new images must be
built and pushed, then deployed with `deploy.ps1 -Tag <commit>`.

## Verify and report

1. `dotnet build AgenticShop.slnx`: 0 errors, 0 warnings.
2. `dotnet test AgenticShop.slnx`: real numbers, before and after.
3. `dotnet ef migrations has-pending-model-changes` for Ordering reports none.
4. `terraform fmt -check`, `validate` and `plan` in `deploy/aws`. Report only the final `Plan:` line, and
   confirm it changes and destroys nothing.
5. Search the diff for tokens, keys and account ids. The only key present is the `local_only_` placeholder.

Finish with: files changed, results of each step above, what you could not verify, anything odd you noticed.
