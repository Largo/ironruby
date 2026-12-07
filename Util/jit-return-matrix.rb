# Differential matrix for `return a, b' in methods the method JIT compiles (JitCompiler.IsReturnOfValues, EmitReturn): the
# new Array of the values. Run under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/jit-return-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-return-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-return-matrix.rb > /tmp/nojit.txt
#   IR_JIT_RETURN_VALUES=0 ./ir.sh Util/jit-return-matrix.rb > /tmp/off.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt && diff /tmp/mri.txt /tmp/off.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-return-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep RV
# The traps: a new Array on every call (a change to one is not the next one's), the values' order and types (Integer,
# Float, nil, a String, an object), a conditional return beside the method's own value, a deopt after the Array is made, five
# values and six, a splat among them (not taken), a return through an ensure (not taken), destructuring the result.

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

class RV
  def initialize = (@user = "u"; @host = nil; @port = 80)
  attr_writer :user, :host
  def authority
    return @user, @host, @port if @user || @host || @port
  end
  def pair(a, b) = (return a, b)
  def typed(a) = (return a, a * 2, a + 0.5, nil)
  def cond(a)
    return a, :neg if a < 0
    [a]
  end
  def five(a) = (return a, a, a, a, a)
  def six(a) = (return a, a, a, a, a, a)
  def splat(a) = (return a, *[a])
  def splat_only(a) = (return *a)
  def big(a) = (return a * 3_000_000_000, a)
  def ensured(a)
    return a, 1
  ensure
    @port = a
  end
  def destructure(a)
    x, y = pair(a, a + 1)
    x + y
  end
end

o = RV.new
t("authority")                                     { warm { o.authority }; o.authority }
t("authority, all nil")                            { o.user = nil; o.host = nil; r = o.instance_eval { @port = nil; authority }; o.user = "u"; o.instance_eval { @port = 80 }; r }
t("pair")                                          { warm { |i| o.pair(i, :s) }; [o.pair(1, "x"), o.pair(nil, 2.5)] }
t("a new Array each call")                         { a = o.pair(1, 2); a << 3; [a, o.pair(1, 2), o.pair(1, 2).equal?(o.pair(1, 2))] }
t("typed values")                                  { warm { |i| o.typed(i) }; [o.typed(3), o.typed(1.5)] }
t("conditional return")                            { warm { |i| o.cond(i - 150) }; [o.cond(-1), o.cond(2)] }
t("five values")                                   { warm { |i| o.five(i) }; o.five(:x) }
t("six values (not taken)")                        { warm { |i| o.six(i) }; o.six(:x) }
t("a splat among them (not taken)")                { warm { |i| o.splat(i) }; o.splat(:x) }
t("return *a (not taken)")                         { warm { |i| o.splat_only([i]) }; [o.splat_only([1, 2]), o.splat_only(nil)] }
t("deopt: overflow while making it")               { warm { |i| o.big(i) }; [o.big(2), o.big(2**62)] }
t("through an ensure (not taken)")                 { warm { |i| o.ensured(i) }; [o.ensured(7), o.instance_eval { @port }] }
t("destructured by the caller")                    { warm { |i| o.destructure(i) }; o.destructure(10) }
puts "end"
