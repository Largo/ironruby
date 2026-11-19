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

namespace IronRuby.Tests {
    public partial class Tests {
        public void RubyForLoop1() {
            AssertOutput(delegate() {
                CompilerTest(@"
for a in [1,2,3]
    x = 'ok'
    print a
end

print x         # x visible here, for-loop doesn't define a scope
");
            }, "123ok");
        }

        public void WhileLoop1() {
            AssertOutput(delegate() {
                CompilerTest(@"
i = 0
x = while i < 4 do 
  puts i
  i = i + 1
end
puts x
");
            }, @"
0
1
2
3

");
        }

        /// <summary>
        /// Break in a while loop.
        /// </summary>
        public void LoopBreak1() {
            AssertOutput(delegate() {
                CompilerTest(@"
i = 3
x = while i > 0 do 
  puts i
  if i == 2 then
    break
  end
  i = i - 1
end
puts x
");
            }, @"
3
2

");
        }

        /// <summary>
        /// Break with a value in a while loop.
        /// </summary>
        public void LoopBreak2() {
            AssertOutput(delegate() {
                CompilerTest(@"
i = 3
x = while i > 0 do 
  puts i
  if i == 2 then
    break 'foo'
  end
  i = i - 1
end
puts x
");
            }, @"
3
2
foo
");
        }

        /// <summary>
        /// Loop break from within class declaration.
        /// </summary>
        public void LoopBreak3() {
            AssertOutput(delegate() {
                CompilerTest(@"
i = 0
while i < 5 do
  puts i

  class C
    puts 'in C'
    break
  end
  
  i = i + 1
end
");
            }, @"
0
in C
");
        }

        /// <summary>
        /// Redo in a while loop.
        /// </summary>
        public void LoopRedo1() {
            AssertOutput(delegate() {
                CompilerTest(@"
i = 3
j = 2
x = while i > 0 do 
  puts i
  if i == 2 and j > 0 then
    j = j - 1
    redo
  end
  i = i - 1
end
puts x
");
            }, @"
3
2
2
2
1

");
        }

        /// <summary>
        /// Next in a while loop.
        /// </summary>
        public void LoopNext1() {
            AssertOutput(delegate() {
                CompilerTest(@"
i = 3
j = 2
x = while i > 0 do 
  puts i
  if i == 2 and j > 0 then
    j = j - 1
    next 'foo'
  end
  i = i - 1
end
puts x
");
            }, @"
3
2
2
2
1

");
        }

        public void Scenario_RubyUntilLoop1() {
            AssertOutput(delegate() {
                CompilerTest(@"
i = 1
until i > 3 do
  puts i
  i = i + 1
end
");
            }, @"
1
2
3");
        }

        public void Scenario_WhileLoopCondition1() {
            AssertOutput(delegate() {
                CompilerTest(@"
def w x
  while x; p x; break; end
end

w []
w 0
w 1
w nil
w true
w false
");
            }, @"
[]
0
1
true
");
        }

        public void PostTestWhile1() {
            AssertOutput(delegate() {
                CompilerTest(@"
begin
  puts 1
end while (puts 2)
");
            }, @"
1
2
");
        }

        public void PostTestUntil1() {
            AssertOutput(delegate() {
                CompilerTest(@"
begin
  puts 1
end until (puts(2); true)
");
            }, @"
1
2
");
        }

        public void WhileModifier1() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts 1 while (puts 2)
");
            }, @"
2
");
        }

        public void UntilModifier1() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts 1 until (puts(2); true)
");
            }, @"
2
");
        }

        public void WhileModifier2() {
            AssertOutput(delegate() {
                CompilerTest(@"
$i = false
def c
  puts 'c'
  $i = !$i 
end

def x
  puts 'x'
end

(x) while c
");
            }, @"
c
x
c
");
        }

        public void UntilModifier2() {
            AssertOutput(delegate() {
                CompilerTest(@"
$i = true
def c
  puts 'c'
  $i = !$i 
end

def x
  puts 'x'
end

(x) until c
");
            }, @"
c
x
c
");
        }

        /// <summary>
        /// Array#each_index outlined with its block by -X:OSR (BlockLoopKind.EachIndex): the length is read
        /// afresh every step, as rb_ary_each_index does, so a pop or a push under the loop ends it where CRuby
        /// does; an element of another type, break, next, a raise and its backtrace frame, and a subclass's own
        /// each_index. The output is CRuby 4.0's.
        /// </summary>
        public void BlockLoopEachIndex1() {
            TestOutput(@"
require 'ruby4'
def sum(a); s = 0; a.each_index { |i| s += i * 3 + a[i] }; s; end
a = (0...5000).to_a
p sum(a), sum([1, 2, 3])
a[4000] = 0.5
p sum(a)
a[4000] = nil
p((sum(a) rescue $!.class))
b = (0...5000).to_a
s = 0
b.each_index { |i| s += i; b.pop if i == 3000 }
p s, b.size
s = 0
b.each_index { |i| s += i; b.push(1) if i == 4000 }
p s, b.size
p(b.each_index { |i| break i * 2 if i == 4500 })
c = 0
b.each_index { |i| next if i.odd?; c += 1 }
p c
def raiser(a); s = 0; a.each_index { |i| s += 10 / (a.size - 1 - i) }; end
begin
  raiser(a)
rescue ZeroDivisionError => e
  p e.backtrace_locations[0, 3].map(&:label)
end
k = Class.new(Array) { def each_index; yield :sub; self; end }
r = []
k.new(a).each_index { |i| r << i }
p r
", @"
49990000
15
49986000.5
TypeError
12492501
4999
12497500
5000
9000
2500
[""Integer#/"", ""block in Object#raiser"", ""Array#each_index""]
[:sub]
");
        }

        /// <summary>
        /// -X:JIT: a `raise' in a typed method body is a deopt, and the generic body, run again from the start, is
        /// what raises (JitCompiler.EmitRaise): the exception, its message and its frame are those of a method that
        /// was never compiled, an instance variable assigned before the raise is assigned once (such a body is not
        /// compiled at all), a `raise' of the class's own is called, and a method raising on every other call goes
        /// on giving the right answers when its typed body is retired. The output is CRuby 4.0's.
        /// </summary>
        public void JitRaise1() {
            TestOutput(@"
require 'ruby4'
def g(n)
  raise ArgumentError, 'negative' if n < 0
  n + 1
end
def u(x) = x || raise('none')
class B
  attr_reader :v, :n
  def initialize; @v = 0; @n = 0; end
  def set(v)
    raise RangeError, 'big' if v > 100
    @v = v
  end
  def count(v)
    @n += 1
    raise 'after' if v < 0
    v
  end
  def check(v)
    raise 'own' if v < 0
    v
  end
end
b = B.new
100.times { |i| g(i); u(i); b.set(i); b.count(i); b.check(i) }
def show
  p yield
rescue => e
  puts ""#{e.class}: #{e.message} in #{e.backtrace_locations[0].label}""
end
show { g(-1) }
show { g(-(2**70)) }
show { g(2**70) == 2**70 + 1 }
show { u(nil) }
show { b.set(101) }
show { [b.set(7), b.v] }
n = b.n
show { b.count(-1) }
p b.n - n
class B; private def raise(*) = :mine; end
show { b.check(-1) }
s = 0
1000.times { |i| begin; s += g(i.odd? ? -1 : i); rescue ArgumentError; s -= 1; end }
p s
", @"
ArgumentError: negative in Object#g
ArgumentError: negative in Object#g
true
RuntimeError: none in Object#u
RangeError: big in B#set
[7, 7]
RuntimeError: after in B#count
1
-1
249500
");
        }

        /// <summary>
        /// A global variable read or assigned in a specialized method or an outlined loop (JitCompiler.EmitGlobalRead,
        /// EmitGlobalWrite): the value it holds now, whatever it is, through an alias too; what an assignment stores
        /// is what a read sees, and trace_var still sees every assignment. A special variable, an undefined one, or
        /// one the loop both reads and assigns keeps the loop generic. The output is CRuby 4.0's.
        /// </summary>
        public void JitGlobals1() {
            TestOutput(@"
require 'ruby4'
$g = 3
def gm(n) = $g + n
def gl(m)
  i = 0; s = 0
  while i < m
    s = $g
    i += 1
  end
  s
end
p 100.times.map { |i| gm(i) }.sum
p gl(10_000)
$g = 7
p gm(1), gl(100)
$g = 2**70
p gm(1), gl(100)
$g = ""str""
p gl(100)
alias $h $g
$h = :via_alias
p gl(100)
p((gm(""x"") rescue $!.class))
def gs(m)
  i = 0; s = nil
  while i < m
    s = $stdout
    i += 1
  end
  s.equal?(STDOUT)
end
p gs(10_000)
def gu(m)
  i = 0; s = 1
  while i < m
    s = $undefined_here
    i += 1
  end
  s
end
$VERBOSE = nil
p gu(10_000)
$t = 0
th = Thread.new { 1000.times { |k| $t = k } }
th.join
p gl(10), $t
def gw(m)
  i = 0
  while i < m
    $w = i * 1_000_000
    i += 1
  end
  $w
end
p gw(10_000)
$cnt = 0
def grw(m)
  i = 0
  while i < m
    $cnt = $cnt + 1
    i += 1
  end
  $cnt
end
p grw(10_000), grw(10_000)
traced = []
trace_var(:$w) { |v| traced << v }
p gw(20_000), traced.size, traced.last
untrace_var(:$w)
p gw(5), traced.size
def mw(v) = ($w2 = v)
p 100.times.map { |i| mw(i) }.sum, $w2
", @"
5250
3
8
7
1180591620717411303425
1180591620717411303424
""str""
:via_alias
NoMethodError
true
nil
:via_alias
999
9999000000
10000
20000
19999000000
20000
19999000000
4000000
20000
4950
99
");
        }

        /// <summary>
        /// -X:JITCalls (a prototype, off by default): a method the JIT compiles calls the typed bodies of the
        /// other methods it calls on self directly. What the callee's entry would have guarded falls to the
        /// caller's: a callee redefined, overridden in a subclass, deopting, or passed a type it was not
        /// compiled for still gives CRuby 4.0's output.
        /// </summary>
        public void JitCalls1() {
            int bound = IronRuby.Runtime.Jit.JitRuntime.DirectCallBodies;
            var engine = IronRuby.Ruby.CreateEngine((setup) => { setup.Options["JITCalls"] = true; });
            AreEqual(engine.CreateScriptSourceFromString(JitCallsScript, "jitcalls.rb", Microsoft.Scripting.SourceCodeKind.File).Execute().ToString(),
                JitCallsExpected);
            // the output is the same when nothing is bound: tot's call of acc, a callee with a loop, is one
            // the inliner never takes, and Shape#area's of side is another
            Assert(IronRuby.Runtime.Jit.JitRuntime.DirectCallBodies >= bound + 2);
            bound = IronRuby.Runtime.Jit.JitRuntime.DirectCallBodies;
            AreEqual(Engine.CreateScriptSourceFromString(JitCallsScript, "jitcalls.rb", Microsoft.Scripting.SourceCodeKind.File).Execute().ToString(),
                JitCallsExpected);
            // and without the switch nothing is
            Assert(IronRuby.Runtime.Jit.JitRuntime.DirectCallBodies == bound);
        }

        /// <summary>
        /// -X:JITMethods (a prototype, off by default): the method JIT's typed bodies as static methods of a runtime
        /// assembly, in each of its modes, alone and with -X:JITCalls, whose direct calls are then calls of those
        /// methods. The tree compiler is IronRuby.JitEmit.dll, which this project references so that it sits next
        /// to IronRuby.dll; without it the switch would compile as before, so the test checks that bodies were emitted.
        /// </summary>
        public void JitMethods1() {
            var modes = new[] { "run", "run+", "run,tiered", "run,tiered+", "collect+", "dynamic+", "run,entry,readonly+" };
            foreach (string mode in modes) {
                int emitted = IronRuby.Runtime.Jit.JitMethodEmitter.Emitted;
                int failed = IronRuby.Runtime.Jit.JitMethodEmitter.Failed;
                var engine = IronRuby.Ruby.CreateEngine((setup) => {
                    setup.Options["JITMethods"] = mode.TrimEnd('+');
                    // with -X:JITCalls
                    if (mode.EndsWith("+")) { setup.Options["JITCalls"] = true; }
                });
                AreEqual(engine.CreateScriptSourceFromString(JitCallsScript, "jitmethods.rb", Microsoft.Scripting.SourceCodeKind.File).Execute().ToString(),
                    JitCallsExpected);
                Assert(IronRuby.Runtime.Jit.JitMethodEmitter.Emitted > emitted);
                Assert(IronRuby.Runtime.Jit.JitMethodEmitter.Failed == failed);
            }
        }

        /// <summary>
        /// The census (IronRuby.jit_census, JitCensus; Util/perf/census.rb): what the light frames and the method JIT make
        /// of each method of a file that is parsed and not run. The verdicts are the ones a method's first call gets
        /// (MethodDefinition.TransformBody, JitStub.Wrap), so one that changes here has changed for programs as well:
        /// `never' is the parameter list's or the screen's refusal, `compiles' a typed body that needs no profile,
        /// `maybe' a body the screen passes and the profile decides.
        /// </summary>
        public void JitCensus1() {
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ir-census-" + System.Guid.NewGuid().ToString("N") + ".rb");
            System.IO.File.WriteAllText(path, @"
$census_ran = true
class Point
  def add(a, b) = a + b
  def each; yield @x; end
  def log(*messages) = messages
  def safe
    @x.fetch
  rescue StandardError
    nil
  end
  def dist(o) = @x - o.x
  def self.zero = 0
end
def top = puts(1)
");
            try {
                TestOutput(@"
IronRuby.jit_census(['" + path.Replace('\\', '/') + @"']).each do |m|
  p [""#{m[:module]}#{m[:singleton] ? '.' : '#'}#{m[:name]}"", m[:line], m[:light], m[:light_why], m[:jit], m[:jit_stage], m[:jit_why], m[:jit_types]]
end
p defined?($census_ran)
p IronRuby.jit_census(['/no/such/census.rb']).map { |m| m.key?(:error) }
", @"
[""Point#add"", 4, true, nil, ""compiles"", nil, nil, ""Int""]
[""Point#each"", 5, true, nil, ""never"", ""parameters"", ""uses its block"", nil]
[""Point#log"", 6, true, nil, ""never"", ""parameters"", ""rest parameter"", nil]
[""Point#safe"", 7, false, ""rescue, else or ensure"", ""never"", ""screen"", ""Body"", nil]
[""Point#dist"", 12, true, nil, ""maybe"", ""emit"", ""call: x/0"", nil]
[""Point.zero"", 13, true, nil, ""compiles"", nil, nil, """"]
[""Object#top"", 15, true, nil, ""never"", ""screen"", ""MethodCall puts (self)"", nil]
nil
[true]
");
            } finally {
                System.IO.File.Delete(path);
            }
        }

        // Callers and callees made hot, then probed where a direct call has to give way; the output is CRuby 4.0's.
        private const string JitCallsScript = @"
def fib(k) = k < 2 ? k : fib(k - 1) + fib(k - 2)
def sq(x) = x * x
def norm2(x, y) = sq(x) + sq(y)
def sum(n)
  s = 0; i = 0
  while i < n
    s += norm2(i, 7)
    i += 1
  end
  s
end
def small?(k) = k < 2
def fibh(k) = small?(k) ? k : fibh(k - 1) + fibh(k - 2)
def quot(a, b) = a / b
def ratio(a, b) = quot(a, b) + 1
def acc(n)
  s = 0; i = 0
  while i < n
    s += sq(i)
    i += 1
  end
  s
end
def tot(n) = acc(n) + 1
class Shape
  def scale = 2
  def side(x) = x * scale
  def area(x) = side(x) * side(x)
end
class Wide < Shape
  def scale = 3
end
r = []
100.times { r << sum(50) << fibh(15) << ratio(10, 3) << Shape.new.area(4) << tot(50) }
r = r.uniq
r << norm2(4_000_000_000, 4_000_000_000) << norm2(1.5, 2)
r << (ratio(1, 0) rescue $!.class)
r << Wide.new.area(4)
Object.send(:remove_method, :sq)
def sq(x) = x + 1
r << sum(50) << norm2(1, 2) << tot(50)
Object.send(:remove_method, :small?)
def small?(k) = k < 3
r << fibh(15) << fib(20)
r.join(',')
";
        private const string JitCallsExpected = "42875,610,4,64,40426,32000000000000000000,6.25,ZeroDivisionError,144,1675,5,1276,987,6765";
    }
}
