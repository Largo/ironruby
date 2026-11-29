# Array#sum with a block against CRuby (perf/sumblock: the Integer fold is C#, ArrayOps.IntBlockSum, and the rest the
# prelude's __array_sum_from__ from the first value it does not fold).
#
#   ruby Util/array-sum-matrix.rb > cruby.txt; ./ir.sh Util/array-sum-matrix.rb | diff cruby.txt -   (also IR_INT_BLOCK_SUM=0, -X:NoJIT)
def t(label)
  p [label, yield]
rescue StandardError => e
  p [label, e.class, e.message]
end
t(:ints)      { [1, 2, 3, 4].sum { |x| x * 2 } }
t(:init)      { [1, 2, 3].sum(10) { |x| x } }
t(:big)       { [2**62, 2**62, 2**62].sum { |x| x } }
t(:bigmix)    { [2**70, 1, -(2**70)].sum { |x| x } }
t(:neg)       { [-(2**63), -1].sum { |x| x } }
t(:float)     { [0.1, 0.2, 0.3].sum { |x| x } }
t(:intfloat)  { [1, 2, 0.1, 0.2, 3].sum { |x| x } }
t(:kahan)     { [10**16, 1.0, -(10**16)].sum { |x| x } }
t(:rat)       { [1, 1r/3, 2r/3].sum { |x| x } }
t(:ratfloat)  { [1r/3, 0.5, 2].sum { |x| x } }
t(:nan)       { [1, Float::NAN, 2].sum { |x| x }.nan? }
t(:inf)       { [1, Float::INFINITY, -Float::INFINITY].sum { |x| x }.nan? }
t(:complex)   { [1, Complex(1, 2), 3].sum { |x| x } }
t(:str)       { %w[a b c].sum("") { |x| x } }
t(:arr)       { [[1], [2]].sum([]) { |x| x } }
t(:floatinit) { [1, 2].sum(0.5) { |x| x } }
t(:empty)     { [].sum { |x| x } }
t(:emptyinit) { [].sum(7) { |x| x } }
t(:brk)       { [1, 2, 3].sum { |x| break :out if x == 2; x } }
t(:nxt)       { [1, 2, 3].sum { |x| next 10 if x == 2; x } }
t(:nil)       { [1, nil, 3].sum { |x| x } }
t(:raise)     { [1, 2].sum { |x| raise "boom" if x == 2; x } }
t(:mutate)    { a = [1, 2, 3]; a.sum { |x| a << 100 if a.size < 5; x } }
t(:shrink)    { a = [1, 2, 3, 4]; a.sum { |x| a.pop; x } }
t(:strint)    { ["a", 1].sum("") { |x| x.to_s } }
t(:symerr)    { [1, :a].sum { |x| x } }
t(:sub)       { Class.new(Array).new([1, 2, 3]).sum { |x| x } }
t(:enumfloat) { [1, 2, 3].sum(0.0) { |x| x / 3r } }
# A redefined Integer#+: CRuby 4.0's rb_ary_sum (and Enumerable#sum) adds Integers without calling it ([1, 1000, 5] below
# is 1006 there), IronRuby calls it (12), with or without perf/sumblock - an older difference, left to perf/crubydiff.
# The row is printed only with REDEF=1, to check that IronRuby gives the same with IR_INT_BLOCK_SUM on and off.
exit unless ENV["REDEF"] == "1"
class Integer
  alias __plus__ +
  def +(o) = (o.is_a?(Integer) && o == 1000 ? 7 : __plus__(o))
end
t(:redef)     { [1, 1000, 5].sum { |x| x } }
