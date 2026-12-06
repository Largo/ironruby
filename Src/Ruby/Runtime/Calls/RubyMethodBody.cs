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
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using IronRuby.Builtins;
using IronRuby.Compiler;
using IronRuby.Compiler.Ast;
using Microsoft.Scripting.Utils;
using MethodDeclaration = IronRuby.Compiler.Ast.MethodDefinition;

namespace IronRuby.Runtime.Calls {
    /// <summary>
    /// Represents a Ruby method body AST. Multiple RubyMethodInfos can share the same instance.
    /// </summary>
    public sealed class RubyMethodBody {
        private readonly MethodDeclaration/*!*/ _ast;
        private readonly MSA.SymbolDocumentInfo _document;
        private readonly RubyEncoding/*!*/ _encoding;
        // the Coverage measurement the body was defined under: it is compiled only when first called
        private readonly LineCoverage _coverage;

        private Delegate _delegate;
        private RubyModule _delegateModule;
        private ConditionalWeakTable<RubyModule, Delegate> _moduleVariants;

        internal RubyMethodBody(MethodDeclaration/*!*/ ast, MSA.SymbolDocumentInfo document, RubyEncoding/*!*/ encoding, LineCoverage coverage) {
            Assert.NotNull(ast, encoding);

            _ast = ast;
            _document = document;
            _encoding = encoding;
            _coverage = coverage;
        }

        // Set for a body compiled ahead of time (Util/aot): builds the delegate for a declaring
        // scope and module, in place of transforming the AST - which then carries only the
        // method's header (name, parameters, location), not its body.
        private readonly Func<RubyScope, RubyModule, Delegate> _precompiled;

        // A precompiled method the JIT may specialize: its def's source, which the JIT's AST is parsed from (see Compile).
        private readonly string _jitSource;

        // The label the precompiled body's frames carry, which the compiler worked out from the lexical nesting (see Compile).
        private readonly string _precompiledLabel;

        // The precompiled def has a `while' or `until' loop, which its compiled body runs without OSR (see Compile).
        private readonly bool _precompiledLoops;

        internal RubyMethodBody(MethodDeclaration/*!*/ header, MSA.SymbolDocumentInfo document, RubyEncoding/*!*/ encoding,
            Func<RubyScope, RubyModule, Delegate>/*!*/ precompiled, string jitSource, string label, bool hasLoops)
            : this(header, document, encoding, (LineCoverage)null) {
            _precompiled = precompiled;
            _jitSource = jitSource;
            _precompiledLabel = label;
            _precompiledLoops = hasLoops;
        }

        /// <summary>
        /// Set by Module#ruby2_keywords. It lives on the body rather than on the method info so
        /// that it is shared with every alias of the method, which is what MRI does - marking a
        /// method marks the aliases made of it, before or after.
        /// </summary>
        private bool _ruby2Keywords;

        // What Method#== compares: the body itself, or the body of the method this one was made the same as
        // (RubyMethodInfo.MakeEquivalentTo).
        private RubyMethodBody _equivalenceKey;

        internal RubyMethodBody/*!*/ EquivalenceKey {
            get { return _equivalenceKey ?? this; }
            set { _equivalenceKey = value; }
        }

        public bool Ruby2Keywords {
            get { return _ruby2Keywords; }
            set { _ruby2Keywords = value; }
        }

        public MethodDeclaration Ast { get { return _ast; } }

        /// <summary>
        /// The Coverage measurement this `def' was compiled under, null if it is not measured.
        /// </summary>
        internal LineCoverage Coverage { get { return _coverage; } }

        // Set once the call of this method with a block it ignores has been warned about (or would
        // have been, had warnings been on): MRI warns once per method definition.
        internal bool UnusedBlockReported { get; set; }
        public MSA.SymbolDocumentInfo Document { get { return _document; } }
        public bool HasTarget { get { return _ast.Target != null; } }
        public string/*!*/ Name { get { return _ast.Name; } }

        // The lexical modules the first compilation was made for, when they run through the
        // singleton class of a plain object; null otherwise. See GetDelegate.
        private RubyModule[] _singletonLexicalModules;
        private List<KeyValuePair<RubyModule[], Delegate>> _lexicalVariants;

