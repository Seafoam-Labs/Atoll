terraform {
  required_version = ">= 1.5.0"

  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.0"
    }
    tls = {
      source  = "hashicorp/tls"
      version = "~> 4.0"
    }
  }
}

provider "aws" {
  region = var.aws_region

  # Reaches every taggable resource in this stack, including ones added later.
  # Only the ECR repository and the state bucket carry cost here; the rest of
  # the tags are ownership inventory. See docs/DEPLOYMENT.md.
  default_tags {
    tags = {
      project    = var.project_name
      stack      = "bootstrap"
      managed-by = "terraform"
    }
  }
}

data "aws_caller_identity" "current" {}

locals {
  account_id  = data.aws_caller_identity.current.account_id
  oidc_issuer = replace(aws_iam_openid_connect_provider.github.url, "https://", "")

  # Subjects allowed to assume the deploy role. Pushes to the deploy branch run
  # deploys; pull_request covers terraform plan on same-repo PRs. Fork PRs run
  # under the fork's subject and never match, so they get no AWS access.
  deploy_subjects = [
    "repo:${var.github_repo}:ref:refs/heads/${var.deploy_branch}",
    "repo:${var.github_repo}:pull_request",
  ]
}

# --- Terraform remote state backend ---

resource "aws_s3_bucket" "tfstate" {
  bucket = var.state_bucket_name

  # Destroying this bucket would discard every state version for the project.
  lifecycle {
    prevent_destroy = true
  }

  tags = {
    Name = var.state_bucket_name
  }
}

resource "aws_s3_bucket_policy" "tfstate" {
  bucket = aws_s3_bucket.tfstate.id

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Sid       = "DenyInsecureTransport"
        Effect    = "Deny"
        Principal = "*"
        Action    = "s3:*"
        Resource = [
          aws_s3_bucket.tfstate.arn,
          "${aws_s3_bucket.tfstate.arn}/*"
        ]
        Condition = {
          Bool = {
            "aws:SecureTransport" = "false"
          }
        }
      }
    ]
  })
}

resource "aws_s3_bucket_versioning" "tfstate" {
  bucket = aws_s3_bucket.tfstate.id

  versioning_configuration {
    status = "Enabled"
  }
}

resource "aws_s3_bucket_server_side_encryption_configuration" "tfstate" {
  bucket = aws_s3_bucket.tfstate.id

  rule {
    apply_server_side_encryption_by_default {
      sse_algorithm = "AES256"
    }
    bucket_key_enabled = true
  }
}

resource "aws_s3_bucket_public_access_block" "tfstate" {
  bucket = aws_s3_bucket.tfstate.id

  block_public_acls       = true
  block_public_policy     = true
  ignore_public_acls      = true
  restrict_public_buckets = true
}

# --- Container image repository ---
# Lives here rather than in the main stack: the pipeline pushes the first image
# before the main stack applies, so the repository must already exist.

resource "aws_ecr_repository" "app" {
  name                 = var.project_name
  image_tag_mutability = "IMMUTABLE"
  force_delete         = true

  image_scanning_configuration {
    scan_on_push = true
  }

  tags = {
    Name = var.project_name
  }
}

# Images are tagged with immutable commit SHAs. Each push produces a tagged
# multi-arch index plus untagged child manifests and attestations, so keep a
# rolling window of deployable images and expire the rest.
resource "aws_ecr_lifecycle_policy" "app" {
  repository = aws_ecr_repository.app.name

  policy = jsonencode({
    rules = [
      {
        rulePriority = 1
        description  = "Expire untagged images after 1 day"
        selection = {
          tagStatus   = "untagged"
          countType   = "sinceImagePushed"
          countUnit   = "days"
          countNumber = 1
        }
        action = {
          type = "expire"
        }
      },
      {
        rulePriority = 2
        description  = "Keep the 20 most recent tagged images"
        selection = {
          tagStatus      = "tagged"
          tagPatternList = ["*"]
          countType      = "imageCountMoreThan"
          countNumber    = 20
        }
        action = {
          type = "expire"
        }
      },
    ]
  })
}

# --- GitHub OIDC federation (no static AWS credentials anywhere) ---

