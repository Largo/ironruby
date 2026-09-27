# Differential matrix for the method JIT (-X:JIT, Src/Ruby/Runtime/Jit/).
# Run under CRuby and under ./ir.sh - with the JIT on and off - and diff:
#
#   ruby Util/jit-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT Util/jit-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# All three must be identical. The JIT is only allowed to be faster, never different.
#
# Every method below is called well past the JIT's hotness threshold (40 calls) with
# the argument types it is meant to be specialized for, and THEN probed - with values
# that cross the edges the specialized code has guards for: Int32 -> Int64 growth,
# Int64 -> Bignum overflow (a deopt), a zero divisor (a deopt), an argument of a type
# it was not specialized for, the method redefined, a subclass overriding a method it
# calls on self, a singleton method, a refinement, and Integer#+ itself redefined.
#
# Which of these actually get specialized is not observable from Ruby, so it is not
# part of the output. To see it:
#
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]'
#
# The methods named sp_* are shapes the JIT is expected to SPECIALIZE; those named
# no_* are shapes it is expected to REJECT (the output must still be right). A sp_*
# method showing up as rejected there means a construct regressed, not a wrong answer.

def t(label)
  print label.ljust(56), ' => '
  begin
    v = yield
    puts "#{v.inspect} (#{v.class})"
  rescue Exception => e
    # The class, not the message: which exception a specialized body raises is the JIT's
    # business, and IronRuby's wording of a few messages (ZeroDivisionError's, the quote
    # style of NoMethodError's) differs from CRuby's with the JIT off just the same.
    puts e.class
  end
end

HOT = 120

# Calls the block HOT times so that the method it calls turns hot.
def warm
  i = 0
  while i < HOT
    yield i
    i += 1
  end
end

# ---------------------------------------------------------------- 1. explicit return

def sp_fib(n)
  if n < 2
    return n
  end
  return sp_fib(n - 1) + sp_fib(n - 2)
end

def sp_bare(n)
  return if n > 5
  n * 2
end

def sp_ret_in_while(n)
  while n > 0
    return n if n == 7
    n -= 1
  end
  -1
end

def sp_elsif(n)
  if n < 0
    return -1
  elsif n == 0
    return 0
  elsif n < 10
    n
  else
    return 100
  end
end

def sp_unless(n)
  unless n > 3
    return n + 1000
  end
  n
end

def sp_ternary_return(n)
  n > 10 ? (return n * 2) : n - 1
end

def sp_return_bool(n)
  return n > 3
end

def sp_after_return(n)
  return n
  n + 1
end

def sp_float_rec(x)
  return x if x < 1.0
  sp_float_rec(x / 2.0)
end

puts '--- 1. explicit return ---'
warm { |i| sp_fib(i % 15) }
t('fib(0)')  { sp_fib(0) }
t('fib(1)')  { sp_fib(1) }
t('fib(20)') { sp_fib(20) }
t('fib(30)') { sp_fib(30) }
t('fib keyed in a Hash') { { sp_fib(10) => :x }[55] }
t('fib(10).equal?(55)') { sp_fib(10).equal?(55) }
t('fib(2.0) - a Float after Int profiling') { sp_fib(2.5) }
t('fib("x") - a String after Int profiling') { sp_fib("x") }
t('fib(nil)') { sp_fib(nil) }
warm { |i| sp_bare(i % 10) }
t('bare return') { [sp_bare(1), sp_bare(5), sp_bare(6), sp_bare(100)] }
warm { |i| sp_ret_in_while(i % 12) }
t('return inside a while') { [sp_ret_in_while(10), sp_ret_in_while(3), sp_ret_in_while(0), sp_ret_in_while(7)] }
warm { |i| sp_elsif(i - 20) }
t('return from elsif arms') { [-5, 0, 3, 50].map { |v| sp_elsif(v) } }
warm { |i| sp_unless(i % 8) }
t('return from unless') { [0, 3, 4, 9].map { |v| sp_unless(v) } }
warm { |i| sp_ternary_return(i % 20) }
t('return inside a ternary') { [5, 11, 2**31].map { |v| sp_ternary_return(v) } }
warm { |i| sp_return_bool(i % 8) }
t('return a comparison') { [1, 4].map { |v| sp_return_bool(v) } }
warm { |i| sp_after_return(i) }
t('code after return never runs') { sp_after_return(9) }
warm { |i| sp_float_rec(i * 1.5) }
t('Float recursion with return') { [sp_float_rec(100.0), sp_float_rec(0.5), sp_float_rec(1e300)] }

# ---------------------------------------------------------------- 2. what a join keeps

def sp_int_or_float(n)
  if n > 3
    return 1.5
  end
  n
end

def sp_float_or_int_tern(n)
  n > 3 ? 1.5 : n
end

def sp_int_or_long(n)
  return n * 100000 if n > 0
  n
end

def sp_ret_after_assign(n)
  x = n * 2
  return x if x > 10
  x + 0.5
end

puts
puts '--- 2. a join never changes a value\'s class ---'
warm { |i| sp_int_or_float(i % 6) }
t('Integer or Float, via return') { [2, 5].map { |v| sp_int_or_float(v) } }
warm { |i| sp_float_or_int_tern(i % 6) }
t('Integer or Float, via ternary') { [2, 5].map { |v| sp_float_or_int_tern(v) } }
warm { |i| sp_int_or_long(i % 5) }
t('Int32 or Int64') { [0, 1, 30000, -4].map { |v| sp_int_or_long(v) } }
t('Int32 or Int64 - classes') { [0, 30000].map { |v| sp_int_or_long(v).class } }
warm { |i| sp_ret_after_assign(i % 9) }
t('Integer or Float after an assignment') { [2, 20].map { |v| sp_ret_after_assign(v) } }