        private Delegate/*!*/ GetPrimaryDelegate(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            Delegate primary = _delegate;
            if (primary == null) {
                lock (this) {
                    primary = _delegate;
                    if (primary == null) {
                        _singletonLexicalModules = GetObjectSingletonLexicalModules(declaringScope);
                        _delegateModule = declaringModule;
                        _delegate = primary = Compile(declaringScope, declaringModule);
                        WatchLightCompilation(primary);
                    }
                }
            }
            return primary;
        }

        /// <summary>
        /// A compilation of the body for a module other than the one it was first compiled for, kept by the method it was made
        /// for (RubyMethodInfo), as of a generation of the body's compilations.
        /// </summary>
        internal sealed class ModuleVariant {
            internal readonly Delegate/*!*/ Delegate;
            internal readonly int Generation;

            internal ModuleVariant(Delegate/*!*/ compiled, int generation) {
                Delegate = compiled;
                Generation = generation;
            }
        }

        // Moves on (under lock (this)) when the compilations are dropped (SetDefinitionRefinements): a ModuleVariant a method
        // keeps from before is then not used.
        private int _generation;

        /// <summary>
        /// GetDelegate for a method that keeps the compilation for its module in <paramref name="variantCache"/>, instead of the
        /// body's table of compilations by module: a method of the singleton class of each new object (`def o.x' in a loop,
        /// `Class.new { def a; end }') filed one in that table - a weak entry keyed by the module, a dependent GC handle each -
        /// and looked it up under the body's lock for each dispatcher made, though no other method asks for that module's.
        /// </summary>
        internal Delegate GetDelegate(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule, ref ModuleVariant variantCache) {
            var cached = System.Threading.Volatile.Read(ref variantCache);
            if (cached != null && cached.Generation == System.Threading.Volatile.Read(ref _generation)) {
                return cached.Delegate;
            }

            Delegate primary = GetPrimaryDelegate(declaringScope, declaringModule);
            if (declaringModule != _delegateModule && _singletonLexicalModules == null) {
                lock (this) {
                    var result = (++_moduleVariantCount >= ModuleFactoryAfter ? FromModuleFactory(declaringScope, declaringModule) : null)
                        ?? Compile(declaringScope, declaringModule);
                    System.Threading.Volatile.Write(ref variantCache, new ModuleVariant(result, _generation));
                    return result;
                }
            }
            return GetDelegate(declaringScope, declaringModule);
        }

        internal Delegate GetDelegate(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            Delegate primary = GetPrimaryDelegate(declaringScope, declaringModule);

            // The declaring module is baked in as well, and `super' looks up from it. A `def' run
            // for more than one module - `Class.new { def initialize; super; end }' made twice,
            // class_eval in a loop - gets a compilation per module.
            if (declaringModule != _delegateModule && _singletonLexicalModules == null) {
                lock (this) {
                    if (_moduleVariants == null) {
                        _moduleVariants = new ConditionalWeakTable<RubyModule, Delegate>();
                    }
                    Delegate result;
                    if (!_moduleVariants.TryGetValue(declaringModule, out result)) {
                        result = (++_moduleVariantCount >= ModuleFactoryAfter ? FromModuleFactory(declaringScope, declaringModule) : null)
                            ?? Compile(declaringScope, declaringModule);
                        _moduleVariants.Add(declaringModule, result);
                    }
                    return result;
                }
            }

            // The declaring scope is baked into the compiled body, which is shared by every
            // execution of the `def'. For `class << obj' run once per obj (in a loop, a method)
            // each run has its own singleton class, and constants inside the method have to be
            // looked up there, so such a body is compiled once per lexical module chain.
            if (_singletonLexicalModules != null) {
                var modules = GetLexicalModules(declaringScope);
                if (!SameModules(modules, _singletonLexicalModules)) {
                    lock (this) {
                        if (_lexicalVariants == null) {
                            _lexicalVariants = new List<KeyValuePair<RubyModule[], Delegate>>();
                        }
                        foreach (var variant in _lexicalVariants) {
                            if (SameModules(modules, variant.Key)) {
                                return variant.Value;
                            }
                        }
                        var result = Compile(declaringScope, declaringModule);
                        _lexicalVariants.Add(new KeyValuePair<RubyModule[], Delegate>(modules, result));
                        return result;
                    }
                }
            }

            return primary;
        }

        #region Compiled-body forwarding

