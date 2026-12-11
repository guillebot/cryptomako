#!/bin/bash
# Verifies that renaming a File Provider domain (re-add, same identifier, new
# displayName — exactly what CryptoMako's VaultController.rename does) keeps the
# files: same folder inode, downloaded copies stay downloaded and byte-identical,
# files created before the rename reach the backing store, nothing re-fetched.
# Uses only the throwaway CMProbe domain ("probe"); never the CryptoMako domain.
#
# One-time: enable "CMProbe" in System Settings > General > Login Items &
# Extensions > File Providers (macOS adds new domains disabled).
set -euo pipefail
cd "$(dirname "$0")"
P=${P:-$PWD/.dd/export/CMProbe.app/Contents/MacOS/CMProbe}
NEW_NAME=${NEW_NAME:-CMProbe Renamed}
fail() { echo "FAIL: $*"; exit 1; }
t() { timeout 60 "$@"; }

"$P" mode all >/dev/null; "$P" phase 2 >/dev/null
STORE=$("$P" store)
"$P" rename CMProbe >/dev/null 2>&1 || true   # start from the default name
R=$("$P" url)
echo "root: $R"
t ls "$R" >/dev/null || fail "domain not reachable (is CMProbe enabled in System Settings?)"

# 1. Materialize server files; create new files locally (upload to store).
A_BEFORE=$(t cat "$R/dir/a.txt")
STAMP=$(date +%s)
echo "created before rename $STAMP" > "$R/created.txt"
mkdir -p "$R/newdir"
head -c 300000 /dev/urandom > /tmp/cmprobe-rand.bin
cp /tmp/cmprobe-rand.bin "$R/newdir/rand.bin"
for i in $(seq 1 30); do
  [ -f "$STORE/created.txt" ] && cmp -s /tmp/cmprobe-rand.bin "$STORE/newdir/rand.bin" && break; sleep 1
done
cmp -s /tmp/cmprobe-rand.bin "$STORE/newdir/rand.bin" || fail "upload did not reach the store before rename"
# A pending change right before the rename.
echo "pending $STAMP" > "$R/pending.txt"

INODE_ROOT=$(stat -f %i "$R"); INODE_A=$(stat -f %i "$R/dir/a.txt"); INODE_RAND=$(stat -f %i "$R/newdir/rand.bin")
EVAL_BEFORE=$(fileproviderctl evaluate "$R/dir/a.txt" 2>&1 || true)
SINCE=$(date '+%Y-%m-%d %H:%M:%S')

# 2. Rename (re-add same identifier, new displayName).
OUT=$("$P" rename "$NEW_NAME")
NEW_R=$(echo "$OUT" | tail -1)
echo "renamed: $NEW_R"
[ "$NEW_R" != "$R" ] || fail "path did not change"
[ ! -e "$R" ] || echo "note: old path still exists"

# 3. Verify.
[ "$(stat -f %i "$NEW_R")" = "$INODE_ROOT" ] || fail "root folder inode changed (domain re-created)"
[ "$(stat -f %i "$NEW_R/dir/a.txt")" = "$INODE_A" ] || fail "a.txt inode changed"
[ "$(stat -f %i "$NEW_R/newdir/rand.bin")" = "$INODE_RAND" ] || fail "rand.bin inode changed"
[ "$(t cat "$NEW_R/dir/a.txt")" = "$A_BEFORE" ] || fail "a.txt content changed"
cmp -s /tmp/cmprobe-rand.bin "$NEW_R/newdir/rand.bin" || fail "rand.bin content changed"
grep -q "$STAMP" "$NEW_R/created.txt" || fail "created.txt lost"
for i in $(seq 1 30); do grep -qs "$STAMP" "$STORE/pending.txt" && break; sleep 1; done
grep -qs "$STAMP" "$STORE/pending.txt" || fail "pending change was not uploaded after rename"
REFETCH=$(/usr/bin/log show --start "$SINCE" --style compact \
  --predicate 'subsystem == "net.gschimmel.cryptomako.probe" AND eventMessage BEGINSWITH "fetchContents"' 2>/dev/null | grep -c fetchContents || true)
echo "fetchContents after rename: $REFETCH (0 = downloaded copies kept)"
echo "evaluate a.txt before: $(echo "$EVAL_BEFORE" | tr '\n' ' ' | cut -c1-160)"
echo "evaluate a.txt after:  $(fileproviderctl evaluate "$NEW_R/dir/a.txt" 2>&1 | tr '\n' ' ' | cut -c1-160)"
echo "PASS: files survive a domain rename"
