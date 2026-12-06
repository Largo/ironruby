# Differential matrix for a named block that a method only passes on (IR_PASSED_BLOCKS: RubyOps.EnterLightMethodPassingBlock,
# HoldPassedBlock, EndPassedBlock; Proc.PassHeldFlag): `def each(&b) = @items.each(&b)'. The caller's literal stays reusable -
# made again for the caller's next call, and its scope parked - unless a call it was passed to may keep it. Each case runs a
# caller hot, so that its literal is reused when it may be, around the call that keeps the block, and then looks at what was
# kept: it must be the block of the call that kept it - its locals, its self, its identity. Run it under CRuby and under ./ir.sh
# with the switch on and off and with the tiers off, and diff:
#
#   ruby Util/passed-block-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/passed-block-matrix.rb > /tmp/on.txt
#   IR_PASSED_BLOCKS=0 ./ir.sh Util/passed-block-matrix.rb > /tmp/off.txt
#   IR_PARKED_SCOPES=0 ./ir.sh Util/passed-block-matrix.rb > /tmp/noparked.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/passed-block-matrix.rb > /tmp/notiers.txt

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

class Store
  def initialize; @items = [1, 2, 3]; @saved = []; end
  attr_reader :saved
  def each_yield; @items.each { |x| yield x }; end                  # a light frame that only yields
  def keep(&b); @saved << b; nil; end                                 # keeps it
  def given?; block_given?; end
  def ident(&b); b; end
end

class Pass
  def initialize(s); @s = s; end
  def each(&b) = @s.each_yield(&b)                                    # passes it to one that only yields
  def each_lib(&b) = [1, 2].each(&b)                                  # to a [BlockNotKept] library method
  def keep(&b) = @s.keep(&b)                                          # to one that keeps it
  def maybe_keep(k, &b); k ? @s.keep(&b) : @s.each_yield(&b); end     # to one or the other
  def given(&b) = @s.given?(&b)
  def ident(&b) = @s.ident(&b)
  def hash_default(&b) = Hash.new(&b)                                 # a library method that keeps it
  def define(name, &b) = self.class.send(:define_method, name, &b)
  def enum(&b) = Enumerator.new(&b)
  def chain(&b) = Pass.new(@s).each(&b)                               # through another method that only passes it on
  def chain_keep(&b) = Pass.new(@s).keep(&b)
end

class Caller
  def initialize(p); @p = p; @n = 0; end
  def sum; c = 0; @p.each { |x| c += x }; c; end
  def sum_lib; c = 0; @p.each_lib { |x| c += x }; c; end
  def keep(n); @p.keep { [n, self.class] }; end
  def maybe(n); c = 0; @p.maybe_keep(n % 1000 == 7) { |*x| c += 1; [n, c] }; c; end
  def given; @p.given { 1 }; end
  def ident(n); @p.ident { n }; end
  def hdef(n); @p.hash_default { |h, k| [n, k] }; end
  def enum(n); @p.enum { |y| y << n; y << n + 1 }; end
  def chain; c = 0; @p.chain { |x| c += x }; c; end
  def chain_keep(n); @p.chain_keep { n * 2 }; end
  def brk; @p.each { |x| break x * 100 if x == 2 }; end
end

t('passed to a light frame that only yields, hot') { s = Store.new; c = Caller.new(Pass.new(s)); r = 0; N.times { r += c.sum }; r }
t('passed to a [BlockNotKept] library method, hot') { c = Caller.new(Pass.new(Store.new)); r = 0; N.times { r += c.sum_lib }; r }
t('passed through two methods, hot') { c = Caller.new(Pass.new(Store.new)); r = 0; N.times { r += c.chain }; r }

