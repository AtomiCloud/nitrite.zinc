#!/usr/bin/env bash

set -eou pipefail
./scripts/ci/config-drift.sh
dotnet tool restore
dotnet restore
pre-commit run --all
