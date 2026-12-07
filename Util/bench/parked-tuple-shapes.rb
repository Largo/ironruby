# Methods that park their scope (their block literals' Procs are given to core iterators that do not keep them), for
# the locals tuple a parked scope keeps for the call that takes it (IR_PARKED_TUPLE: RubyOps.EndPark, TakeParkedLocals;
# 0f527559, reverted - see Util/perf/LEDGER.md, Rejected).
# Light frames that keep their locals in CLR variables and make the tuple with the scope (sum_with, has_some, advance),
# and bodies with more locals (locals4, locals8). Format of Util/perf/ab.rb: `<shape> <ns> ns <checksum>` per shape;
# shape names as arguments, N from the environment; INSTR=1 counts instructions (ab.rb -i, or callgrind's count.sh).
#
#   ruby Util/perf/ab.rb -r 6 Util/bench/parked-tuple-shapes.rb "off=env IR_PARKED_TUPLE=0 IR_CONFIG=Release ./ir.sh" \
#        "on=env IR_CONFIG=Release ./ir.sh" -- sum_with
$stdout.sync = true
N = (ENV['N'] || 1_000_000).to_i
# INSTR=1 (Util/perf/ab.rb -i): instructions per operation as well, the least of the repetitions
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))

class PtBody
  attr_accessor :x, :v
  def initialize(x, v); @x = x; @v = v; end
end

class PtShapes
  def initialize
    @a = [1, 2, 3, 4]
    @bodies = [PtBody.new(0.0, 0.5), PtBody.new(1.0, -0.25), PtBody.new(2.0, 0.125)]
  end

  # two locals the block reads
  def sum_with(k)
    s = 0
    @a.each { |e| s += e + k }
    s
  end

  # a block that returns from the method
  def has_some(k)
    @a.each { |e| return true if e > k }
    false
  end

  # NBody's `advance': a parameter the blocks read, nested blocks
  def advance(dt)
    @bodies.each_index do |i|
      b = @bodies[i]
      ((i + 1)...@bodies.size).each { |j| b.v = b.v * 0.5 - (@bodies[j].x - b.x) * dt }
    end
    @bodies.each { |b| b.x += dt * b.v }
    nil
  end

  # more locals: a tuple of four and one of eight
  def locals4(k)
    a = k; b = k + 1; c = nil
    @a.each { |e| c = a + b + e }
    c
  end

  def locals8(k)
    a = k; b = a + 1; c = b + 1; d = c + 1; e = d + 1; f = nil
    @a.each { |x| f = a + b + c + d + e + x }
    f
  end
end

def run(name, n)
  o = PtShapes.new
  r = 0
  i = 0
  case name
  when 'sum_with' then while i < n; r += o.sum_with(i & 7); i += 1; end
  when 'has_some' then while i < n; r += 1 if o.has_some(i & 3); i += 1; end
  when 'advance' then while i < n; o.advance(0.01); i += 1; end; r = o.instance_variable_get(:@bodies).sum(&:x).round(6)
  when 'locals4' then while i < n; r += o.locals4(i & 7); i += 1; end
  when 'locals8' then while i < n; r += o.locals8(i & 7); i += 1; end
  else raise "no shape #{name}"
  end
  r
end

SHAPES = %w[sum_with has_some advance locals4 locals8]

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
