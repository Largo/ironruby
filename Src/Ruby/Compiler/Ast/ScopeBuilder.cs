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

using MSA = System.Linq.Expressions;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Runtime;
using Microsoft.Scripting;

namespace IronRuby.Compiler.Ast {
    using Ast = MSA.Expression;
    using AstUtils = Microsoft.Scripting.Ast.Utils;
    using AstExpressions = ReadOnlyCollectionBuilder<MSA.Expression>;
    using AstParameters = ReadOnlyCollectionBuilder<MSA.ParameterExpression>;
    
    internal sealed class ScopeBuilder {
        private readonly AstParameters _parameters;
        private readonly int _firstClosureParam;
        private readonly int _localCount;
        private readonly LexicalScope/*!*/ _lexicalScope;
        private readonly ScopeBuilder _parent;

        private readonly AstParameters/*!*/ _hiddenVariables;

        // How many ensure clauses of this scope the statements being transformed are in (see SourceLineMarker.InEnsure).
        internal int EnsureDepth;

        // The line the frame reports at the point being transformed: the last statement's, or a call's within a statement
        // that spans lines (AstGenerator.AddCallLine); -1 when control flow has made it unknown.
        internal int CurrentLine = -1;

        // constant access site cache variables:
        private MSA.ParameterExpression _csCacheVariable;
        private MSA.ParameterExpression _csValueVariable;

        // defined? site cache variables:
        private MSA.ParameterExpression _dcsCacheVariable;

        // Local variables that hold on the closures used within this scope.
        // Closure #0 stores the parent scope's local variables, closure #1 stores grand parent scope's locals, etc.
        private List<MSA.ParameterExpression> _closures;
        private ScopeBuilder _outermostClosureReferredTo;

        // Stores this scope's local variables.
        private readonly MSA.ParameterExpression/*!*/ _localsTuple;
        
#if DEBUG
        private static int _Id;
        private int _id;
#endif

        public ScopeBuilder(int localCount, ScopeBuilder parent, LexicalScope/*!*/ lexicalScope)
            : this(null, -1, localCount, parent, lexicalScope) {
        }

        public ScopeBuilder(AstParameters parameters, int firstClosureParam, int localCount, 
            ScopeBuilder parent, LexicalScope/*!*/ lexicalScope) {
            Debug.Assert(parent == null || parent.LexicalScope == lexicalScope.OuterScope);
#if DEBUG
            _id = Interlocked.Increment(ref _Id);
#endif
            _parent = parent;
            _parameters = parameters;
            _localCount = localCount;
            _firstClosureParam = firstClosureParam;
            _lexicalScope = lexicalScope;
            _hiddenVariables = new AstParameters();
            _localsTuple = DefineHiddenVariable("#locals", MakeLocalsTupleType());
            _outermostClosureReferredTo = this;
        }

        private Type/*!*/ MakeLocalsTupleType() {
            // Note: The actual tuple type might be a subclass of the type used here. Accesses to the additional fields would need to down-cast.
            // This will only happen if a hidden lifted variable is defined, which is needed only for flip-flop operator so far.
            return RubyOps.MakeObjectTupleType(LiftedVisibleVariableCount);            
        }

        /// <summary>
        /// The tuple variable that holds each lexical depth's locals, for the depths this
        /// scope has already reached for: its own #locals, and one #closureN per outer scope
        /// something in it has read. -X:OSR hands these to an outlined loop so that it can
        /// address the locals directly.
        /// </summary>
        internal IEnumerable<KeyValuePair<int, MSA.ParameterExpression>>/*!*/ TupleVariablesByDepth {
            get {
                yield return new KeyValuePair<int, MSA.ParameterExpression>(_lexicalScope.Depth, _localsTuple);
                if (_closures != null) {
                    for (int i = 0; i < _closures.Count; i++) {
                        yield return new KeyValuePair<int, MSA.ParameterExpression>(_lexicalScope.Depth - i - 1, _closures[i]);
                    }
                }
            }
        }