        // The primary delegate starts out as the light compiler's interpreted LightLambda, which goes
        // on standing in front of the IL it compiles after a few dozen calls: every call through it is
        // one more delegate hop plus a cast of the compiled delegate. Precompiled dispatchers made
        // while the body was interpreted are recorded here and pointed at the compiled delegate when
        // it arrives; later binds get it from GetDelegate. Rules already built keep the LightLambda,
        // which forwards correctly - just not as cheaply.
        private Delegate _interpretedDelegate;
        private List<MethodDispatcher> _interpretedDispatchers;
        private Delegate _compiledFrom, _compiledTo;

        private void WatchLightCompilation(Delegate/*!*/ primary) {
            var light = primary.Target as Microsoft.Scripting.Interpreter.LightLambda;
            if (light != null) {
                _interpretedDelegate = primary;
                light.Compile += (sender, e) => OnLightCompiled(primary, e.Compiled);
                return;
            }
            // a precompiled body compiled from its source once it is hot: its dispatchers are pointed at the new body as a
            // LightLambda's are at its compiled code (set before the stub can fire: GetDelegate has not returned it yet)
            var tier = primary.Target as PrecompiledTierStub;
            if (tier != null) {
                _interpretedDelegate = primary;
                tier.Compiled = compiled => OnLightCompiled(primary, compiled);
            }
        }

        /// <summary>
        /// The def of a precompiled body compiled from its source, for <see cref="PrecompiledTierStub"/>; null if its file is no
        /// longer the source the library was compiled from (the precompiled body then stays).
        /// </summary>
        internal Delegate CompileTierUp(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            var source = Precompiled.PrecompiledCode.ParseDefinition(declaringScope.RubyContext, _ast, _encoding,
                _document != null ? _document.FileName : null, "it is hot (IR_AOT_TIER_UP)");
            return (source != null) ? CompileFromSyntaxTree(source, declaringScope, declaringModule) : null;
        }

        private void OnLightCompiled(Delegate/*!*/ interpreted, Delegate/*!*/ compiled) {
            List<MethodDispatcher> dispatchers;
            lock (this) {
                if (_delegate != interpreted || compiled.GetType() != interpreted.GetType()) {
                    return;
                }
                _delegate = compiled;
                _interpretedDelegate = null;
                _compiledFrom = interpreted;
                _compiledTo = compiled;
                dispatchers = _interpretedDispatchers;
                _interpretedDispatchers = null;
            }
            if (dispatchers != null) {
                foreach (var dispatcher in dispatchers) {
                    dispatcher.SetMethod(compiled);
                }
            }
        }

        /// <summary>
        /// Called for each dispatcher made over <paramref name="method"/>, a delegate GetDelegate returned.
        /// </summary>
        internal void RegisterDispatcher(MethodDispatcher/*!*/ dispatcher, Delegate/*!*/ method) {
            // A method the JIT stands in front of: the stub points the dispatcher at what it would call.
            var stub = method.Target as IronRuby.Runtime.Jit.JitStub;
            if (stub != null && method == stub.Trampoline) {
                stub.AddDispatcher(dispatcher);
                return;
            }
            Delegate compiled;
            lock (this) {
                if (method == _interpretedDelegate) {
                    if (_interpretedDispatchers == null) {
                        _interpretedDispatchers = new List<MethodDispatcher>();
                    }
                    _interpretedDispatchers.Add(dispatcher);
                    return;
                }
                if (method != _compiledFrom) {
                    return;
                }
                compiled = _compiledTo;
            }
            // compiled between GetDelegate and here:
            dispatcher.SetMethod(compiled);
        }

        /// <summary>
        /// The JIT settled on the generic body for good (JitStub.Settle): the rules and dispatchers made from
        /// now on call it rather than the trampoline in front of it, which would only ever forward to it.
        /// </summary>
        internal void ReplaceTrampoline(Delegate/*!*/ trampoline, Delegate/*!*/ generic, Delegate/*!*/ best) {
            List<MethodDispatcher> dispatchers = null;
            lock (this) {
                // (the stub calls again with the compiled body when the light compiler makes it later)
                if ((_delegate != trampoline && _delegate != generic) || _delegate == best) {
                    return;
                }
                _delegate = best;
                if (best == generic && _interpretedDelegate == null) {
                    WatchLightCompilation(best);
                } else if (best != generic) {
                    // The compiled body has arrived by way of the stub, ahead of OnLightCompiled, which will find
                    // _delegate moved on and do nothing: what it would have done is done here, or the dispatchers
                    // made over the interpreted body since the stub settled would keep its extra hop for good.
                    _interpretedDelegate = null;
                    if (best.GetType() == generic.GetType()) {
                        _compiledFrom = generic;
                        _compiledTo = best;
                        dispatchers = _interpretedDispatchers;
                    }
                    _interpretedDispatchers = null;
                }
            }
            if (dispatchers != null) {
                foreach (var dispatcher in dispatchers) {
                    dispatcher.SetMethod(best);
                }
            }
        }

