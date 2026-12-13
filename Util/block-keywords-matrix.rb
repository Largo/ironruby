# Differential matrix for blocks with keyword parameters (BlockDispatcherKeywords: `{ |a, k: 1| }' lowered onto a trailing
# hidden parameter and bound by a dispatcher that knows how many arguments a call passed; IR_BLOCK_KEYWORDS=0 takes the
# general lowering instead). Each row calls a block, a lambda, a define_method body or an iterator's block every way an
# argument can arrive - positionally, as keywords, auto-splatted, splatted, from a C# iterator - and prints what it bound.
#
#   ruby Util/block-keywords-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/block-keywords-matrix.rb > /tmp/on.txt && diff /tmp/mri.txt /tmp/on.txt
#   IR_BLOCK_KEYWORDS=0 ./ir.sh Util/block-keywords-matrix.rb > /tmp/off.txt && diff /tmp/mri.txt /tmp/off.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/block-keywords-matrix.rb ...
$stdout.sync = true

def r
  yield
rescue ArgumentError, TypeError, NoMethodError, FrozenError => e
  [e.class, e.message]
end

def row(name, value) = puts("#{name}: #{value.inspect}")

h = { k: 9 }
p0 = proc { |k: 1| k }
p1 = proc { |a, k: 1| [a, k] }
p2 = proc { |a, b, k: 1| [a, b, k] }
p3 = proc { |a, b, c, k: 1, j: 2| [a, b, c, k, j] }
pr = proc { |a, k:| [a, k] }
pk = proc { |a, **o| [a, o] }
pkk = proc { |a, k: 1, **o| [a, k, o] }
l1 = lambda { |a, k: 1| [a, k] }
l2 = lambda { |a, b, k: 1| [a, b, k] }

row "p0", [r { p0.call }, r { p0.call(1) }, r { p0.call({ k: 2 }) }, r { p0.call(k: 2) }, r { p0.call([1]) }, r { p0.call(nil) }, r { p0.call(1, 2, k: 3) }, r { p0.call(j: 1) }]
row "p1", [r { p1.call([1, 2]) }, r { p1.call(1, 2) }, r { p1.call(1, { k: 2 }) }, r { p1.call(k: 2) }, r { p1.call(1, k: 2) }, r { p1.call }, r { p1.call(nil, k: 3) }, r { p1.call(1, j: 2) }, r { p1.call(h) }, r { p1.call(**h) }, r { p1.call(1, 2, 3, k: 4) }, r { p1.call(1, 2, 3, 4, 5, k: 6) }, r { p1.call(**{}) }]
row "p2", [r { p2.call([1, 2]) }, r { p2.call([1, 2, { k: 3 }]) }, r { p2.call([1, 2, 3]) }, r { p2.call(1, k: 5) }, r { p2.call(k: 5) }, r { p2.call(1, 2, 3, k: 4) }, r { p2.call(1, { k: 3 }) }, r { p2.call(1, 2, { k: 3 }) }, r { p2.call([1]) }, r { p2.call([]) }, r { p2.call([1, 2], k: 7) }]
row "p3", [r { p3.call([1, 2, 3, 4]) }, r { p3.call(1, 2, j: 5) }, r { p3.call(1, 2, 3, 4, 5, 6, k: 7) }, r { p3.call(*[1, 2], k: 3) }, r { p3.call(*[1, 2, 3, { k: 4 }]) }]
row "required keyword", [r { pr.call(1) }, r { pr.call(1, k: 2) }, r { pr.call(k: 2) }, r { pr.call([1, 2]) }, r { pr.call(1, j: 2) }]
row "**rest", [r { pk.call(1) }, r { pk.call(1, x: 2) }, r { pk.call(x: 2) }, r { pk.call([1, 2]) }, r { pk.call(1, { x: 2 }) }, r { pkk.call(1, k: 2, z: 3) }, r { pkk.call(z: 3) }]
row "**rest not shared", [pk.call(1)[1].tap { |o| o[:x] = 1 }, pk.call(1)[1], (o = pk.call(1, **h)[1]; o[:z] = 1; [o, h])]
row "lambda", [r { l1.call([1, 2]) }, r { l1.call(1, 2) }, r { l1.call(1, { k: 2 }) }, r { l1.call(k: 2) }, r { l1.call(1, k: 2) }, r { l1.call }, r { l2.call([1, 2]) }, r { l2.call(1, 2, k: 3) }, r { l2.call(1, k: 3) }]
row "arity and parameters", [p0, p1, p2, p3, pr, pk, pkk, l1, l2].map { |b| [b.arity, b.parameters, b.lambda?] }