# ---------------------------------------------------------------- 3. overflow

def sp_sq(n)
  return n * n
end

def sp_add(a, b)
  return a + b
end

def sp_sub(a, b)
  a - b
end

def sp_poly(n)
  x = n * 3
  x = x + 7
  return x * x
end

def sp_narrow(n)
  # a long result stored back into an Int local
  x = 0
  x = n * 1000
  x
end

puts
puts '--- 3. overflow out of Int32 and out of Int64 ---'
warm { |i| sp_sq(i) }
t('sq(46340) still Int32') { sp_sq(46340) }
t('sq(46341) out of Int32') { sp_sq(46341) }
t('sq(3037000499) fits Int64') { sp_sq(3037000499) }
t('sq(3037000500) out of Int64') { sp_sq(3037000500) }
t('sq(-2**31)') { sp_sq(-2**31) }
t('sq(2**62)') { sp_sq(2**62) }
t('sq(2**64) Bignum argument') { sp_sq(2**64) }
t('sq(1.5)') { sp_sq(1.5) }
warm { |i| sp_add(i, i * 7) }
t('add Int32 max + 1') { sp_add(2**31 - 1, 1) }
t('add Int32 min - 1') { sp_add(-2**31, -1) }
t('add Int64 max + 1') { sp_add(2**63 - 1, 1) }
t('add Int64 min + -1') { sp_add(-2**63, -1) }
t('add Int64 max + Int64 max') { sp_add(2**63 - 1, 2**63 - 1) }
t('add Int + Float') { sp_add(1, 0.5) }
t('add String + String') { sp_add('a', 'b') }
warm { |i| sp_add(2**40 + i, i) }
t('add re-profiled on Int64: max + 1') { sp_add(2**63 - 1, 1) }
t('add re-profiled on Int64: small') { sp_add(3, 4) }
t('add re-profiled on Int64: small class') { sp_add(3, 4).class }
warm { |i| sp_sub(i, 1) }
t('sub Int64 min - 1') { sp_sub(-2**63, 1) }
t('sub 0 - Int64 min') { sp_sub(0, -2**63) }
warm { |i| sp_poly(i) }
t('poly(10)') { sp_poly(10) }
t('poly(2**20)') { sp_poly(2**20) }
t('poly(2**31 - 1)') { sp_poly(2**31 - 1) }
t('poly(2**40)') { sp_poly(2**40) }
warm { |i| sp_narrow(i) }
t('narrow(2**21) out of Int32') { sp_narrow(2**21) }
t('narrow(-2**21)') { sp_narrow(-2**21) }

# ---------------------------------------------------------------- 4. division

def sp_div(a, b)
  return a / b
end

def sp_mod(a, b)
  return a % b
end

def sp_fdiv(a, b)
  return a / b
end

puts
puts '--- 4. division ---'
warm { |i| sp_div(i * 7 + 1, (i % 5) + 1) }
t('div 7 / 2') { sp_div(7, 2) }
t('div -7 / 2 floors') { sp_div(-7, 2) }
t('div 7 / -2 floors') { sp_div(7, -2) }
t('div by zero') { sp_div(1, 0) }
t('div 0 / 0') { sp_div(0, 0) }
t('div Int32 min / -1') { sp_div(-2**31, -1) }
t('div Int64 min / -1') { sp_div(-2**63, -1) }
t('div Int64 by zero') { sp_div(2**40, 0) }
warm { |i| sp_mod(i * 7 + 1, (i % 5) + 1) }
t('mod -7 % 2') { sp_mod(-7, 2) }
t('mod 7 % -2') { sp_mod(7, -2) }
t('mod by zero') { sp_mod(5, 0) }
t('mod Int32 min % -1') { sp_mod(-2**31, -1) }
warm { |i| sp_fdiv(i * 1.5, (i % 5) + 0.5) }
t('Float / 0.0') { sp_fdiv(1.0, 0.0) }
t('-Float / 0.0') { sp_fdiv(-1.0, 0.0) }
t('0.0 / 0.0 is NaN') { sp_fdiv(0.0, 0.0).nan? }
t('Float / Integer 0') { sp_fdiv(1.0, 0) }

# ---------------------------------------------------------------- 5. redefinition

def sp_redef(n)
  return n * 2
end

def sp_rec_redef(n)
  return 0 if n == 0
  sp_rec_redef(n - 1) + 1
end

puts
puts '--- 5. a method redefined after it was specialized ---'
warm { |i| sp_redef(i) }
t('before redefinition') { sp_redef(21) }
def sp_redef(n)
  return n * 3
end
t('after redefinition') { sp_redef(21) }
warm { |i| sp_redef(i) }
t('after redefinition, hot again') { sp_redef(21) }
warm { |i| sp_rec_redef(i % 10) }
t('recursive, before') { sp_rec_redef(10) }
alias sp_rec_orig sp_rec_redef
def sp_rec_redef(n)
  n == 5 ? 1000 : sp_rec_orig(n)
end
t('recursive, self-call now reaches the new body') { sp_rec_redef(10) }
t('the old body through its alias') { sp_rec_orig(10) }

