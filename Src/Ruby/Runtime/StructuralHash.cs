/* ****************************************************************************
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution.
 * By using this source code in any fashion, you are agreeing to be bound by the terms of the
 * Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 * ***************************************************************************/

using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using IronRuby.Builtins;
using IronRuby.Runtime.Conversions;
using Microsoft.Scripting.Runtime;

namespace IronRuby.Runtime {

    /// <summary>
    /// Array#hash and Hash#hash.
    ///
    /// An Array folds the hashes of its elements in order; a Hash XORs the hashes of its [key, value]
    /// pairs, so that the order of insertion does not matter. Each element's own #hash is asked for,
    /// and what it answers is brought into 32 bits through a 32-bit avalanche, so that combining them
    /// cannot cancel equal values out and the result stays a Fixnum.
    ///
    /// A structure that contains itself - directly, or through the other kind: the two nest in each
    /// other - hashes to one fixed value. Meeting an object that is already being hashed abandons the
    /// whole computation, back to the outermost Array#hash or Hash#hash, which then answers that
    /// value; so an array that contains itself and an array that merely contains that one, which are
    /// #eql?, hash alike (MRI unwinds the same way).
    /// </summary>
    public static class StructuralHash {
        /// <summary>What any structure answers that is found to contain itself.</summary>
        public const int RecursiveValue = 0x48415348;

        // Not rescuable by Ruby code: the element #hash methods it unwinds through are user code.
        private sealed class RecursionUnwinder : StackUnwinder {
            internal RecursionUnwinder()
                : base(null) {
            }
        }

        // The structures being hashed on this thread, outermost first; null when none is.
        [ThreadStatic]
        private static List<object> _stack;

        /// <summary>32-bit avalanche, answered as a signed Fixnum.</summary>
        public static int Mix32(uint value) {
            unchecked {
                value = (value ^ (value >> 16)) * 0x45D9F3B;
                value = (value ^ (value >> 16)) * 0x45D9F3B;
                value ^= value >> 16;
                return (int)value;
            }
        }

        /// <summary>
        /// The low 32 bits of what an element's #hash answered. Ruby only promises an Integer there - a
        /// Bignum is legal - and an object answering something else is asked for #to_int.
        /// </summary>
        private static uint Low32(ConversionStorage<IntegerValue>/*!*/ toInt, object hashValue) {
            if (hashValue is int) {
                return unchecked((uint)(int)hashValue);
            }
            if (hashValue is BigInteger) {
                return Low32((BigInteger)hashValue);
            }
            IntegerValue value = Protocols.CastToInteger(toInt, hashValue);
            return value.IsFixnum ? unchecked((uint)value.Fixnum) : Low32(value.Bignum);
        }

        private static uint Low32(BigInteger value) {
            // two's complement, as Ruby's Integer#& sees a negative Bignum
            return (uint)(value & uint.MaxValue);
        }

        public static int GetArrayHash(UnaryOpStorage/*!*/ hashStorage, ConversionStorage<IntegerValue>/*!*/ toInt, IList/*!*/ self) {
            var stack = Enter(self);
            if (stack != null) {
                try {
                    return ArrayDigest(hashStorage, toInt, self);
                } catch (RecursionUnwinder) {
                    return RecursiveValue;
                } finally {
                    _stack = null;
                }
            }
            try {
                return ArrayDigest(hashStorage, toInt, self);
            } finally {
                Leave();
            }
        }

        public static int GetHashHash(UnaryOpStorage/*!*/ hashStorage, ConversionStorage<IntegerValue>/*!*/ toInt, IDictionary<object, object>/*!*/ self) {
            var stack = Enter(self);
            if (stack != null) {
                try {
                    return HashDigest(hashStorage, toInt, self);
                } catch (RecursionUnwinder) {
                    return RecursiveValue;
                } finally {
                    _stack = null;
                }
            }
            try {
                return HashDigest(hashStorage, toInt, self);
            } finally {
                Leave();
            }
        }

        // Returns the new stack when self is the outermost structure being hashed, null when it is
        // nested in another; throws when self is already being hashed.
        private static List<object> Enter(object/*!*/ self) {
            var stack = _stack;
            if (stack == null) {
                _stack = stack = new List<object>();
                stack.Add(self);
                return stack;
            }
            for (int i = 0; i < stack.Count; i++) {
                if (ReferenceEquals(stack[i], self)) {
                    throw new RecursionUnwinder();
                }
            }
            stack.Add(self);
            return null;
        }

        private static void Leave() {
            var stack = _stack;
            if (stack != null && stack.Count > 0) {
                stack.RemoveAt(stack.Count - 1);
            }
        }

        private const uint ArraySeed = 0x41525259;

        private static int ArrayDigest(UnaryOpStorage/*!*/ hashStorage, ConversionStorage<IntegerValue>/*!*/ toInt, IList/*!*/ self) {
            var hashSite = hashStorage.GetCallSite("hash");
            int result = Mix32(unchecked((uint)self.Count + ArraySeed));
            // by index: an element's #hash may change the array under us, and MRI reads it that way too
            for (int i = 0; i < self.Count; i++) {
                uint value = Low32(toInt, hashSite.Target(hashSite, self[i]));
                result = Mix32(unchecked((uint)result ^ (uint)Mix32(value)));
            }
            return result;
        }

        private static int HashDigest(UnaryOpStorage/*!*/ hashStorage, ConversionStorage<IntegerValue>/*!*/ toInt, IDictionary<object, object>/*!*/ self) {
            var hashSite = hashStorage.GetCallSite("hash");
            int result = Mix32(unchecked((uint)self.Count));
            // Each pair counts as the Array [key, value] would: that array is new, so it can be on no
            // stack, and folding its two hashes here gives exactly its #hash without building it.
            int pairSeed = Mix32(2 + ArraySeed);
            foreach (var entry in CopyPairs(self)) {
                uint key = Low32(toInt, hashSite.Target(hashSite, CustomStringDictionary.ObjToNull(entry.Key)));
                int pair = Mix32(unchecked((uint)pairSeed ^ (uint)Mix32(key)));
                uint value = Low32(toInt, hashSite.Target(hashSite, entry.Value));
                pair = Mix32(unchecked((uint)pair ^ (uint)Mix32(value)));
                result ^= pair;
            }
            return result;
        }

        // An element's #hash may add to or delete from the hash; MRI iterates a snapshot-safe way,
        // and enumerating a Hash that changes under the enumerator would throw here.
        private static KeyValuePair<object, object>[]/*!*/ CopyPairs(IDictionary<object, object>/*!*/ self) {
            var pairs = new KeyValuePair<object, object>[self.Count];
            self.CopyTo(pairs, 0);
            return pairs;
        }
    }
}
