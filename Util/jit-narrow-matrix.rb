# Differential matrix for the Integer narrowing of typed bodies (IR_JIT_INLINE_NARROW: JitRuntime.AddInt, SubInt,
# MulInt, DemoteToInt and NarrowLong inlined into the body, the deopt in a cold block). Each method runs hot on small
# Integers and is then given values that cross the Int32 range - a sum, a difference, a product, a decrement, a value
# handed on to an Int parameter or returned as an object - where the inlined check must deopt as the call did, and
# the generic code carry the value on (a Bignum past Int64 too). Run it under CRuby and under ./ir.sh in the gate's
# modes and with the switch off, and diff:
#
#   ruby Util/jit-narrow-matrix.rb > /tmp/mri.txt
#   IR_CONFIG=Release ./ir.sh Util/jit-narrow-matrix.rb > /tmp/on.txt
#   IR_JIT_INLINE_NARROW=0 IR_CONFIG=Release ./ir.sh Util/jit-narrow-matrix.rb > /tmp/off.txt

def t(label)
  print label.ljust(64), ' => '
  begin
    v = yield
    puts "#{v.inspect} (#{v.class})"
  rescue Exception => e
    puts "#{e.class}: #{e.message}"
  end
end

N = 3000
MAX = 2**31 - 1
MIN = -2**31

class Nar
  def initialize; @count = 0; @v = Array.new(4, 0); end
  attr_reader :count
  def dec(n); n1 = n - 1; take(n1); end
  def inc(n); n1 = n + 1; take(n1); end
  def mul(a, b); c = a * b; take(c); end
  def take(x) = x
  def sum3(a, b, c) = a + b + c
  def bump(k) = (@count += k)
  def store(i, x); @v[i] = x - 1; @v[i]; end
  def countdown(n)
    r = []
    n1 = n - 1
    n1.downto(n - 3) { |i| r << i - 1 }
    r
  end
  def loop_sum(n, step)
    s = 0
    i = 0
    while i < n
      s += step
      i += 1
    end
    s
  end
  def deep(n)
    return n if n <= 0
    m = n - 1
    deep(m) + 1
  end
end

o = Nar.new
N.times do |k|
  o.dec(k); o.inc(k); o.mul(k, 3); o.sum3(k, 1, 2); o.bump(1); o.store(k % 4, k)
  o.countdown(k % 50 + 3); o.loop_sum(10, k); o.deep(k % 20)
end

t('n - 1 at Int32 min') { [o.dec(MIN), o.dec(MIN + 1), o.dec(0)] }
t('n + 1 at Int32 max') { [o.inc(MAX), o.inc(MAX - 1), o.inc(-1)] }
t('a product past Int32 and past Int64') { [o.mul(MAX, 2), o.mul(65_536, 65_536), o.mul(2**62, 4), o.mul(-MAX, MAX)] }
t('a sum of three past Int32') { [o.sum3(MAX, 1, 1), o.sum3(MIN, -1, 0), o.sum3(2**62, 2**62, 2**62)] }
t('an ivar counter stepping past Int32') { o.bump(MAX); [o.count, o.bump(MAX), o.bump(-2 * MAX)] }
t('an element store of a value past Int32') { [o.store(0, MIN), o.store(1, 2**63), o.store(2, 7)] }
t('downto around the Int32 limits') { [o.countdown(MIN + 2), o.countdown(MAX), o.countdown(5)] }
t('a loop summing past Int32 and Int64') { [o.loop_sum(4, MAX), o.loop_sum(3, 2**62), o.loop_sum(5, 7)] }
t('recursion handing on a decrement') { [o.deep(25), o.deep(-3)] }
t('identities and classes after the boundary') {
  a = o.inc(MAX)
  b = o.dec(MIN)
  [a.class, b.class, a == 2**31, b == -2**31 - 1, o.inc(5).equal?(6), o.dec(MAX + 1).equal?(MAX), { o.inc(1) => :k }[2]]
}
t('hot again after deopting') { r = 0; N.times { |k| r += o.dec(k) + o.inc(k) }; r }
