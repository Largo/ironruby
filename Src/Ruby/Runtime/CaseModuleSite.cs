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
using System.Reflection;
using System.Runtime.CompilerServices;
using IronRuby.Builtins;
using IronRuby.Runtime.Calls;

namespace IronRuby.Runtime {
    /// <summary>
    /// One per `when CONSTANT' test of a `case' with a subject. Such a constant nearly always
    /// names a class or module, and the === it answers is then Module#===, a class-hierarchy
    /// test - unless the program has redefined it (on Module, on the module's singleton class,
    /// or by extending it). The site remembers, for the immediate class it saw last and at that
    /// class's method version, whether === resolves to the library Module#===; while that holds
    /// it tests the hierarchy itself instead of dispatching. Every other pattern, and every
    /// program with refinements, goes through the ordinary === call.
    /// </summary>
    public sealed class CaseModuleSite {
        private sealed class Verified {
            internal readonly RubyClass/*!*/ Class;
            internal readonly int Version;
            internal readonly bool IsLibraryMethod;

            internal Verified(RubyClass/*!*/ cls, int version, bool isLibraryMethod) {
                Class = cls;
                Version = version;
                IsLibraryMethod = isLibraryMethod;
            }
        }

        private volatile Verified _verified;
        private readonly CallSite<Func<CallSite, RubyScope, object, object, object>>/*!*/ _site;

        public CaseModuleSite(RubyContext/*!*/ context) {
            // the call `when' makes otherwise: CaseExpression's `pattern === value'
            _site = CallSite<Func<CallSite, RubyScope, object, object, object>>.Create(
                RubyCallAction.Make(context, "===", new RubyCallSignature(1, RubyCallFlags.HasScope | RubyCallFlags.HasImplicitSelf))
            );
        }

        internal bool Test(RubyScope/*!*/ scope, object pattern, object value) {
            RubyModule module = pattern as RubyModule;
            if (module != null && AnswersLibraryCaseEquals(module)) {
                return module.Context.IsKindOf(value, module);
            }
            return RubyOps.IsTrue(_site.Target(_site, scope, pattern, value));
        }

        private bool AnswersLibraryCaseEquals(RubyModule/*!*/ module) {
            if (module.Context.HasRefinements) {
                return false;
            }

            RubyClass cls = module.ImmediateClass;
            Verified verified = _verified;
            if (verified != null && ReferenceEquals(verified.Class, cls) && verified.Version == cls.Version.Method) {
                return verified.IsLibraryMethod;
            }

            // the version first: a redefinition racing the lookup leaves a stale stamp, not a stale answer
            int version = cls.Version.Method;
            bool isLibraryMethod = IsModuleCaseEquals(cls.ResolveMethodForSite("===", VisibilityContext.AllVisible).Info);
            _verified = new Verified(cls, version, isLibraryMethod);
            return isLibraryMethod;
        }

        private static bool IsModuleCaseEquals(RubyMemberInfo method) {
            if (!(method is RubyLibraryMethodInfo)) {
                return false;
            }
            foreach (MemberInfo member in method.GetMembers()) {
                if (member.Name != "CaseEquals" || member.DeclaringType == null || member.DeclaringType.FullName != "IronRuby.Builtins.ModuleOps") {
                    return false;
                }
            }
            return true;
        }
    }
}
