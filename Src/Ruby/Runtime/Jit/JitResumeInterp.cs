/* ****************************************************************************
 *
 * Resume in the interpreter (on by default, IR_JIT_RESUME_INTERP=0 turns it off): a typed body that gives up after it has done something observable hands the rest of
 * the call to the DLR interpreter running the method's own generic lambda, at the statement it had reached,
 * instead of starting the call again (which is what forces the method JIT's effect rule and its undo log).
 * One program: the generic body both back ends already run. See Build/dlr-patches/0113 for the jump itself.
 *
 * The generic body's half (this file and the transform):
 *   - a resume point at the start of each statement of the method's own statement lists - the method body, the
 *     bodies of its while loops and begin blocks, the branches of its conditionals (AstGenerator.ResumeMark) -
 *     but not in its blocks, its rescue, else and ensure clauses, nor in the copy of a loop's tail an outlined
 *     loop hands back to. A point is a SourceLineMarker with a ResumePoint and no line: the passes over the tree
 *     already keep a line marker where it is, the interpreter records the instruction it stands at
 *     (LightCompiler.MarkResumeTarget), and compiled code is the same as without it;
 *   - the code a while loop and a begin block run when they are entered (EnterLoop, the loop's OSR budget, $! as
 *     the block found it), marked as entry ranges (ResumeEntry): a jump into the region runs it on the way;
 *   - the dispatch, first in the method's frame, after its prologue (the scope, the light frame, the optional
 *     parameters): on a frame the interpreter was handed a request for, it writes every local of the method -
 *     into the register variables while there is no locals tuple, into the tuple otherwise, as the body itself
 *     would (ScopeBuilder.AssignLocals) - and jumps. It is built after the light frame's and the register locals'
 *     rewrites, from the variables they leave, into a placeholder those passes kept as a line marker.
 *
 * Nothing here runs unless a request is made (Resume); with the switch on, a call the interpreter runs pays the
 * dispatch's test, and a compiled one nothing.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Compiler.Ast;
using Microsoft.Scripting.Interpreter;
using MSA = System.Linq.Expressions;

namespace IronRuby.Runtime.Jit {
    using Ast = MSA.Expression;

    public static class JitResumeInterp {
        /// <summary>On by default; IR_JIT_RESUME_INTERP=0 turns it off. Settable for IronRuby.Tests, before the code it is for is compiled.</summary>
        internal static bool Enabled = Environment.GetEnvironmentVariable("IR_JIT_RESUME_INTERP") != "0";

        /// <summary>IR_JIT_RESUME_VERBOSE=1: each body compiled to resume, and the first resume of each, on stderr.</summary>
        internal static readonly bool Verbose = Environment.GetEnvironmentVariable("IR_JIT_RESUME_VERBOSE") == "1";

        /// <summary>How many calls have resumed in the interpreter (IR_JIT_VERBOSE=1's summary).</summary>
        internal static int Resumes;

        // The resume points of each generic delegate, and of the delegate the method JIT put in front of it, if any.
        private static readonly ConditionalWeakTable<Delegate, ResumeTable> _tables = new ConditionalWeakTable<Delegate, ResumeTable>();

        /// <summary>
        /// Records that <paramref name="table"/> is of the body <paramref name="generic"/> was compiled from, and of
        /// <paramref name="method"/>, the delegate the method's calls go to (the same one, or the method JIT's stub in front of it).
        /// </summary>
        internal static void Attach(Delegate/*!*/ generic, Delegate/*!*/ method, Node/*!*/ ast, ResumeTable/*!*/ table) {
            table.Generic = generic;
            _tables.AddOrUpdate(generic, table);
            if (method != generic) {
                _tables.AddOrUpdate(method, table);
            }
            // the method's delegate is replaced by the generic body's compiled form once the interpreter has compiled it
            // (RubyMethodBody.OnLightCompiled): the last body compiled from the definition is found from it as well
            _byDefinition.AddOrUpdate(ast, table);
        }

        private static readonly ConditionalWeakTable<Node, ResumeTable> _byDefinition = new ConditionalWeakTable<Node, ResumeTable>();

        /// <summary>The resume points of the generic body last compiled from the definition <paramref name="ast"/>, or null.</summary>
        internal static ResumeTable FindTable(Node/*!*/ ast) {
            ResumeTable table;
            return _byDefinition.TryGetValue(ast, out table) ? table : null;
        }

        internal static ResumeTable FindTable(Delegate/*!*/ generic) {
            ResumeTable table;
            return _tables.TryGetValue(generic, out table) ? table : null;
        }

        internal static readonly System.Reflection.MethodInfo/*!*/ ValueMethod = typeof(JitResumeInterp).GetMethod(nameof(Value));

        // The locals of the request the dispatch is taking, between its two instructions (one thread, no Ruby code between).
        [ThreadStatic]
        private static object[] _values;

        /// <summary>The value of the local in slot <paramref name="slot"/> the dispatch is writing (ScopeBuilder.AssignLocals).</summary>
        public static object Value(int slot) {
            return _values[slot];
        }

        internal static void SetValues(object[] values) {
            _values = values;
        }

        internal static readonly System.Reflection.MethodInfo/*!*/ IterContinuationMethod = typeof(JitResumeInterp).GetMethod(nameof(IterContinuation));

        // The continuation of an iteration of the request the dispatch is taking (JitIterators), as _values.
        [ThreadStatic]
        internal static JitIterState _iter;

        /// <summary>The continuation the dispatch keeps in its frame for the resumed iterator call (ResumeTable.IterContinuation), or null.</summary>
        public static object IterContinuation() {
            return _iter;
        }

        /// <summary>
        /// Runs the rest of a call of the generic body in the interpreter, from the start of the statement of <paramref name="point"/>:
        /// <paramref name="arguments"/> as the body's lambda takes them (self, the block, the parameters), and the method's locals
        /// in their slots (<paramref name="locals"/>, ResumeTable.SlotNames). Answers what the call answers.
        /// </summary>
        internal static object Resume(ResumePoint/*!*/ point, object[]/*!*/ arguments, object[]/*!*/ locals, JitIterState iter = null) {
            var light = (LightLambda)point.Table.Generic.Target;
            if (locals.Length != point.Table.SlotNames.Length) {
                throw new InvalidOperationException("resume: the locals do not fit the body's slots");
            }
            return light.Interpret(new ResumeRequest(point, locals, iter), arguments);
        }

        /// <summary>Whether the generic body can be resumed at <paramref name="point"/>: it has an interpreted form, the point is marked and not refused.</summary>
        internal static bool CanResume(ResumePoint/*!*/ point) {
            var generic = point.Table.Generic;
            var light = (generic != null) ? generic.Target as LightLambda : null;
            return light != null && light.CanInterpret && point.CanJump;
        }

        /// <summary>
        /// The handler of a typed body that resumes (JitCompiler.WrapInterpResume): the rest of the call from the start of the
        /// statement of point <paramref name="point"/>, with the body's locals (<paramref name="values"/>, boxed, in the order
        /// of <see cref="JitInterpResumeInfo"/>; or, after a call made with a scope of the body's locals, <paramref name="made"/>,
        /// those of that scope: JitSelfCallSite.Invoke). Answers the call's value.
        /// </summary>
        // (not inlined: a backtrace leaves out the typed body's frame below this one's, RubyStackTraceBuilder.SkipResumedTypedFrame)
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ResumeTyped(JitInterpResumeInfo/*!*/ info, int point, object self, object[]/*!*/ values, JitCallScope made, IronRuby.Builtins.Proc block) {
            // a `return' that call ran in the scope (eval("return x")) is the method's
            if (made != null && made.Returned) {
                return made.ReturnValue;
            }
            Interlocked.Increment(ref Resumes);
            // the deopt is taken here (its cost is the resume's, below): a later one on this thread times itself
            JitRuntime.ForgetDeoptThrown();
            var target = info.Points[point];
            if (Interlocked.Increment(ref info.Resumes) == 1 && Verbose) {
                Console.Error.WriteLine("[resume] {0}: first resume, at the statement of line {1}", info.Name, target.Statement.Location.Start.Line);
            }
            // `x = o.m(...)' whose value x's type cannot hold (JitCallScope.Keep)
            if (made != null && made.KeptSlot != null) {
                if (made.KeptSlot.Index >= 0) { values[made.KeptSlot.Index] = made.KeptValue; }
                // the local is an object when the body is compiled again: no resume on every such value (JitKeptSlot.Misfit)
                if (!JitKeptSlot.Misfit(made.KeptSlot.Node)) {
                    var kept = info.Specialization as JitStub.Specialization;
                    if (kept != null) { kept.Stub.Reprofile(kept, "a call through a site returned what its local cannot hold"); }
                }
            }
            var locals = new object[info.SlotCount];
            foreach (int i in info.Live[point]) {
                int slot = info.Slots[i];
                if (slot >= 0) {
                    locals[slot] = values[i];
                }
            }
            // a call the statement before made with a scope of the locals (JitSelfCallSite.Invoke): what it left in them, eval's
            // writes too, rather than the typed locals it was made from
            var scope = (made != null) ? made.Scope : null;
            if (scope != null) {
                for (int slot = 0; slot < locals.Length; slot++) {
                    locals[slot] = scope.ResolveLocalVariable(info.SlotNames[slot]);
                }
            }
            // the parameters as the call passed them (the dispatch writes every local over them anyway), and the block of a
            // body that takes it (JitCompiler.Yield.cs); none otherwise: such a body runs only for calls without one
            // (JitCode.AssumesNoBlock), as code reached through a binding could see it
            var arguments = new object[2 + info.Parameters.Length];
            arguments[0] = self;
            arguments[1] = block;
            for (int i = 0; i < info.Parameters.Length; i++) {
                arguments[2 + i] = values[info.Parameters[i]];
            }
            // A resume counts as the specialization's deopt (JitStub.OnDeopt), with what the rest of the call cost in the
            // interpreter, against the generic body's whole call: a body that resumes often retires, whether its calls come
            // through its entry or directly from a caller's body (which then profiles again, JitStub.CallersLeave).
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            // a point inside a block run inline: the generic body's iterator call goes on with the iteration (JitIterators)
            var iter = (info.Iter != null) ? info.Iter[point] : null;
            try {
                return Resume(target, arguments, locals, (iter != null) ? iter.MakeState(values) : null);
            } finally {
                var spec = info.Specialization as JitStub.Specialization;
                if (spec != null && Accounting) {
                    spec.Stub.OnDeopt(spec, System.Diagnostics.Stopwatch.GetTimestamp() - start);
                }
            }
        }

        /// <summary>IR_JIT_RESUME_RETIRE=0: resumes are not counted as deopts (to time a resumed call, which then never retires).</summary>
        internal static readonly bool Accounting = Environment.GetEnvironmentVariable("IR_JIT_RESUME_RETIRE") != "0";

        // The resumed call's value as the typed body's return type: what does not fit leaves as a JitResumeResult, which the
        // entry takes as the call's value (JitStub, CatchResumeResult) and a caller that called the body directly lets go on
        // to its own entry or drops (JitCompiler.ResumeCallSite).
        public static int FitInt(object value) {
            if (value is int) { return (int)value; }
            throw new JitResumeResult(value);
        }

        public static long FitLong(object value) {
            if (value is int) { return (int)value; }
            if (value is long) { return (long)value; }
            throw new JitResumeResult(value);
        }

        public static double FitDouble(object value) {
            if (value is double) { return (double)value; }
            throw new JitResumeResult(value);
        }

        public static bool FitBool(object value) {
            if (value is bool) { return (bool)value; }
            throw new JitResumeResult(value);
        }

        internal static System.Reflection.MethodInfo/*!*/ FitMethod(Type/*!*/ type) {
            string name = (type == typeof(int)) ? nameof(FitInt) : (type == typeof(long)) ? nameof(FitLong) :
                (type == typeof(double)) ? nameof(FitDouble) : (type == typeof(bool)) ? nameof(FitBool) : null;
            return (name != null) ? typeof(JitResumeInterp).GetMethod(name) : null;
        }

        /// <summary>
        /// Whether a call of the body can leave it as a JitResumeResult: it resumes and is typed other than Obj, or it lets one
        /// through from a body it called directly (JitCode.PassesResumeResult).
        /// </summary>
        internal static bool ThrowsResumeResult(JitCode/*!*/ code) {
            return (code.InterpResumes && code.ReturnType != JT.Obj) || code.PassesResumeResult;
        }

        /// <summary>
        /// A typed body's call through its entry: a resumed call whose value did not fit the body's type is the call's value
        /// (FitInt and the others). <paramref name="call"/> is the call, its value boxed.
        /// </summary>
        internal static MSA.Expression/*!*/ CatchResumeResult(JitCode/*!*/ code, MSA.Expression/*!*/ call) {
            if (!ThrowsResumeResult(code)) {
                return call;
            }
            var result = Ast.Variable(typeof(JitResumeResult), "#resumed");
            return Ast.TryCatch(call, Ast.Catch(result, Ast.Field(result, nameof(JitResumeResult.Value))));
        }

        internal sealed class ResumeRequest {
            internal readonly ResumePoint Point;
            internal readonly object[] Locals;
            // the continuation of the iteration the point is in, for the frame's iterator call (JitIterators); null if none
            internal readonly JitIterState Iter;

            internal ResumeRequest(ResumePoint point, object[] locals, JitIterState iter) {
                Point = point;
                Locals = locals;
                Iter = iter;
            }
        }
    }

    /// <summary>The resume points of one transform of a method body, and its dispatch.</summary>
    internal sealed class ResumeTable {
        // statement -> its point; a statement transformed twice is no point at all (null)
        private readonly Dictionary<Node, ResumePoint> _points = new Dictionary<Node, ResumePoint>();

        // the entry ranges of the regions the statements being transformed are in, outermost first
        private readonly List<ResumeEntry> _open = new List<ResumeEntry>();

        // the method's ScopeBuilder: statements of another scope (a block, a singleton class body) are not the method's
        internal readonly object/*!*/ Scope;

        // > 0 while statements that cannot be resume points are transformed (rescue, else and ensure clauses, a loop's tail copy)
        internal int Excluded;

        // the method keeps state in a hidden variable of its scope (a flip-flop's), which the dispatch does not restore: no point
        // of it can be jumped to (ResumePoint.CanJump)
        internal bool HiddenState;

        internal ResumeDispatch Dispatch;

        // IR_JIT_INLINE_BLOCKS: the frame's variable for the continuation of an iteration a typed body gave up in, which the
        // dispatch writes (JitResumeInterp.IterContinuation) and the iterator call takes (JitIterators.Take); null if the body
        // has no iterator call a typed body may run inline
        internal MSA.ParameterExpression IterContinuation;

        // the generic delegate compiled from the body (JitResumeInterp.Attach)
        internal Delegate Generic;

        // the name of the local in each slot of the locals tuple
        internal string[] SlotNames;

        internal ResumeTable(object/*!*/ scope) {
            Scope = scope;
        }

        internal ResumePoint MakePoint(Node/*!*/ statement) {
            ResumePoint existing;
            if (_points.TryGetValue(statement, out existing)) {
                // a statement whose code is in the body twice is not one place to jump to
                _points[statement] = null;
                return null;
            }
            var point = new ResumePoint(this, statement, _open.ToArray());
            _points.Add(statement, point);
            return point;
        }

        /// <summary>
        /// The point at the start of <paramref name="statement"/>, or null if it has none. Only a statement of a list in statement
        /// position is a place to carry on from (JitCompiler.ResumeLists): one in a list that is an operand of an expression (a
        /// begin block as an argument) has a point too, where the stack is as empty as at a statement, but the operands
        /// evaluated before it are in temporaries the dispatch does not write.
        /// </summary>
        internal ResumePoint Find(Node/*!*/ statement) {
            ResumePoint point;
            return _points.TryGetValue(statement, out point) ? point : null;
        }

        internal void Enter(ResumeEntry[]/*!*/ entries) {
            _open.AddRange(entries);
        }

        internal void Leave(ResumeEntry[]/*!*/ entries) {
            _open.RemoveRange(_open.Count - entries.Length, entries.Length);
        }
    }

    /// <summary>The start of a statement a resume can jump to (see the top of the file).</summary>
    internal sealed class ResumePoint {
        internal readonly ResumeTable/*!*/ Table;
        internal readonly Node/*!*/ Statement;
        // the entry code of the regions the statement is in
        private readonly ResumeEntry[]/*!*/ _entries;
        private int[] _entryCode;

        // recorded when the generic body is light-compiled
        internal ResumeTarget Target;

        internal ResumePoint(ResumeTable/*!*/ table, Node/*!*/ statement, ResumeEntry[]/*!*/ entries) {
            Table = table;
            Statement = statement;
            _entries = entries;
        }

        internal bool CanJump {
            get {
                var dispatch = Table.Dispatch;
                return !Table.HiddenState && Target != null && dispatch != null && dispatch.Source != null && Target.CanJumpFrom(dispatch.Source);
            }
        }

        // the entry ranges as InterpretedFrame.GotoResume takes them, in instruction order; the same array each time
        internal int[]/*!*/ EntryCode {
            get {
                var result = _entryCode;
                if (result == null) {
                    var ranges = new List<ResumeEntry>();
                    foreach (var entry in _entries) {
                        if (entry.Start >= 0 && entry.End >= entry.Start) { ranges.Add(entry); }
                    }
                    ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
                    result = new int[ranges.Count * 2];
                    for (int i = 0; i < ranges.Count; i++) {
                        result[2 * i] = ranges[i].Start;
                        result[2 * i + 1] = ranges[i].End;
                    }
                    _entryCode = result;
                }
                return result;
            }
        }
    }

    /// <summary>A range of code a region runs when it is entered, which a jump into the region runs too (marked at both ends).</summary>
    internal sealed class ResumeEntry {
        internal int Start = -1, End = -1;
    }

    /// <summary>
    /// The dispatch (see the top of the file): built by MethodDefinition once the body's variables are final, compiled by the
    /// interpreter from its placeholder (a SourceLineMarker), nothing in compiled code.
    /// </summary>
    internal sealed class ResumeDispatch {
        internal readonly ResumeTable/*!*/ Table;
        // the writes of the method's locals from JitResumeInterp.Value
        internal MSA.Expression AssignLocals;
        // where the dispatch jumps from (recorded when light-compiled)
        internal ResumeTarget Source;

        internal ResumeDispatch(ResumeTable/*!*/ table) {
            Table = table;
        }

        internal void AddInstructions(LightCompiler/*!*/ compiler) {
            if (AssignLocals == null) {
                // a body whose transform did not finish the dispatch has no points to jump to
                return;
            }
            var skip = compiler.Instructions.MakeLabel();
            compiler.Instructions.Emit(new TakeInstruction(this));
            compiler.Instructions.EmitBranchFalse(skip);
            compiler.Compile(Ast.Block(AssignLocals, Ast.Empty()));
            Source = compiler.MarkResumeTarget();
            compiler.Instructions.Emit(new JumpInstruction(this));
            compiler.Instructions.MarkLabel(skip);
        }

        private sealed class TakeInstruction : Instruction {
            private readonly ResumeDispatch/*!*/ _dispatch;

            internal TakeInstruction(ResumeDispatch/*!*/ dispatch) {
                _dispatch = dispatch;
            }

            public override int ProducedStack { get { return 1; } }

            public override int Run(InterpretedFrame/*!*/ frame) {
                var request = frame.ResumeState as JitResumeInterp.ResumeRequest;
                if (request == null) {
                    frame.Push(false);
                    return 1;
                }
                if (request.Point.Table != _dispatch.Table) {
                    throw new InvalidOperationException("resume: the point is not of this generic body");
                }
                JitResumeInterp.SetValues(request.Locals);
                JitResumeInterp._iter = request.Iter;
                frame.Push(true);
                return 1;
            }

            public override string InstructionName { get { return "Ruby:ResumeTake"; } }
        }

        private sealed class JumpInstruction : Instruction {
            private readonly ResumeDispatch/*!*/ _dispatch;

            internal JumpInstruction(ResumeDispatch/*!*/ dispatch) {
                _dispatch = dispatch;
            }

            public override int Run(InterpretedFrame/*!*/ frame) {
                var request = (JitResumeInterp.ResumeRequest)frame.ResumeState;
                frame.ResumeState = null;
                JitResumeInterp.SetValues(null);
                JitResumeInterp._iter = null;
                var point = request.Point;
                return frame.GotoResume(_dispatch.Source, point.Target, point.EntryCode);
            }

            public override string InstructionName { get { return "Ruby:ResumeJump"; } }
        }
    }

    /// <summary>
    /// A typed body that resumed in the interpreter got a value its type cannot hold (an Integer past Int32 for a body typed
    /// Int, say): the value leaves the typed code this way (JitResumeInterp.FitInt). Not a deopt: the call is done.
    /// </summary>
    public sealed class JitResumeResult : Exception {
        public readonly object Value;

        internal JitResumeResult(object value)
            : base("a resumed call's value") {
            Value = value;
        }
    }

    /// <summary>What a typed body that resumes in the interpreter needs (a constant in it; JitCompiler.WrapInterpResume).</summary>
    public sealed class JitInterpResumeInfo {
        internal string Name;
        // point -> the statement's resume point in the generic body
        internal ResumePoint[] Points;
        // point -> the indexes into the handler's values of the typed locals live there
        internal int[][] Live;
        // value index -> the generic body's slot of that local, or -1
        internal int[] Slots;
        internal int SlotCount;
        // slot -> the name of the generic body's local in it
        internal string[] SlotNames;
        // parameter -> its value index
        internal int[] Parameters;
        // point -> the continuation of the iteration a point inside a block run inline is in (JitCompiler.Iter.cs); null if none is
        internal JitIterResumeInfo[] Iter;
        // how many calls of the body have resumed (read by Util/resume-matrix.rb)
        internal int Resumes;
        // the specialization whose entry runs the body (JitStub): a resume counts as its deopt
        internal object Specialization;
    }
}

