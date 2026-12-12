# Differential matrix for the method JIT (-X:JIT, Src/Ruby/Runtime/Jit/): a typed body folds the constants it
# reads (JitCompiler.ResolveConstant) under the runtime's constant version, which moves whenever any constant is
# set or removed, a module is mixed in or an object extended. Each row warms a method of its own a few thousand
# times (the JIT's threshold is 40 calls), then does something to constants, then calls the method again, warms
# it again and calls it again, and prints what each call answered: the value, or the NameError's class and
# message. Run under CRuby and under ./ir.sh - with the JIT on and off - and diff:
#
#   ruby Util/jit-const-matrix.rb > /tmp/mri.txt; echo $?
#   ./ir.sh Util/jit-const-matrix.rb > /tmp/jit.txt; echo $?
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-const-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# All must exit 0, end with the row `end', and be identical. Warnings ("already initialized constant") go to
# stderr, which is not compared. What the JIT did goes to stderr too:
#
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-const-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]'

$stdout.sync = true
require 'tmpdir'

WARM = 3000

class Row
  attr_reader :out
  def initialize; @out = []; end
  def one
    yield
  rescue NameError => e
    [e.class, e.message]
  end
  # the method called WARM times; the last answer is recorded
  def warm(n = WARM)
    v = nil
    n.times { v = one { yield } }
    @out << v
  end
  # one call
  def call(&b)
    @out << one(&b)
  end
end

def row(label)
  r = Row.new
  yield r
  puts "#{label}: #{r.out.inspect}"
end

# warm, event, call, warm again, call again
def around(label, event)
  row(label) do |r|
    r.warm { yield }
    event.call
    r.call { yield }
    r.warm { yield }
    r.call { yield }
  end
end

# ---------------------------------------------------------------- 1. events that must not change the answer

TOPV = "topv"
module QE; module B; R = "qr"; end; end
EVENTS = [
  [:const_set, -> { Object.const_set(:UNRELATED_1, 1) }],
  [:extend, -> { Object.new.extend(Comparable) }],
  [:include, -> { Class.new.include(Comparable) }],
  [:def, -> { Object.class_eval "def __unrelated_def; end" }],
  [:class_body, -> { eval "class UnrelatedBody; Z = 1; end" }],
  [:require_set, -> { require 'set' }],
]
EVENTS.each_with_index do |(name, event), i|
  eval <<~RUBY
    class Ev#{i}
      V = "v#{i}"
      def lex; V; end
      def top; TOPV; end
      def qual; QE::B::R; end
      def glob; ::TOPV; end
    end
  RUBY
  o = Object.const_get("Ev#{i}").new
  around("1. #{name}, lexical", event) { o.lex }
  around("1. #{name}, top-level", event) { o.top }
  around("1. #{name}, qualified", event) { o.qual }
  around("1. #{name}, ::X", event) { o.glob }
end

# ---------------------------------------------------------------- 2. the constant itself

class C2a; X = 1; def m; X; end; end
o = C2a.new
around("2. removed and set again", -> { C2a.send(:remove_const, :X); C2a.const_set(:X, 2) }) { o.m }

class C2b; X = "s"; def m; X; end; end
o = C2b.new
old = C2b::X
around("2. set to an equal object", -> { C2b.send(:remove_const, :X); C2b.const_set(:X, old.dup) }) { [o.m, o.m.equal?(old)] }

class C2c; X = 1; def m; X; end; end
o = C2c.new
around("2. removed", -> { C2c.send(:remove_const, :X) }) { o.m }

class C2d; X = 1; def m; X; end; end
o = C2d.new
around("2. reassigned in place", -> { C2d.const_set(:X, 3) }) { o.m }

# ---------------------------------------------------------------- 3. shadowing

XS3 = :top
module M3; class A; def m; XS3; end; end; end
o = M3::A.new
row("3. lexical: top, M::X, A::X, A::X removed") do |r|
  r.warm { o.m }
  M3.const_set(:XS3, :m)
  r.call { o.m }; r.warm { o.m }
  M3::A.const_set(:XS3, :a)
  r.call { o.m }; r.warm { o.m }
  M3::A.send(:remove_const, :XS3)
  r.call { o.m }; r.warm { o.m }