data "tls_certificate" "github" {
  url = "https://token.actions.githubusercontent.com"
}

resource "aws_iam_openid_connect_provider" "github" {
  url             = data.tls_certificate.github.url
  client_id_list  = ["sts.amazonaws.com"]
  thumbprint_list = [data.tls_certificate.github.certificates[0].sha1_fingerprint]

  # AWS allows one GitHub OIDC provider per account, so any other stack in this
  # account has to share it: `project` would misattribute it. default_tags can be
  # overridden per key, never excluded for a single resource.
  tags = {
    project = "account-shared"
  }
}

resource "aws_iam_role" "github_deploy" {
  name = "${var.project_name}-github-deploy"

  assume_role_policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Effect = "Allow"
        Principal = {
          Federated = aws_iam_openid_connect_provider.github.arn
        }
        Action = "sts:AssumeRoleWithWebIdentity"
        Condition = {
          StringEquals = {
            "${local.oidc_issuer}:aud" = "sts.amazonaws.com"
          }
          StringLike = {
            "${local.oidc_issuer}:sub" = local.deploy_subjects
          }
        }
      }
    ]
  })
}

resource "aws_iam_policy" "github_deploy" {
  name        = "${var.project_name}-github-deploy"
  description = "Permissions GitHub Actions needs to run the Atoll terraform stacks"

  tags = {
    Name = "${var.project_name}-github-deploy"
  }

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Sid    = "TerraformStateBucket"
        Effect = "Allow"
        Action = ["s3:ListBucket", "s3:GetBucketVersioning"]
        Resource = [
          aws_s3_bucket.tfstate.arn
        ]
      },
      {
        Sid    = "TerraformStateObjects"
        Effect = "Allow"
        Action = ["s3:GetObject", "s3:PutObject", "s3:DeleteObject"]
        Resource = [
          "${aws_s3_bucket.tfstate.arn}/*"
        ]
      },
      {
        Sid      = "CallerIdentity"
        Effect   = "Allow"
        Action   = ["sts:GetCallerIdentity"]
        Resource = "*"
      },
      {
        Sid    = "ReadVpcTopology"
        Effect = "Allow"
        Action = [
          "ec2:DescribeVpcs",
          "ec2:DescribeSubnets",
          "ec2:DescribeAvailabilityZones",
          "ec2:DescribeSecurityGroups",
          "ec2:DescribeSecurityGroupRules",
          "ec2:DescribeNetworkInterfaces",
          "ec2:DescribeVpcAttribute",
          # The ALB SG ingress references the CloudFront origin-facing managed
          # prefix list (see cloudfront.tf).
          "ec2:DescribeManagedPrefixLists",
          "ec2:GetManagedPrefixListEntries",
          # Undocumented caller-side check observed via CloudTrail: without
          # these five ec2:Describe* grants, CreateVpcOrigin fails with 403
          # even though cloudfront:CreateVpcOrigin itself is allowed.
          "ec2:DescribeInstances",
          "ec2:DescribeRegions",
          "ec2:DescribeAddresses",
          "ec2:DescribeNetworkAcls",
          "ec2:DescribeTags",
        ]
        Resource = "*"
      },
      {
        Sid    = "ManageSecurityGroups"
        Effect = "Allow"
        Action = [
          "ec2:CreateSecurityGroup",
          "ec2:DeleteSecurityGroup",
          "ec2:AuthorizeSecurityGroupIngress",
          "ec2:AuthorizeSecurityGroupEgress",
          "ec2:RevokeSecurityGroupIngress",
          "ec2:RevokeSecurityGroupEgress",
          "ec2:ModifySecurityGroupRules",
          "ec2:CreateTags",
          "ec2:DeleteTags",
        ]
        Resource = "*"
      },
      {
        Sid    = "Ecr"
        Effect = "Allow"
        Action = [
          "ecr:GetAuthorizationToken",
          "ecr:CreateRepository",
          "ecr:DeleteRepository",
          "ecr:DescribeRepositories",
          "ecr:DescribeImages",
          "ecr:DescribeImageScanFindings",
          "ecr:ListTagsForResource",
          "ecr:TagResource",
          "ecr:UntagResource",
          "ecr:BatchCheckLayerAvailability",
          "ecr:BatchGetImage",
          "ecr:GetDownloadUrlForLayer",
          "ecr:InitiateLayerUpload",
          "ecr:UploadLayerPart",
          "ecr:CompleteLayerUpload",
          "ecr:PutImage",
        ]
        Resource = "*"
      },
      {
        Sid      = "Ecs"
        Effect   = "Allow"
        Action   = ["ecs:*"]
        Resource = "*"
      },
      {
        Sid      = "ServiceDiscovery"
        Effect   = "Allow"
        Action   = ["servicediscovery:*"]
        Resource = "*"
      },
      {
        # A private DNS namespace is backed by a Route 53 private hosted zone,
        # which Cloud Map creates/deletes using the caller's permissions.
        Sid    = "ServiceDiscoveryDns"
        Effect = "Allow"
        Action = [
          "route53:CreateHostedZone",
          "route53:DeleteHostedZone",
        ]
        Resource = "*"
      },
      {
        Sid      = "LoadBalancing"
        Effect   = "Allow"
        Action   = ["elasticloadbalancing:*"]
        Resource = "*"
      },
      {
        # Retained so `terraform apply` can tear down the old HTTP API Gateway
        # (and its VPC link) that the ALB replaced. Safe to drop once the
        # gateway resources are gone from state everywhere.
        Sid    = "ApiGateway"
        Effect = "Allow"
        Action = ["apigateway:*"]
        Resource = [
          "arn:aws:apigateway:${var.aws_region}::/*"
        ]
      },
      {
        # CloudFront distribution + VPC origin fronting the internal ALB (see
        # cloudfront.tf in the main stack).
        Sid    = "CloudFront"
        Effect = "Allow"
        Action = [
          "cloudfront:CreateDistribution",
          "cloudfront:DeleteDistribution",
          "cloudfront:GetDistribution",
          "cloudfront:GetDistributionConfig",
          "cloudfront:UpdateDistribution",
          "cloudfront:TagResource",
          "cloudfront:UntagResource",
          "cloudfront:ListTagsForResource",
          "cloudfront:CreateVpcOrigin",
          "cloudfront:DeleteVpcOrigin",
          "cloudfront:GetVpcOrigin",
          "cloudfront:UpdateVpcOrigin",
          "cloudfront:ListVpcOrigins",
        ]
        Resource = "*"
      },
      {
        # AWS WAF web ACL attached to the CloudFront distribution (see
        # waf.tf). The association itself rides on the distribution update
        # above; these manage the ACL resource.
        Sid    = "Waf"
        Effect = "Allow"
        Action = [
          "wafv2:CreateWebACL",
          "wafv2:DeleteWebACL",
          "wafv2:GetWebACL",
          "wafv2:UpdateWebACL",
          "wafv2:ListWebACLs",
          "wafv2:TagResource",
          "wafv2:UntagResource",
          "wafv2:ListTagsForResource",
          "wafv2:GetLoggingConfiguration",
          "wafv2:DeleteLoggingConfiguration",
        ]
        Resource = "*"
      },
      {
        # The main stack looks up the ISSUED ACM certificate for the
        # CloudFront viewer certificate (custom domain).
        Sid    = "ReadAcmCertificates"
        Effect = "Allow"
        Action = [
          "acm:ListCertificates",
          "acm:DescribeCertificate",
          "acm:GetCertificate",
          "acm:ListTagsForCertificate",
        ]
        Resource = "*"
      },
      {
        Sid    = "DocumentDb"
        Effect = "Allow"
        Action = [
          "rds:CreateDBCluster",
          "rds:DeleteDBCluster",
          "rds:DescribeDBClusters",
          "rds:DescribeGlobalClusters",
          "rds:ModifyDBCluster",
          "rds:CreateDBInstance",
          "rds:DeleteDBInstance",
          "rds:DescribeDBInstances",
          "rds:ModifyDBInstance",
          "rds:RebootDBInstance",
          "rds:CreateDBSubnetGroup",
          "rds:DeleteDBSubnetGroup",
          "rds:DescribeDBSubnetGroups",
          "rds:ModifyDBSubnetGroup",
          "rds:DescribeOrderableDBInstanceOptions",
          "rds:DescribeDBClusterParameters",
          "rds:AddTagsToResource",
          "rds:RemoveTagsFromResource",
          "rds:ListTagsForResource",
        ]
        Resource = "*"
      },
      {
        Sid    = "AppSecrets"
        Effect = "Allow"
        Action = [
          "secretsmanager:CreateSecret",
          "secretsmanager:DeleteSecret",
          "secretsmanager:DescribeSecret",
          "secretsmanager:GetResourcePolicy",
          "secretsmanager:GetSecretValue",
          "secretsmanager:PutSecretValue",
          "secretsmanager:UpdateSecret",
          "secretsmanager:RestoreSecret",
          "secretsmanager:TagResource",
          "secretsmanager:UntagResource",
        ]
        Resource = [
          "arn:aws:secretsmanager:${var.aws_region}:${local.account_id}:secret:${var.project_name}/*"
        ]
      },
      {
        Sid    = "ManageAppIamRoles"
        Effect = "Allow"
        Action = [
          "iam:CreateRole",
          "iam:DeleteRole",
          "iam:GetRole",
          "iam:UpdateRole",
          "iam:TagRole",
          "iam:UntagRole",
          "iam:AttachRolePolicy",
          "iam:DetachRolePolicy",
          "iam:ListAttachedRolePolicies",
          "iam:PutRolePolicy",
          "iam:GetRolePolicy",
          "iam:DeleteRolePolicy",
          "iam:ListRolePolicies",
        ]
        Resource = [
          "arn:aws:iam::${local.account_id}:role/${var.project_name}-*"
        ]
      },
      {
        Sid    = "PassAppRolesToEcs"
        Effect = "Allow"
        Action = ["iam:PassRole"]
        Resource = [
          "arn:aws:iam::${local.account_id}:role/${var.project_name}-*"
        ]
        Condition = {
          StringEquals = {
            "iam:PassedToService" = "ecs-tasks.amazonaws.com"
          }
        }
      },
      {
        Sid    = "ServiceLinkedRoles"
        Effect = "Allow"
        Action = ["iam:CreateServiceLinkedRole"]
        Resource = [
          # DocumentDB shares the RDS control plane; creating a cluster needs
          # the RDS service-linked role. IAM has no docdb.amazonaws.com SLR
          # template, so that principal cannot be used here.
          "arn:aws:iam::${local.account_id}:role/aws-service-role/rds.amazonaws.com/AWSServiceRoleForRDS",
          # The ALB relies on the Elastic Load Balancing service-linked role.
          "arn:aws:iam::${local.account_id}:role/aws-service-role/elasticloadbalancing.amazonaws.com/AWSServiceRoleForElasticLoadBalancing",
          # API Gateway VPC links need the API Gateway service-linked role.
          # Its service principal is ops.apigateway.amazonaws.com — CloudTrail
          # shows CreateVpcLink attempting to create exactly this role.
          "arn:aws:iam::${local.account_id}:role/aws-service-role/ops.apigateway.amazonaws.com/AWSServiceRoleForAPIGateway",
          # ECS uses this role to register/deregister task IPs with the ALB
          # target group (the service below uses a load_balancer block).
          "arn:aws:iam::${local.account_id}:role/aws-service-role/ecs.amazonaws.com/AWSServiceRoleForECS",
          # CloudFront VPC origins manage their ENIs inside the VPC through a
          # dedicated SLR whose service principal is
          # vpcorigin.cloudfront.amazonaws.com (not cloudfront.amazonaws.com).
          "arn:aws:iam::${local.account_id}:role/aws-service-role/vpcorigin.cloudfront.amazonaws.com/AWSServiceRoleForCloudFrontVPCOrigin",
        ]
        Condition = {
          StringEquals = {
            "iam:AWSServiceName" = [
              "rds.amazonaws.com",
              "elasticloadbalancing.amazonaws.com",
              "ops.apigateway.amazonaws.com",
              "ecs.amazonaws.com",
              "vpcorigin.cloudfront.amazonaws.com",
            ]
          }
        }
      },
    ]
  })
}

