#!/usr/bin/env bash

set -eou pipefail
dotnet tool restore
dotnet restore
pre-commit run --all