# ---------------------------------------------------------------- 6. subclasses / singletons

class JitBase
  def cnt(n)
    return 0 if n == 0
    cnt(n - 1) + 1
  end
end

class JitPlain < JitBase
end

class JitLater < JitBase
end

puts
puts '--- 6. overriding a self-called method ---'
jb = JitBase.new
warm { |i| jb.cnt(i % 10) }
t('base cnt(10)') { jb.cnt(10) }
t('subclass without override') { JitPlain.new.cnt(10) }
class JitLater
  def cnt(n)
    n == 3 ? 1000 : super
  end
end
t('subclass overriding after specialization') { JitLater.new.cnt(10) }
t('base still right') { jb.cnt(10) }
jl = JitLater.new
warm { |i| jl.cnt(i % 10) }
t('subclass, hot') { jl.cnt(10) }
warm { |i| jb.cnt(i % 10) }
single = JitBase.new
def single.cnt(n)
  n == 2 ? -50 : super
end
t('singleton override') { single.cnt(10) }
t('base after the singleton') { jb.cnt(10) }

jp = JitPlain.new
warm { |i| jp.cnt(i % 10) }
t('profiled on a subclass instance') { jp.cnt(10) }
class JitPlain
  def cnt(n)
    n == 4 ? 7000 : super
  end
end
t('that subclass then overrides') { jp.cnt(10) }
t('base unaffected') { jb.cnt(10) }

# ---------------------------------------------------------------- 7. shapes it rejects

def no_ivar_then_overflow(n)
  @no_last = n
  return n * n
end

def no_nil_local(n)
  if n > 3
    x = 1
  end
  return x
end

def no_block_return(n)
  [1, 2, 3].each { |x| return x * 10 if x == n }
  0
end

def no_multi_return(n)
  return n, n + 1
end

def no_splat_return(n)
  return *[n, n]
end

def no_osr_return(n)
  i = 0
  while i < n
    return i if i == 5000
    i += 1
  end
  -1
end

puts
puts '--- 7. shapes the JIT rejects must still be right ---'
warm { |i| no_ivar_then_overflow(2**40 + i) }
t('ivar write, then Int64 overflow') { [no_ivar_then_overflow(2**40), no_ivar_then_overflow(2**33)] }
t('the ivar holds the last value') { @no_last }
warm { |i| no_nil_local(i % 6) }
t('local nil on the path that skipped it') { [no_nil_local(1), no_nil_local(5)] }
warm { |i| no_block_return(i % 4) }
t('return from inside a block') { [0, 1, 2, 3].map { |v| no_block_return(v) } }
warm { |i| no_multi_return(i) }
t('return of two values') { no_multi_return(4) }
warm { |i| no_splat_return(i) }
t('return of a splat') { no_splat_return(4) }
t('return from inside a hot loop (OSR)') { [no_osr_return(100000), no_osr_return(10)] }

# ---------------------------------------------------------------- 10. Float edge cases
# (Sections 10-19 come before 8, which redefines Integer#- for good.)

# One method per operator and operand order, so that each is profiled - and specialized - on
# one pair of types: an Integer (as an Int64) against a Float, and a Float against an Integer.
%w[< <= > >= == !=].each_with_index do |op, k|
  eval "def sp_cmp_if#{k}(a, b) a #{op} b end"
  eval "def sp_cmp_fi#{k}(a, b) a #{op} b end"
end

def sp_fmod(a, b)
  a % b
end

def sp_fdiv2(a, b)
  a / b
end

def sp_fcmp(a, b)
  [a < b, a <= b, a > b, a >= b, a == b, a != b]
end

puts
puts '--- 10. Float edge cases ---'
LD = [[2**53 + 1, 2.0**53], [2**53, 2.0**53], [2**53 - 1, 2.0**53], [2**62, 2.0**62], [2**62 + 1, 2.0**62],
      [-(2**53) - 1, -(2.0**53)], [2**40, 2.0**40 + 0.5], [2**40, 2.0**40 - 0.5], [-(2**40), -(2.0**40) - 0.5],
      [2**62, Float::INFINITY], [2**62, -Float::INFINITY], [2**62, Float::NAN], [2**63 - 1, 2.0**63], [-(2**63), -(2.0**63)],
      [2**40, 1.0e300], [2**40, -0.0]]
%w[< <= > >= == !=].each_with_index do |op, k|
  mi = method("sp_cmp_if#{k}")
  mf = method("sp_cmp_fi#{k}")
  warm { |i| mi.call(2**40 + i, i * 1.5) }
  warm { |i| mf.call(i * 1.5, 2**40 + i) }
  t("Integer #{op} Float, exact past 2**53") { LD.map { |a, b| mi.call(a, b) } }
  # (Float#== and #!= with an Integer past 2**53 are left out: IronRuby's library answers them
  # inexactly, JIT or not - see JitCompiler.EmitCompareLongDouble.)
  next if op == "==" || op == "!="
  t("Float #{op} Integer, exact past 2**53") { LD.map { |a, b| mf.call(b, a) } }
