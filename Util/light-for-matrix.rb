# Differential matrix for `for' loops in methods that run as light frames (MethodDefinition.LightForEnabled): a `for' that
# is not reached on every call, so that the frame starts without its scope and makes it at the loop, as at a call with a
# literal block. Run it under CRuby and under ./ir.sh in every mode, and diff:
#
#   ruby Util/light-for-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/light-for-matrix.rb > /tmp/on.txt
#   IR_LIGHT_FOR=0 ./ir.sh Util/light-for-matrix.rb > /tmp/off.txt
#   IR_LIGHT_FRAMES=0 ./ir.sh Util/light-for-matrix.rb > /tmp/nolight.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/light-for-matrix.rb > /tmp/nojit.txt
#
# Every probe runs N times and reports each distinct answer once. The traps: the loop's variable and a local first
# assigned in its body are the method's (nil when the loop never ran, or its branch was not taken), a local read before
# the loop and written in it is read after it, break with a value, next, redo, return from the body, yield and
# block_given? in the body (the method's block), binding and local_variables in the body and after it, a Hash's pairs, a
# Range, nil (NoMethodError), an object of one's own with each, several variables and a splat, an instance variable and
# an element as the variable, a raise from the body rescued in the method, the loop in a while and in a case, threads.
#
#   IR_LIGHT_FRAMES=why ./ir.sh Util/light-for-matrix.rb 2>&1 >/dev/null | grep -a 'light-for'

N = 2000

def t(label)
  print label.ljust(52), ' => '
  seen = []
  begin
    N.times do |i|
      v = yield i
      seen << v unless seen.include?(v)
    end
    puts seen.map(&:inspect).join(', ')
  rescue Exception => e
    puts "#{seen.map(&:inspect).join(', ')} then #{e.class}: #{e.message[0, 70]}"
  end
end

class Pairs
  def each
    yield 1, 2
    yield 3
    yield [4, 5]
  end
end

class FL
  attr_reader :x
  def after(go, list)
    s = 0
    if go
      for e in list
        s += e
        last = e
      end
    end
    [s, e, last]
  end
  def break_value(go, list)
    r = nil
    if go
      r = for e in list
        break e * 10 if e > 1
      end
    end
    [r, e]
  end
  def nexts(go, list)
    out = []
    if go
      for e in list
        next if e.odd?
        out << e
      end
    end
    [out, e]
  end
  def redoes(go)
    tries = 0
    out = []
    if go
      for e in [1, 2]
        tries += 1
        redo if tries == 1
        out << e
      end
    end
    [tries, out]
  end
  def returns(go, list)
    if go
      for e in list
        return [:early, e] if e == 2
      end
    end
    [:late, e]
  end
  def yields(go, list)
    out = []
    if go
      for e in list
        out << yield(e)
      end
    end
    out
  end
  def given(go)
    r = nil
    if go
      for e in [1]
        r = block_given?
      end
    end
    [r, e]
  end
  def binds(go)
    v = 1
    r = nil
    if go
      for e in [2]
        r = binding.local_variable_get(:v) + e
        v = 5
      end
    end
    [r, v, binding.local_variable_get(:e)]
  end
  def locals(go)
    r = nil
    if go
      for e in [1]
        r = local_variables.sort
      end
    end
    r
  end
  def pairs(go, h)
    out = []
    if go
      for k, v in h
        out << "#{k}=#{v}"
      end
    end
    [out, k, v]
  end
  def splat(go, o)
    out = []
    if go
      for a, *b in o
        out << [a, b]
      end
    end
    [out, a, b]
  end
  def ivar(go, list)
    if go
      for @x in list
      end
    end
    @x
  end
  def element(go, list)
    a = [0]
    if go
      for a[0] in list
      end
    end
    a
  end
  def raises(go, list)
    s = 0
    if go
      for e in list
        s += 1
        raise ArgumentError, "at #{e}" if e == 3
      end
    end
    [s, e]
  rescue ArgumentError => ex
    [s, e, ex.message]
  end
  def in_while(n)
    i = 0
    s = 0
    while i < n
      for j in 1..i
        s += j
      end
      i += 1
    end
    [s, j]
  end
  def in_case(kind, list)
    case kind
    when :sum
      s = 0
      for e in list
        s += e
      end
      [s, e]
    else
      [:none, e]
    end
  end
end

