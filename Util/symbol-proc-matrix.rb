# Differential matrix for Procs made by Symbol#to_proc (BlockDispatcherSymbol: a call with one to three arguments goes to a
# site of the symbol's method with that many, where every call made an argument array and splatted it;
# IR_SYMBOL_PROC_SITES=0 takes the splat for every call). Each row calls such a Proc every way a Proc can be called, from
# Ruby and from the core iterators, and prints what came back.
#
#   ruby Util/symbol-proc-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/symbol-proc-matrix.rb > /tmp/on.txt && diff /tmp/mri.txt /tmp/on.txt
#   IR_SYMBOL_PROC_SITES=0 ./ir.sh Util/symbol-proc-matrix.rb > /tmp/off.txt && diff /tmp/mri.txt /tmp/off.txt
$stdout.sync = true

def r
  yield
rescue ArgumentError, NoMethodError, TypeError, NameError => e
  [e.class, e.message[/\A[^\n]*/]]
end

def row(name, value) = puts("#{name}: #{value.inspect.gsub(/0x\h+/, '0x')}")

class S
  def initialize(v) = (@v = v)
  attr_reader :v
  def one(a) = [:one, @v, a]
  def two(a, b) = [:two, @v, a, b]
  def kw(a = 0, k: 1) = [@v, a, k]
  def blk = block_given? ? yield(@v) : :noblk
  def method_missing(name, *a, **k) = name == :mm ? [:mm, @v, a, k] : super
  def respond_to_missing?(name, priv = false) = name == :mm || super
  private def priv = :priv
  protected def prot = :prot
end
s1, s2 = S.new(1), S.new(2)

row "call", [:v.to_proc.call(s1), :one.to_proc.call(s1, 5), :two.to_proc.call(s1, 5, 6), :kw.to_proc.call(s1, 3, k: 4), :kw.to_proc.call(s1, k: 9), :mm.to_proc.call(s2, 1, 2, z: 3)]
row "errors", [r { :v.to_proc.call }, r { :v.to_proc.call(s1, 1) }, r { :one.to_proc.call(s1) }, r { :two.to_proc.call(s1, 1, 2, 3) }, r { :kw.to_proc.call(s1, j: 1) }, r { :nope.to_proc.call(s1) }, r { :priv.to_proc.call(s1) }, r { :prot.to_proc.call(s1) }]
row "iterators", [[s1, s2].map(&:v), [[1, 2], [3]].map(&:first), [1, 2].map(&:succ), { a: 1 }.map(&:first), [[1, 2]].each_with_index.map(&:first), r { %w[a b].each_with_index.map(&:upcase) }, [3, 1, 2].sort_by(&:-@), [1, 2, 3].select(&:odd?), [[1, 2]].map(&:sum)]
row "inject and each_with_object", [[1, 2, 3].inject(&:+), [[1], [2]].each_with_object([]).map(&:push), %w[a b].each_slice(1).map(&:join)]
row "yield", begin
  def y1(o) = yield(o)
  def y2(o, a) = yield(o, a)
  def y3(o, a, b) = yield(o, a, b)
  def yk(o) = yield(o, k: 2)
  def y4(o) = yield(o, 1, 2, 3)
  [y1(s1, &:v), y2(s1, 7, &:one), y3(s1, 7, 8, &:two), yk(s1, &:kw), r { y4(s1, &:two) }, y1([1, 2], &:last), y2(5, 3, &:+)]
end
row "keywords alone", begin
  # the call's keyword hash is the receiver, a plain Hash to whatever takes it next
  def kwm(a = nil, **kw) = [a, kw]
  def yka = yield(a: 1)
  h = :itself.to_proc.call(k: 2)
  [kwm(:itself.to_proc.call(k: 1)), kwm(yka(&:itself)), kwm(*[h]), kwm(h), (1..300).map { |i| kwm(:itself.to_proc.call(k: i)) }.last]
end
row "blocks through", [:blk.to_proc.call(s1) { |v| v * 10 }, :blk.to_proc.call(s1), [s2].map(&:blk)]
row "core receivers", [:+.to_proc.call(1, 2), :center.to_proc.call("ab", 6, "*"), :fetch.to_proc.call({ a: 1 }, :a), :fetch.to_proc.call([1], 5, :d), :to_s.to_proc.call(nil), :between?.to_proc.call(5, 1, 9)]
row "lambda and arity", [:v.to_proc.lambda?, :v.to_proc.arity, :v.to_proc.parameters, :v.to_proc == :v.to_proc]
row "redefined", begin
  c = Class.new { def m = :old }
  x = c.new
  pr = :m.to_proc
  first = pr.call(x)
  c.class_eval { def m = :new }
  [first, pr.call(x), [x].map(&:m)]
end
row "ruby2_keywords splat", begin
  h = Hash.ruby2_keywords_hash({ k: 1 })
  q = ->(x) { Hash.ruby2_keywords_hash?(x) }
  [q.(:itself.to_proc.call(*[h])), q.(:itself.to_proc.call(h)), q.(:itself.to_proc.(*[h])), :kw.to_proc.call(s1, *[h]), :kw.to_proc.call(*[s1, h]), q.(:itself.to_proc.call(*[], k: 1))]
end
row "hot", (1..3000).sum { |i| :one.to_proc.call(s1, i)[2] + [i].map(&:succ)[0] + :two.to_proc.call(s2, i, 1)[3] + :kw.to_proc.call(s1, i, k: 2)[2] }
row "polymorphic", [1, 2.5, "x", [1], { a: 1 }, nil, :s].map(&:to_s)
row "threads", 4.times.map { |t| Thread.new { (1..2000).all? { |i| [i, t].map(&:succ) == [i + 1, t + 1] && :one.to_proc.call(s1, t) == [:one, 1, t] } } }.map(&:value)
module Ref
  refine Integer do
    def twice = self * 2
  end
end
using Ref
row "refinement", [r { [1, 2].map(&:twice) }, r { :twice.to_proc.call(3) }]
puts "end"
