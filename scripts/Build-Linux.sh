#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")/.."
rid="${1:-linux-x64}"
case "$rid" in
    linux-x64) ;;
    *) echo "Usage: $0 [linux-x64]" >&2; exit 2 ;;
esac

revision=$(git rev-parse HEAD)
if [[ -n "$(git status --porcelain --untracked-files=normal)" ]]; then
    revision+="-dirty"
fi
version=$(dotnet msbuild VESPER.csproj -getProperty:Version -nologo)
manifest_version=$(sed -n 's/^[[:space:]]*"version": "\([0-9.]*\)",/\1/p' extension/manifest.json)
manifest_display=$(sed -n 's/^[[:space:]]*"version_name": "\([^"]*\)",/\1/p' extension/manifest.json)
if [[ -z "$manifest_version" || "$manifest_version" != "${version%%-*}" || "$manifest_display" != "$version" ]]; then
    echo "Desktop version '$version' and extension versions '$manifest_version'/'$manifest_display' disagree." >&2
    exit 1
fi
output="$PWD/release/vesper-$rid"
if [[ -e "$output" ]]; then
    echo "Move the existing $output directory before building again." >&2
    exit 1
fi

mkdir -p "$PWD/release"
stage=$(mktemp -d "$PWD/release/.linux-publish.XXXXXX")
trap 'rm -rf -- "$stage"' EXIT
build=(-c Release -r "$rid" -p:PublishAot=true -p:DebugType=None "-p:SourceRevisionId=$revision")
if [[ -n "${ObjCopyName:-}" ]]; then
    build+=("-p:ObjCopyName=$ObjCopyName")
fi
dotnet publish VESPER.csproj "${build[@]}" -o "$stage/app"
dotnet publish src/Vesper.NativeHost/Vesper.NativeHost.csproj "${build[@]}" -o "$stage/helper"
install -m 755 "$stage/helper/vesper-host" "$stage/app/vesper-host"
# Both names share the same Native AOT executable in the bundle.
ln "$stage/app/VESPER" "$stage/app/VESPER-Setup"
find "$stage/app" -maxdepth 1 -type f '(' -name '*.dbg' -o -name '*.pdb' -o -name '*.xml' ')' -delete
cp -R extension "$stage/app/extension"
cp LICENSE "$stage/app/extension/LICENSE"
install -m 644 Assets/VESPER-Illustrated-256.png "$stage/app/vesper.png"
install -m 644 scripts/vesper.desktop "$stage/app/vesper.desktop"
mv "$stage/app" "$output"
printf 'Published %s\n' "$output"
