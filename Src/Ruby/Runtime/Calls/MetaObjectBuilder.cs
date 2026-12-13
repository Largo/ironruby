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

using System.Linq.Expressions;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Scripting.Utils;
using IronRuby.Builtins;
using IronRuby.Compiler;

namespace IronRuby.Runtime.Calls {
    using Ast = Expression;
    using AstExpressions = ReadOnlyCollectionBuilder<Expression>;
    using AstUtils = Microsoft.Scripting.Ast.Utils;

    public sealed class MetaObjectBuilder {
        // RubyContext the site binder is bound to or null if it is unbound.
        private readonly RubyContext _siteContext;

        private Expression _condition;
        private BindingRestrictions/*!*/ _restrictions;
        private Expression _result;
        private AstExpressions _initializations;
        private List<ParameterExpression> _temps;
        private bool _error;
        private bool _arityError;
        private bool _treatRestrictionsAsConditions;

        internal MetaObjectBuilder(RubyMetaBinder/*!*/ binder, DynamicMetaObject/*!*/[]/*!*/ arguments)
            : this(binder.Context, (DynamicMetaObject)null, arguments) {
        }

        internal MetaObjectBuilder(IInteropBinder/*!*/ binder, DynamicMetaObject target, params DynamicMetaObject/*!*/[]/*!*/ arguments)
            : this(binder.Context, target, arguments) {
        }

        internal MetaObjectBuilder(DynamicMetaObject target, params DynamicMetaObject/*!*/[]/*!*/ arguments)
            : this((RubyContext)null, target, arguments) {
        }

        private MetaObjectBuilder(RubyContext siteContext, DynamicMetaObject target, DynamicMetaObject/*!*/[]/*!*/ arguments) {
            var restrictions = BindingRestrictions.Combine(arguments);
            if (target != null) {
                restrictions = target.Restrictions.Merge(restrictions);
            }

            _restrictions = restrictions;
            _siteContext = siteContext;
        }

        private void Clear() {
            _condition = null;
            _restrictions = BindingRestrictions.Empty;
            _result = null;
            _initializations = null;
            _error = false;
            _arityError = false;
            _treatRestrictionsAsConditions = false;
        }

        public bool Error {
            get { return _error; }
        }

        public Expression Result {
            get { return _result; }
            set { 
                _result = value;
                _error = false;
            }
        }

        public ParameterExpression BfcVariable { get; set; }

        /// <summary>
        /// Set if the rule being built is to be shared by receivers of several classes (see <see cref="RuleVersionSet"/>).
        /// Taken by the first target type test of a method call.
        /// </summary>
        internal RuleVersionSet TargetVersionSet { get; set; }

        /// <summary>
        /// A rule builder sets this up if the resulting rule is required to be wrapped in a non-local control flow handler.
        /// This delegate must be called exactly once (<see cref="BuildControlFlow"/> method).
        /// </summary>
        public Action<MetaObjectBuilder, CallArguments> ControlFlowBuilder { get; set; }

        public bool TreatRestrictionsAsConditions {
            get { return _treatRestrictionsAsConditions; }
            set { _treatRestrictionsAsConditions = value; }
        }

        internal DynamicMetaObject/*!*/ CreateMetaObject(DynamicMetaObjectBinder/*!*/ action) {
            return CreateMetaObject(action, action.ReturnType);
        }

        internal DynamicMetaObject/*!*/ CreateMetaObject(DynamicMetaObjectBinder/*!*/ binder, Type/*!*/ returnType) {
            Debug.Assert(ControlFlowBuilder == null, "Control flow required but not built");

            var restrictions = _restrictions;
            // A rule's error is made by its factory and thrown at once, so nothing can have kept it: its catch-site walk may wait for it
            // to be exposed (RubyExceptionData.MarkUnkept; perf/unkept: a rescued arity error was 26 us, a raise in Ruby 5)
            var expr = _error
                ? Ast.Throw(RubyExceptionData.UnkeptLibraryErrors
                    ? Ast.Call(typeof(RubyExceptionData).GetMethod("MarkUnkept"), AstUtils.Convert(_result, typeof(Exception)))
                    : _result, returnType)
                : AstUtils.Convert(_result, returnType);

            if (_condition != null) {
                var deferral = binder.GetUpdateExpression(returnType);
                expr = Ast.Condition(_condition, expr, deferral);
            }

            if (_temps != null || _initializations != null) {
                AddInitialization(expr);
                if (_temps != null) {
                    expr = Ast.Block(_temps, _initializations);
                } else {
                    expr = Ast.Block(_initializations);
                }
            }

            Clear();
            RubyBinder.DumpRule(binder, restrictions, expr);
            return new DynamicMetaObject(expr, restrictions);
        }

