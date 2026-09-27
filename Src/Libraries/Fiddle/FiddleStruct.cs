/* ****************************************************************************
 *
 * C structs passed and returned by value.
 *
 * CRuby's fiddle has no such thing; the ffi gem does (FFI::Struct.by_value), and
 * IronRuby's ffi sits on this Fiddle, so it is here as an IronRuby addition that
 * nothing in the fiddle gem's own Ruby sees.
 *
 * A calli's signature is made of CLR types, and whether a struct travels in
 * registers, on the stack or behind a hidden pointer is decided by the platform
 * ABI from the struct's *fields* - SysV x86-64 classifies each eightbyte as
 * INTEGER or SSE, Win64 looks only at the size, AAPCS64 looks for homogeneous
 * floating-point aggregates.  So a struct cannot cross a calli as a blob of
 * bytes.  What does work is to hand the CLR a value type with the struct's own
 * fields: the JIT then applies the platform ABI to it exactly as a C compiler
 * would, for the call and for the reverse-P/Invoke stub behind a Closure.
 *
 * Fiddle.__struct_type__(size, [[offset, type], ...]) builds that value type
 * with a TypeBuilder in the collectible assembly the closure delegates already
 * live in, and answers a type code - an Integer above every TYPE_* - that
 * Function.new and Closure.new accept wherever they accept a TYPE_*.  Nested
 * structs and arrays are flattened into their scalar leaves by the caller (or
 * given as nested struct codes, which are flattened here), so the value type
 * has one field per scalar, at the scalar's offset:
 *
 *   - [StructLayout(Sequential)] when the leaves are exactly where natural
 *     alignment would put them, which is every ordinary struct.  AAPCS64 only
 *     recognises a homogeneous float aggregate in a sequential type (the CLR
 *     never treats an explicit layout as an HFA);
 *   - [StructLayout(Explicit, Size = size)] otherwise - unions, whose members
 *     overlap, and packed structs.  On SysV x86-64 the CLR classifies explicit
 *     layouts field by field, overlapping fields included.
 *
 * Across the boundary a struct value is its bytes: Function#call takes a
 * String (or anything with an address) for a struct parameter and answers a
 * String for a struct result, and a Closure gets and gives Strings the same
 * way.  Inside the thunk those bytes live in a byte[] that is at least as long
 * as the CLR's size of the value type, read and written with ldobj/stobj.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;

namespace IronRuby.StandardLibrary.Fiddle {

    public static partial class FiddleOps {

        /// <summary>
        /// Fiddle.__struct_type__(size, fields): the type code standing for a C struct
        /// of +size+ bytes whose scalar members are +fields+, each an [offset, type]
        /// pair (a type may itself be a struct code).  Equal layouts answer equal codes.
        /// </summary>
        [RubyMethod("__struct_type__", RubyMethodAttributes.PublicSingleton)]
        public static int DefineStructType(ConversionStorage<int>/*!*/ fixnumCast, object self,
            [DefaultProtocol]int size, [NotNull]IList/*!*/ fields) {

            var offsets = new List<int>();
            var types = new List<int>();
            foreach (object field in fields) {
                var pair = field as IList;
                if (pair == null || pair.Count != 2) {
                    throw RubyExceptions.CreateTypeError("a struct field must be an [offset, type] pair");
                }
                offsets.Add(Protocols.CastToFixnum(fixnumCast, pair[0]));
                types.Add(Function.ToTypeCode(fixnumCast, pair[1]));
            }
            return NativeStructs.Define(size, offsets, types).Code;
        }

        /// <summary>One registered struct layout and the value type standing for it.</summary>
        internal sealed class NativeStruct {
            internal int Code;
            /// <summary>sizeof the C struct.</summary>
            internal int Size;
            /// <summary>
            /// The CLR's size of <see cref="ClrType"/>, which a sequential type may round
            /// up; the byte[] a value travels in is at least this long.
            /// </summary>
            internal int ClrSize;
            internal Type/*!*/ ClrType;
            /// <summary>The flattened scalar members, sorted by offset.</summary>
            internal int[]/*!*/ Offsets;
            internal int[]/*!*/ Types;
        }

        internal static class NativeStructs {
            /// <summary>Struct codes start above every fiddle type code, signed or not.</summary>
            private const int FirstCode = 0x100000;

            private static readonly List<NativeStruct>/*!*/ _structs = new List<NativeStruct>();
            private static readonly Dictionary<string, NativeStruct>/*!*/ _byLayout = new Dictionary<string, NativeStruct>();

            internal static bool IsStruct(int type) {
                return type >= FirstCode;
            }

            internal static NativeStruct/*!*/ Get(int type) {
                lock (_structs) {
                    int index = type - FirstCode;
                    if (index < 0 || index >= _structs.Count) {
                        throw RubyExceptions.CreateTypeError(
                            "unknown fiddle type " + type.ToString(CultureInfo.InvariantCulture));
                    }
                    return _structs[index];
                }
            }

            /// <summary>
            /// The size of a scalar fiddle type in a struct - what the C compiler lays out,
            /// which for TYPE_LONG is 4 on Windows and the pointer size elsewhere.
            /// </summary>
            private static int ScalarSize(int type) {
                Type clr = NativeCall.ClrType(type);
                if (clr == typeof(IntPtr)) {
                    return IntPtr.Size;
                }
                return Marshal.SizeOf(clr);
            }

            internal static NativeStruct/*!*/ Define(int size, List<int>/*!*/ offsets, List<int>/*!*/ types) {
                if (size <= 0) {
                    throw RubyExceptions.CreateArgumentError("a struct passed by value must have a positive size");
                }

                // flatten nested structs into their leaves
                var leaves = new List<KeyValuePair<int, int>>();
                for (int i = 0; i < types.Count; i++) {
                    int type = types[i];
                    if (IsStruct(type)) {
                        NativeStruct inner = Get(type);
                        for (int j = 0; j < inner.Types.Length; j++) {
                            leaves.Add(new KeyValuePair<int, int>(offsets[i] + inner.Offsets[j], inner.Types[j]));
                        }
                        continue;
                    }
                    if (type == FiddleType.Void || type == FiddleType.Variadic) {
                        throw RubyExceptions.CreateArgumentError("a struct member cannot be void or variadic");
                    }
                    leaves.Add(new KeyValuePair<int, int>(offsets[i], type));
                }
                if (leaves.Count == 0) {
                    throw RubyExceptions.CreateArgumentError("a struct passed by value must have at least one member");
                }
                // a stable sort: members at the same offset keep the order they were given in
                var ordered = new List<KeyValuePair<int, int>>(leaves.Count);
                for (int i = 0; i < leaves.Count; i++) {
                    int at = ordered.Count;
                    while (at > 0 && ordered[at - 1].Key > leaves[i].Key) {
                        at--;
                    }
                    ordered.Insert(at, leaves[i]);
                }

                var key = new StringBuilder();
                key.Append(size).Append(':');
                foreach (var leaf in ordered) {
                    int leafSize = ScalarSize(leaf.Value);
                    if (leaf.Key < 0 || leaf.Key + leafSize > size) {
                        throw RubyExceptions.CreateArgumentError(String.Format(CultureInfo.InvariantCulture,
                            "struct member at offset {0} does not fit in {1} bytes", leaf.Key, size));
                    }
                    key.Append(leaf.Key).Append('/').Append(leaf.Value).Append(',');
                }

                lock (_structs) {
                    NativeStruct existing;
                    if (_byLayout.TryGetValue(key.ToString(), out existing)) {
                        return existing;
                    }

                    var result = new NativeStruct {
                        Code = FirstCode + _structs.Count,
                        Size = size,
                        Offsets = new int[ordered.Count],
                        Types = new int[ordered.Count],
                    };
                    for (int i = 0; i < ordered.Count; i++) {
                        result.Offsets[i] = ordered[i].Key;
                        result.Types[i] = ordered[i].Value;
                    }

                    Type clrType = null;
                    if (IsNaturallyLaidOut(result)) {
                        clrType = Build(result, false);
                        if (SizeOf(clrType) != size) {
                            clrType = null;
                        }
                    }
                    if (clrType == null) {
                        clrType = Build(result, true);
                    }
                    result.ClrType = clrType;
                    result.ClrSize = Math.Max(size, SizeOf(clrType));

                    _structs.Add(result);
                    _byLayout[key.ToString()] = result;
                    return result;
                }
            }

            /// <summary>
            /// True when every leaf sits where a C compiler would put it with no packing and
            /// no overlap - that is, where a sequential CLR layout of the same fields puts it.
            /// </summary>
            private static bool IsNaturallyLaidOut(NativeStruct/*!*/ s) {
                int end = 0, alignment = 1;
                for (int i = 0; i < s.Types.Length; i++) {
                    int leafSize = ScalarSize(s.Types[i]);
                    int expected = (end + leafSize - 1) / leafSize * leafSize;
                    if (s.Offsets[i] != expected) {
                        return false;
                    }
                    end = expected + leafSize;
                    alignment = Math.Max(alignment, leafSize);
                }
                return (end + alignment - 1) / alignment * alignment == s.Size;
            }

            private static int _counter;

            private static Type/*!*/ Build(NativeStruct/*!*/ s, bool explicitLayout) {
                string name = "FiddleStruct" + (++_counter).ToString(CultureInfo.InvariantCulture);
                TypeAttributes attributes = TypeAttributes.Public | TypeAttributes.Sealed |
                    (explicitLayout ? TypeAttributes.ExplicitLayout : TypeAttributes.SequentialLayout);

                lock (Trampolines.ModuleLock) {
                    TypeBuilder type = explicitLayout
                        ? Trampolines.DynamicModule.DefineType(name, attributes, typeof(ValueType), s.Size)
                        : Trampolines.DynamicModule.DefineType(name, attributes, typeof(ValueType));

                    for (int i = 0; i < s.Types.Length; i++) {
                        FieldBuilder field = type.DefineField("f" + i.ToString(CultureInfo.InvariantCulture),
                            NativeCall.ClrType(s.Types[i]), FieldAttributes.Public);
                        if (explicitLayout) {
                            field.SetOffset(s.Offsets[i]);
                        }
                    }
                    return type.CreateTypeInfo();
                }
            }

            private static readonly MethodInfo/*!*/ _sizeOf =
                typeof(System.Runtime.CompilerServices.Unsafe).GetMethod("SizeOf");

            private static int SizeOf(Type/*!*/ type) {
                return (int)_sizeOf.MakeGenericMethod(type).Invoke(null, null);
            }

            #region Values

            /// <summary>
            /// A struct argument's bytes, in a byte[] the thunk can ldobj the value type out
            /// of: a String holding the struct, or anything with an address.
            /// </summary>
            internal static byte[]/*!*/ ToBytes(NativeStruct/*!*/ s, object value) {
                var result = new byte[s.ClrSize];

                var str = value as MutableString;
                if (str != null) {
                    byte[] bytes = str.ToByteArray();
                    if (bytes.Length < s.Size) {
                        throw RubyExceptions.CreateArgumentError(String.Format(CultureInfo.InvariantCulture,
                            "a struct passed by value needs {0} bytes, the String has {1}", s.Size, bytes.Length));
                    }
                    Array.Copy(bytes, result, s.Size);
                    return result;
                }

                if (value == null) {
                    throw RubyExceptions.CreateArgumentError("nil cannot be passed as a struct by value");
                }

                IntPtr address;
                try {
                    address = ToAddress(value);
                } catch (Exception) {
                    throw RubyExceptions.CreateTypeError("a struct passed by value must be a String or an address");
                }
                if (address == IntPtr.Zero) {
                    throw RubyExceptions.CreateArgumentError("NULL cannot be passed as a struct by value");
                }
                Marshal.Copy(address, result, 0, s.Size);
                return result;
            }

            /// <summary>A struct result, as the binary String of its bytes.</summary>
            internal static MutableString/*!*/ ToRuby(NativeStruct/*!*/ s, byte[]/*!*/ bytes) {
                var result = new byte[s.Size];
                Array.Copy(bytes, result, s.Size);
                return MutableString.CreateBinary(result);
            }

            #endregion
        }
    }
}
