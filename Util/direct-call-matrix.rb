# Differential matrix for calls a typed body makes on another receiver and for constructions anywhere in it
# (Src/Ruby/Runtime/Jit/JitCompiler.Calls.cs): `o.m(a)' with o a local or an instance variable, bound to the typed
# body of m on the class the profile saw o hold, behind a check of o's exact class; and `C.new(a)' in any statement
# of the body. Run under CRuby and under ./ir.sh in each mode, and diff - the outputs must be identical:
#
#   ruby Util/direct-call-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/direct-call-matrix.rb > /tmp/on.txt
#   ./ir.sh -X:NoJITCalls Util/direct-call-matrix.rb > /tmp/nocalls.txt
#   IR_JIT_RESUME_INTERP=0 ./ir.sh Util/direct-call-matrix.rb > /tmp/noresume.txt
#
# Each caller is made hot with the receivers it is to be compiled for, and then probed where the bound call has to give
# way: another receiver class, nil, a singleton method, method_missing, the callee redefined, removed, made private,
# prepended to or refined, an argument shape the binding does not take, a callee that raises or resumes in the
# interpreter, TracePoint, a frozen receiver; and constructions with initialize, allocate or new replaced. To see what
# was bound, and that the rows reach the typed callers:
#
#   IR_JIT_VERBOSE=1 ./ir.sh Util/direct-call-matrix.rb 2>&1 >/dev/null | grep -a -e 'direct call' -e 'specialized Dcm'
#   DCM_CHECK=1 ./ir.sh Util/direct-call-matrix.rb >/dev/null     # warns on stderr for a row whose caller is not typed
#   DCM_CHECK=1 IR_JIT_VERBOSE=1 ./ir.sh Util/direct-call-matrix.rb 2>&1 >/dev/null | grep -a direct-call-matrix:   # section 15: the site too
#
# Report values with inspect: lines are compared as text.
$stdout.sync = true
HOT = 300

def t(label)
  print label.ljust(56), ' => '
  begin
    v = yield
    puts v.inspect
  rescue Exception => e
    puts "#{e.class}: #{e.message.sub(/ for an instance of .*/, '').sub(/#<[A-Za-z]+:0x[0-9a-f]+[^>]*>/, '#<obj>')}"
  end
end

def hot
  r = nil
  HOT.times { r = yield }
  r
end

