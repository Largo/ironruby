# Found by Util/jit-fuzz.rb (seed 40154) on PR #316 before 2fb3d661, the fault of
# site-call-iter-param.rb with a callee that answers nil: R0#m has an effect, so the typed run calls
# it through a site; after the warm-up R1#m answers nil, the resume put that nil back over the j the
# next iteration had bound, and `t += j' raised TypeError (nil can't be coerced into Integer).
class FzIpR0
  def m(x)
    @k = x
    x
  end
end
class FzIpR1
  def m(x)
  end
end
class FzIpW
  def run(o, n)
    t = 0
    2.times do |j|
      t += j
      j = o.m(j)
    end
    [t, n]
  end
end
w = FzIpW.new
r0 = FzIpR0.new
r1 = FzIpR1.new
44.times { |i| w.run(r0, i % 3) }
4.times { |i| p w.run(i.odd? ? r1 : r0, i) }
p w.run(r1, 9)