def y1 = yield([1, 2])
def y2(*a, **k) = yield(*a, **k)
def ys(a) = yield(*a)
row "yield", [y1(&p1), y1(&p2), y1(&pk), y2(1, k: 2, &p1), y2(k: 2, &p2), y2(1, 2, 3, &p3), ys([[1, 2]], &p2), ys([[1, 2]], &p1), ys([1, { k: 3 }], &p1), y2(*[1, 2], **{}, &p2)]
row "iterators", [[[1, 2], [3]].map(&p1), [[1, 2], [3]].map(&p2), { a: 1, b: 2 }.map(&p2), { a: 1 }.map(&p1), [5, 6].each_with_index.map(&p2), [5].each_with_object([]).map(&p2), [[1, { k: 2 }]].map(&p2)]
row "iterator literals", [[[1, 2]].map { |a, k: 1| [a, k] }, [[1, 2]].map { |a, b, k: 1| [a, b, k] }, { x: 1 }.each_pair.map { |a, b, k: 0| [a, b, k] }, [3, 4].each_slice(1).map { |a, k: 2| [a, k] }]

class O
  def initialize = (@v = 10)
  define_method(:kw) { |x, k: 2| x + k + @v }
  define_method(:kwr) { |x, k:| [x, k] }
  define_method(:kw0) { |k: 3| k }
  define_method(:kwrest) { |x, **o| [x, o] }
  define_method(:kw2) { |a, b, k: 1| [a, b, k] }
end
o = O.new
row "define_method", [r { o.kw(1) }, r { o.kw(1, k: 5) }, r { o.kw(1, 2) }, r { o.kw }, r { o.kw(1, { k: 5 }) }, r { o.kw(k: 5) }, r { o.kw(1, j: 5) }, r { o.kwr(1) }, r { o.kwr(1, k: 4) }, r { o.kw0 }, r { o.kw0(k: 4) }, r { o.kw0(1) }, r { o.kwrest(1, a: 2) }, r { o.kwrest(1, **{}) }, r { o.kw2([1, 2]) }, r { o.kw2(1, 2, k: 3) }, r { o.send(:kw, 1, k: 1) }, r { o.public_send(:kw0, k: 9) }, r { o.method(:kw).call(1, k: 0) }, r { o.method(:kw).to_proc.call(2) }]
row "define_method arity", %i[kw kwr kw0 kwrest kw2].map { |m| [o.method(m).arity, o.method(m).parameters] }
row "define_method hot", (1..3000).sum { |i| o.kw(i, k: i % 3) + o.kw(i) + o.kw0(k: i) + o.kwr(i, k: 1)[1] }
row "instance_exec", [r { o.instance_exec(1, &p1) }, r { o.instance_exec(1, k: 2) { |a, k: 0| [a, k, @v] } }, r { o.instance_exec([1, 2]) { |a, b, k: 0| [a, b, k] } }, r { o.instance_eval { |x, k: 1| [x.class, k] } }]
row "hot proc", (1..3000).sum { |i| p1.call(i, k: i)[1] + p1.call(i)[1] + p2.call([i, i])[2] + l1.call(i, k: 2)[1] }
row "threads", 4.times.map { |t| Thread.new { (1..2000).all? { |i| p1.call(i, k: t) == [i, t] && p2.call([i, t]) == [i, t, 1] && o.kw(i, k: t) == i + t + 10 } } }.map(&:value)
row "ruby2_keywords", begin
  m = Class.new { ruby2_keywords def fw(*a, &b) = b.call(*a) }.new
  [m.fw(1, k: 2, &p1), m.fw(k: 2, &p2), m.fw([1, 2], &p2), m.fw(1, { k: 2 }, &p1)]
end
row "frozen keywords", [r { proc { |k: 1| k.frozen? }.call }, r { proc { |**o| o.frozen? }.call }, r { proc { |a, **o| o.equal?(h) }.call(1, **h) }]
row "break and next", [[1, 2].each { |a, k: 1| break [a, k] }, [1, 2].map { |a, k: 1| next a * k if a == 1; -a }]
puts "end"
