# Differential matrix for the hooks the runtime leaves out when they would run the built-in empty method (method_added,
# singleton_method_added, method_removed, method_undefined): a hook defined after many definitions have been made
# without it (the answer cached), on the class, Object, BasicObject, Module or Class, in a module included, prepended or
# extended later, on the singleton class itself, by alias_method or define_method, under a refinement (which a hook call
# does not see), undefined, and removed again; on fresh objects and classes (cold) and after a warm-up (warm); the name
# the hook receives; and threads defining singleton methods on fresh objects.
# Run under CRuby and under ./ir.sh and diff the output - it must be identical.
#
#   ruby Util/hook-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/hook-matrix.rb > /tmp/ir.txt
#   diff /tmp/mri.txt /tmp/ir.txt
$VERBOSE = nil
$step = 0
$log = []
def t(label)
  $step += 1
  $log.clear
  print "#{$step}. ", label.ljust(52), ' => '
  begin
    r = yield
    puts [r, $log.dup].inspect
  rescue Exception => e
    puts "#{e.class}: #{e.message} #{$log.inspect}"
  end
end

PR = proc { 1 }
def dsm(o, n) = o.define_singleton_method(n, &PR)
def warm(k, n = 30) = n.times { |i| dsm(k.new, :"w#{i}") }

# singleton_method_added
K1 = Class.new
t('cold: no hook') { dsm(K1.new, :a) }
warm(K1)
t('warm: no hook') { dsm(K1.new, :b) }
K1.class_eval { def singleton_method_added(n) = $log << [:k1, n] }
t('hook defined on the class later') { dsm(K1.new, :c) }
K1.send(:remove_method, :singleton_method_added)
t('hook removed again') { dsm(K1.new, :d) }

K2 = Class.new; warm(K2)
class Object; def singleton_method_added(n) = $log << [:object, n]; end
t('hook on Object later (warm class)') { dsm(K2.new, :a) }
t('hook on Object later (cold class)') { dsm(Class.new.new, :a) }
class Object; remove_method :singleton_method_added; end
t('Object hook removed') { [dsm(K2.new, :b), dsm(Class.new.new, :b)] }

K3 = Class.new; warm(K3)
class BasicObject; alias_method :__builtin_sma, :singleton_method_added; def singleton_method_added(n) = $log << [:basic, n]; end
t('hook on BasicObject later') { dsm(K3.new, :a) }
t('BasicObject hook, fresh BasicObject subclass') { o = Class.new(BasicObject).new; o.define_singleton_method(:z, &PR) rescue $log << :nodsm; (class << o; self; end).send(:define_method, :y, &PR) }
class BasicObject; alias_method :singleton_method_added, :__id__; end
t('BasicObject hook aliased to __id__ (arity 0)') { dsm(K3.new, :b) }
class BasicObject; define_method(:singleton_method_added) { |n| $log << [:basic_dm, n] }; end
t('BasicObject hook by define_method') { dsm(K3.new, :c) }
class BasicObject; alias_method :singleton_method_added, :__builtin_sma; private :singleton_method_added; end
t('built-in hook aliased back') { [dsm(K3.new, :d), dsm(Class.new.new, :d)] }

K4 = Class.new; warm(K4)
M4 = Module.new { def singleton_method_added(n) = $log << [:m4, n] }
K4.include(M4)
t('hook in a module included later') { dsm(K4.new, :a) }
M4.send(:remove_method, :singleton_method_added)
t('removed from the included module') { dsm(K4.new, :b) }
M4b = Module.new; K4.include(M4b)
M4b.module_eval { def singleton_method_added(n) = $log << [:m4b, n] }
t('hook added to an already included module') { dsm(K4.new, :c) }
M4b.send(:remove_method, :singleton_method_added)

K5 = Class.new; warm(K5)
M5 = Module.new { def singleton_method_added(n) = ($log << [:m5, n]; super) }
K5.prepend(M5)
t('hook in a module prepended later') { dsm(K5.new, :a) }

