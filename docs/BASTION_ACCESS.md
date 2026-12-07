# Reaching private resources through a bastion

This is a reference for operators who run Atoll from the Terraform in [terraform/](../terraform/). Most of the
stack is private by design: the DocumentDB cluster is VPC-only, and the ECS tasks and the ALB accept traffic only
from the security groups in front of them. This document covers how to reach those resources from a workstation
through an AWS bastion, which tools you need locally, and how to leave the environment as you found it.

The bastion path uses AWS Systems Manager Session Manager. It opens no inbound ports and uses no SSH keys. Values in
angle brackets (`<project>`, `<bastion-instance-id>`, and so on) are placeholders. `<project>` is the `project_name`
variable in [variables.tf](../terraform/variables.tf).

## What is private

| Resource | Defined in | Reachable from a workstation? | Current network rule |
| --- | --- | --- | --- |
| DocumentDB cluster, port 27017 | [docdb.tf](../terraform/docdb.tf) | No | Ingress only from the ECS security group |
| ECS tasks, container port | [main.tf](../terraform/main.tf) | No | Ingress only from the ALB security group. Tasks get public IPs, but the group blocks inbound traffic |
| Internal ALB, port 80 | [main.tf](../terraform/main.tf) | No | Ingress only from the CloudFront managed prefix list |
| Connection string secret | [docdb.tf](../terraform/docdb.tf) | Yes, through the AWS API | IAM (`secretsmanager:GetSecretValue`) |
| CloudWatch log group | [main.tf](../terraform/main.tf) | Yes, through the AWS API | IAM; no network path needed |

Choose a path by what you need:

