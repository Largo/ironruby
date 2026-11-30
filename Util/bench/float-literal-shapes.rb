# A Float literal as an argument of a call - of a method written in Ruby, of `new', and of the
# operators, whose rules take the double as it is - for the question what passing the literal's one
# box costs and saves (Util/perf/LEDGER.md, perf/floatlit). Format of Util/perf/ab.rb: `<shape> <ns>
# ns <checksum>` per shape; shape names as arguments, N from the environment. With BYTES=1
# (IronRuby only) each line gives bytes allocated per operation instead of ns.
#
#   ruby Util/perf/ab.rb -i Util/bench/float-literal-shapes.rb cruby=ruby \
#        "base=env IR_CONFIG=Release ../base/ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
N = (ENV['N'] || 2_000_000).to_i
BYTES = ENV['BYTES'] == '1'
# INSTR=1 (Util/perf/ab.rb -i): instructions per operation as well, the least of the repetitions
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))

class FlVec
  attr_reader :x
  def initialize(x, y, z); @x = x; @y = y; @z = z; end
end

class FlShapes
  def id(a) = a
  def id3(a, b, c) = b
  def arg1(n) = (i = 0; r = nil; while i < n; r = id(1.5); i += 1; end; r)
  def arg3(n) = (i = 0; r = nil; while i < n; r = id3(1.5, 2.5, 3.5); i += 1; end; r)
  def argi(n) = (i = 0; r = nil; while i < n; r = id3(1, 2, 3); i += 1; end; r)
  def new3(n) = (i = 0; r = nil; while i < n; r = FlVec.new(1.5, 2.5, 3.5); i += 1; end; r.x)
  def mul(n, x) = (i = 0; r = 0.0; while i < n; r = x * 1.5; i += 1; end; r)
  def lt(n, x) = (i = 0; r = 0; while i < n; r += 1 if x < 1.5; i += 1; end; r)
  def iadd(n) = (i = 0; r = 0.0; while i < n; r = i + 0.5; i += 1; end; r)
  def max(n, x) = (i = 0; r = nil; while i < n; r = [x, 1.5].max; i += 1; end; r)
  def idx(n, h) = (i = 0; r = nil; while i < n; r = h[1.5]; i += 1; end; r)
end

SHAPES = %w[arg1 arg3 argi new3 mul lt iadd max idx]

def run_shape(name)
  o = FlShapes.new
  h = { 1.5 => :a }
  best = nil
  fewest = nil
  r = nil
  6.times do
    c0 = INSTR && INSTR.read
    t = BYTES ? System::GC.get_total_allocated_bytes(true) : Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID)
    r = case name
        when 'mul', 'lt', 'max' then o.__send__(name, N, 0.25)
        when 'idx' then o.idx(N, h)
        else o.__send__(name, N)
        end
    d = BYTES ? System::GC.get_total_allocated_bytes(true) - t : Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID) - t
    c1 = INSTR && INSTR.read
    fewest = c1 - c0 if c0 && c1 && (fewest.nil? || c1 - c0 < fewest)
    best = d if best.nil? || d < best
  end
  if BYTES
    puts format('%s %.1f B %s', name, best.to_f / N, r)
  else
    puts format('%s %.1f ns %s%s', name, best * 1e9 / N, r, fewest ? format('  %.1f instr', fewest.to_f / N) : '')
  end
end

(ARGV.empty? ? SHAPES : ARGV).each { |s| run_shape(s) }
