terraform {
  required_version = ">= 1.6"
  required_providers {
    aws = { source = "hashicorp/aws", version = ">= 6.0, < 7.0" }
  }
  # Remote state (S3 + native locking). Left commented: nothing in this repository creates real resources.
  # backend "s3" { bucket = "<state-bucket>" key = "instagram/terraform.tfstate" region = "us-east-1" use_lockfile = true }
}
