# Differential matrix for the startup library's tier-up (PrecompiledTierStub, IR_AOT_TIER_UP): a method of the library is
# called through its precompiled body until it is hot, then through the body compiled from its source. Each row calls
# library methods (the prelude's, rubygems', set's) across that point - so with the default threshold the same call site
# sees both bodies - and prints what CRuby's would. What may differ between the two bodies is checked: the value, a
# `break' or `return' through a block given to the method, an exception's backtrace (the method once, no stub frame),
# caller and __method__ inside the block, a Method object or an alias taken before the switch, threads crossing it
# together, a method redefined after it.
#
#   ruby Util/aot-tier-matrix.rb > /tmp/mri.txt
#   IR_CONFIG=R2R ./ir.sh Util/aot-tier-matrix.rb > /tmp/ir.txt && diff /tmp/mri.txt /tmp/ir.txt
#   IR_CONFIG=R2R IR_AOT_TIER_UP=1 ./ir.sh Util/aot-tier-matrix.rb > /tmp/t1.txt && diff /tmp/mri.txt /tmp/t1.txt
#   IR_CONFIG=R2R IR_AOT_TIER_UP=0 ./ir.sh Util/aot-tier-matrix.rb > /tmp/t0.txt && diff /tmp/mri.txt /tmp/t0.txt
#   IR_CONFIG=R2R IR_AOT_TIER_UP_LOOPS=1 ./ir.sh Util/aot-tier-matrix.rb > /tmp/l1.txt && diff /tmp/mri.txt /tmp/l1.txt
#
# Every row must match, and the last line be `end'. Rows that need a library method to be cold first come before the
# rows that make it hot.

require "set"
$stdout.sync = true
N = 3000

def row(name, value)
  puts "#{name}: #{value.inspect}"
end

def frames(e) = e.backtrace_locations.map(&:label).reject { |l| l.start_with?("block") }.first(4)

# each sample is taken at calls 1, 500, 999, 1000, 1001, 2999: before, at and after the default threshold
SAMPLES = [0, 499, 998, 999, 1000, 2999]
def across(n = N)
  out = []
  n.times { |i| v = yield(i); out << v if SAMPLES.include?(i) }
  out
end

A = [1, 2, 3, 4].freeze
row "tap value", across { |i| A.tap { |x| x.size + i }.size }
row "then value", across { |i| i.then { |x| x * 2 } }
row "dig", across { |i| [[i, [i + 1]]].dig(0, 1, 0) }
row "strip", across { |i| "  #{i}  ".strip }
row "sum", across { |i| [i, 1, 2].sum }
row "each_slice", across { |i| (1..5).each_slice(2).map(&:sum) << i }
row "String()", across { |i| String(i) + String(nil) + String(:s) }
row "set include?", across { |i| Set[1, 2, i].include?(i) }

def tap_break(i) = A.tap { |x| break [:broke, i] if i.odd?; x }.size
def tap_return(i)
  A.tap { |x| return [:returned, i] if i % 3 == 0; x }
  :fell
end
row "break through tap", across { |i| tap_break(i) }
row "return through tap", across { |i| tap_return(i) }
row "next in then", across { |i| i.then { |x| next :nx if x.even?; x } }

def raise_in_tap(i)
  A.tap { raise ArgumentError, "at #{i}" }
rescue ArgumentError => e
  [e.message, frames(e)]
end
row "raise in tap", across { |i| raise_in_tap(i) }

def raise_from_dig(i)
  [1].dig(0, i)
rescue TypeError => e
  [e.class, frames(e)]
end
row "raise from dig", across { |i| raise_from_dig(i) }

row "caller in then", across { |i| i.then { caller_locations(0, 3).map(&:label) } }
row "__method__ in tap", across { |i| A.tap { break __method__ } }
def meth_in_tap = A.tap { break __method__ }
row "__method__ of a def in tap", across { |i| meth_in_tap }

# taken while the bodies are cold (each_cons and yield_self are called by nothing above)
m = A.method(:each_cons)
ys = 5.method(:yield_self)
row "Method taken cold", across { |i| m.call(2).to_a.size + i }
row "alias yield_self", across { |i| ys.call { |x| x + i } }
row "Method#source_location and owner", [m.owner, ys.owner, A.method(:tap).owner, A.method(:tap).arity]

# threads crossing the threshold together on one method (Array#take_while's body is cold here)
ths = 4.times.map { |t| Thread.new { r = nil; 2000.times { |i| r = A.take_while { |x| x < 3 }.size + t + i % 2 }; r } }
row "threads", ths.map(&:value)

# a method made hot, then redefined and restored
row "minmax hot", across { |i| [i, 3, -i].minmax }
class Array
  alias_method :__tm_minmax, :minmax
  def minmax = [:redefined]
end
row "minmax redefined", [[3, 1].minmax]
class Array
  alias_method :minmax, :__tm_minmax
  remove_method :__tm_minmax
end
row "minmax restored", across(1200) { |i| [i, 3].minmax }

# a singleton copy and a subclass call the same hot body
class TapSub < Array; end
o = TapSub.new([1, 2])
row "subclass", across { |i| o.tap { |x| x << i if x.size < 3 }.size }
row "frozen receiver", across { |i| A.then { |x| x.frozen? } }
puts "end"
