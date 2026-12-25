#!/usr/bin/env bash
# Turns the template's files into a new project's: renames ProjectName, puts the project's README in place and
# removes everything that only the template needs. Changes files only. setup.sh runs this for you.
# Usage: .template/rename.sh MyTool owner/my-tool
set -euo pipefail
cd "$(dirname "$0")/.."

name=${1:-}
if ! [[ $name =~ ^[A-Z][A-Za-z0-9]*$ ]]; then
  echo "Give the project's name as a C# name, such as MyTool" >&2
  exit 1
fi
# In lower case, because an image's address has to be.
repo=$(tr '[:upper:]' '[:lower:]' <<< "${2:-}")
if ! [[ $repo =~ ^[a-z0-9-]+/[a-z0-9._-]+$ ]]; then
  echo "Give the project's repo on GitHub, such as owner/my-tool" >&2
  exit 1
fi

git mv -f .template/README.md README.md
# Kept out of the template's own workflows, so that the template never publishes anything.
git mv .template/release.yml .github/workflows/release.yml
git rm -rqf .template .github/workflows/template.yml

git grep -lz ProjectName | NAME=$name xargs -0 perl -pi -e 's/ProjectName/$ENV{NAME}/g'
REPO=$repo perl -pi -e 's{OWNER/REPO}{$ENV{REPO}}g' README.md
# Deepest first, so that a folder is still there when its contents are renamed.
find . -depth -name '*ProjectName*' -not -path './.git/*' -not -path '*/node_modules/*' | while IFS= read -r path; do
  folder=$(dirname "$path")
  file=$(basename "$path")
  mv "$path" "$folder/${file//ProjectName/$name}"
done

# The new name can change the order that usings must be sorted in.
dotnet format "$name.slnx"
