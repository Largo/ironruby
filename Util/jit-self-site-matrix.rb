# Differential matrix for self calls made through their site in a typed body (IR_JIT_SELF_SITES: a method of the receiver
# with no typed body to bind - declined, or not compiled after the caller waited for it - is called as the generic body
# calls it, at the end of a statement of a body that resumes, JitCompiler.EmitSelfSiteCall) and for what CD's
# RedBlackTree#put needs around it (IR_JIT_CHAIN_OBJECTS: `x.parent.equal?(y)' on a chain of readers, `equal?' on a
# local nothing samples, its attribute reads after the first effect, and a private method of the name left out of the
# accessor agreement). Each method runs hot, past the JIT's thresholds, and then meets recursion, a callee redefined,
# removed or made private, a callee that raises, throws, returns from a block or redefines what the caller was compiled
# under, a block on the caller, objects of other classes. Run it under CRuby and under ./ir.sh with the switches on and
# off and the tiers off:
#
#   ruby Util/jit-self-site-matrix.rb > /tmp/mri.txt
#   IR_CONFIG=Release ./ir.sh Util/jit-self-site-matrix.rb > /tmp/on.txt
#   IR_JIT_SELF_SITES=0 IR_JIT_CHAIN_OBJECTS=0 IR_CONFIG=Release ./ir.sh Util/jit-self-site-matrix.rb > /tmp/off.txt
#   IR_CONFIG=Release ./ir.sh -X:NoJIT -X:NoOSR Util/jit-self-site-matrix.rb > /tmp/notiers.txt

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

class SNode
  attr_accessor :parent, :left, :right, :color, :num
  def initialize(num, color = :red); @num = num; @color = color; @parent = nil; @left = nil; @right = nil; end
  def inspect = "S#{@num}"
end

class Ins
  attr_reader :node, :fresh
  def initialize(node, fresh); @node = node; @fresh = fresh; end
end

# What STree#odd does when it logs, chosen by $mode, which (unlike a redefinition of odd) moves no method version:
# the compiled put that called odd is still the one running when odd returns.
$mode = nil
module Hook
  def self.run(tree, k)
    case $mode
    when :raise then raise ArgumentError, "from odd"
    when :throw then throw :out, [:thrown, k]
    when :bump then STree.class_eval { def bump = (@count += 100) }
    when :num then SNode.class_eval { def num = :painted }
    when :remove then STree.class_eval { remove_method :bump }
    when :private then STree.class_eval { private :bump }
    when :count then tree.instance_variable_set(:@count, 1000)
    when :root then tree.instance_variable_set(:@root, SNode.new(:other, :red))
    end
  end
end

# the tree's log: what odd appends to it runs the hook, which keeps odd itself a method the screen takes
class Log < Array
  def initialize(tree); super(); @tree = tree; end
  def <<(x)
    Hook.run(@tree, x[1]) if x.is_a?(Array) && x[0] == :odd
    super
  end
end

class STree
  attr_reader :root, :log
  def initialize; @root = nil; @log = Log.new(self); @count = 0; end

  def note(x) = (@log << x)
  def note2(a, b) = (@log << [a, b])
  def bump = (@count += 1)
  def count = @count

  # cold: called on a rare branch, so it has no typed body when the callers compile and is called through its site;
  # it calls put again for a num below -5 (recursion through the site)
  def odd(k)
    @log << [:odd, k]
    put(-k) if k < -5
    :odd
  end
  def odd2(k) = [:odd2, k]

  def insert(k)
    y = nil
    x = @root
    while x
      y = x
      x = k < x.num ? x.left : x.right
    end
    z = SNode.new(k)
    z.parent = y
    if y.nil?
      @root = z
    elsif k < y.num
      y.left = z
    else
      y.right = z
    end
    Ins.new(z, true)
  end

  # the shape of CD's put: a self call that binds, reads through chains, identity on them, a self call through its site
  def put(k)
    ins = insert(k)
    return nil unless ins.fresh
    x = ins.node
    while !x.equal?(@root) && x.parent.color == :red
      if x.parent.equal?(x.parent.parent && x.parent.parent.left)
        note(x.num)
        x.parent.color = :black
        x = x.parent
      else
        note2(x.num, x.parent.num)
        x.parent.color = :black
        x = x.parent
      end
    end
    @root.color = :black
    odd(k) if k < 0
    bump
    x.num
  end

  # the call through the site is the body's value
  def last(k) = (k < 0 ? odd2(k) : k)

  def down(n)
    return 0 if n == 0
    r = again(n - 1)
    r + 1
  end
  def again(n) = down(n)
end

# the methods hot again, under what the classes are now: a redefinition sends the compiled bodies back to profiling
def heat
  s = STree.new
  N.times { |k| s.put((k % 300 == 7) ? -(k % 5) - 1 : (k * 7919) % 1000); s.last(k) }
  s.down(3)
  nil
end

def restore
  $mode = nil
  STree.class_eval { def bump = (@count += 1); public :bump }
  SNode.class_eval { attr_accessor :num }
end

