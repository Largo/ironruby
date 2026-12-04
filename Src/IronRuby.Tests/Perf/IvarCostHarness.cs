/* ****************************************************************************
 *
 * The bound for Docs/embedded-ivars.md: what an object's instance variables cost to make and to read in today's layout
 * (a RubyObject, its RubyInstanceData made on the first variable, and the slot array whose element 0 is the shape) against
 * a prototype that keeps the shape and the first slots in the object itself.
 *
 *   dotnet build Src/IronRuby.Tests/IronRuby.Tests.csproj -c Release -p:IronRubyTargetFrameworks=net10.0
 *   Src/IronRuby.Tests/bin/Release/net10.0/IronRuby.Tests /ivarcost [N]
 *
 * Not a test: the driver runs it only for /ivarcost (Driver.Main). The prototype is an allocation and a read, nothing more:
 * no runtime code uses it. The class and the shape are real ones, taken from Ruby objects; each step is timed in a loop with
 * a Stopwatch, best of five after a warm-up, with the bytes it allocates. Then `P3.new` and a read of `@b` end to end.
 *
 * ***************************************************************************/

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Hosting;

namespace IronRuby.Tests.Perf {
    internal static class IvarCostHarness {
        private const string Source = @"
class P3; def initialize; @a = 1; @b = 2; @c = 3; end; attr_reader :b; end
class P6; def initialize; @a = 1; @b = 2; @c = 3; @d = 4; @e = 5; @f = 6; end; end
def iv_new3(n); i = 0; while i < n; P3.new; i += 1; end; end
def iv_new6(n); i = 0; while i < n; P6.new; i += 1; end; end
def iv_read(o, n); i = 0; s = 0; while i < n; s += o.b; i += 1; end; s; end
";

        [InlineArray(4)]
        internal struct Slots4 { private object _e0; }

        // The prototype: the class, the rare state (object id, frozen, singleton - RubyInstanceData's other fields), the shape,
        // and four slots, in one object.
        internal sealed class Embedded {
            internal readonly RubyClass Class;
            internal object Rare;
            internal object Shape;
            internal Slots4 Slots;
            internal Embedded(RubyClass cls) { Class = cls; }
        }

        // The other layout the design weighs: RubyInstanceData's fields in the object, the slot array kept as it is.
        internal sealed class Merged {
            internal readonly RubyClass Class;
            internal object[] Ivars;
            internal int ObjectId;
            internal bool Frozen;
            internal Merged(RubyClass cls) { Class = cls; Ivars = InstanceVariableShape.EmptySlots; }
        }

