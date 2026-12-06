/* ****************************************************************************
 *
 * The DLR interpreter's resume targets (Build/dlr-patches/0113): a frame entered by LightLambda.Interpret with a state
 * jumps from an instruction near the lambda's start to a point marked while the lambda was light-compiled, entering the
 * regions on the way as running into them would have - a finally block's continuation, a block's variable initializers,
 * the entry code the language names - and carries on from there. It is how the method JIT is to hand the rest of a call
 * to the generic body when a typed body gives up after it has done something observable.
 *
 * Each test builds a tree with a dispatch first (ResumeDispatch) and marks (ResumeMark), runs it once from the top, then
 * resumes it at a mark, and compares the trace each run leaves (Tests.Trace) with the one the code would leave if it had
 * got there by itself.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.Scripting.Generation;
using Microsoft.Scripting.Interpreter;
using Microsoft.Scripting.Utils;

namespace IronRuby.Tests {
    using Ast = Expression;

    public partial class Tests {
        #region Resume helpers

        /// <summary>A point a resume can jump to: marked when the lambda is light-compiled. Nothing when compiled to IL.</summary>
        private sealed class ResumeMark : Expression, IInstructionProvider {
            internal ResumeTarget Target;

            public override ExpressionType NodeType => ExpressionType.Extension;
            public override Type Type => typeof(void);
            public override bool CanReduce => true;
            public override Expression Reduce() => Ast.Empty();
            protected override Expression VisitChildren(ExpressionVisitor visitor) => this;

            public void AddInstructions(LightCompiler compiler) {
                Target = compiler.MarkResumeTarget();
            }
        }

        /// <summary>The start or the end of code a region runs when it is entered, which a jump into the region runs too.</summary>
        private sealed class EntryMark : Expression, IInstructionProvider {
            internal int Index = -1;

            public override ExpressionType NodeType => ExpressionType.Extension;
            public override Type Type => typeof(void);
            public override bool CanReduce => true;
            public override Expression Reduce() => Ast.Empty();
            protected override Expression VisitChildren(ExpressionVisitor visitor) => this;

            public void AddInstructions(LightCompiler compiler) {
                Index = compiler.Instructions.Count;
            }
        }

        /// <summary>What Interpret hands the frame: the mark to jump to, the entry code on the way, the values of the locals.</summary>
        private sealed class ResumeRequest {
            internal ResumeMark Target;
            internal int[] EntryCode;
            internal object[] Values;
        }

        [ThreadStatic]
        private static object[] _resumeValues;

        public static object ResumeValue(int index) {
            return _resumeValues[index];
        }

        /// <summary>
        /// The dispatch: on a frame that carries a request, runs <see cref="OnResume"/> (the writes of the locals, which read
        /// ResumeValue) and jumps to the request's mark; otherwise nothing.
        /// </summary>
        private sealed class ResumeDispatch : Expression, IInstructionProvider {
            internal Expression OnResume;
            internal ResumeTarget Source;

            public override ExpressionType NodeType => ExpressionType.Extension;
            public override Type Type => typeof(void);
            public override bool CanReduce => true;
            public override Expression Reduce() => Ast.Empty();
            protected override Expression VisitChildren(ExpressionVisitor visitor) => this;

            public void AddInstructions(LightCompiler compiler) {
                var skip = compiler.Instructions.MakeLabel();
                compiler.Instructions.Emit(new TakeInstruction());
                compiler.Instructions.EmitBranchFalse(skip);
                if (OnResume != null) {
                    compiler.Compile(Ast.Block(OnResume, Ast.Empty()));
                }
                Source = compiler.MarkResumeTarget();
                compiler.Instructions.Emit(new JumpInstruction(this));
                compiler.Instructions.MarkLabel(skip);
            }

            private sealed class TakeInstruction : Instruction {
                public override int ProducedStack => 1;

                public override int Run(InterpretedFrame frame) {
                    var request = frame.ResumeState as ResumeRequest;
                    if (request != null) {
                        _resumeValues = request.Values;
                    }
                    frame.Push(request != null);
                    return 1;
                }
            }

            private sealed class JumpInstruction : Instruction {
                private readonly ResumeDispatch _dispatch;

                internal JumpInstruction(ResumeDispatch dispatch) {
                    _dispatch = dispatch;
                }

                public override int Run(InterpretedFrame frame) {
                    var request = (ResumeRequest)frame.ResumeState;
                    frame.ResumeState = null;
                    _resumeValues = null;
                    return frame.GotoResume(_dispatch.Source, request.Target.Target, request.EntryCode);
                }
            }
        }

        private static Expression TraceOf(object value) {
            return Ast.Call(null, typeof(Tests).GetMethod("Trace"), Ast.Constant(value, typeof(object)));
        }

        private static Expression TraceOf(Expression value) {
            return Ast.Call(null, typeof(Tests).GetMethod("Trace"), Ast.Convert(value, typeof(object)));
        }

        /// <summary>
        /// Runs the lambda from the top, then resumes it at <paramref name="target"/> (interpreted, and once more after a compile
        /// to IL: Interpret runs the interpreted form whatever the delegate has become), and checks each run's trace.
        /// </summary>
        private object ResumeTest(LambdaExpression lambda, ResumeMark target, int[] entryCode, object[] values,
            object[] expectedFromTop, object[] expectedResumed, params object[] arguments) {

            object result = null;
            foreach (int threshold in new[] { Int32.MaxValue, 0 }) {
                var compiled = lambda.LightCompile(threshold);
                _trace.Clear();
                compiled.DynamicInvoke(arguments);
                Assert(_trace.ToArray().ValueEquals(expectedFromTop), "from the top: " + String.Join(", ", _trace));

                var light = (LightLambda)compiled.Target;
                Assert(light.CanInterpret);
                // twice: the second jump takes the plan the first worked out
                for (int i = 0; i < 2; i++) {
                    _trace.Clear();
                    result = light.Interpret(new ResumeRequest { Target = target, EntryCode = entryCode, Values = values }, arguments);
                    Assert(_trace.ToArray().ValueEquals(expectedResumed), "resumed: " + String.Join(", ", _trace));
                }
            }
            return result;
        }

        private static int[] EntryCode(params EntryMark[] marks) {
            var result = new int[marks.Length];
            for (int i = 0; i < marks.Length; i++) {
                result[i] = marks[i].Index;
            }
            return result;
        }

        #endregion

        /// <summary>A point in a block: the statements before it do not run, the ones after do, and the lambda's value is theirs.</summary>
        [Options(NoRuntime = true)]
        public void Resume_Block1() {
            var m1 = new ResumeMark();
            var m2 = new ResumeMark();
            var lambda = Ast.Lambda<Func<int>>(Ast.Block(
                new ResumeDispatch(),
                TraceOf(0), m1, TraceOf(1), m2, TraceOf(2),
                Ast.Constant(7)
            ));
            object result = ResumeTest(lambda, m2, null, null, new object[] { 0, 1, 2 }, new object[] { 2 });
            Assert((int)result == 7);
            ResumeTest(lambda, m1, null, null, new object[] { 0, 1, 2 }, new object[] { 1, 2 });
        }

        /// <summary>A point in a try region with a finally block: the jump enters the region, and the finally block runs once.</summary>
        [Options(NoRuntime = true)]
        public void Resume_TryFinally1() {
            var m = new ResumeMark();
            var lambda = Ast.Lambda<Action>(Ast.Block(
                new ResumeDispatch(),
                TraceOf(0),
                Ast.TryFinally(
                    Ast.Block(TraceOf(1), m, TraceOf(2)),
                    TraceOf("finally")
                ),
                TraceOf(3)
            ));
            ResumeTest(lambda, m, null, null, new object[] { 0, 1, 2, "finally", 3 }, new object[] { 2, "finally", 3 });
        }

        /// <summary>
        /// Two try regions with finally blocks and one with a handler around them: an exception thrown after the point runs both
        /// finally blocks, innermost first, and the handler takes it (handlers are found by instruction index).
        /// </summary>
        [Options(NoRuntime = true)]
        public void Resume_TryFinallyCatch1() {
            var m = new ResumeMark();
            var lambda = Ast.Lambda<Action>(Ast.Block(
                new ResumeDispatch(),
                TraceOf(0),
                Ast.TryCatch(
                    Ast.TryFinally(
                        Ast.TryFinally(
                            Ast.Block(TraceOf(1), m, TraceOf(2), Ast.Throw(Ast.New(typeof(InvalidOperationException)))),
                            TraceOf("f1")
                        ),
                        TraceOf("f2")
                    ),
                    Ast.Catch(typeof(InvalidOperationException), TraceOf("caught"))
                ),
                TraceOf(3)
            ));
            ResumeTest(lambda, m, null, null, new object[] { 0, 1, 2, "f1", "f2", "caught", 3 }, new object[] { 2, "f1", "f2", "caught", 3 });
        }

        /// <summary>
        /// A point inside a loop body, in the middle of an iteration: the rest of that iteration runs, then the loop goes on
        /// through its head, with the loop variable written by the dispatch.
        /// </summary>
        [Options(NoRuntime = true)]
        public void Resume_Loop1() {
            var m = new ResumeMark();
            var i = Ast.Variable(typeof(int), "i");
            var brk = Ast.Label();
            var lambda = Ast.Lambda<Func<int>>(Ast.Block(new[] { i },
                new ResumeDispatch { OnResume = Ast.Assign(i, Ast.Convert(Ast.Call(typeof(Tests).GetMethod("ResumeValue"), Ast.Constant(0)), typeof(int))) },
                Ast.Assign(i, Ast.Constant(0)),
                Ast.Loop(Ast.Block(
                    Ast.IfThen(Ast.GreaterThanOrEqual(i, Ast.Constant(3)), Ast.Break(brk)),
                    TraceOf(i),
                    m,
                    TraceOf(Ast.Multiply(i, Ast.Constant(10))),
                    Ast.Assign(i, Ast.Add(i, Ast.Constant(1)))
                ), brk),
                i
            ));
            object result = ResumeTest(lambda, m, null, new object[] { 1 }, new object[] { 0, 0, 1, 10, 2, 20 }, new object[] { 10, 2, 20 });
            Assert((int)result == 3);
        }

        /// <summary>
        /// The shape of a Ruby while loop in a method (WhileLoopExpression): entry code (EnterLoop) in a try region whose
        /// finally block leaves the loop, a loop whose body is a try region with two handlers, a nested
        /// loop of the same shape, and a point in the inner body. The entry code of both loops runs on the way in, and each
        /// finally block once on the way out.
        /// </summary>
        [Options(NoRuntime = true)]
        public void Resume_WhileShape1() {
            var m = new ResumeMark();
            var i = Ast.Variable(typeof(int), "i");
            var j = Ast.Variable(typeof(int), "j");
            var e1 = new EntryMark();
            var e2 = new EntryMark();
            var e3 = new EntryMark();
            var e4 = new EntryMark();
            Func<string, Expression, Expression, EntryMark, EntryMark, Expression> loop = (name, counter, body, start, end) => {
                var brk = Ast.Label();
                return Ast.TryFinally(
                    Ast.Block(
                        start, TraceOf("enter " + name), end,
                        Ast.Loop(
                            Ast.TryCatch(
                                Ast.Block(
                                    Ast.IfThen(Ast.GreaterThanOrEqual(counter, Ast.Constant(2)), Ast.Break(brk)),
                                    body,
                                    Ast.Assign(counter, Ast.Add(counter, Ast.Constant(1))),
                                    Ast.Empty()
                                ),
                                Ast.Catch(typeof(ArgumentException), TraceOf("redo")),
                                Ast.Catch(typeof(InvalidOperationException), TraceOf("break"))
                            ),
                            brk
                        )
                    ),
                    TraceOf("leave " + name)
                );
            };
            var lambda = Ast.Lambda<Action>(Ast.Block(new[] { i, j },
                new ResumeDispatch {
                    OnResume = Ast.Block(
                        Ast.Assign(i, Ast.Convert(Ast.Call(typeof(Tests).GetMethod("ResumeValue"), Ast.Constant(0)), typeof(int))),
                        Ast.Assign(j, Ast.Convert(Ast.Call(typeof(Tests).GetMethod("ResumeValue"), Ast.Constant(1)), typeof(int)))
                    )
                },
                loop("outer", i, Ast.Block(
                    Ast.Assign(j, Ast.Constant(0)),
                    loop("inner", j, Ast.Block(TraceOf(Ast.Add(Ast.Multiply(i, Ast.Constant(10)), j)), m, TraceOf("after")), e3, e4)
                ), e1, e2)
            ));
            ResumeTest(lambda, m, null, new object[] { 1, 0 },
                new object[] { "enter outer", "enter inner", 0, "after", 1, "after", "leave inner", "enter inner", 10, "after", 11, "after", "leave inner", "leave outer" },
                new object[] { "after", 11, "after", "leave inner", "leave outer" });
            // with the loops' entry code, as a jump into them runs it
            ResumeTest(lambda, m, EntryCode(e1, e2, e3, e4), new object[] { 1, 0 },
                new object[] { "enter outer", "enter inner", 0, "after", 1, "after", "leave inner", "enter inner", 10, "after", 11, "after", "leave inner", "leave outer" },
                new object[] { "enter outer", "enter inner", "after", 11, "after", "leave inner", "leave outer" });
        }

        /// <summary>A point in a branch of a conditional: the test is not evaluated again, and the code after the conditional runs.</summary>
        [Options(NoRuntime = true)]
        public void Resume_Conditional1() {
            var m = new ResumeMark();
            var lambda = Ast.Lambda<Action>(Ast.Block(
                new ResumeDispatch(),
                Ast.IfThenElse(
                    Ast.Block(TraceOf("test"), Ast.Constant(true)),
                    Ast.Block(TraceOf("then"), Ast.Empty()),
                    Ast.Block(TraceOf("else"), m, TraceOf("else 2"))
                ),
                TraceOf("end")
            ));
            ResumeTest(lambda, m, null, null, new object[] { "test", "then", "end" }, new object[] { "else 2", "end" });
        }

        /// <summary>
        /// The variables of a block the jump enters are initialized: the dispatch's own temporary, in a block that ended, shares
        /// its slot with the variable of the block the point is in (blocks that do not overlap share slots), and a variable a
        /// nested lambda closes over gets its box.
        /// </summary>
        [Options(NoRuntime = true)]
        public void Resume_BlockVariables1() {
            var m = new ResumeMark();
            var t = Ast.Variable(typeof(int), "t");
            var v = Ast.Variable(typeof(int), "v");
            var w = Ast.Variable(typeof(int), "w");
            var lambda = Ast.Lambda<Action>(Ast.Block(
                new ResumeDispatch { OnResume = Ast.Block(new[] { t }, Ast.Assign(t, Ast.Constant(42)), Ast.Empty()) },
                TraceOf(0),
                Ast.Block(new[] { v, w },
                    m,
                    TraceOf(v),
                    Ast.Assign(w, Ast.Constant(5)),
                    Ast.Invoke(Ast.Lambda<Action>(TraceOf(w)))
                )
            ));
            ResumeTest(lambda, m, null, null, new object[] { 0, 0, 5 }, new object[] { 0, 5 });
        }

        /// <summary>
        /// Points a jump cannot enter: in a catch handler, in a finally block, and where the evaluation stack holds a value (an
        /// argument evaluated before the point).
        /// </summary>
        [Options(NoRuntime = true)]
        public void Resume_Refused1() {
            var inCatch = new ResumeMark();
            var inFinally = new ResumeMark();
            var inArgument = new ResumeMark();
            var ok = new ResumeMark();
            var inFault = new ResumeMark();
            var sibling1 = new ResumeMark();
            var sibling2 = new ResumeMark();
            var nested = new ResumeMark();
            var dispatch = new ResumeDispatch();
            var lambda = Ast.Lambda<Action>(Ast.Block(
                dispatch,
                Ast.TryCatchFinally(
                    Ast.Block(ok, TraceOf(0)),
                    Ast.Block(inFinally, TraceOf(1)),
                    Ast.Catch(typeof(Exception), Ast.Block(inCatch, TraceOf(2)))
                ),
                TraceOf(Ast.Call(typeof(String).GetMethod("Concat", new[] { typeof(object), typeof(object) }), Ast.Constant(3, typeof(object)), Ast.Block(inArgument, Ast.Constant(4, typeof(object))))),
                // a catch of every exception that ends in a rethrow, which the light compiler runs as a fault
                Ast.TryCatch(TraceOf(5), Ast.Catch(typeof(Exception), Ast.Block(inFault, TraceOf(6), Ast.Rethrow()))),
                // two try regions with finally blocks one after the other: a jump may enter the second from the top, not from
                // inside the first; nor leave a region for a point outside it
                Ast.TryFinally(Ast.Block(sibling1, TraceOf(7), Ast.TryFinally(Ast.Block(nested, TraceOf(8)), TraceOf(9))), TraceOf(10)),
                Ast.TryFinally(Ast.Block(sibling2, TraceOf(11)), TraceOf(12))
            ));
            lambda.LightCompile(Int32.MaxValue);
            Assert(ok.Target.Refusal == null && ok.Target.CanJumpFrom(dispatch.Source));
            Assert(inCatch.Target.Refusal == "in a catch handler" && !inCatch.Target.CanJumpFrom(dispatch.Source));
            Assert(inFinally.Target.Refusal == "in a finally block" && !inFinally.Target.CanJumpFrom(dispatch.Source));
            Assert(inArgument.Target.Refusal == null && !inArgument.Target.CanJumpFrom(dispatch.Source));
            Assert(inFault.Target.Refusal == "in a fault handler" && !inFault.Target.CanJumpFrom(dispatch.Source));
            Assert(sibling2.Target.CanJumpFrom(dispatch.Source) && !sibling2.Target.CanJumpFrom(sibling1.Target));
            Assert(nested.Target.CanJumpFrom(sibling1.Target) && !ok.Target.CanJumpFrom(sibling1.Target) && !sibling2.Target.CanJumpFrom(nested.Target));
        }

        public static void ResumeEntryHook() {
            Trace("entry");
            if (_entryThrows) {
                throw new InvalidOperationException();
            }
        }

        [ThreadStatic]
        private static bool _entryThrows;

        /// <summary>
        /// Entry code that throws on the way in meets what it would have met had it run in its place: the handler around it,
        /// the finally block of the region it is in, and not the finally block of a region further on that it never entered.
        /// </summary>
        [Options(NoRuntime = true)]
        public void Resume_EntryCodeThrows1() {
            var m = new ResumeMark();
            var e1 = new EntryMark();
            var e2 = new EntryMark();
            var lambda = Ast.Lambda<Action>(Ast.Block(
                new ResumeDispatch(),
                TraceOf(0),
                Ast.TryCatch(
                    Ast.TryFinally(
                        Ast.Block(
                            e1, Ast.Call(typeof(Tests).GetMethod("ResumeEntryHook")), e2,
                            Ast.TryFinally(Ast.Block(TraceOf(1), m, TraceOf(2)), TraceOf("inner finally"))
                        ),
                        TraceOf("outer finally")
                    ),
                    Ast.Catch(typeof(InvalidOperationException), TraceOf("caught"))
                ),
                TraceOf(3)
            ));
            var compiled = lambda.LightCompile(Int32.MaxValue);
            _trace.Clear();
            compiled();
            Assert(_trace.ToArray().ValueEquals(new object[] { 0, "entry", 1, 2, "inner finally", "outer finally", 3 }));
            var light = (LightLambda)compiled.Target;
            foreach (bool throws in new[] { false, true }) {
                _trace.Clear();
                _entryThrows = throws;
                try {
                    light.Interpret(new ResumeRequest { Target = m, EntryCode = EntryCode(e1, e2) });
                } finally {
                    _entryThrows = false;
                }
                Assert(_trace.ToArray().ValueEquals(throws
                    ? new object[] { "entry", "outer finally", "caught", 3 }
                    : new object[] { "entry", 2, "inner finally", "outer finally", 3 }), String.Join(", ", _trace));
            }
        }
    }
}
