/* ****************************************************************************
 *
 * -X:OSR, second tier: a type-specialized copy of a hot loop.
 *
 * Outlining a loop and handing it to the DLR's compiler is, on its own, worth almost
 * nothing: IronRuby's compiled tier runs an arithmetic loop at the same speed as its
 * interpreter, because what costs is the dynamic call site on every `+' and every `<', not
 * the interpretation. What makes the outlining pay is that it gives the loop a compilation
 * point of its own - and at that point the loop's locals are sitting in the enclosing
 * scope's MutableTuple with their values visible, which is a type profile no counter had to
 * collect.
 *
 * So when a loop turns hot, this asks JitCompiler for a typed body, with the scope's locals
 * bound to CLR int/long/double locals (anything else carried boxed) loaded from the tuple on
 * entry, and the ones the loop assigns stored back on the way out. Inside, an Integer add is
 * an add. A long goes back into the tuple through the representation funnel, so a value that
 * fits in an Int32 arrives as one. The loop's self comes in with the tuples, for its instance
 * variables and attributes.
 *
 * Deoptimization is what keeps that honest. The body signals one (JitDeoptException) when an
 * Integer overflows out of Int64, when one that grew past Int32 has to go back into an int
 * local, when a division would raise, or when anything else it assumed stops holding. In the
 * second of those the loop is usually better off with a *new* copy rather than none, which is
 * what OsrLoopSite's Retype answer is for.
 *
 * The loop keeps a copy of its locals as they were at the top of the current
 * iteration; a deopt restores those and returns the Retry sentinel, so the loop is handed
 * back at an iteration boundary and the generic copy carries on from there. JitCompiler only
 * produces a body in which nothing observable (an ivar or an Array store) comes before an
 * operation that can deopt within one iteration, which is what makes re-running the
 * interrupted one invisible.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using IronRuby.Compiler.Ast;
using IronRuby.Builtins;
using IronRuby.Runtime.Osr;
using Microsoft.Scripting;
using Microsoft.Scripting.Runtime;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;

    /// <summary>One scope local the loop touches, bound to its slot in the scope's tuple.</summary>
    internal sealed class JitLoopSlot {
        internal JT Type;
        internal MSA.ParameterExpression/*!*/ Variable;
        internal MSA.ParameterExpression/*!*/ Snapshot;
        /// <summary>The tuple property chain the entry reads and the exits write.</summary>
        internal MSA.Expression/*!*/ Accessor;
        /// <summary>
        /// Non-null when the slot did not hold a value of this type when the loop turned hot -
        /// a temporary the loop creates itself. The entry then loads nothing and this flag says
        /// whether the run has written the slot yet; the exits store it only once it has.
        /// </summary>
        internal MSA.ParameterExpression Assigned;
        internal MSA.ParameterExpression AssignedSnapshot;
        /// <summary>
        /// The loop assigns the slot. One it only reads still holds its entry value in the tuple,
        /// so it is neither snapshotted per iteration nor stored on the way out.
        /// </summary>
        internal bool Written;
        /// <summary>
        /// What the slot held when the loop turned hot - after the iterations the generic loop has
        /// already run, a representative value. Only a profile: an Array's elements say what its
        /// reads are likely to produce, and those reads are guarded.
        /// </summary>
        internal object Sample;
    }

    internal static class JitLoopCompiler {
        /// <summary>The boxed form a slot's value goes home as.</summary>
        private static MSA.Expression/*!*/ Box(MSA.Expression/*!*/ value, JT type) {
            switch (type) {
                case JT.Lng: return Ast.Call(JitRuntime.M("NarrowLong"), value);
                case JT.Obj: return value;
                default: return Ast.Convert(value, typeof(object));
            }
        }

        /// <summary>
        /// Builds a typed entry for a loop, or returns null when the loop is not the shape
        /// this can specialize. <paramref name="args"/> are the locals tuples the site passes,
        /// one per lexical depth, and - at <paramref name="selfArgIndex"/>, when it is not
        /// negative - the loop's self. They carry the live values the types are read from,
        /// which is a type profile a loop that is already running gets for free.
        /// </summary>
        internal static Delegate TryCompile(WhileLoopExpression/*!*/ loop, RubyContext/*!*/ context,
            int scopeDepth, Dictionary<int, int>/*!*/ tupleArgIndex, int selfArgIndex, int directArity, object[]/*!*/ args) {

            if (JitRuntime.Disabled || context.HasRefinements) { return null; }

            // The values come in as an array (OsrLoopSite.Run), or - when there are few enough of
            // them - as that many parameters (Run1..Run4), which spares the back edge an allocation
            // on every entry of the loop.
            MSA.ParameterExpression[] parameters;
            Func<int, MSA.Expression> arg;
            if (directArity > 0) {
                if (directArity != args.Length) { return null; }
                var ps = new MSA.ParameterExpression[directArity];
                for (int i = 0; i < ps.Length; i++) { ps[i] = Ast.Parameter(typeof(object), "#arg" + i); }
                parameters = ps;
                arg = i => ps[i];
            } else {
                var argsParameter = Ast.Parameter(typeof(object[]), "#args");
                parameters = new[] { argsParameter };
                arg = i => Ast.ArrayIndex(argsParameter, Ast.Constant(i));
            }
            var exit = Ast.Label(typeof(object), "#osr-jit-exit");
            var tuples = new Dictionary<int, MSA.ParameterExpression>();
            var tupleInit = new List<MSA.Expression>();
            var tupleGuards = new List<MSA.Expression>();

            Func<LocalVariable, JT, JitLoopSlot> bind = (local, hint) => {
                int depth = local.DefinitionLexicalDepth;
                int argIndex;
                if (!tupleArgIndex.TryGetValue(depth, out argIndex) || argIndex >= args.Length) {
                    if (OsrLoopSite.Verbose) { Console.Error.WriteLine("[osr]   no tuple for {0} at depth {1}", local.Name, depth); }
                    return null;
                }
                object tupleValue = args[argIndex];
                if (tupleValue == null) { return null; }

                MSA.ParameterExpression tuple;
                if (!tuples.TryGetValue(depth, out tuple)) {
                    Type tupleType = tupleValue.GetType();
                    tuple = Ast.Parameter(tupleType, "#tuple" + depth);
                    tuples.Add(depth, tuple);
                    tupleGuards.Add(Ast.Not(Ast.TypeIs(arg(argIndex), tupleType)));
                    tupleInit.Add(Ast.Assign(tuple, Ast.Convert(arg(argIndex), tupleType)));
                }

                object current;
                MSA.Expression accessor;
                try {
                    accessor = ScopeBuilder.GetVariableAccessor(tuple, local.ClosureIndex);
                    // Read the live value down the very path the emitted code will use.
                    current = tupleValue;
                    foreach (var property in MutableTuple.GetAccessPath(tupleValue.GetType(), local.ClosureIndex)) {
                        current = property.GetValue(current, null);
                    }
                } catch (Exception) {
                    return null;
                }

                JT type;
                bool writeFirst = (hint == JT.Int || hint == JT.Lng || hint == JT.Dbl);
                if (writeFirst) {
                    // The loop met this local as the target of an assignment, so the type it
                    // will hold is the one being stored into it, whatever it holds right now.
                    // What it holds at entry is then not something to insist on either - the
                    // scope may be brand new and the slot nil - so the slot carries a flag
                    // rather than a guard: reads before the first write deopt, and the exits
                    // leave the slot alone until the flag is up.
                    type = hint;
                } else if (hint == JT.Obj || hint == JT.Bool) {
                    // Written first with a boxed value (or a boolean, which is boxed to be stored):
                    // a boxed slot, whatever it holds now.
                    type = JT.Obj;
                } else if (current is int) {
                    type = JT.Int;
                } else if (current is long) {
                    // An accumulator that has already outgrown an Int32. It is carried unboxed
                    // in a CLR long and narrows back on the way out.
                    type = JT.Lng;
                } else if (current is double) {
                    type = JT.Dbl;
                } else {
                    // Anything else - an Array, a String, nil - is carried boxed: moved around,
                    // stored, tested for truth, never operated on. A boxed slot holds whatever it
                    // holds, so it needs neither a type guard nor a written flag.
                    type = JT.Obj;
                }

                Type clr = (type == JT.Int) ? typeof(int) : (type == JT.Lng) ? typeof(long) : (type == JT.Dbl) ? typeof(double) : typeof(object);
                return new JitLoopSlot {
                    Type = type,
                    Variable = Ast.Parameter(clr, local.Name),
                    Snapshot = Ast.Parameter(clr, local.Name + "#snap"),
                    Accessor = accessor,
                    Assigned = writeFirst ? Ast.Parameter(typeof(bool), local.Name + "#set") : null,
                    AssignedSnapshot = writeFirst ? Ast.Parameter(typeof(bool), local.Name + "#set-snap") : null,
                    Sample = current,
                };
            };

            bool hasSelf = selfArgIndex >= 0 && selfArgIndex < args.Length;
            object self = hasSelf ? args[selfArgIndex] : null;
            JitLoopCode code = JitCompiler.TryCompileLoop(loop, context, scopeDepth, bind, hasSelf, self);
            if (code == null || code.Slots.Count == 0) {
                if (OsrLoopSite.Verbose) { Console.Error.WriteLine("[osr]   emitter gave up (body={0} slots={1})", code != null, code == null ? -1 : code.Slots.Count); }
                return null;
            }
            var slots = code.Slots;

            var locals = new List<MSA.ParameterExpression>(tuples.Values);
            var probe = Ast.Parameter(typeof(object), "#probe");
            locals.Add(probe);
            locals.Add(code.Self);

            // The scope this loop belongs to always makes tuples of the same shape, but nothing
            // in the type system says so: check before the cast rather than let an unexpected
            // one become an InvalidCastException in the middle of Ruby code.
            var prologue = new List<MSA.Expression>();
            foreach (var guard in tupleGuards) {
                prologue.Add(Ast.IfThen(guard, Ast.Return(exit, Ast.Constant(OsrLoopSite.Retry, typeof(object)))));
            }
            prologue.AddRange(tupleInit);

            // Nothing may have redefined Integer#+ (or anything else) since the types were
            // read: one global version covers every def, undef, alias and include. When it has
            // moved, the copy is rebuilt against the methods as they are now rather than written
            // off - a program that defines a method anywhere, once, should not lose its loops.
            prologue.Add(Ast.IfThen(
                Ast.Not(Ast.Call(JitRuntime.M("VersionOk"), Ast.Constant(RubyModule.GlobalMethodVersion))),
                Ast.Return(exit, Ast.Call(JitRuntime.M("OsrTypeGuardFailed"), Ast.Constant("method version")))
            ));

            // self: every entry of one site has the same self in the common case, but not in
            // general (a method entered for different receivers), so what the body relies on
            // about it is checked here rather than assumed.
            if (hasSelf) {
                prologue.Add(Ast.Assign(code.Self, arg(selfArgIndex)));
                if (code.ReceiverClass != null) {
                    // An inlined attribute accessor resolved against this class.
                    prologue.Add(Ast.IfThen(
                        Ast.Not(Ast.ReferenceEqual(Ast.Call(JitRuntime.M("ClassOf"), Ast.Constant(context), code.Self),
                            Ast.Constant(code.ReceiverClass, typeof(RubyClass)))),
                        Ast.Return(exit, Ast.Call(JitRuntime.M("OsrGuardFailed"), Ast.Constant("receiver class")))
                    ));
                }
                if (code.RequiresUnfrozenSelf) {
                    // An ivar write would raise FrozenError from inside the typed loop, where the
                    // locals are not in the tuples: let the generic loop raise it instead.
                    prologue.Add(Ast.IfThen(
                        Ast.Call(JitRuntime.M("IsFrozen"), Ast.Constant(context), code.Self),
                        Ast.Return(exit, Ast.Call(JitRuntime.M("OsrGuardFailed"), Ast.Constant("frozen self")))
                    ));
                }
            } else if (code.ReceiverClass != null || code.RequiresUnfrozenSelf) {
                return null;
            }

            var storeCurrent = new List<MSA.Expression>();
            var storeSnapshot = new List<MSA.Expression>();
            foreach (var slot in slots) {
                locals.Add(slot.Variable);
                Type clr = slot.Variable.Type;

                // A long goes home through the representation funnel - a value that fits in an
                // Int32 must arrive back in the tuple as one - and comes in from either an Int32
                // or an Int64, since both are the same Ruby Integer and only the magnitude says
                // which one a given value is.
                bool isLong = (slot.Type == JT.Lng);
                bool isObj = (slot.Type == JT.Obj);
                MSA.Expression holds = isLong
                    ? Ast.Call(JitRuntime.M("IsIntegral"), probe)
                    : (MSA.Expression)Ast.TypeIs(probe, clr);
                MSA.Expression read = isLong
                    ? Ast.Call(JitRuntime.M("ToLong"), probe)
                    : isObj ? (MSA.Expression)probe : Ast.Unbox(probe, clr);

                MSA.Expression store = Ast.Assign(slot.Accessor, Box(slot.Variable, slot.Type));
                MSA.Expression storeSnap = Ast.Assign(slot.Accessor, Box(slot.Snapshot, slot.Type));
                if (slot.Written) {
                    locals.Add(slot.Snapshot);
                }
                if (slot.Assigned != null) {
                    locals.Add(slot.Assigned);
                    locals.Add(slot.AssignedSnapshot);
                    // Take the entry value when it is the type the loop wants - usually it is,
                    // because a previous run left it there - and otherwise start the slot out
                    // as unwritten rather than refuse the whole loop.
                    prologue.Add(Ast.Assign(probe, slot.Accessor));
                    prologue.Add(Ast.Assign(slot.Assigned, holds));
                    prologue.Add(Ast.IfThen(slot.Assigned, Ast.Assign(slot.Variable, read)));
                    prologue.Add(Ast.Assign(slot.Snapshot, slot.Variable));
                    prologue.Add(Ast.Assign(slot.AssignedSnapshot, slot.Assigned));
                    store = Ast.IfThen(slot.Assigned, store);
                    storeSnap = Ast.IfThen(slot.AssignedSnapshot, storeSnap);
                } else if (isObj) {
                    prologue.Add(Ast.Assign(slot.Variable, slot.Accessor));
                    if (slot.Written) { prologue.Add(Ast.Assign(slot.Snapshot, slot.Variable)); }
                } else {
                    prologue.Add(Ast.Assign(probe, slot.Accessor));
                    prologue.Add(Ast.IfThen(
                        Ast.Not(holds),
                        Ast.Return(exit, Ast.Call(JitRuntime.M("OsrTypeGuardFailed"), Ast.Constant(slot.Variable.Name)))
                    ));
                    prologue.Add(Ast.Assign(slot.Variable, read));
                    if (slot.Written) { prologue.Add(Ast.Assign(slot.Snapshot, slot.Variable)); }
                }
                // A slot the loop only reads still holds its entry value in the tuple.
                if (slot.Written) {
                    storeCurrent.Add(store);
                    storeSnapshot.Add(storeSnap);
                }
            }

            // The loop runs, the locals go home, and the value is nil: a `while' has no other
            // value here, since a `break' with an argument makes the emitter give up.
            storeCurrent.Add(Ast.Constant(null, typeof(object)));
            MSA.Expression run = Ast.Block(typeof(object),
                code.Body, Ast.Block(typeof(object), storeCurrent.ToArray())
            );

            // The back-edge safe point hands the loop back through the deopt catch, so the catch
            // is always needed.
            storeSnapshot.Add(Ast.Constant(OsrLoopSite.Retry, typeof(object)));
            run = Ast.TryCatch(run,
                Ast.Catch(typeof(JitDeoptException), Ast.Block(typeof(object), storeSnapshot.ToArray())));

            prologue.Add(run);

            Type delegateType;
            switch (parameters.Length) {
                case 1: delegateType = (directArity > 0) ? typeof(Func<object, object>) : typeof(Func<object[], object>); break;
                case 2: delegateType = typeof(Func<object, object, object>); break;
                case 3: delegateType = typeof(Func<object, object, object, object>); break;
                case 4: delegateType = typeof(Func<object, object, object, object, object>); break;
                default: return null;
            }
            var lambda = Ast.Lambda(delegateType,
                Ast.Label(exit, Ast.Block(typeof(object), locals, prologue)),
                "osrjit$" + loop.Location.Start.Line,
                parameters
            );

            try {
                return lambda.Compile();
            } catch (Exception e) {
                if (OsrLoopSite.Verbose) { Console.Error.WriteLine("[osr]   compile failed: {0}", e.Message); }
                return null;
            }
        }
    }
}
