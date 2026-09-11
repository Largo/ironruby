#!/bin/sh
export DOTNET_ROOT=/usr/local/dotnet
export PATH=/usr/local/dotnet:$PATH
cd /root/workspace/ironruby/.claude/worktrees/agent-a12b50ee838d2afca
exec dotnet build "-p:DlrSourceDir=/root/workspace/ironruby/.claude/worktrees/dlr-agent-a12b50ee838d2afca/src/core" "$@"
