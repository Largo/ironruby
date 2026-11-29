# Differential matrix for `defined?(@x)' in methods the method JIT compiles (JitCompiler.EmitDefinedInstanceVariable,
# JitRuntime.HasInstanceVariable). Run under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/jit-defined-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-defined-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-defined-matrix.rb > /tmp/nojit.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-defined-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep DF
# The traps: a variable that is nil or false is defined, instance_variable_set and remove_instance_variable after the
# body is hot, a write the body itself made just before (and may hold back to its end), a frozen self, a self that is
# no plain object, the memo idiom. (The String's encoding and identity differ from CRuby's on every build: not here.)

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

class DF
  def d_a = defined?(@a)
  def has_a = defined?(@a) ? 1 : 0
  def not_a = !defined?(@a)
  def a_and = defined?(@a) && @a
  def memo(x)
    return @memo if defined?(@memo)
    @memo = x * 2
  end
  def write_then(x)
    @w = x
    defined?(@w) ? @w : -1
  end
  def write_other(x)
    @w2 = x
    defined?(@other) ? 1 : 0
  end
  def setter(x) = @a = x
  def loop_defined(n)
    i = 0
    c = 0
    while i < n
      c += 1 if defined?(@a)
      i += 1
    end
    c
  end
  define_method(:dm_defined) { defined?(@a) ? :yes : :no }
end

o = DF.new
t("unset, hot")                          { warm { o.has_a } }
t("unset")                               { [o.d_a, o.not_a, o.a_and] }
t("set to nil")                          { o.setter(nil); [o.d_a, o.has_a, o.not_a, o.a_and] }
t("set to false")                        { o.setter(false); [o.d_a, o.has_a, o.a_and] }
t("set to 5")                            { o.setter(5); [o.d_a, o.has_a, o.a_and] }
t("the String")                          { s = o.d_a; [s, s.frozen?, s.class] }
t("removed after hot")                   { warm { o.has_a }; o.remove_instance_variable(:@a); [o.d_a, o.has_a] }
t("instance_variable_set after hot")     { warm { o.has_a }; o.instance_variable_set(:@a, 1); [o.d_a, o.has_a] }
t("memo")                                { q = DF.new; [warm { |i| q.memo(i + 1) }, q.memo(100)] }
t("memo, a fresh object each time")      { warm { |i| DF.new.memo(i) } }
t("a write, then defined? of it")        { q = DF.new; [warm { |i| q.write_then(i) }, q.write_then(7)] }
t("a write, then defined? of another")   { q = DF.new; r = warm { |i| q.write_other(i) }; q.instance_variable_set(:@other, 1); [r, q.write_other(1)] }
t("frozen self")                         { q = DF.new; q.setter(1); warm { q.has_a }; q.freeze; [q.has_a, (q.write_then(1) rescue $!.class)] }
t("a loop")                              { q = DF.new; [q.loop_defined(2000), (q.setter(1); q.loop_defined(2000))] }
t("define_method")                       { q = DF.new; [warm { q.dm_defined }, (q.setter(1); q.dm_defined)] }

class Integer
  def int_defined = defined?(@a) ? :yes : :no
end
class StrSub < String
  def sub_defined = defined?(@a) ? :yes : :no
  def sub_set = @a = 1
end
t("self an Integer")                     { warm { |i| i.int_defined } }
t("self a String subclass")              { s = StrSub.new("x"); r = warm { s.sub_defined }; s.sub_set; [r, s.sub_defined] }

# the value form is `defined?(@a).freeze' (PrismAstBridge). (With String#freeze redefined IronRuby calls it and CRuby does
# not, on every build: a difference of the bridge's, not here.)
q = DF.new
q.setter(1)
t("the value form, hot")                 { [warm { q.d_a }, q.d_a.frozen?, DF.new.d_a] }