namespace IronRuby.Runtime.Jit {
    using IronRuby.Builtins;
    using IronRuby.Runtime.Calls;
    using Microsoft.Scripting;

    /// <summary>
    /// The call `m(a, ...)' (self implicit) as the generic body makes it, for a typed body's direct call of m made after an
    /// argument's call that may have run Ruby code changed what the body was compiled under (JitCompiler.EmitDirectCall): the
    /// body it bound may not be m's any more. Through a site with a light scope and the declaring scope, as a light frame calls;
    /// when that asks for the scope (a method that reads the caller's locals, such as eval, or a protected one), through the
    /// full site with a scope made of the typed body's locals, as a light frame makes its own on demand (MakeScope). The body
    /// resumes in the interpreter at its next statement, with the locals as that scope has them then.
    ///
    /// With an explicit receiver (JitCompiler.Calls.cs), `o.m(a, ...)' as the generic body makes it: the call a typed body's
    /// direct call on another object makes when o is not of the class the body was bound for, or the call of a method that
    /// has no typed body to bind (InvokeLight0..3). The body goes on after it, under the rule of any call that may run Ruby
    /// code (JitCompiler.RubyCall), and resumes at its next statement if the value does not fit the body's local
    /// (JitCallScope.Keep). Where the light call answers RubyOps.LightScopeRequired the typed body makes no scope of its own:
    /// it gives way at the start of the statement (ScopeRequired), or, for the body's value, calls with one (InvokeFull).
    /// </summary>
    public sealed class JitSelfCallSite {
        private readonly CallSite _light, _full;
        private readonly int _argc;
        // the generic body's frame: its locals by slot, for the scope a call asks for (MakeScope)
        private readonly MethodFrameShape/*!*/ _shape;
        private readonly RubyModule/*!*/ _declaringModule;
        // the slot of each typed local Invoke is given the value of, or -1
        private readonly int[]/*!*/ _liveSlots;
        // `x = m(...)' (self implicit): the slot of x, which the call's value is stored in; -1 for a call whose value is not a local's
        private readonly int _assignedSlot;

