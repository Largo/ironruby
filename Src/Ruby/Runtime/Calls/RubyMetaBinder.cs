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

#if FEATURE_CORE_DLR
using System.Linq.Expressions;
#else
using Microsoft.Scripting.Ast;
#endif

using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Scripting.Utils;
using Microsoft.Scripting;
using Microsoft.Scripting.Interpreter;
using Microsoft.Scripting.Runtime;

namespace IronRuby.Runtime.Calls {
	using AstUtils = Microsoft.Scripting.Ast.Utils;
    using Ast = Expression;

    public abstract class RubyMetaBinder : DynamicMetaObjectBinder, ILightCallSiteBinder, IExpressionSerializable {
        /// <summary>
        /// Cross-runtime checks are emitted if the action is not bound to the context.
        /// </summary>
        private RubyContext _context;

        protected RubyMetaBinder(RubyContext context) {
            _context = context;
        }
        
        internal RubyContext Context { 
            get { return _context; }
            set {
                Debug.Assert(_context == null);
                _context = value; 
            }
        }

        bool ILightCallSiteBinder.AcceptsArgumentArray {
            get { return true; }
        }

        public abstract RubyCallSignature Signature { get; }

        protected abstract bool Build(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, bool defaultFallback);
        public abstract Expression CreateExpression();

        // TEMP-BINDSTATS
        internal static readonly bool BindStatsEnabled = Environment.GetEnvironmentVariable("IRONRUBY_BINDSTATS") != null;
        private static readonly Dictionary<string, Dictionary<string, int>> _bindStats = new Dictionary<string, Dictionary<string, int>>();
        private static bool _bindStatsHooked, _bindStatsReset;
        private void RecordBind(object[] args) {
            int ti = (Signature.HasScope || _context == null) ? 1 : 0;
            object target = ti < args.Length ? args[ti] : null;
            if (target is ArgumentArray) target = null;
            string cls;
            try { cls = target == null ? "nil" : (target is IronRuby.Builtins.RubyModule m ? "module:" + m.Name : target.GetType().Name + (target is IRubyObject ro ? ":" + ro.ImmediateClass.Name : "")); } catch { cls = "?"; }
            string key = GetType().Name + " " + ToString();
            if (!_bindStatsReset && System.IO.File.Exists(Environment.GetEnvironmentVariable("IRONRUBY_BINDSTATS") + ".reset")) {
                _bindStatsReset = true;
                ResetBindStats();
            }
            lock (_bindStats) {
                if (!_bindStatsHooked) {
                    _bindStatsHooked = true;
                    AppDomain.CurrentDomain.ProcessExit += (s, e) => DumpBindStats();
                }
                Dictionary<string, int> d;
                if (!_bindStats.TryGetValue(key, out d)) _bindStats[key] = d = new Dictionary<string, int>();
                d.TryGetValue(cls, out int n);
                d[cls] = n + 1;
            }
        }
        public static void ResetBindStats() { lock (_bindStats) { _bindStats.Clear(); } }
        private static void DumpBindStats() {
            var path = Environment.GetEnvironmentVariable("IRONRUBY_BINDSTATS");
            List<KeyValuePair<string, Dictionary<string, int>>> list;
            lock (_bindStats) { list = new List<KeyValuePair<string, Dictionary<string, int>>>(_bindStats); }
            list.Sort((a, b) => Sum(b.Value).CompareTo(Sum(a.Value)));
            var sb = new StringBuilder();
            int total = 0; foreach (var e in list) total += Sum(e.Value);
            sb.AppendLine("total binds: " + total + " binders: " + list.Count);
            for (int i = 0; i < Math.Min(120, list.Count); i++) {
                var e = list[i];
                var cl = new List<KeyValuePair<string, int>>(e.Value);
                cl.Sort((a, b) => b.Value.CompareTo(a.Value));
                var cs = new StringBuilder();
                for (int j = 0; j < Math.Min(6, cl.Count); j++) cs.Append(cl[j].Key).Append('=').Append(cl[j].Value).Append(' ');
                sb.AppendLine(Sum(e.Value) + "\t" + e.Value.Count + "cls\t" + e.Key + "\t" + cs);
            }
            System.IO.File.WriteAllText(path, sb.ToString());
        }
        private static int Sum(Dictionary<string, int> d) { int n = 0; foreach (var v in d.Values) n += v; return n; }
        // /TEMP-BINDSTATS

