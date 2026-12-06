# Differential matrix for Array#sum with a block (the prelude's __array_sum__, ruby4.rb): its Integer loop, which a
# compiled copy runs with its yield (Docs/jit-resume-deopt.md, stage 3a), and the general loop it hands a value over
# to. Each row runs hot first, so that the loops run in their copies, then once more.
#
#   ruby Util/array-sum-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/array-sum-matrix.rb > /tmp/ir.txt && diff /tmp/mri.txt /tmp/ir.txt
#   IR_OSR_YIELD=0 ./ir.sh Util/array-sum-matrix.rb > /tmp/off.txt && diff /tmp/mri.txt /tmp/off.txt
#   IR_INT_BLOCK_SUM=0 ./ir.sh Util/array-sum-matrix.rb > /tmp/off2.txt && diff /tmp/mri.txt /tmp/off2.txt
#
# #sum with a block adds its Integers in C# (ArrayOps.IntBlockSum, perf/sumblock) and hands the first other value to
# __array_sum_from__; IR_INT_BLOCK_SUM=0 is __array_sum__ and its Integer loop. The "hand-over" rows are for that.
#
# Every row must match, and the last line be `end'.

$stdout.sync = true

def row(name, value)
  puts "#{name}: #{value.inspect}"
end

def err
  yield
rescue Exception => e
  [e.class, e.message]
end

def hot(n = 300)
  r = nil
  n.times { r = yield }
  r
end

A = (1..100).to_a.freeze
row "ints", [hot { A.sum { |x| x } }, A.sum { |x| x * 3 }, [].sum { |x| x }, [5].sum { |x| x }]
row "float in the middle", [hot { A.sum { |x| x == 50 ? 0.5 : x } }, A.sum { |x| x == 1 ? 0.1 : x }, A.sum { |x| x == 100 ? 1e100 : x }]
row "floats", [hot { A.sum { |x| x / 3.0 } }, [0.1, 0.2, 0.3].sum { |x| x }, [1e100, 1.0, -1e100].sum { |x| x }]
row "nan and infinity", [A.sum { |x| x == 40 ? Float::NAN : x }.nan?, A.sum { |x| x == 40 ? Float::INFINITY : x }, A.sum { |x| x % 2 == 0 ? Float::INFINITY : -Float::INFINITY }.nan?]
row "rationals", [hot { A.sum { |x| x == 30 ? 1r / 3 : x } }, A.sum { |x| Rational(x, 7) }, A.sum { |x| x == 30 ? 1r / 3 : (x == 60 ? 0.25 : x) }]
row "complex", [A.sum { |x| x == 20 ? Complex(1, 2) : x }]
row "strings", [err { A.sum { |x| x.to_s } }, %w[a b c].sum("") { |x| x * 2 }, err { A.sum { |x| x == 70 ? "s" : x } }]
row "nil", [err { A.sum { |x| x == 33 ? nil : x } }, err { A.sum { nil } }]
row "objects", [err { A.sum { |x| x == 10 ? Object.new : x } }.first]
row "break", [hot { A.sum { |x| break [:b, x] if x == 77; x } }, A.sum { |x| break :first }]
row "raise", [err { A.sum { |x| raise "at #{x}" if x == 64; x } }]
row "next", [A.sum { |x| next 0 if x.odd?; x }]
row "mutating", [(a = (1..10).to_a; a.sum { |x| a << x if a.size < 15; x }), (b = (1..10).to_a; b.sum { |x| b.pop; x })]
row "subclass", [Class.new(Array).new(A).sum { |x| x }]
row "redefine Integer#+", begin
  calls = []
  Integer.class_eval { alias_method :__sm_plus, :+; define_method(:+) { |o| calls << o if calls.size < 3 && o.is_a?(Integer); __sm_plus(o) } }
  r = A.sum { |x| x }
  Integer.class_eval { alias_method :+, :__sm_plus; remove_method :__sm_plus }
  [r, calls.size > 0]
end
row "+ returning a Float", begin
  Integer.class_eval { alias_method :__sm_plus2, :+; define_method(:+) { |o| o == 7 ? __sm_plus2(o).to_f : __sm_plus2(o) } }
  r = A.sum { |x| x }
  Integer.class_eval { alias_method :+, :__sm_plus2; remove_method :__sm_plus2 }
  [r, r.class]
end
row "threads", 4.times.map { |t| Thread.new { s = 0; 200.times { s = A.sum { |x| x * t } }; s } }.map(&:value)
# last: a Bignum (an initial value or a sum) makes the copy of the Integer loop retire (its accumulator an object), and the rows after it would run
# only in the generic loop
row "hand-over", [[-(2**63), -1].sum { |x| x }, [2**70, 1, -(2**70)].sum { |x| x }, [10**16, 1.0, -(10**16)].sum { |x| x },
  [1r / 3, 0.5, 2].sum { |x| x }, [1, 1r / 3, 2r / 3].sum { |x| x }, [1, 2, 0.1, 0.2, 3].sum { |x| x }, [1, 2, 3].sum(0.0) { |x| x / 3r }]
row "hand-over errors", [err { [1, :a].sum { |x| x } }, err { ["a", 1].sum("") { |x| x.to_s } }, [[1], [2]].sum([]) { |x| x }, [].sum(7) { |x| x }]
row "init", [A.sum(10) { |x| x }, A.sum(2**70) { |x| x }, A.sum(0.5) { |x| x }, A.sum(1r / 3) { |x| x }, A.sum(1i) { |x| x }]
row "bignums", [hot { A.sum { |x| x * 2**60 } }, A.sum { |x| x == 50 ? 2**64 : x }, [2**62, 2**62, 2**62].sum { |x| x }]
puts "end"