        #endregion

        private Delegate _moduleFunctionDelegate;

        // The refinements that were active where the body was last defined for a module, which is
        // what the method sees - not what its declaring scope has activated since.  The declaring
        // scope is baked into the compiled body and shared by every method defined in that scope, so
        // it cannot carry this; the box the compiled body hands each RubyMethodScope does.  Keyed like
        // the compilations are, by declaring module.
        private ConditionalWeakTable<RubyModule, StrongBox<RefinementActivation>> _definitionRefinements;

        // A compilation made while nothing had been refined carries no box: its scopes see no
        // refinements, which is right for a `def' that ran before any refinement existed.
        private bool _compiledWithoutDefinitionRefinements;

        // A `def' of this body ran while nothing had been refined (so it recorded nothing): a
        // compilation for its module made after something has been must still see no refinements.
        private bool _definedWithoutRefinements;

        /// <summary>
        /// A `def' of this body ran before anything was refined: no refinement is active where it was written.
        /// </summary>
        internal void SetDefinedWithoutRefinements() {
            _definedWithoutRefinements = true;
        }

        /// <summary>
        /// Records the refinements active at a `def' of this body for <paramref name="declaringModule"/>.
        /// </summary>
        internal void SetDefinitionRefinements(RubyModule/*!*/ declaringModule, RefinementActivation/*!*/ refinements) {
            lock (this) {
                if (_compiledWithoutDefinitionRefinements && !refinements.IsEmpty) {
                    // The same `def' ran again after a refinement came into existence: drop the
                    // compilations that cannot see it (callers re-bind: the def replaces the method).
                    _compiledWithoutDefinitionRefinements = false;
                    System.Threading.Volatile.Write(ref _generation, _generation + 1);
                    _delegate = null;
                    _delegateModule = null;
                    _moduleVariants = null;
                    _moduleVariantCount = 0;
                    _moduleFactories = null;
                    _singletonLexicalModules = null;
                    _lexicalVariants = null;
                    _moduleFunctionDelegate = null;
                    _interpretedDelegate = null;
                    _interpretedDispatchers = null;
                    _compiledFrom = _compiledTo = null;
                }

                StrongBox<RefinementActivation> record;
                if (_definitionRefinements != null && _definitionRefinements.TryGetValue(declaringModule, out record)) {
                    if (!ReferenceEquals(record.Value, refinements)) {
                        // The `def' ran again where other refinements are active, and the compiled body is shared: the
                        // calls of it still running answer the new record from now on, the way new calls do. A scope
                        // that memoized the old answer recomputes it, as it does after a `using', so that it agrees
                        // with the rules that read the record (RubyCallAction.Resolve).
                        declaringModule.Context.RefinementVersion++;
                    }
                } else {
                    // nothing has been compiled against a record that did not exist
                    record = GetDefinitionRefinementsNoLock(declaringModule);
                }
                record.Value = refinements;
            }
        }

        /// <summary>
        /// Gives <paramref name="copy"/>, a clone of <paramref name="original"/>, the refinements the body's `def' saw
        /// there: the copy's methods see what the original's did, not what the scope they were written in has
        /// `using'd since (RubyModule.InitializeMembersFrom).
        /// </summary>
        internal void CopyDefinitionRefinements(RubyModule/*!*/ original, RubyModule/*!*/ copy) {
            lock (this) {
                StrongBox<RefinementActivation> record;
                if (_definitionRefinements != null && _definitionRefinements.TryGetValue(original, out record) && record.Value != null) {
                    GetDefinitionRefinementsNoLock(copy).Value = record.Value;
                }
            }
        }

        private StrongBox<RefinementActivation>/*!*/ GetDefinitionRefinementsNoLock(RubyModule/*!*/ declaringModule) {
            if (_definitionRefinements == null) {
                _definitionRefinements = new ConditionalWeakTable<RubyModule, StrongBox<RefinementActivation>>();
            }
            return _definitionRefinements.GetValue(declaringModule, (_) => new StrongBox<RefinementActivation>());
        }

