/* ****************************************************************************
 *
 * -X:JIT / -X:OSR: the emitter's object operations - constants, case/when, and the Array#[],
 * #fetch and #[]= and Hash#[], #[]=, #key? and #fetch intrinsics.
 *
 * Each turns what the generic code does with a dynamic call into a test or a call of a helper
 * (JitIntrinsics.cs) that answers exactly what the library method would, or deopts. The library
 * methods involved are checked here, when compiling, to be the library ones on every class whose
 * instances the helper answers for; the method version guard every specialization carries keeps
 * that true while it is installed. A constant is folded to the value it has when compiling, which
 * the constant version guard (JitCode.UsesConstants, JitLoopFacts.UsesConstants) keeps true.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;
using IronRuby.Runtime.Calls;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;
    using RExpr = IronRuby.Compiler.Ast.Expression;

    internal sealed partial class JitCompiler {
        private static readonly System.Reflection.MethodInfo/*!*/ IsTrueMethod =
            typeof(RubyOps).GetMethod("IsTrue", new[] { typeof(object) });

        // The scope the body's constants resolve in: a method's declaring scope, an outlined loop's
        // own. Null when there is none, and then no constant is folded.
        private readonly RubyScope _constantScope;
        private bool _usesConstants;

        // The body writes Hash or Array elements (EmitIndexWrite). In loop mode the iteration commits
        // the writes of the one before it at its top, through these two (see JitLoopFacts).
        private bool _hashWrite;
        private MSA.ParameterExpression _undoLog, _undoMark;

        // ---- values only ever stored -------------------------------------------------------
        // `a[i] = v' stores the box v is: the generic code moves boxes around, so a v the body only
        // ever stores costs no allocation there. A v the body carries as a CLR int or double has to
        // be boxed again for each store - a new 24-byte object per element, which a collection
        // then keeps, so that filling a large Array ran 2x slower than the generic code for the
        // garbage collector's sake. A local (or a loop slot, or a parameter: JitScreen) that the
        // body reads only as the value it stores is therefore carried as an object from the start,
        // boxed where it is assigned, if it is assigned at all.

        private HashSet<string> _storedOnly;

        /// <summary>The body reads the local only as the value of an element or instance variable store.</summary>
        private bool IsStoredOnly(LocalVariable/*!*/ local) {
            if (_storedOnly == null) {
                var walker = new StoredOnlyWalker(_loop != null);
                if (_loop != null) {
                    walker.Walk(_loop);
                } else if (_ast.Body != null) {
                    walker.Walk(_ast.Body);
                }
                _storedOnly = walker.StoredOnly();
            }
            return _storedOnly.Contains(Key(local));
        }

        /// <summary>
        /// Collects the locals read only as `x[i] = v' or `@x = v' stores, by Key. Anything the walk does
        /// not see (a block, the values of a parallel assignment) is in a body Emit refuses anyway, and
        /// a local wrongly carried as an object is only slower, never wrong.
        /// </summary>
        private sealed class StoredOnlyWalker : Walker {
            private readonly bool _byDepth;
            private readonly HashSet<string>/*!*/ _stored = new HashSet<string>();
            private readonly HashSet<string>/*!*/ _other = new HashSet<string>();

            internal StoredOnlyWalker(bool byDepth) {
                _byDepth = byDepth;
            }

            private string/*!*/ Key(LocalVariable/*!*/ local) {
                return _byDepth ? local.Name + "@" + local.DefinitionLexicalDepth : local.Name;
            }

            internal HashSet<string>/*!*/ StoredOnly() {
                _stored.ExceptWith(_other);
                return _stored;
            }

            public override bool Enter(SimpleAssignmentExpression/*!*/ node) {
                var target = node.Left as LocalVariable;
                if (target != null) {
                    // an assignment is not a read - but `x op= v' reads x
                    if (node.Operation != null) { _other.Add(Key(target)); }
                    node.Right.Walk(this);
                    return false;
                }
                var stored = node.Right as LocalVariable;
                if (node.Operation == null && stored != null && (node.Left is ArrayItemAccess || node.Left is InstanceVariable || node.Left is AttributeAccess)) {
                    node.Left.Walk(this);
                    _stored.Add(Key(stored));
                    return false;
                }
                return true;
            }

            public override bool Enter(LocalVariable/*!*/ node) {
                _other.Add(Key(node));
                return true;
            }

            // An iterator's literal block, which an outlined loop may run in place (JitCompiler.Nest.cs):
            // what its body reads is read in the loop.
            public override void Exit(MethodCall/*!*/ node) {
                var block = node.Block as BlockDefinition;
                if (block != null) {
                    foreach (var statement in block.Body) { statement.Walk(this); }
                }
            }
        }

        /// <summary>
        /// A value boxed to be stored: as Coerce boxes it, except that an int goes through the DLR's
        /// cache of small boxed ints, as the results of the generic code's Integer operations do.
        /// </summary>
        private MSA.Expression/*!*/ BoxForStore(MSA.Expression/*!*/ e, JT type) {
            if (type == JT.Int && !(e is MSA.ConstantExpression)) {
                return Ast.Call(typeof(Microsoft.Scripting.Runtime.ScriptingRuntimeHelpers).GetMethod("Int32ToObject"), e);
            }
            return Coerce(e, type, JT.Obj);
        }

        // ---- constants ---------------------------------------------------------------------

        /// <summary>`C', `::C', `A::B': the value the constant has now, under the constant version guard.</summary>
        private MSA.Expression/*!*/ EmitConstant(ConstantVariable/*!*/ node, out JT type) {
            object value = ResolveConstant(node);
            if (value is int) { type = JT.Int; return Ast.Constant((int)value, typeof(int)); }
            if (value is long) { type = JT.Lng; return Ast.Constant((long)value, typeof(long)); }
            if (value is double) { type = JT.Dbl; return Ast.Constant((double)value, typeof(double)); }
            if (value is bool) { type = JT.Bool; return Ast.Constant((bool)value, typeof(bool)); }
            type = JT.Obj;
            if (!RactorIsolation.IsTriviallyShareable(value)) {
                // what a non-main Ractor may not read: checked once the runtime has started Ractors
                return Ast.Condition(
                    Ast.Property(Ast.Constant(_context), typeof(RubyContext).GetProperty("RactorsStarted")),
                    Ast.Call(typeof(RactorIsolation).GetMethod("CheckConstantRead"), Ast.Constant(_context),
                        Ast.Constant(_resolvedConstantOwner, typeof(RubyModule)), Ast.Constant(node.Name), Ast.Constant(value, typeof(object))),
                    Ast.Constant(value, typeof(object))
                );
            }
            return Ast.Constant(value, typeof(object));
        }

        /// <summary>IR_JIT_QUALIFIED_CONSTANT=0: `expr::C' keeps a method out of the typed body, as before.</summary>
        internal static readonly bool QualifiedConstantsEnabled = Environment.GetEnvironmentVariable("IR_JIT_QUALIFIED_CONSTANT") != "0";

        /// <summary>
        /// `self::C', `x::C', `@m::C', `self.class::C': a constant qualified by a value the typed body reads without a call other
        /// than Kernel#class (EmitClassCall).
        /// </summary>
        internal static bool IsExpressionQualified(ConstantVariable/*!*/ node) {
            var q = node.Qualifier;
            var call = q as MethodCall;
            if (call != null && IsClassCall(call)) { q = call.Target; }
            return QualifiedConstantsEnabled && (q is SelfReference || q is LocalVariable || q is InstanceVariable);
        }

        /// <summary>IR_JIT_CLASS_CALL=0: `v.class' keeps a method out of the typed body, as before.</summary>
        internal static readonly bool ClassCallsEnabled = Environment.GetEnvironmentVariable("IR_JIT_CLASS_CALL") != "0";

        /// <summary>`v.class' with no arguments and no block, v any value.</summary>
        internal static bool IsClassCall(MethodCall/*!*/ node) {
            return ClassCallsEnabled && node.Target != null && node.MethodName == "class" && node.Block == null &&
                (node.Arguments == null || node.Arguments.Expressions.Length == 0);
        }

        /// <summary>
        /// `v.class': Kernel#class's answer once the site finds v's class to resolve the name to it (JitRuntime.ClassOfValue,
        /// the identity calls' site), a deopt otherwise. A refinement active at the call would be what it reaches, so none may be.
        /// </summary>
        private MSA.Expression/*!*/ EmitClassCall(MethodCall/*!*/ node, out JT type) {
            if (!_refinements.IsEmpty) { throw Bail("class with refinements active"); }
            JT tt;
            var target = Emit(node.Target, out tt);
            var site = new JitRuntime.IdentityCallSite("class", LibraryMethods("class", _context.ObjectClass), null);
            _canDeopt = true;
            type = JT.Obj;
            return Ast.Call(JitRuntime.M("ClassOfValue"), Ast.Constant(_context), Coerce(target, tt, JT.Obj), Ast.Constant(site));
        }

        /// <summary>
        /// `expr::C': the qualifier, then the constant the generic bodies read for that module before
        /// (JitRuntime.ExpressionQualifiedConstant), a deopt on anything else. A constant no generic body has compiled yet is
        /// declined: the typed body has nothing to read it from.
        /// </summary>
        private MSA.Expression/*!*/ EmitExpressionQualifiedConstant(ConstantVariable/*!*/ node, out JT type) {
            // the cache of the node's own read, `expr::C' (path length 1)
            var cache = _context.TryGetExpressionQualifiedConstantCache(node, 1);
            if (cache == null) { throw Bail("constant " + node.Name + " qualified by a value no generic body has read"); }
            JT qt;
            var qualifier = Emit(node.Qualifier, out qt);
            if (qt == JT.None || qt == JT.Never) { throw Bail("constant qualified by a value that jumps away"); }
            _canDeopt = true;
            type = JT.Obj;
            return Ast.Call(JitRuntime.M("ExpressionQualifiedConstant"), Coerce(qualifier, qt, JT.Obj),
                Ast.Constant(cache), Ast.Constant(_context));
        }

        // the module the last constant ResolveConstant resolved was found in
        private RubyModule _resolvedConstantOwner;

        // What the body folded, with what its inlined and directly called bodies folded (EmitDirectCall), in
        // the order the compiler resolved them: what the entry looks up again when the constant version has
        // moved (JitFoldedConstant.StillHolds).
        private List<JitFoldedConstant> _foldedConstants;

        // A body this one calls folded constants it did not record: what this one folded cannot all be looked up again.
        private bool _foldedIncomplete;

        /// <summary>
        /// What the constant resolves to right now (JitFoldedConstant.Resolve), or a bailout wherever that would
        /// not be a value the constant version alone keeps valid. Every constant it answers is recorded, for
        /// the entry to look up again the same way.
        /// </summary>
        private object ResolveConstant(ConstantVariable/*!*/ node) {
            var scope = _constantScope;
            if (scope == null) { throw Bail("constant without a scope: " + node.Name); }
            object value;
            RubyModule owner;
            string failure = JitFoldedConstant.Resolve(_context, scope, node, out value, out owner, true);
            if (failure != null) { throw Bail(failure); }
            _resolvedConstantOwner = owner;
            (_foldedConstants ?? (_foldedConstants = new List<JitFoldedConstant>())).Add(new JitFoldedConstant(scope, node, value, owner));
            _usesConstants = true;
            // a method body's loop runs on past the entry's revalidation (TryCompile); an outlined loop's copy looks its
            // constants up again at its entry (JitRuntime.LoopConstantsCurrent) and hands itself back on any reassignment
            if (_loop == null) {
                if (_hasLoop) { _foldedInLoop = true; }
                if (_calleeLoop) { _foldedAfterCalleeLoop = true; }
            }
            return value;
        }

        /// <summary>Takes over what a body this one calls directly folded (EmitDirectCall).</summary>
        private void TakeFoldedConstants(JitCode/*!*/ code) {
            if (code.FoldedConstants == null) { _foldedIncomplete = true; return; }
            (_foldedConstants ?? (_foldedConstants = new List<JitFoldedConstant>())).AddRange(code.FoldedConstants);
        }

        // ---- case/when -----------------------------------------------------------------------

        /// <summary>The subject of a `case' being emitted, and what its when tests share.</summary>
        private sealed class CaseSubject {
            internal readonly MSA.ParameterExpression/*!*/ Value;
            internal readonly JT Type;
            // the subject's JitRuntime kind, computed once if a test asks for it
            internal MSA.ParameterExpression Kind;
            // a Symbol test asked for the subject not to be a ClrName (JitRuntime.CaseSymbol)
            internal bool SymbolTested;

            internal CaseSubject(MSA.ParameterExpression/*!*/ value, JT type) {
                Value = value;
                Type = type;
            }

            internal MSA.ParameterExpression/*!*/ KindVariable {
                get { return Kind ?? (Kind = Ast.Variable(typeof(int), "#case-kind")); }
            }
        }

        /// <summary>
        /// `case v when a, b then x when c then y else z end': `a === v || b === v ? x : c === v ? y : z'
        /// with v evaluated once and each `===' turned into a test (EmitWhenTest), and without a
        /// subject `a || b ? x : c ? y : z' on Ruby truthiness. A when the emitter cannot turn into a
        /// test - a splat, a regexp, anything but a constant or a literal - bails.
        /// </summary>
        private MSA.Expression/*!*/ EmitCase(CaseExpression/*!*/ node, out JT type) {
            var whens = node.WhenClauses;
            var variables = new List<MSA.ParameterExpression>();
            var init = new List<MSA.Expression>();
            // a case whose value nothing reads makes its arms for their effects only (as EmitIf: IsDiscarded)
            bool discarded = IsDiscarded(node);
            if (discarded) {
                foreach (var when in whens) { DiscardLast(when.Statements); }
                DiscardLast(node.ElseStatements);
            }
            CaseSubject subject = null;
            if (node.Value != null) {
                JT st;
                var v = Emit(node.Value, out st);
                if (st == JT.None || st == JT.Never) { throw Bail("case of a value that jumps away"); }
                var temp = Ast.Variable(ClrType(st), "#case");
                variables.Add(temp);
                init.Add(Ast.Assign(temp, v));
                subject = new CaseSubject(temp, st);
            }

            // in the order they run, for _deoptAfterEffect (as EmitIf)
            var tests = new MSA.Expression[whens.Length];
            var thens = new MSA.Expression[whens.Length];
            var thenTypes = new JT[whens.Length];
            bool pureAfterArms = true;
            for (int i = 0; i < whens.Length; i++) {
                var comparisons = whens[i].Comparisons;
                if (comparisons.Length == 0) { throw Bail("when without a comparison"); }
                var parts = new MSA.Expression[comparisons.Length];
                for (int j = 0; j < comparisons.Length; j++) {
                    if (++_nodes > MaxNodes) { throw Bail("too many nodes"); }
                    parts[j] = (subject != null) ? EmitWhenTest(comparisons[j], subject) : EmitCondition(comparisons[j]);
                }
                MSA.Expression test = null;
                for (int j = comparisons.Length - 1; j >= 0; j--) {
                    test = (test == null) ? parts[j] : Ast.OrElse(parts[j], test);
                }
                tests[i] = test;
                bool pureAfterTest = _pure;
                thens[i] = EmitRegion(whens[i].Statements, out thenTypes[i]);
                pureAfterArms &= _pure;
                _pure = pureAfterTest;
            }

            JT resultType;
            MSA.Expression result;
            if (node.ElseStatements != null) {
                result = EmitRegion(node.ElseStatements, out resultType);
            } else {
                result = Ast.Constant(null, typeof(object));
                resultType = JT.Obj;
            }
            _pure &= pureAfterArms;

            JT merged = resultType;
            for (int i = whens.Length - 1; i >= 0; i--) { merged = Merge(thenTypes[i], merged); }
            if (discarded && merged == JT.Obj) {
                for (int i = whens.Length - 1; i >= 0; i--) { result = JoinDiscarded(tests[i], thens[i], result); }
                result = Ast.Block(typeof(object), result, Ast.Constant(null, typeof(object)));
                resultType = JT.Obj;
            } else {
                for (int i = whens.Length - 1; i >= 0; i--) {
                    result = Join(tests[i], thens[i], thenTypes[i], result, resultType, out resultType);
                }
            }
            type = resultType;

            if (subject != null) {
                if (subject.SymbolTested) {
                    init.Add(Ast.Call(JitRuntime.M("CaseSubjectNotClrName"), Coerce(subject.Value, subject.Type, JT.Obj)));
                }
                if (subject.Kind != null) {
                    variables.Add(subject.Kind);
                    init.Add(Ast.Assign(subject.Kind, Ast.Call(JitRuntime.M("CaseKind"), subject.Value)));
                }
            }
            if (init.Count == 0) { return result; }
            init.Add(result);
            return Ast.Block(ClrType(type), variables, init);
        }

        /// <summary>`expr === subject' as a CLR bool, for the forms of expr a case/when test can be.</summary>
        private MSA.Expression/*!*/ EmitWhenTest(RExpr/*!*/ expr, CaseSubject/*!*/ subject) {
            var constant = expr as ConstantVariable;
            if (constant != null) {
                object value = ResolveConstant(constant);
                var module = value as RubyModule;
                if (module != null) { return EmitModuleTest(module, subject); }
                if (value is int) { return EmitFixnumTest((int)value, subject); }
                throw Bail("when of a constant holding " + ((value == null) ? "nil" : "a " + value.GetType().Name));
            }

            var literal = expr as Literal;
            if (literal != null) {
                object v = literal.Value;
                if (v is int) { return EmitFixnumTest((int)v, subject); }
                if (v == null || v is bool) { return EmitImmediateTest(v, subject); }
                throw Bail("when of a " + v.GetType().Name + " literal");
            }

            var symbol = expr as SymbolLiteral;
            if (symbol != null) {
                var name = symbol.Value as string;
                if (name == null) { throw Bail("symbol literal"); }
                return EmitSymbolTest(_context.CreateSymbol(name, symbol.Encoding), subject);
            }

            var str = expr as StringLiteral;
            if (str != null) { return EmitStringTest(str, subject); }

            var range = expr as RangeExpression;
            if (range != null) { return EmitRangeTest(range, subject); }

            throw Bail("when of a " + expr.GetType().Name);
        }

        private RubyClass/*!*/ KindClass(int kind) {
            return JitRuntime.ClassOf(_context, JitRuntime.KindSample(_context, kind));
        }

        /// <summary>
        /// `M === v' for a module M whose singleton class answers === with Module#===, which is
        /// `v.kind_of?(M)'. A value whose JIT type is known is an instance of a known class, so the
        /// test folds to a constant; an object goes by its kind (see JitRuntime.CaseKind).
        /// </summary>
        private MSA.Expression/*!*/ EmitModuleTest(RubyModule/*!*/ module, CaseSubject/*!*/ subject) {
            if (!IsModuleCaseEquals(module)) { throw Bail("=== of " + module.Name + " is not Module#==="); }
            var cls = module as RubyClass;
            if (cls != null && cls.IsSingletonClass) { throw Bail("when of a singleton class"); }

            switch (subject.Type) {
                case JT.Int:
                case JT.Lng:
                    return Ast.Constant(KindClass(JitRuntime.KindFixnum).HasAncestor(module));
                case JT.Dbl:
                    return Ast.Constant(KindClass(JitRuntime.KindFloat).HasAncestor(module));
                case JT.Bool: {
                    bool t = KindClass(JitRuntime.KindTrue).HasAncestor(module);
                    bool f = KindClass(JitRuntime.KindFalse).HasAncestor(module);
                    if (t == f) { return Ast.Constant(t); }
                    return t ? (MSA.Expression)subject.Value : Ast.Not(subject.Value);
                }
            }

            int known = 0, truth = 0;
            for (int k = 1; k < JitRuntime.KindCount; k++) {
                // a singleton class can include a module, but its superclass chain is its class's
                if (k >= JitRuntime.FirstSingletonKind && !module.IsClass) { continue; }
                var kc = KindClass(k);
                if (kc.HasAdoptedInstances) { continue; }
                known |= 1 << k;
                if (kc.HasAncestor(module)) { truth |= 1 << k; }
            }
            var kind = subject.KindVariable;
            return Ast.Condition(
                Bit(known, kind),
                Bit(truth, kind),
                Ast.Call(JitRuntime.M("KindOf"), Ast.Constant(_context), Ast.Constant(new JitRuntime.KindOfSite(module)), subject.Value)
            );
        }

        /// <summary>Whether bit `kind' of the mask is set.</summary>
        private static MSA.Expression/*!*/ Bit(int mask, MSA.Expression/*!*/ kind) {
            return Ast.NotEqual(Ast.And(Ast.RightShift(Ast.Constant(mask), kind), Ast.Constant(1)), Ast.Constant(0));
        }

        /// <summary>`===' on the module's singleton class is ModuleOps.CaseEquals, Module#=== itself.</summary>
        private bool IsModuleCaseEquals(RubyModule/*!*/ module) {
            var meta = JitRuntime.ClassOf(_context, module);
            var resolved = meta.ResolveMethod("===", VisibilityContext.AllVisible);
            var info = resolved.Found ? resolved.Info as RubyLibraryMethodInfo : null;
            if (info == null) { return false; }
            foreach (var member in info.GetMembers()) {
                if (member.Name != "CaseEquals" || member.DeclaringType == null || member.DeclaringType.FullName != "IronRuby.Builtins.ModuleOps") {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// `L === v' for an Integer L: Integer#=== is Integer#==, which compares an Integer or a Float
        /// numerically and otherwise asks `v == L'.
        /// </summary>
        private MSA.Expression/*!*/ EmitFixnumTest(int literal, CaseSubject/*!*/ subject) {
            RequireBuiltin(JT.Int, "===");
            var v = subject.Value;
            switch (subject.Type) {
                case JT.Int: return Ast.Equal(v, Ast.Constant(literal));
                case JT.Lng: return Ast.Equal(v, Ast.Constant((long)literal));
                case JT.Dbl:
                    RequireBuiltin(JT.Dbl, "==");
                    return Ast.Equal(v, Ast.Constant((double)literal));
                case JT.Obj:
                    _canDeopt = true;
                    return Ast.Condition(
                        Ast.TypeIs(v, typeof(int)),
                        Ast.Equal(Ast.Unbox(v, typeof(int)), Ast.Constant(literal)),
                        Ast.Call(JitRuntime.M("CaseFixnum"), v, Ast.Constant(literal),
                            Ast.Constant(IsBuiltinMethod(KindClass(JitRuntime.KindFloat), "==")),
                            Ast.Constant(FixnumUnequalKinds()))
                    );
                default:
                    throw Bail("when of an Integer on a " + subject.Type);
            }
        }

        /// <summary>
        /// The kinds (JitRuntime.CaseKind) of value v that Integer#== answers false for without calling Ruby
        /// code, as a mask: it asks `v == L', which nil, true, false and a Symbol answer by identity; a
        /// String, an Array and a Hash compare only with an object that responds to to_str, to_ary or
        /// to_hash, which an Integer does not; and a Range only with a Range. Each where v's class's ==
        /// is the library one - for a String, an Array, a Hash or a Range also on every singleton class.
        /// </summary>
        private int FixnumUnequalKinds() {
            int mask = 0;
            if (PlainEquals()) {
                mask |= (1 << JitRuntime.KindNil) | (1 << JitRuntime.KindTrue) | (1 << JitRuntime.KindFalse) | (1 << JitRuntime.KindSymbol);
            }
            var integer = KindClass(JitRuntime.KindFixnum);
            if (IsPlainLibraryMethod(KindClass(JitRuntime.KindString), "==") && NoToStr(integer)) {
                mask |= 1 << JitRuntime.KindString;
            }
            if (IsPlainLibraryMethod(KindClass(JitRuntime.KindArray), "==") && NoConversion(integer, "to_ary")) {
                mask |= 1 << JitRuntime.KindArray;
            }
            if (IsPlainLibraryMethod(KindClass(JitRuntime.KindHash), "==") && NoConversion(integer, "to_hash")) {
                mask |= 1 << JitRuntime.KindHash;
            }
            if (IsPlainLibraryMethod(KindClass(JitRuntime.KindRange), "==")) {
                mask |= 1 << JitRuntime.KindRange;
            }
            return mask;
        }

        /// <summary>nil, true, false and a Symbol answer `==' by identity (theirs are the library methods).</summary>
        private bool PlainEquals() {
            return IsBuiltinMethod(KindClass(JitRuntime.KindNil), "==") && IsBuiltinMethod(KindClass(JitRuntime.KindTrue), "==")
                && IsBuiltinMethod(KindClass(JitRuntime.KindFalse), "==") && IsBuiltinMethod(KindClass(JitRuntime.KindSymbol), "==");
        }

        /// <summary>`nil === v', `true === v', `false === v': Kernel#=== is `self == v', which is identity for these.</summary>
        private MSA.Expression/*!*/ EmitImmediateTest(object literal, CaseSubject/*!*/ subject) {
            var cls = KindClass((literal == null) ? JitRuntime.KindNil : (bool)literal ? JitRuntime.KindTrue : JitRuntime.KindFalse);
            if (!IsBuiltinMethod(cls, "===") || !IsBuiltinMethod(cls, "==")) { throw Bail("=== of " + cls.Name + " is not the built-in one"); }
            var v = subject.Value;
            switch (subject.Type) {
                case JT.Int:
                case JT.Lng:
                case JT.Dbl:
                    return Ast.Constant(false);
                case JT.Bool:
                    if (literal == null) { return Ast.Constant(false); }
                    return (bool)literal ? (MSA.Expression)v : Ast.Not(v);
                case JT.Obj:
                    if (literal == null) { return Ast.Equal(v, Ast.Constant(null, typeof(object))); }
                    return Ast.AndAlso(Ast.TypeIs(v, typeof(bool)), Ast.Equal(Ast.Unbox(v, typeof(bool)), Ast.Constant((bool)literal)));
                default:
                    throw Bail("when of " + (literal ?? "nil") + " on a " + subject.Type);
            }
        }

        /// <summary>`:s === v': Symbol#=== is identity (a ClrName subject deopts, once per case).</summary>
        private MSA.Expression/*!*/ EmitSymbolTest(RubySymbol/*!*/ symbol, CaseSubject/*!*/ subject) {
            if (!IsBuiltinMethod(KindClass(JitRuntime.KindSymbol), "===")) { throw Bail("Symbol#=== is not the built-in one"); }
            if (subject.Type != JT.Obj) { return Ast.Constant(false); }
            subject.SymbolTested = true;
            _canDeopt = true;
            return Ast.ReferenceEqual(subject.Value, Ast.Constant(symbol, typeof(object)));
        }

        /// <summary>
        /// `"s" === v': String#=== compares a String's contents, and is false for anything that does
        /// not respond to to_str.
        /// </summary>
        private MSA.Expression/*!*/ EmitStringTest(StringLiteral/*!*/ literal, CaseSubject/*!*/ subject) {
            if (!IsBuiltinMethod(KindClass(JitRuntime.KindString), "===")) { throw Bail("String#=== is not the built-in one"); }
            switch (subject.Type) {
                case JT.Int:
                case JT.Lng:
                    if (!NoToStr(KindClass(JitRuntime.KindFixnum))) { throw Bail("Integer may respond to to_str"); }
                    return Ast.Constant(false);
                case JT.Dbl:
                    if (!NoToStr(KindClass(JitRuntime.KindFloat))) { throw Bail("Float may respond to to_str"); }
                    return Ast.Constant(false);
                case JT.Bool:
                    if (!NoToStr(KindClass(JitRuntime.KindTrue)) || !NoToStr(KindClass(JitRuntime.KindFalse))) { throw Bail("true/false may respond to to_str"); }
                    return Ast.Constant(false);
                case JT.Obj:
                    bool plainFalse = NoToStr(KindClass(JitRuntime.KindNil)) && NoToStr(KindClass(JitRuntime.KindTrue))
                        && NoToStr(KindClass(JitRuntime.KindFalse)) && NoToStr(KindClass(JitRuntime.KindFixnum))
                        && NoToStr(KindClass(JitRuntime.KindFloat)) && NoToStr(KindClass(JitRuntime.KindSymbol));
                    var str = literal.GetMutableString();
                    str.Freeze();
                    _canDeopt = true;
                    return Ast.Call(JitRuntime.M("CaseString"), subject.Value, Ast.Constant(str), AsciiLiteral(str), Ast.Constant(plainFalse));
                default:
                    throw Bail("when of a String on a " + subject.Type);
            }
        }

        // ---- Class#new ---------------------------------------------------------------------
        // `def make(x) P.new(x, 0) end': the method JIT took no call but its own operators and
        // intrinsics, so a factory method ran generically, scope and all, around the call of new.
        // Calling new runs the class's initialize - Ruby code, which may do anything, including
        // redefining a method the specialized body relies on - so it is only taken as the very last
        // thing the method does: everything the body checked at its entry has been used by then.
        // The initializer's effects are observable, so a body that can deopt is not specialized.

        /// <summary>
        /// The call `C.new(a, ...)' (C a constant, at most JitRuntime.MaxConstructionArity plain
        /// arguments, no block) that is the last statement of the method's body, or null.
        /// </summary>
        internal static MethodCall TailConstruction(IronRuby.Compiler.Ast.MethodDefinition/*!*/ ast) {
            var body = ast.Body;
            if (body == null || body.RescueClauses != null || body.ElseStatements != null || body.EnsureStatements != null) { return null; }
            var statements = body.Statements;
            if (statements == null || statements.Count == 0) { return null; }
            var call = statements.Last as MethodCall;
            return (call != null && IsConstructionShape(call)) ? call : null;
        }

        /// <summary>
        /// `C.new(a, ...)' anywhere in a method body: the initialize it runs is Ruby code, so the call is one that may run Ruby
        /// code (RubyCall) - it ends its statement, is the value of `x = C.new(...)', is an argument of a direct call that ends
        /// one, or is the body's value; anywhere else the body is declined. IR_JIT_NEW_ANYWHERE=0: only the tail construction.
        /// </summary>
        internal static bool IsConstruction(MethodCall/*!*/ node) {
            return _constructionsAnywhere && IsConstructionShape(node);
        }

        private static readonly bool _constructionsAnywhere = Environment.GetEnvironmentVariable("IR_JIT_NEW_ANYWHERE") != "0";

        private static bool IsConstructionShape(MethodCall/*!*/ call) {
            if (call.MethodName != "new" || call.Block != null || !(call.Target is ConstantVariable)) { return false; }
            var args = call.Arguments;
            if (args != null) {
                if (args.Expressions.Length > JitRuntime.MaxConstructionArity) { return false; }
                foreach (var arg in args.Expressions) {
                    if (arg is SplattedArgument || arg is HashConstructor) { return false; }
                }
            }
            return true;
        }

        /// <summary>
        /// `C.new(a, b)': where C's new is Class#new, public, and the construction is the plain one
        /// (RubyClass.TryGetObjectConstruction: a RubyObject and a Ruby initialize of mandatory
        /// parameters, or of optional and rest ones the call plan binds), the construction made
        /// directly (JitRuntime.Construct*).
        /// </summary>
        private MSA.Expression/*!*/ EmitConstruction(MethodCall/*!*/ node, out JT type) {
            var target = (ConstantVariable)node.Target;
            var cls = ResolveConstant(target) as RubyClass;
            if (cls == null) { throw Bail("new of a constant that is not a class"); }
            int argc = (node.Arguments == null) ? 0 : node.Arguments.Expressions.Length;

            // what the call site would call: resolved under the refinements active where the method
            // was written, and as a site resolves it, so that a change that copies the method
            // (private_class_method) moves the method version
            var meta = JitRuntime.ClassOf(_context, cls);
            var refined = meta.ResolveMethod("new", VisibilityContext.AllVisible, _refinements);
            MethodResolutionResult resolved;
            using (_context.ClassHierarchyLocker()) {
                resolved = meta.ResolveMethodForSiteNoLock("new", VisibilityContext.AllVisible);
            }
            var custom = resolved.Found ? resolved.Info as RubyCustomMethodInfo : null;
            if (custom == null || !custom.IsInstanceConstructor || !refined.Found || refined.Info != resolved.Info ||
                resolved.Visibility != RubyMethodVisibility.Public) {
                throw Bail("new is not Class#new");
            }
            var construction = cls.TryGetObjectConstruction(argc);
            if (construction == null) { throw Bail("new of " + cls.Name + " is not a plain construction"); }

            var callArgs = new List<MSA.Expression>(argc + 2);
            callArgs.Add(Ast.Constant(new JitRuntime.ConstructionSite(_context, construction, argc)));
            JT ct;
            callArgs.Add(Coerce(EmitConstant(target, out ct), ct, JT.Obj));
            for (int i = 0; i < argc; i++) {
                JT at;
                var a = Emit(node.Arguments.Expressions[i], out at);
                callArgs.Add(BoxForStore(a, at));
            }
            _pure = false;
            _effectNotOnSelf = true;
            _construction = true;
            // the initialize may redefine a method or reassign a constant this body was compiled under, or enable a TracePoint
            RubyCall(node);
            type = JT.Obj;
            return HelperCall(node, JitRuntime.M("Construct" + argc), callArgs.ToArray());
        }

        // ---- Array.new(n, v) ----------------------------------------------------------------
        // `@storage = Array.new(size)' in som.rb's Vector#initialize, `flags = Array.new(5000, true)' in
        // Sieve: unlike any other construction, Array.new with the built-in new and Array#initialize and an
        // Integer size runs no Ruby code - it allocates an Array that nothing can see until the body stores
        // or returns it. So it is an ordinary operation of the typed body, anywhere in it: a deopt after it
        // runs the generic body, which allocates another one, and the first is garbage. Method bodies only
        // (EmitCall): an outlined loop takes no construction at all.

        /// <summary>
        /// `Array.new', `Array.new(n)', `Array.new(n, v)' or the same of `::Array': no block, no splat,
        /// no keywords. Whether Array is the Array class and its new the built-in one is the emitter's
        /// question (EmitArrayConstruction); the screen (JitScreen.WalkCall) takes the shape.
        /// </summary>
        internal static bool IsArrayConstruction(MethodCall/*!*/ node) {
            if (node.MethodName != "new" || node.Block != null) { return false; }
            var target = node.Target as ConstantVariable;
            if (target == null || target.Name != "Array" || target.Qualifier != null) { return false; }
            var args = node.Arguments;
            if (args != null) {
                if (args.Expressions.Length > 2) { return false; }
                foreach (var arg in args.Expressions) {
                    if (arg is SplattedArgument || arg is HashConstructor) { return false; }
                }
            }
            return true;
        }

        /// <summary>
        /// `Array.new(n, v)' where Array resolves to the Array class (under the constant guard), its new is
        /// Class#new as EmitConstruction requires, and Array#initialize the library one (under the entry's
        /// global method version guard): the Array made directly (JitRuntime.NewArray*). The size is an Int, a
        /// Lng or an object that has to be a boxed Int32 at run time; a Float size is the generic code's (CRuby
        /// converts a non-Integer with to_int, a call). A size the compiler cannot see to be in range deopts
        /// when it is not, and the generic body raises ArgumentError, or converts, as CRuby does. The value is stored in every slot, boxed
        /// as an element store boxes it. Not an effect: nothing can see the Array before the body uses it.
        /// </summary>
        private MSA.Expression/*!*/ EmitArrayConstruction(MethodCall/*!*/ node, out JT type) {
            var arrayClass = ArrayClass;
            if (!ReferenceEquals(ResolveConstant((ConstantVariable)node.Target), arrayClass)) {
                throw Bail("Array.new of a constant Array that is not the Array class");
            }
            var meta = JitRuntime.ClassOf(_context, arrayClass);
            var refined = meta.ResolveMethod("new", VisibilityContext.AllVisible, _refinements);
            MethodResolutionResult resolved;
            using (_context.ClassHierarchyLocker()) {
                resolved = meta.ResolveMethodForSiteNoLock("new", VisibilityContext.AllVisible);
            }
            var custom = resolved.Found ? resolved.Info as RubyCustomMethodInfo : null;
            if (custom == null || !custom.IsInstanceConstructor || !refined.Found || refined.Info != resolved.Info ||
                resolved.Visibility != RubyMethodVisibility.Public) {
                throw Bail("Array.new is not Class#new");
            }
            // a Ruby initialize (or one from a module) is called by the generic new: Ruby code
            if (!IsBuiltinMethod(arrayClass, "initialize")) { throw Bail("Array#initialize is not the built-in one"); }

            type = JT.Obj;
            var args = node.Arguments;
            int argc = (args == null) ? 0 : args.Expressions.Length;
            if (argc == 0) { return Ast.Call(JitRuntime.M("NewArray")); }

            JT st;
            var size = Emit(args.Expressions[0], out st);
            if (st != JT.Int && st != JT.Lng && st != JT.Obj) { throw Bail("Array.new of a " + st + " size"); }
            MSA.Expression value;
            if (argc == 2) {
                JT vt;
                var v = Emit(args.Expressions[1], out vt);
                value = BoxForStore(v, vt);
            } else {
                value = Ast.Constant(null, typeof(object));
            }
            var literal = size as MSA.ConstantExpression;
            if (literal != null) {
                // a literal (or folded constant) Lng is beyond an Int32, so beyond MaxArraySize: always a deopt
                long n = (st == JT.Int) ? (int)literal.Value : (st == JT.Lng) ? (long)literal.Value : -1;
                if (n < 0 || n > JitRuntime.MaxArraySize) { throw Bail("Array.new of a size out of range: " + literal.Value); }
                return Ast.Call(JitRuntime.M("NewArrayOfSize"), Ast.Constant((int)n), value);
            }
            _canDeopt = true;
            switch (st) {
                case JT.Int: return Ast.Call(JitRuntime.M("NewArrayOfCheckedSize"), size, value);
                case JT.Lng: return Ast.Call(JitRuntime.M("NewArrayOfLongSize"), size, value);
                // An object size is taken only as a boxed Int32: an Integer that is an Int64 or a BigInteger, nil, a
                // Float, a String or an object with to_int deopts, and the generic body converts or raises as CRuby does.
                default: return Ast.Call(JitRuntime.M("NewArrayOfObjectSize"), size, value);
            }
        }

        /// <summary>`v == "lit"' or `v != "lit"', the literal a plain (not interpolated) String literal.</summary>
        /// <summary>`v + "lit"' or `v << "lit"' (EmitStringLiteralConcat): one argument, a String literal.</summary>
        internal static bool IsStringLiteralConcat(MethodCall/*!*/ node) {
            if (node.MethodName != "+" && node.MethodName != "<<") { return false; }
            var args = node.Arguments;
            return node.Target != null && node.Block == null && args != null && args.Expressions.Length == 1 &&
                IsPlainStringLiteral(args.Expressions[0]);
        }

        /// <summary>
        /// `v + "lit"', `v << "lit"': the generic code makes a new String for the literal on every evaluation and dispatches on
        /// v. For a v that is a String (JitRuntime.StringConcatLiteral, StringAppendLiteral), String#+ and #&lt;&lt; being the
        /// library methods - public, no String with a singleton method of that name, no subclass instance (those are another
        /// CLR type), no refinement where the code was written - that is the library's own MutableString.Concat or Append of
        /// the literal, which neither keeps nor changes. Anything else deopts before anything is done. `+' makes a new String
        /// and has no effect; `&lt;&lt;' changes v: an effect, after its own deopt, and not one on self only.
        /// </summary>
        private MSA.Expression/*!*/ EmitStringLiteralConcat(MethodCall/*!*/ node, out JT type) {
            string name = node.MethodName;
            bool append = name == "<<";
            if (!_refinements.IsEmpty) { throw Bail("String#" + name + " where a refinement is active"); }
            if (append && _loop != null) { throw Bail("String#<< in an outlined loop"); }
            var stringClass = KindClass(JitRuntime.KindString);
            if (!IsPlainLibraryMethod(stringClass, name) || !IsPublic(stringClass, name)) {
                throw Bail("String#" + name + " is not the built-in one");
            }
            Type observed = ObservedType(node.Target);
            if (observed != null && observed != MixedTypes && observed != typeof(MutableString)) {
                throw Bail(name + " of a String literal on a " + ((observed == typeof(void)) ? "nil" : observed.Name));
            }
            JT vt;
            var v = Emit(node.Target, out vt);
            if (vt != JT.Obj) { throw Bail(name + " of a String literal on a " + vt); }

            var literal = ((StringLiteral)node.Arguments.Expressions[0]).GetMutableString();
            literal.Freeze();
            _canDeopt = true;
            if (append) {
                _pure = false;
                _effectNotOnSelf = true;
            }
            type = JT.Obj;
            return Ast.Call(JitRuntime.M(append ? "StringAppendLiteral" : "StringConcatLiteral"), v, Ast.Constant(literal));
        }

        internal static bool IsStringLiteralComparison(MethodCall/*!*/ node) {
            if (node.MethodName != "==" && node.MethodName != "!=") { return false; }
            var args = node.Arguments;
            if (node.Block != null || args == null || args.Expressions.Length != 1) { return false; }
            var arg = args.Expressions[0];
            return IsPlainStringLiteral(arg) || IsPlainStringLiteral(node.Target) && !(arg is SplattedArgument);
        }

        /// <summary>`"lit" == v' or `"lit" != v': the receiver, not the argument, is the literal.</summary>
        internal static bool IsReversedStringLiteralComparison(MethodCall/*!*/ node) {
            return !IsPlainStringLiteral(node.Arguments.Expressions[0]);
        }

        private static bool IsPlainStringLiteral(Expression node) {
            return node is StringLiteral && !(node is SymbolLiteral);
        }

        /// <summary>
        /// `v == "lit"': the generic code makes a new String for the literal on every evaluation and
        /// dispatches == on v. For a v that is a String, String#== (and BasicObject#!=, which calls it)
        /// being the library methods, that is a comparison of contents with no allocation
        /// (JitRuntime.StringEqualsLiteral); anything else deopts, so only a pure body may do this.
        /// </summary>
        private MSA.Expression/*!*/ EmitStringLiteralComparison(MethodCall/*!*/ node, out JT type) {
            var stringClass = KindClass(JitRuntime.KindString);
            bool negated = node.MethodName == "!=";
            if (!IsPlainLibraryMethod(stringClass, "==") || !IsPublic(stringClass, "==") ||
                negated && (!IsPlainLibraryMethod(stringClass, "!=") || !IsPublic(stringClass, "!="))) {
                throw Bail("String#" + node.MethodName + " is not the built-in one");
            }
            if (IsReversedStringLiteralComparison(node)) {
                return EmitReversedStringLiteralComparison(node, negated, out type);
            }
            Type observed = ObservedType(node.Target);
            if (observed != null && observed != MixedTypes && observed != typeof(MutableString)) {
                throw Bail(node.MethodName + " of a String literal on a " + ((observed == typeof(void)) ? "nil" : observed.Name));
            }
            JT vt;
            var v = Emit(node.Target, out vt);
            if (vt != JT.Obj) { throw Bail(node.MethodName + " of a String literal on a " + vt); }

            var str = ((StringLiteral)node.Arguments.Expressions[0]).GetMutableString();
            str.Freeze();
            _canDeopt = true;
            type = JT.Bool;
            MSA.Expression test = Ast.Call(JitRuntime.M("StringEqualsLiteral"), v, Ast.Constant(str), AsciiLiteral(str));
            return negated ? Ast.Not(test) : test;
        }

        /// <summary>
        /// `"lit" == v', `"lit" != v' (Json's `' ' == @current'): String#== of the literal, a fresh String
        /// nothing else can see (so no singleton == of its own), is String#=== - the contents of a String
        /// v, false for a v that does not respond to to_str - which JitRuntime.CaseString computes as it
        /// does for `when "lit"'. A v it cannot answer for deopts; the generic code makes the literal then.
        /// </summary>
        private MSA.Expression/*!*/ EmitReversedStringLiteralComparison(MethodCall/*!*/ node, bool negated, out JT type) {
            JT vt;
            var v = Emit(node.Arguments.Expressions[0], out vt);
            if (vt != JT.Obj) { throw Bail(node.MethodName + " of a String literal with a " + vt); }
            bool plainFalse = NoToStr(KindClass(JitRuntime.KindNil)) && NoToStr(KindClass(JitRuntime.KindTrue))
                && NoToStr(KindClass(JitRuntime.KindFalse)) && NoToStr(KindClass(JitRuntime.KindFixnum))
                && NoToStr(KindClass(JitRuntime.KindFloat)) && NoToStr(KindClass(JitRuntime.KindSymbol));
            var str = ((StringLiteral)node.Target).GetMutableString();
            str.Freeze();
            _canDeopt = true;
            type = JT.Bool;
            MSA.Expression test = Ast.Call(JitRuntime.M("CaseString"), v, Ast.Constant(str), AsciiLiteral(str), Ast.Constant(plainFalse));
            return negated ? Ast.Not(test) : test;
        }

        /// <summary>A String literal's characters for MutableString.EqualsAsciiLiteral, or null if it is not ASCII in an ASCII-compatible encoding.</summary>
        private static MSA.Expression/*!*/ AsciiLiteral(MutableString/*!*/ literal) {
            string ascii = (literal.Encoding.IsAsciiIdentity && literal.IsAscii()) ? literal.ToString() : null;
            return Ast.Constant(ascii, typeof(string));
        }

        /// <summary>Instances of cls answer respond_to?(:to_str) false without calling Ruby code.</summary>
        private bool NoToStr(RubyClass/*!*/ cls) {
            return NoConversion(cls, "to_str");
        }

        /// <summary>Instances of cls answer respond_to?(name) false without calling Ruby code.</summary>
        private bool NoConversion(RubyClass/*!*/ cls, string/*!*/ name) {
            return IsBuiltinMethod(cls, "respond_to?") && IsBuiltinMethod(cls, "respond_to_missing?")
                && !cls.ResolveMethod(name, VisibilityContext.AllVisible).Found;
        }

        /// <summary>
        /// `b..e === v' / `b...e === v' with Integer literal bounds: Range#=== is `b &lt;= v &amp;&amp;
        /// v &lt;= e' (or `&lt; e') through Integer#&lt;=&gt; and the subject's &lt;=&gt;. For a subject
        /// Integer#&lt;=&gt; cannot coerce, `b &lt;=&gt; v' is nil and the test false (see NoCoerce).
        /// </summary>
        private MSA.Expression/*!*/ EmitRangeTest(RangeExpression/*!*/ range, CaseSubject/*!*/ subject) {
            bool endless = IsNilLiteral(range.End), beginless = IsNilLiteral(range.Begin);
            if (endless || beginless) {
                if (endless && beginless) { throw Bail("when of a range without bounds"); }
                return EmitOpenRangeTest(range, subject, endless);
            }
            int b = RangeBound(range.Begin), e = RangeBound(range.End);
            bool exclusive = range.IsExclusive;
            if (!IsBuiltinMethod(_context.GetClass(typeof(IronRuby.Builtins.Range)), "===")) { throw Bail("Range#=== is not the built-in one"); }
            RequireBuiltin(JT.Int, "<=>");
            bool floats = IsBuiltinMethod(KindClass(JitRuntime.KindFloat), "<=>");

            var v = subject.Value;
            switch (subject.Type) {
                case JT.Int:
                case JT.Lng:
                    return InRange(v, Ast.Constant(b), Ast.Constant(e), exclusive);
                case JT.Dbl:
                    if (!floats) { throw Bail("Float#<=> is not the built-in one"); }
                    return InRange(v, Ast.Constant((double)b), Ast.Constant((double)e), exclusive);
                case JT.Obj:
                    _canDeopt = true;
                    return Ast.Condition(
                        Ast.TypeIs(v, typeof(int)),
                        InRange(Ast.Unbox(v, typeof(int)), Ast.Constant(b), Ast.Constant(e), exclusive),
                        Ast.Call(JitRuntime.M("CaseIntRange"), v, Ast.Constant(b), Ast.Constant(e), Ast.Constant(exclusive), Ast.Constant(floats),
                            Ast.Constant(NoCoerceKinds()))
                    );
                default:
                    throw Bail("when of a Range on a " + subject.Type);
            }
        }

        /// <summary>
        /// Integer#&lt;=&gt; answers nil for an instance of cls without calling Ruby code
        /// (Protocols.CoerceAndCompare): there is no #coerce to call, and nothing to ask first - respond_to?
        /// and method_missing are the library ones, on the class and on any singleton class of an instance.
        /// </summary>
        private bool NoCoerce(RubyClass/*!*/ cls) {
            return IsPlainLibraryMethod(cls, "respond_to?") && IsPlainLibraryMethod(cls, "method_missing")
                && HasPlainInstances(cls, "coerce") && !cls.ResolveMethod("coerce", VisibilityContext.AllVisible).Found;
        }

        /// <summary>The kinds (JitRuntime.CaseKind) of subject CaseIntRange answers false for, as a mask.</summary>
        private int NoCoerceKinds() {
            int mask = 0;
            foreach (int k in new[] { JitRuntime.KindNil, JitRuntime.KindTrue, JitRuntime.KindFalse, JitRuntime.KindSymbol,
                JitRuntime.KindString, JitRuntime.KindArray, JitRuntime.KindHash }) {
                if (NoCoerce(KindClass(k))) { mask |= 1 << k; }
            }
            return mask;
        }

        /// <summary>
        /// `(b..) === v' and `(..e) === v' / `(...e) === v' with an Integer literal bound: r_cover_p asks
        /// only `b &lt;=&gt; v' of an endless range and only `v &lt;=&gt; e' of a beginless one. The second
        /// is the subject's own &lt;=&gt;, so of a beginless range only an Integer or a Float is answered
        /// here and any other subject deopts; an endless one is false for what Integer#&lt;=&gt; cannot
        /// coerce, as a range with both ends is (EmitRangeTest).
        /// </summary>
        private MSA.Expression/*!*/ EmitOpenRangeTest(RangeExpression/*!*/ range, CaseSubject/*!*/ subject, bool endless) {
            int bound = RangeBound(endless ? range.Begin : range.End);
            bool exclusive = range.IsExclusive;
            if (!IsBuiltinMethod(_context.GetClass(typeof(IronRuby.Builtins.Range)), "===")) { throw Bail("Range#=== is not the built-in one"); }
            RequireBuiltin(JT.Int, "<=>");
            bool floats = IsBuiltinMethod(KindClass(JitRuntime.KindFloat), "<=>");

            var v = subject.Value;
            switch (subject.Type) {
                case JT.Int:
                case JT.Lng:
                    return BeyondBound(v, Ast.Constant(bound), endless, exclusive);
                case JT.Dbl:
                    if (!floats) { throw Bail("Float#<=> is not the built-in one"); }
                    return BeyondBound(v, Ast.Constant((double)bound), endless, exclusive);
                case JT.Obj:
                    _canDeopt = true;
                    return Ast.Condition(
                        Ast.TypeIs(v, typeof(int)),
                        BeyondBound(Ast.Unbox(v, typeof(int)), Ast.Constant(bound), endless, exclusive),
                        Ast.Call(JitRuntime.M("CaseOpenIntRange"), v, Ast.Constant(bound), Ast.Constant(endless), Ast.Constant(exclusive),
                            Ast.Constant(floats), Ast.Constant(endless ? NoCoerceKinds() : 0))
                    );
                default:
                    throw Bail("when of a Range on a " + subject.Type);
            }
        }

        /// <summary>`bound &lt;= v' for an endless range, `v &lt;= bound' or `v &lt; bound' for a beginless one.</summary>
        private static MSA.Expression/*!*/ BeyondBound(MSA.Expression/*!*/ v, MSA.Expression/*!*/ bound, bool endless, bool exclusive) {
            if (v.Type != bound.Type) {
                bound = Ast.Convert(bound, v.Type);
            }
            return endless ? Ast.LessThanOrEqual(bound, v) : exclusive ? Ast.LessThan(v, bound) : Ast.LessThanOrEqual(v, bound);
        }

        /// <summary>A bound of a when's range: an Integer literal, or a constant holding an Int32.</summary>
        private int RangeBound(RExpr/*!*/ bound) {
            var literal = bound as Literal;
            if (literal != null && literal.Value is int) { return (int)literal.Value; }
            var constant = bound as ConstantVariable;
            if (constant != null) {
                object value = ResolveConstant(constant);
                if (value is int) { return (int)value; }
            }
            throw Bail("when of a range whose bounds are not Integers");
        }

        private static MSA.Expression/*!*/ InRange(MSA.Expression/*!*/ v, MSA.Expression/*!*/ b, MSA.Expression/*!*/ e, bool exclusive) {
            if (v.Type != b.Type) {
                b = Ast.Convert(b, v.Type);
                e = Ast.Convert(e, v.Type);
            }
            return Ast.AndAlso(Ast.LessThanOrEqual(b, v), exclusive ? Ast.LessThan(v, e) : Ast.LessThanOrEqual(v, e));
        }

        // ---- samples of the objects a loop loads into its locals ------------------------------

        // By Key: an element of the Array a local of an outlined loop is assigned from (NoteLoopSample).
        private Dictionary<string, object> _loopSamples;

        /// <summary>
        /// `b = a[j]' or `b = @a[j]' in an outlined loop, a an Array whose elements, sampled, are all
        /// objects of one class: one of them is what b holds, as a profile. A block's own local is fresh
        /// on every call, so its tuple slot says nothing when the loop is compiled, and an attr read of b
        /// (EmitCall) needs to know what reader it is. Only a profile: ReadSelfAttr checks the class of
        /// every receiver it reads from and deopts on another.
        /// </summary>
        private void NoteLoopSample(LocalVariable/*!*/ target, RExpr/*!*/ right) {
            if (_loop == null || _peekLocal == null) { return; }
            var read = right as MethodCall;
            if (read == null || read.MethodName != "[]" || read.Block != null || read.Arguments == null ||
                read.Arguments.Expressions.Length != 1) { return; }
            RubyArray array = null;
            var local = read.Target as LocalVariable;
            var ivar = read.Target as InstanceVariable;
            if (local != null) {
                var peek = _peekLocal(local);
                array = peek.HasValue ? peek.Value.Value as RubyArray : null;
            } else if (ivar != null && _hints != null && _hints.LoopSelf != null) {
                object value;
                if (_context.TryGetInstanceVariable(_hints.LoopSelf, ivar.Name, out value)) { array = value as RubyArray; }
            }
            if (array == null || array.Count == 0) { return; }
            const int Samples = 16;
            int step = Math.Max(1, array.Count / Samples);
            object first = array[0];
            if (!(first is RubyObject)) { return; }
            RubyClass cls = ((RubyObject)first).ImmediateClass;
            for (int i = step; i < array.Count; i += step) {
                var element = array[i] as RubyObject;
                if (element == null || element.ImmediateClass != cls) { return; }
            }
            if (_loopSamples == null) { _loopSamples = new Dictionary<string, object>(); }
            _loopSamples[Key(target)] = first;
        }

        /// <summary>
        /// Attribute reads and writes may go through a local the loop assigns: only in a core iterator's
        /// loop, whose entry allocates nothing (BlockLoopSite.Run reuses its arguments; ReceiverHints.LongRuns).
        /// </summary>
        private bool WritesReceivers {
            get { return _hints != null && _hints.LongRuns; }
        }

        private object LoopSample(LocalVariable/*!*/ local) {
            object sample;
            return (_loopSamples != null && _loopSamples.TryGetValue(Key(local), out sample)) ? sample : null;
        }

        // ---- Math.sqrt ----------------------------------------------------------------------

        /// <summary>`Math.sqrt(x)' or `::Math.sqrt(x)', x no splat: the shape EmitMathSqrt takes.</summary>
        internal static bool IsMathSqrt(MethodCall/*!*/ node) {
            var constant = node.Target as ConstantVariable;
            return node.MethodName == "sqrt" && node.Block == null && constant != null && constant.Name == "Math" && constant.Qualifier == null &&
                node.Arguments != null && node.Arguments.Expressions.Length == 1 && !(node.Arguments.Expressions[0] is SplattedArgument);
        }

        /// <summary>
        /// `Math.sqrt(x)' on an Integer or a Float: the square root, with no call. Only while the
        /// constant resolves to a module whose public singleton `sqrt' is RubyMath.Sqrt, the library
        /// method, under the refinements active here: the constant is folded under the constant version
        /// guard and the method checked now and kept by the global method version guard, as the
        /// operators are (RequireBuiltin). An object argument is speculated to be a number, and a
        /// negative one deopts (JitRuntime.MathSqrt), so the generic call raises what it raises.
        /// </summary>
        private MSA.Expression/*!*/ EmitMathSqrt(MethodCall/*!*/ node, out JT type) {
            var math = ResolveConstant((ConstantVariable)node.Target) as RubyModule;
            if (math == null) { throw Bail("Math is not a module"); }
            RubyClass singleton = math.GetOrCreateSingletonClass();
            if (!IsPublicBuiltin(singleton, "sqrt")) { throw Bail("Math.sqrt is not the built-in one"); }
            var resolved = singleton.ResolveMethod("sqrt", VisibilityContext.AllVisible, _refinements);
            foreach (var member in ((RubyLibraryMethodInfo)resolved.Info).GetMembers()) {
                if (member.DeclaringType == null || member.DeclaringType.FullName != "IronRuby.Builtins.RubyMath") {
                    throw Bail("Math.sqrt is not the built-in one");
                }
            }

            RExpr argument = node.Arguments.Expressions[0];
            JT at;
            var a = Emit(argument, out at);
            a = NumericIVar(argument, a, ref at);
            if (at == JT.Obj) {
                RequireNumericObservation(argument, "sqrt");
                a = Ast.Call(JitRuntime.M("SpeculateDouble"), a);
            } else if (IsNumeric(at)) {
                a = Coerce(a, at, JT.Dbl);
            } else {
                throw Bail("Math.sqrt of a " + at);
            }
            _canDeopt = true;
            type = JT.Dbl;
            return Ast.Call(JitRuntime.M("MathSqrt"), a);
        }

        // ---- numbers out of objects ---------------------------------------------------------

        /// <summary>
        /// `a[i] + 1', `s += h[k]', `x < v': one operand an object - an element, an object local - the
        /// other a number. The object is speculated to be an Integer, or next to a Float an Integer or
        /// a Float (both of which Float arithmetic treats alike), and the value that is not deopts. One
        /// the profile has only ever seen as something else (a String parameter, say) is not tried.
        /// </summary>
        private MSA.Expression/*!*/ EmitSpeculatedBinary(string/*!*/ op, MSA.Expression/*!*/ l, JT lt, RExpr lnode,
            MSA.Expression/*!*/ r, JT rt, RExpr rnode, out JT type) {
            if (!JitScreen.IsBinaryOperator(op)) { throw Bail("operator " + op + " on " + lt + ", " + rt); }
            bool leftObject = (lt == JT.Obj);
            JT other = leftObject ? rt : lt;
            RExpr objectNode = leftObject ? lnode : rnode;
            if (objectNode != null) {
                RequireNumericObservation(objectNode, op);
            }
            MSA.Expression number;
            JT numberType;
            if (other == JT.Dbl && IsComparison(op)) {
                // An Integer object compares with the Float exactly (EmitIntegerFloatCompare), so it
                // is not made a double first: JitRuntime.CompareNumberDouble orders either kind.
                if (leftObject) { RequireBuiltin(JT.Int, op); }
                RequireBuiltin(JT.Dbl, op);
                _canDeopt = true;
                if (leftObject) {
                    return OrderTest(op, Ast.Call(JitRuntime.M("CompareNumberDouble"), l, r), out type);
                }
                // the Float is evaluated first, as Ruby evaluates the receiver first
                var receiver = Ast.Variable(typeof(double), "#float");
                var test = OrderTest(Mirror(op), Ast.Call(JitRuntime.M("CompareNumberDouble"), r, receiver), out type);
                return Ast.Block(typeof(bool), new[] { receiver }, Ast.Assign(receiver, l), test);
            }
            if (other == JT.Dbl) {
                // the receiver may be either: Integer#op(Float) and Float#op both have to be the library ones
                if (leftObject) { RequireBuiltin(JT.Int, op); }
                number = GuardIVarRead("SpeculateDouble", leftObject ? l : r);
                numberType = JT.Dbl;
            } else {
                number = Ast.Call(JitRuntime.M("SpeculateLong"), leftObject ? l : r);
                numberType = JT.Lng;
            }
            _canDeopt = true;
            return leftObject
                ? EmitBinary(op, number, numberType, r, rt, out type)
                : EmitBinary(op, l, lt, number, numberType, out type);
        }

        /// <summary>
        /// `a[i]' in an outlined loop, a a local holding an Array whose elements, sampled, are all Integers:
        /// worth speculating to be an Integer even next to another object (a deopt tells otherwise).
        /// </summary>
        private bool HoldsIntegerElements(RExpr/*!*/ operand) {
            var read = operand as MethodCall;
            if (read == null || read.MethodName != "[]" || read.Block != null || read.Arguments == null ||
                read.Arguments.Expressions.Length != 1 || !(read.Target is LocalVariable) || _loop == null || _peekLocal == null) {
                return false;
            }
            var peek = _peekLocal((LocalVariable)read.Target);
            var array = peek.HasValue ? peek.Value.Value as RubyArray : null;
            if (array == null || array.Count == 0) { return false; }
            const int Samples = 16;
            int step = Math.Max(1, array.Count / Samples);
            for (int i = 0; i < array.Count; i += step) {
                object element = array[i];
                if (!(element is int) && !(element is long)) { return false; }
            }
            return true;
        }

        /// <summary>An operand the profile has only ever seen as something other than a number is not speculated to be one.</summary>
        private void RequireNumericObservation(RExpr/*!*/ operand, string/*!*/ op) {
            Type t = ObservedType(operand);
            if (t != null && t != MixedTypes && t != typeof(int) && t != typeof(long) && t != typeof(double)) {
                throw Bail("operator " + op + " on a " + ((t == typeof(void)) ? "nil" : t.Name));
            }
        }

        // ---- Array#[], Hash#[], #key?, #fetch, #[]= ------------------------------------------

        /// <summary>
        /// Instances of the CLR-backed class answer its own methods of this name: no singleton class
        /// of one of them (or a module it includes) has defined one, nor method_missing, and none has
        /// been given a Ruby subclass of the class as its class. The same test the binder makes before
        /// a rule may test only an object's CLR type (RubyCallAction.HasPlainClrTypeTest).
        /// </summary>
        private bool HasPlainInstances(RubyClass/*!*/ cls, string/*!*/ name) {
            using (_context.ClassHierarchyLocker()) {
                if (cls.HasAdoptedInstances) { return false; }
                var singletonMethods = cls.ClrSingletonMethods;
                return singletonMethods == null || !singletonMethods.ContainsKey(name) && !singletonMethods.ContainsKey("method_missing");
            }
        }

        private bool IsPlainLibraryMethod(RubyClass/*!*/ cls, string/*!*/ name) {
            return IsBuiltinMethod(cls, name) && HasPlainInstances(cls, name);
        }

        /// <summary>What the profile saw a method's arguments and self be (JitStub), or an outlined loop's self.</summary>
        internal sealed class ReceiverHints {
            internal Type[] Parameters;
            internal Type Self;
            // Set by the compiler: a call it could have inlined is of a method still being profiled (JitStub.InlinableBody).
            internal bool CalleeNotReady;
            // A method's receiver when it turned hot, whose instance variables are a type profile
            // (JitCompiler.NumericIVar); null for a loop, which has its live self at hand anyway.
            internal object SelfSample;
            // The same call's positional arguments (JitCompiler.TrySample).
            internal object[] ArgSamples;
            // The Ruby classes each positional argument has had, one or two; null for none, more, or another kind.
            internal RubyClass[][] ArgClasses;
            // An outlined loop's self as it is when the loop turns hot (JitCompiler.NoteLoopSample).
            internal object LoopSelf;
            // The loop is a core iterator's, whose entry allocates nothing (BlockLoopSite.Run), however short its run.
            internal bool LongRuns;
            // -X:JITResume: the body may fall back to an attribute operation's call after its first effect (JitResume.cs).
            internal JitResumeInfo Resume;
            // IR_JIT_RESUME_INTERP: the resume points of the generic body, which a body that resumes hands the rest of a call to.
            internal ResumeTable InterpTable;
        }

        /// <summary>The CLR type a ReceiverHints entry has once two different ones were seen.</summary>
        internal static readonly Type/*!*/ MixedTypes = typeof(ReceiverHints);

        private ReceiverHints _hints;

        /// <summary>
        /// The CLR type the profile saw the receiver of an Array/Hash intrinsic be - a parameter of a
        /// method, self, a local of an outlined loop as it is now - typeof(void) for nil; null or
        /// MixedTypes if there is no single one. Only a hint: a receiver that turns out to be anything
        /// else is the helper's business.
        /// </summary>
        private Type ObservedType(RExpr/*!*/ receiver) {
            if (receiver is SelfReference) {
                return (_hints != null) ? _hints.Self : null;
            }
            var ivar = receiver as InstanceVariable;
            if (ivar != null) {
                // what the receiver that turned the method hot holds there: a profile, not a promise
                object sample = (_hints != null) ? _hints.SelfSample : null;
                object value;
                if (sample == null || !_context.TryGetInstanceVariable(sample, ivar.Name, out value)) { return null; }
                if (IsFalsy(value) && IsTruthGuarded(ivar.Name)) { return null; }
                return (value == null) ? typeof(void) : value.GetType();
            }
            var constant = receiver as ConstantVariable;
            if (constant != null) {
                // the value the constant has now, which the constant version guard keeps (EmitConstant)
                object value = ResolveConstant(constant);
                return (value == null) ? typeof(void) : value.GetType();
            }
            var local = receiver as LocalVariable;
            if (local == null) { return null; }
            if (_loop != null) {
                if (_peekLocal == null) { return null; }
                var peek = _peekLocal(local);
                if (!peek.HasValue) { return null; }
                object value = peek.Value.Value;
                if (IsFalsy(value) && IsTruthGuarded(TruthGuardKey(local))) { return null; }
                return (value == null) ? typeof(void) : value.GetType();
            }
            if (_hints == null || _hints.Parameters == null || local.DefinitionLexicalDepth != _scopeDepth) { return null; }
            int i = Array.IndexOf(_paramNames, local.Name);
            Type observed = (i >= 0 && i < _hints.Parameters.Length) ? _hints.Parameters[i] : null;
            if (observed == typeof(void) && IsTruthGuarded(TruthGuardKey(local))) { return null; }
            return observed;
        }

        // ---- the truth of a variable as a branch's whole condition ---------------------------
        // `if @storage; @storage = Array.new(@storage.size); end' (som.rb's Vector#remove_all) on a fresh
        // Vector, whose @storage is nil: the profile saw nil, and RequireCollectionReceiver refused `size on a
        // nil' - but inside the branch the variable's own truth selects, a nil (or false) the profile saw says
        // only that the branch was not taken then, nothing of what the variable holds there. So ObservedType
        // answers "unknown" for it. That cannot change what a body computes: ObservedType is a hint, and a
        // receiver that turns out to be anything else is the helper's business (it deopts). Only a plain
        // instance variable or local read as the whole condition (if, elsif, ?:, unless ... else, &&).

        // the keys (TruthGuardKey) of the variables whose truth selected the branch being emitted
        private List<string> _truthGuards;

        /// <summary>The key of a condition that is a plain variable read, or null.</summary>
        private static string TruthGuardKey(RExpr/*!*/ condition) {
            var ivar = condition as InstanceVariable;
            if (ivar != null) { return ivar.Name; }
            var local = condition as LocalVariable;
            if (local != null) { return local.Name + "#" + local.DefinitionLexicalDepth; }
            return null;
        }

        private static bool IsFalsy(object value) {
            return value == null || value is bool && !(bool)value;
        }

        private bool IsTruthGuarded(string/*!*/ key) {
            return _truthGuards != null && _truthGuards.Contains(key);
        }

        /// <summary>Enters the branch the truth of <paramref name="condition"/> selects; the count to pass to PopTruthGuard.</summary>
        private int PushTruthGuard(RExpr/*!*/ condition) {
            int mark = (_truthGuards == null) ? 0 : _truthGuards.Count;
            string key = TruthGuardKey(condition);
            if (key != null) {
                if (_truthGuards == null) { _truthGuards = new List<string>(); }
                _truthGuards.Add(key);
            }
            return mark;
        }

        private void PopTruthGuard(int mark) {
            if (_truthGuards != null && _truthGuards.Count > mark) { _truthGuards.RemoveRange(mark, _truthGuards.Count - mark); }
        }

        /// <summary>
        /// An intrinsic whose receiver has only ever been something it would deopt on - a String's
        /// size, a user object's [] - is not worth compiling: the generic code makes the call.
        /// </summary>
        private void RequireCollectionReceiver(RExpr/*!*/ receiver, bool arrays, bool hashes, string/*!*/ what) {
            Type t = ObservedType(receiver);
            if (t == null || t == MixedTypes || (arrays && t == typeof(RubyArray)) || (hashes && t == typeof(Hash))) { return; }
            throw Bail(what + " on a " + ((t == typeof(void)) ? "nil" : t.Name));
        }

        private RubyClass/*!*/ ArrayClass { get { return _context.GetClass(typeof(RubyArray)); } }
        private RubyClass/*!*/ HashClass { get { return _context.GetClass(typeof(Hash)); } }

        private bool _keyLookupChecked;

        /// <summary>
        /// A key the helpers find without calling Ruby is compared by Integer#eql?, Symbol#eql? or
        /// String#eql? where the comparer would dispatch: those must be the library methods. The
        /// comparer dispatches eql? on the key being looked up, and a String (unlike an Integer or
        /// a Symbol) can have a singleton eql? of its own, which the helpers do not look for: once
        /// any String has had one, none is looked up without dispatching.
        /// </summary>
        private bool KeyLookupIsPlain() {
            if (_keyLookupChecked) { return true; }
            if (!IsBuiltinMethod(KindClass(JitRuntime.KindFixnum), "eql?") || !IsBuiltinMethod(KindClass(JitRuntime.KindSymbol), "eql?")
                || !IsPlainLibraryMethod(KindClass(JitRuntime.KindString), "eql?")) {
                return false;
            }
            _keyLookupChecked = true;
            return true;
        }

        /// <summary>
        /// For which of Array and Hash the helper may stand in for `name' (and, for a Hash, also for
        /// the other methods listed): the flags the helpers take. Bails if for neither.
        /// </summary>
        private void RequireElementMethod(string/*!*/ name, string hashToo, out bool arrays, out bool hashes) {
            // `name' is called with an explicit receiver, so it has to be public; `hashToo' is Hash#[]'s own call
            arrays = IsPlainLibraryMethod(ArrayClass, name) && IsPublic(ArrayClass, name);
            hashes = IsPlainLibraryMethod(HashClass, name) && IsPublic(HashClass, name)
                && (hashToo == null || IsPlainLibraryMethod(HashClass, hashToo)) && KeyLookupIsPlain();
            if (!arrays && !hashes) { throw Bail(name + " is not the built-in one"); }
        }

        /// <summary>`recv[index]': Array#[] or Hash#[] (and Hash#default, which a miss answers), decided by the helper at run time.</summary>
        private MSA.Expression/*!*/ EmitIndexRead(RExpr/*!*/ receiver, MSA.Expression/*!*/ recv, JT recvType, MSA.Expression/*!*/ index, JT indexType,
            out JT type) {
            if (recvType != JT.Obj) { throw Bail("[] on a " + recvType); }
            string helper;
            switch (indexType) {
                case JT.Int: helper = "IndexInt"; break;
                case JT.Lng: helper = "IndexLong"; break;
                case JT.Obj: helper = "IndexObj"; break;
                default: throw Bail("[] with a " + indexType + " index");
            }
            if (indexType != JT.Obj && ObservedType(receiver) == typeof(MutableString)) {
                // `@input[@index]' on a receiver the profile saw hold a String (Json's `read'): String#[] with an
                // Integer (JitRuntime.StringIndex); a receiver that is not a plain String deopts.
                var stringClass = KindClass(JitRuntime.KindString);
                if (!IsPlainLibraryMethod(stringClass, "[]") || !IsPublic(stringClass, "[]")) {
                    throw Bail("String#[] is not the built-in one");
                }
                _canDeopt = true;
                type = JT.Obj;
                return Ast.Call(JitRuntime.M("StringIndex"), recv, Ast.Convert(index, typeof(long)));
            }
            bool arrays, hashes;
            if (!IsPlainLibraryMethod(ArrayClass, "[]") && IsArrayIndexCheckedPerReceiver()) {
                // some Array has a singleton `[]' or method_missing (CSV's NO_QUOTED_FIELDS): this one is asked (IndexIntChecked)
                hashes = IsPlainLibraryMethod(HashClass, "[]") && IsPublic(HashClass, "[]") && IsPlainLibraryMethod(HashClass, "default")
                    && KeyLookupIsPlain();
                RequireCollectionReceiver(receiver, true, hashes, "[]");
                _canDeopt = true;
                type = JT.Obj;
                return Ast.Call(JitRuntime.M(helper + "Checked"), Ast.Constant(_context), recv, index, Ast.Constant(hashes));
            }
            RequireElementMethod("[]", "default", out arrays, out hashes);
            RequireCollectionReceiver(receiver, arrays, hashes, "[]");
            _canDeopt = true;
            type = JT.Obj;
            return Ast.Call(JitRuntime.M(helper), recv, index, Ast.Constant(arrays), Ast.Constant(hashes));
        }

        /// <summary>
        /// Array#[] is the public library method and no Array is adopted by a Ruby class, but some Array has had a singleton
        /// `[]' or method_missing, so the class no longer answers for its instances (HasPlainInstances): each receiver is
        /// asked whether it has a singleton class, as the generic call site asks it (RubyOps.IsClrNonSingletonRuleValid).
        /// A singleton defined later moves Array's method version, which a body compiled before it checks at its entry.
        /// </summary>
        private bool IsArrayIndexCheckedPerReceiver() {
            var array = ArrayClass;
            if (!IsBuiltinMethod(array, "[]") || !IsPublic(array, "[]")) { return false; }
            using (_context.ClassHierarchyLocker()) {
                return !array.HasAdoptedInstances;
            }
        }

        internal static bool IsHashQuery(string/*!*/ name, int argc) {
            switch (name) {
                case "key?":
                case "has_key?":
                    return argc == 1;
                case "fetch":
                    return argc == 1 || argc == 2;
                case "size":
                case "length":
                case "empty?":
                    return argc == 0;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Hash#fetch is the library method (IDictionaryOps.Fetch), which looks the key up in the table
        /// itself: for fetch(k) the value or a KeyError, for fetch(k, d) the value or d.
        /// </summary>
        private bool IsLibraryHashFetch() {
            var hash = HashClass;
            if (!IsPlainLibraryMethod(hash, "fetch")) {
                return false;
            }
            var resolved = hash.ResolveMethod("fetch", VisibilityContext.AllVisible, _refinements);
            var library = resolved.Found ? resolved.Info as RubyLibraryMethodInfo : null;
            if (library == null) { return false; }
            foreach (var member in library.GetMembers()) {
                if (member.Name != "Fetch" || member.DeclaringType == null || member.DeclaringType.FullName != "IronRuby.Builtins.IDictionaryOps") {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// `h.key?(k)', `h.has_key?(k)' on an exact Hash, and `x.fetch(k)', `x.fetch(k, default)',
        /// `x.size', `x.length', `x.empty?' on an exact Array or Hash.
        /// </summary>
        private MSA.Expression/*!*/ EmitHashQuery(MethodCall/*!*/ node, out JT type) {
            var query = EmitHashQueryOperands(node, out type);
            // The helper checks its receiver and its key, and deopts, after the arguments have been evaluated:
            // `h.fetch(k, @n += 1)' has written @n by then. Said again here, the deopt is seen to follow whatever
            // effect an argument had (_deoptAfterEffect), and such a body is declined.
            _canDeopt = true;
            return query;
        }

        private MSA.Expression/*!*/ EmitHashQueryOperands(MethodCall/*!*/ node, out JT type) {
            var args = (node.Arguments != null) ? node.Arguments.Expressions : new RExpr[0];
            foreach (var arg in args) {
                if (arg is SplattedArgument) { throw Bail(node.MethodName + " with a splat"); }
            }
            JT recvType;
            var recv = Emit(node.Target, out recvType);
            if (recvType != JT.Obj) { throw Bail(node.MethodName + " on a " + recvType); }
            _canDeopt = true;

            string name = node.MethodName;
            if (args.Length == 0) {
                if (ObservedType(node.Target) == typeof(MutableString) && (name != "empty?" || ObjectOps)) {
                    // `s.size', `s.length' on a parameter or instance variable the profile saw hold a String
                    // (Json's `s.size', `@input.length'): String#length, the characters in the String's
                    // encoding (JitRuntime.StringLength); a receiver that is not a plain String deopts.
                    var stringClass = KindClass(JitRuntime.KindString);
                    if (!IsPlainLibraryMethod(stringClass, name) || !IsPublic(stringClass, name)) {
                        throw Bail("String#" + name + " is not the built-in one");
                    }
                    if (name == "empty?") {
                        // String#empty? (URI::Generic#set_port's `v.empty?'): no characters (JitRuntime.StringEmpty)
                        type = JT.Bool;
                        return Ast.Call(JitRuntime.M("StringEmpty"), recv);
                    }
                    type = JT.Int;
                    return Ast.Call(JitRuntime.M("StringLength"), recv);
                }
                bool arrays, hashes;
                RequireElementMethod(name, null, out arrays, out hashes);
                RequireCollectionReceiver(node.Target, arrays, hashes, name);
                if (name == "empty?") {
                    type = JT.Bool;
                    var stringClass = KindClass(JitRuntime.KindString);
                    if (ObjectOps && ObservedType(node.Target) == MixedTypes && IsPlainLibraryMethod(stringClass, name) && IsPublic(stringClass, name)) {
                        // a receiver the profile saw hold several types (a String, nil and an Integer in turn): a String
                        // answers as StringEmpty does, an Array or a Hash as IsEmpty does (JitRuntime.IsEmptyOrString)
                        return Ast.Call(JitRuntime.M("IsEmptyOrString"), recv, Ast.Constant(arrays), Ast.Constant(hashes));
                    }
                    return Ast.Call(JitRuntime.M("IsEmpty"), recv, Ast.Constant(arrays), Ast.Constant(hashes));
                }
                type = JT.Int;
                return Ast.Call(JitRuntime.M("SizeOf"), recv, Ast.Constant(arrays), Ast.Constant(hashes));
            }

            JT keyType;
            var key = Emit(args[0], out keyType);
            if (keyType == JT.Never || keyType == JT.None) { throw Bail(name + " of a value that jumps away"); }
            if (name == "fetch") {
                // Array#fetch (the library method) as well as Hash#fetch: `@list.fetch(i)' on a receiver
                // the profile cannot see would otherwise deopt on every call
                bool fetchArrays = IsPlainLibraryMethod(ArrayClass, "fetch") && IsPublic(ArrayClass, "fetch");
                bool fetchHashes = IsLibraryHashFetch() && IsPublic(HashClass, "fetch") && KeyLookupIsPlain();
                if (!fetchArrays && !fetchHashes) { throw Bail("fetch is neither Array's nor Hash's library method"); }
                RequireCollectionReceiver(node.Target, fetchArrays, fetchHashes, name);
                type = JT.Obj;
                bool intKey = (keyType == JT.Int);
                var fetchKey = intKey ? key : Coerce(key, keyType, JT.Obj);
                if (args.Length == 1) {
                    return Ast.Call(JitRuntime.M(intKey ? "FetchInt" : "FetchObj"), recv, fetchKey,
                        Ast.Constant(fetchArrays), Ast.Constant(fetchHashes));
                }
                // the arguments are evaluated before the call, the default included
                JT defaultType;
                var defaultValue = Emit(args[1], out defaultType);
                if (defaultType == JT.Never || defaultType == JT.None) { throw Bail("fetch of a default that jumps away"); }
                return Ast.Call(JitRuntime.M(intKey ? "FetchIntDefault" : "FetchObjDefault"), recv, fetchKey,
                    Coerce(defaultValue, defaultType, JT.Obj), Ast.Constant(fetchArrays), Ast.Constant(fetchHashes));
            }
            if (!IsPlainLibraryMethod(HashClass, name) || !IsPublic(HashClass, name) || !KeyLookupIsPlain()) {
                throw Bail(name + " is not the built-in one");
            }
            RequireCollectionReceiver(node.Target, false, true, name);

            type = JT.Bool;
            return (keyType == JT.Int)
                ? Ast.Call(JitRuntime.M("HashKeyInt"), recv, key)
                : Ast.Call(JitRuntime.M("HashKeyObj"), recv, Coerce(key, keyType, JT.Obj));
        }

        /// <summary>
        /// `recv[index] = v' and `recv[index] op= v' on an exact Array (an index in range) or an exact
        /// Hash that is not frozen, by the helper, which logs what it replaces (JitUndoLog). Ruby's
        /// order: the receiver, the index, (the element,) the value, the store; the expression's value
        /// is the value stored. An element read as an operand of op is speculated to be an Integer, or
        /// next to a Float an Integer or a Float.
        /// </summary>
        // ---- the store a method ends with -------------------------------------------------
        // An element store is logged so that a deopt after it can take it back before the generic
        // body runs the method again; each helper deopts only before it stores. The store that is the
        // method body's last statement has nothing after it that could deopt, so it needs no log - and
        // a method whose only store it is needs none at all, which saves its entry taking the thread's
        // log and marking and releasing it on every call. Not in a loop, whose iteration is re-run, nor
        // in a body that calls itself (see TryCompile), which a deopt of the caller re-runs.

        private bool _noUnloggedWrites;
        private bool _unloggedWrite;

        // ---- stores before the last one ------------------------------------------------------
        // `t = a[i]; a[i] = a[j]; a[j] = t': the first store is logged only so that the second one's deopt
        // could take it back. A top-level store of a method body with no loop goes unlogged instead when
        // nothing emitted after it can deopt, and the store the body ends with then never deopts: what it
        // cannot do itself it hands to an ordinary call of []= (JitRuntime.IndexStoreIntOrCall). Anything
        // after it that may deopt compiles the method again with the store logged (TryCompile).

        private bool _noUnloggedEarlyWrites;
        // An unlogged store has been emitted that is not the body's last statement.
        private bool _unloggedStoreBefore;
        private bool _deoptAfterUnloggedStore;

        private bool IsEarlyTopStatement(RExpr/*!*/ node) {
            if (_loop != null || _ast == null || _noUnloggedWrites || _noUnloggedEarlyWrites || !_refinements.IsEmpty) { return false; }
            var statements = MethodStatements;
            if (statements == null || statements.Count == 0 || statements.Last == node) { return false; }
            var receiver = LastStoreReceiver();
            if (receiver == null) { return false; }
            // From this store to the last one, nothing may run Ruby code (which could assign the last store's
            // receiver) or assign the receiver itself: its value read here is then the value the last store meets.
            bool found = false;
            foreach (var statement in statements) {
                if (statement == node) { found = true; }
                if (found && !IsPureForLastStore(statement, receiver)) { return false; }
            }
            return found;
        }

        // The receiver of the store the body ends with - `@v[j] = x' or `a[j] = x', a an untyped local - or null.
        private RExpr LastStoreReceiver() {
            var statements = MethodStatements;
            var assign = (statements != null && statements.Count > 0) ? statements.Last as SimpleAssignmentExpression : null;
            var element = (assign != null && assign.Operation == null) ? assign.Left as ArrayItemAccess : null;
            if (element == null || element.Block != null || element.Arguments.Expressions.Length != 1 ||
                element.Arguments.Expressions[0] is SplattedArgument) {
                return null;
            }
            return (element.Array is InstanceVariable || element.Array is LocalVariable) ? element.Array : null;
        }

        // Locals, instance variables, literals, element reads (`x[i]') and stores and local assignments made of them:
        // the element helpers either do their work without calling Ruby or deopt.
        private static bool IsPureForLastStore(RExpr node, RExpr/*!*/ receiver) {
            if (node is LocalVariable || node is InstanceVariable || node is Literal) { return true; }
            var element = node as ArrayItemAccess;
            if (element != null) {
                var args = element.Arguments.Expressions;
                return element.Block == null && args.Length == 1 && !(args[0] is SplattedArgument)
                    && IsPureForLastStore(element.Array, receiver) && IsPureForLastStore(args[0], receiver);
            }
            var call = node as MethodCall;
            if (call != null) {
                // `x[i]': EmitIndexRead's helper, or a builtin's on numbers
                var args = (call.Arguments != null) ? call.Arguments.Expressions : null;
                return call.MethodName == "[]" && call.Target != null && call.Block == null && args != null && args.Length == 1
                    && !(args[0] is SplattedArgument) && IsPureForLastStore(call.Target, receiver) && IsPureForLastStore(args[0], receiver);
            }
            var assign = node as SimpleAssignmentExpression;
            if (assign != null && assign.Operation == null) {
                var local = assign.Left as LocalVariable;
                if (local != null) {
                    var receiverLocal = receiver as LocalVariable;
                    return (receiverLocal == null || receiverLocal.Name != local.Name) && IsPureForLastStore(assign.Right, receiver);
                }
                return assign.Left is ArrayItemAccess && IsPureForLastStore(assign.Left, receiver) && IsPureForLastStore(assign.Right, receiver);
            }
            return false;
        }

        // The last store's receiver, read and checked to be a plain Array before the first unlogged store.
        private MSA.ParameterExpression _lastStoreArray;

        private bool IsLastStatement(RExpr/*!*/ node) {
            if (_loop != null || _ast == null || _noUnloggedWrites) { return false; }
            var statements = MethodStatements;
            return statements != null && statements.Count > 0 && statements.Last == node;
        }

        private MSA.Expression/*!*/ EmitIndexWrite(ArrayItemAccess/*!*/ element, string op, RExpr/*!*/ right, bool last, bool early, out JT type) {
            var args = element.Arguments.Expressions;
            if (element.Block != null || args.Length != 1 || args[0] is SplattedArgument) { throw Bail("[]= with " + args.Length + " arguments"); }
            if (op != null && !JitScreen.IsBinaryOperator(op)) { throw Bail("[] " + op + "="); }
            if (ArrayMethodIsPlain(true) && (op == null || ArrayMethodIsPlain(false))) {
                var array = ArrayLocal(element.Array);
                if (array != null) { return EmitArrayLocalWrite(array.Value, args[0], op, right, out type); }
            }
            JT recvType, indexType;
            var recv = Emit(element.Array, out recvType);
            if (recvType != JT.Obj) { throw Bail("[]= on a " + recvType); }
            var index = Emit(args[0], out indexType);
            string suffix;
            switch (indexType) {
                case JT.Int: suffix = "Int"; break;
                case JT.Lng: suffix = "Long"; break;
                case JT.Obj: suffix = "Obj"; break;
                default: throw Bail("[]= with a " + indexType + " index");
            }
            bool arrays, hashes;
            RequireElementMethod("[]=", null, out arrays, out hashes);
            RequireCollectionReceiver(element.Array, arrays, hashes, "[]=");

            var recvTemp = Ast.Variable(typeof(object), "#recv");
            var indexTemp = Ast.Variable(ClrType(indexType), "#index");
            JT valueType;
            MSA.Expression value;
            if (op == null) {
                value = Emit(right, out valueType);
            } else {
                bool readArrays, readHashes;
                RequireElementMethod("[]", "default", out readArrays, out readHashes);
                arrays &= readArrays;
                hashes &= readHashes;
                if (!arrays && !hashes) { throw Bail("[] and []= are not the built-in ones"); }
                MSA.Expression current = Ast.Call(JitRuntime.M("Index" + suffix), recvTemp, indexTemp, Ast.Constant(arrays), Ast.Constant(hashes));
                JT rhsType;
                var rhs = Emit(right, out rhsType);
                JT currentType;
                if (rhsType == JT.Dbl) {
                    // Integer op Float and Float op Float are both Float op Float
                    RequireBuiltin(JT.Int, op);
                    current = Ast.Call(JitRuntime.M("SpeculateDouble"), current);
                    currentType = JT.Dbl;
                } else if (IsInteger(rhsType)) {
                    current = Ast.Call(JitRuntime.M("SpeculateLong"), current);
                    currentType = JT.Lng;
                } else {
                    throw Bail("[] " + op + "= of a " + rhsType);
                }
                value = EmitBinary(op, current, currentType, rhs, rhsType, out valueType);
            }
            if (valueType == JT.Never || valueType == JT.None) { throw Bail("[]= of a value that jumps away"); }
            var valueTemp = Ast.Variable(ClrType(valueType), "#value");
            if (last && _unloggedStoreBefore && _lastStoreArray != null && arrays && op == null && indexType != JT.Lng) {
                // after an unlogged store: no deopt (see IsEarlyTopStatement)
                type = valueType;
                var site = Ast.Constant(new JitRuntime.StoreSite(_context));
                var call = (indexType == JT.Obj)
                    ? Ast.Call(JitRuntime.M("IndexStoreObjOrCall"), site, recvTemp, indexTemp, BoxForStore(valueTemp, valueType), Ast.Constant(arrays))
                    : Ast.Call(JitRuntime.M("IndexStoreIntOrCall"), site, recvTemp, indexTemp, BoxForStore(valueTemp, valueType), Ast.Constant(arrays));
                return Ast.Block(ClrType(valueType), new[] { recvTemp, indexTemp, valueTemp },
                    Ast.Assign(recvTemp, _lastStoreArray),
                    Ast.Assign(indexTemp, index),
                    Ast.Assign(valueTemp, value),
                    call,
                    valueTemp
                );
            }
            _canDeopt = true;
            early &= !last && op == null;
            MSA.Expression hoist = null;
            if (early && _lastStoreArray == null) {
                // The last store's receiver, read now, before anything is written: a plain Array while Array#[]= is
                // the public builtin, or a deopt here. The last store then stores into it, and what its fast path
                // cannot do is a call of []= no scope could see differently (JitRuntime.IndexStoreIntOrCall).
                bool lastArrays, lastHashes;
                RequireElementMethod("[]=", null, out lastArrays, out lastHashes);
                JT lastRecvType = JT.None;
                var lastRecv = lastArrays ? Emit(LastStoreReceiver(), out lastRecvType) : null;
                if (lastRecv == null || lastRecvType != JT.Obj) {
                    early = false;
                } else {
                    _lastStoreArray = Ast.Variable(typeof(RubyArray), "#last-array");
                    _declared[0].Add(_lastStoreArray);
                    hoist = Ast.Assign(_lastStoreArray, Ast.Call(JitRuntime.M("ExactArray"), lastRecv));
                }
            }
            MSA.Expression log;
            if (last || early) {
                _unloggedWrite = true;
                // a body that resumes makes the store in place: it is an effect (no undo log takes it back)
                if (_interp) { _pure = false; }
                log = Ast.Constant(null, typeof(JitUndoLog));
                if (early) { _unloggedStoreBefore = true; }
            } else {
                _hashWrite = true;
                // a body that resumes makes the store in place: it is an effect (no undo log takes it back)
                if (_interp) { _pure = false; }
                if (_undoLog == null) {
                    // in loop mode the entry sets both up; in a method the body reads the log on entry
                    _undoLog = Ast.Variable(typeof(JitUndoLog), "#undo");
                    _undoMark = Ast.Variable(typeof(int), "#undo-mark");
                }
                log = _undoLog;
            }
            type = valueType;
            var store = (indexType == JT.Obj)
                ? Ast.Call(JitRuntime.M("IndexStoreObj"), Ast.Constant(_context), recvTemp, indexTemp, BoxForStore(valueTemp, valueType),
                    Ast.Constant(arrays), Ast.Constant(hashes), log)
                : Ast.Call(JitRuntime.M("IndexStore" + suffix), recvTemp, indexTemp, BoxForStore(valueTemp, valueType),
                    Ast.Constant(arrays), Ast.Constant(hashes), log);
            return Ast.Block(ClrType(valueType), new[] { recvTemp, indexTemp, valueTemp },
                hoist ?? (MSA.Expression)Ast.Empty(),
                Ast.Assign(recvTemp, recv),
                Ast.Assign(indexTemp, index),
                Ast.Assign(valueTemp, value),
                store,
                valueTemp
            );
        }

        /// <summary>
        /// `o.x = v' in an outlined loop, o a local holding an object whose x= is a public attr_writer
        /// (or a method that is one, see JitRuntime.SelfAttrSite.WriterVariable): the store the writer does (JitRuntime.WriteSelfAttr), of o as it is in its tuple slot, as
        /// EmitCall reads `o.x' when x is an attr_reader. The store logs the value it replaces, as an
        /// element store does, so the iteration stays restartable; one the writer would make by
        /// adding the variable or raising deopts before it is made. The value is v.
        /// </summary>
        private MSA.Expression/*!*/ EmitAttributeWrite(AttributeAccess/*!*/ node, string op, RExpr/*!*/ right, SimpleAssignmentExpression assignment,
            out JT type) {
            if (_loop == null) { return EmitMethodAttrWrite(node, op, right, assignment, out type); }
            var receiverLocal = node.Qualifier as LocalVariable;
            if (op != null || node.IsSafeNavigation || receiverLocal == null) {
                throw Bail("attribute assignment " + node.Name);
            }
            return EmitAttributeWrite(receiverLocal, node.Name, right, out type);
        }

        private MSA.Expression/*!*/ EmitAttributeWrite(LocalVariable/*!*/ receiverLocal, string/*!*/ name, RExpr/*!*/ right, out JT type) {
            if (_loop == null || _peekLocal == null || !_refinements.IsEmpty) {
                throw Bail("attribute assignment " + name);
            }
            // A local the loop writes (`b = bodies[j]; b.x = v') is stored through from its object slot,
            // the sample of what it holds taken as for a read of it (EmitCall); WriteSelfAttr checks the
            // class of every receiver anyway.
            MSA.ParameterExpression bound;
            JT boundType;
            bool written = TryLookup(Key(receiverLocal), out bound, out boundType);
            if (written && (boundType != JT.Obj || !WritesReceivers)) { throw Bail("attribute assignment to a typed local"); }
            var peek = _peekLocal(receiverLocal);
            object live = peek.HasValue ? peek.Value.Value : null;
            if (live == null && written) { live = LoopSample(receiverLocal); }
            string variableName = (live is RubyObject)
                ? JitRuntime.SelfAttrSite.WriterVariable(JitRuntime.ClassOf(_context, live), name, true) : null;
            if (variableName == null) { throw Bail("attribute assignment " + name + " that is not an attr_writer"); }

            // the receiver as it is before the value is evaluated, which may assign the local
            var receiver = Ast.Variable(typeof(object), "#receiver");
            JT valueType;
            var value = Emit(right, out valueType);
            if (valueType == JT.Never || valueType == JT.None) { throw Bail("attribute assignment of a value that jumps away"); }
            if (!written) {
                if (_peeked == null) { _peeked = new List<LocalVariable>(); }
                _peeked.Add(receiverLocal);
            }
            var valueTemp = Ast.Variable(ClrType(valueType), "#value");
            _canDeopt = true;
            _hashWrite = true;
            // a body that resumes makes the store in place: it is an effect (no undo log takes it back)
            if (_interp) { _pure = false; }
            if (_undoLog == null) {
                _undoLog = Ast.Variable(typeof(JitUndoLog), "#undo");
                _undoMark = Ast.Variable(typeof(int), "#undo-mark");
            }
            type = valueType;
            return Ast.Block(ClrType(valueType), new[] { receiver, valueTemp },
                Ast.Assign(receiver, Ast.Convert(written ? (MSA.Expression)bound : peek.Value.Key, typeof(object))),
                Ast.Assign(valueTemp, value),
                (valueType == JT.Dbl)
                    // a Float stored raw (RubyInstanceData, "Float locations")
                    ? Ast.Call(JitRuntime.M("WriteSelfAttrDouble"), receiver, valueTemp,
                        Ast.Constant(new JitRuntime.SelfAttrSite(name, variableName, true, true)), _undoLog)
                    : Ast.Call(JitRuntime.M("WriteSelfAttr"), receiver, BoxForStore(valueTemp, valueType),
                        Ast.Constant(new JitRuntime.SelfAttrSite(name, variableName, true, true)), _undoLog),
                valueTemp
            );
        }

        /// <summary>
        /// `o.x op= v' in an outlined loop, o a local: `o.x = o.x op v', the read (EmitCall's attr read),
        /// the operator and the store (EmitAttributeWrite) in the order the generic code makes the calls.
        /// The store logs what it replaces, so a deopt after it still restarts the iteration cleanly.
        /// </summary>
        private MSA.Expression/*!*/ EmitMemberOpAssign(MemberAssignmentExpression/*!*/ node, out JT type) {
            var receiverLocal = node.LeftTarget as LocalVariable;
            string op = node.Operation;
            if (receiverLocal == null || op == "&&" || op == "||" || !JitScreen.IsBinaryOperator(op)) {
                throw Bail("attribute op-assign " + node.MemberName);
            }
            var location = node.Location;
            var value = new MethodCall(new MethodCall(receiverLocal, node.MemberName, null, location), op, new Arguments(node.Right), location);
            return EmitAttributeWrite(receiverLocal, node.MemberName + "=", value, out type);
        }

        // ---- attr_reader / attr_writer calls in a method --------------------------------------

        /// <summary>
        /// What a receiver held in the call that turned the method hot: self, one of self's instance
        /// variables, or a parameter (ReceiverHints). A profile only: the code checks what it relies on.
        /// </summary>
        private bool TrySample(RExpr receiver, out object sample) {
            sample = null;
            if (_hints == null) { return false; }
            if (receiver == null || receiver is SelfReference) {
                sample = _hints.SelfSample;
                return sample != null;
            }
            var ivar = receiver as InstanceVariable;
            if (ivar != null) {
                return _hints.SelfSample != null && _context.TryGetInstanceVariable(_hints.SelfSample, ivar.Name, out sample);
            }
            // `x.parent' as a receiver (IR_JIT_ATTR_CHAINS): what the sampled x's reader variable holds now - a profile,
            // as for a local assigned from such a read (TrySampleOfLocal); the read or write checks the class it meets
            var chained = receiver as MethodCall;
            if (chained != null) {
                if (!AttrChains || !IsAttrChain(chained, 1) || _sampleDepth > 4) { return false; }
                object owner;
                _sampleDepth++;
                try {
                    if (!TrySample(chained.Target, out owner) || !(owner is RubyObject)) { return false; }
                } finally {
                    _sampleDepth--;
                }
                string readerVariable = JitRuntime.SelfAttrSite.ReaderVariable(JitRuntime.ClassOf(_context, owner), chained.MethodName, true);
                return readerVariable != null && _context.TryGetInstanceVariable(owner, readerVariable, out sample);
            }
            var local = receiver as LocalVariable;
            if (local != null && _hints.ArgSamples != null && local.DefinitionLexicalDepth == _scopeDepth) {
                int i = Array.IndexOf(_paramNames, local.Name);
                if (i >= 0 && i < _hints.ArgSamples.Length) {
                    // (a parameter the body assigns is not the argument where it is read: the read checks anyway)
                    sample = _hints.ArgSamples[i];
                    return true;
                }
                if (i < 0) { return TrySampleOfLocal(local, out sample); }
            }
            return false;
        }

        // The right sides of the method's locals that are assigned exactly once (`init = motion.pos_one'), by name,
        // and of the first assignment of those assigned more than once (SingleSourceWalker.FirstSources).
        private Dictionary<string, RExpr> _singleSources, _firstSources;
        private int _sampleDepth;

        /// <summary>
        /// A local the method assigns once, from `p.a' (p something TrySample samples, a a public
        /// attr_reader there), holds what the sampled p's instance variable holds now. A profile, like the
        /// rest of TrySample: an attr read of the local checks the receiver's class and deopts on anything
        /// else, and its value is typed through a guard, so a wrong sample is only a deopt. This is what lets
        /// `init = motion.pos_one; fin.x - init.x' read init.x as a Float.
        /// </summary>
        private bool TrySampleOfLocal(LocalVariable/*!*/ local, out object sample) {
            sample = null;
            if (_ast == null || _ast.Body == null || _sampleDepth > 4) { return false; }
            if (_singleSources == null) {
                var walker = new SingleSourceWalker();
                walker.Walk(_ast.Body);
                _singleSources = walker.Sources();
                _firstSources = walker.FirstSources();
            }
            RExpr source;
            // A local assigned more than once, first from another local - `x_tail = x' before a loop that walks
            // a list with `x_tail = x_tail.next' (List#is_shorter_than, CD's tree_minimum): what that local samples
            // to is as good a profile, and as above an attr read of it checks the class it finds. So is an instance
            // variable of self, `current = @root' before `current = current.left' (CD's RedBlackTree#find_node).
            var from = (_firstSources.TryGetValue(local.Name, out source) && !_singleSources.ContainsKey(local.Name)) ? source : null;
            // (and so is self, `x = self' before `x = y' walking up a tree: CD's Node#successor)
            if (from is LocalVariable && ((LocalVariable)from).Name != local.Name || from is InstanceVariable || from is SelfReference) {
                _sampleDepth++;
                try {
                    return TrySample(from, out sample);
                } finally {
                    _sampleDepth--;
                }
            }
            var call = _singleSources.TryGetValue(local.Name, out source) ? source as MethodCall : null;
            if (call == null || call.Block != null || call.Target == null || call.Arguments != null && !call.Arguments.IsEmpty) { return false; }
            object owner;
            _sampleDepth++;
            try {
                if (!TrySample(call.Target, out owner) || !(owner is RubyObject)) { return false; }
            } finally {
                _sampleDepth--;
            }
            string variableName = JitRuntime.SelfAttrSite.ReaderVariable(JitRuntime.ClassOf(_context, owner), call.MethodName, true);
            return variableName != null && _context.TryGetInstanceVariable(owner, variableName, out sample);
        }

        /// <summary>
        /// Collects the locals assigned once by a plain `x = v', with v. One assigned some other way as well
        /// (a parallel assignment, a rescue) may be listed: the sample is only a profile (TrySampleOfLocal).
        /// </summary>
        private sealed class SingleSourceWalker : Walker {
            private readonly Dictionary<string, RExpr>/*!*/ _sources = new Dictionary<string, RExpr>();
            private readonly HashSet<string>/*!*/ _many = new HashSet<string>();

            private readonly Dictionary<string, RExpr>/*!*/ _first = new Dictionary<string, RExpr>();

            internal Dictionary<string, RExpr>/*!*/ Sources() {
                foreach (var name in _many) {
                    RExpr first;
                    if (_sources.TryGetValue(name, out first)) {
                        RExpr next;
                        _first[name] = (IsNil(first) && _afterNil.TryGetValue(name, out next)) ? next : first;
                        _sources.Remove(name);
                    }
                }
                return _sources;
            }

            private static bool IsNil(RExpr/*!*/ e) {
                var literal = e as Literal;
                return literal != null && literal.GetType() == typeof(Literal) && literal.Value == null;
            }

            // the right side of the first plain `x = v' of each local assigned more than once, if the first
            // assignment is one, or of the second if the first is `x = nil' (after Sources)
            internal Dictionary<string, RExpr>/*!*/ FirstSources() {
                return _first;
            }

            // the right side of the second plain `x = v' of a local whose first is `x = nil' (`y = nil' before a loop that
            // assigns `y = x': CD's tree_insert), for FirstSources
            private readonly Dictionary<string, RExpr>/*!*/ _afterNil = new Dictionary<string, RExpr>();

            public override bool Enter(SimpleAssignmentExpression/*!*/ node) {
                var target = node.Left as LocalVariable;
                if (target != null) {
                    RExpr first;
                    if (node.Operation == null && _sources.TryGetValue(target.Name, out first) && IsNil(first) && !_afterNil.ContainsKey(target.Name)) {
                        _afterNil[target.Name] = node.Right;
                    }
                    if (node.Operation != null || _sources.ContainsKey(target.Name)) {
                        _many.Add(target.Name);
                    } else {
                        _sources[target.Name] = node.Right;
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// `x', `self.x', `@o.x', `o.x' (o a parameter) in a method, where the profiled receiver's x is an
        /// attr_reader (or a method that is one): the instance variable read the reader does
        /// (JitRuntime.ReadSelfAttr), which checks the receiver's class and the global method version
        /// on every read and deopts when either has moved - a redefinition, a singleton method, a
        /// receiver of another class. A call with an explicit receiver can only reach a public reader.
        /// A refinement active here could be what the call reaches, so none may be. The value is typed
        /// by what the profiled receiver holds, through a guard (as NumericIVar). Null: not such a read.
        /// </summary>
        private MSA.Expression EmitMethodAttrRead(MethodCall/*!*/ node, out JT type) {
            type = JT.None;
            if (node.Block != null || !_refinements.IsEmpty) { return null; }
            var target = node.Target;
            object sample;
            if (!TrySample(target, out sample) || !(sample is RubyObject)) {
                // A local nothing samples (UnsampledAttrVariable): ReadSelfAttr binds to whatever class the object has
                // and deopts unless the name is the same variable's reader there. Its value is an object.
                string name = UnsampledAttrVariable(target, node.MethodName, false);
                // After the first effect (-X:JITResume) it is the fallback read the sampled one makes below: TryReadAttr binds
                // to the class it meets and calls the method where that is not the variable's reader (IR_JIT_CHAIN_OBJECTS).
                if (name == null || CanFallBack(target) && !ChainObjects) { return null; }
                NoteUnsampledObject(target as LocalVariable);
                JT lt;
                var localReceiver = Coerce(Emit(target, out lt), lt, JT.Obj);
                if (CanFallBack(target)) {
                    type = JT.Obj;
                    return EmitFallbackRead(node, localReceiver, name);
                }
                _canDeopt = true;
                type = JT.Obj;
                return Ast.Call(JitRuntime.M("ReadSelfAttr"), Ast.Constant(_context), localReceiver,
                    Ast.Constant(new JitRuntime.SelfAttrSite(node.MethodName, name, true)));
            }
            bool explicitReceiver = target != null && !(target is SelfReference);
            string variableName = JitRuntime.SelfAttrSite.ReaderVariable(JitRuntime.ClassOf(_context, sample), node.MethodName, explicitReceiver);
            if (variableName == null) {
                return (sample is RubyStruct) ? EmitStructMemberRead(node, sample, explicitReceiver, out type) : null;
            }
            // the variable a reader name read on one object, for the same name on another the profile has no sample of (EmitCall)
            if (JitResumeInterp.Enabled && explicitReceiver) {
                if (_attrReadVariables == null) { _attrReadVariables = new Dictionary<string, string>(); }
                _attrReadVariables[node.MethodName] = variableName;
            }

            MSA.Expression receiver;
            if (target == null) {
                receiver = _self;
            } else {
                JT rt;
                receiver = Coerce(Emit(target, out rt), rt, JT.Obj);
            }
            // -X:JITResume: after the first effect the read guards itself and falls back to the call, and its value is an
            // object - the guarded unboxing below would be a deopt (JitCompiler.Resume.cs). (Kernel#block_given?'s light
            // site answers for the frame, which the fallback has no answer for.)
            if (CanFallBack(target) && node.MethodName != "block_given?") {
                type = JT.Obj;
                return EmitFallbackRead(node, receiver, variableName);
            }
            _canDeopt = true;
            MSA.Expression read = Ast.Call(JitRuntime.M("ReadSelfAttr"), Ast.Constant(_context), receiver,
                Ast.Constant(new JitRuntime.SelfAttrSite(node.MethodName, variableName, explicitReceiver)));
            object value;
            _context.TryGetInstanceVariable(sample, variableName, out value);
            string guard = (value is int) ? "GuardInt" : (value is long) ? "GuardLong" : (value is double) ? "GuardDouble" : null;
            if (guard == null) { type = JT.Obj; return read; }
            type = (value is int) ? JT.Int : (value is long) ? JT.Lng : JT.Dbl;
            return GuardIVarRead(guard, read);
        }

        /// <summary>
        /// The instance variable an attribute reader (<paramref name="writer"/>: writer) of the name reads (writes) on a
        /// local of the method nothing samples: the one the class a call on the local was inlined for names
        /// (UnsampledCallees), or else the one every class names whose own method of the name is written in Ruby - each must
        /// be a public attr_reader/attr_writer or a method that is one (SelfAttrSite), all of the same variable, and there
        /// must be one (AgreedAccessorVariable). Null otherwise. Only the name is decided here: the read or write checks the class of the object it
        /// meets, and deopts where the accessor is not that variable's (a private one, method_missing, another class's).
        /// </summary>
        // The locals nothing samples that an attribute of was read or written, or a call on was inlined, as an object of a Ruby
        // class (UnsampledAttrVariable, UnsampledCallees): `==' on one is taken for BasicObject#== (IsLocalObject).
        private HashSet<string> _unsampledObjects;

        private void NoteUnsampledObject(LocalVariable local) {
            if (local != null) { (_unsampledObjects ?? (_unsampledObjects = new HashSet<string>())).Add(local.Name); }
        }

        /// <summary>
        /// A local of the method, not a parameter, that is taken to hold an object of a Ruby class: its sample is one
        /// (TrySampleOfLocal), or an attribute of it was read or written or a call on it inlined on that assumption before
        /// (_unsampledObjects). Only a profile: what `==' does with it checks the receiver's class (IsIdentical).
        /// </summary>
        private bool IsLocalObject(RExpr/*!*/ node) {
            var local = node as LocalVariable;
            if (local == null || local.DefinitionLexicalDepth != _scopeDepth || Array.IndexOf(_paramNames, local.Name) >= 0) { return false; }
            if (_unsampledObjects != null && _unsampledObjects.Contains(local.Name)) { return true; }
            object sample;
            return TrySample(local, out sample) && sample is RubyObject;
        }

        private string UnsampledAttrVariable(RExpr target, string/*!*/ name, bool writer) {
            // a chain of attr_reader reads nothing samples (`y.left.parent = x' where the profiled y's left was nil,
            // IR_JIT_ATTR_CHAINS): the strict agreement of every class's accessors of the name, as for a local below
            var chained = target as MethodCall;
            if (chained != null) {
                if (!AttrChains || !JitRuntime.InlineUnsampled || !_refinements.IsEmpty || !IsAttrChain(chained, 1)) { return null; }
                return AgreedAccessorVariable(JitStub.ClassesDefining(_context, name, true, true), name, writer, true);
            }
            return UnsampledAttrVariable(target as LocalVariable, name, writer);
        }

        private string UnsampledAttrVariable(LocalVariable local, string/*!*/ name, bool writer) {
            if (!JitRuntime.InlineUnsampled || local == null || local.DefinitionLexicalDepth != _scopeDepth || !_refinements.IsEmpty) { return null; }
            RubyClass[] inlinedFor;
            if (_unsampledClasses != null && _unsampledClasses.TryGetValue(local.Name, out inlinedFor)) {
                string agreed = AgreedAccessorVariable(inlinedFor, name, writer, false);
                if (agreed != null) { return agreed; }
            }
            return AgreedAccessorVariable(JitStub.ClassesDefining(_context, name, true, true), name, writer, true);
        }

        // The one variable the accessors of the name on these classes read (write); null if there is none or two differ.
        // strict: every class whose own method of the name is written in Ruby (an accessor, a def) must be such an accessor -
        // a name some class defines as a real method (`to_s', `name') is no evidence of what an object nothing samples
        // holds; only methods of the core library (Integer#next) are left out, as their classes' objects deopt where met.
        // Not strict: a class that is no such accessor is skipped (the classes a call on the local was inlined for).
        private static string AgreedAccessorVariable(IEnumerable<RubyClass>/*!*/ classes, string/*!*/ name, bool writer, bool strict) {
            string found = null;
            foreach (var cls in classes) {
                string v = writer ? JitRuntime.SelfAttrSite.WriterVariable(cls, name, true) : JitRuntime.SelfAttrSite.ReaderVariable(cls, name, true);
                if (v == null) {
                    if (strict) {
                        RubyMemberInfo own;
                        bool defined;
                        // the method table under the class hierarchy lock, as everywhere else it is read
                        using (cls.Context.ClassHierarchyLocker()) {
                            defined = cls.TryGetDefinedMethod(name, out own);
                        }
                        // a private method (the prelude's Random#left) is no evidence either way: an explicit receiver never
                        // reaches it; nor is a CLR member (DictionaryEntry#key), whose objects are no Ruby objects. Either
                        // class's object is met by the read's class check, and deopts (IR_JIT_CHAIN_OBJECTS).
                        if (defined && !(own is RubyLibraryMethodInfo) &&
                            !(ChainObjects && (own.IsPrivate || own is RubyMethodGroupInfo || own is RubyFieldInfo || own is RubyEventInfo))) {
                            return null;
                        }
                    }
                    continue;
                }
                if (found != null && found != v) { return null; }
                found = v;
            }
            return found;
        }

        /// <summary>
        /// `@o.x = v', `o.x = v', `self.x = v' in a method, where the profiled receiver's x= is an attr_writer
        /// (or a method that is one): the store (JitRuntime.WriteAttr), under ReadSelfAttr's checks, which
        /// deopt before anything is written; a frozen receiver deopts too, so that its FrozenError comes
        /// from the real call. The store is observable, so nothing emitted after it may deopt
        /// (_deoptAfterEffect). `self.x = v' may call a private writer. The value is v.
        /// </summary>
        private MSA.Expression/*!*/ EmitMethodAttrWrite(AttributeAccess/*!*/ node, string op, RExpr/*!*/ right, SimpleAssignmentExpression assignment,
            out JT type) {
            if (op != null || node.IsSafeNavigation || !_refinements.IsEmpty) { throw Bail("attribute assignment " + node.Name); }
            var target = node.Qualifier;
            object sample;
            bool explicitReceiver = !(target is SelfReference);
            string variableName;
            if (!TrySample(target, out sample) || !(sample is RubyObject)) {
                // A local nothing samples: the variable the writers of the name write (UnsampledAttrVariable). The store
                // below is the sampled one's: WriteAttr checks the class it meets, and deopts before writing anything.
                sample = null;
                variableName = UnsampledAttrVariable(target, node.Name, true);
                if (variableName == null) { throw Bail("attribute assignment " + node.Name + " on an unprofiled receiver"); }
                NoteUnsampledObject(target as LocalVariable);
            } else {
                variableName = JitRuntime.SelfAttrSite.WriterVariable(JitRuntime.ClassOf(_context, sample), node.Name, explicitReceiver);
            }
            if (variableName == null && sample is RubyStruct) {
                int member = JitRuntime.StructMemberSite.Member(JitRuntime.ClassOf(_context, sample), node.Name, explicitReceiver, true);
                if (member >= 0) { return EmitStructMemberWrite(node, right, member, explicitReceiver, out type); }
            }
            if (variableName == null) { throw Bail("attribute assignment " + node.Name + " that is not an attr_writer"); }

            JT rt;
            var receiver = Coerce(Emit(target, out rt), rt, JT.Obj);
            JT valueType;
            var value = Emit(right, out valueType);
            if (valueType == JT.Never || valueType == JT.None) { throw Bail("attribute assignment of a value that jumps away"); }
            var receiverTemp = Ast.Variable(typeof(object), "#receiver");
            var valueTemp = Ast.Variable(ClrType(valueType), "#value");
            // -X:JITResume: after the first effect - which may be in the operands, emitted above - the store guards itself
            // and falls back to the call, on the operands already evaluated (JitCompiler.Resume.cs). Its value is v.
            if (CanFallBack(target) && assignment != null) {
                var boxed = Ast.Variable(typeof(object), "#boxed");
                _ivarWrite = true;
                _effectNotOnSelf = true;
                type = valueType;
                return Ast.Block(ClrType(valueType), new[] { receiverTemp, valueTemp, boxed },
                    Ast.Assign(receiverTemp, receiver),
                    Ast.Assign(valueTemp, value),
                    Ast.Assign(boxed, BoxForStore(valueTemp, valueType)),
                    EmitFallbackWrite(assignment, node.Name, receiverTemp, boxed, variableName),
                    valueTemp
                );
            }
            _canDeopt = true;
            _pure = false;
            _ivarWrite = true;
            if (explicitReceiver) { _effectNotOnSelf = true; }
            type = valueType;
            return Ast.Block(ClrType(valueType), new[] { receiverTemp, valueTemp },
                Ast.Assign(receiverTemp, receiver),
                Ast.Assign(valueTemp, value),
                (valueType == JT.Dbl)
                    // a Float stored raw (RubyInstanceData, "Float locations")
                    ? Ast.Call(JitRuntime.M("WriteAttrDouble"), Ast.Constant(_context), receiverTemp, valueTemp,
                        Ast.Constant(new JitRuntime.SelfAttrSite(node.Name, variableName, explicitReceiver, true)))
                    : Ast.Call(JitRuntime.M("WriteAttr"), Ast.Constant(_context), receiverTemp, BoxForStore(valueTemp, valueType),
                        Ast.Constant(new JitRuntime.SelfAttrSite(node.Name, variableName, explicitReceiver, true))),
                valueTemp
            );
        }

        /// <summary>
        /// `o.x' where the profiled o is a Struct and x its member reader: the member's read
        /// (JitRuntime.ReadStructMember), under the class and method-version check. Null: not one.
        /// </summary>
        private MSA.Expression EmitStructMemberRead(MethodCall/*!*/ node, object/*!*/ sample, bool explicitReceiver, out JT type) {
            type = JT.None;
            if (node.Arguments != null) { return null; }
            int member = JitRuntime.StructMemberSite.Member(JitRuntime.ClassOf(_context, sample), node.MethodName, explicitReceiver, false);
            if (member < 0) { return null; }
            MSA.Expression receiver;
            if (node.Target == null) {
                receiver = _self;
            } else {
                JT rt;
                receiver = Coerce(Emit(node.Target, out rt), rt, JT.Obj);
            }
            _canDeopt = true;
            type = JT.Obj;
            return Ast.Call(JitRuntime.M("ReadStructMember"), receiver,
                Ast.Constant(new JitRuntime.StructMemberSite(node.MethodName, member, explicitReceiver, false)));
        }

        /// <summary>`o.x = v' where the profiled o is a Struct and x= its member writer: as EmitMethodAttrWrite's store.</summary>
        private MSA.Expression/*!*/ EmitStructMemberWrite(AttributeAccess/*!*/ node, RExpr/*!*/ right, int member, bool explicitReceiver, out JT type) {
            JT rt;
            var receiver = Coerce(Emit(node.Qualifier, out rt), rt, JT.Obj);
            JT valueType;
            var value = Emit(right, out valueType);
            if (valueType == JT.Never || valueType == JT.None) { throw Bail("attribute assignment of a value that jumps away"); }
            var receiverTemp = Ast.Variable(typeof(object), "#receiver");
            var valueTemp = Ast.Variable(ClrType(valueType), "#value");
            _canDeopt = true;
            _pure = false;
            _ivarWrite = true;
            if (explicitReceiver) { _effectNotOnSelf = true; }
            type = valueType;
            return Ast.Block(ClrType(valueType), new[] { receiverTemp, valueTemp },
                Ast.Assign(receiverTemp, receiver),
                Ast.Assign(valueTemp, value),
                Ast.Call(JitRuntime.M("WriteStructMember"), receiverTemp, BoxForStore(valueTemp, valueType),
                    Ast.Constant(new JitRuntime.StructMemberSite(node.Name, member, explicitReceiver, true))),
                valueTemp
            );
        }

        // ---- Arrays an outlined loop loads once ----------------------------------------------
        // A renderer's inner loop - `fb[o + x] = cmap[pixels[(ty * 64) + tx]]' - indexes Arrays held in
        // locals the loop never writes, so each is the same object for the whole run. The entry loads
        // such a local once and checks that it holds a plain Array (JitRuntime.OsrArray): its exact
        // CLR type, with Array itself as its class - neither a subclass nor a singleton class of its
        // own. The global method version vouches for Array#[] and #[]= from there, and the body reads
        // and writes the array directly, the elements unboxed to the type a sample of them has through
        // a guard. Only the Array the entry loaded is checked, so a singleton #[] on some other Array
        // does not keep this one generic. Stores log what they replace in the shared JitUndoLog, as
        // EmitIndexWrite's do. Anything else - a local the loop writes, one holding something else -
        // goes through the intrinsics above.

        // the locals loaded once, by Key: the RubyArray variable and the type its elements are read as
        private Dictionary<string, KeyValuePair<MSA.ParameterExpression, JT>> _arrayLocals;
        // what the entry loads into those variables (JitLoopFacts.Arrays)
        private List<KeyValuePair<MSA.ParameterExpression, MSA.Expression>> _arrayLoads;
        // the locals themselves, which the loop then must not write (checked by TryCompileLoop)
        private List<LocalVariable> _arrayPeeked;
        // the second attempt at a loop that writes a local the first one loaded once
        private bool _noArrayLocals;
        private bool? _arrayGetPlain, _arraySetPlain;

        /// <summary>Array#[] (or #[]=) is the public library method, which a load-once Array answers by.</summary>
        private bool ArrayMethodIsPlain(bool store) {
            if ((_loop != null && _peekLocal == null) || _noArrayLocals || !_refinements.IsEmpty) { return false; }
            bool? ok = store ? _arraySetPlain : _arrayGetPlain;
            if (ok == null) {
                string name = store ? "[]=" : "[]";
                ok = IsBuiltinMethod(ArrayClass, name) && IsPublic(ArrayClass, name);
                if (store) { _arraySetPlain = ok; } else { _arrayGetPlain = ok; }
            }
            return ok.Value;
        }

        /// <summary>
        /// The RubyArray variable the local <paramref name="receiver"/> is loaded into, and the type its
        /// elements are read as; null when it is not a local holding a plain Array right now.
        /// </summary>
        private KeyValuePair<MSA.ParameterExpression, JT>? ArrayLocal(RExpr/*!*/ receiver) {
            var local = receiver as LocalVariable;
            if (local == null || _noArrayLocals || !_refinements.IsEmpty) { return null; }
            string key = Key(local);
            KeyValuePair<MSA.ParameterExpression, JT> known;
            if (_arrayLocals != null && _arrayLocals.TryGetValue(key, out known)) { return known; }
            if (_loop == null) { return ArrayParameter(local); }
            if (_peekLocal == null) { return null; }

            // bound to a slot already: the loop may write it
            MSA.ParameterExpression p;
            JT t;
            if (TryLookup(key, out p, out t)) { return null; }

            var peek = _peekLocal(local);
            if (!peek.HasValue) { return null; }
            var live = peek.Value.Value as RubyArray;
            RubyClass arrayClass = ArrayClass;
            if (live == null || live.GetType() != typeof(RubyArray) || _context.GetImmediateClassOf(live) != arrayClass) { return null; }

            var variable = Ast.Variable(typeof(RubyArray), "#array:" + local.Name);
            if (_arrayLocals == null) {
                _arrayLocals = new Dictionary<string, KeyValuePair<MSA.ParameterExpression, JT>>();
                _arrayLoads = new List<KeyValuePair<MSA.ParameterExpression, MSA.Expression>>();
                _arrayPeeked = new List<LocalVariable>();
            }
            _arrayLoads.Add(new KeyValuePair<MSA.ParameterExpression, MSA.Expression>(variable,
                Ast.Call(JitRuntime.M("OsrArray"), Ast.Convert(peek.Value.Key, typeof(object)), Ast.Constant(arrayClass, typeof(RubyClass)))));
            _arrayPeeked.Add(local);
            var result = new KeyValuePair<MSA.ParameterExpression, JT>(variable, ElementType(live));
            _arrayLocals.Add(key, result);
            return result;
        }

        // Method mode: the parameters loaded once, which the body then must not assign (checked by TryCompile).
        private List<MSA.ParameterExpression> _arrayParameters;

        /// <summary>
        /// Method mode: a parameter the profile has only seen hold an Array (JitStub's hints) is loaded
        /// the same way, once, at the top of the body; one that does not hold a plain Array this call
        /// deopts there, before the body has done anything. There is no element type to sample, so its
        /// elements are read as objects.
        /// </summary>
        private KeyValuePair<MSA.ParameterExpression, JT>? ArrayParameter(LocalVariable/*!*/ local) {
            if (_hints == null || _hints.Parameters == null || local.DefinitionLexicalDepth != _scopeDepth) { return null; }
            int i = Array.IndexOf(_paramNames, local.Name);
            if (i < 0 || i >= _hints.Parameters.Length || _hints.Parameters[i] != typeof(RubyArray)) { return null; }
            MSA.ParameterExpression p;
            JT t;
            if (!TryLookup(local.Name, out p, out t) || p != _paramExprs[i] || p.Type != typeof(object)) { return null; }

            var variable = Ast.Variable(typeof(RubyArray), "#array:" + local.Name);
            if (_arrayLocals == null) {
                _arrayLocals = new Dictionary<string, KeyValuePair<MSA.ParameterExpression, JT>>();
                _arrayLoads = new List<KeyValuePair<MSA.ParameterExpression, MSA.Expression>>();
                _arrayParameters = new List<MSA.ParameterExpression>();
            }
            _arrayLoads.Add(new KeyValuePair<MSA.ParameterExpression, MSA.Expression>(variable,
                Ast.Call(JitRuntime.M("MethodArray"), p, Ast.Constant(ArrayClass, typeof(RubyClass)))));
            _arrayParameters.Add(p);
            _canDeopt = true;
            var result = new KeyValuePair<MSA.ParameterExpression, JT>(variable, JT.Obj);
            _arrayLocals.Add(local.Name, result);
            return result;
        }

        /// <summary>Whether <paramref name="body"/> assigns one of <paramref name="parameters"/>.</summary>
        private static bool Assigns(MSA.Expression/*!*/ body, List<MSA.ParameterExpression>/*!*/ parameters) {
            var finder = new AssignmentFinder(parameters);
            finder.Visit(body);
            return finder.Found;
        }

        private sealed class AssignmentFinder : MSA.ExpressionVisitor {
            private readonly List<MSA.ParameterExpression>/*!*/ _parameters;
            internal bool Found;

            internal AssignmentFinder(List<MSA.ParameterExpression>/*!*/ parameters) {
                _parameters = parameters;
            }

            protected override MSA.Expression VisitBinary(MSA.BinaryExpression/*!*/ node) {
                var target = node.Left as MSA.ParameterExpression;
                if (node.NodeType == MSA.ExpressionType.Assign && target != null && _parameters.Contains(target)) { Found = true; }
                return base.VisitBinary(node);
            }

            protected override MSA.Expression VisitUnary(MSA.UnaryExpression/*!*/ node) {
                var target = node.Operand as MSA.ParameterExpression;
                if (target != null && _parameters.Contains(target)) {
                    switch (node.NodeType) {
                        case MSA.ExpressionType.PreIncrementAssign:
                        case MSA.ExpressionType.PreDecrementAssign:
                        case MSA.ExpressionType.PostIncrementAssign:
                        case MSA.ExpressionType.PostDecrementAssign:
                            Found = true;
                            break;
                    }
                }
                return base.VisitUnary(node);
            }

            protected override MSA.Expression VisitExtension(MSA.Expression/*!*/ node) {
                // a node of the DLR's own reduces to the standard ones
                return node.CanReduce ? Visit(node.Reduce()) : node;
            }
        }

        /// <summary>
        /// What an Array's elements are, from a sample of them: Int or Dbl when every one sampled is
        /// a Fixnum, or every one a Float - a typed read is then unboxed through a guard that deopts on
        /// anything else - and Obj otherwise.
        /// </summary>
        private static JT ElementType(RubyArray/*!*/ array) {
            const int Samples = 16;
            int count = array.Count;
            if (count == 0) { return JT.Obj; }
            int step = Math.Max(1, count / Samples);
            JT kind = JT.None;
            for (int i = 0; i < count; i += step) {
                object element = array[i];
                JT k = (element is int) ? JT.Int : (element is double) ? JT.Dbl : JT.Obj;
                if (k == JT.Obj || (kind != JT.None && kind != k)) { return JT.Obj; }
                kind = k;
            }
            return kind;
        }

        /// <summary>An index into a load-once Array: an Integer that fits in an Int32. Anything else deopts, or bails.</summary>
        private MSA.Expression/*!*/ EmitArrayIndex(RExpr/*!*/ node) {
            JT t;
            var e = Emit(node, out t);
            e = NumericIVar(node, e, ref t);
            switch (t) {
                case JT.Int: return e;
                case JT.Lng: return Coerce(e, JT.Lng, JT.Int);
                case JT.Obj: _canDeopt = true; return Ast.Call(JitRuntime.M("GuardInt"), e);
                default: throw Bail("Array index of type " + t);
            }
        }

        /// <summary>`a[i]' of a load-once Array: the element, unboxed when <paramref name="typed"/> and the elements have one type.</summary>
        private MSA.Expression/*!*/ EmitArrayRead(KeyValuePair<MSA.ParameterExpression, JT> array, RExpr/*!*/ index, bool typed, out JT type) {
            MSA.Expression read = Ast.Call(JitRuntime.M("ArrayGet"), array.Key, EmitArrayIndex(index));
            if (!typed || array.Value == JT.Obj) {
                type = JT.Obj;
                return read;
            }
            _canDeopt = true;
            type = array.Value;
            return Ast.Call(JitRuntime.M(array.Value == JT.Int ? "GuardInt" : "GuardDouble"), read);
        }

        /// <summary>`a[i]' where a is a load-once Array and Array#[] the library method; null otherwise.</summary>
        private KeyValuePair<MSA.ParameterExpression, JT>? ArrayLocalRead(RExpr/*!*/ node) {
            var call = node as MethodCall;
            if (call == null || call.MethodName != "[]" || call.Block != null || call.Arguments == null ||
                call.Arguments.Expressions.Length != 1 || call.Arguments.Expressions[0] is SplattedArgument ||
                !(call.Target is LocalVariable) || !ArrayMethodIsPlain(false)) {
                return null;
            }
            return ArrayLocal(call.Target);
        }

        /// <summary>
        /// `a[i] = v', `a[i] op= v' on a load-once Array: EmitIndexWrite's store, of the array itself.
        /// `a[i] = b[j]' moves the element as the object it is, never unboxed and boxed again.
        /// </summary>
        private MSA.Expression/*!*/ EmitArrayLocalWrite(KeyValuePair<MSA.ParameterExpression, JT> array, RExpr/*!*/ indexNode, string op,
            RExpr/*!*/ right, out JT type) {
            var indexTemp = Ast.Variable(typeof(int), "#index");
            var index = EmitArrayIndex(indexNode);
            JT valueType;
            MSA.Expression value;
            if (op == null) {
                var from = ArrayLocalRead(right);
                if (from != null) {
                    value = EmitArrayRead(from.Value, ((MethodCall)right).Arguments.Expressions[0], false, out valueType);
                } else {
                    value = Emit(right, out valueType);
                }
            } else {
                MSA.Expression current = Ast.Call(JitRuntime.M("ArrayGet"), array.Key, indexTemp);
                JT rhsType;
                var rhs = Emit(right, out rhsType);
                JT currentType;
                if (array.Value == JT.Int && IsInteger(rhsType)) {
                    current = Ast.Call(JitRuntime.M("GuardInt"), current);
                    currentType = JT.Int;
                } else if (array.Value == JT.Dbl && rhsType == JT.Dbl) {
                    current = Ast.Call(JitRuntime.M("GuardDouble"), current);
                    currentType = JT.Dbl;
                } else if (rhsType == JT.Dbl) {
                    // Integer op Float and Float op Float are both Float op Float
                    RequireBuiltin(JT.Int, op);
                    current = Ast.Call(JitRuntime.M("SpeculateDouble"), current);
                    currentType = JT.Dbl;
                } else if (IsInteger(rhsType)) {
                    current = Ast.Call(JitRuntime.M("SpeculateLong"), current);
                    currentType = JT.Lng;
                } else {
                    throw Bail("[] " + op + "= of a " + rhsType);
                }
                value = EmitBinary(op, current, currentType, rhs, rhsType, out valueType);
            }
            if (valueType == JT.Never || valueType == JT.None) { throw Bail("[]= of a value that jumps away"); }
            var valueTemp = Ast.Variable(ClrType(valueType), "#value");
            _canDeopt = true;
            _hashWrite = true;
            // a body that resumes makes the store in place: it is an effect (no undo log takes it back)
            if (_interp) { _pure = false; }
            if (_undoLog == null) {
                _undoLog = Ast.Variable(typeof(JitUndoLog), "#undo");
                _undoMark = Ast.Variable(typeof(int), "#undo-mark");
            }
            type = valueType;
            return Ast.Block(ClrType(valueType), new[] { indexTemp, valueTemp },
                Ast.Assign(indexTemp, index),
                Ast.Assign(valueTemp, value),
                Ast.Call(JitRuntime.M("ArrayStore"), array.Key, indexTemp, BoxForStore(valueTemp, valueType), _undoLog),
                valueTemp
            );
        }
    }

    /// <summary>
    /// A constant a typed body folded: the node, the scope it was resolved in, and the value and owner it
    /// resolved to. When the constant version has moved and nothing else has, the entry looks each one up
    /// again (JitStub.RevalidateConstants) - with Resolve, which is what the compiler resolved it with - and
    /// keeps the body if each is still the very same value found in the same module.
    /// </summary>
    internal sealed class JitFoldedConstant {
        private readonly RubyScope/*!*/ _scope;
        private readonly ConstantVariable/*!*/ _node;
        private readonly object _value;
        private readonly RubyModule _owner;

        internal JitFoldedConstant(RubyScope/*!*/ scope, ConstantVariable/*!*/ node, object value, RubyModule owner) {
            _scope = scope;
            _node = node;
            _value = value;
            _owner = owner;
        }

        /// <summary>
        /// The constant resolves now as it did when the body was compiled: to the same object (an equal one
        /// assigned again is a change), found in the same module, and by a lookup the compiler would fold.
        /// </summary>
        internal bool StillHolds(RubyContext/*!*/ context) {
            object value;
            RubyModule owner;
            return Resolve(context, _scope, _node, out value, out owner) == null && ReferenceEquals(value, _value) && owner == _owner;
        }

        /// <summary>
        /// What the constant resolves to right now, the way the generic code resolves it, in <paramref name="value"/>
        /// and the module it was found in; or why that would not be a value the constant version alone keeps valid:
        /// an autoload pending or running, a deprecated or private constant, a missing one, or a scope lexically
        /// inside an object's singleton class (whose generic sites do not cache either). Null when it is one.
        /// </summary>
        ///
        /// <paramref name="notePath"/>: the lookup is being folded - every module it searched, or would search ahead of where it
        /// found the constant, notes the name (RubyModule.NoteFoldedConstantNoLock), in the same hold of the class hierarchy
        /// lock as the lookup: a constant of that name made in one of them later, or brought into one by a mixin, is then a
        /// change a running loop that folded this must see (RubyModule.ConstantAddedNoLock).
        internal static string Resolve(RubyContext/*!*/ context, RubyScope/*!*/ scope, ConstantVariable/*!*/ node,
            out object value, out RubyModule resolvedOwner, bool notePath = false) {
            string name = node.Name;
            value = null;
            resolvedOwner = null;
            WeakReference storageWeakValue;
            string failure;
            if (node.Qualifier != null) {
                var qualifier = node.Qualifier as ConstantVariable;
                if (qualifier == null) { return "constant qualified by an expression: " + name; }
                object qualifierValue;
                RubyModule qualifierOwner;
                failure = Resolve(context, scope, qualifier, out qualifierValue, out qualifierOwner, notePath);
                if (failure != null) { return failure; }
                var module = qualifierValue as RubyModule;
                if (module == null) { return "constant qualified by a non-module: " + name; }
                using (context.ClassHierarchyLocker()) {
                    if ((failure = CacheableConstants(context, scope)) != null) { return failure; }
                    ConstantStorage storage;
                    // `A::B' finds B in A and A's ancestors; the generic code goes on to Object's for a
                    // module A, and raises for a private B: both are left to it
                    if (!module.TryResolveConstantNoLock(null, name, out storage) || module.IsPrivateConstantInAncestors(name)) {
                        return "qualified constant not found: " + name;
                    }
                    if (notePath) { NoteAncestors(module, name); }
                    if ((failure = NotDeprecated(context, module.GetConstantOwnerNoLock(name), name)) != null) { return failure; }
                    resolvedOwner = module.GetConstantOwnerNoLock(name) ?? module;
                    value = storage.Value;
                    storageWeakValue = storage.WeakValue;
                }
            } else {
                using (context.ClassHierarchyLocker()) {
                    if ((failure = CacheableConstants(context, scope)) != null) { return failure; }
                    ConstantStorage storage;
                    if (node.IsGlobal) {
                        var obj = context.ObjectClass;
                        if (!obj.TryResolveConstantNoLock(null, name, out storage) || obj.IsPrivateConstant(name)) {
                            return "constant not found: ::" + name;
                        }
                        if (notePath) { NoteAncestors(obj, name); }
                        if ((failure = NotDeprecated(context, obj.GetConstantOwnerNoLock(name), name)) != null) { return failure; }
                        resolvedOwner = obj.GetConstantOwnerNoLock(name) ?? obj;
                    } else {
                        RubyModule owner;
                        if (scope.TryResolveConstantNoLock(null, name, out storage, out owner) != null) {
                            return "constant not found: " + name;
                        }
                        if (notePath) { NoteLexicalPath(context, scope, name); }
                        // the owner is only reported once some constant has been deprecated
                        if ((failure = NotDeprecated(context, owner, name)) != null) { return failure; }
                        resolvedOwner = owner;
                    }
                    value = storage.Value;
                    storageWeakValue = storage.WeakValue;
                }
            }
            // A constant whose value is nil (Richards' `NO_WORK = nil') has a storage that says so - its
            // weak value is ConstantSiteCache.WeakNull, as the generic site's cache keeps it - while an
            // autoload that has not run resolves to an empty storage or an AutoloadedConstant.
            if (value == null && storageWeakValue != ConstantSiteCache.WeakNull || value is RubyModule.AutoloadedConstant) {
                return "constant without a value: " + name;
            }
            return null;
        }

        // The modules a lookup of `name' from the module searches (its ancestors), each noting the name.
        private static void NoteAncestors(RubyModule/*!*/ module, string/*!*/ name) {
            module.ForEachAncestor(true, (m) => { m.NoteFoldedConstantNoLock(name); return false; });
        }

        // The modules an unqualified lookup from the scope searches (RubyScope.TryResolveConstantNoLock): the lexical
        // scopes' modules, the innermost one's ancestors, and Object's when that is a module or there is none. All of
        // them, not only those ahead of where the constant was found: one after it costs a needless hand-back at most.
        private static void NoteLexicalPath(RubyContext/*!*/ context, RubyScope/*!*/ scope, string/*!*/ name) {
            RubyModule innerMost = null;
            for (RubyScope s = scope; s != null; s = s.Parent) {
                if (s.Module != null) {
                    s.LexicalConstantModule.NoteFoldedConstantNoLock(name);
                    innerMost ??= s.Module;
                }
            }
            if (innerMost != null) {
                NoteAncestors(innerMost, name);
            }
            if (innerMost == null || !innerMost.IsClass) {
                NoteAncestors(context.ObjectClass, name);
            }
        }

        /// <summary>A deprecated constant warns on every read, which the generic code does.</summary>
        private static string NotDeprecated(RubyContext/*!*/ context, RubyModule owner, string/*!*/ name) {
            if (context.HasDeprecatedConstants && (owner == null || owner.GetDeprecatedConstantOwnerNoLock(name) != null)) {
                return "deprecated constant " + name;
            }
            return null;
        }

        private static string CacheableConstants(RubyContext/*!*/ context, RubyScope/*!*/ scope) {
            if (context.IsAutoloadInProgress) { return "autoload in progress"; }
            for (RubyScope s = scope; s != null; s = s.Parent) {
                var cls = s.Module as RubyClass;
                if (cls != null && cls.IsSingletonClass && !(cls.SingletonClassOf is RubyModule)) {
                    return "constant lexically in an object's singleton class";
                }
            }
            return null;
        }
    }
}
