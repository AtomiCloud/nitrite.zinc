#!/usr/bin/env bash

set -euo pipefail

# One .NET lint command for the pre-commit hook, local runs and the dormant CI
# (owner rule A93-hooks-installed-tools): the restored project toolchain, no Nix copy.
dotnet tool restore
dotnet restore

find . -type f \( -name '*.csproj' -o -name '*.fsproj' \) -not -path './node_modules/*' |
  sort |
  while read -r project; do
    echo "Linting ${project}"
    dotnet format style --no-restore --severity info --verify-no-changes "${project}"
  done
