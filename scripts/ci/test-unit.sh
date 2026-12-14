#!/usr/bin/env bash
set -euo pipefail

echo "⬇️ Restoring dependencies..."
dotnet restore

echo "🧪 Running unit tests..."
dotnet test UnitTest --no-restore

echo "✅ Unit tests passed"
