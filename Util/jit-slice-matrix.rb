# Differential matrix for `s[a..b]' and `ary[a...b]' in methods the method JIT compiles (JitCompiler.EmitRangeSlice,
# JitRuntime.RangeSlice). Run under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/jit-slice-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-slice-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-slice-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-slice-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep SL
# The traps: ends at, past and before either end of the receiver (nil or empty), exclusive ranges, huge, Bignum and
# Float ends, multi-byte, binary, broken and UTF-16 Strings, other receivers (nil, a Hash, subclasses, a singleton []),
# String#[] and Array#[] redefined or refined, the result a new unfrozen object of the receiver's encoding.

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

class SL
  def initialize(buf = "abcdefghij") ; @buf = buf; @pos = 2; @lim = 7; end
  def head(s) = s[0..6]
  def tail(s) = s[1..-1]
  def last3(s) = s[-3..-1]
  def excl(s, a, b) = s[a...b]
  def incl(s, a, b) = s[a..b]
  def window = @buf[@pos...@lim]
  def set_window(p, l) = (@pos = p; @lim = l)
  def big(s) = s[0..(2**62)]
  def bignum(s) = s[0..(2**70)]
  def float_end(s) = s[0..2.5]
end

o = SL.new
S = "abcdefghij"
A = (1..10).to_a
t("head, hot")                           { warm { |i| o.head("s#{i}abcdefg") } }
t("head of short and empty")             { [o.head("abc"), o.head(""), o.head(S)] }
t("tail")                                { warm { o.tail(S) }; [o.tail(S), o.tail("a"), o.tail("")] }
t("last3")                               { warm { o.last3(S) }; [o.last3(S), o.last3("ab"), o.last3("")] }
t("incl ends")                           { warm { |i| o.incl(S, i % 3, 5) }; [[0, 0], [3, 2], [10, 12], [11, 12], [-10, -1], [-11, 3], [2, -20], [5, 5]].map { |a, b| o.incl(S, a, b) } }
t("excl ends")                           { warm { |i| o.excl(S, i % 3, 5) }; [[0, 0], [3, 2], [10, 12], [11, 12], [-10, -1], [-11, 3], [2, 2], [0, 10]].map { |a, b| o.excl(S, a, b) } }
t("arrays")                              { warm { o.head(A) }; [o.head(A), o.tail(A), o.last3(A), o.incl(A, 10, 12), o.incl(A, 11, 12), o.excl([], 0, 1), o.tail([])] }
t("array result is new")                 { a = [1, 2, 3]; r = o.tail(a); r << 9; [a, r, r.class] }
t("multi-byte")                          { s = "äöüßé€x"; warm { o.head(s) }; [o.head(s), o.last3(s), o.head(s).encoding, o.excl(s, 2, 4)] }
t("binary")                              { s = "\xff\xfe\x00abc".b; [o.head(s), o.last3(s).encoding] }
t("broken UTF-8")                        { s = "ab\xffcd"; [o.head(s), o.incl(s, 2, 3), o.head(s).valid_encoding?] }
t("UTF-16LE")                            { s = "abcdef".encode("UTF-16LE"); [o.head(s).encode("UTF-8"), o.head(s).encoding] }
t("frozen source, unfrozen result")      { s = "abcdefghij".freeze; r = o.head(s); [r, r.frozen?, r.equal?(s)] }
t("result independent")                  { s = +"abcdefghij"; r = o.tail(s); r << "!"; s << "?"; [s, r] }
t("window, hot")                         { warm { o.window } }
t("window moved")                        { o.set_window(0, 3); a = o.window; o.set_window(8, 20); [a, o.window] }
t("window ends of other types")          { w = SL.new; warm { w.window }; r = []; [[1.5, 4], [nil, 3], [2, 2**70], [-3, -1]].each { |p, l| w.set_window(p, l); r << (w.window rescue $!.class) }; r }
t("big end")                             { warm { o.big(S) }; o.big(S) }
t("Bignum end")                          { o.bignum(S) }
t("Float end")                           { o.float_end(S) }
t("nil receiver")                        { o.head(nil) }
t("a Hash receiver")                     { o.head({ 0..6 => :range, 0 => :zero }) }
t("an Integer receiver")                 { o.head(255) }
t("String subclass")                     { c = Class.new(String); r = o.head(c.new("abcdefghij")); [r, r.class] }
t("Array subclass")                      { c = Class.new(Array); r = o.head(c[1, 2, 3]); [r, r.class] }
t("String subclass with []")             { c = Class.new(String) { def [](*) = :sub }; o.head(c.new("abc")) }
t("singleton []")                        { s = +"abcdefghij"; def s.[](*) = :single; [o.head(s), o.head("abcdefghij")] }

