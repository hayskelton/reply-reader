#!/bin/bash
set -euo pipefail

repo="$(cd "$(dirname "$0")/.." && pwd)"
output="${1:-$repo/dist/macos}"
version="${2:-0.1.0}"
mkdir -p "$output"
output="$(cd "$output" && pwd)"
app="$output/Reply Reader.app"
binary="$app/Contents/MacOS/ReplyReader"
if [[ -e "$app" ]]; then
  echo "Build into an empty output folder." >&2
  exit 1
fi

mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp "$repo/macos/Info.plist" "$app/Contents/Info.plist"
cp "$repo/.env.example" "$app/Contents/Resources/.env.example"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $version" "$app/Contents/Info.plist"
xcrun swiftc -swift-version 5 -O -target "$(uname -m)-apple-macos13.0" \
  "$repo/macos/ReplyLookup.swift" "$repo/macos/MacAccessibility.swift" \
  "$repo/macos/Speech.swift" "$repo/macos/MacChecks.swift" "$repo/macos/main.swift" \
  -o "$binary"
codesign --force --sign - "$app"
codesign --verify --strict "$app"
"$binary" --self-test
artifact="$output/ReplyReader-$version-macos-$(uname -m).zip"
package="$(mktemp -d)"
trap 'rm -r "$package"' EXIT
ditto "$app" "$package/Reply Reader.app"
cp "$repo/macos/README.md" "$package/README.md"
ditto -c -k --sequesterRsrc "$package" "$artifact"
mkdir -p "$package/extracted"
ditto -x -k "$artifact" "$package/extracted"
unpacked="$package/extracted/Reply Reader.app"
codesign --verify --strict "$unpacked"
test -f "$package/extracted/README.md"
"$unpacked/Contents/MacOS/ReplyReader" --self-test
echo "$artifact"