K6 = Class.new; warm(K6)
M6 = Module.new { def singleton_method_added(n) = $log << [:m6, n] }
t('hook in a module extended into the object') { o = K6.new; o.extend(M6); dsm(o, :a) }
t('object not extended') { dsm(K6.new, :b) }
t('hook on the singleton class itself') { o = K6.new; def o.singleton_method_added(n) = $log << [:own, n]; dsm(o, :c) }
t('clone of an object whose singleton has the hook') { o = K6.new; def o.singleton_method_added(n) = $log << [:own, n]; c = o.clone; $log.clear; dsm(c, :e) }
t('dup of it (no singleton copied)') { o = K6.new; def o.singleton_method_added(n) = $log << [:own, n]; d = o.dup; $log.clear; dsm(d, :f) }
t('hook on the singleton, then removed') { o = K6.new; def o.singleton_method_added(n) = $log << [:own, n]; o.singleton_class.send(:remove_method, :singleton_method_added); dsm(o, :d) }

K7 = Class.new; warm(K7)
module R7; refine(K7) { def singleton_method_added(n) = $log << [:refined, n] }; end
using R7
t('hook in a refinement (not seen by the hook call)') { dsm(K7.new, :a) }
t('refined method callable directly') { K7.new.singleton_method_added(:direct) }

K8 = Class.new; warm(K8)
K8.send(:undef_method, :singleton_method_added)
t('hook undefined in the class') { dsm(K8.new, :a) }
t('undefined hook, def') { o = K8.new; def o.zz; end; :ok }

K9 = Class.new; warm(K9)
K9.class_eval { def log_it(n) = $log << [:alias, n]; alias_method :singleton_method_added, :log_it }
t('hook by alias_method') { dsm(K9.new, :a) }
K10 = Class.new; warm(K10)
K10.send(:define_method, :singleton_method_added) { |n| $log << [:dm, n] }
t('hook by define_method') { dsm(K10.new, :a) }
K11 = Class.new(K10)
t('hook inherited by a subclass made later') { dsm(K11.new, :a) }

class N12 < Numeric; end
t('Numeric subclass (prelude hook raises)') { dsm(N12.new, :a) }
t('Float singleton') { dsm(1.5, :a) }

t('name the hook receives') {
  k = Class.new { def singleton_method_added(n) = $log << [n, n.frozen?, n.equal?(n.to_s.to_sym)] }
  o = k.new; dsm(o, :"dyn#{1 + 1}"); dsm(o, "str"); def o.lit; end; o.singleton_class.send(:alias_method, :al, :lit)
  o.singleton_class.send(:remove_method, :al); o.singleton_class.send(:undef_method, :lit); nil
}
t('singleton_method_removed and _undefined') {
  k = Class.new { def singleton_method_removed(n) = $log << [:rm, n]; def singleton_method_undefined(n) = $log << [:undef, n] }
  o = k.new; dsm(o, :a); dsm(o, :b); o.singleton_class.send(:remove_method, :a); o.singleton_class.send(:undef_method, :b); nil
}
t('class singleton (define_singleton_method on a class)') {
  k = Class.new { def self.singleton_method_added(n) = $log << [:cls, n] }; k.define_singleton_method(:s, &PR); nil
}

