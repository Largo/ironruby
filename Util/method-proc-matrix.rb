# Differential matrix for Procs made by Method#to_proc (BlockDispatcherMethod: a call with up to three arguments goes to a
# site of that many arguments of Method#call, where every call made an argument array and splatted it; IR_METHOD_PROC_SITES=0
# takes the splat for every call). Each row calls such a Proc every way a Proc can be called and prints what came back.
#
#   ruby Util/method-proc-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/method-proc-matrix.rb > /tmp/on.txt && diff /tmp/mri.txt /tmp/on.txt
#   IR_METHOD_PROC_SITES=0 ./ir.sh Util/method-proc-matrix.rb > /tmp/off.txt && diff /tmp/mri.txt /tmp/off.txt
$stdout.sync = true

def r
  yield
rescue ArgumentError, NoMethodError, TypeError, LocalJumpError, RuntimeError => e
  [e.class, e.message[/\A[^\n]*/]]
end

def row(name, value) = puts("#{name}: #{value.inspect.gsub(/0x\h+/, '0x')}")

class M
  def initialize = (@v = 7)
  def m0 = [:m0, @v]
  def m1(a) = [:m1, a]
  def m2(a, b) = [:m2, a, b]
  def m3(a, b, c) = [:m3, a, b, c]
  def m4(a, b, c, d) = [:m4, a, b, c, d]
  def opt(a, b = 2) = [a, b]
  def rest(*a) = a
  def kw(a, k: 1) = [a, k]
  def kwo(**o) = o
  def blk(a = 0) = block_given? ? [:blk, yield(a)] : [:noblk, a]
  def ret(a) = (return [:returned, a]; :not)
  def raises(a) = raise(ArgumentError, "bad #{a}")
  def selfy = self.class
  def method_missing(name, *a, **k) = name == :mm ? [:mm, a, k] : super
  def respond_to_missing?(name, priv = false) = name == :mm || super
  define_method(:dm) { |a, b = 3| [:dm, a, b, @v] }
  private def priv(a) = [:priv, a]
end
o = M.new
p0, p1, p2, p3, p4 = %i[m0 m1 m2 m3 m4].map { |n| o.method(n).to_proc }
po, pr, pk, pko, pb = %i[opt rest kw kwo blk].map { |n| o.method(n).to_proc }

row "arities", [p0.call, p1.call(1), p2.call(1, 2), p3.call(1, 2, 3), p4.call(1, 2, 3, 4), p1.(5), p2[1, 2], p3.yield(1, 2, 3), p1 === 9]
row "arity errors", [r { p0.call(1) }, r { p1.call }, r { p1.call(1, 2) }, r { p2.call(1) }, r { p3.call(1, 2, 3, 4) }, r { p4.call(1, 2, 3) }]
row "optional and rest", [po.call(1), po.call(1, 5), r { po.call(1, 2, 3) }, pr.call, pr.call(1), pr.call(1, 2, 3), pr.call(1, 2, 3, 4, 5)]
row "splats", [p2.call(*[1, 2]), p3.call(1, *[2, 3]), pr.call(*[]), pr.call(1, *[2, 3, 4]), p1.call(*[[1, 2]]), r { p2.call(*[1]) }]
row "keywords", [pk.call(1), pk.call(1, k: 2), r { pk.call(1, j: 2) }, r { pk.call(1, { k: 2 }) }, pko.call(a: 1), pko.call(**{}), r { pko.call({ a: 1 }) }, pr.call(1, k: 2)]
row "blocks", [pb.call, pb.call(2) { |x| x * 3 }, pb.call(4, &:succ), pb.call(5, &->(x) { -x })]
row "iterators", [[1, 2].map(&p1), [[1, 2]].map(&p1), r { [[1, 2]].map(&p2) }, [[1, 2]].each_with_index.map(&p2), { a: 1 }.map(&p1), r { { a: 1 }.map(&p2) }, [3].each_with_object([]).map(&p2)]
row "yield", begin
  def y0 = yield
  def y1 = yield(1)
  def y2 = yield(1, 2)
  def ya = yield([1, 2])
  [y0(&p0), y1(&p1), y2(&p2), ya(&p1), r { ya(&p2) }, y2(&pr), r { y0(&p1) }]
end
row "return, raise", [o.method(:ret).to_proc.call(1), r { o.method(:raises).to_proc.call(1) }]
row "self and lambda", [o.method(:selfy).to_proc.call, p1.lambda?, p1.arity, p2.arity, po.arity, pr.arity, pk.arity, p1.parameters, po.parameters]
row "instance_exec keeps self", [Object.new.instance_exec(&o.method(:selfy)), 5.instance_exec(1, &p1)]
row "method_missing, define_method, private", [o.method(:mm).to_proc.call(1, k: 2), o.method(:dm).to_proc.call(1), o.method(:dm).to_proc.call(1, 9), o.method(:priv).to_proc.call(3)]
row "curry", [p3.curry[1][2][3], p2.curry.(1).(2), po.curry[1]]
row "redefined", begin
  c = Class.new { def m(a) = [:old, a] }
  x = c.new
  pm = x.method(:m).to_proc
  first = pm.call(1)
  c.class_eval { def m(a) = [:new, a] }
  [first, pm.call(2), x.method(:m).to_proc.call(3)]
end
row "attr_reader through &method", begin
  k = Class.new { %i[a b].each(&method(:attr_reader)); def initialize = (@a, @b = 1, 2) }
  [k.new.a, k.new.b, k.public_method_defined?(:a)]
end
row "hot", (1..3000).sum { |i| p1.call(i)[1] + p2.call(i, 1)[2] + p3.call(1, 2, i)[3] + pk.call(i, k: 2)[1] + p0.call[1] }
row "hot, arity changes", (1..900).map { |i| r { [p1, p2, p3][i % 3].call(*[i] * (i % 4)) } }.map(&:first).tally.sort_by(&:to_s)
row "threads", 4.times.map { |t| Thread.new { (1..2000).all? { |i| p2.call(i, t) == [:m2, i, t] && p1.call(t) == [:m1, t] } } }.map(&:value)
row "backtrace", begin
  o.method(:raises).to_proc.call(1)
rescue ArgumentError => e
  e.backtrace_locations.first(2).map(&:label)
end
row "binding", r { def needs_binding = binding.local_variables; method(:needs_binding).to_proc.call }
puts "end"
