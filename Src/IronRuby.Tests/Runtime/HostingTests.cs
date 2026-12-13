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
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;

using Microsoft.Scripting;
using Microsoft.Scripting.Hosting;

using IronRuby.Builtins;

namespace IronRuby.Tests {
    public partial class Tests {
        public void RubyHosting_DelegateConversions() {
            object lambda = Engine.Execute(@"lambda { |a| a + 1 }");
            var result = Engine.Operations.Invoke(lambda, 5);
            Assert((int)result == 6);

            var func = Engine.Operations.ConvertTo<Func<int, int>>(lambda);
            Assert(func(10) == 11);

            object method = Engine.Execute(@"def foo(a,b); a + b; end; method(:foo)");
            var func2 = Engine.Operations.ConvertTo<Func<int, int, int>>(method);
            Assert(func2(1, 2) == 3);

            Engine.Runtime.Globals.SetVariable("F1", typeof(Func<int, int>));
            var func3 = (Func<int, int>)Engine.Execute(@"F1.to_class.new { |a| a + 3 }");
            Assert(func3(1) == 4);

            var func4 = (Func<int, int>)Engine.Execute(@"F1.to_class.new lambda { |a| a + 4 }");
            Assert(func4(1) == 5);

            var func5 = (Func<int, int>)Engine.Execute(@"F1.to_class.new(*[lambda { |a| a + 5 }])");
            Assert(func5(1) == 6);

            AssertExceptionThrown<ArgumentException>(() => Engine.Execute(@"F1.to_class.new(*[])"));
        }

        public void RubyHosting1A() {
            ScriptScope scope = Engine.Runtime.CreateScope();
            scope.SetVariable("x", 1);
            scope.SetVariable("y", 2);

            // Reads x, y from scope via method_missing.
            // The code is instance-eval'd as a proc against the scope so both instance and 
            // singleton method definitions define a singleton method on main object.
            // Method definition on main object bound to a scope copies the method to the scope.
            Engine.Execute("def z; x + y; end", scope);
            Engine.Execute("def self.w(a); a + 1; end", scope);

            int z = scope.GetVariable<Func<int>>("z")();
            Assert(z == 3);

            int w = scope.GetVariable<Func<int, int>>("w")(1);
            Assert(w == 2);
        }

        public void RubyHosting1B() {
            ScriptScope scope = Engine.CreateScope();
            scope.SetVariable("SomeValue", 1);
            scope.SetVariable("other_value", 2);

            // Method names are unmangled for scope lookups.
            // "tmp" is defined in the top-level binding, which is associated with the scope:
            Engine.Execute("tmp = some_value + other_value", scope);
            
            // "tmp" symbol is extracted from scope's top-level binding and passed to the compiler as a compiler option
            // so that the parser treats it as a local variable.
            string tmpDefined = Engine.Execute<MutableString>("defined?(tmp)", scope).ToString();
            Assert(tmpDefined == "local-variable");

            // The code is eval'd against the existing top-level local scope created by the first execution.
            // tmp2 local is looked up dynamically:
            Engine.Execute("tmp2 = 10", scope);

            // result= is turned into a scope variable assignment in method_missing:
            Engine.Execute("self.result = tmp", scope);

            // If "scope" variable is not defined on "self" and in the DLR scope we alias it for "self":
            Engine.Execute("scope.result += tmp2", scope);

            int result = scope.GetVariable<int>("result");
            Assert(result == 13);

            // Ruby local variables are not exposed:
            Assert(scope.ContainsVariable("tmp") == false);
        }

        public void RubyHosting1C() {
            // Main singleton in a scope-unbound code doesn't define method_missing:
            AssertExceptionThrown<MemberAccessException>(
                () => Engine.Execute("class << self; remove_method(:method_missing); end")
            );
            

            // Main singleton in a scope-bound code defines method_missing:
            Engine.Execute("class << self; remove_method(:method_missing); end", Engine.CreateScope());

            var scope = Engine.CreateScope();
            Engine.Execute("self.tmp = 1", scope);
            Assert(scope.ContainsVariable("tmp"));
            
            AssertExceptionThrown<MissingMethodException>(() => Engine.Execute("self.tmp = 1"));


            // method_missing on top-level scope is defined dynamically, not at compile time:
            var compiled = Engine.CreateScriptSourceFromString("some_variable").Compile();
            scope = Engine.CreateScope();

            scope.SetVariable("some_variable", 123);
            Assert(compiled.Execute<int>(scope) == 123);
            
            // NameError: undefined local variable or method 'some_variable'
            AssertExceptionThrown<MemberAccessException>(() => compiled.Execute());

            scope.SetVariable("some_variable", "foo");
            Assert(compiled.Execute<string>(scope) == "foo");

            // we throw correct exceptions:
            scope = Engine.CreateScope();
            scope.SetVariable("bar", 1);
            AssertExceptionThrown<MissingMethodException>(() => Engine.Execute("foo 1,2,3"));
            AssertExceptionThrown<MissingMethodException>(() => Engine.Execute("foo 1,2,3", scope));
            AssertExceptionThrown<ArgumentException>(() => Engine.Execute("bar 1,2,3", scope));
            AssertExceptionThrown<ArgumentException>(() => Engine.Execute("bar *[1,2,3]", scope));
            AssertExceptionThrown<ArgumentException>(() => Engine.Execute("scope *[1,2,3]", scope));
            Assert(Engine.Execute<int>("bar *[]", scope) == 1);
        }

        public void RubyHosting1D() {
            // When executed without a scope top-level methods are defined on Object (as in MRI):
            Engine.Execute("def foo; 1; end");
            Assert(Context.ObjectClass.GetMethod("foo") != null);

            // The method is private and shouldn't be invokable via InvokeMember:
            AssertExceptionThrown<MissingMethodException>(() => Engine.Operations.InvokeMember(new object(), "foo"));

            // When executed against a scope top-level methods are defined on main singleton and also stored in the scope.
            // They are private methods of Object as well, so that instances of other classes can call them, as in MRI
            // (issue 163).
            var scope = Engine.CreateScope();
            Engine.Execute("def bar; 1; end", scope);
            Assert(Context.ObjectClass.GetMethod("bar") != null);
            Assert(Context.ObjectClass.GetMethod("bar").IsPrivate);
            Assert(scope.GetVariable<object>("bar") != null);
            
            // we can invoke the method on a scope:
            Assert((int)Engine.Operations.InvokeMember(scope, "bar") == 1);
            
            // Since the top-level of a scope finds the method in main singleton first,
            // executions against different scopes don’t step on each other:
            var scope1 = Engine.CreateScope();
            var scope2 = Engine.CreateScope();
            Engine.Execute("def foo(a,b); a + b; end", scope1);
            Engine.Execute("def foo(a,b); a - b; end", scope2);
            Assert(Engine.Execute<int>("foo(1,2)", scope1) == 3);
            Assert(Engine.Execute<int>("foo(1,2)", scope2) == -1);

            // Contrary, last one wins when executing w/o scope:
            Engine.Execute("def baz(a,b); a + b; end");
            Engine.Execute("def baz(a,b); a - b; end");
            Assert(Engine.Execute<int>("baz(1,2)") == -1);
        }

