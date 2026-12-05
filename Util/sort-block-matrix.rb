# Differential checks for Array#reverse_each, #sort, #sort!, #sort_by and the prelude methods that pass their block on to
# them (Array#sort_by!, Enumerable#reverse_each, Enumerable#min(n)/#max(n)): the C# methods are [BlockNotKept] (they only
# yield to the block while they run), so a literal given to them - or passed on to them by a method that only passes its
# block on - is made again for the caller's next call (Proc.TryReuse), and a method that gives them a literal may park its
# scope with its Proc. Each caller below is called many times, so later calls take the reused Proc; every way the Proc, the
# block's scope or a binding of it can escape is a row. The output must match CRuby's:
#
#   ruby Util/sort-block-matrix.rb > /tmp/cruby.txt
#   IR_CONFIG=R2R ./ir.sh Util/sort-block-matrix.rb > /tmp/ir.txt && diff /tmp/cruby.txt /tmp/ir.txt
#   IR_PARKED_SCOPES=0 ./ir.sh ... ; IR_PASSED_BLOCKS=0 ./ir.sh ... ; ./ir.sh -X:NoJIT -X:NoOSR ...
$stdout.sync = true
N = 3000

def rows(name) = puts("#{name}: #{yield.inspect}")

class En
  include Enumerable
  def initialize(*a) = (@a = a)
  def each(&b) = @a.each(&b)
end

class S
  def rev(a, k) = (r = []; a.reverse_each { |x| r << x + k }; r)
  def srt(a, k) = a.sort { |x, y| (y <=> x) * k }
  def srt_bang(a, k) = a.dup.sort! { |x, y| (x <=> y) * k }
  def by(a, k) = a.sort_by { |x| -x * k }
  def by_bang(a, k) = a.dup.sort_by! { |x| x * k }
  def en_rev(e, k) = (r = []; e.reverse_each { |x| r << x * k }; r)
  def min2(a, k) = a.min(2) { |x, y| (x <=> y) * k }
  def max2(a, k) = a.max(2) { |x, y| (x <=> y) * k }
  def local(a, k) = (seen = []; [a.sort_by { |x| seen << x; x * k }, seen])
  # escapes from the block: its binding, a lambda over its scope, the block's own Proc through a method that keeps it
  def keep_binding(a, k, store) = a.sort_by { |x| store << binding if x == a.first; x * k }
  def keep_lambda(a, k, store) = a.sort { |x, y| store << -> { [x, y, k] } if store.size < k; x <=> y }
  def keep_proc(a, k, store) = a.reverse_each { |x| store << proc { x + k } if x == a.last }
  def brk(a, k) = a.sort_by { |x| break [:broke, x, k] if x == k; x }
  def brk_sort(a, k) = a.sort { |x, y| break [:broke, k] if x == k || y == k; x <=> y }
  def raise_in(a, k) = (a.sort_by { |x| raise ArgumentError, "at #{x}" if x == k; x } rescue [$!.class, $!.message])
  def nest(a, k) = a.sort_by { |x| a.sort_by { |y| -y }.index(x) + k }
  def deep(n) = n == 0 ? [] : [3, 1, 2].sort_by { |x| x }.map { |x| x + n } + deep(n - 1)
  def fiber_sort(a) = a.sort_by { |x| Fiber.yield x; -x }
end
s = S.new
a = [3, 1, 4, 1, 5, 9, 2, 6]
hot = ->(&blk) { r = nil; N.times { |i| r = blk.(i) }; r }
rows("reverse_each") { hot.() { |i| s.rev(a, i % 3) } }
rows("sort") { [1, -1].map { |k| hot.() { s.srt(a, k) } } }
rows("sort!") { [1, -1].map { |k| hot.() { s.srt_bang(a, k) } } }
rows("sort_by") { [1, -1].map { |k| hot.() { s.by(a, k) } } }
rows("sort_by!") { [1, -1].map { |k| hot.() { s.by_bang(a, k) } } }
rows("Enumerable#reverse_each") { e = En.new(1, 2, 3); hot.() { |i| s.en_rev(e, i % 4) } }
rows("min(2), max(2)") { [hot.() { s.min2(a, 1) }, hot.() { s.max2(a, -1) }] }
rows("locals of the caller") { hot.() { |i| s.local([2, 1], i % 2 + 1) } }
rows("binding kept") { st = []; N.times { |i| s.keep_binding([i, 1], 1, st) }; [st.size, st.values_at(0, 1, 1500, -1).map { |b| b.local_variable_get(:x) }, st.map(&:object_id).uniq.size] }
rows("lambda kept") { st = []; N.times { |i| s.keep_lambda([i, i + 1], 2, st) }; [st.size, st.map(&:call)] }
rows("proc kept") { st = []; N.times { |i| s.keep_proc([i, i + 1], i, st) }; [st.size, st.values_at(0, 1, 1500, -1).map(&:call)] }
rows("break") { [hot.() { s.brk(a, 4) }, hot.() { s.brk(a, 7) }, hot.() { s.brk_sort(a, 9) }] }
rows("raise") { [hot.() { s.raise_in(a, 5) }, s.raise_in(a, 0)] }
rows("re-entrant") { hot.() { s.nest([3, 1, 2], 1) } }
rows("recursion") { s.deep(4) }
fb = [Fiber.new { s.fiber_sort([1, 2, 3]) }, Fiber.new { s.fiber_sort([5, 4]) }]
rows("fiber") { r = []; 4.times { fb.each { |f| r << f.resume if f.alive? } }; r }
rows("threads") { 4.times.map { |t| Thread.new { (1..2000).all? { |k| s.by([k, t, k + t], 1) == [k, t, k + t].sort.reverse && s.rev([t, k], 0) == [k, t] } } }.map(&:value) }
rows("trace") { r = []; tp = TracePoint.new(:b_call) { |t| r << t.binding.local_variable_defined?(:x) if t.path == __FILE__ }
  4.times { |i| tp.enable if i == 2; s.by([1, 2], 1) }; tp.disable; r }
def frames(m) = [3, 1].public_send(m) { |*| break caller(0, 2).map { |l| l[/'.*'/] } }
# (only reverse_each: a backtrace from #sort's block names Array#sort! and #sort_by's Array#sort_by, where CRuby's names
# Array#sort and Array#each - a difference of the unchanged build, not of the blocks' reuse)
rows("frames") { %i[reverse_each].map { |m| frames(m) } }
puts "end"
