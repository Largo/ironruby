/* ****************************************************************************
 *
 * The dispatchers of a Proc made by Method#to_proc and of one made by Symbol#to_proc.
 *
 * Each calls a method through a block whose only parameter is a rest one - the Method object's `call' (`m.call(*args, &b)'),
 * or the symbol's method on the first argument (`args.shift.send(name, *args, &b)') - so every call made an argument
 * array and a RubyArray of them and dispatched a splatted call: `m.to_proc.call(i)' took 112 ns where `m.call(i)' takes
 * 39, a yield to `&:m' 88 where a yield to `{ |x| x.m }' takes 64. A call of the Proc with up to three arguments and no
 * splat goes to a site of that many instead, as send's do: the same call, with no array. Anything else goes to the
 * generic dispatcher, which BlockDispatcherWrapper forwards to.
 *
 * ***************************************************************************/

using System;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Builtins;

namespace IronRuby.Runtime.Calls {
    internal abstract class BlockDispatcherWrapper : BlockDispatcher {
        protected readonly BlockDispatcher/*!*/ _generic;
        protected readonly RubyContext/*!*/ _context;

        protected BlockDispatcherWrapper(BlockDispatcher/*!*/ generic, RubyContext/*!*/ context, BlockSignatureAttributes attributesAndArity,
            string sourcePath, int sourceLine)
            : base(attributesAndArity, sourcePath, sourceLine) {
            _generic = generic;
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

        protected CallSite<T>/*!*/ GetSite<T>(ref CallSite<T> site, string/*!*/ name, RubyCallSignature signature) where T : class {
            var result = Volatile.Read(ref site);
            if (result == null) {
                result = CallSite<T>.Create(RubyCallAction.Make(_context, name, signature));
                result = Interlocked.CompareExchange(ref site, result, null) ?? result;
            }
            return result;
        }

        // a rest parameter alone: one argument is passed as it is, auto-splatted or not (BlockDispatcherUnsplatProcN)
        public override object InvokeNoAutoSplat(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            return Invoke(param, self, procArg, arg1);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg) {
            return _generic.Invoke(param, self, procArg);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            return _generic.Invoke(param, self, procArg, arg1);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2) {
            return _generic.Invoke(param, self, procArg, arg1, arg2);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3) {
            return _generic.Invoke(param, self, procArg, arg1, arg2, arg3);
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

    internal sealed class BlockDispatcherMethod : BlockDispatcherWrapper {
        private readonly RubyMethod/*!*/ _method;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object>> _site0;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object>> _site1;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object, object>> _site2;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object, object, object>> _site3;

        internal BlockDispatcherMethod(BlockDispatcher/*!*/ generic, RubyMethod/*!*/ method, RubyContext/*!*/ context,
            BlockSignatureAttributes attributesAndArity, string sourcePath, int sourceLine)
            : base(generic, context, attributesAndArity, sourcePath, sourceLine) {
            _method = method;
        }

        // `call' on the Method object, with HasScope - the scope taken from the Proc (see RubyMethod.ToProc) - and the block
        private static RubyCallSignature Signature(int argumentCount) {
            // an interop call, as the generic dispatcher's splatted site is (RubyMethod.ToProc), whose Method#call rule leaves out
            // the frame of Method#call, which MRI's proc of a method has none of (MethodCallFrames)
            return new RubyCallSignature(argumentCount,
                RubyCallFlags.HasScope | RubyCallFlags.HasImplicitSelf | RubyCallFlags.HasBlock | RubyCallFlags.IsInteropCall |
                RubyCallFlags.HidesMethodCallFrame);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg) {
            var site = GetSite(ref _site0, "call", Signature(0));
            return site.Target(site, param.Proc.LocalScope, _method, procArg);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            var site = GetSite(ref _site1, "call", Signature(1));
            return site.Target(site, param.Proc.LocalScope, _method, procArg, arg1);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2) {
            var site = GetSite(ref _site2, "call", Signature(2));
            return site.Target(site, param.Proc.LocalScope, _method, procArg, arg1, arg2);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3) {
            var site = GetSite(ref _site3, "call", Signature(3));
            return site.Target(site, param.Proc.LocalScope, _method, procArg, arg1, arg2, arg3);
        }
    }

    internal sealed class BlockDispatcherSymbol : BlockDispatcherWrapper {
        private readonly string/*!*/ _methodName;
        private readonly RubyScope/*!*/ _scope;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object>> _site0;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object>> _site1;
        private CallSite<Func<CallSite, RubyScope, object, Proc, object, object, object>> _site2;

        internal BlockDispatcherSymbol(BlockDispatcher/*!*/ generic, string/*!*/ methodName, RubyScope/*!*/ scope,
            BlockSignatureAttributes attributesAndArity)
            : base(generic, scope.RubyContext, attributesAndArity, null, 0) {
            _methodName = methodName;
            _scope = scope;
        }

        // the symbol's method called on the first argument, with the others and the block, as the generic block's splatted site
        // (Proc.CreateMethodInvoker), which also makes a keyword hash the last argument kept marked keywords again: a site of
        // fixed arguments passes a marked hash on as keywords itself
        private static RubyCallSignature Signature(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.HasScope | RubyCallFlags.HasBlock);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1) {
            var site = GetSite(ref _site0, _methodName, Signature(0));
            // Called with keywords alone (`:itself.to_proc.call(k: 1)`), the call's keyword hash is the receiver: a plain Hash
            // to the method and to whatever it hands self on to, as the generic dispatcher's rest list made it. Still marked,
            // the next method that takes keywords bound it as its keywords (RubyOps.ClearKeywordArguments).
            arg1 = RubyOps.ClearKeywordArguments(arg1);
            return site.Target(site, _scope, arg1, procArg);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2) {
            var site = GetSite(ref _site1, _methodName, Signature(1));
            return site.Target(site, _scope, arg1, procArg, arg2);
        }

        public override object Invoke(BlockParam/*!*/ param, object self, Proc procArg, object arg1, object arg2, object arg3) {
            var site = GetSite(ref _site2, _methodName, Signature(2));
            return site.Target(site, _scope, arg1, procArg, arg2, arg3);
        }
    }
}
