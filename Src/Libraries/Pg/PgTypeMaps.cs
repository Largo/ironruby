/* ****************************************************************************
 *
 * IronRuby's pg gem: PG::TypeMap and its subclasses (pg_type_map.c,
 * pg_type_map_all_strings.c, pg_type_map_by_column.c, pg_type_map_by_oid.c,
 * pg_type_map_by_class.c, pg_type_map_by_mri_type.c, pg_type_map_in_ruby.c).
 *
 * The C struct's function table (fit_to_result, fit_to_query, fit_to_copy_get,
 * typecast_result_value, typecast_query_param, typecast_copy_get) is a set of
 * virtual methods here; the base class raises NotImplementedError as the C
 * defaults do.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Numerics;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;
using static IronRuby.StandardLibrary.Pg.PgModule;

namespace IronRuby.StandardLibrary.Pg {

    public static partial class PgModule {

        [RubyClass("TypeMap")]
        public class PgTypeMap : RubyObject, IMemorySized {
            internal PgTypeMap DefaultTypeMap;

            long IMemorySized.ExtraMemorySize {
                get { return MemorySize; }
            }

            /// <summary>The size of the C extension's struct for this type map (its dsize).</summary>
            internal virtual long MemorySize {
                get { return 32; }
            }

            public PgTypeMap(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
            }

            protected override RubyObject/*!*/ CreateInstance() {
                return (RubyObject)Activator.CreateInstance(GetType(), ImmediateClass.NominalClass);
            }

            internal RubyContext/*!*/ Context {
                get { return ImmediateClass.Context; }
            }

            internal virtual PgTypeMap/*!*/ FitToResult(RubyContext/*!*/ context, PgResult/*!*/ result) {
                throw RubyExceptions.CreateNotImplementedError(String.Format("type map {0} is not suitable to map result values", context.GetClassName(this)));
            }

            internal virtual PgTypeMap/*!*/ FitToQuery(RubyContext/*!*/ context, object parameters) {
                throw RubyExceptions.CreateNotImplementedError(String.Format("type map {0} is not suitable to map query params", context.GetClassName(this)));
            }

            internal virtual int FitToCopyGet(RubyContext/*!*/ context) {
                throw RubyExceptions.CreateNotImplementedError(String.Format("type map {0} is not suitable to map get_copy_data results", context.GetClassName(this)));
            }

            internal virtual object TypecastResultValue(RubyContext/*!*/ context, PgResult/*!*/ result, int tuple, int field) {
                throw RubyExceptions.CreateNotImplementedError("type map is not suitable to map result values");
            }

            internal virtual PgCoder TypecastQueryParam(RubyContext/*!*/ context, object value, int field) {
                throw RubyExceptions.CreateNotImplementedError("type map is not suitable to map query params");
            }

            internal virtual object TypecastCopyGet(RubyContext/*!*/ context, MutableString/*!*/ fieldStr, int fieldno, int format, RubyEncoding/*!*/ enc) {
                throw RubyExceptions.CreateNotImplementedError("type map is not suitable to map get_copy_data results");
            }

            internal PgTypeMap/*!*/ Default {
                get { return DefaultTypeMap ?? PgTypeMapAllStrings.Instance(Context); }
            }

            internal static PgTypeMap/*!*/ Check(RubyContext/*!*/ context, object typeMap) {
                var tm = typeMap as PgTypeMap;
                if (tm == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::TypeMap)", PgRuby.TypeName(context, typeMap)));
                }
                return tm;
            }

            /// <summary>The value of one field decoded with coder, as the result-mapping type maps do it.</summary>
            internal static object DecodeResultValue(RubyContext/*!*/ context, PgCoder/*!*/ coder, PgResult/*!*/ result, int tuple, int field) {
                var data = result.Data;
                byte[] value = data.Rows[tuple][field];
                var decode = coder.DecFunc ?? PgCodecs.DecFuncOf(coder, data.Fields[field].Format);
                return decode(context, coder, value, 0, value.Length, tuple, field, result.Encoding);
            }

            [RubyModule("DefaultTypeMappable")]
            public static class DefaultTypeMappable {
                [RubyMethod("default_type_map=")]
                public static object SetDefaultTypeMap(RubyContext/*!*/ context, PgTypeMap/*!*/ self, object typeMap) {
                    PgCoder.CheckFrozen(self);
                    self.DefaultTypeMap = Check(context, typeMap);
                    return typeMap;
                }

                [RubyMethod("default_type_map")]
                public static object GetDefaultTypeMap(PgTypeMap/*!*/ self) {
                    return self.Default;
                }

                [RubyMethod("with_default_type_map")]
                public static object WithDefaultTypeMap(RubyContext/*!*/ context, PgTypeMap/*!*/ self, object typeMap) {
                    SetDefaultTypeMap(context, self, typeMap);
                    return self;
                }
            }
        }

        [RubyClass("TypeMapAllStrings")]
        public class PgTypeMapAllStrings : PgTypeMap {
            public PgTypeMapAllStrings(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
            }

            private static readonly object _key = new object();

            /// <summary>pg_typemap_all_strings: the frozen instance every connection starts with.</summary>
            internal static PgTypeMapAllStrings/*!*/ Instance(RubyContext/*!*/ context) {
                return (PgTypeMapAllStrings)context.GetOrCreateLibraryData(_key, () => {
                    var instance = new PgTypeMapAllStrings(context.GetClass(typeof(PgTypeMapAllStrings)));
                    instance.Freeze();
                    return instance;
                });
            }

            internal override PgTypeMap FitToResult(RubyContext context, PgResult result) {
                return this;
            }

            internal override PgTypeMap FitToQuery(RubyContext context, object parameters) {
                return this;
            }

            internal override int FitToCopyGet(RubyContext context) {
                return 0;
            }

            internal override object TypecastResultValue(RubyContext context, PgResult result, int tuple, int field) {
                var data = result.Data;
                byte[] value = data.Rows[tuple][field];
                if (value == null) {
                    return null;
                }
                return MutableString.CreateBinary(value, data.Fields[field].Format == 0 ? result.Encoding : RubyEncoding.Binary);
            }

            internal override PgCoder TypecastQueryParam(RubyContext context, object value, int field) {
                return null;
            }

            internal override object TypecastCopyGet(RubyContext context, MutableString fieldStr, int fieldno, int format, RubyEncoding enc) {
                fieldStr.ForceEncoding(format == 0 ? enc : RubyEncoding.Binary);
                return fieldStr;
            }
        }

        [RubyClass("TypeMapByColumn"), Includes(typeof(PgTypeMap.DefaultTypeMappable))]
        public class PgTypeMapByColumn : PgTypeMap {
            internal PgCoder[] Convs;   // null until #initialize

            internal override long MemorySize {
                get { return 40 + 16 * (Convs != null ? Convs.Length : 0); }
            }

            public PgTypeMapByColumn(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
            }

            // IronRuby's Class#new calls a library class's #initialize only on Ruby subclasses:
            // PG::TypeMapByColumn.new itself comes here.
            [RubyConstructor]
            public static PgTypeMapByColumn/*!*/ Create(RubyClass/*!*/ self, object coders) {
                return Initialize(self.Context, new PgTypeMapByColumn(self), coders);
            }

            [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
            public static PgTypeMapByColumn/*!*/ Initialize(RubyContext/*!*/ context, PgTypeMapByColumn/*!*/ self, object coders) {
                PgCoder.CheckFrozen(self);
                var array = coders as RubyArray;
                if (array == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, coders)));
                }
                var convs = new PgCoder[array.Count];
                for (int i = 0; i < array.Count; i++) {
                    object obj = array[i];
                    if (obj == null) {
                        continue;
                    }
                    var coder = obj as PgCoder;
                    if (coder == null) {
                        throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, obj)));
                    }
                    convs[i] = coder;
                }
                self.DefaultTypeMap = PgTypeMapAllStrings.Instance(context);
                self.Convs = convs;
                return self;
            }

            [RubyMethod("coders")]
            public static RubyArray/*!*/ GetCoders(PgTypeMapByColumn/*!*/ self) {
                var result = new RubyArray();
                if (self.Convs != null) {
                    foreach (var c in self.Convs) {
                        result.Add(c);
                    }
                }
                result.Freeze();
                return result;
            }

            internal int NFields {
                get { return Convs != null ? Convs.Length : 0; }
            }

            internal override PgTypeMap FitToResult(RubyContext context, PgResult result) {
                if (Convs == null) {
                    return base.FitToResult(context, result);
                }
                int nfields = result.Data.Fields.Length;
                if (nfields != Convs.Length) {
                    throw RubyExceptions.CreateArgumentError(String.Format("number of result fields ({0}) does not match number of mapped columns ({1})", nfields, Convs.Length));
                }
                var defaultTm = Default;
                var sub = defaultTm.FitToResult(context, result);
                if (sub == defaultTm) {
                    return this;
                }
                var copy = new PgTypeMapByColumn(context.GetClass(typeof(PgTypeMapByColumn)));
                copy.Convs = Convs;
                copy.DefaultTypeMap = sub;
                return copy;
            }

            internal override PgTypeMap FitToQuery(RubyContext context, object parameters) {
                if (Convs == null) {
                    return base.FitToQuery(context, parameters);
                }
                var array = parameters as RubyArray;
                if (array == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Array)", PgRuby.TypeName(context, parameters)));
                }
                if (array.Count != Convs.Length) {
                    throw RubyExceptions.CreateArgumentError(String.Format("number of result fields ({0}) does not match number of mapped columns ({1})", array.Count, Convs.Length));
                }
                Default.FitToQuery(context, parameters);
                return this;
            }

            internal override int FitToCopyGet(RubyContext context) {
                if (Convs == null) {
                    return base.FitToCopyGet(context);
                }
                Default.FitToCopyGet(context);
                return Convs.Length;
            }

            internal override object TypecastResultValue(RubyContext context, PgResult result, int tuple, int field) {
                if (Convs == null) {
                    return base.TypecastResultValue(context, result, tuple, field);
                }
                if (result.Data.Rows[tuple][field] == null) {
                    return null;
                }
                var coder = Convs[field];
                if (coder != null) {
                    return DecodeResultValue(context, coder, result, tuple, field);
                }
                return Default.TypecastResultValue(context, result, tuple, field);
            }

            internal override PgCoder TypecastQueryParam(RubyContext context, object value, int field) {
                if (Convs == null) {
                    return base.TypecastQueryParam(context, value, field);
                }
                var coder = Convs[field];
                if (coder == null) {
                    return Default.TypecastQueryParam(context, value, field);
                }
                return coder;
            }

            internal override object TypecastCopyGet(RubyContext context, MutableString fieldStr, int fieldno, int format, RubyEncoding enc) {
                if (Convs == null) {
                    return base.TypecastCopyGet(context, fieldStr, fieldno, format, enc);
                }
                if (fieldno >= Convs.Length || fieldno < 0) {
                    throw RubyExceptions.CreateArgumentError(String.Format("number of copy fields ({0}) exceeds number of mapped columns ({1})", fieldno, Convs.Length));
                }
                var coder = Convs[fieldno];
                if (coder == null) {
                    return Default.TypecastCopyGet(context, fieldStr, fieldno, format, enc);
                }
                var decode = PgCodecs.DecFuncOf(coder, format);
                if (decode == PgCodecs.TextDecString) {
                    fieldStr.ForceEncoding(enc);
                    return fieldStr;
                }
                if (decode == PgCodecs.BinDecBytea) {
                    fieldStr.ForceEncoding(RubyEncoding.Binary);
                    return fieldStr;
                }
                byte[] bytes = fieldStr.ToByteArray();
                return decode(context, coder, bytes, 0, bytes.Length, 0, fieldno, enc);
            }
        }

        [RubyClass("TypeMapByOid"), Includes(typeof(PgTypeMap.DefaultTypeMappable))]
        public class PgTypeMapByOid : PgTypeMap {
            internal readonly Hash[] OidToCoder = new Hash[2];
            private readonly Dictionary<uint, PgCoder>[] _lookup = { new Dictionary<uint, PgCoder>(), new Dictionary<uint, PgCoder>() };
            internal int MaxRowsForOnlineLookup = 10;

            internal override long MemorySize {
                get { return 48 + 2 * 256 * 16; }   // two formats' 256-entry oid caches
            }

            public PgTypeMapByOid(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
                DefaultTypeMap = PgTypeMapAllStrings.Instance(rubyClass.Context);
                OidToCoder[0] = new Hash(rubyClass.Context);
                OidToCoder[1] = new Hash(rubyClass.Context);
            }

            internal PgCoder Lookup(int format, uint oid) {
                PgCoder coder;
                return _lookup[format].TryGetValue(oid, out coder) ? coder : null;
            }

            [RubyMethod("add_coder")]
            public static PgTypeMapByOid/*!*/ AddCoder(RubyContext/*!*/ context, PgTypeMapByOid/*!*/ self, object coder) {
                PgCoder.CheckFrozen(self);
                var c = coder as PgCoder;
                if (c == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, coder)));
                }
                if (c.Format < 0 || c.Format > 1) {
                    throw RubyExceptions.CreateArgumentError(String.Format("invalid format code {0}", c.Format));
                }
                self._lookup[c.Format][c.Oid] = c;
                self.OidToCoder[c.Format][PgRuby.Integer((long)c.Oid)] = c;
                return self;
            }

            [RubyMethod("rm_coder")]
            public static object RemoveCoder(RubyContext/*!*/ context, PgTypeMapByOid/*!*/ self, object format, object oid) {
                PgCoder.CheckFrozen(self);
                int f = PgRuby.ToInt(context, format);
                if (f < 0 || f > 1) {
                    throw RubyExceptions.CreateArgumentError(String.Format("invalid format code {0}", f));
                }
                uint o = PgRuby.ToUInt(context, oid);
                self._lookup[f].Remove(o);
                object removed;
                if (self.OidToCoder[f].TryGetValue(oid, out removed)) {
                    self.OidToCoder[f].Remove(oid);
                    return removed;
                }
                return null;
            }

            [RubyMethod("coders")]
            public static RubyArray/*!*/ GetCoders(PgTypeMapByOid/*!*/ self) {
                var result = new RubyArray();
                foreach (var h in self.OidToCoder) {
                    foreach (var entry in h) {
                        result.Add(entry.Value);
                    }
                }
                return result;
            }

            [RubyMethod("max_rows_for_online_lookup=")]
            public static object SetMaxRows(RubyContext/*!*/ context, PgTypeMapByOid/*!*/ self, object value) {
                PgCoder.CheckFrozen(self);
                self.MaxRowsForOnlineLookup = PgRuby.ToInt(context, value);
                return value;
            }

            [RubyMethod("max_rows_for_online_lookup")]
            public static int GetMaxRows(PgTypeMapByOid/*!*/ self) {
                return self.MaxRowsForOnlineLookup;
            }

            [RubyMethod("build_column_map")]
            public static PgTypeMapByColumn/*!*/ BuildColumnMap(RubyContext/*!*/ context, PgTypeMapByOid/*!*/ self, object result) {
                var r = result as PgResult;
                if (r == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected kind of PG::Result)", PgRuby.TypeName(context, result)));
                }
                return self.BuildTypeMapForResult(context, r.CheckedData);
            }

            internal PgTypeMapByColumn/*!*/ BuildTypeMapForResult(RubyContext/*!*/ context, PgResultData/*!*/ data) {
                var colmap = new PgTypeMapByColumn(context.GetClass(typeof(PgTypeMapByColumn)));
                colmap.DefaultTypeMap = PgTypeMapAllStrings.Instance(context);
                var convs = new PgCoder[data.Fields.Length];
                for (int i = 0; i < convs.Length; i++) {
                    int format = data.Fields[i].Format;
                    if (format < 0 || format > 1) {
                        throw RubyExceptions.CreateArgumentError(String.Format("result field {0} has unsupported format code {1}", i + 1, format));
                    }
                    convs[i] = Lookup(format, data.Fields[i].TypeOid);
                }
                colmap.Convs = convs;
                return colmap;
            }

            internal override PgTypeMap FitToResult(RubyContext context, PgResult result) {
                var data = result.CheckedData;
                var defaultTm = Default;
                var sub = defaultTm.FitToResult(context, result);
                if (data.Rows.Count <= MaxRowsForOnlineLookup) {
                    if (sub == defaultTm) {
                        return this;
                    }
                    var copy = new PgTypeMapByOid(context.GetClass(typeof(PgTypeMapByOid)));
                    copy.OidToCoder[0] = OidToCoder[0];
                    copy.OidToCoder[1] = OidToCoder[1];
                    copy._lookup[0] = _lookup[0];
                    copy._lookup[1] = _lookup[1];
                    copy.MaxRowsForOnlineLookup = MaxRowsForOnlineLookup;
                    copy.DefaultTypeMap = sub;
                    return copy;
                }
                var colmap = BuildTypeMapForResult(context, data);
                colmap.DefaultTypeMap = sub;
                return colmap;
            }

            internal override object TypecastResultValue(RubyContext context, PgResult result, int tuple, int field) {
                var data = result.Data;
                if (data.Rows[tuple][field] == null) {
                    return null;
                }
                int format = data.Fields[field].Format;
                if (format < 0 || format > 1) {
                    throw RubyExceptions.CreateArgumentError(String.Format("result field {0} has unsupported format code {1}", field + 1, format));
                }
                var coder = Lookup(format, data.Fields[field].TypeOid);
                if (coder != null) {
                    byte[] value = data.Rows[tuple][field];
                    var decode = PgCodecs.DecFuncOf(coder, format);
                    return decode(context, coder, value, 0, value.Length, tuple, field, result.Encoding);
                }
                return Default.TypecastResultValue(context, result, tuple, field);
            }
        }

        [RubyClass("TypeMapByClass"), Includes(typeof(PgTypeMap.DefaultTypeMappable))]
        public class PgTypeMapByClass : PgTypeMap {
            internal Hash KlassToCoder;
            private readonly Dictionary<RubyModule, PgCoder> _cache = new Dictionary<RubyModule, PgCoder>();

            internal override long MemorySize {
                get { return 48 + 256 * 16; }   // the 256-entry class cache
            }

            public PgTypeMapByClass(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
                DefaultTypeMap = PgTypeMapAllStrings.Instance(rubyClass.Context);
                KlassToCoder = new Hash(rubyClass.Context);
            }

            [RubyMethod("[]=")]
            public static object SetCoder(PgTypeMapByClass/*!*/ self, object klass, object coder) {
                PgCoder.CheckFrozen(self);
                if (coder == null) {
                    self.KlassToCoder.Remove(klass);
                } else {
                    self.KlassToCoder[klass] = coder;
                }
                self._cache.Clear();
                return coder;
            }

            [RubyMethod("[]")]
            public static object GetCoder(PgTypeMapByClass/*!*/ self, object klass) {
                object value;
                return self.KlassToCoder.TryGetValue(klass, out value) ? value : null;
            }

            [RubyMethod("coders")]
            public static Hash/*!*/ GetCoders(RubyContext/*!*/ context, PgTypeMapByClass/*!*/ self) {
                var copy = new Hash(self.KlassToCoder);
                copy.Freeze();
                return copy;
            }

            private PgCoder LookupKlass(RubyContext context, RubyClass klass, object value) {
                PgCoder cached;
                if (_cache.TryGetValue(klass, out cached)) {
                    return cached;
                }
                object obj;
                if (!KlassToCoder.TryGetValue(klass, out obj)) {
                    obj = null;
                    // klass.ancestors, skipping klass itself; looked up outside the hierarchy lock
                    var ancestors = new List<RubyModule>();
                    using (context.ClassHierarchyLocker()) {
                        klass.ForEachAncestor(true, module => {
                            ancestors.Add(module);
                            return false;
                        });
                    }
                    for (int i = 1; i < ancestors.Count; i++) {
                        object found;
                        if (KlassToCoder.TryGetValue(ancestors[i], out found) && found != null) {
                            obj = found;
                            break;
                        }
                    }
                }
                PgCoder coder;
                if (obj == null) {
                    coder = null;
                } else if (obj is PgCoder) {
                    coder = (PgCoder)obj;
                } else {
                    object result;
                    if (obj is RubySymbol) {
                        result = PgRuby.Call(context, this, ((RubySymbol)obj).ToString(), value);
                    } else {
                        result = PgRuby.Call(context, obj, "call", value);
                    }
                    if (result == null) {
                        return null;
                    }
                    coder = result as PgCoder;
                    if (coder == null) {
                        throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, result)));
                    }
                    return coder;
                }
                _cache[klass] = coder;
                return coder;
            }

            internal override PgCoder TypecastQueryParam(RubyContext context, object value, int field) {
                var coder = LookupKlass(context, context.GetClassOf(value), value);
                if (coder == null) {
                    return Default.TypecastQueryParam(context, value, field);
                }
                return coder;
            }

            internal override PgTypeMap FitToQuery(RubyContext context, object parameters) {
                Default.FitToQuery(context, parameters);
                return this;
            }
        }

        [RubyClass("TypeMapByMriType"), Includes(typeof(PgTypeMap.DefaultTypeMappable))]
        public class PgTypeMapByMriType : PgTypeMap {
            internal static readonly string[] MriTypes = {
                "T_FIXNUM", "T_TRUE", "T_FALSE", "T_FLOAT", "T_BIGNUM", "T_COMPLEX", "T_RATIONAL", "T_ARRAY", "T_STRING",
                "T_SYMBOL", "T_OBJECT", "T_CLASS", "T_MODULE", "T_REGEXP", "T_HASH", "T_STRUCT", "T_FILE", "T_DATA",
            };

            private readonly PgCoder[] _coders = new PgCoder[MriTypes.Length];

            internal override long MemorySize {
                get { return 32 + 24 * MriTypes.Length; }
            }
            private readonly object[] _ask = new object[MriTypes.Length];
            private readonly object[] _coderObjs = new object[MriTypes.Length];

            public PgTypeMapByMriType(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
                DefaultTypeMap = PgTypeMapAllStrings.Instance(rubyClass.Context);
            }

            private static int IndexOf(RubyContext context, object mriType) {
                var str = PgRuby.StringValueCStr(context, mriType);
                int index = Array.IndexOf(MriTypes, str.ToString());
                if (index < 0) {
                    throw RubyExceptions.CreateArgumentError(String.Format("unknown mri_type {0}", context.Inspect(mriType)));
                }
                return index;
            }

            [RubyMethod("[]=")]
            public static PgTypeMapByMriType/*!*/ SetCoder(RubyContext/*!*/ context, PgTypeMapByMriType/*!*/ self, object mriType, object coder) {
                int i = IndexOf(context, mriType);
                self._coderObjs[i] = coder;
                if (coder == null) {
                    self._coders[i] = null;
                    self._ask[i] = null;
                } else if (coder is PgCoder) {
                    self._coders[i] = (PgCoder)coder;
                    self._ask[i] = null;
                } else if (coder is RubySymbol) {
                    self._coders[i] = null;
                    self._ask[i] = PgRuby.Call(context, self, "method", coder);
                } else {
                    self._coders[i] = null;
                    self._ask[i] = coder;
                }
                return self;
            }

            [RubyMethod("[]")]
            public static object GetCoder(RubyContext/*!*/ context, PgTypeMapByMriType/*!*/ self, object mriType) {
                return self._coderObjs[IndexOf(context, mriType)];
            }

            [RubyMethod("coders")]
            public static Hash/*!*/ GetCoders(RubyContext/*!*/ context, PgTypeMapByMriType/*!*/ self) {
                var hash = new Hash(context);
                for (int i = 0; i < MriTypes.Length; i++) {
                    hash[MutableString.CreateAscii(MriTypes[i]).Freeze()] = self._coderObjs[i];
                }
                hash.Freeze();
                return hash;
            }

            private static int MriType(RubyContext context, object value) {
                if (value is int || value is long) return 0;
                if (value is bool) return (bool)value ? 1 : 2;
                if (value is double) return 3;
                if (value is BigInteger) {
                    var b = (BigInteger)value;
                    return (b >= long.MinValue / 2 && b <= long.MaxValue / 2) ? 0 : 4;
                }
                if (value is MutableString) return 8;
                if (value is RubySymbol) return 9;
                if (value is RubyArray) return 7;
                if (value is Hash) return 14;
                if (value is RubyRegex) return 13;
                if (value is RubyClass) return 11;
                if (value is RubyModule) return 12;
                if (value is RubyStruct) return 15;
                if (value is RubyIO) return 16;
                if (value == null) return -1;
                string className = context.GetClassOf(value).GetNonSingletonClass().Name;
                if (className == "Complex") return 5;
                if (className == "Rational") return 6;
                if (value is RubyObject && !(value is RubyTime)) return 10;
                return 17;
            }

            internal override PgCoder TypecastQueryParam(RubyContext context, object value, int field) {
                int t = MriType(context, value);
                PgCoder coder = null;
                object ask = null;
                if (t >= 0) {
                    coder = _coders[t];
                    ask = _ask[t];
                }
                if (ask != null) {
                    object obj = PgRuby.Call(context, ask, "call", value);
                    coder = obj as PgCoder;
                    if (coder == null) {
                        throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Coder)", PgRuby.TypeName(context, obj)));
                    }
                }
                if (coder == null) {
                    return Default.TypecastQueryParam(context, value, field);
                }
                return coder;
            }

            internal override PgTypeMap FitToQuery(RubyContext context, object parameters) {
                Default.FitToQuery(context, parameters);
                return this;
            }
        }

        [RubyClass("TypeMapInRuby"), Includes(typeof(PgTypeMap.DefaultTypeMappable))]
        public class PgTypeMapInRuby : PgTypeMap {
            public PgTypeMapInRuby(RubyClass/*!*/ rubyClass)
                : base(rubyClass) {
                DefaultTypeMap = PgTypeMapAllStrings.Instance(rubyClass.Context);
            }

            internal override PgTypeMap FitToResult(RubyContext context, PgResult result) {
                PgTypeMap newTypeMap;
                if (PgRuby.RespondTo(context, this, "fit_to_result")) {
                    object obj = PgRuby.Call(context, this, "fit_to_result", result);
                    newTypeMap = obj as PgTypeMap;
                    if (newTypeMap == null) {
                        throw RubyExceptions.CreateTypeError(String.Format("wrong return type from fit_to_result: {0} expected kind of PG::TypeMap", PgRuby.TypeName(context, obj)));
                    }
                } else {
                    newTypeMap = this;
                }
                var defaultTm = Default;
                var sub = defaultTm.FitToResult(context, result);
                if (sub != defaultTm) {
                    newTypeMap = (PgTypeMap)PgRuby.Call(context, newTypeMap, "dup");
                }
                newTypeMap.DefaultTypeMap = sub;
                return newTypeMap;
            }

            internal override object TypecastResultValue(RubyContext context, PgResult result, int tuple, int field) {
                return PgRuby.Call(context, this, "typecast_result_value", result, ScriptingRuntimeHelpers.Int32ToObject(tuple), ScriptingRuntimeHelpers.Int32ToObject(field));
            }

            internal override PgTypeMap FitToQuery(RubyContext context, object parameters) {
                if (PgRuby.RespondTo(context, this, "fit_to_query")) {
                    PgRuby.Call(context, this, "fit_to_query", parameters);
                }
                Default.FitToQuery(context, parameters);
                return this;
            }

            internal override PgCoder TypecastQueryParam(RubyContext context, object value, int field) {
                object coder = PgRuby.Call(context, this, "typecast_query_param", value, ScriptingRuntimeHelpers.Int32ToObject(field));
                if (coder == null) {
                    return null;
                }
                if (coder is PgCoder) {
                    return (PgCoder)coder;
                }
                throw RubyExceptions.CreateTypeError(String.Format("wrong return type from typecast_query_param: {0} expected nil or kind of PG::Coder", PgRuby.TypeName(context, coder)));
            }

            internal override int FitToCopyGet(RubyContext context) {
                object numColumns = ScriptingRuntimeHelpers.Int32ToObject(0);
                if (PgRuby.RespondTo(context, this, "fit_to_copy_get")) {
                    numColumns = PgRuby.Call(context, this, "fit_to_copy_get");
                }
                if (!(numColumns is int || numColumns is long || numColumns is BigInteger)) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong return type from fit_to_copy_get: {0} expected kind of Integer", PgRuby.TypeName(context, numColumns)));
                }
                Default.FitToCopyGet(context);
                return PgRuby.ToInt(context, numColumns);
            }

            internal override object TypecastCopyGet(RubyContext context, MutableString fieldStr, int fieldno, int format, RubyEncoding enc) {
                var copy = MutableString.CreateBinary(fieldStr.ToByteArray(), fieldStr.Encoding);
                return PgRuby.Call(context, this, "typecast_copy_get", copy, ScriptingRuntimeHelpers.Int32ToObject(fieldno),
                    ScriptingRuntimeHelpers.Int32ToObject(format), enc);
            }

            [RubyMethod("typecast_result_value")]
            public static object TypecastResultValueDefault(RubyContext/*!*/ context, PgTypeMapInRuby/*!*/ self, object result, object tuple, object field) {
                var r = result as PgResult;
                if (r == null) {
                    throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected PG::Result)", PgRuby.TypeName(context, result)));
                }
                return self.Default.TypecastResultValue(context, r, PgRuby.ToInt(context, tuple), PgRuby.ToInt(context, field));
            }

            [RubyMethod("typecast_query_param")]
            public static object TypecastQueryParamDefault(RubyContext/*!*/ context, PgTypeMapInRuby/*!*/ self, object value, object field) {
                return self.Default.TypecastQueryParam(context, value, PgRuby.ToInt(context, field));
            }

            [RubyMethod("typecast_copy_get")]
            public static object TypecastCopyGetDefault(RubyContext/*!*/ context, PgTypeMapInRuby/*!*/ self, object fieldStr, object fieldno, object format, object enc) {
                var str = PgRuby.CheckString(context, fieldStr);
                return self.Default.TypecastCopyGet(context, str, PgRuby.ToInt(context, fieldno), PgRuby.ToInt(context, format), PgRuby.ToEncoding(context, enc));
            }
        }
    }
}
