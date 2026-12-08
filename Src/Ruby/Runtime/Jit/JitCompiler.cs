/* ****************************************************************************
 *
 * -X:JIT - an experimental ZJIT-style method JIT for IronRuby.
 *
 * Takes a Ruby method AST plus the types the profiling tier observed for its
 * parameters, and builds a *typed* LambdaExpression: Integer and Float values live in
 * CLR int/long/double locals rather than boxed objects, no RubyMethodScope or MutableTuple
 * is allocated, a call to the method itself becomes a direct call to the specialized
 * entry, and there are no dynamic call sites at all.
 *
 * What it compiles: literals, locals (a boxed local is moved around, stored and tested for
 * truth), Integer/Float arithmetic, comparisons, bit operations, shifts and unary minus on
 * the library's own methods, if/unless/ternary/&&/||/!, while/until, return, multiple
 * assignment of locals, self's instance variables and attr_reader/attr_writer calls on
 * self, and Array#[], #[]=, #size. A boxed value that has to be a number - an ivar, an
 * element - is typed by a sample (what self held, what the array held, when the code was
 * compiled) and guarded.
 *
 * Everything the compiler cannot prove makes it bail out (JitBailout), in which case
 * the method keeps running on the generic body.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;
using IronRuby.Runtime.Calls;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;
    using RExpr = IronRuby.Compiler.Ast.Expression;
    using MethodDeclaration = IronRuby.Compiler.Ast.MethodDefinition;

    /// <summary>The type lattice. Deliberately tiny: this is a prototype.</summary>
    internal enum JT {
        None = 0,   // no value yet
        Never,      // bottom: the expression never produces a value (it jumped away). Unifies
                    // with anything, and is coerced by evaluating it and then falling into an
                    // unreachable default of whatever type the context wanted.
        Int,        // CLR int, an Integer that fits in an Int32
        Lng,        // CLR long, an Integer that fits in an Int64 but not an Int32 - and, inside
                    // the specialized region, any integer at all: integer arithmetic happens in
                    // long, and a result narrows back to Int only where it has to.
        Dbl,        // CLR double, a Float
        Bool,       // CLR bool, TrueClass/FalseClass
        Obj,        // boxed - anything, moved around but never operated on
    }

    internal sealed class JitBailout : Exception {
        internal static readonly JitBailout Instance = new JitBailout();
        private JitBailout() { }
    }

    /// <summary>The result of a successful specialization.</summary>
    internal sealed class JitCode {
        internal MSA.LambdaExpression/*!*/ Lambda;
        internal StrongBox<Delegate>/*!*/ SelfCell;
        internal JT ReturnType;
        internal JT[]/*!*/ ParameterTypes;
        internal bool CanDeopt;
        internal bool EmittedSelfCall;
        /// <summary>The body relies on self's class: a self-call, or an inlined attribute reader.</summary>
        internal bool RequiresReceiverClass;
        /// <summary>The body writes self's instance variables: enter it only while self is not frozen.</summary>
        internal bool RequiresUnfrozenSelf;
    }

    /// <summary>The result of specializing one `while' loop.</summary>
    internal sealed class JitLoopCode {
        internal MSA.Expression/*!*/ Body;
        internal List<JitLoopSlot>/*!*/ Slots;
        /// <summary>The body's self; the entry assigns it when the body refers to it.</summary>
        internal MSA.ParameterExpression/*!*/ Self;
        /// <summary>Non-null when the body relies on self's class: the entry insists on this one.</summary>
        internal RubyClass ReceiverClass;
        internal bool RequiresUnfrozenSelf;
    }

    internal sealed class JitCompiler {
        // Bounds the compile time a hot method can cost. 400 turned away ruby-bench's
        // 30k_variables - 300 methods of 100 locals, each ~500 nodes - whose typed bodies run
        // ~50x faster than the generic ones once compiled (~23ms each).
        internal const int MaxNodes = 1200;

        private readonly MethodDeclaration _ast;
        private readonly RubyContext/*!*/ _context;
        private readonly int _scopeDepth;

        // Locals, in nested scopes. Ruby has no block scoping, but a local first assigned
        // inside a conditionally executed region is nil on the path that skipped it, which a
        // typed int/double slot cannot represent. Declaring such a local in the region's own
        // DLR block makes any read from outside fail the lookup and bail out, which is exactly
        // the condition under which the two scopings are indistinguishable.
        private readonly List<Dictionary<string, MSA.ParameterExpression>>/*!*/ _vars =
            new List<Dictionary<string, MSA.ParameterExpression>>();
        private readonly List<Dictionary<string, JT>>/*!*/ _types = new List<Dictionary<string, JT>>();
        private readonly List<List<MSA.ParameterExpression>>/*!*/ _declared = new List<List<MSA.ParameterExpression>>();

        private readonly MSA.ParameterExpression/*!*/ _self;
        private readonly JT[]/*!*/ _paramTypes;
        private readonly string/*!*/[]/*!*/ _paramNames;

        // Self-recursion goes through this cell, filled in once the lambda is compiled.
        private readonly StrongBox<Delegate>/*!*/ _selfCell = new StrongBox<Delegate>();
        private JT _selfReturn;
        private Type _selfDelegateType;

        // Deopts and effects. A deopt restarts the generic code from the top of the restart
        // region - the method body, or the current iteration of an outlined loop - so it must
        // not come after anything observable that the region already did: an effect (an ivar
        // write) followed, in evaluation order, by an operation that can deopt would happen
        // twice. The emitter meets nodes in evaluation order, so this is tracked as it goes:
        //   _canDeopt:   the body contains an operation that can signal a deopt.
        //   _effects:    the body contains an effect.
        //   _effectSeen: an effect may already have happened on some path to the point being
        //                emitted, within the current restart region.
        // NoteDeopt and NoteEffect keep them; a deopt with _effectSeen up is a bailout. Loops,
        // whose next iteration comes after this one's effects, are handled in EmitWhile.
        private bool _canDeopt;
        private bool _effects;
        private bool _effectSeen;
        private int _deoptPoints, _effectPoints;
        private bool _selfCall;
        private int _nodes;

        // The receiver the body is being compiled for: in a method, the class the profiler saw
        // (null when it saw more than one) and the object of the call that turned it hot; in a
        // loop, self itself. The sample is only a type profile - the current values of self's
        // instance variables - and every use of it is guarded.
        private RubyClass _receiverClass;
        private object _sampleSelf;
        private bool _hasSampleSelf;

        // _classGuard: the code relies on self's class (a self-call, an inlined attribute), so
        // the entry pins it. _selfWrites: it writes self's instance variables, so the entry
        // insists that self is not frozen.
        private bool _classGuard;
        private bool _selfWrites;

        // `i += 1' statements that cannot overflow: the loop test just established i < n for an
        // Int32 n, and nothing in between assigned i (see FindSafeIncrements).
        private HashSet<RExpr> _safeIncrements;

        // The comparisons emitted with an Int32 on both sides.
        private HashSet<MethodCall> _intCompares;

        private void NoteDeopt() {
            _canDeopt = true;
            _deoptPoints++;
            if (_effectSeen) { throw Bail("an operation that can deopt after an effect"); }
        }

        private void NoteEffect() {
            _effects = true;
            _effectPoints++;
            _effectSeen = true;
        }

        // Explicit `return'. The label is created on the first one met, typed by the return type
        // the round is compiling under (_selfReturn); _returnUnion is what the values actually
        // seen so far unify to, which is how the round after this one is typed. _retype is set
        // when a return value cannot flow into the current guess at all, so the round is
        // abandoned and re-run against the wider type rather than rejected.
        private MSA.LabelTarget _returnLabel;
        private JT _returnUnion = JT.None;
        private JT _retype = JT.None;
        private bool _firstRound;

        /// <summary>The reason the last bailout gave, for IR_JIT_VERBOSE=1. Not on a fast path.</summary>
        private string _bailReason;

        private JitBailout/*!*/ Bail(string/*!*/ reason) {
            if ((JitRuntime.Verbose || Osr.OsrLoopSite.Verbose) && _bailReason == null) { _bailReason = reason; }
            return JitBailout.Instance;
        }

        private JitCompiler(MethodDeclaration/*!*/ ast, RubyContext/*!*/ context, JT[]/*!*/ paramTypes,
            RubyClass receiverClass, object sampleSelf, object[] sampleArgs) {
            _ast = ast;
            _context = context;
            _paramTypes = paramTypes;
            _scopeDepth = ast.DefinedScope.Depth;
            _self = Ast.Parameter(typeof(object), "#self");
            _receiverClass = receiverClass;
            _sampleSelf = sampleSelf;
            _hasSampleSelf = true;
            PushScope();

            var mandatory = ast.Parameters.Mandatory;
            _paramNames = new string[mandatory.Length];
            for (int i = 0; i < mandatory.Length; i++) {
                var lv = mandatory[i] as LocalVariable;
                if (lv == null) { throw JitBailout.Instance; }
                _paramNames[i] = lv.Name;
                var p = Ast.Parameter(ClrType(paramTypes[i]), lv.Name);
                _vars[0].Add(lv.Name, p);
                _types[0].Add(lv.Name, paramTypes[i]);
                if (sampleArgs != null && i < sampleArgs.Length && paramTypes[i] == JT.Obj) {
                    _localSamples[p] = sampleArgs[i];
                }
            }
        }

        /// <summary>
        /// Method mode: what a boxed local held in the call that turned the method hot (a
        /// parameter), or what the value assigned to it held then. Only a profile - see SampleOf.
        /// </summary>
        private readonly Dictionary<MSA.ParameterExpression, object> _localSamples = new Dictionary<MSA.ParameterExpression, object>();

        // ---- loop mode -------------------------------------------------------------------
        // -X:OSR points the same emitter at a `while' loop rather than a method body. The
        // difference is where the locals live: in a method they are parameters and CLR locals,
        // in a loop they are slots of the enclosing scope's MutableTuple, bound on demand as
        // the emitter meets them and loaded into typed CLR locals by the entry JitLoopCompiler
        // builds around this. Everything between those two edges is the same code.
        private readonly WhileLoopExpression _loop;
        private readonly Func<LocalVariable, JT, JitLoopSlot> _bindSlot;
        private readonly List<JitLoopSlot> _slots;
        private MSA.LabelTarget _breakLabel, _continueLabel;

        private JitCompiler(WhileLoopExpression/*!*/ loop, RubyContext/*!*/ context, int scopeDepth,
            Func<LocalVariable, JT, JitLoopSlot>/*!*/ bindSlot, bool hasSelf, object self) {
            _ast = null;
            _loop = loop;
            _context = context;
            _scopeDepth = scopeDepth;
            _bindSlot = bindSlot;
            _slots = new List<JitLoopSlot>();
            _paramTypes = new JT[0];
            _paramNames = new string[0];
            _self = Ast.Parameter(typeof(object), "#self");
            // A running loop's self is the one object it will ever have: it is the receiver
            // class and the profile both, and the entry pins it (JitLoopCode.ReceiverClass).
            _hasSampleSelf = hasSelf;
            _sampleSelf = self;
            _receiverClass = hasSelf ? JitRuntime.ClassOf(context, self) : null;
            PushScope();
        }

        /// <summary>
        /// Emits a typed body for one `while' loop. The slots it bound - the scope locals it
        /// touched, and the type each of them held when the loop turned hot - come back in the
        /// result; the caller loads and stores them, and binds Self when the body uses self.
        /// </summary>
        internal static JitLoopCode TryCompileLoop(WhileLoopExpression/*!*/ loop, RubyContext/*!*/ context,
            int scopeDepth, Func<LocalVariable, JT, JitLoopSlot>/*!*/ bindSlot, bool hasSelf, object self) {

            var c = new JitCompiler(loop, context, scopeDepth, bindSlot, hasSelf, self);
            MSA.Expression body;
            try {
                JT type;
                body = c.EmitWhile(loop, out type);
            } catch (JitBailout) {
                if (Osr.OsrLoopSite.Verbose) {
                    Console.Error.WriteLine("[osr]   rejected: {0}", c._bailReason ?? "unsupported construct");
                }
                return null;
            }
            // A deopt restores the locals to what they were at the top of the iteration and
            // hands the loop back, so the iteration is re-run: NoteDeopt made sure nothing
            // observable comes before a deopt within one. The back-edge safe point hands the loop
            // back through the same catch, so the catch is always needed - but it fires at the
            // top of an iteration, before anything observable.
            if (c._boxTemps.Count > 0) {
                body = Ast.Block(body.Type, c._boxTemps, body);
            }
            return new JitLoopCode {
                Body = body,
                Slots = c._slots,
                Self = c._self,
                ReceiverClass = c._classGuard ? c._receiverClass : null,
                RequiresUnfrozenSelf = c._selfWrites,
            };
        }

        /// <summary>The key a local is looked up under: names repeat across lexical depths.</summary>
        private string/*!*/ Key(LocalVariable/*!*/ local) {
            return (_loop == null) ? local.Name : local.Name + "@" + local.DefinitionLexicalDepth;
        }

        /// <summary>
        /// In loop mode a local the emitter has not met yet is bound to its tuple slot, typed
        /// by the value it holds right now - which is the only profile a loop that is already
        /// running needs.
        /// </summary>
        private bool BindLoopLocal(LocalVariable/*!*/ local, JT hint, out MSA.ParameterExpression p, out JT type) {
            if (TryLookup(Key(local), out p, out type)) {
                // already bound, by a read in an expression emitted since the caller looked
                return true;
            }
            var slot = _bindSlot(local, hint);
            if (slot == null) { p = null; type = JT.None; throw Bail("local " + local.Name + " holds nothing a typed slot can carry"); }
            _slots.Add(slot);
            _slotByVariable.Add(slot.Variable, slot);
            _vars[0].Add(Key(local), slot.Variable);
            _types[0].Add(Key(local), slot.Type);
            p = slot.Variable;
            type = slot.Type;
            return true;
        }

        private readonly Dictionary<MSA.ParameterExpression, JitLoopSlot> _slotByVariable =
            new Dictionary<MSA.ParameterExpression, JitLoopSlot>();

        /// <summary>
        /// The load of a slot the loop writes before it reads - a temporary of its own. What
        /// the slot held when the loop turned hot says nothing about what it holds on a later
        /// entry (the scope may be brand new, and the slot nil), so such a slot has no type
        /// guard; instead a flag says whether this run has written it. Reading it before that
        /// means the Ruby code is reading nil, which the typed body has no value for: deopt,
        /// and let the loop itself raise whatever it raises.
        /// </summary>
        private MSA.Expression/*!*/ LoadLoopSlot(MSA.ParameterExpression/*!*/ p) {
            JitLoopSlot slot;
            if (_loop != null && _slotByVariable.TryGetValue(p, out slot) && slot.Assigned != null && !_knownAssigned.Contains(p)) {
                NoteDeopt();
                return Ast.Block(p.Type,
                    Ast.IfThen(Ast.Not(slot.Assigned), Ast.Throw(Ast.Call(JitRuntime.M("OsrUnsetSlot")))),
                    p
                );
            }
            return p;
        }

        /// <summary>
        /// A store into a slot. It marks the slot written - only those are snapshotted and go
        /// home on the way out - and puts up the flag of a write-first slot.
        /// </summary>
        private MSA.Expression/*!*/ StoreLoopSlot(MSA.ParameterExpression/*!*/ p, MSA.Expression/*!*/ rhs) {
            JitLoopSlot slot;
            if (_slotByVariable.TryGetValue(p, out slot)) { slot.Written = true; }
            if (slot != null && slot.Assigned != null) {
                // From here on, in this region, its flag is known to be up.
                _knownAssigned.Add(p);
                // The flag goes up after the right hand side has run, not before: `x += 1'
                // reads x, and that read has to still see the slot as unwritten.
                return Ast.Block(p.Type, Ast.Assign(p, rhs), Ast.Assign(slot.Assigned, Ast.Constant(true)), p);
            }
            return Ast.Assign(p, rhs);
        }

        // ---- boxing a typed local once ----------------------------------------------------
        // `@x = i' ten times over, or `a[j] = i', would box i on every store - an allocation the
        // generic code, whose i is boxed already, never makes. So a typed local is boxed at its
        // first store after it was assigned, into a temporary the following stores reuse. The
        // cache only holds within straight-line code: it is emptied wherever control flow
        // branches or joins (PushScope/PopScope, loop entry) and an entry goes when its local
        // is assigned.
        private readonly Dictionary<MSA.ParameterExpression, MSA.ParameterExpression> _boxCache =
            new Dictionary<MSA.ParameterExpression, MSA.ParameterExpression>();
        private readonly List<MSA.ParameterExpression> _boxTemps = new List<MSA.ParameterExpression>();

        /// <summary><paramref name="value"/> of type <paramref name="t"/> as an object.</summary>
        private MSA.Expression/*!*/ BoxValue(MSA.Expression/*!*/ value, JT t) {
            var p = value as MSA.ParameterExpression;
            if (p == null || t == JT.Obj || t == JT.Never || !(t == JT.Int || t == JT.Lng || t == JT.Dbl)) {
                return Coerce(value, t, JT.Obj);
            }
            MSA.ParameterExpression boxed;
            if (_boxCache.TryGetValue(p, out boxed)) { return boxed; }
            boxed = Ast.Variable(typeof(object), "#boxed-" + p.Name);
            _boxTemps.Add(boxed);
            _boxCache[p] = boxed;
            return Ast.Assign(boxed, Coerce(p, t, JT.Obj));
        }

        // Write-first slots whose flag is known to be up at the point being emitted: a store to
        // them dominates it. A read of one of these needs no check - which matters, because the
        // check is a deopt point, and so would make `@a = x; @b = x' unspecializable. Entries
        // made inside a conditionally run region go when it ends; a flag never comes down.
        private HashSet<MSA.ParameterExpression> _knownAssigned = new HashSet<MSA.ParameterExpression>();
        private readonly Stack<HashSet<MSA.ParameterExpression>> _knownAssignedSaved = new Stack<HashSet<MSA.ParameterExpression>>();

        private void PushScope() {
            _knownAssignedSaved.Push(new HashSet<MSA.ParameterExpression>(_knownAssigned));
            _boxCache.Clear();
            _vars.Add(new Dictionary<string, MSA.ParameterExpression>());
            _types.Add(new Dictionary<string, JT>());
            _declared.Add(new List<MSA.ParameterExpression>());
        }

        private List<MSA.ParameterExpression>/*!*/ PopScope() {
            _knownAssigned = _knownAssignedSaved.Pop();
            _boxCache.Clear();
            int last = _vars.Count - 1;
            var declared = _declared[last];
            _vars.RemoveAt(last);
            _types.RemoveAt(last);
            _declared.RemoveAt(last);
            return declared;
        }

        private bool TryLookup(string/*!*/ name, out MSA.ParameterExpression p, out JT type) {
            for (int i = _vars.Count - 1; i >= 0; i--) {
                if (_vars[i].TryGetValue(name, out p)) { type = _types[i][name]; return true; }
            }
            p = null;
            type = JT.None;
            return false;
        }

        private MSA.ParameterExpression/*!*/ Declare(string/*!*/ name, JT type) {
            var p = Ast.Parameter(ClrType(type), name);
            int last = _vars.Count - 1;
            _vars[last].Add(name, p);
            _types[last].Add(name, type);
            _declared[last].Add(p);
            return p;
        }

        /// <summary>Emits a conditionally executed statement list in its own local scope.</summary>
        private MSA.Expression/*!*/ EmitRegion(Statements statements, out JT type) {
            return EmitRegion(statements, false, out type);
        }

        private MSA.Expression/*!*/ EmitRegion(Statements statements, bool valueIgnored, out JT type) {
            PushScope();
            var e = EmitStatements(statements, valueIgnored, out type);
            var declared = PopScope();
            return declared.Count > 0 ? Ast.Block(ClrType(type), declared, e) : e;
        }

        private MSA.Expression/*!*/ EmitRegion(RExpr/*!*/ node, out JT type) {
            PushScope();
            var e = Emit(node, out type);
            var declared = PopScope();
            return declared.Count > 0 ? Ast.Block(ClrType(type), declared, e) : e;
        }

        private static Type/*!*/ ClrType(JT t) {
            switch (t) {
                case JT.Int: return typeof(int);
                case JT.Lng: return typeof(long);
                case JT.Dbl: return typeof(double);
                case JT.Bool: return typeof(bool);
                default: return typeof(object);
            }
        }

        /// <summary>
        /// Compiles a typed body for the given parameter types. Returns null when the method
        /// cannot be specialized.
        /// </summary>
        internal static JitCode TryCompile(MethodDeclaration/*!*/ ast, RubyContext/*!*/ context, JT[]/*!*/ paramTypes,
            RubyClass receiverClass, object sampleSelf, object[] sampleArgs) {
            paramTypes = KeepUnusedParametersBoxed(ast, paramTypes);

            // The self-recursive call needs the method's return type before the body has been
            // typed. Guess, compile, and re-run once if the guess was wrong.
            // Rounds: each retry widens the guess (Int -> Lng -> Dbl/Obj), so the lattice bounds
            // how many there can be; a guess that does not settle is rejected.
            JT guess = JT.None;
            for (int round = 0; round < 5; round++) {
                var c = new JitCompiler(ast, context, paramTypes, receiverClass, sampleSelf, sampleArgs);
                c._firstRound = (guess == JT.None);
                c._selfReturn = c._firstRound ? JT.Int : guess;
                c._selfDelegateType = DelegateType(paramTypes, c._selfReturn);
                if (c._selfDelegateType == null) { return null; }

                JT actual;
                MSA.Expression body;
                try {
                    body = c.EmitBody(out actual);
                } catch (JitBailout) {
                    // A `return' whose value does not fit the type this round assumed is not a
                    // rejection, it is a re-run against the type that does fit.
                    if (c._retype != JT.None && c._retype != c._selfReturn) { guess = c._retype; continue; }
                    if (JitRuntime.Verbose) {
                        Console.Error.WriteLine("[jit] rejected {0} arity {1}: {2}", ast.Name, paramTypes.Length,
                            c._bailReason ?? "unsupported construct");
                    }
                    return null;
                }

                // The method's value is the value it falls off with, unified with every value an
                // explicit `return' hands back.
                JT result = (c._returnUnion == JT.None) ? actual : Merge(actual, c._returnUnion);
                if (result != c._selfReturn) {
                    if (result == guess) { return null; }    // did not settle
                    guess = result;
                    continue;
                }

                // The return label carries every explicit `return'; the body falls into it.
                if (actual != result || c._returnLabel != null) {
                    body = c.Coerce(body, actual, result);
                }
                if (c._returnLabel != null) {
                    body = Ast.Label(c._returnLabel, body);
                }
                actual = result;

                // A body that can deopt mid-flight is only safe to restart if nothing it has
                // already done is observable. NoteDeopt saw to that within one invocation; a
                // self-call is the one thing it cannot see through, since the callee's effects
                // and its deopt both happen inside the call, before or after the caller's own.
                if (c._selfCall && c._canDeopt && c._effects) {
                    if (JitRuntime.Verbose) {
                        Console.Error.WriteLine("[jit] rejected {0} arity {1}: a self-call in a body with both effects and deopts",
                            ast.Name, paramTypes.Length);
                    }
                    return null;
                }

                var parameters = new List<MSA.ParameterExpression>(paramTypes.Length + 1);
                parameters.Add(c._self);
                var functionScope = new List<MSA.ParameterExpression>(c._declared[0]);
                functionScope.AddRange(c._boxTemps);
                for (int i = 0; i < c._paramNames.Length; i++) {
                    var p = c._vars[0][c._paramNames[i]];
                    parameters.Add(p);
                    functionScope.Remove(p);
                }
                if (functionScope.Count > 0) {
                    body = Ast.Block(functionScope, body);
                }
                return new JitCode {
                    Lambda = Ast.Lambda(c._selfDelegateType, body, "jit$" + ast.Name, parameters),
                    SelfCell = c._selfCell,
                    ReturnType = actual,
                    ParameterTypes = paramTypes,
                    CanDeopt = c._canDeopt,
                    EmittedSelfCall = c._selfCall,
                    RequiresReceiverClass = c._selfCall || c._classGuard,
                    RequiresUnfrozenSelf = c._selfWrites,
                };
            }
            return null;
        }

        /// <summary>
        /// A parameter the body never does arithmetic with - `def get(x) x end', `def set(v) @v =
        /// v end' - is better left boxed whatever the profile saw: unboxing it at the entry only
        /// to box it again on the way out allocates a new object per call where the generic body
        /// hands the caller's own back. Syntactic, and conservative: any use as an operand, an
        /// index, a self-call argument or the source of a local's value counts.
        /// </summary>
        private static JT[]/*!*/ KeepUnusedParametersBoxed(MethodDeclaration/*!*/ ast, JT[]/*!*/ paramTypes) {
            var mandatory = ast.Parameters.Mandatory;
            JT[] result = null;
            var finder = new NumericUseFinder(ast.Name);
            finder.Walk(ast.Body);
            for (int i = 0; i < paramTypes.Length && i < mandatory.Length; i++) {
                var lv = mandatory[i] as LocalVariable;
                if (paramTypes[i] != JT.Obj && lv != null && !finder.Opaque && !finder.Used.Contains(lv.Name)) {
                    if (result == null) { result = (JT[])paramTypes.Clone(); }
                    result[i] = JT.Obj;
                }
            }
            return result ?? paramTypes;
        }

        private sealed class NumericUseFinder : Walker {
            private readonly string/*!*/ _methodName;
            internal readonly HashSet<string>/*!*/ Used = new HashSet<string>();
            internal bool Opaque;

            internal NumericUseFinder(string/*!*/ methodName) {
                _methodName = methodName;
            }

            private void Mark(RExpr node) {
                var local = node as LocalVariable;
                if (local != null) { Used.Add(local.Name); }
            }

            public override bool Enter(MethodCall/*!*/ node) {
                var args = node.Arguments;
                if (node.Target != null) {
                    // an operator's operands, an index
                    Mark(node.Target);
                    if (args != null) { foreach (var a in args.Expressions) { Mark(a); } }
                } else if (node.MethodName == _methodName && args != null) {
                    // a self-call's arguments become typed parameters
                    foreach (var a in args.Expressions) { Mark(a); }
                }
                return true;
            }

            public override bool Enter(SimpleAssignmentExpression/*!*/ node) {
                // `x op= v' uses both; `y = x' gives y whatever x is, so x counts
                if (node.Operation != null) { Mark(node.Left); }
                if (!(node.Left is InstanceVariable)) { Mark(node.Right); }
                return true;
            }

            public override bool Enter(ParallelAssignmentExpression/*!*/ node) {
                foreach (var r in node.Right) { Mark(r); }
                return true;
            }

            public override bool Enter(ArrayItemAccess/*!*/ node) {
                foreach (var a in node.Arguments.Expressions) { Mark(a); }
                return true;
            }

            // Forms the compiler rejects anyway, and blocks, which could see the parameter.
            public override bool Enter(BlockDefinition/*!*/ node) { Opaque = true; return false; }
        }

        /// <summary>Func&lt;object self, T1..Tn, TRet&gt;.</summary>
        private static Type DelegateType(JT[]/*!*/ ps, JT ret) {
            var types = new Type[ps.Length + 2];
            types[0] = typeof(object);
            for (int i = 0; i < ps.Length; i++) { types[i + 1] = ClrType(ps[i]); }
            types[ps.Length + 1] = ClrType(ret);
            switch (ps.Length) {
                case 0: return typeof(Func<,>).MakeGenericType(types);
                case 1: return typeof(Func<,,>).MakeGenericType(types);
                case 2: return typeof(Func<,,,>).MakeGenericType(types);
                case 3: return typeof(Func<,,,,>).MakeGenericType(types);
                default: return null;
            }
        }

        // ---- emission ----------------------------------------------------------------------

        private MSA.Expression/*!*/ EmitBody(out JT type) {
            var body = _ast.Body;
            if (body.RescueClauses != null || body.ElseStatements != null || body.EnsureStatements != null) {
                throw JitBailout.Instance;
            }
            return EmitStatements(body.Statements, out type);
        }

        // Set for the one Emit that is about to compile a statement whose value nobody reads; Emit
        // takes it and clears it, so it never reaches a subexpression.
        private bool _valueIgnored;

        private MSA.Expression/*!*/ EmitStatements(Statements statements, out JT type) {
            return EmitStatements(statements, false, out type);
        }

        private MSA.Expression/*!*/ EmitStatements(Statements statements, bool valueIgnored, out JT type) {
            if (statements == null || statements.Count == 0) {
                type = JT.Obj;
                return Ast.Constant(null, typeof(object));
            }
            if (statements.Count == 1) {
                _valueIgnored = valueIgnored;
                return Emit(statements.First, out type);
            }
            var parts = new List<MSA.Expression>();
            foreach (var s in statements.AllButLast) {
                JT ignored;
                _valueIgnored = true;
                parts.Add(Emit(s, out ignored));
            }
            _valueIgnored = valueIgnored;
            parts.Add(Emit(statements.Last, out type));
            return Ast.Block(ClrType(type), parts);
        }

        /// <summary>
        /// The node dispatch. ADDING A CASE HERE MEANS ADDING ONE TO <see cref="JitScreen"/> at
        /// the bottom of this file: the screen decides, before a method is ever wrapped, whether
        /// this method could accept its body, and a node kind it has not been told about is a
        /// method the JIT quietly stops speeding up. IR_JIT_VERBOSE=1 prints the histogram of
        /// node kinds the screen rejected, so the omission shows up there.
        /// </summary>
        private MSA.Expression/*!*/ Emit(RExpr/*!*/ node, out JT type) {
            if (++_nodes > MaxNodes) { throw Bail("too many nodes"); }
            bool valueIgnored = _valueIgnored;
            _valueIgnored = false;

            var literal = node as Literal;
            if (literal != null) { return EmitLiteral(literal, out type); }

            var local = node as LocalVariable;
            if (local != null) { return EmitLocalRead(local, out type); }

            var assign = node as SimpleAssignmentExpression;
            if (assign != null) { return EmitAssignment(assign, out type); }

            var parallel = node as ParallelAssignmentExpression;
            if (parallel != null) { return EmitParallelAssignment(parallel, valueIgnored, out type); }

            var call = node as MethodCall;
            if (call != null) { return EmitCall(call, out type); }

            var cond = node as ConditionalExpression;
            if (cond != null) { return EmitIfLike(cond.Condition, cond.TrueExpression, cond.FalseExpression, out type); }

            var ifExpr = node as IfExpression;
            if (ifExpr != null) { return EmitIf(ifExpr, out type); }

            var unless = node as UnlessExpression;
            if (unless != null) { return EmitUnless(unless, out type); }

            var not = node as NotExpression;
            if (not != null) {
                // `!x' is a call of x's #! - which the program may have redefined. The operand is
                // taken as a value, so that `!(a && b)' asks the class of whichever one it is.
                JT operandType;
                var operand = Emit(not.Expression, out operandType);
                RequireBuiltin(operandType, "!");
                type = JT.Bool;
                return Ast.Not(Truthiness(operand, operandType));
            }

            var and = node as AndExpression;
            if (and != null) { return EmitAndOr(and.Left, and.Right, true, out type); }

            var or = node as OrExpression;
            if (or != null) { return EmitAndOr(or.Left, or.Right, false, out type); }

            var ivar = node as InstanceVariable;
            if (ivar != null) { return EmitIVarRead(ivar.Name, out type); }

            var self = node as SelfReference;
            if (self != null) {
                type = JT.Obj;
                return _self;
            }

            var loop = node as WhileLoopExpression;
            if (loop != null) { return EmitWhile(loop, out type); }

            if (_loop != null && _breakLabel != null) {
                var brk = node as BreakStatement;
                if (brk != null) {
                    if (brk.Arguments != null) { throw JitBailout.Instance; }
                    type = JT.Obj;
                    return Ast.Block(typeof(object), Ast.Break(_breakLabel), Ast.Constant(null, typeof(object)));
                }
                var nxt = node as NextStatement;
                if (nxt != null) {
                    if (nxt.Arguments != null) { throw JitBailout.Instance; }
                    type = JT.Obj;
                    return Ast.Block(typeof(object), Ast.Continue(_continueLabel), Ast.Constant(null, typeof(object)));
                }
            }

            var ret = node as ReturnStatement;
            if (ret != null) { return EmitReturn(ret, out type); }

            var body = node as Body;
            if (body != null) {
                if (body.RescueClauses != null || body.ElseStatements != null || body.EnsureStatements != null) {
                    throw Bail("begin with rescue/else/ensure");
                }
                return EmitStatements(body.Statements, out type);
            }

            // `(a; b)' - and what the parser makes of `a[i] op= v' with a non-literal index: the
            // index evaluated once into a temporary, then the assignment through it.
            var block = node as BlockExpression;
            if (block != null) { return EmitStatements(block.Statements, out type); }

            throw Bail("node: " + node.GetType().Name);
        }

        private MSA.Expression/*!*/ EmitLiteral(Literal/*!*/ literal, out JT type) {
            object v = literal.Value;
            if (v is int) { type = JT.Int; return Ast.Constant((int)v, typeof(int)); }
            if (v is long) { type = JT.Lng; return Ast.Constant((long)v, typeof(long)); }
            if (v is double) { type = JT.Dbl; return Ast.Constant((double)v, typeof(double)); }
            if (v is bool) { type = JT.Bool; return Ast.Constant((bool)v, typeof(bool)); }
            if (v == null) { type = JT.Obj; return Ast.Constant(null, typeof(object)); }
            throw Bail("literal: " + (v == null ? "nil" : v.GetType().Name));
        }

        private MSA.Expression/*!*/ EmitLocalRead(LocalVariable/*!*/ local, out JT type) {
            if (_loop == null && local.DefinitionLexicalDepth != _scopeDepth) { throw Bail("read of an outer local: " + local.Name); }
            MSA.ParameterExpression p;
            if (!TryLookup(Key(local), out p, out type)) {
                if (_loop != null) {
                    BindLoopLocal(local, JT.None, out p, out type);
                    return LoadLoopSlot(p);
                }
                // A local read before any assignment is nil in Ruby; not modelled.
                throw Bail("local read before assignment: " + local.Name);
            }
            return (_loop != null) ? LoadLoopSlot(p) : p;
        }

        // ---- instance variables and attributes of self -------------------------------------

        /// <summary>
        /// `@x'. The read goes through an inline cache of its own, as in the interpreter; what
        /// comes back is typed by what self's @x holds right now - an Integer or a Float is
        /// unboxed behind a type check, which deopts when a later value is of another class.
        /// Anything else stays boxed, and is only moved around.
        /// </summary>
        private MSA.Expression/*!*/ EmitIVarRead(string/*!*/ name, out JT type) {
            MSA.Expression read = Ast.Call(JitRuntime.M("GetIVar"), Ast.Constant(_context), _self, Ast.Constant(new InstanceVariableSite(name)));

            object sample;
            if (!_hasSampleSelf || !_context.TryGetInstanceVariable(_sampleSelf, name, out sample)) {
                type = JT.Obj;
                return read;
            }
            if (sample is int) { type = JT.Int; }
            else if (sample is long) { type = JT.Lng; }
            else if (sample is double) { type = JT.Dbl; }
            else { type = JT.Obj; return read; }
            return EmitUnboxGuarded(read, type);
        }

        /// <summary>A boxed value that is expected to be of type t: unbox it, or deopt.</summary>
        private MSA.Expression/*!*/ EmitUnboxGuarded(MSA.Expression/*!*/ boxed, JT t) {
            NoteDeopt();
            var v = Ast.Variable(typeof(object), "#boxed");
            MSA.Expression test, unbox;
            switch (t) {
                case JT.Int: test = Ast.TypeIs(v, typeof(int)); unbox = Ast.Unbox(v, typeof(int)); break;
                case JT.Dbl: test = Ast.TypeIs(v, typeof(double)); unbox = Ast.Unbox(v, typeof(double)); break;
                case JT.Lng:
                    // An Integer carried as a long takes either representation.
                    test = Ast.Call(JitRuntime.M("IsIntegral"), v);
                    unbox = Ast.Call(JitRuntime.M("ToLong"), v);
                    break;
                default: throw new InvalidOperationException();
            }
            return Ast.Block(ClrType(t), new[] { v },
                Ast.Assign(v, boxed),
                Ast.IfThen(Ast.Not(test), ThrowDeopt()),
                unbox
            );
        }

        /// <summary>`@x = v'. An effect; the entry makes sure self is not frozen.</summary>
        private MSA.Expression/*!*/ EmitIVarWrite(string/*!*/ name, MSA.Expression/*!*/ value, JT vt) {
            if (vt == JT.Never) { return value; }
            NoteEffect();
            _selfWrites = true;
            if (vt == JT.Obj) {
                return Ast.Call(JitRuntime.M("SetIVar"), Ast.Constant(_context), _self, value, Ast.Constant(new InstanceVariableSite(name)));
            }
            if (value is MSA.ParameterExpression) {
                // `@x = i': the value is the local, boxed once for however many stores follow.
                return Ast.Block(value.Type,
                    Ast.Call(JitRuntime.M("SetIVar"), Ast.Constant(_context), _self, BoxValue(value, vt), Ast.Constant(new InstanceVariableSite(name))),
                    value
                );
            }
            // The assignment's value is the value assigned, typed as it was.
            var t = Ast.Variable(ClrType(vt), "#assigned");
            return Ast.Block(t.Type, new[] { t },
                Ast.Assign(t, value),
                Ast.Call(JitRuntime.M("SetIVar"), Ast.Constant(_context), _self, Coerce(t, vt, JT.Obj), Ast.Constant(new InstanceVariableSite(name))),
                t
            );
        }

        /// <summary>
        /// The attribute reader or writer a call on self resolves to, if that is what it is.
        /// Resolved against the receiver class the entry pins, and the global method version
        /// every entry checks covers any later redefinition.
        /// </summary>
        private RubyAttributeAccessorInfo ResolveSelfAttribute(string/*!*/ name) {
            if (_receiverClass == null) { return null; }
            var resolved = _receiverClass.ResolveMethod(name, VisibilityContext.AllVisible);
            if (!resolved.Found) { return null; }
            var info = resolved.Info as RubyAttributeAccessorInfo;
            if (info == null) { return null; }
            // attr_reader :x reads @x; the method may since have been aliased under another name,
            // which reads the same @x - the info knows which.
            return info;
        }

        /// <summary>`x' / `self.x' calling an attr_reader: the read of its instance variable.</summary>
        private bool TryEmitAttributeRead(MethodCall/*!*/ node, out MSA.Expression result, out JT type) {
            result = null;
            type = JT.None;
            bool onSelf = (node.Target == null) || (node.Target is SelfReference);
            if (!onSelf || node.Block != null || (node.Arguments != null && node.Arguments.Expressions.Length != 0)) { return false; }
            var reader = ResolveSelfAttribute(node.MethodName) as RubyAttributeReaderInfo;
            if (reader == null) { return false; }
            _classGuard = true;
            result = EmitIVarRead(reader.InstanceVariableName, out type);
            return true;
        }

        /// <summary>`self.x = v' / `self.x op= v' calling an attr_writer: the write of its instance variable.</summary>
        private MSA.Expression/*!*/ EmitAttributeWrite(AttributeAccess/*!*/ node, string op, RExpr/*!*/ right, out JT type) {
            if (!(node.Qualifier is SelfReference)) { throw Bail("attribute assignment on another object"); }
            var writer = ResolveSelfAttribute(node.Name) as RubyAttributeWriterInfo;
            if (writer == null) { throw Bail("self." + node.Name + " is not an attribute writer"); }
            string ivarName = writer.InstanceVariableName;
            _classGuard = true;

            JT vt;
            MSA.Expression v;
            if (op != null) {
                // `self.x op= v' reads through the reader, which must be the matching attr_reader.
                string readerName = node.Name.Substring(0, node.Name.Length - 1);
                var reader = ResolveSelfAttribute(readerName) as RubyAttributeReaderInfo;
                if (reader == null || reader.InstanceVariableName != ivarName) { throw Bail("self." + readerName + " is not the matching reader"); }
                JT xt;
                var x = EmitIVarRead(ivarName, out xt);
                var rv = Emit(right, out vt);
                if (!IsNumeric(xt) || !IsNumeric(vt)) { throw Bail("self.x op= v on " + xt + ", " + vt); }
                v = EmitReadFirstBinary(op, x, xt, rv, vt, "#" + ivarName, out vt);
            } else {
                v = Emit(right, out vt);
                if (vt == JT.Never) { type = JT.Never; return v; }
            }
            type = vt;
            return EmitIVarWrite(ivarName, v, vt);
        }

        /// <summary>
        /// `a && b' / `a || b' as a value: Ruby's is the value of whichever operand decided, not
        /// a boolean - `n > 0 && n' is n or false. In a condition EmitCondition takes the shorter
        /// way; here the result keeps the class of the operand it came from.
        /// </summary>
        private MSA.Expression/*!*/ EmitAndOr(RExpr/*!*/ left, RExpr/*!*/ right, bool isAnd, out JT type) {
            JT lt;
            var l = Emit(left, out lt);
            if (lt == JT.Never) { type = JT.Never; return l; }

            bool before = _effectSeen;
            PushScope();
            JT rt;
            var r = Emit(right, out rt);
            if (PopScope().Count > 0) { throw Bail("a local first assigned on one side of " + (isAnd ? "&&" : "||")); }

            if (lt == JT.Bool) {
                // The right operand only runs on one path; its effects join the other path's.
                if (rt == JT.Bool) { type = JT.Bool; return isAnd ? Ast.AndAlso(l, r) : Ast.OrElse(l, r); }
                var lv = Ast.Variable(typeof(bool), "#left");
                var decided = Ast.Constant(!isAnd);    // `false && _' is false, `true || _' is true
                var joined = isAnd
                    ? Join(lv, r, rt, decided, JT.Bool, out type)
                    : Join(lv, decided, JT.Bool, r, rt, out type);
                return Ast.Block(joined.Type, new[] { lv }, Ast.Assign(lv, l), joined);
            }
            if (IsNumeric(lt)) {
                // A number is always truthy: `n && x' is x, and `n || x' is n, x never runs.
                if (isAnd) { type = rt; return Ast.Block(r.Type, l, r); }
                _effectSeen = before;
                type = lt;
                return l;
            }
            if (lt == JT.Obj) {
                // Truthiness of a boxed value, which is kept: `x && y' is x when x is nil/false.
                var lv = Ast.Variable(typeof(object), "#left");
                var test = Ast.Call(JitRuntime.M("IsTruthy"), lv);
                var joined = isAnd
                    ? Join(test, r, rt, lv, JT.Obj, out type)
                    : Join(test, lv, JT.Obj, r, rt, out type);
                return Ast.Block(joined.Type, new[] { lv }, Ast.Assign(lv, l), joined);
            }
            throw Bail((isAnd ? "&&" : "||") + " on " + lt);
        }

        private MSA.Expression/*!*/ EmitAssignment(SimpleAssignmentExpression/*!*/ node, out JT type) {
            string op = node.Operation;
            if (op == "&&" || op == "||") { throw Bail("assignment " + op + "="); }

            var ivarTarget = node.Left as InstanceVariable;
            if (ivarTarget != null) {
                JT vt;
                MSA.Expression v;
                if (op != null) {
                    // `@x op= v': @x is read, then v evaluated, then the operator - Ruby's order.
                    JT xt;
                    var x = EmitIVarRead(ivarTarget.Name, out xt);
                    var rv = Emit(node.Right, out vt);
                    if (!IsNumeric(xt) || !IsNumeric(vt)) { throw Bail("@x op= v on " + xt + ", " + vt); }
                    v = EmitReadFirstBinary(op, x, xt, rv, vt, "#" + ivarTarget.Name, out vt);
                } else {
                    v = Emit(node.Right, out vt);
                    if (vt == JT.Never) { type = JT.Never; return v; }
                }
                type = vt;
                return EmitIVarWrite(ivarTarget.Name, v, vt);
            }

            var attrTarget = node.Left as AttributeAccess;
            if (attrTarget != null) { return EmitAttributeWrite(attrTarget, op, node.Right, out type); }

            var itemTarget = node.Left as ArrayItemAccess;
            if (itemTarget != null) { return EmitArrayWrite(itemTarget, op, node.Right, out type); }

            var target = node.Left as LocalVariable;
            if (target == null) { throw Bail("assignment to " + node.Left.GetType().Name); }
            if (_loop == null && target.DefinitionLexicalDepth != _scopeDepth) { throw Bail("assignment to an outer local"); }

            MSA.ParameterExpression p;
            JT lt;
            bool known = TryLookup(Key(target), out p, out lt);

            JT rhsType;
            MSA.Expression rhs;
            if (op != null) {
                // `x op= v' is `x = x op v', with x read before v is evaluated - which matters
                // when v assigns x: `x += (x = 5)' adds 5 to the old x.
                if (!known && _loop != null) {
                    // x is read first, so it is the type it holds now, guarded at entry - not a
                    // write-first slot, whose every read checks a flag.
                    known = BindLoopLocal(target, JT.None, out p, out lt);
                }
                if (!known) { throw Bail("x op= v on an unassigned local: " + target.Name); }
                var x = (_loop != null) ? LoadLoopSlot(p) : (MSA.Expression)p;
                var v = Emit(node.Right, out rhsType);
                if (!IsNumeric(lt) || !IsNumeric(rhsType)) { throw Bail("x op= v on " + lt + ", " + rhsType); }

                if (_safeIncrements != null && _safeIncrements.Contains(node) && lt == JT.Int && rhsType == JT.Int) {
                    // `i += 1' right after the loop test established i < n for an Int32 n: it
                    // cannot overflow, so it is a plain int add with nothing to deopt.
                    RequireBuiltin(lt, op);
                    rhs = (op == "+") ? Ast.Add(x, v) : Ast.Subtract(x, v);
                } else {
                    rhs = EmitReadFirstBinary(op, x, lt, v, rhsType, "#" + target.Name, out rhsType);
                }
            } else {
                rhs = Emit(node.Right, out rhsType);
                if (rhsType == JT.Never) {
                    // `x = (return v)': only the jump happens.
                    type = JT.Never;
                    return rhs;
                }
                // The right side may have bound the local itself (`s = s + i' reads s first).
                known = TryLookup(Key(target), out p, out lt);
                if (!known && _loop != null) {
                    // The slot exists in the tuple whether or not the loop has read it yet, and
                    // it is written back on the way out, so it has to be bound rather than
                    // declared.
                    known = BindLoopLocal(target, rhsType, out p, out lt);
                }
            }

            return EmitLocalStore(target, known, p, lt, rhs, rhsType, node.Right, out type);
        }

        /// <summary>
        /// The store of a value into a local: <paramref name="known"/> says whether it already has a
        /// variable (<paramref name="p"/>, of type <paramref name="lt"/>); if not, one is declared.
        /// </summary>
        private MSA.Expression/*!*/ EmitLocalStore(LocalVariable/*!*/ target, bool known, MSA.ParameterExpression p, JT lt,
            MSA.Expression/*!*/ rhs, JT rhsType, RExpr sampleSource, out JT type) {
            if (known) {
                if (lt != rhsType) {
                    if (lt == JT.Obj) {
                        // A boxed local holds anything, so the value is boxed into it.
                        rhs = Coerce(rhs, rhsType, JT.Obj);
                    } else if (IsInteger(lt) && IsInteger(rhsType)) {
                        // Int and Lng are two representations of one Ruby class, so a store
                        // across them is a widening or a narrowing, not a type change.
                        rhs = Coerce(rhs, rhsType, lt);
                    } else {
                        // Anything else would change the class of the value a typed slot holds.
                        throw Bail("store of " + rhsType + " into a " + lt + " local: " + target.Name);
                    }
                    rhsType = lt;
                }
            } else {
                p = Declare(target.Name, rhsType);
                if (rhsType == JT.Obj && sampleSource != null) {
                    object sample;
                    if (TrySampleOf(sampleSource, out sample)) { _localSamples[p] = sample; }
                }
            }
            type = rhsType;
            _boxCache.Remove(p);
            return (_loop != null) ? StoreLoopSlot(p, rhs) : (MSA.Expression)Ast.Assign(p, rhs);
        }

        /// <summary>
        /// `a, b = x, y' onto locals, as a statement: its value - an Array of the right side -
        /// is only allowed to go unread. Every right-hand value is computed before any local is
        /// assigned, so `a, b = b, a + b' reads the old a and b.
        /// </summary>
        private MSA.Expression/*!*/ EmitParallelAssignment(ParallelAssignmentExpression/*!*/ node, bool valueIgnored, out JT type) {
            if (!valueIgnored) { throw Bail("the value of a multiple assignment"); }
            var lhs = node.Left;
            var rhs = node.Right;
            if (lhs.HasUnsplattedValue || lhs.LeftValues.Length != rhs.Length) { throw Bail("a multiple assignment that is not one-to-one"); }

            var temps = new List<MSA.ParameterExpression>(rhs.Length);
            var types = new JT[rhs.Length];
            var parts = new List<MSA.Expression>();
            for (int k = 0; k < rhs.Length; k++) {
                if (rhs[k] is SplattedArgument) { throw Bail("a splat in a multiple assignment"); }
                if (!(lhs.LeftValues[k] is LocalVariable)) { throw Bail("a multiple assignment to " + lhs.LeftValues[k].GetType().Name); }
                var v = Emit(rhs[k], out types[k]);
                if (types[k] == JT.Never) { throw Bail("a jump in a multiple assignment"); }
                var temp = Ast.Variable(ClrType(types[k]), "#rhs" + k);
                temps.Add(temp);
                parts.Add(Ast.Assign(temp, v));
            }
            for (int k = 0; k < rhs.Length; k++) {
                var target = (LocalVariable)lhs.LeftValues[k];
                if (_loop == null && target.DefinitionLexicalDepth != _scopeDepth) { throw Bail("assignment to an outer local"); }
                MSA.ParameterExpression p;
                JT lt;
                bool known = TryLookup(Key(target), out p, out lt);
                if (!known && _loop != null) {
                    known = BindLoopLocal(target, types[k], out p, out lt);
                }
                JT ignored;
                parts.Add(EmitLocalStore(target, known, p, lt, temps[k], types[k], rhs[k], out ignored));
            }
            parts.Add(Ast.Constant(null, typeof(object)));
            type = JT.Obj;
            return Ast.Block(typeof(object), temps, parts);
        }

        /// <summary>
        /// `x op v' where x was read before v was evaluated. When v is a constant or a plain local
        /// its evaluation cannot change x, and x is used as it is; otherwise x is saved first.
        /// </summary>
        private MSA.Expression/*!*/ EmitReadFirstBinary(string/*!*/ op, MSA.Expression/*!*/ x, JT xt,
            MSA.Expression/*!*/ v, JT vt, string/*!*/ name, out JT type) {
            if (v is MSA.ConstantExpression || v is MSA.ParameterExpression) {
                return EmitBinary(op, x, xt, v, vt, out type);
            }
            var saved = Ast.Variable(x.Type, name);
            var bin = EmitBinary(op, saved, xt, v, vt, out type);
            return Ast.Block(bin.Type, new[] { saved }, Ast.Assign(saved, x), bin);
        }

        /// <summary>
        /// `if c0; b0; elsif c1; b1; ... else e; end'. Emitted in evaluation order - c0, b0, c1,
        /// b1, ..., e - so that NoteDeopt sees effects in the order they happen, then folded
        /// into nested conditionals from the end. Each arm starts from what was seen before it,
        /// and what may have happened after the whole `if' is the union over the arms.
        ///
        /// An elsif condition only runs when every condition before it was false, so a local
        /// it assigns first would be nil on the other paths - which a typed slot cannot say.
        /// </summary>
        private MSA.Expression/*!*/ EmitIf(IfExpression/*!*/ node, out JT type) {
            var tests = new List<MSA.Expression>();
            var arms = new List<MSA.Expression>();
            var armTypes = new List<JT>();
            bool seenAfter = false;

            tests.Add(EmitCondition(node.Condition));
            bool seenAtTest = _effectSeen;
            JT t;
            arms.Add(EmitRegion(node.Body, out t));
            armTypes.Add(t);
            seenAfter |= _effectSeen;
            _effectSeen = seenAtTest;

            MSA.Expression elseExpr = null;
            JT elseType = JT.Obj;
            var clauses = node.ElseIfClauses;
            if (clauses != null) {
                for (int i = 0; i < clauses.Count; i++) {
                    var clause = clauses[i];
                    if (clause.Condition == null) {
                        if (i != clauses.Count - 1) { throw Bail("else before elsif"); }
                        elseExpr = EmitRegion(clause.Statements, out elseType);
                        break;
                    }
                    PushScope();
                    tests.Add(EmitCondition(clause.Condition));
                    if (PopScope().Count > 0) { throw Bail("a local first assigned in an elsif condition"); }
                    seenAtTest = _effectSeen;
                    arms.Add(EmitRegion(clause.Statements, out t));
                    armTypes.Add(t);
                    seenAfter |= _effectSeen;
                    _effectSeen = seenAtTest;
                }
            }
            if (elseExpr == null) {
                elseExpr = Ast.Constant(null, typeof(object));
            }
            // falling through every test, or running the else, starts from the last test
            _effectSeen |= seenAfter;

            for (int k = tests.Count - 1; k >= 0; k--) {
                elseExpr = Join(tests[k], arms[k], armTypes[k], elseExpr, elseType, out elseType);
            }
            type = elseType;
            return elseExpr;
        }

        private MSA.Expression/*!*/ EmitUnless(UnlessExpression/*!*/ node, out JT type) {
            var test = EmitCondition(node.Condition);
            bool seenAtTest = _effectSeen;
            JT thenType;
            var thenExpr = EmitRegion(node.Statements, out thenType);
            bool seenAfterThen = _effectSeen;
            _effectSeen = seenAtTest;
            MSA.Expression elseExpr = Ast.Constant(null, typeof(object));
            JT elseType = JT.Obj;
            if (node.ElseClause != null) {
                if (node.ElseClause.Condition != null) { throw Bail("unless with elsif"); }
                elseExpr = EmitRegion(node.ElseClause.Statements, out elseType);
            }
            _effectSeen |= seenAfterThen;
            return Join(Ast.Not(test), thenExpr, thenType, elseExpr, elseType, out type);
        }

        /// <summary>
        /// `while c; body; end' / `until c; body; end'. Any break/next/redo inside makes Emit
        /// bail, so the loop has exactly one exit and its value is always nil.
        /// </summary>
        private MSA.Expression/*!*/ EmitWhile(WhileLoopExpression/*!*/ node, out JT type) {
            if (node.IsPostTest) { throw Bail("post-test loop"); }
            var exit = Ast.Label("#while-exit");
            var cont = Ast.Label("#while-continue");
            var savedBreak = _breakLabel;
            var savedContinue = _continueLabel;
            _breakLabel = exit;
            _continueLabel = cont;

            // Deopts and effects (see NoteDeopt). Each iteration of the outlined loop is a
            // restart region of its own: the snapshot is taken at its top. Any other loop runs
            // its body again after the body's own effects, so a deopt anywhere in it comes
            // after an effect anywhere in it - the loop may have one kind or the other, not both.
            bool outlined = (node == _loop);
            bool seenBefore = _effectSeen;
            // The test and the body run again after the body's own assignments.
            _boxCache.Clear();
            if (outlined) { _effectSeen = false; }
            int deopts0 = _deoptPoints, effects0 = _effectPoints;

            var test = EmitCondition(node.Condition);
            if (!node.IsWhileLoop) { test = Ast.Not(test); }

            // The interrupt check (Thread#raise, Thread#kill, a trap handler), after the snapshot
            // and the test, before the body. In an outlined loop it hands the loop back through
            // the deopt path - for an inner loop, to the top of the *outer* iteration.
            if (_loop != null && !outlined) { NoteDeopt(); }
            MSA.Expression safePoint = (_loop != null)
                ? Ast.Call(JitRuntime.M("OsrSafePoint"))
                : Ast.Call(RubyUtils.SafePointMethod);

            var savedSafe = _safeIncrements;
            _safeIncrements = FindSafeIncrements(node);
            JT ignored;
            var body = EmitRegion(node.Statements, true, out ignored);
            _safeIncrements = savedSafe;
            _breakLabel = savedBreak;
            _continueLabel = savedContinue;
            type = JT.Obj;

            bool effectsInside = _effectPoints > effects0;
            if (!outlined && effectsInside && _deoptPoints > deopts0) {
                throw Bail("a loop with both effects and operations that can deopt");
            }
            _effectSeen = seenBefore || effectsInside;

            // The outlined loop keeps a copy of its locals as they were at the top of the
            // iteration. A deopt part way through one restores them, so the loop is handed back
            // at an iteration boundary and the generic copy re-runs the iteration from there.
            MSA.Expression snapshot = outlined ? EmitSnapshot() : null;

            var iteration = (snapshot != null)
                ? Ast.Block(snapshot, Ast.IfThen(Ast.Not(test), Ast.Break(exit)), safePoint, body)
                : Ast.Block(Ast.IfThen(Ast.Not(test), Ast.Break(exit)), safePoint, body);

            return Ast.Block(typeof(object),
                Ast.Loop(iteration, exit, cont),
                Ast.Constant(null, typeof(object))
            );
        }

        // ---- counters that cannot overflow -------------------------------------------------

        /// <summary>
        /// The `i += 1' (and `i -= 1') statements of a loop body that cannot overflow, because
        /// the test the body is guarded by bounds i on that side by an Int32:
        ///
        ///   while i &lt; n ... i += 1      i &lt; n &lt;= Int32.MaxValue, so i + 1 fits
        ///   while i &gt; n ... i -= 1      i &gt; n &gt;= Int32.MinValue, so i - 1 fits
        ///
        /// (also `i &lt;= c' / `i &gt;= c' for a literal c short of the limit, and either operand
        /// order; the test may be one conjunct of an `&amp;&amp;' chain). The increment has to be a
        /// top-level statement of the body with no assignment to i before it - so i still holds
        /// the value the test saw. Then it is a plain int add: no check, and no deopt point,
        /// which is what lets a body with effects (ivar writes) be specialized at all.
        ///
        /// Called once the test has been emitted, so the types of its locals are known.
        /// </summary>
        private HashSet<RExpr> FindSafeIncrements(WhileLoopExpression/*!*/ node) {
            if (!node.IsWhileLoop || node.Statements == null) { return null; }

            var up = new List<string>();      // locals bounded above: `+= 1' is safe
            var down = new List<string>();    // locals bounded below: `-= 1' is safe
            CollectBounds(node.Condition, up, down);
            if (up.Count == 0 && down.Count == 0) { return null; }

            // A later conjunct of the test may itself assign the local it bounded.
            var inTest = new HashSet<string>();
            var testFinder = new AssignedLocalsFinder(this, inTest);
            testFinder.Walk(node.Condition);
            if (testFinder.Opaque) { return null; }
            up.RemoveAll(inTest.Contains);
            down.RemoveAll(inTest.Contains);

            HashSet<RExpr> result = null;
            var assigned = new HashSet<string>();
            foreach (var statement in node.Statements) {
                var inc = statement as SimpleAssignmentExpression;
                var target = (inc != null) ? inc.Left as LocalVariable : null;
                var one = (inc != null) ? inc.Right as Literal : null;
                if (target != null && one != null && one.Value is int && (int)one.Value == 1 && !assigned.Contains(Key(target))) {
                    string key = Key(target);
                    if ((inc.Operation == "+" && up.Contains(key)) || (inc.Operation == "-" && down.Contains(key))) {
                        if (result == null) { result = new HashSet<RExpr>(); }
                        result.Add(inc);
                    }
                }
                // Anything the statement may assign is no longer what the test saw.
                var finder = new AssignedLocalsFinder(this, assigned);
                finder.Walk(statement);
                if (finder.Opaque) { break; }
            }
            return result;
        }

        private void CollectBounds(RExpr/*!*/ condition, List<string>/*!*/ up, List<string>/*!*/ down) {
            var and = condition as AndExpression;
            if (and != null) {
                // `a && b' runs the body only if both held.
                CollectBounds(and.Left, up, down);
                CollectBounds(and.Right, up, down);
                return;
            }
            var cmp = condition as MethodCall;
            if (cmp == null || cmp.Target == null || cmp.Block != null || cmp.Arguments == null || cmp.Arguments.Expressions.Length != 1) {
                return;
            }
            // Only a comparison emitted on two Int32s says anything about Int32 limits.
            if (_intCompares == null || !_intCompares.Contains(cmp)) { return; }
            var l = cmp.Target;
            var r = cmp.Arguments.Expressions[0];
            switch (cmp.MethodName) {
                case "<":  AddBound(l, r, false, up); AddBound(r, l, false, down); break;   // l < r: l bounded above, r below
                case ">":  AddBound(l, r, false, down); AddBound(r, l, false, up); break;
                case "<=": AddBound(l, r, true, up); AddBound(r, l, true, down); break;
                case ">=": AddBound(l, r, true, down); AddBound(r, l, true, up); break;
            }
        }

        /// <summary>
        /// `v OP bound', compared as two Int32s, bounds v by an Int32 on one side - whatever the
        /// bound is (`i &lt; a.size' will do). When inclusive the bound itself must not be the
        /// limit, so only a literal short of it will do.
        /// </summary>
        private void AddBound(RExpr/*!*/ v, RExpr/*!*/ bound, bool inclusive, List<string>/*!*/ into) {
            var local = v as LocalVariable;
            if (local == null) { return; }
            MSA.ParameterExpression p;
            JT vt;
            if (!TryLookup(Key(local), out p, out vt) || vt != JT.Int) { return; }

            if (inclusive) {
                var literal = bound as Literal;
                if (literal == null || !(literal.Value is int)) { return; }
                int c = (int)literal.Value;
                if (c == Int32.MaxValue || c == Int32.MinValue) { return; }
            }
            into.Add(Key(local));
        }

        /// <summary>The locals a statement may assign; Opaque when it has a form this does not follow.</summary>
        private sealed class AssignedLocalsFinder : Walker {
            private readonly JitCompiler/*!*/ _compiler;
            private readonly HashSet<string>/*!*/ _assigned;
            internal bool Opaque;

            internal AssignedLocalsFinder(JitCompiler/*!*/ compiler, HashSet<string>/*!*/ assigned) {
                _compiler = compiler;
                _assigned = assigned;
            }

            public override bool Enter(SimpleAssignmentExpression/*!*/ node) {
                var local = node.Left as LocalVariable;
                if (local != null) { _assigned.Add(_compiler.Key(local)); }
                return true;
            }

            // Forms that assign locals in ways not worth following here - and that the emitter
            // does not compile anyway. Stop looking.
            public override bool Enter(ParallelAssignmentExpression/*!*/ node) { Opaque = true; return false; }
            public override bool Enter(ForLoopExpression/*!*/ node) { Opaque = true; return false; }
            public override bool Enter(BlockDefinition/*!*/ node) { Opaque = true; return false; }
            public override bool Enter(MethodDefinition/*!*/ node) { Opaque = true; return false; }
        }

        /// <summary>
        /// `snap_x = x' for every slot the loop writes. Emitted lazily, after the body, because
        /// the body is what binds them; the DLR block it produces runs before the test. A slot
        /// the loop only reads still holds its entry value in the tuple, so it needs neither.
        /// </summary>
        private MSA.Expression/*!*/ EmitSnapshot() {
            var copies = new List<MSA.Expression>(_slots.Count);
            foreach (var slot in _slots) {
                if (!slot.Written) { continue; }
                copies.Add(Ast.Assign(slot.Snapshot, slot.Variable));
                if (slot.Assigned != null) {
                    copies.Add(Ast.Assign(slot.AssignedSnapshot, slot.Assigned));
                }
            }
            return (copies.Count == 0) ? AstUtils.Empty() : Ast.Block(copies);
        }

        /// <summary>
        /// `return v' / `return'. The value leaves through a DLR return label typed by the
        /// return type this round is compiling under, which is the same type the value the body
        /// falls off with is given - so an early `return n' and a trailing `return f(n)' unify
        /// exactly the way the two branches of an `if' do. A round whose guess turns out to be
        /// too narrow for a value some `return' produces is abandoned and re-run wider.
        ///
        /// The value is JT.Never: control does not continue here, so whatever the context wanted
        /// this expression to be, it may be.
        /// </summary>
        private MSA.Expression/*!*/ EmitReturn(ReturnStatement/*!*/ node, out JT type) {
            // In loop mode the body being emitted is one loop outlined out of its method, entered
            // and left by the OSR site. A `return' there returns from the *method*, which the
            // outlined copy has no way to do.
            if (_loop != null) { throw Bail("return inside an outlined loop"); }

            var args = node.Arguments;
            JT vt;
            MSA.Expression value;
            if (args == null || args.Expressions.Length == 0) {
                vt = JT.Obj;
                value = Ast.Constant(null, typeof(object));
            } else if (args.Expressions.Length == 1 && !(args.Expressions[0] is SplattedArgument)) {
                value = Emit(args.Expressions[0], out vt);
            } else {
                throw Bail("return of several values");
            }

            if (vt == JT.Never) {
                // `return (return v)' - only the inner jump ever happens.
                type = JT.Never;
                return value;
            }

            _returnUnion = (_returnUnion == JT.None) ? vt : Merge(_returnUnion, vt);
            if (Merge(vt, _selfReturn) != _selfReturn) {
                // The first round's Int is an assumption, not an observation, so it does not
                // take part in the merge: a Float `return x' makes the next round Float, not Obj.
                _retype = _firstRound ? vt : Merge(_selfReturn, vt);
                throw Bail("return value wider than this round's return type");
            }

            if (_returnLabel == null) { _returnLabel = Ast.Label(ClrType(_selfReturn), "#return"); }
            type = JT.Never;
            return Ast.Return(_returnLabel, Coerce(value, vt, _selfReturn), typeof(object));
        }

        private MSA.Expression/*!*/ EmitIfLike(RExpr/*!*/ c, RExpr/*!*/ t, RExpr/*!*/ f, out JT type) {
            var test = EmitCondition(c);
            bool seenAtTest = _effectSeen;
            JT tt, ft;
            var te = EmitRegion(t, out tt);
            bool seenAfterTrue = _effectSeen;
            _effectSeen = seenAtTest;
            var fe = EmitRegion(f, out ft);
            _effectSeen |= seenAfterTrue;
            return Join(test, te, tt, fe, ft, out type);
        }

        private MSA.Expression/*!*/ Join(MSA.Expression/*!*/ test, MSA.Expression/*!*/ a, JT at, MSA.Expression/*!*/ b, JT bt, out JT type) {
            type = Merge(at, bt);
            return Ast.Condition(test, Coerce(a, at, type), Coerce(b, bt, type), ClrType(type));
        }

        /// <summary>
        /// The type of a value that comes from one of two control-flow paths - the arms of an
        /// `if', the fall-off value and the explicit returns. Int and Lng are two
        /// representations of one Ruby class, so they merge to Lng. An Integer and a Float do
        /// NOT merge to Float: converting the Integer would change its class (`c ? 1.5 : 2' is
        /// 2, not 2.0), so a mixed pair is boxed.
        /// </summary>
        private static JT Merge(JT a, JT b) {
            if (a == b) { return a; }
            // A path that jumped away contributes no value, so the other one decides.
            if (a == JT.Never) { return b; }
            if (b == JT.Never) { return a; }
            if (IsInteger(a) && IsInteger(b)) { return JT.Lng; }
            return JT.Obj;
        }

        /// <summary>
        /// The operand type of a binary numeric operation: Ruby promotes an Integer operand of
        /// Float arithmetic to Float, so here - and only here - Int op Dbl is Dbl.
        /// </summary>
        private static JT Unify(JT a, JT b) {
            if (a == b) { return a; }
            if (IsNumeric(a) && IsNumeric(b)) {
                // int < long < double: the wider of the two wins.
                return (a == JT.Dbl || b == JT.Dbl) ? JT.Dbl : JT.Lng;
            }
            return JT.Obj;
        }

        private MSA.Expression/*!*/ Coerce(MSA.Expression/*!*/ e, JT from, JT to) {
            if (from == to) { return e; }
            if (from == JT.Never) {
                // e always jumps away, so what follows it is unreachable and only there to give
                // the expression the static type its context wants.
                return Ast.Block(ClrType(to), e, Ast.Default(ClrType(to)));
            }
            if (to == JT.Dbl && (from == JT.Int || from == JT.Lng)) { return Ast.Convert(e, typeof(double)); }
            if (to == JT.Lng && from == JT.Int) { return Ast.Convert(e, typeof(long)); }
            if (to == JT.Int && from == JT.Lng) {
                // Only where the value has to be an int again: an int local, an int parameter of
                // the direct self-call. Out of range means the Ruby value really did outgrow an
                // Int32, and the generic body takes it from there.
                NoteDeopt();
                return FuseIntOp(e) ?? Ast.Call(JitRuntime.M("DemoteToInt"), e);
            }
            if (to == JT.Obj) {
                // A long leaves through the representation funnel: a value that fits in an Int32
                // IS an Int32, which is what #hash, #eql? and Hash keys are defined on.
                if (from == JT.Lng) { return Ast.Call(JitRuntime.M("NarrowLong"), e); }
                // Fixnum is a boxed int, Float a boxed double, true/false boxed bools.
                return Ast.Convert(e, typeof(object));
            }
            throw JitBailout.Instance;
        }

        /// <summary>
        /// Ruby truthiness. A comparison already produces a CLR bool; an int/float value is
        /// always truthy.
        /// </summary>
        private MSA.Expression/*!*/ EmitCondition(RExpr/*!*/ node) {
            JT t;
            return EmitCondition(node, out t);
        }

        private MSA.Expression/*!*/ EmitCondition(RExpr/*!*/ node, out JT t) {
            // `a && b' / `a || b' tested for truth: only the truth of the operands matters here,
            // not which value the expression would have had.
            var and = node as AndExpression;
            var or = node as OrExpression;
            if (and != null || or != null) {
                var l = EmitCondition((and != null) ? and.Left : or.Left);
                PushScope();
                var r = EmitCondition((and != null) ? and.Right : or.Right);
                if (PopScope().Count > 0) { throw Bail("a local first assigned on one side of && or ||"); }
                t = JT.Bool;
                return (and != null) ? Ast.AndAlso(l, r) : Ast.OrElse(l, r);
            }

            var e = Emit(node, out t);
            return Truthiness(e, t);
        }

        private MSA.Expression/*!*/ Truthiness(MSA.Expression/*!*/ e, JT t) {
            switch (t) {
                case JT.Bool: return e;
                case JT.Int:
                case JT.Lng:
                case JT.Dbl: return Ast.Block(e, Ast.Constant(true));
                case JT.Obj: return Ast.Call(JitRuntime.M("IsTruthy"), e);
                case JT.Never: return Ast.Block(e, Ast.Constant(false));
                default: throw Bail("condition of type " + t);
            }
        }

        // ---- calls -------------------------------------------------------------------------

        private MSA.Expression/*!*/ EmitCall(MethodCall/*!*/ node, out JT type) {
            if (node.Block != null) { throw Bail("call with a block: " + node.MethodName); }
            var args = node.Arguments;
            int argc = (args == null) ? 0 : args.Expressions.Length;

            // Self-recursion: `fib(n - 1)' inside `def fib'. Sound because the entry stub pins
            // the receiver class and the global method version, so no override can slip in.
            if (_ast != null && node.Target == null && !node.IsVariableCall && node.MethodName == _ast.Name && argc == _paramNames.Length) {
                var callArgs = new MSA.Expression[argc + 1];
                callArgs[0] = _self;
                for (int i = 0; i < argc; i++) {
                    JT at;
                    var a = Emit(args.Expressions[i], out at);
                    callArgs[i + 1] = Coerce(a, at, _paramTypes[i]);
                }
                type = _selfReturn;
                _selfCall = true;
                return Ast.Invoke(
                    Ast.Convert(Ast.Field(Ast.Constant(_selfCell), "Value"), _selfDelegateType),
                    callArgs
                );
            }

            // `x' / `self.x' reading an attribute of self.
            MSA.Expression attr;
            if (TryEmitAttributeRead(node, out attr, out type)) {
                return attr;
            }

            // a[i], a.size / a.length on an Array.
            if (node.Target != null && node.Block == null) {
                if (node.MethodName == "[]" && argc == 1 && !(args.Expressions[0] is SplattedArgument)) {
                    return EmitArrayRead(node, out type);
                }
                if ((node.MethodName == "size" || node.MethodName == "length") && argc == 0 && !(node.Target is SelfReference)) {
                    JT at;
                    var a = Emit(node.Target, out at);
                    if (at != JT.Obj) { throw Bail(node.MethodName + " on " + at); }
                    RequireArraySample(node.Target);
                    RequireArrayBuiltin(node.MethodName);
                    NoteDeopt();
                    type = JT.Int;
                    return Ast.Call(JitRuntime.M("ArraySize"), a);
                }
            }

            // Unary operators on Integer/Float: `-x', `+x', `~x'.
            if (node.Target != null && argc == 0 && (node.MethodName == "-@" || node.MethodName == "+@" || node.MethodName == "~")) {
                JT ot;
                var operand = Emit(node.Target, out ot);
                if (IsNumeric(ot)) {
                    return EmitUnary(node.MethodName, operand, ot, out type);
                }
                throw Bail("unary " + node.MethodName + " on " + ot);
            }

            // Binary operators on Integer/Float.
            if (node.Target != null && argc == 1 && !(args.Expressions[0] is SplattedArgument)) {
                JT lt, rt;
                var l = Emit(node.Target, out lt);
                var r = Emit(args.Expressions[0], out rt);
                if (IsNumeric(lt) && IsNumeric(rt)) {
                    var result = EmitBinary(node.MethodName, l, lt, r, rt, out type);
                    if (lt == JT.Int && rt == JT.Int && IsComparison(node.MethodName)) {
                        // Both sides are Int32s: FindSafeIncrements can rely on the bound.
                        if (_intCompares == null) { _intCompares = new HashSet<MethodCall>(); }
                        _intCompares.Add(node);
                    }
                    return result;
                }
                throw Bail("call: " + node.MethodName + " on " + lt + ", " + rt);
            }

            throw Bail("call: " + node.MethodName + "/" + argc);
        }

        // ---- arrays ----------------------------------------------------------------------
        // a[i], a[i] = v, a[i] op= v and a.size where a holds a plain Array (JitRuntime.ArrayGet
        // and friends deopt on anything else). What an element read produces is typed by the
        // elements of the array the same expression held when the code was compiled - a loop
        // that has been running for a while, or the call that turned a method hot, has one to
        // look at - and guarded like any other boxed value that is expected to be a number.

        private RubyClass _arrayClass;

        /// <summary>
        /// Array#name is the library's, and no Array has a singleton method of that name - the same
        /// question the DLR asks before it binds a call on a CLR object without a singleton check
        /// (MetaObjectBuilder.AddTargetTypeTest). A change to either bumps the method version.
        /// </summary>
        private void RequireArrayBuiltin(string/*!*/ name) {
            if (_arrayClass == null) { _arrayClass = _context.GetClassOf(new RubyArray()); }
            var cls = _arrayClass;
            bool plain;
            using (_context.ClassHierarchyLocker()) {
                plain = !cls.HasAdoptedInstances && (cls.ClrSingletonMethods == null || !cls.ClrSingletonMethods.ContainsKey(name));
            }
            if (!plain || !IsBuiltinMethod(cls, name)) { throw Bail("Array#" + name + " is not the built-in one"); }
        }

        /// <summary>
        /// A value the expression produced when the code was compiled - a profile, never an
        /// assumption. Known for locals (a loop's slots, a method's parameters and the locals
        /// assigned from them), self's instance variables, and element reads of those.
        /// </summary>
        private bool TrySampleOf(RExpr/*!*/ node, out object sample) {
            sample = null;
            var local = node as LocalVariable;
            if (local != null) {
                MSA.ParameterExpression p;
                JT t;
                if (!TryLookup(Key(local), out p, out t)) { return false; }
                JitLoopSlot slot;
                if (_loop != null && _slotByVariable.TryGetValue(p, out slot)) { sample = slot.Sample; return true; }
                return _localSamples.TryGetValue(p, out sample);
            }
            var ivar = node as InstanceVariable;
            if (ivar != null) {
                return _hasSampleSelf && _context.TryGetInstanceVariable(_sampleSelf, ivar.Name, out sample);
            }
            var call = node as MethodCall;
            if (call != null && call.MethodName == "[]" && call.Target != null && call.Arguments != null && call.Arguments.Expressions.Length == 1) {
                object arraySample, indexSample;
                var array = TrySampleOf(call.Target, out arraySample) ? arraySample as RubyArray : null;
                if (array == null || array.GetType() != typeof(RubyArray) || array.Count == 0) { return false; }
                var index = call.Arguments.Expressions[0];
                var literal = index as Literal;
                int i = (literal != null && literal.Value is int) ? (int)literal.Value
                    : (TrySampleOf(index, out indexSample) && indexSample is int) ? (int)indexSample : 0;
                if (i < 0) { i += array.Count; }
                if (i < 0 || i >= array.Count) { i = 0; }
                sample = array[i];
                return true;
            }
            return false;
        }

        /// <summary>What reading an element of the array <paramref name="array"/> held is likely to produce.</summary>
        private JT GuessElementType(RExpr/*!*/ array) {
            object sample;
            var a = TrySampleOf(array, out sample) ? sample as RubyArray : null;
            if (a == null || a.GetType() != typeof(RubyArray) || a.Count == 0) { return JT.Obj; }
            int n = Math.Min(a.Count, 16);
            bool allInt = true, allIntegral = true, allDouble = true;
            for (int k = 0; k < n; k++) {
                object e = a[k];
                allInt &= e is int;
                allIntegral &= (e is int || e is long);
                allDouble &= e is double;
            }
            return allInt ? JT.Int : allIntegral ? JT.Lng : allDouble ? JT.Dbl : JT.Obj;
        }

        /// <summary>
        /// When the receiver's sample says it is not a plain Array - a Hash, a String - the typed
        /// read would only deopt, every time: better not to compile it. No sample, no opinion.
        /// </summary>
        private void RequireArraySample(RExpr/*!*/ receiver) {
            object sample;
            if (TrySampleOf(receiver, out sample) && (sample == null || sample.GetType() != typeof(RubyArray))) {
                throw Bail("a[i] on " + (sample == null ? "nil" : sample.GetType().Name));
            }
        }

        private MSA.Expression/*!*/ EmitArrayRead(MethodCall/*!*/ node, out JT type) {
            JT at, it;
            var a = Emit(node.Target, out at);
            if (at != JT.Obj) { throw Bail("[] on " + at); }
            RequireArraySample(node.Target);
            var i = Emit(node.Arguments.Expressions[0], out it);
            if (it == JT.Lng) { i = Coerce(i, JT.Lng, JT.Int); it = JT.Int; }    // `a[-i]': -i is a long
            if (it != JT.Int) { throw Bail("an index of type " + it); }
            RequireArrayBuiltin("[]");
            NoteDeopt();
            var read = Ast.Call(JitRuntime.M("ArrayGet"), a, i);
            JT element = GuessElementType(node.Target);
            if (IsNumeric(element)) {
                type = element;
                return EmitUnboxGuarded(read, element);
            }
            type = JT.Obj;
            return read;
        }

        /// <summary>`a[i] = v' / `a[i] op= v': a and i evaluated once, then v, then the store.</summary>
        private MSA.Expression/*!*/ EmitArrayWrite(ArrayItemAccess/*!*/ node, string op, RExpr/*!*/ right, out JT type) {
            if (node.Block != null || node.Arguments.Expressions.Length != 1 || node.Arguments.Expressions[0] is SplattedArgument) {
                throw Bail("a[...] = v with other than one index");
            }
            JT at, it;
            var a = Emit(node.Array, out at);
            if (at != JT.Obj) { throw Bail("[]= on " + at); }
            RequireArraySample(node.Array);
            var i = Emit(node.Arguments.Expressions[0], out it);
            if (it == JT.Lng) { i = Coerce(i, JT.Lng, JT.Int); it = JT.Int; }
            if (it != JT.Int) { throw Bail("an index of type " + it); }
            RequireArrayBuiltin("[]=");

            var ta = Ast.Variable(typeof(object), "#array");
            var ti = Ast.Variable(typeof(int), "#index");
            JT vt;
            MSA.Expression v;
            if (op != null) {
                RequireArrayBuiltin("[]");
                JT xt = GuessElementType(node.Array);
                if (!IsNumeric(xt)) { throw Bail("a[i] op= v on elements that are not numbers"); }
                NoteDeopt();
                var x = EmitUnboxGuarded(Ast.Call(JitRuntime.M("ArrayGet"), ta, ti), xt);
                var rv = Emit(right, out vt);
                if (!IsNumeric(vt)) { throw Bail("a[i] op= v on " + xt + ", " + vt); }
                v = EmitReadFirstBinary(op, x, xt, rv, vt, "#element", out vt);
            } else {
                v = Emit(right, out vt);
                if (vt == JT.Never) { type = JT.Never; return v; }
            }

            // The store checks, then writes: a deopt point, then an effect.
            NoteDeopt();
            NoteEffect();
            type = vt;
            if (v is MSA.ParameterExpression) {
                // `a[j] = i': the local, boxed once for however many stores follow.
                return Ast.Block(v.Type, new[] { ta, ti },
                    Ast.Assign(ta, a),
                    Ast.Assign(ti, i),
                    Ast.Call(JitRuntime.M("ArraySet"), ta, ti, BoxValue(v, vt)),
                    v
                );
            }
            var tv = Ast.Variable(ClrType(vt), "#value");
            return Ast.Block(tv.Type, new[] { ta, ti, tv },
                Ast.Assign(ta, a),
                Ast.Assign(ti, i),
                Ast.Assign(tv, v),
                Ast.Call(JitRuntime.M("ArraySet"), ta, ti, Coerce(tv, vt, JT.Obj)),
                tv
            );
        }

        private MSA.Expression/*!*/ EmitUnary(string/*!*/ op, MSA.Expression/*!*/ operand, JT t, out JT type) {
            RequireBuiltin(t, op);
            switch (op) {
                case "+@":
                    type = t;
                    return operand;
                case "-@":
                    if (t == JT.Dbl) {
                        // The library has no Float#-@: Numeric#-@ answers `0 - x' through coerce,
                        // which is 0.0 - x - and so 0.0, not -0.0, for x = 0.0. Do what it does;
                        // should Float get a -@ of its own, negate.
                        type = JT.Dbl;
                        var resolved = ClassOfType(JT.Dbl, false).ResolveMethod("-@", VisibilityContext.AllVisible);
                        bool viaNumeric = resolved.Found && resolved.Info.DeclaringModule != ClassOfType(JT.Dbl, false);
                        if (!viaNumeric) { return Ast.Negate(operand); }
                        // ... and Numeric#-@ calls Float#coerce and Float#-, which must be the
                        // library's too.
                        RequireBuiltin(JT.Dbl, "coerce");
                        RequireBuiltin(JT.Dbl, "-");
                        return Ast.Subtract(Ast.Constant(0.0), operand);
                    }
                    if (t == JT.Int) {
                        // -Int32.MinValue is an Int64: negate in long, which cannot overflow.
                        type = JT.Lng;
                        return Ast.Negate(Ast.Convert(operand, typeof(long)));
                    }
                    NoteDeopt();
                    type = JT.Lng;
                    return Ast.Call(JitRuntime.M("NegateLong"), operand);
                case "~":
                    if (t == JT.Dbl) { throw Bail("~ on a Float"); }
                    type = t;
                    return Ast.Not(operand);    // bitwise complement of an integer
                default:
                    throw Bail("unary " + op);
            }
        }

        private static bool IsNumeric(JT t) {
            return t == JT.Int || t == JT.Lng || t == JT.Dbl;
        }

        /// <summary>The two representations of a Ruby Integer the specialized code carries.</summary>
        private static bool IsInteger(JT t) {
            return t == JT.Int || t == JT.Lng;
        }

        /// <summary>
        /// `x = a op b' where a, b and x are all ints. Computing in long and narrowing back is
        /// correct but is a widening, an operation and a range check where one int operation with
        /// one check will do - and that shape is most of every int loop, so it is worth spotting:
        /// an int-typed operand pair under a narrowing back to int fuses into the int helper it
        /// came from. The two deopt on exactly the same values.
        /// </summary>
        private static MSA.Expression FuseIntOp(MSA.Expression/*!*/ e) {
            var bin = e as MSA.BinaryExpression;
            if (bin != null) {
                switch (bin.NodeType) {
                    case MSA.ExpressionType.Add:
                    case MSA.ExpressionType.Subtract:
                    case MSA.ExpressionType.Multiply:
                        break;
                    default: return null;
                }
                var l = Narrowed(bin.Left);
                var r = Narrowed(bin.Right);
                return (l != null && r != null) ? EmitCheckedInt(bin.NodeType, l, r) : null;
            }
            var call = e as MSA.MethodCallExpression;
            if (call != null && call.Object == null && call.Arguments.Count == 2) {
                string name = (call.Method.Name == "DivLong") ? "DivInt"
                    : (call.Method.Name == "ModLong") ? "ModInt" : null;
                if (name == null) { return null; }
                var l = Narrowed(call.Arguments[0]);
                var r = Narrowed(call.Arguments[1]);
                return (l != null && r != null) ? Ast.Call(JitRuntime.M(name), l, r) : null;
            }
            return null;
        }

        // ---- overflow-checked arithmetic, inline ------------------------------------------
        // What JitRuntime.AddInt/SubInt/MulInt and AddLong/SubLong compute, as expression trees
        // rather than calls: the .NET JIT's inliner declines a helper with a throw in it often
        // enough (a large dynamic method, non-constant operands) that every `+' in a hot loop
        // was a call. Here the hot path is the operation, a compare and a branch; only the cold
        // path calls out, to make the deopt signal.

        private static MSA.Expression/*!*/ ThrowDeopt() {
            return Ast.Throw(Ast.Call(JitRuntime.M("DeoptSignal")));
        }

        /// <summary>int op int -> int, deopting when the exact result does not fit in an Int32.</summary>
        private static MSA.Expression/*!*/ EmitCheckedInt(MSA.ExpressionType op, MSA.Expression/*!*/ l, MSA.Expression/*!*/ r) {
            Debug.Assert(l.Type == typeof(int) && r.Type == typeof(int));
            // Two Int32s added, subtracted or multiplied in 64 bits never overflow; the result
            // fits back iff narrowing it and widening it again gives the same value.
            var wide = Ast.Variable(typeof(long), "#wide");
            return Ast.Block(typeof(int), new[] { wide },
                Ast.Assign(wide, Ast.MakeBinary(op, Ast.Convert(l, typeof(long)), Ast.Convert(r, typeof(long)))),
                Ast.IfThen(Ast.NotEqual(Ast.Convert(Ast.Convert(wide, typeof(int)), typeof(long)), wide), ThrowDeopt()),
                Ast.Convert(wide, typeof(int))
            );
        }

        /// <summary>long + long or long - long, deopting on signed overflow out of Int64.</summary>
        private static MSA.Expression/*!*/ EmitCheckedLong(MSA.ExpressionType op, MSA.Expression/*!*/ l, MSA.Expression/*!*/ r) {
            Debug.Assert(l.Type == typeof(long) && r.Type == typeof(long));
            Debug.Assert(op == MSA.ExpressionType.Add || op == MSA.ExpressionType.Subtract);
            var a = Ast.Variable(typeof(long), "#a");
            var b = Ast.Variable(typeof(long), "#b");
            var t = Ast.Variable(typeof(long), "#t");
            // add: overflow iff both operands differ in sign from the result;
            // sub: overflow iff the operands differ in sign and the result differs from a.
            MSA.Expression overflow = (op == MSA.ExpressionType.Add)
                ? Ast.And(Ast.ExclusiveOr(a, t), Ast.ExclusiveOr(b, t))
                : Ast.And(Ast.ExclusiveOr(a, b), Ast.ExclusiveOr(a, t));
            return Ast.Block(typeof(long), new[] { a, b, t },
                Ast.Assign(a, l),
                Ast.Assign(b, r),
                Ast.Assign(t, Ast.MakeBinary(op, a, b)),
                Ast.IfThen(Ast.LessThan(overflow, Ast.Constant(0L)), ThrowDeopt()),
                t
            );
        }

        /// <summary>The int this long operand was widened from, if it was one.</summary>
        private static MSA.Expression Narrowed(MSA.Expression/*!*/ e) {
            var unary = e as MSA.UnaryExpression;
            if (unary != null && unary.NodeType == MSA.ExpressionType.Convert
                && unary.Type == typeof(long) && unary.Operand.Type == typeof(int)) {
                return unary.Operand;
            }
            var constant = e as MSA.ConstantExpression;
            if (constant != null && constant.Type == typeof(long)) {
                long v = (long)constant.Value;
                if (v >= Int32.MinValue && v <= Int32.MaxValue) { return Ast.Constant((int)v, typeof(int)); }
            }
            return null;
        }

        // ---- the operators the body inlines must be the built-in ones ----------------------
        // Inlining `a + b' as a CLR add is only right while Integer#+ is the library method.
        // GlobalMethodVersion covers a redefinition AFTER specialization - the entry guard then
        // fails - but not one that happened before: a method that first turns hot after
        // `class Integer; def +(o) ... end; end' would otherwise inline the operator the program
        // replaced. So every operator is resolved, at compile time, on the class of its receiver,
        // and must be a library method registered under that very name (which also rejects
        // `alias_method :-, :+', a library method under someone else's name).

        private RubyClass/*!*/ ClassOfType(JT t, bool value) {
            object sample = (t == JT.Dbl) ? (object)0.0 : (t == JT.Bool) ? (object)value : (object)0;
            return JitRuntime.ClassOf(_context, sample);
        }

        private static bool IsBuiltinMethod(RubyClass/*!*/ cls, string/*!*/ name) {
            var resolved = cls.ResolveMethod(name, VisibilityContext.AllVisible);
            var info = resolved.Found ? resolved.Info as RubyLibraryMethodInfo : null;
            if (info == null) { return false; }
            foreach (var member in info.GetMembers()) {
                bool named = false;
                foreach (RubyMethodAttribute a in member.GetCustomAttributes(typeof(RubyMethodAttribute), false)) {
                    if (a.Name == name) { named = true; break; }
                }
                if (!named) { return false; }
            }
            return true;
        }

        /// <summary>`op' called on a receiver of type t is the built-in method; bail out if not.</summary>
        private void RequireBuiltin(JT t, string/*!*/ op) {
            // A boxed value's class is not known here, so neither is the method it would call.
            if (t != JT.Int && t != JT.Lng && t != JT.Dbl && t != JT.Bool) { throw Bail("operator " + op + " on " + t); }
            bool ok = (t == JT.Bool)
                ? IsBuiltinMethod(ClassOfType(t, true), op) && IsBuiltinMethod(ClassOfType(t, false), op)
                : IsBuiltinMethod(ClassOfType(t, false), op);
            // BasicObject#!= answers by calling ==.
            if (ok && op == "!=") { RequireBuiltin(t, "=="); }
            if (!ok) { throw Bail("operator " + op + " on " + t + " is not the built-in one"); }
        }

        private MSA.Expression/*!*/ EmitBinary(string/*!*/ op, MSA.Expression/*!*/ l, JT lt, MSA.Expression/*!*/ r, JT rt, out JT type) {
            JT operand = Unify(lt, rt);
            if (operand == JT.Obj) { throw Bail("operator " + op + " on " + lt + ", " + rt); }
            // Ruby dispatches on the receiver: `1 + 2.0' is Integer#+.
            RequireBuiltin(lt, op);

            if (operand == JT.Dbl) {
                if ((lt == JT.Lng || rt == JT.Lng) && IsComparison(op)) {
                    // An Int64 does not always convert to a double exactly; compare exactly.
                    return EmitCompareLongDouble(op, l, lt, r, rt, out type);
                }
                l = Coerce(l, lt, JT.Dbl);
                r = Coerce(r, rt, JT.Dbl);
                switch (op) {
                    case "+": type = JT.Dbl; return Ast.Add(l, r);
                    case "-": type = JT.Dbl; return Ast.Subtract(l, r);
                    case "*": type = JT.Dbl; return Ast.Multiply(l, r);
                    case "/": type = JT.Dbl; return Ast.Call(JitRuntime.M("DivDouble"), l, r);
                    case "%":
                        // x % 0.0 raises ZeroDivisionError: the helper deopts on it.
                        NoteDeopt();
                        type = JT.Dbl;
                        return Ast.Call(JitRuntime.M("ModDouble"), l, r);
                    default: return EmitCompare(op, l, r, out type);
                }
            }

            // Integers. `operand' is Int exactly when both sides are, and that is the one case
            // in which the CLR operation cannot overflow a long and so needs no check at all:
            // two Int32s added, subtracted or multiplied in 64 bits always fit. So `int op int'
            // that overflows produces a long rather than deopting, which is what the runtime
            // does too - it is only the step out of Int64 that has nowhere typed left to go.
            bool bothInt = (operand == JT.Int);
            switch (op) {
                case "<": case ">": case "<=": case ">=": case "==": case "!=":
                    // A comparison never overflows, so two ints are compared as ints and a mixed
                    // pair widens to long. Both are exact.
                    return EmitCompare(op, Coerce(l, lt, operand), Coerce(r, rt, operand), out type);

                case "&": case "|": case "^": {
                    // Bitwise operations on integers stay within the range of their operands.
                    type = operand;
                    var bl = Coerce(l, lt, operand);
                    var br = Coerce(r, rt, operand);
                    if (op == "&") { return Ast.And(bl, br); }
                    if (op == "|") { return Ast.Or(bl, br); }
                    return Ast.ExclusiveOr(bl, br);
                }

                case "<<": case ">>":
                    // A negative count shifts the other way; a left shift out of Int64 deopts.
                    NoteDeopt();
                    type = JT.Lng;
                    return Ast.Call(JitRuntime.M(op == "<<" ? "ShiftLeftLong" : "ShiftRightLong"),
                        Coerce(l, lt, JT.Lng), Coerce(r, rt, JT.Lng));
            }

            l = Coerce(l, lt, JT.Lng);
            r = Coerce(r, rt, JT.Lng);
            type = JT.Lng;
            switch (op) {
                case "+": if (bothInt) { return Ast.Add(l, r); } NoteDeopt(); return EmitCheckedLong(MSA.ExpressionType.Add, l, r);
                case "-": if (bothInt) { return Ast.Subtract(l, r); } NoteDeopt(); return EmitCheckedLong(MSA.ExpressionType.Subtract, l, r);
                case "*": if (bothInt) { return Ast.Multiply(l, r); } NoteDeopt(); return Ast.Call(JitRuntime.M("MulLong"), l, r);
                case "/": NoteDeopt(); return Ast.Call(JitRuntime.M("DivLong"), l, r);
                case "%": NoteDeopt(); return Ast.Call(JitRuntime.M("ModLong"), l, r);
                default: throw Bail("integer operator " + op);
            }
        }

        private static bool IsComparison(string/*!*/ op) {
            switch (op) {
                case "<": case ">": case "<=": case ">=": case "==": case "!=": return true;
                default: return false;
            }
        }

        /// <summary>
        /// An Integer carried as a long against a Float, exactly: JitRuntime.CompareLongDouble
        /// answers -1/0/1, or 2 when the Float is NaN - false for every operator but !=.
        /// </summary>
        private MSA.Expression/*!*/ EmitCompareLongDouble(string/*!*/ op, MSA.Expression/*!*/ l, JT lt, MSA.Expression/*!*/ r, JT rt, out JT type) {
            type = JT.Bool;
            if (lt == JT.Dbl && (op == "==" || op == "!=")) {
                // Float#== with an Int64 argument is answered by the library's Float#==(Float),
                // the Integer converted - inexactly past 2**53. That is not what CRuby answers, but
                // it is what the generic code answers, and a specialization must not differ from it.
                throw Bail("Float " + op + " an Int64");
            }
            MSA.Expression c;
            if (lt == JT.Dbl) {
                // `f OP i' is `i OP' f' with the operator mirrored; f is still evaluated first.
                var f = Ast.Variable(typeof(double), "#f");
                c = Ast.Block(typeof(int), new[] { f },
                    Ast.Assign(f, l),
                    Ast.Call(JitRuntime.M("CompareLongDouble"), Coerce(r, rt, JT.Lng), f)
                );
                switch (op) {
                    case "<": op = ">"; break;
                    case ">": op = "<"; break;
                    case "<=": op = ">="; break;
                    case ">=": op = "<="; break;
                }
            } else {
                c = Ast.Call(JitRuntime.M("CompareLongDouble"), Coerce(l, lt, JT.Lng), r);
            }
            switch (op) {
                case "<": return Ast.Equal(c, Ast.Constant(-1));
                case ">": return Ast.Equal(c, Ast.Constant(1));
                case "<=": return Ast.LessThanOrEqual(c, Ast.Constant(0));
                case ">=": return Ast.LessThanOrEqual(Ast.Convert(c, typeof(uint)), Ast.Constant(1u));    // 0 or 1
                case "==": return Ast.Equal(c, Ast.Constant(0));
                case "!=": return Ast.NotEqual(c, Ast.Constant(0));
                default: throw Bail("comparison " + op);
            }
        }

        private MSA.Expression/*!*/ EmitCompare(string/*!*/ op, MSA.Expression/*!*/ l, MSA.Expression/*!*/ r, out JT type) {
            type = JT.Bool;
            switch (op) {
                case "<": return Ast.LessThan(l, r);
                case ">": return Ast.GreaterThan(l, r);
                case "<=": return Ast.LessThanOrEqual(l, r);
                case ">=": return Ast.GreaterThanOrEqual(l, r);
                case "==": return Ast.Equal(l, r);
                case "!=": return Ast.NotEqual(l, r);
                default: throw Bail("float operator " + op);
            }
        }
    }

    /// <summary>
    /// The static pre-screen, asked once per method before it is wrapped: *could* this body ever
    /// compile?
    ///
    /// Why it exists. Without it the only answer comes from TryCompile, which cannot run until
    /// the profiler has seen Threshold calls - and by then the trampoline is the delegate the
    /// runtime cached in RubyMethodBody._delegate and baked into call site rules, so even a
    /// perfect give-up leaves one permanent extra indirect call on a method the JIT never helps.
    /// Most rejections are not about types at all: `def fib(n) ... return n ... end' is declined
    /// only because Emit has no case for ReturnStatement, and no amount of profiling will change
    /// that. Those methods are better off never being wrapped.
    ///
    /// The contract. This walk rejects only what JitCompiler.Emit refuses for reasons that are
    /// visible in the syntax tree: a node kind it does not dispatch on, an operator EmitBinary
    /// does not know, a rescue/else/ensure, a `do' block, a post-test while, a local from an
    /// enclosing scope. Wherever Emit's answer depends on the *types* the profiler will observe -
    /// "is this operand numeric", "is this condition a bool", "did the self-call's return type
    /// settle" - the screen says yes. It is a pre-screen, not a decision: a false yes costs what
    /// the old code always cost, a false no costs a specialization.
    ///
    /// KEEPING IT HONEST. It is directly below Emit because the two have to move together, and
    /// each direction of drift is a statistic rather than silent slowness (IR_JIT_VERBOSE=1):
    ///   - too permissive (the screen passes a body Emit then refuses): the method is wrapped,
    ///     profiled and declined, which is JitRuntime.Rejected, and each one is named on stderr.
    ///     With the screen in place that count should be near zero.
    ///   - too strict (Emit grew a case the screen was not told about): the node kind appears in
    ///     the "screen rejected" histogram printed on the way out, so a newly supported node kind
    ///     sitting at the top of that histogram is the drift, visible without reading any code.
    /// </summary>
    internal sealed class JitScreen {
        private readonly int _scopeDepth;
        private readonly string/*!*/ _methodName;
        private readonly int _arity;
        private readonly RubyModule _declaringModule;
        private int _nodes;

        /// <summary>The node kind that said no, for the histogram.</summary>
        private string _rejectedBy;

        private JitScreen(MethodDeclaration/*!*/ ast, RubyModule declaringModule) {
            _scopeDepth = ast.DefinedScope.Depth;
            _methodName = ast.Name;
            _arity = ast.Parameters.Mandatory.Length;
            _declaringModule = declaringModule;
        }

        /// <summary>
        /// False when no assignment of parameter types could ever make TryCompile succeed for
        /// this body. <paramref name="rejectedBy"/> names the node kind that decided it.
        /// </summary>
        internal static bool CanEverCompile(MethodDeclaration/*!*/ ast, RubyModule declaringModule, out string rejectedBy) {
            var s = new JitScreen(ast, declaringModule);
            bool ok;
            try {
                ok = s.WalkBody(ast.Body);
            } catch (Exception) {
                // A screen that throws must not take the process down with it; it just means the
                // method is not wrapped.
                ok = false;
                s._rejectedBy = "screen-error";
            }
            rejectedBy = s._rejectedBy;
            return ok;
        }

        private bool No(object/*!*/ node) {
            if (_rejectedBy == null) { _rejectedBy = node.GetType().Name; }
            return false;
        }

        /// <summary>Mirrors JitCompiler.EmitBody.</summary>
        private bool WalkBody(Body/*!*/ body) {
            if (body.RescueClauses != null || body.ElseStatements != null || body.EnsureStatements != null) {
                return No(body);
            }
            return WalkStatements(body.Statements);
        }

        private bool WalkStatements(Statements statements) {
            if (statements == null) { return true; }
            foreach (var s in statements) {
                if (!Walk(s)) { return false; }
            }
            return true;
        }

        /// <summary>
        /// Mirrors JitCompiler.EmitCondition, which takes a value of any type it can emit - a
        /// boxed one is tested for truth - so this is simply Walk.
        /// </summary>
        private bool WalkCondition(RExpr/*!*/ node) {
            return Walk(node);
        }

        /// <summary>
        /// An operand of an arithmetic operator, or the right side of `x op= v': EmitCall and
        /// EmitAssignment only go on when both sides are numeric. self and a nil/true/false
        /// literal never are, whatever gets profiled. (An instance variable may be: its type is
        /// read off the receiver when the body is compiled.)
        /// </summary>
        private bool WalkOperand(RExpr/*!*/ node) {
            if (node is SelfReference) { return No(node); }
            var literal = node as Literal;
            if (literal != null && !(literal.Value is int || literal.Value is long || literal.Value is double)) { return No(node); }
            return Walk(node);
        }

        /// <summary>
        /// Mirrors JitCompiler.Emit, case for case and in the same order. Read the two side by
        /// side; that is the point of them being in one file.
        /// </summary>
        private bool Walk(RExpr/*!*/ node) {
            // Emit gives up past MaxNodes. The screen's count is not exactly Emit's, so it only
            // rules out a body that is too big by any counting - the walk stays bounded either way.
            if (++_nodes > 2 * JitCompiler.MaxNodes) { return No(node); }

            var literal = node as Literal;
            if (literal != null) {
                object v = literal.Value;
                return (v is int || v is long || v is double || v is bool || v == null) || No(node);
            }

            var local = node as LocalVariable;
            if (local != null) {
                // A local from an enclosing scope is never read from a typed body. (Emit also
                // bails on a read before any assignment, which is a flow property: say yes.)
                return local.DefinitionLexicalDepth == _scopeDepth || No(node);
            }

            var assign = node as SimpleAssignmentExpression;
            if (assign != null) {
                string op = assign.Operation;
                if (op == "&&" || op == "||") { return No(node); }
                // `x op= v' becomes `x = x op v', so an operator EmitBinary does not know is out.
                if (op != null && !IsBinaryOperator(op)) { return No(node); }

                var ivarTarget = assign.Left as InstanceVariable;
                if (ivarTarget != null) {
                    return (op == null) ? Walk(assign.Right) : WalkOperand(assign.Right);
                }
                // `self.x = v': an attribute writer, if that is what x= resolves to.
                var attrTarget = assign.Left as AttributeAccess;
                if (attrTarget != null) {
                    if (!(attrTarget.Qualifier is SelfReference) || !ResolvesTo<RubyAttributeWriterInfo>(attrTarget.Name)) { return No(node); }
                    return (op == null) ? Walk(assign.Right) : WalkOperand(assign.Right);
                }
                // `a[i] = v' on an Array.
                var itemTarget = assign.Left as ArrayItemAccess;
                if (itemTarget != null) {
                    var index = itemTarget.Arguments.Expressions;
                    if (itemTarget.Block != null || index.Length != 1 || index[0] is SplattedArgument) { return No(node); }
                    return Walk(itemTarget.Array) && WalkOperand(index[0])
                        && ((op != null) ? WalkOperand(assign.Right) : Walk(assign.Right));
                }
                var target = assign.Left as LocalVariable;
                if (target == null || target.DefinitionLexicalDepth != _scopeDepth) { return No(node); }
                return (op != null) ? WalkOperand(assign.Right) : Walk(assign.Right);
            }

            var call = node as MethodCall;
            if (call != null) { return WalkCall(call); }

            // `a, b = x, y' onto locals (and only as a statement, which is Emit's to see).
            var parallel = node as ParallelAssignmentExpression;
            if (parallel != null) {
                var lhs = parallel.Left;
                if (lhs.HasUnsplattedValue || lhs.LeftValues.Length != parallel.Right.Length) { return No(node); }
                for (int k = 0; k < parallel.Right.Length; k++) {
                    var t = lhs.LeftValues[k] as LocalVariable;
                    if (t == null || t.DefinitionLexicalDepth != _scopeDepth || parallel.Right[k] is SplattedArgument) { return No(node); }
                    if (!Walk(parallel.Right[k])) { return false; }
                }
                return true;
            }

            var cond = node as ConditionalExpression;
            if (cond != null) {
                return WalkCondition(cond.Condition) && Walk(cond.TrueExpression) && Walk(cond.FalseExpression);
            }

            var ifExpr = node as IfExpression;
            if (ifExpr != null) {
                var clauses = ifExpr.ElseIfClauses;
                if (clauses != null) {
                    for (int i = 0; i < clauses.Count; i++) {
                        var c = clauses[i];
                        if (c.Condition == null) {
                            // Only the last clause may be the `else'.
                            if (i != clauses.Count - 1) { return No(c); }
                        } else if (!WalkCondition(c.Condition)) {
                            return false;
                        }
                        if (!WalkStatements(c.Statements)) { return false; }
                    }
                }
                return WalkCondition(ifExpr.Condition) && WalkStatements(ifExpr.Body);
            }

            var unless = node as UnlessExpression;
            if (unless != null) {
                var els = unless.ElseClause;
                if (els != null) {
                    if (els.Condition != null) { return No(els); }
                    if (!WalkStatements(els.Statements)) { return false; }
                }
                return WalkCondition(unless.Condition) && WalkStatements(unless.Statements);
            }

            // `!x' asks x's class for #!, which is only known for a number or a boolean.
            var not = node as NotExpression;
            if (not != null) { return !(not.Expression is SelfReference) ? Walk(not.Expression) : No(not.Expression); }

            var and = node as AndExpression;
            if (and != null) { return Walk(and.Left) && Walk(and.Right); }

            var or = node as OrExpression;
            if (or != null) { return Walk(or.Left) && Walk(or.Right); }

            if (node is InstanceVariable || node is SelfReference) { return true; }

            var loop = node as WhileLoopExpression;
            if (loop != null) {
                if (loop.IsPostTest) { return No(node); }
                return WalkCondition(loop.Condition) && WalkStatements(loop.Statements);
            }

            // `return' / `return v'. Emit's ReturnStatement case lands in a parallel change; the
            // screen already says yes so that the two merge into a working whole. Until then a
            // method with a `return' is wrapped and declined, which is what it always was. A
            // multi-value return builds an Array, which no typed body produces.
            var ret = node as ReturnStatement;
            if (ret != null) {
                var retArgs = ret.Arguments;
                if (retArgs == null || retArgs.Expressions.Length == 0) { return true; }
                if (retArgs.Expressions.Length != 1) { return No(node); }
                return Walk(retArgs.Expressions[0]);
            }

            // break/next are only emitted in loop mode, which a method body never is, so they
            // fall through to the rejection below along with every other unknown node.

            var body = node as Body;
            if (body != null) { return WalkBody(body); }

            var block = node as BlockExpression;
            if (block != null) { return WalkStatements(block.Statements); }

            return No(node);
        }

        /// <summary>
        /// Mirrors JitCompiler.EmitCall: a self-recursive call, an attribute reader of self, a
        /// unary or a binary operator.
        /// </summary>
        private bool WalkCall(MethodCall/*!*/ node) {
            if (node.Block != null) { return No(node); }
            var args = node.Arguments;
            int argc = (args == null) ? 0 : args.Expressions.Length;

            // `x' / `self.x' with no arguments is compiled when it calls an attr_reader, which is
            // a question about the receiver's class. Asked of the declaring module now, the
            // answer is usually the one the compiler will get - and a plain call to a helper
            // method, by far the more common thing, is not worth wrapping the method for.
            if (argc == 0 && (node.Target == null || node.Target is SelfReference) && ResolvesTo<RubyAttributeReaderInfo>(node.MethodName)) {
                return true;
            }

            // a[i], a.size, a.length on an Array.
            if (node.Target != null && !(node.Target is SelfReference)) {
                if (node.MethodName == "[]" && argc == 1 && !(args.Expressions[0] is SplattedArgument)) {
                    return Walk(node.Target) && WalkOperand(args.Expressions[0]);
                }
                if ((node.MethodName == "size" || node.MethodName == "length") && argc == 0) {
                    return Walk(node.Target);
                }
            }

            if (node.Target == null) {
                if (node.IsVariableCall || node.MethodName != _methodName || argc != _arity) { return No(node); }
            } else if (argc == 0 && IsUnaryOperator(node.MethodName)) {
                return WalkOperand(node.Target);
            } else if (argc != 1 || !IsBinaryOperator(node.MethodName)) {
                // Emit only reaches EmitBinary for a one-argument call on a target, and only
                // EmitBinary's own operators survive there whatever the operand types are.
                return No(node);
            } else {
                return WalkOperand(node.Target) && WalkOperand(args.Expressions[0]);
            }

            // The self-call: each argument is coerced to its parameter's profiled type, which is
            // a question about types, so any argument Emit can emit at all will do.
            for (int i = 0; i < argc; i++) {
                if (!Walk(args.Expressions[i])) { return false; }
            }
            return true;
        }

        /// <summary>The operators JitCompiler.EmitBinary and EmitCompare between them handle.</summary>
        private static bool IsBinaryOperator(string/*!*/ op) {
            switch (op) {
                case "+": case "-": case "*": case "/": case "%":
                case "<": case ">": case "<=": case ">=": case "==": case "!=":
                case "&": case "|": case "^": case "<<": case ">>":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Whether <paramref name="name"/> currently resolves, on the declaring module, to a T.</summary>
        private bool ResolvesTo<T>(string/*!*/ name) where T : RubyMemberInfo {
            if (_declaringModule == null) { return false; }
            var resolved = _declaringModule.ResolveMethod(name, VisibilityContext.AllVisible);
            return resolved.Found && resolved.Info is T;
        }

        /// <summary>The operators JitCompiler.EmitUnary handles.</summary>
        private static bool IsUnaryOperator(string/*!*/ op) {
            return op == "-@" || op == "+@" || op == "~";
        }
    }
}
