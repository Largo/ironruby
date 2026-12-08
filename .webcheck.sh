#!/bin/bash
# .webcheck.sh <bench> <engine> <script.rb>  - run a correctness probe inside a benchmark's bundle
WT=/root/workspace/ironruby/.claude/worktrees/agent-acbd498f2b05c6dac
BENCHDIR=/root/workspace/ironruby/.claude/worktrees/ruby-bench-agent-acbd498f2b05c6dac/benchmarks
B=$1; E=$2; S=$3
cd "$BENCHDIR/$B" || exit 1
if [ "$E" = ruby ]; then
  unset GEM_HOME GEM_PATH
  exec bundle exec ruby "$S"
else
  export PATH="$WT/.binshim:$PATH"
  export GEM_HOME="$WT/.gems"
  export IR_CONFIG=${IR_CONFIG:-Release}
  exec "$WT/.binshim/bundle" exec ruby "$S"
fi