        public ParameterExpression/*!*/ GetTemporary(Type/*!*/ type, string/*!*/ name) {
            return AddTemporary(Ast.Variable(type, name));
        }

        private ParameterExpression/*!*/ AddTemporary(ParameterExpression/*!*/ variable) {
            if (_temps == null) {
                _temps = new List<ParameterExpression>();
            }

            _temps.Add(variable);
            return variable;
        }

        internal void AddInitialization(Expression/*!*/ expression) {
            if (_initializations == null) {
                _initializations = new AstExpressions();
            }

            _initializations.Add(expression);
        }

        public void BuildControlFlow(CallArguments/*!*/ args) {
            if (ControlFlowBuilder != null) {
                ControlFlowBuilder(this, args);
                ControlFlowBuilder = null;
            }
        }

        #region Result

        public void SetError(Expression/*!*/ expression) {
            Assert.NotNull(expression);
            Debug.Assert(!_error, "Error already set");

            _result = expression;
            _error = true;
        }

        /// <summary>
        /// An ArgumentError for the wrong number of arguments, or an error for arguments none of a library method's overloads
        /// takes, which MRI raises in the frame of the method that was called (see <see cref="AddCalleeFrame"/>).
        /// </summary>
        public void SetArityError(Expression/*!*/ expression) {
            SetError(expression);
            _arityError = true;
        }

        public void SetWrongNumberOfArgumentsError(int actual, int expected) {
            SetArityError(Methods.MakeWrongNumberOfArgumentsError.OpCall(AstUtils.Constant(actual), AstUtils.Constant(expected)));
        }

        /// <summary>
        /// MRI raises an ArgumentError for the wrong number of arguments from the method that was
        /// called: its backtrace starts with that method's frame, at its `def' for a Ruby method,
        /// at the call for a library one (as for any C method); error_highlight then shows both the
        /// caller and the callee. Here the arity is checked by the call site, so the frame is put
        /// on the error.
        /// </summary>
        /// <summary>
        /// The frame label of a library method (or a CLR one) that raises an error before its body runs, or null for another
        /// kind of method.
        /// </summary>
        internal static string GetLibraryFrameLabel(RubyMemberInfo/*!*/ method, string/*!*/ name) {
            if (method is RubyMethodGroupBase || method is RubyLibraryMethodInfo) {
                if (method is RubyMethodGroupBase group && IsHidden(group)) {
                    // a method that leaves no frame (Kernel#send, which MRI calls in its caller's) raises in its caller's
                    return null;
                }
                // the method's own name, as MRI's C method frame has it, not an alias's: 'String#length' for `alias len length'
                string original = method.OriginalName ?? name;
                if (RubyModule.IsHelperName(original) || RubyModule.IsHelperName(name)) {
                    // an alias the Ruby half of the library calls (File#__ir_initialize__, from the prelude's File#initialize):
                    // that method's own frame stands for it, as MRI's C function is
                    return null;
                }
                return IronRuby.Compiler.Ast.MethodDefinition.QualifyFrameLabel(original, method.DeclaringModule);
            }
            return null;
        }

        private static bool IsHidden(RubyMethodGroupBase/*!*/ group) {
            foreach (var overload in group.MethodBases) {
                var info = overload.ReflectionInfo;
                if (info == null || !info.IsDefined(typeof(RubyStackTraceHiddenAttribute), false)) {
                    return false;
                }
            }
            return group.MethodBases.Length > 0;
        }

        /// <summary>
        /// The method the rule calls and the name it is called by, while its call is built: the conversions of its arguments
        /// raise their errors in its frame (RubyOverloadResolver.Convert).
        /// </summary>
        internal RubyMemberInfo Callee { get; set; }
        internal string CalleeName { get; set; }

        // the frame label of what the rule calls when it is no method (a constructor), or null
        private string _calleeLabel;

        internal string GetCalleeFrameLabel() {
            return _calleeLabel ?? (Callee != null ? GetLibraryFrameLabel(Callee, CalleeName) : null);
        }

        /// <summary>
        /// The rule calls a CLR constructor or factory for Class#new, which MRI's frame names `Exception#initialize': its
        /// arity errors and argument conversion errors are raised in that frame (see <see cref="AddCalleeFrame(string)"/>).
        /// </summary>
        internal void SetCalleeLabel(string/*!*/ label) {
            Callee = null;
            CalleeName = null;
            _calleeLabel = label;
        }

