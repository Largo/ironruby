# Comparisons with a Symbol literal in hot methods (JitCompiler.IsSymbolComparison): an element read against a Symbol on
# either side. Every line prints the sum of its results next to its time; it must be CRuby's.
#   ruby Util/perf/ab.rb Util/bench/symeq-shapes.rb cruby=ruby "base=env IR_CONFIG=Release ../ironruby/ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class SES
  def right(tk) = tk[:kind] == :on_nl ? 1 : 0
  def left(tk) = :on_nl == tk[:kind] ? 1 : 0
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
o = SES.new
TKS = [{ kind: :on_nl }, { kind: :on_sp }]
N = (ENV["N"] || 1_000_000).to_i
t("right", N)     { |n| i = 0; r = 0; while i < n; r += o.right(TKS[i & 1]); i += 1; end; r }
t("left", N)      { |n| i = 0; r = 0; while i < n; r += o.left(TKS[i & 1]); i += 1; end; r }
# nil, true and false literals (JitCompiler.LiteralComparisons): `opts[:wrap] != false', `h[:k] == nil'; IR_JIT_LITERAL_EQ=0 the off arm
class SEL
  def wrap(opts) = opts[:wrap] != false ? 1 : 0
  def none(h) = h[:k] == nil ? 1 : 0
end
sl = SEL.new
OPTS = [{ wrap: false }, { wrap: true }]
t("ne_false", N)  { |n| i = 0; r = 0; while i < n; r += sl.wrap(OPTS[i & 1]); i += 1; end; r }
t("eq_nil", N)    { |n| i = 0; r = 0; while i < n; r += sl.none(OPTS[i & 1]); i += 1; end; r }
