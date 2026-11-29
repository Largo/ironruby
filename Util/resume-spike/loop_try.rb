# Deopts forced inside a while loop and inside begin/rescue/ensure, after effects, checked against CRuby.
$stdout.sync = true
class Acc
  attr_accessor :v
  def initialize; @v = 0; end
end

class W
  def initialize(a); @count = 0; @a = a; @n = 0; @ens = 0; @log = nil; @k = 1; end
  attr_reader :count, :n, :ens, :log
  attr_accessor :a, :k

  # a loop whose iteration has an effect, then something that can deopt, then another effect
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

  # the deopt inside a begin with rescue and ensure clauses
  def guarded(x)
    @n += 1
    begin
      @n += 10
      @y = @a[x] + @k
      @n += 100
    rescue NoMethodError => e
      @log = e.class
    ensure
      @ens = @n
    end
    @n
  end
end

# (defined before the warm-up: a method definition later would take the typed entries down)
class Other; attr_reader :sets; def initialize; @sets = []; end; def v=(x); @sets << x; end; end

w = W.new([1, 2, 3, 4, 5, 6, 7, 8])
o = Acc.new
WARM = [1, 2, 3, 4, 5, 6, 7, 8]
def warm(w, o)
  a, k = w.a, w.k
  w.a = WARM; w.k = 1
  20000.times { w.run(o, 8); w.guarded(3) }
  w.a, w.k = a, k
end
warm(w, o)
p [:warm, w.count, o.v, w.n, w.ens, w.log]

# loop: a Float at index 5 - the iteration's `s = s + @a[i]' deopts after `@count += 1' of the same iteration
w.a = [1, 2, 3, 4, 5, 6.5, 7, 8]
c0 = w.count
p [:loop_float, w.run(o, 8), w.count - c0, o.v]

warm(w, o)
# loop: a Bignum sum overflowing Int on iteration 3
w.a = [1, 2, 2**62, 2**62, 5, 6, 7, 8]
c0 = w.count
p [:loop_bignum, w.run(o, 8), w.count - c0, o.v]

warm(w, o)
# loop: a receiver of another class for `o.v = s' on the 1st iteration (attribute write deopts after @count += 1)
w.a = [1, 2, 3, 4, 5, 6, 7, 8]
oo = Other.new
c0 = w.count
p [:loop_other, w.run(oo, 8), w.count - c0, oo.sets]

warm(w, o)
# begin/rescue/ensure: @a[x] is nil - typed body deopts at `@y = @a[x] + @k' after `@n += 1' and `@n += 10';
# the resumed generic code raises NoMethodError inside the begin: the rescue clause takes it, the ensure clause runs once
w.a = [1, 2, 3, nil]
n0, e0 = w.n, w.ens
p [:rescue, w.guarded(3) - n0, w.ens - n0, w.log]

warm(w, o)
# a Bignum @k: the same statement deopts (no exception) and the rest of the begin runs generically
w.a = [1, 2, 3, 4]
w.k = 2**64
n0, e0 = w.n, w.ens
p [:bignum_in_begin, w.guarded(3) - n0, w.ens - n0]

warm(w, o)
# an exception the rescue clause does not take, raised in the resumed code: the ensure runs, the backtrace is the method's
w.k = "str"
n0, e0 = w.n, w.ens
begin
  w.guarded(3)
rescue TypeError => e
  p [:typeerror, w.n - n0, w.ens - n0]
  puts e.backtrace.first(3).map { |l| l.sub(/^.*\//, '') }
end
