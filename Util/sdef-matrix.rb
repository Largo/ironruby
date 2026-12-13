# Differential matrix for singleton classes and methods defined at run time: what a hot call site answers
# before and after each event that changes the methods its receiver's class has (a singleton method on an
# object a site has cached, on a fresh object, extend, include into a singleton class, Class.new with
# methods, define_method, remove_method, undef_method, alias_method, private, module_function, a
# refinement), respond_to? sites that see many singleton classes, OpenStruct used as applications use it,
# and two threads defining singleton methods while a third site calls through them. Run under CRuby and
# under ./ir.sh - with the JIT on, off, and without light frames - and diff:
#
#   ruby Util/sdef-matrix.rb > /tmp/mri.txt; echo $?
#   ./ir.sh Util/sdef-matrix.rb > /tmp/jit.txt; echo $?
#   ./ir.sh -X:NoJIT -X:NoOSR Util/sdef-matrix.rb > /tmp/nojit.txt
#   IR_LIGHT_FRAMES=0 ./ir.sh Util/sdef-matrix.rb > /tmp/nolight.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt && diff /tmp/mri.txt /tmp/nolight.txt
#
# All must exit 0, end with the row `end', and be identical. The JIT's state goes to stderr.

require 'ostruct'
$stdout.sync = true

# Calls the block n times (a hot site), and prints the answers it gave as runs: [answer, how many].
def runs(n = 200)
  out = []
  n.times do |i|
    v = yield(i)
    if out.last && out.last[0] == v then out.last[1] += 1 else out << [v, 1] end
  end
  out
end

def row(label, value)
  puts "#{label}: #{value.inspect}"
end

def call_x(o) = o.x
def call_y(o) = (o.y rescue $!.class)
def call_priv(o) = (o.z rescue $!.class)

# ---------------------------------------------------------------- 1. a site that cached o.x, then def o.x

class C1; def x = :class; end
o = C1.new
row "def o.x after cache", runs { |i| (def o.x = :single) if i == 100; call_x(o) }
o2 = C1.new
row "other object untouched", runs { call_x(o2) }
o3 = C1.new
row "define_singleton_method", runs { |i| o3.define_singleton_method(:x) { :dsm } if i == 50; call_x(o3) }
o4 = C1.new
row "redefine singleton repeatedly", runs { |i| (o4.define_singleton_method(:x) { i / 40 }) if i % 40 == 0; call_x(o4) }
o5 = C1.new; def o5.x = :s5
row "remove singleton method", runs { |i| o5.singleton_class.send(:remove_method, :x) if i == 70; call_x(o5) }
o6 = C1.new
row "undef in singleton", runs { |i| o6.singleton_class.send(:undef_method, :x) if i == 70; (call_x(o6) rescue $!.class) }
o7 = C1.new
row "singleton_class then def", runs { |i| o7.singleton_class if i == 20; (def o7.x = :late) if i == 120; call_x(o7) }

# ---------------------------------------------------------------- 2. fresh objects through one site

class C2; def x = 1; end
row "fresh singleton each call", runs { |i| f = C2.new; f.define_singleton_method(:x) { i % 3 } if i.odd?; call_x(f) }
row "fresh def each call", runs(100) { |i| f = C2.new; (def f.x = 7) if i % 4 == 0; call_x(f) }
row "fresh singleton_class only", runs { |i| f = C2.new; f.singleton_class; call_x(f) }

# ---------------------------------------------------------------- 3. extend, include into a singleton, Class.new

module M3; def x = :m3; def y = :m3y; end
module N3; def x = :n3; end
c = C1.new
row "extend", runs { |i| c.extend(M3) if i == 60; [call_x(c), call_y(c)] }
d = C1.new
row "include into singleton", runs { |i| d.singleton_class.include(N3) if i == 60; call_x(d) }
e = C1.new; e.extend(M3)
row "extend then def", runs { |i| (def e.x = :own) if i == 100; call_x(e) }
row "Class.new with methods", runs { |i| k = Class.new(C1) { define_method(:x) { i % 2 } if i > 100 }; call_x(k.new) }