        /// <summary>
        /// The body compiled for the singleton copy Module#module_function makes, which differs
        /// from the instance method only in the label its frames carry.
        /// </summary>
        internal Delegate/*!*/ GetModuleFunctionDelegate(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            if (_moduleFunctionDelegate == null) {
                lock (this) {
                    if (_moduleFunctionDelegate == null) {
                        _moduleFunctionDelegate = Compile(declaringScope, declaringModule);
                    }
                }
            }
            return _moduleFunctionDelegate;
        }

        #region Module factories

        // A `def' run for one module after another - `def o.x' for each new object, `Class.new { def a; end }' in a loop -
        // compiled the body anew each time: transform and LightCompile were most of the 24 us a `def o.x' and its first
        // call cost (CRuby 0.8). From the ModuleFactoryAfter-th module on, the body is compiled once more, as a factory
        // that takes the declaring scope and module as parameters (as Util/aot compiles one), and each further module
        // gets a delegate from it: a closure over the two, no transform and no compilation. Such a body is not a light
        // frame (TransformLightFrame bakes the module into its scope description), so it costs a scope per call: the
        // first modules, which a program that makes a handful of classes keeps using, keep the light compilation.
        // A factory is made per frame label (the module's name is in it) and only where the compilation would carry no
        // refinement record and no coverage; the other compilations go on as before.
        internal static readonly int ModuleFactoryAfter = GetModuleFactoryAfter();

        private static int GetModuleFactoryAfter() {
            // IR_DEF_FACTORY=0 turns the factories off; a number sets from which module on they are used.
            int n;
            var value = Environment.GetEnvironmentVariable("IR_DEF_FACTORY");
            return value == null ? 3 : Int32.TryParse(value, out n) && n > 0 ? n : Int32.MaxValue;
        }

        private sealed class ModuleFactory {
            internal Func<RubyScope, RubyModule, Delegate> Create;
            internal string FrameName;
        }

        private const int MaxModuleFactories = 8;

        // both under lock (this)
        private int _moduleVariantCount;
        private Dictionary<string, ModuleFactory> _moduleFactories;

        // under lock (this)
        private Delegate FromModuleFactory(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            if (_precompiled != null || _coverage != null || GetDefinitionRefinements(declaringScope, declaringModule) != null) {
                return null;
            }
            var context = declaringScope.RubyContext;
            string label = MethodDeclaration.QualifyFrameLabel(_ast.Name, declaringModule);
            if (_moduleFactories == null) {
                _moduleFactories = new Dictionary<string, ModuleFactory>();
            }
            ModuleFactory factory;
            if (!_moduleFactories.TryGetValue(label, out factory)) {
                // The label names the module, so each named module the def runs for asks for a factory of its own, which it
                // uses once: past a few labels the body is compiled for its module as below the threshold, and the factories
                // made (each holding its compiled code for as long as the body lives) stop growing in number.
                if (_moduleFactories.Count >= MaxModuleFactories) {
                    return null;
                }
                bool timed = PhaseTimer.Enter(PhaseTimer.DefCompile);
                try {
                    var gen = new AstGenerator(context, new RubyCompilerOptions(), _document, _encoding, false);
                    var scopeParameter = MSA.Expression.Parameter(typeof(RubyScope), "#declaringScope");
                    var moduleParameter = MSA.Expression.Parameter(typeof(RubyModule), "#declaringModule");
                    MSA.LambdaExpression body;
                    bool transformTimed = PhaseTimer.Enter(PhaseTimer.DefTransform);
                    try {
                        body = _ast.TransformBody(gen, scopeParameter, moduleParameter, label, null);
                    } finally {
                        PhaseTimer.Exit(transformTimed);
                    }
                    // A super call site shared by every module would see a new class at each and bind a rule for it
                    // into one ever longer list, slower than a fresh site per compilation: such a body is not made one.
                    // Nor is one with a literal the compiled code keeps (a Regexp, `/.../o', a Range): every module has its
                    // own compilation of it below the factory's threshold, so sharing one above it would make which object
                    // (or which `/o' value) a module's method answers depend on how many modules came before it.
                    if (gen.HasSuperCall || gen.HasLiteralState) {
                        factory = new ModuleFactory();
                        _moduleFactories.Add(label, factory);
                        return null;
                    }
                    var lambda = MSA.Expression.Lambda<Func<RubyScope, RubyModule, Delegate>>(
                        MSA.Expression.Convert(body, typeof(Delegate)), "def " + label, new[] { scopeParameter, moduleParameter });
                    // Compiled to IL at once, not LightCompiled: the interpreter's closure rewrite of the body nested in the
                    // factory (LightLambdaClosureVisitor) recursed without end on its reducible nodes when the adaptive
                    // compilation of a hot factory-made body ran - a process-killing stack overflow.
                    factory = new ModuleFactory {
                        Create = lambda.Compile(),
                        FrameName = body.Name
                    };
                } finally {
                    PhaseTimer.Exit(timed);
                }
                _moduleFactories.Add(label, factory);
            }

            if (factory.Create == null) {
                return null;
            }
            var result = factory.Create(declaringScope, declaringModule);
            // -X:JIT, as CompileFromSyntaxTree does:
            if (context.RubyOptions.Jit) {
                result = IronRuby.Runtime.Jit.JitStub.Wrap(result, _ast, context, declaringModule, declaringScope, null, factory.FrameName);
                IronRuby.Runtime.Jit.JitStub.SetOwner(result, this);
            }
            return result;
        }

