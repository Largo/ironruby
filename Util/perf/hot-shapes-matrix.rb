# Differential matrix for the fast paths of calls and blocks: methods that run without a
# scope until a call needs one, the dispatcher chain of a polymorphic site, the JIT's
# `s == "lit"`, final `C.new` and final element store, and the reused Proc of a block
# literal that is only yielded to. Each shape runs hot (20,000 iterations, past the JIT
# thresholds) while what must invalidate it happens in the middle: a method redefined, a
# singleton method added to the cached receiver, String#== replaced and restored,
# `initialize` redefined, a new subclass method, a frozen Array, a block kept as a proc.
#
#   ruby Util/perf/hot-shapes-matrix.rb > cruby.txt
#   IR_CONFIG=Release ./ir.sh Util/perf/hot-shapes-matrix.rb > ir.txt
#   IR_CONFIG=Release ./ir.sh -X:NoJIT -X:NoOSR Util/perf/hot-shapes-matrix.rb > ir-nojit.txt
#
# All three outputs must be identical. Add a shape here with every new shortcut.
class A
  attr_accessor :v
  def initialize(v = 1); @v = v; @arr = [1, 2, 3]; @h = {}; end
  def getter; v; end
  def cmp(o); @v < o; end
  def y1; yield @v.abs; end                 # light method with a call that yields
  def y2; yield v; end
  def keep; @blk = y3 { |x| x + 1 }; end
  def y3; yield 1; end
  def bg; block_given? ? yield : :none; end
  def b; binding; end
  def lv(a); local_variables; end
  def prot(o); o.p1; end
  def priv(o); o.p2 rescue :nomethod; end
  def mm(o); o.nosuch(1); end
  def last_new; A.new(7); end
  def seq(s); s == "abc"; end
  def aset(o, x); o.v = x; @h[:k] = "s#{x}"; o.v; end   # attribute and element assignments, interpolation
  def interp(o); "<#{o}|#{@v}>"; end
  def kase(x); case x when Integer then :int when "a", :b then "ab" else [x, :other] end; end
  def loop1(n); i = 0; t = 0; while i < n; t += getter == :c ? 1 : i; i += 1; end; t; end
  def loop2(n); i = 0; while i < n; i += 1; local_variables.size if i == 2; end; [i, binding.local_variable_get(:i)]; end
  def loop3(n); i = 0; t = 0; until i >= n; t += K; i += 1; end; t; end
  def store(i); @arr[i] = i; end
  def hstore(k); @h[k] = k; end
  def rec(n); n == 0 ? 0 : 1 + rec(n - 1); end
  def bt; raise "x"; end
  def call_bt; bt; end
  def cl; caller(0, 2).map { |l| l[/`.*|'.*/] }; end
  def call_cl; cl; end
  protected def p1; :prot; end
  private def p2; :priv; end
  def method_missing(n, *a); n == :nosuch ? [:mm, a] : super; end
  def respond_to_missing?(*) = true
end
K = 1
class Wrap; def initialize(x); @x = x; end; def to_s; "w#{@x}"; end; end
class B < A; def getter; :b; end; end
class C < A; def getter; :c; end; end
out = []
a = A.new(3); objs = [A.new, B.new, C.new, A.new(5)]
procs = []
20_000.times do |i|
  o = objs[i % 4]
  r = [a.getter, o.getter, a.cmp(i % 7), a.y1 { |x| x * 2 }, a.y2 { |x| procs << proc { x } if i % 5000 == 0; x },
       a.bg, a.bg { 1 }, a.prot(o), a.priv(o), a.mm(o), a.last_new.v, a.seq("abc"), a.seq(:abc), a.seq("abd"),
       a.store(i % 5), a.hstore(i % 3), a.lv(1), a.b.local_variables, a.b.receiver.equal?(a),
       a.aset(o, i % 9), a.interp(Wrap.new(i % 4)), a.kase(i % 3 == 0 ? i : (i % 3 == 1 ? "a" : 1.5)), a.loop1(3), a.loop2(4),
       (i % 2000 == 0 ? a.loop3(5000) : 0)]
  # rows at the multiples of 2000 too, where loop3 runs: after K is replaced its result has to change
  out << r if i % 3333 == 0 || i % 2000 == 0
  case i
  when 5000 then class A; def getter; :redefined; end; end
  when 7000 then def a.getter; :singleton; end
  when 9000 then class String; alias old_eq ==; def ==(o); o.is_a?(String) && old_eq(o) ? :yes : false; end; end
  when 11000 then class String; alias == old_eq; end
  when 12000 then class A; def initialize(v = 1); @v = v * 2; @arr = []; @h = {}; end; end
  when 13000 then B.class_eval { def cmp(o); :bcmp; end }; objs << B.new
  when 15000 then a.instance_variable_get(:@arr).freeze
  when 16000 then Wrap.class_eval { def to_s; "W#{@x}"; end }; Integer.class_eval { alias old_eqq ===; def ===(o); o == 1.5 || old_eqq(o); end }
  when 17000 then Object.send(:remove_const, :K); Object.const_set(:K, 2); A.class_eval { def getter; :c; end }
  when 18000 then Integer.class_eval { alias === old_eqq }
  end
rescue => e
  out << [i, e.class, e.message]
  a.instance_variable_set(:@arr, [1, 2, 3]) if FrozenError === e
end
out.each { |r| p r }
p procs.map(&:call)
p a.keep, a.rec(500)
begin; a.call_bt; rescue => e; p e.backtrace.first(3).map { |l| l[/[`'].*/] }; end
p a.call_cl
t = (1..4).map { |k| Thread.new { s = 0; 20_000.times { |i| s += a.y3 { |x| x + k } }; s } }.map(&:value)
p t
def deep(n); deep(n + 1); end
begin; deep(0); rescue SystemStackError => e; p e.class; end
e = [1, 2, 3].each
p a.y3 { |x| e.next + x }, a.y3 { |x| Fiber.new { Fiber.yield x; 9 }.resume }

# Blocks whose body makes calls, or reads the enclosing scope's locals, run without a scope until a call
# needs one, and a literal given to an iterator that only yields (Array#each, Integer#times, Range#each,
# map, select, Hash#each) reuses its Proc and BlockParam within a frame: a method called from the block
# starts to read the caller's binding, protected and missing methods, a binding or proc taken in the
# block on one call of the iterator and used after later calls, yield, break and return in such a block.
class D
  def initialize; @k = 2; end
  def q(e); e + @k; end
  protected def pr(e); e; end
  def vec(i); r = 0; (0..2).each { |j| r += yield j }; return r if i.odd?; [1, 2].each { |e| return -e if yield(e) == :no }; r; end
  def run(n, other)
    s = 0; kept = []; seen = -> { s }
    i = 0
    while i < n
      [1, 2].each { |e| r = q(e); s += r.is_a?(Binding) ? r.local_variable_get(:e) * 100 : r }
      3.times { |e| s += other.pr(e) + @k }
      (0..1).each { |e| kept << binding if i % 4000 == 7 && e == 1 }
      s += [3, 4].map { |e| e * seen.call % 7 }.sum
      {a: 1}.each { |k, v| s += v if k == :a }
      s += vec(i) { |x| kept << binding if i % 4000 == 11 && x == 2; break 100 if i % 3000 == 5 && x == 1; x }
      [5].select { |e| kept << proc { e + i } if i % 5000 == 3; e.odd? }
      case i
      when 6000 then D.class_eval { define_method(:q) { |e| binding } }
      when 9000 then D.class_eval { def q(e); nosuch(e); end; def method_missing(n, *a) = n == :nosuch ? a[0] * 3 : super }
      when 12000 then D.class_eval { def q(e); e - 1; end }
      end
      i += 1
    end
    [s, kept.map { |b| b.is_a?(Binding) ? [b.local_variable_get(b.local_variable_defined?(:e) ? :e : :x), b.local_variables.sort] : b.call }]
  end
end
p D.new.run(15_000, D.new)
t = (1..4).map { |k| Thread.new { s = 0; 20_000.times { |i| [k, i].each { |e| s += e.succ } }; s } }.map(&:value)
p t

# ---- blocks with loops, case, attribute and element assignment and literals in them ----
lambda do
  class Q
    attr_accessor :n, :a
    def initialize; @n = 0; @a = [0, 0, 0]; end
    def kind(x); case x when Integer then :i when String then "s#{x}" else :o end; end
  end
  q = Q.new; out = []
  kept = []
  30_000.times do |i|
    r = [1, 2, 3].map do |e|
      k = 0
      while k < e; k += 1; q.n += 1; break if k > 2 && i == 15_000; end
      q.a[e - 1] = k
      v = case e when 1 then :one when 2 then "two#{k}" else q.kind(e) end
      kept << binding if i == 10_000 && e == 2
      kept << proc { [k, e] } if i == 20_000 && e == 3
      next :skipped if i == 12_000 && e == 1
      [v, k, q.a.dup, "x" == v, v == :one]
    end
    out << r if i % 4999 == 0 || i == 12_000 || i == 15_000
    case i
    when 7000 then class Q; def kind(x); :redefined; end; end
    when 9000 then class Integer; alias old_lt <; def <(o); old_lt(o); end; end
    when 14_000 then class Integer; alias < old_lt; end
    when 21_000 then q.a.freeze
    end
  rescue => ex
    out << [i, ex.class, ex.message]; q.a = [0, 0, 0]
  end
  out.each { |r| p r }
  p q.n, kept[0].local_variables.sort, kept[0].local_variable_get(:k), kept[1].call
  p (1..4).map { |t| Thread.new { s = 0; 5000.times { [1, 2].each { |e| j = 0; while j < e; j += 1; s += t; end } }; s } }.map(&:value)
  p [1, 2, 3].each { |e| x = 0; x += 1 while x < e; break x * 10 if e == 2 }
  def m; [1, 2, 3].each { |e| i = 0; while i < 5; i += 1; return [e, i] if i == 3 && e == 2; end }; end
  p m
end.call
# Hot `@x` reads and writes (inlined shape check and slot access) and attr_reader/attr_writer
# calls while the receiver's shape changes under the site: a variable added, one removed, the
# object frozen, a singleton class, and objects of other classes with another slot order.
class IV
  attr_reader :x; attr_writer :y
  def initialize; @x = 1; @y = 2; end
  def rd; [@x, @y, @z]; end
  def wr(v); @x = v; @y = v + 1; end
  def via(o); o.y = 5; o.x; end
end
class IV2 < IV; def initialize; @y = 20; @q = 0; @x = 10; end; end
ivo = IV.new; others = [IV2.new, IV.new]; ivout = []
20_000.times do |i|
  o = i.odd? ? ivo : others[i % 2]
  begin
    o.wr(i)
    # via runs on every iteration, on both receivers, so that its attribute sites are hot; rows at both parities
    read = o.rd; via = ivo.via(o)
    ivout << [i, read, via, o.instance_variables] if i % 2500 < 2 || (i > 14_990 && i < 15_010)
  rescue => e
    ivout << [i, e.class, e.message[/can.t modify frozen IV/]] if i < 15_010
  end
  case i
  when 3001 then ivo.instance_variable_set(:@z, :added)
  when 5001 then ivo.remove_instance_variable(:@x)
  when 7001 then def ivo.extra; end
  when 9001 then ivo.instance_variable_set(:@x, :back)
  when 11001 then 30.times { |k| ivo.instance_variable_set(:"@v#{k}", k) }
  when 15001 then ivo.freeze
  end
end
ivout.each { |r| p r }
p ivo.rd, others.map(&:rd)
# Attribute calls that a rule serves (not a dispatcher: send, a splat, a keyword hash to a
# writer), with the reader redefined as a method, a singleton reader added and the variable
# removed mid-run; and Array#== against non-arrays, whose respond_to?(:to_ary) symbol the
# storage caches, while to_ary and respond_to? are defined on the operand's class.
class AR; attr_accessor :a; def initialize; @a = 1; end; end
class EqOp; end
aro = AR.new; arout = []; arr = [1]; eqo = EqOp.new
20_000.times do |i|
  aro.send(:a=, i); aro.a = *[i]
  r = [aro.send(:a), aro.a(*[]), aro.public_send(:a), arr == nil, arr == eqo, arr == [1], [] == eqo]
  arout << [i, r] if i % 2500 == 1 || (i > 4_990 && i < 5_010) || (i > 9_990 && i < 10_010) || (i > 12_990 && i < 13_010)
  case i
  when 5000 then class AR; def a; [:method, @a]; end; end
  when 7000 then def aro.a; :singleton; end
  when 10000 then class EqOp; def to_ary; [1]; end; def ==(o); o == [1]; end; end
  when 11000 then aro.singleton_class.send(:remove_method, :a); aro.remove_instance_variable(:@a)
  when 13000 then class EqOp; def respond_to?(m, p = false); m == :to_ary ? false : super; end; end
  when 15000 then class NilClass; def to_ary; []; end; end
  end
end
arout.each { |r| p r }
class NilClass; remove_method :to_ary; end

# light-scope sites served by the fast dispatchers: a core method redefined and restored under
# a hot site, a receiver switching between Integer/Float/nil/String/a user object, private and
# protected targets on an explicit receiver, and a target that starts to need the caller's
# scope (block_given?, binding, $~) while the site is hot.
class LS
  def lt(a, b); a < b; end
  def nq(o); o.nil?; end
  def eq(o); o == 1; end
  def call1(o); o.t1(2); end
  def call0(o); o.t0; end
  def match(s); s =~ /b(c)/; $~ && $~[1]; end
  def p_on(o); o.pv rescue :nomethod; end
  def pr_on(o); o.pt rescue :nomethod; end
  def pt_from_self; pr_on(self); end
  def own; t0; end
  def t0; :t0; end
  protected def pt; :prot; end
  private def pv; :priv; end
end
class LT; def t1(x); x * 3; end; def t0; :lt0; end; def ==(o); :usereq; end; def nil?; :usernil; end; end
ls = LS.new; recv = [1, 2.5, nil, "s", LT.new]; lsout = []
20_000.times do |i|
  r = recv[i % 5]
  row = [ls.lt(i, 9_000), ls.nq(r), ls.eq(r), ls.call1(LT.new), ls.call0(i.odd? ? LT.new : ls),
         ls.match("abc#{i % 3}"), ls.p_on(ls), ls.pr_on(ls), ls.pt_from_self, ls.own]
  lsout << [i, row] if i % 2000 == 7 || (i > 9_995 && i < 10_010)
  case i
  when 4001 then class Integer; alias_method :__lt, :<; def <(o); :redef; end; end
  when 6001 then class Integer; alias_method :<, :__lt; end
  when 8001 then class NilClass; def nil?; :nilredef; end; end
  when 9001 then class NilClass; def nil?; true; end; end
  when 10001 then class LT; def t1(x); block_given? ? :blk : binding.local_variable_get(:x); end; end
  when 12001 then class LT; def t0; [__method__, caller(0, 1).size]; end; end
  when 14001 then class LS; public :pv; end
  when 16001 then def ls.t0; :single; end
  end
end
lsout.each { |r| p r }

# Light methods and scope-free blocks that make calls keep their locals in CLR variables until a
# scope is made: a local written, then read after a call that starts to make the scope (eval,
# binding, local_variable_set through the binding), the method JIT off and on, and the call
# redefined mid-run so that the first scope appears with locals already assigned.
class RL
  def g(x); x + 1; end
  def m1(x); y = g(x); z = y * 2; [x, y, z]; end
  def m2(x); y = g(x); w = (x % 3 == 0 ? binding : nil); w&.local_variable_set(:y, -1); [y, w ? w.local_variables : 0]; end
  def m3(x); y = g(x); s = eval("y + 100"); y += 1; [y, s, defined?(y)]; end
  def m4(a); t = 0; a.each { |e| u = g(e); t += u; binding.local_variable_set(:u, 0) if e == 2; t += u }; t; end
end
rl = RL.new; rlout = []
20_000.times do |i|
  r = [rl.m1(i), rl.m2(i), rl.m3(i), rl.m4([1, 2, 3])]
  rlout << [i, r] if i % 2500 == 3 || (i > 9_998 && i < 10_003)
  case i
  when 5000 then RL.class_eval { def g(x); [x].sum + 1; end }
  when 10000 then RL.class_eval { def g(x); local_variables.size + x; end }
  when 15000 then RL.class_eval { def g(x); x + 1; end }
  end
end
rlout.each { |r| p r }

# Integer results past the DLR's box cache (shared boxes) and one-character slices of a String
# (a shared CLR string under a new String): identity, mutation and frozen-ness of each result,
# with Integer#+ and String#[] redefined and restored mid-run.
src = +"ab\ncd"; chout = []
20_000.times do |i|
  n = 40_000 + i; m = (n + 1) - 1; x = (n ^ 0x55) ^ 0x55; d = (n * 2) / 2; sh = (n << 1) >> 1
  c = src[i % 5]; c2 = src[i % 5]
  same = c.equal?(c2); c << "!" if i.odd?
  r = [m.equal?(n), x.object_id == n.object_id, d == sh, m.frozen?, c, c2, same, c.frozen?, src, (-1500 - i % 3) + 0]
  chout << [i, r] if i % 2500 == 1 || (i > 9_998 && i < 10_002)
  case i
  when 5000 then Integer.class_eval { alias_method :__plus, :+; def +(o); __plus(o); end }
  when 7000 then Integer.class_eval { alias_method :+, :__plus }
  when 10000 then String.class_eval { alias_method :__aref, :[]; def [](*a); __aref(*a).upcase; end }
  when 12000 then String.class_eval { alias_method :[], :__aref }
  end
end
chout.each { |r| p r }
# The entry and exit of a light frame inline the common case - no block, no alias call pending, no scope made: a call
# through an alias (__callee__ in a callee that makes its scope), a break from a literal block and a proc passed as the
# block, through hot light methods, with a TracePoint switched on for a while and the frames still reported right.
class LF
  def plain(o); o.nil?; end
  def callee_of; __callee__; end
  def via(o); callee_of; end
  alias via2 via
  alias cal2 callee_of
  def yld(x); yield x; end
  def brk(x); yld(x) { |v| break v * 2 }; end
  def ret(x); [1].each { |v| return v + x }; :none; end
end
lf = LF.new; lfout = []; pr = proc { |v| v + 1 }; calls = 0; tp = TracePoint.new(:call) { calls += 1 }
20_000.times do |i|
  row = [lf.plain(i), lf.via(i), lf.via2(i), lf.cal2, lf.callee_of, lf.brk(i), lf.yld(i, &pr), lf.ret(i)]
  lfout << [i, row] if i % 2500 == 3
  tp.enable if i == 10_000
  tp.disable if i == 10_100
end
lfout.each { |r| p r }
p calls > 0
# the JIT's identity calls on any receiver - `o.nil?', `o == x', `o != x', `o.equal?(x)' -
# at sites that see a plain object, nil, true, a Symbol, an Integer, a String, an object with its
# own == / nil?, a BasicObject; while Kernel#nil? and BasicObject#== are redefined and restored,
# a singleton method is added to the receiver, a subclass overrides, a module is prepended to
# Kernel, nil? is made private in a subclass.
class ID
  def nq(o); o.nil?; end
  def eq(o, x); o == x; end
  def ne(o, x); o != x; end
  def eql(o, x); o.equal?(x); end
  def eqs(o); o == self; end
  def nqo(o); o.nil?; end
  def eqo(o); o == self; end
end
class IDSub < ID; end
class IDOwn; def ==(o); :owneq; end; def nil?; :ownnil; end; end
class IDPriv; private def nil?; true; end; end
class IDBasic < BasicObject; def method_missing(n, *a); :"mm_#{n}"; end; end
module IDPre; def nil?; :prenil; end; end
id = ID.new; plain = Object.new; same = IDSub.new
idrecv = [plain, nil, true, :sym, 5, "s", IDOwn.new, IDBasic.new, same, 2**70, 1.5]
idout = []
20_000.times do |i|
  r = idrecv[i % idrecv.size]
  row = [id.nq(r), id.eq(r, r), id.eq(r, plain), id.ne(r, plain), id.ne(r, r), id.eql(r, r), id.eql(r, 5),
         id.nqo(plain), id.eqo(plain), id.eqo(id), (id.nqo(IDPriv.new) rescue :private), same.eqs(same)]
  # and the iterations right after each redefinition below (x001), one per receiver, while it is in force
  idout << [i, row.map { |x| x.inspect }] if i % 2000 == 7 || (i > 9_995 && i < 10_010) || (i % 1000).between?(2, 12)
  case i
  when 3001 then class Object; def nil?; :objnil; end; end
  when 4001 then class Object; remove_method :nil?; end
  when 5001 then class BasicObject; alias_method :__ideq, :==; def ==(o); :basiceq; end; end
  when 6001 then class BasicObject; alias_method :==, :__ideq; end
  when 7001 then def plain.nil?; :single; end; def plain.==(o); :singleeq; end
  when 8001 then class IDSub; def ==(o); :subeq; end; end
  when 9001 then Kernel.prepend(IDPre)
  when 11001 then class NilClass; def nil?; :nilredef; end; end
  when 12001 then class NilClass; remove_method :nil?; end
  when 13001 then class Object; def ==(o); :objeq; end; end
  when 14001 then class Object; remove_method :==; end
  end
end
idout.each { |r| p r }

# Proc#call and a yield in a block hand a BlockParam on from one call of the proc to the next
# (RubyOps.TakeBfcForProcCall, TakeBfcForBlockYield): recursion, a captured scope (binding,
# a proc made in the body), break/next/return, lambdas, threads, and a redefinition mid-run.
class PC
  def initialize; @keep = []; @f = proc { |a, b| a + b }; @g = proc { |n| n <= 1 ? 1 : n * @g.call(n - 1) }; end
  def run(i); [@f.call(i, 1), @g.call(i % 6)]; end
  def kept(i); pr = proc { |x| y = x * 2; @keep << binding if x % 4000 == 0; y }; [pr.call(i), pr.call(i + 1)]; end
  def kept_values; @keep.map { |b| b.local_variable_get(:y) }; end
  def nxt(i); pr = proc { |x| next :odd if x.odd?; x }; pr.call(i); end
  def brk(i); pr = proc { |x| break x }; pr.call(i); rescue LocalJumpError => e; [e.reason, e.exit_value]; end
  def lam(i); l = lambda { |x| return x * 3 }; l.call(i) + l.(1); end
  def each2; (0..1).each { |k| yield k }; end
  def ysum(i); s = 0; each2 { |k| s += k + i }; s; end
  def ykeep(i); r = nil; each2 { |k| r = binding if k == 1 && i % 5000 == 1 }; r && r.local_variable_get(:k); end
  def ybrk(i); each2 { |k| break [:b, k] if k == i % 2 }; end
  def yret(i); each2 { |k| return [:r, k] if k == 1 }; :none; end
end
pc = PC.new; pcout = []
th = 3.times.map { |t| Thread.new { f = proc { |a| a * 2 }; s = 0; 5000.times { |i| s += f.call(i) + pc.ysum(t) }; s } }.map(&:value)
20_000.times do |i|
  r = [pc.run(i), pc.kept(i), pc.nxt(i), pc.brk(i), pc.lam(i), pc.ysum(i), pc.ykeep(i), pc.ybrk(i), pc.yret(i)]
  pcout << [i, r] if i % 3000 == 1 || (i > 9_998 && i < 10_003)
  if i == 10_000
    class PC; def each2; (0..2).each { |k| yield k * 10 }; end; end
  end
end
pcout.each { |r| p r }
p pc.kept_values, th

# Light frames with a while loop (locals in registers until the OSR site wants a tuple), with a
# literal block (the scope is made where the block is), with optional parameters (rewritten
# defaults): closures, binding, return/break from the block, defaults with side effects, that
# refer to earlier parameters or raise, and a redefinition mid-run.
$lfside = 0
class LF
  def initialize(size = 0, extra = [size]); @s = size == 0 ? nil : Array.new(size); @e = extra; end
  def info; [@s && @s.size, @e]; end
  def walk(n); i = 0; acc = 0; while i < n; acc += i; i += 1; end; [i, acc]; end
  def grow(n); a = n; if n.odd?; [1, 2].each_index { |k| a += k }; end; a; end
  def clo(n); b = n; pr = proc { b += 1 }; pr.call; [b, pr.call, b]; end
  def bnd(n); x = n * 2; bs = [0].map { |_| binding }; bs[0].local_variable_set(:x, 7) if n % 2 == 0; x; end
  def ret(n); [1, 2, 3].each { |v| return v * 10 if v == n % 4 }; :none; end
  def brk(n); [1, 2, 3].each { |v| break v if v == n % 4 }; end
  def opt(a, b = a + 1, c = ($lfside += 1)); [a, b, c - c]; end
  def optr(a = (raise ArgumentError, "no a")); a; end
  def opts(s = "lit"); s << "!"; s; end
end
lf = LF.new; lfout = []
20_000.times do |i|
  r = [LF.new(i % 3).info, lf.walk(i % 50), lf.grow(i), lf.clo(i), lf.bnd(i), lf.ret(i), lf.brk(i), lf.opt(i),
       lf.opt(i, 2), (lf.optr rescue $!.message), lf.optr(i), lf.opts, lf.opts("x".dup)]
  lfout << [i, r] if i % 3000 == 2 || (i > 9_998 && i < 10_003)
  if i == 10_000
    class LF; def grow(n); n.odd? ? [7].map { |k| k + n } : n; end; end
  end
end
lfout.each { |r| p r }
p $lfside

# The type tests' probes below (TbTests), defined before `using IDRefine': a typed body declines a type test or a
# Module#=== where a refinement is active (JitCompiler.EmitTypeTest), and the case is about the one it makes.
module TbMark; end
class TbTests
  def isa(i) = i.is_a?(Integer)
  def kindof(i) = i.kind_of?(Comparable)
  def insof(i) = i.instance_of?(Integer)
  def marked(i) = i.is_a?(TbMark)
  def caseeq(i) = Integer === i
  def caseeq_s(i) = String === i
  def nilq(i) = i.nil?
end

# A refinement of nil? / == active in the calling method's file.
module IDRefine
  refine(Object) { def nil?; :refnil; end; def ==(o); :refeq; end }
end
using IDRefine
class IDR
  def nq(o); o.nil?; end
  def eq(o); o == self; end
end
idr = IDR.new; idrout = []
# called on every iteration, so that both methods turn hot, with rows kept at both parities of i
# (nq sees an object and nil)
20_000.times do |i|
  row = [idr.nq(i.odd? ? idr : nil), idr.eq(idr)]
  idrout << row if i % 5000 < 2
end
p idrout

# ---- recursion through a method that passes a literal block (review of #215) ----
# Such a method is a light frame whose only call is one LightScopeCall leaves alone; it must
# still check the stack, or this ends the process instead of raising.
lambda do
  rb = Class.new do
    def deep; deep { }; end
    def deeper(n); deeper(n + 1) { n }; end
    def each_deep(a); a.each { |e| each_deep(a) }; end
  end.new
  # SystemStackError is not a StandardError: a rescue modifier would let it through
  overflow = ->(&call) { begin; call.(); :returned; rescue SystemStackError => e; e.class; end }
  p overflow.() { rb.deep }, overflow.() { rb.deeper(0) }, overflow.() { rb.each_deep([1]) }
end.call

# ---- return from a block literal of a light-frame method called with a literal block ----
# The scope such a method makes for its block literal has the call's flow-control frame, the
# caller's literal block, and a return in the block literal targets that: the method has to
# take it as its own return (`def d; [1].each { return 5 }; end; d { }' leaked an uncaught
# MethodUnwinder), however it gets there - an iterator, a yield before it, a nested block.
lambda do
  rr = Class.new do
    def d1(i) = [i].each { |v| return v * 2 if v.odd?; v }
    def d2(i) = [i].each { |v| [v].each { |w| return w * 3 if w.odd? }; v }
    def d3(i) = i.times { |v| return v if v == 2 }
    def d4(i) = [i].map { |v| break 7 if v == 3; return v if v.odd?; v }
    def d6(i) = [i].each { |v| return yield(v) if v.odd? }
  end.new
  un = ->(x) { x.is_a?(Array) ? x[0] : x }
  s = 0
  20_000.times do |i|
    s += un.(rr.d1(i) { 1 }) + un.(rr.d2(i) { 1 }) + rr.d3(i % 5) { 1 } + un.(rr.d4(i % 7) { 1 })
    s += un.(rr.d6(i % 9) { |x| x + 1 }) + un.(rr.d6(i % 9, &->(x) { x + 2 })) + un.(rr.d1(i, &:itself))
    s += un.(rr.d1(i)) if i.odd?
  end
  p s, (rr.d6(1) rescue $!.message)
end.call

# ---- one-character slices: `s[i]' of an ASCII character shares one owner-less content ----
# Every such String is still a String of its own: mutated in every way while others from the
# same call site are alive, compared with ==/eql?/equal?/<=>/hash across encodings, with
# String#== replaced and restored mid-run, and read and mutated from four threads at once.
# A method, not a lambda: the threads' locals must not be the script's own (`e' above).
def one_char_slices
  srcs = ["abc\"\\ xé", "abc".b + "\xff".b, "abc".encode("US-ASCII"), ("ab" * 3) + "c",
          "ab\xffc".dup.force_encoding("UTF-8"), "ab".encode("UTF-16LE"), "ab".encode("Shift_JIS"),
          "ab".encode("EUC-JP")]
  ops = [
    ->(c) { c << "z" }, ->(c) { c.replace("q") }, ->(c) { c.force_encoding("UTF-16LE"); v = [c.valid_encoding?, c.bytesize]; c.force_encoding("UTF-8"); v },
    ->(c) { c.setbyte(0, 0x7a) }, ->(c) { c.upcase! }, ->(c) { c.instance_variable_set(:@x, 1) },
    ->(c) { def c.hi = :hi; c.hi }, ->(c) { c.freeze; (c << "x" rescue $!.class) },
    ->(c) { c.dup << "d" }, ->(c) { c.clone << "e" }, ->(c) { c.encode("UTF-16BE") },
    ->(c) { c.force_encoding("BINARY") }, ->(c) { c.prepend("p") }, ->(c) { c.clear },
    ->(c) { c.insert(0, "é") }, ->(c) { c.squeeze!; c.succ! }, ->(c) { c.chop! },
    ->(c) { {c => 1}.keys[0].frozen? }, ->(c) { Marshal.load(Marshal.dump(c)) },
    ->(c) { c.to_sym.to_s }, ->(c) { c.unpack("C*") }, ->(c) { c.valid_encoding? },
  ]
  out = []
  20_000.times do |i|
    s = srcs[i % srcs.size]
    k = i % s.size
    a = s[k]; b = s[k]; c = s.slice(k); d = s[k]
    r = ops[i % ops.size].(c) rescue $!.class
    if i % 997 == 0 || i < srcs.size * ops.size
      out << [i % srcs.size, k, a, b, c, d, r, a.encoding, c.encoding, a == b, a.eql?(b), a.equal?(b),
              a == c, c == a, a.eql?(c), a <=> c, a.hash == b.hash, a.hash == c.hash, a.frozen?, c.frozen?,
              a.valid_encoding?, a.ascii_only?, c.valid_encoding?, a.bytes, c.bytes, a == "a", "a" == a,
              a == "a".b, a == "a".encode("UTF-16LE"), a != "b", a.instance_variables, b.singleton_methods,
              a.class, d.size, d.bytesize]
    end
  end
  out.each { |x| p x }
  sub = Class.new(String)
  q = sub.new("xyz")
  p [q[1].class, q[1] == "y", "y" == q[1], q[1].equal?(q[1])]
  w = ObjectSpace::WeakMap.new; k1 = "ab"[0]; k2 = "ab"[0]; w[k1] = 1
  p [w.key?(k1), w.key?(k2), {k1 => 1}[k2], k1.hash == k2.hash]
  # String#== redefined and restored while the slices compare hot
  t = 0
  20_000.times do |i|
    if i == 7_000
      String.class_eval { alias_method :__eq_saved, :==; def ==(o) = :redef }
    elsif i == 14_000
      String.class_eval { alias_method :==, :__eq_saved; remove_method :__eq_saved }
    end
    x = "ab"[i % 2]
    v = (x == "a")
    t += v == :redef ? 100 : (v ? 1 : 0)
    t += 1000 if "b" == x && i.odd?
  end
  p t
  # four threads: each mutates its own slices while comparing others from the same source
  src = "abcdefgh" * 4
  res = 4.times.map do |n|
    Thread.new do
      acc = []
      5_000.times do |i|
        c = src[(i + n) % src.size]
        e = src[(i + n) % src.size]
        c << n.to_s if i.even?
        c.upcase! if i % 3 == 0
        acc << [c, e == src[(i + n) % src.size], e.size] if i % 500 == 0
      end
      acc
    end
  end.map(&:value)
  p res, src
end
one_char_slices
# ---- a block that leaves the method through its block parameter (second review of #215) ----
# `def capture(&b); b; end' is a light frame, but not one that "can only yield to its block":
# each evaluation of the literal must give a Proc of its own.
lambda do
  kb = Class.new do
    def capture(&b); b; end
    def capture2(&b) = b
    def keep(&b); @kept = b; nil; end
    def forward(&b); capture(&b); end
    attr_reader :kept
  end.new
  saved = []
  i = 0
  while i < 3
    saved << kb.capture { i }
    i += 1
  end
  p saved[0].equal?(saved[1]), saved.map(&:object_id).uniq.size, saved.map(&:call)
  s2 = []; s3 = []; s4 = []
  5000.times do |k|
    pr = kb.capture2 { k }
    s2 << pr if k % 1000 == 0
    kb.keep { k * 2 }
    s3 << kb.kept if k % 1000 == 1
    s4 << kb.forward { k + 1 } if k % 1000 == 2
  end
  p s2.map(&:call), s3.map(&:call), s4.map(&:call), (s2 + s3 + s4).map(&:object_id).uniq.size
end.call

# ---- `"lit" == v' and `"lit" != v' in a method-JIT body, and `v == "lit"' ----
# The JIT compares a String v with an ASCII literal by its characters when v holds them in an
# encoding where ASCII is its own bytes (MutableString.EqualsAsciiLiteral), and through
# String#== otherwise. v of every kind: other encodings (binary, US-ASCII, UTF-16LE, an
# invalid byte, a one-byte slice of a multi-byte character), a String subclass, nil, an
# Integer, an object with to_str; in the middle NilClass gains to_str and String#== is replaced.
lambda do
  rl = Class.new do
    def initialize; @c = nil; end
    attr_writer :c
    def ws; ' ' == @c || "\t" == @c || "\n" == @c || "\r" == @c; end
    def ne; "a" != @c; end
    def em; "" == @c; end
    def fw; @c == "ab"; end
    def u8; "é" == @c; end
  end.new
  sub = Class.new(String)
  ts = Object.new
  def ts.to_str; "a"; end
  def ts.==(o); o == "a"; end
  vals = [" ", "\t", "x", "a", "ab", "", nil, 1, :a, " ".b, "a".b, "a".encode("US-ASCII"), "a".encode("UTF-16LE"),
          "\xFF".b, "\xFF", "é"[0].b, "é".b[0], "é", "é".b, "é".encode("ISO-8859-1"), sub.new("a"), sub.new(" "), ts,
          "ab".force_encoding("UTF-16LE"), +"a"]
  out = []
  20_000.times do |i|
    v = vals[i % vals.size]
    rl.c = v
    r = [rl.ws, rl.ne, rl.em, rl.fw, rl.u8]
    out << [i % vals.size, r] if i >= 20_000 - vals.size
    if i == 10_000
      NilClass.class_eval { def to_str; "a"; end; def ==(o); :nil_eq; end }
    elsif i == 12_000
      NilClass.class_eval { remove_method :to_str; remove_method :== }
    elsif i == 14_000
      String.class_eval { alias_method :__eq, :==; def ==(o); __eq(o) || o.equal?(:a); end }
    elsif i == 16_000
      String.class_eval { alias_method :==, :__eq; remove_method :__eq }
    end
    out << [:mid, i, r] if i == 11_000 || i == 15_000
  end
  out.each { |x| p x }
end.call

# ---- the same comparisons with v in many encodings, retagged and transcoded ----
# The character comparison is only right where ASCII characters are their own bytes: not in
# UTF-16/32, not in a dummy encoding (UTF-7, ISO-2022-JP), not in EBCDIC. Each String is made
# both ways - force_encoding keeps the bytes, encode keeps the characters - and compared hot.
lambda do
  le = Class.new do
    attr_writer :c
    def rev; 'a' == @c; end
    def revn; 'a' != @c; end
    def fwd; @c == 'a'; end
    def two; 'ab' == @c; end
    def emp; '' == @c; end
    def cas; case @c when 'a' then 1 when 'ab' then 2 else 3 end; end
  end.new
  le.c = "a"
  20_000.times { le.rev; le.revn; le.fwd; le.two; le.emp; le.cas }
  probe = lambda do |v|
    le.c = v
    # (inspect, not `x == true': this file's `using IDRefine' above makes Object#== answer :refeq from here on)
    [le.rev, le.revn, le.fwd, le.two, le.emp, le.cas].map { |x| x.inspect[0] }.join
  end
  %w[UTF-8 US-ASCII BINARY ISO-8859-1 Windows-1252 Shift_JIS EUC-JP Windows-31J GB18030 Big5 KOI8-R
     UTF-16LE UTF-16BE UTF-32LE UTF-16 UTF-32 UTF-7 ISO-2022-JP CP50221 IBM037].each do |name|
    enc = Encoding.find(name)
    row = ["a", "ab", "b", ""].flat_map do |s|
      [(probe.(s.dup.force_encoding(enc)) rescue $!.class), (probe.(s.encode(enc)) rescue $!.class)]
    end
    puts "#{name} #{row.join(' ')}"
  end
  [[97].pack('C'), (+"x").replace("a"), (+"") << "a", (+"").b << "a", :a.to_s, "a\0", "A", "ａ", "á"].each { |v| p [v, probe.(v)] }
end.call

# ---- a one-character slice compared with literals in compiled methods, then changed ----
# `s[i]' of an ASCII character has a shared content (SharedAsciiContents); the compiled
# comparisons read it as it is (MutableString.EqualsAsciiLiteral). The slice is still a
# String of its own: appended to, replaced and retagged while the parser's next slices
# and its source are compared again.
lambda do
  pr = Class.new do
    def initialize(s); @input = s; @i = 0; @current = nil; end
    def read; @current = @input[@i]; @i = (@i + 1) % @input.size; @current; end
    def ws; ' ' == @current || "\t" == @current || "\n" == @current || "\r" == @current; end
    def digit; '0' == @current || '5' == @current || '9' == @current; end
    def fwd; @current == "a"; end
    def ne; "a" != @current; end
    def cas; case @current when 'a' then 1 when ' ' then 2 else 3 end; end
    def all; [ws, digit, fwd, ne, cas].map { |x| x.inspect[0] }.join; end
    attr_reader :input
  end.new("a 5\tz9\nA".dup)
  out = []
  30_000.times do |k|
    c = pr.read
    r = pr.all
    out << [c.bytes, r] if k >= 30_000 - 8
    next unless k % 7_000 == 6_999
    c << "!"; out << [:appended, c.bytes, pr.all]
    c.replace(" "); out << [:replaced, c.bytes, pr.all]
    c.force_encoding("UTF-16LE"); out << [:retagged, c.bytes, c.encoding.name, pr.all]
    c.force_encoding("BINARY"); out << [:binary, c.bytes, pr.all]
  end
  out.each { |x| p x }
  p pr.input
end.call

# Range literals (round nine): a method whose body makes a Range is a light frame, and Range#initialize does not
# call <=> for two Fixnums (MRI's range_init); Bignum and other bounds still ask, a nil answer still raises, and
# recursion through <=> from a light frame ends in SystemStackError. Integer#<=> and Range.new are redefined last.
class RCmp; include Comparable; attr_reader :v; def initialize(v); @v = v; end; def <=>(o); $cmps += 1; o.is_a?(RCmp) ? @v <=> o.v : nil; end; end
$cmps = 0
class RK
  def initialize; @s = "abcdefghijklmnop"; @a = 2; end
  def r(a, b) = (a..b)
  def rx(a, b); (a...b); end
  def sl(e); @s[@a..e]; end
  def sum(a, b); s = 0; i = a; r = (a..b); r.each { |x| s += x }; s; end
  def lit; (1..3); end
end
k = RK.new
res = []
3000.times do |i|
  res << k.r(i, i + 2).inspect if i % 1000 == 0
  res << k.rx(i, i + 1).size if i % 999 == 0
  res << k.sl(i % 10) if i % 777 == 0
  res << k.sum(i, i + 3) if i % 1500 == 0
  res << k.lit.equal?(k.lit)
end
p res.uniq.size, res.first(12)
# frozen, identity of each made Range
a = k.r(1, 2); b = k.r(1, 2); p [a.frozen?, a.equal?(b), a.eql?(b)]
# non-integer bounds through the hot site: <=> is called, nil raises
p k.r(RCmp.new(1), RCmp.new(2)).begin.v, $cmps
begin; k.r(RCmp.new(1), 3); rescue ArgumentError => e; p e.message; end
begin; k.r(1, "a"); rescue ArgumentError => e; p e.message; end
p k.r(1.5, 2), k.r(nil, 3), k.r(3, nil), k.r("a", "c")
p k.r(2**61, 2**62), k.r(1, 2**64)
# Integer#<=> redefined: Fixnum bounds are not asked (MRI's range_init), Bignum ones are
class Integer; alias __c <=>; def <=>(o); $ic = ($ic || 0) + 1; __c(o); end; end
x = k.r(1, 2); x = k.r(2**61, 2**62 - 1); x = k.r(-(2**62), 2**40); p $ic.inspect
x = k.r(1, 2**62); p $ic
x = k.r(-(2**62) - 1, 0); p $ic
x = k.r(1, 1.5); p $ic
class Integer; alias <=> __c; end
# exception from <=> passes through, frames as before
class Bad; def <=>(o); raise "boom"; end; end
begin; k.r(Bad.new, Bad.new); rescue => e; p e.message; end
# recursion through <=> from a light frame
def lr(a, b) = (a..b)
class Rec2; def <=>(o); lr(self, o); 0; end; end
begin; x = lr(Rec2.new, Rec2.new); p x; rescue SystemStackError => e; p e.class; end
# Range.new redefined is not called for a literal
class Range; def self.new(*) = raise("no"); end
p k.r(4, 5)
# binding/local_variables in a method with a range
def bm(a, b); r = (a..b); binding.local_variable_get(:r); end
p 2000.times.map { |i| bm(i, i+1) }.last
# caller frames from inside <=>
class Cf; def <=>(o); $fr = caller(0, 3).map { |l| l[/'.*'/] }; 0; end; end
k.r(Cf.new, Cf.new); p $fr

# ---- `a != b' bound as a negated builtin `==' (DispatchIntrinsics.TryBuildNotEquals) ----
# BasicObject#!= calls `==': for nil, true, false, a plain object, two Integers and two Strings
# the rule compares itself. Hot, with what must undo it in the middle: `==' defined in the
# class, on one object (def o.==, extend), on one String, in a prepended module of Integer,
# String#== replaced and restored, `!=' defined, `==' made private and undefined, NilClass#==
# redefined; receivers of every other kind beside them.
def not_equals_matrix
  ne_cls = Class.new { attr_reader :id; def initialize(id) = @id = id }
  ne_sub = Class.new(String)
  ne_basic = Class.new(BasicObject)
  ne_struct = Struct.new(:a)
  ne_mod = Module.new { def ==(o) = $ne_flag ? :prepended : super }
  ne_eq = Module.new { def ==(o) = :extended }
  ne = ->(a, b) { a != b }
  o1 = ne_cls.new(1); o2 = ne_cls.new(2); o3 = ne_cls.new(3); s1 = +"ab"; s2 = +"ab"; s3 = +"ab"
  bo = ne_basic.new
  rows = []
  6000.times do |i|
    case i
    when 600 then def o1.==(o) = true
    when 1200 then o2.extend(ne_eq)
    when 1800 then def s1.==(o) = true
    when 2400 then $ne_flag = true; Integer.prepend(ne_mod)
    when 2700 then $ne_flag = false
    when 3000 then String.class_eval { alias_method :ne_saved_eq, :==; def ==(o) = :replaced }
    when 3300 then String.class_eval { alias_method :==, :ne_saved_eq }
    when 3600 then ne_cls.class_eval { def ==(o) = o.respond_to?(:id) && id == o.id }
    when 4200 then ne_cls.class_eval { def !=(o) = :own_ne }
    when 4500 then ne_cls.class_eval { remove_method :!= }
    when 4800 then ne_cls.class_eval { private :== }
    when 5100 then ne_cls.class_eval { undef_method :== }
    when 5400 then NilClass.class_eval { def ==(o) = :nil_eq }
    end
    row = [ne.(nil, nil), ne.(nil, o3), ne.(true, true), ne.(true, false), ne.(false, nil),
           (ne.(o1, o1) rescue $!.class), (ne.(o2, o3) rescue $!.class), (ne.(o3, o3) rescue $!.class), (ne.(o3, ne_cls.new(3)) rescue $!.class),
           ne.(1, 1), ne.(1, 2), ne.(1, 1.0), ne.(1, nil), ne.(2**70, 2**70), ne.(1.5, 1.5),
           ne.(s1, s2), ne.(s2, s3), ne.(s2, +"x"), ne.(s2, ne_sub.new("ab")), ne.(ne_sub.new("ab"), s2), ne.(s2, :ab), ne.("é", "é".b),
           ne.(:a, :a), ne.(:a, :b), ne.(bo, bo), ne.(bo, nil), ne.(ne_struct.new(1), ne_struct.new(1)), ne.([1], [1]), ne.(1..2, 1..2)]
    rows << [i, row] if i % 300 == 299
  end
  NilClass.class_eval { remove_method :== }
  rows.each { |r| p r }
end
not_equals_matrix
# ---- one-character slices, every way of taking one x every mutator (hunt of round six) ----
# One line per source and way of taking the slice: for each mutator, the mutated slice's bytes and
# encoding, then whether a second slice taken from the same source, a dup of the first and a fresh
# slice of a new source are all still the untouched character, equal and hashing alike. A slice whose
# content is shared (MutableString.SharedAsciiContents) must behave as one with a content of its own.
lambda do
  srcs = {
    lit: -> { "hello" }, built: -> { "he" + "llo" }, cat: -> { s = +""; s << "hello"; s },
    us: -> { "hello".encode("US-ASCII") }, bin: -> { "hello".b }, l1: -> { "hello".encode("ISO-8859-1") },
    sj: -> { "hello".encode("Shift_JIS") }, ej: -> { "hello".encode("EUC-JP") }, u16: -> { "hello".encode("UTF-16LE") },
    frz: -> { "hello".dup.freeze }, sub: -> { Class.new(String).new("hello") }, sym: -> { :hello.to_s },
    interp: -> { x = "ell"; "h#{x}o" }, mb: -> { "héllo" }, broken: -> { "h\xffllo" },
  }
  gets = {
    idx: ->(s) { s[0] }, idx2: ->(s) { s[0, 1] }, rng: ->(s) { s[0..0] }, slb: ->(s) { s.dup.slice!(0) },
    chr: ->(s) { s.chr }, chars: ->(s) { s.chars[0] }, ec: ->(s) { s.each_char.first },
    spl: ->(s) { s.split("")[0] }, scn: ->(s) { s.scan(/./)[0] },
    md: ->(s) { s.match(/./)[0] }, part: ->(s) { s.partition(s[1])[0] }, last: ->(s) { s[-1] },
  }
  muts = {
    push: ->(a) { a << "x" }, pre: ->(a) { a.prepend("z") }, ins: ->(a) { a.insert(0, "q") },
    rep: ->(a) { a.replace("w") }, aset: ->(a) { a[0] = "Q" }, sb: ->(a) { a.setbyte(0, 65) }, up: ->(a) { a.upcase! },
    sw: ->(a) { a.swapcase! }, succ: ->(a) { a.succ! }, tr: ->(a) { a.tr!("a-z", "A-Z") }, gsub: ->(a) { a.gsub!(/./, "gg") },
    chop: ->(a) { a.chop! }, clr: ->(a) { a.clear }, fe: ->(a) { a.force_encoding("UTF-16LE") },
    fb: ->(a) { a.force_encoding("BINARY") }, enc: ->(a) { a.encode!("UTF-16BE") }, sq: ->(a) { a.squeeze! },
    frz: ->(a) { a.freeze; (a << "x" rescue $!.class) }, ic: ->(a) { a.send(:initialize_copy, "ic") },
  }
  srcs.each do |sn, src|
    gets.each do |gn, g|
      row = muts.map do |mn, m|
        begin
          s = src.(); a = g.(s); b = g.(s); c = a.dup; d = +b
          m.(a)
          f = g.(src.())
          ok = b.bytes == c.bytes && b == c && b.eql?(d) && b.hash == c.hash && f == b && f.hash == b.hash && !b.frozen?
          "#{a.bytes.join(",")}/#{a.encoding.name[0, 3]}#{ok ? "" : "!"}"
        rescue => ex
          ex.class.name
        end
      end
      puts "1c #{sn} #{gn} #{row.join(" ")}"
    end
  end
end.call

# ---- one-character slices on threads: eight threads take slices of shared and of their own strings,
# compare, hash and mutate them; two threads read one slice's content for the first time at once; every
# shared character is still itself afterwards. (Not Range#to_a: Kernel.prepend above leaves nil?
# answering :prenil, which the prelude's Range#to_a asks.)
def one_char_slice_threads
  src = (0..127).map(&:chr).join
  srcs = 8.times.map { |i| (0..127).map(&:chr).join.encode(i.even? ? "UTF-8" : "US-ASCII") }
  errs = Queue.new
  8.times.map do |k|
    Thread.new do
      2000.times do |n|
        i = (n * 7 + k) % 128
        a = src[i]; b = srcs[k][i]
        errs << :eq unless a == b && a.eql?(b) && a.hash == b.hash
        a << "x"
        errs << :mut unless a.bytes == [i, 120] && b.bytes == [i]
        errs << :src unless src[i].ord == i
      end
    end
  end.each(&:join)
  dups = 1000.times.all? do
    s = "q"[0]
    4.times.map { |k| Thread.new { k.even? ? s.dup : s.hash.class } }.map(&:value).values_at(0, 2) == ["q", "q"]
  end
  p [errs.size, dups, Array.new(128) { |i| (0..127).map(&:chr).join[i].ord } == Array.new(128) { |i| i }]
end
one_char_slice_threads

# ---- attribute writers called hot from methods without a scope (their sites have a precompiled dispatcher), with a
# literal, a passed and a computed Boolean or Integer: the method JIT types those sites, and the dispatcher boxes the value
# as the runtime does (true and false are the shared objects). Then a subclass's own writer, a writer redefined, the
# receiver frozen and a singleton writer, each after the sites are hot.
class HSWriter
  attr_accessor :b, :i, :f, :o
  def set_lit; self.b = false; self.i = 7; self.f = 1.5; self.o = nil; self; end
  def set_var(x, y); self.b = x; self.i = y; self; end
  def set_cmp(y); self.b = y > 3; self.i = y * 2; self; end
end
class HSWriter2 < HSWriter
  def b=(v); @b = [:w2, v]; end
end
def hs_writers
  r = []
  w = HSWriter.new
  5000.times { |k| w.set_lit; w.set_var(k.odd?, k); w.set_cmp(k) }
  r << [w.b, w.i, w.f, w.o, w.b.equal?(true), w.i.equal?(9998)]
  w.set_lit
  r << [w.b, w.b.equal?(false), w.i, w.f]
  v = HSWriter2.new
  3000.times { |k| v.set_lit; v.set_cmp(k) }
  r << [v.b, v.i]
  HSWriter.class_eval { def i=(v); @i = -v; end }
  w.set_lit; w.set_var(true, 100); r << [w.b, w.i]
  w.freeze
  begin; w.set_lit; rescue => e; r << e.class; end
  o = HSWriter.new; def o.b=(v); @b = :single; end
  2000.times { o.set_lit }
  r << o.b
  p r
end
hs_writers

# Light-scope sites that call library methods take a library dispatcher for their first calls (no rule), as sites with a
# scope do, unless the method takes the caller's scope; and a site of a light method that calls a module's or a class's
# singleton method takes one too. Hot, with the method redefined and restored under the site, made private on a subclass
# (`private :x`) and on the module's singleton class, a singleton method added to the module, a module prepended to it,
# a refinement of the method where the caller is written, method_missing, a library method that reads the scope
# (block_given?, binding, local_variables) and receivers of many classes and modules at one site.
module LDMod; def self.f(x) = x + 1; end
class LDStr < String; end
class LDMiss; def method_missing(n, *a) = [:mm, n, a]; def respond_to_missing?(*) = true; end
class LDCall
  def band(a, b) = a & b
  def slice(s) = s[1, 2]
  def join(a) = File.join(a, "x")
  def exist(a) = File.exist?(a)
  def hset(h, k) = (h[k] = k)
  def fetch(a, i) = a.fetch(i) { :none }
  def up(s) = s.upcase
  def modf(x) = LDMod.f(x)
  def nm(m) = m.name
  def miss(o) = o.upcase
  def bg = block_given?
  def lv(a) = local_variables
  def bnd(a) = binding.local_variable_get(:a)
end
module LDRefine; refine(Integer) { def ^(o) = :refined }; end
using LDRefine
class LDCall
  def bxor(a, b) = a ^ b
end
ldc = LDCall.new; ldh = {}; ldmods = [Integer, String, Comparable, Kernel, LDMod, LDStr, Hash]
ldout = []
20_000.times do |i|
  row = [ldc.band(i, 12), ldc.slice("hello#{i % 3}"), ldc.join("d#{i % 2}"), ldc.exist("/nonexistent#{i % 2}"),
         ldc.hset(ldh, i % 4), ldh[i % 4], ldc.fetch([1, 2], i % 3), (ldc.up(i.odd? ? LDStr.new("ab") : "cd") rescue :nomethod),
         (ldc.modf(i) rescue :nomethod), ldc.nm(ldmods[i % 7]), (ldc.miss(i.odd? ? LDMiss.new : "q") rescue :nomethod),
         ldc.bg, ldc.bg { 1 }, ldc.lv(i), ldc.bnd(i % 5), ldc.bxor(i, 1)]
  ldout << [i, row] if i % 1000 == 7 || (i > 9_995 && i < 10_010)
  case i
  when 3001 then class Integer; alias_method :__ld_and, :&; def &(o); :redef; end; end
  when 4001 then class Integer; alias_method :&, :__ld_and; end
  when 5001 then class LDStr; private :upcase; end
  when 6001 then def LDMod.f(x) = x * 10
  when 7001 then LDMod.singleton_class.prepend(Module.new { def f(x) = [:pre, super] })
  when 8001 then class << LDMod; private :f; end
  when 9001 then class << LDMod; public :f; end
  when 10001 then def String.name = :strname
  when 11001 then class << File; alias_method :__ld_join, :join; def join(*a) = a.join("+"); end
  when 12001 then class << File; alias_method :join, :__ld_join; end
  when 13001 then class LDMiss; def upcase = :defined; end
  when 14001 then class Hash; alias_method :__ld_aset, :[]=; def []=(k, v); __ld_aset(k, [v]); end; end
  when 15001 then class Hash; alias_method :[]=, :__ld_aset; end
  end
end
ldout.each { |r| p r }
p ldh

# `protected :x` or `private :x` in a subclass leaves an entry there that only forwards to the inherited public x: the
# call's visibility is the forwarder's, not that of the method it reaches. A site in the subclass may call x on another
# instance; one in an unrelated class, in a module mixed into both, or at the top level may not - not after the allowed
# site has bound (a rule shared across sites, a library dispatcher, the JIT), not hot, not from a method with a scope.
# Hot, with `public :x` and back in the middle; for a Ruby superclass and for Array, Hash and String.
class FWBase; def size = 3; end
class FWR < FWBase; protected :size; def other(o) = o.size; def sc(o) = (_ = binding; o.size); end
class FWA < Array; protected :size; def other(o) = o.size; def sc(o) = (_ = binding; o.size); end
class FWH < Hash; private :size; def other(o) = (o.size rescue :nme); def mine = size; end
class FWS < String; protected :length; def other(o) = o.length; end
module FWMix; def mix(o) = (o.size rescue :nme); end
class FWR; include FWMix; end
class FWUnrel
  include FWMix
  def call(o) = (o.size rescue :nme)
  def sc(o) = (_ = binding; o.size rescue :nme)
  def len(o) = (o.length rescue :nme)
end
fwr = FWR.new; fwa = FWA.new([1, 2]); fwh = FWH.new.merge!(a: 1); fws = FWS.new("abcd"); fwu = FWUnrel.new
fwout = []
20_000.times do |i|
  row = [fwr.other(fwr), fwu.call(fwr), fwr.sc(fwr), fwu.sc(fwr), fwr.mix(fwr), fwu.mix(fwr),
         fwa.other(fwa), fwu.call(fwa), fwa.sc(fwa), fwu.sc(fwa), (fwa.size rescue :nme),
         fwh.other(fwh), fwh.mine, fwu.call(fwh), fws.other(fws), fwu.len(fws), fwu.call([1]),
         fwa.respond_to?(:size), (fwa.public_send(:size) rescue :nme), fwa.send(:size)]
  fwout << [i, row] if i % 1000 == 7 || (i > 9_995 && i < 10_010)
  case i
  when 10001 then class FWA; public :size; end; class FWR; public :size; end
  when 12001 then class FWA; protected :size; end; class FWR; protected :size; end
  end
end
fwout.each { |r| p r }

# A type test of an Integer a typed body holds unboxed (JitCompiler.BoxForTest: the box the .NET JIT sees made), hot,
# while Integer gains a module, gets an is_a? of its own and loses it, and String gets a === of its own.
tbt = TbTests.new
tbout = []
20_000.times do |i|
  v = i * 1000 - 7000
  row = [tbt.isa(v), tbt.kindof(v), tbt.insof(v), tbt.marked(v), tbt.caseeq(v), tbt.caseeq_s(v), tbt.nilq(v)]
  tbout << [i, row] if i % 2000 == 3 || (i > 9_998 && i < 10_003) || (i > 13_998 && i < 14_003) || (i > 16_998 && i < 17_003)
  case i
  when 10000 then class Integer; include TbMark; end
  when 14000 then class Integer; def is_a?(m) = m == String; end
  when 15000 then class Integer; remove_method :is_a?; end
  when 17000 then def String.===(o) = o == 3000
  end
end
tbout.each { |r| p r }
p [tbt.isa(nil), tbt.caseeq(2**70), tbt.insof(1.5), tbt.nilq(nil)]

# A hot library call (one a dispatcher has spent its budget on) is answered by a new dispatcher while its rule is compiled in
# the background (RubyCallAction.BindWhileCompiling); IR_SPENT_DISPATCHER=hold never lets the compiled rule land, =0 interprets
# the rule as before. Run hot, right after the calls turn hot (the budget is 32 calls in a method) and later: the method
# redefined and restored, arguments of other types, a receiver of a subclass that later gets a method of its own and loses
# it, a library method replaced by a Ruby one and, long after the method JIT took the calls, restored, and four threads on
# two sites.
class SDStr < String; end
class SDCall
  def cat(s, x) = s + x
  def idx(a, i) = a[i]
  def len(s) = s.length
  def scoped(a, b) = (a.size; [a & b, binding.local_variable_get(:b)][0])
  def kw(h, k) = h.fetch(k, :dflt)
end
sdc = SDCall.new; sdout = []
3000.times do |i|
  s = (i % 50 == 49) ? SDStr.new("t") : "s"
  x = (i == 45 || i == 301) ? 7 : "x"
  row = [(begin; sdc.cat(s, x); rescue => e; e.class.inspect; end), sdc.idx([1, 2, 3], i % 4), (sdc.idx({1 => :h}, 1) if i % 97 == 0),
         sdc.len(i % 61 == 0 ? [1, 2] : "abc"), sdc.scoped([1, 2, 3], [2, 3, i % 4]), sdc.kw({a: i}, i.even? ? :a : :b)]
  sdout << [i, row] if i % 37 == 0 || (i > 30 && i < 50) || (i > 199 && i < 206) || (i > 298 && i < 304) || (i > 1998 && i < 2004) || (i > 2000 && i < 2200 && i % 50 == 49)
  case i
  when 40 then class String; alias_method :__sd_plus, :+; def +(o) = :redef; end
  when 42 then class String; alias_method :+, :__sd_plus; end
  when 120 then class Array; alias_method :__sd_aref, :[]; def [](i) = [:aref, i]; end
  when 160 then class Array; alias_method :[], :__sd_aref; end
  when 200 then class SDStr; def +(o) = [:sd, o]; end
  when 250 then class Integer; alias_method :__sd_and, :&; end; class Array; def &(o) = :amp; end
  when 400 then class SDStr; remove_method :+; end
  when 450 then class Hash; alias_method :__sd_fetch, :fetch; def fetch(*) = :hfetch; end
  when 2000 then class Hash; alias_method :fetch, :__sd_fetch; end; class SDStr; def +(o) = [:late, o]; end
  end
end
sdout.each { |r| p r }
sdts = 4.times.map { |t| Thread.new { r = 0; 3000.times { |i| r += sdc.len(t.even? ? "ab" : [1, 2, 3]) + sdc.idx([t, i], 0) }; r } }
p sdts.map(&:value)