# method_added
C20 = Class.new
t('cold: method_added, no hook') { C20.define_method(:a, &PR) }
30.times { |i| C20.define_method(:"w#{i}", &PR) }
t('warm: method_added, no hook') { C20.define_method(:b, &PR) }
C20.define_singleton_method(:method_added) { |n| $log << [:c20, n] }
t('method_added defined later') { [C20.define_method(:c, &PR), C20.class_eval { def d; end }] }
C20.singleton_class.send(:remove_method, :method_added)
t('method_added removed again') { C20.define_method(:e, &PR) }
M21 = Module.new { def method_added(n) = $log << [:m21, n] }
C20.extend(M21)
t('method_added in a module extended later') { C20.define_method(:f, &PR) }
C22 = Class.new; 30.times { |i| C22.attr_accessor :"w#{i}" }
class Module; alias_method :__builtin_ma, :method_added; def method_added(n) = $log << [:module, n]; end
t('method_added on Module later') { [C22.attr_accessor(:x), Module.new.module_eval { def m; end }] }
class Module; alias_method :method_added, :__builtin_ma; private :method_added; end
t('built-in Module hook aliased back') { C22.attr_accessor(:y) }
class Class; def method_added(n) = $log << [:class, n]; end
t('method_added on Class later: class, module') { [Class.new.define_method(:m, &PR), Module.new.define_method(:m, &PR)] }
class Class; remove_method :method_added; end
class BasicObject; def method_added(n) = $log << [:basic, n]; end
t('method_added on BasicObject (Module# comes first)') { Class.new.define_method(:m, &PR) }
class BasicObject; remove_method :method_added; end
class Module; remove_method :method_added; def method_added(n) = $log << [:module2, n]; end
t('Module hook replaced') { Class.new.define_method(:m, &PR) }
class Module; remove_method :method_added; end
t('Module hook removed (BasicObject has none)') { Class.new.define_method(:m, &PR) }
class Module; alias_method :method_added, :__builtin_ma; private :method_added; end
t('fresh classes, no hook') { 20.times.map { Class.new.define_method(:m, &PR) }.uniq }
t('Struct.new and Class.new with attr_accessor') { [Struct.new(:a, :b).new(1, 2).to_a, Class.new { attr_accessor :q }.new.tap { |x| x.q = 3 }.q] }
t('method_removed and method_undefined') {
  k = Class.new { def self.method_removed(n) = $log << [:rm, n]; def self.method_undefined(n) = $log << [:undef, n]; def a; end; def b; end }
  k.send(:remove_method, :a); k.send(:undef_method, :b); nil
}
t('method_added with module_function') {
  m = Module.new { def self.method_added(n) = $log << [:ma, n]; def self.singleton_method_added(n) = $log << [:sma, n]; module_function; def mf; end }
  m.respond_to?(:mf)
}

t('threads, fresh objects, no hook') {
  (1..4).map { |j| Thread.new { k = Class.new; 300.times.count { |i| o = k.new; dsm(o, :"t#{j}_#{i % 7}"); o.respond_to?(:"t#{j}_#{i % 7}") } } }.map(&:value)
}
# (the hook records what it sees; how many of the threads' :x definitions come after it depends on timing, so those are
# not shown. Each thread has made 50 without the hook, and so cached the "no hook" answer, before the hook is defined while
# they go on; each then defines one tagged method after it, which must reach the hook: a thread's stale answer leaves its
# tag out. The main thread's :y, made after the join, is shown last.)
t('threads, hook defined while they run') {
  k = Class.new; seen = Queue.new; warmed = Queue.new; installed = Queue.new
  # (each worker answers exactly once whether it warmed, also when it fails first, so that the row does not wait for it
  # for ever; the hook is defined only once all three have warmed. Every worker is joined before the first error is
  # raised into the row, so none is left running into the next row.)
  th = (1..3).map do |j|
    Thread.new do
      acked = false
      begin
        200.times { |i| dsm(k.new, :x); (warmed << true; acked = true) if i == 49 }
      ensure
        warmed << false unless acked
      end
      installed.pop
      dsm(k.new, :"after#{j}")
    end
  end
  all_warmed = 3.times.map { warmed.pop }.all?
  k.send(:define_method, :singleton_method_added) { |n| seen << n } if all_warmed
  3.times { installed << true }
  errors = th.filter_map { |w| begin; w.join; nil; rescue Exception => e; e; end }
  raise errors.first unless errors.empty?
  dsm(k.new, :y)
  names = []; names << seen.pop until seen.empty?
  [names.grep(/\Aafter/).sort, names.last]
}
