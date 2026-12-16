#!/usr/bin/env bash
# Guard for ZINC-R8-04: the legacy streamcache StatefulSet must never gain
# volumeClaimTemplates (immutable on an existing install); persistence lives in streamcachepv.
set -euo pipefail
cd "$(dirname "$0")/../../infra/root_chart"
helm dependency build >/dev/null
for landscape in lapras pichu pikachu raichu; do
  out=$(helm template zinc . -f values.yaml -f "values.$landscape.yaml")
  legacy=$(awk '/^kind: StatefulSet/{b=""; keep=1} keep{b=b"\n"$0} /^---/{if (b ~ /name: zinc-streamcache-master/) print b; b=""; keep=0} END{if (b ~ /name: zinc-streamcache-master/) print b}' <<<"$out")
  if grep -q volumeClaimTemplates <<<"$legacy"; then
    echo "FAIL($landscape): legacy streamcache gained volumeClaimTemplates" >&2
    exit 1
  fi
  pv=$(helm template zinc . -f values.yaml -f "values.$landscape.yaml" --set streamcachepv.enable=true)
  grep -q volumeClaimTemplates <<<"$pv" || {
    echo "FAIL($landscape): streamcachepv has no persistent claim" >&2
    exit 1
  }
  # the runbook must name Services the chart really renders
  for svc in zinc-streamcache-master zinc-streamcachepv-master; do
    grep -q "^  name: $svc\$" <<<"$pv" || {
      echo "FAIL($landscape): no rendered Service/object $svc" >&2
      exit 1
    }
    grep -q "$svc:6379" ../../docs/ops/stream-persistence-cutover.md || {
      echo "FAIL: runbook lacks $svc:6379" >&2
      exit 1
    }
  done
done
echo "ok: legacy streamcache stays claim-free; streamcachepv is persistent"
