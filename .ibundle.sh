#!/bin/bash
# .ibundle.sh <benchdir-name> [bundle args...]
WT=/root/workspace/ironruby/.claude/worktrees/agent-acbd498f2b05c6dac
BENCHDIR=/root/workspace/ironruby/.claude/worktrees/ruby-bench-agent-acbd498f2b05c6dac
B=$1; shift
export PATH="$WT/.binshim:$PATH"
export GEM_HOME="$WT/.gems"
export IR_CONFIG=${IR_CONFIG:-Release}
cd "$BENCHDIR/benchmarks/$B" || exit 1
exec "$WT/.binshim/bundle" "$@"