        /// <summary>
        /// The frame of a wrong number of arguments of what <see cref="SetCalleeLabel"/> named.
        /// </summary>
        internal void AddCalleeFrame(string/*!*/ label) {
            if (!_error || !_arityError) {
                return;
            }
            _arityError = false;
            SetCalleeFrame(null, 0, label);
        }

        private void SetCalleeFrame(string file, int line, string/*!*/ label) {
            _result = Methods.SetCalleeFrame.OpCall(
                AstUtils.Convert(_result, typeof(Exception)), AstUtils.Constant(file, typeof(string)), AstUtils.Constant(line), AstUtils.Constant(label)
            );
        }

        internal void AddCalleeFrame(RubyMemberInfo/*!*/ method, string/*!*/ name) {
            if (!_error || !_arityError) {
                return;
            }
            _arityError = false;

            string file = null;
            int line = 0;
            string label;
            if (method is RubyMethodInfo rubyMethod) {
                label = IronRuby.Compiler.Ast.MethodDefinition.QualifyFrameLabel(rubyMethod.DefinitionName, rubyMethod.BodyModule);
                if (rubyMethod.Document != null && !RubyStackTraceBuilder.IsInternalFile(rubyMethod.Document.FileName)) {
                    file = rubyMethod.Document.FileName;
                    line = rubyMethod.SourceSpan.Start.Line;
                }
            } else if ((label = GetLibraryFrameLabel(method, name)) == null) {
                return;
            }
            SetCalleeFrame(file, line, label);
        }

        public void SetMetaResult(DynamicMetaObject/*!*/ metaResult, CallArguments/*!*/ args) {
            // TODO: 
            // Should NormalizeArguments return a struct that provides us an information whether to treat particular argument's restrictions as conditions?
            // The splatted array is stored in a local. Therefore we cannot apply restrictions on it.
            SetMetaResult(metaResult, args.Signature.HasSplattedArgument);
        }

        public void SetMetaResult(DynamicMetaObject/*!*/ metaResult, bool treatRestrictionsAsConditions) {
            Result = metaResult.Expression;
            if (treatRestrictionsAsConditions || _treatRestrictionsAsConditions) {
                AddCondition(metaResult.Restrictions.ToExpression());
            } else {
                Add(metaResult.Restrictions);
            }
        }

        #endregion

        #region Restrictions

        public void AddObjectTypeRestriction(object value, Expression/*!*/ expression) {
            if (value == null) {
                AddRestriction(Ast.Equal(expression, AstUtils.Constant(null)));
            } else {
                AddTypeRestriction(value.GetType(), expression);
            }
        }

        public void AddTypeRestriction(Type/*!*/ type, Expression/*!*/ expression) {
            if (_treatRestrictionsAsConditions) {
                AddCondition(Ast.TypeEqual(expression, type));
            } else if (expression.Type != type || !type.IsSealed) {
                Add(BindingRestrictions.GetTypeRestriction(expression, type));
            }
        }

        public void AddRestriction(Expression/*!*/ restriction) {
            if (_treatRestrictionsAsConditions) {
                AddCondition(restriction);
            } else {
                Add(BindingRestrictions.GetExpressionRestriction(restriction));
            }
        }

        public void AddRestriction(BindingRestrictions/*!*/ restriction) {
            if (_treatRestrictionsAsConditions) {
                AddCondition(restriction.ToExpression());
            } else {
                Add(restriction);
            }
        }

        private void Add(BindingRestrictions/*!*/ restriction) {
            Debug.Assert(!_treatRestrictionsAsConditions);
            _restrictions = _restrictions.Merge(restriction);
        }

        #endregion

        #region Conditions

        public void AddCondition(Expression/*!*/ condition) {
            Assert.NotNull(condition);
            _condition = (_condition != null) ? Ast.AndAlso(_condition, condition) : condition;
        }

        #endregion

        #region Tests

        public void AddTargetTypeTest(object target, RubyClass/*!*/ targetClass, Expression/*!*/ targetParameter, DynamicMetaObject/*!*/ metaContext,
            IEnumerable<string>/*!*/ resolvedNames) {
            AddTargetTypeTest(target, targetClass, targetParameter, metaContext, resolvedNames, null);
        }

        // The public ImmediateClass getter a rule can call on a Ruby object of the type directly, or null if
        // the type is not visible or has none. Both a property of the type alone, but a reflection lookup and
        // Type.IsVisible (which walks generic arguments and declaring types) at every binding of a call
        // site on a Ruby object - every new class misses its call sites' rules. A weak table, so that a
        // collectible type goes with its assembly.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, StrongBox<MethodInfo>>/*!*/ _directClassGetters =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Type, StrongBox<MethodInfo>>();

