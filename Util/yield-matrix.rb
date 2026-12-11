# Differential matrix for methods that yield, compiled by the method JIT (IR_JIT_YIELD; Docs/jit-resume-deopt.md,
# "Methods that yield"). Each yielder is a def of a source file of its own, run hot with a block until it is a typed
# body, then probed: break, next, return through one and two yielders, raises rescued in the yielder and in the caller,
# ensure, the block's arity and destructuring, yield of 0/1/2/Array values, caller locals read and written (after a
# deopt too), no block, a block passed as &blk / &:sym / a lambda / a Method / nil, redefinitions while the yielder
# runs, deopts before, between and after yields, recursion, backtraces and caller_locations, binding and eval in the
# block, TracePoint and set_trace_func, Fiber.yield in the block, threads, a frozen receiver. The output must match
# CRuby's:
#
#   ruby Util/yield-matrix.rb > /tmp/cruby.txt
#   ./ir.sh Util/yield-matrix.rb > /tmp/ir.txt
#   diff /tmp/cruby.txt /tmp/ir.txt
#
# (also with -X:NoJIT, IR_JIT_RESUME_INTERP=0 and IR_JIT_YIELD=0)
#
# A row marked typed checks on IronRuby that its yielder is a typed body before and after the probe (on stderr, exit
# status 1 if not: stdout is the same on every engine); IR_YIELD_MATRIX_LIST=1 lists every row with whether it was.
require 'tmpdir'
$stdout.sync = true
WARM = 3000

if RUBY_ENGINE == 'ironruby'
  JIT_I = System::Reflection::BindingFlags.NonPublic | System::Reflection::BindingFlags.Public | System::Reflection::BindingFlags.Instance
  JIT_S = System::Reflection::BindingFlags.NonPublic | System::Reflection::BindingFlags.Static
  jit_type = ->(name, assembly = 'IronRuby') { System::Type.get_type("#{name}, #{assembly}") }
  JIT_STUB = jit_type['IronRuby.Runtime.Jit.JitStub']
  JIT_METHOD_INFO = jit_type['IronRuby.Runtime.Calls.RubyMethodInfo']
  JIT_INFO = jit_type['IronRuby.Builtins.UnboundMethod', 'IronRuby.Libraries'].get_property('Info', JIT_I)
  JIT_BODY = JIT_METHOD_INFO.get_property('Body', JIT_I)
  JIT_DELEGATE = jit_type['IronRuby.Runtime.Calls.RubyMethodBody'].get_field('_delegate', JIT_I)
  JIT_TARGET = System::Delegate.to_clr_type.get_property('Target')
  JIT_STATE = JIT_STUB.get_field('_state', JIT_I)
  JIT_CURRENT = JIT_STUB.get_field('_current', JIT_I)
  JIT_MISSES = jit_type['IronRuby.Runtime.Jit.JitStub+Specialization'].get_field('GuardMisses', JIT_I)
  JIT_REFERENCE_EQUALS = System::Object.to_clr_type.get_method('ReferenceEquals')
  JIT_ARGS = System::Environment.get_command_line_args.map(&:to_s)
  # the yielders are typed in this run (not -X:NoJIT, not with resume or yields off): rows are checked
  JIT_ON = !$*.include?('--no-check') && ENV['IR_JIT_YIELD'] != '0' && !JIT_ARGS.include?('-X:NoJIT') &&
    jit_type['IronRuby.Runtime.Jit.JitResumeInterp'].get_field('Enabled', JIT_S).get_value(nil)

  def jit_current(mod, name)
    info = JIT_INFO.get_value(mod.instance_method(name), nil)
    return nil unless JIT_METHOD_INFO.is_instance_of_type(info)
    d = JIT_DELEGATE.get_value(JIT_BODY.get_value(info, nil))
    stub = d && JIT_TARGET.get_value(d, nil)
    return nil unless JIT_STUB.is_instance_of_type(stub)
    JIT_STATE.get_value(stub) == 1 ? JIT_CURRENT.get_value(stub) : nil
  end

  def jit_same(a, b) = JIT_REFERENCE_EQUALS.invoke(nil, System::Array[System::Object].new([a, b]))

  jit_current(Object, :inspect)
  JIT_STATE.get_value(nil) rescue nil
  JIT_TARGET.get_value(nil, nil) rescue nil
  jit_same(nil, nil)
  JIT_MISSES.get_value(nil) rescue nil
