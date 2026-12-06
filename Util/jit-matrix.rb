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

# `a && b' / `a || b' as a value is one of the operands, not true/false; as a condition only
# their truth counts.
def sp_and_value(a)
  a && a + 1
end

def sp_and_assigned(a)
  b = a && a * 2
  b
end

def sp_cmp_and_value(a)
  a > 0 && a + 1
end

def sp_cmp_or_value(a)
  a > 0 || a - 1
end

def sp_or_value(a)
  a || 7
end

def sp_float_and_value(a)
  a > 1.0 && a * 2.0
end

def sp_bool_and_or(a)
  (a > 0 && a < 10) || a == -5
end

def sp_and_condition(a)
  if a > 0 && a + 1
    :yes
  else
    :no
  end
end

def sp_or_overflow(a)
  a > 0 && a * a * a
end

def sp_opt_and(a, b = a && a + 1)
  b
end

def sp_opt_or(a, b = (a || 7))
  b
end

def sp_opt_cmp_and(a, b = (a > 0 && a))
  b
end

def sp_kw_and(a, k: a && a * 3)
  k
end

puts
puts '--- 2b. && and || keep the operand ---'
warm { |i| sp_and_value(i); sp_and_assigned(i); sp_cmp_and_value(i - 60); sp_cmp_or_value(i - 60); sp_or_value(i) }
t('n && n + 1') { [sp_and_value(1), sp_and_value(2**62)] }
t('b = n && n * 2') { sp_and_assigned(3) }
t('n > 0 && n + 1') { [sp_cmp_and_value(4), sp_cmp_and_value(-4)] }
t('n > 0 || n - 1') { [sp_cmp_or_value(4), sp_cmp_or_value(-4)] }
t('n || 7') { [sp_or_value(4), sp_or_value(nil), sp_or_value(false)] }
warm { |i| sp_float_and_value(i * 0.1); sp_bool_and_or(i - 60); sp_and_condition(i - 60); sp_or_overflow(i - 60) }
t('x > 1.0 && x * 2.0') { [sp_float_and_value(1.5), sp_float_and_value(0.5)] }
t('(a && b) || c on Bools') { [-5, 0, 5, 50].map { |v| sp_bool_and_or(v) } }
t('&& as a condition') { [sp_and_condition(3), sp_and_condition(-3)] }
t('&& with an overflowing right operand') { [sp_or_overflow(2**30), sp_or_overflow(-1), sp_or_overflow(2**20), sp_or_overflow(3)] }
warm { |i| sp_opt_and(i); sp_opt_or(i); sp_opt_cmp_and(i - 60); sp_kw_and(i) }
t('optional default n && n + 1') { [sp_opt_and(1), sp_opt_and(1, :given), sp_opt_and(nil)] }
t('optional default (n || 7)') { [sp_opt_or(1), sp_opt_or(nil), sp_opt_or(false, 2)] }
t('optional default (n > 0 && n)') { [sp_opt_cmp_and(5), sp_opt_cmp_and(-5)] }
t('keyword default n && n * 3') { [sp_kw_and(2), sp_kw_and(2, k: 0), sp_kw_and(nil)] }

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

# ---------------------------------------------------------------- 3b. deopting entries, large bodies

def sp_always_deopts(n)
  # out of Int64 for every n but 0, so the entry deopts until it is retired
  x = n * 65536
  x = x * 65536
  x * 65536 * 65536
end

def sp_rarely_deopts(n)
  # out of Int64 only for n > 2097151
  n * n * n
end

# A body far past the old 400-node limit.
eval("def sp_big(x)\n  s = x\n" + (0...120).map { |i| "  s = s + (s / 7) - #{i}\n" }.join + "  s\nend")

puts
puts '--- 3b. an entry that keeps deopting, one that rarely does, a large body ---'
warm { |i| sp_always_deopts(i) }
warm { |i| sp_always_deopts(i) }
t('always-deopting entry, after many deopts') { sp_always_deopts(3) }
t('always-deopting entry, the one value that fits') { sp_always_deopts(0) }
t('always-deopting entry, negative') { sp_always_deopts(-5) }
r = 0
warm { |i| r ^= sp_rarely_deopts(i == 100 || i == 110 ? 3_000_000 + i : i) }
t('rarely-deopting entry, mixed results') { r }
t('rarely-deopting entry, small') { sp_rarely_deopts(1000) }
t('rarely-deopting entry, out of Int64') { sp_rarely_deopts(2_097_152) }
warm { |i| sp_big(i) }
t('big body, small') { sp_big(1000) }
t('big body, out of Int64') { sp_big(2**60) }
t('big body, Bignum argument') { sp_big(2**70) }
t('big body, Float argument') { sp_big(1.5) }

# ---------------------------------------------------------------- 3c. a retired entry tried again, threads

def sp_phase(x)
  # out of Int64 for x >= 2**40: the entry is retired while setup passes such values, and tried
  # again once the calls with small ones have gone on for a while
  a = x * 3 + 1
  b = a * 5 - x
  c = b * 7 + a
  d = c - b * 2
  d * 4096 + a
end

def sp_threads(n)
  # specialized by whichever of several threads reaches the threshold first
  n * n * n * n
end

puts
puts '--- 3c. a retired entry tried again; threads warming one method ---'
r = 0
200.times { |i| r ^= sp_phase(2**60 + i) }
t('phase 1: every call out of Int64') { r }
r = 0
i = 0
while i < 300_000
  r += sp_phase(i & 1023)
  i += 1
end
t('phase 2: 300k small calls') { r }
def sp_phase_bump; 1; end
sp_phase_bump
def sp_phase_bump; 2; end   # a method table change: the entry tried again is stale now
t('after a method table change') { [sp_phase(5), sp_phase(2**50)] }
r = 0
warm { |k| r += sp_phase(k) }
t('specialized again') { r }
t('out of Int64 again') { sp_phase(2**62) }
r = 0
200.times { |k| r ^= sp_phase(k.even? ? 2**61 + k : k) }
t('phases mixed') { r }
ths = (0...6).map { |k| Thread.new { s = 0; 3000.times { |j| s ^= sp_threads(k * 1_000_000 + j) }; s } }
t('threads, results') { ths.map(&:value) }
ths = (0...6).map { |k| Thread.new { s = 0; 3000.times { |j| s += sp_threads(j & 255) }; s } }
t('threads, small results') { ths.map(&:value) }

# ---------------------------------------------------------------- 3d. deopting now and then: windows, probes

def sp_sometimes(x)
  # out of Int64 for x >= 2**40: deopting on some calls, the entry has its deopts timed, the
  # generic body timed in a probe, and is kept or retired by what they cost
  a = x * 7 + 3
  a * 4096 * 4096 + x
end

def sp_kw_sometimes(a, k: 3)
  # the same through a keyword method's direct entry
  a * k * 65536 * 65536
end

def sp_div_sometimes(a, b)
  # a zero divisor deopts, and the generic body re-run then raises
  a * 3 + a / b
end

puts
puts '--- 3d. deopting now and then: windows, probes, threads ---'
[2, 5, 9, 33].each do |k|
  r = 0
  i = 0
  while i < 20_000
    r += sp_sometimes(i % k == 0 ? 2**41 + i : i)
    i += 1
  end
  t("1 call in #{k} out of Int64") { r }
end
t('then small') { sp_sometimes(12345) }
t('then out of Int64') { sp_sometimes(2**50) }
ths = (0...4).map { |k| Thread.new { s = 0; 20_000.times { |j| s += sp_sometimes(j % (k + 2) == 0 ? 2**42 + j : j) }; s } }
t('threads deopting at different rates') { ths.map(&:value) }
r = 0
i = 0
while i < 20_000
  r += sp_kw_sometimes(i, k: (i % 4 == 0 ? 2**30 : 3))
  i += 1
end
t('keyword method, 1 call in 4 out of Int64') { r }
t('keyword method, default') { sp_kw_sometimes(7) }
t('keyword method, out of Int64') { sp_kw_sometimes(2**20, k: 2**20) }
r = 0
errors = 0
i = 0
while i < 20_000
  begin
    r += sp_div_sometimes(i, i % 3 == 0 ? 0 : 7)
  rescue ZeroDivisionError
    errors += 1
  end
  i += 1
end
t('zero divisor on 1 call in 3') { [r, errors] }
t('zero divisor, then fine') { sp_div_sometimes(100, 7) }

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

# Float#% by a zero (0.0, -0.0, an Integer 0) raises ZeroDivisionError whatever the receiver
# (flodivmod); IEEE fmod answers NaN, which the typed body returned until it deopted on it
def sp_fmod(a, b)
  return a % b
end

def sp_imod_f(a, b)
  return a % b
end

def sp_fmod_after_effect(a, b)
  @fmod_calls = (@fmod_calls || 0) + 1
  return a % b
end

def sp_fmod_loop(n, d)
  s = 0.0
  i = 0
  while i < n
    s += (i * 1.5) % d
    i += 1
  end
  s
end

warm { |i| sp_fmod(i * 0.37 + 1.0, (i % 13) + 0.5) }
t('Float % 0.0') { sp_fmod(1.5, 0.0) }
t('Float % -0.0') { sp_fmod(1.5, -0.0) }
t('0.0 % 0.0') { sp_fmod(0.0, 0.0) }
t('-0.0 % 0.0') { sp_fmod(-0.0, 0.0) }
t('NaN % 0.0') { sp_fmod(Float::NAN, 0.0) }
t('Infinity % 0.0') { sp_fmod(Float::INFINITY, 0.0) }
t('Float % Integer 0') { sp_fmod(1.5, 0) }
t('Float % NaN is NaN') { sp_fmod(1.5, Float::NAN).nan? }
t('Float % Infinity') { [sp_fmod(1.5, Float::INFINITY), sp_fmod(-1.5, Float::INFINITY), sp_fmod(1.5, -Float::INFINITY)] }
t('Float % 0.0, then fine') { [(sp_fmod(2.5, 0.0) rescue $!.class), sp_fmod(7.5, 2.0), sp_fmod(-7.5, 2.0)] }
warm { |i| sp_imod_f(i * 7 + 1, (i % 5) + 0.5) }
t('Integer % 0.0') { sp_imod_f(5, 0.0) }
t('Integer % -0.0') { sp_imod_f(5, -0.0) }
warm { |i| sp_fmod_after_effect(i * 0.5, (i % 7) + 1.5) }
t('Float % 0.0 after an effect') { [(sp_fmod_after_effect(1.5, 0.0) rescue $!.class), @fmod_calls] }
warm { |i| sp_fmod_loop(50, (i % 3) + 1.0) }
t('Float % 0.0 in a while loop') { sp_fmod_loop(200, 0.0) }
t('Float % 0.0 in a while loop, then fine') { [(sp_fmod_loop(200, 0.0) rescue $!.class), sp_fmod_loop(200, 7.0)] }
# the same in a loop compiled on stack (OSR): the zero divisor arrives after the loop is specialized
def osr_fmod(d)
  s = 0.0
  i = 0
  while i < 200_000
    s += (i * 1.5) % (i < 150_000 ? 7.0 : d)
    i += 1
  end
  s
end
t('OSR: Float % 0.0') { osr_fmod(0.0) }
t('OSR: Float % -0.0') { osr_fmod(-0.0) }
t('OSR: Float % 3.0') { osr_fmod(3.0) }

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

# ---------------------------------------------------------------- 8b. keyword parameters

# Like t, but an ArgumentError's message is part of the answer: a keyword method's entry hands
# every call the prologue would complain about to the generic body, and the wording of the
# complaint is what shows that it did. (The few probes that use t instead are arity errors
# IronRuby words differently from CRuby with the JIT off as well: MRI appends the required
# keywords to them.)
def kt(label)
  print label.ljust(56), ' => '
  begin
    v = yield
    puts "#{v.inspect} (#{v.class})"
  rescue ArgumentError => e
    puts "ArgumentError: #{e.message}"
  rescue Exception => e
    puts e.class
  end
end

def sp_kw_add(left:, right:)
  left + right
end

def sp_kw_opt(a: 1, b: 2.5)
  a * b
end

def sp_kw_mixed(x, k:, j: 10)
  x - k * j
end

def sp_kw_obj(a, k: nil)
  k
end

def sp_kw_ret(n:, m: 0)
  return 0 if n < m
  n * 2
end

def sp_kw_assign(a:, b: 1)
  a = a + b
  a * 2
end

def no_kw_rest(a:, **rest)
  a + rest.size
end

def sp_kw_default_expr(a:, b: a + 1)
  a + b
end

def no_kw_default_string(a:, b: "s")
  a
end

puts
puts '--- 8b. keyword parameters ---'
warm { |i| sp_kw_add(left: i, right: 1) }
kt('kw add') { sp_kw_add(left: 2, right: 3) }
kt('kw add, keywords in the other order') { sp_kw_add(right: 3, left: 20) }
kt('kw add Int32 max + 1') { sp_kw_add(left: 2**31 - 1, right: 1) }
kt('kw add Int64 max + 1') { sp_kw_add(left: 2**63 - 1, right: 1) }
kt('kw add Float') { sp_kw_add(left: 1.5, right: 1) }
kt('kw add String') { sp_kw_add(left: 'a', right: 'b') }
kt('kw add nil') { sp_kw_add(left: nil, right: 1) }
kt('kw add missing one') { sp_kw_add(left: 1) }
kt('kw add missing both') { sp_kw_add }
kt('kw add unknown') { sp_kw_add(left: 1, right: 2, up: 3) }
kt('kw add two unknown') { sp_kw_add(left: 1, right: 2, up: 3, down: 4) }
kt('kw add missing and unknown') { sp_kw_add(left: 1, up: 3) }
kt('kw add positional Hash') { sp_kw_add({ left: 1, right: 2 }) rescue $!.class }
kt('kw add String key') { sp_kw_add(left: 1, right: 2, 'x' => 3) }
kt('kw add **hash') { h = { left: 4, right: 5 }; [sp_kw_add(**h), h] }
kt('kw add **hash + literal') { h = { left: 4 }; [sp_kw_add(**h, right: 6), h] }
kt('kw add **{} extra') { sp_kw_add(left: 1, right: 2, **{}) }
kt('kw add **hash with a default proc') { h = Hash.new { 99 }; h[:left] = 1; sp_kw_add(**h, right: 2) }
kt('kw add via send') { send(:sp_kw_add, left: 7, right: 8) }
kt('kw add via Method#call') { method(:sp_kw_add).call(left: 7, right: 9) }
kt('kw add via public_send splat') { a = [{ left: 1, right: 1 }]; sp_kw_add(*a) rescue $!.class }
warm { |i| sp_kw_add(left: i * 0.5, right: 0.25) }
kt('kw add re-profiled on Float') { sp_kw_add(left: 1.5, right: 0.25) }
kt('kw add re-profiled on Float, Integer') { sp_kw_add(left: 1, right: 2) }

warm { |i| sp_kw_opt(a: i) }
kt('kw opt none') { sp_kw_opt }
kt('kw opt a') { sp_kw_opt(a: 4) }
kt('kw opt b') { sp_kw_opt(b: 3) }
kt('kw opt both') { sp_kw_opt(b: 2, a: 7) }
kt('kw opt a Float') { sp_kw_opt(a: 0.5) }
kt('kw opt a nil') { sp_kw_opt(a: nil) }
kt('kw opt unknown') { sp_kw_opt(c: 1) }
kt('kw opt positional') { sp_kw_opt(1) }
kt('kw opt positional Hash') { sp_kw_opt({ a: 1 }) }
kt('kw opt nil') { sp_kw_opt(nil) }
warm { |i| sp_kw_opt }
kt('kw opt hot without keywords') { sp_kw_opt }
kt('kw opt hot without keywords, given one') { sp_kw_opt(b: 4) }

warm { |i| sp_kw_mixed(i, k: 2) }
kt('kw mixed') { sp_kw_mixed(5, k: 1) }
kt('kw mixed with optional') { sp_kw_mixed(5, k: 1, j: 2) }
t('kw mixed missing positional') { sp_kw_mixed(k: 1) }
kt('kw mixed missing keyword') { sp_kw_mixed(5) }
t('kw mixed extra positional') { sp_kw_mixed(5, 6, k: 1) }
t('kw mixed positional Hash') { sp_kw_mixed(5, { k: 1 }) }
t('kw mixed nil for the keywords') { sp_kw_mixed(5, nil) }
kt('kw mixed overflow') { sp_kw_mixed(-2**62, k: 2**62, j: 2) }

warm { |i| sp_kw_obj('x', k: i) }
kt('kw obj') { sp_kw_obj('y', k: 5) }
kt('kw obj no keyword') { sp_kw_obj('y') }
kt('kw obj string-keyed hash') { sp_kw_obj('a' => 1) }
kt('kw obj hash and keyword') { sp_kw_obj({ 'a' => 1 }, k: 2) }

warm { |i| sp_kw_ret(n: i - 60) }
kt('kw return') { [sp_kw_ret(n: -1), sp_kw_ret(n: 4), sp_kw_ret(n: 4, m: 5)] }
warm { |i| sp_kw_assign(a: i) }
kt('kw local reassigned') { [sp_kw_assign(a: 3), sp_kw_assign(a: 3, b: 4)] }

warm { |i| no_kw_rest(a: i, z: 1) }
kt('kw **rest') { [no_kw_rest(a: 1), no_kw_rest(a: 1, b: 2, c: 3)] }
warm { |i| sp_kw_default_expr(a: i) }
kt('kw default reads a parameter') { [sp_kw_default_expr(a: 1), sp_kw_default_expr(a: 1, b: 5)] }
warm { |i| no_kw_default_string(a: i) }
kt('kw String default') { no_kw_default_string(a: 1) }

# Keyword defaults the typed body evaluates itself, in declaration order.
def sp_kw_sym(a, mode: :fast)
  mode
end

def sp_kw_list(x:, list: [x])
  list
end

def sp_kw_chain(a:, b: a * 2, c: b + 1)
  a + b + c
end

def sp_kw_ivar_default(x:, y: @kw_default)
  y
end

def sp_kw_seen(a:, b: (@kw_seen = a))
  b
end

def sp_kw_square(a:, b: a * a)
  b
end

def sp_kw_div(a:, b: 10 / a)
  b
end

def no_kw_assign_default(a:, b: (t = a), c: 1)
  [b, c, t]
end

warm { |i| sp_kw_sym(i) }
kt('kw Symbol default') { [sp_kw_sym(1), sp_kw_sym(1, mode: :slow), sp_kw_sym(1).equal?(:fast)] }
warm { |i| sp_kw_list(x: i) }
kt('kw Array default') { [sp_kw_list(x: 1), sp_kw_list(x: 1, list: 2)] }
kt('kw Array default is a new Array each time') { sp_kw_list(x: 1).equal?(sp_kw_list(x: 1)) }
warm { |i| sp_kw_chain(a: i); sp_kw_chain(a: i, c: 1) }
kt('kw chain') { [sp_kw_chain(a: 1), sp_kw_chain(a: 1, b: 5), sp_kw_chain(a: 1, c: 7), sp_kw_chain(a: 1, b: 5, c: 7)] }
kt('kw chain, Float b') { sp_kw_chain(a: 1, b: 0.5) }
kt('kw chain, String a') { sp_kw_chain(a: 'x') }
kt('kw chain, overflow') { sp_kw_chain(a: 2**62) }
kt('kw chain, unknown') { sp_kw_chain(a: 1, d: 2) }
kt('kw chain, missing') { sp_kw_chain(b: 1) }
warm { |i| sp_kw_ivar_default(x: i) }
kt('kw ivar default, unset') { sp_kw_ivar_default(x: 1) }
@kw_default = :set
kt('kw ivar default, set') { [sp_kw_ivar_default(x: 1), sp_kw_ivar_default(x: 1, y: 2)] }
warm { |i| sp_kw_seen(a: i) }
kt('kw default writes an ivar') { [sp_kw_seen(a: 7), @kw_seen, sp_kw_seen(a: 8, b: 9), @kw_seen] }
warm { |i| sp_kw_square(a: i) }
kt('kw default overflows') { [sp_kw_square(a: 3), sp_kw_square(a: 2**40), sp_kw_square(a: 2**40, b: 1)] }
warm { |i| sp_kw_div(a: i + 1) }
kt('kw default divides by zero') { sp_kw_div(a: 0) }
kt('kw default divides, given') { sp_kw_div(a: 0, b: 1) }
warm { |i| no_kw_assign_default(a: i) }
kt('kw default assigns a local') { [no_kw_assign_default(a: 1), no_kw_assign_default(a: 1, b: 2)] }

# A keyword initializer: an instance variable store is a typed body too.
class KwIvars
  def initialize(x:, y: 0)
    @x = x
    @y = y
  end

  def pair
    [@x, @y]
  end
end
class KwIvarsSub < KwIvars
  def initialize(x:, z: 5)
    super(x: x, y: z)
  end
end

warm { |i| KwIvars.new(x: i) }
kt('kw initialize') { KwIvars.new(x: 1, y: 2).pair }
kt('kw initialize with the default') { KwIvars.new(x: 1).pair }
kt('kw initialize with Float and String') { KwIvars.new(x: 1.5, y: 'b').pair }
kt('kw initialize missing') { KwIvars.new(y: 1) }
kt('kw initialize unknown') { KwIvars.new(x: 1, w: 1) }
kt('kw initialize of a frozen object') { o = KwIvars.new(x: 1).freeze; o.send(:initialize, x: 2) }
kt('kw initialize via super') { KwIvarsSub.new(x: 3).pair }

# A receiverless keyword call goes straight into the specialized body when it can
# (JitKeywordCall): what it resolves to has to follow the receiver's class.
class KwCaller
  def sp_kw_scale(x, by: 2)
    x * by
  end
  private :sp_kw_scale

  def go(x)
    sp_kw_scale(x, by: 3)
  end

  def go_missing(x)
    sp_kw_not_here(x, by: 3)
  end

  def method_missing(name, *args, **kw)
    [name, args, kw]
  end
end
class KwCallerSub < KwCaller
  def sp_kw_scale(x, by: 2)
    [:sub, x, by]
  end
end

kc = KwCaller.new
warm { |i| kc.go(i) }
kt('kw call into a private method') { kc.go(5) }
kt('kw call, a Float') { kc.go(0.5) }
kt('kw call, overflow') { kc.go(2**62) }
kt('kw call, a String') { kc.go('ab') }
kt('kw call, overridden in a subclass') { KwCallerSub.new.go(5) }
kt('kw call, the superclass again') { kc.go(5) }
kt('kw call to method_missing') { kc.go_missing(1) }
def kc.sp_kw_scale(x, by: 2)
  :singleton
end
kt('kw call, a singleton method') { kc.go(5) }
kt('kw call, another instance') { KwCaller.new.go(5) }

# ... and leaving out a keyword whose default the typed body evaluates
class KwDefaultCaller
  def sp_kw_two(x, a: 1, b: a + x)
    x * a - b
  end

  def go(x)
    sp_kw_two(x, a: 5)
  end

  def go_both(x)
    sp_kw_two(x, b: 2, a: 3)
  end
end
kd = KwDefaultCaller.new
warm { |i| kd.go(i); kd.go_both(i) }
kt('kw call leaving out an expression default') { [kd.go(4), kd.go_both(4)] }
kt('kw call leaving out an expression default, Float') { kd.go(0.5) }
kt('kw call leaving out an expression default, overflow') { kd.go(2**61) }

# A keyword call with an explicit receiver goes direct only to a public method.
class KwTarget
  def sp_kw_pub(x, by: 2)
    x * by
  end

  def sp_kw_priv(x, by: 2)
    x * by
  end
  private :sp_kw_priv

  def sp_kw_prot(x, by: 2)
    x * by
  end
  protected :sp_kw_prot

  def call_prot(o, x)
    o.sp_kw_prot(x, by: 3)
  end
end
class KwTargetSub < KwTarget
  def sp_kw_pub(x, by: 2)
    [:sub, x, by]
  end
end
class KwGhost
  def method_missing(name, *args, **kw)
    [name, args, kw]
  end
end
def kw_recv_call(o, x)
  o.sp_kw_pub(x, by: 3)
end
def kw_recv_priv(o, x)
  o.sp_kw_priv(x, by: 3)
end
def kw_recv_prot(o, x)
  o.sp_kw_prot(x, by: 3)
end
def kw_recv_safe(o, x)
  o&.sp_kw_pub(x, by: 3)
end
$kw_order = []
def kw_recv_order(o)
  ($kw_order << :recv; o).sp_kw_pub(($kw_order << :arg; 4), by: ($kw_order << :kw; 5))
end
kr = KwTarget.new
warm { |i| kw_recv_call(kr, i); kw_recv_safe(kr, i) }
kt('kw receiver call') { kw_recv_call(kr, 5) }
kt('kw receiver call, Float') { kw_recv_call(kr, 0.5) }
kt('kw receiver call, overflow') { kw_recv_call(kr, 2**62) }
kt('kw receiver call, a String') { kw_recv_call(kr, 'ab') }
kt('kw receiver call, a subclass') { kw_recv_call(KwTargetSub.new, 5) }
kt('kw receiver call, the class again') { kw_recv_call(kr, 5) }
kt('kw receiver call to method_missing') { kw_recv_call(KwGhost.new, 5) }
kt('kw receiver call on nil') { kw_recv_call(nil, 5) }
kt('kw receiver safe call') { [kw_recv_safe(kr, 5), kw_recv_safe(nil, 5)] }
warm { |i| kr.send(:sp_kw_priv, i, by: 1); kr.call_prot(kr, i) }
kt('kw receiver call, private') { kw_recv_priv(kr, 5) }
kt('kw receiver call, protected from outside') { kw_recv_prot(kr, 5) }
kt('kw receiver call, protected from inside') { kr.call_prot(KwTarget.new, 5) }
warm { |i| kw_recv_order(kr) }
$kw_order = []
kt('kw receiver call, evaluation order') { [kw_recv_order(kr), $kw_order] }
$kw_order = []
kt('kw receiver call, evaluation order on overflow') { [kw_recv_order(Class.new(KwTarget) { def sp_kw_pub(x, by: 2) = x * by * 2**62 }.new), $kw_order] }
def kr.sp_kw_pub(x, by: 2)
  :singleton
end
kt('kw receiver call, a singleton method') { kw_recv_call(kr, 5) }
class KwTarget
  def sp_kw_pub(x, by: 2)
    x - by
  end
