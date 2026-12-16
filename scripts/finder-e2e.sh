#!/usr/bin/env bash
# Opt-in end-to-end test of the macOS Finder (File Provider) integration.
#
#   CRYPTOMAKO_E2E=1 scripts/finder-e2e.sh
#
# Does nothing unless CRYPTOMAKO_E2E=1. Uses a throwaway vault and a separate
# File Provider domain, and removes both (plus the test bucket) at the end.
# Never touches real vaults or real domains.
#
# Endpoint (choose one):
#   CRYPTOMAKO_E2E_ENDPOINT=https://host:port   an S3 endpoint this Mac already trusts
#       CRYPTOMAKO_E2E_ACCESS_KEY / CRYPTOMAKO_E2E_SECRET_KEY for it
#   (unset)                                    start a throwaway local MinIO over TLS
#       on 127.0.0.1 port CRYPTOMAKO_E2E_PORT (default 9443), self-signed certificate.
#
# TLS prerequisite for the local MinIO: CryptoMako refuses plain HTTP and uses the
# system trust store, so the throwaway certificate must already be trusted by macOS.
# Trusting it is a manual step for the person running the test; this script never
# changes keychain trust. If the certificate is not trusted, the run stops with
# exit code 3 before touching File Provider.
#
# Driving File Provider needs a signed host that owns the extension. This script
# runs the XCTest target CryptoMakoFinderE2ETests, which skips unless CRYPTOMAKO_E2E=1.
set -uo pipefail

if [[ "${CRYPTOMAKO_E2E:-}" != "1" ]]; then
  echo "finder-e2e: skipped (set CRYPTOMAKO_E2E=1 to run)"
  exit 0
fi

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RUN_ID="$(date +%Y%m%d%H%M%S)-$$"
BUCKET="cryptomako-e2e-${RUN_ID}"
PORT="${CRYPTOMAKO_E2E_PORT:-9443}"
T="$(mktemp -d "${TMPDIR:-/tmp}/cm-finder-e2e.XXXXXX")"
MINIO_PID=""
STARTED_MINIO=0
ENDPOINT=""
AK=""
SK=""

cleanup() {
  rc=$?
  if [[ -f "$T/domain-id" ]]; then
    CRYPTOMAKO_E2E_CLEANUP_DOMAIN="$(cat "$T/domain-id")" \
      xcodebuild test -project "$ROOT/CryptoMako.xcodeproj" -scheme CryptoMakoFinderE2ETests \
        -destination 'platform=macOS' -derivedDataPath "$T/dd" \
        -only-testing:CryptoMakoFinderE2ETests/FinderE2ECleanupTests >"$T/cleanup.log" 2>&1 \
        || echo "finder-e2e: domain cleanup reported a problem (see $T/cleanup.log)"
  fi
  if [[ "$STARTED_MINIO" == "1" ]]; then
    [[ -n "$MINIO_PID" ]] && kill "$MINIO_PID" 2>/dev/null
    wait "$MINIO_PID" 2>/dev/null
  elif [[ -n "$ENDPOINT" ]]; then
    curl -fsS --aws-sigv4 "aws:amz:us-east-1:s3" --user "${AK}:${SK}" -X DELETE "${ENDPOINT}/${BUCKET}" >/dev/null 2>&1 || true
  fi
  if [[ "${KEEP:-}" == "1" ]]; then echo "finder-e2e: kept $T"; else rm -rf "$T"; fi
  exit $rc
}
trap cleanup EXIT

if [[ -n "${CRYPTOMAKO_E2E_ENDPOINT:-}" ]]; then
  ENDPOINT="$CRYPTOMAKO_E2E_ENDPOINT"
  AK="${CRYPTOMAKO_E2E_ACCESS_KEY:?CRYPTOMAKO_E2E_ACCESS_KEY required with CRYPTOMAKO_E2E_ENDPOINT}"
  SK="${CRYPTOMAKO_E2E_SECRET_KEY:?CRYPTOMAKO_E2E_SECRET_KEY required with CRYPTOMAKO_E2E_ENDPOINT}"
  case "$ENDPOINT" in https://*) ;; *) echo "finder-e2e: endpoint must be https"; exit 2 ;; esac
  curl -fsS --aws-sigv4 "aws:amz:us-east-1:s3" --user "${AK}:${SK}" -X PUT "${ENDPOINT}/${BUCKET}" >/dev/null \
    || { echo "finder-e2e: cannot create bucket on $ENDPOINT (untrusted certificate or bad credentials)"; exit 3; }
else
  MINIO_BIN="${MINIO_BIN:-$(command -v minio || true)}"
  [[ -x "$MINIO_BIN" ]] || { echo "finder-e2e: minio binary not found"; exit 2; }
  mkdir -p "$T/certs" "$T/data"
  openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 \
    -subj /CN=127.0.0.1 -addext subjectAltName=IP:127.0.0.1 \
    -keyout "$T/certs/private.key" -out "$T/certs/public.crt" >/dev/null 2>&1 \
    || { echo "finder-e2e: openssl failed"; exit 2; }
  AK="e2euser"; SK="e2e-secret-not-real"
  ENDPOINT="https://127.0.0.1:${PORT}"
  MINIO_ROOT_USER="$AK" MINIO_ROOT_PASSWORD="$SK" "$MINIO_BIN" server "$T/data" \
    --address "127.0.0.1:${PORT}" --console-address "127.0.0.1:$((PORT + 1))" \
    --certs-dir "$T/certs" >"$T/minio.log" 2>&1 &
  MINIO_PID=$!
  STARTED_MINIO=1
  for _ in $(seq 1 60); do
    curl -fsS --cacert "$T/certs/public.crt" "$ENDPOINT/minio/health/live" >/dev/null 2>&1 && break
    sleep 0.5
  done
  if ! curl -fsS --aws-sigv4 "aws:amz:us-east-1:s3" --user "${AK}:${SK}" -X PUT "${ENDPOINT}/${BUCKET}" >/dev/null 2>"$T/curl.err"; then
    echo "finder-e2e: the local MinIO certificate is not trusted by macOS."
    echo "finder-e2e: trust it manually first, or set CRYPTOMAKO_E2E_ENDPOINT to an already-trusted https endpoint. Nothing was changed."
    exit 3
  fi
fi

export CRYPTOMAKO_E2E=1
export CRYPTOMAKO_E2E_ENDPOINT="$ENDPOINT" CRYPTOMAKO_E2E_BUCKET="$BUCKET"
export CRYPTOMAKO_E2E_ACCESS_KEY="$AK" CRYPTOMAKO_E2E_SECRET_KEY="$SK"
export CRYPTOMAKO_E2E_RUN_ID="$RUN_ID" CRYPTOMAKO_E2E_STATE_DIR="$T"

cd "$ROOT"
xcodegen generate >/dev/null || { echo "finder-e2e: xcodegen failed"; exit 2; }
xcodebuild test -project CryptoMako.xcodeproj -scheme CryptoMakoFinderE2ETests \
  -destination 'platform=macOS' -derivedDataPath "$T/dd" -allowProvisioningUpdates 2>&1 | tee "$T/xcodebuild.log"
exit "${PIPESTATUS[0]}"
