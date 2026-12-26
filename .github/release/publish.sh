#!/usr/bin/env bash
# Publishes a version: its Git tag, its NuGet package and its GitHub release.
#
#   publish.sh <version> <package.nupkg>
#
# The tag comes first, because it reserves the version. The GitHub release comes last, so a version that has one is
# complete. Running this again after a failure does only what is missing, and never replaces a published package.
# Needs GH_TOKEN and NUGET_API_KEY, and the whole Git history.
set -euo pipefail
version=$1
file=$2
here=$(dirname "$0")
rules="$here/release.mjs"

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

echo "==> NuGet package $version"
# Skips a version that is already there, because NuGet never lets one be replaced.
dotnet nuget push "$file" --source https://api.nuget.org/v3/index.json --api-key "$NUGET_API_KEY" --skip-duplicate

released=$(gh release list --exclude-drafts --limit 1000 --json tagName --jq '.[].tagName')
newest=$(node "$rules" is-newest "$version" <<< "$released")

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
dotnet add package AllAboard --version $version
\`\`\`

$(cat "$here/project/upgrading.md")
NOTES
fi