end
kt('kw receiver call, redefined') { kw_recv_call(KwTarget.new, 5) }

# `private :m' (or protected) in a subclass, a singleton class or an including class hides an
# inherited public m from a receiver call - the direct one too, once m is specialized - and
# `public :m' there shows an inherited private one.
class KwHidePriv < KwTarget; private :sp_kw_pub; end
class KwHideProt < KwTarget; protected :sp_kw_pub; end
class KwShowPub < KwTarget; public :sp_kw_priv; end
kw_hidden = KwTarget.new
class << kw_hidden; private :sp_kw_pub; end
def kw_hide_priv(o, x) = o.sp_kw_pub(x, by: 3)
def kw_hide_prot(o, x) = o.sp_kw_pub(x, by: 3)
def kw_hide_single(o, x) = o.sp_kw_pub(x, by: 3)
def kw_show_pub(o, x) = o.sp_kw_priv(x, by: 3)
kw_open = KwTarget.new
warm { |i| kw_hide_priv(kw_open, i); kw_hide_prot(kw_open, i); kw_hide_single(kw_open, i); kw_show_pub(KwShowPub.new, i) }
kt('kw receiver call, made private in a subclass') { kw_hide_priv(KwHidePriv.new, 5) }
kt('kw receiver call, made protected in a subclass') { kw_hide_prot(KwHideProt.new, 5) }
kt('kw receiver call, made private in a singleton class') { kw_hide_single(kw_hidden, 5) }
kt('kw receiver call, made public in a subclass') { kw_show_pub(KwShowPub.new, 5) }
kt('kw receiver call, the public one again') { [kw_hide_priv(kw_open, 5), kw_hide_single(kw_open, 5)] }
class KwFactory
  def self.sp_kw_build(x, by: 2)
    x * by
  end
end
class KwFactorySub < KwFactory; private_class_method :sp_kw_build; end
def kw_build(c, x)
  c.sp_kw_build(x, by: 3)
end
warm { |i| kw_build(KwFactory, i) }
kt('kw receiver call, private_class_method in a subclass') { kw_build(KwFactorySub, 5) }
kt('kw receiver call, the class method again') { kw_build(KwFactory, 5) }
module KwApi
  def sp_kw_api(x, by: 2)
    x * by
  end
end
class KwApiOpen; include KwApi; end
class KwApiHidden; include KwApi; private :sp_kw_api; end
def kw_api(o, x)
  o.sp_kw_api(x, by: 3)
end
warm { |i| kw_api(KwApiOpen.new, i) }
kt('kw receiver call, module method made private') { kw_api(KwApiHidden.new, 5) }
kt('kw receiver call, module method still public') { kw_api(KwApiOpen.new, 5) }

# A site whose callee has no direct entry - a library method, a Ruby method the JIT does not
# take - stops trying after a few calls. Whatever it meets after that it still calls the
# ordinary way: another class's method, the callee redefined into one the JIT takes.
def kw_recv_round(o)
  o.round(half: :even)
end
class KwRounder
  def round(half: :up)
    [:rounder, half]
  end
end
warm { |i| kw_recv_round(2.5) }
kt('kw receiver call into a library method') { kw_recv_round(2.5) }
kt('kw receiver call, then a Ruby method') { kw_recv_round(KwRounder.new) }
kt('kw receiver call, then library methods again') { [kw_recv_round(3.5), kw_recv_round(Rational(5, 2))] }
class KwDeclined
  def no_kw_str(x, by: 2)
    "#{x}" * by
  end
end
def kw_recv_declined(o, x)
  o.no_kw_str(x, by: 2)
end
kd = KwDeclined.new
warm { |i| kw_recv_declined(kd, i) }
kt('kw receiver call, declined method') { kw_recv_declined(kd, 5) }
kt('kw receiver call, declined method, a String') { kw_recv_declined(kd, 'ab') }
class KwDeclined
  def no_kw_str(x, by: 2)
    x * by
  end
end
warm { |i| kw_recv_declined(kd, i) }
kt('kw receiver call, declined method redefined') { kw_recv_declined(kd, 5) }
kt('kw receiver call, declined method redefined, Float') { kw_recv_declined(kd, 0.5) }
kt('kw receiver call, declined method redefined, overflow') { kw_recv_declined(kd, 2**62) }
# A callee whose entry deopts until it is retired: while it cools down it has no direct entry,
# and the receiver site waits for it to come back rather than going quiet (JitStub.IsCooling).
class KwCooling
  def sp_kw_cool(x, by: 3)
    x * by * x * by
  end
end
def kw_recv_cool(o, x)
  o.sp_kw_cool(x, by: 3)
end
kc = KwCooling.new
warm { |i| kw_recv_cool(kc, i) }
r = 0
20.times { |j| warm { |i| r += kw_recv_cool(kc, 2_000_000_000 + 120 * j + i) } }
kt('kw receiver call, callee retired for deopting') { r }
r = 0
20.times { warm { |i| r += kw_recv_cool(kc, i) } }
kt('kw receiver call, callee tried again') { [r, kw_recv_cool(kc, 5), kc.sp_kw_cool(5, by: 2), kc.sp_kw_cool(5)] }

def sp_kw_add(left:, right:)
  left - right
end
kt('kw add redefined') { sp_kw_add(left: 2, right: 3) }
warm { |i| sp_kw_add(left: i, right: 1) }
kt('kw add redefined, hot again') { sp_kw_add(left: 2, right: 3) }
def sp_kw_add(left:, right: 100)
  left + right
end
kt('kw add redefined with a default') { sp_kw_add(left: 2) }

# ---------------------------------------------------------------- 8c. optional parameters

# A default that is not a nil/true/false/Integer/Float literal: one typed body per number of
# optional arguments a call passes, each evaluating the omitted defaults itself, in order.
def sp_opt_param(a, b = a)
  a + b
end

def sp_opt_chain(a, b = a + 1, c = b * 2)
  a + b + c
end

def sp_opt_sym(a, mode = :fast)
  mode
end

def sp_opt_array(a, b = [a])
  b
end

def sp_opt_ivar(a, b = @opt_default)
  b
end

def sp_opt_ivar_write(a, b = (@opt_seen = a))
  b
end

def sp_opt_square(a, b = a * a)
  b
end

def sp_opt_rec(n, acc = 0)
  return acc if n == 0
  sp_opt_rec(n - 1, acc + n)
end

def sp_opt_div(a, b = 10 / a)
  b
end

def no_opt_self(a, b = b)
  b
end

class OptInit
  def initialize(x, y = x, z = :none)
    @x = x
    @y = y
    @z = z
  end

  def triple
    [@x, @y, @z]
  end
end

puts
puts '--- 8c. optional parameters ---'
warm { |i| sp_opt_param(i); sp_opt_param(i, 1) }
t('opt default reads a parameter') { [sp_opt_param(3), sp_opt_param(3, 4)] }
t('opt default, Float') { [sp_opt_param(1.5), sp_opt_param(1.5, 2)] }
t('opt default, String') { [sp_opt_param('a'), sp_opt_param('a', 'b')] }
t('opt default, overflow') { sp_opt_param(2**62) }
t('opt default, too many') { sp_opt_param(1, 2, 3) }
t('opt default, too few') { sp_opt_param }
warm { |i| sp_opt_chain(i); sp_opt_chain(i, 2); sp_opt_chain(i, 2, 3) }
t('opt chain') { [sp_opt_chain(1), sp_opt_chain(1, 5), sp_opt_chain(1, 5, 7)] }
t('opt chain, Float in the middle') { sp_opt_chain(1, 0.5) }
warm { |i| sp_opt_sym(i) }
t('opt Symbol default') { [sp_opt_sym(1), sp_opt_sym(1, :slow), sp_opt_sym(1).equal?(:fast)] }
warm { |i| sp_opt_array(i) }
t('opt Array default') { [sp_opt_array(1), sp_opt_array(1, 2)] }
t('opt Array default is a new Array each time') { sp_opt_array(1).equal?(sp_opt_array(1)) }
warm { |i| sp_opt_ivar(i) }
t('opt ivar default, unset') { sp_opt_ivar(1) }
@opt_default = 42
t('opt ivar default, set') { [sp_opt_ivar(1), sp_opt_ivar(1, 2)] }
warm { |i| sp_opt_ivar_write(i) }
t('opt default writes an ivar') { [sp_opt_ivar_write(7), @opt_seen, sp_opt_ivar_write(8, 9), @opt_seen] }
warm { |i| sp_opt_square(i) }
t('opt default overflows') { [sp_opt_square(3), sp_opt_square(2**40), sp_opt_square(2**40, 1)] }
warm { |i| sp_opt_rec(i % 20); sp_opt_rec(i % 20, 1) }
t('opt self-recursion') { [sp_opt_rec(10), sp_opt_rec(10, 5), sp_opt_rec(100)] }
warm { |i| sp_opt_div(i + 1) }
t('opt default divides by zero') { sp_opt_div(0) }
t('opt default divides, given') { sp_opt_div(0, 1) }
warm { |i| no_opt_self(i) }
t('opt default reads itself') { [no_opt_self(1), no_opt_self(1, 2)] }
warm { |i| OptInit.new(i); OptInit.new(i, 2); OptInit.new(i, 2, 3) }
t('opt initialize') { [OptInit.new(1).triple, OptInit.new(1, 2).triple, OptInit.new(1, 2, 3).triple] }
t('opt initialize of a frozen object') { o = OptInit.new(1).freeze; o.send(:initialize, 5) }
def sp_opt_param(a, b = a * 10)
  a - b
end
t('opt redefined') { [sp_opt_param(3), sp_opt_param(3, 1)] }
warm { |i| sp_opt_param(i) }
t('opt redefined, hot again') { [sp_opt_param(3), sp_opt_param(3, 1)] }
class OptInitSub < OptInit
  def initialize(x, y = x + 100)
    super
  end
end
warm { |i| OptInitSub.new(i) }
t('opt zsuper passes the defaulted value') { [OptInitSub.new(1).triple, OptInitSub.new(1, 2).triple] }

# Per-count bodies are one specialization (JitStub.Specialization): their deopts count towards
# retiring the entry, and the entry is cooled down and tried again like any other.
def sp_opt_deopts(a, b = a * a)
  # out of Int64 for a >= 55109 when b is left out
  b * b
end
warm { |i| sp_opt_deopts(i); sp_opt_deopts(i, i) }
r = 0
20.times { |j| warm { |i| r += sp_opt_deopts(100_000 + 120 * j + i) } }
t('opt per-count entry that keeps deopting') { r }
t('opt per-count entry, small again') { [sp_opt_deopts(3), sp_opt_deopts(3, 4), sp_opt_deopts(-7)] }
t('opt per-count entry, out of Int64, given') { sp_opt_deopts(1, 2**40) }

def sp_opt_plus(a, b = 1 + a)
  b
end
warm { |i| sp_opt_plus(i) }

# ---------------------------------------------------------------- 7a. is_a?, kind_of?, instance_of?, C === v

# `v.is_a?(C)', `v.kind_of?(C)', `v.instance_of?(C)' and `C === v' are tests of v's class when the
# methods are the built-in ones. The method JIT does not compile them: its screen refuses a method
# that calls one (Util/perf/LEDGER.md, round twenty-three, has why a version that did was not kept).
# These probes are what such a version has to pass, so the sp_ and no_ names say what it compiled and
# declined, not what happens today. Each method is warmed with one kind of receiver and then given
# all of them; the redefinitions come after, each undone where it can be.

module IsaM; end
module IsaN; end
class IsaC; end
class IsaSub < IsaC; end
IsaS = Struct.new(:a)
ISA_N = 2000

def isa_receivers
  [1, 2**40, 2**70, 1.5, nil, true, false, :s, "s", [1], {a: 1}, (1..2), proc { 1 }, IsaC.new, IsaSub.new,
   IsaC.new.extend(IsaM), IsaS.new(1), Integer, Comparable]
end

ISA_BODY = <<~'RUBY'
  def %s(v)
    m = 0
    if v.is_a?(Integer) then m += 1 end
    if v.kind_of?(Numeric) then m += 2 end
    if v.is_a?(Comparable) then m += 4 end
    if v.is_a?(Kernel) then m += 8 end
    if v.kind_of?(Object) then m += 16 end
    if v.is_a?(BasicObject) then m += 32 end
    if v.is_a?(Enumerable) then m += 64 end
    if v.is_a?(IsaC) then m += 128 end
    if v.kind_of?(IsaM) then m += 256 end
    if v.is_a?(String) then m += 512 end
    if v.instance_of?(IsaC) then m += 1024 end
    if v.instance_of?(Integer) then m += 2048 end
    if v.instance_of?(Comparable) then m += 4096 end
    if v.instance_of?(Float) then m += 8192 end
    if v.instance_of?(TrueClass) then m += 16384 end
    if v.instance_of?(Class) then m += 32768 end
    m
  end
RUBY
ISA_CASE_BODY = <<~'RUBY'
  def %s(v)
    m = 0
    if Integer === v then m += 1 end
    if Numeric === v then m += 2 end
    if Comparable === v then m += 4 end
    if Kernel === v then m += 8 end
    if BasicObject === v then m += 16 end
    if Enumerable === v then m += 32 end
    if IsaC === v then m += 64 end
    if IsaM === v then m += 128 end
    if NilClass === v then m += 256 end
    if Module === v then m += 512 end
    m
  end
RUBY
%w[sp_isa_int sp_isa_flo sp_isa_bool sp_isa_obj sp_isa_any].each { |n| eval(format(ISA_BODY, n)) }
%w[sp_isa_eqq_int sp_isa_eqq_obj].each { |n| eval(format(ISA_CASE_BODY, n)) }

ISA_N.times { |i| sp_isa_int(i); sp_isa_eqq_int(i) }
ISA_N.times { |i| sp_isa_flo(i + 0.5) }
ISA_N.times { |i| sp_isa_bool(i.even?) }
ISA_N.times { sp_isa_obj(IsaC.new); sp_isa_eqq_obj(IsaC.new) }
ISA_N.times { |i| r = isa_receivers; sp_isa_any(r[i % r.size]) }
isa_receivers.each_with_index do |r, i|
  t("is_a? masks of receiver #{i}") do
    [sp_isa_int(r), sp_isa_flo(r), sp_isa_bool(r), sp_isa_obj(r), sp_isa_any(r), sp_isa_eqq_int(r), sp_isa_eqq_obj(r)]
  end
end
t('is_a? of a BasicObject') { sp_isa_obj(BasicObject.new) }
t('=== of a BasicObject') { sp_isa_eqq_obj(BasicObject.new) }
t('Integer.is_a?(Class), Comparable.is_a?(Module)') { [sp_isa_obj(Integer), sp_isa_obj(Comparable)] }

# the module in a local: whatever it holds when the call is made
def sp_isa_local(v, k)
  if v.is_a?(k) then 1 else 0 end
end
def sp_isa_local_inst(v, k)
  if v.instance_of?(k) then 1 else 0 end
end
ISA_N.times { |i| sp_isa_local(i, Integer); sp_isa_local(IsaC.new, IsaC); sp_isa_local_inst(IsaSub.new, IsaC) }
t('is_a?(local) over the receivers') { isa_receivers.map { |r| [sp_isa_local(r, Comparable), sp_isa_local(r, IsaC), sp_isa_local_inst(r, IsaC), sp_isa_local_inst(r, IsaM)] } }
# nil and a value that is no module raise TypeError "class or module required" (rb_obj_is_kind_of's
# message, not a conversion's); the message rows print it, since t prints only the class
def isa_msg
  yield
rescue TypeError => e
  "#{e.class}: #{e.message}"
end
t('is_a?(nil)') { sp_isa_local(1, nil) }
t('instance_of?(nil)') { sp_isa_local_inst(1, nil) }
t('the messages: nil, 3, "String", :Sym') do
  [nil, 3, "String", :Sym].flat_map { |k| [isa_msg { sp_isa_local(1, k) }, isa_msg { sp_isa_local_inst(1, k) }] }
end
t('kind_of?(nil), kind_of?(Object.new)') { [isa_msg { 1.kind_of?(nil) }, isa_msg { 1.kind_of?(Object.new) }] }
t('is_a?(3)') { sp_isa_local(1, 3) }
t('is_a?("String")') { sp_isa_local("s", "String") }
t('instance_of?(3)') { sp_isa_local_inst(1, 3) }
t('instance_of? of a singleton class') { o = IsaC.new; [sp_isa_local_inst(o, o.singleton_class), sp_isa_local(o, o.singleton_class)] }

# a class of its own is_a?, a singleton one, a private one, a module's, Kernel#is_a? itself
class IsaOwn
  def is_a?(m) = 42
end
def sp_isa_own(v)
  v.is_a?(IsaC)
end
ISA_N.times { sp_isa_own(IsaC.new) }
t('a class with its own is_a?') { [sp_isa_own(IsaOwn.new), sp_isa_own(IsaSub.new)] }
t('a singleton is_a?') { o = IsaC.new; def o.is_a?(m) = :single; [sp_isa_own(o), sp_isa_own(IsaC.new)] }
class IsaPriv; private :is_a?; end
t('is_a? private in one class') { [sp_isa_own(IsaPriv.new), sp_isa_own(IsaC.new)] }
module IsaMod; def is_a?(m) = :from_module; end
class IsaIncl; end
ISA_N.times { sp_isa_own(IsaIncl.new) }
class IsaIncl; include IsaMod; end
t('a module with is_a? included') { [sp_isa_own(IsaIncl.new), sp_isa_own(IsaC.new)] }

def sp_isa_kernel(v)
  v.is_a?(Comparable)
end
ISA_N.times { sp_isa_kernel(IsaC.new) }
$isa_saved = Kernel.instance_method(:is_a?)
module Kernel; def is_a?(m) = :redefined; end
t('Kernel#is_a? redefined') { [sp_isa_kernel(IsaC.new), sp_isa_kernel(1)] }
Kernel.send(:define_method, :is_a?, $isa_saved)
ISA_N.times { sp_isa_kernel(IsaC.new) }
t('Kernel#is_a? put back') { [sp_isa_kernel(IsaC.new), sp_isa_kernel(1), sp_isa_kernel("s")] }

module IsaNew; end
def sp_isa_new_int(v)
  m = 0
  if v.is_a?(IsaNew) then m += 1 end
  if IsaNew === v then m += 2 end
  m
end
ISA_N.times { |i| sp_isa_new_int(i) }
t('before Integer.include') { sp_isa_new_int(1) }
Integer.include(IsaNew)
t('Integer.include(IsaNew)') { [sp_isa_new_int(1), sp_isa_new_int(2**70)] }
def sp_isa_reopen(v)
  v.is_a?(IsaN)
end
class IsaLater; end
ISA_N.times { sp_isa_reopen(IsaLater.new) }
t('before the reopen') { sp_isa_reopen(IsaLater.new) }
class IsaLater; include IsaN; end
t('a class reopened to include a module') { sp_isa_reopen(IsaLater.new) }

# `C === v' where C holds what is no module
class IsaCounter
  attr_reader :n
  def initialize = @n = 0
  def ===(v)
    @n += 1
    v == 1
  end
end
class IsaSelfEqq
  def self.===(v) = :own
end
ISA_RE = /s/
ISA_RANGE = (1..3)
ISA_STR = "s"
ISA_PROC = proc { |v| v == 2 }
ISA_INT = 1
ISA_COUNT = IsaCounter.new
def no_isa_eqq_re(v) = ISA_RE === v
def no_isa_eqq_range(v) = ISA_RANGE === v
def no_isa_eqq_str(v) = ISA_STR === v
def no_isa_eqq_proc(v) = ISA_PROC === v
def no_isa_eqq_intc(v) = ISA_INT === v
def no_isa_eqq_count(v) = ISA_COUNT === v
def no_isa_eqq_self(v) = IsaSelfEqq === v
ISA_N.times do |i|
  no_isa_eqq_re("s"); no_isa_eqq_range(i); no_isa_eqq_str("s"); no_isa_eqq_proc(i); no_isa_eqq_intc(i)
  no_isa_eqq_count(i); no_isa_eqq_self(i)
end
t('=== of what is no module') do
  [1, 2, "s", :s, nil].map do |v|
    [no_isa_eqq_re(v), no_isa_eqq_range(v), no_isa_eqq_str(v), no_isa_eqq_proc(v), no_isa_eqq_intc(v), no_isa_eqq_count(v), no_isa_eqq_self(v)]
  end
end
t('=== called once per evaluation') { ISA_COUNT.n }

# a refinement of is_a? and of Module#=== active where the methods are written
module IsaRefine
  refine(IsaC) { def is_a?(m) = :refined }
  refine(IsaC.singleton_class) { def ===(v) = :refined_eqq }
end
class IsaRefined
  using IsaRefine
  def self.no_isa_refined(v)
    m = 0
    if v.is_a?(IsaM) == :refined then m += 1 end
    if (IsaC === v) == :refined_eqq then m += 2 end
    m
  end
end
ISA_N.times { IsaRefined.no_isa_refined(IsaC.new) }
t('refined is_a? and ===') { [IsaRefined.no_isa_refined(IsaC.new), IsaRefined.no_isa_refined(IsaSub.new)] }

# ---------------------------------------------------------------- 7b. case/when, Array/Hash elements, constants

class JitStr < String; end
class JitArr < Array; end
class JitHash < Hash
  def [](k)
    :subclass_element
  end
end
module JitCaseMod; end
class JitPlain; end
JIT_LIMIT = 10
JIT_CASE_CLS = String
JIT_MIX = [1, "x", 2.0, :s, nil, [1], { a: 1 }, 1..2, 2**70, 2**40, true, false, JitPlain.new, JitStr.new("y")]

def sp_case_class(v)
  case v
  when Integer then 1
  when String then 2
  when Float then 3
  when Symbol then 4
  when nil then 5
  when Array, Hash then 6
  when Comparable then 7
  when JitCaseMod then 8
  else 9
  end
end

def sp_case_int(n)
  case n
  when 0 then :zero
  when 1..5 then :small
  when 6, 7 then :six_seven
  when 8...JIT_LIMIT then :below_limit
  when JIT_LIMIT then :limit
  when Integer then :int
  else :other
  end
end

def sp_case_float(x)
  case x
  when 1 then :one
  when 0..2 then :zero_two
  when Float then :float
  else :other
  end
end

# a range when reached by subjects that are not numbers: `1 <=> v' is nil for those that have no
# #coerce, which the specialized test answers itself; one with a #coerce (or a method_missing or a
# respond_to? that might find one) has it called, as many times as the generic code calls it
def sp_case_range(v)
  case v
  when 1..5 then :small
  when 0...100 then :below_hundred
  when Integer then :int
  when String then :str
  else :other
  end
end
JIT_RANGE_WARM = [3, 50, 200, "x", :s, nil, [1], { a: 1 }, true, false, 2.5, 7.5]
$jit_coerced = 0

# Integer whens reached by subjects of every kind: `L === v' is `v == L', which an Array, a Hash and
# a Range answer false for an Integer (it has no to_ary or to_hash) - unless their == is someone else's
def sp_case_lit(v)
  case v
  when 0 then :zero
  when 1, 2 then :one_two
  when Array then :array
  when Hash then :hash
  when Range then :range
  else :other
  end
end
JIT_LIT_WARM = [0, 1, 2, 3, [1], { 1 => 2 }, 1..2, nil, :s, "x", true, 2.0, 2**40, [], {}]
$jit_eq = 0

def sp_case_sym(s)
  case s
  when :add then 1
  when :sub then 2
  when :mul, :div then 3
  else 0
  end
end

def sp_case_str(s)
  case s
  when "foo" then 1
  when "bar", "baz" then 2
  when "\u00e9" then 3
  else 0
  end
end

def sp_case_cond(n)
  case
  when n < 0 then -1
  when n == 0 then 0
  else 1
  end
end

def sp_case_const(v)
  case v
  when JIT_CASE_CLS then :the_class
  else :other
  end
end

def sp_case_value(n)
  r = case n
      when 1 then 10
      when 2 then 2.5
      else n * 2
      end
  r
end

module JitOuter
  K = :outer
  LIMIT = 3
  class JitInner
    def sp_lexical(n)
      case n
      when 0...LIMIT then K
      else :no
      end
    end
  end
end

def sp_qualified(v)
  case v
  when JitOuter::JitInner then 1
  when ::String then 2
  else JitOuter::LIMIT + 10
  end
end

def sp_hget(h, k)
  h[k]
end

def sp_hkey(h, k)
  h.key?(k)
end

def sp_hfetch(h, k)
  h.fetch(k, :none)
end

def sp_hfetch1(h, k)
  h.fetch(k)
end

def sp_hincr(h, k, n)
  h[k] += 1
  n * n
end

def sp_hset(h, k, v)
  h[k] = v
end

def sp_aget(a, i)
  a[i]
end

def sp_aset(a, i, v)
  a[i] = v
end

def sp_asum(a, n)
  i = 0
  s = 0
  while i < n
    s += a[i]
    i += 1
  end
  s
end

def sp_scaled(a, i)
  a[i] * 2.5 + (a[i] < 3 ? 1 : 0)
end

def sp_hsum(h, a)
  i = 0
  s = 0
  while i < 4
    s += h[i] + a[i]
    i += 1
  end
  s
end

