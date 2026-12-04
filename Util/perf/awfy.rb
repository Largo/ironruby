# Steady-state time of Are-We-Fast-Yet benchmarks on several interpreters, side by side.
#
#   ruby Util/perf/awfy.rb SECS NAME=CMD... [-- Benchmark...]
#   ruby Util/perf/awfy.rb 12 cruby=ruby "ir=env IR_CONFIG=Release ./ir.sh" \
#        "truffle=$PERF_HOME/truffleruby/bin/truffleruby" -- Bounce Richards
#
# `--warmup` adds a second table: how long after the process started each interpreter first ran
# an iteration within 25% of its steady time (three in a row), start-up included. An interpreter
# with a higher peak can be the later one to reach it.
#
# Each benchmark runs on each interpreter for SECS seconds (AWFY's harness with a large
# outer-iteration count, killed at the deadline); the figure is the median of the second
# half of the iterations it printed, in microseconds, so warm-up (TruffleRuby's compiler,
# IronRuby's JIT tiers) is out of it. Lower is better. The last lines are each column's
# geomean relative to the first column. A benchmark raises on a wrong answer, which shows
# as FAIL: a fast wrong answer never gets a number.
#
# The inner-iteration counts are Util/benchsuite/catalog.rb's (AWFY's rebench.conf / 10).
#
# All fourteen benchmarks of the suite run by default, on every interpreter, from a copy of the
# checkout in which som.rb's Set has another name (Util/perf/awfy_dir.rb says why: without that
# CRuby 4.0 fails Havlak). `--quick` anywhere before `--` leaves Havlak out while iterating; one
# iteration of it takes seconds whatever the inner count, so it gets at least a minute per
# interpreter: a run of two trees is about seven minutes, with `--quick` about five. A decision
# is made on all fourteen. (`--whole`, which used to add Havlak, is accepted and means nothing.)
INNER = { 'DeltaBlue' => 1200, 'Richards' => 10, 'Json' => 10, 'CD' => 100, 'Bounce' => 150,
          'List' => 150, 'Mandelbrot' => 500, 'NBody' => 250_000, 'Permute' => 100,
          'Queens' => 100, 'Sieve' => 300, 'Storage' => 100, 'Towers' => 60, 'Havlak' => 15 }
SLOW = ['Havlak']
SLOW_SECS = 60
require 'shellwords'
require_relative 'awfy_dir'
dir = awfy_dir(File.expand_path('../..', __dir__))
# CRuby buffers stdout on a pipe and the run ends with SIGKILL: without this it prints nothing.
sync = File.join(__dir__, 'sync.rb')

secs = Float(ARGV.shift)
i = ARGV.index('--')
only = i ? ARGV[i + 1..] : []
flags = (i ? ARGV[0...i] : ARGV).select { |a| a == '--whole' || a == '--quick' || a == '--warmup' }
quick = flags.include?('--quick')
warmup = flags.include?('--warmup')
flags.each { |f| ARGV.delete_at(ARGV.index(f)) }
i = ARGV.index('--')
interps = (i ? ARGV[0...i] : ARGV).map { |s| s.split('=', 2) }
fmt = "%-11s" + " %12s" * interps.size + "\n"
printf fmt, 'benchmark', *interps.map(&:first)
cols = Array.new(interps.size) { [] }
warm_rows = []
INNER.each do |b, inner|
  next unless only.empty? ? !(quick && SLOW.include?(b)) : only.include?(b)
  limit = SLOW.include?(b) ? [secs, SLOW_SECS].max : secs
  row = interps.map do |name, cmd|
    # cmd is a command line, as documented; the paths this script adds are quoted (a checkout or PERF_HOME with a space)
    started = Process.clock_gettime(Process::CLOCK_MONOTONIC)
    out = +''
    ends = []   # when each iteration's line arrived, in seconds since the process was started
    IO.popen("LANG=C.UTF-8 timeout -s KILL #{limit} #{cmd} #{"-r#{sync}".shellescape} #{File.join(dir, 'harness.rb').shellescape} #{b} 100000 #{inner} 2>&1") do |io|
      io.each_line do |l|
        ends << Process.clock_gettime(Process::CLOCK_MONOTONIC) - started if l =~ /runtime: \d+us/
        out << l
      end
    end
    # The run is meant to end at the deadline, killed (137 from timeout). One that ended by itself with an
    # error - a wrong answer raises - is a failure however many iterations it printed first, and so is one
    # killed before the deadline (the OOM killer, a kill -9 from elsewhere), which is 137 or a signal too.
    st = $?
    at_deadline = Process.clock_gettime(Process::CLOCK_MONOTONIC) - started >= limit - 0.5
    ended_as_meant = st.exitstatus == 0 || at_deadline && (st.signaled? || st.exitstatus == 137)
    t = out.scan(/runtime: (\d+)us/).flatten.map(&:to_i)
    if t.empty? || !ended_as_meant
      # what the run said last is the only account of why there is no number
      $stderr.puts "#{b} on #{name}: #{st.signaled? ? "signal #{st.termsig}" : "exit #{st.exitstatus}"}#{" before the deadline" unless at_deadline}, #{t.size} iterations; its last lines:"
      out.lines.last(6).each { |l| $stderr.puts "  #{l.chomp}" }
      next nil
    end
    peak = t[t.size / 2..].sort.then { |h| h[h.size / 2] }
    # warm: the first iteration from which three in a row are within a quarter of the steady time
    w = (0..t.size - 3).find { |k| t[k, 3].all? { |x| x <= peak * 1.25 } }
    [peak, w && [ends[w] - t[w] / 1e6, 0].max]
  end
  warm_rows << [b, *row.map { |v| v && v[1] }]
  row = row.map { |v| v && v[0] }
  row.each_with_index { |v, k| cols[k] << v }
  printf fmt, b, *row.map { |v| v || 'FAIL' }
  $stdout.flush
end
interps.each_with_index do |(name, _), k|
  r = cols[k].zip(cols[0]).select { |a, b| a && b }.map { |a, b| a.to_f / b }
  printf "geomean %s/%s = %.3f\n", name, interps[0][0], Math.exp(r.sum { |x| Math.log(x) } / r.size) unless r.empty?
end
if warmup
  puts
  puts 'seconds from process start until an iteration runs within 25% of its steady time'
  printf fmt, 'benchmark', *interps.map(&:first)
  warm_rows.each { |b, *w| printf fmt, b, *w.map { |v| v ? format('%.2f', v) : '-' } }
  interps.each_with_index do |(name, _), k|
    w = warm_rows.map { |r| r[k + 1] }
    n = w.compact.size
    # a total of fewer benchmarks than the others' is not comparable with them: say so
    printf "total %s = %.1f s%s\n", name, w.compact.sum, (n < w.size ? " (only #{n} of #{w.size}: not comparable)" : '') unless n == 0
  end
end