        // the declaring scope, which a call with an explicit receiver is made with (InvokeLight0..3): held here, so that the
        // typed body's constants are the site alone (a constant of a class that is not sealed is cast on every call)
        private readonly RubyScope _scope;

        // the call and its name (ScopeRequired)
        private readonly Node/*!*/ _node;
        private readonly string/*!*/ _name;

        internal JitSelfCallSite(RubyContext/*!*/ context, Node/*!*/ node, string/*!*/ name, int argc, MethodFrameShape/*!*/ shape,
            RubyModule/*!*/ declaringModule, int[]/*!*/ liveSlots, int assignedSlot, RubyScope explicitReceiverScope = null) {
            _node = node;
            _name = name;
            _scope = explicitReceiverScope;
            bool explicitReceiver = explicitReceiverScope != null;
            _argc = argc;
            _shape = shape;
            _declaringModule = declaringModule;
            _liveSlots = liveSlots;
            _assignedSlot = assignedSlot;
            var flags = explicitReceiver ? RubyCallFlags.HasScope : RubyCallFlags.HasScope | RubyCallFlags.HasImplicitSelf;
            var full = RubyCallAction.Make(context, name, new RubyCallSignature(argc, flags));
            var light = RubyCallAction.Make(context, name, new RubyCallSignature(argc, flags | RubyCallFlags.HasLightScope));
            switch (argc) {
                case 0:
                    _light = CallSite<Func<CallSite, RubyScope, object, object>>.Create(light);
                    _full = CallSite<Func<CallSite, RubyScope, object, object>>.Create(full);
                    break;
                case 1:
                    _light = CallSite<Func<CallSite, RubyScope, object, object, object>>.Create(light);
                    _full = CallSite<Func<CallSite, RubyScope, object, object, object>>.Create(full);
                    break;
                case 2:
                    _light = CallSite<Func<CallSite, RubyScope, object, object, object, object>>.Create(light);
                    _full = CallSite<Func<CallSite, RubyScope, object, object, object, object>>.Create(full);
                    break;
                case 3:
                    _light = CallSite<Func<CallSite, RubyScope, object, object, object, object, object>>.Create(light);
                    _full = CallSite<Func<CallSite, RubyScope, object, object, object, object, object>>.Create(full);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(argc));
            }
        }