t('kept by the receiver: every kept block is its own call\'s') {
  s = Store.new
  c = Caller.new(Pass.new(s))
  N.times { |n| c.keep(n) }
  s.saved.map(&:call).values_at(0, 1, 1500, -1) + [s.saved.map(&:object_id).uniq.size]
}
t('kept on some calls only') {
  s = Store.new
  c = Caller.new(Pass.new(s))
  N.times { |n| c.maybe(n) }
  s.saved.map { |b| b.call(:z) }
}
t('kept through a chain of passing methods') {
  s = Store.new
  c = Caller.new(Pass.new(s))
  N.times { |n| c.chain_keep(n) if n % 500 == 0; c.chain }
  s.saved.map(&:call)
}
t('a Hash default proc kept by Hash.new') {
  c = Caller.new(Pass.new(Store.new))
  hs = []
  N.times { |n| h = c.hdef(n); hs << h if n % 1000 == 1; c.sum }
  hs.map { |h| h[:k] }
}
t('define_method with a passed block') {
  pa = Pass.new(Store.new)
  c = Caller.new(pa)
  N.times { c.sum }
  pa.define(:dm1) { |a| a * 3 }
  N.times { c.sum }
  [pa.dm1(4), Pass.instance_method(:dm1).arity]
}
t('Enumerator.new with a passed block') {
  c = Caller.new(Pass.new(Store.new))
  es = []
  N.times { |n| es << c.enum(n) if n % 1000 == 2; c.sum }
  es.map(&:to_a)
}
t('the block is the same object in both methods') {
  pa = Pass.new(Store.new)
  bl = proc { 1 }
  [pa.ident(&bl).equal?(bl), Caller.new(pa).ident(5).call]
}
t('identity of a literal passed through, kept: distinct per call') {
  c = Caller.new(Pass.new(Store.new))
  ids = Array.new(5) { |n| c.ident(n) }
  [ids.map(&:call), ids.map(&:object_id).uniq.size, ids.map(&:lambda?).uniq]
}
t('block_given? in the receiver') { c = Caller.new(Pass.new(Store.new)); [c.given, Pass.new(Store.new).given] }
t('break from a passed block') { c = Caller.new(Pass.new(Store.new)); r = nil; N.times { r = c.brk }; r }
t('a Method passed as a block') {
  pa = Pass.new(Store.new)
  m = 10.method(:+)
  r = []
  pa.each(&m) rescue r << :err
  r << [1, 2].map(&m)
  r
}
t('a lambda passed through') {
  pa = Pass.new(Store.new)
  l = ->(x) { x * 2 }
  out = []
  pa.each { |x| out << x }
  [pa.ident(&l).lambda?, (pa.each(&l) rescue :argerr), out]
}
t('an exception while the block is held') {
  c = Caller.new(Pass.new(Store.new))
  errs = 0
  N.times { |n| begin; c.instance_variable_get(:@p).each { |x| raise 'x' if x == 3 && n % 500 == 0 }; rescue RuntimeError; errs += 1; end; c.sum }
  [errs, c.sum]
}
t('threads passing blocks through one method') {
  pa = Pass.new(Store.new)
  ths = Array.new(4) { |ti| Thread.new { c = Caller.new(pa); r = 0; 2000.times { r += c.sum }; [ti, r] } }
  ths.map(&:value)
}
t('threads: kept blocks while others pass') {
  s = Store.new
  pa = Pass.new(s)
  ths = Array.new(4) { |ti| Thread.new { c = Caller.new(pa); 1000.times { |n| c.keep(n * 4 + ti) if n % 250 == 0; c.sum } } }
  ths.each(&:join)
  s.saved.map { |b| b.call[0] }.sort
}

# A receiver that keeps the block and then hands it on to one that only yields (Richards' TaskControlBlock#initialize
# stores it and calls `super()', which passes it too): the keeping must win over the later receiver's confirmation.
class KBase
  def initialize; end
end
class KKeep < KBase
  attr_reader :fn
  def initialize(tag, &fn); super(); @tag = tag; @fn = fn; end
end
class KStore
  def initialize; @items = [1]; @saved = []; end
  attr_reader :saved
  def each_yield; @items.each { |x| yield x }; end
  def keep_then_yield(&b); @saved << b; each_yield(&b); end
end
class KPass
  def initialize(s); @s = s; end
  def make(tag, &b) = KKeep.new(tag, &b)
  def keep_yield(&b) = @s.keep_then_yield(&b)
