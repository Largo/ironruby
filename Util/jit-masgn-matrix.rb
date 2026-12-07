# Differential matrix for multiple assignment in methods the method JIT compiles (-X:JIT,
# JitCompiler.EmitParallelAssignment). Run under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/jit-masgn-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-masgn-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-masgn-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# Every method is called past the JIT's thresholds, then probed. Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-masgn-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep ma_
# The traps: every right-hand value is evaluated before any target is written (a swap), left to
# right; a missing value is nil and an extra one is evaluated and dropped; a local keeps its
# type (Int to Bignum after the swap, a Float, an object); an instance variable write deopts on
# a frozen self, after which the generic body must not repeat what came before; the value of
# the expression is an Array of the right-hand values where it is used.
# The destructuring section (`a, b = v', JitCompiler.EmitDestructuringAssignment): an Array of any class is taken as it
# is, its own to_ary (an Array subclass's, a singleton one) never called; anything else, nil included, is the generic
# body's, which calls to_ary; nil past the end; the value is v.
# `a, b = *v' (IR_JIT_DESTRUCTURE_SPLAT): an Array's elements, to_a (not to_ary) for anything else, nil splatting to [];
# the value a new plain Array. `a, *r = v' (IR_JIT_DESTRUCTURE_NAMED_REST): the rest a new Array of the elements past the
# named targets, [] past the end, a plain Array of an Array subclass's, written after them.

def t(label)
  print label.ljust(52), ' => '
  begin
    v = yield
    puts v.inspect
  rescue Exception => e
    puts e.class
  end
end

HOT = 300

def warm(n = HOT)
  i = 0
  r = nil
  while i < n
    r = yield i
    i += 1
  end
  r
end

class MA
  def initialize; @a = 0; @b = 0; @n = 0; @log = []; end
  attr_reader :a, :b, :n, :log

  def ma_swap(x, y)
    x, y = y, x
    x - y
  end
  def ma_three(x)
    a, b, c = x, x + 1, x * 2
    a + b + c
  end
  def ma_rotate(x, y, z)
    x, y, z = y, z, x
    x * 100 + y * 10 + z
  end
  def ma_ivars(x, y)
    @a, @b = x, y
    @a + @b
  end
  def ma_ivar_swap
    @a, @b = @b, @a
    @a
  end
  def ma_mixed(x)
    v, @a = x + 1, x - 1
    v + @a
  end
  def ma_missing(x)
    a, b, c = x, x
    c.nil? ? a + b : -1
  end
  def ma_extra(x)
    a, b = x, x + 1, x + 2
    a + b
  end
  def ma_value(x, y)
    a, b = x, y
  end
  def ma_value_used(x, y)
    r = (a, b = x, y)
    r.size + a + b
  end
  def ma_float(x)
    a, b = x * 1.5, x
    a + b
  end
  def ma_objects(x)
    a, b = "s#{x}", [x]
    a.size + b.size
  end
  def ma_overflow(x)
    a, b = x * x, x
    a + b
  end
  def ma_effect(x)
    @n += 1
    a, b = x + 1, x * 3
    a + b
  end
  def ma_frozen(x)
    @a, @b = x, x + 1
    x
  end
  def note(v); @log << v; v; end
  def ma_order(x)
    a, b = note(x), note(x + 1)
    a + b
  end
  def ma_in_loop(n)
    a = 0
    b = 1
    i = 0
    while i < n
      a, b = b, a + b
      i += 1
    end
    a
  end
end

o = MA.new
t("swap")                  { warm { |i| o.ma_swap(i, 1) } }
t("swap, Floats")          { o.ma_swap(1.5, 0.25) }
t("swap, Strings")         { begin; o.ma_swap("a", "b"); rescue NoMethodError => e; e.class; end }
t("three")                 { warm { |i| o.ma_three(i) } }
t("three, a Bignum")       { o.ma_three(2**62) }
t("rotate")                { warm { |i| o.ma_rotate(1, 2, i % 10) } }
t("ivars")                 { warm { |i| o.ma_ivars(i, 2) }; [o.ma_ivars(5, 6), o.a, o.b] }
t("ivar swap")             { o = MA.new; o.ma_ivars(1, 2); warm(301) { o.ma_ivar_swap }; [o.a, o.b] }
t("mixed")                 { warm { |i| o.ma_mixed(i) }; [o.ma_mixed(10), o.a] }
t("missing")               { warm { |i| o.ma_missing(i) } }
t("extra")                 { warm { |i| o.ma_extra(i) } }
t("value")                 { warm { |i| o.ma_value(i, 2) } }
t("value, objects")        { o.ma_value("a", nil) }
t("value used")            { warm { |i| o.ma_value_used(i, 1) } }
t("float")                 { warm { |i| o.ma_float(i) } }
t("objects")               { warm { |i| o.ma_objects(i) } }
t("overflow")              { warm { |i| o.ma_overflow(i) }; o.ma_overflow(2**40) }
t("effect then a deopt")   { p2 = MA.new; warm { |i| p2.ma_effect(i) }; [p2.ma_effect(2**62), p2.n] }
t("order")                 { p2 = MA.new; warm(100) { |i| p2.ma_order(i) }; [p2.ma_order(7), p2.log.last(4)] }
t("in a loop")             { warm(50) { |i| o.ma_in_loop(i % 20) }; [o.ma_in_loop(10), o.ma_in_loop(100)] }
t("frozen")                { p2 = MA.new; warm { |i| p2.ma_frozen(i) }; p2.freeze; [(p2.ma_frozen(1) rescue $!.class), p2.a, p2.b] }

