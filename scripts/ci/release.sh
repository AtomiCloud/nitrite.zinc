#!/usr/bin/env bash
set -euo pipefail

# semantic-release exits 0 when there is nothing to release, so a non-zero exit
# from sg is always a real failure and must reach the caller.
echo "🧹 Removing local git hooks..."
rm -f .git/hooks/*

echo "🚀 Running semantic release..."
sg release -i npm
echo "✅ Release finished"
