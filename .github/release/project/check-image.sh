#!/usr/bin/env bash
# This folder holds everything in the release that only this project needs. To reuse the rest elsewhere, replace it.
#
#   check-image.sh                      Builds the image from source, as compose.yaml says, and checks it.
#   check-image.sh <image> <version>    Checks a local image, and that it says it is that version.
#
# Starts the app, and passes if it answers with its version. Needs port 8080.
set -euo pipefail
cd "$(dirname "$0")/../../.."
image=${1:-}
# What a build that isn't a release says.
version=${2:-0.0.0}

override='services: {}'
start=(--build)
if [ -n "$image" ]; then
  override="services: { app: { image: '$image' } }"
  start=(--no-build)
fi
# A project of its own, so that cleaning up can't remove the data of someone trying the app on this machine.
compose() { docker compose --project-name release-check --file compose.yaml --file - "$@" <<< "$override"; }

finish() {
  local result=$?
  if [ "$result" -ne 0 ]; then compose logs; fi
  compose down --volumes
  exit "$result"
}
trap finish EXIT

compose up --detach "${start[@]}"

# Keeps trying, because the app takes a moment to start.
answer=$(curl -sS --fail --max-time 5 --retry 30 --retry-delay 2 --retry-all-errors http://localhost:8080/api/version)
echo "$answer"
if ! jq -e --arg version "$version" '.version == $version' <<< "$answer" > /dev/null; then
  echo "::error::The image doesn't say it is version $version"
  exit 1
fi
