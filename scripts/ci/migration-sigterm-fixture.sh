#!/usr/bin/env bash

set -euo pipefail

# ZINC-N01 fixture: proves, against a THROWAWAY local Postgres, that the migration Job
# honours the shutdown contract of diene-corpus concepts/cache-and-drain.md §2 inside the pod
# budget (terminationGracePeriodSeconds 18, minus the 3 s preStop sleep = 15 s after SIGTERM).
#
# It runs the real app in Migration mode (the same process the Job runs) and checks:
#   1. blocked   - SIGTERM while a migration statement waits on a lock: exit 143, inside the
#                  budget, the readiness file is removed, no client backend left behind
#   2. unreachable - SIGTERM while the connect retry loop waits on an unreachable database:
#                  exit 143 inside the budget
#   3. clean     - an uninterrupted run exits 0, the readiness file is removed and the Npgsql
#                  pool is closed (no client backend left behind)
#
# Needs docker (any postgres image already pulled works) and the dotnet SDK. No cloud, no
# secrets: the database is a container on 127.0.0.1 with a random password, removed on exit.
#
# Usage: scripts/ci/migration-sigterm-fixture.sh        (from the repo root)
#        BUDGET_MS=15000 PG_IMAGE=postgres:17-alpine scripts/ci/migration-sigterm-fixture.sh

BUDGET_MS="${BUDGET_MS:-15000}"
PG_IMAGE="${PG_IMAGE:-mirror.gcr.io/library/postgres:17-alpine}" # Docker Hub via mirror.gcr.io (no anonymous rate limit)
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
work="$(mktemp -d)"
name="zinc-migfix-$$"
pw="$(head -c 12 /dev/urandom | od -An -tx1 | tr -d ' \n')"
port="$(shuf -i 20000-40000 -n 1)"
dead_port="$(shuf -i 40001-45000 -n 1)"
app_pid=""
lock_pid=""

cleanup() {
  if [[ -n ${app_pid} ]]; then kill -KILL "${app_pid}" 2>/dev/null || true; fi
  if [[ -n ${lock_pid} ]]; then kill -KILL "${lock_pid}" 2>/dev/null || true; fi
  docker rm -f "${name}" >/dev/null 2>&1 || true
  rm -rf "${work}"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  exit 1
}

psql_() { docker exec "${name}" psql -U zinc -d "${1}" -tAqX -c "${2}"; }

# client backends of one database that are not psql sessions (= the app's Npgsql pool)
app_backends() {
  psql_ postgres "select count(*) from pg_stat_activity where datname='${1}' and backend_type='client backend' and application_name <> 'psql'"
}

now_ms() { echo $(($(date +%s%N) / 1000000)); }

echo "== build"
(cd "${root}" && dotnet build App --nologo -v q -c Debug 2>&1 | tail -3)
dll="${root}/App/bin/Debug/net8.0/App.dll"
[[ -f ${dll} ]] || fail "App.dll not built: ${dll}"

echo "== throwaway postgres ${PG_IMAGE} on 127.0.0.1:${port}"
docker run -d --rm --name "${name}" -e POSTGRES_USER=zinc -e POSTGRES_PASSWORD="${pw}" \
  -e POSTGRES_DB=postgres -p "127.0.0.1:${port}:5432" "${PG_IMAGE}" >/dev/null
for _ in $(seq 1 60); do
  docker exec "${name}" pg_isready -U zinc >/dev/null 2>&1 && break
  sleep 0.5
done
psql_ postgres "create database mig_blocked" >/dev/null
psql_ postgres "create database mig_clean" >/dev/null

# the app, exactly as the Job runs it: Migration mode, settings from the App/ content root,
# per-run overrides through the NITRITE_ environment prefix. The blocks that need other
# services are switched off so only the database is involved.
start_app() { # <database> <host-port> <log> <ready-file>
  (
    cd "${root}/App"
    LANDSCAPE=local \
      MIGRATION_READY_FILE="${4}" \
      NITRITE_App__Mode=Migration \
      NITRITE_Database__MAIN__Host=127.0.0.1 \
      NITRITE_Database__MAIN__Port="${2}" \
      NITRITE_Database__MAIN__User=zinc \
      NITRITE_Database__MAIN__Password="${pw}" \
      NITRITE_Database__MAIN__Database="${1}" \
      NITRITE_Database__MAIN__AutoMigrate=true \
      NITRITE_Database__MAIN__Timeout=120 \
      NITRITE_BlockStorage__MAIN__EnsureBucketCreation=false \
      exec dotnet "${dll}"
  ) >"${3}" 2>&1 &
  app_pid=$!
}

