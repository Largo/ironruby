# Differential matrix for the element store of a typed body (IR_JIT_ARRAY_STORE: RubyArray.JitReplaceElement, inlined
# into JitRuntime.IndexStoreInt and its kin, storing into an exact object[] without the covariance check). Each method
# stores hot (thousands of calls, past the JIT's thresholds) and then meets what must still take the generic path or
# raise as it does: a subclass of Array with []= and [] of its own, a frozen Array, an Array grown, shrunk, emptied and
# replaced while the store runs, negative and out-of-range indices, threads. Run it under CRuby and under ./ir.sh in the
# gate's modes and with the switch off, and diff:
#
#   ruby Util/jit-array-store-matrix.rb > /tmp/mri.txt
#   IR_CONFIG=Release ./ir.sh Util/jit-array-store-matrix.rb > /tmp/on.txt
#   IR_JIT_ARRAY_STORE=0 IR_CONFIG=Release ./ir.sh Util/jit-array-store-matrix.rb > /tmp/off.txt
#   IR_CONFIG=Release ./ir.sh -X:NoJIT -X:NoOSR Util/jit-array-store-matrix.rb > /tmp/notiers.txt

def t(label)
  print label.ljust(64), ' => '
  begin
    v = yield
    puts "#{v.inspect} (#{v.class})"
  rescue Exception => e
    puts "#{e.class}: #{e.message}"
  end
end

N = 3000

class Store
  def initialize(a); @a = a; end
  attr_accessor :a
  def swap(i, j); tmp = @a[i]; @a[i] = @a[j]; @a[j] = tmp; end
  def put(i, v); @a[i] = v; nil; end
  def put_last(i, v) = (@a[i] = v)
  def fill(n, v); i = 0; while i < n; @a[i] = v + i; i += 1; end; @a; end
  def rotate_in(n); i = 0; while i < n; j = (i + 1) % @a.size; @a[i % @a.size], @a[j] = @a[j], @a[i % @a.size]; i += 1; end; @a; end
end

class LoudArray < Array
  def []=(i, v); (@log ||= []) << [i, v]; super(i, v * 10); end
  def [](i); super(i).then { |x| x.is_a?(Integer) ? x + 1000 : x }; end
  attr_reader :log
end

# two distinct slots each time, ending away from where it started ((n * 7) % 6 was n % 6: every swap was of a slot
# with itself, and a store that dropped both writes printed the same array)
t('a plain array, hot') { s = Store.new(Array.new(7) { |i| i }); N.times { |n| s.swap(n % 7, (n + 1) % 7) }; s.a }
t('stores into an array then a subclass with []= and []') {
  s = Store.new([1, 2, 3, 4])
  N.times { |n| s.swap(n % 4, 3 - n % 4) }
  plain = s.a.dup
  s.a = LoudArray.new([1, 2, 3, 4])
  s.swap(0, 3)
  s.put(1, 7)
  [plain, s.a.to_a, s.a.log]
}
t('a subclass without overrides') {
  s = Store.new(Class.new(Array).new([5, 6, 7]))
  N.times { |n| s.swap(n % 3, 2) }
  [s.a, s.a.class.superclass]
}
t('a frozen array after hot stores') {
  s = Store.new([1, 2, 3])
  N.times { |n| s.put(n % 3, n) }
  s.a.freeze
  [(s.put(0, :x) rescue $!.class), (s.put_last(1, :y) rescue $!.class), (s.swap(0, 1) rescue $!.class), s.a]
}
t('negative indices') { s = Store.new([1, 2, 3, 4]); N.times { |n| s.put(-1 - n % 4, n) }; [s.a, (s.put(-5, 0) rescue $!.class)] }
t('an index past the end grows the array') {
  s = Store.new([1, 2])
  N.times { |n| s.put(n % 2, n) }
  s.put(5, :far)
  s.put_last(7, :farther)
  s.a
}
t('the array shrinks while the store runs') {
  s = Store.new(Array.new(8, 0))
  r = []
  N.times do |n|
    s.put(n % s.a.size, n)
    s.a.pop if n % 500 == 499 && s.a.size > 2
    r << s.a.dup if n % 1000 == 999
  end
  r
}
t('the array grows and is replaced while the store runs') {
  s = Store.new([0])
  N.times do |n|
    s.put(n % s.a.size, n)
    s.a << n if n % 300 == 0
    s.a = s.a.dup if n % 700 == 0
  end
  [s.a.size, s.a.first(3), s.a.last(3)]
}
t('stores after shift and unshift (storage not at its start)') {
  s = Store.new((1..8).to_a)
  N.times { |n| s.put(n % 8, n) }
  r = []
  3.times { s.a.shift; s.put(0, :first); s.put(-1, :last); s.swap(0, 1); r << s.a.dup }
  s.a.unshift(:u)
  s.put(1, :after_unshift)
  r << s.a
}
t('emptied, then stored past its end') { s = Store.new([1, 2, 3]); N.times { |n| s.put(n % 3, n) }; s.a.clear; s.put(1, :x); s.a }
t('a loop storing elements, hot, then on a frozen array') {
  s = Store.new(Array.new(10, 0))
  N.times { s.fill(10, 1) }
  r = s.fill(10, 100)
  s.a.freeze
  [r, (s.fill(10, 5) rescue $!.class), s.a]
}
t('rotate with parallel assignment, hot') { s = Store.new([1, 2, 3, 4, 5]); N.times { s.rotate_in(5) }; s.a }
t('elements of every kind') {
  s = Store.new(Array.new(5))
  vals = [nil, 1.5, :sym, 'str', [1], { a: 1 }, 2**70, Object]
  N.times { |n| s.put(n % 5, vals[n % vals.size]) }
  s.a
}
t('a store that raises in the middle of a hot loop') {
  s = Store.new(Array.new(4, 0))
  errs = 0
  N.times { |n| begin; s.fill(4, n); s.a.freeze if n == N / 2; rescue FrozenError; errs += 1; end }
  [errs, s.a]
}
t('threads storing into their own arrays') {
  ths = Array.new(4) { |ti| Thread.new { s = Store.new(Array.new(6, ti)); 2000.times { |n| s.swap(n % 6, (n + ti) % 6); s.put(n % 6, ti * 100 + n % 6) }; s.a } }
  ths.map(&:value)
}
t('threads storing into one array at distinct indices') {
  shared = Array.new(8, 0)
  ths = Array.new(4) { |ti| Thread.new { s = Store.new(shared); 3000.times { |n| s.put(ti * 2 + n % 2, n) } } }
  ths.each(&:join)
  shared
}
