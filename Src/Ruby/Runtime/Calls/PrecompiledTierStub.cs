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

using System;
using System.Threading;
using IronRuby.Builtins;

namespace IronRuby.Runtime.Calls {
    /// <summary>
    /// Stands in front of the body of a `def' the startup library compiled ahead of time (Util/aot, README part D) until the
    /// method is hot, and then forwards its calls to the def compiled from its source, as without the library.
    ///
    /// Code saved to disk is compiled without the runtime objects that the faster shapes of a body hold: a precompiled body is
    /// never a light frame (MethodDefinition.TransformBody's allowLightFrame: a light frame's shape and its sites are object
    /// constants) and outlines no loop (AstGenerator.CanReplaceLoops), so it makes its scope on every call. `[1, 2].tap { }'
    /// allocated 518 bytes a call with the library against 51 without it, and of core-small's shapes about a quarter were
    /// 5-60% slower with the library (Kernel#tap 1.61, String() 1.53, Array#dig 1.3-1.45).
    ///
    /// The library is for start-up, where most methods run a few times: the stub counts calls down from
    /// IR_AOT_TIER_UP (default <see cref="DefaultCalls"/>; 0 leaves every precompiled body in place) and, at zero, has the
    /// def compiled from its source (RubyMethodBody.CompileTierUp, the file's hash checked as for any def the library's code
    /// does not fit). One thread compiles; the others go on calling the precompiled body until the new one is published. The
    /// body then points its dispatchers at the new delegate (RubyMethodBody.OnLightCompiled, as for a LightLambda that has
    /// been compiled); a rule that holds the stub calls through it. The stub is a CLR frame without a Ruby name, which
    /// backtraces leave out, as they leave out JitStub's trampolines. One stub per compilation of the body: per runtime,
    /// and per declaring module where a def is compiled for more than one.
    /// </summary>
    internal abstract class PrecompiledTierStub {
        internal const int DefaultCalls = 1000;

        /// <summary>IR_AOT_TIER_UP=N: the calls a precompiled body takes before it is compiled from source; 0 never.</summary>
        internal static readonly int Calls = ReadCalls();

        internal const int DefaultLoopCalls = 100;

        /// <summary>
        /// IR_AOT_TIER_UP_LOOPS=N: the same for a def with a `while' or `until' loop (in its body or a block in it), where OSR
        /// is on: its precompiled body runs its loops without their compiled copies (code saved to disk outlines no loop), so it
        /// is compiled from source sooner. It used to be at its first call, which compiled nine defs during `gem list' (about
        /// 50 ms of a start-up). 0 leaves such bodies precompiled; with IR_AOT_TIER_UP=0 nothing is compiled from source.
        /// </summary>
        internal static readonly int LoopCalls = ReadCalls("IR_AOT_TIER_UP_LOOPS", DefaultLoopCalls);

        private static int ReadCalls() => ReadCalls("IR_AOT_TIER_UP", DefaultCalls);

        private static int ReadCalls(string name, int defaultCalls) {
            int n;
            string value = Environment.GetEnvironmentVariable(name);
            return (value != null && Int32.TryParse(value, out n)) ? Math.Max(n, 0) : defaultCalls;
        }

        private RubyMethodBody _body;
        private RubyScope _scope;
        private RubyModule _module;
        // calls left; a racy count, which at worst calls Fire a few calls late (Fire runs once)
        private int _countdown;
        private int _fired;

        /// <summary>Called once, with the delegate compiled from source, before calls go to it (see RubyMethodBody.WatchLightCompilation).</summary>
        internal Action<Delegate> Compiled;

        protected PrecompiledTierStub(RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module) {
            _body = body;
            _scope = scope;
            _module = module;
            _countdown = Calls;
        }

        protected abstract Type/*!*/ DelegateType { get; }
        protected abstract void Publish(Delegate/*!*/ compiled);

