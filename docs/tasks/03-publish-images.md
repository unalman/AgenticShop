# Task 3: GitHub Actions publishes the images to ECR

The design below is decided. Implement it, verify it, report. If something here contradicts the code or
cannot work, stop and say so instead of choosing a different design.

## Rules for this task

- Read `AGENTS.md`, `.github/workflows/ci.yml`, `deploy/aws/README.md`, `deploy/eks/README.md` and
  `docs/DECISIONS.md` → "CI as a drift gate, not a deployment pipeline" first.
- The project owner has approved this work. It replaces the "publishes nowhere" decision, in the scope
  described here and no further.
- **Never run `terraform apply`, `terraform destroy`, `kubectl`, `docker push`, `gh secret set` or
  `gh workflow run`.** The owner runs those. `terraform fmt`, `init`, `validate` and `plan` are fine.
- Never print, copy or commit `terraform.tfstate`, `*.tfvars`, `*.tfplan`, passwords or the AWS account id.
  **The repository and its Actions logs are public.**
- Do not commit, stage or push. Do not touch `.vscode/`, `scratch/` or `.env`.
- Change no C# file. This task needs none.

## Goal

Today the owner builds six images on a laptop and pushes them by hand. Instead, every commit on `main` that
passes CI gets its six images in ECR, tagged with that commit.

```text
push to main -> verify job (existing) -> publish job -> short-lived AWS credentials over OIDC -> ECR
```

## Decisions

| Question | Decision | Why |
|---|---|---|
| AWS access | GitHub OIDC and an IAM role | No AWS key is stored in GitHub; the credentials expire by themselves |
| Who may assume the role | Only a workflow on `main` of this repository | A pull request or a fork must not be able to push |
| Where | A second job in `ci.yml`, `needs: verify` | Images exist only for commits that passed the tests |
| When | Every push to `main`, documentation commits included | A path filter skips a code change whose first run failed and was followed by a documentation commit. ECR keeps five tags, so storage stays bounded |
| Tag | The first 7 characters of the commit SHA | The same as `git rev-parse --short HEAD` in this repository today |
| Out of scope | Deploying to EKS, changing the tag retention, vulnerability gates, layer caching, multi-architecture images | The platform is destroyed between sessions, so there is usually nothing to deploy to |

## 1. Terraform: `deploy/aws/github.tf`

It belongs in `deploy/aws`, the state that is not destroyed.

- `aws_iam_openid_connect_provider` for `https://token.actions.githubusercontent.com`, audience
  `sts.amazonaws.com`. Omit the thumbprint if the pinned provider version accepts that.
- `aws_iam_role` named `agenticshop-github-publish`, session one hour. Its trust policy allows only
  `sts:AssumeRoleWithWebIdentity` from that provider, with **`StringEquals` on both** `aud` and `sub`.
- The `sub` is exactly:

  ```text
  repo:unalman@8218105/AgenticShop@1384010565:ref:refs/heads/main
  ```

  **This is not the form most examples show.** Repositories created after 2026-07-15 use GitHub's immutable
  subject, with the numeric owner and repository ids. `repo:unalman/AgenticShop:...` would never match, and
  the only symptom is `Not authorized to perform sts:AssumeRoleWithWebIdentity`. Check it with
  `gh api repos/unalman/AgenticShop/actions/oidc/customization/sub` (`sub_claim_prefix`). Put the prefix in a
  variable with this default and a comment. No wildcard anywhere in the trust policy.
- `aws_iam_role_policy` with:
  - `ecr:GetAuthorizationToken` on `*`, because AWS offers no narrower resource for it;
  - on the six repositories' ARNs only, taken from `aws_ecr_repository.this`: `BatchCheckLayerAvailability`,
    `InitiateLayerUpload`, `UploadLayerPart`, `CompleteLayerUpload`, `PutImage`, `BatchGetImage`,
    `DescribeImages`.
  - No delete action, no `ecr:*`, nothing outside ECR.
- An output `github_publish_role_arn`.

Expect `3 to add, 0 to change, 0 to destroy`.

## 2. Workflow: a `publish` job in `.github/workflows/ci.yml`

