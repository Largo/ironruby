using System;

namespace IronRuby.Tests {
    public partial class Tests {
        // Enumerator#next over a built-in method walks it with a cursor (Enumerator.cs), which has to
        // be indistinguishable from MRI's fiber: the values, StopIteration and its result and cause,
        // #feed, a receiver changed half way, a hash that stays iterated, a method redefined before
        // the iteration starts, another thread. Util/enum-next-matrix.rb has the full matrix.
        // An enumerator over another enumerator (to_enum of an Enumerator, the sources Enumerable#zip makes) takes #next on a
        // cursor of the inner one's iteration, a fresh one, when the inner one has a cursor; a singleton #each keeps the fiber.
        public void Enumerator_ExternalCursorOfEnumerator1() {
            TestOutput(@"
require 'ruby4'
def drain(e)
  r = []
  loop { r << e.next }
  r
end
def stop_of(e)
  loop { e.next }
  begin; e.next; rescue StopIteration => s; s; end
end
a = [1, 2]
e = a.each.to_enum
p drain(a.each.to_enum), stop_of(e).result.equal?(a)
m = [1, 2].map.to_enum
m.next; m.feed :x; m.next
p stop_of(m).result
p drain([:a, :b].each_with_index.to_enum), drain([1, 2].each.to_enum.to_enum)
i = [1, 2, 3].each
i.next
j = i.to_enum
p [j.next, j.next, i.next]
s = [1, 2].each
def s.each; yield :own; :own_r; end
p [s.to_enum.next, stop_of(s.to_enum).result]
p [1, 2, 3].zip([4, 5].each), [1, 2].zip([3].each, (5..6).each)
", @"
[1, 2]
true
[:x, nil]
[[:a, 0], [:b, 1]]
[1, 2]
[1, 2, 2]
[:own, :own_r]
[[1, 4], [2, 5], [3, nil]]
[[1, 3, 5], [2, nil, 6]]
");
        }

        // Array#cycle takes #next on a cursor: the Array as it is on each pass, for ever or a count of passes.
        public void Enumerator_ExternalCursorCycle1() {
            TestOutput(@"
require 'ruby4'
def drain(e)
  r = []
  loop { r << e.next }
  r
end
e = [1, 2].cycle
p [e.next, e.next, e.next, e.peek]
p drain([1, 2].cycle(2)), drain([1].cycle(0)), drain([:a].cycle(1.5)), drain([].cycle)
a = [1, 2, 3]
c = a.cycle
x = c.next
a.clear
p [x, (c.next rescue :stop)]
b = [1]
d = b.cycle(2)
r = [d.next]
b << 2
r << d.next << d.next << d.next
p r, (d.next rescue $!.result)
", @"
[1, 2, 1, 2]
[1, 2, 1, 2]
[]
[:a]
[]
[1, :stop]
[1, 2, 1, 2]
nil
");
        }

        // An arithmetic sequence of Integers (Integer#step, Range#step, Range#%) takes #next on a cursor; a Float one keeps the fiber.
        public void Enumerator_ExternalCursorArithmeticSequence1() {
            TestOutput(@"
require 'ruby4'
def drain(e)
  r = []
  loop { r << e.next }
  r
end
p drain(1.step(9, 3)), drain(10.step(1, -4)), drain((1...7).step(2)), drain((1..7) % 3)
e = 1.step(nil, 5)
p [e.next, e.next]
s = 1.step(3)
drain(s)
p((s.next rescue $!.result).equal?(s))
p drain(1.0.step(2.0, 0.5)), drain((2**31 - 2).step(2**31 + 1))
t = 1.step(7, 3)
p [t.peek, t.next, t.next_values, t.size]
", @"
[1, 4, 7]
[10, 6, 2]
[1, 3, 5]
[1, 4, 7]
[1, 6]
true
[1.0, 1.5, 2.0]
[2147483646, 2147483647, 2147483648, 2147483649]
[1, 1, [4], 3]
");
        }

        // Enumerable#each_entry takes #next on a cursor of the receiver's #each: several values packed into one.
        public void Enumerator_ExternalCursorEachEntry1() {
            TestOutput(@"
require 'ruby4'
def drain(e)
  r = []
  loop { r << e.next }
  r
end
a = [1, [2, 3]]
e = a.each_entry
p drain(a.each_entry)
loop { e.next }
p((e.next rescue $!.result).equal?(a))
h = { a: 1 }
p drain(h.each_entry), h.each_entry.next_values, drain((1..3).each_entry), drain([:a, :b].each_with_index.each_entry)
", @"
[1, [2, 3]]
true
[[:a, 1]]
[[:a, 1]]
[1, 2, 3]
[[:a, 0], [:b, 1]]
");
        }

        // String#each_line with no arguments takes #next on a cursor: the lines split when the iteration starts, as the
        // prelude's #each_line splits them; with arguments or chomp: it keeps the fiber.
        public void Enumerator_ExternalCursorEachLine1() {
            TestOutput(@"
require 'ruby4'
def drain(e)
  r = []
  loop { r << e.next }
  r
end
s = ""a\nbb\nc""
e = s.each_line
p drain(s.each_line)
loop { e.next }
p((e.next rescue $!.result).equal?(s))
p drain("""".each_line), drain(""a\r\nb"".each_line), drain(""a,b"".each_line("","")), drain(""a\nb\n"".each_line(chomp: true))
m = +""a\nb""
f = m.each_line
x = f.next
m << ""\nc""
p [x, f.next, (f.next rescue :stop)]
", @"
[""a\n"", ""bb\n"", ""c""]
true
[]
[""a\r\n"", ""b""]
[""a,"", ""b""]
[""a"", ""b""]
[""a\n"", ""b"", :stop]
");
        }

        public void Enumerator_ExternalCursor1() {
            TestOutput(@"
require 'ruby4'
def drain(e)
  r = []
  loop { r << e.next }
  r
end
e = [1, 2, 3].each
p [e.peek, e.next, e.next_values, e.peek_values, e.next]
begin
  e.next
rescue StopIteration => s
  p [s.message, s.result]
end
s2 = (e.next rescue $!)
p [s2.class, s2.cause.equal?(s), s2.result]
e.rewind
p e.next
p drain([1, 2].each_with_index), [1, 2].each_with_index.next_values
p drain([1, 2, 3].reverse_each), drain([5, 6].each_index)
p drain((1..3).each), drain((1...3).each), (1..).each.next, drain((2**31 - 1..2**31).each)
p drain(3.times), drain(1.upto(3)), drain(3.downto(1)), drain(0.times)
p drain(""h\u00e9"".each_char).map(&:ord), drain(""h\u00e9"".each_byte)
S = Struct.new(:a, :b)
p drain(S.new(1, 2).each)
h = {a: 1, b: 2}
p drain(h.each), drain(h.each_key), drain(h.each_value)
g = {a: 1}
p g.each_pair.next_values
# an iteration that never gets to its end leaves the hash iterated, as MRI's fiber does
p((g.store(:b, 2) rescue $!.class))
e = h.each
e.next
begin
  h[:c] = 3
rescue => x
  p x.message
end
h[:a] = 10
h.delete(:b)
p((e.next rescue $!.result))
h[:c] = 3
p h
a = [1, 2]
e = a.each
p e.next
a << 3
p e.next, e.next
a = [1, 2]
e = a.each
def a.each
  yield :own
  self
end
p drain(e)
e = [1, 2, 3].each
e.next
e.feed :x
p((e.feed(:y) rescue $!.class))
p e.next
e = [1, 2].each
e.next
p((e.dup rescue $!.message))
p Thread.new { e.next rescue $!.class }.value
p e.next
a = [1]
class << a
  private def rewind
    puts ""rewind""
  end
end
e = a.each
e.next
e.rewind
p e.next
", @"
[1, 1, [2], [3], 3]
[""iteration reached an end"", [1, 2, 3]]
[StopIteration, true, [1, 2, 3]]
1
[[1, 0], [2, 1]]
[1, 0]
[3, 2, 1]
[0, 1]
[1, 2, 3]
[1, 2]
1
[2147483647, 2147483648]
[0, 1, 2]
[1, 2, 3]
[3, 2, 1]
[]
[104, 233]
[104, 195, 169]
[1, 2]
[[:a, 1], [:b, 2]]
[:a, :b]
[1, 2]
[[:a, 1]]
RuntimeError
""can't add a new key into hash during iteration""
{a: 10}
{a: 10, c: 3}
1
2
3
[:own]
TypeError
2
""can't copy execution context""
FiberError
2
rewind
1
");
        }

        // What stays on the fiber: a generator, and #feed into it, and a method that has been
        // redefined - until it is the built-in one again.
        public void Enumerator_ExternalFiber1() {
            TestOutput(@"
require 'ruby4'
e = Enumerator.new { |y| y << 1; r = y.yield(2, 3); y.yield r; :done }
p e.next, e.peek, e.next_values, e.peek
e.rewind
p e.next, e.next
e.feed :fed
p e.next
p((e.next rescue $!.result))
p((e.next rescue [$!.class, $!.cause.class]))
e.rewind
p e.next
class Array
  alias_method :__orig_each__, :each
  def each(&b)
    return to_enum(:each) unless b
    __orig_each__ { |x| b.call(x * 10) }
  end
end
p [1, 2].each.next, [1, 2].each_with_index.next
class Array
  remove_method :each
  alias_method :each, :__orig_each__
end
p [1, 2].each.next
", @"
1
[2, 3]
[2, 3]
nil
1
[2, 3]
:fed
:done
[StopIteration, StopIteration]
1
10
[10, 0]
1
");
        }

        // A lazy operation's #each answers nil (lazy_add_method), and so StopIteration#result is nil
        // at the end of its #next; the source's own lazy answers what the source's #each does.
        /// <summary>
        /// Enumerator::Lazy has nothing prepended, as in MRI: the chain methods that record themselves for
        /// #inspect are wrapped in Lazy itself.
        /// </summary>
        public void Enumerator_LazyAncestors1() {
            TestOutput(@"
require 'ruby4'
p Enumerator::Lazy.ancestors
p (1..3).lazy.singleton_class.ancestors[1, 2]
l = (1..Float::INFINITY).lazy
p l.reject(&:even?).take(3), l.reject(&:even?).take(3).to_a
p l.with_index.map { |x, i| x * i }.first(3), l.each_slice(2).first(2), l.zip(l).first(2)
p l.filter_map { |x| x * 2 if x.odd? }.uniq.take_while { |x| x < 10 }
p (1..3).lazy.cycle.take(5).to_a, (1..3).lazy.compact.drop(1).to_a, (1..5).lazy.chunk_while { |a, b| b == a + 1 }.first(1)
p Enumerator::Lazy.instance_method(:take).owner
", @"
[Enumerator::Lazy, Enumerator, Enumerable, Object, Kernel, BasicObject]
[Enumerator::Lazy, Enumerator]
#<Enumerator::Lazy: #<Enumerator::Lazy: #<Enumerator::Lazy: 1..Infinity>:reject>:take(3)>
[1, 3, 5]
[0, 2, 6]
[[1, 2], [3, 4]]
[[1, 1], [2, 2]]
#<Enumerator::Lazy: #<Enumerator::Lazy: #<Enumerator::Lazy: #<Enumerator::Lazy: 1..Infinity>:filter_map>:uniq>:take_while>
[1, 2, 3, 1, 2]
[2, 3]
[[1, 2, 3, 4, 5]]
Enumerator::Lazy
");
        }

        public void Enumerator_LazyEachResult1() {
            TestOutput(@"
require 'ruby4'
l = [1, 2].lazy.map { |x| x * 2 }
p l.next, l.next, (l.next rescue $!.result)
p [1, 2].lazy.select(&:odd?).each { }
p [1, 2].lazy.each { }, Enumerator::Lazy.new([1]) { |y, v| y << v }.each { }
p [1, 2].lazy.filter_map { |x| x }.first(1), [1, 2, 3].lazy.take(2).to_a
", @"
2
4
nil
nil
[1, 2]
nil
[1]
[1, 2]
");
        }

        // Enumerator::Chain and ::Product undefine external iteration (Init_Enumerator).
        public void Enumerator_ChainNoNext1() {
            TestOutput(@"
require 'ruby4'
c = [1].each + [2]
p c.respond_to?(:next), c.to_a, c.size
p((c.next rescue $!.class))
c.rewind
p Enumerator::Product.method_defined?(:peek), Enumerator::Chain.method_defined?(:feed)
p Enumerator.product([1], [2]).to_a
", @"
false
[1, 2]
2
NoMethodError
false
false
[[1, 2]]
");
        }

        /// <summary>
        /// An Enumerator keeps its instance variables itself (IRubyInstanceDataOwner). Its first one, written by a
        /// compiled @ivar store, made the data without marking the object in the context's instance-data filter, so a
        /// singleton class it was given later was never found and calling a singleton method spun for good.
        /// </summary>
        public void Enumerator_SingletonAfterInstanceVariable1() {
            TestOutput(@"
class Enumerator
  def mark_(v)
    @mark_ = v
    self
  end
end
e = [1, 2].each.mark_(3)
def e.foo = :singleton
p e.foo, e.singleton_methods, e.to_a, e.instance_variable_get(:@mark_)
", @"
:singleton
[:foo]
[1, 2]
3
");
        }

        /// <summary>
        /// The count of Enumerable#min, #max, #min_by and #max_by is MRI's NUM2LONG: a Float truncated, NaN and the infinities a
        /// RangeError, an object without #to_int (or whose #to_int answers no Integer) a TypeError, not the NoMethodError of
        /// calling #to_int on it.
        /// </summary>
        public void Enumerable_CountArgument1() {
            TestOutput(@"
require 'ruby4'
class TI; def initialize(v) = @v = v; def to_int = @v; end
class Odd; end
def t(s); r = yield; puts ""#{s}: #{r.inspect}""; rescue Exception => e; puts ""#{s}: #{e.class}: #{e.message} | #{e.backtrace_locations.map(&:label).first(1).join}""; end
h = {a: 1, b: 2}
st = Struct.new(:a, :b).new(2, 1)
t(""Hash#max odd"") { h.max(Odd.new) }
t(""Hash#max true"") { h.max(true) }
t(""Hash#max str"") { h.max(""1"") }
t(""Hash#max 1.9"") { h.max(1.9) }
t(""Hash#max nan"") { h.max(Float::NAN) }
t(""Hash#max inf"") { h.max(Float::INFINITY) }
t(""Hash#max to_int"") { h.max(TI.new(1)) }
t(""Hash#max to_int str"") { h.max(TI.new(""x"")) }
t(""Hash#max nil"") { h.max(nil) }
t(""Hash#max -1"") { h.max(-1) }
t(""Struct#min odd"") { st.min(Odd.new) }
t(""Struct#min 1.9"") { st.min(1.9) }
t(""Range#max_by odd"") { (1..3).max_by(Odd.new) { _1 } }
t(""Range#min_by to_int"") { (1..3).min_by(TI.new(2)) { -_1 } }
t(""Range#max_by -Inf"") { (1..3).max_by(-Float::INFINITY) { _1 } }
t(""Enumerator#min odd"") { [3, 1].each.min(Odd.new) }
", @"
Hash#max odd: TypeError: no implicit conversion of Odd into Integer | Enumerable#max
Hash#max true: TypeError: no implicit conversion of true into Integer | Enumerable#max
Hash#max str: TypeError: no implicit conversion of String into Integer | Enumerable#max
Hash#max 1.9: [[:b, 2]]
Hash#max nan: RangeError: float NaN out of range of integer | Enumerable#max
Hash#max inf: RangeError: float Inf out of range of integer | Enumerable#max
Hash#max to_int: [[:b, 2]]
Hash#max to_int str: TypeError: can't convert TI to Integer (TI#to_int gives String) | Enumerable#max
Hash#max nil: [:b, 2]
Hash#max -1: ArgumentError: negative size (-1) | Enumerable#max
Struct#min odd: TypeError: no implicit conversion of Odd into Integer | Enumerable#min
Struct#min 1.9: [1]
Range#max_by odd: TypeError: no implicit conversion of Odd into Integer | Enumerable#max_by
Range#min_by to_int: [3, 2]
Range#max_by -Inf: RangeError: float -Inf out of range of integer | Enumerable#max_by
Enumerator#min odd: TypeError: no implicit conversion of Odd into Integer | Enumerable#min
");
        }

        /// <summary>
        /// Enumerator#with_index without a block answers the Enumerator before it reads the offset, as MRI's does
        /// (RETURN_SIZED_ENUMERATOR, then NUM2LONG): an offset that is no Integer is converted - or refused - when it runs.
        /// </summary>
        public void Enumerator_WithIndexLazyOffset1() {
            TestOutput(@"
require 'ruby4'
class Odd; def inspect = ""odd""; end
class TI; def to_int = 2; end
def t(s); r = yield; puts ""#{s}: #{r.inspect}""; rescue Exception => e; puts ""#{s}: #{e.class}: #{e.message} | #{e.backtrace_locations.map(&:label).first(2).join("" < "")}""; end
t(""wi odd"") { [1, 2].each.with_index(Odd.new) }
t(""wi odd to_a"") { [1, 2].each.with_index(Odd.new).to_a }
t(""wi odd size"") { [1, 2].each.with_index(Odd.new).size }
t(""wi ti"") { [1, 2].each.with_index(TI.new).to_a }
t(""wi ti blk"") { a = []; [1, 2].each.with_index(TI.new) { a << _2 }; a }
t(""wi 1.5"") { [1, 2].each.with_index(1.5).to_a }
t(""wi nil"") { [1, 2].each.with_index(nil).to_a }
t(""wi 1"") { [1, 2].each.with_index(1).to_a }
t(""wi str blk"") { [1, 2].each.with_index(""1"") { } }
t(""map.wi odd"") { [1, 2].map.with_index(Odd.new).to_a }
t(""map.wi ti"") { [1, 2].map.with_index(TI.new) { _1 * _2 } }
", @"
wi odd: #<Enumerator: #<Enumerator: [1, 2]:each>:with_index(odd)>
wi odd to_a: TypeError: no implicit conversion of Odd into Integer | Enumerator#with_index < Enumerator#each
wi odd size: 2
wi ti: [[1, 2], [2, 3]]
wi ti blk: [2, 3]
wi 1.5: [[1, 1], [2, 2]]
wi nil: [[1, 0], [2, 1]]
wi 1: [[1, 1], [2, 2]]
wi str blk: TypeError: no implicit conversion of String into Integer | Enumerator#with_index < block in <main>
map.wi odd: TypeError: no implicit conversion of Odd into Integer | Enumerator#with_index < Enumerator#each
map.wi ti: [2, 6]
");
        }

        /// <summary>
        /// Enumerator#to_s is Kernel's, "#<Enumerator:0x...>", for Enumerator and every class of its family, as in MRI:
        /// it used to be #inspect.
        /// </summary>
        public void Enumerator_ToSKernel1() {
            TestOutput(@"
require 'ruby4'
[[1].each, [1].lazy, [1].each + [2].each, (1..3).step(2), Enumerator.product([1], [2]), 1.step(10, 3)].each do |x|
  puts x.to_s.sub(/0x\h+/, ""X""), ""#{x}"".sub(/0x\h+/, ""X""), x.inspect
end
p [Enumerator, Enumerator::Lazy, Enumerator::Chain, Enumerator::ArithmeticSequence, Enumerator::Product].map { |c| c.instance_method(:to_s).owner }
p 1.to_s, nil.to_s, Object.new.to_s.start_with?(""#<Object:0x"")
", @"
#<Enumerator:X>
#<Enumerator:X>
#<Enumerator: [1]:each>
#<Enumerator::Lazy:X>
#<Enumerator::Lazy:X>
#<Enumerator::Lazy: [1]>
#<Enumerator::Chain:X>
#<Enumerator::Chain:X>
#<Enumerator::Chain: [#<Enumerator: [1]:each>, #<Enumerator: [2]:each>]>
#<Enumerator::ArithmeticSequence:X>
#<Enumerator::ArithmeticSequence:X>
((1..3).step(2))
#<Enumerator::Product:X>
#<Enumerator::Product:X>
#<Enumerator::Product: [[1], [2]]>
#<Enumerator::ArithmeticSequence:X>
#<Enumerator::ArithmeticSequence:X>
(1.step(10, 3))
[Kernel, Kernel, Kernel, Kernel, Kernel]
""1""
""""
true
");
        }

        /// <summary>
        /// Kernel#to_enum without a block makes an enumerator with no size function: #size is nil whatever the
        /// receiver and method, as in MRI. The core methods' own enumerators keep theirs.
        /// </summary>
        public void Enumerator_ToEnumSize1() {
            TestOutput(@"
require 'ruby4'
o = Object.new
def o.each
  yield 1
  yield 2
end
def o.size = 5
p o.to_enum.size, o.enum_for(:each).size, o.to_enum { 7 }.size
p [1, 2].to_enum.size, [1, 2].to_enum(:map).size, 3.to_enum(:times).size
p [1, 2].each.size, [1, 2].map.size, {a: 1}.each_pair.size, 3.times.size
p o.to_enum.to_a, o.to_enum.with_index.size, o.to_enum.lazy.size
e = Object.new.to_enum
def e.each
  yield 0, ""a""
end
p e.first, e.lazy.map { |a, b| b }.force
", @"
nil
nil
7
nil
nil
nil
2
2
1
3
[1, 2]
nil
nil
[0, ""a""]
[""a""]
");
        }
    }
}
