#!/usr/bin/env bash
# Builds, lints and tests everything. Exits 0 only if all of it passes.
# Needs .NET 10, Node 22 and a running Docker.
set -euo pipefail
cd "$(dirname "$0")"

echo "==> Release rules: test"
node --test .github/release/*.test.mjs

echo "==> Build and lint"
dotnet build AllAboard.slnx
dotnet format AllAboard.slnx --verify-no-changes --no-restore

echo "==> Test"
dotnet test --solution AllAboard.slnx --no-build

echo "==> Everything passed"
