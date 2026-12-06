# Differential matrix for comparisons with a Symbol literal in methods the method JIT compiles (`tk[:kind] == :on_nl',
# `:on_nl == tk[:kind]', `options[:domain] == :both'; JitCompiler.IsSymbolComparison, JitRuntime.IsIdentical). Run
# under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/jit-symeq-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-symeq-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-symeq-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-symeq-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep SE
# The traps: the other side is not a Symbol (a String, whose == is its own, nil, a number, an object with an == of its
# own, a BasicObject), Symbol#== redefined or refined, the receiver being the Symbol (whose == is asked) or the other
# side (whose == is).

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

class Eqq
  def ==(o) = :custom
end

class SE
  def initialize(h = { domain: :both }); @options = h; end
  def options = @options
  def nl?(tk) = tk[:kind] == :on_nl
  def nl_left?(tk) = :on_nl == tk[:kind]
  def not_nl?(tk) = tk[:kind] != :on_nl
  def same?(tk) = tk[:kind].equal?(:on_nl)
  def both? = options[:domain] == :both
  def plain(x) = x == :s
end

o = SE.new
NL = { kind: :on_nl }
SP = { kind: :on_sp }
t("nl?, hot")                            { warm { |i| o.nl?(i.odd? ? NL : SP) } }
t("nl? of other kinds")                  { [:on_nl, :x, "on_nl", nil, 1, 1.5, [:on_nl]].map { |k| o.nl?({ kind: k }) } }
t("nl_left?, hot")                       { warm { |i| o.nl_left?(i.odd? ? NL : SP) } }
t("nl_left? of other kinds")             { [:on_nl, "on_nl", nil, 1, Eqq.new].map { |k| o.nl_left?({ kind: k }) } }
t("not_nl?")                             { warm { o.not_nl?(SP) }; [o.not_nl?(NL), o.not_nl?({ kind: "on_nl" }), o.not_nl?({})] }
t("same?")                               { warm { o.same?(NL) }; [o.same?(NL), o.same?({ kind: "on_nl" })] }
t("both?")                               { warm { o.both? }; [o.both?, SE.new({ domain: :local }).both?, SE.new({}).both?] }
t("plain")                               { warm { |i| o.plain(i.odd? ? :s : :t) }; [o.plain(:s), o.plain("s"), o.plain(nil), o.plain(Eqq.new)] }
t("an object with its own ==")           { o.nl?({ kind: Eqq.new }) }
t("a BasicObject")                       { [o.nl?({ kind: BasicObject.new }), o.nl_left?({ kind: BasicObject.new })] }
class Symbol
  alias_method :__orig_eq, :==
  def ==(o) = :symbol_redefined
end
t("Symbol#== redefined")                 { [o.nl?(NL), o.nl_left?(NL), o.plain(:s)] }
class Symbol
  alias_method :==, :__orig_eq
end
t("Symbol#== restored")                  { [o.nl?(NL), o.nl_left?(NL), o.plain(:s)] }

module SymEqRefinement
  refine Symbol do
    def ==(o) = :refined
  end
end
class SE
  using SymEqRefinement
  def refined(tk) = tk[:kind] == :on_nl
end
t("refined")                             { warm { o.refined(NL) } }

# nil, true and false literals, whose == is identity as a Symbol's is (JitCompiler.LiteralComparisons, IR_JIT_LITERAL_EQ)
class LE
  def initialize = (@flag = true)
  attr_writer :flag
  def wrap?(opts) = opts[:wrap] != false
  def is_false(opts) = opts[:wrap] == false
  def left_false(opts) = false == opts[:wrap]
  def nil_eq(opts) = opts[:k] == nil
  def nil_ne(opts) = opts[:k] != nil
  def true_eq(opts) = opts[:k] == true
  def ivar_true = @flag == true
  def equal_nil(opts) = opts[:k].equal?(nil)
end
class OwnEqLE
  def ==(o) = :own
end
le = LE.new
H_T = { wrap: true, k: true }
H_F = { wrap: false, k: false }
H_N = {}
t("!= false")                            { warm { |i| le.wrap?(i.odd? ? H_T : H_F) }; [le.wrap?(H_T), le.wrap?(H_F), le.wrap?(H_N)] }
t("== false")                            { warm { |i| le.is_false(i.odd? ? H_T : H_F) }; [le.is_false(H_F), le.is_false(H_N)] }
t("false ==, receiver the literal")      { warm { |i| le.left_false(i.odd? ? H_T : H_F) }; [le.left_false(H_F), le.left_false({ wrap: "x" })] }
t("== nil")                              { warm { |i| le.nil_eq(i.odd? ? H_T : H_N) }; [le.nil_eq(H_N), le.nil_eq(H_F)] }
t("!= nil")                              { warm { |i| le.nil_ne(i.odd? ? H_T : H_N) }; [le.nil_ne(H_N), le.nil_ne(H_T)] }
t("== true")                             { warm { |i| le.true_eq(i.odd? ? H_T : H_F) }; [le.true_eq(H_T), le.true_eq(H_N)] }
t("@flag == true")                       { warm { le.ivar_true }; le.flag = nil; r = le.ivar_true; le.flag = true; [r, le.ivar_true] }
t("equal?(nil)")                         { warm { |i| le.equal_nil(i.odd? ? H_T : H_N) }; le.equal_nil(H_N) }
t("a String on the other side")          { [le.wrap?({ wrap: "false" }), le.nil_eq({ k: "" }), le.true_eq({ k: "true" })] }
t("an Integer")                          { [le.wrap?({ wrap: 0 }), le.nil_eq({ k: 0 }), le.is_false({ wrap: 0.0 })] }
t("an object with its own ==")           { [le.wrap?({ wrap: OwnEqLE.new }), le.nil_eq({ k: OwnEqLE.new }), le.true_eq({ k: OwnEqLE.new })] }
t("a BasicObject")                       { b = BasicObject.new; [le.nil_eq({ k: b }), le.wrap?({ wrap: b })] }
t("an Array, a Hash")                    { [le.nil_eq({ k: [] }), le.nil_eq({ k: {} }), le.is_false({ wrap: [false] })] }
class FalseClass
  alias_method :__orig_eq_le, :==
  def ==(o) = :false_eq
end
t("FalseClass#== redefined")             { [le.wrap?(H_F), le.is_false(H_F), le.left_false(H_F)] }
class FalseClass
  alias_method :==, :__orig_eq_le
end
t("FalseClass#== restored")              { [le.wrap?(H_F), le.left_false(H_F)] }
class NilClass
  alias_method :__orig_eq_le, :==
  def ==(o) = :nil_eq
end
t("NilClass#== redefined")               { [le.nil_eq(H_N), le.nil_ne(H_N), le.equal_nil(H_N)] }
class NilClass
  alias_method :==, :__orig_eq_le
end
t("NilClass#== restored")                { [le.nil_eq(H_N), le.nil_ne(H_N)] }
