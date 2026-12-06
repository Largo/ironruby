# Differential matrix for call sites whose receivers are of more classes than a dispatcher chain holds (perf/mega,
# Src/Ruby/Runtime/Calls/MegamorphicSite.cs): such a site finds the dispatcher of the receiver's class in a table by the class's
# method version, learns a class it has none for, and sends anything else to the chain it held before. Each row warms its site
# with receivers of 40 classes first, then changes something and calls again.
#
#   ruby Util/megamorphic-matrix.rb > /tmp/cruby.txt
#   IR_CONFIG=Release ./ir.sh Util/megamorphic-matrix.rb | diff /tmp/cruby.txt -
#   IR_MEGAMORPHIC=0 IR_CONFIG=Release ./ir.sh Util/megamorphic-matrix.rb | diff /tmp/cruby.txt -
#
# Every row must match, and the last line be `end'.
$stdout.sync = true
def row(name)
  r = begin
    yield
  rescue Exception => e
    [e.class, e.message[/\A[^\n]*/]]
  end
  puts "#{name}: #{r.inspect}"
end

def make(k, prefix = "K")
  (1..k).map do |i|
    c = Class.new
    c.class_eval("def m = #{i}; def m1(x) = #{i} + x; def kw(a:, b: 2) = a * b + #{i}; def blk = yield(#{i}); def spl(*a) = a.sum + #{i}; attr_reader :r; def initialize = @r = #{i}")
    Object.const_set("#{prefix}#{i}", c)
  end
end
CS = make(40)
OS = CS.map(&:new)
def call(o) = o.m
def call1(o, x) = o.m1(x)
def call_kw(o) = o.kw(a: 3)
def call_blk(o) = o.blk { |v| v * 10 }
def call_spl(o, a) = o.spl(*a)
def call_r(o) = o.r
def warm(&b) = 3.times { OS.each(&b) }

warm { |o| call(o) }
row("hot") { OS.sum { |o| call(o) } }
row("args") { warm { |o| call1(o, 1) }; OS.sum { |o| call1(o, 2) } }
row("keywords") { warm { |o| call_kw(o) }; OS.sum { |o| call_kw(o) } }
row("block") { warm { |o| call_blk(o) }; OS.sum { |o| call_blk(o) } }
row("splat") { warm { |o| call_spl(o, [1, 2]) }; OS.sum { |o| call_spl(o, [1, 2, 3]) } }
row("reader") { warm { |o| call_r(o) }; OS.sum { |o| call_r(o) } }
row("redefine") { K7.class_eval("def m = 700"); [call(OS[6]), OS.sum { |o| call(o) }] }
row("redefine back") { K7.class_eval("def m = 7"); call(OS[6]) }
row("remove_method") { K8.send(:remove_method, :m); [call(OS[7])] }
row("define again") { K8.class_eval("def m = 88"); call(OS[7]) }
row("undef_method") { K9.send(:undef_method, :m); call(OS[8]) }
row("after undef") { OS.reject { |o| o.is_a?(K9) }.sum { |o| call(o) } }
row("singleton") { o = K10.new; def o.m = -1; [call(o), call(OS[9]), call(K10.new)] }
row("extend") { o = K11.new; o.extend(Module.new { def m = super + 1000 }); [call(o), call(OS[10])] }
row("include") { K12.include(Module.new { def m = -12 }); call(OS[11]) }
row("prepend") { K13.prepend(Module.new { def m = super * 100 }); call(OS[12]) }
row("method_missing") { c = Class.new { def method_missing(n, *a) = n == :m ? [:mm, a] : super; def respond_to_missing?(*) = true }; [call(c.new), call(OS[0])] }
row("no method") { call(Object.new) }
class Priv; private def m = :private; end
class Prot; protected def m = :protected; end
row("private") { call(Priv.new) }
row("protected") { call(Prot.new) }
row("subclass") { s = Class.new(K14) { def m = super + 1400 }; [call(s.new), call(OS[13])] }
row("non-objects") do
  [Integer, NilClass, Symbol, String, Float, TrueClass].each { |c| c.class_eval("def m = :#{c.name.downcase}") }
  [call(1), call(nil), call(:s), call("s"), call(2.5), call(true), call(2**70), call(OS[0])]
end
row("modules as receivers") do
  ms = (1..12).map { |i| Module.new.tap { |m| m.define_singleton_method(:m) { i * 1000 } } }
  3.times { ms.each { |m| call(m) } }
  [ms.sum { |m| call(m) }, call(OS[1])]
end
row("struct readers") do
  ss = (1..12).map { |i| Struct.new(:r).new(i) }
  3.times { ss.each { |s| call_r(s) } }
  [ss.sum { |s| call_r(s) }, call_r(OS[2])]
end
row("backtrace") do
  K15.class_eval("def m = raise('boom')")
  begin
    call(OS[14])
  rescue => e
    e.backtrace.first(3).map { |l| l.sub(/\A.*\//, "") }
  end
end
row("caller") { K16.class_eval("def m = caller(0, 3).map { |l| l.sub(/\\A.*\\//, '') }"); call(OS[15]) }
row("refinement") do
  r = Module.new { refine(K17) { def m = :refined } }
  Module.new { using r; def self.go(o) = o.m }.go(OS[16]) rescue $!.class
end
row("refined site") do
  r = Module.new { refine(K18) { def m = :refined18 } }
  mod = Module.new do
    using r
    def self.go(os) = os.map { |o| o.m }
  end
  os = OS.first(8) + OS[16, 4] + OS[20, 20]
  3.times { mod.go(os) }
  mod.go(os).values_at(8, 9, 10)
end
row("many classes") do
  more = make(300, "L").map(&:new)
  2.times { more.each { |o| call(o) } }
  [more.sum { |o| call(o) }, OS.reject { |o| o.is_a?(K9) || o.is_a?(K15) || o.is_a?(K16) }.sum { |o| call(o) }]
end
row("threads") do
  ts = 4.times.map do |t|
    Thread.new do
      s = 0
      300.times do |k|
        CS[20 + t].class_eval("def m = #{k}") if k % 50 == 0
        OS[30..].each { |o| s += call(o) }
      end
      s
    end
  end
  ts.map(&:value).size
end
# a site that sees a new singleton class on every call (the table takes each in place and starts over past its 256
# entries), the same objects again, the class's method redefined, and threads adding classes while others call
class SC1; def m = 1; end
row("singleton churn") do
  objs = 1500.times.map { |i| o = SC1.new; (def o.m = 2) if i.odd?; o }
  first = objs.sum { |o| call(o) }
  again = 3.times.sum { objs.sum { |o| call(o) } }
  SC1.class_eval { def m = 10 }
  [first, again, objs.sum { |o| call(o) }]
end
row("singleton churn, threads") do
  ts = 4.times.map do |t|
    Thread.new do
      bad = 0
      2000.times do |i|
        o = SC1.new
        (def o.m = 3) if i % 3 == 0
        bad += 1 unless call(o) == (i % 3 == 0 ? 3 : 10)
      end
      bad
    end
  end
  ts.map(&:value)
end
puts "end"
