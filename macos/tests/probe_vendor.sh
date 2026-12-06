#!/bin/bash
set -euo pipefail

name="$1"
url="$2"
bundle_id="$3"
publisher="$4"
scratch="$(mktemp -d "$RUNNER_TEMP/vendor-surface.XXXXXX")"
mount="$scratch/mount"
mkdir -p "$mount"
cleanup() {
  hdiutil detach "$mount" -quiet >/dev/null 2>&1 || true
}
trap cleanup EXIT

curl --fail --silent --show-error --location --retry 2 --max-time 150 "$url" -o "$scratch/vendor.dmg"
hdiutil attach -readonly -nobrowse -quiet -mountpoint "$mount" "$scratch/vendor.dmg"
candidates=("$mount"/*.app)
if [[ ! -d "${candidates[0]}" ]]; then
  echo "No app bundle found on the official disk image." >&2
  exit 1
fi
vendor="${candidates[0]}"
metadata="$vendor/Contents/Info.plist"
actual="$(/usr/libexec/PlistBuddy -c 'Print CFBundleIdentifier' "$metadata")"
[[ "$actual" == "$bundle_id" ]]
signature="$(codesign -dv --verbose=4 "$vendor" 2>&1)"
[[ "$signature" == *"Authority=Developer ID Application: $publisher"* ]]
codesign --verify --strict "$vendor"
app="$scratch/$(basename "$vendor")"
ditto "$vendor" "$app"
open -n -a "$app"
"$RUNNER_TEMP/probe-vendor" "$name" "$bundle_id"
