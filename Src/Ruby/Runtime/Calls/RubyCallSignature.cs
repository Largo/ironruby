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

using System.Linq.Expressions;

using System;
using System.Diagnostics;
using System.Dynamic;
using IronRuby.Compiler;
using IronRuby.Compiler.Generation;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Runtime.Calls {
    using Ast = Expression;

    public enum RubyCallFlags {
        None = 0,
        HasScope = 1,
        HasSplattedArgument = 2,

        // an additional argument following splat arguments (e.g. target[args, *splat]=rhs)
        HasRhsArgument = 4,

        /// <summary>
        /// The site must propagate return from the block as implemented in <see cref="RubyOps.MethodPropagateReturn"/>.
        /// This means that if the method that uses the site itself takes a block no action is needed, just pass the return value thru.
        /// If it doesn't take a block but is yielding to a user block (a rare case) it needs to throw <see cref="MethodUnwinder"/> exception
        /// if the yielded block returns.
        /// </summary>
        HasBlock = 8,

        // Used for private visibility check. By default method call sites have explicit self, so private methods are not visible.
        HasImplicitSelf = 16,

        // Interop calls can only see Ruby-public members.
        IsInteropCall = 32,

        // CallAction only: If the resolved method is a Ruby method call it otherwise invoke #base# method on target's type.
        // Used in method overrides defined in types emitted for Ruby classes that derive from CLR type.
        IsVirtualCall = 64,

        // CallAction only: Skip the immediate class of the target in method resolution. Lexically unbound super calls.
        IsSuperCall = 128,

        // SuperCallAction only: the super site dynamically loads its parameters from scope.
        HasImplicitArguments = 128,

        // CallAction only: a bare identifier that could have been a local variable (`foo`, no receiver,
        // arguments nor parentheses). When nothing answers it MRI raises NameError "undefined local
        // variable or method" rather than NoMethodError.
        IsVariableCall = 256,

        // CallAction only: a call written in Ruby source with a block (literal or &arg), as opposed
        // to one a library method makes. Only such a call warns that the callee ignores the block.
        HasSourceBlock = 512,

        // CallAction only: a call in a method that runs without its scope (MethodDefinition.TransformLightFrame). The scope
        // argument is the scope the method was defined in, which shares the method's runtime and nothing else. A rule that
        // would read the scope - its value or its expression - returns RubyOps.LightScopeRequired instead, and the method
        // makes its scope and repeats the call on an ordinary site (see CallArguments.ScopeRead).
        HasLightScope = 1024,

        // CallAction only: the splatted argument is an array the call site made for this call - `f(*a, x)', `f(*a, *b)' -
        // which nothing else refers to. A rule may then give it to the callee as its rest parameter instead of copying it
        // (ArgsBuilder.AddCallArguments). Not a site that splats an array of the program's own (`f(*a)'), which the callee
        // must not share.
        HasFreshSplat = 2048,

        // CallAction only, with HasLightScope: a call in a method that runs without its scope and that nothing in its body
        // reads $~ of (MethodDefinition.IsMatchSink). A library method of String, Symbol or Regexp, which takes the scope only to
        // store $~ in it and for its runtime, is then given the scope argument, which is the frame's sink - a scope that holds
        // nothing but $~ (RubyOps.TakeMatchSink) - instead of reading the frame's scope (CallArguments.MatchSink).
        HasMatchSink = 4096,

        // A splat written in Ruby source, in a call with no `**' among its arguments (`f(*a)', not `f(*a, **h)'): the one
        // kind of call at which a ruby2_keywords hash ending the list is made keyword arguments again (RubyOps.
        // SplatRuby2Keywords, read by MetaObjectBuilder.AddSplattedArgumentTest, ArgsBuilder, RubyOverloadResolver,
        // RubyMethodGroupBase and LibraryDispatcher). CRuby 4.0 looks at the mark only there (vm_caller_setup_arg_splat, for
        // a call without kw_splat): with an explicit `**' - even one that passes nothing - the hash stays a positional
        // argument, the same object with its mark, and a C method passing its arguments on (Class#new to #initialize, a
        // Method's proc, Kernel#send) passes them as they came. So a site a library method makes never converts.
        HasRuby2KeywordsSplat = 8192,

        // CallAction only: a call of Method#call (#[], #===) that a library method makes for a Method in place of MRI's own C
        // call of the method - UnboundMethod#bind_call's, a Method's Proc's - which shows no Method#call frame. Any other call of
        // Method#call, Kernel#public_send's and send's included, has the frame (MethodCallFrames).
        HidesMethodCallFrame = 16384,
    }
        
    /// <summary>
    /// RubyScope/RubyContext, (self), (argument){ArgumentCount}, (splatted-argument)?, (block)?
    /// </summary>
    public struct RubyCallSignature : IEquatable<RubyCallSignature> {
        private const int FlagsCount = 15;

        private const int ResolveOnlyArgumentCount = (int)(UInt32.MaxValue >> FlagsCount);
        private const int MaxArgumentCount = ResolveOnlyArgumentCount - 1;
        private const uint FlagsMask = (1 << FlagsCount) - 1;

        private readonly uint _countAndFlags;

        public bool HasImplicitSelf { get { return (_countAndFlags & (uint)RubyCallFlags.HasImplicitSelf) != 0; } }
        public bool HasScope { get { return (_countAndFlags & (uint)RubyCallFlags.HasScope) != 0; } }
        public bool HasBlock { get { return (_countAndFlags & (uint)RubyCallFlags.HasBlock) != 0; } }
        public bool HasSplattedArgument { get { return (_countAndFlags & (uint)RubyCallFlags.HasSplattedArgument) != 0; } }
        public bool HasRhsArgument { get { return (_countAndFlags & (uint)RubyCallFlags.HasRhsArgument) != 0; } }
        public bool IsInteropCall { get { return (_countAndFlags & (uint)RubyCallFlags.IsInteropCall) != 0; } }
        public bool IsVirtualCall { get { return (_countAndFlags & (uint)RubyCallFlags.IsVirtualCall) != 0; } }
        public bool HasImplicitArguments { get { return (_countAndFlags & (uint)RubyCallFlags.HasImplicitArguments) != 0; } }
        public bool IsSuperCall { get { return (_countAndFlags & (uint)RubyCallFlags.IsSuperCall) != 0; } }
        public bool IsVariableCall { get { return (_countAndFlags & (uint)RubyCallFlags.IsVariableCall) != 0; } }
        public bool HasSourceBlock { get { return (_countAndFlags & (uint)RubyCallFlags.HasSourceBlock) != 0; } }
        public bool HasLightScope { get { return (_countAndFlags & (uint)RubyCallFlags.HasLightScope) != 0; } }
        public bool HasFreshSplat { get { return (_countAndFlags & (uint)RubyCallFlags.HasFreshSplat) != 0; } }
        public bool HasMatchSink { get { return (_countAndFlags & (uint)RubyCallFlags.HasMatchSink) != 0; } }
        public bool HasRuby2KeywordsSplat { get { return (_countAndFlags & (uint)RubyCallFlags.HasRuby2KeywordsSplat) != 0; } }
        public bool HidesMethodCallFrame { get { return (_countAndFlags & (uint)RubyCallFlags.HidesMethodCallFrame) != 0; } }

        // defined? ignores arguments hence we can use one argument number (max) to represent resolve only sites:
        public bool ResolveOnly { get { return ArgumentCount == ResolveOnlyArgumentCount; } }

        public int ArgumentCount { get { return (int)(_countAndFlags >> FlagsCount); } }
        internal RubyCallFlags Flags { get { return (RubyCallFlags)(_countAndFlags & FlagsMask); } }

        /// <summary>
        /// Used by defined? operator applied on methods.
        /// </summary>
        private RubyCallSignature(RubyCallFlags flags) {
            Debug.Assert(((int)flags >> FlagsCount) == 0);
            _countAndFlags = ((uint)ResolveOnlyArgumentCount << FlagsCount) | (uint)flags;
        }

        public RubyCallSignature(int argumentCount, RubyCallFlags flags) {
            Debug.Assert(argumentCount >= 0 && argumentCount <= MaxArgumentCount);
            Debug.Assert(((int)flags >> FlagsCount) == 0);

            _countAndFlags = ((uint)argumentCount << FlagsCount) | (uint)flags;
        }

        [Emitted, Obsolete("Do not use from code"), CLSCompliant(false)]
        public RubyCallSignature(uint countAndFlags) {
            _countAndFlags = countAndFlags;
        }

        internal static bool TryCreate(CallInfo callInfo, out RubyCallSignature callSignature) {
            callSignature = RubyCallSignature.Interop(callInfo.ArgumentCount);
            return callInfo.ArgumentNames.Count != 0;
        }

        public static RubyCallSignature WithImplicitSelf(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.HasImplicitSelf);
        }
        
        public static RubyCallSignature Simple(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.None);
        }

        public static RubyCallSignature Interop(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.IsInteropCall);
        }

        public static RubyCallSignature WithBlock(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.HasBlock);
        }

        public static RubyCallSignature WithSplat(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.HasSplattedArgument);
        }

        public static RubyCallSignature WithScope(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.HasScope);
        }

        public static RubyCallSignature WithScopeAndBlock(int argumentCount) {
            return new RubyCallSignature(argumentCount, RubyCallFlags.HasScope | RubyCallFlags.HasBlock);
        }

        public static RubyCallSignature IsDefined(bool hasImplicitSelf) {
            return new RubyCallSignature(RubyCallFlags.HasScope | (hasImplicitSelf ? RubyCallFlags.HasImplicitSelf : RubyCallFlags.None));
        }

        // `defined?(obj.m)' in a light frame (MethodDefinition.LightFrameRewriter.LightIsDefined)
        internal static RubyCallSignature IsDefinedWithLightScope() {
            return new RubyCallSignature(RubyCallFlags.HasScope | RubyCallFlags.HasLightScope);
        }

        internal Expression/*!*/ CreateExpression() {
            return Ast.New(Methods.RubyCallSignatureCtor, AstUtils.Constant(_countAndFlags));
        }

        public bool Equals(RubyCallSignature other) {
            return _countAndFlags == other._countAndFlags;
        }

        public override bool Equals(object obj) => obj is RubyCallSignature other && Equals(other);

        // the signature is a binder cache key: hash the packed value without boxing it
        public override int GetHashCode() => (int)_countAndFlags;

        public override string/*!*/ ToString() {
            return "(" +
                (HasImplicitSelf ? "." : "") +
                (HasImplicitArguments ? "^" : "") +
                (IsVirtualCall ? "V" : "") +
                (HasLightScope ? (HasMatchSink ? "M" : "L") : HasScope ? "S" : "C") +
                (ResolveOnly ? "?" : "," + ArgumentCount.ToString()) + 
                (HasSplattedArgument ? (HasFreshSplat ? "*+" : "*") : "") + 
                (HasBlock ? "&" : "") + 
                (HasRhsArgument ? "=" : "") +
            ")";
        }
    }
}
