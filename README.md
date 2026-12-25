# Project template

Starts a new open-source project with the setup from [Redeliver](https://github.com/davidsho/redeliver): a .NET 10 app that serves an Angular UI, one command that checks everything, CI, automatic PR reviews, a release for each fix or feature, and a protected `main`.

## Start a project

You need `gh` (signed in), .NET 10, and a token from `claude setup-token`. Use `--private` instead of `--public` if it isn't ready to be seen:

```bash
gh repo create davidsho/my-tool --template davidsho/project-template --public --clone --description "What it does"
```

```bash
cd my-tool && .template/setup.sh MyTool
```

`MyTool` is the name used in the code and on the page. The script asks for the token, commits the renamed project, pushes it to `main` and protects `main`. The template's own files are gone from the project after that.

Then say "write a spec" to Claude, which agrees `SPEC.md` and drafts the issues. The first issue only needs to add the project's own servers, such as a database. Redeliver has examples for NATS and PostgreSQL, including tests that run them in containers.

## What you get

| Part | What it does |
|---|---|
| `src/`, `ui/`, `tests/` | A page that shows the app's version, with an xUnit test, a Reqnroll scenario and UI tests |
| `verify.sh` | Builds, lints and tests all of it. Compiler and analyser warnings are errors |
| `Dockerfile`, `compose.yaml` | One container that serves the UI and the API |
| `.github/workflows/verify.yml` | Runs `verify.sh`, and checks the container, on every PR and on `main` |
| `.github/workflows/pr-review.yml` | Reviews each PR with the `ds` plugin. Its first lines explain `/review`, `/review override` and the `re-review` label |
| `.github/workflows/pr-title.yml` | Checks that each PR's title can set a version, such as `feat: add dark mode` |
| `.github/workflows/release.yml`, `.github/release/` | Runs Verify on `main`. If the merged title calls for a version, also publishes it as an image and a GitHub release |
| `LICENSE` | Apache 2.0 |

GitHub doesn't copy settings from a template, so `setup.sh` makes them:

- **`main` is protected.** Changes need a PR with every review thread resolved, and passing `verify`, `container image and compose stack`, `PR review` and `PR title` checks. Nobody can bypass this, including you.
- **Squash is the only way to merge**, and the squashed commit takes the PR's title. The title sets the version, and the other ways would put commits on `main` whose titles nothing has checked.
- **Actions** can only read by default, and can't approve PRs.
- **The `re-review` label.**
- **Two secrets:** `CLAUDE_CODE_OAUTH_TOKEN`, and `DS_SKILLS_DEPLOY_KEY`. The second is a new read-only key for `davidsho/claude-skills`, which the review needs because that repo is private.

## Releases

The first `feat:` or `fix:` PR that is merged publishes 0.1.0 to `ghcr.io/<owner>/<repo>`, for amd64 and arm64. The commit from `setup.sh` publishes nothing. The project's README explains the titles and versions.

- **Make the package public by hand** after the first release, if others should be able to pull it. It starts private, even in a public repo. Open the package from the repo's page, then **Package settings** > **Change visibility**. This can't be undone.
- **Private repos** work the same way, but use up the account's Actions minutes, including those for arm64.
- **When the project gets its own servers**, make `.github/release/project/check-image.sh` check that the app reaches them, and say in `upgrading.md` what to do before an upgrade, such as back up the database.

### Turn releases off

Delete `.github/workflows/release.yml`. In `verify.yml`, replace `workflow_call:` and its comment with this, because the release workflow is what runs Verify on `main`:

```yaml
  push:
    branches: [main]
```

You can keep the title check. To remove it too, first remove `PR title` from the required checks in the "Protect main" ruleset, or no PR can merge.

### Add releases to an existing project

1. Copy `.github/release/` and `.github/workflows/pr-title.yml`, and copy `.template/release.yml` to `.github/workflows/release.yml`.
2. In `verify.yml`, replace the `push` trigger with `workflow_call:`, and make the container job run `.github/release/project/check-image.sh`.
3. Change `check-image.sh` and `upgrading.md` to suit the project. The script names the `app` service in `compose.yaml`.
4. Copy the `Version` line from `Directory.Build.props`, the `--platform`, `VERSION` and `UseAppHost` parts of the `Dockerfile`, and the "Release rules" step from `verify.sh`. `/api/version` must return the version.
5. Copy "PR titles and releases" from `.template/README.md`.
6. Before merging that PR, make squash the only way to merge:

   ```bash
   gh api --method PATCH repos/<owner>/<repo> -F allow_squash_merge=true -F allow_merge_commit=false -F allow_rebase_merge=false -f squash_merge_commit_title=PR_TITLE -f squash_merge_commit_message=COMMIT_MESSAGES
   ```

7. Once the title check has run on that PR, add `PR title` to the required checks in the ruleset.

The next version follows the highest `v1.2.3` tag, or is 0.1.0 if there is none.

## Use another stack

Run `setup.sh` first, then replace these on the project's first branch: `src/`, `ui/`, `tests/`, the .NET files in the root, `Dockerfile`, `compose.yaml`, the body of `verify.sh` except its release rules step, the setup steps in `verify.yml` and `.github/release/project/check-image.sh`. The `Dockerfile` must accept the version as the `VERSION` build argument, and build for amd64 and arm64. Keep the two job names in `verify.yml`, because the ruleset requires them. The review and the GitHub settings work with any language.

## Change the template

Existing projects don't get later changes, so copy anything they need by hand. The placeholders are `ProjectName`, and `OWNER/REPO` in `.template/README.md`. Projects don't get this README, `.template/` or `template.yml`. CI renames a copy of the template and runs its `verify.sh`.

The template never publishes anything, because its release workflow is in `.template/`, where GitHub doesn't run it. `rename.sh` moves it into place. `template.yml` runs Verify on `main` instead.

This repo has the same settings and secrets as a project. Its `main` also requires the `renamed project` check.
