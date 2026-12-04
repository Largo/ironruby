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
t('new: allocate overridden') { hot { MK.mid(1) }; DcmPoint.singleton_class.class_eval { def allocate = super.tap { |o| o.instance_variable_set(:@y, 50) } }; MK.mid(1) }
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
t('last row') { :done }