# `for' loops outlined into the iterator's loop once hot (BlockLoopSite, IR_FOR_LOOP_OSR): long lists, so that each call
# runs the copy. The variable and the body's locals are the method's and keep their last values; the loop's value is its
# receiver; the list grows and shrinks under it; an element of another type part way (a deopt); a raise from the body
# with its backtrace and caller from the body (the block's and the iterator's frames); a `for' in a block; a Range with a
# Float end; Array#each and Range#each redefined after the loops are hot, then restored.
class FO
  def sum(list)
    s = 0
    r = for e in list
      s += e
      last = e * 2
    end
    [s, e, last, r.equal?(list)]
  end
  def sum_if(go, list)
    s = 0
    if go
      for e in list
        s += e
      end
    end
    [s, e]
  end
  def range(n)
    s = 0
    r = for i in 1..n
      s += i
    end
    [s, i, r]
  end
  def float_end(n)
    s = 0
    for i in 1..(n + 0.5)
      s += i
    end
    [s, i]
  end
  def grows(list)
    a = list.dup
    s = 0
    for e in a
      s += e
      a << 0 if a.size < 250
    end
    [s, e, a.size]
  end
  def shrinks(list)
    a = list.dup
    s = 0
    for e in a
      s += e
      a.pop if e == 5
    end
    [s, e, a.size]
  end
  def mixed(list)
    s = 0
    for e in list
      s += e
    end
    [s, e]
  rescue TypeError => x
    [:type_error, s, e, x.message[0, 40]]
  end
  def raises_at(list, at)
    s = 0
    for e in list
      s += e
      raise ArgumentError, "at #{e}" if e == at
    end
    s
  rescue ArgumentError => x
    [s, e, x.backtrace_locations.first(3).map(&:label)]
  end
  def callers(list)
    s = 0
    seen = nil
    for e in list
      s += e
      seen = caller_locations(0, 3).map(&:label) if e == list.last
    end
    [s, seen]
  end
  def in_block(list)
    s = 0
    [1].each do |k|
      for e in list
        s += e * k
      end
    end
    s
  end
  def binds(list)
    s = 0
    for e in list
      s += e
    end
    binding.local_variables.sort
  end
end

o = FL.new
t("ran, variables after it")                       { |i| o.after(true, [1, 2, i % 3]) }
t("not ran (branch not taken)")                    { |i| o.after(false, [1, 2, i % 3]) }
t("empty list")                                    { o.after(true, []) }
t("alternating taken and not")                     { |i| o.after(i.odd?, [i % 2, 1]) }
t("break with a value")                            { |i| o.break_value(i % 3 != 0, [1, 2, 3]) }
t("break never reached")                           { o.break_value(true, [0, 1]) }
t("next")                                          { |i| o.nexts(i.even?, [1, 2, 3, 4]) }
t("redo")                                          { |i| o.redoes(i.even?) }
t("return from the body")                          { |i| o.returns(i % 3 != 0, i.odd? ? [1, 2, 3] : [1]) }
t("yield in the body")                             { |i| o.yields(true, [1, i % 2]) { |e| e * 2 } }
t("yield, no block")                               { o.yields(true, [1]) }
t("block_given? in the body")                      { |i| [o.given(true), o.given(true) { }, o.given(i.odd?)] }
t("binding in the body")                           { |i| o.binds(i.odd?) }
t("local_variables in the body")                   { o.locals(true) }
t("a Hash")                                        { |i| o.pairs(i.odd?, {a: 1, b: i % 2}) }
t("several and a splat")                           { |i| o.splat(i.odd?, Pairs.new) }
t("an instance variable")                          { |i| o.ivar(true, [i % 2, :last]) }
t("an element")                                    { |i| o.element(i.odd?, [1, i % 3]) }
t("a Range")                                       { |i| o.after(true, 1..(i % 4)) }
t("nil")                                           { o.after(true, nil) }
t("raise in the body")                             { |i| o.raises(true, [1, 2, i % 4]) }
t("in a while")                                    { |i| o.in_while(i % 4) }
t("in a case")                                     { |i| o.in_case(i.odd? ? :sum : :no, [1, 2]) }
t("threads")                                       { 4.times.map { |k| Thread.new { 300.times.map { |j| o.after(j.odd?, [k, j % 2]) }.uniq } }.map(&:value) }
fo = FO.new
LONG = (1..200).to_a
t("outlined: variables after it, the value")        { |i| fo.sum(LONG + [i % 3]) }
t("outlined: in a branch")                          { |i| fo.sum_if(i % 5 != 0, LONG) }
t("outlined: a Range")                              { |i| fo.range(150 + i % 3) }
t("outlined: a Range, Float end")                   { |i| fo.float_end(150 + i % 2) }
t("outlined: the list grows")                       { |i| fo.grows(LONG.first(100 + i % 2)) }
t("outlined: the list shrinks")                     { |i| fo.shrinks(LONG.first(150)) }
t("outlined: an element of another type")           { |i| fo.mixed(i % 50 == 49 ? LONG + [0.5] + LONG : LONG) }
t("outlined: nil part way")                         { |i| fo.mixed(i % 50 == 49 ? LONG + [nil] + LONG : LONG) }
t("outlined: raise, backtrace")                     { |i| fo.raises_at(LONG, i % 100 == 99 ? 150 : 0) }
t("outlined: caller from the body")                 { |i| fo.callers(LONG + [i % 2]) }
t("outlined: in a block")                           { |i| fo.in_block(LONG + [i % 2]) }
t("outlined: binding after it")                     { fo.binds(LONG) }
t("outlined: threads")                              { 4.times.map { |k| Thread.new { 50.times.map { |j| fo.sum(LONG + [k, j % 2]) }.uniq } }.map(&:value) }
class Array
  alias_method :__lf_each, :each
  def each(&b) = __lf_each { |x| b.(x * 1000) }
end
class Range
  alias_method :__lf_each, :each
  def each(&b) = __lf_each { |x| b.(-x) }
end
t("outlined: Array#each redefined after hot")       { |i| fo.sum([1, 2, i % 3]) }
t("outlined: Range#each redefined after hot")       { |i| fo.range(3 + i % 2) }
class Array
  alias_method :each, :__lf_each
  remove_method :__lf_each
end
class Range
  alias_method :each, :__lf_each
  remove_method :__lf_each
end
t("outlined: restored")                             { |i| [fo.sum(LONG + [i % 2]), fo.range(150)] }
puts "end"
