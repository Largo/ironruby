# AWFY's Sieve and its parts, for telling whether one build is slower on it than another: the whole benchmark,
# Array.new(n, true), a Range#each block that reads and writes the method's local, each_with_index likewise, the
# inner `while' that stores `flags[k - 1] = false', and its Integer step alone. Each line prints its checksum, CRuby's.
#   ruby Util/perf/ab.rb -i Util/bench/sieve-shapes.rb "master=env IR_CONFIG=Release ../wt-m/ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
$stdout.sync = true
class SieveShapes
  def sieve(flags, size)
    prime_count = 0
    (2..size).each do |i|
      if flags[i - 1]
        prime_count += 1
        k = i + i
        while k <= size
          flags[k - 1] = false
          k += i
        end
      end
    end
    prime_count
  end
  def whole = sieve(Array.new(5000, true), 5000)
  def array_new = Array.new(5000, true).size
  def range_outer(flags)
    c = 0
    (2..5000).each { |i| c += 1 if flags[i - 1] }
    c
  end
  def ewi_outer(flags)
    c = 0
    flags.each_with_index { |f, i| c += i if f }
    c
  end
  def while_store(flags, i)
    k = i + i
    while k <= 5000
      flags[k - 1] = false
      k += i
    end
    k
  end
  def int_step(i)
    k = i + i
    while k <= 5000
      k += i
    end
    k
  end
end
def cpu; File.read("/proc/thread-self/schedstat").to_i / 1e9; end
# INSTR=1 (Util/perf/ab.rb -i) adds a column: the instructions of a call (Util/perf/instructions.rb), as core-small.rb's.
INSTR = ENV["INSTR"] && (require_relative "../perf/instructions"; Instructions.open || warn("no instruction counter (perf_event_open)"))
def t(name, n)
  return puts(name) if ARGV == ['--list']
  return unless ARGV.empty? || ARGV.include?(name)
  best = 1e9; fewest = nil; counted = !!INSTR; sum = nil
  7.times do
    c0 = INSTR && INSTR.read; t0 = cpu; sum = yield n; d = cpu - t0; c1 = INSTR && INSTR.read
    best = d if d < best
    if c0 && c1 then c = c1 - c0; fewest = c if fewest.nil? || c < fewest else counted = false end
  end
  printf "%-16s %9.1f ns  %d%s\n", name, best * 1e9 / n, sum, counted ? format("  %.1f instr", fewest.to_f / n) : ""
end
o = SieveShapes.new
FLAGS = Array.new(5000, true)
N = (ENV["N"] || 2_000).to_i
t("whole", N)       { |n| i = 0; r = 0; while i < n; r += o.whole; i += 1; end; r }
t("array_new", N)   { |n| i = 0; r = 0; while i < n; r += o.array_new; i += 1; end; r }
t("range_outer", N) { |n| i = 0; r = 0; while i < n; r += o.range_outer(FLAGS); i += 1; end; r }
t("ewi_outer", N)   { |n| i = 0; r = 0; while i < n; r += o.ewi_outer(FLAGS); i += 1; end; r }
t("while_store", N * 20) { |n| f = Array.new(5000, true); i = 0; r = 0; while i < n; r += o.while_store(f, 2 + (i & 7)); i += 1; end; r }
t("int_step", N * 20) { |n| i = 0; r = 0; while i < n; r += o.int_step(2 + (i & 7)); i += 1; end; r }
