# A method that only passes its block on - or never uses it - while it has optional, rest or keyword parameters: the
# literal block given to it, ns per call and the sum of the results (CRuby's), as Util/bench/core-small.rb prints them.
# MethodDefinition's PassedBlock (JitStub.BlockParameterOnlyPassedByFrame, IR_PASSED_BLOCK_PARAMS=0 turns it back to
# mandatory parameters only); test_unless and test_ternary also test it for truth (IR_PASSED_BLOCK_TESTS=0 takes that out).
# call_b, call_tern and call_each call it (`b.call', `b.()'; IR_PASSED_BLOCK_CALLS=0 takes that out); yield_ctl is the same
# with yield. The controls have mandatory parameters only.
#
#   IR_CONFIG=R2R ./ir.sh Util/bench/passed-block-shapes.rb
#   ruby Util/perf/ab.rb Util/bench/passed-block-shapes.rb cruby=ruby "off=env IR_PASSED_BLOCK_PARAMS=0 ./ir.sh" "on=./ir.sh"
$stdout.sync = true
class W
  def initialize = (@a = [1, 2, 3, 4])
  def each(&b) = @a.each(&b)
  def opt_pass(x = nil, &b) = @a.each(&b)
  def rest_pass(*r, &b) = @a.each(&b)
  def kw_pass(limit: nil, &b) = @a.each(&b)
  def opt_unused(x = nil, &b) = x || 1
  def mand_pass(x, &b) = @a.each(&b)
  def yield_b(x) = yield(x)
  def opt_wrap(x = 0, &b) = opt_pass(x, &b)
  def test_unless(&b); return :none unless b; @a.each(&b); end
  def test_ternary(x = nil, &b) = b ? @a.each(&b) : :none
  def call_b(x, &b) = b.call(x)
  def call_tern(x, &b) = b ? b.(x) : x
  def call_each(&b) = (i = 0; while i < 4; b.call(i); i += 1; end; i)
end
def cpu; File.read("/proc/thread-self/schedstat").to_i / 1e9; end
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
w = W.new
a = [1, 2, 3, 4]
N = (ENV["N"] || 1_000_000).to_i
t("opt_pass", N) { |n| i = 0; s = 0; while i < n; s += w.opt_pass { |x| x }.size; i += 1; end; s }
t("rest_pass", N) { |n| i = 0; s = 0; while i < n; s += w.rest_pass { |x| x }.size; i += 1; end; s }
t("kw_pass", N) { |n| i = 0; s = 0; while i < n; s += w.kw_pass { |x| x }.size; i += 1; end; s }
t("opt_unused", N) { |n| i = 0; s = 0; while i < n; s += w.opt_unused { |x| x }; i += 1; end; s }
t("opt_wrap", N) { |n| i = 0; s = 0; while i < n; s += w.opt_wrap { |x| x }.size; i += 1; end; s }
t("test_unless", N) { |n| i = 0; s = 0; while i < n; s += w.test_unless { |x| x }.size; i += 1; end; s }
t("test_ternary", N) { |n| i = 0; s = 0; while i < n; s += w.test_ternary { |x| x }.size; i += 1; end; s }
t("call_b", N) { |n| i = 0; s = 0; while i < n; s += w.call_b(i) { |x| x & 1 }; i += 1; end; s }
t("call_tern", N) { |n| i = 0; s = 0; while i < n; s += w.call_tern(i) { |x| x & 1 }; i += 1; end; s }
t("call_each", N) { |n| i = 0; s = 0; while i < n; s += w.call_each { |x| x }; i += 1; end; s }
t("yield_ctl", N) { |n| i = 0; s = 0; while i < n; s += w.yield_b(i) { |x| x & 1 }; i += 1; end; s }
t("with_index", N) { |n| i = 0; s = 0; while i < n; s += a.each.with_index(1) { |x, j| x }.size; i += 1; end; s }
t("map_with_index", N) { |n| i = 0; s = 0; while i < n; s += a.map.with_index { |x, j| x + j }.size; i += 1; end; s }
t("to_enum", N) { |n| i = 0; s = 0; while i < n; s += a.to_enum(:each) { 4 }.size; i += 1; end; s }
t("sum_blk", N) { |n| i = 0; s = 0; while i < n; s += a.sum { |x| x }; i += 1; end; s }
t("ctl_each", N) { |n| i = 0; s = 0; while i < n; s += w.each { |x| x }.size; i += 1; end; s }
t("ctl_mand_pass", N) { |n| i = 0; s = 0; while i < n; s += w.mand_pass(1) { |x| x }.size; i += 1; end; s }