# ---------------------------------------------------------------- 4. definitions in the class

class C4; def x = 1; end
a = C4.new; s = C4.new; def s.y = :sy
row "define_method in class", runs { |i| C4.define_method(:x) { 2 } if i == 50; [call_x(a), call_x(s)] }
row "alias_method", runs { |i| C4.alias_method(:y, :x) if i == 50; call_y(a) }
row "singleton over alias", runs { call_y(s) }
row "remove_method in class", runs { |i| C4.send(:remove_method, :y) if i == 50; call_y(a) }
class C4; def z = :z; end
row "private", runs { |i| C4.send(:private, :z) if i == 50; call_priv(a) }
row "public in singleton", runs { |i| s.singleton_class.send(:public, :z) if i == 50; [call_priv(s), call_priv(a)] }

module MF; def mf = :mf; end
row "module_function", runs { |i| MF.send(:module_function, :mf) if i == 50; (MF.mf rescue $!.class) }

# ---------------------------------------------------------------- 5. a refinement

class C5; def x = :plain; end
module R5; refine(C5) { def x = :refined }; end
f5 = C5.new; def f5.x = :single
module Use5
  using R5
  def self.go(o) = o.x
end
row "refined vs singleton", runs { |i| o = i.even? ? C5.new : f5; Use5.go(o) }
row "refined fresh singleton", runs { |i| o = C5.new; o.singleton_class if i.odd?; Use5.go(o) }

# ---------------------------------------------------------------- 6. respond_to? through many singleton classes

def rt2(o, n) = o.respond_to?(n, true)
def rt1(o, n) = o.respond_to?(n)
def rtl(o) = o.respond_to?(:x)
class C6; def x = 1; private def pv = 2; end
row "respond_to?(n, true) fresh", runs { |i| o = C6.new; o.define_singleton_method(:q) { } if i % 3 == 0; [rt2(o, :q), rt2(o, :pv), rt2(o, :x)] }
row "respond_to?(n) fresh", runs { |i| o = C6.new; o.define_singleton_method(:q) { } if i % 3 == 0; [rt1(o, :q), rt1(o, :pv)] }
row "respond_to?(:x) literal", runs { |i| o = C6.new; o.singleton_class.send(:undef_method, :x) if i % 5 == 0; rtl(o) }
class C6M; def respond_to_missing?(n, p = false) = n == :ghost; end
row "respond_to_missing? mix", runs { |i| o = i.even? ? C6.new : C6M.new; o.singleton_class; [rt2(o, :ghost), rt1(o, :ghost)] }
class C6R; def respond_to?(n, p = false) = :custom; end
row "custom respond_to? mix", runs { |i| o = i % 3 == 0 ? C6R.new : C6.new; def o.w = 1 if i.odd?; rt2(o, :w) }
row "send on fresh singletons", runs { |i| o = C6.new; o.define_singleton_method(:q) { i % 2 }; o.send(:q) }

# ---------------------------------------------------------------- 7. OpenStruct

os = OpenStruct.new(a: 1, b: 2, c: 3)
row "os.to_h", os.to_h
row "os ==", [os == OpenStruct.new(a: 1, b: 2, c: 3), os == OpenStruct.new(a: 1)]
row "os.dig", OpenStruct.new(a: { b: [1, 2] }).dig(:a, :b, 1)
row "each_pair", os.each_pair.to_a
row "respond_to?", [os.respond_to?(:a), os.respond_to?(:a=), os.respond_to?(:zz), os.respond_to?(:class)]
os.d = 4
row "setter later", [os.d, os.respond_to?(:d), os.to_h]
row "delete_field", [os.delete_field(:d), os.respond_to?(:d), (os.d rescue $!.class), os.to_h]
dd = os.dup; dd.a = 100
row "dup", [os.a, dd.a]
row "Marshal", Marshal.load(Marshal.dump(os)).to_h
row "protected names", OpenStruct.new(class: 1, object_id: 2, method: 3).then { |x| [x[:class], x.class, x[:method]] }
row "os hot", runs(300) { |i| OpenStruct.new(a: i % 2, b: 2, c: 3).then { |x| [x.a, x.b, x.respond_to?(:c), x.to_h.size] } }
row "os subclass", Class.new(OpenStruct) { def a = :mine }.new(a: 1, b: 2).then { |x| [x.a, x.b, x[:a]] }

