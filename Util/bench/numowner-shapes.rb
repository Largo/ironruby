# The numeric methods whose owner moved to match MRI (Integer#step, #to_c, #hash and Float#to_c
# are Numeric's and Kernel's there): each through the method it now resolves to. The C# fast
# paths went with them, so a build before and after the move should take the same time here.
$stdout.sync = true

class H
  def istep(x) = (c = 0; x.step(x + 4) { |i| c += i }; c)
  def istep2(x) = (c = 0; x.step(x + 8, 2) { |i| c += i }; c)
  def istepkw(x) = (c = 0; x.step(by: 2, to: x + 8) { |i| c += i }; c)
  def fstep(x) = (c = 0; x.step(x + 2.0, 0.5) { |f| c += 1 if f }; c)
  def ito_c(x) = x.to_c.real
  def fto_c(x) = x.to_c.imaginary
  def ihash(x) = x.hash && 1  # seeded per process: the checksum must not depend on it
  def bhash(x) = x.hash && 1
end

def cpu
  File.read("/proc/thread-self/schedstat").to_i / 1e9
rescue SystemCallError
  Process.clock_gettime(Process::CLOCK_MONOTONIC)
end

# INSTR=1 (Util/perf/ab.rb -i) adds a column: the instructions of a call, from the least of the seven sections as the
# time is. See Util/perf/instructions.rb.
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))
def t(name, n)
  return puts(name) if ARGV == ['--list']
  return unless ARGV.empty? || ARGV.include?(name)
  best = 1e9
  fewest = nil
  counted = !!INSTR
  sum = nil
  7.times do
    c0 = INSTR && INSTR.read
    t0 = cpu
    sum = yield n
    d = cpu - t0
    c1 = INSTR && INSTR.read
    best = d if d < best
    if c0 && c1
      c = c1 - c0
      fewest = c if fewest.nil? || c < fewest
    else
      counted = false
    end
  end
  printf "%-12s %9.1f ns  %d%s\n", name, best * 1e9 / n, sum, counted ? format('  %.1f instr', fewest.to_f / n) : ''
end
h = H.new
N = (ENV['N'] || 300_000).to_i
big = 2**70

t("istep", N) { |n| i = 0; c = 0; while i < n; c += h.istep(i & 7); i += 1; end; c }
t("istep2", N) { |n| i = 0; c = 0; while i < n; c += h.istep2(i & 7); i += 1; end; c }
t("istepkw", N) { |n| i = 0; c = 0; while i < n; c += h.istepkw(i & 7); i += 1; end; c }
t("fstep", N) { |n| i = 0; c = 0; while i < n; c += h.fstep(1.5); i += 1; end; c }
t("ito_c", N) { |n| i = 0; c = 0; while i < n; c += h.ito_c(i & 7); i += 1; end; c }
t("fto_c", N) { |n| i = 0; c = 0; while i < n; c += h.fto_c(1.5); i += 1; end; c }
t("ihash", N) { |n| i = 0; c = 0; while i < n; c += h.ihash(i); i += 1; end; c }
t("bhash", N) { |n| i = 0; c = 0; while i < n; c += h.bhash(big); i += 1; end; c }
