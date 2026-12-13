/* ****************************************************************************
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution.
 *
 * ***************************************************************************/

namespace IronRuby.Tests {
    public partial class Tests {
        // Core methods the method JIT's typed bodies compute themselves (Src/Ruby/Runtime/Jit):
        // each shape is made hot on the kind of receiver it is compiled for, then given the others,
        // and the core method is redefined in the middle of a run. Util/jit-matrix.rb has more.

        /// <summary>String#length and #size: characters in the String's encoding, not bytes or UTF-16 units.</summary>
        public void JitCore_StringLength1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class SlBox
  def initialize(s) = (@input = s; @index = 0)
  def more = @index < @input.length
  def len(s) = s.length
  def hash_of(s) = s.size * 1_402_589
  def slot(s) = hash_of(s) & 15
end
class SlString < String
  def length = 99
end
b = SlBox.new('abc')
200.times { |i| b.len('abcd'); b.hash_of('ab' * (i % 4)); b.slot('xyz'); b.more }
p [""héllo"", ""\xff\xfe"".dup.force_encoding('UTF-8'), ""\xff"".dup.force_encoding('BINARY'), ""abé"".encode('UTF-16LE'), ""\u{1F600}x"",
   SlString.new('abc'), [1, 2]].map { |s| [b.len(s), b.slot(s)] }
p((b.len(nil) rescue $!.class))
seen = []
200.times do |i|
  class String; remove_method :length; def length = -1; end if i == 100
  seen << b.len('abcd')
end
p seen.uniq
", @"
[[5, 1], [2, 10], [1, 13], [3, 7], [2, 10], [99, 7], [2, 10]]
NoMethodError
[4, -1]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected at least 3)", specializedHere));
        }

        /// <summary>
        /// Json's Parser#read: its instance variable writes are held back to the end of the typed body
        /// (JitCompiler.Sink.cs), so that @input.length and @input[@index] may deopt after them; then
        /// @input nil in the middle of a run, a frozen parser and a String with a broken byte.
        /// </summary>
        public void JitCore_SunkStores1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class JsP
  attr_accessor :input, :index, :line, :current
  def initialize(s) = (@input = s; @index = -1; @line = 1; @column = 0; @current = nil; read)
  def read
    if ""\n"" == @current
      @line  += 1
      @column = 0
    end
    @index += 1
    if @index < @input.length
      @current = @input[@index]
    else
      @current = nil
    end
  end
  def read_char(ch)
    return false if @current != ch
    read
    true
  end
  def state = [@index, @line, @column, @current]
end
q = JsP.new(""a\nb,é"" * 8)
r = []
200.times do |i|
  q.input = nil if i == 150
  q.index = -1 if q.current.nil? && i < 150
  r << (q.read_char(',') ? :c : (q.read rescue $!.class))
end
p r.last(3), q.state
q = JsP.new(""ab"")
50.times { q.read; q.index = -1 if q.current.nil? }
q.current = ""\n""
q.freeze
p((q.read rescue $!.class), q.state)
q = JsP.new(""ab\xff"".dup.force_encoding('UTF-8'))
p [q.read, q.read, q.read]
", @"
[NoMethodError, NoMethodError, NoMethodError]
[77, 31, 0, ""b""]
FrozenError
[-1, 1, 0, ""\n""]
[""b"", ""\xFF"", nil]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }

        /// <summary>
        /// Bounce's Ball#bounce: @x is written as an Int64 (`@x += @xv') and as an Int32 (`@x = lim'), held in one long
        /// and stored through NarrowLong (JitCompiler.Sink.cs); values at the Int32 and Int64 edges, a Bignum sum (a
        /// deopt before any store), a Float velocity and a frozen ball.
        /// </summary>
        public void JitCore_SunkStores2() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class SsBall
  attr_accessor :x, :y, :xv, :yv
  def initialize(x, y, xv, yv) = (@x = x; @y = y; @xv = xv; @yv = yv)
  def bounce
    lim = 500
    b = false
    @x += @xv
    @y += @yv
    if @x > lim
      @x = lim
      @xv = 0 - @xv.abs
      b = true
    end
    if @x < 0
      @x = 0
      @xv = @xv.abs
      b = true
    end
    if @y > lim
      @y = lim
      @yv = 0 - @yv.abs
      b = true
    end
    b
  end
  def last(d) = (@x = 7; @x += d)
end
s = SsBall.new(250, 10, 37, -45)
r = (1..200).map { s.bounce }
p [r.count(true), s.x, s.y, s.xv, s.yv]
60.times { |i| s.last(i) }
w = []
[2**31 - 2, 2**62 - 1, 2**63 - 2].each do |e|
  s.x = e; s.xv = 1
  s.bounce
  w << [s.x, s.x.class, s.x.equal?(500), s.x.hash == 500.hash]
  s.x = 7
  v = s.last(e)
  w << [v, v.equal?(s.x), s.x.eql?(e + 7)]
end
p w
s.x = 2**63 - 1; s.xv = 1; s.y = 3
p [s.bounce, s.x, s.y]
s.xv = 2.5; s.x = 499
p [s.bounce, s.x, s.xv]
s.freeze
p [(s.bounce rescue $!.class), s.x]
", @"
[14, 407, -8990, 37, -45]
[[500, Integer, true, true], [2147483653, true, true], [500, Integer, true, true], [4611686018427387910, true, true], [500, Integer, true, true], [9223372036854775813, true, true]]
[true, 500, -42]
[true, 500, -2.5]
[FrozenError, 500]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }

        /// <summary>Integer#abs (an Int32's is an Int64, -2**63's a Bignum) and Float#abs (-0.0 is 0.0, NaN stays NaN).</summary>
        public void JitCore_Abs1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class AbBall
  def initialize(v) = (@v = v)
  attr_accessor :v
  def bounce = (@v = 0 - @v.abs)
  def ab(x) = x.abs
  def fab(x) = x.abs + 0.5
end
b = AbBall.new(3)
200.times { |i| b.v = i - 100; b.bounce; b.ab(i - 100); b.fab(i * -0.25) }
p [-2**31, -2**63, -2**64, 2**62, -5].map { |x| b.ab(x) }
p [-0.0, 0.0 / 0.0, -1.0 / 0.0].map { |x| b.fab(x) }, 1.0 / b.ab(-0.0)
b.v = -2**63
p b.bounce
p((b.ab(nil) rescue $!.class))
seen = []
200.times do |i|
  class Integer; alias_method :ab_orig, :abs; def abs = 1000; end if i == 100
  seen << b.ab(-3)
end
p seen.uniq
", @"
[2147483648, 9223372036854775808, 18446744073709551616, 4611686018427387904, 5]
[0.5, NaN, Infinity]
Infinity
-9223372036854775808
NoMethodError
[3, 1000]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected at least 3)", specializedHere));
        }

        /// <summary>`@storage == nil' on an Array: false, unless nil has to_ary, when Array#== asks nil == ary.</summary>
        public void JitCore_CollectionEqualsNil1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class EnVec
  def initialize(s) = (@storage = s)
  attr_accessor :storage
  def at(idx)
    return nil if @storage == nil || idx >= @storage.length
    @storage[idx]
  end
  def cap = @storage == nil ? 0 : @storage.size
end
class EnArray < Array
  def ==(o) = :en_array_eq
end
v = EnVec.new([1, 2, 3])
200.times { |i| v.at(i % 4); v.cap }
p [[4, 5], nil, { 0 => :h }, EnArray[1, 2], 'str'].map { |s| v.storage = s; [v.at(0), v.cap] }
v.storage = [1]
seen = []
200.times do |i|
  class NilClass; def to_ary = []; def ==(o) = o.is_a?(Array) || equal?(o); end if i == 100
  seen << v.cap
end
p seen.uniq
", @"
[[4, 2], [nil, 0], [:h, 1], [nil, 0], [""s"", 3]]
[1, 0]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }
        /// <summary>
        /// `a != nil' with `!=' made private or protected in Array or Hash, where the method is BasicObject's (the class
        /// keeps a forwarder whose visibility is the call's); an Int64 abs and -2**63; an attr_reader named abs.
        /// </summary>
        public void JitCore_Review1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def ne(a) = (a != nil)
def neh(h) = (h != nil)
def la(m, n)
  x = m * n
  x.abs
end
class V
  attr_reader :abs
  def initialize(a) = (@abs = a)
end
def va(v) = v.abs + 1
a = [1]
h = { 1 => 2 }
v = V.new(3)
200.times { |i| ne(a); neh(h); la(i + 1, -3_000_000_000); va(v) }
seen = []
200.times do |i|
  class Array; private :!=; end if i == 100
  seen << (ne(a) rescue $!.class)
end
p seen.uniq
class Hash; protected :!=; end
p((neh(h) rescue $!.message))
p [la(7, -3_000_000_000), la(-2**62, 2), va(v), va(V.new(-1.5)), va(-4)]
", @"
[true, NoMethodError]
""protected method '!=' called for an instance of Hash""
[21000000000, 9223372036854775808, 4, -0.5, 5]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 4, System.String.Format("methods specialized: {0} (expected at least 4)", specializedHere));
        }

        /// <summary>
        /// `NONE == x', `NONE != x' with NONE a constant whose value is nil (Richards' NO_WORK): its storage holds
        /// ConstantSiteCache.WeakNull, unlike an autoload not yet run, and the comparison is `x is nil'; then
        /// NilClass#== redefined and the constant removed in the middle of a run.
        /// </summary>
        public void JitCore_NilConstant1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
NONE = nil
class Q
  def initialize(h) = (@head = h)
  attr_accessor :head
  def eq = (NONE == @head)
  def ne = (NONE != @head)
end
class Base
  INH = nil
end
class Sub < Base
  def inh(x) = (INH == x)
end
q = Q.new(:a)
s = Sub.new
200.times { |i| q.head = i.even? ? :a : [i]; q.eq; q.ne; s.inh(nil) }
q.head = nil
p [q.eq, q.ne, s.inh(nil), s.inh(0)]
seen = []
200.times do |i|
  q.head = i.even? ? nil : :a
  if i == 100
    class NilClass
      alias_method :orig_eq, :==
      def ==(o) = :nil_eq
    end
  end
  seen << q.eq << q.ne
end
p seen.uniq
class NilClass
  remove_method :==, :orig_eq
