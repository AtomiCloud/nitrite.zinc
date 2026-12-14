#!/usr/bin/env bash
set -euo pipefail

# check for necessary env vars
for name in DOMAIN DOCKER_PASSWORD DOCKER_USER GITHUB_SHA GITHUB_BRANCH GITHUB_REPO_REF; do
  if [[ -z "${!name:-}" ]]; then
    echo "❌ '${name}' env var not set"
    exit 1
  fi
done

# optional: chart version (e.g. from the release tag); defaults to a pre-release version
HELM_VERSION="${1:-}"

SHA="$(echo "${GITHUB_SHA}" | head -c 6)"
# shellcheck disable=SC2001
BRANCH="$(echo "${GITHUB_BRANCH}" | sed 's/[._-]*$//')"
IMAGE_VERSION="${SHA}-${BRANCH}"

if [[ -z "${HELM_VERSION}" ]]; then
  HELM_VERSION="v0.0.0-${IMAGE_VERSION}"
fi

echo "📝 Generating Image tags..."
echo "📝 Helm version: ${HELM_VERSION}"
echo "📝 Image version: ${IMAGE_VERSION}"

echo "📝 Updating Chart.yaml..."

find . -name "Chart.yaml" | while read -r file; do
  echo "📝 Updating AppVersion: $file"
  yq eval ".appVersion = \"${IMAGE_VERSION}\"" "$file" >"${file}.tmp"
  mv "${file}.tmp" "$file"
  echo "✅ Updated AppVersion: $file"
done

echo "✅ Updated Chart.yaml"

onExit() {
  rc="$?"
  rm -rf ./uploads
  if [ "$rc" = '0' ]; then
    echo "✅ Successfully published helm chart"
  else
    echo "❌ Failed to publish helm chart"
  fi
}
trap onExit EXIT

cd ./infra/root_chart || exit

# login to registry
echo "🔐 Logging into docker registry..."
echo "${DOCKER_PASSWORD}" | helm registry login "${DOMAIN}" -u "${DOCKER_USER}" --password-stdin

# packaging helm chart
echo "📦 Packaging helm chart..."
helm dependency build
helm package . -u --version "${HELM_VERSION}" --app-version "${IMAGE_VERSION}" -d ./uploads

# push helm chart
echo "📤 Pushing helm chart..."
for filename in ./uploads/*.tgz; do
  OCI_REF="$(echo "oci://${DOMAIN}/${GITHUB_REPO_REF}" | tr '[:upper:]' '[:lower:]')"
  echo "📤 Pushing ${filename} to ${OCI_REF}"
  helm push "$filename" "${OCI_REF}"
done
