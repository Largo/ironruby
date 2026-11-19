# Differential matrix for `raise' in the method JIT (Src/Ruby/Runtime/Jit/): a `raise' in a
# typed body is a deopt, and the generic body, run again from the start, is what raises.
# Run under CRuby and under ./ir.sh - with the JIT on and off - and diff:
#
#   ruby Util/jit-raise-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-raise-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT Util/jit-raise-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# All three must be identical. Every method is called well past the JIT's threshold (40
# calls) with arguments that do not raise, and then probed with ones that do: what is
# printed is the exception, its message and the three innermost frames (line and label), so
# a raise that came from anywhere but the method's own generic frame shows; and, where the
# body did something before the raise, the state afterwards, so a restart that did it twice
# shows. Which methods were specialized is not part of the output:
#
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-raise-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]'

HOT = 120

# Calls the block HOT times so that the method it calls turns hot.
def warm
  i = 0
  while i < HOT
    yield i
    i += 1
  end
end

def rz(label)
  print label.ljust(56), ' => '
  begin
    v = yield
    puts "#{v.inspect} (#{v.class})"
  rescue Exception => e
    locs = (e.backtrace_locations || []).first(3).map { |l| "#{l.lineno}:#{l.label}" }.join(' < ')
    puts "#{e.class}: #{e.message.inspect} at #{locs}"
  end
end

$rz_log = []
def rz_note(x)
  $rz_log << x
  "noted #{x}"
end

def rz_guard(n)
  raise ArgumentError, 'negative' if n < 0
  n + 1
end

def rz_unless(x)
  raise 'value is null' unless x
  x
end

# (On one line each, and no interpolation: IronRuby gives a statement of several lines its first line in
# a backtrace, and a raise of an interpolated String the line of the statement before it.)
def rz_else(n)
  if n < 10 then n * 2 else raise RangeError, 'too big: ' + n.to_s end
end

def rz_case(n)
  case n when 1 then 10 when 2 then 20 else raise KeyError, 'no ' + n.to_s end
end

def rz_arg_effect(n)
  raise rz_note(n) if n > 5
  n
end

def rz_ternary(n)
  n > 0 ? n : raise('not positive')
end

def rz_or(x)
  x || raise('none')
end

def rz_or_word(x)
  x or raise IndexError
  x
end

def rz_value(n)
  y = (n < 0 ? raise('neg') : n * 2)
  y + 1
end

def rz_two(a, b)
  raise 'a is null' unless a
  raise 'b is null' unless b
  a
end

def rz_kernel(n)
  ::Kernel.raise(::TypeError, 'zero') if n == 0
  n
end

def rz_kernel_bare(n)
  Kernel.raise TypeError, 'zero' if n == 0
  n
end

def rz_instance(n)
  raise ArgumentError.new('made') if n == 3
  n
end

def rz_not_exception(n)
  raise 42 if n == 3
  n
end

def rz_cause(n)
  raise 'with cause', cause: nil if n == 3
  n
end

def rz_bare(n)
  raise if n < 0
  n
end

def rz_return(n)
  return 0 if n == 0
  raise 'odd' if n % 2 == 1
  n / 2
end

def rz_overflow(n)
  raise 'big' if n * n > 100
  n
end

def rz_float(x)
  raise FloatDomainError, 'negative' if x < 0.0
  Math.sqrt(x)
end

def rz_opt(a, b = 2)
  raise ZeroDivisionError, 'b' if b == 0
  a / b
end

def rz_kw(a, b: 2)
  raise ArgumentError, 'b' if b == 0
  a / b
end

def rz_loop(n)
  i = 0
  s = 0
  while i < n
    raise 'sum too big' if s > 100
    s += i
    i += 1
  end
  s
end

def rz_both(n)
  if n > 0
    raise 'positive'
  else
    raise 'not positive'
  end
end

def rz_always
  raise NotImplementedError, 'abstract'
end

def rz_leaf(a)
  raise 'leaf zero' if a == 0
  100 / a
end

def rz_caller(a)
  rz_leaf(a) + 1
end

def rz_rec(n, lim)
  raise 'too deep' if n > lim
  n == 0 ? 0 : rz_rec(n - 1, lim) + 1
end

class RzOther
  attr_accessor :v
  def initialize; @v = 0; end
  def raise(x); @v += 100; :other_raise; end
end