# ---------------------------------------------------------------- 8. threads

class C8; def x = :base; end
hot = C8.new
stop = false
bad = []
t1 = Thread.new { 3000.times { |i| o = C8.new; o.define_singleton_method(:x) { i }; bad << :t1 unless o.x == i } }
t2 = Thread.new do
  until stop
    v = call_x(hot)
    bad << [:t2, v] unless v == :base || v.is_a?(Integer)
  end
end
t3 = Thread.new { 300.times { |i| hot.define_singleton_method(:x) { i }; bad << :t3 unless call_x(hot) == i; Thread.pass } }
t1.join; t3.join; stop = true; t2.join
row "threads", [bad.first(3), call_x(hot)]

# ---------------------------------------------------------------- 9. one `def' run for many modules
# The same body defined in a fresh singleton class or Class.new each time: each definition must see its own
# module (super, method owner, constants of the block it ran in, frame labels), however many came before.

class B9; def m(v) = [:b9, v]; def w = :b9w; end
K9 = :top
r9 = (1..12).map do |i|
  o = Object.new
  def o.x = [__method__, self.class, singleton_class.instance_methods(false)]
  def o.boom = raise("x")
  c = Class.new(B9) do
    k = i
    define_method(:k) { k }
    def m(v) = super(v + 1)
    def w = [super, K9, self.class.superclass]
    def lab = caller_locations(0, 1)[0].label
  end
  [o.x, (o.boom rescue $!.backtrace_locations[0].label), o.method(:x).owner == o.singleton_class,
   c.new.m(i), c.new.w, c.new.k, c.new.lab, c.instance_method(:m).owner == c]
end
row "many modules", r9.uniq.size == 12 ? [r9.first, r9.last] : r9
named9 = (1..6).map { |i| Object.const_set("N9_#{i}", Class.new(B9)) }
named9.each { |c| c.class_eval { def lab = caller_locations(0, 1)[0].label; def m(v) = super(v * 2) } }
row "named class_eval", named9.map { |c| [c.new.lab, c.new.m(3)] }
row "hot over many", runs(60) { |i| o = Object.new; def o.x = 9; call_x(o) }
row "redefine after many", (1..10).map { |i| o = Object.new; def o.x = 1; a = call_x(o); def o.x = 2; [a, call_x(o)] }.uniq
module R9; refine(Integer) { def r9 = :refined }; end
using R9
row "refined over many", (1..8).map { o = Object.new; def o.x = 1.r9; o.x }.uniq

# ---------------------------------------------------------------- 10. bodies of a def run for many modules, called hot
# Each body defined in 8 classes and called 3,000 times on every one, past any compilation threshold.

K10 = 5
class B10; def m(*) = :base; end
bodies10 = {
  owner:   proc { def m = method(:m).owner.superclass },
  name:    proc { def m = self.class.name },
  nesting: proc { def m(x = "a") = Module.nesting.size },
  dsuper:  proc { def m(*a) = defined?(super).inspect },
  map:     proc { def m(x) = [1, 2].map { |v| v + K10 + x } },
  dconst:  proc { def m = defined?(K10) },
  label:   proc { def m = caller_locations(0, 1)[0].label },
  const:   proc { def m = K10 },
  lit:     proc { def m = /lit/.source },
  range:   proc { def m = (1..2).size },
  ivar:    proc { def m = (@iv ||= K10) },
  super:   proc { def m(x) = [super, x] },
}
bodies10.each do |key, body|
  cs = 8.times.map { Class.new(B10, &body) }
  arity = cs[0].instance_method(:m).arity
  r = nil
  3000.times { cs.each { |c| r = arity == 1 ? c.new.m(1) : c.new.m } }
  row "hot #{key}", r
