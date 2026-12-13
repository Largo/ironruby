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
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;
using System.Diagnostics;
using IronRuby.Runtime.Conversions;
using IronRuby.Runtime.Calls;

namespace IronRuby.Builtins {

    /// <summary>
    /// Dictionary inherits from Object, mixes in Enumerable.
    /// Ruby hash is a Dictionary{object, object}, but it adds default value/proc
    /// 
    /// TODO: Not all .NET types implement the right Equals, GetHashCode semantics (e.g. List{object})
    /// </summary>
    [RubyClass("Hash", Extends = typeof(Hash), Inherits = typeof(object)), Includes(typeof(IDictionary<object, object>), Copy = true)]
    public static class HashOps {

        // MRI defines #freeze on Hash itself (#owner, instance_methods(false), super), with Kernel's behaviour; a C#
        // method rather than a copy of Kernel's, which a call cannot bind as quickly.
        [RubyMethod("freeze")]
        public static Hash/*!*/ Freeze(RubyContext/*!*/ context, Hash/*!*/ self) {
            KernelOps.Freeze(context, self);
            return self;
        }

        #region Construction

        [RubyConstructor]
        public static Hash/*!*/ CreateHash(RubyClass/*!*/ self) {
            return new Hash(self.Context.EqualityComparer);
        }

        [RubyConstructor]
        [ReceivesKeywords]
        public static Hash/*!*/ CreateHash(BlockParam block, RubyClass/*!*/ self, object defaultValue) {
            var result = new Hash(self.Context.EqualityComparer);
            return Initialize(self.Context, block, result, defaultValue);
        }

        [RubyConstructor]
        public static Hash/*!*/ CreateHash(BlockParam block, RubyClass/*!*/ self, object defaultValue, [Keywords]object options) {
            var result = new Hash(self.Context.EqualityComparer);
            return Initialize(self.Context, block, result, defaultValue, options);
        }

        // Hash.new's one keyword is capacity: (3.4), a size hint that has no use here. A Hash passed
        // as keywords is options; one passed as a plain argument is the default value.
        private static bool IsOptions(object arg) {
            var hash = arg as Hash;
            return hash != null && hash.IsKeywordArguments;
        }