        internal int LexicalDepth {
            get { return _lexicalScope.Depth; }
        }

        // whether anything in the scope reads an outer scope's locals (see GetClosure)
        internal bool HasClosures {
            get { return _closures != null; }
        }

        internal MSA.ParameterExpression/*!*/ LocalsTupleVariable {
            get { return _localsTuple; }
        }

        internal ScopeBuilder Parent {
            get { return _parent; }
        }

        // how often the code assigns each local of the scope, by slot (AstGenerator.GetLocalAssignments)
        private Dictionary<int, LocalAssignmentCount> _localAssignments;

        internal LocalAssignmentCount/*!*/ GetLocalAssignments(int closureIndex) {
            LocalAssignmentCount result;
            if (_localAssignments == null) {
                _localAssignments = new Dictionary<int, LocalAssignmentCount>();
            } else if (_localAssignments.TryGetValue(closureIndex, out result)) {
                return result;
            }
            return _localAssignments[closureIndex] = new LocalAssignmentCount();
        }

        internal LexicalScope/*!*/ LexicalScope {
            get { return _lexicalScope; }
        }

        internal MSA.ParameterExpression/*!*/ GetClosure(int definitionDepth) {
            Debug.Assert(definitionDepth >= 0);
            
            int delta = _lexicalScope.Depth - definitionDepth - 1;
            if (delta == -1) {
                return _localsTuple;
            }

            if (_closures == null) {
                _closures = new List<MSA.ParameterExpression>();
            }

            while (delta >= _closures.Count) {
                // next closure builder that hasn't been accessed yet:
                _outermostClosureReferredTo = _outermostClosureReferredTo.Parent;
                _closures.Add(DefineHiddenVariable("#closure" + delta, _outermostClosureReferredTo._localsTuple.Type));
            }
            return _closures[delta];
        }

        public MSA.ParameterExpression/*!*/ DefineHiddenVariable(string/*!*/ name, Type/*!*/ type) {
#if DEBUG
            name += "_" + _id + "_" + _hiddenVariables.Count;
#endif
            return AddHidden(Ast.Variable(type, name));
        }

        public MSA.ParameterExpression/*!*/ AddHidden(MSA.ParameterExpression/*!*/ variable) {
            _hiddenVariables.Add(variable);
            return variable;
        }

        public void GetConstantSiteCacheVariables(out MSA.ParameterExpression/*!*/ cacheVar, out MSA.ParameterExpression/*!*/ valueVar) {
            if (_csCacheVariable == null) {
                _csCacheVariable = DefineHiddenVariable("c_site", typeof(ConstantSiteCache));
                _csValueVariable = DefineHiddenVariable("c_value", typeof(object));
            }
            cacheVar = _csCacheVariable;
            valueVar = _csValueVariable;
        }

        public void GetIsDefinedConstantSiteCacheVariables(out MSA.ParameterExpression/*!*/ cacheVar) {
            if (_dcsCacheVariable == null) {
                _dcsCacheVariable = DefineHiddenVariable("dc_site", typeof(IsDefinedConstantSiteCache));
            }
            cacheVar = _dcsCacheVariable;
        }

        private int LiftedVisibleVariableCount {
            get { return (_parameters != null ? _parameters.Count - _firstClosureParam : 0) + _localCount; }
        }

        public MSA.Expression/*!*/ GetVariableAccessor(int definitionLexicalDepth, int closureIndex) {
            Debug.Assert(definitionLexicalDepth >= 0);
            Debug.Assert(closureIndex >= 0);

            return GetVariableAccessor(GetClosure(definitionLexicalDepth), closureIndex);
        }

        public static MSA.Expression/*!*/ GetVariableAccessor(MSA.Expression/*!*/ tupleVariable, int tupleFieldIndex) {
            MSA.Expression accessor = tupleVariable;

            foreach (var property in GetAccessPath(tupleVariable.Type, tupleFieldIndex)) {
                accessor = Ast.Property(accessor, property);
            }

            return accessor;
        }

