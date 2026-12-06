# `[*a, x]' Array literals in hot methods (JitCompiler.EmitSplattingArrayLiteral): one splat, a splat and an item,
# prism's child_nodes shape `[c, *req, rest, *posts]'. Every line prints the sum of its results next to its time; it
# must be CRuby's.
#   ruby Util/perf/ab.rb Util/bench/splatlit-shapes.rb cruby=ruby "base=env IR_CONFIG=Release ../ironruby/ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class SPS
  def only(a) = [*a]
  def mixed(a) = [*a, :x]
  def nodes(c, req, rest, posts) = [c, *req, rest, *posts]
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
o = SPS.new
A3 = [1, 2, 3]
REQ = [:a, :b]
POSTS = [:p]
N = (ENV["N"] || 1_000_000).to_i
t("only", N)      { |n| i = 0; r = 0; while i < n; r += o.only(A3).size; i += 1; end; r }
t("mixed", N)     { |n| i = 0; r = 0; while i < n; r += o.mixed(A3).size; i += 1; end; r }
t("nodes", N)     { |n| i = 0; r = 0; while i < n; r += o.nodes(:c, REQ, nil, POSTS).size; i += 1; end; r }
