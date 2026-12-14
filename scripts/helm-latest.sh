#!/usr/bin/env bash
set -euo pipefail

# Prints the latest published version of each Helm chart dependency.
charts=(
  "sulfoxide-bromine|ghcr.io/atomicloud/sulfoxide.bromine/sulfoxide-bromine"
  "postgresql|registry-1.docker.io/bitnamicharts/postgresql"
  "minio|registry-1.docker.io/bitnamicharts/minio"
  "dragonfly|ghcr.io/dragonflydb/dragonfly/helm/dragonfly"
)

echo "🔍 Querying latest chart versions..."
for entry in "${charts[@]}"; do
  name="${entry%%|*}"
  oci="${entry#*|}"
  latest="$(skopeo list-tags "docker://${oci}" | jq -r '.Tags[]' | sort -V | tail -n 1)"
  echo "${name}: ${latest}"
done
echo "✅ Done!"
