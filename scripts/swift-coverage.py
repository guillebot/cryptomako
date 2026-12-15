#!/usr/bin/env python3
"""Per-target line coverage from `swift test --enable-code-coverage`.

Usage: python3 scripts/swift-coverage.py "$(swift test --show-codecov-path)"
"""

import collections
import json
import sys

d=json.load(open(sys.argv[1]))
agg=collections.defaultdict(lambda:[0,0])
for f in d['data'][0]['files']:
    n=f['filename']
    if '/Sources/' not in n or '/.build/' in n: continue
    t=n.split('/Sources/')[1].split('/')[0]
    s=f['summary']['lines']
    agg[t][0]+=s['covered']; agg[t][1]+=s['count']
    agg['TOTAL'][0]+=s['covered']; agg['TOTAL'][1]+=s['count']
for t,(c,n) in sorted(agg.items()):
    print(f"{t:28s} {100*c/n:5.1f}%  ({c}/{n} lines)")
