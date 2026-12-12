/* ****************************************************************************
 *
 * JSON for IronRuby.
 *
 * MRI implements json as a C extension, so this is a C# reimplementation in
 * the same spirit as the Digest, Zlib and StringIO libraries here — the
 * approach JRuby also takes for the C-backed parts of the standard library.
 *
 * This source code is subject to terms and conditions of the Apache License,
 * Version 2.0. A copy of the license can be found in the License.html file at
 * the root of this distribution.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Buffers;
using System.Numerics;
using System.Text;
using System.Text.Unicode;
using IronRuby.Builtins;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using IronRuby.Runtime.Conversions;
using Microsoft.Scripting.Runtime;

namespace IronRuby.StandardLibrary.Json {

    [RubyModule("JSON")]
    public static class JsonModule {

        #region errors

        [RubyClass("JSONError", Extends = typeof(JsonError), Inherits = typeof(SystemException))]
        public static class JsonErrorOps {
        }

        [RubyClass("ParserError", Extends = typeof(JsonParserError), Inherits = typeof(JsonError))]
        public static class JsonParserErrorOps {
            // json/common.rb: attr_reader :line, :column - nil on an error the parser did not raise. The
            // parser sets them as @line and @column, as the gem's parse_error_new does, so a copy of the
            // error (dup, clone) has them too; they were CLR properties, which a copy lost.
            [RubyMethod("line")]
            public static object GetLine(RubyContext/*!*/ context, JsonParserError/*!*/ self) {
                object value;
                return context.TryGetInstanceVariable(self, "@line", out value) ? value : null;
            }

            [RubyMethod("column")]
            public static object GetColumn(RubyContext/*!*/ context, JsonParserError/*!*/ self) {
                object value;
                return context.TryGetInstanceVariable(self, "@column", out value) ? value : null;
            }
        }

        // json/common.rb: what a max_nesting that is exceeded raises, from the generator as from the parser
        [RubyClass("NestingError", Extends = typeof(JsonNestingError), Inherits = typeof(JsonParserError))]
        public static class JsonNestingErrorOps {
        }

        [RubyClass("GeneratorError", Extends = typeof(JsonGeneratorError), Inherits = typeof(JsonError))]
        public static class JsonGeneratorErrorOps {
        }

        #endregion

        #region generate

        /// <summary>
        /// The formatting options of JSON::State, as far as the generator here reads them.
        /// The json gem takes them as an options Hash (or a State) in generate's second
        /// argument and ignores any key it does not know, which is what callers rely on:
        /// the graphql gem, for one, still passes the long-removed <c>quirks_mode</c>.
        /// </summary>
        private sealed class GeneratorOptions {
            internal string Indent = "";
            internal string Space = "";
            internal string SpaceBefore = "";
            internal string ObjectNl = "";
            internal string ArrayNl = "";
            internal int MaxNesting = 100;
            internal bool AllowNan;
            internal bool AsciiOnly;
            internal bool ScriptSafe;
            internal int Depth;

            // strict: only what JSON has a form for is written; anything else goes to as_json, a Proc called
            // with the object and whether it is a key, or is a GeneratorError
            internal bool Strict;
            internal Proc AsJson;

            // allow_duplicate_key: true writes a Hash whose String and Symbol keys say the same name as it is, false raises,
            // and without the option it is a deprecation warning (JSON.on_mixed_keys_hash, in json.rb)
            internal DuplicateKeyAction OnDuplicateKey = DuplicateKeyAction.Deprecated;

            internal static readonly GeneratorOptions Compact = new GeneratorOptions();

            /// <summary>The options as a Hash, for a JSON::State handed to an object's own to_json.</summary>
            internal Hash/*!*/ ToHash(RubyContext/*!*/ context) {
                var hash = new Hash(context);
                hash[context.CreateAsciiSymbol("indent")] = MutableString.Create(Indent, RubyEncoding.UTF8);
                hash[context.CreateAsciiSymbol("space")] = MutableString.Create(Space, RubyEncoding.UTF8);
                hash[context.CreateAsciiSymbol("space_before")] = MutableString.Create(SpaceBefore, RubyEncoding.UTF8);
                hash[context.CreateAsciiSymbol("object_nl")] = MutableString.Create(ObjectNl, RubyEncoding.UTF8);
                hash[context.CreateAsciiSymbol("array_nl")] = MutableString.Create(ArrayNl, RubyEncoding.UTF8);
                hash[context.CreateAsciiSymbol("allow_nan")] = AllowNan;
                hash[context.CreateAsciiSymbol("ascii_only")] = AsciiOnly;
                hash[context.CreateAsciiSymbol("script_safe")] = ScriptSafe;
                hash[context.CreateAsciiSymbol("max_nesting")] = MaxNesting;
                hash[context.CreateAsciiSymbol("strict")] = Strict;
                hash[context.CreateAsciiSymbol("as_json")] = (object)AsJson ?? false;
                if (OnDuplicateKey != DuplicateKeyAction.Deprecated) {
                    hash[context.CreateAsciiSymbol("allow_duplicate_key")] = OnDuplicateKey == DuplicateKeyAction.Ignore;
                }
                return hash;
            }

            internal static GeneratorOptions/*!*/ Pretty() {
                return new GeneratorOptions { Indent = "  ", Space = " ", ObjectNl = "\n", ArrayNl = "\n" };
            }

            internal static GeneratorOptions/*!*/ Parse(ConversionStorage<Proc>/*!*/ toProc, object opts, GeneratorOptions/*!*/ defaults) {
                var hash = opts as Hash;
                if (hash == null || hash.Count == 0) {
                    return defaults;
                }

                var result = new GeneratorOptions {
                    Indent = defaults.Indent,
                    Space = defaults.Space,
                    SpaceBefore = defaults.SpaceBefore,
                    ObjectNl = defaults.ObjectNl,
                    ArrayNl = defaults.ArrayNl,
                    MaxNesting = defaults.MaxNesting,
                    AllowNan = defaults.AllowNan,
                    AsciiOnly = defaults.AsciiOnly,
                    ScriptSafe = defaults.ScriptSafe,
                    Depth = defaults.Depth,
                    Strict = defaults.Strict,
                    AsJson = defaults.AsJson,
                    OnDuplicateKey = defaults.OnDuplicateKey,
                };

                foreach (var entry in hash) {
                    string name = KeyName(entry.Key);
                    switch (name) {
                        case "indent": result.Indent = OptionString(entry.Value); break;
                        case "space": result.Space = OptionString(entry.Value); break;
                        case "space_before": result.SpaceBefore = OptionString(entry.Value); break;
                        case "object_nl": result.ObjectNl = OptionString(entry.Value); break;
                        case "array_nl": result.ArrayNl = OptionString(entry.Value); break;
                        case "allow_nan": result.AllowNan = RubyOps.IsTrue(entry.Value); break;
                        case "ascii_only": result.AsciiOnly = RubyOps.IsTrue(entry.Value); break;
                        case "script_safe":
                        case "escape_slash": result.ScriptSafe = RubyOps.IsTrue(entry.Value); break;
                        case "depth": if (entry.Value is int) { result.Depth = (int)entry.Value; } break;
                        case "strict": result.Strict = RubyOps.IsTrue(entry.Value); break;
                        case "allow_duplicate_key":
                            result.OnDuplicateKey = RubyOps.IsTrue(entry.Value) ? DuplicateKeyAction.Ignore : DuplicateKeyAction.Raise;
                            break;
                        case "as_json": result.AsJson = RubyOps.IsTrue(entry.Value) ? ToProc(toProc, entry.Value) : null; break;
                        case "max_nesting":
                            if (entry.Value is int) {
                                result.MaxNesting = (int)entry.Value;
                            } else if (entry.Value == null || entry.Value is bool && !(bool)entry.Value) {
                                result.MaxNesting = 0;
                            }
                            break;
                    }
                }
                return result;
            }

            // configure_state_i: rb_convert_type(val, T_DATA, "Proc", "to_proc") - a Proc as it is, anything else its
            // to_proc, which must answer a Proc ("no implicit conversion of Object into Proc", "can't convert ...")
            private static Proc/*!*/ ToProc(ConversionStorage<Proc>/*!*/ toProc, object value) {
                var proc = value as Proc;
                if (proc != null) {
                    return proc;
                }
                var site = toProc.GetSite(ConvertToProcAction.Make(toProc.Context));
                return site.Target(site, value);
            }

            private static string KeyName(object key) {
                var symbol = key as RubySymbol;
                if (symbol != null) {
                    return symbol.ToString();
                }
                var str = key as MutableString;
                return str != null ? str.ConvertToString() : null;
            }

            private static string/*!*/ OptionString(object value) {
                var str = value as MutableString;
                return str != null ? str.ConvertToString() : "";
            }
        }

        [RubyMethod("generate", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("dump", RubyMethodAttributes.PublicSingleton)]
        public static MutableString/*!*/ Generate(ConversionStorage<MutableString>/*!*/ toS, ToJsonHookStorage/*!*/ toJson,
            ConversionStorage<Proc>/*!*/ toProc, MixedKeysStorage/*!*/ mixedKeys, UnaryOpStorage/*!*/ keyToS,
            object self, object obj, [Optional]object opts) {

            var options = GeneratorOptions.Parse(toProc, opts, GeneratorOptions.Compact);
            var writer = new Writer(toS, toJson, mixedKeys, keyToS, self, options);
            writer.WriteValue(obj, options.Depth);
            return MutableString.Create(writer.Builder.ToString(), RubyEncoding.UTF8);
        }

        [RubyMethod("pretty_generate", RubyMethodAttributes.PublicSingleton)]
        public static MutableString/*!*/ PrettyGenerate(ConversionStorage<MutableString>/*!*/ toS, ToJsonHookStorage/*!*/ toJson,
            ConversionStorage<Proc>/*!*/ toProc, MixedKeysStorage/*!*/ mixedKeys, UnaryOpStorage/*!*/ keyToS,
            object self, object obj, [Optional]object opts) {

            var options = GeneratorOptions.Parse(toProc, opts, GeneratorOptions.Pretty());
            var writer = new Writer(toS, toJson, mixedKeys, keyToS, self, options);
            writer.WriteValue(obj, options.Depth);
            return MutableString.Create(writer.Builder.ToString(), RubyEncoding.UTF8);
        }

        /// <summary>The call site of JSON.__ir_to_json__(obj, state options, depth), in json.rb.</summary>
        public sealed class ToJsonHookStorage : CallSiteStorage<Func<CallSite, object, object, object, object, object>> {
            public ToJsonHookStorage(RubyContext/*!*/ context) : base(context) { }
        }

        /// <summary>The call site of JSON.__send__(:on_mixed_keys_hash, hash, do_raise), in json.rb.</summary>
        public sealed class MixedKeysStorage : CallSiteStorage<Func<CallSite, object, object, object, object, object>> {
            public MixedKeysStorage(RubyContext/*!*/ context) : base(context) { }
        }

        private sealed class Writer {
            internal readonly StringBuilder/*!*/ Builder = new StringBuilder();
            private readonly ConversionStorage<MutableString>/*!*/ _toS;
            private readonly ToJsonHookStorage/*!*/ _toJson;
            private readonly MixedKeysStorage/*!*/ _mixedKeys;
            private readonly UnaryOpStorage/*!*/ _keyToS;
            private readonly object _jsonModule;
            private readonly GeneratorOptions/*!*/ _options;

            internal Writer(ConversionStorage<MutableString>/*!*/ toS, ToJsonHookStorage/*!*/ toJson, MixedKeysStorage/*!*/ mixedKeys,
                UnaryOpStorage/*!*/ keyToS, object jsonModule, GeneratorOptions/*!*/ options) {
                _toS = toS;
                _toJson = toJson;
                _mixedKeys = mixedKeys;
                _keyToS = keyToS;
                _jsonModule = jsonModule;
                _options = options;
            }

            /// <summary>
            /// What the object's own to_json makes of it, or null when it has none: the json gem calls
            /// obj.to_json(state) for anything that is not exactly one of the core classes, and its
            /// generic Object#to_json is the object's to_s as a String. Without this a class with a
            /// to_json of its own - a serializer, ActiveSupport's as_json - was written as its inspect.
            /// </summary>
            private MutableString TryOwnToJson(object obj, int depth) {
                var site = _toJson.GetCallSite("__ir_to_json__", 3);
                if (_optionsHash == null) {
                    _optionsHash = _options.ToHash(_toJson.Context);
                }
                object result = site.Target(site, _jsonModule, obj, _optionsHash, depth);
                return result as MutableString;
            }

            // the options for a State, made once per generate and only when an object needs them
            private Hash _optionsHash;

            // As the json gem counts it: each Array and Hash is a level, checked as it is entered.
            private void EnterLevel(int depth) {
                if (_options.MaxNesting > 0 && depth + 1 > _options.MaxNesting) {
                    throw new JsonNestingError(String.Format(
                        "nesting of {0} is too deep. Did you try to serialize objects with circular references?", depth));
                }
            }

            // json_call_as_json: the as_json Proc, called with the object and whether it is a key
            private object CallAsJson(object obj, bool isKey) {
                return _options.AsJson.Call(null, obj, ScriptingRuntimeHelpers.BooleanToObject(isKey));
            }

            // CLASS_OF(obj) as a GeneratorError message names it: its singleton class, if it has one
            private string/*!*/ ClassName(object obj) {
                var context = _toS.Context;
                return Protocols.ConvertToString(_toS, context.GetImmediateClassOf(obj)).ToString();
            }

            private bool IsFragment(object obj) {
                if (!(obj is RubyStruct)) {
                    return false;
                }
                if (_fragmentClass == null) {
                    object fragment;
                    var json = _jsonModule as RubyModule;
                    if (json == null || !json.TryGetConstant(null, "Fragment", out fragment) || !(fragment is RubyClass)) {
                        return false;
                    }
                    _fragmentClass = (RubyClass)fragment;
                }
                // RBASIC_CLASS: a Fragment with a singleton class (a to_json of its own) is not written as one
                return _toS.Context.GetImmediateClassOf(obj) == _fragmentClass;
            }

            private RubyClass _fragmentClass;

            // generate_json, as the gem's generator.c dispatches: what JSON has a form for is written as it is,
            // a JSON::Fragment is its json as it is, and anything else - a subclass of String, Hash or Array
            // too - is, under strict, what as_json makes of it (once) or a GeneratorError, and otherwise what
            // its own to_json answers.
            internal void WriteValue(object obj, int depth) {
                bool asJsonCalled = false;
              start:
                if (obj == null) {
                    Builder.Append("null");
                    return;
                }

                if (obj is bool) {
                    Builder.Append((bool)obj ? "true" : "false");
                    return;
                }

                if (obj is int || obj is BigInteger || obj is long) {
                    Builder.Append(obj.ToString());
                    return;
                }

                if (obj is double) {
                    double value = (double)obj;
                    if (Double.IsNaN(value) || Double.IsInfinity(value)) {
                        if (!_options.AllowNan) {
                            // generate_json_float: under strict, as_json may answer something else, written a level deeper
                            if (_options.Strict && _options.AsJson != null) {
                                object casted = CallAsJson(obj, false);
                                if (!ReferenceEquals(casted, obj)) {
                                    EnterLevel(depth);
                                    WriteValue(casted, depth + 1);
                                    return;
                                }
                            }
                            throw new JsonGeneratorError(String.Format("{0} not allowed in JSON", FloatToRubyString(value)));
                        }
                        Builder.Append(FloatToRubyString(value));
                        return;
                    }
                    AppendFloat(Builder, value);
                    return;
                }

                var str = obj as MutableString;
                if (str != null && str.GetType() == typeof(MutableString)) {
                    if (!asJsonCalled && !IsJsonString(str)) {
                        // ensure_valid_encoding: under strict, as_json may answer a String that is valid, or something
                        // else, for a String JSON cannot take as it is - one not valid, or in an encoding to transcode
                        object coerced = CoerceInvalidString(str, false);
                        asJsonCalled = true;
                        if (coerced != null) {
                            obj = coerced;
                            goto start;
                        }
                    }
                    string content;
                    if (TryStringContent(str, out content)) {
                        WriteString(content);
                        return;
                    }
                    throw MalformedString();
                }

                // a Symbol is not one of the classes the json gem writes directly: under strict it is its name,
                // otherwise json/add/symbol gives it a to_json of its own, and the generic one writes its name
                var symbol = obj as RubySymbol;
                if (symbol != null) {
                    if (_options.Strict) {
                        WriteString(symbol.ToString());
                        return;
                    }
                    MutableString ownSymbol = TryOwnToJson(obj, depth);
                    if (ownSymbol != null) {
                        Builder.Append(StringContent(ownSymbol));
                    } else {
                        WriteString(symbol.ToString());
                    }
                    return;
                }

                var hash = obj as Hash;
                if (hash != null && hash.GetType() == typeof(Hash)) {
                    WriteHash(hash, depth);
                    return;
                }

                var list = obj as IList<object>;
                if (list != null && list.GetType() == typeof(RubyArray)) {
                    WriteArray(list, depth);
                    return;
                }

                // generate_json_fragment: a JSON::Fragment (not a subclass) is its json, which must be a String
                if (IsFragment(obj)) {
                    object fragment = ((RubyStruct)obj)[0];
                    var fragmentString = fragment as MutableString;
                    if (fragmentString == null) {
                        throw RubyExceptions.CreateUnexpectedTypeError(_toS.Context, fragment, "String");
                    }
                    Builder.Append(StringContent(fragmentString));
                    return;
                }

                if (_options.Strict) {
                    if (_options.AsJson != null && !asJsonCalled) {
                        obj = CallAsJson(obj, false);
                        asJsonCalled = true;
                        goto start;
                    }
                    throw new JsonGeneratorError(ClassName(obj) + " not allowed in JSON");
                }

                MutableString own = TryOwnToJson(obj, depth);
                if (own != null) {
                    Builder.Append(StringContent(own));
                    return;
                }

                // a subclass of the core classes without a to_json of its own is written as they are
                if (str != null) {
                    WriteString(StringContent(str));
                } else if (hash != null) {
                    WriteHash(hash, depth);
                } else if (list != null) {
                    WriteArray(list, depth);
                } else {
                    // anything else is its to_s as a JSON string, as Object#to_json is in the json gem
                    WriteString(StringContent(Protocols.ConvertToString(_toS, obj)));
                }
            }

            /// <summary>
            /// ensure_valid_encoding's as_json: under strict with an as_json, what it answers for a String that is
            /// not valid UTF-8, when that is not the String itself - a String must then be valid, and anything but a
            /// String is refused as a key. Null when there is nothing to call or it answered the String.
            /// </summary>
            private object CoerceInvalidString(MutableString/*!*/ str, bool isKey) {
                if (!_options.Strict || _options.AsJson == null) {
                    return null;
                }
                object coerced = CallAsJson(str, false);
                if (ReferenceEquals(coerced, str)) {
                    return null;
                }
                var coercedString = coerced as MutableString;
                if (coercedString != null) {
                    if (!IsJsonString(coercedString)) {
                        throw MalformedString();
                    }
                } else if (isKey) {
                    throw new JsonGeneratorError(ClassName(coerced) + " not allowed as object key in JSON");
                }
                return coerced;
            }

            private void WriteHash(Hash/*!*/ hash, int depth) {
                EnterLevel(depth);
                Builder.Append('{');
                bool first = true;
                // json_object_i: the kind of the first key (1 a String, 2 a Symbol, 3 anything else); a String or Symbol key
                // of the other kind is json_inspect_hash_with_mixed_keys - JSON.on_mixed_keys_hash, once for the Hash,
                // which raises or warns when two keys say the same name, unless allow_duplicate_key is true
                int firstKeyKind = 0;
                bool mixedKeys = false;
                foreach (var entry in hash) {
                    if (!first) {
                        Builder.Append(',');
                    }
                    first = false;
                    NewLine(_options.ObjectNl, depth + 1);

                    object key = CustomStringDictionary.ObjToNull(entry.Key);
                    int keyKind = key is MutableString ? 1 : key is RubySymbol ? 2 : 3;
                    if (firstKeyKind == 0) {
                        firstKeyKind = keyKind;
                    } else if (keyKind != 3 && keyKind != firstKeyKind && !mixedKeys) {
                        mixedKeys = true;
                        if (_options.OnDuplicateKey != DuplicateKeyAction.Ignore) {
                            var site = _mixedKeys.GetCallSite("__send__", 3);
                            site.Target(site, _jsonModule, _toS.Context.CreateAsciiSymbol("on_mixed_keys_hash"), hash,
                                ScriptingRuntimeHelpers.BooleanToObject(_options.OnDuplicateKey == DuplicateKeyAction.Raise));
                        }
                    }
                    WriteKey(key);

                    Builder.Append(_options.SpaceBefore);
                    Builder.Append(':');
                    Builder.Append(_options.Space);
                    WriteValue(entry.Value, depth + 1);
                }
                if (!first) {
                    NewLine(_options.ObjectNl, depth);
                }
                Builder.Append('}');
            }

            // json_object_i's key: JSON object keys are strings - a String or Symbol as it is; anything else under
            // strict what as_json makes of it (once), called as a key, or a GeneratorError; and otherwise its to_s:
            // nil is "" (the Hash keeps it as a sentinel object, whose CLR ToString was "System.Object"), 1.5 "1.5"
            private void WriteKey(object key) {
                bool asJsonCalled = false;
              start:
                var keyString = key as MutableString;
                if (keyString != null && keyString.GetType() != typeof(MutableString)) {
                    keyString = StringSubclassKey(keyString);
                }
                if (keyString != null) {
                    if (!asJsonCalled && !IsJsonString(keyString)) {
                        object coerced = CoerceInvalidString(keyString, true);
                        if (coerced != null) {
                            // a valid String, as CoerceInvalidString has seen
                            WriteString(StringContent((MutableString)coerced));
                            return;
                        }
                    }
                    string content;
                    if (TryStringContent(keyString, out content)) {
                        WriteString(content);
                        return;
                    }
                    throw MalformedString();
                }
                var keySymbol = key as RubySymbol;
                if (keySymbol != null) {
                    WriteString(keySymbol.ToString());
                    return;
                }
                if (_options.Strict) {
                    if (_options.AsJson != null && !asJsonCalled) {
                        key = CallAsJson(key, true);
                        asJsonCalled = true;
                        goto start;
                    }
                    throw new JsonGeneratorError(ClassName(key) + " not allowed as object key in JSON");
                }
                if (key == null) {
                    WriteString("");
                } else {
                    WriteString(StringContent(Protocols.ConvertToString(_toS, key)));
                }
            }

            // convert_string_subclass: a key of a String subclass is what its to_s answers, which must be a String
            private MutableString/*!*/ StringSubclassKey(MutableString/*!*/ key) {
                var site = _keyToS.GetCallSite("to_s");
                object converted = site.Target(site, key);
                var result = converted as MutableString;
                if (result == null) {
                    string className = _toS.Context.GetClassName(key);
                    throw RubyExceptions.CreateTypeError(String.Format("can't convert {0} to String ({0}#to_s gives {1})",
                        className, _toS.Context.GetClassName(converted)));
                }
                return result;
            }

            private void WriteArray(IList<object>/*!*/ list, int depth) {
                EnterLevel(depth);
                Builder.Append('[');
                for (int i = 0; i < list.Count; i++) {
                    if (i > 0) {
                        Builder.Append(',');
                    }
                    NewLine(_options.ArrayNl, depth + 1);
                    WriteValue(list[i], depth + 1);
                }
                if (list.Count > 0) {
                    NewLine(_options.ArrayNl, depth);
                }
                Builder.Append(']');
            }

            private void NewLine(string/*!*/ newLine, int depth) {
                string indent = _options.Indent;
                if (newLine.Length == 0 && indent.Length == 0) {
                    return;
                }
                Builder.Append(newLine);
                for (int i = 0; i < depth; i++) {
                    Builder.Append(indent);
                }
            }

            private void WriteString(string/*!*/ value) {
                Builder.Append('"');
                foreach (char c in value) {
                    switch (c) {
                        case '"': Builder.Append("\\\""); break;
                        case '\\': Builder.Append("\\\\"); break;
                        case '\n': Builder.Append("\\n"); break;
                        case '\r': Builder.Append("\\r"); break;
                        case '\t': Builder.Append("\\t"); break;
                        case '\b': Builder.Append("\\b"); break;
                        case '\f': Builder.Append("\\f"); break;
                        case '/':
                            Builder.Append(_options.ScriptSafe ? "\\/" : "/");
                            break;
                        default:
                            // ascii_only escapes every non-ASCII character (a pair as its two halves),
                            // script_safe the two line terminators JavaScript does not allow in a string
                            if (c < 0x20 || (_options.AsciiOnly && c >= 0x80) ||
                                (_options.ScriptSafe && (c == '\u2028' || c == '\u2029'))) {
                                Builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            } else {
                                Builder.Append(c);
                            }
                            break;
                    }
                }
                Builder.Append('"');
            }
        }

        /// <summary>
        /// The characters of a String as JSON writes them, which is UTF-8. A string whose bytes are not
        /// valid UTF-8 is a GeneratorError, as in the json gem - a binary "\xFF" used to come out as "ÿ",
        /// its byte read as Latin-1. A string in another encoding is written as its characters.
        /// </summary>
        private static string/*!*/ StringContent(MutableString/*!*/ str) {
            string content;
            if (!TryStringContent(str, out content)) {
                throw MalformedString();
            }
            return content;
        }

        private static bool TryStringContent(MutableString/*!*/ str, out string content) {
            var encoding = str.Encoding;
            if ((encoding == RubyEncoding.Binary || encoding == RubyEncoding.UTF8 || encoding == RubyEncoding.Ascii) && !str.IsAscii()) {
                byte[] bytes = str.ToByteArray();
                try {
                    content = new UTF8Encoding(false, true).GetString(bytes);
                    return true;
                } catch (DecoderFallbackException) {
                    content = null;
                    return false;
                }
            }
            if (str.ContainsInvalidCharacters()) {
                content = null;
                return false;
            }
            content = str.ConvertToString();
            return true;
        }

        // valid_json_string_p: ASCII only, or valid in UTF-8 (or US-ASCII) - a String JSON takes as it is, without
        // transcoding, so strict's as_json is not asked about it
        private static bool IsJsonString(MutableString/*!*/ str) {
            if (str.IsAscii()) {
                return true;
            }
            var encoding = str.Encoding;
            return (encoding == RubyEncoding.UTF8 || encoding == RubyEncoding.Ascii) && !str.ContainsInvalidCharacters();
        }

        private static Exception/*!*/ MalformedString() {
            return new JsonGeneratorError("source sequence is illegal/malformed utf-8");
        }

        private static string/*!*/ FloatToRubyString(double value) {
            return Double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity";
        }

        /// <summary>
        /// A Float the way the json gem (2.10 and later, its fpconv_dtoa) writes it: the shortest digits
        /// that read back as the same Float, as digits x 10**K. With E the exponent of the leading digit,
        /// a whole number is written out with ".0" while E is below 15 (100.0, 123456789012345.0) and in
        /// exponent form from there (1e+15); a number with a fraction is written out while K is above -7
        /// or E is within 10 of zero (0.0000001, 0.000123456789) and in exponent form otherwise (1e-10).
        /// The exponent form has no ".0" and no padding: 1e+20, 1.5e-16, 5e-324.
        /// </summary>
        internal static void AppendFloat(StringBuilder/*!*/ builder, double value) {
            if (value == 0) {
                builder.Append(Double.IsNegative(value) ? "-0.0" : "0.0");
                return;
            }
            if (value < 0) {
                builder.Append('-');
                value = -value;
            }

            // .NET's "R" is the shortest round-tripping representation; take its digits and exponent
            string r = value.ToString("R", CultureInfo.InvariantCulture);
            int exponent = 0;
            int e = r.IndexOfAny(new[] { 'E', 'e' });
            string mantissa = r;
            if (e >= 0) {
                exponent = Int32.Parse(r.Substring(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                mantissa = r.Substring(0, e);
            }
            int dot = mantissa.IndexOf('.');
            string whole = dot < 0 ? mantissa : mantissa.Substring(0, dot);
            string all = dot < 0 ? mantissa : whole + mantissa.Substring(dot + 1);
            string digits = all.TrimStart('0');
            int pointPosition = whole.Length + exponent - (all.Length - digits.Length);
            digits = digits.TrimEnd('0');
            int nd = digits.Length;
            int k = pointPosition - nd;                  // value = digits * 10**k
            int leading = k + nd - 1;                    // exponent of the leading digit

            if (k >= 0 && Math.Abs(leading) < 15) {
                builder.Append(digits).Append('0', k).Append(".0");
            } else if (k < 0 && (k > -7 || Math.Abs(leading) < 10)) {
                if (pointPosition > 0) {
                    builder.Append(digits, 0, pointPosition).Append('.').Append(digits, pointPosition, nd - pointPosition);
                } else {
                    builder.Append("0.").Append('0', -pointPosition).Append(digits);
                }
            } else {
                builder.Append(digits[0]);
                if (nd > 1) {
                    builder.Append('.').Append(digits, 1, nd - 1);
                }
                builder.Append('e').Append(leading < 0 ? '-' : '+').Append(Math.Abs(leading).ToString(CultureInfo.InvariantCulture));
            }
        }

        #endregion

        #region JSON::Ext

        // json/ext.rb defines JSON::Ext::Parser in Ruby and json/ext/parser (C) adds its singleton parse
        // and JSON::Ext::ParserConfig. The C halves are C# rather than Ruby so that a parse they start is
        // one frame deep, as a C function's is: JSON.deprecation_warning counts frames from its caller,
        // and a duplicate key's warning names the line the gem's names.
        [RubyModule("Ext")]
        public static class JsonExtOps {

            // JSON::Ext::Parser.parse, cParser_m_parse: ParserConfig.new(opts).parse(source), but the source's
            // encoding is converted twice, as JSON.parse does; the source is made a String before the options
            // are checked. JSON::Ext::Parser is a Ruby class (json.rb): json.rb makes this its singleton method
            // and removes the module. A module named Parser, so that a backtrace names the frame Parser#parse.
            [RubyModule("ParserMethods")]
            public static class ParserMethodsOps {
                [RubyModule("Parser")]
                public static class ParserOps {
                    [RubyMethod("parse")]
                    [RubyFrameLabel("JSON::Ext::Parser.parse")]
                    public static object Parse(DecimalHookStorage/*!*/ decimalHook, DeprecationWarningStorage/*!*/ deprecationWarning,
                        BinaryOpStorage/*!*/ encodeStorage, ConversionStorage<MutableString>/*!*/ toStr, ConversionStorage<IntegerValue>/*!*/ integerCast,
                        object self, [DefaultProtocol, NotNull]MutableString/*!*/ source, object options) {

                        // convert_encoding(StringValue(source)) comes before parser_config_init, so an encode that raises is
                        // the error before options that are not a Hash; cParser_parse converts once more
                        source = ConvertEncoding(encodeStorage, toStr, source);
                        return ParserConfig.Parse(decimalHook, deprecationWarning, encodeStorage, toStr, integerCast,
                            source, ParserConfig.CheckOptions(decimalHook.Context, options), 1);
                    }
                }
            }

            /// <summary>
            /// The options of a parse, read when it is made: a C struct upstream, the options Hash here. As
            /// upstream's, it takes the grammar's options and not the ones JSON.parse handles itself
            /// (object_class, array_class, create_additions).
            /// </summary>
            [RubyClass("ParserConfig")]
            public sealed class ParserConfig : RubyObject {
                private Hash _options;

                public ParserConfig(RubyClass/*!*/ rubyClass) : base(rubyClass) {
                }

                protected override RubyObject/*!*/ CreateInstance() {
                    return new ParserConfig(ImmediateClass.NominalClass);
                }

                // parser_config_init: Check_Type(opts, T_HASH), nil for none
                internal static Hash CheckOptions(RubyContext/*!*/ context, object options) {
                    if (options != null && !(options is Hash)) {
                        throw RubyExceptions.CreateUnexpectedTypeError(context, options, "Hash");
                    }
                    return (Hash)options;
                }

                [RubyConstructor]
                public static ParserConfig/*!*/ Create(ConversionStorage<IntegerValue>/*!*/ integerCast, RubyClass/*!*/ self, object options) {
                    var result = new ParserConfig(self);
                    Initialize(integerCast, result, options);
                    return result;
                }

                // The options are read when the config is made, so a max_nesting that is no Integer raises here.
                [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
                public static void Initialize(ConversionStorage<IntegerValue>/*!*/ integerCast, ParserConfig/*!*/ self, object options) {
                    // rb_check_frozen first: a frozen config (a Coder's) keeps its options, whatever the new ones are
                    if (self.IsFrozen) {
                        throw RubyExceptions.CreateObjectFrozenError(self.ImmediateClass.Context, self);
                    }
                    var hash = CheckOptions(self.ImmediateClass.Context, options);
                    int? maxNesting = MaxNestingOption(integerCast, hash);
                    self._options = hash != null ? new Hash(hash) : null;
                    // parser_config_init keeps the int it made: a parse does not ask to_int again (0 is no limit)
                    if (maxNesting.HasValue) {
                        self._options[self.ImmediateClass.Context.CreateAsciiSymbol("max_nesting")] = maxNesting.Value;
                    }
                }

                // cParserConfig_parse: the source's encoding is converted once
                [RubyMethod("parse")]
                public static object Parse(DecimalHookStorage/*!*/ decimalHook, DeprecationWarningStorage/*!*/ deprecationWarning,
                    BinaryOpStorage/*!*/ encodeStorage, ConversionStorage<MutableString>/*!*/ toStr, ConversionStorage<IntegerValue>/*!*/ integerCast,
                    ParserConfig/*!*/ self, [DefaultProtocol, NotNull]MutableString/*!*/ source) {

                    return Parse(decimalHook, deprecationWarning, encodeStorage, toStr, integerCast, source, self._options, 1);
                }

                internal static object Parse(DecimalHookStorage/*!*/ decimalHook, DeprecationWarningStorage/*!*/ deprecationWarning,
                    BinaryOpStorage/*!*/ encodeStorage, ConversionStorage<MutableString>/*!*/ toStr, ConversionStorage<IntegerValue>/*!*/ integerCast,
                    MutableString/*!*/ source, Hash options, int conversions) {

                    var context = decimalHook.Context;
                    object json;
                    context.ObjectClass.TryGetConstant(null, "JSON", out json);
                    return JsonModule.Parse(decimalHook, deprecationWarning, encodeStorage, toStr, integerCast, json, source, options, conversions);
                }
            }
        }

        #endregion

        #region parse

        /// <summary>
        /// JSON.parse's parse (json.rb) when create_additions is false: JSON::Parser.parse's, and object_class
        /// and array_class done as ParserOptions.prepare's procs do them - a completed object made into
        /// object_class.new by []=, an Array into array_class.new by &lt;&lt;, before on_load sees it - but here,
        /// so that keys and scalars, which those procs pass on as they are, are not each a call of a Ruby
        /// lambda (a large document with an object_class parsed a seventh slower that way).
        /// </summary>
        // also JSON.parse and JSON.load for a program that loads the library without json.rb, which defines both
        [RubyMethod("parse", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("load", RubyMethodAttributes.PublicSingleton)]
        [RubyMethod("__ir_parse__", RubyMethodAttributes.PrivateSingleton)]
        [RubyFrameLabel("JSON::Ext::Parser.parse")]
        public static object Parse(DecimalHookStorage/*!*/ decimalHook, DeprecationWarningStorage/*!*/ deprecationWarning,
            BinaryOpStorage/*!*/ encodeStorage, ConversionStorage<MutableString>/*!*/ toStr, ConversionStorage<IntegerValue>/*!*/ integerCast,
            UnaryOpStorage/*!*/ newStorage, IndexSetStorage/*!*/ indexSet, BinaryOpStorage/*!*/ appendStorage,
            AdditionStorage/*!*/ additionStorage, UnaryOpStorage/*!*/ createIdStorage,
            object self, [DefaultProtocol, NotNull]MutableString/*!*/ source, [DefaultParameterValue(null)]Hash options) {

            var context = decimalHook.Context;
            Func<object, object> objectClassHook = null, arrayClassHook = null, additionsHook = null;

            // create_additions (anything but false, nil included), when json.rb has seen there is no object_class or
            // match_string: create_additions_proc's work on an object, JSON.__ir_create_addition__ in json.rb, done
            // for each completed object that names a class under JSON.create_id (read once for the parse, where the
            // proc reads it for each object), before object_class and array_class
            object createAdditions;
            if (options != null && options.TryGetValue(context.CreateAsciiSymbol("create_additions"), out createAdditions) &&
                !(createAdditions is bool && !(bool)createAdditions)) {
                var createIdSite = createIdStorage.GetCallSite("create_id");
                object createId = createIdSite.Target(createIdSite, self);
                var site = additionStorage.GetCallSite("__ir_create_addition__", 2);
                additionsHook = value => {
                    object classPath;
                    if (((Hash)value).TryGetValue(CustomStringDictionary.NullToObj(createId), out classPath) && classPath != null) {
                        return site.Target(site, self, value, createAdditions);
                    }
                    return value;
                };
            }

            object objectClass, arrayClass;
            if (options != null && options.TryGetValue(context.CreateAsciiSymbol("object_class"), out objectClass) && RubyOps.IsTrue(objectClass)) {
                var newSite = newStorage.GetCallSite("new");
                var setSite = indexSet.GetCallSite("[]=", 2);
                objectClassHook = value => {
                    object result = newSite.Target(newSite, objectClass);
                    foreach (var entry in (Hash)value) {
                        setSite.Target(setSite, result, CustomStringDictionary.ObjToNull(entry.Key), entry.Value);
                    }
                    return result;
                };
            }
            if (options != null && options.TryGetValue(context.CreateAsciiSymbol("array_class"), out arrayClass) && RubyOps.IsTrue(arrayClass)) {
                var newSite = newStorage.GetCallSite("new");
                var appendSite = appendStorage.GetCallSite("<<");
                arrayClassHook = value => {
                    object result = newSite.Target(newSite, arrayClass);
                    foreach (var item in (RubyArray)value) {
                        appendSite.Target(appendSite, result, item);
                    }
                    return result;
                };
            }
            return Parse(decimalHook, deprecationWarning, encodeStorage, toStr, integerCast, self, source, options, 2,
                objectClassHook, arrayClassHook, additionsHook);
        }

        /// <summary>The call site of JSON.__ir_create_addition__(object, create_additions), in json.rb.</summary>
        public sealed class AdditionStorage : CallSiteStorage<Func<CallSite, object, object, object, object>> {
            public AdditionStorage(RubyContext/*!*/ context) : base(context) { }
        }

        /// <summary>The call site of object[key] = value, for object_class.</summary>
        public sealed class IndexSetStorage : CallSiteStorage<Func<CallSite, object, object, object, object>> {
            public IndexSetStorage(RubyContext/*!*/ context) : base(context) { }
        }

        /// <summary>
        /// A parse of <paramref name="source"/>, its encoding converted <paramref name="conversions"/>
        /// times, and JSON.deprecation_warning called on <paramref name="self"/>, the JSON module.
        /// </summary>
        internal static object Parse(DecimalHookStorage/*!*/ decimalHook, DeprecationWarningStorage/*!*/ deprecationWarning,
            BinaryOpStorage/*!*/ encodeStorage, ConversionStorage<MutableString>/*!*/ toStr, ConversionStorage<IntegerValue>/*!*/ integerCast,
            object self, MutableString/*!*/ source, Hash options, int conversions,
            Func<object, object> objectClassHook = null, Func<object, object> arrayClassHook = null,
            Func<object, object> additionsHook = null) {

            var context = decimalHook.Context;
            // cParser_m_parse: convert_encoding, parser_config_init (max_nesting's TypeError or RangeError), then
            // cParser_parse's convert_encoding - so the options are read before the last conversion
            for (; conversions > 1; conversions--) {
                source = ConvertEncoding(encodeStorage, toStr, source);
            }
            int? maxNesting = MaxNestingOption(integerCast, options);
            var bytes = SourceBytes(encodeStorage, toStr, source, conversions);
            var parser = new JsonParser(bytes, context);
            parser.SymbolizeNames = TruthyOption(context, options, "symbolize_names");
            parser.AllowControlCharacters = TruthyOption(context, options, "allow_control_characters");
            parser.AllowNan = TruthyOption(context, options, "allow_nan");
            parser.AllowTrailingComma = TruthyOption(context, options, "allow_trailing_comma");
            parser.Freeze = TruthyOption(context, options, "freeze");
            parser.ObjectClassHook = objectClassHook;
            parser.ArrayClassHook = arrayClassHook;
            parser.AdditionsHook = additionsHook;

            // on_load: a Proc, called with each value as it is completed (anything else crashes the gem's parser)
            object onLoad;
            if (options != null && options.TryGetValue(context.CreateAsciiSymbol("on_load"), out onLoad) && RubyOps.IsTrue(onLoad)) {
                parser.OnLoad = onLoad as Proc;
                if (parser.OnLoad == null) {
                    throw RubyExceptions.CreateUnexpectedTypeError(context, onLoad, "Proc");
                }
            }

            // allow_duplicate_key: false raises for an object that names a key twice, true keeps the last value,
            // and without the option the last value is kept with a warning, JSON.deprecation_warning's
            object allowDuplicateKey;
            if (options != null && options.TryGetValue(context.CreateAsciiSymbol("allow_duplicate_key"), out allowDuplicateKey)) {
                parser.OnDuplicateKey = RubyOps.IsTrue(allowDuplicateKey) ? DuplicateKeyAction.Ignore : DuplicateKeyAction.Raise;
            } else {
                // json.rb defines JSON.deprecation_warning, as the gem's json/common.rb does, which its parser.so always
                // loads; the library loaded without json.rb (load_assembly) has nothing to warn with, so the parse goes on
                if (context.GetImmediateClassOf(self).ResolveMethod("deprecation_warning", VisibilityContext.AllVisible).Found) {
                    var site = deprecationWarning.GetCallSite("deprecation_warning", 1);
                    parser.DeprecationWarning = message => {
                        if (context.GetImmediateClassOf(self).ResolveMethod("deprecation_warning", VisibilityContext.AllVisible).Found) {
                            site.Target(site, self, MutableString.Create(message, RubyEncoding.UTF8));
                        }
                    };
                }
            }

            if (maxNesting.HasValue) {
                parser.MaxNesting = maxNesting.Value;
            }

            // decimal_class: each Float literal goes to JSON.__ir_decimal__(decimal_class, its text) instead
            object decimalClass;
            if (options != null && options.TryGetValue(context.CreateAsciiSymbol("decimal_class"), out decimalClass) && decimalClass != null) {
                var site = decimalHook.GetCallSite("__ir_decimal__", 2);
                parser.DecimalClass = text => site.Target(site, self, decimalClass, MutableString.CreateAscii(text));
            }

            return parser.Parse();
        }

        /// <summary>
        /// max_nesting, as parser_config_init reads it: RTEST(val) ? FIX2INT(val) : 0 - so nil and false
        /// mean no limit, an Integer, a Float or anything with to_int is converted as NUM2INT converts it
        /// (NumericRounding.GetNDigits: a TypeError for a String or true, a RangeError past a long and
        /// then past an int), and null when it is not given.
        /// Anything but an Integer, nil or false was taken for the default 100, a TypeError's 'x' included.
        /// </summary>
        internal static int? MaxNestingOption(ConversionStorage<IntegerValue>/*!*/ integerCast, Hash options) {
            object value;
            if (options == null || !options.TryGetValue(integerCast.Context.CreateAsciiSymbol("max_nesting"), out value)) {
                return null;
            }
            return RubyOps.IsTrue(value) ? NumericRounding.GetNDigits(integerCast, value) : 0;
        }

        /// <summary>
        /// The document as the parser reads it, UTF-8 bytes: the json gem's convert_encoding. A UTF-8
        /// String is read as it is, valid or not. So is a BINARY one - that is what Net::HTTP hands
        /// over for a response body, and its bytes used to be taken for Latin-1, so "Zürich" came out
        /// of a parsed API response as "ZÃ¼rich". A String in any other encoding is converted with
        /// String#encode, which raises for bytes its encoding does not have: "\xFF" tagged US-ASCII
        /// is an Encoding::InvalidByteSequenceError, where it used to be parsed. What #encode answers is
        /// made a String with to_str, as the gem's StringValue does: an encode that answers something
        /// else is a TypeError, not an InvalidCastException. The gem converts twice - Parser.parse
        /// (cParser_m_parse) does, and cParser_parse does again - so a String that is still not UTF-8
        /// after the first, which an encode of the source's own can answer, is converted once more.
        /// </summary>
        private static byte[]/*!*/ SourceBytes(BinaryOpStorage/*!*/ encodeStorage, ConversionStorage<MutableString>/*!*/ toStr,
            MutableString/*!*/ source, int conversions) {
            for (int i = 0; i < conversions; i++) {
                source = ConvertEncoding(encodeStorage, toStr, source);
            }
            return source.ToByteArray();
        }

        // convert_encoding, and StringValue on what it answers
        private static MutableString/*!*/ ConvertEncoding(BinaryOpStorage/*!*/ encodeStorage, ConversionStorage<MutableString>/*!*/ toStr,
            MutableString/*!*/ source) {
            var encoding = source.Encoding;
            if (encoding == RubyEncoding.UTF8 || encoding == RubyEncoding.Binary) {
                return source;
            }
            var site = encodeStorage.GetCallSite("encode");
            return Protocols.CastToString(toStr, site.Target(site, source, RubyEncoding.UTF8));
        }

        /// <summary>The call site of JSON.__ir_decimal__(decimal_class, text), in json.rb.</summary>
        public sealed class DecimalHookStorage : CallSiteStorage<Func<CallSite, object, object, object, object>> {
            public DecimalHookStorage(RubyContext/*!*/ context) : base(context) { }
        }

        /// <summary>The call site of JSON.deprecation_warning(message), in json.rb.</summary>
        public sealed class DeprecationWarningStorage : CallSiteStorage<Func<CallSite, object, object, object>> {
            public DeprecationWarningStorage(RubyContext/*!*/ context) : base(context) { }
        }

        /// <summary>
        /// One keyword of the options Hash JSON.parse takes.  Only the options this parser
        /// can honour are read: symbolize_names, allow_control_characters, and allow_comments, which needs no flag
        /// because this parser has always skipped comments.  An option it does not know is
        /// ignored rather than rejected, the way the json gem ignores unknown keys.
        /// </summary>
        private static bool TruthyOption(RubyContext/*!*/ context, Hash options, string/*!*/ name) {
            if (options == null) {
                return false;
            }
            object value;
            if (!options.TryGetValue(context.CreateSymbol(name, RubyEncoding.UTF8), out value)) {
                return false;
            }
            return RubyOps.IsTrue(value);
        }

        #endregion
    }

    /// <summary>enum duplicate_key_action: what JSON.parse does with an object that names a key twice.</summary>
    internal enum DuplicateKeyAction {
        Deprecated,
        Ignore,
        Raise,
    }

    #region exception types

    public class JsonError : SystemException {
        public JsonError(string message) : base(message) { }
        public JsonError() : this("JSON error") { }
    }

    public class JsonParserError : JsonError {
        public JsonParserError(string message) : base(message) { }
        public JsonParserError() : this("parser error") { }
    }

    public class JsonNestingError : JsonParserError {
        public JsonNestingError(string message) : base(message) { }
        public JsonNestingError() : this("nesting error") { }
    }

    public class JsonGeneratorError : JsonError {
        public JsonGeneratorError(string message) : base(message) { }
        public JsonGeneratorError() : this("generator error") { }
    }

    #endregion

    /// <summary>
    /// The json gem's parser (ext/json/ext/parser/parser.c of json 2.18.3, the one CRuby 4.0 ships), ported
    /// function by function: it reads the document's UTF-8 bytes and produces IronRuby values directly
    /// (Hash, RubyArray, MutableString, int/long/BigInteger, double, bool, null). What it takes, what
    /// it rejects and the message, line and column of each JSON::ParserError are the gem's, down to its
    /// oddities - positions are counted in bytes and from the gem's own cursor, and the fragment an
    /// error quotes loses a multibyte character at its end. They were this parser's own: it read
    /// "01", "1.", ".5" and "+1" as numbers and a lone "\uD800" as a character, and said
    /// "unexpected token at 'x'" where the gem says "unexpected character: 'x' at line 1 column 2".
    /// </summary>
    internal sealed class JsonParser {
        private readonly byte[]/*!*/ _source;
        private readonly int _end;
        private readonly RubyContext/*!*/ _context;
        private int _cursor;
        private int _currentNesting;

        // How far WarningPosition has counted newlines, for the next warning: an array of many objects
        // that each name a key twice would otherwise walk back over the document once for each.
        private int _positionCursor = -1;
        private int _positionNewlines;
        private int _positionLastNewline = -1;

        // string_scan_table: what ends a run of plain string content - the quote, a backslash, a control character
        private static readonly SearchValues<byte> StringStops = SearchValues.Create(StringStopBytes());

        private static byte[]/*!*/ StringStopBytes() {
            var stops = new byte[34];
            for (int i = 0; i < 32; i++) {
                stops[i] = (byte)i;
            }
            stops[32] = (byte)'"';
            stops[33] = (byte)'\\';
            return stops;
        }

        /// <summary>
        /// JSON.parse(source, symbolize_names: true) answers Symbol keys.
        /// </summary>
        internal bool SymbolizeNames { get; set; }

        /// <summary>
        /// JSON.parse(source, allow_control_characters: true) takes a raw newline, tab, ... inside
        /// a string as it is.
        /// </summary>
        internal bool AllowControlCharacters { get; set; }

        /// <summary>allow_nan: NaN, Infinity and -Infinity are read as Floats.</summary>
        internal bool AllowNan { get; set; }

        /// <summary>allow_trailing_comma: a comma may follow the last element of an Array or object.</summary>
        internal bool AllowTrailingComma { get; set; }

        /// <summary>
        /// allow_duplicate_key: false - an object that names a key twice is a JSON::ParserError, raised
        /// when the object closes (so an error in a later member's value is reported first) at the
        /// object's opening brace, as json_decode_object raises it. true keeps the last value. Without
        /// the option (Deprecated) the last value is kept and <see cref="DeprecationWarning"/> is told,
        /// with the same position; the warning was missing.
        /// </summary>
        internal DuplicateKeyAction OnDuplicateKey { get; set; }

        /// <summary>
        /// JSON.deprecation_warning, for a duplicate key when allow_duplicate_key is not given; null when
        /// the JSON module has no such method (the library loaded without json.rb), so that no message or
        /// position is worked out for nothing.
        /// </summary>
        internal Action<string> DeprecationWarning { get; set; }

        /// <summary>
        /// max_nesting, counted as the json gem's parser counts it - an Array or object is a level once it
        /// has something in it, so a hundred-and-first empty one is still within 100; 0 for no limit. It
        /// was a fixed 100, whatever the option said.
        /// </summary>
        internal int MaxNesting { get; set; } = 100;

        /// <summary>decimal_class: what a Float literal's text is made into, instead of a Float.</summary>
        internal Func<string, object> DecimalClass { get; set; }

        /// <summary>
        /// on_load: json_push_value's proc, called with every value as it is completed - a key before its
        /// value, an Array or object after what is in it, which is made of what the proc answered - and
        /// what it answers is the value. It was ignored.
        /// </summary>
        internal Proc OnLoad { get; set; }

        /// <summary>JSON.parse's object_class and array_class: what a completed object or Array is made into first.</summary>
        internal Func<object, object> ObjectClassHook { get; set; }
        internal Func<object, object> ArrayClassHook { get; set; }

        /// <summary>JSON.parse's create_additions: what a completed object is made into before anything else.</summary>
        internal Func<object, object> AdditionsHook { get; set; }

        /// <summary>
        /// freeze: each String value, Array and object is frozen as it is made, before on_load sees it; equal
        /// String values are one String, as keys are. It was a pass over the result after the parse, so on_load
        /// saw nothing frozen and what it answered was frozen too.
        /// </summary>
        internal bool Freeze { get; set; }

        // Keys are frozen, as Hash#[]= makes a String key, and one String per distinct key is shared by
        // every object of the document, as the json gem does. They were mutable: changing one in
        // place left its Hash unable to find it.
        private Dictionary<string, MutableString> _keys;

        // json_push_value, the on_load of ParserOptions.prepare's create_additions, then object_class and array_class procs first
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private object Push(object value) {
            if (AdditionsHook != null && value is Hash) {
                value = AdditionsHook(value);
            }
            if (ObjectClassHook != null && value is Hash) {
                value = ObjectClassHook(value);
            } else if (ArrayClassHook != null && value is RubyArray) {
                value = ArrayClassHook(value);
            }
            return OnLoad != null ? OnLoad.Call(null, value) : value;
        }

        // json_decode_array and json_decode_object under freeze
        private object FreezeContainer(object container) {
            if (Freeze) {
                _context.FreezeObject(container);
            }
            return container;
        }

        private MutableString/*!*/ KeyString(string/*!*/ name) {
            if (_keys == null) {
                _keys = new Dictionary<string, MutableString>();
            }
            MutableString key;
            if (!_keys.TryGetValue(name, out key)) {
                key = MutableString.Create(name, RubyEncoding.UTF8);
                key.Freeze();
                if (_keys.Count < 4096) {
                    _keys[name] = key;
                }
            }
            return key;
        }

        /// <param name="source">The document as UTF-8 bytes, valid or not.</param>
        internal JsonParser(byte[]/*!*/ source, RubyContext/*!*/ context) {
            _source = source;
            _end = source.Length;
            _context = context;
        }

        /// <summary>cParser_parse: one value, then nothing but whitespace and comments.</summary>
        internal object Parse() {
            object result = ParseAny();
            EatWhitespace();
            if (_cursor < _end) {
                throw Error("unexpected token at end of stream %s");
            }
            return result;
        }

        #region cursor, errors

        // peek: the byte at the cursor, 0 at the end - so a NUL in the document reads as its end
        private byte Peek() {
            return _cursor < _end ? _source[_cursor] : (byte)0;
        }

        // What the C reads at an address: past the last byte is the String's terminating NUL.
        private byte ByteAt(int index) {
            return index < _end ? _source[index] : (byte)0;
        }

        private bool Matches(int at, string/*!*/ word) {
            if (_end - at < word.Length) {
                return false;
            }
            for (int i = 0; i < word.Length; i++) {
                if (_source[at + i] != word[i]) {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// cursor_position. The column is the count of bytes from the cursor back to the line's start,
        /// the cursor's own included (0 when the cursor is on a newline); the line is the count of
        /// newlines up to the cursor, and 1 on the first two lines alike - json 2.18 does not count
        /// the newline that ends its walk back.
        /// </summary>
        private void CursorPosition(out int line, out int column) {
            int cursor = _cursor;
            column = 0;
            line = 1;

            while (cursor >= 0) {
                if (ByteAt(cursor--) == '\n') {
                    break;
                }
                column++;
            }

            while (cursor >= 0) {
                if (ByteAt(cursor--) == '\n') {
                    line++;
                }
            }
        }

        /// <summary>
        /// raise_parse_error: <paramref name="format"/> with its %s, if it has one, replaced by what is
        /// at the cursor, then " at line L column C".
        /// </summary>
        private Exception/*!*/ Error(string/*!*/ format) {
            int line, column;
            CursorPosition(out line, out column);

            string message = format;
            int at = format.IndexOf("%s", StringComparison.Ordinal);
            if (at >= 0) {
                message = format.Substring(0, at) + Fragment() + format.Substring(at + 2);
            }
            return NewError(message, line, column);
        }

        // parse_error_new, with " at line L column C" added to the message
        private Exception/*!*/ NewError(string/*!*/ message, int line, int column) {
            var error = new JsonParserError(
                message + " at line " + line.ToString(CultureInfo.InvariantCulture) + " column " + column.ToString(CultureInfo.InvariantCulture)
            );
            // parse_error_new: where in the document the parser stopped, JSON::ParserError#line and #column
            _context.SetInstanceVariable(error, "@line", ScriptingRuntimeHelpers.Int32ToObject(line));
            _context.SetInstanceVariable(error, "@column", ScriptingRuntimeHelpers.Int32ToObject(column));
            return error;
        }

        // raise_parse_error_at
        private Exception/*!*/ ErrorAt(string/*!*/ format, int at) {
            _cursor = at;
            return Error(format);
        }

        // raise_duplicate_key_error: "duplicate key " and the key's inspect, a Symbol's as its String's, at
        // the object's opening brace. The inspect is not a format: a key "%s" is not replaced by a fragment.
        private Exception/*!*/ DuplicateKeyError(object key, int objectStart) {
            _cursor = objectStart;
            int line, column;
            CursorPosition(out line, out column);
            return NewError("duplicate key " + InspectKey(key), line, column);
        }

        // emit_duplicate_key_warning: emit_parse_warning's message, the position of the object's opening
        // brace; the parse then goes on after the object.
        private void DuplicateKeyWarning(object key, int objectStart) {
            int line, column;
            WarningPosition(objectStart, out line, out column);
            DeprecationWarning(
                "detected duplicate key " + InspectKey(key) +
                " in JSON object. This will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true`" +
                " at line " + line.ToString(CultureInfo.InvariantCulture) + " column " + column.ToString(CultureInfo.InvariantCulture)
            );
        }

        // CursorPosition's line and column for a cursor at <paramref name="cursor"/>, counted on from where
        // the last call stopped (from the start again for a cursor before it: an outer object's warning
        // comes after its inner objects'). The column is the distance from the last newline at or before
        // the cursor, and the line the count of newlines up to the cursor, at least 1.
        private void WarningPosition(int cursor, out int line, out int column) {
            if (cursor < _positionCursor) {
                _positionCursor = -1;
                _positionNewlines = 0;
                _positionLastNewline = -1;
            }
            for (int i = _positionCursor + 1; i <= cursor; i++) {
                if (ByteAt(i) == '\n') {
                    _positionNewlines++;
                    _positionLastNewline = i;
                }
            }
            _positionCursor = cursor;
            column = cursor - _positionLastNewline;
            line = Math.Max(1, _positionNewlines);
        }

        // rb_inspect of json_find_duplicated_key's answer: a Symbol key is its String
        private string/*!*/ InspectKey(object key) {
            var symbol = key as RubySymbol;
            if (symbol != null) {
                return MutableStringOps.Inspect(_context, symbol.String).ToString();
            }
            // a key on_load made of something else is inspected as it is: duplicate key 7
            return _context.Inspect(key).ToString();
        }

        // hash[key] = value, remembering the first key that was already there. A key on_load made nil is the
        // Hash's nil (the sentinel it keeps for it), and so is the duplicate, which null would not tell from none.
        private static void AddMember(Hash/*!*/ hash, object key, object value, ref object duplicate) {
            key = CustomStringDictionary.NullToObj(key);
            int count = hash.Count;
            hash[key] = value;
            if (duplicate == null && hash.Count == count) {
                duplicate = key;
            }
        }

        private const int ErrorFragmentLength = 32;

        /// <summary>
        /// What an error message quotes: up to 32 bytes from the cursor, to the first whitespace or NUL,
        /// in quotes; EOF at the end of the document. The gem drops a multibyte character from the end
        /// of the quoted bytes, whole or cut ('ü' is quoted as ''), and when the cursor is on
        /// whitespace it prints the rest of the document unquoted.
        /// </summary>
        private string/*!*/ Fragment() {
            if (_cursor >= _end) {
                return "EOF";
            }

            int length = 0;
            while (length < ErrorFragmentLength) {
                byte ch = ByteAt(_cursor + length);
                if (ch == 0 || ch == '\n' || ch == ' ' || ch == '\t' || ch == '\r') {
                    break;
                }
                length++;
            }

            if (length == 0) {
                int nul = Array.IndexOf(_source, (byte)0, _cursor, _end - _cursor);
                return Text(_cursor, (nul < 0 ? _end : nul) - _cursor);
            }

            while (length > 0 && _source[_cursor + length - 1] >= 0x80 && _source[_cursor + length - 1] < 0xC0) { // continuation byte
                length--;
            }
            if (length > 0 && _source[_cursor + length - 1] >= 0xC0) { // multibyte character start
                length--;
            }
            return "'" + Text(_cursor, length) + "'";
        }

        // bytes of the document as message text; bytes that are not UTF-8 go the way MutableString takes them
        private string/*!*/ Text(int start, int length) {
            var span = new ReadOnlySpan<byte>(_source, start, length);
            if (Utf8.IsValid(span)) {
                return Encoding.UTF8.GetString(span);
            }
            return MutableString.CreateBinary(length, RubyEncoding.UTF8).Append(_source, start, length).ConvertToString();
        }

        #endregion

        #region whitespace, comments

        // json_eat_comments
        private void EatComments() {
            int start = _cursor;
            _cursor++;

            switch (Peek()) {
                case (byte)'/': {
                        int newline = Array.IndexOf(_source, (byte)'\n', _cursor, _end - _cursor);
                        _cursor = newline < 0 ? _end : newline + 1;
                        break;
                    }
                case (byte)'*': {
                        _cursor++;
                        while (true) {
                            int next = Array.IndexOf(_source, (byte)'*', _cursor, _end - _cursor);
                            if (next < 0) {
                                throw ErrorAt("unterminated comment, expected closing '*/'", start);
                            }
                            _cursor = next + 1;
                            if (Peek() == '/') {
                                _cursor++;
                                break;
                            }
                        }
                        break;
                    }
                default:
                    throw ErrorAt("unexpected token %s", start);
            }
        }

        // json_eat_whitespace
        private void EatWhitespace() {
            while (true) {
                switch (Peek()) {
                    case (byte)' ':
                    case (byte)'\n':
                    case (byte)'\t':
                    case (byte)'\r':
                        _cursor++;
                        break;
                    case (byte)'/':
                        EatComments();
                        break;
                    default:
                        return;
                }
            }
        }

        #endregion

        #region strings

        // string_scan: to the next quote, backslash or control character; false at the end of the document
        private bool StringScan() {
            if (_cursor >= _end) {
                return false;
            }
            int stop = new ReadOnlySpan<byte>(_source, _cursor, _end - _cursor).IndexOfAny(StringStops);
            if (stop < 0) {
                _cursor = _end;
                return false;
            }
            _cursor += stop;
            return true;
        }

        /// <summary>
        /// json_parse_string and json_parse_escaped_string: the content of the string at the cursor,
        /// as a range of the document when it has no escape and of a buffer of its own when it has.
        /// </summary>
        private void ParseString(out byte[]/*!*/ bytes, out int start, out int length) {
            _cursor++;
            int stringStart = _cursor;

            if (!StringScan()) {
                throw Error("unexpected end of input, expected closing \"");
            }

            if (_source[_cursor] == '"') {
                bytes = _source;
                start = stringStart;
                length = _cursor - stringStart;
                _cursor++;
                return;
            }

            do {
                switch (_source[_cursor]) {
                    case (byte)'"':
                        bytes = Unescape(stringStart, _cursor, out length);
                        start = 0;
                        _cursor++;
                        return;
                    case (byte)'\\':
                        _cursor++;
                        break;
                    default:
                        if (!AllowControlCharacters) {
                            throw Error("invalid ASCII control character in string: %s");
                        }
                        break;
                }
                _cursor++;
            } while (StringScan());

            throw Error("unexpected end of input, expected closing \"");
        }

        private static int HexDigit(byte b) {
            if (b >= '0' && b <= '9') return b - '0';
            if (b >= 'a' && b <= 'f') return b - 'a' + 10;
            if (b >= 'A' && b <= 'F') return b - 'A' + 10;
            return -1;
        }

        // unescape_unicode: the four hex digits at p, which the string must have before it ends
        private uint UnescapeUnicode(int p, int stringEnd) {
            if (p > stringEnd - 4) {
                throw ErrorAt("incomplete unicode character escape sequence at %s", p - 2);
            }
            uint result = 0;
            for (int i = 0; i < 4; i++) {
                int digit = HexDigit(_source[p + i]);
                if (digit < 0) {
                    throw ErrorAt("incomplete unicode character escape sequence at %s", p - 2);
                }
                result = (result << 4) | (uint)digit;
            }
            return result;
        }

        // convert_UTF32_to_UTF8; half a surrogate pair is written as the three bytes its number makes
        private static int WriteUtf8(byte[]/*!*/ buffer, int at, uint ch) {
            if (ch <= 0x7F) {
                buffer[at] = (byte)ch;
                return 1;
            } else if (ch <= 0x07FF) {
                buffer[at] = (byte)((ch >> 6) | 0xC0);
                buffer[at + 1] = (byte)((ch & 0x3F) | 0x80);
                return 2;
            } else if (ch <= 0xFFFF) {
                buffer[at] = (byte)((ch >> 12) | 0xE0);
                buffer[at + 1] = (byte)(((ch >> 6) & 0x3F) | 0x80);
                buffer[at + 2] = (byte)((ch & 0x3F) | 0x80);
                return 3;
            } else {
                buffer[at] = (byte)((ch >> 18) | 0xF0);
                buffer[at + 1] = (byte)(((ch >> 12) & 0x3F) | 0x80);
                buffer[at + 2] = (byte)(((ch >> 6) & 0x3F) | 0x80);
                buffer[at + 3] = (byte)((ch & 0x3F) | 0x80);
                return 4;
            }
        }

        /// <summary>
        /// json_string_unescape: the content between <paramref name="str"/> and <paramref name="stringEnd"/>
        /// with its escapes resolved. An error is reported where the gem reports it: at the backslash,
        /// but for a surrogate pair that is not one, at the start of the text since the previous escape.
        /// </summary>
        private byte[]/*!*/ Unescape(int str, int stringEnd, out int length) {
            var buffer = new byte[stringEnd - str];
            int n = 0;
            int p = str, pe = str;

            while (pe < stringEnd) {
                int backslash = Array.IndexOf(_source, (byte)'\\', pe, stringEnd - pe);
                if (backslash < 0) {
                    break;
                }
                pe = backslash;
                if (pe > p) {
                    Buffer.BlockCopy(_source, p, buffer, n, pe - p);
                    n += pe - p;
                }

                byte escaped = _source[++pe];
                switch (escaped) {
                    case (byte)'"':
                    case (byte)'/':
                        p = pe; // nothing to unescape, just skip the backslash
                        break;
                    case (byte)'\\': buffer[n++] = (byte)'\\'; p = ++pe; break;
                    case (byte)'n': buffer[n++] = (byte)'\n'; p = ++pe; break;
                    case (byte)'r': buffer[n++] = (byte)'\r'; p = ++pe; break;
                    case (byte)'t': buffer[n++] = (byte)'\t'; p = ++pe; break;
                    case (byte)'b': buffer[n++] = (byte)'\b'; p = ++pe; break;
                    case (byte)'f': buffer[n++] = (byte)'\f'; p = ++pe; break;
                    case (byte)'u': {
                            uint ch = UnescapeUnicode(++pe, stringEnd);
                            pe += 3;
                            // A \uD800..\uDBFF takes the \uDC00..\uDFFF after it: the two make one
                            // character above U+FFFF.
                            if ((ch & 0xFC00) == 0xD800) {
                                pe++;
                                if (pe <= stringEnd - 6 && _source[pe] == '\\' && _source[pe + 1] == 'u') {
                                    uint sur = UnescapeUnicode(pe + 2, stringEnd);
                                    if ((sur & 0xFC00) != 0xDC00) {
                                        throw ErrorAt("invalid surrogate pair at %s", p);
                                    }
                                    ch = ((ch & 0x3F) << 10) | ((((ch >> 6) & 0xF) + 1) << 16) | (sur & 0x3FF);
                                    pe += 5;
                                } else {
                                    throw ErrorAt("incomplete surrogate pair at %s", p);
                                }
                            }
                            n += WriteUtf8(buffer, n, ch);
                            p = ++pe;
                            break;
                        }
                    default:
                        // a backslash before a control character is no escape even where control
                        // characters are allowed
                        if (escaped < 0x20 && !AllowControlCharacters) {
                            if (escaped == '\n') {
                                throw ErrorAt("Invalid unescaped newline character (\\n) in string: %s", pe - 1);
                            }
                            throw ErrorAt("invalid ASCII control character in string: %s", pe - 1);
                        }
                        throw ErrorAt("invalid escape character in string: %s", pe - 1);
                }
            }

            if (stringEnd > p) {
                Buffer.BlockCopy(_source, p, buffer, n, stringEnd - p);
                n += stringEnd - p;
            }
            length = n;
            return buffer;
        }

        // A String of the document: characters when its bytes are UTF-8, as everywhere else in the
        // runtime, and the bytes themselves, tagged UTF-8, when they are not.
        private static MutableString/*!*/ MakeString(byte[]/*!*/ bytes, int start, int length) {
            var span = new ReadOnlySpan<byte>(bytes, start, length);
            if (Utf8.IsValid(span)) {
                return MutableString.Create(Encoding.UTF8.GetString(span), RubyEncoding.UTF8);
            }
            return MutableString.CreateBinary(length, RubyEncoding.UTF8).Append(bytes, start, length);
        }

        // a String value under freeze: frozen, and one String for equal ones, as a key is
        private MutableString/*!*/ FrozenString(byte[]/*!*/ bytes, int start, int length) {
            var span = new ReadOnlySpan<byte>(bytes, start, length);
            if (Utf8.IsValid(span)) {
                return KeyString(Encoding.UTF8.GetString(span));
            }
            MutableString value = MutableString.CreateBinary(length, RubyEncoding.UTF8).Append(bytes, start, length);
            value.Freeze();
            return value;
        }

        private object/*!*/ ParseName() {
            byte[] bytes;
            int start, length;
            ParseString(out bytes, out start, out length);

            var span = new ReadOnlySpan<byte>(bytes, start, length);
            if (Utf8.IsValid(span)) {
                string name = Encoding.UTF8.GetString(span);
                return SymbolizeNames ? (object)_context.CreateSymbol(name, RubyEncoding.UTF8) : KeyString(name);
            }

            MutableString key = MutableString.CreateBinary(length, RubyEncoding.UTF8).Append(bytes, start, length);
            if (SymbolizeNames) {
                return MutableStringOps.ToSymbol(_context, key); // an EncodingError, as rb_str_intern's
            }
            key.Freeze();
            return key;
        }

        #endregion

        #region numbers

        // json_parse_digits
        private int ParseDigits(ref ulong accumulator) {
            int start = _cursor;
            while (_cursor < _end) {
                int digit = _source[_cursor] - '0';
                if ((uint)digit > 9) {
                    break;
                }
                accumulator = unchecked(accumulator * 10 + (ulong)digit);
                _cursor++;
            }
            return _cursor - start;
        }

        // MAX_FAST_INTEGER_SIZE: an Integer of fewer digits fits in 64 bits
        private const int MaxFastIntegerSize = 18;

        /// <summary>
        /// json_parse_number: JSON's grammar and nothing more - no leading zero, a digit on each side of
        /// the point, a digit in the exponent - with the whole number quoted when it is not one.
        /// </summary>
        private object ParseNumber(bool negative, int start) {
            bool integer = true;
            byte firstDigit = ByteAt(_cursor);

            ulong mantissa = 0;
            int mantissaDigits = ParseDigits(ref mantissa);

            if ((firstDigit == '0' && mantissaDigits > 1) || (negative && mantissaDigits == 0)) {
                throw ErrorAt("invalid number: %s", start);
            }

            if (Peek() == '.') {
                integer = false;
                _cursor++;

                ulong ignored = 0;
                if (ParseDigits(ref ignored) == 0) {
                    throw ErrorAt("invalid number: %s", start);
                }
            }

            byte next = Peek();
            if (next == 'e' || next == 'E') {
                integer = false;
                _cursor++;

                next = Peek();
                if (next == '-' || next == '+') {
                    _cursor++;
                }

                ulong ignored = 0;
                if (ParseDigits(ref ignored) == 0) {
                    throw ErrorAt("invalid number: %s", start);
                }
            }

            if (integer && mantissaDigits < MaxFastIntegerSize) {
                // an Integer that fits in 64 bits is an int or a long, as everywhere else in the runtime: a
                // BigInteger of the same value is a different Hash key - {3000000000 => 1}[JSON.parse("[3000000000]")[0]]
                // was nil
                long value = negative ? -(long)mantissa : (long)mantissa;
                if (value >= Int32.MinValue && value <= Int32.MaxValue) {
                    return ScriptingRuntimeHelpers.Int32ToObject((int)value);
                }
                return value;
            }

            string text = Encoding.ASCII.GetString(_source, start, _cursor - start);
            if (integer) {
                return Protocols.Normalize(BigInteger.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture));
            }
            if (DecimalClass != null) {
                return DecimalClass(text);
            }
            return Double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        #endregion

        #region values

        private void EnterLevel() {
            _currentNesting++;
            if (MaxNesting != 0 && MaxNesting < _currentNesting) {
                throw new JsonNestingError(String.Format(CultureInfo.InvariantCulture, "nesting of {0} is too deep", _currentNesting));
            }
        }

        // json_parse_any: a value, and what on_load makes of it
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal object ParseAny() {
            return Push(ParseValue());
        }

        private object ParseValue() {
            EatWhitespace();

            switch (Peek()) {
                case (byte)'n':
                    if (Matches(_cursor, "null")) {
                        _cursor += 4;
                        return null;
                    }
                    throw Error("unexpected token %s");

                case (byte)'t':
                    if (Matches(_cursor, "true")) {
                        _cursor += 4;
                        return ScriptingRuntimeHelpers.True;
                    }
                    throw Error("unexpected token %s");

                case (byte)'f':
                    if (Matches(_cursor, "false")) {
                        _cursor += 5;
                        return ScriptingRuntimeHelpers.False;
                    }
                    throw Error("unexpected token %s");

                case (byte)'N':
                    if (AllowNan && Matches(_cursor, "NaN")) {
                        _cursor += 3;
                        return Double.NaN;
                    }
                    throw Error("unexpected token %s");

                case (byte)'I':
                    if (AllowNan && Matches(_cursor, "Infinity")) {
                        _cursor += 8;
                        return Double.PositiveInfinity;
                    }
                    throw Error("unexpected token %s");

                case (byte)'-': {
                        if (Matches(_cursor, "-Infinity")) {
                            if (AllowNan) {
                                _cursor += 9;
                                return Double.NegativeInfinity;
                            }
                            throw Error("unexpected token %s");
                        }
                        int start = _cursor;
                        _cursor++;
                        return ParseNumber(true, start);
                    }

                case (byte)'0': case (byte)'1': case (byte)'2': case (byte)'3': case (byte)'4':
                case (byte)'5': case (byte)'6': case (byte)'7': case (byte)'8': case (byte)'9':
                    return ParseNumber(false, _cursor);

                case (byte)'"': {
                        byte[] bytes;
                        int start, length;
                        ParseString(out bytes, out start, out length);
                        return Freeze ? FrozenString(bytes, start, length) : MakeString(bytes, start, length);
                    }

                case (byte)'[': {
                        _cursor++;
                        EatWhitespace();
                        var array = new RubyArray();

                        if (Peek() == ']') {
                            _cursor++;
                            return FreezeContainer(array);
                        }
                        EnterLevel();
                        array.Add(ParseAny());

                        while (true) {
                            EatWhitespace();

                            byte next = Peek();
                            if (next == ',') {
                                _cursor++;
                                if (AllowTrailingComma) {
                                    EatWhitespace();
                                    if (Peek() == ']') {
                                        continue;
                                    }
                                }
                                array.Add(ParseAny());
                                continue;
                            }

                            if (next == ']') {
                                _cursor++;
                                _currentNesting--;
                                return FreezeContainer(array);
                            }

                            throw Error("expected ',' or ']' after array value");
                        }
                    }

                case (byte)'{': {
                        int objectStart = _cursor;
                        object duplicate = null;
                        _cursor++;
                        EatWhitespace();
                        var hash = new Hash(_context);

                        if (Peek() == '}') {
                            _cursor++;
                            return FreezeContainer(hash);
                        }
                        EnterLevel();

                        if (Peek() != '"') {
                            throw Error("expected object key, got %s");
                        }
                        object key = Push(ParseName());

                        EatWhitespace();
                        if (Peek() != ':') {
                            throw Error("expected ':' after object key");
                        }
                        _cursor++;
                        AddMember(hash, key, ParseAny(), ref duplicate);

                        while (true) {
                            EatWhitespace();

                            byte next = Peek();
                            if (next == '}') {
                                _cursor++;
                                _currentNesting--;
                                if (duplicate != null) {
                                    if (OnDuplicateKey == DuplicateKeyAction.Raise) {
                                        throw DuplicateKeyError(CustomStringDictionary.ObjToNull(duplicate), objectStart);
                                    }
                                    if (OnDuplicateKey == DuplicateKeyAction.Deprecated && DeprecationWarning != null) {
                                        DuplicateKeyWarning(CustomStringDictionary.ObjToNull(duplicate), objectStart);
                                    }
                                }
                                return FreezeContainer(hash);
                            }

                            if (next == ',') {
                                _cursor++;
                                EatWhitespace();

                                if (AllowTrailingComma && Peek() == '}') {
                                    continue;
                                }

                                if (Peek() != '"') {
                                    throw Error("expected object key, got: %s");
                                }
                                key = Push(ParseName());

                                EatWhitespace();
                                if (Peek() != ':') {
                                    throw Error("expected ':' after object key, got: %s");
                                }
                                _cursor++;
                                AddMember(hash, key, ParseAny(), ref duplicate);
                                continue;
                            }

                            throw Error("expected ',' or '}' after object value, got: %s");
                        }
                    }

                case 0:
                    throw Error("unexpected end of input");

                default:
                    throw Error("unexpected character: %s");
            }
        }

        #endregion
    }
}
