/* ****************************************************************************
 *
 * -X:JIT / -X:OSR: the runtime half of the library intrinsics specialized code calls instead of
 * a dynamic call - case/when tests, Array#[], #fetch, #[]= and Hash#[], #[]=, #key?, #fetch.
 *
 * Every helper here answers exactly what the library method would, or deopts. None of them calls
 * Ruby code: where the library method would - a Hash's default proc, #hash or #eql? on a key the
 * comparer cannot decide by itself, a receiver of any class but the exact one (a subclass may
 * override the method) - the helper throws the deopt instead, and the generic code makes the
 * call. JitCompiler checks, when it compiles, that every library method a helper stands in for
 * is the library one on the classes involved, and the entry's global method version guard keeps
 * that true for as long as the specialization is installed.
 *
 * ***************************************************************************/

using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using IronRuby.Builtins;
using Microsoft.Scripting.Runtime;

namespace IronRuby.Runtime.Jit {

    /// <summary>
    /// The Hash and Array writes specialized code has made since the entry it is running under started: a
    /// deopt hands the work back to the generic code, which re-runs it from the top (of the method,
    /// or of the loop iteration), so the writes are taken back first, newest first, and every hash
    /// is as it was when that run began. Nothing can have seen the values in between: specialized
    /// code calls no Ruby code. One per thread; an entry remembers where it started (Mark), lets go
    /// of what is above it on its way out (Release) and rolls back down to there on a deopt, so a
    /// nested entry (a trap handler run at a safe point, say) leaves the log as it found it. An
    /// outlined loop commits at the top of each iteration, which only moves the count back: the
    /// entries' references are cleared once, by Release.
    ///
    /// "Nothing" is this thread. Another thread reading the same Hash or Array without a lock can
    /// see a value appear, vanish on the rollback and appear again when the generic code re-runs
    /// the write, and a rollback can put back the old value over another thread's unsynchronized
    /// write. Neither is a state a Hash or Array the threads share under a Mutex can be seen in, and
    /// MRI makes no promise about unsynchronized access either.
    /// </summary>
    public sealed class JitUndoLog {
        private struct Entry {
            internal object Target;   // a Hash, a RubyArray or an object's RubyInstanceData
            internal object Key;      // a Hash's key, an instance variable's name
            internal object Old;
            internal double OldFloat; // an instance variable's raw Float (Index 1)
            internal int Index;       // the replaced entry or element, or -1: the key was appended
        }

        /// <summary>
        /// Writes one run may make before the next one deopts instead (taking the run back), so the
        /// log stays bounded whatever the body does.
        /// </summary>
        private const int MaxEntries = 1 << 16;

        [ThreadStatic]
        private static JitUndoLog _current;

        private Entry[] _entries = new Entry[8];
        private int _count;
        // how far up entries may still hold references (Commit leaves them)
        private int _highWater;

        public static JitUndoLog/*!*/ Current {
            get { return _current ?? (_current = new JitUndoLog()); }
        }

        /// <summary>Where a run's writes start: what Commit and Rollback go back to.</summary>
        public int Mark {
            get { return _count; }
        }

        internal bool IsFull {
            get { return _count >= MaxEntries; }
        }

        private ref Entry Add() {
            if (_count == _entries.Length) {
                Array.Resize(ref _entries, _entries.Length * 2);
            }
            return ref _entries[_count++];
        }

        internal void Replaced(Hash/*!*/ hash, object/*!*/ key, int index, object old) {
            ref Entry e = ref Add();
            e.Target = hash;
            e.Key = key;
            e.Old = old;
            e.Index = index;
        }

        internal void Replaced(RubyArray/*!*/ array, int index, object old) {
            ref Entry e = ref Add();
            e.Target = array;
            e.Old = old;
            e.Index = index;
        }

        internal void Replaced(RubyInstanceData/*!*/ data, string/*!*/ name, object old) {
            ref Entry e = ref Add();
            e.Target = data;
            e.Key = name;
            e.Old = old;
            e.Index = 0;
        }

        // a raw Float (JitRuntime.WriteSelfAttrDouble), kept unboxed: boxed only by a rollback
        internal void ReplacedFloat(RubyInstanceData/*!*/ data, string/*!*/ name, double old) {
            ref Entry e = ref Add();
            e.Target = data;
            e.Key = name;
            e.Old = null;
            e.OldFloat = old;
            e.Index = 1;
        }

        internal void Appended(Hash/*!*/ hash, object/*!*/ key) {
            ref Entry e = ref Add();
            e.Target = hash;
            e.Key = key;
            e.Old = null;
            e.Index = -1;
        }

        /// <summary>The writes since <paramref name="mark"/> stand (and more may follow).</summary>
        public void Commit(int mark) {
            int count = _count;
            if (count > mark) {
                if (count > _highWater) { _highWater = count; }
                _count = mark;
            }
        }

        /// <summary>The writes since <paramref name="mark"/> stand, and the entry that made them is done.</summary>
        public void Release(int mark) {
            int top = Math.Max(_count, _highWater);
            if (top > mark) {
                Array.Clear(_entries, mark, top - mark);
            }
            _count = mark;
            if (_highWater > mark) { _highWater = mark; }
        }

        /// <summary>Takes back the writes since <paramref name="mark"/>, newest first.</summary>
        public void Rollback(int mark) {
            for (int i = _count - 1; i >= mark; i--) {
                ref Entry e = ref _entries[i];
                var array = e.Target as RubyArray;
                var data = e.Target as RubyInstanceData;
                if (array != null) {
                    array.JitRestoreElement(e.Index, e.Old);
                } else if (data != null) {
                    // an attr_writer's store (JitRuntime.WriteSelfAttr): the variable gets its old value back
                    data.SetInstanceVariable((string)e.Key, (e.Index == 1) ? (object)e.OldFloat : e.Old);
                } else if (e.Index < 0) {
                    ((Hash)e.Target).JitUndoAppend(e.Key);
                } else {
                    ((Hash)e.Target).JitUndoReplace(e.Key, e.Index, e.Old);
                }
                e = default(Entry);
            }
            if (_count > mark) {
                _count = mark;
            }
        }
    }

    public static partial class JitRuntime {

        // ---- case/when (JitCompiler.EmitCase) --------------------------------------------
        // `case v when C' on a value the specialization holds as an object: the CLR type of the
        // value says which of a few core classes it is an instance of, once per case, and for those
        // the answer of `C === v' was worked out when the code was compiled (a bit per kind in a
        // mask). The kinds below KindString cannot have a singleton class of their own (nil's,
        // true's and false's is their class), so for them the answer holds for a module C as well;
        // for the others only for a class C, because a singleton class can include modules but its
        // superclass chain is the class's. Anything else asks the value's class (KindOf).

        internal const int KindOther = 0, KindNil = 1, KindTrue = 2, KindFalse = 3, KindFixnum = 4, KindLong = 5,
            KindBignum = 6, KindFloat = 7, KindSymbol = 8, KindString = 9, KindArray = 10, KindHash = 11, KindRange = 12,
            KindCount = 13;

        /// <summary>The first kind whose instances can have singleton classes.</summary>
        internal const int FirstSingletonKind = KindString;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static int CaseKind(object value) {
            if (value == null) { return KindNil; }
            if (value.GetType() == typeof(int)) { return KindFixnum; }
            if (value.GetType() == typeof(MutableString)) { return KindString; }
            if (value.GetType() == typeof(RubySymbol)) { return KindSymbol; }
            if (value.GetType() == typeof(double)) { return KindFloat; }
            if (value.GetType() == typeof(bool)) { return (bool)value ? KindTrue : KindFalse; }
            if (value.GetType() == typeof(long)) { return KindLong; }
            if (value.GetType() == typeof(RubyArray)) { return KindArray; }
            if (value.GetType() == typeof(Hash)) { return KindHash; }
            if (value.GetType() == typeof(BigInteger)) { return KindBignum; }
            if (value.GetType() == typeof(IronRuby.Builtins.Range)) { return KindRange; }
            return KindOther;
        }

        /// <summary>A value of each kind, for working out what its class answers (JitCompiler).</summary>
        internal static object KindSample(RubyContext/*!*/ context, int kind) {
            switch (kind) {
                case KindNil: return null;
                case KindTrue: return ScriptingRuntimeHelpers.True;
                case KindFalse: return ScriptingRuntimeHelpers.False;
                case KindFixnum: return ScriptingRuntimeHelpers.Int32ToObject(0);
                case KindLong: return (object)(1L << 40);
                case KindBignum: return (object)(BigInteger.One << 80);
                case KindFloat: return (object)0.0;
                case KindSymbol: return context.CreateAsciiSymbol("a");
                case KindString: return MutableString.CreateEmpty();
                case KindArray: return new RubyArray();
                case KindHash: return new Hash(context);
                case KindRange: return new IronRuby.Builtins.Range(0, 1, false);
                default: throw new ArgumentOutOfRangeException("kind");
            }
        }