        #endregion

        private Delegate/*!*/ Compile(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            bool timed = PhaseTimer.Enter(_precompiled != null ? PhaseTimer.Precompiled : PhaseTimer.DefCompile);
            try {
                return CompileNoTiming(declaringScope, declaringModule);
            } finally {
                PhaseTimer.Exit(timed);
            }
        }

        private Delegate/*!*/ CompileNoTiming(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            if (_precompiled != null) {
                // The frame label of the compiled body was worked out from the lexical nesting. A def run for another module
                // - the singleton copy module_function makes (or the instance one), a def in class_eval or in a block - is
                // compiled from its source, as it is without the library, so that its frames are labelled after the module
                // the runtime gives it ("FileUtils.mkdir_p" or "FileUtils#mkdir_p").
                if (_precompiledLabel != null && _precompiledLabel != MethodDeclaration.QualifyFrameLabel(_ast.Name, declaringModule)) {
                    var source = Precompiled.PrecompiledCode.ParseDefinition(declaringScope.RubyContext, _ast, _encoding,
                        _document != null ? _document.FileName : null, "it runs for another module than its compiled frame label says");
                    if (source != null) {
                        return CompileFromSyntaxTree(source, declaringScope, declaringModule);
                    }
                }
                var compiled = _precompiled(declaringScope, declaringModule);
                // -X:JIT, as below: from the def's AST, which the library keeps the source of for the methods it may specialize
                var jitContext = declaringScope.RubyContext;
                if (_jitSource != null && jitContext.RubyOptions.Jit) {
                    var ast = Precompiled.PrecompiledCode.ParseJitSource(jitContext, _jitSource, _ast, _document != null ? _document.FileName : null);
                    if (ast != null) {
                        compiled = IronRuby.Runtime.Jit.JitStub.Wrap(compiled, ast, jitContext, declaringModule, declaringScope, null);
                        IronRuby.Runtime.Jit.JitStub.SetOwner(compiled, this);
                    }
                }
                // once it is hot, compiled from its source, as without the library (PrecompiledTierStub). A def with a loop sooner
                // where OSR is on: code saved to disk outlines no loop (an OsrLoopSite is a runtime object,
                // AstGenerator.CanReplaceLoops), so the library's body runs its loops in generic code - the prelude's Array#sum
                // with a block and take_while, their loops' compiled copies left out, were 1.37 and 1.16 times slower with the
                // library than without it (four elements). Not at its first call, as it was: start-ups compiled the defs with a
                // loop that they call once or twice (nine during `gem list', about 50 ms).
                int tierUpCalls = (_precompiledLoops && PrecompiledTierStub.Calls > 0 && declaringScope.RubyContext.RubyOptions.Osr)
                    ? PrecompiledTierStub.LoopCalls : PrecompiledTierStub.Calls;
                if (tierUpCalls > 0 && _document != null && _encoding == RubyEncoding.UTF8) {
                    compiled = PrecompiledTierStub.Create(compiled, this, declaringScope, declaringModule, tierUpCalls) ?? compiled;
                }
                return compiled;
            }

            return CompileFromSyntaxTree(_ast, declaringScope, declaringModule);
        }

