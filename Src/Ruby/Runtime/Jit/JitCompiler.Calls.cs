/* ****************************************************************************
 *
 * -X:JITCalls on another receiver: `o.m(a)' in a typed body, o a local or an instance variable, calls the typed body
 * of m that a call on an object of o's class would enter, without a call site, a scope or boxes.
 *
 * What the call would have resolved to is decided when compiling, from the class the profile saw o hold (TrySample),
 * and kept true by guards:
 *   - o's class: checked where the call is, against the exact class (a subclass, a singleton class, an object that
 *     was extended fails it); a miss deopts, and the statement runs again generically (a body that resumes) or the
 *     body restarts (one that does not, only before its first effect: the _canDeopt rule);
 *   - the method table: the caller's entry checks the global method version, which every def, undef, remove_method,
 *     alias, include/prepend, singleton method, visibility change and method added to a refinement bumps; the callee's
 *     body is bound only if it was compiled at that same version (JitStub.BindCallee). A change made by Ruby code the
 *     callee runs is the stale-caller rule's (RubyCall): such a call must end its statement, and the next statement
 *     checks the world again;
 *   - visibility: only a public method (as the lookup finds it, so `private :m' in a subclass counts), since an explicit
 *     receiver sees no other;
 *   - refinements: only where none are active where the caller was written.
 * The callee runs as its entry would run it, but for its entry's checks, which are the ones above, and its arguments
 * arrive as the types it was compiled for (EmitDirectCall's CoerceArgument). Its deopts come back here before its
 * first effect, as a self direct call's do; a callee that resumes in the interpreter keeps its own.
 *
 * ***************************************************************************/

using System;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;
    using RExpr = IronRuby.Compiler.Ast.Expression;

    internal sealed partial class JitCompiler {
        // -X:JITCalls: the typed body of the method a name resolves to on a class, for a call with so many arguments on an
        // object of that class (JitStub.ReceiverCallees); null where the body binds no such call.
        private Func<RubyClass, string, int, JitCallee> _receiverCallees;
        // the body calls a typed body on another object (JitCode.ReceiverCalls)
        private bool _receiverCalls;

        /// <summary>The call `o.m(a, ...)' bound to m's typed body (see the top of the file), or null.</summary>
        private MSA.Expression TryReceiverCall(MethodCall/*!*/ node, int argc, out JT type) {
            type = JT.None;
            if (_ast == null || _loop != null || _supplied >= 0 || _hints == null || !_refinements.IsEmpty || node.Block != null) { return null; }
            if (JitScreen.IsBinaryOperator(node.MethodName) || node.MethodName == "[]" || node.MethodName == "[]=" || node.MethodName == "call") {
                return null;
            }
            if (argc > JitStub.MaxArity) { return null; }
            for (int i = 0; i < argc; i++) {
                var arg = node.Arguments.Expressions[i];
                if (arg is SplattedArgument || arg is HashConstructor) { return null; }
            }
            var cls = ReceiverClass(node.Target, 0);
            if (cls == null || cls.Context != _context) { return null; }
            var callee = _receiverCallees(cls, node.MethodName, argc);
            if (callee == null) { return null; }
            // a callee that resumes and is typed: where its value does not fit, only where it is dropped or returned
            bool throwsResumeResult = JitResumeInterp.ThrowsResumeResult(callee.Code);
            if (throwsResumeResult && !TakesResumeResult(node)) { return null; }

            JT rt;
            var r = Emit(node.Target, out rt);
            if (rt != JT.Obj) { throw Bail("call " + node.MethodName + " on a " + rt); }
            var receiver = Ast.Variable(typeof(object), "#recv");
            // the class check, before the arguments: a miss runs the statement again generically with nothing done in it
            _canDeopt = true;
            var local = node.Target as LocalVariable;
            if (local != null && Array.IndexOf(_paramNames, local.Name) >= 0) { _inlinedOnArgumentClass = true; }
            var guard = Ast.Call(JitRuntime.M("GuardClass"), Ast.Constant(_context), receiver, Ast.Constant(cls, typeof(RubyClass)));
            var call = EmitDirectCall(node, callee, argc, receiver, out type);
            if (throwsResumeResult) { call = ResumeCallSite(node, call); }
            if (JitRuntime.Verbose) {
                Console.Error.WriteLine("[jit]   direct call {0}#{1}/{2} from {3}", cls.Name, node.MethodName, argc, _ast.Name);
            }
            return Ast.Block(call.Type, new[] { receiver }, Ast.Assign(receiver, r), guard, call);
        }

        /// <summary>
        /// The class the profile says <paramref name="target"/> holds: its sample (TrySample), or for a local of the method
        /// assigned once, what it is assigned from - an instance variable, another local, self (`o = @o'), or a construction
        /// (ConstructedClass). Null: not known.
        /// </summary>
        private RubyClass ReceiverClass(RExpr/*!*/ target, int depth) {
            object sample;
            if (TrySample(target, out sample)) { return (sample is RubyObject) ? JitRuntime.ClassOf(_context, sample) : null; }
            var local = target as LocalVariable;
            var constructed = ConstructedClass(local);
            if (constructed != null || local == null || depth > 2) { return constructed; }
            RExpr source;
            if (_singleSources != null && local.DefinitionLexicalDepth == _scopeDepth && _singleSources.TryGetValue(local.Name, out source) &&
                (source is InstanceVariable || source is SelfReference || source is LocalVariable && ((LocalVariable)source).Name != local.Name)) {
                return ReceiverClass(source, depth + 1);
            }
            return null;
        }

        /// <summary>
        /// The class a local of the method holds when its one assignment is `x = C.new(...)' (a construction, JitCompiler.IsConstruction):
        /// C as it resolves now, or null. Only a profile, as TrySample's: the call checks the class it finds.
        /// </summary>
        private RubyClass ConstructedClass(LocalVariable local) {
            if (local == null || _ast == null || _ast.Body == null || _constantScope == null || local.DefinitionLexicalDepth != _scopeDepth) { return null; }
            if (_singleSources == null) {
                var walker = new SingleSourceWalker();
                walker.Walk(_ast.Body);
                _singleSources = walker.Sources();
                _firstSources = walker.FirstSources();
            }
            RExpr source;
            var call = _singleSources.TryGetValue(local.Name, out source) ? source as MethodCall : null;
            if (call == null || !IsConstruction(call)) { return null; }
            object value;
            RubyModule owner;
            if (JitFoldedConstant.Resolve(_context, _constantScope, (ConstantVariable)call.Target, out value, out owner) != null) { return null; }
            return value as RubyClass;
        }
    }
}
