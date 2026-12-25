# AllAboard

A small .NET library for one job: a process waits for a known list of participants to finish work on one entity, then moves on exactly once. For example, an order ships once the warehouse has picked it and payments has charged for it, even if both report back at the same moment.

**Status:** not released yet. A process can run from start to finish, but the library doesn't yet ignore duplicate or stale completions, or refuse misuse, so don't use it. [SPEC.md](SPEC.md) describes what it will do, its limits, and when to use MassTransit or Wolverine instead.

## Work on it

You need .NET 10, Node 22 and Docker. One command builds, lints and tests everything, and CI runs the same one:

```bash
./verify.sh
```

The tests start SQL Server 2022 and PostgreSQL 16 in containers and remove them afterwards, so Docker must be running. The first run downloads both images. Node only runs the tests of the release rules.

The library is in `src/` and its tests are in `tests/`. The library must not reference a database provider. Only the tests do.

### PR titles

A PR's title must follow [Conventional Commits](https://www.conventionalcommits.org/), such as `feat: start a process` or `fix: ignore a late completion`, and a check makes sure of it. PRs are merged only by squashing, because the squashed commit takes the PR's title.

Merging publishes nothing yet. Once releases are on, the titles will set the version, by the rules in [.github/release](.github/release).

## Licence

[Apache 2.0](LICENSE)
