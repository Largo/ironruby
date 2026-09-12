#!/usr/bin/env python3
"""Count mspec failure/error blocks that mention Fixnum or Bignum.

    python3 count-fixnum.py <sweep-outdir> [<other-sweep-outdir>]

A "block" is one numbered entry in mspec's default failure report.  Blocks whose
text contains Fixnum/Bignum are the ones a Fixnum/Bignum -> Integer unification
could plausibly fix; that count is the upper bound on the prize.
"""
import sys, os, re, glob

SUMMARY = re.compile(
    r'(\d+) files?, (\d+) examples?, \d+ expectations?, (\d+) failures?, (\d+) errors?')

# Blocks that name Fixnum/Bignum.  NOTE this is only half the story: a spec that
# does `x.should.instance_of?(Integer)` fails with "Expected 0.instance_of?
# Integer / to be truthy but was false" and never mentions Fixnum at all, so the
# second pattern below is what actually measures the unification prize.
NAMED = re.compile(r'Fixnum|Bignum')
IDENTITY = re.compile(r'instance_of\?\s+Integer\b|be_an_instance_of\(Integer\)')


def scan(d):
    tot = dict(files=0, ex=0, f=0, e=0)
    blocks_all = blocks_fix = blocks_id = 0
    per_dir = {}
    unfinished = []
    for path in sorted(glob.glob(os.path.join(d, '*.txt')) + glob.glob(os.path.join(d, '*.log'))):
        txt = open(path, errors='replace').read()
        m = SUMMARY.search(txt)
        if m:
            tot['files'] += int(m.group(1)); tot['ex'] += int(m.group(2))
            tot['f'] += int(m.group(3)); tot['e'] += int(m.group(4))
        else:
            unfinished.append(os.path.basename(path))
        parts = re.split(r'(?m)^(\d+)\)\n', txt)
        n = 0
        for i in range(1, len(parts), 2):
            body = parts[i + 1]
            blocks_all += 1
            hit = False
            if NAMED.search(body):
                blocks_fix += 1
                hit = True
            if IDENTITY.search(body):
                blocks_id += 1
                hit = True
            if hit:
                n += 1
        if n:
            per_dir[os.path.basename(path).rsplit('.', 1)[0]] = n
    return tot, blocks_all, blocks_fix, blocks_id, per_dir, unfinished


for d in sys.argv[1:]:
    tot, ba, bf, bi, per_dir, unf = scan(d)
    print('== %s' % d)
    print('   completed runs: %d files, %d examples, %d failures, %d errors'
          % (tot['files'], tot['ex'], tot['f'], tot['e']))
    print('   failure/error blocks parsed: %d' % ba)
    print('     mentioning Fixnum/Bignum:        %d (%.1f%%)'
          % (bf, 100.0 * bf / ba if ba else 0))
    print('     failing an instance_of?(Integer): %d (%.1f%%)'
          % (bi, 100.0 * bi / ba if ba else 0))
    if unf:
        print('   runs with no summary line (timed out / crashed): %d %s'
              % (len(unf), unf[:10]))
    for k, v in sorted(per_dir.items(), key=lambda kv: -kv[1]):
        print('     %-30s %d' % (k, v))