        private static MethodInfo GetDirectClassGetter(Type/*!*/ type) {
            StrongBox<MethodInfo> entry;
            if (!_directClassGetters.TryGetValue(type, out entry)) {
                MethodInfo getter = type.GetMethod(Methods.IRubyObject_get_ImmediateClass.Name, BindingFlags.Public | BindingFlags.Instance);
                entry = new StrongBox<MethodInfo>(
                    (type.IsVisible && getter != null && getter.ReturnType == typeof(RubyClass)) ? getter : null
                );
                _directClassGetters.AddOrUpdate(type, entry);
            }
            return entry.Value;
        }

        /// <summary>
        /// If <paramref name="versionSet"/> is given and the target is a Ruby object the rule tests the class version against the set
        /// (and the current version is added to it) instead of against a constant: see <see cref="RuleVersionSet"/>.
        /// </summary>
        internal void AddTargetTypeTest(object target, RubyClass/*!*/ targetClass, Expression/*!*/ targetParameter, DynamicMetaObject/*!*/ metaContext,
            IEnumerable<string>/*!*/ resolvedNames, RuleVersionSet versionSet) {

            // no changes to the module's class hierarchy while building the test:
            targetClass.Context.RequiresClassHierarchyLock();

            // initialization changes the version number, so ensure that the module is initialized:
            targetClass.InitializeMethodsNoLock();

            var context = (RubyContext)metaContext.Value;

            if (target is IRubyObject) {
                Type type = target.GetType();
                AddTypeRestriction(type, targetParameter);
            
                // Ruby objects (get the method directly to prevent interface dispatch):
                MethodInfo classGetter = GetDirectClassGetter(type);
                if (classGetter != null) {
                    if (versionSet != null && versionSet.TryAdd(targetClass.Version.Method)) {
                        // (#{type})target.ImmediateClass.Version.Method in #{versionSet}
                        AddCondition(versionSet.MakeTest(
                            Ast.Field(Ast.Field(Ast.Call(Ast.Convert(targetParameter, type), classGetter), Fields.RubyModule_Version), Fields.VersionHandle_Method),
                            targetClass.Version.Method, targetParameter
                        ));
                        return;
                    }

                    AddCondition(
                        // (#{type})target.ImmediateClass.Version.Method == #{immediateClass.Version.Method}
                        Ast.Equal(
                            Ast.Field(
                                Ast.Field(
                                    Ast.Call(Ast.Convert(targetParameter, type), classGetter), 
                                    Fields.RubyModule_Version
                                ),
                                Fields.VersionHandle_Method
                            ),
                            AstUtils.Constant(targetClass.Version.Method)
                        )
                    );
                    return;
                }

                // TODO: explicit iface-implementation
                throw new NotSupportedException("Type implementing IRubyObject should be visible and have ImmediateClass getter");
            }

            AddRuntimeTest(metaContext);

            // singleton nil:
            if (target == null) {
                AddRestriction(Ast.Equal(targetParameter, AstUtils.Constant(null)));
                AddVersionTest(context.NilClass, versionSet);
                return;
            }

            // singletons true, false:
            if (target is bool) {
                AddRestriction(Ast.AndAlso(
                    Ast.TypeIs(targetParameter, typeof(bool)),
                    Ast.Equal(Ast.Convert(targetParameter, typeof(bool)), AstUtils.Constant(target))
                ));

                AddVersionTest((bool)target ? context.TrueClass : context.FalseClass);
                return;
            }

            // An object of a sealed CLR type whose class is a Ruby subclass of that type (a Thread subclass):
            if (targetClass.GetNonSingletonClass().IsRubyClass) {
                AddTypeRestriction(target.GetType(), targetParameter);
                AddCondition(Methods.IsAdoptedClrRuleValid.OpCall(
                    metaContext.Expression,
                    targetParameter,
                    AstUtils.Constant(targetClass),
                    AstUtils.Constant(targetClass.Version.Method)
                ));
                return;
            }

            var nominalClass = targetClass.NominalClass;

            Debug.Assert(!nominalClass.IsSingletonClass);
            Debug.Assert(!nominalClass.IsRubyClass);

            // Do we need a singleton check? (Always, once some object of the type has a Ruby subclass as its class.)
            if (!nominalClass.HasAdoptedInstances && (nominalClass.ClrSingletonMethods == null ||
                CollectionUtils.TrueForAll(resolvedNames, (methodName) => !nominalClass.ClrSingletonMethods.ContainsKey(methodName)))) {

                // no: there is no singleton subclass of target class that defines any method being called:
                AddTypeRestriction(target.GetType(), targetParameter);
                AddVersionTest(targetClass, versionSet);

            } else if (targetClass.IsSingletonClass) {

                // yes: check whether the incoming object is a singleton and the singleton has the right version:
                AddTypeRestriction(target.GetType(), targetParameter);
                AddCondition(Methods.IsClrSingletonRuleValid.OpCall(
                    metaContext.Expression,
                    targetParameter,
                    AstUtils.Constant(targetClass.Version.Method)
                ));

            } else {

                // yes: check whether the incoming object is NOT a singleton and the class has the right version:
                AddTypeRestriction(target.GetType(), targetParameter);
                AddCondition(Methods.IsClrNonSingletonRuleValid.OpCall(
                    metaContext.Expression, 
                    targetParameter,
                    Ast.Constant(targetClass.Version),
                    AstUtils.Constant(targetClass.Version.Method)
                ));
            }
        }

