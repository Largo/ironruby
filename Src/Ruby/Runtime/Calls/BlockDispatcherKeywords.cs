/* ****************************************************************************
 *
 * The dispatchers of a block whose keyword parameters are lowered onto one trailing hidden parameter.
 *
 * `{ |a, k: 1| }' (and `{ |k: 1| }', `{ |a, b, **o| }': up to three plain positional parameters and keywords, nothing
 * else) is compiled as `{ |a, ?kw?| }' with the keyword prologue of a method (PrismAstBridge.LowerKeywords), where it
 * was the general lowering's `{ |*?args?| }', whose prologue takes the splat apart on every call: an array, a pop and
 * a shift per parameter, 3,800 instructions a call of `{ |x, k: 2| x + k }' against 1,500 for the same def.
 *
 * Only the dispatcher knows how many arguments a call passed, so it binds them as the general lowering did:
 *   - the last argument goes to ?kw? when it is a keyword hash (Hash.IsKeywordArguments): `call(k: 1)' gives a nil;
 *   - any other argument goes to the positional parameters, and those left over are dropped (a lambda has refused
 *     them already, RubyOps.RequireLambdaArity): `call(1, {k: 2})' gives k its default, as in MRI;
 *   - a single argument is auto-splatted only with two or more positional parameters, and then no element of it is
 *     keywords (MRI 3.2+: `proc { |a, k: 1| }.call([1, 2])' gives a = [1, 2]; `proc { |a, b, k: 1| }.call([1, 2, {k: 3}])'
 *     gives k = 1).
 * ?kw? left out receives the optional parameter's sentinel, and its default (the shared empty keyword hash, or a new
 * one under **rest) runs.
 *
 * ***************************************************************************/

using System;
using System.Collections;
using System.Collections.Generic;
using IronRuby.Builtins;

namespace IronRuby.Runtime.Calls {
    using BlockCallTarget1 = Func<BlockParam, object, object, object>;
    using BlockCallTarget2 = Func<BlockParam, object, object, object, object>;
    using BlockCallTarget3 = Func<BlockParam, object, object, object, object, object>;
    using BlockCallTarget4 = Func<BlockParam, object, object, object, object, object, object>;

    internal abstract class BlockDispatcherKeywords<T> : BlockDispatcher<T> where T : class {
        // the number of positional parameters, before ?kw?
        private readonly int _positional;

        protected BlockDispatcherKeywords(int positional, BlockSignatureAttributes attributesAndArity, string sourcePath, int sourceLine)
            : base(attributesAndArity, sourcePath, sourceLine) {
            _positional = positional;
        }

        public override int ParameterCount { get { return _positional + 1; } }

        /// <summary>The block's delegate: the positional parameters' values (those it has not, ignored) and ?kw?'s.</summary>
        protected abstract object Call(BlockParam/*!*/ param, object self, object p0, object p1, object p2, object keywords);

        internal static bool IsKeywords(object arg) {
            var hash = arg as Hash;
            return hash != null && hash.IsKeywordArguments;
        }

        // count arguments in a0..a3 (count <= 4)
        private object Bind(BlockParam/*!*/ param, object self, int count, object a0, object a1, object a2, object a3, bool autoSplat) {
            object keywords = MissingArg(_positional);
            if (count > 0) {
                object last = count == 1 ? a0 : count == 2 ? a1 : count == 3 ? a2 : a3;
                if (IsKeywords(last)) {
                    keywords = last;
                    count--;
                } else if (count == 1 && autoSplat && _positional >= 2) {
                    IList splattee = a0 as IList ?? Protocols.ImplicitTrySplat(param.RubyContext, a0);
                    if (splattee != null) {
                        return BindPositional(param, self, splattee, 0, splattee.Count, keywords);
                    }
                }
            }
            return Call(param, self,
                count > 0 ? Positional(a0) : MissingArg(0),
                count > 1 ? Positional(a1) : MissingArg(1),
                count > 2 ? Positional(a2) : MissingArg(2),
                keywords);
        }

        private object BindPositional(BlockParam/*!*/ param, object self, IList/*!*/ args, int start, int count, object keywords) {
            return Call(param, self,
                count > 0 ? Positional(args[start]) : MissingArg(0),
                count > 1 ? Positional(args[start + 1]) : MissingArg(1),
                count > 2 ? Positional(args[start + 2]) : MissingArg(2),
                keywords);
        }

