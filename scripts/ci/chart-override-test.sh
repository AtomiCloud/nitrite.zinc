#!/usr/bin/env bash
# ZINC G12: appSettings overrides must win for EVERY type (false, 0, "") over the shipped
# settings files, in both the api and migration charts. Renders the real sub-charts with
# `helm template` and inspects the merged settings with yq.
set -euo pipefail
cd "$(dirname "$0")/../.."

fail=0
check() { # desc, expected, actual
  if [ "$2" != "$3" ]; then
    echo "❌ $1: expected '$2' got '$3'" >&2
    fail=1
  else
    echo "✅ $1"
  fi
}

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

for chart in api_chart migration_chart; do
  c="infra/$chart"
  # a landscape file whose values are the opposite of the overrides (true / non-zero / non-empty)
  cp -r "$c" "$tmp/$chart"
  yq -i '.Cache.MAIN.SSL = true | .Cache.MAIN.SyncTimeout = 50 | .Swagger.Title = "from-file" | .Telemetry.Otlp.Enabled = true | .Nested.Keep = "kept" | .Nested.Flip = true' "$tmp/$chart/app/settings.lapras.yaml"
  yq -i '.Cache.MAIN.SSL = true | .Cache.MAIN.SyncTimeout = 50 | .Swagger.Title = "from-file" | .Telemetry.Otlp.Enabled = true | .Nested.Keep = "kept" | .Nested.Flip = true' "$tmp/$chart/app/settings.yaml"
  cat >"$tmp/$chart.values.yaml" <<'YAML'
appSettings:
  Cache:
    MAIN:
      SSL: false
      SyncTimeout: 0
  Swagger:
    Title: ''
  Telemetry:
    Otlp:
      Enabled: false
  Nested:
    Flip: false
YAML
  if ! (cd "$tmp/$chart" && helm dependency build >/dev/null 2>&1); then echo "ℹ️ helm dependency build skipped for $chart"; fi
  out="$(helm template t "$tmp/$chart" -f "$tmp/$chart.values.yaml" --set serviceTree.landscape=lapras)"
  for f in settings.yaml settings.lapras.yaml; do
    doc="$(yq "select(.kind == \"ConfigMap\" and (.metadata.name | test(\"config\"))) | .data[\"$f\"]" <<<"$out")"
    check "$chart $f: bool false beats true" "false" "$(yq '.Cache.MAIN.SSL' <<<"$doc")"
    check "$chart $f: int 0 beats 50" "0" "$(yq '.Cache.MAIN.SyncTimeout' <<<"$doc")"
    check "$chart $f: empty string beats a value" "" "$(yq '.Swagger.Title' <<<"$doc")"
    check "$chart $f: nested false beats true" "false" "$(yq '.Telemetry.Otlp.Enabled' <<<"$doc")"
    check "$chart $f: sibling keys are kept (deep merge)" "kept" "$(yq '.Nested.Keep' <<<"$doc")"
    check "$chart $f: nested false in a sibling map" "false" "$(yq '.Nested.Flip' <<<"$doc")"
  done
  # no override -> the file value stands
  out2="$(helm template t "$tmp/$chart" --set serviceTree.landscape=lapras)"
  doc2="$(yq 'select(.kind == "ConfigMap" and (.metadata.name | test("config"))) | .data["settings.lapras.yaml"]' <<<"$out2")"
  check "$chart: without an override the file value stands" "true" "$(yq '.Cache.MAIN.SSL' <<<"$doc2")"
done

exit "$fail"