        /// <summary>
        /// The definition-time refinement record a compilation of the body for <paramref name="declaringModule"/>
        /// is made against; null when it is compiled as if nothing were refined.
        /// </summary>
        private StrongBox<RefinementActivation> GetDefinitionRefinements(RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            // Only a method defined where something is `using'd pays for the definition-time refinement
            // record (a scope field written on every call): no call in any other body can see a
            // refinement, so it is compiled as if nothing were refined.  Should the same `def' run
            // again where a refinement is active, SetDefinitionRefinements drops this compilation.
            StrongBox<RefinementActivation> definitionRefinements = null;
            if (declaringScope.RubyContext.HasRefinements) {
                lock (this) {
                    definitionRefinements = GetDefinitionRefinementsNoLock(declaringModule);
                    // With nothing recorded the scopes follow the declaring scope - what an imported refinement
                    // method's copy needs (RubyModule.ImportMethod) - but a `def' that ran before anything was
                    // refined saw nothing, whatever that scope `using's afterwards.
                    if (definitionRefinements.Value == null && _definedWithoutRefinements && !declaringModule.IsRefinement) {
                        definitionRefinements.Value = RefinementActivation.Empty;
                    }
                    if (definitionRefinements.Value != null && definitionRefinements.Value.IsEmpty) {
                        definitionRefinements = null;
                        _compiledWithoutDefinitionRefinements = true;
                    }
                }
            } else {
                _compiledWithoutDefinitionRefinements = true;
            }
            return definitionRefinements;
        }

        private Delegate/*!*/ CompileFromSyntaxTree(MethodDeclaration/*!*/ ast, RubyScope/*!*/ declaringScope, RubyModule/*!*/ declaringModule) {
            // TODO: remove options
            AstGenerator gen = new AstGenerator(declaringScope.RubyContext, new RubyCompilerOptions(), _document, _encoding, false);
            gen.Coverage = _coverage;
            if (_coverage != null && (_coverage.State.Modes & CoverageModes.Methods) != 0) {
                gen.MethodCoverage = _coverage.FindMethod(this, declaringModule);
            }

            StrongBox<RefinementActivation> definitionRefinements = GetDefinitionRefinements(declaringScope, declaringModule);

            MSA.LambdaExpression lambda;
            bool timed = PhaseTimer.Enter(PhaseTimer.DefTransform);
            try {
                lambda = ast.TransformBody(gen, declaringScope, declaringModule, definitionRefinements);
            } finally {
                PhaseTimer.Exit(timed);
            }
            var result = RubyScriptCode.CompileLambda(lambda, declaringScope.RubyContext);
            var generic = result;

            // -X:JIT: hand the generic body to the method JIT, which may put a profiling
            // trampoline of the same delegate type in front of it. Off by default, and this is
            // the only place the rest of the runtime knows about it. A body that counts its lines
            // for Coverage keeps them: a typed body has no line counters.
            var context = declaringScope.RubyContext;
            if (context.RubyOptions.Jit && _coverage == null) {
                result = IronRuby.Runtime.Jit.JitStub.Wrap(result, ast, context, declaringModule, declaringScope, definitionRefinements, lambda.Name);
                IronRuby.Runtime.Jit.JitStub.SetOwner(result, this);
            }
            // IR_JIT_RESUME_INTERP: the body's resume points, for the typed body that resumes in the generic one
            if (gen.ResumeTable != null) {
                IronRuby.Runtime.Jit.JitResumeInterp.Attach(generic, result, ast, gen.ResumeTable);
            }
            return result;
        }

        private static RubyModule/*!*/[]/*!*/ GetLexicalModules(RubyScope/*!*/ scope) {
            var result = new List<RubyModule>();
            for (RubyScope s = scope; s != null; s = s.Parent) {
                if (s.Module != null) {
                    result.Add(s.Module);
                }
            }
            return result.ToArray();
        }

        private static RubyModule[] GetObjectSingletonLexicalModules(RubyScope/*!*/ scope) {
            var modules = GetLexicalModules(scope);
            foreach (var module in modules) {
                var cls = module as RubyClass;
                if (cls != null && cls.IsSingletonClass && !(cls.SingletonClassOf is RubyModule)) {
                    return modules;
                }
            }
            return null;
        }

        private static bool SameModules(RubyModule/*!*/[]/*!*/ a, RubyModule/*!*/[]/*!*/ b) {
            if (a.Length != b.Length) {
                return false;
            }
            for (int i = 0; i < a.Length; i++) {
                if (a[i] != b[i]) {
                    return false;
                }
            }
            return true;
        }
    }
}