end
class KCaller
  def initialize(kp); @kp = kp; end
  def make(n); data = n; @kp.make(:a) { |x| [data, x] }; end
  def keep_yield(n); c = 0; @kp.keep_yield { |x| c += x; [n, c] }; c; end
end
t('kept by a receiver that calls super with it') {
  kc = KCaller.new(KPass.new(KStore.new))
  ks = Array.new(N) { |n| kc.make(n) }
  ks.values_at(0, 1, 1500, -1).map { |k| k.fn.call(:x) }
}
t('kept by a receiver that passes it on to one that only yields') {
  s = KStore.new
  kc = KCaller.new(KPass.new(s))
  N.times { |n| kc.keep_yield(n) }
  s.saved.values_at(0, 1, 1500, -1).map { |b| b.call(5) }
}

# Passing methods with optional, rest and keyword parameters (JitStub.BlockParameterOnlyPassedByFrame; IR_PASSED_BLOCK_PARAMS=0
# takes them out): the same cases, and the defaults - which run before the block is passed on, may call methods, and may read
# the block: a default cannot name the block parameter, which is bound after it, but it can yield (`def m(x = yield, &b)'),
# which the frame does not take as only passing it.
class PassP
  def initialize(s); @s = s; @calls = 0; end
  attr_reader :calls
  def each(x = nil, &b) = @s.each_yield(&b)
  def each_rest(*r, &b) = @s.each_yield(&b)
  def each_kw(k: 1, &b) = @s.each_yield(&b)
  def keep(x = nil, &b) = @s.keep(&b)
  def keep_rest(*r, &b) = @s.keep(&b)
  def keep_kw(k: nil, **o, &b) = @s.keep(&b)
  def maybe_keep(k = false, &b); k ? @s.keep(&b) : @s.each_yield(&b); end
  def default_calls(x = (@calls += 1), &b) = @s.each_yield(&b)        # a default that calls methods
  def default_yields(x = (yield 10), &b) = [x, @s.each_yield(&b)]    # a default that yields: not "only passed"
  def unused(x = nil, &b) = x || :none                                # never used at all
  def given(x = nil, &b) = @s.given?(&b)
  def chain(x = 0, *r, k: 2, &b) = PassP.new(@s).each(x, &b)
  def chain_keep(x = 0, &b) = PassP.new(@s).keep(x, &b)
  def masgn(x = nil, &b); a, _c = b, @s.each_yield(&b); a; end      # read on the right of a parallel assignment, and returned
  def masgn_req(&b); a, _c = b, nil; a; end                          # the same with no other parameter
end

class CallerP
  def initialize(p); @p = p; end
  def sum; c = 0; @p.each { |x| c += x }; c; end
  def sum_rest; c = 0; @p.each_rest(1, 2) { |x| c += x }; c; end
  def sum_kw; c = 0; @p.each_kw(k: 3) { |x| c += x }; c; end
  def keep(n); @p.keep { [n, :opt] }; end
  def keep_rest(n); @p.keep_rest(n, n) { [n, :rest] }; end
  def keep_kw(n); @p.keep_kw(k: n, z: 1) { [n, :kw] }; end
  def maybe(n); c = 0; @p.maybe_keep(n % 1000 == 7) { |*x| c += 1; [n, c] }; c; end
  def calls; c = 0; @p.default_calls { |x| c += x }; c; end
  def yields(n); c = 0; r = @p.default_yields { |x| c += x; n + x }; [r, c]; end
  def unused(n); @p.unused { n }; end
  def given; @p.given { 1 }; end
  def chain; c = 0; @p.chain { |x| c += x }; c; end
  def chain_keep(n); @p.chain_keep { n * 3 }; end
  def masgn(n); @p.masgn { |*x| [n, :masgn] }; end
  def masgn_req(n); @p.masgn_req { [n, :masgn_req] }; end
  def brk; @p.each { |x| break x * 100 if x == 2 }; end
end