        internal static void Run(string[] args) {
            int n = (args.Length > 1) ? Int32.Parse(args[1]) : 10_000_000;
            if (n < 10) {
                // the end-to-end lines run n / 10 iterations, and each line divides by its count
                Console.Error.WriteLine("/ivarcost N: N is the number of iterations, at least 10 (default 10000000)");
                Environment.ExitCode = 1;
                return;
            }
            var engine = IronRuby.Ruby.CreateEngine();
            engine.Execute(Source);
            var p3 = (RubyObject)(object)engine.Execute("P3.new");
            var cls = p3.ImmediateClass;
            object[] liveSlots = p3._instanceData._ivars;
            var shape = (InstanceVariableShape)liveSlots[0];
            object one = 1, two = 2, three = 3;

            Console.WriteLine("ivar cost, {0} iterations, best of 5 (ns and bytes per iteration)", n);
            Console.WriteLine("  shape {0} variables, today's slot array {1} elements", shape.Count, liveSlots.Length);

            Report("make: RubyObject + RubyInstanceData + slots, published by CAS (today)", n, k => {
                object last = null;
                for (int i = 0; i < k; i++) {
                    var o = new RubyObject(cls);
                    var slots = new object[liveSlots.Length];
                    slots[0] = shape; slots[1] = one; slots[2] = two; slots[3] = three;
                    var d = new RubyInstanceData();
                    d._ivars = slots;
                    Interlocked.CompareExchange(ref o._instanceData, d, null);
                    last = o;
                }
                return last;
            });
            Report("make: one object, shape and four slots embedded, published by CAS (prototype)", n, k => {
                object last = null;
                for (int i = 0; i < k; i++) {
                    var e = new Embedded(cls);
                    e.Slots[0] = one; e.Slots[1] = two; e.Slots[2] = three;
                    Interlocked.CompareExchange(ref e.Shape, shape, null);
                    last = e;
                }
                return last;
            });
            Report("make: one object, embedded, published by a release write", n, k => {
                object last = null;
                for (int i = 0; i < k; i++) {
                    var e = new Embedded(cls);
                    e.Slots[0] = one; e.Slots[1] = two; e.Slots[2] = three;
                    Volatile.Write(ref e.Shape, shape);
                    last = e;
                }
                return last;
            });
            Report("make: instance data merged into the object, slot array kept, published by CAS", n, k => {
                object last = null;
                for (int i = 0; i < k; i++) {
                    var m = new Merged(cls);
                    var slots = new object[liveSlots.Length];
                    slots[0] = shape; slots[1] = one; slots[2] = two; slots[3] = three;
                    Interlocked.CompareExchange(ref m.Ivars, slots, InstanceVariableShape.EmptySlots);
                    last = m;
                }
                return last;
            });
            Report("make: RubyObject alone (no variables)", n, k => {
                object last = null;
                for (int i = 0; i < k; i++) { last = new RubyObject(cls); }
                return last;
            });

            var emb = new Embedded(cls);
            emb.Slots[0] = one; emb.Slots[1] = two; emb.Slots[2] = three;
            Volatile.Write(ref emb.Shape, shape);
            object target = p3;
            object embTarget = emb;
            Report("read @b: today's cached read (type test, data, slots, acquire of element 0, slot)", n, k => {
                long s = 0;
                for (int i = 0; i < k; i++) {
                    if (target is RubyObject o) {
                        var d = o._instanceData;
                        if (d != null) {
                            object[] slots = d._ivars;
                            if (Volatile.Read(ref slots[0]) == shape) { s += (int)slots[2]; }
                        }
                    }
                }
                return s;
            });
            Report("read @b: embedded (type test, acquire of the shape, slot)", n, k => {
                long s = 0;
                for (int i = 0; i < k; i++) {
                    if (embTarget is Embedded e && Volatile.Read(ref e.Shape) == shape) { s += (int)e.Slots[1]; }
                }
                return s;
            });

            Console.WriteLine();
            foreach (var name in new[] { "new3", "new6" }) { ReportRuby(engine, String.Format("iv_{0}({{0}})", name), "end to end: " + name, n / 10); }
            engine.Execute("$o = P3.new");
            ReportRuby(engine, "iv_read($o, {0})", "end to end: o.b (attr_reader, the caller's loop included)", n / 10);
        }

        private static void Report(string label, int n, Func<int, object> body) {
            body(n / 10);
            body(n / 10);
            double best = Double.MaxValue;
            long bytes0 = GC.GetAllocatedBytesForCurrentThread();
            for (int round = 0; round < 5; round++) {
                var sw = Stopwatch.StartNew();
                GC.KeepAlive(body(n));
                sw.Stop();
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1e6 / n);
            }
            Console.WriteLine("  {0,-86} {1,7:F1} ns {2,5} B", label, best, (GC.GetAllocatedBytesForCurrentThread() - bytes0) / (5L * n));
        }

        private static void ReportRuby(ScriptEngine engine, string format, string label, int n) {
            engine.Execute(String.Format(format, n / 10));
            engine.Execute(String.Format(format, n / 10));
            double best = Double.MaxValue;
            string code = String.Format(format, n);
            long bytes0 = GC.GetAllocatedBytesForCurrentThread();
            for (int round = 0; round < 5; round++) {
                var sw = Stopwatch.StartNew();
                engine.Execute(code);
                sw.Stop();
                best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1e6 / n);
            }
            Console.WriteLine("  {0,-86} {1,7:F1} ns {2,5} B", label, best, (GC.GetAllocatedBytesForCurrentThread() - bytes0) / (5L * n));
        }
    }
}