        /// <summary>
        /// A stub over <paramref name="precompiled"/>, a Ruby method's body delegate, that compiles the def from source after
        /// <paramref name="calls"/> calls; null for a type it has no stub for.
        /// </summary>
        internal static Delegate Create(Delegate/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module, int calls) {
            if (precompiled is Func<object, Proc, object> f0) { return (Func<object, Proc, object>)Counted(new PrecompiledTierStub0(f0, body, scope, module), calls).Call; }
            if (precompiled is Func<object, Proc, object, object> f1) { return (Func<object, Proc, object, object>)Counted(new PrecompiledTierStub1(f1, body, scope, module), calls).Call; }
            if (precompiled is Func<object, Proc, object, object, object> f2) { return (Func<object, Proc, object, object, object>)Counted(new PrecompiledTierStub2(f2, body, scope, module), calls).Call; }
            if (precompiled is Func<object, Proc, object, object, object, object> f3) { return (Func<object, Proc, object, object, object, object>)Counted(new PrecompiledTierStub3(f3, body, scope, module), calls).Call; }
            if (precompiled is Func<object, Proc, object, object, object, object, object> f4) { return (Func<object, Proc, object, object, object, object, object>)Counted(new PrecompiledTierStub4(f4, body, scope, module), calls).Call; }
            if (precompiled is Func<object, Proc, object, object, object, object, object, object> f5) { return (Func<object, Proc, object, object, object, object, object, object>)Counted(new PrecompiledTierStub5(f5, body, scope, module), calls).Call; }
            if (precompiled is Func<object, Proc, object[], object> fn) { return (Func<object, Proc, object[], object>)Counted(new PrecompiledTierStubN(fn, body, scope, module), calls).Call; }
            return null;
        }

        private static T Counted<T>(T stub, int calls) where T : PrecompiledTierStub {
            stub._countdown = calls;
            return stub;
        }

        /// <summary>Counts a call; true once the delegate compiled from source has been published (by this call or another).</summary>
        protected bool Tick() {
            if (--_countdown > 0) {
                return false;
            }
            Fire();
            return true;
        }

        private void Fire() {
            if (Interlocked.Exchange(ref _fired, 1) != 0) {
                return;
            }
            // no more counting, whatever the compilation gives
            _countdown = Int32.MaxValue;
            var body = _body;
            Delegate compiled = body.CompileTierUp(_scope, _module);
            _body = null;
            _scope = null;
            _module = null;
            if (compiled == null || compiled.GetType() != DelegateType) {
                if (Precompiled.PrecompiledCode.Trace) {
                    Console.Error.WriteLine("IronRuby.Startup: the def stays precompiled: " +
                        (compiled == null ? "its source is not the library's" : "compiled from source to a " + compiled.GetType()));
                }
                return;
            }
            Compiled?.Invoke(compiled);
            Publish(compiled);
        }
    }

    internal sealed class PrecompiledTierStub0 : PrecompiledTierStub {
        private readonly Func<object, Proc, object>/*!*/ _precompiled;
        private volatile Func<object, Proc, object> _target;

        internal PrecompiledTierStub0(Func<object, Proc, object>/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module)
            : base(body, scope, module) {
            _precompiled = precompiled;
        }

        protected override Type/*!*/ DelegateType { get { return typeof(Func<object, Proc, object>); } }
        protected override void Publish(Delegate/*!*/ compiled) { _target = (Func<object, Proc, object>)compiled; }

        internal object Call(object self, Proc block) {
            var target = _target;
            if (target != null || Tick() && (target = _target) != null) {
                return target(self, block);
            }
            return _precompiled(self, block);
        }
    }

    internal sealed class PrecompiledTierStub1 : PrecompiledTierStub {
        private readonly Func<object, Proc, object, object>/*!*/ _precompiled;
        private volatile Func<object, Proc, object, object> _target;

        internal PrecompiledTierStub1(Func<object, Proc, object, object>/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module)
            : base(body, scope, module) {
            _precompiled = precompiled;
        }

        protected override Type/*!*/ DelegateType { get { return typeof(Func<object, Proc, object, object>); } }
        protected override void Publish(Delegate/*!*/ compiled) { _target = (Func<object, Proc, object, object>)compiled; }

        internal object Call(object self, Proc block, object a0) {
            var target = _target;
            if (target != null || Tick() && (target = _target) != null) {
                return target(self, block, a0);
            }
            return _precompiled(self, block, a0);
        }
    }

    internal sealed class PrecompiledTierStub2 : PrecompiledTierStub {
        private readonly Func<object, Proc, object, object, object>/*!*/ _precompiled;
        private volatile Func<object, Proc, object, object, object> _target;

        internal PrecompiledTierStub2(Func<object, Proc, object, object, object>/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module)
            : base(body, scope, module) {
            _precompiled = precompiled;
        }