        // The properties that reach each slot of a locals tuple type, looked up once per type and
        // slot. MutableTuple.GetAccessPath finds them by name every time, and every local variable
        // reference the compiler transforms asks for one - a method with a hundred locals spent
        // most of its transform there.
        private static readonly ConcurrentDictionary<Type, PropertyInfo[][]>/*!*/ _accessPaths =
            new ConcurrentDictionary<Type, PropertyInfo[][]>();

        private static PropertyInfo/*!*/[]/*!*/ GetAccessPath(Type/*!*/ tupleType, int index) {
            PropertyInfo[][] paths = _accessPaths.GetOrAdd(tupleType, t => new PropertyInfo[MutableTuple.GetSize(t)][]);
            if ((uint)index >= (uint)paths.Length) {
                // what MutableTuple.GetAccessPath says about a slot the tuple does not have
                return new List<PropertyInfo>(MutableTuple.GetAccessPath(tupleType, index)).ToArray();
            }
            PropertyInfo[] path = Volatile.Read(ref paths[index]);
            if (path == null) {
                path = new List<PropertyInfo>(MutableTuple.GetAccessPath(tupleType, index)).ToArray();
                Volatile.Write(ref paths[index], path);
            }
            return path;
        }

        /// <summary>
        /// A new locals tuple. One of more than MutableTuple.MaxSize slots is a tuple of tuples
        /// (MutableTuple.MakeTupleType), and `new' makes only the outer one: the nested ones are
        /// made here as well, or the first store into one of their slots - a method's 127th local
        /// after its parameter - raises a NullReferenceException.
        /// </summary>
        private static MSA.Expression/*!*/ NewTuple(Type/*!*/ tupleType) {
            Type[] items = tupleType.GetGenericArguments();
            MSA.Expression[] args = null;
            for (int i = 0; i < items.Length; i++) {
                if (typeof(MutableTuple).IsAssignableFrom(items[i])) {
                    if (args == null) { args = new MSA.Expression[items.Length]; }
                    args[i] = NewTuple(items[i]);
                }
            }
            if (args == null) {
                return Ast.New(tupleType);
            }
            for (int i = 0; i < items.Length; i++) {
                if (args[i] == null) { args[i] = AstUtils.Constant(null, items[i]); }
            }
            return Ast.New(tupleType.GetConstructor(items), args);
        }

        public MSA.Expression/*!*/ MakeLocalsStorage() {
            return MakeLocalsStorage(null);
        }

        // The tuple of a parked scope the call took (RubyOps.TakeParkedLocals of <paramref name="parked"/>), if it is one of
        // this body's type, every slot nil; a new one otherwise. A flat tuple only: a nested one is made anew.
        private MSA.Expression/*!*/ ReusedOrNewTuple(MSA.Expression parked) {
            if (parked == null || !RubyOps.ParkedTupleEnabled || Array.Exists(_localsTuple.Type.GetGenericArguments(), t => t != typeof(object))) {
                return NewTuple(_localsTuple.Type);
            }
            return Ast.Coalesce(Ast.Call(_TakeParkedLocals.MakeGenericMethod(_localsTuple.Type), parked), NewTuple(_localsTuple.Type));
        }

        private static readonly MethodInfo/*!*/ _TakeParkedLocals = typeof(RubyOps).GetMethod("TakeParkedLocals");

        /// <summary>
        /// The locals storage of a call: a new tuple with the parameters in it - or, given the ParkedProcs the call took
        /// (<paramref name="parked"/>, not null there), the tuple that came with the parked scope (IR_PARKED_TUPLE).
        /// </summary>
        public MSA.Expression/*!*/ MakeLocalsStorage(MSA.Expression parked) {
            // TODO: use a factory instead of Ast.New to improve interpreter perf:
            MSA.Expression result = Ast.Assign(
                _localsTuple, 
                LiftedVisibleVariableCount == 0 ? (MSA.Expression)Ast.Constant(null, _localsTuple.Type) : ReusedOrNewTuple(parked)
            );
            
            if (_parameters != null) {
                var initializers = new AstExpressions();
                initializers.Add(result);
                
                // parameters map to the initial elements of the array:
                for (int i = _firstClosureParam, j = 0; i < _parameters.Count; i++, j++) {
                    initializers.Add(Ast.Assign(GetVariableAccessor(_localsTuple, j), _parameters[i]));
                }

                initializers.Add(_localsTuple);
                result = Ast.Block(initializers);
            }

            return result;
        }