        internal const int MaxArity = 3;

        private object Call(CallSite/*!*/ site, RubyScope/*!*/ scope, object self, object[]/*!*/ args) {
            switch (_argc) {
                case 0: { var s = (CallSite<Func<CallSite, RubyScope, object, object>>)site; return s.Target(s, scope, self); }
                case 1: { var s = (CallSite<Func<CallSite, RubyScope, object, object, object>>)site; return s.Target(s, scope, self, args[0]); }
                case 2: { var s = (CallSite<Func<CallSite, RubyScope, object, object, object, object>>)site; return s.Target(s, scope, self, args[0], args[1]); }
                default: { var s = (CallSite<Func<CallSite, RubyScope, object, object, object, object, object>>)site; return s.Target(s, scope, self, args[0], args[1], args[2]); }
            }
        }

        /// <summary>
        /// The call, on the arguments the typed body has evaluated (boxed), with the declaring scope. If the call asks for the
        /// scope, with one of the typed locals (<paramref name="live"/>, boxed), which is left in <paramref name="made"/> for
        /// the resume at the next statement (JitResumeInterp.ResumeTyped), and so is the value of a `return' run in it: the
        /// method's, which the call answers too, for a call that is the body's value.
        /// </summary>
        // (not inlined: the frame above a typed body tells a backtrace the line of its call, JitFrames)
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object Invoke(JitSelfCallSite/*!*/ site, RubyScope/*!*/ scope, object self, object[]/*!*/ args, object[]/*!*/ live,
            JitCallScope/*!*/ made) {
            RubyOps.RequireSufficientStack();
            object result = site.Call(site._light, scope, self, args);
            if (result == RubyOps.LightScopeRequired) {
                var rfc = RubyOps.EnterLightMethod(null);
                var own = site.MakeScope(scope, self, live, rfc);
                made.Scope = own;
                try {
                    result = site.Call(site._full, own, self, args);
                } catch (MethodUnwinder unwinder) when (RubyOps.IsMethodUnwinderTargetFrame(own, unwinder)) {
                    made.Returned = true;
                    return made.ReturnValue = unwinder.ReturnValue;
                } finally {
                    RubyOps.LeaveLightMethodFrame(rfc, own);
                }
                if (site._assignedSlot >= 0) {
                    own.ResolveAndSetLocalVariable(site._shape.VariableNames[site._assignedSlot], result);
                }
            }
            return result;
        }

