---
name: perf-ab
description: Tell whether one IronRuby build is faster than another on small shapes (a core method call, a kind of method entry, a guard) where the difference is 10-30% and the machine is shared - alternating runs, pinned to idle CPUs, on-CPU time, a checksum per shape, and a spread that says when a difference is only noise; and, for the first look and for a machine that is busy with a sweep or a build, instructions per call (`ab.rb -i`), which are steady to parts in a thousand where time is not. Use whenever a perf change needs a before/after number, when a benchmark line "looks slower" or "looks faster" and you are about to believe it, when asked "is this actually faster than master?", and from /perf-core and /perf-frame for their measurements. Not for the AWFY table or the ledger's numbers (/perf-measure) or for whether a change is safe (/perf-gate).
---

# Is it faster? A/B on small shapes

A change to how a method is entered moves a call by 50-100 ns out of 300. On this kind of
machine the same binary measures 10-15% apart from one process to the next, so a single
before/after pair proves nothing either way. `Util/perf/ab.rb` is the tool; this skill is how
to use it and how to read it.

Count instructions first (step 7, `ab.rb -i`): it takes two rounds, needs no quiet machine,
and says whether the change did anything to the shape at all. Time (steps 2 to 4) is for
the number that is reported, once, when the count has moved.

Arguments: the two trees and the shapes. In `/perf-step`, `/perf-core` and `/perf-frame`
the baseline is this checkout and the candidate `../wt-NAME`. For "is my branch faster
than master?" it is the other way round: this checkout is the candidate, and master is a
worktree you make for the purpose (`../wt-base`, below).

## 1. Two builds whose sources you know

