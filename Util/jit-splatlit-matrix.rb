# Differential matrix for `[*a, x]' Array literals in methods the method JIT compiles (JitCompiler.EmitSplattingArrayLiteral,
# JitRuntime.SplatAppend). Run under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/jit-splatlit-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-splatlit-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-splatlit-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-splatlit-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep SP
# The traps: an Array of any class is splatted as it is (an Array subclass's or a singleton to_a is not called);
# everything else goes through to_a (nil, a Hash, a Range, a Struct, an object with to_a, one with only to_ary, a
# String, which has none) and NilClass#to_a redefined; the result a new Array; the order of evaluation.

def t(label)
  print label.ljust(52), ' => '
  begin
    v = yield
    puts v.inspect
  rescue Exception => e
    puts "#{e.class}: #{e.message[0, 70]}"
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

class SP
  def initialize; @fixed = [1, 2]; @log = []; end
  attr_reader :log
  def only(a) = [*a]
  def mixed(a, x) = [*a, x]
  def nodes(c, req, rest, posts) = [c, *req, rest, *posts]
  def ivar = [*@fixed, :varargs]
  def order(a, b) = [note(:x), *note(a), note(:y), *note(b)]
  def note(v) = (@log << v; v)
end

class ArySub < Array
  def to_a = [:sub_to_a]
end
class ToA
  def to_a = [:to_a1, :to_a2]
end
class ToAry
  def to_ary = [:to_ary]
  def inspect = "#<ToAry>"
end

o = SP.new
t("only, hot")                           { warm { |i| o.only([i, i]) } }
t("only, kinds")                         { [o.only([]), o.only([1, [2]]), o.only([nil])] }
t("result is new")                       { a = [1, 2]; r = o.only(a); r << 3; [a, r, r.equal?(a)] }
t("frozen source")                       { r = o.only([1, 2].freeze); [r, r.frozen?] }
t("mixed, hot")                          { warm { |i| o.mixed([i], :x) }; [o.mixed([], 1), o.mixed([1, 2], [3])] }
t("nodes, hot")                          { warm { |i| o.nodes(:c, [i], :r, [:p]) }; [o.nodes(1, [], 2, []), o.nodes(nil, [nil], nil, [nil, nil])] }
t("ivar")                                { warm { o.ivar }; o.ivar }
t("Array subclass")                      { o.only(ArySub[1, 2]) }
t("singleton to_a")                      { a = [3]; def a.to_a = [:single]; o.only(a) }
t("nil")                                 { [o.only(nil), o.mixed(nil, 1)] }
t("a Hash")                              { o.only({ a: 1, b: 2 }) }
t("a Range")                             { o.only(1..4) }
t("a String")                            { o.only("str") }
t("a Struct")                            { o.only(Struct.new(:a, :b).new(1, 2)) }
t("an object with to_a")                 { o.only(ToA.new) }
t("an object with only to_ary")          { o.only(ToAry.new) }
t("an Integer")                          { o.only(5) }
t("an Enumerator")                       { o.only([1, 2].each_slice(1)) }
t("order of evaluation")                 { q = SP.new; warm { |i| q.order([i], [i]) }; q.log.clear; r = q.order([1], nil); [r, q.log] }
class NilClass
  alias_method :__orig_to_a, :to_a
  def to_a = [:nil_to_a]
end
t("NilClass#to_a redefined")             { [o.only(nil), o.mixed(nil, 1)] }
class NilClass
  alias_method :to_a, :__orig_to_a
end
t("restored")                            { [o.only(nil), o.only([1])] }
