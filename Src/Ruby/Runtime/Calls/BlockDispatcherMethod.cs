/* ****************************************************************************
 *
 * The dispatcher of a Proc made by Method#to_proc.
 *
 * The Proc calls the method through the Method object (`m.call(*args, &b)'), which is the generic block below: a block
 * whose only parameter is a rest one, so every call made an argument array and a RubyArray of them and dispatched a
 * splatted call - `m.to_proc.call(i)' took 87-102 ns where `m.call(i)' takes 39. A call of the Proc with up to three
 * arguments and no splat goes to a site of that many instead, as send's do: the same call of Method#call with the
 * same scope, self and block, with no array.
 *
 * ***************************************************************************/

using System;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Builtins;

namespace IronRuby.Runtime.Calls {
    internal sealed class BlockDispatcherMethod : BlockDispatcher {
        private readonly BlockDispatcher/*!*/ _generic;
        private readonly RubyMethod/*!*/ _method;
        private readonly RubyContext/*!*/ _context;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object>> _site0;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object>> _site1;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object, object>> _site2;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object, object, object>> _site3;

        internal BlockDispatcherMethod(BlockDispatcher/*!*/ generic, RubyMethod/*!*/ method, RubyContext/*!*/ context,
            BlockSignatureAttributes attributesAndArity, string sourcePath, int sourceLine)
            : base(attributesAndArity, sourcePath, sourceLine) {
            _generic = generic;
            _method = method;
            _context = context;
            _hasMethod = generic.HasMethod;
        }

        public override int ParameterCount { get { return _generic.ParameterCount; } }
        public override Delegate/*!*/ Method { get { return _generic.Method; } }

        internal override BlockDispatcher/*!*/ SetMethod(object/*!*/ method) {
            _generic.SetMethod(method);
            Volatile.Write(ref _hasMethod, true);
            return this;
        }

        // `call' on the Method object, with HasScope - the scope taken from the Proc (see RubyMethod.ToProc) - and the block
        private CallSite<T>/*!*/ GetSite<T>(ref CallSite<T> site, int argumentCount) where T : class {
            var result = Volatile.Read(ref site);
            if (result == null) {
                result = CallSite<T>.Create(RubyCallAction.Make(_context, "call",
                    new RubyCallSignature(argumentCount, RubyCallFlags.HasScope | RubyCallFlags.HasImplicitSelf | RubyCallFlags.HasBlock)));
                result = Interlocked.CompareExchange(ref site, result, null) ?? result;
            }
            return result;
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg) {
            var site = GetSite(ref _site0, 0);
            return site.Target(site, param.Proc.LocalScope, _method, procArg);
        }

        // a rest parameter alone: one argument is passed as it is, auto-splatted or not (BlockDispatcherUnsplatProcN)
        public override object InvokeNoAutoSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            return Invoke(param, self, procArg, arg1);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            var site = GetSite(ref _site1, 1);
            return site.Target(site, param.Proc.LocalScope, _method, procArg, arg1);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2) {
            var site = GetSite(ref _site2, 2);
            return site.Target(site, param.Proc.LocalScope, _method, procArg, arg1, arg2);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3) {
            var site = GetSite(ref _site3, 3);
            return site.Target(site, param.Proc.LocalScope, _method, procArg, arg1, arg2, arg3);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3, object arg4) {
            return _generic.Invoke(param, self, procArg, arg1, arg2, arg3, arg4);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object[]/*!*/ args) {
            return _generic.Invoke(param, self, procArg, args);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, IList/*!*/ splattee) {
            return _generic.InvokeSplat(param, self, procArg, splattee);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, IList/*!*/ splattee) {
            return _generic.InvokeSplat(param, self, procArg, arg1, splattee);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, IList/*!*/ splattee) {
            return _generic.InvokeSplat(param, self, procArg, arg1, arg2, splattee);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3, IList/*!*/ splattee) {
            return _generic.InvokeSplat(param, self, procArg, arg1, arg2, arg3, splattee);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3, object arg4, IList/*!*/ splattee) {
            return _generic.InvokeSplat(param, self, procArg, arg1, arg2, arg3, arg4, splattee);
        }

        public override object InvokeSplat(BlockParam/*!*/ param, object self, Proc procArg, object[]/*!*/ args, IList/*!*/ splattee) {
            return _generic.InvokeSplat(param, self, procArg, args, splattee);
        }

        public override object InvokeSplatRhs(BlockParam/*!*/ param, object self, Proc procArg, object[]/*!*/ args, IList/*!*/ splattee, object rhs) {
            return _generic.InvokeSplatRhs(param, self, procArg, args, splattee, rhs);
        }
    }
}