end
seen = []
200.times do |i|
  Base.send(:remove_const, :INH) if i == 100
  seen << (s.inh(nil) rescue $!.class)
end
p seen.uniq
", @"
[true, false, true, false]
[true, false, :nil_eq]
[true, NameError]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected at least 3)", specializedHere));
        }

        /// <summary>
        /// `defined?(C)' in a typed body (JitCompiler.EmitDefinedConstantTest): a lexical constant as a condition, one defined
        /// after the method is hot, the value (the frozen "constant"), a qualified one removed after hot, a private one through
        /// its qualifier. The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_DefinedConstant1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
module Outer
  LEX = 1
  class K
    OWN = 2
    def cond = defined?(LEX) ? 1 : 0
    def later = defined?(LATER) ? 1 : 0
    def value = defined?(OWN)
    def qualified = defined?(Outer::GONE)
    def private_one = defined?(Hide::SECRET)
  end
  GONE = 3
end
module Hide
  SECRET = 1
  private_constant :SECRET
end
k = Outer::K.new
200.times { k.cond; k.later; k.value; k.qualified; k.private_one }
p [k.cond, k.later, k.value, k.qualified, k.private_one, k.value.frozen?]
Outer::K.const_set(:LATER, 1)
Outer.send(:remove_const, :GONE)
p [k.later, k.qualified]
", @"
[1, 0, ""constant"", ""constant"", nil, true]
[1, nil]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected at least 3)", specializedHere));
        }

        /// <summary>
        /// `x != false', `x == nil', `x == true' in a typed body (JitCompiler.LiteralComparisons): identity, as with a Symbol
        /// literal, the receiver's == checked (an object with an == of its own, a String, an Integer are the generic call's),
        /// and a site that meets true and false in turn. The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_LiteralComparison1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class L
  def wrap(o) = o[:wrap] != false
  def none(h) = h[:k] == nil
  def yes(h) = h[:k] == true
end
class Own
  def ==(o) = :own
end
l = L.new
200.times { |i| l.wrap(i.odd? ? { wrap: true } : { wrap: false }); l.none({}); l.yes({ k: true }) }
p [l.wrap({ wrap: false }), l.wrap({}), l.none({}), l.none({ k: 0 }), l.yes({ k: true }), l.yes({ k: ""true"" })]
p [l.wrap({ wrap: Own.new }), l.none({ k: Own.new })]
", @"
[false, true, true, false, true, false]
[false, :own]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected at least 3)", specializedHere));
        }

        /// <summary>
        /// Per-count bodies (JitStub.TrySpecializePerCount) where one count's body does not compile (`b = a.inspect' calls a
        /// method the typed body cannot): the counts that did compile are kept, the others run the generic body. A null body
        /// once threw while the entry was registered (JitFrames), which threw the whole specialization away. The output is
        /// CRuby 4.0's.
        /// </summary>
        public void JitCore_PerCountPartial1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class PC
  def m(a, b = a.inspect, c = 0) = [a, b, c]
end
o = PC.new
300.times { |i| o.m(i, i); o.m(i) }
p [o.m(1), o.m(1, 2), o.m(1, 2, 3)]
", @"
[[1, ""1"", 0], [1, 2, 0], [1, 2, 3]]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 1, System.String.Format("methods specialized: {0} (expected at least 1)", specializedHere));
        }

        /// <summary>
        /// Integer#anybits?, #allbits?, #nobits? in a typed body (JitCompiler.EmitBitsQuery), through a protected attr_reader
        /// as prism's node predicates do: a negative receiver, a Bignum receiver (speculated, so the generic call), a mask of
        /// the wrong type. The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_BitsQuery1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
module F
  NL = 1
  ST = 2
end
class N
  def initialize(f) = (@flags = f)
  attr_reader :flags
  protected :flags
  attr_writer :flags
  def nl? = flags.anybits?(F::NL)
  def both? = flags.allbits?(F::NL | F::ST)
  def plain?(m) = @flags.nobits?(m)
end
n = N.new(3)
200.times { |i| n.flags = i; n.nl?; n.both?; n.plain?(2) }
n.flags = 3
p [n.nl?, n.both?, n.plain?(2), n.plain?(4)]
n.flags = -2
p [n.nl?, n.both?, n.plain?(-1)]
n.flags = 2**70 + 3
p [n.nl?, n.both?]
p (n.plain?(""x"") rescue $!.class)
", @"
[true, true, false, true]
[false, false, false]
[true, true]
TypeError
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected at least 3)", specializedHere));
        }

        /// <summary>
        /// `return a, b' in a typed body (JitCompiler.IsReturnOfValues): the new Array of the values, one per call, as a
        /// conditional return beside the method's own value, and through an overflow that deopts while the Array is made.
        /// The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_ReturnValues1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class U
  def initialize = (@user = ""u""; @host = nil; @port = 80)
  def authority
    return @user, @host, @port if @user || @host || @port
  end
  def pair(a) = (return a, a * 2)
end
u = U.new
200.times { |i| u.authority; u.pair(i) }
a = u.pair(3)
a << 0
p [u.authority, a, u.pair(3), u.pair(2**62)]
", @"
[[""u"", nil, 80], [3, 6, 0], [3, 6], [4611686018427387904, 9223372036854775808]]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }

        /// <summary>
        /// `a, = v', `a, b, * = v' in a typed body (JitCompiler.HasDiscardedRest): the elements the targets take, nil past the
        /// end, and the generic body's conversions for a value that is not an Array (nil, an Integer, an object with to_ary).
        /// The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_DiscardedRest1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class P
  def to_ary = [:p1, :p2]
end
class M
  def first(v)
    a, = v
    a
  end
  def two(v)
    a, b, * = v
    [a, b]
  end
end
m = M.new
200.times { |i| m.first([i, 1]); m.two([i, i, i]) }
p [m.first([7, 8]), m.first([]), m.first(nil), m.first(5), m.first(P.new)]
p [m.two([1, 2, 3]), m.two([1]), m.two(P.new)]
", @"
[7, nil, nil, 5, :p1]
[[1, 2], [1, nil], [:p1, :p2]]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }

        /// <summary>
        /// `s[a..]', `s[...b]' in a typed body (JitCompiler.IsOpenEnd): String#[] and Array#[] of a range with one end open,
        /// a start past the end giving "" or nil as CRuby's rb_range_component_beg_len does, and a Float end left to the
        /// generic call. The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_OpenRangeSlice1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class O
  def from(s, a) = s[a..]
  def below(s, b) = s[...b]
