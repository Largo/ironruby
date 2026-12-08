#!/bin/bash
# run ir.sh with GEM_HOME set to the worktree .gems
WT=/root/workspace/ironruby/.claude/worktrees/agent-acbd498f2b05c6dac
export GEM_HOME="$WT/.gems"
export IR_CONFIG=${IR_CONFIG:-Release}
exec "$WT/ir.sh" "$@"
