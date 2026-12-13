#!/usr/bin/env bash
# Stop everything. Pass --wipe to also delete volumes and .env (full reset).
set -euo pipefail
cd "$(dirname "$0")"
if [ "${1:-}" = "--wipe" ]; then docker compose --profile zinc down -v; rm -f .env; else docker compose --profile zinc down; fi
