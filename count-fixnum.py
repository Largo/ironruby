#!/usr/bin/env python3
"""local helper (not committed): count mspec failure blocks mentioning Fixnum/Bignum"""
import sys, os, re, glob

total_ex = total_f = total_e = 0
blocks_fix = 0
blocks_all = 0
per_dir = {}
for path in sorted(glob.glob(os.path.join(sys.argv[1], '*.txt'))):
    txt = open(path, errors='replace').read()
    m = re.search(r'(\d+) files?, (\d+) examples?, \d+ expectations?, (\d+) failures?, (\d+) errors?', txt)
    if m:
        total_ex += int(m.group(2)); total_f += int(m.group(3)); total_e += int(m.group(4))
    # failure blocks start with "N)\n" at column 0
    parts = re.split(r'(?m)^(\d+)\)\n', txt)
    n = 0
    for i in range(1, len(parts), 2):
        body = parts[i+1]
        # cut at the next section marker
        blocks_all += 1
        if 'Fixnum' in body or 'Bignum' in body:
            blocks_fix += 1
            n += 1
    if n:
        per_dir[os.path.basename(path)[:-4]] = n
print("examples %d failures %d errors %d ; blocks parsed %d ; blocks mentioning Fixnum/Bignum %d"
      % (total_ex, total_f, total_e, blocks_all, blocks_fix))
for k, v in sorted(per_dir.items(), key=lambda kv: -kv[1]):
    print("  %-20s %d" % (k, v))
