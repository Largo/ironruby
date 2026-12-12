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
using System.Collections;
using System.Runtime.CompilerServices;
using System.Threading;
using IronRuby.Compiler.Generation;
using IronRuby.Runtime.Calls;
using IronRuby.Runtime.Conversions;
using Microsoft.Scripting.Utils;
using IronRuby.Builtins;

namespace IronRuby.Runtime {
    using UnaryOp = Func<CallSite, object, object>;
    using BinaryOp = Func<CallSite, object, object, object>;

    public abstract class RubyCallSiteStorage {
        private readonly RubyContext/*!*/ _context;

        public RubyContext/*!*/ Context {
            get { return _context; } 
        }

        protected RubyCallSiteStorage(RubyContext/*!*/ context) {
            Assert.NotNull(context);
            _context = context;
        }

        /// <summary>
        /// A new storage of the given type, which a library method's parameter asks for: the commonest types directly, any other
        /// through its constructor taking the context. Activator.CreateInstance looks that constructor up by its arguments each
        /// time (about 30 us at startup, a hundred storages made by the first calls of library methods).
        /// </summary>
        internal static RubyCallSiteStorage/*!*/ Create(Type/*!*/ type, RubyContext/*!*/ context) {
            if (type == typeof(ConversionStorage<MutableString>)) {
                return new ConversionStorage<MutableString>(context);
            }
            if (type == typeof(BinaryOpStorage)) {
                return new BinaryOpStorage(context);
            }
            if (type == typeof(ConversionStorage<string>)) {
                return new ConversionStorage<string>(context);
            }
            if (type == typeof(UnaryOpStorage)) {
                return new UnaryOpStorage(context);
            }
            if (type == typeof(ConversionStorage<int>)) {
                return new ConversionStorage<int>(context);
            }
            if (type == typeof(ConversionStorage<IList>)) {
                return new ConversionStorage<IList>(context);
            }
            if (type == typeof(RespondToStorage)) {
                return new RespondToStorage(context);
            }
            if (type == typeof(ComparisonStorage)) {
                return new ComparisonStorage(context);
            }
            return (RubyCallSiteStorage)Activator.CreateInstance(type, context);
        }
    }

    public class CallSiteStorage<TCallSiteFunc> : RubyCallSiteStorage where TCallSiteFunc : class {
        public CallSite<TCallSiteFunc> Site;

        [Emitted]
        public CallSiteStorage(RubyContext/*!*/ context) : base(context) { }

        public CallSite<TCallSiteFunc>/*!*/ GetCallSite(string/*!*/ methodName, int argumentCount) {
            return RubyUtils.GetCallSite(ref Site, Context, methodName, argumentCount);
        }

        public CallSite<TCallSiteFunc>/*!*/ GetCallSite(string/*!*/ methodName, RubyCallSignature signature) {
            return RubyUtils.GetCallSite(ref Site, Context, methodName, signature);
        }
    }

    public sealed class BinaryOpStorage : CallSiteStorage<BinaryOp> {
        [Emitted]
        public BinaryOpStorage(RubyContext/*!*/ context) : base(context) { }

        public CallSite<BinaryOp>/*!*/ GetCallSite(string/*!*/ methodName) {
            return GetCallSite(methodName, 1);
        }
    }

    public sealed class UnaryOpStorage : CallSiteStorage<UnaryOp> {
        [Emitted]
        public UnaryOpStorage(RubyContext/*!*/ context) : base(context) { }

        public CallSite<UnaryOp>/*!*/ GetCallSite(string/*!*/ methodName) {
            return GetCallSite(methodName, 0);
        }
    }

    public sealed class RespondToStorage : CallSiteStorage<BinaryOp> {
        [Emitted]
        public RespondToStorage(RubyContext/*!*/ context) : base(context) { }

        public CallSite<BinaryOp>/*!*/ GetCallSite() {
            return GetCallSite("respond_to?", 1);
        }

        // The symbol of the name asked last: a storage belongs to one library method, which asks one
        // name (Array#== asks "to_ary" of every non-array operand), and interning it each time showed
        // as 1% of DeltaBlue. One field holding both, so that racing threads see a matching pair.
        private Tuple<string, RubySymbol> _lastName;

        internal RubySymbol/*!*/ GetSymbol(string/*!*/ methodName) {
            var last = _lastName;
            if (last == null || !ReferenceEquals(last.Item1, methodName) && last.Item1 != methodName) {
                _lastName = last = Tuple.Create(methodName, Context.EncodeIdentifier(methodName));
            }
            return last.Item2;
        }
    }

