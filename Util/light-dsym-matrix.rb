# Differential matrix for methods whose body makes an interpolated Symbol (:"get_#{x}", %I[a#{x}], {"k#{x}": v}) and
# runs without a scope (a light frame: MethodDefinition.LightSymbolEnabled, StringConstructor.SymbolFactory,
# RubyOps.CreateSymbolOf). Run it under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/light-dsym-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/light-dsym-matrix.rb > /tmp/on.txt
#   IR_LIGHT_DSYM=0 ./ir.sh Util/light-dsym-matrix.rb > /tmp/off.txt
#   IR_LIGHT_FRAMES=0 ./ir.sh Util/light-dsym-matrix.rb > /tmp/nolight.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/light-dsym-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/on.txt && diff /tmp/mri.txt /tmp/off.txt && ...
#
# Every probe runs N times and reports each distinct answer once, so the interpreted body, the compiled one and a site
# whose rule is already bound all meet the case. The traps: what #to_s each part is asked (a String, nil, an Integer, a
# user class, #to_s answering a non-String, raising, method_missing), one part and two (the M helpers) and many (the N
# helper), the Symbol's identity (the same as String#to_sym's, every call), bytes not valid in the encoding (EncodingError)
# and a binary String, parts that read the frame (binding, local_variables, __method__, block_given?, caller), a part
# that yields, a Symbol made in a block and in a lambda, %I[] and a Hash's "k#{x}": key, send of one, threads, and last
# a refinement of #to_s.
#
#   IR_LIGHT_FRAMES=why ./ir.sh Util/light-dsym-matrix.rb 2>&1 >/dev/null | grep -a '^\[light\]'
#
# says which of the methods below are light frames.

N = 3000

def t(label)
  print label.ljust(52), ' => '
  seen = []
  begin
    N.times do |i|
      v = yield i
      seen << v unless seen.include?(v)
    end
    puts seen.map(&:inspect).join(', ')
  rescue Exception => e
    puts "#{seen.map(&:inspect).join(', ')} then #{e.class}: #{e.message[0, 70]}"
  end
end

class Named
  def to_s = "named"
end
class NotString
  def to_s = 42
end
class Raises
  def to_s = raise(ArgumentError, "no to_s")
end
class Ghost < BasicObject
  def method_missing(name, *) = name == :to_s ? "ghost" : super
  def respond_to_missing?(*) = true
end

def one(x) = :"get_#{x}"
def two(x, y) = :"#{x}_#{y}"
def many(a, b, c, d, e, f, g) = :"#{a}#{b}#{c}#{d}#{e}#{f}#{g}-#{a}#{b}#{c}#{d}#{e}#{f}#{g}"
def same(x) = :"s_#{x}".equal?("s_#{x}".to_sym)
def ident(x) = :"id_#{x}".object_id == :"id_#{x}".object_id
def bytes(s) = :"b#{s}"
def reads_binding(x) = :"#{x}_#{binding.local_variable_get(:x)}"
def reads_locals(x) = :"#{x}_#{local_variables.join}"
def reads_name(x) = :"#{__method__}_#{x}"
def reads_block(x) = :"#{x}_#{block_given?}"
def reads_caller(x) = :"#{x}_#{caller(0, 1)[0][/`?'?([a-z_]+)'$/, 1] || caller(0, 1)[0][/in '([^']+)'/, 1]}"
def yields(x) = :"#{x}_#{yield}"
def in_block(list) = list.map { |e| :"m_#{e}" }
def in_lambda(x)
  l = -> { :"l_#{x}" }
  l.call
end
def list(x) = %I[a#{x} b c#{x}d]
def key(x) = {"k#{x}": x}
def sends(o, x) = o.send(:"to_#{x}")
def returns_type(x) = :"#{x}".class
def frozen(x) = :"#{x}".frozen?
def encoding(x) = :"#{x}".encoding

t("one part, String")                              { |i| one("v#{i % 3}") }
t("one part, Integer, nil")                        { |i| [one(i % 2), one(nil)] }
t("one part, a user class")                        { one(Named.new) }
t("to_s answers a non-String")                     { one(NotString.new).to_s.sub(/0x\h+/, "XX") }
t("to_s raises")                                   { one(Raises.new) }
t("method_missing to_s")                           { one(Ghost.new) }
t("two parts")                                     { |i| two(i % 2, :s) }
t("many parts")                                    { |i| many(1, 2, 3, i % 2, "e", :f, nil) }
t("the same Symbol as to_sym")                     { |i| same(i % 3) }
t("one object each call")                          { |i| ident(i % 3) }
t("a binary String")                               { bytes("\xff".b).inspect }
t("bytes not valid in UTF-8")                      { bytes("\xff".dup.force_encoding("UTF-8")) }
t("an ASCII-only US-ASCII part")                   { [bytes("a".encode("US-ASCII")), bytes("a".encode("US-ASCII")).encoding] }
t("UTF-8 part")                                    { [bytes("é"), bytes("é").encoding] }
t("binding in a part")                             { |i| reads_binding(i % 2) }
t("local_variables in a part")                     { |i| reads_locals(i % 2) }
t("__method__ in a part")                          { reads_name(1) }
t("block_given? in a part")                        { [reads_block(1), reads_block(2) { }] }
t("caller in a part")                              { reads_caller(1) }
t("a part that yields")                            { |i| yields(i % 2) { i % 3 } }
t("in a block")                                    { |i| in_block([i % 2, :x]) }
t("in a lambda")                                   { |i| in_lambda(i % 2) }
t("%I[]")                                          { |i| list(i % 2) }
t("Hash key")                                      { |i| key(i % 2) }
t("send of one")                                   { |i| sends(i % 3, i.odd? ? "s" : "f") }
t("class, frozen, encoding")                       { |i| [returns_type(i % 2), frozen(i % 2), encoding(i % 2), encoding("é")] }
t("threads")                                       { 4.times.map { |k| Thread.new { 200.times.map { |j| two(k, j % 2) }.uniq } }.map(&:value) }

module RefineToS
  refine Integer do
    def to_s = "refined"
  end
end
using RefineToS
def r_after(x) = :"r_#{x}"
t("refined to_s, defined after using")             { [r_after(1), one(1)] }
puts "end"