end
warm { |i| sp_fmod(i * 1.5 + 0.25, (i % 7) + 0.5) }
t('Float % 0.0 raises') { sp_fmod(5.0, 0.0) }
t('Float % -0.0 raises') { sp_fmod(5.0, -0.0) }
t('Float % Integer 0 raises') { sp_fmod(5.0, 0) }
t('Float % Infinity') { [sp_fmod(5.0, Float::INFINITY), sp_fmod(-5.0, Float::INFINITY), sp_fmod(5.0, -Float::INFINITY)] }
t('Float % NaN') { sp_fmod(5.0, Float::NAN).nan? }
t('Infinity % Float') { sp_fmod(Float::INFINITY, 2.0).nan? }
t('-4.0 % 2.0 is -0.0') { sp_fmod(-4.0, 2.0) }
t('Float % keeps the divisor sign') { [sp_fmod(5.5, -2.0), sp_fmod(-5.5, 2.0), sp_fmod(-5.5, -2.0)] }
warm { |i| sp_fmod(i * 7, (i % 5) + 0.5) }
t('Integer % 0.0 raises') { sp_fmod(5, 0.0) }
t('Integer % Float') { [sp_fmod(7, 2.5), sp_fmod(-7, 2.5)] }
warm { |i| sp_fdiv2(i * 1.5, i % 4) }
t('Float / Integer 0') { [sp_fdiv2(1.5, 0), sp_fdiv2(-1.5, 0), sp_fdiv2(0.0, 0).nan?] }
t('Float / Integer') { sp_fdiv2(7.5, 2) }
warm { |i| sp_fcmp(i * 0.5, 3.0) }
t('Float comparisons with NaN') { sp_fcmp(Float::NAN, 1.0) + sp_fcmp(1.0, Float::NAN) + sp_fcmp(Float::NAN, Float::NAN) }
t('Float comparisons with -0.0') { sp_fcmp(-0.0, 0.0) }
t('Float comparisons with Infinity') { sp_fcmp(Float::INFINITY, 1.0e308) + sp_fcmp(-Float::INFINITY, -1.0e308) }
t('Float compared with an Integer argument') { sp_fcmp(3.0, 3) + sp_fcmp(2.5, 3) }

# ---------------------------------------------------------------- 11. && and || are values

def sp_and_val(n)
  n > 0 && n
end

def sp_or_val(n)
  n < 0 || n
end

def sp_and_num(n)
  1 && n * 2
end

def sp_or_num(n)
  n || 5
end

def sp_and_ivar(n)
  @sp_flag && n
end

def sp_not_and(a, b)
  !(a > 0 && b > 0)
end

def sp_and_in_if(a, b)
  if a > 0 && b > 0 || a == b
    1
  else
    2
  end
end

puts
puts '--- 11. && and || are values, not booleans ---'
warm { |i| sp_and_val(i - 50) }
t('n > 0 && n') { [sp_and_val(5), sp_and_val(-5), sp_and_val(0)] }
warm { |i| sp_or_val(i - 50) }
t('n < 0 || n') { [sp_or_val(5), sp_or_val(-5), sp_or_val(0)] }
warm { |i| sp_and_num(i) }
t('1 && n * 2') { sp_and_num(21) }
warm { |i| sp_or_num(i) }
t('n || 5') { sp_or_num(7) }
@sp_flag = true
warm { |i| sp_and_ivar(i) }
t('@flag && n, flag true') { sp_and_ivar(3) }
@sp_flag = nil
t('@flag && n, flag nil') { sp_and_ivar(3) }
@sp_flag = false
t('@flag && n, flag false') { sp_and_ivar(3) }
warm { |i| sp_not_and(i % 3 - 1, i % 5 - 2) }
t('!(a > 0 && b > 0)') { [sp_not_and(1, 1), sp_not_and(1, -1), sp_not_and(-1, 1)] }
warm { |i| sp_and_in_if(i % 3 - 1, i % 5 - 2) }
t('&& and || in a condition') { [sp_and_in_if(1, 1), sp_and_in_if(-1, -1), sp_and_in_if(-1, 2)] }

# ---------------------------------------------------------------- 12. evaluation order

def sp_elsif_assign(a)
  if a > 0
    1
  elsif (x = 5) > 3
    2
  end
  x
end

def sp_opassign_order(n)
  x = n
  x += (x = 5)
  x
end

def sp_ivar_opassign_order(n)
  @sp_o = n
  @sp_o += (@sp_o = 5)
end

def sp_unless_order(n)
  unless n > 5
    n * 2
  else
    n - 1
  end
end

puts
puts '--- 12. evaluation order ---'
warm { |i| sp_elsif_assign(i - 50) }
t('a local assigned in an elsif condition') { [sp_elsif_assign(1), sp_elsif_assign(-1)] }
warm { |i| sp_opassign_order(i) }
t('x += (x = 5) reads x first') { sp_opassign_order(10) }
warm { |i| sp_ivar_opassign_order(i) }
t('@x += (@x = 5) reads @x first') { [sp_ivar_opassign_order(10), @sp_o] }
warm { |i| sp_unless_order(i % 10) }
t('unless/else') { [sp_unless_order(3), sp_unless_order(8)] }

# ---------------------------------------------------------------- 13. instance variables

class JitIv
  attr_accessor :a, :b
  def initialize(a, b); @a = a; @b = b; end
  def sum3; @a + @b + @a; end
  def fmul; @a * @b; end
  def bump(n); @a += n; end
  def set_then_div(n); @c = n; n / @b; end
  def div_then_set(n); r = n / @b; @c = r; r; end
  def c; @c; end
  def missing_plus(n); @nope.nil? ? n : 0; end
  def ivar_cond(n); @a ? n : -n; end
end

