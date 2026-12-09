#!/bin/sh
# Copies the shared C# core (sdks/maui/src/Pushee.Core, the single source) into Runtime/Core of the
# Unity package, which cannot reference files outside itself, and regenerates the .meta files.
# SdkVersion.cs is per package (each reports its own sdk_version) and never copied or removed.
# Checked by Tests~/Pushee.Unity.Tests/CoreCopyInSyncTests.cs.
set -eu
here=$(cd "$(dirname "$0")" && pwd)
unity=$(dirname "$here")
source="$unity/../maui/src/Pushee.Core"
target="$unity/Runtime/Core"

[ -d "$source" ] || { echo "No $source" >&2; exit 1; }
mkdir -p "$target"
# Remove the old copy (sources and their .meta files), keep the folder's own .meta.
find "$target" -mindepth 1 \( -name '*.cs' -o -name '*.cs.meta' \) -not -name 'SdkVersion.cs*' -exec rm -f {} +
find "$target" -mindepth 1 -type d -empty -delete
(cd "$source" && find . -name '*.cs' -not -name SdkVersion.cs -not -path './obj/*' -not -path './bin/*') | while read -r file; do
  mkdir -p "$target/$(dirname "$file")"
  cp "$source/$file" "$target/$file"
done
node "$here/generate-meta.mjs"
echo "Runtime/Core synced from sdks/maui/src/Pushee.Core."