        private void AddRuntimeTest(DynamicMetaObject/*!*/ metaContext) {
            Assert.NotNull(metaContext);

            // check for runtime (note that the module's runtime could be different from the call-site runtime):
            if (_siteContext == null) {
                // TODO: use holder
                AddRestriction(Ast.Equal(metaContext.Expression, AstUtils.Constant(metaContext.Value)));
            } else if (_siteContext != metaContext.Value) {
                throw new InvalidOperationException("Runtime-bound site called from a different runtime");
            }
        }

        internal void AddVersionTest(RubyClass/*!*/ cls) {
            cls.Context.RequiresClassHierarchyLock();

            // check for module version (do not burn a module reference to the rule):
            AddCondition(Ast.Equal(Ast.Field(AstUtils.Constant(cls.Version), Fields.VersionHandle_Method), AstUtils.Constant(cls.Version.Method)));
        }

        private void AddVersionTest(RubyClass/*!*/ cls, RuleVersionSet versionSet) {
            if (versionSet != null && versionSet.TryAdd(cls.Version.Method)) {
                // #{cls.Version}.Method in #{versionSet}
                AddCondition(versionSet.MakeTest(Ast.Field(AstUtils.Constant(cls.Version), Fields.VersionHandle_Method), cls.Version.Method));
            } else {
                AddVersionTest(cls);
            }
        }

        internal void AddSplattedArgumentTest(IList/*!*/ value, Expression/*!*/ expression, bool ruby2Keywords, out int listLength, out ParameterExpression/*!*/ listVariable) {
            AddSplattedArgumentTest(value, expression, -1, ruby2Keywords, out listLength, out listVariable);
        }

        /// <param name="minLength">
        /// -1 for a rule that holds for lists of the value's length only; otherwise the least length the rule holds for: one whose
        /// callee takes the list's tail into its rest parameter, whatever its length (see ArgsBuilder.AddCallArguments). Without it a
        /// site whose list grows at every call - `f(n - 1, *a, n)' recursing - built a rule for each length and never hit one.
        /// </param>
        /// <param name="ruby2Keywords">
        /// Whether a ruby2_keywords hash ending the list is made keyword arguments again: only at a splat written in Ruby
        /// source without a `**' (RubyCallFlags.HasRuby2KeywordsSplat).
        /// </param>
        internal void AddSplattedArgumentTest(IList/*!*/ value, Expression/*!*/ expression, int minLength, bool ruby2Keywords, out int listLength, out ParameterExpression/*!*/ listVariable) {
            // Every splatted call comes through here, whoever built the list - `f(*args)' in Ruby
            // source, Kernel#send, an Enumerator replaying the arguments it was made with. A hash
            // a ruby2_keywords method is carrying goes back to being keyword arguments at exactly
            // this point, and nowhere else. The list keeps its length, so the rule below is
            // unaffected.
            listVariable = GetTemporary(typeof(IList), "#list");
            Expression assignment = Ast.Assign(listVariable, ruby2Keywords ?
                Methods.SplatRuby2Keywords.OpCall(AstUtils.Convert(expression, typeof(IList))) :
                AstUtils.Convert(expression, typeof(IList))
            );

            listLength = value.Count;
            var count = Ast.Property(assignment, typeof(ICollection).GetDeclaredProperty("Count"));
            Debug.Assert(minLength <= value.Count);
            AddCondition((minLength >= 0) ?
                Ast.GreaterThanOrEqual(count, AstUtils.Constant(minLength)) :
                Ast.Equal(count, AstUtils.Constant(value.Count))
            );
        }

        #endregion
    }
}