def bt(e, n) = e.backtrace.first(n).map { |l| l.sub(/^.*\//, '') }
def locs(n) = caller_locations(1, n).map { |l| "#{l.lineno}:#{l.label}" }

# DCM_CHECK=1 on IronRuby: whether the callers a row names are typed bodies when it runs (internal, by reflection)
if RUBY_ENGINE == 'ironruby' && ENV['DCM_CHECK'] == '1'
  DCM_I = System::Reflection::BindingFlags.NonPublic | System::Reflection::BindingFlags.Public | System::Reflection::BindingFlags.Instance
  dcm_type = ->(name, assembly = 'IronRuby') { System::Type.get_type("#{name}, #{assembly}") }
  DCM_STUB = dcm_type['IronRuby.Runtime.Jit.JitStub']
  DCM_METHOD_INFO = dcm_type['IronRuby.Runtime.Calls.RubyMethodInfo']
  DCM_INFO = dcm_type['IronRuby.Builtins.UnboundMethod', 'IronRuby.Libraries'].get_property('Info', DCM_I)
  DCM_BODY = DCM_METHOD_INFO.get_property('Body', DCM_I)
  DCM_DELEGATE = dcm_type['IronRuby.Runtime.Calls.RubyMethodBody'].get_field('_delegate', DCM_I)
  DCM_TARGET = System::Delegate.to_clr_type.get_property('Target')
  DCM_STATE = DCM_STUB.get_field('_state', DCM_I)
  def dcm_typed?(mod, name)
    info = DCM_INFO.get_value(mod.instance_method(name), nil)
    return false unless DCM_METHOD_INFO.is_instance_of_type(info)
    d = DCM_DELEGATE.get_value(DCM_BODY.get_value(info, nil))
    stub = d && DCM_TARGET.get_value(d, nil)
    DCM_STUB.is_instance_of_type(stub) && DCM_STATE.get_value(stub) == 1
  end
  dcm_typed?(Object, :inspect)
  def typed(label, *pairs)
    pairs.each_slice(2) { |m, n| warn "direct-call-matrix: #{label}: #{m}##{n} is not typed" unless dcm_typed?(m, n) }
  end
else
  def typed(*) = nil
end

# ---------------------------------------------------------------- 1. the receiver's class after warm-up

class DcmStep
  def initialize(k) = @k = k
  def step(x) = x + @k
end
class DcmOther
  def step(x) = x * 2
end
class DcmThird
  def step(x) = x - 1
end
class DcmSub < DcmStep; end
class DcmGhost
  def method_missing(name, *args) = name == :step ? [:mm, *args] : super
  def respond_to_missing?(name, priv = false) = name == :step || super
end
class DcmRtm
  def respond_to_missing?(name, priv = false) = true
end

class DcmDriver
  def run(o, n)
    s = 0
    i = 0
    while i < n
      s = o.step(s)
      i += 1
    end
    s
  end

  def stmt(o, x)
    o.step(x)
    x
  end
end

D = DcmDriver.new
S3 = DcmStep.new(3)
t('class: hot') { hot { D.run(S3, 10) } }
typed('class: hot', DcmDriver, :run)
t('class: second class') { D.run(DcmOther.new, 5) }
t('class: third class') { D.run(DcmThird.new, 5) }
t('class: back to the first') { D.run(S3, 10) }
t('class: subclass') { D.run(DcmSub.new(4), 3) }
t('class: nil') { D.run(nil, 3) }
t('class: singleton method on one instance') { o = DcmStep.new(3); def o.step(x) = x + 100; D.run(o, 2) }
t('class: the other instances still') { D.run(S3, 2) }
t('class: method_missing') { D.run(DcmGhost.new, 1) }
t('class: respond_to_missing only') { D.run(DcmRtm.new, 1) }
t('class: extend after warm-up') { o = DcmStep.new(1); o.extend(Module.new { def step(x) = x + 1000 }); D.run(o, 2) }
t('class: statement hot') { hot { D.stmt(S3, 1) } }
t('class: statement, nil') { D.stmt(nil, 1) }
t('class: hot again') { hot { D.run(S3, 10) } }

# ---------------------------------------------------------------- 2. the callee changed during and between calls

class DcmMut
  def bump(x) = x + 1
end
class DcmMutDriver
  def run(o, n)
    s = 0
    i = 0
    while i < n
      s = o.bump(s)
      i += 1
    end
    s
  end
end
MD = DcmMutDriver.new
M1 = DcmMut.new
t('change: hot') { hot { MD.run(M1, 10) } }
typed('change: hot', DcmMutDriver, :run)
t('change: redefined by the callee mid-loop') {
  DcmMut.class_eval { def bump(x); DcmMut.class_eval { def bump(x) = x + 10 }; x + 1; end }
  MD.run(M1, 4)
}
DcmMut.class_eval { def bump(x) = x + 1 }
t('change: hot again') { hot { MD.run(M1, 10) } }
t('change: redefined between calls') { DcmMut.class_eval { def bump(x) = x + 2 }; MD.run(M1, 5) }
DcmMut.class_eval { def bump(x) = x + 1 }
t('change: hot again 2') { hot { MD.run(M1, 10) } }
t('change: removed mid-loop') {
  DcmMut.class_eval { def bump(x); DcmMut.send(:remove_method, :bump); x + 1; end }
  MD.run(M1, 3)
}
DcmMut.class_eval { def bump(x) = x + 1 }
t('change: hot again 3') { hot { MD.run(M1, 10) } }
t('change: made private mid-loop') {
  DcmMut.class_eval { def bump(x); DcmMut.send(:private, :bump); x + 1; end }
  MD.run(M1, 3)
}
DcmMut.class_eval { public; def bump(x) = x + 1 }
t('change: hot again 4') { hot { MD.run(M1, 10) } }
t('change: prepended mid-loop') {
  DcmMut.class_eval { def bump(x); DcmMut.prepend(Module.new { def bump(x) = super + 100 }) unless $prepended; $prepended = true; x + 1; end }
  MD.run(M1, 3)
}
DcmMut.class_eval { def bump(x) = x + 1 }
t('change: after the prepend') { hot { MD.run(M1, 3) } }

module DcmRefine
  refine DcmMut do
    def bump(x) = x + 1000
  end
end
class DcmRefinedDriver
  using DcmRefine
  def run(o, n)
    s = 0
    i = 0
    while i < n
      s = o.bump(s)
      i += 1
    end
    s
  end
end
t('change: refined where the caller is') { hot { DcmRefinedDriver.new.run(M1, 3) } }
t('change: unrefined caller beside it') { MD.run(M1, 3) }

# ---------------------------------------------------------------- 3. visibility

class DcmVis
  def pub(x) = x + 1
  def call_prot(o, x) = o.prot(x)
  protected def prot(x) = x + 2
  private def priv(x) = x + 3
end
class DcmVisSub < DcmVis
  private :pub
end
class DcmVisDriver
  def pub(o, x)
    y = o.pub(x)
    y
  end
  def prot(o, x)
    y = o.prot(x)
    y
  end
  def priv(o, x)
    y = o.priv(x)
    y
  end
end
VD = DcmVisDriver.new
V1 = DcmVis.new
t('visibility: public hot') { hot { VD.pub(V1, 1) } }
typed('visibility: public hot', DcmVisDriver, :pub)
t('visibility: private in a subclass (private :pub)') { VD.pub(DcmVisSub.new, 1) }
t('visibility: protected from an unrelated class') { VD.prot(V1, 1) }
t('visibility: protected hot, raising') { hot { VD.prot(V1, 1) rescue $!.class } }
t('visibility: protected from its own class') { hot { V1.call_prot(V1, 1) } }
t('visibility: private from outside') { hot { VD.priv(V1, 1) rescue $!.class } }
t('visibility: public again') { VD.pub(V1, 5) }

# ---------------------------------------------------------------- 4. argument shapes

class DcmArgs
  def opt(a, b = 10) = a + b
  def rest(a, *r) = a + r.sum
  def kw(a, k: 1) = a + k
  def blk(a, &b) = b ? b.call(a) : a
  def two(a, b) = a * b
end
class DcmArgsDriver
  def opt1(o, x) = (y = o.opt(x); y)
  def opt2(o, x) = (y = o.opt(x, 1); y)
  def rest(o, x) = (y = o.rest(x, 1, 2); y)
  def kw(o, x) = (y = o.kw(x, k: 5); y)
  def blk(o, x, pr) = (y = o.blk(x, &pr); y)
  def splat(o, xs) = (y = o.two(*xs); y)
  def wrong_count(o, x) = (y = o.two(x); y)
end
AD = DcmArgsDriver.new
A1 = DcmArgs.new
PR = proc { |v| v * 3 }
t('args: optional omitted') { hot { AD.opt1(A1, 1) } }
t('args: optional given') { hot { AD.opt2(A1, 1) } }
t('args: rest') { hot { AD.rest(A1, 1) } }
t('args: keyword') { hot { AD.kw(A1, 1) } }
t('args: block pass') { hot { AD.blk(A1, 2, PR) } }
t('args: block pass nil') { hot { AD.blk(A1, 2, nil) } }
t('args: splat') { hot { AD.splat(A1, [3, 4]) } }
t('args: splat of one') { AD.splat(A1, [3]) }
t('args: wrong count') { hot { AD.wrong_count(A1, 3) rescue $!.message } }
t('args: a Float where an Integer was profiled') { AD.opt2(A1, 1.5) }
t('args: a String') { AD.opt2(A1, "a") }

# ---------------------------------------------------------------- 5. a callee that raises

class DcmRaiser
  def check(x)
    raise ArgumentError, "bad #{x}" if x > 5
    x * 2
  end
end
class DcmRaiseDriver
  def run(o, n)
    s = 0
    i = 0
    while i < n
      s += i
      v = o.check(i)
      s += v
      i += 1
    end
    s
  end
  def rescued(o, n)
    begin
      run(o, n)
    rescue ArgumentError => e
      [e.message, bt(e, 3)]
    end
  end
end
RD = DcmRaiseDriver.new
R1 = DcmRaiser.new
t('raise: hot') { hot { RD.run(R1, 5) } }
typed('raise: hot', DcmRaiseDriver, :run)
t('raise: from the callee, rescued outside') { RD.rescued(R1, 8) }
t('raise: not rescued') { RD.run(R1, 9) }
t('raise: backtrace') { begin; RD.run(R1, 9); rescue => e; bt(e, 4); end }
t('raise: hot again') { hot { RD.run(R1, 5) } }

# ---------------------------------------------------------------- 6. a callee that resumes in the interpreter

class DcmResumer
  attr_reader :n
  def initialize = @n = 0
  def take(x)
    @n += 1
    y = x + 1
    y * @n
  end
end
class DcmResumeDriver
  def run(o, a, n)
    s = 0
    i = 0
    while i < n
      v = o.take(a)
      s += v
      i += 1
    end
    s
  end
end
QD = DcmResumeDriver.new
t('resume: hot') { o = DcmResumer.new; hot { QD.run(o, 1, 3) }; o.n }
typed('resume: hot', DcmResumeDriver, :run, DcmResumer, :take)
t('resume: callee overflows on the first call') { o = DcmResumer.new; [QD.run(o, 2**62, 3), o.n] }
t('resume: callee overflows on the middle call') {
  o = DcmResumer.new; o.instance_variable_set(:@n, 2**62 - 2); [QD.run(o, 1, 3), o.n]
}
t('resume: a Float argument') { o = DcmResumer.new; [QD.run(o, 1.5, 3), o.n] }
t('resume: hot again') { o = DcmResumer.new; hot { QD.run(o, 1, 3) }; o.n }

# ---------------------------------------------------------------- 7. backtraces and caller_locations

class DcmProbe
  def initialize(x)
    raise "deep #{x}" if x < 0
    $locs = locs(6)
  end
end
class DcmB4
  def d(x) = DcmProbe.new(x)
end
class DcmB3
  def initialize = @n = DcmB4.new
  def c(x)
    v = @n.d(x)
    v
  end
end
class DcmB2
  def initialize = @n = DcmB3.new
  def b(x)
    v = @n.c(x)
    v
  end
  def b2(x)
    v = @n.c(x)
    w = @n.c(x - 1)
    [v, w].size
  end
end
class DcmB1
  def initialize = @n = DcmB2.new
  def a(x)
    v = @n.b(x)
    v
  end
end
B1 = DcmB1.new
B2 = DcmB2.new
t('backtrace: hot') { hot { B1.a(1) }; $locs }
typed('backtrace: hot', DcmB1, :a, DcmB2, :b, DcmB3, :c, DcmB4, :d)
t('backtrace: caller_locations through four') { B1.a(1); $locs }
t('backtrace: raise through four') { begin; B1.a(-1); rescue => e; bt(e, 7); end }
t('backtrace: two lines, hot') { hot { B2.b2(1) }; $locs }
t('backtrace: two lines, raise on the second') { begin; B2.b2(0); rescue => e; bt(e, 6); end }
t('backtrace: two lines, raise on the first') { begin; B2.b2(-1); rescue => e; bt(e, 6); end }

# ---------------------------------------------------------------- 8. recursion across two classes

class DcmPing
  attr_accessor :peer
  def ping(n)
    return 0 if n == 0
    v = @peer.pong(n - 1)
    v + 1
  end
end
class DcmPong
  attr_accessor :peer
  def pong(n)
    return 0 if n == 0
    v = @peer.ping(n - 1)
    v + 2
  end
end
PI = DcmPing.new; PO = DcmPong.new; PI.peer = PO; PO.peer = PI
t('recursion: hot') { hot { PI.ping(10) } }
typed('recursion: hot', DcmPing, :ping, DcmPong, :pong)
t('recursion: deep') { PI.ping(5000) }
t('recursion: unbounded') { PI.ping(10**9).class }
t('recursion: one side replaced') { PO.peer = DcmStep.new(1); r = PI.ping(4) rescue $!.class; PO.peer = PI; r }

# ---------------------------------------------------------------- 9. constructions anywhere

class DcmPoint
  attr_reader :x, :y
  def initialize(x, y) = (@x = x; @y = y)
  def sum = @x + @y
end
class DcmMaker
  def mid(a)
    p = DcmPoint.new(a, 1)
    q = p.sum
    q + 1
  end
  def stmt(a)
    DcmPoint.new(a, 2)
    a
  end
  def ivar(a)
    @last = DcmPoint.new(a, 3)
    @last.x
  end
  def receiver(a) = DcmPoint.new(a, 4).sum
  def argument(a) = keep(DcmPoint.new(a, 5))
  def keep(p) = p.y
  def two(a)
    p = DcmPoint.new(a, 1)
    q = DcmPoint.new(a, 2)
    p.x + q.y
  end
end
MK = DcmMaker.new
t('new: mid-body hot') { hot { MK.mid(1) } }
typed('new: mid-body hot', DcmMaker, :mid)
t('new: statement hot') { hot { MK.stmt(1) } }
t('new: into an ivar hot') { hot { MK.ivar(1) } }
t('new: as a receiver hot') { hot { MK.receiver(1) } }
t('new: as an argument hot') { hot { MK.argument(1) } }
t('new: two hot') { hot { MK.two(1) } }
typed('new: hot', DcmMaker, :stmt, DcmMaker, :two, DcmMaker, :argument)
t('new: initialize redefined') { DcmPoint.class_eval { def initialize(x, y) = (@x = x * 10; @y = y) }; [MK.mid(1), MK.two(1)] }
t('new: initialize raises') {
  DcmPoint.class_eval { def initialize(x, y) = raise(ArgumentError, "no #{x}") }
  begin; MK.mid(7); rescue => e; [e.message, bt(e, 4)]; end
}
DcmPoint.class_eval { def initialize(x, y) = (@x = x; @y = y) }
t('new: hot again') { hot { MK.mid(1) } }
t('new: initialize that redefines sum') {
  DcmPoint.class_eval { def initialize(x, y); @x = x; @y = y; DcmPoint.class_eval { def sum = 99 }; end }
  MK.mid(1)
}
DcmPoint.class_eval { def initialize(x, y) = (@x = x; @y = y); def sum = @x + @y }
t('new: hot again 2') { hot { MK.mid(1) } }
t('new: initialize that overflows') {
  DcmPoint.class_eval { def initialize(x, y); @n = (x * 2**62) * 4; @x = x; @y = y; end }
  MK.mid(3)
}
DcmPoint.class_eval { def initialize(x, y) = (@x = x; @y = y) }
# (initialize replaces @y, so the count of calls of the override says whether new called it)
t('new: allocate overridden') {
  hot { MK.mid(1) }
  $dcm_allocs = 0
  DcmPoint.singleton_class.class_eval { def allocate = ($dcm_allocs += 1; super.tap { |o| o.instance_variable_set(:@y, 50) }) }
  [MK.mid(1), $dcm_allocs]
}
DcmPoint.singleton_class.class_eval { remove_method :allocate }
t('new: new overridden on the class') { hot { MK.mid(1) }; DcmPoint.singleton_class.class_eval { def new(*a) = super(a[0] + 100, a[1]) }; MK.mid(1) }
DcmPoint.singleton_class.class_eval { remove_method :new }
t('new: after the overrides') { hot { MK.mid(1) } }

class DcmEarly
  def find(o, n)
    i = 0
    while i < n
      return DcmPoint.new(i, 0) if i == 3
      v = o.step(i)
      return o.step(v) if v > 100
      i += 1
    end
    nil
  end
end
EA = DcmEarly.new
t('new: returned mid-loop hot') { hot { EA.find(S3, 5).x } }
typed('new: returned mid-loop hot', DcmEarly, :find)
t('new: call returned mid-loop') { EA.find(DcmStep.new(200), 5) }
t('new: returned, initialize raises') {
  DcmPoint.class_eval { def initialize(x, y) = raise(ArgumentError, "no #{x}") }
  begin; EA.find(S3, 5); rescue => e; [e.message, bt(e, 3)]; end
}
DcmPoint.class_eval { def initialize(x, y) = (@x = x; @y = y) }
t('new: returned, hot again') { hot { EA.find(S3, 5).x } }

DCM_K = 10
class DcmTick
  def initialize(i)
    if $dcm_mode == :const && i == 2
      Object.send(:remove_const, :DCM_K); Object.const_set(:DCM_K, 1000)
    elsif $dcm_mode == :plus && i == 2
      Integer.class_eval { alias_method :dcm_plus2, :+; def +(y) = y == 1 ? dcm_plus2(100) : dcm_plus2(y) }
    end
  end
end
class DcmLoopNew
  def run(n)
    s = 0
    i = 0
    while i < n
      t = DcmTick.new(i)
      s += DCM_K
      i += 1
    end
    s
  end
end
LN = DcmLoopNew.new
t('new: in a loop with a folded constant, hot') { $dcm_mode = nil; hot { LN.run(5) } }
typed('new: in a loop with a folded constant, hot', DcmLoopNew, :run)
t('new: initialize reassigns the constant mid-loop') { $dcm_mode = :const; r = LN.run(5); $dcm_mode = nil; Object.send(:remove_const, :DCM_K); Object.const_set(:DCM_K, 10); r }
t('new: in a loop, hot again') { hot { LN.run(5) } }
t('new: initialize redefines Integer#+ mid-loop') {
  $dcm_mode = :plus; r = LN.run(5); $dcm_mode = nil
  Integer.class_eval { alias_method :+, :dcm_plus2 }
  r
}
t('new: in a loop, hot after') { hot { LN.run(5) } }

class DcmCounted
  attr_reader :x
  def initialize(x) = ($dcm_inits += 1; @x = x)
end
class DcmFactory
  def make(x) = DcmCounted.new(x)
end
class DcmHolder
  def initialize(f) = (@f = f; @last = nil)
  def pull(x)
    @last = @f.make(x)
    @last.x
  end
  def build(x)
    @made = DcmCounted.new(x)
    x
  end
end
$dcm_inits = 0
HF = DcmFactory.new
t('ivar = call: hot') { h = DcmHolder.new(HF); hot { h.pull(1) + h.build(2) } }
typed('ivar = call: hot', DcmHolder, :pull, DcmHolder, :build, DcmFactory, :make)
t('ivar = call: frozen self') {
  h = DcmHolder.new(HF); h.freeze; n = $dcm_inits
  r = begin; h.pull(1); rescue => e; [e.class, bt(e, 2)]; end
  [r, $dcm_inits - n]
}
t('ivar = construction: frozen self') {
  h = DcmHolder.new(HF); h.freeze; n = $dcm_inits
  r = begin; h.build(1); rescue => e; [e.class, bt(e, 2)]; end
  [r, $dcm_inits - n]
}
t('ivar = call: hot after') { h = DcmHolder.new(HF); hot { h.pull(1) + h.build(2) } }

DcmS = Struct.new(:a, :b)
class DcmStr < String; end
class DcmStructMaker
  def mk(a)
    s = DcmS.new(a, 2)
    s.a + s.b
  end
  def str(a)
    s = DcmStr.new("x" * a)
    s.size
  end
end
SM = DcmStructMaker.new
t('new: a Struct hot') { hot { SM.mk(1) } }
t('new: a class with a library allocator hot') { hot { SM.str(3) } }

# ---------------------------------------------------------------- 10. TracePoint

class DcmTraced
  def step(x) = x + 1
  def trace_on(x)
    $tp = TracePoint.new(:call, :return, :c_call) { |tp| $events << [tp.event, tp.method_id] if %i[step run trace_on].include?(tp.method_id) }
    $tp.enable
    x + 1
  end
end
class DcmTraceDriver
  def run(o, n)
    s = 0
    i = 0
    while i < n
      s = o.step(s)
      i += 1
    end
    s
  end
end
TD = DcmTraceDriver.new
TO = DcmTraced.new
t('trace: hot') { hot { TD.run(TO, 5) } }
typed('trace: hot', DcmTraceDriver, :run)
t('trace: enabled around the call') {
  $events = []
  tp = TracePoint.new(:call, :return) { |e| $events << [e.event, e.method_id] }
  tp.enable { TD.run(TO, 2) }
  $events
}
t('trace: enabled by the callee mid-loop') {
  $events = []
  o = DcmTraced.new
  def o.step(x) = x == 1 ? trace_on(x) : x + 1
  r = TD.run(o, 4)
  $tp.disable
  [r, $events]
}
t('trace: hot after') { hot { TD.run(TO, 5) } }

# ---------------------------------------------------------------- 11. frozen receivers

class DcmCounter
  attr_reader :n
  def initialize = @n = 0
  def inc(by) = (@n += by; @n)
end
class DcmFreezeDriver
  def run(o, n)
    s = nil
    i = 0
    while i < n
      s = o.inc(1)
      i += 1
    end
    s
  end
end
FD = DcmFreezeDriver.new
t('frozen: hot') { o = DcmCounter.new; hot { FD.run(o, 3) } }
typed('frozen: hot', DcmFreezeDriver, :run)
t('frozen: a frozen receiver') { o = DcmCounter.new; o.freeze; FD.run(o, 3) }
t('frozen: frozen mid-loop') {
  o = DcmCounter.new
  def o.inc(by) = (freeze if @n == 1; super)
  [(FD.run(o, 3) rescue $!.class), o.n]
}

# ---------------------------------------------------------------- 12. a call in the middle of an expression

class DcmExprDriver
  def add(o, x)
    y = o.step(x) + 1
    y
  end
  def both(o, x)
    y = o.step(x) + o.step(x + 1)
    y
  end
  def cond(o, x)
    if o.step(x) > 3
      :big
    else
      :small
    end
  end
end
ED = DcmExprDriver.new
t('expression: hot') { hot { [ED.add(S3, 1), ED.both(S3, 1), ED.cond(S3, 1)] } }
t('expression: second class') { [ED.add(DcmOther.new, 1), ED.both(DcmOther.new, 1), ED.cond(DcmOther.new, 1)] }
t('expression: redefines Integer#+ mid-expression') {
  o = DcmStep.new(1)
  def o.step(x)
    Integer.class_eval { alias_method :dcm_plus, :+; def +(y) = y == 1 ? 77 : dcm_plus(y) }
    x + 1
  end
  r = [ED.add(o, 1)]
  Integer.class_eval { alias_method :+, :dcm_plus }
  r
}
t('expression: hot after') { hot { [ED.add(S3, 1), ED.both(S3, 1)] } }

# ---------------------------------------------------------------- 13. threads

t('threads: two classes in four threads') {
  dcm_ths = 4.times.map { |dcm_k| Thread.new { dcm_o = dcm_k.even? ? DcmStep.new(dcm_k) : DcmOther.new; dcm_r = 0; 200.times { dcm_r = D.run(dcm_o, 3) }; dcm_r } }
  dcm_ths.map(&:value)
}
# ---------------------------------------------------------------- 14. a miss of the class check through the call's site
# Where the call ends a statement of a body that resumes, is the value of `x = ...' or `@x = ...' there, or is the
# body's value, a receiver of another class is called through the site the generic body would call it through, and
# the body goes on typed: no deopt, and the caller stays typed (DCM_CHECK). The same site calls a method with no typed
# body to bind. Each driver is made hot with DcmA1 and then probed. (The bound callees write an instance variable, so that
# they are called and not inlined: an inlined call checks its classes its own way.)

class DcmA1
  def initialize(k) = @k = k
  def m(x)
    @last = x
    x + @k
  end
end
class DcmA2
  def m(x)
    @last = x
    x * 3
  end
end
class DcmA3
  def m(x)
    @last = x
    x - 7
  end
end
class DcmA1Sub < DcmA1
  def m(x) = x + 1000
end
class DcmNoM; end
class DcmMissing
  def method_missing(name, *args) = name == :m ? [:mm, *args] : super
  def respond_to_missing?(name, priv = false) = name == :m || super
end
class DcmPriv
  private def m(x) = x
end
class DcmFloatM
  def m(x) = x + 0.5
end
class DcmStrM
  def m(x) = "s#{x}"
end
class DcmBigM
  def m(x) = x * 2**70
end
class DcmBlockM
  def m(x) = block_given? ? :block : [:no_block, x]
end
class DcmBindM
  def m(x)
    y = x
    binding.local_variables.sort
  end
end
class DcmEvalM
  alias_method :m, :instance_eval
  public :m
end
class DcmStrSize
  # (the store keeps it from being inlined: the eval rows' misses are to go through evs's site, not an inlined call's guard)
  def m(x) = (@x = x; x.size)
end
class DcmRaiseM
  def m(x) = raise(ArgumentError, "no #{x}")
end
class DcmLocM
  def m(x) = caller_locations(1, 2).map { |l| "#{l.lineno}:#{l.label}" }
end
class DcmLocA1
  def m(x) = caller_locations(1, 2).map { |l| "#{l.lineno}:#{l.label}" }
end
class DcmResumeM
  def initialize = @n = 0
  def m(x)
    @n += 1
    y = x * 2
    y
  end
end

class DcmSite
  def go(o, x)
    r = o.m(x)
    r
  end
  def drop(o, x)
    o.m(x)
    x
  end
  def ret(o, x) = o.m(x)
  def iv(o, x)
    @v = o.m(x)
    @v
  end
  def use(o, x)
    r = o.m(x)
    r * 2
  end
  def ev(o, x)
    y = 10
    r = o.m(x)
    [r, y]
  end
  # ev for String arguments: an entry typed for an Integer x would send the eval rows' Strings to the generic body
  def evs(o, x)
    y = 10
    r = o.m(x)
    [r, y]
  end
  def two(o, x)
    a = o.m(x)
    b = o.m(x)
    [a, b]
  end
  def two_l(o, x)
    a = o.m(x)
    b = o.m(x)
    [a, b]
  end
  def sk(o, x)
    r = o.m(x)
    r
  end
  def rot(o, x)
    r = o.m(x)
    r
  end
  def eff(o, c)
    r = o.m(c.next!)
    r
  end
  def inl(o, x)
    r = o.m(x)
    r + 1
  end
  def red(o, x, a1)
    r = o.m(x)
    # (the bound DcmA1#m again, on another receiver than o, a parameter so that the call is bound: after a miss that
    # redefines it, a caller that went on with its stale binding would answer the old sum here)
    s = a1.m(x)
    [r, s]
  end
end
class DcmCounter
  attr_reader :n
  def initialize = @n = 0
  def next! = (@n += 1)
end

SI = DcmSite.new
SA1 = DcmA1.new(1); SA2 = DcmA2.new; SA3 = DcmA3.new
t('site: hot') { hot { [SI.go(SA1, 1), SI.drop(SA1, 1), SI.ret(SA1, 1), SI.iv(SA1, 1), SI.use(SA1, 1), SI.ev(SA1, 1), SI.two(SA1, 1)] } }
typed('site: hot', DcmSite, :go, DcmSite, :drop, DcmSite, :ret, DcmSite, :iv, DcmSite, :use, DcmSite, :ev, DcmSite, :two)
t('site: second class in each use') { [SI.go(SA2, 2), SI.drop(SA2, 2), SI.ret(SA2, 2), SI.iv(SA2, 2), SI.use(SA2, 2), SI.ev(SA2, 2), SI.two(SA2, 2)] }
typed('site: second class', DcmSite, :go, DcmSite, :drop, DcmSite, :ret, DcmSite, :iv, DcmSite, :use, DcmSite, :two)
t('site: back to the first') { [SI.go(SA1, 3), SI.ret(SA1, 3), SI.use(SA1, 3)] }
t('site: skewed, hot') { hot { SI.sk(SA1, 1) } }
[[2, 'one in 2'], [20, 'one in 20'], [1000, 'one in 1000']].each do |k, name|
  t("site: skewed, #{name}") { s = 0; [600, 3 * k].max.times { |i| s += SI.sk(i % k == 0 ? SA2 : SA1, i) }; s }
  typed("site: skewed, #{name}", DcmSite, :sk)
end
t('site: two classes in rotation') { s = 0; 600.times { |i| s += SI.rot(i.even? ? SA1 : SA2, i) }; s }
t('site: three classes in rotation') { s = 0; 600.times { |i| s += SI.rot([SA1, SA2, SA3][i % 3], i) }; s }
typed('site: rotation', DcmSite, :rot)
t('site: nil') { SI.go(nil, 1) }
t('site: nil, backtrace') { begin; SI.go(nil, 1); rescue NoMethodError => e; [e.message, bt(e, 2)]; end }
t('site: singleton object') { o = DcmA1.new(1); def o.m(x) = x + 500; [SI.go(o, 1), SI.ret(o, 1), SI.use(o, 1)] }
t('site: subclass overriding m') { [SI.go(DcmA1Sub.new(1), 1), SI.drop(DcmA1Sub.new(1), 1), SI.ret(DcmA1Sub.new(1), 1)] }
t('site: a class without m') { SI.go(DcmNoM.new, 1) }
t('site: a class without m, backtrace') { begin; SI.go(DcmNoM.new, 1); rescue NoMethodError => e; [e.message.sub(/0x\h+/, ''), e.name, bt(e, 2)]; end }
t('site: a class without m, returned') { SI.ret(DcmNoM.new, 1) }
t('site: method_missing') { [SI.go(DcmMissing.new, 4), SI.ret(DcmMissing.new, 4), SI.iv(DcmMissing.new, 4)] }
t('site: private m') { SI.go(DcmPriv.new, 1) }
t('site: private m, returned') { SI.ret(DcmPriv.new, 1) }
# (method_missing's Array where go holds an Integer has go profiled again, with r an object: warm it again)
t('site: hot again after the misses') { hot { [SI.go(SA1, 1), SI.ret(SA1, 1)] } }
typed('site: after the misses', DcmSite, :go, DcmSite, :ret)
t('site: a Float where the body holds an Integer') { [SI.go(DcmFloatM.new, 1), SI.use(DcmFloatM.new, 1), SI.ret(DcmFloatM.new, 1), SI.drop(DcmFloatM.new, 1)] }
t('site: a String where the body holds an Integer') { [SI.go(DcmStrM.new, 1), SI.use(DcmStrM.new, 1), SI.ret(DcmStrM.new, 1), SI.iv(DcmStrM.new, 1)] }
t('site: a Bignum where the body holds an Integer') { [SI.go(DcmBigM.new, 1), SI.use(DcmBigM.new, 1), SI.ret(DcmBigM.new, 1)] }
t('site: the value used by the next statement, hot after') { hot { [SI.use(SA1, 1), SI.use(SA2, 1)] } }
typed('site: value used', DcmSite, :use)
t('site: a callee that takes a block') { [SI.go(DcmBlockM.new, 1), SI.ret(DcmBlockM.new, 1)] }
t('site: binding in the callee is its own') { [SI.go(DcmBindM.new, 1), SI.ev(DcmBindM.new, 1)] }
SSZ = DcmStrSize.new
t('site: the eval caller, hot with Strings') { hot { SI.evs(SSZ, 'abc') } }
typed('site: the eval caller', DcmSite, :evs)
t('site: the eval caller, a String control') { SI.evs(SSZ, 'abcde') }
# Each eval probe has a caller of its own, a copy of evs warmed alike: the first miss that asks for the scope has its
# caller profiled again (ScopeRequired), so a second probe of the same caller would meet the generic body.
$dcm_ev_k = 0
def dcm_ev_row(label, code)
  name = :"evs#{$dcm_ev_k += 1}"
  DcmSite.class_eval("def #{name}(o, x)\n y = 10\n r = o.m(x)\n [r, y]\nend", __FILE__, __LINE__)
  hot { SI.send(name, SSZ, 'abc') }
  typed(label, DcmSite, name)
  t(label) { SI.send(name, DcmEvalM.new, code) rescue $!.class }
end
dcm_ev_row('site: instance_eval writes the caller', 'y = 42; y + 1')
dcm_ev_row('site: instance_eval reads the caller', 'x.size')
dcm_ev_row('site: instance_eval returns from the caller', 'return :out')
t('site: hot after eval') { hot { [SI.ev(SA1, 1), SI.evs(SSZ, 'a')] } }
t('site: a callee that raises') { begin; SI.go(DcmRaiseM.new, 7); rescue ArgumentError => e; [e.message, bt(e, 3)]; end }
t('site: a callee that raises, dropped') { begin; SI.drop(DcmRaiseM.new, 7); rescue ArgumentError => e; [e.message, bt(e, 3)]; end }
t('site: a callee that resumes, hot') { o = DcmResumeM.new; hot { SI.go(o, 2) }; [SI.go(o, 2.5), SI.go(o, 2), o.instance_variable_get(:@n)] }
LA1 = DcmLocA1.new
t('site: caller_locations on two lines, hot') { hot { SI.two_l(LA1, 1) } }
typed('site: caller_locations', DcmSite, :two_l)
t('site: caller_locations on two lines, a miss') { [SI.two_l(DcmLocM.new, 1), SI.two_l(LA1, 1)] }
t('site: backtraces on two lines, miss') {
  o = DcmA2.new
  def o.m(x) = (x == 1 ? raise('first') : x)
  r = []
  begin; SI.two(o, 1); rescue => e; r << bt(e, 3); end
  second = DcmA2.new
  def second.m(x) = ((@n = (@n || 0) + 1) == 2 ? raise('second') : x)
  begin; SI.two(second, 1); rescue => e; r << bt(e, 3); end
  r
}

# argument effects, once on a hit and once on a miss
CN = DcmCounter.new
t('site: argument effects hot') { hot { SI.eff(SA1, CN) }; CN.n }
t('site: argument effects on a miss') { [SI.eff(SA2, CN), (SI.eff(DcmNoM.new, CN) rescue $!.class), SI.eff(SA1, CN), CN.n] }

# the stale-caller rule: a miss whose callee changes what the caller was compiled under
class DcmRedefA1M
  def m(x)
    DcmA1.class_eval { def m(x) = x + 9000 }
    x
  end
end
t('site: redefining the bound callee, hot') { hot { SI.red(SA1, 1, SA1) } }
typed('site: redefining the bound callee', DcmSite, :red)
t('site: a miss redefines the bound callee') { [SI.red(DcmRedefA1M.new, 1, SA1), SI.red(SA1, 1, SA1), SI.red(SA2, 1, SA1)] }
t('site: restored') { DcmA1.class_eval { def m(x) = x + @k }; hot { SI.red(SA1, 1, SA1) } }
class DcmPlusM
  def m(x)
    Integer.class_eval { alias_method :dcm_site_plus, :+; def +(y) = y == 1 ? 4242 : dcm_site_plus(y) }
    x
  end
end
t('site: inlined Integer#+, hot') { hot { SI.inl(SA1, 1) } }
t('site: a miss redefines Integer#+') {
  r = []
  begin
    r << SI.inl(DcmPlusM.new, 1)
    r << SI.inl(SA1, 1)
  ensure
    # (restored even if a probe raises: the rows after this one run with the real Integer#+)
    Integer.class_eval { alias_method :+, :dcm_site_plus } if Integer.method_defined?(:dcm_site_plus)
  end
  r << SI.inl(SA1, 1)
}

# protected: from a caller of the method's class and from one of another
class DcmProtBase
  def go(o, x)
    r = o.m(x)
    r
  end
  protected def m(x) = x + 5
end
class DcmProtPub < DcmProtBase
  def m(x) = x + 1
end
class DcmProtInherit < DcmProtBase; end
class DcmProtOwn < DcmProtBase
  protected def m(x) = x + 2
end
PB = DcmProtBase.new; PP = DcmProtPub.new
t('site: protected hot') { hot { PB.go(PP, 1) } }
typed('site: protected hot', DcmProtBase, :go)
t('site: protected, a related caller') { [PB.go(DcmProtInherit.new, 1), PB.go(PP, 1)] }
t('site: protected, its own class, unrelated caller') { PB.go(DcmProtOwn.new, 1) }
t('site: protected, from an unrelated caller') { SI.go(DcmProtInherit.new, 1) }
t('site: protected, from the class itself') { DcmProtOwn.new.go(DcmProtOwn.new, 1) }

# TracePoint: while :call or :return is on, the typed entry gives way to the generic body, so both calls (the profiled
# class and another) run generically - a control of the entry guard, not of the typed call's hit and miss
t('site: TracePoint :call and :return') {
  ev = []
  tp = TracePoint.new(:call, :return) { |x| ev << [x.event, x.method_id, x.defined_class] if [:m, :go].include?(x.method_id) }
  tp.enable { SI.go(SA1, 1); SI.go(SA2, 1) }
  ev
}
t('site: hot after tracing') { hot { SI.go(SA1, 1) } }

# a method with no typed body: the caller is typed all the same
class DcmUntyped
  def m(x) = [x].map { |v| v + 1 }.first
end
class DcmUntypedDriver
  def go(o, x)
    r = o.m(x)
    r
  end
end
UD = DcmUntypedDriver.new
t('site: no typed body, hot') { o = DcmUntyped.new; hot { UD.go(o, 1) } }
typed('site: no typed body', DcmUntypedDriver, :go)
t('site: no typed body, another class') { UD.go(SA2, 1) }

# a receiver the profile has no sample of (a local assigned from a call): the site alone
class DcmFinder
  def initialize(o) = @o = o
  def find(k) = @o
  def go(k, x)
    t = find(k)
    r = t.m(x)
    r
  end
  def ret(k, x)
    t = find(k)
    t.m(x)
  end
  def set(o) = @o = o
end
UF = DcmFinder.new(SA1)
t('site: unknown receiver, hot') { hot { [UF.go(0, 1), UF.ret(0, 1)] } }
typed('site: unknown receiver', DcmFinder, :go, DcmFinder, :ret)
t('site: unknown receiver, other classes') {
  [SA2, DcmA1Sub.new(1), DcmMissing.new, DcmFloatM.new, DcmStrM.new].map { |o| UF.set(o); [UF.go(0, 2), UF.ret(0, 2)] }
}
t('site: unknown receiver, no m') { UF.set(DcmNoM.new); [(UF.go(0, 1) rescue $!.class), (UF.ret(0, 1) rescue $!.message.sub(/ for an instance.*/, ''))] }
t('site: unknown receiver, private m') { UF.set(DcmPriv.new); (UF.go(0, 1) rescue $!.message.sub(/ for an instance.*/, '')) }
t('site: unknown receiver, nil') { UF.set(nil); (UF.go(0, 1) rescue $!.message) }
t('site: unknown receiver, eval') { UF.set(DcmEvalM.new); UF.go(0, 'k + 5') rescue $!.class }
t('site: unknown receiver, back') { UF.set(SA1); hot { UF.go(0, 1) } }
typed('site: unknown receiver after', DcmFinder, :go)

t('site: threads, two classes in four threads') {
  ths = 4.times.map { |k| Thread.new { o = k.even? ? DcmA1.new(k) : DcmA2.new; r = 0; 300.times { |i| r += SI.rot(o, i) }; r } }
  ths.map(&:value)
}

# ---------------------------------------------------------------- 15. a miss through the site whose callee reads the caller's scope
# A miss whose callee asks for the caller's scope (eval, instance_eval, binding, local_variables, block_given?,
# __method__, also through an alias or send) or returns a value the caller's local cannot hold, in each place the site
# may be: a statement, `x = call', `@x = call', the body's value, a while loop, and the blocks of times/each/upto run
# inline, at their first, middle and last iteration (the screen takes no Range#each block and no block inside another).
# What the callee does: reads the locals (block locals and a parameter reassigned before it too), writes them, defines
# one, keeps a Binding or a Proc that is used after the statement and after the method has returned,
# return/break/next/throw/raise, the eval's file label. Each row defines its own caller, so that each is profiled and
# compiled afresh. With DCM_CHECK=1 a row warns if its caller is not typed when the miss runs, and with IR_JIT_VERBOSE=1
# too, if the miss did not go through the site.
class DcmSc; def m(a); i = 0; while i < 2; i += 1; end; i + 1; end; end
class DcmScIE; alias m instance_eval; end
class DcmScEv; alias m eval; public :m; end
class DcmScSend; alias m send; public :m; end
class DcmScVal; def initialize(v) = @v = v; def m(a) = @v; end
class DcmScP; end
SC_C = DcmSc.new
SC_P = DcmScP.new
SC_POS = {
  stmt:   "x = 10\n o.m(a)\n x += 1\n [x, a]",
  local:  "x = 10\n os = 7\n w = x + 5\n y = o.m(a)\n z = x + 1\n [x, y, z, w, os]",
  ivar:   "x = 10\n @v = o.m(a)\n x += 1\n [x, @v]",
  value:  "x = 10\n x += 1\n o.m(a)",
  while:  "x = 10\n i = 0\n t = 0\n while i < 3\n r = os[i]\n y = r.m(a)\n t += y\n i += 1\n end\n [x, t, i]",
  times:  "x = 10\n t = 0\n 3.times do |j|\n r = os[j]\n y = r.m(a)\n t += y\n end\n [x, t]",
  each:   "x = 10\n t = 0\n os.each do |r|\n y = r.m(a)\n t += y\n end\n [x, t]",
  upto:   "x = 10\n t = 0\n 0.upto(2) do |j|\n r = os[j]\n r.m(a)\n t += j\n end\n [x, t]",
  times_ivar: "x = 10\n t = 0\n 3.times do |j|\n r = os[j]\n @v = r.m(a)\n t += 1\n end\n [x, t, @v]",
}
SC_LOOPS = [:while, :times, :each, :upto, :times_ivar]
SC_CODES = ["x", "[x, a]", "os", "j", "r", "x = 99; 1", "t = 50; 1", "zz = 5; [zz, local_variables.include?(:zz)]",
  "$sc_n += 1; 1", "$b = binding; 1", "$b = binding; $b.local_variable_set(:x, 55); 1", "$p = proc { x }; x = 31; 1",
  "return 7", "break 8", "next 9", "throw :sc, 4", "raise 'boom'", "1.5", "2**70", "nil", "'s'", "w = 99; 1.5",
  "__FILE__.sub(/^.*:/, '')"]
$sc_n = 0
$sc_k = 0
def sc_show(v)
  case v
  when Binding then [:binding, v.local_variable_defined?(:x) ? v.local_variable_get(:x) : :nox]
  when Proc then [:proc, (v.call rescue $!.class)]
  when Array then v.map { |e| sc_show(e) }
  when Integer, Float, String, Symbol, nil, true, false then v
  else v.class
  end
end
SC_RC = (RUBY_ENGINE == 'ironruby' && ENV['DCM_CHECK'] == '1' && ENV['IR_JIT_VERBOSE'] == '1') &&
  System::Type.get_type('IronRuby.Runtime.Jit.JitSelfCallSite, IronRuby').get_field('ReceiverCalls', DCM_I | System::Reflection::BindingFlags.Static)
def sc_row(label, pos, o, code, at = 1)
  name = :"p#{$sc_k += 1}"
  DcmScP.class_eval("def #{name}(o, a, os)\n#{SC_POS[pos]}\nend", __FILE__, __LINE__)
  warm = [SC_C, SC_C, SC_C]
  k = 0
  hot { k += 1; SC_P.send(name, SC_C, k.odd? ? 3 : "s", warm) }
  typed(label, DcmScP, name)
  os = warm.dup
  os[at] = o
  $b = $p = nil
  n0 = $sc_n
  rc = SC_RC && SC_RC.get_value(nil)
  t(label) do
    [sc_show(catch(:sc) { SC_P.send(name, o, code, os) }), $sc_n - n0, sc_show($b), sc_show($p)]
  rescue SyntaxError
    :SyntaxError
  rescue NameError => e
    [e.class, e.name]
  end
  warn "direct-call-matrix: #{label}: the miss did not go through the site" if SC_RC && SC_RC.get_value(nil) == rc
end
SC_IE = DcmScIE.new
SC_POS.each_key do |pos|
  ats = SC_LOOPS.include?(pos) ? [0, 1, 2] : [1]
  ats.each do |at|
    SC_CODES.each { |code| sc_row("scope: instance_eval #{pos}@#{at} #{code}", pos, SC_IE, code, at) }
  end
end
SC_EV = DcmScEv.new
SC_POS.each_key do |pos|
  ["x", "j", "x = 99; 1", "$b = binding; 1", "return 7", "1.5"].each { |code| sc_row("scope: eval #{pos} #{code}", pos, SC_EV, code) }
end
SC_SEND = DcmScSend.new
SC_POS.each_key do |pos|
  [:binding, :local_variables, :block_given?, :__method__].each { |sym| sc_row("scope: send #{pos} #{sym}", pos, SC_SEND, sym) }
end
SC_POS.each_key do |pos|
  ats = SC_LOOPS.include?(pos) ? [0, 1, 2] : [1]
  ats.each do |at|
    [1.5, 2**70, nil, 's', 7].each { |v| sc_row("scope: no reader #{pos}@#{at} #{v.inspect}", pos, DcmScVal.new(v), "x", at) }
  end
end
# the reviewer's reproducers
class DcmScR1; def m(a); i = 0; s = 0; while i < 2; s += 1; i += 1; end; s + a; end; end
class DcmScR1V; def m(a) = a == 0 ? 1.5 : a; end
class DcmScR1D
  def it1(o, n)
    t = 0
    n.times do |j|
      x = o.m(j)
      t += x
    end
    t
  end
end
t('scope: block local x = o.m(j) gets a Float') { d = DcmScR1D.new; c = DcmScR1.new; hot { d.it1(c, 3) }; typed('scope: r1', DcmScR1D, :it1); d.it1(DcmScR1V.new, 4) }
class DcmScR2
  def run(o, a)
    x = 10
    o.m(a)
    x += 1
    x
  end
  def run2(o, a)
    w = 15
    y = o.m(a)
    [w, y]
  end
  def it(o, code, n)
    t = 0
    n.times do |j|
      o.m(code)
      t += 1
    end
    t
  end
end
SC_R2 = DcmScR2.new
SC_R2C = Class.new { def m(a); i = 0; while i < 2; a.hash; i += 1; end; a; end }.new
SC_R2N = Class.new { def m(a); i = 0; s = 0; while i < 2; s += 1; i += 1; end; s; end }.new
t('scope: binding kept, then x += 1') { k = 0; hot { SC_R2.run(SC_R2C, (k += 1).odd? ? 3 : "s") }; typed('scope: r2', DcmScR2, :run); SC_R2.run(SC_IE, "$b = binding"); $b.local_variable_get(:x) }
t('scope: eval writes w and returns a Float') { k = 0; hot { SC_R2.run2(SC_R2N, (k += 1).odd? ? 3 : "s") }; typed('scope: r3', DcmScR2, :run2); SC_R2.run2(SC_IE, "w = 99; 1.5") }
t('scope: eval reads a block local') { k = 0; hot { SC_R2.it(SC_R2C, (k += 1).odd? ? 3 : "s", 2) }; typed('scope: r4', DcmScR2, :it); SC_R2.it(SC_IE, "$sc_j = j", 2); $sc_j }

t('last row') { :done }
