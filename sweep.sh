#!/bin/sh
# local sweep helper (scratch): run mspec once per entry in <listfile> (a spec
# directory or a single spec file) with a hard timeout, so one hanging or
# output-spewing spec cannot swallow the whole run.
#
#   sh sweep.sh <outdir> <listfile> [parallelism] [timeout-seconds]
#
# Outputs <outdir>/<mangled-path>.txt per entry; count with count-fixnum.py.
set -u
ROOT=/root/workspace/ironruby/.claude/worktrees/agent-abc0218f3f43bc3ba
OUT="$1"; LIST="$2"; P="${3:-3}"; T="${4:-480}"
mkdir -p "$OUT"
DOTNET_ROOT=/usr/local/dotnet
PATH=/usr/local/dotnet:$PATH
RUBY_EXE="$ROOT/ir.sh"
export DOTNET_ROOT PATH RUBY_EXE OUT ROOT T
cd "$ROOT"
xargs -a "$LIST" -P "$P" -I@ sh -c '
  f="@"
  name=$(echo "$f" | sed "s|.*/spec/||; s|/|_|g; s|\.rb\$||")
  timeout -k 5 "$T" "$ROOT/ir.sh" -Imspec/lib mspec/bin/mspec-run -B "$ROOT/default.mspec" "$f" 2>&1 | head -c 2000000 > "$OUT/$name.txt"
'
echo SWEEP-DONE
