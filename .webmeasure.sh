#!/bin/bash
# .webmeasure.sh <engine> <bench>...   - measured run, 1 warmup + 3 iterations
WT=/root/workspace/ironruby/.claude/worktrees/agent-acbd498f2b05c6dac
E=$1; shift
for b in "$@"; do
  echo "=== $b [$E]"
  MIN_BENCH_TIME=0 "$WT/.webbench.sh" "$b" "$E" 1 3 2>&1 | grep -E "^ #[0-9]+:|^itr|RSS:|Error|error|instead of 200" | tail -8
done