end
o = O.new
200.times { |i| o.from(""abcdef"", i % 7); o.below(""abcdef"", i % 7) }
p [o.from(""abcd"", 1), o.from(""abcd"", 4), o.from(""abcd"", 5), o.from(""abcd"", -5), o.below(""abcd"", 2), o.below(""abcd"", -1)]
p [o.from([1, 2, 3], 1), o.below([1, 2, 3], 9), o.from(""abcd"", 1.0)]
", @"
[""bcd"", """", nil, nil, ""ab"", ""abc""]
[[2, 3], [1, 2, 3], ""bcd""]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }

        /// <summary>
        /// `a, b = *v' in a typed body (JitCompiler.EmitDestructuringAssignment of a splat): an Array's elements, nil and
        /// an Integer splatted by the generic body, the value a new Array. The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_SplatDestructure1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class D
  def sub(s)
    _, sub = *s.split(""/"")
    sub
  end
  def value(v) = (_a, _b = *v)
end
d = D.new
200.times { |i| d.sub(""text/#{i}""); d.value([i, i]) }
v = [1, 2]
r = d.value(v)
p [d.sub(""text/html""), d.sub(""text""), r, r.equal?(v), d.value(nil), d.value(3)]
", @"
[""html"", nil, [1, 2], false, [], [3]]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 1, System.String.Format("methods specialized: {0} (expected at least 1)", specializedHere));
        }

        /// <summary>
        /// `first, *rest = v' in a typed body (JitCompiler.HasNamedRest, JitRuntime.RestFrom): the rest a new Array of
        /// the elements past the named targets, [] past the end; nil and an Integer through the generic body. The output is CRuby 4.0's.
        /// </summary>
        public void JitCore_NamedRest1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class N
  def split(v)
    first, *rest = v
    [first, rest]
  end
end
n = N.new
200.times { |i| n.split([i, i, i]) }
v = [1, 2, 3]
r = n.split(v)
r[1] << 4
p [r, v, n.split([1]), n.split([]), n.split(nil), n.split(5)]
", @"
[[1, [2, 3, 4]], [1, 2, 3], [1, []], [nil, []], [nil, []], [5, []]]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 1, System.String.Format("methods specialized: {0} (expected at least 1)", specializedHere));
        }

        /// <summary>
        /// :"get_#{k}" in a light frame (MethodDefinition.LightSymbolEnabled, RubyOps.CreateSymbolOf): one part, five (the N
        /// helper), a part that reads the frame (its scope made on demand), the same Symbol as String#to_sym's, an invalid
        /// byte. Not a JIT test, but its neighbours make the same methods hot. The output is CRuby 4.0's.
        /// </summary>
        public void LightFrame_InterpolatedSymbol1() {
            TestOutput(@"
class D
  def initialize = (@a = 1)
  def name(k) = :""get_#{k}""
  def many(a, b, c, d, e) = :""#{a}#{b}#{c}#{d}#{e}-#{a}""
  def ivar(m) = instance_variable_get(:""@#{m}"")
  def frame(x) = :""#{x}_#{local_variables.join}_#{block_given?}""
end
d = D.new
r = nil
200.times { |i| r = [d.name(i % 2), d.many(1, 2, 3, 4, i % 2), d.ivar(""a""), d.frame(i % 2)] }
p r
p [d.name(""x"").equal?(""get_x"".to_sym), d.frame(2), d.name(nil)]
p((d.name(""\xff"".dup.force_encoding(""UTF-8"")) rescue $!.class))
", @"
[:get_1, :""12341-1"", 1, :""1_x_false""]
[true, :""2_x_false"", :get_]
EncodingError
");
        }

        /// <summary>
        /// A `for' reached on some calls only, in a light frame (MethodDefinition.LightForEnabled): the scope made at the loop,
        /// the loop's variable and a local first assigned in it the method's afterwards, nil when it did not run; yield and
        /// break in its body. The output is CRuby 4.0's.
        /// </summary>
        public void LightFrame_ForLoop1() {
            TestOutput(@"
class F
  def sum(go, list)
    s = 0
    if go
      for e in list
        s += e
        last = yield(e)
        break if e > 5
      end
    end
    [s, e, last]
  end
end
f = F.new
r = []
300.times { |i| r = [f.sum(i.odd?, [1, 2, i % 3]) { |x| x * 2 }, f.sum(false, [1]) { }] }
p r
p f.sum(true, [3, 9, 1]) { |x| -x }
", @"
[[5, 2, 4], [0, nil, nil]]
[12, 9, -9]
");
        }

        /// <summary>
        /// A hot `for' over an Array or an Integer Range is outlined into the iterator's loop (BlockLoopSite, IR_FOR_LOOP_OSR): its
        /// variable is the method's local, assigned by the copy and kept after the loop; the body's locals likewise; the loop's
        /// value is the receiver; an element of another type part way and a raise leave the locals as the block would;
        /// caller from the body sees the block's frame and the iterator's.
        /// </summary>
        public void LightFrame_ForLoopOutlined1() {
            int specialized = IronRuby.Runtime.Osr.OsrLoopSite.Specialized;
            TestOutput(@"
require 'ruby4'
class F
  def sum(list)
    s = 0
    r = for e in list
      s += e
      last = e * 2
    end
    [s, e, last, r.equal?(list)]
  end
  def range(n)
    s = 0
    for i in 1..n
      s += i
    end
    [s, i]
  end
  def mixed(list)
    s = 0
    for e in list
      s += e
    end
    [s, e]
  rescue TypeError
    [:type_error, s, e]
  end
  def callers(list)
    seen = nil
    for e in list
      seen = caller_locations(0, 3).map(&:label) if e == list.last
    end
    seen
  end
end
f = F.new
a = (1..200).to_a
r = nil
300.times { |i| r = [f.sum(a + [i % 2]), f.range(150 + i % 2), f.mixed(a), f.callers(a)] }
p r
p f.sum([]), f.range(0), f.mixed(a + [0.5]), f.mixed(a + [nil] + a)
", @"
[[20101, 1, 2, true], [11476, 151], [20100, 200], [""block in F#callers"", ""Array#each"", ""F#callers""]]
[0, nil, nil, true]
[0, nil]
[20100.5, 0.5]
[:type_error, 20100, nil]
");
            int specializedHere = IronRuby.Runtime.Osr.OsrLoopSite.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("loops specialized: {0} (expected 3)", specializedHere));
        }

        /// <summary>
        /// `self::C' and `k::C' in the typed body (JitRuntime.ExpressionQualifiedConstant): the constant the generic bodies cached
        /// for the module, from the last few modules they read; a constant set again, removed or made private, a subclass's own,
        /// and a qualifier that is not a module go back to the generic body, which answers as MRI does.
        /// </summary>
        public void JitCore_QualifiedConstant1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def tq(x) = (x.call rescue [$!.class, $!.message])
class QA; C = :qa; def self.c = self::C; def m(k) = k::C; end
class QB < QA; C = :qb; end
class QC < QA; end
r = nil
400.times { |i| r = [QA.c, QB.c, QC.c, QA.new.m(i.odd? ? QA : QB)] }
p r
QC.const_set(:C, :qc)
QA.send(:remove_const, :C); QA.const_set(:C, :qa2)
p [QA.c, QB.c, QC.c]
p tq(-> { QA.new.m(5) }), tq(-> { QA.new.m(nil) })
QC.private_constant(:C)
p tq(-> { QC.c })
", @"
[:qa, :qb, :qa, :qa]
[:qa2, :qb, :qc]
[TypeError, ""5 is not a class/module""]
[TypeError, ""nil is not a class/module""]
[NameError, ""private constant QC::C referenced""]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 1, System.String.Format("methods specialized: {0} (expected 1)", specializedHere));
        }

        /// <summary>
        /// `v.class' and `self.class::C' in the typed body (JitRuntime.ClassOfValue): Kernel#class's answer for every kind of
        /// value, a singleton class left out; a BasicObject and a class with a `class' of its own go back to the generic body.
        /// </summary>
        public void JitCore_ClassCall1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def tq(x) = (x.call rescue [$!.class, $!.message])
class KC; C = :kc; def k(v) = v.class; def sc = self.class::C; end
class KD < KC; C = :kd; end
o, d = KC.new, KD.new
r = nil
400.times { |i| r = [o.k(i), o.k(1.5), o.k(nil), o.k(:s), o.k(d), o.sc, d.sc] }
p r
s = Object.new
def s.z = 1
p o.k(s), o.k(KC), tq(-> { o.k(BasicObject.new) })
class KD; def class; :mine; end; end
p o.k(d), tq(-> { d.sc })
", @"
[Integer, Float, NilClass, Symbol, KD, :kc, :kd]
Object
Class
[NoMethodError, ""undefined method 'class' for an instance of BasicObject""]
:mine
[TypeError, "":mine is not a class/module""]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected 2)", specializedHere));
        }

        /// <summary>
        /// Float instance variables the typed code stores raw (RubyInstanceData, "Float locations"): `@x op= f',
        /// `@x = f' and `o.x = f' hot, then everything generic reads, copies, replaces or refuses the raw value.
        /// </summary>
        // An Integer arm of an `if' whose other arm is not an Integer becomes an object where the two meet (Coerce): from
        // -100 to 999 the cached box (IR_JIT_CACHED_INTS), as the generic code gives it; its values, small or not, and
        // their identity are what CRuby's are, in method bodies and in an outlined loop.
        public void JitCore_IntArms1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def ci_arm(i) = ((i & 1) == 1 ? i * 3 - 200 : nil)
def ci_last(i)
  r = if i > 5 then i - 2000 end
  r
end
def ci_loop(n)
  s = 0
  x = 0
  last = nil
  while x < n
    last = (x % 3 == 0 ? x - 150 : nil)
    s += 1 if last
    x += 1
  end
  [s, last]
end
r = []
300.times { |i| r << ci_arm(i) << ci_last(i) }
p r.compact.size, r.last(6), ci_arm(-35), ci_arm(1001), ci_last(3)
p ci_loop(5000), ci_loop(2001), ci_loop(10)
p [ci_arm(7).equal?(ci_arm(7)), ci_arm(77).object_id == 31.object_id, ci_arm(999_999) + 1]
", @"
444
[691, -1703, nil, -1702, 697, -1701]
-305
2803
nil
[1667, nil]
[667, nil]
[4, -141]
[true, true, 2999798]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }

        // An `if', `unless', `case' or `c ? a : b' whose value nothing reads - a statement before the last, the last of a `while'
        // body or of an arm of one such - makes its arms for their effects only (IR_JIT_DISCARDED_ARMS): `s += 0.5 if c'
        // boxed the Float on every pass. Where the value is read - a method's last statement, an assignment, an argument,
        // a `break' value - it is the one CRuby gives.
        public void JitCore_DiscardedArms1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def da_last(i) = (i > 3 ? i * 1.5 : nil)
def da_last2(i)
  if i > 3 then i * 1.5 elsif i > 1 then i else nil end
end
def da_mid(i)
  s = 0.0
  s += 0.5 if i > 2
  t = 0
  t += 1 unless i > 5
  if i > 4 then s += 1.0 elsif i > 3 then t += 2 else nil end
  i > 1 ? s += 2.5 : t -= 1
  unless i > 6 then t += 10 else s -= 0.25 end
  x = (s += 1.0 if i > 0)
  y = if i > 7 then i * 2.0 end
  [s, t, x, y]
end
def da_nested(i)
  r = 0.0
  if i > 2
    r += 1.5 if i > 4
    if i > 6 then r += 0.125 end
  end
  r
end
def da_loop(n)
  s = 0.0
  c = 0
  i = 0
  while i < n
    s += 0.5 if (i & 3) == 0
    c += 1 unless (i & 1) == 0
    i += 1
    s -= 0.25 if i > n - 3
  end
  [s, c, i]
end
def da_break(n)
  i = 0
  r = while i < n
    i += 1
    break i * 0.5 if i > 7
  end
  [i, r]
end
def da_tail(i)
  j = i + 1
  if j > 3 then j * 0.5 else nil end
end
def da_tail2(i)
  j = i * 2
  j > 4 ? j * 0.25 : :small
end
def da_case(i)
  s = 0.0
  t = 0
  case i % 4
  when 0 then s += 0.5
  when 1 then t += 1
  when 2 then nil
  end
  case i when 5, 6 then s += 2.0 else t -= 1 end
  r = case i when 3 then 1.5 when 4 then 7 end
  [s, t, r]
end
def da_case_tail(i)
  j = i
  case j when 1 then 0.25 when 2 then :two end
end
def da_value_arg(i) = [(1.5 if i > 2), (2 unless i > 2), (i > 3 ? 0.25 : :sym)]
r = []
300.times { |i| r << da_last(i % 9) << da_last2(i % 9) << da_mid(i % 10) << da_nested(i % 8) << da_value_arg(i % 5) << da_tail(i % 6) << da_tail2(i % 4) << da_case(i % 8) << da_case_tail(i % 3) }
p r.last(16)
p (0..8).map { |i| da_case(i) }, (0..3).map { |i| da_case_tail(i) }
p (0..6).map { |i| [da_tail(i), da_tail2(i)] }, [1, 5].map { |v| w = v; w > 2 ? 1.5 : nil }
p (0..10).map { |i| da_mid(i) }
p (0..8).map { |i| da_nested(i) }
p da_loop(50000), da_loop(3), da_break(20), da_break(4)
q = []
200.times { |i| x = 0.0; x += 0.5 if i.even?; q << x if i > 196 }
p q
", @"
[[4.75, 0, 4.75, 16.0], 0.0, [1.5, nil, :sym], 2.5, :small, [0.0, -1, nil], 0.25, nil, 2, [4.75, 0, 4.75, 18.0], 0.0, [1.5, nil, 0.25], 3.0, 1.5, [0.0, -1, 1.5], :two]
[[0.5, -1, nil], [0.0, 0, nil], [0.0, -1, nil], [0.0, -1, 1.5], [0.5, -1, 7], [2.0, 1, nil], [2.0, 0, nil], [0.0, -1, nil], [0.5, -1, nil]]
[nil, 0.25, :two, nil]
[[nil, :small], [nil, :small], [nil, :small], [2.0, 1.5], [2.5, 2.0], [3.0, 2.5], [3.5, 3.0]]
[nil, 1.5]
[[0.0, 10, nil, nil], [1.0, 10, 1.0, nil], [3.5, 11, 3.5, nil], [4.0, 11, 4.0, nil], [4.0, 13, 4.0, nil], [5.0, 11, 5.0, nil], [5.0, 10, 5.0, nil], [4.75, 0, 4.75, nil], [4.75, 0, 4.75, 16.0], [4.75, 0, 4.75, 18.0], [4.75, 0, 4.75, 20.0]]
[0.0, 0.0, 0.0, 0.0, 0.0, 1.5, 1.5, 1.625, 1.625]
[6249.25, 25000, 50000]
[-0.25, 1, 3]
[8, 4.0]
[4, nil]
[0.0, 0.5, 0.0]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 8, System.String.Format("methods specialized: {0} (expected at least 8)", specializedHere));
        }

        // `i.is_a?(C)', `i.kind_of?(C)', `i.instance_of?(C)' and `C === i' of an Integer the body holds unboxed: the box a
        // type test takes (JitCompiler.BoxForTest, IR_JIT_TESTED_BOXES) answers as CRuby does, cold, hot, after Integer
        // includes a module, while it has an is_a? of its own and after String gets a === of its own.
        public void JitCore_TestedBoxes1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
module TbMark; end
class TbTests
  def isa(i) = i.is_a?(Integer)
  def kindof(i) = i.kind_of?(Comparable)
  def insof(i) = i.instance_of?(Integer)
  def marked(i) = i.is_a?(TbMark)
  def caseeq(i) = Integer === i
  def caseeq_s(i) = String === i
  def all(i) = [isa(i), kindof(i), insof(i), marked(i), caseeq(i), caseeq_s(i)]
end
t = TbTests.new
p t.all(1), t.all(5000)
r = nil
300.times { |i| r = t.all(i * 1000) }
p r, t.all(-3), t.all(2**40), t.all(nil)
class Integer; include TbMark; end
p t.all(7)
class Integer; def is_a?(m) = m == String; end
p t.all(8)
class Integer; remove_method :is_a?; end
def String.===(o) = o == 9
p t.all(9), t.all(10)
", @"
[true, true, true, false, true, false]
[true, true, true, false, true, false]
[true, true, true, false, true, false]
[true, true, true, false, true, false]
[true, true, true, false, true, false]
[false, false, false, false, false, false]
[true, true, true, true, true, false]
[false, true, true, false, true, false]
[true, true, true, true, true, true]
[true, true, true, true, true, false]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 6, System.String.Format("methods specialized: {0} (expected at least 6)", specializedHere));
        }

        // An element store of a typed body (RubyArray.JitReplaceElement, inlined, storing into an exact object[] without
        // the covariance check: IR_JIT_ARRAY_STORE): hot, then into an array whose storage does not start at its first
        // slot (after shift), a subclass with a []= of its own, a frozen array, an index past the end and one before the
        // start - what CRuby 4.0.10 does.
        public void JitCore_ArrayStore1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class AsStore
  def initialize(a); @a = a; end
  attr_accessor :a
  def swap(i, j); tmp = @a[i]; @a[i] = @a[j]; @a[j] = tmp; end
  def put(i, v); @a[i] = v; nil; end
end
class AsLoud < Array
  def []=(i, v); super(i, v * 10); end
end
s = AsStore.new((1..6).to_a)
3000.times { |n| s.swap(n % 6, (n * 5) % 6); s.put(n % 6, n) }
p s.a
s.a.shift
s.put(0, :first)
s.put(-1, :last)
p s.a
s.a = AsLoud.new([1, 2, 3])
s.swap(0, 2)
p s.a
s.a = [7, 8].freeze
p [(s.put(0, 1) rescue $!.class), s.a]
s.a = [1]
s.put(3, :grown)
p s.a, (s.put(-9, 0) rescue $!.class)
", @"
[2994, 2, 3, 2997, 2998, 2999]
[:first, 3, 2997, 2998, :last]
[30, 2, 10]
[FrozenError, [7, 8]]
[1, nil, nil, :grown]
IndexError
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 2, System.String.Format("methods specialized: {0} (expected at least 2)", specializedHere));
        }

        // A typed body's Integer narrowing inlined (JitRuntime.AddInt, SubInt, MulInt, DemoteToInt, NarrowLong:
        // IR_JIT_INLINE_NARROW): sums, differences, products, decrements, stores and returns that cross the Int32 range
        // after the methods ran hot deopt where the calls did, and give what CRuby 4.0.10 gives.
        public void JitCore_InlineNarrow1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"

def t(label)
  print label.ljust(64), ' => '
  begin
    v = yield
    puts ""#{v.inspect} (#{v.class})""
  rescue Exception => e
    puts ""#{e.class}: #{e.message}""
  end
end

N = 3000
MAX = 2**31 - 1
MIN = -2**31

class Nar
  def initialize; @count = 0; @v = Array.new(4, 0); end
  attr_reader :count
  def dec(n); n1 = n - 1; take(n1); end
  def inc(n); n1 = n + 1; take(n1); end
  def mul(a, b); c = a * b; take(c); end
  def take(x) = x
  def sum3(a, b, c) = a + b + c
  def bump(k) = (@count += k)
  def store(i, x); @v[i] = x - 1; @v[i]; end
  def countdown(n)
    r = []
    n1 = n - 1
    n1.downto(n - 3) { |i| r << i - 1 }
    r
  end
  def loop_sum(n, step)
    s = 0
    i = 0
    while i < n
      s += step
      i += 1
    end
    s
  end
  def deep(n)
    return n if n <= 0
    m = n - 1
    deep(m) + 1
  end
end

o = Nar.new
N.times do |k|
  o.dec(k); o.inc(k); o.mul(k, 3); o.sum3(k, 1, 2); o.bump(1); o.store(k % 4, k)
  o.countdown(k % 50 + 3); o.loop_sum(10, k); o.deep(k % 20)
end

t('n - 1 at Int32 min') { [o.dec(MIN), o.dec(MIN + 1), o.dec(0)] }
t('n + 1 at Int32 max') { [o.inc(MAX), o.inc(MAX - 1), o.inc(-1)] }
t('a product past Int32 and past Int64') { [o.mul(MAX, 2), o.mul(65_536, 65_536), o.mul(2**62, 4), o.mul(-MAX, MAX)] }
t('a sum of three past Int32') { [o.sum3(MAX, 1, 1), o.sum3(MIN, -1, 0), o.sum3(2**62, 2**62, 2**62)] }
t('an ivar counter stepping past Int32') { o.bump(MAX); [o.count, o.bump(MAX), o.bump(-2 * MAX)] }
t('an element store of a value past Int32') { [o.store(0, MIN), o.store(1, 2**63), o.store(2, 7)] }
t('downto around the Int32 limits') { [o.countdown(MIN + 2), o.countdown(MAX), o.countdown(5)] }
t('a loop summing past Int32 and Int64') { [o.loop_sum(4, MAX), o.loop_sum(3, 2**62), o.loop_sum(5, 7)] }
t('recursion handing on a decrement') { [o.deep(25), o.deep(-3)] }
t('identities and classes after the boundary') {
  a = o.inc(MAX)
  b = o.dec(MIN)
  [a.class, b.class, a == 2**31, b == -2**31 - 1, o.inc(5).equal?(6), o.dec(MAX + 1).equal?(MAX), { o.inc(1) => :k }[2]]
}
t('hot again after deopting') { r = 0; N.times { |k| r += o.dec(k) + o.inc(k) }; r }
", @"
n - 1 at Int32 min                                               => [-2147483649, -2147483648, -1] (Array)
n + 1 at Int32 max                                               => [2147483648, 2147483647, 0] (Array)
a product past Int32 and past Int64                              => [4294967294, 4294967296, 18446744073709551616, -4611686014132420609] (Array)
a sum of three past Int32                                        => [2147483649, -2147483649, 13835058055282163712] (Array)
an ivar counter stepping past Int32                              => [2147486647, 4294970294, 3000] (Array)
an element store of a value past Int32                           => [-2147483649, 9223372036854775807, 6] (Array)
downto around the Int32 limits                                   => [[-2147483648, -2147483649, -2147483650], [2147483645, 2147483644, 2147483643], [3, 2, 1]] (Array)
a loop summing past Int32 and Int64                              => [8589934588, 13835058055282163712, 35] (Array)
recursion handing on a decrement                                 => [25, -3] (Array)
identities and classes after the boundary                        => [Integer, Integer, true, true, true, true, :k] (Array)
hot again after deopting                                         => 8997000 (Integer)
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 5, System.String.Format("methods specialized: {0} (expected at least 5)", specializedHere));
        }

        public void JitCore_FloatIVars1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class FiObj
  attr_accessor :v
  def initialize = (@x = 0.0; @v = 0.5)
  def add(d) = (@x += d)
  def put(d) = (@x = d * 1.0)
  def get = @x + 0.0
  def x = @x
end
def fi_attr(o, d) = (o.v = o.v * d)
o = FiObj.new
200.times { |i| o.put(i * 0.5); o.add(0.25); o.get; fi_attr(o, 1.0) }
o.put(2.5); fi_attr(o, 2.0)
p [o.x, o.v, o.instance_variable_get(:@x), o.instance_variables, o.x.equal?(o.x), o.x.object_id == o.x.object_id]
d = o.dup; d.add(1.0); fi_attr(d, 2.0)
p [o.x, o.v, d.x, d.v]
p Marshal.load(Marshal.dump(o)).x
o.put(-0.0); p [o.x, 1 / o.x]
o.instance_variable_set(:@x, nil); p((o.add(1.0) rescue $!.class))
o.instance_variable_set(:@x, 2); p [o.add(0.5), o.get]
o.put(1.5); p o.remove_instance_variable(:@x), o.instance_variables
o.put(3.5); o.freeze
p [(o.put(1.0) rescue $!.class), (o.add(1.0) rescue $!.class), (fi_attr(o, 3.0) rescue $!.class), o.x, o.v]
", @"
[2.5, 1.0, 2.5, [:@x, :@v], true, true]
[2.5, 1.0, 3.5, 2.0]
2.5
[-0.0, -Infinity]
NoMethodError
[2.5, 2.5]
1.5
[:@v]
[FrozenError, FrozenError, FrozenError, 3.5, 1.0]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 4, System.String.Format("methods specialized: {0} (expected at least 4)", specializedHere));
        }

        // A Float CRuby holds as an immediate has the object_id its value gives (RubyUtils.TryGetFlonumId): the
        // same for every Float of that value, where an id per box differed between two reads of one variable
        // that typed code had stored raw. Outside the flonum range (-0.0, 1.0e308) it stays per object.
        public void FloatObjectId1() {
            TestOutput(@"
p 1.5.object_id, 0.0.object_id, (-1.5).object_id
a = 1.5; b = 0.5 * 3
p a.object_id == b.object_id, (-0.0).object_id == (-0.0).object_id, 1.0e308.object_id == 1.0e308.object_id
x = 1.0e308; p x.object_id == x.object_id
", @"
-18014398509481982
-9223372036854775806
-18014398509481978
true
false
false
true
");
        }

        // A `raise' (or `fail') in a typed body is a deopt (JitCompiler.EmitRaise): the generic body runs again and
        // raises, so the exception, its backtrace (with the frame of a caller that binds the method) and the held-back
        // write before it are the generic body's; a class with a `raise' of its own that returns goes on. Expected
        // output from CRuby 4.0.
        public void JitCore_RaiseDeopt1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class RdTable
  attr_reader :n
  def initialize = (@t = { 1 => 10 }; @n = 0)
  def find(i)
    t = @t[i]
    raise IndexError, 'no ' + i.to_s unless t
    t
  end
  def q(i) = find(i)
  def bump(i)
    @n = @n + 1
    fail ArgumentError if i < 0
    @n
  end
end
class RdOwn < RdTable
  def raise(*a) = nil
end
o = RdTable.new
out = []
200.times do |k|
  miss = k == 0 || k == 60 || k == 130
  begin
    out << o.q(miss ? 2 : 1) unless miss
    o.q(2) if miss
  rescue IndexError => e
    out << [k, e.message, e.backtrace.size > 2, e.backtrace[0][/:(\d+):/, 1].to_i, e.backtrace[1][/'(.*)'/, 1]]
  end
  begin
    o.bump(miss ? -1 : 1)
  rescue ArgumentError => e
    out << [k, e.class, o.n]
  end
end
p out.reject { |x| x == 10 }
own = RdOwn.new
p (1..100).map { |i| own.find(i % 50 == 0 ? 2 : 1) }.uniq
", @"
[[0, ""no 2"", true, 7, ""RdTable#q""], [0, ArgumentError, 1], [60, ""no 2"", true, 7, ""RdTable#q""], [60, ArgumentError, 61], [130, ""no 2"", true, 7, ""RdTable#q""], [130, ArgumentError, 131]]
[10, nil]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected at least 3)", specializedHere));
        }

        /// <summary>
        /// A yield without a block from a typed body (JitCompiler.EmitYield): the LocalJumpError's backtrace has the yielder's
        /// frame, at the yield's line, as CRuby's does. Its frame is found by the helper the body calls on that line, which the
        /// ReadyToRun host inlined until JitYields.ReuseBfcForYield kept it out of line.
        /// </summary>
        public void JitYield_NoBlockBacktrace1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class JyBt
  def y1(x)
    yield x
  end
end
o = JyBt.new
300.times { o.y1(1) { |v| v } }
begin
  o.y1(1)
rescue LocalJumpError => e
  p e.message, e.backtrace.first(2).map { |l| l =~ /:(\d+):in '([^']*)'/ && [$1.to_i, $2] }
end
", @"
""no block given (yield)""
[[4, ""JyBt#y1""], [10, ""<main>""]]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 1, System.String.Format("methods specialized: {0} (expected at least 1)", specializedHere));
        }

        /// <summary>
        /// A typed body that yields enters its light frame with a safe point (RubyOps.EnterLightMethod), after the entry's guards:
        /// a signal handler that runs there and redefines Integer#+ must leave the body's first statements using the new one, as
        /// in CRuby, where a handler that has run (here: $jy_done read true before the addition) is seen by the addition. The
        /// signal lands at some safe point of the loop, so a body without the check at its first statement failed this about
        /// one run in four; a correct one never does.
        /// </summary>
        public void JitYield_SignalAtEntry1() {
            if (System.Environment.OSVersion.Platform == System.PlatformID.Win32NT) { return; }
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class JySig
  def y(x)
    d = $jy_done
    n = x + 1
    yield d, n
  end
end
o = JySig.new
$jy_done = false
3000.times { o.y(1) { |d, v| v } }
trap(:USR1) { w = $VERBOSE; $VERBOSE = nil; class Integer; def +(o) = 99; end; $VERBOSE = w; $jy_done = true }
bad = nil
seen = 0
Thread.new { sleep 0.05; Process.kill(:USR1, Process.pid) }
while seen < 4
  o.y(1) { |d, v| bad = [d, v] if d && v != 99; seen += 1 if d }
end
p bad, 1 + 1
", @"
nil
99
");
            // JySig#y (the warm-up, before the signal) is the only method this test can specialize
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 1, System.String.Format("methods specialized: {0} (expected at least 1)", specializedHere));
        }

        /// <summary>
        /// A call on another receiver made through its site on a class miss (JitCompiler.EmitReceiverSiteCall): `x = o.m(...)'
        /// that is itself the body's value has no next statement to resume at with a value x cannot hold, so it is not taken as
        /// a site call (it returned 0, x's default, for m's String); and a construction that is not the value of a method with
        /// optional parameters, which no body that resumes is compiled for, is turned down by the screen.
        /// </summary>
        public void JitCore_ReceiverSiteReview1() {
            TestOutput(@"
class RsC
  def m(a) = (@k = a; a + 1)
end
class RsD
  def m(a) = ""s#{a}""
end
class RsPt
  attr_reader :y
  def initialize(a) = @y = a
end
def rs_f(o) = (_x = o.m(1))
def rs_g(o, n)
  y = n
  _x = o.m(y)
end
def rs_k(o, c)
  if c
    _x = o.m(2)
  else
    0
  end
end
def rs_opt(a, b = 1)
  x = RsPt.new(a)
  x.y + b
end
c = RsC.new
300.times { |i| rs_f(c); rs_g(c, i); rs_k(c, true); rs_opt(i) }
p [rs_f(RsD.new), rs_g(RsD.new, 3), rs_k(RsD.new, true), rs_k(RsD.new, false)]
p [rs_f(c), rs_g(c, 3), rs_k(c, true), rs_opt(4), rs_opt(4, 2)]
", @"
[""s1"", ""s3"", ""s2"", 0]
[2, 4, 3, 5, 6]
");
        }

        /// <summary>
        /// `@x = ...' in a typed body run in a non-main Ractor, self a class or a String: the cached store of an IRubyObject that
        /// is not a RubyObject skipped RactorIsolation's check (the class's variable was set), and after a call that may run Ruby
        /// code (JitRuntime.SetIVarAfterCall) a deopt made the call, and the construction, again.
        /// </summary>
        public void JitCore_RactorIVarStore1() {
            TestOutput(RactorPrologue + @"
Ractor.new { 1 }.value
class RiProbe
  def initialize(log = nil) = (log << 1 if log)
end
class RiHolder
  def self.mk = 1
  def self.store = @x = RiProbe.new
  def self.store_inlined = @x = mk
end
class String
  def ri_stash(log) = @x = RiProbe.new(log)
end
300.times { RiHolder.store; RiHolder.store_inlined; (+'a').ri_stash([]) }
RiHolder.instance_variable_set(:@x, :sentinel)
p Ractor.new {
  r = [:store, :store_inlined].map { |m| begin; RiHolder.send(m); :stored; rescue Ractor::IsolationError => e; e.message; end }
  log = []
  s = +'b'
  s.ri_stash(log)
  r << log << s.instance_variable_get(:@x).class
}.value
p RiHolder.instance_variable_get(:@x)
p RiHolder.store.class, RiHolder.instance_variable_get(:@x).class
", @"
[""can not set instance variables of classes/modules by non-main Ractors"", ""can not set instance variables of classes/modules by non-main Ractors"", [1], RiProbe]
:sentinel
RiProbe
RiProbe
");
        }
        /// <summary>
        /// A typed body's call through its site with a scope of its locals (JitSelfCallSite.InvokeFull: the body's value, here
        /// instance_eval through an alias): an eval's "(eval at file:line)" names the line of the call, as CRuby does, not the
        /// line of the typed body's own caller, which the frame records alone named.
        /// </summary>
        public void JitCore_SiteCallEvalLabel1() {
            TestOutput(@"
class ElC
  def m(a) = (@k = a; a + 1)
end
class ElIE; alias m instance_eval; end
class ElP
  def go(o, a)
    x = 10
    x += 1
    o.m(a)
  end
end
pr = ElP.new
c = ElC.new
k = 0
300.times { k += 1; pr.go(c, k.odd? ? 3 : 's') rescue nil }
p pr.go(ElIE.new, ""__FILE__.sub(/^.*:/, '')""), pr.go(ElIE.new, '[x, a.size]'), pr.go(c, 1)
", @"
""10)""
[11, 11]
2
");
        }
        /// <summary>
        /// A typed body that cannot resume (an optional parameter) whose value is a call through its site that asks for the
        /// caller's scope (instance_eval of a string, through an alias): the scope the site makes has no block, so the body is
        /// entered only for calls without one; a call with a block, which `yield' and block_given? in the string see, runs the
        /// generic body. The typed body raised LocalJumpError and answered false.
        /// </summary>
        public void JitCore_SiteCallBlock1() {
            TestOutput(@"
class SbC
  def m(a) = (@k = a; a)
end
class SbIE; alias m instance_eval; end
class SbP
  attr_writer :o
  def go(c, d = 0) = @o.m(c)
end
pr = SbP.new
pr.o = SbC.new
300.times { |i| pr.go(i.to_s, 0) }
pr.o = SbIE.new
# (the warning that go may ignore its block, which the string reads)
verbose, $VERBOSE = $VERBOSE, nil
p((pr.go('yield + 1', 0) { 41 } rescue $!.class))
p((pr.go('block_given?', 0) { 41 } rescue $!.class))
$VERBOSE = verbose
p pr.go('block_given?', 0), pr.go('self.class', 0)
", @"
42
true
false
SbIE
");
        }
        /// <summary>
        /// `j = o.m(j)' in the block of an iterator a typed body runs inline, j being the block's parameter: on a class miss
        /// whose m returned what j's type cannot hold, the value was kept for the resume at the next statement, which the
        /// iterator's next iteration came to after binding j again, so the resume put the old value back (go gave 1.5). Such a
        /// call deopts on a miss instead.
        /// </summary>
        public void JitCore_SiteCallIterParameter1() {
            TestOutput(@"
class KpC; def m(a) = (@k = a; 0); end
class KpF; def m(a) = 1.5; end
class KpP
  def go(o)
    t = 0
    2.times { |j| t += j; j = o.m(j) }
    t
  end
  def go2(o)
    t = 0
    3.times do |j|
      j = o.m(j)
      t += j
    end
    t
  end
end
pr = KpP.new; c = KpC.new
300.times { pr.go(c); pr.go2(c) }
p pr.go(KpF.new), pr.go2(KpF.new), pr.go(c), pr.go2(c)
", @"
1
4.5
1
0
");
        }

        /// <summary>
        /// `when b..' and `when ..e' / `when ...e' with Integer bounds in a typed body: an endless range asks only
        /// `b &lt;=&gt; v', a beginless one only the subject's own `v &lt;=&gt; e' - so it is answered for Integers and Floats, and
        /// any other subject, or a redefined Integer#&lt;=&gt;, goes back to the generic code.
        /// </summary>
        public void JitCore_CaseOpenRange1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
class OrGrade
  LIMIT = 1000
  def any(v)
    case v
    when ...0 then :negative
    when 0..9 then :digit
    when LIMIT.. then :big
    else :other
    end
  end
  def int(v)
    case v
    when ..-1 then :negative
    when 500.. then :big
    else :small
    end
  end
  def flt(x)
    case x
    when ...0 then :negative
    when 1000.. then :big
    else :middle
    end
  end
  def endless(v)
    case v
    when 5.. then :five_up
    when String then :str
    else :other
    end
  end
end
g = OrGrade.new
mix = [3, 50, 2000, 'x', :s, nil, [1], { a: 1 }, true, 2.5, -7.5]
300.times { |i| g.any(mix[i % mix.size]); g.endless(mix[i % mix.size]); g.int(i - 100); g.flt(i * 7.5 - 100.0) }
edges = [-2**70, -1, 0, 9, 10, 999, 1000, 2**31, 2**70, -0.5, -0.0, 9.5, 1e30, -1e30, 0.0 / 0.0, 3r]
p edges.map { |v| g.any(v) }
p edges.map { |v| g.int(v) }
p edges.map { |v| g.flt(v) }
p (mix + edges).map { |v| g.endless(v) }
p mix.map { |v| [g.any(v), g.int(v), g.flt(v)] }
seen = []
200.times do |i|
  class Integer; alias_method :or_cmp, :<=>; def <=>(o) = (o == 77 ? -1 : or_cmp(o)); end if i == 100
  seen << [g.any(77), g.int(77), g.endless(3)]
end
p seen.uniq
", @"
[:negative, :negative, :digit, :digit, :other, :other, :big, :big, :big, :negative, :digit, :other, :big, :negative, :other, :digit]
[:negative, :negative, :small, :small, :small, :big, :big, :big, :big, :small, :small, :small, :big, :negative, :small, :small]
[:negative, :negative, :middle, :middle, :middle, :middle, :big, :big, :big, :negative, :middle, :middle, :big, :negative, :middle, :middle]
[:other, :five_up, :five_up, :str, :other, :other, :other, :other, :other, :other, :other, :other, :other, :other, :five_up, :five_up, :five_up, :five_up, :five_up, :five_up, :other, :other, :five_up, :five_up, :other, :other, :other]
[[:digit, :small, :middle], [:other, :small, :middle], [:big, :big, :big], [:other, :small, :middle], [:other, :small, :middle], [:other, :small, :middle], [:other, :small, :middle], [:other, :small, :middle], [:other, :small, :middle], [:digit, :small, :middle], [:negative, :negative, :negative]]
[[:other, :small, :other], [:big, :big, :other]]
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 4, System.String.Format("methods specialized: {0} (expected at least 4)", specializedHere));
        }

        /// <summary>
        /// ObjectSpace._id2ref turns every kind of id back into its object, as MRI's id2ref does: Integers (2n + 1),
        /// flonums, Symbols (low byte 0x0c), and any other object asked for its id (multiples of 8, looked up in the
        /// runtime's weak table). Ids it never gave out raise RangeError with MRI's messages.
        /// </summary>
        public void ObjectSpace_Id2RefRoundTrip1() {
            TestOutput(@"
Warning[:deprecated] = false
o = Object.new
p o.object_id % 8
[:a.object_id + 256, o.object_id + 1000, 2**80].each do |i|
  begin
    ObjectSpace._id2ref(i)
  rescue RangeError => e
    puts e.message.sub(/\A\d+ /, ""N "").sub(/0x\h+/, ""0x.."")
  end
end
s = ""str""
big = 2**70
[1, -1, 2**40, nil, :a, :""dyn#{1}"", 1.5, 0.0, o, s, big].each do |x|
  p ObjectSpace._id2ref(x.object_id).equal?(x) || ObjectSpace._id2ref(x.object_id) == x
end
", @"
0
0x.. is not a symbol id value
N is not an id value
N is not an id value
true
true
true
true
true
true
true
true
true
true
true
");
        }

        /// <summary>
        /// A yield without a block evaluates its arguments first and then raises LocalJumpError, as CRuby does (vm_invoke_block
        /// finds no block after the arguments are on the stack): their effects come first, and an error in one is the one
        /// raised. Plain, splat and keyword arguments, `**h', a yield in a block and in eval (YieldCall), and a typed body
        /// (JitCompiler.EmitYield). The BlockParam, which raises, was made before the arguments.
        /// </summary>
        public void Yield_ArgumentsBeforeNoBlock1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
$log = []
def t(label)
  r = begin; yield; rescue => e; e.class; end
  puts ""#{label}: #{r} #{$log.inspect}""
  $log = []
end
def note(x) = ($log << x; x)
class YaArgs
  def plain(a) = yield(note(:a), a + 1)
  def splat(a) = yield(*note(a))
  def kw(a) = yield(note(:k), k: a + 1)
  def kwsplat(h) = yield(note(:x), **note(h))
  def inblock(a) = [1].each { yield(note(:b), a + 1) }
  def ineval(a) = eval(""yield(note(:e), a + 1)"")
  def typed(x)
    yield((@c = x), x * 2)
  end
  attr_reader :c
end
o = YaArgs.new
300.times { o.typed(1) { } }
t('plain nil') { o.plain(nil) }
t('plain 1') { o.plain(1) }
t('splat') { o.splat([1, 2]) }
t('kw nil') { o.kw(nil) }
t('kwsplat') { o.kwsplat({z: 1}) }
t('inblock nil') { o.inblock(nil) }
t('inblock 1') { o.inblock(1) }
t('eval') { o.ineval(1) }
t('typed') { o.typed(7) }
p o.c
", @"
plain nil: NoMethodError [:a]
plain 1: LocalJumpError [:a]
splat: LocalJumpError [[1, 2]]
kw nil: NoMethodError [:k]
kwsplat: LocalJumpError [:x, {z: 1}]
inblock nil: NoMethodError [:b]
inblock 1: LocalJumpError [:b]
eval: LocalJumpError [:e]
typed: LocalJumpError []
7
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 1, System.String.Format("methods specialized: {0} (expected at least 1)", specializedHere));
        }

        /// <summary>
        /// Attribute reads and writes through a chain of attr_reader reads in a typed body (IR_JIT_ATTR_CHAINS): red-black
        /// tree rotations' `x.parent.left = y', sampled through the reader before them or, where the profile saw only nil,
        /// bound to the accessor every class agrees on; then a nil link, another class, a singleton reader, a frozen link and
        /// method_missing, which must deopt or raise as CRuby does (Util/jit-attr-chain-matrix.rb has the redefinitions).
        /// </summary>
        public void JitCore_AttrChains1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def t(label)
  print label.ljust(64), ' => '
  begin
    v = yield
    puts ""#{v.inspect} (#{v.class})""
  rescue Exception => e
    puts ""#{e.class}: #{e.message.sub(/ for an instance of .*| for #<.*/, '')}""
  end
end

N = 2000

class CNode
  attr_accessor :parent, :left, :right, :color, :key
  def initialize(key, color = :red); @key = key; @color = color; @parent = nil; @left = nil; @right = nil; end
  def inspect = ""N#{@key}""
end

class Ops
  def grand_color(x) = x.parent.parent.color
  def parent_color(x) = x.parent.color
  def paint_parent(x, c); x.parent.color = c; x.parent.color; end
  def link_left(x, y); x.parent.left = y; y; end
  def deep(x) = x.parent.left.key
  def relink(x, y); x.left.parent = y if x.left; x.left && x.left.parent; end
  def uncle(x)
    if x.parent.equal?(x.parent.parent.left)
      x.parent.parent.right
    else
      x.parent.parent.left
    end
  end
  def rotate_left(root, x)
    y = x.right
    x.right = y.left
    y.left.parent = x if y.left
    y.parent = x.parent
    if x.parent
      if x.equal?(x.parent.left)
        x.parent.left = y
      else
        x.parent.right = y
      end
    else
      root = y
    end
    y.left = x
    x.parent = y
    root
  end
end

def family
  g = CNode.new(1, :black); p = CNode.new(2); u = CNode.new(3, :black); c = CNode.new(4)
  g.left = p; g.right = u; p.parent = g; u.parent = g; p.left = c; c.parent = p
  [g, p, u, c]
end

o = Ops.new
N.times do |k|
  _g, _p, _u, c = family
  o.grand_color(c); o.parent_color(c); o.paint_parent(c, k.even? ? :red : :black); o.link_left(c, CNode.new(k))
  o.deep(c); o.uncle(c); r = CNode.new(k); r.left = CNode.new(-k) if k % 3 == 1; o.relink(r, c)
  a = CNode.new(10, :black); b = CNode.new(20); d = CNode.new(15)
  a.right = b; b.parent = a; b.left = d; d.parent = b
  o.rotate_left(a, a)
end

t('reads through two and three readers, hot') { _g, _p, _u, c = family; [o.grand_color(c), o.parent_color(c), o.deep(c), o.uncle(c)] }
t('a write through a reader') { _g, p, _u, c = family; [o.paint_parent(c, :black), p.color, o.link_left(c, :z), p.left] }
t('a rotation, then the tree') {
  a = CNode.new(10, :black); b = CNode.new(20); d = CNode.new(15)
  a.right = b; b.parent = a; b.left = d; d.parent = b
  root = o.rotate_left(a, a)
  [root, root.left, root.left.right, d.parent, a.parent, root.parent]
}
t('a rotation below a parent, left and right side') {
  top = CNode.new(0, :black); a = CNode.new(10); b = CNode.new(20)
  top.right = a; a.parent = top; a.right = b; b.parent = a
  r1 = o.rotate_left(top, a)
  top2 = CNode.new(30, :black); a2 = CNode.new(10); b2 = CNode.new(20)
  top2.left = a2; a2.parent = top2; a2.right = b2; b2.parent = a2
  r2 = o.rotate_left(top2, a2)
  [r1, top.right, b.left, r2, top2.left, b2.parent]
}
t('a chain the profile saw only nil in, then nodes and others') {
  # the compiled store on a node first, before the classes below move the method version (an Up's `parent=' is no
  # accessor: once it is defined, relink is compiled again only without the unsampled store)
  a = CNode.new(1); a.left = CNode.new(2)
  r = [o.relink(a, :n), a.left.parent, o.relink(a, :n2)]
  Object.const_set(:Up, Class.new { attr_reader :up; def parent=(v); @up = v; end; def parent = [:up, @up] })
  u = CNode.new(3); u.left = Up.new; w = CNode.new(4); w.left = Struct.new(:parent).new(0)
  r + [o.relink(u, :m), u.left.up, o.relink(w, :s), o.relink(CNode.new(5), :none)]
}
t('a nil link in the chain') { c = CNode.new(9); [(o.parent_color(c) rescue $!.class), (o.paint_parent(c, :x) rescue $!.class), (o.grand_color(c) rescue $!.class)] }
t('an object of another class in the chain') {
  s = Struct.new(:parent, :color, :left, :key).new(nil, :struct, nil, 7)
  c = CNode.new(5); c.parent = s
  [o.parent_color(c), o.paint_parent(c, :blue), s.color, o.link_left(c, :q), s.left]
}
t('a link that is not a node at all') { c = CNode.new(5); c.parent = 42; [(o.parent_color(c) rescue $!.class), (o.paint_parent(c, :x) rescue $!.class)] }
t('a singleton reader on one link') {
  _g, p, _u, c = family
  def p.color = :singleton
  [o.parent_color(c), o.grand_color(c)]
}
t('a frozen link') { _g, p, _u, c = family; p.freeze; [(o.paint_parent(c, :x) rescue $!.class), p.color] }
t('method_missing on a link') {
  mm = Class.new { def method_missing(n, *a) = [:mm, n, *a]; def respond_to_missing?(*) = true }.new
  c = CNode.new(5); c.parent = mm
  [o.parent_color(c), o.paint_parent(c, :w)]
}
t('hot again after the redefinitions') {
  r = nil
  N.times { _g, _p, _u, c = family; r = [o.grand_color(c), o.parent_color(c), o.deep(c)] }
  r
}
", @"
reads through two and three readers, hot                         => [:black, :red, 4, N3] (Array)
a write through a reader                                         => [:black, :black, :z, :z] (Array)
a rotation, then the tree                                        => [N20, N10, N15, N10, N20, nil] (Array)
a rotation below a parent, left and right side                   => [N0, N20, N10, N30, N20, N30] (Array)
a chain the profile saw only nil in, then nodes and others       => [:n, :n, :n2, [:up, :m], :m, :s, nil] (Array)
a nil link in the chain                                          => [NoMethodError, NoMethodError, NoMethodError] (Array)
an object of another class in the chain                          => [:struct, :blue, :blue, :q, :q] (Array)
a link that is not a node at all                                 => [NoMethodError, NoMethodError] (Array)
a singleton reader on one link                                   => [:singleton, :black] (Array)
a frozen link                                                    => [FrozenError, :red] (Array)
method_missing on a link                                         => [[:mm, :color], [:mm, :color]] (Array)
hot again after the redefinitions                                => [:black, :red, 4] (Array)
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 5, System.String.Format("methods specialized: {0} (expected at least 5)", specializedHere));
        }
        /// <summary>
        /// Self calls of a method with no typed body to bind, made through their site at the end of a statement of a body that
        /// resumes (IR_JIT_SELF_SITES), with what CD's RedBlackTree#put needs around them (IR_JIT_CHAIN_OBJECTS): identity on
        /// a chain of readers and on a local nothing samples, and its attribute reads after the first effect. The callee
        /// recurses into the caller, raises, throws, writes what the caller reads next and returns a value the caller drops
        /// (Util/jit-self-site-matrix.rb has the rows that redefine methods, which warn under -w).
        /// </summary>
        public void JitCore_SelfSites1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def t(label)
  print label.ljust(64), ' => '
  begin
    v = yield
    puts ""#{v.inspect} (#{v.class})""
  rescue Exception => e
    puts ""#{e.class}: #{e.message.sub(/ for an instance of .*| for #<.*/, '')}""
  end
end

N = 2000

class SNode
  attr_accessor :parent, :left, :right, :color, :num
  def initialize(num, color = :red); @num = num; @color = color; @parent = nil; @left = nil; @right = nil; end
  def inspect = ""S#{@num}""
end

class Ins
  attr_reader :node, :fresh
  def initialize(node, fresh); @node = node; @fresh = fresh; end
end

# What STree#odd does when it logs, chosen by $mode, which (unlike a redefinition of odd) moves no method version:
# the compiled put that called odd is still the one running when odd returns.
$mode = nil
module Hook
  def self.run(tree, k)
    case $mode
    when :raise then raise ArgumentError, ""from odd""
    when :throw then throw :out, [:thrown, k]
    when :count then tree.instance_variable_set(:@count, 1000)
    when :root then tree.instance_variable_set(:@root, SNode.new(:other, :red))
    end
  end
end

# the tree's log: what odd appends to it runs the hook, which keeps odd itself a method the screen takes
class Log < Array
  def initialize(tree); super(); @tree = tree; end
  def <<(x)
    Hook.run(@tree, x[1]) if x.is_a?(Array) && x[0] == :odd
    super
  end
end

class STree
  attr_reader :root, :log
  def initialize; @root = nil; @log = Log.new(self); @count = 0; end

  def note(x) = (@log << x)
  def note2(a, b) = (@log << [a, b])
  def bump = (@count += 1)
  def count = @count

  # cold: called on a rare branch, so it has no typed body when the callers compile and is called through its site;
  # it calls put again for a num below -5 (recursion through the site)
  def odd(k)
    @log << [:odd, k]
    put(-k) if k < -5
    :odd
  end
  def odd2(k) = [:odd2, k]

  def insert(k)
    y = nil
    x = @root
    while x
      y = x
      x = k < x.num ? x.left : x.right
    end
    z = SNode.new(k)
    z.parent = y
    if y.nil?
      @root = z
    elsif k < y.num
      y.left = z
    else
      y.right = z
    end
    Ins.new(z, true)
  end

  # the shape of CD's put: a self call that binds, reads through chains, identity on them, a self call through its site
  def put(k)
    ins = insert(k)
    return nil unless ins.fresh
    x = ins.node
    while !x.equal?(@root) && x.parent.color == :red
      if x.parent.equal?(x.parent.parent && x.parent.parent.left)
        note(x.num)
        x.parent.color = :black
        x = x.parent
      else
        note2(x.num, x.parent.num)
        x.parent.color = :black
        x = x.parent
      end
    end
    @root.color = :black
    odd(k) if k < 0
    bump
    x.num
  end

  # the call through the site is the body's value
  def last(k) = (k < 0 ? odd2(k) : k)

  def down(n)
    return 0 if n == 0
    r = again(n - 1)
    r + 1
  end
  def again(n) = down(n)
end

# the methods hot again, under what the classes are now: a redefinition sends the compiled bodies back to profiling
def heat
  s = STree.new
  N.times { |k| s.put((k % 300 == 7) ? -(k % 5) - 1 : (k * 7919) % 1000); s.last(k) }
  s.down(3)
  nil
end

# a row for each $mode: put hot, then put(-1) runs odd in that mode
def mode_row(mode)
  heat
  s = STree.new; s.put(5); s.put(3)
  $mode = mode
  r = begin
    catch(:out) { s.put(-1) }
  rescue Exception => e
    [e.class, e.message.sub(/ for an instance of .*| for #<.*/, '')]
  end
  $mode = nil
  [r, s.count, s.root.color, s.log.last, (s.put(-4) rescue $!.class), s.count]
end

# identity and reads on chains in methods of their own, warmed on nodes and then given nil, an Integer and an object
# whose `left' is a private reader (defined here, before the warm-up: a private method is left out of the accessor
# agreement, and the read's class check meets it)
class PrivLeft
  attr_accessor :num
  def initialize = (@num = 50; @left = :hidden)
  private attr_reader :left
end
class Probe
  def same_up(a, b) = a.parent.equal?(b)
  def grand_same(a) = a.parent.equal?(a.parent.parent.left)
  def lefty(n) = n.parent.parent.left
end
PROBE = Probe.new
def probe_family
  a = SNode.new(1); a.parent = SNode.new(2); a.parent.parent = SNode.new(3); a.parent.parent.left = a.parent
  a
end
# the probes hot again: the rows between the warm-up and theirs move the method version, which sends a compiled Probe
# method back to profiling (it would meet its row generic)
def warm_probes = N.times { a = probe_family; PROBE.same_up(a, a.parent); PROBE.grand_same(a); PROBE.lefty(a) }
warm_probes

tree = STree.new
N.times { |k| num = (k % 300 == 7) ? -(k % 5) - 1 : (k * 7919) % 1000; tree.put(num); tree.last(num) }
tree.down(3)

t('the tree after the hot loop') { [tree.root, tree.count, tree.log.size, tree.root.color] }
t('put, a fresh num and an old one') { s = STree.new; [s.put(5), s.put(3), s.put(3), s.put(8), s.put(-1), s.put(-2), s.log, s.count] }
t('recursion through the site: put, odd, put') { s = STree.new; s.put(5); [s.put(-7), s.put(-9), s.log, s.count] }
t('the value of a call through its site is the body\'s') { s = STree.new; [s.last(-3), s.last(4), s.log] }
t('recursion through a site, five deep') { STree.new.down(5) }

t('the callee raises') { mode_row(:raise) }
t('the callee throws past the caller') { mode_row(:throw) }
t('the callee writes an ivar the caller reads after it') { mode_row(:count) }
t('the callee replaces the root the caller compared with') { mode_row(:root) }

t('identity on a chain: nil, an Integer, a node') {
  warm_probes
  a = probe_family
  b = SNode.new(4); b.parent = 7
  c = SNode.new(6)
  d = probe_family; d.parent.parent.left = SNode.new(9)
  [PROBE.grand_same(a), PROBE.same_up(b, 7), PROBE.same_up(c, nil), PROBE.same_up(a, a), PROBE.grand_same(d),
   (PROBE.grand_same(c) rescue $!.class)]
}
t('a private reader of the name on another class') {
  warm_probes
  n = SNode.new(10); n.parent = SNode.new(20); n.parent.parent = PrivLeft.new
  [(PROBE.lefty(n) rescue $!.class), PROBE.lefty(probe_family), PROBE.same_up(n, n.parent)]
}
t('hot again after everything') {
  s = STree.new
  N.times { |k| s.put((k % 250 == 3) ? -(k % 7) - 1 : (k * 31) % 500) }
  [s.count, s.log.size, s.root.num, STree.new.down(10)]
}
", @"
the tree after the hot loop                                      => [S0, 2000, 1012, :black] (Array)
put, a fresh num and an old one                                  => [5, 3, 3, 8, -1, -1, [3, [:odd, -1], -2, [:odd, -2]], 6] (Array)
recursion through the site: put, odd, put                        => [-7, -7, [[:odd, -7], -9, [:odd, -9], [9, 7]], 5] (Array)
the value of a call through its site is the body's               => [[:odd2, -3], 4, []] (Array)
recursion through a site, five deep                              => 5 (Integer)
the callee raises                                                => [[ArgumentError, ""from odd""], 2, :black, -1, -1, 3] (Array)
the callee throws past the caller                                => [[:thrown, -1], 2, :black, -1, -1, 3] (Array)
the callee writes an ivar the caller reads after it              => [3, 1001, :black, [:odd, -1], -1, 1002] (Array)
the callee replaces the root the caller compared with            => [3, 3, :red, [:odd, -1], ArgumentError, 3] (Array)
identity on a chain: nil, an Integer, a node                     => [true, true, true, false, false, NoMethodError] (Array)
a private reader of the name on another class                    => [NoMethodError, S2, true] (Array)
hot again after everything                                       => [2002, 1508, 0, 10] (Array)
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 30, System.String.Format("methods specialized: {0} (expected at least 30)", specializedHere));
        }
        /// <summary>
        /// Calls of methods that are no leaf, on self, a local or an instance variable, taken by the screen where the typed body
        /// may make a call that runs Ruby code (IR_JIT_NONLEAF_CALLS: the shape of CD's CollisionDetector#recurse, `return if
        /// seen.put(v, true)' and `visit(v)'), and made through their sites where the callee has no typed body: a callee that
        /// raises, looks at its caller, removes what the caller calls next; receivers of other classes, without the method,
        /// with it private, nil (Util/jit-nonleaf-matrix.rb has the row that redefines a method, which warns under -w).
        /// </summary>
        public void JitCore_NonLeafCalls1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def t(label)
  print label.ljust(64), ' => '
  begin
    v = yield
    puts ""#{v.inspect} (#{v.class})""
  rescue Exception => e
    puts ""#{e.class}: #{e.message.sub(/ for an instance of .*| for #<.*/, '')}""
  end
end

N = 2000
$mode = nil

# a set with a `put' that is no leaf (it calls another method, which calls a third)
class Seen
  def initialize; @h = {}; @calls = 0; end
  attr_reader :calls
  def put(k, v)
    @calls += 1
    note(k)
    old = @h[k]
    @h[k] = v
    old
  end
  def note(k) = check(k)
  def check(k)
    case $mode
    when :raise then raise ArgumentError, ""from check #{k}""
    when :caller then $where = caller(0, 4).map { |l| l[/'.*'/] }
    when :remove then Walker.class_eval { remove_method :mark }
    end
    k
  end
end

class Walker
  attr_reader :log
  def initialize; @log = []; @marks = 0; @seen = Seen.new; end
  def marks = @marks
  def mark(v)
    @marks += 1
    @log << v if v % 97 == 0
    nil
  end
  def visit(v)
    mark(v)
    tally(v)
    nil
  end
  def tally(v) = (@log << [:tally, v] if v % 501 == 0)

  # the shape of CD's recurse: a non-leaf call on a local in `return if', non-leaf calls on self, recursion
  def walk(seen, v, depth)
    return if depth > 3
    return if seen.put(v, true)
    visit(v)
    walk(seen, v + 1, depth + 1)
    walk(seen, v * 2, depth + 1)
  end

  # a non-leaf call as an argument of a call that ends a statement, and as the body's value
  def wrap(seen, v)
    @log << describe(seen.put(v, :w))
    visit(v)
  end
  def describe(x) = (x.nil? ? :fresh : [:old, x])

  # on an instance variable
  def via_ivar(v)
    return :dup if @seen.put(v, 1)
    visit(v)
    :ok
  end
end

# a walker whose `visit' is private from the start: the warmed walk calls it on self through its site
class PrivWalker
  attr_reader :marks
  def initialize = (@marks = 0)
  def walk(seen, v, depth)
    return if depth > 3
    return if seen.put(v, true)
    visit(v)
    walk(seen, v + 1, depth + 1)
  end
  def mark(v) = (@marks += 1 if v)
  private def visit(v) = (mark(v); nil)
end
$pw = PrivWalker.new
N.times { |k| $pw.walk(Seen.new, k % 60, 0) }

$w = Walker.new
s0 = Seen.new
N.times { |k| $w.walk(s0, k % 400, 0); $w.wrap(Seen.new, k); $w.via_ivar(k % 700) }

def fresh_hot
  w = Walker.new
  N.times { |k| w.walk(Seen.new, k % 50, 0); w.wrap(Seen.new, k); w.via_ivar(k % 30) }
  w
end

t('after the hot loop') { [$w.marks, $w.log.size, s0.calls, $w.log.last] }
t('walk on a fresh set') { w = Walker.new; s = Seen.new; w.walk(s, 3, 0); [w.marks, s.calls, w.log] }
t('wrap: the value, the argument') { w = Walker.new; s = Seen.new; [w.wrap(s, 5), w.wrap(s, 5), w.log] }
t('via an ivar') { w = Walker.new; [w.via_ivar(1), w.via_ivar(1), w.via_ivar(2), w.marks] }

t('a callee raises inside the walk') {
  w = fresh_hot; s = Seen.new
  $mode = :raise
  r = (w.walk(s, 7, 0) rescue $!.message)
  $mode = nil
  [r, w.marks, s.calls]
}
t('a callee looks at its caller') {
  w = fresh_hot; s = Seen.new
  $mode = :caller
  w.walk(s, 9, 3)
  $mode = nil
  $where
}
t('a callee removes the method the caller calls next') {
  w = fresh_hot; s = Seen.new
  $mode = :remove
  r = [(w.walk(s, 13, 2) rescue $!.class), w.marks]
  $mode = nil
  Walker.class_eval { def mark(v) = (@marks += 1; @log << v if v % 97 == 0; nil) }
  r << w.walk(Seen.new, 1, 3) << w.marks
}
t('the receiver of another class') {
  w = fresh_hot
  h = Class.new { def put(k, v) = (k == 4 ? :seen : nil) }.new
  [w.walk(h, 4, 0), w.walk(h, 5, 2), w.marks, w.wrap(h, 4), w.log.last]
}
t('the receiver without the method: method_missing, NoMethodError') {
  w = fresh_hot
  mm = Class.new { def method_missing(n, *a) = (n == :put ? nil : super); def respond_to_missing?(*) = true }.new
  [w.walk(mm, 6, 3), (w.walk(Object.new, 6, 3) rescue $!.class), w.marks]
}
t('the receiver\'s method private') {
  w = fresh_hot
  pr = Class.new { private def put(_k, _v) = nil }.new
  [(w.walk(pr, 6, 3) rescue $!.class), w.marks]
}
t('the receiver nil') { w = fresh_hot; [(w.walk(nil, 6, 3) rescue $!.class), (w.wrap(nil, 2) rescue $!.class)] }
t('the callee on self made private') {
  w = fresh_hot
  Walker.class_eval { private :visit }
  r = [w.walk(Seen.new, 2, 3), w.marks]
  Walker.class_eval { public :visit }
  r
}
# the method changes above moved the version PrivWalker#walk's specialization was made at: warm it again, on
# receivers of its own so that $pw.marks stays as it was
N.times { |k| PrivWalker.new.walk(Seen.new, k % 60, 0) }
t('a callee on self private from the start') { pw = $pw; [pw.walk(Seen.new, 2, 0), pw.marks, (pw.visit(1) rescue $!.class)] }
t('hot again') { w = fresh_hot; [w.marks, w.log.size, w.via_ivar(1)] }
", @"
after the hot loop                                               => [3548, 2046, 2898, :fresh] (Array)
walk on a fresh set                                              => [8, 9, []] (Array)
wrap: the value, the argument                                    => [nil, nil, [:fresh, [:old, :w]]] (Array)
via an ivar                                                      => [:ok, :dup, :ok, 2] (Array)
a callee raises inside the walk                                  => [""from check 7"", 28830, 1] (Array)
a callee looks at its caller                                     => [""'Seen#check'"", ""'Seen#note'"", ""'Seen#put'"", ""'Walker#walk'""] (Array)
a callee removes the method the caller calls next                => [NoMethodError, 28830, nil, 28831] (Array)
the receiver of another class                                    => [nil, nil, 28833, nil, [:old, :seen]] (Array)
the receiver without the method: method_missing, NoMethodError   => [nil, NoMethodError, 28831] (Array)
the receiver's method private                                    => [NoMethodError, 28830] (Array)
the receiver nil                                                 => [NoMethodError, NoMethodError] (Array)
the callee on self made private                                  => [nil, 28831] (Array)
a callee on self private from the start                          => [nil, 8004, NoMethodError] (Array)
hot again                                                        => [28830, 2267, :dup] (Array)
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 25, System.String.Format("methods specialized: {0} (expected at least 25)", specializedHere));
        }
    }
}