class String
  alias_method :__orig_aref, :[]
  def [](*a) = :redefined
end
t("String#[] redefined")                 { [o.head(S), o.head(A)] }
class String
  alias_method :[], :__orig_aref
end
class Array
  alias_method :__orig_aref, :[]
  def [](*a) = :aredefined
end
t("Array#[] redefined")                  { [o.head(S), o.head(A)] }
class Array
  alias_method :[], :__orig_aref
end
t("restored")                            { [o.head(S), o.head(A)] }

module SliceRefinement
  refine String do
    def [](*) = :refined
  end
end
class SL
  using SliceRefinement
  def refined(s) = s[0..2]
end
t("refined")                             { warm { o.refined(S) } }

# one end left open: `s[a..]', `s[a...]', `s[..b]', `s[...b]', `s[a..nil]' (JitCompiler.IsOpenEnd, IR_JIT_OPEN_RANGE_SLICE)
class SLO
  def from(s, a) = s[a..]
  def from_x(s, a) = s[a...]
  def upto(s, b) = s[..b]
  def below(s, b) = s[...b]
  def from_nil(s, a) = s[a..nil]
  def ivar_from(s) = s[@pos..]
  def initialize = (@pos = 2)
  attr_writer :pos
end
class ArraySubO < Array; end
so = SLO.new
t("s[a..]")                 { warm { |i| so.from("abcdef", i % 7) }; [so.from("abcd", 1), so.from("abcd", 4), so.from("abcd", 5), so.from("abcd", -2), so.from("abcd", -5)] }
t("s[a...]")                { warm { |i| so.from_x("abcdef", i % 7) }; [so.from_x("abcd", 1), so.from_x("abcd", 4), so.from_x("abcd", 5)] }
t("s[..b]")                 { warm { |i| so.upto("abcdef", i % 7) }; [so.upto("abcd", 1), so.upto("abcd", -2), so.upto("abcd", -5), so.upto("abcd", 9)] }
t("s[...b]")                { warm { |i| so.below("abcdef", i % 7) }; [so.below("abcd", 2), so.below("abcd", 0), so.below("abcd", -1)] }
t("s[a..nil]")              { warm { |i| so.from_nil("abcdef", i % 7) }; so.from_nil("abcd", 2) }
t("Array a[a..], a[..b]")   { warm { |i| so.from([1, 2, 3], i % 4); so.upto([1, 2, 3], i % 4) }; [so.from([1, 2, 3], 1), so.from([1, 2, 3], 3), so.from([1, 2, 3], 4), so.upto([1, 2, 3], -2), so.below([1, 2, 3], 1)] }
t("Array subclass")         { r = so.from(ArraySubO[1, 2, 3], 1); [r, r.class] }
t("@pos..")                 { warm { so.ivar_from("abcdef") }; so.pos = -1; r = so.ivar_from("abc"); so.pos = 2; [r, so.ivar_from("abcd")] }
t("not an Integer end")     { [so.from("abcd", 1.0), (so.from("abcd", "1") rescue $!.class), so.upto([1, 2, 3], 1.9)] }
t("a multibyte String")     { [so.from("héllo", 1), so.upto("héllo", 1), so.below("日本語", 2)] }
class String
  alias_method :__orig_aref_o, :[]
  def [](*a) = :redefined
end
t("String#[] redefined")    { [so.from("abcd", 1), so.upto("abcd", 1)] }
class String
  alias_method :[], :__orig_aref_o
end
t("String#[] restored")     { [so.from("abcd", 1), so.upto("abcd", 1)] }