        // any number of arguments, in a list
        private object Bind(BlockParam/*!*/ param, object self, IList/*!*/ args) {
            int count = args.Count;
            if (count <= 4) {
                return Bind(param, self, count,
                    count > 0 ? args[0] : null, count > 1 ? args[1] : null, count > 2 ? args[2] : null, count > 3 ? args[3] : null, true);
            }
            object keywords = MissingArg(_positional);
            if (IsKeywords(args[count - 1])) {
                keywords = args[count - 1];
                count--;
            }
            return BindPositional(param, self, args, 0, count, keywords);
        }

        private static List<object>/*!*/ NewList(int capacity, IList/*!*/ splattee) {
            return new List<object>(capacity + splattee.Count);
        }

        private static IList/*!*/ Append(List<object>/*!*/ list, IList/*!*/ splattee) {
            foreach (var item in splattee) {
                list.Add(item);
            }
            return list;
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg) {
            return Bind(param, self, 0, null, null, null, null, false);
        }

        public override object InvokeNoAutoSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            return Bind(param, self, 1, arg1, null, null, null, false);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            return Bind(param, self, 1, arg1, null, null, null, true);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2) {
            return Bind(param, self, 2, arg1, arg2, null, null, false);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3) {
            return Bind(param, self, 3, arg1, arg2, arg3, null, false);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3, object arg4) {
            return Bind(param, self, 4, arg1, arg2, arg3, arg4, false);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object[]/*!*/ args) {
            return Bind(param, self, args);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, IList/*!*/ splattee) {
            return Bind(param, self, splattee);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, IList/*!*/ splattee) {
            var list = NewList(1, splattee);
            list.Add(arg1);
            return Bind(param, self, Append(list, splattee));
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, IList/*!*/ splattee) {
            var list = NewList(2, splattee);
            list.Add(arg1); list.Add(arg2);
            return Bind(param, self, Append(list, splattee));
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3, IList/*!*/ splattee) {
            var list = NewList(3, splattee);
            list.Add(arg1); list.Add(arg2); list.Add(arg3);
            return Bind(param, self, Append(list, splattee));
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3, object arg4, IList/*!*/ splattee) {
            var list = NewList(4, splattee);
            list.Add(arg1); list.Add(arg2); list.Add(arg3); list.Add(arg4);
            return Bind(param, self, Append(list, splattee));
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object[]/*!*/ args, IList/*!*/ splattee) {
            var list = NewList(args.Length, splattee);
            list.AddRange(args);
            return Bind(param, self, Append(list, splattee));
        }

        public override object InvokeSplatRhs(BlockParam/*!*/ param, object self, Proc procArg, object[]/*!*/ args, IList/*!*/ splattee, object rhs) {
            var list = NewList(args.Length + 1, splattee);
            list.AddRange(args);
            Append(list, splattee);
            list.Add(rhs);
            return Bind(param, self, list);
        }
    }

    internal sealed class BlockDispatcherKeywords0 : BlockDispatcherKeywords<BlockCallTarget1> {
        public BlockDispatcherKeywords0(BlockSignatureAttributes attributesAndArity, string sourcePath, int sourceLine)
            : base(0, attributesAndArity, sourcePath, sourceLine) {
        }

        protected override object Call(BlockParam/*!*/ param, object self, object p0, object p1, object p2, object keywords) {
            return _block(param, self, keywords);
        }
    }

    internal sealed class BlockDispatcherKeywords1 : BlockDispatcherKeywords<BlockCallTarget2> {
        public BlockDispatcherKeywords1(BlockSignatureAttributes attributesAndArity, string sourcePath, int sourceLine)
            : base(1, attributesAndArity, sourcePath, sourceLine) {
        }

        protected override object Call(BlockParam/*!*/ param, object self, object p0, object p1, object p2, object keywords) {
            return _block(param, self, p0, keywords);
        }
    }

    internal sealed class BlockDispatcherKeywords2 : BlockDispatcherKeywords<BlockCallTarget3> {
        public BlockDispatcherKeywords2(BlockSignatureAttributes attributesAndArity, string sourcePath, int sourceLine)
            : base(2, attributesAndArity, sourcePath, sourceLine) {
        }

        protected override object Call(BlockParam/*!*/ param, object self, object p0, object p1, object p2, object keywords) {
            return _block(param, self, p0, p1, keywords);
        }
    }

    internal sealed class BlockDispatcherKeywords3 : BlockDispatcherKeywords<BlockCallTarget4> {
        public BlockDispatcherKeywords3(BlockSignatureAttributes attributesAndArity, string sourcePath, int sourceLine)
            : base(3, attributesAndArity, sourcePath, sourceLine) {
        }

        protected override object Call(BlockParam/*!*/ param, object self, object p0, object p1, object p2, object keywords) {
            return _block(param, self, p0, p1, p2, keywords);
        }
    }
}
