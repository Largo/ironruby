/* ****************************************************************************
 *
 * IR_JIT_YIELD (on with resume in the interpreter; IR_JIT_YIELD=0 turns it off): a method that yields to its block gets a
 * typed body. Before, a method whose body used its block was never wrapped ("uses its block").
 *
 * The typed body takes the call's block as its last parameter and makes the frame a light frame makes for it
 * (RubyOps.EnterLightMethod: the literal block is its own flow-control frame), left when the body ends. `yield a, b' is the
 * light frame's yield: the BlockParam of the previous yield reused (no block given raises LocalJumpError there, before the
 * arguments are evaluated), the block called through RubyOps.Yield*, and when the block jumped (`break', or a `return' or
 * `retry' aimed at a frame further out: RubyOps.MethodYieldRfc) the method returns the yield's value, which is what the
 * generic body returns then. `block_given?' is the block's presence while self's block_given? is Kernel's.
 *
 * A yield runs Ruby code, so it is a call that may run Ruby code (JitCompiler.ResumeInterp.cs): it ends its statement (the
 * statement itself, `x = yield ...', the condition of `return v if yield ...'), or is the body's value, and every statement
 * after it starts by checking that nothing the body was compiled under moved. A deopt resumes the generic body with the
 * block (JitResumeInterp.ResumeTyped). A yield on a line of its own calls RubyOps.Yield* through a trampoline of the line,
 * so that a backtrace taken in the block shows the yielding method at the yield's line (JitCompiler.Lines.cs).
 *
 * Only a method whose body uses its block for nothing else (JitYields.UsesBlockOnlyToYield): no super, no `&' forwarding,
 * no call that answers for the frame (binding, proc, Proc.new, eval...), with plain mandatory parameters. A body that takes
 * a block is never called directly by another typed body (JitCode.TakesBlock): its callers call it through its entry.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime.Jit {
    using MSA = System.Linq.Expressions;
    using Ast = System.Linq.Expressions.Expression;
    using RExpr = IronRuby.Compiler.Ast.Expression;
    using MethodDeclaration = IronRuby.Compiler.Ast.MethodDefinition;

    public static class JitYields {
        /// <summary>On with resume in the interpreter; IR_JIT_YIELD=0 turns it off.</summary>
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("IR_JIT_YIELD") != "0";

        /// <summary>`pr.call(a, b)' on a Proc in a typed body (JitCompiler.EmitProcCall); IR_JIT_PROC_CALL=0 turns it off.</summary>
        internal static readonly bool ProcCalls = Enabled && Environment.GetEnvironmentVariable("IR_JIT_PROC_CALL") != "0";

        /// <summary>`(a..b).each do |i| ... end' run inline as the other core iterators are (JitIterators); off with IR_JIT_YIELD=0.</summary>
        internal static bool RangeEach { get { return Enabled; } }

        /// <summary>Whether a typed body of <paramref name="ast"/> takes its block (see the top of the file).</summary>
        internal static bool TakesBlock(MethodDeclaration/*!*/ ast) {
            if (!Enabled || !JitResumeInterp.Enabled || !ast.UsesBlock || ast.Body == null || ast.Parameters.Block != null) { return false; }
            var ps = ast.Parameters;
            if (ps.Optional.Length > 0 || ps.Unsplat != null || ps.SuperSplat != null || ps.LeadingMandatoryCount != ps.Mandatory.Length) {
                return false;
            }
            return UsesBlockOnlyToYield(ast);
        }

        /// <summary>The body yields (or asks block_given?) and does nothing else with its block or its frame.</summary>
        internal static bool UsesBlockOnlyToYield(MethodDeclaration/*!*/ ast) {
            var finder = new Finder();
            ast.Body.Walk(finder);
            return finder.Yields && !finder.Refused;
        }

        /// <summary>
        /// RubyOps.ReuseBfcForYield for a typed body's yield (JitCompiler.EmitYield), not inlined: with no block it raises the
        /// LocalJumpError, whose backtrace finds the yielder's frame by the method the typed body calls on the yield's line
        /// (JitFrames). The ReadyToRun host inlined RubyOps.ReuseBfcForYield into the body and left the yielder out.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static BlockParam/*!*/ ReuseBfcForYield(BlockParam previous, Proc proc) {
            return RubyOps.ReuseBfcForYield(previous, proc);
        }

        // ---- Proc#call from a typed body (JitCompiler.EmitProcCall): ProcOps.Call's work on a plain Proc, a deopt otherwise. Not
        // inlined: a backtrace finds the typed body's frame by the method it calls on the line (JitFrames).

        // (no Proc has a singleton call or method_missing, nor a Ruby class: JitCompiler.EmitProcCall checks that, and a change
        // of it moves the method version the body's entry guards)
        private static Proc/*!*/ PlainProc(object target) {
            var proc = target as Proc;
            if (proc == null || proc.GetType() != typeof(Proc)) { throw JitRuntime.Deopt(); }
            return proc;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object ProcCall0(object target) {
            var proc = PlainProc(target);
            RubyOps.RequireLambdaArity(proc, 0);
            return proc.Call(null);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object ProcCall1(object target, object a0) {
            var proc = PlainProc(target);
            RubyOps.RequireLambdaArity(proc, 1, a0);
            return proc.Call(null, a0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object ProcCall2(object target, object a0, object a1) {
            var proc = PlainProc(target);
            RubyOps.RequireLambdaArity(proc, 2, a1);
            return proc.Call(null, a0, a1);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object ProcCall3(object target, object a0, object a1, object a2) {
            var proc = PlainProc(target);
            RubyOps.RequireLambdaArity(proc, 3, a2);
            return proc.Call(null, a0, a1, a2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public static object ProcCall4(object target, object a0, object a1, object a2, object a3) {
            var proc = PlainProc(target);
            RubyOps.RequireLambdaArity(proc, 4, a3);
            return proc.Call(null, a0, a1, a2, a3);
        }

        private sealed class Finder : Walker {
            // Calls on self that answer for the frame they are made in, or take its block (JitBlockMethod.BlockScreen's, but
            // block_given? and iterator?, which a typed body answers itself).
            private static readonly HashSet<string> FrameCalls = new HashSet<string> {
                "__method__", "__callee__", "__dir__", "binding", "local_variables", "proc", "lambda", "eval", "caller",
                "caller_locations", "define_method", "instance_eval", "instance_exec", "class_eval", "module_eval", "class_exec",
                "module_exec", "using", "require_relative", "autoload", "iterator?", "block_given?",
            };

            internal bool Yields, Refused;

            public override bool Enter(YieldCall/*!*/ node) { Yields = true; return true; }
            public override bool Enter(SuperCall/*!*/ node) { Refused = true; return false; }
            public override bool Enter(BlockReference/*!*/ node) { Refused = true; return false; }
            public override bool Enter(MethodDefinition/*!*/ node) { Refused = true; return false; }
            public override bool Enter(LambdaDefinition/*!*/ node) { Refused = true; return false; }
            public override bool Enter(MethodCall/*!*/ node) {
                if (node.MethodName == "block_given?" && node.Target == null && (node.Arguments == null || node.Arguments.IsEmpty) && node.Block == null) {
                    Yields = true;
                    return true;
                }
                if ((node.Target == null || node.Target is SelfReference) && FrameCalls.Contains(node.MethodName)) { Refused = true; }
                // `Proc.new' without a block takes the method's
                if (node.MethodName == "new" && node.Block == null && node.Target is ConstantVariable && ((ConstantVariable)node.Target).Name == "Proc") {
                    Refused = true;
                }
                // (Walker does not walk a call's block: a yield in a literal block yields to the method's)
                if (node.Block != null) { node.Block.Walk(this); }
                return true;
            }
        }
    }

    internal sealed partial class JitCompiler {
        // the body takes the call's block as its last parameter (JitYields.TakesBlock); its light frame's flow-control frame, and
        // the BlockParam of the last yield (reused from one yield to the next, as the generic yield's is)
        private bool _takesBlock;
        private MSA.ParameterExpression _yieldRfc, _yieldBfcVar;

        private MSA.ParameterExpression/*!*/ BlockParameter {
            get {
                if (_blockVariable == null) { _blockVariable = Ast.Parameter(typeof(Proc), "#block"); }
                return _blockVariable;
            }
        }

        /// <summary>`yield a, b' in a body that takes its block (see the top of the file).</summary>
        private MSA.Expression/*!*/ EmitYield(YieldCall/*!*/ node, out JT type) {
            if (!_takesBlock || _ast == null || _loop != null) { throw Bail("yield"); }
            if (!_interp) {
                _bailWouldResume = true;
                throw Bail("yield in a body that does not resume");
            }
            var args = new List<MSA.Expression>();
            if (node.Arguments != null) {
                if (node.Arguments.Expressions.Length > 4) { throw Bail("yield of more than four values"); }
                foreach (var arg in node.Arguments.Expressions) {
                    if (arg is SplattedArgument) { throw Bail("yield of a splat"); }
                }
            }
            if (node.Block != null) { throw Bail("yield with a block"); }
            if (_yieldRfc == null) {
                _yieldRfc = Ast.Variable(typeof(RuntimeFlowControl), "#yield-rfc");
                _yieldBfcVar = Ast.Variable(typeof(BlockParam), "#yield-bfc");
            }
            var block = BlockParameter;
            var parts = new List<MSA.Expression>();
            // as the generic yield: the BlockParam first (no block given raises here, before the arguments), then the arguments
            // on the yield's line too: the LocalJumpError of a yield without a block has the yielder's frame
            parts.Add(Ast.Assign(_yieldBfcVar, HelperCall(node.Location.Start.Line + ((_iter != null) ? _iter.LineOffset : 0),
                typeof(JitYields).GetMethod("ReuseBfcForYield"), _yieldBfcVar, block)));
            if (node.Arguments != null) {
                foreach (var arg in node.Arguments.Expressions) {
                    JT at;
                    var value = Emit(arg, out at);
                    // An argument that jumps away is a raise (a return, next or break there is a void value expression, which
                    // the parser rejects): RaiseDeopt, which the generic body takes over from the start of the statement, so it
                    // makes the BlockParam and the earlier arguments itself. Making them here too would make them twice.
                    if (at == JT.Never) { type = JT.Never; return value; }
                    var temp = Ast.Variable(typeof(object), "#yield-arg");
                    parts.Add(Ast.Assign(temp, Coerce(value, at, JT.Obj)));
                    args.Add(temp);
                }
            }
            // a call that may run Ruby code: where it may be made (RubyCall)
            RubyCall(node, "yield");
            _pure = false;
            _effectSeen = true;

            var procSelf = Ast.Call(typeof(RubyOps).GetMethod("GetProcSelf"), block);
            var callArgs = new List<MSA.Expression>(args);
            string helper;
            switch (args.Count) {
                case 0: helper = "Yield0"; break;
                case 1: helper = "Yield1"; break;
                case 2: helper = "Yield2"; break;
                case 3: helper = "Yield3"; break;
                default: helper = "Yield4"; break;
            }
            // the block passed to the block: none, as the generic yield passes (not the yielder's own block, which a
            // block's `&b' would then be)
            callArgs.Add(Ast.Constant(null, typeof(Proc)));
            callArgs.Add(procSelf);
            callArgs.Add(_yieldBfcVar);
            var method = typeof(RubyOps).GetMethod(helper);
            var result = Ast.Variable(typeof(object), "#yielded");
            parts.Add(Ast.Assign(result, HelperCall(node.Location.Start.Line + ((_iter != null) ? _iter.LineOffset : 0), method, callArgs.ToArray())));

            // the block jumped: the method returns the yield's value, as MethodYield makes the generic body do
            _returnUnion = (_returnUnion == JT.None) ? JT.Obj : Merge(_returnUnion, JT.Obj);
            if (Merge(JT.Obj, _selfReturn) != _selfReturn) {
                _retype = JT.Obj;
                throw Bail("a yield in a body of a return type other than an object");
            }
            if (_returnLabel == null) { _returnLabel = Ast.Label(ClrType(_selfReturn), "#return"); }
            parts.Add(Ast.IfThen(
                Ast.Call(typeof(RubyOps).GetMethod("MethodYieldRfc"), _yieldRfc, _yieldBfcVar, result),
                Ast.Return(_returnLabel, result)));
            parts.Add(result);
            var temps = new List<MSA.ParameterExpression> { result };
            foreach (var a in args) { temps.Add((MSA.ParameterExpression)a); }
            type = JT.Obj;
            return Ast.Block(typeof(object), temps, parts);
        }

        /// <summary>`pr.call(a, b)', `pr.(a, b)': up to four plain arguments, no block (JitCompiler.EmitProcCall).</summary>
        internal static bool IsProcCall(MethodCall/*!*/ node) {
            if (!JitYields.ProcCalls || node.MethodName != "call" || node.Target == null || node.Target is SelfReference || node.Block != null) {
                return false;
            }
            var args = node.Arguments;
            if (args == null) { return true; }
            if (args.Expressions.Length > 4) { return false; }
            foreach (var arg in args.Expressions) {
                if (arg is SplattedArgument || arg is HashConstructor) { return false; }
            }
            return true;
        }

        /// <summary>
        /// `pr.call(a, b)' on a Proc (Richards' `function.call(message, @handle)'): Proc#call made as ProcOps.Call makes it, with
        /// no frame of its own, on a receiver whose class is Proc itself (no singleton class) while Proc#call is the built-in
        /// one; any other receiver deopts at the statement, which the generic body then runs as written. The block runs Ruby
        /// code: the call is one that may (RubyCall).
        /// </summary>
        private MSA.Expression/*!*/ EmitProcCall(MethodCall/*!*/ node, out JT type) {
            if (_ast == null) { throw Bail("Proc#call"); }
            var procClass = _context.GetClass(typeof(Proc));
            if (!_refinements.IsEmpty || !IsPublicBuiltin(procClass, "call") || !HasPlainInstances(procClass, "call")) { throw Bail("call is not Proc#call"); }
            var parts = new List<MSA.Expression>();
            var temps = new List<MSA.ParameterExpression>();
            JT rt;
            var receiver = Emit(node.Target, out rt);
            if (rt == JT.Never) { type = JT.Never; return receiver; }
            var recv = Ast.Variable(typeof(object), "#proc");
            temps.Add(recv);
            parts.Add(Ast.Assign(recv, Coerce(receiver, rt, JT.Obj)));
            var callArgs = new List<MSA.Expression> { recv };
            if (node.Arguments != null) {
                foreach (var arg in node.Arguments.Expressions) {
                    JT at;
                    var value = Emit(arg, out at);
                    // a raise, which deopts: the generic body evaluates the receiver and the earlier arguments (see EmitYield)
                    if (at == JT.Never) { type = JT.Never; return value; }
                    var temp = Ast.Variable(typeof(object), "#proc-arg");
                    temps.Add(temp);
                    parts.Add(Ast.Assign(temp, Coerce(value, at, JT.Obj)));
                    callArgs.Add(temp);
                }
            }
            // a receiver that is no plain Proc deopts in the helper, before the call
            _canDeopt = true;
            RubyCall(node);
            _pure = false;
            _effectSeen = true;
            var method = typeof(JitYields).GetMethod("ProcCall" + (callArgs.Count - 1));
            parts.Add(HelperCall(node, method, callArgs.ToArray()));
            type = JT.Obj;
            return Ast.Block(typeof(object), temps, parts);
        }

        /// <summary>
        /// `block_given?' in a body that takes its block: whether it has one, once the site found self's class (its singleton
        /// class included) to resolve block_given? to Kernel's under the current method version; a class that overrides it,
        /// or includes a module that does, deopts to the generic call. Not where a refinement is active: a refined
        /// block_given? is what the call reaches.
        /// </summary>
        private MSA.Expression/*!*/ EmitBlockGivenCall(out JT type) {
            if (!_refinements.IsEmpty) { throw Bail("block_given? with refinements active"); }
            var site = new JitRuntime.KernelMethodSite("block_given?", LibraryMethods("block_given?", _context.ObjectClass), anyVisibility: true);
            _canDeopt = true;
            type = JT.Bool;
            return Ast.Call(JitRuntime.M("BlockGiven"), Ast.Constant(_context), _self, BlockParameter, Ast.Constant(site));
        }

        /// <summary>The light frame around a body that takes its block: entered first, left last (see the top of the file).</summary>
        private MSA.Expression/*!*/ WrapYieldFrame(MSA.Expression/*!*/ body) {
            if (_yieldRfc == null) {
                _yieldRfc = Ast.Variable(typeof(RuntimeFlowControl), "#yield-rfc");
                _yieldBfcVar = Ast.Variable(typeof(BlockParam), "#yield-bfc");
            }
            if (body.Type != typeof(object)) { throw Bail("a body that yields typed other than an object"); }
            // A break from the block that unwinds to this frame (a generic block the call goes on in after a resume breaks with a
            // MethodUnwinder aimed at the frame the literal block is: RubyOps.YieldBlockBreak) is the call's value, as the light
            // frame's filter makes it.
            var unwinder = Ast.Variable(typeof(MethodUnwinder), "#unwinder");
            var result = Ast.Variable(typeof(object), "#framed");
            // EnterLightMethod makes a safe point, after the entry's guards: a signal handler waiting there runs Ruby code, which
            // may redefine an operator the body has inlined before its first statement. As after a yield (CallReturnCheck): if
            // what the body was compiled under moved, a deopt, which the entry takes, before any statement, to the generic body.
            return Ast.Block(typeof(object), new[] { _yieldRfc, _yieldBfcVar, result },
                Ast.Assign(_yieldRfc, Ast.Call(typeof(RubyOps).GetMethod("EnterLightMethod"), BlockParameter)),
                Ast.TryCatchFinally(
                    Ast.Block(
                        Ast.IfThen(WorldMoved(), Ast.Call(JitRuntime.M("CallReturnDeopt"))),
                        Ast.Assign(result, body)),
                    Ast.Call(typeof(RubyOps).GetMethod("LeaveLightMethodFrame"), _yieldRfc, Ast.Constant(null, typeof(RubyScope))),
                    Ast.Catch(unwinder, Ast.Assign(result, Ast.Field(unwinder, "ReturnValue")),
                        Ast.ReferenceEqual(Ast.Field(unwinder, "TargetFrame"), _yieldRfc))
                ),
                result
            );
        }
    }
}
