variable "aws_region" {
  description = "AWS region"
  type        = string
  default     = "us-east-1"
}

variable "project_name" {
  description = "Project name"
  type        = string
  default     = "atoll-api"
}

variable "container_port" {
  description = "Port exposed by the docker image"
  type        = number
  default     = 8080
}

variable "cpu" {
  description = "Fargate instance CPU units to provision (1 vCPU = 1024 CPU units)"
  type        = string
  default     = "1024"
}

variable "memory" {
  description = "Fargate instance memory to provision (in MiB); 2048 is the startup minimum for the full AUR catalog"
  type        = string
  default     = "2048"
}

variable "image_tag" {
  description = "Container image tag to deploy (CI passes the git commit SHA)"
  type        = string
  default     = "latest"
}

variable "mongo_database" {
  description = "Application database name used in the DocumentDB connection string"
  type        = string
  default     = "atoll"
}

variable "docdb_instance_class" {
  description = "DocumentDB instance class (db.t4g.medium is the only T4G class DocumentDB offers)"
  type        = string
  default     = "db.t4g.medium"
}

variable "docdb_engine_version" {
  description = "DocumentDB engine version"
  type        = string
  default     = "8.0.1"
}

variable "docdb_master_username" {
  description = "DocumentDB master username"
  type        = string
  default     = "atollmaster"
}

variable "api_domain_name" {
  description = "Custom domain name served by the CloudFront distribution that fronts the ALB"
  type        = string
  default     = "atoll.seafoam-labs.org"
}

variable "waf_rate_limit" {
  description = "Requests per viewer IP per 5-minute window before the WAF blocks them (WAF minimum is 10)"
  type        = number
  default     = 250
}

# ARN of the shared alert topic from the Buoy stack, passed by CI from the
# ALERTING_SNS_TOPIC_ARN repository variable. Empty means "no alerting", which
# keeps PR plans and local applies working before the variable is set.
variable "alerting_topic_arn" {
  description = "SNS topic alarm actions publish to; alarms are skipped when empty"
  type        = string
  default     = ""
}
