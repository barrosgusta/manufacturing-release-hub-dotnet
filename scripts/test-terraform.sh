#!/usr/bin/env bash
set -euo pipefail
cd -P "$(dirname "$0")/../infra/azure"

# Use the checked-in lock file and plan-only tests with a mocked AzureRM provider.
export CHECKPOINT_DISABLE=1
terraform fmt -check -recursive
terraform init -backend=false -input=false -lockfile=readonly
terraform validate
terraform test