end

# ---------------------------------------------------------------- 11. shared rules that take in a new singleton class in their test
# A shared rule's version test resolves the call again for a class version it does not hold (RuleVersionSet.IsValidFor): each
# object below has a singleton class of its own, and some resolve the call to another method, a private one, a protected one,
# method_missing, or nothing.

class C11
  def m = :c11
  def go = m
  def go_explicit(o) = o.m
  def go_missing = zz
  def method_missing(n, *a) = n == :zz ? :c11_missing : super
  def respond_to_missing?(n, p = false) = n == :zz || super
  protected def pm = :c11_pm
  def call_pm(o) = o.pm
end
module M11; def m = :m11; end
def c11_object(i)
  o = C11.new
  o.singleton_class
  case i % 7
  when 1 then def o.m = :single
  when 2 then o.singleton_class.send(:private, :m)
  when 3 then o.extend(M11)
  when 4 then o.define_singleton_method(:m) { :dsm }
  when 5 then def o.method_missing(n, *a) = n == :zz ? :own_missing : super
  when 6 then o.singleton_class.send(:undef_method, :m)
  end
  o
end
row "implicit self over singletons", runs(700) { |i| (c11_object(i).go rescue $!.class) }
row "explicit receiver over singletons", runs(700) { |i| (C11.new.go_explicit(c11_object(i)) rescue $!.class) }
row "explicit top-level over singletons", runs(700) { |i| o = c11_object(i); (o.m rescue $!.class) }
row "method_missing over singletons", runs(700) { |i| (c11_object(i).go_missing rescue $!.class) }
row "protected over singletons", runs(700) { |i| o = c11_object(i); (o.call_pm(c11_object(i + 1)) rescue $!.class) }
row "public_send over singletons", runs(700) { |i| (c11_object(i).public_send(:m) rescue $!.class) }
row "respond_to? over singletons", runs(700) { |i| c11_object(i).respond_to?(:m) }
row "alternating owners", runs(700) { |i| o = C11.new; (i.even? ? (def o.m = :even) : o.singleton_class); o.go }
class C11b; def m = :b; def go = m; end
row "method removed mid-loop", runs(600) { |i|
  C11b.send(:remove_method, :m) if i == 300
  C11b.send(:define_method, :m) { :back } if i == 450
  o = C11b.new; o.singleton_class; (o.go rescue $!.class)
}
row "method redefined mid-loop", runs(600) { |i|
  C11b.send(:define_method, :m) { :redefined } if i == 200
  o = C11b.new; def o.x = 1; o.go
}
module R11; refine(C11b) { def m = :refined }; end
# the refinement is active only where `using R11` is (Use11); C11b#go, defined outside it, is the unrefined control
module Use11
  using R11
  def self.go(o) = o.m
end
row "refined class over singletons", runs(300) { |i| o = C11b.new; o.singleton_class; [Use11.go(o), o.go] }
# each worker counts its calls that did not give what one thread alone gives for the same kind of object
c11_expected = 7.times.map { |k| (c11_object(k).go rescue $!.class) }
threads = 4.times.map { |t| Thread.new { c11_wrong = 0; 2000.times { |c11_i| c11_v = (c11_object(c11_i + t).go rescue $!.class); c11_wrong += 1 unless c11_v.equal?(c11_expected[(c11_i + t) % 7]) }; c11_wrong } }
row "threads over singletons", [c11_expected, threads.map(&:value)]
os = 300.times.map { |i| OpenStruct.new(a: i, b: i * 2) }
row "ostruct readers", os.sum { |o| o.a + o.b + o[:a] + (o.respond_to?(:b) ? 1 : 0) }
os.each_with_index { |o, i| o.c = i; def o.a = -1 if i % 5 == 0 }
row "ostruct after writers", os.sum { |o| o.a + o.c + o.to_h.size }
row "ostruct dig/==", [os[3].dig(:a), os[3] == os[3].dup, os[5].delete_field(:a), (os[5].a rescue $!.class), os[1].frozen?, os[1].freeze.frozen?, (begin; os[1].a = 2; rescue => e; e.class; end)]

