#!/usr/bin/env bash
# CryptoMako release packaging: archive → Developer ID export → notarize app → staple app →
# final zip/dmg from the stapled app → notarize + staple dmg → stapler validate everything
#
# Prerequisites (do these once before running):
#   1. Install Developer ID Application cert from Apple portal (CSR:
#      release/CryptoMako_DeveloperID.certSigningRequest). Import the .cer and
#      the Developer ID private key into the login keychain. Keep the private
#      key out of this repository (for example ~/Library/Application Support/CryptoMako/signing).
#   2. App Store Connect API key for notarization (preferred). Either:
#        export APP_STORE_CONNECT_API_KEY_ID=...
#        export APP_STORE_CONNECT_ISSUER_ID=...
#        export APP_STORE_CONNECT_API_KEY_PATH=~/.appstoreconnect/private_keys/AuthKey_….p8
#      or put the same vars in release/notary.env (gitignored), or leave PATH/ID
#      unset and keep AuthKey_*.p8 under ~/.appstoreconnect/private_keys/ with
#      APP_STORE_CONNECT_ISSUER_ID (or release/notary.env) set.
#      Keychain profile CryptoMakoNotary is a last resort (often stale).
#   3. macFUSE.framework present at /Library/Frameworks (weak-linked, not embedded; optional at runtime).
#   4. Xcode-managed Mac Team Direct profiles for
#      net.gschimmel.cryptomako and net.gschimmel.cryptomako.FileProvider
#      (created automatically when the app IDs exist on the team).
#
# Usage:
#   ./scripts/make-release.sh              # full pipeline
#   ./scripts/make-release.sh --skip-notarize   # build+zip+dmg only (no Apple upload)
#   DEVELOPER_ID_NAME='Developer ID Application: …' ./scripts/make-release.sh
#
# Outputs (under release/dist/):
#   CryptoMako-<version>.app (copy), .zip, .dmg, and notarization log.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"

TEAM_ID="${DEVELOPMENT_TEAM:-H4K6YW7MQM}"
BUNDLE_ID="net.gschimmel.cryptomako"
DEVELOPER_ID_NAME="${DEVELOPER_ID_NAME:-}"
NOTARY_PROFILE="${NOTARY_PROFILE:-CryptoMakoNotary}"
SKIP_NOTARIZE=0
CONFIGURATION="Release"

# Optional local overrides (gitignored). Does not print values.
if [[ -f "$ROOT/release/notary.env" ]]; then
  # shellcheck disable=SC1091
  set -a
  # shellcheck source=/dev/null
  source "$ROOT/release/notary.env"
  set +a
fi

# Auto-pick the only AuthKey_*.p8 if PATH/ID unset.
if [[ -z "${APP_STORE_CONNECT_API_KEY_PATH:-}" || -z "${APP_STORE_CONNECT_API_KEY_ID:-}" ]]; then
  shopt -s nullglob
  _asc_keys=( "$HOME/.appstoreconnect/private_keys/AuthKey_"*.p8 )
  shopt -u nullglob
  if [[ ${#_asc_keys[@]} -eq 1 ]]; then
    APP_STORE_CONNECT_API_KEY_PATH="${APP_STORE_CONNECT_API_KEY_PATH:-${_asc_keys[0]}}"
    _base="$(basename "${_asc_keys[0]}" .p8)"
    APP_STORE_CONNECT_API_KEY_ID="${APP_STORE_CONNECT_API_KEY_ID:-${_base#AuthKey_}}"
  fi
  unset _asc_keys _base
fi

for arg in "$@"; do
  case "$arg" in
    --skip-notarize) SKIP_NOTARIZE=1 ;;
    -h|--help)
      sed -n '2,30p' "$0"
      exit 0
      ;;
    *)
      echo "Unknown arg: $arg" >&2
      exit 2
      ;;
  esac
done

die() { echo "error: $*" >&2; exit 1; }

if [[ -z "$DEVELOPER_ID_NAME" ]]; then
  DEVELOPER_ID_NAME="$(
    security find-identity -v -p codesigning 2>/dev/null \
      | sed -n 's/.*"\(Developer ID Application: .*\)"/\1/p' \
      | head -1
  )"