t('optional parameter: passed to a light frame that only yields, hot') { c = CallerP.new(PassP.new(Store.new)); r = 0; N.times { r += c.sum }; r }
t('rest parameter: passed on, hot') { c = CallerP.new(PassP.new(Store.new)); r = 0; N.times { r += c.sum_rest }; r }
t('keyword parameter: passed on, hot') { c = CallerP.new(PassP.new(Store.new)); r = 0; N.times { r += c.sum_kw }; r }
t('optional parameter: every kept block is its own call\'s') {
  s = Store.new
  c = CallerP.new(PassP.new(s))
  N.times { |n| c.keep(n) }
  s.saved.map(&:call).values_at(0, 1, 1500, -1) + [s.saved.map(&:object_id).uniq.size]
}
t('rest parameter: kept') {
  s = Store.new
  c = CallerP.new(PassP.new(s))
  N.times { |n| c.keep_rest(n) }
  s.saved.map(&:call).values_at(0, 2999) + [s.saved.map(&:object_id).uniq.size]
}
t('keyword and keyword rest parameters: kept') {
  s = Store.new
  c = CallerP.new(PassP.new(s))
  N.times { |n| c.keep_kw(n) }
  s.saved.map(&:call).values_at(0, 2999) + [s.saved.map(&:object_id).uniq.size]
}
t('optional parameter: kept on some calls only') {
  s = Store.new
  c = CallerP.new(PassP.new(s))
  N.times { |n| c.maybe(n) }
  s.saved.map { |b| b.call(:z) }
}
t('a default that calls a method, hot') { p = PassP.new(Store.new); c = CallerP.new(p); r = 0; N.times { r += c.calls }; [r, p.calls] }
t('a default that yields to the block') { c = CallerP.new(PassP.new(Store.new)); r = nil; N.times { |n| r = c.yields(n) }; r }
t('never used, hot') { c = CallerP.new(PassP.new(Store.new)); r = nil; N.times { |n| r = c.unused(n) }; r }
t('block_given? through it') { c = CallerP.new(PassP.new(Store.new)); [c.given, PassP.new(Store.new).given] }
t('through two methods with optional, rest and keyword parameters, hot') { c = CallerP.new(PassP.new(Store.new)); r = 0; N.times { r += c.chain }; r }
t('kept through such a chain') {
  s = Store.new
  c = CallerP.new(PassP.new(s))
  N.times { |n| c.chain_keep(n) if n % 500 == 0; c.chain }
  s.saved.map(&:call)
}
t('read on the right of a parallel assignment and returned') {
  c = CallerP.new(PassP.new(Store.new))
  ks = Array.new(N) { |n| c.masgn(n) }
  ms = Array.new(N) { |n| c.masgn_req(n) }
  [ks, ms].map { |a| a.map(&:call).values_at(0, 1, 1500, -1) + [a.map(&:object_id).uniq.size] }
}
t('break out of a block passed through an optional-parameter method') { c = CallerP.new(PassP.new(Store.new)); r = nil; N.times { r = c.brk }; r }
t('called without a block') { p = PassP.new(Store.new); [p.unused(nil), (p.each rescue $!.class), p.keep, Store.new.tap { |s| PassP.new(s).keep }.saved] }

# The block parameter tested for truth as well (IR_PASSED_BLOCK_TESTS=0 takes that out): the condition of an if, unless,
# elsif or `?:' reads it without keeping it; `!b' is a call (BasicObject#!) and is not taken.
class PassT
  def initialize(s); @s = s; end
  def each_unless(&b); return :none unless b; @s.each_yield(&b); end
  def each_if(&b) = (if b then @s.each_yield(&b) else :none end)
  def each_tern(x = nil, &b) = b ? @s.each_yield(&b) : :none
  def each_mod(&b) = (@s.each_yield(&b) if b)
  def each_elsif(k, &b) = (if k then :k elsif b then @s.each_yield(&b) else :none end)
  def keep_tern(&b) = b ? @s.keep(&b) : :none
  def keep_unless(k = nil, &b); return :none unless b; @s.keep(&b); end
  def bang(&b) = (!b ? :none : @s.keep(&b))
end

class Proc
  def !; $bang_procs << self; false; end   # a Proc#! that keeps its receiver: `!b' must stay a call
