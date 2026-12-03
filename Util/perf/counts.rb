# Counts per unit of work of an AWFY benchmark: user-mode instructions, near calls, branches and cycles
# of the whole process, as (count at HI outer iterations - count at LO) / ((HI - LO) x inner), so that
# start-up and warm-up cancel out. Steadier than time on a shared machine: instructions move by 1-2%
# from run to run, cycles by 4-5%. Needs perf (see profile.sh).
#
#   ruby Util/perf/counts.rb "base=env IR_CONFIG=Release ../wt-base/ir.sh" "new=env IR_CONFIG=Release ./ir.sh" -- Towers:60 NBody:250000
#   LO=150 HI=350 ruby Util/perf/counts.rb ...      # past a slow warm-up (Towers needs some 50 iterations)
#
# A unit is one inner iteration of the benchmark; divide by what one inner iteration does (Towers: a
# benchmark of 8191 moves) for a per-operation count.
require 'shellwords'
require_relative 'awfy_dir'

# Run from the copy Util/perf/awfy_dir.rb makes, as awfy.rb and alloc.rb do: in the checkout itself
# CRuby 4.0 fails Havlak.
HARNESS = File.join(awfy_dir(File.expand_path('../..', __dir__)), 'harness.rb')
LO = Integer(ENV['LO'] || 20)
HI = Integer(ENV['HI'] || 60)
EVENTS = %w[instructions:u br_inst_retired.near_call:u br_inst_retired.all_branches:u cycles:u]

split = ARGV.index('--') or abort 'usage: counts.rb NAME=CMD... -- Bench:inner...'
engines = ARGV[0...split].map { |s| s.split('=', 2) }
benches = ARGV[split + 1..].map { |s| b, n = s.split(':'); [b, Integer(n)] }
# a negative LO runs no iterations, so the difference would be divided by iterations that never ran
abort "LO (#{LO}) must be at least 0 and less than HI (#{HI})" unless LO >= 0 && LO < HI
benches.each { |b, n| abort "#{b}: the inner count must be positive" unless n > 0 }

# CMD is a command prefix as written (env assignments and the launcher), so it is not quoted.
def counts(cmd, bench, outer, inner)
  out = `IR_SERVER=0 perf stat -x, -e #{EVENTS.join(',')} #{cmd} #{[HARNESS, bench, outer, inner].map { |a| Shellwords.escape(a.to_s) }.join(' ')} 2>&1 >/dev/null`
  abort "#{bench} #{outer}: the run failed (#{$?}):\n#{out}" unless $?.success?
  EVENTS.map do |e|
    line = out.lines.find { |l| l.split(',')[2] == e } or abort "#{bench}: no #{e} in perf's output:\n#{out}"
    Float(line.split(',')[0], exception: false) or abort "#{bench}: #{e} not counted: #{line}"
  end
end

puts '%-10s %-8s %12s %10s %10s %10s %6s' % %w[bench engine instr calls branches cycles IPC]
benches.each do |bench, inner|
  engines.each do |name, cmd|
    lo = counts(cmd, bench, LO, inner)
    hi = counts(cmd, bench, HI, inner)
    d = hi.zip(lo).map { |h, l| (h - l) / ((HI - LO) * inner) }
    puts '%-10s %-8s %12.0f %10.1f %10.0f %10.0f %6.2f' % [bench, name, *d, d[0] / d[3]]
  end
end
