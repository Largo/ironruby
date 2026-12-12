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
using System.Text;
using Microsoft.Scripting;
using IronRuby.Runtime;
using System.Runtime.CompilerServices;

namespace IronRuby.Tests {
    public partial class Tests {
        public void Backtrace1() {
            AssertOutput(delegate() {
                Engine.CreateScriptSourceFromString(@"
def goo()
  foo()
end

def foo()
  bar()
end

def bar()  
  baz()
end

def baz()
  puts caller[0..3]
end

goo
", "Backtrace1.rb", SourceCodeKind.File).Execute();
            }, @"
Backtrace1.rb:11:in 'Object#bar'
Backtrace1.rb:7:in 'Object#foo'
Backtrace1.rb:3:in 'Object#goo'
Backtrace1.rb:18:in '<main>'
");
        }

        public void Backtrace2() {
           AssertOutput(delegate() {
                CompilerTest(@"
def goo()
  foo()
end

def foo()
  bar()
end

def bar()  
  baz()
end

def baz()
  raise
end

begin
  goo
rescue
  puts $@[0..4]
end
");
            }, @"
Backtrace2.rb:15:in 'Object#baz'
Backtrace2.rb:11:in 'Object#bar'
Backtrace2.rb:7:in 'Object#foo'
Backtrace2.rb:3:in 'Object#goo'
Backtrace2.rb:19:in '<main>'
");
        }

        public void Backtrace3() {
            AssertOutput(delegate() {
                CompilerTest(@"
def goo()
  foo()
rescue  
  raise
end

def foo()
  bar()
end

def bar()
  baz()
rescue  
  raise
end

def baz()
  raise
end

begin
  goo
rescue
  puts $@[0..4]
end
");
            }, @"
Backtrace3.rb:19:in 'Object#baz'
Backtrace3.rb:13:in 'Object#bar'
Backtrace3.rb:9:in 'Object#foo'
Backtrace3.rb:3:in 'Object#goo'
Backtrace3.rb:23:in '<main>'
");
        }

        public class ClrBacktrace {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public void Bar(Action d) {
                d();
            }
        }

        public void Backtrace4() {
            Context.ObjectClass.SetConstant("C", Context.GetClass(typeof(ClrBacktrace)));
            Context.ObjectClass.SetConstant("A", Context.GetClass(typeof(Action)));

            AssertOutput(delegate() {
                CompilerTest(@"
def goo
  puts caller[0..4]
end

def baz
  goo
end

def foo
  C.new.bar(A.new { baz })
end

foo
");
            }, @"
Backtrace4.rb:7:in 'Object#baz'
Backtrace4.rb:11:in 'block in Object#foo'
*:*:in 'Bar'
Backtrace4.rb:11:in 'Object#foo'
Backtrace4.rb:14:in '<main>'
", OutputFlags.Match);
        }

        public void Backtrace6() {
            TestOutput(@"
def f1
  f2 
end

def f2
  #
  #
  #
  1.times do
    #
    #
    f3
    #
    #
  end
  #
  #
  #
end

def f3
  raise
end

f1 rescue puts $@[0..5]
", @"
Backtrace6.rb:23:in 'Object#f3'
Backtrace6.rb:13:in 'block in Object#f2'
Backtrace6.rb:10:in 'Integer#times'
Backtrace6.rb:10:in 'Object#f2'
Backtrace6.rb:3:in 'Object#f1'
Backtrace6.rb:26:in '<main>'
");
        }
        
        /// <summary>
        /// A frame of ExceptionDispatchInfo.Throw is bookkeeping, not a Ruby frame: a rethrow through it keeps the frames the
        /// exception came through. The DLR's interpreter (IronLanguages/dlr #371) rethrows an exception a frame has no handler
        /// for that way, which put ":0:in 'Throw'" on top of every backtrace of an exception leaving an interpreted frame.
        /// </summary>
        public void Backtrace8() {
            AssertOutput(delegate() {
                CompilerTest(@"
def f
  System::Runtime::ExceptionServices::ExceptionDispatchInfo.throw(System::InvalidOperationException.new('x'))
end
begin
  f
rescue System::InvalidOperationException => e
  puts e.backtrace[0].sub(/:\d+:/, ':N:').sub('Object#', '')
  puts e.backtrace.grep(/Throw/).size
end
");
            }, @"
Backtrace8.rb:N:in 'f'
0
");
        }

        /// <summary>
        /// The interpreter calls a method with this many parameters through reflection (DLR patch 0103): what the method
        /// raised kept its frames, the caller's and those below the rescuing one, and the reflection frames do not show.
        /// Built against a DLR without that patch, the trace starts at caller_of_many (issue 132); the build now refuses one.
        /// </summary>
        public void Backtrace9() {
            AssertOutput(delegate() {
                CompilerTest(@"
def many(a, b, c, d, e, f, g, h, i, j, k)
  raise ArgumentError, 'x'
end

def caller_of_many
  many(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11)
end

begin
  caller_of_many
rescue => e
  puts e.backtrace.first(3).map { |f| f[/in '(.*)'/, 1] || f[/\w+\.rb/] }
end
");
            }, @"
Object#many
Object#caller_of_many
<main>
");
        }

        /// <summary>
        /// Code run through the hosting API (ScriptEngine.Execute, ScriptSource.Execute, CompilerTest) gets the labels CRuby 4.0
        /// and ir print (issue 158): a top-level method is "Object#many" although a hosted scope defines it in main's singleton
        /// class, and the top level is "<main>" - it was "#", which read "block in #" and left the top-level frame unlabelled.
        /// </summary>
        public void Backtrace_HostedLabels1() {
            const string code = @"
def many
  raise ArgumentError, 'x'
end

class Foo
  def bar = many
  def self.baz = new.bar
end

begin
  [1].each { Foo.baz }
rescue => e
  puts e.backtrace.first(6).map { |f| f[/in '(.*)'/, 1] || '-' }
end
[1].each { puts caller(0, 1)[0][/in '(.*)'/, 1] }
puts caller(0, 1)[0][/in '(.*)'/, 1]
";
            const string expected = @"
Object#many
Foo#bar
Foo.baz
block in <main>
Array#each
<main>
block in <main>
<main>
";
            AssertOutput(() => Engine.Execute(code), expected);
            AssertOutput(() => Engine.CreateScriptSourceFromString(code, "hosted.rb", SourceCodeKind.File).Execute(), expected);
            AssertOutput(() => CompilerTest(code), expected);
        }

        private const string HostedBacktraceCode = @"
def many
  raise ArgumentError, 'x'
end

class Foo
  def bar = many
  def self.baz = new.bar
end

begin
  [1].each { Foo.baz }
rescue => e
  puts e.backtrace
end
";

        /// <summary>
        /// Code without a path (ScriptEngine.Execute(string)) had no line information at all (issue 163): a method's frame was
        /// reported at the line of its `def' and a frame of the top level - Array#each's too - at line 0. It now has the lines
        /// a file has, under the name "(eval)" its frames already had. Nothing of the host is reported below "<main>".
        /// </summary>
        public void Backtrace_HostedPathlessLines1() {
            AssertOutput(() => Engine.Execute(HostedBacktraceCode), @"
(eval):3:in 'Object#many'
(eval):7:in 'Foo#bar'
(eval):8:in 'Foo.baz'
(eval):12:in 'block in <main>'
(eval):12:in 'Array#each'
(eval):12:in '<main>'
");
            // Run in a scope of the host's (ScriptCode.Run(Scope), as CompilerTest does), the `def' redefines Object#many
            // too, so Foo#bar calls this one (Backtrace_HostedTopLevelMethods1): the file is no longer the "(eval)" of the
            // Object#many Engine.Execute defined above.
            AssertOutput(() => CompilerTest(HostedBacktraceCode), @"
Backtrace_HostedPathlessLines1.rb:3:in 'Object#many'
Backtrace_HostedPathlessLines1.rb:7:in 'Foo#bar'
Backtrace_HostedPathlessLines1.rb:8:in 'Foo.baz'
Backtrace_HostedPathlessLines1.rb:12:in 'block in <main>'
Backtrace_HostedPathlessLines1.rb:12:in 'Array#each'
Backtrace_HostedPathlessLines1.rb:12:in '<main>'
");
            AssertOutput(() => Engine.Execute(@"
def m = __method__
p method(:m).source_location
p caller(0)
"), @"
[""(eval)"", 2]
[""(eval):4:in '<main>'""]
");
        }

        /// <summary>
        /// A top-level `def' of code run in a host's scope (ScriptCode.Run(Scope) - CompilerTest -, ScriptEngine.Execute(code,
        /// scope), ScriptSource.Execute(scope)) defined the method only in main's singleton class, the scope's. An instance
        /// of another class could not call it (issue 163): Foo#bar raised NameError, so the backtrace had no 'Object#many'
        /// frame at all when the code first ran in such a scope, and later it found an Object#many that some earlier
        /// scope-less run had defined, with that run's file. It is now a private method of Object as well, as in CRuby.
        /// The scope keeps its own: the host reads it from there, and the top level of another scope does not call it.
        /// </summary>
        public void Backtrace_HostedTopLevelMethods1() {
            // first in a fresh runtime: nothing else defines Object#many
            AssertOutput(() => CompilerTest(HostedBacktraceCode), @"
Backtrace_HostedTopLevelMethods1.rb:3:in 'Object#many'
Backtrace_HostedTopLevelMethods1.rb:7:in 'Foo#bar'
Backtrace_HostedTopLevelMethods1.rb:8:in 'Foo.baz'
Backtrace_HostedTopLevelMethods1.rb:12:in 'block in <main>'
Backtrace_HostedTopLevelMethods1.rb:12:in 'Array#each'
Backtrace_HostedTopLevelMethods1.rb:12:in '<main>'
");
            // a later run in another scope, with another path, reports its own definition
            AssertOutput(() => Engine.Execute(HostedBacktraceCode), @"
(eval):3:in 'Object#many'
(eval):7:in 'Foo#bar'
(eval):8:in 'Foo.baz'
(eval):12:in 'block in <main>'
(eval):12:in 'Array#each'
(eval):12:in '<main>'
");
            var scope = Engine.CreateScope();
            AssertOutput(() => Engine.CreateScriptSourceFromString(HostedBacktraceCode, "hosted.rb", SourceCodeKind.File).Execute(scope), @"
hosted.rb:3:in 'Object#many'
hosted.rb:7:in 'Foo#bar'
hosted.rb:8:in 'Foo.baz'
hosted.rb:12:in 'block in <main>'
hosted.rb:12:in 'Array#each'
hosted.rb:12:in '<main>'
");
            // still the scope's method as well
            Assert(scope.GetVariable("many") != null);

            // private on Object, as CRuby's; a nested `def' defines a public one there, as it does in CRuby; a singleton method
            // of main stays one
            AssertOutput(() => CompilerTest(@"
def outer
  def inner = 1
end
def self.single = 2
outer
p Object.private_method_defined?(:many), Object.public_method_defined?(:many)
p Object.private_method_defined?(:inner), Object.method_defined?(:single), Object.private_method_defined?(:single)
p 1.send(:inner)
self.instance_eval { def evald = 3 }
p Object.private_method_defined?(:evald)
"), @"
true
false
false
false
false
1
false
");

            // each scope's top level calls its own; an instance of another class calls the last one defined, as in CRuby
            var scope1 = Engine.CreateScope();
            var scope2 = Engine.CreateScope();
            Engine.Execute("def op(a, b) = a + b; class Calc; def run = op(1, 2); end", scope1);
            Engine.Execute("def op(a, b) = a - b", scope2);
            Assert(Engine.Execute<int>("op(1, 2)", scope1) == 3);
            Assert(Engine.Execute<int>("op(1, 2)", scope2) == -1);
            Assert(Engine.Execute<int>("Calc.new.run", scope1) == -1);
            Assert(scope1.GetVariable<Func<int, int, int>>("op")(1, 2) == 3);
            Assert(scope2.GetVariable<Func<int, int, int>>("op")(1, 2) == -1);
        }

        /// <summary>
        /// A method of a module named only under an anonymous one ("#<Class:0x...>::Bar") or with a temporary
        /// name is labelled with its bare name, as MRI's backtrace does not name such a module (CRuby's
        /// TestBacktrace#test_no_receiver_for_anonymous_class). caller(n, 0) is an empty array however deep n is
        /// (TestBacktrace#test_caller_lev_and_n).
        /// </summary>
        public void Backtrace_TemporaryNameLabels1() {
            TestOutput(@"
m = Module.new
m.set_temporary_name('fake')
m.class_eval { def x = caller(0, 1)[0][/'(.*)'/, 1] }
p Object.new.extend(m).x
foo = Class.new
foo::Bar = Class.new
def (foo::Bar).baz = caller(0, 1)[0][/'(.*)'/, 1]
p foo::Bar.baz
module N; class C; def self.s = caller(0, 1)[0][/'(.*)'/, 1]; end; end
p N::C.s
p caller(100, 0), caller(100), caller(1000, 1)
", @"
""x""
""baz""
""N::C.s""
[]
nil
nil
");
        }

        /// <summary>
        /// MRI checks a lambda's arguments in the lambda's own frame, so the ArgumentError's backtrace starts with
        /// "main.rb:1:in 'block in <main>'" at the line the lambda starts on, as a method's starts at its def
        /// (test_method.rb, test_argument_error_location). It used to start at the caller.
        /// </summary>
        public void Backtrace_LambdaArityFrame1() {
            TestOutput(@"
eval <<~'EOS', nil, 'main.rb'
  f = lambda do
    1
  end
  g = ->(a, b = 1) { a }
  [[f, [1]], [g, []], [g, [1, 2, 3]]].each do |l, args|
    l.call(*args)
  rescue ArgumentError => e
    puts e.message, e.backtrace[0, 2]
  end
  def m
    [1].each { yield 1 }
  end
  h = lambda { |a, b| a }
  begin
    m(&h)
  rescue ArgumentError => e
    puts e.backtrace[0]
  end
EOS
", @"
wrong number of arguments (given 1, expected 0)
main.rb:1:in 'block in <main>'
main.rb:6:in 'block in <main>'
wrong number of arguments (given 0, expected 1..2)
main.rb:4:in 'block in <main>'
main.rb:6:in 'block in <main>'
wrong number of arguments (given 3, expected 1..2)
main.rb:4:in 'block in <main>'
main.rb:6:in 'block in <main>'
main.rb:13:in 'block in <main>'
");
        }

        /// <summary>
        /// In code run in a host's scope every method main's singleton class held was labelled "Object#x", so a singleton
        /// method of main (`def self.x', a `def' in main.instance_eval) was too, where CRuby prints "x" (issue 177). The
        /// scope's copy of a top-level `def' now runs as Object's method, and the rest of main's singleton class is labelled
        /// as any other object's. Running as Object's method, its `super' also goes on from Object, as in CRuby, rather
        /// than to Object's own copy first.
        /// </summary>
        public void Backtrace_HostedSingletonLabels1() {
            const string code = @"
def self.x = raise('x')
self.instance_eval { def y = raise('y') }
def z = raise('z')
alias z2 z
def w = caller(0, 1)[0][/'(.*)'/, 1]
class Hosted177L
  def go = [w, (z rescue $!.backtrace[0][/'(.*)'/, 1])]
end
[:x, :y, :z, :z2].each { |m| begin; send(m); rescue => e; puts e.backtrace[0][/'(.*)'/, 1]; end }
p w
p Hosted177L.new.go
module Kernel; def k177 = caller(0).map { |l| l[/'(.*)'/, 1] }.take_while { |l| l != '<main>' }; end
def k177 = super
p k177
";
            const string expected = @"
x
y
Object#z
Object#z
""Object#w""
[""Object#w"", ""Object#z""]
[""Kernel#k177"", ""Object#k177""]
";
            AssertOutput(() => CompilerTest(code), expected);
            AssertOutput(() => Engine.Execute(code, Engine.CreateScope()), expected);
            // not bound to a scope, as `ir' runs it: it was right before
            AssertOutput(() => Engine.Execute(code), expected);
        }

        /// <summary>
        /// The CLR frames of the host that runs Ruby code (ScriptSource.Execute's caller and its callers: CompilerTest,
        /// RunTestCase, Main) were reported below "<main>" (issue 163). CRuby has nothing below the main script's frame.
        /// A CLR method that Ruby code calls and that calls back into Ruby is still reported (Backtrace4).
        /// </summary>
        public void Backtrace_HostedNoHostFrames1() {
            AssertOutput(() => Engine.CreateScriptSourceFromString(HostedBacktraceCode, "hosted.rb", SourceCodeKind.File).Execute(), @"
hosted.rb:3:in 'Object#many'
hosted.rb:7:in 'Foo#bar'
hosted.rb:8:in 'Foo.baz'
hosted.rb:12:in 'block in <main>'
hosted.rb:12:in 'Array#each'
hosted.rb:12:in '<main>'
");
            AssertOutput(() => CompilerTest(@"
p caller
p caller(0)
[1].each { p caller(0) }
begin
  raise 'x'
rescue => e
  p e.backtrace
end
"), @"
[]
[""Backtrace_HostedNoHostFrames1.rb:3:in '<main>'""]
[""Backtrace_HostedNoHostFrames1.rb:4:in 'block in <main>'"", ""Backtrace_HostedNoHostFrames1.rb:4:in 'Array#each'"", ""Backtrace_HostedNoHostFrames1.rb:4:in '<main>'""]
[""Backtrace_HostedNoHostFrames1.rb:6:in '<main>'""]
");

            // a method the host calls has no frame below its own
            var scope = Engine.CreateScope();
            Engine.Execute("def frames(start) = caller(start)", scope);
            var frames = scope.GetVariable<Func<int, object>>("frames");
            var all = (IronRuby.Builtins.RubyArray)frames(0);
            Assert(all.Count == 1);
            Assert(all[0].ToString() == "(eval):1:in 'Object#frames'");
            Assert(((IronRuby.Builtins.RubyArray)frames(1)).Count == 0);
        }

        /// <summary>
        /// A compiled method or block (the tests compile every method before its first run; ir.sh, once it has run ~300
        /// times) has no line information of its own: every frame of one was reported at the line its method or block
        /// starts on. It keeps its line in a frame of PrecompiledFrames (see CompiledFrameExpression) - also once an
        /// exception has left it, and for a recursive call that has returned - and for caller (Thread#backtrace,
        /// caller_locations and backtrace_locations, which the prelude defines, read the same lines).
        /// </summary>
        public void Backtrace_CompiledLines1() {
            TestOutput(@"
def inner(x)
  y = x
  raise IOError, 'x' if y > 2
end

def middle(x)
  [x].each do |v|
    inner(v)
  end
end

def walk(n)
  return 0 if n == 0
  r = walk(n - 1)
  raise 'after' if n == 2
  r
end

def here
  caller(0, 2).map { |f| f[/:(\d+)/, 1].to_i }
end

4.times do |i|
  begin
    middle(i)
  rescue IOError => e
    p e.backtrace.first(4).map { |f| f[/:(\d+)/, 1].to_i }
  end
end
begin
  walk(3)
rescue => e
  p e.backtrace.first(3).map { |f| f[/:(\d+)/, 1].to_i }
end
p here
", @"
[4, 9, 8, 8]
[16, 15, 32]
[21, 36]
");
        }

        /// <summary>
        /// The frames a rescued exception unwound keep their lines for its backtrace only: a recursive call that raised
        /// and was rescued left a frame of the same method above the live one, and an exception the live one raised
        /// after that was reported at the line of the call that had raised (10 here, not 8).
        /// </summary>
        public void Backtrace_CompiledLines2() {
            TestOutput(@"
def foo(n)
  if n > 0
    begin
      foo(n-1)
    rescue
    end
    raise 'outer'
  else
    raise 'inner'
  end
end
begin
  foo(1)
rescue => e
  p e.backtrace.first(2).map { |f| f[/:(\d+)/, 1].to_i }
end
", @"
[8, 14]
");
        }

        /// <summary>
        /// The main thread finds its compiled frames without a thread-static read (PrecompiledFrames.Current, #168): a
        /// thread started from a compiled frame of the main thread keeps its own, and neither thread's lines show up in
        /// the other's backtrace.
        /// </summary>
        public void Backtrace_CompiledLines3() {
            TestOutput(@"
def inner(x)
  y = x
  raise IOError, 'x' if y > 2
end

def outer
  t = Thread.new do
    begin
      inner(3)
    rescue IOError => e
      e.backtrace.first(2).map { |f| f[/:(\d+)/, 1].to_i }
    end
  end
  r = t.value
  begin
    inner(5)
  rescue IOError => e
    r + e.backtrace.first(2).map { |f| f[/:(\d+)/, 1].to_i }
  end
end

2.times { p outer }
", @"
[4, 10, 4, 17]
[4, 10, 4, 17]
");
        }

        /// <summary>
        /// A lambda System.Linq.Expressions compiled without a name is no frame of Ruby code: a fiber's backtrace from
        /// code ir.sh had compiled (once hot) had a bogus "0:in 'lambda_methodNN'" under the fiber's block.
        /// </summary>
        public void Backtrace_UnnamedLambdaFrame1() {
            var trace = System.Linq.Expressions.Expression.Lambda<Func<System.Diagnostics.StackTrace>>(
                System.Linq.Expressions.Expression.New(typeof(System.Diagnostics.StackTrace))
            ).Compile()();
            var method = trace.GetFrame(0).GetMethod();
            Assert(method != null && method.Name.StartsWith("lambda_method", StringComparison.Ordinal));
            Assert(!RubyStackTraceBuilder.IsVisibleClrFrame(method));
        }

        /// <summary>
        /// The stub MethodInfo.Invoke emits for a method it calls often is no frame of Ruby code on Mono either, which reports
        /// the frame of a DynamicMethod with System.Object as its declaring type (CoreCLR: none). On browser-wasm it stood
        /// between Kernel#require_relative and __require_relative__ as ":0:in 'InvokeStub_Func`5.Invoke'", and
        /// require_relative "parseexception" in rexml/element.rb looked for "/parseexception".
        /// </summary>
        public void Backtrace_MonoInvokeStubFrame1() {
            Assert(!RubyStackTraceBuilder.IsVisibleClrFrame(new MonoDynamicMethodFrame("InvokeStub_Func`5.Invoke")));
            Assert(!RubyStackTraceBuilder.IsVisibleClrFrame(new MonoDynamicMethodFrame("lambda_method12")));
        }

        // The method of a DynamicMethod's frame as Mono's StackFrame.GetMethod gives it.
        private sealed class MonoDynamicMethodFrame : System.Reflection.MethodInfo {
            private readonly string _name;
            public MonoDynamicMethodFrame(string name) { _name = name; }
            public override string Name => _name;
            public override Type DeclaringType => typeof(object);
            public override Type ReflectedType => typeof(object);
            public override Type ReturnType => typeof(object);
            public override System.Reflection.MethodAttributes Attributes => System.Reflection.MethodAttributes.Static | System.Reflection.MethodAttributes.Public;
            public override RuntimeMethodHandle MethodHandle => throw new NotSupportedException();
            public override System.Reflection.ICustomAttributeProvider ReturnTypeCustomAttributes => throw new NotSupportedException();
            public override System.Reflection.MethodInfo GetBaseDefinition() => this;
            public override System.Reflection.MethodImplAttributes GetMethodImplementationFlags() => System.Reflection.MethodImplAttributes.IL;
            public override System.Reflection.ParameterInfo[] GetParameters() => new System.Reflection.ParameterInfo[0];
            public override object Invoke(object obj, System.Reflection.BindingFlags invokeAttr, System.Reflection.Binder binder, object[] parameters, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
            public override object[] GetCustomAttributes(bool inherit) => new object[0];
            public override object[] GetCustomAttributes(Type attributeType, bool inherit) => new object[0];
            public override bool IsDefined(Type attributeType, bool inherit) => false;
        }

        /// <summary>
        /// Under the C locale (US-ASCII, Docker's default) a non-ASCII path is its UTF-8 bytes in a BINARY string. The
        /// frames of a file in such a directory were US-ASCII strings of characters it has none for, and require_relative,
        /// caller_locations(0)[0].path and the error report raised "invalid byte sequence in US-ASCII"; load of the
        /// BINARY path Dir.children returns, and File.expand_path of a UTF-8 name in such a directory, read each byte as a
        /// character of its own.
        /// </summary>
        public void Backtrace_AsciiLocalePaths1() {
            if (OperatingSystem.IsWindows()) {
                return;
            }

            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |t|
  d = File.join(t, ""café"")
  Dir.mkdir(d)
  File.write(File.join(d, 'lib.rb'), ""LIB = caller_locations(0)[0].path\n"")
  File.write(File.join(d, 'm.rb'), ""require_relative 'lib'\nM = caller(0)[0]\n"")
  old = Encoding.default_external
  Encoding.default_external = Encoding::US_ASCII
  begin
    dc = Dir.children(t).first
    p dc.encoding
    load File.join(t.b, dc, 'm.rb')
    p [LIB, M].map(&:encoding), [LIB, M].all?(&:valid_encoding?)
    p LIB.b.end_with?(""café/lib.rb"".b), M.b.include?(""café/m.rb:2"".b)
    p File.expand_path('x', File.dirname(LIB)).b.end_with?(""café/x"".b)
  ensure
    Encoding.default_external = old
  end
end
", @"
#<Encoding:BINARY (ASCII-8BIT)>
[#<Encoding:BINARY (ASCII-8BIT)>, #<Encoding:BINARY (ASCII-8BIT)>]
true
true
true
true
");
        }

        /// <summary>
        /// An exception a library method throws whose class has an initialize written in Ruby - SystemCallError's, in the
        /// prelude - is replaced by a new one when it is rescued; the backtrace went with the thrown one, and Dir.mkdir's
        /// Errno::ENOENT had none - a re-raise of it (FileUtils.mkdir_p) got one from the `raise' instead. A LoadError of
        /// require_relative starts at its caller's line under 'Kernel#require_relative', with no frame of the
        /// Kernel#require it calls.
        /// </summary>
        public void Backtrace_LibraryErrors1() {
            TestOutput(@"
require 'ruby4'
def mk
  Dir.mkdir('/nonexistent_dir_zz/x')
end
def mk_again
  mk
rescue SystemCallError
  raise
end
def req
  require_relative 'nonexistent_file_zz'
end
[-> { mk }, -> { mk_again }, -> { req }].each do |l|
  begin
    l.call
  rescue SystemCallError, LoadError => e
    p e.backtrace.first(3).map { |f| f.sub(/\A.*?\.rb:/, '') }
  end
end
", @"
[""4:in 'Dir.mkdir'"", ""4:in 'Object#mk'"", ""14:in 'block in <main>'""]
[""4:in 'Dir.mkdir'"", ""4:in 'Object#mk'"", ""7:in 'Object#mk_again'""]
[""12:in 'Kernel#require_relative'"", ""12:in 'Object#req'"", ""14:in 'block in <main>'""]
");
        }

        /// <summary>
        /// A method of the prelude skips its own frame with caller(n + 1) (Kernel#caller_locations); called from another
        /// one (Thread#backtrace), whose frame stands in for the frames it calls, the caller's frame was skipped instead:
        /// Thread.current.backtrace started at the caller's caller.
        /// </summary>
        public void Backtrace_PreludeCallerSkip1() {
            TestOutput(@"
require 'ruby4'
Object.new.instance_exec do
  p Thread.current.backtrace[0..1].map { |f| f.sub(/\A.*?\.rb:/, '') }
end
", @"
[""4:in 'Thread#backtrace'"", ""4:in 'block in <main>'""]
");
        }

        public void Backtrace7() {
            // TODO: start name by \0 -> bug in reflection?
            StringBuilder sb = new StringBuilder();

            int maxLength = _driver.IsDebug ? RubyStackTraceBuilder.MaxDebugModePathSize : Char.MaxValue;

            for (int i = 1; i <= maxLength; i++) {
                sb.Append((char)i);
            }

            var srcName = sb.ToString();

            var frameInfo = Engine.CreateScriptSourceFromString(@"
def foo 
  caller[0]
end

def bar
  foo
end

bar
", srcName).Execute<string>();

            if (_driver.IsDebug) {
                Assert(frameInfo.StartsWith(srcName.Substring(0, maxLength)));
            } else {
                Assert(frameInfo.StartsWith(srcName + ":"));
            }
        }

        /// <summary>
        /// MRI defines `collect' and `map' (and `each_pair' and `each', `format' and `sprintf', ...) as one C
        /// function under several names, and a backtrace names the frame by the name called. Here one CLR
        /// method was registered under them all, and the frame said "Array#map" under `collect' too; a module
        /// function called on the module is "Kernel.format", not "Kernel#format". The methods are still one
        /// to UnboundMethod#==.
        /// </summary>
        public void Backtrace_CalledNameLabels1() {
            TestOutput(@"
def label(i)
  yield
rescue => e
  e.backtrace[i][/'(.*)'/, 1]
end
class E; include Enumerable; def each; yield 1; end; end
puts label(1) { [1].collect { raise 'x' } }, label(1) { [1].map { raise 'x' } }
puts label(1) { [1].collect! { raise 'x' } }, label(1) { [1].map! { raise 'x' } }
puts label(1) { [1].filter { raise 'x' } }, label(1) { [1].select { raise 'x' } }
puts label(1) { [1].index { raise 'x' } }, label(1) { [1].find_index { raise 'x' } }
puts label(1) { {a: 1}.each_pair { raise 'x' } }, label(1) { {a: 1}.each { raise 'x' } }
puts label(1) { {a: 1}.filter { raise 'x' } }, label(1) { {a: 1}.select { raise 'x' } }
puts label(1) { {a: 1}.filter! { raise 'x' } }, label(1) { {a: 1}.select! { raise 'x' } }
puts label(1) { 'ab'.chars { raise 'x' } }, label(1) { 'ab'.each_char { raise 'x' } }
puts label(1) { 'ab'.bytes { raise 'x' } }, label(1) { 'ab'.each_byte { raise 'x' } }
puts label(1) { 'ab'.codepoints { raise 'x' } }, label(1) { 'ab'.each_codepoint { raise 'x' } }
puts label(2) { E.new.collect { raise 'x' } }, label(2) { E.new.map { raise 'x' } }
puts label(2) { E.new.detect { raise 'x' } }, label(2) { E.new.find { raise 'x' } }
puts label(2) { E.new.filter { raise 'x' } }, label(2) { E.new.find_all { raise 'x' } }, label(2) { E.new.select { raise 'x' } }
puts label(0) { format('%d', 'x') }, label(0) { sprintf('%d', 'x') }
puts label(0) { Kernel.format('%d', 'x') }, label(0) { Kernel.sprintf('%d', 'x') }
puts label(0) { format }, label(0) { Kernel.sprintf }
p Array.instance_method(:collect) == Array.instance_method(:map), Hash.instance_method(:filter) == Hash.instance_method(:select)
p Kernel.instance_method(:format) == Kernel.instance_method(:sprintf), Kernel.method(:format) == Kernel.method(:sprintf)
p Enumerable.instance_method(:detect) == Enumerable.instance_method(:find), String.instance_method(:chars) == String.instance_method(:each_char)
a = [1]
p a.method(:collect).hash == a.method(:map).hash, a.method(:collect).arity, Kernel.method(:sprintf).arity
", @"
Array#collect
Array#map
Array#collect!
Array#map!
Array#filter
Array#select
Array#index
Array#find_index
Hash#each_pair
Hash#each
Hash#filter
Hash#select
Hash#filter!
Hash#select!
String#chars
String#each_char
String#bytes
String#each_byte
String#codepoints
String#each_codepoint
Enumerable#collect
Enumerable#map
Enumerable#detect
Enumerable#find
Enumerable#filter
Enumerable#find_all
Enumerable#select
Kernel#format
Kernel#sprintf
Kernel.format
Kernel.sprintf
Kernel#format
Kernel.sprintf
true
true
true
true
true
false
true
0
-1
");
        }

        /// <summary>
        /// An Enumerator a builtin answers without a block names the method by the name it was called by, as MRI's
        /// does: `[1].collect' is #&lt;Enumerator: [1]:collect&gt;, not :map. An alias names the method it aliases.
        /// Enumerable#find and #detect said #&lt;Enumerator: ...&gt;.
        /// </summary>
        public void Enumerator_CalledName1() {
            TestOutput(@"
require 'ruby4'
class E; include Enumerable; def each; yield 1; end; def inspect; 'e'; end; end
class A2 < Array; alias foo collect; alias bar filter; def collect!; super; end; end
S = Struct.new(:a)
[
  [1].collect, [1].map, [1].collect!, [1].map!, [1].filter, [1].select, [1].index, [1].find_index,
  {}.each_pair, {}.each, {}.filter, {}.select, {}.filter!, {}.select!,
  E.new.collect, E.new.map, E.new.detect, E.new.find, E.new.find(:none), E.new.filter, E.new.find_all, E.new.select,
  E.new.find_index, S.new(1).filter, S.new(1).select, A2.new([1]).foo, A2.new([1]).bar, A2.new([1]).collect!,
  [1].method(:collect).call, [1].send(:filter),
].each { |e| puts e.inspect }
p E.new.find.each { |x| x == 1 }, E.new.find(-> { 0 }).each { |x| x == 2 }, E.new.find_index.each { |x| x == 1 }
p [1, 2].index.each { |x| x == 2 }, [3].filter.each { |x| x > 1 }, {a: 1}.each_pair.to_a, S.new(1).filter.to_a
p [1, 2].map!.with_index { |x, i| x * i }, [3, 4].collect.with_index(1).to_a, (1..3).detect.size
", @"
#<Enumerator: [1]:collect>
#<Enumerator: [1]:map>
#<Enumerator: [1]:collect!>
#<Enumerator: [1]:map!>
#<Enumerator: [1]:filter>
#<Enumerator: [1]:select>
#<Enumerator: [1]:index>
#<Enumerator: [1]:find_index>
#<Enumerator: {}:each_pair>
#<Enumerator: {}:each>
#<Enumerator: {}:filter>
#<Enumerator: {}:select>
#<Enumerator: {}:filter!>
#<Enumerator: {}:select!>
#<Enumerator: e:collect>
#<Enumerator: e:map>
#<Enumerator: e:detect>
#<Enumerator: e:find>
#<Enumerator: e:find(:none)>
#<Enumerator: e:filter>
#<Enumerator: e:find_all>
#<Enumerator: e:select>
#<Enumerator: e:find_index>
#<Enumerator: #<struct S a=1>:filter>
#<Enumerator: #<struct S a=1>:select>
#<Enumerator: [1]:collect>
#<Enumerator: [1]:filter>
#<Enumerator: [1]:collect!>
#<Enumerator: [1]:collect>
#<Enumerator: [1]:filter>
1
0
0
1
[3]
[[:a, 1]]
[1]
[0, 2]
[[3, 1], [4, 2]]
nil
");
        }

        /// <summary>
        /// MRI gives a C function a frame when it is called as a method (rb_funcall, rb_block_call) and none when C calls it
        /// directly. Of library methods calling one another only the outermost was reported, which lost the ones a library
        /// method calls as Ruby methods: Array#map under Kernel#public_send, Hash#each under Enumerable#map. Methods of the
        /// Ruby half of the core library showed their helpers (Math.__dom__, Enumerable#__extreme_by__) and the methods
        /// they are written with (Array#select! under Array#keep_if, Enumerable#sum under Array#sum); an alias there was
        /// labelled by the method it aliases (Array#filter! as Array#select!, Enumerable#reduce as #inject); a module
        /// function called on its module was labelled as the instance method (Math#sqrt, Kernel#Integer for Kernel.Integer).
        /// </summary>
        public void Backtrace_LibraryFrames1() {
            TestOutput(@"
require 'ruby4'
# the frames of methods with an owner: the blocks and the host's frames are not what this is about
def bt; yield; rescue => e; e.backtrace.map { |l| l[/'(.*)'/, 1] }.grep(/\A[A-Z][\w:]*[#.]/).grep_v(/\AObject#/).join(' < '); end
2.times { puts bt { [1].public_send(:map) { raise 'x' } } }
puts bt { {a: 1}.map { raise 'x' } }, bt { [1].each_with_index { raise 'x' } }, bt { [1].each.with_index { raise 'x' } }
puts bt { [1, 2].min_by { raise 'x' } }, bt { [1, 2].sum { raise 'x' } }, bt { [1, 2].uniq { raise 'x' } }
puts bt { Math.sqrt(-1) }, bt { Math.sqrt('x') }, bt { Math.log(-1) }
puts bt { Kernel.Integer('zz') }, bt { Integer('zz') }, bt { Kernel.Float('zz') }, bt { Float('zz') }
puts bt { [1].filter! { raise 'x' } }, bt { [1].keep_if { raise 'x' } }, bt { [1].select! { raise 'x' } }
puts bt { {a: 1, b: 2}.reduce { raise 'x' } }, bt { {a: 1, b: 2}.inject { raise 'x' } }
puts bt { [1].collect_concat { raise 'x' } }, bt { [1].flat_map { raise 'x' } }, bt { [].each.next }
puts bt { 'ab'.each_line { raise 'x' } }, bt { 'ab'.upto('ac') { raise 'x' } }
p Array.instance_method(:filter!) == Array.instance_method(:select!), Enumerable.instance_method(:reduce) == Enumerable.instance_method(:inject)
p Enumerable.instance_method(:collect_concat) == Enumerable.instance_method(:flat_map), IO.instance_method(:each) == IO.instance_method(:each_line)
p Array.instance_method(:keep_if) == Array.instance_method(:select!), Kernel.method(:Integer).call('12'), Kernel.Float('1.5')
p [1, 2, 3].filter!(&:odd?), [1].filter!.inspect, [1, 2, 3].keep_if(&:even?), [1, 2].reduce(:+), [[1], [2]].collect_concat.to_a
", @"
Array#map < Kernel#public_send < Integer#times
Array#map < Kernel#public_send < Integer#times
Hash#each < Enumerable#map
Array#each < Enumerable#each_with_index
Array#each < Enumerator#with_index
Array#each < Enumerable#min_by
Array#sum
Array#uniq
Math.sqrt
Math.sqrt
Math.log
Kernel.Integer
Kernel#Integer
Kernel.Float
Kernel#Float
Array#filter!
Array#keep_if
Array#select!
Hash#each < Enumerable#reduce
Hash#each < Enumerable#inject
Array#each < Enumerable#collect_concat
Array#each < Enumerable#flat_map
Enumerator#next
String#each_line
String#upto
true
true
true
true
false
12
1.5
[1, 3]
""#<Enumerator: [1]:filter!>""
[2]
3
[[1], [2]]
");
        }

        /// <summary>
        /// An Errno a library method raised had no backtrace when rescued: the rescue replaces the exception with one the
        /// class's own #initialize made (SystemCallError's is Ruby), and copied the backtrace over before it had been taken.
        /// Kernel#Float's warning about a number out of range is located in &lt;internal:kernel&gt;, as MRI's (written in Ruby).
        /// </summary>
        public void Backtrace_RescuedErrno1() {
            TestOutput(@"
require 'ruby4'
# the backtrace reaches the block that called the method, above the method that rescued it
def bt; yield; rescue => e; [e.class, e.backtrace.any? { |l| l.include?('block in') }]; end
p bt { File.read('/nonexistent/x') }, bt { Dir.rmdir('/nonexistent/x') }, bt { File.unlink('/nonexistent/x') }
def f; File.stat('/nonexistent/x'); end
p bt { f }
begin; f; rescue => e; p e.backtrace.grep(/[#']f'/).size; end
def Warning.warn(message, category: nil) = print(message)
$VERBOSE = true
Float('1e400'); Float('1e400', exception: false); Float('1e400', exception: true)
$VERBOSE = false
", @"
[Errno::ENOENT, true]
[Errno::ENOENT, true]
[Errno::ENOENT, true]
[Errno::ENOENT, true]
1
<internal:kernel>:196: warning: Float 1e400 out of range
<internal:kernel>:198: warning: Float 1e400 out of range
<internal:kernel>:198: warning: Float 1e400 out of range
");
        }

        /// <summary>
        /// StringIO's iterators without a block were Enumerators over a generator (#&lt;Enumerator:
        /// #&lt;Enumerator::Generator:...&gt;:each&gt;) rather than of the method, as MRI's; under a block that
        /// raised, StringIO#each_line had two frames - the Ruby wrapper's in stringio.rb and the built-in's, named
        /// StringIO#each - where MRI's C extension has one, and IO#each_line was IO#each and IO#each_line.
        /// </summary>
        public void StringIO_IteratorNames1() {
            TestOutput(@"
require 'ruby4'
require 'stringio'
[StringIO.new(""a\nb"").each, StringIO.new('a').each_line, StringIO.new('ab').each_char, StringIO.new('ab').each_byte,
 StringIO.new('ab').each_codepoint].each { |e| puts e.inspect.sub(/0x\h+/, 'X') }
p StringIO.new(""a\nb"").each.to_a, StringIO.new(""a\nb"").each_line(chomp: true).to_a, StringIO.new('ab').each_char.size
p StringIO.instance_method(:each_line).source_location
# the frame after the method's is the block that called it, not a second one of the method
def label(i); yield; rescue => e; e.backtrace[i][/'(.*)'/, 1].sub(/ in .*/, ''); end
puts label(1) { StringIO.new('a').each_line { raise 'x' } }, label(2) { StringIO.new('a').each_line { raise 'x' } }
puts label(1) { StringIO.new('a').each_byte { raise 'x' } }, label(2) { StringIO.new('a').each_byte { raise 'x' } }
r, w = IO.pipe
w.puts 'a', 'b'
w.close
puts label(1) { r.each_line { raise 'x' } }, label(2) { r.each_line { raise 'x' } }
", @"
#<Enumerator: #<StringIO:X>:each>
#<Enumerator: #<StringIO:X>:each_line>
#<Enumerator: #<StringIO:X>:each_char>
#<Enumerator: #<StringIO:X>:each_byte>
#<Enumerator: #<StringIO:X>:each_codepoint>
[""a\n"", ""b""]
[""a"", ""b""]
nil
nil
StringIO#each_line
block
StringIO#each_byte
block
IO#each_line
block
");
        }

        /// <summary>
        /// A backtrace has no frame for String#&lt;&lt;, Array#&lt;&lt;, Array#[], Array#[]=, Hash#[] and Hash#[]= called as operators, which
        /// MRI runs inside the caller's frame (opt_ltlt, opt_aref, opt_aset), and has one for them sent, and for String#concat, Array#slice
        /// and Hash#store, named so. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_OperatorFrames1() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
rescue => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" }
end
s = ""s"".freeze
a = [].freeze
h = {}.freeze
d = Hash.new { |_, k| raise ""no #{k}"" }
p labels { s << ""x"" }
p labels { s.<<(1) }
p labels { s.concat(""x"") }
p labels { s.send(:<<, ""x"") }
p labels { a << 1 }
p labels { a[0] = 1 }
p labels { a[0, 1] = [] }
p labels { h[1] = 2 }
p labels { h.store(1, 2) }
p labels { d[:k] }
p labels { [1][:a] }
p labels { [1].slice(:a) }
p labels { a.push(1) }
p labels { [s].each { |x| x << ""y"" } }
def m(s) = s.send(:<<, ""x"")
p labels { m(s) }
", @"
[""block in <main>""]
[""block in <main>""]
[""String#concat"", ""block in <main>""]
[""String#<<"", ""block in <main>""]
[""block in <main>""]
[""block in <main>""]
[""Array#[]="", ""block in <main>""]
[""block in <main>""]
[""Hash#store"", ""block in <main>""]
[""block in <main>"", ""block in <main>""]
[""block in <main>""]
[""Array#slice"", ""block in <main>""]
[""Array#push"", ""block in <main>""]
[""block (2 levels) in <main>"", ""Array#each"", ""block in <main>""]
[""String#<<"", ""Object#m"", ""block in <main>""]
");
        }

        /// <summary>
        /// Range#each, Array#sort and a sent String#&lt;&lt; keep their frames although each calls last what yields or raises: optimized code (the
        /// ReadyToRun image, a tiered-up method) made those tail calls, and the library frame went. This test runs the Debug JIT build, where
        /// the frames were there before too; block-loop-matrix and the R2R host check the rest. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_TailCalledLibraryFrames1() {
            TestOutput(@"
require 'ruby4'
def labels(e) = e.backtrace_locations.map(&:label).take_while { |l| l != ""<main>"" }
3.times do
  begin
    (1..2).each { |i| [1].each { raise ""x"" } }
  rescue => e
    p labels(e)
  end
end
s = ""s"".freeze
begin
  s.send(:<<, ""x"")
rescue => e
  p labels(e)
end
p labels(begin; [3, 1, 2].sort { |x, y| raise ""x"" }; rescue => e; e; end)
", @"
[""block (3 levels) in <main>"", ""Array#each"", ""block (2 levels) in <main>"", ""Range#each"", ""block in <main>"", ""Integer#times""]
[""block (3 levels) in <main>"", ""Array#each"", ""block (2 levels) in <main>"", ""Range#each"", ""block in <main>"", ""Integer#times""]
[""block (3 levels) in <main>"", ""Array#each"", ""block (2 levels) in <main>"", ""Range#each"", ""block in <main>"", ""Integer#times""]
[""String#<<""]
[""block in <main>"", ""Array#sort""]
");
        }

        /// <summary>
        /// A method sent keeps its frame once the site's rule is compiled: a small library method was inlined into the rule
        /// (String#<< and Array#<< sent, Array#push), a rule's tail call left Hash#store under Kernel#public_send looking like a call
        /// public_send makes in C# (RubyStackTraceDispatchAttribute), and Comparable#between? showed the Comparable#< it calls.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_SentOperatorFrames1() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
rescue => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" }
end
s = ""s"".freeze
a = [1].freeze
h = {}.freeze
# a send site's rule is compiled after enough calls, and must still leave each method its frame
probes = [
  -> { s.send(:<<, ""x"") }, -> { s.__send__(:<<, ""x"") }, -> { s.public_send(:<<, ""x"") }, -> { a.send(:<<, 1) },
  -> { a.send(:push, 1) }, -> { a.push(1) }, -> { h.public_send(:store, 1, 2) }, -> { 1.public_send(:/, 0) },
  -> { [1].public_send(:map) { raise ""x"" } }, -> { 5.between?(nil, 9) }
]
probes.each do |probe|
  seen = []
  2000.times { v = labels(&probe); seen << v unless seen.include?(v) }
  p seen
end
", @"
[[""String#<<"", ""block in <main>""]]
[[""String#<<"", ""block in <main>""]]
[[""String#<<"", ""Kernel#public_send"", ""block in <main>""]]
[[""Array#<<"", ""block in <main>""]]
[[""Array#push"", ""block in <main>""]]
[[""Array#push"", ""block in <main>""]]
[[""Hash#store"", ""Kernel#public_send"", ""block in <main>""]]
[[""Integer#/"", ""Kernel#public_send"", ""block in <main>""]]
[[""block (2 levels) in <main>"", ""Array#map"", ""Kernel#public_send"", ""block in <main>""]]
[[""Comparable#between?"", ""block in <main>""]]
");
        }

        /// <summary>
        /// Library methods that end in a call that yields or raises keep their frame in optimized code, which made that call a tail
        /// call: Integer#upto, #downto, #times, instance_eval, instance_exec, String#%, Array#delete_if, #reject!, Enumerable#select,
        /// #reject, UnboundMethod#bind_call. Run optimized by Backtrace_OptimizedLibraryFrames1. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_TailCalledLibraryFrames2() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
rescue => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" }
end
class Each
  include Enumerable
  def each
    yield 1
  end
end
p labels { 1.upto(2) { raise ""x"" } }
p labels { 2.downto(1) { raise ""x"" } }
p labels { 1.times { raise ""x"" } }
p labels { 1.instance_eval { raise ""x"" } }
p labels { 1.instance_exec { raise ""x"" } }
p labels { ""%d"" % ""x"" }
p labels { [1].delete_if { raise ""x"" } }
p labels { [1].reject! { raise ""x"" } }
p labels { Each.new.select { raise ""x"" } }
p labels { Each.new.reject { raise ""x"" } }
p labels { String.instance_method(:<<).bind_call(""s"".freeze, ""x"") }
", @"
[""block (2 levels) in <main>"", ""Integer#upto"", ""block in <main>""]
[""block (2 levels) in <main>"", ""Integer#downto"", ""block in <main>""]
[""block (2 levels) in <main>"", ""Integer#times"", ""block in <main>""]
[""block (2 levels) in <main>"", ""BasicObject#instance_eval"", ""block in <main>""]
[""block (2 levels) in <main>"", ""BasicObject#instance_exec"", ""block in <main>""]
[""String#%"", ""block in <main>""]
[""block (2 levels) in <main>"", ""Array#delete_if"", ""block in <main>""]
[""block (2 levels) in <main>"", ""Array#reject!"", ""block in <main>""]
[""block (2 levels) in <main>"", ""Each#each"", ""Enumerable#select"", ""block in <main>""]
[""block (2 levels) in <main>"", ""Each#each"", ""Enumerable#reject"", ""block in <main>""]
[""String#<<"", ""UnboundMethod#bind_call"", ""block in <main>""]
");
        }

        /// <summary>
        /// A library class's constructor has the frame of MRI's #initialize (Range.new(1, 'a') raises in Range#initialize), named
        /// with its namespace (Encoding::Converter#initialize); the arity error of a library method called by an alias is the original
        /// method's frame (String#length), and one the prelude calls under a helper's name (File#__ir_initialize__) has none. Expected
        /// output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_ConstructorFrames1() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
rescue => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" }
end
p labels { Range.new(1, ""a"") }
p labels { Regexp.new(""["") }
p labels { Time.new(2000, 13) }
p labels { Encoding::Converter.new(""x"", ""y"") }
p labels { File.new }
class String
  alias len length
end
p labels { """".len(1) }
", @"
[""Range#initialize"", ""block in <main>""]
[""Regexp#initialize"", ""block in <main>""]
[""Time#initialize"", ""block in <main>""]
[""Encoding::Converter#initialize"", ""block in <main>""]
[""File#initialize"", ""IO.new"", ""block in <main>""]
[""String#length"", ""block in <main>""]
");
        }

        /// <summary>
        /// Method#call, #[] and #=== have the frame MRI shows between the caller and the method (MethodCallFrames for the rule,
        /// LibraryDispatcher.TryInvokeInMethodCall for the dispatcher), which also keeps a String#<< called through it; a proc of a
        /// method (to_proc, curry) and UnboundMethod#bind_call have none, as in MRI. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_MethodCallFrames1() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
rescue => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" }
end
def boom(*) = raise(""x"")
m = method(:boom)
p labels { m.call }
p labels { m.(1) }
p labels { m[1] }
p labels { m === 1 }
p labels { m.to_proc.call }
p labels { [1].each(&m) }
p labels { [1].map(&method(:boom)) }
p labels { ""s"".freeze.method(:<<).call(""x"") }
p labels { String.instance_method(:<<).bind_call(""s"".freeze, ""x"") }
p labels { Object.instance_method(:boom).bind(self).call }
p labels { m.unbind.bind_call(self) }
p labels { m.curry[1] }
def boom1(a) = raise(""x"")
s = ""s"".freeze
p labels { m.call(1) }
p labels { m.(1) }
p labels { m.() }
p labels { method(:boom1).call(1) }
p labels { s.method(:<<).call(""x"") }
p labels { s.method(:concat).call(""x"") }
s2 = ""s"".freeze
op = s2.method(:<<)
seen = []
2000.times { v = labels { op.call(""x"") }; seen << v unless seen.include?(v) }
p seen
seen = []
2000.times { v = labels { m.call(1) }; seen << v unless seen.include?(v) }
p seen
", @"
[""Object#boom"", ""Method#call"", ""block in <main>""]
[""Object#boom"", ""Method#call"", ""block in <main>""]
[""Object#boom"", ""Method#[]"", ""block in <main>""]
[""Object#boom"", ""Method#==="", ""block in <main>""]
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""Array#each"", ""block in <main>""]
[""Object#boom"", ""Array#map"", ""block in <main>""]
[""String#<<"", ""Method#call"", ""block in <main>""]
[""String#<<"", ""UnboundMethod#bind_call"", ""block in <main>""]
[""Object#boom"", ""Method#call"", ""block in <main>""]
[""Object#boom"", ""UnboundMethod#bind_call"", ""block in <main>""]
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""Method#call"", ""block in <main>""]
[""Object#boom"", ""Method#call"", ""block in <main>""]
[""Object#boom"", ""Method#call"", ""block in <main>""]
[""Object#boom1"", ""Method#call"", ""block in <main>""]
[""String#<<"", ""Method#call"", ""block in <main>""]
[""String#concat"", ""Method#call"", ""block in <main>""]
[[""String#<<"", ""Method#call"", ""block (2 levels) in <main>""]]
[[""Object#boom"", ""Method#call"", ""block (2 levels) in <main>""]]
");
        }

        // A proc of a method (Method#to_proc, &method(:x)) has no Method#call frame in MRI, whichever way it is called: with one
        // to three arguments BlockDispatcherMethod calls `call' on its own sites, which leave the frame out as the generic
        // dispatcher's splatted site does (an interop call).
        public void Backtrace_MethodProcFrames1() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
rescue => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" }
end
def boom(*) = raise(""x"")
pr = method(:boom).to_proc
p labels { pr.call(1) }
p labels { pr.call(1, 2) }
p labels { pr.call(1, 2, 3) }
p labels { pr.(1, 2, 3, 4) }
p labels { pr.yield(1, 2) }
p labels { pr[1, 2, 3] }
p labels { [[1, 2]].each(&pr) }
p labels { {a: 1}.each(&pr) }
p labels { [1].each_with_index(&pr) }
seen = []
3000.times { v = labels { pr.call(1, 2, 3) }; seen << v unless seen.include?(v) }
p seen
", @"
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""block in <main>""]
[""Object#boom"", ""Array#each"", ""block in <main>""]
[""Object#boom"", ""Hash#each"", ""block in <main>""]
[""Object#boom"", ""Array#each"", ""Enumerable#each_with_index"", ""block in <main>""]
[[""Object#boom"", ""block (2 levels) in <main>""]]
");
        }

        /// <summary>
        /// Library methods backtrace-frames-scan.rb found losing their frame in optimized code - a last call made a tail call, or a small
        /// method inlined into a compiled rule - keep it, cold and after 300 calls; Backtrace_OptimizedLibraryFrames1 runs them with
        /// tiering off too. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_TailCalledLibraryFrames3() {
            TestOutput(@"
require 'ruby4'
class Odd; end
ODD = Odd.new
def labels
  yield
  nil
rescue Exception => e
  ""#{e.class}: "" + e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
# each cold, then after 300 calls: optimized code may have made the library method's last call a tail call, or inlined it
def probe(name, &body)
  seen = [labels(&body)]
  300.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join('  |  ')}""
end
probe(""Array#max {raise}"") { [3, 1, 2].public_send(:max) { raise ""x"" } }
probe(""Array#min(odd)"") { [3, 1, 2].public_send(:min, ODD) }
probe(""Array#grep_v(odd) {raise}"") { [3, 1, 2].public_send(:grep_v, ODD) { raise ""x"" } }
probe(""Hash#merge(odd)"") { {a: 1}.public_send(:merge, ODD) }
probe(""String#capitalize(odd)"") { ""abc"".public_send(:capitalize, ODD) }
probe(""String#encode(odd)"") { ""abc"".public_send(:encode, ODD) }
probe(""String#gsub(odd) {raise}"") { ""abc"".public_send(:gsub, ODD) { raise ""x"" } }
probe(""String#partition(odd)"") { ""abc"".public_send(:partition, ODD) }
probe(""String#split {raise}"") { ""abc"".public_send(:split) { raise ""x"" } }
probe(""String#upcase(odd)"") { ""abc"".public_send(:upcase, ODD) }
probe(""Symbol#[](odd)"") { :abc.public_send(:[], ODD) }
probe(""Symbol#downcase(odd)"") { :abc.public_send(:downcase, ODD) }
probe(""Symbol#singleton_class"") { :abc.public_send(:singleton_class) }
probe(""Integer#&(odd)"") { 7.public_send(:&, ODD) }
probe(""Integer#**(odd)"") { 7.public_send(:**, ODD) }
probe(""Integer#pow(odd)"") { 7.public_send(:pow, ODD) }
probe(""Float#floor(odd)"") { 2.5.public_send(:floor, ODD) }
probe(""Range#first(odd)"") { (1..3).public_send(:first, ODD) }
probe(""Range#last(odd)"") { (1..3).public_send(:last, ODD) }
probe(""Rational#*(odd)"") { 3r.public_send(:*, ODD) }
probe(""Time#round(odd)"") { Time.at(0).utc.public_send(:round, ODD) }
probe(""File.join(odd)"") { File.join(ODD) }
", @"
Array#max {raise}: RuntimeError: block (2 levels) in <main> < Array#max < Kernel#public_send < block in <main>
Array#min(odd): TypeError: Array#min < Kernel#public_send < block in <main>
Array#grep_v(odd) {raise}: RuntimeError: block (2 levels) in <main> < Array#each < Enumerable#grep_v < Kernel#public_send < block in <main>
Hash#merge(odd): TypeError: Hash#merge < Kernel#public_send < block in <main>
String#capitalize(odd): ArgumentError: String#capitalize < Kernel#public_send < block in <main>
String#encode(odd): TypeError: String#encode < Kernel#public_send < block in <main>
String#gsub(odd) {raise}: TypeError: String#gsub < Kernel#public_send < block in <main>
String#partition(odd): TypeError: String#partition < Kernel#public_send < block in <main>
String#split {raise}: RuntimeError: block (2 levels) in <main> < String#split < Kernel#public_send < block in <main>
String#upcase(odd): ArgumentError: String#upcase < Kernel#public_send < block in <main>
Symbol#[](odd): TypeError: Symbol#[] < Kernel#public_send < block in <main>
Symbol#downcase(odd): ArgumentError: Symbol#downcase < Kernel#public_send < block in <main>
Symbol#singleton_class: TypeError: Kernel#singleton_class < Kernel#public_send < block in <main>
Integer#&(odd): TypeError: Integer#& < Kernel#public_send < block in <main>
Integer#**(odd): TypeError: Integer#** < Kernel#public_send < block in <main>
Integer#pow(odd): TypeError: Integer#pow < Kernel#public_send < block in <main>
Float#floor(odd): TypeError: Float#floor < Kernel#public_send < block in <main>
Range#first(odd): TypeError: Range#first < Kernel#public_send < block in <main>
Range#last(odd): TypeError: Range#last < Kernel#public_send < block in <main>
Rational#*(odd): TypeError: Rational#* < Kernel#public_send < block in <main>
Time#round(odd): TypeError: Time#round < Kernel#public_send < block in <main>
File.join(odd): TypeError: File.join < block in <main>
");
        }

        /// <summary>
        /// An argument a library method's binder cannot convert raises in that method's frame, as MRI's C method raises it: the
        /// backtrace starts with `Array#first', whether the call is the rule's, a send's (LibraryCallPlan), a Method#call's or a
        /// super's, cold or optimized; the prelude's set operations raise in their own frame.
        /// </summary>
        public void Backtrace_ConversionErrorFrames1() {
            TestOutput(@"
require 'ruby4'
class Odd; end
ODD = Odd.new
def labels
  yield
  nil
rescue Exception => e
  ""#{e.class}: "" + e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
# each cold, then after 300 calls
def probe(name, &body)
  seen = [labels(&body)]
  300.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join('  |  ')}""
end
probe(""Array#first(odd)"") { [3, 1, 2].first(ODD) }
probe(""send Array#first(odd)"") { [3, 1, 2].public_send(:first, ODD) }
probe(""Array#&(odd)"") { [3, 1, 2] & ODD }
probe(""Array#*(odd)"") { [3, 1, 2].public_send(:*, ODD) }
probe(""Array#drop(odd)"") { [3, 1, 2].method(:drop).call(ODD) }
probe(""Array#difference(odd)"") { [3, 1, 2].difference([1], ODD) }
probe(""Array#intersect?(odd)"") { [3, 1, 2].intersect?(ODD) }
probe(""String#center(odd)"") { ""abc"".center(ODD) }
probe(""String#[](odd)"") { ""abc"".public_send(:[], ODD) }
probe(""String#*(odd)"") { ""abc"" * ODD }
probe(""Integer#+(odd)"") { 7 + ODD }
probe(""Array#pack(odd)"") { [1].pack(ODD) }
probe(""File.join(odd)"") { File.join(ODD) }
probe(""Kernel#respond_to?(odd)"") { Object.new.respond_to?(ODD) }
class A2 < Array; def first(n) = super; end
probe(""super Array#first(odd)"") { A2.new.first(ODD) }
", @"
Array#first(odd): TypeError: Array#first < block in <main>
send Array#first(odd): TypeError: Array#first < Kernel#public_send < block in <main>
Array#&(odd): TypeError: Array#& < block in <main>
Array#*(odd): TypeError: Array#* < Kernel#public_send < block in <main>
Array#drop(odd): TypeError: Array#drop < Method#call < block in <main>
Array#difference(odd): TypeError: Array#difference < block in <main>
Array#intersect?(odd): TypeError: Array#intersect? < block in <main>
String#center(odd): TypeError: String#center < block in <main>
String#[](odd): TypeError: String#[] < Kernel#public_send < block in <main>
String#*(odd): TypeError: String#* < block in <main>
Integer#+(odd): TypeError: Integer#+ < block in <main>
Array#pack(odd): TypeError: Array#pack < block in <main>
File.join(odd): TypeError: File.join < block in <main>
Kernel#respond_to?(odd): TypeError: Kernel#respond_to? < block in <main>
super Array#first(odd): TypeError: Array#first < A2#first < block in <main>
");
        }

        /// <summary>
        /// MRI defines is_a? and kind_of? (merge! and update, / and quo, to_a and entries) with one C function, and a backtrace names
        /// its frame by the name called: Kernel#kind_of? raises `class or module required' as Kernel#kind_of?. Each name has a method
        /// of its own (SameRubyMethodAttribute), the same method to UnboundMethod#==.
        /// </summary>
        public void Backtrace_CalledNameLabels2() {
            TestOutput(@"
require 'ruby4'
class Odd; end
ODD = Odd.new
def labels
  yield
  nil
rescue Exception => e
  ""#{e.class}: "" + e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
def probe(name, &body)
  seen = [labels(&body)]
  300.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join('  |  ')}""
end
class E; include Enumerable; def each = raise(""x""); end
probe(""Kernel#kind_of?(odd)"") { Object.new.kind_of?(ODD) }
probe(""Kernel#is_a?(odd)"") { Object.new.is_a?(ODD) }
probe(""send Kernel#kind_of?(odd)"") { Object.new.public_send(:kind_of?, ODD) }
probe(""Hash#update(odd)"") { {a: 1}.update(ODD) }
probe(""Hash#merge!(odd)"") { {a: 1}.merge!(ODD) }
probe(""Rational#quo(odd)"") { 3r.quo(ODD) }
probe(""Rational#/(odd)"") { 3r.public_send(:/, ODD) }
probe(""Enumerable#entries"") { E.new.entries }
probe(""Enumerable#to_a"") { E.new.to_a }
p Kernel.instance_method(:kind_of?) == Kernel.instance_method(:is_a?), Hash.instance_method(:update) == Hash.instance_method(:merge!)
p Enumerable.instance_method(:entries) == Enumerable.instance_method(:to_a), Rational.instance_method(:quo) == Rational.instance_method(:/)
p 1.kind_of?(Integer), {a: 1}.update({b: 2}) { |*| 0 }, 3r.quo(2), (1..3).each_slice(2).entries, Hash.instance_method(:update).arity
", @"
Kernel#kind_of?(odd): TypeError: Kernel#kind_of? < block in <main>
Kernel#is_a?(odd): TypeError: Kernel#is_a? < block in <main>
send Kernel#kind_of?(odd): TypeError: Kernel#kind_of? < Kernel#public_send < block in <main>
Hash#update(odd): TypeError: Hash#update < block in <main>
Hash#merge!(odd): TypeError: Hash#merge! < block in <main>
Rational#quo(odd): TypeError: Rational#quo < block in <main>
Rational#/(odd): TypeError: Rational#/ < Kernel#public_send < block in <main>
Enumerable#entries: RuntimeError: E#each < Enumerable#entries < block in <main>
Enumerable#to_a: RuntimeError: E#each < Enumerable#to_a < block in <main>
true
true
true
true
true
{a: 1, b: 2}
(3/2)
[[1, 2], [3]]
-1
");
        }

        /// <summary>
        /// A name MRI defines as an alias of another (Array#to_s of #inspect, Integer#magnitude of #abs, Time.gm of Time.utc) is one
        /// here too: UnboundMethod#inspect and #original_name show it, and a frame - an error the method raises, a wrong number of
        /// arguments - is the original's, `Array#inspect'. Data#inspect is the method and #to_s its alias, as in MRI.
        /// </summary>
        public void Backtrace_AliasLabels1() {
            TestOutput(@"
require 'ruby4'
class Odd; end
ODD = Odd.new
def labels
  yield
  nil
rescue Exception => e
  ""#{e.class}: "" + e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
def probe(name, &body)
  seen = [labels(&body)]
  300.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join('  |  ')}""
end
class Bad; def inspect = raise(""x""); end
probe(""Array#to_s(odd)"") { [1].to_s(ODD) }
probe(""Array#to_s bad"") { [Bad.new].to_s }
probe(""Struct#to_s(odd)"") { Struct.new(:a).new(1).to_s(ODD) }
probe(""Integer#magnitude(odd)"") { 1.magnitude(ODD) }
probe(""Float#inspect(odd)"") { 1.5.inspect(ODD) }
probe(""Symbol#intern(odd)"") { :a.intern(ODD) }
probe(""Proc#inspect(odd)"") { proc {}.inspect(ODD) }
probe(""Data#to_s bad"") { Data.define(:a).new(a: Bad.new).to_s }
p Array.instance_method(:to_s), Hash.instance_method(:to_s), Data.instance_method(:to_s), Module.instance_method(:inspect)
p [[Struct, :to_s], [Symbol, :id2name], [Symbol, :intern], [Integer, :inspect], [Integer, :magnitude], [Float, :inspect],
   [Float, :magnitude], [Proc, :inspect], [Time, :iso8601], [TrueClass, :inspect], [FalseClass, :inspect], [Thread, :inspect],
   [IO, :to_i], [Encoding, :to_s]].map { |m, n| m.instance_method(n).original_name }
p Time.method(:gm).original_name, Time.method(:mktime).original_name
p [1].to_s, {a: 1}.to_s, Struct.new(:a).new(1).to_s, :a.id2name, :a.intern, 12.inspect, -1.magnitude, 1.5.inspect, -1.5.magnitude
p true.inspect, false.inspect, Encoding::UTF_8.to_s, $stdin.to_i, Time.gm(2000).iso8601, Data.define(:a).new(a: 1).to_s
", @"
Array#to_s(odd): ArgumentError: Array#inspect < block in <main>
Array#to_s bad: RuntimeError: Bad#inspect < Array#inspect < block in <main>
Struct#to_s(odd): ArgumentError: Struct#inspect < block in <main>
Integer#magnitude(odd): ArgumentError: Integer#abs < block in <main>
Float#inspect(odd): ArgumentError: Float#to_s < block in <main>
Symbol#intern(odd): ArgumentError: Symbol#to_sym < block in <main>
Proc#inspect(odd): ArgumentError: Proc#to_s < block in <main>
Data#to_s bad: RuntimeError: Bad#inspect < Data#inspect < block in <main>
#<UnboundMethod: Array#to_s(inspect)()>
#<UnboundMethod: Hash#to_s(inspect)()>
#<UnboundMethod: Data#to_s(inspect)()>
#<UnboundMethod: Module#inspect(to_s)()>
[:inspect, :to_s, :to_sym, :to_s, :abs, :to_s, :abs, :to_s, :xmlschema, :to_s, :to_s, :to_s, :fileno, :name]
:utc
:local
""[1]""
""{a: 1}""
""#<struct a=1>""
""a""
:a
""12""
1
""1.5""
1.5
""true""
""false""
""UTF-8""
0
""2000-01-01T00:00:00Z""
""#<data a=1>""
");
        }

        /// <summary>
        /// A wrong number of arguments of Class#new raises in the frame of the initialize the class has, as MRI's does:
        /// `Exception#initialize' for RuntimeError.new(1, 2), `Thread::Mutex#initialize' for Mutex.new(1), whose library defines no
        /// initialize of its own, `A#initialize' for a Ruby one; a CLR constructor's argument conversions raise in that frame too.
        /// </summary>
        public void Backtrace_ConstructorArityFrames1() {
            TestOutput(@"
require 'ruby4'
class Odd; end
ODD = Odd.new
def labels
  yield
  nil
rescue Exception => e
  ""#{e.class}: "" + e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
def probe(name, &body)
  seen = [labels(&body)]
  300.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join('  |  ')}""
end
class A; def initialize(a); end; end
class B < Exception; end
probe(""Exception.new(1, 2)"") { Exception.new(1, 2) }
probe(""RuntimeError.new(1, 2)"") { RuntimeError.new(1, 2) }
probe(""B.new(1, 2)"") { B.new(1, 2) }
probe(""KeyError.new(1, 2)"") { KeyError.new(1, 2) }
probe(""Mutex.new(1)"") { Mutex.new(1) }
probe(""Object.new(1)"") { Object.new(1) }
probe(""Hash.new(1, 2)"") { Hash.new(1, 2) }
probe(""Range.new(1)"") { Range.new(1) }
probe(""Thread::Queue.new(1, 2)"") { Thread::Queue.new(1, 2) }
probe(""Class.new(1, 2)"") { Class.new(1, 2) }
probe(""Module.new(1)"") { Module.new(1) }
probe(""Set.new(1, 2)"") { Set.new(1, 2) }
probe(""A.new"") { A.new }
probe(""Range.new(odd)"") { Range.new(1, 2, 3, 4) }
", @"
Exception.new(1, 2): ArgumentError: Exception#initialize < block in <main>
RuntimeError.new(1, 2): ArgumentError: Exception#initialize < block in <main>
B.new(1, 2): ArgumentError: Exception#initialize < block in <main>
KeyError.new(1, 2): ArgumentError: KeyError#initialize < block in <main>
Mutex.new(1): ArgumentError: Thread::Mutex#initialize < block in <main>
Object.new(1): ArgumentError: BasicObject#initialize < block in <main>
Hash.new(1, 2): ArgumentError: Hash#initialize < block in <main>
Range.new(1): ArgumentError: Range#initialize < block in <main>
Thread::Queue.new(1, 2): ArgumentError: Thread::Queue#initialize < block in <main>
Class.new(1, 2): ArgumentError: Class#initialize < block in <main>
Module.new(1): ArgumentError: Module#initialize < block in <main>
Set.new(1, 2): ArgumentError: Set#initialize < block in <main>
A.new: ArgumentError: A#initialize < block in <main>
Range.new(odd): ArgumentError: Range#initialize < block in <main>
");
        }

        /// <summary>
        /// An argument none of a library method's overloads takes (7.to_s(Object.new), whose radix is a plain int) raises in the
        /// method's frame, as a wrong number of arguments does and as MRI's C method raises it; Kernel#send and #__send__, which leave
        /// no frame, raise in the caller's.
        /// </summary>
        public void Backtrace_ResolverErrorFrames1() {
            TestOutput(@"
require 'ruby4'
def bt = yield rescue ""#{$!.class}: #{$!.message} | "" + $!.backtrace.first(2).map { _1.sub(/^.*?:\d+:in /, """") }.join("" < "")
puts bt { 7.to_s(Object.new) }, bt { 7.inspect(Object.new) }, bt { (2**70).to_s(Object.new) }, bt { 7.public_send(:to_s, Object.new) }
puts bt { 1.send(1) }, bt { 1.__send__(1) }, bt { 1.public_send(1) }, bt { 1.respond_to?(1) }
puts bt { Comparable.instance_method(1) }, bt { [1].first(""x"") }, bt { ""a"".center(1, 2) }
", @"
TypeError: no implicit conversion of Object into Integer | 'Integer#to_s' < 'block in <main>'
TypeError: no implicit conversion of Object into Integer | 'Integer#to_s' < 'block in <main>'
TypeError: no implicit conversion of Object into Integer | 'Integer#to_s' < 'block in <main>'
TypeError: no implicit conversion of Object into Integer | 'Integer#to_s' < 'Kernel#public_send'
TypeError: 1 is not a symbol nor a string | 'block in <main>' < 'Object#bt'
TypeError: 1 is not a symbol nor a string | 'block in <main>' < 'Object#bt'
TypeError: 1 is not a symbol nor a string | 'Kernel#public_send' < 'block in <main>'
TypeError: 1 is not a symbol nor a string | 'Kernel#respond_to?' < 'block in <main>'
TypeError: 1 is not a symbol nor a string | 'Module#instance_method' < 'block in <main>'
TypeError: no implicit conversion of String into Integer | 'Array#first' < 'block in <main>'
TypeError: no implicit conversion of Integer into String | 'String#center' < 'block in <main>'
");
        }

        /// <summary>
        /// Enumerable#zip and Integer#remainder raise in their own frame, as MRI's C functions do: the prelude's used to call
        /// Array#map and Numeric#remainder (an alias of it) on the way, whose frames showed.
        /// </summary>
        public void Backtrace_PreludeHelperFrames1() {
            TestOutput(@"
require 'ruby4'
class Odd; end
def l(s); yield; rescue Exception => e; puts ""#{s}: #{e.class}: #{e.message[0,60]} | #{e.backtrace_locations.map(&:label).first(3).join(' < ')}""; else puts ""#{s}: ok""; end
l(""Hash#zip"") { {a: 1}.zip(Odd.new) }
l(""Range#zip"") { (1..2).zip(Odd.new) }
l(""Struct#zip"") { Struct.new(:a).new(1).zip([1], Odd.new) }
l(""Integer#remainder"") { 7.remainder(Odd.new) }
l(""Rational#remainder"") { 3r.remainder(Odd.new) }
p({a: 1, b: 2}.reverse_each.to_a, {a: 1, b: 2}.reverse_each { |k, v| print k, v }, (1..3).zip([4, 5], 6..7), 7.remainder(-2), 3r.remainder(2), 7.remainder(2.5), -7.remainder(Float::INFINITY))
", @"
Hash#zip: TypeError: wrong argument type Odd (must respond to :each) | Enumerable#zip < block in <main> < Object#l
Range#zip: TypeError: wrong argument type Odd (must respond to :each) | Enumerable#zip < block in <main> < Object#l
Struct#zip: TypeError: wrong argument type Odd (must respond to :each) | Enumerable#zip < block in <main> < Object#l
Integer#remainder: TypeError: Odd can't be coerced into Integer | Integer#remainder < block in <main> < Object#l
Rational#remainder: TypeError: Odd can't be coerced into Rational | Numeric#remainder < block in <main> < Object#l
b2a1[[:b, 2], [:a, 1]]
{a: 1, b: 2}
[[1, 4, 6], [2, 5, 7], [3, nil, nil]]
1
(1/1)
2.0
-7
");
        }

        /// <summary>
        /// MRI defines arg, angle and phase (rect and rectangular, % and modulo, fdiv and quo, to_a and entries and
        /// deconstruct, abs and magnitude) with one C function: the same method to UnboundMethod#==, and a frame named as called -
        /// Numeric#rect(1) raises in Numeric#rect. Prelude aliases named the original; each name is now a method of its own, made
        /// the same method.
        /// </summary>
        public void Backtrace_SameMethodNames1() {
            TestOutput(@"
require 'ruby4'
class Odd; end
O = Odd.new
def l(s); r = yield; puts ""#{s}: #{r.inspect}""; rescue Exception => e; puts ""#{s}: #{e.class}: #{e.message} | #{e.backtrace_locations.map(&:label).first(1).join}""; end
[1, 2.5, 3r, -1, Complex(1, 2)].each do |x|
  %i[arg angle phase rect rectangular].each { |m| l(""#{x.class}##{m}"") { x.public_send(m) }; l(""#{x.class}##{m}(1)"") { x.public_send(m, 1) } }
end
l(""Integer#modulo"") { 7.modulo(O) }; l(""Integer#%"") { 7 % O }; l(""big modulo"") { (2**70).modulo(O) }
l(""Float#modulo"") { 2.5.modulo(O) }; l(""Float#%"") { 2.5 % O }
l(""Float#quo()"") { 2.5.quo }; l(""Float#fdiv()"") { 2.5.fdiv }
l(""Range#entries(1)"") { (1..2).entries(1) }; l(""Range#entries endless"") { (1..).entries }
l(""Struct#deconstruct(1)"") { Struct.new(:a).new(1).deconstruct(1) }
l(""Rational#magnitude(1)"") { 3r.magnitude(1) }
l(""Numeric#%()"") { Class.new(Numeric).new.public_send(:%) }
p 7.modulo(3), 2.5.modulo(2), 2.5.quo(2), (1..3).entries, Struct.new(:a).new(1).deconstruct, (-3r).magnitude, (-0.0).angle
p Integer.instance_method(:modulo) == Integer.instance_method(:%), Float.instance_method(:modulo) == Float.instance_method(:%), Float.instance_method(:quo) == Float.instance_method(:fdiv)
p Range.instance_method(:entries) == Range.instance_method(:to_a), Struct.instance_method(:deconstruct) == Struct.instance_method(:to_a), Rational.instance_method(:magnitude) == Rational.instance_method(:abs)
p Numeric.instance_method(:%) == Numeric.instance_method(:modulo), Numeric.instance_method(:angle) == Numeric.instance_method(:arg), Complex.instance_method(:rect) == Complex.instance_method(:rectangular)
", @"
Integer#arg: 0
Integer#arg(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#arg
Integer#angle: 0
Integer#angle(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#angle
Integer#phase: 0
Integer#phase(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#phase
Integer#rect: [1, 0]
Integer#rect(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rect
Integer#rectangular: [1, 0]
Integer#rectangular(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rectangular
Float#arg: 0
Float#arg(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Float#arg
Float#angle: 0
Float#angle(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Float#angle
Float#phase: 0
Float#phase(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Float#phase
Float#rect: [2.5, 0]
Float#rect(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rect
Float#rectangular: [2.5, 0]
Float#rectangular(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rectangular
Rational#arg: 0
Rational#arg(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#arg
Rational#angle: 0
Rational#angle(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#angle
Rational#phase: 0
Rational#phase(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#phase
Rational#rect: [(3/1), 0]
Rational#rect(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rect
Rational#rectangular: [(3/1), 0]
Rational#rectangular(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rectangular
Integer#arg: 3.141592653589793
Integer#arg(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#arg
Integer#angle: 3.141592653589793
Integer#angle(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#angle
Integer#phase: 3.141592653589793
Integer#phase(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#phase
Integer#rect: [-1, 0]
Integer#rect(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rect
Integer#rectangular: [-1, 0]
Integer#rectangular(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Numeric#rectangular
Complex#arg: 1.1071487177940904
Complex#arg(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Complex#arg
Complex#angle: 1.1071487177940904
Complex#angle(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Complex#angle
Complex#phase: 1.1071487177940904
Complex#phase(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Complex#phase
Complex#rect: [1, 2]
Complex#rect(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Complex#rect
Complex#rectangular: [1, 2]
Complex#rectangular(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Complex#rectangular
Integer#modulo: TypeError: Odd can't be coerced into Integer | Integer#modulo
Integer#%: TypeError: Odd can't be coerced into Integer | Integer#%
big modulo: TypeError: Odd can't be coerced into Integer | Integer#modulo
Float#modulo: TypeError: Odd can't be coerced into Float | Float#modulo
Float#%: TypeError: Odd can't be coerced into Float | Float#%
Float#quo(): ArgumentError: wrong number of arguments (given 0, expected 1) | Float#quo
Float#fdiv(): ArgumentError: wrong number of arguments (given 0, expected 1) | Float#fdiv
Range#entries(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Range#entries
Range#entries endless: RangeError: cannot convert endless range to an array | Range#entries
Struct#deconstruct(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Struct#deconstruct
Rational#magnitude(1): ArgumentError: wrong number of arguments (given 1, expected 0) | Rational#magnitude
Numeric#%(): ArgumentError: wrong number of arguments (given 0, expected 1) | Numeric#%
1
0.5
1.25
[1, 2, 3]
[1]
(3/1)
3.141592653589793
true
true
true
true
true
true
true
true
true
");
        }

        /// <summary>
        /// A library constructor raises in X#initialize's frame once the call is optimized too (Range.new(1, "a") after 3000
        /// calls): a [RubyConstructor] method is not inlined into the rule that calls it, and its last call is not a tail call.
        /// </summary>
        public void Backtrace_ConstructorFrames2() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
  :none
rescue Exception => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
# each cold, then after 3000 calls: optimized code may inline a constructor or leave a tail call
def probe(name, &body)
  seen = [labels(&body)]
  3000.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join(""  |  "")}""
end
require ""zlib""; require ""date""
probe(""Range.new"") { Range.new(1, ""a"") }
probe(""Time.new"") { Time.new(2000, 13) }
probe(""Time.new str"") { Time.new(""x"") }
probe(""Thread::Queue.new"") { Thread::Queue.new(1) }
probe(""Dir.new"") { Dir.new(""/no_such_dir_xyz"") }
probe(""Zlib::Inflate.new"") { Zlib::Inflate.new(""x"") }
probe(""Date.new"") { Date.new(2000, 13) }
probe(""Regexp.new"") { Regexp.new(""("") }
", @"
Range.new: Range#initialize < block in <main>
Time.new: Time#initialize < block in <main>
Time.new str: Time#initialize < block in <main>
Thread::Queue.new: Thread::Queue#initialize < block in <main>
Dir.new: Dir#initialize < block in <main>
Zlib::Inflate.new: Zlib::Inflate#initialize < block in <main>
Date.new: Date#initialize < block in <main>
Regexp.new: Regexp#initialize < block in <main>
");
        }

        /// <summary>
        /// Method#call sent - public_send(:call), send(:call), method(:call).call - has its frame, as in MRI: public_send's
        /// sites are interop calls, which the Method#call rule took for UnboundMethod#bind_call's and a Method's Proc's, the calls
        /// that have none. Those now say so themselves (RubyCallFlags.HidesMethodCallFrame).
        /// </summary>
        public void Backtrace_MethodCallSendFrames1() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
  :none
rescue Exception => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
# each cold, then after 3000 calls: optimized code may inline a constructor or leave a tail call
def probe(name, &body)
  seen = [labels(&body)]
  3000.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join(""  |  "")}""
end
class C; def boom(*) = raise(""x""); end
o = C.new
m = o.method(:boom)
um = C.instance_method(:boom)
probe(""public_send(:call)"") { m.public_send(:call, 1) }
probe(""send(:call)"") { m.send(:call, 1) }
probe(""__send__(:call)"") { m.__send__(:call, 1) }
probe(""method(:call).call"") { m.method(:call).call(1) }
probe(""public_send(:[])"") { m.public_send(:[], 1) }
probe(""public_send(:===)"") { m.public_send(:===, 1) }
probe(""bind_call"") { um.bind_call(o, 1) }
probe(""public_send(:bind_call)"") { um.public_send(:bind_call, o, 1) }
probe(""to_proc.call"") { m.to_proc.call(1) }
probe(""to_proc public_send(:call)"") { m.to_proc.public_send(:call, 1) }
probe(""each(&m)"") { [1].each(&m) }
", @"
public_send(:call): C#boom < Method#call < Kernel#public_send < block in <main>
send(:call): C#boom < Method#call < block in <main>
__send__(:call): C#boom < Method#call < block in <main>
method(:call).call: C#boom < Method#call < Method#call < block in <main>
public_send(:[]): C#boom < Method#[] < Kernel#public_send < block in <main>
public_send(:===): C#boom < Method#=== < Kernel#public_send < block in <main>
bind_call: C#boom < UnboundMethod#bind_call < block in <main>
public_send(:bind_call): C#boom < UnboundMethod#bind_call < Kernel#public_send < block in <main>
to_proc.call: C#boom < block in <main>
to_proc public_send(:call): C#boom < Kernel#public_send < block in <main>
each(&m): C#boom < Array#each < block in <main>
");
        }

        /// <summary>
        /// Method#call's frame with more than eight values read by the rule (m.call(1, ..., 9)), and around the rule's own
        /// wrong number of arguments: C#boom1 < Method#call, as in MRI.
        /// </summary>
        public void Backtrace_MethodCallFrames2() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
  :none
rescue Exception => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" && l !~ /\Ablock in Object#probe/ }.join("" < "")
end
# each cold, then after 3000 calls: optimized code may inline a constructor or leave a tail call
def probe(name, &body)
  seen = [labels(&body)]
  3000.times { labels(&body) }
  v = labels(&body)
  seen << v unless seen.include?(v)
  puts ""#{name}: #{seen.join(""  |  "")}""
end
class C; def boom(*) = raise(""x""); def boom1(a) = raise(""x""); end
o = C.new
m = o.method(:boom)
m1 = o.method(:boom1)
probe(""call 9"") { m.call(1, 2, 3, 4, 5, 6, 7, 8, 9) }
probe(""call 12"") { m.call(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12) }
probe(""[] 10"") { m[1, 2, 3, 4, 5, 6, 7, 8, 9, 10] }
probe(""call arity 0"") { m1.call }
probe(""call arity 2"") { m1.call(1, 2) }
probe(""[] arity"") { m1[] }
probe(""library call arity"") { [].method(:push).call; ""a"".method(:center).call }
p m.call(1, 2, 3, 4, 5, 6, 7, 8, 9) rescue p $!.message
p o.method(:inspect).call(*[]).class, [1, 2, 3, 4, 5, 6, 7, 8, 9].method(:push).call(1, 2, 3, 4, 5, 6, 7, 8, 9, 10).size
", @"
call 9: C#boom < Method#call < block in <main>
call 12: C#boom < Method#call < block in <main>
[] 10: C#boom < Method#[] < block in <main>
call arity 0: C#boom1 < Method#call < block in <main>
call arity 2: C#boom1 < Method#call < block in <main>
[] arity: C#boom1 < Method#[] < block in <main>
library call arity: String#center < Method#call < block in <main>
""x""
String
19
");
        }

        /// <summary>
        /// The library frames of the backtrace tests above, in optimized code: a whole run of this suite in one process tiers the
        /// library methods up (.NET's tiered compilation), and their optimized code made the call each ends in a tail call, which
        /// took the frame with it - Kernel#public_send's, Kernel#Integer's, Enumerator#next's, and Kernel#send's, without which a
        /// sent String#&lt;&lt; looks like the operator and loses its own. Those tests passed alone and failed in a whole run. Here they
        /// run in a process of their own with tiering off (DOTNET_TieredCompilation=0), where every method is optimized from its
        /// first call. A Debug build is not optimized, and passes either way.
        /// </summary>
        public void Backtrace_OptimizedLibraryFrames1() {
            string[] names = { "Backtrace_LibraryFrames1", "Backtrace_OperatorFrames1", "Backtrace_TailCalledLibraryFrames1",
                "Backtrace_TailCalledLibraryFrames2", "Backtrace_SentOperatorFrames1",
                "Backtrace_TailCalledLibraryFrames3", "Backtrace_MethodCallFrames1" };
            string host = Environment.ProcessPath;
            var info = new System.Diagnostics.ProcessStartInfo(host) {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // `dotnet IronRuby.Tests.dll', or the apphost
            if (System.IO.Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) {
                info.ArgumentList.Add(typeof(Tests).Assembly.Location);
            }
            foreach (string name in names) {
                info.ArgumentList.Add(name);
            }
            info.Environment["DOTNET_TieredCompilation"] = "0";
            using (var process = System.Diagnostics.Process.Start(info)) {
                var error = process.StandardError.ReadToEndAsync();
                string output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0) {
                    Console.WriteLine(output);
                    Console.WriteLine(error.Result);
                }
                Assert(process.ExitCode == 0);
            }
        }

        /// <summary>
        /// File.new and Kernel#open report the File#initialize they run below their own frame, which MRI calls as a method from
        /// rb_class_new_instance (IO.read, which opens its File directly, has none); IO.write, IO.binwrite and IO.binread are IO's, which File
        /// inherits. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_FileInitializeFrames1() {
            TestOutput(@"
require 'ruby4'
def labels
  yield
rescue SystemCallError => e
  e.backtrace_locations.map(&:label).take_while { |l| l != ""Object#labels"" }
end
p labels { File.new(""/no/such/file"") }
p labels { open(""/no/such/file"") }
p labels { File.write(""/no/such/dir/file"", """") }
p labels { IO.read(""/no/such/file"") }
p File.method(:write).owner, File.method(:binwrite).owner, File.method(:binread).owner
", @"
[""File#initialize"", ""IO.new"", ""block in <main>""]
[""File#initialize"", ""Kernel#open"", ""block in <main>""]
[""IO.write"", ""block in <main>""]
[""IO.read"", ""block in <main>""]
#<Class:IO>
#<Class:IO>
#<Class:IO>
");
        }

        /// <summary>
        /// The backtrace of an exception raised in a compiled method's ensure clause: on .NET 9 and later the exception's own trace
        /// has the method twice (the clause runs as a funclet of it), and so did the backtrace. A method that calls itself from
        /// its ensure clause, or from its body, keeps every frame. Interpreted, sync-compiled and compiled; expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void Backtrace_RaiseInEnsure1() {
            const string script = @"class A < StandardError; end
class B < StandardError; end
def bt(e)
  f = e.backtrace.map { |l| l[/:\d+:in '[^']*'/] }
  f[0..f.index { |l| l.include?(""<main>"") }].join("","")
end
def m; raise A; ensure; raise B; end
def z; raise A; ensure; Integer(""x""); end
def rec(n) = n == 0 ? m : rec(n - 1)
def blk; [1].each { begin; raise A; ensure; raise B; end }; end
def er2 = er(2)
def er(n)
  raise A if n == 0
ensure
  er(n - 1) if n > 0
end
r = 3.times.map do
  [:m, :z, :blk, :er2].map { |s| begin; send(s); rescue => e; bt(e); end } <<
    (begin; rec(2); rescue => e; bt(e); end) <<
    (begin; begin; raise A; ensure; raise B; end; rescue => e; bt(e); end)
end
r.uniq.inspect";
            const string expected = @"[["":7:in 'Object#m',:18:in 'block (2 levels) in <main>'"", "":8:in 'Kernel#Integer',:8:in 'Object#z',:18:in 'block (2 levels) in <main>'"", "":10:in 'block in Object#blk',:10:in 'Array#each',:10:in 'Object#blk',:18:in 'block (2 levels) in <main>'"", "":13:in 'Object#er',:15:in 'Object#er',:15:in 'Object#er',:11:in 'Object#er2',:18:in 'block (2 levels) in <main>'"", "":7:in 'Object#m',:9:in 'Object#rec',:9:in 'Object#rec',:9:in 'Object#rec',:19:in 'block in <main>'"", "":20:in 'block in <main>'""]]";

            foreach (int threshold in new[] { Int32.MaxValue, 1 }) {
                var engine = Ruby.CreateEngine((setup) => { setup.Options["CompilationThreshold"] = threshold; });
                AreEqual(engine.CreateScriptSourceFromString(script, "t2.rb", SourceCodeKind.File).Execute().ToString(), expected);
            }
            AreEqual(Engine.CreateScriptSourceFromString(script, "t2.rb", SourceCodeKind.File).Execute().ToString(), expected);
        }

        /// <summary>
        /// A frame running a loop the interpreter has compiled (a method called once, its loop hot) reported line 16707566, the
        /// cleared sequence point the loop starts with, in caller, caller_locations and the backtrace of an exception raised in
        /// the loop - and one rescued inside the loop lost the outermost frame. CompilationThreshold 1 compiles the loop at its
        /// second iteration and the methods at their second call. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_CompiledLoopLine1() {
            const string script = @"require 'ruby4'; def thrower = raise(ArgumentError, ""t"")
def lines(a) = a.map { |l| l[/:(\d+):in '([^']*)'/] }.join("","")
def hot
  r = []
  i = 0
  while i < 300
    i += 1
    r << lines(caller(0, 2)) if i == 299
    r << caller_locations(0, 1)[0].lineno if i == 299
    begin
      thrower if i == 298
    rescue => e
      r << lines(e.backtrace[0, 3])
    end
  end
  r
end
def nested
  a = 0
  while a < 2
    a += 1
    b = 0
    while b < 300
      b += 1
      return lines(caller(0, 2)) if a == 2 && b == 299
    end
  end
end
def uncaught
  i = 0
  while i < 300
    i += 1
    thrower if i == 299
  end
end
def call_uncaught = (begin; uncaught; rescue => e; lines(e.backtrace[0, 4]); end)
[hot, nested, call_uncaught].inspect";
            const string expected = @"[["":1:in 'Object#thrower',:11:in 'Object#hot',:37:in '<main>'"", "":8:in 'Object#hot',:37:in '<main>'"", 9], "":25:in 'Object#nested',:37:in '<main>'"", "":1:in 'Object#thrower',:33:in 'Object#uncaught',:36:in 'Object#call_uncaught',:37:in '<main>'""]";

            foreach (int threshold in new[] { Int32.MaxValue, 1 }) {
                var engine = Ruby.CreateEngine((setup) => { setup.Options["CompilationThreshold"] = threshold; });
                AreEqual(engine.CreateScriptSourceFromString(script, "t3.rb", SourceCodeKind.File).Execute().ToString(), expected);
            }
            AreEqual(Engine.CreateScriptSourceFromString(script, "t3.rb", SourceCodeKind.File).Execute().ToString(), expected);
        }

        /// <summary>
        /// The line record of a frame running a loop the interpreter compiled lets go of the frame once the loop is left: it
        /// kept the frame's locals alive after the method returned (found in review).
        /// </summary>
        public void Backtrace_CompiledLoopLineFrameReleased1() {
            const string script = @"class Big; end
def build
  big = Big.new
  $w = ObjectSpace::WeakMap.new
  $w[1] = big
  i = 0
  while i < 5000; i += 1; end
  nil
end
build
10.times { GC.start }
($w.key?(1) && !$w[1].nil?).inspect";

            foreach (int threshold in new[] { Int32.MaxValue, 1 }) {
                var engine = Ruby.CreateEngine((setup) => { setup.Options["CompilationThreshold"] = threshold; });
                AreEqual(engine.CreateScriptSourceFromString(script, "release1.rb", SourceCodeKind.File).Execute().ToString(), "false");
            }
        }

        /// <summary>
        /// A library method called at a call site past its chain of dispatchers (MegamorphicSite) has its caller's location in a
        /// backtrace: the site's entry method is dispatch, not a frame of its own. Shown, it gave the library method's frame no
        /// file and line (":0:in 'BasicObject#instance_exec'"), and Kernel#set_trace_func's :c_return, which takes its location
        /// from there, was dropped. Only interpreted code shares such a site between the receivers of many classes. Expected
        /// output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_MegamorphicSite1() {
            const string script = @"require 'ruby4'; r = 20.times.map do
  Class.new.new.instance_eval do
    instance_exec { caller_locations(0, 2) }.map { |l| [l.lineno, l.label] }
  end
end
r.uniq.inspect";
            const string expected = @"[[[3, ""block (3 levels) in <main>""], [3, ""BasicObject#instance_exec""]]]";

            foreach (int threshold in new[] { Int32.MaxValue, 1 }) {
                var engine = Ruby.CreateEngine((setup) => { setup.Options["CompilationThreshold"] = threshold; });
                AreEqual(engine.CreateScriptSourceFromString(script, "t.rb", SourceCodeKind.File).Execute().ToString(), expected);
            }
            AreEqual(Engine.CreateScriptSourceFromString(script, "t.rb", SourceCodeKind.File).Execute().ToString(), expected);
        }

        /// <summary>
        /// A library method's call plan is kept for every later call of the method, so its frame is labelled with the method's name
        /// even when the plan was made for a Method#call: it was labelled `call' ("Array#call") in every backtrace after one.
        /// </summary>
        public void Backtrace_MethodCallLibraryLabel1() {
            TestOutput(@"
def lbl = yield rescue $!.backtrace.first(2).map { |l| l[/in '(.*)'/, 1] }
m = [1, 2].method(:first)
p lbl { m.call(""x"") }
p lbl { m.(""x"") }
p lbl { [1, 2].first(""x"") }
p lbl { [3].first(:y) }
s = ""abc"".method(:center)
p lbl { s.call(:z) }
p lbl { ""q"".center(:z) }
", @"
[""Array#first"", ""Method#call""]
[""Array#first"", ""Method#call""]
[""Array#first"", ""block in <main>""]
[""Array#first"", ""block in <main>""]
[""String#center"", ""Method#call""]
[""String#center"", ""block in <main>""]
");
        }

        /// <summary>
        /// A wrong number of arguments to an argument's conversion method (`def o.to_int(x)') raises in that method's frame, at its
        /// definition, and the library method's frame (Array#first) follows it, as in MRI: the conversion rule's library label used
        /// to replace the conversion method's frame.
        /// </summary>
        public void Backtrace_ConversionArityFrame1() {
            TestOutput(@"
o = Object.new
def o.to_int(x) = 1
def o.to_str(a, b) = ""s""
def bt = yield rescue [$!.class, $!.backtrace.first(3).map { |l| l.sub(/^.*\//, '') }]
p bt { [1, 2].first(o) }
p bt { [1, 2].first(o) }
p bt { ""ab"".center(o) }
p bt { ""ab"".include?(o) }
p bt { Integer(o) }
p bt { [1].first(Object.new) }
e = ([1, 2].first(o) rescue $!); p e.backtrace.first(2).map { |l| l.sub(/^.*\//, '') }
", @"
[ArgumentError, [""Backtrace_ConversionArityFrame1.rb:3:in 'to_int'"", ""Backtrace_ConversionArityFrame1.rb:6:in 'Array#first'"", ""Backtrace_ConversionArityFrame1.rb:6:in 'block in <main>'""]]
[ArgumentError, [""Backtrace_ConversionArityFrame1.rb:3:in 'to_int'"", ""Backtrace_ConversionArityFrame1.rb:7:in 'Array#first'"", ""Backtrace_ConversionArityFrame1.rb:7:in 'block in <main>'""]]
[ArgumentError, [""Backtrace_ConversionArityFrame1.rb:3:in 'to_int'"", ""Backtrace_ConversionArityFrame1.rb:8:in 'String#center'"", ""Backtrace_ConversionArityFrame1.rb:8:in 'block in <main>'""]]
[ArgumentError, [""Backtrace_ConversionArityFrame1.rb:4:in 'to_str'"", ""Backtrace_ConversionArityFrame1.rb:9:in 'String#include?'"", ""Backtrace_ConversionArityFrame1.rb:9:in 'block in <main>'""]]
[ArgumentError, [""Backtrace_ConversionArityFrame1.rb:4:in 'to_str'"", ""Backtrace_ConversionArityFrame1.rb:10:in 'Kernel#Integer'"", ""Backtrace_ConversionArityFrame1.rb:10:in 'block in <main>'""]]
[TypeError, [""Backtrace_ConversionArityFrame1.rb:11:in 'Array#first'"", ""Backtrace_ConversionArityFrame1.rb:11:in 'block in <main>'"", ""Backtrace_ConversionArityFrame1.rb:5:in 'Object#bt'""]]
[""Backtrace_ConversionArityFrame1.rb:3:in 'to_int'"", ""Backtrace_ConversionArityFrame1.rb:12:in 'Array#first'""]
");
        }

        /// <summary>
        /// An arity error keeps the frames of the method it was raised for (Object#m; a conversion method's and its library caller's,
        /// to_int and Array#first) when an ArgumentError#initialize of the program's own makes the runtime build the exception again
        /// through ArgumentError.new: the replacement takes them with the trace (or has them in a trace formatted already, read in an
        /// ensure). The override counts its calls, so the test shows the replacement was made. Expected output is CRuby 4.0's.
        /// </summary>
        public void Backtrace_ArityFrameReplacedException1() {
            TestOutput(@"
require 'ruby4'
def m(a) = a
o = Object.new
def o.to_int(x) = 1
def labels = (yield; nil) rescue $!.backtrace_locations.first(3).map { |l| [l.lineno, l.label] }
p labels { m }
p labels { [1].first(o) }
$inits = 0
class ArgumentError
  def initialize(*a)
    $inits += 1
    super
  end
end
p labels { m }, $inits
p labels { [1].first(o) }, $inits
p labels { begin; m; ensure; $!.backtrace; end }, $inits
p labels { begin; [1].first(o); ensure; $!.backtrace; end }, $inits
", @"
[[3, ""Object#m""], [7, ""block in <main>""], [6, ""Object#labels""]]
[[5, ""to_int""], [8, ""Array#first""], [8, ""block in <main>""]]
[[3, ""Object#m""], [16, ""block in <main>""], [6, ""Object#labels""]]
1
[[5, ""to_int""], [17, ""Array#first""], [17, ""block in <main>""]]
2
[[3, ""Object#m""], [18, ""block in <main>""], [6, ""Object#labels""]]
3
[[5, ""to_int""], [19, ""Array#first""], [19, ""block in <main>""]]
4
");
        }
    }
}