# a row for each $mode: put hot, then put(-1) runs odd in that mode
def mode_row(mode)
  heat
  s = STree.new; s.put(5); s.put(3)
  $mode = mode
  r = begin
    catch(:out) { s.put(-1) }
  rescue Exception => e
    [e.class, e.message.sub(/ for an instance of .*| for #<.*/, '')]
  end
  $mode = nil
  [r, s.count, s.root.color, s.log.last, (s.put(-4) rescue $!.class), s.count]
ensure
  restore
end

# identity and reads on chains in methods of their own, warmed on nodes and then given nil, an Integer and an object
# whose `left' is a private reader (defined here, before the warm-up: a private method is left out of the accessor
# agreement, and the read's class check meets it)
class PrivLeft
  attr_accessor :num
  def initialize = (@num = 50; @left = :hidden)
  private attr_reader :left
end
class Probe
  def same_up(a, b) = a.parent.equal?(b)
  def grand_same(a) = a.parent.equal?(a.parent.parent.left)
  def lefty(n) = n.parent.parent.left
end
PROBE = Probe.new
def probe_family
  a = SNode.new(1); a.parent = SNode.new(2); a.parent.parent = SNode.new(3); a.parent.parent.left = a.parent
  a
end
# the probes hot again: the rows between the warm-up and theirs move the method version, which sends a compiled Probe
# method back to profiling (it would meet its row generic)
def warm_probes = N.times { a = probe_family; PROBE.same_up(a, a.parent); PROBE.grand_same(a); PROBE.lefty(a) }
warm_probes

tree = STree.new
N.times { |k| num = (k % 300 == 7) ? -(k % 5) - 1 : (k * 7919) % 1000; tree.put(num); tree.last(num) }
tree.down(3)

t('the tree after the hot loop') { [tree.root, tree.count, tree.log.size, tree.root.color] }
t('put, a fresh num and an old one') { s = STree.new; [s.put(5), s.put(3), s.put(3), s.put(8), s.put(-1), s.put(-2), s.log, s.count] }
t('recursion through the site: put, odd, put') { s = STree.new; s.put(5); [s.put(-7), s.put(-9), s.log, s.count] }
t('the value of a call through its site is the body\'s') { s = STree.new; [s.last(-3), s.last(4), s.log] }
t('recursion through a site, five deep') { STree.new.down(5) }
t('recursion through a site, deep') { STree.new.down(2000) }

t('the callee raises') { mode_row(:raise) }
t('the callee throws past the caller') { mode_row(:throw) }
t('the callee redefines the method the caller calls next') { mode_row(:bump) }
t('the callee redefines a reader the caller reads after it') { mode_row(:num) }
t('the callee removes the method the caller calls next') { mode_row(:remove) }
t('the callee makes the next callee private: a self call') { mode_row(:private) }
t('the callee writes an ivar the caller reads after it') { mode_row(:count) }
t('the callee replaces the root the caller compared with') { mode_row(:root) }
t('the caller called with a block: the callee sees none') { heat; s = STree.new; s.put(5); s.put(3); [s.put(-1) { :blk }, s.log] }
t('the callee redefined on the class, then restored') {
  heat
  s = STree.new; s.put(5); s.put(3)
  STree.class_eval { alias_method :odd_saved, :odd; def odd(x) = (@log << [:redefined, x]) }
  r = [s.put(-1), s.log.last]
  STree.class_eval { alias_method :odd, :odd_saved }
  r << s.put(-4) << s.log.last
}
t('the callee removed: method_missing, then NoMethodError') {
  heat
  r = []
  s = STree.new; s.put(5); s.put(3)
  STree.class_eval { alias_method :odd_saved, :odd; remove_method :odd }
  r << (s.put(-1) rescue $!.class)
  STree.class_eval { def method_missing(n, *a) = (n == :odd ? [:mm, n] : super) }
  r << s.put(-4) << s.count
  STree.class_eval { remove_method :method_missing; alias_method :odd, :odd_saved }
  r << s.put(-3) << s.count
}

t('identity on a chain: nil, an Integer, a node') {
  warm_probes
  a = probe_family
  b = SNode.new(4); b.parent = 7
  c = SNode.new(6)
  d = probe_family; d.parent.parent.left = SNode.new(9)
  [PROBE.grand_same(a), PROBE.same_up(b, 7), PROBE.same_up(c, nil), PROBE.same_up(a, a), PROBE.grand_same(d),
   (PROBE.grand_same(c) rescue $!.class)]
}
t('equal? redefined on the class of a link') {
  heat
  s = STree.new; s.put(5); s.put(3)
  SNode.class_eval { def equal?(_o) = true }
  r = [s.put(-1), s.put(-4), s.count]
  SNode.class_eval { remove_method :equal? }
  r << s.put(-1)
}
t('a link of another class with a parent method of its own') {
  s = STree.new; s.put(5); s.put(3)
  odd = Class.new { def parent = nil; def color = :red; def num = 99 }.new
  def s.insert(_k) = Ins.new(SNode.new(42).tap { |n| n.parent = Class.new { def color = :red; def parent = nil; def num = 77; def left = nil; def color=(_c); end }.new }, true)
  [(s.put(-1) rescue $!.class), odd.parent]
}
t('a private reader of the name on another class') {
  warm_probes
  n = SNode.new(10); n.parent = SNode.new(20); n.parent.parent = PrivLeft.new
  [(PROBE.lefty(n) rescue $!.class), PROBE.lefty(probe_family), PROBE.same_up(n, n.parent)]
}
t('hot again after everything') {
  s = STree.new
  N.times { |k| s.put((k % 250 == 3) ? -(k % 7) - 1 : (k * 31) % 500) }
  [s.count, s.log.size, s.root.num, STree.new.down(10)]
}
