# Scenarios

Reqnroll scenarios that run the real app. The feature files are the spec for what users see. Settings, credentials and other technical details are tested in plain xUnit tests, next to this folder.

| Folder | Holds |
|---|---|
| `Features/` | The `.feature` files |
| `Steps/` | Step definitions, one class per subject. A step makes one or two driver calls |
| `Drivers/` | How to act on and check each part of the system. `Require*` methods back a `Given`, `Assert*` methods back a `Then` |
| `Support/` | Starting and stopping the app, and the check for unused steps |

- **Each feature gets an app of its own**, so features run at the same time. Scenarios in one feature share it and run in order.
- A step definition that no feature uses fails the run. After renaming or deleting a feature file, delete `bin/`, because the old copy there still counts.

Run one feature by its tag, after building the UI once:

```bash
dotnet test --project tests/ProjectName.Tests.Integration --filter-trait "Category=Version"
```
