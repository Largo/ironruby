# A call site whose receivers are of many classes (perf/mega, Src/Ruby/Runtime/Calls/MegamorphicSite.cs): a Ruby method, an
# attribute reader and a library method over 12 and 60 classes, from a method and from a block, receivers that are not Ruby
# objects among them, and sites of 4 classes and of 1, which the change does not reach. ns per call; the checksum must be CRuby's.
#
#   ruby Util/perf/ab.rb Util/bench/mega-shapes.rb cruby=ruby "base=..." "new=..." "off=env IR_MEGAMORPHIC=0 ..."
def cpu = Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID)
def t(name, n)
  best = 1e9; sum = nil
  5.times { t0 = cpu; sum = yield n; d = cpu - t0; best = d if d < best }
  puts format("%-12s %9.1f ns  %d", name, best * 1e9 / n, sum)
end
N = (ENV["N"] || 1000).to_i
def n(c) = [c * N / 1000, 1].max

def classes(k) = (1..k).map { |i| c = Class.new; c.class_eval("def m = #{i}; attr_reader :a; def initialize = @a = #{i}"); c }
M60 = classes(60).map(&:new)
M12 = classes(12).map(&:new)
P4 = classes(4).map(&:new)
M1 = classes(1).map(&:new) * 4
# receivers that are not Ruby objects, with a method of the same name
[Integer, NilClass, Symbol, String, Float].each { |c| c.class_eval("def m = 1") }
MIX = M60.first(20) + [1, nil, :s, "s", 2.5] * 2
def call_m(o) = o.m
def call_a(o) = o.a
def call_h(o) = o.hash.class.object_id
# the controls' own site: call_m's has its table once m60 has run
def call_c(o) = o.m
def walk_control(objs, n)
  s = 0
  i = 0
  while i < n
    objs.each { |o| s += call_c(o) }
    i += 1
  end
  s
end
def walk(objs, n)
  s = 0
  i = 0
  while i < n
    objs.each { |o| s += call_m(o) }
    i += 1
  end
  s
end
def walk_block(objs, n)
  s = 0
  n.times { objs.each { |o| s += o.m } }
  s
end
def walk_attr(objs, n)
  s = 0
  n.times { objs.each { |o| s += call_a(o) } }
  s
end
def walk_lib(objs, n)
  s = 0
  n.times { objs.each { |o| s += 1 if call_h(o) } }
  s
end
def walk_mix(objs, n)
  s = 0
  n.times { objs.each { |o| s += call_m(o) } }
  s
end
names = ARGV.empty? ? %w[m60 m12 m60_block a60 lib60 mix p4 m1] : ARGV
names.each do |name|
  case name
  when "m60"      then t(name, n(2000) * 60) { |k| walk(M60, k / 60) }
  when "m12"      then t(name, n(10000) * 12) { |k| walk(M12, k / 12) }
  when "m60_block" then t(name, n(2000) * 60) { |k| walk_block(M60, k / 60) }
  when "a60"      then t(name, n(2000) * 60) { |k| walk_attr(M60, k / 60) }
  when "lib60"    then t(name, n(2000) * 60) { |k| walk_lib(M60, k / 60) }
  when "mix"      then t(name, n(4000) * 30) { |k| walk_mix(MIX, k / 30) }
  when "p4"       then t(name, n(30000) * 4) { |k| walk_control(P4, k / 4) }
  when "m1"       then t(name, n(30000) * 4) { |k| walk_control(M1, k / 4) }
  end
end
