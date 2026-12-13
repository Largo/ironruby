# instance_exec, instance_eval and class_exec with a block, each beside the plainer calls it is made of (a proc called, a
# block yielded to): where the 2x of gap 23's iexec and ieval goes. Same driver and output as blockmeth-shapes.rb.
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))
def cpu
  File.read("/proc/thread-self/schedstat").to_i / 1e9
rescue SystemCallError
  Process.clock_gettime(Process::CLOCK_MONOTONIC)
end
def t(name, n = 2_000_000)
  return puts(name) if ARGV == ['--list']
  return unless ARGV.empty? || ARGV.include?(name)
  n = ENV['N'].to_i if ENV['N']
  best = 1e9; r = nil; fewest = nil; counted = !!INSTR
  5.times do
    c0 = INSTR && INSTR.read
    t0 = cpu
    r = yield n
    d = cpu - t0
    c1 = INSTR && INSTR.read
    best = d if d < best
    if c0 && c1
      fewest = c1 - c0 if fewest.nil? || c1 - c0 < fewest
    else
      counted = false
    end
  end
  printf "%-14s %8.1f ns %s%s\n", name, best * 1e9 / n, r, counted ? format('  %.1f instr', fewest.to_f / n) : ''
end
class B
  def initialize = (@a = 3)
  def y1(x) = yield(x)
  def y0 = yield
  def iex1(x, &b) = instance_exec(x, &b)
end
class K; end
o = B.new
fresh = -> { B.new }
pr = proc { |x| x + 1 }
lam = lambda { |x| x + 1 }
t("yield1")       { |n| i = 0; c = 0; while i < n; c += o.y1(i) { |x| x + 1 }; i += 1; end; c }
t("yield0")       { |n| i = 0; c = 0; while i < n; c += o.y0 { 1 }; i += 1; end; c }
t("proccall")     { |n| i = 0; c = 0; while i < n; c += pr.call(i); i += 1; end; c }
t("iexec")        { |n| i = 0; c = 0; while i < n; c += o.instance_exec(i) { |x| @a + x }; i += 1; end; c }
t("iexec_x")      { |n| i = 0; c = 0; while i < n; c += o.instance_exec(i) { |x| x + 1 }; i += 1; end; c }
t("iexec0")       { |n| i = 0; c = 0; while i < n; c += o.instance_exec { 1 }; i += 1; end; c }
t("iexec_selfo")  { |n| i = 0; c = 0; while i < n; c += instance_exec(i) { |x| x + 1 }; i += 1; end; c }
t("iexec_proc")   { |n| i = 0; c = 0; while i < n; c += o.instance_exec(i, &pr); i += 1; end; c }
t("iexec_lambda") { |n| i = 0; c = 0; while i < n; c += o.instance_exec(i, &lam); i += 1; end; c }
t("ieval")        { |n| i = 0; c = 0; while i < n; c += o.instance_eval { @a }; i += 1; end; c }
t("ieval_one")    { |n| i = 0; c = 0; while i < n; c += o.instance_eval { 1 }; i += 1; end; c }
t("ieval_fresh")  { |n| i = 0; c = 0; while i < n; c += fresh.().instance_eval { 1 }; i += 1; end; c }
t("new_only")     { |n| i = 0; c = 0; while i < n; fresh.(); c += 1; i += 1; end; c }
t("cexec")        { |n| i = 0; c = 0; while i < n; c += K.class_exec(i) { |x| x + 1 }; i += 1; end; c }
t("ceval")        { |n| i = 0; c = 0; while i < n; c += K.class_eval { 1 }; i += 1; end; c }
