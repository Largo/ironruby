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
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;

namespace IronRuby.Builtins {
    public partial class MutableString {

        // The characters of a character representation (a binary one has none to offer).
        private bool TryGetCharacters(out ReadOnlySpan<char> chars) {
            var content = _content;
            if (content is StringContent str) {
                chars = str.Data.AsSpan();
                return true;
            }
            if (content is CharArrayContent array) {
                chars = array.GetDataSpan();
                return true;
            }
            chars = default(ReadOnlySpan<char>);
            return false;
        }

        /// <summary>
        /// Compares the contents of two strings in the same encoding. Two character representations -
        /// the usual case - compare their characters directly rather than through a double dispatch
        /// on the kinds of content.
        /// </summary>
        private int CompareContent(MutableString/*!*/ other) {
            ReadOnlySpan<char> x, y;
            if (TryGetCharacters(out x) && other.TryGetCharacters(out y)) {
                return x.SequenceCompareTo(y);
            }
            return _content.OrdinalCompareTo(other._content);
        }

        /// <summary>
        /// String#&lt;=&gt; on two Strings, as a CLR comparison: the ordering Array#sort uses when
        /// <see cref="HasBuiltinComparison"/> says it may skip the dynamic call.
        /// </summary>
        public static readonly Comparison<object>/*!*/ BuiltinComparison = CompareBuiltin;

        private static int CompareBuiltin(object x, object y) {
            return ((MutableString)x).CompareTo((MutableString)y);
        }

        /// <summary>
        /// True if every item is a plain String (no subclass) and comparing two of them calls the
        /// built-in String#&lt;=&gt; - it is not redefined, prepended over, or given to any String's
        /// singleton class. Comparing such strings runs no Ruby code, so a sort can compare them
        /// directly, as MRI's OPTIMIZED_CMP does, instead of dispatching &lt;=&gt; for every pair.
        /// </summary>
        public static bool HasBuiltinComparison(RubyContext/*!*/ context, IList/*!*/ items) {
            for (int i = 0; i < items.Count; i++) {
                object item = items[i];
                if (item == null || item.GetType() != typeof(MutableString)) {
                    return false;
                }
            }

            RubyClass stringClass = context.GetClass(typeof(MutableString));
            RubyMemberInfo method = stringClass.ResolveMethod("<=>", VisibilityContext.AllVisible).Info;
            if (!(method is RubyLibraryMethodInfo) || method.DeclaringModule != stringClass) {
                return false;
            }

            // the test a call site makes before it trusts the class's method table for an instance:
            using (context.ClassHierarchyLocker()) {
                var singletonMethods = stringClass.ClrSingletonMethods;
                return !stringClass.HasAdoptedInstances && (singletonMethods == null || !singletonMethods.ContainsKey("<=>"));
            }
        }
    }
}
