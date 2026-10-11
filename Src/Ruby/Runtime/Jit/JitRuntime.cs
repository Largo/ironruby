/* ****************************************************************************
 *
 * -X:JIT - an experimental ZJIT-style method JIT for IronRuby.
 *
 * Runtime support: the deoptimization signal, the guarded arithmetic helpers the
 * specialized code calls, and the reflection handles the compiler emits.
 *
 * ***************************************************************************/

using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using IronRuby.Builtins;
using Microsoft.Scripting.Runtime;

namespace IronRuby.Runtime.Jit {
    /// <summary>
    /// Thrown by specialized code when an assumption it was compiled under no longer holds
    /// (Fixnum arithmetic overflowing into Bignum, a division by zero that has to raise).
    ///
    /// A specialized body is only ever produced for a *pure* method - one that cannot be
    /// observed part way through - so the entry stub answers a deopt by re-running the generic
    /// body from the top. That is why there is no mid-body state materialization here: the
    /// compiler refuses to specialize any body for which restarting would be visible.
    /// </summary>
    [Serializable]
    internal sealed class JitDeoptException : Exception {
        internal static readonly JitDeoptException Instance = new JitDeoptException();
        private JitDeoptException() : base("IronRuby JIT deoptimization") { }
    }

    /// <summary>
    /// The element writes the current iteration of an outlined loop has made (JitRuntime.IndexSet*),
    /// newest last. A deopt hands the loop back at the top of the iteration and the generic loop
    /// re-runs it, so before that the writes are taken back, newest first, and every array and
    /// hash the iteration touched is exactly as it was when the iteration began. Nothing else can
    /// have seen the values in between: the specialized code calls no Ruby code. A loop that
    /// writes gets one log per entry, reset at the top of every iteration.
    /// </summary>
    public sealed class JitUndoLog {
        private struct Entry {
            internal object Target;     // RubyArray or Hash
            internal object Old;
            internal int Position;
        }

        /// <summary>
        /// An iteration writing more elements than this deopts (taking back what it wrote) rather
        /// than keep growing the log, so the log stays bounded whatever the loop nest looks like.
        /// </summary>
        private const int MaxEntries = 1 << 16;

        private Entry[] _entries;
        private int _count;

        public bool IsFull {
            get { return _count >= MaxEntries; }
        }

        public void Reset() {
            _count = 0;
        }

        internal void Record(object/*!*/ target, int position, object old) {
            if (_entries == null) {
                _entries = new Entry[8];
            } else if (_count == _entries.Length) {
                Array.Resize(ref _entries, _entries.Length * 2);
            }
            ref Entry e = ref _entries[_count++];
            e.Target = target;
            e.Old = old;
            e.Position = position;
        }

        public void Rollback() {
            for (int i = _count - 1; i >= 0; i--) {
                ref Entry e = ref _entries[i];
                var array = e.Target as RubyArray;
                if (array != null) {
                    array.RestoreElement(e.Position, e.Old);
                } else {
                    ((Hash)e.Target).RestoreValue(e.Position, e.Old);
                }
            }
            _count = 0;
        }
    }

    /// <summary>
    /// Runtime helpers called from JIT-compiled code, plus the global kill switch.
    /// </summary>
    public static class JitRuntime {
        /// <summary>
        /// Set when something the JIT cannot reason about shows up (refinements). Specialized
        /// code checks it on entry, so turning it on deoptimizes every specialization at once.
        /// </summary>
        internal static bool Disabled;

        /// <summary>IR_JIT_VERBOSE=1 traces what gets specialized and what is rejected.</summary>
        internal static readonly bool Verbose = Environment.GetEnvironmentVariable("IR_JIT_VERBOSE") == "1";

        /// <summary>
        /// Statistics, printed by -X:JITStats.
        /// </summary>
        internal static int Specialized, Rejected, Deopts, Invalidations, ScreenRejected;
        internal static long CompileTicks;