        public sealed override T BindDelegate<T>(CallSite<T> site, object[] args) {
            if (BindStatsEnabled) RecordBind(args);
            object firstArg = args[0];
            ArgumentArray argArray = firstArg as ArgumentArray;
            Type delegateType = typeof(T);
            T result;

            if (argArray != null) {
                firstArg = argArray.GetArgument(0);
            } else {
                object precompiled = BindPrecompiled(delegateType, args);
                if (precompiled != null) {
                    result = (T)precompiled;
                    CacheTarget(result);
                    return result;
                }
            }

            RubyContext context = _context ?? ((Signature.HasScope) ? ((RubyScope)firstArg).RubyContext : (RubyContext)firstArg);

            if (context.Options.NoAdaptiveCompilation) {
                return null;
            }

#if DEBUG
            if (RubyOptions.ShowRules) {
	            var sb = new StringBuilder();
	            for (int i = 1; i < args.Length; i++) {
	                sb.Append(RubyUtils.ObjectToMutableString(context, args[i]));
	                sb.Append(", ");
	            }

                Utils.Log(String.Format(
                    "{0}: {1}; {2} <: {3}",
                    this,
                    sb,
                    args.Length > 1 ? context.GetImmediateClassOf(args[1]).DebugName : null,
                    args.Length > 1 ? context.GetImmediateClassOf(args[1]).SuperClass.DebugName : null
                ), "BIND");
            }
#endif
            result = this.LightBind<T>(args, context.Options.CompilationThreshold);
            CacheTarget(result);
            return result;
        }

        /// <summary>
        /// Returns a precompiled rule delegate or null, if not available for the given delegate type and arguments.
        /// </summary>
        protected virtual object BindPrecompiled(Type/*!*/ delegateType, object[]/*!*/ args) {
            return null;
        } 

        public override DynamicMetaObject/*!*/ Bind(DynamicMetaObject/*!*/ scopeOrContextOrTargetOrArgArray, DynamicMetaObject/*!*/[]/*!*/ args) {
            PerfTrack.NoteEvent(PerfTrack.Categories.Binding, "Ruby: " + GetType().Name + Signature.ToString() + ": Bind");

            var callArgs = new CallArguments(_context, scopeOrContextOrTargetOrArgArray, args, Signature);
            var metaBuilder = new MetaObjectBuilder(this, args);

            DynamicMetaObject interopBinding;
            if (IsForeignMetaObject(callArgs.MetaTarget) && (interopBinding = InteropBind(metaBuilder, callArgs)) != null) {
                return interopBinding;
            }

            Build(metaBuilder, callArgs, true);
            return metaBuilder.CreateMetaObject(this);
        }

        protected virtual DynamicMetaObjectBinder GetInteropBinder(RubyContext/*!*/ context, IList<DynamicMetaObject/*!*/>/*!*/ args,
            out MethodInfo postProcessor) {

            postProcessor = null;
            return null;
        }

        private DynamicMetaObject InteropBind(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args) {
            // TODO: argument count limit depends on the binder!

            // TODO: pass block as the last (before RHS arg?) parameter/ignore block if args not accepting block:
            var normalizedArgs = RubyOverloadResolver.NormalizeArguments(metaBuilder, args, 0, Int32.MaxValue);
            if (!metaBuilder.Error) {
                MethodInfo postConverter;
                var interopBinder = GetInteropBinder(args.RubyContext, normalizedArgs, out postConverter);
                if (interopBinder != null) {
                    Type resultType;
                    var result = interopBinder.Bind(args.MetaTarget, ArrayUtils.MakeArray(normalizedArgs));

                    metaBuilder.SetMetaResult(result, args);
                    if (postConverter != null) {
                        // TODO: do better?
                        var paramType = postConverter.GetParameters()[0].ParameterType;

                        metaBuilder.Result = Ast.Call(null, postConverter, AstUtils.Convert(metaBuilder.Result, paramType));
                        resultType = postConverter.ReturnType;
                    } else {
                        resultType = interopBinder.ReturnType;
                    }

                    return metaBuilder.CreateMetaObject(interopBinder, resultType);
                } else {
                    // interop protocol not supported for this binder -> ignore IDO and treat it as a CLR object:
                    return null;
                }
            }
            return metaBuilder.CreateMetaObject(this);
        }

        internal static bool IsForeignMetaObject(DynamicMetaObject/*!*/ metaObject) {
            return metaObject.Value is IDynamicMetaObjectProvider && !(metaObject is RubyMetaObject) || TypeUtils.IsComObjectType(metaObject.LimitType);
        }
    }
}
