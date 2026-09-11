#!/bin/sh
# run mspec on the given spec dir(s)
export DOTNET_ROOT=/usr/local/dotnet
export PATH=/usr/local/dotnet:$PATH
cd /root/workspace/ironruby/.claude/worktrees/agent-a12b50ee838d2afca
RUBY_EXE=./ir.sh exec ./ir.sh -Imspec/lib mspec/bin/mspec-run "$@"
