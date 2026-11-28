#!/bin/bash
set -euo pipefail

fail() {
  printf 'error: %s\n' "$*" >&2
  exit 1
}

[[ -n "${TASK_ID:-}" ]] || fail "task_id is missing"
[[ -n "${INPUT_RELEASE_TAG:-}" ]] || fail "release_tag is missing"
[[ -n "${INPUT_SHA256:-}" ]] || fail "input_sha256 is missing"
[[ -n "${carrier_bundle_id:-}" ]] || fail "carrier_bundle_id is missing"
[[ -n "${GH_TOKEN:-}" ]] || fail "GitHub token is missing"
[[ -n "${APPLE_TEAM_ID:-}" ]] || fail "APPLE_TEAM_ID secret is missing"
[[ -n "${APPLE_CERTIFICATE_BASE64:-}" ]] || fail "APPLE_CERTIFICATE_BASE64 secret is missing"
[[ -n "${APPLE_CERTIFICATE_PASSWORD:-}" ]] || fail "APPLE_CERTIFICATE_PASSWORD secret is missing"
[[ -n "${APPLE_PROFILE_BASE64:-}" ]] || fail "APPLE_PROFILE_BASE64 secret is missing"
[[ -n "${OUTPUT_DIRECTORY:-}" ]] || fail "OUTPUT_DIRECTORY is missing"
[[ -n "${GITHUB_REPOSITORY:-}" && -n "${RUNNER_TEMP:-}" && -n "${GITHUB_RUN_ID:-}" ]] ||
  fail "required GitHub Actions environment is missing"

[[ "$TASK_ID" =~ ^[0-9a-fA-F-]{36}$ ]] || fail "task_id must be a UUID"
[[ "$INPUT_RELEASE_TAG" == "task-$TASK_ID" ]] || fail "release_tag must be task-<task_id>"
[[ "$INPUT_SHA256" =~ ^[0-9a-fA-F]{64}$ ]] || fail "input_sha256 must be a SHA-256 hex digest"
[[ "$carrier_bundle_id" =~ ^[A-Za-z0-9-]+([.][A-Za-z0-9-]+)+$ ]] || fail "carrier_bundle_id is invalid"
[[ "$APPLE_TEAM_ID" =~ ^[A-Z0-9]{10}$ ]] || fail "APPLE_TEAM_ID must contain 10 uppercase letters/digits"

WORK_DIR="$(mktemp -d "$RUNNER_TEMP/unfairplayed-Carrier.XXXXXX")"
KEYCHAIN_PATH="$RUNNER_TEMP/unfairplayed-$TASK_ID.keychain-db"
KEYCHAIN_PASSWORD="$(openssl rand -hex 24)"
KEYCHAIN_CREATED=0

cleanup() {
  if [[ "$KEYCHAIN_CREATED" == "1" ]]; then
    security delete-keychain "$KEYCHAIN_PATH" >/dev/null 2>&1 || true
  fi
  rm -rf "$WORK_DIR"
}
trap cleanup EXIT

mkdir -p "$OUTPUT_DIRECTORY" "$WORK_DIR/input" "$WORK_DIR/keys"
available_kb="$(df -Pk "$RUNNER_TEMP" | awk 'NR == 2 {print $4}')"
[[ "$available_kb" =~ ^[0-9]+$ ]] || fail "unable to determine runner free space"
(( available_kb > 5 * 1024 * 1024 )) || fail "less than 5 GiB of runner disk space is available"

gh release download "$INPUT_RELEASE_TAG" \
  --repo "$GITHUB_REPOSITORY" \
  --pattern input.ipa \
  --dir "$WORK_DIR/input"
INPUT_IPA="$WORK_DIR/input/input.ipa"
[[ -s "$INPUT_IPA" ]] || fail "input.ipa is missing or empty"
actual_input_sha="$(shasum -a 256 "$INPUT_IPA" | awk '{print $1}')"
actual_input_sha_lower="$(printf '%s' "$actual_input_sha" | tr '[:upper:]' '[:lower:]')"
input_sha_lower="$(printf '%s' "$INPUT_SHA256" | tr '[:upper:]' '[:lower:]')"
[[ "$actual_input_sha_lower" == "$input_sha_lower" ]] || fail "input IPA SHA-256 does not match the dispatch input"