    public sealed class ConversionStorage<TResult> : CallSiteStorage<Func<CallSite, object, TResult>> {
        [Emitted]
        public ConversionStorage(RubyContext/*!*/ context) : base(context) { }

        // The sites of the other conversions asked of this storage (see GetSite), copied on write.
        private CallSite<Func<CallSite, object, TResult>>[] _otherSites;

        /// <summary>
        /// The site of the conversion: the storage's Site for the first one asked of it, and a site of its own for any other.
        /// A library method may ask one storage for two conversions - IO#gets and #readline the lenient to_str of a lone
        /// argument (TryConvertToStr) and the strict one of a separator before a limit (ConvertToStr) - and the site made for
        /// the first answered the second too, for the rest of the process: `f.readline(10)` after a `f.readline("x", 3)`
        /// through the same storage was "no implicit conversion of Integer into String". A runtime's conversion actions are
        /// one per kind (RubyMetaBinderFactory), so the kind is told by the action's type.
        /// </summary>
        public CallSite<Func<CallSite, object, TResult>>/*!*/ GetSite(RubyConversionAction/*!*/ conversion) {
            var site = RubyUtils.GetCallSite(ref Site, conversion);
            if (ReferenceEquals(site.Binder, conversion) || site.Binder.GetType() == conversion.GetType()) {
                return site;
            }
            return GetOtherSite(conversion);
        }

        private CallSite<Func<CallSite, object, TResult>>/*!*/ GetOtherSite(RubyConversionAction/*!*/ conversion) {
            while (true) {
                var sites = Volatile.Read(ref _otherSites);
                if (sites != null) {
                    foreach (var other in sites) {
                        if (other.Binder.GetType() == conversion.GetType()) {
                            return other;
                        }
                    }
                }
                var site = CallSite<Func<CallSite, object, TResult>>.Create(conversion);
                int count = (sites != null) ? sites.Length : 0;
                var grown = new CallSite<Func<CallSite, object, TResult>>[count + 1];
                if (sites != null) {
                    Array.Copy(sites, grown, count);
                }
                grown[count] = site;
                if (ReferenceEquals(Interlocked.CompareExchange(ref _otherSites, grown, sites), sites)) {
                    return site;
                }
            }
        }

        internal CallSite<Func<CallSite, object, TResult>>/*!*/ GetDefaultConversionSite() {
            return GetSite(ProtocolConversionAction.GetConversionAction(Context, typeof(TResult), true));
        }
    }

    public class ComparisonStorage : RubyCallSiteStorage {
        private CallSite<BinaryOp> _compareSite;     // <=>
        private CallSite<BinaryOp> _lessThanSite;    // <
        private CallSite<BinaryOp> _greaterThanSite; // >

        [Emitted]
        public ComparisonStorage(RubyContext/*!*/ context) : base(context) { }

        public CallSite<BinaryOp>/*!*/ CompareSite {
            get { return RubyUtils.GetCallSite(ref _compareSite, Context, "<=>", 1); }
        }

        public CallSite<BinaryOp>/*!*/ LessThanSite {
            get { return RubyUtils.GetCallSite(ref _lessThanSite, Context, "<", 1); }
        }

        public CallSite<BinaryOp>/*!*/ GreaterThanSite {
            get { return RubyUtils.GetCallSite(ref _greaterThanSite, Context, ">", 1); }
        }
    }



    public class JoinConversionStorage : RubyCallSiteStorage {
        private CallSite<Func<CallSite, object, MutableString>> _tosSite;   // to_s
        private CallSite<Func<CallSite, object, MutableString>> _toStrSite; // try to_str
        private CallSite<Func<CallSite, object, IList>> _toArySite;         // try to_ary

        [Emitted]
        public JoinConversionStorage(RubyContext/*!*/ context) : base(context) { }

        public CallSite<Func<CallSite, object, MutableString>>/*!*/ ToStr {
            get {
                return _toStrSite ?? (_toStrSite = RubyUtils.GetCallSite(ref _toStrSite, TryConvertToStrAction.Make(Context)));
            }
        }

        public CallSite<Func<CallSite, object, MutableString>>/*!*/ ToS {
            get {
                return _tosSite ?? (_tosSite = RubyUtils.GetCallSite(ref _tosSite, ConvertToSAction.Make(Context)));
            }
        }

        public CallSite<Func<CallSite, object, IList>>/*!*/ ToAry {
            get {
                return _toArySite ?? (_toArySite = RubyUtils.GetCallSite(ref _toArySite, TryConvertToArrayAction.Make(Context)));
            }
        }
    }
}
