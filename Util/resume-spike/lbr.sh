#!/bin/bash
# Call targets of a steady-state AWFY run on IronRuby: LBR records of user-mode calls only,
# each "to" address resolved through the runtime's perf map. Prints calls per inner-loop
# unit when UNITS_PER_SEC is not known, so as a share; the caller multiplies by calls/iter.
#   lbr.sh Bench inner
S=/root/workspace/wt-resumespike/scratch/lbr
cd /root/workspace/ironruby-perf/awfy/benchmarks/Ruby
IR_SERVER=0 DOTNET_PerfMapEnabled=1 DOTNET_EnableWriteXorExecute=0 IR_CONFIG=Release \
  ${IR:-/root/workspace/wt-resumespike/ir.sh} harness.rb "$1" 100000 "$2" >/dev/null 2>&1 &
P=$!
sleep 10
perf record -q -j any_call,u -e cycles:u -c 200003 -p $P -o $S/$1-lbr.data -- sleep 4 >/dev/null 2>&1
kill $P; wait $P 2>/dev/null
perf script -i $S/$1-lbr.data -F brstack 2>/dev/null > $S/$1-lbr.txt
ruby /root/workspace/wt-resumespike/scratch/lbr-agg.rb /tmp/perf-$P.map $S/$1-lbr.txt ${TOP:-35}