resource "aws_iam_role_policy_attachment" "github_deploy" {
  role       = aws_iam_role.github_deploy.name
  policy_arn = aws_iam_policy.github_deploy.arn
}

# A managed policy is capped at 6144 characters and the one above had reached
# 6129 before monitoring was added — CreatePolicyVersion fails with
# "Cannot exceed quota for PolicySize" rather than truncating. The log group,
# dashboard, alarm, and alert-topic grants therefore live in a second policy
# attached to the same role; IAM evaluates both as one permission set. New
# observability permissions belong here, where there is room.
resource "aws_iam_policy" "github_deploy_monitoring" {
  name        = "${var.project_name}-github-deploy-monitoring"
  description = "Observability permissions GitHub Actions needs to run the Atoll terraform stack"

  tags = {
    Name = "${var.project_name}-github-deploy-monitoring"
  }

  policy = jsonencode({
    Version = "2012-10-17"
    Statement = [
      {
        Sid    = "CloudWatchLogs"
        Effect = "Allow"
        Action = [
          "logs:CreateLogGroup",
          "logs:DeleteLogGroup",
          "logs:PutRetentionPolicy",
          # Log group tagging goes through the ARN-keyed logs:TagResource, not
          # the deprecated logs:TagLogGroup named after the resource.
          "logs:TagResource",
          "logs:UntagResource",
          "logs:ListTagsForResource",
        ]
        Resource = [
          "arn:aws:logs:${var.aws_region}:${local.account_id}:log-group:/ecs/${var.project_name}*"
        ]
      },
      {
        Sid    = "ReadLogGroups"
        Effect = "Allow"
        Action = ["logs:DescribeLogGroups"]
        Resource = [
          "arn:aws:logs:${var.aws_region}:${local.account_id}:log-group::log-stream:*"
        ]
      },
      {
        # The main stack defines a CloudWatch dashboard over the metrics its
        # resources publish (see monitoring.tf). Dashboards are a global
        # resource, so the ARN carries no region — PutDashboard authorizes
        # against arn:aws:cloudwatch::<account>:dashboard/<name> and a
        # region-qualified ARN here matches nothing. ListDashboards is omitted:
        # it takes no resource ARN, and the provider manages the dashboard with
        # Get/Put/Delete by name.
        Sid    = "CloudWatchDashboards"
        Effect = "Allow"
        Action = [
          "cloudwatch:PutDashboard",
          "cloudwatch:GetDashboard",
          "cloudwatch:DeleteDashboard",
        ]
        Resource = [
          "arn:aws:cloudwatch::${local.account_id}:dashboard/${var.project_name}-*"
        ]
      },
      {
        # Alarm definitions live in the main stack (alerting.tf) and publish to
        # the shared Buoy topic. Alarms are regional, so unlike the dashboard ARN
        # above this one carries the region.
        Sid    = "AlertAlarms"
        Effect = "Allow"
        Action = [
          "cloudwatch:PutMetricAlarm",
          "cloudwatch:DescribeAlarms",
          "cloudwatch:DeleteAlarms",
          "cloudwatch:TagResource",
          "cloudwatch:UntagResource",
          "cloudwatch:ListTagsForResource",
        ]
        Resource = [
          "arn:aws:cloudwatch:${var.aws_region}:${local.account_id}:alarm:${var.project_name}-*"
        ]
      },
      {
        # Strictly speaking CloudWatch publishes using the topic's own policy,
        # not the caller's identity. Granted anyway: this account has twice
        # rejected a call over an undocumented caller-side check.
        Sid      = "PublishAlerts"
        Effect   = "Allow"
        Action   = ["sns:Publish"]
        Resource = ["arn:aws:sns:${var.aws_region}:${local.account_id}:${var.alert_topic_name}"]
      },
    ]
  })
}

resource "aws_iam_role_policy_attachment" "github_deploy_monitoring" {
  role       = aws_iam_role.github_deploy.name
  policy_arn = aws_iam_policy.github_deploy_monitoring.arn
}