fi
[[ -n "$DEVELOPER_ID_NAME" ]] || die \
  "No Developer ID Application identity found. Install the cert from Apple, then re-run, or set:
  DEVELOPER_ID_NAME='Developer ID Application: YOUR NAME (H4K6YW7MQM)'"

command -v xcodegen >/dev/null || die "xcodegen not found (brew install xcodegen)"
command -v xcodebuild >/dev/null || die "xcodebuild not found"

VERSION="$(sed -n 's/.*MARKETING_VERSION: *"\([^"]*\)".*/\1/p' project.yml | head -1)"
BUILD="$(sed -n 's/.*CURRENT_PROJECT_VERSION: *"\([^"]*\)".*/\1/p' project.yml | head -1)"
[[ -n "$VERSION" && -n "$BUILD" ]] || die "could not parse MARKETING_VERSION / CURRENT_PROJECT_VERSION from project.yml"

DIST="$ROOT/release/dist"
STAGE="$DIST/CryptoMako-${VERSION}"
ZIP="$DIST/CryptoMako-${VERSION}.zip"
DMG="$DIST/CryptoMako-${VERSION}.dmg"
ARCHIVE="$DIST/CryptoMako.xcarchive"
EXPORT_DIR="$DIST/export"
EXPORT_PLIST="$DIST/ExportOptions.plist"
NOTARY_LOG="$DIST/CryptoMako-${VERSION}-notarization.json"
DMG_NOTARY_LOG="$DIST/CryptoMako-${VERSION}-dmg-notarization.json"
# Upload-only zip for the app notarization; never published.
UPLOAD_ZIP="$DIST/CryptoMako-${VERSION}-notary-upload.zip"
mkdir -p "$DIST"
rm -rf "$STAGE" "$ZIP" "$DMG" "$UPLOAD_ZIP" "$ARCHIVE" "$EXPORT_DIR" "$NOTARY_LOG" "$DMG_NOTARY_LOG"
mkdir -p "$STAGE"

echo "==> Regenerating Xcode project"
xcodegen generate

cat > "$EXPORT_PLIST" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>method</key>
	<string>developer-id</string>
	<key>teamID</key>
	<string>${TEAM_ID}</string>
	<key>signingStyle</key>
	<string>automatic</string>
</dict>
</plist>
EOF

echo "==> Archiving ${CONFIGURATION} (Automatic → Developer ID export: ${DEVELOPER_ID_NAME})"
# Archive with Automatic (Apple Development). Xcode-managed Mac Team Direct
# profiles cannot be used with CODE_SIGN_STYLE=Manual. Export re-signs Developer ID.
xcodebuild archive \
  -project CryptoMako.xcodeproj \
  -scheme CryptoMako \
  -configuration "$CONFIGURATION" \
  -archivePath "$ARCHIVE" \
  -derivedDataPath "$DIST/DerivedData" \
  -destination 'generic/platform=macOS' \
  DEVELOPMENT_TEAM="$TEAM_ID" \
  OTHER_CODE_SIGN_FLAGS="--timestamp" \
  ENABLE_HARDENED_RUNTIME=YES

echo "==> Exporting Developer ID app"
xcodebuild -exportArchive \
  -archivePath "$ARCHIVE" \
  -exportPath "$EXPORT_DIR" \
  -exportOptionsPlist "$EXPORT_PLIST" \
  -allowProvisioningUpdates

APP_SRC="$EXPORT_DIR/CryptoMako.app"
[[ -d "$APP_SRC" ]] || die "export product missing: $APP_SRC"

echo "==> Staging app → $STAGE/CryptoMako.app"
ditto "$APP_SRC" "$STAGE/CryptoMako.app"

echo "==> Checking macFUSE is weak-linked (app must launch without macFUSE)"
"$ROOT/scripts/check-macfuse-weak-link.sh" "$STAGE/CryptoMako.app"

echo "==> Verifying signature"
codesign --verify --deep --strict --verbose=2 "$STAGE/CryptoMako.app"
spctl --assess --type execute -vv "$STAGE/CryptoMako.app" 2>&1 || true

make_zip() {
  rm -f "$ZIP"
  ditto -c -k --keepParent "$STAGE/CryptoMako.app" "$ZIP"
}

make_dmg() {
  rm -f "$DMG"
  hdiutil create \
    -volname "CryptoMako ${VERSION}" \
    -srcfolder "$STAGE" \
    -ov -format UDZO \
    "$DMG"
}

# The app inside the published zip must carry the stapled ticket: check it from a fresh extract.
validate_zip_app() {
  local tmp
  tmp="$(mktemp -d)"
  ditto -x -k "$ZIP" "$tmp"
  xcrun stapler validate "$tmp/CryptoMako.app" || { rm -rf "$tmp"; die "app inside $ZIP has no valid stapled ticket"; }
  rm -rf "$tmp"
}

notary_submit() {
  local artifact="$1"
  local out_log="$2"
  if [[ -n "${APP_STORE_CONNECT_API_KEY_PATH:-}" && -n "${APP_STORE_CONNECT_API_KEY_ID:-}" ]]; then
    local issuer="${APP_STORE_CONNECT_ISSUER_ID:-}"
    if [[ -z "$issuer" && -n "${ASC_JWT:-}" ]]; then
      issuer="$(python3 - <<'PY'
import os, base64, json
jwt = os.environ["ASC_JWT"]
p = jwt.split(".")[1]
p += "=" * (-len(p) % 4)
print(json.loads(base64.urlsafe_b64decode(p))["iss"])
PY
)"
    fi
    [[ -n "$issuer" ]] || die "Set APP_STORE_CONNECT_ISSUER_ID (or ASC_JWT) for API-key notarization"
    xcrun notarytool submit "$artifact" \
      --key "$APP_STORE_CONNECT_API_KEY_PATH" \
      --key-id "$APP_STORE_CONNECT_API_KEY_ID" \
      --issuer "$issuer" \
      --wait \
      --output-format json | tee "$out_log"
  else
    xcrun notarytool submit "$artifact" \
      --keychain-profile "$NOTARY_PROFILE" \
      --wait \
      --output-format json | tee "$out_log"
  fi
  python3 - "$out_log" <<'PY'
import json, sys
status = json.load(open(sys.argv[1]))["status"]
if status != "Accepted":
    raise SystemExit(f"notarization status={status}")
print(f"notarization Accepted ({sys.argv[1]})")
PY
}

if [[ "$SKIP_NOTARIZE" -eq 1 ]]; then
  echo "==> Skipping notarization (--skip-notarize): zip + dmg are NOT stapled"
  echo "==> Zipping → $ZIP"
  make_zip
  echo "==> Creating DMG → $DMG"
  make_dmg
else
  # 1) Notarize the app (uploaded as a throwaway zip), 2) staple the app,
  # 3) build the final zip and dmg from the stapled app, 4) notarize + staple the dmg.
  echo "==> Zipping app for notarization upload → $UPLOAD_ZIP"
  rm -f "$UPLOAD_ZIP"
  ditto -c -k --keepParent "$STAGE/CryptoMako.app" "$UPLOAD_ZIP"
  echo "==> Submitting app to Apple notary service"
  notary_submit "$UPLOAD_ZIP" "$NOTARY_LOG"
  rm -f "$UPLOAD_ZIP"

  echo "==> Stapling ticket to app"
  xcrun stapler staple "$STAGE/CryptoMako.app"
  xcrun stapler validate "$STAGE/CryptoMako.app"

  echo "==> Zipping stapled app → $ZIP"
  make_zip
  echo "==> Validating stapled ticket on the app inside $ZIP"
  validate_zip_app

  echo "==> Creating DMG from stapled app → $DMG, notarizing + stapling DMG"
  make_dmg
  notary_submit "$DMG" "$DMG_NOTARY_LOG"
  xcrun stapler staple "$DMG"
  xcrun stapler validate "$DMG"

  echo "==> Post-staple Gatekeeper check"
  spctl --assess --type execute -vv "$STAGE/CryptoMako.app"
fi

echo
echo "Release artifacts ready:"
echo "  app:  $STAGE/CryptoMako.app"
echo "  zip:  $ZIP"
echo "  dmg:  $DMG"
[[ -f "$NOTARY_LOG" ]] && echo "  log:  $NOTARY_LOG"
[[ -f "$DMG_NOTARY_LOG" ]] && echo "  dmg log: $DMG_NOTARY_LOG"
echo "  version: ${VERSION} (${BUILD})  team: ${TEAM_ID}  bundle: ${BUNDLE_ID}"
echo "  Next: set version and sha256 in guillebot/homebrew-cryptomako Casks/cryptomako.rb and push that tap."
