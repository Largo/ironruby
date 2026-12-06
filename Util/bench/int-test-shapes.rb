# Type tests of an Integer or a Float that a typed body holds unboxed, and methods whose receiver or arguments are
# Integers or Floats - the shapes where how the body boxes the number (JitCompiler.Coerce: the small-integer cache's
# box, or a box the .NET JIT sees made, whose type tests it folds) and how the entry finds its class
# (JitRuntime.ClassOf) show. Format of Util/perf/ab.rb: `<shape> <ns> ns <checksum>` per shape; shape names as
# arguments, N from the environment; one shape per process (ab.rb -- shape) to keep each compiled alone.
#
#   ruby Util/perf/ab.rb -r 6 Util/bench/int-test-shapes.rb "base=env IR_CONFIG=Release ../base/ir.sh" \
#        "off=env IR_JIT_CACHED_INTS=0 IR_CONFIG=Release ./ir.sh" "new=env IR_CONFIG=Release ./ir.sh" -- isa
$stdout.sync = true
N = (ENV['N'] || 3_000_000).to_i
# INSTR=1 (Util/perf/ab.rb -i): instructions per operation as well, the least of the repetitions
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))

class IntTests
  def nilq(o) = o.nil?
  def isa(o) = o.is_a?(Integer)
  def kindof(o) = o.kind_of?(Comparable)
  def insof(o) = o.instance_of?(Integer)
  def caseeq(o) = Integer === o
  def whenmod(o)
    case o
    when String then 1
    when Integer then 2
    else 3
    end
  end
  def fnilq(o) = o.nil?
  def fisa(o) = o.is_a?(Float)
  def oisa(o) = o.is_a?(IntTests)
end

class Integer
  def ir_twice = self * 2
  def ir_plus(o) = self + o
end

class Float
  def ir_half = self * 0.5
end

class IntArgs
  def add(a, b) = a + b
  def fmul(a, b) = a * b
  def same(a, b) = a.equal?(b)
end

def run(name, n)
  t = IntTests.new
  g = IntArgs.new
  c = 0
  i = 0
  case name
  when 'nilq' then while i < n; c += 1 if t.nilq(i); i += 1; end
  when 'isa' then while i < n; c += 1 if t.isa(i); i += 1; end
  when 'kindof' then while i < n; c += 1 if t.kindof(i); i += 1; end
  when 'insof' then while i < n; c += 1 if t.insof(i); i += 1; end
  when 'caseeq' then while i < n; c += 1 if t.caseeq(i); i += 1; end
  when 'whenmod' then while i < n; c += t.whenmod(i); i += 1; end
  when 'fnilq' then f = 0.5; while i < n; c += 1 if t.fnilq(f); i += 1; end
  when 'fisa' then f = 0.5; while i < n; c += 1 if t.fisa(f); i += 1; end
  when 'oisa' then while i < n; c += 1 if t.oisa(t); i += 1; end
  when 'obj_args' then while i < n; c += 1 if g.same(t, t); i += 1; end
  when 'int_recv' then while i < n; c += i.ir_twice; i += 1; end
  when 'int_arg' then while i < n; c += i.ir_plus(3); i += 1; end
  when 'flt_recv' then f = 1.5; while i < n; c += 1 if f.ir_half > 0.5; i += 1; end
  when 'int_args' then while i < n; c += g.add(i, 7); i += 1; end
  when 'flt_args' then f = 1.5; while i < n; c += 1 if g.fmul(f, 2.0) > 1.0; i += 1; end
  else raise "no shape #{name}"
  end
  c
end

SHAPES = %w[nilq isa kindof insof caseeq whenmod fnilq fisa oisa obj_args int_recv int_arg flt_recv int_args flt_args]

def run_shape(name)
  best = nil
  fewest = nil
  r = nil
  run(name, 20_000)
  6.times do
    c0 = INSTR && INSTR.read
    t = Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID)
    r = run(name, N)
    d = Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID) - t
    c1 = INSTR && INSTR.read
    fewest = c1 - c0 if c0 && c1 && (fewest.nil? || c1 - c0 < fewest)
    best = d if best.nil? || d < best
  end
  puts format('%s %.1f ns %s%s', name, best * 1e9 / N, r, fewest ? format('  %.1f instr', fewest.to_f / N) : '')
end

(ARGV.empty? ? SHAPES : ARGV).each { |s| run_shape(s) } if __FILE__ == $PROGRAM_NAME