puts
puts '--- 13. instance variables ---'
jv = JitIv.new(3, 4)
warm { jv.sum3 }
t('@a + @b + @a') { jv.sum3 }
jv.a = 2**40
t('@a grew to Int64') { jv.sum3 }
jv.a = 2**62
t('@a + @b + @a overflows Int64') { jv.sum3 }
jv.a = 2**70
t('@a is a Bignum') { jv.sum3 }
jv.a = 1.5
t('@a is a Float now') { jv.sum3 }
jv.a = nil
t('@a is nil now') { jv.sum3 }
jv.a = 'str'
jv.b = 'ing'
t('@a, @b are Strings now') { jv.sum3 }
jv.a = 3; jv.b = 4
t('back to Integers') { jv.sum3 }
100.times { jv.a = 1.5; jv.sum3 rescue nil; jv.a = 3 }
t('after many deopts') { [jv.sum3, (jv.a = 2.5; jv.sum3)] }
jf = JitIv.new(1.5, 2.0)
warm { jf.fmul }
t('@a * @b on Floats') { jf.fmul }
jf.b = 3
t('@b became an Integer') { jf.fmul }
jb = JitIv.new(1, 1)
warm { |i| jb.bump(1) }
t('@a += n') { [jb.bump(5), jb.a] }
jb.a = 2**62
t('@a += n past Int64') { [jb.bump(2**62), jb.a] }
jd = JitIv.new(1, 2)
warm { |i| jd.set_then_div(i) }
t('ivar write, then a division that may deopt') { [jd.set_then_div(9), jd.c] }
jd.b = 0
t('... by zero: the write happened once') { [(jd.set_then_div(7) rescue $!.class), jd.c] }
jd.b = 2
warm { |i| jd.div_then_set(i) }
t('a division that may deopt, then an ivar write') { [jd.div_then_set(9), jd.c] }
jd.b = 0
t('... by zero: no write') { [(jd.div_then_set(7) rescue $!.class), jd.c] }
warm { |i| jv.missing_plus(i) }
t('an unset instance variable is nil') { jv.missing_plus(4) }
warm { |i| jv.ivar_cond(i) }
t('an instance variable as a condition') { jv.ivar_cond(4) }
jv.a = nil
t('... when nil') { jv.ivar_cond(4) }
jv.a = false
t('... when false') { jv.ivar_cond(4) }
jz = JitIv.new(1, 2)
warm { |i| jz.bump(1) }
jz.freeze
t('@a += n on a frozen object') { [(jz.bump(1) rescue $!.class), jz.a] }

# ---------------------------------------------------------------- 14. attribute readers and writers of self

class JitAttr
  attr_accessor :v, :w
  attr_reader :r
  def initialize; @v = 1; @w = 2.5; @r = 10; end
  def get2; v + v; end
  def getw; self.w * 2.0; end
  def setv(n); self.v = n; v; end
  def incv(n); self.v += n; end
  def getr; r + 1; end
end

class JitAttrSub < JitAttr
  def v; 1000; end
end

puts
puts '--- 14. attribute readers and writers of self ---'
ja = JitAttr.new
warm { ja.get2 }
t('v + v through attr_reader') { ja.get2 }
warm { ja.getw }
t('self.w * 2.0') { ja.getw }
warm { |i| ja.setv(i) }
t('self.v = n') { [ja.setv(77), ja.v] }
warm { |i| ja.incv(1) }
t('self.v += n') { [ja.incv(5), ja.v] }
warm { ja.getr }
t('attr_reader only') { ja.getr }
t('a subclass overriding the reader') { JitAttrSub.new.get2 }
jsing = JitAttr.new
def jsing.v; -1; end
t('a singleton overriding the reader') { jsing.get2 }
t('the original still right') { ja.get2 }
class JitAttr
  def r; @r * 100; end
end
t('reader redefined as a method') { ja.getr }
warm { ja.getr }
t('... and hot again') { ja.getr }
class JitAttr
  attr_reader :r
end
t('... and back to an attr_reader') { ja.getr }
ja.freeze
t('self.v = n on a frozen object') { [(ja.setv(3) rescue $!.class), ja.v] }

# ---------------------------------------------------------------- 15. unary operators and shifts

def sp_neg(n)
  -n
end

def sp_negf(x)
  -x * 2.0
end

def sp_inv(n)
  ~n
end

def sp_shl(a, b)
  a << b
end

def sp_shr(a, b)
  a >> b
end

puts
puts '--- 15. unary operators and shifts ---'
warm { |i| sp_neg(i) }
t('-n') { [sp_neg(5), sp_neg(-5), sp_neg(0)] }
t('-Int32.min is an Int64') { [sp_neg(-2**31), sp_neg(-2**31).class] }
t('-Int64.min is a Bignum') { sp_neg(-2**63) }
t('-Float') { sp_neg(1.5) }
warm { |i| sp_negf(i * 0.5) }
# (-0.0 is left out: IronRuby has no Float#-@, and Numeric#-@ answers 0.0 - x, JIT or not.)
t('-x on a Float') { [sp_negf(1.5), sp_negf(-2.5), sp_negf(1e300)] }
warm { |i| sp_inv(i) }
t('~n') { [sp_inv(0), sp_inv(-1), sp_inv(2**31 - 1), sp_inv(2**40)] }
warm { |i| sp_shl(i, i % 8) }
t('a << b') { [sp_shl(1, 3), sp_shl(1, 31), sp_shl(1, 32), sp_shl(-1, 31), sp_shl(5, -1), sp_shl(-5, -1)] }
t('a << b past Int64') { [sp_shl(1, 63), sp_shl(1, 64), sp_shl(3, 62), sp_shl(-1, 63), sp_shl(0, 100)] }
t('a << b with a huge negative count') { [sp_shl(7, -100), sp_shl(-7, -100)] }
warm { |i| sp_shr(i * 1000, i % 8) }
t('a >> b') { [sp_shr(1000, 3), sp_shr(-1000, 3), sp_shr(-1, 1), sp_shr(7, -2), sp_shr(2**40, 64), sp_shr(-(2**40), 64)] }
t('a >> b with a negative count past Int64') { sp_shr(1, -64) }