        protected override Type/*!*/ DelegateType { get { return typeof(Func<object, Proc, object, object, object>); } }
        protected override void Publish(Delegate/*!*/ compiled) { _target = (Func<object, Proc, object, object, object>)compiled; }

        internal object Call(object self, Proc block, object a0, object a1) {
            var target = _target;
            if (target != null || Tick() && (target = _target) != null) {
                return target(self, block, a0, a1);
            }
            return _precompiled(self, block, a0, a1);
        }
    }

    internal sealed class PrecompiledTierStub3 : PrecompiledTierStub {
        private readonly Func<object, Proc, object, object, object, object>/*!*/ _precompiled;
        private volatile Func<object, Proc, object, object, object, object> _target;

        internal PrecompiledTierStub3(Func<object, Proc, object, object, object, object>/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module)
            : base(body, scope, module) {
            _precompiled = precompiled;
        }

        protected override Type/*!*/ DelegateType { get { return typeof(Func<object, Proc, object, object, object, object>); } }
        protected override void Publish(Delegate/*!*/ compiled) { _target = (Func<object, Proc, object, object, object, object>)compiled; }

        internal object Call(object self, Proc block, object a0, object a1, object a2) {
            var target = _target;
            if (target != null || Tick() && (target = _target) != null) {
                return target(self, block, a0, a1, a2);
            }
            return _precompiled(self, block, a0, a1, a2);
        }
    }

    internal sealed class PrecompiledTierStub4 : PrecompiledTierStub {
        private readonly Func<object, Proc, object, object, object, object, object>/*!*/ _precompiled;
        private volatile Func<object, Proc, object, object, object, object, object> _target;

        internal PrecompiledTierStub4(Func<object, Proc, object, object, object, object, object>/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module)
            : base(body, scope, module) {
            _precompiled = precompiled;
        }

        protected override Type/*!*/ DelegateType { get { return typeof(Func<object, Proc, object, object, object, object, object>); } }
        protected override void Publish(Delegate/*!*/ compiled) { _target = (Func<object, Proc, object, object, object, object, object>)compiled; }

        internal object Call(object self, Proc block, object a0, object a1, object a2, object a3) {
            var target = _target;
            if (target != null || Tick() && (target = _target) != null) {
                return target(self, block, a0, a1, a2, a3);
            }
            return _precompiled(self, block, a0, a1, a2, a3);
        }
    }

    internal sealed class PrecompiledTierStub5 : PrecompiledTierStub {
        private readonly Func<object, Proc, object, object, object, object, object, object>/*!*/ _precompiled;
        private volatile Func<object, Proc, object, object, object, object, object, object> _target;

        internal PrecompiledTierStub5(Func<object, Proc, object, object, object, object, object, object>/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module)
            : base(body, scope, module) {
            _precompiled = precompiled;
        }

        protected override Type/*!*/ DelegateType { get { return typeof(Func<object, Proc, object, object, object, object, object, object>); } }
        protected override void Publish(Delegate/*!*/ compiled) { _target = (Func<object, Proc, object, object, object, object, object, object>)compiled; }

        internal object Call(object self, Proc block, object a0, object a1, object a2, object a3, object a4) {
            var target = _target;
            if (target != null || Tick() && (target = _target) != null) {
                return target(self, block, a0, a1, a2, a3, a4);
            }
            return _precompiled(self, block, a0, a1, a2, a3, a4);
        }
    }

    internal sealed class PrecompiledTierStubN : PrecompiledTierStub {
        private readonly Func<object, Proc, object[], object>/*!*/ _precompiled;
        private volatile Func<object, Proc, object[], object> _target;

        internal PrecompiledTierStubN(Func<object, Proc, object[], object>/*!*/ precompiled, RubyMethodBody/*!*/ body, RubyScope/*!*/ scope, RubyModule/*!*/ module)
            : base(body, scope, module) {
            _precompiled = precompiled;
        }

        protected override Type/*!*/ DelegateType { get { return typeof(Func<object, Proc, object[], object>); } }
        protected override void Publish(Delegate/*!*/ compiled) { _target = (Func<object, Proc, object[], object>)compiled; }

        internal object Call(object self, Proc block, object[] args) {
            var target = _target;
            if (target != null || Tick() && (target = _target) != null) {
                return target(self, block, args);
            }
            return _precompiled(self, block, args);
        }
    }
}