puts
puts '--- 7b. case/when, Array/Hash elements, constants ---'
warm { |i| sp_case_class(JIT_MIX[i % JIT_MIX.size]) }
t('case of each kind') { JIT_MIX.map { |v| sp_case_class(v) } }
t('case of subclass, Object, Module, singleton') { [JitStr.new("a"), Object.new, Kernel, Comparable].map { |v| sp_case_class(v) } }
ext = "e".dup; ext.extend(JitCaseMod)
eobj = Object.new; eobj.extend(JitCaseMod)
t('case of objects extended with a module') { [sp_case_class(ext), sp_case_class(eobj)] }
warm { |i| sp_case_int(i % 12) }
t('case of an Integer') { (-1..12).map { |n| sp_case_int(n) } }
t('case of an Integer, other types') { [sp_case_int(2**40), sp_case_int(2**70), sp_case_int(3.0), sp_case_int("3"), sp_case_int(nil)] }
warm { |i| sp_case_float(i * 0.5) }
t('case of a Float') { [0.0, 1.0, 1.5, 2.0, 2.5, -0.5, 0.0 / 0.0].map { |x| sp_case_float(x) } }
t('case of a Float, other types') { [sp_case_float(1), sp_case_float(2), sp_case_float(:x)] }
warm { |i| sp_case_range(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
t('case of a range, each kind') { JIT_MIX.map { |v| sp_case_range(v) } }
t('case of a range, Floats and edges') { [0, 1, 5, 6, 99, 100, -1, 0.5, 1.0, 5.0, 5.5, 99.5].map { |v| sp_case_range(v) } }
warm { |i| sp_case_lit(JIT_LIT_WARM[i % JIT_LIT_WARM.size]) }
t('case of Integer literals, each kind') { JIT_MIX.map { |v| sp_case_lit(v) } + JIT_LIT_WARM.map { |v| sp_case_lit(v) } }
t('case of Integer literals, subclasses') { [JitArr.new, JitHash.new, JitStr.new("1"), 2**70, 1.0, 0.0, -0.0].map { |v| sp_case_lit(v) } }
warm { |i| sp_case_sym([:add, :sub, :mul, :div, :mod][i % 5]) }
t('case of a Symbol') { [:add, :sub, :mul, :div, :mod, "add", nil, 1].map { |s| sp_case_sym(s) } }
warm { |i| sp_case_str(["foo", "bar", "baz", "qux"][i % 4]) }
t('case of a String') { ["foo", "bar", "baz", "qux", "\u00e9", "\u00e9".b, "foo".b, JitStr.new("foo"), :foo, nil, 1, 2.0, true].map { |s| sp_case_str(s) } }
warm { |i| sp_case_cond(i - 60) }
t('case without a subject') { [sp_case_cond(-5), sp_case_cond(0), sp_case_cond(5)] }
warm { |i| sp_case_const(["a", 1][i % 2]) }
t('case of a constant') { [sp_case_const("a"), sp_case_const(1)] }
warm { |i| sp_case_value(i % 4) }
t('case value of mixed types') { (0..4).map { |n| sp_case_value(n) } }
lex = JitOuter::JitInner.new
warm { |i| lex.sp_lexical(i % 5) }
t('a lexical constant') { (0..4).map { |n| lex.sp_lexical(n) } }
JitOuter::JitInner::K = :inner
t('a lexical constant shadowed') { (0..4).map { |n| lex.sp_lexical(n) } }
warm { |i| lex.sp_lexical(i % 5) }
t('a lexical constant shadowed, hot again') { (0..4).map { |n| lex.sp_lexical(n) } }
warm { |i| sp_qualified([lex, "s", 1][i % 3]) }
t('qualified and global constants') { [sp_qualified(lex), sp_qualified("s"), sp_qualified(1)] }

# the methods === stands for, redefined mid-run
class << Integer
  def ===(o)
    o == :magic_integer || super
  end
end
t('Integer.=== redefined') { [sp_case_class(:magic_integer), sp_case_class(5), sp_case_int(:magic_integer)] }
warm { |i| sp_case_class(JIT_MIX[i % JIT_MIX.size]) }
t('Integer.=== redefined, hot again') { [sp_case_class(:magic_integer), sp_case_class(5)] }
class << Integer
  remove_method :===
end
t('Integer.=== restored') { [sp_case_class(:magic_integer), sp_case_class(5)] }
class Module
  alias_method :__jit_matrix_eqq, :===
  def ===(o)
    o == :magic_module ? true : __jit_matrix_eqq(o)
  end
end
t('Module#=== redefined') { [sp_case_class(:magic_module), sp_case_class("s"), sp_case_const(:magic_module)] }
class Module
  alias_method :===, :__jit_matrix_eqq
end
t('Module#=== restored') { [sp_case_class(:magic_module), sp_case_class("s")] }
class Integer
  alias_method :__jit_matrix_ieqq, :===
  def ===(o)
    o == :magic_int ? true : __jit_matrix_ieqq(o)
  end
end
t('Integer#=== redefined') { [sp_case_int(:magic_int), sp_case_int(0), sp_case_float(:magic_int)] }
class Integer
  alias_method :===, :__jit_matrix_ieqq
end
t('Integer#=== restored') { [sp_case_int(:magic_int), sp_case_int(0)] }
class Symbol
  alias_method :__jit_matrix_seqq, :===
  def ===(o)
    o == "add" ? true : __jit_matrix_seqq(o)
  end
end
t('Symbol#=== redefined') { [sp_case_sym("add"), sp_case_sym(:sub)] }
class Symbol
  alias_method :===, :__jit_matrix_seqq
end
t('Symbol#=== restored') { [sp_case_sym("add"), sp_case_sym(:sub)] }
class Range
  alias_method :__jit_matrix_reqq, :===
  def ===(o)
    o == 100 ? true : __jit_matrix_reqq(o)
  end
end
t('Range#=== redefined') { [sp_case_int(100), sp_case_int(3)] }
class Range
  alias_method :===, :__jit_matrix_reqq
end
t('Range#=== restored') { [sp_case_int(100), sp_case_int(3)] }
# what `1 <=> v' asks a subject Range#=== cannot compare: its #coerce, a method_missing standing in for
# one, a respond_to? asked about one - each defined mid-run on a class whose instances the range test
# answered false for itself, then hot again, then taken away
class Symbol
  def coerce(n)
    $jit_coerced += 1
    nil
  end
end
t('Symbol#coerce defined') { [JIT_MIX.map { |v| sp_case_range(v) }, $jit_coerced] }
warm { |i| sp_case_range(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
t('Symbol#coerce defined, hot again') { [JIT_MIX.map { |v| sp_case_range(v) }, $jit_coerced > 0] }
class Symbol
  remove_method :coerce
end
$jit_coerced = 0
t('Symbol#coerce removed') { [JIT_MIX.map { |v| sp_case_range(v) }, $jit_coerced] }
jit_coercing = "y".dup
def jit_coercing.coerce(n)
  $jit_coerced += 1
  [n, 50]
end
t('a String with a singleton coerce') { [sp_case_range(jit_coercing), sp_case_range("x"), $jit_coerced] }
warm { |i| sp_case_range(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
$jit_coerced = 0
t('a String with a singleton coerce, hot again') { [sp_case_range(jit_coercing), sp_case_range("x"), $jit_coerced] }
module JitCountCoerce
  def method_missing(name, *args)
    $jit_coerced += 1 if name == :coerce
    super
  end
end
class NilClass
  include JitCountCoerce
end
class Array
  include JitCountCoerce
end
$jit_coerced = 0
t('a method_missing included into NilClass and Array') { [[nil, true, :s, [1]].map { |v| sp_case_range(v) }, $jit_coerced] }
warm { |i| sp_case_range(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
$jit_coerced = 0
t('a method_missing included, hot again') { [[nil, true, :s, [1]].map { |v| sp_case_range(v) }, $jit_coerced] }
module JitCountCoerce
  remove_method :method_missing
end
$jit_coerced = 0
t('the included method_missing removed') { [[nil, true, :s, [1]].map { |v| sp_case_range(v) }, $jit_coerced] }
class Hash
  def respond_to?(name, priv = false)
    $jit_coerced += 1 if name == :coerce
    super
  end
end
$jit_coerced = 0
t('Hash#respond_to? defined') { [sp_case_range({ a: 1 }), sp_case_range([1]), $jit_coerced] }
warm { |i| sp_case_range(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
$jit_coerced = 0
t('Hash#respond_to? defined, hot again') { [sp_case_range({ a: 1 }), sp_case_range([1]), $jit_coerced] }
class Hash
  remove_method :respond_to?
end
$jit_coerced = 0
t('Hash#respond_to? removed') { [sp_case_range({ a: 1 }), $jit_coerced] }

# endless and beginless ranges in a when: `(b..) === v' asks only `b <=> v', `(..e) === v' only
# `v <=> e', which is the subject's own <=> - so a subject that is not a number is not answered by
# the specialized test of a beginless range at all
JIT_OPEN_LIMIT = 1000
def sp_case_open(v)
  case v
  when ...0 then :negative
  when 0..9 then :digit
  when 10...100 then :tens
  when JIT_OPEN_LIMIT.. then :big
  else :other
  end
end
def sp_case_open_int(v)
  case v
  when ..-1 then :negative
  when 500.. then :big
  when 100...  then :hundreds
  else :small
  end
end
def sp_case_open_float(x)
  case x
  when ...0 then :negative
  when 1000.. then :big
  else :middle
  end
end
def sp_case_endless(v)
  case v
  when 5.. then :five_up
  when String then :str
  else :other
  end
end
class JitCmp
  include Comparable
  def initialize(n) = @n = n
  def <=>(o) = (@n <=> (o.is_a?(JitCmp) ? o.n : o))
  def coerce(o) = [JitCmp.new(o), self]
  attr_reader :n
end
JIT_OPEN_EDGES = [-2**70, -2**40, -1, 0, 9, 10, 99, 100, 999, 1000, 1001, 2**31 - 1, 2**31, 2**40, 2**70,
                  -0.5, -0.0, 0.0, 9.5, 99.99, 100.0, 999.9, 1000.0, 1e30, -1e30, 0.0 / 0.0, 1.0 / 0, -1.0 / 0, 3r, 2000r, Complex(3, 0)]
warm { |i| sp_case_open(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
warm { |i| sp_case_open_int(i - 100) }
warm { |i| sp_case_open_float(i * 7.5 - 100.0) }
warm { |i| sp_case_endless(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
t('case of open ranges, each kind') { JIT_MIX.map { |v| sp_case_open(v) } }
t('case of open ranges, edges') { JIT_OPEN_EDGES.map { |v| sp_case_open(v) } }
t('case of open ranges, an Integer subject') { JIT_OPEN_EDGES.map { |v| sp_case_open_int(v) } }
t('case of open ranges, a Float subject') { JIT_OPEN_EDGES.map { |v| sp_case_open_float(v) } }
t('case of open ranges, other subjects') { JIT_MIX.map { |v| [(sp_case_open_int(v) rescue $!.class), (sp_case_open_float(v) rescue $!.class)] } }
t('case of an endless range, each kind') { (JIT_MIX + JIT_OPEN_EDGES).map { |v| sp_case_endless(v) } }
t('case of open ranges, a Comparable') { [JitCmp.new(-3), JitCmp.new(5), JitCmp.new(5000)].map { |v| [sp_case_open(v), sp_case_endless(v), sp_case_open_int(v)] } }
warm { |i| sp_case_open(i - 100); sp_case_endless(i) }
t('case of open ranges, hot on Integers') { [JIT_OPEN_EDGES.map { |v| sp_case_open(v) }, JIT_MIX.map { |v| sp_case_endless(v) }] }
class Symbol
  def coerce(n)
    $jit_coerced += 1
    nil
  end
  def <=>(o)
    $jit_coerced += 100
    nil
  end
end
$jit_coerced = 0
t('open ranges, Symbol#coerce and #<=> defined') { [JIT_MIX.map { |v| [sp_case_open(v), sp_case_endless(v)] }, $jit_coerced] }
warm { |i| sp_case_open(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]); sp_case_endless(JIT_RANGE_WARM[i % JIT_RANGE_WARM.size]) }
$jit_coerced = 0
t('open ranges, Symbol#coerce defined, hot again') { [JIT_MIX.map { |v| [sp_case_open(v), sp_case_endless(v)] }, $jit_coerced] }
class Symbol
  remove_method :coerce
  remove_method :<=>
end
$jit_coerced = 0
t('open ranges, Symbol#coerce removed') { [JIT_MIX.map { |v| [sp_case_open(v), sp_case_endless(v)] }, $jit_coerced] }
class Range
  alias_method :__jit_matrix_reqq2, :===
  def ===(o)
    o == 7 ? false : __jit_matrix_reqq2(o)
  end
end
t('open ranges, Range#=== redefined') { [7, 8, -7, 5000].map { |v| [sp_case_open(v), sp_case_open_int(v), sp_case_endless(v), sp_case_open_float(v * 1.0)] } }
class Range
  alias_method :===, :__jit_matrix_reqq2
end
t('open ranges, Range#=== restored') { [7, 8, -7, 5000].map { |v| [sp_case_open(v), sp_case_open_int(v), sp_case_endless(v), sp_case_open_float(v * 1.0)] } }
warm { |i| sp_case_open(i - 100); sp_case_open_int(i - 100); sp_case_endless(i); sp_case_open_float(i * 7.5 - 100.0) }
class Integer
  alias_method :__jit_matrix_icmp2, :<=>
  def <=>(o) = (o == 77 || self == 77) ? -1 : __jit_matrix_icmp2(o)
end
t('open ranges, Integer#<=> redefined') { [77, 8, -7, 5000, 77.0].map { |v| [sp_case_open(v), sp_case_open_int(v), sp_case_endless(v)] } }
class Integer
  alias_method :<=>, :__jit_matrix_icmp2
end
t('open ranges, Integer#<=> restored') { [77, 8, -7, 5000, 77.0].map { |v| [sp_case_open(v), sp_case_open_int(v), sp_case_endless(v)] } }
warm { |i| sp_case_open(i * 0.5 - 100); sp_case_endless(i * 0.5); sp_case_open_float(i * 7.5 - 100.0) }
class Float
  alias_method :__jit_matrix_fcmp2, :<=>
  def <=>(o) = (self == 77.0) ? 1 : __jit_matrix_fcmp2(o)
end
t('open ranges, Float#<=> redefined') { [77.0, 8.0, -7.0, 5000.0, 77].map { |v| [sp_case_open(v), sp_case_endless(v), sp_case_open_float(v)] } }
class Float
  alias_method :<=>, :__jit_matrix_fcmp2
end
t('open ranges, Float#<=> restored') { [77.0, 8.0, -7.0, 5000.0, 77].map { |v| [sp_case_open(v), sp_case_endless(v), sp_case_open_float(v)] } }
class Array
  alias_method :__jit_matrix_aeq, :==
  def ==(o)
    $jit_eq += 1 if o.is_a?(Integer)
    __jit_matrix_aeq(o)
  end
end
t('Array#== redefined') { [[[1], [], { 1 => 2 }, 1..2].map { |v| sp_case_lit(v) }, $jit_eq] }
warm { |i| sp_case_lit(JIT_LIT_WARM[i % JIT_LIT_WARM.size]) }
$jit_eq = 0
t('Array#== redefined, hot again') { [[[1], [], { 1 => 2 }, 1..2].map { |v| sp_case_lit(v) }, $jit_eq] }
class Array
  alias_method :==, :__jit_matrix_aeq
end
$jit_eq = 0
t('Array#== restored') { [[[1], [], { 1 => 2 }].map { |v| sp_case_lit(v) }, $jit_eq] }
jit_eq_hash = { 1 => 2 }
def jit_eq_hash.==(o)
  $jit_eq += 1
  o == 2 || super
end
t('a Hash with a singleton ==') { [sp_case_lit(jit_eq_hash), sp_case_lit({ 1 => 2 }), $jit_eq] }
warm { |i| sp_case_lit(JIT_LIT_WARM[i % JIT_LIT_WARM.size]) }
$jit_eq = 0
t('a Hash with a singleton ==, hot again') { [sp_case_lit(jit_eq_hash), sp_case_lit({ 1 => 2 }), $jit_eq] }
class Range
  def ==(o)
    o == 0 || super
  end
end
t('Range#== redefined') { [sp_case_lit(1..2), sp_case_lit(3..4), sp_case_lit([1])] }
warm { |i| sp_case_lit(JIT_LIT_WARM[i % JIT_LIT_WARM.size]) }
t('Range#== redefined, hot again') { [sp_case_lit(1..2), sp_case_lit(3..4), sp_case_lit([1])] }
class Range
  remove_method :==
end
t('Range#== removed') { [sp_case_lit(1..2), sp_case_lit([1])] }
t('<=> of an Integer and objects without #coerce') { [1 <=> nil, 1 <=> "a", 1 <=> :a, 1.5 <=> [1], "a" <=> 1, (1 + nil rescue $!.class), (1 < "a" rescue $!.class)] }
class String
  alias_method :__jit_matrix_streqq, :===
  def ===(o)
    o == :foo ? true : __jit_matrix_streqq(o)
  end
end
t('String#=== redefined') { [sp_case_str(:foo), sp_case_str("bar")] }
class String
  alias_method :===, :__jit_matrix_streqq
end
t('String#=== restored') { [sp_case_str(:foo), sp_case_str("bar")] }
class Float
  include JitCaseMod
end
t('a module included into Float') { [sp_case_class(2.0), sp_case_float(2.5)] }
Object.send(:remove_const, :JIT_CASE_CLS)
JIT_CASE_CLS = Integer
t('a when constant reassigned') { [sp_case_const("a"), sp_case_const(1)] }
warm { |i| sp_case_const(["a", 1][i % 2]) }
t('a when constant reassigned, hot again') { [sp_case_const("a"), sp_case_const(1)] }

# the methods the literal whens' === call in turn, redefined
def sp_case_mixed(v)
  case v
  when String then 1
  when :x then 2
  when 1 then 3
  when 1..3 then 4
  when "s" then 5
  when nil then 6
  else 7
  end
end
class JitEqAll
  def ==(o) = true
end
class JitEqRaise
  def ==(o) = raise("boom")
end
class JitToStr
  def to_str = "s"
  def ==(o) = (o == "s" || o == 1)
end
warm { |i| sp_case_mixed([1, "s", :x, nil, 2.5][i % 5]) }
t('objects with their own ==') { [sp_case_mixed(JitEqAll.new), (sp_case_mixed(JitEqRaise.new) rescue $!.message)] }
t('an object with to_str') { sp_case_mixed(JitToStr.new) }
t('Floats, Bignums and Int64s against literal whens') { [sp_case_mixed(1.0), sp_case_mixed(1.5), sp_case_mixed(3.0), sp_case_mixed(3.5), sp_case_mixed(2**70), sp_case_mixed(2**40)] }
t('Rational and Complex against literal whens') { [sp_case_mixed(1r), sp_case_mixed(1i), sp_case_mixed(Rational(3, 2))] }
class Integer
  alias_method :__jit_matrix_ieq, :==
  def ==(o) = (o == :int_eq_magic) ? true : __jit_matrix_ieq(o)
end
t('Integer#== redefined') { [sp_case_mixed(:int_eq_magic), sp_case_mixed(1)] }
class Integer
  alias_method :==, :__jit_matrix_ieq
end
t('Integer#== restored') { [sp_case_mixed(:int_eq_magic), sp_case_mixed(1)] }
warm { |i| sp_case_mixed([1, "s", :x, nil, 2.5][i % 5]) }
class Float
  alias_method :__jit_matrix_feq, :==
  def ==(o) = (o == 1) ? :never : __jit_matrix_feq(o)
end
t('Float#== redefined') { [sp_case_mixed(1.0), sp_case_mixed(1)] }
class Float
  alias_method :==, :__jit_matrix_feq
end
class Integer
  alias_method :__jit_matrix_icmp, :<=>
  def <=>(o) = (o == 77) ? 0 : __jit_matrix_icmp(o)
end
t('Integer#<=> redefined') { [sp_case_mixed(77), sp_case_mixed(2)] }
class Integer
  alias_method :<=>, :__jit_matrix_icmp
end
t('Integer#<=> restored') { [sp_case_mixed(77), sp_case_mixed(2)] }
class NilClass
  def ===(o) = (o == :nil_magic) || super
end
t('NilClass#=== defined') { [sp_case_mixed(:nil_magic), sp_case_mixed(nil)] }
class NilClass
  remove_method :===
end
class Symbol
  def to_str = "s"
end
t('Symbol#to_str defined') { [sp_case_mixed(:y), sp_case_mixed(:x)] }
class Symbol
  remove_method :to_str
end
t('Symbol#to_str removed') { [sp_case_mixed(:y), sp_case_mixed(:x)] }

# a when after the one that matches is not evaluated
def sp_case_once(v)
  case v
  when Integer then :int
  when JitMatrixUndefinedConstant then :never
  else :other
  end
end
warm { |i| sp_case_once(i) }
t('a when constant that is never reached') { [sp_case_once(1), (sp_case_once("x") rescue $!.class)] }

h = { 1 => :one, 2 => :two, :s => :sym, "str" => :string, nil => :nil_key, 2.5 => :float }
warm { |i| sp_hget(h, i % 4) }
t('Hash#[]') { [1, 2, 3, :s, "str", nil, 2.5, 2**40].map { |k| sp_hget(h, k) } }
t('Hash#[] defaults') { [sp_hget(Hash.new(0), 1), sp_hget(Hash.new { |hh, k| k * 2 }, 21), sp_hget(Hash.new(:d).compare_by_identity, 1)] }
ih = {}.compare_by_identity
ks = "k"
ih[ks] = :same; ih[1] = :one
t('Hash#[] compare_by_identity') { [sp_hget(ih, ks), sp_hget(ih, "k"), sp_hget(ih, 1)] }
t('Hash#[] frozen, subclass, Array, other') { [sp_hget(h.dup.freeze, 1), sp_hget(JitHash[1, 2], 1), sp_hget([5, 6, 7], -1), sp_hget("abc", 1)] }
warm { |i| sp_hkey(h, i % 4) }
t('Hash#key?') { [1, 3, :s, "str", nil, 2.5].map { |k| sp_hkey(h, k) } }
warm { |i| sp_hfetch(h, i % 4) }
t('Hash#fetch with a default') { [1, 3, "str", nil].map { |k| sp_hfetch(h, k) } }
warm { |i| sp_hfetch1(h, 1 + i % 2) }
t('Hash#fetch') { [sp_hfetch1(h, 1), sp_hfetch1(h, :s)] }
t('Hash#fetch of a missing key') { sp_hfetch1(h, 99) }
counts = Hash.new(0)
warm { |i| sp_hincr(counts, i % 3, 3) }
t('Hash#[] += 1') { counts }
t('Hash#[] += 1, then the body deopts') { [sp_hincr(counts, 0, 2**40), sp_hincr(counts, 7, 2**40), counts] }
t('Hash#[] += 1 on a frozen hash') { sp_hincr(counts.dup.freeze, 0, 1) }
t('Hash#[] += 1 on a Float element') { c = { 0 => 1.5 }; sp_hincr(c, 0, 2); c }
hs = {}
warm { |i| sp_hset(hs, i % 5, i) }
t('Hash#[]=') { hs }
key = "fresh"
t('Hash#[]= of a String key') { sp_hset(hs, key, 1); [hs.keys.last.frozen?, hs.keys.last.equal?(key), key.frozen?] }
t('Hash#[]= frozen, identity, subclass') { ihs = {}.compare_by_identity; sp_hset(ihs, key, 2); [(sp_hset({}.freeze, 1, 1) rescue $!.class), ihs.keys[0].equal?(key), sp_hset(JitHash.new, 1, 2)] }
a = [10, 20, 30]
warm { |i| sp_aget(a, i % 5 - 2) }
t('Array#[]') { (-4..4).map { |i| sp_aget(a, i) } }
t('Array#[] of a subclass, a long index') { [sp_aget(JitArr[1, 2], 0), sp_aget(a, 2**40)] }
warm { |i| sp_aset(a, i % 3, i) }
t('Array#[]=') { [sp_aset(a, 1, :x), sp_aset(a, -1, :y), sp_aset(a, 5, :z), a] }
t('Array#[]= frozen') { sp_aset([1].freeze, 0, 2) }
warm { |i| sp_hsum({ 0 => 1, 1 => 2, 2 => 3, 3 => 4 }, [1, 1, 1, 1]) }
t('Hash and Array reads in a loop') { sp_hsum({ 0 => 1, 1 => 2, 2 => 3, 3 => 4 }, [1, 1, 1, 1]) }
t('... of a Float element') { sp_hsum({ 0 => 1, 1 => 2.5, 2 => 3, 3 => 4 }, [1, 1, 1, 1]) }
warm { |i| sp_asum([1, 2, 3, i], 4) }
t('Array sum') { [sp_asum([1, 2, 3, 4], 4), sp_asum([1, 2.5, 3], 3), sp_asum([2**62, 2**62], 2), sp_asum([1, nil], 2)] }
warm { |i| sp_scaled([1, 2, 3, i], i % 4) }
t('Array elements times a Float') { [sp_scaled([1, 2.5, 4], 0), sp_scaled([1, 2.5, 4], 1), sp_scaled([1, 2.5, 4], 2), sp_scaled([2**62], 0), sp_scaled(["x"], 0)] }
class Hash
  alias_method :__jit_matrix_aref, :[]
  def [](k)
    k == :magic_key ? :redefined : __jit_matrix_aref(k)
  end
end
t('Hash#[] redefined') { [sp_hget(h, :magic_key), sp_hget(h, 1)] }
warm { |i| sp_hget(h, i % 4) }
t('Hash#[] redefined, hot again') { [sp_hget(h, :magic_key), sp_hget(h, 1)] }
class Hash
  alias_method :[], :__jit_matrix_aref
end
t('Hash#[] restored') { [sp_hget(h, :magic_key), sp_hget(h, 1)] }
class Hash
  alias_method :__jit_matrix_default, :default
  def default(*k)
    k == [:nope] ? :redefined_default : __jit_matrix_default(*k)
  end
end
t('Hash#default redefined') { [sp_hget(h, :nope), sp_hget(Hash.new(0), 1), sp_hget(Hash.new(0), :nope)] }
class Hash
  alias_method :default, :__jit_matrix_default
end
t('Hash#default restored') { [sp_hget(h, :nope), sp_hget(Hash.new(0), 1)] }
class Hash
  alias_method :__jit_matrix_aset, :[]=
  def []=(k, v)
    __jit_matrix_aset(k, [:wrapped, v])
  end
end
t('Hash#[]= redefined') { x = {}; sp_hset(x, 1, 2); x }
class Hash
  alias_method :[]=, :__jit_matrix_aset
end
t('Hash#[]= restored') { x = {}; sp_hset(x, 1, 2); x }
class Hash
  alias_method :__jit_matrix_key, :key?
  def key?(k)
    k == :magic_key ? :redefined_key : __jit_matrix_key(k)
  end
end
t('Hash#key? redefined') { [sp_hkey(h, :magic_key), sp_hkey(h, 1)] }
warm { |i| sp_hkey(h, i % 4) }
t('Hash#key? redefined, hot again') { [sp_hkey(h, :magic_key), sp_hkey(h, 1)] }
class Hash
  alias_method :key?, :__jit_matrix_key
end
t('Hash#key? restored') { [sp_hkey(h, :magic_key), sp_hkey(h, 1)] }
class Hash
  alias_method :__jit_matrix_fetch, :fetch
  def fetch(k, *d)
    k == :magic_key ? :redefined_fetch : __jit_matrix_fetch(k, *d)
  end
end
t('Hash#fetch redefined') { [sp_hfetch(h, :magic_key), sp_hfetch(h, 1), sp_hfetch1(h, :magic_key)] }
warm { |i| sp_hfetch(h, i % 4) }
t('Hash#fetch redefined, hot again') { [sp_hfetch(h, :magic_key), sp_hfetch(h, 3)] }
class Hash
  alias_method :fetch, :__jit_matrix_fetch
end
t('Hash#fetch restored') { [sp_hfetch(h, :magic_key), sp_hfetch(h, 3)] }
class Integer
  alias_method :__jit_matrix_ieql, :eql?
  def eql?(o)
    o == :magic_eql || __jit_matrix_ieql(o)
  end
end
t('Integer#eql? redefined') { [sp_hget(h, 1), sp_hkey(h, 2), sp_hget({ 1 => :one }, 1)] }
class Integer
  alias_method :eql?, :__jit_matrix_ieql
end
# the methods above have been redefined under them and given up on: fresh ones
def sp_hget2(h, k)
  h[k]
end

def sp_hkey2(h, k)
  h.key?(k)
end

def sp_hfetch2(h, k)
  h.fetch(k, :none)
end

def sp_hset2(h, k, v)
  h[k] = v
end

def sp_hincr2(h, k, n)
  h[k] += 1
  n * n
end
warm { |i| sp_hget2(h, i % 4); sp_hkey2(h, i % 4); sp_hfetch2(h, i % 4); sp_hset2(hs, i % 5, i); sp_hincr2(counts, i % 3, 3) }
class JitDefaultHash < Hash; end
dsub = JitDefaultHash.new { |hh, k| "made #{k}" }
dsub[1] = :one
t('a Hash subclass with a default proc') { [sp_hget2(dsub, 1), sp_hget2(dsub, 2), sp_hkey2(dsub, 2), sp_hfetch2(dsub, 2), sp_hset2(dsub, 3, 4), dsub] }
dlate = { 1 => :one }
t('default= and default_proc= on a hash the code has seen') { a = [sp_hget2(dlate, 2)]; dlate.default = :late; a << sp_hget2(dlate, 2); dlate.default_proc = proc { |hh, k| k * 10 }; a << sp_hget2(dlate, 2) << sp_hfetch2(dlate, 2); a }
t('a default proc that writes the hash') { dw = Hash.new { |hh, k| hh[k] = k * 3 }; [sp_hget2(dw, 2), sp_hincr2(dw, 5, 2), dw] }
t('a mutable default value') { dv = Hash.new([]); x = sp_hget2(dv, 1); x << 1; [dv, dv.default, sp_hget2(dv, 2)] }
t('keys: nil, Float, Bignum, Array, Int64') { x = {}; [nil, 2.5, 2**70, [1], 2**40, -0.0].each_with_index { |k, j| sp_hset2(x, k, j) }; [nil, 2.5, 2**70, [1], 2**40, 0.0, 1.0].map { |k| [sp_hget2(x, k), sp_hkey2(x, k)] } }
t('keys: 1 and 1.0') { x = { 1 => :i, 1.0 => :f }; [sp_hget2(x, 1), sp_hget2(x, 1.0), sp_hkey2(x, 1.0), sp_hfetch2(x, 2.0)] }
t('keys: String encodings') { x = { "\u00e9" => 1, "a" => 2 }; [sp_hget2(x, "\u00e9"), sp_hget2(x, "\u00e9".b), sp_hget2(x, "a".b), sp_hkey2(x, "\u00e9".b), sp_hget2(x, "a".encode("UTF-16LE"))] }
t('keys: String subclass') { x = { "a" => 1 }; k = JitStr.new("a"); sp_hset2(x, JitStr.new("b"), 2); [sp_hget2(x, k), sp_hkey2(x, k), x.keys.map(&:class), x.keys[0].frozen?] }
t('keys: Symbol and String of one name') { x = { a: 1, "a" => 2 }; [sp_hget2(x, :a), sp_hget2(x, "a"), sp_hkey2(x, :b)] }
t('existing String key kept') { k1 = "q".dup; x = { k1 => 1 }; sp_hset2(x, "q".dup, 2); [x, x.keys[0].equal?(k1)] }
t('an update keeps the order') { x = { a: 1, b: 2 }; sp_hset2(x, :a, 3); sp_hset2(x, :c, 4); x.to_a }

# outlined loops (OSR): a while loop that runs long enough to be replaced
def osr_case_mix(vals, n)
  counts = [0, 0, 0, 0, 0, 0]
  i = 0
  while i < n
    case vals[i % vals.size]
    when Integer then counts[0] += 1
    when String then counts[1] += 1
    when Float, Comparable then counts[2] += 1
    when :s then counts[3] += 1
    when nil, false then counts[4] += 1
    else counts[5] += 1
    end
    i += 1
  end
  counts
end

def osr_hash_count(keys, n, big, huge)
  h = Hash.new(0)
  acc = 0
  i = 0
  while i < n
    h[keys[i % keys.size]] += 1
    x = (i == big) ? huge : 1
    acc += x * 4
    i += 1
  end
  [h, acc]
end

def osr_hash_read(h, n)
  s = 0
  miss = 0
  i = 0
  while i < n
    v = h[i % 7]
    if v
      s += v
    else
      miss += 1
    end
    i += 1
  end
  [s, miss]
end

def osr_fetch_key(h, n)
  s = 0
  i = 0
  while i < n
    s += h.fetch(i % 5, 100) if h.key?(i % 3)
    i += 1
  end
  s
end

puts
puts '--- 7c. the same in outlined loops ---'
t('OSR case of each kind') { osr_case_mix(JIT_MIX, 20000) }
t('OSR case of extended strings and objects') { osr_case_mix([ext, eobj, 1, "a"], 20000) }
t('OSR Hash#[] += 1') { osr_hash_count([1, 2, 3, :a, "b"], 20000, -1, 2**62) }
t('OSR Hash#[] += 1, deopt mid-loop') { osr_hash_count([1, 2, 3, :a, "b"], 20000, 7001, 2**62) }
t('OSR Hash#[] += 1, odd keys') { osr_hash_count([1, JitPlain, 2.5, nil, [1]], 20000, -1, 2**62) }
t('OSR Hash#[] reads') { osr_hash_read({ 0 => 1, 1 => 2, 3 => 4, 5 => 6 }, 20000) }
t('OSR Hash#[] reads, default') { osr_hash_read(Hash.new(3), 20000) }
t('OSR Hash#[] reads, default proc') { osr_hash_read(Hash.new { |hh, k| k }, 20000) }
t('OSR Hash#key? and #fetch') { osr_fetch_key({ 0 => 1, 1 => 2, 4 => 7 }, 20000) }
class Symbol
  alias_method :__jit_matrix_seqq2, :===
  def ===(o)
    o == :t ? true : __jit_matrix_seqq2(o)
  end
end
t('OSR case after Symbol#=== redefined') { osr_case_mix([:t, :s, 1], 20000) }
class Symbol
  alias_method :===, :__jit_matrix_seqq2
end
t('OSR case after Symbol#=== restored') { osr_case_mix([:t, :s, 1], 20000) }

# element writes a deopt takes back (JitUndoLog): the generic body re-runs the call, so every write
# of the specialized run has to be gone first - appends that grew the hash, writes made by an inner
# self-call, Array and Hash writes mixed, the frozen copy of a String key
def sp_hfill(h, base, m)
  h[base] = 1
  h[base + 1] = 2
  h[base + 2] = 3
  m * m
end

def sp_hrec(h, n, m)
  h[n] = n
  if n > 0
    sp_hrec(h, n - 1, m)
  else
    m * m
  end
end

def sp_hswap(h, a, k, m)
  h[k] = a[0]
  a[0] = k
  h[k] += 1
  m * m
end

def sp_hstr(h, k, m)
  h[k] = 1
  m * m
end

def osr_hfill(h, n, at, huge)
  acc = 0
  i = 0
  while i < n
    h[i] = i
    acc += (i == at ? huge : 1) * 4
    i += 1
  end
  acc
end

module JitLateModule; end

def sp_case_late(v)
  case v
  when JitLateModule then :late
  when Comparable then :cmp
  else :none
  end
end

puts
puts '--- 7d. element writes taken back by a deopt; modules included late ---'
hf = {}
warm { |i| sp_hfill(hf, i * 3, 3) }
t('appends that grow the hash, then a deopt') { r = (0...40).map { |j| sp_hfill(hf, 1000 + j * 3, (j % 7 == 3) ? 2**40 : 2) }; [r.uniq, hf.size, hf.to_a.last(4), hf.keys.each_slice(37).map(&:first)] }
t('... and lookups after the take-backs') { [(0..1200).count { |k| hf.key?(k) }, hf[1110], hf[1111], hf[359]] }
hrec = {}
warm { |i| sp_hrec(hrec, i % 5, 3) }
t('writes of inner self-calls, deopt in the innermost') { x = {}; [sp_hrec(x, 6, 2**40), x.to_a] }
t('... into a hash that has keys') { [sp_hrec(hrec, 9, 2**40), hrec.to_a] }
warm { |i| sp_hswap({}, [1], i, 3) }
t('Array and Hash writes, then a deopt') { h2 = { 5 => 1 }; a2 = [7]; [sp_hswap(h2, a2, 5, 2**40), h2.dup, a2.dup, sp_hswap(h2, a2, 6, 2**40), h2, a2] }
warm { |i| sp_hstr({}, "k#{i}", 3) }
t('a String key copied, then a deopt') { k = "zz".dup; x = {}; [sp_hstr(x, k, 2**40), x.keys[0].frozen?, x.keys[0].equal?(k), k.frozen?, x] }
t('a value replaced while the hash is iterated') { x = { 1 => 2, 3 => 4 }; x.each { |kk, vv| sp_hstr(x, 1, 2) }; x }
t('OSR appends that grow the hash, deopt mid-loop') { x = {}; [osr_hfill(x, 30000, 20001, 2**62), x.size, x.keys.first(3), x.keys.last(3), x[20001], x[20002]] }
lv = [1, "s", 2.5, :sym, nil, [1], { a: 1 }, 1..2]
warm { |i| sp_case_late(lv[i % lv.size]) }
t('case of a module before it is included') { lv.map { |v| sp_case_late(v) } }
class String; include JitLateModule; end
t('... included into String') { lv.map { |v| sp_case_late(v) } }
warm { |i| sp_case_late(lv[i % lv.size]) }
class Array; include JitLateModule; end
t('... and into Array, hot again') { lv.map { |v| sp_case_late(v) } }
sx = "ext".dup.extend(Comparable)
ox = Object.new.extend(JitLateModule)
t('... on extended objects') { [sp_case_late(sx), sp_case_late(ox), sp_case_late(Object.new)] }

# Array#fetch: the fetch intrinsic answers for an exact Array as well as an exact Hash, so a
# receiver the profile cannot see (an instance variable) does not deopt on every call
class JitHolder
  def initialize(l) = @list = l
  def [](i)
    @list.fetch(i)
  end
  def dflt(i)
    @list.fetch(i, :dflt)
  end
end

def sp_afetch(a, i)
  a.fetch(i)
end

def sp_afetch_d(a, i)
  a.fetch(i, :none)
end

def sp_afsum(a, n)
  s = 0
  i = 0
  while i < n
    s += a.fetch(i)
    i += 1
  end
  s
end

def osr_afetch(a, n, d)
  s = 0
  i = 0
  while i < n
    s += a.fetch(i % (a.size + 2), d)
    i += 1
  end
  s
end

puts
puts '--- 7e. Array#fetch ---'
fa = [10, 20, 30]
fho = JitHolder.new(fa)
fhh = JitHolder.new({ 0 => :h0, "k" => :hk })
warm { |i| fho[i % 3]; fho.dflt(i % 5); sp_afetch(fa, i % 3); sp_afetch_d(fa, i % 5 - 2) }
t('Array#fetch through an instance variable') { [fho[0], fho[-1], fho[2], (fho[3] rescue $!.class), (fho[-4] rescue $!.class), fho.dflt(7), fho.dflt(-3)] }
t('... a Hash through the same one') { [fhh[0], fhh["k"], (fhh[1] rescue $!.class), fhh.dflt(1), fhh.dflt("k")] }
t('Array#fetch of odd indexes') { [sp_afetch(fa, 1.9), (sp_afetch(fa, nil) rescue $!.class), (sp_afetch(fa, "1") rescue $!.class), (sp_afetch_d(fa, 2**70) rescue $!.class)] }
t('Array#fetch with a default') { (-5..5).map { |i| sp_afetch_d(fa, i) } }
t('Array#fetch of a subclass, a frozen and an empty array') { [sp_afetch(JitArr[1, 2], 1), sp_afetch([5].freeze, 0), sp_afetch_d([], 0), (sp_afetch([], 0) rescue $!.class)] }
warm { |i| sp_afsum([1, 2, 3, i], 4) }
t('Array#fetch in a loop') { [sp_afsum([1, 2, 3, 4], 4), (sp_afsum([1, 2], 3) rescue $!.class), sp_afsum([1, 2.5], 2), (sp_afsum([1, nil], 2) rescue $!.class)] }
t('OSR Array#fetch with a default') { [osr_afetch((0...100).to_a, 30000, 7), osr_afetch([1, 2, 3], 30000, 2.5)] }
class Array
  alias_method :__jit_matrix_afetch, :fetch
  def fetch(i, *d)
    i == 99 ? :redefined_fetch : __jit_matrix_afetch(i, *d)
  end
end
t('Array#fetch redefined') { [sp_afetch(fa, 99), sp_afetch(fa, 0), fho[99], fho[1], sp_afetch_d(fa, 99)] }
warm { |i| fho[i % 3]; sp_afetch(fa, i % 3) }
t('Array#fetch redefined, hot again') { [sp_afetch(fa, 99), sp_afetch(fa, 0), fho[99]] }
class Array
  alias_method :fetch, :__jit_matrix_afetch
end
t('Array#fetch restored') { [(sp_afetch(fa, 99) rescue $!.class), sp_afetch(fa, 0), (fho[99] rescue $!.class)] }
warm { |i| fho[i % 3]; sp_afetch(fa, i % 3) }
# last for Array#fetch: a singleton fetch on one Array stops the intrinsic answering for Arrays
sfa = [1, 2]
def sfa.fetch(i) = :singleton_fetch
t('Array#fetch with a singleton fetch') { [sp_afetch(sfa, 0), sp_afetch(fa, 0), fho[0], JitHolder.new(sfa)[0]] }
warm { |i| fho[i % 3]; sp_afetch(fa, i % 3) }
t('... hot again') { [sp_afetch(sfa, 0), sp_afetch(fa, 0), fho[0], fhh[0], JitHolder.new(sfa)[0]] }

# a module that one Hash is extended with: its key? and fetch stop those intrinsics for good (Hash#[] stays)
def sp_hget3(h, k)
  h[k]
end

def sp_hkey3(h, k)
  h.key?(k)
end

def sp_hfetch3(h, k)
  h.fetch(k, :none)
end
warm { |i| sp_hget3(h, i % 4); sp_hkey3(h, i % 4); sp_hfetch3(h, i % 4) }
he = { 1 => :a, 2 => :b }
he.extend(Module.new {
  def key?(k) = :module_key
  def fetch(k, *d) = :module_fetch
})
t('Hash#key? and #fetch from an extending module') { [sp_hget3(he, 1), sp_hkey3(he, 1), sp_hfetch3(he, 1), sp_hget3(h, 1), sp_hkey3(h, 1), sp_hfetch3(h, 1)] }
warm { |i| sp_hget3(h, i % 4); sp_hkey3(h, i % 4); sp_hfetch3(h, i % 4) }
t('... hot again') { [sp_hget3(he, 1), sp_hkey3(he, 1), sp_hfetch3(he, 1), sp_hget3(h, 1), sp_hkey3(h, 1), osr_fetch_key(he, 20000)] }
# a String key with a singleton eql?, which the lookup asks
seql = "str".dup
def seql.eql?(o) = false
warm { |i| sp_hget3(h, "str") }
t('a String key with a singleton eql?') { [sp_hget3(h, seql), sp_hget3(h, "str"), sp_hget3(h, "str".dup)] }

# last: a singleton [] on one Hash stops the Hash intrinsics for good (Array's stay)
warm { |i| sp_hget(h, i % 4) }
sh = { 1 => :a }
def sh.[](k)
  :singleton_element
end
t('Hash#[] with a singleton []') { [sp_hget(sh, 1), sp_hget(h, 1)] }
warm { |i| sp_hget(h, i % 4) }
warm { |i| sp_aget(a, i % 3) }
t('Hash#[] with a singleton [], hot again') { [sp_hget(sh, 1), sp_hget(h, 1), sp_aget([4, 5], 1)] }
t('OSR Hash#[] reads after a singleton []') { [osr_hash_read({ 0 => 1, 1 => 2 }, 20000), osr_hash_read(sh, 20000)] }

# ---------------------------------------------------------------- 7f. Integer vs Float, stores, tracing

# An Integer and a Float compare exactly (rb_integer_float_cmp): a long past 2**53 is not the
# double it rounds to. x is profiled as a long, f as a Float.
def sp_lf_cmp(x, f)
  r = 0
  r += 1 if x == f
  r += 2 if x < f
  r += 4 if x <= f
  r += 8 if x > f
  r += 16 if x >= f
  r += 32 if x != f
  r += 64 if f == x
  r += 128 if f < x
  r += 256 if f <= x
  r += 512 if f > x
  r += 1024 if f >= x
  r += 2048 if f != x
  r
end

# the same with the Integer an element, which is speculated to be a number next to the Float
def sp_ef_cmp(a, f)
  r = 0
  r += 1 if a[0] == f
  r += 2 if a[0] < f
  r += 4 if a[0] <= f
  r += 8 if a[0] > f
  r += 16 if a[0] >= f
  r += 32 if a[0] != f
  r += 64 if f == a[0]
  r += 128 if f < a[0]
  r += 256 if f <= a[0]
  r += 512 if f > a[0]
  r += 1024 if f >= a[0]
  r += 2048 if f != a[0]
  r
end

# an outlined loop with an object slot (r holds nil when it turns hot) comparing a long to a Float
# every relation both ways in an outlined loop, folded into one number (x a long, f a Float: both typed)
def osr_lf_rel(xs, fs)
  i = 0
  acc = 0
  n = xs.size
  while i < n
    x = xs[i] + 0
    f = fs[i] * 1.0
    acc = (acc * 31 + (x < f ? 1 : 0) + (f <= x ? 2 : 0) + (x == f ? 4 : 0) + (f != x ? 8 : 0) + (x >= f ? 16 : 0) + (f > x ? 32 : 0)) % 1_000_003
    i += 1
  end
  acc
end

def osr_lf_cmp(big, fl, n)
  i = 0
  r = nil
  while i < n
    x = big + (i & 0)
    r = (x == fl)
    i += 1
  end
  r
end

# a parameter and a local only ever stored: carried as the boxes they are
def sp_store_param(a, n, v)
  i = 0
  while i < n
    a[i] = v
    i += 1
  end
  a
end

def sp_store_local(a, n, k)
  i = 0
  while i < n
    v = i * k
    a[i] = v
    i += 1
  end
  a
end

def sp_hash_ii(h, n)
  i = 0
  while i < n
    h[i] = i
    i += 1
  end
  h
end

def osr_store(a, n, v)
  i = 0
  while i < n
    a[i % 7] = v
    i += 1
  end
  a
end

def osr_store_local(a, n, k)
  i = 0
  while i < n
    w = i * k
    a[i % 7] = w
    i += 1
  end
  a
end

puts
puts '--- 7f. Integer against Float, values only stored, TracePoint and Coverage ---'
warm { |i| sp_lf_cmp(2**40 + i, 1.5 * i); sp_ef_cmp([i * 10**12], 1.5) }
LF_PAIRS = [[2**53 + 1, 2.0**53], [2**53 + 1, 2.0**53 + 2], [-(2**53 + 1), -(2.0**53)], [2**53, 2.0**53], [2**62, 2.0**62],
  [2**62 + 1, 2.0**62], [2**63 - 1, 2.0**63], [-2**63, -(2.0**63)], [-2**63 + 1, -(2.0**63)], [2**53 + 1, 1e15 + 0.5],
  [-(2**53 + 1), -1e15 - 0.5], [2**53 + 1, Float::NAN], [2**53 + 1, Float::INFINITY], [2**53 + 1, -Float::INFINITY],
  [2**40, 2.0**40], [2**40, 2.0**40 + 0.5], [5, 5.0], [5, Float::NAN], [2**62, 1e300], [-2**62, -1e300]]
t('Integer <=> Float, the Integer a long') { LF_PAIRS.map { |x, f| sp_lf_cmp(x, f) } }
t('... the Integer an element') { LF_PAIRS.map { |x, f| sp_ef_cmp([x], f) } }
t('... the element a Float or not a number') { [sp_ef_cmp([2.0**53], 2.0**53), sp_ef_cmp([Float::NAN], 1.0), (sp_ef_cmp([nil], 1.0) rescue $!.class), (sp_ef_cmp([2**70], 1.0) rescue $!.class)] }
# ties and near-ties: x's own double, the doubles either side of it and x's double plus a half, around
# 2**53, 3 * 2**52, 2**62 and the ends of the Int64 range
lf_near = []
[2**53, 3 * 2**52, 2**60 + 2**7, 2**62, 2**63 - 1, -(2**63), -(2**53)].each do |b|
  [-1025, -3, -1, 0, 1, 3, 1025].each do |d|
    x = (b + d).clamp(-(2**63), 2**63 - 1)
    lf_near << [x, x.to_f] << [x, x.to_f.next_float] << [x, x.to_f.prev_float] << [x, x.to_f + 0.5]
  end
end
lf_digest = ->(rs) { rs.each_slice(28).map { |sl| sl.inject(0) { |h, v| (h * 4099 + v) % 1_000_000_007 } } }
t('... ties and near-ties, the Integer a long') { lf_digest.(lf_near.map { |x, f| sp_lf_cmp(x, f) }) }
t('... ties and near-ties, the Integer an element') { lf_digest.(lf_near.map { |x, f| sp_ef_cmp([x], f) }) }
osr_lf_rel([1, 2**40], [1.5, 2.0**40])
t('... ties and near-ties, an outlined loop') { osr_lf_rel(lf_near.map(&:first) * 200, lf_near.map(&:last) * 200) }
t('OSR long == Float, r nil at entry') { [osr_lf_cmp(2**53 + 1, 2.0**53, 30000), osr_lf_cmp(2**53, 2.0**53, 30000), osr_lf_cmp(7, 7.0, 30000)] }
warm { |i| sp_store_param([0, 0, 0], 3, i * 1000); sp_store_local([0, 0, 0], 3, i); sp_hash_ii({}, 3) }
t('a parameter only stored') { [sp_store_param([0, 0], 2, 5000), sp_store_param([0, 0], 2, 2.5), sp_store_param([0], 1, "s"), sp_store_param([0], 1, nil), sp_store_param([0], 1, 2**70)] }
t('a local only stored') { [sp_store_local([0, 0, 0], 3, 7), sp_store_local([0, 0, 0], 3, 2**40), sp_store_local([0, 0], 2, 1.5)] }
t('h[i] = i') { h2 = sp_hash_ii({}, 2000); [h2.size, h2[1999], h2.keys.sum, h2.values.sum, h2.keys.all? { |k| h2[k] == k }] }
t('OSR a slot only stored') { [osr_store([0] * 7, 30000, 5000), osr_store([0] * 7, 30000, 2.5), osr_store([0] * 7, 30000, :s)] }
t('OSR a local only stored') { [osr_store_local([0] * 7, 30000, 3), osr_store_local([0] * 7, 30000, 2**40), osr_store_local([0] * 7, 30000, 0.5)] }
# A store of a value the method only stores allocates no box of its own (IronRuby: the CLR's
# allocation counter; CRuby just runs the block).
def jit_alloc
  return (yield; :ok) unless defined?(System::GC)
  b0 = System::GC.GetAllocatedBytesForCurrentThread
  yield
  b = System::GC.GetAllocatedBytesForCurrentThread - b0
  b < 8000 ? :ok : b
end
sa = [0] * 1000
warm { |i| sp_store_param(sa, 1000, 5000) }
osr_store(sa, 30000, 5000)
# (the outlined loop is entered at once now; 1000 iterations keep the generic loop's i among the cached boxes)
t('1000 stores of a parameter allocate nothing per store') { [jit_alloc { sp_store_param(sa, 1000, 5000) }, jit_alloc { osr_store(sa, 1000, 5000) }] }

# A core method made private before a method using it turns hot: called with a receiver, it raises.
def sp_priv_get(h, k)
  h[k]
end

def sp_priv_key(h, k)
  h.key?(k)
end

def sp_priv_add(a, b)
  a + b
end
pr = []
class Hash
  private :[], :key?
end
HOT.times { |i| pr[0] = (sp_priv_get({ 1 => 2 }, 1) rescue $!.class); pr[1] = (sp_priv_key({ 1 => 2 }, 1) rescue $!.class) }
class Hash
  public :[], :key?
end
class Integer
  private :+
end
HOT.times { |i| pr[2] = (sp_priv_add(i, 1) rescue $!.class) }
class Integer
  public :+
end
t('Hash#[], #key? and Integer#+ made private') { pr }
warm { |i| sp_priv_get({ 1 => 2 }, 1); sp_priv_key({ 1 => 2 }, 1); sp_priv_add(i, 1) }
t('... public again, hot') { [sp_priv_get({ 1 => 2 }, 1), sp_priv_key({ 1 => 2 }, 1), sp_priv_add(1, 2)] }

# TracePoint: a method the JIT specialized delivers :call, :line and :return to an enabled TracePoint,
# :c_call and :line alone included (neither of which changes the method version)
def sp_tr_kind(v)
  case v
  when Integer then 1
  else 2
  end
end

def sp_tr_get(h, k)
  h[k]
end

def sp_tr_add(a, b)
  a + b
end

def osr_tr_loop(n)
  i = 0
  s = 0
  while i < n
    s += i
    i += 1
  end
  s
end
TR_NAMES = [:sp_tr_kind, :sp_tr_get, :sp_tr_add, :osr_tr_loop]
th = { 1 => 2 }
warm { |i| sp_tr_kind(i); sp_tr_get(th, 1); sp_tr_add(i, 1) }
osr_tr_loop(30000)
[[:call, :line, :return, :c_call], [:line], [:call], [:c_call]].each do |events|
  counts = Hash.new(0)
  tp = TracePoint.new(*events) do |tr|
    if tr.event == :c_call
      counts[[:c_call, tr.method_id]] += 1 if tr.method_id == :[] && tr.path == __FILE__
    elsif TR_NAMES.include?(tr.method_id) && tr.path == __FILE__
      counts[[tr.event, tr.method_id]] += 1
    end
  end
  tp.enable
  200.times { |i| sp_tr_kind(i); sp_tr_get(th, 1); sp_tr_add(i, 1) }
  osr_tr_loop(3000)
  tp.disable
  t("TracePoint #{events.inspect} on specialized methods") { counts.sort_by(&:inspect) }
  warm { |i| sp_tr_kind(i); sp_tr_get(th, 1); sp_tr_add(i, 1) }
  osr_tr_loop(30000)
end
t('... specialized again') { [sp_tr_kind(1), sp_tr_get(th, 1), sp_tr_add(1, 2), osr_tr_loop(30000)] }

# :c_return is delivered for an inlined Hash#[] too; a TracePoint on :raise, :rescue or :class only,
# which the specialized code does leave running, still sees every raise (a miss deopts to the generic
# code, which raises) and the class body
def sp_tr_fetch(h, k)
  h.fetch(k)
end
warm { |i| sp_tr_fetch(th, 1) }
[[:c_return], [:raise], [:raise, :rescue, :class]].each do |events|
  counts = Hash.new(0)
  tp = TracePoint.new(*events) do |tr|
    case tr.event
    when :c_return then counts[[:c_return, tr.method_id]] += 1 if tr.method_id == :[] && tr.path == __FILE__
    when :raise, :rescue then counts[[tr.event, tr.raised_exception.class]] += 1
    else counts[[tr.event]] += 1
    end
  end
  tp.enable
  200.times { |i| sp_tr_get(th, 1); sp_tr_kind(i); (sp_tr_fetch(th, i % 2) rescue nil); osr_tr_loop(i) }
  class JitMatrixTracedClass; end
  tp.disable
  t("TracePoint #{events.inspect} on specialized methods") { counts.sort_by(&:inspect) }
end
t('... and after') { [sp_tr_kind(1), sp_tr_get(th, 1), sp_tr_fetch(th, 1), (sp_tr_fetch(th, 0) rescue $!.class)] }

# Coverage: a method in a file loaded under Coverage.start counts its lines whether or not it is hot
require 'coverage'
cov_file = "/tmp/jit-matrix-cov-#{$$}.rb"
File.write(cov_file, <<~RUBY)
  def cov_kind(v)
    case v
    when Integer then 1
    when String then 2
    else 3
    end
  end
  def cov_add(a, b)
    a + b
  end
  def cov_loop(n)
    i = 0
    while i < n
      i += 1
    end
    i
  end
RUBY
Coverage.start(lines: true)
load cov_file
2000.times { |i| cov_kind(i); cov_kind("s"); cov_add(i, 1) }
cov_loop(50000)
t('Coverage of hot methods and loops') { Coverage.result[cov_file][:lines] }
File.delete(cov_file)

# An attr read on a local assigned once from another attr read (`i = m.a; i.x'): the local is typed
# by the profiled m's instance variable, and the read checks the class it finds there. Then a
# receiver without the readers, an Integer, Bignums, the reader redefined, a singleton method.
class JitLocV; attr_reader :x, :y; def initialize(x, y) = (@x = x; @y = y); end
class JitLocM; attr_reader :a, :b; def initialize(a, b) = (@a = a; @b = b); end
class JitLocW; def x; 7; end; def y; 1.5; end; end
JIT_LOC_LIM = 100.0
def sp_attr_of_local(v, m)
  i = m.a
  j = m.b
  d = j.x - i.x
  return false if v.x > JIT_LOC_LIM
  d / (i.y + 1.0) < v.y
end
loc = []
3000.times do |k|
  m = JitLocM.new(JitLocV.new(k * 0.5, 2.0), JitLocV.new(k * 1.5, 3.0))
  m = JitLocM.new(JitLocW.new, JitLocV.new(1, 2)) if k == 1500
  m = JitLocM.new(JitLocV.new(2**70, 1.0), JitLocV.new(2**71, 0.5)) if k == 1700
  JitLocV.class_eval { def x; @x + @x; end } if k == 2000
  m.a.define_singleton_method(:y) { -5.0 } if k == 2500
  loc << sp_attr_of_local(JitLocV.new(k % 150 * 1.0, k * 0.5), m) if k % 100 == 0 || (1490..1510).include?(k) || k == 1700
end
t('attr read of a local assigned from an attr read') { loc }
t('... of a nil') { sp_attr_of_local(JitLocV.new(1.0, 1.0), JitLocM.new(JitLocV.new(nil, 1), JitLocV.new(1.0, 1))) }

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
t('opt default after + redefinition') { [sp_opt_plus(3), sp_opt_plus(1), sp_opt_plus(3, 0)] }
warm { |i| sp_opt_plus(i) }
t('opt default after + redefinition, hot again') { [sp_opt_plus(3), sp_opt_plus(1)] }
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

# ---------------------------------------------------------------- 9. refinements

def sp_before_refine(n)
  return n + 1
end

def sp_case_before_refine(v)
  case v
  when Integer then :int
  when 1..5 then :range
  when :s then :sym
  when String then :str
  else :other
  end
end

def sp_hash_before_refine(h, k)
  h[k]
end

puts
puts '--- 9. refinements: a body binds its operators and self-calls under the ones active where it was defined ---'
warm { |i| sp_before_refine(i) }
warm { |i| sp_case_before_refine([1, "s", :s, 2.0][i % 4]) }
warm { |i| sp_hash_before_refine({ 1 => 2 }, i % 2) }
t('specialized before any refinement') { sp_before_refine(41) }
t('case and Hash#[] specialized before any refinement') { [1, "s", :s, 2.0].map { |v| sp_case_before_refine(v) } + [sp_hash_before_refine({ 1 => 2 }, 1)] }
module JitRefine
  refine Integer do
    def +(o)
      "refined(#{self}, #{o})"
    end
  end
end

# defined after a refinement exists, but where none is active: specialized, and unrefined
def sp_after_refine(n)
  return n + 1
end
warm { |i| sp_after_refine(i) }
t('defined after the refinement, where it is not used') { sp_after_refine(41) }

# Module#using in a class body is active to the end of that body, and nowhere else.
class JitRefinedUser
  using JitRefine
  def no_refined_plus(n)
    return n + 1
  end

  # the refinement has no #*: the operator is still the built-in one here
  def sp_unrefined_op_in_refined_scope(n)
    return n * 2
  end
end
jr = JitRefinedUser.new
warm { |i| jr.no_refined_plus(i) }
t('a method defined where + is refined') { jr.no_refined_plus(41) }
warm { |i| jr.sp_unrefined_op_in_refined_scope(i) }
t('an operator the refinement does not have') { jr.sp_unrefined_op_in_refined_scope(21) }
t('the one defined before still unrefined') { sp_before_refine(41) }
warm { |i| sp_before_refine(i) }
t('and stays unrefined when hot again') { sp_before_refine(41) }
t('nor is the one defined after') { sp_after_refine(41) }

# refinements of the methods case/when and the Hash intrinsics stand for
module JitRefineCase
  refine Integer.singleton_class do
    def ===(o)
      o == :refined_int || super
    end
  end
  refine Hash do
    def [](k)
      k == :refined_key ? :refined_element : super
    end
  end
  refine Symbol do
    def ===(o)
      o == "s" || super
    end
  end
end

class JitRefinedCaseUser
  using JitRefineCase
  def sp_case_refined(v)
    case v
    when Integer then :int
    when :s then :sym
    else :other
    end
  end

  def sp_hash_refined(h, k)
    h[k]
  end

  def osr_refined(h, n)
    i = 0
    s = 0
    while i < n
      s += 1 if h[:refined_key] == :refined_element
      s += 2 if (case :refined_int when Integer then true else false end)
      i += 1
    end
    s
  end
end
jrc = JitRefinedCaseUser.new
warm { |i| jrc.sp_case_refined([1, :s, "s", :refined_int][i % 4]); jrc.sp_hash_refined({ 1 => 2 }, i % 2) }
t('case/when where === is refined') { [1, :s, "s", :refined_int, 2.0].map { |v| jrc.sp_case_refined(v) } }
t('Hash#[] where it is refined') { [jrc.sp_hash_refined({ 1 => 2 }, 1), jrc.sp_hash_refined({ 1 => 2 }, :refined_key)] }
t('an outlined loop where both are refined') { jrc.osr_refined({}, 20000) }
t('outside the refined scope') { [:refined_int, "s", 1].map { |v| sp_case_before_refine(v) } + [sp_hash_before_refine({}, :refined_key)] }
warm { |i| sp_case_before_refine([1, "s", :s, 2.0][i % 4]); sp_hash_before_refine({ 1 => 2 }, i % 2) }
t('outside the refined scope, hot again') { [:refined_int, "s", 1].map { |v| sp_case_before_refine(v) } + [sp_hash_before_refine({}, :refined_key)] }

# A method arriving in an active refinement after a body using its name was specialized.
# (Integer#- stays replaced from section 8, so this one is about #*.)
module JitRefineLater
  LATER = refine(Integer) { def jit_later_unused; end }
end
class JitRefineLaterUser
  using JitRefineLater
  def sp_times_until_refined(n)
    return n * 3
  end
end
jl = JitRefineLaterUser.new
warm { |i| jl.sp_times_until_refined(i) }
t('times before the refinement has it') { jl.sp_times_until_refined(14) }
JitRefineLater::LATER.send(:define_method, :*) { |o| "later(#{self}, #{o})" }
t('times once the refinement has it') { jl.sp_times_until_refined(14) }
warm { |i| jl.sp_times_until_refined(i) }
t('and when hot again') { jl.sp_times_until_refined(14) }
t('times elsewhere unrefined') { 14 * 3 }

# A self-call whose name the active refinement supplies is the refinement's method.
class JitSelfRefined
  def sp_count(n)
    return n if n <= 0
    return sp_count(n + -1)
  end
end
module JitSelfRefine
  refine(JitSelfRefined) { def sp_count(n) = :refined_count }
end
class JitSelfRefined
  using JitSelfRefine
  def no_count_refined(n)
    return n if n <= 0
    return sp_count(n + -1)
  end
end
js = JitSelfRefined.new
warm { |i| js.sp_count(i % 5) }
t('self-call defined before the refinement') { js.sp_count(3) }
warm { |i| js.no_count_refined(i % 5) }
t('a call of the refined name where it is used') { js.no_count_refined(2) }

# Instance variables as operands: typed by what the receiver's variable held when the method
# turned hot, read through a guard that deopts when it holds anything else.
class JitIVarOperands
  def initialize(a, b); @a = a; @b = b; end
  attr_writer :a, :b
  def sp_sum; @a + @b; end
  def sp_mod; @a % @b; end
  def sp_same; @a == @b; end
  def sp_less(o); @a < o; end
  def sp_scaled; @a * 3 + @b; end
  def sp_div; @a / @b; end
end
io = JitIVarOperands.new(9, 4)
warm { |i| io.sp_sum; io.sp_same; io.sp_less(i); io.sp_scaled; io.sp_div }
t('ivar operands, Integers') { [io.sp_sum, io.sp_same, io.sp_less(10), io.sp_scaled, io.sp_div] }
io.a = 2**62; io.b = -(2**62)
t('ivar operands overflowing into Bignum') { [io.sp_sum, io.sp_same, io.sp_less(10), io.sp_scaled, io.sp_div] }
io.a = 2**80
t('ivar operand a Bignum') { [io.sp_sum, io.sp_same, io.sp_less(10), io.sp_scaled] }
io.a = 7.5; io.b = 2
t('ivar operand a Float') { [io.sp_sum, io.sp_same, io.sp_less(10), io.sp_scaled, io.sp_div] }
io.a = 7; io.b = 0
t('ivar divisor zero') { io.sp_div }
io.a = nil
t('ivar operand nil') { io.sp_sum }
io.a = "s"
t('ivar operand a String') { [io.sp_same, io.sp_scaled] }
io.a = 1; io.b = 1
warm { |i| io.sp_mod; io.sp_same }
class Integer; alias_method :jit_iv_mod, :%; def %(o) = :redefined_mod; end
t('Integer#% redefined under an ivar operand') { io.sp_mod }
class Integer; alias_method :%, :jit_iv_mod; end
t('and restored') { io.sp_mod }
fo = JitIVarOperands.new(5, 1).freeze
t('frozen receiver reads') { [fo.sp_sum, fo.sp_less(6)] }
class JitIVarOperandsSub < JitIVarOperands
  def sp_sum; super * 10; end
end
t('subclass overriding the method') { JitIVarOperandsSub.new(5, 1).sp_sum }

# `!@x': speculated true/false/nil, whose #! is BasicObject's.
class JitIVarNot
  def initialize; @h = false; @p = true; @w = false; end
  attr_writer :h, :p, :w
  def sp_holding_or_waiting; @h || (!@p && @w); end
  def sp_waiting_with_packet; @p && @w && !@h; end
end
nt = JitIVarNot.new
warm { |i| nt.sp_holding_or_waiting; nt.sp_waiting_with_packet }
t('! of ivars') { [nt.sp_holding_or_waiting, nt.sp_waiting_with_packet] }
nt.h = nil; nt.p = nil; nt.w = :x
t('! of nil ivars') { [nt.sp_holding_or_waiting, nt.sp_waiting_with_packet] }
bang = Object.new; def bang.! = :custom_bang
nt.h = bang; nt.p = true; nt.w = 1
t('! of an object with its own #!') { nt.sp_waiting_with_packet }
nt.h = false; nt.p = false; nt.w = true
warm { |i| nt.sp_holding_or_waiting }
# false, where the built-in gives true: a body that ignored the replacement would answer differently
class FalseClass; def ! = false; end
t('FalseClass#! redefined') { nt.sp_holding_or_waiting }
class FalseClass; remove_method :!; end
t('and removed') { nt.sp_holding_or_waiting }

# Instance variable writes in a body that can deopt: allowed while every deopt comes before the
# first write (no loop, no self-call); the guards here all run before the store.
class JitIVarWrites
  def initialize; @seed = 74755; @n = 0; @f = 1.0; @log = []; end
  attr_accessor :seed, :n, :f
  def sp_next; @seed = ((@seed * 1309) + 13849) & 65535; end
  def sp_inc(d); @n += d; end
  def sp_fscale; @f *= 2; end
  def no_two_writes(d); @n += d; @seed += d; end   # the second guard is after the first write
end
iw = JitIVarWrites.new
warm { |i| iw.sp_next; iw.sp_inc(1); iw.sp_fscale; iw.no_two_writes(1) }
t('ivar writes, hot') { [iw.sp_next, iw.sp_inc(3), iw.n, iw.seed] }
iw.n = 2**62
t('ivar op-assign overflowing') { [iw.sp_inc(2**62), iw.n] }
iw.n = 1.5
t('ivar op-assign on a Float') { [iw.sp_inc(1), iw.n] }
iw.n = "s"
t('ivar op-assign on a String') { iw.sp_inc(1) }
t('the String left alone') { iw.n }
iw.n = 5; iw.seed = "x"
t('second guard fails after the first write') { iw.no_two_writes(1) }
t('first write kept') { iw.n }
iw.n = 1; iw.seed = 1
iw.freeze
t('op-assign on a frozen receiver') { iw.sp_inc(1) }
t('frozen value unchanged') { iw.n }

# attr_reader / attr_writer calls in a method: the reader's instance variable read and the writer's
# store, under a check of the receiver's class and the global method version on every call.
class JitAttrVar
  attr_accessor :value
  def initialize(v); @value = v; end
end
class JitAttrUser
  attr_reader :strength
  def initialize(s, a, b); @strength = s; @a = a; @b = b; @dir = :forward; end
  attr_writer :dir
  def sp_stronger(o); @strength < o.strength; end
  def sp_copy
    if @dir == :forward
      @b.value = @a.value
    else
      @a.value = @b.value
    end
  end
  def sp_scale(k); @b.value = @a.value * k + 1; end
  def sp_self_read; strength + 1; end
end
a1 = JitAttrVar.new(3); b1 = JitAttrVar.new(0)
u1 = JitAttrUser.new(2, a1, b1); u2 = JitAttrUser.new(5, a1, b1)
warm { |i| u1.sp_stronger(u2); u1.sp_copy; u1.sp_scale(i); u1.sp_self_read }
t('attr reads and writes, hot') { [u1.sp_stronger(u2), u1.sp_copy, b1.value, u1.sp_scale(2), b1.value, u1.sp_self_read] }
u1.dir = :back; b1.value = 9
t('the other arm') { [u1.sp_copy, a1.value] }
u1.dir = :forward
a1.value = 2**62
t('attr value overflowing') { [u1.sp_scale(4), b1.value] }
a1.value = 1.5
t('attr value a Float') { [u1.sp_scale(2), u1.sp_copy] }
a1.value = 3
other = Struct.new(:strength).new(7)
t('a receiver of another class') { u1.sp_stronger(other) }
def u2.strength = 100
t('a singleton reader') { u1.sp_stronger(u2) }
class JitAttrVar; def value = :redefined_value; end
t('the reader redefined') { [u1.sp_copy, b1.instance_variable_get(:@value)] }
class JitAttrVar; remove_method :value; attr_reader :value; end
t('and restored') { u1.sp_copy }
class JitAttrVar; private :value=; end
t('the writer made private') { u1.sp_copy }
class JitAttrVar; public :value=; end
b1.freeze
t('a frozen receiver of the writer') { u1.sp_copy }
t('frozen value unchanged') { b1.value }
class JitAttrVar; def method_missing(*) = :mm; end
c1 = JitAttrUser.new(1, BasicObject.new, JitAttrVar.new(0))
t('a BasicObject receiver') { c1.sp_copy }

# Identity compares on receivers of every kind at one site (JitRuntime.IsIdentical/IsNil): nil,
# true, false and Symbols take their class without a lookup, Symbols under a binding of their own.
class JitIdent
  def initialize(d, x) = (@d = d; @x = x)
  def sp_fwd = @d == :forward
  def sp_nn = @x != nil
  def sp_eq(o) = @x.equal?(o)
  def sp_isnil = @x.nil?
  def all = [sp_fwd, sp_nn, sp_eq(:forward), sp_isnil]
end
ids = [nil, true, false, :forward, :back, 1, 2**40, 1.5, "s", Object.new, JitIdent].map { |v| JitIdent.new(v, v) }
warm { |i| ids[i % 4].all; ids[3].all }
t('identity compares, mixed receivers') { ids.map { |o| o.all[0..1] + [o.sp_isnil] } }
class NilClass; alias_method :jit_saved_nil?, :nil?; def nil? = :nil_redefined; end
t('NilClass#nil? redefined') { ids.first(5).map(&:sp_isnil) }
class NilClass; alias_method :nil?, :jit_saved_nil?; end
t('and restored') { ids.first(5).map(&:sp_isnil) }
class Symbol; alias_method :jit_saved_eq, :==; def ==(o) = :sym_eq; end
t('Symbol#== redefined') { ids.map(&:sp_fwd) }
class Symbol; alias_method :==, :jit_saved_eq; end
t('and restored') { ids.map(&:sp_fwd) }
class BasicObject; alias_method :jit_saved_eq, :==; def ==(o) = :bo_eq; end
t('BasicObject#== redefined') { ids.map { |o| [o.sp_fwd, o.sp_nn] } }
class BasicObject; alias_method :==, :jit_saved_eq; end
t('and restored') { ids.map { |o| [o.sp_fwd, o.sp_nn] } }
def nil.jit_probe = 1
t('def nil.x then nil?') { [ids[0].sp_isnil, ids[0].sp_nn, nil.jit_probe] }
t('a singleton on a Symbol') { sy = :forward; sy.define_singleton_method(:x) { 1 } rescue $!.class }

# Inlined attr reads/writes (JitRuntime.ReadSelfAttr/WriteAttr fast paths): shape changes, a
# removed variable, a frozen receiver, a subclass with another slot order.
class JitIv
  attr_accessor :a, :b
  def initialize(a, b) = (@a = a; @b = b)
end
class JitIvSub < JitIv
  def initialize(a, b) = (@z = 0; @b = b; @a = a)
end
class JitIvUser
  def initialize(o) = (@o = o; @n = 0; @m = 1; @k = 2)
  def sp_move
    @o.b = @o.a
    nil
  end
  attr_writer :o
end
iv = JitIv.new(1, 2); u = JitIvUser.new(iv)
warm { u.sp_move }
t('inline attr, hot') { iv.a = 4; [u.sp_move, iv.b] }
u.o = JitIvSub.new(10, 0)
t('a subclass with another slot order') { [u.sp_move, u.instance_variable_get(:@o).b] }
iv.instance_variable_set(:@c, 5); u.o = iv
t('a shape grown') { [u.sp_move, iv.b] }
iv.remove_instance_variable(:@a)
t('the read variable removed') { u.sp_move rescue $!.class }
iv.a = 4; iv.remove_instance_variable(:@b)
t('the written variable removed') { [u.sp_move, iv.b] }
iv.freeze
t('a frozen receiver') { [(u.sp_move rescue $!.class), iv.b] }

# ---------------------------------------------------------------- review of #215
# `!(a && b)' calls #! on b's value when a is truthy: a compiled body may only take the truth
# of booleans for it, not an object's, whose class can have a #! of its own.
class JitNotOdd; def !; :custom; end; end
class JitNotHolder
  def initialize(x) = (@x = x)
  def no_not_and = !(true && @x)
  def no_not_or = !(false || @x)
  def sp_not_bools(a, b) = !(a > 1 && b > 1)
end
nh = [JitNotHolder.new(JitNotOdd.new), JitNotHolder.new(nil), JitNotHolder.new(1), JitNotHolder.new(false)]
warm { |i| nh[i % 4].no_not_and; nh[i % 4].no_not_or; nh[0].sp_not_bools(i, 2) }
t('!(true && @x) with a #! of its own') { nh.map(&:no_not_and) }
t('!(false || @x) with a #! of its own') { nh.map(&:no_not_or) }
t('!(a > 1 && b > 1)') { [nh[0].sp_not_bools(2, 2), nh[0].sp_not_bools(0, 2)] }

# An attribute written on another object, then a write to self that fails on a frozen self:
# the body must not be run again from the start, which would write the attribute twice.
class JitRwValue; attr_accessor :value; def initialize = (@value = 0); end
class JitRwOwner
  def no_attr_then_ivar(o)
    o.value = o.value + 1
    @x = 1
  end
  def no_new_then_ivar
    @made = JitRwValue.new
    @y = 2
  end
end
rw = JitRwOwner.new; rv = JitRwValue.new
warm { rw.no_attr_then_ivar(rv); rw.no_new_then_ivar }
t('attr write on another object, then ivar write') { rv.value }
rw.freeze
t('the same with self frozen: one write, then FrozenError') { [(rw.no_attr_then_ivar(rv) rescue $!.class), rv.value] }
t('C.new, then ivar write, self frozen') { rw.no_new_then_ivar rescue $!.class }

# The stub's three settled-or-not states, each changed after the fact: a method the JIT declined
# (tr_declined: settled on its generic body, which call sites then call without the trampoline), one
# retired for deopting on every call (tr_retired: cooling) and one specialized (tr_spec: call sites
# call its entry). Each is then redefined, made private, given a singleton override, refined, and
# called through send and Method objects taken before and after, with TracePoint on.
module JitTrampMatrix
  class Holder
    def initialize = (@a = 1; @s = "abc")
    def tr_spec = @a == 1
    def tr_declined(x) = (@i = x; @s[0])
    def tr_retired(x) = x * x * x * x
  end
  def self.probe(o, before)
    [o.tr_spec, o.tr_declined(1), o.tr_retired(3), o.send(:tr_spec), o.__send__(:tr_declined, 2),
     o.public_send(:tr_retired, 2), before.map(&:call), Holder.instance_method(:tr_spec).bind(o).call,
     o.method(:tr_declined).call(5), o.method(:tr_spec).owner == Holder, o.method(:tr_declined).arity]
  end
end
module JitTrampRefine
  refine JitTrampMatrix::Holder do
    def tr_spec = :refined
    def tr_declined(x) = :refined
  end
end
tm = JitTrampMatrix::Holder.new
warm { |i| tm.tr_spec; tm.tr_declined(i); tm.tr_retired(2**20 + i) }
tm_m = tm.method(:tr_declined)
tm_before = [tm.method(:tr_spec), -> { tm_m.call(1) }, -> { tm.tr_retired(7) }]
t('tramp: after warm-up') { JitTrampMatrix.probe(tm, tm_before) }
tm_calls = []
tm_tp = TracePoint.new(:call, :return) { |x| tm_calls << [x.event, x.method_id] if x.method_id.to_s.start_with?('tr_') }
t('tramp: TracePoint on the hot methods') { tm_tp.enable { JitTrampMatrix.probe(tm, []) }; tm_calls.uniq }
tm_s = JitTrampMatrix::Holder.new
def tm_s.tr_spec = :single
def tm_s.tr_declined(x) = :single
def tm_s.tr_retired(x) = :single
t('tramp: singleton overrides') { [JitTrampMatrix.probe(tm_s, []), JitTrampMatrix.probe(tm, [])] }
t('tramp: refined') do
  Module.new { using JitTrampRefine; tm.instance_variable_set(:@r, [tm.tr_spec, tm.tr_declined(1), tm.send(:tr_spec)]) }
  tm.instance_variable_get(:@r) + [tm.tr_spec]
end
class JitTrampMatrix::Holder
  private :tr_spec, :tr_declined, :tr_retired
end
t('tramp: made private') { [(tm.tr_spec rescue $!.class), (tm.tr_declined(1) rescue $!.class), (tm.tr_retired(1) rescue $!.class), tm.send(:tr_spec), tm_before[0].call] }
class JitTrampMatrix::Holder
  public :tr_spec, :tr_declined, :tr_retired
  def tr_spec = :redefined
  def tr_declined(x) = :redefined
  def tr_retired(x) = :redefined
end
t('tramp: redefined, next call') { JitTrampMatrix.probe(tm, tm_before) rescue [$!.class, $!.message[0, 40]] }
t('tramp: redefined, plain calls') { [tm.tr_spec, tm.tr_declined(1), tm.tr_retired(1), tm_before[0].call, tm_before[1].call] }
class JitTrampMatrix::Holder
  alias_method :tr_spec, :tr_retired
  define_method(:tr_declined) { |x| [:defined, x] }
end
t('tramp: aliased and define_method') { [tm.tr_spec(2), tm.tr_declined(4), tm.method(:tr_spec).name, tm.method(:tr_spec).original_name] }
# ---------------------------------------------------------------- second review of #215
# The hash query's helper deopts after its arguments have run: an argument with an effect
# must not be evaluated a second time by the generic body.
class JitFetchDefault
  attr_reader :n
  def initialize = (@n = 0)
  def no_fetch_default(h, k) = h.fetch(k, @n += 1)
end
fd = JitFetchDefault.new; fh = { a: 1 }
warm { fd.no_fetch_default(fh, :a) }
t('fetch(nil, @n += 1): the default evaluated once') { [fd.no_fetch_default(fh, nil), fd.n] }
t('fetch(:zz, @n += 1)') { [fd.no_fetch_default(fh, :zz), fd.n] }

# A construction ends its own invocation, not the outer ones of a body that calls itself:
# an initialize that redefines an operator must be seen by them.
$jit_redef_plus = false
class JitCtorRedef
  attr_reader :x
  def initialize(x)
    @x = x
    if $jit_redef_plus && x == 1.0
      $jit_redef_plus = false
      Float.class_eval { alias_method :__jit_old_plus, :+; def +(o) = 100.0 }
    end
  end
end
class JitCtorMaker
  def no_make(n)
    no_make(n - 1.0) if n > 0.0
    JitCtorRedef.new(n + 1.0)
  end
end
cm = JitCtorMaker.new
warm { cm.no_make(2.0) }
$jit_redef_plus = true
ctor_x = cm.no_make(2.0).x
Float.class_eval { alias_method :+, :__jit_old_plus; remove_method :__jit_old_plus }
t('Float#+ redefined by an inner initialize') { ctor_x }

# An initialize that constructs again recurses through the direct construction: SystemStackError.
class JitCtorDeep; def initialize(n) = JitCtorDeep.new(n + 1); end
t('initialize constructing without end') { begin; JitCtorDeep.new(0); :returned; rescue SystemStackError => e; e.class; end }

# A swap: the first element store goes unlogged and the last one may not deopt, so a store the
# fast path cannot make after the first (growing the array, an index that raises, a frozen
# array, Array#[]= redefined) is an ordinary call of []=, and the first store is not made twice.
class JitSwapLast
  attr_accessor :v
  def initialize = (@v = [0, 1, 2, 3, 4, 5])
  def sp_swap(i, j)
    tmp = @v[i]
    @v[i] = @v[j]
    @v[j] = tmp
  end
  def sp_swap_then_ivar(i, j)
    tmp = @v[i]
    @v[i] = @v[j]
    @w = 1
    @v[j] = tmp
  end
end
sw = JitSwapLast.new
warm { sw.sp_swap(1, 4); sw.sp_swap_then_ivar(2, 3) }
t('swap that grows the array') { sw.v = (0..5).to_a; sw.sp_swap(1, 9); sw.v }
t('swap whose last index raises') { sw.v = (0..5).to_a; [(sw.sp_swap(2, -20) rescue $!.class), sw.v] }
t('swap on a Hash') { sw.v = { 1 => :a, 2 => :b }; sw.sp_swap(1, 2); sw.v }
t('swap then ivar write, self frozen') { s2 = JitSwapLast.new; s2.freeze; [(s2.sp_swap_then_ivar(0, 1) rescue $!.class), s2.v] }
class JitSwapArray < Array; def []=(i, x); super(i, x * 10); end; end
t('swap on an Array subclass') { sw.v = JitSwapArray[1, 2, 3]; sw.sp_swap(0, 2); sw.v }

# An attr WRITE on a local assigned once from an attr read (`c = h.a; c.v = x'): the profile that
# types the local's reads types the receiver of the store too, and a store is an effect. The
# leaf frozen (FrozenError, nothing written), a leaf with a writer method of its own, the writer
# redefined, a singleton writer; and the shapes where something that can fail follows the store,
# which must make it once.
class JitLwLeaf; attr_accessor :v, :w; def initialize(v, w = 0) = (@v = v; @w = w); end
class JitLwOther; attr_reader :n, :v; def initialize = (@n = 0; @v = 7); def v=(x); @n += 1; @v = x; end; end
class JitLwHolder
  attr_accessor :a, :b, :x
  def initialize(a, b) = (@a = a; @b = b; @x = 0)
  def sp_local_write(val); c = self.a; c.v = val; end
  def sp_local_inc; c = self.a; c.v = c.v + 1; end
  def no_local_inc_then_read; c = self.a; c.v = c.v + 1; d = self.b; d.w; end
  def no_local_inc_then_ivar; c = self.a; c.v = c.v + 1; @x = 1; end
end
lw = JitLwHolder.new(JitLwLeaf.new(0), JitLwLeaf.new(2, 5))
warm { |i| lw.sp_local_write(i); lw.sp_local_inc; lw.no_local_inc_then_read; lw.no_local_inc_then_ivar }
t('attr write on a local assigned from an attr read') { lw.a.v }
t('... read-modify-write') { [lw.sp_local_inc, lw.a.v] }
lw.a.freeze
t('... the leaf frozen: nothing written') { [(lw.sp_local_write(99) rescue $!.class), (lw.sp_local_inc rescue $!.class), lw.a.v] }
lw.a = JitLwOther.new
t('... a leaf with a writer method of its own') { lw.sp_local_write(5); lw.sp_local_inc; [lw.a.n, lw.a.v] }
lw.a = JitLwLeaf.new(1)
JitLwLeaf.class_eval { def v=(x); @v = x * 2; end }
t('... the writer redefined') { lw.sp_local_write(3); lw.a.v }
JitLwLeaf.class_eval { attr_writer :v }
lw.a.define_singleton_method(:v=) { |x| @v = -x }
t('... a singleton writer') { lw.sp_local_write(4); lw.a.v }
lw.a = JitLwLeaf.new(0)
lw.b = JitLwOther.new
t('a store, then a call that fails: one store') { [(lw.no_local_inc_then_read rescue $!.class), lw.a.v] }
lw.b = nil
t('... on nil') { [(lw.no_local_inc_then_read rescue $!.class), lw.a.v] }
lw.freeze
t('a store, then an ivar write on a frozen self: one store') { [(lw.no_local_inc_then_ivar rescue $!.class), lw.a.v] }

# The store a method ends with, after an unlogged first store, on a receiver the fast path
# cannot store into: an ordinary call of []=, which must find a Hash's, a subclass's, one that
# answers something else, a private one (NoMethodError), one that raises and method_missing,
# and must leave the first store made, once. Then Array#[]= itself redefined and restored.
class JitTwoSub < Array; def []=(i, x); super(i, [x]); end; end
class JitTwoRet; def initialize = (@h = {}); def []=(i, x); @h[i] = x; :ret; end; def to_a = @h.sort; end
class JitTwoPriv; private def []=(i, x); end; end
class JitTwoRaise; def []=(i, x); raise ArgumentError, "no #{i}"; end; end
class JitTwoMissing; attr_reader :l; def initialize = (@l = []); def method_missing(n, *a) = (@l << [n, a]; :mm); def respond_to_missing?(*) = true; end
class JitTwo
  attr_accessor :v, :w
  def initialize = (@v = [1, 2, 3]; @w = [10, 20, 30])
  def sp_two_stores(i, j, x); @v[i] = x; @w[j] = x; end
end
tw = JitTwo.new
warm { |i| tw.sp_two_stores(i % 3, (i + 1) % 3, i) }
two = ->(w, j = 1) { tw.v = [1, 2, 3]; tw.w = w; [(tw.sp_two_stores(0, j, 7) rescue $!.class), tw.v] }
t('two stores, the last on another Array') { w = [10, 20, 30]; [two.(w), w] }
t('... that grows it') { w = [10]; [two.(w, 4), w] }
t('... an index too small') { w = [10]; [two.(w, -5), w] }
t('... a frozen Array') { w = [10, 20].freeze; [two.(w), w] }
t('... a Hash') { w = { 1 => :b }; [two.(w), w] }
t('... an Array subclass with its own []=') { w = JitTwoSub.new([7, 8, 9]); [two.(w), w] }
t('... an object whose []= answers something else') { w = JitTwoRet.new; [two.(w), w.to_a] }
t('... a private []=') { two.(JitTwoPriv.new) }
t('... a []= that raises') { two.(JitTwoRaise.new) }
t('... method_missing') { w = JitTwoMissing.new; [two.(w), w.l] }
t('... nil') { two.(nil) }
t('... the first Array itself') { tw.v = [1, 2, 3]; tw.w = tw.v; [tw.sp_two_stores(0, 2, 7), tw.v] }
class Array; alias_method :__jit_two_set, :[]=; def []=(*a); $jit_two_sets = ($jit_two_sets || 0) + 1; __jit_two_set(*a); end; end
t('Array#[]= redefined: both stores call it') { w = [10, 20, 30]; r = two.(w); class Array; alias_method :[]=, :__jit_two_set; remove_method :__jit_two_set; end; [r, w, $jit_two_sets] }
t('... and restored') { w = [10, 20, 30]; [two.(w), w, $jit_two_sets] }

# ---------------------------------------------------------------- Math.sqrt
# Inlined (JitCompiler.EmitMathSqrt) while the constant Math resolves to a module whose public
# singleton sqrt is the library one. Every edge of RubyMath.Sqrt: an Integer, a Bignum, -0.0, NaN,
# a negative argument (a deopt, then Math::DomainError), nil and a String (TypeError), a Rational;
# then Math.sqrt redefined and restored, Math shadowed by a constant in an enclosing module,
# a refinement of Math's singleton class, and the singleton method removed.
puts '--- Math.sqrt ---'
class JitSqrtV; def initialize(x) = (@x = x); def sp_sqrt_ivar = Math.sqrt(@x * @x + 1.0); end
def sp_sqrt(x) = Math.sqrt(x)
def sp_sqrt_global(x) = ::Math.sqrt(x) + 1
def sp_sqrt_loop(a)
  s = 0.0
  i = 0
  while i < a.size
    s += Math.sqrt(a[i])
    i += 1
  end
  s
end
module JitSqrtScope; def self.sp_sqrt(x) = Math.sqrt(x); end
module JitSqrtRef
  refine Math.singleton_class do
    def sqrt(x) = :refined
  end
end
module JitSqrtRefUser; using JitSqrtRef; def self.no_sqrt(x) = Math.sqrt(x); end
sv = JitSqrtV.new(3.0)
warm { |i| sp_sqrt(i * 1.5); sp_sqrt_global(i * 0.5); sv.sp_sqrt_ivar; sp_sqrt_loop([1.0, 4.0, i, 9.0]); JitSqrtScope.sp_sqrt(i * 2.0); JitSqrtRefUser.no_sqrt(i * 1.0) }
t('Math.sqrt of a Float') { sp_sqrt(2.0) }
t('... of an Integer') { sp_sqrt(16) }
t('... of a large Integer') { sp_sqrt(2**62 + 1) }
t('... of a Bignum') { sp_sqrt(2**70) }
t('... of -0.0') { sp_sqrt(-0.0) }
t('... of NaN') { sp_sqrt(Float::NAN).nan? }
t('... of Infinity') { sp_sqrt(Float::INFINITY) }
t('... of a negative Float') { sp_sqrt(-1.0) }
t('... of a negative Integer') { sp_sqrt(-4) }
t('... the DomainError message') { begin; sp_sqrt(-2.5); rescue Math::DomainError => e; e.message; end }
t('... of nil') { sp_sqrt(nil) }
t('... of a String') { sp_sqrt("4") }
t('... of a Rational') { sp_sqrt(1/4r) }
t('::Math.sqrt') { sp_sqrt_global(9) }
t('... on an instance variable') { sv.sp_sqrt_ivar }
t('... in a while loop') { sp_sqrt_loop([1.0, 4.0, 9, 2**70]) }
t('... in a while loop, a negative element') { sp_sqrt_loop([1.0, 4.0, -9.0]) }
t('... in a while loop, nil') { sp_sqrt_loop([1.0, nil]) }
t('... under a refinement of Math') { JitSqrtRefUser.no_sqrt(4.0) }
class << Math; alias_method :__jit_sqrt, :sqrt; def sqrt(x) = :redefined; end
t('Math.sqrt redefined') { [sp_sqrt(4.0), (sp_sqrt_loop([1.0]) rescue $!.class), sv.sp_sqrt_ivar, (sp_sqrt_global(1) rescue $!.class)] }
class << Math; alias_method :sqrt, :__jit_sqrt; remove_method :__jit_sqrt; end
t('... and restored') { [sp_sqrt(4.0), sp_sqrt_loop([1.0, 4.0]), sv.sp_sqrt_ivar] }
module JitSqrtScope; Math = Struct.new(:k) { def sqrt(x) = [:shadow, x] }.new(1); end
t('Math shadowed in an enclosing module') { JitSqrtScope.sp_sqrt(4.0) }
warm { |i| sp_sqrt(i * 1.5) }
Math.singleton_class.send(:remove_method, :sqrt)
t('Math.sqrt removed') { sp_sqrt(4.0) }

# The stub's states reached by keyword methods and constructors (hunt of round six): a keyword method
# declined (settled, which JitKeywordCall takes for given up), an initialize, a retired method, each
# called with and without keywords, through Method and UnboundMethod objects taken before warming,
# through alias_method and define_method copies, a subclass's super, a singleton override, then
# redefined, made private and given a prepended initialize.
class JitSettleK
  def initialize(a = 1) = (@i = a; @s = "abc"; @t = @s[0])
  attr_reader :i, :t
  def dc(x) = (@i = x; @s[0])
  def kd(x, k: 1) = (@i = x; @s[k])
  def rt(x) = x * x * x * x
end
sk = JitSettleK.new
sk_early = [sk.method(:dc), JitSettleK.instance_method(:kd), sk.method(:rt).to_proc, JitSettleK.method(:new)]
3.times { warm { |i| sk.dc(i); sk.kd(i); sk.kd(i, k: 2); sk.rt(2**20 + i); JitSettleK.new(i) } }
t('settle: after warm-up') { [sk.dc(1), sk.kd(1), sk.kd(1, k: 0), sk.rt(3), JitSettleK.new(7).i, JitSettleK.new.t] }
t('settle: Method objects taken before') { [sk_early[0].(2), sk_early[1].bind(sk).(1, k: 2), sk_early[2].(2), sk_early[3].(9).i] }
class JitSettleK2 < JitSettleK; def dc(x) = [super, :sub]; def initialize(a = 1) = super(a + 1) end
t('settle: subclass super') { [JitSettleK2.new(1).dc(1), JitSettleK2.new(1).i, JitSettleK2.new.kd(1, k: 2)] }
sk_o = JitSettleK.new; def sk_o.kd(x, k: 5) = :single
t('settle: singleton keyword override') { [sk_o.kd(1), sk_o.kd(1, k: 1), sk.kd(1)] }
class JitSettleK; alias_method :dc2, :dc; define_method(:kd2, instance_method(:kd)); end
t('settle: alias and define_method copies') { [sk.dc2(1), sk.kd2(1, k: 2), sk.kd2(1)] }
class JitSettleK; def kd(x, k: 1) = :redef end
t('settle: keyword method redefined') { [sk.kd(1), sk.kd(1, k: 2), sk.kd2(1, k: 2), sk_early[1].bind(sk).(1, k: 0)] }
class JitSettleK; private :dc end
t('settle: made private') { [(sk.dc(1) rescue :priv), sk.send(:dc, 1), sk.dc2(1)] }
module JitSettlePre; def initialize(a = 1) = super(a * 10) end
JitSettleK.prepend JitSettlePre
t('settle: prepended initialize') { [JitSettleK.new(3).i, JitSettleK2.new(3).i] }
t('settle: traced') do
  ev = []
  TracePoint.new(:call, :return) { |tp| ev << [tp.event, tp.method_id] }.enable { JitSettleK.new(1); sk.dc2(1); sk.kd2(1, k: 1); sk.rt(2) }
  ev
end

# A method whose argument type flips between Integer, Bignum and Float on four threads while another
# thread redefines it 300 times: every answer is one of the two definitions'.
def jit_settle_threads
  k = Class.new { def f(x) = x * x * x * x; def g(x, k: 0) = (@q = x; "ab"[k]) }
  stop = false; bad = []
  r = Thread.new { 300.times { |j| k.class_eval(j.even? ? "def f(x) = x * x * x * x" : "def f(x) = -(x * x * x * x)") }; stop = true }
  ths = 4.times.map { Thread.new { o = k.new; until stop; [1, 2**40, 1.5, 3].each { |v| x = o.f(v); e = v * v * v * v; bad << x unless x == e || x == -e }; o.g(1, k: 1) == "b" or bad << :g end } }
  r.join; ths.each(&:join)
  bad.size
end
t('settle: redefined while four threads call it') { jit_settle_threads }

# A cursor local first assigned from a parameter and then from its own attr read (List#is_shorter_than,
# CD's tree_minimum): sampled through the parameter, so the reads in the loop are compiled attr reads,
# which another class, a singleton reader, a redefined, private or removed reader, false and an
# Integer in the list must each send back to the real call.
class JitWalkNode
  attr_accessor :nxt, :v
  def initialize(n, v = 0) = (@nxt = n; @v = v)
end
class JitWalkOther; def initialize(n) = (@n = n); def nxt = @n; end
def jit_walk_list(n) = (0...n).inject(nil) { |l, i| JitWalkNode.new(l, i) }
def sp_walk_shorter(x, y)
  xt = x
  yt = y
  while yt
    return true unless xt
    xt = xt.nxt
    yt = yt.nxt
  end
  false
end
def sp_walk_last(x)
  cur = x
  cur = cur.nxt while cur.nxt
  cur.v
end
wa = jit_walk_list(3); wb = jit_walk_list(5)
3.times { warm { |i| sp_walk_shorter(wa, wb); sp_walk_shorter(wb, wa); sp_walk_last(wb) } }
t('walk: after warm-up') { [sp_walk_shorter(wa, wb), sp_walk_shorter(wb, wa), sp_walk_last(wb)] }
t('walk: another class') { [sp_walk_shorter(JitWalkOther.new(JitWalkOther.new(nil)), wb), sp_walk_shorter(wa, JitWalkOther.new(nil))] }
wc = jit_walk_list(4); def wc.nxt = nil
t('walk: a singleton reader') { [sp_walk_shorter(wc, wb), sp_walk_last(wc)] }
t('walk: false and an Integer') { [sp_walk_shorter(false, wb), sp_walk_shorter(wa, false), sp_walk_shorter(wa, 5)] }
JitWalkNode.class_eval { def nxt = @nxt && @nxt.nxt }
t('walk: reader redefined') { [sp_walk_shorter(wa, wb), sp_walk_last(jit_walk_list(7))] }
JitWalkNode.class_eval { private :nxt }
t('walk: reader made private') { sp_walk_shorter(wa, wb) }
JitWalkNode.class_eval { public :nxt; attr_reader :nxt }
wd = jit_walk_list(6); wd.nxt.freeze
t('walk: restored, a frozen node') { [sp_walk_shorter(jit_walk_list(2), jit_walk_list(2)), sp_walk_last(wd)] }
JitWalkNode.send(:remove_method, :nxt)
t('walk: reader removed') { sp_walk_last(jit_walk_list(3)) }

# ---------------------------------------------------------------- 10. an effect, then a deopt
#
# The method JIT's rule is that nothing that can deopt may follow an effect: a deopt re-runs
# the generic body from the start, so an effect before it would run twice, or a write taken
# back would be lost. Three of the faults the gate missed (Util/perf/LEDGER.md) were in this
# rule's bookkeeping, so before the rule is relaxed every (effect, deopt source, order) is
# here: each effect below with each deopt source, in four orders - the effect's statement
# before the deopt's and after it, and the two as the left and the right operand of one +.
# Every method is made hot with Int64s and then probed once with the deopt's trigger, once
# more without it, and then the state each effect leaves is printed: an effect that ran twice
# or a write that was lost shows up there, not only in the return value.
#
# A probe proves something only if the compiled body itself deopts, after the effect. Anything
# that defines a method (Struct.new included) before the probe fails the body's version check
# at its entry instead, and a warm-up that deopts gets the entry retired, so that the probe
# runs the generic body. ED_CHECK=1 under ./ir.sh counts, around each warm-up and each probe,
# the JIT's deopts and invalidations, prints them per case to stderr and exits 1 when a
# specialized case deopted while warming up, or when one whose effect comes first and whose
# trigger is not a method or constant changed beforehand (those invalidate at the entry by
# design) did not deopt in its body without an invalidation. An invalidation while warming
# up is allowed: a body that calls another method is specialized again once its callee is.
#
#   ED_CHECK=1 ./ir.sh Util/jit-matrix.rb > /dev/null
#
# The Array and Hash stores count in place (an append would deopt every warm-up call), so
# that either one run twice leaves something else behind.
#
# The methods are written out by class_eval from the tables, as ordinary defs of EdBox; to
# see one, take its effect and deopt from the tables (ed_<effect>_<deopt>_<order>).

class EdNode
  attr_reader :v
  def initialize(v)
    $ed_made += 1
    @v = v
  end
end

ED_OTHER = Struct.new(:v)

class EdBox
  attr_accessor :v
  attr_reader :w, :n, :a, :h, :r
  attr_writer :t
  def initialize(other)
    @o = other
    reset
  end
  def reset
    @w = 0; @n = 0; @a = [0, 0]; @h = { 0 => 0 }; @r = 1; @t = 0
  end
  # The same ivars set in another order, so that @r is read through another shape of EdBox.
  # A read that misses its cache takes the uncached path rather than deopting, so @r is also a
  # Float here: the value read that way is what fails the body's type guard.
  def init_reversed(other)
    @t = 0; @r = 1.5; @h = { 0 => 0 }; @a = [0, 0]; @n = 0; @w = 0
    @o = other
    self
  end
  def bump(k)
    $ed_calls += 1
    k
  end
  def twice(x) = x * 2
  def helper(x) = x + 1
  def state = [@w, @o.v, @n, @a, @h, @r, $ed_calls, $ed_made, $ed_g]
end

ED_K = 1

def ed_reset
  $ed_calls = 0; $ed_made = 0; $ed_g = 0
end
ed_reset

ED_EFFECTS = {
  'ivar'   => '(@w = x)',
  'attr'   => '(@o.v = x)',
  'opasgn' => '(@n += 1)',
  'call'   => 'bump(1)',
  'new'    => 'EdNode.new(1).v',
  'astore' => '(@a[0] = @a[0] + 1)',
  'hstore' => '(@h[0] = @h[0] + 1)',
  'global' => '($ed_g += 1)',
}

# Each deopt source with how its probe triggers it: an argument that overflows Int64 in the
# body (2**62 is an Int64 here, as the warm-up's arguments are), a receiver of another shape
# (whose @r is a Float), @t made a Float, or a method or constant changed around the call and
# put back after it.
ED_DEOPTS = {
  'type'     => ['(@t + x)', :float],
  'shape'    => ['(@r + x)', :shape],
  'call2'    => ['twice(x)', 2**62],
  'redef'    => ['helper(x)', :redef],
  'overflow' => ['(x * 4)', 2**62],
  'nilconst' => ['(ED_K + x)', :nilconst],
}

ED_ORDERS = {
  'seq'  => ->(e, d) { "#{e}\n    #{d}" },
  'rseq' => ->(e, d) { "r = #{d}\n    #{e}\n    r" },
  'lop'  => ->(e, d) { "#{e} + #{d}" },
  'rop'  => ->(e, d) { "#{d} + #{e}" },
}

ED_EFFECTS.each do |en, e|
  ED_DEOPTS.each do |dn, (d, _)|
    ED_ORDERS.each do |on, order|
      EdBox.class_eval <<~RUBY, __FILE__, __LINE__ + 1
        def ed_#{en}_#{dn}_#{on}(x)
          #{order.(e, d)}
        end
      RUBY
    end
  end
end

# ED_CHECK: the JIT's counters, read by reflection (IronRuby only).
ED_STATS =
  if ENV['ED_CHECK'] == '1' && defined?(System::Type)
    t = System::Type.get_type('IronRuby.Runtime.Jit.JitRuntime, IronRuby')
    flags = System::Reflection::BindingFlags.Static | System::Reflection::BindingFlags.NonPublic
    %w[Specialized Deopts Invalidations].map { |f| t.get_field(f, flags) }
  end

def ed_stats
  ED_STATS ? ED_STATS.map { |f| f.get_value(nil).to_i } : [0, 0, 0]
end

# Not a - b: section 8 left Integer#- redefined.
def ed_delta(before) = ed_stats.zip(before).map { |a, b| a + -b }

$ed_probe_stats = nil

def ed_probe(name, trigger)
  other = ED_OTHER.new(0)
  box = trigger == :shape ? EdBox.allocate.init_reversed(other) : EdBox.new(other)
  ed_reset
  x = trigger.is_a?(Numeric) ? trigger : 2**40
  case trigger
  when :float then box.t = 1.5
  when :redef then EdBox.class_eval { def helper(x) = x * 3 }
  when :nilconst then Object.send(:remove_const, :ED_K); Object.const_set(:ED_K, nil)
  end
  before = ed_stats
  begin
    v = box.send(name, x)
    r = "#{v.inspect} (#{v.class})"
  rescue Exception => ex
    r = ex.class.to_s
  ensure
    $ed_probe_stats = ed_delta(before)
    case trigger
    when :redef then EdBox.class_eval { def helper(x) = x + 1 }
    when :nilconst then Object.send(:remove_const, :ED_K); Object.const_set(:ED_K, 1)
    end
  end
  first = box.state
  again = box.send(name, 2**40 + 3)
  [r, first, again, box.state]
end

puts
puts '--- 10. an effect, then something that can deopt ---'
# The callees hot first, so that a case's warm-up specializes only the case itself.
ed_callee = EdBox.new(ED_OTHER.new(0))
warm { |i| ed_callee.bump(1); ed_callee.twice(2**40 + i); ed_callee.helper(2**40 + i); EdNode.new(1).v }
ed_failures = []
ed_count = Hash.new(0)
ED_EFFECTS.each_key do |en|
  ED_DEOPTS.each do |dn, (_, trigger)|
    ED_ORDERS.each_key do |on|
      name = :"ed_#{en}_#{dn}_#{on}"
      hot_box = EdBox.new(ED_OTHER.new(0))
      before = ed_stats
      warm { |i| hot_box.send(name, 2**40 + i) }
      spec, wdeopts, winv = ed_delta(before)
      t(name.to_s) { ed_probe(name, trigger) }
      next unless ED_STATS
      _, deopts, inv = $ed_probe_stats
      after_effect = %w[seq lop].include?(on) && !%i[redef nilconst].include?(trigger)
      ok = spec == 0 || (wdeopts == 0 && (!after_effect || (deopts > 0 && inv == 0)))
      ed_count[spec > 0 ? :specialized : :not_specialized] += 1
      ed_count[:deopted_after_effect] += 1 if spec > 0 && after_effect && deopts > 0 && inv == 0
      ed_failures << name unless ok
      $stderr.puts "[ed] #{name} specialized=#{spec} warm-deopts=#{wdeopts} warm-invalidations=#{winv} " \
                   "probe-deopts=#{deopts} probe-invalidations=#{inv}#{ok ? '' : ' FAIL'}"
    end
  end
end
if ED_STATS
  $stderr.puts "[ed] #{ed_count.inspect}; failures: #{ed_failures.size}"
  exit 1 unless ed_failures.empty?
end

# ---------------------------------------------------------------- 11. fallbacks after an effect
#
# -X:JITResume (Docs/jit-resume-deopt.md, stage 1): an attribute write or read on another object
# after the body's first effect guards itself and, when its guard fails, makes the source's call
# once, on the operands already evaluated, and the typed body goes on. Each case below is a
# hold_self-shaped method (no parameters, no locals) of a class of its own, made hot with plain
# RsTask receivers and then called with a receiver its guards miss, so that the compiled body
# falls back. Everything a probe needs - the odd classes, singleton methods, the refinement -
# is defined before the warm-up: a method defined after it fails the body's version check at
# its entry, and the probe would run the generic body instead.
#
# RS_CHECK=1 under ./ir.sh -X:JITResume reads the JIT's counters around each warm-up and probe,
# prints them per case to stderr and exits 1 when a case meant to fall back did not specialize
# or did not fall back:
#
#   RS_CHECK=1 ./ir.sh -X:JITResume Util/jit-matrix.rb > /dev/null
#
# The same file runs under ruby, ./ir.sh, ./ir.sh -X:NoJIT and ./ir.sh -X:JITResume; all four
# print the same.

class RsTask
  attr_accessor :task_holding, :flag
  attr_reader :link
  def initialize(link = nil)
    @link = link
    @task_holding = false
    @flag = nil
  end
  def state = [@task_holding, @flag]
end

class RsSched
  attr_accessor :hold_count, :current_task, :other, :box
  def initialize(task)
    @hold_count = 0
    @current_task = task
    @other = RsTask.new(:other_link)
    @box = RsTask.new
  end
end

# hold_self, as Richards has it
RS_HOLD = <<~RUBY
  @hold_count += 1
  @current_task.task_holding = true
  @current_task.link
RUBY

# Each case: a name, the body of RsSched#rs_<name>, and the receiver it is probed with (made
# before the warm-up).
def rs_define(name, body)
  RsSched.class_eval "def rs_#{name}\n#{body}end\n", __FILE__, __LINE__
end

$rs_log = []

# A receiver of another class with its own writer and reader.
class RsOdd
  def task_holding=(v)
    $rs_log << [:odd_write, v]
  end
  def link
    $rs_log << :odd_read
    :odd_link
  end
end

class RsPrivate
  attr_reader :link
  private def task_holding=(v)
    $rs_log << [:private_write, v]
  end
end

class RsProtected
  attr_reader :link
  protected def task_holding=(v)
    $rs_log << [:protected_write, v]
  end
end

class RsMissing
  def method_missing(name, *args)
    $rs_log << [:missing, name, args]
    :missing_result
  end
  def respond_to_missing?(*) = true
end

module RsRefinement
  refine RsTask do
    def task_holding=(v)
      $rs_log << [:refined_write, v]
    end
  end
end

# The callee redefines RsTask#link and removes RsTask#flag= for the rest of the body.
class RsRedefiner
  def task_holding=(v)
    $rs_log << [:redefining, v]
    RsTask.class_eval { def link = :redefined_link }
  end
end

class RsRemover
  def task_holding=(v)
    $rs_log << [:removing, v]
    RsTask.class_eval { remove_method :flag= }
  end
end

# The callee turns on a TracePoint for the rest of the body: :line for the next statement and
# :return for the method, as CRuby reports them. It listens for :c_call too, which sends the
# read after it to its call, but :c_call is not printed: CRuby reports one for the attr_reader
# `link' and IronRuby, JIT or not, reports none for an attribute reader.
$rs_tp_events = []
class RsTracer
  def task_holding=(v)
    $rs_tp = TracePoint.new(:line, :return, :c_call) do |tp|
      if tp.method_id == :rs_traced && tp.event != :c_call
        $rs_tp_events << [tp.event, tp.lineno, tp.method_id]
      end
    end
    $rs_tp.enable
  end
end

# The callee calls the method it was called from again, without end.
class RsRecurser
  def task_holding=(v)
    $rs_sched_rec.rs_recurse
  end
end

# The callee calls it again three times, each invocation falling back on its own.
class RsReenter
  def task_holding=(v)
    $rs_log << [:reenter, v, $rs_sched_re.hold_count]
    $rs_sched_re.rs_reenter if $rs_sched_re.hold_count < 4
  end
  def link = :reenter_link
end

class RsRaiser
  def task_holding=(v)
    raise ArgumentError, 'raised by the writer'
  end
  def link
    raise ArgumentError, 'raised by the reader'
  end
end

# Kernel#binding as the reader: the binding of the method that falls back.
class RsBinder
  alias_method :link, :binding
  public :link
end

# The writer returns from the method through a proc made in that method's binding.
class RsReturner
  def task_holding=(v)
    $rs_returner_box.task_holding.eval('proc { return 7 }').call
  end
end

# Regexp#=~ as the writer sets $~ in the method that falls back; Regexp.last_match as the reader
# reads it there.
class RsRegexp < Regexp
  alias_method :task_holding=, :=~
end
class << Regexp
  alias_method :link, :last_match
end

class RsSingletonHolder; end
rs_singleton = RsTask.new(:singleton_link)
def rs_singleton.task_holding=(v)
  $rs_log << [:singleton_write, v]
end

class RsRefinedSched < RsSched
  using RsRefinement
  def rs_refined
    @hold_count += 1
    @current_task.task_holding = true
    @current_task.link
  end
end

rs_define 'other_class', RS_HOLD
rs_define 'private', RS_HOLD
rs_define 'protected', RS_HOLD
rs_define 'missing', RS_HOLD
rs_define 'frozen', RS_HOLD
rs_define 'singleton', RS_HOLD
rs_define 'nil_receiver', RS_HOLD
rs_define 'traced', "@hold_count += 1\n@current_task.task_holding = true\n@other.link\n"
rs_define 'raise_write', RS_HOLD
rs_define 'recurse', RS_HOLD
rs_define 'reenter', RS_HOLD
# the operand of the falling-back write is the effect, and the value is the expression's
rs_define 'operand_effect', "@current_task.task_holding = (@hold_count += 1)\n"
# two writes and a read, the second and the read on another receiver
rs_define 'redefine', "@hold_count += 1\n@current_task.task_holding = true\n@other.link\n"
rs_define 'remove', "@hold_count += 1\n@current_task.task_holding = true\n@other.flag = :set\n@other.link\n"
# a reader that raises, on a later line than the first fallback
rs_define 'raise_read', "@hold_count += 1\n@box.task_holding = true\n@current_task.link\n"
rs_define 'binding', "@hold_count += 1\n@box.task_holding = @current_task.link\n@box.flag = :after\n"
rs_define 'returned', "@hold_count += 1\n@box.task_holding = @other.link\n@current_task.task_holding = true\n:fell_through\n"
rs_define 'last_match', "@hold_count += 1\n@current_task.task_holding = :abc\n@other.link\n"

RS_STATS =
  if ENV['RS_CHECK'] == '1' && defined?(System::Type)
    t = System::Type.get_type('IronRuby.Runtime.Jit.JitRuntime, IronRuby')
    flags = System::Reflection::BindingFlags.Static | System::Reflection::BindingFlags.NonPublic
    %w[Specialized FallbackCount Invalidations].map { |f| t.get_field(f, flags) }
  end

def rs_stats
  RS_STATS ? RS_STATS.map { |f| f.get_value(nil).to_i } : [0, 0, 0]
end

$rs_failures = []

# Warms rs_<name> on a sched of its own with plain receivers, then sets what the probe needs and
# calls it once inside t; checks that the probe fell back (RS_CHECK) unless it is not meant to.
def rs_case(name, sched, falls_back: true, count: true)
  plain = sched.current_task
  plain_other = sched.other
  plain_box = sched.box
  before = rs_stats
  warm { sched.send(:"rs_#{name}") }
  spec = rs_stats[0] + -before[0]
  sched.hold_count = 0
  sched.current_task = plain
  sched.other = plain_other
  sched.box = plain_box
  yield sched
  $rs_log = []
  before = rs_stats
  t("rs_#{name}") { sched.send(:"rs_#{name}") }
  fallbacks = rs_stats[1] + -before[1]
  invalidations = rs_stats[2] + -before[2]
  puts "  log #{$rs_log.inspect} hold_count #{count ? sched.hold_count.inspect : sched.hold_count > 0}"
  return unless RS_STATS
  ok = !falls_back || (spec > 0 && fallbacks > 0 && invalidations == 0)
  $rs_failures << name unless ok
  $stderr.puts "[rs] rs_#{name} specialized=#{spec} fallbacks=#{fallbacks} invalidations=#{invalidations}#{ok ? '' : ' FAIL'}"
end

puts
puts '--- 11. fallbacks after an effect ---'

rs_case('other_class', RsSched.new(RsTask.new(RsTask.new))) { |s| s.current_task = RsOdd.new }
rs_case('private', RsSched.new(RsTask.new)) { |s| s.current_task = RsPrivate.new }
rs_case('protected', RsSched.new(RsTask.new)) { |s| s.current_task = RsProtected.new }
rs_case('missing', RsSched.new(RsTask.new)) { |s| s.current_task = RsMissing.new }
rs_frozen = RsTask.new(:frozen_link)
rs_frozen.freeze
rs_case('frozen', RsSched.new(RsTask.new)) { |s| s.current_task = rs_frozen }
puts "  frozen receiver after: #{rs_frozen.state.inspect}"
rs_case('singleton', RsSched.new(RsTask.new)) { |s| s.current_task = rs_singleton }
rs_case('nil_receiver', RsSched.new(RsTask.new)) { |s| s.current_task = nil }
rs_case('operand_effect', RsSched.new(RsTask.new)) { |s| s.current_task = RsOdd.new }
# the refinement is active where rs_refined is defined, so its call is the refined writer
rs_case('refined', RsRefinedSched.new(RsTask.new), falls_back: false) { |s| s.current_task = RsTask.new(:refined_link) }

rs_case('traced', RsSched.new(RsTask.new)) { |s| s.current_task = RsTracer.new; s.other = RsTask.new(:traced_link) }
$rs_tp.disable
puts "  events #{$rs_tp_events.inspect}"

rs_case('raise_write', RsSched.new(RsTask.new)) do |s|
  s.current_task = RsRaiser.new
end
rs_bt = begin
  RsSched.new(RsRaiser.new).rs_raise_write
rescue ArgumentError => e
  e.backtrace_locations.first(2).map { |l| "#{File.basename(l.path)}:#{l.lineno}:#{l.label}" }
end
puts "  backtrace #{rs_bt.inspect}"
rs_case('raise_read', RsSched.new(RsTask.new)) { |s| s.current_task = RsRaiser.new }
rs_bt = begin
  rs_s = RsSched.new(RsRaiser.new)
  rs_s.rs_raise_read
rescue ArgumentError => e
  e.backtrace_locations.first(2).map { |l| "#{File.basename(l.path)}:#{l.lineno}:#{l.label}" }
end
puts "  backtrace #{rs_bt.inspect}"
rs_bt = begin
  RsSched.new(rs_frozen).rs_frozen
rescue FrozenError => e
  e.backtrace_locations.first(1).map { |l| "#{File.basename(l.path)}:#{l.lineno}:#{l.label}" }
end
puts "  frozen backtrace #{rs_bt.inspect}"

$rs_sched_rec = RsSched.new(RsTask.new)
rs_case('recurse', $rs_sched_rec, count: false) { |s| s.current_task = RsRecurser.new }
$rs_sched_re = RsSched.new(RsTask.new)
rs_case('reenter', $rs_sched_re) { |s| s.current_task = RsReenter.new }

rs_case('redefine', RsSched.new(RsTask.new)) { |s| s.current_task = RsRedefiner.new }
# put back as an attr_reader (a method that reads @link would be inlined, not read as an attribute)
RsTask.class_eval { remove_method :link; attr_reader :link }
puts "  plain read after: #{RsTask.new(:restored).link.inspect}"
rs_case('remove', RsSched.new(RsTask.new)) { |s| s.current_task = RsRemover.new }
RsTask.class_eval { attr_writer :flag }

# the binding the reader took is the method's: its receiver, its block, no locals
rs_bind_sched = RsSched.new(RsTask.new)
rs_case('binding', rs_bind_sched) { |s| s.current_task = RsBinder.new }
rs_b = rs_bind_sched.box.task_holding
puts "  binding #{rs_b.class} receiver #{rs_b.receiver.equal?(rs_bind_sched)} locals #{rs_b.local_variables.inspect} " \
     "block_given? #{rs_b.eval('block_given?')}"
rs_bind_sched.current_task = RsBinder.new
rs_bind_sched.rs_binding { :the_block }
rs_b = rs_bind_sched.box.task_holding
puts "  with a block: block_given? #{rs_b.eval('block_given?')} yield #{rs_b.eval('yield').inspect} box #{rs_bind_sched.box.flag.inspect}"

# the writer yields to the method's block through the binding the reader took in the same call
class RsYielder
  alias_method :link, :binding
  public :link
  def task_holding=(v)
    $rs_yield_sched.box.task_holding.eval('yield')
  end
end
rs_define 'yield', "@hold_count += 1\n@box.task_holding = @current_task.link\n@current_task.task_holding = true\n:after_yield\n"
$rs_yield_sched = RsSched.new(RsTask.new)
rs_case('yield', $rs_yield_sched) { |s| s.current_task = RsYielder.new }
t('rs_yield break') { $rs_yield_sched.rs_yield { break :broke } }
t('rs_yield value') { $rs_yield_sched.rs_yield { :ignored } }
t('rs_yield next') { [1, 2].map { |rs_yield_v| $rs_yield_sched.rs_yield { next rs_yield_v } } }
def rs_yield_return = $rs_yield_sched.rs_yield { return :returned_from_caller }
t('rs_yield return') { rs_yield_return }
t('rs_yield raise') { $rs_yield_sched.rs_yield { raise IndexError } }

# a proc made in the binding returns from the method; kept, it raises LocalJumpError afterwards
rs_ret_sched = RsSched.new(RsTask.new)
$rs_returner_box = rs_ret_sched.box
rs_case('returned', rs_ret_sched) { |s| s.other = RsBinder.new; s.current_task = RsReturner.new }
rs_kept = rs_ret_sched.box.task_holding.eval('proc { return 8 }')
t('rs_returned kept proc') { rs_kept.call }

rs_case('last_match', RsSched.new(RsTask.new)) { |s| s.current_task = RsRegexp.new('b'); s.other = Regexp }

# Four threads through one body, with receivers of two classes; names found nowhere else, and
# each thread's receivers its own.
class RsThreadOdd
  attr_reader :written
  def task_holding=(v)
    @written = v
  end
  def link = :odd_link
end
rs_define 'threads', RS_HOLD
rs_thr_scheds = Array.new(4) { |k| RsSched.new(k.even? ? RsTask.new(:even_link) : RsThreadOdd.new) }
rs_thr_warm = RsSched.new(RsTask.new)
warm { rs_thr_warm.rs_threads }
rs_thr_results = rs_thr_scheds.map do |rs_thr_sched|
  Thread.new(rs_thr_sched) do |rs_thr_own|
    rs_thr_links = Hash.new(0)
    2000.times { rs_thr_links[rs_thr_own.rs_threads] += 1 }
    [rs_thr_own.hold_count, rs_thr_links]
  end
end.map(&:value)
puts "  threads #{rs_thr_results.inspect}"

if RS_STATS
  $stderr.puts "[rs] failures: #{$rs_failures.inspect}"
  exit 1 unless $rs_failures.empty?
end

# ---------------------------------------------------------------- 12. an accessor a subclass makes private
#
# `private :x' (or `protected :x') in a subclass of the class that defines x leaves an entry in
# the subclass that only forwards to the inherited method. Method resolution follows it, and the
# method it arrives at is the superclass's public one: a compiled `o.x' that asked the method
# for its visibility read or wrote the variable where the call raises NoMethodError (attribute
# readers and writers and Struct members did, until the lookup's visibility was asked instead).
# Each body is made hot on the superclass and then given an instance of the subclass, and once
# more hot on the subclass from the start.

puts '--- 12. an accessor a subclass makes private ---'

class SvNode
  attr_accessor :val, :other, :n
  def initialize
    @val = 0
    @other = nil
    @n = 0
  end
  def sv_peek = @other.val
  def sv_poke = (@other.val = :w)
  # hold_self's shape: with -X:JITResume the two attribute operations fall back to their calls
  def sv_hold
    @n += 1
    @other.val = :h
    @other.val
  end
  # with an implicit or a self receiver the private accessor is the caller's own to call
  def sv_own = val
  def sv_own_write = (self.val = :own)
end
class SvProtected < SvNode
  protected :val, :val=
end
class SvPrivate < SvNode
  private :val, :val=
end
# made public again further down: the entry nearest the receiver's class decides
class SvPublicAgain < SvPrivate
  public :val, :val=
end
SvStruct = Struct.new(:m)
class SvStructPrivate < SvStruct
  private :m, :m=
end
class SvHolder
  attr_accessor :s
  def sv_get = @s.m
  def sv_set = (@s.m = 5)
end

sv_node = SvNode.new
sv_node.other = SvNode.new
warm { sv_node.sv_peek; sv_node.sv_poke; sv_node.sv_hold }
t('sv_peek, plain') { sv_node.sv_peek }
[SvProtected, SvPrivate, SvPublicAgain].each do |sv_class|
  sv_node.other = sv_class.new
  t("sv_peek, #{sv_class}") { sv_node.sv_peek }
  t("sv_poke, #{sv_class}") { sv_node.sv_poke }
  t("sv_hold, #{sv_class}") { sv_node.sv_hold }
  t("sv_hold again, #{sv_class}") { [sv_node.sv_hold, sv_node.n] }
end
sv_node.other = SvNode.new
t('sv_hold, plain again') { [sv_node.sv_hold, sv_node.n] }

sv_hot = SvNode.new
sv_hot.other = SvPrivate.new
warm do
  begin; sv_hot.sv_peek; rescue NoMethodError; end
  begin; sv_hot.sv_poke; rescue NoMethodError; end
  begin; sv_hot.sv_hold; rescue NoMethodError; end
end
t('sv_peek, hot on SvPrivate') { sv_hot.sv_peek }
t('sv_poke, hot on SvPrivate') { sv_hot.sv_poke }
t('sv_hold, hot on SvPrivate') { sv_hot.sv_hold }
t('sv_hold count') { sv_hot.n }

sv_self = SvPrivate.new
warm { sv_self.sv_own; sv_self.sv_own_write }
t('sv_own, a private reader on self') { [sv_self.sv_own_write, sv_self.sv_own] }
sv_self = SvProtected.new
warm { sv_self.sv_own; sv_self.sv_own_write }
t('sv_own, a protected reader on self') { [sv_self.sv_own_write, sv_self.sv_own] }

sv_holder = SvHolder.new
sv_holder.s = SvStruct.new(1)
warm { sv_holder.sv_get; sv_holder.sv_set }
t('sv_get, plain') { [sv_holder.sv_get, sv_holder.sv_set] }
sv_holder.s = SvStructPrivate.new(1)
t('sv_get, a private Struct member') { sv_holder.sv_get }
t('sv_set, a private Struct member') { sv_holder.sv_set }
sv_holder_hot = SvHolder.new
sv_holder_hot.s = SvStructPrivate.new(1)
warm do
  begin; sv_holder_hot.sv_get; rescue NoMethodError; end
  begin; sv_holder_hot.sv_set; rescue NoMethodError; end
end
t('sv_get, hot on the private member') { sv_holder_hot.sv_get }
t('sv_set, hot on the private member') { sv_holder_hot.sv_set }

# ---------------------------------------------------------------- 13. String#length and #size
#
# `s.length', `s.size', `@input.length' on a receiver the profile saw hold a String: the
# characters in the String's encoding (JitRuntime.StringLength). Each body is made hot on ASCII
# Strings and then given multi-byte, broken, binary and UTF-16 Strings, a subclass with and
# without a length of its own, a String with a singleton length, an Array, nil; then String#length
# is redefined, refined and made private in the middle of the run. `sl_hash' reaches `sl_size'
# through a call on self (a bound callee), as Json's hash_slot_for reaches string_hash.

puts '--- 13. String#length and #size ---'

class SlBox
  def initialize(s) = (@input = s; @index = 0)
  attr_writer :input
  def sl_more = @index < @input.length
  def sl_len(s) = s.length
  def sl_size(s) = s.size * 1_402_589
  def sl_hash(s) = sl_size(s) & 15
end

class SlString < String
  def length = 99
end
class SlPlainString < String; end

sl = SlBox.new('abc')
warm { |i| sl.sl_len('abcd'); sl.sl_size('ab' * (i % 4)); sl.sl_hash('xyz'); sl.sl_more }
sl_inputs = ['abc', '', "h\u00e9llo", "\u3042\u3044", "\xff\xfe".dup.force_encoding('UTF-8'), "\xff\xfe".b,
  "ab\u00e9".encode('UTF-16LE'), "\u{1F600}x", 'abc'.freeze, SlString.new('abc'), SlPlainString.new('abcd'),
  [1, 2], nil, 5]
sl_inputs.each do |s|
  t("sl_len #{s.inspect}") { sl.sl_len(s) }
  t("sl_size #{s.inspect}") { sl.sl_size(s) }
  t("sl_hash #{s.inspect}") { sl.sl_hash(s) }
  sl.input = s
  t("sl_more #{s.inspect}") { sl.sl_more }
end
sl_single = +'abc'
def sl_single.length = 42
def sl_single.size = 43
t('sl_len, a singleton length') { sl.sl_len(sl_single) }
t('sl_size, a singleton size') { sl.sl_size(sl_single) }
warm { sl.sl_len('ab'); sl.sl_size('ab'); sl.sl_hash('ab') }
t('sl_len after a singleton, plain') { sl.sl_len('abc') }

# hot again, then String#length redefined in the middle of a run
sl_seen = []
warm do |i|
  if i == 60
    class String
      alias_method :sl_orig_length, :length
      def length = -1
    end
  end
  sl_seen << sl.sl_len('abcd')
end
t('sl_len, length redefined mid-run') { sl_seen.uniq }
class String
  alias_method :length, :sl_orig_length
  remove_method :sl_orig_length
end
warm { sl.sl_len('ab') }
t('sl_len, length restored') { sl.sl_len("\u00e9\u00e9") }

warm { sl.sl_size('ab') }
class String
  private :size
end
t('sl_size, String#size private') { sl.sl_size('abc') }
class String
  public :size
end
t('sl_size, String#size public again') { sl.sl_size('abc') }

module SlRefine
  refine String do
    def size = 1000
  end
end
class SlBox
  using SlRefine
  def sl_rsize(s) = s.size
end
warm { sl.sl_rsize('abc') }
t('sl_rsize under a refinement') { sl.sl_rsize('abc') }

# ---------------------------------------------------------------- 14. Integer#abs and Float#abs
#
# `x.abs', `@v = @v.abs * -1' (Bounce's Ball#bounce has `0 - @x_vel.abs'): Integer#abs of an Int32 is an Int64, of an
# Int64 the same except at -2**63 (a Bignum, a deopt); Float#abs clears the sign: -0.0.abs is 0.0
# and NaN stays NaN. Hot on the kind each was compiled for, then the edges, a Bignum, a Rational,
# nil, and Integer#abs and Float#abs redefined in the middle of a run, made private, refined.
# Integer#- is still the one section 8 replaced, so this section does without it.

puts '--- 14. Integer#abs and Float#abs ---'

class AbBall
  def initialize(v) = (@v = v)
  attr_accessor :v
  def ab_m = (@v = @v.abs * -1)
  def ab_x(x) = x.abs
  def ab_f(x) = x.abs + 0.5
end

ab = AbBall.new(3)
abf = AbBall.new(-1.5)
warm { |i| ab.v = 60 + -i; ab.ab_m; ab.ab_x(60 + -i); ab.ab_f(i * -0.25) }
[0, 7, -7, 2**31 + -1, -2**31, 2**31, -2**31 + -1, 2**62, -2**63 + 1, -2**63, 2**63, -2**64, 3.5, -0.0, 0.0,
 Float::NAN, -Float::INFINITY, Rational(-1, 2), nil, 'x'].each do |x|
  t("ab_x #{x.inspect}") { r = ab.ab_x(x); r.is_a?(Float) ? [r, r.nan? ? :nan : 1.0 / r] : r }
  t("ab_f #{x.inspect}") { ab.ab_f(x) }
  ab.v = x
  t("ab_m #{x.inspect}") { [ab.ab_m, ab.v] }
end
warm { |i| abf.v = i * -0.5; abf.ab_m }
[-0.0, Float::NAN, -2.5, 4, -2**63].each do |x|
  abf.v = x
  t("ab_m on a Float-hot ball, #{x.inspect}") { r = abf.ab_m; r.is_a?(Float) ? [r, r.nan? ? :nan : 1.0 / r] : r }
end

ab_seen = []
warm do |i|
  if i == 60
    class Integer
      alias_method :ab_orig_abs, :abs
      def abs = 1000
    end
  end
  ab_seen << ab.ab_x(-3)
end
t('ab_x, Integer#abs redefined mid-run') { ab_seen.uniq }
class Integer
  alias_method :abs, :ab_orig_abs
  remove_method :ab_orig_abs
end
ab_seen = []
warm do |i|
  if i == 60
    class Float
      alias_method :ab_orig_abs, :abs
      def abs = -1.0
    end
  end
  ab_seen << ab.ab_f(-3.0)
end
t('ab_f, Float#abs redefined mid-run') { ab_seen.uniq }
class Float
  alias_method :abs, :ab_orig_abs
  remove_method :ab_orig_abs
end
warm { |i| ab.ab_x(60 + -i) }
t('ab_x, abs restored') { [ab.ab_x(-4), ab.ab_x(-4.5)] }
class Integer
  private :abs
end
t('ab_x, Integer#abs private') { ab.ab_x(-4) }
class Integer
  public :abs
end
t('ab_x, Integer#abs public again') { ab.ab_x(-4) }

module AbRefine
  refine Integer do
    def abs = :refined
  end
end
class AbBall
  using AbRefine
  def ab_r(x) = x.abs
end
warm { |i| ab.ab_r(i) }
t('ab_r under a refinement') { ab.ab_r(-2) }

# ---------------------------------------------------------------- 15. an Array or Hash == nil
#
# `@storage == nil' and `@storage != nil' (som.rb's Vector#at and #capacity) on a receiver the
# profile saw hold an Array or a Hash: Array#== and Hash#== of nil are false while nil has no
# to_ary / to_hash (JitRuntime.CollectionEqualsNil). Hot on an Array, then given nil, a Hash, a
# String, subclasses with an == of their own, an object with one, an Array with a singleton ==;
# then nil given to_ary and an == of its own (Array#== then asks nil == ary), and Array#== and
# Hash#!= redefined and made private, in the middle of a run.

puts '--- 15. an Array or Hash == nil ---'

class EnVec
  def initialize(s) = (@storage = s)
  attr_accessor :storage
  def en_at(idx)
    return nil if @storage == nil || idx >= @storage.length
    @storage[idx]
  end
  def en_cap = @storage == nil ? 0 : @storage.size
  def en_ne = (@storage != nil)
  def en_x(x) = (x == nil)
end
class EnArray < Array
  def ==(o) = :en_array_eq
end
class EnHash < Hash; end
class EnObj
  def ==(o) = :en_obj_eq
  def length = 1
  def [](i) = :en_obj_at
  def size = 5
  def inspect = '#<EnObj>'
end

en = EnVec.new([1, 2, 3])
enh = EnVec.new({ 1 => 2 })
warm { |i| en.en_at(i % 4); en.en_cap; en.en_ne; en.en_x([i]) }
warm { enh.en_ne }
en_single = [7, 8]
def en_single.==(o) = :en_single_eq
[[4, 5], nil, { 0 => :h }, EnHash[0, :eh], 'str', EnArray[1, 2], EnObj.new, [], en_single].each do |s|
  en.storage = s
  t("en_at #{s.inspect}") { en.en_at(0) }
  t("en_cap #{s.inspect}") { en.en_cap }
  t("en_ne #{s.inspect}") { en.en_ne }
  t("en_x #{s.inspect}") { en.en_x(s) }
  enh.storage = s
  t("en_ne (Hash-hot) #{s.inspect}") { enh.en_ne }
end

en.storage = [1]
en_seen = []
warm do |i|
  if i == 60
    class NilClass
      def to_ary = []
      def ==(o) = (o == []) ? :nil_eq_ary : equal?(o)
    end
  end
  en_seen << en.en_x([])
end
t('en_x, nil given to_ary and == mid-run') { en_seen.uniq }
class NilClass
  remove_method :to_ary
  remove_method :==
end
warm { en.en_x([]) }
en_seen = []
warm do |i|
  if i == 60
    class Array
      alias_method :en_orig_eq, :==
      def ==(o) = o.nil? ? :array_eq_nil : en_orig_eq(o)
    end
  end
  en_seen << en.en_x([1])
end
t('en_x, Array#== redefined mid-run') { en_seen.uniq }
class Array
  alias_method :==, :en_orig_eq
  remove_method :en_orig_eq
end
enh.storage = { 1 => 2 }
warm { enh.en_ne }
en_seen = []
warm do |i|
  if i == 60
    class Hash
      def !=(o) = :hash_ne
    end
  end
  en_seen << enh.en_ne
end
t('en_ne, Hash#!= defined mid-run') { en_seen.uniq }
class Hash
  remove_method :!=
end
warm { en.en_x([]) }
class Array
  private :==
end
t('en_x, Array#== private') { en.en_x([]) }
class Array
  public :==
end
t('en_x, Array#== public again') { en.en_x([]) }
# ---------------------------------------------------------------- 16. review of 13-15
# `!=' made private or protected in Array or Hash (or Object) where the method is BasicObject's: the
# class keeps a forwarder whose visibility is the call's, not BasicObject#!='s. An Int64 abs and its
# -2**63, and an object whose attr_reader is named abs.
def rv_ne(a) = (a != nil)
def rv_neh(h) = (h != nil)
def rv_la(m, n)
  x = m * n
  x.abs
end
class RvAttr
  attr_reader :abs
  def initialize(a) = (@abs = a)
end
def rv_attr(v) = v.abs + 1
rv_a = [1]
rv_h = { 1 => 2 }
rv_v = RvAttr.new(3)
warm { |i| rv_ne(rv_a); rv_neh(rv_h); rv_la(i + 1, -3_000_000_000); rv_attr(rv_v) }
t('rv_ne Array, public') { rv_ne(rv_a) }
rv_seen = []
warm do |i|
  class Array; private :!=; end if i == 60
  rv_seen << (rv_ne(rv_a) rescue $!.class)
end
t('rv_ne, Array#!= made private mid-run') { rv_seen.uniq }
t('rv_ne Hash, Array#!= private') { rv_neh(rv_h) }
class Array; public :!=; end
class Hash; protected :!=; end
t('rv_ne Hash, Hash#!= protected') { rv_neh(rv_h) }
t('rv_ne Array, Array#!= public again') { rv_ne(rv_a) }
class Hash; public :!=; end
class Object; private :!=; end
t('rv_ne Array, Object#!= private') { rv_ne(rv_a) }
class Object; public :!=; end
t('rv_ne Array, Object#!= public again') { rv_ne(rv_a) }
t('rv_la Int64') { rv_la(7, -3_000_000_000) }
t('rv_la -2**63') { rv_la(-2**62, 2) }
t('rv_la -2**62') { rv_la(2**61, -2) }
t('rv_attr Integer') { rv_attr(rv_v) }
t('rv_attr Float') { rv_attr(RvAttr.new(-1.5)) }
t('rv_attr Integer#abs') { rv_attr(-4) }

# ---------------------------------------------------------------- 17. redefined by another thread while a typed body loops
# A typed method body whose loop is running when another thread redefines something it was compiled
# under (an inlined core method, an inlined callee, a bound callee) deopts at the loop's next safe point
# when it may (it can deopt anyway, so nothing it did is observable), and the generic body runs the call
# again under the new method (JitRuntime.MethodLoopSafePointSlow). The other thread redefines and THEN
# sets the flag; the loop counts only iterations after the one that saw the flag. Each method is warmed
# with short calls (IR_JIT_VERBOSE=1: "specialized"), then called once for long; "safe point: ... deopt".

def jr_after_a_while(flag)
  Thread.new { |; t0|
    t0 = Process.clock_gettime(Process::CLOCK_MONOTONIC)
    Thread.pass while Process.clock_gettime(Process::CLOCK_MONOTONIC) - t0 < 0.05
    yield
    flag[0] = 1
  }
end
def jr_size(a, flag, n)
  c = 0; seen = 0; after = 0
  while after < n
    if seen == 1
      c += a.size
      after += 1
    end
    seen = 1 if flag[0] == 1
  end
  c
end
class JrK
  def k(x) = x * 2
  def inl(flag, n)
    c = 0; seen = 0; after = 0
    while after < n
      if seen == 1
        c += k(3)
        after += 1
      end
      seen = 1 if flag[0] == 1
    end
    c
  end
  # a callee with a loop of its own is not inlined: with -X:JITCalls it is bound (called directly)
  def b(x); i = 0; s = 0; while i < x; s += 2; i += 1; end; s; end
  def bnd(flag, n)
    c = 0; seen = 0; after = 0
    while after < n
      if seen == 1
        c += b(1)
        after += 1
      end
      seen = 1 if flag[0] == 1
    end
    c
  end
end
3000.times { jr_size([1, 2], [1], 10) }
t('typed loop: Array#size redefined by another thread') {
  flag = [0]
  th = jr_after_a_while(flag) { Array.class_eval { alias_method :__jr_size, :size; def size = 0 } }
  r = jr_size([1, 2], flag, 1000); th.join
  Array.class_eval { alias_method :size, :__jr_size; remove_method :__jr_size }
  r
}
3000.times { jr_size([1, 2], [1], 10) }
t('typed loop: Array#size redefined by a trap handler') {
  flag = [0]
  old = Signal.trap('USR2') { Array.class_eval { alias_method :__jr_size, :size; def size = 0 }; flag[0] = 1 }
  th = Thread.new { sleep 0.05; Process.kill('USR2', Process.pid) }
  r = jr_size([1, 2], flag, 1000); th.join
  Signal.trap('USR2', old)
  Array.class_eval { alias_method :size, :__jr_size; remove_method :__jr_size }
  r
}
t('typed loop: entered again afterwards') { 3000.times { jr_size([1, 2], [1], 10) }; jr_size([1, 2], [1], 10) }
jo = JrK.new
3000.times { jo.k(1); jo.inl([1], 10) }
t('typed loop: an inlined callee redefined') {
  flag = [0]
  th = jr_after_a_while(flag) { JrK.class_eval { def k(x) = 0 } }
  r = jo.inl(flag, 1000); th.join
  r
}
3000.times { jo.b(2); jo.bnd([1], 10) }
t('typed loop: a bound callee redefined') {
  flag = [0]
  th = jr_after_a_while(flag) { JrK.class_eval { def b(x) = 0 } }
  r = jo.bnd(flag, 1000); th.join
  r
}

# ---------------------------------------------------------------- 18. a constant whose value is nil
#
# `NO_WORK == x', `NO_WORK != x' (Richards), NO_WORK a constant set to nil: the storage's weak value
# is ConstantSiteCache.WeakNull, which tells it from an autoload that has not run; NilClass#== being
# the library one, the comparison is `x is nil'. Hot, then the constant reassigned, removed, an
# autoload, private_constant, deprecate_constant, found through a lexical scope and an ancestor,
# Object::X against a nested X; NilClass#== redefined and NilClass#!= made private mid-run.

puts '--- 18. a constant whose value is nil ---'

NC_NONE = nil
class NcQueue
  def initialize(h) = (@head = h)
  attr_accessor :head
  def nc_eq = (NC_NONE == @head)
  def nc_ne = (NC_NONE != @head)
  def nc_obj = (Object::NC_NONE == @head)
  def nc_attr(x) = (x.nil? ? 1 : 2) + (NC_NONE == x ? 10 : 20)
end
module NcOuter
  NC_NONE = :nested
  class NcInner
    def nc_lex(x) = (NC_NONE == x)
    def nc_top(x) = (::NC_NONE == x)
  end
end
class NcBase
  NC_INH = nil
end
class NcSub < NcBase
  def nc_inh(x) = (NC_INH == x)
end
ncq = NcQueue.new(nil)
nci = NcOuter::NcInner.new
ncs = NcSub.new
warm { |i| ncq.head = i.even? ? :a : [i]; ncq.nc_eq; ncq.nc_ne; ncq.nc_obj; ncq.nc_attr(ncq.head); nci.nc_lex(:nested); nci.nc_top(nil); ncs.nc_inh(nil) }
[nil, false, 0, :nested, [], Object.new.freeze].each do |h|
  ncq.head = h
  t("nc_eq #{h.class}") { ncq.nc_eq }
  t("nc_ne #{h.class}") { ncq.nc_ne }
  t("nc_obj #{h.class}") { ncq.nc_obj }
  t("nc_lex #{h.class}") { nci.nc_lex(h) }
  t("nc_top #{h.class}") { nci.nc_top(h) }
  t("nc_inh #{h.class}") { ncs.nc_inh(h) }
end
ncq.head = :a
nc_seen = []
warm do |i|
  ncq.head = i.even? ? nil : :a
  if i == 60
    $VERBOSE, nc_v = nil, $VERBOSE
    Object.const_set(:NC_NONE, :reassigned)
    $VERBOSE = nc_v
  end
  nc_seen << ncq.nc_eq << ncq.nc_ne
end
t('nc_eq, NC_NONE reassigned mid-run') { nc_seen.uniq }
t('nc_eq of :reassigned') { ncq.head = :reassigned; [ncq.nc_eq, ncq.nc_ne] }
$VERBOSE, nc_v = nil, $VERBOSE
NC_NONE = nil
$VERBOSE = nc_v
ncq.head = :a
warm { ncq.nc_eq }
ncq.head = nil
nc_seen = []
warm do |i|
  NcBase.send(:remove_const, :NC_INH) if i == 60
  nc_seen << (ncs.nc_inh(nil) rescue $!.class)
end
t('nc_inh, NC_INH removed mid-run') { nc_seen.uniq }
class NcBase; NC_INH = nil; private_constant :NC_INH; end
t('nc_inh, private_constant') { ncs.nc_inh(nil) rescue $!.class }
class NcBase; deprecate_constant :NC_INH; end
t('nc_inh, deprecated') { $VERBOSE, nc_v = nil, $VERBOSE; r = ncs.nc_inh(nil); $VERBOSE = nc_v; r }
nc_seen = []
warm do |i|
  if i == 60
    class NilClass
      alias_method :nc_orig_eq, :==
      def ==(o) = :nil_eq
    end
  end
  ncq.head = i.even? ? nil : :a
  nc_seen << ncq.nc_eq << ncq.nc_ne
end
t('nc_eq, NilClass#== redefined mid-run') { nc_seen.uniq }
class NilClass
  alias_method :==, :nc_orig_eq
  remove_method :nc_orig_eq
end
ncq.head = :a
warm { ncq.nc_ne }
ncq.head = nil
nc_seen = []
warm do |i|
  class NilClass; private :!=; end if i == 60
  nc_seen << (ncq.nc_ne rescue $!.class)
end
t('nc_ne, NilClass#!= made private mid-run') { nc_seen.uniq }
class NilClass; public :!=; end
t('nc_ne, NilClass#!= public again') { ncq.nc_ne }
module NcRefine
  refine NilClass do
    def ==(o) = :refined
  end
end
using NcRefine
class NcQueue
  def nc_ref = (NC_NONE == @head)
end
ncq.head = :a
warm { ncq.nc_ref }
t('nc_ref, NilClass#== refined') { ncq.nc_ref }
autoload :NC_AUTO, File.join(__dir__, 'nc-no-such-file')
class NcQueue
  def nc_auto = (NC_AUTO == @head)
end
t('nc_auto, autoload not loadable') { (ncq.nc_auto rescue $!.class) }

# ---------------------------------------------------------------- 19. Float instance variables stored raw
# The typed code stores a Float it holds as a double into a FloatLocation in the variable's slot
# (RubyInstanceData, "Float locations"): `@x = f', `@x op= f' here, `o.x = f' in a method
# (WriteAttr: Util/ivar-matrix.rb, the refinement above keeps it out of this file) and in a block
# loop (WriteSelfAttr: Util/block-loop-matrix.rb); its guarded Float reads read the location raw.
# Everything else - instance_variable_get, inspect, dup, Marshal, YAML, a generic `@x' - boxes it,
# and every generic write replaces it. Each row runs the raw paths hot first, then something that
# must see, replace, copy or refuse the raw value.
class FlObj
  def initialize; @x = 0.0; @y = 1; @z = :z; end
  def sp_fl_add(d) = (@x += d)
  def sp_fl_put(d) = (@x = d * 1.0)
  def sp_fl_get = @x + 0.0
  def get_x = @x
end
fl = FlObj.new
warm { |i| fl.sp_fl_add(0.5); fl.sp_fl_put(i * 0.25); fl.sp_fl_get }
t('fl: raw state seen by everything') do
  o = FlObj.new; 5.times { o.sp_fl_add(0.5) }
  [o.get_x, o.sp_fl_get, o.instance_variable_get(:@x), o.instance_variables, o.instance_variable_defined?(:@x),
   o.inspect.sub(/0x\h+/, ''), o.instance_variables.map { |v| o.instance_variable_get(v) }]
end
t('fl: dup and clone get copies') do
  o = FlObj.new; o.sp_fl_put(1.5); d = o.dup; c = o.clone
  3.times { d.sp_fl_add(1.0); c.sp_fl_add(2.0) }
  o.sp_fl_add(0.25)
  [o.get_x, d.get_x, c.get_x]
end
t('fl: frozen refuses a raw store') do
  o = FlObj.new; o.sp_fl_put(1.5); o.freeze
  [(o.sp_fl_add(1.0) rescue $!.class), (o.sp_fl_put(2.0) rescue $!.class), o.get_x]
end
t('fl: Marshal same bytes as boxed') do
  o = FlObj.new; o.sp_fl_put(2.75); g = FlObj.new; g.instance_variable_set(:@x, 2.75)
  m = Marshal.load(Marshal.dump(o))
  [Marshal.dump(o) == Marshal.dump(g), m.get_x, m.instance_variables]
end
t('fl: flip to nil, Integer, object and back') do
  o = FlObj.new; o.sp_fl_put(1.5)
  r = []
  o.instance_variable_set(:@x, nil); r << (o.sp_fl_add(1.0) rescue $!.class) << o.get_x
  o.instance_variable_set(:@x, 2); r << o.sp_fl_add(0.5) << o.sp_fl_get
  o.instance_variable_set(:@x, :sym); r << (o.sp_fl_get rescue $!.class)
  o.sp_fl_put(3.0); r << o.sp_fl_add(1.0) << o.get_x
  o.sp_fl_put(7.5); o.instance_variable_set(:@x, 9); r << o.get_x << o.sp_fl_add(1.0)
  r
end
t('fl: removed and re-added') do
  o = FlObj.new; o.sp_fl_put(4.5)
  r = [o.remove_instance_variable(:@x), o.instance_variables, (o.sp_fl_get rescue $!.class), o.get_x]
  o.sp_fl_put(5.5); r << o.instance_variables << o.get_x << o.sp_fl_add(1.0)
  o.remove_instance_variable(:@y); o.sp_fl_add(1.0); r << o.instance_variables << o.get_x
end
t('fl: special values') do
  o = FlObj.new
  [-0.0, Float::INFINITY, -Float::INFINITY, 1.0e-320, 1.7976931348623157e308, 5.0e-324].map do |v|
    o.sp_fl_put(v); x = o.get_x
    [x, (1 / x rescue $!.class), o.sp_fl_get, o.instance_variable_get(:@x).equal?(x)]
  end + [(o.sp_fl_put(Float::NAN); o.get_x.nan?)]
end
# (the bits themselves are not observable: IronRuby's pack and unpack make every NaN the canonical one)
t('fl: NaNs of several bit patterns') do
  o = FlObj.new
  [0x7ff8000000000001, 0xfff8000000000000, 0x7ff0000000000001, 0xfff0000000000abc].map do |bits|
    o.sp_fl_put([bits].pack('Q<').unpack1('D'))
    [o.get_x.nan?, o.sp_fl_get.nan?, o.instance_variable_get(:@x).nan?]
  end
end
t('fl: identity') do
  o = FlObj.new
  [1.5, 1.0e-320, 1.7976931348623157e308].map do |v|
    o.sp_fl_put(v)
    [o.get_x.equal?(o.get_x), o.get_x.object_id == o.get_x.object_id, o.instance_variable_get(:@x).equal?(o.get_x)]
  end
end
t('fl: to Integer by the typed code') { o = FlObj.new; o.sp_fl_put(1.5); [o.get_x.to_i, o.get_x.class] }

# ---------------------------------------------------------------- 20. instance variable writes held back
#
# In Util/jit-scan-matrix.rb, run the same way: its rows need String#length, #[] and #== to be the
# library methods, and the sections above leave them aliased (13, and the redefinitions of section 3),
# which keeps the method JIT from compiling `read' here at all.

# ---------------------------------------------------------------- 21. Integer instance variables stored raw
# As section 19, for an Integer the typed code holds as an int or a long. perf/intivar (commit
# 58013a9, taken out again: Util/perf/LEDGER.md, Rejected) stored it into an IntLocation from
# `@n = i', `@n op= i' and `o.n = i' and read it raw behind GuardInt and GuardLong; the rows stay
# for the next attempt. A value past a long is a Bignum, boxed.
# The writers end with a read: a write that is a method's value is stored boxed, its box returned.
class InObj
  attr_accessor :w
  def initialize; @n = 0; @y = 1; @w = 0; end
  def sp_in_add(d) = (@n += d; @n)
  def sp_in_put(i) = (@n = i + 0; @n)
  def sp_in_get = @n + 0
  def sp_in_mul(k) = (@n = @n * k; @n)
  def sp_in_idx(a) = a[@n]
  def get_n = @n
end
def sp_in_attr(o, d) = (o.w = o.w + d; o.w)
inobj = InObj.new
warm { |i| inobj.sp_in_add(1); inobj.sp_in_put(i * 1000); inobj.sp_in_get; inobj.sp_in_mul(1); inobj.sp_in_idx([1, 2]); sp_in_attr(inobj, 1) }
t('int: raw state seen by everything') do
  o = InObj.new; o.sp_in_put(5000); 5.times { o.sp_in_add(1); sp_in_attr(o, 2000) }
  [o.get_n, o.sp_in_get, o.instance_variable_get(:@n), o.w, o.instance_variables, o.instance_variable_defined?(:@n),
   o.inspect.sub(/0x\h+/, ''), o.instance_variables.map { |v| o.instance_variable_get(v) }]
end
t('int: dup and clone get copies') do
  o = InObj.new; o.sp_in_put(1500); o.sp_in_add(1); d = o.dup; c = o.clone
  3.times { d.sp_in_add(1000); c.sp_in_add(2000) }
  o.sp_in_add(25)
  [o.get_n, d.get_n, c.get_n]
end
t('int: frozen refuses a raw store') do
  o = InObj.new; o.sp_in_put(1500); o.sp_in_add(1); o.freeze
  [(o.sp_in_add(1) rescue $!.class), (o.sp_in_put(2) rescue $!.class), (sp_in_attr(o, 1) rescue $!.class), o.get_n]
end
t('int: Marshal same bytes as boxed') do
  o = InObj.new; o.sp_in_put(70_000); o.sp_in_add(1); g = InObj.new; g.instance_variable_set(:@n, 70_001)
  m = Marshal.load(Marshal.dump(o))
  [Marshal.dump(o) == Marshal.dump(g), m.get_n, m.instance_variables]
end
t('int: past an Int32, a long, and back') do
  o = InObj.new; o.sp_in_put(2147483646); o.sp_in_add(1)
  r = [o.sp_in_add(1), o.sp_in_add(1), o.get_n, o.sp_in_get, o.instance_variable_get(:@n)]
  r << o.sp_in_mul(2**31) << o.sp_in_mul(2**31) << o.get_n.class << o.sp_in_add(1) << o.sp_in_get
  o.sp_in_put(-5); r << o.sp_in_add(2**62) << o.sp_in_add(2**62) << o.sp_in_add(-(2**63)) << o.get_n
end
t('int: flip to nil, Float, String and back') do
  o = InObj.new; o.sp_in_put(1500); o.sp_in_add(1)
  r = []
  o.instance_variable_set(:@n, nil); r << (o.sp_in_add(1) rescue $!.class) << o.get_n
  o.instance_variable_set(:@n, 2.5); r << o.sp_in_add(1) << o.sp_in_get
  o.instance_variable_set(:@n, 'str'); r << (o.sp_in_get rescue $!.class) << (o.sp_in_idx([1]) rescue $!.class)
  o.sp_in_put(3000); r << o.sp_in_add(1) << o.get_n
  o.sp_in_put(7500); o.instance_variable_set(:@n, 9); r << o.get_n << o.sp_in_add(1)
  o.instance_variable_set(:@n, 10**30); r << o.sp_in_add(1) << (o.sp_in_idx([1]) rescue $!.class)
  r
end
t('int: removed and re-added') do
  o = InObj.new; o.sp_in_put(4500); o.sp_in_add(1)
  r = [o.remove_instance_variable(:@n), o.instance_variables, (o.sp_in_get rescue $!.class), o.get_n]
  o.sp_in_put(5500); r << o.instance_variables << o.get_n << o.sp_in_add(1)
  o.remove_instance_variable(:@y); o.sp_in_add(1); r << o.instance_variables << o.get_n
end
t('int: identity and hash') do
  o = InObj.new
  [5, 999, 1000, 70_000, 2147483647, 2**40, -(2**40)].map do |v|
    o.sp_in_put(v); o.sp_in_add(0); n = o.get_n
    [n.equal?(o.get_n), n.object_id == v.object_id, n.hash == v.hash, { v => 1 }[n], n.eql?(v), o.instance_variable_get(:@n).equal?(n)]
  end
end
t('int: as an index and a count') { o = InObj.new; o.sp_in_put(2); o.sp_in_add(1); [o.sp_in_idx([0, 1, 2, 3, 4]), 'ab' * o.get_n, Array.new(o.get_n, 0)] }