        /// <summary>`M === v' (Module#===) for a value of no kind in particular: one per when, caching the last class seen.</summary>
        public sealed class KindOfSite {
            internal readonly RubyModule/*!*/ Module;

            private sealed class Last {
                internal readonly RubyClass/*!*/ Class;
                internal readonly bool Result;
                internal Last(RubyClass/*!*/ cls, bool result) { Class = cls; Result = result; }
            }
            private volatile Last _last;

            internal KindOfSite(RubyModule/*!*/ module) {
                Module = module;
            }

            // The answer for a class cannot change while the code using this site is installed: an
            // include or a prepend changes the global method version, which retires the code.
            internal bool Test(RubyClass/*!*/ cls) {
                var last = _last;
                if (last != null && last.Class == cls) { return last.Result; }
                bool result = cls.HasAncestor(Module);
                _last = new Last(cls, result);
                return result;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool KindOf(RubyContext/*!*/ context, KindOfSite/*!*/ site, object value) {
            return site.Test(ClassOf(context, value));
        }

        /// <summary>
        /// `L === v', L an Integer literal, v an object that is not an Int32 (the caller tested that):
        /// Integer#=== asks `v == L', which a Float answers numerically when Float#== is the library
        /// one (<paramref name="floatEquals"/>), and a value of a kind in <paramref name="unequal"/>
        /// answers false (checked when compiled: JitCompiler.FixnumUnequalKinds). Anything else deopts.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool CaseFixnum(object value, int literal, bool floatEquals, int unequal) {
            if (value is long) { return (long)value == literal; }
            if (value is double) {
                if (floatEquals) { return (double)value == literal; }
            } else if (((unequal >> CaseKind(value)) & 1) != 0) {
                return false;
            }
            throw Deopt();
        }

        /// <summary>
        /// `:s === v' is identity (JitCompiler.EmitSymbolTest), except for a ClrName subject, which
        /// Symbol#=== compares by name: such a subject deopts, once per case.
        /// </summary>
        public static void CaseSubjectNotClrName(object value) {
            if (value is ClrName) { throw Deopt(); }
        }

        /// <summary>
        /// `"s" === v': String#=== compares a String's contents; anything else is false unless it
        /// responds to to_str, which nil, true, false, an Integer, a Float and a Symbol do not when
        /// <paramref name="plainFalse"/> (checked when compiled). Anything else deopts.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool CaseString(object value, MutableString/*!*/ literal, string ascii, bool plainFalse) {
            var str = value as MutableString;
            if (str != null) {
                // ascii: the literal's characters when it is ASCII in an ASCII-compatible encoding (MutableString.EqualsAsciiLiteral).
                int quick = (ascii != null) ? str.EqualsAsciiLiteral(ascii) : -1;
                return (quick >= 0) ? quick != 0 : literal.Equals(str);
            }
            if (plainFalse && (value == null || value is bool || value is int || value is long || value is double || value is RubySymbol)) {
                return false;
            }
            throw Deopt();
        }

        /// <summary>
        /// The call site of an identity method - `v.nil?', `v == w', `v != w', `v.equal?(w)' - on a
        /// receiver of any type: the class the method was last found on to be one of the library
        /// methods the compiler named (Kernel#nil? and NilClass#nil?; BasicObject#== and its
        /// equal?/!=, and the == of nil, true, false and Symbol, which are identity too), under which global method version. A user nil? or == anywhere on the way -
        /// a class's own, a singleton method (it gives the object a class of its own), a module
        /// included or prepended, a private copy - resolves to something else, and the call deopts
        /// (a refinement active at the call is refused when compiling). Replaced as a whole, so a
        /// racing reader sees one consistent pair.
        /// </summary>
        public sealed class IdentityCallSite {
            internal readonly string/*!*/ Name;
            private readonly Calls.RubyMemberInfo[]/*!*/ _expected;

            private sealed class Binding {
                internal readonly RubyClass/*!*/ Class;
                internal readonly int Version;
                internal Binding(RubyClass/*!*/ cls, int version) { Class = cls; Version = version; }
            }
            private volatile Binding _bound;

            // `!=': BasicObject#!= calls ==, which must then be BasicObject's as well.
            private readonly IdentityCallSite _calls;

            internal IdentityCallSite(string/*!*/ name, Calls.RubyMemberInfo[]/*!*/ expected, IdentityCallSite calls) {
                Name = name;
                _expected = expected;
                _calls = calls;
            }

            private bool Resolves(RubyClass/*!*/ cls) {
                var resolved = cls.ResolveMethod(Name, Calls.VisibilityContext.AllVisible);
                return resolved.Found && cls.GetMethodLookup(Name).Visibility == RubyMethodVisibility.Public && Array.IndexOf(_expected, resolved.Info) >= 0
                    && (_calls == null || _calls.Resolves(cls));
            }

            // A second class the site found to resolve the name to an expected method, under the same version: a site that sees
            // two classes in turn (`opts[:wrap] != false' meeting true and false, `x == nil' meeting nil and an object) would
            // otherwise look the method up again at every change of class.
            private volatile Binding _bound2;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool IsBoundTo(RubyClass/*!*/ cls) {
                var b = _bound;
                if (b != null && b.Class == cls && b.Version == RubyModule.GlobalMethodVersion) { return true; }
                b = _bound2;
                return b != null && b.Class == cls && b.Version == RubyModule.GlobalMethodVersion;
            }

            internal bool Bind(RubyClass/*!*/ cls) {
                int version = RubyModule.GlobalMethodVersion;
                if (!Resolves(cls)) {
                    return false;
                }
                var binding = new Binding(cls, version);
                var first = _bound;
                // the first slot keeps a class bound under this version; the second takes the other one
                if (first != null && first.Class != cls && first.Version == version) {
                    _bound2 = binding;
                } else {
                    _bound = binding;
                }
                return true;
            }

            // A Symbol's class, once a Symbol receiver resolved to an expected method, under which
            // global method version: kept apart from _bound so a site that sees Symbols and other
            // receivers in turn (`@dir == :forward' with @dir nil at first) does not look the
            // Symbol's class up (a CLR type lookup, RubyContext.GetImmediateClassOfNonRubyObject) on
            // every call. Every Symbol has that class: a Symbol cannot have a singleton class
            // (TypeError), which Bind's HasInstancesWithOwnClass test makes sure of.
            private volatile Binding _symbol;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool IsSymbolBound() {
                var b = _symbol;
                return b != null && b.Version == RubyModule.GlobalMethodVersion;
            }

            internal bool BindSymbol(RubyClass/*!*/ cls) {
                int version = RubyModule.GlobalMethodVersion;
                if (!Resolves(cls)) {
                    return false;
                }
                if (!cls.HasInstancesWithOwnClass) {
                    _symbol = new Binding(cls, version);
                }
                return true;
            }
        }

        // nil, true and false have fixed classes (RubyContext.TryGetValueClass returns them for any
        // value of theirs: `def nil.x' defines on NilClass itself), so the class is a field load
        // rather than the CLR type lookup of RubyContext.GetImmediateClassOfNonRubyObject.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RequireIdentityMethod(RubyContext/*!*/ context, object value, IdentityCallSite/*!*/ site) {
            if (!HasIdentityMethod(context, value, site)) { throw Deopt(); }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasIdentityMethod(RubyContext/*!*/ context, object value, IdentityCallSite/*!*/ site) {
            RubyClass cls;
            if (value == null) {
                cls = context.NilClass;
            } else {
                var obj = value as RubyObject;
                if (obj != null) {
                    cls = obj.ImmediateClass;
                } else if (value is bool) {
                    cls = (bool)value ? context.TrueClass : context.FalseClass;
                } else if (value is RubySymbol) {
                    return site.IsSymbolBound() || site.BindSymbol(ClassOf(context, value));
                } else {
                    cls = ClassOf(context, value);
                }
            }
            return site.IsBoundTo(cls) || site.Bind(cls);
        }

        /// <summary>
        /// `v.nil?': Kernel#nil? is false and NilClass#nil? true, which is whether v is nil, once the
        /// site found v's class to answer nil? with one of them.
        /// </summary>
        public static bool IsNil(RubyContext/*!*/ context, object value, IdentityCallSite/*!*/ site) {
            RequireIdentityMethod(context, value, site);
            return value == null;
        }

