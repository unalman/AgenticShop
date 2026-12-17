# AgenticShop on AWS — step 1: budget alert, image registry and identity

The first increment of Phase 4's AWS leg, in Terraform. It creates nothing that runs: one monthly
budget with e-mail alerts, six private ECR repositories (an API image and a migration image per
service), the Cognito user pool that issues the tokens the services validate, and the OIDC role
GitHub Actions assumes to publish images. VPC, RDS and EKS come later.

Nothing here is reachable from the internet. The APIs now require bearer tokens (Task 2), but they
are still not published — authentication is not a reason to expose them.

| File | What it holds |
|---|---|
| `versions.tf` | Terraform and provider versions, region, default tags |
| `variables.tf` | Inputs, with validation |
| `budget.tf` | The monthly budget and its three alerts |
| `ecr.tf` | The repositories and their clean-up policy |
| `cognito.tf` | The user pool, its app client and the `admin` group |
| `github.tf` | The GitHub OIDC provider and the publish role |
| `outputs.tf` | Values needed for pushing images, configuring auth and connecting CI |

All commands are PowerShell, run from `deploy/aws`.

## 1. Once: prepare

Install Terraform, then open a new terminal so it is on `PATH`:

```powershell
winget install --id Hashicorp.Terraform --exact
```

In the AWS console, enable MFA on the root user, then create an IAM user with MFA for daily work and stop
using root. That user needs permission to manage Budgets, ECR, Cognito and IAM (the OIDC provider and
publish role), plus the AWS managed policy `SignInLocalDevelopmentAccess` for `aws login`. Do not
create an access key.

Create your variables file and put your own e-mail address in it. It is gitignored:

```powershell
Copy-Item terraform.tfvars.example terraform.tfvars
```

## 2. Each session: sign in

`aws login` opens the browser and yields temporary credentials. The second line points this terminal, and
so both Terraform and the AWS CLI, at that profile:

```powershell
aws login --profile agenticshop --region eu-central-1
$env:AWS_PROFILE = "agenticshop"
aws sts get-caller-identity
```

**Check the account number in the last output before going on.** Each credential lasts
about 15 minutes, and reading them through the profile lets them be renewed. Do not copy them into
`AWS_ACCESS_KEY_ID` and friends: those copies expire mid-session and take precedence over the profile.

## 3. Plan, then apply

```powershell
terraform init
terraform plan -out step1.tfplan
terraform apply step1.tfplan
```

- `init` downloads the AWS provider and writes `.terraform.lock.hcl`, which **is** committed.
- `plan` changes nothing. On a new account expect **19 to add, 0 to change, 0 to destroy**: one budget,
  six repositories, six lifecycle policies, three Cognito resources (pool, client, `admin` group),
  and three GitHub resources (OIDC provider, publish role, its policy).
- `apply` runs exactly the saved plan, without a further prompt.

## 4. Push an image by hand (the fallback)

CI does this automatically now (§5): every push to `main` that passes the tests gets its six images
in ECR, tagged with the first 7 characters of the commit. Push by hand only to rebuild a tag the
lifecycle policy has expired, or before CI is connected. With Docker running. The tag is the Git
commit, so commit first or the tag will not describe the image:

```powershell
$registry = terraform output -raw registry
$region = terraform output -raw region
$tag = git rev-parse --short HEAD
$ecr = "$env:USERPROFILE\.docker-ecr"
New-Item -ItemType Directory -Force $ecr | Out-Null
Set-Content "$ecr\config.json" '{"credHelpers":{"unused.invalid":"desktop"}}' -Encoding ascii
cmd /c "aws ecr get-login-password --region $region | docker --config $ecr login --username AWS --password-stdin $registry"
docker build --provenance=false -f ../../docker/Dockerfile.service --build-arg SERVICE=AgenticShop.Catalog -t "$registry/agenticshop/catalog:$tag" ../..
docker --config $ecr push "$registry/agenticshop/catalog:$tag"
aws ecr list-images --region $region --repository-name agenticshop/catalog
```

Two Windows problems shape the login, both measured here:

- A PowerShell pipe can put a UTF-8 byte order mark in front of the password, which ECR rejects with
  `400 Bad Request`. `cmd` pipes it unchanged.
- The ECR password is too long for Windows Credential Manager, so Docker fails with `The stub received
  bad data`. The separate `--config` folder makes Docker keep it in a file instead; the dummy
  `credHelpers` entry is what stops Docker from picking the Windows store again. The file holds the
  password unencrypted for its 12 hours, so finish with `docker --config $ecr logout $registry`.

`--provenance=false` pushes one plain image instead of an index plus untagged attestation manifests. Tags
are immutable, so pushing a different build under the same tag is rejected.

## 5. Connect CI to ECR

Once, after `apply`. The publish job in `.github/workflows/ci.yml` assumes the role over OIDC — no
AWS key is stored in GitHub, and the credentials expire by themselves. Only a workflow on `main` of
this repository can assume it; a pull request or a fork cannot. Store the role ARN as a repository
secret, from `deploy/aws`, so the ARN is never printed:

```powershell
gh secret set AWS_PUBLISH_ROLE_ARN --body (terraform output -raw github_publish_role_arn)
```

It is a secret only because the ARN contains the account id, and **the repository and its Actions
logs are public**. After this, every push to `main` that passes CI publishes its six images; re-runs
skip tags that already exist (tags are immutable). CI still deploys nothing — `deploy/eks/deploy.ps1
-Tag <commit>` remains a deliberate, manual step.

## 6. Cognito users

The pool allows **admin-created users only** — there is no public sign-up. No users live in Terraform:
their passwords would end up in the state file. Create one in the console (Cognito → user pools →
`agenticshop` → Users) or with the CLI, then add it to the `admin` group if it should write Catalog and
Stock:

```powershell
$pool = terraform output -raw user_pool_id
aws cognito-idp admin-create-user --user-pool-id $pool --username you@example.com --region eu-central-1
aws cognito-idp admin-add-user-to-group --user-pool-id $pool --username you@example.com --group-name admin --region eu-central-1
```

The app client has no secret and allows SRP, refresh and admin-user-password flows;
`ALLOW_USER_PASSWORD_AUTH` is deliberately off. `deploy/eks/smoke.ps1` creates and deletes its own
temporary user through these same admin APIs. The services need only the issuer and client id
(`auth_issuer`, `auth_client_id` outputs) — never a password or a signing key.

## 7. Tear down

```powershell
terraform destroy
```

This deletes the repositories **and every image in them**, the budget alert, the Cognito pool
**with every user in it**, and the OIDC provider and publish role (CI can no longer push until they
are applied again). Images can be rebuilt from Git; users cannot. To keep the alert or the
users while other things still run, leave this step in place: empty repositories store nothing, and
an unused pool costs nothing.

## Why it is built this way

- **The budget does not stop spending.** It sends e-mail, hours after the fact. Destroying unused
  resources is the real control.
- **Credits are excluded from the budget.** By default they net usage down to about zero, so the alert
  would stay silent while they drained.
- **State is a local file.** `terraform.tfstate` is how Terraform knows what it owns. Losing it does not
  delete anything, but Terraform forgets those resources. Never commit it; it can contain secrets.
- **Terraform manages AWS, `kubectl` manages Kubernetes.** The manifests in `deploy/kind` stay as they are.
