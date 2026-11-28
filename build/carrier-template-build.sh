#!/bin/bash
set -euo pipefail

fail() {
  printf 'error: %s\n' "$*" >&2
  exit 1
}

[[ -n "${OUTPUT_DIRECTORY:-}" ]] || fail "OUTPUT_DIRECTORY is required"
[[ -n "${RUNNER_TEMP:-}" ]] || fail "RUNNER_TEMP is required"
[[ -n "${GITHUB_REPOSITORY:-}" ]] || fail "GITHUB_REPOSITORY is required"

WORK_DIR="$(mktemp -d "$RUNNER_TEMP/unfairplayed-template.XXXXXX")"
BUILD_DIR="$WORK_DIR/derived"
IPA_DIR="$WORK_DIR/ipa"
mkdir -p "$OUTPUT_DIRECTORY" "$IPA_DIR/Payload"

cleanup() {
  rm -rf "$WORK_DIR"
}
trap cleanup EXIT

APP_PATH="$BUILD_DIR/Build/Products/Debug-iphoneos/Unfairplayed.app"

xcodebuild \
  -project "$GITHUB_WORKSPACE/upstream/iOS/Unfairplayed.xcodeproj" \
  -scheme Unfairplayed \
  -configuration Debug \
  -destination 'generic/platform=iOS' \
  -derivedDataPath "$BUILD_DIR" \
  CODE_SIGNING_ALLOWED=NO \
  CODE_SIGNING_REQUIRED=NO \
  CODE_SIGN_IDENTITY= \
  build

[[ -d "$APP_PATH" ]] || fail "Xcode did not produce Unfairplayed.app"
ditto "$APP_PATH" "$IPA_DIR/Payload/Unfairplayed.app"
ditto -c -k --sequesterRsrc --keepParent "$IPA_DIR/Payload" "$OUTPUT_DIRECTORY/carrier-template-unsigned.ipa"
unzip -t "$OUTPUT_DIRECTORY/carrier-template-unsigned.ipa" >/dev/null

printf 'unsigned Carrier IPA ready: %s\n' "$OUTPUT_DIRECTORY/carrier-template-unsigned.ipa"
