#!/bin/bash
# Where the calls of an AWFY benchmark at steady state go: at each cycles sample, the user-mode calls in
# the CPU's Last Branch Record (perf record -j any_call,u), each target resolved through the runtime's
# perf map, printed as a share of the sampled call records (lbr-agg.rb). A sample, not every call: a
# share that falls to near zero says a change took dispatch (CallSite.Target), logging (JitUndoLog),
# type checks (GetType, IsInstanceOfClass) or write barriers mostly off a path, not that no call is
# left. Needs a CPU with LBR (Intel) and perf.
#
#   Util/perf/lbr.sh Towers 60               # this checkout's Release build
#   Util/perf/lbr.sh Towers 60 ../wt-x       # another tree
#   TOP=50 LBR_SECS=8 Util/perf/lbr.sh NBody 250000
set -e -o pipefail
ROOT="$(cd "$(dirname "$(readlink -f "$0")")/../.." && pwd)"
PERF_HOME="${PERF_HOME:-$(dirname "$ROOT")/ironruby-perf}"
NAME="${1:?usage: lbr.sh Benchmark inner [tree]}"; INNER="${2:?inner}"; TREE="${3:-$ROOT}"
# the perf that matches the kernel, as profile.sh picks it (PERF= overrides)
PERF="${PERF:-$(ls /usr/lib/linux-tools-*/perf 2>/dev/null | tail -n 1 || true)}"; PERF="${PERF:-$(command -v perf || true)}"
[ -x "$PERF" ] || { echo "no perf: apt-get install -y linux-tools-generic" >&2; exit 1; }
OUT="$PERF_HOME/profiles"; mkdir -p "$OUT"
IR_SERVER=0 DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0 IR_CONFIG=Release \
  "$TREE/ir.sh" "$PERF_HOME/awfy/benchmarks/Ruby/harness.rb" "$NAME" 100000 "$INNER" > /dev/null 2>&1 &
PID=$!
trap 'kill "$PID" 2>/dev/null; wait "$PID" 2>/dev/null' EXIT
sleep "${LBR_WARM:-10}"                     # past start-up and the JIT tiers
kill -0 "$PID" 2>/dev/null || { echo "$NAME ended before sampling began" >&2; exit 1; }
"$PERF" record -q -j any_call,u -e cycles:u -c 200003 -p "$PID" -o "$OUT/$NAME-lbr.data" -- sleep "${LBR_SECS:-4}" > /dev/null
"$PERF" script -i "$OUT/$NAME-lbr.data" -F brstack 2>/dev/null > "$OUT/$NAME-lbr.txt"
ruby "$ROOT/Util/perf/lbr-agg.rb" "/tmp/perf-$PID.map" "$OUT/$NAME-lbr.txt" "${TOP:-35}"
