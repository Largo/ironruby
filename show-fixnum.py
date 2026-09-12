#!/usr/bin/env python3
"""Print the mspec failure blocks that mention Fixnum/Bignum, one per line-ish.

    python3 show-fixnum.py <sweep-outdir>...
"""
import sys, os, re, glob

for d in sys.argv[1:]:
    for path in sorted(glob.glob(os.path.join(d, '*.txt')) + glob.glob(os.path.join(d, '*.log'))):
        txt = open(path, errors='replace').read()
        parts = re.split(r'(?m)^(\d+)\)\n', txt)
        for i in range(1, len(parts), 2):
            body = parts[i + 1]
            if 'Fixnum' in body or 'Bignum' in body:
                head = [l for l in body.strip().splitlines() if l.strip()][:3]
                print('--- %s' % os.path.basename(path))
                for l in head:
                    print('    %s' % l[:200])