        /// <summary>
        /// Whether a block that reuses its scope (see RubyOps.TakeReusableBlockScope) reuses the
        /// scope's locals tuple too: one of up to 8 locals, cleared when the call finishes.
        /// </summary>
        internal bool HasReusableLocals {
            get {
                int count = LiftedVisibleVariableCount;
                return count > 0 && count <= 8 && _parameters == null;
            }
        }

        /// <summary>
        /// Takes the scope the last call of the block kept (into <paramref name="reusableScope"/>, null if there is
        /// none) and then makes the locals storage: the taken scope's tuple, if the block reuses it, or a new one.
        /// A tuple is only ever reused together with the scope it came from.
        /// </summary>
        public MSA.Expression/*!*/ MakeReusableLocalsStorage(MSA.Expression/*!*/ blockParameter, MSA.ParameterExpression/*!*/ reusableScope,
            bool safePointInBody) {
            var take = Ast.Assign(reusableScope,
                (safePointInBody ? Methods.TakeReusableBlockScopeSafePointInBody : Methods.TakeReusableBlockScope).OpCall(blockParameter));
            if (!HasReusableLocals) {
                return Ast.Block(take, MakeLocalsStorage());
            }
            // (the type test only when there is a tuple to reuse: a block called once has none)
            return Ast.Block(
                take,
                Ast.Assign(_localsTuple, Ast.Coalesce(
                    Ast.Condition(
                        Ast.Equal(reusableScope, AstUtils.Constant(null)),
                        AstUtils.Constant(null, _localsTuple.Type),
                        Ast.TypeAs(Methods.GetReusableLocals.OpCall(reusableScope), _localsTuple.Type)
                    ),
                    Ast.New(_localsTuple.Type)
                ))
            );
        }

        public MSA.Expression/*!*/ MakeClearLocals() {
            Debug.Assert(HasReusableLocals);
            int count = LiftedVisibleVariableCount;
            var result = new AstExpressions(count + 1);
            for (int i = 0; i < count; i++) {
                result.Add(Ast.Assign(GetVariableAccessor(_localsTuple, i), AstUtils.Constant(null)));
            }
            result.Add(AstUtils.Empty());
            return Ast.Block(result);
        }

        #region Register locals

        // The most locals a body keeps in CLR variables (see TryUseRegisterLocals): a flat tuple, and a body that is small.
        private const int MaxRegisterLocals = 16;

        // one CLR variable per slot of the locals tuple, once TryUseRegisterLocals has rewritten a body to use them
        private MSA.ParameterExpression[] _registers;

        /// <summary>
        /// A body that runs without its scope until something asks for one - a scope-free block (BlockDefinition), a light-frame
        /// method (MethodDefinition.TransformLightFrame) - keeps its locals in CLR variables rather than in a MutableTuple allocated
        /// on every call: { |x| x } and `def one(x); yield x; end' allocated one per call for nothing but their parameters. The
        /// tuple is made, with the values the variables hold, together with the scope (<see cref="MaterializeLocals"/>), and from
        /// then on every access goes to the tuple and not to the variable, so that a Binding or a TracePoint hook reading or writing
        /// a local through the scope sees what the body sees, also afterwards. An access is therefore a test of the tuple variable
        /// for null, which is all a body that never makes its scope pays.
        /// Returns the rewritten body, or null if the body uses the tuple in a way this does not rewrite; the entry must then
        /// initialize the variables with <see cref="MakeRegisterLocalsStorage"/> rather than <see cref="MakeLocalsStorage"/>.
        /// </summary>
        internal MSA.Expression TryUseRegisterLocals(MSA.Expression/*!*/ body) {
            int count = LiftedVisibleVariableCount;
            if (count == 0 || count > MaxRegisterLocals || _registers != null) {
                return null;
            }

            var registers = new MSA.ParameterExpression[count];
            for (int i = 0; i < registers.Length; i++) {
                registers[i] = Ast.Variable(typeof(object), "#r" + i);
            }

            var rewriter = new RegisterLocalsRewriter(this, registers);
            var result = rewriter.Visit(body);
            if (rewriter.Failed) {
                _registers = null;
                return null;
            }

            foreach (var register in registers) {
                AddHidden(register);
            }
            return result;
        }

