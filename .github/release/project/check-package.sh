#!/usr/bin/env bash
# Checks that people can use a package from the README alone, before it is published.
#
#   check-package.sh <package.nupkg> <version>
#
# Installs the package into a new project outside this repo, as a user would, and compiles the README's C# against it.
# Every C# block in the README must be a complete file.
set -euo pipefail
package=$(realpath "$1")
version=$2
readme=$(realpath "$(dirname "$0")/../../../README.md")

project=$(mktemp -d)
trap 'rm -rf "$project"' EXIT
# A cache of its own, so that this can't use, or leave behind, another build of the same version.
export NUGET_PACKAGES="$project/packages"
cd "$project"

# The SDK and framework that this repo uses, even if the machine has newer ones.
cp "$(dirname "$readme")/global.json" .
dotnet new classlib --name Example --output . --framework net10.0
rm Class1.cs
# AllAboard comes only from the folder, so that this can't pass by using a published version.
cat > nuget.config << CONFIG
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="built" value="$(dirname "$package")" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
    <packageSource key="built"><package pattern="AllAboard" /></packageSource>
  </packageSourceMapping>
</configuration>
CONFIG
dotnet add package AllAboard --version "$version"

awk '/^```csharp$/ { file = "Example" ++count ".cs"; next } /^```$/ { file = "" } file { print > file }' "$readme"
if ! grep -q 'Property<byte\[\]>("RowVersion")' Example*.cs; then
  echo "::error::The README has no example with a concurrency token for SQL Server"
  exit 1
fi

echo "==> The README's example, for SQL Server"
dotnet build

echo "==> The README's example, for PostgreSQL"
# Its line is a comment in the example, because a project has only one of the two.
# macOS's sed needs the suffix after -i.
sed -i.bak -e '/Property<byte\[\]>("RowVersion")/d' -e 's|// \(modelBuilder.*Property<uint>("Version")\)|\1|' Example*.cs
if ! grep -q '^ *modelBuilder.*Property<uint>("Version")' Example*.cs; then
  echo "::error::The README has no example with a concurrency token for PostgreSQL"
  exit 1
fi
dotnet build