| Goal | Use | Section |
| --- | --- | --- |
| Query the database | Port forward through the bastion | [Connecting to DocumentDB](#connecting-to-documentdb) |
| Read application logs | `aws logs tail`; no network path | [Reading logs](#reading-logs) |
| Get a shell in an app container | ECS Exec | [ECS Exec](#ecs-exec) |
| Run a job inside the app's network | One-off ECS task | [One-off tasks](#one-off-tasks) |

For ongoing access by several people, AWS Client VPN suits better than a bastion. AWS's
[connect from outside a VPC](https://docs.aws.amazon.com/documentdb/latest/developerguide/connect-from-outside-a-vpc.html)
guide covers the options.

## Local tools

| Tool | Needed for | Check |
| --- | --- | --- |
| AWS CLI v2 | Everything. ECS Exec needs 2.3.6 or later | `aws --version` |
| Session Manager plugin 1.2.764.0 or later | `aws ssm start-session` and `aws ecs execute-command` | `session-manager-plugin --version` |
| mongosh 2.x | Shell against DocumentDB | `mongosh --version` |
| `curl` | Fetching the TLS CA bundle | `curl --version` |
| `ss` (Linux) or `lsof` (macOS) | Confirming which process owns the local tunnel port | `command -v ss` or `command -v lsof` |
| Terraform 1.10 or later | Changing the stack; required by [backend.tf](../terraform/backend.tf) | `terraform version` |

Install the Session Manager plugin for your platform:

```bash
# Amazon Linux 2023, RHEL 8 and 9 (x86_64; use linux_arm64 on ARM)
sudo dnf install -y https://s3.amazonaws.com/session-manager-downloads/plugin/latest/linux_64bit/session-manager-plugin.rpm

# Ubuntu or Debian (x86_64; use ubuntu_arm64 on ARM)
curl -fsSL -o session-manager-plugin.deb https://s3.amazonaws.com/session-manager-downloads/plugin/latest/ubuntu_64bit/session-manager-plugin.deb
sudo dpkg -i session-manager-plugin.deb

# macOS (Apple silicon: use mac_arm64 in the URL)
curl -fsSL -o session-manager-plugin.pkg https://s3.amazonaws.com/session-manager-downloads/plugin/latest/mac/session-manager-plugin.pkg
sudo installer -pkg session-manager-plugin.pkg -target /
sudo ln -s /usr/local/sessionmanagerplugin/bin/session-manager-plugin /usr/local/bin/session-manager-plugin
```

Without root, extract the `.deb` (`ar x`, then `tar -xzf data.tar.gz`) and install the `session-manager-plugin`
binary from the extracted tree to `~/.local/bin` with `install -m 0755`. Verify with `--version`. A bare invocation
prints a misleading "installed successfully" message, so do not use it as a check.

Your operator role needs these permissions:

- `ssm:StartSession` on the bastion instance and on the `AWS-StartPortForwardingSessionToRemoteHost` document
- `ssm:DescribeInstanceInformation`, `ssm:DescribeSessions`, and `ssm:TerminateSession`
- `ec2:AuthorizeSecurityGroupIngress` and `ec2:RevokeSecurityGroupIngress` on the DocumentDB group, only for temporary rules
- `docdb:DescribeDBClusters`
- `secretsmanager:GetSecretValue` on the connection string secret. This grants the master password, so scope it tightly
- `ecs:ExecuteCommand` and `ecs:DescribeTasks` for ECS Exec, and read access to the `/ecs/<project>` log group

## Bastion

### Requirements

The bastion is an EC2 instance in the VPC that holds the target. DocumentDB is reachable only inside its VPC, so the
bastion must be able to route there.

- **SSM agent online.** Amazon Linux 2023 ships with the agent. Confirm it:

  ```bash
  aws ssm describe-instance-information \
    --filters "Key=InstanceIds,Values=<bastion-instance-id>" \
    --query 'InstanceInformationList[0].PingStatus' --output text
  ```

  Expect `Online`.
- **Instance profile** with the `AmazonSSMManagedInstanceCore` managed policy.
- **No inbound rules and no key pair.** Session Manager needs only outbound HTTPS (443) to the Systems Manager
  endpoints, through the internet or VPC endpoints.
- **Security group with egress to the target port.** Terraform removes the default allow-all egress rule from groups
  it creates, so add one explicitly.

Why not SSH: an SSH bastion needs port 22 open, key distribution and rotation, and gives no per-session IAM audit
trail. Session Manager authorizes each session through IAM and records it in CloudTrail. If the bastion is
Terraform-managed, do not inject SSH keys through `user_data`. Changing `user_data` normally replaces the instance.

### Letting the bastion reach DocumentDB

The DocumentDB security group in [docdb.tf](../terraform/docdb.tf) declares its rules inline. The AWS provider warns
that inline `ingress` blocks conflict with standalone rule resources such as `aws_vpc_security_group_ingress_rule`,
and the conflicting rules get overwritten. Add the bastion as a dynamic block in the same resource:

```hcl
variable "docdb_bastion_security_group_id" {
  description = "Security group of an SSM bastion allowed to reach DocumentDB on 27017; empty means no rule"
  type        = string
  default     = ""
}

resource "aws_security_group" "docdb_sg" {
  # ...existing ECS ingress and egress blocks...

  dynamic "ingress" {
    for_each = var.docdb_bastion_security_group_id == "" ? [] : [var.docdb_bastion_security_group_id]

    content {
      description     = "DocumentDB from SSM bastion"
      from_port       = 27017
      to_port         = 27017
      protocol        = "tcp"
      security_groups = [ingress.value]
    }
  }
}
```

An empty default means plans without a bastion do not change. A security group reference, rather than an IP, keeps
the rule valid if the bastion instance is replaced. Use the bastion's `/32` only for the temporary rule below.

### A temporary rule from the CLI

For a one-off session, add the rule from the CLI. The call can label the rule in the same step. Terraform treats the
inline blocks as the full rule set, so the next `terraform apply` removes this rule. That is the cleanup you want,
but plans show it as drift until then.

```bash
aws ec2 authorize-security-group-ingress \
  --group-id <docdb-security-group-id> \
  --ip-permissions '[{"IpProtocol":"tcp","FromPort":27017,"ToPort":27017,"IpRanges":[{"CidrIp":"<bastion-private-ip>/32","Description":"TEMP operator access, revoke after use"}]}]'
```

## Connecting to DocumentDB

Keep the port forward running in its own terminal.

### 1. Find the endpoint and security group

```bash
aws docdb describe-db-clusters --db-cluster-identifier <project>-docdb \
  --query 'DBClusters[0].{endpoint:Endpoint,securityGroups:VpcSecurityGroups[].VpcSecurityGroupId}'
```

The stack's [outputs.tf](../terraform/outputs.tf) does not export either value.

### 2. Allow the bastion

Use the Terraform variable (preferred) or the temporary rule above.

### 3. Start the port forward

```bash
aws ssm start-session \
  --region <region> \
  --target <bastion-instance-id> \
  --document-name AWS-StartPortForwardingSessionToRemoteHost \
  --parameters '{"host":["<cluster-endpoint>"],"portNumber":["27017"],"localPortNumber":["27018"]}'
```

Use a local port other than 27017. A local MongoDB, such as the development stack in
[DEVELOPMENT.md](DEVELOPMENT.md), usually owns 27017. A tunnel on 27017 would quietly query that database instead. It
has the same database and collection names, so the results look plausible and are wrong.

### 4. Confirm the listener

```bash
ss -ltnp | grep 27018                  # Linux: the owner is shown as "session-manager" (name truncated)
lsof -nP -iTCP:27018 -sTCP:LISTEN      # macOS
```

If the owner is anything other than the Session Manager plugin, stop and choose another port.

### 5. Fetch the CA bundle

```bash
curl -fsSL -o /tmp/global-bundle.pem https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem
```

This is AWS's public DocumentDB CA bundle. TLS is enabled by default on DocumentDB clusters.

### 6. Connect

Read the password from Secrets Manager so it is never typed or printed:

```bash
CS=$(aws secretsmanager get-secret-value --region <region> \
  --secret-id <project>/mongo-connection-string --query SecretString --output text)
PASS=$(sed -E 's#^mongodb://[^:]+:([^@]+)@.*#\1#' <<<"$CS")

mongosh "mongodb://<master-user>:${PASS}@127.0.0.1:27018/<database>?tls=true&tlsCAFile=/tmp/global-bundle.pem&tlsAllowInvalidHostnames=true&directConnection=true&authSource=admin&retryWrites=false"
```

- `directConnection=true`, with no `replicaSet` or `readPreference`. The application's connection string uses
  `replicaSet=rs0&readPreference=secondaryPreferred` (see [docdb.tf](../terraform/docdb.tf)). Through a tunnel, the
  driver discovers the cluster's members, receives their private addresses, and cannot reach them. A direct
  connection avoids that.
- `retryWrites=false`. DocumentDB does not support retryable writes. The application's connection string sets it for
  the same reason.
- `tlsAllowInvalidHostnames=true`. This relaxes the hostname check. Read the next section before using it.

### Hostname verification

The server certificate names the DocumentDB endpoint, not `127.0.0.1`, so the hostname check fails through a tunnel.
There are two options.

- **Preferred:** pin the endpoint to loopback and keep verification on. This needs root on your machine.

  ```text
  127.0.0.1 <cluster-endpoint>
  ```

  Then connect to `<cluster-endpoint>:27018` in the URI, without `tlsAllowInvalidHostnames`.
- **Alternative:** `tlsAllowInvalidHostnames=true`. The chain is still verified against the CA bundle, so the server
  is still authenticated. Only the name match is skipped. That is acceptable for an interactive session to a fixed
  private endpoint reached through an IAM-authorized tunnel. Do not put it in unattended scripts.

### 7. Check which database you are on

Run this first in the shell. It fails against a standalone MongoDB, which does not report a replica set name:

```js
const h = db.adminCommand({ hello: 1 });
if (!h.setName) throw new Error("not a DocumentDB cluster endpoint");
print(h.me);   // an instance address ending in docdb.amazonaws.com:27017
```

## Reading logs

Application logs need no network path:

```bash
aws logs tail /ecs/<project> --region <region> --since 1h --follow
```

The log group retains logs for 7 days ([main.tf](../terraform/main.tf)), so export anything you need to keep.

## ECS Exec

ECS Exec opens an interactive session into a running container through Session Manager. It needs no inbound port.

The main stack does not enable it today: [main.tf](../terraform/main.tf) sets neither `enable_execute_command` on the
service nor `task_role_arn` on the task definition. To turn it on:

1. On `aws_ecs_service`, set `enable_execute_command = true`. ECS applies this only to tasks started after the change,
   so force a new deployment afterwards.
2. Give the task definition a task role (`task_role_arn`) with these actions. Do not add them to the execution role.

   ```json
   {
     "Effect": "Allow",
     "Action": [
       "ssmmessages:CreateControlChannel",
       "ssmmessages:CreateDataChannel",
       "ssmmessages:OpenControlChannel",
       "ssmmessages:OpenDataChannel"
     ],
     "Resource": "*"
   }
   ```
3. Make sure the task can reach Session Manager: a public IP with an egress route, as the service has today, or an
   `ssmmessages` interface VPC endpoint.
4. The image needs `/bin/sh`. Distroless and chiseled images have no shell.

Then, from your workstation:

```bash
TASK_ARN=$(aws ecs list-tasks --cluster <cluster> --service-name <service> --query 'taskArns[0]' --output text)
aws ecs describe-tasks --cluster <cluster> --tasks "$TASK_ARN" --query 'tasks[0].enableExecuteCommand'
aws ecs execute-command --cluster <cluster> --task "$TASK_ARN" \
  --container <container-name> --interactive --command "/bin/sh"
```

The container name is the `project_name` value in [main.tf](../terraform/main.tf).

ECS Exec commands run as root inside the container, so treat `ecs:ExecuteCommand` as database access. The container's
environment holds the connection string, injected from Secrets Manager as `Atoll__Mongo__ConnectionString`. Scope the
permission with the `ecs:cluster`, `ecs:container-name`, and `ecs:task` condition keys. If you need an audit trail
of commands, turn on session logging in the cluster's `executeCommandConfiguration`.

## One-off tasks

`aws ecs run-task` with the service's subnets and the ECS security group reaches DocumentDB with no new network rule,
because the DocumentDB group already allows the ECS group. Use a task definition that carries the tools you need
(the application image has no `mongosh`) and the same secret wiring.

## Reaching the ALB or a task port from the bastion

Not by default. The ALB security group accepts only CloudFront's prefix list on port 80, and the ECS security group
accepts only the ALB's group. To reach the app from the bastion, add a dynamic ingress block for the bastion group
on the ALB group, the same pattern as above, then forward to the ALB DNS name on port 80. Forwarding to a task port
needs a rule on the ECS group. ECS Exec is the better tool for that.

## Querying safely

- **The connection string uses the master user,** which can write and drop collections. For inspection, create a
  user with only the `read` role on the database and use its credentials:

  ```js
  db.createUser({ user: "<reader>", pwd: passwordPrompt(), roles: [{ role: "read", db: "<database>" }] })
  ```
- **Production is a single small instance** that also serves application traffic. Prefer bounded queries (indexed
  filters, `_id` `$in` batches, `limit`) over full-collection aggregations, which can take minutes on a large
  collection and load the instance.
- **Inspect a document before writing a date filter.** Documents written by the .NET driver with its default
  `DateTimeOffset` serialization store dates as `{ DateTime, Ticks, Offset }`. A range filter on the outer field
  matches nothing and raises no error. Check one document first:

  ```js
  db.getCollection("<collection>").findOne({}, { createdAt: 1 })
  ```

  If the field is embedded, filter on `createdAt.DateTime`.
- **Check the engine before relying on a stage.** DocumentDB rejects some MongoDB features. `$facet` was rejected on
  engine 8.0. [DEPLOYMENT.md](DEPLOYMENT.md) lists the same caveat for the application.
- **Keep the secret out of output.** The connection secret contains the master password. Redact output that might
  contain it: `| sed -E "s/${PASS}/[REDACTED]/g"`. The generated password has no special characters
  (`special = false` in [docdb.tf](../terraform/docdb.tf)), so it needs no URL-encoding. If that changes, percent-encode it.

## Teardown

Run these after each session:

```bash
# 1. End the port forward (Ctrl-C), then terminate any session the CLI left active
aws ssm describe-sessions --state Active --query 'Sessions[].SessionId' --output text
aws ssm terminate-session --session-id <session-id>

# 2. Remove the temporary rule (skip if Terraform manages the rule)
aws ec2 revoke-security-group-ingress --group-id <docdb-security-group-id> \
  --protocol tcp --port 27017 --cidr <bastion-private-ip>/32

# 3. Confirm the DocumentDB group has only the rules Terraform declares
aws ec2 describe-security-groups --group-ids <docdb-security-group-id> \
  --query 'SecurityGroups[0].IpPermissions'

rm -f /tmp/global-bundle.pem
```

- Closing the CLI with `SIGTERM` can leave the session `Active` on the server, and the forward may linger.
  `terminate-session` ends it explicitly.
- `--state` is case-sensitive (`Active` or `History`) and is required by `describe-sessions`.
- Remove any `/etc/hosts` line you added.
- `ss -ltnp | grep 27018` should print nothing.

## Troubleshooting

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| `SessionManagerPlugin is not found` | Plugin missing, or not on `PATH`. Background jobs may not inherit `PATH` | Install it, or use an absolute path or a `PATH=` prefix |
| `TargetNotConnected` | The bastion's SSM agent is offline, or it has no route to Systems Manager endpoints | Run the `describe-instance-information` check; review the instance profile and egress |
| Driver times out selecting a server | Security group rule missing, or the URI still has `replicaSet` | Check the rule; use `directConnection=true` without `replicaSet` |
| TLS error mentioning the host name or certificate | Verification on while connecting to `127.0.0.1` | See [Hostname verification](#hostname-verification) |
| Data looks wrong | Another process owns the local port | Check the listener with `ss` or `lsof`; use a free port, then run the step 7 check |
| Date filter returns 0 with no error | Dates stored as embedded documents | See [Querying safely](#querying-safely) |
| `execute-command` reports that execute command was not enabled | Task started before `enable_execute_command` was set | `aws ecs update-service --cluster <cluster> --service <service> --force-new-deployment` |
