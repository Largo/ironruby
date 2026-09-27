/* ****************************************************************************
 *
 * IronRuby's pg gem: the Ruby C API the extension leans on - rb_funcall,
 * rb_obj_as_string, rb_str_export_to_enc, NUM2INT and friends, the lookup of the
 * PG::Error hierarchy (defined in Ruby by pg_ext.rb) and pg's encoding table.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using IronRuby.Builtins;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting.Runtime;

namespace IronRuby.StandardLibrary.Pg {

    internal sealed class PgRuby {
        private readonly RubyContext/*!*/ _context;
        private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object>>> _sites0 =
            new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object>>>();
        private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object>>> _sites1 =
            new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object>>>();
        private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object>>> _sites2 =
            new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object>>>();
        private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object, object>>> _sites3 =
            new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object, object>>>();
        private readonly ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object, object, object>>> _sites4 =
            new ConcurrentDictionary<string, CallSite<Func<CallSite, object, object, object, object, object, object>>>();

        internal RubyModule PGModule;
        internal readonly Dictionary<string, RubyClass> ErrorClasses = new Dictionary<string, RubyClass>();

        private PgRuby(RubyContext/*!*/ context) {
            _context = context;
        }

        private static readonly object _key = new object();

        internal static PgRuby/*!*/ Get(RubyContext/*!*/ context) {
            return (PgRuby)context.GetOrCreateLibraryData(_key, () => new PgRuby(context));
        }

        #region rb_funcall

        internal static object Call(RubyContext/*!*/ context, object target, string/*!*/ name) {
            var self = Get(context);
            var site = self._sites0.GetOrAdd(name, n => CallSite<Func<CallSite, object, object>>.Create(
                RubyCallAction.Make(self._context, n, RubyCallSignature.WithImplicitSelf(0))));
            return site.Target(site, target);
        }

        internal static object Call(RubyContext/*!*/ context, object target, string/*!*/ name, object arg1) {
            var self = Get(context);
            var site = self._sites1.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object>>.Create(
                RubyCallAction.Make(self._context, n, RubyCallSignature.WithImplicitSelf(1))));
            return site.Target(site, target, arg1);
        }

        internal static object Call(RubyContext/*!*/ context, object target, string/*!*/ name, object arg1, object arg2) {
            var self = Get(context);
            var site = self._sites2.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object, object>>.Create(
                RubyCallAction.Make(self._context, n, RubyCallSignature.WithImplicitSelf(2))));
            return site.Target(site, target, arg1, arg2);
        }

        internal static object Call(RubyContext/*!*/ context, object target, string/*!*/ name, object arg1, object arg2, object arg3) {
            var self = Get(context);
            var site = self._sites3.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object, object, object>>.Create(
                RubyCallAction.Make(self._context, n, RubyCallSignature.WithImplicitSelf(3))));
            return site.Target(site, target, arg1, arg2, arg3);
        }

        internal static object Call(RubyContext/*!*/ context, object target, string/*!*/ name, object arg1, object arg2, object arg3, object arg4) {
            var self = Get(context);
            var site = self._sites4.GetOrAdd(name, n => CallSite<Func<CallSite, object, object, object, object, object, object>>.Create(
                RubyCallAction.Make(self._context, n, RubyCallSignature.WithImplicitSelf(4))));
            return site.Target(site, target, arg1, arg2, arg3, arg4);
        }

        private CallSite<Func<CallSite, object, object, object, object, object, object, object, object, object>> _site7;

        /// <summary>rb_funcall with seven arguments (Time.new).</summary>
        internal static object Call7(RubyContext/*!*/ context, object target, string/*!*/ name,
            object a1, object a2, object a3, object a4, object a5, object a6, object a7) {
            var self = Get(context);
            if (self._site7 == null) {
                self._site7 = CallSite<Func<CallSite, object, object, object, object, object, object, object, object, object>>.Create(
                    RubyCallAction.Make(self._context, name, RubyCallSignature.WithImplicitSelf(7)));
            }
            return self._site7.Target(self._site7, target, a1, a2, a3, a4, a5, a6, a7);
        }

        internal static bool RespondTo(RubyContext/*!*/ context, object target, string/*!*/ name) {
            return Protocols.IsTrue(Call(context, target, "respond_to?", context.EncodeIdentifier(name)));
        }

        #endregion

        #region PG module and errors

        internal static RubyModule/*!*/ PG(RubyContext/*!*/ context) {
            var self = Get(context);
            if (self.PGModule == null) {
                object value;
                if (context.ObjectClass.TryGetConstant(null, "PG", out value) && value is RubyModule) {
                    self.PGModule = (RubyModule)value;
                } else {
                    throw RubyExceptions.CreateNameError("uninitialized constant PG");
                }
            }
            return self.PGModule;
        }

        internal static object Constant(RubyContext/*!*/ context, RubyModule/*!*/ module, string/*!*/ name) {
            object value;
            return module.TryGetConstant(null, name, out value) ? value : null;
        }

        internal static RubyClass/*!*/ ErrorClass(RubyContext/*!*/ context, string/*!*/ name) {
            var self = Get(context);
            RubyClass result;
            lock (self.ErrorClasses) {
                if (self.ErrorClasses.TryGetValue(name, out result)) {
                    return result;
                }
            }
            result = Constant(context, PG(context), name) as RubyClass;
            if (result == null) {
                return context.StandardErrorClass;
            }
            lock (self.ErrorClasses) {
                self.ErrorClasses[name] = result;
            }
            return result;
        }

        /// <summary>lookup_error_class: by the SQLSTATE, then its class, then PG::ServerError.</summary>
        internal static RubyClass/*!*/ LookupErrorClass(RubyContext/*!*/ context, string sqlstate) {
            if (sqlstate == null) {
                return ErrorClass(context, "UnableToSend");
            }
            var classes = Constant(context, PG(context), "ERROR_CLASSES") as Hash;
            if (classes != null) {
                object klass;
                if (classes.TryGetValue(MutableString.CreateAscii(sqlstate), out klass) && klass is RubyClass) {
                    return (RubyClass)klass;
                }
                if (sqlstate.Length >= 2 && classes.TryGetValue(MutableString.CreateAscii(sqlstate.Substring(0, 2)), out klass) && klass is RubyClass) {
                    return (RubyClass)klass;
                }
            }
            return ErrorClass(context, "ServerError");
        }

        /// <summary>rb_exc_new_str(klass, msg) with @connection and @result set, as pg_raise_conn_error does.</summary>
        internal static Exception/*!*/ MakeError(RubyContext/*!*/ context, RubyClass/*!*/ klass, object message, object connection, object result, bool setResult) {
            var exception = Call(context, klass, "new", message) as Exception;
            if (exception == null) {
                return RubyExceptions.CreateRuntimeError(message != null ? message.ToString() : "PG::Error");
            }
            context.SetInstanceVariable(exception, "@connection", connection);
            if (setResult) {
                context.SetInstanceVariable(exception, "@result", result);
            }
            return exception;
        }

        internal static Exception/*!*/ MakeError(RubyContext/*!*/ context, string/*!*/ className, string/*!*/ message, RubyEncoding encoding, object connection) {
            MutableString text = MutableString.Create(message, encoding ?? RubyEncoding.UTF8);
            return MakeError(context, ErrorClass(context, className), text, connection, null, false);
        }

        #endregion

        #region strings

        internal static string/*!*/ TypeName(RubyContext/*!*/ context, object obj) {
            if (obj == null) {
                return "nil";
            }
            if (obj is bool) {
                return (bool)obj ? "true" : "false";
            }
            return context.GetClassName(obj);
        }

        /// <summary>StringValue: a String, or what #to_str makes of one.</summary>
        internal static MutableString/*!*/ StringValue(RubyContext/*!*/ context, object obj) {
            var str = obj as MutableString;
            if (str != null) {
                return str;
            }
            if (obj != null && !(obj is bool) && RespondTo(context, obj, "to_str")) {
                str = Call(context, obj, "to_str") as MutableString;
                if (str != null) {
                    return str;
                }
            }
            throw RubyExceptions.CreateTypeError(String.Format("no implicit conversion of {0} into String", TypeName(context, obj)));
        }

        /// <summary>Check_Type(obj, T_STRING).</summary>
        internal static MutableString/*!*/ CheckString(RubyContext/*!*/ context, object obj) {
            var str = obj as MutableString;
            if (str == null) {
                throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected String)", TypeName(context, obj)));
            }
            return str;
        }

        /// <summary>StringValueCStr: a String without NUL bytes.</summary>
        internal static MutableString/*!*/ StringValueCStr(RubyContext/*!*/ context, object obj) {
            var str = StringValue(context, obj);
            if (str.IndexOf((byte)0) >= 0) {
                throw RubyExceptions.CreateArgumentError("string contains null byte");
            }
            return str;
        }

        /// <summary>rb_obj_as_string.</summary>
        internal static MutableString/*!*/ AsString(RubyContext/*!*/ context, object value) {
            var str = value as MutableString;
            if (str != null) {
                return str;
            }
            var result = Call(context, value, "to_s") as MutableString;
            if (result != null) {
                return result;
            }
            return MutableString.Create(RubyUtils.ObjectToMutableString(context, value).ToString(), RubyEncoding.UTF8);
        }

        /// <summary>
        /// rb_str_export_to_enc / rb_str_conv_enc: the string in <paramref name="to"/>, the
        /// same object when nothing needs converting, and unconverted when it cannot be.
        /// </summary>
        internal static MutableString/*!*/ ExportToEnc(MutableString/*!*/ str, RubyEncoding/*!*/ to) {
            RubyEncoding from = str.Encoding;
            if (from == to) {
                return str;
            }
            if (to == RubyEncoding.Binary || (to.IsAsciiIdentity && from.IsAsciiIdentity && str.IsAscii())) {
                var copy = MutableString.CreateBinary(str.ToByteArray(), to);
                return copy;
            }
            if (from == RubyEncoding.Binary) {
                return str;
            }
            try {
                string text = from.StrictEncoding.GetString(str.ToByteArray());
                return MutableString.CreateBinary(to.StrictEncoding.GetBytes(text), to);
            } catch (DecoderFallbackException) {
                return str;
            } catch (EncoderFallbackException) {
                return str;
            }
        }

        internal static MutableString/*!*/ NewString(byte[]/*!*/ data, int start, int length, RubyEncoding/*!*/ encoding) {
            return MutableString.CreateBinary(length, encoding).Append(data, start, length);
        }

        internal static MutableString/*!*/ NewString(byte[]/*!*/ data, RubyEncoding/*!*/ encoding) {
            return MutableString.CreateBinary(data, encoding);
        }

        #endregion

        #region numbers

        internal static object Integer(long value) {
            if (value >= Int32.MinValue && value <= Int32.MaxValue) {
                return ScriptingRuntimeHelpers.Int32ToObject((int)value);
            }
            return (BigInteger)value;
        }

        internal static object Integer(ulong value) {
            if (value <= Int32.MaxValue) {
                return ScriptingRuntimeHelpers.Int32ToObject((int)value);
            }
            return (BigInteger)value;
        }

        /// <summary>NUM2INT.</summary>
        internal static int ToInt(RubyContext/*!*/ context, object obj) {
            if (obj is int) {
                return (int)obj;
            }
            if (obj is BigInteger) {
                var big = (BigInteger)obj;
                if (big >= Int32.MinValue && big <= Int32.MaxValue) {
                    return (int)big;
                }
                throw RubyExceptions.CreateRangeError(String.Format("integer {0} too big to convert to 'int'", big));
            }
            if (obj is long) {
                return ToInt(context, (BigInteger)(long)obj);
            }
            if (obj is double) {
                double d = (double)obj;
                if (Double.IsNaN(d) || d < Int32.MinValue || d >= (double)Int32.MaxValue + 1) {
                    throw RubyExceptions.CreateRangeError(String.Format("float {0} out of range of integer", d));
                }
                return (int)d;
            }
            if (obj == null) {
                throw RubyExceptions.CreateTypeError("no implicit conversion from nil to integer");
            }
            if (obj is bool) {
                throw RubyExceptions.CreateTypeError(String.Format("no implicit conversion of {0} into Integer", TypeName(context, obj)));
            }
            if (RespondTo(context, obj, "to_int")) {
                return ToInt(context, Call(context, obj, "to_int"));
            }
            throw RubyExceptions.CreateTypeError(String.Format("no implicit conversion of {0} into Integer", TypeName(context, obj)));
        }

        /// <summary>NUM2UINT.</summary>
        internal static uint ToUInt(RubyContext/*!*/ context, object obj) {
            if (obj is BigInteger) {
                var big = (BigInteger)obj;
                if (big >= 0 && big <= UInt32.MaxValue) {
                    return (uint)big;
                }
            }
            if (obj is long) {
                long l = (long)obj;
                if (l >= 0 && l <= UInt32.MaxValue) {
                    return (uint)l;
                }
            }
            return unchecked((uint)ToInt(context, obj));
        }

        /// <summary>NUM2LL.</summary>
        internal static long ToLong(RubyContext/*!*/ context, object obj) {
            if (obj is int) {
                return (int)obj;
            }
            if (obj is long) {
                return (long)obj;
            }
            if (obj is BigInteger) {
                var big = (BigInteger)obj;
                if (big >= Int64.MinValue && big <= Int64.MaxValue) {
                    return (long)big;
                }
                throw RubyExceptions.CreateRangeError(String.Format("bignum too big to convert into 'long long'"));
            }
            if (obj is double) {
                double d = (double)obj;
                if (Double.IsNaN(d) || d < Int64.MinValue || d >= 9223372036854775808.0) {
                    throw RubyExceptions.CreateRangeError(String.Format("float {0} out of range of integer", d));
                }
                return (long)d;
            }
            return ToInt(context, obj);
        }

        /// <summary>NUM2DBL.</summary>
        internal static double ToDouble(RubyContext/*!*/ context, object obj) {
            if (obj is double) {
                return (double)obj;
            }
            if (obj is int) {
                return (int)obj;
            }
            if (obj is BigInteger) {
                return (double)(BigInteger)obj;
            }
            if (obj is long) {
                return (long)obj;
            }
            if (obj == null) {
                throw RubyExceptions.CreateTypeError("no implicit conversion to float from nil");
            }
            if (obj is bool) {
                throw RubyExceptions.CreateTypeError(String.Format("no implicit conversion to float from {0}", TypeName(context, obj)));
            }
            if (obj is MutableString) {
                throw RubyExceptions.CreateTypeError("no implicit conversion to float from string");
            }
            object f = Call(context, obj, "to_f");
            if (f is double) {
                return (double)f;
            }
            throw RubyExceptions.CreateTypeError(String.Format("can't convert {0} into Float", TypeName(context, obj)));
        }

        #endregion

        #region encodings

        internal static RubyEncoding/*!*/ ToEncoding(RubyContext/*!*/ context, object obj) {
            var encoding = obj as RubyEncoding;
            if (encoding != null) {
                return encoding;
            }
            var str = obj as MutableString;
            if (str != null) {
                return context.GetRubyEncoding(str);
            }
            if (obj != null && RespondTo(context, obj, "to_str")) {
                return context.GetRubyEncoding(StringValue(context, obj));
            }
            throw RubyExceptions.CreateTypeError(String.Format("wrong argument type {0} (expected Encoding)", TypeName(context, obj)));
        }

        #endregion
    }

    /// <summary>pg.c's pg_enc_pg2ruby_mapping and the lookups on it.</summary>
    internal static class PgEncodings {
        private static readonly string[,] _mapping = {
            { "UTF8", "UTF-8" },
            { "BIG5", "Big5" },
            { "EUC_CN", "GB2312" },
            { "EUC_JP", "EUC-JP" },
            { "EUC_JIS_2004", "EUC-JP" },
            { "EUC_KR", "EUC-KR" },
            { "EUC_TW", "EUC-TW" },
            { "GB18030", "GB18030" },
            { "GBK", "GBK" },
            { "ISO_8859_5", "ISO-8859-5" },
            { "ISO_8859_6", "ISO-8859-6" },
            { "ISO_8859_7", "ISO-8859-7" },
            { "ISO_8859_8", "ISO-8859-8" },
            { "KOI8", "KOI8-R" },
            { "KOI8R", "KOI8-R" },
            { "KOI8U", "KOI8-U" },
            { "LATIN1", "ISO-8859-1" },
            { "LATIN2", "ISO-8859-2" },
            { "LATIN3", "ISO-8859-3" },
            { "LATIN4", "ISO-8859-4" },
            { "LATIN5", "ISO-8859-9" },
            { "LATIN6", "ISO-8859-10" },
            { "LATIN7", "ISO-8859-13" },
            { "LATIN8", "ISO-8859-14" },
            { "LATIN9", "ISO-8859-15" },
            { "LATIN10", "ISO-8859-16" },
            { "MULE_INTERNAL", "Emacs-Mule" },
            { "SJIS", "Windows-31J" },
            { "SHIFT_JIS_2004", "Windows-31J" },
            { "UHC", "CP949" },
            { "WIN866", "IBM866" },
            { "WIN874", "Windows-874" },
            { "WIN1250", "Windows-1250" },
            { "WIN1251", "Windows-1251" },
            { "WIN1252", "Windows-1252" },
            { "WIN1253", "Windows-1253" },
            { "WIN1254", "Windows-1254" },
            { "WIN1255", "Windows-1255" },
            { "WIN1256", "Windows-1256" },
            { "WIN1257", "Windows-1257" },
            { "WIN1258", "Windows-1258" },
        };

        /// <summary>The Ruby encoding name for a PostgreSQL one, or null (ASCII-8BIT).</summary>
        internal static string PgToRuby(string pgName) {
            for (int i = 0; i < _mapping.GetLength(0); i++) {
                if (_mapping[i, 0] == pgName) {
                    return _mapping[i, 1];
                }
            }
            return null;
        }

        /// <summary>pg_get_rb_encoding_as_pg_encoding: the last matching entry, else SQL_ASCII.</summary>
        internal static string RubyToPg(string rubyName) {
            string result = null;
            for (int i = 0; i < _mapping.GetLength(0); i++) {
                if (String.Equals(_mapping[i, 1], rubyName, StringComparison.Ordinal)) {
                    result = _mapping[i, 0];
                }
            }
            return result ?? "SQL_ASCII";
        }

        internal static Func<string, Encoding> Resolver;

        internal static Encoding GetDotNetEncoding(string rubyName) {
            var resolver = Resolver;
            return resolver != null ? resolver(rubyName) : Encoding.GetEncoding(rubyName);
        }

        internal static RubyEncoding/*!*/ ToRubyEncoding(RubyContext/*!*/ context, string pgName) {
            if (pgName == "UTF8") {
                return RubyEncoding.UTF8;
            }
            string rubyName = PgToRuby(pgName);
            if (rubyName == null) {
                return RubyEncoding.Binary;
            }
            try {
                return context.GetRubyEncoding(rubyName);
            } catch (Exception) {
                return RubyEncoding.Binary;
            }
        }
    }
}
