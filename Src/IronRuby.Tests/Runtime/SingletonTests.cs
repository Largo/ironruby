/* ****************************************************************************
 *
 * Copyright (c) Microsoft Corporation. 
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
 * copy of the license can be found in the License.html file at the root of this distribution. If 
 * you cannot locate the  Apache License, Version 2.0, please send an email to 
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 *
 * ***************************************************************************/

using System;
namespace IronRuby.Tests {
    public partial class Tests {
        /// <summary>
        /// A module's singleton class describes itself as "#&lt;Class:" + the module's #inspect + "&gt;", as MRI's rb_mod_to_s
        /// does: an #inspect override shows, and a name the default external encoding cannot take is escaped.
        /// </summary>
        public void SingletonClass_ToS1() {
            TestOutput(@"
class Foo; def self.to_s = ""X""; def self.inspect = ""I""; end
class Café; end
p Foo.singleton_class.to_s, Foo.singleton_class.singleton_class.inspect, String.singleton_class.to_s, String.singleton_class.to_s.encoding
p Café.singleton_class.to_s, Café.singleton_class.to_s.encoding
Encoding.default_external = Encoding::US_ASCII
s = Café.singleton_class.to_s
Encoding.default_external = Encoding::UTF_8
p s, s.encoding
", @"
""#<Class:I>""
""#<Class:#<Class:I>>""
""#<Class:String>""
#<Encoding:US-ASCII>
""#<Class:Café>""
#<Encoding:UTF-8>
""#<Class:Caf\\u00E9>""
#<Encoding:US-ASCII>
");
        }

        public void MainSingleton1() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts self.to_s
");
            }, "main");
        }

        public void MainSingleton2() {
            AssertOutput(delegate() {
                CompilerTest(@"
module M
  def foo
    puts 'foo'
  end
end

include M
foo
");
            }, "foo");
        }

        /// <summary>
        /// Ruby class.
        /// </summary>
        public void Singletons1A() {
            Singletons1_Test("C", null);
        }

        /// <summary>
        /// Object.
        /// </summary>
        public void Singletons1B() {
            Singletons1_Test("Object", null);
        }

        /// <summary>
        /// A subclass of a CLR class.
        /// </summary>
        public void Singletons1C() {
            Singletons1_Test("X", "< System::Collections::ArrayList");
        }

        /// <summary>
        /// A CLR class.
        /// </summary>
        public void Singletons1D() {
            Singletons1_Test("System::Collections::ArrayList", null);
        }

        public void Singletons1_Test(string/*!*/ className, string inherits) {
            TestOutput(String.Format(@"
class {0} {1}
end

x, y = {0}.new, {0}.new

class << x
  def foo; 1; end
end

class << y
  def foo; 2; end
end

p x.foo, y.foo
", className, inherits), 
@"
1
2
");
        }

        public void Singletons2() {
            TestOutput(@"
class C
  def i_C
    puts 'i_C'
  end

  def self.c_C
    puts 'c_C'
  end
end

x = C.new
y = C.new

class << x
  $x1 = self

  def i_x1
    puts 'i_x1'
  end

  def self.c_x1
    puts 'c_x1'
  end
end

x.i_x1
x.i_C

x.c_x1 rescue puts 'X'
x.c_C rescue puts 'X'
y.i_x1 rescue puts 'X'
",
@"
i_x1
i_C
X
X
X
");
        }

        public void Singletons3() {
            AssertOutput(delegate() {
                CompilerTest(@"
class C
  def foo
    puts 'C_foo'
  end   
end

class Class
  def foo
    puts 'Class_foo'
  end
end

x = C.new

class << x 
  $C1 = self
end

$C1.foo
");
            }, @"
Class_foo
");
        }

        public void SingletonCaching1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class C  
  def foo
    puts 'foo'
  end
end

c = C.new
c.foo

class << c
  def foo
    puts 'bar'
  end
end
c.foo
");
            }, @"
foo
bar");
        }

        /// <summary>
        /// IRubyObjects.
        /// </summary>
        public void SingletonCaching2A() {
            AssertOutput(() => CompilerTest(@"
class C
end

foo = C.new
bar = C.new
def foo.to_s; 'ok'; end
puts bar.to_s
puts foo.to_s
"), @"
#<C:*>
ok
", OutputFlags.Match);
        }

        /// <summary>
        /// Object.
        /// </summary>
        public void SingletonCaching2B() {
            AssertOutput(() => CompilerTest(@"
foo = Object.new
bar = Object.new
def foo.to_s; 'ok'; end
puts bar.to_s
puts foo.to_s
"), @"
#<Object:*>
ok
", OutputFlags.Match);
        }

        /// <summary>
        /// CLR types.
        /// </summary>
        public void SingletonCaching2C() {
            TestOutput(@"
A = System::Collections::ArrayList
class A
  def to_s
    'base'
  end
end

foo, bar = A.new, A.new
puts bar.to_s
puts foo.to_s
def foo.to_s; 'singleton 1'; end
puts bar.to_s
puts foo.to_s
def foo.to_s; 'singleton 2'; end
[bar, foo, nil, 1].each { |x| puts x.to_s }
", @"
base
base
base
singleton 1
base
singleton 2

1
");
        }

        public void Scenario_ClassVariables_Singletons() {
            TestOutput(@"
class C
end

module M
  class << 'x'
    $Sx = self
    class << C
      $SC = self
      @@a = 1
      class_variable_set :@@ea, 1
    end
    @@b = 2
    class_variable_set :@@eb, 2
  end
  @@c = 3
  class_variable_set :@@em, 3
end

p M.class_variables.sort
p $SC.class_variables.sort
p $Sx.class_variables.sort
", @"
[:@@a, :@@b, :@@c, :@@em]
[:@@ea]
[:@@eb]
");
        }

        public void AllowedSingletons1() {
            TestOutput(@"
# a regexp literal is frozen, so defining a singleton method on one raises FrozenError,
# which is what CRuby 4.0.6 does too. Opening its singleton class still works, see
# AllowedSingletons2.
ok = ['x', true, false, nil]
error = [1 << 70, 1, 1.0, :foo, //]

ok.each do |x| 
  def x.foo; end 
end

error.each { |x| 
  begin
    def x.foo; end
  rescue
  else
    raise x.to_s
  end
}

puts 'ok'
",
@"ok"
);
        }

        public void AllowedSingletons2() {
            TestOutput(@"
# The same list as AllowedSingletons1 above, because the two questions are the same one:
# a Bignum and a Float hold no state to hang a singleton class on, whatever is being asked
# of it. CRuby 4.0.6 raises TypeError for all four.
ok = ['x', true, false, nil, //]
error = [1 << 70, 1.0, 1, :foo]

ok.each do |x| 
  class << x; end
end

error.each { |x| 
  begin
    class << x; end
  rescue
  else
    raise x.to_s
  end
}

puts 'ok'
",
@"ok"
);
        }

        public void SingletonMethodDefinitionOnSingletons1() {
            TestOutput(@"
def true.foo; 't'; end
def false.bar; 'f'; end
def nil.baz; 'n'; end

print true.foo, false.bar, nil.baz
", @"
tfn
");
        }

        /// <summary>
        /// Singleton(module)'s super-class is singleton(Module).
        /// </summary>
        public void ModuleSingletons1() {
            TestOutput(@"
class Class
  def self.c_c
    :c_c
  end 
end

class Module
  def self.c_m
    :c_m
  end 
end

module M
  class << self
    $SM = self
  end  
end 

$SM.method(:c_c) rescue p $!
$SM.c_c rescue p $!

p $SM.c_m
", @"
#<NameError: undefined method 'c_c' for class '#<Class:Module>'>
#<NoMethodError: undefined method 'c_c' for class #<Class:M>>
:c_m
");
        }

        /// <summary>
        /// Cannot instantiate singleton(class).
        /// </summary>
        public void ClassSingletons1() {
            TestOutput(@"
class C; end
class << C
  p method(:new)
  new rescue p $!
end
", @"
#<Method: #<Class:#<Class:C>>(Class)#new(*)>
#<TypeError: can't create instance of virtual class>
");
        }

        private const string SingletonHelpers = @"
def get_singletons(cls, n)
  result = [cls]
  n.times do  
    cls = class << cls; self; end
    result << cls
  end
  result
end
";

        /// <summary>
        /// Class#superclass of a singleton class. The first level agrees with MRI now: the
        /// singleton class of a class has the singleton class of its superclass above it, and the
        /// singleton class of an object has the object's class. It used to answer the object's
        /// *metaclass* at every level, which is what this test recorded.
        ///
        /// The deeper levels build MRI's meta tower too (#&lt;Class:#&lt;Class:Object&gt;&gt; and so
        /// on); every superclass below is what CRuby 4.0 answers.
        /// </summary>
        public void DummySingletons1() {
            Engine.Execute(SingletonHelpers);
            AssertOutput(() =>
                CompilerTest(@"
[
  class C; self; end,
  module M; self; end,
  class MM < Module; new; end
].each do |c|
  get_singletons(c, 4).each do |s|
    printf '%-50s %s', s, s.superclass rescue print $!
    puts
  end
  puts
end
"), @"
C                                                  Object
#<Class:C>                                         #<Class:Object>
#<Class:#<Class:C>>                                #<Class:#<Class:Object>>
#<Class:#<Class:#<Class:C>>>                       #<Class:#<Class:#<Class:Object>>>
#<Class:#<Class:#<Class:#<Class:C>>>>              #<Class:#<Class:#<Class:#<Class:Object>>>>

undefined method 'superclass' for module M
#<Class:M>                                         Module
#<Class:#<Class:M>>                                #<Class:Module>
#<Class:#<Class:#<Class:M>>>                       #<Class:#<Class:Module>>
#<Class:#<Class:#<Class:#<Class:M>>>>              #<Class:#<Class:#<Class:Module>>>

undefined method 'superclass' for module #<MM:0x*>
#<Class:#<MM:0x*>>                  MM
#<Class:#<Class:#<MM:0x*>>>         #<Class:MM>
#<Class:#<Class:#<Class:#<MM:0x*>>>> #<Class:#<Class:MM>>
#<Class:#<Class:#<Class:#<Class:#<MM:0x*>>>>> #<Class:#<Class:#<Class:MM>>>
", OutputFlags.Match);
        }

        public void DummySingletons2() {
            Engine.Execute(SingletonHelpers);
            TestOutput(@"
class MetaModule < Module
end
MM = MetaModule.new

[Object, Module, Class, MetaModule].each do |c|
  s = class << c; self; end
  
  c.send(:define_method, :f) { c.name }
  s.send(:define_method, :f) { 'S(' + c.name + ')' }
end

[
  MM,
  module M; self; end,
  Module,
  MetaModule
].each do |c|
  get_singletons(c, 2).each do |s|                                      # the results differ from MRI for other values than 2, it seems like a bug in MRI
    printf '%-30s %s', s, s.f
    puts    
  end
  puts
end
", @"
MM                             MetaModule
#<Class:MM>                    S(MetaModule)
#<Class:#<Class:MM>>           S(Class)

M                              Module
#<Class:M>                     S(Module)
#<Class:#<Class:M>>            S(Class)

Module                         S(Module)
#<Class:Module>                S(Class)
#<Class:#<Class:Module>>       S(Class)

MetaModule                     S(MetaModule)
#<Class:MetaModule>            S(Class)
#<Class:#<Class:MetaModule>>   S(Class)
");
        }
        

        /// <summary>
        /// A call site that sees a new singleton class on every call goes megamorphic, and its table takes each class in place,
        /// starting over past MaxEntries (MegamorphicSite.Insert): the objects called again, and the class's method redefined.
        /// </summary>
        public void Singletons_MegamorphicChurn1() {
            TestOutput(@"
require 'ruby4'
class C
  def x = 1
end
def call_x(o) = o.x
objs = 600.times.map { |i| o = C.new; (def o.x = 2) if i.odd?; o }
s = objs.sum { |o| call_x(o) }
s2 = 3.times.sum { objs.sum { |o| call_x(o) } }
C.class_eval { remove_method :x; def x = 10 }
p [s, s2, objs.sum { |o| call_x(o) }]
", @"
[900, 2700, 3600]
");
        }

        /// <summary>
        /// The singleton classes of classes and modules answer lookups of names they have no entry for from their superclass's
        /// lookup cache (RubyModule.InheritsMethodLookupsNoLock): the method_added hook asked at each def in a new class, a
        /// class method defined on the superclass, made private there or removed, a module extended, and a method of Module
        /// defined, prepended and removed after the lookups were made.
        /// </summary>
        public void Singletons_ClassLookups1() {
            TestOutput(@"
$log = []
k = Class.new { def a = 1 }
k.class_eval { def b = 2 }
Object.define_singleton_method(:method_added) { |n| $log << [:obj, n] }
k.class_eval { def c = 3 }
class << Object; remove_method :method_added; end
k.class_eval { def d = 4 }
k.define_singleton_method(:method_added) { |n| $log << [:own, n] }
k.class_eval { def e = 5 }
m = Module.new { def x = 1 }
$on = true
Module.prepend(Module.new { def method_added(n) = ($on ? $log << [:mod, n] : super) })
m.module_eval { def y = 2 }
$on = false
m.module_eval { def z = 3 }
p $log
class P; end
c = Class.new(P)
r = [c.respond_to?(:foo)]
def P.foo = :pfoo
r << c.respond_to?(:foo) << c.foo
mod = Module.new { def modm = :modm }
r << c.respond_to?(:modm)
c.extend(mod)
r << c.respond_to?(:modm) << c.modm
sub = Class.new(c)
r << sub.respond_to?(:modm) << sub.foo
class << P; private :foo; end
r << c.respond_to?(:foo) << c.respond_to?(:foo, true)
mm = Module.new
r << mm.respond_to?(:mfun)
class Module; def mfun = :mf; end
r << mm.respond_to?(:mfun) << mm.mfun
class Module; remove_method :mfun; end
r << mm.respond_to?(:mfun)
p r
k2 = Class.new { def self.singleton_method_added(n) = ($sma ||= []) << n; def self.q = 1 }
k2.define_singleton_method(:w) { }
p $sma
p((1..4).map { Thread.new { n = 0; 200.times { n += Class.new { def a = 1 }.new.a }; n } }.map(&:value))
", @"
[[:obj, :c], [:own, :e], [:mod, :y]]
[false, true, :pfoo, false, true, :modm, true, :pfoo, false, true, false, true, :mf, false]
[:singleton_method_added, :q, :w]
[200, 200, 200, 200]
");
        }

        /// <summary>
        /// The singleton class of an object is made without a singleton class of its own (RubyContext.GetOrCreateInstanceSingleton):
        /// the dummy of the object's class stands in until something asks for it, and it is then made as it was made with the
        /// singleton class. Methods of the class's singleton class seen from the singleton class, the singleton class of the
        /// singleton class and of that, def, define_singleton_method and extend on a singleton class, class << self inside
        /// class << o, clone, freeze, Marshal, instance_eval and class_eval, and threads.
        /// </summary>
        public void Singletons_LazyMetaclass1() {
            TestOutput(@"
class K; def self.kc = :kc; end
class << K; def self.kmeta = :kmeta; end
o = K.new
s = o.singleton_class
r = [s.respond_to?(:kc), s.kc, s.singleton_class?, s.superclass, s.instance_methods(false), s.singleton_methods, s.frozen?]
r << s.respond_to?(:kmeta) << (s.kmeta rescue :nometa)
m = s.singleton_class
r << m.superclass << m.singleton_class? << m.ancestors.take(3).map { _1.inspect.sub(/0x\h+/, ""X"") } << m.respond_to?(:kmeta) << m.kmeta
r << m.singleton_class.superclass << (s.singleton_class.equal?(m))
p r
o2 = K.new
s2 = o2.singleton_class
def s2.smeth = :smeth
r = [s2.smeth, s2.singleton_methods, s2.singleton_class.instance_methods(false)]
o3 = K.new
s3 = o3.singleton_class
s3.define_singleton_method(:dsm) { :dsm }
r << s3.dsm
o4 = K.new
s4 = o4.singleton_class
mod = Module.new { def mm = :mm }
s4.extend(mod)
r << s4.mm << s4.singleton_class.include?(mod)
o5 = K.new
class << o5; def x = :x; class << self; def y = :y; end; end
r << o5.x << o5.singleton_class.y
o6 = K.new
def o6.z = :z
c6 = o6.clone
r << c6.z << c6.singleton_class.instance_methods(false)
o6s = o6.singleton_class
def o6s.meta = :meta
c6b = o6.clone
r << c6b.singleton_class.meta
o7 = K.new; o7.singleton_class; o7.freeze
r << o7.singleton_class.frozen? << (begin; def o7.q; end; rescue => e; e.class; end)
o8 = K.new; o8.singleton_class
r << Marshal.load(Marshal.dump(o8)).class
o9 = K.new
def o9.w = 1
r << (Marshal.dump(o9) rescue $!.class)
o10 = K.new; s10 = o10.singleton_class
r << s10.instance_eval { self.equal?(s10) } << s10.instance_eval { kc }
s10.instance_eval { def ie = :ie }
r << s10.ie
s10.class_eval { def ce = :ce }
r << o10.ce
p r
p (1..4).map { Thread.new { 300.times.count { |i| x = K.new; sc = x.singleton_class; (i % 3 == 0 ? sc.singleton_class.superclass : sc.superclass) == K.singleton_class || sc.superclass == K } } }.map(&:value)
p K.new.singleton_class.singleton_class.singleton_class.superclass
p s.singleton_class.inspect.sub(/0x\h+/, 'X')
p((Object.new.singleton_class.method(:kc) rescue $!.class))
", @"
[true, :kc, true, K, [], [:kc], false, false, :nometa, #<Class:K>, true, [""#<Class:#<Class:#<K:X>>>"", ""#<Class:K>"", ""#<Class:Object>""], true, :kmeta, #<Class:#<Class:K>>, true]
[:smeth, [:smeth, :kc], [:smeth], :dsm, :mm, true, :x, :y, :z, [:z], :meta, true, FrozenError, K, TypeError, true, :kc, :ie, :ce]
[300, 300, 300, 300]
#<Class:#<Class:K>>
""#<Class:#<Class:#<K:X>>>""
NameError
");
        }

        /// <summary>
        /// One def run for many modules - the singleton classes of new objects, new classes - past the module factory's threshold:
        /// each method keeps the body's compilation for its module (RubyMethodBody.GetDelegate with a ModuleVariant). Calls from
        /// several sites, a method redefined, instance_method and bind, a def whose body uses a refinement made before and
        /// after `using', and threads.
        /// </summary>
        public void Singletons_MethodVariants1() {
            TestOutput(@"
require 'ruby4'
class Base; def v = :base; end
K = :k
def mk = (o = Base.new; def o.x = [self.class, v, K]; def o.y(a) = a + 1; o)
objs = 8.times.map { mk }
r1 = objs.map { |o| o.x }.uniq
r2 = objs.sum { |o| o.y(1) }
r3 = objs.map { |o| [o.x[0], o.y(2)] }.uniq
o0 = objs[0]
o0.singleton_class.send(:remove_method, :x)
def o0.x = :redef
p [r1, r2, r3, objs.map(&:x).uniq, objs.map { |o| o.method(:x).owner == o.singleton_class }.uniq]
p objs.map { |o| o.singleton_class.instance_method(:y).bind(o).call(5) }.uniq
p objs.map { |o| o.method(:y).unbind.bind(o).call(6) }.uniq
module R; refine(Integer) { def twice = self * 2 }; end
def mk2 = (o = Object.new; def o.t(n) = (n.twice rescue :none); o)
a = 5.times.map { mk2 }
p a.map { |o| o.t(3) }.uniq
using R
def mk3 = (o = Object.new; def o.t(n) = n.twice; o)
b = 5.times.map { mk3 }
p b.map { |o| o.t(3) }.uniq, a.map { |o| o.t(3) }.uniq
cs = 6.times.map { Class.new { def a = :a; def b = a } }
p cs.map { |c| c.new.b }.uniq, cs.map { |c| c.instance_method(:a).owner == c }.uniq
p (1..4).map { Thread.new { 200.times.count { o = mk; o.x[1] == :base && o.y(1) == 2 } } }.map(&:value)
", @"
[[[Base, :base, :k]], 16, [[Base, 3]], [:redef, [Base, :base, :k]], [true]]
[6]
[7]
[:none]
[6]
[:none]
[:a]
[true]
[200, 200, 200, 200]
");
        }

        /// <summary>
        /// ObjectSpace.each_object finds the singleton classes of objects, which are not registered for it but found in their
        /// superclasses' DependentClasses (RubyContext.GetObjectSpaceModules): of Ruby objects, an extended one, a String, an
        /// Array, a clone's, each_object of a singleton class's singleton class, and singleton classes made by threads.
        /// </summary>
        public void Singletons_ObjectSpace1() {
            TestOutput(@"
class K; end
class K2 < K; end
module M; end
objs = [K.new, K2.new, Object.new, K.new.extend(M), String.new(""str""), [1, 2]]
objs.each(&:singleton_class)
def (objs[2]).x = 1
cl = objs[2].clone
objs << cl
mine = ObjectSpace.each_object(Class).select { |c| c.singleton_class? && objs.any? { |o| o.equal?(c.attached_object) rescue false } }
p mine.size, mine.map { |c| c.attached_object.class }.sort_by(&:to_s)
p ObjectSpace.each_object(Class).count { |c| c == objs[0].singleton_class }
p ObjectSpace.each_object(Module).include?(objs[3].singleton_class), ObjectSpace.each_object(objs[3].singleton_class.singleton_class).to_a == [objs[3].singleton_class] rescue p $!
p K.subclasses.sort_by(&:to_s), ObjectSpace.each_object(K.singleton_class).map { _1.to_s.sub(/0x\h+/, ""X"") }.sort
t = (1..4).map { Thread.new { 300.times.map { o = K.new; o.singleton_class; o } } }
found = ObjectSpace.each_object(Class).count { |c| c.singleton_class? && c.superclass == K }
r = t.map(&:value).flatten
p r.size, ObjectSpace.each_object(Class).count { |c| c.singleton_class? && r.any? { |o| o.equal?(c.attached_object) } } == r.size, found >= 0
", @"
7
[Array, K, K, K2, Object, Object, String]
1
true
true
[K2]
[""#<Class:#<K2:X>>"", ""#<Class:#<K:X>>"", ""#<Class:#<K:X>>"", ""K"", ""K2""]
1200
true
true
");
        }

        /// <summary>
        /// The dependents of a module and of a class (WeakList, whose set for Contains is made by its first call): a module
        /// extended into many objects, some twice, then changed; a class whose instances have singleton classes, changed; a
        /// module included twice; many classes including a module, some twice, then the module changed; threads.
        /// </summary>
        public void Singletons_Dependents1() {
            TestOutput(@"
module M; def m = :m1; end
class K; end
objs = 300.times.map { o = K.new; o.extend(M); o }
objs.first(50).each { |o| o.extend(M) }
r = [objs.map(&:m).uniq, objs[0].singleton_class.ancestors.count(M)]
M.send(:remove_method, :m)
module M; def m = :m2; def n = :n; end
r << objs.map(&:m).uniq << objs[123].n
class K; def k = :k; end
r << objs.map(&:k).uniq
module N; def m = :nm; end
class K; include N; include N; end
r << K.ancestors.take(3) << objs[5].m << K.new.m
k2 = 200.times.map { Class.new(K) { include M } }
k2.first(20).each { |c| c.include(M) }
M.send(:remove_method, :m)
module M; def m = :m3; end
r << k2.map { |c| c.new.m }.uniq << objs.map(&:m).uniq
p r
p (1..4).map { Thread.new { 200.times.count { K.new.extend(M).m == :m3 } } }.map(&:value)
", @"
[[:m1], 1, [:m2], :n, [:k], [K, N, Object], :m2, :nm, [:m3], [:m3]]
[200, 200, 200, 200]
");
        }

        /// <summary>
        /// The file and line an eval told no file name is named after: the innermost frame with a file, read from the frame
        /// records without making the frames (RubyStackTraceBuilder.TryGetFirstRecordedLocation) - in a method, a block, nested
        /// evals, instance_eval and class_eval, a binding, a given file and negative line, 30 frames deep, a backtrace.
        /// </summary>
        public void Eval_DefaultLocation1() {
            TestOutput(@"
def m = eval(""[__FILE__, __LINE__]"")
p m.map { _1.to_s.sub(/\/.*\//, '') }
p eval(""__FILE__"").sub(/\/.*\//, '')
p eval(""eval('__FILE__')"").sub(/\/.*\//, '')
p [1].map { eval(""__LINE__"") }
p instance_eval(""__FILE__"").sub(/\/.*\//, '')
class K; end
p K.class_eval(""__FILE__"").sub(/\/.*\//, '')
p eval(""__FILE__"", binding).sub(/\/.*\//, '')
p eval(""__FILE__"", nil, ""given.rb"", -5), eval(""__LINE__"", nil, ""given.rb"", -5)
def deep(n) = n == 0 ? eval(""__FILE__ + ':' + __LINE__.to_s"") : deep(n - 1)
p deep(30).sub(/\/.*\//, '')
p (begin; eval(""\n\nraise 'x'""); rescue => e; e.backtrace.first.sub(/\/.*\//, ''); end)
p [:a].each_with_object([]) { |_, a| a << eval(""__FILE__"").sub(/\/.*\//, '') }
p Struct.new(:a).new(1).instance_eval(""__FILE__"").sub(/\/.*\//, '')
p [1, 2, 3].map { |i| eval(""#{i} + __LINE__"") }
", @"
[""(eval at Eval_DefaultLocation1.rb:2)"", ""1""]
""(eval at Eval_DefaultLocation1.rb:4)""
""(eval at (eval at Eval_DefaultLocation1.rb:5):1)""
[1]
""(eval at Eval_DefaultLocation1.rb:7)""
""(eval at Eval_DefaultLocation1.rb:9)""
""(eval at Eval_DefaultLocation1.rb:10)""
""given.rb""
-5
""(eval at Eval_DefaultLocation1.rb:12):1""
""(eval at Eval_DefaultLocation1.rb:14):3:in '<main>'""
[""(eval at Eval_DefaultLocation1.rb:15)""]
""(eval at Eval_DefaultLocation1.rb:16)""
[2, 3, 4]
");
        }

        /// <summary>
        /// The names of compiled code carry the method's name and the file escaped (RubyStackTraceBuilder.EncodeMethodName, which
        /// keeps the last path's escape): backtraces of methods and evals whose names and files hold characters that are escaped
        /// there - a bar, a percent sign, parentheses, a non-ASCII letter - and two evals with the same file.
        /// </summary>
        public void Eval_EscapedNames1() {
            TestOutput(@"
# encoding: utf-8
class K
  define_method(""we|ird%(x)"") { raise ""a"" }
  define_method(""ünï"") { caller(0, 1)[0].sub(/\A.*\//, '') }
end
p (begin; K.new.send(""we|ird%(x)""); rescue => e; e.backtrace[0].sub(/\A.*\//, ''); end)
p K.new.send(""ünï"")
p eval(""caller(0, 1)[0]"", nil, ""/tmp/a (b)|c%d/u.rb"", 7)
p eval(""raise 'x' rescue $!.backtrace[0]"", nil, ""(weird) path|%.rb"", 3)
p [1, 2].map { |i| eval(""__FILE__ + caller(0,1)[0]"", nil, ""same(path).rb"", i) }
", @"
""Eval_EscapedNames1.rb:4:in 'block in <class:K>'""
""Eval_EscapedNames1.rb:5:in 'block in <class:K>'""
""/tmp/a (b)|c%d/u.rb:7:in '<main>'""
""(weird) path|%.rb:3:in '<main>'""
[""same(path).rbsame(path).rb:1:in 'block in <main>'"", ""same(path).rbsame(path).rb:2:in 'block in <main>'""]
");
        }

        /// <summary>
        /// What DispatchIntrinsics asks of a library method (is it BasicObject#!=, Kernel#respond_to?) from the members it keeps once
        /// (RubyLibraryMethodInfo.SharedMembers): `!=' shared across classes and not, an alias of it, respond_to? and an alias of it,
        /// methods of singleton classes made by define_singleton_method and sent; Method#clr_members still a new array each time.
        /// </summary>
        public void Dispatch_SharedMembers1() {
            TestOutput(@"
require 'ruby4'
class P; end
class Q; def ==(o) = true; end
objs = 20.times.map { |i| i.even? ? P.new : Q.new }
p objs.map { |o| o != 1 }.tally
p objs.map { |o| o.respond_to?(:==) }.uniq, 1.respond_to?(:+), nil.respond_to?(:foo)
class Object; alias_method :ne2, :!=; end
p P.new.ne2(1), Q.new.ne2(1)
os = 10.times.map { |i| o = Object.new; o.define_singleton_method(:a) { i }; o.define_singleton_method(:b) { i * 2 }; o }
p os.map { |o| o.a + o.b }, os.map { |o| o.respond_to?(:a) }.uniq, os[0].send(:a)
class P; def !=(o) = :custom; end
p objs.map { |o| o != 1 }.tally
module Kernel; alias_method :rt2, :respond_to?; end
p P.new.rt2(:!=)
m = 1.method(:+)
a = m.clr_members
a[0] = nil
p m.clr_members.equal?(m.clr_members), m.clr_members[0].nil?
", @"
{true => 10, false => 10}
[true]
true
false
true
false
[0, 3, 6, 9, 12, 15, 18, 21, 24, 27]
[true]
0
{custom: 10, false => 10}
true
false
false
");
        }

        /// <summary>
        /// A Proc keeps its frozen and shareable flags itself (Proc._stateFlags), not in weak tables: freeze, dup and clone,
        /// instance variables of a frozen proc, lambdas, Ractor.shareable_proc and make_shareable with outer variables that are
        /// shareable or not, a subclass of Proc (whose instances keep the frozen flag in their instance data), and threads.
        /// </summary>
        public void Proc_StateFlags1() {
            TestOutput(@"
require 'ruby4'
pr = proc { 1 }
r = [pr.frozen?]
pr.instance_variable_set(:@a, 1)
pr.freeze
r << pr.frozen? << pr.dup.frozen? << pr.clone.frozen? << pr.instance_variable_get(:@a)
r << (begin; pr.instance_variable_set(:@b, 2); rescue => e; e.class; end)
r << pr.clone.instance_variable_get(:@a)
lm = lambda { 2 }.freeze
r << lm.frozen? << lm.lambda? << lm.call
sp = Ractor.shareable_proc { 3 }
r << sp.frozen? << Ractor.shareable?(sp) << sp.call << Ractor.shareable?(proc { 4 })
name = :x
sp2 = Ractor.shareable_proc { name }
r << Ractor.shareable?(sp2) << sp2.call
x = ""str""
r << (begin; Ractor.shareable_proc { x }; rescue => e; e.class; end)
pp2 = nil.instance_eval { proc { 5 } }
Ractor.make_shareable(pp2)
r << Ractor.shareable?(pp2) << pp2.frozen?
class MyProc < Proc; end
mp = MyProc.new { 6 }
r << mp.frozen? << mp.freeze.frozen? << mp.class << mp.dup.frozen? << mp.clone.frozen?
r << (begin; Ractor.make_shareable(proc { x }); rescue => e; e.class; end)
r << proc { 7 }.frozen? << method(:p).to_proc.frozen?
p r
p (1..4).map { Thread.new { 300.times.count { q = proc { 1 }; q.freeze; q.frozen? && Ractor.shareable?(Ractor.shareable_proc { 2 }) } } }.map(&:value)
", @"
[false, true, false, true, 1, FrozenError, 1, true, true, 2, true, true, 3, false, true, :x, Ractor::IsolationError, true, true, false, true, MyProc, false, true, Ractor::IsolationError, false, false]
[300, 300, 300, 300]
");
        }

        /// <summary>
        /// One site over many objects whose methods define_singleton_method made of blocks: their dispatchers (LibraryDispatcher)
        /// go into the site's megamorphic table (LibraryDispatcher.IsKeyedByReceiverVersion); the objects called again, some of
        /// the methods redefined, and one with an optional parameter.
        /// </summary>
        public void Singletons_MegamorphicBlockMethods1() {
            TestOutput(@"
require 'ruby4'
def call_x(o) = o.x
objs = 600.times.map { |i| o = Object.new; o.define_singleton_method(:x) { i % 3 }; o }
s = objs.sum { |o| call_x(o) }
s2 = 3.times.sum { objs.sum { |o| call_x(o) } }
objs[0, 100].each { |o| o.singleton_class.send(:remove_method, :x); o.define_singleton_method(:x) { 100 } }
s3 = objs.sum { |o| call_x(o) }
q = Object.new
q.define_singleton_method(:x) { |a = 7| a }
p [s, s2, s3, call_x(q)]
", @"
[600, 1800, 10501, 7]
");
        }

        /// <summary>
        /// Class#new at a light site (a method that runs without a scope) over a new class each call takes a construction dispatcher,
        /// as a site with a scope does, rather than a rule per class (RubyCallAction.BindPrecompiled): an initializer that takes the
        /// block, a BasicObject subclass, and a class whose new is its own.
        /// </summary>
        public void RuntimeClasses_LightSiteNew1() {
            TestOutput(@"
def make(k) = k.new(2) { |x| x * 5 }
r = []
300.times { k = Class.new { def initialize(a) = (@v = a + (block_given? ? yield(a) : 0)); attr_reader :v }; r << make(k).v }
b = Class.new(BasicObject) { def initialize(a) = (@a = a); def get = @a }
r << b.new(3).get
o = Class.new { def self.new(*, &) = :custom }
r << make(o)
p r.uniq
", @"
[12, 3, :custom]
");
        }

        /// <summary>
        /// The name method_added and singleton_method_added receive is the interned Symbol, frozen and the same object every
        /// time, whether the method was named with a Symbol (a dynamic one included), a String or a non-ASCII name - the
        /// library method that takes the name files a Symbol's CLR string as the symbol's (IR_HOOK_NAME_FROM_SYMBOL), and
        /// the hook, called or left out, finds it there.
        /// </summary>
        public void Hooks_NameFromSymbol1() {
            TestOutput(@"
$got = []
class C
  def self.method_added(n) = $got << [n, n.frozen?, n.encoding, n.equal?(n.to_s.to_sym)]
  def self.singleton_method_added(n) = $got << [n, n.frozen?, n.encoding, n.equal?(n.to_s.to_sym)]
end
s = :""dyn#{1 + 1}""
C.define_method(s) {}
C.define_method(""str#{3}"") {}
C.define_method(:""é#{4}"") {}
C.attr_accessor :""acc#{5}""
C.define_singleton_method(:""cs#{6}"") {}
C.alias_method :""al#{8}"", :dyn2
$got.each { |x| p x }
p $got[1][0].equal?(s), Symbol.all_symbols.include?(:al8)
p C.define_method(:""ret#{9}"") {}.equal?(:ret9)
p C.instance_method(:""é4"").name.equal?($got[3][0])
", @"
[:singleton_method_added, true, #<Encoding:US-ASCII>, true]
[:dyn2, true, #<Encoding:US-ASCII>, true]
[:str3, true, #<Encoding:US-ASCII>, true]
[:é4, true, #<Encoding:UTF-8>, true]
[:acc5, true, #<Encoding:US-ASCII>, true]
[:acc5=, true, #<Encoding:US-ASCII>, true]
[:cs6, true, #<Encoding:US-ASCII>, true]
[:al8, true, #<Encoding:US-ASCII>, true]
true
true
true
true
");
        }

        /// <summary>
        /// The singleton class of an object with no modules and no entry of a hook's name answers the hook from the object's
        /// class (IR_HOOK_FROM_CLASS): singleton_method_added on fresh objects before and after a warm-up, defined on the class
        /// later and removed, in a module the object is extended with, on the singleton class of an object that is then
        /// cloned (whose singleton class is copied) or dup'ed (whose is not), on Object, and undefined on the class.
        /// </summary>
        public void Hooks_SingletonFromClass1() {
            TestOutput(@"
$log = []
PR = proc { 1 }
def dsm(o, n) = (o.define_singleton_method(n, &PR); r = $log.dup; $log.clear; r)
K = Class.new
r = [dsm(K.new, :a)]
20.times { |i| dsm(K.new, :""w#{i}"") }
r << dsm(K.new, :b)
K.class_eval { def singleton_method_added(n) = $log << [:k, n] }
r << dsm(K.new, :c)
K.send(:remove_method, :singleton_method_added)
r << dsm(K.new, :d)
M = Module.new { def singleton_method_added(n) = $log << [:m, n] }
o = K.new; o.extend(M); r << dsm(o, :e)
o = K.new; def o.singleton_method_added(n) = $log << [:own, n]
$log.clear; r << dsm(o.clone, :f) << dsm(o.dup, :g)
class Object; def singleton_method_added(n) = $log << [:object, n]; end
r << dsm(K.new, :h)
class Object; remove_method :singleton_method_added; end
r << dsm(K.new, :i)
K.send(:undef_method, :singleton_method_added)
r << (dsm(K.new, :j) rescue $!.class)
r.each { |x| p x }
", @"
[]
[]
[[:k, :c]]
[]
[[:m, :e]]
[[:own, :f]]
[]
[[:object, :h]]
[]
NoMethodError
");
        }

        /// <summary>
        /// instance_exec, instance_eval, class_exec and module_exec are [BlockNotKept] (IR_EXEC_BLOCK_REUSE): a literal block
        /// given to them is made again for the next call, BlockParam and all. The module the last call evaluated the block in
        /// must not stay on it: one literal, in a method (whose frame makes it again), goes to instance_exec and to Array#each in turns, and `alias' in it (which, unlike
        /// `def', captures no scope) defines into the receiver's singleton class for the one and into Object for the other.
        /// </summary>
        public void Exec_BlockReuse1() {
            TestOutput(@"
class IE; def initialize(v) = (@v = v); alias run instance_exec; def mark = :m; end
class EA < Array; alias run each; end
class Object; def mark = :om; end
def drive(xs, r)
  i = 0
  while i < xs.size
    xs[i].run { |*a| alias alias_mark mark; r << self.class }
    i += 1
  end
end
r = []
xs = [IE.new(1), EA[5], IE.new(2), EA[6]]
4.times { drive(xs, r) }
p r.first(4)
p xs.map { |x| x.singleton_methods.sort }
p Object.private_method_defined?(:alias_mark) || Object.method_defined?(:alias_mark)
def drive2(x, r) = x.run { |*a| alias alias_two mark; r << self.class }
r2 = []
6.times { |i| drive2(i.even? ? IE.new(i) : EA[i], r2) }
p r2, IE.new(0).singleton_methods, Object.method_defined?(:alias_two) || Object.private_method_defined?(:alias_two)
", @"
[IE, Object, IE, Object]
[[:alias_mark], [], [:alias_mark], []]
true
[IE, Object, IE, Object, IE, Object]
[]
true
");
        }

        /// <summary>
        /// instance_exec, class_exec and module_exec of no to three arguments take them as parameters of their own
        /// (IR_EXEC_TYPED): no array and no dispatch on its count. Each count to four, a lone nil, keyword arguments (still
        /// keywords), a Hash that is not, a lambda's strict arity, a break, no block.
        /// </summary>
        public void Exec_TypedEntries1() {
            TestOutput(@"
class V; def initialize = (@v = 10); end
o = V.new
r = (0..4).map { |n| o.instance_exec(*Array.new(n) { |i| i }) { |*a| [@v, a] } }
r << o.instance_exec(nil) { |x| x.inspect }
r << o.instance_exec(1, k: 2) { |x, k:| [x, k] }
r << o.instance_exec(1, 2, k: 3) { |x, y, k:| [x, y, k] }
r << o.instance_exec({ k: 2 }) { |h| h }
r << (o.instance_exec(1, &lambda { |x, y| [x, y] }) rescue $!.message)
r << o.instance_exec(1, 2, &lambda { |x, y| [x, y, @v] })
r << o.instance_exec([1, 2]) { |x, y| [x, y] }
r << o.instance_exec(1, 2, 3) { break :out }
r << (o.instance_exec(1) rescue $!.class)
m = Module.new
r << (0..4).map { |n| m.module_exec(*Array.new(n) { |i| i }) { |*a| [self == m, a] } }
r << (0..4).map { |n| Class.new.class_exec(*Array.new(n) { |i| i }) { |*a| a.size } }
r << m.module_exec(k: 1) { |k:| k }
r << m.module_exec(1, 2, 3) { |a, b, c| def mm = 1; [a, b, c, instance_methods(false)] }
r << (Class.new.class_exec(1, 2) rescue $!.class)
r.each { |x| p x }
", @"
[10, []]
[10, [0]]
[10, [0, 1]]
[10, [0, 1, 2]]
[10, [0, 1, 2, 3]]
""nil""
[1, 2]
[1, 2, 3]
{k: 2}
""wrong number of arguments (given 1, expected 2)""
[1, 2, 10]
[1, 2]
:out
LocalJumpError
[[true, []], [true, [0]], [true, [0, 1]], [true, [0, 1, 2]], [true, [0, 1, 2, 3]]]
[0, 1, 2, 3, 4]
1
[1, 2, 3, [:mm]]
LocalJumpError
");
        }

        /// <summary>
        /// The module instance_exec evaluates its block in - where a `def' in it goes - for every kind of receiver: a Ruby
        /// object with a singleton class or without (whose class is made by the `def', IR_EXEC_SINGLETON_FAST answering from
        /// the object's immediate class alone), a BasicObject, a Struct, a String and its subclass, an Array, a Hash, nil,
        /// a class, a module, the values that take no singleton (TypeError) and frozen objects (FrozenError).
        /// </summary>
        public void Exec_EvaluationSingleton1() {
            TestOutput(@"
class Plain; end
class Str < String; end
Pt = Struct.new(:x)
with_sc = Plain.new; def with_sc.own = :own
rs = [Plain.new, with_sc, BasicObject.new, Pt.new(1), Str.new(""s""), String.new(""str""), [1], { a: 1 }, 1, :sym, nil, 2.5, 2**70, Plain, Module.new, Plain.new.freeze, 1..2]
rs.each_with_index do |r, i|
  res = begin
    r.instance_exec(i) { |k| def defined_here = :d; k }
    sc = (class << r; self; end) rescue nil
    [:ok, sc ? sc.instance_methods(false).include?(:defined_here) : :no_sc]
  rescue TypeError, FrozenError => e
    [e.class]
  end
  printf ""%2d %-12s %p\n"", i, (Kernel.instance_method(:class).bind_call(r) rescue ""BasicObject""), res
end
p with_sc.singleton_methods.sort, Plain.new.singleton_methods
p Plain.new.instance_exec { singleton_class? rescue self.class }
", @"
 0 Plain        [:ok, true]
 1 Plain        [:ok, true]
 2 BasicObject  [:ok, true]
 3 Pt           [:ok, true]
 4 Str          [:ok, true]
 5 String       [:ok, true]
 6 Array        [:ok, true]
 7 Hash         [:ok, true]
 8 Integer      [TypeError]
 9 Symbol       [TypeError]
10 NilClass     [:ok, true]
11 Float        [TypeError]
12 Integer      [TypeError]
13 Class        [:ok, true]
14 Module       [:ok, true]
15 Plain        [FrozenError]
16 Range        [FrozenError]
[:defined_here, :own]
[]
Plain
");
        }
    }
}