end
$jit_check_failed = 0
$jit_rows = 0
at_exit do
  if $jit_check_failed > 0
    warn "yield-matrix: #{$jit_check_failed} of #{$jit_rows} typed rows ran a generic body"
    exit!(1)
  end
end

# A row: the probe's output on stdout; on IronRuby, whether the yielder's typed body ran the probe: it is typed when the
# probe starts, the entry's guards sent none of the probe's calls to the generic body (Specialization.GuardMisses) and,
# unless typed is :before (the probe redefines a method or enables tracing, which retires the body), it is still the same
# body after the probe. A row whose probe runs the generic body on purpose (an argument of a class the body was not
# warmed with) passes typed = false and is a fallback row.
def row(label, mod, name, typed)
  spec = (RUBY_ENGINE == 'ironruby' && JIT_ON && typed) ? jit_current(mod, name) : :unchecked
  misses = JIT_MISSES.get_value(spec) if spec && spec != :unchecked
  result = begin
    yield
  rescue Exception => e
    [:raised, e.class, e.message[0, 70]]
  end
  puts "#{label}: #{result.inspect}"
  return if spec == :unchecked
  $jit_rows += 1
  missed = spec && JIT_MISSES.get_value(spec) != misses
  ok = spec && !missed && (typed == :before || jit_same(spec, jit_current(mod, name)))
  why = !spec ? 'was not typed' : missed ? 'ran its generic body (a guard failed)' : 'was dropped during the probe'
  warn "yield-matrix: #{label}: #{mod}##{name} #{why}" unless ok
  warn "row #{label}: #{ok ? 'typed' : 'generic'}" if ENV['IR_YIELD_MATRIX_LIST'] == '1'
  $jit_check_failed += 1 unless ok
end