        /// <summary>
        /// `v.class': Kernel#class - v's class, its singleton class left out (rb_obj_class, RubyContext.GetClassOf) - once the site
        /// found v's class to answer `class' with Kernel's; a deopt otherwise (a `class' of one's own, a BasicObject).
        /// </summary>
        public static object ClassOfValue(RubyContext/*!*/ context, object value, IdentityCallSite/*!*/ site) {
            RequireIdentityMethod(context, value, site);
            return context.GetClassOf(value);
        }

        /// <summary>IsNil, answering false where it deopts (JitCompiler.BranchingGuards).</summary>
        public static bool IsNilBranch(RubyContext/*!*/ context, object value, IdentityCallSite/*!*/ site, out bool result) {
            result = value == null;
            return HasIdentityMethod(context, value, site);
        }

        /// <summary>
        /// `v == w', `v.equal?(w)', `v != w' (BasicObject#!= is !(v == w), and the site checks == too):
        /// BasicObject's methods are identity (rb_obj_equal) for a plain object, nil, true, false and
        /// a Symbol. BasicObject#== of any other CLR type is its Equals (a String's or an exception's
        /// may compare contents), so that deopts.
        /// </summary>
        /// <summary>IsIdentical, answering false where it deopts (JitCompiler.BranchingGuards).</summary>
        public static bool IsIdenticalBranch(RubyContext/*!*/ context, object value, object other, IdentityCallSite/*!*/ site, out bool result) {
            result = false;
            if (value != null && !(value is RubySymbol) && !(value is bool) && value.GetType() != typeof(RubyObject) ||
                !HasIdentityMethod(context, value, site)) {
                return false;
            }
            result = (value is bool) ? value.Equals(other) : ReferenceEquals(value, other);
            return true;
        }

        public static bool IsIdentical(RubyContext/*!*/ context, object value, object other, IdentityCallSite/*!*/ site) {
            if (value != null && !(value is RubySymbol) && !(value is bool) && value.GetType() != typeof(RubyObject)) {
                throw Deopt();
            }
            RequireIdentityMethod(context, value, site);
            return (value is bool) ? value.Equals(other) : ReferenceEquals(value, other);
        }

        /// <summary>
        /// `x.is_a?(m)', `x.kind_of?(m)' (Kernel#is_a?: the ancestors of x's immediate class, its singleton class included),
        /// or `x.instance_of?(m)' (x's class, not its singleton class), once the site found that class to resolve the name
        /// to Kernel's method (JitCompiler.EmitTypeTest). A class that does not, and an m that is no module, deopt: the
        /// generic call then raises NoMethodError or TypeError, calls method_missing or the method that replaced Kernel's,
        /// or converts a CLR type group. The ancestors are walked on every test, as Kernel's method walks them: an include,
        /// prepend or extend made after the site bound the class is seen whether or not it moved a method version.
        /// </summary>
        /// <summary>
        /// `block_given?' in a body that takes its block (JitCompiler.EmitBlockGivenCall): whether it has one, once the site
        /// found self's class to resolve the name to Kernel's method; any other class deopts, and the generic call calls
        /// the method that replaced it.
        /// </summary>
        public static bool BlockGiven(RubyContext/*!*/ context, object self, Proc block, KernelMethodSite/*!*/ site) {
            if (!site.Resolves(ClassOf(context, self))) { throw Deopt(); }
            return block != null;
        }

        public static bool IsKindOf(RubyContext/*!*/ context, object value, object m, KernelMethodSite/*!*/ site, bool instanceOf) {
            var module = m as RubyModule;
            if (module == null) { throw Deopt(); }
            if (!site.Resolves(ClassOf(context, value))) { throw Deopt(); }
            return instanceOf ? module.Context.GetClassOf(value) == module : module.Context.IsKindOf(value, module);
        }

        /// <summary>
        /// `x.to_i' of an x the body holds as an object (JitCompiler, the `to_i' case): once the site found x's class (its
        /// singleton class included) to resolve to_i to Integer's, String's or NilClass's library method, an Integer is
        /// itself, nil is 0 and a String of class String in an ASCII-compatible encoding that is 1 to 18 ASCII digits is
        /// their decimal value, as String#to_i makes it. Every other String (a sign, blanks, underscores, a long one, one
        /// String#to_i raises for) and every other receiver deopt, to the generic call. A String another thread changes
        /// while it is read deopts as well: nothing but a deopt leaves this helper.
        /// </summary>
        public static object ToIntegerObject(RubyContext/*!*/ context, object value, KernelMethodSite/*!*/ site) {
            if (!site.Resolves(ClassOf(context, value))) { throw Deopt(); }
            if (value is int || value is long || value is BigInteger) { return value; }
            if (value == null) { return ScriptingRuntimeHelpers.Int32ToObject(0); }
            if (value.GetType() == typeof(MutableString)) {
                long result = 0;
                try {
                    var str = (MutableString)value;
                    if (str.Encoding.IsAsciiIdentity) {
                        int count = str.GetCharCount();
                        if (count >= 1 && count <= 18) {
                            for (int i = 0; i < count; i++) {
                                char c = str.GetChar(i);
                                if (c < '0' || c > '9') { result = -1; break; }
                                result = result * 10 + (c - '0');
                            }
                            if (result >= 0) { return NarrowLong(result); }
                        }
                    }
                } catch (Exception e) when (!(e is JitDeoptException)) {
                }
            }
            throw Deopt();
        }

        /// <summary>
        /// `C === x' (JitCompiler.EmitModuleCaseCompare): Module#=== of a C whose class the site found to resolve `===' to it,
        /// which is whether x is a kind of C (rb_obj_is_kind_of; x's own is_a? is not asked). A C that is no module, or whose
        /// `===' is another method, deopts: the generic call makes it.
        /// </summary>
        public static bool ModuleCaseCompare(RubyContext/*!*/ context, object m, object value, KernelMethodSite/*!*/ site) {
            var module = m as RubyModule;
            if (module == null || !site.Resolves(ClassOf(context, module))) { throw Deopt(); }
            return module.Context.IsKindOf(value, module);
        }

        /// <summary>
        /// `C === x' with C a module (JitCompiler.EmitModuleCaseEquality): Module#===, x's immediate class has C among its
        /// ancestors, once the site found C's own class to resolve === to Module's library method; otherwise a deopt.
        /// </summary>
        public static bool ModuleCaseEquals(RubyContext/*!*/ context, object m, object value, KernelMethodSite/*!*/ site) {
            var module = m as RubyModule;
            if (module == null || !site.Resolves(ClassOf(context, module))) { throw Deopt(); }
            return module.Context.IsKindOf(value, module);
        }

        /// <summary>
        /// Which receiver classes resolve a name to one of the library methods given (KernelMethodSite.Resolves), each under the
        /// global method version it was found at, for a few classes at once: a type test (`x.is_a?(C)') sees receivers of
        /// several classes far more often than an identity test does. The entries are immutable and replaced whole, so a
        /// thread reads an old one or a new one; a lost write only means a class is resolved again.
        /// </summary>
        public sealed class KernelMethodSite {
            internal readonly string/*!*/ Name;
            private readonly Calls.RubyMemberInfo[]/*!*/ _expected;
            private const int Size = 4;
            private readonly Entry[]/*!*/ _entries = new Entry[Size];
            private int _next;

            private sealed class Entry {
                internal readonly RubyClass/*!*/ Class;
                internal readonly int Version;
                internal Entry(RubyClass/*!*/ cls, int version) { Class = cls; Version = version; }
            }

            // a site of a call on self, which reaches a private method too (block_given?)
            private readonly bool _anyVisibility;

            internal KernelMethodSite(string/*!*/ name, Calls.RubyMemberInfo[]/*!*/ expected, bool anyVisibility = false) {
                Name = name;
                _expected = expected;
                _anyVisibility = anyVisibility;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool Resolves(RubyClass/*!*/ cls) {
                int version = RubyModule.GlobalMethodVersion;
                for (int i = 0; i < Size; i++) {
                    var e = System.Threading.Volatile.Read(ref _entries[i]);
                    if (e != null && e.Class == cls && e.Version == version) { return true; }
                }
                return Bind(cls, version);
            }

            private bool Bind(RubyClass/*!*/ cls, int version) {
                var resolved = cls.ResolveMethod(Name, Calls.VisibilityContext.AllVisible);
                if (!resolved.Found || !_anyVisibility && cls.GetMethodLookup(Name).Visibility != RubyMethodVisibility.Public ||
                    Array.IndexOf(_expected, resolved.Info) < 0) {
                    return false;
                }
                System.Threading.Volatile.Write(ref _entries[(_next++ & 0x7fffffff) % Size], new Entry(cls, version));
                return true;
            }
        }

