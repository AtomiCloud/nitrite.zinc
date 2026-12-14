#!/usr/bin/env bash
# Generate .env secrets (once), start Logto (+ optional zinc deps with --zinc), and seed. Idempotent.
set -euo pipefail
cd "$(dirname "$0")/../../infra/local/logto"
touch .env; chmod 600 .env
gen() { grep -q "^$1=" .env || echo "$1=$(openssl rand -hex 16)" >> .env; }
gen LOGTO_DB_PASSWORD; gen ZINC_DB_PASSWORD; gen ZINC_CACHE_PASSWORD; gen ZINC_STORAGE_USER; gen ZINC_STORAGE_PASSWORD
if [ "${1:-}" = "--zinc" ]; then
  docker compose --profile zinc up -d --wait
else
  docker compose up -d --wait
fi
bun seed.ts