# ---------------------------------------------------------------- 16. loops (OSR) with self, ivars and effects

class JitLoop
  attr_accessor :lv
  def initialize; @lv = 1; @acc = 0; end

  def getivar_loop(n)
    sum = 0
    i = 0
    while i < n
      sum += @lv
      sum += @lv
      i += 1
    end
    sum
  end

  def setivar_loop(n)
    i = 0
    while i < n
      @acc = i
      @acc = i
      i += 1
    end
    @acc
  end

  def attr_loop(n)
    sum = 0
    i = 0
    while i < n
      sum += lv
      i += 1
    end
    sum
  end

  def flip_loop(n)
    sum = 0
    i = 0
    while i < n
      @lv = 2.5 if i == 3000
      sum += @lv
      i += 1
    end
    sum
  end

  def write_then_overflow_loop(n)
    sum = 2**62
    i = 0
    while i < n
      @acc = i
      sum += 2**40
      i += 1
    end
    [sum, @acc]
  end

  def obj_slot_loop(n, obj)
    i = 0
    while i < n
      @acc = obj
      i += 1
    end
    @acc
  end
end

def osr_count_down(n)
  k = n
  s = 0
  while k > 0
    s += k & 3
    k -= 1
  end
  s
end

def osr_near_max(n)
  i = 2147483648 - n
  lim = 2147483647
  c = 0
  while i < lim
    c += 1
    i += 1
  end
  [i, c]
end

def osr_assigned_before_increment(n)
  i = 0
  c = 0
  while i < n
    i = i + 0
    c += 1
    i += 1
  end
  c
end

def osr_until(n)
  i = 0
  s = 0
  until i >= n
    s += i
    i += 1
  end
  s
end

def osr_break_next(n)
  i = 0
  s = 0
  while i < n
    i += 1
    next if i % 3 == 0
    break if i > n - 5
    s += i
  end
  [i, s]
end

puts
puts '--- 16. loops with self, instance variables and effects ---'
jl = JitLoop.new
t('sum += @ivar in a loop') { jl.getivar_loop(20_000) }
t('@ivar = i in a loop') { jl.setivar_loop(20_000) }
t('sum += attr_reader in a loop') { jl.attr_loop(20_000) }
t('@ivar changes class mid-loop') { jl.flip_loop(20_000) }
jl.lv = 1
t('an ivar write, then an overflow') { jl.write_then_overflow_loop(20_000) }
t('a boxed local stored in an ivar') { jl.obj_slot_loop(20_000, 'x') }
jfr = JitLoop.new
jfr.freeze
t('@ivar = i on a frozen self') { [(jfr.setivar_loop(20_000) rescue $!.class)] }
t('count down') { osr_count_down(20_000) }
t('counting up to Int32 max') { osr_near_max(10_000) }
t('the counter assigned before its increment') { osr_assigned_before_increment(20_000) }
t('until') { osr_until(20_000) }
t('break and next') { osr_break_next(20_000) }
jl2 = JitLoop.new
class << jl2
  def lv; 7; end
end
t('attr_reader loop on an object whose reader is overridden') { jl2.attr_loop(20_000) }

# A typed local stored more than once is boxed once - and boxed again once it changes.
class JitBox
  attr_reader :a, :b, :c, :d, :e

  def stores(n)
    i = 0
    while i < n
      j = i * 2
      @a = j
      @b = j
      j = i
      @c = j
      i += 1
    end
    [@a, @b, @c]
  end

  def stores_m(i)
    j = i * 3
    @a = j
    @b = j
    j = i
    @c = j
    k = i > 3 ? (@d = j) : 0
    @e = j
    k
  end
end
jbx = JitBox.new
t('a local stored twice, changed, stored again (loop)') { jbx.stores(20_000) }
warm { |i| jbx.stores_m(i) }
t('a local stored twice, changed, stored again (method)') { [jbx.stores_m(5), jbx.a, jbx.b, jbx.c, jbx.d, jbx.e] }
t('... the other arm') { [jbx.stores_m(2), jbx.a, jbx.b, jbx.c, jbx.d, jbx.e] }

# ---------------------------------------------------------------- 17. the new operators redefined

def sp_shl_redef(a, b)
  a << b
end

def sp_neg_redef(n)
  -n
end

def sp_neg_late(n)
  -n
end

puts
puts '--- 17. <<, -@ redefined before and after specialization ---'
warm { |i| sp_shl_redef(i, 2) }
warm { |i| sp_neg_redef(i) }
t('before') { [sp_shl_redef(3, 2), sp_neg_redef(4)] }
class Integer
  alias_method :__jit_matrix_shl, :<<
  alias_method :__jit_matrix_neg, :-@
  def <<(o); o == 2 ? :shl_redefined : __jit_matrix_shl(o); end
  def -@; self == 4 ? :neg_redefined : __jit_matrix_neg; end
