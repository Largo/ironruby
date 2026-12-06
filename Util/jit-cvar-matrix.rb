# Differential matrix for `@@x' and `@@x = v' in methods the method JIT compiles (JitCompiler.EmitClassVariableRead and
# EmitClassVariableWrite, JitRuntime.ClassVariableRead and ClassVariableWrite). Run under CRuby and under ./ir.sh in every
# mode, and diff:
#
#   ruby Util/jit-cvar-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-cvar-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-cvar-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-cvar-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep CV
# The traps: where the lookup starts (the lexical module, singleton classes passed over: `def self.x', `class << self'),
# a variable inherited or from an included module, one not defined (NameError), one overtaken after the body is hot
# (RuntimeError), a frozen class (FrozenError), class_variable_set and remove_class_variable after hot, toplevel access,
# a define_method body and a module_eval'd String, `@@x ||=' and `@@x +='.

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

module CVMixin
  @@mixed = :from_module
  def mixed = @@mixed
end

class CVBase
  include CVMixin
  @@count = 0
  @@name = "base"
  def count = @@count
  def bump(x) = @@count = @@count + x
  def name = @@name
  def set_name(v) = @@name = v
  def missing = @@missing
  def self.class_count = @@count
  class << self
    def meta_name = @@name
  end
  define_method(:dm_count) { @@count }
  def memo = @@memo ||= :memo
  def add(x) = @@count += x
end
class CVSub < CVBase
  def sub_name = @@name
end
CVBase.module_eval "def evaled = @@name"

o = CVBase.new
s = CVSub.new
t("count, hot")                          { warm { o.count } }
t("bump, hot")                           { warm { |i| o.bump(1) }; [o.count, CVBase.class_variable_get(:@@count)] }
t("name and set_name")                   { warm { |i| o.set_name("n#{i}") }; [o.name, s.sub_name, CVBase.meta_name] }
t("inherited")                           { warm { s.sub_name }; o.set_name("again"); s.sub_name }
t("from an included module")             { warm { o.mixed } }
t("def self.x")                          { warm { CVBase.class_count } }
t("class << self")                       { warm { CVBase.meta_name } }
t("define_method")                       { warm { o.dm_count }; o.dm_count }
t("module_eval String")                  { warm { o.evaled } }
t("missing")                             { o.missing }
t("missing, hot")                        { warm { (o.missing rescue $!.class) } }
t("defined later")                       { CVBase.class_variable_set(:@@missing, 7); o.missing }
# (Read after remove_class_variable, CRuby 4.0.10 crashes - its class variable cache keeps the removed entry - so there is
# no output to compare with; IronRuby raises NameError in every mode.)
t("removed")                             { CVBase.send(:remove_class_variable, :@@missing); CVBase.class_variable_defined?(:@@missing) }
t("class_variable_set after hot")        { warm { o.count }; CVBase.class_variable_set(:@@count, 42); o.count }
t("||=")                                 { [o.memo, o.memo] }
t("+=")                                  { warm { o.add(1) }; o.count }

# overtaken: a variable defined in a subclass, then in its superclass
class CVOver
  def v = @@v
  def set_v(x) = @@v = x
end
class CVOverSub < CVOver
  @@v = :sub
  def sub_v = @@v
end
ov = CVOverSub.new
t("before it is overtaken")              { warm { ov.sub_v } }
CVOver.class_variable_set(:@@v, :base)
t("overtaken, read")                     { ov.sub_v }
t("overtaken, write")                    { ov.set_v(1); ov.sub_v }

# the module a hot site found the variable in, then a change above it (JitRuntime.ClassVariableSite keeps the module)
module CVIncM; @@w = :mixin; end
module CVPreM; @@u = :prepended; end
class CVKeep
  @@w = :keep
  @@u = :keep
  @@z = 0
  def w = @@w
  def u = @@u
  def z = @@z
  def set_z(x) = @@z = x
end
class CVKeepSub < CVKeep
  def sub_w = @@w
end
k = CVKeep.new
ks = CVKeepSub.new
t("kept, read and subclass read")        { warm { [k.w, ks.sub_w] } }
class CVKeepTop; @@w = :top; end
t("an unrelated class gains it")         { [k.w, ks.sub_w] }
CVKeep.include(CVIncM)
t("include brings it above, read")       { k.w }
t("include brings it above, subclass")   { ks.sub_w }
t("include brings it above, write")      { CVKeep.class_variable_get(:@@w) rescue $!.class }
t("kept, before prepend")                { warm { k.u } }
CVKeep.prepend(CVPreM)
t("prepend: the class is the front")         { k.u }
t("written from threads")                { warm { |i| k.set_z(i) }; 4.times.map { |j| Thread.new { 1000.times { |i| k.set_z(j * 1000 + i) } } }.each(&:join); k.z.is_a?(Integer) }
CVKeep.class_variable_set(:@@z, 99)
t("class_variable_set, then hot read")   { k.z }

# the walk is MRI's chain: a class or module before the modules prepended to it, so it is the "front" of an overtaken
# variable (RubyModule.TryResolveClassVariableNoRaise)
module CVOrdP1; @@a = :p1; end
class CVOrdA; @@a = :a; def a = @@a; end
class CVOrdB < CVOrdA; def b = @@a; end
module CVOrdQ2; @@b = :q2; end
module CVOrdM2; @@b = :m2; prepend CVOrdQ2; end
class CVOrdC; include CVOrdM2; def b = @@b; end
module CVOrdP3; @@c = :p3; end
module CVOrdP3b; @@c = :p3b; end
class CVOrdD; prepend CVOrdP3; prepend CVOrdP3b; def c = @@c; end
module CVOrdP5; @@e = :p5; end
class CVOrdE; def e = @@e; def set_e(v) = @@e = v; end
CVOrdE.prepend(CVOrdP5)
oa = CVOrdA.new
ob = CVOrdB.new
t("before a prepend brings it")          { warm { [oa.a, ob.b] } }
CVOrdA.prepend(CVOrdP1)
t("own prepend has it too")              { oa.a }
t("a superclass's prepend has it too")   { ob.b }
t("class_variable_get, the same")        { CVOrdA.class_variable_get(:@@a) }
t("an included module's prepend")        { warm { (CVOrdC.new.b rescue $!.message) } }
t("two prepends")                        { warm { (CVOrdD.new.c rescue $!.message) } }
t("only the prepend has it")             { warm { CVOrdE.new.e } }
t("written where it is found")           { warm { |i| CVOrdE.new.set_e(i) }; [CVOrdP5.class_variable_get(:@@e), CVOrdE.class_variables] }

# a frozen class
class CVFrozen
  @@x = 1
  def x = @@x
  def set_x(v) = @@x = v
end
f = CVFrozen.new
t("frozen, before")                      { warm { |i| f.set_x(i) }; f.x }
CVFrozen.freeze
t("frozen, write")                       { f.set_x(5) }
t("frozen, read")                        { f.x }

# at the top level
def toplevel_cvar = @@top
t("toplevel")                            { toplevel_cvar }