# ---------------------------------------------------------------- 12. lookups on a singleton class that its superclass's cache answers
# A singleton class with no modules of its own finds what its superclass finds for a name it has no entry for. Each row asks
# (respond_to?, method_defined?, a call, a hook) on objects whose singleton class has just been made or re-versioned, then changes
# what the object, its singleton class or its class has, and asks again.
class C12
  def a = :a
  def pv = :pv
  private :pv
  def pt = :pt
  protected :pt
end
class C12S < C12; private :a; end
module M12; def m12 = :m12; end
module P12; def a = [:pre, super]; end
module E12
  def self.extended(o) = o.instance_variable_set(:@e12, true)
  def e12 = :e12
end
def rt12(o, n) = [o.respond_to?(n), o.respond_to?(n, true)]
# the answers of n calls of one site, counted: [answer, how many], in order of first appearance
def tally12(n = 300) = n.times.map { |i| yield i }.tally.to_a
row "name nobody asked for", tally12(300) { |i| o = C12.new; o.singleton_class; a = o.respond_to?(:a); n = :"u12_#{i}"
  o.define_singleton_method(n) { i }; [a, o.respond_to?(n), o.public_send(n) == i, o.singleton_class.method_defined?(n)] }
row "def o.x after lookups", tally12(300) { |i| o = C12.new; o.singleton_class; r = rt12(o, :"d12_#{i}"); o.instance_eval("def d12_#{i} = 1")
  r + rt12(o, :"d12_#{i}") }
row "asked, then defined", tally12(300) { |i| o = C12.new; o.singleton_class; r = rt12(o, :late12); (def o.late12 = 1) if i.odd?
  r + rt12(o, :late12) + [o.singleton_class.method_defined?(:late12), (o.late12 rescue $!.class)] }
row "undef and remove in singleton", tally12(300) { |i| o = C12.new; o.singleton_class; r = rt12(o, :a); sc = o.singleton_class
  if i % 3 == 0 then sc.send(:undef_method, :a) elsif i % 3 == 1 then (def o.a = :own); sc.send(:remove_method, :a) end
  r + rt12(o, :a) + [(o.a rescue $!.class)] }
row "private in singleton", tally12(300) { |i| o = C12.new; o.singleton_class; r = rt12(o, :a); o.singleton_class.send(:private, :a) if i.even?
  r + rt12(o, :a) + [(o.a rescue $!.class), o.send(:a)] }
row "private and protected", tally12(200) { |i| o = C12.new; o.singleton_class; rt12(o, :pv) + rt12(o, :pt) + [(o.pv rescue $!.class), (o.pt rescue $!.class)] }
row "forwarder in subclass", tally12(300) { |i| o = C12S.new; o.singleton_class; r = rt12(o, :a); o.singleton_class.send(:public, :a) if i % 4 == 0
  r + rt12(o, :a) + [(o.a rescue $!.class)] }
row "respond_to_missing? added", tally12(300) { |i| o = C12.new; o.singleton_class
  C12.class_eval { def respond_to_missing?(n, p = false) = n == :ghost12 || super } if i == 150
  rt12(o, :ghost12) }
row "method_missing added", tally12(300) { |i| o = C12.new; o.singleton_class
  C12.class_eval { def method_missing(n, *a) = n == :ghost12b ? :mm : super } if i == 150
  [(o.ghost12b rescue $!.class), o.respond_to?(:ghost12b)] }
$c12_added = []
row "singleton_method_added hook", tally12(300) { |i| o = C12.new; o.singleton_class; o.respond_to?(:a)
  C12.class_eval { def singleton_method_added(n) = $c12_added << n } if i == 150
  o.define_singleton_method(:h12) { 1 }; $c12_added.include?(:h12) }