class MA
  remove_method :ma_swap
  def ma_swap(x, y)
    x, y = y, x
    x + y
  end
end
t("redefined")             { o.ma_swap(3, 4) }

# destructuring: `a, b = v'
class MD
  def initialize; @a = nil; @b = nil; @n = 0; end
  attr_reader :a, :b, :n
  def md_two(v)
    x, y = v
    [x, y]
  end
  def md_sum(v)
    x, y = v
    x + y
  end
  def md_ivars(v)
    @a, @b = v
    @a
  end
  def md_value(v) = (x, y = v)
  def md_one(v)
    x, = v
    x
  end
  def md_swap(x, y)
    x, y = [y, x]
    x - y
  end
  def md_effect(v)
    @n += 1
    x, y = v
    x
  end
end

class ArySub < Array
  def to_ary = [:sub_to_ary]
end
class Pairish
  def to_ary = [:p1, :p2]
end

md = MD.new
t("md two, hot")           { warm { |i| md.md_two([i, i + 1]) } }
t("md lengths")            { [[], [1], [1, 2], [1, 2, 3]].map { |v| md.md_two(v) } }
t("md nil")                { md.md_two(nil) }
t("md a String")           { md.md_two("s") }
t("md a Hash")             { md.md_two({ a: 1 }) }
t("md to_ary")             { md.md_two(Pairish.new) }
t("md Array subclass")     { md.md_two(ArySub[1, 2]) }
t("md singleton to_ary")   { a = [3, 4]; def a.to_ary = [:single]; md.md_two(a) }
t("md sum, hot")           { warm { |i| md.md_sum([i, 2]) } }
t("md sum, Bignum")        { md.md_sum([2**62, 2**62]) }
t("md sum, Floats")        { md.md_sum([1.5, 2]) }
t("md ivars")              { warm { |i| md.md_ivars([i, -i]) }; [md.a, md.b, md.md_ivars([1]), md.b] }
t("md ivars, frozen")      { q = MD.new; warm { |i| q.md_ivars([i, i]) }; q.freeze; [(q.md_ivars([7, 8]) rescue $!.class), q.a] }
t("md value")              { warm { |i| md.md_value([i]) }; v = [1, 2]; r = md.md_value(v); [r, r.equal?(v)] }
t("md trailing comma")     { warm { |i| md.md_one([i, 0]) }; [md.md_one([9, 8]), md.md_one([])] }
t("md swap literal")       { warm { |i| md.md_swap(i, 1) } }
t("md effect, then nil")   { q = MD.new; warm { |i| q.md_effect([i]) }; [q.md_effect(nil), q.n] }
t("md effect, to_ary")     { q = MD.new; warm { |i| q.md_effect([i]) }; [q.md_effect(Pairish.new), q.n] }

# an unnamed rest after the targets, `a, = v' and `a, b, * = v' (JitCompiler.HasDiscardedRest, IR_JIT_DESTRUCTURE_REST)
class MDR
  attr_reader :x
  def first(v)
    a, = v
    a
  end
  def two(v)
    a, b, * = v
    [a, b]
  end
  def ivar(v)
    @x, = v
    @x
  end
  def value(v) = (a, = v)
  def post(v)
    a, *, b = v
    [a, b]
  end
  def named(v)
    a, *r = v
    [a, r]
  end
end
mdr = MDR.new
t("a, = v")                { warm { |i| mdr.first([i, 1]) }; [mdr.first([7, 8, 9]), mdr.first([]), mdr.first([nil])] }
t("a, = v, not an Array")  { warm { |i| mdr.first([i]) }; [mdr.first(nil), mdr.first(5), mdr.first("s"), mdr.first(Pairish.new)] }
t("a, b, * = v")           { warm { |i| mdr.two([i, i, i]) }; [mdr.two([1, 2, 3, 4]), mdr.two([1]), mdr.two(nil)] }
t("@x, = v")               { warm { |i| mdr.ivar([i]) }; [mdr.ivar([:a, :b]), mdr.x, mdr.ivar(3)] }
t("value of a, = v")       { warm { |i| mdr.value([i]) }; v = [1, 2]; r = mdr.value(v); [r, r.equal?(v), mdr.value(4)] }
t("a, *, b = v (not taken)") { warm { |i| mdr.post([i, 0, i]) }; [mdr.post([1, 2, 3, 4]), mdr.post([1])] }
t("a, *r = v")            { warm { |i| mdr.named([i, 0]) }; [mdr.named([1, 2, 3]), mdr.named(5)] }

