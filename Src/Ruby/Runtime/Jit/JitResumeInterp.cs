/* ****************************************************************************
 *
 * SPIKE (IR_JIT_RESUME_INTERP=1, throwaway): a typed body that fails a guard after an effect resumes
 * the method in the DLR interpreter, at the start of the statement that failed, instead of restarting
 * it from the top in the generic body.
 *
 * One program: the interpreter runs the generic body's own lambda (LightLambda.Interpret, a DLR patch).
 * The generic body carries two kinds of nodes that cost nothing once it is compiled to IL (they reduce
 * to nothing) and nothing but a recorded index when it is interpreted:
 *   - ResumePointMarker before each statement of the method (AstGenerator.TransformStatements): records
 *     the index of the statement's first instruction and the evaluation stack depth there;
 *   - ResumeDispatchExpression, the first thing inside the method's frame (MethodDefinition): when the
 *     frame was entered by Interpret with a resume state, it writes the typed body's locals into the
 *     generic body's locals - through the generic body's own variable accessors, so register locals,
 *     the locals tuple and a scope made on demand are all handled by the code that handles them anyway -
 *     and jumps to the statement's instruction (InterpretedFrame.GotoResume, a DLR patch), entering the
 *     try/finally regions on the way (a while loop's, an ensure's). Regions with only handlers (rescue)
 *     need nothing: the interpreter finds handlers by instruction index.
 *
 * The typed body (JitCompiler, ResumeInterp) keeps the current statement's index in a local and
 * catches JitDeoptException around its whole body: the catch boxes the typed locals live at that
 * statement and calls Resume, whose value is the method's.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Compiler.Ast;
using Microsoft.Scripting.Interpreter;
using MSA = System.Linq.Expressions;

namespace IronRuby.Runtime.Jit {
    using Ast = MSA.Expression;

    public static class JitResumeInterp {
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("IR_JIT_RESUME_INTERP") == "1";
        // measure-only: the loop compiler's attribute writes go unlogged (unsound: a deopt after one replays it)
        internal static readonly bool NoLogInLoops = Environment.GetEnvironmentVariable("IR_JIT_RESUME_NOLOG") == "1";
        internal static readonly bool Verbose = Environment.GetEnvironmentVariable("IR_JIT_RESUME_VERBOSE") == "1";

        // statement node -> its marker in the last generic body compiled from it (spike: one per AST node)
        private static readonly ConditionalWeakTable<Node, ResumePointMarker> _points = new ConditionalWeakTable<Node, ResumePointMarker>();

        internal static void Register(Node/*!*/ statement, ResumePointMarker/*!*/ marker) {
            _points.AddOrUpdate(statement, marker);
        }

        internal static ResumePointMarker Find(Node/*!*/ statement) {
            ResumePointMarker marker;
            return _points.TryGetValue(statement, out marker) ? marker : null;
        }

        // the state the dispatch instruction took off its frame, for the local writes that follow it
        [ThreadStatic]
        private static ResumeState _current;

        internal static int Resumes;
        static readonly int Repeat = Int32.Parse(Environment.GetEnvironmentVariable("IR_REPEAT") ?? "0");
        static readonly bool NoRetire = Environment.GetEnvironmentVariable("IR_JIT_RESUME_NORETIRE") == "1";

        internal static bool Take(InterpretedFrame/*!*/ frame, ResumeDispatchExpression/*!*/ dispatch) {
            var state = frame.ResumeState as ResumeState;
            if (state == null) { return false; }
            frame.ResumeState = null;
            if (state.Target.Owner != dispatch.Token) {
                throw new InvalidOperationException("resume: the statement's marker is not of this generic body");
            }
            state.DispatchStackDepth = dispatch.StackDepth; state.Dispatch = dispatch;
            _current = state;
            return true;
        }

        public static object Local(string/*!*/ name, object current) {
            var state = _current;
            int i = Array.IndexOf(state.Names, name);
            return (i >= 0) ? state.Values[i] : current;
        }

        internal static int Jump(InterpretedFrame/*!*/ frame) {
            var state = _current;
            _current = null;
            var target = state.Target;
            if (target.StackDepth != state.DispatchStackDepth) {
                throw new InvalidOperationException("resume: the statement is inside an expression that holds values on the stack");
            }
            if (Verbose) {
                Console.Error.WriteLine("[resume] {0} point {5} at instruction {1} (line {2}), stack {3}, from {4}", state.Info.Name, target.InstructionIndex,
                    target.Line, target.StackDepth, frame.InstructionIndex, Array.IndexOf(state.Info.Points, state.Info.Points[state.Point]) >= 0 ? state.Point : -1);
            }
            return frame.GotoResume(state.Dispatch.Source, target.Target, null);
        }

        /// <summary>
        /// The typed body's deopt handler: runs the rest of the method, from the start of statement <paramref name="point"/>, in
        /// the interpreter, with the typed locals live there (<paramref name="values"/>, in the order of JitInterpResumeInfo.Names).
        /// </summary>
        public static object Resume(JitInterpResumeInfo/*!*/ info, int point, object self, object[]/*!*/ values, Exception deopt) {
            Interlocked.Increment(ref Resumes);
            if (++info.Resumes == 1 && Verbose) {
                Console.Error.WriteLine("[resume] first deopt of {0} at point {1}:{2}{3}", info.Name, point, Environment.NewLine, deopt?.StackTrace);
            }
            if (info.Specialization != null && !NoRetire) { JitRuntime.EntryDeopted(info.Specialization); }
            var light = (LightLambda)info.Generic.Target;
            if (!light.CanInterpret) { throw new InvalidOperationException("resume: the generic body has no interpreted form"); }
            var marker = Find(info.Points[point]);
            if (info.Resumes == 1 && Environment.GetEnvironmentVariable("IR_RESUME_DUMP") == "1") {
                var bf = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public;
                var interp = typeof(LightLambda).GetField("_interpreter", bf).GetValue(light);
                var ia = interp.GetType().GetProperty("Instructions", bf).GetValue(interp);
                var arr = (System.Array)ia.GetType().GetField("Instructions", bf).GetValue(ia);
                for (int q = 0; q < arr.Length; q++) Console.Error.WriteLine("  {0,4} {1}", q, arr.GetValue(q));
                Console.Error.WriteLine("target {0}", marker.InstructionIndex);
            }
            if (marker == null || marker.InstructionIndex < 0) { throw new InvalidOperationException("resume: no marker for the statement"); }

            var live = info.Live[point];
            var names = new string[live.Length];
            var liveValues = new object[live.Length];
            for (int i = 0; i < live.Length; i++) {
                names[i] = info.Names[live[i]];
                liveValues[i] = values[live[i]];
            }
            // the parameters as the call passed them; the dispatch writes the typed values over them
            var args = new object[2 + info.ParameterNames.Length];
            args[0] = self;
            args[1] = null;
            for (int i = 0; i < info.ParameterNames.Length; i++) {
                int j = Array.IndexOf(info.Names, info.ParameterNames[i]);
                args[2 + i] = (j >= 0) ? values[j] : null;
            }
            for (int r = 0; r < Repeat; r++) light.Interpret(new ResumeState { Info = info, Point = point, Target = marker, Names = names, Values = liveValues }, args);
            return light.Interpret(new ResumeState { Info = info, Point = point, Target = marker, Names = names, Values = liveValues }, args);
        }
    }

    public sealed class ResumeState {
        internal JitInterpResumeInfo Info;
        internal ResumePointMarker Target;
        internal string[] Names;
        internal object[] Values;
        internal int DispatchStackDepth;
        internal ResumeDispatchExpression Dispatch;
        internal int Point;
    }

    /// <summary>What a typed body that resumes in the interpreter needs (a constant in it).</summary>
    public sealed class JitInterpResumeInfo {
        internal string Name;
        internal Delegate Generic;
        // resume point -> the statement it starts
        internal Node[] Points;
        // resume point -> indexes into Names of the locals assigned before it
        internal int[][] Live;
        // the typed body's function-scope locals, in the order of the values array
        internal string[] Names;
        internal string[] ParameterNames;
        internal int Resumes;
        // the specialization whose entry runs the body: a resume counts as its deopt, for retiring it (JitStub.OnDeopt)
        internal object Specialization;
    }

    /// <summary>A statement's start, for a resume (see the top of the file). Nothing in compiled code.</summary>
    internal sealed class ResumePointMarker : MSA.Expression, IInstructionProvider {
        internal readonly object/*!*/ Owner;
        internal readonly int Line;
        internal readonly bool InEnsure;
        internal int InstructionIndex = -1;
        internal int StackDepth;
        internal int ContinuationDepth;

        internal ResumePointMarker(object/*!*/ owner, int line, bool inEnsure) {
            Owner = owner;
            Line = line;
            InEnsure = inEnsure;
        }

        public override MSA.ExpressionType NodeType { get { return MSA.ExpressionType.Extension; } }
        public override Type/*!*/ Type { get { return typeof(void); } }
        public override bool CanReduce { get { return true; } }
        public override MSA.Expression/*!*/ Reduce() { return Ast.Empty(); }
        protected override MSA.Expression VisitChildren(MSA.ExpressionVisitor visitor) { return this; }

        internal ResumeTarget Target;
        public void AddInstructions(LightCompiler/*!*/ compiler) {
            Target = compiler.MarkResumeTarget();
            InstructionIndex = compiler.Instructions.Count;
            StackDepth = compiler.Instructions.CurrentStackDepth;
            ContinuationDepth = compiler.Instructions.CurrentContinuationsDepth;
        }
    }

    /// <summary>The method's resume dispatch (see the top of the file). Nothing in compiled code.</summary>
    internal sealed class ResumeDispatchExpression : MSA.Expression, IInstructionProvider {
        // what the markers of the same method body name as their owner (the node is copied by rewriters)
        internal readonly object/*!*/ Token;
        // the writes of the method's locals, each `local = JitResumeInterp.Local(name, local)'
        internal MSA.Expression AssignLocals;
        // the evaluation stack's depth where the dispatch jumps from (recorded when light-compiled)
        internal int StackDepth;
        internal ResumeTarget Source;

        internal ResumeDispatchExpression(object/*!*/ token) {
            Token = token;
        }

        public override MSA.ExpressionType NodeType { get { return MSA.ExpressionType.Extension; } }
        public override Type/*!*/ Type { get { return typeof(void); } }
        public override bool CanReduce { get { return true; } }
        public override MSA.Expression/*!*/ Reduce() { return Ast.Empty(); }

        protected override MSA.Expression VisitChildren(MSA.ExpressionVisitor visitor) {
            if (AssignLocals == null) { return this; }
            var assign = visitor.Visit(AssignLocals);
            return (assign == AssignLocals) ? this : new ResumeDispatchExpression(Token) { AssignLocals = assign };
        }

        public void AddInstructions(LightCompiler/*!*/ compiler) {
            StackDepth = compiler.Instructions.CurrentStackDepth;
            var skip = compiler.Instructions.MakeLabel();
            compiler.Instructions.Emit(new TakeInstruction(this));
            compiler.Instructions.EmitBranchFalse(skip);
            if (AssignLocals != null && Environment.GetEnvironmentVariable("IR_NOASSIGN") != "1") { compiler.Compile(AssignLocals); }
            Source = compiler.MarkResumeTarget();
            compiler.Instructions.Emit(JumpInstruction.Instance);
            compiler.Instructions.MarkLabel(skip);
        }

        private sealed class TakeInstruction : Instruction {
            private readonly ResumeDispatchExpression _dispatch;
            internal TakeInstruction(ResumeDispatchExpression dispatch) { _dispatch = dispatch; }
            public override int ProducedStack { get { return 1; } }
            public override int Run(InterpretedFrame frame) {
                frame.Push(JitResumeInterp.Take(frame, _dispatch));
                return 1;
            }
        }

        private sealed class JumpInstruction : Instruction {
            internal static readonly JumpInstruction Instance = new JumpInstruction();
            public override int Run(InterpretedFrame frame) {
                return JitResumeInterp.Jump(frame);
            }
        }
    }
}
