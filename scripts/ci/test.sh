#!/usr/bin/env bash

set -euo pipefail

# Usage: scripts/ci/test.sh <unit|integration>
# One Cobertura report per test tier at reports/<tier>/ (never one merged file).
tier="${1:?usage: test.sh <unit|integration>}"

case "${tier}" in
unit) project="UnitTest" ;;
integration) project="IntTest" ;;
*)
  echo "unknown tier '${tier}' (expected unit|integration)" >&2
  exit 1
  ;;
esac

out="reports/${tier}"
rm -rf "${out}"
mkdir -p "${out}"

if [ "${tier}" = "unit" ]; then
  # email templates: render + Handlebars fill + "no placeholder contact is ever emailed" guard
  (cd App/Templates/Email && bun install --frozen-lockfile && bun test)
fi

dotnet test "${project}" \
  --collect:"XPlat Code Coverage" \
  --results-directory "${out}/raw" \
  --logger "junit;LogFilePath=$(pwd)/${out}/junit.xml" \
  -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura

# flatten coverlet's GUID folder into the tier's single Cobertura file
report="$(find "${out}/raw" -name 'coverage.cobertura.xml' | head -n 1)"
if [ -z "${report}" ]; then
  echo "no Cobertura report produced for ${tier}" >&2
  exit 1
fi
cp "${report}" "${out}/cobertura.xml"
rm -rf "${out}/raw"
echo "wrote ${out}/cobertura.xml"
