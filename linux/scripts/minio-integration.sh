#!/usr/bin/env bash
# MinIO-over-TLS integration test for the Linux CLI.
#
# Opt-in: does nothing unless CRYPTOMAKO_IT=1. Starts a throwaway MinIO on
# 127.0.0.1 with a self-signed certificate, so it never talks to a real bucket.
#
#   CRYPTOMAKO_IT=1 MINIO_BIN=/path/to/minio linux/scripts/minio-integration.sh
#
# Env:
#   MINIO_BIN        minio server binary (default: minio on PATH)
#   CRYPTOMAKO_BIN   prebuilt CLI (default: go build from linux/)
#   IT_PORT          MinIO port on 127.0.0.1 (default 9100)
#   STRICT=1         fail on known bugs too (default: report them only)
#   KEEP=1           keep the temp dir for debugging
#
# The FUSE part is skipped when /dev/fuse or fusermount3 is missing.
set -uo pipefail

if [[ "${CRYPTOMAKO_IT:-}" != "1" ]]; then
  echo "minio-integration: skipped (set CRYPTOMAKO_IT=1 to run)"
  exit 0
fi

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
MINIO_BIN="${MINIO_BIN:-$(command -v minio || true)}"
PORT="${IT_PORT:-9100}"
EP="https://127.0.0.1:${PORT}"
BUCKET=cmit
AK=cmituser
SK=cmitsecret-not-real-123
PASS='integration test password'

[[ -x "$MINIO_BIN" ]] || { echo "minio-integration: MINIO_BIN not found"; exit 2; }
for tool in openssl curl; do
  command -v "$tool" >/dev/null || { echo "minio-integration: $tool not found"; exit 2; }
done

T="$(mktemp -d "${TMPDIR:-/tmp}/cm-it.XXXXXX")"
mkdir -p "$T/certs" "$T/data" "$T/home" "$T/xdg"
MINIO_PID=""
MOUNT_PID=""
cleanup() {
  if [[ -n "$MOUNT_PID" ]]; then kill -INT "$MOUNT_PID" 2>/dev/null; wait "$MOUNT_PID" 2>/dev/null; fi
  if [[ -n "$MINIO_PID" ]]; then kill "$MINIO_PID" 2>/dev/null; wait "$MINIO_PID" 2>/dev/null; fi
  if [[ "${KEEP:-}" == "1" ]]; then echo "kept $T"; else rm -rf "$T"; fi
}
trap cleanup EXIT

pass=0 fail=0 known=0
ok()   { echo "PASS  $*"; pass=$((pass + 1)); }
bad()  { echo "FAIL  $*"; fail=$((fail + 1)); }
bug()  { echo "KNOWN $*"; known=$((known + 1)); }
check() { local what="$1"; shift; if "$@" >>"$T/log" 2>&1; then ok "$what"; else bad "$what"; fi; }
refuses() { local what="$1"; shift; if "$@" >>"$T/log" 2>&1; then bad "$what (was accepted)"; else ok "$what"; fi; }

# --- MinIO with a self-signed cert -------------------------------------------
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 \
  -subj /CN=127.0.0.1 -addext subjectAltName=IP:127.0.0.1 \
  -keyout "$T/certs/private.key" -out "$T/certs/public.crt" >/dev/null 2>&1 \
  || { echo "minio-integration: openssl failed"; exit 2; }
MINIO_ROOT_USER="$AK" MINIO_ROOT_PASSWORD="$SK" "$MINIO_BIN" server "$T/data" \
  --address "127.0.0.1:${PORT}" --console-address "127.0.0.1:$((PORT + 1))" \
  --certs-dir "$T/certs" >"$T/minio.log" 2>&1 &
MINIO_PID=$!
for _ in $(seq 1 60); do
  curl -fsS --cacert "$T/certs/public.crt" "$EP/minio/health/live" >/dev/null 2>&1 && break
  sleep 0.5
done
curl -fsS --cacert "$T/certs/public.crt" --aws-sigv4 "aws:amz:us-east-1:s3" --user "$AK:$SK" \
  -X PUT "$EP/$BUCKET" >/dev/null || { echo "minio-integration: MinIO did not start"; tail "$T/minio.log"; exit 2; }

# --- CLI ------------------------------------------------------------------------
B="${CRYPTOMAKO_BIN:-}"
if [[ -z "$B" ]]; then
  (cd "$HERE" && go build -o "$T/cryptomako" .) || { echo "minio-integration: go build failed"; exit 2; }
  B="$T/cryptomako"
fi
# The go test step below reuses the caller's module and build caches.
GO_CACHES=(GOMODCACHE="$(go env GOMODCACHE)" GOCACHE="$(go env GOCACHE)")
export HOME="$T/home" XDG_CONFIG_HOME="$T/xdg" SSL_CERT_FILE="$T/certs/public.crt"
# The CLI unsets these after reading them, so set them before every call.
secrets() { export CRYPTOMAKO_SECRET_KEY="$SK" CRYPTOMAKO_PASSWORD="$PASS" CRYPTOMAKO_PASSWORD_CONFIRM="$PASS"; }

