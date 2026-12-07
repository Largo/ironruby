# `for' loops (Util/perf/LEDGER.md, perf/lightfor): a `for' over an Array and over an Integer Range, in a method that
# always runs it and in one that runs it in a branch (a light frame, step 1), beside the `each' and `times' blocks and the
# `while' loops they stand for. `<shape> <ns> ns <checksum>' per line, for Util/perf/ab.rb; `ruby for-shapes.rb NAME...'
# runs only the shapes named; N is the number of calls a section makes (ab.rb -n); INSTR=1 (ab.rb -i) adds the
# instructions of a call. Each call runs a loop of 100.
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))
def cpu
  File.read("/proc/thread-self/schedstat").to_i / 1e9
rescue SystemCallError
  Process.clock_gettime(Process::CLOCK_MONOTONIC)
end
def t(name, n = 20_000)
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
A = (1..100).to_a.freeze
class F
  def for_array(a) = (s = 0; for x in a; s += x; end; s)
  def for_cond(a, go) = (s = 0; if go; for x in a; s += x; end; end; s)
  def each_array(a) = (s = 0; a.each { |x| s += x }; s)
  def while_array(a) = (s = 0; i = 0; while i < a.size; s += a[i]; i += 1; end; s)
  def for_range(n) = (s = 0; for i in 1..n; s += i; end; s)
  def times(n) = (s = 0; n.times { |i| s += i + 1 }; s)
  def while_range(n) = (s = 0; i = 1; while i <= n; s += i; i += 1; end; s)
  def for_locals(a) = (s = 0; for x in a; y = x * 2; s += y; end; [s, x, y])
end
o = F.new
t("for_array")   { |n| i = 0; c = 0; while i < n; c += o.for_array(A); i += 1; end; c }
t("for_cond")    { |n| i = 0; c = 0; while i < n; c += o.for_cond(A, true); i += 1; end; c }
t("each_array")  { |n| i = 0; c = 0; while i < n; c += o.each_array(A); i += 1; end; c }
t("while_array") { |n| i = 0; c = 0; while i < n; c += o.while_array(A); i += 1; end; c }
t("for_range")   { |n| i = 0; c = 0; while i < n; c += o.for_range(100); i += 1; end; c }
t("times")       { |n| i = 0; c = 0; while i < n; c += o.times(100); i += 1; end; c }
t("while_range") { |n| i = 0; c = 0; while i < n; c += o.while_range(100); i += 1; end; c }
t("for_locals")  { |n| i = 0; c = 0; while i < n; c += o.for_locals(A)[0]; i += 1; end; c }
