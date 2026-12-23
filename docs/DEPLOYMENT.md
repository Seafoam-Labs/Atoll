# Deployment

Atoll deploys to AWS via GitHub Actions (`.github/workflows/deploy.yml`) and Terraform
(`terraform/`). The pipeline authenticates with **GitHub OIDC federation** — AWS trusts short-lived
tokens minted by GitHub for this repository, so **no AWS credentials are stored anywhere** (not in
GitHub, not in Terraform state, not locally). This is what makes it safe to run from a public repo.

## Layout

| Piece | Location | Purpose |
| --- | --- | --- |
| Bootstrap stack | `terraform/bootstrap/` | One-time: state bucket, OIDC provider, deploy role |
| Main stack | `terraform/` | ECR, ECS Fargate (app + otelcol sidecar), CloudFront, DocumentDB, secret wiring |
| Pipeline | `.github/workflows/deploy.yml` | Build, plan on PRs, apply + deploy on push to `main` |

## One-time setup (new AWS account)

Run the bootstrap stack once from a machine that has credentials for the new account
(its state stays local — it only creates the plumbing CI needs):

```bash
cd terraform/bootstrap
terraform init
terraform apply
```

If the bucket name collides, change `state_bucket_name` **and** the `bucket` value in
`terraform/backend.tf` together. Terraform uses an S3 lockfile next to the state object
(`.tflock`), so no DynamoDB table is required.

Then copy the `deploy_role_arn` output into GitHub:

- GitHub repo → **Settings → Secrets and variables → Actions → Variables → New repository variable**
- Name: `AWS_DEPLOY_ROLE_ARN`, value: the `deploy_role_arn` output

This is a plain variable, not a secret — the ARN is not sensitive, and the role cannot be assumed
by anyone except this repository's `main` branch and same-repo pull requests (see trust policy in
`terraform/bootstrap/main.tf`). Fork PRs never match the trust policy and get no AWS access.

After that, pushing to `main` deploys; opening a PR from a same-repo branch runs `terraform plan`.

## Adopting or recovering existing bootstrap resources

Because the bootstrap stack (`terraform/bootstrap/`) keeps its state in a gitignored file next to the config, that
file describes one operator's machine only. A resource a teammate applied from their own checkout is absent from
yours, and `terraform plan` then proposes to create things the account already has. The role's second managed
policy, `aws_iam_policy.github_deploy_monitoring` plus its attachment, is the usual case: it was applied from
another checkout before the `_monitoring` addresses existed in `main.tf`.

Import rather than apply. `iam:CreatePolicy` on a duplicate name fails with `EntityAlreadyExists`, and a failed
apply leaves the account and state half-changed. The commands below cover all 11 managed resources in the stack,
so they also serve a fresh checkout against an already bootstrapped account:

```bash
cd terraform/bootstrap
terraform init

# Resolve account ID and resource names (adjust if customized in variables.tf)
ACCOUNT_ID=$(aws sts get-caller-identity --query Account --output text)
BUCKET_NAME="seafoam-atoll-tfstate"
PROJECT_NAME="atoll-api"

# 1. State bucket and configurations
terraform import aws_s3_bucket.tfstate "${BUCKET_NAME}"
terraform import aws_s3_bucket_versioning.tfstate "${BUCKET_NAME}"
terraform import aws_s3_bucket_server_side_encryption_configuration.tfstate "${BUCKET_NAME}"
terraform import aws_s3_bucket_public_access_block.tfstate "${BUCKET_NAME}"

# 2. ECR Repository
terraform import aws_ecr_repository.app "${PROJECT_NAME}"

# 3. GitHub OIDC Provider (only one allowed per AWS account)
terraform import aws_iam_openid_connect_provider.github "arn:aws:iam::${ACCOUNT_ID}:oidc-provider/token.actions.githubusercontent.com"

# 4. IAM role, both managed policies attached to it, and both attachments
terraform import aws_iam_role.github_deploy "${PROJECT_NAME}-github-deploy"
terraform import aws_iam_policy.github_deploy "arn:aws:iam::${ACCOUNT_ID}:policy/${PROJECT_NAME}-github-deploy"
terraform import aws_iam_policy.github_deploy_monitoring "arn:aws:iam::${ACCOUNT_ID}:policy/${PROJECT_NAME}-github-deploy-monitoring"
terraform import aws_iam_role_policy_attachment.github_deploy "${PROJECT_NAME}-github-deploy/arn:aws:iam::${ACCOUNT_ID}:policy/${PROJECT_NAME}-github-deploy"
terraform import aws_iam_role_policy_attachment.github_deploy_monitoring "${PROJECT_NAME}-github-deploy/arn:aws:iam::${ACCOUNT_ID}:policy/${PROJECT_NAME}-github-deploy-monitoring"
```

