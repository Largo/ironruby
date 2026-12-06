/* ****************************************************************************
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Threading;

namespace IronRuby.Builtins {
    /// <summary>
    /// The characters Onigmo's /i takes for one another (CaseFoldGroups.Generated.cs, from CRuby), for the ones .NET's
    /// IgnoreCase does not: RegexpTransformer adds a group's other members to a character or a class under /i.
    /// </summary>
    internal static partial class CaseFoldGroups {
        // The members of the groups .NET does not fold by itself, sorted, and each one's group. Built at the first use.
        private sealed class Index {
            internal readonly int[] Members;
            internal readonly int[][] GroupOf;

            internal Index(int[] members, int[][] groupOf) {
                Members = members;
                GroupOf = groupOf;
            }
        }

        private static Index _index, _fullIndex;

        // full: every group, for a class emitted case-sensitively; else only those .NET's IgnoreCase does not fold by itself
        private static Index/*!*/ GetIndex(bool full) {
            var index = Volatile.Read(ref full ? ref _fullIndex : ref _index);
            if (index != null) {
                return index;
            }
            var members = new List<KeyValuePair<int, int[]>>();
            foreach (int[] group in _groups) {
                if (full || !IsFoldedByClr(group)) {
                    foreach (int cp in group) {
                        members.Add(new KeyValuePair<int, int[]>(cp, group));
                    }
                }
            }
            members.Sort((a, b) => a.Key.CompareTo(b.Key));
            var keys = new int[members.Count];
            var groups = new int[members.Count][];
            for (int i = 0; i < keys.Length; i++) {
                keys[i] = members[i].Key;
                groups[i] = members[i].Value;
            }
            index = new Index(keys, groups);
            if (full) {
                Interlocked.CompareExchange(ref _fullIndex, index, null);
                return Volatile.Read(ref _fullIndex);
            }
            Interlocked.CompareExchange(ref _index, index, null);
            return Volatile.Read(ref _index);
        }

        // A pair of BMP characters that are each other's upper and lower case, which .NET's IgnoreCase takes for one another
        // (A and a). Anything else - a third member (s, S and U+017F LONG S), a character above U+FFFF - is left to the table.
        private static bool IsFoldedByClr(int[]/*!*/ group) {
            if (group.Length != 2 || group[0] > 0xffff || group[1] > 0xffff) {
                return false;
            }
            char a = (char)group[0], b = (char)group[1];
            return Char.ToLowerInvariant(a) == Char.ToLowerInvariant(b) && Char.ToUpperInvariant(a) == Char.ToUpperInvariant(b);
        }

        /// <summary>Whether <paramref name="codepoint"/> is in a group .NET does not fold by itself.</summary>
        internal static bool IsSpecial(int codepoint) {
            return Array.BinarySearch(GetIndex(false).Members, codepoint) >= 0;
        }

        /// <summary>
        /// <paramref name="ranges"/> (see CodePointRanges) with the other members of each group one of its code points is in -
        /// of every group if <paramref name="full"/>, else of those .NET does not fold by itself; the array itself if that adds
        /// nothing.
        /// </summary>
        internal static int[]/*!*/ Close(int[]/*!*/ ranges, bool full) {
            var index = GetIndex(full);
            int[] members = index.Members;
            List<int> added = null;
            for (int r = 0; r < ranges.Length; r += 2) {
                int i = Array.BinarySearch(members, ranges[r]);
                if (i < 0) {
                    i = ~i;
                }
                for (; i < members.Length && members[i] <= ranges[r + 1]; i++) {
                    foreach (int cp in index.GroupOf[i]) {
                        if (!CodePointRanges.Contains(ranges, cp, cp)) {
                            (added ??= new List<int>()).Add(cp);
                        }
                    }
                }
            }
            if (added == null) {
                return ranges;
            }
            // the added code points as one range list, and one union: a union each was quadratic for a property (\p{L})
            added.Sort();
            var list = new List<int>(added.Count * 2);
            foreach (int cp in added) {
                int n = list.Count;
                if (n > 0 && list[n - 1] >= cp - 1) {
                    if (list[n - 1] < cp) {
                        list[n - 1] = cp;
                    }
                } else {
                    list.Add(cp);
                    list.Add(cp);
                }
            }
            return CodePointRanges.Union(ranges, list.ToArray());
        }
    }
}
