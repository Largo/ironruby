/* ****************************************************************************
 *
 * The generic body's half of a resume in the interpreter (IR_JIT_RESUME_INTERP, Runtime/Jit/JitResumeInterp.cs): each
 * test defines methods with the switch on, calls them once as they are, then runs the rest of a call from the start of
 * one of their statements with the locals given - what a typed body that gave up there will hand over - and compares
 * what that prints and answers with what the code from that statement on does with those locals.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using IronRuby.Runtime.Jit;

namespace IronRuby.Tests {
    public partial class Tests {
        private static RubyMethodInfo ResumeMethod(RubyModule/*!*/ module, string/*!*/ name) {
            return (RubyMethodInfo)module.ResolveMethod(name, VisibilityContext.AllVisible).Info;
        }

        /// <summary>The resume point of <paramref name="statement"/> in the method's generic body, or null.</summary>
        private static ResumePoint ResumePointOf(RubyMethodInfo/*!*/ method, Node/*!*/ statement) {
            var table = JitResumeInterp.FindTable(method.GetSyntaxTree());
            return (table != null) ? table.Find(statement) : null;
        }

        /// <summary>Runs the rest of a call of <paramref name="method"/> from <paramref name="statement"/>; locals as name, value pairs.</summary>
        private static object ResumeAt(RubyMethodInfo/*!*/ method, Node/*!*/ statement, object self, object[]/*!*/ arguments, params object[] locals) {
            var point = ResumePointOf(method, statement);
            if (point == null || !JitResumeInterp.CanResume(point)) {
                throw new InvalidOperationException("no resume point at the statement" + (point != null ? ": " + point.Target : ""));
            }
            var names = point.Table.SlotNames;
            var values = new object[names.Length];
            for (int i = 0; i < locals.Length; i += 2) {
                values[Array.IndexOf(names, (string)locals[i])] = locals[i + 1];
            }
            var all = new object[2 + arguments.Length];
            all[0] = self;
            Array.Copy(arguments, 0, all, 2, arguments.Length);
            return JitResumeInterp.Resume(point, all, values);
        }

        private static Statements ResumeBody(RubyMethodInfo/*!*/ method) {
            return method.GetSyntaxTree().Body.Statements;
        }

        /// <summary>
        /// Whether method bodies have an interpreted form here: a run that compiles them to IL at once (/debug, /noadaptive)
        /// has nothing to resume in, and the tests below have nothing to test.
        /// </summary>
        private bool ResumesHere() {
            if (_driver.IsDebug || _driver.NoAdaptiveCompilation) { return false; }
            bool enabled = JitResumeInterp.Enabled;
            JitResumeInterp.Enabled = true;
            try {
                var probe = (RubyModule)Engine.Execute("class RIProbe; def m; 1; end; self; end");
                var method = ResumeMethod(probe, "m");
                method.GetDelegate();
                // in any other mode the probe has its points table and an interpreted form: a missing one is a failure, not a skip
                var table = JitResumeInterp.FindTable(method.GetSyntaxTree());
                Assert(table != null, "the probe method has no resume points table");
                Assert(table.Generic.Target is Microsoft.Scripting.Interpreter.LightLambda, "the probe method has no interpreted form");
                return true;
            } finally {
                JitResumeInterp.Enabled = enabled;
            }
        }

        private void WithResumeInterp(Action/*!*/ test) {
            bool enabled = JitResumeInterp.Enabled;
            JitResumeInterp.Enabled = true;
            try {
                test();
            } finally {
                JitResumeInterp.Enabled = enabled;
            }
        }

        /// <summary>
        /// Statements of the method body, of a while loop's body, of a begin block's body and of an if branch, in a light frame:
        /// the statements before the point do not run, the condition of the if is not evaluated again, the loop goes on through
        /// its head, a rescue clause takes what the resumed statement raises and the ensure clause runs once.
        /// </summary>
        public void ResumeInterp_Statements1() {
            if (!ResumesHere()) { return; }
            var results = new List<string>();
            WithResumeInterp(() => AssertOutput(() => {
                var c = (RubyClass)Engine.Execute(@"
class RIa
  def m(a)
    puts ""s0 #{a}""
    b = a * 2
    puts ""s2 #{a} #{b}""
    b + 1
  end

  def w(n)
    i = 0
    s = 0
    while i < n
      s += i
      puts ""i=#{i} s=#{s}""
      i += 1
    end
    s
  end

  def g(x)
    begin
      puts 'a'
      y = 10 / x
      puts ""y=#{y}""
    rescue ZeroDivisionError
      puts 'rescued'
    ensure
      puts 'ensure'
    end
    :done
  end

  def f(c)
    if c
      puts 'then'
    else
      puts 'e1'
      puts 'e2'
    end
    puts 'after'
  end
  self
end
");
                var self = Engine.Execute("RIa.new");
                Engine.Execute("o = RIa.new; p o.m(5); p o.w(4); p o.g(2); o.f(false)");
                Engine.Execute("puts '--'");

                var m = ResumeMethod(c, "m");
                results.Add(Context.Inspect(ResumeAt(m, ResumeBody(m)[2], self, new object[] { 5 }, "a", 5, "b", 7)).ToString());

                var w = ResumeMethod(c, "w");
                var loop = (WhileLoopExpression)ResumeBody(w)[2];
                results.Add(Context.Inspect(ResumeAt(w, loop.Statements[1], self, new object[] { 4 }, "n", 4, "i", 2, "s", 10)).ToString());

                var g = ResumeMethod(c, "g");
                var begin = (Body)ResumeBody(g)[0];
                results.Add(Context.Inspect(ResumeAt(g, begin.Statements[1], self, new object[] { 0 }, "x", 0)).ToString());
                results.Add(Context.Inspect(ResumeAt(g, begin.Statements[2], self, new object[] { 2 }, "x", 2, "y", 3)).ToString());

                var f = ResumeMethod(c, "f");
                var branch = (IfExpression)ResumeBody(f)[0];
                ResumeAt(f, branch.ElseIfClauses[0].Statements[1], self, new object[] { true }, "c", true);
            }, @"
s0 5
s2 5 10
11
i=0 s=0
i=1 s=1
i=2 s=3
i=3 s=6
6
a
y=5
ensure
:done
e1
e2
after
--
s2 5 7
i=2 s=10
i=3 s=13
rescued
ensure
y=3
ensure
e2
after
"));
            AreEqual(String.Join(" ", results), "8 13 :done :done");
        }

        /// <summary>
        /// A full frame (the method has a block): the locals are in the scope's tuple, which the block sees, and a while loop is
        /// entered through its entry code (EnterLoop marks the scope).
        /// </summary>
        public void ResumeInterp_FullFrame1() {
            if (!ResumesHere()) { return; }
            var results = new List<string>();
            WithResumeInterp(() => AssertOutput(() => {
                var c = (RubyClass)Engine.Execute(@"
class RIb
  def fb(a)
    x = a
    [1].each { |q| x += q }
    puts x
    x
  end

  def wf(n)
    i = 0
    while i < n
      [1].each { }
      puts i
      i += 1
    end
    :out
  end
  self
end
");
                var self = Engine.Execute("RIb.new");
                Engine.Execute("o = RIb.new; o.fb(1); p o.wf(3)");
                Engine.Execute("puts '--'");
                var fb = ResumeMethod(c, "fb");
                results.Add(Context.Inspect(ResumeAt(fb, ResumeBody(fb)[1], self, new object[] { 1 }, "a", 1, "x", 40)).ToString());
                var wf = ResumeMethod(c, "wf");
                var loop = (WhileLoopExpression)ResumeBody(wf)[1];
                results.Add(Context.Inspect(ResumeAt(wf, loop.Statements[1], self, new object[] { 3 }, "n", 3, "i", 1)).ToString());
            }, @"
2
0
1
2
:out
--
41
1
2
"));
            AreEqual(String.Join(" ", results), "41 :out");
        }

        /// <summary>
        /// A jump into a begin block runs the block's entry code: $! as the block found it, which the block restores once its
        /// rescue clause is done (a method called from a rescue clause of its caller).
        /// </summary>
        public void ResumeInterp_EntryException1() {
            if (!ResumesHere()) { return; }
            var results = new List<string>();
            WithResumeInterp(() => AssertOutput(() => {
                var c = (RubyClass)Engine.Execute(@"
class RId
  def gx(x)
    begin
      y = 10 / x
    rescue ZeroDivisionError
      y = 0
    end
    p $!
    y
  end
  self
end
");
                var self = Engine.Execute("RId.new");
                Engine.Execute("begin; raise 'outer'; rescue; p RId.new.gx(0); end");
                var gx = ResumeMethod(c, "gx");
                var begin = (Body)ResumeBody(gx)[0];
                var saved = Context.CurrentExceptionNoExpose;
                Context.CurrentException = new RuntimeError("outer");
                try {
                    results.Add(Context.Inspect(ResumeAt(gx, begin.Statements[0], self, new object[] { 0 }, "x", 0)).ToString());
                } finally {
                    Context.CurrentException = saved;
                }
            }, @"
#<RuntimeError: outer>
0
#<RuntimeError: outer>
"));
            AreEqual(String.Join(" ", results), "0");
        }

        /// <summary>
        /// The typed side: a method the old rule declines (an attribute write on another object, then an operation that can
        /// deopt) is compiled to resume, run hot, then made to deopt after its effect - in the body, in a while loop and in a
        /// begin block - and to come back with a value its Integer type cannot hold. Each output is CRuby's; the effects run
        /// once.
        /// </summary>
        public void ResumeInterp_TypedBody1() {
            if (!ResumesHere()) { return; }
            int resumes = JitResumeInterp.Resumes;
            WithResumeInterp(() => TestOutput(@"
class RIe
  attr_accessor :v
end
class RIf
  def initialize(o); @o = o; @a = [1, 2, 3, 4]; @n = 0; end
  attr_accessor :a, :n

  def put(x)
    @o.v = @o.v + 1
    x + @a[0]
  end

  def sum(k)
    i = 0
    s = 0
    while i < k
      @n += 1
      s = s + @a[i]
      i += 1
    end
    s
  end

  def guarded(i)
    @n += 1
    begin
      @n += 10
      @y = @a[i] + 1
    rescue NoMethodError
      @n += 100
    end
    @n
  end
end
o = RIe.new
o.v = 0
f = RIf.new(o)
# what printing these loads first: a method defined after the warm-up takes the typed entries down
p 0, 2**62, 2.5, :a
2000.times { |i| f.put(i); f.sum(4); f.guarded(1) }
f.a = [2**64, 2.5, 3, nil]
p f.put(5), o.v
f.n = 0
p f.sum(3), f.n
p f.guarded(3), f.guarded(1)
", @"
0
4611686018427387904
2.5
:a
18446744073709551621
2001
1.8446744073709552e+19
3
114
125
"));
            // put (at `x + @a[0]', after `@o.v = @o.v + 1', which a repeat would show in o.v), sum (in the loop, after `@n += 1') and guarded (in the begin block)
            Assert(JitResumeInterp.Resumes - resumes >= 3, "fewer calls resumed than the three methods");
        }

        /// <summary>
        /// A typed caller of a body that resumed: the callee's generic run redefines a method the caller inlined (then_inline)
        /// or the one whose typed body it calls next with the callee's value (nested, the Towers shape), and the caller sees the
        /// new definition at once, as in CRuby (JitCompiler.RubyCall): it resumes at its next statement, and makes the call
        /// that ends the statement through its site.
        /// </summary>
        public void ResumeInterp_StaleCaller1() {
            if (!ResumesHere()) { return; }
            int resumes = JitResumeInterp.Resumes;
            WithResumeInterp(() => TestOutput(@"
class RIs; attr_accessor :v; end
class RIt
  attr_reader :v
  def initialize(&b); @b = b; end
  def v=(x); @v = x; @b.call; end
end
class RIu
  def initialize; @peer = RIs.new; @box = RIs.new; @x = 3; end
  attr_accessor :peer, :box

  def bump(d)
    @peer.v = d
    @y = @x * d
    @box
  end

  def two; 2; end

  def put(a, b)
    a.v = b
    @x * b
  end

  def then_inline(d)
    bump(d)
    two + d
  end

  def nested(d)
    put(bump(d), d)
    @box.v
  end
end
u = RIu.new
p 0, 2.5
20000.times { |i| u.then_inline(i); u.nested(i) }
u.peer = RIt.new { RIu.send(:remove_method, :two); RIu.class_eval { def two; 20; end } }
p u.then_inline(5)
# the redefinition took every typed body down: warm nested up again
u.peer = RIs.new
20000.times { |i| u.nested(i) }
u.peer = RIt.new { RIu.send(:remove_method, :put); RIu.class_eval { def put(a, b); a.v = -b; end } }
p u.nested(6)
", @"
0
2.5
25
-6
"));
            // bump twice, then_inline and nested at their second statements
            Assert(JitResumeInterp.Resumes - resumes >= 4, "resumed " + (JitResumeInterp.Resumes - resumes) + " times");
        }

        /// <summary>
        /// A body that resumes on every call, called only directly by another typed body: its resumes count as its deopts, it
        /// retires, and its caller profiles again (JitStub.CallersLeave) rather than call a body its stub has given up on.
        /// Without that every one of the calls below resumed.
        /// </summary>
        public void ResumeInterp_Retires1() {
            // IR_JIT_RESUME_RETIRE=0 turns off the accounting this test is about: every call then resumes
            if (!ResumesHere() || !JitResumeInterp.Accounting) { return; }
            int resumes = JitResumeInterp.Resumes;
            WithResumeInterp(() => TestOutput(@"
class RIg; attr_accessor :v; end
class RIh
  def initialize; @peer = RIg.new; @a = [1, 2, 3]; @hits = 0; end
  attr_accessor :a

  def find(k)
    @peer.v = k
    @a[k] + 1
  end

  def get(k)
    @hits += 1
    find(k)
    @hits
  end
end
t = RIh.new
p 0, 2.5
20000.times { t.get(1) }
t.a = [1, 2.5, 3]
s = 0
50000.times { s += t.get(1) }
p s
", @"
0
2.5
2250025000
"));
            int resumed = JitResumeInterp.Resumes - resumes;
            Assert(resumed > 0 && resumed < 10000, "resumed " + resumed + " times");
        }

        /// <summary>
        /// Statements that are no resume points: in a rescue clause, in an else clause, in an ensure clause, in a block; and
        /// points that are not of the method's own code (a block's body) are not the method's.
        /// </summary>
        public void ResumeInterp_NoPoints1() {
            WithResumeInterp(() => {
                var c = (RubyClass)Engine.Execute(@"
class RIc
  def r(x)
    begin
      x += 1
    rescue
      x = 0
    else
      x = 2
    ensure
      x = 3
    end
    [1].each { |q| x += q }
    x
  end
  self
end
");
                Engine.Execute("RIc.new.r(1)");
                var r = ResumeMethod(c, "r");
                var begin = (Body)ResumeBody(r)[0];
                Assert(ResumePointOf(r, begin) != null && ResumePointOf(r, begin.Statements[0]) != null);
                Assert(ResumePointOf(r, begin.RescueClauses[0].Statements[0]) == null);
                Assert(ResumePointOf(r, begin.ElseStatements[0]) == null);
                Assert(ResumePointOf(r, begin.EnsureStatements[0]) == null);
                var each = (MethodCall)ResumeBody(r)[1];
                Assert(ResumePointOf(r, each) != null && ResumePointOf(r, ((BlockDefinition)each.Block).Body[0]) == null);
            });
        }

        /// <summary>
        /// A method with a flip-flop keeps its state in a hidden variable of its scope, which a resume's dispatch does not
        /// restore: none of its points can be jumped to, though its statements still have them.
        /// </summary>
        public void ResumeInterp_FlipFlop1() {
            if (!ResumesHere()) { return; }
            WithResumeInterp(() => {
                var c = (RubyClass)Engine.Execute(@"
class RIf
  def f(a)
    i = 0
    n = 0
    while i < a.size
      n += 1 if (a[i] == 2)..(a[i] == 4)
      i += 1
    end
    n
  end

  def g(a)
    i = 0
    n = 0
    while i < a.size
      n += a[i]
      i += 1
    end
    n
  end
  self
end
");
                AssertEquals(Engine.Execute("RIf.new.f([1, 2, 3, 4, 5])"), 3);
                AssertEquals(Engine.Execute("RIf.new.g([1, 2, 3])"), 6);
                var f = ResumeMethod(c, "f");
                var fBody = ResumeBody(f);
                Assert(ResumePointOf(f, fBody[0]) != null && !JitResumeInterp.CanResume(ResumePointOf(f, fBody[0])));
                Assert(ResumePointOf(f, fBody[3]) != null && !JitResumeInterp.CanResume(ResumePointOf(f, fBody[3])));
                // the same method without one resumes
                var g = ResumeMethod(c, "g");
                Assert(JitResumeInterp.CanResume(ResumePointOf(g, ResumeBody(g)[3])));
            });
        }
    }
}