        // ---- with an explicit receiver (see above) ----

        // How many calls the sites with an explicit receiver have made, and how many of them with a scope (IR_JIT_VERBOSE)
        internal static long ReceiverCalls, FullCalls;

        // The call on a light scope, the declaring scope: its value, or RubyOps.LightScopeRequired (nothing done), and the call
        // is then made again through InvokeFull. (Not inlined: the frame above a typed body tells a backtrace the line of its
        // call, JitFrames.)
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object InvokeLight0(JitSelfCallSite/*!*/ site, object receiver) {
            if (JitRuntime.Verbose) { ReceiverCalls++; }
            RubyOps.RequireSufficientStack();
            var s = (CallSite<Func<CallSite, RubyScope, object, object>>)site._light;
            return s.Target(s, site._scope, receiver);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object InvokeLight1(JitSelfCallSite/*!*/ site, object receiver, object a0) {
            if (JitRuntime.Verbose) { ReceiverCalls++; }
            RubyOps.RequireSufficientStack();
            var s = (CallSite<Func<CallSite, RubyScope, object, object, object>>)site._light;
            return s.Target(s, site._scope, receiver, a0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object InvokeLight2(JitSelfCallSite/*!*/ site, object receiver, object a0, object a1) {
            if (JitRuntime.Verbose) { ReceiverCalls++; }
            RubyOps.RequireSufficientStack();
            var s = (CallSite<Func<CallSite, RubyScope, object, object, object, object>>)site._light;
            return s.Target(s, site._scope, receiver, a0, a1);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object InvokeLight3(JitSelfCallSite/*!*/ site, object receiver, object a0, object a1, object a2) {
            if (JitRuntime.Verbose) { ReceiverCalls++; }
            RubyOps.RequireSufficientStack();
            var s = (CallSite<Func<CallSite, RubyScope, object, object, object, object, object>>)site._light;
            return s.Target(s, site._scope, receiver, a0, a1, a2);
        }

        /// <summary>
        /// The call through the full site, for one the light site answered RubyOps.LightScopeRequired for (a protected method,
        /// a library method that reads the caller's scope) where nothing of the body that runs after it reads that scope: the
        /// body's value (JitCompiler.EmitSiteCall), or a Ruby method (ScopeRequired). With a scope of the typed body's locals (<paramref name="live"/>), whose self is the
        /// body's. The value of a `return' run in it is the call's, which is the method's.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object InvokeFull(JitSelfCallSite/*!*/ site, object self, object receiver, object[]/*!*/ args, object[]/*!*/ live) {
            if (JitRuntime.Verbose) { FullCalls++; }
            var rfc = RubyOps.EnterLightMethod(null);
            var own = site.MakeScope(site._scope, self, live, rfc);
            _madeScopeCalls++;
            try {
                return site.Call(site._full, own, receiver, args);
            } catch (MethodUnwinder unwinder) when (RubyOps.IsMethodUnwinderTargetFrame(own, unwinder)) {
                return unwinder.ReturnValue;
            } finally {
                _madeScopeCalls--;
                RubyOps.LeaveLightMethodFrame(rfc, own);
            }
        }

        // InvokeFull calls with a scope that no interpreted frame or frame record stands for: the typed body's frame is on
        // the CLR stack alone (JitFrames). How many such calls the thread is in, for MadeScopeCall.
        [ThreadStatic] private static int _madeScopeCalls;

        /// <summary>
        /// Whether the thread is in a call InvokeFull made with a scope of a typed body's locals: what reads the place of its
        /// caller from the frame records (RubyUtils.DefaultEvalFileName, an eval's "(eval at file:line)") would pass the typed
        /// body over and name the line of the body's own caller.
        /// </summary>
        internal static bool MadeScopeCall {
            get { return _madeScopeCalls > 0; }
        }

        // the calls that answered RubyOps.LightScopeRequired where the typed body gave way (ScopeRequired): not bound again
        private static readonly ConditionalWeakTable<Node, object> _askedForScope = new ConditionalWeakTable<Node, object>();

        /// <summary>Whether the call <paramref name="node"/> has asked for its caller's scope in a typed body (ScopeRequired).</summary>
        internal static bool AskedForScope(Node/*!*/ node) {
            object unused;
            return _askedForScope.TryGetValue(node, out unused);
        }

        // the resume info of the typed body the site is in, for ScopeRequired (JitCompiler.WrapInterpResume)
        internal JitInterpResumeInfo Info;

        /// <summary>
        /// The light site answered RubyOps.LightScopeRequired (nothing done) for a call whose receiver and arguments are
        /// locals, instance variables, self or literals. A Ruby method reads no more of its caller than its self: a protected
        /// one, a missing one (method_missing), or any once a library method of the name has asked (the light rule that asks
        /// has no test), is called with a scope of the typed locals, which nothing keeps (InvokeFull). Anything else may read, write or keep the caller's
        /// scope (eval, binding, local_variables): the typed body gives way at the start of the call's statement, which the
        /// generic body runs again, making the call with its own scope. The body is profiled again, and the call is not
        /// bound when it is compiled again (AskedForScope).
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static object ScopeRequired(JitSelfCallSite/*!*/ site, object self, object receiver, object[]/*!*/ args, object[]/*!*/ live) {
            var context = site._scope.RubyContext;
            var cls = context.GetImmediateClassOf(receiver);
            var resolved = cls.ResolveMethod(site._name, VisibilityContext.AllVisible);
            if (!resolved.Found) {
                // a missing method: its method_missing, if a Ruby method or the one that raises
                resolved = cls.ResolveMethod(IronRuby.Compiler.Symbols.MethodMissing, VisibilityContext.AllVisible);
                if (resolved.Found && (resolved.Info.DeclaringModule == context.BasicObjectClass || resolved.Info.DeclaringModule == context.KernelModule)) {
                    return InvokeFull(site, self, receiver, args, live);
                }
            }
            if (resolved.Found && (resolved.Info is RubyMethodInfo || resolved.Info is RubyAttributeAccessorInfo)) {
                return InvokeFull(site, self, receiver, args, live);
            }
            _askedForScope.AddOrUpdate(site._node, null);
            var spec = (site.Info != null) ? site.Info.Specialization as JitStub.Specialization : null;
            if (spec != null) { spec.Stub.Reprofile(spec, "a call through a site asked for its scope"); }
            JitRuntime.CallReturnDeopt();
            return null;
        }

        // The scope the generic body would have here: its locals with the typed body's values, self, no block (a body that
        // resumes runs only for calls without one).
        private RubyMethodScope/*!*/ MakeScope(RubyScope/*!*/ declaringScope, object self, object[]/*!*/ live, RuntimeFlowControl/*!*/ rfc) {
            var names = _shape.VariableNames;
            MutableTuple locals = null;
            if (names.Length > 0) {
                var values = new object[names.Length];
                for (int i = 0; i < live.Length; i++) {
                    if (_liveSlots[i] >= 0) { values[_liveSlots[i]] = live[i]; }
                }
                locals = MutableTuple.MakeTuple(RubyOps.MakeObjectTupleType(names.Length), values);
            }
            return RubyOps.CreateMethodScopeLazy(_shape, declaringScope, _declaringModule, locals, self, null, null, rfc, null);
        }
    }

    /// <summary>
    /// What a typed body's call through its site leaves for the resume at the next statement (JitResumeInterp.ResumeTyped):
    /// the scope a self call made with a scope of the body's locals (JitSelfCallSite.Invoke) and the value of a `return' run
    /// in it; or, from a call with an explicit receiver, a value the body's local could not hold (Keep).
    /// </summary>
    public sealed class JitCallScope {
        internal RubyScope Scope;
        internal bool Returned;
        internal object ReturnValue;
        internal JitKeptSlot KeptSlot;
        internal object KeptValue;

        /// <summary>A scope was made, or a value kept (JitCompiler.CallReturnCheck).</summary>
        public static bool Made(JitCallScope made) {
            return made != null && (made.Scope != null || made.KeptSlot != null);
        }

        /// <summary>
        /// `x = o.m(...)' whose value does not fit x's type in the typed body (JitCompiler.KeepInLocal): the resume at the next
        /// statement takes it as x's (ResumeTyped), whether x is a local of the method or of a block run inline.
        /// </summary>
        public static JitCallScope Keep(JitKeptSlot/*!*/ slot, object value) {
            return new JitCallScope { KeptSlot = slot, KeptValue = value };
        }
    }

    /// <summary>Which of the values a resume is handed is the local a kept value is for (JitCompiler.WrapInterpResume); -1: none.</summary>
    public sealed class JitKeptSlot {
        internal int Index = -1;
        // `x = o.m(...)', the call
        internal readonly Node/*!*/ Node;

        internal JitKeptSlot(Node/*!*/ node) {
            Node = node;
        }

        // the calls that have returned a value their typed local could not hold: the local is an object in a body compiled after
        private static readonly ConditionalWeakTable<Node, object> _misfits = new ConditionalWeakTable<Node, object>();

        /// <summary>Records that <paramref name="node"/> returned a value its local could not hold; whether it had already.</summary>
        internal static bool Misfit(Node/*!*/ node) {
            object unused;
            if (_misfits.TryGetValue(node, out unused)) { return true; }
            _misfits.AddOrUpdate(node, null);
            return false;
        }

        internal static bool IsMisfit(Node/*!*/ node) {
            object unused;
            return _misfits.TryGetValue(node, out unused);
        }
    }
}
