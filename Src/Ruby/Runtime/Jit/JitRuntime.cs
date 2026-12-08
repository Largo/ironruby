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
    /// A specialized body never does anything observable before an operation that can deopt
    /// (JitCompiler.NoteDeopt) - so the entry stub answers a deopt by re-running the generic
    /// body from the top. That is why there is no mid-body state materialization here: the
    /// compiler refuses to specialize any body for which restarting would be visible.
    /// </summary>
    [Serializable]
    internal sealed class JitDeoptException : Exception {
        internal static readonly JitDeoptException Instance = new JitDeoptException();
        private JitDeoptException() : base("IronRuby JIT deoptimization") { }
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
        internal static int Specialized, Rejected, Deopts, ScreenRejected;

        /// <summary>Call site binds that called a settled stub's target directly (JitStub.GetCallTarget).</summary>
        internal static int DirectBinds;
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
                Console.Error.WriteLine("[jit] specialized={0} rejected={1} screen-rejected={2} deopts={3} direct-binds={4} compile={5:F1}ms",
                    Specialized, Rejected, ScreenRejected, Deopts, DirectBinds,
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
        //
        // Add and subtract (int and long) are not called at all: JitCompiler emits the same
        // check inline (EmitCheckedInt, EmitCheckedLong), because the .NET JIT's inliner does not
        // reliably take a helper with a throw in it into a large dynamic method, and then every
        // `+' in a hot loop is a call. These stay as the reference for what that code computes.
        // The rest are small and marked for inlining; their cold path is DeoptSignal.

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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MulInt(int a, int b) {
            long r = (long)a * b;
            int i = (int)r;
            if (i != r) { throw DeoptSignal(); }
            return i;
        }

        /// <summary>Ruby Integer#/ is floor division and raises on a zero divisor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int DivInt(int a, int b) {
            if (b == 0 || (a == Int32.MinValue && b == -1)) { throw DeoptSignal(); }
            int q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0))) { q--; }
            return q;
        }

        /// <summary>Ruby Integer#% takes the sign of the divisor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ModInt(int a, int b) {
            if (b == 0 || (a == Int32.MinValue && b == -1)) { throw DeoptSignal(); }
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

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long MulLong(long a, long b) {
            long low;
            long high = Math.BigMul(a, b, out low);
            // The 128-bit product fits in 64 bits iff the high half is the sign extension.
            if (high != (low >> 63)) { throw DeoptSignal(); }
            return low;
        }

        /// <summary>Ruby Integer#/ is floor division and raises on a zero divisor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long DivLong(long a, long b) {
            if (b == 0 || (a == Int64.MinValue && b == -1)) { throw DeoptSignal(); }
            long q = a / b;
            if ((a % b != 0) && ((a < 0) != (b < 0))) { q--; }
            return q;
        }

        /// <summary>Ruby Integer#% takes the sign of the divisor.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long ModLong(long a, long b) {
            if (b == 0 || (a == Int64.MinValue && b == -1)) { throw DeoptSignal(); }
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
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int DemoteToInt(long v) {
            if (v < Int32.MinValue || v > Int32.MaxValue) { throw DeoptSignal(); }
            return (int)v;
        }

        public static double DivDouble(double a, double b) {
            return a / b;
        }

        /// <summary>
        /// Ruby Float#% takes the sign of the divisor (IEEE remainder does not), and a zero
        /// divisor raises ZeroDivisionError rather than giving NaN - so it deopts, and the generic
        /// body raises it.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double ModDouble(double a, double b) {
            if (b == 0.0) { throw DeoptSignal(); }
            double m = a % b;
            if (m != 0.0 && ((m < 0.0) != (b < 0.0))) { m += b; }
            return m;
        }

        /// <summary>
        /// Integer &lt;=&gt; Float, exactly: a long beyond 2^53 does not convert to a double without
        /// rounding, so comparing the converted value would call 2**53 + 1 equal to 2.0**53, which
        /// Ruby does not. -1, 0 or 1 as a is less than, equal to or greater than b; 2 when b is
        /// NaN, which compares false every way but !=.
        /// </summary>
        public static int CompareLongDouble(long a, double b) {
            if (Double.IsNaN(b)) { return 2; }
            if (b >= 9223372036854775808.0) { return -1; }      // 2^63: above every long
            if (b < -9223372036854775808.0) { return 1; }       // below -2^63
            // -2^63 <= b < 2^63, so its integral part is a long, exactly.
            double t = Math.Truncate(b);
            long bl = (long)t;
            if (a < bl) { return -1; }
            if (a > bl) { return 1; }
            double frac = b - t;
            return (frac > 0.0) ? -1 : (frac < 0.0) ? 1 : 0;
        }

        // ---- shifts ----------------------------------------------------------------------
        // Integer#<< and #>>: a negative count shifts the other way, a left shift that outgrows
        // an Int64 is a Bignum (deopt), a right shift is a floor division by 2**n.

        public static long ShiftLeftLong(long a, long n) {
            if (n < 0) {
                if (n == Int64.MinValue) { throw DeoptSignal(); }
                return ShiftRightLong(a, -n);
            }
            if (a == 0) { return 0; }
            if (n >= 63) { throw DeoptSignal(); }
            long r = a << (int)n;
            if ((r >> (int)n) != a) { throw DeoptSignal(); }
            return r;
        }

        public static long ShiftRightLong(long a, long n) {
            if (n < 0) {
                if (n == Int64.MinValue) { throw DeoptSignal(); }
                return ShiftLeftLong(a, -n);
            }
            if (n >= 64) { return (a < 0) ? -1 : 0; }
            return a >> (int)n;
        }

        /// <summary>Integer#-@ on an Int64: only Int64.MinValue has no negation that fits.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long NegateLong(long a) {
            if (a == Int64.MinValue) { throw DeoptSignal(); }
            return -a;
        }

        // ---- arrays ----------------------------------------------------------------------
        // a[i], a[i] = v and a.size on an Array, for the one receiver the compiler checked the
        // methods of: a plain RubyArray - not a subclass, which may override them. The compiler
        // makes sure at compile time that Array#[], #[]= and #size are the library's and that no
        // Array has a singleton method of that name; anything that changes either bumps the
        // global method version the entry checks. Everything outside the plain case - another
        // class, a frozen array, an index a[i] = v would have to grow the array for or raise on -
        // deopts, and the generic code does what Ruby does.

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object ArrayGet(object a, int i) {
            var array = a as RubyArray;
            if (array == null || array.GetType() != typeof(RubyArray)) { throw DeoptSignal(); }
            int n = array.Count;
            if (i < 0) { i += n; }
            return ((uint)i < (uint)n) ? array[i] : null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object ArraySet(object a, int i, object value) {
            var array = a as RubyArray;
            if (array == null || array.GetType() != typeof(RubyArray) || array.IsFrozen) { throw DeoptSignal(); }
            int n = array.Count;
            if (i < 0) { i += n; }
            if ((uint)i >= (uint)n) { throw DeoptSignal(); }
            array[i] = value;
            return value;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ArraySize(object a) {
            var array = a as RubyArray;
            if (array == null || array.GetType() != typeof(RubyArray)) { throw DeoptSignal(); }
            return array.Count;
        }

        // ---- Ruby truthiness and object state --------------------------------------------

        public static bool IsTruthy(object obj) {
            return (obj is bool) ? (bool)obj : obj != null;
        }

        /// <summary>
        /// A body or loop that writes self's instance variables is only entered while self is not
        /// frozen: the write would raise FrozenError from inside the typed code, where neither the
        /// backtrace nor, for a loop, the locals would be what the generic code shows. Nothing in
        /// a typed body can freeze self, so one check on the way in is enough.
        /// </summary>
        public static bool IsFrozen(RubyContext/*!*/ context, object self) {
            return context.IsObjectFrozen(self);
        }

        public static double PowDouble(double a, double b) {
            return Math.Pow(a, b);
        }

        internal static Exception Deopt() {
            Deopts++;
            return JitDeoptException.Instance;
        }

        /// <summary>
        /// The cold path of every inline guard: `throw DeoptSignal()'. Kept out of line so the
        /// hot path the JIT inlines is a compare and a branch.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Exception/*!*/ DeoptSignal() {
            return Deopt();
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

        // ---- instance variables without a scope ------------------------------------------

        // Each `@x` in a compiled body has an inline cache of its own: the same shape-checked fast
        // path as the interpreter's and the DLR compiler's (see RubyInstanceData).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object GetIVar(RubyContext/*!*/ context, object self, InstanceVariableSite/*!*/ site) {
            // RubyOps.ReadInstanceVariable's hit, small enough to inline into a typed loop: an
            // object whose slot array has the shape the site last saw. Everything else - no
            // ivars yet, another shape, a module, a CLR object - takes the full path.
            var obj = self as RubyObject;
            if (obj != null) {
                var data = obj._instanceData;
                if (data != null) {
                    object[] slots = data._ivars;
                    var entry = site.Cache;
                    if (RubyInstanceData.ShapeOf(slots) == entry.Shape) {
                        return RubyInstanceData.GetSlot(slots, entry.Index);
                    }
                }
            }
            return RubyOps.ReadInstanceVariable(context, self, site);
        }

        public static object SetIVar(RubyContext/*!*/ context, object self, object value, InstanceVariableSite/*!*/ site) {
            return RubyOps.WriteInstanceVariable(context, self, value, site);
        }

        // ---- backtraces ------------------------------------------------------------------

        /// <summary>
        /// A frame of JIT-generated code: a specialized method's entry ("jitentry$"), its typed
        /// body ("jit$"), an outlined loop ("osrjit$") - dynamic methods, with no declaring type.
        /// The Ruby backtrace leaves them out, as it leaves out the DLR's own rule frames.
        /// </summary>
        internal static bool IsJitFrame(MethodBase/*!*/ method) {
            if (method.DeclaringType != null) { return false; }
            string name = method.Name;
            return name.StartsWith("jit$", StringComparison.Ordinal)
                || name.StartsWith("jitentry$", StringComparison.Ordinal)
                || name.StartsWith("osrjit$", StringComparison.Ordinal);
        }

        // ---- reflection handles the compiler emits ---------------------------------------

        internal static MethodInfo/*!*/ M(string/*!*/ name) {
            return typeof(JitRuntime).GetMethod(name, BindingFlags.Public | BindingFlags.Static);
        }
    }
}
