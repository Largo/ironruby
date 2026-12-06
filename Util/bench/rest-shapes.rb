# Rest parameters in hot methods (JitStub.IsTypedRest): the rest's size, an element of it, a lead parameter beside it.
# Every line prints the sum of its results next to its time; it must be CRuby's.
#   ruby Util/perf/ab.rb Util/bench/rest-shapes.rb cruby=ruby "off=env IR_CONFIG=Release IR_JIT_REST=0 ./ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class RSS
  def size(*r) = r.size
  def first(*r) = r.empty? ? 0 : r[0]
  def lead(a, *r) = a * 2 + r.length
  def opts(a, *r) = r.empty? ? a : a + 1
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
o = RSS.new
N = (ENV["N"] || 1_000_000).to_i
t("size", N)      { |n| i = 0; r = 0; while i < n; r += o.size(i, i); i += 1; end; r }
t("first", N)     { |n| i = 0; r = 0; while i < n; r += o.first(i & 7, 1); i += 1; end; r }
t("lead", N)      { |n| i = 0; r = 0; while i < n; r += o.lead(i & 7, 1, 2); i += 1; end; r }
t("opts", N)      { |n| i = 0; r = 0; while i < n; r += o.opts(i & 7); i += 1; end; r }
# after an optional parameter (`def m(a, b = 1, *r)'), called with it left out and with a rest
class RSS
  def opt(a, b = 1, *r) = a + b + r.size
end
t("opt_none", N)  { |n| i = 0; r = 0; while i < n; r += o.opt(i & 7); i += 1; end; r }
t("opt_rest", N)  { |n| i = 0; r = 0; while i < n; r += o.opt(i & 7, 2, 3); i += 1; end; r }
# `return a, b' (JitCompiler.IsReturnOfValues), IR_JIT_RETURN_VALUES=0 the off arm
class RSS
  def two(a) = (return a, a + 1)
end
t("return_two", N) { |n| i = 0; r = 0; while i < n; r += o.two(i & 7)[1]; i += 1; end; r }