printf '%s' "$APPLE_CERTIFICATE_BASE64" | base64 -D > "$WORK_DIR/keys/developer.p12"
printf '%s' "$APPLE_PROFILE_BASE64" | base64 -D > "$WORK_DIR/keys/profile.mobileprovision"
[[ -s "$WORK_DIR/keys/developer.p12" ]] || fail "decoded signing certificate is empty"
[[ -s "$WORK_DIR/keys/profile.mobileprovision" ]] || fail "decoded provisioning profile is empty"

PROFILE_PLIST="$WORK_DIR/profile.plist"
security cms -D -i "$WORK_DIR/keys/profile.mobileprovision" > "$PROFILE_PLIST"
PROFILE_UUID="$(/usr/libexec/PlistBuddy -c 'Print :UUID' "$PROFILE_PLIST")"
PROFILE_TEAM="$(/usr/libexec/PlistBuddy -c 'Print :TeamIdentifier:0' "$PROFILE_PLIST")"
PROFILE_APP_PREFIX="$(/usr/libexec/PlistBuddy -c 'Print :ApplicationIdentifierPrefix:0' "$PROFILE_PLIST")"
PROFILE_APP_ID="$(/usr/libexec/PlistBuddy -c 'Print :Entitlements:application-identifier' "$PROFILE_PLIST")"
PROFILE_DEBUG="$(/usr/libexec/PlistBuddy -c 'Print :Entitlements:get-task-allow' "$PROFILE_PLIST" 2>/dev/null || true)"
PROFILE_EXPIRATION_EPOCH="$(python3 - "$PROFILE_PLIST" <<'PY'
import datetime
import plistlib
import sys

with open(sys.argv[1], "rb") as stream:
    expiration = plistlib.load(stream)["ExpirationDate"]
print(int(expiration.replace(tzinfo=datetime.timezone.utc).timestamp()))
PY
)"

[[ "$PROFILE_TEAM" == "$APPLE_TEAM_ID" ]] || fail "provisioning profile Team ID does not match APPLE_TEAM_ID"
[[ "$PROFILE_DEBUG" == "true" ]] || fail "provisioning profile must grant get-task-allow for this development Carrier"
[[ -n "$PROFILE_APP_PREFIX" ]] || fail "provisioning profile has no ApplicationIdentifierPrefix"
APP_IDENTIFIER_PREFIX="$PROFILE_APP_PREFIX."
if [[ "$PROFILE_APP_ID" == *"*" ]]; then
  prefix="${PROFILE_APP_ID%\*}"
  candidate_app_id="$APP_IDENTIFIER_PREFIX$carrier_bundle_id"
  [[ "${candidate_app_id:0:${#prefix}}" == "$prefix" ]] ||
    fail "carrier_bundle_id is outside the profile App ID wildcard"
else
  [[ "$PROFILE_APP_ID" == "$APP_IDENTIFIER_PREFIX$carrier_bundle_id" ]] || fail "carrier_bundle_id does not match the provisioning profile App ID"
fi
(( PROFILE_EXPIRATION_EPOCH > $(date '+%s') )) || fail "provisioning profile is expired"
/usr/libexec/PlistBuddy -c 'Print :ProvisionedDevices:0' "$PROFILE_PLIST" >/dev/null 2>&1 ||
  fail "provisioning profile contains no registered devices"

security create-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN_PATH"
KEYCHAIN_CREATED=1
security set-keychain-settings -lut 21600 "$KEYCHAIN_PATH"
security unlock-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN_PATH"
security list-keychains -d user -s "$KEYCHAIN_PATH"
security default-keychain -d user -s "$KEYCHAIN_PATH"
security import "$WORK_DIR/keys/developer.p12" \
  -k "$KEYCHAIN_PATH" \
  -P "$APPLE_CERTIFICATE_PASSWORD" \
  -T /usr/bin/codesign \
  -T /usr/bin/security \
  -T /usr/bin/xcodebuild