class RzBox
  attr_accessor :count, :v
  def initialize; @count = 0; @v = 0; @o = RzOther.new; end
  def other; @o; end

  def after_ivar(n)
    @count += 1
    raise 'after ivar' if n < 0
    n
  end

  def before_ivar(n)
    raise 'before ivar' if n < 0
    @count += 1
    n
  end

  def after_attr(n)
    @o.v = n
    raise 'after attr' if n < 0
    n
  end

  def after_global(n)
    $rz_g = n
    raise 'after global' if n < 0
    n
  end

  def loop_ivar(n)
    i = 0
    while i < n
      @count += 1
      raise 'loop ivar' if @count > 1_000_000
      i += 1
    end
    i
  end

  def rec_fx(n)
    @count += 1
    raise 'rec seven' if n == 7
    n == 0 ? 0 : rec_fx(n - 1) + 1
  end

  def with_receiver(o, n)
    o.raise(n) if n < 0
    n
  end

  def frozen_then(n)
    raise 'checked first' if n < 0
    @v = n
  end
end

class RzOwn
  def initialize; @seen = 0; end
  attr_reader :seen
  def check(n)
    raise 'own' if n < 0
    n
  end

  private

  def raise(*args)
    @seen += 1
    :mine
  end
end

class RzLate
  def check(n)
    raise 'late' if n < 0
    n
  end
end

warm { |i| rz_guard(i); rz_unless(i); rz_else(i % 10); rz_case(i % 2 + 1); rz_arg_effect(i % 5); rz_ternary(i + 1) }
warm { |i| rz_or(i); rz_or_word(i); rz_value(i); rz_two(i, i); rz_kernel(i + 1); rz_kernel_bare(i + 1); rz_instance(i + 4) }
warm { |i| rz_not_exception(i + 4); rz_cause(i + 4); rz_bare(i); rz_return(i * 2); rz_overflow(i % 10); rz_float(i * 1.5) }
warm { |i| rz_opt(i); rz_opt(i, 3); rz_kw(i); rz_kw(i, b: 3); rz_loop(i % 10); rz_leaf(i + 1); rz_caller(i + 1); rz_rec(3, 10) }

rz('rz_guard ok')            { rz_guard(1) }
rz('rz_guard raises')        { rz_guard(-1) }
rz('rz_guard Float')         { rz_guard(-1.5) }
rz('rz_guard Bignum')        { rz_guard(-(2**70)) }
rz('rz_guard no <')          { rz_guard(nil) }
rz('rz_guard again')         { [rz_guard(5), rz_guard(2**40)] }
rz('rz_unless nil')          { rz_unless(nil) }
rz('rz_unless false')        { rz_unless(false) }
rz('rz_unless ok')           { rz_unless(:x) }
rz('rz_else raises')         { rz_else(11) }
rz('rz_else ok')             { rz_else(4) }
rz('rz_case raises')         { rz_case(3) }
rz('rz_case ok')             { [rz_case(1), rz_case(2)] }
rz('rz_arg_effect')          { rz_arg_effect(6) }
rz('rz_arg_effect log')      { $rz_log }
rz('rz_ternary')             { rz_ternary(0) }
rz('rz_or nil')              { rz_or(nil) }
rz('rz_or ok')               { rz_or(7) }
rz('rz_or_word')             { rz_or_word(false) }
rz('rz_value')               { rz_value(-3) }
rz('rz_value ok')            { rz_value(3) }
rz('rz_two a')               { rz_two(nil, 1) }
rz('rz_two b')               { rz_two(1, nil) }
rz('rz_two both')            { rz_two(nil, nil) }
rz('rz_kernel')              { rz_kernel(0) }
rz('rz_kernel_bare')         { rz_kernel_bare(0) }
rz('rz_instance')            { rz_instance(3) }
# (CRuby's backtrace has a Kernel#raise frame here, IronRuby's has not)
rz('rz_not_exception')       { begin; rz_not_exception(3); rescue TypeError => e; [e.class, e.message]; end }
rz('rz_cause')               { begin; raise 'outer'; rescue; begin; rz_cause(3); rescue => e; [e.message, e.cause]; end; end }
rz('rz_bare no $!')          { rz_bare(-1) }
rz('rz_bare in rescue')      { begin; raise IOError, 'first'; rescue; rz_bare(-1); end }
rz('rz_return odd')          { rz_return(7) }
rz('rz_return ok')           { [rz_return(0), rz_return(8)] }
rz('rz_overflow raises')     { rz_overflow(11) }
rz('rz_overflow Int64')      { rz_overflow(2**40) }
rz('rz_overflow Bignum')     { rz_overflow(2**70) }
rz('rz_float')               { rz_float(-4.0) }
rz('rz_float ok')            { rz_float(4.0) }
rz('rz_float Integer')       { rz_float(-4) }
rz('rz_opt default')         { rz_opt(8) }
rz('rz_opt zero')            { rz_opt(8, 0) }
rz('rz_kw default')          { rz_kw(8) }
rz('rz_kw zero')             { rz_kw(8, b: 0) }
rz('rz_loop ok')             { rz_loop(5) }
rz('rz_loop raises')         { rz_loop(100) }
rz('rz_both')                { [(rz_both(1) rescue $!.message), (rz_both(0) rescue $!.message)] }
rz('rz_always')              { rz_always }
warm { begin; rz_always; rescue NotImplementedError; end; rz_both(1) rescue nil }
rz('rz_always hot')          { rz_always }
rz('rz_both hot')            { rz_both(0) }
rz('rz_leaf')                { rz_leaf(0) }
rz('rz_caller')              { rz_caller(0) }
rz('rz_caller ok')           { rz_caller(4) }
rz('rz_rec')                 { rz_rec(12, 10) }
rz('rz_rec inner')           { rz_rec(3, 10) }

