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
using System.Runtime.CompilerServices;
using IronRuby.Builtins;
using IronRuby.Runtime.Calls;

namespace IronRuby.Tests {
    public partial class Tests {
        public void SimpleCall1() {
            TestOutput(@"
puts nil
", 
            @"");
        }

        public void SimpleCall2() {
            AssertExceptionThrown<ArgumentException>(delegate {
                CompilerTest(@"
def foo a,c=1,*e
end

foo
");
            });

        }

        public void SimpleCall3() {
            TestOutput(@"
y = nil
puts y

x = 123
puts x
", @"

123
");

        }

        /// <summary>
        /// LambdaExpression gets converted to a wrapper.
        /// </summary>
        public void SimpleCall4() {
            TestOutput(@"
def foo a,b,c,d,e,f,g,h,i,j
  puts 123
end
foo 1,2,3,4,5,6,7,8,9,10
",
            @"123");
        }

        /// <summary>
        /// CallSite optimization for more arguments than there is Func generic overloads.
        /// </summary>
        public void SimpleCall5() {
            TestOutput(@"
def foo *args
  p args
end
foo 1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26,27,*[28,29,30]
",
@"[1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30]");
        }

        public void SimpleCall6() {
            AssertOutput(delegate {
                Engine.CreateScriptSourceFromString(@"
class A
end

class B < A
end

B.new.foo rescue 0

class A
  def foo
    puts 'foo'
  end
end

B.new.foo
").ExecuteProgram();
            }, @"foo");
        }

        public void MethodParams1() {
            TestOutput(@"
def foo a,b,c=:c,d=:d,*e,f,g
  p [a,b,c,d,e,f,g]
end

foo rescue p $!
foo 1 rescue p $!
foo 1,2 rescue p $!
foo 1,2,3 rescue p $!
foo 1,2,3,4
foo 1,2,3,4,5
foo 1,2,3,4,5,6
foo 1,2,3,4,5,6,7
foo 1,2,3,4,5,6,7,8
foo 1,2,3,4,5,6,7,8,9
foo(*[1,2,3,4])
foo(1,*[2,3,4])
foo(1,*[2,3],*[4,5,6,7])
foo(1,*[2,3,4,5,6,7,8,9,10,11,12])
", @"
#<ArgumentError: wrong number of arguments (given 0, expected 4+)>
#<ArgumentError: wrong number of arguments (given 1, expected 4+)>
#<ArgumentError: wrong number of arguments (given 2, expected 4+)>
#<ArgumentError: wrong number of arguments (given 3, expected 4+)>
[1, 2, :c, :d, [], 3, 4]
[1, 2, 3, :d, [], 4, 5]
[1, 2, 3, 4, [], 5, 6]
[1, 2, 3, 4, [5], 6, 7]
[1, 2, 3, 4, [5, 6], 7, 8]
[1, 2, 3, 4, [5, 6, 7], 8, 9]
[1, 2, :c, :d, [], 3, 4]
[1, 2, :c, :d, [], 3, 4]
[1, 2, 3, 4, [5], 6, 7]
[1, 2, 3, 4, [5, 6, 7, 8, 9, 10], 11, 12]
");

            TestOutput(@"
def []=(a=:a,b=:b,*c,d,e)
  p [a,b,c,d,e]
end

self[1,2,3,4,5] = 6
self[1,2,*[3,4,5,6]] = 7
self[1,*[]] = 2
", @"
[1, 2, [3, 4], 5, 6]
[1, 2, [3, 4, 5], 6, 7]
[:a, :b, [], 1, 2]
");

            TestOutput(@"
def []=(a=:a,b=:b,c,d)
  p [a,b,c]
end

self[1,2,3] = 6
self[1,*[2],*[]] = 6
self[1,*[],*[]] = 6
", @"
[1, 2, 3]
[1, :b, 2]
[:a, :b, 1]
");
        }

        /// <summary>
        /// The arity error of a method whose keywords were lowered onto a trailing parameter describes the
        /// declared positionals and names the required keywords, like MRI; a keyword hash is not counted.
        /// </summary>
        public void MethodParamsKeywordArityError1() {
            TestOutput(@"
def f1(a, k:); end
def f2(a, k: 1); end
def f3(a, **nil); end
def f4(a, k:, j:); end

f1 rescue p $!
f1(1, 2, 3) rescue p $!
f1(1, 2, 3, k: 1) rescue p $!
f1(*[]) rescue p $!
f2 rescue p $!
f2(1, 2, 3) rescue p $!
f3 rescue p $!
f4 rescue p $!
", @"
#<ArgumentError: wrong number of arguments (given 0, expected 1; required keyword: k)>
#<ArgumentError: wrong number of arguments (given 3, expected 1; required keyword: k)>
#<ArgumentError: wrong number of arguments (given 3, expected 1; required keyword: k)>
#<ArgumentError: wrong number of arguments (given 0, expected 1; required keyword: k)>
#<ArgumentError: wrong number of arguments (given 0, expected 1)>
#<ArgumentError: wrong number of arguments (given 3, expected 1)>
#<ArgumentError: wrong number of arguments (given 0, expected 1)>
#<ArgumentError: wrong number of arguments (given 0, expected 1; required keywords: k, j)>
");
        }

        public void MethodCallCaching1() {
            AssertOutput(() => CompilerTest(@"
module N
  def foo
    print 1
  end
end

module M
end

class A
  include N
  include M
end

A.new.foo

module M
  def foo
    print 2
  end
end

A.new.foo
"), 
"12");
        }

        public void MethodCallCaching2() {
            TestOutput(@"
module M
end

class C
  include M
end

module N
  def foo
    puts 'foo'
  end
end

module M
  include N
end

C.new.foo rescue puts 'error'

class C
  include M
end

C.new.foo
",
// Since Ruby 3.0 a module included into M reaches the classes that already include M.
@"
foo
foo
");
        }

        /// <summary>
        /// A method defined in a module is overridden by another module's method.
        /// </summary>
        public void MethodCallCaching3() {
            AssertOutput(() => CompilerTest(@"
module N0; def f; 0; end; end
module N1; def f; 1; end; end
module N2; def f; 2; end; end

class C; end
class D < C; include N2; end

print D.new.f                                   # cache N2::f in a dynamic site

class C
  include N0, N1, N2                            # def in N1 should invalidate site bound to def in N2
                                                # def in N0 shouldn't prevent invalidation
end

print C.new.f
"),
@"20");
        }

        /// <summary>
        /// method_missing
        /// </summary>
        public void MethodCallCaching_MethodMissing1() {
            LoadTestLibrary();
            
            AssertOutput(() => CompilerTest(@"
class A
  def method_missing name; name; end
end
class B < A
end
class C < B
end

puts C.new.h   
v1 = TestHelpers.get_class_version(C)   

class B
  def g; 'g:B'; end
end

v2 = TestHelpers.get_class_version(C)   

puts C.new.g

class B
  def h; 'h:B'; end
end

v3 = TestHelpers.get_class_version(C)   

puts C.new.h   
puts v1 == v2, v2 == v3

class B
  remove_method(:h)
  remove_method(:g)
end

puts C.new.g
puts C.new.h
"),
@"
h
g:B
h:B
true
false
g
h
");
        }

        /// <summary>
        /// method_missing
        /// </summary>
        public void MethodCallCaching_MethodMissing2() {
            AssertOutput(() => CompilerTest(@"
class A
  def method_missing name; name.to_s + ':A'; end
end
class B < A
end
class C < B
end

puts C.new.f

class B
  def method_missing name; name.to_s + ':B'; end 
end

puts C.new.f

class B
  remove_method :method_missing
end

puts C.new.f

class A
  remove_method :method_missing
end

C.new.f rescue puts 'error'
"),
@"
f:A
f:B
f:A
error
");
        }

        /// <summary>
        /// method_missing
        /// </summary>
        public void MethodCallCaching_MethodMissing3() {
            AssertOutput(() => CompilerTest(@"
class A
  def f; 'f:A' end
end
class B < A
end
class C < B
end

puts C.new.f

class B
  def method_missing name; name.to_s + ':B'; end 
end

puts C.new.f

class A
  remove_method :f
end

puts C.new.f
"),
@"
f:A
f:A
f:B
");
        }

        public void MethodCallCaching_MethodMissing4() {
            TestOutput(@"
class C
end

class D < C
  def method_missing(*args)
    puts 'mm'
  end
end

d = D.new
d.foo

class C
  def foo
    puts 'foo'
  end
end

d.foo
",
@"
mm
foo
");
        }

        public void MethodCallCaching_MethodMissing5() {
            Engine.Execute(@"
obj = Object.new
class << obj
  def method_missing(*args)
    raise
  end  
end

obj.f rescue nil

module Kernel
  def f
  end
end

obj.f");
        }

        // a site of the binder, called on the target; whether it went through a LibraryDispatcher (rather than a rule)
        private bool CallsThroughDispatcher(CallSite<Func<CallSite, object, object>>/*!*/ site, object target, string/*!*/ expected) {
            object result = site.Target(site, target);
            Assert(result.ToString() == expected);
            return site.Target.Target is LibraryDispatcher;
        }

        /// <summary>
        /// The first calls of a library method go through a LibraryDispatcher, which the binder caches for its other sites: its budget
        /// is the dispatcher's, spent by every site that shares it. Once it is spent, the next call it would have taken - from any
        /// site - gets the rule, which the binder caches for the other sites in turn. (Each site that shared a spent dispatcher used to
        /// get a dispatcher of its own, shared and spent in turn by the next sites, for as long as they were called.)
        /// </summary>
        public void LibraryDispatcherBudget1() {
            int saved = LibraryDispatcher.BudgetOverride;
            bool savedBridge = RubyCallAction.DispatchWhileCompiling;
            LibraryDispatcher.BudgetOverride = 3;
            RubyCallAction.DispatchWhileCompiling = false;   // the rule, not a dispatcher, answers a hot call (see LibraryDispatcherSpent1)
            try {
                var binder = new RubyCallAction(Context, "swapcase", RubyCallSignature.Simple(0));
                var sites = new CallSite<Func<CallSite, object, object>>[6];
                for (int i = 0; i < sites.Length; i++) {
                    sites[i] = CallSite<Func<CallSite, object, object>>.Create(binder);
                }
                var str = MutableString.CreateAscii("aB");
                var sym = Context.CreateAsciiSymbol("aB");

                // the dispatcher made for site 0, found by sites 1 and 2 in the binder's cache:
                for (int i = 0; i < 3; i++) {
                    Assert(CallsThroughDispatcher(sites[i], str, "Ab"));
                }
                Assert(LibraryDispatcher.IsHot(binder, str));
                Assert(!LibraryDispatcher.IsHot(binder, sym));

                // spent: the rule, for the site that made it too
                Assert(!CallsThroughDispatcher(sites[3], str, "Ab"));
                Assert(!CallsThroughDispatcher(sites[4], str, "Ab"));
                Assert(!CallsThroughDispatcher(sites[0], str, "Ab"));
                Assert(!CallsThroughDispatcher(sites[2], str, "Ab"));

                // receivers of another class: a dispatcher of their own
                Assert(CallsThroughDispatcher(sites[5], sym, "Ab"));
                Assert(CallsThroughDispatcher(sites[3], sym, "Ab"));
            } finally {
                LibraryDispatcher.BudgetOverride = saved;
                RubyCallAction.DispatchWhileCompiling = savedBridge;
            }
        }

        /// <summary>
        /// A site that sees receivers of two classes in turn spends the dispatcher of each - not a fresh dispatcher each time its call
        /// of one class follows a call of the other - and then calls rules.
        /// </summary>
        public void LibraryDispatcherBudget2() {
            int saved = LibraryDispatcher.BudgetOverride;
            bool savedBridge = RubyCallAction.DispatchWhileCompiling;
            LibraryDispatcher.BudgetOverride = 3;
            RubyCallAction.DispatchWhileCompiling = false;
            try {
                var binder = new RubyCallAction(Context, "swapcase", RubyCallSignature.Simple(0));
                var site = CallSite<Func<CallSite, object, object>>.Create(binder);
                var str = MutableString.CreateAscii("aB");
                var sym = Context.CreateAsciiSymbol("aB");

                for (int i = 0; i < 3; i++) {
                    Assert(CallsThroughDispatcher(site, str, "Ab"));
                    Assert(CallsThroughDispatcher(site, sym, "Ab"));
                }
                for (int i = 0; i < 20; i++) {
                    Assert(!CallsThroughDispatcher(site, str, "Ab"));
                    Assert(!CallsThroughDispatcher(site, sym, "Ab"));
                }
            } finally {
                LibraryDispatcher.BudgetOverride = saved;
                RubyCallAction.DispatchWhileCompiling = savedBridge;
            }
        }

        /// <summary>
        /// A hot call (its dispatcher spent) is answered by a new dispatcher while its rule is compiled in the background; once the
        /// compiled rule is in the binder's cache the dispatcher is spent, and the site and the binder's other sites call the rule. Held
        /// (the compile never starts), the dispatcher answers for good and still misses a receiver of another class.
        /// </summary>
        public void LibraryDispatcherSpent1() {
            // /noadaptive binds every call past the dispatchers by compiling its rule (RubyMetaBinder.BindDelegate): no call is hot there
            if (_driver.NoAdaptiveCompilation) { return; }

            int saved = LibraryDispatcher.BudgetOverride;
            bool savedBridge = RubyCallAction.DispatchWhileCompiling, savedHold = LibraryDispatcher.HoldCompiledRules;
            var savedSchedule = LibraryDispatcher.ScheduleCompile;
            LibraryDispatcher.BudgetOverride = 3;
            RubyCallAction.DispatchWhileCompiling = true;
            try {
                foreach (bool hold in new[] { true, false }) {
                    LibraryDispatcher.HoldCompiledRules = hold;
                    // the compile runs when the test runs it, not on the thread pool, which could finish it in the middle of the loops below
                    var scheduled = new System.Collections.Generic.List<Action>();
                    LibraryDispatcher.ScheduleCompile = action => scheduled.Add(action);
                    var binder = new RubyCallAction(Context, "swapcase", RubyCallSignature.Simple(0));
                    var site = CallSite<Func<CallSite, object, object>>.Create(binder);
                    var str = MutableString.CreateAscii("aB");
                    var sym = Context.CreateAsciiSymbol("aB");
                    for (int i = 0; i < 3; i++) {
                        Assert(CallsThroughDispatcher(site, str, "Ab"));
                    }
                    var spent = site.Target.Target;

                    // hot: a new dispatcher, which starts the compile at the fourth call (as the interpreted rule would) and answers
                    // the calls after it until the compile lands
                    for (int i = 0; i < 10; i++) {
                        Assert(CallsThroughDispatcher(site, str, "Ab"));
                        Assert(site.Target.Target != spent);
                        Assert(scheduled.Count == (hold || i < 3 ? 0 : 1));
                    }

                    if (hold) {
                        for (int i = 0; i < 1000; i++) {
                            Assert(CallsThroughDispatcher(site, str, "Ab"));
                        }
                        Assert(scheduled.Count == 0);
                        Assert(CallsThroughDispatcher(site, sym, "Ab"));
                        continue;
                    }

                    // the compile lands: the rule goes to the binder's cache, the dispatcher is spent
                    scheduled[0]();
                    Assert(!CallsThroughDispatcher(site, str, "Ab"));
                    Assert(!CallsThroughDispatcher(site, str, "Ab"));
                    var other = CallSite<Func<CallSite, object, object>>.Create(binder);
                    Assert(!CallsThroughDispatcher(other, str, "Ab"));
                    Assert(scheduled.Count == 1);
                }
            } finally {
                LibraryDispatcher.BudgetOverride = saved;
                RubyCallAction.DispatchWhileCompiling = savedBridge;
                LibraryDispatcher.HoldCompiledRules = savedHold;
                LibraryDispatcher.ScheduleCompile = savedSchedule;
            }
        }

        /// <summary>
        /// The dispatcher of a hot call is called from several threads while its rule's compile lands on the thread pool, and while the
        /// method is redefined and restored: there is no GVL, so the pool thread spends the dispatcher while other threads count its budget
        /// down and renew it (LibraryDispatcher.OnSpent). Every call answers what the method it was made under computes, a call made
        /// after the redefinition calls the new method, and the compiled rule takes the calls over.
        /// </summary>
        public void LibraryDispatcherSpent2() {
            int saved = LibraryDispatcher.BudgetOverride;
            bool savedBridge = RubyCallAction.DispatchWhileCompiling, savedHold = LibraryDispatcher.HoldCompiledRules;
            LibraryDispatcher.BudgetOverride = 3;
            RubyCallAction.DispatchWhileCompiling = true;
            LibraryDispatcher.HoldCompiledRules = false;
            try {
                Engine.Execute("class String; alias_method :__saved_swapcase, :swapcase; def __x_swapcase; 'X'; end; end");
                for (int round = 0; round < 20; round++) {
                    var binder = new RubyCallAction(Context, "swapcase", RubyCallSignature.Simple(0));
                    var shared = CallSite<Func<CallSite, object, object>>.Create(binder);
                    var str = MutableString.CreateAscii("aB");
                    // 0: the library method; 1: being redefined; 2: redefined; 3: being restored; 4: restored
                    int phase = 0;
                    string failure = null;
                    Exception thrown = null;   // the first exception a call threw, kept apart from the wrong answers
                    var threads = new System.Threading.Thread[6];
                    var start = new System.Threading.Barrier(threads.Length + 1);
                    for (int t = 0; t < threads.Length; t++) {
                        // half of the threads share a site, the others have one each: all of them share the binder's dispatchers
                        var site = (t % 2 == 0) ? shared : CallSite<Func<CallSite, object, object>>.Create(binder);
                        threads[t] = new System.Threading.Thread(() => {
                            start.SignalAndWait();
                            // an exception a call throws is reported after the join, by the test's thread: unhandled on this one, it would end the process
                            try {
                                for (int i = 0; i < 3000; i++) {
                                    int before = System.Threading.Volatile.Read(ref phase);
                                    string result = site.Target(site, str).ToString();
                                    int after = System.Threading.Volatile.Read(ref phase);
                                    string expected = (before == after) ? (before == 2 ? "X" : before % 4 == 0 ? "Ab" : null) : null;
                                    if (expected != null && result != expected || result != "X" && result != "Ab") {
                                        failure = String.Format("phase {0}..{1}: {2}", before, after, result);
                                    }
                                }
                            } catch (Exception e) {
                                System.Threading.Interlocked.CompareExchange(ref thrown, e, null);
                            }
                        });
                        threads[t].Start();
                    }
                    start.SignalAndWait();
                    System.Threading.Thread.Sleep(round % 4);
                    System.Threading.Volatile.Write(ref phase, 1);
                    Engine.Execute("v, $VERBOSE = $VERBOSE, nil; class String; alias_method :swapcase, :__x_swapcase; end; $VERBOSE = v");
                    System.Threading.Volatile.Write(ref phase, 2);
                    System.Threading.Thread.Sleep(1);
                    System.Threading.Volatile.Write(ref phase, 3);
                    Engine.Execute("v, $VERBOSE = $VERBOSE, nil; class String; alias_method :swapcase, :__saved_swapcase; end; $VERBOSE = v");
                    System.Threading.Volatile.Write(ref phase, 4);
                    foreach (var thread in threads) {
                        thread.Join();
                    }
                    Assert(thrown == null, thrown?.ToString());
                    Assert(failure == null, failure);

                    // the compile lands (if it started) and the calls go to a rule: a dispatcher has a budget of 3 here
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    while (CallsThroughDispatcher(shared, str, "Ab")) {
                        Assert(watch.ElapsedMilliseconds < 30000);
                        System.Threading.Thread.Sleep(1);
                    }
                }
            } finally {
                LibraryDispatcher.BudgetOverride = saved;
                RubyCallAction.DispatchWhileCompiling = savedBridge;
                LibraryDispatcher.HoldCompiledRules = savedHold;
            }
        }

        /// <summary>
        /// The compile of a hot call's rule waits while as many compilations wait as the DLR allows (BackgroundCompilation.MaxPending),
        /// as an interpreted rule's does: the dispatcher counts again and starts the compile once the queue has room. Without the bound,
        /// a site whose class versions keep changing queued a compile for each version faster than the pool ran them.
        /// </summary>
        public void LibraryDispatcherSpent3() {
            if (_driver.NoAdaptiveCompilation) { return; }   // no call is hot there (see LibraryDispatcherSpent1)

            int saved = LibraryDispatcher.BudgetOverride;
            bool savedBridge = RubyCallAction.DispatchWhileCompiling, savedHold = LibraryDispatcher.HoldCompiledRules;
            var savedSchedule = LibraryDispatcher.ScheduleCompile;
            int savedMax = Microsoft.Scripting.Interpreter.BackgroundCompilation.MaxPending;
            LibraryDispatcher.BudgetOverride = 3;
            RubyCallAction.DispatchWhileCompiling = true;
            LibraryDispatcher.HoldCompiledRules = false;
            var scheduled = new System.Collections.Generic.List<Action>();
            LibraryDispatcher.ScheduleCompile = action => scheduled.Add(action);
            try {
                // the DLR's compilations that earlier tests queued are done first: the bound counts them too
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (Microsoft.Scripting.Interpreter.BackgroundCompilation.Pending > 0 && watch.ElapsedMilliseconds < 30000) {
                    System.Threading.Thread.Sleep(10);
                }
                Microsoft.Scripting.Interpreter.BackgroundCompilation.MaxPending = 1;
                int pending = LibraryDispatcher.PendingCompiles;
                var str = MutableString.CreateAscii("aB");
                var sites = new CallSite<Func<CallSite, object, object>>[2];
                for (int s = 0; s < sites.Length; s++) {
                    var binder = new RubyCallAction(Context, s == 0 ? "swapcase" : "upcase", RubyCallSignature.Simple(0));
                    sites[s] = CallSite<Func<CallSite, object, object>>.Create(binder);
                    for (int i = 0; i < 3 + 10; i++) {
                        Assert(CallsThroughDispatcher(sites[s], str, s == 0 ? "Ab" : "AB"));
                    }
                }

                // the first call's compile has the one place; the second's waits, its dispatcher answering
                Assert(scheduled.Count == 1);
                Assert(LibraryDispatcher.PendingCompiles == pending + 1);

                // the first compile lands and gives its place back: the second starts at its dispatcher's next count
                scheduled[0]();
                Assert(LibraryDispatcher.PendingCompiles == pending);
                Assert(!CallsThroughDispatcher(sites[0], str, "Ab"));
                for (int i = 0; i < 10 && scheduled.Count == 1; i++) {
                    Assert(CallsThroughDispatcher(sites[1], str, "AB"));
                }
                Assert(scheduled.Count == 2);
                scheduled[1]();
                Assert(LibraryDispatcher.PendingCompiles == pending);
                Assert(!CallsThroughDispatcher(sites[1], str, "AB"));
            } finally {
                LibraryDispatcher.BudgetOverride = saved;
                RubyCallAction.DispatchWhileCompiling = savedBridge;
                LibraryDispatcher.HoldCompiledRules = savedHold;
                LibraryDispatcher.ScheduleCompile = savedSchedule;
                Microsoft.Scripting.Interpreter.BackgroundCompilation.MaxPending = savedMax;
            }
        }

        /// <summary>
        /// A nil block chooses an overload of a library method that takes no block, where a block chooses one that does: the rule
        /// bound for a nil block holds for nil blocks only. (It took later calls with a block too, and ignored the block.)
        /// </summary>
        public void LibraryMethodNilBlock1() {
            int saved = LibraryDispatcher.BudgetOverride;
            LibraryDispatcher.BudgetOverride = 0;
            try {
                TestOutput(@"
f = ->(a, b) { a.sort_by(&b) }
g = ->(a, b) { a.map(&b) }
2.times do
  p f.([2, 1], nil).class, g.([1], nil).class
  b = proc { |v| -v }
  p f.([1, 2], b), g.([1], b)
end
", @"
Enumerator
Enumerator
[2, 1]
[-1]
Enumerator
Enumerator
[2, 1]
[-1]
");
            } finally {
                LibraryDispatcher.BudgetOverride = saved;
            }
        }

        /// <summary>
        /// The #coerce protocol asks an operand's own respond_to? first (rb_check_funcall). The coercion storage holds one site,
        /// named by its first use: once a call of the site had made it the #coerce site, a later operand's respond_to? went
        /// through it as coerce(:coerce) - a NoMethodError for an operand without #coerce, the wrong argument for one with it.
        /// A rule's storages served the operands of one class; a dispatcher's serve every call of its site.
        /// </summary>
        public void CoerceRespondTo1() {
            const string script = @"
class C; end
class Symbol; def coerce(o); $k += 1; [o, 1]; end; end
def cmp(v); 1 <=> v; end
$k = 0
p cmp(C.new), cmp(:s)
class C; def respond_to?(n, priv = false); $c += 1 if n == :coerce; super; end; end
$c = 0
p cmp(C.new), cmp(:s), $c, $k
";
            const string expected = @"
nil
0
nil
0
1
2
";
            TestOutput(script, expected);

            // rules only: the same site serves the second cmp(C.new) through the rule of the first
            int saved = LibraryDispatcher.BudgetOverride;
            LibraryDispatcher.BudgetOverride = 0;
            try {
                TestOutput(script, expected);
            } finally {
                LibraryDispatcher.BudgetOverride = saved;
            }
        }

        /// <summary>
        /// Checks that if the same site is used twice and the first use failes on parameter conversion the second use is not affected.
        /// </summary>
        public void MethodCallCaching7() {
            TestOutput(@"
'hello'.send(:slice, nil) rescue puts 'error'
puts 'hello'.send(:slice, 1)
", @"
error
e
");

        }

        /// <summary>
        /// Caching of lookup failures on CLR types must distinguish between static and instance methods.
        /// </summary>
        public void MethodCallCaching8() {
            TestOutput(@"
System::Decimal.+(2) rescue puts 'error'
p System::Decimal.new(1).+(1) rescue p $!
", @"
error
2 (Decimal)
");
        }

        public void Send1() {
            AssertOutput(delegate {
                CompilerTest(@"
class C
  def foo *a
    puts ""C::foo *#{a.inspect}, &#{block_given?}""
  end
  
  alias []= :send
end

x = C.new
q = lambda {}

x.send :foo
x.send :foo, &q
x.send :foo, &nil
x.send :foo, 1
x.send :foo, 1, &q
x.send :foo, 1, &nil
x.send :foo, 1, 2
x.send :foo, 1, 2, &q
x.send :foo, 1, 2, &nil
x.send :foo, 1, 2, 3
x.send :foo, 1, 2, 3, &q
x.send :foo, 1, 2, 3, &nil

x.send *[:foo, 1,2,3]
x.send :foo, 1, *[2,3], &q
x[:foo,*[1,2]] = 3
x[*:foo] = 1
x[] = :foo
", 1, 0);
            }, @"
C::foo *[], &false
C::foo *[], &true
C::foo *[], &false
C::foo *[1], &false
C::foo *[1], &true
C::foo *[1], &false
C::foo *[1, 2], &false
C::foo *[1, 2], &true
C::foo *[1, 2], &false
C::foo *[1, 2, 3], &false
C::foo *[1, 2, 3], &true
C::foo *[1, 2, 3], &false
C::foo *[1, 2, 3], &false
C::foo *[1, 2, 3], &true
C::foo *[1, 2, 3], &false
C::foo *[1], &false
C::foo *[], &false
");
        }

        /// <summary>
        /// Send propagates the current scope.
        /// </summary>
        public void Send2() {
             AssertOutput(delegate {
                CompilerTest(@"
class C
  public
  send :private
  
  def foo
  end   
  
  p C.private_instance_methods(false)
end
");
             }, @"
[:foo]
");
        }

        /// <summary>
        /// instance_variable_get/set/defined? take a Symbol or String name without the conversion site, public_send(:name)
        /// has an overload with no argument list, and Kernel#clone(freeze:) is C# (it was a prelude method with the keyword in
        /// front of the C# one). Names, visibility, keywords and the freeze: errors stay MRI's. Expected output is CRuby 4.0's.
        /// </summary>
        public void Kernel_ReflectionFastPaths1() {
            TestOutput(@"
require 'ruby4'
def show(label)
  r = yield
  puts ""#{label} => #{r.inspect}""
rescue Exception => e
  puts ""#{label} !! #{e.class}: #{e.message}""
end
class Foo
  def initialize; @a = 1; end
  def pub = :pub
  def kw(a: 1) = a
  def args(*a, **k, &b) = [a, k, b&.call]
  def protected_m = :prot
  protected :protected_m
  def priv = :priv
  private :priv
  def call_prot(o) = o.public_send(:protected_m)
  def method_missing(n, *a) = n == :ghost ? [:ghost, a] : super
  def respond_to_missing?(n, p = false) = n == :ghost || super
end
o = Foo.new
show(""ivar_get sym"") { o.instance_variable_get(:@a) }
show(""ivar_get str"") { o.instance_variable_get(""@a"") }
show(""ivar_get missing"") { o.instance_variable_get(:@zz) }
show(""ivar_get bad"") { o.instance_variable_get(:a) }
show(""ivar_get bad str"") { o.instance_variable_get(""@1"") }
show(""ivar_get int"") { o.instance_variable_get(1) }
show(""ivar_get nil"") { o.instance_variable_get(nil) }
class S2 < String; def to_str = ""@b""; end
show(""ivar_get str subclass"") { o.instance_variable_get(S2.new(""@a"")) }
class ToS; def to_str = ""@a""; end
show(""ivar_get to_str"") { o.instance_variable_get(ToS.new) }
show(""ivar_set sym"") { o.instance_variable_set(:@b, 2); o.instance_variables }
show(""ivar_set bad"") { o.instance_variable_set(:b, 2) }
show(""ivar_defined"") { [o.instance_variable_defined?(:@a), o.instance_variable_defined?(""@q"")] }
show(""ivar name err"") { begin; o.instance_variable_get(:bad); rescue NameError => e; [e.name, e.receiver.equal?(o)]; end }
show(""ivar utf8 name"") { o.instance_variable_set(:@ü, 3); o.instance_variable_get(""@ü"") }
show(""public_send pub"") { o.public_send(:pub) }
show(""public_send str"") { o.public_send(""pub"") }
show(""public_send ghost"") { o.public_send(:ghost) }
show(""public_send none"") { o.public_send(:nope) }
show(""public_send blk"") { o.public_send(:args) { 7 } }
show(""public_send kw"") { o.public_send(:kw, a: 5) }
show(""public_send args"") { o.public_send(:args, 1, 2, k: 3) { 4 } }
show(""public_send noname"") { o.public_send }
show(""public_send int"") { o.public_send(1) }
show(""public_send to_str"") { o.public_send(ToS.new) }
show(""public_send **{}"") { o.public_send(:pub, **{}) }
show(""clone"") { c = o.clone; [c.class, c.instance_variable_get(:@a), c.frozen?] }
show(""clone frozen"") { o2 = Foo.new.freeze; [o2.clone.frozen?, o2.clone(freeze: false).frozen?, o2.clone(freeze: nil).frozen?, Foo.new.clone(freeze: true).frozen?] }
show(""clone singleton"") { o3 = Foo.new; def o3.sing = 1; [o3.clone.sing, (o3.dup.sing rescue :nodup)] }
show(""clone bad freeze"") { o.clone(freeze: 1) }
show(""clone bad freeze str"") { o.clone(freeze: ""x"") }
show(""clone unknown"") { o.clone(foo: 1) }
show(""clone unknowns"") { o.clone(foo: 1, bar: 2) }
show(""clone freeze+unknown"") { o.clone(freeze: true, foo: 1) }
show(""clone positional"") { o.clone(1) }
show(""clone hash positional"") { o.clone({freeze: true}) }
show(""clone **{}"") { o.clone(**{}).class }
show(""clone special"") { [1.clone, nil.clone, :a.clone, 1.clone(freeze: true), (1.clone(freeze: false) rescue $!.class)] }
class IC; attr_reader :got; def initialize_clone(o, **kw) = (@got = kw; super); end
show(""initialize_clone kw"") { [IC.new.clone.got, IC.new.clone(freeze: false).got, IC.new.clone(freeze: true).got, IC.new.clone(freeze: nil).got] }
class IC2; def initialize_clone(o) = super; end
show(""initialize_clone no kw"") { [IC2.new.clone.class, (IC2.new.clone(freeze: true) rescue $!.class)] }
show(""clone params"") { [Kernel.instance_method(:clone).parameters, Kernel.instance_method(:clone).arity] }
show(""string clone"") { s = ""x"".freeze; [s.clone.frozen?, s.clone(freeze: false).frozen?] }
", @"
ivar_get sym => 1
ivar_get str => 1
ivar_get missing => nil
ivar_get bad !! NameError: 'a' is not allowed as an instance variable name
ivar_get bad str !! NameError: '@1' is not allowed as an instance variable name
ivar_get int !! TypeError: 1 is not a symbol nor a string
ivar_get nil !! TypeError: nil is not a symbol nor a string
ivar_get str subclass => 1
ivar_get to_str => 1
ivar_set sym => [:@a, :@b]
ivar_set bad !! NameError: 'b' is not allowed as an instance variable name
ivar_defined => [true, false]
ivar name err => [:bad, true]
ivar utf8 name => 3
public_send pub => :pub
public_send str => :pub
public_send ghost => [:ghost, []]
public_send none !! NoMethodError: undefined method 'nope' for an instance of Foo
public_send blk => [[], {}, 7]
public_send kw => 5
public_send args => [[1, 2], {k: 3}, 4]
public_send noname !! ArgumentError: no method name given
public_send int !! TypeError: 1 is not a symbol nor a string
public_send to_str !! NoMethodError: undefined method '@a' for an instance of Foo
public_send **{} => :pub
clone => [Foo, 1, false]
clone frozen => [true, false, true, true]
clone singleton => [1, :nodup]
clone bad freeze !! ArgumentError: unexpected value for freeze: Integer
clone bad freeze str !! ArgumentError: unexpected value for freeze: String
clone unknown !! ArgumentError: unknown keyword: :foo
clone unknowns !! ArgumentError: unknown keywords: :foo, :bar
clone freeze+unknown !! ArgumentError: unknown keyword: :foo
clone positional !! ArgumentError: wrong number of arguments (given 1, expected 0)
clone hash positional !! ArgumentError: wrong number of arguments (given 1, expected 0)
clone **{} => Foo
clone special => [1, nil, :a, 1, ArgumentError]
initialize_clone kw => [{}, {freeze: false}, {freeze: true}, {}]
initialize_clone no kw => [IC2, ArgumentError]
clone params => [[[:key, :freeze]], -1]
string clone => [true, false]
");
        }

        public void AttributeAccessors1() {
            AssertOutput(delegate {
                CompilerTest(@"
class C
  attr_accessor :foo
  alias :bar :foo
  alias :bar= :foo=
end

x = C.new
x.foo = 123
x.bar = x.foo + 1
puts x.foo, x.bar
");
            }, @"
124
124
");
        }

        public void AttributeAccessors2() {
            AssertOutput(() => CompilerTest(@"
class C
  attr_accessor :foo
end

x = C.new
p x.send('foo=', 123)
p x.send('foo')

"), @"
123
123
");
        }

        public void AttributeAccessors3() {
            AssertOutput(() => CompilerTest(@"
class C
  attr_accessor :foo 
  
  alias set_foo foo=
end

c = C.new

c.foo = 1
c.set_foo(*[2])
c.set_foo(3,4) rescue p $!
p c.foo(*[])
p c.foo(1) rescue p $!
"), @"
#<ArgumentError: wrong number of arguments (given 2, expected 1)>
2
#<ArgumentError: wrong number of arguments (given 1, expected 0)>
");
        }

        public void MethodAdded1() {
            AssertOutput(delegate {
                CompilerTest(@"
class Module
  def method_added name    
    puts name
  end
end
");
            }, @"
method_added
");
        }

        public void VisibilityCaching1() {
            AssertOutput(delegate {
                CompilerTest(@"
class C
  def foo
    puts 'foo'
  end

  def method_missing name
    puts 'mm'
  end 
end

x = C.new
4.times do |i|
  $i = i
  class C
    case $i
      when 0; private :foo
      when 1; public :foo
      when 2; private :foo
    end
  end
  x.foo  
end
");
            }, @"
mm
foo
mm
mm
");
        }

        public void VisibilityCaching2() {
            AssertOutput(() => CompilerTest(@"
class B
  def method_missing name; name; end
end

class C < B
  private
  def foo; 'foo:C'; end  
end

class D < C
end

puts D.new.foo

class D
  def foo; 'foo:D'; end  
end

class B
  remove_method :method_missing
end

puts D.new.foo
D.new.bar rescue puts 'error'
"), @"
foo
foo:D
error
");
        }

        /// <summary>
        /// `protected :size' in a subclass leaves an entry that forwards to the inherited public size. A call the
        /// subclass may make must not leave behind a rule (a shared one, a dispatcher) that lets another caller in:
        /// the visibility is the forwarder's, not the method's it reaches.
        /// </summary>
        public void VisibilityCaching3() {
            TestOutput(@"
class PB < Array
  protected :size
  def other(o) = o.size
end
class PR < Object
  def size = 4
end
class PS < PR
  protected :size
  def other(o) = o.size
end
class Unrel
  def call(o) = o.size
end
pb = PB.new([1, 2, 3])
ps = PS.new
puts pb.other(pb), ps.other(ps)
puts((Unrel.new.call(pb) rescue 'nme'), (Unrel.new.call(ps) rescue 'nme'))
puts((pb.size rescue 'nme'), (ps.size rescue 'nme'))
puts pb.respond_to?(:size), pb.send(:size), (pb.public_send(:size) rescue 'nme')
class PB
  public :size
end
puts Unrel.new.call(pb), pb.size
", @"
3
4
nme
nme
nme
nme
false
3
nme
3
3
");
        }

        public void Visibility1() {
            AssertOutput(() => CompilerTest(@"
class A
  def foo
  end
end

module M
  def bar
  end
end

class A
  include M
  
  alias_method :foo, :bar
  
  p instance_method(:foo)           # DeclaringModule of foo should be M
  
  private :foo                      # should make a copy of foo that rewrites the current foo, not define a super-forwarder
  
  alias_method :xxx, :foo           # should find foo
end
", 0, 1), @"
#<UnboundMethod: M#foo(bar)() Visibility1.rb:8>
");
        }

        /// <summary>
        /// public/private/protected define a super-forwarder - a method that calls super.
        /// </summary>
        public void Visibility2A() {
            TestOutput(@"
class A
  private
  def foo
    puts 'A::foo'
  end
end

class B < A
end

class C < B
  public :foo      # declaring module of D#foo is A 
  
  p instance_method(:foo) 
end

class A
  remove_method(:foo)
end

class B
  private
  def foo
    puts 'B::foo'
  end
end

C.new.foo
", @"
#<UnboundMethod: A#foo() Visibility2A.rb:4>
B::foo
");
        }

        public void Visibility2B() {
            TestOutput(@"
module M 
  def foo; puts 'ok'; end
end

class A
  include M
  private :foo
end

class B < A
  include M
  public :foo
end

B.new.foo
", @"
ok
");

            TestOutput(@"
module N 
  def foo; puts 'ok'; end
end

class D
  include N
  private :foo
  public :foo
end

D.new.foo
", @"
ok
");
        }

        public void Visibility2C() {
            TestOutput(@"
module M
  private
  def foo; puts 1; end
end

module N 
  include M
  public :foo               # defines a public super-forwarder that remembers to forward to 'foo'
end

module O
  include N                         
  alias bar foo             # aliases the method N#foo's public super-forwarder reaches, M#foo (rb_alias follows a ZSUPER entry)
  module_function :foo      # defines a module-function that is a copy of M#foo, not N#foo super-forwarder
end

module M
  def foo; puts 2; end           
end

O.foo                       # this works, hence m-f foo is a copy of the real method

class C 
  include O
end
C.new.bar                   # the M#foo the alias was made of, not the new one: as CRuby 4.0
", @"
1
1
");

        }
        
        /// <summary>
        /// Protected visibility and singletons.
        /// </summary>
        public void Visibility3() {
            AssertOutput(() => CompilerTest(@"
c = class C; new; end

class << c
  protected
  def foo; end
end

c.foo rescue p $!
"), @"
#<NoMethodError: protected method 'foo' called for #<C:*>>
", OutputFlags.Match);
        }

        /// <summary>
        /// Protected visibility + caching.
        /// </summary>
        public void Visibility4() {
            AssertOutput(() => CompilerTest(@"
class C
  protected
  def foo
    puts 'foo'
  end
end

class D < C
  def method_missing name
    puts 'mm'
  end
end

class X; end

c,d,x = C.new,D.new,X.new

# test visibility caching (instance_eval makes no singleton class - Ruby 3.2 - so c is reported as an instance):
2.times do
  [[d,c], [c,d], [x,c], [x,d]].each do |s,r| 
    s.instance_eval { r.foo } rescue p $! 
  end
end
"), @"
foo
foo
#<NoMethodError: protected method 'foo' called for an instance of C>
mm
foo
foo
#<NoMethodError: protected method 'foo' called for an instance of C>
mm
", OutputFlags.Match);
        }

        /// <summary>
        /// A singleton class made while a scope runs - lazily, by a def in an instance_eval block - is self's class
        /// from then on, also for the visibility of a protected method called on an explicit receiver, even when an
        /// earlier call in the same scope already asked for self's class.
        /// </summary>
        public void Visibility5() {
            TestOutput(@"
class C; end

o = C.new
p(o.instance_eval {
  me = self
  [1].to_s
  def secret; :a; end
  singleton_class.send(:protected, :secret)
  me.secret
})

p(C.new.instance_exec {
  me = self
  me.to_s
  define_singleton_method(:secret) { :b }
  singleton_class.send(:protected, :secret)
  me.secret
})
", @"
:a
:b
");
        }

        /// <summary>
        /// A compiled protected call guards on the caller's self class, so once self gains a singleton class that
        /// includes the method's module the same site binds again and the call is allowed.
        /// </summary>
        public void Visibility6() {
            TestOutput(@"
module M
  protected
  def foo; :m; end
end
class C; include M; end

s = Object.new
r = C.new
p(s.instance_eval {
  res = []
  2.times do |i|
    res << (r.foo rescue :denied)
    extend(M) if i == 0
  end
  res
})
", @"
[:denied, :m]
");
        }

        /// <summary>
        /// Only a bare `self` may receive a private call: `(self).m` names the same object but is
        /// an ordinary receiver, and raises NoMethodError as in MRI.
        /// </summary>
        public void Visibility7() {
            TestOutput(@"
class C
  def run
    r = []
    r << (self.mv rescue :err)
    r << ((self).mv rescue :err)
    r << (begin; (self).x = 1; rescue NoMethodError; :err; end)
    r << ((self)[0] rescue :err)
    r << (self[0] rescue :err)
    r
  end
  private
  def mv = 1
  def x=(v); end
  def [](i) = :idx
end
p C.new.run
", @"
[1, :err, :err, :err, :idx]
");
        }

        public void ModuleFunctionVisibility1() {
            TestOutput(@"
module M
  private
  def f
  end
  
  module_function :f
end

p M.singleton_methods(false)
p M.private_instance_methods(false)
p M.public_instance_methods(false)
", @"
[:f]
[:f]
[]
");            
        }

        /// <summary>
        /// module_function/private/protected/public doesn't copy a method that is already private/private/protected/public.
        /// </summary>
        public void ModuleFunctionVisibility2() {
            TestOutput(@"
module A
  private
  def pri; end
  protected
  def pro; end
  public
  def pub; end
end

module B
  include A
  module_function :pri
  private :pri
  protected :pro
  public :pub
  
  p private_instance_methods(false)
  p protected_instance_methods(false)
  p public_instance_methods(false)
  p singleton_methods(false)
end
", @"
[]
[]
[]
[:pri]
");
        }

        /// <summary>
        /// define_method copies the given method and gives the copy the visibility the enclosing
        /// scope is in - so a `private' above it makes the copy private, as MRI does.
        /// </summary>
        public void DefineMethodVisibility1() {
            TestOutput(@"
class A
  def foo
    puts 'foo'
  end
end

class B < A
  private
  define_method(:foo, instance_method(:foo)) 
end

B.new.foo rescue p $!

class A
  remove_method :foo
end

B.new.send :foo
", @"
#<NoMethodError: private method 'foo' called for an instance of B>
foo
");
        }

        public void DefineMethodVisibility2B() {
            TestOutput(@"
module M                                              # the inner module is the same module we call define_method on
  1.times do  
    module_function
    M.send :define_method, :a, lambda { }              
    private
    M.send :define_method, :b, lambda { }              
  end
end

module N                                               # the inner module different from the one we call define_method on
  1.times do  
    module_function
    M.send :define_method, :c, lambda { }              
    private
    M.send :define_method, :d, lambda { }               
  end
end

p M.public_instance_methods(false).sort
p M.private_instance_methods(false).sort
p M.singleton_methods.sort
", @"
[:c, :d]
[:a, :b]
[:a]
");
        }

        /// <summary>
        /// private/protected change the visibility of an alias in place, as MRI does: the entry stays the alias
        /// (#original_name), and the method it aliased stays aliased, so neither name warns when it is redefined
        /// or aliased again (ostruct.rb's alias_method of table! warned under -w).
        /// </summary>
        public void AliasVisibilityKeepsAlias1() {
            TestOutput(@"
$w = []
def Warning.warn(m, **) = $w << m[/:(\d+: warning: .*)/, 1]
class D
  def a; end
  alias b a
  private :b
  p instance_method(:b).original_name, instance_method(:b).owner
  def u; end
  alias v u
  private :u
  def u; end
  def t; end
  alias t! t
  protected :t!
  alias_method ""t!"", :t
end
p $w
", @"
:a
D
[]
");
        }

        /// <summary>
        /// "method redefined; discarding old m" and "previous definition of m was here" reach Warning.warn
        /// as one message, as in MRI.
        /// </summary>
        public void MethodRedefinitionWarningMessage1() {
            TestOutput(@"
$n = []
def Warning.warn(m, **) = $n << m.lines.map { |l| l[/:(\d+: warning: .*)/, 1] }
class B
  def m; end
  def m; end
end
p $n
", @"
[[""6: warning: method redefined; discarding old m"", ""5: warning: previous definition of m was here""]]
");
        }

        /// <summary>
        /// alias, alias_method ignore the current scope visibility flags and copy methods with their visibility unmodified.
        /// </summary>
        public void AliasedMethodVisibility1() {
            TestOutput(@"
class A
  def pub; end
  private
  def pri; end
  protected
  def pro; end
end

class B < A
  private
  alias a_pub pub
  protected
  alias a_pri pri
  public
  alias a_pro pro
  
  p public_instance_methods(false).sort
  p private_instance_methods(false).sort
  
  private
  alias_method :am_pub, :pub
  protected
  alias_method :am_pri, :pri
  public
  alias_method :am_pro, :pro
                       
  p public_instance_methods(false).sort
  p private_instance_methods(false).sort
end
", @"
[:a_pub]
[:a_pri]
[:a_pub, :am_pub]
[:a_pri, :am_pri]
");
        }

        public void AttributeAccessorsVisibility1() {
            TestOutput(@"
class C
  1.times {                                       # we need to use visibility flags of the module scope
    private
    attr_accessor :foo
  }   
 
  m = private_instance_methods(false)
  p m.include?(:foo), m.include?(:foo=)
end
", @"
true
true
");
        }

        /// <summary>
        /// The scope's default visibility applies only where the calling frame's self is the
        /// module itself (MRI's rb_vm_cref_in_context). importmap-rails sends attr_accessor to
        /// Rails::Application from the top level of a file, whose default is private.
        /// </summary>
        public void AttributeAccessorsVisibility2() {
            TestOutput(@"
class Box; end
Box.send(:attr_accessor, :a)

class Box
  private
  Box.send(:attr_reader, :c)
end

class Other
  private
  Box.send(:attr_writer, :d)
end

Box.class_eval { private; attr_reader :f }

module Helper
  def self.define(klass)
    klass.send(:attr_reader, :g)
  end
end
Helper.define(Box)

[:a, :a=, :c, :d=, :f, :g].each do |m|
  puts ""#{m} #{Box.public_method_defined?(m) ? 'public' : 'private'}""
end
", @"
a public
a= public
c private
d= public
f private
g public
");
        }

        private string MethodDefinitionInDefineMethodCode1 = @"
class A
  $p = lambda { def foo; end }
end

class B
  define_method :f, &$p    
end

B.new.f

puts A.send(:remove_method, :foo) rescue puts B.send(:remove_method, :foo)
";

        public void MethodDefinitionInDefineMethod1A() {
            AssertOutput(() => CompilerTest(MethodDefinitionInDefineMethodCode1), "A");
        }

        private string MethodDefinitionInDefineMethodCode2 = @"
class B
  define_method :m do    
    def foo; end
  end
end

class A < B
end

A.new.m

puts A.send(:remove_method, :foo) rescue puts B.send(:remove_method, :foo)
";
        public void MethodDefinitionInDefineMethod2A() {
            AssertOutput(() => CompilerTest(MethodDefinitionInDefineMethodCode2), "B");
        }

        private string MethodDefinitionInModuleEvalCode = @"
class A
  $p = lambda { |m| def foo; end }
end

class B
  module_eval(&$p)
end

puts A.send(:remove_method, :foo) rescue puts B.send(:remove_method, :foo)
";

        public void MethodDefinitionInModuleEval1A() {
            AssertOutput(() => CompilerTest(MethodDefinitionInModuleEvalCode), "B");
        }

        public void Scenario_ModuleOps_Methods() {
            AssertOutput(delegate() {
                CompilerTest(@"
class C
  def ifoo
    puts 'ifoo'
  end
end

class << C
  $C1 = self
  
  def foo
    puts 'foo'
  end
end

class C
  alias_method(:bar,:foo) rescue puts 'Error 1'
  instance_method(:foo) rescue puts 'Error 2'
  puts method_defined?(:foo)
  foo
  
  alias_method(:ibar,:ifoo)
  instance_method(:ifoo)
  puts method_defined?(:ifoo)
  ifoo rescue puts 'Error 3'
  
  remove_method(:ifoo)
end

C.new.ifoo rescue puts 'Error 4'
C.new.ibar
");
            }, @"
Error 1
Error 2
false
foo
true
Error 3
Error 4
ifoo
");
        }

        public void Methods1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class C
  def foo a,b
    puts a + b
  end
end

class D < C
end

c = C.new
p m = c.method(:foo)
p u = m.unbind
p n = u.bind(D.new)

m[1,2]
n[1,2]
");
            }, @"
#<Method: C#foo(a, b) Methods1.rb:3>
#<UnboundMethod: C#foo(a, b) Methods1.rb:3>
#<Method: D(C)#foo(a, b) Methods1.rb:3>
3
3
");
        }

        public void MethodDef1() {
            TestOutput(@"
2.times do |i|
  def foo a
    puts a
  end

  foo i
end
", @"
0
1
");
        }

        /// <summary>
        /// Method#inspect and UnboundMethod#inspect are BINARY strings in MRI (method_inspect), unless a part of
        /// them is not ASCII: a method named in UTF-8 gives UTF-8.
        /// </summary>
        public void MethodInspect_Encoding1() {
            TestOutput(@"
class Foo; def a(x, y = 1, *r, k:, &b); end; def é; end; end
o = Object.new
def o.s; end
p method(:p).inspect.encoding, Foo.new.method(:a).inspect.encoding, Foo.instance_method(:a).inspect.encoding
p Foo.new.method(:é).inspect.encoding, o.method(:s).inspect.encoding
p 1.method(:+).inspect.encoding, [].method(:each).unbind.inspect.encoding
", @"
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:UTF-8>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
#<Encoding:BINARY (ASCII-8BIT)>
");
        }

        /// <summary>
        /// Method#inspect writes the module it was looked up on with #inspect and the one that defines the
        /// method, in parentheses, with #to_s (MRI's method_inspect: rb_inspect and PRIsVALUE); both come out
        /// escaped where the default external encoding cannot take a name that is not ASCII.
        /// </summary>
        public void MethodInspect_Modules1() {
            TestOutput(@"
class Café; def b; end; end
class Sub < Café; end
class Loud; def self.inspect = ""LOUD!""; def x; end; end
class LoudSub < Loud; end
class T1; def self.to_s = ""TOS""; def x; end; end
class T1s < T1; end
def s(m) = m.inspect.sub(/ \S+:\d+>\z/, "">"")
puts s(LoudSub.new.method(:x)), s(T1s.new.method(:x)), s(Sub.new.method(:b))
Encoding.default_external = Encoding::US_ASCII
puts s(Sub.new.method(:b)), s(Café.new.method(:b))
Encoding.default_external = Encoding::UTF_8
", @"
#<Method: LOUD!(Loud)#x()>
#<Method: T1s(TOS)#x()>
#<Method: Sub(Café)#b()>
#<Method: Sub(Caf\u00E9)#b()>
#<Method: Caf\u00E9#b()>
");
        }

        /// <summary>
        /// Array#drop, #one? and #freeze, Hash#freeze and String#freeze and #hash are defined on the class, as in MRI,
        /// rather than inherited from Enumerable or Kernel: #owner says so; they behave as before.
        /// </summary>
        public void Methods_OwnedByClass1() {
            TestOutput(@"
require 'ruby4'
p [[Array, :drop], [Array, :one?], [Array, :freeze], [Hash, :freeze], [String, :freeze], [String, :hash]].map { |c, m| c.instance_method(m).owner }
p [1, 2, 3].drop(1), [1].one?, [1, 2].one?(Integer), ([1].drop(-1) rescue $!.message)
class S < String; end
s = ""ab""
p s.hash == ""ab"".hash, S.new(""ab"").hash == ""ab"".hash, s.freeze.frozen?, [1].freeze.frozen?, {}.freeze.frozen?, S.new(""x"").freeze.frozen?
", @"
[Array, Array, Array, Hash, String, String]
[2, 3]
true
false
""attempt to drop negative size""
true
true
true
true
true
true
");
        }

        /// <summary>
        /// The path of a source_location is a frozen string from the fstring table, as MRI's is: two methods
        /// defined under one eval file name answer the same object (CRuby's TestEval#test_eval_location_fstring).
        /// </summary>
        public void Method_SourceLocationFString1() {
            TestOutput(@"
o = Object.new
o.instance_eval 'def foo() end', 'generated code'
o.instance_eval 'def bar() end', 'generated code'
a, b = o.method(:foo).source_location[0], o.method(:bar).source_location[0]
p a.frozen?, a.equal?(b)
pr = o.instance_eval 'proc {}', 'generated code'
p pr.source_location[0].equal?(a)
o.instance_eval 'define_singleton_method(:baz) {}; define_singleton_method(:qux) {}', 'generated code'
c, d = o.method(:baz).source_location[0], o.method(:qux).source_location[0]
p c.frozen?, c.equal?(d), c.equal?(a)
t, u = 1.method(:times).source_location[0], 2.method(:times).source_location[0]
p t.frozen?, t.equal?(u)
", @"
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
        /// A method an IronRuby library file defines where CRuby defines it in an internal file is located there, as a
        /// prelude method is: Pathname's, in &lt;internal:pathname_builtin&gt;.
        /// </summary>
        public void Method_SourceLocationInLibraryFile1() {
            TestOutput(@"
require 'ruby4'; require 'pathname'
p Pathname.instance_method(:+).source_location, Pathname.instance_method(:children).source_location, Pathname.method(:pwd).source_location
", @"
[""<internal:pathname_builtin>"", 665]
[""<internal:pathname_builtin>"", 758]
[""<internal:pathname_builtin>"", 1120]
");
        }

        /// <summary>
        /// An attribute accessor is located where attr_reader, attr_writer or attr_accessor was called, as in MRI (a Struct
        /// member's reader has no location), and in a library file standing in for an internal one of CRuby's, there.
        /// </summary>
        public void Method_SourceLocationOfAttributes1() {
            TestOutput(@"
require 'ruby4'; class A
  attr_reader :x
  attr_accessor :y
end
p A.instance_method(:x).source_location[1], A.instance_method(:y=).source_location[1], A.instance_method(:y).source_location[1], Struct.new(:a).instance_method(:a).source_location
require 'pathname'
p Pathname.instance_method(:path).source_location
", @"
3
4
4
nil
[""<internal:pathname_builtin>"", 205]
");
        }

        /// <summary>
        /// Method#inspect shows the parameter list for library methods and attribute accessors
        /// too, as MRI does ("_" for a required parameter with no name); a rule-generator method
        /// such as Class#new takes any arguments and says so in its arity.
        /// </summary>
        public void MethodInspect_LibraryParameters1() {
            TestOutput(@"
class Foo; attr_accessor :a; end
puts 1.method(:+).inspect, [].method(:push).inspect, Foo.method(:new).inspect
puts Foo.new.method(:a).inspect.sub(/ \S+:\d+>/, '>'), Foo.new.method(:a=).inspect.sub(/ \S+:\d+>/, '>')
p Foo.method(:new).arity, Foo.method(:new).parameters, 1.method(:send).arity, Foo.method(:allocate).arity
", @"
#<Method: Integer#+(_)>
#<Method: Array#push(*)>
#<Method: #<Class:Foo>(Class)#new(*)>
#<Method: Foo#a()>
#<Method: Foo#a=(_)>
-1
[[:rest]]
-1
0
");
        }

        /// <summary>
        /// A core method reports what MRI's does. One MRI writes in C has the arity of its C function and no parameter
        /// names: the number it takes if that is fixed, else -1 and [[:rest]] (Integer#round was -1 less one per mandatory
        /// parameter, BasicObject#method_missing -2). One MRI writes in Ruby has MRI's parameters (Kernel#Integer).
        /// </summary>
        public void MethodArity_CoreMethods1() {
            TestOutput(@"
p 1.method(:round).arity, 1.method(:round).parameters, 1.method(:+).arity, 1.method(:+).parameters
p [].method(:push).arity, Kernel.instance_method(:respond_to?).arity, BasicObject.instance_method(:method_missing).arity
p method(:Integer).arity, method(:Integer).parameters
puts method(:Integer).inspect.sub(/ \S+:\d+>/, '>'), Process.method(:clock_gettime).inspect, method(:define_singleton_method).inspect
p Array.instance_method(:first).arity, Array.instance_method(:first).parameters, ''.method(:unpack).parameters
", @"
-1
[[:rest]]
1
[[:req]]
-1
-1
-1
-2
[[:req, :arg], [:opt, :base], [:key, :exception]]
#<Method: Object(Kernel)#Integer(arg, base=..., exception: ...)>
#<Method: Process.clock_gettime(*)>
#<Method: Object(Kernel)#define_singleton_method(*)>
-1
[[:opt, :n]]
[[:req, :fmt], [:key, :offset]]
");
        }

        /// <summary>
        /// Arguments library methods took fewer of than MRI's: Numeric#round and friends a number of digits, Symbol#match a
        /// position, Kernel#autoload? the inherit flag; printf prints nothing for none, method_missing wants a name.
        /// Thread.exit takes no thread (that is Thread.kill).
        /// </summary>
        public void MethodArity_LibraryArguments1() {
            TestOutput(@"
class N < Numeric; def to_f; 12.3456; end; end
n = N.new
p n.round(2), n.round(-1), n.round(1, half: :even), n.floor(2), n.ceil(2), n.truncate(2)
p :abcb.match(/b/, 2).begin(0), :abcb.match('b', 2) { |m| m.begin(0) }
p autoload?(:Foo, false), Object.autoload?(:Foo, false)
p printf
[-> { autoload?(:Foo, false, 1) }, -> { :a.match(/a/, 1, 2) }, -> { n.round(1, 2) }, -> { method_missing },
 -> { Thread.exit(1) }].each { |l| p((l.call rescue $!)) }
", @"
12.35
10
12.3
12.34
12.35
12.34
3
3
nil
nil
nil
#<ArgumentError: wrong number of arguments (given 3, expected 1..2)>
#<ArgumentError: wrong number of arguments (given 3, expected 1..2)>
#<ArgumentError: wrong number of arguments (given 2, expected 0..1)>
#<ArgumentError: no method name given>
#<ArgumentError: wrong number of arguments (given 1, expected 0)>
");
        }

        /// <summary>
        /// A core method the prelude writes in Ruby reports what MRI's C function takes, no Ruby parameters of its own: the
        /// private copies of Process's module functions have the singleton's arity and no source location; Range#first is
        /// (*). Arguments counted as MRI counts them: Kernel#warn knows only uplevel: and category:, IO.read takes 1..4,
        /// Kernel#open converts the path first, ARGF#readlines counts at the end of input too. Windows has no
        /// initgroups: there it is NotImplementedError, (*) as CRuby's rb_f_notimplement is.
        /// </summary>
        public void MethodArity_PreludeMethods1() {
            TestOutput(@"
require 'ruby4'
p Process.instance_method(:egid).arity, Process.instance_method(:initgroups).parameters, Process.instance_method(:egid).source_location
p (1..2).method(:first).arity, (1..2).method(:first).parameters, method(:warn).parameters
puts (1..2).method(:first).inspect
class E; include Enumerable; def each(*a); yield a.size; yield 9; end; end
r = []; E.new.reverse_each(1, 2) { |x| r << x }; p r
p Encoding::UTF_8._dump
[-> { warn('x', a: 1) }, -> { warn('x', a: 1, b: 2) }, -> { (1..3).first(1, 2) }, -> { (1..3).last(1, 2) },
 -> { (1..3).min(1, 2) }, -> { (1..3).max(1, 2) }, -> { (1..3).count(1, 2) }, -> { IO.read },
 -> { IO.read(__FILE__, 1, 2, 3, 4) }, -> { IO.read(__FILE__, 1, 2, 3) }, -> { open(1, 2, 3, 4) },
 -> { Process.clock_getres }, -> { ARGF.readlines(1, 2, 3) }, -> { Thread.each_caller_location(1, 2, 3) {} },
].each { |l| p((l.call rescue $!)) }
", @"
0
" + (Environment.OSVersion.Platform == PlatformID.Win32NT ? "[[:rest]]" : "[[:req], [:req]]") + @"
nil
-1
[[:rest]]
[[:rest, :msgs], [:key, :uplevel], [:key, :category]]
#<Method: Range#first(*)>
[9, 2]
""UTF-8""
#<ArgumentError: unknown keyword: :a>
#<ArgumentError: unknown keywords: :a, :b>
#<ArgumentError: wrong number of arguments (given 2, expected 1)>
#<ArgumentError: wrong number of arguments (given 2, expected 1)>
#<ArgumentError: wrong number of arguments (given 2, expected 1)>
#<ArgumentError: wrong number of arguments (given 2, expected 1)>
#<ArgumentError: wrong number of arguments (given 2, expected 1)>
#<ArgumentError: wrong number of arguments (given 0, expected 1..4)>
#<ArgumentError: wrong number of arguments (given 5, expected 1..4)>
#<ArgumentError: wrong number of arguments (given 3, expected 0..2)>
#<TypeError: no implicit conversion of Integer into String>
#<ArgumentError: wrong number of arguments (given 0, expected 1..2)>
#<ArgumentError: wrong number of arguments (given 3, expected 0..2)>
#<ArgumentError: wrong number of arguments (given 3, expected 0..2)>
");
        }

        /// <summary>
        /// A method body is skimmed past at load time and bridged when first called. Since prism cd76b0d1
        /// a SymbolNode's content location is no longer optional; the skimmer still read it as optional,
        /// so every node after a symbol in a method body was read from the wrong offset ("Unknown prism
        /// node type", IndexOutOfRangeException) - mspec, for one, could not start.
        /// </summary>
        public void MethodDef_SymbolInBody1() {
            TestOutput(@"
def sym = :start
def syms
  [:a, :""b c"", %s(d), :e]
end
def call(x)
  [x, :after]
end
p sym, syms, call(:before)
", @"
:start
[:a, :""b c"", :d, :e]
[:before, :after]
");
        }

        /// <summary>
        /// A method with keyword parameters but no **rest binds the keywords of a call that passed none from one
        /// shared empty keyword hash (RubyOps.GetOmittedKeywordArguments) rather than a new one per call. Its
        /// prologue only reads it: what it binds, the errors it raises - a missing or an unknown keyword, a Hash
        /// passed positionally, keywords landing in a positional, **nil - and what super and eval("super") pass
        /// on are as before, in the generic body and in the specialized one, and on several threads at once.
        /// The output is CRuby 4.0's.
        /// </summary>
        public void KeywordsOmitted1() {
            TestOutput(@"
require 'ruby4'
class K
  def m(a, k: 1, j: a) = [a, k, j]
  def r(a, k:, j: 2) = [a, k, j]
  def n(a, **nil) = a
  def e(k: 1) = k
end
class S < K
  def m(a, k: 5, j: 6) = super
  def e(k: 7) = [super, eval(""super"")]
end
o = K.new; s = S.new
def try = yield rescue ""#{$!.class}: #{$!.message}""
60.times do |i|
  r = [o.m(i), o.m(i, j: 3), s.m(i), o.e, s.e, o.n(i)]
  p r if i % 30 == 0
end
p try { o.r(1) }
p try { o.m(1, {x: 1}) }
p try { o.m({k: 2}) }
p try { o.m(k: 2) }
p try { o.e(z: 1) }
p try { o.e({k: 2}) }
p try { o.n(1, k: 1) }
p try { o.r(1, {k: 1}) }
t = 4.times.map { |n| Thread.new { 2000.times.map { |i| o.m(i).sum + o.e }.sum } }
p t.map(&:value).uniq
", @"
[[0, 1, 0], [0, 1, 3], [0, 5, 6], 1, [7, 7], 0]
[[30, 1, 30], [30, 1, 3], [30, 5, 6], 1, [7, 7], 30]
""ArgumentError: missing keyword: :k""
""ArgumentError: wrong number of arguments (given 2, expected 1)""
[{k: 2}, 1, {k: 2}]
""ArgumentError: wrong number of arguments (given 0, expected 1)""
""ArgumentError: unknown keyword: :z""
""ArgumentError: wrong number of arguments (given 1, expected 0)""
""ArgumentError: no keywords accepted""
""ArgumentError: wrong number of arguments (given 2, expected 1; required keyword: k)""
[4002000]
");
        }

        /// <summary>
        /// __callee__ in a method define_method made answers the name it was called by, an alias's, as in CRuby, on the first
        /// calls and on a compiled rule alike, through Method#call and send too; __method__ answers the definition's name.
        /// </summary>
        public void DefineMethodCallee1() {
            TestOutput(@"
class C
  define_method(:dm) { __callee__ }
  alias_method :am, :dm
  alias am2 dm
  define_method(:dm2) { |x = 1| [__method__, __callee__] }
  alias_method :am3, :dm2
  def m = __callee__
  alias_method :ma, :m
end
c = C.new
p c.dm, c.am, c.am2, c.dm2, c.am3, c.ma, c.method(:am).call, c.send(:am), c.public_send(:am3, 2)
r = nil; 3000.times { r = [c.am, c.am3] }; p r
", @"
:dm
:am
:am2
[:dm2, :dm2]
[:dm2, :am3]
:ma
:am
:am
[:dm2, :am3]
[:am, [:dm2, :am3]]
");
        }

        /// <summary>
        /// __method__ in a class body is nil, even in a class opened by an eval in a method or a class << self in a method
        /// body; a block keeps its method (CRuby's TestMethod#test_callee).
        /// </summary>
        public void CurrentMethod_ClassBody1() {
            TestOutput(@"
def m1
  eval(""class TestCallee; __method__; end"")
end
def m2
  class << self; __method__; end
end
def m3
  eval(""class TestCallee; [1].map { __method__ }; end"")
end
def m4
  String.class_eval { __method__ }
end
p m1, m2, m3, m4
", @"
nil
nil
[nil]
:m4
");
        }

        /// <summary>
        /// The methods attr_reader, attr_writer and attr_accessor make are located where that was called, an alias
        /// of one too (CRuby's TestProc#test_attr_source_location).
        /// </summary>
        public void AttrAccessor_SourceLocation1() {
            TestOutput(@"
base = __LINE__
class Foo
  attr_reader :r
  attr_writer :w
  attr_accessor :a
end
p Foo.instance_method(:r).source_location[1] - base, Foo.instance_method(:w=).source_location[1] - base
p Foo.instance_method(:a).source_location[1] - base, Foo.instance_method(:a=).source_location[1] - base
p Foo.new.method(:r).source_location[0] == __FILE__
class Foo
  alias rr r
end
p Foo.instance_method(:rr).source_location[1] - base
", @"
2
3
4
4
true
2
");
        }
    }
}
