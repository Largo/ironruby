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
using Microsoft.Scripting;
using IronRuby.Compiler;
using IronRuby.Compiler.Ast;
using IronRuby.Builtins;
using IronRuby.Runtime;

namespace IronRuby.Tests {

    public partial class Tests {
        public void Scenario_Globals1() {
            Context.DefineGlobalVariable("x", 123);
            CompilerTest(@"$z = $x");
            object z = Context.GetGlobalVariable("z");
            AssertEquals(z, 123);
        }

        /// <summary>
        /// $KCODE, $-K and $SAFE lost their special meaning (1.9 and 3.0): they are plain globals.
        /// </summary>
        public void Scenario_Globals2() {
            AssertOutput(delegate() {
                CompilerTest(@"
$KCODE = 'u'
$-K = 1
$SAFE = 'x'
p $KCODE, $-K, $SAFE
");
            }, @"
""u""
1
""x""
");
        }

        /// <summary>
        /// $defout went in 1.9 and $-O never was an MRI global; $$ is the process id.
        /// </summary>
        public void Scenario_Globals3() {
            AssertOutput(delegate() {
                CompilerTest(@"
p global_variables.include?(:$defout), global_variables.include?(:$-O)
p $$ == Process.pid
");
            }, @"
false
false
true
");
        }

        /// <summary>
        /// The default descriptions (rb_any_to_s, rb_obj_inspect, and the core #inspect methods that
        /// start with #&lt;Foo:0x...) are BINARY strings in MRI; a class name, an instance variable name
        /// or a part that is not ASCII takes them over to UTF-8.
        /// </summary>
        public void Scenario_DescriptionEncoding1() {
            TestOutput(@"
require 'ruby4'
class Foo; def initialize(v); @v = v; end; end
class Café; end
o = Object.new
o.instance_variable_set(:@é, 1)
p Object.new.to_s.encoding, Object.new.inspect.encoding, Foo.new(1).inspect.encoding
p Café.new.to_s.encoding, Café.new.inspect.encoding, o.inspect.encoding
p proc {}.inspect.encoding, Thread::Mutex.new.inspect.encoding, binding.inspect.encoding
", @"
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:UTF-8>
#<Encoding:UTF-8>
#<Encoding:UTF-8>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
");
        }

        /// <summary>
        /// Dir, File, File::Stat, MatchData and Exception#inspect are BINARY in MRI while they are ASCII; an
        /// exception with a message that is not gives UTF-8, and one with an empty message gives its class's
        /// name, US-ASCII.
        /// </summary>
        public void Scenario_DescriptionEncoding2() {
            TestOutput(@"
p Dir.new(""."").inspect.encoding, File.open(IO::NULL).inspect.encoding, File::Stat.new(""."").inspect.encoding
p(/(.)/.match(""a"").inspect.encoding)
p RuntimeError.new(""x"").inspect.encoding, RuntimeError.new(""é"").inspect.encoding, RuntimeError.new("""").inspect.encoding
", @"
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:UTF-8>
#<Encoding:US-ASCII>
");
        }

        /// <summary>
        /// The descriptions the prelude builds - Enumerator and its kinds, Data, Set, Fiber - are BINARY while
        /// they are ASCII, as MRI's; a refinement's is US-ASCII, as a module name is.
        /// </summary>
        public void Scenario_DescriptionEncoding3() {
            TestOutput(@"
require 'ruby4'
p [1].each.inspect.encoding, [1].lazy.map { }.inspect.encoding, ([1].each + [2]).inspect.encoding, 1.step(10, 2).inspect.encoding
p Data.define(:a).new(a: 1).inspect.encoding, Set[1].inspect.encoding, Fiber.new { }.inspect.encoding
p Module.new { refine(String) { } }.refinements.first.inspect.encoding, TracePoint.new(:line) { }.inspect.encoding
", @"
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:US-ASCII>
#<Encoding:BINARY (ASCII-8BIT)>
");
        }

        /// <summary>
        /// IO, File, File::Stat and TracePoint#to_s are Kernel's, rb_any_to_s's BINARY #&lt;Class:0x...&gt;, as in MRI:
        /// not the CLR's ToString ("." for a File::Stat), nor a UTF-8 string.
        /// </summary>
        public void Scenario_DescriptionEncoding4() {
            TestOutput(@"
p File.open(IO::NULL).to_s.encoding, File::Stat.new(""."").to_s.encoding, TracePoint.new(:line) { }.to_s.encoding
p File::Stat.new(""."").to_s.match?(/\A#<File::Stat:0x\h+>\z/), TracePoint.new(:line) { }.to_s.match?(/\A#<TracePoint:0x\h+>\z/)
p File.instance_method(:to_s).owner, File::Stat.instance_method(:to_s).owner
", @"
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
true
true
Kernel
Kernel
");
        }

        /// <summary>
        /// Kernel#inspect of an object met again inside its own inspect: MRI's "#&lt;Foo:0x... ...&gt;".
        /// </summary>
        public void Scenario_InspectRecursive1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class Foo; end
o = Foo.new
o.instance_variable_set(:@a, o)
puts o.inspect.gsub(/0x\h+/, 'X')
");
            }, @"
#<Foo:X @a=#<Foo:X ...>>
");
        }

        /// <summary>
        /// MRI prints an object's address as 16 hex digits on a 64-bit build, whatever the address.
        /// Kernel#instance_variables_to_inspect is Ruby 4.0's private hook, nil by default.
        /// </summary>
        public void Scenario_InspectObjectId1() {
            TestOutput(@"
class Foo; end
o = Foo.new
p o.inspect =~ /\A#<Foo:0x\h{16}>\z/, o.to_s =~ /\A#<Foo:0x\h{16}>\z/
p Class.new.inspect =~ /\A#<Class:0x\h{16}>\z/, Object.new.singleton_class.inspect =~ /\A#<Class:#<Object:0x\h{16}>>\z/
p Kernel.private_method_defined?(:instance_variables_to_inspect), o.send(:instance_variables_to_inspect)
o.instance_variable_set(:@a, 1)
p o.inspect.sub(/0x\h+/, 'X')
", @"
0
0
0
0
true
nil
""#<Foo:X @a=1>""
");
        }

        public void Scenario_RubyLocals1() {
            AssertOutput(delegate() {
                CompilerTest(@"
def foo()
  x = 1
  y = 2
  puts x + y
end

foo
");
            }, "3");
        }

        public void Scenario_UninitializedVars1() {
            AssertOutput(delegate() {
                CompilerTest(@"
def foo
  x = 1 if false
  puts x
end

foo
");
            }, @"");
        }

        public void Scenario_UninitializedVars2() {
            AssertExceptionThrown<MemberAccessException>(delegate() {
                CompilerTest(@"
def foo
  puts x
end

foo
");
            });
        }

        public void Scenario_RubyParams1() {
            AssertOutput(delegate() {
                CompilerTest(@"
def foo(a,b)
    puts a + b
end

puts foo(1,2)
");
            },
            @"
3
");
        }

        public void Scenario_RubyParams2() {
            AssertOutput(delegate() {
                CompilerTest(@"
def foo(a, b, c = a + b, d = c + 1)
  puts a,b,c,d
end

foo(1,2) 
");
            },
            @"
1
2
3
4
");
        }

        public void Scenario_RubyMethodMissing1() {
            AssertOutput(delegate {
                CompilerTest(@"
class C
  def method_missing(name, *a)
    puts name, a
  end
end

C.new.foo 1,2,3
");
            }, @"
foo
1
2
3
");

        }
        
        public void Scenario_RubyMethodMissing2() {
            // a bare name is a NameError, as in MRI, also where the top level's method_missing looks up the host's scope first
            AssertExceptionThrown<MemberAccessException>(delegate {
                CompilerTest(@"unknown_method");
            }, delegate(MemberAccessException e) {
                return e.Message.StartsWith("undefined local variable or method 'unknown_method'");
            });
        }

        public void Scenario_RubySingletonConstants1() {
            AssertOutput(delegate {
                CompilerTest(@"
puts nil.to_s
puts true.to_s
puts false.to_s

puts nil | false
puts true & []
puts false ^ []
puts nil.nil?
puts nil.to_i
puts nil.to_f
");
            }, @"

true
false
false
true
true
true
0
0.0
");

        }

        public void Scenario_RubyMath1() {
            AssertOutput(delegate {
                CompilerTest(@"
puts Math.acos(1.0)
puts Math.acos(1)
");
            }, @"
0.0
0.0");

        }

        public void Scenario_RubyScopeParsing() {
            LoggingErrorSink log = new LoggingErrorSink();

            SourceUnitTree p;
            SourceUnit unit;

            unit = Context.CreateSnippet(@"
                class c << G
                end
            ", SourceCodeKind.File);

            // the three errors `ruby -c` reports: the class name (twice, as prism gives it), and the <<
            p = RubyContext.EffectiveParser(unit, new RubyCompilerOptions(), log);
            Assert(p == null && log.FatalErrorCount == 3, String.Format("tree: {0}, fatal errors: {1}, errors: {2}",
                p != null, log.FatalErrorCount, log.ErrorCount));
            log.ClearCounters();

            unit = Context.CreateSnippet(@"
                def goo(&b)
                    end

                    class C
                        def foo()
                           x.goo() { 
                                goo() {
                                    class << M
                                        def bar()
                                            goo() {
                                            }
                                        end
                                    end
                                }
                           } 
                        end
                    end

                BEGIN { goo1() { } }
                END { goo2() { } } 
            ", SourceCodeKind.File);

            p = RubyContext.EffectiveParser(unit, new RubyCompilerOptions(), ErrorSink.Null);
            Assert(p != null && !log.AnyError);
            log.ClearCounters();

            unit = Context.CreateSnippet(@"
                for x in array do
                    goo()
                end
            ", SourceCodeKind.File);

            p = RubyContext.EffectiveParser(unit, new RubyCompilerOptions(), ErrorSink.Null);
            Assert(p != null && !log.AnyError);
            log.ClearCounters();
        }

        /// <summary>
        /// Tests that class lexical scopes are applied to method definitions.
        /// </summary>
        public void Scenario_RubyScopes1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class A; def foo; print 'A'; end; end
class B; def foo; print 'B'; end; end
A.new.foo
B.new.foo
");
            }, @"AB");
        }

        /// <summary>
        /// Uninitialized local variables.
        /// </summary>
        public void Scenario_RubyScopes2A() {
            AssertOutput(delegate() {
                CompilerTest(@"
def foo
  x = 1 if false
  p x
end

foo
");
            }, @"nil");
        }

        /// <summary>
        /// Uninitialized local variables in closure.
        /// </summary>
        public void Scenario_RubyScopes2B() {
            TestOutput(@"
def foo
  x = 1 if false
  1.times { p x }
end

foo
",
@"nil"
);
        }

        /// <summary>
        /// Tests that variables defined in module/class locals scope are not visible outside.
        /// </summary>
        public void Scenario_RubyScopes3() {
            AssertOutput(delegate() {
                CompilerTest(@"
y = 'var'
class C
    x = 'var'
end

def x; 'method'; end
def y; 'method'; end

puts x
puts y
", 1, 0);
            }, @"
method
var");
        }

        public void Scenario_RubyScopes4() {
            AssertOutput(delegate() {
                CompilerTest(@"
module Bar
    class C
      module M
        puts self
      end
    end
end
");
            }, @"
Bar::C::M
");
        }

        public void Scenario_RubyScopes5() {
            AssertOutput(delegate() {
                CompilerTest(@"
module M
  module Z
    E = self
  end
end

include M::Z

puts E
");
            }, @"
M::Z
");
        }

        /// <summary>
        /// Nested module scopes - they don't have DLR tuples and therefore need to be skipped when looking up a storage from closure.
        /// </summary>
        public void Scenario_RubyScopes6() {
            CompilerTest(@"
1.times {
  module M
    module N
      z = 1
      1.times {
        x = z
      }
    end
  end
}
", 1, 0);
        }

        public void NumericLiterals1() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts(1)
puts(-1)
puts(+1)
puts(1.1)
puts(-1.1)
puts(+1.1)

x = 2.0
puts x
puts 2.0
puts 2.1560
");
            }, @"
1
-1
1
1.1
-1.1
1.1
2.0
2.0
2.156
");
        }

        /// <summary>
        /// A Float literal, or an Integer literal that fits in 64 bits, is one object at every evaluation (one box, made when
        /// it was parsed: Literal.TransformReadCore), as CRuby's flonums, fixnums and literal Floats are; the values it gives
        /// as an argument, a local, an element or a key, and what is computed from them, are the literal's.
        /// </summary>
        public void NumericLiterals2() {
            TestOutput(@"
def lits = [0.01, 1.0e-320, 5000, 10000000000, -7, -0.0]
def take(v) = v
a = lits
b = lits
p a.zip(b).map { |x, y| x.equal?(y) && x.object_id == y.object_id }
x = 0.5
3.times { x += 0.5 }
p [x, 0.5, lits]
p [take(0.01).equal?(take(0.01)), take(1.0e-320) + 1.0e-320, take(10000000000) * 3, 1.0 / take(-0.0)]
s = 0.0
i = 0
while i < 1000; s += take(0.01); i += 1; end
p s
h = {}
2.times { |j| h[0.25] = j; h[10000000000] = j }
p h
", @"
[true, true, true, true, true, true]
[2.0, 0.5, [0.01, 1.0e-320, 5000, 10000000000, -7, -0.0]]
[true, 2.0e-320, 30000000000, -Infinity]
9.999999999999831
{0.25 => 1, 10000000000 => 1}
");
        }

        public void NumericOps1() {
            // Overflow tests. What overflows an Int32 is now an Int64, not a BigInteger - only a
            // value too wide for a long reaches BigInteger.
            Assert((long)ClrInteger.Minus(Int32.MinValue) == -(long)Int32.MinValue);
            Assert((long)ClrInteger.Abs(Int32.MinValue) == -(long)Int32.MinValue);

            Assert((long)ClrInteger.Divide(Int32.MinValue, -1) == -(long)Int32.MinValue);
            Assert(ClrInteger.Modulo(Int32.MinValue, -1) == 0);

            var dm = ClrInteger.DivMod(Int32.MinValue, -1);
            Assert((long)dm[0] == -(long)Int32.MinValue);
            Assert((int)dm[1] == 0);

            Assert((int)ClrInteger.LeftShift(1, Int32.MinValue) == 0);
            // 1 << 2**31, which MRI allocates (#89); past .NET's BigInteger size cap (since .NET 9) it is NoMemoryError
            AssertExceptionThrown<OutOfMemoryException>(() => ClrInteger.RightShift(1, Int32.MinValue));
            // the same limit for a left shift spelled as >> of a Bignum, and for the magnitude of -2**k
            AssertExceptionThrown<OutOfMemoryException>(() => ClrInteger.RightShift(System.Numerics.BigInteger.One << 64, -Int32.MaxValue));
            AssertExceptionThrown<OutOfMemoryException>(() => ClrInteger.RightShift(System.Numerics.BigInteger.One << 64, Int32.MinValue));
            AssertExceptionThrown<OutOfMemoryException>(() => ClrInteger.LeftShift(System.Numerics.BigInteger.MinusOne, 2147483584));
        }

        public void Scenario_RubyInclusions1() {
            AssertOutput(delegate() {
                CompilerTest(@"
module M
  def foo
    puts 'foo'
  end
end

class C
  include M
end

C.new.foo
");
            }, "foo");
        }

        public void Scenario_RubyClassVersions1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class C
  def m
    puts 'v1'
  end
end

C.new.m

class C
  def m
    puts 'v2'
  end
end

C.new.m
");
            },
@"
v1
v2
");
        }

        public void Scenario_RubyClassVersions2() {
            AssertOutput(delegate() {
                CompilerTest(@"
module M
  def m; puts 'v1'; end
end

module N
  def m; puts 'v2'; end
end

class C
  include M
end

class D < C 
end

D.new.m

class D
  include N
end

D.new.m
");
            },
@"
v1
v2
");
        }

        public void InvokeMemberCache1() {
            AssertOutput(delegate() {
                CompilerTest(@"
def try_call
  B.m rescue puts 'error' 
end

class B; end

try_call       # m not defined

class Class
  def m; puts 'ok' end
end

try_call       # m defined on Class
");
            },
@"
error
ok
");
        }

        public void Scenario_RubyBlockExpressions1() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts class Foo
  'A'
end

puts def bar
  'B'
end

puts module M
  'C'
end

puts begin
  'D'
end

x = ('E'; 'F')
puts x
", 1, 0);
            }, @"
A
bar
C
D
F");
        }

        public void Scenario_ClassVariables1() {
            TestOutput(@"
module M
  @@m = 1
  
  def goo
    @@n = 2
  end
end

class C
  include M

  def foo
    @@a = 1
  end
  
  @@b = 2
  @@c = 1
end

class D < C
  def bar
    @@c = 3
  end
  
  @@d = 4
end

C.new.foo
D.new.bar
C.new.goo

p C.class_variables.sort
p D.class_variables.sort
p M.class_variables.sort
", @"
[:@@a, :@@b, :@@c, :@@m, :@@n]
[:@@a, :@@b, :@@c, :@@d, :@@m, :@@n]
[:@@m, :@@n]
");  // class_variables includes inherited ones by default (as CRuby does)
        }

        public void Scenario_ClassVariables2() {
            AssertOutput(delegate() {
                CompilerTest(@"
class C
  @@x = 1
end

class D < C
  remove_class_variable :@@x rescue puts 'Error'
  @@y = 'foo'
  puts remove_class_variable(:@@y)
end
");
            }, @"
Error
foo
");
        }



        public void Return1() {
            TestOutput(@"
def foo()
  return 123
end

p foo
", @"
123
");
        }

        public void Return2() {
            TestOutput(@"
def f1
  return *[1,2],*[3,4],5,*[6],*[],*7,*nil
end

def f2
  return 1,2,3, a: 2, b: 3
end

def f3
  return :a => 2, :b => 3
end

def f4
  a = [2,3]
  return 1, *a, :a => 2, :b => 3
end

p f1, f2, f3, f4
", @"
[1, 2, 3, 4, 5, 6, 7]
[1, 2, 3, {a: 2, b: 3}]
{a: 2, b: 3}
[1, 2, 3, {a: 2, b: 3}]
");
        }
        
        public void Return3() {
            TestOutput(@"
x = while true do
  break 1,2,3
end
puts x
", @"
1
2
3
");
        }

        public void Return4() {
            TestOutput(@"
x = while true do
  break 1 => 2, 3 => 4
end
puts x
", @"
{1 => 2, 3 => 4}
");
        }

        public void Return5() {
            TestOutput(@"
x = while true do
  break 'a', 'b', 1 => 2, 3 => 4
end
puts x
", @"
a
b
{1 => 2, 3 => 4}
");
        }

        public void Return6() {
            TestOutput(@"
x = while true do
  break 'a', 'b', *['A', 'B'], 1 => 2, 3 => 4
end
puts x
", @"
a
b
A
B
{1 => 2, 3 => 4}
");
        }

        public void Return7() {
            TestOutput(@"
def foo
  return 1,2,3, *[6,7], 4 => 5
end
puts foo
", @"
1
2
3
6
7
{4 => 5}
");
        }

        public void Return8() {
            TestOutput(@"
def foo
  return *$x = [1,2]
end
$y = foo

puts $x.object_id == $y.object_id
puts $x.inspect
", @"
true
[1, 2]
");
        }

        public void Scenario_RubyClosures1() {
            AssertOutput(delegate() {
                CompilerTest(@"
def foo
    y = 10
    3.times { |x| puts x + y }
end

foo
");
            }, @"
10
11
12");
        }
        
        public void ClassVariables1() {
            AssertOutput(delegate() {
                CompilerTest(@"
module M
  @@m = 3
  def moo
    puts @@m
    puts @@a rescue puts '!a'
  end
end

class A
  @@a = 1

  include M  

  class B
    @@b = 2
    def foo
      puts @@b
    end
  end  

  def foo
    puts @@a
  end
end

x = A.new
y = A::B.new
x.foo
x.moo
y.foo
");
            }, @"
1
3
!a
2
");
        }

        /// <summary>
        /// defined?(@@x) and Module#class_variable_defined? answer true for a class variable an ancestor has overtaken,
        /// as MRI's rb_cvar_defined does; reading it still raises.
        /// </summary>
        public void ClassVariables_DefinedOvertaken1() {
            TestOutput(@"
class OB; end
class OS < OB
  @@ov = :sub
  def d = defined?(@@ov)
  def r = @@ov
end
p OS.new.d, OS.class_variable_defined?(:@@ov)
OB.class_variable_set(:@@ov, :base)
p OS.new.d, OS.class_variable_defined?(:@@ov), OB.class_variable_defined?(:@@ov)
begin; OS.new.r; rescue RuntimeError => e; p e.message; end
begin; OS.class_variable_get(:@@ov); rescue RuntimeError => e; p e.message; end
p OS.class_variable_defined?(:@@none), defined?(OS)
", @"
""class variable""
true
""class variable""
true
true
""class variable @@ov of OS is overtaken by OB""
""class variable @@ov of OS is overtaken by OB""
false
""constant""
");
        }

        /// <summary>
        /// A method defined in a `refine' block reads and writes the class variables of the module around the `refine',
        /// as MRI's vm_get_cvar_base, which passes over the refinement's cref, does.
        /// </summary>
        public void ClassVariables_Refinement1() {
            TestOutput(@"
module RM
  @@r = :outer
  refine String do
    p @@r
    def cv_r = @@r
    def cv_d = defined?(@@r)
    def cv_w(v) = (@@r = v)
    def cv_missing = defined?(@@nowhere)
  end
end
using RM
p ""s"".cv_r, ""s"".cv_d, ""s"".cv_missing
""s"".cv_w(:written)
p RM.class_variable_get(:@@r), ""s"".cv_r
", @"
:outer
:outer
""class variable""
nil
:written
:written
");
        }

        public void Scenario_RubyThreads1() { 
            AssertOutput(delegate() {
                CompilerTest(@"
t = Thread.new 1,2,3 do |a,b,c| 
    puts a,b,c 
end
t.join
puts 4
");
            }, @"
1
2
3
4
");
        }

        public void Scenario_YieldCodeGen() {
            AssertOutput(delegate() {
                CompilerTest(@"
def foo
    puts 1, yield
end
foo { 2 }
");
            }, @"
1
2
");
        }

        public void Scenario_MainSingleton() { 
            AssertOutput(delegate() {
                CompilerTest(@"
require 'mscorlib'
include System::Collections
puts ArrayList
");
            }, @"System::Collections::ArrayList");
        }

        /// <summary>
        /// Colons go only with z, and E and O only with the conversions they modify: otherwise MRI's
        /// strftime makes the directive unknown at the colon (or the E or O), copies it through and
        /// reads the rest afresh, so "%:%Y" is "%:2020" and "%:%" ends in a lone %. That error names
        /// the whole format.
        /// </summary>
        public void Time_StrftimeColon1() {
            TestOutput(@"
t = Time.utc(2020, 1, 2, 3, 4, 5)
%w[%:%Y %::y %:: %::::z %:::z %E%Y %O%d %E: %-:%m %10:%Y].each { |f| p t.strftime(f) }
%w[%:% %::3% %E% x%].each { |f| begin; t.strftime(f); rescue ArgumentError => e; puts e.message; end }
", @"
""%:2020""
""%::y""
""%::""
""%::::z""
""+00""
""%E2020""
""%O02""
""%E:""
""%-:01""
""%10:2020""
invalid format: %:%
invalid format: %::3%
invalid format: %E%
invalid format: x%
");
        }

        /// <summary>
        /// A time with a fixed offset has no zone name, and MRI's %Z then writes nothing at all, not
        /// even the padding of a width (nor does a huge width raise ERANGE).
        /// </summary>
        public void Time_StrftimeNoZone1() {
            TestOutput(@"
t = Time.new(2012, 1, 1, 0, 0, 0, 3660)
%w[%10Z %-10Z %010Z %^5Z %Z| %2000000000Z].each { |f| p t.strftime(f) }
u = Time.utc(2020)
p u.strftime(""%6Z|""), u.localtime(""+01:00"").strftime(""%_5Z|"")
", @"
""""
""""
""""
""""
""|""
""""
""   UTC|""
""|""
");
        }

        /// <summary>
        /// MRI's date_zone_to_diff strips only "gmt" or "utc" before a zone's sign, so "UT-3" has no
        /// offset, though "ut" on its own is UTC.
        /// </summary>
        public void Date_ZoneToDiffUt1() {
            TestOutput(@"
require 'ruby4'
require 'date'
[""UT-3"", ""UT+0930"", ""UTC-3"", ""GMT+3"", ""+3"", ""ut"", ""Ut-03:00"", ""utc+9"", ""gmt-3.5""].each { |z| p [z, Date._strptime(z, ""%Z"")] }
p Date._parse(""2026-01-02 10:00 UT-3"")
p DateTime.strptime(""2026 UTC-3"", ""%Y %Z"").offset
", @"
[""UT-3"", {zone: ""UT-3"", offset: nil}]
[""UT+0930"", {zone: ""UT+0930"", offset: nil}]
[""UTC-3"", {zone: ""UTC-3"", offset: -10800}]
[""GMT+3"", {zone: ""GMT+3"", offset: 10800}]
[""+3"", {zone: ""+3"", offset: 10800}]
[""ut"", {zone: ""ut"", offset: 0}]
[""Ut-03:00"", {zone: ""Ut-03:00"", offset: nil}]
[""utc+9"", {zone: ""utc+9"", offset: 32400}]
[""gmt-3.5"", {zone: ""gmt-3.5"", offset: -12600}]
{zone: ""UT-3"", hour: 10, min: 0, year: 2026, mon: 1, mday: 2, offset: nil}
(-1/8)
");
        }

        /// <summary>
        /// Date._strptime and Date._parse refuse a string (or format) whose encoding is not ASCII-compatible
        /// with MRI's ArgumentError, before any regexp sees it.
        /// </summary>
        public void Date_StrptimeEncoding1() {
            TestOutput(@"
require 'ruby4'
require 'date'
u = ""2026"".encode(""UTF-16LE"")
p((Date._strptime(u, ""%Y"") rescue $!))
p((Date._strptime(""2026"", ""%Y"".encode(""UTF-16LE"")) rescue $!))
p((Date._parse(u) rescue $!))
p((Date.strptime(u, ""%Y"") rescue $!))
p((DateTime._strptime(u, ""%Y"") rescue $!))
", @"
#<ArgumentError: string should have ASCII compatible encoding>
#<ArgumentError: format should have ASCII compatible encoding>
#<ArgumentError: string should have ASCII compatible encoding>
#<ArgumentError: string should have ASCII compatible encoding>
#<ArgumentError: string should have ASCII compatible encoding>
");
        }

        /// <summary>
        /// Date._strptime's leftover is a plain String even when the string passed in is a subclass's,
        /// as MRI's is.
        /// </summary>
        public void Date_StrptimeSubclass1() {
            TestOutput(@"
require 'ruby4'
require 'date'
class S < String; end
h = Date._strptime(S.new(""2026 x""), ""%Y""); p [h, h[:leftover].class]
h = Date._strptime(S.new(""2026 \xC3\xA9""), ""%Y""); p [h[:leftover].bytes, h[:leftover].class]
", @"
[{year: 2026, leftover: "" x""}, String]
[[32, 195, 169], String]
");
        }

        /// <summary>
        /// date__parse takes the day name out before the time, so the time's zone cannot read a day name
        /// after the time as a zone, and :wday leads the hash.
        /// </summary>
        public void Date_ParseDayFirst1() {
            TestOutput(@"
require 'ruby4'
require 'date'
[""Sat Aug 28 02:55:50 2021"", ""10:00 sat"", ""Sat, 28 Aug 2021 02:55:50 GMT"", ""monday 3pm"", ""2021-08-28 sun""].each { |s| p Date._parse(s) }
", @"
{wday: 6, hour: 2, min: 55, sec: 50, year: 2021, mon: 8, mday: 28}
{wday: 6, hour: 10, min: 0}
{wday: 6, zone: ""GMT"", hour: 2, min: 55, sec: 50, year: 2021, mon: 8, mday: 28, offset: 0}
{wday: 1, hour: 15}
{wday: 0, year: 2021, mon: 8, mday: 28}
");
        }

        /// <summary>
        /// With TZ unset the zone is the machine's, daylight saving time included. Windows has no /etc/localtime,
        /// and the zone used to be TimeZoneInfo.Local's base offset alone, so Time.now, Time.local and File.mtime
        /// were an hour off all summer. Compared with .NET's own answer, so it holds in any machine zone. The zone's
        /// name, which on Windows is in the installation's language and need not be ASCII, survives Marshal.
        /// </summary>
        public void Time_MachineZone1() {
            TestOutput(@"
ENV.delete('TZ')
local = System::TimeZoneInfo.Local
# 2026-01-15 and 2026-07-15, 10:00 UTC
[1768471200, 1784109600].each do |s|
  t = Time.at(s)
  expected = local.GetUtcOffset(System::DateTimeOffset.FromUnixTimeSeconds(s)).TotalSeconds.to_i
  dst = local.IsDaylightSavingTime(System::DateTimeOffset.FromUnixTimeSeconds(s))
  w = Time.local(t.year, t.month, t.day, t.hour, t.min, t.sec)
  p [t.utc_offset == expected, t.isdst == dst, w.to_i == s, w.utc_offset == expected]
end
p Time.now.utc_offset == local.GetUtcOffset(System::DateTimeOffset.UtcNow).TotalSeconds.to_i

t = Time.at(1784109600)
p Marshal.load(Marshal.dump(t)).zone == t.zone
", @"
[true, true, true, true]
[true, true, true, true]
true
true
");
        }

        /// <summary>
        /// An Olson TZ name resolves on Windows too, where there is no zoneinfo file to read it from.
        /// </summary>
        public void Time_OlsonZone1() {
            TestOutput(@"
saved = ENV['TZ']
begin
  ENV['TZ'] = 'Europe/Zurich'
  w = Time.at(1768471200)  # 2026-01-15 10:00 UTC
  s = Time.at(1784109600)  # 2026-07-15 10:00 UTC
  p [w.hour, w.utc_offset, w.isdst], [s.hour, s.utc_offset, s.isdst]
  p Time.local(2026, 7, 15, 12).to_i, Time.local(2026, 1, 15, 11).to_i
ensure
  ENV['TZ'] = saved
end
", @"
[11, 3600, false]
[12, 7200, true]
1784109600
1768471200
");
        }

        /// <summary>
        /// Process.spawn redirected to File::NULL, and Process.kill. On Windows File::NULL was "/dev/null",
        /// so the redirect failed with an ENOENT that named the program; Process.kill P/Invoked libc's
        /// kill() and raised DllNotFoundException. The child reads a pipe nobody writes to, so it runs
        /// until it is killed. File::NULL and Process.spawn are the prelude's (ruby4.rb), which needs prism.
        /// </summary>
        public void Process_SpawnKill1() {
            TestOutput(@"
require 'ruby4'
windows = File::ALT_SEPARATOR == '\\'
p File::NULL == (windows ? 'NUL' : '/dev/null'), IO::NULL == File::NULL

command = windows ? ['cmd.exe', '/c', 'more'] : ['cat']
r, w = IO.pipe
pid = Process.spawn(*(command + [{:in => r, :out => File::NULL, :err => File::NULL}]))
r.close
p Process.kill(0, pid), Process.kill(:KILL, pid)
p Process.wait(pid) == pid
w.close
begin
  Process.kill(0, pid)
rescue Errno::ESRCH
  p :gone
end

# a redirection that cannot be opened is what the error names (Windows; posix_spawn cannot tell)
begin
  Process.spawn(*(command + [{:out => 'no/such/dir/out.txt'}]))
rescue Errno::ENOENT => e
  p(!windows || e.message.include?('no/such/dir/out.txt'))
end

# a signal the process sends itself from another thread runs its handler on the main thread
# (Windows, where there is no kill(2) to deliver it; elsewhere the kernel does)
if windows
  got = nil
  old = trap(:TERM) { got = :handled }
  Thread.new { Process.kill(:TERM, Process.pid) }.join
  20.times { break if got; sleep 0.05 }
  trap(:TERM, old)
  p got
else
  p :handled
end
", @"
true
true
1
1
true
:gone
true
:handled
");
        }

        /// <summary>
        /// A process that sends itself SIGINT with no handler gets Interrupt - a SignalException that
        /// `rescue Interrupt` catches, with an empty message and #signo 2 - as in MRI; other signals
        /// stay plain SignalExceptions. It was SignalException ("SIGINT") for every one. PIPE, SYS and
        /// VTALRM, which MRI swallows, raised SignalException too, and a signal trapped back to
        /// "DEFAULT" was swallowed. Expected output is CRuby 4.0's.
        /// </summary>
        public void Process_KillSelfInterrupt1() {
            TestOutput(@"
require 'ruby4'
begin
  Process.kill(:INT, Process.pid)
  sleep 1
rescue Interrupt => e
  p e, e.message, e.signo, e.signm, e.is_a?(SignalException)
end
begin
  Process.kill('SIGINT', Process.pid)
  sleep 1
rescue Interrupt => e
  p e.message
end
begin
  Process.kill(:TERM, Process.pid)
  sleep 1
rescue Interrupt
  p :wrong
rescue SignalException => e
  p e, e.message, e.signo
end

# a handler trapped back to DEFAULT is MRI's default again
old = trap(:TERM) { p :wrong }
trap(:TERM, old)
begin
  Process.kill(:TERM, Process.pid)
  sleep 1
rescue SignalException => e
  p old, e
end

# PIPE, SYS and VTALRM are swallowed unless trapped (none of them exist on Windows)
%w[PIPE SYS VTALRM].each do |name|
  p(Signal.list.key?(name) ? Process.kill(name, Process.pid) : 1)
end
sleep 0.1
p :alive
", @"
Interrupt
""""
2
""""
true
""""
#<SignalException: SIGTERM>
""SIGTERM""
15
""DEFAULT""
#<SignalException: SIGTERM>
1
1
1
:alive
");
        }

        /// <summary>
        /// Signal.list on Windows is MRI's there: EXIT, INT, ILL, ABRT (22), FPE, KILL, SEGV and TERM. It
        /// listed every Linux signal, so code that checks Signal.list.key?(""HUP"") before trapping HUP
        /// went ahead; the other names are now "unsupported signal" and other numbers EINVAL, as in
        /// MRI. Expected output is CRuby 4.0's, the same on Linux and Windows.
        /// </summary>
        public void Signal_WindowsList1() {
            TestOutput(@"
require 'ruby4'
windows = File::ALT_SEPARATOR == '\\'
list = Signal.list
p list[""EXIT""], list[""INT""], list[""TERM""], list[""KILL""]
p list.keys.sort == (windows ? %w[ABRT EXIT FPE ILL INT KILL SEGV TERM] : list.keys.sort)
p list[""ABRT""] == (windows ? 22 : 6), list.key?(""HUP"") == !windows
p Signal.signame(15), Signal.signame(1) == (windows ? nil : ""HUP"")

# what Windows does not list is refused the way MRI refuses it
if windows
  [proc { trap(:HUP) {} }, proc { trap(""SIGUSR1"", ""DEFAULT"") }, proc { Process.kill(:QUIT, Process.pid) },
   proc { SignalException.new(:PIPE) }].each do |f|
    begin
      f.call
    rescue ArgumentError => e
      p e.message
    end
  end
  begin
    Process.kill(1, Process.pid)
  rescue Errno::EINVAL
    p :einval
  end
  p trap(:ABRT, ""DEFAULT"")
else
  p ""unsupported signal 'SIGHUP'"", ""unsupported signal 'SIGUSR1'"", ""unsupported signal 'SIGQUIT'"",
    ""unsupported signal 'SIGPIPE'"", :einval, nil
end
", @"
0
2
15
9
true
true
true
""TERM""
true
""unsupported signal 'SIGHUP'""
""unsupported signal 'SIGUSR1'""
""unsupported signal 'SIGQUIT'""
""unsupported signal 'SIGPIPE'""
:einval
nil
");
        }

        /// <summary>
        /// Three corners of #trap and SignalException where IronRuby differed from MRI 4.0 on every
        /// platform: trapping KILL raised ArgumentError ("Signal already used by VM or OS") where MRI
        /// passes on the kernel's EINVAL; the first trap(:EXIT) reported "SYSTEM_DEFAULT" and later ones
        /// "DEFAULT" or "IGNORE", where MRI reports nil unless the old handler was callable; and
        /// SignalException.new(16) was "invalid signal number" because Signal.list has no 16, where MRI
        /// takes any number below NSIG. Expected output is CRuby 4.0's, the same on Linux and Windows.
        /// </summary>
        public void Signal_TrapEdges1() {
            TestOutput(@"
require 'ruby4'
# the kernel's refusal to trap KILL is Errno::EINVAL in MRI 4.0
[:KILL, 9].each do |signal|
  begin
    trap(signal) { }
  rescue Errno::EINVAL => e
    p e.message
  end
end

# EXIT reports the handler it replaces only when it is one it could call
p trap(:EXIT) { }
p trap(:EXIT, ""DEFAULT"").class
p trap(:EXIT, ""IGNORE"")
p trap(0, nil)

# a number below NSIG makes a SignalException whether or not Signal.list names it
e = SignalException.new(16)
p e.message, e.signo
p SignalException.new(15).message
begin
  SignalException.new(66)
rescue ArgumentError => e
  p e.message
end
", @"
""Invalid argument - SIGKILL""
""Invalid argument - SIGKILL""
nil
Proc
nil
nil
""SIG16""
16
""SIGTERM""
""invalid signal number (66)""
");
        }

        /// <summary>
        /// #trap takes a number Signal.list does not name, as MRI does, when the C library takes it:
        /// on Linux 1-64 but 32 and 33, on Windows SIGABRT_COMPAT (6) and SIGBREAK (21). It was
        /// "invalid signal number" for all of them. The C library's refusal is EINVAL. And after
        /// trap(sig, ""DEFAULT"") the next #trap reports what MRI starts with - ""SYSTEM_DEFAULT"" for
        /// most signals - not ""DEFAULT"", and on Windows ABRT and SIGABRT_COMPAT report the C runtime
        /// handler they share. Expected output is CRuby 4.0's, the same on Linux and Windows.
        /// </summary>
        public void Signal_TrapUnlisted1() {
            TestOutput(@"
require 'ruby4'
windows = File::ALT_SEPARATOR == '\\'

# a number Signal.list does not name is trapped if the C library takes it (SIGBREAK; a real-time signal)
unlisted = windows ? 21 : 40
p Signal.signame(unlisted)
p trap(unlisted) { }
p trap(unlisted, ""DEFAULT"").class
p trap(unlisted, ""SYSTEM_DEFAULT"")

# one it refuses is EINVAL (glibc keeps 32 for itself), and past NSIG is no signal at all
begin
  trap(windows ? 7 : 32) { }
rescue Errno::EINVAL => e
  p e.message.sub(/\d+\z/, ""N"")
end
begin
  trap(windows ? 23 : 65) { }
rescue ArgumentError => e
  p e.message.sub(/\d+/, ""N"")
end

# ""DEFAULT"" reports back what MRI starts with
trap(:TERM, ""DEFAULT"")
p trap(:TERM, ""DEFAULT"")
trap(:ABRT, ""DEFAULT"")
p trap(:ABRT, ""DEFAULT"")
p(windows ? nil : (trap(:PIPE, ""DEFAULT""); trap(:PIPE, ""DEFAULT"")))
p(windows ? ""SYSTEM_DEFAULT"" : (trap(:CONT, ""DEFAULT""); trap(:CONT, ""DEFAULT"")))

# on Windows ABRT (22) and SIGABRT_COMPAT (6) share the C runtime's handler, each with its own Ruby command
if windows
  trap(6, ""SYSTEM_DEFAULT"")
  trap(22, ""SYSTEM_DEFAULT"")
  h = proc { }
  p trap(6, h), trap(22, ""DEFAULT""), trap(6, ""IGNORE"").equal?(h)
  p trap(22, ""DEFAULT""), trap(6, ""DEFAULT""), trap(22, h), trap(6, ""SYSTEM_DEFAULT""), trap(22, ""DEFAULT"").equal?(h)
else
  p ""SYSTEM_DEFAULT"", ""DEFAULT"", true
  p ""IGNORE"", ""SYSTEM_DEFAULT"", ""SYSTEM_DEFAULT"", ""DEFAULT"", true
end

# and the handler for an unlisted number runs
if windows
  p [40]
else
  got = []
  trap(40) { |n| got << n }
  Process.kill(40, Process.pid)
  20.times { break unless got.empty?; sleep 0.05 }
  trap(40, ""SYSTEM_DEFAULT"")
  p got
end
", @"
nil
""SYSTEM_DEFAULT""
Proc
""SYSTEM_DEFAULT""
""Invalid argument - SIGN""
""invalid signal number (N)""
""DEFAULT""
""SYSTEM_DEFAULT""
nil
""SYSTEM_DEFAULT""
""SYSTEM_DEFAULT""
""DEFAULT""
true
""IGNORE""
""SYSTEM_DEFAULT""
""SYSTEM_DEFAULT""
""DEFAULT""
true
[40]
");
        }

        /// <summary>
        /// A trap of TERM, ABRT (22) or SIGABRT_COMPAT (6) runs when native code in the process calls the C
        /// runtime's raise(), as in MRI, whose trap calls signal(); IronRuby only recorded the handler on
        /// Windows, and the C runtime's default ended the process. The handler is put back after each
        /// delivery, runs on the main thread when another thread raised the signal, and ABRT and
        /// SIGABRT_COMPAT keep one C runtime handler with a Ruby command each. Expected output is CRuby
        /// 4.0.5's on Windows; elsewhere the test only prints it.
        /// </summary>
        public void Signal_NativeRaise1() {
            TestOutput(@"
require 'ruby4'
require 'fiddle'
if File::ALT_SEPARATOR == '\\'
  crt = Fiddle::Handle.new('ucrtbase')
  sig = Fiddle::Function.new(crt['raise'], [Fiddle::TYPE_INT], Fiddle::TYPE_INT)
  got = []
  wait = proc { |n| 100.times { break if got.size >= n; sleep 0.02 } }

  # the handler runs, and is back in place for the next raise
  trap(:TERM) { |s| got << [:term, s] }
  r = [sig.call(15), sig.call(15)]
  wait[2]
  p r, got
  got.clear

  # raised on another thread, run on the main one
  Thread.new { sig.call(15) }.join
  wait[1]
  p got, got.size == 1
  got.clear

  trap(:TERM, 'IGNORE')
  p sig.call(15)
  trap(:TERM, 'SYSTEM_DEFAULT')

  # ABRT (22) and SIGABRT_COMPAT (6) are one handler in the C runtime, each with its own Ruby command
  trap(:ABRT) { |s| got << [:abrt, s] }
  r = [sig.call(22), sig.call(6)]
  wait[1]
  sleep 0.1
  p r, got
  got.clear
  trap(6) { |s| got << [:compat, s] }
  r = [sig.call(6), sig.call(22)]
  wait[2]
  p r, got
  got.clear
  trap(6, 'IGNORE')
  p sig.call(22), sig.call(6)
  sleep 0.1
  p got
  trap(6, 'SYSTEM_DEFAULT')
  trap(22, 'SYSTEM_DEFAULT')
else
  p [0, 0], [[:term, 15], [:term, 15]]
  p [[:term, 15]], true
  p 0
  p [0, 0], [[:abrt, 22]]
  p [0, 0], [[:compat, 6], [:abrt, 22]]
  p 0, 0
  p []
end
", @"
[0, 0]
[[:term, 15], [:term, 15]]
[[:term, 15]]
true
0
[0, 0]
[[:abrt, 22]]
[0, 0]
[[:compat, 6], [:abrt, 22]]
0
0
[]
");
        }

        /// <summary>
        /// A drive-relative name's dirname is "C:." on Windows, as in MRI - which is how CRuby's own
        /// pathname_builtin.rb recognises drive letters, so Pathname#absolute? depends on it.
        /// </summary>
        public void File_DriveLetters1() {
            TestOutput(@"
require 'ruby4'
require 'pathname'
windows = File::ALT_SEPARATOR == '\\'
p File.dirname('A:') == (windows ? 'A:.' : '.')
p File.dirname('C:x') == (windows ? 'C:.' : '.'), File.basename('C:x') == (windows ? 'x' : 'C:x')
p Pathname.new('C:/x/y').absolute? == windows, Pathname.new('/x').absolute?
", @"
true
true
true
true
true
");
        }

        /// <summary>
        /// Fiddle::Handle finds a Win32 function by the name without its A/W suffix, as CRuby's
        /// fiddle does (it tries "A" next): kernel32 exports FillConsoleOutputCharacterA and ...W
        /// but no FillConsoleOutputCharacter, and reline asks for that one - irb died at startup
        /// on Windows without it. Elsewhere there is no suffix to try; the answers are the same.
        /// </summary>
        public void Fiddle_AnsiSuffix1() {
            TestOutput(@"
require 'fiddle'
if File::ALT_SEPARATOR == '\\'
  k = Fiddle::Handle.new('kernel32')
  p k['GetModuleHandle'] == k['GetModuleHandleA'], !k.sym_defined?('FillConsoleOutputCharacter').nil?
  begin
    k['NoSuchFunction']
  rescue Fiddle::DLError => e
    p e.message
  end
else
  p true, true
  p 'unknown symbol ""NoSuchFunction""'
end
", @"
true
true
""unknown symbol \""NoSuchFunction\""""
");
        }

        /// <summary>
        /// [str].pack("p") is a real address, as in CRuby: C reads the String there, and what C
        /// writes there through Fiddle lands in the String. It used to be an index into the
        /// packed string's list of Strings, and C reading it crashed the process.
        /// </summary>
        public void PackPointer_RealAddress1() {
            TestOutput(@"
require 'fiddle'
lib = case RUBY_PLATFORM
      when /mswin|mingw/ then 'msvcrt.dll'
      when /darwin/ then '/usr/lib/libSystem.B.dylib'
      else 'libc.so.6'
      end
libc = Fiddle.dlopen(lib)
strlen = Fiddle::Function.new(libc['strlen'], [Fiddle::TYPE_VOIDP], Fiddle::TYPE_SIZE_T)
memset = Fiddle::Function.new(libc['memset'], [Fiddle::TYPE_VOIDP, Fiddle::TYPE_INT, Fiddle::TYPE_SIZE_T], Fiddle::TYPE_VOIDP)

# C only gets an address that can be one: what pack wrote before was an index, and C reading
# or writing there kills the process, which no test can report.
s = 'hello'.dup
addr = [s].pack('p').unpack1('J')
buf = ""\0"" * 6
buf_addr = [buf].pack('p').unpack1('J')
if addr > 0x10000 && buf_addr > 0x10000
  p Fiddle::Pointer.new(addr).to_s, strlen.call(addr)
  memset.call(buf_addr, 0x41, 3)
  p buf
else
  p [:not_an_address, addr, buf_addr]
end
p [s].pack('p').unpack1('p'), [nil].pack('p').unpack1('J')
begin
  [addr].pack('J').unpack1('p')
rescue ArgumentError => e
  p e.message
end
", @"
""hello""
5
""AAA\u0000\u0000\u0000""
""hello""
0
""no associated pointer""
");
        }

        /// <summary>
        /// reline's own Win32API, unmodified, hands the console API its buffers as
        /// [str].pack(""p"").unpack(""q*"") and reads what the call wrote from str - which is
        /// what irb does at startup in a Windows console, and what crashed there.
        /// </summary>
        public void PackPointer_RelineWin32Api1() {
            TestOutput(@"
if File::ALT_SEPARATOR == '\\'
  require 'ruby4'
  require 'reline'
  api = Reline::Windows::Win32API.new('kernel32', 'GetModuleFileNameA', ['L', 'P', 'L'], 'L')
  path = ""\0"" * 260
  if [path].pack('p').unpack1('J') > 0x10000
    n = api.call(0, path, 260)
    p n > 0, path[0, n].downcase.end_with?('.exe')
  else
    p :not_an_address
  end
else
  p true, true
end
", @"
true
true
");
        }

        /// <summary>
        /// A relative Dir.chdir is resolved once, from the directory in force - Dir.pwd keeping
        /// 8.3 short names once made it twice, so ".." went up two levels.
        /// </summary>
        public void Dir_ChdirRelative1() {
            TestOutput(@"
require 'tmpdir'
require 'fileutils'
root = File.join(Dir.tmpdir, ""ir-chdir-#{Process.pid}"")
FileUtils.mkdir_p(File.join(root, 'a', 'a', 'a'))
# a chdir without a block inside a chdir block warns, as in CRuby
$VERBOSE = nil
Dir.chdir(File.join(root, 'a', 'a')) do
  Dir.chdir('..')
  p File.basename(File.dirname(Dir.pwd)) == File.basename(root)
  Dir.chdir('a')
  p File.basename(File.dirname(File.dirname(Dir.pwd))) == File.basename(root)
end
FileUtils.rm_rf(root)
", @"
true
true
");
        }

        /// <summary>
        /// Without HOME, "~" and Dir.home both come from USERPROFILE before HOMEDRIVE + HOMEPATH,
        /// as in CRuby on Windows.
        /// </summary>
        public void File_ExpandTildeOrder1() {
            TestOutput(@"
require 'ruby4'
saved = %w[HOME USERPROFILE HOMEDRIVE HOMEPATH].to_h { |k| [k, ENV[k]] }
begin
  ENV.delete('HOME')
  ENV['USERPROFILE'] = 'Y:\\profile'
  ENV['HOMEDRIVE'], ENV['HOMEPATH'] = 'X:', '\\homepath'
  windows = File::ALT_SEPARATOR == '\\'
  p File.expand_path('~') == (windows ? 'Y:/profile' : File.expand_path('~'))
  p Dir.home == File.expand_path('~') || !windows
ensure
  saved.each { |k, v| ENV[k] = v }
end
", @"
true
true
");
        }

        /// <summary>
        /// IO#winsize off a terminal raises what MRI raises: ENOTTY from ioctl on Linux and macOS,
        /// EBADF from the console API on Windows, where IronRuby used to have no winsize at all -
        /// irb asks $stdout for it before showing each result, and died after the first one.
        /// A console's own size needs a console, which a test run does not have.
        /// </summary>
        public void IoConsole_WinsizeOffTerminal1() {
            TestOutput(@"
require 'ruby4'
require 'io/console'
require 'tmpdir'
windows = File::ALT_SEPARATOR == '\\'
path = File.join(Dir.tmpdir, ""ir-winsize-#{Process.pid}.txt"")
File.open(path, 'w') do |f|
  begin
    f.winsize
  rescue SystemCallError => e
    p e.class == (windows ? Errno::EBADF : Errno::ENOTTY)
  end
end
File.delete(path)
", @"
true
");
        }

        /// <summary>
        /// require 'ripper' gives Ripper::Filter, as MRI's ripper.rb does: rdoc's Ruby parser
        /// subclasses it, and `gem install` generating documentation died on the NameError.
        /// </summary>
        public void Ripper_Filter1() {
            TestOutput(@"
require 'ruby4'
require 'ripper'
class Words < Ripper::Filter
  def on_default(event, tok, data)
    data << [lineno, column, event, tok]
  end
end
Words.new(""x = 1 # one\n"").parse([]).each { |t| p t }
", @"
[1, 0, :on_ident, ""x""]
[1, 1, :on_sp, "" ""]
[1, 2, :on_op, ""=""]
[1, 3, :on_sp, "" ""]
[1, 4, :on_int, ""1""]
[1, 5, :on_sp, "" ""]
[1, 6, :on_comment, ""# one\n""]
");
        }

        /// <summary>
        /// require 'etc.so' - a C extension by its library name, as tmpdir.rb asks for it - loads
        /// IronRuby's etc, as JRuby loads its own for one. It used to be a LoadError, rescued in
        /// tmpdir.rb after RubyGems had searched every gem for the file (a quarter of a second of
        /// irb's startup), and Dir.tmpdir's system path fell back to /tmp, also on Windows.
        /// Etc.systmpdir is spelled as MRI spells it: forward slashes.
        /// </summary>
        public void Require_ExtensionByLibraryName1() {
            TestOutput(@"
p require('etc.so'), defined?(Etc.systmpdir), require('etc')
if File::ALT_SEPARATOR == '\\'
  base = [ENV['LOCALAPPDATA'], ENV['SystemRoot'], ENV['windir']].find { |d| d && !d.empty? } || 'C:/Windows'
  p Etc.systmpdir == base.tr('\\', '/') + '/temp'
else
  p Etc.systmpdir == '/tmp'
end
", @"
true
""method""
false
true
");
        }

        /// <summary>
        /// What RubyGems and Bundler need from the file system on Windows, where each of these
        /// used to P/Invoke libc or raise: File#flock (RubyGems locks every binstub it writes),
        /// IO#readpartial after IO#eof? has filled the buffer (Bundler checksums every .gem that
        /// way), and Process's resource limits, which MRI does not define on Windows at all -
        /// net-http-persistent calls getrlimit whenever RLIMIT_NOFILE is defined.
        /// </summary>
        public void File_FlockReadpartialRlimit1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
windows = File::ALT_SEPARATOR == '\\'
path = File.join(Dir.tmpdir, ""ir-flock-#{Process.pid}.lock"")

a = File.open(path, 'w')
b = File.open(path, 'r')
p a.flock(File::LOCK_EX), b.flock(File::LOCK_SH | File::LOCK_NB)
p a.flock(File::LOCK_UN), b.flock(File::LOCK_SH | File::LOCK_NB), b.flock(File::LOCK_UN)
a.close
b.close

File.binwrite(path, 'x' * 100_000)
total = 0
File.open(path, 'rb') { |io| total += io.readpartial(16384).bytesize until io.eof? }
p total
File.delete(path)

p Process.const_defined?(:RLIMIT_NOFILE) == !windows, Process.respond_to?(:getrlimit) == !windows
", @"
0
false
0
0
0
100000
true
true
");
        }

        /// <summary>
        /// File::Constants and Fcntl hold the platform's own open(2)/fcntl(2) numbers, and the flags
        /// a platform lacks are undefined (File::DIRECT and friends were missing on Linux; macOS got
        /// Linux's numbers). File::NULL lives in File::Constants, where IO and File both see it.
        /// File.lchmod works where libc has it: on Linux it changes a file and raises ENOTSUP for a
        /// link (it raised NotImplementedError although File.respond_to?(:lchmod) said true).
        /// </summary>
        public void File_PlatformConstants1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
require 'fcntl'
linux = RUBY_PLATFORM =~ /\A(x86_64|i[3-6]86|s390x|riscv64|loongarch64)-linux/
expected = {
  APPEND: 1024, CREAT: 64, DIRECT: 16384, DSYNC: 4096, EXCL: 128, NOATIME: 262144, NOCTTY: 256,
  NOFOLLOW: 131072, NONBLOCK: 2048, RSYNC: 1052672, SYNC: 1052672, TMPFILE: 4259840, TRUNC: 512,
}
p !linux || expected.all? { |k, v| File::Constants.const_get(k) == v }
p !linux || [Fcntl::F_GETPIPE_SZ, Fcntl::F_SETPIPE_SZ, Fcntl::F_GETLK, Fcntl::F_RDLCK, Fcntl::F_WRLCK] == [1032, 1031, 5, 0, 1]
p File::Constants::NULL == (File::ALT_SEPARATOR ? 'NUL' : '/dev/null'), IO::NULL.equal?(File::NULL), IO.const_defined?(:NULL, false), File::NULL.frozen?
if linux
  Dir.mktmpdir do |d|
    f = File.join(d, 'f')
    File.write(f, '')
    File.chmod(0644, f)
    File.symlink(f, l = File.join(d, 'l'))
    p File.respond_to?(:lchmod), File.lchmod(0600, f), File.stat(f).mode & 0777 == 0600
    begin
      File.lchmod(0600, l)
    rescue NotImplementedError, SystemCallError => e
      p e.class
    end
  end
else
  puts 'true', '1', 'true', 'Errno::ENOTSUP'
end
", @"
true
true
true
true
false
true
true
1
true
Errno::ENOTSUP
");
        }

        /// <summary>
        /// A raw control character (U+0000-U+001F) inside a JSON string is a ParserError, as in the json gem;
        /// JSON.parse took a document with a literal line break in a value as it was. The gem's
        /// allow_control_characters option (2.18.0) lets them through.
        /// </summary>
        public void Json_ControlCharacters1() {
            TestOutput(@"
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

[10, 9, 1, 0, 31].each do |code|
  src = '{""k"": ""a' + code.chr + 'b""}'
  begin
    JSON.parse(src)
    p [code, :accepted]
  rescue JSON::ParserError => e
    p [code, e.message.start_with?('invalid ASCII control character in string')]
  end
end
p JSON.parse('[""a' + 10.chr + 'b""]', :allow_control_characters => true)
# an escaped one, and DEL, are fine
p JSON.parse('[""a\nb"", ""' + 127.chr + '""]') == ['a' + 10.chr + 'b', 127.chr]
", @"
[10, true]
[9, true]
[1, true]
[0, true]
[31, true]
[""a\nb""]
true
");
        }

        /// <summary>
        /// JSON.parse read a BINARY String's bytes as Latin-1, so the UTF-8 body Net::HTTP hands over
        /// for an API response came out double-encoded. The json gem reads BINARY as UTF-8.
        /// </summary>
        public void Json_ParseBinaryAsUtf8_1() {
            TestOutput(@"
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

# '[""Z\u00fc""]' as a socket hands it over: UTF-8 bytes in a BINARY String
doc = [91, 34, 90, 195, 188, 34, 93].pack('C*')
s = JSON.parse(doc)[0]
p s.encoding == Encoding::UTF_8, s.unpack('C*'), s.length
# the argument is left as it was
p doc.encoding == Encoding::BINARY, doc.unpack('C*').length
# a key, and JSON.load
p JSON.parse([123, 34, 195, 188, 34, 58, 49, 125].pack('C*')).keys[0].unpack('C*')
p JSON.load(doc)[0].unpack('C*')
# bytes that are not UTF-8 come through as they are
p JSON.parse([91, 34, 97, 255, 98, 34, 93].pack('C*'))[0].unpack('C*')
", @"
true
[90, 195, 188]
2
true
7
[195, 188]
[90, 195, 188]
[97, 255, 98]
");
        }

        /// <summary>
        /// What JSON.parse rejects and how it says so are the json gem's (2.18.3, the one CRuby 4.0
        /// ships): the message, the line and the column of each ParserError, counted the gem's way.
        /// The parser had messages of its own ("unexpected token at 'x'"), no line or column, read
        /// "01", "1.", ".5" and "+1" as numbers and half a surrogate pair as a character, and parsed
        /// a US-ASCII source with a byte that is not ASCII where String#encode raises.
        /// </summary>
        public void Json_ParserErrors1() {
            TestOutput(@"
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

def err(doc, opts = nil)
  p JSON.parse(doc, opts)
rescue JSON::ParserError => e
  p [e.class, e.message, e.line, e.column]
end

# what is expected, what was found, and where
['', '[', '[1', '[1,]', '[1 2]', '{', '{""a"" 1}', '{""a"":1', '{""a"":1,}', '{""a"":1 ""b"":2}', '{a:1}',
 'nul', 'null x', '[tru]', 'NaN', '-Infinity', ""'a'"", '[1]]'].each { |doc| err(doc) }

# numbers are JSON's: no leading zero or plus sign, a digit on each side of the point and in the exponent
['01', '-01', '1.', '.5', '+1', '-', '1e', '1e+', '[1.e5]', '0x10', '-0', '0.5e1', '1E-2'].each { |doc| err(doc) }

# strings
['""abc', '""a\qb""', '""\u12""', '""abc\uzzzz""', '""\uD800""', '""\uD800\u0041""', '""\uD800x""', '""\uDC00""', '""\uD83D\uDE00""', '""a\u00e9\n\/""'].each do |doc|
  r = begin; JSON.parse(doc); rescue JSON::ParserError => e; e; end
  p r.is_a?(String) ? r.unpack('C*') : [r.message, r.line, r.column]
end
err('[""a' + 9.chr + 'b""]')
err('[""a\\' + 9.chr + 'b""]', :allow_control_characters => true)

# the line is counted from 1 but not past the first newline; the column is in bytes
err(""[\n  1,\n  x\n]"")
err(""[1,\n\n   @]"")
err(""[1,\n"")
# a multibyte character at the end of what is quoted is dropped: '[' + u-umlaut, '[x' + u-umlaut
err([91, 195, 188].pack('C*'))
err([91, 120, 195, 188].pack('C*'))
err('[' + 'x' * 40)

# comments are whitespace
err(""/* a */ [1, // b\n 2] // c"")
err('[1, /* c')
err('[1] /')

# a NUL ends the document
err('[1' + 0.chr + ']')

# options
err('[NaN, -Infinity]', :allow_nan => true)
err('[1,]', :allow_trailing_comma => true)
err('{""a"":1,}', :allow_trailing_comma => true)
err('[[[1]]]', :max_nesting => 2)
p JSON::ParserError.new('x').line

# a source that is neither UTF-8 nor BINARY is converted, and must be valid
p JSON.parse('[""a"", 1]'.encode('UTF-16LE'))
p JSON.parse([91, 34, 252, 34, 93].pack('C*').force_encoding('ISO-8859-1'))[0].unpack('C*')
begin
  JSON.parse([91, 34, 255, 34, 93].pack('C*').force_encoding('US-ASCII'))
rescue EncodingError => e
  p e.class, e.message
end
", @"
[JSON::ParserError, ""unexpected end of input at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected end of input at line 1 column 2"", 1, 2]
[JSON::ParserError, ""expected ',' or ']' after array value at line 1 column 3"", 1, 3]
[JSON::ParserError, ""unexpected character: ']' at line 1 column 4"", 1, 4]
[JSON::ParserError, ""expected ',' or ']' after array value at line 1 column 4"", 1, 4]
[JSON::ParserError, ""expected object key, got EOF at line 1 column 2"", 1, 2]
[JSON::ParserError, ""expected ':' after object key at line 1 column 6"", 1, 6]
[JSON::ParserError, ""expected ',' or '}' after object value, got: EOF at line 1 column 7"", 1, 7]
[JSON::ParserError, ""expected object key, got: '}' at line 1 column 8"", 1, 8]
[JSON::ParserError, ""expected ',' or '}' after object value, got: '\""b\"":2}' at line 1 column 8"", 1, 8]
[JSON::ParserError, ""expected object key, got 'a:1}' at line 1 column 2"", 1, 2]
[JSON::ParserError, ""unexpected token 'nul' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected token at end of stream 'x' at line 1 column 6"", 1, 6]
[JSON::ParserError, ""unexpected token 'tru]' at line 1 column 2"", 1, 2]
[JSON::ParserError, ""unexpected token 'NaN' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected token '-Infinity' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected character: ''a'' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected token at end of stream ']' at line 1 column 4"", 1, 4]
[JSON::ParserError, ""invalid number: '01' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""invalid number: '-01' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""invalid number: '1.' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected character: '.5' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected character: '+1' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""invalid number: '-' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""invalid number: '1e' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""invalid number: '1e+' at line 1 column 1"", 1, 1]
[JSON::ParserError, ""invalid number: '1.e5]' at line 1 column 2"", 1, 2]
[JSON::ParserError, ""unexpected token at end of stream 'x10' at line 1 column 2"", 1, 2]
0
5.0
0.01
[""unexpected end of input, expected closing \"" at line 1 column 5"", 1, 5]
[""invalid escape character in string: '\\qb\""' at line 1 column 3"", 1, 3]
[""incomplete unicode character escape sequence at '\\u12\""' at line 1 column 2"", 1, 2]
[""incomplete unicode character escape sequence at '\\uzzzz\""' at line 1 column 5"", 1, 5]
[""incomplete surrogate pair at '\\uD800\""' at line 1 column 2"", 1, 2]
[""invalid surrogate pair at '\\uD800\\u0041\""' at line 1 column 2"", 1, 2]
[""incomplete surrogate pair at '\\uD800x\""' at line 1 column 2"", 1, 2]
[237, 176, 128]
[240, 159, 152, 128]
[97, 195, 169, 10, 47]
[JSON::ParserError, ""invalid ASCII control character in string: \tb\""] at line 1 column 4"", 1, 4]
[JSON::ParserError, ""invalid escape character in string: '\\' at line 1 column 4"", 1, 4]
[JSON::ParserError, ""unexpected character: 'x' at line 2 column 3"", 2, 3]
[JSON::ParserError, ""unexpected character: '@]' at line 2 column 4"", 2, 4]
[JSON::ParserError, ""unexpected end of input at line 1 column 1"", 1, 1]
[JSON::ParserError, ""unexpected character: '' at line 1 column 2"", 1, 2]
[JSON::ParserError, ""unexpected character: 'x' at line 1 column 2"", 1, 2]
[JSON::ParserError, ""unexpected character: 'xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx' at line 1 column 2"", 1, 2]
[1, 2]
[JSON::ParserError, ""unterminated comment, expected closing '*/' at line 1 column 5"", 1, 5]
[JSON::ParserError, ""unexpected token '/' at line 1 column 5"", 1, 5]
[JSON::ParserError, ""expected ',' or ']' after array value at line 1 column 3"", 1, 3]
[NaN, -Infinity]
[1]
{""a"" => 1}
[JSON::NestingError, ""nesting of 3 is too deep"", nil, nil]
nil
[""a"", 1]
[195, 188]
Encoding::InvalidByteSequenceError
""\""\\xFF\"" on US-ASCII""
");
        }

        /// <summary>
        /// JSON.parse converts a source that is neither UTF-8 nor BINARY with String#encode and makes
        /// what that answers a String with to_str, as the json gem's StringValue does. It cast the answer to
        /// a String in C#, so an encode answering an object with to_str was an InvalidCastException.
        /// The gem converts twice, so a String that encode answers in another encoding is converted again.
        /// </summary>
        public void Json_ParseEncodeResult1() {
            TestOutput(@"
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

# what String#encode answers is made a String with to_str
s = '[1]'.encode('UTF-16LE')
def s.encode(*) = Class.new { def to_str = '[2]' }.new
p JSON.parse(s)
s = '[1]'.encode('UTF-16LE')
def s.encode(*) = 5
begin
  JSON.parse(s)
rescue TypeError => e
  p e.class, e.message
end
# the gem converts twice, so what an encode of the source's own answers is converted again
s = '[0]'.encode('UTF-16LE')
def s.encode(*) = '[1]'.encode('UTF-16LE')
p JSON.parse(s)
s = '[0]'.encode('UTF-16LE')
def s.encode(*) = '[1]'.b
p JSON.parse(s)
s = '[0]'.encode('UTF-16LE')
o = Class.new { def to_str = '[2]'.encode('UTF-16LE') }.new
s.define_singleton_method(:encode) { |*| o }
p JSON.parse(s)
", @"
[2]
TypeError
""no implicit conversion of Integer into String""
[1]
[1]
[2]
");
        }

        /// <summary>
        /// JSON::ParserError#line and #column are the @line and @column the parser sets, as the json
        /// gem's parse_error_new sets them, so a dup or clone of the error has them too. They were CLR
        /// properties, which a copy of the exception lost.
        /// </summary>
        public void Json_ParserErrorCopy1() {
            TestOutput(@"
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

begin
  JSON.parse(""[1,\n  x]"")
rescue JSON::ParserError => e
end
p [e.line, e.column]
p [e.dup.line, e.dup.column], [e.clone.line, e.clone.column]
p e.instance_variables
e2 = JSON::ParserError.new('x')
p e2.instance_variables, e2.dup.line
begin
  JSON.parse('[[[1]]]', :max_nesting => 2)
rescue JSON::NestingError => n
  p n.message, n.line, n.column
end
", @"
[1, 3]
[1, 3]
[1, 3]
[:@line, :@column]
[]
nil
""nesting of 3 is too deep""
nil
nil
");
        }

        /// <summary>
        /// JSON.parse(source, allow_duplicate_key: false) raises for an object that names a key twice,
        /// as the json gem's json_decode_object does: when the object closes, at its opening brace, with the
        /// first repeated key as decoded. The option was ignored and the last value won.
        /// </summary>
        public void Json_DuplicateKey1() {
            TestOutput(@"
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

def err(doc, opts = nil)
  p JSON.parse(doc, opts)
rescue JSON::ParserError => e
  p [e.message, e.line, e.column]
end

# allow_duplicate_key: false raises at the object's opening brace once it closes; keys are compared decoded
err('{""a"":1,""a"":2}', :allow_duplicate_key => false)
err(%Q([1,\n {""x"":1, ""a"":1, ""b"":2, ""a"":3, ""b"":4}]), :allow_duplicate_key => false)
err('{""%s"":1,""%s"":2}', :allow_duplicate_key => false)
err('{""a"":1,""a"":2}', :allow_duplicate_key => false, :symbolize_names => true)
err('{""x"":{""b"":1,""b"":2},""x"":3}', :allow_duplicate_key => false)
err('{""a"":1,""a"":2,}', :allow_duplicate_key => false, :allow_trailing_comma => true)
err('{""a"":1,""a"":2}', :allow_duplicate_key => nil)
# an error in a later member comes first
err('{""a"":1,""a"":2,""b"":}', :allow_duplicate_key => false)
# allowed, or not said: the last value wins
err('{""a"":1,""a"":2}', :allow_duplicate_key => true)
err('{""a"":1,""b"":2}', :allow_duplicate_key => false)
", @"
[""duplicate key \""a\"" at line 1 column 1"", 1, 1]
[""duplicate key \""a\"" at line 1 column 2"", 1, 2]
[""duplicate key \""%s\"" at line 1 column 1"", 1, 1]
[""duplicate key \""a\"" at line 1 column 1"", 1, 1]
[""duplicate key \""b\"" at line 1 column 6"", 1, 6]
[""duplicate key \""a\"" at line 1 column 1"", 1, 1]
[""duplicate key \""a\"" at line 1 column 1"", 1, 1]
[""unexpected character: '}' at line 1 column 18"", 1, 18]
{""a"" => 2}
{""a"" => 1, ""b"" => 2}
");
        }

        /// <summary>
        /// Without allow_duplicate_key, an object that names a key twice keeps the last value and calls
        /// JSON.deprecation_warning, as the json gem's parser does: a warning in the deprecated category,
        /// at the object's opening brace and attributed to the first caller outside json. It was silent.
        /// </summary>
        public void Json_DuplicateKeyWarning1() {
            TestOutput(@"
require 'ruby4'; require 'json'

def Warning.warn(message, category: nil)
  puts ""#{category.inspect} #{message.sub(/\A[^:]*:(\d+): /, 'line \1: ')}""
end
D = '{""a"":1,""a"":2}'

# without allow_duplicate_key, a duplicate key is a deprecation warning attributed to the caller
Warning[:deprecated] = true
p JSON.parse(D)
p JSON.parse(%Q([1,\n {""b"":1, ""b"":2, ""c"":{""d"":1,""d"":2}}]), symbolize_names: true)
p JSON.load(D)
p JSON(D)
p JSON.parse('{""%s"":1,""%s"":2}')
# not when it is allowed, or forbidden, or the category is off
p JSON.parse(D, allow_duplicate_key: true)
p((JSON.parse(D, allow_duplicate_key: false) rescue $!.message))
Warning[:deprecated] = false
p JSON.parse(D)
p JSON.respond_to?(:deprecation_warning)
", @"
:deprecated line 11: warning: detected duplicate key ""a"" in JSON object. This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true` at line 1 column 1
{""a"" => 2}
:deprecated line 12: warning: detected duplicate key ""d"" in JSON object. This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true` at line 1 column 21
:deprecated line 12: warning: detected duplicate key ""b"" in JSON object. This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true` at line 1 column 2
[1, {b: 2, c: {d: 2}}]
:deprecated line 13: warning: detected duplicate key ""a"" in JSON object. This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true` at line 1 column 1
{""a"" => 2}
:deprecated line 14: warning: detected duplicate key ""a"" in JSON object. This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true` at line 1 column 1
{""a"" => 2}
:deprecated line 15: warning: detected duplicate key ""%s"" in JSON object. This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true` at line 1 column 1
{""%s"" => 2}
{""a"" => 2}
""duplicate key \""a\"" at line 1 column 1""
{""a"" => 2}
true
");
        }

        /// <summary>
        /// JSON::Parser is JSON::Ext::Parser, as in the json gem: a source and a ParserConfig made from the
        /// options, JSON::Parser.parse, JSON.parser and JSON.parser=. ParserConfig reads the grammar's options,
        /// not object_class or create_additions, and converts the source's encoding once where Parser.parse
        /// does twice. A duplicate key's warning names the line the gem's names. None of it existed.
        /// </summary>
        public void Json_Parser1() {
            TestOutput(@"
require 'ruby4'; require 'json'

def t
  p yield
rescue => e
  p [e.class, e.message]
end

# json/ext.rb's JSON::Parser: JSON::Ext::Parser, a source and a ParserConfig
p JSON::Parser, JSON.parser, JSON::Ext::Parser::Config, JSON::Ext.constants.sort
p JSON::Parser.instance_methods(false).sort, JSON::Parser.private_instance_methods(false)
p JSON::Parser.singleton_methods(false), JSON::Parser.method(:parse).arity, JSON::Ext::ParserConfig.instance_methods(false)
pr = JSON::Parser.new('{""a"":[1.5]}', symbolize_names: true, decimal_class: Rational)
p pr.parse, pr.source, pr.instance_variables
s = +'[1]'
pr = JSON::Parser.new(s)
s << ' '
p pr.source, pr.source.equal?(s), pr.parse
t { JSON::Parser.new('{""a"":""b""}', freeze: true).parse.values[0].frozen? }
t { JSON::Parser.parse('[1]', nil) }
t { JSON::Parser.parse('[NaN]', allow_nan: true)[0].nan? }
t { JSON::Ext::ParserConfig.new(nil).parse(Class.new { def to_str = '[2]' }.new) }
# the options JSON.parse handles itself are not the parser's, nor are String keys
t { JSON::Parser.new('{""a"":1}', object_class: Struct).parse.class }
t { JSON::Parser.new('[NaN]', 'allow_nan' => true).parse }
# errors: the source is made a String when it is parsed, the options must be a Hash
t { JSON::Parser.new('[1]', 1) }
t { JSON::Parser.new(1).parse }
t { JSON::Parser.parse(1, 1) }
t { JSON::Parser.parse('[1]', true) }
t { JSON::Parser.new }
t { JSON::Ext::ParserConfig.new }
t { JSON::Parser.new('{""a"":1,""a"":2}', allow_duplicate_key: false).parse }
# ParserConfig#parse converts the source's encoding once; Parser.parse, as JSON.parse, twice
u = '[0]'.encode('UTF-16LE')
def u.encode(*) = '[1]'.encode('UTF-16LE')
t { JSON::Parser.parse(u, nil) }
t { JSON::Parser.new(u).parse }
# JSON.parser= replaces JSON::Parser
c = Class.new
JSON.parser = c
p JSON::Parser.equal?(c)
JSON.parser = JSON::Ext::Parser
p JSON::Parser
# a duplicate key's deprecation warning names the caller, as the gem's does (one frame too far for Parser.parse)
def Warning.warn(message, category: nil)
  puts ""#{category.inspect} #{message.sub(/\A[^:]*:(\d+): /, 'line \1: ').sub(/ in JSON object.*column/, ' column')}""
end
Warning[:deprecated] = true
d = '{""a"":1,""a"":2}'
def parse_it(doc) = JSON::Parser.parse(doc, nil)
p parse_it(d)
p JSON::Parser.new(d).parse
p JSON::Ext::ParserConfig.new({}).parse(d)
", @"
JSON::Ext::Parser
JSON::Ext::Parser
JSON::Ext::ParserConfig
[:Generator, :Parser, :ParserConfig]
[:parse, :source]
[:initialize]
[:parse]
2
[:parse]
{a: [(3/2)]}
""{\""a\"":[1.5]}""
[:@source, :@config]
""[1] ""
false
[1]
true
[1]
true
[2]
Hash
[JSON::ParserError, ""unexpected token 'NaN]' at line 1 column 2""]
[TypeError, ""wrong argument type Integer (expected Hash)""]
[TypeError, ""no implicit conversion of Integer into String""]
[TypeError, ""no implicit conversion of Integer into String""]
[TypeError, ""wrong argument type true (expected Hash)""]
[ArgumentError, ""wrong number of arguments (given 0, expected 1..2)""]
[ArgumentError, ""wrong number of arguments (given 0, expected 1)""]
[JSON::ParserError, ""duplicate key \""a\"" at line 1 column 1""]
[1]
[JSON::ParserError, ""unexpected end of input at line 1 column 2""]
true
JSON::Ext::Parser
:deprecated line 53: warning: detected duplicate key ""a"" column 1
{""a"" => 2}
:deprecated line 54: warning: detected duplicate key ""a"" column 1
{""a"" => 2}
:deprecated warning: detected duplicate key ""a"" column 1
{""a"" => 2}
");
        }

        /// <summary>
        /// JSON::VERSION is 2.18.3, the json gem CRuby 4.0 ships and the one the C# parser reproduces, with
        /// 2.18.2's and 2.18.3's fixes; like that gem's, JSON has no VERSION_ARRAY, VERSION_MAJOR,
        /// VERSION_MINOR or VERSION_BUILD. It said 2.18.0 and had all four.
        /// </summary>
        public void Json_Version1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# json 2.18.3's version: VERSION alone
p JSON::VERSION
p defined?(JSON::VERSION_MAJOR), defined?(JSON::VERSION_MINOR), defined?(JSON::VERSION_BUILD), defined?(JSON::VERSION_ARRAY)
# 2.18.2: a duplicate key is not a format
p((JSON.parse('{""%s%s"":1,""%s%s"":2}', allow_duplicate_key: false) rescue $!.message))
# 2.18.3: a backslash before a raw control character
p((JSON.parse('[""a\\' + 9.chr + 'b""]', allow_control_characters: true) rescue $!.message))
p((JSON.parse('[""a\\' + 10.chr + '""]') rescue $!.message))
", @"
""2.18.3""
nil
nil
nil
nil
""duplicate key \""%s%s\"" at line 1 column 1""
""invalid escape character in string: '\\' at line 1 column 4""
""Invalid unescaped newline character (\\n) in string: '\\' at line 1 column 4""
");
        }

        /// <summary>
        /// JSON.parse's max_nesting is read as the json gem's parser_config_init reads it, RTEST(val) ?
        /// FIX2INT(val) : 0: nil and false for no limit, anything else converted as NUM2INT converts it, with
        /// its TypeError and RangeError, when a ParserConfig is made. Anything but an Integer was the default 100.
        /// </summary>
        public void Json_MaxNesting1() {
            TestOutput(@"
require 'ruby4'; require 'json'

def t(label)
  puts ""#{label}: #{yield.inspect}""
rescue => e
  puts ""#{label}: #{e.class}: #{e.message}""
end

# max_nesting is read as the gem's parser_config_init reads it: nil and false for no limit, else NUM2INT
to_int = Object.new
def to_int.to_int = 2
deep = '[[[1]]]'
['x', true, :a, 1.5, 2.9, Rational(5, 2), to_int, nil, false, 0, -1, 2, 3,
 2**31, -2**31 - 1, 2**63, -2**64, 3e9, Float::NAN, Float::INFINITY].each_with_index do |v, i|
  t(""parse #{i}"") { JSON.parse(deep, max_nesting: v) }
end
# a ParserConfig reads it when it is made, and Parser.parse, parse! and load as JSON.parse does
t('Parser.new') { JSON::Parser.new(deep, max_nesting: 'x') }
t('Parser.new 1.5') { JSON::Parser.new(deep, max_nesting: 1.5).parse }
t('ParserConfig.new') { JSON::Ext::ParserConfig.new(max_nesting: true) }
t('Parser.parse') { JSON::Parser.parse(deep, max_nesting: 2**40) }
t('parse!') { JSON.parse!(deep, max_nesting: 2.5) }
t('load') { JSON.load(deep, nil, max_nesting: :a) }
", @"
parse 0: TypeError: no implicit conversion of String into Integer
parse 1: TypeError: no implicit conversion of true into Integer
parse 2: TypeError: no implicit conversion of Symbol into Integer
parse 3: JSON::NestingError: nesting of 2 is too deep
parse 4: JSON::NestingError: nesting of 3 is too deep
parse 5: JSON::NestingError: nesting of 3 is too deep
parse 6: JSON::NestingError: nesting of 3 is too deep
parse 7: [[[1]]]
parse 8: [[[1]]]
parse 9: [[[1]]]
parse 10: JSON::NestingError: nesting of 1 is too deep
parse 11: JSON::NestingError: nesting of 3 is too deep
parse 12: [[[1]]]
parse 13: RangeError: integer 2147483648 too big to convert to 'int'
parse 14: RangeError: integer -2147483649 too small to convert to 'int'
parse 15: RangeError: bignum too big to convert into 'long'
parse 16: RangeError: bignum too big to convert into 'long'
parse 17: RangeError: integer 3000000000 too big to convert to 'int'
parse 18: RangeError: float NaN out of range of integer
parse 19: RangeError: float Inf out of range of integer
Parser.new: TypeError: no implicit conversion of String into Integer
Parser.new 1.5: JSON::NestingError: nesting of 2 is too deep
ParserConfig.new: TypeError: no implicit conversion of true into Integer
Parser.parse: RangeError: integer 1099511627776 too big to convert to 'int'
parse!: JSON::NestingError: nesting of 3 is too deep
load: TypeError: no implicit conversion of Symbol into Integer
");
        }

        /// <summary>
        /// json/common.rb's constants, defined on require 'json' as the gem defines them: JSON::NaN, Infinity,
        /// MinusInfinity, JSON_LOADED, the private PARSE_L_OPTIONS, ParserOptions (object_class, array_class
        /// and create_additions as on_load procs), and GenericObject autoloaded from json/generic_object.
        /// </summary>
        public void Json_Constants1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# json/common.rb's constants, as the gem defines them on require 'json'
p JSON::NaN.nan?, JSON::Infinity, JSON::MinusInfinity, JSON::JSON_LOADED
p [JSON::NaN, JSON::Infinity, JSON::JSON_LOADED].map(&:frozen?)
p JSON::ParserOptions.class, JSON::ParserOptions.singleton_methods.sort
p((JSON::PARSE_L_OPTIONS rescue $!.class))
p JSON.parse!('[NaN, [[1]]]', max_nesting: 1)[0].nan? rescue p $!.message
# ParserOptions.prepare makes object_class and array_class on_load procs
prepared = JSON::ParserOptions.prepare(object_class: Struct, array_class: Array, x: 1)
p prepared.keys, prepared[:on_load].lambda?
p JSON::ParserOptions.prepare(symbolize_names: true).keys
p((JSON::ParserOptions.prepare(create_additions: true, symbolize_names: true) rescue $!.message))
# JSON::GenericObject is autoloaded from json/generic_object
p JSON.autoload?(:GenericObject), JSON.const_defined?(:GenericObject, false)
", @"
true
Infinity
-Infinity
true
[true, true, true]
Module
[:prepare]
NameError
""nesting of 2 is too deep""
[:object_class, :array_class, :x, :on_load]
true
[:symbolize_names]
""options :symbolize_names and :create_additions cannot be  used in conjunction""
""json/generic_object""
true
");
        }

        /// <summary>
        /// JSON::Fragment, JSON::Coder and the generator's strict and as_json, as in the json gem: a
        /// Fragment is written as its json, strict writes only what JSON has a form for and hands anything
        /// else to as_json (the object and whether it is a key) or raises, State#generate writes to an IO,
        /// and a Coder is a strict State with its block as as_json and a ParserConfig. None of it existed.
        /// </summary>
        public void Json_FragmentCoder1() {
            TestOutput(@"
require 'ruby4'; require 'json'; require 'stringio'

def t(label)
  puts ""#{label}: #{yield.inspect}""
rescue => e
  puts ""#{label}: #{e.class}: #{e.message.sub(/0x\h+/, 'X')}""
end

# JSON::Fragment: a piece of JSON written as it is
F = JSON::Fragment
t('fragment') { [F.new('[1, 2]'), F.members, F.new('1').to_json(nil, 1)] }
t('to_str') { F.new(Class.new { def to_str = '""s""' }.new).json }
t('not a string') { F.new(1) }
t('generate') { JSON.generate({ count: 2, items: F.new('[1, 2]') }) }
t('pretty') { JSON.pretty_generate([F.new('[1,2]'), { 'a' => F.new('x y') }]) }
t('strict') { JSON.generate([F.new('{ }')], strict: true) }
t('subclass strict') { JSON.generate([Class.new(F).new('1')], strict: true) }
t('own to_json') { f = F.new('1'); def f.to_json(*) = '2'; JSON.generate([f]) }

# the generator's strict and as_json: as_json is called with the object and whether it is a key
t('strict object') { JSON.generate([Object.new], strict: true) }
t('strict symbol') { JSON.generate([:a, { b: :c }], strict: true) }
t('strict key') { JSON.generate({ 1 => 1 }, strict: true) }
t('strict nan') { JSON.generate([0.0 / 0], strict: true) }
t('strict subclass') { JSON.generate([Class.new(Hash).new], strict: true) }
t('as_json') { JSON.generate([1r, { 2r => 3r }], strict: true, as_json: ->(o, k) { ""#{o}#{k}"" }) }
t('as_json one arg') { JSON.generate([1r], strict: true, as_json: ->(o) { o.to_s }) }
t('as_json not a proc') { JSON.generate([1r], strict: true, as_json: 1) }
t('as_json same') { JSON.generate([1r], strict: true, as_json: ->(o, k) { o }) }
t('as_json key') { JSON.generate({ 1r => 1 }, strict: true, as_json: ->(o, k) { 2r }) }
t('as_json nan') { JSON.generate([0.0 / 0], strict: true, as_json: ->(o, k) { [1] }, indent: ' ', array_nl: ""\n"") }
t('as_json bad utf8') { JSON.generate([""\xff"".b, { ""\xfe"".b => 1 }], strict: true, as_json: ->(o, k) { 'ok' }) }
t('as_json bad utf8 key') { JSON.generate({ ""\xff"".b => 1 }, strict: true, as_json: ->(o, k) { 1 }) }
t('not strict') { JSON.generate([1r], as_json: ->(o, k) { 'x' }) }
t('to_json state') { [1r].to_json(JSON::State.new(strict: true)) }
t('state') { s = JSON::State.new(strict: true); [s.strict?, s.as_json, s.generate([1], nil)] }
t('state io') { io = StringIO.new; [JSON::State.new.generate([1], io).equal?(io), io.string] }

# JSON::Coder: a strict State with the block as its as_json, and a ParserConfig from the same options
c = JSON::Coder.new { |o| o.to_s }
t('dump') { c.dump([1, 1r, :s, { 2r => nil }]) }
t('generate') { c.generate(F.new('{}')) }
t('load') { [c.load('{""a"":[1,2.5]}'), c.parse('[1]')] }
t('io') { io = StringIO.new; [c.dump([1], io).equal?(io), io.string] }
t('no block') { JSON::Coder.new.dump([Object.new]) }
t('options') { JSON::Coder.new(symbolize_names: true, allow_trailing_comma: true).load('{""a"":1,}') }
t('generator options') { JSON::Coder.new(indent: '  ', object_nl: ""\n"", allow_nan: true).dump({ 'a' => 0.0 / 0 }) }
t('strict false') { JSON::Coder.new(strict: false).dump([Object.new]) }
t('frozen') { [c.instance_variables, c.instance_variable_get(:@state).frozen?, c.instance_variable_get(:@parser_config).frozen?] }
t('options kept') { h = { strict: false }; JSON::Coder.new(h); h }
t('nesting') { [JSON::Coder.new(max_nesting: 1).dump([[1]])] }
t('nesting load') { JSON::Coder.new(max_nesting: 1).load('[[1]]') }
", @"
fragment: [#<struct JSON::Fragment json=""[1, 2]"">, [:json], ""1""]
to_str: ""\""s\""""
not a string: TypeError:  no implicit conversion of Integer into String
generate: ""{\""count\"":2,\""items\"":[1, 2]}""
pretty: ""[\n  [1,2],\n  {\n    \""a\"": x y\n  }\n]""
strict: ""[{ }]""
subclass strict: JSON::GeneratorError: #<Class:X> not allowed in JSON
own to_json: ""[2]""
strict object: JSON::GeneratorError: Object not allowed in JSON
strict symbol: ""[\""a\"",{\""b\"":\""c\""}]""
strict key: JSON::GeneratorError: Integer not allowed as object key in JSON
strict nan: JSON::GeneratorError: NaN not allowed in JSON
strict subclass: JSON::GeneratorError: #<Class:X> not allowed in JSON
as_json: ""[\""1/1false\"",{\""2/1true\"":\""3/1false\""}]""
as_json one arg: ArgumentError: wrong number of arguments (given 2, expected 1)
as_json not a proc: TypeError: no implicit conversion of Integer into Proc
as_json same: JSON::GeneratorError: Rational not allowed in JSON
as_json key: JSON::GeneratorError: Rational not allowed as object key in JSON
as_json nan: ""[\n [\n   1\n  ]\n]""
as_json bad utf8: ""[\""ok\"",{\""ok\"":1}]""
as_json bad utf8 key: JSON::GeneratorError: Integer not allowed as object key in JSON
not strict: ""[\""1/1\""]""
to_json state: JSON::GeneratorError: Rational not allowed in JSON
state: [true, false, ""[1]""]
state io: [true, ""[1]""]
dump: ""[1,\""1/1\"",\""s\"",{\""2/1\"":null}]""
generate: ""{}""
load: [{""a"" => [1, 2.5]}, [1]]
io: [true, ""[1]""]
no block: JSON::GeneratorError: Object not allowed in JSON
options: {a: 1}
generator options: ""{\n  \""a\"":NaN\n}""
strict false: JSON::GeneratorError: Object not allowed in JSON
frozen: [[:@state, :@parser_config], true, true]
options kept: {strict: false}
nesting: JSON::NestingError: nesting of 1 is too deep. Did you try to serialize objects with circular references?
nesting load: JSON::NestingError: nesting of 2 is too deep
");
        }

        /// <summary>
        /// on_load and freeze as the json gem's parser has them: on_load is called with every value as it is
        /// completed (a key before its value, a container after its contents, made of what on_load answered),
        /// and freeze freezes each String, Array and object as it is made, before on_load sees it. on_load was
        /// ignored, and freeze was a pass over the result.
        /// </summary>
        public void Json_OnLoad1() {
            TestOutput(@"
require 'ruby4'; require 'json'

$log = []
def rec = ->(v) { $log << ""#{v.inspect}:#{v.class}#{v.frozen? ? ':F' : ''}""; v }
def run(label)
  $log = []
  r = begin; yield.inspect; rescue => e; ""#{e.class}: #{e.message}""; end
  puts ""#{label}: #{$log.join(' | ')}"", ""  => #{r}""
end

# on_load sees every value as it is completed, bottom up: a key before its value, a container after
# its contents, which are what on_load answered for them
doc = '{""a"":[1,{""b"":2.5}],""c"":""s"",""d"":null,""e"":true}'
run('plain') { JSON.parse(doc, on_load: rec) }
run('scalars') { [JSON.parse('1', on_load: rec), JSON.parse('""s""', on_load: rec), JSON.parse('[]', on_load: rec), JSON.parse('{}', on_load: rec)] }
run('transform') { JSON.parse(doc, on_load: ->(v) { $log << v.inspect; v.is_a?(Integer) ? v + 1 : v.is_a?(Array) ? v.reverse : v }) }
run('keys') { JSON.parse('{""a"":{""b"":1}}', on_load: ->(v) { $log << v.inspect; v.is_a?(String) ? v.upcase : v }) }
run('symbolize') { JSON.parse('{""a"":[1]}', on_load: rec, symbolize_names: true) }
run('decimal') { JSON.parse('[1.5, 2]', on_load: rec, decimal_class: Rational) }
run('dup keys') { JSON.parse('{""a"":1,""a"":2}', on_load: rec, allow_duplicate_key: true) }
run('nan') { JSON.parse('[NaN, 12345678901234567890]', on_load: rec, allow_nan: true) }
run('nil, false') { [JSON.parse('[1]', on_load: nil), JSON.parse('[1]', on_load: false)] }
run('raises') { JSON.parse('[1,2]', on_load: ->(v) { $log << v.inspect; raise 'x' if v == 2; v }) }
run('parse error') { JSON.parse('[1,2,', on_load: rec) }
run('Parser') { JSON::Parser.new('[1,{""a"":2}]', on_load: rec).parse }
run('Parser.parse') { JSON::Parser.parse('[1]', on_load: rec) }
run('ParserConfig') { JSON::Ext::ParserConfig.new(on_load: rec).parse('{""a"":[]}') }
run('Coder') { JSON::Coder.new(on_load: rec).load('[1]') }

# freeze: Strings, Arrays and objects are frozen as they are made, before on_load sees them;
# what on_load answers is not frozen, and equal Strings are one String
run('freeze') { JSON.parse(doc, on_load: rec, freeze: true) }
run('freeze answer') { r = JSON.parse('{""a"":[1]}', on_load: ->(v) { $log << ""#{v.inspect}#{v.frozen?}""; v.is_a?(Array) ? v + [2] : v }, freeze: true); [r, r.frozen?, r['a'].frozen?] }
run('freeze shared') { h = JSON.parse('{""a"":""a"",""b"":[""a"",""b""]}', freeze: true); [h.keys[0].equal?(h['a']), h['a'].equal?(h['b'][0]), h.frozen?, h['b'].frozen?] }
run('no freeze') { a = JSON.parse('[""a"",""a"",[]]'); [a[0].equal?(a[1]), a[0].frozen?, a[2].frozen?, a.frozen?] }
run('Parser freeze') { r = JSON::Parser.new('{""a"":[""s""]}', freeze: true).parse; [r.frozen?, r['a'].frozen?, r['a'][0].frozen?] }
", @"
plain: ""a"":String:F | 1:Integer:F | ""b"":String:F | 2.5:Float:F | {""b"" => 2.5}:Hash | [1, {""b"" => 2.5}]:Array | ""c"":String:F | ""s"":String | ""d"":String:F | nil:NilClass:F | ""e"":String:F | true:TrueClass:F | {""a"" => [1, {""b"" => 2.5}], ""c"" => ""s"", ""d"" => nil, ""e"" => true}:Hash
  => {""a"" => [1, {""b"" => 2.5}], ""c"" => ""s"", ""d"" => nil, ""e"" => true}
scalars: 1:Integer:F | ""s"":String | []:Array | {}:Hash
  => [1, ""s"", [], {}]
transform: ""a"" | 1 | ""b"" | 2.5 | {""b"" => 2.5} | [2, {""b"" => 2.5}] | ""c"" | ""s"" | ""d"" | nil | ""e"" | true | {""a"" => [{""b"" => 2.5}, 2], ""c"" => ""s"", ""d"" => nil, ""e"" => true}
  => {""a"" => [{""b"" => 2.5}, 2], ""c"" => ""s"", ""d"" => nil, ""e"" => true}
keys: ""a"" | ""b"" | 1 | {""B"" => 1} | {""A"" => {""B"" => 1}}
  => {""A"" => {""B"" => 1}}
symbolize: :a:Symbol:F | 1:Integer:F | [1]:Array | {a: [1]}:Hash
  => {a: [1]}
decimal: (3/2):Rational:F | 2:Integer:F | [(3/2), 2]:Array
  => [(3/2), 2]
dup keys: ""a"":String:F | 1:Integer:F | ""a"":String:F | 2:Integer:F | {""a"" => 2}:Hash
  => {""a"" => 2}
nan: NaN:Float:F | 12345678901234567890:Integer:F | [NaN, 12345678901234567890]:Array
  => [NaN, 12345678901234567890]
nil, false: 
  => [[1], [1]]
raises: 1 | 2
  => RuntimeError: x
parse error: 1:Integer:F | 2:Integer:F
  => JSON::ParserError: unexpected end of input at line 1 column 6
Parser: 1:Integer:F | ""a"":String:F | 2:Integer:F | {""a"" => 2}:Hash | [1, {""a"" => 2}]:Array
  => [1, {""a"" => 2}]
Parser.parse: 1:Integer:F | [1]:Array
  => [1]
ParserConfig: ""a"":String:F | []:Array | {""a"" => []}:Hash
  => {""a"" => []}
Coder: 1:Integer:F | [1]:Array
  => [1]
freeze: ""a"":String:F | 1:Integer:F | ""b"":String:F | 2.5:Float:F | {""b"" => 2.5}:Hash:F | [1, {""b"" => 2.5}]:Array:F | ""c"":String:F | ""s"":String:F | ""d"":String:F | nil:NilClass:F | ""e"":String:F | true:TrueClass:F | {""a"" => [1, {""b"" => 2.5}], ""c"" => ""s"", ""d"" => nil, ""e"" => true}:Hash:F
  => {""a"" => [1, {""b"" => 2.5}], ""c"" => ""s"", ""d"" => nil, ""e"" => true}
freeze answer: ""a""true | 1true | [1]true | {""a"" => [1, 2]}true
  => [{""a"" => [1, 2]}, true, false]
freeze shared: 
  => [true, true, true, true]
no freeze: 
  => [false, false, false, false]
Parser freeze: 
  => [true, true, true]
");
        }

        /// <summary>
        /// JSON.parse does object_class, array_class and create_additions as the json gem does, as on_load procs
        /// (ParserOptions.prepare) that run on each value as the parser completes it, before the program's
        /// on_load. They were a pass over the result after the parse.
        /// </summary>
        public void Json_ParserOptions1() {
            TestOutput(@"
require 'ruby4'; require 'json'

require 'json/add/core'
$log = []
def rec = ->(v) { $log << ""#{v.inspect}:#{v.class}#{v.frozen? ? ':F' : ''}""; v }
def run(label)
  $log = []
  r = begin; yield.inspect; rescue => e; ""#{e.class}: #{e.message}""; end
  puts ""#{label}: #{$log.join(' | ')}"", ""  => #{r}""
end
class UpHash < Hash
  def []=(k, v)
    super(k.to_s.upcase, v)
  end
end
class MyArray < Array; end

# JSON.parse makes object_class, array_class and create_additions on_load procs (ParserOptions.prepare),
# which run before the program's on_load on each value
doc = '{""a"":[1,{""b"":2.5}],""c"":""s""}'
run('object_class') { JSON.parse(doc, on_load: rec, object_class: UpHash) }
run('array_class') { JSON.parse(doc, on_load: rec, array_class: MyArray) }
run('both') { JSON.parse(doc, object_class: UpHash, array_class: MyArray) }
run('object_class freeze') { r = JSON.parse('{""a"":[1]}', object_class: UpHash, freeze: true); [r, r.frozen?, r['A'].frozen?] }
run('create_additions') { JSON.parse('{""x"":{""json_class"":""Range"",""a"":[1,2,false]}}', on_load: rec, create_additions: true) }
run('create_additions object_class') { JSON.parse('{""x"":{""json_class"":""Range"",""a"":[1,2,false]}}', create_additions: true, object_class: UpHash) }
run('create_additions false') { JSON.parse('{""json_class"":""Range"",""a"":[1,2,false]}', create_additions: false) }
run('create_id') { JSON.create_id = 'k'; JSON.parse('{""k"":""Range"",""a"":[1,2,true]}', create_additions: true) }
JSON.create_id = nil
run('symbolize_names and create_additions') { JSON.parse('{}', symbolize_names: true, create_additions: true) }
run('unknown class') { JSON.parse('{""json_class"":""NoSuchClass""}', create_additions: true) }
run('parse!') { JSON.parse!('[NaN, [[1]]]', object_class: UpHash).size }
run('options not a Hash') { JSON.parse('{}', [[:symbolize_names, true]]) }
run('nil options') { JSON.parse('{""a"":1}', nil) }
run('Parser ignores them') { JSON::Parser.new('{""a"":[1]}', object_class: UpHash, array_class: MyArray).parse.class }
", @"
object_class: ""a"":String:F | 1:Integer:F | ""b"":String:F | 2.5:Float:F | {""B"" => 2.5}:UpHash | [1, {""B"" => 2.5}]:Array | ""c"":String:F | ""s"":String | {""A"" => [1, {""B"" => 2.5}], ""C"" => ""s""}:UpHash
  => {""A"" => [1, {""B"" => 2.5}], ""C"" => ""s""}
array_class: ""a"":String:F | 1:Integer:F | ""b"":String:F | 2.5:Float:F | {""b"" => 2.5}:Hash | [1, {""b"" => 2.5}]:MyArray | ""c"":String:F | ""s"":String | {""a"" => [1, {""b"" => 2.5}], ""c"" => ""s""}:Hash
  => {""a"" => [1, {""b"" => 2.5}], ""c"" => ""s""}
both: 
  => {""A"" => [1, {""B"" => 2.5}], ""C"" => ""s""}
object_class freeze: 
  => [{""A"" => [1]}, false, true]
create_additions: ""x"":String:F | ""json_class"":String:F | ""Range"":String | ""a"":String:F | 1:Integer:F | 2:Integer:F | false:FalseClass:F | [1, 2, false]:Array | 1..2:Range:F | {""x"" => 1..2}:Hash
  => {""x"" => 1..2}
create_additions object_class: 
  => {""X"" => {""JSON_CLASS"" => ""Range"", ""A"" => [1, 2, false]}}
create_additions false: 
  => {""json_class"" => ""Range"", ""a"" => [1, 2, false]}
create_id: 
  => 1...2
symbolize_names and create_additions: 
  => ArgumentError: options :symbolize_names and :create_additions cannot be  used in conjunction
unknown class: 
  => ArgumentError: can't get const NoSuchClass: uninitialized constant NoSuchClass
parse!: 
  => 2
options not a Hash: 
  => TypeError: no implicit conversion of Symbol into Integer
nil options: 
  => {""a"" => 1}
Parser ignores them: 
  => Hash
");
        }

        /// <summary>
        /// JSON.load and unsafe_load are the json gem's: the proc is the parser's on_load, and JSON.load's
        /// create_additions is nil, which makes the objects a document names with a deprecation warning
        /// attributed to the caller; JSON.restore and the default-option accessors warn as deprecated.
        /// </summary>
        public void Json_Load1() {
            TestOutput(@"
require 'ruby4'; require 'json'; require 'stringio'

require 'json/add/core'
def Warning.warn(message, category: nil)
  puts ""#{category.inspect} #{message.sub(/\A[^:]*:(\d+): /, 'line \1: ')}""
end
Warning[:deprecated] = true
d = '{""a"":{""json_class"":""Range"",""a"":[1,2,false]}}'

# JSON.load's defaults are the gem's: create_additions nil makes the objects with a deprecation
# warning, once per object, attributed to the caller
p JSON.load(d)
def load_it(doc) = JSON.load(doc)
p load_it(d)
p JSON.parse(d, create_additions: nil)
p JSON.restore(d, nil, create_additions: false)
p JSON.unsafe_load(d), JSON.load(d, nil, create_additions: true)
p JSON.load_default_options
JSON.load_default_options = JSON.load_default_options.merge(create_additions: false)
p JSON.load(d)
p JSON.unsafe_load_default_options.keys
Warning[:deprecated] = false
p JSON.load('{""json_class"":""Range"",""a"":[5,6,false]}', nil, create_additions: nil)

# the proc is on_load; the source may be an IO or have read; blank is null
p JSON.load('[1,[2]]', ->(v) { v.is_a?(Integer) ? v * 10 : v })
p JSON.load('[1]', :to_s)
p JSON.load(nil), JSON.load(''), (JSON.load(nil, nil, allow_blank: false) rescue $!.message)
p JSON.load(StringIO.new('[1]')), JSON.load(Struct.new(:read).new('[2]'))
p((JSON.load('[1]', symbolize_names: true) rescue $!.message))
p JSON.respond_to?(:restore), JSON.private_instance_methods.include?(:restore)
", @"
:deprecated line 13: warning: JSON.load implicit support for `create_additions: true` is deprecated and will be removed in 3.0, use JSON.unsafe_load or explicitly pass `create_additions: true`
{""a"" => 1..2}
:deprecated line 14: warning: JSON.load implicit support for `create_additions: true` is deprecated and will be removed in 3.0, use JSON.unsafe_load or explicitly pass `create_additions: true`
{""a"" => 1..2}
:deprecated line 16: warning: JSON.load implicit support for `create_additions: true` is deprecated and will be removed in 3.0, use JSON.unsafe_load or explicitly pass `create_additions: true`
{""a"" => 1..2}
:deprecated line 17: warning: JSON.restore is deprecated and will be removed in json 3.0.0, just use JSON.load
{""a"" => {""json_class"" => ""Range"", ""a"" => [1, 2, false]}}
{""a"" => 1..2}
{""a"" => 1..2}
:deprecated line 19: warning: JSON.load_default_options is deprecated and will be removed in json 3.0.0
{allow_nan: true, allow_blank: true, create_additions: nil}
:deprecated line 20: warning: JSON.load_default_options is deprecated and will be removed in json 3.0.0
:deprecated line 20: warning: JSON.load_default_options= is deprecated and will be removed in json 3.0.0
{""a"" => {""json_class"" => ""Range"", ""a"" => [1, 2, false]}}
:deprecated line 22: warning: JSON.unsafe_load_default_options is deprecated and will be removed in json 3.0.0
[:max_nesting, :allow_nan, :allow_blank, :create_additions]
5..6
[10, [20]]
""[\""1\""]""
nil
nil
""no implicit conversion of nil into String""
[1]
[2]
[1]
true
true
");
        }

        /// <summary>
        /// A parse's frame is labelled JSON::Ext::Parser.parse, as the json gem's C singleton method's is, for
        /// JSON.parse, JSON.load and a direct call ([RubyFrameLabel]); it was JSON.parse and
        /// JSON::Ext::ParserMethods::Parser#parse.
        /// </summary>
        public void Json_ParseFrameLabel1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# the frame of the parse is JSON::Ext::Parser.parse, as the gem's C singleton method's is, cold and warm
def labels
  seen = nil
  on_load = ->(v) { seen ||= caller_locations(1, 4).map(&:label); v }
  yield on_load
  seen.take_while { |l| l.start_with?('JSON') }
end
2.times do
  p labels { |on_load| JSON.parse('[1]', on_load: on_load) }
  p labels { |on_load| JSON.load('[1]', on_load, create_additions: false) }
  p labels { |on_load| JSON::Ext::Parser.parse('[1]', on_load: on_load) }
  p labels { |on_load| JSON::Parser.new('[1]', on_load: on_load).parse }
end
", @"
[""JSON::Ext::Parser.parse"", ""JSON.parse""]
[""JSON::Ext::Parser.parse"", ""JSON.parse"", ""JSON.load""]
[""JSON::Ext::Parser.parse""]
[""JSON::Ext::ParserConfig#parse"", ""JSON::Ext::Parser#parse""]
[""JSON::Ext::Parser.parse"", ""JSON.parse""]
[""JSON::Ext::Parser.parse"", ""JSON.parse"", ""JSON.load""]
[""JSON::Ext::Parser.parse""]
[""JSON::Ext::ParserConfig#parse"", ""JSON::Ext::Parser#parse""]
");
        }

        /// <summary>
        /// After JSON.parser = another, JSON.parse, parse! and load call that parser's parse, as the json gem's
        /// JSON.parse calls Parser.parse; with options they took the C# parser's fast path regardless.
        /// </summary>
        public void Json_ParserReplacement1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# JSON.parser = another: JSON.parse, parse! and load are its parse, with options or without
replacement = Class.new do
  def self.parse(source, opts) = [:custom, source, opts && opts.keys]
end
JSON.parser = replacement
p JSON.parse('[1]'), JSON.parse('[1]', symbolize_names: true), JSON.parse!('[1]')
p JSON.load('[1]'), JSON::Parser.equal?(replacement)
JSON.parser = JSON::Ext::Parser
p JSON.parse('[1]', symbolize_names: true), JSON::Parser
", @"
[:custom, ""[1]"", nil]
[:custom, ""[1]"", [:symbolize_names]]
[:custom, ""[1]"", [:max_nesting, :allow_nan]]
[:custom, ""[1]"", [:allow_nan, :allow_blank, :create_additions, :on_load]]
true
[1]
JSON::Ext::Parser
");
        }

        /// <summary>
        /// JSON::Ext::Parser.parse converts the source's encoding before it checks the options, as the json
        /// gem's cParser_m_parse does, and once more after: an encode that raises is the error before options
        /// that are not a Hash.
        /// </summary>
        public void Json_ParserParseEncoding1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# JSON::Ext::Parser.parse converts the source's encoding before it checks the options, and once more after
s = '[1]'.encode('UTF-16LE')
def s.encode(*) = raise(ArgumentError, 'from encode')
p((JSON::Parser.parse(s, 1) rescue [$!.class, $!.message]))
p((JSON::Parser.parse(1, 1) rescue [$!.class, $!.message]))
p((JSON::Parser.parse('[1]', 1) rescue [$!.class, $!.message]))
u = '[0]'.encode('UTF-16LE')
def u.encode(*) = '[1]'.encode('UTF-16LE')
p JSON::Parser.parse(u, nil), JSON::Parser.parse('[2]'.encode('UTF-16LE'), {})
", @"
[ArgumentError, ""from encode""]
[TypeError, ""no implicit conversion of Integer into String""]
[TypeError, ""wrong argument type Integer (expected Hash)""]
[1]
[2]
");
        }

        /// <summary>
        /// ParserConfig#initialize on a frozen config (a Coder's is frozen) is a FrozenError before its options
        /// are looked at, as the json gem's is; it replaced the options.
        /// </summary>
        public void Json_ParserConfigFrozen1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# ParserConfig#initialize on a frozen config is a FrozenError, before its options are looked at
c = JSON::Ext::ParserConfig.new({})
c.freeze
p((c.send(:initialize, { allow_nan: true }) rescue [$!.class, $!.message.sub(/0x\h+/, 'X')]))
p((c.send(:initialize, 1) rescue $!.class), c.frozen?, (c.parse('[NaN]') rescue $!.class))
d = JSON::Ext::ParserConfig.new({})
d.send(:initialize, { allow_nan: true })
p d.parse('[NaN]')[0].nan?
coder = JSON::Coder.new
p((coder.instance_variable_get(:@parser_config).send(:initialize, { allow_nan: true }) rescue $!.class))
", @"
[FrozenError, ""can't modify frozen JSON::Ext::ParserConfig: #<JSON::Ext::ParserConfig:X>""]
FrozenError
true
JSON::ParserError
true
FrozenError
");
        }

        /// <summary>
        /// A duplicate key without allow_duplicate_key, with the library loaded alone (no json.rb, so no
        /// JSON.deprecation_warning): the parse keeps the last value, as CRuby's does, where it raised
        /// NoMethodError.
        /// </summary>
        public void Json_DuplicateKeyLibraryOnly1() {
            TestOutput(@"
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

# a duplicate key, with the library alone: the parse goes on and keeps the last value
p JSON.parse('{""a"":1,""a"":2}'), JSON.parse('{""a"":{""b"":1,""b"":2}}', symbolize_names: true)
p((JSON.parse('{""a"":1,""a"":2}', allow_duplicate_key: false) rescue $!.message))
", @"
{""a"" => 2}
{a: {b: 2}}
""duplicate key \""a\"" at line 1 column 1""
");
        }

        /// <summary>
        /// A Hash whose String and Symbol keys say the same name, generated: a GeneratorError with
        /// allow_duplicate_key: false, a deprecation warning without the option, nothing with true, as the
        /// json gem's JSON.on_mixed_keys_hash does. It was written with the name twice, whatever the option.
        /// </summary>
        public void Json_GenerateMixedKeys1() {
            TestOutput(@"
require 'ruby4'; require 'json'

def Warning.warn(message, category: nil)
  puts ""#{category.inspect} #{message.sub(/\A[^:]*:(\d+): /, 'line \1: ')}""
end
Warning[:deprecated] = true
def t(l) = (puts ""#{l}: #{yield.inspect}"" rescue puts ""#{l}: #{$!.class}: #{$!.message}"")

# a Hash whose String and Symbol keys say the same name: a GeneratorError with allow_duplicate_key: false,
# a deprecation warning without the option, nothing with true
t('false') { JSON.generate({ 'a' => 1, a: 2 }, allow_duplicate_key: false) }
t('false nested') { JSON.generate([{ 'x' => { 'a' => 1, a: 2 } }], allow_duplicate_key: false) }
t('false Integer and String') { JSON.generate({ 1 => 1, '1' => 2 }, allow_duplicate_key: false) }
t('false String first') { JSON.generate({ '1' => 1, 1 => 2 }, allow_duplicate_key: false) }
t('false distinct') { JSON.generate({ 'a' => 1, b: 2 }, allow_duplicate_key: false) }
t('State false') { JSON::State.new(allow_duplicate_key: false).generate({ 'a' => 1, a: 2 }) }
t('true') { JSON.generate({ 'a' => 1, a: 2 }, allow_duplicate_key: true) }
t('default') { JSON.generate({ 'a' => 1, a: 2 }) }
t('default State') { JSON::State.new.generate({ 'c' => 1, c: 2 }) }
t('default to_json') { { 'b' => 1, b: 2 }.to_json }
t('State') { [JSON::State.new.to_h.key?(:allow_duplicate_key), JSON::State.new(allow_duplicate_key: true).to_h[:allow_duplicate_key], JSON::State.new.send(:allow_duplicate_key?)] }
t('private') { [JSON.respond_to?(:on_mixed_keys_hash), JSON.respond_to?(:on_mixed_keys_hash, true)] }
", @"
false: JSON::GeneratorError: detected duplicate key ""a"" in {""a"" => 1, a: 2}
false nested: JSON::GeneratorError: detected duplicate key ""a"" in {""a"" => 1, a: 2}
false Integer and String: JSON::GeneratorError: detected duplicate key ""1"" in {1 => 1, ""1"" => 2}
false String first: ""{\""1\"":1,\""1\"":2}""
false distinct: ""{\""a\"":1,\""b\"":2}""
State false: JSON::GeneratorError: detected duplicate key ""a"" in {""a"" => 1, a: 2}
true: ""{\""a\"":1,\""a\"":2}""
:deprecated line 19: warning: detected duplicate key ""a"" in {""a"" => 1, a: 2}.
This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true`
default: ""{\""a\"":1,\""a\"":2}""
:deprecated line 20: warning: detected duplicate key ""c"" in {""c"" => 1, c: 2}.
This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true`
default State: ""{\""c\"":1,\""c\"":2}""
:deprecated line 21: warning: detected duplicate key ""b"" in {""b"" => 1, b: 2}.
This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true`
default to_json: ""{\""b\"":1,\""b\"":2}""
State: [false, true, nil]
private: [false, true]
");
        }

        /// <summary>
        /// A ParserConfig converts max_nesting once, when it is made, and every parse keeps that Integer,
        /// as the json gem's parser_config_init does; a parse converted it again.
        /// </summary>
        public void Json_ParserConfigMaxNesting1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# a ParserConfig converts max_nesting once, when it is made, and keeps the Integer
limit = Object.new
$calls = 0
def limit.to_int = ($calls += 1) + 1
config = JSON::Ext::ParserConfig.new(max_nesting: limit)
p $calls, config.parse('[[1]]'), (config.parse('[[[1]]]') rescue $!.message), $calls
p JSON::Ext::ParserConfig.new(max_nesting: 1.9).parse('[1]'), (JSON::Ext::ParserConfig.new(max_nesting: 1.9).parse('[[1]]') rescue $!.message)
p JSON::Ext::ParserConfig.new(max_nesting: false).parse('[[[[1]]]]'), JSON::Ext::ParserConfig.new(max_nesting: 0).parse('[[1]]')
p JSON::Parser.new('[[[1]]]', max_nesting: 2).then { |pr| [(pr.parse rescue $!.message), (pr.parse rescue $!.message)] }
", @"
1
[[1]]
""nesting of 3 is too deep""
1
[1]
""nesting of 2 is too deep""
[[[[1]]]]
[[1]]
[""nesting of 3 is too deep"", ""nesting of 3 is too deep""]
");
        }

        /// <summary>
        /// JSON.parse and JSON::Ext::Parser.parse read the options between the two conversions of the source's
        /// encoding, as the json gem's cParser_m_parse does: a max_nesting that is no Integer is the error before
        /// a second encode that raises.
        /// </summary>
        public void Json_ParseOptionsBetweenConversions1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# the options are read between the two conversions of the source's encoding: a max_nesting that is no
# Integer is the error before a second encode that raises
s = '[1]'.encode('UTF-16LE')
def s.encode(*)
  second = '[1]'.encode('UTF-16BE')
  def second.encode(*) = raise(ArgumentError, 'second encode')
  second
end
p((JSON::Parser.parse(s, max_nesting: 'bad') rescue [$!.class, $!.message]))
p((JSON.parse(s, max_nesting: 'bad') rescue [$!.class, $!.message]))
p((JSON.parse(s, max_nesting: 2) rescue [$!.class, $!.message]))
", @"
[TypeError, ""no implicit conversion of String into Integer""]
[TypeError, ""no implicit conversion of String into Integer""]
[ArgumentError, ""second encode""]
");
        }

        /// <summary>
        /// A duplicate key that on_load made of something other than a String is reported with its inspect
        /// (duplicate key 7), as the json gem's rb_inspect does; it was an InvalidCastException.
        /// </summary>
        public void Json_DuplicateKeyFromOnLoad1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# a duplicate key that on_load made of something else is inspected as it is, Symbols as their names
def t(l) = (puts ""#{l}: #{yield.inspect}"" rescue puts ""#{l}: #{$!.class}: #{$!.message}"")
seven = ->(v) { v.is_a?(String) ? 7 : v }
t('Integer, false') { JSON.parse('{""a"":1,""b"":2}', on_load: seven, allow_duplicate_key: false) }
t('Integer, true') { JSON.parse('{""a"":1,""b"":2}', on_load: seven, allow_duplicate_key: true) }
t('Array') { JSON.parse('{""a"":1,""b"":2}', on_load: ->(v) { v.is_a?(String) ? [1, 's'] : v }, allow_duplicate_key: false) }
t('Symbol') { JSON.parse('{""a"":1,""b"":2}', on_load: ->(v) { v.is_a?(String) ? :k : v }, allow_duplicate_key: false) }
", @"
Integer, false: JSON::ParserError: duplicate key 7 at line 1 column 1
Integer, true: {7 => 2}
Array: JSON::ParserError: duplicate key [1, ""s""] at line 1 column 1
Symbol: JSON::ParserError: duplicate key ""k"" at line 1 column 1
");
        }

        /// <summary>
        /// A key on_load answers nil for is the Hash's nil key - kept, a duplicate, or rejected under
        /// allow_duplicate_key: false as duplicate key nil - as in the json gem; it was an ArgumentNullException.
        /// </summary>
        public void Json_NilKeyFromOnLoad1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# a key on_load made nil is the Hash's nil key, duplicate or not
def t(l) = (puts ""#{l}: #{yield.inspect}"" rescue puts ""#{l}: #{$!.class}: #{$!.message}"")
to_nil = ->(v) { v.is_a?(String) ? nil : v }
t('nil key') { JSON.parse('{""a"":1}', on_load: to_nil) }
t('nil keys, true') { JSON.parse('{""a"":1,""b"":2}', on_load: to_nil, allow_duplicate_key: true) }
t('nil keys, false') { JSON.parse('{""a"":1,""b"":2}', on_load: to_nil, allow_duplicate_key: false) }
t('nil and a key') { JSON.parse('{""a"":1,""b"":2}', on_load: ->(v) { v == 'a' ? nil : v }).to_a }
t('freeze') { JSON.parse('{""a"":1}', on_load: to_nil, freeze: true).then { |h| [h, h.frozen?, h.key?(nil)] } }
", @"
nil key: {nil => 1}
nil keys, true: {nil => 2}
nil keys, false: JSON::ParserError: duplicate key nil at line 1 column 1
nil and a key: [[nil, 1], [""b"", 2]]
freeze: [{nil => 1}, true, true]
");
        }

        /// <summary>
        /// The generator's as_json is a Proc or what its to_proc answers, as in the json gem: an object whose
        /// to_proc answers a Proc is called; one that answers something else, or has none, is a TypeError.
        /// </summary>
        public void Json_AsJsonToProc1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# as_json is a Proc, or what to_proc answers
def t(l) = (puts ""#{l}: #{yield.inspect}"" rescue puts ""#{l}: #{$!.class}: #{$!.message}"")
converts = Object.new
def converts.to_proc = ->(o, _k) { ""P#{o}"" }
not_a_proc = Object.new
def not_a_proc.to_proc = 1
t('to_proc') { JSON.generate([1r], strict: true, as_json: converts) }
t('to_proc not a Proc') { JSON.generate([1r], strict: true, as_json: not_a_proc) }
t('no to_proc') { JSON.generate([1r], strict: true, as_json: Object.new) }
t('Proc') { JSON.generate([1r], strict: true, as_json: proc { |o| o.to_s }) }
t('Symbol') { JSON.generate([1r], strict: true, as_json: :to_s) }
", @"
to_proc: ""[\""P1/1\""]""
to_proc not a Proc: TypeError: can't convert Object to Proc (Object#to_proc gives Integer)
no to_proc: TypeError: no implicit conversion of Object into Proc
Proc: ""[\""1/1\""]""
Symbol: ArgumentError: wrong number of arguments (given 1, expected 0)
");
        }

        /// <summary>
        /// A Hash key of a String subclass is written as what its to_s answers, which must be a String, as the
        /// json gem's convert_string_subclass does; it was written as its own characters.
        /// </summary>
        public void Json_StringSubclassKey1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# a key of a String subclass is written as what its to_s answers, which must be a String
def t(l) = (puts ""#{l}: #{yield.inspect}"" rescue puts ""#{l}: #{$!.class}: #{$!.message}"")
class WireKey < String
  def to_s = 'wire'
end
class BadKey < String
  def to_s = 1
end
t('key') { JSON.generate({ WireKey.new('raw') => 1 }) }
t('key strict') { JSON.generate({ WireKey.new('raw') => 1 }, strict: true) }
t('key pretty') { JSON.pretty_generate({ WireKey.new('raw') => 1 }) }
t('value') { JSON.generate([WireKey.new('raw')]) }
t('to_s not a String') { JSON.generate({ BadKey.new('raw') => 1 }) }
t('plain String') { JSON.generate({ 'raw' => 1 }) }
", @"
key: ""{\""wire\"":1}""
key strict: ""{\""wire\"":1}""
key pretty: ""{\n  \""wire\"": 1\n}""
value: ""[\""raw\""]""
to_s not a String: TypeError: can't convert BadKey to String (BadKey#to_s gives Integer)
plain String: ""{\""raw\"":1}""
");
        }

        /// <summary>
        /// Under strict, as_json is asked about a String JSON cannot take as it is (one to transcode, or not
        /// valid) before it is transcoded, as the json gem's ensure_valid_encoding does; a String in another
        /// encoding was transcoded without asking.
        /// </summary>
        public void Json_AsJsonTranscode1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# under strict, as_json is asked about a String JSON cannot take as it is - in an encoding to transcode,
# or not valid - before it is transcoded; without an answer of its own it is transcoded as usual
def t(l) = (puts ""#{l}: #{yield}"" rescue puts ""#{l}: #{$!.class}: #{$!.message}"")
latin = 'é'.encode('ISO-8859-1')
t('value') { JSON.generate([latin], strict: true, as_json: ->(_o, _k) { 'replacement' }) }
t('key') { JSON.generate({ latin => 1 }, strict: true, as_json: ->(_o, _k) { 'rk' }) }
t('same back') { JSON.generate([latin], strict: true, as_json: ->(o, _k) { o }) }
t('no as_json') { JSON.generate([latin], strict: true) }
t('not strict') { JSON.generate([latin], as_json: ->(_o, _k) { 'x' }) }
t('UTF-8') { JSON.generate(['é'], strict: true, as_json: ->(_o, _k) { 'x' }) }
t('ASCII in Latin-1') { JSON.generate(['a'.encode('ISO-8859-1')], strict: true, as_json: ->(_o, _k) { 'x' }) }
t('answer in Latin-1') { JSON.generate([latin], strict: true, as_json: ->(_o, _k) { 'ü'.encode('ISO-8859-1') }) }
t('invalid UTF-8') { JSON.generate([""\xff"".dup.force_encoding('UTF-8')], strict: true, as_json: ->(_o, _k) { 'ok' }) }
", @"
value: [""replacement""]
key: {""rk"":1}
same back: [""é""]
no as_json: [""é""]
not strict: [""é""]
UTF-8: [""é""]
ASCII in Latin-1: [""a""]
answer in Latin-1: JSON::GeneratorError: source sequence is illegal/malformed utf-8
invalid UTF-8: [""ok""]
");
        }

        /// <summary>
        /// State#generate and Coder#dump take false, as nil, for no IO and answer the JSON, as the json gem's
        /// cState_generate does; false was written to.
        /// </summary>
        public void Json_StateGenerateFalse1() {
            TestOutput(@"
require 'ruby4'; require 'json'; require 'stringio'

# State#generate's and Coder#dump's IO: nil and false are none, and the JSON is the answer
io = StringIO.new
p JSON::State.new.generate([1], false), JSON::State.new.generate([1], nil), JSON::State.new.generate([1], io).equal?(io), io.string
p JSON::Coder.new.dump([2], false), JSON::Coder.new.dump([2])
", @"
""[1]""
""[1]""
true
""[1]""
""[2]""
""[2]""
");
        }

        /// <summary>
        /// A frozen JSON::State's options do not change: its setters, configure and merge are a FrozenError, as
        /// in the json gem; a Coder's frozen State could be made non-strict.
        /// </summary>
        public void Json_StateFrozen1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# a frozen State's options do not change: a setter, configure, merge and []= are a FrozenError
def t(l) = (puts ""#{l}: #{yield.inspect.gsub(/0x\h+/, 'X')}"" rescue puts ""#{l}: #{$!.class}: #{$!.message.gsub(/0x\h+/, 'X')}"")
frozen = JSON::State.new.freeze
t('setter') { frozen.indent = 'x' }
t('strict=') { frozen.strict = true }
t('configure') { frozen.configure(indent: 'x') }
t('merge') { frozen.merge(indent: 'x') }
t('unchanged') { [frozen.indent, frozen.strict] }
t('receiver') { (frozen.indent = 'x') rescue $!.receiver.equal?(frozen) }
coder = JSON::Coder.new
t('Coder') { coder.instance_variable_get(:@state).tap { |st| st.strict = false } }
t('Coder dump') { coder.dump([Object.new]) }
t('not frozen') { st = JSON::State.new; st.indent = '  '; st.configure(space: ' '); [st.indent, st.space] }
", @"
setter: FrozenError: can't modify frozen JSON::Ext::Generator::State: #<JSON::Ext::Generator::State:X>
strict=: FrozenError: can't modify frozen JSON::Ext::Generator::State: #<JSON::Ext::Generator::State:X>
configure: FrozenError: can't modify frozen JSON::Ext::Generator::State: #<JSON::Ext::Generator::State:X>
merge: FrozenError: can't modify frozen JSON::Ext::Generator::State: #<JSON::Ext::Generator::State:X>
unchanged: ["""", false]
receiver: true
Coder: FrozenError: can't modify frozen JSON::Ext::Generator::State: #<JSON::Ext::Generator::State:X>
Coder dump: JSON::GeneratorError: Object not allowed in JSON
not frozen: [""  "", "" ""]
");
        }

        /// <summary>
        /// JSON.parse reads the options an options Hash answers through its default proc or default, as the
        /// json gem's ParserOptions.prepare does; its fast path read only the keys the Hash had.
        /// </summary>
        public void Json_ParseOptionsDefault1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# options a Hash answers through its default proc or default are read, as ParserOptions.prepare reads them
class MyArray < Array; end
class MyHash < Hash; end
by_proc = Hash.new { |_h, k| k == :array_class ? MyArray : nil }
p JSON.parse('[1]', by_proc).class, JSON.load('[1]', nil, by_proc).class
p((JSON.parse('{""a"":[1]}', Hash.new(MyHash)) rescue $!.message))
p JSON.parse('{""a"":[1]}', { object_class: MyHash }).class, JSON.parse('[1]', {}).class
", @"
MyArray
Array
""undefined method 'call' for class MyHash""
MyHash
Array
");
        }

        /// <summary>
        /// A JSON::Ext::Parser.parse defined anew in its place is what JSON.parse, parse! and load call, with
        /// options or without, as in the json gem; with options they took the C# parser's fast path.
        /// </summary>
        public void Json_ParserParseRedefined1() {
            TestOutput(@"
require 'ruby4'; require 'json'

# JSON::Ext::Parser.parse defined anew in its place is what JSON.parse calls, with options or without
p JSON.parse('[1]', {}), JSON::Ext::Parser.singleton_methods(false), JSON.constants.include?(:PARSE_REDEFINED)
class << JSON::Ext::Parser
  alias_method :original_parse, :parse
  def parse(source, opts) = [:redefined, original_parse(source, opts)]
end
p JSON.parse('[1]'), JSON.parse('[1]', {}), JSON.parse('[1]', symbolize_names: true), JSON.load('[2]'), JSON.parse!('[3]')
", @"
[1]
[:parse]
false
[:redefined, [1]]
[:redefined, [1]]
[:redefined, [1]]
[:redefined, [2]]
[:redefined, [3]]
");
        }

        /// <summary>
        /// The line and column of each duplicate-key warning, json 2.18's (newlines counted as its cursor_position counts them), now counted on from the last warning's position rather than walked back from each object, out of order for an outer object after its inner ones.
        /// </summary>
        public void Json_DuplicateKeyWarningPosition1() {
            TestOutput(@"
require 'ruby4'; require 'json'

MSGS = []
JSON.singleton_class.prepend(Module.new { def deprecation_warning(message, *) = MSGS << message })
docs = [
  %Q({""a"":1,""a"":2}),
  %Q([{""a"":1,""a"":2},\n {""b"":1,""b"":2},\n\n  {""c"":1,""c"":2}, {""d"":1,""d"":2}]),
  %Q({""o"":{""i"":{""x"":1,""x"":2},\n""i2"":{""y"":1,""y"":2}},\n""o"":3}),
  %Q(\n{""a"":1,""a"":2}),
  %Q([\r\n{""a"":1,""a"":2}\r\n,\n{""a"":1,""a"":2}]),
]
docs.each { |d| JSON.parse(d) }
MSGS.each { |m| puts m[/\A.*?key \S+|at line .*\z/] + "" "" + m[/at line .*\z/] }
", @"
detected duplicate key ""a"" at line 1 column 1
detected duplicate key ""a"" at line 1 column 2
detected duplicate key ""b"" at line 1 column 2
detected duplicate key ""c"" at line 3 column 3
detected duplicate key ""d"" at line 3 column 18
detected duplicate key ""x"" at line 1 column 11
detected duplicate key ""y"" at line 1 column 6
detected duplicate key ""o"" at line 1 column 1
detected duplicate key ""a"" at line 1 column 1
detected duplicate key ""a"" at line 1 column 1
detected duplicate key ""a"" at line 3 column 1
");
        }

        /// <summary>
        /// Zlib's streams and checksums. Windows has no libz; there they run on the zlib .NET ships
        /// (ClrZlib), so everything here holds on both: input CRuby compressed, round trips, and
        /// the values libz keeps in the z_stream (total_in, total_out, adler) rather than bytes a
        /// particular compressor produces.
        /// </summary>
        public void Zlib_Streams1() {
            TestOutput(@"
require 'ruby4'
require 'zlib'

hex = lambda { |s| [s].pack('H*') }
text = 'hello hello hello hello'

# from CRuby: Zlib::Deflate.deflate(text), and Zlib.gzip(text)
p Zlib::Inflate.inflate(hex['789ccb48cdc9c957c8402701680308b1'])
p Zlib.gunzip(hex['1f8b0800486adb6a0003cb48cdc9c957c8402701e3513d8d17000000'])

# fed a few bytes at a time, as a PNG decoder does
data = 'IronRuby zlib ' * 2000
z = Zlib::Deflate.deflate(data)
inf = Zlib::Inflate.new
out = ''
z.bytes.each_slice(7) { |s| out << inf.inflate(s.pack('C*')) }
out << inf.finish
p [out == data, inf.finished?, inf.total_in == z.bytesize, inf.total_out, inf.adler == Zlib.adler32(data)]
inf.close

d = Zlib::Deflate.new
d << data[0, 10000]
d << data[10000..-1]
z = d.finish
p [d.total_in, d.total_out == z.bytesize, d.adler == Zlib.adler32(data), Zlib::Inflate.inflate(z) == data]
d.close

p Zlib.gunzip(Zlib.gzip(data)) == data
raw = Zlib::Deflate.new(Zlib::BEST_SPEED, -Zlib::MAX_WBITS).deflate(data, Zlib::FINISH)
p Zlib::Inflate.new(-Zlib::MAX_WBITS).inflate(raw) == data
p Zlib::Inflate.new(Zlib::MAX_WBITS + 32).inflate(Zlib.gzip(data)) == data

# a stream reset is a fresh one
d = Zlib::Deflate.new
d.deflate('discarded', Zlib::SYNC_FLUSH)
d.reset
z = d.deflate(text, Zlib::FINISH)
p [Zlib::Inflate.inflate(z), d.total_in]

# deflated with the preset dictionary 'hello': inflate asks for it by its adler32
inf = Zlib::Inflate.new
begin
  inf.inflate(hex['78bb062c0215cb00110ae5f9453929001a0b045d'])
rescue Zlib::NeedDict
  p [:need_dict, inf.adler == Zlib.adler32('hello')]
end

p [Zlib.crc32(text), Zlib.adler32(text), Zlib.crc32, Zlib.adler32, Zlib.crc32('lo', Zlib.crc32('hel'))]
p [Zlib.crc32_combine(Zlib.crc32('hel'), Zlib.crc32('lo'), 2) == Zlib.crc32('hello'),
   Zlib.adler32_combine(Zlib.adler32('hel'), Zlib.adler32('lo'), 2) == Zlib.adler32('hello')]
p Zlib.crc_table.size, Zlib.crc_table[1], Zlib.crc_table[255]

begin
  Zlib::Inflate.inflate('not zlib')
rescue Zlib::DataError => e
  p e.message
end

# deflateParams refuses bad values and leaves the stream as it was
d = Zlib::Deflate.new
begin
  d.params(99, 0)
rescue Zlib::StreamError
  p :refused
end
p Zlib::Inflate.inflate(d.deflate(text, Zlib::FINISH)) == text

# the parameters a stream already has are no change, even after data (the default level is 6)
d = Zlib::Deflate.new
d << text
d.params(6, Zlib::DEFAULT_STRATEGY)
p Zlib::Inflate.inflate(d.finish) == text

# deflate's guess at what the data is
d = Zlib::Deflate.new
d.deflate(text, Zlib::FINISH)
p d.data_type == Zlib::TEXT

# inflate detecting the wrapper keeps adler at 1 until it has read a whole gzip header
inf = Zlib::Inflate.new(Zlib::MAX_WBITS + 32)
inf.inflate(Zlib.gzip(text)[0, 5])
p inf.adler
", @"
""hello hello hello hello""
""hello hello hello hello""
[true, true, true, 28000, true]
[28000, true, true, true]
true
true
true
[""hello hello hello hello"", 23]
[:need_dict, true]
[2369606115, 1745029297, 0, 1, 907060870]
[true, true]
256
1996959894
755167117
""incorrect header check""
:refused
true
true
true
1
");
        }

        /// <summary>
        /// Time._load hands a dumped zone name to the class's find_timezone. As in MRI, a StandardError from the
        /// lookup leaves the name and anything else goes through; only bytes that are not a time are a TypeError.
        /// </summary>
        public void Time_LoadZone1() {
            TestOutput(@"
class Zone
  attr_reader :name
  def initialize(name); @name = name; end
  def utc_to_local(t); t + 3600; end
  def local_to_utc(t); t - 3600; end
end

class ZTime < Time
  def self.find_timezone(name)
    $lookup.call(name)
  end
end

class ZoneMissing < StandardError; end
class ZoneFailure < Exception; end

xst = Zone.new('XST')
dump = Marshal.dump(ZTime.new(2000, 1, 1, 12, 0, 0, xst))

$lookup = lambda { |name| xst }
t = Marshal.load(dump)
p t, t.zone.equal?(xst)

$lookup = lambda { |name| raise ArgumentError, 'unknown zone' }
t = Marshal.load(dump)
p t, t.zone, t.zone.frozen?

$lookup = lambda { |name| raise ZoneMissing }
p Marshal.load(dump).zone

$lookup = lambda { |name| throw :zone, name }
p catch(:zone) { Marshal.load(dump) }

$lookup = lambda { |name| raise ZoneFailure }
begin
  Marshal.load(dump)
rescue ZoneFailure => e
  p e.class
end

# 2000-16-01: a month past December is carried into the next year, as time_mload does
bad = [0x80000000 | (100 << 14) | (15 << 10) | (1 << 5), 0].pack('VV')
p Time.send(:_load, bad).utc
", @"
2000-01-01 12:00:00 +0100
true
2000-01-01 12:00:00 +0100
""XST""
true
""XST""
""XST""
ZoneFailure
2001-04-01 00:00:00 UTC
");
        }

        /// <summary>
        /// A time loaded from a dump keeps the zone name as a String when no find_timezone makes an object of it. As in
        /// MRI, dumping it again writes the name as it is, and strftime's %Z prints it; the fixed offset has no name.
        /// </summary>
        public void Time_DumpLoadedZone1() {
            TestOutput(@"
class Zone
  attr_reader :name
  def initialize(name); @name = name; end
  def utc_to_local(t); t + 3600; end
  def local_to_utc(t); t - 3600; end
end

class NoZoneTime < Time
  def self.find_timezone(name); nil; end
end

xst = Zone.new('XST')
t = Time.new(2000, 1, 1, 12, 0, 0, xst)

twice = Marshal.load(Marshal.dump(Marshal.load(Marshal.dump(t))))
p twice, twice.zone, twice.utc_offset, twice == t
p twice.strftime('%H:%M %z %Z'), (twice + 60).strftime('%H:%M %z %Z')

t = Marshal.load(Marshal.dump(Marshal.load(Marshal.dump(NoZoneTime.new(2000, 1, 1, 12, 0, 0, xst)))))
p t.zone, t.strftime('%Z')
", @"
2000-01-01 12:00:00 +0100
""XST""
3600
true
""12:00 +0100 XST""
""12:01 +0100 XST""
""XST""
""XST""
");
        }
    
        /// <summary>
        /// %c writes the bytes of an Integer in the encoding of the format, as MRI's
        /// rb_str_format does with rb_enc_codelen and rb_enc_mbcput: only a number the encoding
        /// has no width for is an "invalid character", and one that has a character's width but
        /// not its shape (0x80 in Shift_JIS or EUC-KR, a surrogate in UTF-8) goes into the result,
        /// where Integer#chr would refuse it. The argument is a C int, with NUM2INT's errors.
        /// Util/format-c-matrix.rb and format-c-bytes-matrix.rb compare every encoding with CRuby.
        /// </summary>
        public void Sprintf_CharacterBytes1() {
            TestOutput(@"
def t
  s = yield
  puts ""#{s.encoding} #{s.bytes.inspect} #{s.valid_encoding?}""
rescue => e
  puts ""#{e.class}: #{e.message}""
end
t { '%c'.encode('Shift_JIS') % 0x80 }
t { '%c'.encode('Shift_JIS') % 0x3042 }
t { '%c'.encode('Shift_JIS') % 0x8140 }
t { '%c'.encode('Shift_JIS') % 0x81 }
t { '%c'.encode('EUC-KR') % 0x80 }
t { '%c'.encode('EUC-KR') % 0x10000 }
t { '%c'.encode('EUC-JP') % 0x8fa1a1 }
t { '%c'.encode('EUC-JP') % 0x3042 }
t { '%c'.encode('GB18030') % 0x10000 }
t { '%c'.encode('Emacs-Mule') % 0x10ffff }
t { '%c'.encode('ISO-8859-1') % 0xff }
t { '%c'.encode('ISO-8859-1') % 0x100 }
t { '%c'.encode('US-ASCII') % 0x80 }
t { '%c'.encode('US-ASCII') % 0x100 }
t { '%c' % 0x3042 }
t { '%c' % 0xd800 }
t { '%c' % 0x110000 }
t { '%c' % -1 }
t { '<%3c|%-3c>'.encode('Shift_JIS') % [0x80, 0x8140] }
t { '%c%s'.encode('Shift_JIS') % [0x3042, 0x3042.chr('UTF-8')] }
t { '%c%s'.encode('Shift_JIS') % [0x80, 0x3042.chr('UTF-8')] }
t { '%c' % 0x80000000 }
t { '%c' % -0x80000001 }
t { '%c' % 2**64 }
t { '%c' % 1e20 }
t { '%c' % 2.0**31 }
t { '%c' % 65.9 }
t { '%c' % true }
t { '%c' % false }
class TrueClass; def to_int = 65; end
t { '%c' % true }
", @"
Shift_JIS [128] false
Shift_JIS [48, 66] true
Shift_JIS [129, 64] true
ArgumentError: invalid character
EUC-KR [128] false
ArgumentError: invalid character
EUC-JP [143, 161, 161] true
ArgumentError: invalid character
GB18030 [1, 0, 0] true
Emacs-Mule [16, 255] false
ISO-8859-1 [255] true
ArgumentError: invalid character
ASCII-8BIT [128] true
RangeError: 256 out of char range
UTF-8 [227, 129, 130] true
UTF-8 [237, 160, 128] false
ArgumentError: invalid character
ArgumentError: invalid character
Shift_JIS [60, 32, 32, 128, 124, 129, 64, 32, 32, 62] false
UTF-8 [48, 66, 227, 129, 130] true
Encoding::CompatibilityError: incompatible character encodings: Shift_JIS and UTF-8
RangeError: integer 2147483648 too big to convert to 'int'
RangeError: integer -2147483649 too small to convert to 'int'
RangeError: bignum too big to convert into 'long'
RangeError: float 1e+20 out of range of integer
RangeError: integer 2147483648 too big to convert to 'int'
UTF-8 [65] true
TypeError: no implicit conversion of true into Integer
TypeError: no implicit conversion of false into Integer
UTF-8 [65] true
");
        }

        /// <summary>
        /// %c of a code above 0xFF in a single byte encoding: CRuby 4.0's codelen has no length for it, so format raises
        /// "invalid character", but for BINARY and US-ASCII, which put a byte ("256 out of char range"). Util/format-c-matrix.rb.
        /// </summary>
        public void Sprintf_CharacterSingleByte1() {
            TestOutput(@"
%w[ISO-8859-1 Windows-1252 IBM437 KOI8-R US-ASCII BINARY].each do |e|
  [0x41, 0xe9, 0x100, 0x3042].each do |c|
    r = begin; s = ""%c"".encode(e) % c; [s.encoding.name, s.bytes]; rescue => x; ""#{x.class}: #{x.message}""; end
    puts ""#{e} #{c.to_s(16)}: #{r.inspect}""
  end
end
", @"
ISO-8859-1 41: [""ISO-8859-1"", [65]]
ISO-8859-1 e9: [""ISO-8859-1"", [233]]
ISO-8859-1 100: ""ArgumentError: invalid character""
ISO-8859-1 3042: ""ArgumentError: invalid character""
Windows-1252 41: [""Windows-1252"", [65]]
Windows-1252 e9: [""Windows-1252"", [233]]
Windows-1252 100: ""ArgumentError: invalid character""
Windows-1252 3042: ""ArgumentError: invalid character""
IBM437 41: [""IBM437"", [65]]
IBM437 e9: [""IBM437"", [233]]
IBM437 100: ""ArgumentError: invalid character""
IBM437 3042: ""ArgumentError: invalid character""
KOI8-R 41: [""KOI8-R"", [65]]
KOI8-R e9: [""KOI8-R"", [233]]
KOI8-R 100: ""ArgumentError: invalid character""
KOI8-R 3042: ""ArgumentError: invalid character""
US-ASCII 41: [""US-ASCII"", [65]]
US-ASCII e9: [""ASCII-8BIT"", [233]]
US-ASCII 100: ""RangeError: 256 out of char range""
US-ASCII 3042: ""RangeError: 12354 out of char range""
BINARY 41: [""ASCII-8BIT"", [65]]
BINARY e9: [""ASCII-8BIT"", [233]]
BINARY 100: ""RangeError: 256 out of char range""
BINARY 3042: ""RangeError: 12354 out of char range""
");
        }

        /// <summary>
        /// MRI's dtoa settles a rounding it cannot tell from a tie in double arithmetic by the
        /// parity of the last digit, whatever the exact binary value: "%.2f" % 2.675 is 2.68
        /// although the double is below 2.675, and "%.1f" % 99.45 is 99.4 although it is above.
        /// "%g" then keeps the trailing zero dtoa leaves on such a value. The exponent of a value
        /// a few ulps below a power of ten is exact, not Math.Log10's rounding of it.
        /// </summary>
        public void Sprintf_MriTieRounding1() {
            TestOutput(@"
puts '%.2f' % 2.675, '%.1f' % 99.45, '%.1f' % 0.05, '%.0f' % 2.5, '%.0f' % 1.5
puts '%.2e' % 2.675, '%.0e' % 0.95, '%.1g' % 0.095
puts '%.5g' % 0.0676905, '%.5g' % 0.0676895, '%.2g' % 205.0, '%.2g' % 204.0
puts '%.15e' % 999.9999999999999, '%.16e' % 1.0e-07
puts '%.3f' % 1.0005, '%.2f' % 1.005, '%.1f' % 0.25, '%.17g' % 0.1, '%g' % 1234567.0, '%#.3g' % 1.0
", @"
2.68
99.4
0.1
2
2
2.68e+00
1e+00
0.1
0.067690
0.06769
2.0e+02
2e+02
9.999999999999999e+02
9.9999999999999995e-08
1.000
1.00
0.2
0.10000000000000001
1.23457e+06
1.00
");
        }

        /// <summary>Float#-@ negates the sign bit; Numeric#-@ (0 - x) lost it for 0.0.</summary>
        public void Float_NegativeZero1() {
            TestOutput(@"
f = 0.0
p(-f, 1.0 / -f, (-f).to_s, -(-f))
", @"
-0.0
-Infinity
""-0.0""
0.0
");
        }

        /// <summary>
        /// Math.cbrt is the C library's cbrt with MRI's correction step, and Math.gamma of a
        /// whole number comes from MRI's factorial table.
        /// </summary>
        public void Math_CLibrary1() {
            TestOutput(@"
p Math.cbrt(-27.0), Math.cbrt(27.0), Math.gamma(3.0), Math.gamma(23.0), Math.erf(0.0), Math.erfc(0.0)
", @"
-3.0
3.0
2.0
1.1240007277776077e+21
0.0
1.0
");
        }

        /// <summary>
        /// Math.log of two arguments as MRI's rb_math_log: both converted and checked, the pole first (a zero x is -Infinity,
        /// NaN for a zero base; a zero base -0.0), then log2(x) / log2(base) plus the shifted-out bits over log2(base) - so a base
        /// of 1 is NaN, and the bits are a size_t. atan2 converts its second argument first, and so does hypot (gcc's order of
        /// its arguments). Math.sqrt of a Complex is its principal root. Util/math-matrix.rb.
        /// </summary>
        public void Math_LogBaseAndOrder1() {
            TestOutput(@"
require 'ruby4'
def t(l) = (puts ""#{l}: #{(yield rescue ""#{$!.class}: #{$!.message}"").inspect}"")
[[0, Float::NAN], [0, 2], [0, 0], [2, 1], [0.5, 0], [0.5, Float::INFINITY], [10.0, 2.0], [1.0e-16, 2.0],
 [Float::INFINITY, 0], [Float::NAN, 0], [Float::NAN, -1], [Float::NAN, ""1""], [2**2000, 2], [2, 2**2000], [8, 2]].each do |x, b|
  t(""log(#{x.inspect[0, 12]}, #{b.inspect[0, 12]})"") { Math.log(x, b) }
end
t(""atan2('1', nil)"") { Math.atan2(""1"", nil) }
t(""atan2(nil, '1')"") { Math.atan2(nil, ""1"") }
t(""hypot('1', nil)"") { Math.hypot(""1"", nil) }
t(""hypot(:s, '1')"") { Math.hypot(:s, ""1"") }
[Complex(1, 0), Complex(1, 1), Complex(-4, 0), Complex(-4, -0.0), Complex(3, 4)].each { |c| t(""sqrt(#{c})"") { Math.sqrt(c) } }
", @"
log(0, NaN): -Infinity
log(0, 2): -Infinity
log(0, 0): NaN
log(2, 1): NaN
log(0.5, 0): -0.0
log(0.5, Infinity): 0.0
log(10.0, 2.0): 3.321928094887362
log(1.0e-16, 2.0): -53.150849518197795
log(Infinity, 0): -0.0
log(NaN, 0): -0.0
log(NaN, -1): ""Math::DomainError: Numerical argument is out of domain - log""
log(NaN, ""1""): ""TypeError: can't convert String into Float""
log(114813069527, 2): 2000.0
log(2, 114813069527): 3.5474507834056826e+17
log(8, 2): 3.0
atan2('1', nil): ""TypeError: can't convert nil into Float""
atan2(nil, '1'): ""TypeError: can't convert String into Float""
hypot('1', nil): ""TypeError: can't convert nil into Float""
hypot(:s, '1'): ""TypeError: can't convert String into Float""
sqrt(1+0i): (1.0+0.0i)
sqrt(1+1i): (1.09868411346781+0.4550898605622274i)
sqrt(-4+0i): (0.0+2.0i)
sqrt(-4-0.0i): (0.0-2.0i)
sqrt(3+4i): (2.0+1.0i)
");
        }
    
        /// <summary>
        /// An Errno message built with the error's own text in it is not prefixed with that text
        /// again: "No such file or directory - path", not "No such file or directory - No such
        /// file or directory - path".
        /// </summary>
        public void Errno_MessageNotDoubled1() {
            TestOutput(@"
puts Errno::ENOENT.new.message
puts Errno::ENOENT.new('x').message
puts Errno::ENOENT.new('No such file or directory - x').message
puts Errno::ENOENT.new('No such file or directory @ rb_sysopen - x').message
", @"
No such file or directory
No such file or directory - x
No such file or directory - x
No such file or directory @ rb_sysopen - x
");
        }

        /// <summary>
        /// Process::CLOCK_* are MRI's Integers (Linux's numbers); clock_gettime takes those and
        /// MRI's emulated-clock Symbols and is Errno::EINVAL for any other clock. The CPU-time
        /// clocks are processor time, not the monotonic clock: a thread that sleeps uses little of it,
        /// and the process has at least the thread's. (Not "the process's below the monotonic clock",
        /// which a whole run of this suite in one process passes on a machine booted a few minutes
        /// before: four cores give the process more CPU time than the machine has been up.)
        /// </summary>
        public void Process_ClockGetTime1() {
            TestOutput(@"
p Process::CLOCK_REALTIME, Process::CLOCK_MONOTONIC, Process::CLOCK_PROCESS_CPUTIME_ID, Process::CLOCK_THREAD_CPUTIME_ID
def t; yield; rescue => e; ""#{e.class}: #{e.message}""; end
p t { Process.clock_gettime(:bogus) }, t { Process.clock_gettime(99) }, t { Process.clock_gettime(nil) }, t { Process.clock_gettime(0, :bogus) }
p (Process.clock_gettime(Process::CLOCK_REALTIME) - Time.now.to_f).abs < 5, Process.clock_gettime(:GETTIMEOFDAY_BASED_CLOCK_REALTIME).class
t0, m0 = Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID), Process.clock_gettime(Process::CLOCK_MONOTONIC)
sleep 0.3
p Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID) - t0 < (Process.clock_gettime(Process::CLOCK_MONOTONIC) - m0) / 2
p Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID) >= Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID), Process.clock_gettime(1, :nanosecond).class
", @"
0
1
2
3
""Errno::EINVAL: Invalid argument - clock_gettime(:bogus)""
""Errno::EINVAL: Invalid argument - clock_gettime(99)""
""TypeError: no implicit conversion from nil to integer""
""ArgumentError: unexpected unit: bogus""
true
Float
true
true
Integer
");
        }

        /// <summary>
        /// CLOCK_THREAD_CPUTIME_ID is the calling thread's CPU time, as in MRI, not the process's: a second thread that is
        /// busy for 0.3 s of its own CPU time adds it to the process clock but not to the main thread's, which waits.
        /// </summary>
        public void Process_ThreadCpuTime1() {
            TestOutput(@"
main0 = Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID)
process0 = Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID)
busy = Thread.new do
  t = Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID)
  x = 0
  x += 1 while Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID) - t < 0.3
  Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID) - t
end.value
main = Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID) - main0
process = Process.clock_gettime(Process::CLOCK_PROCESS_CPUTIME_ID) - process0
p busy >= 0.3, main < 0.15, process >= 0.3
ns = Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID, :nanosecond)
p ns.class, ns > 0, Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID, :second).class
", @"
true
true
true
Integer
true
Integer
");
        }

        /// <summary>
        /// Process.maxgroups= is read back by Process.maxgroups (it set an ivar the getter did not read), takes a positive
        /// Integer by implicit conversion and caps it at 65536, as MRI's does. Not on Windows, which has
        /// no supplementary groups: there both are NotImplementedError, as in CRuby.
        /// </summary>
        public void Process_MaxGroups1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
def t; p yield; rescue => e; p e; end
n = Process.maxgroups
t { Process.maxgroups = n - 1; Process.maxgroups }
t { Process.maxgroups = 70000; Process.maxgroups }
t { Process.maxgroups = 0 }
t { Process.maxgroups = nil }
t { Process.maxgroups = 'a' }
t { Process.maxgroups = 3.7; Process.maxgroups }
Process.maxgroups = n
p Process.instance_variables, Process.maxgroups == n
", @"
65535
65536
#<ArgumentError: maxgroups 0 should be positive>
#<TypeError: no implicit conversion from nil to integer>
#<TypeError: no implicit conversion of String into Integer>
3
[]
true
");
        }

        // Nine "Integer out of Float range" warnings, as MRI gives under -w: one for each Bignum
        // that meets a Float in an operator - on either side of it - except fdiv and <=>/>/==.
        public void Numeric_BignumFloatOverflow1() {
            TestOutput(@"
x = 10**400
p x * 1.0, x + 1.0, x - 1.0, x / 10.0, x.fdiv(10**399), x.fdiv(10**401) <= 1e309, (-x) * 1.0
p x <=> 1e308, x > 1e308, x == 1.0 / 0
p 1.0 / x, -1.0 / x, 1.0 * x, -1.0 * x
", @"
Infinity
Infinity
Infinity
Infinity
10.0
true
-Infinity
1
true
false
0.0
-0.0
Infinity
-Infinity
", 1, 9);
        }

        public void Numeric_BignumExponent1() {
            TestOutput(@"
p 1 ** (2**70), (-1) ** (2**70), (-1) ** (2**70 + 1), 0 ** (2**70)
begin; 2 ** (2**70); rescue ArgumentError => e; p e.message; end
begin; (2**70) ** (2**70); rescue ArgumentError => e; p e.message; end
begin; 5 / 0; rescue ZeroDivisionError => e; p e.message; end
begin; (2**70) % 0; rescue ZeroDivisionError => e; p e.message; end
", @"
1
1
-1
0
""exponent is too large""
""exponent is too large""
""divided by 0""
""divided by 0""
");
        }

        public void Float_Eql1() {
            TestOutput(@"
nan = 0.0 / 0.0
p nan.eql?(nan), nan == nan, 1.0.eql?(1.0), 1.0.eql?(1), 1.0.eql?(1.5), 1.0.eql?(nil)
", @"
false
false
true
false
false
false
");
        }

        public void ComparisonError_AnonymousClass1() {
            TestOutput(@"
c = Class.new
x = c.new
begin; 1 < x; rescue ArgumentError => e; puts e.message.sub(/0x[0-9a-f]+/, 'ID'); end
begin; 'a' < x; rescue ArgumentError => e; puts e.message.sub(/0x[0-9a-f]+/, 'ID'); end
begin; 'a' < 1; rescue ArgumentError => e; puts e.message; end
begin; 1 < 'a'; rescue ArgumentError => e; puts e.message; end
", @"
comparison of Integer with #<Class:ID> failed
comparison of String with #<Class:ID> failed
comparison of String with 1 failed
comparison of Integer with String failed
");
        }

        public void Array_FlattenNil1() {
            TestOutput(@"
p [1, [2, [3]]].flatten(nil), [1, [2, [3]]].flatten(1.5), [1, [2]].flatten!(nil), [1].flatten!(nil)
begin; ""\xFF"".tr('', ''); rescue ArgumentError => e; p e.message; end
begin; ""\xFF"".tr('a', 'b'); rescue ArgumentError => e; p e.message; end
p ""\xFF"".force_encoding('BINARY').tr('a', 'b').bytes
", @"
[1, 2, 3]
[1, 2, [3]]
[1, 2]
nil
""invalid byte sequence in UTF-8""
""invalid byte sequence in UTF-8""
[255]
");
        }

        public void Hash_ValuesAtDefault1() {
            TestOutput(@"
p Hash.new(5).values_at(:x, :y), Hash.new { |h, k| k.to_s }.values_at(:a), {a: 1}.values_at(:a, :b)
h = {a: 1}
begin; h.each { h.rehash }; rescue RuntimeError => e; p e.message; end
begin; Hash.new(&lambda { |k| k }); rescue TypeError => e; p e.message; end
p Hash.new(&lambda { |h, k| k })[:z], Hash.new(&lambda { |*a| a.size })[:z]
", @"
[5, 5]
[""a""]
[1, nil]
""rehash during iteration""
""default_proc takes two arguments (2 for 1)""
:z
2
");
        }

        public void Lambda_ArityMessages1() {
            TestOutput(@"
begin; ->(a, *b) { }.call; rescue ArgumentError => e; p e.message; end
begin; ->(a) { }.call(1, 2); rescue ArgumentError => e; p e.message; end
begin; :to_s.to_proc.call; rescue ArgumentError => e; p e.message; end
p :to_s.to_proc.call(1)
", @"
""wrong number of arguments (given 0, expected 1+)""
""wrong number of arguments (given 2, expected 1)""
""no receiver given""
""1""
");
        }

        /// <summary>
        /// A lambda literal is light-compiled at its first call, not with the code it is written in
        /// (CompiledFrameExpression.IsCompiledOnFirstCall): the variables it closes over - the method's locals and parameters,
        /// another lambda's, a block's - are handed to it as they were, nested lambdas, return, rescue/ensure, keywords and
        /// binding work as before, and threads may make its first call at once.
        /// </summary>
        public void Lambda_CompiledOnFirstCall1() {
            TestOutput(@"
require 'ruby4'
def table(k)
  base = 10
  t = [
    -> (x) { base + x + k },
    -> (x) { base += x; base },
    -> (x) { -> (y) { x + y + base + k } },
    -> { return :ret },
    -> (x) { [1, 2].map { |e| e * x + base } },
    -> (x) { begin; raise ""boom #{x}""; rescue => e; e.message; ensure; base += 100; end },
    -> (x, *r, k: 1, &b) { [x, r, k, b && b.call(base)] },
    -> { binding.local_variable_get(:base) },
  ]
  [t, -> { base }]
end
t, getbase = table(5)
p t[0].(1)
p t[1].(2), getbase.()
p t[2].(3).(4)
p t[3].()
p t[4].(2)
p t[5].(7), getbase.()
p t[6].(1, 2, 3, k: 4) { |z| z * 2 }
p t[7].()
ls = []
3.times { |i| j = i * 10; ls << -> { [i, j] } }
p ls.map(&:call)
x = 0
m = Mutex.new
lam = -> (n) { m.synchronize { x += n } }
4.times.map { |n| Thread.new { 50.times { lam.(n) } } }.each(&:join)
p x
", @"
16
12
12
24
:ret
[14, 16]
""boom 7""
112
[1, [2, 3], 4, 224]
112
[[0, 0], [1, 10], [2, 20]]
300
");
        }

        public void ErrorMessages_Receivers1() {
            TestOutput(@"
o = Object.new
def o.inspect; 'INSPECTED'; end
begin; o.foo; rescue NoMethodError => e; puts e.message.sub(/0x[0-9a-f]+/, 'ID'); end
begin; self.foo; rescue NoMethodError => e; puts e.message; end
c = Class.new { def self.inspect; 'INS'; end }
begin; c.new.foo; rescue NoMethodError => e; puts e.message; end
begin; Class.new { def m; end }.instance_method(:m).bind(1); rescue TypeError => e; puts e.message.sub(/0x[0-9a-f]+/, 'ID'); end
begin; Object.const_get('Foo::'); rescue NameError => e; puts e.message; end
begin; Object.const_get('Math::PI::X'); rescue TypeError => e; puts e.message; end
begin; Object.send(:remove_const, :foo); rescue NameError => e; puts e.message; end
begin; Object.new.singleton_class::Foo; rescue NameError => e; puts e.message; end
begin; Math::Foo; rescue NameError => e; puts e.message; end
", @"
undefined method 'foo' for #<Object:ID>
undefined method 'foo' for main
undefined method 'foo' for an instance of INS
bind argument must be an instance of #<Class:ID>
wrong constant name Foo::
Math::PI::X does not refer to class/module
'foo' is not allowed as a constant variable name
uninitialized constant Foo
uninitialized constant Math::Foo
");
        }

        /// <summary>
        /// Messages worded as CRuby 4.0 words them, beyond the quotes: super names its receiver,
        /// remove_class_variable and NUM2INT have wordings of their own, and a library's class clashing
        /// with a constant names the constant's class. (Util/error-message-matrix.rb checks these and the
        /// ones the Ruby prelude raises, which this runtime does not load, against CRuby.)
        /// </summary>
        public void ErrorMessages_Wording1() {
            TestOutput(@"
class C; def m = super; def self.cm = super; end
begin; C.new.m; rescue NoMethodError => e; p e.message, e.name, e.receiver.class; end
begin; C.cm; rescue NoMethodError => e; puts e.message; end
class Integer; def sup = super; end
begin; 1.sup; rescue NoMethodError => e; puts e.message; end
begin; C.send(:remove_class_variable, :x); rescue NameError => e; puts e.message; end
begin; C.class_variable_get(:x); rescue NameError => e; puts e.message; end
[2**31, -2**31 - 1, 2**64].each { |n| begin; 1.round(n); rescue RangeError => e; puts e.message; end }
StringIO = 1
begin; require 'stringio'; rescue TypeError => e; puts e.message; end
", @"
""super: no superclass method 'm' for an instance of C""
:m
C
super: no superclass method 'cm' for class C
super: no superclass method 'sup' for an instance of Integer
wrong class variable name x
'x' is not allowed as a class variable name
integer 2147483648 too big to convert to 'int'
integer -2147483649 too small to convert to 'int'
bignum too big to convert into 'long'
StringIO is not a class (Integer)
");
        }

        public void Time_StringParsing1() {
            TestOutput(@"
p Time.new('2024-01-02 03:04:05 UTC').utc?, Time.new('2024-01-02 03:04:05.5 Z').usec, Time.new('2024-01-02T03:04:05+09:00').utc_offset
['2024-01-02 03:04', '2024-01-02 03', '2024-01-02 03:04:05.', '24-01-02', '2024-1-2', '2024-01-02 03:04:05 +09:00 x', ""2024-01-02 03:04:05\n"", 'x'].each do |s|
  begin; Time.new(s); rescue ArgumentError => e; puts e.message; end
end
begin; Time.new(2024, 1, 1, 24, 1); rescue ArgumentError => e; puts e.message; end
begin; Time.new(2024, 0, 1); rescue ArgumentError => e; puts e.message; end
begin; Time.new(2024, 1, 0); rescue ArgumentError => e; puts e.message; end
begin; Time.new(2024, 1, 1, 1, 1, '1.5'); rescue ArgumentError => e; puts e.message; end
begin; Time.at(1.5).round(-1); rescue ArgumentError => e; puts e.message; end
begin; Time.at(2**62); rescue RangeError => e; puts e.class; end
begin; Time.at(0) + (0.0 / 0.0); rescue FloatDomainError => e; puts e.message; end
p Time.at(-1.5).round.to_i, Time.at(2.5).round.to_i
", @"
true
500000
32400
missing sec part: 03:04
missing min part: 03
subsecond expected after dot: 03:04:05.
year must be 4 or more digits: 24
two digits mon is expected after '-': -1-2
can't parse at: x
can't parse: ""2024-01-02 03:04:05\n""
can't parse: ""x""
min out of range
mon out of range
mday out of range
invalid value for Integer(): ""1.5""
negative ndigits given
RangeError
NaN
-1
3
");
        }

        public void Struct_IndexMessages1() {
            TestOutput(@"
s = Struct.new(:a).new(1)
begin; s[1]; rescue IndexError => e; puts e.message; end
begin; s[-2]; rescue IndexError => e; puts e.message; end
", @"
offset 1 too large for struct(size:1)
offset -2 too small for struct(size:1)
");
        }

        public void Backtrace_RaiseInRescue1() {
            // an exception raised inside a rescue clause keeps the frames of the rescuing method and its callers
            TestOutput(@"
def m
  begin; raise 'inner'; rescue; raise 'outer'; end
end
def n
  m
end
begin
  n
rescue => e
  puts e.backtrace.first(2).map { |l| l[/in [`'](.*)'/, 1] }
  puts e.cause.message
end
begin
  begin; raise 'a'; rescue; raise 'b'; end
rescue => e
  puts(e.backtrace[0] =~ /Compiler|Test/ ? 'host' : 'ruby')
end
begin; raise ArgumentError, 'x', 1; rescue TypeError => e; puts e.message; end
e = RuntimeError.new('u')
begin; e.set_backtrace(1); rescue TypeError => t; puts t.message; end
puts UncaughtThrowError.new(:t, 1, 'tag').tag.inspect
begin; throw :zz; rescue UncaughtThrowError => u; puts u.message, u.tag.inspect; end
", @"
Object#m
Object#n
inner
ruby
backtrace must be an Array of String or an Array of Thread::Backtrace::Location
backtrace must be an Array of String or an Array of Thread::Backtrace::Location
:t
uncaught throw :zz
:zz
");
        }

        public void Backtrace_RedefinedSetBacktrace1() {
            // As MRI's setup_exception: a #set_backtrace of the exception's own is called once per raise
            // and decides #backtrace (nil unless it calls super), and an exception the method raises is
            // dropped - it used to escape the rescue, and the thread. #backtrace_locations, which the prelude
            // defines and this host does not load, is in Util/set-backtrace-matrix.rb.
            TestOutput(@"
$n = 0
class A < StandardError; def set_backtrace(b); $n += 1; super; end; end
class B < StandardError; def set_backtrace(b); $n += 1; end; end
class C < StandardError; def set_backtrace(b) = raise('sb'); end
def d2(k) = d1(k)
def d1(k) = raise(k, 'x')
[A, B, C].each do |k|
  $n = 0
  begin; d2(k); rescue Exception => e
    puts [k, e.class, $n, e.backtrace.class].join(' ')
  end
  begin; [1].each { raise k, 'blk' }; rescue Exception => e; puts [k, e.class, e.message].join(' '); end
end
t = Thread.new { Thread.current.report_on_exception = false; raise C, 't' }
begin; t.join; rescue Exception => e; puts [:thread, e.class, e.message].join(' '); end
$n = 0
begin; d2(B); rescue B => e
  begin; raise e; rescue B; puts [:reraise, $n].join(' '); end
end
", @"
A A 1 Array
A A blk
B B 1 NilClass
B B blk
C C 0 NilClass
C C blk
thread C t
reraise 2
");
        }

        public void Reflection_Misc1() {
            TestOutput(@"
class RBase; def self.cm; end; def priv; end; private :priv; def prot; end; protected :prot; end
class RSub < RBase; end
puts RSub.method(:cm).inspect.sub(/ \S+:\d+>/, '>'), RBase.method(:cm).inspect.sub(/ \S+:\d+>/, '>')
begin; RBase.public_instance_method(:priv); rescue NameError => e; puts e.message; end
begin; RBase.public_instance_method(:prot); rescue NameError => e; puts e.message; end
begin; RBase.public_instance_method(:nope); rescue NameError => e; puts e.message; end
p BasicObject.instance_method(:initialize).bind_call(Object.new)
", @"
#<Method: RSub(RBase).cm()>
#<Method: RBase.cm()>
method 'priv' for class 'RBase' is private
method 'prot' for class 'RBase' is protected
undefined method 'nope' for class 'RBase'
nil
");
        }

        public void Thread_JoinSelf1() {
            TestOutput(@"
t = Thread.new { Thread.current.join rescue $!.message }; puts t.value
t = Thread.new { Thread.main.join(0) rescue $!.message }; puts t.value
t = Thread.new { Thread.current.value rescue $!.message }; puts t.value
begin; Thread.current.join; rescue ThreadError => e; puts e.message; end
puts ThreadGroup.new.inspect.sub(/0x\h+/, 'X')
p Thread.respond_to?(:critical)
", @"
Target thread must not be current thread
Target thread must not be main thread
Target thread must not be current thread
Target thread must not be current thread
#<ThreadGroup:X>
false
");
        }

        /// <summary>
        /// Thread#inspect shows where the thread was made: the frame that called Thread.new, read from the interpreted
        /// and compiled frames' records rather than from a CLR stack walk, which was most of what Thread.new cost. The
        /// expected output is CRuby 4.0's.
        /// </summary>
        public void Thread_InspectLocation1() {
            TestOutput(@"
def show(t) = puts(t.inspect.sub(__FILE__, 'F').sub(/0x\h+/, 'X').sub(/ \w+>$/, '>'))
def mk = Thread.new { }
show(Thread.new { })
show(mk)
show([1].map { Thread.new { } }.first)
show(Thread.start { })
show(Thread.method(:new).call { })
pr = proc { Thread.new { } }
show(pr.call)
show(Thread.new { Thread.new { } }.value)
puts eval('Thread.new { }').inspect.sub(/\(eval at .*\)/, 'E').sub(/0x\h+/, 'X').sub(/ \w+>$/, '>')
", @"
#<Thread:X F:4>
#<Thread:X F:3>
#<Thread:X F:6>
#<Thread:X F:7>
#<Thread:X F:8>
#<Thread:X F:9>
#<Thread:X F:11>
#<Thread:X E:1>
");
        }

        /// <summary>
        /// Largo/ironruby#126: a finished thread's state is released (its Thread object is collected,
        /// so .NET recycles its ManagedThreadId), and a new thread that gets a recycled id starts
        /// fresh instead of inheriting the dead thread's locals, name, variables and flags.
        /// </summary>
        public void Thread_IdReuseStartsFresh1() {
            TestOutput(@"
seen = {}
reused = 0
inherited = 0
400.times do |i|
  t = Thread.new do
    c = Thread.current
    inherited += 1 if c[:mark] || c.name || c.thread_variable_get(:v) || !c.report_on_exception || c.abort_on_exception
    c[:mark] = 1
    c.name = 'old'
    c.thread_variable_set(:v, 1)
    c.report_on_exception = false
    c.abort_on_exception = true
    System::Threading::Thread.CurrentThread.ManagedThreadId
  end
  id = t.value
  t = nil
  reused += 1 if seen[id]
  seen[id] = true
  if i % 20 == 19
    System::GC.Collect; System::GC.WaitForPendingFinalizers; System::GC.Collect
  end
end
puts reused > 0
puts inherited
puts Thread.list.size
", @"
true
0
1
");
        }

        /// <summary>
        /// Largo/ironruby#89: a Ruby thread that has finished is collected once nothing refers to it. The DLR's
        /// ThreadLocal (the interpreter's current frame) used to keep every thread that had run interpreted code
        /// alive until its array next grew, and with it the CLR's record of the dead thread, which every thread
        /// exit and every GC suspension walks.
        /// </summary>
        public void Thread_FinishedThreadCollected1() {
            TestOutput(@"
def spawn
  Array.new(20) do
    t = Thread.new { [1, 2].map { |x| x + 1 } }
    t.join
    System::WeakReference.new(t)
  end
end
refs = spawn
3.times { System::GC.Collect; System::GC.WaitForPendingFinalizers }
puts refs.count { |r| r.IsAlive }
", @"
0
");
        }

        /// <summary>
        /// The DLR's ThreadLocal no longer holds the Thread that owns an entry (Largo/ironruby#89), so the
        /// entry of a finished thread stays behind for a new thread that gets its ManagedThreadId. That thread
        /// must not see the old value, and another thread's value is still readable while it runs
        /// (TryGetValue, used for Thread#backtrace).
        /// </summary>
        public void Dlr_ThreadLocalOwner1() {
            var local = new Microsoft.Scripting.Utils.ThreadLocal<string>();
            WeakReference finished = ThreadLocalOwner_RunAndLeave(local);
            for (int i = 0; i < 3; i++) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert(!finished.IsAlive, "the ThreadLocal keeps a finished thread alive");

            // Whichever ids they get - the finished thread's among them, once the CLR hands it out again - new
            // threads start with nothing, and their values are their own.
            for (int i = 0; i < 20; i++) {
                string before = "?", after = null;
                bool foreign = true;
                var set = new System.Threading.ManualResetEventSlim();
                var done = new System.Threading.ManualResetEventSlim();
                var t = new System.Threading.Thread(() => {
                    // TryGetValue first: reading Value makes the thread an entry of its own
                    string ignored;
                    foreign = local.TryGetValue(System.Threading.Thread.CurrentThread, out ignored);
                    before = local.Value;
                    local.Value = "mine" + i;
                    set.Set();
                    done.Wait();
                });
                t.Start();
                set.Wait();
                Assert(local.TryGetValue(t, out after) && after == "mine" + i, "another thread's value");
                done.Set();
                t.Join();
                Assert(before == null && !foreign, "a new thread saw a finished thread's value");
            }
            string main;
            Assert(!local.TryGetValue(System.Threading.Thread.CurrentThread, out main) && local.Value == null);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static WeakReference ThreadLocalOwner_RunAndLeave(Microsoft.Scripting.Utils.ThreadLocal<string> local) {
            var t = new System.Threading.Thread(() => { local.Value = "finished"; });
            t.Start();
            t.Join();
            return new WeakReference(t);
        }

        public void Hash_SelfKey1() {
            TestOutput(@"
h = { b: 1 }; h[h] = 2
h.each { |k, v| puts ""#{k.equal?(h)} #{v}"" }
h.each_key { |k| puts k.equal?(h) }
h.each_value { |v| puts v }
h2 = { a: 1, b: 2 }
h2.each { |k, v| h2.delete(:b) if k == :a; puts k }
p({}.respond_to?(:index))
begin; (lambda { |x, y| [x, y] } << proc { |x| [x, x] }).call(3); rescue ArgumentError => e; puts e.message; end
p((proc { |x, y| [x, y] } << proc { |x| [x, x] }).call(3))
p :upcase.to_proc.equal?(:upcase.to_proc), :upcase.to_proc.call('a')
", @"
false 1
true 2
false
true
1
2
a
false
wrong number of arguments (given 1, expected 2)
[3, 3]
true
""A""
");
        }

        public void Marshal_Misc1() {
            TestOutput(@"
o = Object.new; o.instance_variable_set(:@a, o)
x = Marshal.load(Marshal.dump(o)); p x.instance_variable_get(:@a).equal?(x)
S = Struct.new(:a)
p Marshal.dump(S).bytes
begin; Marshal.dump(Class.new.new); rescue TypeError => e; puts e.message.sub(/0x\h+/, 'X'); end
begin; Marshal.dump(Class.new(String).new('a')); rescue TypeError => e; puts e.message.sub(/0x\h+/, 'X'); end
class Foo; def marshal_dump; self; end; end
begin; Marshal.dump(Foo.new); rescue RuntimeError => e; puts e.message; end
class Bar; def respond_to?(m, p = false); m == :marshal_dump ? true : super; end; def method_missing(m, *a); m == :marshal_dump ? 1 : super; end; end
p Marshal.dump(Bar.new).bytes
p Marshal.load(""\x04\x08f\x071e""), Marshal.load(""\x04\x08f\x06a""), Marshal.load(""\x04\x08/\x06ai\x00"").options
begin; Marshal.load(""\x04\x08[\xffi\x06""); rescue ArgumentError => e; puts e.message; end
p Marshal.load(Marshal.dump(/a/n)).options, Marshal.dump(/a/n).bytes[6]
cb = Object.new; def cb.call(x); x.is_a?(String) ? x.upcase : x; end
p Marshal.load(Marshal.dump([1, 'a']), cb)
src = Object.new; def src.to_str; ""\x04\x08i\x06""; end
p Marshal.load(src)
rd = Object.new; def rd.read(n); ''; end
begin; Marshal.load(rd); rescue TypeError => e; puts e.message; end
begin; Marshal.load(""\x04\x08u:\x0bString\x06a""); rescue TypeError => e; puts e.message; end
begin; Marshal.load(""\x04\x08c\x0fComparable""); rescue ArgumentError => e; puts e.message; end
p [0.0 / 0].pack('e').bytes, [1].pack('C', buffer: nil).bytes
begin; [1].pack('C', bogus: 1); rescue ArgumentError => e; puts e.message; end
class RtmLog; def respond_to_missing?(n, p); ($rtm ||= []) << [n, p]; false; end; end
Marshal.dump(RtmLog.new); p $rtm
class RtLog; def respond_to?(n, *a); ($rt ||= []) << [n, a]; super; end; end
Marshal.dump(RtLog.new); p $rt
class Bo < BasicObject; def initialize; @a = 1; end; end
p Marshal.dump(Bo.new).bytes
", @"
true
[4, 8, 99, 6, 83]
can't dump anonymous class #<Class:X>
can't dump anonymous class #<Class:X>
Foo#marshal_dump returned same class instance
[4, 8, 85, 58, 8, 66, 97, 114, 105, 6]
1.0
0.0
33
negative array size (or size too big)
32
32
[1, ""A""]
1
instance of IO needed
class String needs to have method '_load'
Comparable does not refer to class
[0, 0, 192, 127]
[1]
unknown keyword: :bogus
[[:marshal_dump, true], [:_dump, true]]
[[:marshal_dump, [true]], [:_dump, [true]]]
[4, 8, 111, 58, 7, 66, 111, 6, 58, 7, 64, 97, 105, 6]
");
        }

        public void Encoding_Misc1() {
            TestOutput(@"
s = ""a\xffb"".reverse
p s.bytes, s.inspect, s.dump
p ""\x81\x40"".force_encoding(""Shift_JIS"").ord, 0x80.chr(""Windows-1252"").ord, ""\xe9"".force_encoding(""ISO-8859-1"").ord
p ""a"".casecmp(""A"".encode(""UTF-16LE"")), """".casecmp("""".encode(""UTF-16LE"")), ""a"".casecmp?(""A"")
begin; ""a\xffb"".upcase; rescue ArgumentError => e; puts e.message; end
p ""a\xffb"".upcase(:ascii).bytes
begin; Encoding.find(nil); rescue TypeError => e; puts e.message; end
p Encoding::UTF_8.frozen?, """".encode(""UTF-16"").bytes, ""a"".encode(""UTF-16"").bytes, ""\u00e9"".encode(""UTF-8"", nil)
begin; Time.now.strftime(""%Y"".encode(""UTF-16LE"")); rescue ArgumentError => e; puts e.message; end
", @"
[98, 255, 97]
""\""b\\xFFa\""""
""\""b\\xFFa\""""
33088
128
233
nil
0
true
input string invalid
[65, 255, 66]
no implicit conversion of nil into String
true
[]
[254, 255, 0, 97]
""é""
format should have ASCII compatible encoding
");
        }

        public void Encoding_List1() {
            TestOutput(@"
p Encoding.list.size, Encoding.list.first(4).map(&:name), Encoding.list.last.name
p Encoding.name_list.size, Encoding.name_list.last(5)
p Encoding.aliases.size, Encoding.aliases.first(3), Encoding.aliases[""CP951""], Encoding.aliases[""Big5-HKSCS:2008""]
p Encoding::US_ASCII.names
p [Encoding::EUCJP, Encoding::EucJP, Encoding::EBCDIC_CP_US, Encoding::BIG5_HKSCS_2008, Encoding::Stateless_ISO_2022_JP_KDDI].map(&:name)
p Encoding.const_defined?(:Ebcdic_cp_us), Encoding.const_defined?(:Locale), Encoding.const_defined?(:IBM880)
%w[ibm880 johab x-mac-arabic CP1026 CP20932].each { |n| begin; Encoding.find(n); rescue ArgumentError => e; puts e.message; end }
p Encoding::CP950 == Encoding::Big5, Encoding::CP852 == Encoding::IBM852, Encoding::CP50220.dummy?
p Encoding::MacThai.ascii_compatible?, Encoding::ISO_2022_JP_KDDI.ascii_compatible?, Encoding::UTF8_DoCoMo.dummy?
p Encoding::Converter.asciicompat_encoding(""CP50220""), Encoding::Converter.asciicompat_encoding(""ISO-2022-JP-KDDI"")
%w[Windows-1258 macThai macCentEuro GB1988].each do |n|
  begin; ""é"".encode(n); rescue Encoding::ConverterNotFoundError => e; puts e.message; end
  p ""abc"".encode(n).bytes, ""\xe0a"".force_encoding(n).upcase.bytes, ""\xe0"".force_encoding(n).ord
end
p ""\xC0\xE0\x81\x40\xA1\x40"".force_encoding(""Big5-HKSCS"").chars.map(&:bytesize)
p ""\x80\x81\x40\xA1\x40\xFF"".force_encoding(""Windows-31J"").chars.map(&:valid_encoding?)
p ""\x80\xFF\x81\x40"".force_encoding(""GBK"").chars.map(&:valid_encoding?)
p ""\xA1\xA1\xA2\xE8\xFF"".force_encoding(""GB2312"").chars.map(&:bytesize)
s = ""\x85\x40a"".force_encoding(""Windows-31J"")
p s.valid_encoding?, s.length, s.codepoints, s.reverse.bytes, s.upcase.bytes
begin; s.encode(""UTF-8""); rescue Encoding::UndefinedConversionError => e; puts e.message; end
begin; ""\xDB"".force_encoding(""TIS-620"").encode(""UTF-16LE""); rescue Encoding::UndefinedConversionError => e; puts e.message; end
p ""a\xDBb"".force_encoding(""TIS-620"").encode(""UTF-8"", undef: :replace)
p ""\x80\xA0\xA1\xDF"".force_encoding(""ISO-8859-11"").encode(""UTF-8"").codepoints
", @"
103
[""ASCII-8BIT"", ""UTF-8"", ""US-ASCII"", ""UTF-16BE""]
""SJIS-SoftBank""
175
[""SJIS-SoftBank"", ""locale"", ""external"", ""filesystem"", ""internal""]
71
[[""BINARY"", ""ASCII-8BIT""], [""CP437"", ""IBM437""], [""CP720"", ""IBM720""]]
nil
""Big5-HKSCS""
[""US-ASCII"", ""ASCII"", ""ANSI_X3.4-1968"", ""646""]
[""EUC-JP"", ""EUC-JP"", ""IBM037"", ""Big5-HKSCS"", ""stateless-ISO-2022-JP-KDDI""]
false
false
false
unknown encoding name - ibm880
unknown encoding name - johab
unknown encoding name - x-mac-arabic
unknown encoding name - CP1026
unknown encoding name - CP20932
false
false
true
true
false
false
#<Encoding:CP51932>
#<Encoding:stateless-ISO-2022-JP-KDDI>
code converter not found (UTF-8 to Windows-1258)
[97, 98, 99]
[224, 65]
224
code converter not found (UTF-8 to macThai)
[97, 98, 99]
[224, 65]
224
code converter not found (UTF-8 to macCentEuro)
[97, 98, 99]
[224, 65]
224
code converter not found (UTF-8 to GB1988)
[97, 98, 99]
[224, 65]
224
[2, 1, 1, 2]
[false, true, true, true, false]
[true, false, true]
[2, 2, 1]
true
2
[34112, 97]
[97, 133, 64]
[133, 64, 65]
""\x85@"" from Windows-31J to UTF-8
""\xDB"" to UTF-8 in conversion from TIS-620 to UTF-8 to UTF-16LE
""a�b""
[128, 160, 3585, 3647]
");
        }

        public void Encoding_InvalidBytes1() {
            TestOutput(@"
def t
  r = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end
  puts r.inspect
end
s = ""\xffabc""
t { s.count(""a"") }
t { s.count("""") }
t { """".count(""\xff"") }
t { ""\x80a"".force_encoding(""Windows-31J"").count(""a"") }
t { ""\xffa"".force_encoding(""BINARY"").count(""a"") }
t { s.delete(""a"") }
t { s.dup.delete!(""z"") }
t { """".delete(""\xff"") }
t { s.squeeze }
t { s.squeeze(""a"") }
t { """".squeeze(""\xff"") }
t { ""abc"".tr(""\xff"", ""b"") }
t { ""abc"".tr(""a"", ""\xff"") }
t { """".tr(""\xff"", ""a"") }
t { s.dup.upcase! }
t { s.dup.capitalize! }
t { s.upcase(:ascii) }
t { ""abc"".force_encoding(""UTF-16"").upcase }
t { ""abc"".force_encoding(""ISO-2022-JP"").downcase! }
t { ""abc"".force_encoding(""UTF-7"").casecmp?(""abc"".force_encoding(""UTF-7"")) }
t { s.gsub(""a"", ""b"") }
t { s.sub(""a"") { ""X"" } }
t { s.dup.gsub!(""b"", ""z"") }
t { s.scan(""a"") }
t { s.gsub(/a/, ""b"") }
t { Regexp.union(""a"", s) }
t { s.encode(xml: :text) }
t { ""\xffa\n"".encode(crlf_newline: true) }
t { ""\xff"".succ.bytes }
t { ""\xe3\x81"".succ.bytes }
t { ""\xffz"".succ }
t { ""\xe0"".force_encoding(""macThai"").ord }
", @"
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in Windows-31J""
1
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""""
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""""
""ArgumentError: input string invalid""
""ArgumentError: input string invalid""
""\xFFABC""
""Encoding::CompatibilityError: incompatible encoding with this operation: UTF-16""
""Encoding::CompatibilityError: incompatible encoding with this operation: ISO-2022-JP""
""Encoding::CompatibilityError: incompatible encoding with this operation: UTF-7""
""\xFFbbc""
""\xFFXbc""
""\xFFazc""
""ArgumentError: invalid byte sequence in UTF-8""
""ArgumentError: invalid byte sequence in UTF-8""
""RegexpError: invalid multibyte character: /a|\\xFFabc/""
""\xFFabc""
""\xFFa\r\n""
[1, 255]
[1, 227, 129]
""\xFFaa""
224
");
        }

        /// <summary>
        /// MRI builds the transcoders' error messages with rb_sprintf, so an UndefinedConversionError,
        /// InvalidByteSequenceError or ConverterNotFoundError raised by a conversion has a binary message;
        /// one made with a message of its own keeps that string.
        /// </summary>
        public void Encoding_ErrorMessageBinary1() {
            TestOutput(@"
ec = Encoding::Converter.new(""UTF-8"", ""US-ASCII"")
ec.primitive_convert(""\xE6\x97\xA5"".dup.force_encoding(""UTF-8""), """".b)
p ec.last_error.message.encoding
[""\xE6\x97\xA5"", ""\xFF""].each { |s| begin; s.dup.force_encoding(""UTF-8"").encode(""US-ASCII""); rescue => x; p [x.class, x.message, x.message.encoding]; end }
begin; ""\xFF"".b.encode(""UTF-8""); rescue => x; p [x.message, x.message.encoding]; end
begin; Encoding::Converter.new(""x"", ""y""); rescue => x; p [x.message, x.message.encoding]; end
p Encoding::UndefinedConversionError.new(""m"").message.encoding
p Encoding::UndefinedConversionError.new.message
", @"
#<Encoding:BINARY (ASCII-8BIT)>
[Encoding::UndefinedConversionError, ""U+65E5 from UTF-8 to US-ASCII"", #<Encoding:BINARY (ASCII-8BIT)>]
[Encoding::InvalidByteSequenceError, ""\""\\xFF\"" on UTF-8"", #<Encoding:BINARY (ASCII-8BIT)>]
[""\""\\xFF\"" from ASCII-8BIT to UTF-8"", #<Encoding:BINARY (ASCII-8BIT)>]
[""code converter not found (x to y)"", #<Encoding:BINARY (ASCII-8BIT)>]
#<Encoding:UTF-8>
""Encoding::UndefinedConversionError""
");
        }

        /// <summary>
        /// A decorator's name in Encoding::Converter#convpath (and search_convpath) is a binary string,
        /// as MRI's transcoder table holds it.
        /// </summary>
        public void Encoding_ConvPathDecoratorBinary1() {
            TestOutput(@"
p Encoding::Converter.new("""", """", universal_newline: true).convpath.map(&:encoding)
p Encoding::Converter.new("""", ""universal_newline"").convpath.map(&:encoding)
p Encoding::Converter.new([[""UTF-8"", ""EUC-JP""], ""crlf_newline""]).convpath.last.encoding
p Encoding::Converter.search_convpath(""UTF-8"", ""EUC-JP"", crlf_newline: true).last.encoding
p Encoding::Converter.new(""UTF-8"", ""UTF-16BE"", xml: :text).convpath[0].encoding
", @"
[#<Encoding:BINARY (ASCII-8BIT)>]
[#<Encoding:BINARY (ASCII-8BIT)>]
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
");
        }

        /// <summary>
        /// A module's name is a symbol's string in MRI, US-ASCII when it is ASCII, and so is the
        /// description of a singleton class; an anonymous module's "#<Class:0x...>" is a binary string.
        /// A temporary name keeps its own encoding.
        /// </summary>
        public void Module_NameEncoding1() {
            TestOutput(@"
module M; class K; end; end
p Object.name.encoding, Object.to_s.encoding, M::K.name.encoding, M::K.inspect.encoding
p Object.singleton_class.to_s.encoding, Object.new.singleton_class.to_s.encoding
p Class.new.to_s.encoding, Module.new.inspect.encoding
p [Object.name, ""a""].join.encoding, ""#{Object}"".encoding
c = Class.new
c.set_temporary_name(""fake<x>"")
p c.name.encoding
", @"
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:US-ASCII>
#<Encoding:UTF-8>
#<Encoding:UTF-8>
");
        }

        public void Encoding_Converter1() {
            TestOutput(@"
def t
  r = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end
  p r
end
ec = Encoding::Converter.new("""", """", crlf_newline: true)
t { [ec.convert(""a\nb"").encoding, ec.convpath, ec.source_encoding, ec.destination_encoding, ec.inspect] }
t { Encoding::Converter.new("""", """", universal_newline: true).convert(""a\r\nb\rc"") }
t { Encoding::Converter.new("""", """", xml: :text).convert(""<a&'\"">"") }
t { Encoding::Converter.new("""", """").inspect }
t { Encoding::Converter.new("""", """").convert(""a\xff"") }
t { Encoding::Converter.new(""UTF-8"", """", crlf_newline: true) }
t { Encoding::Converter.new("""", ""UTF-8"") }
t { Encoding::Converter.search_convpath("""", """", crlf_newline: true) }
t { Encoding::Converter.search_convpath("""", """") }
t { Encoding::Converter.new(""UTF-8"", ""EUC-JP"", crlf_newline: true, xml: :text).inspect }
ec = Encoding::Converter.new(""UTF-8"", ""EUC-JP"")
d = """".dup
t { ec.primitive_convert(""a"".dup, d) }
t { ec.convert(""b"") }
t { [ec.primitive_convert(""c"".dup, d), d] }
t { ec.finish }
ec = Encoding::Converter.new(""UTF-8"", ""Shift_JIS"")
t { [ec.convert(""あ""), ec.finish, ec.finish] }
t { ec.convert(""b"") }
", @"
[#<Encoding:BINARY (ASCII-8BIT)>, [""crlf_newline""], nil, nil, ""#<Encoding::Converter: crlf_newline>""]
""a\nb\nc""
""&lt;a&amp;'\""&gt;""
""#<Encoding::Converter: no-conversion>""
""a\xFF""
""Encoding::ConverterNotFoundError: code converter not found (UTF-8 with crlf_newline)""
""Encoding::ConverterNotFoundError: code converter not found (UTF-8)""
""Encoding::ConverterNotFoundError: code converter not found (crlf_newline)""
""Encoding::ConverterNotFoundError: code converter not found (no-conversion)""
""#<Encoding::Converter: UTF-8 to EUC-JP with crlf_newline,xml_text>""
:finished
""ArgumentError: converter already finished""
[:finished, ""a""]
""""
[""\x{82A0}"", """", """"]
""ArgumentError: converter already finished""
");
        }
        /// <summary>
        /// Undefined conversions on the first leg: ASCII-8BIT's high bytes, and the bytes a
        /// Windows/ISO code page leaves undefined; the messages that name the encodings.
        /// </summary>
        public void Encoding_Converter2() {
            TestOutput(@"
require 'ruby4'
def t
  r = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end
  p r
end
t { Encoding::Converter.new(""BINARY"", ""UTF-8"").convert(""\xff"".b) }
t { Encoding::Converter.new(""BINARY"", ""UTF-8"", undef: :replace).convert(""a\xffb"".b) }
t { ec = Encoding::Converter.new(""BINARY"", ""UTF-8""); s = ""a\xffb"".b; [ec.primitive_convert(s, d = +""""), d, s, ec.primitive_errinfo] }
t { ec = Encoding::Converter.new(""Windows-1252"", ""UTF-8""); s = ""a\x81b"".force_encoding(""Windows-1252""); [ec.primitive_convert(s, d = +""""), d, s, ec.primitive_errinfo] }
t { ""a\x81b"".force_encoding(""Windows-1252"").encode(""UTF-8"") }
t { ""\xaa"".force_encoding(""Windows-1253"").encode(""UTF-8"") }
t { ""\x80\xe9"".force_encoding(""Windows-1252"").encode(""UTF-8"") }
t { ""\u0081"".encode(""Windows-1252"") }
t { ""あ"".encode(""Windows-1252"") }
t { ""\x81"".force_encoding(""Windows-1252"").valid_encoding? }
t { ""\xff"".b.encode(""Shift_JIS"") }
t { ""a"".encode("""", crlf_newline: true) }
t { ""a"".encode(""UTF-8"", """", xml: :attr) }
t { ""a"".encode("""") }
t { Integer(""1\xFF"") }
t { Integer(""1\xFF"".b, 16) }
t { Integer(""1é\0"") }
", @"
""Encoding::UndefinedConversionError: \""\\xFF\"" from ASCII-8BIT to UTF-8""
""a�b""
[:undefined_conversion, ""a"", ""b"", [:undefined_conversion, ""ASCII-8BIT"", ""UTF-8"", ""\xFF"", """"]]
[:undefined_conversion, ""a"", ""b"", [:undefined_conversion, ""WINDOWS-1252"", ""UTF-8"", ""\x81"", """"]]
""Encoding::UndefinedConversionError: \""\\x81\"" from WINDOWS-1252 to UTF-8""
""Encoding::UndefinedConversionError: \""\\xAA\"" from WINDOWS-1253 to UTF-8""
""€é""
""Encoding::UndefinedConversionError: U+0081 from UTF-8 to WINDOWS-1252""
""Encoding::UndefinedConversionError: U+3042 from UTF-8 to WINDOWS-1252""
true
""Encoding::UndefinedConversionError: \""\\xFF\"" to UTF-8 in conversion from ASCII-8BIT to UTF-8 to Shift_JIS""
""Encoding::ConverterNotFoundError: code converter not found (UTF-8 with crlf_newline)""
""Encoding::ConverterNotFoundError: code converter not found (UTF-8 with xml_attr_content,xml_attr_quote)""
""Encoding::ConverterNotFoundError: code converter not found (UTF-8)""
""ArgumentError: invalid value for Integer(): \""1\\xFF\""""
""ArgumentError: invalid value for Integer(): \""1\\xFF\""""
""ArgumentError: invalid value for Integer(): \""1é\\u0000\""""
");
        }

        /// <summary>
        /// stateless-ISO-2022-JP transcodes its JIS X 0208 characters (0x92 and the EUC-JP bytes) by way of EUC-JP.
        /// </summary>
        public void Encoding_StatelessIso2022Jp1() {
            TestOutput(@"
def t
  r = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end
  p r
end
t { ""\x92\xa4\xa2a"".force_encoding(""stateless-ISO-2022-JP"").encode(""UTF-8"") }
t { ""あa"".encode(""stateless-ISO-2022-JP"").bytes }
t { ""\xa4\xa2"".force_encoding(""EUC-JP"").encode(""stateless-ISO-2022-JP"").bytes }
t { ""é"".encode(""stateless-ISO-2022-JP"") }
t { ""\x92\xa4"".force_encoding(""stateless-ISO-2022-JP"").encode(""UTF-8"") }
t { Encoding::Converter.search_convpath(""stateless-ISO-2022-JP"", ""UTF-8"") }
t { Encoding::Converter.new(""UTF-8"", ""stateless-ISO-2022-JP"").convert(""あ"").bytes }
t { ""あ"".encode(""stateless-ISO-2022-JP-KDDI"").bytes }
", @"
""あa""
[146, 164, 162, 97]
[146, 164, 162]
""Encoding::UndefinedConversionError: \""\\x8F\\xAB\\xB1\"" to stateless-ISO-2022-JP in conversion from UTF-8 to EUC-JP to stateless-ISO-2022-JP""
""Encoding::InvalidByteSequenceError: incomplete \""\\x92\\xA4\"" on stateless-ISO-2022-JP""
[[#<Encoding:stateless-ISO-2022-JP>, #<Encoding:EUC-JP>], [#<Encoding:EUC-JP>, #<Encoding:UTF-8>]]
[146, 164, 162]
[146, 164, 162]
");
        }



        /// <summary>
        /// UTF-16/32 strings against ASCII arguments (MRI pads with 0x20 bytes, compares bytes, refuses
        /// the rest), case mapping by encoding, broken strings in casecmp?, EUC sequences that name
        /// no character.
        /// </summary>
        public void Encoding_AsciiIncompatible1() {
            TestOutput(@"
def t
  r = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end
  p r
end
s = ""abc"".encode(""UTF-16LE"")
t { [s.center(8).bytes, s.ljust(5).bytes, s.rjust(4, ""x"".encode(""UTF-16LE"")).bytes, s.size, s.bytes] }
t { s.center(10, ""*"") }
t { s.rjust(5, ""xy"") }
t { s.ljust(1, """") }
t { ""ab"".ljust(1).equal?(""ab"") }
t { [s == ""abc"", s.eql?(""abc""), s <=> ""abc"", """".encode(""UTF-16LE"") == """"] }
t { s.chomp(""c"") }
t { (""ab\n"".encode(""UTF-16LE"")).chomp.bytes }
t { s.tr(""a"".encode(""UTF-16LE""), ""x"".encode(""UTF-16LE"")).bytes }
t { s % [] }
t { format(""%s"".encode(""UTF-32BE""), 1) }
t { [s, s].join(""-"") }
t { [""a"".force_encoding(""BINARY""), ""b"".force_encoding(""BINARY"")].join(""-"").encoding }
t { ""abc"".encode(""UTF-16LE"").succ.bytes }
t { [(0x80..0xff).map(&:chr).join.force_encoding(""KOI8-U"").upcase.bytes.uniq.size, ""\xa0"".force_encoding(""IBM852"").casecmp?(""\xb5"".force_encoding(""IBM852""))] }
t { [""\xdf\xff\xe9"".force_encoding(""ISO-8859-1"").upcase.bytes, ""\xdf\xff"".force_encoding(""Windows-1252"").upcase.bytes, ""\xdf"".force_encoding(""ISO-8859-1"").capitalize.bytes] }
t { [""\xdd"".force_encoding(""ISO-8859-9"").downcase.bytes, ""\xc0"".force_encoding(""ISO-8859-7"").upcase.bytes, ""\xd3\xd3 "".force_encoding(""ISO-8859-7"").downcase.bytes] }
t { ""aａα"".encode(""EUC-JP"").upcase.encode(""UTF-8"") }
t { ""\xff"".casecmp?(""\xff"") }
t { ""\xff"".casecmp(""\xff"") }
t { [""a\x8f\xa1\xa1\x8f\xb0\xa1b"".force_encoding(""EUC-JP"").chars.map(&:bytesize), ""\x8f\xa1\xa1"".force_encoding(""EUC-JP"").reverse.bytes] }
t { ""a\xa4\xa1\x8e\xa2\xa1\xa1b"".force_encoding(""EUC-TW"").chars.map(&:bytesize) }
", @"
[[32, 32, 97, 0, 98, 0, 99, 0, 32, 32, 32], [97, 0, 98, 0, 99, 0, 32, 32], [120, 0, 97, 0, 98, 0, 99, 0], 3, [97, 0, 98, 0, 99, 0]]
""Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8""
""Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8""
""ArgumentError: zero width padding""
false
[false, false, -1, true]
""Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8""
[97, 0, 98, 0]
[120, 0, 98, 0, 99, 0]
""Encoding::CompatibilityError: ASCII incompatible encoding: UTF-16LE""
""Encoding::CompatibilityError: ASCII incompatible encoding: UTF-32BE""
""Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8""
#<Encoding:BINARY (ASCII-8BIT)>
[97, 0, 98, 0, 100, 0]
[128, false]
[[83, 83, 255, 201], [83, 83, 159], [83, 115]]
[[105], [192], [243, 243, 32]]
""Aａα""
""ArgumentError: input string invalid""
0
[[1, 3, 3, 1], [143, 161, 161]]
[1, 2, 4, 1]
");
        }


        /// <summary>
        /// String#each_line on UTF-16: $/ and paragraph mode are transcoded, other separators checked.
        /// </summary>
        public void Encoding_AsciiIncompatibleLines1() {
            TestOutput(@"
require 'ruby4'
s = ""a\n\n\nb\r\nc"".encode(""UTF-16LE"")
p s.lines.map { |l| l.encode(""UTF-8"") }, s.lines("""").map { |l| l.encode(""UTF-8"") }
p s.lines(chomp: true).map { |l| l.encode(""UTF-8"") }, s.lines("""", chomp: true).map { |l| l.encode(""UTF-8"") }
p s.lines(""b"".encode(""UTF-16LE""), chomp: true).map { |l| l.encode(""UTF-8"") }
p((s.lines(""\n"") rescue $!), (s.each_line(""b"") { } rescue $!))
u = ""abc"".encode(""UTF-16LE"")
p u.upto(u).to_a.size
", @"
[""a\n"", ""\n"", ""\n"", ""b\r\n"", ""c""]
[""a\n\n"", ""b\r\nc""]
[""a"", """", """", ""b\r"", ""c""]
[""a"", ""b\r\nc""]
[""a\n\n\n"", ""\r\nc""]
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
1
");
        }

        /// <summary>
        /// sub/gsub on UTF-16/32 with a String replacement read the replacement as characters (its
        /// byte length overran them), and a String pattern is escaped by character, not by byte.
        /// </summary>
        public void Encoding_AsciiIncompatibleGsub1() {
            TestOutput(@"
u = ->(s) { s.encode(""UTF-16LE"") }
p u[""abcb""].gsub(u[""b""], u[""x""]).bytes, u[""abc""].sub(u[""b""], u[""\\0\\0""]).bytes
p u[""a\r\nb""].gsub(u[""\r\n""], u[""\n""]).encode(""UTF-8""), u[""x.y""].gsub(u["".""], u[""Z""]).encode(""UTF-8""), u[""x y""].sub(u["" ""], u[""_""]).encode(""UTF-8"")
p ""a.b"".encode(""UTF-32BE"").gsub(""."".encode(""UTF-32BE""), ""-"".encode(""UTF-32BE"")).encode(""UTF-8"")
p Regexp.escape(u[""a.b""]).encode(""UTF-8"")
", @"
[97, 0, 120, 0, 99, 0, 120, 0]
[97, 0, 98, 0, 98, 0, 99, 0]
""a\nb""
""xZy""
""x_y""
""a-b""
""a\\.b""
");
        }

        /// <summary>
        /// MRI's chompped_length judges a separator in its own encoding: one "\n" that is a whole
        /// character of it chomps a newline (and a CR) of the receiver's encoding, compatible or
        /// not. Any other separator has to be compatible with the receiver.
        /// </summary>
        public void Encoding_AsciiIncompatibleChomp1() {
            TestOutput(@"
require 'ruby4'
u = ->(s) { s.encode(""UTF-16LE"") }
p u[""abc\n""].chomp(""\n"").bytes, u[""abc\r\n""].chomp(""\n"").bytes, u[""abc\r""].chomp(""\n"").bytes, u[""abc""].chomp(""\n"").bytes
s = u[""a\n""]; p s.chomp!(""\n"").bytes, s.chomp!(""\n"")
p ""a\n"".encode(""UTF-32LE"").chomp(u[""\n""]).bytes, ""a\n"".force_encoding(""UTF-16LE"").chomp(""\n"").bytes
p((u[""a\n""].chomp(""\r\n"") rescue $!), (u[""a\n""].each_line(""\n"") { } rescue $!))
", @"
[97, 0, 98, 0, 99, 0]
[97, 0, 98, 0, 99, 0]
[97, 0, 98, 0, 99, 0]
[97, 0, 98, 0, 99, 0]
[97, 0]
nil
[97, 0, 0, 0]
[97, 10]
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
");
        }


        public void Io_Messages1() {
            TestOutput(@"
r, w = IO.pipe
w.write(""ab\ncd\n\nef""); w.close
p r.gets("""", nil), r.gets(nil, nil)
begin; r.seek(0, 9); rescue SystemCallError => e; puts e.class; end
begin; ""a"" * nil; rescue TypeError => e; puts e.message; end
begin; Array.new(nil); rescue TypeError => e; puts e.message; end
begin; File.open(""/nonexistent/x"", ""wb"", textmode: true); rescue ArgumentError => e; puts e.message; end
begin; File.open(""/nonexistent/x"", ""rt"", textmode: true); rescue ArgumentError => e; puts e.message; end
begin; File.open(""/nonexistent/x"", ""r"", invalid: :bogus); rescue ArgumentError => e; puts e.message; end
begin; File.open(""/nonexistent/x"", ""r"", newline: :bogus); rescue ArgumentError => e; puts e.message; end
print ""a"", nil, 1; puts
$stdout.putc(""ab""); $stdout.putc(""""); puts
begin; $stdout.putc(nil); rescue TypeError => e; puts e.message; end
", @"
""ab\ncd\n\n""
""ef""
Errno::EINVAL
no implicit conversion of nil into Integer
no implicit conversion of nil into Integer
both textmode and binmode specified
textmode specified twice
unknown value for invalid character option
unexpected value for newline option: bogus
a1
a
no implicit conversion of nil into Integer
");
        }

        public void Enumerator_Copy1() {
            TestOutput(@"
e = [1, 2].each
p e.dup.to_a, e.clone.to_a, [1, 2, 3].each_slice(2).dup.to_a
p defined?(Precision), Float.ancestors[0, 3].map(&:to_s)
$VERBOSE = nil; p $-W
$VERBOSE = false; p $-W
$VERBOSE = true; p $-W
begin; $-W = 1; rescue NameError => x; puts x.message; end
", @"
[1, 2]
[1, 2]
[[1, 2], [3]]
nil
[""Float"", ""Numeric"", ""Comparable""]
0
1
2
$-W is a read-only variable
");
        }

        public void Float_Format1() {
            TestOutput(@"
p 1e-20.round(25), 1e-20.round(30), 1e-20.round(19), 1.5.round(16), 0.1.round(20), 5e-324.round(324)
p((-1e-10).ceil(1), 1e-10.floor(1), (-1e-10).floor(1), 2.1.floor(1), 1.1.ceil(1), (-2.5).truncate(1))
p Float::MAX_10_EXP, Float::MIN_10_EXP
p '%#.0f' % 3, '%#.0f' % 10**20, '%#5.0f' % -3, '%#.0f' % 3.0
begin; '%5 5d' % 3; rescue ArgumentError => e; puts e.message; end
begin; '%.5+d' % 3; rescue ArgumentError => e; puts e.message; end
begin; '%1$1$d' % 3; rescue ArgumentError => e; puts e.message; end
begin; '%1$<a>d' % [1]; rescue ArgumentError => e; puts e.message; end
begin; '%<a>d %1$d' % { :a => 1 }; rescue ArgumentError => e; puts e.message; end
begin; '%<a>*d' % { :a => 1 }; rescue ArgumentError => e; puts e.message; end
begin; '%<a>{b}' % { :a => 1 }; rescue ArgumentError => e; puts e.message; end
begin; '%1$*d' % [5, 1]; rescue ArgumentError => e; puts e.message; end
begin; sprintf; rescue ArgumentError => e; puts e.message; end
begin; '%d' % '1'.encode('UTF-16LE'); rescue Encoding::CompatibilityError => e; puts e.message; end
begin; '%c'.force_encoding('ASCII-8BIT') % 0x3042; rescue RangeError => e; puts e.message; end
begin; '%s %s' % [""あ"", ""ÿ"".force_encoding('ASCII-8BIT')]; rescue Encoding::CompatibilityError => e; puts e.message; end
begin; Float(""½.5""); rescue ArgumentError => e; puts e.message; end
", @"
1.0e-20
1.0e-20
0.0
1.5
0.1
5.0e-324
0.0
0.0
-0.1
2.1
1.1
-2.5
308
-307
""3""
""100000000000000000000""
""   -3""
""3.""
flag after width
flag after precision
value given twice - 1$
named<a> after numbered
numbered(1) after named
unnumbered(1) mixed with named
named{b} after <a>
unnumbered(1) mixed with numbered
too few arguments
ASCII incompatible encoding: UTF-16LE
12354 out of char range
incompatible character encodings: UTF-8 and BINARY (ASCII-8BIT)
invalid value for Float(): """ + "\u00BD" + @".5""
");
        }

        public void Array_Struct_Misc1() {
            TestOutput(@"
begin; [1, 'a'].sort; rescue ArgumentError => e; puts e.message; end
begin; [nil, 1].sort; rescue ArgumentError => e; puts e.message; end
begin; [1, nil].max; rescue ArgumentError => e; puts e.message; end
begin; [2**70, 0.0/0].max; rescue ArgumentError => e; puts e.message; end
o = Object.new; def o.<=>(x); 0; end
p [o, 1].sort.size
begin; [1, 2, 3].fill; rescue ArgumentError => e; puts e.message; end
begin; [1, 2, 3].fill(0, 1, 2) { |i| i }; rescue ArgumentError => e; puts e.message; end
begin; [1, 2, 3].fill(0, 1, 2, 3); rescue ArgumentError => e; puts e.message; end
p [1, 2, 3].fill(0), [1, 2, 3].fill(9, 1), [1, 2, 3].fill(9, 1, 1), [1, 2, 3].fill(9, 1..nil), [1, 2, 3].fill { |i| i * 2 }, [1, 2, 3].fill(1) { |i| i * 2 }, [1, 2, 3].fill(1, 1) { |i| i * 2 }
begin; [1, 2].freeze.fill(0); rescue => e; puts e.class; end
begin; [1, 2, 3].combination; rescue ArgumentError => e; puts e.message; end
begin; a = [1]; a[2**31 - 1] = 1; rescue IndexError => e; puts e.message; end
begin; a = [1]; a[2**31 - 2] = 1; rescue IndexError => e; puts e.message; end
begin; (a = [1, 2, 3])[-5..nil] = 9; rescue RangeError => e; puts e.message; end
a = [1, 2, 3]; a.zip([1]) { |x| a.pop }; p a
begin; a = [1, 2].freeze; a.replace(a); rescue => e; puts e.class; end
k = Struct.new(:a); s = k.new(1)
begin; s.send(:initialize_copy, Struct.new(:a).new(2)); rescue TypeError => e; puts e.message; end
begin; s.send(:initialize_copy, 1); rescue TypeError => e; puts e.message; end
begin; s.freeze.send(:initialize, 2); rescue => e; puts e.class; end
p k.new(1).method(:a).arity, k.new(1).method(:a=).arity
r = k.new; r.a = r; puts r.inspect.sub(/0x\h+/, 'X')
", @"
comparison of Integer with String failed
comparison of NilClass with 1 failed
comparison of Integer with nil failed
comparison of Integer with NaN failed
2
wrong number of arguments (given 0, expected 1..3)
wrong number of arguments (given 3, expected 0..2)
wrong number of arguments (given 4, expected 1..3)
[0, 0, 0]
[1, 9, 9]
[1, 9, 3]
[1, 9, 9]
[0, 2, 4]
[1, 2, 4]
[1, 2, 3]
FrozenError
wrong number of arguments (given 0, expected 1)
index 2147483647 too big
index 2147483646 too big
-5.. out of range
[1]
FrozenError
initialize_copy should take same class object
initialize_copy should take same class object
FrozenError
0
1
#<struct a=#<struct #<Class:X>:...>>
");
        }

        public void Hash_Range_Misc1() {
            TestOutput(@"
h = {}.compare_by_identity; h[1.5] = 1; h[2**40] = 2; h[2**70] = 3; h[0.0/0] = 4
p h[1.5], h[2**40], h[2**70], h[0.0/0]
h = { a: 1 }
begin; h.each { h.replace({}) }; rescue RuntimeError => e; puts e.message; end
begin; h.each { h.compare_by_identity }; rescue RuntimeError => e; puts e.message; end
p((1..3).inspect.encoding, ('a'..'c').inspect.encoding, (nil..3).inspect)
r = Range.allocate; p r.send(:initialize, 1, 2), r
r = Range.allocate; r.send(:initialize_copy, 3..4); p r, r.frozen?
begin; Range.allocate.send(:initialize_copy, 1); rescue TypeError => e; puts e.message; end
p((1..3).dup.frozen?, Marshal.load(Marshal.dump(1..3)).frozen?)
rsub = Class.new(Range); Object.const_set(:RangeSubMisc1, rsub); p Marshal.load(Marshal.dump(rsub.new(1, 2))).class == rsub
p Marshal.load(""\x04\x08o:\nRange\x07:\texclF:\nbegini\x06""), Marshal.load(""\x04\x08o:\nRange\x00"")
begin; Marshal.load(""\x04\x08o:\nRange\x08:\texclF:\nbegini\x06:\x08end\""\x06a""); rescue ArgumentError => e; puts e.message; end
", @"
1
2
nil
nil
can't replace hash during iteration
compare_by_identity during iteration
#<Encoding:US-ASCII>
#<Encoding:UTF-8>
""..3""
nil
1..2
3..4
false
initialize_copy should take same class object
false
true
true
1..
nil..nil
bad value for range
");
        }

        public void Exception_Proc_Misc1() {
            TestOutput(@"
o = Object.new; def o.to_str; 'STR'; end
puts RuntimeError.new(o).message
begin; nope_epm1(); rescue NoMethodError => e; p [e.name, e.args, e.private_call?]; end
begin; nil.nope; rescue NoMethodError => e; p e.private_call?; end
begin; self.nope_epm1; rescue NoMethodError => e; p e.private_call?; end
begin; Object.new.puts; rescue NoMethodError => e; p e.private_call?; end
p NoMethodError.new('m', :n, [1], true).private_call?, NoMethodError.new('m').private_call?
begin; Marshal.dump(Object.new.singleton_class); rescue TypeError => e; puts e.message; end
begin; Marshal.load(Marshal.dump('a'), freeze: true, bogus: 1); rescue ArgumentError => e; puts e.message; end
k = Class.new(String); Object.const_set(:StrSubEpm1, k); p Marshal.load(Marshal.dump(k.new('a')), freeze: true).class == k
begin; Proc.new(1) { }; rescue ArgumentError => e; puts e.message; end
p Class.new(Proc) { def initialize(x); @x = x; end }.new(1) { }.class.superclass
1.display($stdout); puts
", @"
STR
[:nope_epm1, [], true]
false
true
false
true
false
singleton class can't be dumped
unknown keyword: :bogus
true
wrong number of arguments (given 1, expected 0)
Proc
1
");
        }

        /// <summary>
        /// A scope holds its locals in a MutableTuple, and one of more than MutableTuple.MaxSize (128) locals keeps
        /// them in nested tuples. Those were never created: the first local stored into one threw a
        /// NullReferenceException - in any scope, and in prism's pattern matching, whose temporaries are locals.
        /// </summary>
        public void ManyLocals1() {
            var code = new System.Text.StringBuilder();
            for (int i = 1; i <= 300; i++) code.Append("t" + i + " = " + i + "\n");
            code.Append("p " + SumOfLocals("t", 300) + "\n");
            code.Append("def many_locals1\n");
            for (int i = 1; i <= 300; i++) code.Append("  m" + i + " = " + i + "\n");
            // (every local is read: prism warns about one a method or a block assigns and never reads)
            code.Append("  " + SumOfLocals("m", 300) + "\nend\np many_locals1\n");
            code.Append("p [1].map { |z| ");
            for (int i = 1; i <= 300; i++) code.Append("b" + i + " = " + i + "; ");
            code.Append("z + " + SumOfLocals("b", 300) + " }\n");
            code.Append("p eval('");
            for (int i = 1; i <= 300; i++) code.Append("e" + i + " = " + i + "; ");
            code.Append(SumOfLocals("e", 300) + "')\n");

            TestOutput(code.ToString(), @"
45150
45150
[45151]
45150
");
        }

        private static string/*!*/ SumOfLocals(string/*!*/ prefix, int count) {
            var names = new string[count];
            for (int i = 0; i < count; i++) names[i] = prefix + (i + 1);
            return String.Join(" + ", names);
        }

        /// <summary>
        /// A safe navigation call (a&amp;.b) is lowered to a temporary local each, so a chain of 200 needs a scope of more
        /// than 128 locals (see ManyLocals1); the legacy parser cannot read the syntax.
        /// </summary>
        public void ManyLocals2() {
            TestOutput("p 1" + new System.Text.StringBuilder().Insert(0, "&.to_i", 200) + "\n", @"
1
");
        }

        /// <summary>
        /// prism accepts nesting up to 10000 levels deep, and a chain of calls (a.b.c...) is a tree as deep as it is
        /// long with no limit at all. prism's own parser, the bridge, IronRuby's AST transformation, the DLR's
        /// interpreter compiler and its compiled-code rewriter all recurse once or more per level, and used to take
        /// the process down with a stack overflow: each now carries on on a stack of its own (StackGuard). The code
        /// runs on a thread with the 1 MB stack of a Windows main thread, so every one of those overflowed at these
        /// depths before; lambdas and procs are made but not called, as calling them nests calls just as deep.
        /// </summary>
        public void DeepNesting1() {
            Func<string, int, string> times = (str, n) => new System.Text.StringBuilder().Insert(0, str, n).ToString();
            var code = new System.Text.StringBuilder();
            code.Append("p 1" + times(" + (1", 500) + times(")", 500) + "\n");
            code.Append("p " + times("[", 3000) + times("]", 3000) + ".flatten\n");
            code.Append("x = " + times("-> { ", 1000) + "1" + times(" }", 1000) + "\np x.lambda?\n");
            code.Append("x = " + times("proc { ", 1000) + "1" + times(" }", 1000) + "\np x.lambda?\n");
            code.Append("p 1" + times(".to_i", 5000) + "\n");
            code.Append("def deep_nesting1 = " + times("[", 1000) + times("]", 1000) + "\np deep_nesting1.flatten\n");
            code.Append("module DeepNesting1; " + times("class C; ", 1500) + "X = 1; " + times("end; ", 1500) + "end\n");
            code.Append("p DeepNesting1" + times("::C", 1500) + "::X\n");
            code.Append("p " + times("begin; ", 500) + "1" + times("; rescue; end", 500) + "\n");

            Exception error = null;
            var thread = new System.Threading.Thread(() => {
                try {
                    TestOutput(code.ToString(), @"
501
[]
true
false
1
[]
1
1
");
                } catch (Exception e) {
                    error = e;
                }
            }, 1024 * 1024);
            thread.Start();
            thread.Join();
            if (error != null) {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }

        /// <summary>
        /// Marshal.load reads a Float's text with a hand-written strtod prefix scan instead of a Regex:
        /// leading white space is skipped, and a '.' is part of the number only when a digit
        /// follows, as in MRI's ruby_strtod ("1.e5" is 1.0).
        /// </summary>
        public void Marshal_LoadFloat1() {
            TestOutput(@"
require 'ruby4'
vals = [0.0, -0.0, 1.5, -2.25, 1e20, 1e-20, 1.0 / 3, Float::INFINITY, -Float::INFINITY, 2.0**70, Float::MAX, 5e-324, 0.1]
r = Marshal.load(Marshal.dump(vals))
p r.zip(vals).all? { |a, b| a.eql?(b) }, r.map { |f| f.to_s }, Marshal.load(Marshal.dump(Float::NAN)).nan?
[""1.5"", ""+.5"", ""."", ""-"", ""1.e5"", ""1e"", ""1e+"", ""1e+3x"", ""abc"", ""  1"", ""\t-2"", ""-.e3"", ""007"", ""1_000"", "".5e-2""].each do |str|
  p [str, Marshal.load(""\x04\bf"".b + (str.bytesize + 5).chr + str)]
end
", @"
true
[""0.0"", ""-0.0"", ""1.5"", ""-2.25"", ""1.0e+20"", ""1.0e-20"", ""0.3333333333333333"", ""Infinity"", ""-Infinity"", ""1.1805916207174113e+21"", ""1.7976931348623157e+308"", ""5.0e-324"", ""0.1""]
true
[""1.5"", 1.5]
[""+.5"", 0.5]
[""."", 0.0]
[""-"", 0.0]
[""1.e5"", 1.0]
[""1e"", 1.0]
[""1e+"", 1.0]
[""1e+3x"", 1000.0]
[""abc"", 0.0]
[""  1"", 1.0]
[""\t-2"", -2.0]
[""-.e3"", 0.0]
[""007"", 7.0]
[""1_000"", 1.0]
["".5e-2"", 0.005]
");
        }

        /// <summary>
        /// A Set's instance variables of its own go in an "I" wrapper around the 'o' record that holds its table, as
        /// MRI 4.0 writes them, and an 'o' record of a Set holding anything besides "@hash" loses it, as in MRI.
        /// </summary>
        public void Marshal_SetIVars1() {
            TestOutput(@"
require 'ruby4'
s = Set[1]; s.instance_variable_set(:@x, 5)
d = Marshal.dump(s); p d
o = Marshal.load(d); p o, o.instance_variables, o.instance_variable_get(:@x)
o = Marshal.load(""\x04\bo:\bSet\a:\n@hash}\x06i\x06TF:\a@xi\n"".b); p o, o.instance_variables
class MySet < Set; end
m = MySet[2]; m.instance_variable_set(:@y, [m]); d = Marshal.dump(m); p d
o = Marshal.load(d); p o.class, o.instance_variable_get(:@y)[0].equal?(o), Marshal.dump(Set[1])
", @"
""\x04\bIo:\bSet\x06:\n@hash}\x06i\x06TF\x06:\a@xi\n""
Set[1]
[:@x]
5
Set[1]
[]
""\x04\bIo:\nMySet\x06:\n@hash}\x06i\aTF\x06:\a@y[\x06@\x00""
MySet
true
""\x04\bo:\bSet\x06:\n@hash}\x06i\x06TF""
");
        }

        /// <summary>
        /// A loaded exception is in the link table before its attributes are read, so its cause can refer
        /// back to it; a chain of causes that comes back round is an ArgumentError, as MRI's
        /// exception_loader says (CRuby's TestException#test_marshal_circular_cause).
        /// </summary>
        public void Marshal_ExceptionCircularCause1() {
            TestOutput(@"
dump = ""\x04\bo:\x11RuntimeError\b:\tmesgI\""\berr\x06:\x06ET:\abt[\x00:\ncause@\x05"".b
p((Marshal.load(dump) rescue $!))
e = (raise 'a' rescue (raise 'b' rescue $!))
f = Marshal.load(Marshal.dump([e, e.cause]))
p f, f[0].cause.equal?(f[1])
", @"
#<ArgumentError: circular causes>
[#<RuntimeError: b>, #<RuntimeError: a>]
true
");
        }

        /// <summary>
        /// MRI keeps the backtrace of a raise in "bt_locations" and Marshal writes it: as a link to "bt"
        /// while that is still the raise's, as the raise's strings once #set_backtrace replaced it, and not
        /// at all for an exception never raised or raised with a backtrace of #raise's argument. It and the
        /// cause come after the instance variables set before the raise.
        /// </summary>
        public void Marshal_ExceptionBtLocations1() {
            TestOutput(@"
require 'ruby4'
def ivars(e) = Marshal.dump(e).scan(/:[\x06-\x16]([a-z_@?]+)(.)/).map(&:join)
e = RuntimeError.new(""x""); p ivars(e)
e.set_backtrace([""a""]); p ivars(e)
begin; raise ""y""; rescue => f; end
p ivars(f)
f.set_backtrace([""b""]); p ivars(f)
p Marshal.load(Marshal.dump(f)).backtrace == [""b""]
begin; raise RuntimeError, ""z"", [""s1""]; rescue => g; end
p ivars(g), ivars(Marshal.load(Marshal.dump(g)))
begin; begin; raise ""in""; rescue; e2 = KeyError.new(""o"", receiver: 1, key: 2); e2.instance_variable_set(:@u, 1); raise e2; end; rescue => c; end
p ivars(c)
", @"
[""mesgI"", ""bt0""]
[""mesgI"", ""bt[""]
[""mesgI"", ""bt["", ""bt_locations@\a""]
[""mesgI"", ""bt["", ""bt_locations[""]
true
[""mesgI"", ""bt[""]
[""mesgI"", ""bt[""]
[""mesgI"", ""bt["", ""receiveri\x06"", ""keyi\a"", ""@ui\x06"", ""causeo:"", ""bt_locations@\v""]
");
        }

        /// <summary>
        /// An exception MRI dumped loads as MRI loads it: "bt_locations" is not an instance variable of the result, which
        /// has no Locations; a NoMethodError's message dumped as a NameError::message is its string, and NameError's name,
        /// NoMethodError's args and private_call? are the error's own again - and IronRuby writes them as MRI does. The
        /// prelude's record of an exception's Locations is not an instance variable either.
        /// </summary>
        public void Marshal_NameError1() {
            TestOutput(@"
require 'ruby4'
x = Marshal.load(""\x04\bo:\x12NoMethodError\v:\tmesgIu:\x17NameError::message#undefined method 'foo' for nil\x06:\x06EF:\abt[\x06I\""\x15-e:1:in '<main>'\x06;\bF:\tname:\bfoo:\targs[\x00:\x12private_call?T:\x11bt_locations@\a"".b)
p x.message, x.name, x.args, x.private_call?, x.backtrace, x.backtrace_locations, x.instance_variables
p Marshal.dump(NameError.new('x', :foo, receiver: 1)) == ""\x04\bo:\x0ENameError\b:\tmesgI\""\x06x\x06:\x06ET:\abt0:\tname:\bfoo"".b
p Marshal.dump(NoMethodError.new) == ""\x04\bo:\x12NoMethodError\n:\tmesg0:\abt0:\tname0:\targs0:\x12private_call?F"".b
y = Marshal.load(Marshal.dump(NoMethodError.new('x', :bar, [1, 2], true))); p y.name, y.args, y.private_call?, y.instance_variables
e = (raise 'q' rescue $!); e.backtrace_locations; p e.instance_variables, Marshal.load(Marshal.dump(e)).backtrace_locations
", @"
""undefined method 'foo' for nil""
:foo
[]
true
[""-e:1:in '<main>'""]
nil
[]
true
true
:bar
[1, 2]
true
[]
[]
nil
");
        }

        /// <summary>
        /// Marshal.load's checks on what a dump names, as MRI's r_object makes them: a constant that is not a class is a
        /// TypeError, _load is looked for first, an 'S' record needs a Struct (Range's members are begin, end, excl), and a
        /// class's instance variables are not set. The modules prepended to a singleton class, the ruby2_keywords flag
        /// of a Hash, and an array a _dump empties are dumped as MRI dumps them. The expected output is CRuby 4.0's.
        /// </summary>
        public void Marshal_LoadChecks1() {
            TestOutput(@"
require 'ruby4'
class C3; def _dump(s) = ""foo""; end
m = Marshal.dump(C3.new)
p((Marshal.load(m) rescue $!))
Object.send(:remove_const, :C3); C3 = nil
p((Marshal.load(m) rescue $!))
S1 = Struct.new(:a); s = Marshal.dump(S1.new(1))
Object.send(:remove_const, :S1); S1 = Class.new
p((Marshal.load(s) rescue $!))
p((Marshal.load(""\x04\bS:\nRange\b:\x06a0:\x06b0:\x06c0"") rescue $!))
class K; end
p((Marshal.load(""\x04\bIc\x06K\x06:\a@ai\x06"") rescue $!)); p K.instance_variables
module Mod1; end
o = Object.new; o.singleton_class.prepend(Mod1)
d = Marshal.dump(o); p d
l = Marshal.load(d); p l.singleton_class.ancestors.first(2) == [Mod1, l.singleton_class]
h = Hash.ruby2_keywords_hash({k: 1}); p Hash.ruby2_keywords_hash?(Marshal.load(Marshal.dump(h)))
a = []; x = Object.new; def x._dump(l) = ($a.clear; ""x""); $a = a; a << x << nil
p((Marshal.dump(a) rescue $!))
", @"
#<TypeError: class C3 needs to have method '_load'>
#<TypeError: C3 does not refer to class/module>
#<TypeError: class S1 not a struct>
#<TypeError: struct Range not compatible (:a for :begin)>
#<TypeError: can't override instance variable of class 'K'>
[]
""\x04\be:\tMod1e:\vObjecto;\x06\x00""
true
true
#<RuntimeError: array modified during dump>
");
        }

        /// <summary>
        /// Data.new reports a missing member before an unknown keyword, as MRI's rb_data_initialize_m does, and Data.define
        /// and Struct.new refuse only setter names (rb_is_attrset_id) as members, so `[]=` is allowed. All in the prelude.
        /// </summary>
        public void Prelude_DataStructErrors1() {
            TestOutput(@"
require 'ruby4'
D = Data.define(:a)
E = Data.define(:a, :b)
[
  -> { D.new(b: 1) }, -> { D.new(a: 1, b: 2) }, -> { D.new(b: 1, c: 2) }, -> { E.new(a: 1, c: 2) },
  -> { E.new(c: 1, d: 2) }, -> { E.new(a: 1, b: 2, c: 3) }, -> { E.new(1) }, -> { D.new(1, 2) },
  -> { E.new(1, b: 2) }, -> { D.new(1).with(b: 2, c: 3) }, -> { Data.define(1) }, -> { Data.define(:a=) },
  -> { Data.define(:[]=).members }, -> { Data.define(:x, :x) }, -> { E.new(b: 1, a: 2) },
  -> { Struct.new(:a=) }, -> { Struct.new(:b=, :a, :a) }, -> { Struct.new(:a, :a, :b=) }, -> { Struct.new(:[]=, :a?).members },
].each { |l| p((l.call rescue $!)) }
", @"
#<ArgumentError: missing keyword: :a>
#<ArgumentError: unknown keyword: :b>
#<ArgumentError: missing keyword: :a>
#<ArgumentError: missing keyword: :b>
#<ArgumentError: missing keywords: :a, :b>
#<ArgumentError: unknown keyword: :c>
#<ArgumentError: missing keyword: :b>
#<ArgumentError: wrong number of arguments (given 2, expected 0..1)>
#<ArgumentError: wrong number of arguments (given 2, expected 0)>
#<ArgumentError: unknown keywords: :b, :c>
#<TypeError: 1 is not a symbol nor a string>
#<ArgumentError: invalid data member: a=>
[:[]=]
#<ArgumentError: duplicate member: x>
#<data E a=2, b=1>
#<ArgumentError: invalid struct member: a=>
#<ArgumentError: invalid struct member: b=>
#<ArgumentError: duplicate member: a>
[:[]=, :a?]
");
        }

        /// <summary>
        /// Data and Enumerator::ArithmeticSequence have no allocator (MRI's rb_undef_alloc_func), which the prelude says with
        /// Class#__ir_undef_alloc__ rather than a singleton method allocate that singleton_methods would list. A class
        /// Data.define makes, and a subclass of one, still allocates, through Class#allocate.
        /// </summary>
        public void Prelude_DataUndefinedAllocator1() {
            TestOutput(@"
require 'ruby4'
D = Data.define(:a)
# (a test's require of ruby4 lists the prelude's __helpers__, which the prelude proper does not)
p Data.singleton_methods.sort, D.singleton_methods.sort, Enumerator::ArithmeticSequence.singleton_methods.grep_v(/\A__/).sort
p((Data.allocate rescue $!), D.allocate, (Enumerator::ArithmeticSequence.allocate rescue $!))
p D.method(:allocate).owner, Data.respond_to?(:allocate), 1.step(10, 4).to_a, (1..2).step(1).class
E = Class.new(D); p E.allocate, E.new(5)
", @"
[:define]
[:[], :inspect, :members, :new]
[:produce, :product]
#<TypeError: allocator undefined for Data>
#<data D a=nil>
#<TypeError: allocator undefined for Enumerator::ArithmeticSequence>
Class
true
[1, 5, 9]
Enumerator::ArithmeticSequence
#<data E a=nil>
#<data E a=5>
");
        }

        /// <summary>
        /// #yield_self is an alias of #then, as in MRI, so the Enumerator and Method#original_name say :then; the prelude's
        /// aliases (collect_concat, Lazy#filter/collect, select!/filter!, ENV#filter/each_pair) name the Enumerator after the
        /// name they were called by, Array#rfind shows its argument only when given one, and String#each_line and
        /// #each_grapheme_cluster answer to_enum Enumerators.
        /// </summary>
        /// <summary>
        /// The prelude names the methods a visibility call changes (Math's module functions, Process's and Fiber's hidden
        /// constants) with a splatted list: a call with more than five arguments has no precompiled dispatcher and built a
        /// rule, and with more than thirteen a delegate type, the first time each ran (~5% of `ir -e 1's instructions). The calls do what
        /// the plain ones did.
        /// </summary>
        public void Prelude_ManyNameVisibility1() {
            TestOutput(@"
require 'ruby4'
names = %i[acosh atanh erf erfc expm1 gamma ldexp lgamma log log10 log1p log2 acos asin atan atan2 cos sin tan cosh sinh tanh asinh exp cbrt sqrt hypot]
p names.all? { |m| Math.private_method_defined?(m) && Math.singleton_class.public_method_defined?(m) }
p Math.hypot(3, 4), Math.log2(8), Math.cbrt(27)
p Process.constants.grep(/SPAWN/), Fiber.constants.grep(/\AMSG_|KILL_TAG/)
", @"
true
5.0
3.0
3.0
[]
[]
");
        }

        public void Prelude_AliasNames1() {
            TestOutput(@"
require 'ruby4'
p 1.then, 1.yield_self, 1.method(:yield_self).name, 1.method(:yield_self).original_name
p Kernel.instance_method(:then) == Kernel.instance_method(:yield_self), Kernel.instance_method(:then).parameters
p [1, 2, 3].rfind, [1, 2, 3].rfind(nil), ([1, 2, 3].rfind(1, 2) rescue $!), [1, 2, 3].rfind(-> { 9 }) { false }
p (1..2).collect_concat, (1..2).flat_map
p [3].lazy.filter { 1 }, [3].lazy.find_all { 1 }, [3].lazy.select { 1 }
p [3].lazy.collect { 1 }, [3].lazy.map { 1 }, [3].lazy.collect_concat { [1] }
p [1].filter!, [1].select!, ENV.filter.inspect.end_with?(':filter>'), ENV.each_pair.inspect.end_with?(':each_pair>')
p ""ab\ncd"".each_line, ""ab\ncd"".each_line('b'), ""ab\ncd"".each_line(chomp: true).to_a, 'ab'.each_grapheme_cluster, 'ab'.each_grapheme_cluster.size
", @"
#<Enumerator: 1:then>
#<Enumerator: 1:then>
:yield_self
:then
true
[]
#<Enumerator: [1, 2, 3]:rfind>
#<Enumerator: [1, 2, 3]:rfind(nil)>
#<ArgumentError: wrong number of arguments (given 2, expected 0..1)>
9
#<Enumerator: 1..2:collect_concat>
#<Enumerator: 1..2:flat_map>
#<Enumerator::Lazy: #<Enumerator::Lazy: [3]>:filter>
#<Enumerator::Lazy: #<Enumerator::Lazy: [3]>:find_all>
#<Enumerator::Lazy: #<Enumerator::Lazy: [3]>:select>
#<Enumerator::Lazy: #<Enumerator::Lazy: [3]>:collect>
#<Enumerator::Lazy: #<Enumerator::Lazy: [3]>:map>
#<Enumerator::Lazy: #<Enumerator::Lazy: [3]>:collect_concat>
#<Enumerator: [1]:filter!>
#<Enumerator: [1]:select!>
true
true
#<Enumerator: ""ab\ncd"":each_line>
#<Enumerator: ""ab\ncd"":each_line(""b"")>
[""ab"", ""cd""]
#<Enumerator: ""ab"":each_grapheme_cluster>
2
");
        }

        /// <summary>
        /// #133: private, public and module_function without arguments set the default for the methods defined after
        /// them in the class or module body lexically around the call (MRI's cref), whatever the receiver, and from
        /// a method or block written in that body too; a `def' inside a method body is public whatever the default.
        /// IronRuby kept the default in the method scope, so it went the other way: a `def' inside the method took it
        /// (and `M.send(:module_function)' there raised "A module function cannot be defined on a class") while the
        /// body did not. A module function on a class gets both halves, with super, as in MRI. The expected output
        /// is CRuby 4.0's.
        /// </summary>
        public void Visibility_DefaultScope1() {
            TestOutput(@"
def show(m); p [m.public_instance_methods(false).sort, m.private_instance_methods(false).sort]; end
# 1: method called from module body runs `private` (no args) -> does it change the CALLER's body?
module V1; def self.f; private; end; f; def a; end; end; show V1
# 2: Module method (instance of Module) calling private with no args from module body
class Module; def my_priv(*a); private(*a); end; end
module V2; my_priv; def a; end; end; show V2
# 3: explicit receiver from the body: N.private in M's body
module N3; end
module V3; N3.send(:private); def a; end; end; show V3; show N3
# 4: inside a method body, private then def
class V4; def self.foo; private; def b; end; end; foo; def c; end; end; show V4
# 5: inside a block inside a method body, other receiver
module M5; end
class V5; def foo; 1.times { M5.send(:private); def b; end }; def c; end; end; new.foo; def d; end; end; show V5
# 6: block in class body
class V6; 1.times { private }; def a; end; end; show V6
# 7: class_eval block with private then def
class V7; end; V7.class_eval { private; def a; end }; def (V7).x; end; class V7; def b; end; end; show V7
# 8: module_function no args via send in body of other module
module N8; end; module V8; N8.send(:module_function); def a; end; end; show V8; p N8.singleton_methods
# 9: private inside method whose frame is called from body: then def in the method
module V9; def self.g; private; def h; end; end; g; def i; end; end; show V9
# 10: the #133 shape: module_function in a block in an instance method of a CLASS, then defs
module M10; end
class V10; def foo; 1.times { M10.send(:module_function) }; def yyy; end; end; new.foo; def xxx; end; end; show V10; p V10.singleton_methods(false).sort
# 11: same with private
class V11; def foo; 1.times { M10.send(:private) }; def b; end; end; new.foo; def c; end; end; show V11
# 12: super from both halves of a module function on a class
class B12; def x; :b_instance; end; def self.x; :b_singleton; end; end
class C12 < B12; M10.send(:module_function); def x; [:c, super]; end; end
p C12.x, C12.new.send(:x), C12.private_method_defined?(:x)
# 13: define_method under a module function default in a class body, and an Integer's dummy singleton
module M13; end
class K13; def self.setup; M13.send(:module_function); end; setup; define_method(:dm) { :dm }; end
p [K13.private_method_defined?(:dm), K13.respond_to?(:dm)]
p((1.instance_eval { M13.send(:module_function); def x13; end; :ok } rescue $!))
", @"
[[], [:a]]
[[:a], []]
[[], [:a]]
[[], []]
[[:b], [:c]]
[[:b, :c, :foo], [:d]]
[[], [:a]]
[[:b], [:a]]
[[], [:a]]
[]
[[:h], [:i]]
[[:foo, :yyy], [:xxx]]
[:xxx]
[[:b, :foo], [:c]]
[:c, :b_singleton]
[:c, :b_instance]
true
[true, true]
#<TypeError: can't define singleton>
", 0, 5);
        }

        /// <summary>
        /// #138: main's #public, #private and #include are private, as MRI's are (`self.include M` still works, another
        /// receiver does not). Module#initialize_copy and Class#initialize_copy copy only into the module #dup or #clone
        /// made; on a module or class that already exists they leave it as it is (a module took the other's methods,
        /// a class raised "already initialized class"), after the frozen and same-class checks. The expected output
        /// is CRuby 4.0's.
        /// </summary>
        public void Main_PrivateAndInitializeCopy1() {
            TestOutput(@"
module N; def bar; end; def self.nn; end; X = 1; end
module M; def foo; end; end
p M.send(:initialize_copy, N), M.instance_methods(false)
m = Module.new; m.send(:initialize_copy, N); p [m.instance_methods(false), m.singleton_methods, m.constants]
d = N.dup; p [d.instance_methods(false), d.singleton_methods, d.constants, d.send(:initialize_copy, Comparable).instance_methods(false)]
c = Class.new; e = Class.new { def b; end }
p((c.send(:initialize_copy, e) rescue $!).equal?(c), c.instance_methods(false), e.dup.instance_methods(false), e.clone.instance_methods(false))
p((Integer.send(:initialize_copy, String) rescue $!).inspect, (c.send(:initialize_copy, 5) rescue $!), (m.send(:initialize_copy, 5) rescue $!))
f = Module.new.freeze; p((f.send(:initialize_copy, Module.new) rescue $!.class), (f.send(:initialize_copy, 5) rescue $!.class))
g = Class.new.freeze; p((g.send(:initialize_copy, Class.new) rescue $!.class))
p singleton_class.public_instance_methods(false).sort, singleton_class.private_instance_methods(false).sort & [:include, :private, :public]
module Q; end; self.include(Q); main = self; p Object.include?(Q), (main.include(Q) rescue $!.class)
", @"
M
[:foo]
[[], [], []]
[[:bar], [:nn], [:X], [:bar]]
true
[]
[:b]
[:b]
""Integer""
#<TypeError: initialize_copy should take same class object>
#<TypeError: initialize_copy should take same class object>
FrozenError
FrozenError
FrozenError
[:inspect, :to_s]
[:include, :private, :public]
true
NoMethodError
");
        }

        /// <summary>
        /// A lookup through a module the unfinished copy of a module was mixed into, made in an initialize_copy
        /// before super, finds the outer constant: once the copy has its constants that lookup is stale, in the
        /// other module's const_get cache and at a constant site alike. The expected output is CRuby 4.0's.
        /// </summary>
        public void Module_CopyInvalidatesConstantLookups1() {
            TestOutput(@"
Y = :top
H = Module.new
mod = Module.new; mod.const_set(:Y, :copied)
def mod.initialize_copy(src)
  H.include(self)
  H.const_get(:Y)
  H.module_eval('Y')
  super
end
mod.clone
p H.const_get(:Y), H.module_eval('Y')
", @"
:copied
:copied
");
        }

        /// <summary>
        /// $stdout can be any object with a #write (#134). Kernel#puts forwards to $stdout.puts even when that is
        /// only the private Kernel#puts the object inherits (rb_f_puts calls it with rb_funcallv), and with $stdout
        /// as the receiver formats the lines itself and hands them to #write; it raised "private method 'puts'
        /// called". An object's own #puts still wins. The expected output is CRuby 4.0's.
        /// </summary>
        public void Kernel_PutsToStdoutWriter1() {
            TestOutput(@"
require 'ruby4'
class W; attr_reader :s; def initialize; @s = +''; end; def write(*x); @s << x.join; x.join.size; end; end
w = W.new
$stdout = w
puts 'foo'
puts 'a', ['b', ['c']], nil
puts
print ""bar\n""
p :sym
w.instance_eval { puts 'self' }
Kernel.puts 'k'
$stdout = STDOUT
p w.s
class P; def write(*x) = x.join.size; def puts(*a) = (STDOUT.write(""own puts #{a.inspect}\n""); nil); end
$stdout = P.new
puts 1, 2
$stdout = STDOUT
class W2; def write(*a); a.join.size; end; def equal?(o); false; end; end
$stdout = W2.new
r = (puts('x') rescue $!.class)
$stdout = STDOUT
p r
class KW; def write(*a); a.join.size; end; def puts(*a, sep: '-'); STDOUT.write(""kw #{a.inspect} #{sep}\n""); nil; end; end
$stdout = KW.new
puts(1, sep: '+')
$stdout = STDOUT
", @"
""foo\na\nb\nc\n\n\nbar\n:sym\nself\nk\n""
own puts [1, 2]
nil
kw [1] +
");
        }

        /// <summary>
        /// The prelude's helpers stay out of the core's public surface (no Integer::MAX, SPAWN_*, ERRNO_TABLE, *_without_*
        /// wrappers), the definitions removed as dead are still answered by the C# core, and sleep and the Kernel conversion
        /// functions fail with MRI's messages.
        /// </summary>
        public void Prelude_HiddenHelpers1() {
            TestOutput(@"
require 'ruby4'
p Integer.const_defined?(:MAX), Process.constants.grep(/SPAWN|NOT_IMPL|LOCKS/), Errno.constants.reject { |c| Errno.const_get(c).is_a?(Class) }
p Enumerable.constants, Fiber.constants.grep(/KILL|SCHEDULER/), GC.singleton_methods.include?(:major_count), Warning.constants
p Enumerable.public_instance_methods.grep(/without/), Kernel.public_instance_methods.grep(/without/), Range.public_instance_methods.grep(/without/), String.public_instance_methods.grep(/lines_enum/)
p(begin; Process.getrlimit(:LOCKS); rescue ArgumentError, NotImplementedError; $!; end)
p KeyError.ancestors.include?(IndexError), KeyError.new('x', receiver: 1, key: 2).key
p(({a: 1}.fetch_values(:a, :b) rescue $!))
p SystemCallError.new('x', 2).class, SystemCallError.new('x', 99999).message
p (1..3).first(2), [1, 2].all?(Integer), [1, 2].inject(:+), [1, 2].min(1), [1, 2].zip(3..4), [1, 2, 3].shift(2), Object.new.clone(freeze: false).frozen?
[-1, -0.5, -1r, '1', :a, true].each { |d| p((sleep(d) rescue $!)) }
p sleep(0), sleep(0.001r).class
o = Object.new; def o.to_hash = 1; def o.to_s = 1; def o.to_c = 1; def o.to_r = 1
[-> { Hash(o) }, -> { String(o) }, -> { Complex(o) }, -> { Rational(o) }].each { |l| p((l.call rescue $!)) }
", @"
false
[]
[]
[]
[]
false
[]
[]
[]
[]
[]
" + (Environment.OSVersion.Platform == PlatformID.Win32NT
    // CRuby on Windows has no resource limits: Process.getrlimit is rb_f_notimplement there. Its
    // NotImplementedError is a ScriptError, which a rescue modifier does not catch.
    ? "#<NotImplementedError: getrlimit() function is unimplemented on this machine>"
    : "#<ArgumentError: invalid resource name: LOCKS>") + @"
true
2
#<KeyError: key not found: :b>
Errno::ENOENT
""Unknown error 99999 - x""
[1, 2]
true
3
[1]
[[1, 3], [2, 4]]
[1, 2]
false
#<ArgumentError: time interval must not be negative>
#<ArgumentError: time interval must not be negative>
#<ArgumentError: time interval must not be negative>
#<TypeError: can't convert String into time interval>
#<TypeError: can't convert Symbol into time interval>
#<TypeError: can't convert TrueClass into time interval>
0
Integer
#<TypeError: can't convert Object to Hash (Object#to_hash gives Integer)>
#<TypeError: can't convert Object to String (Object#to_s gives Integer)>
#<TypeError: can't convert Object to Complex (Object#to_c gives Integer)>
#<TypeError: can't convert Object to Rational (Object#to_r gives Integer)>
");
        }

        /// <summary>
        /// Kernel#String asks for #to_str as MRI's rb_check_funcall does: a private or protected #to_str is called, a
        /// #method_missing of the object's own is tried when there is none, and any NoMethodError from it means "no
        /// conversion" (check_funcall_failed); a private #respond_to? of the object's own is asked too.
        /// </summary>
        public void Kernel_StringCheckFuncall1() {
            TestOutput(@"
require 'ruby4'
class PrivToStr; private def to_str = ""private to_str""; end
class ProtToStr; protected def to_str = ""protected to_str""; end
class MmOnly; def method_missing(m, *a) = m == :to_str ? ""mm to_str"" : super; end
class MmNil; def method_missing(m, *a) = m == :to_str ? nil : super; def to_s = ""to_s after nil""; end
class MmInt; def method_missing(m, *a) = m == :to_str ? 3 : super; end
class MmNoMethod; def method_missing(m, *a) = m == :to_str ? raise(NoMethodError.new(""x"", :other)) : super; def to_s = ""to_s after NoMethodError""; end
class MmArg; def method_missing(m, *a) = m == :to_str ? raise(ArgumentError, ""from method_missing"") : super; end
class PrivRespond; private def respond_to?(m, priv = false) = m == :to_str; def method_missing(m, *a) = m == :to_str ? ""asked privately"" : super; end
class NoToS; undef_method :to_s; def method_missing(m, *a) = m == :to_s ? raise(NoMethodError.new(""y"", :other)) : super; end
[PrivToStr, ProtToStr, MmOnly, MmNil, MmInt, MmNoMethod, MmArg, PrivRespond, NoToS].each do |c|
  begin
    puts String(c.new)
  rescue => e
    puts ""#{e.class}: #{e.message}""
  end
end
", @"
private to_str
protected to_str
mm to_str
to_s after nil
TypeError: can't convert MmInt to String (MmInt#to_str gives Integer)
to_s after NoMethodError
ArgumentError: from method_missing
asked privately
TypeError: can't convert NoToS into String
");
        }

        /// <summary>
        /// The state the Ruby-written core keeps in @__name__ ivars is not the object's state to Ruby, as
        /// MRI keeps it in C: a Rational's numerator, a Complex's parts, the errno tables and Process.argv0
        /// are not instance variables or constants (MRI has no Errno::ERRNO_TABLE, Process::ORIGINAL_ARGV0),
        /// and Marshal still round-trips. GC::INTERNAL_CONSTANTS and GC::OPTS exist. Enumerator#inspect
        /// shows a trailing all-Symbol Hash as keywords, as inspect_enumerator does.
        /// </summary>
        public void Prelude_HiddenState1() {
            TestOutput(@"
require 'ruby4'
r, c = Rational(3, 4), Complex(1, 2.5)
p r.instance_variables, c.instance_variables, Marshal.load(Marshal.dump(r)), Marshal.load(Marshal.dump(c)), r.inspect, r.numerator
p Errno.instance_variables, Errno.const_defined?(:ERRNO_TABLE), Errno.const_defined?(:ERRNO_CLASSES), SystemCallError.new('x', 2).class
p Process.const_defined?(:ORIGINAL_ARGV0), Process.instance_variables, Process.argv0 == Process.argv0
p GC::INTERNAL_CONSTANTS[:BASE_SLOT_SIZE], GC::INTERNAL_CONSTANTS.frozen?, GC::OPTS.include?('USE_RGENGC'), GC::OPTS.frozen?
def m(*a, **k); end
p [1].to_enum(:m, 1, x: 2, y: [3]), [1].to_enum(:m, {x: 2}), [1].to_enum(:m, 'a' => 1), [1].to_enum(:m, :'a b' => 1)
o = Object.new; o.instance_variable_set(:@a, 1)
p o.instance_variables
", @"
[]
[]
(3/4)
(1+2.5i)
""(3/4)""
3
[]
false
false
Errno::ENOENT
false
[]
true
40
true
true
true
#<Enumerator: [1]:m(1, x: 2, y: [3])>
#<Enumerator: [1]:m(x: 2)>
#<Enumerator: [1]:m({""a"" => 1})>
#<Enumerator: [1]:m(a b: 1)>
[:@a]
");
        }

        /// <summary>
        /// Only the core's own @__name__ state is hidden: the same spelling in a program (gems use @__memoized__,
        /// @__Lock__) is an ordinary instance variable, as in MRI - listed, inspected, copied, marshaled, and frozen
        /// by Ractor.make_shareable - while a Set's or a KeyError's state still is not, and a deep freeze reaches it.
        /// </summary>
        public void Prelude_HiddenState2() {
            TestOutput(@"
require 'ruby4'
class Foo; attr_reader :__c__; def initialize; @__c__ = +'s'; @a = 2; end; end
f = Foo.new
p f.instance_variables, f.instance_variable_get(:@__c__), f.instance_variable_defined?(:@__c__), f.inspect.include?('@__c__')
p f.dup.__c__, Marshal.load(Marshal.dump(f)).__c__, Marshal.dump(f).include?('@__c__')
p Ractor.make_shareable(Foo.new).__c__.frozen?
o = Object.new; o.instance_variable_set(:@__x__, 1); p o.instance_variables, o.remove_instance_variable(:@__x__), o.instance_variables
s = Set[+'a']; s.each { s.dup.each {} }
p s.instance_variables, s.dup.instance_variables, s, Marshal.dump(s) == Marshal.dump(Set['a'])
Ractor.make_shareable(s); p s.frozen?, s.first.frozen?
k = KeyError.new('x', receiver: 1, key: 2); p k.instance_variables, k.receiver, k.key
p Errno.instance_variables, Process.instance_variables, Random.instance_variables, Random.new(3) == Random.new(3)
", @"
[:@__c__, :@a]
""s""
true
true
""s""
""s""
true
true
[:@__x__]
1
[]
[]
[]
Set[""a""]
true
true
true
[]
1
2
[]
[]
[]
true
");
        }

        /// <summary>
        /// A SyntaxError's message starts with the file and line, as MRI's does, whichever of load, require or
        /// eval parsed the code; the report of one that a method raised names that method's caller, as for any
        /// other error, and says the location once. An error found reading a file (an unknown magic-comment
        /// encoding) has no parser frame in its backtrace.
        /// </summary>
        public void SyntaxError_MessageLocation1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  bad = File.join(d, 'bad.rb')
  File.write(bad, ""x = 1\n"" * 49 + ""x = )\n"")
  begin; load bad; rescue SyntaxError => e; p e.message.start_with?(""#{bad}:50: ""), e.path == bad; end
  File.binwrite(bad, ""# encoding: bogus\np 1\n"")
  begin; load bad; rescue ArgumentError => e; p e.message == ""#{bad}:1: unknown or invalid encoding in the magic comment\n> 1 | # encoding: bogus\n    |             ^~~~~\n  2 | p 1\n"", e.backtrace.grep(/Parse/); end
end
begin; eval(""# coding: foo\n"", nil, 'm.rb', 3); rescue ArgumentError => e; p e.message; end
begin; eval(""1\n1 +"", nil, 'q.rb', 3); rescue SyntaxError => e; p e.message, e.path; end
begin; eval(""1 +"", nil, 'z.rb', -5); rescue SyntaxError => e; p e.message; end
", @"
true
true
true
[]
""m.rb:3: unknown or invalid encoding in the magic comment\n> 3 | # coding: foo\n    |           ^~~\n""
""q.rb:4: syntax errors found\n  3 | 1\n> 4 | 1 +\n    |    ^ unexpected end-of-input, assuming it is closing the parent top level context\n    |    ^ unexpected end-of-input; expected an expression after the operator\n""
""q.rb""
""z.rb:-5: syntax errors found\n> -5 | 1 +\n     |    ^ unexpected end-of-input, assuming it is closing the parent top level context\n     |    ^ unexpected end-of-input; expected an expression after the operator\n""
");
            try {
                Engine.Execute("def syntax_error_location1; eval('x = )', nil, 'q.rb', 3); end; syntax_error_location1");
                Assert(false);
            } catch (SyntaxError e) {
                string report = Context.FormatException(e);
                // MRI's report: prism's picture of the errors follows the first line
                Assert(report.Replace("\r\n", "\n").Contains("in 'Kernel#eval': q.rb:3: syntax errors found (SyntaxError)\n> 3 | x = )\n    |   ^ expected an expression after `=`\n"));
                Assert(!report.Contains("q.rb:3: q.rb:3:"));
            }
        }

        /// <summary>
        /// Integer.sqrt, #pow, #digits and #fdiv are C# (Integer.cs, ClrInteger.cs) rather than the
        /// prelude's Ruby: the same answers, with MRI's checks in MRI's order - #pow(b, 1) is 0, a
        /// non-Integer exponent is "unless a 1st argument is integer", #digits refuses a negative
        /// receiver before it converts the radix. Fixnum ** Fixnum is computed in a long while it
        /// fits, and #pow does not call a redefined **, as in MRI. Also Range#size, Integer#[],
        /// Kernel#Integer and #Float on their fast paths.
        /// </summary>
        public void Integer_SqrtPowDigits1() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
o = Object.new; def o.to_int = 17
[0, 1, 3, 4, 24, 25, 2**31 - 1, 2**52 - 1, 2**52, 2**62 - 1, 2**62, 10**40 - 1, 10**40, (2**64 + 1)**2 - 1, -1, -(2**70), 16.99, nil, ""4""].each { |n| show(""sqrt #{n.inspect}"") { Integer.sqrt(n) } }
show(""sqrt to_int"") { Integer.sqrt(o) }
show(""sqrt sweep"") { (0..3000).all? { |i| r = Integer.sqrt(i); r * r <= i && (r + 1)**2 > i } }
[[3, 1000, 97], [-3, 3, 7], [3, 3, -7], [-3, 3, -7], [5, 0, 1], [5, 0, -1], [2**70, 2**70, 10**9 + 7], [12, 3, 2**80], [3, -1, 7], [3, 2, 0], [3, 2, 2.0], [3, 2.0, 7], [3, nil, 7]].each { |a, b, m| show(""pow #{[a, b, m].inspect}"") { a.pow(b, m) } }
[[2, 10], [2, -1], [2, 0.5], [3, 39], [3, 41], [-2, 63], [-2, 64], [46341, 2], [0, -1]].each { |a, b| show(""pow1 #{[a, b].inspect}"") { a.pow(b) } }
[[0], [5], [123456789], [2**70], [-1], [255, 16], [255, 256], [10, 10**20], [3**50, 2**64], [1, 0], [1, 1], [1, -2], [1, 2.9], [1, nil], [-1, nil], [0, 2**64]].each { |a, *b| show(""digits #{[a, *b].inspect}"") { a.digits(*b) } }
[[10, 3], [10, 3.0], [1, 0], [-1, 0], [0, 0], [2**70, 3], [2**1100, 2**1000], [10, Rational(1, 3)], [2**53 + 1, 1]].each { |a, b| show(""fdiv #{[a, b].inspect}"") { a.fdiv(b) } }
[[1, 1000, false], [1, 1000, true], [5, 1, false], [5, 5, true], [-(2**70), 2**70, false]].each { |a, b, x| show(""size #{[a, b, x].inspect}"") { Range.new(a, b, x).size } }
show(""size float"") { (1..3.5).size }
[[12345, 3], [-1, 100], [5, -1], [2**70, 70], [5, 2**70], [-5, 2**70], [12345, 3.9], [12345, nil], [5, 0..2], [5, 1, 2]].each { |a, *b| show(""bit #{[a, *b].inspect}"") { a[*b] } }
[15, 2**70, 1.9, ""15"", nil, Float::NAN].each { |v| show(""Integer(#{v.inspect})"") { Integer(v) } }
[15, 2**70, 1.5, Float::NAN, ""1.5"", nil].each { |v| show(""Float(#{v.inspect})"") { Float(v) } }
show(""Integer base"") { Integer(15, 8) }
show(""redefined **"") { class Integer; alias __t_pow **; def **(x) = 42; end; r = 3.pow(2); class Integer; alias ** __t_pow; remove_method :__t_pow; end; [r, 3.pow(2)] }
", @"
sqrt 0: 0
sqrt 1: 1
sqrt 3: 1
sqrt 4: 2
sqrt 24: 4
sqrt 25: 5
sqrt 2147483647: 46340
sqrt 4503599627370495: 67108863
sqrt 4503599627370496: 67108864
sqrt 4611686018427387903: 2147483647
sqrt 4611686018427387904: 2147483648
sqrt 9999999999999999999999999999999999999999: 99999999999999999999
sqrt 10000000000000000000000000000000000000000: 100000000000000000000
sqrt 340282366920938463500268095579187314688: 18446744073709551616
sqrt -1: ""Math::DomainError: Numerical argument is out of domain - \""isqrt\""""
sqrt -1180591620717411303424: ""Math::DomainError: Numerical argument is out of domain - \""isqrt\""""
sqrt 16.99: 4
sqrt nil: ""TypeError: no implicit conversion of nil into Integer""
sqrt ""4"": ""TypeError: no implicit conversion of String into Integer""
sqrt to_int: 4
sqrt sweep: true
pow [3, 1000, 97]: 36
pow [-3, 3, 7]: 1
pow [3, 3, -7]: -1
pow [-3, 3, -7]: -6
pow [5, 0, 1]: 0
pow [5, 0, -1]: 0
pow [1180591620717411303424, 1180591620717411303424, 1000000007]: 295837643
pow [12, 3, 1208925819614629174706176]: 1728
pow [3, -1, 7]: ""RangeError: Integer#pow() 1st argument cannot be negative when 2nd argument specified""
pow [3, 2, 0]: ""ZeroDivisionError: divided by 0""
pow [3, 2, 2.0]: ""TypeError: Integer#pow() 2nd argument not allowed unless all arguments are integers""
pow [3, 2.0, 7]: ""TypeError: Integer#pow() 2nd argument not allowed unless a 1st argument is integer""
pow [3, nil, 7]: ""TypeError: Integer#pow() 2nd argument not allowed unless a 1st argument is integer""
pow1 [2, 10]: 1024
pow1 [2, -1]: (1/2)
pow1 [2, 0.5]: 1.4142135623730951
pow1 [3, 39]: 4052555153018976267
pow1 [3, 41]: 36472996377170786403
pow1 [-2, 63]: -9223372036854775808
pow1 [-2, 64]: 18446744073709551616
pow1 [46341, 2]: 2147488281
pow1 [0, -1]: ""ZeroDivisionError: divided by 0""
digits [0]: [0]
digits [5]: [5]
digits [123456789]: [9, 8, 7, 6, 5, 4, 3, 2, 1]
digits [1180591620717411303424]: [4, 2, 4, 3, 0, 3, 1, 1, 4, 7, 1, 7, 0, 2, 6, 1, 9, 5, 0, 8, 1, 1]
digits [-1]: ""Math::DomainError: out of domain""
digits [255, 16]: [15, 15]
digits [255, 256]: [255]
digits [10, 100000000000000000000]: [10]
digits [717897987691852588770249, 18446744073709551616]: [6048575297968530377, 38917]
digits [1, 0]: ""ArgumentError: invalid radix 0""
digits [1, 1]: ""ArgumentError: invalid radix 1""
digits [1, -2]: ""ArgumentError: negative radix""
digits [1, 2.9]: [1]
digits [1, nil]: ""TypeError: no implicit conversion of nil into Integer""
digits [-1, nil]: ""Math::DomainError: out of domain""
digits [0, 18446744073709551616]: [0]
fdiv [10, 3]: 3.3333333333333335
fdiv [10, 3.0]: 3.3333333333333335
fdiv [1, 0]: Infinity
fdiv [-1, 0]: -Infinity
fdiv [0, 0]: NaN
fdiv [1180591620717411303424, 3]: 3.935305402391371e+20
fdiv [13582985290493858492773514283592667786034938469317445497485196697278130927542418487205392083207560592298578262953847383475038725543234929971155548342800628721885763499406390331782864144164680730766837160526223176512798435772129956553355286032203080380775759732320198985094884004069116123084147875437183658467465148948790552744165376, 10715086071862673209484250490600018105614048117055336074437503883703510511249361224931983788156958581275946729175531468251871452856923140435984577574698574803934567774824230985421074605062371141877954182153046474983581941267398767559165543946077062914571196477686542167660429831652624386837205668069376]: 1.2676506002282294e+30
fdiv [10, (1/3)]: 30.0
fdiv [9007199254740993, 1]: 9.007199254740992e+15
size [1, 1000, false]: 1000
size [1, 1000, true]: 999
size [5, 1, false]: 0
size [5, 5, true]: 0
size [-1180591620717411303424, 1180591620717411303424, false]: 2361183241434822606849
size float: 3
bit [12345, 3]: 1
bit [-1, 100]: 1
bit [5, -1]: 0
bit [1180591620717411303424, 70]: 1
bit [5, 1180591620717411303424]: 0
bit [-5, 1180591620717411303424]: 1
bit [12345, 3.9]: 1
bit [12345, nil]: ""TypeError: no implicit conversion of nil into Integer""
bit [5, 0..2]: 5
bit [5, 1, 2]: 2
Integer(15): 15
Integer(1180591620717411303424): 1180591620717411303424
Integer(1.9): 1
Integer(""15""): 15
Integer(nil): ""TypeError: can't convert nil into Integer""
Integer(NaN): ""FloatDomainError: NaN""
Float(15): 15.0
Float(1180591620717411303424): 1.1805916207174113e+21
Float(1.5): 1.5
Float(NaN): NaN
Float(""1.5""): 1.5
Float(nil): ""TypeError: can't convert nil into Float""
Integer base: ""ArgumentError: base specified for non string value""
redefined **: [9, 9]
", 0, 1);
        }

        /// <summary>
        /// Digest::Base streams input past 64 KB into an IncrementalHash: #update no longer keeps all
        /// of it, a no-argument #digest reads the current hash without copying the object, #dup and
        /// #clone carry the state across, and chunks in different encodings can be mixed (they were
        /// an Encoding::CompatibilityError). #update(nil) is a TypeError, as in MRI.
        /// </summary>
        public void Digest_Incremental1() {
            TestOutput(@"
require 'ruby4'
require 'digest'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
show(""one"") { [Digest::SHA256.hexdigest(""abc""), Digest::MD5.hexdigest(""abc""), Digest::SHA1.hexdigest(""abc""), Digest::SHA384.hexdigest(""abc"")[0, 16], Digest::SHA512.hexdigest("""")[0, 16]] }
show(""stream"") { d = Digest::SHA256.new; 300.times { |i| d << ""x"" * i }; [d.hexdigest, Digest::SHA256.hexdigest((0...300).map { |i| ""x"" * i }.join)] }
show(""digest each"") { d = Digest::MD5.new; (1..5).map { |i| d.update(""ab"" * 20000); d.hexdigest == Digest::MD5.hexdigest(""ab"" * 20000 * i) } }
show(""dup"") { d = Digest::SHA256.new; d << ""a"" * 70_000; e = d.dup; e << ""b""; d << ""c""; [d.hexdigest == Digest::SHA256.hexdigest(""a"" * 70_000 + ""c""), e.hexdigest == Digest::SHA256.hexdigest(""a"" * 70_000 + ""b"")] }
show(""clone small"") { d = Digest::SHA256.new; d << ""a""; e = d.clone; e << ""b""; [d.hexdigest[0, 8], e.hexdigest[0, 8]] }
show(""digest!"") { d = Digest::SHA256.new; d << ""a"" * 70_000; x = d.hexdigest!; [x == Digest::SHA256.hexdigest(""a"" * 70_000), d.hexdigest == Digest::SHA256.hexdigest("""")] }
show(""digest(str)"") { d = Digest::SHA256.new; d << ""q"" * 70_000; [d.hexdigest(""abc"")[0, 8], d.hexdigest[0, 8]] }
show(""reset"") { d = Digest::MD5.new; d << ""x"" * 70_000; d.reset; d << ""abc""; d.hexdigest }
show(""update nil"") { Digest::MD5.new.update(nil) }
show(""update int"") { Digest::MD5.new.update(1) }
show(""mixed encodings"") { d = Digest::SHA256.new; d << ""é""; d << ""\xFF"".b; d.hexdigest[0, 8] }
show(""sha2"") { d = Digest::SHA2.new(512); d << ""x"" * 70_000; e = d.dup; e << ""y""; [d.hexdigest[0, 16], e.hexdigest[0, 16]] }
show(""finish override"") { c = Class.new(Digest::SHA256) { def finish; ""F"" + super; end }; d = c.new; d << ""a""; d.digest[0, 1] }
show(""base64"") { Digest::SHA256.base64digest(""abc"") }
", @"
one: [""ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"", ""900150983cd24fb0d6963f7d28e17f72"", ""a9993e364706816aba3e25717850c26c9cd0d89d"", ""cb00753f45a35e8b"", ""cf83e1357eefb8bd""]
stream: [""5732865d0cf87f5bd597718d7860a430edb1d0ed95a3a34880a44b932659fc4e"", ""5732865d0cf87f5bd597718d7860a430edb1d0ed95a3a34880a44b932659fc4e""]
digest each: [true, true, true, true, true]
dup: [true, true]
clone small: [""ca978112"", ""fb8e20fc""]
digest!: [true, true]
digest(str): [""ba7816bf"", ""e3b0c442""]
reset: ""900150983cd24fb0d6963f7d28e17f72""
update nil: ""TypeError: no implicit conversion of nil into String""
update int: ""TypeError: no implicit conversion of Integer into String""
mixed encodings: ""e6c36aed""
sha2: [""2e61d78ffedeca82"", ""2c11a4729a94b9e6""]
finish override: ""F""
base64: ""ungWv48Bz+pBQUDeXa4iI7ADYaOWF3qctBD/YfIAFa0=""
");
        }

        /// <summary>
        /// Digest::Instance#digest, #digest! and Digest::Class.digest hand back whatever #finish answers,
        /// as MRI does; the hexdigest forms run it through to_str, so a non-String is a TypeError rather
        /// than the InvalidCastException a cast to MutableString used to throw.
        /// </summary>
        public void Digest_NonStringResult1() {
            TestOutput(@"
require 'ruby4'
require 'digest'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
c = Class.new(Digest::Class) { def update(s); self; end; def finish; :sym; end; def reset; self; end }
show(""digest"") { [c.new.digest, c.new.digest(""x""), c.new.digest!, c.digest(""x"")] }
show(""hexdigest"") { c.new.hexdigest }
show(""hexdigest(str)"") { c.new.hexdigest(""x"") }
show(""hexdigest!"") { c.new.hexdigest! }
show(""Class.hexdigest"") { c.hexdigest(""x"") }
n = Class.new(c) { def finish; nil; end }
show(""nil finish"") { [n.new.digest, n.hexdigest(""x"")] }
s = Class.new(c) { def finish; o = Object.new; def o.to_str; ""\x01\xFF"".b; end; o; end }
show(""to_str finish"") { [s.new.hexdigest, s.hexdigest(""x""), s.new.hexdigest!] }
", @"
digest: [:sym, :sym, :sym, :sym]
hexdigest: ""TypeError: no implicit conversion of Symbol into String""
hexdigest(str): ""TypeError: no implicit conversion of Symbol into String""
hexdigest!: ""TypeError: no implicit conversion of Symbol into String""
Class.hexdigest: ""TypeError: no implicit conversion of Symbol into String""
nil finish: ""TypeError: no implicit conversion of nil into String""
to_str finish: [""01ff"", ""01ff"", ""01ff""]
");
        }

        /// <summary>
        /// .NET's EUC-KR table (code page 51949) reads the lead bytes 0xAD-0xAF and 0xFE alone, as private
        /// use characters, so 0xAD 0xAD - one unassigned character to Ruby - decoded as two that did not
        /// encode back: #chars, #length and #inspect threw EncoderFallbackException, and transcoding dropped
        /// the bytes. Expected output is CRuby 4.0's.
        /// </summary>
        public void Encoding_EucKrTableGaps1() {
            TestOutput(@"
require 'ruby4'
require 'stringio'
def show(l); v = begin; yield; rescue => e; ""#{e.class}""; end; puts ""#{l}: #{v.inspect}""; end
[""\xAD\xAD"", ""\xB0\xA1\xAD\xAE"", ""A\xFE\xFEB"", ""\xAF\xA1\xFF""].each do |raw|
  s = raw.b.force_encoding(""EUC-KR"")
  show(s.bytes.map { |b| ""%02X"" % b }.join) do
    io = StringIO.new(s.dup)
    getc = []
    while (c = io.getc); getc << c.bytesize; end
    [s.valid_encoding?, s.length, s.chars.map(&:bytesize), s.each_char.map(&:valid_encoding?), getc, s.scrub(""?"").bytes, s.reverse.bytes, s.inspect]
  end
end
show(""transcode"") { ""\xAD\xAD"".force_encoding(""EUC-KR"").encode(""UTF-8"") }
show(""transcode replace"") { ""\xB0\xA1\xAD\xAD"".force_encoding(""EUC-KR"").encode(""UTF-8"", undef: :replace) }
show(""private use"") { """".encode(""EUC-KR"") }
show(""hangul"") { ""가"".encode(""EUC-KR"").bytes }
", @"
ADAD: [true, 1, [2], [true], [2], [173, 173], [173, 173], ""\""\\x{ADAD}\""""]
B0A1ADAE: [true, 2, [2, 2], [true, true], [2, 2], [176, 161, 173, 174], [173, 174, 176, 161], ""\""\\x{B0A1}\\x{ADAE}\""""]
41FEFE42: [true, 3, [1, 2, 1], [true, true, true], [1, 2, 1], [65, 254, 254, 66], [66, 254, 254, 65], ""\""A\\x{FEFE}B\""""]
AFA1FF: [false, 2, [2, 1], [true, false], [2, 1], [175, 161, 63], [255, 175, 161], ""\""\\x{AFA1}\\xFF\""""]
transcode: ""Encoding::UndefinedConversionError""
transcode replace: ""가�""
private use: ""Encoding::UndefinedConversionError""
hangul: [176, 161]
");
        }

        /// <summary>
        /// StringIO#getc measures a character the way CRuby does (rb_enc_mbclen): an invalid byte is one
        /// character, a truncated sequence is cut at its first bad byte, a UTF-16 lone surrogate is one code
        /// unit. The old Ruby wrapper swallowed up to four bad bytes into one "character" and then dropped
        /// the fifth (#92). Expected output is CRuby 4.0's.
        /// </summary>
        public void StringIO_GetcInvalidBytes1() {
            TestOutput(@"
require 'ruby4'
require 'stringio'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
def all_getc(io); r = []; while (c = io.getc); r << c; end; r; end
show(""invalid utf-8"") { s = StringIO.new(""\xFFabcdef""); [s.getc, s.getc, s.pos] }
show(""truncated utf-8"") { s = StringIO.new(""\xE3\x81abc""); [s.getc, s.getc, s.getc, s.pos] }
show(""utf-8 mix"") { all_getc(StringIO.new(""aé\xC3あ\xF0\x9F\x98\x80\xF0\x9Fz"")) }
show(""bad lead bytes"") { all_getc(StringIO.new(""\x80\xBF\xC0\xC1\xF5\xFF"")) }
show(""utf-16le lone surrogate"") { all_getc(StringIO.new(""\x00\xD8a\x00\x3D\xD8\x00\xDEb"".force_encoding(""UTF-16LE""))).map(&:bytes) }
show(""utf-16le odd byte"") { all_getc(StringIO.new(""a\x00b"".force_encoding(""UTF-16LE""))).map(&:bytes) }
show(""shift_jis"") { all_getc(StringIO.new(""\x82\xA0\x82\x7F\xA1\x81"".force_encoding(""Shift_JIS""))).map(&:bytes) }
show(""euc-jp"") { all_getc(StringIO.new(""\xA4\xA2\x8F\xA1\xA1\x8F\xA1A\xFF"".force_encoding(""EUC-JP""))).map(&:bytes) }
show(""big5"") { all_getc(StringIO.new(""\xA4\x40\xA4\x30\x81\x40\xFE"".force_encoding(""Big5""))).map(&:bytes) }
show(""binary"") { all_getc(StringIO.new(""\xFF\xE3\x81"".b)).map(&:bytes) }
show(""each_char"") { StringIO.new(""\xE3\x81\x82\xE3x"").each_char.to_a }
show(""readchar"") { s = StringIO.new(""\xFFa""); [s.readchar, s.readchar, (s.readchar rescue $!.class)] }
show(""getbyte/readbyte"") { s = StringIO.new(""\xFFa""); [s.getbyte, s.readbyte, s.getbyte, (s.readbyte rescue $!.class)] }
show(""ungetc"") { s = StringIO.new(""\xFFa""); c = s.getc; s.ungetc(c); [s.getc, s.getc, s.pos] }
show(""set_encoding"") { s = StringIO.new(""\xA4\xA2\xFF"".b); s.set_encoding(""EUC-JP""); all_getc(s).map(&:bytes) }
show(""frozen"") { s = StringIO.new(""\xFFé"".freeze); [s.getc, s.getc, s.getc] }
show(""closed"") { s = StringIO.new(""a""); s.close_read; s.getc }
", @"
invalid utf-8: [""\xFF"", ""a"", 2]
truncated utf-8: [""\xE3"", ""\x81"", ""a"", 3]
utf-8 mix: [""a"", ""é"", ""\xC3"", ""あ"", ""😀"", ""\xF0"", ""\x9F"", ""z""]
bad lead bytes: [""\x80"", ""\xBF"", ""\xC0"", ""\xC1"", ""\xF5"", ""\xFF""]
utf-16le lone surrogate: [[0, 216], [97, 0], [61, 216, 0, 222], [98]]
utf-16le odd byte: [[97, 0], [98]]
shift_jis: [[130, 160], [130], [127], [161], [129]]
euc-jp: [[164, 162], [143, 161, 161], [143], [161], [65], [255]]
big5: [[164, 64], [164], [48], [129], [64], [254]]
binary: [[255], [227], [129]]
each_char: [""あ"", ""\xE3"", ""x""]
readchar: [""\xFF"", ""a"", EOFError]
getbyte/readbyte: [255, 97, nil, EOFError]
ungetc: [""\xFF"", ""a"", 2]
set_encoding: [[164, 162], [255]]
frozen: [""\xFF"", ""é"", nil]
closed: ""IOError: not opened for reading""
");
        }

        /// <summary>
        /// The built-in Digest algorithms hash in one shot with HashData (#92) rather than through a
        /// HashAlgorithm instance: class and instance digests, lengths, base64, the bang forms, reset, dup,
        /// ==, file, hexencode and a Ruby subclass. Expected output is CRuby 4.0's.
        /// </summary>
        public void Digest_OneShot1() {
            TestOutput(@"
require 'ruby4'
require 'digest'
require 'tmpdir'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
algs = [Digest::MD5, Digest::SHA1, Digest::SHA256, Digest::SHA384, Digest::SHA512]
algs.each do |a|
  n = a.name.split(""::"").last
  show(""#{n} hex"") { [a.hexdigest(""""), a.hexdigest(""abc"")[0, 24]] }
  show(""#{n} sizes"") { d = a.new; [d.digest_length, d.block_length, d.length, d.size, a.digest(""abc"").bytesize, a.digest(""abc"").encoding.to_s] }
  show(""#{n} base64"") { a.base64digest(""abc"")[0, 20] }
  show(""#{n} instance"") { d = a.new; d << ""a""; d.update(""bc""); [d.hexdigest == a.hexdigest(""abc""), d.to_s == d.hexdigest, d.hexdigest!.size, d.hexdigest == a.hexdigest(""""), d.digest!.bytesize] }
end
show(""== string"") { d = Digest::SHA256.new << ""abc""; [d == Digest::SHA256.hexdigest(""abc""), d == Digest::SHA256.new.update(""abc""), d == ""x"", d == Digest::SHA1.new.update(""abc"")] }
show(""dup"") { d = Digest::MD5.new << ""ab""; e = d.dup; e << ""c""; [d.hexdigest, e.hexdigest] }
show(""reset"") { d = Digest::SHA1.new << ""zzz""; d.reset; d.hexdigest }
show(""file"") { path = File.join(Dir.tmpdir, ""ir-digest-#{$$}.txt"");File.binwrite(path, ""abc""); begin; [Digest::SHA256.file(path).hexdigest[0, 16], Digest::MD5.new.file(path).hexdigest]; ensure; File.delete(path); end }
show(""hexencode"") { Digest.hexencode(""\x00\x7f\xff"".b) }
show(""binary input"") { Digest::MD5.hexdigest(""\xFF\xFE"".b) }
show(""utf-8 input"") { Digest::SHA1.hexdigest(""é"") }
show(""subclass"") { c = Class.new(Digest::SHA256); [c.hexdigest(""abc"")[0, 8], c.new.update(""abc"").hexdigest[0, 8], c.new.class.superclass == Digest::SHA256] }
show(""inspect"") { (Digest::MD5.new << ""a"").inspect }
", @"
MD5 hex: [""d41d8cd98f00b204e9800998ecf8427e"", ""900150983cd24fb0d6963f7d""]
MD5 sizes: [16, 64, 16, 16, 16, ""ASCII-8BIT""]
MD5 base64: ""kAFQmDzST7DWlj99KOF/""
MD5 instance: [true, true, 32, true, 16]
SHA1 hex: [""da39a3ee5e6b4b0d3255bfef95601890afd80709"", ""a9993e364706816aba3e2571""]
SHA1 sizes: [20, 64, 20, 20, 20, ""ASCII-8BIT""]
SHA1 base64: ""qZk+NkcGgWq6PiVxeFDC""
SHA1 instance: [true, true, 40, true, 20]
SHA256 hex: [""e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"", ""ba7816bf8f01cfea414140de""]
SHA256 sizes: [32, 64, 32, 32, 32, ""ASCII-8BIT""]
SHA256 base64: ""ungWv48Bz+pBQUDeXa4i""
SHA256 instance: [true, true, 64, true, 32]
SHA384 hex: [""38b060a751ac96384cd9327eb1b1e36a21fdb71114be07434c0cc7bf63f6e1da274edebfe76f65fbd51ad2f14898b95b"", ""cb00753f45a35e8bb5a03d69""]
SHA384 sizes: [48, 128, 48, 48, 48, ""ASCII-8BIT""]
SHA384 base64: ""ywB1P0WjXou1oD1pmsZQ""
SHA384 instance: [true, true, 96, true, 48]
SHA512 hex: [""cf83e1357eefb8bdf1542850d66d8007d620e4050b5715dc83f4a921d36ce9ce47d0d13c5d85f2b0ff8318d2877eec2f63b931bd47417a81a538327af927da3e"", ""ddaf35a193617abacc417349""]
SHA512 sizes: [64, 128, 64, 64, 64, ""ASCII-8BIT""]
SHA512 base64: ""3a81oZNherrMQXNJriBB""
SHA512 instance: [true, true, 128, true, 64]
== string: [true, true, false, false]
dup: [""187ef4436122d1cc2f40dc2b92f0eba0"", ""900150983cd24fb0d6963f7d28e17f72""]
reset: ""da39a3ee5e6b4b0d3255bfef95601890afd80709""
file: [""ba7816bf8f01cfea"", ""900150983cd24fb0d6963f7d28e17f72""]
hexencode: ""007fff""
binary input: ""f3b25701fe362ec84616a93a45ce9998""
utf-8 input: ""bf15be717ac1b080b4f1c456692825891ff5073d""
subclass: [""ba7816bf"", ""ba7816bf"", true]
inspect: ""#<Digest::MD5: 0cc175b9c0f1b6a831c399e269772661>""
");
        }

        /// <summary>
        /// Character boundaries in the multibyte encodings follow MRI's enc/*.c tables (#89; EUC-KR's
        /// lead bytes that .NET reads alone are Encoding_EucKrTableGaps1): CP51932 has EUC-JP's shape
        /// rather than .NET's code page 51932's, and its converter reads 0x8F as a bad byte;
        /// EUC-TW's CNS planes 12-16 are one character; and #scrub replaces a cut-short sequence as one
        /// run, from the bytes, as MRI does ("\xA1\x39" in GB18030 is one replacement). The StringIO#getc
        /// column is the same split, which is where the difference was first seen.
        /// </summary>
        public void Encoding_MultiByteShapes1() {
            TestOutput(@"
require 'ruby4'
require 'stringio'
def show(enc, hex)
  s = [hex].pack('H*').force_encoding(enc)
  io = StringIO.new(s); g = []; while (c = io.getc); g << c.unpack1('H*'); end
  puts ""#{enc} #{hex}: #{s.valid_encoding?} #{s.length} #{s.chars.map { |c| c.unpack1('H*') }.join(',')} getc=#{g.join(',')} "" \
       ""scrub=#{s.scrub('?').unpack1('H*')} rev=#{s.reverse.unpack1('H*')} same=#{(s.chars.join == s)}""
end
show ""CP51932"", ""a2c7fcf0""
show ""CP51932"", ""8fa1a18ea1""
show ""CP51932"", ""948fa0c24f""
show ""EUC-TW"", ""8eb0c6c6""
show ""EUC-TW"", ""8f8eb0c6c6b0""
show ""EUC-TW"", ""c98ea2f97ffe8f""
show ""EUC-JP"", ""da8fa1""
show ""EUC-JP"", ""fdd59c8ff0766d""
show ""GB18030"", ""a139""
show ""GB18030"", ""c93549fbdffc""
show ""GB18030"", ""813081407e""
show ""Big5"", ""a140a1fe81""
show ""Shift_JIS"", ""81208140ff""
p ""\xB0\xA1"".force_encoding(""EUC-KR"").encode(""UTF-8"")
p ""\xA4\xA2"".force_encoding(""CP51932"").encode(""UTF-8"")
p ""あ"".encode(""CP51932"").bytes
p ""a\x8F\xA1b\xFE"".force_encoding(""EUC-JP"").scrub { |b| ""<#{b.unpack1('H*')}>"" }
p ""a\x8F\xA1\xA1b"".force_encoding(""CP51932"").encode(""UTF-8"", invalid: :replace)
", @"
CP51932 a2c7fcf0: true 2 a2c7,fcf0 getc=a2c7,fcf0 scrub=a2c7fcf0 rev=fcf0a2c7 same=true
CP51932 8fa1a18ea1: true 2 8fa1a1,8ea1 getc=8fa1a1,8ea1 scrub=8fa1a18ea1 rev=8ea18fa1a1 same=true
CP51932 948fa0c24f: false 5 94,8f,a0,c2,4f getc=94,8f,a0,c2,4f scrub=3f3f3f3f4f rev=4fc2a08f94 same=true
EUC-TW 8eb0c6c6: true 1 8eb0c6c6 getc=8eb0c6c6 scrub=8eb0c6c6 rev=8eb0c6c6 same=true
EUC-TW 8f8eb0c6c6b0: false 3 8f,8eb0c6c6,b0 getc=8f,8eb0c6c6,b0 scrub=3f8eb0c6c63f rev=b08eb0c6c68f same=true
EUC-TW c98ea2f97ffe8f: false 6 c9,8e,a2f9,7f,fe,8f getc=c9,8e,a2f9,7f,fe,8f scrub=3f3f7f3f3f rev=8ffe7fa2f98ec9 same=true
EUC-JP da8fa1: false 3 da,8f,a1 getc=da,8f,a1 scrub=3f3f rev=a18fda same=true
EUC-JP fdd59c8ff0766d: false 6 fdd5,9c,8f,f0,76,6d getc=fdd5,9c,8f,f0,76,6d scrub=fdd53f3f766d rev=6d76f08f9cfdd5 same=true
GB18030 a139: false 2 a1,39 getc=a1,39 scrub=3f rev=39a1 same=true
GB18030 c93549fbdffc: false 5 c9,35,49,fbdf,fc getc=c9,35,49,fbdf,fc scrub=3f49fbdf3f rev=fcfbdf4935c9 same=true
GB18030 813081407e: false 4 81,30,8140,7e getc=81,30,8140,7e scrub=3f407e rev=7e81403081 same=true
Big5 a140a1fe81: false 3 a140,a1fe,81 getc=a140,a1fe,81 scrub=a140a1fe3f rev=81a1fea140 same=true
Shift_JIS 81208140ff: false 4 81,20,8140,ff getc=81,20,8140,ff scrub=3f2081403f rev=ff81402081 same=true
""가""
""あ""
[164, 162]
""a<8fa1>b<fe>""
""a�　b""
");
        }

        /// <summary>
        /// String#scrub with a block raises "string modified" when the block changes the receiver, as MRI's
        /// str_mod_check does after each yield, in the multibyte encodings whose runs come from C# and in
        /// UTF-8. The scrub that read byte offsets found before the block from the changed receiver raised
        /// TypeError after s.clear and copied the new bytes after s.replace. Expected output is CRuby 4.0's.
        /// </summary>
        public void String_ScrubBlockModifies1() {
            TestOutput(@"
require 'ruby4'
def t(label)
  puts ""#{label}: #{yield.inspect}""
rescue => e
  puts ""#{label}: #{e.class}: #{e.message}""
end
%w[EUC-JP GB18030 UTF-8].each do |enc|
  t(""#{enc} clear"") { s = ""a\xFFb\xFFc"".dup.force_encoding(enc); s.scrub { s.clear; '?' } }
  t(""#{enc} replace"") { s = ""a\xFFb\xFFc"".dup.force_encoding(enc); s.scrub { s.replace('zzzzzzzzzz'); '?' } }
  t(""#{enc} append"") { s = ""a\xFFbc"".dup.force_encoding(enc); s.scrub { s << 'XYZ'; '?' } }
  t(""#{enc} other"") { o = +'x'; s = ""a\xFFb\xA1\x39"".dup.force_encoding(enc); [s.scrub { |x| o << 'y'; x.bytes.join(',') }, o] }
  t(""#{enc} frozen"") { ""a\xFFb"".dup.force_encoding(enc).freeze.scrub { '?' } }
end
", @"
EUC-JP clear: RuntimeError: string modified
EUC-JP replace: RuntimeError: string modified
EUC-JP append: RuntimeError: string modified
EUC-JP other: [""a255b1619"", ""xyy""]
EUC-JP frozen: ""a?b""
GB18030 clear: RuntimeError: string modified
GB18030 replace: RuntimeError: string modified
GB18030 append: RuntimeError: string modified
GB18030 other: [""a255b161,57"", ""xyy""]
GB18030 frozen: ""a?b""
UTF-8 clear: RuntimeError: string modified
UTF-8 replace: RuntimeError: string modified
UTF-8 append: RuntimeError: string modified
UTF-8 other: [""a255b1619"", ""xyy""]
UTF-8 frozen: ""a?b""
");
        }
        /// <summary>
        /// The "string modified" check of #gsub, #gsub!, #each_line and #scrub with a block nests: a call on the
        /// same string from inside another's block - one that finishes, raises or is broken out of - no longer
        /// clears the change the outer call is still to see (Greptile on #185; gsub inside gsub lost it too), and
        /// read-only calls on other threads never see a change no one made. Expected output is CRuby 4.0's.
        /// </summary>
        public void String_NestedChangeTracking1() {
            TestOutput(@"
require 'ruby4'
def t(l); puts ""#{l}: #{yield.inspect}""; rescue => e; puts ""#{l}: #{e.class}: #{e.message}""; end
t(:outer_gsub) { s = +'abc'; s.gsub(/a/) { s.replace(""x\xFF""); s.scrub { '?' }; 'z' } }
t(:outer_gsub_valid) { s = +'abc'; s.gsub(/a/) { s.replace(""xyzw""); s.scrub { '?' }; 'z' } }
t(:inner_gsub) { s = ""a\xFFb"".dup; s.scrub { s << 'Q'; s.gsub(/a/) { 'b' }; '?' } }
t(:outer_scrub_inner_scrub) { s = ""a\xFFb"".dup; s.scrub { s << 'Q'; s.scrub { '!' }; '?' } }
t(:outer_gsub_inner_gsub) { s = +'abc'; s.gsub(/a/) { s << 'Q'; s.gsub(/x/) { 'y' }; 'z' } }
t(:outer_each_line) { s = +""a\nb\n""; r = []; s.each_line { |l| s << ""c\n"" if r.empty?; s.scrub { '?' }; r << l }; r }
t(:inner_raises) { s = +'abc'; s.gsub(/a/) { s << 'Q'; (s.gsub(/b/) { raise 'x' } rescue nil); 'z' } }
t(:inner_breaks) { s = +'abc'; s.gsub(/a/) { s << 'Q'; s.gsub(/b/) { break 1 }; 'z' } }
t(:inner_scrub_raises) { s = +'abc'; s.gsub(/a/) { s.replace(""x\xFF""); (s.scrub { raise 'y' } rescue nil); 'z' } }
t(:each_line_inner_gsub) { s = +""a\nb\n""; s.each_line { s << ""c\n""; s.gsub(/q/) { 'r' } } }
t(:gsub_bang_inner_scrub) { s = +'abc'; s.gsub!(/a/) { s.replace(""x\xFF""); s.scrub { '?' }; 'z' } }
t(:after_nested_ok) { s = ""a\xFFb"".dup; s.gsub(/a/) { s.scrub { '?' }; 'z' } }

shared = 'abc' * 20
errors = Queue.new
8.times.map { Thread.new { 300.times { begin; shared.gsub(/b/) { 'x' }; shared.each_line { }; rescue => e; errors << e.class; end } } }.each(&:join)
p errors.size", @"
outer_gsub: RuntimeError: string modified
outer_gsub_valid: RuntimeError: string modified
inner_gsub: ArgumentError: invalid byte sequence in UTF-8
outer_scrub_inner_scrub: RuntimeError: string modified
outer_gsub_inner_gsub: RuntimeError: string modified
outer_each_line: [""a\n"", ""b\n""]
inner_raises: RuntimeError: string modified
inner_breaks: RuntimeError: string modified
inner_scrub_raises: RuntimeError: string modified
each_line_inner_gsub: ""a\nb\nc\nc\n""
gsub_bang_inner_scrub: RuntimeError: string modified
after_nested_ok: ArgumentError: invalid byte sequence in UTF-8
0
");
        }

        /// <summary>
        /// main has no #initialize of its own - it is BasicObject's - so send(:initialize) answers nil
        /// where a stub used to throw NotImplementedException.
        /// </summary>
        public void Main_Initialize1() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
show(""initialize"") { send(:initialize) }
show(""initialize(1)"") { send(:initialize, 1) }
", @"
initialize: nil
initialize(1): ""ArgumentError: wrong number of arguments (given 1, expected 0)""
");
        }

        /// <summary>
        /// Dir.chdir, Dir.entries, Dir.mkdir and Dir.rmdir on a path that is, or runs through, a regular file
        /// raise Errno::ENOTDIR as MRI's do; chdir said ENOENT and the "file/sub" forms said ENOENT too.
        /// </summary>
        public void Dir_NotADirectory1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
def show(l); v = begin; yield; rescue SystemCallError => e; e.class; end; puts ""#{l}: #{v.inspect}""; end
dir = Dir.mktmpdir
file = File.join(dir, ""file"")
File.write(file, """")
begin
  show(""chdir file"") { Dir.chdir(file) }
  show(""chdir file/sub"") { Dir.chdir(File.join(file, ""sub"")) }
  show(""chdir missing"") { Dir.chdir(File.join(dir, ""missing"")) }
  show(""entries file"") { Dir.entries(file) }
  show(""entries file/sub"") { Dir.entries(File.join(file, ""sub"")) }
  show(""children missing"") { Dir.children(File.join(dir, ""missing"")) }
  show(""mkdir file"") { Dir.mkdir(file) }
  show(""mkdir file/sub"") { Dir.mkdir(File.join(file, ""sub"")) }
  show(""mkdir missing/sub"") { Dir.mkdir(File.join(dir, ""missing"", ""sub"")) }
  show(""rmdir file"") { Dir.rmdir(file) }
  show(""rmdir file/sub"") { Dir.rmdir(File.join(file, ""sub"")) }
  show(""rmdir missing"") { Dir.rmdir(File.join(dir, ""missing"")) }
ensure
  File.delete(file)
  Dir.rmdir(dir)
end
", @"
chdir file: Errno::ENOTDIR
chdir file/sub: Errno::ENOTDIR
chdir missing: Errno::ENOENT
entries file: Errno::ENOTDIR
entries file/sub: Errno::ENOTDIR
children missing: Errno::ENOENT
mkdir file: Errno::EEXIST
mkdir file/sub: Errno::ENOTDIR
mkdir missing/sub: Errno::ENOENT
rmdir file: Errno::ENOTDIR
rmdir file/sub: Errno::ENOTDIR
rmdir missing: Errno::ENOENT
");
        }

        /// <summary>
        /// Dir_NotADirectory1 through symbolic links: a dangling link is a missing directory (ENOENT), not
        /// a file, and Dir.rmdir of a link - even one to a directory - is ENOTDIR and leaves the link alone,
        /// where it used to delete it. POSIX only: making a symbolic link on Windows needs a privilege.
        /// </summary>
        public void Dir_NotADirectorySymlinks1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
def show(l); v = begin; yield; :ok; rescue SystemCallError => e; e.class; end; puts ""#{l}: #{v.inspect}""; end
dir = Dir.mktmpdir
broken = File.join(dir, ""broken""); File.symlink(File.join(dir, ""nothing""), broken)
file = File.join(dir, ""file""); File.write(file, """"); tofile = File.join(dir, ""tofile""); File.symlink(file, tofile)
sub = File.join(dir, ""sub""); Dir.mkdir(sub); todir = File.join(dir, ""todir""); File.symlink(sub, todir)
begin
  show(""chdir broken"") { Dir.chdir(broken) { } }
  show(""chdir broken/x"") { Dir.chdir(File.join(broken, ""x"")) { } }
  show(""chdir tofile"") { Dir.chdir(tofile) { } }
  show(""chdir todir"") { Dir.chdir(todir) { } }
  show(""entries broken"") { Dir.entries(broken) }
  show(""entries tofile"") { Dir.entries(tofile) }
  show(""entries todir"") { Dir.entries(todir) }
  show(""mkdir broken/x"") { Dir.mkdir(File.join(broken, ""x"")) }
  show(""mkdir tofile/x"") { Dir.mkdir(File.join(tofile, ""x"")) }
  show(""mkdir todir/x"") { Dir.mkdir(File.join(todir, ""x"")); Dir.rmdir(File.join(sub, ""x"")) }
  show(""rmdir broken"") { Dir.rmdir(broken) }
  show(""rmdir broken/x"") { Dir.rmdir(File.join(broken, ""x"")) }
  show(""rmdir tofile"") { Dir.rmdir(tofile) }
  show(""rmdir todir"") { Dir.rmdir(todir) }
  show(""link still there"") { File.lstat(todir).symlink? or raise Errno::ENOENT }
ensure
  [broken, tofile, todir, file].each { |x| File.unlink(x) rescue nil }
  Dir.rmdir(sub)
  Dir.rmdir(dir)
end
", @"
chdir broken: Errno::ENOENT
chdir broken/x: Errno::ENOENT
chdir tofile: Errno::ENOTDIR
chdir todir: :ok
entries broken: Errno::ENOENT
entries tofile: Errno::ENOTDIR
entries todir: :ok
mkdir broken/x: Errno::ENOENT
mkdir tofile/x: Errno::ENOTDIR
mkdir todir/x: :ok
rmdir broken: Errno::ENOTDIR
rmdir broken/x: Errno::ENOENT
rmdir tofile: Errno::ENOTDIR
rmdir todir: Errno::ENOTDIR
link still there: :ok
");
        }

        /// <summary>
        /// Dir.glob and Dir.[] with a nil pattern: the TypeError names String, as MRI's FilePathValue does, not the Object of the
        /// binder's [NotNull] on a params array.
        /// </summary>
        public void Dir_GlobNilPattern1() {
            TestOutput(@"
[-> { Dir.glob(nil) }, -> { Dir.glob(nil, 0) }, -> { Dir[nil] }, -> { Dir[""*"", nil] }, -> { Dir.glob([nil]) }].each do |f|
  f.call
rescue TypeError => e
  puts e.message
end
", @"
no implicit conversion of nil into String
no implicit conversion of nil into String
no implicit conversion of nil into String
no implicit conversion of nil into String
no implicit conversion of nil into String
");
        }

        /// <summary>
        /// Under the C locale the filesystem encoding is US-ASCII. A non-ASCII file name still opens,
        /// and comes back from Dir as its UTF-8 bytes in a BINARY string, from File.readlink in a
        /// US-ASCII one, as in MRI (it was Errno::EINVAL, and Dir.children left the name out).
        /// </summary>
        public void Dir_AsciiFilesystemNames1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
old = Encoding.default_external
Encoding.default_external = Encoding::US_ASCII
begin
  name = File.join(dir, ""あ.txt"")
  File.write(name, ""x"")
  File.symlink(name, File.join(dir, ""lnk""))
  p Encoding.find(""filesystem"")
  p Dir.children(dir).sort.map { [it, it.encoding] }
  p Dir.entries(dir).sort.map(&:encoding).uniq
  p Dir.glob(File.join(dir, ""*.txt"")).map(&:encoding)
  Dir.children(dir).each { p File.exist?(File.join(dir, it)) }
  p File.read(name)
  link = File.readlink(File.join(dir, ""lnk""))
  p link.encoding, link.b == name.b
  sub = File.join(dir, ""あ""); Dir.mkdir(sub)
  p File.realdirpath(""."".encode(""ISO-8859-1""), sub).encoding
  Dir.rmdir(sub)
ensure
  Encoding.default_external = old
  Dir.children(dir).each { File.unlink(File.join(dir, it)) }
  Dir.rmdir(dir)
end
", @"
#<Encoding:US-ASCII>
[[""lnk"", #<Encoding:US-ASCII>], [""\xE3\x81\x82.txt"", #<Encoding:BINARY (ASCII-8BIT)>]]
[#<Encoding:US-ASCII>, #<Encoding:BINARY (ASCII-8BIT)>]
[#<Encoding:UTF-8>]
true
true
""x""
#<Encoding:US-ASCII>
true
#<Encoding:UTF-8>
");
        }

        /// <summary>
        /// The File and FileTest predicates MRI answers with rb_stat (exist?, file?, size, zero?, the times,
        /// identical?, ...) take an IO, or anything whose #to_io gives one, and fstat it; they raised TypeError
        /// for a #to_io object. The access(2) ones (readable?, writable?, executable?) and symlink? still take
        /// only a path, as in MRI. A #to_io that gives nil means "use the path"; one that gives anything else
        /// is a TypeError.
        /// </summary>
        public void File_StatPredicatesToIo1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
f = File.join(dir, ""file"")
File.write(f, ""abc"")
io = File.open(f)
ti = Object.new; ti.define_singleton_method(:to_io) { io }
%i[blockdev? chardev? directory? exist? file? pipe? size size? socket? zero? empty?].each do |m|
  puts ""#{m}: #{[io, ti].map { |a| File.send(m, a) rescue $!.class }.inspect}""
end
puts ""FileTest.exist?: #{FileTest.exist?(ti).inspect}""
puts ""times: #{%i[atime mtime ctime].map { |m| File.send(m, ti).class }.inspect}""
puts ""identical?: #{[File.identical?(ti, f), File.identical?(io, ti)].inspect}""
puts ""path only: #{%i[readable? writable? executable? symlink?].map { |m| File.send(m, ti) rescue $!.class }.inspect}""
x = Object.new; def x.to_io; 5; end
puts ""to_io gives Integer: #{(File.exist?(x) rescue ""#{$!.class}: #{$!.message}"")}""
x = Object.new; def x.to_io; nil; end; def x.to_path; ""/nonexistent""; end
puts ""to_io gives nil: #{File.exist?(x).inspect}""
io.close
puts ""closed: #{(File.exist?(io) rescue ""#{$!.class}: #{$!.message}"")}""
File.delete(f)
Dir.rmdir(dir)
", @"
blockdev?: [false, false]
chardev?: [false, false]
directory?: [false, false]
exist?: [true, true]
file?: [true, true]
pipe?: [false, false]
size: [3, 3]
size?: [3, 3]
socket?: [false, false]
zero?: [false, false]
empty?: [false, false]
FileTest.exist?: true
times: [Time, Time, Time]
identical?: [true, true]
path only: [TypeError, TypeError, TypeError, TypeError]
to_io gives Integer: TypeError: can't convert Object to IO (Object#to_io gives Integer)
to_io gives nil: false
closed: IOError: closed stream
");
        }

        /// <summary>
        /// File_StatPredicatesToIo1 for the streams only fstat can answer for: a pipe, and a file that was
        /// deleted while open. Windows has no fstat, and there IronRuby answers from the path a File was opened
        /// with - a pipe has none, and an open file cannot be deleted - so this one is POSIX only.
        /// </summary>
        public void File_StatPredicatesToIo2() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
f = File.join(dir, ""file"")
File.write(f, ""abc"")
r, w = IO.pipe
tr = Object.new; tr.define_singleton_method(:to_io) { r }
%i[exist? file? pipe? size size? zero?].each do |m|
  puts ""#{m}: #{[r, tr].map { |a| File.send(m, a) rescue $!.class }.inspect}""
end
puts ""identical?: #{[File.identical?(r, tr), File.identical?(r, f)].inspect}""
g = File.open(f); File.delete(f)
puts ""deleted but open: #{[File.exist?(g), File.file?(g), File.size(g)].inspect}""
g.close; r.close; w.close
Dir.rmdir(dir)
", @"
exist?: [true, true]
file?: [false, false]
pipe?: [true, true]
size: [0, 0]
size?: [nil, nil]
zero?: [true, true]
identical?: [true, false]
deleted but open: [true, true, 3]
");
        }

        /// <summary>
        /// IO.sysopen takes its mode as open(2) flags when it has #to_int (File::RDONLY used to be a TypeError,
        /// "no implicit conversion of Integer into String") and as a mode string otherwise, and its permission
        /// by #to_int: a String or a Hash there is a TypeError, where it used to be ignored.
        /// </summary>
        public void IO_SysOpenArguments1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message.sub(/ @ \w+/, '').sub(/ - .*/, '')}""; end; puts ""#{l}: #{v.inspect}""; end
dir = Dir.mktmpdir
f = File.join(dir, ""file"")
File.write(f, ""abc"")
tp = Object.new; tp.define_singleton_method(:to_path) { f }
rd = ->(fd) { io = IO.for_fd(fd); s = io.read; io.close; s }
show(""string mode"") { rd.(IO.sysopen(f, ""r"")) }
show(""no mode"") { rd.(IO.sysopen(tp)) }
show(""nil mode, nil perm"") { rd.(IO.sysopen(f, nil, nil)) }
show(""integer mode"") { rd.(IO.sysopen(f, File::RDONLY)) }
show(""to_int mode"") { o = Object.new; def o.to_int; File::RDONLY; end; rd.(IO.sysopen(f, o)) }
show(""to_str mode"") { o = Object.new; def o.to_str; ""r""; end; rd.(IO.sysopen(f, o)) }
show(""to_int perm"") { o = Object.new; def o.to_int; 0644; end; rd.(IO.sysopen(f, ""r"", o)) }
show(""symbol mode"") { IO.sysopen(f, :r) }
show(""string perm"") { IO.sysopen(f, ""r"", ""x"") }
show(""hash perm"") { IO.sysopen(f, ""r"", {}) }
show(""bad mode"") { IO.sysopen(f, ""zz"") }
File.delete(f)
Dir.rmdir(dir)
", @"
string mode: ""abc""
no mode: ""abc""
nil mode, nil perm: ""abc""
integer mode: ""abc""
to_int mode: ""abc""
to_str mode: ""abc""
to_int perm: ""abc""
symbol mode: ""TypeError: no implicit conversion of Symbol into String""
string perm: ""TypeError: no implicit conversion of String into Integer""
hash perm: ""TypeError: no implicit conversion of Hash into Integer""
bad mode: ""ArgumentError: invalid access mode zz""
");
        }

        /// <summary>
        /// IO.sysopen's permission reaches a file the call creates, less the umask, as open(2)'s does; it
        /// used to be dropped, so the file came out 0644. POSIX only: off it the permission is not applied.
        /// </summary>
        public void IO_SysOpenPermission1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message.sub(/ @ \w+/, '').sub(/ - .*/, '')}""; end; puts ""#{l}: #{v.inspect}""; end
dir = Dir.mktmpdir
f = File.join(dir, ""file"")
File.write(f, ""abc"")
tp = Object.new; tp.define_singleton_method(:to_path) { f }
File.umask(022)
g = File.join(dir, ""created"")
show(""perm on create"") { IO.for_fd(IO.sysopen(g, ""w"", 0600)).close; File.stat(g).mode & 0777 }
h = File.join(dir, ""flags"")
show(""flags create"") { IO.for_fd(IO.sysopen(h, File::WRONLY | File::CREAT | File::EXCL, 0640)).close; File.stat(h).mode & 0777 }
show(""flags excl again"") { IO.sysopen(h, File::WRONLY | File::CREAT | File::EXCL) }
show(""perm on existing"") { IO.for_fd(IO.sysopen(g, ""w"", 0666)).close; File.stat(g).mode & 0777 }
show(""missing dir"") { IO.sysopen(File.join(dir, ""missing"", ""x""), ""w"") }
File.delete(f)
[g, h].each { |x| File.delete(x) }
Dir.rmdir(dir)
", @"
perm on create: 384
flags create: 416
flags excl again: ""Errno::EEXIST: File exists""
perm on existing: 384
missing dir: ""Errno::ENOENT: No such file or directory""
");
        }

        /// <summary>
        /// A String pattern whose bytes are not valid in its encoding, as MRI treats it: #sub, #gsub, their
        /// bang forms and #scan raise Regexp.new's RegexpError (string.c's get_pat_quoted), where IronRuby said
        /// ArgumentError or, with a valid receiver, matched nothing; the searches - #index, #rindex, #byteindex,
        /// #byterindex, #[], #slice, #slice!, #[]=, #partition, #rpartition - find nothing (rb_strseq_index),
        /// where IronRuby found the bytes.
        /// </summary>
        public void String_BrokenPattern1() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
s = ""a\xffb\xffc""; pat = ""\xff""
show(""Regexp.new"") { Regexp.new(pat) }
show(""sub"") { s.sub(pat, ""Z"") }
show(""sub!"") { s.dup.sub!(pat, ""Z"") }
show(""sub blk"") { s.sub(pat) { ""Z"" } }
show(""gsub"") { s.gsub(pat, ""Z"") }
show(""gsub!"") { s.dup.gsub!(pat) { ""Z"" } }
show(""gsub enum"") { s.gsub(pat).to_a }
show(""gsub enum is lazy"") { [""abc"".gsub(pat).class, ""abc"".dup.gsub!(pat).class] }
show(""gsub hash"") { s.gsub(pat, {}) }
show(""scan"") { s.scan(pat) }
show(""scan blk"") { s.scan(pat) { } }
show(""split"") { s.split(pat) }
show(""index"") { s.index(pat) }
show(""include?"") { s.include?(pat) }
show(""start_with?"") { s.start_with?(pat) }
show(""partition"") { s.partition(pat) }
show(""count"") { s.count(pat) }
show(""binary ok"") { ""a\xffb"".b.gsub(""\xff"".b, ""Z"") }
show(""other enc broken"") { ""a\xffb"".force_encoding(""EUC-JP"").gsub(""\xff"".force_encoding(""EUC-JP""), ""Z"") }
show(""to_str broken"") { o = Object.new; def o.to_str; ""\xff""; end; ""a"".gsub(o, ""Z"") }
show(""valid receiver"") { ""abc"".gsub(""\xff"", ""Z"") }
show(""mid"") { ""x"".sub(""a\xe3b"", ""Z"") }
show(""index"") { s.index(pat) }
show(""index off"") { s.index(pat, 2) }
show(""rindex"") { s.rindex(pat) }
show(""byteindex"") { s.byteindex(pat) }
show(""byterindex"") { s.byterindex(pat) }
show(""include?"") { s.include?(pat) }
show(""[]"") { s[pat] }
show(""slice"") { s.slice(pat) }
show(""slice!"") { t = s.dup; [t.slice!(pat), t] }
show(""[]="") { t = s.dup; t[pat] = ""Z""; t }
show(""partition"") { s.partition(pat) }
show(""rpartition"") { s.rpartition(pat) }
show(""valid in broken"") { s.index(""b"") }
show(""broken mid"") { ""ab\xe3"".index(""\xe3"") }
", @"
Regexp.new: ""RegexpError: invalid multibyte character: /\\xFF/""
sub: ""RegexpError: invalid multibyte character: /\\xFF/""
sub!: ""RegexpError: invalid multibyte character: /\\xFF/""
sub blk: ""RegexpError: invalid multibyte character: /\\xFF/""
gsub: ""RegexpError: invalid multibyte character: /\\xFF/""
gsub!: ""RegexpError: invalid multibyte character: /\\xFF/""
gsub enum: ""RegexpError: invalid multibyte character: /\\xFF/""
gsub enum is lazy: [Enumerator, Enumerator]
gsub hash: ""RegexpError: invalid multibyte character: /\\xFF/""
scan: ""RegexpError: invalid multibyte character: /\\xFF/""
scan blk: ""RegexpError: invalid multibyte character: /\\xFF/""
split: ""ArgumentError: invalid byte sequence in UTF-8""
index: nil
include?: false
start_with?: false
partition: [""a\xFFb\xFFc"", """", """"]
count: ""ArgumentError: invalid byte sequence in UTF-8""
binary ok: ""aZb""
other enc broken: ""RegexpError: invalid multibyte character: /\\xFF/""
to_str broken: ""RegexpError: invalid multibyte character: /\\xFF/""
valid receiver: ""RegexpError: invalid multibyte character: /\\xFF/""
mid: ""RegexpError: invalid multibyte character: /a\\xE3b/""
index: nil
index off: nil
rindex: nil
byteindex: nil
byterindex: nil
include?: false
[]: nil
slice: nil
slice!: [nil, ""a\xFFb\xFFc""]
[]=: ""IndexError: string not matched""
partition: [""a\xFFb\xFFc"", """", """"]
rpartition: ["""", """", ""a\xFFb\xFFc""]
valid in broken: 2
broken mid: nil
");
        }

        /// <summary>
        /// A host that creates the runtime on one thread and runs Ruby on another: the creating
        /// thread is Thread.main and is listed even though no Ruby code ever ran on it.
        /// </summary>
        public void Thread_HostMainThread1() {
            Microsoft.Scripting.Hosting.ScriptEngine engine = null;
            var created = new System.Threading.ManualResetEvent(false);
            var done = new System.Threading.ManualResetEvent(false);
            var creator = new System.Threading.Thread(() => {
                engine = Ruby.CreateEngine();
                created.Set();
                done.WaitOne();
            });
            creator.IsBackground = true;
            creator.Start();
            try {
                Assert(created.WaitOne(30000));
                var result = engine.Execute<object>(@"
[Thread.list.include?(Thread.main), Thread.list.size, Thread.current != Thread.main]
");
                Assert(((RubyArray)result)[0].Equals(true));
                Assert(((RubyArray)result)[1].Equals(2));
                Assert(((RubyArray)result)[2].Equals(true));
            } finally {
                done.Set();
            }
        }

        /// <summary>
        /// A runtime created on a thread another runtime's Thread.new made: that thread is the new
        /// runtime's Thread.main and is listed there, whoever made it.
        /// </summary>
        public void Thread_HostMainThread2() {
            Microsoft.Scripting.Hosting.ScriptEngine engine = null;
            var created = new System.Threading.ManualResetEvent(false);
            var done = new System.Threading.ManualResetEvent(false);
            Action create = () => {
                engine = Ruby.CreateEngine();
                created.Set();
                done.WaitOne();
            };
            var scope = Engine.CreateScope();
            scope.SetVariable("create", create);
            Engine.Execute("$host_main_thread2 = Thread.new { create.invoke }", scope);
            try {
                Assert(created.WaitOne(30000));
                var result = (RubyArray)engine.Execute<object>("[Thread.list.include?(Thread.main), Thread.list.size]");
                Assert(result[0].Equals(true));
                Assert(result[1].Equals(2));
            } finally {
                done.Set();
                Engine.Execute("$host_main_thread2.join; $host_main_thread2 = nil");
            }
        }

        /// <summary>
        /// A thread Ruby has just started is "run" (or already done), as in MRI: the CLR reports it as WaitSleepJoin while
        /// the OS brings it up, which made Thread#status say "sleep" right after Thread.new most of the time - and
        /// ruby/spec's block_caller matcher decide that Mutex#lock on a free mutex blocked.
        /// </summary>
        public void Thread_StatusAtStart1() {
            TestOutput(@"
statuses = Array.new(200) { t = Thread.new { 1 }; s = t.status; t.join; s }
p statuses.include?(""sleep""), (statuses - [""run"", false])
t = Thread.new { sleep }
deadline = Time.now + 10
Thread.pass until t.status == ""sleep"" || Time.now > deadline
p t.status
t.kill; t.join
p t.status
", @"
false
[]
""sleep""
false
");
        }

        /// <summary>
        /// Thread#status is "sleep" for the waits a Ruby program can see and "run" otherwise. It used to be "sleep" whenever
        /// the CLR said WaitSleepJoin, which includes every brief wait for an internal lock: under load ruby/spec's
        /// block_caller matcher caught a thread doing Mutex#lock on a free mutex in one and called it blocked. A thread
        /// waiting for a CLR monitor stands in for those here. A thread running a fiber is as blocked as the fiber is
        /// (its own CLR thread waits for the fiber all along).
        /// </summary>
        public void Thread_StatusOfWaits1() {
            TestOutput(@"
require 'ruby4'
def wait_for(seconds = 10); deadline = Time.now + seconds; Thread.pass until yield || Time.now > deadline; end
def status_of(t); wait_for { t.status == ""sleep"" }; s = t.status; t.kill; t.join; s; end
o = Object.new
state = System::Threading::Thread.to_clr_type.get_property(""ThreadState"")
System::Threading::Monitor.enter(o)
t = Thread.new { System::Threading::Monitor.enter(o); System::Threading::Monitor.exit(o); :got_it }
wait_for { state.get_value(t, nil).to_s.include?(""WaitSleepJoin"") }
p [:clr_lock, t.status, t.stop?]
System::Threading::Monitor.exit(o)
p t.value
m = Mutex.new; m.lock
p [:mutex, status_of(Thread.new { m.lock })]
q = Queue.new
p [:queue, status_of(Thread.new { q.pop })]
sq = SizedQueue.new(1); sq << 1
p [:sized_queue, status_of(Thread.new { sq << 2 })]
cv = ConditionVariable.new; m2 = Mutex.new
p [:condvar, status_of(Thread.new { m2.synchronize { cv.wait(m2) } })]
p [:sleep, status_of(Thread.new { sleep })]
p [:stop, status_of(Thread.new { Thread.stop })]
t2 = Thread.new { sleep }
p [:join, status_of(Thread.new { t2.join })]
p [:value, status_of(Thread.new { t2.value })]
t2.kill
p [:fiber_sleep, status_of(Thread.new { Fiber.new { sleep }.resume })]
Fiber.new { p [:current_in_fiber, Thread.current.status] }.resume
busy = Thread.new { Fiber.new { loop { Thread.pass } }.resume }
wait_for(0.5) { busy.status == ""sleep"" }
p [:busy_fiber, busy.status]
busy.kill; busy.join
", @"
[:clr_lock, ""run"", false]
:got_it
[:mutex, ""sleep""]
[:queue, ""sleep""]
[:sized_queue, ""sleep""]
[:condvar, ""sleep""]
[:sleep, ""sleep""]
[:stop, ""sleep""]
[:join, ""sleep""]
[:value, ""sleep""]
[:fiber_sleep, ""sleep""]
[:current_in_fiber, ""run""]
[:busy_fiber, ""run""]
");
        }

        /// <summary>
        /// Thread.stop with no other thread alive is MRI's ThreadError "stopping only thread" (rb_thread_stop),
        /// where it slept forever. A fiber runs on a CLR thread of its own here but is part of the thread that
        /// owns it, so neither it nor its thread counts as another thread - for Thread.stop, nor for Thread.list
        /// and ThreadGroup#list, which used to list it.
        /// </summary>
        public void Thread_StopAlone1() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message.inspect}""; end; puts ""#{l}: #{v.inspect}""; end
show(""alone"") { Thread.stop }
show(""list"") { Thread.list.size }
show(""in fiber: list"") { Fiber.new { Thread.list.size }.resume }
show(""in fiber: group list"") { Fiber.new { ThreadGroup::Default.list.size }.resume }
show(""in fiber: stop"") { Fiber.new { Thread.stop }.resume }
f = Fiber.new { Fiber.yield }; f.resume
show(""suspended fiber: list"") { [Thread.list.size, Thread.list == [Thread.main]] }
# bounded, so that a Thread.stop that raised where it should sleep fails the test instead of hanging it
def wait_for(seconds = 10); deadline = Time.now + seconds; Thread.pass until yield || Time.now > deadline; end
show(""another thread stops"") { t = Thread.new { Thread.stop; :woke }; begin; wait_for { !t.alive? || t.status == ""sleep"" }; t.run if t.alive?; t.value; ensure; t.kill; end }
show(""main stops, another wakes it"") { t = Thread.new { wait_for { Thread.main.status == ""sleep"" }; Thread.main.wakeup }; begin; Thread.stop; t.join; :ok; ensure; t.kill; end }
show(""fiber of another thread"") { Thread.new { Fiber.new { Thread.list.size }.resume }.value }
f.resume
", @"
alone: ""ThreadError: \""stopping only thread\\n\\tnote: use sleep to stop forever\""""
list: 1
in fiber: list: 1
in fiber: group list: 1
in fiber: stop: ""ThreadError: \""stopping only thread\\n\\tnote: use sleep to stop forever\""""
suspended fiber: list: [1, true]
another thread stops: :woke
main stops, another wakes it: :ok
fiber of another thread: 2
");
        }

        /// <summary>
        /// A named pipe opened as a file (File.open on \\.\pipe\name) is a plain FileStream, not a WindowsPipeStream:
        /// #read_nonblock on it asks PeekNamedPipe before reading (IoOps.ReadOnceWithoutWaiting), so an empty pipe is
        /// IO::EAGAINWaitReadable rather than a ReadFile that waits for the writer, and IO.select sees it (#145).
        /// Windows only.
        /// </summary>
        public void Windows_NamedPipeAsFile1() {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) {
                return;
            }
            string name = "ironruby-test-" + Guid.NewGuid().ToString("N");
            // with buffers: the default size, 0, makes every write wait until the reader has read it
            using (var server = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
                System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.None, 4096, 4096)) {
                var connected = server.WaitForConnectionAsync();
                // the path goes in as an Array of byte values: no quoting to get wrong between C# and Ruby
                string path = @"\\.\pipe\" + name;
                Engine.Execute("require 'ruby4'; $named_pipe = File.open([" + String.Join(",", System.Text.Encoding.ASCII.GetBytes(path)) + "].pack('C*'), 'r+')");
                connected.Wait(5000);
                var result = Engine.Execute<string>(@"
f = $named_pipe
empty = begin; f.read_nonblock(5); rescue IO::WaitReadable => e; e.class.name; end
before = IO.select([f], nil, nil, 0).nil?
[empty, before].join(' ')
").ToString();
                Assert(result == "IO::EAGAINWaitReadable true", result);
                // no Flush: on a pipe that is FlushFileBuffers, which waits until the reader has read it all
                server.Write(new byte[] { 104, 105 }, 0, 2);
                result = Engine.Execute<string>(@"
f = $named_pipe
IO.select([f], nil, nil, 5)
r = f.read_nonblock(5)
f.close
r
").ToString();
                Assert(result == "hi", result);
            }
        }

        /// <summary>
        /// IO.pipe on Windows is a CreatePipe pipe (WindowsPipeStream). A thread blocked reading it used to
        /// be Running to the CLR, so Thread#stop? never said true and ruby/spec's `Thread.pass until
        /// t.stop?` spun for ever; closing the read end from another thread did not reach the blocked read;
        /// and #read_nonblock / #write_nonblock blocked on an empty / full pipe. Windows only.
        /// </summary>
        public void Windows_PipeBlocking1() {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
# bounded, so that a thread that never looks blocked fails the test instead of hanging it
def wait_for(seconds = 10); deadline = Time.now + seconds; Thread.pass until yield || Time.now > deadline; end
r, w = IO.pipe
t = Thread.new { begin; r.read; rescue IOError => e; e.message; end }
wait_for { t.stop? }
puts ""blocked reader: #{t.status.inspect}""
r.close
puts ""closed underneath: #{(t.join(10) ? t.value : :still_blocked).inspect}""
w.close
r, w = IO.pipe
puts ""empty: #{begin; r.read_nonblock(5); rescue IO::WaitReadable; :wait_readable; end.inspect}""
puts ""empty, exception: false: #{r.read_nonblock(5, exception: false).inspect}""
w.write ""ab""
puts ""two bytes: #{r.read_nonblock(5).inspect}""
n = 0
full = begin; loop { n += w.write_nonblock('a' * 10_000) }; rescue IO::WaitWritable; :wait_writable; end
puts ""full: #{full.inspect} after #{n > 0 ? 'some' : 'no'} bytes""
puts ""full, exception: false: #{w.write_nonblock('a', exception: false).inspect}""
r.close
puts ""reader gone: #{begin; w.write_nonblock('a'); rescue SystemCallError => e; e.class; end}""
w.close
r, w = IO.pipe
writer = Thread.new { w.write('a' * 100_000) }
wait_for { writer.stop? }
started = Time.now
other = begin; w.write_nonblock('b'); rescue IO::WaitWritable; :wait_writable; end
puts ""behind a blocked writer: #{other.inspect}, at once: #{Time.now - started < 2}""
r.read(100_000)
writer.join
r.close; w.close
", @"
blocked reader: ""sleep""
closed underneath: ""stream closed in another thread""
empty: :wait_readable
empty, exception: false: :wait_readable
two bytes: ""ab""
full: :wait_writable after some bytes
full, exception: false: :wait_writable
reader gone: Errno::EPIPE
behind a blocked writer: :wait_writable, at once: true
");
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool SetStdHandle(int nStdHandle, IntPtr handle);

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool PeekNamedPipe(Microsoft.Win32.SafeHandles.SafePipeHandle handle, IntPtr buffer, int size,
            IntPtr bytesRead, out int bytesAvailable, IntPtr bytesLeft);

        /// <summary>
        /// STDOUT redirected to a pipe on Windows. The process's standard output handle is pointed at a
        /// pipe for the length of the test, and SharedIO opens it as it opens standard output (A, B), or
        /// is given a stream by the host (C, D).
        /// A: put into non-blocking mode with io/nonblock, #syswrite on a full pipe takes what fits and
        /// then raises IO::WaitWritable, as write(2) on an O_NONBLOCK descriptor 1 does. It used to
        /// block, because STDOUT's stream is the console stream and #syswrite did not look behind it
        /// for the pipe.
        /// B: when the pipe's reader has already gone, .NET opens standard output as Stream.Null; the
        /// write still has to reach the handle and report EPIPE, where it was thrown away silently.
        /// C: a host that gives SharedIO Stream.Null itself wants the output discarded: nothing
        /// reaches the pipe, in blocking or non-blocking mode. D: nor does it get EPIPE when the pipe's
        /// reader has gone - the same Stream.Null object as B's, which is why SharedIO says which it is
        /// (IsOutputSetByHost, Build/dlr-patches/0104). Windows only.
        /// </summary>
        public void Windows_StdoutPipeSysWrite1() {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) {
                return;
            }
            const int STD_OUTPUT_HANDLE = -11;
            IntPtr saved = GetStdHandle(STD_OUTPUT_HANDLE);
            Action<IntPtr, System.IO.Stream> redirect = (handle, output) => {
                SetStdHandle(STD_OUTPUT_HANDLE, handle);
                ConsoleStream.ResetStandardDescriptors();
                if (output == null) {
                    Runtime.IO.RedirectToConsole();
                } else {
                    Runtime.IO.SetOutput(output, System.IO.TextWriter.Null);
                }
            };
            // Nothing may be printed in here: standard output is the pipe under test.
            try {
                // A: a pipe nobody reads, filled
                using (var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In)) {
                    redirect(pipe.ClientSafePipeHandle.DangerousGetHandle(), null);
                    var result = Engine.Execute<string>(@"
require 'io/nonblock'
STDOUT.nonblock = true
begin
  first = STDOUT.syswrite('a' * 2_000_000)
  second = begin; STDOUT.syswrite('b' * 10); rescue IO::WaitWritable; 'wait_writable'; end
  ""#{first > 0 && first < 2_000_000 ? 'short write' : first} then #{second}""
ensure
  STDOUT.nonblock = false
end
").ToString();
                    Assert(result == "short write then wait_writable", result);
                }

                // B: the write end of a pipe whose reader has gone
                using (var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out)) {
                    pipe.DisposeLocalCopyOfClientHandle();
                    redirect(pipe.SafePipeHandle.DangerousGetHandle(), null);
                    Assert(Console.OpenStandardOutput() == System.IO.Stream.Null, "expected .NET to open a broken pipe as Stream.Null");
                    var result = Engine.Execute<string>(@"
begin; STDOUT.syswrite('x'); 'written'; rescue Errno::EPIPE; 'epipe'; end
").ToString();
                    Assert(result == "epipe", result);
                }

                // C: a pipe nobody reads, and a host that discards the output
                using (var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In)) {
                    redirect(pipe.ClientSafePipeHandle.DangerousGetHandle(), System.IO.Stream.Null);
                    Engine.Execute(@"
require 'io/nonblock'
STDOUT.write('hidden'); STDOUT.flush
STDOUT.syswrite('x')
STDOUT.nonblock = true
STDOUT.syswrite('y')
STDOUT.nonblock = false
");
                    int available;
                    Assert(PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, out available, IntPtr.Zero));
                    Assert(available == 0, available + " bytes reached the pipe");
                }

                // D: the write end of a pipe whose reader has gone, and a host that discards the output
                using (var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out)) {
                    pipe.DisposeLocalCopyOfClientHandle();
                    redirect(pipe.SafePipeHandle.DangerousGetHandle(), System.IO.Stream.Null);
                    var result = Engine.Execute<string>(@"
STDOUT.write('hidden'); STDOUT.flush
begin; STDOUT.syswrite('x').to_s; rescue Errno::EPIPE, SignalException => e; e.class.name; end
").ToString();
                    Assert(result == "1", result);
                }
            } finally {
                SetStdHandle(STD_OUTPUT_HANDLE, saved);
                ConsoleStream.ResetStandardDescriptors();
                Runtime.IO.RedirectToConsole();
            }
        }

        /// <summary>
        /// What MRI does on Windows with the functions win32/Makefile.sub leaves out, and with the ones
        /// win32.c supplies. Dir.fchdir, Dir.for_fd, Dir#fileno, Dir.chroot, File.lutime, File.mkfifo and the
        /// process-group and set-id parts of Process are rb_f_notimplement stubs there: NotImplementedError,
        /// and #respond_to? false. Dir's threw CLR NotImplementedException or InvalidOperationException, and
        /// all of them answered #respond_to? with true. File.link and File.readlink work there,
        /// through CreateHardLinkW and the reparse point; they raised NotImplementedError. File.symlink's
        /// cases are Windows_SymLinks1, which needs the right to make symbolic links. Windows only. The
        /// expected output is MRI's as its win32 sources give it, not a recorded run.
        /// </summary>
        public void Windows_NotImplementedAndLinks1() {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
require 'fileutils'
def show(l); v = begin; yield; rescue Exception => e; e.is_a?(SystemCallError) ? e.class : ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
show(""stubs respond_to?"") { [Dir.respond_to?(:fchdir), Dir.respond_to?(:for_fd), Dir.respond_to?(:chroot), Dir.open(""."") { |x| x.respond_to?(:fileno) }, File.respond_to?(:lutime), File.respond_to?(:mkfifo), Process.respond_to?(:getpgid), Process.respond_to?(:setsid), Process.respond_to?(:groups), Process.respond_to?(:uid=)] }
show(""links respond_to?"") { [File.respond_to?(:link), File.respond_to?(:symlink), File.respond_to?(:readlink)] }
show(""Dir.fchdir"") { Dir.fchdir(0) }
show(""Dir.for_fd"") { Dir.for_fd(0) }
show(""Dir#fileno"") { Dir.open(""."") { |x| x.fileno } }
show(""Dir.chroot"") { Dir.chroot(""."") }
show(""File.lutime"") { File.lutime(nil, nil, ""x"") }
show(""File.mkfifo"") { File.mkfifo(""x"") }
show(""Process.getpgid"") { Process.getpgid(0) }
show(""Process.uid="") { Process.uid = 0 }
dir = Dir.mktmpdir
begin
  Dir.chdir(dir) do
    File.write(""f"", ""x"")
    Dir.mkdir(""sub"")
    show(""link"") { File.link(""f"", ""h""); File.read(""h"") }
    show(""link existing"") { File.link(""f"", ""h"") }
    show(""link missing"") { File.link(""nope"", ""h2"") }
    show(""readlink not a link"") { File.readlink(""f"") }
    show(""readlink missing"") { File.readlink(""nope"") }
  end
ensure
  FileUtils.rm_rf(dir) rescue nil
end
", @"
stubs respond_to?: [false, false, false, false, false, false, false, false, false, false]
links respond_to?: [true, true, true]
Dir.fchdir: ""NotImplementedError: fchdir() function is unimplemented on this machine""
Dir.for_fd: ""NotImplementedError: for_fd() function is unimplemented on this machine""
Dir#fileno: ""NotImplementedError: fileno() function is unimplemented on this machine""
Dir.chroot: ""NotImplementedError: chroot() function is unimplemented on this machine""
File.lutime: ""NotImplementedError: lutime() function is unimplemented on this machine""
File.mkfifo: ""NotImplementedError: mkfifo() function is unimplemented on this machine""
Process.getpgid: ""NotImplementedError: getpgid() function is unimplemented on this machine""
Process.uid=: ""NotImplementedError: uid=() function is unimplemented on this machine""
link: ""x""
link existing: Errno::EEXIST
link missing: Errno::ENOENT
readlink not a link: Errno::EINVAL
readlink missing: Errno::ENOENT
");
        }

        /// <summary>
        /// File.symlink and the File::Stat of a link on Windows, as win32.c has them: CreateSymbolicLinkW
        /// with a directory link for a directory target (looked up from the link's directory, as ruby/ruby
        /// master does), readlink of the reparse point, an lstat that describes the link itself (S_IFLNK and
        /// S_IEXEC, neither file? nor directory?), and a stat that follows it - ENOENT for a dangling one.
        /// Windows only, and only where this process may make symbolic links (an administrator, or Developer
        /// Mode): elsewhere File.symlink is EACCES, as in MRI, and there is nothing here to check. The
        /// expected output is MRI's as its win32 sources give it; the same script prints the same under
        /// CRuby and IronRuby on Linux.
        /// </summary>
        public void Windows_SymLinks1() {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || !CanCreateSymbolicLinks()) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
require 'fileutils'
def show(l); v = begin; yield; rescue Exception => e; e.is_a?(SystemCallError) ? e.class : ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
dir = Dir.mktmpdir
begin
  Dir.chdir(dir) do
    File.write(""f"", ""x"")
    Dir.mkdir(""sub"")
    show(""symlink to file"") { File.symlink(""f"", ""s""); [File.symlink?(""s""), File.readlink(""s""), File.read(""s"")] }
    show(""symlink to dir"") { File.symlink(""sub"", ""sd""); [File.symlink?(""sd""), File.directory?(""sd""), File.readlink(""sd"")] }
    show(""symlink dangling"") { File.symlink(""sub/x"", ""sn""); [File.symlink?(""sn""), File.readlink(""sn"")] }
    show(""relative symlink in a subdirectory"") { Dir.mkdir(""d2""); Dir.mkdir(""d2/tgt""); File.symlink(""tgt"", ""d2/ln""); [File.symlink?(""d2/ln""), File.directory?(""d2/ln""), File.readlink(""d2/ln"")] }
    show(""lstat and stat"") { [File.lstat(""s"").symlink?, File.stat(""s"").symlink?, File.ftype(""s""), File.lstat(""sd"").symlink?, File.ftype(""sn"")] }
    show(""lstat of a link"") { st = File.lstat(""s""); [st.file?, st.directory?, st.symlink?, st.mode & 0170000 == 0120000, st.mode & 0100 != 0] }
    show(""stat follows the link"") { [File.stat(""s"").file?, File.size(""s""), File.stat(""sd"").directory?] }
    show(""stat of a dangling link"") { File.stat(""sn"") }
    show(""symlink existing"") { File.symlink(""f"", ""s"") }
  end
ensure
  FileUtils.rm_rf(dir) rescue nil
end
", @"
symlink to file: [true, ""f"", ""x""]
symlink to dir: [true, true, ""sub""]
symlink dangling: [true, ""sub/x""]
relative symlink in a subdirectory: [true, true, ""tgt""]
lstat and stat: [true, false, ""link"", true, ""link""]
lstat of a link: [false, false, true, true, true]
stat follows the link: [true, 1, true]
stat of a dangling link: Errno::ENOENT
symlink existing: Errno::EEXIST
");
        }

        private static bool CanCreateSymbolicLinks() {
            string link = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ir-symlink-probe-" + Guid.NewGuid().ToString("N"));
            try {
                System.IO.File.CreateSymbolicLink(link, "target");
                System.IO.File.Delete(link);
                return true;
            } catch (Exception) {
                return false;
            }
        }

        /// <summary>
        /// Keyword calls that leave optional positionals out go straight into the JIT's specialized body
        /// (JitKeywordCall): the call site fills in the literal defaults of the positionals it does not
        /// pass. The loop runs long enough for the methods to be specialized. The expected output is CRuby's.
        /// </summary>
        public void Method_OptionalAndKeywordParameters2() {
            TestOutput(@"
require 'ruby4'
def d1(a, b = 2, k: 3) = [a, b, k]
def d4(b = 1, k: 2) = [b, k]
def d5(b = 1, c = 2.5, k: 2, j: nil) = [b, c, k, j]
def di(a, b = 2, k: 3) = a + b + k
class DC; def m(a, b = :d, k: 1) = [a, b, k]; end
o = DC.new
r = nil
3000.times do |i|
  r = [d1(1, k: 9), d1(1, 5, k: 9), d4(k: 6), d4(5, k: 6), d5(k: 1), d5(3, k: 1, j: 2), d5(3, 4, j: 1), di(i, k: 1), di(i, 1, k: 1), o.m(1, k: 2), o.m(1, 2, k: 3)]
end
p r
", @"
[[1, 2, 9], [1, 5, 9], [1, 6], [5, 6], [1, 2.5, 1, nil], [3, 2.5, 1, 2], [3, 4, 2, 1], 3002, 3001, [1, :d, 2], [1, 2, 3]]
");
        }

        /// <summary>
        /// Complex as a C# type (RubyComplex) with +, -, *, /, ==, #hash and #abs in C# for Integer and Float
        /// parts, Kernel#Complex and #to_c; Rational parts, coercion and the rest left to complex.rb; Math.hypot
        /// rounded as libm's is. The expected output is CRuby's.
        /// </summary>
        public void Complex_CSharp1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
a = Complex(1, 2); b = Complex(3.5, -1); r = Complex(Rational(1, 2), 3); z = Complex(0, 0)
t('basic') { [a, a.real, a.imaginary, a.imag, a.frozen?, a.instance_variables, a.class.superclass, Complex(1), Complex(1.5), Complex(""1+2i"")] }
t('add') { [a + b, a + 1, a + 2.5, a + r, a - b, a - 1, a + Rational(1, 3), -a, a + Complex(0, 0)] }
t('mul') { [a * b, a * 2, a * 0.5, a * r, a * Complex(0, 1), Complex(Float::INFINITY, 0) * 0, a * z] }
t('div') { [a / b, a / 2, a / 0.5, a.quo(a), a / r, a.fdiv(2), Complex(1, 1) / Complex(1, -1)] }
t('div0') { a / 0 }
t('div0f') { a / 0.0 }
t('pow') { [a ** 2, a ** -1, a ** 0.5, a ** a, a ** Rational(1, 2), Complex(0, 1) ** 2] }
t('eq') { [a == Complex(1, 2), a == b, Complex(3) == 3, Complex(3, 0.0) == 3, a == ""x"", a.eql?(Complex(1, 2)), a.eql?(Complex(1.0, 2)), Complex(1, 0) <=> 2, a <=> 1] }
t('hash') { [a.hash == Complex(1, 2).hash, {a => 1}[Complex(1, 2)], a.hash == Complex(1.0, 2).hash] }
t('abs') { [a.abs, a.abs2, a.arg, a.polar, a.rectangular, a.conjugate, b.abs, Complex(3, 4).abs, Complex(-0.0, 0).arg] }
t('fmt') { [a.to_s, a.inspect, b.to_s, r.inspect, Complex(1, Float::NAN).to_s, Complex(1, -0.0).inspect] }
t('marshal') { [Marshal.load(Marshal.dump(a)), Marshal.load(Marshal.dump(r))] }
o = Object.new; def o.coerce(x) = [x, Complex(1, 1)]
t('coerce') { [a + o, a * o] }
t('bad') { a + ""x"" }
t('int ops') { [1 + a, 2 * a, 3 - a, 4 / a, 1.5 * a, Rational(1, 2) + a, 2 ** a] }
t('misc') { [a.real?, 1.real?, a.to_c, 5.to_c, 2.5.to_c, Rational(1, 2).to_c, a.finite?, Complex(Float::INFINITY, 0).infinite?, Complex.polar(1, Math::PI / 2).real.round(10), Complex.rectangular(1, 2)] }
t('Complex()') { [Complex(1, 2), Complex(""3""), Complex(nil, exception: false), Complex(""x"", exception: false), Complex(1, 2.0)] }
t('cerr') { Complex(nil) }
t('hypot') { [Math.hypot(3.5, 1), Math.hypot(3, 4), Math.hypot(1e300, 1e300), Math.hypot(1e-300, 1e-300), Math.hypot(-0.0, 0), Math.hypot(Float::INFINITY, Float::NAN), Math.hypot(5e-324, 5e-324)] }
t('undef') { [Complex.instance_method(:==).owner, (Complex(1) < 2 rescue $!.class)] }
t('int32 edge') { m = -2147483648; x = 2147483647; [Complex(m, m) * Complex(m, m), Complex(x, x) * Complex(x, -x), Complex(m, x) * Complex(x, m), Complex(m, 0) * m + Complex(m, 0) * m, Complex(x, x) + Complex(x, x), Complex(m, m) - Complex(x, x)] }
", @"
basic: [(1+2i), 1, 2, 2, true, [], Numeric, (1+0i), (1.5+0i), (1+2i)]
add: [(4.5+1i), (2+2i), (3.5+2i), ((3/2)+5i), (-2.5+3i), (0+2i), ((4/3)+2i), (-1-2i), (1+2i)]
mul: [(5.5+6.0i), (2+4i), (0.5+1.0i), ((-11/2)+(4/1)*i), (-2+1i), (NaN+0i), (0+0i)]
div: [(0.11320754716981132+0.6037735849056602i), ((1/2)+1i), (2.0+4.0i), (1+0i), ((26/37)-(8/37)*i), (0.5+1.0i), (0+1i)]
div0: [ZeroDivisionError, ""divided by 0""]
div0f: (Infinity+Infinity*i)
pow: [(-3+4i), ((1/5)-(2/5)*i), (1.272019649514069+0.7861513777574233i), (-0.22251715680177267+0.10070913113607541i), (1.272019649514069+0.7861513777574233i), (-1+0i)]
eq: [true, false, true, true, false, true, false, -1, nil]
hash: [true, 1, false]
abs: [2.23606797749979, 5, 1.1071487177940904, [2.23606797749979, 1.1071487177940904], [1, 2], (1-2i), 3.640054944640259, 5.0, 3.141592653589793]
fmt: [""1+2i"", ""(1+2i)"", ""3.5-1i"", ""((1/2)+3i)"", ""1+NaN*i"", ""(1-0.0i)""]
marshal: [(1+2i), ((1/2)+3i)]
coerce: [(2+3i), (-1+3i)]
bad: [TypeError, ""String can't be coerced into Complex""]
int ops: [(2+2i), (2+4i), (2-2i), ((4/5)-(8/5)*i), (1.5+3.0i), ((3/2)+2i), (0.36691394948660344+1.9660554808224875i)]
misc: [false, true, (1+2i), (5+0i), (2.5+0i), ((1/2)+0i), true, 1, 0.0, (1+2i)]
Complex(): [(1+2i), (3+0i), nil, nil, (1+2.0i)]
cerr: [TypeError, ""can't convert nil into Complex""]
hypot: [3.640054944640259, 5.0, 1.4142135623730952e+300, 1.414213562373095e-300, 0.0, Infinity, 5.0e-324]
undef: [Complex, NoMethodError]
int32 edge: [(0+9223372036854775808i), (9223372028264841218+0i), (0+9223372032559808513i), (9223372036854775808+0i), (4294967294+4294967294i), (-4294967295-4294967295i)]
");
        }

        /// <summary>
        /// Kernel#Rational and #Complex in C# follow the library conventions: exception: is a keyword
        /// ([Keywords]), so a bad or unknown one and the arity are worded as MRI words them, and Kernel.Rational
        /// is a frame of its own. A Rational/Complex keeps its parts out of #instance_variables, #dup and #clone
        /// are Numeric's, and the conversion errors say "into"/"to" as CRuby 4.0 does. Also Range#first/#max with
        /// two counts, Float-range #first(0), Integer#step's keywords and Integer()'s nil base. The expected
        /// output is CRuby's.
        /// </summary>
        public void Rational_ComplexConventions1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
r = Rational(3, 4); c = Complex(1, 2)
t('R kw') { [Rational(1, 2, exception: false), Rational(nil, exception: false), Rational('1/3', exception: false), Rational(1, **{})] }
t('R bad kw') { Rational(1, exception: 1) }
t('R unknown kw') { Rational(1, foo: 1) }
t('R arity') { [(Rational() rescue $!.message), (Rational(1, 2, 3) rescue $!.message), method(:Rational).arity] }
t('R nil den') { Rational(1, nil) }
t('R hash den') { Rational(1, {}) }
t('R to_r') { o = Object.new; def o.to_r; 1; end; Rational(o) }
t('C kw') { [Complex(1, 2, exception: false), Complex(nil, exception: false), Complex('1+2i', exception: false)] }
t('C unknown kw') { Complex(1, foo: 1) }
t('C arity') { [(Complex() rescue $!.message), (Complex(1, 2, 3) rescue $!.message), method(:Complex).arity] }
t('C to_c') { o = Object.new; def o.to_c; 1; end; Complex(o) }
t('C self') { Complex(c).equal?(c) }
t('state') { [r.instance_variables, c.instance_variables, r.frozen?, c.frozen?] }
t('copies') { [r.dup.equal?(r), c.clone.equal?(c), r.method(:dup).owner, c.method(:clone).owner] }
t('clone freeze') { r.clone(freeze: 1) }
t('clone unfreeze') { c.clone(freeze: false) }
t('marshal') { [Marshal.load(Marshal.dump(r)), Marshal.load(Marshal.dump(c))] }
t('backtrace') { [(Kernel.Rational(nil) rescue $!.backtrace[0][/'.*'/]), (Complex(nil) rescue $!.backtrace[0][/'.*'/])] }
t('Integer nil base') { Integer('10', nil) }
t('range arity') { [((1..5).first(1, 2) rescue $!.message), ((1..5).max(1, 2) rescue $!.message)] }
t('float first 0') { (1.0..2.0).first(0) }
t('step kw') { [1.step(by: 2, to: 5).to_a, 1.step(5, by: 2).to_a] }
", @"
R kw: [(1/2), nil, (1/3), (1/1)]
R bad kw: [ArgumentError, ""expected true or false as exception: 1""]
R unknown kw: [ArgumentError, ""unknown keyword: :foo""]
R arity: [""wrong number of arguments (given 0, expected 1..2)"", ""wrong number of arguments (given 3, expected 1..2)"", -1]
R nil den: [TypeError, ""can't convert nil into Rational""]
R hash den: [TypeError, ""not an integer""]
R to_r: [TypeError, ""can't convert Object to Rational (Object#to_r gives Integer)""]
C kw: [(1+2i), nil, (1+2i)]
C unknown kw: [ArgumentError, ""unknown keyword: :foo""]
C arity: [""wrong number of arguments (given 0, expected 1..2)"", ""wrong number of arguments (given 3, expected 1..2)"", -1]
C to_c: [TypeError, ""can't convert Object to Complex (Object#to_c gives Integer)""]
C self: true
state: [[], [], true, true]
copies: [true, true, Numeric, Numeric]
clone freeze: [ArgumentError, ""unexpected value for freeze: Integer""]
clone unfreeze: [ArgumentError, ""can't unfreeze Complex""]
marshal: [(3/4), (1+2i)]
backtrace: [""'Kernel.Rational'"", ""'Kernel#Complex'""]
Integer nil base: [TypeError, ""no implicit conversion from nil to integer""]
range arity: [""wrong number of arguments (given 2, expected 1)"", ""wrong number of arguments (given 2, expected 1)""]
float first 0: [TypeError, ""can't iterate from Float""]
step kw: [[1, 3, 5], [1, 3, 5]]
");
        }

        /// <summary>
        /// Rational#to_s/inspect and Complex#to_s/inspect are US-ASCII, as MRI makes them (rb_usascii_str_new):
        /// rational.rb and complex.rb are US-ASCII sources.
        /// </summary>
        public void Rational_StringEncoding1() {
            TestOutput(@"
require 'ruby4'
p Rational(1, 2).to_s.encoding, Rational(-1, 2).inspect.encoding, Complex(1, 2).to_s.encoding, Complex(1.5, -2r).inspect.encoding
p Rational(1, 3), Complex(1.5, -2r)
", @"
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
#<Encoding:US-ASCII>
(1/3)
(1.5-(2/1)*i)
");
        }

        /// <summary>
        /// Rational as a C# type (RubyRational) with its arithmetic, comparison, #to_f and #hash in C#, and
        /// Kernel#Rational: Integer, Float, Rational and big operands, coercion, division by zero, NaN,
        /// Marshal, hash keys, the conversions and errors left to rational.rb. The expected output is CRuby's.
        /// </summary>
        public void Rational_CSharp1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
a = Rational(1, 3); b = Rational(-2, 5); big = Rational(2**70, 3); c = Rational(5)
t('add') { [a + b, a + 1, a + 2**70, a + 0.5, a + big, big + big, a - b, a - 3, b - a, c - c] }
t('mul') { [a * b, a * 3, a * 0, a * 0.5, big * big, b * -1, a * Rational(3, 1)] }
t('div') { [a / b, a / 3, a / 0.5, a.quo(b), Rational(1) / a, big / a, a / -2, a / Rational(-1, 2)] }
t('div0') { a / 0 }
t('div0r') { a / Rational(0) }
t('div0f') { a / 0.0 }
t('cmp') { [a <=> b, a <=> 1, a <=> a, a <=> 0.25, a <=> Float::NAN, a <=> ""x"", big <=> a, c <=> 5] }
t('eq') { [a == Rational(2, 6), a == b, c == 5, Rational(0) == 0, a == 1.0/3, a == ""x"", Rational(0) == 0.0, big == big] }
t('to_f') { [a.to_f, b.to_f, big.to_f, Rational(10**400, 3*10**399).to_f, Rational(1, 10**400).to_f] }
t('hash') { [a.hash == Rational(2, 6).hash, {a => 1}[Rational(1, 3)], {big => 2}[Rational(2**70, 3)], a.eql?(Rational(1, 3)), a.hash == b.hash] }
o = Object.new; def o.coerce(x) = [x, Rational(1, 2)]
t('coerce') { [a + o, a * o, a <=> o] }
t('bad') { a + ""x"" }
t('int ops') { [1 + a, 2 * a, 3 - a, 4 / a, 1.5 + a, 2**70 + a, 1 <=> a, 1 == Rational(1)] }
t('misc') { [a.numerator, a.denominator, -a, a.abs, a ** 2, a.round, a.floor, a.ceil, a.truncate, a.to_s, a.inspect, a.to_i, a.zero?, a.positive?] }
t('marshal') { [Marshal.load(Marshal.dump(a)), Marshal.load(Marshal.dump(big)), a.instance_variables, a.frozen?] }
t('sum') { (1..10).sum { |i| Rational(1, i) } }
t('ints') { [Rational(1, 3), Rational(2, 4), Rational(-2, -4), Rational(2, -4), Rational(0, 5), Rational(5), Rational(-5), Rational(2**70, 2**68), Rational(6, 2**70)] }
t('zero') { Rational(1, 0) }
t('rat') { [Rational(Rational(1, 2)), Rational(Rational(1, 2), 3), Rational(Rational(1, 2), 1), Rational(1, Rational(1, 2))] }
t('str') { [Rational(""1/3""), Rational(""0.75""), Rational(""x"", exception: false), Rational(1.5), Rational(nil, exception: false)] }
t('nil') { Rational(nil) }
t('nil2') { Rational(1, nil) }
t('arity0') { Rational() }
t('arity3') { Rational(1, 2, 3) }
t('arity4') { Rational(1, 2, 3, 4) }
t('kw') { [Rational(1, 2, exception: false), Rational(""1/2"", exception: true)] }
t('badkw') { Rational(1, exception: 1) }
t('Kernel.') { Kernel.Rational(3, 9) }
t('arity') { method(:Rational).arity }
t('int32 edge') { [Rational(2**31 - 1, 2**31 - 2) + Rational(-2**31, 2**31 - 1), Rational(-2**31, 1) * Rational(-2**31, 1), Rational(2**31, 3) / Rational(-2**31, 7), Rational(-2**31, 2**31 - 1) <=> Rational(2**31 - 1, 2**31 - 2), Rational(2**31 - 1) + (2**31 - 1), Rational(2**31, 1) + 1, Rational(-2**31, 3) - Rational(2**31 - 1, 5), Rational(2**31 - 1, -(2**31)), (-2**31) ** -1, (-2**31) ** -2] }
t('class') { [Rational(1, 3).class, Rational(4, 2).denominator.class] }
", @"
add: [(-1/15), (4/3), (3541774862152233910273/3), 0.8333333333333333, (1180591620717411303425/3), (2361183241434822606848/3), (11/15), (-8/3), (-11/15), (0/1)]
mul: [(-2/15), (1/1), (0/1), 0.16666666666666666, (1393796574908163946345982392040522594123776/9), (2/5), (1/1)]
div: [(-5/6), (1/9), 0.6666666666666666, (-5/6), (3/1), (1180591620717411303424/1), (-1/6), (-2/3)]
div0: [ZeroDivisionError, ""divided by 0""]
div0r: [ZeroDivisionError, ""divided by 0""]
div0f: Infinity
cmp: [1, -1, 0, 1, nil, nil, 1, 0]
eq: [true, false, true, true, true, false, true, true]
to_f: [0.3333333333333333, -0.4, 3.935305402391371e+20, 3.3333333333333335, 0.0]
hash: [true, 1, 2, true, false]
coerce: [(5/6), (1/6), -1]
bad: [TypeError, ""String can't be coerced into Rational""]
int ops: [(4/3), (2/3), (8/3), (12/1), 1.8333333333333333, (3541774862152233910273/3), 1, true]
misc: [1, 3, (-1/3), (1/3), (1/9), 0, 0, 1, 0, ""1/3"", ""(1/3)"", 0, false, true]
marshal: [(1/3), (1180591620717411303424/3), [], true]
sum: (7381/2520)
ints: [(1/3), (1/2), (1/2), (-1/2), (0/1), (5/1), (-5/1), (4/1), (3/590295810358705651712)]
zero: [ZeroDivisionError, ""divided by 0""]
rat: [(1/2), (1/6), (1/2), (2/1)]
str: [(1/3), (3/4), nil, (3/2), nil]
nil: [TypeError, ""can't convert nil into Rational""]
nil2: [TypeError, ""can't convert nil into Rational""]
arity0: [ArgumentError, ""wrong number of arguments (given 0, expected 1..2)""]
arity3: [ArgumentError, ""wrong number of arguments (given 3, expected 1..2)""]
arity4: [ArgumentError, ""wrong number of arguments (given 4, expected 1..2)""]
kw: [(1/2), (1/2)]
badkw: [ArgumentError, ""expected true or false as exception: 1""]
Kernel.: (1/3)
arity: -1
int32 edge: [(1/4611686011984936962), (4611686018427387904/1), (-7/3), -1, (4294967294/1), (2147483649/1), (-17179869181/15), (-2147483647/2147483648), (-1/2147483648), (1/4611686018427387904)]
class: [Rational, Integer]
");
        }

        /// <summary>
        /// Integer#** in C# with what it hands rational.rb (__ir_pow_slow__): a negative exponent (a Rational),
        /// a negative base to a fractional power (a Complex), coercion, and MRI's answers for 0 ** NaN and
        /// Bignum exponents. The expected output is CRuby's.
        /// </summary>
        public void Integer_Power1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
t('int') { [3 ** 5, 2 ** 62, 2 ** 64, 3 ** 0, 0 ** 0, (-2) ** 3, 10 ** 20] }
t('neg') { [3 ** -2, 1 ** -5, (-1) ** -3, (-1) ** -4, 2 ** -1, (2**70) ** -1, (-3) ** -3] }
t('zero neg') { 0 ** -1 }
t('float') { [3 ** 0.5, 4 ** 0.5, 0 ** -1.5, 0 ** Float::NAN, 1 ** Float::NAN, 2 ** Float::INFINITY, (-2) ** 2.0, (-8) ** (1.0/3), (-2) ** Float::NAN, (2**70) ** 0.5, (-(2**70)) ** 0.5] }
t('rational') { [2 ** Rational(1, 2), 4 ** Rational(1, 2), 2 ** Rational(3)] }
t('complex') { [2 ** Complex(1, 1), 2 ** Complex(2, 0)] }
t('coerce') { o = Object.new; def o.coerce(x) = [x, 3]; 2 ** o }
t('bad') { 2 ** ""x"" }
t('big exp') { [1 ** (2**70), (-1) ** (2**70), 0 ** (2**70)] }
t('big neg exp') { [2 ** -(2**70)] }
t('pow') { [3.pow(5), 3.pow(-2), 3.pow(5, 7), (2**70).pow(2)] }
t('method') { [3.method(:**).arity, 2.method(:**).owner] }
", @"
int: [243, 4611686018427387904, 18446744073709551616, 1, 1, -8, 100000000000000000000]
neg: [(1/9), 1, -1, 1, (1/2), (1/1180591620717411303424), (-1/27)]
zero neg: [ZeroDivisionError, ""divided by 0""]
float: [1.7320508075688772, 2.0, Infinity, 0.0, 1.0, Infinity, 4.0, (1.0000000000000002+1.7320508075688772i), (NaN+NaN*i), 34359738368.0, (0.0+34359738368.0i)]
rational: [1.4142135623730951, 2.0, (8/1)]
complex: [(1.5384778027279442+1.2779225526272695i), (4+0i)]
coerce: 8
bad: [TypeError, ""String can't be coerced into Integer""]
big exp: [1, 1, 0]
big neg exp: [ArgumentError, ""exponent is too large""]
pow: [243, (1/9), 5, 1393796574908163946345982392040522594123776]
method: [1, Integer]
");
        }

        /// <summary>
        /// Random::Formatter#random_number (SecureRandom's) with a range: an endless or beginless one is
        /// Errno::EDOM, as random.c has it (it answered a Float in [0, 1)); a backwards one still falls back
        /// to a Float, a non-numeric one is ArgumentError.
        /// </summary>
        public void Random_FormatterRanges1() {
            TestOutput(@"
require 'ruby4'
require 'securerandom'
[1.., ..1, 1.0.., (nil..nil), ('a'..), (1..0), (2..2), ('a'..'b')].each do |r|
  begin
    v = SecureRandom.random_number(r)
    p [r, v.class]
  rescue => e
    p [r, e.class]
  end
end
", @"
[1.., Errno::EDOM]
[..1, Errno::EDOM]
[1.0.., Errno::EDOM]
[nil..nil, Errno::EDOM]
[""a"".., Errno::EDOM]
[1..0, Float]
[2..2, Integer]
[""a""..""b"", ArgumentError]
");
        }

        /// <summary>
        /// Random#rand, Random.rand and Kernel#rand draw a positive Integer limit, and a Float with no argument, from the
        /// MT directly (perf/rand): the numbers are still MT19937's as CRuby draws them for a seed, a subclass's and the
        /// errors take the generator's own path, and srand changes the generator the direct path reads.
        /// </summary>
        public void Random_DirectDraws1() {
            TestOutput(@"
require 'ruby4'
srand(42)
p Array.new(6) { |i| Random.rand(i + 1) }
p Array.new(6) { |i| rand(i + 1) }
p [rand(-5), rand(2**40), Random.rand(2**70)]
r = Random.new(3)
p Array.new(6) { r.rand(10) }
p [r.rand.round(12), (Random.new(3).rand(0) rescue $!.class)]
p [(Random.rand(-3) rescue $!.class), (Random.rand(nil) rescue $!.class), (Random.rand(1, 2) rescue $!.class)]
srand(5)
p [[1, 2, 3, 4, 5, 6].shuffle, [1, 2, 3, 4, 5, 6].sample, [1, 2, 3, 4, 5, 6].sample(3)]
c = Class.new(Random)
srand(3)
a = c.rand(100)
srand(3)
p a == Random.rand(100)
p [Random.srand(11).class, Random.srand(12)]
", @"
[0, 0, 0, 2, 2, 4]
[0, 0, 2, 1, 2, 2]
[2, 375095422324, 648271470142454775447]
[8, 9, 3, 8, 8, 0]
[0.569311327435, ArgumentError]
[ArgumentError, ArgumentError, ArgumentError]
[[6, 3, 5, 2, 1, 4], 4, [1, 2, 6]]
true
[Integer, 11]
");
        }

        /// <summary>
        /// Data#hash, #==, #eql?, #deconstruct and #to_h read the members' values from the stored layout (perf/data): the
        /// recursion guard only for values that can lead back to a Data (a String subclass's #== and a string's own can), the
        /// same hash, and a NaN member equal to itself,
        /// as CRuby's rb_equal answers for the same object.
        /// </summary>
        public void Data_LayoutValues1() {
            TestOutput(@"
require 'ruby4'
D = Data.define(:x, :y)
E = Data.define(:x, :y)
d = D.new(x: 1, y: 2)
p [D.new(x: 1, y: ""s"").hash == D.new(x: 1, y: ""s"").hash, d.hash == E.new(x: 1, y: 2).hash, d.hash == D.new(x: 1, y: 3).hash]
a = []
r = D.new(x: a, y: 1)
a << r
p [r.hash.class, D.new(x: D.new(x: 1, y: 2), y: nil).hash == D.new(x: D.new(x: 1, y: 2), y: nil).hash]
p [d == D.new(x: 1, y: 2), d == E.new(x: 1, y: 2), d == D.new(x: 1.0, y: 2), d.eql?(D.new(x: 1.0, y: 2)), d.eql?(D.new(x: 1, y: 2))]
o = Object.new
def o.==(_) = true
p [D.new(x: o, y: 1) == D.new(x: 2, y: 1), D.new(x: 2, y: 1) == D.new(x: o, y: 1)]
n = Float::NAN
p [D.new(x: n, y: 1) == D.new(x: n, y: 1), D.new(x: n, y: 1).eql?(D.new(x: n, y: 1))]
p [d.to_h, d.to_h { |key, v| [key.to_s, v * 2] }, d.to_h.equal?(d.to_h), d.deconstruct]
p({ D.new(x: 1, y: 2) => :v }[D.new(x: 1, y: 2)])
p Class.new(D).new(x: 1, y: 2).to_h
class Evil < String
  def ==(_) = $d1 == $d2
  def eql?(_) = $d1.eql?($d2)
  def hash = $d1.hash
end
$d1 = D.new(x: Evil.new(""a""), y: 1)
$d2 = D.new(x: Evil.new(""a""), y: 1)
p [$d1 == $d2, $d1.eql?($d2), $d1.hash.class]
s = +""a""
def s.==(_) = $e1 == $e2
$e1 = D.new(x: s, y: 1)
$e2 = D.new(x: +""a"", y: 1)
p $e1 == $e2
", @"
[true, false, false]
[Integer, true]
[true, false, true, false, true]
[true, true]
[true, true]
[{x: 1, y: 2}, {""x"" => 2, ""y"" => 4}, false, [1, 2]]
:v
{x: 1, y: 2}
[true, true, Integer]
true
");
        }

        /// <summary>
        /// Struct#to_h reads the member list and the slots, with a block yielding each member and value from its own
        /// loop, as rb_struct_to_h does (perf/structtoh): not a subclass's own #[], #members or #each_pair, and each value
        /// as the loop comes to its slot, so a block that sets a later member yields the new value.
        /// </summary>
        public void Struct_ToHashSlots1() {
            TestOutput(@"
require 'ruby4'
S = Struct.new(:x, :y)
s = S.new(1, 2)
p [s.to_h, s.to_h { |k, v| [k.to_s, v] }, s.to_h(&->(k, v) { [v, k] })]
p [Class.new(S) { def [](_) = 99 }.new(1, 2).to_h, Class.new(S) { def members = [:p, :q] }.new(1, 2).to_h]
p Class.new(S) { def each_pair = yield(:z, 0) }.new(1, 2).to_h { |a, b| [a, b] }
p [(s.to_h { |k, _| k } rescue $!.class), (s.to_h { |k, _| [k] } rescue $!.message), s.to_h { break 42 }]
p [Struct.new(:a, :b, keyword_init: true).new(a: 1, b: 2).to_h, s.to_h.equal?(s.to_h)]
t = S.new(1, 2)
p [t.to_h { |k, v| t.y = 99 if k == :x; [k, v] }, Class.new(S) { def [](_) = 99 }.new(1, 2).to_h { |k, v| [k, v] }]
", @"
[{x: 1, y: 2}, {""x"" => 1, ""y"" => 2}, {1 => :x, 2 => :y}]
[{x: 1, y: 2}, {x: 1, y: 2}]
{x: 1, y: 2}
[TypeError, ""element has wrong array length (expected 2, was 1)"", 42]
[{a: 1, b: 2}, false]
[{x: 1, y: 99}, {x: 1, y: 2}]
");
        }

        /// <summary>
        /// Array#difference, #union and #intersection with one argument are the C# #-, #| and #& on the receiver, under
        /// private aliases (perf/aryset): a plain Array for a subclass, and a program's own Array#- is not called, as in
        /// CRuby's rb_ary_difference_multi.
        /// </summary>
        public void Array_SetOperationsOneArgument1() {
            TestOutput(@"
require 'ruby4'
a = [1, 2, 2, 3, 4, nil, 1.0]
p [a.difference([2, 4]), a.difference, a.difference([1], [3]), [1, 1.0].difference([1])]
p [a.union([5, 2]), [1, 1, 2].union, [1].union([2, 1], [3]), a.intersection([2, 4, 9]), [1, 2, 3].intersection([2, 3], [3])]
sub = Class.new(Array)
p [sub.new([1, 2]).difference([1]).class, sub.new([1, 2]).union([3]).class, sub.new([1, 2]).intersection([1]).class]
p [(a.difference(nil) rescue $!.class), (a.union(5) rescue $!.class)]
class Array
  alias __saved_minus -
  remove_method :-
  def -(_) = :redefined
end
r = [1, 2].difference([1])
class Array
  remove_method :-
  alias - __saved_minus
end
p r
", @"
[[1, 3, nil, 1.0], [1, 2, 2, 3, 4, nil, 1.0], [2, 2, 4, nil, 1.0], [1.0]]
[[1, 2, 3, 4, nil, 1.0, 5], [1, 2], [1, 2, 3], [2, 4], [3]]
[Array, Array, Array]
[TypeError, TypeError]
[2]
");
        }

        /// <summary>
        /// Hash#compact copies and deletes with the core's own #dup and #delete_if and tests for nil itself, as
        /// rb_hash_compact does (perf/hcompact): a subclass's #dup or #delete_if and a value's #nil? are not called. The
        /// test's Proc is a hidden constant that no constant reflection sees and a program's own IR_NIL_VALUE is not hidden by.
        /// </summary>
        public void Hash_CompactCore1() {
            TestOutput(@"
require 'ruby4'
p [{a: 1, b: nil, c: false, d: 2}.compact, {}.compact]
h = Hash.new(5)
h[:a] = nil
h[:b] = 1
c = h.compact
p [c, c.default, c[:zz]]
o = Object.new
def o.nil? = true
p({a: o}.compact.size)
sub = Class.new(Hash) { def dup = :mine }
p sub.new.merge!(a: nil, b: 1).compact
sub2 = Class.new(Hash) { def delete_if = :mine }
p sub2.new.merge!(a: nil, b: 1).compact
c = {a: nil, b: 1}.freeze.compact
p [c, c.frozen?]
IR_NIL_VALUE = :mine
class MyHash < Hash; p IR_NIL_VALUE; end
p [Hash.constants, Hash.const_defined?(:NIL_VALUE__), (Hash::NIL_VALUE__ rescue $!.message)]
p MyHash.new.merge!(a: nil, b: 1).compact
", @"
[{a: 1, c: false, d: 2}, {}]
[{b: 1}, 5, 5]
1
{b: 1}
{b: 1}
[{b: 1}, false]
:mine
[[], false, ""uninitialized constant Hash::NIL_VALUE__""]
{b: 1}
");
        }

        /// <summary>
        /// Hash#fetch_values looks each key up with the core's #key? and #[], as rb_hash_fetch_values does (perf/fvalues):
        /// a subclass's own #key? or #[] does not change the answer; the block, the KeyError and its receiver and key as before.
        /// </summary>
        public void Hash_FetchValuesCore1() {
            TestOutput(@"
require 'ruby4'
h = {a: 1, b: nil, ""s"" => 2}
p [h.fetch_values(:a, :b), h.fetch_values, h.fetch_values(:a, :zz) { |k| k.to_s * 2 }]
begin
  h.fetch_values(:a, :zz)
rescue KeyError => e
  p [e.message, e.receiver.equal?(h), e.key]
end
p [(h.fetch_values(""x"" * 80) rescue $!.message), Hash.new(5).fetch_values, (Hash.new(5).fetch_values(:q) rescue $!.class)]
p [Class.new(Hash) { def key?(_) = false }.new.merge!(a: 1).fetch_values(:a), Class.new(Hash) { def [](_) = 99 }.new.merge!(a: 1).fetch_values(:a)]
p h.fetch_values(:zz) { break 5 }
", @"
[[1, nil], [], [1, ""zzzz""]]
[""key not found: :zz"", true, :zz]
[""key not found: \""xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx..."", [], KeyError]
[[1], [1]]
5
");
        }

        /// <summary>
        /// Data#deconstruct_keys answers Symbol keys from the members' Hash (perf/datadk): the same keys in the same
        /// order, the stop at the first that is not a member, and other keys through the conversions as before.
        /// </summary>
        public void Data_DeconstructKeysSymbols1() {
            TestOutput(@"
require 'ruby4'
D = Data.define(:x, :y)
d = D.new(x: 1, y: 2)
p [d.deconstruct_keys([:x]), d.deconstruct_keys([:x, :y]), d.deconstruct_keys([]), d.deconstruct_keys(nil)]
p [d.deconstruct_keys([:z, :x]), d.deconstruct_keys([:x, :z]), d.deconstruct_keys([:x, :y, :z]), d.deconstruct_keys([:x, ""y""])]
p [(d.deconstruct_keys([1]) rescue $!.class), (d.deconstruct_keys(:x) rescue $!.class)]
r = case d
    in {x: Integer => v, y:} then [v, y]
    end
p r
", @"
[{x: 1}, {x: 1, y: 2}, {}, {x: 1, y: 2}]
[{}, {x: 1}, {}, {x: 1, ""y"" => 2}]
[TypeError, TypeError]
[1, 2]
");
        }

        /// <summary>
        /// Data#deconstruct_keys(nil) and Struct#deconstruct_keys(nil) answer the members' Hash (rb_struct_to_h), not what a
        /// redefined #to_h returns, and neither reads a member through a redefined reader. Expected output is CRuby 4.0's.
        /// </summary>
        public void Data_DeconstructKeysToH1() {
            TestOutput(@"
require 'ruby4'
D = Data.define(:a, :b) do
  def to_h; {x: 1}; end
end
d = D.new(a: 1, b: 2)
p d.deconstruct_keys(nil)
p d.deconstruct_keys([:a])
p d.deconstruct
case d
in {a: 1, b:} then p b
end
S = Struct.new(:a, :b) do
  def to_h; {x: 1}; end
end
s = S.new(1, 2)
p s.deconstruct_keys(nil), s.deconstruct_keys([:b])
case s
in {a:} then p a
end
E = Data.define(:a)
class E2 < E
  def a; :redef; end
  def to_h; {}; end
end
p E2.new(a: 1).deconstruct_keys(nil)
", @"
{a: 1, b: 2}
{a: 1}
[1, 2]
2
{a: 1, b: 2}
{b: 2}
1
{a: 1}
");
        }

        /// <summary>
        /// The URI parser IronRuby patches (its \g calls written out) has MRI's constants and no others: the
        /// pieces the patch builds its host pattern from were public constants of URI::RFC3986_Parser.
        /// </summary>
        public void URI_PatchedParserConstants1() {
            TestOutput(@"
require 'ruby4'
require 'uri'
p URI::RFC3986_Parser.constants.sort
p URI('http://[::1.2.3.4]:80/x').host, URI('http://10.0.0.255/').host, URI('//[v1.x]/').host
", @"
[:FRAGMENT, :HOST, :RFC3986_URI, :RFC3986_relative_ref, :SCHEME, :SEG, :SEG_NC, :USERINFO]
""[::1.2.3.4]""
""10.0.0.255""
""[v1.x]""
");
        }

        /// <summary>
        /// Two corners of ruby4.rb's Ruby versions of what MRI writes in C: ObjectSpace::WeakKeyMap is not
        /// Marshal-able (it dumped its table), and String#each_line's enumerator shows the chomp: it was given
        /// even when it is false (it left `(chomp: false)` out).
        /// </summary>
        public void Ruby4_WeakKeyMapMarshalEachLine1() {
            TestOutput(@"
require 'ruby4'
m = ObjectSpace::WeakKeyMap.new
m['k'] = 1
begin; Marshal.dump(m); rescue TypeError => e; p e.message; end
p m.respond_to?(:marshal_dump)
p ""a\nb"".each_line(chomp: false), ""a\nb"".each_line(chomp: true), ""a"".each_line, ""a"".each_line('x', chomp: true)
p ""a\nb"".each_line(chomp: false).to_a, ""a\nb"".each_line(chomp: true).to_a
", @"
""no _dump_data is defined for class ObjectSpace::WeakKeyMap""
false
#<Enumerator: ""a\nb"":each_line(chomp: false)>
#<Enumerator: ""a\nb"":each_line(chomp: true)>
#<Enumerator: ""a"":each_line>
#<Enumerator: ""a"":each_line(""x"", chomp: true)>
[""a\n"", ""b""]
[""a"", ""b""]
");
        }

        /// <summary>
        /// Range#min, #max, #include? and #member? in C#, with what they hand the prelude: an Integer or Float
        /// range answered from its endpoints, Strings, blocks, counts, endless and beginless ranges, a break
        /// from the block and a subclass's own #max. The expected output is CRuby's.
        /// </summary>
        // Integer#step over Fixnums loops in C# (Integer.cs); everything else is the prelude's.
        // MatchData#string keeps a String subclass and answers a frozen subject itself.
        public void Integer_StepMatchString1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
def c(*args, **kw); a = []; r = 1.step(*args, **kw) { |v| a << v }; [r, a]; end
t('fixnum') { [c(10), c(10, 3), c(0), [10.step(1, -4) { }, 7.step(1, -4).to_a]] }
t('break') { [1.step(100) { |v| break v * 2 if v == 7 }, 1.step(100, 2) { |v| break :x if v > 7 }] }
def m; 1.step(100) { |v| return v if v == 3 }; :no; end
t('return') { m }
t('edges') { a = []; (2**31-3).step(2**31-1, 5) { |v| a << v }; (-2**31+2).step(-2**31, -7) { |v| a << v }; (2**31-2).step(2**31-1) { |v| a << v }; a }
t('kw') { [c(by: 2, to: 9), c(9, by: 4), c(2.0, 0.5), c(2, 0.5)] }
t('bignum') { a = []; (2**70).step(2**70+2) { |v| a << v }; a }
t('enum') { [1.step(10).class, 1.step(10, 3).to_a, 1.step(by: 2).first(2), 1.step(10).size, 1.step(3).map { |x| x * 2 }] }
t('zero') { 1.step(10, 0) { } }
t('zero enum') { 1.step(10, 0) }
t('string step') { 1.step(10, ""x"") { } }
t('arity') { 1.step(1, 2, 3) { } }
t('unknown kw') { 1.step(foo: 1) { } }
t('twice') { 1.step(3, to: 4) { } }
class S < String; end
t('md subclass') { m = /b/.match(S.new(""abc"")); [m.string.class, m.string.frozen?] }
t('md frozen') { f = ""xyz"".freeze; [/y/.match(f).string.equal?(f), (f =~ /z/; $~.string.equal?(f))] }
t('md mutated') { s = +""abc""; m = s.match(/b/); s << ""d""; [m.string, m.pre_match, m.post_match, m.string.frozen?] }
", @"
fixnum: [[1, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]], [1, [1, 4, 7, 10]], [1, []], [10, [7, 3]]]
break: [14, :x]
return: 3
edges: [2147483645, -2147483646, 2147483646, 2147483647]
kw: [[1, [1, 3, 5, 7, 9]], [1, [1, 5, 9]], [1, [1.0, 1.5, 2.0]], [1, [1.0, 1.5, 2.0]]]
bignum: [1180591620717411303424, 1180591620717411303425, 1180591620717411303426]
enum: [Enumerator::ArithmeticSequence, [1, 4, 7, 10], [1, 3], 10, [2, 4, 6]]
zero: [ArgumentError, ""step can't be 0""]
zero enum: [ArgumentError, ""step can't be 0""]
string step: [ArgumentError, ""comparison of String with 0 failed""]
arity: [ArgumentError, ""wrong number of arguments (given 3, expected 0..2)""]
unknown kw: [ArgumentError, ""unknown keyword: :foo""]
twice: [ArgumentError, ""to is given twice""]
md subclass: [S, true]
md frozen: [true, true]
md mutated: [""abc"", ""a"", ""c"", true]
");
        }

        public void Range_MinMaxInclude1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
t('max') { [(1..10).max, (1...10).max, (5..1).max, (1...1).max, (1..1).max, ('a'..'e').max, ('a'...'e').max, (1.0..2.5).max, (1..2.5).max, (..5).max, (...5).max] }
t('min') { [(1..10).min, (1...10).min, (5..1).min, (1...1).min, ('a'..'e').min, (1.5..3).min, (1..).min] }
t('max n') { [(1..10).max(3), (1...10).max(2), (1..10).min(3), ('a'..'e').max(2), (..5).max(2)] }
t('max block') { [(1..10).max { |a, b| b <=> a }, (1..10).min { |a, b| b <=> a }, (1..10).max(2) { |a, b| b <=> a }] }
t('break') { (1..10).max { |a, b| break :brk } }
t('endless max') { (1..).max }
t('beginless min') { (..5).min }
t('float excl max') { (1.0...2.0).max }
t('minmax') { [(1..10).minmax, (1..10).minmax { |a, b| b <=> a }] }
t('include') { r = (1..10); [r.include?(5), r.include?(10), (1...10).include?(10), r.include?(0), r.include?(5.5), r.member?(3), r.include?(""a""), (1.0..2.0).include?(1.5), (1.0...2.0).include?(2), (1..2.0).include?(2), (1.0..2.0).include?(Float::NAN), (1..Float::INFINITY).include?(10**30)] }
t('include str') { [('a'..'z').include?('m'), ('a'..'z').include?('cc'), ('a'..'z').member?('z')] }
r = ('a'..'z'); x = ('a'...'z'); d = ('0'..'9'); w = ('A'..'z')
p [r.include?('m'), r.include?('a'), r.include?('z'), x.include?('z'), r.include?('cc'), r.include?(''), r.include?('A'), r.member?('q'), d.include?('5'), w.include?('_'), w.include?('['), ('z'..'a').include?('m'), r.include?(""é""), ('a'..'e').include?(:c), r.include?('m'.b), Class.new(String).new('k').then { |s| r.include?(s) }, ('a'..'zz').include?('cc'), ('aa'..'b').include?('az')]
t('include endless') { [(1..).include?(10**20), (..5).include?(3), (1..nil).include?(0)] }
t('include obj') { (Time.at(0)..Time.at(10)).include?(Time.at(5)) }
t('include beginless str') { (..'z').include?('a') }
t('case') { case 5 when 1..3 then :a when 4..6 then :b end }
t('sub') { Class.new(Range) { def max; :mine; end }.new(1, 3).max }
t('respond') { [(1..2).respond_to?(:__max__), (1..2).respond_to?(:include?), Range.instance_method(:max).arity, Range.instance_method(:include?).arity] }
", @"
max: [10, 9, nil, nil, 1, ""e"", ""d"", 2.5, 2.5, 5, 4]
min: [1, 1, nil, nil, ""a"", 1.5, 1]
max n: [[10, 9, 8], [9, 8], [1, 2, 3], [""e"", ""d""], [5, 4]]
max block: [1, 10, [1, 2]]
break: :brk
endless max: [RangeError, ""cannot get the maximum of endless range""]
beginless min: [RangeError, ""cannot get the minimum of beginless range""]
float excl max: [TypeError, ""cannot exclude non Integer end value""]
minmax: [[1, 10], [10, 1]]
include: [true, true, false, false, true, true, false, true, false, true, false, true]
include str: [true, false, true]
[true, true, true, false, false, false, false, true, true, true, true, false, false, false, true, true, true, false]
include endless: [true, true, false]
include obj: true
include beginless str: [TypeError, ""cannot determine inclusion in beginless/endless ranges""]
case: :b
sub: :mine
respond: [false, true, -1, 1]
");
        }

        /// <summary>
        /// Kernel#binding called through a Method object (Method#call, bind, bind_call, to_proc) has no
        /// Ruby caller to bind, and MRI raises RuntimeError; send and an alias still bind the caller.
        /// </summary>
        public void Method_BindingNonRubyCaller1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  r = yield
  p [l, r.class, (r.local_variable_get(:x) rescue $!.class)]
rescue => e
  p [l, e.class, e.message]
end
x = 1
p x
t(:send) { send(:binding) }
t(:__send__) { __send__(:binding) }
t(:public_send) { public_send(:binding) }
t(:method_call) { method(:binding).call }
t(:bind_call) { Kernel.instance_method(:binding).bind_call(self) }
t(:to_proc) { method(:binding).to_proc.call }
t(:unbound_bind) { Kernel.instance_method(:binding).bind(self).call }
t(:instance_eval) { instance_eval { binding } }
t(:tap) { [1].map(&method(:binding)) rescue $! }
class Object; alias bnd binding; end
t(:alias) { bnd }
t(:alias_method) { method(:bnd).call }
t(:singleton) { Kernel.method(:binding).call }
t(:caught) { begin; method(:binding).call; rescue RuntimeError => e; e.class.ancestors.include?(StandardError); end }
", @"
1
[:send, Binding, 1]
[:__send__, Binding, 1]
[:public_send, NoMethodError, ""private method 'binding' called for main""]
[:method_call, RuntimeError, ""Cannot create Binding object for non-Ruby caller""]
[:bind_call, RuntimeError, ""Cannot create Binding object for non-Ruby caller""]
[:to_proc, RuntimeError, ""Cannot create Binding object for non-Ruby caller""]
[:unbound_bind, RuntimeError, ""Cannot create Binding object for non-Ruby caller""]
[:instance_eval, Binding, 1]
[:tap, ArgumentError, NoMethodError]
[:alias, Binding, 1]
[:alias_method, RuntimeError, ""Cannot create Binding object for non-Ruby caller""]
[:singleton, RuntimeError, ""Cannot create Binding object for non-Ruby caller""]
[:caught, TrueClass, NoMethodError]
");
        }

        /// <summary>
        /// A Method made of a `public :m' (or `private :m') entry has that module as #owner, but MRI's #unbind resolves
        /// the entry to the inherited body: the UnboundMethod's owner is the body's. An alias keeps its own owner.
        /// </summary>
        public void Method_UnbindForwarder1() {
            TestOutput(@"
class OwnerBase; def privm = 1; def pubm = 2; private :privm; end
class OwnerSub < OwnerBase; public :privm; private :pubm; alias_method :al, :privm; end
o = OwnerSub.new
[:privm, :al].each do |n|
  m = o.method(n); u = m.unbind
  p [n, m.owner, m.name, m.original_name, u.owner, u.name, u.original_name, u.bind(o).call]
end
p OwnerSub.instance_method(:pubm).owner, OwnerSub.instance_method(:pubm).bind_call(o), OwnerSub.new.public_method(:privm).unbind.owner
p OwnerSub.private_instance_methods(false), OwnerSub.public_instance_methods(false).sort
", @"
[:privm, OwnerSub, :privm, :privm, OwnerBase, :privm, :privm, 1]
[:al, OwnerSub, :al, :privm, OwnerSub, :al, :privm, 1]
OwnerSub
2
OwnerBase
[:pubm]
[:al, :privm]
");
        }

        /// <summary>
        /// Method#to_proc's lambda is located where Method#source_location says the method is: nowhere for a core
        /// method that is C in MRI, though the prelude writes it in Ruby.
        /// </summary>
        public void Method_ToProcSourceLocation1() {
            TestOutput(@"
require 'ruby4'
def mine = 1
define_method(:dm) { 2 }
p method(:puts).to_proc.source_location, method(:then).to_proc.source_location == method(:then).source_location
p method(:mine).to_proc.source_location == method(:mine).source_location, method(:dm).to_proc.source_location == method(:dm).source_location
p [1].method(:each_slice).to_proc.source_location, 1.method(:+).to_proc.source_location, :upcase.to_proc.source_location
", @"
nil
true
true
true
nil
nil
nil
");
        }

        /// <summary>
        /// A core method CRuby writes in Ruby is located where CRuby's is, file and line, whether IronRuby writes it in
        /// its prelude (Kernel#then) or in C# (Integer#times).
        /// </summary>
        public void Method_InternalSourceLine1() {
            TestOutput(@"
require 'ruby4'
p method(:then).source_location, method(:tap).source_location, 3.method(:times).source_location, Kernel.instance_method(:frozen?).source_location
p method(:then).to_proc.source_location, Integer.instance_method(:times).source_location, [].method(:each).source_location
p 3.method(:times).inspect, Kernel.instance_method(:then).inspect
", @"
[""<internal:kernel>"", 121]
[""<internal:kernel>"", 89]
[""<internal:numeric>"", 255]
[""<internal:kernel>"", 67]
[""<internal:kernel>"", 121]
[""<internal:numeric>"", 255]
nil
""#<Method: Integer#times() <internal:numeric>:255>""
""#<UnboundMethod: Kernel#then() <internal:kernel>:121>""
");
        }

        /// <summary>
        /// A string instance_eval or class_eval sees and sets its caller's $~ and $_ (and so $1, $`), as MRI's do: they are
        /// the frame's, not the eval's.
        /// </summary>
        public void Eval_InstanceEvalSpecialVariables1() {
            TestOutput(@"
require 'ruby4'
def m1
  ""ab"" =~ /(b)/
  [instance_eval(""$~&.to_a""), instance_eval(""$1""), binding.eval(""$~&.to_a""), eval(""$1""), instance_eval { $1 }, binding.eval(""$`"")]
end
p m1
def m2
  $_ = ""line""
  [instance_eval(""$_""), binding.eval(""$_""), eval(""$_""), instance_exec { $_ }]
end
p m2
def m3
  ""xy"" =~ /y/
  o = Object.new
  [o.instance_eval(""$~&.to_s""), Object.class_eval(""$~&.to_s""), o.instance_exec { $~&.to_s }]
end
p m3
""zz"" =~ /z/
p instance_eval(""$~&.to_s""), binding.eval(""$~&.to_s"")
def m4 = (instance_eval(""'q' =~ /q/""); $~&.to_s)
p m4
def h1(s) = (s =~ /(\w)/; instance_eval(""$1""))
def h2(s) = (s =~ /(\w)/; Object.class_eval(""$~&.[](1)""))
def h3(s)
  $_ = s
  instance_eval(""$_"")
end
def h4(s) = (instance_eval(""s =~ /(\\w)/""); $1)
r = nil
3000.times { |i| r = [h1(""a#{i % 3}""), h2(""b""), h3(""c#{i % 2}""), h4(""d"")] }
p r
", @"
[[""b"", ""b""], ""b"", [""b"", ""b""], ""b"", ""b"", ""a""]
[""line"", ""line"", ""line"", ""line""]
[""y"", ""y"", ""y""]
""z""
""z""
""q""
[""a"", ""b"", ""c1"", ""d""]
");
        }

        /// <summary>
        /// A method with optional positional parameters and keywords (`def m(a, b = 2, k: 3)') keeps its
        /// optionals as optional parameters; a keyword call that leaves one out has its keyword hash moved
        /// into place before the defaults run, in the generic body and in the JIT's entry (the loop at the
        /// end runs the methods specialized). Arity errors name the positionals and required keywords as
        /// MRI does, and #parameters lists required keywords first. The expected output is CRuby's.
        /// </summary>
        public void Method_OptionalAndKeywordParameters1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
def m1(a, b = 2, k: 3) = [a, b, k]
def m2(a, b = 2, c = a + b, k: 3, j:) = [a, b, c, k, j]
def m3(a, b = {x: 1}, **kw) = [a, b, kw]
def m4(b = 1, k: 2) = [b, k]
def m5(a, b = nil, exception: true) = [a, b, exception]
t(1) { [m1(1), m1(1, 5), m1(1, k: 9), m1(1, 5, k: 9)] }
t(2) { m1(1, {k: 9}) }
t(3) { m1(1, 5, {k: 9}) }
t(4) { m1(1, 5, 6) }
t(5) { m1(k: 1) }
t(6) { m1() }
t(7) { m1(1, z: 2) }
t(8) { [m2(1, j: 0), m2(1, 4, j: 0), m2(1, 4, 5, j: 0, k: 7)] }
t(9) { m2(1, 4) }
t(10) { m2(1, 4, 5, 6, j: 0) }
t(11) { [m3(1), m3(1, z: 2), m3(1, {y: 2}), m3(1, {y: 2}, z: 3), m3(1, **{})] }
t(12) { h = {k: 7}; [m1(1, **h), m1(1, 2, **h), m4, m4(5), m4(k: 6), m4(5, k: 6), m4({k: 6})] }
t(13) { [m5(1), m5(""1"", 16), m5(1, exception: false), m5(1, 2, exception: false)] }
t(14) { [method(:m1).arity, method(:m2).arity, method(:m3).arity, method(:m4).arity, method(:m1).parameters, method(:m2).parameters] }
class P; def s(a, b = 2, k: 3) = [:p, a, b, k]; end
class C < P; def s(a, b = 5, k: 4); super; end; end
class D < P; def s(a, b = 5, k: 4); b = 9; k = 8; super; end; end
t(15) { [C.new.s(1), C.new.s(1, 2), C.new.s(1, k: 0), D.new.s(1)] }
def nil_kw(a, b = 1, k: 2) = [a, b, k]
t(16) { [nil_kw(1, nil), nil_kw(nil), nil_kw(1, nil, k: nil)] }
t(18) { send(:m1, 1, k: 4) }
t(19) { method(:m1).call(1, k: 4) }
t(20) { pr = method(:m1).to_proc; [pr.(1), pr.(1, k: 2)] }
o = Object.new
def o.each_pair(x = 1, sep: "",""); ""#{x}#{sep}""; end
t(21) { [o.each_pair, o.each_pair(2), o.each_pair(sep: "";""), o.each_pair(3, sep: ""|"")] }
def opt_hash_default(a, b = {}, k: 1) = [a, b, k]
t(22) { [opt_hash_default(1), opt_hash_default(1, {z: 1}), opt_hash_default(1, k: 2)] }
1000.times { m1(1, k: 2); m1(1); m1(1, 2) }
t(23) { [m1(1), m1(1, 5), m1(1, k: 9), m1(1, 5, k: 9)] }
# every case again after the JIT has specialized the methods
def n1(a, b = 2, k: 3) = [a, b, k]
def n2(a, b = 2, c = 7, k: 3, j:) = [a, b, c, k, j]
def n4(b = 1, k: 2) = [b, k]
def m6(a, b = 1.5, k: :x) = [a, b, k]
def mi(a, b = 2, k: 3) = a + b + k
r = nil
3000.times do |i|
  r = [n1(1), n1(1, 5), n1(1, k: 9), n1(1, 5, k: 9), n2(1, j: 0), n2(1, 4, j: 0), n2(1, 4, 5, j: 0, k: 7),
       m4, n4(5), n4(k: 6), n4(5, k: 6), n4({k: 6}), m6(1), m6(1, 2.5), m6(1, k: :y), mi(1), mi(1, 2, k: 4), mi(i, k: i)]
end
p r
t(1) { n1(k: 1) }
t(2) { n1(1, {k: 9}) }
t(3) { n1(1, 5, 6) }
t(4) { n1(1, z: 2) }
t(5) { n2(1, 4) }
t(6) { mi(1, ""x"") }
t(7) { mi(""a"", k: 1) }
t(8) { n1({k: 1}) }
t(9) { n4({k: 6}, k: 1) }
def kwreq_order(a, k: 1, j:) = 1
t(24) { method(:kwreq_order).parameters }
def mand_only(a, k: 1) = 1
t(25) { [(mand_only rescue $!.message), (mand_only(1, 2) rescue $!.message)] }
", @"
1: [[1, 2, 3], [1, 5, 3], [1, 2, 9], [1, 5, 9]]
2: [1, {k: 9}, 3]
3: [ArgumentError, ""wrong number of arguments (given 3, expected 1..2)""]
4: [ArgumentError, ""wrong number of arguments (given 3, expected 1..2)""]
5: [ArgumentError, ""wrong number of arguments (given 0, expected 1..2)""]
6: [ArgumentError, ""wrong number of arguments (given 0, expected 1..2)""]
7: [ArgumentError, ""unknown keyword: :z""]
8: [[1, 2, 3, 3, 0], [1, 4, 5, 3, 0], [1, 4, 5, 7, 0]]
9: [ArgumentError, ""missing keyword: :j""]
10: [ArgumentError, ""wrong number of arguments (given 4, expected 1..3; required keyword: j)""]
11: [[1, {x: 1}, {}], [1, {x: 1}, {z: 2}], [1, {y: 2}, {}], [1, {y: 2}, {z: 3}], [1, {x: 1}, {}]]
12: [[1, 2, 7], [1, 2, 7], [1, 2], [5, 2], [1, 6], [5, 6], [{k: 6}, 2]]
13: [[1, nil, true], [""1"", 16, true], [1, nil, false], [1, 2, false]]
14: [-2, -3, -2, -1, [[:req, :a], [:opt, :b], [:key, :k]], [[:req, :a], [:opt, :b], [:opt, :c], [:keyreq, :j], [:key, :k]]]
15: [[:p, 1, 5, 4], [:p, 1, 2, 4], [:p, 1, 5, 0], [:p, 1, 9, 8]]
16: [[1, nil, 2], [nil, 1, 2], [1, nil, nil]]
18: [1, 2, 4]
19: [1, 2, 4]
20: [[1, 2, 3], [1, 2, 2]]
21: [""1,"", ""2,"", ""1;"", ""3|""]
22: [[1, {}, 1], [1, {z: 1}, 1], [1, {}, 2]]
23: [[1, 2, 3], [1, 5, 3], [1, 2, 9], [1, 5, 9]]
[[1, 2, 3], [1, 5, 3], [1, 2, 9], [1, 5, 9], [1, 2, 7, 3, 0], [1, 4, 7, 3, 0], [1, 4, 5, 7, 0], [1, 2], [5, 2], [1, 6], [5, 6], [{k: 6}, 2], [1, 1.5, :x], [1, 2.5, :x], [1, 1.5, :y], 6, 7, 6000]
1: [ArgumentError, ""wrong number of arguments (given 0, expected 1..2)""]
2: [1, {k: 9}, 3]
3: [ArgumentError, ""wrong number of arguments (given 3, expected 1..2)""]
4: [ArgumentError, ""unknown keyword: :z""]
5: [ArgumentError, ""missing keyword: :j""]
6: [TypeError, ""String can't be coerced into Integer""]
7: [TypeError, ""no implicit conversion of Integer into String""]
8: [{k: 1}, 2, 3]
9: [{k: 6}, 1]
24: [[:req, :a], [:keyreq, :j], [:key, :k]]
25: [""wrong number of arguments (given 0, expected 1)"", ""wrong number of arguments (given 2, expected 1)""]
");
        }

        /// <summary>
        /// Kernel#Integer and #Float in C# (the cases they answer themselves and the ones they hand to
        /// the prelude), Integer#round/floor/ceil/truncate of a Fixnum in long arithmetic, Range#first
        /// and #last without a count, the lazily inspected ArithmeticSequence, and the Float loop of
        /// #step in C#, break and return included. The expected output is CRuby's.
        /// </summary>
        public void Kernel_ConversionsRoundingStep1() {
            TestOutput(@"
require 'ruby4'
def t(l); r = begin; yield; rescue => e; [e.class, e.message]; end; puts ""#{l}: #{r.inspect}""; end
t('Integer nil radix') { Integer(""10"", nil) }
t('Integer float radix') { [Integer(""10"", 8.9), Integer(""z"", 8.9, exception: false)] }
o = Object.new; def o.to_int; 16; end
t('Integer to_int radix') { Integer(""ff"", o) }
t('Integer radix non-string') { [Integer(12, 16, exception: false), (Integer(12, 16) rescue $!.message)] }
t('Integer nil') { [Integer(nil, exception: false), (Integer(nil) rescue $!.message)] }
t('Integer 3 args') { Integer(""1"", 2, 3) }
t('Integer 4 args') { Integer(""1"", 2, 3, 4) }
t('Float 2 args') { Float(1, 2) }
t('Integer unknown keyword') { Integer(""1"", foo: 1) }
t('Float unknown keyword') { Float(""1"", foo: 1) }
t('Integer braced hash') { Integer(""1"", {exception: false}) }
t('arity') { [method(:Integer).arity, method(:Float).arity] }
t('Integer values') { [Integer(4.7), Integer(-4.7), Integer(1e30), Integer(2**70), Integer(""0x1f""), Integer(""1_000""), Integer("" 42 "")] }
t('Integer failures') { [Integer(Float::NAN, exception: false), (Integer(Float::NAN) rescue $!.class), Integer(""zz"", exception: false), Integer(""zz"", 36)] }
t('Float values') { [Float(1), Float(2**70), Float(""1.5""), Float(""x"", exception: false), Float(nil, exception: false), (Float(nil) rescue $!.class), Float(""1e3""), (Float("""") rescue $!.class)] }
f = 1.5
t('Float identity') { Float(f).equal?(f) }
t('Kernel.') { [Kernel.Integer(""7""), Kernel.Float(""1"")] }
t('bad exception') { Integer(""1"", exception: 1) }
t('true radix') { Integer(""1"", true) }
t('utf16') { Integer(""12"".encode(""UTF-16LE""), exception: false) }
t('to_i') { r = Object.new; def r.to_i; 3; end; [Integer(r), Integer(Rational(7, 2)), Float(Rational(7, 2))] }
t('round') { [12345.round(-2), 12350.round(-2), -12350.round(-2), 12350.round(-2, half: :even), 12350.round(-2, half: :down), 25.round(-1, half: :even), 2147483647.round(-9), -2147483648.floor(-9), 5.ceil(-18), 5.ceil(-19), -5.floor(-19), 5.round(-25), 12345.truncate(-3), -12345.truncate(-3), 7.round(2)] }
t('round as a hash key') { {-3000000000 => :hit}[-2147483648.floor(-9)] }
t('first/last') { [(1..10).first, (1...10).last, (1..10).first(3), (1..10).last(3), (..5).last(2), (...5).last(3), ('a'..'e').last(2)] }
t('beginless first') { (..5).first }
t('endless last') { (1..).last }
t('step inspect') { r = (1..10); [(r % 3).inspect, r.step(3).inspect, r.step.inspect, 1.step(10, 3).inspect, 1.step(by: 2, to: 5).inspect, 1.0.step(2.0, 0.5).inspect, (r % 3).to_a] }
t('float step') { a = []; 1.0.step(2.0, 0.3) { |x| a << x }; 2.0.step(1.0, -0.5) { |x| a << x }; (1.0...2.0).step(0.5) { |x| a << x }; a }
t('float step break') { [1.0.step(2.0, 0.5) { |x| break x * 10 if x > 1.2 }, 1.0.step(2.0, 0.5) { }, (1.0..2.0).step(0.5).map { |x| x * 2 }] }
def float_step_return; 1.0.step(5.0, 1.0) { |x| return x if x == 3.0 }; :no; end
t('float step return') { float_step_return }
", @"
Integer nil radix: [TypeError, ""no implicit conversion from nil to integer""]
Integer float radix: [8, nil]
Integer to_int radix: 255
Integer radix non-string: [nil, ""base specified for non string value""]
Integer nil: [nil, ""can't convert nil into Integer""]
Integer 3 args: [ArgumentError, ""wrong number of arguments (given 3, expected 1..2)""]
Integer 4 args: [ArgumentError, ""wrong number of arguments (given 4, expected 1..2)""]
Float 2 args: [ArgumentError, ""wrong number of arguments (given 2, expected 1)""]
Integer unknown keyword: [ArgumentError, ""unknown keyword: :foo""]
Float unknown keyword: [ArgumentError, ""unknown keyword: :foo""]
Integer braced hash: [TypeError, ""no implicit conversion of Hash into Integer""]
arity: [-2, -2]
Integer values: [4, -4, 1000000000000000019884624838656, 1180591620717411303424, 31, 1000, 42]
Integer failures: [nil, FloatDomainError, nil, 1295]
Float values: [1.0, 1.1805916207174113e+21, 1.5, nil, nil, TypeError, 1000.0, ArgumentError]
Float identity: true
Kernel.: [7, 1.0]
bad exception: [ArgumentError, ""expected true or false as exception: 1""]
true radix: [TypeError, ""no implicit conversion of true into Integer""]
utf16: [Encoding::CompatibilityError, ""ASCII incompatible encoding: UTF-16LE""]
to_i: [3, 3, 3.5]
round: [12300, 12400, -12400, 12400, 12300, 20, 2000000000, -3000000000, 1000000000000000000, 10000000000000000000, -10000000000000000000, 0, 12000, -12000, 7]
round as a hash key: :hit
first/last: [1, 10, [1, 2, 3], [8, 9, 10], [4, 5], [2, 3, 4], [""d"", ""e""]]
beginless first: [RangeError, ""cannot get the first element of beginless range""]
endless last: [RangeError, ""cannot get the last element of endless range""]
step inspect: [""((1..10).%(3))"", ""((1..10).step(3))"", ""((1..10).step)"", ""(1.step(10, 3))"", ""(1.step(by: 2, to: 5))"", ""(1.0.step(2.0, 0.5))"", [1, 4, 7, 10]]
float step: [1.0, 1.3, 1.6, 1.9, 2.0, 1.5, 1.0, 1.0, 1.5]
float step break: [15.0, 1.0, [2.0, 3.0, 4.0]]
float step return: 3.0
");
        }

        /// <summary>
        /// Kernel#Integer and #Float with exception: false answer nil from the C# parser instead of
        /// raising and rescuing; a String in an ASCII-incompatible encoding is refused either way,
        /// and Float names a NUL. Array#inject over Fixnums, Array#minmax as [min, max], and
        /// Enumerable#zip with an Integer Range worked out from the index.
        /// </summary>
        public void Kernel_ConversionsInjectZip1() {
            TestOutput(@"
require 'ruby4'
def t(label)
  r = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{label}: #{r.inspect}""
end
['123', ' 0x1A ', '0b101', '1_000', '1__0', '', '  ', 'x', '12x', ""1\0"", '-0o17', '0d19', '08', '+5', 'ff'].each do |s|
  t(""Integer #{s.inspect}"") { [Integer(s, exception: false), Integer(s, 16, exception: false), Float(s, exception: false)] }
end
['1.5', '1e3', '.5', '1_0.5', 'Infinity', 'NaN', '0x1p3', ' 2.5 ', '1e', ""1\0""].each do |s|
  t(""Float #{s.inspect}"") { Float(s, exception: false) }
  t(""Float! #{s.inspect}"") { Float(s) }
end
t('radix 99') { Integer('1', 99, exception: false) }
u = '12'.encode('UTF-16LE')
t('utf16') { [(Integer(u) rescue $!.class), (Integer(u, exception: false) rescue $!.class), (Float(u, exception: false) rescue $!.class)] }
t('nil') { Integer(nil, exception: false) }
[1.5, -2.9, 1e20, Float::NAN, Float::INFINITY].each { |f| t(""Integer(#{f})"") { [(Integer(f) rescue $!.class), Integer(f, exception: false)] } }
a = [1, 2, 3, 2**62, 2**62]
t('inject +') { [a.inject(:+), a.inject(10, :+), [].inject(:+), [].inject(5, :+), [1, 2.5, 3].inject(:+), ([1, 'a'].inject(:+) rescue $!.class)] }
t('inject sym') { [[2, 3, 4].inject(:*), [1, 2].inject('+'), %w[a b c].inject(:+), (1..4).inject(:+), [3].inject(:+)] }
t('inject block') { [[1, 2, 3].inject { |s, x| s * 10 + x }, [1, 2, 3].inject(100) { |s, x| s - x }, [1, 2, 3].inject { |s, x| break s * 7 if x == 3; s + x }] }
t('inject subclass') { Class.new(Array) { def each; yield 9; end }.new([1, 2]).inject(:+) }
t('minmax') { [[3, 1, 2].minmax, [].minmax, %w[b a].minmax, [1.5, 1, 2**70].minmax, [3, 1, 2].minmax { |x, y| y <=> x }, ([1, nil].minmax rescue $!.class)] }
t('zip') { [(1..5).zip(1..3), (1..5).zip(2...4), (1..4).zip(10..), (1..3).zip(5..1), (1..3).zip(2**64..2**64 + 1), (1..3).zip('a'..'b')] }
t('zip block') { r = []; [(1..3).zip(4..6) { |x| r << x }, r] }
t('zip subclass') { (1..2).zip(Class.new(Range) { def each; yield 42; end }.new(1, 5)) }
t('zip singleton') { r = (1..3).dup; def r.each; yield 42; end; (1..2).zip(r) }
t('zip readers') { [(r = (1..3).dup; def r.begin; 10; end; (0..1).zip(r)), (r = (1..3).dup; def r.end; 1; end; (0..2).zip(r)), (r = (1..3).dup; def r.exclude_end?; true; end; (0..3).zip(r))] }
", @"
Integer ""123"": [123, 291, 123.0]
Integer "" 0x1A "": [26, 26, 26.0]
Integer ""0b101"": [5, 45313, nil]
Integer ""1_000"": [1000, 4096, 1000.0]
Integer ""1__0"": [nil, nil, nil]
Integer """": [nil, nil, nil]
Integer ""  "": [nil, nil, nil]
Integer ""x"": [nil, nil, nil]
Integer ""12x"": [nil, nil, nil]
Integer ""1\u0000"": [nil, nil, nil]
Integer ""-0o17"": [-15, nil, nil]
Integer ""0d19"": [19, 3353, nil]
Integer ""08"": [nil, 8, 8.0]
Integer ""+5"": [5, 5, 5.0]
Integer ""ff"": [nil, 255, nil]
Float ""1.5"": 1.5
Float! ""1.5"": 1.5
Float ""1e3"": 1000.0
Float! ""1e3"": 1000.0
Float "".5"": 0.5
Float! "".5"": 0.5
Float ""1_0.5"": 10.5
Float! ""1_0.5"": 10.5
Float ""Infinity"": nil
Float! ""Infinity"": [ArgumentError, ""invalid value for Float(): \""Infinity\""""]
Float ""NaN"": nil
Float! ""NaN"": [ArgumentError, ""invalid value for Float(): \""NaN\""""]
Float ""0x1p3"": 8.0
Float! ""0x1p3"": 8.0
Float "" 2.5 "": 2.5
Float! "" 2.5 "": 2.5
Float ""1e"": nil
Float! ""1e"": [ArgumentError, ""invalid value for Float(): \""1e\""""]
Float ""1\u0000"": nil
Float! ""1\u0000"": [ArgumentError, ""string for Float contains null byte""]
radix 99: [ArgumentError, ""invalid radix 99""]
utf16: [Encoding::CompatibilityError, Encoding::CompatibilityError, Encoding::CompatibilityError]
nil: nil
Integer(1.5): [1, 1]
Integer(-2.9): [-2, -2]
Integer(1.0e+20): [100000000000000000000, 100000000000000000000]
Integer(NaN): [FloatDomainError, nil]
Integer(Infinity): [FloatDomainError, nil]
inject +: [9223372036854775814, 9223372036854775824, nil, 5, 6.5, TypeError]
inject sym: [24, 3, ""abc"", 10, 3]
inject block: [123, 94, 21]
inject subclass: 9
minmax: [[1, 3], [nil, nil], [""a"", ""b""], [1, 1180591620717411303424], [3, 1], ArgumentError]
zip: [[[1, 1], [2, 2], [3, 3], [4, nil], [5, nil]], [[1, 2], [2, 3], [3, nil], [4, nil], [5, nil]], [[1, 10], [2, 11], [3, 12], [4, 13]], [[1, nil], [2, nil], [3, nil]], [[1, 18446744073709551616], [2, 18446744073709551617], [3, nil]], [[1, ""a""], [2, ""b""], [3, nil]]]
zip block: [nil, [[1, 4], [2, 5], [3, 6]]]
zip subclass: [[1, 42], [2, nil]]
zip singleton: [[1, 42], [2, nil]]
zip readers: [[[0, 1], [1, 2]], [[0, 1], [1, 2], [2, 3]], [[0, 1], [1, 2], [2, 3], [3, nil]]]
");
        }

        /// <summary>
        /// StringIO's line readers after the bare gets got an overload of its own, a one-byte
        /// separator is looked for as a byte, and chomp: cuts the line where it is; lineno counts
        /// the lines read and not the nil at the end. Also the byte side of a fresh literal, which
        /// learns it is ASCII rather than being switched to bytes to find out.
        /// </summary>
        public void StringIO_LineReaders1() {
            TestOutput(@"
require 'ruby4'
require 'stringio'
def t(label)
  r = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{label}: #{r.inspect}""
end
src = ""one\r\ntwo\n\n\nthréeéx\nlast""
[[], [""\n""], [""e""], [""é""], [""éx""], [""""], [nil], [3], [""o"", 2], [""\r\n""]].each do |a|
  t(""gets #{a.inspect}"") { s = StringIO.new(src); r = []; while l = s.gets(*a); r << l; end; [r, $_, s.lineno] }
  t(""gets chomp #{a.inspect}"") { s = StringIO.new(src); r = []; while l = s.gets(*a, chomp: true); r << l; end; r }
  t(""readlines chomp #{a.inspect}"") { StringIO.new(src).readlines(*a, chomp: true) }
  t(""each_line chomp #{a.inspect}"") { StringIO.new(src).each_line(*a, chomp: true).to_a }
end
t(""binary sep"") { StringIO.new(""a\xFFb\xFFc"".b).readlines(""\xFF"".b, chomp: true) }
t(""gets bare"") { s = StringIO.new(""x\ny""); [s.gets, s.gets, s.gets, $_] }
t(""frozen line chomp"") { s = StringIO.new(""ab\n"".freeze); l = s.gets(chomp: true); [l, l.frozen?, s.string] }
t(""chomp keeps source"") { str = +""a\nb\n""; s = StringIO.new(str); s.readlines(chomp: true); str }
# literal byte access
[""hello"", ""héllo"", """", ""\u{1F600}x""].each do |lit|
  t(""bytes #{lit.inspect}"") { x = lit.dup; [x.bytesize, x.getbyte(0), x.getbyte(1), x.bytes, x.size, x.ascii_only?, x.b, x.byteslice(1, 2)] }
end
t(""iso literal"") { x = ""caf\xE9"".force_encoding(""iso-8859-1""); [x.bytesize, x.getbyte(3), x.bytes] }
t(""utf16"") { x = ""ab"".encode(""UTF-16LE""); [x.bytesize, x.getbyte(0), x.getbyte(1), x.bytes] }
t(""io write literal"") { s = StringIO.new(+""""); s.write(""abc""); s.write(""dé""); [s.string, s.string.bytesize, s.pos] }
t(""string << then bytes"") { x = +""ab""; x << ""c""; [x.bytesize, x.getbyte(2), x.bytes] }
", @"
gets []: [[""one\r\n"", ""two\n"", ""\n"", ""\n"", ""thréeéx\n"", ""last""], nil, 6]
gets chomp []: [""one"", ""two"", """", """", ""thréeéx"", ""last""]
readlines chomp []: [""one"", ""two"", """", """", ""thréeéx"", ""last""]
each_line chomp []: [""one"", ""two"", """", """", ""thréeéx"", ""last""]
gets [""\n""]: [[""one\r\n"", ""two\n"", ""\n"", ""\n"", ""thréeéx\n"", ""last""], nil, 6]
gets chomp [""\n""]: [""one"", ""two"", """", """", ""thréeéx"", ""last""]
readlines chomp [""\n""]: [""one"", ""two"", """", """", ""thréeéx"", ""last""]
each_line chomp [""\n""]: [""one"", ""two"", """", """", ""thréeéx"", ""last""]
gets [""e""]: [[""one"", ""\r\ntwo\n\n\nthrée"", ""éx\nlast""], nil, 3]
gets chomp [""e""]: [""on"", ""\r\ntwo\n\n\nthré"", ""éx\nlast""]
readlines chomp [""e""]: [""on"", ""\r\ntwo\n\n\nthré"", ""éx\nlast""]
each_line chomp [""e""]: [""on"", ""\r\ntwo\n\n\nthré"", ""éx\nlast""]
gets [""é""]: [[""one\r\ntwo\n\n\nthré"", ""eé"", ""x\nlast""], nil, 3]
gets chomp [""é""]: [""one\r\ntwo\n\n\nthr"", ""e"", ""x\nlast""]
readlines chomp [""é""]: [""one\r\ntwo\n\n\nthr"", ""e"", ""x\nlast""]
each_line chomp [""é""]: [""one\r\ntwo\n\n\nthr"", ""e"", ""x\nlast""]
gets [""éx""]: [[""one\r\ntwo\n\n\nthréeéx"", ""\nlast""], nil, 2]
gets chomp [""éx""]: [""one\r\ntwo\n\n\nthrée"", ""\nlast""]
readlines chomp [""éx""]: [""one\r\ntwo\n\n\nthrée"", ""\nlast""]
each_line chomp [""éx""]: [""one\r\ntwo\n\n\nthrée"", ""\nlast""]
gets [""""]: [[""one\r\ntwo\n\n\n"", ""thréeéx\nlast""], nil, 2]
gets chomp [""""]: [""one\r\ntwo"", ""thréeéx\nlast""]
readlines chomp [""""]: [""one\r\ntwo"", ""thréeéx\nlast""]
each_line chomp [""""]: [""one\r\ntwo"", ""thréeéx\nlast""]
gets [nil]: [[""one\r\ntwo\n\n\nthréeéx\nlast""], nil, 1]
gets chomp [nil]: [""one\r\ntwo\n\n\nthréeéx\nlast""]
readlines chomp [nil]: [""one\r\ntwo\n\n\nthréeéx\nlast""]
each_line chomp [nil]: [""one\r\ntwo\n\n\nthréeéx\nlast""]
gets [3]: [[""one"", ""\r\n"", ""two"", ""\n"", ""\n"", ""\n"", ""thr"", ""ée"", ""éx"", ""\n"", ""las"", ""t""], nil, 12]
gets chomp [3]: [""one"", """", ""two"", """", """", """", ""thr"", ""ée"", ""éx"", """", ""las"", ""t""]
readlines chomp [3]: [""one"", """", ""two"", """", """", """", ""thr"", ""ée"", ""éx"", """", ""las"", ""t""]
each_line chomp [3]: [""one"", """", ""two"", """", """", """", ""thr"", ""ée"", ""éx"", """", ""las"", ""t""]
gets [""o"", 2]: [[""o"", ""ne"", ""\r\n"", ""tw"", ""o"", ""\n\n"", ""\nt"", ""hr"", ""é"", ""eé"", ""x\n"", ""la"", ""st""], nil, 13]
gets chomp [""o"", 2]: ["""", ""ne"", ""\r\n"", ""tw"", """", ""\n\n"", ""\nt"", ""hr"", ""é"", ""eé"", ""x\n"", ""la"", ""st""]
readlines chomp [""o"", 2]: ["""", ""ne"", ""\r\n"", ""tw"", """", ""\n\n"", ""\nt"", ""hr"", ""é"", ""eé"", ""x\n"", ""la"", ""st""]
each_line chomp [""o"", 2]: ["""", ""ne"", ""\r\n"", ""tw"", """", ""\n\n"", ""\nt"", ""hr"", ""é"", ""eé"", ""x\n"", ""la"", ""st""]
gets [""\r\n""]: [[""one\r\n"", ""two\n\n\nthréeéx\nlast""], nil, 2]
gets chomp [""\r\n""]: [""one"", ""two\n\n\nthréeéx\nlast""]
readlines chomp [""\r\n""]: [""one"", ""two\n\n\nthréeéx\nlast""]
each_line chomp [""\r\n""]: [""one"", ""two\n\n\nthréeéx\nlast""]
binary sep: [""a"", ""b"", ""c""]
gets bare: [""x\n"", ""y"", nil, nil]
frozen line chomp: [""ab"", false, ""ab\n""]
chomp keeps source: ""a\nb\n""
bytes ""hello"": [5, 104, 101, [104, 101, 108, 108, 111], 5, true, ""hello"", ""el""]
bytes ""héllo"": [6, 104, 195, [104, 195, 169, 108, 108, 111], 5, false, ""h\xC3\xA9llo"", ""é""]
bytes """": [0, nil, nil, [], 0, true, """", nil]
bytes ""😀x"": [5, 240, 159, [240, 159, 152, 128, 120], 2, false, ""\xF0\x9F\x98\x80x"", ""\x9F\x98""]
iso literal: [4, 233, [99, 97, 102, 233]]
utf16: [4, 97, 0, [97, 0, 98, 0]]
io write literal: [""abcdé"", 6, 6]
string << then bytes: [3, 99, [97, 98, 99]]
");
        }

        /// <summary>
        /// Text mode's universal newline decorator - "\r\n" and a lone "\r" are folded before the
        /// line is split - and the newline options that are decorators for the way out only
        /// (crlf, cr, and newline: :lf). POSIX only: Windows' own text mode reads "\r\n" as "\n"
        /// whatever the options say, as MRI's does there.
        /// </summary>
        public void Io_LineReaders3() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
def t(label)
  r = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{label}: #{r.inspect}""
end
u = File.join(dir, 'u.txt')
File.binwrite(u, ""a\r\nb\rc\r\n\r\nd\r"")
[['rt', {}], ['r', {universal_newline: true}], ['r', {newline: :universal}], ['r', {newline: :lf}], ['rt', {newline: :crlf}], ['rb', {}]].each do |m, kw|
  t(""#{m} #{kw.keys.inspect} #{kw.values.inspect}"") do
    File.open(u, m, **kw) do |io|
      lines = io.readlines
      io.rewind
      chars = []
      while c = io.getc; chars << c; end
      io.rewind
      [io.read, lines, chars, File.open(u, m, **kw) { |x| x.readlines('', chomp: true) }, File.open(u, m, **kw) { |x| x.readlines(2) }]
    end
  end
end
w = File.join(dir, 'w.txt')
[{newline: :lf}, {lf_newline: true}, {newline: :crlf}, {newline: :cr}, {universal_newline: true}].each do |kw|
  File.open(w, 'w', **kw) { |io| io.write(""a\r\nb\rc\n"") }
  t(""write #{kw.keys.inspect}"") { File.binread(w) }
end
", @"
rt [] []: [""a\nb\nc\n\nd\n"", [""a\n"", ""b\n"", ""c\n"", ""\n"", ""d\n""], [""a"", ""\n"", ""b"", ""\n"", ""c"", ""\n"", ""\n"", ""d"", ""\n""], [""a\nb\nc"", ""d\n""], [""a\n"", ""b\n"", ""c\n"", ""\n"", ""d\n""]]
r [:universal_newline] [true]: [""a\nb\nc\n\nd\n"", [""a\n"", ""b\n"", ""c\n"", ""\n"", ""d\n""], [""a"", ""\n"", ""b"", ""\n"", ""c"", ""\n"", ""\n"", ""d"", ""\n""], [""a\nb\nc"", ""d\n""], [""a\n"", ""b\n"", ""c\n"", ""\n"", ""d\n""]]
r [:newline] [:universal]: [""a\nb\nc\n\nd\n"", [""a\n"", ""b\n"", ""c\n"", ""\n"", ""d\n""], [""a"", ""\n"", ""b"", ""\n"", ""c"", ""\n"", ""\n"", ""d"", ""\n""], [""a\nb\nc"", ""d\n""], [""a\n"", ""b\n"", ""c\n"", ""\n"", ""d\n""]]
r [:newline] [:lf]: [""a\r\nb\rc\r\n\r\nd\r"", [""a\r\n"", ""b\rc\r\n"", ""\r\n"", ""d\r""], [""a"", ""\r"", ""\n"", ""b"", ""\r"", ""c"", ""\r"", ""\n"", ""\r"", ""\n"", ""d"", ""\r""], [""a\r\nb\rc\r\n\r\nd\r""], [""a\r"", ""\n"", ""b\r"", ""c\r"", ""\n"", ""\r\n"", ""d\r""]]
rt [:newline] [:crlf]: [""a\r\nb\rc\r\n\r\nd\r"", [""a\r\n"", ""b\rc\r\n"", ""\r\n"", ""d\r""], [""a"", ""\r"", ""\n"", ""b"", ""\r"", ""c"", ""\r"", ""\n"", ""\r"", ""\n"", ""d"", ""\r""], [""a\r\nb\rc\r\n\r\nd\r""], [""a\r"", ""\n"", ""b\r"", ""c\r"", ""\n"", ""\r\n"", ""d\r""]]
rb [] []: [""a\r\nb\rc\r\n\r\nd\r"", [""a\r\n"", ""b\rc\r\n"", ""\r\n"", ""d\r""], [""a"", ""\r"", ""\n"", ""b"", ""\r"", ""c"", ""\r"", ""\n"", ""\r"", ""\n"", ""d"", ""\r""], [""a\r\nb\rc\r\n\r\nd\r""], [""a\r"", ""\n"", ""b\r"", ""c\r"", ""\n"", ""\r\n"", ""d\r""]]
write [:newline]: ""a\nb\nc\n""
write [:lf_newline]: ""a\nb\nc\n""
write [:newline]: ""a\r\r\nb\rc\r\n""
write [:newline]: ""a\r\rb\rc\r""
write [:universal_newline]: ""a\r\nb\rc\n""
");
        }

        /// <summary>
        /// The line readers' arguments as MRI's rb_io_getline_args reads them, lineno as
        /// rb_io_getline_0 counts it (a read cut short by the limit is not a line), the open
        /// options IO.foreach and IO.readlines pass on, and binmode: true. Files with a "\r" in
        /// them are read "rb": Windows' text mode reads "\r\n" as "\n", as MRI's does there.
        /// </summary>
        public void Io_LineReaders2() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
f = File.join(dir, 'a.txt')
File.binwrite(f, ""one\r\ntwo\n\n\nthree\nlast"")
o = Object.new; def o.to_str; 'o'; end
i = Object.new; def i.to_int; 2; end
def t(label)
  r = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{label}: #{r.inspect}""
end
[[[o], {}], [[o], {chomp: true}], [[i], {}], [[i], {chomp: true}], [[nil, i], {}], [[o, i], {chomp: true}],
 [[1, 2, 3], {}], [['x', 2, 3], {chomp: true}], [[nil, nil], {chomp: true}], [[1], {chomp: true, foo: 1}], [[0], {}]].each_with_index do |(a, kw), n|
  t(""gets #{n}"") { File.open(f, 'rb') { |io| [io.gets(*a, **kw), io.gets(*a, **kw), $_, io.lineno] } }
  t(""readline #{n}"") { File.open(f, 'rb') { |io| io.readline(*a, **kw) } }
end
t('gets positional hash') { File.open(f, 'rb') { |io| io.gets({chomp: true}) } }
[[3], ['e', 2], ['', 5], [""\n"", 4], [nil, 4]].each do |a|
  t(""lineno #{a.inspect}"") { File.open(f, 'rb') { |io| x = []; while l = io.gets(*a); x << io.lineno; end; x } }
  t(""each_line lineno #{a.inspect}"") { File.open(f, 'rb') { |io| io.each_line(*a).map { io.lineno } } }
  t(""readlines lineno #{a.inspect}"") { File.open(f, 'rb') { |io| io.readlines(*a); [io.lineno, $.] } }
end
g = File.join(dir, 'l1.txt')
File.binwrite(g, ""caf\xE9\n"".b)
t('foreach encoding') { IO.foreach(g, encoding: 'iso-8859-1:utf-8').map { |l| [l, l.encoding.to_s] } }
t('readlines encoding') { IO.readlines(g, encoding: 'iso-8859-1:utf-8', chomp: true) }
t('readlines external') { IO.readlines(g, external_encoding: 'iso-8859-1').map { |l| l.encoding.to_s } }
t('readlines binmode') { IO.readlines(g, binmode: true).map { |l| l.encoding.to_s } }
t('File.open binmode') { File.open(g, binmode: true) { |io| io.gets.encoding.to_s } }
", @"
gets 0: [""o"", ""ne\r\ntwo"", ""ne\r\ntwo"", 2]
readline 0: ""o""
gets 1: ["""", ""ne\r\ntw"", ""ne\r\ntw"", 2]
readline 1: """"
gets 2: [""on"", ""e\r"", ""e\r"", 0]
readline 2: ""on""
gets 3: [""on"", ""e\r"", ""e\r"", 0]
readline 3: ""on""
gets 4: [""on"", ""e\r"", ""e\r"", 0]
readline 4: ""on""
gets 5: ["""", ""ne"", ""ne"", 1]
readline 5: """"
gets 6: [ArgumentError, ""wrong number of arguments (given 3, expected 0..2)""]
readline 6: [ArgumentError, ""wrong number of arguments (given 3, expected 0..2)""]
gets 7: [ArgumentError, ""wrong number of arguments (given 3, expected 0..2)""]
readline 7: [ArgumentError, ""wrong number of arguments (given 3, expected 0..2)""]
gets 8: [""one\r\ntwo\n\n\nthree\nlast"", nil, nil, 1]
readline 8: ""one\r\ntwo\n\n\nthree\nlast""
gets 9: [""o"", ""n"", ""n"", 0]
readline 9: [ArgumentError, ""unknown keyword: :foo""]
gets 10: ["""", """", """", 0]
readline 10: """"
gets positional hash: [TypeError, ""no implicit conversion of Hash into Integer""]
lineno [3]: [0, 1, 1, 2, 3, 4, 4, 5, 5, 6]
each_line lineno [3]: [0, 1, 1, 2, 3, 4, 4, 5, 5, 6]
readlines lineno [3]: [6, 6]
lineno [""e"", 2]: [0, 1, 1, 1, 1, 1, 1, 2, 3, 3, 3, 4]
each_line lineno [""e"", 2]: [0, 1, 1, 1, 1, 1, 1, 2, 3, 3, 3, 4]
readlines lineno [""e"", 2]: [4, 4]
lineno ["""", 5]: [0, 1, 1, 2]
each_line lineno ["""", 5]: [0, 1, 1, 2]
readlines lineno ["""", 5]: [2, 2]
lineno [""\n"", 4]: [0, 1, 2, 3, 4, 4, 5, 5]
each_line lineno [""\n"", 4]: [0, 1, 2, 3, 4, 4, 5, 5]
readlines lineno [""\n"", 4]: [5, 5]
lineno [nil, 4]: [0, 0, 0, 0, 0, 1]
each_line lineno [nil, 4]: [0, 0, 0, 0, 0, 1]
readlines lineno [nil, 4]: [1, 1]
foreach encoding: [[""café\n"", ""UTF-8""]]
readlines encoding: [""café""]
readlines external: [""ISO-8859-1""]
readlines binmode: [""ASCII-8BIT""]
File.open binmode: ""ASCII-8BIT""
");
        }

        /// <summary>
        /// IO's line and character readers chomp, convert and measure characters in the built-ins
        /// (IoOps.cs) rather than a line or a character at a time in ruby4.rb, and IO#write
        /// decides there whether a String needs converting.
        /// </summary>
        public void Io_BuiltinReaders1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
f = File.join(dir, 'a.txt')
File.binwrite(f, ""one\r\ntwo\n\n\nthree\nlast"")
o = Object.new; def o.to_str; 'o'; end
[[], [""\n""], [''], [nil], [3], ['o', 2], [o]].each do |a|
  p [a.map { |x| x.equal?(o) ? :o : x }, File.open(f, 'rb') { |io| io.readlines(*a, chomp: true) }, File.open(f, 'rb') { |io| io.each_line(*a, chomp: true).to_a }]
end
p File.open(f, 'rb') { |io| x = []; io.each_line { |l| x << l }; [x, io.lineno] }
p File.open(f, 'rb') { |io| io.each_line { |l| break l.upcase } }
p IO.foreach(f, mode: 'rb', chomp: true).to_a
p((File.open(f, 'rb') { |io| io.readlines(1, 2, 3) } rescue $!.class))
g = File.join(dir, 'u.txt')
File.binwrite(g, ""a\xC3\xA9\xE2\x82\xAC\xE9b\xF0\x9F"".b)
p File.open(g, 'r:utf-8') { |io| x = []; while c = io.getc; x << c; end; x }
p File.open(g, 'r:utf-8') { |io| io.each_char.to_a.size }
p File.open(g, 'rb') { |io| [io.getc, io.readchar, io.getbyte, io.readbyte] }
p File.open(g, 'r:iso-8859-1:utf-8') { |io| [io.getc, io.getc, io.getc.encoding.to_s] }
p File.open(g, 'r:utf-8') { |io| io.ungetc('xy'); io.ungetc(0x41); io.ungetc(0x20AC); [io.getc, io.getc, io.getc, io.getc, io.getc] }
p((File.open(g) { |io| io.read; io.readchar } rescue $!.class))
w = File.join(dir, 'w.txt')
p File.open(w, 'wb') { |io| io.write('a', 1, :b) }
File.open(w, 'wb:iso-8859-1') { |io| io.write(""café""); io.puts('x'); io.print(""ü"") }
p File.binread(w)
", @"
[[], [""one"", ""two"", """", """", ""three"", ""last""], [""one"", ""two"", """", """", ""three"", ""last""]]
[[""\n""], [""one"", ""two"", """", """", ""three"", ""last""], [""one"", ""two"", """", """", ""three"", ""last""]]
[[""""], [""one\r\ntwo"", ""three\nlast""], [""one\r\ntwo"", ""three\nlast""]]
[[nil], [""one\r\ntwo\n\n\nthree\nlast""], [""one\r\ntwo\n\n\nthree\nlast""]]
[[3], [""one"", """", ""two"", """", """", """", ""thr"", ""ee"", ""las"", ""t""], [""one"", """", ""two"", """", """", """", ""thr"", ""ee"", ""las"", ""t""]]
[[""o"", 2], ["""", ""ne"", ""\r\n"", ""tw"", """", ""\n\n"", ""\nt"", ""hr"", ""ee"", ""\nl"", ""as"", ""t""], ["""", ""ne"", ""\r\n"", ""tw"", """", ""\n\n"", ""\nt"", ""hr"", ""ee"", ""\nl"", ""as"", ""t""]]
[[:o], ["""", ""ne\r\ntw"", ""\n\n\nthree\nlast""], ["""", ""ne\r\ntw"", ""\n\n\nthree\nlast""]]
[[""one\r\n"", ""two\n"", ""\n"", ""\n"", ""three\n"", ""last""], 6]
""ONE\r\n""
[""one"", ""two"", """", """", ""three"", ""last""]
ArgumentError
[""a"", ""é"", ""€"", ""\xE9"", ""b"", ""\xF0\x9F""]
6
[""a"", ""\xC3"", 169, 226]
[""a"", ""Ã"", ""UTF-8""]
[""€"", ""A"", ""x"", ""y"", ""a""]
EOFError
3
""caf\xE9x\n\xFC""
");
        }

        /// <summary>
        /// Range#first(n) and #last(n) of an Integer range are counted rather than walked - #last(n)
        /// built the whole range first, so (1..10**9).last(3) ran out of memory - and #last takes
        /// that path for a subclass whatever its #each, as MRI's rb_int_range_last does. Also the
        /// Integer fast paths of Range#include?, Range#step and Integer#step.
        /// </summary>
        public void Range_IntegerFastPaths1() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
[[1..10, 3], [1..10, 0], [1..10, 20], [1...10, 3], [5..1, 2], [1..1, 5], [1.., 3], [-3..-1, 2], [2**64..2**64 + 5, 2], [1..10, -1], [1.0..3.0, 2], [""a""..""e"", 2], [1..3.5, 2], [(..5), 2]].each do |r, n|
  show(""first #{r.inspect} #{n.inspect}"") { r.first(n) }
  show(""last #{r.inspect} #{n.inspect}"") { r.last(n) }
end
c = Class.new(Range) { def each; yield :x; end }
show(""sub first"") { c.new(1, 10).first(2) }
show(""sub last"") { c.new(1, 10).last(2) }
show(""big last"") { (1..10**9).last(3) }
[[1..10, 5], [1..10, 10], [1...10, 10], [1..10, 0], [1..10, 5.5], [1..10, 2**70], [5..1, 3], [1.., 10**20], [(..5), 3], [""a""..""z"", ""cc""], [1..10, ""a""]].each { |r, v| show(""include #{r.inspect} #{v.inspect}"") { [r.include?(v), r.member?(v), r === v] } }
show(""step"") { a = []; 1.step(10, 3) { |i| a << i }; a }
show(""step neg"") { a = []; 10.step(1, -4) { |i| a << i }; a }
show(""step 1"") { a = []; 1.step(3) { |i| a << i }; a }
show(""step none"") { a = []; 5.step(1) { |i| a << i }; a }
show(""step 0"") { 1.step(3, 0) { } }
show(""step float"") { a = []; 1.step(2, 0.5) { |i| a << i }; a }
show(""step flimit"") { a = []; 1.step(2.5) { |i| a << i }; a }
show(""step kw"") { a = []; 1.step(by: 2, to: 6) { |i| a << i }; a }
show(""step ret"") { x = 1.step(3) { }; x }
show(""step break"") { 1.step(10) { |i| break i * 100 if i == 3 } }
show(""step enum"") { 1.step(10, 3).to_a }
show(""step big"") { a = []; (2**64).step(2**64 + 4, 2) { |i| a << i }; a }
show(""rstep"") { a = []; (1..10).step(3) { |i| a << i }; a }
show(""rstep excl"") { a = []; (1...10).step(3) { |i| a << i }; a }
show(""rstep endless"") { a = []; (1..).step(5) { |i| a << i; break if a.size == 3 }; a }
show(""rstep ret"") { r = (1..3); r.step(1) { }.equal?(r) }
show(""rstep float"") { a = []; (1.0..2.0).step(0.5) { |i| a << i }; a }
", @"
first 1..10 3: [1, 2, 3]
last 1..10 3: [8, 9, 10]
first 1..10 0: []
last 1..10 0: []
first 1..10 20: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]
last 1..10 20: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]
first 1...10 3: [1, 2, 3]
last 1...10 3: [7, 8, 9]
first 5..1 2: []
last 5..1 2: []
first 1..1 5: [1]
last 1..1 5: [1]
first 1.. 3: [1, 2, 3]
last 1.. 3: ""RangeError: cannot get the last element of endless range""
first -3..-1 2: [-3, -2]
last -3..-1 2: [-2, -1]
first 18446744073709551616..18446744073709551621 2: [18446744073709551616, 18446744073709551617]
last 18446744073709551616..18446744073709551621 2: [18446744073709551620, 18446744073709551621]
first 1..10 -1: ""ArgumentError: negative array size (or size too big)""
last 1..10 -1: ""ArgumentError: negative array size""
first 1.0..3.0 2: ""TypeError: can't iterate from Float""
last 1.0..3.0 2: ""TypeError: can't iterate from Float""
first ""a""..""e"" 2: [""a"", ""b""]
last ""a""..""e"" 2: [""d"", ""e""]
first 1..3.5 2: [1, 2]
last 1..3.5 2: [2, 3]
first ..5 2: ""RangeError: cannot get the first element of beginless range""
last ..5 2: [4, 5]
sub first: [:x]
sub last: [:x]
big last: [999999998, 999999999, 1000000000]
include 1..10 5: [true, true, true]
include 1..10 10: [true, true, true]
include 1...10 10: [false, false, false]
include 1..10 0: [false, false, false]
include 1..10 5.5: [true, true, true]
include 1..10 1180591620717411303424: [false, false, false]
include 5..1 3: [false, false, false]
include 1.. 100000000000000000000: [true, true, true]
include ..5 3: [true, true, true]
include ""a""..""z"" ""cc"": [false, false, true]
include 1..10 ""a"": [false, false, false]
step: [1, 4, 7, 10]
step neg: [10, 6, 2]
step 1: [1, 2, 3]
step none: []
step 0: ""ArgumentError: step can't be 0""
step float: [1.0, 1.5, 2.0]
step flimit: [1.0, 2.0]
step kw: [1, 3, 5]
step ret: 1
step break: 300
step enum: [1, 4, 7, 10]
step big: [18446744073709551616, 18446744073709551618, 18446744073709551620]
rstep: [1, 4, 7, 10]
rstep excl: [1, 4, 7]
rstep endless: [1, 6, 11]
rstep ret: true
rstep float: [1.0, 1.5, 2.0]
");
        }

        /// <summary>
        /// Range#sum of Integers with an init that is not an Integer or a Float: MRI's int_range_sum adds with rb_int_plus(init, n),
        /// which asks n.coerce(init), and Integer#coerce makes a Rational a Float: (1..10).sum(1r) is 56.0.
        /// </summary>
        public void Range_SumCoercedInit1() {
            TestOutput(@"
require 'ruby4'
[1r, Rational(1,2), ""2"", 2**70, -1, Complex(1,0), 1.5].each { |i| p (1..10).sum(i) }
["""", nil, Object.new, Complex(1, 1)].each do |i|
  begin
    p (1..10).sum(i)
  rescue => e
    p [e.class, e.message]
  end
end
p (1..0).sum(1r), (5...5).sum(1r), (1...10).sum(1r), (1..10).sum(1r) { |x| x }
Integer.prepend(Module.new { def coerce(o) = [o, 100] })
p (1..10).sum(1r)
", @"
56.0
55.5
57.0
1180591620717411303479
54
56.0
56.5
[ArgumentError, ""invalid value for Float(): \""\""""]
[TypeError, ""can't convert nil into Float""]
[TypeError, ""can't convert Object into Float""]
[RangeError, ""can't convert 1+1i into Float""]
(1/1)
(1/1)
46.0
(56/1)
(101/1)
");
        }

        /// <summary>
        /// Integer#step's by:/to: keywords and Range#step over Fixnums loop in C#, and Range#first(n)/#last(n) of a plain
        /// Integer range count in C#; the edges stay the prelude's. #last(n) of a Range subclass with an #each of its own
        /// is to_a.last(n), as in MRI (rb_method_basic_definition_p). Expected output is CRuby 4.0's.
        /// </summary>
        public void Range_IntegerFastPaths2() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
M = 2**31 - 1
[{by: 3, to: 10}, {to: 3}, {by: -3, to: 1}, {by: 0, to: 3}, {by: 2, to: 1.5}, {to: M, by: 2}, {to: 3, foo: 1}].each do |kw|
  show(""step #{kw}"") { a = []; (kw[:to] == M ? M - 3 : 1).step(**kw) { |x| a << x }; a }
end
show(""step endless kw"") { a = []; 1.step(by: 2) { |x| a << x; break if a.size == 3 }; a }
show(""step to+by"") { a = []; 1.step(10, by: 3) { |x| a << x }; a }
show(""step to twice"") { 1.step(10, to: 3) { } }
show(""step kw ret"") { 1.step(by: 3, to: 10) { } }
show(""step kw break"") { 1.step(by: 3, to: 10) { |x| break x * 100 if x > 3 } }
show(""step kw big"") { a = []; 1.step(to: 2**40, by: 2**39) { |x| a << x }; a }
show(""rstep top"") { a = []; ((M - 5)..M).step(2) { |x| a << x }; a }
show(""rstep 0"") { (1..10).step(0) { } }
show(""rstep neg"") { (1..10).step(-1) { } }
show(""rstep 2 args"") { (1..10).step(1, 2) { } }
show(""rstep big step"") { a = []; (1..10).step(2**40) { |x| a << x }; a }
show(""rstep down"") { a = []; (10..1).step(2) { |x| a << x }; a }
show(""rstep string"") { a = []; (""a""..""e"").step(2) { |x| a << x }; a }
show(""rstep enum"") { (1..10).step(3).to_a }
show(""rstep %"") { ((1..10) % 3).inspect }
show(""first top"") { ((M - 2)..M).first(5) }
show(""first endless top"") { ((M - 1)..).first(4) }
show(""last bottom"") { ((-M - 1)..(-M + 1)).last(5) }
show(""first excl"") { (1...4).first(10) }
show(""last empty"") { (1...1).last(1) }
show(""first fresh"") { a = (1..5).first(3); a << 9; [a, (1..5).first(3), a.frozen?] }
plain = Class.new(Range)
own = Class.new(Range) { def each; yield :own; end }
show(""plain sub"") { [plain.new(1, 10).first(2), plain.new(1, 10).last(2), plain.new(nil, 5).last(2)] }
show(""own each"") { [own.new(1, 10).first(2), own.new(1, 10).last(2), own.new(nil, 5).last(2)] }
", @"
step {by: 3, to: 10}: [1, 4, 7, 10]
step {to: 3}: [1, 2, 3]
step {by: -3, to: 1}: [1]
step {by: 0, to: 3}: ""ArgumentError: step can't be 0""
step {by: 2, to: 1.5}: [1.0]
step {to: 2147483647, by: 2}: [2147483644, 2147483646]
step {to: 3, foo: 1}: ""ArgumentError: unknown keyword: :foo""
step endless kw: [1, 3, 5]
step to+by: [1, 4, 7, 10]
step to twice: ""ArgumentError: to is given twice""
step kw ret: 1
step kw break: 400
step kw big: [1, 549755813889]
rstep top: [2147483642, 2147483644, 2147483646]
rstep 0: ""ArgumentError: step can't be 0""
rstep neg: 1..10
rstep 2 args: ""ArgumentError: wrong number of arguments (given 2, expected 0..1)""
rstep big step: [1]
rstep down: []
rstep string: [""a"", ""c"", ""e""]
rstep enum: [1, 4, 7, 10]
rstep %: ""((1..10).%(3))""
first top: [2147483645, 2147483646, 2147483647]
first endless top: [2147483646, 2147483647, 2147483648, 2147483649]
last bottom: [-2147483648, -2147483647, -2147483646]
first excl: [1, 2, 3]
last empty: []
first fresh: [[1, 2, 3, 9], [1, 2, 3], false]
plain sub: [[1, 2], [9, 10], [4, 5]]
own each: [[:own], [:own], [:own]]
");
        }

        /// <summary>
        /// A method whose body only yields and returns over self, its parameters, locals and literals runs without a
        /// RubyMethodScope (MethodDefinition.TransformLightFrame): the literal block is the call's flow-control frame,
        /// and a scope is made only for a TracePoint hook or an exception filter. Everything a block can do to the
        /// call - break, next, return, redo, raise - and the TracePoint :call/:return events and callee_id still
        /// behave as with a scope; so does a call through an alias, and a lambda, proc, Method or Symbol passed as the block.
        /// </summary>
        public void Method_LightFrame1() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
class Foo
  def y0 = yield
  def y1(x) = yield(x)
  def y2(a, b) = yield(a, b)
  def tap1 = (yield self; self)
  def twice(x); a = yield(x); b = yield(a); b; end
  def ret_early(x); return x if x; yield; end
  def with_blk(x, &b) = yield(x)
  def nested(x) = y1(x) { |v| yield(v * 2) }   # not light (calls y1) - for comparison
end
f = Foo.new
show(""y0"") { f.y0 { 42 } }
show(""y1"") { f.y1(3) { |x| x + 1 } }
show(""y2"") { f.y2(1, 2) { |a, b| a + b } }
show(""y2 one param"") { f.y2(1, 2) { |a| a } }
show(""y1 array splat"") { f.y1([1, 2]) { |a, b| [a, b] } }
show(""tap1"") { f.tap1 { |s| s.class }.class }
show(""twice"") { f.twice(1) { |v| v * 10 } }
show(""ret_early"") { [f.ret_early(5) { :no }, f.ret_early(nil) { :yes }] }
show(""break"") { f.y1(1) { |x| break x * 100 } }
show(""break twice"") { f.twice(1) { |v| break :out if v > 5; v * 10 } }
show(""next"") { f.y1(1) { |x| next x * 7 if x; 0 } }
show(""return from block"") { def m(f) = f.y1(1) { |x| return x + 1000 }; m(f) }
show(""return twice"") { def m2(f) = (f.twice(1) { |v| return :r if v > 5; v * 10 }; :not); m2(f) }
show(""no block"") { f.y1(1) }
show(""lambda"") { f.y1(5, &->(x) { x * 3 }) }
show(""lambda arity"") { f.y2(1, 2, &->(x) { x }) }
show(""lambda break"") { f.y1(5, &->(x) { break x + 1 }) }
show(""proc"") { pr = proc { |x| x - 1 }; f.y1(5, &pr) }
show(""proc break"") { pr = proc { |x| break 9 }; f.y1(5, &pr) }
show(""method obj"") { f.y1(4, &5.method(:+)) }
show(""symbol"") { f.y1(""ab"", &:upcase) }
show(""with_blk"") { f.with_blk(2) { |x| x * x } }
show(""raise in block"") { f.y1(1) { raise ArgumentError, ""boom"" } }
show(""rescue around"") { begin; f.y1(1) { raise ""x"" }; rescue => e; e.backtrace.grep(/y1/).size; end }
show(""nested"") { f.nested(3) { |v| v + 1 } }
show(""recursion"") { def rec(f, n) = n == 0 ? 0 : f.y1(n) { |x| x + rec(f, n - 1) }; rec(f, 50) }
show(""redo"") { c = 0; f.y1(1) { |x| c += 1; redo if c < 3; c } }
show(""break from loop in block"") { f.y1(1) { |x| [1, 2].each { |i| break i }; :after } }
show(""yield in proc result"") { f.y1(1) { |x| proc { x } }.call }
show(""binding in block"") { a = 5; f.y1(a) { |x| binding.local_variable_get(:a) + x } }
show(""method_missing interplay"") { f.respond_to?(:y1) }
show(""frozen self"") { f.freeze; f.y1(1) { |x| x } }
class Foo; alias yy1 y1; end
ids = []
tp2 = TracePoint.new(:call) { |t| ids << [t.method_id, t.callee_id] if t.defined_class == Foo }
tp2.enable { f.yy1(1) { } ; f.y1(1) { } }
show(""callee_id"") { ids }
show(""enable inside block"") { ev = []; t = TracePoint.new(:return) { |x| ev << x.method_id if x.defined_class == Foo }; f.y1(1) { t.enable }; t.disable; ev }
tp_events = []
tp = TracePoint.new(:call, :return) { |t| tp_events << [t.event, t.method_id, (t.event == :return ? (t.return_value.is_a?(Foo) ? Foo : t.return_value) : nil)] if t.defined_class == Foo }
tp.enable { f.y1(7) { |x| x * 2 }; f.tap1 { } }
show(""tracepoint call/return"") { tp_events }
", @"
y0: 42
y1: 4
y2: 3
y2 one param: 1
y1 array splat: [1, 2]
tap1: Foo
twice: 100
ret_early: [5, :yes]
break: 100
break twice: :out
next: 7
return from block: 1001
return twice: :r
no block: ""LocalJumpError: no block given (yield)""
lambda: 15
lambda arity: ""ArgumentError: wrong number of arguments (given 2, expected 1)""
lambda break: 6
proc: 4
proc break: ""LocalJumpError: break from proc-closure""
method obj: 9
symbol: ""AB""
with_blk: 4
raise in block: ""ArgumentError: boom""
rescue around: 1
nested: 7
recursion: 1275
redo: 3
break from loop in block: :after
yield in proc result: 1
binding in block: 10
method_missing interplay: true
frozen self: 1
callee_id: [[:y1, :yy1], [:y1, :y1]]
enable inside block: [:y1]
tracepoint call/return: [[:call, :y1, nil], [:return, :y1, 14], [:call, :tap1, nil], [:return, :tap1, Foo]]
");
        }

        /// <summary>
        /// A light frame (see Method_LightFrame1) also takes instance variable reads and writes and constant reads, whose
        /// helpers are handed the declaring scope instead of a method scope: the runtime is the same, and a method scope
        /// has no module, so a constant lookup from it starts at the declaring scope anyway. Constructors and accessors,
        /// frozen receivers, class-level and BasicObject instance variables, lexical, ::top-level and A::B constants,
        /// const_missing, a redefined constant and autoload behave as they do with a scope.
        /// </summary>
        public void Method_LightFrame2() {
            TestOutput(@"
require 'ruby4'
def show(l); v = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message}""; end; puts ""#{l}: #{v.inspect}""; end
X = :top
module Outer
  X = :outer
  LIMIT = 10
  class Pt
    def initialize(x, y); @x = x; @y = y; end
    def x = @x
    def x=(v); @x = v; end
    def pair = [@x, @y]          # array literal: not light (fine either way)
    def unset = @nope
    def limit = LIMIT
    def lex = X
    def top = ::X
    def qual = Outer::LIMIT
    def missing = NOPE_CONST
    def chain = Outer::Pt
    def ytwo = yield(@x, @y)
  end
  class << self
    def sing_x = X
  end
end
class Outer::Pt
  def lex2 = X        # lexical scope here is top-level (class Outer::Pt), so X is :top
end
p1 = Outer::Pt.new(1, 2)
show(""ctor"") { [p1.x, p1.pair] }
show(""setter"") { p1.x = 5; p1.x }
show(""unset ivar"") { p1.unset }
show(""frozen setter"") { q = Outer::Pt.new(1, 2).freeze; begin; q.x = 3; rescue FrozenError => e; [e.class, e.receiver.equal?(q)]; end }
show(""constants"") { [p1.limit, p1.lex, p1.top, p1.qual, p1.chain, p1.lex2, Outer.sing_x] }
show(""const_missing"") { p1.missing }
show(""const_missing hook"") { class Outer::Pt; def self.const_missing(n) = ""cm:#{n}""; end; p1.missing }
show(""redefined const"") { Outer.send(:remove_const, :LIMIT); Outer.const_set(:LIMIT, 20); p1.limit }
show(""ytwo"") { p1.ytwo { |a, b| a + b } }
class Cls
  @count = 7
  def self.count = @count
  def self.count=(v); @count = v; end
end
show(""class ivar"") { Cls.count = Cls.count + 1; Cls.count }
class BO < BasicObject
  def initialize(v); @v = v; end
  def v = @v
end
show(""basicobject"") { BO.new(3).v }
m = Module.new do
  def self.k = X
end
show(""module new"") { m.k }
S1 = Struct.new(:a) do
  def twice_a = @twice
end
show(""struct ivar"") { S1.new(1).twice_a }
o = Object.new
def o.sing = @s
o.instance_variable_set(:@s, 9)
show(""singleton ivar"") { o.sing }
show(""ivars on frozen string"") { s = +""abc""; def s.iv = @iv; s.iv }
show(""ivar on integer receiver via instance_exec"") { 5.instance_exec { @z } }
show(""autoload const"") { module AL; autoload :Thing, ""/nonexistent/thing""; def self.get = Thing; end; AL.get }
show(""tracepoint ctor"") { ev = []; tp = TracePoint.new(:call, :return) { |t| ev << [t.event, t.method_id] if t.defined_class == Outer::Pt }; tp.enable { Outer::Pt.new(1, 2).x }; ev }
", @"
ctor: [1, [1, 2]]
setter: 5
unset ivar: nil
frozen setter: [FrozenError, true]
constants: [10, :outer, :top, 10, Outer::Pt, :top, :outer]
const_missing: ""NameError: uninitialized constant Outer::Pt::NOPE_CONST""
const_missing hook: ""cm:NOPE_CONST""
redefined const: 20
ytwo: 7
class ivar: 8
basicobject: 3
module new: :top
struct ivar: nil
singleton ivar: 9
ivars on frozen string: nil
ivar on integer receiver via instance_exec: nil
autoload const: ""LoadError: cannot load such file -- /nonexistent/thing""
tracepoint ctor: [[:call, :initialize], [:return, :initialize], [:call, :x], [:return, :x]]
");
        }

        /// <summary>
        /// A scope-free block and a light-frame method keep their locals in CLR variables rather than in a tuple allocated on
        /// every call (ScopeBuilder.TryUseRegisterLocals). The tuple is made with the scope, when a TracePoint hook asks for one,
        /// and from then on the body reads and writes its locals there: a Binding sees the values the body assigned, also one
        /// kept past the event, and a local set through it is what the body reads next. Interpreted and compiled bodies agree.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void Block_RegisterLocals1() {
            TestOutput(@"
require 'ruby4'
class RL
  def y1(x) = yield(x)
  def y3 = yield(1, 2, 3)
  def keep(a, &b) = b
  def locs(a); b = a; c = b; [a, b, c]; end
end
o = RL.new
r = 40.times.map { |i| [o.y1(i) { |y| y }, o.y3 { |a, b, c| a = b; [a, b, c] }, o.locs(i), o.keep(i) { i }.call] }
p r.first, r.last
p o.y3 { |a, b| x = a; x = b if x; x }
pr = proc { |x| x }
l = lambda { |x, y| y }
p 40.times.map { |i| [pr.call(i), pr.call([i, 1]), l.call(1, i)] }.last
lines = []
t1 = TracePoint.new(:line) { |t| lines << t.binding.local_variables.select { |v| %i[a b c].include?(v) }.map { |v| t.binding.local_variable_get(v) } if t.path == __FILE__ }
t1.enable { o.y3 { |a, b, c|
  a = 9
  [a, b, c] } }
p lines.reject(&:empty?)
v = nil
t2 = TracePoint.new(:line) { |t| t.binding.local_variable_set(:a, 42) if t.lineno == __LINE__ + 2 }
t2.enable { o.y1(1) { |a|
  v = a } }
p v
kept = nil
t3 = TracePoint.new(:line) { |t| kept ||= t.binding if t.lineno == __LINE__ + 2 }
t3.enable { o.y1(1) { |a|
  a = 2
  a = 3 } }
p kept.local_variable_get(:a)
calls = []
t4 = TracePoint.new(:call, :b_call) { |t| calls << [t.event, t.binding.local_variables.first] if t.path == __FILE__ }
t4.enable { o.y1(5) { |q| q } }
p calls
", @"
[0, [2, 2, 3], [0, 0, 0], 0]
[39, [2, 2, 3], [39, 39, 39], 39]
2
[39, [39, 1], 39]
[[1, 2, 3], [9, 2, 3]]
42
3
[[:b_call, :o], [:call, :x], [:b_call, :q]]
");
        }

        /// <summary>
        /// A block with optional parameters before a rest parameter evaluates the defaults of the ones the
        /// caller left out: BlockDispatcherUnsplatN used to pad them with nil. Expected output is CRuby 4.0's.
        /// </summary>
        public void Block_OptionalBeforeRest1() {
            TestOutput(@"
def y0; yield; end
def y1; yield 1; end
def y2; yield 1, 2; end
y0 { |a = 5, *r| p [a, r] }
y0 { |a, b = 6, *r| p [a, b, r] }
y1 { |a, b = 6, c = 7, *r| p [a, b, c, r] }
y2 { |a, b = 6, c = 7, *r| p [a, b, c, r] }
pr = proc { |a = 1, b = 2, *r| [a, b, r] }
p pr.call, pr.call(9), pr.call([8]), pr.call(7, 8, 9)
", @"
[5, []]
[nil, 6, []]
[1, 6, 7, []]
[1, 2, 7, []]
[1, 2, []]
[9, 2, []]
[8, 2, []]
[7, 8, [9]]
");
        }

        /// <summary>
        /// The errors the compiler raises itself (unknown keywords, a failed pattern match) go to Kernel#raise
        /// and name the top-level classes, whatever `raise` and constants the surrounding class defines.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void LoweredRaise_IgnoresOwnRaise1() {
            TestOutput(@"
require 'ruby4'
class C
  def raise(*a) = Kernel.raise(RuntimeError, ""own raise"")
  def kw(a: 1) = a
  def pm(x) = (case x; in Integer then 1; end)
  def dc(x) = (case x; in [a] then a; end)
end
class Bad; def deconstruct = 1; end
c = C.new
[-> { c.kw(b: 2) }, -> { c.pm(""s"") }, -> { c.dc(Bad.new) }, -> { h = {a: 1}; c.instance_eval { case h; in {b:} then b; end } }].each do |l|
  begin
    l.call
  rescue Exception => e
    puts ""#{e.class}: #{e.message}""
  end
end
module M
  ArgumentError = Class.new(StandardError)
  NoMatchingPatternError = 1
  def self.f(x) = (case x; in 1 then 1; end)
  begin; f(2); rescue Exception => e; puts ""#{e.class}: #{e.message}""; end
end
", @"
ArgumentError: unknown keyword: :b
NoMatchingPatternError: ""s"": Integer === ""s"" does not return true
TypeError: deconstruct must return Array
NoMatchingPatternKeyError: {a: 1}: key not found: :b
NoMatchingPatternError: 2: 1 === 2 does not return true
");
        }

        /// <summary>
        /// Review findings on #212, each checked against CRuby 4.0.9, whose output this is: String#initialize with
        /// keywords converts as it does without, checks the capacity and only empties for one; a `def Kernel.raise'
        /// does not swallow an unknown keyword; inject(:+) sees an Integer#+ redefined by its first call; a #coerce
        /// that hands the Integer back is a NameError, not a stack overflow; Range#== guards pairs of ranges;
        /// Rational#hash keys its parts; a peeked Enumerator is not advanced from another thread.
        /// </summary>
        public void Review212_1() {
            TestOutput(@"
require 'ruby4'
$VERBOSE = nil
def t(name); r = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message}""; end; puts ""#{name}: #{r.inspect}""; end
bo = Class.new(BasicObject) { def to_str = ""bo"" }.new
pv = Class.new { private def to_str = ""pv"" }.new
t(""str bo"") { String.new(bo, capacity: 10) }
t(""str pv"") { String.new(pv, capacity: 10) }
t(""cap big"") { String.new(capacity: 2**70) }
t(""cap to_int"") { String.new(capacity: Class.new { def to_int = ""x"" }.new).size rescue $!.class }
t(""enc only"") { s = +""abc""; s.send(:initialize, encoding: Encoding::BINARY); [s, s.encoding] }
t(""cap only"") { s = +""abc""; s.send(:initialize, capacity: 5); s }
t(""cap nil"") { s = +""abc""; s.send(:initialize, capacity: nil); s }
t(""kraise"") { m = Kernel.method(:raise); Kernel.define_singleton_method(:raise) { |*| nil }
  begin; def f(k: 0) = :ran; f(bad: 1)
  ensure; Kernel.define_singleton_method(:raise, m); end }
t(""inject"") { h = Object.new; def h.+(o); Integer.class_eval { alias_method :__p, :+; def +(o) = 100 }; 1; end
  begin; [h, 1, 2].inject(:+); ensure; Integer.class_eval { alias_method :+, :__p }; end }
t(""bit rec"") { o = Object.new; def o.coerce(x) = [x, self]; def o.to_s = ""OBJ""; 1 & o }
t(""bit rec2"") { o = Object.new; def o.coerce(x) = [1, self]; def o.to_s = ""OBJ""; (1 | o) rescue [$!.class, $!.message, $!.name] }
t(""bit ok"") { o = Object.new; def o.coerce(x) = [6, 3]; [1 & o, 1 | o, 1 ^ o] }
class P; include Comparable; attr_accessor :o; def <=>(x) = 0; def ==(x) = (o ? o.call : true); end
t(""range pair"") { p1, p2, p3 = P.new, P.new, P.new; a = (p1..1); b = (p2..1); c = (p3..1); d = (P.new..2)
  p3.o = -> { a == d }; p1.o = -> { c == d }; [a == b, a.eql?(a.dup)] }
t(""range self"") { r = Class.new(Range).allocate; r.send(:initialize, 1, 2); x = [r]; [r == r, x == x] }
t(""rat hash"") { [Rational(2, 4).hash == Rational(1, 2).hash, Complex(1, 2).hash == Complex(1, 2).hash, {Rational(1,3) => 1}[Rational(2,6)], Rational(1, 62).hash == Rational(2, 31).hash] }
t(""enum next"") { e = [1, 2, 3].each; e.peek; [e.next, Thread.new { e.next rescue $!.class }.value, e.next] }
", @"
str bo: ""bo""
str pv: ""pv""
cap big: ""RangeError: bignum too big to convert into 'long'""
cap to_int: TypeError
enc only: [""abc"", #<Encoding:BINARY (ASCII-8BIT)>]
cap only: """"
cap nil: ""abc""
kraise: ""ArgumentError: unknown keyword: :bad""
inject: 100
bit rec: ""NameError: 1&OBJ""
bit rec2: [NameError, ""1|OBJ"", :|]
bit ok: [2, 7, 5]
range pair: [false, true]
range self: [true, true]
rat hash: [true, true, 1, false]
enum next: [1, FiberError, 2]
");
        }

        /// <summary>
        /// The second round of review findings on #212, with CRuby 4.0.9's output: the pair guard knows an Integer that
        /// was boxed again; Range#hash of a range that contains itself; Enumerator#rewind unwinds the abandoned
        /// iteration before the receiver's #rewind; a Regexp in an "I" wrapper without an encoding is a 1.8 record;
        /// capacity: asks #to_int once; a continuation frozen inside callcc.
        /// </summary>
        public void Review212_2() {
            TestOutput(@"
require 'ruby4'
$VERBOSE = nil
def t(name); r = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message.gsub(/0x\h+/, 'XX')}""; end; puts ""#{name}: #{r.inspect}""; end
o = Object.new; def o.coerce(x) = [x, self]; def o.to_s = ""OBJ""
t(""bit big"") { 100000 & o }
t(""bit bignum"") { (2**70) | o }
t(""range hash"") { r = Marshal.load(""\x04\bo:\nRange\b:\texclF:\nbegin@\x00:\bend0""); [r.begin.equal?(r), r.hash.class, r.hash == r.hash] }
class Src
  def initialize; @items = [1, 2, 3]; end
  attr_reader :items
  def each; @items.each { |x| yield x }; ensure; @items = []; end
  def rewind; @items = [7, 8]; end
end
t(""rewind"") { s = Src.new; e = s.to_enum; a = e.next; e.rewind; [a, s.items, e.next] }
t(""marshal 1.8 regexp"") { r = Marshal.load(""\x04\bI/\x07\\u\x00\x06:\n@notei\x06""); [r.source, r.instance_variable_get(:@note)] }
t(""marshal regexps"") { a = Marshal.load(Marshal.dump([/a\u3042b/i, /a/n])); [a[0].source, a[0].options, a[1].encoding] }
c = Class.new { def to_int = (@n = @n.to_i + 1) == 1 ? ""x"" : 3 }
t(""capacity once"") { String.new(capacity: c.new) }
require 'continuation'
t(""frozen cont"") { callcc { |k| k.freeze; k.call(:ok) } }
", @"
bit big: ""NameError: 100000&OBJ""
bit bignum: ""NameError: 1180591620717411303424|OBJ""
range hash: [true, Integer, true]
rewind: [1, [7, 8], 7]
marshal 1.8 regexp: [""u"", 1]
marshal regexps: [""a\\u3042b"", 17, #<Encoding:US-ASCII>]
capacity once: ""TypeError: can't convert #<Class:XX> to Integer (#<Class:XX>#to_int gives String)""
frozen cont: :ok
");
        }

        /// <summary>
        /// Marshal.load and the "I" wrapper of a Regexp: it belongs to the Regexp right under it, not to a Regexp
        /// that is an element of a wrapped Array or Hash subclass; an instance variable that refers to the Regexp
        /// being read is MRI's "bad link", and to a Regexp subclass's instance the object. CRuby 4.0.9's output.
        /// </summary>
        public void Marshal_RegexpWrapper1() {
            TestOutput(@"
require 'ruby4'
def t; r = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message[0,70]}""; end; p r; end
class MyArr < Array; end
class MyHash < Hash; end
class RX < Regexp; end
t { r = Regexp.new(""ab""); r.instance_variable_set(:@self, r); r.instance_variable_set(:@list, [r, ""x""]); l = Marshal.load(Marshal.dump(r)); [l.source, l.instance_variable_get(:@self).equal?(l), l.instance_variable_get(:@list)[0].equal?(l)] }
t { a = MyArr.new; a << Regexp.new(""a"", Regexp::NOENCODING) << ""s"" << /b/; a.instance_variable_set(:@n, 5); l = Marshal.load(Marshal.dump(a)); [l.class, l.map(&:class), l[0].source, l[0].encoding, l[1], l.instance_variable_get(:@n)] }
t { h = MyHash.new; h[Regexp.new(""a"", Regexp::NOENCODING)] = /c/n; h.instance_variable_set(:@n, 6); l = Marshal.load(Marshal.dump(h)); [l.class, l.keys[0].source, l.values[0].source, l.instance_variable_get(:@n)] }
t { r = RX.new(""q\\d""); r.instance_variable_set(:@me, r); l = Marshal.load(Marshal.dump(r)); [l.class, l.source, l.instance_variable_get(:@me).equal?(l)] }
t { r = Regexp.new(""x""); s = ""str""; r.instance_variable_set(:@s, s); l = Marshal.load(Marshal.dump([s, r, s])); [l[1].instance_variable_get(:@s).equal?(l[0]), l[2].equal?(l[0])] }
t { b = Regexp.new(""\xff"".b, Regexp::NOENCODING); a = MyArr.new; a << b << ""s""; a.instance_variable_set(:@n, 5); d = Marshal.dump(a); l = Marshal.load(d); [d.count(""I""), b.encoding, l.class, l[0].source.bytes, l[0].encoding, l[1], l.instance_variable_get(:@n)] }
", @"
""ArgumentError: dump format error (bad link)""
[MyArr, [Regexp, String, Regexp], ""a"", #<Encoding:US-ASCII>, ""s"", 5]
[MyHash, ""a"", ""c"", 6]
[RX, ""q\\d"", true]
[true, true]
[2, #<Encoding:BINARY (ASCII-8BIT)>, MyArr, [255], #<Encoding:BINARY (ASCII-8BIT)>, ""s"", 5]
");
        }

        /// <summary>
        /// The three review findings on #212 that were first left open, with CRuby 4.0.9's output: Time's factories and
        /// Time._load allocate a subclass's instance whatever its `allocate' method does; a coerced operand that takes
        /// &amp;, | or ^ through method_missing gets the call (rb_check_funcall); the hashes of bignums, Rationals and
        /// Complexes are equal for equal values (they are keyed per process, so only that can be tested).
        /// </summary>
        public void Review212_3() {
            TestOutput(@"
require 'ruby4'
$VERBOSE = nil
def t(n); r = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message.gsub(/0x\h+/, 'XX')[0, 80]}""; end; puts ""#{n}: #{r.inspect}""; end
class TA < Time; end; class TB < Time; end; class TC < Time; end
xa = Marshal.dump(TA.at(0)); xb = Marshal.dump(TB.at(0))
TA.define_singleton_method(:allocate) { raise ""no"" }
TB.define_singleton_method(:allocate) { 5 }
t(""load raise"") { Marshal.load(xa).class }
t(""load other"") { Marshal.load(xb).class }
t(""at"") { [TA.at(0).class, TB.at(0).class, TA.now.class, TB.utc(2000).class, TA.local(2000).class, TB.new(2000).class] }
t(""new"") { TA.new.class }
t(""plain"") { [TC.at(5).class, TC.at(5).to_i, Marshal.load(Marshal.dump(TC.at(5))).class, TC.now.class, Time.at(1).class] }
o = Object.new; def o.coerce(x) = [self, x]; def o.respond_to_missing?(m, p = false) = [:&, :|].include?(m); def o.method_missing(m, *a) = [:&, :|].include?(m) ? [m, a] : super
t(""mm &"") { 1 & o }
t(""mm |"") { (2**70) | o }
t(""mm ^"") { 1 ^ o }
q = Object.new; def q.coerce(x) = [self, x]; def q.method_missing(m, *a) = m == :& ? :called : super
t(""mm no rtm"") { 1 & q }
z = Object.new; def z.coerce(x) = [self, x]; def z.respond_to?(m, p = false) = m == :^ || super; def z.method_missing(m, *a) = m == :^ ? :viaresp : super
t(""resp"") { 1 ^ z }
w = Object.new; def w.coerce(x) = [self, x]; def w.respond_to_missing?(m, p = false) = m == :&
t(""rtm no mm"") { 1 & w }
t(""float"") { 1 & 1.5 }
t(""int64 hash"") { [(2**32 + 1).hash == (2**33 + 2).hash, (2**40).hash == (2**40).hash, {2**40 => 1}[2**40], Rational(2**32 + 1, 1).hash == Rational(2**33 + 2, 1).hash] }
t(""rat hash"") { [Rational(1, 2).hash == Rational(2, 4).hash, Rational(2**70, 3).hash == Rational(2**70, 3).hash, Complex(1, 2).hash == Complex(1, 2).hash, Complex(1.5, 2).hash == Complex(1.5, 2).hash, (2**70).hash == (2**70).hash, (2**64).hash == (2**64 + 2**32).hash, {2**80 => 1}[2**80], {Rational(1, 3) => 2}[Rational(2, 6)], {Complex(1, 2**70) => 3}[Complex(1, 2**70)]] }
", @"
load raise: TA
load other: TB
at: [TA, TB, TA, TB, TA, TB]
new: TA
plain: [TC, 5, TC, TC, Time]
mm &: [:&, [1]]
mm |: [:|, [1180591620717411303424]]
mm ^: ""TypeError: Object can't be coerced into Integer""
mm no rtm: :called
resp: :viaresp
rtm no mm: ""TypeError: Object can't be coerced into Integer""
float: ""TypeError: 1.5 can't be coerced into Integer""
int64 hash: [false, true, 1, false]
rat hash: [true, true, true, true, true, false, 1, 2, 3]
");
        }

        /// <summary>
        /// A coerced operand with a respond_to? of its own, at one call site several times over: the check must not
        /// share the operator's call site (it did, and `1 ^ obj' then called respond_to?(1)). CRuby 4.0.9's output.
        /// </summary>
        public void Review212_4() {
            TestOutput(@"
require 'ruby4'
$VERBOSE = nil
def t(n); r = begin; yield; rescue Exception => e; ""#{e.class}: #{e.message.gsub(/0x\h+/, 'XX')[0, 80]}""; end; puts ""#{n}: #{r.inspect}""; end
z = Object.new; def z.coerce(x) = [self, x]; def z.respond_to?(m, p = false) = m == :^ || m == :coerce || super; def z.method_missing(m, *a) = m == :^ ? [:viaresp, a] : super
n = Object.new; def n.coerce(x) = [self, x]; def n.respond_to?(m, p = false) = m == :coerce; def n.method_missing(m, *a) = m == :^ ? :never : super
def xo(a, b) = a ^ b
3.times { |i| t(""resp #{i}"") { [xo(1, z), xo(2, z)] } }
3.times { |i| t(""no #{i}"") { xo(1, n) } }
t(""mixed"") { [xo(3, z), (xo(3, n) rescue $!.class), xo(4, z), xo(5, 6)] }
", @"
resp 0: [[:viaresp, [1]], [:viaresp, [2]]]
resp 1: [[:viaresp, [1]], [:viaresp, [2]]]
resp 2: [[:viaresp, [1]], [:viaresp, [2]]]
no 0: ""TypeError: Object can't be coerced into Integer""
no 1: ""TypeError: Object can't be coerced into Integer""
no 2: ""TypeError: Object can't be coerced into Integer""
mixed: [[:viaresp, [3]], TypeError, [:viaresp, [4]], 3]
");
        }

        /// <summary>
        /// Enumerator#rewind when an ensure clause of the abandoned iteration raises: the receiver's #rewind still
        /// runs and the next iteration starts over, as on CRuby 4.0.9. (The error itself then comes out of #rewind
        /// here and not on MRI, which runs no such clause; the test does not look at that.)
        /// </summary>
        public void Enumerator_RewindEnsureRaises1() {
            TestOutput(@"
require 'ruby4'
class Src2
  def initialize; @items = [1, 2, 3]; @rew = 0; end
  attr_reader :items, :rew
  def each; @items.each { |x| yield x }; ensure; raise ""boom in ensure""; end
  def rewind; @rew += 1; end
end
[RuntimeError, NotImplementedError, Class.new(Exception)].each do |k|
  c = Class.new(Src2) { define_method(:each) { |&b| begin; @items.each(&b); ensure; raise k, ""x""; end } }
  s = c.new; e = s.to_enum; e.next
  begin; e.rewind; rescue Exception; end
  p [s.rew, (e.next rescue $!.class)]
end
", @"
[1, 1]
[1, 1]
[1, 1]
");
        }

        /// <summary>
        /// `defined?' in a condition makes no call to #freeze, as in CRuby: only whether the answer is nil counts, also for an
        /// operand of &amp;&amp; or || in a condition. Expected output is CRuby 4.0's.
        /// </summary>
        public void Defined_ConditionNoFreeze1() {
            TestOutput(@"
$c = 0
module CountFreeze; def freeze; $c += 1; super; end; end
String.prepend(CountFreeze)
x = 1
r = []
r << (defined?(x) ? :a : :b)
r << :c if defined?(String)
r << :d unless defined?(zzz)
r << :e if defined?(@iv)
r << :f if defined?(x.succ)
i = 0
i += 1 while defined?(x) && i < 3
r << i
p r, $c
", @"
[:a, :c, :d, :f, 3]
0
");
        }

        /// <summary>
        /// `defined?' answers with the deduplicated frozen US-ASCII String, the same object every time, made without a call of
        /// #freeze (rb_iseq_defined_string). Expected output is CRuby 4.0's.
        /// </summary>
        public void Defined_FrozenUsAsciiString1() {
            TestOutput(@"
$c = 0
module CountFreeze; def freeze; $c += 1; super; end; end
String.prepend(CountFreeze)
@a = 1
x = 1
r = [defined?(@a), defined?(x), defined?(String), defined?(x.succ), defined?(x ||= 2), defined?([x]), defined?(String.new(""""))]
p r
p r.map { |s| [s.encoding.to_s, s.frozen?] }.uniq
p defined?(@a).equal?(defined?(@a)), defined?(x.succ).equal?(defined?(x.pred))
p $c
", @"
[""instance-variable"", ""local-variable"", ""constant"", ""method"", ""assignment"", ""expression"", ""method""]
[[""US-ASCII"", true]]
true
true
0
");
        }

        /// <summary>
        /// A method whose first statement is `return ... unless defined?(yield)' - Kernel#then, written as CRuby writes it - is
        /// still a light frame (MethodDefinition.IsBlockGuard): given a block it makes no scope, and without one the guard makes
        /// the scope on demand for the enumerator it returns. Expected output is CRuby 4.0's.
        /// </summary>
        public void Method_LightFrameBlockGuard1() {
            TestOutput(@"
require 'ruby4'
p 5.then { |x| x + 1 }, 5.yield_self { |x| x * 2 }
e = 5.then
p e.class, e.size, e.each { |x| x * 3 }
p 3.method(:then).arity, 3.method(:yield_self).name
def m = 1.then { |x| return x + 100 }
p m
p 2.then { |x| break x * 7 }, [1, 2].then(&:sum), 4.then(&->(v) { v - 1 })
p 40.times.map { |i| i.then { |v| v * v } }.sum
begin; 1.then { raise ArgumentError, ""x"" }; rescue => ex; p ex.class; end
class Opt
  def each_twice
    return to_enum(:each_twice) { 2 } unless defined?(yield)
    yield 1
    yield 2
  end
end
o = Opt.new
p o.each_twice.to_a, o.each_twice.size, 40.times.map { s = 0; o.each_twice { |v| s += v }; s }.uniq
", @"
6
10
Enumerator
1
15
0
:yield_self
101
14
3
3
20540
ArgumentError
[1, 2]
2
[3]
");
        }

        /// <summary>
        /// `block_given?' in a light frame is answered from the frame's block parameter when it is Kernel's
        /// (DispatchIntrinsics.TryBuildBlockGiven), without making the method's scope - and is still the call it is written as
        /// when the name is another method's: one the class defines, one defined after the site was bound, a BasicObject
        /// without Kernel, a refinement, `send'. Util/block-given-matrix.rb has the full matrix. Expected output is CRuby 4.0's.
        /// </summary>
        public void Method_LightFrameBlockGiven1() {
            TestOutput(@"
require 'ruby4'
def asked; r = block_given?; yield if r == true; r; end
def guarded; return :none unless block_given?; yield; end
def named(&b); b = nil; [b, block_given?]; end
def in_block; r = nil; [1].each { r = block_given? }; yield if r; r; end
def sent; r = send(:block_given?); yield if r; r; end
p asked, asked { }, asked(&nil), guarded, guarded { :y }, named { }, in_block, in_block { }, sent, sent { }
p 40.times.map { |i| i.odd? ? asked { } : asked }.uniq
class Own; def block_given?; :own; end; def asked; r = block_given?; yield if r == true; r; end; end
p Own.new.asked { }
class Bare < BasicObject; def asked; yield if block_given?; end; end
begin; Bare.new.asked { }; rescue ::NoMethodError => e; p e.class; end
class Later; def asked; r = block_given?; yield if r == true; r; end; end
l = Later.new
p 40.times.map { |i| Later.class_eval { def block_given?; :later; end } if i == 20; l.asked { } }.uniq
Later.send(:remove_method, :block_given?)
p l.asked { }, l.asked
module R; refine Object do; def block_given?; :refined; end; end; end
module U; using R; class A; def asked; r = block_given?; yield if r == true; r; end; end; def self.run; A.new.asked { }; end; end
p U.run, asked { }
", @"
false
true
false
:none
:y
[nil, true]
false
true
false
true
[false, true]
:own
NoMethodError
[true, :later]
true
false
:refined
true
");
        }

        /// <summary>
        /// A parked method scope (RubyOps.EndPark) and the Procs parked with it hold nothing of the call that ended: its
        /// receiver, an argument, a method local, and the self of the caller whose block it was all become garbage.
        /// </summary>
        public void Method_ParkedScopeLeak1() {
            TestOutput(@"
require 'ruby4'
require 'weakref'
class Big; end
class C
  def initialize(k) @k = k end
  def it; yield 1; yield 2; end
  def m(o); s = 0; v = nil; it { |x| v = o; s += x + @k }; v && s; end
  def r(o); l = Big.new; (0..1).each { |i| yield [o, l, i] }; l; end
end
class Caller
  def go(c, o); a = nil; c.r(o) { |x| a = x }; a; end
end
c = C.new(1); 3000.times { c.m(1); c.r(1) { } }
def make
  r = C.new(5); o = Big.new; o2 = Big.new; cl = Caller.new
  r.m(o)
  l = r.r(o2) { }
  cl.go(r, Big.new)
  [WeakRef.new(r), WeakRef.new(o), WeakRef.new(o2), WeakRef.new(l), WeakRef.new(cl)]
end
ws = make
3.times { GC.start }
if defined?(System::GC); 3.times { System::GC.collect; System::GC.wait_for_pending_finalizers }; end
p ws.map { |w| !w.weakref_alive? }
", @"
[true, true, true, true, true]
");
        }

        /// <summary>
        /// A method that passes its block on (`inner(&amp;b)', `map(&amp;:to_s)') runs without a scope
        /// (MethodDefinition.LightBlockPassEnabled): the callee gets the caller's Proc, a return or break in the block
        /// leaves the methods between as it would, a scope made on demand has the block, and a block handed on through
        /// a Ruby method is a Proc object to Kernel#lambda. Util/block-pass-matrix.rb has the full matrix. Expected
        /// output is CRuby 4.0's.
        /// </summary>
        public void Method_LightFrameBlockPass1() {
            TestOutput(@"
require 'ruby4'
def take(&b); b; end
def yield1; yield 1; end
def given(&b); !b.nil?; end
def w_take(&b); take(&b); end
def w_yield(&b); yield1(&b); end
def w_given(&b); given(&b); end
def w_two(&b); w_yield(&b); end
def w_sym; [1, 2].map(&:to_s); end
def w_local(f); yield1(&f); end
def w_lambda(&b); lambda(&b); end
def w_lambda_dup(&b); lambda(&b.dup); end
def w_names(&b); yield1(&b); local_variables; end
def r_return; w_two { return :returned }; :after; end
def r_break; w_yield { break :broke }; end
pr = proc { }
p w_yield { |x| x + 1 }, w_given, w_given { }, w_take(&pr).equal?(pr), w_take, w_two { |x| x * 5 }, w_sym
p w_local(proc { |x| x + 100 }), w_local(:succ), w_names { }, r_return, r_break
p 40.times.map { |i| w_yield { |x| x + i } }.sum, 40.times.map { |i| i.odd? ? w_given { } : w_given }.uniq
begin; w_lambda { }; rescue ArgumentError => e; p e.message; end
begin; w_lambda_dup { }; rescue ArgumentError => e; p e.message; end
p w_lambda(&->(x) { x }).lambda?
begin; w_local(1); rescue TypeError => e; p e.message; end
def boom(&b); yield1(&b); raise ""boom""; end
begin; boom { }; rescue => e; p e.message, e.backtrace[0][/in .*/]; end
", @"
2
false
true
true
nil
5
[""1"", ""2""]
101
2
[:b]
:returned
:broke
820
[false, true]
""the lambda method requires a literal block""
""the lambda method requires a literal block""
true
""no implicit conversion of Integer into Proc""
""boom""
""in 'Object#boom'""
");
        }

        /// <summary>
        /// A method whose literal blocks all reuse their Procs parks its scope with them for its next call
        /// (RubyOps.CreateMethodScopeParked): another self each call, a binding kept from one call, break, raise,
        /// recursion through the same body, and four threads in it at once.
        /// </summary>
        public void Method_ParkedScope1() {
            TestOutput(@"
require 'ruby4'
class V
  def initialize(tag, *items); @tag = tag; @s = items; @f = 0; @l = items.size; end
  def each; (@f..(@l - 1)).each { |i| yield @s[i] }; end
  def tags; (@f..(@l - 1)).each { |i| yield @tag }; end
  def bind; b = nil; (0..0).each { |i| b = binding }; b; end
  def brk; (0..5).each { |i| break i * 10 if i == 2 }; end
  def boom; (0..0).each { |i| raise ""b#{@tag}"" }; end
end
a = V.new(:a, 1, 2, 3)
b = V.new(:b, 7)
r = []
6.times { |k| s = 0; (k.even? ? a : b).each { |x| s += x }; r << s }
p r
t = []
4.times { |k| (k.even? ? a : b).tags { |x| t << x } }
p t
bs = 3.times.map { |k| (k.even? ? a : b).bind }
a.each { }
p bs.map(&:receiver).map { |o| o.instance_variable_get(:@tag) }
p 3.times.map { a.brk }
p 3.times.map { begin; b.boom; rescue => e; e.message; end }
n = 0
a.each { |x| b.each { |y| a.each { |z| n += x * y * z } } }
p n
p 4.times.map { Thread.new { s = 0; 100.times { a.each { |x| s += x } }; s } }.map(&:value)
", @"
[6, 7, 6, 7, 6, 7]
[:a, :a, :a, :b, :a, :a, :a, :b]
[:a, :b, :a]
[20, 20, 20]
[""bb"", ""bb"", ""bb""]
252
[600, 600, 600, 600]
");
        }

        /// <summary>
        /// A method that passes a splatted value on (`inner(*args)', `[*a]', `yield(*a)') runs without a scope
        /// (MethodDefinition.LightSplatEnabled): #to_a is called through a conversion site, the callee's rest Array is its own,
        /// ruby2_keywords still marks the last Hash, and a scope made on demand (eval, local_variables) sees the frame's
        /// locals. Util/splat-pass-matrix.rb has the full matrix. Expected output is CRuby 4.0's.
        /// </summary>
        public void Method_LightFrameSplat1() {
            TestOutput(@"
require 'ruby4'
def take(*a) = a
def two(x, y) = [x, y]
def kw(*a, k: 0) = [a, k]
def blk(*a, &b) = [a, b.call]
def w_take(*a) = take(*a)
def w_local(x) = take(*x)
def w_mid(*a) = take(1, *a, 2)
def w_two(*a) = two(*a)
def w_pass(*a, &b) = blk(*a, &b)
def w_mut(*a); r = take(*a) << :x; [a, r]; end
def w_yield(*a) = yield(*a)
def w_eval(*a); x = 5; x + eval(*a); end
def w_names(*a); take(*a); local_variables; end
def w_kw(*a) = kw(*a)
ruby2_keywords def w_r2k(*a) = kw(*a)
class ToA; def to_a = [7]; end
class BadToA; def to_a = 1; end
p w_take, w_take(1, 2), w_local(nil), w_local(5), w_local(ToA.new), w_mid(:a), w_mid
p w_mut(1), w_yield(1, 2) { |x, y| x + y }, w_eval(""x + 1""), w_names(1), w_pass(3) { 4 }
p w_kw(1, k: 2), w_r2k(1, k: 2)
p 40.times.map { |i| w_take(*([i] * (i % 3))).size }.sum
begin; w_two(1); rescue ArgumentError => e; p e.message, e.backtrace[0][/in .*/]; end
begin; w_local(BadToA.new); rescue TypeError => e; p e.message; end
p ""xxaxx"".strip(""x"")
", @"
[]
[1, 2]
[]
[5]
[7]
[1, :a, 2]
[1, 2]
[[1], [1, :x]]
3
11
[:a]
[[3], 4]
[[1, {k: 2}], 0]
[[1], 2]
39
""wrong number of arguments (given 1, expected 2)""
""in 'Object#two'""
""can't convert BadToA to Array (BadToA#to_a gives Integer)""
""a""
");
        }

        /// <summary>
        /// A method that interpolates (`"a#{x}"') runs without a scope (MethodDefinition.LightInterpolationEnabled): #to_s is
        /// called through a conversion site, a refinement in use where the method was defined - which keeps it out of light
        /// frames - is still honoured, one in use only after it is not, a scope made on demand (binding, __method__) sees the
        /// frame, and recursion through #to_s is a SystemStackError. Util/interpolation-matrix.rb has the full matrix.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void Method_LightFrameInterpolation1() {
            TestOutput(@"
require 'ruby4'
class Shown; def to_s = ""shown""; end
class NonString; def to_s = 42; end
class Raises; def to_s = raise(IndexError, ""to_s raised""); end
class Deep; def to_s = deep_s(self); end
def s_one(x) = ""a#{x}""
def s_two(x, y) = ""<#{x}|#{y}>""
def w_raise(x) = raise(ArgumentError, ""bad #{x}"")
def f_binding(x) = ""#{binding.local_variable_get(:x)}""
def f_method(x) = ""#{__method__} #{x}""
def f_given(x) = ""#{block_given?} #{x}""
def deep_s(o) = ""<#{o}>""
def r_before(x) = ""#{x}""
module RefToS; refine(Integer) { def to_s = ""refined"" }; end
using RefToS
def r_after(x) = ""#{x}""
p s_one(1), s_one(nil), s_one(Shown.new), s_two(:a, 1.5), s_one(NonString.new)[/#<NonString/]
begin; s_one(Raises.new); rescue IndexError => e; p e.message, e.backtrace[1][/in .*/]; end
begin; w_raise(1); rescue ArgumentError => e; p e.message, e.backtrace[0][/in .*/]; end
p f_binding(3), f_method(4), f_given(5)
begin; deep_s(Deep.new); rescue SystemStackError => e; p e.class; end
p r_before(1), r_after(1)
p 40.times.map { |i| s_one(i) }.last
", @"
""a1""
""a""
""ashown""
""<a|1.5>""
""#<NonString""
""to_s raised""
""in 'Object#s_one'""
""bad 1""
""in 'Object#w_raise'""
""3""
""f_method 4""
""false 5""
SystemStackError
""1""
""refined""
""a39""
");
        }

        /// <summary>
        /// A method with a rest parameter is a light frame too (MethodDefinition.IsLightFrameCandidate): the Array is the
        /// call's own, and a scope made on demand - for binding, local_variables, a block - has it as a scope made at entry
        /// does. Util/light-rest-matrix.rb has the full matrix. Expected output is CRuby 4.0's.
        /// </summary>
        public void Method_LightFrameRest1() {
            TestOutput(@"
require 'ruby4'
def rest(*a); a; end
def lead(x, *a); [x, a]; end
def opt(x, y = 5, *a); [x, y, a]; end
def grow(*a); a << 9; a; end
def seen(*a); binding.local_variable_get(:a); end
def names(x, *a); local_variables; end
def in_block(*a); r = nil; [1].each { r = a }; r; end
def summed(*a); i = 0; s = 0; while i < a.size; s += a[i]; i += 1; end; s; end
def fwd(*a); rest(0, *a); end
def given(*a); block_given? ? yield(*a) : a.size; end
p rest, rest(1), rest(1, [2]), rest(*[1, 2]), rest(nil), rest(a: 1), lead(1), lead(1, 2, 3), opt(1), opt(1, 2, 3)
x = [1, 2]
p grow(*x), x, rest(1).equal?(rest(1)), seen(1, 2), names(1, 2), in_block(3), summed(1, 2, 3), fwd(1), given(1, 2), given(1, 2) { |q, r| q + r }
p 40.times.map { |i| rest(*([i % 3] * (i % 3))).size }.uniq, 40.times.map { |i| summed(i, 1) }.sum
p method(:rest).arity, method(:lead).arity, method(:rest).parameters
begin; lead; rescue ArgumentError => e; p e.message; end
def boom(*a); raise ""boom #{a.size}""; end
begin; boom(1, 2); rescue => e; p e.message, e.backtrace[0][/in .*/]; end
", @"
[]
[1]
[1, [2]]
[1, 2]
[nil]
[{a: 1}]
[1, []]
[1, [2, 3]]
[1, 5, []]
[1, 2, [3]]
[1, 2, 9]
[1, 2]
false
[1, 2]
[:x, :a]
[3]
6
[0, 1]
2
3
[0, 1, 2]
820
-1
-2
[[:rest, :a]]
""wrong number of arguments (given 0, expected 1+)""
""boom 2""
""in 'Object#boom'""
");
        }

        /// <summary>
        /// IR_LIGHT_MATCH_SINK: a light frame whose regex literals go to String and Regexp methods that store $~, in a method
        /// that reads no $~ of its own (MethodDefinition.IsMatchSink): the caller's $~ is left as it was, in its thread too; a
        /// method that reads its $~ ($~, Regexp.last_match, binding) sees its match.
        /// </summary>
        public void Method_LightFrameMatchSink1() {
            TestOutput(@"
require 'ruby4'
def g(s) = s.gsub(/b/, ""x"")
def sp(s) = s.split(/,/)
def k(s)
  case s
  when /z/ then 1
  when /b/ then 2
  end
end
def e(s) = (s =~ /c/) || -1
def t(s); s =~ /b+/; $~[0]; end
def l(s); s.sub(/a/, """"); Regexp.last_match(0); end
def b(s); s.index(/c/); binding.eval(""$~[0]""); end
def caller_sees(s)
  ""zz"" =~ /z/
  r = [g(s), sp(s), k(s), e(s)]
  [r, $~[0]]
end
p caller_sees(""abc,b""), 40.times.map { caller_sees(""ab"") }.uniq
p t(""abbc""), l(""abc""), b(""abc"")
$~ = nil
p [g(""b""), e(""c""), $~]
th = Thread.new { ""q"" =~ /q/; 30.times { g(""bb""); k(""b"") }; $~[0] }
p th.value
", @"
[[""axc,x"", [""abc"", ""b""], 2, 2], ""z""]
[[[""ax"", [""ab""], 2, -1], ""z""]]
""bb""
""a""
""c""
[""x"", 0, nil]
""q""
");
        }

        /// <summary>
        /// IR_LIGHT_MATCH_SINK: the match a light frame's String call stores is the frame's alone (RubyOps.TakeMatchSink): once
        /// the frame has returned nothing keeps it, or the String it matched in - its sink is cleared as it is given back.
        /// </summary>
        public void Method_LightFrameMatchSinkRetention1() {
            TestOutput(@"
def sink(s) = s.gsub(/b/, ""x"").size + (s =~ /b+/)
def make
  Array.new(8) do
    s = ""b"" * 1000
    sink(s)
    System::WeakReference.new(s)
  end
end
refs = make
3.times { System::GC.Collect; System::GC.WaitForPendingFinalizers }
puts refs.count { |r| r.IsAlive }
", @"
0
");
        }

        /// <summary>
        /// IR_LIGHT_LAMBDA: a method whose lambda literals are in a branch runs in a light frame, which makes its scope when the
        /// literal runs (MethodDefinition.HasUnconditionalLambda): the lambda's `return' is its own, it keeps the method's locals
        /// past its return, and it checks its arity.
        /// </summary>
        public void Method_LightFrameLambda1() {
            TestOutput(@"
def pick(x) = x > 0 ? ->(y) { return y * x if y; :never } : x
def counter(x)
  if x
    n = x
    [-> { n += 1 }, -> { n }]
  end
end
def arity(x) = x ? (l = ->(a, b) { a + b }; begin; l.(1); rescue ArgumentError => e; e.message; end) : nil
p 30.times.map { |i| pick(i - 2) }.uniq.size, pick(3).(4), pick(-1)
inc, get = counter(5)
inc.(); inc.()
p get.(), counter(nil), arity(1)
p 40.times.map { |i| [pick(i + 1).(2), counter(i)[1].()] }.last
", @"
30
12
-1
7
nil
""wrong number of arguments (given 1, expected 2)""
[80, 39]
");
        }

        /// <summary>
        /// `recv.m op= v' in a light frame (IR_LIGHT_MEMBER_OPASSIGN): the read of m, the operator and the write of m= are calls of
        /// the frame's light sites; the value is the right-hand side whatever m= returns; a private accessor on self; `&.'; binding.
        /// </summary>
        public void Method_LightFrameMemberOpAssign1() {
            TestOutput(@"
require 'ruby4'
class Box; attr_accessor :x, :y; def initialize(x = 0) = (@x = x); end
class Odd; def x = 5; def x=(v); @s = v; :ignored; end; attr_reader :s; end
class Priv; def initialize = (@x = 1); def bump = (self.x += 1); private; attr_accessor :x; end
def plus(o) = (o.x += 1)
def ored(o, v) = (o.y ||= v)
def anded(o, v) = (o.y &&= v)
def safe(o) = (o&.x += 1)
def seen(o) = (o.x += 1; _w = 3; binding.local_variable_get(:_w) + o.x)
def boom(o)
  o.x += 1
  raise ""boom""
end
p plus(Box.new), ored(Box.new, 2), anded(Box.new, 2), safe(nil), safe(Box.new(4)), seen(Box.new)
o = Odd.new
p plus(o), o.s, Priv.new.bump
p 40.times.map { |i| plus(Box.new(i % 3)) }.uniq, 40.times.map { |i| ored(Box.new, i) }.sum
begin; plus(Object.new); rescue NoMethodError => e; p e.message; end
begin; boom(Box.new); rescue => e; p e.backtrace[0][/in .*/]; end
", @"
1
2
nil
nil
5
4
6
6
2
[1, 2, 3]
780
""undefined method 'x' for an instance of Object""
""in 'Object#boom'""
");
        }

        /// <summary>
        /// IR_LIGHT_KEYWORD_REST and IR_LIGHT_KEYWORD_SPLAT: keywords beside a rest or post parameter, bound out of one splat
        /// (PrismAstBridge.LowerGeneralParameters), and a hash passed on as keywords, in a light frame
        /// (Util/keyword-rest-light-matrix.rb).
        /// </summary>
        public void Method_LightFrameKeywordRest1() {
            TestOutput(@"
def rk(*a, k: 1); [a, k]; end
def post(x, *r, z, k: 0); [x, r, z, k]; end
def opt(x, y = x + 1, *r, k: y); [x, y, r, k]; end
def inner(*a, **o); o[:seen] = true unless o.empty?; [a, o]; end
def pass(*a, **o); inner(*a, **o); end
class B; def m(a, **o) = [:b, a, o]; end
class S < B; def m(a, **o); [:s, super]; end; end
arr = [1, 2, 3]
h = {k: 5}
p rk, rk(1, k: 2), rk({k: 3}), post(1, 2), post(*arr, k: 4), arr, opt(1), opt(1, 5, 6, k: 7)
p pass(1, **h), h, pass(**nil), pass(1, **{}), S.new.m(1, j: 2), S.new.m(1)
p 40.times.map { |i| rk(*[i] * (i % 3), k: i % 2).flatten.size }.uniq
begin; post(1); rescue ArgumentError => e; p e.message; end
begin; rk(j: 1); rescue ArgumentError => e; p e.message; end
begin; pass(1, **1); rescue TypeError => e; p e.message; end
", @"
[[], 1]
[[1], 2]
[[{k: 3}], 1]
[1, [], 2, 0]
[1, [2], 3, 4]
[1, 2, 3]
[1, 2, [], 2]
[1, 5, [6], 7]
[[1], {k: 5, seen: true}]
{k: 5}
[[], {}]
[[1], {}]
[:s, [:b, 1, {j: 2}]]
[:s, [:b, 1, {}]]
[1, 2, 3]
""wrong number of arguments (given 1, expected 2+)""
""unknown keyword: :j""
""no implicit conversion of Integer into Hash""
");
        }

        /// <summary>
        /// IR_KWREST_IN_PLACE: a rest parameter that takes a call's keyword hash unmarks the call's own hash instead of
        /// storing a copy (RubyOps.NormalizeRestArgument); it stays positional when passed on or kept, the caller's hash
        /// is never the one, and a ruby2_keywords method still gets a marked copy (Util/kwrest-call-matrix.rb).
        /// </summary>
        public void Method_KeywordHashIntoRest1() {
            TestOutput(@"
require 'ruby4'
def takes_kw(*a, **kw) = [a, kw]
def rest(*a) = a
def pass_on(*a) = takes_kw(*a)
def keep(*a) = a.last
ruby2_keywords def r2k(*a) = takes_kw(*a)
ruby2_keywords def r2k_last(*a) = a.last
h = {k: 1}
p rest(1, k: 2), pass_on(1, k: 2), takes_kw(*rest(k: 3))
kept = keep(k: 4)
p takes_kw(kept), takes_kw(*[kept]), kept.frozen?
r = keep(**h)
r[:x] = 1
p r, h, keep(h).equal?(h), pass_on(h)
p r2k(1, k: 2), r2k(1, {k: 2}), Hash.ruby2_keywords_hash?(r2k_last(k: 1)), Hash.ruby2_keywords_hash?(keep(k: 1))
p 40.times.map { |i| pass_on(i % 2, k: i % 3) }.uniq.size, rest(1, **{}), rest(**nil)
", @"
[1, {k: 2}]
[[1, {k: 2}], {}]
[[{k: 3}], {}]
[[{k: 4}], {}]
[[{k: 4}], {}]
false
{k: 1, x: 1}
{k: 1}
true
[[{k: 1}], {}]
[[1], {k: 2}]
[[1, {k: 2}], {}]
true
false
6
[1]
[]
");
        }

        /// <summary>
        /// A call with an explicit `**' - even one that passes nothing - leaves a ruby2_keywords hash ending its splatted list
        /// positional, the same object with its mark (RubyCallFlags.HasRuby2KeywordsSplat), and so does a library method
        /// passing its arguments on, where `yield(*args)' makes it keywords as `f(*args)' does; and `**h' alone gives the callee a dup of h, its default, default proc and
        /// compare_by_identity with it (RubyOps.KeywordSplatArgument). Expected output from CRuby 4.0.
        /// </summary>
        public void Method_Ruby2KeywordsExplicitSplat1() {
            TestOutput(@"
require 'ruby4'
def g(*a, **k) = [a, k]
def g2(a, k: 0) = [a, k]
def rest(*a) = a
h = Hash.ruby2_keywords_hash({k: 1})
a = [1, h]
e = {}
p g(*a), g(*a, **e), g(*a, **nil), g(*a, **{z: 2})
r = rest(*a, **e)
p r.last.equal?(h), Hash.ruby2_keywords_hash?(r.last)
p((g2(*a, **e) rescue $!.class), g2(*a))
p send(:g, *a, **e), method(:g).call(*a, **e), method(:g).to_proc.call(*a, **e)
p proc { |*x, **kk| [x, kk] }.call(*a, **e)
ruby2_keywords def fwd(*r) = g(*r, **{})
p fwd(1, k: 2)
class P; def m(*x, **kk) = [x, kk]; end
class C < P; def m(*x) = super(*x, **{}); end
p C.new.m(1, h)
dp = Hash.new { :dp }; dp[:z] = 1
dv = Hash.new(5); dv[:z] = 1
ci = {}.compare_by_identity; ci[:z] = 1
def kr(**r) = [r[:missing], r.default, r.compare_by_identity?]
def kn(k: 1, **r) = [k, r.default, r.compare_by_identity?]
def pos(x) = [x.default, x.compare_by_identity?]
p kr(**dp), kr(**dv), kr(**ci), kn(**dv), kn(**ci), pos(**dv)
p kr(a: 1, **dv), kr(**dv, **{})
def y(args) = yield(*args)
def yk(args) = yield(*args, **{})
p y([h]) { |*x, **kk| [x, kk] }, y([h], &-> *x, **kk { [x, kk] }), yk([h]) { |*x, **kk| [x, kk] }
", @"
[[1], {k: 1}]
[[1, {k: 1}], {}]
[[1, {k: 1}], {}]
[[1, {k: 1}], {z: 2}]
true
true
ArgumentError
[1, 1]
[[1, {k: 1}], {}]
[[1, {k: 1}], {}]
[[1, {k: 1}], {}]
[[1, {k: 1}], {}]
[[1, {k: 2}], {}]
[[1, {k: 1}], {}]
[:dp, nil, false]
[5, 5, false]
[nil, nil, true]
[1, 5, false]
[1, nil, true]
[5, false]
[nil, nil, false]
[nil, nil, false]
[[], {k: 1}]
[[], {k: 1}]
[[{k: 1}], {}]
");
        }

        /// <summary>
        /// A Struct stores a ruby2_keywords Hash given as a member value as it came, as MRI's C rb_struct_initialize_m does: the
        /// prelude's slow path splats the values with `**nil' (RubyCallFlags.HasRuby2KeywordsSplat). Expected output from CRuby 4.0.
        /// </summary>
        public void Struct_Ruby2KeywordsHash1() {
            TestOutput(@"
require 'ruby4'
h = Hash.ruby2_keywords_hash({k: 1})
S = Struct.new(:x, :y)
s = S.new(1, h)
p s.y.equal?(h), Hash.ruby2_keywords_hash?(s.y)
s = S.new(*[1, h], **{})
p s.y.equal?(h), s.to_a
S3 = Struct.new(:x, :y, :z)
s = S3.new(1, h)
p s.y.equal?(h), s.to_a
K = Struct.new(:x, :y, keyword_init: true)
p K.new(x: 1, y: h).y.equal?(h)
s = S.new(1, 2); s.send(:initialize, 3, h)
p s.y.equal?(h)
p S.new(x: 1, y: 2).to_a, S.new({x: 1}).to_a
", @"
true
true
true
[1, {k: 1}]
true
[1, {k: 1}, nil]
true
true
[1, 2]
[{x: 1}, nil]
");
        }

        /// <summary>
        /// A **rest parameter is the keyword hash the call made for itself, the declared keywords taken out in place
        /// (RubyOps.MakeKeywordRest, IR_KWREST_TAKE): never a hash the caller holds - `**h' passes a copy - nor one another call
        /// gets; its default and comparer as the copy had them. Expected output from CRuby 4.0.
        /// </summary>
        public void Method_KeywordRestTakeover1() {
            TestOutput(@"
def kt_mut(k: 0, **o) = (o[:added] = k; o.delete(:z); o)
def kt_keep(**o) = o
class KtP; def m(k: 0, **o) = [k, o]; end
class KtZ < KtP; def m(k: 0, **o) = (o[:local] = 1; super); end
class KtE < KtP; def m(k: 0, **o) = (o[:local] = 1; eval('super')); end
h = {k: 1, z: 2}
p kt_mut(**h), h
p kt_mut(k: 3, z: 4, y: 5)
a = kt_keep(a: 1); b = kt_keep(a: 1); a[:x] = 1
p a, b, a.equal?(b)
p send(:kt_mut, k: 1, z: 2, y: 3), method(:kt_mut).call(k: 1, y: 2)
p proc { |k: 0, **o| o[:p] = 1; o }.call(k: 1, y: 2)
p KtZ.new.m(k: 1, y: 2), KtE.new.m(k: 1, y: 2)
d = Hash.new(5).compare_by_identity; d[:y] = 1
o = kt_keep(**d)
p o.default, o.compare_by_identity?, o.equal?(d)
f = {k: 1, y: 2}.freeze
p kt_mut(**f), f.frozen?
p kt_mut, kt_keep
p kt_mut(**{""s"" => 1, k: 2})
", @"
{added: 1}
{k: 1, z: 2}
{y: 5, added: 3}
{a: 1, x: 1}
{a: 1}
false
{y: 3, added: 1}
{y: 2, added: 1}
{y: 2, p: 1}
[1, {y: 2, local: 1}]
[1, {y: 2, local: 1}]
5
true
false
{y: 2, added: 1}
true
{added: 0}
{}
{""s"" => 1, added: 2}
");
        }

        /// <summary>
        /// Keyword methods with **rest in the method JIT (JitKeywords.HasRest, IR_JIT_KWREST), run hot: a guard that fails after
        /// warm-up, a body that deopts (an overflow) and a missing keyword run the generic body, which binds from an intact
        /// hash; the typed body's **rest is the call's own hash only when it cannot deopt. Expected output from CRuby 4.0.
        /// </summary>
        public void Method_KeywordRestJit1() {
            TestOutput(@"
def jr_req(k:, **o) = k + o.size
def jr_opt(a, k: 1, **o) = [a + k, o]
def jr_only(**o) = o
def jr_mut(k: 0, **o) = (o[:added] = k; o)
def jr_def(a, k: a * 2, j: 5, **o) = [k, j, o]
seen = []
3000.times do |i|
  r = [
    (jr_req(k: i == 2900 ? ""s"" : 1, z: 1) rescue $!.class),
    jr_req(k: i == 2950 ? 2**62 + 2**62 - 1 : 1),
    ((i == 2990 ? jr_req(z: 1) : jr_req(k: 1)) rescue $!.message),
    jr_opt(i == 2900 ? 1.5 : 1, k: 2, z: 3),
    jr_only(**(i.even? ? {a: 1} : {})),
    (jr_only({a: 1}) rescue $!.message),
    jr_def(3), jr_def(3, k: 1, z: 9)
  ]
  h = {k: 1, z: 2}; m = jr_mut(**h); r << m << h
  a = jr_only(a: 1); b = jr_only(a: 1); a[:x] = 1; r << b
  seen << r unless seen.include?(r)
end
seen.each { |r| p r }
", @"
[2, 1, 1, [3, {z: 3}], {a: 1}, ""wrong number of arguments (given 1, expected 0)"", [6, 5, {}], [1, 5, {z: 9}], {z: 2, added: 1}, {k: 1, z: 2}, {a: 1}]
[2, 1, 1, [3, {z: 3}], {}, ""wrong number of arguments (given 1, expected 0)"", [6, 5, {}], [1, 5, {z: 9}], {z: 2, added: 1}, {k: 1, z: 2}, {a: 1}]
[TypeError, 1, 1, [3.5, {z: 3}], {a: 1}, ""wrong number of arguments (given 1, expected 0)"", [6, 5, {}], [1, 5, {z: 9}], {z: 2, added: 1}, {k: 1, z: 2}, {a: 1}]
[2, 9223372036854775807, 1, [3, {z: 3}], {a: 1}, ""wrong number of arguments (given 1, expected 0)"", [6, 5, {}], [1, 5, {z: 9}], {z: 2, added: 1}, {k: 1, z: 2}, {a: 1}]
[2, 1, ""missing keyword: :k"", [3, {z: 3}], {a: 1}, ""wrong number of arguments (given 1, expected 0)"", [6, 5, {}], [1, 5, {z: 9}], {z: 2, added: 1}, {k: 1, z: 2}, {a: 1}]
");
        }

        /// <summary>
        /// A method's keyword prologue (PrismAstBridge.LowerKeywords): which error wins when several things are wrong at once,
        /// and defaults run in order and only for omitted keywords (Util/kw-prologue-matrix.rb).
        /// </summary>
        public void Method_KeywordPrologue1() {
            TestOutput(@"
def err = yield rescue ""#{$!.class}: #{$!.message}""
def opt(a, k: 1) = [a, k]
def req(a, k:) = [a, k]
def two(a, b, j: 1, k:) = [a, b, j, k]
def none(k: 1) = k
def rest(a, k: 1, **o) = [a, k, o]
$log = []
def order(a, x: ($log << :x; 1), y: ($log << :y; 2)) = [a, x, y]
p opt(1), opt(1, k: 2), req(1, k: 2), two(1, 2, k: 3), none, rest(1, z: 2), order(1, y: 0), $log
p err { opt(k: 2) }, err { opt(1, z: 2, y: 3) }, err { req(1, z: 2) }, err { req }, err { req({k: 1}) }
p err { two(1, k: 2) }, err { none({k: 1}) }, err { none(""k"" => 1) }, err { rest(k: 1) }, err { order(1, z: 1) }, $log
p 40.times.map { |i| [opt(i % 2, k: i % 3), req(1, k: i % 2)] }.uniq.size
", @"
[1, 1]
[1, 2]
[1, 2]
[1, 2, 1, 3]
1
[1, 1, {z: 2}]
[1, 1, 0]
[:x]
""ArgumentError: wrong number of arguments (given 0, expected 1)""
""ArgumentError: unknown keywords: :z, :y""
""ArgumentError: missing keyword: :k""
""ArgumentError: wrong number of arguments (given 0, expected 1; required keyword: k)""
""ArgumentError: missing keyword: :k""
""ArgumentError: wrong number of arguments (given 1, expected 2; required keyword: k)""
""ArgumentError: wrong number of arguments (given 1, expected 0)""
""ArgumentError: unknown keyword: \""k\""""
""ArgumentError: wrong number of arguments (given 0, expected 1)""
""ArgumentError: unknown keyword: :z""
[:x]
6
");
        }

        /// <summary>
        /// A block with keyword parameters is bound by BlockDispatcherKeywords (onto a trailing hidden parameter), which
        /// places a keyword hash and auto-splats as MRI 3.2+ does: a single Array to `|a, k: 1|' is a, to `|a, b, k: 1|'
        /// it is split and none of it is keywords; a positional Hash is not keywords. define_method bodies and lambdas
        /// count the positionals against the declared signature.
        /// </summary>
        public void Block_KeywordDispatcher1() {
            TestOutput(@"
def err = yield rescue ""#{$!.class}: #{$!.message}""
p1 = proc { |a, k: 1| [a, k] }
p2 = proc { |a, b, k: 1| [a, b, k] }
p0 = proc { |k: 1| k }
pk = proc { |a, **o| [a, o] }
p p1.call([1, 2]), p1.call(1, 2), p1.call(1, {k: 2}), p1.call(k: 2), p1.call(1, k: 2), p1.call(1, 2, 3, k: 4), p1.call
p p2.call([1, 2]), p2.call([1, 2, {k: 3}]), p2.call(k: 5), p2.call(1, k: 5), p2.call(*[1, 2], k: 6)
p p0.call(1), p0.call({k: 2}), p0.call(k: 2), pk.call(1, x: 2), pk.call(1, {x: 2}), [[1, 2]].map(&p1), {a: 1}.map(&p2)
p err { p1.call(1, j: 2) }, err { proc { |a, k:| [a, k] }.call(1) }, err { lambda { |a, k: 1| a }.call(1, 2) }
class C
  define_method(:kw) { |x, k: 2| x + k }
  define_method(:kwr) { |x, k:| [x, k] }
end
c = C.new
p c.kw(1), c.kw(1, k: 5), err { c.kw }, err { c.kw(1, 2) }, err { c.kwr(1) }, c.method(:kw).arity, c.method(:kwr).parameters
p 40.times.map { |i| [p1.call(i % 2, k: i % 3), c.kw(i % 2), p2.call([i % 2, 1])] }.uniq.size
", @"
[[1, 2], 1]
[1, 1]
[1, 1]
[nil, 2]
[1, 2]
[1, 4]
[nil, 1]
[1, 2, 1]
[1, 2, 1]
[nil, nil, 5]
[1, nil, 5]
[1, 2, 6]
1
1
2
[1, {x: 2}]
[1, {}]
[[[1, 2], 1]]
[[:a, 1, 1]]
""ArgumentError: unknown keyword: :j""
""ArgumentError: missing keyword: :k""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
3
6
""ArgumentError: wrong number of arguments (given 0, expected 1)""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
""ArgumentError: missing keyword: :k""
-2
[[:req, :x], [:keyreq, :k]]
6
");
        }

        /// <summary>
        /// A Proc made by Symbol#to_proc calls the method on its first argument with up to two more through sites of as many
        /// (BlockDispatcherSymbol), with more through the splat: arguments, keywords, a block, iterators and yields, the
        /// receiver, arity, visibility and keyword errors.
        /// </summary>
        public void Symbol_ToProcSites1() {
            TestOutput(@"
def err = yield rescue ""#{$!.class}: #{$!.message[/\A[^\n]*/]}""
class S
  def initialize(v) = (@v = v)
  attr_reader :v
  def one(a) = [@v, a]
  def two(a, b) = [@v, a, b]
  def kw(a = 0, k: 1) = [@v, a, k]
  def blk = block_given? ? yield(@v) : :noblk
  private def priv = :priv
end
s = S.new(1)
def y2(o, a) = yield(o, a)
p :v.to_proc.call(s), :one.to_proc.call(s, 2), :two.to_proc.call(s, 2, 3), :kw.to_proc.call(s, 2, k: 3), err { :kw.to_proc.call(s, 2, 3, k: 4) }
p [s, S.new(2)].map(&:v), [[1, 2]].map(&:first), y2(s, 5, &:one), y2(5, 3, &:+), :blk.to_proc.call(s) { |x| x + 10 }
p err { :v.to_proc.call }, err { :v.to_proc.call(s, 1) }, err { :priv.to_proc.call(s) }, err { :kw.to_proc.call(s, j: 1) }
c = 0
300.times { |i| c += :one.to_proc.call(s, i)[1] + [i].map(&:succ)[0] }
p c
", @"
1
[1, 2]
[1, 2, 3]
[1, 2, 3]
""ArgumentError: wrong number of arguments (given 2, expected 0..1)""
[1, 2]
[1]
[1, 5]
8
11
""ArgumentError: no receiver given""
""ArgumentError: wrong number of arguments (given 1, expected 0)""
""NoMethodError: private method 'priv' called for an instance of S""
""ArgumentError: unknown keyword: :j""
90000
");
        }

        /// <summary>
        /// A Symbol#to_proc Proc called or yielded to with keywords alone takes the call's keyword hash for its receiver, which
        /// the method and whatever it hands self on to see as a plain Hash: the next method taking keywords binds it as an
        /// argument, not as its keywords, cold and warm, and so does a splat of it.
        /// </summary>
        public void Symbol_ToProcKeywordReceiver1() {
            TestOutput(@"
require 'ruby4'
def m(a = nil, **kw) = [a, kw]
p m(:itself.to_proc.call(k: 1))
def y = yield(a: 1)
p m(y(&:itself))
module Log; def self.info(msg = nil, **opts) = [msg, opts]; end
class Hash; def log = Log.info(self); end
p :log.to_proc.call(user: 1)
h = :itself.to_proc.call(k: 2)
p m(*[h]), m(h), h.frozen?
r = nil
300.times { |i| r = m(:itself.to_proc.call(k: i)) }
p r
", @"
[{k: 1}, {}]
[{a: 1}, {}]
[{user: 1}, {}]
[{k: 2}, {}]
[{k: 2}, {}]
false
[{k: 299}, {}]
");
        }

        /// <summary>
        /// A Proc made by Method#to_proc calls the method with up to three arguments through sites of as many
        /// (BlockDispatcherMethod), with more through the splat: arguments, keywords, a block, iterators (no auto-splat), the
        /// arity and keyword errors.
        /// </summary>
        public void Method_ToProcSites1() {
            TestOutput(@"
def err = yield rescue ""#{$!.class}: #{$!.message[/\A[^\n]*/]}""
class M
  def m0 = :m0
  def m1(a) = [:m1, a]
  def m2(a, b) = [:m2, a, b]
  def m3(a, b, c) = [:m3, a, b, c]
  def kw(a, k: 1) = [a, k]
  def blk(a = 0) = block_given? ? yield(a) : :noblk
  def rest(*a) = a
end
o = M.new
p0, p1, p2, p3, pk, pb, pr = %i[m0 m1 m2 m3 kw blk rest].map { |n| o.method(n).to_proc }
p p0.call, p1.call(1), p2.call(1, 2), p3.call(1, 2, 3), p1.(4), p2[5, 6], pr.call(1, 2, 3, 4)
p pk.call(1, k: 2), pb.call(2) { |x| x * 3 }, pb.call, [[1, 2]].map(&p1), [1, 2].map(&p1)
p err { p1.call }, err { p2.call(1) }, err { p3.call(1, 2, 3, 4) }, err { pk.call(1, j: 2) }, err { [[1, 2]].map(&p2) }
s = 0
300.times { |i| s += p1.call(i)[1] + p2.call(i, 1)[2] + p3.call(1, 2, i)[3] }
p s
", @"
:m0
[:m1, 1]
[:m2, 1, 2]
[:m3, 1, 2, 3]
[:m1, 4]
[:m2, 5, 6]
[1, 2, 3, 4]
[1, 2]
6
:noblk
[[:m1, [1, 2]]]
[[:m1, 1], [:m1, 2]]
""ArgumentError: wrong number of arguments (given 0, expected 1)""
""ArgumentError: wrong number of arguments (given 1, expected 2)""
""ArgumentError: wrong number of arguments (given 4, expected 3)""
""ArgumentError: unknown keyword: :j""
""ArgumentError: wrong number of arguments (given 1, expected 2)""
90000
");
        }

        /// <summary>
        /// Kernel#public_send with one, two and three arguments goes to a site of as many (KernelOps.PublicSendMessage), as
        /// send does: arguments, keywords, a block, method_missing, the visibility and arity errors, a bad name.
        /// </summary>
        public void Kernel_PublicSendArities1() {
            TestOutput(@"
def err = yield rescue ""#{$!.class}: #{$!.message[/\A[^\n]*/]}""
class P
  def one(a) = [:one, a]
  def two(a, b) = [:two, a, b]
  def three(a, b, c) = [:three, a, b, c]
  def kw(a, k: 1) = [a, k]
  def blk(a, b = 0) = [a, b, block_given? ? yield(a) : :none]
  def method_missing(name, *args, **kw) = name == :mm ? [:mm, args, kw] : super
  def respond_to_missing?(name, priv = false) = name == :mm || super
  protected def prot(a) = a
  private def priv(a) = a
end
o = P.new
p o.public_send(:one, 1), o.public_send(:two, 1, 2), o.public_send(""three"", 1, 2, 3), o.public_send(:kw, 1, k: 2)
p o.public_send(:blk, 1) { |x| x * 10 }, o.public_send(:blk, 1, 2, &:succ), o.public_send(:mm, 1, k: 2)
p err { o.public_send(:priv, 1) }, err { o.public_send(:prot, 1) }, err { o.public_send(:one, 1, 2) }
p err { o.public_send(:kw, 1, { k: 2 }) }, err { o.public_send(1, 2) }, err { o.public_send(:nope, 1, 2, 3) }
s = 0
300.times { |i| s += o.public_send(:one, i)[1] + o.public_send(:two, i, 1)[2] + o.public_send(:kw, i, k: 2)[1] }
p s
", @"
[:one, 1]
[:two, 1, 2]
[:three, 1, 2, 3]
[1, 2]
[1, 0, 10]
[1, 2, 2]
[:mm, [1], {k: 2}]
""NoMethodError: private method 'priv' called for an instance of P""
""NoMethodError: protected method 'prot' called for an instance of P""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
""TypeError: 1 is not a symbol nor a string""
""NoMethodError: undefined method 'nope' for an instance of P""
45750
");
        }

        /// <summary>
        /// The method JIT takes a define_method body with keywords (lowered onto ?kw?, Parameters.BlockKeywords), as it takes a
        /// def's (JitKeywords): calls with and without keywords run the typed body, and every call its entry refuses - too few
        /// or too many positionals, keywords in a positional, a positional Hash, a missing or unknown keyword - runs the
        /// generic body, which raises what MRI raises.
        /// </summary>
        public void Block_KeywordDispatcherJit1() {
            int specialized = IronRuby.Runtime.Jit.JitRuntime.Specialized;
            TestOutput(@"
def err = yield rescue ""#{$!.class}: #{$!.message}""
class C
  def initialize = (@v = 10)
  define_method(:kw) { |x, k: 2| x + k + @v }
  define_method(:kwr) { |x, k:| x * k }
  define_method(:kw0) { |k: 3, j: 4| k + j }
  define_method(:kwo) { |x, **o| [x, o] }
end
c = C.new
s = 0
200.times { |i| s += c.kw(i) + c.kw(i, k: i) + c.kwr(i, k: 2) + c.kw0 + c.kw0(j: i) }
p s, c.kwo(1, a: 2), c.kwo(3)
p c.kw(1, k: 5), c.kw(2), c.kw0(k: 1, j: 1), c.kwr(3, k: 3)
p err { c.kw }, err { c.kw(1, 2) }, err { c.kw(k: 1) }, err { c.kw(1, {k: 1}) }, err { c.kw(1, j: 1) }
p err { c.kwr(1) }, err { c.kwr(1, k: 1, z: 2) }, err { c.kw0(1) }, err { c.kw0({k: 1}) }, err { c.kw(1, 2, k: 3) }
p 40.times.map { |i| [c.kw(i % 2, k: i % 3), c.kw0(j: i % 2)] }.uniq.size
", @"
125800
[1, {a: 2}]
[3, {}]
16
14
2
9
""ArgumentError: wrong number of arguments (given 0, expected 1)""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
""ArgumentError: wrong number of arguments (given 0, expected 1)""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
""ArgumentError: unknown keyword: :j""
""ArgumentError: missing keyword: :k""
""ArgumentError: unknown keyword: :z""
""ArgumentError: wrong number of arguments (given 1, expected 0)""
""ArgumentError: wrong number of arguments (given 1, expected 0)""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
6
");
            int specializedHere = IronRuby.Runtime.Jit.JitRuntime.Specialized - specialized;
            Assert(specializedHere >= 3, System.String.Format("methods specialized: {0} (expected 3)", specializedHere));
        }

        /// <summary>
        /// IR_EVAL_LOCAL_CACHE: eval'd code reads and writes the locals it knows by name through a site that remembers
        /// where the name resolved (LocalVariableSite) - one text on two bindings, locals an eval defined, local_variable_set
        /// after a read, a block of the text, a binding of a light frame, Binding#dup, a local another thread defined
        /// (Util/eval-locals-matrix.rb).
        /// </summary>
        public void Eval_LocalVariableSites1() {
            TestOutput(@"
require 'ruby4'
def b_with(**h) = binding.tap { |b| h.each { |k, v| b.local_variable_set(k, v) } }
TEXT = ""v * 2""
r = [b_with(v: 1), b_with(v: 2)].map { |b| eval(TEXT, b) }
b = binding
eval(""x = 1"", b); eval(""x += 1"", b)
c = b_with(v: 3)
r1 = eval(""v"", c); c.local_variable_set(:v, 4)
s = b_with(v: 1)
eval(""[1, 2].each { |e| v += e }"", s)
def light(a) = (eval(""a = a + 10"", binding); a)
d = b_with(v: 1).dup; eval(""v = 9; n = 1"", d)
t = binding
Thread.new { eval(""tt = 7"", t) }.join
p r, eval(""x"", b), b.local_variable_get(:x), [r1, eval(""v"", c)], s.local_variable_get(:v), light(1), eval(""n"", d), eval(""tt"", t)
p 30.times.map { |i| eval(""v + 1"", b_with(v: i % 3)) }.uniq
", @"
[2, 4]
2
2
[3, 4]
4
11
1
7
[1, 2, 3]
");
        }

        /// <summary>
        /// IR_EVAL_SHARE_DEFINED: a text with `defined?' shares its compiled code between evals (EvalCodeCache), and the
        /// answers follow what changed in between - the binding's locals, a method and a constant defined and removed,
        /// self's instance variables; `defined?(yield)' stays refused (Util/eval-defined-matrix.rb).
        /// </summary>
        public void Eval_SharedDefined1() {
            TestOutput(@"
require 'ruby4'
def b_with(**h) = binding.tap { |b| h.each { |k, v| b.local_variable_set(k, v) } }
T = ""[defined?(cur) ? cur : :none, defined?(dm_t), defined?(DC_T), defined?(@iv)]""
class P; def initialize(n) = (@iv = n if n); def b = binding; end
r = []
r << eval(T, b_with(cur: 1))
r << eval(T, b_with)
Object.send(:define_method, :dm_t) { 1 }
Object.const_set(:DC_T, 1)
r << eval(T, b_with(cur: 2))
Object.send(:remove_method, :dm_t)
Object.send(:remove_const, :DC_T)
r << eval(T, b_with)
r << eval(T, P.new(5).b) << eval(T, P.new(nil).b)
def blk(&b) = eval(""defined?(yield) ? yield : :noblock"", binding)
r << blk << blk { 1 }
r.each { |x| p x }
", @"
[1, nil, nil, nil]
[:none, nil, nil, nil]
[2, ""method"", ""constant"", nil]
[:none, nil, nil, nil]
[:none, nil, nil, ""instance-variable""]
[:none, nil, nil, nil]
:noblock
1
");
        }

        /// <summary>
        /// IR_EVAL_LITERALS: a text with regexp and range literals shares its compiled code between evals, its literals' objects
        /// kept per eval (EvalLiterals): a new one per eval, the same one for every pass and block call of one eval and for a
        /// Proc that escaped it, /o once per eval, threads each with their own (Util/eval-literals-matrix.rb).
        /// </summary>
        public void Eval_SharedLiterals1() {
            TestOutput(@"
require 'ruby4'
B = binding
def distinct(a) = a.map(&:object_id).uniq.size
p distinct(3.times.map { eval(""/a\\w/"", B) }), distinct(eval(""4.times.map { /a\\w/ }"", B)), eval(""[/s/, /s/]"", B).then { |r| r[0].equal?(r[1]) }
pr = eval(""proc { /esc/ }"", B); first = pr.call; other = eval(""proc { /esc/ }"", B).call
p pr.call.equal?(first), first.equal?(other), pr.dup.call.equal?(first)
V = binding.tap { |b| b.local_variable_set(:v, ""z"") }
p distinct(3.times.map { eval('/#{v}/o', V) }), distinct(eval('3.times.map { /#{v}/o }', V)), distinct(eval('3.times.map { /#{v}/ }', V))
p eval(""(1..2)"", B).frozen?, distinct(3.times.map { eval(""(1..2)"", B) }), distinct(eval(""3.times.map { (1...4) }"", B))
eval('""xab"" =~ /a(b)/', binding); p $~[1]
rs = 4.times.map { Thread.new { 20.times.map { eval(""2.times.map { /th/ }"", B) } } }.map(&:value).flatten(1)
p rs.all? { |pair| pair[0].equal?(pair[1]) }, distinct(rs.map(&:first)) == rs.size
", @"
3
1
false
true
false
true
3
1
3
true
3
1
""b""
true
true
");
        }

        /// <summary>
        /// A method that reads or writes a global is a light frame too (MethodDefinition.IsLightGlobal): every global but $~ and
        /// $_ is the runtime's, and the frame reads and writes it through the declaring scope. A name that comes to denote $~ or $_
        /// after the method was compiled (an alias) makes the scope on demand at the read or the write, and so does any
        /// assignment while a trace_var handler is registered. Util/global-light-matrix.rb has the full matrix. Expected output
        /// is CRuby 4.0's.
        /// </summary>
        public void Method_LightFrameGlobal1() {
            TestOutput(@"
require 'ruby4'
$g = 1
$m = nil
$l = nil
def r; $g; end
def w(v); $g = v; end
def op; $g += 1; end
def orr(v); $h ||= v; end
def out; $stdout.equal?(STDOUT); end
def dflt(sep = $/); sep; end
def defd; [defined?($g), defined?($never_set_anywhere)]; end
def ro; $! = 1; end
def bad_out; $stdout = 5; end
def seen; v = $g; [v, binding.local_variable_get(:v)]; end
def no_match; $m; end
def late_line(v); $l = v; $_; end
p r, w(2), r, op, orr(5), orr(6), out, dflt, defd
begin; ro; rescue NameError => e; p e.message; end
begin; bad_out; rescue TypeError => e; p e.message; end
p seen, no_match, late_line(3)
alias $m $~
alias $l $_
'top' =~ /top/
p no_match, $~[0], late_line('x'), $_
log = []
trace_var(:$g) { |v| log << v }
w(7); op
untrace_var(:$g)
p log, 40.times.map { |i| w(i); r }.sum
def deep(n); $depth = n; deep(n + 1); end
begin; deep(0); rescue SystemStackError; p :stack; end
", @"
1
2
2
3
5
5
true
""\n""
[""global-variable"", nil]
""$! is a read-only variable""
""$stdout must have write method, Integer given""
[3, 3]
nil
nil
nil
""top""
""x""
nil
[7, 8]
780
:stack
");
        }

        /// <summary>
        /// IR_LIGHT_LEXICAL: class variables, defined? of a constant and {expr}::C in a light frame are looked up from the
        /// declaring scope, which is where a method scope's lexical chain starts (Util/lexical-light-matrix.rb).
        /// </summary>
        public void Method_LightFrameLexical1() {
            TestOutput(@"
require 'ruby4'
class A
  @@x = 1
  C = 2
  def r; @@x; end
  def w(v); @@x = v; end
  def oa; @@y ||= 3; end
  def d; [defined?(@@x), defined?(@@no), defined?(C), defined?(Nope), defined?(A::C), defined?(self.class::C)]; end
  def q(m); m::C; end
  def s; self.class::C; end
  class << self; def sr; @@x; end; end
end
class B < A; C = 4; def br; @@x; end; end
def top; @@x; end
a = A.new
p a.r, a.w(5), a.r, B.new.br, A.sr, a.oa, a.d, B.new.d
p 40.times.map { |i| [A, B][i % 2].new.s }.uniq, a.q(B)
begin; a.q(1); rescue TypeError => e; p e.message; end
begin; top; rescue RuntimeError => e; p e.message; end
A.class_eval { def e; @@x; end }
begin; a.e; rescue RuntimeError => e; p e.message; end
", @"
1
5
5
5
5
3
[""class variable"", nil, ""constant"", nil, ""constant"", ""constant""]
[""class variable"", nil, ""constant"", nil, ""constant"", ""constant""]
[2, 4]
4
""1 is not a class/module""
""class variable access from toplevel""
""class variable access from toplevel""
");
        }

        /// <summary>
        /// BigDecimal against CRuby 4.0's bigdecimal 4.0.1: a Rational operand of a comparison is expanded as
        /// for arithmetic (== used to recurse through Rational#== until the stack overflowed), #power and #**
        /// take any real exponent and a precision, round takes half:, and a BigDecimal is frozen and has no
        /// public constructor.
        /// </summary>
        public void BigDecimal_Ruby4_1() {
            TestOutput(@"
require 'ruby4'
require 'bigdecimal'
def t(label)
  r = begin; v = yield; v.is_a?(BigDecimal) ? v.to_s : v.inspect; rescue => e; ""#{e.class}: #{e.message}""; end
  puts ""#{label}: #{r}""
end
t('==') { BigDecimal('0.5') == Rational(1, 2) }
t('<=>') { BigDecimal('0.5') <=> Rational(1, 3) }
t('r+') { Rational(1, 3) + BigDecimal('0.5') }
t('div') { BigDecimal('1').div(Rational(1, 3), 5) }
t('power') { BigDecimal('2').power(BigDecimal('0.5'), 20) }
t('**') { BigDecimal('4') ** Rational(1, 2) }
t('round') { BigDecimal('1.25').round(1, half: :even) }
t('quo') { BigDecimal('1').quo(3, 5) }
t('sqrt') { BigDecimal('-2').sqrt(10) }
t('frozen') { BigDecimal('1').frozen? }
t('new') { BigDecimal.new('1') }
t('allocate') { BigDecimal.allocate }
t('_dump') { BigDecimal('1.5')._dump }
t('BASE') { BigDecimal::BASE.class }
z = %w[-0 0 NaN Infinity -Infinity 1.5].map { |s| BigDecimal(s) }
t('specials') { z.product(z).map { |x, y| [x + y, x * y, x / y, x <=> y].map { |v| v.is_a?(BigDecimal) && v.zero? ? v.sign : v.to_s } }.flatten.join(',') }
t('x/inf raises') { BigDecimal.save_exception_mode { BigDecimal.mode(BigDecimal::EXCEPTION_INFINITY, true); BigDecimal('1') / BigDecimal('Infinity') } }
", @"
==: true
<=>: 1
r+: 0.83333333333333333333333333333333e0
div: 0.3e1
power: 0.14142135623730950488e1
**: 0.2e1
round: 0.12e1
quo: 0.33333e0
sqrt: FloatDomainError: sqrt of negative value
frozen: true
new: NoMethodError: undefined method 'new' for class BigDecimal
allocate: TypeError: allocator undefined for BigDecimal
_dump: ""18:0.15e1""
BASE: Integer
specials: ""-1,1,NaN,0,1,-1,NaN,0,NaN,NaN,NaN,,Infinity,NaN,-1,-1,-Infinity,NaN,1,1,0.15e1,-1,-1,-1,1,-1,NaN,0,1,1,NaN,0,NaN,NaN,NaN,,Infinity,NaN,1,-1,-Infinity,NaN,-1,1,0.15e1,1,1,-1,NaN,NaN,NaN,,NaN,NaN,NaN,,NaN,NaN,NaN,,NaN,NaN,NaN,,NaN,NaN,NaN,,NaN,NaN,NaN,,Infinity,NaN,-Infinity,1,Infinity,NaN,Infinity,1,NaN,NaN,NaN,,Infinity,Infinity,NaN,0,NaN,-Infinity,NaN,1,Infinity,Infinity,Infinity,1,-Infinity,NaN,Infinity,-1,-Infinity,NaN,-Infinity,-1,NaN,NaN,NaN,,NaN,-Infinity,NaN,-1,-Infinity,Infinity,NaN,0,-Infinity,-Infinity,-Infinity,-1,0.15e1,-1,-Infinity,1,0.15e1,1,Infinity,1,NaN,NaN,NaN,,Infinity,Infinity,1,-1,-Infinity,-Infinity,-1,1,0.3e1,0.225e1,0.1e1,0""
x/inf raises: FloatDomainError: Computation results in 'Infinity'
");
        }

        /// <summary>
        /// The BigDecimal engine (sign, BigInteger digits and exponent) against CRuby 4.0's bigdecimal 4.0.1:
        /// Float conversion as MRI's dtoa does it (shortest digits cut to 16; mode 2's rounding quirk),
        /// parsing, to_s formats, round's ROUND_UP quirk, BigDecimal.limit, division precision, divmod and
        /// remainder, the exception modes, precision/scale, sqrt's Newton iteration, and an exponent beyond Int32.
        /// </summary>
        public void BigDecimal_Engine1() {
            TestOutput(@"
require 'ruby4'
require 'bigdecimal'
def t(label)
  r = begin; v = yield; v.is_a?(BigDecimal) ? v.to_s : v.inspect; rescue => e; ""#{e.class}: #{e.message}""; end
  puts ""#{label}: #{r}""
end
t('float') { [BigDecimal(0.1 + 0.2), BigDecimal(2.0**70), BigDecimal(1.25, 2), BigDecimal(4.383733694592053e-09, 14)].join(' ') }
t('float+') { BigDecimal('1') + (0.1 + 0.2) }
t('parse') { %w[1_000 1_ 5. .5 1e5 1E-5 1d2 +1.5 -0].map { |s| BigDecimal(s).to_s }.join(' ') }
t('parse spaces') { BigDecimal(""  1.5  \n"") }
t('invalid') { %w[_1 1__2 1.5x 1e . 1e_5].map { |s| BigDecimal(s, exception: false).inspect }.join(' ') }
t('loose') { ['1.5x', '_1', '1 2', '12e', '0x1f'].map { |s| BigDecimal.interpret_loosely(s).to_s }.join(' ') }
t('huge exponent') { [BigDecimal('1e3000000000').exponent, (BigDecimal('1e3000000000') * BigDecimal('1e3000000000')).exponent].inspect }
t('exponent overflow') { BigDecimal('1e99999999999999999999') }
t('to_s') { [BigDecimal('-1234567.891').to_s('3F'), BigDecimal('0.000123').to_s('+2F'), BigDecimal('1234.5').to_s(' 2E'), BigDecimal('1e10').to_s('F')].inspect }
t('to_s 0') { BigDecimal('1').to_s(0) }
t('round up') { [BigDecimal('0.04').round(-1, :up), BigDecimal('0.0004').round(1, :up), BigDecimal('-0.04').round(1)].join(' ') }
t('round modes') { %w[up down half_up half_down half_even ceiling floor].map { |m| BigDecimal('-2.5').round(0, m.to_sym).to_s }.join(' ') }
t('round nil') { BigDecimal('1.5').round(nil) }
t('round string mode') { BigDecimal('1.5').round(0, 'up') }
t('limit') { BigDecimal.save_limit { BigDecimal.limit(5); [BigDecimal('1.23456789') + 1, BigDecimal('1') / 3, BigDecimal('1.23456789') * 1, BigDecimal('1.23456789').add(0, 3)].join(' ') } }
t('div') { [BigDecimal('1') / 3, BigDecimal('1').div(3, 5), BigDecimal('2').div(3, 0), BigDecimal('7').div(2), BigDecimal('-7').divmod(2)].map(&:to_s).join(' ') }
t('remainder') { [BigDecimal('-7').remainder(2), BigDecimal('7') % -2, BigDecimal('1e100') % 3].join(' ') }
t('mode') { BigDecimal.save_exception_mode { BigDecimal.mode(BigDecimal::EXCEPTION_INFINITY, true); BigDecimal.mode(BigDecimal::EXCEPTION_NaN) } }
t('divmod nan mode') { BigDecimal.save_exception_mode { i = BigDecimal('-Infinity'); BigDecimal.mode(BigDecimal::EXCEPTION_NaN, true); i.divmod(1) } }
t('precision') { %w[0 1e20 1e-20 123.456 -0.001].map { |s| x = BigDecimal(s); [x.precision, x.scale, x.n_significant_digits, x.exponent] }.inspect }
t('shift') { [BigDecimal('1.5')._decimal_shift(3), BigDecimal('1.5')._decimal_shift(-12)].join(' ') }
t('sqrt') { [BigDecimal('2').sqrt(20), BigDecimal('4').sqrt(0), BigDecimal('0.01').sqrt(5)].join(' ') }
t('sqrt down') { BigDecimal.save_rounding_mode { BigDecimal.mode(BigDecimal::ROUND_MODE, :down); [BigDecimal('2').sqrt(10), BigDecimal('16').sqrt(3)].join(' ') } }
t('frac fix') { [BigDecimal('-1.5').frac, BigDecimal('-0.5').fix, BigDecimal('12').frac, BigDecimal('123.456').fix].join(' ') }
t('to_f') { [BigDecimal('1e400').to_f, BigDecimal('-1e-400').to_f, BigDecimal('0.1').to_f].inspect }
t('to_i') { [BigDecimal('-12.9').to_i, BigDecimal('1e20').to_i, BigDecimal('0.5').to_i].inspect }
t('hash') { [BigDecimal('0.1').hash == BigDecimal('0.10').hash, BigDecimal('1').eql?(BigDecimal('1.0'))].inspect }
t('coerce') { BigDecimal('1').add('x', 3) }
t('kernel') { [BigDecimal(Rational(1, 3), 0), BigDecimal(Complex(2, 0)), BigDecimal(nil, exception: false).inspect].join(' ') }
t('precision too large') { BigDecimal(1.5, 17) }
t('exception kwarg') { BigDecimal('1', exception: 1) }
t('identity') { a = BigDecimal('1.5'); [a.equal?(BigDecimal('1.50')), a.equal?(a), { a => 1 }[BigDecimal('1.50')]] }
", @"
float: ""0.3e0 0.1180591620717411e22 0.12e1 0.4383733694592e-8""
float+: 0.13e1
parse: ""0.1e4 0.1e1 0.5e1 0.5e0 0.1e6 0.1e-4 0.1e3 0.15e1 -0.0""
parse spaces: 0.15e1
invalid: ""nil nil nil nil nil nil""
loose: ""0.15e1 0.0 0.1e1 0.12e2 0.0""
huge exponent: ""[3000000001, 6000000001]""
exponent overflow: Infinity
to_s: ""[\""-1 234 567.891\"", \""+0.00 01 23\"", \"" 0.12 34 5e4\"", \""10000000000.0\""]""
to_s 0: ArgumentError: argument must be positive
round up: ""0.0 0.1e0 -0.0""
round modes: ""-0.3e1 -0.2e1 -0.3e1 -0.2e1 -0.2e1 -0.2e1 -0.3e1""
round nil: TypeError: no implicit conversion from nil to integer
round string mode: TypeError: no implicit conversion of String into Integer
limit: ""0.22346e1 0.33333e0 0.12346e1 0.123e1""
div: ""0.33333333333333333333333333333333e0 0.33333e0 0.66666666666666666666666666666667e0 3 [-4, 0.1e1]""
remainder: ""-0.1e1 -0.1e1 0.1e1""
mode: 1
divmod nan mode: FloatDomainError: Computation results in 'NaN' (Not a Number)
precision: ""[[0, 0, 0, 0], [21, 0, 1, 21], [20, 20, 1, -19], [6, 3, 6, 3], [3, 3, 1, -2]]""
shift: ""0.15e4 0.15e-11""
sqrt: ""0.14142135623730950488e1 0.2e1 0.1e0""
sqrt down: ""0.1414213562e1 0.4e1""
frac fix: ""-0.5e0 -0.0 0.0 0.123e3""
to_f: ""[Infinity, -0.0, 0.1]""
to_i: ""[-12, 100000000000000000000, 0]""
hash: ""[true, true]""
coerce: TypeError: String can't be coerced into BigDecimal
kernel: ""0.33333333333333333333333333333333e0 0.2e1 nil""
precision too large: ArgumentError: precision too large.
exception kwarg: ArgumentError: expected true or false as exception: 1
identity: [false, true, 1]
");
        }

        /// <summary>
        /// Exponents at the ends of MRI's 64-bit range: a scale (the exponent less the digit count) below
        /// long.MinValue, and a product or quotient beyond either end, underflow or overflow as bigdecimal
        /// 4.0.1 does instead of wrapping around to a huge exponent of the other sign.
        /// </summary>
        public void BigDecimal_ExponentLimits1() {
            TestOutput(@"
require 'ruby4'
require 'bigdecimal'
def t(label)
  r = begin; v = yield; v.is_a?(BigDecimal) ? v.to_s : v.inspect; rescue => e; ""#{e.class}: #{e.message}""; end
  puts ""#{label}: #{r}""
end
tiny = BigDecimal('1e-9223372036854775800')
t('pow') { BigDecimal('1e-5000000000000000000') ** 2 }
t('mul') { tiny * BigDecimal('1e-100') }
t('div') { tiny / BigDecimal('1e100') }
t('mul over') { BigDecimal('1e9223372036854775700') * BigDecimal('1e1000') }
t('underflow mode') { BigDecimal.save_exception_mode { BigDecimal.mode(BigDecimal::EXCEPTION_UNDERFLOW, true); tiny * BigDecimal('1e-100') } }
t('underflow mode div') { BigDecimal.save_exception_mode { BigDecimal.mode(BigDecimal::EXCEPTION_UNDERFLOW, true); tiny / BigDecimal('1e100') } }
t('parse') { [BigDecimal('0.123456e-9223372036854775805'), BigDecimal('0.1e-9223372036854775808'), BigDecimal('17e-9223372036854775809')].join(' ') }
t('small ops') { x = BigDecimal('0.123456e-9223372036854775805'); [x / 3, x * 3, x + x, x.frac, BigDecimal('0.1e-9223372036854775807') / 10].join(' ') }
t('small dump') { BigDecimal('0.123456e-9223372036854775805')._dump }
", @"
pow: 0.0
mul: 0.0
div: 0.0
mul over: Infinity
underflow mode: FloatDomainError: Exponent underflow
underflow mode div: FloatDomainError: Exponent underflow
parse: ""0.123456e-9223372036854775805 0.1e-9223372036854775808 0.0""
small ops: ""0.41152e-9223372036854775806 0.370368e-9223372036854775805 0.246912e-9223372036854775805 0.123456e-9223372036854775805 0.1e-9223372036854775808""
small dump: ""18:0.123456e-9223372036854775805""
");
        }

        /// <summary>
        /// BigDecimal#to_s and #split write a long digit string in pieces split at powers of ten (BigInteger.ToString
        /// is quadratic); the pieces keep their leading zeros, at and around the split sizes.
        /// </summary>
        public void BigDecimal_LongDigits1() {
            TestOutput(@"
require 'ruby4'
require 'bigdecimal'
srand(3)
ok = [1999, 2000, 2001, 4001, 9000, 20000].map do |d|
  s = '1' + (1...d - 1).map { rand(10).to_s }.join + '7'
  s[d / 3, d / 4] = '0' * (d / 4)
  x = BigDecimal(""0.#{s}e3"")
  [x.split[1] == s, x.to_s == ""0.#{s}e3"", x.to_s('F') == ""#{s[0, 3]}.#{s[3..]}"", (-x).to_s('5F').delete(' ') == ""-#{s[0, 3]}.#{s[3..]}""]
end
p ok.flatten.uniq
p (BigDecimal('1e10000') + 1).to_s('F') == '1' + '0' * 9999 + '1.0'
", @"
[true]
true
");
        }

        /// <summary>
        /// BasicObject#equal? is identity, separate from #== - a class whose == calls equal?
        /// (Set#==) must not recurse through BaseEquals into its own ==.
        /// </summary>
        public void BasicObject_EqualIdentity1() {
            TestOutput(@"
# Set#== in set.rb (not loadable here: no prelude) has this shape
class MySet
  attr_reader :h
  def initialize(*a); @h = {}; a.each { |x| @h[x] = true }; end
  def ==(other); if self.equal?(other) then true elsif other.instance_of?(self.class) then @h == other.h else false end; end
end
class Eq; def ==(o); equal?(o); end; end
class Str < String; def ==(o); equal?(o); end; end
p MySet.new(1).equal?(MySet.new(1)), (s = MySet.new(1)).equal?(s), s == MySet.new(1)
e = Eq.new; p e.equal?(e), e.equal?(Eq.new), e == e, e == Eq.new
t = Str.new('a'); p t.equal?(t), t.equal?(Str.new('a')), 'a'.equal?('a')
p 1.equal?(1), 1.5.equal?(1.5), :a.equal?(:a), nil.equal?(nil), true.equal?(true)
p BasicObject.new.equal?(BasicObject.new)
p BasicObject.instance_method(:equal?) == BasicObject.instance_method(:==)
", @"
false
true
true
true
false
true
false
true
false
false
true
true
true
true
true
false
true
");
        }

        /// <summary>
        /// RbConfig::CONFIG["EXECUTABLE_EXTS"] was missing, and CRuby's tool/lib/find_executable.rb splits it, which
        /// stopped test_rubyoptions before its first test. configure sets it on Windows only.
        /// </summary>
        public void RbConfig_ExecutableExts1() {
            TestOutput(@"
require 'rbconfig'
p RbConfig::CONFIG['EXECUTABLE_EXTS'].split | [RbConfig::CONFIG['EXEEXT']]
", Environment.OSVersion.Platform == PlatformID.Win32NT ? @"["".exe"", "".com"", "".cmd"", "".bat""]" : @"[""""]");
        }

        /// <summary>
        /// all?, any?, none? and one? given a pattern and a block warn "given block not used" at the line that called
        /// them, as MRI does. The prelude asked for the location two frames up, past the end of a top-level script's
        /// backtrace, so the warning had none there, and named the wrong line inside a method. The pattern forms are
        /// C# now (Enumerable.cs) and warn with ReportWarning at the running line, which ir writes to $stderr and
        /// this host counts in its error sink, so what is checked here is that each call warns once.
        /// </summary>
        public void Enumerable_PatternUnusedBlockWarning1() {
            TestOutput(@"
require 'ruby4'
a = [1, 2].all?(1) { }
def m
  [1].none?(1) { }
end
b = m
c = (1..2).one?(1) { }
p a, b, c
", @"
false
false
true
", 0, 3);
        }

        /// <summary>
        /// Array#rotate and #rotate! take their count as a long (MRI's NUM2LONG): a count past an int still rotates,
        /// one past a long is a RangeError, for an empty or a frozen Array too.
        /// </summary>
        public void Array_RotateLongCount1() {
            TestOutput(@"
a = [1, 2, 3]
p a.rotate(2**40), a.rotate(-(2**40) - 1), a.dup.rotate!(2**40 + 1)
p((a.rotate(2**64) rescue $!.class), ([].rotate(2**64) rescue $!.class), ([].freeze.rotate!(2**64) rescue $!.class))
", @"
[2, 3, 1]
[2, 3, 1]
[3, 1, 2]
RangeError
RangeError
RangeError
");
        }

        /// <summary>
        /// Hash#transform_values transforms a copy of the receiver (rb_hash_transform_values): keys the block adds to
        /// the receiver are not visited, and keys it deletes are still in the result.
        /// </summary>
        public void Hash_TransformValuesSnapshot1() {
            TestOutput(@"
h = { a: 1, b: 2, c: 3 }
p h.transform_values { |v| h[:z] = 9; h.delete(:c); v * 2 }, h
i = { a: 1 }
p i.transform_values { |v| i.clear; v }, i
", @"
{a: 2, b: 4, c: 6}
{a: 1, b: 2, z: 9}
{a: 1}
{}
");
        }

        /// <summary>
        /// String#lines with a separator reads the receiver's length after the search for the separator, which
        /// switches a receiver held as bytes (after #bytesize or #getbyte) to characters: a length kept from
        /// before counted bytes, and the copy of the last line ran past the end (review of #218).
        /// </summary>
        public void String_LinesAfterByteRead1() {
            TestOutput(@"
require 'ruby4'
s = ""\u00E9\nab\n\u00FC""; s.bytesize
p s.lines(""\n"").map(&:bytes), s.lines(""\n"", chomp: true).map(&:bytes)
t = ""a\u00E9\r\nb\r\n""; t.getbyte(0)
p t.lines(""\r\n"").map(&:bytes), t.lines(chomp: true).map(&:bytes)
u = ""\u00E9\u00FCab\u00FC\u00FC""; u.bytesize
p u.lines(""\u00FC"").map(&:bytes), u.each_line(""\u00FC"").map(&:size)
", @"
[[195, 169, 10], [97, 98, 10], [195, 188]]
[[195, 169], [97, 98], [195, 188]]
[[97, 195, 169, 13, 10], [98, 13, 10]]
[[97, 195, 169], [98]]
[[195, 169, 195, 188], [97, 98, 195, 188], [195, 188]]
[2, 3, 1]
");
        }

        /// <summary>
        /// Hash#dig asks a Hash or an Array whose #dig is redefined - in a subclass or on the object itself - whether it
        /// has #dig, as it asks any other object, and does not ask one whose #dig is the built-in one, whatever its
        /// respond_to? says (rb_obj_dig takes its short cut while rb_method_basic_definition_p). A #dig the program
        /// defines in Array itself is a redefinition too.
        /// </summary>
        public void Hash_DigSubclass1() {
            TestOutput(@"
require 'ruby4'
class H2 < Hash; def dig(*k) = [:over, k]; def respond_to?(m, priv = false) = m == :dig ? false : super; end
class A2 < Array; def dig(*k) = [:over, k]; def respond_to?(m, priv = false) = m == :dig ? false : super; end
class H3 < Hash; def dig(*k) = [:over, k]; end
p(({ a: H2.new }.dig(:a, 1) rescue $!.message), ({ a: A2.new }.dig(:a, 1, 2, 3, 4) rescue $!.message))
p({ a: H3.new }.dig(:a, 1), { a: H3.new }.dig(:a, 1, 2, 3, 4), { a: H3[b: 1] }.dig(:a), { a: { b: [5, 6] } }.dig(:a, :b, 1))
class H4 < Hash; def respond_to?(m, priv = false) = m == :dig ? false : super; end
class A4 < Array; def respond_to?(m, priv = false) = m == :dig ? false : super; end
p({ a: H4[:x, 3] }.dig(:a, :x), { a: A4[7, 8] }.dig(:a, 1))
h = {}; def h.dig(*) = :over; def h.respond_to?(m, priv = false) = m == :dig ? false : super
g = { b: 1 }; def g.respond_to?(m, priv = false) = m == :dig ? false : super
p(({ a: h }.dig(:a, :b) rescue $!.class), { a: g }.dig(:a, :b))
a = [5]; def a.respond_to?(m, priv = false) = m == :dig ? false : super
p({ a: a }.dig(:a, 0))
class Array; alias_method :dig0, :dig; def dig(*) = :over; end
p(({ a: a }.dig(:a, 0) rescue $!.class), { a: [5] }.dig(:a, 0))
", @"
""H2 does not have #dig method""
""A2 does not have #dig method""
[:over, [1]]
[:over, [1, 2, 3, 4]]
{b: 1}
6
3
8
TypeError
1
5
TypeError
:over
");
        }

        /// <summary>
        /// Hash#transform_values replaces each value where its entry is (rb_hash_stlike_foreach_with_replace), not through
        /// its key: keys the block makes equal stay two entries. compare_by_identity carries over, the default does not.
        /// </summary>
        public void Hash_TransformValuesMutatedKey1() {
            TestOutput(@"
require 'ruby4'
a = [1]; b = [2]; h = { a => 10, b => 20 }
r = h.transform_values { |v| b.replace([1]); v + 1 }
p r.size, r.to_a, h.size
k = { a: 1 }.compare_by_identity; k[""x"".dup] = 2; k[""x"".dup] = 3
t = k.transform_values { |v| v * 10 }
p t, t.compare_by_identity?, Hash.new(5).merge(a: 1).transform_values { |v| v }.default
p({ a: 1, b: 2 }.transform_values { |v| break :out if v == 2; v }, { nil => 1 }.transform_values { |v| v + 1 })
", @"
2
[[[1], 11], [[1], 21]]
2
{a: 10, ""x"" => 20, ""x"" => 30}
true
nil
:out
{nil => 2}
");
        }

        /// <summary>
        /// The KeyError of Hash#fetch may leave its backtrace until a rescue exposes it only while nothing can have kept
        /// it. A TracePoint on :raise or on :c_call (which sees it being initialized) that keeps it and disables itself,
        /// and a KeyError.new of the program's that keeps it and removes itself, all have: read after the rescuing frame
        /// is gone, the backtrace is still the raise's.
        /// </summary>
        public void Hash_FetchKeptKeyError1() {
            TestOutput(@"
require 'ruby4'
H = {}
def f1 = H.fetch(:x)
def g1 = (begin; f1; rescue KeyError; nil; end)
20000.times { g1 }
kept = nil
tp = TracePoint.new(:raise) { |t| kept = t.raised_exception; t.disable }
tp.enable
g1
tp.disable
p kept.class, kept.backtrace.map { |l| l[/'(.*)'/, 1] }
seen = nil
tc = TracePoint.new(:c_call) { |t| if KeyError === t.self then seen = t.self; t.disable end }
tc.enable
g1
tc.disable
p seen.backtrace.map { |l| l[/'(.*)'/, 1] }
made = nil
make = KeyError.method(:new)
KeyError.define_singleton_method(:new) { |*a| made = make.call(*a); KeyError.singleton_class.send(:remove_method, :new); made }
g1
p(made.nil? || made.backtrace.none? { |l| l.include?('Exception#backtrace') })
", @"
KeyError
[""Hash#fetch"", ""Object#f1"", ""Object#g1"", ""<main>""]
[""Hash#fetch"", ""Object#f1"", ""Object#g1"", ""<main>""]
true
");
        }

        /// <summary>
        /// The pattern forms of all?, any?, none? and one? are C# overloads, not prelude wrappers: the pattern's #===
        /// is called as MRI's rb_funcall calls it, a private one included; an Array walks itself and does not call
        /// #each; and a later Array#any? (prepended here, run hot) still takes over.
        /// </summary>
        public void Enumerable_PredicatePattern1() {
            TestOutput(@"
require 'ruby4'
class Pat; private def ===(o) = o == 2; end
class A < Array; def each = raise('each called'); end
def f(a) = [a.any? { |x| x > 2 }, a.any?(Pat.new), a.all?(Integer), a.none?(2..2), a.one?(3)]
r = []
3000.times do |i|
  r << f(i < 2000 ? [1, 2, 3] : A[1, 2, 3])
  Array.prepend(Module.new { def any?(*, &) = :redef }) if i == 2500
end
p r.tally
p({a: 1}.any?(Array), (1..4).one?(4), [[1, 2]].all? { |a, b| b == 2 })
b = []
p A[1, 2].one? { |x| x }, A[1, nil].one?, A[nil, 2].one? { |x| x }, A[1, 2].one? { |x| break :brk }
p [1, 2].one? { |x| b << x; b.size < 4 ? (b << 9; false) : false }, b
", @"
{[true, true, true, false, true] => 2501, [:redef, :redef, true, false, true] => 499}
true
true
true
false
true
true
:brk
false
[1, 9, 2, 9]
");
        }

        /// <summary>
        /// Enumerable#tally given a BasicObject to count into raises MRI's TypeError: the prelude asked it #nil? and
        /// #is_a?, which a BasicObject does not answer, and raised NoMethodError.
        /// </summary>
        public void Enumerable_TallyBasicObject1() {
            TestOutput(@"
require 'ruby4'
p(([1].tally(BasicObject.new) rescue $!), ((1..2).tally(BasicObject.new) rescue $!), ([1].tally(Object.new) rescue $!))
p [1, 1].tally({1 => 1}), (1..2).tally
", @"
#<TypeError: no implicit conversion of BasicObject into Hash>
#<TypeError: no implicit conversion of BasicObject into Hash>
#<TypeError: no implicit conversion of Object into Hash>
{1 => 3}
{1 => 1, 2 => 1}
");
        }

        /// <summary>
        /// inject(:op) calls the operator publicly, as MRI's rb_funcallv_public does since [Bug #13592]: a private #+
        /// is a NoMethodError, for an Array's fast path too.
        /// </summary>
        public void Enumerable_InjectPrivateOp1() {
            TestOutput(@"
require 'ruby4'
k = Class.new { include Enumerable; def each; yield 1; yield 2; yield 3; end }
%i[+ *].each do |op|
  begin
    Integer.class_eval { private op }
    p((k.new.inject(op) rescue $!), ([1, 2, 3].inject(op) rescue $!), ((1..3).inject(op) rescue $!))
  ensure
    Integer.class_eval { public op }
  end
end
p k.new.inject(:+), [1, 2, 3].inject(:+), [1, 2, 3].inject(10, :*)
", @"
#<NoMethodError: private method '+' called for an instance of Integer>
#<NoMethodError: private method '+' called for an instance of Integer>
#<NoMethodError: private method '+' called for an instance of Integer>
#<NoMethodError: private method '*' called for an instance of Integer>
#<NoMethodError: private method '*' called for an instance of Integer>
#<NoMethodError: private method '*' called for an instance of Integer>
6
6
60
");
        }

        /// <summary>
        /// A Range is an 'o' record of excl, begin and end, and a subclass's instance variables go in an "I" wrapper
        /// around it, as MRI writes them; they were written into the record and lost on loading. The range is in the
        /// link table before its ends are read (range_loader), so one that is its own begin and end comes back as one.
        /// </summary>
        public void Marshal_RangeRecord1() {
            TestOutput(@"
class MyRange < Range; def initialize(v, *args) super(*args); @v = v; end end
d = Marshal.dump(MyRange.new(4, 5, 8, false))
p d
r = Marshal.load(d)
p r.class, r.instance_variables, r, r.frozen?, Marshal.load(Marshal.dump(1..2)).frozen?
p Marshal.load(""\x04\bo:\fMyRange\t:\texclF:\nbegini\n:\bendi\r:\a@vi\t"").instance_variables
class CyclicRange < Range; def <=>(o); true; end; end
c = CyclicRange.allocate
c.instance_eval { initialize(c, c) }
l = Marshal.load(Marshal.dump(c))
p l.class, l.begin.equal?(l), l.end.equal?(l)
", @"
""\x04\bIo:\fMyRange\b:\texclF:\nbegini\n:\bendi\r\x06:\a@vi\t""
MyRange
[:@v]
5..8
false
true
[]
CyclicRange
true
true
");
        }

        /// <summary>
        /// Marshal.load of a Time subclass's dump answers an instance of the subclass (MRI's time_mload allocates the
        /// receiver of _load); a Regexp record without an encoding is a Ruby 1.8 one, whose escapes of letters 1.8 did
        /// not define lose their backslash; and a class defined in a singleton class, whose path starts with "#", is
        /// anonymous to Marshal.dump.
        /// </summary>
        public void Marshal_LoadedClasses1() {
            TestOutput(@"
class MyTime < Time; def initialize(v, *args) super(*args); @v = v; end end
t = Marshal.load(Marshal.dump(MyTime.new(10)))
p t.class, t.instance_variables
r = Marshal.load(""\004\b/\fa\\u3042\000"")
p r.source, Marshal.load(Marshal.dump(/a\\u3042/)) == /a\\u3042/
o = Object.new
c = class << o; class C; self; end; end
p((Marshal.dump(c) rescue $!.class), (Marshal.dump(c.new) rescue $!.class))
", @"
MyTime
[:@v]
""au3042""
true
TypeError
TypeError
");
        }

        /// <summary>
        /// Time.new takes :dst and :std for the zone, as MRI's time_init_args does: a local time, the symbol choosing
        /// between the two readings of an hour the clocks go back over. They were "can't convert Symbol into an exact
        /// number", which failed 47 of CRuby's test_time_tz tests.
        /// </summary>
        public void Time_NewDstStdZone1() {
            TestOutput(@"
local = Time.new(2000, 1, 1, 12, 0, 0)
p Time.new(2000, 1, 1, 12, 0, 0, :std) == local, Time.new(2000, 1, 1, 12, 0, 0, :dst) == local
p Time.new(2000, 1, 1, 12, 0, 0, :std).utc?, Time.new(2000, 7, 1, 12, 0, 0, :dst).utc_offset == Time.new(2000, 7, 1, 12, 0, 0).utc_offset
p((Time.new(2000, 1, 1, 0, 0, 0, :foo) rescue $!))
p Time.new(2019, 1, 1, 0, 0, 0, 'utc').utc?, Time.new(2019, 1, 1, 0, 0, 0, 'Utc').utc?, (Time.new(2019, 1, 1, 0, 0, 0, 'z') rescue $!.class)
", @"
true
true
false
true
#<TypeError: can't convert Symbol into an exact number>
true
true
ArgumentError
");
        }

        /// <summary>
        /// nil, true and false cannot be cloned unfrozen, as MRI's special_object_p says of them: clone(freeze: false)
        /// is "can't unfreeze NilClass" and the like, as for an Integer or a Symbol.
        /// </summary>
        public void Kernel_CloneSpecialConstants1() {
            TestOutput(@"
require 'ruby4'
p((true.clone(freeze: false) rescue $!), (nil.clone(freeze: false) rescue $!), (false.clone(freeze: false) rescue $!))
p nil.clone, true.clone(freeze: true), (nil.clone(freeze: 1) rescue $!)
", @"
#<ArgumentError: can't unfreeze TrueClass>
#<ArgumentError: can't unfreeze NilClass>
#<ArgumentError: can't unfreeze FalseClass>
nil
true
#<ArgumentError: unexpected value for freeze: Integer>
");
        }

        /// <summary>
        /// Struct#inspect and Data#inspect write a member that is not a local or constant name as its Symbol, as MRI's
        /// rb_struct_inspect does (#&lt;struct :@a=1&gt;); and a Struct member writer reports its parameter as `_`.
        /// </summary>
        public void Struct_InspectMemberNames1() {
            TestOutput(@"
require 'ruby4'
k = Struct.new(:@a, :b, :c?, :E, :""f g"")
p k.new(1, 2, 3, 4, 5)
d = Data.define(:@a, :b)
p d.new(1, 2)
s = Struct.new(:a)
p s.instance_method(:a=).parameters, s.instance_method(:a).parameters
", @"
#<struct :@a=1, b=2, :c?=3, E=4, :""f g""=5>
#<data :@a=1, b=2>
[[:req, :_]]
[]
");
        }

        /// <summary>
        /// "comparison of X with Y failed" names an anonymous class by its #to_s, as MRI's rb_cmperr does (PRIsVALUE):
        /// a class that says what it is (EnvUtil.labeled_class) is named so, not #&lt;Class:0x...&gt;.
        /// </summary>
        public void Comparison_AnonymousClassName1() {
            TestOutput(@"
e = Class.new { singleton_class.class_eval { define_method(:to_s) { 'Labeled' }; alias inspect to_s } }
begin; 1.0 < e.new; rescue => x; puts x.message; end
begin; 1 < e.new; rescue => x; puts x.message; end
begin; 1 < nil; rescue => x; puts x.message; end
", @"
comparison of Float with Labeled failed
comparison of Integer with Labeled failed
comparison of Integer with nil failed
");
        }

        /// <summary>
        /// attr_reader and attr_writer methods are C methods to CRuby's TracePoint: :c_call and :c_return, through
        /// every kind of call, in a method the JIT compiled before the TracePoint was enabled too, and nothing once it is off.
        /// </summary>
        public void TracePoint_AttrAccessorCCall1() {
            TestOutput(@"
require 'ruby4'
class C; attr_accessor :x; attr_reader :r; attr_writer :w; def initialize; @r = 1; end; end
c = C.new
ev = []
tp = TracePoint.new(:c_call, :c_return, :call, :return) { |t| ev << [t.event, t.method_id, t.defined_class, (t.return_value if t.event.to_s.end_with?(""return""))] if t.defined_class == C }
tp.enable { c.x = 5; c.x; c.r; c.w = 2; c.send(:x); c.public_send(:x=, 3); c.method(:x).call }
ev.each { |e| p e }
class D; attr_accessor :x; def initialize; @x = 0; end; def bump; self.x = x + 1; end; def loop_read(n) = (s = 0; i = 0; while i < n; s += x; i += 1; end; s); end
c = D.new
5000.times { c.bump; c.loop_read(3) }
ev2 = []
tp2 = TracePoint.new(:c_call, :c_return) { |t| ev2 << [t.event, t.method_id] if t.defined_class == D }
tp2.enable { c.bump; c.loop_read(2) }
p ev2
ev2.clear
3000.times { c.bump; c.loop_read(3) }
p ev2, c.x
", @"
[:c_call, :x=, C, nil]
[:c_return, :x=, C, 5]
[:c_call, :x, C, nil]
[:c_return, :x, C, 5]
[:c_call, :r, C, nil]
[:c_return, :r, C, 1]
[:c_call, :w=, C, nil]
[:c_return, :w=, C, 2]
[:c_call, :x, C, nil]
[:c_return, :x, C, 5]
[:c_call, :x=, C, nil]
[:c_return, :x=, C, 3]
[:c_call, :x, C, nil]
[:c_return, :x, C, 3]
[[:c_call, :x], [:c_return, :x], [:c_call, :x=], [:c_return, :x=], [:c_call, :x], [:c_return, :x], [:c_call, :x], [:c_return, :x]]
[]
8001
");
        }

        /// <summary>
        /// A Float that does not fit an integer is named as C's "%-.10g" prints it, as MRI's rb_out_of_long does:
        /// "float Inf out of range of integer", "1e+30", "NaN".
        /// </summary>
        public void Float_OutOfRangeMessage1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  p [l, yield]
rescue => e
  p [l, e.class, e.message]
end
t(:take_inf) { [1].take(Float::INFINITY) }
t(:take_ninf) { [1].take(-Float::INFINITY) }
t(:first_nan) { [1].first(Float::NAN) }
t(:big) { [1].take(1e30) }
t(:ary_new) { Array.new(Float::INFINITY) }
t(:str_mul) { ""a"" * Float::INFINITY }
t(:at) { [1][1e19] }
t(:idx) { [1][Float::NAN] }
t(:mul) { [1] * 1e20 }
t(:fmt) { ""%c"" % 1e30 }
t(:fmt2) { ""%*d"" % [1e20, 1] }
t(:small) { [1].take(-9.5e18) }
", @"
[:take_inf, RangeError, ""float Inf out of range of integer""]
[:take_ninf, RangeError, ""float -Inf out of range of integer""]
[:first_nan, RangeError, ""float NaN out of range of integer""]
[:big, RangeError, ""float 1e+30 out of range of integer""]
[:ary_new, RangeError, ""float Inf out of range of integer""]
[:str_mul, RangeError, ""float Inf out of range of integer""]
[:at, RangeError, ""float 1e+19 out of range of integer""]
[:idx, RangeError, ""float NaN out of range of integer""]
[:mul, RangeError, ""float 1e+20 out of range of integer""]
[:fmt, RangeError, ""float 1e+30 out of range of integer""]
[:fmt2, RangeError, ""float 1e+20 out of range of integer""]
[:small, RangeError, ""float -9.5e+18 out of range of integer""]
");
        }

        /// <summary>
        /// round, floor, ceil and truncate convert Float digits as MRI's rb_num2int does: to a long first (NaN and huge
        /// values: "float ... out of range of integer"), then to an int ("integer 3000000000 too big to convert to 'int'").
        /// </summary>
        public void Float_RoundDigitsRange1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  p [l, yield]
rescue => e
  p [l, e.class, e.message]
end
t(:f_big) { 1.5.round(1e30) }
t(:f_neg) { 1.5.round(-3e9) }
t(:f_nan) { 1.5.round(0.0 / 0) }
t(:i_big) { 1.round(3e9) }
t(:floor) { 1.5.floor(3e9) }
t(:ceil) { 1.5.ceil(-2147483649.5) }
t(:ok) { 1.25.round(1.9) }
t(:trunc) { 12.5.truncate(-1.5) }
t(:rational) { Rational(3, 2).round(3e9) }
", @"
[:f_big, RangeError, ""float 1e+30 out of range of integer""]
[:f_neg, RangeError, ""integer -3000000000 too small to convert to 'int'""]
[:f_nan, RangeError, ""float NaN out of range of integer""]
[:i_big, RangeError, ""integer 3000000000 too big to convert to 'int'""]
[:floor, RangeError, ""integer 3000000000 too big to convert to 'int'""]
[:ceil, RangeError, ""integer -2147483649 too small to convert to 'int'""]
[:ok, 1.3]
[:trunc, 10]
[:rational, TypeError, ""not an integer""]
");
        }

        /// <summary>
        /// sort_by and min_by(n) gather the keys without calling a program's own Array#<<, as MRI's do.
        /// </summary>
        public void Enumerable_SortByOwnPush1() {
            TestOutput(@"
require 'ruby4'
H = { a: 3, b: 1, c: 2, d: 1 }
class Array; alias __saved_push__ <<; remove_method :<<; def <<(x) = raise(""no""); end
begin
  p H.sort_by { |k, v| v }, [3, 1, 2].sort_by { -_1 }, H.min_by(2) { |k, v| v }, (1..4).sort_by { -_1 }
ensure
  class Array; remove_method :<<; alias << __saved_push__; end
end
p [1] << 2
", @"
[[:b, 1], [:d, 1], [:c, 2], [:a, 3]]
[3, 2, 1]
[[:b, 1], [:d, 1]]
[4, 3, 2, 1]
[1, 2]
");
        }

        /// <summary>
        /// The expression of an endless def is not a line to TracePoint :line (prism gives it no newline flag): CRuby reports
        /// no event for it, with or without a rescue modifier, but does for statements in parentheses in it and in a block.
        /// (The lines are one more than ruby's for the same text: the snippet starts on its second line.)
        /// </summary>
        public void TracePoint_EndlessDefLine1() {
            TestOutput(@"
def e1 = 42
def e2(x) = x + 1
def e3 = (y = 1; y + 1)
def e4(x = 1) = x rescue 2
def e5 = (42)
def e6 = [1].map { _1 }
def e7 = [1].map { |x|
  x }
def n1
  42
end
lines = []
tp = TracePoint.new(:line) { |t| lines << [t.lineno, t.method_id] if t.method_id }
tp.enable { e1; e2(1); e3; e4; e5; e6; e7; n1 }
p lines
", @"
[[4, :e3], [6, :e5], [7, :e6], [9, :e7], [11, :n1]]
");
        }

        /// <summary>
        /// Float#divmod of an infinite dividend by a finite divisor: MRI's flodivmod takes the quotient as the dividend itself,
        /// so Float::INFINITY.divmod(-2) is FloatDomainError "Infinity".
        /// </summary>
        public void Float_DivmodInfinite1() {
            TestOutput(@"
require 'ruby4'
[-> { Float::INFINITY.divmod(-2) }, -> { (-Float::INFINITY).divmod(2) }, -> { Float::INFINITY.divmod(2.5) }, -> { Float::NAN.divmod(2) },
 -> { Float::INFINITY.div(-2) }, -> { Float::INFINITY % -2 }, -> { 7.5.divmod(-2) }].each { |l| p((l.call rescue $!)) }
", @"
#<FloatDomainError: Infinity>
#<FloatDomainError: -Infinity>
#<FloatDomainError: Infinity>
#<FloatDomainError: NaN>
#<FloatDomainError: -Infinity>
NaN
[-4, -0.5]
");
        }

        /// <summary>
        /// Rational#coerce of what it cannot take names the class (nurat_coerce: "NilClass can't be coerced into Rational"); and
        /// Numeric#divmod computes the modulo first (gcc's order of num_divmod's arguments), so a coerce is asked once before the error.
        /// </summary>
        public void Rational_CoerceAndDivmod1() {
            TestOutput(@"
require 'ruby4'
class C1
  @@log = []
  def self.log = @@log
  def coerce(o) = (@@log << :coerce; [o, 2])
end
p((Rational(3, 4).divmod(C1.new) rescue $!.class), C1.log)
p((Rational(3, 4).coerce(nil) rescue $!), (Rational(3, 4).coerce(""x"") rescue $!), (Rational(3, 4).coerce(:s) rescue $!), Rational(3, 4).coerce(2))
", @"
NoMethodError
[:coerce]
#<TypeError: NilClass can't be coerced into Rational>
#<TypeError: String can't be coerced into Rational>
#<TypeError: Symbol can't be coerced into Rational>
[(2/1), (3/4)]
");
        }

        /// <summary>
        /// Kernel#Integer: a string of only whitespace and a sign is "invalid value" before the radix is looked at (rb_int_parse_cstr),
        /// and the message quotes the string with rb_inspect, which escapes non-ASCII for a US-ASCII default external. Util/numeric-conversion-matrix.rb.
        /// </summary>
        public void Kernel_IntegerSignOnlyAndInspect1() {
            TestOutput(@"
require 'ruby4'
v, $VERBOSE = $VERBOSE, nil; Encoding.default_external = Encoding::US_ASCII; $VERBOSE = v
[-> { Integer(""-"", 1) }, -> { Integer(""+"", 37) }, -> { Integer("" - "", 2) }, -> { Integer(""1"", 1) }, -> { Integer("""", 1) },
 -> { Integer("" "", 37) }, -> { Integer("" 1"") }, -> { Integer(""1 "", 16) }, -> { Integer(""é1"") }, -> { Integer(""1\xff"".b) },
 -> { Integer(""-"", exception: false) }, -> { Integer(""+-1"") }].each { |l| p((l.call rescue $!)) }
", @"
#<ArgumentError: invalid value for Integer(): ""-"">
#<ArgumentError: invalid value for Integer(): ""+"">
#<ArgumentError: invalid value for Integer(): "" - "">
#<ArgumentError: invalid radix 1>
#<ArgumentError: invalid radix 1>
#<ArgumentError: invalid value for Integer(): "" "">
#<ArgumentError: invalid value for Integer(): ""\u00A01"">
#<ArgumentError: invalid value for Integer(): ""1\u00A0"">
#<ArgumentError: invalid value for Integer(): ""\u00E91"">
#<ArgumentError: invalid value for Integer(): ""1\xFF"">
nil
#<ArgumentError: invalid value for Integer(): ""+-1"">
");
        }

        /// <summary>
        /// Rational() and Complex() of something with no to_r / to_c name nil, true and false by value (convert_type_err):
        /// "can't convert true into Rational". Util/numeric-conversion-matrix.rb.
        /// </summary>
        public void Kernel_RationalComplexSpecialMessage1() {
            TestOutput(@"
require 'ruby4'
[-> { Rational(true) }, -> { Complex(false) }, -> { Rational(nil) }, -> { Complex(nil) }, -> { Rational(:s) }, -> { Complex(Object.new) }].each { |l| p((l.call rescue $!).message.sub(/0x\h+/, ""XX"")) }
", @"
""can't convert true into Rational""
""can't convert false into Complex""
""can't convert nil into Rational""
""can't convert nil into Complex""
""can't convert Symbol into Rational""
""can't convert Object into Complex""
");
        }

        /// <summary>
        /// A directive the format string ends in after flags, or after a %1$ or %<name> whose argument MRI has fetched by then
        /// (too few arguments, one hash required first), is "malformed format string"; so is one a newline or NUL ends. Util/format-matrix.rb.
        /// </summary>
        public void Sprintf_MalformedEnd1() {
            TestOutput(@"
require 'ruby4'
[""%-"", ""%#"", ""% "", ""%+"", ""%0"", ""%5"", ""%."", ""%*"", ""%"", ""%1$"", ""%<a>"", ""%{"", ""%\n"", ""%\0"", ""% \n"", ""a%\nb""].each do |f|
  p [f, (format(f) rescue $!.message), (format(f, 1) rescue $!.message), (format(f, a: 1) rescue $!.message)]
end
", @"
[""%-"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""%#"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""% "", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""%+"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""%0"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""%5"", ""malformed format string - %*[0-9]"", ""malformed format string - %*[0-9]"", ""malformed format string - %*[0-9]""]
[""%."", ""malformed format string - %*[0-9]"", ""malformed format string - %*[0-9]"", ""malformed format string - %*[0-9]""]
[""%*"", ""malformed format string - %*[0-9]"", ""malformed format string - %*[0-9]"", ""malformed format string - %*[0-9]""]
[""%"", ""incomplete format specifier; use %% (double %) instead"", ""incomplete format specifier; use %% (double %) instead"", ""incomplete format specifier; use %% (double %) instead""]
[""%1$"", ""too few arguments"", ""malformed format string"", ""malformed format string""]
[""%<a>"", ""one hash required"", ""one hash required"", ""malformed format string""]
[""%{"", ""malformed name - unmatched parenthesis"", ""malformed name - unmatched parenthesis"", ""malformed name - unmatched parenthesis""]
[""%\n"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""%\u0000"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""% \n"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
[""a%\nb"", ""malformed format string"", ""malformed format string"", ""malformed format string""]
");
        }

        /// <summary>
        /// Array#pack's float directives take a Numeric only (MRI's rb_to_float): an object with #to_f that is not one is
        /// "can't convert ToF into Float", nil and true by value. Util/pack-matrix.rb.
        /// </summary>
        public void Pack_FloatOfNonNumeric1() {
            TestOutput(@"
require 'ruby4'
class ToF; def to_f = 1.5; end
class N < Numeric; def to_f = 2.5; end
[-> { [ToF.new].pack(""D"") }, -> { [N.new].pack(""g"") }, -> { [nil].pack(""D"") }, -> { [true].pack(""e"") }, -> { [""1""].pack(""D"") },
 -> { [2**70].pack(""D"") }, -> { [Rational(1, 2)].pack(""E"") }, -> { [:s].pack(""f"") }].each { |l| p((l.call rescue $!)) }
", @"
#<TypeError: can't convert ToF into Float>
""@ \x00\x00""
#<TypeError: can't convert nil into Float>
#<TypeError: can't convert true into Float>
#<TypeError: can't convert String into Float>
""\x00\x00\x00\x00\x00\x00PD""
""\x00\x00\x00\x00\x00\x00\xE0?""
#<TypeError: can't convert Symbol into Float>
");
        }

        /// <summary>
        /// String#unpack's "@" with no count seeks to 0, but at the end of the format it counts 1, as every directive does there
        /// (MRI's p >= pend: len = 1): "".unpack("@") is "@ outside of string", "".unpack("@C") [nil]. Util/unpack-matrix.rb.
        /// </summary>
        public void Unpack_AtEnd1() {
            TestOutput(@"
require 'ruby4'
["""", ""a"", ""ab""].each { |s| [""@"", ""C@"", ""@C"", ""x@"", ""@0"", ""C@0"", ""@*"", ""C@*""].each { |f| puts ""#{s.inspect} #{f} #{(s.unpack(f) rescue $!.message).inspect}"" } }
", @"
"""" @ ""@ outside of string""
"""" C@ ""@ outside of string""
"""" @C [nil]
"""" x@ ""x outside of string""
"""" @0 []
"""" C@0 [nil]
"""" @* []
"""" C@* [nil]
""a"" @ []
""a"" C@ [97]
""a"" @C [97]
""a"" x@ []
""a"" @0 []
""a"" C@0 [97]
""a"" @* []
""a"" C@* [97]
""ab"" @ []
""ab"" C@ [97]
""ab"" @C [97]
""ab"" x@ []
""ab"" @0 []
""ab"" C@0 [97]
""ab"" @* []
""ab"" C@* [97]
");
        }

        /// <summary>
        /// String#undump passes \s and \0 through as they are, as MRI's str_undump does with every escape #dump does not write.
        /// Util/string-methods-matrix.rb.
        /// </summary>
        public void String_UndumpUnknownEscapes1() {
            TestOutput(@"
require 'ruby4'
['""\\s""', '""\\0""', '""\\e""', '""\\a\\b\\t\\n\\v\\f\\r""', '""\\q""', '""\\1""', '""\\x41""', '""\\u0041""', '""\\#""', '""\\""""'].each { |s| p((s.undump rescue $!)) }
p ""a\0b\e あ"".dump.undump == ""a\0b\e あ""
", @"
""\\s""
""\\0""
""\e""
""\a\b\t\n\v\f\r""
""\\q""
""\\1""
""A""
""A""
""#""
""\""""
true
");
        }

        /// <summary>
        /// With Warning#warn undefined, Kernel#warn fails as MRI's call to it does, with NoMethodError, rather than a
        /// NameError from asking for the method first (CRuby's TestException#test_undef_Warning_warn).
        /// </summary>
        public void Warning_UndefinedWarn1() {
            TestOutput(@"
require 'ruby4'
Warning.undef_method(:warn)
begin
  warn ""x""
rescue NoMethodError => e
  p e.class, e.message
end
", @"
NoMethodError
""undefined method 'warn' for module Warning""
");
        }

        /// <summary>
        /// Warning[], Warning[]= and Warning.categories are singleton methods only: #warn is the one instance method,
        /// for a module that extends Warning to override.
        /// </summary>
        public void Warning_InstanceMethods1() {
            TestOutput(@"
require 'ruby4'
p Warning.instance_methods(false), Warning.singleton_methods.sort
o = Object.new.extend(Warning)
p o.respond_to?(:warn), o.respond_to?(:categories), o.respond_to?(:[])
p [true, false].include?(Warning[:deprecated]), Warning.categories.include?(:experimental)
", @"
[:warn]
[:[], :[]=, :categories, :warn]
true
false
false
true
true
");
        }

        /// <summary>
        /// Exception#detailed_message of a message that is not valid in its encoding: MRI's rb_decorate_message finds its lines
        /// with memchr, where String#split refused it (an ArgumentError, and the report of such a SyntaxError said only its class).
        /// </summary>
        public void Exception_DetailedMessageInvalidBytes1() {
            TestOutput(@"
require 'ruby4'
e = SyntaxError.new(""x.rb:2: syntax error found\n> 2 | p \""Stra\xC3\x9Fe\""\n"".b.force_encoding(""US-ASCII""))
p e.detailed_message(highlight: false)
p e.detailed_message(highlight: false).encoding
p RuntimeError.new(""a\xFF\nb"").detailed_message(highlight: true)
", @"
""x.rb:2: syntax error found (SyntaxError)\n> 2 | p \""Stra\xC3\x9Fe\""\n""
#<Encoding:US-ASCII>
""\e[1ma\xFF (\e[1;4mRuntimeError\e[m\e[1m)\e[m\n\e[1mb\e[m""
");
        }

        /// <summary>
        /// Encoding::UNICODE_VERSION, which the standard library's unicode_normalize checks its tables against
        /// (CRuby's TestRequireLib for unicode_normalize/normalize and tables).
        /// </summary>
        public void Encoding_UnicodeVersion1() {
            TestOutput(@"
p Encoding::UNICODE_VERSION, Encoding::UNICODE_VERSION.frozen?, Encoding::UNICODE_VERSION.encoding
", @"
""17.0.0""
true
#<Encoding:US-ASCII>
");
        }

        /// <summary>
        /// Marshal.load's proc does not see an object an 'I' record wraps until its instance variables are read (MRI's
        /// partial_objects): a string whose @v is itself is not frozen by :freeze.to_proc before @v is set
        /// (CRuby's TestMarshal::TestMarshalFreezeProc#test_string_subclass_cycle).
        /// </summary>
        public void Marshal_ProcPartialObject1() {
            TestOutput(@"
class MyString < String
  def initialize(v, *args)
    super(*args)
    @v = v
  end
end
str = MyString.new(10, ""b"")
str.instance_eval { @v = str }
o = Marshal.load(Marshal.dump(str), :freeze.to_proc)
p o.frozen?, o.instance_eval { @v }.equal?(o)
log = []
Marshal.load(Marshal.dump(str), ->(x) { log << x.class; x })
p log
", @"
true
true
[TrueClass, MyString]
");
        }

        /// <summary>
        /// Time#_dump writes any year, as MRI's time_mdump does: one outside 1900...1900+0xffff is the nearer end in the
        /// sixteen bits and the distance from it after the eight bytes; Time._load reads it back. The dumps are CRuby's
        /// byte for byte (CRuby's TestMarshal#test_recursive_userdef dumps Time.utc(0)).
        /// </summary>
        public void Marshal_TimeAnyYear1() {
            TestOutput(@"
[Time.utc(0), Time.utc(1850, 3, 4, 5, 6, 7), Time.utc(-12345, 6), Time.utc(99999, 12, 31, 23, 59, 59), Time.utc(2000, 1, 2, 3, 4, 5.5), Time.at(-1e10).utc, Time.utc(1899, 12, 31), Time.utc(67435, 1, 1), Time.utc(67436, 1, 1)].each do |t|
  d = Marshal.dump(t)
  l = Marshal.load(d)
  p [d.unpack1(""H*""), l, l == t]
end
p Marshal.load(Marshal.dump(Time.new(1800, 1, 1, 0, 0, 0, ""+05:00"")))
", @"
[""040849753a0954696d6510200000c000000000076c07063a097a6f6e65492208555443063a064546"", 0000-01-01 00:00:00 UTC, true]
[""040849753a0954696d650f850800c0000070180632063a097a6f6e65492208555443063a064546"", 1850-03-04 05:06:07 UTC, true]
[""040849753a0954696d6510201400c00000000007a537063a097a6f6e65492208555443063a064546"", -12345-06-01 00:00:00 UTC, true]
[""040849753a0954696d6510f7efffff0000b0ef07347f063a097a6f6e65492208555443063a064546"", 99999-12-31 23:59:59 UTC, true]
[""040849753a0954696d650d430019c020a15710063a097a6f6e65492208555443063a064546"", 2000-01-02 03:04:05.5 UTC, true]
[""040849753a0954696d650f460500c00000403506f7063a097a6f6e65492208555443063a064546"", 1653-02-10 06:13:20 UTC, true]
[""040849753a0954696d650fe02f00c0000000000601063a097a6f6e65492208555443063a064546"", 1899-12-31 00:00:00 UTC, true]
[""040849753a0954696d650d20c0ffff00000000063a097a6f6e65492208555443063a064546"", 67435-01-01 00:00:00 UTC, true]
[""040849753a0954696d650f20c0ffff000000000601063a097a6f6e65492208555443063a064546"", 67436-01-01 00:00:00 UTC, true]
1800-01-01 00:00:00 +0500
");
        }

        /// <summary>
        /// An object met again among the instance variables of its own _dump string is refused, as MRI's arg->userdefs
        /// does, rather than dumped without end (CRuby's TestMarshal#test_recursive_userdef).
        /// </summary>
        public void Marshal_RecursiveUserDef1() {
            TestOutput(@"
t = Time.utc(2000)
t.instance_eval { @v = t }
begin
  Marshal.dump(t)
rescue RuntimeError => e
  p e.message
end
u = Time.utc(2001)
u.instance_eval { @w = [1, 2] }
p Marshal.load(Marshal.dump([u, u])).map { |x| x.instance_variable_get(:@w) }
", @"
""can't dump recursive object using _dump()""
[[1, 2], [1, 2]]
");
        }

        /// <summary>
        /// Bytes that are not of a source's encoding are prism's to report, as MRI's SyntaxError 'invalid multibyte character':
        /// an eval of a US-ASCII String with a byte above 0x7F (it was taken as UTF-8), an EUC-JP one (a DecoderFallbackException),
        /// and a file whose magic comment says us-ascii (a DecoderFallbackException as it was read).
        /// </summary>
        public void Source_InvalidBytesInEncoding1() {
            TestOutput(@"
require 'ruby4'
def try
  p yield
rescue SyntaxError => e
  puts ""#{e.class}: #{e.message.b[/invalid .*/]}""
end
try { eval(""\""Stra\xC3\x9Fe\"""".b.force_encoding(""US-ASCII"")) }
try { eval(""\""\xFF\"""".b.force_encoding(""EUC-JP"")) }
try { eval(""'\xA4\xA2'"".b.force_encoding(""EUC-JP"")).bytes }
try { eval(""__ENCODING__"".b.force_encoding(""US-ASCII"")) }
path = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_source_encoding_#{$$}.rb"")
File.binwrite(path, ""# encoding: us-ascii\np \""Stra\xC3\x9Fe\""\n"")
begin
  try { load path }
ensure
  File.delete(path)
end
", @"
SyntaxError: invalid multibyte character 0xC3
SyntaxError: invalid multibyte character 0xFF
[164, 162]
#<Encoding:US-ASCII>
SyntaxError: invalid multibyte character 0xC3
");
        }

        /// <summary>
        /// A compile warning in code an eval was told to start at a line below 1 names the eval's file and line, as a
        /// backtrace does, not the file name with the line offset encoded in it (CRuby's TestBeginEndBlock#test_endblockwarn_in_eval).
        /// </summary>
        public void Eval_WarningLineBelowOne1() {
            TestOutput(@"
err = Object.new
def err.write(*s) = (($w ||= +'') << s.join; s.join.bytesize)
$stderr = err
eval ""def end2\n  END {}\nend\n"", nil, ""test.rb"", 0
eval ""def end3\n  END {}\nend\n"", nil, ""other.rb"", -3
$stderr = STDERR
print $w
", @"
test.rb:1: warning: END in method; use at_exit
other.rb:-2: warning: END in method; use at_exit
", 0, 2);
        }

        /// <summary>
        /// system(..., exception: true) words a failure as MRI's rb_f_system does: "Command failed with", the status as
        /// pst_message_status reads it, and the command as named - an argv form's program, a shell form's whole string
        /// (CRuby's TestSystem#test_system_exception).
        /// </summary>
        public void Kernel_SystemExceptionMessage1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
[[""exit 3""], [{""A"" => ""1""}, ""exit 5""], [[""sh"", ""x""], ""-c"", ""exit 4""], [""sh"", ""-c"", ""kill -9 $$""]].each do |args|
  system(*args, exception: true)
rescue RuntimeError => e
  p e.message
end
p system(""exit 1"", exception: false)
", @"
""Command failed with exit 3: exit 3""
""Command failed with exit 5: exit 5""
""Command failed with exit 4: sh""
""Command failed with SIGKILL (signal 9): sh""
false
");
        }

        /// <summary>
        /// An at_exit block that runs after another one called exit sees that SystemExit as $!, as MRI's
        /// rb_ec_exec_end_proc leaves it in errinfo; a rescue in a block puts it back (CRuby's
        /// TestBeginEndBlock#test_errinfo_at_exit).
        /// </summary>
        public void AtExit_ErrinfoAfterExit1() {
            var engine = Ruby.CreateEngine();
            var log = (RubyArray)engine.Execute(@"
$log = []
at_exit { $log << ""1:#{$!}"" }
at_exit { $log << ""2:#{$!}""; raise 'x' rescue nil }
at_exit { exit }
$log
");
            try {
                engine.Runtime.Shutdown();
            } catch (SystemExit) {
                // the exit the last block registered called
            }
            Assert(log.Count == 2 && log[0].ToString() == "2:exit" && log[1].ToString() == "1:exit");
        }

        /// <summary>
        /// The reports of exceptions out of at_exit blocks share one set of shown causes, as MRI's
        /// rb_ec_exec_end_proc does: an exception already reported, or $! when they started, is not
        /// reported again as a later one's cause. An exception out of Signal.trap(:EXIT), which runs
        /// first, is reported after the blocks, which run with $! cleared; a return from a block at
        /// the top level is "unexpected return" (CRuby's TestException#test_multiple_error_handle,
        /// test_cause_in_exit_handler and test_cause_at_end).
        /// </summary>
        public void AtExit_ShownCauses1() {
            var engine = Ruby.CreateEngine();
            var log = (RubyArray)engine.Execute(@"
$log = []
$err = +''
o = Object.new
def o.write(*a) = ($err << a.join; 0)
$stderr = o
at_exit { $err.each_line { |l| $log << l.chomp.sub(/\A\S*( '[^']*')?: /, '') } }
Signal.trap(:EXIT) { $log << ""trap:#{$!.inspect}""; raise 'TRAP' }
at_exit { $log << ""1:#{$!.inspect}"" }
at_exit { raise 'E1' }
at_exit { begin; raise 'middle'; rescue => e; raise 'outer', cause: e; end }
at_exit { raise 'E3' }
at_exit { return }
$log
");
            try {
                engine.Runtime.Shutdown();
            } catch (SystemExit) {
                // the exit status the errors set
            }
            var entries = new System.Collections.Generic.List<string>();
            foreach (var entry in log) {
                entries.Add(entry.ToString());
            }
            AssertEquals(String.Join("|", entries),
                "trap:nil|1:#<RuntimeError: E1>|unexpected return|E3 (RuntimeError)|outer (RuntimeError)|middle (RuntimeError)|E1 (RuntimeError)");
        }

        /// <summary>
        /// An error out of Signal.trap(:EXIT) ends the program as an unhandled one does, with status 1, even when an at_exit
        /// block run after it called exit: CRuby 4.0 exits 1 for `Signal.trap(:EXIT) { raise 'trap' }; at_exit { exit 3 }'.
        /// </summary>
        public void AtExit_TrapErrorStatus1() {
            var engine = Ruby.CreateEngine();
            engine.Execute(@"
o = Object.new
def o.write(*a) = 0
$stderr = o
Signal.trap(:EXIT) { raise 'trap' }
at_exit { exit 3 }
");
            int status = -1;
            try {
                engine.Runtime.Shutdown();
            } catch (SystemExit e) {
                status = e.Status;
            }
            AssertEquals(status, 1);
        }

        /// <summary>
        /// Process.setrlimit takes a limit as MRI's rlimit_resource_value does: a Symbol or String names one of the RLIM_
        /// constants without its prefix (INFINITY, SAVED_MAX, SAVED_CUR), anything else is an ArgumentError naming it (CRuby's
        /// TestProcess#test_rlimit_value).
        /// </summary>
        public void Process_SetrlimitValueName1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
def t; yield; rescue ArgumentError, TypeError => e; p [e.class, e.message]; end
t { Process.setrlimit(:CORE, :FOO) }
t { Process.setrlimit(:CORE, ""BAR"") }
t { Process.setrlimit(:CORE, ""INFINITY\0"") }
o = Object.new
def o.to_str = ""NOPE""
t { Process.setrlimit(:CORE, 0, o) }
t { Process.setrlimit(:CORE, 1.5, :x) }
cur, max = Process.getrlimit(:CORE)
p Process.setrlimit(:CORE, cur, max == Process::RLIM_INFINITY ? :INFINITY : max)
p Process.getrlimit(:CORE) == [cur, max]
", @"
[ArgumentError, ""invalid resource value: FOO""]
[ArgumentError, ""invalid resource value: BAR""]
[ArgumentError, ""string contains null byte""]
[ArgumentError, ""invalid resource value: NOPE""]
[ArgumentError, ""invalid resource value: x""]
nil
true
");
        }

        /// <summary>
        /// Process.clock_getres knows the clocks clock_gettime knows and raises Errno::EINVAL naming any other, as MRI's
        /// clock_getres does (CRuby's TestProcess#test_clock_getres).
        /// </summary>
        public void Process_ClockGetresInvalid1() {
            TestOutput(@"
require 'ruby4'
def t; yield; rescue SystemCallError, TypeError => e; p [e.class, e.message]; end
t { Process.clock_getres(:foo) }
t { Process.clock_getres(12345) }
t { Process.clock_getres(10) }
t { Process.clock_getres(nil) }
t { Process.clock_getres(""x"") }
t { Process.clock_getres(:MACH_ABSOLUTE_TIME_BASED_CLOCK_MONOTONIC) }
p Process.clock_getres(:TIMES_BASED_CLOCK_MONOTONIC), Process.clock_getres(:TIME_BASED_CLOCK_REALTIME, :second)
p Process.clock_getres(Process::CLOCK_MONOTONIC).class, Process.clock_getres(1.5).class
", @"
[Errno::EINVAL, ""Invalid argument - clock_getres(:foo)""]
[Errno::EINVAL, ""Invalid argument - clock_getres(12345)""]
[Errno::EINVAL, ""Invalid argument - clock_getres(10)""]
[TypeError, ""no implicit conversion from nil to integer""]
[TypeError, ""no implicit conversion of String into Integer""]
[Errno::EINVAL, ""Invalid argument - clock_getres(:MACH_ABSOLUTE_TIME_BASED_CLOCK_MONOTONIC)""]
0.01
1
Float
Float
");
        }

        /// <summary>
        /// Process.groups= refuses more groups than Process.maxgroups before it looks at one, and Process.initgroups takes the
        /// user name as StringValueCStr does: a String without a NUL (MRI's proc_setgroups and proc_initgroups; CRuby's
        /// TestProcess#test_maxgroups and #test_initgroups).
        /// </summary>
        public void Process_GroupsArgumentChecks1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
def t; yield; rescue ArgumentError, TypeError => e; p [e.class, e.message]; end
t { Process.initgroups(""\0"", 0) }
t { Process.initgroups(:root, 0) }
t { Process.initgroups(nil, 0) }
t { Process.groups = [0] * (Process.maxgroups + 1) }
t { Process.groups = [""no such group""] * (Process.maxgroups + 1) }
", @"
[ArgumentError, ""string contains null byte""]
[TypeError, ""no implicit conversion of Symbol into String""]
[TypeError, ""no implicit conversion of nil into String""]
[ArgumentError, ""too many groups, 65536 max""]
[ArgumentError, ""too many groups, 65536 max""]
");
        }

        /// <summary>
        /// A redirection whose file cannot be opened is the error, naming the file, as MRI opens it in the parent before it
        /// forks: spawn leaves $? alone, and system raises it whatever exception: says and leaves $? nil (CRuby's
        /// TestProcess#test_execopts_open_failure).
        /// </summary>
        public void Process_SpawnRedirectOpenFailure1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
system(""exit 3"")
begin
  Process.spawn(""true"", in: ""no/such/dir/file"")
rescue Errno::ENOENT => e
  p e.message, $?.exitstatus
end
[true, false].each do |exception|
  begin
    system(""true"", out: [""no/such/dir/file"", ""w""], exception: exception)
  rescue Errno::ENOENT => e
    p e.message, $?
  end
end
p system(""no-such-command-anywhere"")
p $?.exitstatus
", @"
""No such file or directory - no/such/dir/file""
3
""No such file or directory - no/such/dir/file""
nil
""No such file or directory - no/such/dir/file""
nil
nil
127
");
        }

        /// <summary>
        /// $0 holds a frozen copy of what is assigned to it - the string itself if it is frozen - as MRI's set_arg0 does with
        /// rb_str_new_frozen (CRuby's TestProcess#test_argv0_frozen).
        /// </summary>
        public void Globals_ProgramNameFrozen1() {
            TestOutput(@"
s = +""name""
$0 = s
p $0.frozen?, s.frozen?, $0.equal?(s), $0
f = ""frozen"".freeze
$0 = f
p $0.equal?(f)
", @"
true
false
false
""name""
true
");
        }

        /// <summary>
        /// Process.clock_getres takes the :hertz unit, the clock's ticks per second as a Float, and clock_gettime does not (MRI's
        /// clock_getres and timetick2dblnum_reciprocal; CRuby's TestProcess#test_clock_getres_TIMES_BASED_CLOCK_MONOTONIC).
        /// </summary>
        public void Process_ClockGetresHertz1() {
            TestOutput(@"
require 'ruby4'
[:GETTIMEOFDAY_BASED_CLOCK_REALTIME, :TIME_BASED_CLOCK_REALTIME, :GETRUSAGE_BASED_CLOCK_PROCESS_CPUTIME_ID,
 :TIMES_BASED_CLOCK_PROCESS_CPUTIME_ID, :CLOCK_BASED_CLOCK_PROCESS_CPUTIME_ID, :TIMES_BASED_CLOCK_MONOTONIC].each do |c|
  p [c, Process.clock_getres(c, :hertz)]
end
p Process.clock_getres(Process::CLOCK_MONOTONIC, :hertz).class
p((Process.clock_gettime(Process::CLOCK_MONOTONIC, :hertz) rescue $!))
", @"
[:GETTIMEOFDAY_BASED_CLOCK_REALTIME, 1000000.0]
[:TIME_BASED_CLOCK_REALTIME, 1.0]
[:GETRUSAGE_BASED_CLOCK_PROCESS_CPUTIME_ID, 1000000.0]
[:TIMES_BASED_CLOCK_PROCESS_CPUTIME_ID, 100.0]
[:CLOCK_BASED_CLOCK_PROCESS_CPUTIME_ID, 1000000.0]
[:TIMES_BASED_CLOCK_MONOTONIC, 100.0]
Float
#<ArgumentError: unexpected unit: hertz>
");
        }

        /// <summary>
        /// A Process::Status marshals as MRI's rb_marshal_define_compat has it: an 'o' record holding the wait status and the pid
        /// (process_status_dump), loaded back into an equal Status; one from Process::Status.allocate has neither and inspects as
        /// uninitialized (CRuby's TestProcess#test_status, #test_status_kill and #test_pst_inspect).
        /// </summary>
        public void Process_StatusMarshal1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
system(""exit 3"")
s = $?
d = Marshal.dump(s)
p d.sub(/pidi.*\z/m, ""pid..."")
t = Marshal.load(d)
p t == s, t.equal?(s), t.exitstatus, t.pid == s.pid, t.class
system(""sh"", ""-c"", ""kill -9 $$"")
k = Marshal.load(Marshal.dump($?))
p [k.signaled?, k.termsig, k.exited?, k == $?]
a = Process::Status.allocate
p a.inspect, a.to_s, a.pid, a.exitstatus
p Marshal.dump(a), Marshal.load(Marshal.dump(a)).inspect
p Marshal.load(Marshal.dump([s, s])).then { |x, y| x.equal?(y) }
", @"
""\x04\bo:\x14Process::Status\a:\vstatusi\x02\x00\x03:\bpid...""
true
false
3
true
Process::Status
[true, 9, false, true]
""#<Process::Status: uninitialized>""
""pid 0 exit 0""
0
0
""\x04\bo:\x14Process::Status\x00""
""#<Process::Status: uninitialized>""
true
");
        }

        /// <summary>
        /// A one-string command whose first word assigns a variable - an "=" ahead of any "/" - goes to the shell, as MRI's
        /// rb_exec_fillarg sends it (CRuby's TestProcess#test_sh_env).
        /// </summary>
        public void Process_SpawnShellAssignment1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
p IO.popen(""foofoo=barbar env"") { |f| f.readlines.grep(/\Afoofoo=/) }
p IO.popen(""  A1=x B2=y env"") { |f| f.readlines.grep(/\A[AB][12]=/).sort }
p system(""ZZ=1 test 1 = 1"")
begin
  system(""./no/such=thing"", exception: true)
rescue Errno::ENOENT => e
  p e.message
end
p `echo a=b`
", @"
[""foofoo=barbar\n""]
[""A1=x\n"", ""B2=y\n""]
true
""No such file or directory - ./no/such=thing""
""a=b\n""
");
        }

        /// <summary>
        /// Process::UID and ::GID answer re_exchangeable? and sid_available? for the platform (setreuid and setresuid are there
        /// on Unix) and look a name up with from_name, as MRI's p_uid_exchangeable, p_uid_have_saved_id and p_uid_from_name do
        /// (CRuby's TestProcess#test_uid_re_exchangeable_p and #test_gid_re_exchangeable_p).
        /// </summary>
        public void Process_UidGidReExchangeable1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
p Process::UID.re_exchangeable?, Process::GID.re_exchangeable?, Process::UID.sid_available?, Process::GID.sid_available?
p Process::UID.from_name(""root""), Process::GID.from_name(""root""), Process::UID.from_name(0)
p((Process::UID.from_name(""nosuchuserx"") rescue $!), (Process::GID.from_name(""nosuchgrpx"") rescue $!), (Process::UID.from_name(:root) rescue $!))
", @"
true
true
true
true
0
0
0
#<ArgumentError: can't find user for nosuchuserx>
#<ArgumentError: can't find group for nosuchgrpx>
#<TypeError: no implicit conversion of Symbol into Integer>
");
        }

        /// <summary>
        /// Module#const_get calls the module's own const_missing for every segment of a path it cannot find, inherited or not,
        /// as MRI's rb_const_get_0 does with rb_funcall (CRuby's TestModule#test_nested_get_const_missing and
        /// #test_const_get_evaled).
        /// </summary>
        public void Module_ConstGetPathConstMissing1() {
            TestOutput(@"
classes = []
klass = Class.new {
  define_singleton_method(:const_missing) { |name| classes << name; klass }
}
p klass.const_get(""Foo::Bar::Baz"") == klass, classes
c1 = Class.new
c2 = Class.new(c1)
c1.instance_eval { def const_missing(x) = x }
p c2.const_get(""Bar""), c2.const_get(""Bar"", false), c2.const_get(:Bar, false)
p c2.const_get(""Bar11"", false)
p((Object.const_get(""Foo::Bar"") rescue $!))
", @"
true
[:Foo, :Bar, :Baz]
:Bar
:Bar
:Bar
:Bar11
#<NameError: uninitialized constant Foo>
");
        }

        /// <summary>
        /// ARGF#seek, #pos, #pos= and #rewind open the first file, or the next one when the current file has been read to its
        /// end, before they act on it, as MRI's next_argv does, and say there is no stream once every file is read (CRuby's
        /// TestArgf#test_seek, #test_set_pos, #test_rewind and #test_tell).
        /// </summary>
        public void Argf_SeekOpensNextFile1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  files = [%w[1 2], %w[3 4], %w[5 6]].each_with_index.map do |lines, i|
    File.join(d, ""f#{i}"").tap { |f| File.binwrite(f, lines.map { |l| ""#{l}\n"" }.join) }
  end
  a = ARGF.class.new(*files)
  a.seek(4)
  p a.gets
  a.seek(0, IO::SEEK_END)
  p a.gets
  a.seek(4)
  p a.gets
  begin
    a.seek(0)
  rescue ArgumentError => e
    p e.message
  end
  b = ARGF.class.new(*files)
  b.pos = 4
  p b.gets, b.tell
  b.rewind
  p b.gets
  c = ARGF.class.new(*files)
  p c.pos
  c.read
  [-> { c.pos }, -> { c.pos = 1 }, -> { c.rewind }].each do |f|
    f.call
  rescue ArgumentError => e
    p e.message
  end
end
", @"
""3\n""
""5\n""
nil
""no stream to seek""
""3\n""
2
""3\n""
0
""no stream to tell""
""no stream to set position""
""no stream to rewind""
");
        }

        /// <summary>
        /// A copy of ARGF (ARGF.dup) has its own ARGV and line number, and its reads leave $. as the
        /// file's own #gets set it; an assignment to $. sets ARGF's line number; ARGF#eof? after
        /// #skip opens the next file; the encodings before any file is opened are the default
        /// external one; the in-place suffix is refused with a NUL in it, and a file that cannot be
        /// moved aside is skipped with a warning (CRuby's TestArgf#test_argf, #test_lineno,
        /// #test_lineno2, #test_eof, #test_encoding, #test_inplace_invalid_backup and
        /// #test_inplace_rename_impossible).
        /// </summary>
        public void Argf_CopyLineNumber1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  files = [%w[1 2], %w[3 4]].each_with_index.map do |lines, i|
    File.join(d, ""f#{i}"").tap { |f| File.binwrite(f, lines.map { |l| ""#{l}\n"" }.join) }
  end
  a = ARGF.class.new(*files)
  p [a.external_encoding.is_a?(Encoding), a.internal_encoding.is_a?(Encoding)]
  b = a.dup
  p [a.gets, a.lineno, b.gets, b.lineno, $.]
  p [a.gets, a.lineno, a.argv.size, b.argv.size]
  b.lineno = 100
  p [b.lineno, $.]
  p a.internal_encoding
  a.skip
  p a.eof?
  $. = 7
  p [ARGF.lineno, a.lineno]
  c = ARGF.class.new(*files)
  begin
    c.inplace_mode = ""a\0""
  rescue ArgumentError => e
    p e.message
  end
  c.inplace_mode = ""/\\:""
  log = +""""
  def log.write(*s) = concat(*s)
  $stderr = log
  p c.gets
  $stderr = STDERR
  p log.scan(/Can't rename (.+?) to (.+?): [^,\n]+, skipping file/).map { |x, y| [File.basename(x), y == x + ""/\\:""] }
end
", @"
[true, true]
[""1\n"", 1, ""1\n"", 1, 1]
[""2\n"", 2, 1, 1]
[100, 2]
nil
false
[7, 2]
""string contains null byte""
nil
[[""f0"", true], [""f1"", true]]
");
        }

        /// <summary>
        /// ARGF#lineno= converts its value as MRI's argf_set_lineno does (NUM2INT) before it is stored, on a copy as on ARGF:
        /// a Float is truncated, #to_int is called, and a String or nil is a TypeError that leaves the line number alone.
        /// </summary>
        public void Argf_LinenoConversion1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  f = File.join(d, ""t"")
  File.write(f, ""a\nb\n"")
  a = ARGF.class.new(f)
  begin
    a.lineno = ""bad""
  rescue TypeError => e
    p e.message
  end
  p a.lineno
  p(a.lineno = 2.7)
  p a.lineno
  a.gets
  p [a.lineno, $.]
  o = Object.new
  def o.to_int = 5
  a.lineno = o
  p a.lineno
  begin
    a.lineno = BasicObject.new
  rescue TypeError => e
    p e.message
  end
  ARGF.lineno = 3.9
  p [ARGF.lineno, $.]
  begin
    ARGF.lineno = nil
  rescue TypeError => e
    p e.message
  end
  p [ARGF.lineno, $.]
end
", @"
""no implicit conversion of String into Integer""
0
2.7
2
[3, 1]
5
""no implicit conversion of BasicObject into Integer""
[3, 3]
""no implicit conversion from nil to integer""
[3, 3]
");
        }

        /// <summary>
        /// Files that cannot be moved aside for in-place editing are skipped one after another without a frame each, as
        /// MRI's next_argv loops: ten thousand of them do not exhaust the stack.
        /// </summary>
        public void Argf_InplaceSkipMany1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  long = File.join(d, ""a"" * 250)
  File.write(long, ""x\n"")
  ok = File.join(d, ""ok"")
  File.write(ok, ""1\n2\n"")
  a = ARGF.class.new(*([long] * 10000), ok)
  a.inplace_mode = "".bak.bak""
  log = []
  def log.write(*s) = (self << s.join; 0)
  $stderr = log
  lines = []
  out = $stdout
  while (l = a.gets)
    lines << l
    $stdout = out
  end
  $stderr = STDERR
  p lines, log.size, log[0][/Can't rename .*?: (.*)/, 1]
  p File.read(ok), File.exist?(ok + "".bak.bak"")
end
", @"
[""1\n"", ""2\n""]
10000
""File name too long, skipping file""
""""
true
");
        }

        /// <summary>
        /// ARGF#read with nothing left in any file answers the buffer it was given, emptied, and nil without one, as MRI's
        /// argf_read returns its str (CRuby's TestArgf#test_read3).
        /// </summary>
        public void Argf_ReadAtEndBuffer1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  f = File.join(d, ""f"")
  File.write(f, ""1\n2\n"")
  a = ARGF.class.new(f)
  nil while a.gets
  p a.read, a.read(0, +""""), a.read(4, +""x""), a.read(nil, +""y""), a.read(4)
end
", @"
nil
""""
""""
""""
nil
");
        }

        /// <summary>
        /// An ARGV entry that is not a String (nor makes one with #to_str) is a TypeError when ARGF comes to open it, as MRI's
        /// next_argv takes it with FilePathValue; nil is not the empty name (CRuby's TestArgf#test_wrong_type).
        /// </summary>
        public void Argf_NonStringArgv1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  f = File.join(d, ""f"")
  File.write(f, ""1\n2\n"")
  [nil, 1, :sym].each do |bad|
    b = ARGF.class.new(bad)
    begin
      b.gets
    rescue TypeError => e
      p e.message
    end
  end
  o = Object.new
  o.define_singleton_method(:to_str) { f }
  p ARGF.class.new(o).gets
end
", @"
""no implicit conversion of nil into String""
""no implicit conversion of Integer into String""
""no implicit conversion of Symbol into String""
""1\n""
");
        }

        /// <summary>
        /// A constant written under a shareable_constant_value magic comment takes its value as MRI's
        /// pm_compile_shareable_constant_value builds it: experimental_everything makes it shareable, experimental_copy a shareable
        /// copy, and literal deep-freezes literals and raises Ractor::IsolationError naming the constant for any other value that is
        /// not shareable (CRuby's TestParse#test_shareable_constant_value_*).
        /// </summary>
        public void Compiler_ShareableConstantValue1() {
            TestOutput(@"
require 'ruby4'
# shareable_constant_value: experimental_everything
A = [[1]]
# shareable_constant_value: none
B = [[2]]
# shareable_constant_value: literal
C = [[""shareable"", ""constant#{nil}""]]
D = A
p [A, B, C].map { |x| Ractor.shareable?(x) }, Ractor.shareable?(A[0]), A[0], C
# shareable_constant_value: experimental_copy
obj = [[""unshareable""]]
E = obj
p Ractor.shareable?(E), Ractor.shareable?(obj), E == obj, E.equal?(obj)
# shareable_constant_value: literal
foo = 1
bar = 2
F = { foo => bar }
G = [foo, bar]
p Ractor.shareable?(F), Ractor.shareable?(G), F, G
H = { 'Object' => Object, 'String' => String }
p Ractor.shareable?(H)
def t
  yield
rescue Ractor::IsolationError => e
  p [e.class, e.message]
end
t { I = [""Not "" + ""shareable""] }
t { J = Class.new; J::K = [""Not "" + ""shareable""] }
t { ::L = [""Not "" + ""shareable""] }
t { ::J::M ||= [""Not "" + ""shareable""] }
t { N ||= [""Not "" + ""shareable""] }
O = true
t { O &&= [""Not "" + ""shareable""] }
P = [].freeze
t { P += [""Not "" + ""shareable""] }
var = [:shareable].freeze
Q ||= var
p Q, Ractor.shareable?(Q)
def self.expr = J
t { expr::R ||= [""Not "" + ""shareable""] }
v2 = [:not_frozen]
t { S = v2 }
t { T = begin [] end }
p U = ""str"", U.frozen?, (V = 1..2).frozen?
", @"
[true, false, true]
true
[1]
[[""shareable"", ""constant""]]
true
false
true
false
true
true
{1 => 2}
[1, 2]
true
[Ractor::IsolationError, ""cannot assign unshareable object to I""]
[Ractor::IsolationError, ""cannot assign unshareable object to J::K""]
[Ractor::IsolationError, ""cannot assign unshareable object to ::L""]
[Ractor::IsolationError, ""cannot assign unshareable object to ::J::M""]
[Ractor::IsolationError, ""cannot assign unshareable object to N""]
[Ractor::IsolationError, ""cannot assign unshareable object to O""]
[Ractor::IsolationError, ""cannot assign unshareable object to P""]
[:shareable]
true
[Ractor::IsolationError, ""cannot assign unshareable object to ...::R""]
[Ractor::IsolationError, ""cannot assign unshareable object to S""]
[Ractor::IsolationError, ""cannot assign unshareable object to T""]
""str""
true
true
");
        }

        /// <summary>
        /// The shareable_constant_value magic comment holds for the section of the file it starts, inside a class body too, a
        /// hash with a keyword splat is made shareable whole, and an object whose #freeze does not freeze it is a Ractor::Error
        /// (CRuby's TestParse#test_shareable_constant_value_nested, _hash_with_keyword_splat and _unfrozen).
        /// </summary>
        public void Compiler_ShareableConstantValue2() {
            TestOutput(@"
require 'ruby4'
# shareable_constant_value: none
class X
  # shareable_constant_value: experimental_everything
  var = [[1]]
  A = var
end
B = []
p Ractor.shareable?(X::A), Ractor.shareable?(B), X::A[0]
# shareable_constant_value: experimental_everything
x = { x: {} }
y = { y: {} }
C = { **x }
D = { x: {}, **y }
p Ractor.shareable?(C), Ractor.shareable?(D), C, D
o = Object.new
def o.freeze; self; end
begin
  E = [o]
rescue Ractor::Error => e
  p e.class, e.message
end
", @"
true
false
[1]
true
true
{x: {}}
{x: {}, y: {}}
Ractor::Error
""#freeze does not freeze object correctly""
");
        }

        /// <summary>
        /// A library's class or module nested in another meets what the program already put under its name as MRI's
        /// rb_define_class_id_under does: a constant that is no class is a TypeError, and so is a class with another superclass
        /// (CRuby's TestRequire#test_define_class_under).
        /// </summary>
        public void Library_NestedDefinitionConflict1() {
            TestOutput(@"
module Zlib; end
Zlib::Error = 1
begin
  require ""zlib""
rescue TypeError => e
  p e
end
module Digest; class Base; end; end
begin
  require ""digest""
rescue TypeError => e
  p e
end
", @"
#<TypeError: Zlib::Error is not a class (Integer)>
#<TypeError: superclass mismatch for class Digest::Base (Object is given but was Digest::Class)>
");
        }

        /// <summary>
        /// Ractor.new warns that the API is experimental only before the first Ractor, as MRI warns while
        /// ruby_single_main_ractor is set, which the first Ractor.new clears for good - not again once the others have ended
        /// (CRuby's TestEnv#test_*_in_ractor, whose harness spends the warning on a first Ractor).
        /// </summary>
        public void Ractor_ExperimentalWarningOnce1() {
            TestOutput(@"
require 'ruby4'
$warnings = []
def Warning.warn(message, category: nil, **) = $warnings << [category, message.sub(/\A.*?warning: /, """")]
Warning[:experimental] = true
Ractor.new { 1 }.join
Ractor.new { 2 }.join
p Ractor.new { 3 }.value
p $warnings
", @"
3
[[:experimental, ""Ractor API is experimental and may change in future versions of Ruby.\n""]]
");
        }

        /// <summary>
        /// IO.binwrite writes with IO's own write, as rb_io_s_binwrite does: not with a subclass's redefined write, nor File's.
        /// </summary>
        public void IO_BinwriteOwnWrite1() {
            string file = System.IO.Path.GetTempFileName();
            // a temporary directory can have an apostrophe or (on Unix) a backslash in its name
            string path = file.Replace("\\", "\\\\").Replace("'", "\\'");
            try {
                TestOutput(@"
require 'ruby4'
class BinaryIO < IO; def self.write(*) = raise('write called'); end
class F2 < File; def self.write(*) = raise('write called'); end
p BinaryIO.binwrite('" + path + @"', 'abc'), F2.binwrite('" + path + @"', 'abc')
class << File; def write(*) = raise('File.write called'); end
p IO.binwrite('" + path + @"', 'abcd'), File.binwrite('" + path + @"', 'xy', 1), File.binread('" + path + @"')
", @"
3
3
4
2
""axyd""
");
            } finally {
                System.IO.File.Delete(file);
            }
        }

        /// <summary>
        /// A second thread's first Ractor, made while the first thread is still in Warning.warn: it is not warned again and
        /// does not wait for the first thread (the handler here joins it, which would never end), and Ractor._activated has
        /// routed require before it starts. CRuby 4.0, whose threads take turns, warns the second thread as well.
        /// </summary>
        public void Ractor_ActivationCompletes1() {
            TestOutput(@"
require 'ruby4'
$log = Queue.new
def Warning.warn(message, category: nil, **)
  $log << :warn_in
  Thread.new { r = Ractor.new { require 'set'; 2 }; $log << :second; $second = r.value }.join
  $log << :warn_out
end
Ractor.singleton_class.prepend(Module.new { def _activated = ($log << :activated; super) })
Warning[:experimental] = true
p Ractor.new { 1 }.value, $second
p Array.new($log.size) { $log.pop }
p Ractor.new { 3 }.value
", @"
1
2
[:warn_in, :activated, :second, :warn_out]
3
");
        }

        /// <summary>
        /// A Warning.warn that makes a Ractor itself, while the first Ractor's warning is being given: the nested call is
        /// warned too and activates before its Ractor starts (a require in it is routed to the main Ractor), as in CRuby
        /// 4.0, and when the handler then raises the mode stays set: the next Ractor is not warned again.
        /// </summary>
        public void Ractor_ActivationReentrant1() {
            TestOutput(@"
require 'ruby4'
$n = 0
$activated = 0
Ractor.singleton_class.prepend(Module.new { def _activated = ($activated += 1; super) })
def Warning.warn(message, category: nil, **)
  $n += 1
  puts ""warn #{$n} activated #{$activated}""
  if $n == 1
    r = Ractor.new { require 'set'; :nested }
    puts ""nested #{r.value.inspect} activated #{$activated}""
    raise 'boom'
  end
end
Warning[:experimental] = true
begin
  Ractor.new { :a }
rescue => e
  puts ""raised #{e.message}""
end
p Ractor.new { :b }.value
p [$n, $activated]
", @"
warn 1 activated 0
warn 2 activated 0
nested :nested activated 1
raised boom
:b
[2, 1]
");
        }

        /// <summary>
        /// Range#min and #max with a block go on to the next #min (#max) after Range's own, as CRuby's range_min and range_max
        /// do with rb_call_super, so with Enumerable's undefined there is none: "super: no superclass method" (CRuby's
        /// TestObject#test_superclass_method).
        /// </summary>
        public void Range_MinMaxBlockSuper1() {
            TestOutput(@"
require 'ruby4'
p (1..3).min { |a, b| b <=> a }, (1..3).max { |a, b| b <=> a }
module Enumerable
  undef min
end
begin
  (1..2).min {}
rescue NoMethodError => e
  p e.message, e.name, e.receiver
end
p (1..3).max { |a, b| b <=> a }
", @"
3
1
""super: no superclass method 'min' for an instance of Range""
:min
1..2
1
");
        }

        /// <summary>
        /// A capture inside a group of a find pattern is the branch's variable, not one of the pattern's probe scope.
        /// </summary>
        public void Pattern_FindGroupedCapture1() {
            TestOutput(@"
require 'ruby4'
case [[7]]; in [*, ([a]), *]; p a; end
case [1, [2, 3]]; in [*, ([b, c]), *]; p b, c; end
", @"
7
2
3
");
        }

        /// <summary>
        /// signm2signo: what #to_str gives names the signal only if it is a String; nil is a bad signal type and anything else a TypeError, before Process.kill sends anything.
        /// </summary>
        public void Signal_ToStrResult1() {
            TestOutput(@"
require 'ruby4'
def t; yield; rescue Exception => e; puts ""#{e.class}: #{e.message}""; end
t { o = Object.new; def o.to_str; 0; end; Process.kill(o, $$) }
t { o = Object.new; def o.to_str; nil; end; Process.kill(o, $$) }
t { o = Object.new; def o.to_str; nil; end; SignalException.new(o) }
t { o = Object.new; def o.to_str; 15; end; SignalException.new(o) }
t { o = Object.new; def o.to_str; 'INT'; end; p SignalException.new(o).signo }
", @"
TypeError: can't convert Object to String (Object#to_str gives Integer)
ArgumentError: bad signal type Object
ArgumentError: bad signal type Object
TypeError: can't convert Object to String (Object#to_str gives Integer)
2
");
        }

        /// <summary>
        /// %G and %g of a year past Int32, and a year whose days do not fit a long is refused rather than wrapped.
        /// </summary>
        public void Time_WideIsoYear1() {
            TestOutput(@"
require 'ruby4'
p Time.utc(5670000000, 12, 31).strftime(""%G %g %V""), Time.utc(2147483648, 1, 1).strftime(""%G %g""), Time.utc(2024, 12, 30).strftime(""%G %g %V"")
begin
  Time.utc(50505469855533200, 1, 1)
rescue ArgumentError, RangeError
  puts 'refused'
end
", @"
""5670000000 00 52""
""2147483648 48""
""2025 25 01""
refused
");
        }

        /// <summary>
        /// rb_obj_inspect asks respond_to? (refusing one of three parameters) before it reads the instance variables.
        /// </summary>
        public void Inspect_RespondToCallback1() {
            TestOutput(@"
require 'ruby4'
def t; yield; rescue Exception => e; puts ""#{e.class}: #{e.message}""; end
t { o = Object.new; def o.respond_to?(a, b, c); true; end; o.inspect }
t { o = Object.new; o.instance_variable_set(:@a, 1); def o.respond_to?(m, p = false); @a = 2; false; end; puts o.inspect.sub(/0x\h+/, '') }
t { o = Object.new; def o.respond_to?(m, p = false); @a = 3; false; end; puts o.inspect.sub(/0x\h+/, '') }
", @"
ArgumentError: respond_to? must accept 1 or 2 arguments (requires 3)
#<Object: @a=2>
#<Object: @a=3>
");
        }

        /// <summary>
        /// A block parameter read inside a block argument, or called through a Proc#call made private, may be kept: the caller's literal is not reused.
        /// </summary>
        public void BlockParameter_ReadInBlockArgument1() {
            TestOutput(@"
require 'ruby4'
def sink(&b); end
def keep(x = nil, &b); sink(&($saved = b)); end
r = []; 2.times { |i| keep { i }; r << $saved }; p r.map(&:call), r[0].equal?(r[1])
def mm(&b); b.call(1); end
class Proc; private :call; def method_missing(n, *a); ($kept ||= []) << self; :mm; end; end
r = []; 2.times { |i| r << mm { |x| i } }
class Proc; public :call; remove_method :method_missing; end
p r, $kept.map(&:call), $kept[0].equal?($kept[1])
", @"
[0, 1]
false
[:mm, :mm]
[0, 1]
false
");
        }

        /// <summary>
        /// The next #min after Range's own is found from Range's method, not from what a module prepended to Range put
        /// before it: a prepended `def min(&b) = super(&b)` came back to Range#min for ever (SystemStackError).
        /// </summary>
        public void Range_MinMaxBlockSuper2() {
            TestOutput(@"
require 'ruby4'
Range.prepend(Module.new { def min(&b) = super(&b); def max(&b) = super(&b) })
p((1..3).min { |a, b| a <=> b }, (1..3).max { |a, b| a <=> b }, (1..3).min, (1..3).max)
Enumerable.send(:undef_method, :min)
begin
  (1..3).min { |a, b| a <=> b }
rescue NoMethodError => e
  p e.message
end
", @"
1
3
1
3
""super: no superclass method 'min' for an instance of Range""
");
        }

        /// <summary>
        /// A pattern in parentheses is the pattern it groups - an alternation, an array or hash pattern, a value - wherever
        /// patterns go (CRuby's TestSyntax#test_syntax_sample parses sample/prism/find_calls.rb, which groups an alternation).
        /// </summary>
        public void Pattern_Parenthesized1() {
            TestOutput(@"
require 'ruby4'
def t(x)
  case x
  in (Integer | Float) then :num
  in ([a, (String | Symbol) => b]) then [:pair, a, b]
  in {k: (1 | 2) => v} then [:k, v]
  in (1..) then :never
  in (nil) then :nil
  else :other
  end
end
p t(1), t(2.5), t([1, ""x""]), t([1, :y]), t([1, 2]), t({k: 2}), t({k: 3}), t(nil)
r = ({a: [1]} in {a: [(Integer | String)]})
p r
", @"
:num
:num
[:pair, 1, ""x""]
[:pair, 1, :y]
:other
[:k, 2]
:other
:nil
true
");
        }

        /// <summary>
        /// public in a refine block finds the method in the refined class or its superclass, as MRI's rb_export_method searches
        /// on from the refinement into the class it refines, and makes the refinement a public forwarder to it, seen only where the
        /// refinement is used (CRuby's TestRefinement#test_public_in_refine and #test_public_in_refine_for_method_in_superclass).
        /// </summary>
        public void Refinement_PublicRefinedMethod1() {
            TestOutput(@"
class CowSuper
  private
  def moo = ""Moo super""
end
class Cow < CowSuper
  private
  def baa = ""Baa""
end
module PublicCows
  refine(Cow) do
    public :moo, :baa
  end
end
module Outside
  def self.call = [(Cow.new.moo rescue $!.class), (Cow.new.baa rescue $!.class)]
end
using PublicCows
p Cow.new.moo, Cow.new.baa, Outside.call
p Cow.private_instance_methods(false)
begin
  Module.new { refine(Cow) { public :nonexistent_xyz } }
rescue NameError => e
  p e.message[/undefined method '\w+'/]
end
", @"
""Moo super""
""Baa""
[NoMethodError, NoMethodError]
[:baa]
""undefined method 'nonexistent_xyz'""
");
        }

        /// <summary>
        /// A "C" record around a struct (or a link to one) relabels it with its class, which must have as many members, as
        /// MRI's r_object does for TYPE_UCLASS: "struct W not compatible (struct size differs)"; a struct of the right size is
        /// the relabelled one (CRuby's TestMarshal#test_user_class_struct_size).
        /// </summary>
        public void Marshal_UserClassStructSize1() {
            TestOutput(@"
W = Struct.new(:a, :b, :c, :d, :e)
N = Struct.new(:a)
M = Struct.new(:x)
wide = Marshal.dump(W.new(1, 2, 3, 4, 5)).byteslice(2..)
narrow = Marshal.dump(N.new(6)).byteslice(2..)
data = ""\x04\b[\b"".b + wide + narrow + ""C;\0@\a"".b
begin; p Marshal.load(data); rescue TypeError => e; p e; end
s = Marshal.dump(N.new(7)).byteslice(2..)
begin; p Marshal.load(""\x04\bC:\x06W"".b + s); rescue TypeError => e; p e; end
x = Marshal.load(""\x04\bC:\x06M"".b + s)
p x, x.class
", @"
#<TypeError: struct W not compatible (struct size differs)>
#<TypeError: struct W not compatible (struct size differs)>
#<struct M x=7>
M
");
        }

        /// <summary>
        /// A dumped Symbol whose bytes are not valid in the encoding its record names is an ArgumentError naming them, as
        /// MRI's r_symreal raises it ("invalid byte sequence in UTF-16LE: "\x4B""), though String#to_sym would make one
        /// (CRuby's TestMarshal#test_invalid_byte_sequence_symbol).
        /// </summary>
        public void Marshal_SymbolInvalidEncoding1() {
            TestOutput(@"
def t(enc, bytes)
  data = Marshal.dump(:K).sub(/:\x06K/n, ""I:"".b + [bytes.bytesize + 5].pack(""C"") + bytes + ""\x06:\x0dencoding\"""".b + [enc.bytesize + 5].pack(""C"") + enc)
  p Marshal.load(data)
rescue => e
  p e
end
t(""UTF-16LE"", ""K"")
t(""UTF-16LE"", ""KL"")
t(""UTF-8"", ""\xC3\xC3"".b)
t(""Shift_JIS"", ""\x81"".b)
p((""K"".dup.force_encoding(""UTF-16LE"").to_sym rescue $!))
", @"
#<ArgumentError: invalid byte sequence in UTF-16LE: ""\x4B"">
:""\u4C4B""
#<ArgumentError: invalid byte sequence in UTF-8: ""\xC3\xC3"">
#<ArgumentError: invalid byte sequence in Shift_JIS: ""\x81"">
:""\x4B""
");
        }

        /// <summary>
        /// The ruby2_keywords flag of a dumped Hash is the instance variable :K, and a :K dumped in an encoding that is not
        /// ASCII compatible (UTF-7) is another symbol in MRI, so it does not flag the hash (CRuby's
        /// TestMarshal#test_marshal_with_ruby2_keywords_hash). An object backed by native data - a Time subclass that aliased
        /// _dump_data to _dump and undefined _dump - is a 'd' record of what its #_dump_data answers, which loads only through a
        /// #_load_data (TestMarshal#test_unloadable_data).
        /// </summary>
        public void Marshal_DumpDataAndForeignFlag1() {
            TestOutput(@"
require 'ruby4'
def r2(key: 1) = key
data = Marshal.dump(Hash.ruby2_keywords_hash(key: 42))
h = Marshal.load(data.sub(/:\x06K(?=T\z)/, ""I\\&\x06:\x0dencoding\""\x0aUTF-7""))
p Hash.ruby2_keywords_hash?(h)
begin; r2(*[h]); rescue ArgumentError => e; p e.message; end
p Hash.ruby2_keywords_hash?(Marshal.load(data))
c = Class.new(Time) { alias_method :_dump_data, :_dump; undef_method :_dump }
D = c
d = Marshal.dump(c.at(0))
p d[0, 5], d.include?(""D"")
begin; Marshal.load(d); rescue TypeError => e; p e.message; end
c.class_eval { def _load_data(x) = (@x = x.bytesize) }
p Marshal.load(d).instance_variable_get(:@x)
t = c.at(0); t.instance_variable_set(:@a, 1)
p Marshal.dump(t)[0, 3], Marshal.load(Marshal.dump(t)).instance_variable_get(:@a)
p((Marshal.dump(Class.new(Time) { undef_method :_dump }.new) rescue $!.class))
e = Class.new(Time) do
  alias_method :_dump_data, :_dump
  undef_method :_dump
  def respond_to_missing?(name, priv) = name == :_load_data || super
  def method_missing(name, *args) = name == :_load_data ? (@y = args[0].bytesize) : super
end
E = e
p Marshal.load(Marshal.dump(e.at(0))).instance_variable_get(:@y)
", @"
false
""wrong number of arguments (given 1, expected 0)""
true
""\x04\bd:\x06""
true
""class D needs to have instance method '_load_data'""
8
""\x04\bI""
1
TypeError
8
");
        }

        /// <summary>
        /// The numbers of an interval are read as Onigmo's fetch_range_quantifier reads them, before it knows they make one: past
        /// 100000 is "too big number for repeat range" (a{100001, too), and an upper bound below the lower "upper is smaller than
        /// lower in repeat range" (CRuby's TestRegexp#test_parse_curly_brace and #test_too_big_number_for_repeat_range).
        /// </summary>
        public void Regexp_RepeatRangeLimits1() {
            TestOutput(@"
[""a{3,2}"", ""a{100000}"", ""a{100001}"", ""a{,100001}"", ""a{99999999999999}"", ""a{1,100000}"", ""a{2,}"", ""a{100001,"", ""a{2,3}"", ""a{3,3}"", ""x{,}"", ""x{}"", ""a{1,2,3}"", ""[a{100001}]"", ""a\\{100001}""].each do |s|
  r = Regexp.new(s)
  puts ""ok #{s} #{r.match?(""aaa"")}""
rescue RegexpError => e
  puts e.message
end
", @"
upper is smaller than lower in repeat range: /a{3,2}/
ok a{100000} false
too big number for repeat range: /a{100001}/
too big number for repeat range: /a{,100001}/
too big number for repeat range: /a{99999999999999}/
ok a{1,100000} true
ok a{2,} true
too big number for repeat range: /a{100001,/
ok a{2,3} true
ok a{3,3} true
ok x{,} false
ok x{} false
ok a{1,2,3} false
ok [a{100001}] true
ok a\{100001} false
", 0, 1);
        }

        /// <summary>
        /// A numbered backreference ahead of its group needs the group somewhere in the pattern, which Onigmo checks once it has
        /// read the whole of it ("invalid backref number/name"), and digits that follow a backreference after a comment or
        /// extended-mode space are not part of its number (CRuby's TestRegexp#test_comment_separates_tokens).
        /// </summary>
        public void Regexp_UndefinedBackreference1() {
            TestOutput(@"
def t(src, opt = nil, subject = ""aa"")
  r = Regexp.new(src, opt)
  puts ""ok #{src.inspect} #{(r =~ subject).inspect}""
rescue RegexpError => e
  puts e.message
end
t(""\\3(?#)43"")
t(""\\3#c\n43"", Regexp::EXTENDED)
t(""\\3"")
t(""(a)\\3"")
t(""\\1(a)"", nil, ""a"")
t(""(a)\\1"")
t(""(a)\\1(?#)2"", nil, ""aa2"")
t(""(a) \\1 2"", Regexp::EXTENDED, ""aa2"")
t(""\\2(a)(b)"", nil, ""ab"")
t(""(a)\\10"")
t(""(?<n>a)\\1"")
t(""(a)(?:\\1)+"", nil, ""aaa"")
", @"
invalid backref number/name: /\3(?#)43/
invalid backref number/name: /\3#c
43/x
invalid backref number/name: /\3/
invalid backref number/name: /(a)\3/
ok ""\\1(a)"" nil
ok ""(a)\\1"" 0
ok ""(a)\\1(?#)2"" 0
ok ""(a) \\1 2"" 0
ok ""\\2(a)(b)"" nil
ok ""(a)\\10"" nil
numbered backref/call is not allowed. (use name): /(?<n>a)\1/
ok ""(a)(?:\\1)+"" 0
");
        }

        /// <summary>
        /// A Time takes a year past the range of an int - MRI keeps any Integer, and the instant here is seconds in a long - and
        /// gives it back from #year, #to_a, #strftime, #deconstruct_keys and a Marshal round trip (CRuby's TestTime#test_utc_or_local,
        /// #test_marshal_distant_past and #test_marshal_distant_future).
        /// </summary>
        public void Time_YearBeyondInt1() {
            TestOutput(@"
require 'ruby4'
[-4427700000, 5670000000].each do |y|
  t = Time.utc(y, 12, 31, 23, 59, 59)
  p t, t.year, t.to_i, t.yday, t.wday, t.strftime(""%Y %C %y %F""), t.to_a[5], t.deconstruct_keys([:year])
  p Marshal.load(Marshal.dump(t)) == t
end
p Time.new(-4427700000, 1, 1, 0, 0, 0, ""+00:00"").year
", @"
-4427700000-12-31 23:59:59 UTC
-4427700000
-139724778505996801
366
0
""-4427700000 -44277000 00 -4427700000-12-31""
-4427700000
{year: -4427700000}
true
5670000000-12-31 23:59:59 UTC
5670000000
178927855704403199
366
0
""5670000000 56700000 00 5670000000-12-31""
5670000000
{year: 5670000000}
true
-4427700000
");
        }

        /// <summary>
        /// Time.new reads the year of a string as MRI's parse_int does, with a sign that counts among its "4 or more digits"
        /// (+000 is year 0, "+00" too short) and a sign alone as no number at all (CRuby's TestTime#test_new_from_string).
        /// </summary>
        public void Time_NewStringSignedYear1() {
            TestOutput(@"
require 'ruby4'
[""+00"", ""-00"", ""+2020-01-02 03:04:05"", ""-2020-01-02 03:04:05 UTC"", ""+12345-01-01 00:00:00"", ""-0001-01-01 00:00:00 UTC"",
 ""+"", ""-"", ""+0000"", ""--2020"", ""+000"", ""+x"", ""-1"", ""-000 UTC"", ""+ 1"", ""x"", ""+-1"", ""-4427700000-01-01 00:00:00 UTC""].each do |s|
  t = Time.new(s)
  p [t.year, t.month]
rescue ArgumentError => e
  p e.message
end
", @"
""year must be 4 or more digits: +00""
""year must be 4 or more digits: -00""
[2020, 1]
[-2020, 1]
[12345, 1]
[-1, 1]
""can't parse: \""+\""""
""can't parse: \""-\""""
[0, 1]
""year must be 4 or more digits: -""
[0, 1]
""year must be 4 or more digits: +""
""year must be 4 or more digits: -1""
[0, 1]
""year must be 4 or more digits: +""
""can't parse: \""x\""""
""year must be 4 or more digits: +""
[-4427700000, 1]
");
        }

        /// <summary>
        /// Time.new checks each two-digit field of a string against the bits its broken-down form has as it reads it, as MRI's
        /// expect_two_digits does: a month past 15, a day or hour past 31, a minute or second past 63 is "mon (mday, hour, min,
        /// sec) out of range" (CRuby's TestTime#test_new_from_string).
        /// </summary>
        public void Time_NewStringFieldRange1() {
            TestOutput(@"
require 'ruby4'
[""2020-12-25 00:00:60 UTC"", ""2020-12-25 00:00:61 UTC"", ""2020-12-25 00:56:64 +0900"", ""2020-12-25 00:00:99"", ""2020-12-25 00:60:00"", ""2020-12-25 00:64:00"", ""2020-12-25 24:00:00 UTC"", ""2020-12-25 25:00:00"", ""2020-12-25 32:00:00"", ""2020-12-32"", ""2020-12-32 00:00:00"", ""2020-13-01"", ""2020-16-01"", ""2020-13-01 00:00:00"", ""2020-00-01 00:00:00""].each do |s|
  t = Time.new(s)
  p t.utc.to_a[0, 6]
rescue ArgumentError => e
  p e.message
end
", @"
[0, 1, 0, 25, 12, 2020]
""sec out of range""
""sec out of range""
""sec out of range""
""min out of range""
""min out of range""
[0, 0, 0, 26, 12, 2020]
""hour out of range""
""hour out of range""
""mday out of range""
""mday out of range""
""no time information""
""mon out of range""
""mon out of range""
""mon out of range""
");
        }

        /// <summary>
        /// A signal name is read as MRI's signm2signo reads it, for SignalException.new and Process.kill alike: a String or what
        /// #to_str makes one, no NUL ("signal name with null byte"), and a leading '-' is "negative signal name" where none is taken
        /// (CRuby's TestSignal#test_signal_exception and #test_signal2).
        /// </summary>
        public void Signal_NameConversion1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
p((SignalException.new(""-SIGEXIT"") rescue $!))
p((SignalException.new(""SIGFOO"") rescue $!))
p((SignalException.new(:""-INT"") rescue $!))
p((SignalException.new(""SIG\0INT"") rescue $!))
o = Object.new
def o.to_str = ""INT""
p SignalException.new(o).signo
p((SignalException.new(Object.new) rescue $!))
w = Object.new
def w.to_str = ""SIGWINCH""
trap(""WINCH"") { puts ""winch"" }
Process.kill(w, $$)
sleep 0.2
p((Process.kill(Object.new, $$) rescue $!))
", @"
#<ArgumentError: negative signal name: -SIGEXIT>
#<ArgumentError: unsupported signal 'SIGFOO'>
#<ArgumentError: negative signal name: -INT>
#<ArgumentError: signal name with null byte>
2
#<ArgumentError: bad signal type Object>
winch
#<ArgumentError: bad signal type Object>
");
        }

        /// <summary>
        /// defined?(m) and defined?(m()) for a method the receiver lacks ask respond_to_missing?(:m, true), private ones counting,
        /// as MRI's vm_defined does for DEFINED_FUNC - and defined?(obj.m) asks it with false (CRuby's
        /// TestDefined#test_method_by_respond_to_missing).
        /// </summary>
        public void Defined_RespondToMissingSelf1() {
            TestOutput(@"
class E
  attr_reader :called
  def initialize = @called = false
  def respond_to_missing?(*args)
    @called = true
    false
  end
  def existing_method; end
  def fe = defined?(existing_method())
  def fn = defined?(non_existing_method())
  def fn2 = defined?(non_existing_method)
end
o = E.new
p o.fe, o.called, o.fn, o.called
o = E.new
p o.fn2, o.called
class F
  def respond_to_missing?(n, priv) = (p [n, priv]; n == :zz)
  def a = defined?(zz())
  def b = defined?(zz)
  def c = defined?(self.zz)
  def d = defined?(yy)
end
p F.new.a, F.new.b, F.new.c, F.new.d
p defined?(puts), defined?(xxyyzz)
", @"
""method""
false
nil
true
nil
true
[:zz, true]
[:zz, true]
[:zz, false]
[:yy, true]
""method""
""method""
""method""
nil
""method""
nil
");
        }

        /// <summary>
        /// Array#dig, Hash#dig and Struct#dig hand the call to an element's own method_missing when it has no #dig (rb_obj_dig's
        /// rb_check_funcall), keywords as a last positional Hash; a NoMethodError from it is the TypeError, unless a
        /// respond_to_missing? of its own said it answers. Expected output is CRuby 4.0's.
        /// </summary>
        public void Dig_MethodMissing1() {
            TestOutput(@"
require 'ruby4'
class Missing
  def method_missing(name, *args) = [name, *args]
end
class Refuses
  def method_missing(name, *args) = name == :dig ? super : 1
end
class Answers
  def method_missing(name, *args) = super
  def respond_to_missing?(name, include_all) = name == :dig
end
m = Missing.new
p [m].dig(0, 1)
p [m].dig(0, a: 1)
p [m].dig(0, 1, 2)
p({k: m}.dig(:k, 1))
p({k: m}.dig(:k, 1, 2, 3))
p Struct.new(:a).new(m).dig(:a, 2)
p [m].dig(0, **{}).class
begin; [Refuses.new].dig(0, 1); rescue => e; p e; end
begin; {k: Refuses.new}.dig(:k, 1); rescue => e; p e; end
begin; [Answers.new].dig(0, 1); rescue => e; p e.class; end
", @"
[:dig, 1]
[:dig, {a: 1}]
[:dig, 1, 2]
[:dig, 1]
[:dig, 1, 2, 3]
[:dig, 2]
Missing
#<TypeError: Refuses does not have #dig method>
#<TypeError: Refuses does not have #dig method>
NoMethodError
");
        }

        /// <summary>
        /// A splat from a ruby2_keywords method or a symbol proc passes its marked Hash on as keywords to a method define_method
        /// made, as to a def (Proc.BuildCall). Expected output is CRuby 4.0's.
        /// </summary>
        public void Ruby2Keywords_SplatToDefineMethod1() {
            TestOutput(@"
require 'ruby4'
o = Object.new
o.define_singleton_method(:kw) { |**kw| kw }
o.define_singleton_method(:pos) { |*a| a }
o.define_singleton_method(:opt) { |a = 0, k: 1| [a, k] }
ruby2_keywords def fwd(o, name, *args) = o.send(name, *args)
ruby2_keywords def via(o, name, *args) = o.__send__(name, *args)
ruby2_keywords def direct(o, *args) = o.kw(*args)
h = {a: 1}
p direct(o, **h)
p direct(o, a: 2)
p fwd(o, :pos, 1, **h)
p Hash.ruby2_keywords_hash?(fwd(o, :pos, **h).last)
p fwd(o, :opt, k: 5)
p via(o, :opt, 3)
p :kw.to_proc.(o, **h)
p :opt.to_proc.(o, 4, k: 6)
l = lambda { |**kw| kw }
ruby2_keywords def lcall(l, *args) = l.(*args)
p lcall(l, b: 2)
", @"
{a: 1}
{a: 2}
[1, {a: 1}]
false
[0, 5]
[3, 1]
{a: 1}
[4, 6]
{b: 2}
");
        }

        /// <summary>
        /// Enumerator::Generator#each calls its block with a yielder and the arguments, keywords included, with or without a
        /// block (generator_each); the yielder of a call without one raises LocalJumpError, reason :noreason, when yielded to.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void Generator_EachWithoutBlock1() {
            TestOutput(@"
require 'ruby4'
g = Enumerator::Generator.new { |y, *a| y << 1; y.yield 2, 3; [:done, a] }
p g.each { |*x| p x }
p g.each(4, 5) { |*x| p x }
begin; g.each; rescue LocalJumpError => e; p [e.message, e.reason]; end
p Enumerator::Generator.new { |_| 7 }.each
f = ->(_) { true }
p Enumerator::Generator.new(&f).each(**{})
begin; Enumerator::Generator.new(&f).each(a: 1); rescue ArgumentError => e; p e.message; end
p Enumerator::Generator.new { |_, **kw| kw }.each(a: 1)
", @"
[1]
[2, 3]
[:done, []]
[1]
[2, 3]
[:done, [4, 5]]
[""no block given"", :noreason]
7
true
""wrong number of arguments (given 2, expected 1)""
{a: 1}
");
        }

        /// <summary>
        /// Proc#ruby2_keywords refuses a frozen proc, and warns about a proc made by Method#to_proc and about one with no Ruby
        /// block behind it (symbol, curried, composed) before it looks at the parameters (proc_ruby2_keywords). Expected output is CRuby 4.0's.
        /// </summary>
        public void Proc_Ruby2KeywordsWarnings1() {
            TestOutput(@"
require 'ruby4'
require 'stringio'
def warns
  $stderr = StringIO.new
  yield
  $stderr.string.sub(/\A.*?warning: /, """")
ensure
  $stderr = STDERR
end
o = Object.new
def o.foo(*args) = args
puts warns { o.method(:foo).to_proc.ruby2_keywords }
puts warns { :foo.to_proc.ruby2_keywords }
puts warns { proc { |*a| a }.curry.ruby2_keywords }
puts warns { (proc { |*a| a } >> proc { |*a| a }).ruby2_keywords }
puts warns { ->(a) { a }.ruby2_keywords }
l = ->(*a) { a }
p l.ruby2_keywords.equal?(l)
begin; ->(*a) { a }.freeze.ruby2_keywords; rescue => e; p e.class; end
begin; :foo.to_proc.freeze.ruby2_keywords; rescue => e; p e.class; end
", @"
Skipping set of ruby2_keywords flag for proc (proc created from method)
Skipping set of ruby2_keywords flag for proc (proc not defined in Ruby)
Skipping set of ruby2_keywords flag for proc (proc not defined in Ruby)
Skipping set of ruby2_keywords flag for proc (proc not defined in Ruby)
Skipping set of ruby2_keywords flag for proc (proc accepts keywords or post arguments or proc does not accept argument splat)
true
FrozenError
FrozenError
", 0, 5);
        }

        /// <summary>
        /// Module#ruby2_keywords takes at least one name (rb_mod_ruby2_keywords). Expected output is CRuby 4.0's.
        /// </summary>
        public void Module_Ruby2KeywordsArity1() {
            TestOutput(@"
require 'ruby4'
begin; Class.new { ruby2_keywords }; rescue ArgumentError => e; p e.message; end
begin; Module.new.send(:ruby2_keywords); rescue ArgumentError => e; p e.message; end
c = Class.new { def m(*a) = a; p ruby2_keywords(:m) }
p Hash.ruby2_keywords_hash?(c.new.m(k: 1).last)
", @"
""wrong number of arguments (given 0, expected 1+)""
""wrong number of arguments (given 0, expected 1+)""
nil
true
");
        }

        /// <summary>
        /// require 'etc' with a constant Etc that is not a module raises the TypeError of CRuby's C extension
        /// (rb_define_module), naming what it is. Expected output is CRuby 4.0's.
        /// </summary>
        public void Etc_NotAModule1() {
            TestOutput(@"
Etc = (class C1; self; end).new
begin
  require 'etc'
rescue TypeError => e
  p e.message
end
p $LOADED_FEATURES.any? { |f| f.end_with?(""/etc.rb"", ""/etc.so"") }
", @"
""Etc is not a module (C1)""
false
");
        }

        /// <summary>
        /// The block Enumerable#sum gives #each answers nil, as MRI's sum_i does, so an #each that keeps it and calls it
        /// later gets nil rather than the sum so far. Expected output is CRuby 4.0's.
        /// </summary>
        public void Enumerable_SumSavedBlock1() {
            TestOutput(@"
require 'ruby4'
class Saved
  include Enumerable
  attr_reader :block
  def each(&block) = @block = block
end
e = Saved.new
yielded = []
p e.sum { |x| yielded << x; x * 2 }
p e.block.call(1), e.block.call(2.5), yielded
e2 = Saved.new
p e2.sum
p e2.block.call(3)
", @"
0
nil
nil
[1, 2.5]
0
nil
");
        }

        /// <summary>
        /// IO#read with a length past an Int32: a RangeError past a C long (NUM2LONG), "string size too big" when the length and
        /// the buffer's terminator pass LONG_MAX (rb_str_modify_expand), and otherwise NoMemoryError. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReadHugeLength1() {
            TestOutput(@"
r, w = IO.pipe
w.write ""foo\nbar""
w.close
r.gets
max = 2**63 - 1
[[max - 1, Encoding::UTF_16LE], [max - 3, Encoding::UTF_32LE], [2**64, nil], [-2**40, nil], [-2**70, nil], [2**62, Encoding::UTF_32LE], [max, nil]].each do |n, enc|
  begin
    enc ? r.read(n, String.new(encoding: enc)) : r.read(n)
  rescue StandardError, NoMemoryError => e
    p e
  end
end
p r.read(3)
", @"
#<ArgumentError: string size too big>
#<ArgumentError: string size too big>
#<RangeError: bignum too big to convert into 'long'>
#<ArgumentError: negative length -1099511627776 given>
#<RangeError: bignum too big to convert into 'long'>
#<NoMemoryError: failed to allocate memory>
#<NoMemoryError: too large allocation size>
""bar""
");
        }

        /// <summary>
        /// A super in a block run with a self of another class names, for a module's method, the class the module was mixed
        /// into (MRI's RCLASS_INCLUDER of its iclass) as the expected class. Expected output is CRuby 4.0's.
        /// </summary>
        public void Super_WrongSelfIncluder1() {
            TestOutput(@"
class Sup; def foo = [:super, self]; end
module Mod
  def foo
    x = Object.new
    x.instance_eval { super() }
  end
end
class Sub < Sup; include Mod; end
begin
  Sub.new.foo
rescue TypeError => e
  p e.message
end
class Sub2 < Sup
  def foo
    Object.new.instance_eval { super() }
  end
end
begin
  Sub2.new.foo
rescue TypeError => e
  p e.message
end
class SubSub < Sub; end
begin
  SubSub.new.foo
rescue TypeError => e
  p e.message
end
class Pre < Sup; prepend Mod; end
begin
  Pre.new.foo
rescue TypeError => e
  p e.message
end
module Outer; include Mod; end
class ViaOuter < Sup; include Outer; end
begin
  ViaOuter.new.foo
rescue TypeError => e
  p e.message
end
", @"
""self has wrong type to call super in this context: Object (expected Sub)""
""self has wrong type to call super in this context: Object (expected Sub2)""
""self has wrong type to call super in this context: Object (expected Sub)""
""self has wrong type to call super in this context: Object (expected Pre)""
""self has wrong type to call super in this context: Object (expected ViaOuter)""
");
        }

        /// <summary>
        /// set_trace_func and Thread#add_trace_func report their own c-return to the hook they installed, as MRI's do, also
        /// when no hook traced library calls before (the rule of the installing call reports none). Expected output is CRuby 4.0's.
        /// </summary>
        public void TraceFunc_InstallerReturn1() {
            TestOutput(@"
events = []
name = ""traced""
eval <<-EOF.gsub(/^.*?: /, """"), nil, name
 1: set_trace_func(Proc.new { |event, file, lineno, mid, binding, klass|
 2:   events << [event, lineno, mid, klass] if file == name
 3: })
 4: x = 1 + 1
 5: set_trace_func(nil)
EOF
events.each { |e| p e }
events = []
eval <<-EOF.gsub(/^.*?: /, """"), nil, name
 1: Thread.current.add_trace_func(Proc.new { |event, file, lineno, mid, binding, klass|
 2:   events << [event, lineno, mid, klass] if file == name
 3: })
 4: x = 2
 5: Thread.current.set_trace_func(nil)
EOF
events.each { |e| p e }
", @"
[""c-return"", 1, :set_trace_func, Kernel]
[""line"", 4, nil, nil]
[""c-call"", 4, :+, Integer]
[""c-return"", 4, :+, Integer]
[""line"", 5, nil, nil]
[""c-call"", 5, :set_trace_func, Kernel]
[""c-return"", 1, :add_trace_func, Thread]
[""line"", 4, nil, nil]
[""line"", 5, nil, nil]
[""c-call"", 5, :current, Thread]
[""c-return"", 5, :current, Thread]
[""c-call"", 5, :set_trace_func, Thread]
");
        }

        /// <summary>
        /// TracePoint#binding is nil for :c_call and :c_return, whose frame is a C function's (MRI's rb_tracearg_binding),
        /// as set_trace_func's hook gets nil for them. Expected output is CRuby 4.0's.
        /// </summary>
        public void TracePoint_CCallNoBinding1() {
            TestOutput(@"
r = []
tp = TracePoint.new(:c_call, :c_return, :call) { |t| r << [t.event, t.method_id, t.binding.class] }
def m = 1
tp.enable { 1.+(2); m }
p r
b = []
set_trace_func(proc { |ev, _, _, id, bnd, _| b << [ev, id, bnd.class] })
x = 1 + 1
set_trace_func(nil)
p x
p b
", @"
[[:c_call, :+, NilClass], [:c_return, :+, NilClass], [:call, :m, Binding]]
2
[[""c-return"", :set_trace_func, NilClass], [""line"", nil, Binding], [""c-call"", :+, NilClass], [""c-return"", :+, NilClass], [""line"", nil, Binding], [""c-call"", :set_trace_func, NilClass]]
");
        }

        /// <summary>
        /// The method_id of a library method's c_call and c_return, and set_trace_func's id, is the name the method was
        /// defined with when it is called by an alias; callee_id is the alias. Expected output is CRuby 4.0's.
        /// </summary>
        public void TracePoint_AliasedCMethodId1() {
            TestOutput(@"
class AliasedCMethod < Hash
  alias original_size size
  def size = original_size
end
events = []
aliased = AliasedCMethod.new
TracePoint.new(:call, :return, :c_call, :c_return) { |tp| events << [tp.event, tp.method_id, tp.callee_id] }.enable { aliased.size }
events.each { |e| p e }
b = []
set_trace_func(proc { |ev, _, _, id, _, _| b << [ev, id] if ev.start_with?(""c-"") })
aliased.original_size
set_trace_func(nil)
p b
", @"
[:call, :size, :size]
[:c_call, :size, :original_size]
[:c_return, :size, :original_size]
[:return, :size, :size]
[[""c-return"", :set_trace_func], [""c-call"", :size], [""c-return"", :size], [""c-call"", :set_trace_func]]
");
        }

        /// <summary>
        /// A symbol proc passes a ruby2_keywords hash given to it as a positional argument on positional, and keywords as
        /// keywords, as MRI's C function does (RubyOps.NormalizePassedOnRestArgument). Expected output is CRuby 4.0's.
        /// </summary>
        public void SymbolProc_Ruby2KeywordsPositional1() {
            TestOutput(@"
require 'ruby4'
class C
  def m(*a, **k) = [a, k]
  def n(a, b = 0) = [a, b]
end
o = C.new
h = Hash.ruby2_keywords_hash({k: 1})
p :m.to_proc.call(o, 1, h)
p :m.to_proc.call(o, *[1, h], **{})
p :m.to_proc.call(o, 1, **{k: 2})
p :m.to_proc.call(o, 1, k: 3)
p :n.to_proc.call(o, 1, h)
p [[o, 1, h]].map { |x, *y| :m.to_proc.call(x, *y) }
p [[1, h]].map(&:size)
", @"
[[1, {k: 1}], {}]
[[1, {k: 1}], {}]
[[1], {k: 2}]
[[1], {k: 3}]
[1, {k: 1}]
[[[1], {k: 1}]]
[2]
");
        }

        /// <summary>
        /// A trap handler runs while the main thread waits in Queue#pop, and may push what it waits for, as MRI's pop is an
        /// interrupt check (TestThread#test_ignore_deadlock). Expected output is CRuby 4.0's.
        /// </summary>
        public void Queue_PopRunsTrap1() {
            // no SIGINT to send to oneself on Windows
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) { return; }
            TestOutput(@"
require 'ruby4'
q = Thread::Queue.new
trap(:INT) { q.push :sig }
Thread.new { sleep 0.3; Process.kill(:INT, Process.pid) }
p q.pop
Thread.new { sleep 0.3; Process.kill(:INT, Process.pid) }
p q.pop(timeout: 10)
p q.pop(timeout: 0.2)
", @"
:sig
:sig
nil
");
        }

        /// <summary>
        /// Set has no #pretty_print until pp is loaded, as in Ruby 4.0 (pp.rb defines Set's); a subclass's
        /// "#<MySet: {1, 2}>" form is Set::SubclassCompatible's (set/subclass_compatible.rb), which pp.rb's Set#pretty_print does
        /// not replace.
        /// </summary>
        public void Set_PrettyPrint1() {
            TestOutput(@"
require 'ruby4'
require 'set'
class MySet < Set; end
p Set[1].respond_to?(:pretty_print), Set.method_defined?(:pretty_print_cycle), MySet.method_defined?(:pretty_print)
pp Set[1, 2], MySet[1, 2], Set[], MySet[]
s = Set[1]; s << s; pp s
m = MySet[1]; m << m; pp m
require ""pp""
p Set.method_defined?(:pretty_print), Set.method_defined?(:pretty_print_cycle)
pp Set[*(1..12).map { |i| ""x"" * i }]
pp MySet[*(1..12).map { |i| ""x"" * i }]
", @"
false
false
true
Set[1, 2]
#<MySet: {1, 2}>
Set[]
#<MySet: {}>
Set[1, Set[...]]
#<MySet: {1, #<MySet: {...}>}>
true
true
Set[""x"",
 ""xx"",
 ""xxx"",
 ""xxxx"",
 ""xxxxx"",
 ""xxxxxx"",
 ""xxxxxxx"",
 ""xxxxxxxx"",
 ""xxxxxxxxx"",
 ""xxxxxxxxxx"",
 ""xxxxxxxxxxx"",
 ""xxxxxxxxxxxx""]
#<MySet:
 {""x"",
  ""xx"",
  ""xxx"",
  ""xxxx"",
  ""xxxxx"",
  ""xxxxxx"",
  ""xxxxxxx"",
  ""xxxxxxxx"",
  ""xxxxxxxxx"",
  ""xxxxxxxxxx"",
  ""xxxxxxxxxxx"",
  ""xxxxxxxxxxxx""}>
");
        }

        /// <summary>
        /// Process.wait gives way to Timeout.timeout, Thread#raise and a trap handler while the child runs, as MRI's waitpid
        /// does (EnvUtil's terminate relies on it). Expected output is CRuby 4.0's.
        /// </summary>
        public void Process_WaitInterruptible1() {
            // no sleep(1), SIGUSR1 or SIGKILL to spawn and send on Windows
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) { return; }
            TestOutput(@"
require 'ruby4'
require 'timeout'
pid = spawn(""sleep"", ""5"")
t = Time.now
begin
  Timeout.timeout(0.5) { Process.wait(pid) }
rescue Timeout::Error
  p [:timeout, Time.now - t < 3]
end
th = Thread.new { Process.wait(pid) rescue $! }
sleep 0.2 until th.status == ""sleep""
th.raise(RuntimeError, ""stop"")
p th.value.message
Process.kill(:KILL, pid)
p Process.wait2(pid)[1].signaled?
trap(:USR1) { puts ""trap"" }
pid = spawn(""sleep"", ""1"")
Thread.new { sleep 0.3; Process.kill(:USR1, Process.pid) }
p Process.wait(pid) == pid
", @"
[:timeout, true]
""stop""
true
trap
true
");
        }

        /// <summary>
        /// A symbol proc passes a ruby2_keywords hash given to it positionally on as that hash, still marked, and positional;
        /// a method that then splats its rest list makes it keywords, as MRI does. Expected output is CRuby 4.0's.
        /// </summary>
        public void SymbolProc_Ruby2KeywordsSameHash1() {
            TestOutput(@"
require 'ruby4'
class C
  def g(*a, **k) = [a, k]
  def m(*a) = [a, g(*a)]
  def n(*a, **k) = [a, k]
end
o = C.new
h = Hash.ruby2_keywords_hash({k: 1})
r = :m.to_proc.call(o, 1, h)
p r, r[0][1].equal?(h)
r = :n.to_proc.call(o, 1, h)
p r, r[0][1].equal?(h), Hash.ruby2_keywords_hash?(r[0][1])
p :n.to_proc.call(o, *[1, h], **{})
p :n.to_proc.call(o, 1, k: 2)
p [[o, 1, h]].map { |x, *y| :n.to_proc.call(x, *y) }
p [o].map(&:n)
", @"
[[1, {k: 1}], [[1], {k: 1}]]
true
[[1, {k: 1}], {}]
true
true
[[1, {k: 1}], {}]
[[1], {k: 2}]
[[[1], {k: 1}]]
[[[], {}]]
");
        }

        /// <summary>
        /// ARGF in place mode warns that standard input cannot be edited in place, and passes over a "-" among the files
        /// ("; skipping") rather than reading it, as MRI's argf_next_argv. Expected output is CRuby 4.0's.
        /// </summary>
        public void ARGF_InplaceStdin1() {
            TestOutput(@"
require 'ruby4'
require 'stringio'
def warnings
  err = $stderr
  $stderr = StringIO.new
  r = yield
  [r, $stderr.string.sub(/\A.*?warning: /, """")]
ensure
  $stderr = err
end
$stdin = StringIO.new(""foo\n"")
a = ARGF.class.new
a.inplace_mode = "".bak""
p warnings { a.gets }
$stdin = StringIO.new(""bar\n"")
b = ARGF.class.new(""-"")
b.inplace_mode = "".bak""
p warnings { b.gets }
", @"
[""foo\n"", ""Can't do inplace edit for stdio\n""]
[nil, ""Can't do inplace edit for stdio; skipping\n""]
");
        }

        /// <summary>
        /// ARGF in place mode keeps $stdout at the last file's output until the next file opens, even once ARGF is closed, and
        /// ends that output at exit (MRI's argf_next_argv and argf_close): reading every file with ARGF.read wrote nothing to the files.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void ARGF_InplaceRead1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |dir|
  original = $stdout
  begin
    a, b = File.join(dir, ""a.txt""), File.join(dir, ""b.txt"")
    File.write(a, ""a1\na2\n"")
    File.write(b, ""b1\n"")
    argf = ARGF.class.new(a, b)
    argf.inplace_mode = """"
    print argf.read.upcase
    print ""more""
    STDOUT.puts $stdout.equal?(STDOUT)
    argf.close
    STDOUT.puts $stdout.equal?(STDOUT)
    $stdout.flush
    STDOUT.puts File.read(a).inspect, File.read(b).inspect
  ensure
    redirected = $stdout
    $stdout = original
    redirected.close unless redirected.equal?(original) || redirected.closed?
  end
end
puts :end
", @"
false
false
""""
""A1\nA2\nB1\nmore""
end
");
        }

        /// <summary>
        /// $-i is ARGF.inplace_mode, as MRI's hooked opt_i_get and opt_i_set make it: setting it turns in-place editing on (nil turns it
        /// off), and both read a copy of a String or of what #to_str makes one, which is kept as a copy; anything else is a TypeError.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void ARGF_InplaceGlobal1() {
            TestOutput(@"
require 'ruby4'
p $-i
$-i = "".bak""
p $-i, ARGF.inplace_mode, $-i.frozen?
ARGF.inplace_mode = """"
p $-i
$-i = nil
p $-i, ARGF.inplace_mode
begin; $-i = 1; rescue => e; p e; end
p $-i
s = +""x""; $-i = s; s << ""y""; p $-i, $-i.equal?(s), ARGF.inplace_mode.equal?($-i)
begin; $-i = :sym; rescue => e; p e; end
o = Object.new; def o.to_str = "".z""; $-i = o; p $-i
p global_variables.include?(:$-i), defined?($-i)
begin; ARGF.inplace_mode = 1; rescue => e; p e; end
ARGF.inplace_mode = "".b""
p ARGF.inplace_mode.equal?(ARGF.inplace_mode), ARGF.inplace_mode.frozen?
x = ARGF.inplace_mode; x << ""zz""; p ARGF.inplace_mode
s = +"".q""; ARGF.inplace_mode = s; s << ""!""; p ARGF.inplace_mode
", @"
nil
"".bak""
"".bak""
false
""""
nil
nil
#<TypeError: no implicit conversion of Integer into String>
nil
""x""
false
false
#<TypeError: no implicit conversion of Symbol into String>
"".z""
true
""global-variable""
#<TypeError: no implicit conversion of Integer into String>
false
false
"".b""
"".q""
");
        }

        /// <summary>
        /// Kernel#inspect of an object of a library class (here Fiddle::Handle, a RubyObject in C#) is MRI's rb_obj_inspect: its instance
        /// variables when it has any, else "#<Class:0x...>", and never its #to_s. Expected output is CRuby 4.0's.
        /// </summary>
        public void Inspect_LibraryObject1() {
            TestOutput(@"
require 'ruby4'
require 'fiddle'
h = Fiddle::Handle.allocate
puts h.inspect.sub(/0x\h+/, ""0xX"")
h.instance_variable_set(:@a, 1)
h.instance_variable_set(:@b, ""x"")
puts h.inspect.sub(/0x\h+/, ""0xX"")
def h.to_s = ""custom""
puts h.inspect.sub(/0x\h+/, ""0xX""), h.to_s
p Fiddle::Handle.instance_method(:inspect).owner
", @"
#<Fiddle::Handle:0xX>
#<Fiddle::Handle:0xX @a=1, @b=""x"">
#<Fiddle::Handle:0xX @a=1, @b=""x"">
custom
Kernel
");
        }

        /// <summary>
        /// ARGF.inplace_mode = false and $-i = false turn in-place editing off, as nil does (MRI's RTEST); "" turns it on.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void ARGF_InplaceFalse1() {
            TestOutput(@"
require 'ruby4'
ARGF.inplace_mode = "".x""
p ARGF.inplace_mode
ARGF.inplace_mode = false
p ARGF.inplace_mode
$-i = "".y""
$-i = false
p $-i, ARGF.inplace_mode
ARGF.inplace_mode = """"
p ARGF.inplace_mode
", @"
"".x""
nil
nil
nil
""""
");
        }

        /// <summary>
        /// $-i in a runtime without argf.rb (as here, without the prelude) holds the extension itself: reading it answers a
        /// copy, which changing does not change $-i, and false turns it off. Expected output is CRuby 4.0's (with ARGF).
        /// </summary>
        public void Global_InplaceCopy1() {
            TestOutput(@"
$-i = "".bak""
v = $-i
v.replace("".old"")
p $-i, v.equal?($-i)
$-i = false
p $-i
", @"
"".bak""
false
nil
");
        }

        /// <summary>
        /// A count is an implicit conversion to Integer, which a private #to_int makes too (MRI's NUM2LONG, rb_check_funcall):
        /// Range#min(n), #max(n), #first(n) and #last(n), Array#min(n), #sample(n), #cycle(n) and String.new(capacity:). An object with no
        /// #to_int at all is still a TypeError. Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_Counts1() {
            TestOutput(@"
require 'ruby4'
o = Object.new; class << o; private def to_int = 2; end
r = (1..5)
p r.min(o), r.max(o), r.first(o), r.last(o)
p [3, 1, 2].min(o), [3, 1, 2].sample(o).size, [3, 1].cycle(o).to_a, [3, 1].cycle(o) { }, String.new(capacity: o)
p((r.min(Object.new) rescue $!.message), o.respond_to?(:to_int))
", @"
[1, 2]
[5, 4]
[1, 2]
[4, 5]
[1, 2]
2
[3, 1, 3, 1]
nil
""""
""no implicit conversion of Object into Integer""
false
");
        }

        /// <summary>
        /// Kernel#warn's uplevel:, Kernel#rand, Random.new's seed and Random#rand take a private #to_int, as the
        /// implicit conversions behind them (rb_check_funcall) do. Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_KernelRandom1() {
            TestOutput(@"
require 'ruby4'
o = Object.new; class << o; private def to_int = 2; end
def Warning.warn(m, **) = print(m.sub(/\A.*?: /, """"))
warn(""w"", uplevel: o)
srand(1)
p rand(o).class, Random.rand(o).class, Random.new(1).rand(o).class
p Random.new(o).seed, Random.new(o).rand(100) == Random.new(2).rand(100)
", @"
w
Integer
Integer
Integer
2
true
");
        }

        /// <summary>
        /// String#byteindex and #byterindex offsets, Integer#[] and Struct#values_at take a private #to_int, as
        /// NUM2LONG and rb_to_int do. Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_Indices1() {
            TestOutput(@"
require 'ruby4'
o = Object.new; class << o; private def to_int = 2; end
p ""abcabc"".byteindex(""a"", o), ""abcabc"".byterindex(""a"", o), 6[o]
S = Struct.new(:a, :b, :c)
p S.new(1, 2, 3).values_at(o)
", @"
3
0
1
[3]
");
        }

        /// <summary>
        /// Array#sample and #shuffle convert what random: answers implicitly (rb_to_int in rb_random_ulong_limited):
        /// a private #to_int is called, and anything else is a TypeError, not a NoMethodError. Expected output is CRuby 4.0's.
        /// </summary>
        public void SampleRandomResult1() {
            TestOutput(@"
require 'ruby4'
o = Object.new; class << o; private def to_int = 2; end
z = Object.new; class << z; private def to_int = 0; end
class R; def initialize(v) = @v = v; def rand(*) = @v; end
p [1, 2, 3].sample(random: R.new(o)), [1, 2, 3].shuffle(random: R.new(z))
[Object.new, nil, ""1""].each do |v|
  p(([1, 2, 3].sample(random: R.new(v)) rescue $!), ([1, 2, 3].shuffle(random: R.new(v)) rescue $!))
end
", @"
3
[2, 3, 1]
#<TypeError: no implicit conversion of Object into Integer>
#<TypeError: no implicit conversion of Object into Integer>
#<TypeError: no implicit conversion of nil into Integer>
#<TypeError: no implicit conversion of nil into Integer>
#<TypeError: no implicit conversion of String into Integer>
#<TypeError: no implicit conversion of String into Integer>
");
        }

        /// <summary>
        /// Enumerator.new's size and Enumerator::Lazy's #take, #drop and #first counts take a private #to_int, as
        /// NUM2LONG does. Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_Enumerator1() {
            TestOutput(@"
require 'ruby4'
o = Object.new; class << o; private def to_int = 2; end
p Enumerator.new(o) { }.size
l = (1..5).lazy
p l.take(o).to_a, l.drop(o).to_a, l.first(o)
", @"
2
[1, 2]
[3, 4, 5]
[1, 2]
");
        }

        /// <summary>
        /// Process's pids, priorities, rlimit resources and values and spawn's pgroup: take a private #to_int, as
        /// NUM2PIDT, NUM2INT and rb_to_int do. Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_Process1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
z = Object.new; class << z; private def to_int = 0; end
r = Object.new; class << r; private def to_int = Process::RLIMIT_CORE; end
p Process.getpgid(z) == Process.getpgrp, Process.getsid(z).class, Process.getpriority(Process::PRIO_PROCESS, z).class
p Process.kill(0, z), (Process.waitpid(z) rescue $!.class)
p Process.getrlimit(r) == Process.getrlimit(:CORE)
soft, hard = Process.getrlimit(:CORE)
s = Object.new; s.define_singleton_method(:to_int) { soft }; s.singleton_class.send(:private, :to_int)
p Process.setrlimit(r, s, hard), Process.getrlimit(:CORE)[0] == soft
pid = spawn(""true"", pgroup: z)
Process.wait(pid)
p $?.success?
", @"
true
Integer
Integer
1
Errno::ECHILD
true
nil
true
true
");
        }

        /// <summary>
        /// IO#advise, #pread and #pwrite offsets and IO::Buffer#set_value's value take a private #to_int, as
        /// NUM2OFFT and rb_to_int do. Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_IO1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
o = Object.new; class << o; private def to_int = 2; end
path = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_private_to_int_#{$$}"")
File.write(path, ""abcdef"")
File.open(path, ""r+"") { |f| p f.advise(:normal, o, o), f.pread(o, o), f.pwrite(""XY"", o) }
p File.read(path)
File.delete(path)
Warning[:experimental] = false
b = IO::Buffer.new(4)
b.set_value(:U8, 0, o)
p b.get_value(:U8, 0)
", @"
nil
""cd""
2
""abXYef""
2
");
        }

        /// <summary>
        /// SystemCallError.new takes a lone argument for the errno only when it is a Fixnum, and reads the errno with NUM2LONG
        /// (a private #to_int, RangeErrors for what does not fit) and the message's number with NUM2INT, as MRI's syserr_initialize
        /// does; a plain SystemCallError's #errno is the object given. Expected output is CRuby 4.0's.
        /// </summary>
        public void SystemCallErrorArgs1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
o = Object.new; class << o; private def to_int = 2; end
def t
  e = yield
  p [e.class, e.message]
rescue => e
  p e
end
t { SystemCallError.new(""m"", o) }
t { SystemCallError.new(""m"", 2.5) }
t { SystemCallError.new(""m"", 99999.5) }
p SystemCallError.new(""m"", 99999.5).errno
t { SystemCallError.new(o) }
t { SystemCallError.new(2.5) }
t { SystemCallError.new(2**62) }
t { SystemCallError.new(""m"", 2**70) }
t { SystemCallError.new(""m"", 2**40) }
t { SystemCallError.new(""m"", -2**40) }
t { SystemCallError.new(""m"", 1e30) }
t { SystemCallError.new(""m"", -Float::INFINITY) }
t { SystemCallError.new(""m"", Float::NAN) }
", @"
[Errno::ENOENT, ""No such file or directory - m""]
[Errno::ENOENT, ""No such file or directory - m""]
[SystemCallError, ""Unknown error 99999 - m""]
99999.5
#<TypeError: no implicit conversion of Object into String>
#<TypeError: no implicit conversion of Float into String>
#<TypeError: no implicit conversion of Integer into String>
#<RangeError: bignum too big to convert into 'long'>
#<RangeError: integer 1099511627776 too big to convert to 'int'>
#<RangeError: integer -1099511627776 too small to convert to 'int'>
#<RangeError: float 1e+30 out of range of integer>
#<RangeError: float -Inf out of range of integer>
#<RangeError: float NaN out of range of integer>
");
        }

        /// <summary>
        /// Process's pids, priorities and rlimit resources are NUM2PIDT and NUM2INT, whose nil is "no implicit conversion from
        /// nil to integer" (rb_num2long); getsid(nil) and waitpid's nil flags are the defaults, and true is named by itself, as
        /// rb_to_int names it. Expected output is CRuby 4.0's.
        /// </summary>
        public void ProcessNilIds1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
def t(l) = (p [l, yield] rescue p [l, $!])
t(:detach) { Process.detach(nil) }
t(:waitpid_flags) { Process.waitpid(2**30, nil) }
t(:waitpid) { Process.waitpid(nil) }
t(:wait) { Process.wait(nil) }
t(:getrlimit) { Process.getrlimit(nil) }
t(:getrlimit_t) { Process.getrlimit(true) }
t(:setrlimit_v) { Process.setrlimit(:CORE, nil) }
t(:setrlimit_t) { Process.setrlimit(:CORE, true) }
t(:kill) { Process.kill(0, nil) }
t(:kill_t) { Process.kill(0, true) }
t(:kill_o) { Process.kill(0, Object.new) }
t(:setpgid) { Process.setpgid(nil, 0) }
t(:getpgid) { Process.getpgid(nil) }
t(:getsid) { Process.getsid(nil).class }
t(:getpri) { Process.getpriority(Process::PRIO_PROCESS, nil) }
t(:getpri_t) { Process.getpriority(true, 0) }
t(:setpri) { Process.setpriority(Process::PRIO_PROCESS, 0, nil) }
t(:uid) { Process.uid = true }
t(:uid_nil) { Process.uid = nil }
", @"
[:detach, #<TypeError: no implicit conversion from nil to integer>]
[:waitpid_flags, #<Errno::ECHILD: No child processes>]
[:waitpid, #<TypeError: no implicit conversion from nil to integer>]
[:wait, #<TypeError: no implicit conversion from nil to integer>]
[:getrlimit, #<TypeError: no implicit conversion from nil to integer>]
[:getrlimit_t, #<TypeError: no implicit conversion of true into Integer>]
[:setrlimit_v, #<TypeError: no implicit conversion of nil into Integer>]
[:setrlimit_t, #<TypeError: no implicit conversion of true into Integer>]
[:kill, #<TypeError: no implicit conversion from nil to integer>]
[:kill_t, #<TypeError: no implicit conversion of true into Integer>]
[:kill_o, #<TypeError: no implicit conversion of Object into Integer>]
[:setpgid, #<TypeError: no implicit conversion from nil to integer>]
[:getpgid, #<TypeError: no implicit conversion from nil to integer>]
[:getsid, Integer]
[:getpri, #<TypeError: no implicit conversion from nil to integer>]
[:getpri_t, #<TypeError: no implicit conversion of true into Integer>]
[:setpri, #<TypeError: no implicit conversion from nil to integer>]
[:uid, #<TypeError: no implicit conversion of true into Integer>]
[:uid_nil, #<TypeError: no implicit conversion of nil into Integer>]
");
        }

        /// <summary>
        /// A private #to_int is called by the implicit conversions, and what it answers must be an Integer, as rb_to_int checks:
        /// anything else is "can't convert X to Integer (X#to_int gives Y)", and a #to_int that answers its receiver is no loop.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_Results1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
def conv(v) = (o = Object.new; o.define_singleton_method(:to_int) { v }; o.singleton_class.send(:private, :to_int); o)
def t(l)
  r = yield
  puts ""#{l}: #{r.inspect}""
rescue => e
  puts ""#{l}: #{e.class}: #{e.message}""
end
path = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_private_to_int_results_#{$$}"")
File.write(path, ""abc"")
f = File.open(path)
Warning[:experimental] = false
[1.5, nil].each do |b|
  t(""advise"") { f.advise(:normal, conv(b)) }
  t(""pread"") { f.pread(conv(b), 0) }
  t(""rand"") { rand(conv(b)) }
  t(""warn"") { warn(""w"", uplevel: conv(b)) }
  t(""Enumerator.new"") { Enumerator.new(conv(b)) { }.size }
  t(""spawn"") { Process.wait(spawn(""true"", pgroup: conv(b))) }
  t(""ldexp"") { Math.ldexp(0.0, conv(b)) }
  t(""lazy"") { (1..3).lazy.take(conv(b)).force }
  t(""SystemCallError"") { SystemCallError.new(""x"", conv(b)) }
  t(""IO::Buffer"") { IO::Buffer.new(4).set_value(:U8, 0, conv(b)) }
  t(""Random.new"") { Random.new(conv(b)).seed }
  t(""values_at"") { Struct.new(:a).new(1).values_at(conv(b)) }
end
s = Object.new; s.define_singleton_method(:to_int) { s }; s.singleton_class.send(:private, :to_int)
t(""SystemCallError self"") { SystemCallError.new(""x"", s) }
f.close
File.delete(path)
", @"
advise: TypeError: can't convert Object to Integer (Object#to_int gives Float)
pread: TypeError: can't convert Object to Integer (Object#to_int gives Float)
rand: TypeError: can't convert Object to Integer (Object#to_int gives Float)
warn: TypeError: can't convert Object to Integer (Object#to_int gives Float)
Enumerator.new: TypeError: can't convert Object to Integer (Object#to_int gives Float)
spawn: TypeError: can't convert Object to Integer (Object#to_int gives Float)
ldexp: TypeError: can't convert Object to Integer (Object#to_int gives Float)
lazy: TypeError: can't convert Object to Integer (Object#to_int gives Float)
SystemCallError: TypeError: can't convert Object to Integer (Object#to_int gives Float)
IO::Buffer: TypeError: can't convert Object to Integer (Object#to_int gives Float)
Random.new: TypeError: can't convert Object to Integer (Object#to_int gives Float)
values_at: TypeError: can't convert Object to Integer (Object#to_int gives Float)
advise: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
pread: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
rand: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
warn: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
Enumerator.new: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
spawn: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
ldexp: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
lazy: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
SystemCallError: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
IO::Buffer: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
Random.new: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
values_at: TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
SystemCallError self: TypeError: can't convert Object to Integer (Object#to_int gives Object)
");
        }

        /// <summary>
        /// A private #to_int converts a frozen String as it does an unfrozen one: __ir_responds_to__ looks for the method in the class
        /// of an object that can have no singleton class too. Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_FrozenString1() {
            TestOutput(@"
require 'ruby4'
class String; private def to_int = 2; end
p [1, 2, 3].first(""ab"".freeze), [1, 2, 3].first(+""ab""), [1, 2, 3].sample(""ab"".freeze).size, [1, 2, 3].sample(+""ab"").size
p ""ab"".respond_to?(:to_int), ""ab"".freeze.respond_to?(:to_int)
", @"
[1, 2]
[1, 2]
2
2
false
false
");
        }

        /// <summary>
        /// An implicit conversion asks a #respond_to? other than Kernel's, and its false wins over a private #to_int, for a frozen
        /// String as for an unfrozen one; with Kernel's, the method in any visibility or respond_to_missing? decides (MRI's
        /// rb_check_funcall). Expected output is CRuby 4.0's.
        /// </summary>
        public void PrivateToInt_UserRespondTo1() {
            TestOutput(@"
require 'ruby4'
class String; private def to_int = 1; end
class String; def respond_to?(m, p = false) = m == :to_int ? false : super; end
p Integer.try_convert(""ab"".freeze), Integer.try_convert(""cd"")
p(([1, 2, 3].first(""ab"".freeze) rescue $!), ([1, 2, 3].first(+""ab"") rescue $!))
o = Object.new; def o.respond_to?(m, p = false) = false; o.singleton_class.class_eval { private def to_int = 2 }
p(([1, 2, 3].first(o) rescue $!))
q = Object.new; def q.respond_to_missing?(m, p) = m == :to_int; def q.method_missing(m, *a) = m == :to_int ? 2 : super
p(([1, 2, 3].first(q) rescue $!), (Integer.try_convert(q) rescue $!))
r = Object.new; r.singleton_class.class_eval { private def to_int = 2 }
p [1, 2, 3].first(r), Integer.try_convert(r)
class PS < String; private def respond_to?(m, p = false) = m == :to_int ? false : super; end
u = Object.new; u.singleton_class.class_eval { private def respond_to?(m, p = false) = false; private def to_int = 2 }
p Integer.try_convert(PS.new(""x"").freeze), Integer.try_convert(u), ([1, 2, 3].first(u) rescue $!)
o1 = Object.new; o1.singleton_class.class_eval { private def respond_to?(m) = m == :to_int ? false : super; private def to_int = 0 }
o2 = Object.new; o2.singleton_class.class_eval { private def respond_to?(m, priv = false) = priv ? super : false; private def to_int = 3 }
p Integer.try_convert(o1), Integer.try_convert(o2)
", @"
nil
nil
#<TypeError: no implicit conversion of String into Integer>
#<TypeError: no implicit conversion of String into Integer>
#<TypeError: no implicit conversion of Object into Integer>
[1, 2]
2
[1, 2]
2
nil
nil
#<TypeError: no implicit conversion of Object into Integer>
nil
3
");
        }

        /// <summary>
        /// Struct#values_at works for a struct whose members are named like the helpers it calls (__ir_int_result__, to_a, raise,
        /// __struct_values__):
        /// it calls them through names a member cannot take. Expected output is CRuby 4.0's.
        /// </summary>
        public void Struct_ValuesAtMemberNames1() {
            TestOutput(@"
require 'ruby4'
S = Struct.new(:__ir_int_result__, :__ir_responds_to__, :to_a, :raise)
s = S.new(1, 2, 3, 4)
o = Object.new; def o.to_int = 1
p s.values_at(0), s.values_at(o), s.values_at(-1), s.values_at(1..2)
p((s.values_at(9) rescue $!), (s.values_at(""x"") rescue $!), (s.values_at(-9) rescue $!))
V = Struct.new(:__struct_values__, :b)
p V.new(nil, 2).values_at(0, 1), V.new(5, 6).values_at(-1..)
W = Struct.new(:a)
w = W.new(1); j = Object.new; j.define_singleton_method(:to_int) { w.a = 9; 0 }
k = Object.new; class << k; private def to_int = 0; end
bo = BasicObject.new; class << bo; private def to_int = 0; end
n = Object.new; def n.to_int = nil
p w.values_at(j), W.new(7).values_at(bo), W.new(7).values_at(k..k), (W.new(7).values_at(n..) rescue $!)
", @"
[1]
[2]
[4]
[2, 3]
#<IndexError: offset 9 too large for struct(size:4)>
#<TypeError: no implicit conversion of String into Integer>
#<IndexError: offset -9 too small for struct(size:4)>
[nil, 2]
[6]
[9]
[7]
[7]
#<TypeError: can't convert Object to Integer (Object#to_int gives NilClass)>
");
        }

        /// <summary>
        /// Characters of a code page that CRuby's converter leaves undefined, which .NET's tables give a character (a C1
        /// control, the private use area), are undefined conversions read or written, by String#encode and Encoding::Converter alike,
        /// and still valid characters (UndefinedConversions). Expected output is CRuby 4.0's, the names compared without their case.
        /// </summary>
        public void Encode_UndefinedInCodePage1() {
            TestOutput(@"
def t
  p yield
rescue Encoding::UndefinedConversionError => e
  p [e.class, e.error_char.bytes.map { |b| b.to_s(16) }, e.source_encoding_name.upcase, e.destination_encoding_name.upcase]
end
[[""IBM720"", ""\x80""], [""macTurkish"", ""\xF5""], [""Shift_JIS"", ""\xF0\x40""], [""GB2312"", ""\xA2\xB0""], [""GBK"", ""\xA2\xA0""], [""EUC-JP"", ""\xA2\xAF""]].each do |name, raw|
  s = raw.b.force_encoding(name)
  t { s.valid_encoding? }
  t { s.encode(""UTF-8"") }
  t { s.encode(""UTF-8"", undef: :replace, replace: ""?"") }
  t { Encoding::Converter.new(name, ""UTF-8"").convert(""A"" + s) }
end
t { ""\u0080"".encode(""IBM720"") }
t { """".encode(""macTurkish"", undef: :replace, replace: ""?"") }
t { ""ا"".encode(""IBM720"").bytes.map { |b| b.to_s(16) } }
t { """".encode(""Shift_JIS"") }
t { """".encode(""Windows-31J"").bytes.map { |b| b.to_s(16) } }
", @"
true
[Encoding::UndefinedConversionError, [""80""], ""IBM720"", ""UTF-8""]
""?""
[Encoding::UndefinedConversionError, [""80""], ""IBM720"", ""UTF-8""]
true
[Encoding::UndefinedConversionError, [""f5""], ""MACTURKISH"", ""UTF-8""]
""?""
[Encoding::UndefinedConversionError, [""f5""], ""MACTURKISH"", ""UTF-8""]
true
[Encoding::UndefinedConversionError, [""f0"", ""40""], ""SHIFT_JIS"", ""UTF-8""]
""?""
[Encoding::UndefinedConversionError, [""f0"", ""40""], ""SHIFT_JIS"", ""UTF-8""]
true
[Encoding::UndefinedConversionError, [""a2"", ""b0""], ""GB2312"", ""UTF-8""]
""?""
[Encoding::UndefinedConversionError, [""a2"", ""b0""], ""GB2312"", ""UTF-8""]
true
[Encoding::UndefinedConversionError, [""a2"", ""a0""], ""GBK"", ""UTF-8""]
""?""
[Encoding::UndefinedConversionError, [""a2"", ""a0""], ""GBK"", ""UTF-8""]
true
[Encoding::UndefinedConversionError, [""a2"", ""af""], ""EUC-JP"", ""UTF-8""]
""?""
[Encoding::UndefinedConversionError, [""a2"", ""af""], ""EUC-JP"", ""UTF-8""]
[Encoding::UndefinedConversionError, [""c2"", ""80""], ""UTF-8"", ""IBM720""]
""?""
[""9f""]
[Encoding::UndefinedConversionError, [""ee"", ""80"", ""80""], ""UTF-8"", ""SHIFT_JIS""]
[""f0"", ""40""]
");
        }

        /// <summary>
        /// IO#readline and #gets with a separator and a limit and then a limit alone: the strict to_str conversion asked of
        /// the method's storage first no longer answers the lenient one asked second (ConversionStorage.GetSite), which was a TypeError
        /// for the Integer for the rest of the process (TestIO#test_readline_limit_* in some orders). Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReadlineStorageConversions1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
path = File.join(Dir.tmpdir, ""ir-storage-#{Process.pid}.txt"")
File.write(path, ""#"" * 10 + ""\n"" + ""#"" * 10)
begin
  p(File.open(path) { |g| [g.readline(""\n"", 3), g.readline(4)] })
  p(File.open(path) { |g| [g.gets(""\n"", 3), g.gets(4)] })
  p(File.open(path) { |g| [g.readline(4), g.readline(""\n"", 3)] })
ensure
  File.delete(path)
end
", @"
[""###"", ""####""]
[""###"", ""####""]
[""####"", ""###""]
");
        }

        /// <summary>
        /// rb_obj_dig asks an element without #dig as rb_check_funcall does: a respond_to? of its own with (name, true), else the
        /// method in any visibility (a private #dig is called), else respond_to_missing?(name, true) once (check_funcall_missing).
        /// Array#dig, Hash#dig and Struct#dig alike. Expected output is CRuby 4.0's.
        /// </summary>
        public void Dig_RespondToMissingAsked1() {
            TestOutput(@"
require 'ruby4'
class P
  def method_missing(n, *a) = [:mm, n, a]
  def respond_to_missing?(n, all) = (puts ""rtm(#{n.inspect}, #{all})""; all)
end
p [P.new].dig(0, :k)
p({a: P.new}.dig(:a, :k))
S = Struct.new(:x)
p S.new(P.new).dig(:x, :k)
class Q
  def method_missing(n, *a) = [:mm, n]
  def respond_to_missing?(n, all) = (puts ""rtm(#{n.inspect}, #{all})""; false)
end
p(([Q.new].dig(0, :k) rescue $!))
class R
  def respond_to?(n, all = false) = (puts ""rt(#{n.inspect}, #{all})""; false)
  def dig(*a) = :dig
end
p(([R.new].dig(0, :k) rescue $!))
class T
  private def dig(*a) = [:private_dig, a]
end
p [T.new].dig(0, :k), {a: T.new}.dig(:a, 1, 2)
p(([Object.new].dig(0, :k) rescue $!))
", @"
rtm(:dig, true)
[:mm, :dig, [:k]]
rtm(:dig, true)
[:mm, :dig, [:k]]
rtm(:dig, true)
[:mm, :dig, [:k]]
rtm(:dig, true)
#<TypeError: Q does not have #dig method>
rt(:dig, true)
#<TypeError: R does not have #dig method>
[:private_dig, [:k]]
[:private_dig, [1, 2]]
#<TypeError: Object does not have #dig method>
");
        }

        /// <summary>
        /// Warning[:performance]: MRI warns when one of the core methods its instructions inline loses its original entry - by
        /// undef, remove_method, define_method, def or a new visibility - once, before 'method redefined' (rb_vm_check_redefinition_opt_method):
        /// the definition after an undef replaces nothing original and says nothing. Expected output is CRuby 4.0's.
        /// </summary>
        public void Kernel_OptimizedMethodRedefinition1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(""#{category}: #{message.sub(/\A.*?warning: /, """")}"")
Warning[:performance] = true
class Integer
  undef +
  def +(x) = 1
end
class Float
  remove_method :-
end
class String
  define_method(:size) { 1 }
end
class NilClass
  private :nil?
end
class Array
  def max = 1
end
", @"
performance: Redefining 'Integer#+' disables interpreter and JIT optimizations
performance: Redefining 'Float#-' disables interpreter and JIT optimizations
performance: Redefining 'String#size' disables interpreter and JIT optimizations
: method redefined; discarding old size
performance: Redefining 'NilClass#nil?' disables interpreter and JIT optimizations
performance: Redefining 'Array#max' disables interpreter and JIT optimizations
: method redefined; discarding old max
", 0, 1);
        }

        /// <summary>
        /// The methods whose loss CRuby's Warning[:performance] reports, by class, as CRuby 4.0 has them: more than its instructions
        /// inline (String#%, Array#-, Integer#size), some defined in IronRuby's prelude (String#-@, Hash#<), and not Proc#>> or
        /// String#include?. Expected output is CRuby 4.0's.
        /// </summary>
        public void Kernel_OptimizedMethodTable1() {
            TestOutput(@"
require 'ruby4'
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
Warning[:performance] = true
[[String, :%], [Array, :-], [String, :-@], [Hash, :<], [NilClass, :=~], [Proc, :>>], [String, :include?], [Integer, :size]].each do |k, m|
  k.send(:remove_method, m)
end
", @"
Redefining 'String#%' disables interpreter and JIT optimizations
Redefining 'Array#-' disables interpreter and JIT optimizations
Redefining 'String#-@' disables interpreter and JIT optimizations
Redefining 'Hash#<' disables interpreter and JIT optimizations
Redefining 'NilClass#=~' disables interpreter and JIT optimizations
Redefining 'Integer#size' disables interpreter and JIT optimizations
");
        }

        /// <summary>
        /// A Symbol#to_proc Proc called with a splat whose only element is a ruby2_keywords hash hands that hash
        /// to the method as a plain Hash (a copy), as MRI's symbol proc does; one passed positionally stays the caller's,
        /// still marked. The splat goes through the generic dispatcher with IR_SYMBOL_PROC_SITES on or off.
        /// </summary>
        public void SymbolProc_SplatKeywordReceiver1() {
            TestOutput(@"
require 'ruby4'
class C; def m(*a, **k) = [a, k]; def r(x) = Hash.ruby2_keywords_hash?(x); end
o = C.new
h = Hash.ruby2_keywords_hash({k: 1})
pr = :itself.to_proc
q = ->(x) { Hash.ruby2_keywords_hash?(x) }
r = pr.call(*[h])
p Hash.ruby2_keywords_hash?(h), q.(r), r.equal?(h)
h2 = Hash.ruby2_keywords_hash({k: 1})
r2 = pr.call(h2)
p Hash.ruby2_keywords_hash?(h2), q.(r2), r2.equal?(h2)
p q.(pr.call(k: 1)), q.(pr.call(*[], k: 1)), q.(pr.call(**{k: 2})), q.(pr.call(*[], **{k: 2}))
p q.(pr.(*[h])), q.(pr[*[h]]), q.(pr.yield(*[h]))
ruby2_keywords def fw(*args) = :itself.to_proc.call(*args)
p q.(fw(k: 4))
p :m.to_proc.call(o, *[h]), :m.to_proc.call(o, *[1, h]), :m.to_proc.(o, *[h]), :m.to_proc.call(*[o, h])
ruby2_keywords def fw3(*args) = :m.to_proc.call(*args)
p fw3(o, k: 6), fw3(o, 1, k: 7)
p :r.to_proc.call(o, *[h]), :r.to_proc.call(*[o, h])
p [[o, h]].map { |a| :m.to_proc.call(*a) }
", @"
true
false
false
true
true
true
false
false
false
false
false
false
false
false
[[], {k: 1}]
[[1], {k: 1}]
[[], {k: 1}]
[[], {k: 1}]
[[], {k: 6}]
[[1], {k: 7}]
false
false
[[[], {k: 1}]]
");
        }

        /// <summary>
        /// TracePoint#enable(target:) with a method made by define_method traces its :call and :return and its block's events. MRI hooks
        /// :call and :return on the method's definition: an alias of it is traced, another method defined with the same Proc is not.
        /// A Proc target has block events only, so one wanting :call alone can enable no hook.
        /// </summary>
        public void TracePoint_BlockMethodTarget1() {
            TestOutput(@"
require 'ruby4'
ev = []
obj = Object.new
obj.define_singleton_method(:foo) { 1 }
bm = obj.method(:foo)
tp1 = TracePoint.new(:return) { ev << :tp1 }
tp2 = TracePoint.new(:return) { ev << :tp2 }
tp1.enable(target: bm) { tp2.enable(target: bm) { obj.foo } }
p ev
ev = []
rec = ->(tp) { ev << [tp.event, tp.method_id, tp.lineno] }
a = TracePoint.new(:call, :return, &rec); b = TracePoint.new(:b_call, :b_return, :line, &rec)
a.enable(target: bm) { b.enable(target: bm) { obj.foo }; obj.foo }
p ev
blk = Proc.new {}
o = Object.new
o.define_singleton_method(:one, &blk); o.define_singleton_method(:two, &blk)
ev = []
t1 = TracePoint.new(:call, :return, &rec); t2 = TracePoint.new(:call, :return, &rec)
t1.enable(target: o.method(:one)) { o.one; o.two }
p ev; ev = []
t1.enable(target: o.method(:one)) { o.one; t2.enable(target: o.method(:two)) { o.two }; o.two; o.one }
p ev; ev = []
class << o; alias three one; end
t1.enable(target: o.method(:one)) { o.three }
p ev; ev = []
t1.enable(target: o.method(:three)) { o.one }
p ev; ev = []
p (begin; TracePoint.new(:call) {}.enable(target: blk) {}; rescue => e; e; end)
", @"
[:tp2, :tp1]
[[:call, :foo, 5], [:b_call, :foo, 5], [:line, :foo, 5], [:b_return, :foo, 5], [:return, :foo, 5], [:call, :foo, 5], [:return, :foo, 5]]
[[:call, :one, 16], [:return, :one, 16]]
[[:call, :one, 16], [:return, :one, 16], [:call, :two, 16], [:return, :two, 16], [:call, :one, 16], [:return, :one, 16]]
[[:call, :one, 16], [:return, :one, 16]]
[[:call, :one, 16], [:return, :one, 16]]
#<ArgumentError: can not enable any hooks>
");
        }

        /// <summary>
        /// A library method left by an exception (a raise in it, a throw through it, a break out of its block) reports :c_return
        /// with nil, as MRI does when it pops the C frame; a normal return reports its value.
        /// </summary>
        public void TracePoint_CReturnOnException1() {
            TestOutput(@"
ev = []
ids = [:each, :throw, :catch, :const_missing, :+, :map, :fetch]
tp = TracePoint.new(:c_call, :c_return) { |t| ev << [t.event, t.method_id, (t.event == :c_return ? t.return_value : nil)].compact if ids.include?(t.method_id) }
tp.enable do
  catch(:t) { [2].each { throw :t } }
  (C::Nope rescue nil)
  (""a"" + 1 rescue nil)
  [1].each { break }
  [1].map { |x| x + 1 }
  ({}.fetch(:k) rescue nil)
end
ev.each { |e| p e }
", @"
[:c_call, :catch]
[:c_call, :each]
[:c_call, :throw]
[:c_return, :throw]
[:c_return, :each]
[:c_return, :catch]
[:c_call, :const_missing]
[:c_return, :const_missing]
[:c_call, :+]
[:c_return, :+]
[:c_call, :each]
[:c_return, :each]
[:c_call, :map]
[:c_call, :+]
[:c_return, :+, 2]
[:c_return, :map, [2]]
[:c_call, :fetch]
[:c_return, :fetch]
");
        }

        /// <summary>
        /// A call no method answers reports :c_call and :c_return of BasicObject#method_missing, a C function in MRI, for a
        /// variable-like call, a call with a receiver, and super from a method_missing of its own; the override itself is a Ruby
        /// method and reports nothing of the kind.
        /// </summary>
        public void TracePoint_DefaultMethodMissing1() {
            TestOutput(@"
class C
  def method_missing(name, *) = name == :mine ? :handled : super
  def respond_to_missing?(*) = true
end
ev = []
tp = TracePoint.new(:c_call, :c_return) { |t| ev << [t.event, t.method_id, t.defined_class] if t.method_id == :method_missing }
o = C.new
probe = ->(label, &code) { ev.clear; tp.enable(&code); p label, ev }
probe.(:variable) { missing_one rescue nil }
probe.(:receiver) { Object.new.foo rescue nil }
probe.(:handled) { o.mine }
probe.(:super) { o.other rescue nil }
", @"
:variable
[[:c_call, :method_missing, BasicObject], [:c_return, :method_missing, BasicObject]]
:receiver
[[:c_call, :method_missing, BasicObject], [:c_return, :method_missing, BasicObject]]
:handled
[]
:super
[[:c_call, :method_missing, BasicObject], [:c_return, :method_missing, BasicObject]]
");
        }

        /// <summary>
        /// super into a library method reports :c_call and :c_return, as a call of it does: Array#size from a subclass's size,
        /// and BasicObject#method_missing from an override's super.
        /// </summary>
        public void TracePoint_SuperIntoLibrary1() {
            TestOutput(@"
class C
  def method_missing(name, *a) = super(name, *a)
end
class D < Array
  def size = super
end
ev = []
tp = TracePoint.new(:c_call, :c_return) { |t| ev << [t.event, t.method_id, t.defined_class] if [:method_missing, :size].include?(t.method_id) }
tp.enable do
  (C.new.other rescue nil)
  D.new.size
end
ev.each { |e| p e }
", @"
[:c_call, :method_missing, BasicObject]
[:c_return, :method_missing, BasicObject]
[:c_call, :size, Array]
[:c_return, :size, Array]
");
        }

        /// <summary>
        /// Warning[:performance]'s warning about displacing an optimized core method is decided under the class hierarchy lock and given
        /// to Warning.warn once the lock is let go of: an override of Warning.warn may run any Ruby code, and one that waited for another
        /// thread to define a method blocked both while the lock was held (its joins timed out and it printed nothing). For a def, a
        /// remove_method and a visibility change. Expected output is CRuby 4.0's.
        /// </summary>
        public void Kernel_OptimizedMethodWarningOutsideLock1() {
            TestOutput(@"
Warning[:performance] = true
def Warning.warn(message, category: nil)
  t = Thread.new { Class.new { def x = 1 }; :defined }
  print ""#{category}: #{message.sub(/\A.*?warning: /, """")}"" if t.join(10)
  puts ""joined: #{t.value}"" if t.join(10)
end
class Integer
  def +(x) = 1
end
class Float; remove_method :-; end
class NilClass; private :nil?; end
puts :end
", @"
performance: Redefining 'Integer#+' disables interpreter and JIT optimizations
joined: defined
: method redefined; discarding old +
joined: defined
performance: Redefining 'Float#-' disables interpreter and JIT optimizations
joined: defined
performance: Redefining 'NilClass#nil?' disables interpreter and JIT optimizations
joined: defined
end
");
        }

        /// <summary>
        /// A begin/rescue whose value the method or block returns (IR_RESCUE_TAIL_RETURN): the value is returned once the statements
        /// are marked as run to their end, so the rescue's finally restores nothing on a run that raises nothing. $! after it, inside
        /// an outer rescue clause, with `rescue => e' entered, an explicit return, a throw through it and a block's.
        /// </summary>
        public void Method_RescueTailReturn1() {
            TestOutput(@"
def errinfo = $!&.message
def tail_rescue(x) begin; x + 1; rescue StandardError; 0; end end
def tail_e(x) begin; x == 1 ? raise(""te"") : x; rescue => e; [e.message, errinfo]; end end
def tail_explicit(x) begin; return [:ret, errinfo] if x.odd?; x; rescue; 0; end end
def tail_throw(x) begin; throw :tt, [:thrown, errinfo] if x.odd?; x; rescue; 0; end end
r = []
200.times do |i|
  a = [tail_rescue(i % 2), errinfo]
  b = begin; raise ""outer""; rescue; [tail_rescue(i % 2), tail_e(i % 2), tail_explicit(i % 2), errinfo]; end
  c = [catch(:tt) { tail_throw(i % 2) }, [i % 2].map { |v| begin; v.odd? ? raise(""blk"") : v; rescue; [:blk, errinfo]; end }, errinfo]
  r << [a, b, c] unless r.include?([a, b, c])
end
r.each { |x| p x }
", @"
[[1, nil], [1, 0, 0, ""outer""], [0, [0], nil]]
[[2, nil], [2, [""te"", ""te""], [:ret, ""outer""], ""outer""], [[:thrown, nil], [[:blk, ""blk""]], nil]]
");
        }

        /// <summary>
        /// `a != b' of two Symbols or two Floats is bound as the negated builtin `==' (IR_NEQ_SYMBOL_FLOAT), as it is for nil, booleans,
        /// plain objects, Integers and Strings: one rule rather than BasicObject#!= and a second dispatch. Mixed arguments, NaN and
        /// -0.0, Symbol#== redefined and put back, Float#!= defined and removed.
        /// </summary>
        public void Dispatch_NotEqualsSymbolFloat1() {
            TestOutput(@"
$VERBOSE = nil
def ne(a, b) = a != b
syms = [:a, :b]; fls = [1.5, -0.0, 0.0, (0.0 / 0.0)]
r = []
300.times do
  x = [ne(:a, :a), ne(:a, :b), ne(:a, ""a""), ne(:a, nil), ne(1.5, 1.5), ne(-0.0, 0.0), ne((0.0 / 0.0), (0.0 / 0.0)), ne(1.0, 1), ne(1.5, 3r/2), ne(2.5, nil),
       syms.map { |s| s != :a }, fls.map { |f| f != 0.0 }]
  r << x unless r.include?(x)
end
class Symbol; alias_method :__orig_eq, :==; def ==(o) = true; end
r << [ne(:a, :b), syms.map { |s| s != :z }]
class Symbol; alias_method :==, :__orig_eq; end
class Float; def !=(o) = :float_neq; end
r << [ne(1.5, 2.5), fls.map { |f| f != 1.5 }]
class Float; remove_method :!=; end
r << [ne(1.5, 2.5), ne(:a, :b)]
r.each { |x| p x }
", @"
[false, true, true, true, false, false, true, false, false, true, [false, true], [true, false, false, true]]
[false, [false, false]]
[:float_neq, [:float_neq, :float_neq, :float_neq, :float_neq]]
[true, true]
");
        }

        /// <summary>
        /// A conversion method that answers the wrong kind of object is named by the class of its answer, "gives NilClass", "gives
        /// TrueClass", as CRuby 4.0 does (rb_obj_class) - Kernel#Integer's #to_i and the prelude's #to_int conversions said "gives
        /// nil" and "gives true", which only a "no implicit conversion of nil" message says.
        /// </summary>
        public void Conversion_GivesClassName1() {
            TestOutput(@"
require 'ruby4'
def m = (yield rescue ""#{$!.class}: #{$!.message}"")
mk = ->(meth, v) { o = Object.new; o.define_singleton_method(meth) { v }; o }
[nil, true, false].each do |v|
  i = mk.(:to_int, v); ii = mk.(:to_i, v)
  puts m { Integer(ii) }, m { [3, 1].min(i) }, m { [1, 2].first(i) }, m { [1, 2].fetch(i) }, m { Integer.try_convert(i) }
end
", @"
TypeError: can't convert Object to Integer (Object#to_i gives NilClass)
TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
TypeError: can't convert Object to Integer (Object#to_int gives NilClass)
TypeError: can't convert Object to Integer (Object#to_int gives NilClass)

TypeError: can't convert Object to Integer (Object#to_i gives TrueClass)
TypeError: can't convert Object to Integer (Object#to_int gives TrueClass)
TypeError: can't convert Object to Integer (Object#to_int gives TrueClass)
TypeError: can't convert Object to Integer (Object#to_int gives TrueClass)
TypeError: can't convert Object to Integer (Object#to_int gives TrueClass)
TypeError: can't convert Object to Integer (Object#to_i gives FalseClass)
TypeError: can't convert Object to Integer (Object#to_int gives FalseClass)
TypeError: can't convert Object to Integer (Object#to_int gives FalseClass)
TypeError: can't convert Object to Integer (Object#to_int gives FalseClass)
TypeError: can't convert Object to Integer (Object#to_int gives FalseClass)
");
        }

        /// <summary>
        /// Encoding::Converter writes ISO-2022-JP by way of EUC-JP, as MRI's converter does: U+00A2 is the JIS X 0208 pair
        /// 0x2171, where .NET's table has U+FFE0 for it, and U+FFE0 is undefined. IO#print to a "w:iso-2022-jp" stream
        /// goes through it (CRuby's TestIO_M17N#test_write_mode). Expected output is CRuby 4.0's.
        /// </summary>
        public void Encoding_ConverterIso2022JP1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
ec = Encoding::Converter.new(""UTF-8"", ""ISO-2022-JP"")
p ec.convert(""a¢あb"").b, ec.finish.b
ec = Encoding::Converter.new(""UTF-8"", ""ISO-2022-JP"")
p ec.primitive_convert(""￠"", +"""")
path = File.join(Dir.tmpdir, ""ir_iso2022jp_write_#{$$}"")
open(path, ""w:iso-2022-jp"") { |f| f.print ""¢""; f.print ""\xa1\xf1"".dup.force_encoding(""euc-jp"") }
p File.binread(path)
File.delete(path)
", @"
""a\e$B!q$\""\e(Bb""
""""
:undefined_conversion
""\e$B!q!q\e(B""
");
        }
    }
}