        private static void CheckOptions(RubyContext/*!*/ context, Hash/*!*/ options) {
            var unknown = new List<string>();
            foreach (var entry in options) {
                var symbol = entry.Key as RubySymbol;
                if (symbol == null || symbol.ToString() != "capacity") {
                    unknown.Add(context.Inspect(entry.Key).ToString());
                } else if (!(entry.Value is int || entry.Value is System.Numerics.BigInteger || entry.Value is double)) {
                    // MRI converts the hint with to_int; the hint itself is not used here.
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateImplicitConversionError(context.GetClassDisplayName(entry.Value), "Integer"));
                }
            }
            if (unknown.Count > 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError(
                    (unknown.Count == 1 ? "unknown keyword: " : "unknown keywords: ") + String.Join(", ", unknown)
                ));
            }
        }

        /// <summary>
        /// A lambda default proc has to be callable with (hash, key): MRI accepts arity 2 and any
        /// negative arity down to -3, and refuses the rest up front.
        /// </summary>
        private static Proc CheckDefaultProc(Proc proc) {
            if (proc != null && proc.Kind == ProcKind.Lambda) {
                int arity = proc.Dispatcher.Arity;
                if (arity != 2 && (arity >= 0 || arity < -3)) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("default_proc takes two arguments (2 for {0})", arity));
                }
            }
            return proc;
        }

        [RubyConstructor]
        public static Hash/*!*/ CreateHash([NotNull]BlockParam/*!*/ defaultProc, RubyClass/*!*/ self) {
            return new Hash(self.Context.EqualityComparer, CheckDefaultProc(defaultProc.Proc), null);
        }

        [RubyMethod("[]", RubyMethodAttributes.PublicSingleton)]
        public static Hash/*!*/ CreateSubclass(RubyClass/*!*/ self) {
            return Hash.CreateInstance(self);
        }

        [RubyMethod("[]", RubyMethodAttributes.PublicSingleton)]
        public static Hash/*!*/ CreateSubclass(ConversionStorage<IDictionary<object, object>>/*!*/ toHash, ConversionStorage<IList>/*!*/ toAry,
            RubyClass/*!*/ self, object listOrHash) {

            var toHashSite = toHash.GetSite(TryConvertToHashAction.Make(toHash.Context));
            var hash = toHashSite.Target(toHashSite, listOrHash);
            if (hash != null) {
                return CreateSubclass(self, hash);
            }

            var toArySite = toAry.GetSite(TryConvertToArrayAction.Make(toAry.Context));
            var array = toArySite.Target(toArySite, listOrHash);
            if (array != null) {
                return CreateSubclass(toAry, self, array);
            }

            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("odd number of arguments for Hash"));
        }

        [RubyMethod("[]", RubyMethodAttributes.PublicSingleton)]
        public static Hash/*!*/ CreateSubclass(ConversionStorage<IList>/*!*/ toAry, RubyClass/*!*/ self, [NotNull]IList/*!*/ list) {
            Hash result = Hash.CreateInstance(self);
            var toArySite = toAry.GetSite(TryConvertToArrayAction.Make(toAry.Context));
            for (int i = 0; i < list.Count; i++) {
                object item = list[i];
                IList pair = toArySite.Target(toArySite, item);
                if (pair == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("wrong element type {0} at {1} (expected array)",
                        item == null ? "nil" : self.Context.GetClassDisplayName(item), i));
                }
                if (pair.Count < 1 || pair.Count > 2) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("invalid number of elements ({0} for 1..2)", pair.Count));
                }
                RubyUtils.SetHashElement(self.Context, result, pair[0], (pair.Count == 2) ? pair[1] : null);
            }
            return result;
        }

        [RubyMethod("[]", RubyMethodAttributes.PublicSingleton)]
        public static Hash/*!*/ CreateSubclass(RubyClass/*!*/ self, [NotNull]IDictionary<object, object>/*!*/ hash) {
            // creates a new hash and copies entries of the given hash into it (no other objects associated with the has are copied):
            return IDictionaryOps.ReplaceData(Hash.CreateInstance(self), hash);
        }

        [RubyMethod("[]", RubyMethodAttributes.PublicSingleton)]
        public static Hash/*!*/ CreateSubclass(RubyClass/*!*/ self, params object[]/*!*/ items) {
            Debug.Assert(items.Length > 0);
            if (items.Length % 2 != 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("odd number of arguments for Hash"));
            }

            return RubyUtils.SetHashElements(self.Context, Hash.CreateInstance(self), items);
        }

        // Reinitialization. Not called when a factory/non-default ctor is called.
        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static Hash/*!*/ Initialize(Hash/*!*/ self) {
            Assert.NotNull(self);
            self.RequireNotFrozen();
            // re-initializing resets the default value and the default proc
            self.DefaultProc = null;
            self.DefaultValue = null;
            return self;
        }

        // Reinitialization. Not called when a factory/non-default ctor is called.
        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        [ReceivesKeywords]
        public static Hash/*!*/ Initialize(RubyContext/*!*/ context, BlockParam block, Hash/*!*/ self, object defaultValue) {
            Assert.NotNull(self);
            if (IsOptions(defaultValue)) {
                CheckOptions(context, (Hash)defaultValue);
                self.DefaultProc = (block != null) ? CheckDefaultProc(block.Proc) : null;
                self.DefaultValue = null;
                return self;
            }
            if (block != null) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("wrong number of arguments (given 1, expected 0)"));
            }
            self.DefaultProc = null;
            self.DefaultValue = defaultValue;
            return self;
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static Hash/*!*/ Initialize(RubyContext/*!*/ context, BlockParam block, Hash/*!*/ self, object defaultValue, [Keywords]object options) {
            // a second argument is only allowed as keywords
            if (!IsOptions(options)) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("wrong number of arguments (given 2, expected 0..1)"));
            }
            CheckOptions(context, (Hash)options);
            return Initialize(context, block, self, defaultValue);
        }

        // Reinitialization. Not called when a factory/non-default ctor is called.
        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static Hash/*!*/ Initialize([NotNull]BlockParam/*!*/ defaultProc, Hash/*!*/ self) {
            Assert.NotNull(self, defaultProc);

            self.DefaultProc = CheckDefaultProc(defaultProc.Proc);
            self.DefaultValue = null;
            return self;
        }

        [RubyMethod("initialize_copy", RubyMethodAttributes.PrivateInstance)]
        public static Hash/*!*/ InitializeCopy(RubyContext/*!*/ context, Hash/*!*/ self, [NotNull]Hash/*!*/ source) {
            // MRI's initialize_copy is #replace (rb_hash_replace): copying a hash onto itself leaves it as it
            // is rather than emptying it first, and the copy takes the compare_by_identity flag, so the #dup
            // of a subclass's identity hash compares by identity too.
            return Replace(context, self, source);
        }

        #endregion

        [RubyMethod("try_convert", RubyMethodAttributes.PublicSingleton)]
        public static IDictionary<object, object> TryConvert(ConversionStorage<IDictionary<object, object>>/*!*/ toHash, RubyClass/*!*/ self, object obj) {
            var site = toHash.GetSite(TryConvertToHashAction.Make(toHash.Context));
            return site.Target(site, obj);
        }

        /// <summary>
        /// Whether the hash is one a ruby2_keywords method is carrying: it arrived as keyword
        /// arguments and splatting it will make it keyword arguments again.
        /// </summary>
        [RubyMethod("ruby2_keywords_hash?", RubyMethodAttributes.PublicSingleton)]
        public static bool IsRuby2KeywordsHash(RubyClass/*!*/ self, [NotNull]Hash/*!*/ hash) {
            return hash.IsRuby2KeywordsHash;
        }

        [RubyMethod("ruby2_keywords_hash?", RubyMethodAttributes.PublicSingleton)]
        public static bool IsRuby2KeywordsHash(RubyContext/*!*/ context, RubyClass/*!*/ self, object hash) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("wrong argument type {0} (expected Hash)", context.GetClassDisplayName(hash)));
        }

        /// <summary>
        /// Marks the hash the way a ruby2_keywords method's rest parameter would. The copying is
        /// left to Hash#dup in the prelude, which knows about subclasses and instance variables.
        /// </summary>
        [RubyMethod("__ir_mark_ruby2_keywords_hash__", RubyMethodAttributes.PrivateSingleton)]
        public static Hash/*!*/ MarkRuby2KeywordsHash(RubyClass/*!*/ self, [NotNull]Hash/*!*/ hash) {
            hash.IsRuby2KeywordsHash = true;
            return hash;
        }
        
        #region Instance Methods

        // Order-independent; see StructuralHash, which also covers hashes that contain themselves.
        [RubyMethod("hash")]
        public static int GetHashCode(UnaryOpStorage/*!*/ hashStorage, ConversionStorage<IntegerValue>/*!*/ toInt, Hash/*!*/ self) {
            return StructuralHash.GetHashHash(hashStorage, toInt, self);
        }

        [RubyMethod("[]")]
        [RubyStackTraceOperator]
        public static object GetElement(BinaryOpStorage/*!*/ storage, IDictionary<object, object>/*!*/ self, object key) {
            object result;
            if (!self.TryGetValue(CustomStringDictionary.NullToObj(key), out result)) {
                var site = storage.GetCallSite("default", 1);
                return site.Target(site, self, key);
            }
            return result;
        }

        // Hash#transform_values: a new hash of the same keys, in the same order, with the block's values;
        // compare_by_identity carries over, the default does not. MRI copies the hash first and then
        // replaces the copy's values (rb_hash_transform_values), so the block may add keys to the
        // receiver or delete them, and the result still has the keys that were there when it started.
        [RubyMethod("transform_values")]
        public static Enumerator/*!*/ TransformValues(RubyContext/*!*/ context, Hash/*!*/ self) {
            return new Enumerator(self, "transform_values") { SizeSource = self, SizeOp = "same" };
        }

        [RubyMethod("transform_values")]
        public static object TransformValues(RubyContext/*!*/ context, [NotNull]BlockParam/*!*/ block, Hash/*!*/ self) {
            // The copy: the entries as they are stored, so no key is hashed or compared again.
            var result = CreateResultHash(self, 0);
            if (!result.TryCopyEntriesFrom(self)) {
                foreach (var entry in self) {
                    result[entry.Key] = entry.Value;
                }
            }
            // Each value is replaced where its entry is, not through its key: a block that changes a key
            // so that it equals another one (`b.replace(a)' for the keys a and b) still leaves two entries,
            // as MRI's rb_hash_stlike_foreach_with_replace does. Nothing else can reach the copy meanwhile.
            int index = 0;
            object key, value;
            while (result.TryGetNextEntry(ref index, out key, out value)) {
                object blockResult;
                if (block.Yield(value, out blockResult)) {
                    return blockResult;
                }
                result.SetEntryValue(index, blockResult);
            }
            return result;
        }

        // Hash#dig (rb_hash_dig): self[key] - the default included, a redefined #[] not - and then #dig on
        // what that found for the remaining keys (rb_obj_dig). Overloads of one, two and three keys pass
        // the rest on through sites of a fixed arity, so `h.dig(:a, :b, :c)` builds no argument array.
        [RubyMethod("dig")]
        public static object Dig(BinaryOpStorage/*!*/ defaultStorage, Hash/*!*/ self, object key) {
            return GetElement(defaultStorage, self, key);
        }

        [RubyMethod("dig")]
        public static object Dig(BinaryOpStorage/*!*/ defaultStorage,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondTo,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondToMissingStorage,
            CallSiteStorage<Func<CallSite, object, object, object>>/*!*/ digStorage,
            Hash/*!*/ self, object key, object key2) {
            object value = GetElement(defaultStorage, self, key);
            if (value == null) {
                return null;
            }
            int missing = RequireDig(respondTo, respondToMissingStorage, value);
            var site = digStorage.GetCallSite("dig", 1);
            try {
                return site.Target(site, value, key2);
            } catch (MissingMethodException) when (missing == 1) {
                throw NoDigMethod(respondTo.Context, value);
            }
        }

        [RubyMethod("dig")]
        public static object Dig(BinaryOpStorage/*!*/ defaultStorage,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondTo,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondToMissingStorage,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ digStorage,
            Hash/*!*/ self, object key, object key2, object key3) {
            object value = GetElement(defaultStorage, self, key);
            if (value == null) {
                return null;
            }
            int missing = RequireDig(respondTo, respondToMissingStorage, value);
            var site = digStorage.GetCallSite("dig", 2);
            try {
                return site.Target(site, value, key2, key3);
            } catch (MissingMethodException) when (missing == 1) {
                throw NoDigMethod(respondTo.Context, value);
            }
        }

        [RubyMethod("dig")]
        public static object Dig(BinaryOpStorage/*!*/ defaultStorage,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondTo,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondToMissingStorage,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ digStorage,
            Hash/*!*/ self, object key, params object[]/*!*/ rest) {
            object value = GetElement(defaultStorage, self, key);
            if (rest.Length == 0 || value == null) {
                return value;
            }
            int missing = RequireDig(respondTo, respondToMissingStorage, value);
            var list = new RubyArray(rest.Length - 1);
            for (int i = 1; i < rest.Length; i++) {
                list.Add(rest[i]);
            }
            var site = digStorage.GetCallSite("dig", RubyCallSignature.WithSplat(1));
            try {
                return site.Target(site, value, rest[0], list);
            } catch (MissingMethodException) when (missing == 1) {
                throw NoDigMethod(respondTo.Context, value);
            }
        }

        // 0 when the value has #dig. An element without one still goes to a method_missing of its own (rb_obj_dig calls
        // it with rb_check_funcall): 1 when it does, and a NoMethodError from it then means "no #dig" after all; 2 when a
        // respond_to_missing? of its own said it has one, and a NoMethodError is raised as it is (check_funcall_failed).
        private static int RequireDig(CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondTo,
            CallSiteStorage<Func<CallSite, object, object, object, object>>/*!*/ respondToMissingStorage, object value) {
            // A Hash or an Array whose #dig is the built-in one is known to have it. Anything else is asked as rb_obj_dig
            // asks it (rb_check_funcall), as respond_to? may be overridden - a Hash or an Array included, when its class, a
            // module in it or the object itself redefines #dig: rb_obj_dig takes its short cut only while
            // rb_method_basic_definition_p.
            if (HasBuiltinDig(respondTo.Context, value)) {
                return 0;
            }
            int missing = KernelOps.CheckFuncall(respondTo, respondToMissingStorage, value, "dig");
            if (missing < 0) {
                return 0;
            }
            if (missing == 0) {
                throw NoDigMethod(respondTo.Context, value);
            }
            return missing;
        }

        private static Exception/*!*/ NoDigMethod(RubyContext/*!*/ context, object value) {
            return IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("{0} does not have #dig method", context.GetClassName(value)));
        }

        // Whether #dig of a Hash or an Array resolves to the built-in definition (the lookup is the class's cached
        // one): the one Hash or Array declares, and still the original - Hash#dig is this library's, Array#dig the
        // core prelude's - not a `def dig' the program wrote into Hash or Array since.
        private static bool HasBuiltinDig(RubyContext/*!*/ context, object value) {
            Type owner;
            if (value is Hash) {
                owner = typeof(Hash);
            } else if (value is RubyArray) {
                owner = typeof(RubyArray);
            } else {
                return false;
            }
            var method = context.GetImmediateClassOf(value).ResolveMethod("dig", VisibilityContext.AllVisible).Info;
            if (method == null || method.DeclaringModule != context.GetClass(owner)) {
                return false;
            }
            if (method is RubyLibraryMethodInfo) {
                return true;
            }
            var rubyMethod = method as RubyMethodInfo;
            return rubyMethod != null && rubyMethod.Document != null && TracePoint.IsCoreLibraryPath(rubyMethod.Document.FileName);
        }

        [RubyMethod("default")]
        public static object GetDefaultValue(RubyContext/*!*/ context, Hash/*!*/ self) {
            return self.DefaultValue;
        }

        [RubyMethod("default")]
        public static object GetDefaultValue(CallSiteStorage<Func<CallSite, Proc, Hash, object, object>>/*!*/ storage, Hash/*!*/ self, object key) {
            if (self.DefaultProc != null) {
                var site = storage.GetCallSite("call", 2);
                return site.Target(site, self.DefaultProc, self, key);
            }
            return self.DefaultValue;
        }

        [RubyMethod("default=")]
        public static object SetDefaultValue(RubyContext/*!*/ context, Hash/*!*/ self, object value) {
            self.DefaultProc = null;
            return self.DefaultValue = value;
        }

        [RubyMethod("default_proc")]
        public static Proc GetDefaultProc(Hash/*!*/ self) {
            return self.DefaultProc;
        }

        [RubyMethod("compare_by_identity")]
        public static Hash/*!*/ CompareByIdentity(Hash/*!*/ self) {
            return self.CompareByIdentity();
        }

        [RubyMethod("compare_by_identity?")]
        public static bool ComparesByIdentity(Hash/*!*/ self) {
            return self.ComparesByIdentity;
        }
        
        // MRI's rb_hash_replace checks the receiver is not frozen before it converts the argument,
        // so a frozen hash raises FrozenError even for an argument that is not a hash.
        [RubyMethod("replace")]
        public static Hash/*!*/ Replace(ConversionStorage<IDictionary<object, object>>/*!*/ toHash, Hash/*!*/ self, object other) {
            self.RequireNotFrozen();
            var site = toHash.GetSite(ConvertToHashAction.Make(toHash.Context));
            var hash = site.Target(site, other);
            if (hash == null) {
                // nil is the one argument the conversion site lets through; it would empty the
                // hash before failing
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateImplicitConversionError("nil", "Hash"));
            }
            return Replace(toHash.Context, self, hash);
        }

        public static Hash/*!*/ Replace(RubyContext/*!*/ context, Hash/*!*/ self, [NotNull]IDictionary<object,object>/*!*/ other) {
            if (Object.ReferenceEquals(self, other)) {
                self.RequireNotFrozen();
                return self;
            }
            self.RequireNotFrozen();
            if (self.IsIterating) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateRuntimeError("can't replace hash during iteration"));
            }

            Hash otherHash = other as Hash;
            if (otherHash != null) {
                self.DefaultValue = otherHash.DefaultValue;
                self.DefaultProc = otherHash.DefaultProc;
                // #replace takes over the argument's compare_by_identity flag, in both directions
                self.SetComparesByIdentity(otherHash.ComparesByIdentity, context.EqualityComparer);
            }
            return IDictionaryOps.ReplaceData(self, other);
        }

        #endregion

        #region key, slice, except

        // The first key whose value is == to the argument (the value is the receiver of ==, as in
        // CRuby's rb_hash_key), walked in place: the prelude's #each with a block per entry cost
        // ten times as much.
        [RubyMethod("key")]
        public static object GetKey(BinaryOpStorage/*!*/ equals, Hash/*!*/ self, object value) {
            var site = equals.GetCallSite("==");
            self.BeginIteration();
            try {
                int index = 0;
                object key, entryValue;
                while (self.TryGetNextEntry(ref index, out key, out entryValue)) {
                    if (Protocols.IsEqual(site, entryValue, value)) {
                        return CustomStringDictionary.ObjToNull(key);
                    }
                }
            } finally {
                self.EndIteration();
            }
            return null;
        }


        // A fresh result for the non-mutating combinators: a plain Hash, with neither the default
        // value nor the default proc, but with the compare_by_identity flag, as in CRuby.
        private static Hash/*!*/ CreateResultHash(Hash/*!*/ self, int capacity) {
            var result = new Hash(self.Comparer, capacity);
            if (self.ComparesByIdentity) {
                result.SetComparesByIdentity(true, null);
            }
            return result;
        }

        // Looks each key up in the table itself, as CRuby does: an overridden #[] or #key?, and the
        // default value or proc, take no part. The keys of the result are the arguments.
        [RubyMethod("slice")]
        public static Hash/*!*/ Slice(RubyContext/*!*/ context, Hash/*!*/ self, params object[]/*!*/ keys) {
            var result = CreateResultHash(self, Math.Min(keys.Length, self.Count));
            for (int i = 0; i < keys.Length; i++) {
                object value;
                if (self.TryGetValue(CustomStringDictionary.NullToObj(keys[i]), out value)) {
                    RubyUtils.SetHashElement(context, result, keys[i], value);
                }
            }
            return result;
        }

        // A copy of the entries as they are stored (no key is hashed again), less the given keys.
        [RubyMethod("except")]
        public static Hash/*!*/ Except(Hash/*!*/ self, params object[]/*!*/ keys) {
            var result = CreateResultHash(self, 0);
            if (!result.TryCopyEntriesFrom(self)) {
                foreach (var entry in self) {
                    result[entry.Key] = entry.Value;
                }
            }
            for (int i = 0; i < keys.Length; i++) {
                result.Remove(CustomStringDictionary.NullToObj(keys[i]));
            }
            return result;
        }

        #endregion
    }

}
