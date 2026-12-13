#!/bin/bash
# Instructions per call where the CPU's counter cannot be opened (Util/perf/instructions.rb needs perf_event_open,
# which most containers and VMs refuse): runs TREE/ir.sh under callgrind, instrumenting only the shape files' timed
# sections, and counting only the main thread. A drop-in for ab.rb -i's commands:
#
#   ruby Util/perf/ab.rb -i -r 1 -n 20000 Util/bench/regex-shapes.rb \
#        "off=env IR_LIGHT_X=0 Util/perf/callgrind/count.sh ." "on=Util/perf/callgrind/count.sh ." -- gsub size
#
# What it measures is not what instructions.rb measures: .NET's tiered compilation is off (DOTNET_TieredCompilation=0,
# no PGO), because under valgrind tier-up depends on how slowly everything runs; the GC is not concurrent, so that a
# collection is counted on the thread that caused it. Counts are steady to 0.01% from section to section and from
# process to process, but they are larger than instructions.rb's and differ from them shape by shape. Compare arms of
# this tool with each other only.
#
# MOST OF THE CODE IT COUNTS IS NOT OPTIMIZED. Under valgrind the .NET JIT compiles most methods with MinOpts - no
# inlining, no optimization - where the same run outside valgrind compiles every one FullOpts (DOTNET_JitDisasmSummary=1
# of `ir -e`: 3,374 FullOpts and 4,479 MinOpts under callgrind, 5,345 FullOpts and none outside; IronRuby's runtime
# helpers - IndexStoreInt, GetIVar - among the MinOpts ones; found first by perf/castcheck, 2026-11-27, and measured
# again in round 17+5 of gap 4, Util/perf/LEDGER.md). The cause was not found: valgrind --tool=none does it too, and
# none of DOTNET_JITMinOpts=0, ZapDisable=1, DOTNET_ReadyToRun=0, TieredPGO=0, TC_OnStackReplacement=0,
# EnableHWIntrinsic=0, EnableAVX512F=0, EnableAVX2=0, JitNoInline=1, --smc-check=all,
# --vex-iropt-register-updates=allregs-at-mem-access or --fair-sched=yes changes it. So a count can be trusted for a
# change that takes work off a path whatever the optimizer does with it - a call, an allocation, a scope, a box not
# made, a branch not taken - and not for one whose gain is the optimizer's: a method made inlinable, a cast or a
# write barrier the JIT folds, a helper made small. Time those (Util/perf/ab.rb, AWFY in both orders) and read
# DOTNET_JitDisasm outside valgrind. (perf/nbody's array store counted 0.953 here and ran 0.70.)
#
# Mind the shape file's driver: its `while` loop is a block run by the DLR interpreter, where one more expression node
# in a light frame's call costs about 30 instructions an iteration - which a change to every light site pays in the
# driver too (perf/lsite: +37 on every shape, the controls included). A control shape that moves says so.
#
# A process takes 2-3 minutes (start-up runs under valgrind, uninstrumented); N=20000 is plenty. Needs valgrind and
# its headers (valgrind/callgrind.h) and a C compiler.
TREE=$(cd "$1" && pwd); shift
HERE=$(cd "$(dirname "$0")" && pwd)
LIBDIR="${TMPDIR:-/tmp}/ir-callgrind"
mkdir -p "$LIBDIR"
[ "$LIBDIR/libcgctl.so" -nt "$HERE/cgctl.c" ] || cc -O2 -shared -fPIC -o "$LIBDIR/libcgctl.so" "$HERE/cgctl.c" || exit 1
D=$(mktemp -d "$LIBDIR/out.XXXXXX")
trap 'rm -rf "$D"' EXIT
export DOTNET_TieredCompilation=0 DOTNET_gcConcurrent=0 DOTNET_EnableWriteXorExecute=0
export CG_LIB="$LIBDIR/libcgctl.so" CG_DIR="$D" CG_REAL="$TREE/Util/perf/instructions.rb"
valgrind -q --log-file="$D/valgrind.log" --tool=callgrind --trace-children=yes --instr-atstart=no --separate-threads=yes \
  --callgrind-out-file="$D/cg.%p" "$TREE/ir.sh" -r "$HERE/instructions.rb" "$@"
