#!/bin/bash
# SPIKE: the forced-deopt matrix of the interpreter resume, against CRuby 4.0's output (the .expected files).
#   Util/resume-spike/run.sh            # needs a Release net10.0 build of this tree
D="$(cd "$(dirname "$0")" && pwd)"; IR="$D/../../ir.sh"
for f in towers_deopt loop_try trace; do
  for e in 0 1; do
    out=$(cd "$D" && IR_JIT_RESUME_INTERP=$e IR_JIT_RESUME_VERBOSE=1 IR_CONFIG=Release IR_SERVER=0 "$IR" $f.rb 2>/tmp/resume-spike-$f-$e.err)
    if [ "$out" = "$(cat "$D/$f.expected")" ]; then r=SAME; else r=DIFF; fi
    n=$(grep -c "^\[resume\] [a-z_]* point" /tmp/resume-spike-$f-$e.err)
    printf "%-13s IR_JIT_RESUME_INTERP=%s  %s as CRuby, %s resumes\n" $f $e $r $n
  done
done
