# Differential matrix for Kernel#public_send with one, two and three arguments (KernelOps.PublicSendMessage: a site of as many
# arguments, as send's overloads have, where an argument array was made and splatted again). Each row calls public_send
# with every kind of argument list and receiver, hot and cold, and prints what it returned or raised.
#
#   ruby Util/public-send-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/public-send-matrix.rb > /tmp/ir.txt && diff /tmp/mri.txt /tmp/ir.txt
$stdout.sync = true

def r
  yield
rescue NoMethodError, ArgumentError, TypeError, NameError => e
  [e.class, e.message[/\A[^\n]*/]]
end

def row(name, value) = puts("#{name}: #{value.inspect.gsub(/0x\h+/, '0x')}")

class P
  def one(a) = [:one, a]
  def two(a, b) = [:two, a, b]
  def three(a, b, c) = [:three, a, b, c]
  def opt(a, b = 2, *r) = [a, b, r]
  def kw(a, k: 1) = [a, k]
  def kwr(a, b, k:) = [a, b, k]
  def kwo(a, **o) = [a, o]
  def blk(a, b = 0) = [a, b, block_given? ? yield(a) : :none]
  def pos_hash(a, h) = [a, h]
  def eq_self(o) = equal?(o)
  def callp(o, a) = o.public_send(:prot, a)
  def method_missing(name, *args, **kw, &b) = name.start_with?("mm_") ? [:mm, name, args, kw, b&.call] : super
  def respond_to_missing?(name, priv = false) = name.start_with?("mm_") || super
  protected def prot(a) = [:prot, a]
  private def priv(a) = [:priv, a]
end
o = P.new

row "arities", [o.public_send(:one, 1), o.public_send(:two, 1, 2), o.public_send(:three, 1, 2, 3), o.public_send("one", :s), o.public_send(:opt, 1), o.public_send(:opt, 1, 3), o.public_send(:opt, 1, 3, 4)]
row "wrong arity", [r { o.public_send(:one) }, r { o.public_send(:one, 1, 2) }, r { o.public_send(:two, 1) }, r { o.public_send(:three, 1, 2) }, r { o.public_send(:two, 1, 2, 3) }]
row "keywords", [o.public_send(:kw, 1), o.public_send(:kw, 1, k: 2), o.public_send(:kwr, 1, 2, k: 3), o.public_send(:kwo, 1, a: 1, b: 2), r { o.public_send(:kw, 1, j: 2) }, r { o.public_send(:kw, 1, { k: 2 }) }, r { o.public_send(:kwr, 1, 2) }, o.public_send(:pos_hash, 1, { k: 2 }), r { o.public_send(:pos_hash, 1, k: 2) }, o.public_send(:kwo, 1, **{})]
row "blocks", [o.public_send(:blk, 1) { |x| x * 10 }, o.public_send(:blk, 1, 2) { |x| x + 1 }, o.public_send(:blk, 1), o.public_send(:blk, 5, &:succ), o.public_send(:blk, 2, 3, &->(x) { -x })]
row "visibility", [r { o.public_send(:priv, 1) }, r { o.public_send(:prot, 1) }, r { o.callp(o, 1) }, o.send(:priv, 1), o.send(:prot, 1)]
row "method_missing", [o.public_send(:mm_x, 1), o.public_send(:mm_y, 1, 2, k: 3) { :b }, r { o.public_send(:nope, 1) }, r { o.public_send(:nope, 1, 2, 3) }]
row "names", [r { o.public_send(1, 2) }, r { o.public_send(nil, 1) }, r { o.public_send(Object.new, 1) }, o.public_send(:"one", "x"), (s = Object.new; def s.to_str = "one"; r { o.public_send(s, 1) })]
row "receivers", [1.public_send(:+, 2), "ab".public_send(:center, 6, "*"), [3, 1].public_send(:fetch, 9, :d), { a: 1 }.public_send(:fetch, :a), nil.public_send(:to_a), 5.public_send(:between?, 1, 9), r { BasicObject.new.public_send(:x, 1) }]
row "self", [o.public_send(:eq_self, o), o.public_send(:equal?, o)]
row "hot", (1..3000).sum { |i| o.public_send(:one, i)[1] + o.public_send(:two, i, 1)[2] + o.public_send(:three, 1, 2, i)[3] + o.public_send(:kw, i, k: 2)[1] }
row "hot, names change", (1..600).map { |i| o.public_send(%i[one two three][i % 3] == :one ? :one : :one, i) }.uniq.size
row "polymorphic", [1, 2.0, 3r, "4"].map { |v| v.public_send(:+, v) }
row "redefined", begin
  c = Class.new { def m(a) = a }
  x = c.new
  first = x.public_send(:m, 1)
  c.class_eval { def m(a) = a * 100 }
  second = x.public_send(:m, 1)
  c.class_eval { private :m }
  [first, second, r { x.public_send(:m, 1) }]
end
# (not a row: CRuby's backtrace has a Kernel#public_send frame between the callee and the caller, IronRuby's has none,
# with or without this change - LEDGER, perf/dm17's third step)
row "threads", 4.times.map { |t| Thread.new { (1..2000).all? { |i| o.public_send(:two, i, t) == [:two, i, t] && o.public_send(:kw, t, k: i) == [t, i] } } }.map(&:value)
module R
  refine P do
    def refined(a) = [:refined, a]
  end
end
using R
row "refinement", [r { o.public_send(:refined, 1) }, r { o.public_send(:refined, 1, 2) }]
puts "end"
