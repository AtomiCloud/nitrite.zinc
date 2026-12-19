#!/usr/bin/env bash
# The api settings ConfigMap is mounted via subPath, so a config-only change never reaches a
# running pod (and the cluster Reloader ignores ConfigMaps). api.configChecksum.enabled adds a
# checksum/config pod-template annotation so such a change rolls the Deployment.
# Guards: off (default) => pod template byte-identical (no annotation, prod does not restart);
# on => annotation present; changes with appSettings; stable across renders.
set -euo pipefail
cd "$(dirname "$0")/../../infra/root_chart"
helm dependency build >/dev/null

fail=0
check() { # desc, expected, actual
  if [ "$2" != "$3" ]; then
    echo "❌ $1: expected '$2' got '$3'" >&2
    fail=1
  else
    echo "✅ $1"
  fi
}
# checksum/config of the zinc-api Deployment pod template ('' when absent)
annotation() {
  yq 'select(.kind == "Deployment" and .metadata.name == "zinc-api") | .spec.template.metadata.annotations["checksum/config"] // ""' <<<"$1"
}

for landscape in lapras pichu pikachu raichu; do
  base=(zinc . -f values.yaml -f "values.$landscape.yaml")
  off="$(helm template "${base[@]}")"
  on="$(helm template "${base[@]}" --set api.configChecksum.enabled=true)"
  on2="$(helm template "${base[@]}" --set api.configChecksum.enabled=true)"
  changed="$(helm template "${base[@]}" --set api.configChecksum.enabled=true --set api.appSettings.Smtp.Transport=Ses)"
  other="$(helm template "${base[@]}" --set api.configChecksum.enabled=true --set api.replicaCount=3)"

  a_off="$(annotation "$off")"
  a_on="$(annotation "$on")"
  check "$landscape: disabled by default -> no checksum annotation" "" "$a_off"
  check "$landscape: enabled -> sha256 annotation" "64" "${#a_on}"
  check "$landscape: enabled is deterministic" "$a_on" "$(annotation "$on2")"
  if [ "$a_on" = "$(annotation "$changed")" ]; then
    echo "❌ $landscape: a settings change did not change the checksum" >&2
    fail=1
  else
    echo "✅ $landscape: a settings change changes the checksum"
  fi
  check "$landscape: a non-config change keeps the checksum" "$a_on" "$(annotation "$other")"
  # the toggle must add exactly the annotation line to the api Deployment (other docs may hold
  # per-render random secrets, so compare only the Deployment)
  dep() { yq 'select(.kind == "Deployment" and .metadata.name == "zinc-api")' <<<"$1"; }
  d="$(diff <(dep "$off") <(dep "$on") | grep -c '^[<>]' || true)"
  check "$landscape: enabling changes only the annotation line" "1" "$d"
done
exit "$fail"