end
t('after') { [sp_shl_redef(3, 2), sp_neg_redef(4)] }
warm { |i| sp_neg_late(i) }
t('first specialized after') { sp_neg_late(4) }
class Integer
  alias_method :<<, :__jit_matrix_shl
  alias_method :-@, :__jit_matrix_neg
end
t('restored') { [sp_shl_redef(3, 2), sp_neg_redef(4), sp_neg_late(4)] }

# ---------------------------------------------------------------- 18. arrays

def sp_arr_sum(a)
  s = 0
  i = 0
  while i < a.size
    s += a[i]
    i += 1
  end
  s
end

def sp_arr_fsum(a)
  s = 0.0
  i = 0
  while i < a.length
    s += a[i]
    i += 1
  end
  s
end

def sp_arr_at(a, i)
  a[i]
end

def sp_arr_set(a, i, v)
  a[i] = v
end

def sp_arr_inc(a, i)
  a[i] += 1
end

def sp_arr_scale(a, f)
  i = 0
  while i < a.size
    a[i] *= f
    i += 1
  end
  a
end

def sp_matmul(a, b)
  m = a.length
  n = a[0].length
  p = b[0].length
  c = Array.new(m) { Array.new(p, 0.0) }
  i = 0
  while i < m
    ci = c[i]
    ai = a[i]
    k = 0
    while k < n
      aik = ai[k]
      bk = b[k]
      j = 0
      while j < p
        ci[j] += aik * bk[j]
        j += 1
      end
      k += 1
    end
    i += 1
  end
  c
end

class SubArr < Array
  def [](i); 1000; end
  def size; 3; end
end

puts
puts '--- 18. arrays ---'
ints = (1..3000).to_a
t('sum of an Integer Array in a loop') { sp_arr_sum(ints) }
t('... again') { sp_arr_sum(ints) }
t('... Int64 elements') { sp_arr_sum(ints.map { |x| x * 2**40 }) }
t('... overflowing Int64') { sp_arr_sum(ints.map { |x| x * 2**52 }) }
t('... a nil element') { sp_arr_sum([1, nil, 3] * 1000) }
t('... mixed Integers and Floats') { sp_arr_sum((1..3000).map { |x| x.even? ? x : x + 0.5 }) }
t('... an Array subclass') { sp_arr_sum(SubArr.new([1, 2, 3])) }
t('sum of a Float Array') { sp_arr_fsum((1..3000).map { |x| x * 0.25 }) }
warm { |i| sp_arr_at(ints, i) }
t('a[i]') { [sp_arr_at(ints, 0), sp_arr_at(ints, 2999), sp_arr_at(ints, -1), sp_arr_at(ints, -3000)] }
t('a[i] out of range') { [sp_arr_at(ints, 3000), sp_arr_at(ints, -3001), sp_arr_at([], 0)] }
t('a[i] with an Int64 index') { [sp_arr_at(ints, 2**40), sp_arr_at(ints, -2**40)] }
t('a[i] on a Hash') { sp_arr_at({ 1 => :one }, 1) }
t('a[i] on an Integer') { sp_arr_at(5, 0) }
t('a[i] on a String') { sp_arr_at('hello', 1) }
t('a[i] on an Array subclass') { sp_arr_at(SubArr.new([1, 2]), 0) }
sa = [0] * 10
warm { |i| sp_arr_set(sa, i % 10, i) }
t('a[i] = v') { [sp_arr_set(sa, 3, 77), sa[3], sp_arr_set(sa, -1, 5), sa[9]] }
t('a[i] = v growing the Array') { [sp_arr_set(sa, 12, 1), sa.size, sa[11]] }
t('a[i] = v below -size') { sp_arr_set(sa, -100, 1) }
t('a[i] = v on a frozen Array') { [sp_arr_set([1, 2].freeze, 0, 5)] }
t('a[i] = v on a Hash') { h = {}; sp_arr_set(h, 1, 2); h }
ia = [1, 2, 3]
warm { |i| sp_arr_inc(ia, i % 3) }
t('a[i] += 1') { [sp_arr_inc(ia, 0), ia] }
ia[1] = 2**63 - 1
t('a[i] += 1 past Int64') { [sp_arr_inc(ia, 1), ia[1]] }
ia[2] = 1.5
t('a[i] += 1 on a Float element') { [sp_arr_inc(ia, 2), ia[2]] }
t('a[i] *= f') { sp_arr_scale((1..3000).map(&:to_f), 0.5).last(2) }
t('a[i] *= f, Integer elements') { sp_arr_scale((1..3000).to_a, 2).last(2) }
t('a[i] *= f, a frozen Array') { [(sp_arr_scale((1..3000).to_a.freeze, 2) rescue $!.class)] }
mg = Array.new(30) { |i| Array.new(30) { |j| (i - j) * 0.125 } }
t('matmul') { r = sp_matmul(mg, mg); [r[3][7], r[29][0], r.flatten.sum] }
class Array
  alias_method :__jit_matrix_aref, :[]
  def [](*a); a == [1] ? :aref_redefined : __jit_matrix_aref(*a); end
end
t('Array#[] redefined') { [sp_arr_at(ints, 1), sp_arr_at(ints, 2), sp_arr_sum([1, 2, 3])] }
class Array
  alias_method :[], :__jit_matrix_aref
