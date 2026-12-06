# Where Float boxes are made outside instance variables (Util/perf/LEDGER.md, gap 2): Float literals passed as
# arguments, Float results of calls, Float elements read from and written to Arrays, Math.sqrt in a typed body,
# Mandelbrot- and vector-shaped methods, and a Float `if' whose value is not read. Format of Util/perf/ab.rb:
# `<shape> <ns> ns <checksum>` per shape; shape names as arguments, N from the environment. The checksum is the
# Float itself (`Float#to_s` is the shortest string that reads back as the same double), so a row that is not the
# same bit for bit on every interpreter says VALUE DIFFERS. With BYTES=1 (IronRuby only) each line gives bytes
# allocated per operation instead of ns.
#
#   ruby Util/perf/ab.rb -r 5 Util/bench/float-box-shapes.rb cruby=ruby \
#        "base=env IR_CONFIG=Release ../base/ir.sh" "new=env IR_CONFIG=Release ./ir.sh"
#   BYTES=1 ./ir.sh Util/bench/float-box-shapes.rb
$stdout.sync = true
N = (ENV['N'] || 2_000_000).to_i
BYTES = ENV['BYTES'] == '1'
# INSTR=1 (Util/perf/ab.rb -i): instructions per operation as well, the least of the repetitions
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))

class Acc
  def initialize; @s = 0.0; end
  def add(d); @s += d; nil; end
  def s = @s
end

class Vec
  attr_reader :x, :y, :z
  def initialize(x, y, z); @x = x; @y = y; @z = z; end
  def dot(o) = @x * o.x + @y * o.y + @z * o.z
  def norm = Math.sqrt(dot(self))
end

module Shapes
  module_function

  # A Float literal as an argument (NBody's `system.advance(0.01)`).
  def lit_arg(n)
    a = Acc.new
    i = 0
    while i < n; a.add(0.01); i += 1; end
    a.s
  end

  # The Float result of a call, summed by the caller.
  def call_res(n)
    v = Vec.new(0.5, 0.25, 0.125)
    w = Vec.new(1.5, -0.75, 2.0)
    s = 0.0
    i = 0
    while i < n; s += v.dot(w); i += 1; end
    s
  end

  # Math.sqrt of locals in a method body.
  def sqrt(n)
    s = 0.0
    x = 1.0
    i = 0
    while i < n; s += Math.sqrt(x); x += 0.5; i += 1; end
    s
  end

  # A Float result of a call that calls Math.sqrt.
  def norm(n)
    v = Vec.new(0.5, 0.25, 0.125)
    s = 0.0
    i = 0
    while i < n; s += v.norm; i += 1; end
    s
  end

  # Float elements read from an Array.
  def arr_read(n)
    a = [0.5, 0.25, 1.5, 2.25, 3.125, 0.0625, 7.5, 1.75]
    s = 0.0
    i = 0
    while i < n; s += a[i & 7]; i += 1; end
    s
  end

  # Float elements read from and written to an Array.
  def arr_write(n)
    a = [0.5, 0.25, 1.5, 2.25, 3.125, 0.0625, 7.5, 1.75]
    i = 0
    while i < n; j = i & 7; a[j] = a[j] * 0.999 + 0.001; i += 1; end
    a.sum
  end

  # Mandelbrot's inner loop in a method of its own: Float locals, literals and a Float result.
  def escape(cr, ci)
    zr = 0.0
    zi = 0.0
    k = 0
    while k < 50
      tr = zr * zr - zi * zi + cr
      zi = 2.0 * zr * zi + ci
      zr = tr
      return k if zr * zr + zi * zi > 4.0
      k += 1
    end
    k
  end

  def mandel(n)
    s = 0
    i = 0
    while i < n
      s += escape(-1.5 + (i % 64) * 0.03125, -1.0 + ((i >> 6) % 64) * 0.03125)
      i += 50
    end
    s.to_f
  end

  # A Float added under a modifier `if': the statement's value (the Float, or nil) is not read.
  def cond_add(n)
    s = 0.0
    i = 0
    while i < n; s += 0.5 if (i & 3) != 0; i += 1; end
    s
  end

  # Floats through a block: each element of an Array of Floats times a literal, summed.
  def each_sum(n)
    a = [0.5, 0.25, 1.5, 2.25, 3.125, 0.0625, 7.5, 1.75]
    s = 0.0
    (n / 8).times { a.each { |x| s += x * 1.5 } }
    s
  end
end

SHAPES = %w[lit_arg call_res sqrt norm arr_read arr_write mandel cond_add each_sum]

def run_shape(name)
  best = nil
  fewest = nil
  r = nil
  6.times do
    c0 = INSTR && INSTR.read
    t = BYTES ? System::GC.get_total_allocated_bytes(true) : Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID)
    r = Shapes.send(name, N)
    d = BYTES ? System::GC.get_total_allocated_bytes(true) - t : Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID) - t
    c1 = INSTR && INSTR.read
    fewest = c1 - c0 if c0 && c1 && (fewest.nil? || c1 - c0 < fewest)
    best = d if best.nil? || d < best
  end
  if BYTES
    puts format('%s %.1f B %s', name, best.to_f / N, r)
  else
    puts format('%s %.1f ns %s%s', name, best * 1e9 / N, r, fewest ? format('  %.1f instr', fewest.to_f / N) : '')
  end
end

(ARGV.empty? ? SHAPES : ARGV).each { |s| run_shape(s) } if __FILE__ == $PROGRAM_NAME