# SIGTERM the app, wait for it, set ${exit_code} and ${elapsed_ms}
term_and_time() {
  local t0 t1
  t0="$(now_ms)"
  kill -TERM "${app_pid}"
  # watchdog: a process that ignores SIGTERM is SIGKILLed shortly after the budget, as the
  # kubelet would, and the run then fails on its exit code
  (sleep $((BUDGET_MS / 1000 + 3)) && kill -KILL "${app_pid}" 2>/dev/null) &
  local dog=$!
  set +e
  wait "${app_pid}"
  exit_code=$?
  set -e
  kill "${dog}" 2>/dev/null || true
  t1="$(now_ms)"
  app_pid=""
  elapsed_ms=$((t1 - t0))
}

assert_budget() {
  [[ ${exit_code} -eq 143 ]] || fail "$1: exit code ${exit_code}, expected 143"
  [[ ${elapsed_ms} -le ${BUDGET_MS} ]] || fail "$1: took ${elapsed_ms} ms, budget ${BUDGET_MS} ms"
}

# ---------------------------------------------------------------- 1. blocked
echo "== 1. blocked: SIGTERM while a migration statement waits on a lock"
# an uncommitted CREATE TABLE of the history table: EF's own CREATE TABLE waits on its
# unique index until this transaction ends
docker exec -i "${name}" psql -U zinc -d mig_blocked -qX \
  -c 'BEGIN; CREATE TABLE "__EFMigrationsHistory" ("MigrationId" varchar(150) primary key, "ProductVersion" varchar(32) not null); SELECT pg_sleep(600);' \
  >/dev/null 2>&1 &
lock_pid=$!
sleep 1
ready="${work}/blocked.ready"
start_app mig_blocked "${port}" "${work}/blocked.log" "${ready}"
waiting=0
for _ in $(seq 1 120); do
  waiting="$(psql_ postgres "select count(*) from pg_stat_activity where datname='mig_blocked' and wait_event_type='Lock'")"
  [[ ${waiting} -ge 1 ]] && break
  kill -0 "${app_pid}" 2>/dev/null || fail "blocked: the app exited before it hit the lock (see log below)$(
    echo
    tail -20 "${work}/blocked.log"
  )"
  sleep 0.5
done
[[ ${waiting} -ge 1 ]] || fail "blocked: the migration never waited on the lock"
[[ -f ${ready} ]] || fail "blocked: readiness file missing while the migration is live"
term_and_time
assert_budget blocked
[[ ! -e ${ready} ]] || fail "blocked: readiness file still present after SIGTERM"
sleep 1
left="$(app_backends mig_blocked)"
[[ ${left} -eq 0 ]] || fail "blocked: ${left} app backend(s) left behind (pool not closed)"
kill -KILL "${lock_pid}" 2>/dev/null || true
wait "${lock_pid}" 2>/dev/null || true
lock_pid=""
echo "   ok: exit 143 in ${elapsed_ms} ms (budget ${BUDGET_MS} ms), ready file removed, 0 backends left"
blocked_ms="${elapsed_ms}"

# ------------------------------------------------------------ 2. unreachable
echo "== 2. unreachable: SIGTERM while the connect retry loop waits"
ready="${work}/dead.ready"
start_app mig_clean "${dead_port}" "${work}/dead.log" "${ready}"
for _ in $(seq 1 120); do
  grep -q "Waiting for new attempt" "${work}/dead.log" 2>/dev/null && break
  kill -0 "${app_pid}" 2>/dev/null || fail "unreachable: the app exited early$(
    echo
    tail -20 "${work}/dead.log"
  )"
  sleep 0.5
done
grep -q "Waiting for new attempt" "${work}/dead.log" || fail "unreachable: the retry loop never started"
[[ -f ${ready} ]] || fail "unreachable: readiness file missing while the migration is live"
term_and_time
assert_budget unreachable
[[ ! -e ${ready} ]] || fail "unreachable: readiness file still present after SIGTERM"
echo "   ok: exit 143 in ${elapsed_ms} ms (budget ${BUDGET_MS} ms), ready file removed"
dead_ms="${elapsed_ms}"

# ------------------------------------------------------------------ 3. clean
echo "== 3. clean: an uninterrupted run"
ready="${work}/clean.ready"
start_app mig_clean "${port}" "${work}/clean.log" "${ready}"
set +e
wait "${app_pid}"
code=$?
set -e
app_pid=""
[[ ${code} -eq 0 ]] || fail "clean: exit code ${code}, expected 0$(
  echo
  tail -20 "${work}/clean.log"
)"
[[ ! -e ${ready} ]] || fail "clean: readiness file still present after the run"
sleep 1
left="$(app_backends mig_clean)"
[[ ${left} -eq 0 ]] || fail "clean: ${left} app backend(s) left behind (pool not closed)"
applied="$(psql_ mig_clean 'select count(*) from "__EFMigrationsHistory"')"
[[ ${applied} -ge 1 ]] || fail "clean: no migration was applied"
echo "   ok: exit 0, ${applied} migrations applied, ready file removed, 0 backends left"

echo "PASS: blocked ${blocked_ms} ms, unreachable ${dead_ms} ms (budget ${BUDGET_MS} ms of the 18 s grace minus 3 s preStop)"