Import IDs take the bare name for buckets and repositories, the ARN for policies and the OIDC provider, and
`<role_name>/<policy_arn>` for attachments. A colon or comma instead of the slash is not caught by the
provider parser: the whole string is sent to `ListAttachedRolePolicies` as the role name, so the failure reads
`ValidationError: The specified value for roleName is invalid` and blames the role, not the separator. The
`id` attribute in state (`<role>-<policy arn>`) is a different format; do not copy it into an import command.

Once imported, run `terraform plan` and expect `No changes. Your infrastructure matches the configuration.`
Anything else is either a real difference to apply or drift to investigate before applying.

> **Note on the Main Stack (`terraform/`):** Unlike bootstrap, the main stack stores its state remotely in the S3 bucket
> (`terraform/backend.tf`). Once bootstrap is complete, running `terraform init` locally or via GitHub Actions
> automatically loads the state from S3—no manual imports are required.

## What the pipeline does

1. `build-image` — builds the container image on every PR (validates the Dockerfile, no AWS).
2. `test` runs the three test tiers (fast, `RequiresGit`, `RequiresMongo` via Testcontainers)
   with `-p:SkipTailwind=true` on every PR and on `main`; no AWS. It is not a required status
   check — a flaky test can still be merged past, but it gates the deploy.
3. `plan` — same-repo PRs: `terraform fmt`, `validate`, `init`, `plan`. The output is posted as a
   sticky comment on the PR (updated in place on each push, using the built-in `GITHUB_TOKEN`).
4. `deploy` — pushes to `main`: builds and pushes the image to ECR tagged with the commit SHA
   (tags are immutable), then `terraform apply -var image_tag=<sha>`. Updating the task definition
   makes ECS roll the service to the new image; the job then waits for the service to stabilize,
   so a crash loop fails the run instead of reporting success.

## Alerting

Alarms live in `terraform/alerting.tf` and are only created when `alerting_topic_arn` is set (CI passes
the `ALERTING_SNS_TOPIC_ARN` repository variable). Notifications go through the Buoy stack, which routes
role mentions by matching text in the alarm name, description, metric namespace, and metric name — so
renaming an alarm can silently change who gets pinged. Every alarm also sends `ok_actions` for recovery.

| Alarm | Signal |
| --- | --- |
| `atoll-api-tasks-running` | `AWS/ECS` `LiveTaskCount` below 1 for five minutes; missing data breaches, because ECS publishes no service metric at zero running tasks |
| `atoll-api-targets-unhealthy` | ALB `UnhealthyHostCount` above 0 |
| `atoll-api-origin-5xx` | ALB target 5xx count above 5 per five minutes |
| `atoll-api-metadata-refresh` | `Atoll/MetadataRefresh` `RefreshConsecutiveFailures` above 3 in three of four 5-minute periods (~30 minutes of sustained failure) |
| `atoll-api-docdb-cpu` | DocumentDB `CPUUtilization` above 90 % for fifteen minutes |

The metadata-refresh metric is app-originated: `PackageIndexWorker` writes one CloudWatch
embedded-metric-format (EMF) JSON line per refresh cycle to stdout, the `awslogs` driver ships it to
`/ecs/atoll-api`, and CloudWatch Logs extracts the metric. No ECS task role and no
`cloudwatch:PutMetricData` permission are used — extraction rides the log-stream write actions the
execution role already has. The line must stay a standalone JSON event: a console formatter or
multiline pattern that prefixes or concatenates it breaks extraction.

Verify after a deploy (within ~10 minutes):

```bash
# Raw EMF line is present and standalone (each match must start with {"_aws":)
aws logs filter-log-events \
  --log-group-name /ecs/atoll-api \
  --filter-pattern RefreshConsecutiveFailures \
  --start-time "$(date -u -d '15 minutes ago' +%s000)" \
  --limit 5

# CloudWatch extracted the metric (one datapoint per 5-minute period, 0 while healthy)
aws cloudwatch get-metric-statistics \
  --namespace Atoll/MetadataRefresh \
  --metric-name RefreshConsecutiveFailures \
  --start-time "$(date -u -d '30 minutes ago' +%Y-%m-%dT%H:%M:%SZ)" \
  --end-time "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
  --period 300 --statistics Maximum

# Alarm states (tasks-running must show a recent LiveTaskCount state reason)
aws cloudwatch describe-alarms \
  --alarm-names atoll-api-metadata-refresh atoll-api-tasks-running
```

