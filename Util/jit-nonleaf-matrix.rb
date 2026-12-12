# Differential matrix for calls of methods that are no leaf, taken by the screen where the typed body may make a call
# that runs Ruby code (IR_JIT_NONLEAF_CALLS: JitScreen.WalkCall admits `m(...)', `self.m(...)', `o.m(...)' and `@o.m(...)'
# at the end of a statement of a body that resumes, as the body's value, or as an argument of a call there; the
# compiler makes them through their site when the callee has no typed body, EmitSelfSiteCall and EmitReceiverSiteCall).
# Each caller runs hot, past the JIT's thresholds, and then meets a callee that recurses, raises, redefines what the
# caller does next, looks at its caller, is missing, private or of another class. Run it under CRuby and under ./ir.sh
# with the switch on and off and the tiers off:
#
#   ruby Util/jit-nonleaf-matrix.rb > /tmp/mri.txt
#   IR_CONFIG=Release ./ir.sh Util/jit-nonleaf-matrix.rb > /tmp/on.txt
#   IR_JIT_NONLEAF_CALLS=0 IR_CONFIG=Release ./ir.sh Util/jit-nonleaf-matrix.rb > /tmp/off.txt
#   IR_CONFIG=Release ./ir.sh -X:NoJIT -X:NoOSR Util/jit-nonleaf-matrix.rb > /tmp/notiers.txt

def t(label)
  print label.ljust(64), ' => '
  begin
    v = yield
    puts "#{v.inspect} (#{v.class})"
  rescue Exception => e
    puts "#{e.class}: #{e.message.sub(/ for an instance of .*| for #<.*/, '')}"
  end
end

N = 3000
$mode = nil

# a set with a `put' that is no leaf (it calls another method, which calls a third)
class Seen
  def initialize; @h = {}; @calls = 0; end
  attr_reader :calls
  def put(k, v)
    @calls += 1
    note(k)
    old = @h[k]
    @h[k] = v
    old
  end
  def note(k) = check(k)
  def check(k)
    case $mode
    when :raise then raise ArgumentError, "from check #{k}"
    when :caller then $where = caller(0, 4).map { |l| l[/'.*'/] }
    when :redefine then Walker.class_eval { def visit(v) = (@log << [:redefined, v]; nil) }
    when :remove then Walker.class_eval { remove_method :mark }
    end
    k
  end
end

class Walker
  attr_reader :log
  def initialize; @log = []; @marks = 0; @seen = Seen.new; end
  def marks = @marks
  def mark(v)
    @marks += 1
    @log << v if v % 97 == 0
    nil
  end
  def visit(v)
    mark(v)
    tally(v)
    nil
  end
  def tally(v) = (@log << [:tally, v] if v % 501 == 0)

  # the shape of CD's recurse: a non-leaf call on a local in `return if', non-leaf calls on self, recursion
  def walk(seen, v, depth)
    return if depth > 3
    return if seen.put(v, true)
    visit(v)
    walk(seen, v + 1, depth + 1)
    walk(seen, v * 2, depth + 1)
  end

  # a non-leaf call as an argument of a call that ends a statement, and as the body's value
  def wrap(seen, v)
    @log << describe(seen.put(v, :w))
    visit(v)
  end
  def describe(x) = (x.nil? ? :fresh : [:old, x])

  # on an instance variable
  def via_ivar(v)
    return :dup if @seen.put(v, 1)
    visit(v)
    :ok
  end
end

# a walker whose `visit' is private from the start: the warmed walk calls it on self through its site
class PrivWalker
  attr_reader :marks
  def initialize = (@marks = 0)
  def walk(seen, v, depth)
    return if depth > 3
    return if seen.put(v, true)
    visit(v)
    walk(seen, v + 1, depth + 1)
  end
  def mark(v) = (@marks += 1 if v)
  private def visit(v) = (mark(v); nil)
end
$pw = PrivWalker.new
N.times { |k| $pw.walk(Seen.new, k % 60, 0) }

$w = Walker.new
s0 = Seen.new
N.times { |k| $w.walk(s0, k % 400, 0); $w.wrap(Seen.new, k); $w.via_ivar(k % 700) }

def fresh_hot
  w = Walker.new
  N.times { |k| w.walk(Seen.new, k % 50, 0); w.wrap(Seen.new, k); w.via_ivar(k % 30) }
  w
end

t('after the hot loop') { [$w.marks, $w.log.size, s0.calls, $w.log.last] }
t('walk on a fresh set') { w = Walker.new; s = Seen.new; w.walk(s, 3, 0); [w.marks, s.calls, w.log] }
t('wrap: the value, the argument') { w = Walker.new; s = Seen.new; [w.wrap(s, 5), w.wrap(s, 5), w.log] }
t('via an ivar') { w = Walker.new; [w.via_ivar(1), w.via_ivar(1), w.via_ivar(2), w.marks] }

t('a callee raises inside the walk') {
  w = fresh_hot; s = Seen.new
  $mode = :raise
  r = (w.walk(s, 7, 0) rescue $!.message)
  $mode = nil
  [r, w.marks, s.calls]
}
t('a callee looks at its caller') {
  w = fresh_hot; s = Seen.new
  $mode = :caller
  w.walk(s, 9, 3)
  $mode = nil
  $where
}
t('a callee redefines what the caller calls next') {
  w = fresh_hot; s = Seen.new
  $mode = :redefine
  w.walk(s, 11, 2)
  $mode = nil
  r = [w.marks, w.log.last(4)]
  Walker.class_eval { def visit(v) = (mark(v); tally(v); nil) }
  r
}
t('a callee removes the method the caller calls next') {
  w = fresh_hot; s = Seen.new
  $mode = :remove
  r = [(w.walk(s, 13, 2) rescue $!.class), w.marks]
  $mode = nil
  Walker.class_eval { def mark(v) = (@marks += 1; @log << v if v % 97 == 0; nil) }
  r << w.walk(Seen.new, 1, 3) << w.marks
}
t('the receiver of another class') {
  w = fresh_hot
  h = Class.new { def put(k, v) = (k == 4 ? :seen : nil) }.new
  [w.walk(h, 4, 0), w.walk(h, 5, 2), w.marks, w.wrap(h, 4), w.log.last]
}
t('the receiver without the method: method_missing, NoMethodError') {
  w = fresh_hot
  mm = Class.new { def method_missing(n, *a) = (n == :put ? nil : super); def respond_to_missing?(*) = true }.new
  [w.walk(mm, 6, 3), (w.walk(Object.new, 6, 3) rescue $!.class), w.marks]
}
t('the receiver\'s method private') {
  w = fresh_hot
  pr = Class.new { private def put(_k, _v) = nil }.new
  [(w.walk(pr, 6, 3) rescue $!.class), w.marks]
}
t('the receiver nil') { w = fresh_hot; [(w.walk(nil, 6, 3) rescue $!.class), (w.wrap(nil, 2) rescue $!.class)] }
t('the callee on self made private') {
  w = fresh_hot
  Walker.class_eval { private :visit }
  r = [w.walk(Seen.new, 2, 3), w.marks]
  Walker.class_eval { public :visit }
  r
}
t('a callee on self private from the start') { pw = $pw; [pw.walk(Seen.new, 2, 0), pw.marks, (pw.visit(1) rescue $!.class)] }
t('hot again') { w = fresh_hot; [w.marks, w.log.size, w.via_ivar(1)] }