        /// <summary>
        /// `v == nil' (JitCompiler.EmitCollectionEqualsNil): false for an Array or a Hash itself (not a
        /// subclass; a singleton == is ruled out when compiling) when <paramref name="arrays"/> or
        /// <paramref name="hashes"/> says its == is the library one and nil has no to_ary or to_hash;
        /// any other v is IsIdentical's, which deopts for one whose == it cannot answer.
        /// </summary>
        public static bool CollectionEqualsNil(RubyContext/*!*/ context, object value, IdentityCallSite/*!*/ site, bool arrays, bool hashes) {
            if (value != null) {
                if (value.GetType() == typeof(RubyArray) && arrays || value.GetType() == typeof(Hash) && hashes) { return false; }
            }
            return IsIdentical(context, value, null, site);
        }

        /// <summary>
        /// `v == "lit"': String#== of a String whose class is String itself (a subclass may override
        /// ==, and an instance with a singleton == is ruled out when compiling: JitCompiler.
        /// HasPlainInstances) compares the contents. The literal is the one frozen copy the compiler
        /// made: String#== does not keep its argument, so nothing can tell it from the fresh String
        /// the generic code would have made. Any other receiver deopts, and the generic code makes
        /// the call with a fresh literal.
        /// </summary>
        /// <summary>
        /// `s + "lit"' (JitCompiler.EmitStringLiteralConcat): String#+ of the library, MutableString.Concat, for an s that is a
        /// String (not a subclass) whose encoding the literal's can join. Anything else deopts, before anything is done: the
        /// generic body dispatches, converts or raises the Encoding::CompatibilityError from its own frame.
        /// </summary>
        public static object StringConcatLiteral(object value, MutableString/*!*/ literal) {
            if (value != null && value.GetType() == typeof(MutableString)) {
                var str = (MutableString)value;
                if (str.GetCompatibleEncoding(literal) != null) { return str.Concat(literal); }
            }
            throw Deopt();
        }

        /// <summary>
        /// `s << "lit"' (JitCompiler.EmitStringLiteralConcat): String#&lt;&lt; of the library, MutableString.Append, for an s
        /// that is a String (not a subclass), neither frozen (FrozenError) nor chilled (the deprecation warning, and the
        /// String no longer chilled), whose encoding the literal's can join. Anything else deopts before it changes s.
        /// </summary>
        public static object StringAppendLiteral(object value, MutableString/*!*/ literal) {
            if (value != null && value.GetType() == typeof(MutableString)) {
                var str = (MutableString)value;
                if (!str.IsFrozen && !str.IsChilled && str.GetCompatibleEncoding(literal) != null) { return str.Append(literal); }
            }
            throw Deopt();
        }

        public static bool StringEqualsLiteral(object value, MutableString/*!*/ literal, string ascii) {
            if (value != null && value.GetType() == typeof(MutableString)) {
                var str = (MutableString)value;
                int quick = (ascii != null) ? str.EqualsAsciiLiteral(ascii) : -1;
                return (quick >= 0) ? quick != 0 : str.Equals(literal);
            }
            throw Deopt();
        }

        /// <summary>
        /// `b..e === v' / `b...e === v' with Integer bounds, v an object: Range#=== compares an
        /// Integer, and a Float when Float#&lt;=&gt; is the library one; it is false for a value of a
        /// kind in <paramref name="noCoerce"/>, which `b &lt;=&gt; v' answers nil for (checked when
        /// compiled: JitCompiler.NoCoerce); anything else deopts.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool CaseIntRange(object value, int begin, int end, bool exclusive, bool floats, int noCoerce) {
            if (value is int) {
                int v = (int)value;
                return begin <= v && (exclusive ? v < end : v <= end);
            }
            if (value is long) {
                long v = (long)value;
                return begin <= v && (exclusive ? v < end : v <= end);
            }
            if (floats && value is double) {
                double v = (double)value;
                return begin <= v && (exclusive ? v < end : v <= end);
            }
            if (((noCoerce >> CaseKind(value)) & 1) != 0) {
                return false;
            }
            throw Deopt();
        }

        /// <summary>
        /// `(b..) === v' (<paramref name="endless"/>) or `(..e) === v' / `(...e) === v' with an Integer
        /// bound, v an object: as CaseIntRange, with the one comparison such a range makes. A beginless
        /// range asks the subject's own &lt;=&gt;, so <paramref name="noCoerce"/> is 0 for it and a subject
        /// that is not a number deopts.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool CaseOpenIntRange(object value, int bound, bool endless, bool exclusive, bool floats, int noCoerce) {
            if (value is int) {
                int v = (int)value;
                return endless ? bound <= v : exclusive ? v < bound : v <= bound;
            }
            if (value is long) {
                long v = (long)value;
                return endless ? bound <= v : exclusive ? v < bound : v <= bound;
            }
            if (floats && value is double) {
                double v = (double)value;
                return endless ? bound <= v : exclusive ? v < bound : v <= bound;
            }
            if (((noCoerce >> CaseKind(value)) & 1) != 0) {
                return false;
            }
            throw Deopt();
        }

        // ---- Array#[], Hash#[], #key?, #fetch, #size -------------------------------------
        // The receiver is an object the specialization knows nothing about; the helper checks its
        // CLR type, which is exactly what makes it an instance of Array or Hash itself rather than
        // of a subclass. A singleton method on one Array or Hash is ruled out when compiling
        // (JitCompiler.HasPlainInstances): `arrays' and `hashes' say for which of the two the
        // method is the library one there, and a receiver of the other deopts.
        //
        // Each test is `recv.GetType() == typeof(T)', written out every time: RyuJIT folds that shape into one compare of
        // the method table, while a Type kept in a local (`Type t = recv.GetType()') is a real call to Object.GetType.

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static object IndexInt(object recv, int index, bool arrays, bool hashes) {
            if (recv != null) {
                if (recv.GetType() == typeof(RubyArray) && arrays) {
                    return Unsafe.As<RubyArray>(recv).JitElementOrNil(index);
                }
                if (recv.GetType() == typeof(Hash) && hashes) {
                    var hash = Unsafe.As<Hash>(recv);
                    int hashCode;
                    int i = hash.JitFindFixnum(index, out hashCode);
                    if (i >= 0) { return hash.JitValueAt(i); }
                    if (i == Hash.JitUndecided) { throw Deopt(); }
                    return Missing(hash);
                }
            }
            throw Deopt();
        }

