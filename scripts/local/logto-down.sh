#!/usr/bin/env bash
# Stop everything. Pass --wipe to also delete volumes and .env (full reset).
set -euo pipefail
cd "$(dirname "$0")/../../infra/local/logto"
# Compose parses required startup variables even for teardown. This fallback is
# scoped to this script and never used to start services or access the database.
export LOGTO_DB_PASSWORD="${LOGTO_DB_PASSWORD:-teardown-only}"
if [ "${1:-}" = "--wipe" ]; then
  docker compose --profile zinc down -v
  rm -f .env
else docker compose --profile zinc down; fi
