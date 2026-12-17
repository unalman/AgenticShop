# Task 1: service logs in CloudWatch

The design below is decided. Implement it, verify it, report. If something here contradicts the code or
cannot work, stop and say so instead of choosing a different design.

## Rules for this task

- Read `AGENTS.md`, `deploy/aws/platform/README.md`, `deploy/eks/README.md` and `docs/ARCHITECTURE.md` §4
  (logging, testing) first.
- The project owner has approved this work. Editing Terraform and Kubernetes manifests is in scope, even
  where an agent definition says Kubernetes is deferred.
- **Never run `terraform apply`, `terraform destroy`, `kubectl apply`, `kubectl delete` or `docker push`.**
  The owner runs those. `terraform fmt`, `init`, `validate` and `plan` are fine.
- Never print, copy or commit `terraform.tfstate`, `*.tfvars`, `*.tfplan`, passwords or the AWS account id.
- Do not commit, stage or push. Do not touch `.vscode/`, `scratch/` or `.env`.
- Record `dotnet test` results before you change anything, so you can tell your failures from old ones.

## Goal

When a service fails on EKS, its owner finds the log in CloudWatch and gets an email. Today the logs exist
only inside the pods and vanish with them.

```text
service -> JSON on stdout -> Fluent Bit (one per node) -> CloudWatch log group -> metric filter -> alarm -> email
```

## Decisions

| Question | Decision | Why |
|---|---|---|
| Which agent | Fluent Bit alone, as a DaemonSet | The `amazon-cloudwatch-observability` add-on needs about five pods and `t3.small` nodes hold 11 each |
| Log format | JSON outside Development, unchanged text in Development | CloudWatch can only query fields if the line is JSON |
| AWS access | EKS Pod Identity | No keys in the cluster. The agent add-on is already installed |
| Who creates the log group | Terraform, 7 days' retention | `terraform destroy` then removes it, and nothing is kept forever |
| Out of scope | Traces, X-Ray, Container Insights, Prometheus, changes to log levels | Not needed for the goal |

## 1. Services: `src/AgenticShop.Shared/Logging/ServiceLogging.cs`

Add one extension method, for example `WriteToServiceConsole(this LoggerConfiguration, IHostEnvironment)`:

- Development: the existing `ConsoleOutputTemplate`, exactly as today.
- Anything else: `Serilog.Formatting.Compact.RenderedCompactJsonFormatter`.
- In both, enrich with a `Service` property from `environment.ApplicationName`.

Replace `.WriteTo.Console(outputTemplate: ...)` with it in all three `Program.cs` files. Leave
`AddServiceLogging` without a sink; existing tests depend on that split.

`Serilog.Formatting.Compact` 3.0.0 already arrives through `Serilog.AspNetCore`. Add a package reference
only if the build demands it, with its version in `Directory.Packages.props`.

Tests, in `AgenticShop.Shared.UnitTests`:
- In Production, a line is one valid JSON object carrying `Service`, the level and `CorrelationId`.
- An exception stays inside that one line instead of spilling over several.
- In Development the output is still the text template.

## 2. Terraform: new file `deploy/aws/platform/logging.tf`

- `aws_cloudwatch_log_group` `/agenticshop/services`, retention 7 days.
- An IAM role for Pod Identity. Copy the trust policy of `aws_iam_role.ebs_csi` in `cluster.tf`. Its inline
  policy allows `logs:CreateLogStream`, `logs:PutLogEvents` and `logs:DescribeLogStreams` on that log group
  only. Not `CreateLogGroup`, and no `*` resource.
- `aws_eks_pod_identity_association`: namespace `logging`, service account `fluent-bit`.
- `aws_cloudwatch_log_metric_filter` counting errors, pattern
  `{ ($.level = "Error") || ($.level = "Fatal") }`, default value 0.
- An SNS topic, and an email subscription only when the new variable `alert_email` is set. It is nullable,
  defaults to `null`, and has a description. Never write a real address anywhere.
- Two alarms that notify the topic, both with `treat_missing_data = "notBreaching"`:
  - any error within 5 minutes;
  - RDS `FreeStorageSpace` below 2 GB.
- One `aws_cloudwatch_dashboard`: errors over time, requests by service and status, RDS CPU and connections.

Follow the style of `cluster.tf`: section comments that explain *why*, default tags inherited.

## 3. Kubernetes: new file `deploy/eks/logging.yaml`

Namespace `logging`, ServiceAccount `fluent-bit`, ConfigMap, DaemonSet.

- Image: `public.ecr.aws/aws-observability/aws-for-fluent-bit` at an exact version, never `latest` or
  `stable`. On 2026-12-17 AWS's stable was `2.34.3.20261204`. Confirm the tag exists there and that the
  version supports EKS Pod Identity.
- Read only `/var/log/containers/*_agenticshop_*.log`, with the `cri` multiline parser. Keep the read
  position on a `hostPath`, so a restart does not resend everything.
- Parse the JSON into fields. RabbitMQ writes plain text; those lines must pass through, not be dropped.
- **Rename `@l` to `level` and `@m` to `message`.** CloudWatch metric filters reject `@` in a field name:
  `{ $.@l = "Error" }` was tested and fails with "Invalid character(s)". Information lines have no `@l`.
- Drop successful health probes: `RequestPath` is `/health` **and** `StatusCode` is 200. A failing probe
  must still arrive. Kubernetes probes every five seconds, so this is most of the volume.
- Output to `/agenticshop/services` with log group creation off. The stream name must contain the pod name.
- No RBAC and no `kubernetes` filter: the pod name is already in the file name.
- Requests 50m CPU and 50Mi; limit 100Mi.

## 4. `deploy/eks/deploy.ps1`

Apply `logging.yaml` right after the namespace and secrets, and wait for the DaemonSet, so migration logs
are captured too. Pass the region from the existing `$region`, replacing a placeholder as
`Publish-Manifest` already does for `REGISTRY/` and `:TAG`. Keep the file ASCII with CRLF line endings.
The script must still be safe to run twice. Update the step numbers it prints.

## 5. Documentation

- `deploy/eks/README.md`: how to find a failed request. Include one Logs Insights query that lists errors
  and one that follows a single `CorrelationId` across services.
- `deploy/aws/platform/README.md`: the new resource count from your own `terraform plan`, `alert_email`,
  and that the recipient must click the confirmation link AWS sends.
- `docs/DECISIONS.md`: Fluent Bit alone rather than the add-on, and JSON outside Development.
- `docs/ROADMAP.md`: code written, **not applied**.

Write plainly. Do not claim that anything was tested on AWS.

## Verify and report

1. `dotnet build AgenticShop.slnx`: 0 errors, 0 warnings.
2. `dotnet test AgenticShop.slnx`: real numbers, before and after. Docker must be running.
3. Run one service container with `ASPNETCORE_ENVIRONMENT=Production` and paste one log line.
4. Run the Fluent Bit image locally with your configuration, its output changed to `stdout`, over a file
   holding: an information line, an error with an exception, a 200 and a 503 on `/health`, and a plain
   RabbitMQ line. Show that only the healthy probe is dropped and that `level` exists on the error.
5. `terraform fmt -check`, `validate` and `plan`. Report only the final `Plan:` line.
6. `kubectl apply --dry-run=client -f deploy/eks/logging.yaml`.

Finish with: files changed, results of each step above, what you could not verify, anything odd you noticed.