# `a, b = *v' (JitCompiler.EmitDestructuringAssignment of a splat, IR_JIT_DESTRUCTURE_SPLAT)
class ToAOnly
  def to_a = [:a1, :a2]
  def to_ary = [:y1, :y2]
end
class MDSub < Array; end
class MDS
  attr_reader :p, :q
  def two(v)
    a, b = *v
    [a, b]
  end
  def first(v)
    _, sub = *v.split("/")
    sub
  end
  def ivars(v)
    @p, @q = *v
    [@p, @q]
  end
  def value(v) = (a, b = *v)
  def frozen_ivar(v)
    @p, @q = *v
  end
end
mds = MDS.new
t("a, b = *v")             { warm { |i| mds.two([i, i + 1]) }; [mds.two([1, 2, 3]), mds.two([1]), mds.two([])] }
t("a, b = *v, not Arrays") { warm { |i| mds.two([i]) }; [mds.two(nil), mds.two(5), mds.two("s"), mds.two({k: 1}), mds.two(1..3), mds.two(ToAOnly.new)] }
t("_, sub = *s.split")     { warm { |i| mds.first("text/#{i}") }; [mds.first("text/html"), mds.first("text"), mds.first("")] }
t("@p, @q = *v")           { warm { |i| mds.ivars([i, i]) }; [mds.ivars([:a]), mds.p, mds.q] }
t("value of a, b = *v")    { warm { |i| mds.value([i, i]) }; v = [1, 2]; r = mds.value(v); [r, r.equal?(v), r.frozen?, mds.value(nil), mds.value(7)] }
t("value, a subclass")     { s = MDSub[1, 2]; r = mds.value(s); [r, r.class, r.equal?(s), mds.two(s)] }
t("value, frozen Array")   { f = [1, 2].freeze; r = mds.value(f); [r.frozen?, r << 3] }
t("frozen self")           { q = MDS.new; warm { |i| q.frozen_ivar([i, i]) }; q.freeze; [(q.frozen_ivar([5, 6]) rescue $!.class), q.p] }

# `a, *r = v' (JitCompiler.HasNamedRest, IR_JIT_DESTRUCTURE_NAMED_REST)
class MDN
  attr_reader :h, :t
  def split(v)
    first, *rest = v
    [first, rest]
  end
  def three(v)
    a, b, *r = v
    [a, b, r]
  end
  def ivars(v)
    @h, *@t = v
    [@h, @t]
  end
  def own(v)
    _, *r = v
    r << :added
    r
  end
  def value(v) = (a, *r = v)
  def retype(v)
    r = 1
    a, *r = v
    [a, r, r.class]
  end
  def splat_rest(v)
    a, *r = *v
    [a, r]
  end
  def size(v)
    _, *r = v
    r.size
  end
end
mdn = MDN.new
t("first, *rest = v")      { warm { |i| mdn.split([i, i, i]) }; [mdn.split([1, 2, 3]), mdn.split([1]), mdn.split([]), mdn.split([nil, nil])] }
t("*rest, not Arrays")     { warm { |i| mdn.split([i]) }; [mdn.split(nil), mdn.split(5), mdn.split("s"), mdn.split(Pairish.new), mdn.split(ToAOnly.new)] }
t("a, b, *r = v")          { warm { |i| mdn.three([i, i, i, i]) }; [mdn.three([1, 2, 3, 4, 5]), mdn.three([1, 2]), mdn.three([1])] }
t("@h, *@t = v")           { warm { |i| mdn.ivars([i, i]) }; [mdn.ivars([:a, :b, :c]), mdn.h, mdn.t, mdn.ivars([])] }
t("the rest is its own")   { v = [1, 2, 3]; warm { mdn.own(v) }; [mdn.own(v), v, mdn.own(v).equal?(mdn.own(v))] }
t("rest of a subclass")    { s = MDSub[1, 2, 3]; warm { mdn.split(s) }; r = mdn.split(s); [r, r[1].class] }
t("value of a, *r = v")    { warm { |i| mdn.value([i, i]) }; v = [1, 2]; r = mdn.value(v); [r, r.equal?(v), mdn.value(nil)] }
t("rest retypes a local")  { warm { |i| mdn.retype([i, i]) }; [mdn.retype([1, 2, 3]), mdn.retype([1])] }
t("a, *r = *v")            { warm { |i| mdn.splat_rest([i, i]) }; [mdn.splat_rest([1, 2, 3]), mdn.splat_rest(nil), mdn.splat_rest(4)] }
t("rest size")             { warm { |i| mdn.size([i] * (i % 5)) }; [mdn.size([1, 2, 3]), mdn.size([]), mdn.size([1])] }
t("frozen self, *@t")      { q = MDN.new; warm { |i| q.ivars([i, i]) }; q.freeze; [(q.ivars([5, 6]) rescue $!.class), q.h, q.t] }
puts "end"
