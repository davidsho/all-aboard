#!/usr/bin/env bash
# Builds, lints and tests everything. Exits 0 only if all of it passes.
# Needs .NET 10 and Node 22.
set -euo pipefail
cd "$(dirname "$0")"

echo "==> Release rules: test"
node --test .github/release/*.test.mjs

echo "==> UI: install"
npm ci --prefix ui --no-audit --no-fund

echo "==> UI: lint, test and build"
npm run lint --prefix ui & lint=$!
npm test --prefix ui -- --watch=false & test=$!
npm run build --prefix ui & build=$!
# Waits for all three before failing, so that none is left running.
failed=0
for job in "$lint" "$test" "$build"; do wait "$job" || failed=1; done
[ "$failed" -eq 0 ]

# After the UI build, because the server serves its output.
echo "==> Server: build and lint"
dotnet build ProjectName.slnx
dotnet format ProjectName.slnx --verify-no-changes --no-restore

echo "==> Server: test"
dotnet test --solution ProjectName.slnx --no-build

echo "==> Everything passed"