end

XI3 = :top
module ModXI3; XI3 = :mod; end
class AI3; def m; XI3; end; end
o = AI3.new
around("3. arrives by include", -> { AI3.include(ModXI3) }) { o.m }

XB3 = :top
class BS3; end
class AS3 < BS3; def m; XB3; end; end
o = AS3.new
around("3. superclass gains it", -> { BS3.const_set(:XB3, :sup) }) { o.m }

XP3 = :top
module ModXP3; XP3 = :pre; end
class AP3; def m; XP3; end; end
o = AP3.new
around("3. arrives by prepend", -> { AP3.prepend(ModXP3) }) { o.m }

XG3 = :top
class SG3; def self.m; XG3; end; end
around("3. singleton method", -> { SG3.const_set(:XG3, :sg) }) { SG3.m }

XE3 = :top
class CE3; end
module Other3; CE3.class_eval { def m; XE3; end }; end
o = CE3.new
row("3. class_eval in another lexical scope: top, CE3::X, Other3::X") do |r|
  r.warm { o.m }
  CE3.const_set(:XE3, :ce)
  r.call { o.m }; r.warm { o.m }
  Other3.const_set(:XE3, :other)
  r.call { o.m }; r.warm { o.m }
end

# ---------------------------------------------------------------- 4. qualified reads

module Q4; module B; X = 1; end; end
class C4; def m; Q4::B::X; end; end
o = C4.new
row("4. A::B::X: B::X replaced, A::B replaced, X removed") do |r|
  r.warm { o.m }
  Q4::B.send(:remove_const, :X); Q4::B.const_set(:X, 2)
  r.call { o.m }; r.warm { o.m }
  Q4.send(:remove_const, :B); Q4.const_set(:B, Module.new { const_set(:X, 3) })
  r.call { o.m }; r.warm { o.m }
  Q4::B.send(:remove_const, :X)
  r.call { o.m }; r.warm { o.m }
end

G4 = 1
class C4g; G4 = :shadow; def m; ::G4; end; end
o = C4g.new
around("4. ::X reassigned", -> { Object.send(:remove_const, :G4); Object.const_set(:G4, 2) }) { o.m }

# ---------------------------------------------------------------- 5. private_constant

class P5; X = 1; def m; X; end; end
class P5o; def m; P5::X; end; end
o, e = P5.new, P5o.new
row("5. private_constant: lexical, then A::X from outside") do |r|
  r.warm { o.m }; r.warm { e.m }
  P5.send(:private_constant, :X)
  r.call { o.m }; r.call { e.m }
  r.warm { o.m }; r.warm { e.m }
end

# ---------------------------------------------------------------- 6. autoload

dir = Dir.mktmpdir
File.write(File.join(dir, "au6.rb"), "class AU6; XA6 = :auto; end\n")
File.write(File.join(dir, "au6b.rb"), "class AU6b; XB6 = :auto2; end\n")
XA6 = :top
class AU6; def m; XA6; end; end
o = AU6.new
around("6. autoload in a nearer scope", -> { AU6.autoload(:XA6, File.join(dir, "au6.rb")) }) { o.m }

class AU6b; XB6 = 1; def m; XB6; end; end
o = AU6b.new
around("6. autoload of the constant itself", -> { AU6b.send(:remove_const, :XB6); AU6b.autoload(:XB6, File.join(dir, "au6b.rb")) }) { o.m }

# ---------------------------------------------------------------- 7. const_missing

$missing = []
class CM7; XM7 = 1; def m; XM7; end; end
o = CM7.new
row("7. const_missing") do |r|
  r.warm { o.m }
  CM7.send(:remove_const, :XM7)
  def CM7.const_missing(n); $missing << n; :missing; end
  r.call { o.m }; r.call { o.m }; r.call { o.m }
  r.out << $missing.dup
  r.warm(100) { o.m }
  r.out << $missing.size
end

# ---------------------------------------------------------------- 8. when, Array.new, values