EMF extraction problems surface in the `AWS/Logs` namespace (dimension `LogGroupName=/ecs/atoll-api`)
as `EMFParsingErrors`, `EMFValidationErrors`, and `EMFDisabledErrors`; all three should stay at 0.
Before relying on `tasks-running`, confirm `LiveTaskCount` actually has datapoints while the service
is healthy (`aws cloudwatch get-metric-statistics` on `AWS/ECS` with the cluster/service dimensions);
missing data is treated as breaching, so an unpublished metric would page forever.

## Resource tags

`terraform/main.tf` and `terraform/bootstrap/main.tf` each set `default_tags` on the provider, so every taggable
resource in either stack carries `project`, `stack` and `managed-by` without anyone remembering to, including
resources added later. `project` is the key that separates this stack's cost in Cost Explorer, because the AWS
account is shared with other stacks; both stacks use the same key names, so one activation covers both.

What the configuration cannot show:

- **Activation is account-wide and kept out of Terraform.** `project`, `stack` and `Name` are activated as cost
  allocation tags (`aws ce update-cost-allocation-tags-status`). No stack owns the setting, and an activated key
  can be deactivated but never deleted. Verify with `aws ce list-cost-allocation-tags --status Active`.
  `managed-by` stays inactive: one value, no split.
- **Fargate cost needs `propagate_tags`** on the service, or the largest line item carries no `project` tag.
- An apply touching the distribution blocks for about 15 minutes: `wait_for_deployment` defaults to `true`.
  That is not a hang.
- **Bootstrap tags land with the operator's permissions, not the deploy role's.** CI never applies
  `terraform/bootstrap` (both workflow jobs pin `working-directory: terraform`), so its tagging grants would be dead
  weight; the deploy policy carries `ecr:TagResource` and `iam:TagRole` for the main stack's own resources and
  nothing for `s3:PutBucketTagging`, `iam:TagPolicy` or `iam:TagOpenIDConnectProvider`.
- **The GitHub OIDC provider is relabeled.** AWS allows one per account and any other stack here must share it, so
  its `project` tag is overridden to `account-shared`. Provider tags can be overridden per key, never excluded for
  a single resource.
- **Bootstrap barely costs anything.** Of its resources only the ECR repository (image storage) and the state bucket
  have a bill behind them, so its tags are ownership inventory rather than a cost split.

Not covered:

- Five bootstrap addresses have no tag support at all: the three `aws_s3_bucket_*` sub-resources on the state
  bucket and both `aws_iam_role_policy_attachment`s.
- The provider exposes no tags on `aws_cloudwatch_dashboard` or `aws_docdb_cluster_snapshot` and no
  `copy_tags_to_snapshot` on `aws_docdb_cluster`, so the dashboard and automated backup storage stay invisible
  to tag filters. The dashboard costs nothing; a manual snapshot can be tagged out of band with
  `aws docdb add-tags-to-resource`.

## Observability sidecar

Each ECS task runs the API and an `otelcol` sidecar
(`otel/opentelemetry-collector-contrib:0.166.0`, pinned by digest) sharing the task's loopback
network. The app exports OTLP/HTTP protobuf to `http://localhost:4318` for metrics, logs, and
traces. The sidecar receives on `127.0.0.1:4318`, applies the memory limiter and batch
processors, upserts `service.name=atoll-api`, `service.namespace=atoll`, and
`deployment.environment.name=production`, and forwards all three signals with gzip and TLS 1.2+
to `https://obs.seafoam-labs.org:8443`. Its `OBS_INGEST_TOKEN` comes from the
`/seafoam-obs/atoll-ingest-token` SSM SecureString via the task definition's `secrets` block; the
execution role is granted `ssm:GetParameters` on that ARN plus `kms:Decrypt` through SSM, so the
token never enters this repository or Terraform state. The sidecar also sets `VL-Stream-Fields`
so VictoriaLogs streams key on the three dotted resource attributes.

The app additionally sets `OTEL_METRIC_EXPORT_INTERVAL=10000`,
`OTEL_TRACES_SAMPLER=parentbased_traceidratio` / `OTEL_TRACES_SAMPLER_ARG=1.0`, and
`OTEL_DOTNET_SELF_DIAGNOSTICS_SINKS=stderr`, so SDK export failures surface in CloudWatch. Both
containers ship logs through `awslogs` to `/ecs/atoll-api`.

## Instance sizing

