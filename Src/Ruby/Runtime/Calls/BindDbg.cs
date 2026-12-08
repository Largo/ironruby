// TEMPORARY bind instrumentation (bindcost track). Do not commit.
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace IronRuby.Runtime.Calls {
    internal static class BindDbg {
        internal static readonly int Level = Environment.GetEnvironmentVariable("IR_BINDDBG") != null ? Int32.Parse(Environment.GetEnvironmentVariable("IR_BINDDBG")) : 0;
        internal static long TPre, TPreMiss, TShared, TSharedMiss, TLight, TAll;
        internal static int NAll, NPre, NShared, NLight, NOther;
        [ThreadStatic] internal static int Depth;
        internal static readonly Dictionary<string, int> RuleKinds = new Dictionary<string, int>();
        static BindDbg() {
            if (Level > 0) AppDomain.CurrentDomain.ProcessExit += (s, e) => Dump();
        }
        internal static double Ms(long t) { return t * 1000.0 / Stopwatch.Frequency; }
        internal static void Rule(string kind) {
            lock (RuleKinds) { int n; RuleKinds.TryGetValue(kind, out n); RuleKinds[kind] = n + 1; }
        }
        internal static void Dump() {
            Console.Error.WriteLine(String.Format(
                "BINDSTATS binds={0} all={1:F1}ms pre={2}/{3:F1}ms premiss={4:F1}ms shared={5}/{6:F1}ms sharedmiss={7:F1}ms light={8}/{9:F1}ms other={10}",
                NAll, Ms(TAll), NPre, Ms(TPre), Ms(TPreMiss), NShared, Ms(TShared), Ms(TSharedMiss), NLight, Ms(TLight), NOther));
            if (Level > 1) {
                var l = new List<KeyValuePair<string, int>>(RuleKinds);
                l.Sort((a, b) => b.Value.CompareTo(a.Value));
                foreach (var kv in l) Console.Error.WriteLine("BINDRULEKIND " + kv.Value + " " + kv.Key);
            }
        }
    }
}
