# TFLint configuration for the bootstrap stack.
# Mirrors ../.tflint.hcl so `tflint --recursive` and editor integrations
# pick up the same rules in this separate root module. Keep versions in sync.

tflint {
  required_version = ">= 0.50"
}

plugin "terraform" {
  enabled = true
  preset  = "recommended"
}

plugin "aws" {
  enabled = true
  version = "0.50.0"
  source  = "github.com/terraform-linters/tflint-ruleset-aws"
}