        /// <summary>
        /// IndexInt, answering false where it deopts (JitCompiler.BranchingGuards): an Array's element read is made in the
        /// body, and the rest out of line.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IndexIntBranch(object recv, int index, bool arrays, bool hashes, out object value) {
            if (arrays && recv != null && recv.GetType() == typeof(RubyArray)) {
                value = Unsafe.As<RubyArray>(recv).JitElementOrNil(index);
                return true;
            }
            value = IndexIntOrMissed(recv, index, arrays, hashes);
            return value != Missed;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object IndexIntOrMissed(object recv, int index, bool arrays, bool hashes) {
            if (recv != null) {
                if (recv.GetType() == typeof(RubyArray) && arrays) {
                    return Unsafe.As<RubyArray>(recv).JitElementOrNil(index);
                }
                if (recv.GetType() == typeof(Hash) && hashes) {
                    var hash = Unsafe.As<Hash>(recv);
                    int hashCode;
                    int i = hash.JitFindFixnum(index, out hashCode);
                    if (i >= 0) { return hash.JitValueAt(i); }
                    if (i == Hash.JitUndecided || hash.DefaultProc != null) { return Missed; }
                    return hash.DefaultValue;
                }
            }
            return Missed;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IndexLongBranch(object recv, long index, bool arrays, bool hashes, out object value) {
            if (index >= Int32.MinValue && index <= Int32.MaxValue) {
                return IndexIntBranch(recv, (int)index, arrays, hashes, out value);
            }
            value = null;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IndexObjBranch(object recv, object index, bool arrays, bool hashes, out object value) {
            if (index is int) {
                return IndexIntBranch(recv, (int)index, arrays, hashes, out value);
            }
            value = IndexObjOrMissed(recv, index, hashes);
            return value != Missed;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object IndexObjOrMissed(object recv, object index, bool hashes) {
            if (hashes && recv != null && recv.GetType() == typeof(Hash) && index != null) {
                var hash = (Hash)recv;
                int hashCode;
                int i = hash.JitFind(index, out hashCode);
                if (i >= 0) { return hash.JitValueAt(i); }
                if (i == Hash.JitUndecided || hash.DefaultProc != null) { return Missed; }
                return hash.DefaultValue;
            }
            return Missed;
        }

        // `a[i]' once some Array has had a singleton `[]' or `method_missing' (JitCompiler.EmitIndexRead): Array#[] for an
        // Array without a singleton class, the test the generic site makes (RubyOps.IsClrNonSingletonRuleValid); an Array
        // with one deopts, and the generic body dispatches to its method.
        private static bool HasSingletonClass(RubyContext/*!*/ context, object/*!*/ recv) {
            RubyInstanceData data;
            RubyClass immediate;
            return context.TryGetClrTypeInstanceData(recv, out data) && (immediate = data.ImmediateClass) != null &&
                (immediate.IsSingletonClass || immediate.IsRubyClass);
        }

        public static object IndexIntChecked(RubyContext/*!*/ context, object recv, int index, bool hashes) {
            if (recv != null && recv.GetType() == typeof(RubyArray) && HasSingletonClass(context, recv)) { throw Deopt(); }
            return IndexInt(recv, index, true, hashes);
        }

        public static object IndexLongChecked(RubyContext/*!*/ context, object recv, long index, bool hashes) {
            if (recv != null && recv.GetType() == typeof(RubyArray) && HasSingletonClass(context, recv)) { throw Deopt(); }
            return IndexLong(recv, index, true, hashes);
        }

        public static object IndexObjChecked(RubyContext/*!*/ context, object recv, object index, bool hashes) {
            if (recv != null && recv.GetType() == typeof(RubyArray) && HasSingletonClass(context, recv)) { throw Deopt(); }
            return IndexObj(recv, index, true, hashes);
        }

        public static object IndexLong(object recv, long index, bool arrays, bool hashes) {
            if (index >= Int32.MinValue && index <= Int32.MaxValue) {
                return IndexInt(recv, (int)index, arrays, hashes);
            }
            // a key or index outside an Int32 is an Int64 the generic code knows what to do with
            throw Deopt();
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static object IndexObj(object recv, object index, bool arrays, bool hashes) {
            if (index is int) {
                return IndexInt(recv, (int)index, arrays, hashes);
            }
            if (hashes && recv != null && recv.GetType() == typeof(Hash) && index != null) {
                var hash = (Hash)recv;
                int hashCode;
                int i = hash.JitFind(index, out hashCode);
                if (i >= 0) { return hash.JitValueAt(i); }
                if (i == Hash.JitUndecided) { throw Deopt(); }
                return Missing(hash);
            }
            throw Deopt();
        }

        /// <summary>What Hash#[] answers for a key that is not there: Hash#default, without calling a default proc.</summary>
        private static object Missing(Hash/*!*/ hash) {
            if (hash.DefaultProc != null) { throw Deopt(); }
            return hash.DefaultValue;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool HashKeyInt(object recv, int key) {
            if (recv != null && recv.GetType() == typeof(Hash)) {
                int hashCode;
                int i = ((Hash)recv).JitFindFixnum(key, out hashCode);
                if (i != Hash.JitUndecided) { return i >= 0; }
            }
            throw Deopt();
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static bool HashKeyObj(object recv, object key) {
            if (key is int) {
                return HashKeyInt(recv, (int)key);
            }
            if (recv != null && recv.GetType() == typeof(Hash) && key != null) {
                int hashCode;
                int i = ((Hash)recv).JitFind(key, out hashCode);
                if (i != Hash.JitUndecided) { return i >= 0; }
            }
            throw Deopt();
        }

        /// <summary>Array#fetch(index), Hash#fetch(key): a miss raises, which the generic code does.</summary>
        public static object FetchObj(object recv, object key, bool arrays, bool hashes) {
            object value;
            if (TryFetch(recv, key, arrays, hashes, out value)) { return value; }
            throw Deopt();
        }

        /// <summary>Array#fetch(index, default), Hash#fetch(key, default).</summary>
        public static object FetchObjDefault(object recv, object key, object defaultValue, bool arrays, bool hashes) {
            object value;
            return TryFetch(recv, key, arrays, hashes, out value) ? value : defaultValue;
        }

        /// <summary>FetchObj of an Integer index or key, without boxing it.</summary>
        public static object FetchInt(object recv, int key, bool arrays, bool hashes) {
            object value;
            if (TryFetchInt(recv, key, arrays, hashes, out value)) { return value; }
            throw Deopt();
        }

        /// <summary>FetchObjDefault of an Integer index or key, without boxing it.</summary>
        public static object FetchIntDefault(object recv, int key, object defaultValue, bool arrays, bool hashes) {
            object value;
            return TryFetchInt(recv, key, arrays, hashes, out value) ? value : defaultValue;
        }

        /// <summary>
        /// Whether the element or key is there, and if so its value. An Array index is counted from the
        /// end when negative, as Array#fetch does; one that is not an Int32 the generic code converts
        /// with to_int. A key the hash cannot find without calling Ruby deopts.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static bool TryFetch(object recv, object key, bool arrays, bool hashes, out object value) {
            if (key is int) {
                return TryFetchInt(recv, (int)key, arrays, hashes, out value);
            }
            if (hashes && recv != null && recv.GetType() == typeof(Hash) && key != null) {
                var hash = (Hash)recv;
                int hashCode;
                int i = hash.JitFind(key, out hashCode);
                if (i >= 0) {
                    value = hash.JitValueAt(i);
                    return true;
                }
                if (i != Hash.JitUndecided) {
                    value = null;
                    return false;
                }
            }
            throw Deopt();
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static bool TryFetchInt(object recv, int key, bool arrays, bool hashes, out object value) {
            if (recv != null) {
                if (recv.GetType() == typeof(RubyArray) && arrays) {
                    return Unsafe.As<RubyArray>(recv).JitTryGetElement(key, out value);
                }
                if (recv.GetType() == typeof(Hash) && hashes) {
                    var hash = Unsafe.As<Hash>(recv);
                    int hashCode;
                    int i = hash.JitFindFixnum(key, out hashCode);
                    if (i >= 0) {
                        value = hash.JitValueAt(i);
                        return true;
                    }
                    if (i != Hash.JitUndecided) {
                        value = null;
                        return false;
                    }
                }
            }
            throw Deopt();
        }

        /// <summary>SizeOf, answering false where it deopts (JitCompiler.BranchingGuards).</summary>
        public static bool SizeOfBranch(object recv, bool arrays, bool hashes, out int result) {
            if (recv != null) {
                if (recv.GetType() == typeof(RubyArray) && arrays) { result = Unsafe.As<RubyArray>(recv).Count; return true; }
                if (recv.GetType() == typeof(Hash) && hashes) { result = Unsafe.As<Hash>(recv).Count; return true; }
            }
            result = 0;
            return false;
        }

        /// <summary>Array#size / #length, Hash#size / #length.</summary>
        public static int SizeOf(object recv, bool arrays, bool hashes) {
            if (recv != null) {
                if (recv.GetType() == typeof(RubyArray) && arrays) { return Unsafe.As<RubyArray>(recv).Count; }
                if (recv.GetType() == typeof(Hash) && hashes) { return Unsafe.As<Hash>(recv).Count; }
            }
            throw Deopt();
        }

        /// <summary>
        /// String#length / #size of a String whose class is String itself (a subclass may override them,
        /// and a singleton one is ruled out when compiling: JitCompiler.HasPlainInstances): the number
        /// of characters in the String's encoding, a broken byte counting as one, as the library method
        /// counts them. Anything else deopts.
        /// </summary>
        public static int StringLength(object recv) {
            if (recv != null && recv.GetType() == typeof(MutableString)) { return ((MutableString)recv).GetCharacterCount(); }
            throw Deopt();
        }

        /// <summary>
        /// `s[b..e]', `a[b...e]' (JitCompiler.EmitRangeSlice): String#[] and Array#[] of a Range of Integers, for a String or
        /// an Array whose class is String or Array itself (<paramref name="strings"/>, <paramref name="arrays"/>: the library
        /// methods). A String is sliced by characters, as StringIndex reads one; an Array gives a new Array of the elements.
        /// A start outside the receiver is nil. Anything else deopts - also a String whose bytes are no characters and an Array
        /// another thread shrinks while it is copied: nothing but a deopt leaves this helper.
        /// </summary>
        public static object RangeSlice(object recv, long begin, long end, bool exclusive, bool strings, bool arrays) {
            if (recv != null) {
                try {
                    if (recv.GetType() == typeof(MutableString) && strings) {
                        var self = Unsafe.As<MutableString>(recv).PrepareForCharacterRead();
                        int length = self.KnowsCharIndexIsClrIndex ? self.GetCharCount() : self.GetCharacterCount();
                        int start, count;
                        if (!RangeStartLength(begin, end, exclusive, length, out start, out count)) { return null; }
                        self.ToClrRange(ref start, ref count);
                        return self.GetSlice(start, count);
                    }
                    if (recv.GetType() == typeof(RubyArray) && arrays) {
                        var array = Unsafe.As<RubyArray>(recv);
                        int start, count;
                        if (!RangeStartLength(begin, end, exclusive, array.Count, out start, out count)) { return null; }
                        return new RubyArray(array, start, count);
                    }
                } catch (Exception e) when (!(e is JitDeoptException)) {
                }
            }
            throw Deopt();
        }

        // rb_range_component_beg_len with err 0 (String#[], Array#[]): false for a start outside [0, length]
        private static bool RangeStartLength(long begin, long end, bool exclusive, int length, out int start, out int count) {
            start = count = 0;
            if (begin < 0) {
                begin += length;
                if (begin < 0) { return false; }
            }
            if (begin > length) { return false; }
            if (end < 0) { end += length; }
            if (!exclusive && end < Int64.MaxValue) { end++; }
            if (end > length) { end = length; }
            long n = end - begin;
            start = (int)begin;
            count = (n < 0) ? 0 : (int)n;
            return true;
        }

        /// <summary>Array#empty?, Hash#empty?, and String#empty? of a String whose class is String itself; anything else deopts.</summary>
        public static bool IsEmptyOrString(object recv, bool arrays, bool hashes) {
            if (recv != null && recv.GetType() == typeof(MutableString)) { return ((MutableString)recv).IsEmpty; }
            return SizeOf(recv, arrays, hashes) == 0;
        }

        /// <summary>String#empty? of a String whose class is String itself, under StringLength's conditions; anything else deopts.</summary>
        public static bool StringEmpty(object recv) {
            if (recv != null && recv.GetType() == typeof(MutableString)) { return ((MutableString)recv).IsEmpty; }
            throw Deopt();
        }

        /// <summary>
        /// `a == b', `a != b' between two Strings whose class is String itself (a subclass may override ==, and
        /// an instance with a singleton == is ruled out when compiling): String#== compares the contents, as
        /// the library method does (MutableStringOps.StringEquals). Anything else deopts, to the generic call.
        /// </summary>
        public static bool StringEqualsString(object a, object b) {
            if (a != null && b != null && a.GetType() == typeof(MutableString) && b.GetType() == typeof(MutableString)) {
                return ((MutableString)a).Equals((MutableString)b);
            }
            throw Deopt();
        }

        /// <summary>
        /// String#[](Integer) of a String whose class is String itself, as the library method
        /// (MutableStringOps.GetChar) computes it: the character at a character index, counted from the
        /// end when negative, nil past either end. An index that is not an int, which the library would
        /// convert, and any other receiver deopt.
        /// </summary>
        public static object StringIndex(object recv, long index) {
            if (recv != null && recv.GetType() == typeof(MutableString) && index == (int)index) {
                var self = ((MutableString)recv).PrepareForCharacterRead();
                int length = self.KnowsCharIndexIsClrIndex ? self.GetCharCount() : self.GetCharacterCount();
                int i = (int)index;
                if (i < 0) { i += length; }
                if (i < 0 || i >= length) { return null; }
                int count = 1;
                self.ToClrRange(ref i, ref count);
                return self.GetSlice(i, count);
            }
            throw Deopt();
        }

        /// <summary>Array#empty?, Hash#empty?.</summary>
        public static bool IsEmpty(object recv, bool arrays, bool hashes) {
            return SizeOf(recv, arrays, hashes) == 0;
        }

        // ---- Arrays an outlined loop loads once (JitCompiler.ArrayLocal) ----------------------

        /// <summary>
        /// The entry load of a local an outlined loop indexes: the array itself while the local holds
        /// a plain Array - its exact CLR type, and Array itself its class: not a subclass, not one with
        /// a singleton class, whose #[] and #[]= could be other methods - and null otherwise, which
        /// hands the loop back. The loop never writes the local, so this is the only check it needs.
        /// </summary>
        public static RubyArray OsrArray(object value, RubyClass/*!*/ arrayClass) {
            var array = value as RubyArray;
            if (array == null || array.GetType() != typeof(RubyArray) || arrayClass.Context.GetImmediateClassOf(array) != arrayClass) {
                return null;
            }
            return array;
        }

        /// <summary>OsrArray for a method's parameter (JitCompiler.ArrayParameter): what is not a plain Array deopts.</summary>
        public static RubyArray/*!*/ MethodArray(object value, RubyClass/*!*/ arrayClass) {
            return OsrArray(value, arrayClass) ?? throw Deopt();
        }

        /// <summary>Array#[](Integer) of an Array OsrArray loaded: counted from the end when negative, nil past either end.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static object ArrayGet(RubyArray/*!*/ array, int index) {
            return array.JitElementOrNil(index);
        }

        /// <summary>
        /// Array#[]=(Integer, value) on an existing element of an Array OsrArray loaded, the old value
        /// logged; a frozen array, or an index that would grow the array or raise, deopts before the store.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ArrayStore(RubyArray/*!*/ array, int index, object value, JitUndoLog/*!*/ log) {
            int position;
            object old;
            if (log != null && log.IsFull || !array.JitReplaceElement(index, value, out position, out old)) { throw Deopt(); }
            log?.Replaced(array, position, old);
        }

        // ---- Array#[]=, Hash#[]= -------------------------------------------------------------
        // Each deopts only before it stores. A null log: the store is the last statement of its method
        // (JitCompiler.IsLastStatement), and no deopt can come after it to take it back.

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void IndexStoreInt(object recv, int index, object value, bool arrays, bool hashes, JitUndoLog log) {
            if (recv != null) {
                if (recv.GetType() == typeof(RubyArray) && arrays) {
                    var array = Unsafe.As<RubyArray>(recv);
                    int position;
                    object old;
                    // an index out of range grows the array or raises, which the generic code does
                    if (log != null && log.IsFull || !array.JitReplaceElement(index, value, out position, out old)) { throw Deopt(); }
                    if (log != null) { log.Replaced(array, position, old); }
                    return;
                }
                if (recv.GetType() == typeof(Hash) && hashes) {
                    HashStoreInt(recv, index, value, log);
                    return;
                }
            }
            throw Deopt();
        }

        /// <summary>
        /// The store a method ends with when an earlier element store went unlogged (JitCompiler.IsLastStatement):
        /// this one may not deopt, since the generic body would run the earlier store again. Its receiver is an Array
        /// itself, checked before the first store (ExactArray), while Array#[]= is the public builtin and no refinement
        /// is active, so a call of []= that sees every method is the call the generic code makes. An element that is
        /// there is replaced; a frozen array, or an index that grows the array or raises, is that call.
        /// </summary>
        public sealed class StoreSite {
            internal readonly CallSite<Func<CallSite, object, object, object, object>>/*!*/ Fallback;

            internal StoreSite(RubyContext/*!*/ context) {
                Fallback = CallSite<Func<CallSite, object, object, object, object>>.Create(
                    Calls.RubyCallAction.Make(context, "[]=", Calls.RubyCallSignature.Simple(2)));
            }
        }

        /// <summary>
        /// The receiver of the store a method ends with, checked before the first unlogged store (JitCompiler.IsEarlyTopStatement):
        /// an Array itself, not a subclass, or a deopt while nothing has been written. A singleton []= is ruled out as it is for
        /// IndexStoreInt (JitCompiler.HasPlainInstances).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static RubyArray/*!*/ ExactArray(object value) {
            if (value != null && value.GetType() == typeof(RubyArray)) { return (RubyArray)value; }
            throw Deopt();
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void IndexStoreIntOrCall(StoreSite/*!*/ site, object recv, int index, object value, bool arrays) {
            if (arrays && recv != null && recv.GetType() == typeof(RubyArray)) {
                int position;
                object old;
                if (((RubyArray)recv).JitReplaceElement(index, value, out position, out old)) { return; }
            }
            site.Fallback.Target(site.Fallback, recv, ScriptingRuntimeHelpers.Int32ToObject(index), value);
        }

        public static void IndexStoreObjOrCall(StoreSite/*!*/ site, object recv, object index, object value, bool arrays) {
            if (index is int) {
                IndexStoreIntOrCall(site, recv, (int)index, value, arrays);
                return;
            }
            site.Fallback.Target(site.Fallback, recv, index, value);
        }

        /// <summary>
        /// IndexStoreInt, answering false where it deopts, before it stores (JitCompiler.BranchingGuards). A Hash's store is
        /// HashStoreInt's, which throws.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IndexStoreIntBranch(object recv, int index, object value, bool arrays, bool hashes, JitUndoLog log) {
            int position;
            object old;
            if (arrays && log == null && recv != null && recv.GetType() == typeof(RubyArray) &&
                Unsafe.As<RubyArray>(recv).JitReplaceElement(index, value, out position, out old)) {
                return true;
            }
            return IndexStoreIntSlowBranch(recv, index, value, arrays, hashes, log);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool IndexStoreIntSlowBranch(object recv, int index, object value, bool arrays, bool hashes, JitUndoLog log) {
            if (recv != null) {
                if (recv.GetType() == typeof(RubyArray) && arrays) {
                    var array = Unsafe.As<RubyArray>(recv);
                    int position;
                    object old;
                    if (log != null && log.IsFull || !array.JitReplaceElement(index, value, out position, out old)) { return false; }
                    if (log != null) { log.Replaced(array, position, old); }
                    return true;
                }
                if (recv.GetType() == typeof(Hash) && hashes) {
                    HashStoreInt(recv, index, value, log);
                    return true;
                }
            }
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IndexStoreLongBranch(object recv, long index, object value, bool arrays, bool hashes, JitUndoLog log) {
            return index >= Int32.MinValue && index <= Int32.MaxValue && IndexStoreIntBranch(recv, (int)index, value, arrays, hashes, log);
        }

        public static void IndexStoreLong(object recv, long index, object value, bool arrays, bool hashes, JitUndoLog log) {
            if (index >= Int32.MinValue && index <= Int32.MaxValue) {
                IndexStoreInt(recv, (int)index, value, arrays, hashes, log);
                return;
            }
            throw Deopt();
        }

        public static void IndexStoreObj(RubyContext/*!*/ context, object recv, object index, object value, bool arrays, bool hashes,
            JitUndoLog log) {
            if (index is int) {
                IndexStoreInt(recv, (int)index, value, arrays, hashes, log);
                return;
            }
            if (!hashes) { throw Deopt(); }
            HashStoreObj(context, recv, index, value, log);
        }

        // ---- Hash#[]= ------------------------------------------------------------------------

        /// <summary>
        /// `h[k] = v' on an exact Hash that is not frozen, for a key the hash can find without calling
        /// Ruby: the write, logged in the thread's JitUndoLog so that a deopt later in the run can take
        /// it back. A String key the hash does not hold yet is stored as a frozen copy, as
        /// RubyUtils.SetHashElement does.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void HashStoreObj(RubyContext/*!*/ context, object recv, object key, object value, JitUndoLog log) {
            if (key is int) {
                HashStoreInt(recv, (int)key, value, log);
                return;
            }
            var hash = recv as Hash;
            if (hash == null || recv.GetType() != typeof(Hash) || hash.IsFrozen || key == null) { throw Deopt(); }
            int hashCode;
            int i = hash.JitFind(key, out hashCode);
            if (i == Hash.JitUndecided || log != null && log.IsFull) { throw Deopt(); }
            if (i >= 0) {
                ReplaceHashValue(hash, i, value, log);
                return;
            }
            // a new key while the hash is iterated is the generic code's RuntimeError
            if (hash.IsIterating) { throw Deopt(); }
            var str = key as MutableString;
            if (str != null && !str.IsFrozen && str.GetType() == typeof(MutableString) && !hash.ComparesByIdentity) {
                key = str.Duplicate(context, false, str.Clone()).Freeze();
                hashCode = key.GetHashCode();
            }
            hash.JitAppend(key, hashCode, value);
            if (log != null) { log.Appended(hash, key); }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public static void HashStoreInt(object recv, int key, object value, JitUndoLog log) {
            var hash = recv as Hash;
            if (hash == null || recv.GetType() != typeof(Hash) || hash.IsFrozen) { throw Deopt(); }
            int hashCode;
            int i = hash.JitFindFixnum(key, out hashCode);
            if (i == Hash.JitUndecided || log != null && log.IsFull) { throw Deopt(); }
            if (i >= 0) {
                ReplaceHashValue(hash, i, value, log);
                return;
            }
            if (hash.IsIterating) { throw Deopt(); }
            // `h[i] = i': the key is the box the value already is, as it is in the generic code
            object boxed = (value is int && (int)value == key) ? value : ScriptingRuntimeHelpers.Int32ToObject(key);
            hash.JitAppend(boxed, hashCode, value);
            if (log != null) { log.Appended(hash, boxed); }
        }

        private static void ReplaceHashValue(Hash/*!*/ hash, int i, object value, JitUndoLog log) {
            if (log == null) {
                hash.JitReplaceAt(i, value);
            } else {
                log.Replaced(hash, hash.JitKeyAt(i), i, hash.JitReplaceAt(i, value));
            }
        }



        // ---- the undo log, as the entries use it -------------------------------------------

        public static int UndoMark() {
            return JitUndoLog.Current.Mark;
        }

        public static void UndoRelease(int mark) {
            JitUndoLog.Current.Release(mark);
        }

        public static void UndoRollback(int mark) {
            JitUndoLog.Current.Rollback(mark);
        }

        // ---- numeric speculation on an element -----------------------------------------------

        /// <summary>An element read used as an Integer operand (`h[k] += 1'): an Integer, or a deopt.</summary>
        public static long SpeculateLong(object value) {
            if (value is int) { return (int)value; }
            if (value is long) { return (long)value; }
            throw Deopt();
        }

        /// <summary>
        /// Math.sqrt of a Float, as RubyMath.Sqrt answers it: sqrt(-0.0) is 0.0 as in MRI, NaN is NaN.
        /// A negative argument deopts, so that the generic call raises Math::DomainError.
        /// </summary>
        public static double MathSqrt(double d) {
            if (d > 0.0) { return Math.Sqrt(d); }
            if (d == 0.0) { return 0.0; }
            if (Double.IsNaN(d)) { return d; }
            throw Deopt();
        }

        /// <summary>An element read used as a Float operand: an Integer or a Float, as a double, or a deopt.</summary>
        public static double SpeculateDouble(object value) {
            if (value is double) { return (double)value; }
            if (value is int) { return (int)value; }
            if (value is long) { return (long)value; }
            throw Deopt();
        }

        // ---- Integer against Float, exactly ------------------------------------------------

        /// <summary>
        /// The ordering of an Integer against a Float, as Integer#&lt;=&gt; works it out
        /// (rb_integer_float_cmp): -1, 0 or 1, or 2 when y is NaN. A long within 2**53 converts to a
        /// double exactly; past that the double's whole part is compared as a long, and its fraction
        /// only breaks a tie (ClrInteger.CompareToFloat does the same for a Bignum).
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int CompareLongDouble(long x, double y) {
            if (x >= -(1L << 53) && x <= (1L << 53)) { return CompareDoubles(x, y); }
            return CompareWideLongDouble(x, y);
        }

        /// <summary>
        /// CompareLongDouble for an x past 2**53 either way - exact for any x, and what the method JIT asks
        /// when x converted to a double ties with y (JitCompiler.EmitIntegerFloatCompare).
        /// </summary>
        public static int CompareWideLongDouble(long x, double y) {
            if (Double.IsNaN(y)) { return 2; }
            if (y >= 9223372036854775808.0) { return -1; }     // 2**63 and up, Infinity included
            if (y < -9223372036854775808.0) { return 1; }      // below -2**63, -Infinity included
            double whole = Math.Floor(y);
            long w = (long)whole;
            if (x != w) { return (x < w) ? -1 : 1; }
            return (y > whole) ? -1 : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int CompareDoubles(double x, double y) {
            return (x < y) ? -1 : (x > y) ? 1 : (x == y) ? 0 : 2;
        }

        /// <summary>
        /// An element or object local next to a Float in a comparison (JitCompiler.EmitSpeculatedBinary):
        /// a Float or an Integer, ordered against y as CompareLongDouble orders, or a deopt.
        /// </summary>
        public static int CompareNumberDouble(object value, double y) {
            if (value is double) { return CompareDoubles((double)value, y); }
            if (value is int) { return CompareDoubles((int)value, y); }
            if (value is long) { return CompareLongDouble((long)value, y); }
            throw Deopt();
        }

        // ---- constants -------------------------------------------------------------------

        /// <summary>The guard of an outlined loop that folded constants: nothing has changed any constant since.</summary>
        public static bool ConstantsOk(RubyContext/*!*/ context, int snapshot) {
            return context.ConstantAccessVersion == snapshot;
        }

        /// <summary>
        /// The entry guard of an outlined loop that folded constants and recorded them all: nothing has changed any constant
        /// since the guard's snapshot, or the constants it folded are still what they were (JitLoopGuard.ConstantsStillHold,
        /// which then moves the snapshot up - as JitStub.RevalidateConstants does for a method entry).
        /// </summary>
        public static bool LoopConstantsCurrent(object/*!*/ guard) {
            var loopGuard = (JitLoopGuard)guard;
            return System.Threading.Volatile.Read(ref loopGuard.ConstantsOf.ConstantAccessVersion) ==
                System.Threading.Volatile.Read(ref loopGuard.ConstantVersion) || loopGuard.ConstantsStillHold();
        }

        /// <summary>
        /// The guard of a method entry whose typed bodies folded constants: nothing has changed any constant
        /// since the specialization's snapshot, or the constants they folded are still what they were
        /// (JitStub.RevalidateConstants, which then moves the snapshot up).
        /// </summary>
        public static bool ConstantsCurrent(RubyContext/*!*/ context, object/*!*/ specialization) {
            var spec = (JitStub.Specialization)specialization;
            return System.Threading.Volatile.Read(ref context.ConstantAccessVersion) == System.Threading.Volatile.Read(ref spec.ConstantVersion) ||
                spec.Stub.RevalidateConstants(spec);
        }

        // ---- "a#{x}" (JitCompiler.EmitInterpolation) ---------------------------------------

        /// <summary>
        /// What a typed body converts its interpolated parts with: the generic body's conversion site
        /// (StringConstructor.MakeConversion), and the classes whose to_s it may call it for - those whose to_s was the
        /// library method when the body was compiled, which the entry's method version guard keeps so while it runs.
        /// </summary>
        public sealed class InterpolationSite {
            internal readonly CallSite<Func<CallSite, object, MutableString>>/*!*/ Convert;
            internal readonly bool Integers, Floats, Symbols, Nil, True, False;

            internal InterpolationSite(RubyContext/*!*/ context, bool integers, bool floats, bool symbols, bool nil, bool trueToS, bool falseToS) {
                Convert = CallSite<Func<CallSite, object, MutableString>>.Create(Conversions.ConvertToSAction.Make(context));
                Integers = integers;
                Floats = floats;
                Symbols = symbols;
                Nil = nil;
                True = trueToS;
                False = falseToS;
            }
        }

        /// <summary>
        /// An interpolated part, as the generic body converts it: a String as it is (the String made of the parts copies
        /// it), an Integer, Float, Symbol, nil, true or false through the same conversion site, which calls the library
        /// to_s. Anything else deopts: its to_s may be Ruby code, which may do anything - redefine an operator the body
        /// has inlined, raise from a frame the typed body does not have - and the generic body calls it from its own.
        /// </summary>
        public static MutableString/*!*/ InterpolatedPart(InterpolationSite/*!*/ site, object value) {
            var str = value as MutableString;
            if (str != null) { return str; }
            bool library;
            if (value == null) {
                library = site.Nil;
            } else if (value is int || value is long || value is BigInteger) {
                library = site.Integers;
            } else if (value is double) {
                library = site.Floats;
            } else if (value is RubySymbol) {
                library = site.Symbols;
            } else if (value is bool) {
                library = (bool)value ? site.True : site.False;
            } else {
                library = false;
            }
            if (!library) { throw Deopt(); }
            return site.Convert.Target(site.Convert, value);
        }

        // ---- Class#new (JitCompiler.EmitConstruction) -------------------------------------

        /// <summary>
        /// `C.new(a, b)' as the last thing a specialized method does: the construction the rule of the
        /// call of new would make (RubyClass.TryGetObjectConstruction) - allocate, call C's Ruby
        /// initialize - made directly. The construction checks the class's version itself, and while
        /// :c_call is traced, or after anything has moved it, the call goes through an ordinary call
        /// site of new instead: the initializer runs Ruby code, so the body cannot deopt around it.
        /// </summary>
        public sealed class ConstructionSite {
            internal readonly Calls.ObjectConstruction/*!*/ Construction;
            internal readonly int Arity;
            internal readonly System.Runtime.CompilerServices.CallSite/*!*/ Fallback;

            internal ConstructionSite(RubyContext/*!*/ context, Calls.ObjectConstruction/*!*/ construction, int arity) {
                Construction = construction;
                Arity = arity;
                var action = Calls.RubyCallAction.Make(context, "new", Calls.RubyCallSignature.Simple(arity));
                switch (arity) {
                    case 0: Fallback = CallSite<Func<CallSite, object, object>>.Create(action); break;
                    case 1: Fallback = CallSite<Func<CallSite, object, object, object>>.Create(action); break;
                    case 2: Fallback = CallSite<Func<CallSite, object, object, object, object>>.Create(action); break;
                    default: Fallback = CallSite<Func<CallSite, object, object, object, object, object>>.Create(action); break;
                }
            }

            // The direct construction calls initialize with no call site and no scope in between, so it is where an
            // initialize that constructs again - `def initialize(n); C.new(n + 1); end' - has to meet the stack check
            // a call would have made: too deep a recursion is a SystemStackError, not the end of the process.
            internal bool IsDirect {
                get {
                    RubyOps.RequireSufficientStack();
                    return Construction.IsCurrent(Arity) && !TracePoint.CCallTracing;
                }
            }
        }

        internal const int MaxConstructionArity = 3;

        // ---- Array.new (JitCompiler.EmitArrayConstruction) --------------------------------

        // The largest size Array.new makes (ArrayOps.CheckArraySize): above it, ArgumentError.
        internal const int MaxArraySize = Int32.MaxValue / 8;

        /// <summary>`Array.new': what the library constructor makes (ArrayOps.CreateArray).</summary>
        public static object NewArray() {
            return new RubyArray();
        }

        /// <summary>`Array.new(n, v)' of a size the compiler saw to be in range.</summary>
        public static object NewArrayOfSize(int size, object value) {
            return new RubyArray().AddMultiple(size, value);
        }

        /// <summary>
        /// `Array.new(n, v)': a negative size or one too big deopts, and the generic body raises the
        /// ArgumentError (negative array size, array size too big) from its own frame.
        /// </summary>
        public static object NewArrayOfCheckedSize(int size, object value) {
            if ((uint)size > (uint)MaxArraySize) { throw Deopt(); }
            return new RubyArray().AddMultiple(size, value);
        }

        /// <summary>`Array.new(n, v)' of an Int64 size: one outside [0, MaxArraySize] deopts.</summary>
        public static object NewArrayOfLongSize(long size, object value) {
            if ((ulong)size > (ulong)MaxArraySize) { throw Deopt(); }
            return new RubyArray().AddMultiple((int)size, value);
        }

        /// <summary>
        /// `Array.new(n, v)' of a size typed object: a boxed Int32 in range, or a deopt - for anything else the
        /// generic body calls to_int, raises TypeError, or raises ArgumentError for an Integer out of range.
        /// </summary>
        public static object NewArrayOfObjectSize(object size, object value) {
            if (!(size is int)) { throw Deopt(); }
            int n = (int)size;
            if ((uint)n > (uint)MaxArraySize) { throw Deopt(); }
            return new RubyArray().AddMultiple(n, value);
        }

        // (not inlined: the frame above a typed body tells a backtrace the line of its call, JitFrames)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object Construct0(ConstructionSite/*!*/ site, object cls) {
            if (site.IsDirect) { return site.Construction.Construct0(); }
            var s = (CallSite<Func<CallSite, object, object>>)site.Fallback;
            return s.Target(s, cls);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object Construct1(ConstructionSite/*!*/ site, object cls, object a0) {
            if (site.IsDirect) { return site.Construction.Construct1(a0); }
            var s = (CallSite<Func<CallSite, object, object, object>>)site.Fallback;
            return s.Target(s, cls, a0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object Construct2(ConstructionSite/*!*/ site, object cls, object a0, object a1) {
            if (site.IsDirect) { return site.Construction.Construct2(a0, a1); }
            var s = (CallSite<Func<CallSite, object, object, object, object>>)site.Fallback;
            return s.Target(s, cls, a0, a1);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object Construct3(ConstructionSite/*!*/ site, object cls, object a0, object a1, object a2) {
            if (site.IsDirect) { return site.Construction.Construct3(a0, a1, a2); }
            var s = (CallSite<Func<CallSite, object, object, object, object, object>>)site.Fallback;
            return s.Target(s, cls, a0, a1, a2);
        }
    }
}
