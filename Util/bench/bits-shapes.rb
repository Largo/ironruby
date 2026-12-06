# Integer#anybits?, #allbits?, #nobits? in hot methods (JitCompiler.EmitBitsQuery), as prism's node predicates use them.
# Every line prints the sum of its results next to its time; it must be CRuby's.
#   ruby Util/perf/ab.rb Util/bench/bits-shapes.rb cruby=ruby "off=env IR_CONFIG=Release IR_JIT_BITS=0 ./ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
module BSF
  NEWLINE = 1
  STATIC = 2
end
class BS
  def initialize(f) = (@flags = f)
  attr_reader :flags
  protected :flags
  def newline? = flags.anybits?(BSF::NEWLINE)
  def both? = flags.allbits?(BSF::NEWLINE | BSF::STATIC)
  def plain? = @flags.nobits?(BSF::STATIC)
end
def cpu; Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID); end
def t(name, n)
  return puts(name) if ARGV == ['--list']
  return unless ARGV.empty? || ARGV.include?(name)
  best = 1e9; sum = nil
  7.times do
    t0 = cpu; sum = yield n; d = cpu - t0
    best = d if d < best
  end
  printf "%-16s %9.1f ns  %d\n", name, best * 1e9 / n, sum
end
NODES = [BS.new(1), BS.new(2), BS.new(3), BS.new(0)]
N = (ENV["N"] || 1_000_000).to_i
t("anybits", N)   { |n| i = 0; r = 0; while i < n; r += 1 if NODES[i & 3].newline?; i += 1; end; r }
t("allbits", N)   { |n| i = 0; r = 0; while i < n; r += 1 if NODES[i & 3].both?; i += 1; end; r }
t("nobits", N)    { |n| i = 0; r = 0; while i < n; r += 1 if NODES[i & 3].plain?; i += 1; end; r }