rz_box = RzBox.new
rz_frozen = RzBox.new
warm { |i| rz_box.after_ivar(i); rz_box.before_ivar(i); rz_box.after_attr(i); rz_box.after_global(i); rz_box.loop_ivar(3) }
warm { |i| rz_box.rec_fx(3); rz_box.with_receiver(rz_box.other, i); rz_frozen.frozen_then(i) }
rz_box.count = 0
rz('after_ivar')             { rz_box.after_ivar(-1) }
rz('after_ivar count')       { rz_box.count }
rz('before_ivar')            { rz_box.before_ivar(-1) }
rz('before_ivar count')      { rz_box.count }
rz('after_attr')             { rz_box.after_attr(-5) }
rz('after_attr v')           { rz_box.other.v }
rz('after_global')           { rz_box.after_global(-6) }
rz('after_global $rz_g')     { $rz_g }
rz_box.count = 999_990
rz('loop_ivar')              { rz_box.loop_ivar(100) }
rz('loop_ivar count')        { rz_box.count }
rz_box.count = 0
rz('rec_fx')                 { rz_box.rec_fx(9) }
rz('rec_fx count')           { rz_box.count }
rz('rec_fx below')           { [rz_box.rec_fx(5), rz_box.count] }
rz('with_receiver')          { [rz_box.with_receiver(rz_box.other, -1), rz_box.other.v] }
rz_frozen.freeze
rz('frozen_then raise')      { rz_frozen.frozen_then(-1) }
rz('frozen_then write')      { begin; rz_frozen.frozen_then(1); rescue FrozenError => e; [e.class, e.backtrace_locations[0].label]; end }

# a raise of the class's own: it is called, it returns, and the body goes on
rz_own = RzOwn.new
warm { |i| rz_own.check(i) }
rz('own raise')              { [rz_own.check(-1), rz_own.check(-2), rz_own.seen] }
rz('own raise many')         { s = 0; 3000.times { |i| s += rz_own.check(i.odd? ? -1 : i) }; [s, rz_own.seen] }

# defined after the method is hot
rz_late = RzLate.new
warm { |i| rz_late.check(i) }
rz('late before')            { rz_late.check(-1) }
class RzLate
  def raise(*) = :late_raise
end
rz('late own raise')         { rz_late.check(-1) }
class RzLate
  remove_method :raise
end
rz('late removed')           { rz_late.check(-1) }
def rz_late.raise(*) = :singleton_raise
rz('late singleton')         { rz_late.check(-1) }

# raised and rescued far more often than a typed body may deopt before it is retired
rz('raise in a loop')        { s = 0; 5000.times { |i| begin; s += rz_guard(i % 3 == 0 ? -1 : i); rescue ArgumentError; s -= 1; end }; s }
rz('rz_guard after that')    { [rz_guard(1), (rz_guard(-1) rescue $!.class)] }
rz('raise in threads')       { 4.times.map { |k| Thread.new { rz_n = 0; 500.times { |i| begin; rz_unless(i % 5 == k ? nil : i); rescue RuntimeError; rz_n += 1; end }; rz_n } }.map(&:value) }