        /// <summary>
        /// missing_method on scope forwards to super class if the variable is not defined in scope;
        /// unmangled name is used if available and the mangled is not found in the scope.
        /// </summary>
        /// <summary>
        /// Code run in a host's scope defines a top-level method in main's singleton class (the scope's) and in Object (issue
        /// 163, RubyHosting1D). Top-level `alias', `undef', `public :x'/`private :x' and main.define_method acted on main's
        /// singleton class alone, so an instance of another class did not see what they did (issue 177). They act on Object
        /// as well now, and this prints what CRuby 4 prints for the same file.
        /// </summary>
        public void RubyHosting_TopLevelOps1() {
            var scope = Engine.CreateScope();
            AssertOutput(() => Engine.Execute(@"
def foo = 1
alias bar foo
def baz = 2
undef baz
def pub = 3
public :pub
def priv = 3
public :priv
private :priv
define_method(:dm) { 4 }
def src = 5
define_method(:dm2, method(:src))
define_method(:dm3, Object.instance_method(:src))
class Hosted177
  def calls = [bar, pub, dm, dm2, dm3, respond_to?(:baz, true)]
end
p Hosted177.new.calls
p [bar, pub, priv, dm, dm2, dm3]
p Object.private_method_defined?(:bar), Object.public_method_defined?(:pub), Object.private_method_defined?(:priv)
p [:dm, :dm2, :dm3].map { |m| Object.public_method_defined?(m) }
p 1.pub, 1.dm
begin; undef nope; rescue NameError => e; p e.message; end
begin; alias nope2 nope; rescue NameError => e; p e.message; end
self.instance_eval { alias ie2 foo }
p Object.private_method_defined?(:ie2), singleton_class.method_defined?(:ie2) || singleton_class.private_method_defined?(:ie2)
", scope), @"
[1, 3, 4, 5, 5, false]
[1, 3, 3, 4, 5, 5]
true
true
true
[true, true, true]
3
4
""undefined method 'nope' for class 'Object'""
""undefined method 'nope' for class 'Object'""
false
true
");
            // the host still reads the methods from the scope
            Assert(scope.GetVariable<Func<int>>("foo")() == 1);
            Assert(scope.GetVariable<Func<int>>("pub")() == 3);

            // A singleton method of main (`def self.x') is not Object's: CRuby's `alias'/`undef'/`private' of it raise
            // NameError and its define_method TypeError, and a host's scope has them act on main's singleton class alone,
            // as before.
            AssertOutput(() => Engine.Execute(@"
def self.single = 6
alias single2 single
define_method(:single3, method(:single))
private :single
p single2, single3, Object.method_defined?(:single2), Object.method_defined?(:single3), Object.private_method_defined?(:single)
undef single2
p respond_to?(:single2, true)
", scope), @"
6
6
false
false
false
false
");

            // each scope's top level still finds its own; an instance of another class finds Object's, which the last
            // scope to run made, as in CRuby
            var scope1 = Engine.CreateScope();
            var scope2 = Engine.CreateScope();
            Engine.Execute("def op = 1; alias op2 op; class Calc177; def run = op2; end", scope1);
            Engine.Execute("def op = 2; alias op2 op", scope2);
            Assert(Engine.Execute<int>("op2", scope1) == 1);
            Assert(Engine.Execute<int>("op2", scope2) == 2);
            Assert(Engine.Execute<int>("Calc177.new.run", scope1) == 2);
            Engine.Execute("undef op2", scope2);
            Assert(Engine.Execute<int>("op2", scope1) == 1);
            AssertExceptionThrown<MemberAccessException>(() => Engine.Execute("Calc177.new.run", scope1));

            // a method this scope `undef'ed that Object has again from another scope: CRuby has that one, so `alias' and
            // `public' take it rather than raising NameError for main's singleton class
            var scope3 = Engine.CreateScope();
            var scope4 = Engine.CreateScope();
            Engine.Execute("def e177 = 1; undef e177", scope3);
            Engine.Execute("def e177 = 2", scope4);
            AssertOutput(() => Engine.Execute(@"
alias e177b e177
public :e177
p Object.public_method_defined?(:e177), Object.private_method_defined?(:e177b), 1.e177
begin; private :pub, :nope; rescue NameError => e; p e.message; end
p Object.private_method_defined?(:pub)
", scope3), @"
true
true
2
""undefined method 'nope' for class 'Object'""
true
");
        }

        public void RubyHosting1E() {
            var scope = Engine.CreateScope();
            scope.SetVariable("baz", 1);
            scope.SetVariable("Baz", 2);
            scope.SetVariable("Boo", 3);

            AssertOutput(() =>
                Engine.Execute(@"
class Object
  # Deliberately written without #puts or a block: every conversion the
  # interpreter attempts on the way - #to_ary for the argument list, #to_ary to
  # destructure a block parameter - now reaches method_missing, so a
  # method_missing defined this widely and implemented with either would call
  # itself forever. MRI warns about exactly this when Object#method_missing is
  # redefined.
  def method_missing *args
    $stdout.write(args[0].to_s + ""\n"" + args[1].to_s + ""\n"" + args[2].to_s + ""\n"" + args[3].to_s + ""\n"")
  end
end

bar(baz, Baz(), boo)
", scope), @"
bar
1
2
3
");

        }

        /// <summary>
        /// method_missing on main singleton can be invoked directly.
        /// </summary>
        public void RubyHosting1F() {
            var scope = Engine.CreateScope();
            scope.SetVariable("bar", 1);

            // TODO: this should print the value of :bar
            AssertOutput(() =>
                Engine.Execute(@"
puts method_missing(:bar) rescue p $!
", scope), @"
#<NoMethodError: undefined method 'bar' for main>
");
        }

        /// <summary>
        /// A name the scope does not have goes on to the method_missing above main's, with the name and
        /// the arguments - and a call signature that counts them right, which a define_method body checks.
        /// </summary>
        public void RubyHosting1G() {
            var scope = Engine.CreateScope();
            scope.SetVariable("bar", 1);

            AssertOutput(() =>
                Engine.Execute(@"
class Object
  define_method(:method_missing) { |name, arg| $stdout.write(name.to_s + ' ' + arg.to_s + ""\n"") }
end
begin
  foo 2
  p bar
ensure
  class Object; remove_method :method_missing; end
end
", scope), @"
foo 2
1
");
        }

        public void RubyHosting2() {
            Hashtable hash = new Hashtable();
            hash.Add("foo", "bar");
            
            ScriptScope scope = Engine.CreateScope();
            scope.SetVariable("h", hash);

            AssertOutput(() => 
                Engine.Execute(@"
def h.method_missing name
  get_Item(name.to_clr_string)
end

puts h.foo
", scope), @"
bar
");
        }

        public void RubyHosting3() {
            object value;
            Engine.Execute("C = 1");

            // non-module values are not published:
            Assert(!Runtime.Globals.TryGetVariable("C", out value));

            // built-ins are not published:
            Assert(!Runtime.Globals.TryGetVariable("Object", out value));
            Assert(!Runtime.Globals.TryGetVariable("String", out value));

            // global modules and classes are published:
            Engine.Execute("class D; end");
            Assert(Runtime.Globals.TryGetVariable("D", out value));
            Assert(((RubyClass)value).Name == "D");
            
            // assignment to a constant on Object class also publishes modules and classes:
            Engine.Execute("E = Module.new");
            Assert(Runtime.Globals.TryGetVariable("E", out value));
            Assert(((RubyModule)value).Name == "E");

            bool result = Engine.RequireFile("fcntl");
            Assert(result == true);

            // built-in class:
            Assert(Context.ObjectClass.TryGetConstant(null, "String", out value) 
                && ((RubyModule)value).Restrictions == ModuleRestrictions.Builtin);

            // IronRuby specific built-in class:
            Assert(Context.ObjectClass.TryGetConstant(null, "IronRuby", out value)
                && ((RubyModule)value).Restrictions == ModuleRestrictions.NotPublished);

            // a class from standard library:
            Assert(Context.ObjectClass.TryGetConstant(null, "Fcntl", out value)
                && ((RubyModule)value).Restrictions == (ModuleRestrictions.None | ModuleRestrictions.NoUnderlyingType));

            // standard library classes are also published (whether implemented in C# or not):
            var module = Runtime.Globals.GetVariable("Fcntl");
            Assert(module is RubyModule && ((RubyModule)module).Name == "Fcntl");
        }

        public void RubyHosting4() {
            Runtime.Globals.SetVariable("foo_bar", 1);
            Engine.Execute(@"
IronRuby.globals.x = 2
IronRuby.globals.z = IronRuby.globals.x + FooBar
");
            Assert(Runtime.Globals.GetVariable<int>("z") == 3);

            dynamic scope = Engine.CreateScope();
            Engine.Execute(@"def foo; 1; end", scope);

            RubyMethod method = (RubyMethod)scope.foo;
            Assert(method.Name == "foo");

            object value = scope.foo();
            Assert((int)value == 1);
        }

        public void RubyHosting5() {
            // app-domain creation:
            Assert(Engine.RequireFile("fcntl") == true);
            Assert(Engine.Execute<bool>("Object.constants.include?(:Fcntl)") == true);
        }

        public void RubyHosting_Scopes1() {
            TestOutput(@"
engine = IronRuby.create_engine
scope = engine.create_scope
scope.x = 1
scope.y = 2
p scope.x + scope.y
", @"
3
");
        }

        public void RubyHosting_Scopes2() {
            var s = Engine.CreateScope();
            Context.ObjectClass.SetConstant("S", s);
            s.SetVariable("FooBar", 123);

            TestOutput(@"
p S.get_variable('FooBar')
p S.get_variable('foo_bar')
p S.GetVariable('FooBar')
p S.GetVariable('foo_bar')
", @"
123
123
123
123
");
        }

        public void RubyHosting_Scopes3() {
            // TODO: test other backing storages (not implemented yet):

            var variables = new Dictionary<string, object>();
            variables["x"] = 1;
            variables["y"] = 3;

            var scope = Engine.CreateScope(variables);

            string script = @"
def foo
  x + y
end
";
            Engine.Execute(script, scope);

            Assert(scope.GetVariable<int>("x") == 1);
            Assert(scope.GetVariable<int>("y") == 3);

            var foo = scope.GetVariable<Func<int>>("foo");
            Assert(foo() == 4);
        }

        public void HostingDefaultOptions1() {
            // this reports warnings that the default ErrorSink should ignore:
            Engine.Execute(@"
x = lambda { |i| }
1.times &x

a = 'ba'.gsub /b/, '1'
");

            // errors and fatal errors should trigger an exception:
            AssertExceptionThrown<SyntaxErrorException>(() => Engine.Execute("}"));
        }

        /// <summary>
        /// The call sites Time's methods make their dynamic calls through belong to the runtime
        /// that calls them. They were statics, bound to the first runtime to get there: a second
        /// one in the process saw the first one's Integer#&gt; when Time#&lt;=&gt; read the answer of
        /// the other object's #&lt;=&gt;.
        /// </summary>
        public void HostingTimeSitesPerRuntime1() {
            const string code = @"
class Other
  def <=>(o) = 5
end
Time.at(0) <=> Other.new
";
            var engine1 = Ruby.CreateEngine();
            var engine2 = Ruby.CreateEngine();
            Assert((int)engine1.Execute(code) == -1);

            engine2.Execute(@"
class Integer
  def >(o) = false
  def <(o) = true
end
");
            Assert((int)engine2.Execute(code) == 1);
            Assert((int)engine1.Execute(code) == -1);
        }

        /// <summary>
        /// -E takes "locale" besides the names of real encodings, as MRI's does; "external" and
        /// "filesystem", which Encoding.find knows, are unknown encoding names there.
        /// </summary>
        public void HostingEncodingOption1() {
            foreach (var arg in new[] { "-Eexternal", "-Efilesystem", "-Eutf-8:external", "--external-encoding=filesystem" }) {
                AssertExceptionThrown<Microsoft.Scripting.Hosting.Shell.InvalidOptionException>(() =>
                    new IronRuby.Hosting.RubyOptionsParser().Parse(new[] { arg, "-e", "1" }, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default));
            }
            new IronRuby.Hosting.RubyOptionsParser().Parse(new[] { "-Elocale:locale", "-e", "1" }, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default);
        }

        /// <summary>
        /// --help is MRI's long form of -h: it prints the usage and exits rather than naming a script. test/unit's
        /// EnvUtil.invoke_ruby runs `ruby --help` before every child Ruby it starts.
        /// </summary>
        public void HostingHelpOption1() {
            foreach (var arg in new[] { "--help", "-h" }) {
                var parser = new IronRuby.Hosting.RubyOptionsParser();
                parser.Parse(new[] { arg, "x.rb" }, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default);
                Assert(parser.CommonConsoleOptions.PrintUsage && parser.CommonConsoleOptions.Exit);
                Assert(parser.CommonConsoleOptions.FileName == null);
            }
        }

        private static LanguageSetup/*!*/ ParseRubyOptions(params string[]/*!*/ args) {
            var setup = Ruby.CreateRubySetup();
            new IronRuby.Hosting.RubyOptionsParser().Parse(args, new ScriptRuntimeSetup(), setup, PlatformAdaptationLayer.Default);
            return setup;
        }

        /// <summary>
        /// Single-letter switches cluster as in MRI's proc_options, which reads a cluster a letter at a time: -cw is
        /// -c -w, -yc is -y -c, -wr lib is -w -r lib, -W takes a digit or nothing before the rest goes on (-Wx is -W -x, -W0c is
        /// -W0 -c), and -K a letter (-cKe is -c -Ke). CRuby's TestRubyOptions#test_syntax_check, #test_warning and
        /// #test_assignment_in_conditional run them.
        /// </summary>
        public void HostingOptionClusters1() {
            var options = ParseRubyOptions("-cw", "-e", "1").Options;
            Assert((bool)options["CheckSyntaxOnly"] && (int)options["Verbosity"] == 2);

            options = ParseRubyOptions("-wr", "set", "-e", "1").Options;
            Assert((int)options["Verbosity"] == 2 && ((IList<string>)options["RequiredPaths"]).Contains("set"));

            options = ParseRubyOptions("-Wx", "-e", "1").Options;
            Assert((int)options["Verbosity"] == 2 && (bool)options["SkipToRubyShebang"]);

            options = ParseRubyOptions("-W0c", "-e", "1").Options;
            Assert((int)options["Verbosity"] == 0 && (bool)options["CheckSyntaxOnly"]);

            options = ParseRubyOptions("-W1", "-e", "1").Options;
            Assert((int)options["Verbosity"] == 1);

            options = ParseRubyOptions("-cKe", "-e", "1").Options;
            Assert((bool)options["CheckSyntaxOnly"] && ((RubyEncoding)options["DefaultEncoding"]).Name == "EUC-JP");

            // -y and -U take no argument either: `ruby -yc' says "Syntax OK", -yw parses quietly, -Uw is -U -w
            options = ParseRubyOptions("-yc", "-e", "1").Options;
            Assert((bool)options["CheckSyntaxOnly"] && !options.ContainsKey("SyntaxCheckQuiet"));
            options = ParseRubyOptions("-yw", "-e", "1").Options;
            Assert((bool)options["SyntaxCheckQuiet"] && (int)options["Verbosity"] == 2);
            options = ParseRubyOptions("-Uw", "-e", "1").Options;
            Assert((string)options["InternalEncoding"] == "UTF-8" && (int)options["Verbosity"] == 2);
        }

        /// <summary>
        /// -K under -w warns before anything runs, as MRI's process_options does (CRuby's TestRubyOptions#test_kanji);
        /// without -w, or with a -K letter that names no encoding, it does not.
        /// </summary>
        public void HostingKanjiWarning1() {
            var saved = Console.Error;
            foreach (var args in new[] { new[] { "-wKe", "-e", "1" }, new[] { "-Ke", "-e", "1" }, new[] { "-w", "-Kz", "-e", "1" } }) {
                var error = new System.IO.StringWriter();
                Console.SetError(error);
                try {
                    ParseRubyOptions(args);
                } finally {
                    Console.SetError(saved);
                }
                Assert(error.ToString() == (args[0] == "-wKe" ? "ruby: warning: -K is specified; it is for 1.8 compatibility and may cause odd behavior\n" : ""));
            }
        }

        /// <summary>
        /// A switch that needs an argument and ends the command line is reported in MRI's words ("ruby: missing argument
        /// for --enable (RuntimeError)", "no code specified for -e", "Can't chdir"), and -I, -r and -S with nothing after
        /// them are ignored, as MRI ignores them (CRuby's TestRubyOptions#test_option_missing_argument, #test_enable,
        /// #test_disable, #test_eval, #test_chdir and #test_backtrace_limit).
        /// </summary>
        public void HostingMissingOptionArgument1() {
            foreach (var option in new[] { "--enable", "--disable", "--backtrace-limit", "-E", "--encoding", "--external-encoding", "--internal-encoding", "--dump" }) {
                string message = null;
                try {
                    ParseRubyOptions("-0", option);
                } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                    message = e.Message;
                }
                Assert(message == "ruby: missing argument for " + option + " (RuntimeError)");
            }
            foreach (var pair in new[] { new[] { "-e", "ruby: no code specified for -e (RuntimeError)" }, new[] { "-C", "ruby: Can't chdir (fatal)" } }) {
                string message = null;
                try {
                    ParseRubyOptions(pair[0]);
                } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                    message = e.Message;
                }
                Assert(message == pair[1]);
            }
            foreach (var option in new[] { "-I", "-r", "-S" }) {
                ParseRubyOptions(option);
            }
        }

        /// <summary>
        /// --backtrace-limit takes a C long, -1 for no limit, as MRI's proc_options does: an empty value is a missing
        /// argument, and one that is no number or is below -1 "wrong limit for backtrace length" (CRuby's
        /// TestRubyOptions#test_backtrace_limit).
        /// </summary>
        public void HostingBacktraceLimitOption1() {
            foreach (var pair in new[] {
                new[] { "--backtrace-limit=", "ruby: missing argument for --backtrace-limit (RuntimeError)" },
                new[] { "--backtrace-limit=x", "ruby: wrong limit for backtrace length (RuntimeError)" },
                new[] { "--backtrace-limit=-2", "ruby: wrong limit for backtrace length (RuntimeError)" },
            }) {
                string message = null;
                try {
                    ParseRubyOptions(pair[0], "-e", "1");
                } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                    message = e.Message;
                }
                Assert(message == pair[1]);
            }
            Assert((long)ParseRubyOptions("--backtrace-limit=9223372036854775807", "-e", "1").Options["BacktraceLimit"] == Int64.MaxValue);
            Assert((long)ParseRubyOptions("--backtrace-limit=-1", "-e", "1").Options["BacktraceLimit"] == -1);

            // RUBYOPT's limit gives way to the command line's, as MRI reads RUBYOPT first
            string rubyopt = Environment.GetEnvironmentVariable("RUBYOPT");
            Environment.SetEnvironmentVariable("RUBYOPT", "--backtrace-limit=5");
            try {
                Assert((long)ParseRubyOptions("--backtrace-limit=1", "-e", "1").Options["BacktraceLimit"] == 1);
                Assert((long)ParseRubyOptions("-e", "1").Options["BacktraceLimit"] == 5);
            } finally {
                Environment.SetEnvironmentVariable("RUBYOPT", rubyopt);
            }
        }

        /// <summary>
        /// A limit near the top of a long caps nothing and does not overflow: `limit + 2` wrapped, and a three-frame
        /// error printed no "from" line and "... 3 levels..." (CRuby prints them all).
        /// </summary>
        public void HostingBacktraceLimitOption2() {
            foreach (long limit in new[] { Int64.MaxValue, Int64.MaxValue - 1, 1L }) {
                var engine = Ruby.CreateEngine(setup => { setup.Options["BacktraceLimit"] = limit; });
                try {
                    engine.Execute("def bl_a = raise('x')\ndef bl_b = bl_a\ndef bl_c = bl_b\ndef bl_d = bl_c\nbl_d");
                    Assert(false);
                } catch (Exception e) {
                    string report = engine.GetService<ExceptionOperations>().FormatException(e).Replace("\r\n", "\n");
                    if (limit == 1) {
                        Assert(report.Contains("'Object#bl_b'") && !report.Contains("'Object#bl_c'") && report.Contains(" levels..."));
                    } else {
                        Assert(report.Contains("'Object#bl_b'") && report.Contains("'Object#bl_d'") && !report.Contains("levels..."));
                    }
                }
            }
        }

        /// <summary>
        /// A switch RUBYOPT may not hold is refused behind -W's level and -K's letter too, as MRI's proc_options checks
        /// each letter of a cluster: RUBYOPT=-W0c is "invalid switch in RUBYOPT: -c", not a syntax check, and
        /// -W0eCODE adds no program.
        /// </summary>
        public void HostingRubyOptClusters1() {
            string rubyopt = Environment.GetEnvironmentVariable("RUBYOPT");
            try {
                foreach (var pair in new[] {
                    new[] { "-W0c", "-c" }, new[] { "-W0eputs(1)", "-e" }, new[] { "-Kuc", "-c" }, new[] { "-Wc", "-c" },
                    new[] { "-wW1x", "-x" },
                }) {
                    Environment.SetEnvironmentVariable("RUBYOPT", pair[0]);
                    string message = null;
                    try {
                        ParseRubyOptions("-e", "1");
                    } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                        message = e.Message;
                    }
                    Assert(message == "ir: invalid switch in RUBYOPT: " + pair[1] + " (RuntimeError)");
                }
                foreach (string ok in new[] { "-W0w", "-W:no-deprecated", "-Kuw", "-W1d", "-W", "-Ku" }) {
                    Environment.SetEnvironmentVariable("RUBYOPT", ok);
                    Assert(!ParseRubyOptions("-e", "1").Options.ContainsKey("CheckSyntaxOnly"));
                }
            } finally {
                Environment.SetEnvironmentVariable("RUBYOPT", rubyopt);
            }
        }

        /// <summary>
        /// --verbose is -v without the version and without -w's warning categories: $VERBOSE is true, and with neither -e
        /// nor a script the run ends there, as MRI's process_options returns before it would read the standard input. A -v
        /// after it is nothing. RUBYOPT's -w, -W and -v give way to the command line's, while --verbose and -d set $VERBOSE
        /// from either: only the first three look at MRI's opt->warning. The cases are CRuby 4.0's.
        /// </summary>
        public void HostingVerboseSwitch1() {
            // the parser forgets the LanguageSetup it was given once Parse returns
            IronRuby.Hosting.RubyConsoleOptions console = null;
            IDictionary<string, object> options = null;
            Action<string[]> parse = args => {
                var parser = new IronRuby.Hosting.RubyOptionsParser();
                var setup = Ruby.CreateRubySetup();
                parser.Parse(args, new ScriptRuntimeSetup(), setup, PlatformAdaptationLayer.Default);
                console = (IronRuby.Hosting.RubyConsoleOptions)parser.CommonConsoleOptions;
                options = setup.Options;
            };
            Func<int> verbosity = () => (int)options["Verbosity"];
            Func<bool> deprecated = () => ((List<string>)options["WarningCategoryFlags"]).Contains("deprecated");

            string rubyopt = Environment.GetEnvironmentVariable("RUBYOPT");
            try {
                Environment.SetEnvironmentVariable("RUBYOPT", null);

                parse(new[] { "--verbose" });
                Assert(console.Exit && !console.PrintVersion && console.FileName == null && verbosity() == 2);
                parse(new[] { "--verbose", "-c" });
                Assert(console.Exit && console.FileName == null);
                parse(new[] { "-v", "--verbose" });
                Assert(console.Exit && console.PrintVersion);

                parse(new[] { "--verbose", "-e", "1" });
                Assert(!console.Exit && verbosity() == 2 && !deprecated());
                parse(new[] { "--verbose", "-v", "-e", "1" });
                Assert(!console.DisplayVersion && !deprecated());
                parse(new[] { "--verbose", "-W0", "-e", "1" });
                Assert(verbosity() == 0);
                parse(new[] { "-W0", "--verbose", "-e", "1" });
                Assert(verbosity() == 2);

                foreach (var c in new[] {
                    // RUBYOPT, the command line, $VERBOSE's level
                    new { RubyOpt = "-W0", Args = new[] { "--verbose" }, Level = 0 },
                    new { RubyOpt = "--verbose", Args = new[] { "-W0" }, Level = 2 },
                    new { RubyOpt = "-W0", Args = new[] { "-d" }, Level = 0 },
                    new { RubyOpt = "-d", Args = new[] { "-W0" }, Level = 2 },
                    new { RubyOpt = "-w", Args = new[] { "-W0" }, Level = 0 },
                    new { RubyOpt = "-W1", Args = new[] { "-w" }, Level = 2 },
                    new { RubyOpt = "-W0", Args = new[] { "-v" }, Level = 2 },
                    new { RubyOpt = "-v", Args = new[] { "-W0" }, Level = 0 },
                    new { RubyOpt = "-W0 -w", Args = new string[0], Level = 2 },
                    new { RubyOpt = "--verbose -W0", Args = new string[0], Level = 0 },
                    new { RubyOpt = "-W0", Args = new[] { "-W1", "--verbose" }, Level = 2 },
                }) {
                    Environment.SetEnvironmentVariable("RUBYOPT", c.RubyOpt);
                    var args = new List<string>(c.Args);
                    args.AddRange(new[] { "-e", "1" });
                    parse(args.ToArray());
                    Assert(verbosity() == c.Level);
                }

                // RUBYOPT=--verbose with no program ends the run too
                Environment.SetEnvironmentVariable("RUBYOPT", "--verbose");
                parse(new string[0]);
                Assert(console.Exit);
            } finally {
                Environment.SetEnvironmentVariable("RUBYOPT", rubyopt);
            }
        }

        /// <summary>
        /// MRI changes directory as it reads each -C, so a second -C is relative to the first (CRuby's
        /// TestRubyOptions#test_chdir); an absolute one replaces it.
        /// </summary>
        public void HostingChdirOption1() {
            var parser = new IronRuby.Hosting.RubyOptionsParser();
            parser.Parse(new[] { "-C", "base", "-Csub", "-e", "1" }, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default);
            Assert(((IronRuby.Hosting.RubyConsoleOptions)parser.CommonConsoleOptions).ChangeDirectory == System.IO.Path.Combine("base", "sub"));

            string root = System.IO.Path.GetTempPath();
            parser = new IronRuby.Hosting.RubyOptionsParser();
            parser.Parse(new[] { "-C", "base", "-C", root, "-e", "1" }, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default);
            Assert(((IronRuby.Hosting.RubyConsoleOptions)parser.CommonConsoleOptions).ChangeDirectory == root);

            // an empty directory is refused, not combined away
            string message = null;
            try {
                new IronRuby.Hosting.RubyOptionsParser().Parse(new[] { "-C", "base", "-C", "", "-e", "1" }, new ScriptRuntimeSetup(),
                    Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default);
            } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                message = e.Message;
            }
            Assert(message == "ruby: Can't chdir (fatal)");
        }

        /// <summary>
        /// The console enters each -C's directory in turn, as MRI does as it reads the option, so the one it cannot
        /// enter is named as written: `-C base -C x' says "ruby: Can't chdir to x (fatal)", not base/x.
        /// </summary>
        public void HostingChdirOption2() {
            var parser = new IronRuby.Hosting.RubyOptionsParser();
            string root = System.IO.Path.GetTempPath();
            parser.Parse(new[] { "-C", "base", "-Csub", "-C", root, "-Cx", "-e", "1" }, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(),
                PlatformAdaptationLayer.Default);
            var options = (IronRuby.Hosting.RubyConsoleOptions)parser.CommonConsoleOptions;
            Assert(String.Join("|", options.ChangeDirectorySteps) == "base|sub|" + root + "|x");
            Assert(options.ChangeDirectory == System.IO.Path.Combine(root, "x"));

            parser = new IronRuby.Hosting.RubyOptionsParser();
            parser.Parse(new[] { "-e", "1" }, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default);
            Assert(((IronRuby.Hosting.RubyConsoleOptions)parser.CommonConsoleOptions).ChangeDirectorySteps.Count == 0);
        }

        public void Interactive1() {
            ScriptScope scope = Runtime.CreateScope();
            AssertOutput(() => Engine.CreateScriptSourceFromString("", SourceCodeKind.InteractiveCode).Execute(scope), "");
            AssertOutput(() => Engine.CreateScriptSourceFromString("x = 1 + 1", SourceCodeKind.InteractiveCode).Execute(scope), "=> 2");
        }

        public void Interactive2() {
            string s;
            Assert((s = Engine.Operations.Format(new RubyArray(new[] { 1,2,3 }))) == "[1, 2, 3]");
            
            // Format asks for #inspect, which no longer falls back to #to_s: an object that
            // defines only #to_s formats the way MRI shows it, by class and id.
            var obj = Engine.Execute(@"class C; def to_s; 'hello'; end; new; end");
            Assert((s = Engine.Operations.Format(obj)).StartsWith("#<C:0x"));

            obj = Engine.Execute(@"class C; def inspect; 'bye'; end; new; end");
            Assert((s = Engine.Operations.Format(obj)) == "bye");
            
            obj = Engine.Execute(@"class C; def inspect; [7,8,9]; end; new; end");
            Assert((s = Engine.Operations.Format(obj)) == "[7, 8, 9]");

            var scope = Engine.CreateScope();
            scope.SetVariable("ops", Engine.Operations);
            s = Engine.Execute<string>(@"ops.format({1 => 2, 3 => 4})", scope);
            Assert(s == "{1 => 2, 3 => 4}");
        }

        public void Scenario_RubyConsole1() {
            ScriptScope module = Runtime.CreateScope();
            AssertOutput(delegate() {
                Engine.CreateScriptSourceFromString("class C; def foo() puts 'foo'; end end", SourceCodeKind.InteractiveCode).Execute(module);
                Engine.CreateScriptSourceFromString("C.new.foo", SourceCodeKind.InteractiveCode).Execute(module);
            }, @"
=> :foo
foo
=> nil
");
        }
        
        public void CrossRuntime1() {
            AssertOutput(() => {
                CompilerTest(@"
engine = IronRuby.create_engine
puts engine.execute('1+1')
puts engine.execute('Integer')
engine.execute('class Integer; def + other; 123; end; end')
puts 1+1
puts engine.execute('1+1')
");
            }, @"
2
Integer@*
2
123
", OutputFlags.Match);
        }
        
        public void CrossRuntime2() {
            Engine.Execute(@"
C = IronRuby.create_engine.execute <<end
  class C
    def bar
    end
  end
  C
end
");
            // can't define a method on a foreign class:
            AssertExceptionThrown<InvalidOperationException>(() => Engine.Execute("C.send(:define_method, :foo) {}"));

            // can't open a scope of a foreign class:
            AssertExceptionThrown<InvalidOperationException>(() => Engine.Execute("class C; end"));

            // alias operates in the runtime of the class within which scope it is used:
            Engine.Execute("C.send(:alias_method, :foo, :bar); C.new.foo");
        }
        
        public void ObjectOperations1() {
            var cls = Engine.Execute(@"
class C
  def foo *a
    p a
  end
  self
end
");
            var obj = Engine.Operations.CreateInstance(cls) as RubyObject;
            Assert(obj != null && obj.ImmediateClass.Name == "C");

            obj = Engine.Operations.InvokeMember(cls, "new") as RubyObject;
            Assert(obj != null && obj.ImmediateClass.Name == "C");

            var foo = Engine.Operations.GetMember(obj, "foo") as RubyMethod;
            Assert(foo != null && foo.Name == "foo" && foo.Target == obj);

            AssertOutput(() => Engine.Operations.Invoke(foo, 1, 2), "[1, 2]");
            AssertOutput(() => Engine.Operations.InvokeMember(obj, "foo", 1, 2), "[1, 2]");

            var str = Engine.Operations.ConvertTo<string>(MutableString.CreateAscii("foo"));
            Assert(str == "foo");

            str = Engine.Operations.ConvertTo<string>(Engine.Execute<object>("class C; def to_str; 'bar'; end; new; end"));
            Assert(str == "bar");

            var b = Engine.Operations.ConvertTo<byte>(Engine.Execute<object>("class C; def to_int; 123; end; new; end"));
            Assert(b == 123);

            var lambda = Engine.Operations.ConvertTo<Func<int, int>>(Engine.Execute<object>("lambda { |x| x * 2 }"));
            Assert(lambda(10) == 20);

            Assert((int)Engine.CreateOperations().InvokeMember(null, "to_i") == 0);
        }

        public void ObjectOperations2() {
            object cls = Engine.Execute(@"
class C
  def foo *a
    p a
  end
  def self.bar
  end
  undef_method :freeze
  self
end
");
            var names = Engine.Operations.GetMemberNames(cls);
            Assert(!names.Contains("foo"));
            Assert(names.Contains("instance_variables"));
            Assert(names.Contains("bar"));

            object obj = Engine.Operations.CreateInstance(cls);
            names = Engine.Operations.GetMemberNames(obj);
            Assert(names.Contains("foo"));
            Assert(names.Contains("instance_variables"));
            Assert(!names.Contains("freeze"));
            Assert(!names.Contains("bar"));
        }

        public void CustomTypeDescriptor1() {
            object cls = Engine.Execute(@"
class C
  attr_accessor :a
  def b
  end
  def b= x
    @written = true
  end
  def c
    @written
  end
  def d= x
  end
  def e x
  end
  def e= x
  end
  def initialize
    @a = 'Hello world'
    @written = false
  end
  self
end
");
            object obj = Engine.Operations.CreateInstance(cls);
            Assert(obj != null);
            var ictd = Engine.Operations.CreateInstance(cls) as ICustomTypeDescriptor;
            Assert(ictd != null);
            Assert(ictd.GetClassName() == "C");
            var props = ictd.GetProperties();
            Assert(props.Count == 2);
            props[0].SetValue(obj, "abc");
            props[1].SetValue(obj, "abc");
            Assert((string)Engine.Operations.InvokeMember(obj, "a") == "abc");
            Assert((bool)Engine.Operations.InvokeMember(obj, "c"));
        }

        public void CustomTypeDescriptor2() {
            Context.ObjectClass.SetConstant("C", Context.GetClass(typeof(ArrayList)));
            var cls = Engine.Execute(@"
class D < C
  attr_accessor :a
  self
end
");
            var obj = Engine.Operations.CreateInstance(cls);
            Assert(obj != null);
            var ictd = Engine.Operations.CreateInstance(cls) as ICustomTypeDescriptor;
            Assert(ictd != null);
            Assert(ictd.GetClassName() == "D");
            var props = ictd.GetProperties();
            Assert(props.Count == 1);
            props[0].SetValue(obj, "abc");
            Assert(Engine.Operations.InvokeMember(obj, "a").Equals("abc"));
        }

        /// <summary>
        /// A switch MRI's proc_options does not know is "invalid option", not the name of the script: a long option named
        /// whole, a short one by its letter, escaped if it cannot be printed. A lone "-\r" (a shebang line with DOS line
        /// ends) is nothing, and -S still names its script. CRuby's TestRubyOptions#test_invalid_option and #test_debug.
        /// </summary>
        public void HostingInvalidSwitch1() {
            foreach (var pair in new[] {
                new[] { "--foobarbazqux", "--foobarbazqux" }, new[] { "-Z", "-Z" }, new[] { "-Zabc", "-Z" },
                new[] { "-\x01", "-\\x01" }, new[] { "-\rx", "-\\r" }, new[] { "--debug-", "--debug-" }, new[] { "--debugx", "--debugx" },
                new[] { "--versionx", "--versionx" }, new[] { "-wZ", "-Z" },
                new[] { "--jit=1", "--jit=1" }, new[] { "--jitx", "--jitx" }, new[] { "--yjitx", "--yjitx" }, new[] { "--yjit-", "--yjit-" },
                new[] { "--crash-reportx", "--crash-reportx" }, new[] { "--enable-", "--enable-" }, new[] { "--enablex", "--enablex" },
                new[] { "--disable-", "--disable-" },
            }) {
                string message = null;
                try {
                    ParseRubyOptions(pair[0], "-e", "1");
                } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                    message = e.Message;
                }
                Assert(message == "ruby: invalid option " + pair[1] + "  (-h will show valid options) (RuntimeError)");
            }
            Assert((string)ParseRubyOptions("-\r", "-e", "1").Options["MainFile"] == "-e");
            Assert((string)ParseRubyOptions("-e", "1", "--", "--foo").Options["MainFile"] == "-e");
            Assert((string)ParseRubyOptions("-e", "1", "x", "--foo").Options["MainFile"] == "-e");
        }

        /// <summary>
        /// An invalid switch's character is named as MRI's proc_options does: as it is when Onigmo's [[:graph:]] holds it,
        /// else as ruby_escaped_char writes it (\c? for DEL), else its code point in "\x%.2x" (lowercase, as many digits as
        /// it needs). A U+FFFD that is not on the process's command line as invalid UTF-8 is a character like any other.
        /// Messages are CRuby 4.0.10's.
        /// </summary>
        public void HostingInvalidSwitch2() {
            foreach (var pair in new[] {
                new[] { "-\x1f", "-\\x1f" }, new[] { "-\x7f", "-\\c?" }, new[] { "-\x1b", "-\\e" }, new[] { "-\u00a0", "-\\xa0" },
                new[] { "-\u0085", "-\\x85" }, new[] { "-\u2028", "-\\x2028" }, new[] { "-\U0010FFFF", "-\\x10ffff" },
                new[] { "-\u200b", "-\u200b" }, new[] { "-\ufeff", "-\ufeff" }, new[] { "-\u00e9", "-\u00e9" },
                new[] { "-\U0001F600", "-\U0001F600" }, new[] { "-\ufffd", "-\ufffd" }, new[] { "- ", "-\\x20" },
            }) {
                Assert(OptionError(pair[0], "-e", "1") == "ruby: invalid option " + pair[1] + "  (-h will show valid options) (RuntimeError)");
            }
        }

        /// <summary>
        /// --copyright prints RUBY_COPYRIGHT and ends the run. What MRI's process_options prints comes in its order: the usage
        /// alone (-h, --help, --dump=usage), else the version, -v's or --version's (which then ends the run), else
        /// --copyright's text, after -v's version. CRuby 4.0.10: `ruby -v --copyright` prints both, `ruby --version
        /// --copyright` and `ruby -v -h` one each.
        /// </summary>
        public void HostingCopyrightOption1() {
            Func<string[], IronRuby.Hosting.RubyConsoleOptions> parse = args => {
                var parser = new IronRuby.Hosting.RubyOptionsParser();
                parser.Parse(args, new ScriptRuntimeSetup(), Ruby.CreateRubySetup(), PlatformAdaptationLayer.Default);
                return (IronRuby.Hosting.RubyConsoleOptions)parser.CommonConsoleOptions;
            };
            var options = parse(new[] { "--copyright", "-e", "1" });
            Assert(options.PrintCopyright && options.PrintVersion && options.Exit && !options.DisplayVersion);
            options = parse(new[] { "--dump=c" });
            Assert(options.PrintCopyright && options.Exit);
            options = parse(new[] { "-v", "--copyright" });
            Assert(options.PrintCopyright && options.PrintVersion && options.DisplayVersion);
            options = parse(new[] { "--copyright", "--version" });
            Assert(!options.PrintCopyright && options.PrintVersion && options.Exit);
            foreach (var args in new[] { new[] { "-h", "--copyright" }, new[] { "-v", "-h" }, new[] { "--version", "--help" }, new[] { "--dump=v,u" } }) {
                options = parse(args);
                Assert(options.PrintUsage && !options.PrintVersion && !options.PrintCopyright && !options.DisplayVersion);
            }
        }

        /// <summary>
        /// MRI's JIT switches (--jit, --yjit, --zjit and their --yjit-x and --zjit-x settings) and --crash-report, whose
        /// template takes the next word too, are taken and do nothing, on the command line and in RUBYOPT; IronRuby's JIT
        /// is the CLR's. CRuby 4.0 runs the program after each.
        /// </summary>
        public void HostingIgnoredSwitches1() {
            foreach (var arg in new[] { "--jit", "--yjit", "--zjit", "--yjit-call-threshold=1", "--zjit-call-threshold=1", "--crash-report=x" }) {
                Assert((string)ParseRubyOptions(arg, "-e", "1").Options["MainFile"] == "-e");
            }
            // the x is the template, not the script
            Assert((string)ParseRubyOptions("--crash-report", "x", "-e", "1").Options["MainFile"] == "-e");

            foreach (var args in new[] { new[] { "--crash-report=", "-e", "1" }, new[] { "-e", "1", "--crash-report" } }) {
                string message = null;
                try {
                    ParseRubyOptions(args);
                } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                    message = e.Message;
                }
                Assert(message == "ruby: missing argument for --crash-report (RuntimeError)");
            }

            string rubyopt = Environment.GetEnvironmentVariable("RUBYOPT");
            try {
                foreach (var value in new[] { "--jit", "--yjit-call-threshold=1", "--crash-report=x", "--crash-report x", "--zjit" }) {
                    Environment.SetEnvironmentVariable("RUBYOPT", value);
                    Assert((string)ParseRubyOptions("-e", "1").Options["MainFile"] == "-e");
                }
                Environment.SetEnvironmentVariable("RUBYOPT", "--jit=1");
                string message = null;
                try {
                    ParseRubyOptions("-e", "1");
                } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                    message = e.Message;
                }
                Assert(message == "ruby: invalid option --jit=1  (-h will show valid options) (RuntimeError)");
            } finally {
                Environment.SetEnvironmentVariable("RUBYOPT", rubyopt);
            }
        }

        /// <summary>
        /// -0 reads at most three octal digits, and what follows them is more switches, as in MRI's proc_options (scan_oct):
        /// -0e is -0 -e, -0141e is -0141 -e. CRuby's TestRubyOptions#test_separator.
        /// </summary>
        public void HostingSeparatorCluster1() {
            var options = ParseRubyOptions("-0e", "1").Options;
            Assert((string)options["InputRecordSeparator"] == "\0" && (string)options["MainFile"] == "-e");
            options = ParseRubyOptions("-0141e", "1").Options;
            Assert((string)options["InputRecordSeparator"] == "a" && (string)options["MainFile"] == "-e");
            options = ParseRubyOptions("-00", "-e", "1").Options;
            Assert((string)options["InputRecordSeparator"] == "");
            string message = null;
            try {
                ParseRubyOptions("-01414", "-e", "1");
            } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                message = e.Message;
            }
            Assert(message == "ruby: invalid option -4  (-h will show valid options) (RuntimeError)");
        }

        /// <summary>
        /// --parser=prism and --parser=parse.y are accepted (IronRuby parses with prism either way), --parser takes the next
        /// word, and any other parser is "unknown parser", as in MRI 3.3 on. CRuby's TestRubyOptions#test_parser_flag.
        /// </summary>
        public void HostingParserOption1() {
            ParseRubyOptions("--parser=prism", "-e", "1");
            ParseRubyOptions("--parser=parse.y", "-e", "1");
            ParseRubyOptions("--parser", "prism", "-e", "1");
            foreach (var pair in new[] {
                new[] { "--parser=notreal", "ruby: unknown parser notreal (RuntimeError)" },
                new[] { "--parser", "ruby: missing argument for --parser (RuntimeError)" },
            }) {
                string message = null;
                try {
                    if (pair[0] == "--parser") {
                        ParseRubyOptions(pair[0]);
                    } else {
                        ParseRubyOptions(pair[0], "-e", "1");
                    }
                } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                    message = e.Message;
                }
                Assert(message == pair[1]);
            }
        }

        /// <summary>
        /// --debug=feature,... and --debug-feature name MRI's debugging aids, of which there is one, frozen-string-literal
        /// (or frozen_string_literal); an empty --debug= is --debug. CRuby's TestRubyOptions#test_frozen_string_literal_debug.
        /// </summary>
        public void HostingDebugFeatures1() {
            foreach (var option in new[] { "--debug=frozen-string-literal", "--debug=frozen_string_literal", "--debug-frozen-string-literal", "--debug-frozen_string_literal" }) {
                var options = ParseRubyOptions(option, "-e", "1").Options;
                Assert((bool)options["DebugFrozenStringLiteral"] && !options.ContainsKey("DebugVariable"));
            }
            Assert((bool)ParseRubyOptions("--debug=", "-e", "1").Options["DebugVariable"]);
        }

        /// <summary>
        /// -y and --yydebug (MRI's parse.y trace, which prism has not) parse the program and neither run it nor print
        /// anything, unless -c asks for "Syntax OK"; --dump=syntax is -c and --dump=yydebug -y, and a dump of MRI's own (a
        /// parse tree, instructions) is refused. CRuby's TestRubyOptions#test_dump_syntax_with_rflag and
        /// #test_dump_yydebug_with_rflag.
        /// </summary>
        public void HostingDumpOption1() {
            foreach (var args in new[] { new[] { "-y", "-e", "1" }, new[] { "--yydebug", "-e", "1" }, new[] { "--dump=yydebug", "-e", "1" }, new[] { "--dump", "y", "-e", "1" } }) {
                var options = ParseRubyOptions(args).Options;
                Assert((bool)options["CheckSyntaxOnly"] && (bool)options["SyntaxCheckQuiet"]);
            }
            foreach (var args in new[] { new[] { "-c", "-y", "-e", "1" }, new[] { "-y", "-c", "-e", "1" }, new[] { "--dump=syntax,yydebug", "-e", "1" }, new[] { "--dump=syntax", "-e", "1" } }) {
                var options = ParseRubyOptions(args).Options;
                Assert((bool)options["CheckSyntaxOnly"] && !options.ContainsKey("SyntaxCheckQuiet"));
            }
            Assert(!ParseRubyOptions("--dump=+error_tolerant", "-e", "1").Options.ContainsKey("CheckSyntaxOnly"));
            string message = null;
            try {
                ParseRubyOptions("--dump=parsetree+error_tolerant", "-e", "1");
            } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                message = e.Message;
            }
            Assert(message == "ruby: --dump=parsetree is not supported (RuntimeError)");
        }

        private static string/*!*/ OptionWarnings(params string[]/*!*/ args) {
            var saved = Console.Error;
            var error = new System.IO.StringWriter();
            Console.SetError(error);
            try {
                ParseRubyOptions(args);
            } finally {
                Console.SetError(saved);
            }
            // Console.Error.WriteLine ends a line with Environment.NewLine, "\r\n" on Windows
            return error.ToString().Replace("\r\n", "\n");
        }

        private static string OptionError(params string[]/*!*/ args) {
            try {
                ParseRubyOptions(args);
            } catch (Microsoft.Scripting.Hosting.Shell.InvalidOptionException e) {
                return e.Message;
            }
            return null;
        }

        /// <summary>
        /// --enable, --disable, --debug and --dump read their names as MRI's NAME_MATCH_P (ruby.c's name_match_p) does: a
        /// word names the first name of the list it begins, its case aside, and a '-' or '_' in it goes on from the name's
        /// next '-' or '_' (--dump's names are matched with a '-' after them, so the rest of the word after one matches
        /// anything). Words are separated by commas and white space; an empty --enable= or --dump= is a missing argument.
        /// --dump's +modifiers, with-x and without-x among them, are warned about when MRI knows none of their names.
        /// Outputs are CRuby 4.0.10's.
        /// </summary>
        public void HostingOptionNameMatch1() {
            foreach (var word in new[] { "fro", "Frozen", "FROZEN", "frozen-s-l", "f_s", "frozen_", "frozen-string-literal" }) {
                Assert(IronRuby.Hosting.RubyOptionsParser.NameMatches("frozen_string_literal", word));
            }
            foreach (var word in new[] { "fs", "frozen-literal", "frozen--string", "frozen_string_literalx", "", "-frozen" }) {
                Assert(!IronRuby.Hosting.RubyOptionsParser.NameMatches("frozen_string_literal", word));
            }
            foreach (var word in new[] { "par-se", "pars-etree", "parsetree-", "parse_tree", "PARSE", "p-t" }) {
                Assert(IronRuby.Hosting.RubyOptionsParser.NameMatches("parsetree-", word));
            }
            Assert(!IronRuby.Hosting.RubyOptionsParser.NameMatches("version-", "versionx"));

            Assert((int)ParseRubyOptions("--enable=fro", "-e", "1").Options["FrozenStringLiteral"] == 1);
            Assert((int)ParseRubyOptions("--disable=f-s-l", "-e", "1").Options["FrozenStringLiteral"] == -1);
            Assert((int)ParseRubyOptions("--enable", "gems Frozen", "-e", "1").Options["FrozenStringLiteral"] == 1);
            Assert((int)ParseRubyOptions("--enable-frozen", "-e", "1").Options["FrozenStringLiteral"] == 1);
            Assert((int)ParseRubyOptions("--enable=,frozen,", "-e", "1").Options["FrozenStringLiteral"] == 1);
            Assert((bool)ParseRubyOptions("--debug=FROZEN", "-e", "1").Options["DebugFrozenStringLiteral"]);
            Assert((bool)ParseRubyOptions("--debug=f-s-l", "-e", "1").Options["DebugFrozenStringLiteral"]);
            Assert(OptionWarnings("--debug=f-s-l x", "-e", "1") ==
                "ruby: warning: unknown argument for --debug: 'x'\nruby: warning: debug features are [frozen_string_literal].\n");
            Assert((bool)ParseRubyOptions("--dump=s", "-e", "1").Options["CheckSyntaxOnly"]);
            Assert((bool)ParseRubyOptions("--dump=Syn-x", "-e", "1").Options["CheckSyntaxOnly"]);
            Assert((bool)ParseRubyOptions("--dump", "y", "-e", "1").Options["SyntaxCheckQuiet"]);
            Assert(OptionError("--dump=par-se", "-e", "1") == "ruby: --dump=parsetree is not supported (RuntimeError)");
            Assert(OptionError("--dump=i", "-e", "1") == "ruby: --dump=insns is not supported (RuntimeError)");
            Assert(OptionError("--dump=", "-e", "1") == "ruby: missing argument for --dump (RuntimeError)");
            Assert(OptionError("--enable=", "-e", "1") == "ruby: missing argument for --enable (RuntimeError)");
            Assert(OptionError("--disable=", "-e", "1") == "ruby: missing argument for --disable (RuntimeError)");
            Assert(OptionWarnings("--dump=,", "-e", "1") == "");

            Assert(OptionWarnings("--enable=frozen,e,d,s,r,y,z,j,all", "-e", "1") == "");
            Assert(OptionWarnings("--disable=x", "-e", "1") ==
                "ruby: warning: unknown argument for --disable: 'x'\n" +
                "ruby: warning: features are [gems, error_highlight, did_you_mean, syntax_suggest, rubyopt, frozen_string_literal, yjit, zjit].\n");
            Assert(OptionWarnings("--debug=fs", "-e", "1") ==
                "ruby: warning: unknown argument for --debug: 'fs'\nruby: warning: debug features are [frozen_string_literal].\n");
            Assert(OptionWarnings("--dump=versionx", "-e", "1") == "ruby: warning: don't know how to dump 'versionx',\n" +
                "ruby: warning: but only [version, copyright, usage, help, yydebug, syntax, parsetree, insns].\n");
            Assert(OptionWarnings("--dump=s+x,-y,+comment,s+-optimize+e", "-e", "1") ==
                "ruby: warning: don't know how to dump with 'x'\nruby: warning: don't know how to dump without 'y'\n");
            Assert(OptionWarnings("--dump=s+without-x+with-y+w-e+wi-x", "-e", "1") ==
                "ruby: warning: don't know how to dump without '-x'\nruby: warning: don't know how to dump with '-y'\n" +
                "ruby: warning: don't know how to dump with '-e'\nruby: warning: don't know how to dump with '-x'\n");
            Assert(OptionWarnings("--dump=s++", "-e", "1") ==
                "ruby: warning: don't know how to dump with ''\nruby: warning: don't know how to dump with ''\n");
        }

        /// <summary>
        /// -S is a switch of the cluster, as in MRI's proc_options (-Sw is -S -w): the script, the first argument that is no
        /// switch (or the first after "--"), is looked for in RUBYPATH and PATH, a leading ~ in them being $HOME. CRuby's
        /// TestRequire#test_require_path_home_1 and _2 run it with a $HOME too long for a path, which is passed over with a warning.
        /// </summary>
        public void HostingSearchSwitch1() {
            var options = ParseRubyOptions("-Sw", "-e", "1").Options;
            Assert((int)options["Verbosity"] == 2 && (string)options["MainFile"] == "-e");

            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ir-search-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(dir);
            string name = "script.rb";
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, name), "");
            string rubyPath = Environment.GetEnvironmentVariable("RUBYPATH"), home = Environment.GetEnvironmentVariable("HOME");
            try {
                Environment.SetEnvironmentVariable("RUBYPATH", dir);
                options = ParseRubyOptions("-S", "-w", name, "arg").Options;
                // the search joins the directory and the name with a '/' (RubyUtils.CombinePaths), on Windows too
                string found = System.IO.Path.GetFileName(dir) + "/" + name;
                Assert(((string)options["MainFile"]).EndsWith(found) && (int)options["Verbosity"] == 2);
                Assert(((string[])options["Arguments"]).Length == 1);

                // a script after "--" is looked for as one before it: `ruby -S -- name` does not run ./name
                options = ParseRubyOptions("-S", "--", name, "arg").Options;
                Assert(((string)options["MainFile"]).EndsWith(found) && ((string[])options["Arguments"]).Length == 1);
                Assert((string)ParseRubyOptions("-S", "--", "-").Options["MainFile"] == "-");

                // ~ is $HOME
                Environment.SetEnvironmentVariable("HOME", dir);
                Environment.SetEnvironmentVariable("RUBYPATH", "~");
                options = ParseRubyOptions("-S", name).Options;
                Assert(((string)options["MainFile"]).EndsWith(found));

                // a directory that does not fit a path is passed over: the name is left as it is
                Environment.SetEnvironmentVariable("HOME", String.Concat(System.Linq.Enumerable.Repeat("/foo", 1024)));
                options = ParseRubyOptions("-S", name).Options;
                Assert(((string)options["MainFile"]).EndsWith(name) && !((string)options["MainFile"]).Contains(System.IO.Path.GetFileName(dir)));

                // a ~ with HOME empty is "/" (MRI's dln_find_1), not the current directory: its file of the name is not taken
                string cwd = Environment.CurrentDirectory, otherDir = dir + "-cwd";
                System.IO.Directory.CreateDirectory(otherDir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(otherDir, name), "");
                try {
                    Environment.CurrentDirectory = otherDir;
                    Environment.SetEnvironmentVariable("HOME", "");
                    Environment.SetEnvironmentVariable("RUBYPATH", "~" + System.IO.Path.PathSeparator + dir);
                    options = ParseRubyOptions("-S", name).Options;
                    Assert(((string)options["MainFile"]).EndsWith(found));
                } finally {
                    Environment.CurrentDirectory = cwd;
                    System.IO.Directory.Delete(otherDir, true);
                }
            } finally {
                Environment.SetEnvironmentVariable("RUBYPATH", rubyPath);
                Environment.SetEnvironmentVariable("HOME", home);
                System.IO.Directory.Delete(dir, true);
            }
        }

        /// <summary>
        /// -S's search: an empty element of PATH is the current directory, where the name is found as it is (CRuby 4.0:
        /// PATH=":dir" ruby -S prog.rb runs ./prog.rb, with $0 "prog.rb"), and it searches in -C's directory, which MRI has
        /// already entered (PATH="sub2" ruby -C sub -S prog.rb runs sub/sub2/prog.rb, $0 "sub2/prog.rb", and so does -S -C sub).
        /// </summary>
        public void HostingSearchSwitch2() {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ir-search-" + Guid.NewGuid().ToString("N"));
            string sub = System.IO.Path.Combine(dir, "sub"), bin = System.IO.Path.Combine(dir, "bin");
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(sub, "sub2"));
            System.IO.Directory.CreateDirectory(bin);
            string name = "prog.rb";
            foreach (string d in new[] { dir, sub, bin, System.IO.Path.Combine(sub, "sub2") }) {
                System.IO.File.WriteAllText(System.IO.Path.Combine(d, name), "");
            }
            string rubyPath = Environment.GetEnvironmentVariable("RUBYPATH"), path = Environment.GetEnvironmentVariable("PATH");
            string cwd = Environment.CurrentDirectory;
            char separator = System.IO.Path.PathSeparator;
            try {
                Environment.CurrentDirectory = dir;
                Environment.SetEnvironmentVariable("RUBYPATH", null);

                // an empty element, first, in the middle or last, is the current directory
                Environment.SetEnvironmentVariable("PATH", separator + bin);
                Assert((string)ParseRubyOptions("-S", name).Options["MainFile"] == name);
                Environment.SetEnvironmentVariable("PATH", "nothere" + separator + separator + bin);
                Assert((string)ParseRubyOptions("-S", name).Options["MainFile"] == name);
                Environment.SetEnvironmentVariable("PATH", bin + separator);
                Assert(((string)ParseRubyOptions("-S", name).Options["MainFile"]).EndsWith("bin/" + name));

                // a relative directory is one in -C's, whichever side of -S it is on
                Environment.SetEnvironmentVariable("PATH", "sub2");
                Assert((string)ParseRubyOptions("-C", "sub", "-S", name).Options["MainFile"] == "sub2/" + name);
                Assert((string)ParseRubyOptions("-S", "-C", "sub", name).Options["MainFile"] == "sub2/" + name);
                Environment.SetEnvironmentVariable("PATH", "bin");
                Assert((string)ParseRubyOptions("-S", name).Options["MainFile"] == "bin/" + name);
                Assert((string)ParseRubyOptions("-C", "sub", "-S", name).Options["MainFile"] == name);
                Environment.SetEnvironmentVariable("PATH", separator.ToString());
                Assert((string)ParseRubyOptions("-C", "sub", "-S", name).Options["MainFile"] == name);
            } finally {
                Environment.CurrentDirectory = cwd;
                Environment.SetEnvironmentVariable("RUBYPATH", rubyPath);
                Environment.SetEnvironmentVariable("PATH", path);
                System.IO.Directory.Delete(dir, true);
            }
        }

        /// <summary>
        /// The switches on the main script's #!...ruby line count as if given on the command line (MRI's moreswitches): -n,
        /// -p, -l, -a, -w, -W with its level and -d remake the options before the script is parsed, and a word that is no
        /// switch, or a -W:category, is passed over. CRuby's TestRubyOptions#test_flag_in_shebang runs `#!ruby -p`.
        /// </summary>
        public void ScriptLineSwitches1() {
            var switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!/usr/bin/env ruby -anl -W0");
            Assert((bool)switches["AutoSplit"] && (bool)switches["LoopOverInput"] && (bool)switches["ChopLines"] &&
                (int)switches["Verbosity"] == 0 && !switches.ContainsKey("PrintEachLine"));
            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -p -d");
            Assert((bool)switches["PrintEachLine"] && (bool)switches["LoopOverInput"] && (bool)switches["DebugVariable"] &&
                (int)switches["Verbosity"] == 2);
            Assert(IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!/bin/sh -e").Count == 0);
            Assert(IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches(null).Count == 0);
            // -K takes the letter after it, and the cluster goes on: -Kun is -Ku -n
            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -Kun -s -w");
            Assert(switches.Count == 3 && (int)switches["Verbosity"] == 2 && (bool)switches["LoopOverInput"] &&
                switches["DefaultEncoding"] == IronRuby.Builtins.RubyEncoding.UTF8);
            // -W:category is no level, and the next word is read as usual
            Assert(IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!/usr/bin/env ruby -W:no-deprecated").Count == 0);
            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!/usr/bin/env ruby -W:performance -l");
            Assert(switches.Count == 1 && (bool)switches["ChopLines"]);

            Context.ApplyScriptLineSwitches(new System.Collections.Generic.Dictionary<string, object> {
                { "ChopLines", true }, { "AutoSplit", true }, { "DebugVariable", true }
            });
            Assert(Context.RubyOptions.ChopLines && Context.RubyOptions.AutoSplit && !Context.RubyOptions.LoopOverInput);
            TestOutput(@"p [$-l, $-a, $-p, $DEBUG, $-d]", @"[true, true, false, true, true]");
        }

        /// <summary>
        /// A #! line's -v sets $VERBOSE (the version is not printed then), and its -K the encoding the script is read in
        /// and, when the command line named none, Encoding.default_external; the letter after -K is taken whatever it is
        /// (-Kxw is -w). The script is read in the external encoding's name, the command line's -E when it had one, as
        /// MRI's prism_script_shebang_callback does, and a -K on the command line wins. Results are CRuby 4.0.10's.
        /// </summary>
        public void ScriptLineSwitches2() {
            var switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -v");
            Assert(switches.Count == 1 && (int)switches["Verbosity"] == 2);
            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -W0 -vw");
            Assert(switches.Count == 1 && (int)switches["Verbosity"] == 2);
            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -Kxw");
            Assert(switches.Count == 1 && (int)switches["Verbosity"] == 2);
            Assert(IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -K").Count == 0);
            foreach (var pair in new[] { Tuple.Create("e", IronRuby.Builtins.RubyEncoding.EUCJP), Tuple.Create("S", IronRuby.Builtins.RubyEncoding.SJIS),
                Tuple.Create("n", IronRuby.Builtins.RubyEncoding.Binary), Tuple.Create("A", IronRuby.Builtins.RubyEncoding.Binary) }) {
                switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -K" + pair.Item1);
                Assert(switches.Count == 1 && switches["DefaultEncoding"] == pair.Item2);
            }

            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -Ke");
            IronRuby.Hosting.RubyCommandLine.ApplyScriptLineKCode(Context, Context.RubyOptions, switches);
            Assert(switches["DefaultEncoding"] == IronRuby.Builtins.RubyEncoding.EUCJP &&
                Context.DefaultExternalEncoding == IronRuby.Builtins.RubyEncoding.EUCJP);

            // -E on the command line: the script is read as its encoding, which stays the default external
            var options = new IronRuby.Runtime.RubyOptions(new System.Collections.Generic.Dictionary<string, object> { { "ExternalEncoding", "ISO-8859-1" } });
            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -Ks");
            Context.DefaultExternalEncoding = IronRuby.Builtins.RubyEncoding.UTF8;
            IronRuby.Hosting.RubyCommandLine.ApplyScriptLineKCode(Context, options, switches);
            Assert(((IronRuby.Builtins.RubyEncoding)switches["DefaultEncoding"]).Name == "ISO-8859-1" &&
                Context.DefaultExternalEncoding == IronRuby.Builtins.RubyEncoding.UTF8);

            // -K on the command line: the #! line's is passed over
            options = new IronRuby.Runtime.RubyOptions(new System.Collections.Generic.Dictionary<string, object> { { "DefaultEncoding", IronRuby.Builtins.RubyEncoding.UTF8 } });
            switches = IronRuby.Hosting.RubyCommandLine.ScriptLineSwitches("#!ruby -Ke");
            IronRuby.Hosting.RubyCommandLine.ApplyScriptLineKCode(Context, options, switches);
            Assert(switches.Count == 0 && Context.DefaultExternalEncoding == IronRuby.Builtins.RubyEncoding.UTF8);
        }

        /// <summary>
        /// -W:name for a category Ruby does not have warns, under the $VERBOSE of the switches before it, as MRI's rb_warn in
        /// ruby.c does (CRuby's TestRubyOptions#test_warning and #test_rubyopt); -W:no-name names the category without "no-".
        /// </summary>
        public void HostingUnknownWarningCategory1() {
            var saved = Console.Error;
            foreach (var args in new[] { new[] { "-W:qux", "-e", "1" }, new[] { "-W:no-qux", "-e", "1" }, new[] { "-W0", "-W:qux", "-e", "1" },
                new[] { "-W:qux", "-W0", "-e", "1" }, new[] { "-W:qux,deprecated", "-e", "1" }, new[] { "-W:deprecated", "-e", "1" } }) {
                var error = new System.IO.StringWriter();
                Console.SetError(error);
                try {
                    ParseRubyOptions(args);
                } finally {
                    Console.SetError(saved);
                }
                string expected = (args[0] == "-W0" || args[0] == "-W:deprecated") ? "" :
                    "ruby: warning: unknown warning category: '" + (args[0] == "-W:qux,deprecated" ? "qux,deprecated" : "qux") + "'\n";
                Assert(error.ToString() == expected, String.Join(" ", args) + ": " + error.ToString());
            }
        }

        /// <summary>
        /// A program read from stdin (`ruby - args`) has its #!...ruby line's switches taken as a script file's are, -s among
        /// them (CRuby's TestRubyOptions#test_sflag): the line is the program's first, if it is a #! line that names ruby.
        /// </summary>
        public void StdinShebang1() {
            Func<string, string> shebang = s => {
                byte[] bytes = System.Text.Encoding.Latin1.GetBytes(s);
                return IronRuby.Hosting.RubyCommandLine.StdinShebang(bytes, bytes.Length);
            };
            Assert(shebang("#!ruby -s\np $abc\n") == "#!ruby -s");
            Assert(shebang("#!/usr/bin/env ruby -w\r\nx") == "#!/usr/bin/env ruby -w");
            Assert(shebang("#!ruby -s") == "#!ruby -s");
            Assert(shebang("#!/bin/sh\np 1\n") == null);
            Assert(shebang("p 1\n#!ruby -s\n") == null);
            Assert(shebang("#") == null);
        }

        /// <summary>
        /// A #! line's -s counts before a switch that takes the rest of the word (`#!ruby -si.bak`, `-sKu`) as alone or among
        /// flags, and an "s" inside such a switch's argument (`-i.bs`, `-xs`, `-W:s`) is no -s; checked with CRuby 4.0, which
        /// sets $foo from `-foo=bar` for each of the first and leaves it in ARGV for the others.
        /// </summary>
        public void ShebangScriptSwitches1() {
            foreach (string sw in new[] { "-s", "-ws", "-si.bak", "-lsi", "-Kus", "-sKu", "-W1s", "-Ws" }) {
                Assert(IronRuby.Hosting.RubyCommandLine.ShebangHasScriptSwitches("#!/usr/bin/ruby " + sw), sw);
            }
            foreach (string sw in new[] { "-w", "-i.bs", "-xs", "-W:deprecated", "-Ks", "-pi" }) {
                Assert(!IronRuby.Hosting.RubyCommandLine.ShebangHasScriptSwitches("#!/usr/bin/ruby " + sw), sw);
            }
        }

        /// <summary>
        /// A feature --enable or --disable sets on the command line keeps that setting over RUBYOPT's (MRI's FEATURE_SET_RESTORE
        /// in process_options), --enable=all and --disable=all included; one the command line does not name takes RUBYOPT's
        /// (CRuby's TestRubyOptions#test_frozen_string_literal).
        /// </summary>
        public void HostingRubyOptFeatures1() {
            string rubyopt = Environment.GetEnvironmentVariable("RUBYOPT");
            Func<string, string[], object> frozen = (env, args) => {
                Environment.SetEnvironmentVariable("RUBYOPT", env);
                object value;
                return ParseRubyOptions(args).Options.TryGetValue("FrozenStringLiteral", out value) ? value : null;
            };
            try {
                Assert((int)frozen("--enable=frozen-string-literal", new[] { "--disable=frozen-string-literal", "-e", "1" }) == -1);
                Assert((int)frozen("--disable=frozen-string-literal", new[] { "--enable=frozen_string_literal", "-e", "1" }) == 1);
                Assert((int)frozen("--enable=frozen-string-literal", new[] { "-e", "1" }) == 1);
                Assert((int)frozen("--enable=all", new[] { "--disable=frozen-string-literal", "-e", "1" }) == -1);
                Assert((int)frozen("--disable=all", new[] { "--enable=frozen-string-literal", "-e", "1" }) == 1);
            } finally {
                Environment.SetEnvironmentVariable("RUBYOPT", rubyopt);
            }
        }
    }
}
