#!/usr/bin/env bash
# Fails when the chart copies of the app settings drift from App/Config
# (fix: scripts/local/config-sync.sh, then commit the result).
set -euo pipefail
cd "$(dirname "$0")/../.."
status=0
for chart in api_chart migration_chart; do
  if ! diff -r App/Config "infra/$chart/app" >/tmp/config-drift.$$ 2>&1; then
    echo "DRIFT: infra/$chart/app differs from App/Config:" >&2
    head -40 /tmp/config-drift.$$ >&2
    status=1
  fi
done
rm -f /tmp/config-drift.$$
if [ "$status" -ne 0 ]; then
  echo "Run scripts/local/config-sync.sh and commit the result." >&2
  exit 1
fi
echo "ok: chart settings match App/Config"