        /// <summary>
        /// The entry of a body <see cref="TryUseRegisterLocals"/> rewrote: no tuple, and the parameters in their variables.
        /// </summary>
        internal MSA.Expression/*!*/ MakeRegisterLocalsStorage() {
            Debug.Assert(_registers != null);
            var result = new AstExpressions();
            result.Add(Ast.Assign(_localsTuple, Ast.Constant(null, _localsTuple.Type)));
            int j = 0;
            if (_parameters != null) {
                for (int i = _firstClosureParam; i < _parameters.Count; i++, j++) {
                    result.Add(Ast.Assign(_registers[j], AstUtils.Convert(_parameters[i], typeof(object))));
                }
            }
            // a local the body has not assigned yet is nil, also where the variable is reused
            for (; j < _registers.Length; j++) {
                result.Add(Ast.Assign(_registers[j], AstUtils.Constant(null)));
            }
            result.Add(AstUtils.Empty());
            return Ast.Block(result);
        }

        /// <summary>
        /// IR_JIT_RESUME_INTERP: the writes of every local of the scope, slot by slot, from <paramref name="value"/> - into the
        /// register variables while a body that uses them has no tuple (<see cref="TryUseRegisterLocals"/>), into the tuple
        /// otherwise - for a resume's dispatch, which is built once the body's variables are final (JitResumeInterp.cs).
        /// </summary>
        internal MSA.Expression/*!*/ AssignLocals(Func<int, MSA.Expression>/*!*/ value) {
            int count = LiftedVisibleVariableCount;
            if (count == 0) {
                return AstUtils.Empty();
            }
            var toTuple = new AstExpressions();
            for (int i = 0; i < count; i++) {
                toTuple.Add(Ast.Assign(GetVariableAccessor(_localsTuple, i), value(i)));
            }
            toTuple.Add(AstUtils.Empty());
            if (_registers == null) {
                return Ast.Block(toTuple);
            }
            var toRegisters = new AstExpressions();
            for (int i = 0; i < count; i++) {
                toRegisters.Add(Ast.Assign(_registers[i], value(i)));
            }
            toRegisters.Add(AstUtils.Empty());
            return Ast.IfThenElse(Ast.Equal(_localsTuple, Ast.Constant(null, _localsTuple.Type)), Ast.Block(toRegisters), Ast.Block(toTuple));
        }

        /// <summary>The name of the local in each slot of the scope's locals tuple.</summary>
        internal string/*!*/[]/*!*/ SlotNames {
            get {
                var names = new string[LiftedVisibleVariableCount];
                foreach (var entry in _lexicalScope) {
                    names[entry.Value.ClosureIndex] = entry.Value.Name;
                }
                return names;
            }
        }

        /// <summary>
        /// The locals tuple of a body that uses register locals, made from the variables the first time it is asked for.
        /// </summary>
        internal MSA.Expression/*!*/ MaterializeLocals() {
            return MaterializeLocals(null);
        }