class W8; K = Integer; def m(x); case x when K then :yes else :no end; end; end
o = W8.new
row("8. when C, C reassigned") do |r|
  r.warm { o.m(1) }
  W8.send(:remove_const, :K); W8.const_set(:K, String)
  r.call { o.m(1) }; r.call { o.m("s") }
  r.warm { o.m(1) }; r.call { o.m("s") }
end

class AN8; def m; Array.new(2); end; end
o = AN8.new
around("8. Array.new, Array shadowed", -> { AN8.const_set(:Array, Struct.new(:n)) }) { o.m }

class LV8
  XN = nil; XF = false; XI = 7; XD = 1.5; XS = :s
  def n; XN; end
  def f; XF; end
  def i; XI; end
  def d; XD; end
  def s; XS; end
end
o = LV8.new
[[:n, :XN, 0], [:f, :XF, true], [:i, :XI, 8], [:d, :XD, 2.5], [:s, :XS, :t]].each do |m, c, nv|
  row("8. a constant holding #{LV8.const_get(c).inspect}: unrelated change, then reassigned") do |r|
    r.warm { o.__send__(m) }
    Object.const_set(:"UNRELATED_8#{m}", 1)
    r.call { o.__send__(m) }; r.warm { o.__send__(m) }
    LV8.send(:remove_const, c); LV8.const_set(c, nv)
    r.call { o.__send__(m) }; r.warm { o.__send__(m) }
  end
end

# ---------------------------------------------------------------- 9. a callee reads the constant

class BI9; XQ = 1; def inner; XQ; end; def outer(x); inner + x; end; end
o = BI9.new
row("9. callee reads it: unrelated change, then reassigned") do |r|
  r.warm { o.outer(1) }
  Object.const_set(:UNRELATED_9, 1)
  r.call { o.outer(1) }; r.warm { o.outer(1) }
  BI9.send(:remove_const, :XQ); BI9.const_set(:XQ, 10)
  r.call { o.outer(1) }; r.warm { o.outer(1) }
end

# ---------------------------------------------------------------- 10. two threads

class TH10; XT = :a; def m; XT; end; end
o = TH10.new
WARM.times { o.m }
setter = Thread.new { 2000.times { |i| Object.const_set(:"THR10_#{i}", i) } }
wrong = 0
200_000.times { wrong += 1 unless o.m == :a }
setter.join
puts "10. unrelated constants set on another thread: wrong=#{wrong}"

class TH10b; XT = :a; def m; XT; end; end
o = TH10b.new
WARM.times { o.m }
setter = Thread.new do
  2000.times do |i|
    TH10b.send(:remove_const, :XT)
    TH10b.const_set(:XT, i.even? ? :b : :a)
  end
end
bad = 0
200_000.times do
  begin
    v = o.m
    bad += 1 unless v == :a || v == :b
  rescue NameError
    # between the remove and the set
  end
end
setter.join
puts "10. the constant alternated on another thread: bad=#{bad} now=#{o.m.inspect}"

# ---------------------------------------------------------------- 11. deprecate_constant (last: it is for good)

Warning[:deprecated] = true
$warnings = []
def Warning.warn(msg, **)
  $warnings << msg.sub(/\A.*?warning: /, '')
end
class DP11; X = 1; def m; X; end; end
o = DP11.new
row("11. deprecate_constant: 3 reads") do |r|
  r.warm { o.m }
  $warnings.clear
  DP11.deprecate_constant(:X)
  r.call { o.m }; r.call { o.m }; r.call { o.m }
  # (CRuby 4.0 warns at the first read only, IronRuby at every read: only that it warned is printed)
  r.out << !$warnings.empty? << $warnings.uniq
end

# ---------------------------------------------------------------- 12. `expr::C' (JitRuntime.ExpressionQualifiedConstant)
# The typed body reads what the generic bodies cached for the module (the last few modules), and deopts otherwise.

def tq(x) = (x.call rescue [$!.class, $!.message])
class QA; C = :qa; def self.c = self::C; def ic = self.class; def m(k) = k::C; def iv = @k::C; def initialize(k = QA) = (@k = k); end
class QB < QA; C = :qb; end
class QC < QA; end
row("12a. self::C, then the constant set again") do |r|
  r.warm { QA.c }
  QA.send(:remove_const, :C); QA.const_set(:C, :qa2)
  r.call { QA.c }; r.warm { QA.c }; r.call { QA.c }
