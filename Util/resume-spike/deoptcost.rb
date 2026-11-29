# What a resumed call costs: the same method typed, typed but resuming in the interpreter on every call, and generic.
class Acc; attr_accessor :v; def initialize; @v = 0; end; end
class W
  def initialize(a); @count = 0; @a = a; end
  attr_accessor :a
  def run(o, n)
    i = 0
    s = 0
    while i < n
      @count += 1
      s = s + @a[i]
      o.v = s
      i += 1
    end
    s
  end
end
w = W.new([1, 2, 3, 4, 5, 6, 7, 8]); o = Acc.new
200_000.times { w.run(o, 8) }
def t(label, n)
  t0 = Process.clock_gettime(Process::CLOCK_MONOTONIC)
  n.times { yield }
  dt = Process.clock_gettime(Process::CLOCK_MONOTONIC) - t0
  printf "%-28s %8.0f ns/call\n", label, dt * 1e9 / n
end
3.times do
  w.a = [1, 2, 3, 4, 5, 6, 7, 8]
  t("no deopt", 500_000) { w.run(o, 8) }
  w.a = [1, 2, 3, 4, 5, 6.5, 7, 8]
  t("deopt at iteration 6", 100_000) { w.run(o, 8) }
  w.a = [1.5, 2, 3, 4, 5, 6, 7, 8]
  t("deopt at iteration 1", 100_000) { w.run(o, 8) }
end