        // MaterializeLocals for the scope a light frame makes from the parked scope it took (<paramref name="parked"/>): the
        // tuple that came with it, filled from the registers - every slot, so it holds what a new one would.
        internal MSA.Expression/*!*/ MaterializeLocals(MSA.Expression parked) {
            Debug.Assert(_registers != null);
            var result = new AstExpressions();
            result.Add(Ast.Assign(_localsTuple, ReusedOrNewTuple(parked)));
            for (int i = 0; i < _registers.Length; i++) {
                result.Add(Ast.Assign(GetVariableAccessor(_localsTuple, i), _registers[i]));
            }
            result.Add(_localsTuple);
            return Ast.Coalesce(_localsTuple, Ast.Block(result));
        }

        /// <summary>
        /// Turns each access to a slot of the locals tuple into an access to its variable while there is no tuple, and passes the
        /// tuple a scope is made with (CreateBlockScopeLazy, CreateMethodScopeLazy, ReuseParkedScopeLazy) as made on demand. Any other use of the tuple,
        /// or a node it cannot look into, fails the rewrite.
        /// </summary>
        private sealed class RegisterLocalsRewriter : MSA.ExpressionVisitor {
            private readonly ScopeBuilder/*!*/ _scope;
            private readonly MSA.ParameterExpression/*!*/ _tuple;
            private readonly PropertyInfo/*!*/[]/*!*/ _slots;
            private readonly MSA.ParameterExpression/*!*/[]/*!*/ _registers;

            internal bool Failed;

            internal RegisterLocalsRewriter(ScopeBuilder/*!*/ scope, MSA.ParameterExpression/*!*/[]/*!*/ registers) {
                _scope = scope;
                _tuple = scope._localsTuple;
                _registers = registers;
                // MaterializeLocals, which the rewrite calls, reads them
                scope._registers = registers;
                _slots = new PropertyInfo[registers.Length];
                for (int i = 0; i < _slots.Length; i++) {
                    var path = GetAccessPath(_tuple.Type, i);
                    _slots[i] = (path.Length == 1) ? path[0] : null;
                }
            }

            private int GetSlot(MSA.Expression node) {
                var member = node as MSA.MemberExpression;
                if (member == null || member.Expression != _tuple) {
                    return -1;
                }
                int slot = Array.IndexOf(_slots, member.Member as PropertyInfo);
                if (slot < 0) {
                    // a slot past the lifted locals (a hidden one) or a nested tuple
                    Failed = true;
                }
                return slot;
            }

            private MSA.Expression/*!*/ IsTupleMissing() {
                return Ast.Equal(_tuple, AstUtils.Constant(null, _tuple.Type));
            }

            // inside the arguments of a loop's OSR site (see VisitMethodCall)
            private bool _inOsrArguments;

            // The nodes a body uses at several places, rewritten once each and left one node: the scope a light frame makes on
            // demand (MethodDefinition.LightFrame.LazyScope, `#scope ?? (#scope = ...)'), used by every helper of a rescue clause,
            // every call made again with the scope and every TracePoint hook, and the call that makes it, which the frame's filter
            // uses too. Rewritten at each use, the call and the locals tuple made from the registers were built anew there, and
            // were most of the rewrite's cost: a light method with a rescue clause took 1.61M instructions more than with its
            // scope at its first call, 1.34M without the copies.
            private Dictionary<MSA.Expression, MSA.Expression> _shared;

            public override MSA.Expression Visit(MSA.Expression node) {
                if (node == null || _inOsrArguments || node.NodeType != MSA.ExpressionType.Coalesce && !IsScopeMaking(node)) {
                    return base.Visit(node);
                }
                MSA.Expression result;
                if (_shared == null) {
                    _shared = new Dictionary<MSA.Expression, MSA.Expression>();
                } else if (_shared.TryGetValue(node, out result)) {
                    return result;
                }
                result = base.Visit(node);
                _shared[node] = result;
                return result;
            }

            // a call that makes a scope on demand, with the locals tuple (see VisitMethodCall)
            private static bool IsScopeMaking(MSA.Expression/*!*/ node) {
                var call = node as MSA.MethodCallExpression;
                return call != null && call.Object == null && (call.Method == Methods.CreateBlockScopeLazy ||
                    call.Method == Methods.CreateMethodScopeLazy || call.Method == Methods.ReuseParkedScopeLazy);
            }

