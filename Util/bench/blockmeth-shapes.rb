# The block-as-method family around gap 23 of Util/perf/LEDGER.md, each against the `def' or the plain call it stands
# for: define_method bodies with optional, rest and keyword parameters; instance_exec and instance_eval with a block;
# a Method object called, and turned into a Proc; Symbol#to_proc at a block-pass site; send, __send__ and public_send
# with a constant name. `<shape> <ns> ns <checksum>' per line, for Util/perf/ab.rb; `ruby blockmeth-shapes.rb NAME...'
# runs only the shapes named; N is the number of calls a section makes (ab.rb -n); INSTR=1 (ab.rb -i) adds the
# instructions of a call.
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
  define_method(:bmopt) { |x, y = 2| x + y }
  define_method(:bmrest) { |*a| a.size }
  define_method(:bmkw) { |x, k: 2| x + k }
  define_method(:bmkwreq) { |x, k:| x + k }
  define_method(:bmblk) { |x, &b| b ? b.call(x) : x }
  def dmopt(x, y = 2) = x + y
  def dmrest(*a) = a.size
  def dmkw(x, k: 2) = x + k
  def dmkwreq(x, k:) = x + k
  def dmblk(x, &b) = b ? b.call(x) : x
  def dm1(x) = x + 1
  def dm0 = 1
  def yld = yield(self)
end
o = B.new
ar = [1, 2, 3, 4]
mo = o.method(:dm1)
mp = mo.to_proc
t("bmopt")     { |n| i = 0; c = 0; while i < n; c += o.bmopt(i); i += 1; end; c }
t("dmopt")     { |n| i = 0; c = 0; while i < n; c += o.dmopt(i); i += 1; end; c }
t("bmrest")    { |n| i = 0; c = 0; while i < n; c += o.bmrest(i, 1); i += 1; end; c }
t("dmrest")    { |n| i = 0; c = 0; while i < n; c += o.dmrest(i, 1); i += 1; end; c }
t("bmkw")      { |n| i = 0; c = 0; while i < n; c += o.bmkw(i, k: 1); i += 1; end; c }
t("dmkw")      { |n| i = 0; c = 0; while i < n; c += o.dmkw(i, k: 1); i += 1; end; c }
t("bmkwdef")   { |n| i = 0; c = 0; while i < n; c += o.bmkw(i); i += 1; end; c }
t("dmkwdef")   { |n| i = 0; c = 0; while i < n; c += o.dmkw(i); i += 1; end; c }
t("bmkwreq")   { |n| i = 0; c = 0; while i < n; c += o.bmkwreq(i, k: 1); i += 1; end; c }
t("dmkwreq")   { |n| i = 0; c = 0; while i < n; c += o.dmkwreq(i, k: 1); i += 1; end; c }
t("bmblk")     { |n| i = 0; c = 0; while i < n; c += o.bmblk(i) { |x| x + 1 }; i += 1; end; c }
t("dmblk")     { |n| i = 0; c = 0; while i < n; c += o.dmblk(i) { |x| x + 1 }; i += 1; end; c }
t("iexec")     { |n| i = 0; c = 0; while i < n; c += o.instance_exec(i) { |x| @a + x }; i += 1; end; c }
t("ieval")     { |n| i = 0; c = 0; while i < n; c += o.instance_eval { @a }; i += 1; end; c }
t("yld")       { |n| i = 0; c = 0; while i < n; c += o.yld { |s| i }; i += 1; end; c }
t("mcall")     { |n| i = 0; c = 0; while i < n; c += mo.call(i); i += 1; end; c }
t("mprocall")  { |n| i = 0; c = 0; while i < n; c += mp.call(i); i += 1; end; c }
t("mtoproc")   { |n| i = 0; c = 0; while i < n; c += mo.to_proc.call(i); i += 1; end; c }
t("mobj")      { |n| i = 0; c = 0; while i < n; c += o.method(:dm1).call(i); i += 1; end; c }
t("direct")    { |n| i = 0; c = 0; while i < n; c += o.dm1(i); i += 1; end; c }
t("symproc")   { |n| i = 0; c = 0; while i < n; c += ar.map(&:succ).size; i += 1; end; c }
t("symlit")    { |n| i = 0; c = 0; while i < n; c += ar.map { |x| x.succ }.size; i += 1; end; c }
t("symyld")    { |n| i = 0; c = 0; while i < n; c += o.yld(&:dm0); i += 1; end; c }
t("send")      { |n| i = 0; c = 0; while i < n; c += o.send(:dm1, i); i += 1; end; c }
t("__send__")  { |n| i = 0; c = 0; while i < n; c += o.__send__(:dm1, i); i += 1; end; c }
t("psend")     { |n| i = 0; c = 0; while i < n; c += o.public_send(:dm1, i); i += 1; end; c }
t("sendstr")   { |n| i = 0; c = 0; while i < n; c += o.send("dm1", i); i += 1; end; c }
