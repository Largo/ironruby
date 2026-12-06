# An interpolated Symbol in a hot method (MethodDefinition.LightSymbolEnabled): `:"get_#{name}"', the accessor name a
# send or an instance_variable_get is given, as FFI's get_at and Oj's Bag build theirs. Every line prints the sum of its
# results next to its time; it must be CRuby's. IR_LIGHT_DSYM=0 is the off arm.
#   ruby Util/perf/ab.rb -r 9 Util/bench/dsym-shapes.rb "off=env IR_CONFIG=Release IR_LIGHT_DSYM=0 ./ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class DS
  def initialize; @kind = "int"; @a = 1; @b = 2; end
  def name(k) = :"get_#{k}"
  def ivar(m) = instance_variable_get(:"@#{m}")
  def get_int = 1
  def get_long = 2
  def call_get(k) = __send__(:"get_#{k}")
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
KINDS = ["int", "long"]
IVARS = ["a", "b"]
N = (ENV["N"] || 1_000_000).to_i
t("dsym", N)      { |n| i = 0; r = 0; while i < n; r += o.name(KINDS[i & 1]).size; i += 1; end; r }
t("dsym_ivar", N) { |n| i = 0; r = 0; while i < n; r += o.ivar(IVARS[i & 1]); i += 1; end; r }
t("dsym_send", N) { |n| i = 0; r = 0; while i < n; r += o.call_get(KINDS[i & 1]); i += 1; end; r }