security set-key-partition-list \
  -S apple-tool:,apple: \
  -s -k "$KEYCHAIN_PASSWORD" \
  "$KEYCHAIN_PATH" >/dev/null

SIGNING_IDENTITY="$(security find-identity -v -p codesigning "$KEYCHAIN_PATH" |
  awk '/Apple Development/ {print $2; exit}')"
[[ "$SIGNING_IDENTITY" =~ ^[A-Fa-f0-9]{40}$ ]] || fail "no valid Apple Development signing identity was imported"

PROFILE_DIRECTORY="$HOME/Library/MobileDevice/Provisioning Profiles"
mkdir -p "$PROFILE_DIRECTORY"
cp "$WORK_DIR/keys/profile.mobileprovision" "$PROFILE_DIRECTORY/$PROFILE_UUID.mobileprovision"

UPSTREAM_ROOT="$GITHUB_WORKSPACE/upstream"
PROJECT_FILE="$UPSTREAM_ROOT/iOS/Unfairplayed.xcodeproj/project.pbxproj"
[[ -f "$PROJECT_FILE" ]] || fail "pinned upstream Xcode project is missing"
sed -E -i '' '/^[[:space:]]*DEVELOPMENT_TEAM = [[:alnum:]]{10};$/d' "$PROJECT_FILE"
bash "$UPSTREAM_ROOT/embed_ipa.sh" "$INPUT_IPA"

BUILD_DIRECTORY="$WORK_DIR/derived"
xcodebuild \
  -project "$UPSTREAM_ROOT/iOS/Unfairplayed.xcodeproj" \
  -scheme Unfairplayed \
  -configuration Debug \
  -destination 'generic/platform=iOS' \
  -derivedDataPath "$BUILD_DIRECTORY" \
  PRODUCT_BUNDLE_IDENTIFIER="$carrier_bundle_id" \
  DEVELOPMENT_TEAM="$APPLE_TEAM_ID" \
  CODE_SIGN_STYLE=Manual \
  CODE_SIGN_IDENTITY="$SIGNING_IDENTITY" \
  PROVISIONING_PROFILE_SPECIFIER="$PROFILE_UUID" \
  CODE_SIGNING_ALLOWED=YES \
  build

APP_PATH="$BUILD_DIRECTORY/Build/Products/Debug-iphoneos/Unfairplayed.app"
[[ -d "$APP_PATH" ]] || fail "Xcode did not produce Unfairplayed.app"
BUILT_BUNDLE_ID=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$APP_PATH/Info.plist")
[[ "$BUILT_BUNDLE_ID" == "$carrier_bundle_id" ]] || fail "built Carrier Bundle ID mismatch"
[[ -s "$APP_PATH/embedded.mobileprovision" ]] || fail "built Carrier is missing its embedded provisioning profile"
codesign --verify --strict --deep "$APP_PATH"

IPA_ROOT="$WORK_DIR/ipa"
mkdir -p "$IPA_ROOT/Payload"
ditto "$APP_PATH" "$IPA_ROOT/Payload/Unfairplayed.app"
ditto -c -k --sequesterRsrc --keepParent "$IPA_ROOT/Payload" "$OUTPUT_DIRECTORY/carrier.ipa"
unzip -t "$OUTPUT_DIRECTORY/carrier.ipa" >/dev/null
carrier_sha="$(shasum -a 256 "$OUTPUT_DIRECTORY/carrier.ipa" | awk '{print $1}')"

cat > "$OUTPUT_DIRECTORY/manifest.json" <<EOF
{
  "schemaVersion": 1,
  "taskId": "$TASK_ID",
  "inputSha256": "$actual_input_sha_lower",
  "carrierIpaSha256": "$carrier_sha",
  "CarrierBundleId": "$carrier_bundle_id",
  "teamId": "$APPLE_TEAM_ID",
  "profileUuid": "$PROFILE_UUID",
  "sourceRepository": "Lynnette177/Unfairplayed",
  "sourceCommit": "50c7cab500cfeff2dfee38ed51fba7efc17e7cf9",
  "workflowRunId": "$GITHUB_RUN_ID"
}
EOF

printf 'Carrier IPA ready: %s\n' "$carrier_sha"
