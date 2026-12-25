#!/usr/bin/env bash
# Publishes a version: its Git tag, its image, `latest` and its GitHub release.
#
#   publish.sh <version> <image.tar>
#
# The tag comes first, because it reserves the version. The GitHub release comes last, so a version that has one is
# complete. Running this again after a failure does only what is missing, and never replaces a published image.
# Needs GH_TOKEN, GITHUB_REPOSITORY and GITHUB_ACTOR, and the whole Git history.
set -euo pipefail
version=$1
file=$2
here=$(dirname "$0")
rules="$here/release.mjs"
registry=ghcr.io
name=$(tr '[:upper:]' '[:lower:]' <<< "$GITHUB_REPOSITORY")
image=$registry/$name

# Another release may have finished since this version was chosen, if only this job is run again.
planned=$(node "$rules" plan)
if [ -z "$planned" ]; then
  echo "::notice::A later version already includes this commit, so there is nothing left to publish"
  exit 0
elif [ "$planned" != "$version" ]; then
  echo "::error::This commit is now version $planned, not $version. Choose \"Re-run all jobs\" to build it again"
  exit 1
fi

echo "==> Tag v$version"
if ! git rev-parse --quiet --verify "refs/tags/v$version"; then
  git tag "v$version"
  git push origin "refs/tags/v$version"
fi

echo "==> Image $image:$version"
# Asks for the right to push too, because GitHub refuses a token that can only read a package that doesn't exist yet.
token=$(curl -sS --fail --retry 3 --user "$GITHUB_ACTOR:$GH_TOKEN" \
  "https://$registry/token?service=$registry&scope=repository:$name:pull,push" | jq -er .token)
status=$(curl -sS --retry 3 --output /dev/null --write-out '%{http_code}' \
  --header "Authorization: Bearer $token" --header 'Accept: application/vnd.oci.image.index.v1+json' \
  "https://$registry/v2/$name/manifests/$version")
skopeo login --username "$GITHUB_ACTOR" --password-stdin "$registry" <<< "$GH_TOKEN"
case $status in
  200) echo "Already published" ;;
  404) skopeo copy --all --preserve-digests "oci-archive:$file" "docker://$image:$version" ;;
  *)
    echo "::error::Can't tell whether $image:$version exists, because the registry answered $status"
    exit 1
    ;;
esac

released=$(gh release list --exclude-drafts --limit 1000 --json tagName --jq '.[].tagName')
newest=$(node "$rules" is-newest "$version" <<< "$released")
if [ "$newest" = true ]; then
  echo "==> Image $image:latest"
  skopeo copy --all --preserve-digests "docker://$image:$version" "docker://$image:latest"
fi

echo "==> GitHub release v$version"
if grep -qxF "v$version" <<< "$released"; then
  echo "Already published"
else
  prerelease=false
  if [[ $version == 0.* ]]; then prerelease=true; fi
  latest=$newest
  # GitHub doesn't accept a pre-release as its latest release.
  if [ "$prerelease" = true ]; then latest=false; fi
  changes=$(node "$rules" notes "$version" <<< "$released")
  gh release create "v$version" --verify-tag --title "v$version" --prerelease="$prerelease" --latest="$latest" \
    --notes-file - << NOTES
$changes

## Get it

\`\`\`bash
docker pull $image:$version
\`\`\`

$(cat "$here/project/upgrading.md")
NOTES
fi
