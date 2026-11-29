# Class variables in hot methods (JitCompiler.EmitClassVariableRead/Write): a read, a read in a subclass's method that
# finds it on the superclass, a counter written back. Every line prints the sum of its results next to its time; it
# must be CRuby's.
#   ruby Util/perf/ab.rb Util/bench/cvar-shapes.rb cruby=ruby "off=env IR_CONFIG=Release IR_JIT_CLASS_VARIABLES=0 ./ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class CVS
  @@scale = 3
  @@count = 0
  def read(x) = x * @@scale
  def bump(x)
    @@count = x
    x
  end
end
class CVSSub < CVS
  def sub_read(x) = x + @@scale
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
o = CVS.new
s = CVSSub.new
N = (ENV["N"] || 1_000_000).to_i
t("read", N)      { |n| i = 0; r = 0; while i < n; r += o.read(i & 7); i += 1; end; r }
t("sub_read", N)  { |n| i = 0; r = 0; while i < n; r += s.sub_read(i & 7); i += 1; end; r }
t("write", N)     { |n| i = 0; r = 0; while i < n; r += o.bump(i & 7); i += 1; end; r }