end
$bang_procs = []

class CallerT
  def initialize(p); @p = p; end
  def sum(m); c = 0; @p.send(m) { |x| c += x }; c; end
  def sum_elsif; c = 0; @p.each_elsif(false) { |x| c += x }; c; end
  def keep_tern(n); @p.keep_tern { [n, :tern] }; end
  def keep_unless(n); @p.keep_unless { [n, :unless] }; end
  def bang(n); @p.bang { [n, :bang] }; end
end

t('tested for truth (unless, if, ?:, modifier if), hot') {
  c = CallerT.new(PassT.new(Store.new))
  %i[each_unless each_if each_tern each_mod].map { |m| r = 0; N.times { r += c.sum(m) }; r } + [c.sum_elsif]
}
t('tested, then kept: every kept block is its own call\'s') {
  s = Store.new
  c = CallerT.new(PassT.new(s))
  N.times { |n| c.keep_tern(n); c.keep_unless(n) }
  s.saved.map(&:call).values_at(0, 1, 2, 3, 5000, -1) + [s.saved.map(&:object_id).uniq.size]
}
t('!b with a Proc#! that keeps the Proc') {
  s = Store.new
  c = CallerT.new(PassT.new(s))
  N.times { |n| c.bang(n) }
  [$bang_procs.size, $bang_procs.map(&:call).values_at(0, 1500, -1), $bang_procs.map(&:object_id).uniq.size, s.saved.size]
}
t('tested, called without a block') { p = PassT.new(Store.new); [p.each_unless, p.each_if, p.each_tern, p.each_mod, p.each_elsif(false), p.bang] }

# The block parameter called (IR_PASSED_BLOCK_CALLS=0 takes that out; RubyOps.CheckCalledBlock): `b.call(args)', `b.(args)' and
# `b.yield(args)' keep the caller's literal reusable while they are the built-in Proc#call; a Proc#call redefined to keep its
# receiver, a singleton call, a Proc subclass and a refinement must each leave every kept Proc its own call's.
class PassC
  def initialize(s); @s = s; end
  def call1(x, &b) = b.call(x)
  def paren(x, &b) = b.(x)
  def yld(x, &b) = b.yield(x, x)
  def tern(x, &b) = b ? b.call(x) : :none
  def both(x, &b) = [b.call(x), @s.each_yield(&b)]
  def kw(x, &b) = b.call(x, k: x)
  def splat(x, &b) = b.call(*[x, x + 1])
  def safe(x, &b) = b&.call(x)
  def idx(x, &b) = b[x]
end

class CallerC
  def initialize(p); @p = p; end
  def call1(n) = @p.call1(n) { |x| x + 1 }
  def paren(n) = @p.paren(n) { |x| x * 2 }
  def yld(n) = @p.yld(n) { |x, y| x + y }
  def tern(n) = @p.tern(n) { |x| -x }
  def both(n); c = 0; r = @p.both(n) { |x| c += x }; [r, c]; end
  def kw(n) = @p.kw(n) { |x, k:| x + k }
  def splat(n) = @p.splat(n) { |a, b| a * b }
  def safe(n) = @p.safe(n) { |x| x }
  def idx(n) = @p.idx(n) { |x| x }
  def brk(n) = @p.call1(n) { |x| break [:broke, x] if x.odd?; x }
  def nxt(n) = @p.call1(n) { |x| next :next if x.even?; x }
  def ret(n); @p.call1(n) { |x| return [:returned, x] if x % 3 == 0; x }; :fell; end
  def keep_binding(n, st) = @p.call1(n) { |x| st << binding if n % 500 == 0; x }
  def keep_proc(n, st) = @p.call1(n) { |x| st << proc { x + n } if n % 500 == 0; x }
end

