# Differential matrix for attribute reads and writes through a chain of readers in a typed body (IR_JIT_ATTR_CHAINS:
# JitScreen takes `x.parent.color' and `x.parent.left = y', JitCompiler.TrySample samples `x.parent' through the reader
# variable of x's sample, and an unsampled chain uses the accessor every class agrees on). Each method runs hot, past
# the JIT's thresholds, and then meets what must take the generic path or raise as it does: a nil link, an object of
# another class, a reader or writer redefined, made private, given a singleton method, a frozen object,
# method_missing, a chain three deep. Run it under CRuby and under ./ir.sh with the switch on and off and the tiers off:
#
#   ruby Util/jit-attr-chain-matrix.rb > /tmp/mri.txt
#   IR_CONFIG=Release ./ir.sh Util/jit-attr-chain-matrix.rb > /tmp/on.txt
#   IR_JIT_ATTR_CHAINS=0 IR_CONFIG=Release ./ir.sh Util/jit-attr-chain-matrix.rb > /tmp/off.txt
#   IR_CONFIG=Release ./ir.sh -X:NoJIT -X:NoOSR Util/jit-attr-chain-matrix.rb > /tmp/notiers.txt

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

class CNode
  attr_accessor :parent, :left, :right, :color, :key
  def initialize(key, color = :red); @key = key; @color = color; @parent = nil; @left = nil; @right = nil; end
  def inspect = "N#{@key}"
end

class Ops
  def grand_color(x) = x.parent.parent.color
  def parent_color(x) = x.parent.color
  def paint_parent(x, c); x.parent.color = c; x.parent.color; end
  def link_left(x, y); x.parent.left = y; y; end
  def deep(x) = x.parent.left.key
  def relink(x, y); x.left.parent = y if x.left; x.left && x.left.parent; end
  def uncle(x)
    if x.parent.equal?(x.parent.parent.left)
      x.parent.parent.right
    else
      x.parent.parent.left
    end
  end
  def rotate_left(root, x)
    y = x.right
    x.right = y.left
    y.left.parent = x if y.left
    y.parent = x.parent
    if x.parent
      if x.equal?(x.parent.left)
        x.parent.left = y
      else
        x.parent.right = y
      end
    else
      root = y
    end
    y.left = x
    x.parent = y
    root
  end
end

def family
  g = CNode.new(1, :black); p = CNode.new(2); u = CNode.new(3, :black); c = CNode.new(4)
  g.left = p; g.right = u; p.parent = g; u.parent = g; p.left = c; c.parent = p
  [g, p, u, c]
end

o = Ops.new
N.times do |k|
  _g, _p, _u, c = family
  o.grand_color(c); o.parent_color(c); o.paint_parent(c, k.even? ? :red : :black); o.link_left(c, CNode.new(k))
  o.deep(c); o.uncle(c); r = CNode.new(k); r.left = CNode.new(-k) if k % 3 == 1; o.relink(r, c)
  a = CNode.new(10, :black); b = CNode.new(20); d = CNode.new(15)
  a.right = b; b.parent = a; b.left = d; d.parent = b
  o.rotate_left(a, a)
end

t('reads through two and three readers, hot') { _g, _p, _u, c = family; [o.grand_color(c), o.parent_color(c), o.deep(c), o.uncle(c)] }
t('a write through a reader') { _g, p, _u, c = family; [o.paint_parent(c, :black), p.color, o.link_left(c, :z), p.left] }
t('a rotation, then the tree') {
  a = CNode.new(10, :black); b = CNode.new(20); d = CNode.new(15)
  a.right = b; b.parent = a; b.left = d; d.parent = b
  root = o.rotate_left(a, a)
  [root, root.left, root.left.right, d.parent, a.parent, root.parent]
}
t('a rotation below a parent, left and right side') {
  top = CNode.new(0, :black); a = CNode.new(10); b = CNode.new(20)
  top.right = a; a.parent = top; a.right = b; b.parent = a
  r1 = o.rotate_left(top, a)
  top2 = CNode.new(30, :black); a2 = CNode.new(10); b2 = CNode.new(20)
  top2.left = a2; a2.parent = top2; a2.right = b2; b2.parent = a2
  r2 = o.rotate_left(top2, a2)
  [r1, top.right, b.left, r2, top2.left, b2.parent]
}
t('a chain the profile saw only nil in, then nodes and others') {
  # the compiled store on a node first, before the classes below move the method version (an Up's `parent=' is no
  # accessor: once it is defined, relink is compiled again only without the unsampled store)
  a = CNode.new(1); a.left = CNode.new(2)
  r = [o.relink(a, :n), a.left.parent, o.relink(a, :n2)]
  Object.const_set(:Up, Class.new { attr_reader :up; def parent=(v); @up = v; end; def parent = [:up, @up] })
  u = CNode.new(3); u.left = Up.new; w = CNode.new(4); w.left = Struct.new(:parent).new(0)
  r + [o.relink(u, :m), u.left.up, o.relink(w, :s), o.relink(CNode.new(5), :none)]
}
t('a nil link in the chain') { c = CNode.new(9); [(o.parent_color(c) rescue $!.class), (o.paint_parent(c, :x) rescue $!.class), (o.grand_color(c) rescue $!.class)] }
t('an object of another class in the chain') {
  s = Struct.new(:parent, :color, :left, :key).new(nil, :struct, nil, 7)
  c = CNode.new(5); c.parent = s
  [o.parent_color(c), o.paint_parent(c, :blue), s.color, o.link_left(c, :q), s.left]
}
t('a link that is not a node at all') { c = CNode.new(5); c.parent = 42; [(o.parent_color(c) rescue $!.class), (o.paint_parent(c, :x) rescue $!.class)] }
t('a singleton reader on one link') {
  _g, p, _u, c = family
  def p.color = :singleton
  [o.parent_color(c), o.grand_color(c)]
}
t('a frozen link') { _g, p, _u, c = family; p.freeze; [(o.paint_parent(c, :x) rescue $!.class), p.color] }
t('method_missing on a link') {
  mm = Class.new { def method_missing(n, *a) = [:mm, n, *a]; def respond_to_missing?(*) = true }.new
  c = CNode.new(5); c.parent = mm
  [o.parent_color(c), o.paint_parent(c, :w)]
}
t('the reader redefined, then the writer, then made private') {
  r = []
  _g, _p, _u, c = family
  CNode.class_eval { def color = :redefined }
  r << o.parent_color(c)
  CNode.class_eval { def color=(v); @color = [:written, v]; end; attr_reader :color }
  r << o.paint_parent(c, :k)
  CNode.class_eval { private :color= }
  r << (o.paint_parent(c, :p) rescue $!.class)
  CNode.class_eval { public :color= }
  r << o.paint_parent(c, :back)
}
t('hot again after the redefinitions') {
  r = nil
  N.times { _g, _p, _u, c = family; r = [o.grand_color(c), o.parent_color(c), o.deep(c)] }
  r
}
