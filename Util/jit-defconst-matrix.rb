# Differential matrix for `defined?' of a constant in methods the method JIT compiles (JitCompiler.EmitDefinedConstantTest,
# JitRuntime.IsDefinedConstant): `defined?(C)', `defined?(::C)', `defined?(A::B)', `defined?(::A::B)', as a condition and as a
# value. Run under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/jit-defconst-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-defconst-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-defconst-matrix.rb > /tmp/nojit.txt
#   IR_JIT_DEFINED_CONST=0 ./ir.sh Util/jit-defconst-matrix.rb > /tmp/off.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt && diff /tmp/mri.txt /tmp/off.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-defconst-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep DC
# The traps: where the lookup starts (the lexical scope, then the class's ancestors, then Object), a constant defined or
# removed after the method is hot, an autoload (not loaded by defined?), a private constant through a qualifier, a deprecated
# one (no warning), const_missing (never called), a qualifier that is not a module, the String's identity and encoding.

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

TOP_DC = 1
module DCMixin
  MIXED = :mixed
end
class DCBase
  INHERITED = :inherited
end
module DCOuter
  LEXICAL = :lexical
  module Inner
    DEEP = :deep
  end
  class DC < DCBase
    include DCMixin
    OWN = :own
    def cond_own = defined?(OWN) ? 1 : 0
    def cond_lexical = defined?(LEXICAL) ? 1 : 0
    def cond_inherited = defined?(INHERITED) ? 1 : 0
    def cond_mixed = defined?(MIXED) ? 1 : 0
    def cond_top = defined?(TOP_DC) ? 1 : 0
    def cond_global = defined?(::TOP_DC) ? 1 : 0
    def cond_qualified = defined?(Inner::DEEP) ? 1 : 0
    def cond_qualified_global = defined?(::DCOuter::Inner::DEEP) ? 1 : 0
    def cond_missing = defined?(NOT_YET) ? 1 : 0
    def cond_removed = defined?(GOES_AWAY) ? 1 : 0
    def cond_not = !defined?(NOT_YET)
    def cond_and(x) = defined?(OWN) && x
    def unless_missing = (unless defined?(NOT_YET2) then :absent else :present end)
    def value_own = defined?(OWN)
    def value_missing = defined?(NOT_YET3)
    def value_qualified = defined?(Inner::DEEP)
    def value_bad_qualifier = defined?(NOT_A_MODULE::X)
    def value_private = defined?(DCPriv::HIDDEN)
    def value_deprecated = defined?(DCPriv::OLD)
    def value_autoload = defined?(DCAuto)
    def value_object = defined?(Object)
    def value_kernel_const = defined?(Kernel::Integer)
  end
  GOES_AWAY = 1
  NOT_A_MODULE = 5
end
module DCPriv
  HIDDEN = 1
  private_constant :HIDDEN
  OLD = 2
  deprecate_constant :OLD
end
class DCMissing
  def self.const_missing(name) = (puts "const_missing #{name}"; :from_missing)
  def probe = defined?(ABSENT)
end
autoload :DCAuto, "/no/such/dir/dc_auto_never_loaded"

o = DCOuter::DC.new
t("own")                                           { warm { o.cond_own } }
t("lexical")                                       { warm { o.cond_lexical } }
t("inherited")                                     { warm { o.cond_inherited } }
t("mixed in")                                      { warm { o.cond_mixed } }
t("top level")                                     { warm { o.cond_top } }
t("::C")                                           { warm { o.cond_global } }
t("A::B")                                          { warm { o.cond_qualified } }
t("::A::B::C")                                     { warm { o.cond_qualified_global } }
t("missing, hot")                                  { warm { o.cond_missing } }
DCOuter::DC.const_set(:NOT_YET, 1)
t("defined after hot")                             { o.cond_missing }
t("removed, before")                               { warm { o.cond_removed } }
DCOuter.send(:remove_const, :GOES_AWAY)
t("removed after hot")                             { o.cond_removed }
t("not")                                           { warm { o.cond_not } }
t("and")                                           { warm { |i| o.cond_and(i) } }
t("unless")                                        { warm { o.unless_missing } }
t("value own")                                     { warm { o.value_own } }
t("value frozen, encoding, same object")           { a = o.value_own; b = o.value_own; [a.frozen?, a.encoding, a.equal?(b)] }
t("value missing")                                 { warm { o.value_missing } }
t("value A::B")                                    { warm { o.value_qualified } }
t("value, qualifier not a module")                 { warm { o.value_bad_qualifier } }
t("value, private through a qualifier")            { warm { o.value_private } }
t("value, deprecated (no warning)")                { warm { o.value_deprecated } }
t("value, autoload not loaded")                    { warm { o.value_autoload } }
t("value Object")                                  { warm { o.value_object } }
t("value Kernel::Integer")                         { warm { o.value_kernel_const } }
t("const_missing not called")                      { warm { DCMissing.new.probe } }
DCOuter::Inner.send(:remove_const, :DEEP)
t("qualified, removed after hot")                  { [o.cond_qualified, o.value_qualified] }
DCOuter::DC.const_set(:NOT_YET3, 3)
t("value, defined after hot")                      { o.value_missing }
puts "end"
