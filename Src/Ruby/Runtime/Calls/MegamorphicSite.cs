/* ****************************************************************************
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Builtins;

namespace IronRuby.Runtime.Calls {
    /// <summary>
    /// A call site whose receivers are of more classes than a chain of precompiled dispatchers holds (MemberDispatcher.MaxChainDepth):
    /// a visitor's `node.accept(self)', which sees every class of node. Past the chain a call of a class the chain did not hold went
    /// through the site's update - the DLR's rules tried one by one, then its binder-wide cache under a lock - and swapped the site's
    /// target: a quarter of prism_walk. Such a site gets this instead. Its target is a delegate of the site's type, closed over the
    /// table, that finds the dispatcher of the receiver's class by the class's method version (unique in the process, see
    /// RubyModule.Version) and calls it. A class the table has nothing for is learned there and then: the binder's precompiled
    /// dispatcher for it (RubyMetaBinder.BindPrecompiled, which resolves the call as a bind would) or, if the binder has none, the
    /// chain the site held when it got the table (Fallback), which ends at the site's update. A receiver that is not a Ruby object
    /// goes to the fallback. (Taking in only the dispatchers the site's binds made did nothing: past the first calls the DLR's rule
    /// caches answer the misses, and the binder is not asked.) A dispatcher still tests its receiver itself, so a stale entry - a
    /// class whose version moved on - costs that test, and the new version is learned.
    /// </summary>
    internal abstract class MegamorphicSite {
        // IR_MEGAMORPHIC=0: a site past its chain goes through the site's update, as before perf/mega. So does every site of a
        // runtime that cannot generate code (NativeAOT): the table's entry is a DynamicMethod.
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("IR_MEGAMORPHIC") != "0" &&
            System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;

        // The name of the entry methods: a backtrace leaves their frames out (RubyStackTraceBuilder.IsVisibleClrFrame).
        internal const string EntryMethodName = "megamorphic";

        // The table is cleared when full: what a site's receivers are now matters more than what they were.
        internal const int MaxEntries = 256;

        /// <summary>
        /// The key of a receiver: the method version of its class, which a dispatcher of a Ruby object tests
        /// (MemberDispatcher.IsCurrentFor), or -1 for a receiver that is not a Ruby object.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int KeyOf(object self) {
            if (self != null) {
                if (self.GetType() == typeof(RubyObject)) {
                    return Unsafe.As<RubyObject>(self).ImmediateClass.Version.Method;
                }
                if (self is IRubyObject obj) {
                    return obj.ImmediateClass.Version.Method;
                }
            }
            return -1;
        }

        // the entry methods, one per delegate type and position of the receiver among its parameters: the key is a CLR type and an
        // index, nothing of one runtime's
        private static readonly Dictionary<(Type, int), DynamicMethod>/*!*/ _entries = new Dictionary<(Type, int), DynamicMethod>();

        /// <summary>
        /// The method of a site's target, (table, callSite, [scope,] self, ...) =>
        ///   key = KeyOf(self);
        ///   (key == -1 ? table.Fallback : table.Find(key) ?? table.Learn(key, new object[] { [scope,] self, ... }))(callSite, [scope,] self, ...)
        /// </summary>
        protected static DynamicMethod/*!*/ GetEntryMethod(Type/*!*/ delegateType, Type/*!*/ tableType, int selfIndex) {
            var cacheKey = (delegateType, selfIndex);
            lock (_entries) {
                if (_entries.TryGetValue(cacheKey, out var existing)) {
                    return existing;
                }
            }

            MethodInfo invoke = delegateType.GetMethod("Invoke");
            ParameterInfo[] parameters = invoke.GetParameters();
            var types = new Type[parameters.Length + 1];
            types[0] = tableType;
            for (int i = 0; i < parameters.Length; i++) {
                types[i + 1] = parameters[i].ParameterType;
            }

            var method = new DynamicMethod(EntryMethodName, invoke.ReturnType, types, typeof(MegamorphicSite), true);
            ILGenerator il = method.GetILGenerator();
            Label call = il.DefineLabel();
            Label fallback = il.DefineLabel();
            LocalBuilder key = il.DeclareLocal(typeof(int));
            il.Emit(OpCodes.Ldarg, selfIndex + 1);
            if (types[selfIndex + 1].IsValueType) {
                il.Emit(OpCodes.Box, types[selfIndex + 1]);
            }
            il.Emit(OpCodes.Call, typeof(MegamorphicSite).GetMethod(nameof(KeyOf)));
            il.Emit(OpCodes.Stloc, key);
            il.Emit(OpCodes.Ldloc, key);
            il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Beq, fallback);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, key);
            il.Emit(OpCodes.Call, tableType.GetMethod("Find", BindingFlags.Instance | BindingFlags.Public));
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brtrue, call);
            il.Emit(OpCodes.Pop);
            // the arguments as a bind gets them: all but the CallSite
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, key);
            il.Emit(OpCodes.Ldc_I4, types.Length - 2);
            il.Emit(OpCodes.Newarr, typeof(object));
            for (int i = 2; i < types.Length; i++) {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, i - 2);
                il.Emit(OpCodes.Ldarg, i);
                if (types[i].IsValueType) {
                    il.Emit(OpCodes.Box, types[i]);
                }
                il.Emit(OpCodes.Stelem_Ref);
            }
            il.Emit(OpCodes.Call, tableType.GetMethod("Learn", BindingFlags.Instance | BindingFlags.Public));
            il.Emit(OpCodes.Br, call);
            il.MarkLabel(fallback);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, tableType.GetField("Fallback", BindingFlags.Instance | BindingFlags.Public));
            il.MarkLabel(call);
            for (int i = 1; i < types.Length; i++) {
                il.Emit(OpCodes.Ldarg, i);
            }
            il.Emit(OpCodes.Callvirt, invoke);
            il.Emit(OpCodes.Ret);

            lock (_entries) {
                if (_entries.TryGetValue(cacheKey, out var existing)) {
                    return existing;
                }
                _entries[cacheKey] = method;
            }
            return method;
        }
    }

    internal sealed class MegamorphicSite<T> : MegamorphicSite where T : class {
        // Open addressing over a power of two, a null value is an empty slot. A slot goes from empty to taken once: the key is
        // written first and the value published after it (Volatile.Write), so a reader that sees the value sees its key; a
        // taken slot's value may be replaced, never its key. Writers hold the site's lock. A table is filled up to half its
        // slots in place and then copied into one twice its size; past MaxEntries a new small one starts over.
        private sealed class Table {
            internal readonly int[]/*!*/ Keys;
            internal readonly T[]/*!*/ Values;
            internal int Count;

            internal Table(int capacity, int count) {
                Keys = new int[capacity];
                Values = new T[capacity];
                Count = count;
            }
        }

        private Table/*!*/ _table = new Table(16, 0);

        /// <summary>
        /// What a receiver goes to that the binder has no precompiled dispatcher for, or that is not a Ruby object: the chain of
        /// dispatchers the site held when it got the table, which ends at the site's update.
        /// </summary>
        public readonly T/*!*/ Fallback;

        // the site's target: the entry method closed over this table
        internal readonly T/*!*/ Entry;

        private readonly RubyMetaBinder/*!*/ _binder;

        // the receiver's index among the arguments a bind gets (the CallSite is not one of them)
        private readonly int _argSelfIndex;

        private MegamorphicSite(RubyMetaBinder/*!*/ binder, T/*!*/ fallback, int selfIndex) {
            _binder = binder;
            _argSelfIndex = selfIndex - 1;
            Fallback = fallback;
            Entry = (T)(object)GetEntryMethod(typeof(T), typeof(MegamorphicSite<T>), selfIndex).CreateDelegate(typeof(T), this);
        }

        /// <summary>
        /// The table of a site of <paramref name="binder"/> whose target is <paramref name="chain"/>, a full chain of dispatchers.
        /// <paramref name="selfIndex"/> is the receiver's position among the parameters of T, the CallSite being the first.
        /// </summary>
        internal static MegamorphicSite<T>/*!*/ Create(RubyMetaBinder/*!*/ binder, T/*!*/ chain, int selfIndex) {
            return new MegamorphicSite<T>(binder, chain, selfIndex);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public T Find(int key) {
            Table table = Volatile.Read(ref _table);
            int mask = table.Keys.Length - 1;
            for (int i = key & mask; ; i = (i + 1) & mask) {
                T value = Volatile.Read(ref table.Values[i]);
                if (value == null) {
                    return null;
                }
                if (table.Keys[i] == key) {
                    return value;
                }
            }
        }

        /// <summary>
        /// What serves a receiver of the class with the method version <paramref name="key"/>, which the table has nothing for: the
        /// binder's precompiled dispatcher for it, or the fallback if the binder has none - remembered either way - or, if the class
        /// moved on while it was bound, the fallback for this call. <paramref name="args"/> are the call's arguments as a bind gets them.
        /// </summary>
        public T/*!*/ Learn(int key, object[]/*!*/ args) {
            T copied = TryCopyLearned(key, args);
            if (copied != null) {
                return copied;
            }
            var dispatcher = _binder.GetPrecompiledDispatcher(typeof(T), args, out object target);
            if (dispatcher == null) {
                Insert(key, Fallback);
                return Fallback;
            }
            if (!dispatcher.IsKeyedByClassVersion || dispatcher.Version != key) {
                return Fallback;
            }
            Insert(key, (T)target);
            RememberLearned(dispatcher, args);
            return (T)target;
        }

        // IR_MEGA_COPY=0: every new version of a class is learned by a bind of its own, as before.
        internal static readonly bool CopyEnabled = Environment.GetEnvironmentVariable("IR_MEGA_COPY") != "0";

        // The last dispatcher the site learned by a bind, the receivers' class it serves at one method version, and what the class's
        // lookup cache answered for the name at that version. Replaced as a whole, so a reader needs no lock.
        private sealed class Learned {
            internal readonly RubyClass/*!*/ Class;
            internal readonly MemberDispatcher/*!*/ Dispatcher;
            internal readonly RubyMemberInfo/*!*/ Method;
            internal readonly RubyMethodVisibility Visibility;

            internal Learned(RubyClass/*!*/ cls, MemberDispatcher/*!*/ dispatcher, RubyMemberInfo/*!*/ method, RubyMethodVisibility visibility) {
                Class = cls;
                Dispatcher = dispatcher;
                Method = method;
                Visibility = visibility;
            }
        }

        private Learned _learned;

        private void RememberLearned(MemberDispatcher/*!*/ dispatcher, object[]/*!*/ args) {
            if (!CopyEnabled || !(_binder is RubyCallAction action) || !(args[_argSelfIndex] is IRubyObject self)) {
                return;
            }
            var cls = self.ImmediateClass;
            var lookup = cls.GetMethodLookup(action.MethodName, out int version);
            if (version == dispatcher.Version && lookup.Found) {
                Volatile.Write(ref _learned, new Learned(cls, dispatcher, lookup.Info, lookup.Visibility));
            }
        }

        // A class whose methods keep changing - a method defined and removed, as mocks do - has a new method version at every change,
        // and its receivers a new key each: each was learned by a bind of its own, which resolved the call under the class hierarchy
        // lock and made a dispatcher, some 3-4 us of a `respond_to?' after every change (perf/rtleak's next step). When the class is
        // the one the site last learned for and the name still resolves to the same method with the same visibility at the new version
        // - the change was to other names - the bind would make the same dispatcher but for the version: a copy of it is taken instead.
        // Not with refinements in the runtime nor with c-call tracing on, where a bind decides more than the method; nor once the call
        // is hot, when the bind would build the rule (LibraryDispatcher.MayDispatch).
        private T TryCopyLearned(int key, object[]/*!*/ args) {
            var learned = Volatile.Read(ref _learned);
            if (learned == null || !(args[_argSelfIndex] is IRubyObject self) || self.ImmediateClass != learned.Class) {
                return null;
            }
            var cls = learned.Class;
            var action = (RubyCallAction)_binder;
            if (cls.Context.HasRefinements || TracePoint.CCallTracing) {
                return null;
            }
            var lookup = cls.GetMethodLookup(action.MethodName, out int version);
            if (version != key || !lookup.Found || lookup.Info != learned.Method || lookup.Visibility != learned.Visibility ||
                !LibraryDispatcher.MayDispatch(action, self)) {
                return null;
            }
            var copy = learned.Dispatcher.CopyForVersion(key);
            if (copy == null) {
                return null;
            }
            var target = copy.CreateDelegate(MethodDispatcher.UntypedFuncs.Contains(typeof(T))) as T;
            if (target == null) {
                return null;
            }
            Insert(key, target);
            return target;
        }

        /// <summary>
        /// Takes in a dispatcher a bind of the site made (the delegate <paramref name="target"/> of <paramref name="dispatcher"/>) and
        /// answers what the site is to hold: its entry, or the dispatcher itself if the table cannot find it by a key
        /// (MemberDispatcher.IsKeyedByClassVersion) - the site then holds it as it would without a table, which stays among the site's
        /// rules. Nothing of the dispatcher is changed: the binder may hand the same one out again.
        /// </summary>
        internal T/*!*/ Add(MemberDispatcher/*!*/ dispatcher, T/*!*/ target) {
            if (!dispatcher.IsKeyedByClassVersion) {
                return target;
            }
            Insert(dispatcher.Version, target);
            return Entry;
        }

        // Under the lock. A key the table has gets its value replaced; a new one takes an empty slot of the table in place while
        // the table stays at most half full. Copying the whole table for each new key (as this did) cost a site that sees a new
        // class on every call - a singleton class per object: `o.x' after `def o.x', OpenStruct's readers - two arrays of up to
        // 512 slots allocated and zeroed and up to 256 entries rehashed per call, 13% of `def o.x' with its call.
        private void Insert(int key, T/*!*/ value) {
            lock (this) {
                Table table = _table;
                if (Replace(table, key, value)) {
                    return;
                }
                int count = table.Count + 1;
                if (count > MaxEntries) {
                    table = new Table(16, 0);
                } else if (count * 2 > table.Keys.Length) {
                    var grown = new Table(table.Keys.Length * 2, table.Count);
                    for (int i = 0; i < table.Values.Length; i++) {
                        if (table.Values[i] != null) {
                            Insert(grown, table.Keys[i], table.Values[i]);
                        }
                    }
                    table = grown;
                }
                Insert(table, key, value);
                table.Count++;
                // a new table is published once filled; one filled in place already is
                Volatile.Write(ref _table, table);
            }
        }

        // the slot of the key, if the table has it, takes the value
        private static bool Replace(Table/*!*/ table, int key, T/*!*/ value) {
            int mask = table.Keys.Length - 1;
            for (int i = key & mask; table.Values[i] != null; i = (i + 1) & mask) {
                if (table.Keys[i] == key) {
                    Volatile.Write(ref table.Values[i], value);
                    return true;
                }
            }
            return false;
        }

        // an empty slot takes the key and the value, the key first: a reader that sees the value sees the key
        private static void Insert(Table/*!*/ table, int key, T/*!*/ value) {
            int mask = table.Keys.Length - 1;
            int i = key & mask;
            while (table.Values[i] != null) {
                i = (i + 1) & mask;
            }
            table.Keys[i] = key;
            Volatile.Write(ref table.Values[i], value);
        }
    }
}