        /// <summary>
        /// Which node kinds the static pre-screen turned methods away on. Only collected under
        /// IR_JIT_VERBOSE: it is how a JitCompiler.Emit case the screen has not been told about
        /// becomes visible - the newly supported node kind sits at the top of this histogram.
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<string, int> _screenReasons =
            Verbose ? new System.Collections.Generic.Dictionary<string, int>() : null;

        /// <summary>A method the pre-screen decided could never compile, so it was never wrapped.</summary>
        internal static void RecordScreenRejection(string nodeKind) {
            ScreenRejected++;
            if (_screenReasons == null) { return; }
            lock (_screenReasons) {
                int n;
                _screenReasons.TryGetValue(nodeKind ?? "?", out n);
                _screenReasons[nodeKind ?? "?"] = n + 1;
            }
        }

        internal static void Disable() {
            Disabled = true;
        }

        private static int _statsHooked;

        /// <summary>With IR_JIT_VERBOSE=1, print what the JIT did on the way out.</summary>
        internal static void HookStats() {
            if (!Verbose || System.Threading.Interlocked.Exchange(ref _statsHooked, 1) != 0) { return; }
            AppDomain.CurrentDomain.ProcessExit += (s, e) => {
                Console.Error.WriteLine("[jit] specialized={0} rejected={1} screen-rejected={2} deopts={3} invalidations={4} compile={5:F1}ms",
                    Specialized, Rejected, ScreenRejected, Deopts, Invalidations,
                    CompileTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                PrintScreenReasons();
            };
        }

        /// <summary>
        /// The pre-screen's histogram, most frequent first. A node kind JitCompiler.Emit has
        /// since learned to compile showing up here is the screen having fallen behind it.
        /// </summary>
        private static void PrintScreenReasons() {
            if (_screenReasons == null || _screenReasons.Count == 0) { return; }
            var reasons = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, int>>(_screenReasons);
            reasons.Sort((a, b) => b.Value.CompareTo(a.Value));
            var text = new System.Text.StringBuilder("[jit] screen rejected:");
            for (int i = 0; i < reasons.Count && i < 8; i++) {
                text.AppendFormat(" {0}={1}", reasons[i].Key, reasons[i].Value);
            }
            Console.Error.WriteLine(text.ToString());
        }

        // ---- integer arithmetic with overflow deopt -------------------------------------
        // An Integer is an Int32 while it fits in one, an Int64 while it fits in that, and a
        // BigInteger beyond. The specialized code carries the first two unboxed, so all of its
        // integer arithmetic happens in long: two ints can be added, subtracted or multiplied
        // in 64 bits with no check at all, and only an operation with a long operand needs one.
        //
        // Overflow out of Int64 deopts rather than producing a BigInteger. Producing one would
        // make the static type of every arithmetic result `object', which is to say no
        // specialization at all; the deopt is one predictable branch per operation and happens
        // at most once per specialized region.

        // The int-in, int-out shapes. `a + b' on two ints is a long, but where it is stored
        // straight back into an int local the whole thing is one operation with one check, and
        // the compiler fuses it back into these rather than widen and narrow around a check.

        public static int AddInt(int a, int b) {
            long r = (long)a + b;
            int i = (int)r;
            if (i != r) { throw Deopt(); }
            return i;
        }

        public static int SubInt(int a, int b) {
            long r = (long)a - b;
            int i = (int)r;
            if (i != r) { throw Deopt(); }
            return i;
        }

        public static int MulInt(int a, int b) {
            long r = (long)a * b;
            int i = (int)r;
            if (i != r) { throw Deopt(); }
            return i;
        }

        /// <summary>Ruby Integer#/ is floor division and raises on a zero divisor.</summary>
        public static int DivInt(int a, int b) {
            if (b == 0 || (a == Int32.MinValue && b == -1)) { throw Deopt(); }
            int q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0))) { q--; }
            return q;
        }

        /// <summary>Ruby Integer#% takes the sign of the divisor.</summary>
        public static int ModInt(int a, int b) {
            if (b == 0 || (a == Int32.MinValue && b == -1)) { throw Deopt(); }
            int m = a % b;
            if (m != 0 && ((m < 0) != (b < 0))) { m += b; }
            return m;
        }

        public static long AddLong(long a, long b) {
            long r = unchecked(a + b);
            // Signed overflow iff both operands differ in sign from the result.
            if (((a ^ r) & (b ^ r)) < 0) { throw Deopt(); }
            return r;
        }

        public static long SubLong(long a, long b) {
            long r = unchecked(a - b);
            // Signed overflow iff the operands differ in sign and the result differs from a.
            if (((a ^ b) & (a ^ r)) < 0) { throw Deopt(); }
            return r;
        }

        public static long MulLong(long a, long b) {
            long low;
            long high = Math.BigMul(a, b, out low);
            // The 128-bit product fits in 64 bits iff the high half is the sign extension.
            if (high != (low >> 63)) { throw Deopt(); }
            return low;
        }

        /// <summary>Ruby Integer#/ is floor division and raises on a zero divisor.</summary>
        public static long DivLong(long a, long b) {
            if (b == 0 || (a == Int64.MinValue && b == -1)) { throw Deopt(); }
            long q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0))) { q--; }
            return q;
        }

        /// <summary>Ruby Integer#% takes the sign of the divisor.</summary>
        public static long ModLong(long a, long b) {
            if (b == 0 || (a == Int64.MinValue && b == -1)) { throw Deopt(); }
            long m = a % b;
            if (m != 0 && ((m < 0) != (b < 0))) { m += b; }
            return m;
        }

        /// <summary>
        /// The one representation rule, as the specialized code sees it: a value that fits in an
        /// Int32 IS an Int32, boxed from the small-integer cache. Every long that leaves the
        /// specialized region - a return value, a store back into a locals tuple, an ivar write -
        /// goes through here, which is what keeps #hash, #eql?, #equal? and Hash keys right for a
        /// value the JIT produced. Mirrors ClrInteger.Narrow, which lives in the other assembly.
        /// </summary>
        public static object/*!*/ NarrowLong(long v) {
            return (v >= Int32.MinValue && v <= Int32.MaxValue)
                ? ScriptingRuntimeHelpers.Int32ToObject((Int32)v) : (object)v;
        }

        /// <summary>Is this boxed value one the unboxed long representation can carry?</summary>
        public static bool IsIntegral(object value) {
            return value is int || value is long;
        }

        public static long ToLong(object value) {
            return (value is int) ? (long)(int)value : (long)value;
        }

        /// <summary>
        /// A long flowing into a slot the specialization typed as int - an int local, an int
        /// parameter of a self-call. It only fits when the value fits, and if it does not the
        /// Ruby value has genuinely grown past Int32: deopt and let the generic body carry it.
        /// </summary>
        public static int DemoteToInt(long v) {
            if (v < Int32.MinValue || v > Int32.MaxValue) { throw Deopt(); }
            return (int)v;
        }

        public static double DivDouble(double a, double b) {
            return a / b;
        }

        /// <summary>Ruby Float#% takes the sign of the divisor (IEEE remainder does not).</summary>
        public static double ModDouble(double a, double b) {
            double m = a % b;
            if (m != 0.0 && ((m < 0.0) != (b < 0.0))) { m += b; }
            return m;
        }

        public static double PowDouble(double a, double b) {
            return Math.Pow(a, b);
        }

        internal static Exception Deopt() {
            Deopts++;
            return JitDeoptException.Instance;
        }

        // ---- safe points -----------------------------------------------------------------

        /// <summary>
        /// The back-edge safe point of an outlined (OSR) loop. A specialized copy keeps the Ruby
        /// locals in CLR locals, so it must not let a Thread#raise escape from the middle of
        /// itself - the tuples would be left holding the values from the loop's entry. Instead
        /// it hands the loop back at the iteration boundary, through the deopt path that already
        /// stores the locals home, and the generic loop's own safe point (RubyUtils.SafePoint,
        /// first thing on its back edge) delivers the exception. OsrLoopSite.Run does not count
        /// this as a failed specialization.
        ///
        /// For a JIT-specialized *method* body use RubyUtils.SafePoint instead: a deopt there
        /// re-runs the whole method generically, and an interrupt can simply be thrown.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void OsrSafePoint() {
            if (RubyUtils.IsSafePointRequested) {
                throw SafePointDeopt();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Exception/*!*/ SafePointDeopt() {
            return JitDeoptException.Instance;
        }

        // ---- guards ----------------------------------------------------------------------

        /// <summary>
        /// The entry guard: the global method version has not moved since specialization and
        /// nothing has globally disabled the JIT. Any def/undef/alias/include/singleton-method
        /// anywhere bumps RubyModule's global method version, so this one check covers method
        /// redefinition, overriding in a subclass, and singleton methods.
        /// </summary>
        public static bool VersionOk(int snapshot) {
            return !Disabled && RubyModule.GlobalMethodVersion == snapshot;
        }

        /// <summary>An entry guard of an outlined loop did not hold; hand the loop back.</summary>
        public static object OsrGuardFailed(string/*!*/ what) {
            if (Osr.OsrLoopSite.Verbose) { Console.Error.WriteLine("[osr]   guard failed: {0}", what); }
            return Osr.OsrLoopSite.Retry;
        }

        /// <summary>
        /// A local does not hold the CLR type the copy was built for. That is a different answer
        /// from a plain guard failure: the usual reason is that an accumulator grew out of Int32
        /// and is now a long, so a copy built over the types it holds *now* would run. The site
        /// rebuilds one, a bounded number of times.
        /// </summary>
        public static object OsrTypeGuardFailed(string/*!*/ what) {
            if (Osr.OsrLoopSite.Verbose) { Console.Error.WriteLine("[osr]   type guard failed: {0}", what); }
            return Osr.OsrLoopSite.Retype;
        }

        /// <summary>A loop read a local it has not written in this run: it holds nil.</summary>
        public static Exception/*!*/ OsrUnsetSlot() {
            return Deopt();
        }

        public static RubyClass/*!*/ ClassOf(RubyContext/*!*/ context, object self) {
            IRubyObject obj = self as IRubyObject;
            return obj != null ? obj.ImmediateClass : context.GetImmediateClassOf(self);
        }

        // ---- element reads in an outlined loop -------------------------------------------
        // `a[i]' and `h[k]' on a receiver the specialization does not type: the helper checks
        // the receiver's class itself. Whatever it cannot answer exactly the way Array#[] or
        // Hash#[] would - a receiver of any other class (subclasses included: they may override
        // #[]), an index that is not an Integer, a miss on a Hash with a default proc, a key whose
        // #eql? would have to be asked - deopts, and the generic loop re-runs the iteration. The
        // compiler only emits these once JitCompiler.RequireBuiltinIndex has passed, and the
        // entry's global method version guard keeps that true while the copy runs.

        public static object IndexInt(object recv, int index) {
            if (recv != null) {
                Type type = recv.GetType();
                if (type == typeof(RubyArray)) {
                    return ((RubyArray)recv).GetElementOrNil(index);
                }
                if (type == typeof(Hash)) {
                    var hash = (Hash)recv;
                    object value;
                    bool decided;
                    if (hash.TryGetValueNoDispatch(null, index, true, out value, out decided)) {
                        return value;
                    }
                    if (decided) {
                        return HashMiss(hash);
                    }
                }
            }
            throw Deopt();
        }

        public static object IndexLong(object recv, long index) {
            if (index >= Int32.MinValue && index <= Int32.MaxValue) {
                return IndexInt(recv, (int)index);
            }
            // An Array index that needs a long is past either end of any array.
            if (recv != null && recv.GetType() == typeof(RubyArray)) {
                return null;
            }
            throw Deopt();
        }

        public static object IndexObj(object recv, object key) {
            if (key is int) {
                return IndexInt(recv, (int)key);
            }
            if (recv != null && key != null && recv.GetType() == typeof(Hash) &&
                (key is RubySymbol || key.GetType() == typeof(MutableString))) {
                var hash = (Hash)recv;
                object value;
                bool decided;
                if (hash.TryGetValueNoDispatch(key, 0, false, out value, out decided)) {
                    return value;
                }
                if (decided) {
                    return HashMiss(hash);
                }
            }
            throw Deopt();
        }

        /// <summary>
        /// Hash#[] answers #default(key) on a miss: the default value, or what the default proc
        /// returns - Ruby code, which the generic loop runs.
        /// </summary>
        private static object HashMiss(Hash/*!*/ hash) {
            if (hash.DefaultProc != null) {
                throw Deopt();
            }
            return hash.DefaultValue;
        }

        // ---- element writes in an outlined loop ------------------------------------------
        // `a[i] = v' and `h[k] = v' where the element is already there: an Array index inside the
        // array, a Hash key already present (found without asking Ruby), neither frozen. The old
        // value goes into the iteration's undo log first, so that a deopt later in the same
        // iteration can put it back before the generic loop re-runs the iteration. Every other
        // case - growing the array, adding a key, a frozen receiver, a subclass - deopts before
        // anything has changed, and Array#[]= / Hash#[]= do it for real.

        public static object IndexSetInt(object recv, int index, object value, JitUndoLog/*!*/ log) {
            if (recv != null && !log.IsFull) {
                Type type = recv.GetType();
                int position;
                object old;
                if (type == typeof(RubyArray)) {
                    var array = (RubyArray)recv;
                    if (array.TryReplaceElement(index, value, out position, out old)) {
                        log.Record(array, position, old);
                        return value;
                    }
                } else if (type == typeof(Hash)) {
                    var hash = (Hash)recv;
                    if (hash.TryReplaceValueNoDispatch(null, index, true, value, out position, out old)) {
                        log.Record(hash, position, old);
                        return value;
                    }
                }
            }
            throw Deopt();
        }

        public static object IndexSetLong(object recv, long index, object value, JitUndoLog/*!*/ log) {
            if (index >= Int32.MinValue && index <= Int32.MaxValue) {
                return IndexSetInt(recv, (int)index, value, log);
            }
            throw Deopt();
        }

        public static object IndexSetObj(object recv, object key, object value, JitUndoLog/*!*/ log) {
            if (key is int) {
                return IndexSetInt(recv, (int)key, value, log);
            }
            if (recv != null && key != null && !log.IsFull && recv.GetType() == typeof(Hash) &&
                (key is RubySymbol || key.GetType() == typeof(MutableString))) {
                var hash = (Hash)recv;
                int position;
                object old;
                if (hash.TryReplaceValueNoDispatch(key, 0, false, value, out position, out old)) {
                    log.Record(hash, position, old);
                    return value;
                }
            }
            throw Deopt();
        }

        // ---- untyped operands of numeric operators ---------------------------------------
        // An element read is untyped, but the operator it meets says what it has to be: an
        // Integer next to an Integer, any Integer or Float next to a Float (where Ruby converts
        // the Integer). Anything else deopts. A long beyond 2**53 has no exact double, and
        // Integer/Float comparisons are exact in Ruby, so it deopts too.

        public static long ObjToLong(object value) {
            if (value is int) {
                return (int)value;
            }
            if (value is long) {
                return (long)value;
            }
            throw Deopt();
        }

        public static double ObjToDouble(object value) {
            if (value is double) {
                return (double)value;
            }
            if (value is int) {
                return (int)value;
            }
            if (value is long) {
                long l = (long)value;
                if (l >= -(1L << 53) && l <= (1L << 53)) {
                    return l;
                }
            }
            throw Deopt();
        }

        // ---- instance variables without a scope ------------------------------------------

        // Each `@x` in a compiled body has an inline cache of its own: the same shape-checked fast
        // path as the interpreter's and the DLR compiler's (see RubyInstanceData).
        public static object GetIVar(RubyContext/*!*/ context, object self, InstanceVariableSite/*!*/ site) {
            return RubyOps.ReadInstanceVariable(context, self, site);
        }

        public static object SetIVar(RubyContext/*!*/ context, object self, object value, InstanceVariableSite/*!*/ site) {
            return RubyOps.WriteInstanceVariable(context, self, value, site);
        }

        // ---- reflection handles the compiler emits ---------------------------------------

        internal static MethodInfo/*!*/ M(string/*!*/ name) {
            return typeof(JitRuntime).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        }
    }
}