end
t('Array#[] restored') { [sp_arr_at(ints, 1), sp_arr_sum([1, 2, 3])] }
sing = [5, 6, 7]
def sing.[](i); -1; end
t('a singleton Array#[]') { [sp_arr_at(sing, 0), sp_arr_sum(sing), sp_arr_at(ints, 0)] }

# ---------------------------------------------------------------- 19. multiple assignment

def sp_ifib(n)
  a, b = 0, 1
  i = 0
  while i < n
    a, b = b, a + b
    i += 1
  end
  a
end

def sp_swap(x, y)
  x, y = y, x
  x - y
end

def sp_masgn_value(x)
  r = (a, b = x, x + 1)
  r
end

def sp_masgn_loop(n)
  a = 0
  b = 1.5
  i = 0
  while i < n
    a, b = a + 1, b * 1.0001
    i += 1
  end
  [a, b]
end

puts
puts '--- 19. multiple assignment ---'
warm { |i| sp_ifib(i % 40) }
t('a, b = b, a + b') { [sp_ifib(10), sp_ifib(46), sp_ifib(90), sp_ifib(100)] }
warm { |i| sp_swap(i, i * 3) }
t('x, y = y, x') { [sp_swap(1, 10), sp_swap(2**40, 1), sp_swap(1.5, 2)] }
warm { |i| sp_masgn_value(i) }
t('the value of a multiple assignment') { sp_masgn_value(4) }
t('a, b = in a loop') { sp_masgn_loop(20_000) }

# ---------------------------------------------------------------- 8. Integer#+ redefined

def sp_plus(a, b)
  return a + b
end

def sp_lt(a, b)
  return a < b
end

puts
puts '--- 8. Integer#+ and Integer#< redefined ---'
warm { |i| sp_plus(i, 1) }
warm { |i| sp_lt(i, 50) }
t('plus before') { sp_plus(2, 3) }
t('lt before') { sp_lt(2, 3) }
class Integer
  alias_method :__jit_matrix_plus, :+
  alias_method :__jit_matrix_lt, :<
  def +(o)
    o == 3 ? :plus_redefined : __jit_matrix_plus(o)
  end
  def <(o)
    o == 3 ? :lt_redefined : __jit_matrix_lt(o)
  end
end
t('plus after redefinition') { sp_plus(2, 3) }
t('lt after redefinition') { sp_lt(2, 3) }
warm { |i| sp_plus(i, 1) }
warm { |i| sp_lt(i, 50) }
t('plus after redefinition, hot again') { sp_plus(2, 3) }
t('lt after redefinition, hot again') { sp_lt(2, 3) }
t('fib after redefinition') { sp_fib(12) }
# First turning hot AFTER the redefinition: the operator the body would inline is not
# Integer's built-in one any more.
def no_plus_late(a, b)
  return a + b
end
def no_lt_late(a, b)
  return a < b
end
def no_minus_late(a, b)
  return a - b
end
warm { |i| no_plus_late(i, 1) }
warm { |i| no_lt_late(i, 50) }
t('plus first specialized after redefinition') { no_plus_late(2, 3) }
t('lt first specialized after redefinition') { no_lt_late(2, 3) }
class Float
  alias_method :__jit_matrix_fmul, :*
  def *(o)
    o == 2.0 ? :fmul_redefined : __jit_matrix_fmul(o)
  end
end
def no_fmul_late(a, b)
  return a * b
end
warm { |i| no_fmul_late(i * 0.5, 3.0) }
t('Float#* first specialized after redefinition') { no_fmul_late(1.5, 2.0) }
class Integer
  def -(o)
    :minus_redefined
  end
end
warm { |i| no_minus_late(i, 1) }
t('Integer#- replaced outright') { no_minus_late(9, 1) }
# `!x' is a call of x's #!, not an operator.
def no_not_early(n)
  return !n
end
def no_not_late(n)
  return !n
end
warm { |i| no_not_early(i) }
t('!Integer before') { no_not_early(5) }
class Integer
  def !
    :bang_redefined
  end
end
t('!Integer after redefinition') { no_not_early(5) }
warm { |i| no_not_late(i) }
t('!Integer first specialized after redefinition') { no_not_late(5) }
class Integer
  remove_method :!
end
t('!Integer restored') { [no_not_early(5), no_not_late(5)] }
class Integer
  alias_method :+, :__jit_matrix_plus
  alias_method :<, :__jit_matrix_lt
end
t('plus restored') { sp_plus(2, 3) }
t('plus_late restored') { no_plus_late(2, 3) }
class Float
  alias_method :*, :__jit_matrix_fmul
end

# ---------------------------------------------------------------- 9. refinements (must come last)

def sp_before_refine(n)
  return n + 1
end

puts
puts '--- 9. a refinement appears (must come last: once any refinement exists the JIT stands down) ---'
warm { |i| sp_before_refine(i) }
t('specialized before any refinement') { sp_before_refine(41) }
module JitRefine
  refine Integer do
    def +(o)
      "refined(#{self}, #{o})"
    end
  end
end

# Module#using in a class body is active to the end of that body, and nowhere else.
class JitRefinedUser
  using JitRefine
  def sp_in_refined_scope(n)
    return n + 1
  end
end
jr = JitRefinedUser.new
warm { |i| jr.sp_in_refined_scope(i) }
t('a method defined where + is refined') { jr.sp_in_refined_scope(41) }
t('the one defined before still unrefined') { sp_before_refine(41) }
warm { |i| sp_before_refine(i) }
t('and stays unrefined when hot again') { sp_before_refine(41) }

