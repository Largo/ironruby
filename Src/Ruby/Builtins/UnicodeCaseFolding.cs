/* ****************************************************************************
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
using System.Threading;

namespace IronRuby.Builtins {
    /// <summary>
    /// Onigmo's case folding, which is what /i matches with: the tables of CRuby's
    /// enc/unicode/casefold.h (UnicodeCaseFolding.Generated.cs, Util/gen-unicode-casefold.rb) and
    /// the two ways Onigmo reads them - per character of a literal string
    /// (onigenc_unicode_get_case_fold_codes_by_str) and over the whole table for a character
    /// class (onigenc_unicode_apply_all_case_fold). .NET's RegexOptions.IgnoreCase folds per
    /// UTF-16 unit with an equivalence table of its own: it knows no case pair outside the BMP,
    /// no folding to several characters ("\u00df" and "ss"), and differs on U+017F, the sigmas and
    /// others, so RegexpTransformer spells the folds out and leaves IgnoreCase off.
    /// </summary>
    internal static partial class UnicodeCaseFolding {
        private sealed class Tables {
            // CaseFold_11, sorted by code point: the fold of FoldKeys[i] is
            // FoldCodes[FoldStart[i] .. FoldStart[i + 1]).
            public int[] FoldKeys, FoldStart, FoldCodes;

            // CaseUnfold_11, CaseUnfold_12 and CaseUnfold_13 by their (folded) key.
            public Dictionary<int, int[]> Unfold1;
            public Dictionary<long, int[]> Unfold2, Unfold3;

            // What onigenc_unicode_apply_all_case_fold hands its callback, in its order:
            // PairFrom[i] and the code points PairCodes[PairStart[i] .. PairStart[i + 1]).
            public int[] PairFrom, PairStart, PairCodes;

            // The pairs sorted by their "from" (then by their order): SortedFrom[k] is the "from"
            // of pair SortedPair[k].
            public int[] SortedFrom, SortedPair;

            // The code points a two- or three-character fold starts with (a CaseUnfold_12 or
            // _13 key's first).
            public HashSet<int> MultiFirst;
        }

        private static Tables _tables;

        private static Tables/*!*/ Data {
            get {
                Tables tables = _tables;
                if (tables == null) {
                    // a race decodes twice, to equal tables: harmless
                    _tables = tables = Decode();
                }
                return tables;
            }
        }

        /// <summary>
        /// The full case folding of <paramref name="codepoint"/> (Onigmo's
        /// ONIGENC_MBC_CASE_FOLD): one to three code points, or null when it folds to itself.
        /// </summary>
        internal static int[] Fold(int codepoint) {
            var t = Data;
            int i = Array.BinarySearch(t.FoldKeys, codepoint);
            if (i < 0) {
                return null;
            }
            int start = t.FoldStart[i], length = t.FoldStart[i + 1] - start;
            var result = new int[length];
            Array.Copy(t.FoldCodes, start, result, 0, length);
            return result;
        }

        /// <summary>
        /// The code point <paramref name="codepoint"/> folds to when that is a single one;
        /// otherwise (no fold, or a fold to several) the code point itself.
        /// </summary>
        internal static int FoldSingle(int codepoint) {
            var t = Data;
            int i = Array.BinarySearch(t.FoldKeys, codepoint);
            if (i >= 0 && t.FoldStart[i + 1] - t.FoldStart[i] == 1) {
                return t.FoldCodes[t.FoldStart[i]];
            }
            return codepoint;
        }

        /// <summary>
        /// Appends the full folding of <paramref name="codepoint"/> to <paramref name="result"/>.
        /// </summary>
        internal static void AppendFold(List<int>/*!*/ result, int codepoint) {
            var t = Data;
            int i = Array.BinarySearch(t.FoldKeys, codepoint);
            if (i < 0) {
                result.Add(codepoint);
                return;
            }
            for (int j = t.FoldStart[i]; j < t.FoldStart[i + 1]; j++) {
                result.Add(t.FoldCodes[j]);
            }
        }

        /// <summary>The other code points that fold to the folded code point <paramref name="folded"/> (CaseUnfold_11), or null.</summary>
        internal static int[] Unfold1(int folded) {
            int[] result;
            return Data.Unfold1.TryGetValue(folded, out result) ? result : null;
        }

        /// <summary>The code points that fold to the pair (CaseUnfold_12), or null.</summary>
        internal static int[] Unfold2(int first, int second) {
            int[] result;
            return Data.Unfold2.TryGetValue(Key(first, second), out result) ? result : null;
        }

        /// <summary>The code points that fold to the triple (CaseUnfold_13), or null.</summary>
        internal static int[] Unfold3(int first, int second, int third) {
            int[] result;
            return Data.Unfold3.TryGetValue(Key(Key(first, second), third), out result) ? result : null;
        }

        private static long Key(long first, int second) {
            return (first << 21) | (uint)second;
        }

        /// <summary>
        /// One of the alternatives Onigmo's onigenc_unicode_get_case_fold_codes_by_str gives for
        /// the text at a position of a literal: Length characters of the pattern (one, or two or
        /// three for a sequence such as "ss" that one character folds to) match Codes.
        /// </summary>
        internal struct FoldItem {
            public int Length;
            public int[] Codes;

            public FoldItem(int length, int[] codes) {
                Length = length;
                Codes = codes;
            }
        }

        /// <summary>
        /// onigenc_unicode_get_case_fold_codes_by_str with ONIGENC_CASE_FOLD_DEFAULT (multi-char
        /// folding on, Turkish off): the alternatives a /i literal has at
        /// <paramref name="text"/>[<paramref name="position"/>], the literal ending at <paramref name="end"/>.
        /// </summary>
        internal static void GetCaseFoldItems(int[]/*!*/ text, int position, int end, List<FoldItem>/*!*/ items) {
            var t = Data;
            items.Clear();
            int code = text[position];
            bool multiChar = true;

            int i = Array.BinarySearch(t.FoldKeys, code);
            if (i >= 0) {
                int start = t.FoldStart[i], length = t.FoldStart[i + 1] - start;
                if (length == 1) {
                    int origCode = code;
                    code = t.FoldCodes[start];
                    items.Add(new FoldItem(1, new[] { code }));
                    int[] others;
                    if (t.Unfold1.TryGetValue(code, out others)) {
                        foreach (int other in others) {
                            if (other != origCode) {
                                items.Add(new FoldItem(1, new[] { other }));
                            }
                        }
                    }
                } else {
                    // each folded code point, or any other that folds to it
                    var choices = new int[length][];
                    for (int k = 0; k < length; k++) {
                        int folded = t.FoldCodes[start + k];
                        int[] others;
                        if (t.Unfold1.TryGetValue(folded, out others)) {
                            choices[k] = new int[others.Length + 1];
                            choices[k][0] = folded;
                            Array.Copy(others, 0, choices[k], 1, others.Length);
                        } else {
                            choices[k] = new[] { folded };
                        }
                    }

                    if (length == 2) {
                        foreach (int a in choices[0]) {
                            foreach (int b in choices[1]) {
                                items.Add(new FoldItem(1, new[] { a, b }));
                            }
                        }
                    } else {
                        foreach (int a in choices[0]) {
                            foreach (int b in choices[1]) {
                                foreach (int c in choices[2]) {
                                    items.Add(new FoldItem(1, new[] { a, b, c }));
                                }
                            }
                        }
                    }

                    int[] singles;
                    bool found = (length == 2)
                        ? t.Unfold2.TryGetValue(Key(t.FoldCodes[start], t.FoldCodes[start + 1]), out singles)
                        : t.Unfold3.TryGetValue(Key(Key(t.FoldCodes[start], t.FoldCodes[start + 1]), t.FoldCodes[start + 2]), out singles);
                    if (found) {
                        foreach (int single in singles) {
                            if (single != code) {
                                items.Add(new FoldItem(1, new[] { single }));
                            }
                        }
                    }

                    // a character folded to several is never the start of another multi-char fold
                    multiChar = false;
                }
            } else {
                int[] others;
                if (t.Unfold1.TryGetValue(code, out others)) {
                    foreach (int other in others) {
                        items.Add(new FoldItem(1, new[] { other }));
                    }
                }
            }

            if (multiChar && position + 1 < end) {
                int second = FoldSingle(text[position + 1]);
                int[] singles;
                if (t.Unfold2.TryGetValue(Key(code, second), out singles)) {
                    foreach (int single in singles) {
                        items.Add(new FoldItem(2, new[] { single }));
                    }
                }
                if (position + 2 < end) {
                    int third = FoldSingle(text[position + 2]);
                    if (t.Unfold3.TryGetValue(Key(Key(code, second), third), out singles)) {
                        foreach (int single in singles) {
                            items.Add(new FoldItem(3, new[] { single }));
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Whether the literal <paramref name="text"/>[<paramref name="position"/>] takes part in a
        /// fold to several characters - it folds to several itself, or it and what follows it are
        /// what one character folds to - so that GetCaseFoldItems gives it alternatives of other
        /// lengths. When no character of a literal does, Onigmo compares it folded as it is.
        /// </summary>
        internal static bool IsMultiCharFoldAt(int[]/*!*/ text, int position, int end) {
            var t = Data;
            int code = text[position];
            int i = Array.BinarySearch(t.FoldKeys, code);
            if (i >= 0) {
                if (t.FoldStart[i + 1] - t.FoldStart[i] > 1) {
                    return true;
                }
                code = t.FoldCodes[t.FoldStart[i]];
            }
            if (position + 1 >= end || !t.MultiFirst.Contains(code)) {
                return false;
            }
            int second = FoldSingle(text[position + 1]);
            if (t.Unfold2.ContainsKey(Key(code, second))) {
                return true;
            }
            return position + 2 < end && t.Unfold3.ContainsKey(Key(Key(code, second), FoldSingle(text[position + 2])));
        }

        /// <summary>
        /// The (from, to) pairs onigenc_unicode_apply_all_case_fold hands its callback, in its
        /// order: pair i is from[i] and the code points codes[start[i] .. start[i + 1]) - one, or
        /// the two or three that from[i] folds to.
        /// </summary>
        internal static void GetPairs(out int[] from, out int[] start, out int[] codes) {
            var t = Data;
            from = t.PairFrom;
            start = t.PairStart;
            codes = t.PairCodes;
        }

        /// <summary>
        /// The pairs by their "from": sortedFrom[k] is the "from" of pair sortedPair[k], sorted by
        /// it and then by the pair's place in Onigmo's order.
        /// </summary>
        internal static void GetPairIndex(out int[] sortedFrom, out int[] sortedPair) {
            var t = Data;
            sortedFrom = t.SortedFrom;
            sortedPair = t.SortedPair;
        }

        #region Decoding

        private static Tables/*!*/ Decode() {
            byte[] bytes = Convert.FromBase64String(_data);
            int position = 0;
            var t = new Tables();

            // CaseFold_11
            int count = ReadVarint(bytes, ref position);
            t.FoldKeys = new int[count];
            t.FoldStart = new int[count + 1];
            var codes = new List<int>(count * 2);
            int previous = -1;
            for (int i = 0; i < count; i++) {
                int from = previous + 1 + ReadVarint(bytes, ref position);
                int length = ReadVarint(bytes, ref position);
                t.FoldKeys[i] = from;
                t.FoldStart[i] = codes.Count;
                for (int j = 0; j < length; j++) {
                    codes.Add(from + Unzigzag(ReadVarint(bytes, ref position)));
                }
                previous = from;
            }
            t.FoldStart[count] = codes.Count;
            t.FoldCodes = codes.ToArray();

            var pairFrom = new List<int>();
            var pairStart = new List<int>();
            var pairCodes = new List<int>();

            // CaseUnfold_11, in table order
            count = ReadVarint(bytes, ref position);
            var unfold1 = new List<KeyValuePair<int, int[]>>(count);
            t.Unfold1 = new Dictionary<int, int[]>(count);
            previous = 0;
            for (int i = 0; i < count; i++) {
                int from = previous + Unzigzag(ReadVarint(bytes, ref position));
                var to = new int[ReadVarint(bytes, ref position)];
                for (int j = 0; j < to.Length; j++) {
                    to[j] = from + Unzigzag(ReadVarint(bytes, ref position));
                }
                t.Unfold1[from] = to;
                previous = from;

                // onigenc_unicode_apply_all_case_fold
                for (int j = 0; j < to.Length; j++) {
                    AddPair(pairFrom, pairStart, pairCodes, to[j], from);
                    AddPair(pairFrom, pairStart, pairCodes, from, to[j]);
                    for (int k = 0; k < j; k++) {
                        AddPair(pairFrom, pairStart, pairCodes, to[j], to[k]);
                        AddPair(pairFrom, pairStart, pairCodes, to[k], to[j]);
                    }
                }
            }

            // CaseUnfold_12 and CaseUnfold_13
            t.Unfold2 = ReadMultiUnfold(bytes, ref position, 2, pairFrom, pairStart, pairCodes);
            t.Unfold3 = ReadMultiUnfold(bytes, ref position, 3, pairFrom, pairStart, pairCodes);

            pairStart.Add(pairCodes.Count);
            t.PairFrom = pairFrom.ToArray();
            t.PairStart = pairStart.ToArray();
            t.PairCodes = pairCodes.ToArray();

            t.SortedPair = new int[t.PairFrom.Length];
            t.SortedFrom = new int[t.PairFrom.Length];
            for (int i = 0; i < t.SortedPair.Length; i++) {
                t.SortedPair[i] = i;
            }
            int[] froms = t.PairFrom;
            Array.Sort(t.SortedPair, (x, y) => froms[x] != froms[y] ? froms[x].CompareTo(froms[y]) : x.CompareTo(y));
            for (int i = 0; i < t.SortedPair.Length; i++) {
                t.SortedFrom[i] = froms[t.SortedPair[i]];
            }

            t.MultiFirst = new HashSet<int>();
            foreach (long key in t.Unfold2.Keys) {
                t.MultiFirst.Add((int)(key >> 21));
            }
            foreach (long key in t.Unfold3.Keys) {
                t.MultiFirst.Add((int)(key >> 42));
            }
            return t;
        }

        private static Dictionary<long, int[]>/*!*/ ReadMultiUnfold(byte[]/*!*/ bytes, ref int position, int width,
            List<int>/*!*/ pairFrom, List<int>/*!*/ pairStart, List<int>/*!*/ pairCodes) {

            int count = ReadVarint(bytes, ref position);
            var result = new Dictionary<long, int[]>(count);
            for (int i = 0; i < count; i++) {
                var from = new int[width];
                long key = 0;
                for (int j = 0; j < width; j++) {
                    from[j] = ReadVarint(bytes, ref position);
                    key = (j == 0) ? from[j] : Key(key, from[j]);
                }
                var to = new int[ReadVarint(bytes, ref position)];
                for (int j = 0; j < to.Length; j++) {
                    to[j] = ReadVarint(bytes, ref position);
                }
                result[key] = to;

                // onigenc_unicode_apply_all_case_fold
                for (int j = 0; j < to.Length; j++) {
                    pairFrom.Add(to[j]);
                    pairStart.Add(pairCodes.Count);
                    pairCodes.AddRange(from);
                    for (int k = 0; k < to.Length; k++) {
                        if (k != j) {
                            AddPair(pairFrom, pairStart, pairCodes, to[j], to[k]);
                        }
                    }
                }
            }
            return result;
        }

        private static void AddPair(List<int>/*!*/ pairFrom, List<int>/*!*/ pairStart, List<int>/*!*/ pairCodes, int from, int to) {
            pairFrom.Add(from);
            pairStart.Add(pairCodes.Count);
            pairCodes.Add(to);
        }

        private static int Unzigzag(int n) {
            return (n & 1) == 0 ? n >> 1 : -((n + 1) >> 1);
        }

        private static int ReadVarint(byte[]/*!*/ bytes, ref int position) {
            int result = 0;
            int shift = 0;
            while (true) {
                byte b = bytes[position++];
                result |= (b & 0x7f) << shift;
                if (b < 0x80) {
                    return result;
                }
                shift += 7;
            }
        }

        #endregion
    }
}
