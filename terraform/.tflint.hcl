# TFLint configuration for the main Atoll stack.
# Install plugins after changing versions: tflint --init
# Lint both stacks from this directory:   tflint --recursive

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
