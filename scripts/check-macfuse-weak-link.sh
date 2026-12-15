#!/usr/bin/env bash
# Fails when a Mach-O binary hard-links macFUSE (LC_LOAD_DYLIB) or links it more than once per
# architecture. macFUSE is optional for CryptoMako: it may only appear as LC_LOAD_WEAK_DYLIB (or not
# at all) so the app launches on Macs without macFUSE (1.2.3 crashed at launch with
# "dyld: Library missing /Library/Frameworks/macFUSE.framework/Versions/A/macFUSE").
# Usage: scripts/check-macfuse-weak-link.sh <path/to/CryptoMako.app | binary>...
set -euo pipefail
[[ $# -ge 1 ]] || { echo "usage: $0 <app-or-binary>..." >&2; exit 2; }
status=0
checked=0
for target in "$@"; do
  bins=()
  if [[ -d "$target" ]]; then
    while IFS= read -r -d '' f; do
      if file -b "$f" | grep -q 'Mach-O'; then bins+=("$f"); fi
    done < <(find "$target" -type f -perm -u+x -print0)
  else
    bins=("$target")
  fi
  for bin in "${bins[@]}"; do
    checked=$((checked + 1))
    for arch in $(lipo -archs "$bin" 2>/dev/null || echo ""); do
      report="$(otool -arch "$arch" -l "$bin" | awk '
        /^ *cmd LC_/ { cmd=$2 }
        /^ *name / && $2 ~ /macFUSE/ { print cmd, $2 }')"
      [[ -z "$report" ]] && continue
      hard="$(grep -c '^LC_LOAD_DYLIB ' <<<"$report" || true)"
      total="$(wc -l <<<"$report" | tr -d ' ')"
      echo "$bin [$arch]:"; sed 's/^/  /' <<<"$report"
      if [[ "$hard" -gt 0 ]]; then
        echo "error: $bin [$arch] hard-links macFUSE ($hard LC_LOAD_DYLIB); it must be weak (-weak_framework macFUSE)" >&2; status=1
      fi
      if [[ "$total" -gt 1 ]]; then
        echo "error: $bin [$arch] links macFUSE $total times; link it once" >&2; status=1
      fi
    done
  done
done
[[ $checked -gt 0 ]] || { echo "error: no Mach-O binaries found in $*" >&2; exit 1; }
[[ $status -eq 0 ]] && echo "macFUSE link check passed: weak or absent in $checked binaries."
exit $status
