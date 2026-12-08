#!/bin/bash
# Local helper (untracked): run one ruby-bench macro benchmark under IronRuby or CRuby.
#   .webbench.sh <bench> [ir|ruby] [warmup] [iters]
WT=/root/workspace/ironruby/.claude/worktrees/agent-acbd498f2b05c6dac
BENCHDIR=/root/workspace/ironruby/.claude/worktrees/ruby-bench-agent-acbd498f2b05c6dac
B=$1
ENGINE=${2:-ir}
export GEM_HOME="$WT/.gems"
export IR_CONFIG=${IR_CONFIG:-Release}
if [ "${2:-ir}" != ruby ]; then export PATH="$WT/.binshim:$PATH"; fi
export WARMUP_ITRS=${3:-0}
export MIN_BENCH_ITRS=${4:-1}
export MIN_BENCH_TIME=${MIN_BENCH_TIME:-0}
OUT=/tmp/claude-0/-root-workspace-ironruby/8081f4d3-4025-42ab-8b49-808b6560a214/scratchpad
mkdir -p "$OUT"
export OUT_CSV_PATH="$OUT/$B-$ENGINE.csv"
export RESULT_JSON_PATH="$OUT/$B-$ENGINE.json"
rm -f "$RESULT_JSON_PATH"
cd "$BENCHDIR" || exit 1
if [ "$ENGINE" = ruby ]; then
  unset GEM_HOME
  exec ruby -I harness "benchmarks/$B/benchmark.rb"
else
  exec "$WT/ir.sh" -I harness "benchmarks/$B/benchmark.rb"
fi