secrets; check "create vault over TLS" "$B" vaults create --name IT --endpoint "$EP" --bucket "$BUCKET" --prefix it/ --access-key "$AK" --region us-east-1
secrets; refuses "create refuses a location that already has a vault" "$B" vaults create --name IT2 --endpoint "$EP" --bucket "$BUCKET" --prefix it/ --access-key "$AK"
check "vaults list shows it" bash -c "'$B' vaults list | grep -q IT"
mode="$(stat -c %a "$XDG_CONFIG_HOME/cryptomako/vaults.json" 2>/dev/null)"
if [[ "$mode" == "600" ]]; then ok "vaults.json is 0600"; else bad "vaults.json mode is $mode"; fi
secrets; check "ls an empty vault" "$B" ls --vault IT
secrets; CRYPTOMAKO_PASSWORD=wrong refuses "wrong vault password is rejected" "$B" ls --vault IT
secrets; CRYPTOMAKO_SECRET_KEY=wrong refuses "wrong S3 secret is rejected" "$B" ls --vault IT
secrets; SSL_CERT_FILE=/nonexistent refuses "untrusted TLS certificate is rejected" "$B" ls --vault IT
"$B" vaults add --name H --endpoint "http://127.0.0.1:${PORT}" --bucket "$BUCKET" --access-key "$AK" >>"$T/log" 2>&1
secrets; refuses "a plain http endpoint is never connected to" "$B" ls --vault H
"$B" vaults remove H >>"$T/log" 2>&1

# --- FUSE -----------------------------------------------------------------------
if [[ ! -e /dev/fuse ]] || ! command -v fusermount3 >/dev/null; then
  echo "SKIP  FUSE checks (no /dev/fuse or fusermount3)"
else
  M="$HOME/CryptoMako/IT"
  mount_vault() {
    secrets
    "$B" mount --vault IT "$@" >>"$T/mount.log" 2>&1 &
    MOUNT_PID=$!
    for _ in $(seq 1 80); do grep -q " $M fuse" /proc/mounts && return 0; sleep 0.25; done
    return 1
  }
  unmount_vault() { kill -INT "$MOUNT_PID" 2>/dev/null; wait "$MOUNT_PID" 2>/dev/null; MOUNT_PID=""; }

  if mount_vault --rw; then
    ok "mount read-write"
    check "write a file" bash -c "echo 'IT-CLEARTEXT-MARKER' > '$M/report.txt'"
    check "mkdir" mkdir "$M/Projects"
    check "write a 300 KB file" bash -c "head -c 300000 /dev/urandom > '$M/Projects/big.bin'"
    LN="$(printf 'L%.0s' $(seq 1 200)).txt"
    check "long (shortened) name" bash -c "echo long > '$M/$LN'"
    check "rename a file" mv "$M/Projects/big.bin" "$M/Projects/big2.bin"
    check "rename a folder" mv "$M/Projects" "$M/Work"
    check "read back" grep -q IT-CLEARTEXT-MARKER "$M/report.txt"

    # Regressions for L1/L2/L11 (fixed in 1.2.7): these now fail the run.
    echo "XXXXX" > "$M/append.txt"; echo "YY" >> "$M/append.txt"
    if [[ "$(cat "$M/append.txt")" == $'XXXXX\nYY' ]]; then ok "append (L1)"; else bad "L1 '>>' overwrites the start of the file"; fi
    echo old > "$M/save.txt"; echo new > "$M/.save.txt.swp"
    if mv -f "$M/.save.txt.swp" "$M/save.txt" 2>/dev/null && [[ "$(cat "$M/save.txt")" == new ]]; then
      ok "rename over an existing file (L2)"
    else
      bad "L2 rename over an existing file fails"
    fi
    mkdir "$M/full" && echo keep > "$M/full/keep.txt"
    if rmdir "$M/full" 2>/dev/null; then bad "L11 rmdir on a non-empty folder deletes its contents"; else ok "rmdir refuses a non-empty folder (L11)"; fi
    unmount_vault
    ok "lock (SIGINT)"

    if grep -rlaqE 'IT-CLEARTEXT-MARKER|report\.txt|Projects|big2' "$T/data/$BUCKET"; then
      bad "cleartext found in the bucket"
    else
      ok "no cleartext names or contents in the bucket"
    fi

    if mount_vault; then
      ok "remount read-only"
      check "data survives a remount" grep -q IT-CLEARTEXT-MARKER "$M/report.txt"
      check "renamed folder survives" test -f "$M/Work/big2.bin"
      refuses "read-only mount rejects writes" bash -c "echo x > '$M/ro.txt'"
      unmount_vault
    else
      bad "remount read-only"
    fi
  else
    bad "mount read-write"; tail "$T/mount.log"
  fi
fi

# --- conditional uploads (ETag conflicts) and server-side copy on real MinIO --
check "If-Match / If-None-Match conflicts and server-side copy (go test)" \
  env "${GO_CACHES[@]}" CRYPTOMAKO_IT_ENDPOINT="$EP" CRYPTOMAKO_IT_BUCKET="$BUCKET" CRYPTOMAKO_IT_AK="$AK" CRYPTOMAKO_IT_SK="$SK" \
  bash -c "cd '$HERE' && go test ./internal/vault -run TestMinIOConditionalAndCopy -count=1 -v"

echo
echo "minio-integration: $pass passed, $fail failed, $known known bugs"
if (( fail > 0 )); then echo "log: $T/log (KEEP=1 keeps it)"; exit 1; fi
if (( known > 0 )) && [[ "${STRICT:-}" == "1" ]]; then exit 1; fi
exit 0