end
row("12b. two modules in turn, then five") do |r|
  r.warm { [QA.c, QB.c] }
  ks = 5.times.map { |i| Class.new(QA).tap { |k| k.const_set(:C, i) } }
  r.warm { ks.map(&:c) + [QA.c, QB.c] }
  r.call { ks.map(&:c) }
end
row("12c. inherited, then the subclass's own") do |r|
  r.warm { QC.c }
  QC.const_set(:C, :qc)
  r.call { QC.c }; r.warm { [QC.c, QA.c] }
end
class QD < QA; C = :tmp; end
row("12d. removed, then const_missing") do |r|
  k = QD
  r.warm { k.c }
  k.send(:remove_const, :C)
  r.call { k.c }
  QA.send(:remove_const, :C)
  r.call { tq(-> { k.c }) }
  def QA.const_missing(n) = [:missing, n]
  r.call { k.c }; r.warm { k.c }
  QA.singleton_class.send(:remove_method, :const_missing)
  QA.const_set(:C, :qa3)
  r.call { k.c }
end
class QP < QA; C = :p; end
row("12e. a private constant") do |r|
  k = QP
  r.warm { k.c }
  k.private_constant(:C)
  r.call { tq(-> { k.c }) }; r.warm { tq(-> { k.c }) }
end
row("12f. a local and an instance variable, a value that is not a module") do |r|
  o = QA.new(QB)
  r.warm { [o.m(QA), o.m(QB), o.iv] }
  r.call { tq(-> { o.m(5) }) }; r.call { tq(-> { o.m(nil) }) }; r.call { tq(-> { QA.new(:x).iv }) }
  r.warm { o.m(QB) }
end
row("12g. Object's constants through a class and a module") do |r|
  r.warm { [tq(-> { QA.new.m(Integer).nil? }), QA.new.m(Comparable)] } rescue r.out << :raised
  Comparable.const_set(:C, :cmp)
  r.call { QA.new.m(Comparable) }
  r.call { tq(-> { QA.new.m(Integer) }) }
end
row("12h. autoload") do |r|
  Dir.mktmpdir do |dir|
    File.write(File.join(dir, "qlazy.rb"), "class QL; LAZY = :loaded; end")
    ql = Class.new(QA) { def self.lazy = self::LAZY }
    Object.const_set(:QL, ql)
    QL.autoload(:LAZY, File.join(dir, "qlazy.rb")) rescue nil
    r.call { tq(-> { QL.lazy }) }
    r.warm { tq(-> { QL.lazy }) }
  end
end
row("12i. threads, three modules") do |r|
  r.call { 4.times.map { |t| Thread.new { (1..2000).map { |i| [QA, QB, QC][(i + t) % 3].c }.uniq.sort_by(&:to_s) } }.map(&:value) }
end

# ---------------------------------------------------------------- 13. `v.class' (JitRuntime.ClassOfValue) and `self.class::C'

class KC; C = :kc; def k(v) = v.class; def sc = self.class::C; def me = self.class; end
class KD < KC; C = :kd; end
row("13a. v.class of every kind of value") do |r|
  o = KC.new
  vals = [1, 2.5, 2**70, nil, true, false, :s, "s", [1], { a: 1 }, 1..2, KC, Comparable, o, KD.new, Object.new.tap { |x| def x.y = 1 }, Struct.new(:a).new(1)]
  r.warm { vals.map { |v| o.k(v) }.map { |c| c.name || :anon } }
end
row("13b. self.class::C, a subclass, then the class's own class method") do |r|
  a, b = KC.new, KD.new
  r.warm { [a.sc, b.sc, a.me, b.me] }
  class KD; def class; :mine; end; end
  r.call { tq(-> { [a.me, b.me, a.k(b)] }) }
  r.call { tq(-> { b.sc }) }
  class KD; remove_method :class; end
  r.warm { [a.sc, b.sc, a.k(b)] }
