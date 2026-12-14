#!/usr/bin/env bash
set -euo pipefail

# CI_DOCKER_DRY_RUN=true prints the tag plan and exits without logging in, building or pushing.
CI_DOCKER_DRY_RUN="${CI_DOCKER_DRY_RUN:-false}"

# check for necessary env vars
required=(
  DOMAIN GITHUB_REPO_REF GITHUB_SHA GITHUB_BRANCH
  CI_DOCKER_IMAGE CI_DOCKER_CONTEXT CI_DOCKERFILE CI_DOCKER_PLATFORM
  LATEST_BRANCH
)
if [[ "${CI_DOCKER_DRY_RUN}" != 'true' ]]; then
  required+=(DOCKER_PASSWORD DOCKER_USER)
fi
for name in "${required[@]}"; do
  if [[ -z "${!name:-}" ]]; then
    echo "❌ '${name}' env var not set"
    exit 1
  fi
done

onExit() {
  rc="$?"
  if [[ "$rc" == '0' ]]; then
    echo "✅ Successfully built and run images"
  else
    echo "❌ Failed to run Docker image"
  fi
}

trap onExit EXIT

echo "📝 Generating Image tags..."

# Obtain image
IMAGE_ID="${DOMAIN}/${GITHUB_REPO_REF}/${CI_DOCKER_IMAGE//[._-]*$//}"
IMAGE_ID=$(echo "${IMAGE_ID}" | tr '[:upper:]' '[:lower:]') # convert to lower case

# obtaining the version
SHA="$(echo "${GITHUB_SHA}" | head -c 6)"
# shellcheck disable=SC2001
BRANCH="$(echo "${GITHUB_BRANCH}" | sed 's/[._-]*$//')"
IMAGE_VERSION="${SHA}-${BRANCH}"

# Generate image references
COMMIT_IMAGE_REF="${IMAGE_ID}:${IMAGE_VERSION}"
BRANCH_IMAGE_REF="${IMAGE_ID}:${BRANCH}"
LATEST_IMAGE_REF="${IMAGE_ID}:latest"

# Generate cache references
CACHE_COMMIT="${IMAGE_ID}/${SHA}-${BRANCH}"
CACHE_BRANCH="${IMAGE_ID}/${BRANCH}"
CACHE_LATEST="${IMAGE_ID}/latest"

echo "  ✅ Commit Image Ref: ${COMMIT_IMAGE_REF}"
echo "  ✅ Branch Image Ref: ${BRANCH_IMAGE_REF}"
echo "  ✅ Latest Image Ref: ${LATEST_IMAGE_REF}"
echo ""
echo "  ✅ Commit Cache: ${CACHE_COMMIT}"
echo "  ✅ Branch Cache: ${CACHE_BRANCH}"
echo "  ✅ Latest Cache: ${CACHE_LATEST}"

# 'latest' is only tagged for the LATEST_BRANCH (main)
tags=(-t "${COMMIT_IMAGE_REF}" -t "${BRANCH_IMAGE_REF}")
if [[ "$BRANCH" == "$LATEST_BRANCH" ]]; then
  echo "🔎 Detected branch is '${LATEST_BRANCH}', push 'latest' tag!"
  tags+=(-t "${LATEST_IMAGE_REF}")
fi

if [[ "${CI_DOCKER_DRY_RUN}" == 'true' ]]; then
  echo "ℹ️ Dry run: planned tags: ${tags[*]}"
  echo "ℹ️ Dry run: skipping login, build and push"
  exit 0
fi

# Login to GitHub Registry
echo "🔐 Logging into docker registry..."
echo "${DOCKER_PASSWORD}" | docker login "${DOMAIN}" -u "${DOCKER_USER}" --password-stdin
echo "✅ Successfully logged into docker registry!"

echo "🔨 Building Dockerfile..."
docker buildx build \
  "${CI_DOCKER_CONTEXT}" \
  -f "${CI_DOCKERFILE}" \
  --platform="${CI_DOCKER_PLATFORM}" \
  --push \
  "${tags[@]}"
echo "✅ Pushed branch image!"
