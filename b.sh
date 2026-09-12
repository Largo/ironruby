#!/bin/sh
# local build wrapper (scratch)
export DOTNET_ROOT=/usr/local/dotnet
export PATH=/usr/local/dotnet:$PATH
cd /root/workspace/ironruby/.claude/worktrees/agent-abc0218f3f43bc3ba
exec dotnet build Src/Console/Ruby.Console.csproj -p:DlrSourceDir=/root/workspace/dlr-agents/integer "$@"
