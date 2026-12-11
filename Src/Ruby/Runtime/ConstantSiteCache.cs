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
using IronRuby.Compiler.Generation;
using IronRuby.Builtins;

namespace IronRuby.Runtime {
    [ReflectionCached, CLSCompliant(false)]
    public sealed class ConstantSiteCache {
        [Emitted]
        public static readonly WeakReference WeakNull = new WeakReference(null);

        [Emitted]
        public static readonly WeakReference WeakMissingConstant = new WeakReference(StrongMissingConstant);
        private static readonly object StrongMissingConstant = new object();

        //
        // Thread safety:
        // We need these fields to be volatile to ensure the right order of writes in RubyOps.GetUnqualifiedConstant.
        //

        [Emitted]
        public volatile int Version;

        [Emitted]
        public volatile object Value; // not null after initialized for the first time

        // in the core library written in Ruby, which Ractor isolation does not apply to (RactorIsolation)
        internal readonly bool IsCoreLibrary;

        public ConstantSiteCache() {
        }

        public ConstantSiteCache(bool isCoreLibrary) {
            IsCoreLibrary = isCoreLibrary;
        }

        internal void Update(object newValue, int newVersion) {
            // Thread safety:
            // We need to write the version after we write the value. Otherwise the first time we initialize the cache with a value
            // another thread could read the value right after the version was set but before the Value field was initialized.
            Value = newValue;
            Version = newVersion;
        }
    }

    [ReflectionCached, CLSCompliant(false)]
    public sealed class IsDefinedConstantSiteCache {
        [Emitted]
        public volatile int Version;

        [Emitted]
        public volatile bool Value;

        internal void Update(bool newValue, int newVersion) {
            // Thread safety:
            // We need to write the version after we write the value. Otherwise the first time we initialize the cache with a value
            // another thread could read the value right after the version was set but before the Value field was initialized.
            Value = newValue;
            Version = newVersion;
        }
    }

    internal sealed class VersionAndModule {
        internal static readonly VersionAndModule Default = new VersionAndModule(0, 0);

        internal readonly int Version;
        internal readonly int ModuleId;

        internal VersionAndModule(int version, int moduleId) {
            Version = version;
            ModuleId = moduleId;
        }
    }

    public sealed class ExpressionQualifiedConstantSiteCache {
        internal volatile VersionAndModule/*!*/ Condition = VersionAndModule.Default;
        internal volatile object/*!*/ Value;

        // in the core library written in Ruby, which Ractor isolation does not apply to (RactorIsolation)
        internal readonly bool IsCoreLibrary;

        public ExpressionQualifiedConstantSiteCache() {
        }

        public ExpressionQualifiedConstantSiteCache(bool isCoreLibrary) {
            IsCoreLibrary = isCoreLibrary;
        }

        internal void Update(object newValue, int newVersion, RubyModule newModule) {
            // Thread safety:
            // We need to write the version after we write the value. Otherwise the first time we initialize the cache with a value
            // another thread could read the value right after the version was set but before the Value field was initialized.
            Value = newValue;
            Condition = new VersionAndModule(newVersion, newModule.Id);

            // the modules read before at this version, for a site that sees a few modules in turn (`self::DEFAULT_PORT' of
            // URI::HTTP and URI::HTTPS), where Condition holds the last one only: the method JIT's typed body finds each here
            // (JitRuntime.ExpressionQualifiedConstant), and the generic read too (RubyOps.GetExpressionQualifiedConstant)
            var recent = Recent;
            var kept = new RecentRead[Math.Min(recent.Length + 1, RecentCount)];
            kept[0] = new RecentRead(newModule.Context, newModule.Id, newVersion, newValue);
            int k = 1;
            foreach (var read in recent) {
                if (k < kept.Length && read.Version == newVersion && !(read.ModuleId == newModule.Id && read.Context == newModule.Context)) {
                    kept[k++] = read;
                }
            }
            if (k < kept.Length) {
                Array.Resize(ref kept, k);
            }
            Recent = kept;
        }

        internal const int RecentCount = 4;

        /// <summary>
        /// IR_QUALIFIED_CONSTANT_RECENT=0: the generic read of `expr::C' takes the last module's value only (Condition), and
        /// looks any other module's up again under the class hierarchy lock, as before.
        /// </summary>
        internal static readonly bool RecentReadsEnabled = Environment.GetEnvironmentVariable("IR_QUALIFIED_CONSTANT_RECENT") != "0";

        /// <summary>
        /// The value the site read for <paramref name="module"/> at the runtime's current constant version - the last read's or
        /// one of the few before it (Recent) - as Update stored it, or null. Without the lock: an entry is never changed, and
        /// carries the version it was read at, which any change to any constant moves on (RubyContext.ConstantAccessVersion),
        /// so a read that finds an entry of the current version finds what a lookup under the lock would find now, as
        /// Condition's test does.
        /// </summary>
        internal object TryGetRecent(RubyModule/*!*/ module) {
            int version = module.Context.ConstantAccessVersion;
            foreach (var read in Recent) {
                if (read.ModuleId == module.Id && read.Version == version && read.Context == module.Context) {
                    return read.Value;
                }
            }
            return null;
        }

        internal sealed class RecentRead {
            // the runtime the module is of: module ids and constant versions are each runtime's own, and the module a site reads
            // the constant of may be another runtime's
            internal readonly RubyContext/*!*/ Context;
            internal readonly int ModuleId, Version;
            internal readonly object/*!*/ Value;

            internal RecentRead(RubyContext/*!*/ context, int moduleId, int version, object/*!*/ value) {
                Context = context;
                ModuleId = moduleId;
                Version = version;
                Value = value;
            }
        }

        // replaced whole, never changed in place
        internal volatile RecentRead[]/*!*/ Recent = new RecentRead[0];
    }

    public sealed class ExpressionQualifiedIsDefinedConstantSiteCache {
        internal volatile VersionAndModule/*!*/ Condition = VersionAndModule.Default;
        internal volatile bool Value;

        internal void Update(bool newValue, int newVersion, RubyModule newModule) {
            // Thread safety:
            // We need to write the version after we write the value. Otherwise the first time we initialize the cache with a value
            // another thread could read the value right after the version was set but before the Value field was initialized.
            Value = newValue;
            Condition = new VersionAndModule(newVersion, newModule.Id);
        }
    }

    /// <summary>
    /// A constant Module#const_get found from a module (RubyModule.ConstGetCache, RubyUtils.GetConstant): immutable.
    /// </summary>
    internal sealed class ConstantReadCache {
        public readonly int Version;
        public readonly string/*!*/ Name;
        public readonly bool LookupObject;
        public readonly object Value;

        public ConstantReadCache(int version, string/*!*/ name, bool lookupObject, object value) {
            Version = version;
            Name = name;
            LookupObject = lookupObject;
            Value = value;
        }
    }
}
