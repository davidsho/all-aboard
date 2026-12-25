# AllAboard

<!-- What it does and who it's for, in one or two sentences. -->

**Status:** early development.

## Run it

<!-- This works for others once the first release is out and its package is public. -->

You need Docker, but not this repository:

```bash
docker run --rm --pull always --publish 127.0.0.1:8080:8080 ghcr.io/davidsho/all-aboard:latest
```

Then open <http://localhost:8080>. Only your own machine can reach it, because AllAboard has no sign-in.

`latest` is the newest version. To stay on one version, put its number there instead, such as `ghcr.io/davidsho/all-aboard:0.1.0`. A published version never changes. The [releases](https://github.com/davidsho/all-aboard/releases) say what changed in each.

**Versions that start with 0 may change in breaking ways.** From 1.0.0, a breaking change always raises the first number.

## Work on it

You need .NET 10 and Node 22 (22.22.3 or later). One command builds, lints and tests the server and the UI, and CI runs the same one:

```bash
./verify.sh
```

To run your own changes, this builds the container image from source and starts it:

```bash
docker compose up --build
```

CI does the same, and checks that the app answers with its version, which is 0.0.0 unless it is a release.

The server is in `src/`, the Angular UI in `ui/` and the tests in `tests/`. The server serves the built UI, so build the UI before running the server's tests on their own. [How the scenarios work](tests/AllAboard.Tests.Integration/Scenarios/README.md) explains the Reqnroll tests.

### PR titles and releases

A PR's title sets the version, so a check makes sure it follows [Conventional Commits](https://www.conventionalcommits.org/), such as `feat: add dark mode` or `fix(ui): show the whole name`. Merging the PR publishes the version it calls for. The first is always 0.1.0:

| Title | Version | After 0.2.3 | After 1.2.3 |
|---|---|---|---|
| `fix:` | Patch | 0.2.4 | 1.2.4 |
| `feat:` | Minor | 0.3.0 | 1.3.0 |
| Any type with `!`, such as `feat!:` or `chore(api)!:` | Major | 1.0.0 | 2.0.0 |
| `perf:`, `docs:`, `ci:`, `test:`, `chore:`, `refactor:`, `build:`, `style:`, `revert:` | None. It goes out with the next release | | |

- **A `BREAKING CHANGE: ...` line in a commit message** does the same as `!`, and the release notes show its text.
- **PRs are merged only by squashing**, because the squashed commit takes the PR's title, which sets the version.
- **If a release fails**, run its failed jobs again in GitHub Actions. That finishes the same version.

The rules and steps are in [.github/release](.github/release). Its `project` folder holds everything that only AllAboard needs.

## Licence

[Apache 2.0](LICENSE)