            protected override MSA.Expression/*!*/ VisitParameter(MSA.ParameterExpression/*!*/ node) {
                if (node == _tuple) {
                    if (_inOsrArguments) {
                        return _scope.MaterializeLocals();
                    }
                    Failed = true;
                }
                return node;
            }

            protected override MSA.Expression/*!*/ VisitMember(MSA.MemberExpression/*!*/ node) {
                int slot = GetSlot(node);
                if (slot >= 0) {
                    return Ast.Condition(IsTupleMissing(), _registers[slot], node, typeof(object));
                }
                return (node.Expression == _tuple) ? node : base.VisitMember(node);
            }

            protected override MSA.Expression/*!*/ VisitBinary(MSA.BinaryExpression/*!*/ node) {
                int slot = GetSlot(node.Left);
                if (slot >= 0) {
                    if (node.NodeType != MSA.ExpressionType.Assign) {
                        // a compound assignment, which the compiler does not make of a local
                        Failed = true;
                        return node;
                    }
                    var value = Ast.Variable(typeof(object), "#v");
                    return Ast.Block(new[] { value },
                        Ast.Assign(value, AstUtils.Convert(Visit(node.Right), typeof(object))),
                        Ast.Condition(IsTupleMissing(),
                            Ast.Assign(_registers[slot], value),
                            Ast.Assign(node.Left, value),
                            typeof(object)
                        )
                    );
                }
                return base.VisitBinary(node);
            }

            protected override MSA.Expression/*!*/ VisitUnary(MSA.UnaryExpression/*!*/ node) {
                switch (node.NodeType) {
                    case MSA.ExpressionType.PreIncrementAssign:
                    case MSA.ExpressionType.PreDecrementAssign:
                    case MSA.ExpressionType.PostIncrementAssign:
                    case MSA.ExpressionType.PostDecrementAssign:
                        if (GetSlot(node.Operand) >= 0) {
                            Failed = true;
                            return node;
                        }
                        break;
                }
                return base.VisitUnary(node);
            }

            protected override MSA.Expression/*!*/ VisitMethodCall(MSA.MethodCallExpression/*!*/ node) {
                if (IsScopeMaking(node)) {
                    var arguments = new MSA.Expression[node.Arguments.Count];
                    // ReuseParkedScopeLazy's first argument is the ParkedProcs taken, whose tuple the scope's is filled into
                    var parked = (node.Method == Methods.ReuseParkedScopeLazy) ? node.Arguments[0] : null;
                    for (int i = 0; i < arguments.Length; i++) {
                        arguments[i] = (node.Arguments[i] == _tuple) ? _scope.MaterializeLocals(parked) : Visit(node.Arguments[i]);
                    }
                    return Ast.Call(node.Method, arguments);
                }
                if (node.Method == IronRuby.Runtime.Osr.OsrLoopSite.RunMethod) {
                    // -X:OSR: a loop that has taken enough back edges hands its specialized copy the locals tuple, which is
                    // made there as for a scope - once per loop entry that gets that far; `while' in a light frame (a linked
                    // list walk) allocated the tuple on every call for it
                    _inOsrArguments = true;
                    try {
                        return base.VisitMethodCall(node);
                    } finally {
                        _inOsrArguments = false;
                    }
                }
                return base.VisitMethodCall(node);
            }

            protected override MSA.Expression/*!*/ VisitExtension(MSA.Expression/*!*/ node) {
                if (node is TraceLineExpression || node is TraceReturnExpression || node is CompiledFrameExpression || node is Microsoft.Scripting.Ast.LightDynamicExpression) {
                    return base.VisitExtension(node);
                }
                if (node is SourceLineMarker || node is EnterInterpretedFrameExpression || node is CompiledFrameDepthExpression) {
                    return node;
                }
                // a light frame's exception handling (MethodDefinition.LightFrameRewriter.Handling)
                if (node is RubyFilterExpression || node is EnsureGuardExpression || node is Microsoft.Scripting.Ast.FinallyFlowControlExpression) {
                    return base.VisitExtension(node);
                }
                Failed = true;
                return node;
            }
        }