Memory is the binding constraint, and the API's 2 GB floor is unchanged. The startup index refresh
holds the full AUR metadata dump (about 120k packages) in memory while the API is already serving
requests: the measured working set is around 1.2 GiB for the parse alone and around 1.6 GiB peak
under load, and at 1 GB the startup parse and the catalog sort OOM. The Terraform `memory` default
is 3072 MiB to hold that ~1.6 GiB app peak plus the collector sidecar; the app itself still needs
the 2 GB floor, and extra RAM above it does not buy request capacity.

## Background workers and failure policy

Sync, refresh, security scanning, and revision compaction run as `BackgroundService`s. Each loop catches
and logs per-item and per-cycle failures, so one bad package or one failed fetch cannot end it. Startup
does not: `MongoAurMetadataRepository` drops the legacy batch layout from its constructor, and
`PackageIndexWorker`'s cached-index load and `PackageSecurityWorker`'s requeue and backfill queries run
unguarded, so an unreachable DocumentDB fails the process instead of leaving a task that serves traffic
with permanently dead maintenance work.

A failure that escapes a worker stops the host either way; .NET 11 additionally surfaces the exception
and exits non-zero instead of reporting success, so ECS records a failed task and backs off. That is
the intended policy, and it is what backs the `atoll-api-tasks-running` alarm. Add a top-level catch
only for a worker whose failure is genuinely survivable, never as a blanket rule.

## Storage: Amazon DocumentDB

The production store is a DocumentDB cluster (`terraform/docdb.tf`):

- Instance class `db.t4g.medium` — the only T4G (Graviton2) class DocumentDB offers.
- TLS is enabled (DocumentDB default). The Amazon CA bundle is baked into the image at
  `/app/rds-combined-ca-bundle.pem` by `Atoll.Api/Dockerfile` and referenced via `tlsCAFile` in
  the connection string.
- Port 27017 is reachable only from the ECS service's security group. To inspect the cluster from a workstation,
  go through a Session Manager bastion; see [BASTION_ACCESS.md](BASTION_ACCESS.md).
- The master password is generated by Terraform (`random_password`) and never rendered: the full
  connection string is written to Secrets Manager (`atoll-api/mongo-connection-string`) and
  injected into the container as `Atoll__Mongo__ConnectionString` via the task definition's
  `secrets` block. It never appears in logs, the workflow, or environment listings.

DocumentDB is MongoDB wire-compatible but not MongoDB; if you use features it does not support
(change streams, some aggregation stages), the app code needs adjusting.

## Reverse proxies and forwarded headers

The app processes forwarded client IP and scheme values from trusted proxies. Configure the
`Atoll:Proxy` section directly or with environment variables:

| Env var | Purpose |
| --- | --- |
| `Atoll__Proxy__KnownNetworks` | Comma-separated trusted networks in CIDR notation |
| `Atoll__Proxy__KnownProxies` | Comma-separated trusted proxy IP addresses |
| `Atoll__Proxy__ForwardedProtoHeaderName` | Scheme header name; defaults to `X-Forwarded-Proto` |
| `Atoll__Proxy__ForwardLimit` | Maximum forwarded entries to process; defaults to `1` |

Only configure networks and proxies that can reach the application directly. Invalid CIDRs fail
at startup.

The current AWS deployment uses the VPC CIDR, a limit of `2`, and
`CloudFront-Forwarded-Proto`. Its CloudFront policy forwards that generated header to the origin.

## Transport security & response compression

Atoll enables in-app response compression (Brotli/Gzip) for dynamic HTML and API responses, and sets
`EnableForHttps = true`. TLS terminates at the proxy/ALB in the standard deployment, but the app trusts the
forwarded-proto header (`Atoll:Proxy`; `CloudFront-Forwarded-Proto` in AWS), so it observes HTTPS on every
request and compresses only because of that override, not because the proxy-to-Kestrel hop is plain HTTP.
CloudFront's edge compression does not cover these responses either: the behavior leaves `compress` off, and
the dynamic responses stream without a `Content-Length`, which CloudFront requires before it compresses.

The BREACH exposure this accepts: the prerendered document carries per-client state (the
`.AspNetCore.Antiforgery.*` cookie and the Blazor circuit token), but the content is public AUR metadata, so
the residual risk is accepted for this mirror. If per-user secrets are ever rendered into compressed
responses, add BREACH mitigations (randomized padding, antiforgery token masking) or drop the override.

## Decommissioning the old account

The move is a fresh deploy — nothing is imported. When the new deployment is verified, tear down
the old account's resources with whatever was managing them there.
