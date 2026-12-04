# Instructions per inner iteration of an AWFY benchmark, counted on the thread that runs it (Util/perf/instructions.rb):
# the least over the second half of the iterations, so warm-up is out and the JIT's and the collector's background threads
# are never in it. Steadier than counts.rb's whole-process count (which those threads move by 5-10% from run to run on
# DeltaBlue, Mandelbrot and Richards): what it is for is "does this build execute the same code as that one".
#
#   ruby Util/perf/awfy-instr.rb "master=env IR_CONFIG=Release ../ironruby/ir.sh" "new=env IR_CONFIG=Release ./ir.sh" -- Towers:60 NBody:250000
#   ruby Util/perf/awfy-instr.rb -n 80 -r 2 ...      # 80 iterations per process, 2 processes per engine (taken in turns)
#   ./ir.sh Util/perf/awfy-instr.rb --run Towers 60 60     # one process: prints `instr <least per inner iteration>`
#   ruby Util/perf/awfy-instr.rb -e calls ...             # near calls instead (Intel's BR_INST_RETIRED.NEAR_CALL)
#
# Every engine's runs are taken in turns, and a row shows each engine's least and the last over the first.
ROOT = File.expand_path('../..', __dir__)
PERF_HOME = ENV['PERF_HOME'] || File.join(File.dirname(ROOT), 'ironruby-perf')
HARNESS_DIR = File.join(PERF_HOME, 'awfy/benchmarks/Ruby')

if ARGV[0] == '--run'
  require_relative 'instructions'
  bench_name, iterations, inner = ARGV[1], Integer(ARGV[2]), Integer(ARGV[3])
  require File.join(HARNESS_DIR, 'run')
  counter = (ENV['AWFY_EVENT'] == 'calls' ? Instructions.open(4, 0x02c4) : Instructions.open) or
    abort 'no counter (perf_event_paranoid, a container?)'
  bench = Run.new(bench_name).benchmark_suite.new
  counts = []
  iterations.times do
    c0 = counter.read
    raise 'Benchmark failed with incorrect result' unless bench.inner_benchmark_loop(inner)
    c1 = counter.read
    counts << ((c0 && c1) ? c1 - c0 : nil)
  end
  late = counts.drop(counts.size / 2).compact
  abort 'the counter was lost' if late.empty?
  puts "instr #{late.min.to_f / inner}"
  exit
end

require 'shellwords'
iterations, rounds = 60, 2
while (opt = ARGV.first) && opt.start_with?('-') && opt != '--'
  ARGV.shift
  case opt
  when '-n' then iterations = Integer(ARGV.shift)
  when '-r' then rounds = Integer(ARGV.shift)
  when '-e'
    event = ARGV.shift
    abort "-e takes instructions or calls, not #{event.inspect}" unless %w[instructions calls].include?(event)
    ENV['AWFY_EVENT'] = event
  else abort "unknown option #{opt}"
  end
end
split = ARGV.index('--') or abort 'usage: awfy-instr.rb [-n N] [-r R] NAME=CMD... -- Bench:inner...'
engines = ARGV[0...split].map { |s| s.split('=', 2) }
benches = ARGV[split + 1..].map { |s| b, n = s.split(':'); [b, Integer(n)] }

puts '%-11s ' % 'bench' + engines.map { |n, _| '%14s' % n }.join + '%9s' % 'last/1st'
benches.each do |bench, inner|
  least = Hash.new(Float::INFINITY)
  rounds.times do |r|
    order = r.even? ? engines : engines.reverse
    order.each do |name, cmd|
      out = `IR_SERVER=0 #{cmd} #{Shellwords.escape(__FILE__)} --run #{bench} #{iterations} #{inner} 2>&1`
      abort "#{bench} under #{name} failed (#{$?}):\n#{out}" unless $?.success?
      value = out[/^instr ([\d.]+)/, 1] or abort "#{bench} under #{name} failed:\n#{out}"
      least[name] = [least[name], Float(value)].min
    end
  end
  values = engines.map { |n, _| least[n] }
  puts '%-11s ' % bench + values.map { |v| '%14.0f' % v }.join + '%9.4f' % (values.last / values.first)
end
