# Per inner iteration counts: instructions, near calls, branches, cycles (user mode, whole process),
# as (count(HI) - count(LO)) / ((HI - LO) * inner), so start-up and warm-up cancel.
#   ruby counts.rb NAME=CMD... -- Bench:inner ...
LO = Integer(ENV['LO'] || 20); HI = Integer(ENV['HI'] || 60)
H = '/root/workspace/ironruby-perf/awfy/benchmarks/Ruby/harness.rb'
EV = %w[instructions:u br_inst_retired.near_call:u br_inst_retired.all_branches:u cycles:u]
i = ARGV.index('--')
engines = ARGV[0...i].map { |s| s.split('=', 2) }
benches = ARGV[i + 1..].map { |s| b, n = s.split(':'); [b, Integer(n)] }
def run(cmd, b, outer, inner)
  out = `perf stat -x, -e #{EV.join(',')} #{cmd} #{H} #{b} #{outer} #{inner} 2>&1 >/dev/null`
  EV.map { |e| out.lines.find { |l| l.split(',')[2] == e }.split(',')[0].to_f }
end
puts "%-10s %-6s %12s %10s %10s %10s %6s" % %w[bench engine instr calls branches cycles IPC]
benches.each do |b, inner|
  engines.each do |name, cmd|
    lo = run(cmd, b, LO, inner); hi = run(cmd, b, HI, inner)
    d = hi.zip(lo).map { |h, l| (h - l) / ((HI - LO) * inner) }
    puts "%-10s %-6s %12.0f %10.0f %10.0f %10.0f %6.2f" % [b, name, *d, d[0] / d[3]]
  end
end
