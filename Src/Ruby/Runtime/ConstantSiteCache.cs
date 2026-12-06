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

            // the modules read before at this version, for the method JIT's typed body (JitRuntime.ExpressionQualifiedConstant):
            // a site that sees a few modules in turn (`self::DEFAULT_PORT' of URI::HTTP and URI::HTTPS) finds each here, where
            // Condition holds the last one only and a typed body would deopt on every change of module
            var recent = Recent;
            var kept = new RecentRead[Math.Min(recent.Length + 1, RecentCount)];
            kept[0] = new RecentRead(newModule.Id, newVersion, newValue);
            int k = 1;
            foreach (var read in recent) {
                if (k < kept.Length && read.Version == newVersion && read.ModuleId != newModule.Id) {
                    kept[k++] = read;
                }
            }
            if (k < kept.Length) {
                Array.Resize(ref kept, k);
            }
            Recent = kept;
        }

        internal const int RecentCount = 4;

        internal sealed class RecentRead {
            internal readonly int ModuleId, Version;
            internal readonly object/*!*/ Value;

            internal RecentRead(int moduleId, int version, object/*!*/ value) {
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
