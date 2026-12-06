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
using System.Collections.Generic;

namespace IronRuby.Builtins {
    /// <summary>
    /// The characters of each code page that CRuby's converter to UTF-8 leaves undefined
    /// (UndefinedConversions.Generated.cs, written by Util/gen-undefined-conversions.rb with CRuby): .NET's tables
    /// give many of them a character of their own, a C1 control or one of the private use area. Encoding::Converter
    /// and String#encode refuse them, read or written, as CRuby does.
    /// </summary>
    public static partial class UndefinedConversions {
        private static readonly int[] _none = new int[0];

        internal static int[]/*!*/ GetRanges(string/*!*/ encodingName) {
            int[] ranges;
            return _ranges.TryGetValue(encodingName, out ranges) ? ranges : _none;
        }

        /// <summary>Whether the encoding has characters CRuby leaves undefined.</summary>
        public static bool HasAny(RubyEncoding/*!*/ encoding) {
            return encoding.UndefinedConversionRanges.Length != 0;
        }

        /// <summary>
        /// Whether the character <paramref name="count"/> bytes of <paramref name="bytes"/> from <paramref name="index"/> make
        /// is one CRuby's converter between <paramref name="encoding"/> and UTF-8 leaves undefined.
        /// </summary>
        public static bool IsUndefined(RubyEncoding/*!*/ encoding, IList<byte>/*!*/ bytes, int index, int count) {
            int[] ranges = encoding.UndefinedConversionRanges;
            if (ranges.Length == 0 || count < 1 || count > 3 || bytes[index] < 0x80) {
                return false;
            }
            int code = 0;
            for (int i = 0; i < count; i++) {
                code = (code << 8) | bytes[index + i];
            }
            // the ranges are sorted and do not overlap: the last one that starts at or before the code
            int lo = 0, hi = ranges.Length / 2 - 1;
            while (lo <= hi) {
                int mid = (lo + hi) >> 1;
                if (ranges[2 * mid] <= code) {
                    lo = mid + 1;
                } else {
                    hi = mid - 1;
                }
            }
            return hi >= 0 && code <= ranges[2 * hi + 1];
        }
    }
}