        #endregion

        public MSA.Expression/*!*/ GetVariableNamesExpression() {
            if (LiftedVisibleVariableCount == 0) {
                return Ast.Constant(null, typeof(string[]));
            }

            string[] symbols = new string[LiftedVisibleVariableCount];

            foreach (var var in _lexicalScope) {
                symbols[var.Value.ClosureIndex] = var.Value.Name;
            }

            return Ast.Constant(symbols);
        }

        public MSA.Expression/*!*/ CreateScope(MSA.Expression/*!*/ body) {
            Debug.Assert(_closures == null);
            return Ast.Block(_hiddenVariables, body);
        }

        /// <summary>
        /// CreateScope of a block whose scope is made on demand (BlockDefinition.TransformLightCalls): the scope initializer
        /// may leave the scope null, so the closures - the enclosing scopes' locals - are read from the scope the block was
        /// defined in, <paramref name="parentScope"/>, which is assigned <paramref name="parentInitializer"/> first. That is
        /// the parent the block's scope has when one is made (RubyBlockScope: its Proc's LocalScope).
        /// </summary>
        public MSA.Expression/*!*/ CreateScopeWithParent(MSA.Expression/*!*/ scopeVariable, MSA.Expression/*!*/ scopeInitializer,
            MSA.Expression/*!*/ parentScope, MSA.Expression/*!*/ parentInitializer, MSA.Expression/*!*/ body) {

            var result = new AstExpressions();
            result.Add(Ast.Assign(parentScope, parentInitializer));
            if (_closures != null) {
                MSA.Expression tempScope = (_closures.Count > 1) ? DefineHiddenVariable("#s", typeof(RubyScope)) : null;
                for (int i = 0; i < _closures.Count; i++) {
                    MSA.Expression closureScope = (i == 0) ? parentScope :
                        Ast.Assign(tempScope, Methods.GetParentScope.OpCall(i == 1 ? parentScope : tempScope));
                    result.Add(Ast.Assign(_closures[i], AstUtils.Convert(Methods.GetLocals.OpCall(closureScope), _closures[i].Type)));
                }
            }
            result.Add(Ast.Assign(scopeVariable, scopeInitializer));
            result.Add(body);
            return Ast.Block(_hiddenVariables, result);
        }

        public MSA.Expression/*!*/ CreateScope(MSA.Expression/*!*/ scopeVariable, MSA.Expression/*!*/ scopeInitializer, MSA.Expression/*!*/ body) {
            // #locals variable already assigned (in MakeClosureDefinition).
            // We need to initialize #closureN variables.
            if (_closures != null) {
                if (_closures.Count == 1) {
                    return Ast.Block(_hiddenVariables, Ast.Block(
                        Ast.Assign(
                            _closures[0], 
                            AstUtils.Convert(Methods.GetParentLocals.OpCall(Ast.Assign(scopeVariable, scopeInitializer)), _closures[0].Type)
                        ),
                        body
                    ));
                } else {
                    var result = new AstExpressions();
                    MSA.Expression tempScope = DefineHiddenVariable("#s", typeof(RubyScope));
                    result.Add(Ast.Assign(scopeVariable, scopeInitializer));

                    for (int i = 0; i < _closures.Count; i++) {
                        result.Add(
                            Ast.Assign(
                                _closures[i],
                                AstUtils.Convert(
                                    Methods.GetLocals.OpCall(Ast.Assign(tempScope, Methods.GetParentScope.OpCall(i == 0 ? scopeVariable : tempScope))), 
                                    _closures[i].Type
                                )
                            )
                        );
                    }
                    result.Add(body);
                    return Ast.Block(_hiddenVariables, result);
                }
            } else {
                return Ast.Block(_hiddenVariables, Ast.Block(Ast.Assign(scopeVariable, scopeInitializer), body));
            }
        }
    }
}