def bt(e, n) = e.backtrace.first(n).map { |l| l.sub(/^.*\//, '').sub(/:in /, ' ') }

# ---------------------------------------------------------------- the yielders (a file of their own)

SRC = <<~'R'
  YM_OFF = false unless defined?(YM_OFF)
  class Ym
    attr_accessor :log, :a, :f, :l, :c
    def initialize; @a = [10, 20, 30, 40]; @f = 0; @l = 4; @c = 0; @log = []; end

    def y0; yield; end
    def y1(x); yield x; end
    def y2(a, b); yield a, b; end
    def yargs(x); yield((@c = x), x * 2); end
    def yarr(x); yield [x, x + 1]; end
    def ynest(x); yield x, [x + 1, x + 2]; end
    def yval(x)
      v = yield x
      v
    end
    def loop_y(n)
      i = 0
      while i < n
        yield i
        i += 1
      end
      n
    end
    def each
      (@f..(@l - 1)).each do |i|
        yield @a[i]
      end
    end
    def each_ex
      (@f...@l).each do |i|
        yield @a[i]
      end
    end
    def has_some
      (@f..(@l - 1)).each do |i|
        return true if yield @a[i]
      end
      false
    end
    def get_one
      (@f..(@l - 1)).each do |i|
        e = @a[i]
        return e if yield e
      end
      nil
    end
    def twice(x)
      p = yield x
      q = yield p
      [p, q]
    end
    def between(x)
      p = yield x
      z = p + 1
      q = yield z
      [p, z, q]
    end
    def eff(x)
      @c += 1
      v = yield x
      @c += 1
      v
    end
    def inputs_do(dir)
      if dir == :forward
        yield @a[0]
        yield @a[1]
      else
        yield @a[2]
      end
      dir
    end
    def bg(x)
      if block_given?
        yield x
      else
        :none
      end
    end
    def ens(x)
      begin
        yield x
      ensure
        @log << :ensured
      end
    end
    def resc(x)
      begin
        yield x
      rescue ArgumentError => e
        [:rescued, e.message]
      end
    end
    def two_each
      (@f..(@l - 1)).each do |i|
        yield @a[i], i
      end
    end
    def yself(x); yield self, x; end
    # its yield left out where it is compiled: a body that takes its block all the same, typed in resume mode
    def gated(x)
      yield x if YM_OFF
      block_given? ? x + 1 : x
    end
    def two_lines(skip)
      yield 1 unless skip
      x = 2
      yield x
    end

    # (a..b).each run inline: the call's value is the Range, one object for two Integer literals (CRuby's putobject)
    def lit_each = (1..3).each { |i| @c += i }
    def lit_each_ex = (1...3).each { |i| @c += i }
    def lit_assign
      r = (1..3).each { |i| @c += i }
      r
    end
    def lit_break = (1..3).each { |i| break i * 10 if i == 2 }
    def lit_stmt
      (1..3).each { |i| @c += i }
      @c
    end
    def var_each(n) = (n..3).each { |i| @c += i }
    def var_stmt(n)
      (n..3).each { |i| @c += i }
      @c
    end

    # Proc#call from a typed body
    attr_reader :fn
    def fn=(f); @fn = f; end
    def pcall(pr, x); pr.call(x); end
    def pcall2(pr, a, b); pr.call(a, b); end
    def pcall0(pr); pr.call; end
    def pcall_attr(m); fn.call(m, @c); end
    def pcall_dot(pr, x); pr.(x); end
  end
R

dir = Dir.mktmpdir('yield-matrix-')
at_exit { require 'fileutils'; FileUtils.rm_rf(dir) }
FILE = File.join(dir, 'yield_cases.rb')
File.write(FILE, SRC)
load FILE

$o = Ym.new
def fresh = ($o.a = [10, 20, 30, 40]; $o.f = 0; $o.l = 4; $o.c = 0; $o.log = []; $o)

# each yielder hot with the blocks it is seen with; every row loads the file again (a new stub, profiled from nothing) and
# warms its yielder, so that a row whose probe retires a body leaves the next row a typed one
WARMERS = {
  y0: ->(o) { s = 0; o.y0 { s += 1 } },
  y1: ->(o) { s = 0; o.y1(1) { |x| s += x } },
  y2: ->(o) { s = 0; o.y2(1, 2) { |a, b| s += a + b } },
  yargs: ->(o) { s = 0; o.yargs(1) { |a, b| s += a + b } },
  yarr: ->(o) { s = 0; o.yarr(1) { |a, b| s += a + b } },
  ynest: ->(o) { s = 0; o.ynest(1) { |a, (b, c)| s += a + b + c } },
  yval: ->(o) { o.yval(1) { |x| x + 1 } },
  loop_y: ->(o) { s = 0; o.loop_y(3) { |i| s += i } },
  each: ->(o) { s = 0; o.each { |x| s += x } },
  each_ex: ->(o) { s = 0; o.each_ex { |x| s += x } },
  has_some: ->(o) { o.has_some { |x| x == 30 } },
  get_one: ->(o) { o.get_one { |x| x > 15 } },
  twice: ->(o) { o.twice(1) { |x| x * 2 } },
  between: ->(o) { o.between(1) { |x| x * 2 } },
  eff: ->(o) { o.eff(1) { |x| x } },
  inputs_do: ->(o) { s = 0; o.inputs_do(:forward) { |x| s += x }; o.inputs_do(:back) { |x| s += x } },
  bg: ->(o) { o.bg(1) { |x| x }; o.bg(1) },
  ens: ->(o) { o.ens(1) { |x| x } },
  resc: ->(o) { o.resc(1) { |x| x } },
  two_each: ->(o) { s = 0; o.two_each { |x, i| s += x + i } },
  yself: ->(o) { o.yself(1) { |r, x| x } },
  gated: ->(o) { o.gated(1) { }; o.gated(1) },
  two_lines: ->(o) { o.two_lines(false) { |x| x }; o.two_lines(true) { |x| x } },
  lit_each: ->(o) { o.lit_each },
  lit_each_ex: ->(o) { o.lit_each_ex },
  lit_assign: ->(o) { o.lit_assign },
  lit_break: ->(o) { o.lit_break },
  lit_stmt: ->(o) { o.lit_stmt },
  var_each: ->(o) { o.var_each(1) },
  var_stmt: ->(o) { o.var_stmt(1) },
  pcall: ->(o) { o.pcall(PR1, 1) },
  pcall2: ->(o) { o.pcall2(PR2, 1, 2) },
  pcall0: ->(o) { o.pcall0(PR0) },
  pcall_attr: ->(o) { o.fn = PR2; o.pcall_attr(1) },
  pcall_dot: ->(o) { o.pcall_dot(PR1, 1) },
}
PR0 = proc { 0 }
PR1 = proc { |x| x + 1 }
PR2 = proc { |a, b| [a, b] }
PR1A = proc { |a| a }

# IR_JIT_PROC_CALL=0: `pr.call' is a call the typed body does not make, and the pcall yielders stay generic
PCALL_ON = ENV['IR_JIT_PROC_CALL'] != '0'

# (warm: the yielder warmed with the probe's argument types where they are not the usual warm-up's, so that the probe's
# call passes the entry's guards)
def r(label, name, typed = true, warm: WARMERS.fetch(name), &probe)
  typed = false if !PCALL_ON && name.start_with?('pcall')
  load FILE
  WARM.times { warm.(fresh) }
  row(label, Ym, name, typed) { fresh; probe.() }
end

# ---------------------------------------------------------------- values, arity, destructuring
r('y0', :y0) { s = 0; [$o.y0 { s += 1 }, s] }
r('y1', :y1) { $o.y1(5) { |x| x * 3 } }
r('y2', :y2) { $o.y2(1, 2) { |a, b| [a, b] } }
r('y2 one param', :y2) { $o.y2(1, 2) { |a| a } }
r('y2 splat param', :y2) { $o.y2(1, 2) { |*a| a } }
r('y2 three params', :y2) { $o.y2(1, 2) { |a, b, c| [a, b, c] } }
r('y1 two params', :y1) { $o.y1(7) { |a, b| [a, b] } }
r('yarr |a, b|', :yarr) { $o.yarr(1) { |a, b| [a, b] } }
r('yarr |a|', :yarr) { $o.yarr(1) { |a| a } }
r('yarr |*a|', :yarr) { $o.yarr(1) { |*a| a } }
r('yarr |a, |', :yarr) { $o.yarr(1) { |a, | a } }
r('ynest |a, (b, c)|', :ynest) { $o.ynest(1) { |a, (b, c)| [a, b, c] } }
r('y1 |a, k:|', :y1) { $o.y1(3) { |a, k: 9| [a, k] } }
r('y1 |a, k:| hash', :y1, warm: ->(o) { o.y1({ k: 1 }) { |a, k: 0| a } }) { $o.y1({ k: 4 }) { |a, k: 9| [a, k] } }
r('y2 numbered', :y2) { $o.y2(1, 2) { _1 + _2 } }
r('y1 numbered', :y1, warm: ->(o) { o.y1([1, 2]) { _1 } }) { $o.y1([3, 4]) { _1 } }
r('y1 it', :y1) { $o.y1(6) { it * 2 } }
r('yval', :yval) { $o.yval(4) { |x| x.to_s } }
r('loop_y', :loop_y) { a = []; [$o.loop_y(4) { |i| a << i }, a] }
r('each value', :each) { a = []; [$o.each { |x| a << x }, a] }
r('each_ex value', :each_ex) { a = []; [$o.each_ex { |x| a << x }, a] }
r('each empty', :each) { $o.l = 0; a = []; [$o.each { |x| a << x }, a] }
r('two_each', :two_each) { a = []; $o.two_each { |x, i| a << [x, i] }; a }
r('yself', :yself) { $o.yself(2) { |o, x| [o.equal?($o), x] } }
r('has_some', :has_some) { [$o.has_some { |x| x == 20 }, $o.has_some { |x| x == 99 }] }
r('get_one', :get_one) { [$o.get_one { |x| x > 25 }, $o.get_one { |x| x > 99 }] }
r('twice', :twice) { $o.twice(3) { |x| x + 1 } }
r('inputs_do', :inputs_do) { a = []; [$o.inputs_do(:forward) { |x| a << x }, $o.inputs_do(:back) { |x| a << x }, a] }

# a refinement of block_given? active where the yielder is written: the call reaches the refined method
YM_REFINED = File.join(dir, 'yield_refined.rb')
File.write(YM_REFINED, <<~'R')
  class YmRefined; end
  module YmRefineBg; refine(YmRefined) { def block_given? = false }; end
  using YmRefineBg
  class YmRefined
    def bg(x) = block_given? ? yield(x) : :none
  end
R
load YM_REFINED
WARM.times { YmRefined.new.bg(1) { |x| x } }
row('block_given? refined', YmRefined, :bg, false) { [YmRefined.new.bg(1) { |x| x }, YmRefined.new.bg(2)] }

# ---------------------------------------------------------------- (a..b).each's value
# The literal's Range is one object, the same before and after the warm-up; a call whose value is used stays a call (a
# fallback row); a statement of its own runs inline. Ends that are no literals make a new (frozen) Range per call.
def lit_row(label, name, typed, &probe)
  load FILE
  o = fresh
  first = probe.(o)
  WARM.times { WARMERS.fetch(name).(fresh) }
  row(label, Ym, name, typed) do
    v = probe.(fresh)
    w = probe.(fresh)
    [v, v.class, v.frozen?, v.equal?(w), v.equal?(first), $o.c]
  end
end
lit_row('literal range each value', :lit_each, false) { |o| o.lit_each }
lit_row('literal range each ... value', :lit_each_ex, false) { |o| o.lit_each_ex }
lit_row('literal range each assigned', :lit_assign, false) { |o| o.lit_assign }
lit_row('literal range each break', :lit_break, false) { |o| o.lit_break }
lit_row('literal range each statement', :lit_stmt, true) { |o| o.lit_stmt }
lit_row('range each value', :var_each, true) { |o| o.var_each(1) }
lit_row('range each statement', :var_stmt, true) { |o| o.var_stmt(2) }

# ---------------------------------------------------------------- break, next, return
r('break', :each) { $o.each { |x| break x * 2 if x == 20 } }
r('break no value', :each) { $o.each { |x| break if x == 20 } }
r('next value', :yval) { $o.yval(2) { |x| next x * 10 if x == 2; 0 } }
r('next in each', :each) { a = []; $o.each { |x| next if x == 20; a << x }; a }
r('break loop_y', :loop_y) { $o.loop_y(10) { |i| break [:out, i] if i == 3 } }
r('break between', :twice) { $o.twice(3) { |x| break :early if x == 4; x + 1 } }
def ret_one(o) = (o.each { |x| return [:ret, x] if x == 30 }; :fell)
r('return through one', :each) { ret_one($o) }
def ret_two(o) = (o.each { |x| o.each { |y| return [:ret2, x, y] if y == 20 && x == 30 } }; :fell)
r('return through two', :each) { ret_two($o) }
def ret_has(o) = (o.has_some { |x| return :from_block if x == 20 }; :fell)
r('return from has_some block', :has_some) { ret_has($o) }
r('break from proc', :y0) { pr = proc { break 5 }; $o.y0(&pr) }
r('break from lambda', :y0) { $o.y0(&lambda { break 6 }) }
r('return from lambda', :y1) { $o.y1(2, &lambda { |x| return x * 7 }) }
def ret_after(o) = proc { return 1 }
r('return from orphan proc', :y0) { $o.y0(&ret_after($o)) }
r('break in ensure', :ens, false) { [$o.ens(1) { |x| break :b }, $o.log] }
def ens_ret(o) = (o.ens(1) { |x| return [:r, x] }; :fell)
r('return in ensure', :ens, false) { [ens_ret($o), $o.log] }

# ---------------------------------------------------------------- exceptions
r('raise in block', :each) { $o.each { |x| raise "boom #{x}" if x == 30 } }
r('raise rescued in yielder', :resc, false) { [$o.resc(1) { |x| raise ArgumentError, "bad #{x}" }, $o.resc(2) { |x| x }] }
r('raise not rescued in yielder', :resc, false) { $o.resc(1) { |x| raise TypeError, "t #{x}" } }
r('raise rescued in caller', :each) { begin; $o.each { |x| raise IndexError, "i#{x}" if x == 20 }; rescue IndexError => e; [:caller, e.message]; end }
r('ensure runs', :ens, false) { [$o.ens(3) { |x| x * 2 }, $o.log] }
r('ensure on raise', :ens, false) { v = begin; $o.ens(3) { |x| raise "e#{x}" }; rescue => e; e.message; end; [v, $o.log] }
r('throw', :each) { catch(:t) { $o.each { |x| throw :t, x if x == 30 }; :none } }

# ---------------------------------------------------------------- no block, other blocks
r('no block', :y1) { $o.y1(1) }
r('no block each', :each) { $o.each }
r('no block y0', :y0) { $o.y0 }
# (the arguments first, then no block: their effects and errors come before the LocalJumpError; nil is not what the body
# was warmed with, so that row runs the generic body)
r('no block arguments first', :yargs) { [($o.yargs(7) rescue $!.class), $o.c] }
r('no block argument raises first', :yargs, false) { [($o.yargs(nil) rescue $!.class), $o.c] }
r('block_given? no', :bg) { $o.bg(1) }
r('block_given? yes', :bg) { $o.bg(2) { |x| x * 4 } }
r('block_given? yield left out', :gated) { [$o.gated(2) { |x| :called }, $o.gated(2), $o.gated(3) { }] }
# block_given? is Kernel's only while self's class says so: a subclass's own, a module's included after the warm-up, a
# singleton method, a refinement active where the yielder is written (YM_REFINED below)
class YmOwnBg < Ym; def block_given? = false; end
class YmLaterBg < Ym; end
module YmBgMod; def block_given? = :from_module; end
r('block_given? overridden in subclass', :bg) { [YmOwnBg.new.bg(1) { |x| x }, (YmOwnBg.new.bg(1) rescue $!.class)] }
r('block_given? from a module included later', :bg, :before) do
  o = YmLaterBg.new
  a = o.bg(1) { |x| x }
  YmLaterBg.include(YmBgMod)
  [a, o.bg(2) { |x| x }, (o.bg(3) rescue $!.class), $o.bg(4) { |x| x }]
end
r('block_given? singleton', :bg, :before) { o = Ym.new; def o.block_given? = false; [o.bg(1) { |x| x }, $o.bg(2) { |x| x }] }
r('&:sym', :y1) { $o.y1(-5, &:abs) }
r('&:sym each', :each) { $o.each(&:to_s) }
r('&lambda', :y1) { $o.y1(4, &->(x) { x + 1 }) }
r('&lambda arity', :y2) { $o.y2(1, 2, &->(x) { x }) }
r('&lambda array', :yarr) { $o.yarr(1, &->(a, b) { [a, b] }) }
r('&method', :y1) { $o.y1(-3, &3.method(:+)) }
r('&nil', :y1) { $o.y1(1, &nil) }
# a block is not passed its yielder's block: its `&b' is nil, and a Method's block_given? is false
def ym_bg?(_x) = block_given?
r('block |x, &b|', :y1) { $o.y1(1) { |x, &b| b } }
r('&lambda |x, &b|', :y1) { $o.y1(1, &->(x, &b) { b.nil? }) }
r('&method block_given?', :y1) { $o.y1(1, &method(:ym_bg?)) }
r('y2 |a, b, &c|', :y2) { $o.y2(1, 2) { |a, b, &c| [a, b, c] } }
r('y0 |&b|', :y0) { $o.y0 { |&b| b } }
# the yielder's frame is in the LocalJumpError of a yield without a block
r('no block backtrace', :y1) { begin; $o.y1(1); rescue LocalJumpError => e; bt(e, 2); end }
r('no block backtrace y0', :y0) { begin; $o.y0; rescue LocalJumpError => e; bt(e, 2); end }
# (two yields on two lines: each one's own)
r('no block backtrace first yield', :two_lines) { begin; $o.two_lines(false); rescue LocalJumpError => e; bt(e, 2); end }
r('no block backtrace second yield', :two_lines) { begin; $o.two_lines(true); rescue LocalJumpError => e; bt(e, 2); end }
r('&proc', :y2) { pr = proc { |a, b| [b, a] }; $o.y2(1, 2, &pr) }
r('&proc kept', :y1) { pr = proc { |x| x }; [$o.y1(1, &pr), $o.y1(2, &pr), pr.call(3)] }

# ---------------------------------------------------------------- caller locals, deopts, effects
r('caller local read', :each) { k = 2; a = []; $o.each { |x| a << x * k }; a }
r('caller local write', :each) { s = 0; $o.each { |x| s += x }; s }
r('deopt between yields', :between) { log = []; v = $o.between(1) { |x| log << x; x == 1 ? 1.5 : x }; [v, log] }
r('deopt between yields big', :between) { log = []; v = $o.between(1) { |x| log << x; x == 1 ? 2**40 : x }; [v, log] }
r('deopt in yielder after effect', :eff) { log = []; v = $o.eff(1) { |x| log << x; x }; [v, log, $o.c] }
r('frozen receiver', :eff) { o = Ym.new.freeze; log = []; begin; o.eff(1) { |x| log << x; x }; rescue => e; [e.class, log]; end }
r('each array replaced', :each) { a = []; $o.each { |x| a << x; $o.a = [1, 2, 3, 4] if x == 10 }; a }
r('each bound grows', :each) { a = []; $o.each { |x| a << x; $o.l = 2 if x == 10 }; [a, $o.l] }
r('each element not Integer', :each) { $o.a = [1, 'two', 3.0, nil]; a = []; $o.each { |x| a << x }; a }
r('each float bounds', :each, :before) { $o.f = 0.0; a = []; begin; $o.each { |x| a << x }; rescue => e; [e.class, a]; end }
r('each nil bound', :each, :before) { $o.l = nil; begin; $o.each { |x| x }; rescue => e; e.class; end }
r('each big bound', :each) { $o.l = 2**40; $o.a = []; n = 0; $o.each { |x| n += 1; break if n == 3 }; n }
r('block deopts mid each', :each) { s = 0; $o.each { |x| s += (x == 30 ? 0.5 : x) }; s }
r('block local after deopt', :each) { s = 0; m = 1; $o.each { |x| m = 2.5 if x == 20; s += x * m }; [s, m] }
r('recursion', :each) do
  d = 0
  walk = ->(depth) { $o.each { |x| d += 1; walk.(depth + 1) if depth < 2 && x == 10 } }
  walk.(0)
  d
end
r('recursion has_some', :has_some) { $o.has_some { |x| $o.has_some { |y| y == x + 10 } } }

# ---------------------------------------------------------------- redefinitions while running
r('yielder redefined mid each', :each, :before) do
  a = []
  $o.each do |x|
    a << x
    Ym.class_eval { def has_some = :redefined } if x == 20
  end
  r = [a, $o.has_some { true }]
  load FILE
  r
end
r('each redefined mid each', :each, :before) do
  a = []
  $o.each do |x|
    a << x
    Ym.class_eval { def each = :new_each } if x == 20
  end
  r = [a, $o.each { }]
  load FILE
  r
end
r('Array#[] redefined in block', :each, :before) do
  a = []
  $o.each do |x|
    a << x
    if x == 20
      class Array; alias_method :__ym_orig, :[]; def [](i) = (i.is_a?(Integer) ? :patched : __ym_orig(i)); end
    end
  end
  class Array; alias_method :[], :__ym_orig; remove_method :__ym_orig; end
  a
end
r('Range#each redefined', :each, :before) do
  class Range; alias_method :__ym_each, :each; def each(&b) = (__ym_each(&b); :mine); end
  v = $o.each { }
  class Range; alias_method :each, :__ym_each; remove_method :__ym_each; end
  v
end

# ---------------------------------------------------------------- frames
r('backtrace in block', :each) { begin; $o.each { |x| raise 'bt' if x == 20 }; rescue => e; bt(e, 4); end }
r('backtrace via callee', :y1) { def ym_boom(x) = raise("cb #{x}"); begin; $o.y1(3) { |x| ym_boom(x) }; rescue => e; bt(e, 4); end }
r('backtrace inputs_do', :inputs_do) { begin; $o.inputs_do(:forward) { |x| raise 'i' if x == 20 }; rescue => e; bt(e, 3); end }
r('caller_locations', :y1) { $o.y1(1) { caller_locations(0, 3).map { |l| [l.label, l.lineno] } } }
r('caller_locations each', :each) { a = nil; $o.each { |x| a = caller_locations(0, 4).map { |l| [l.label, l.lineno] } if x == 30 }; a }
r('caller after deopt', :between) { a = []; $o.between(1) { |x| a << caller(0, 2).map { _1.sub(/^.*\//, '') }; x == 1 ? 1.5 : x }; a }
r('binding in block', :y1) { z = 3; $o.y1(2) { |x| binding.local_variable_get(:z) + x } }
r('eval in block', :y1) { z = 4; $o.y1(2) { |x| eval('z + x') } }
r('local_variables in block', :y1) { z = 5; $o.y1(2) { |x| local_variables.sort } }
r('proc in block', :y1) { $o.y1(2) { |x| proc { x * 2 } }.call }
r('Proc.new in block', :y1) { $o.y1(2) { |x| Proc.new { x * 3 } }.call }

# ---------------------------------------------------------------- Proc#call from a typed body
r('pcall', :pcall) { $o.pcall(proc { |x| x * 2 }, 4) }
r('pcall lambda', :pcall) { $o.pcall(->(x) { x * 3 }, 4) }
r('pcall lambda arity', :pcall, :before) { $o.pcall(->(x, y) { x }, 4) }
r('pcall proc destructures', :pcall, warm: ->(o) { o.pcall(PR1A, [1, 2]) }) { $o.pcall(proc { |a, b| [a, b] }, [1, 2]) }
r('pcall lambda takes array', :pcall, warm: ->(o) { o.pcall(PR1A, [1, 2]) }) { $o.pcall(->(a) { a }, [1, 2]) }
r('pcall0', :pcall0) { $o.pcall0(proc { |*a| a }) }
r('pcall2', :pcall2) { $o.pcall2(proc { |a, b, c| [a, b, c] }, 1, 2) }
r('pcall_attr', :pcall_attr) { $o.fn = proc { |m, c| [m, c] }; $o.pcall_attr(5) }
r('pcall_dot', :pcall_dot) { $o.pcall_dot(proc { |x| -x }, 4) }
r('pcall Method', :pcall, :before) { $o.pcall(5.method(:+), 4) }
r('pcall &:sym proc', :pcall, :before) { $o.pcall(:abs.to_proc, -4) }
r('pcall not callable', :pcall, :before) { $o.pcall(42, 4) }
r('pcall own call', :pcall, :before) { o = Object.new; def o.call(x) = [:own, x]; $o.pcall(o, 4) }
r('pcall break', :pcall) { $o.pcall(proc { |x| break x }, 4) }
r('pcall lambda return', :pcall) { $o.pcall(->(x) { return x * 5 }, 4) }
def pcall_ret(o) = (o.pcall(proc { |x| return [:ret, x] }, 4); :fell)
r('pcall proc return', :pcall) { pcall_ret($o) }
r('pcall orphan return', :pcall) { $o.pcall(ret_after($o), 4) }
r('pcall raise', :pcall) { begin; $o.pcall(proc { |x| raise "p#{x}" }, 4); rescue => e; bt(e, 3); end }
r('pcall caller_locations', :pcall) { $o.pcall(proc { |x| caller_locations(0, 2).map { |l| [l.label, l.lineno] } }, 1) }
# (after this row no Proc is plain for `call' in this process: pcall stays generic)
r('pcall singleton call', :pcall, :before) { pr = proc { |x| x }; def pr.call(x) = [:singleton, x]; $o.pcall(pr, 4) }
r('pcall redefines Proc#call', :pcall, false) do
  v = $o.pcall(proc { |x| class Proc; alias_method :__ym_call, :call; def call(*a) = [:patched, *a]; end; x }, 1)
  w = $o.pcall(proc { |x| x }, 2)
  class Proc; alias_method :call, :__ym_call; remove_method :__ym_call; end
  [v, w]
end

# ---------------------------------------------------------------- tracing, fibers, threads
r('TracePoint during', :each, :before) do
  ev = []
  tp = TracePoint.new(:b_call, :b_return, :call, :return, :line) { |t| ev << [t.event, t.lineno] if t.path == FILE }
  $o.each { |x| tp.enable if x == 20; tp.disable if x == 40 }
  ev
end
# (a TracePoint enabled before the call: the entry's guard sends it to the generic body, which traces)
r('TracePoint before', :y1, false) do
  ev = []
  tp = TracePoint.new(:b_call, :b_return, :call, :return) { |t| ev << [t.event, t.method_id] if t.path == FILE }
  tp.enable { $o.y1(1) { |x| x } }
  ev
end
r('set_trace_func', :y1, :before) do
  ev = []
  set_trace_func(proc { |e, f, l, id, *| ev << [e, id] if f == FILE })
  $o.y1(1) { |x| x }
  set_trace_func(nil)
  ev
end
r('Fiber.yield in block', :each) do
  f = Fiber.new { $o.each { |x| Fiber.yield x }; :done }
  [f.resume, f.resume, f.resume, f.resume, f.resume]
end
r('threads', :each) do
  ts = 4.times.map { |k| Thread.new { s = 0; 200.times { Ym.new.each { |x| s += x + k } }; s } }
  ts.map(&:value)
end
r('threads has_some', :has_some) do
  ts = 4.times.map { |k| Thread.new { n = 0; 200.times { n += 1 if Ym.new.has_some { |x| x == 10 * (k + 1) } }; n } }
  ts.map(&:value)
end