Both Release, both built from a clean tree just now (`git status --short` prints nothing;
`set -o pipefail` if the build's output is piped). The binaries do not say which commit
they are. A Debug build is 1.8x slower and inlines nothing: never measure one.

A baseline other than this checkout is a worktree at the commit to compare with:

```sh
git worktree add --detach ../wt-base <commit>            # then build it like any tree
ln -s "$PWD/spec" ../wt-base/spec; ln -s "$PWD/mspec" ../wt-base/mspec   # only if specs will run there
```

Build the two one after the other, not at once, unless each has its own DLR copy
(`Util/perf/worktree.sh` makes one): trees sharing a DLR checkout share its `obj/`. Do not
run `dotnet build-server shutdown`: it ends other sessions' builds.

## 2. Run

```sh
ruby Util/perf/ab.rb -r 4 Util/bench/prelude-cost.rb cruby=ruby \
     "base=env IR_CONFIG=Release ./ir.sh" "new=env IR_CONFIG=Release ../wt-NAME/ir.sh" -- g_bg n_splat
```

- The shape files: `Util/bench/prelude-cost.rb` (a core method in C# against the same in
  Ruby, the parts of a Ruby iterator, openings, wrappers) and `Util/bench/core-small.rb`
  (67 core methods on four elements). `ruby FILE --list` prints a file's shape names.
  `Util/perf/micro.rb` (calls, ivars, yields, loops) is read too, but it times wall
  clock, prints no checksum and has no `N`: use it for a hint, not a decision.
- Name the shapes after `--`; the rows come in that order. A shape costs about 5 s per
  interpreter per round at the default count, so three shapes, three interpreters and
  four rounds are about three minutes. A whole file (67-96 shapes) is about 6-8 minutes
  per interpreter per round: for finding what moved that nobody expected, once, at the
  end, with `-r 2`.
- Rounds: `-r 1` is a survey (no spread is shown, because there is none to show), `-r 4`
  for a decision, `-r 6` for a shape whose cells overlap.
- CRuby first: it is the scale, and its checksum is the right answer.
- Put the candidate last and the build to compare it with just before it: the last
  column is last over the one before.

## 3. Read it

Master against the change that made `block_given?` and rest parameters cheaper, four
rounds (`-- g_bg n_splat e0`, 2026-11-15):

```
ns (spread %)             cruby           base            new  new/base
g_bg                   76.0 (4)     272.0 (14)     207.6 (15)  0.76
n_splat               133.6 (3)     259.2 (12)     182.2 (11)  0.70
e0                     56.7 (6)     171.3 (22)      169.9 (9)  0.99 overlap
```

- A cell is the least of its rounds; the number in brackets is how far the greatest was
  above it. The last column is the two least values' ratio, and `overlap` when some round
  of the slower build beat some round of the faster one.
- `g_bg`: the slowest round of `new` (207.6 x 1.15 = 239) was faster than the fastest of
  `base` (272): shown. `e0`, which the change does not touch, overlaps, as it should: it
  is the run's own noise, here up to 22% on one build. A row the change was meant to move
  that says `overlap` has **not** shown it, whatever its ratio. Run it alone with `-r 6`,
  and with the third arm (step 4).
- Some shapes are bimodal: a process lands on 300 ns or on 380, whichever build it is. It
  looks like a regression in every table it appears in. The test is the same: alone, six
  rounds, and see whether the two sets of numbers overlap.
- `VALUE DIFFERS` is a wrong answer. Stop measuring and find it.
- A shape that was not supposed to move and did, both ways, in the same table: that is the
  size of the noise in this run. Quote it next to the result.

## 4. The third arm

When the change has a switch (`IR_LIGHT_REST=0`, `-X:NoJIT`), run the candidate with the
switch off as one more interpreter:

```sh
ruby Util/perf/ab.rb -r 6 FILE "base=..." "off=env IR_LIGHT_REST=0 IR_CONFIG=Release ../wt-NAME/ir.sh" \
     "new=env IR_CONFIG=Release ../wt-NAME/ir.sh" -- shape
```

`off` and `new` are one binary, so code layout and everything else the change did not
intend are the same in both. `new` against `off` isolates the switched change. `off`
against `base` shows every other difference the candidate build has: noise, and anything
else the branch changed, intended or not. A regression that `off` shows too is not the
switched change's - but it is still the candidate's, and is reported as one until a rerun
shows it is noise.

## 5. A shape of your own

Add it to the file it belongs in, in the candidate's worktree, and commit it with the
change, so that the next run has it; the baseline checkout stays clean. A probe you will
not keep goes into a scratch file outside the repository, written the same way:

- a method on `H` that makes the call and returns something to sum, and a `t("name", N) {
  |n| i = 0; s = 0; while i < n; s += h.name; i += 1; end; s }` line. The sum is the
  checksum: make it depend on what the call returns.
- Write the methods out. A method defined with `eval` or `define_method` costs 100-240 ns
  more per call than the same `def`, which is more than what is being measured.
- Each timed section should take 100 ms or more: on-CPU time
  (`/proc/thread-self/schedstat`) has a grain of 4 ms, so a 50 ns shape needs a count of
  two million (`-n` sets it for every shape of the file; count x ns >= 100,000,000). A
  short count shows as cells that are multiples of `4 ms / count` (20 ns at 200,000).
- A pair is `x` and `rb_x` (C# and Ruby), or the same shape with and without the one thing
  in question (`g0` and `g_bg`): a difference between two lines of one process is steadier
  than either line.

## 6. Report

The rows, with CRuby's column, the rounds, and the noise seen in this run: "0.76 of master
on `g_bg`, four rounds, no overlap; `e0`, untouched, 0.99 with spreads up to 22%" - not
"24% faster". A result from `-i` is reported as instructions, not as a speed-up.

## 7. Instructions instead of time (`-i`)

```sh
ruby Util/perf/ab.rb -i Util/bench/core-small.rb \
     "base=env IR_CONFIG=Release ./ir.sh" "new=env IR_CONFIG=Release ../wt-NAME/ir.sh" -- each tap inject min_by flat_map
```

The shape files count the instructions of each timed section on the benchmark's own
thread (`Util/perf/instructions.rb`: the CPU's counter, through `perf_event_open`) and
`-i` shows the least section's instructions per call. A count does not depend on what
else is running. The same two builds in the same ten minutes, at a load of 3 to 4 on
eight CPUs (2026-11-18), by time with three rounds and by instructions with two:

```
ns (spread %)              base            new  new/base
each                 320.0 (65)     316.0 (70)  0.99 overlap
tap                  264.0 (55)    212.0 (219)  0.80 overlap
inject               632.0 (58)      616.0 (3)  0.97 overlap
min_by              1008.0 (73)    1172.0 (52)  1.16 overlap
flat_map            1491.8 (66)    1328.0 (82)  0.89 overlap

instr (spread %)           base            new  new/base
each               2989.3 (0.1)   2993.7 (0.0)  1.001
tap                2072.4 (0.2)   1915.1 (8.4)  0.924 overlap
inject             4698.6 (0.0)   4694.6 (0.1)  0.999 overlap
min_by             8333.1 (0.6)   8442.2 (0.1)  1.013
flat_map          11553.2 (0.2)  11404.5 (0.0)  0.987
```

- **When:** first, for every attempt, and whenever a sweep, a build or another session's
  measurement is running. It pins nothing (the idle CPUs are left to whoever is timing)
  and two rounds are its default.
- **What is noise:** one build against itself, two rounds, six shapes, gave 0.999 to
  1.008, and the 1.008 came without `overlap`. So a ratio within 2% of 1 is nothing until
  four rounds (`-r 4`) agree, and beyond that it is a difference in instructions.
- **Two states show plainly.** `tap` counts 1,915 or 2,072 in either build, whichever the
  process lands on (the row above: `base` got the higher one twice, `new` one of each). A
  cell whose spread is several percent, when its neighbours' are tenths, is such a shape:
  `overlap` marks it, and more rounds give both builds their lower state.
- **Keep the file's count.** The sections must be long enough for the code to reach its
  optimized state, as for time: at `-n 100000` `inject` counted 7,500 instead of 4,700 and
  one build differed from itself by 6%; at `-n 300000` the counts were still not the ones
  of a million.
- **It is not time.** A cache miss, a mispredicted branch or a longer dependency chain cost
  time and no instructions; an allocation saved shows only as the allocation's own
  instructions, not as the collections it would have caused elsewhere. Read it as a
  filter:
  - the shape the change was meant to move counts the same: the change took no work off
    that path. Stop, without timing it, if taking work off was the point (a scope not
    made, a helper not called, an argument not boxed). If what it was meant to save is
    not instructions - a cache miss, a mispredicted branch, a collection that happens
    elsewhere - the count cannot judge it either way: time it;
  - it counts fewer: time it (step 2, `-r 4`, the third arm) when the machine is quiet,
    and report that number;
  - a shape the change was not meant to move counts the same: it has not moved, and need
    not be timed. One that counts more is looked at as a slower line is (`/perf-gate`,
    step 4).
- CRuby's column is its checksum and nothing more: one engine's instructions are not
  another's. `VALUE DIFFERS` means what it means for time.
- It needs the counter: Linux on x86-64 or arm64, as root or with
  `kernel.perf_event_paranoid` at 2 or less, and not in most containers; `ab.rb` says so
  when the shape file printed no counts. `Util/perf/micro.rb` and the AWFY harness do not
  count.
- Where the counter cannot be opened, `Util/perf/callgrind/count.sh` counts under valgrind
  instead - and there the .NET JIT compiles most methods with MinOpts, no inlining (its
  header has the numbers; the cause is not known). Such a count still filters a change
  that takes work off a path whatever the optimizer does (a call, an allocation, a box not
  made), and it does not judge one whose gain is the optimizer's - a method made
  inlinable, a cast or a barrier the JIT folds: time that one, and read `DOTNET_JitDisasm`
  of a run outside valgrind. A callgrind profile of JIT-compiled code charges calls to
  helpers that a real run inlines.