- `needs: verify`, and `if: github.event_name == 'push' && github.ref == 'refs/heads/main'`.
- `permissions` **on this job only**: `contents: read` and `id-token: write`. The workflow default stays
  `contents: read`, so the job that runs the tests can never request an AWS identity.
- Do not set `environment:` on the job. It changes the `sub` claim and the role stops matching.
- `timeout-minutes: 30`. A `concurrency` group that does **not** cancel a run in progress.
- Every third-party action in this job is pinned to a **full commit SHA**, with its version in a comment.
  Look the SHAs up (`gh api repos/<owner>/<action>/commits/<tag> --jq .sha`); never write one from memory.
- Steps:
  1. Checkout.
  2. `aws-actions/configure-aws-credentials`, with `role-to-assume: ${{ secrets.AWS_PUBLISH_ROLE_ARN }}`,
     region `eu-central-1` and `mask-aws-account-id: true`. The ARN is a secret only because it contains the
     account id.
  3. `aws-actions/amazon-ecr-login`.
  4. Build and push all six images from the repository root: `docker/Dockerfile.service` and
     `docker/Dockerfile.migrations`, with `SERVICE` as `AgenticShop.Catalog`, `AgenticShop.Stock`,
     `AgenticShop.Ordering` and `--provenance=false`. Names as in `deploy/aws/ecr.tf`.
- **Re-running must succeed.** Tags are immutable, so before building an image ask ECR whether the tag exists
  and skip it if it does. Only `ImageNotFoundException` means "missing"; any other error (denied, wrong
  region, network) must fail the job instead of being read as "not there".
- Build all the missing images first, then push, so a broken Dockerfile publishes nothing.
- The bash step uses `set -euo pipefail`. Pass values through `env:`; do not put `${{ }}` inside the script.
- Correct the comments in `ci.yml` that this makes untrue: "Nothing else — no image build, no publish", "This
  pipeline publishes nowhere", "Deliberately absent: `docker compose --profile full build`", and the stale test
  counts. Remove the counts rather than updating them.

## 3. `deploy/eks/deploy.ps1`: no default tag

Its default, `488ce10`, is an image without authentication. Remove the default. With no `-Tag`, stop at once,
before any AWS or `kubectl` call, with a message that shows an example. Do not use a mandatory parameter: it
prompts instead of failing. Update the usage comment, and every command in the repository that calls the
script without a tag.

## 4. Documentation

- `docs/DECISIONS.md`: a new entry for this decision with the traps above (immutable `sub`, `environment`,
  job-level permissions, immutable tags on a re-run, public logs). Mark the parts of the CI entry it replaces;
  do not rewrite that entry's history.
- `AGENTS.md` §8: the CI entry now also publishes images. State that CI still deploys nothing.
- `deploy/aws/README.md`: `github.tf`, the new resource count, and how the owner connects the two. Pushing by
  hand stays documented as the fallback. Show this command, run from `deploy/aws`, which prints no ARN:

  ```powershell
  gh secret set AWS_PUBLISH_ROLE_ARN --body (terraform output -raw github_publish_role_arn)
  ```

- `deploy/eks/README.md`: which tag to deploy, and that only the five newest commits have images.
- `docs/ROADMAP.md`: code written, **not applied**.

## Verify and report

1. `terraform fmt -check`, `validate` and `plan` in `deploy/aws`. Report only the final `Plan:` line.
2. `actionlint` over `ci.yml` (its Docker image is fine). Report its output.
3. Run the build part of the script locally for all six images without pushing.
4. Test the "does the tag exist" logic against all three cases: exists, missing, and another error. Stub the
   `aws` command; do not depend on the real account.
5. `deploy.ps1` without `-Tag` stops with the message and exit code 1. Show the output.
6. `dotnet build AgenticShop.slnx` and `dotnet test AgenticShop.slnx`: real numbers. Expect 642.
7. Search the diff for the account id, ARNs with an account number, keys and tokens. There must be none.

Finish with: files changed, results of each step above, what you could not verify, anything odd you noticed.
The OIDC login itself cannot be verified before the owner applies Terraform; say so rather than claiming it.
