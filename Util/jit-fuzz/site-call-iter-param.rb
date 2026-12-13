# PR #316 (perf/jit-direct-calls, fixed in 2fb3d661): `j = o.m(j)' in the block of an iterator a typed
# body runs inline, j its parameter. m has an effect, so the typed caller calls it through a site; on a
# class miss whose m returns a Float, the kept result was restored over the j the next iteration had
# just bound, and go returned 1.5 instead of 1.
class KpC; def m(a) = (@k = a; 0); end
class KpF; def m(a) = 1.5; end
class KpP
  def go(o)
    t = 0
    2.times { |j| t += j; j = o.m(j) }
    t
  end
  def go2(o)
    t = 0
    3.times do |j|
      j = o.m(j)
      t += j
    end
    t
  end
end
pr = KpP.new; c = KpC.new
300.times { pr.go(c); pr.go2(c) }
p pr.go(KpF.new), pr.go2(KpF.new), pr.go(c), pr.go2(c)
