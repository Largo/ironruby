# `s[a..b]' and `ary[a...b]' in hot methods (JitCompiler.EmitRangeSlice): a String's tail, an Array's head, a window of
# a String between two instance variables. Every line prints the sum of its results next to its time; it must be CRuby's.
#   ruby Util/perf/ab.rb Util/bench/slice-shapes.rb cruby=ruby "base=env IR_CONFIG=Release ../ironruby/ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class SS
  def initialize; @buf = "abcdefghijklmnop"; @pos = 3; @lim = 9; end
  def tail(s) = s[1..-1]
  def head(a) = a[0...3]
  def window = @buf[@pos...@lim]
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
o = SS.new
STR = "hello world"
ARY = [1, 2, 3, 4, 5]
N = (ENV["N"] || 1_000_000).to_i
t("tail", N)      { |n| i = 0; r = 0; while i < n; r += o.tail(STR).size; i += 1; end; r }
t("head", N)      { |n| i = 0; r = 0; while i < n; r += o.head(ARY).size; i += 1; end; r }
t("window", N)    { |n| i = 0; r = 0; while i < n; r += o.window.size; i += 1; end; r }