# (taken away again: the threads below define singleton methods, and two threads appending to one Array race - gap 20)
C12.send(:remove_method, :singleton_method_added)
row "include and prepend later", tally12(300) { |i| o = C12.new; o.singleton_class; r = rt12(o, :m12) + [o.a]
  o.singleton_class.include(M12) if i % 3 == 0; o.singleton_class.prepend(P12) if i % 3 == 1
  r + rt12(o, :m12) + [o.a, o.singleton_class.method_defined?(:m12)] }
row "extend with extended", tally12(300) { |i| o = C12.new; o.singleton_class; r = rt12(o, :e12); o.extend(E12) if i.odd?
  r + rt12(o, :e12) + [(o.e12 rescue $!.class), o.instance_variable_get(:@e12)] }
module R12; refine(C12) { def a = :refined }; end
module Use12
  using R12
  def self.go(o) = [o.a, o.respond_to?(:a)]
end
row "refined over singletons", tally12(300) { |i| o = C12.new; o.singleton_class; (def o.a = :own) if i % 5 == 0; Use12.go(o) + [o.a] }
row "class gains method later", tally12(300) { |i| o = C12.new; o.singleton_class; r = rt12(o, :gain12)
  C12.class_eval { def gain12 = :g } if i == 150; r + rt12(o, :gain12) }
# two threads define and remove singleton methods on one object and ask after each, while a third asks about its class's method
s12 = C12.new; s12.singleton_class
t12 = 2.times.map { |t| Thread.new { bad = 0; 1500.times { |k| n = :"th#{t}_#{k % 7}"
  s12.define_singleton_method(n) { k }; bad += 1 unless s12.respond_to?(n) && s12.public_send(n) == k
  s12.singleton_class.send(:remove_method, n); bad += 1 if s12.respond_to?(n) }; bad } }
t12 << Thread.new { bad = 0; 6000.times { bad += 1 unless s12.respond_to?(:a) && s12.a == :a && !s12.respond_to?(:pv) }; bad }
row "threads define while one asks", t12.map(&:value)

# ---------------------------------------------------------------- 13. one method called with arguments of different shapes from several sites
# A shared rule serves the receivers of many classes (here, one singleton class per object) for calls of one shape; calls of
# another shape (a String where the first site passes a Symbol, a block, more arguments) get shared rules of their own.
class C13
  def m(a, b = nil) = [a.class, b.class]
  def k(a, x: 1) = [a.class, x]
  alias_method :dsm13!, :define_singleton_method
end
def c13_object(i) = C13.new.tap { |o| o.singleton_class if i % 3 != 0 }
row "two sites, Symbol and String", tally12(600) { |i| o = c13_object(i); [o.m(:a), o.m("a"), o.m(1, 2.0)] }
row "define_singleton_method by Symbol, String, Method", tally12(400) { |i| o = c13_object(i); pr = proc { i }
  o.dsm13!(:"s13_#{i % 7}", &pr); o.dsm13!("t13_#{i % 7}", &pr); o.dsm13!(:u13, o.method(:m))
  [o.public_send(:"s13_#{i % 7}") == i, o.public_send(:"t13_#{i % 7}") == i, o.u13(:z)] }
row "keywords and not", tally12(400) { |i| o = c13_object(i); [o.k(1), o.k("s", x: 2), o.k(:y, **{ x: 3 })] }
row "redefined after the rules are shared", tally12(600) { |i| C13.class_eval { def m(a, b = nil) = :redefined } if i == 300; o = c13_object(i); [o.m(:a), o.m("a")] }
row "singleton overrides on some", tally12(600) { |i| o = c13_object(i); (def o.m(a, b = nil) = :own) if i % 5 == 0; [o.m(:a), o.m("a")] }
t13 = 3.times.map { |t| Thread.new { bad = 0; 2000.times { |i| o = c13_object(i + t); v = [o.m(:a), o.m("a"), o.m(1, 2.0)]
  bad += 1 unless v == [[Symbol, NilClass], [String, NilClass], [Integer, Float]] || v == [:redefined, :redefined, :redefined] }; bad } }
row "threads", t13.map(&:value)

$stderr.puts "jit=#{defined?(IronRuby) ? 'ironruby' : 'cruby'}"
puts "end"
