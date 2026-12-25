#!/usr/bin/env bash
# Finishes a repo created from this template: does what GitHub doesn't copy (settings, label, secrets, ruleset),
# renames the project, then commits and pushes to main. Run it once, from a new clone. If it stops before the push,
# delete the clone, clone the repo again and rerun it. It keeps any secrets already set.
# Usage: .template/setup.sh MyTool
set -euo pipefail

SKILLS_REPO=davidsho/claude-skills

stop() { echo "$1" >&2; exit 1; }

add_deploy_key() {
  local repo=$1 folder
  folder=$(mktemp -d)
  # shellcheck disable=SC2064 # Filled in now, because the variable is gone when the script exits.
  trap "rm -f '$folder/key' '$folder/key.pub'" EXIT
  ssh-keygen -q -t ed25519 -N '' -C "$repo PR review" -f "$folder/key"
  # The public half first, because a rerun skips this once the secret is set.
  gh repo deploy-key add "$folder/key.pub" -R "$SKILLS_REPO" --title "$repo PR review"
  gh secret set DS_SKILLS_DEPLOY_KEY -R "$repo" < "$folder/key"
}

# In a function, so that bash has read all of it before rename.sh deletes this file.
main() {
  local name=${1:-} tool repo secrets ruleset
  cd "$(dirname "$0")/.."

  [[ $name =~ ^[A-Z][A-Za-z0-9]*$ ]] || stop "Give the project's name as a C# name, such as MyTool"
  for tool in gh dotnet ssh-keygen perl; do
    command -v "$tool" > /dev/null || stop "$tool isn't installed"
  done
  [ -z "$(git status --porcelain)" ] || stop "Commit or undo your changes first"
  [ "$(git branch --show-current)" = main ] || stop "Switch to main first"
  repo=$(gh repo view --json nameWithOwner --jq .nameWithOwner)
  [ "$(gh api "repos/$repo" --jq .is_template)" = false ] || stop "$repo is the template. Run this in a repo created from it"
  ruleset=$(cat .template/ruleset.json)

  echo "==> $repo: settings"
  # Squash is the only way to merge, because the squashed commit takes the PR's title, which sets the version.
  gh api --method PATCH "repos/$repo" --silent \
    -F allow_squash_merge=true -F allow_merge_commit=false -F allow_rebase_merge=false \
    -f squash_merge_commit_title=PR_TITLE -f squash_merge_commit_message=COMMIT_MESSAGES
  gh api --method PUT "repos/$repo/actions/permissions/workflow" --silent \
    -f default_workflow_permissions=read -F can_approve_pull_request_reviews=false
  gh label create re-review -R "$repo" --force --color 5319e7 --description "Ask for another automatic review"

  echo "==> $repo: secrets for the PR review"
  secrets=$(gh secret list -R "$repo" --json name --jq '.[].name')
  if ! grep -qx DS_SKILLS_DEPLOY_KEY <<< "$secrets"; then add_deploy_key "$repo"; fi
  if ! grep -qx CLAUDE_CODE_OAUTH_TOKEN <<< "$secrets"; then
    echo "Paste a token from 'claude setup-token'"
    gh secret set CLAUDE_CODE_OAUTH_TOKEN -R "$repo"
  fi

  echo "==> Rename to $name"
  .template/rename.sh "$name" "$repo"
  git add --all
  # Without a type such as "feat:", so that this publishes nothing.
  git commit --quiet --message "Set up $name from the template"
  git push origin main

  # Last, because it stops pushes to main.
  echo "==> $repo: protect main"
  gh api --method POST "repos/$repo/rulesets" --silent --input - <<< "$ruleset" \
    || stop "Everything is done except the ruleset. Add it with: git show HEAD~:.template/ruleset.json | gh api --method POST repos/$repo/rulesets --input -"

  echo "==> Done. Next: write the README's first lines, then agree the spec and draft the issues."
}

main "$@"