end
row("13c. a BasicObject, Kernel#class redefined and restored") do |r|
  o = KC.new
  r.warm { o.k(o) }
  r.call { tq(-> { o.k(BasicObject.new) }) }
  module Kernel; alias_method :__kc_class, :class; def class; :kernel_class; end; end
  r.call { o.k(o) }
  module Kernel; alias_method :class, :__kc_class; remove_method :__kc_class; end
  r.warm { o.k(o) }
end
row("13d. a singleton class and an extended object") do |r|
  o = KC.new
  x = KD.new; x.singleton_class.class_eval { def z = 1 }
  y = KC.new.extend(Comparable)
  r.warm { [o.k(x), o.k(y), o.k(x.singleton_class), o.k(KD.singleton_class)] }
end
row("13e. threads") do |r|
  o = KC.new
  r.call { 4.times.map { |t| Thread.new { (1..2000).map { |i| o.k([1, 1.0, :s, nil][(i + t) % 4]) }.uniq.map(&:name) } }.map(&:value) }
end

# ---------------------------------------------------------------- 14. `expr::C' read by the generic code from the site's
# last few modules (ExpressionQualifiedConstantSiteCache.Recent, IR_QUALIFIED_CONSTANT_RECENT): a block and the top level,
# which the method JIT does not compile, reading through several modules in turn, with constants changed between reads.

class RA; C = :ra; end
class RB < RA; C = :rb; end
class RC < RA; end
module RM; C = :rm; end
ROWS14 = [RA, RB, RC, RM]
row("14a. four modules in turn, then five") do |r|
  r.warm { ROWS14.map { |k| k::C } }
  re = Class.new(RA) { const_set(:C, :re) }
  r.warm { (ROWS14 + [re]).map { |k| k::C } }
end
row("14b. set again, removed, a subclass's own, between reads") do |r|
  read = -> { ROWS14.map { |k| tq(-> { k::C }) } }
  r.warm { read.() }
  RB.send(:remove_const, :C); RB.const_set(:C, :rb2)
  r.call { read.() }
  RC.const_set(:C, :rc)
  r.call { read.() }
  RC.send(:remove_const, :C); RB.send(:remove_const, :C)
  r.call { read.() }; r.warm { read.() }
  RB.const_set(:C, :rb3)
  r.call { read.() }
end
row("14c. autoloaded between reads") do |r|
  Dir.mktmpdir do |dir|
    File.write(File.join(dir, "rlazy.rb"), "class RLZ < RA; C = :loaded; end")
    Object.autoload(:RLZ, File.join(dir, "rlazy.rb"))
    r.warm { [RA::C, RB::C] }
    r.call { [RA::C, RLZ::C, RB::C] }
    r.warm { [RLZ::C, RA::C, RB::C] }
  end
end
row("14d. a second thread defining the constant while the first reads") do |r|
  k1 = Class.new(RA); k2 = Class.new(RA)
  stop = false
  reader = Thread.new { seen = []; until stop; [k1, k2, RA].each { |k| v = k::C; seen << v unless seen.include?(v) }; end; seen.sort_by(&:to_s) }
  writer = Thread.new { 200.times { |i| k1.const_set(:C, i); k2.const_set(:C, -i); k1.send(:remove_const, :C); k2.send(:remove_const, :C) }; k1.const_set(:C, :k1); k2.const_set(:C, :k2) }
  # an error in either thread (a stale cache's NameError for k::C while the writer removes it) is the row's answer, not
  # the end of the script
  written = (writer.join; nil) rescue $!
  sleep 0.05
  stop = true
  seen = (reader.value rescue $!)
  r.call { [k1::C, k2::C, RA::C] }
  # a thread's error is reported as the row's value (Row#one rescues only NameError: raised again, a TypeError or a
  # RuntimeError would end the script before the row prints)
  r.call { written ? [written.class, written.message] : :written }
  # every value the reader saw is one the constant had: an Integer the writer set (0..199 on k1, 0..-199 on k2), or
  # :ra, :k1, :k2
  r.call do
    next [seen.class, seen.message] if seen.is_a?(Exception)
    seen.all? { |v| v == :ra || v == :k1 || v == :k2 || (v.is_a?(Integer) && v.abs <= 199) }
  end
end

puts 'end'
