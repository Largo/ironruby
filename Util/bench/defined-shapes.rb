# `defined?(@x)' in hot methods (JitCompiler.EmitDefinedInstanceVariable): as a condition, as the memo idiom's guard.
# Every line prints the sum of its results next to its time; it must be CRuby's.
#   ruby Util/perf/ab.rb Util/bench/defined-shapes.rb cruby=ruby "base=env IR_CONFIG=Release ../ironruby/ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class DS
  def initialize; @a = 1; end
  def cond = defined?(@a) ? 1 : 0
  def unset = defined?(@zz) ? 1 : 0
  def memo
    return @m if defined?(@m)
    @m = 7
  end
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
o = DS.new
N = (ENV["N"] || 1_000_000).to_i
t("cond", N)      { |n| i = 0; r = 0; while i < n; r += o.cond; i += 1; end; r }
t("unset", N)     { |n| i = 0; r = 0; while i < n; r += o.unset; i += 1; end; r }
t("memo", N)      { |n| i = 0; r = 0; while i < n; r += o.memo; i += 1; end; r }
# `defined?(C)' (JitCompiler.EmitDefinedConstantTest), as a test and as a value, IR_JIT_DEFINED_CONST=0 the off arm
DS_PRESENT = 1
class DSC
  def present = defined?(DS_PRESENT) ? 1 : 0
  def absent = defined?(DS_ABSENT) ? 1 : 0
  def qualified = defined?(Float::INFINITY) ? 1 : 0
end
dc = DSC.new
t("const", N)     { |n| i = 0; r = 0; while i < n; r += dc.present; i += 1; end; r }
t("const_absent", N) { |n| i = 0; r = 0; while i < n; r += dc.absent; i += 1; end; r }
t("const_qual", N) { |n| i = 0; r = 0; while i < n; r += dc.qualified; i += 1; end; r }