t('called: call, (), yield, a test, with a pass too, keywords, a splat, hot') {
  c = CallerC.new(PassC.new(Store.new))
  %i[call1 paren yld tern kw splat safe idx].map { |m| r = nil; N.times { |i| r = c.send(m, i) }; r } + [c.both(4)]
}
t('called: break, next, return through b.call') {
  c = CallerC.new(PassC.new(Store.new))
  [:brk, :nxt, :ret].map { |m| (0...N).map { |i| c.send(m, i) }.values_at(0, 1, 2, 3, -1) }
}
t('called: a binding and a proc kept by the block') {
  c = CallerC.new(PassC.new(Store.new))
  sb = []; sp = []
  N.times { |i| c.keep_binding(i, sb); c.keep_proc(i, sp) }
  [sb.map { |b| b.local_variable_get(:n) }, sp.map(&:call), sb.map(&:object_id).uniq.size]
}
t('called without a block') { p = PassC.new(Store.new); [(p.call1(1) rescue $!.class), p.tern(1), p.safe(1), (p.idx(1) rescue $!.class)] }
t('called: a lambda passed with &') { p = PassC.new(Store.new); l = ->(x) { x * 3 }; [p.call1(2, &l), (p.yld(2, &l) rescue $!.class)] }
# a caller and a passer of their own, which no other row calls: the row needs a literal that has been made again
class PassR; def call1(x, &b) = b.call(x); end
class CallerR; def initialize(p) = (@p = p); def call1(n) = @p.call1(n) { |x| x + 1 }; end
t('called: Proc#call redefined to keep its receiver (last: it stays redefined until the end of the row)') {
  kept = []
  c = CallerR.new(PassR.new)
  N.times { |i| c.call1(i) }
  Proc.class_eval { alias_method :__pbm_call, :call; define_method(:call) { |*a, **k, &b| kept << self; __pbm_call(*a, **k, &b) } }
  r = (0...N).map { |i| c.call1(i) }
  Proc.class_eval { alias_method :call, :__pbm_call; remove_method :__pbm_call }
  [r.values_at(0, -1), kept.size, kept.map(&:object_id).uniq.size, kept.values_at(0, 1, -1).map { |b| b.(7) }]
}
# a module with a keeping #call extended into a Proc after its #call was checked (RubyOps.CheckCalledBlock caches per method version)
module KeepCallMod; def call(*a) = ($ext_kept << self; super); end
$ext_kept = []
class PassE; def twice(x, &b) = [b.call(x), (b.extend(KeepCallMod) if x == 7), b.call(x)]; end
class CallerE; def initialize(p) = (@p = p); def go(n) = @p.twice(n) { |x| x + 1 }; end
t('called: a module with a keeping #call extended into the Proc between two calls') {
  c = CallerE.new(PassE.new)
  r = (0...N).map { |i| c.go(i % 10) }
  kept = $ext_kept.dup; [r.values_at(0, 7, -1).map { |a| a.values_at(0, 2) }, [kept.size, kept.map(&:object_id).uniq.size, kept.map { |b| b.call(1) }.uniq]].flatten(1)
}
t('called: a Proc subclass that keeps its receiver') {
  kept = []
  kls = Class.new(Proc) { define_method(:call) { |*a| kept << self; super(*a) } }
  o = Object.new
  o.define_singleton_method(:to_proc) { kls.new { |x| x + 1 } }
  p = PassC.new(Store.new)
  r = (1..N).map { |i| p.call1(i, &o) }
  [r.values_at(0, -1), kept.size, kept.map(&:object_id).uniq.size]
}
t('called: a singleton call on the Proc that keeps it') {
  kept = []
  p = PassC.new(Store.new)
  c = CallerC.new(p)
  N.times { |i| c.call1(i) }
  pr = proc { |x| x + 10 }
  pr.define_singleton_method(:call) { |*a| kept << self; super(*a) }
  [p.call1(1, &pr), p.call1(2, &pr), kept.size, kept.uniq.size]
}
t('threads calling it') { 4.times.map { |t| Thread.new { c = CallerC.new(PassC.new(Store.new)); (1..2000).all? { |i| c.call1(i) == i + 1 && c.tern(i) == -i && c.paren(t) == 2 * t } } }.map(&:value) }
# last, and from a file of its own: a file that refines or uses a refinement is compiled with them in mind, and none of its
# literals is made again - the rows above need theirs to be
require_relative "passed-block-matrix-refined"
