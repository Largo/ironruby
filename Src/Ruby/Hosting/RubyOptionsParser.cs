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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting;
using Microsoft.Scripting.Hosting;
using Microsoft.Scripting.Hosting.Shell;
using Microsoft.Scripting.Runtime;
using Microsoft.Scripting.Utils;

namespace IronRuby.Hosting {
    public sealed class RubyConsoleOptions : ConsoleOptions {
        // where the -C options lead, all of them taken together
        public string ChangeDirectory;
        // each -C's directory as written, in order: the console enters them one by one, and names the one it cannot enter
        public readonly List<string>/*!*/ ChangeDirectorySteps = new List<string>();
        public bool DisplayVersion;
        // --copyright: RUBY_COPYRIGHT is printed, after -v's version, and the run ends there
        public bool PrintCopyright;

        /// <summary>
        /// Enters each -C's directory in turn, as MRI's process_options does as it reads them, and reports the one it
        /// cannot enter as written: `-C base -C x' says "Can't chdir to x", a fatal error before anything runs (exit
        /// status 1). False when one could not be entered. The cold start (the console host) and warm start both use it.
        /// </summary>
        public bool EnterDirectories() {
            foreach (string directory in ChangeDirectorySteps) {
                try {
                    Environment.CurrentDirectory = directory;
                } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) {
                    Console.Error.WriteLine("ruby: Can't chdir to {0} (fatal)", directory);
                    return false;
                }
            }
            return true;
        }
    }

    public sealed class RubyOptionsParser : OptionsParser<RubyConsoleOptions> {
        private readonly List<string>/*!*/ _loadPaths = new List<string>();
        private readonly List<string>/*!*/ _requiredPaths = new List<string>();
        private RubyEncoding _defaultEncoding;
        private string _externalEncodingName;
        private string _internalEncodingName;
        private bool _disableRubyGems;
        private bool _disableRubyOpt;
        private bool _disableDidYouMean;
        private bool _disableErrorHighlight;
        private bool _disableSyntaxSuggest;
        private readonly List<string>/*!*/ _stdLibPaths = new List<string>();
        private readonly List<string>/*!*/ _warningCategoryFlags = new List<string>();
        // MRI's opt->verbose: -v or --verbose was given
        private bool _verbose;
        // --version (or --dump=version) was given
        private bool _versionSwitch;
        // MRI's opt->warning as RUBYOPT is read: the command line had a -w, -W or -v (SetWarningLevel)
        private bool _commandLineWarningLevel;
        private bool _parsingRubyOpt;

#if DEBUG
        private ConsoleTraceListener _debugListener;

        private sealed class CustomTraceFilter : TraceFilter {
            public readonly Dictionary<string, bool>/*!*/ Categories = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            public bool EnableAll { get; set; }

            public override bool ShouldTrace(TraceEventCache cache, string source, TraceEventType eventType, int id, string category, object[] args, object data1, object[] data) {
                string message = data1 as string;
                if (message == null) return true;

                bool enabled;
                if (Categories.TryGetValue(category, out enabled)) {
                    return enabled;
                } else {
                    return EnableAll;
                }
            }
        }

        private void SetTraceFilter(string/*!*/ arg, bool enable) {
            string[] categories = arg.Split(new[] { ';', ','}, StringSplitOptions.RemoveEmptyEntries);

            if (categories.Length == 0 && !enable) {
                Trace.Listeners.Clear();
                return;
            }

            if (_debugListener == null) {
                _debugListener = new ConsoleTraceListener { IndentSize = 4, Filter = new CustomTraceFilter { EnableAll = categories.Length == 0 } };
                Trace.Listeners.Add(_debugListener);
            } 
         
            foreach (var category in categories) {
                ((CustomTraceFilter)_debugListener.Filter).Categories[category] = enable;
            }
        }
#endif

        /// <summary>
        /// MRI's NAME_MATCH_P (ruby.c's name_match_p), how --enable, --disable, --debug and --dump read the names they are
        /// given: the word names the first name of the list it begins, ignoring its case, and a '-' or '_' in it goes on
        /// from the next '-' or '_' of the name, or matches the rest when the name has none. So fro, Frozen, frozen-s-l and
        /// f_s all name frozen_string_literal; --dump matches "parsetree-", which par-se and parse_tree name.
        /// </summary>
        internal static bool NameMatches(string/*!*/ name, string/*!*/ word) {
            // NAME_MATCH_P: len < sizeof(name), which counts the name's NUL
            int length = word.Length;
            if (length == 0 || length > name.Length) {
                return false;
            }
            int n = 0, w = 0;
            while (true) {
                while (n < name.Length && ToLowerAscii(word[w]) == name[n]) {
                    if (--length == 0) {
                        return true;
                    }
                    n++;
                    w++;
                }
                if (word[w] != '-' && word[w] != '_') {
                    return false;
                }
                while (n < name.Length && (name[n] >= 'a' && name[n] <= 'z' || name[n] >= '0' && name[n] <= '9')) {
                    n++;
                }
                if (n == name.Length || name[n] != '-' && name[n] != '_') {
                    return false;
                }
                if (++n == name.Length) {
                    return true;
                }
                w++;
                if (--length == 0) {
                    return true;
                }
            }
        }

        private static char ToLowerAscii(char c) {
            return (c >= 'A' && c <= 'Z') ? (char)(c + ('a' - 'A')) : c;
        }

        /// <summary>
        /// MRI's ruby_each_words: the words of an option's list, separated by commas and white space.
        /// </summary>
        private static string[]/*!*/ EachWord(string/*!*/ list) {
            return list.Split(new[] { ',', ' ', '\t', '\n', '\v', '\f', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        }

        // MRI's EACH_DUMPS, in its order
        private static readonly string[] DumpNames = {
            "version", "copyright", "usage", "help", "yydebug", "syntax", "parsetree", "insns"
        };

        /// <summary>
        /// MRI's dump_additional_option: the +modifiers after a --dump item, each a modifier, +modifier or -modifier, or
        /// one that begins with a word naming "with" or "without" up to a '-' (with-comment, without-optimize).
        /// </summary>
        private static void CheckDumpModifiers(string/*!*/ modifiers) {
            int i = 0;
            while (i < modifiers.Length && modifiers[i] == '+') {
                i++;
                int end = modifiers.IndexOf('+', i);
                string modifier = modifiers.Substring(i, (end < 0 ? modifiers.Length : end) - i);
                i += modifier.Length;
                bool set = true;
                if (modifier.Length > 0 && (modifier[0] == '-' || modifier[0] == '+')) {
                    set = modifier[0] == '+';
                    modifier = modifier.Substring(1);
                } else {
                    int dash = modifier.IndexOf('-');
                    if (dash >= 0) {
                        string prefix = modifier.Substring(0, dash);
                        if (NameMatches("with", prefix)) {
                            modifier = modifier.Substring(dash);
                        } else if (NameMatches("without", prefix)) {
                            set = false;
                            modifier = modifier.Substring(dash);
                        }
                    }
                }
                CheckDumpModifier(modifier, set);
            }
        }

        // MRI's dump_additional_option_flag
        private static void CheckDumpModifier(string/*!*/ modifier, bool set) {
            if (!NameMatches("error_tolerant", modifier) && !NameMatches("comment", modifier) && !NameMatches("optimize", modifier)) {
                Console.Error.WriteLine("ruby: warning: don't know how to dump with{0} '{1}'", set ? "" : "out", modifier);
            }
        }

        // MRI's EACH_FEATURES, in its order: a word names the first of them it matches (then "jit" and "all")
        private static readonly string[] FeatureNames = {
            "gems", "error_highlight", "did_you_mean", "syntax_suggest", "rubyopt", "frozen_string_literal", "yjit", "zjit"
        };

        /// <summary>
        /// One feature named by --enable / --disable, matched as MRI's feature_option does (NameMatches). MRI accepts the
        /// names of features it has compiled out, so the ones not implemented here are accepted too; a name that is no
        /// feature at all only gets a warning, as in MRI.
        /// </summary>
        private void SetFeature(string/*!*/ word, bool enable) {
            string feature = Array.Find(FeatureNames, name => NameMatches(name, word)) ??
                (NameMatches("jit", word) ? "jit" : NameMatches("all", word) ? "all" : null);
            // A feature the command line sets keeps its setting over RUBYOPT's (MRI's FEATURE_SET_RESTORE in
            // process_options): RUBYOPT=--enable=frozen-string-literal does not undo --disable=frozen-string-literal.
            if (feature != null) {
                if (_parsingRubyOpt) {
                    if (_commandLineFeatures.Contains(feature)) {
                        return;
                    }
                } else {
                    _commandLineFeatures.Add(feature);
                }
            }
            switch (feature) {
                case "gems":
                    _disableRubyGems = !enable;
                    break;

                case "frozen_string_literal":
                    // prism's numbering, which is where this ends up.
                    LanguageSetup.Options["FrozenStringLiteral"] = enable ? 1 : -1;
                    break;

                case "rubyopt":
                    _disableRubyOpt = !enable;
                    break;

                // did_you_mean, error_highlight and syntax_suggest are on by default, as in MRI,
                // but loaded on first use (see ironruby/error_extensions.rb): requiring them at
                // startup costs half a second.
                case "did_you_mean":
                    _disableDidYouMean = !enable;
                    break;

                case "error_highlight":
                    _disableErrorHighlight = !enable;
                    break;

                case "syntax_suggest":
                    _disableSyntaxSuggest = !enable;
                    break;

                case "all":
                    _commandLineFeatures.Remove("all");
                    foreach (string each in new[] { "gems", "rubyopt", "did_you_mean", "error_highlight", "syntax_suggest", "frozen_string_literal" }) {
                        SetFeature(each, enable);
                    }
                    break;

                case "jit":
                case "yjit":
                case "zjit":
                    // accepted and ignored: nothing here implements them
                    break;

                default:
                    // MRI warns and carries on rather than refusing the command line.
                    string option = enable ? "--enable" : "--disable";
                    Console.Error.WriteLine("ruby: warning: unknown argument for {0}: '{1}'", option, word);
                    Console.Error.WriteLine("ruby: warning: features are [gems, error_highlight, did_you_mean, syntax_suggest, rubyopt, frozen_string_literal, yjit, zjit].");
                    break;
            }
        }

        /// <summary>
        /// -I paths are expanded against the current directory (and ~), as File.expand_path does:
        /// $LOAD_PATH holds them absolute whether or not they exist. Symlinks are left alone.
        /// </summary>
        private static string/*!*/ ExpandIncludePath(string/*!*/ path) {
            try {
                if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)) {
                    string home = Environment.GetEnvironmentVariable("HOME");
                    if (!String.IsNullOrEmpty(home)) {
                        path = home + path.Substring(1);
                    }
                }
                return Path.GetFullPath(path).Replace('\\', '/');
            } catch (Exception) {
                return path;
            }
        }

        /// <summary>
        /// MRI's set_option_encoding_once: an encoding may be named again, but naming a different
        /// one is an error ("-Eascii:ascii -U").
        /// </summary>
        private static void SetEncodingOnce(string/*!*/ type, ref string name, string/*!*/ value) {
            // The name is resolved once the runtime exists (the locale and its kin depend on it),
            // but one that names nothing is an error of the command line, reported as MRI does.
            if (RubyEncoding.FindByName(value) == null && !IsRuntimeEncodingName(value)) {
                throw new InvalidOptionException(String.Format("ir: unknown encoding name - {0} (RuntimeError)", value));
            }
            if (name != null && !String.Equals(name, value, StringComparison.OrdinalIgnoreCase)) {
                throw new InvalidOptionException(String.Format("ir: {0} already set to {1} (RuntimeError)", type, name));
            }
            name = value;
        }

        /// <summary>
        /// MRI's -E takes "locale" besides the names of real encodings; "external" and
        /// "filesystem", which Encoding.find also knows, are unknown encoding names there.
        /// </summary>
        private static bool IsRuntimeEncodingName(string/*!*/ name) {
            return name.Equals("locale", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The value of -E / --encoding: "ext", "ext:", ":int" or "ext:int"; anything after a
        /// second colon is an error.
        /// </summary>
        private void SetEncodings(string/*!*/ option, string/*!*/ value) {
            int colon = value.IndexOf(':');
            string external = colon >= 0 ? value.Substring(0, colon) : value;
            if (external.Length > 0) {
                SetEncodingOnce("default_external", ref _externalEncodingName, external);
            }
            if (colon < 0) {
                return;
            }

            string rest = value.Substring(colon + 1);
            colon = rest.IndexOf(':');
            string internalName = colon >= 0 ? rest.Substring(0, colon) : rest;
            if (internalName.Length > 0) {
                SetEncodingOnce("default_internal", ref _internalEncodingName, internalName);
            }
            if (colon >= 0 && colon + 1 < rest.Length) {
                throw new InvalidOptionException(String.Format("ir: extra argument for {0}: {1} (RuntimeError)", option, rest.Substring(colon + 1)));
            }
        }

        // The features --enable and --disable on the command line set (SetFeature).
        private readonly HashSet<string>/*!*/ _commandLineFeatures = new HashSet<string>();

        /// <summary>
        /// RUBYOPT holds switches for every ruby run, separated by whitespace. Only the ones that
        /// merely configure the interpreter are allowed there. The command line wins over it for
        /// the encodings, and for the warning level where it has a -w, -W or -v (SetWarningLevel);
        /// its -I and -r come after the command line's.
        /// </summary>
        private void ProcessRubyOpt(string/*!*/ rubyopt) {
            string[] args = rubyopt.Split(new[] { ' ', '\t', '\n', '\r', '\f', '\v' }, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 0) {
                return;
            }

            object backtraceLimit;
            // the command line's --backtrace-limit wins over RUBYOPT's, which is read after it
            bool backtraceLimitSet = LanguageSetup.Options.TryGetValue("BacktraceLimit", out backtraceLimit);
            string external = _externalEncodingName, internalName = _internalEncodingName;
            RubyEncoding sourceEncoding = _defaultEncoding;
            _externalEncodingName = _internalEncodingName = null;
            _defaultEncoding = null;
            // RUBYOPT's -W:category flags go first so that the command line's win.
            var cliWarningFlags = new List<string>(_warningCategoryFlags);
            _warningCategoryFlags.Clear();

            _parsingRubyOpt = true;
            try {
                for (int i = 0; i < args.Length; i++) {
                    string arg = args[i].StartsWith("-", StringComparison.Ordinal) ? args[i] : "-" + args[i];

                    // a switch whose argument is the next word
                    if (i + 1 < args.Length) {
                        switch (arg) {
                            case "-I": case "-r": case "-E":
                                arg += args[++i];
                                break;
                            case "--encoding": case "--external-encoding": case "--internal-encoding":
                            case "--enable": case "--disable": case "--backtrace-limit": case "--crash-report":
                                arg += "=" + args[++i];
                                break;
                        }
                    }

                    ParseRubyOptSwitch(arg);
                }
            } finally {
                _parsingRubyOpt = false;
            }

            if (backtraceLimitSet) {
                LanguageSetup.Options["BacktraceLimit"] = backtraceLimit;
            }
            if (external != null) _externalEncodingName = external;
            if (internalName != null) _internalEncodingName = internalName;
            if (sourceEncoding != null) _defaultEncoding = sourceEncoding;
            _warningCategoryFlags.AddRange(cliWarningFlags);
        }

        private void ParseRubyOptSwitch(string/*!*/ arg) {
            if (arg.StartsWith("--", StringComparison.Ordinal)) {
                int eq = arg.IndexOf('=');
                string name = eq >= 0 ? arg.Substring(0, eq) : arg;
                switch (name) {
                    case "--debug":
                    case "--verbose":
                    case "--encoding":
                    case "--external-encoding":
                    case "--internal-encoding":
                    case "--backtrace-limit":
                    case "--crash-report":
                        break;
                    default:
                        // the JIT switches as on the command line, where a spelling MRI does not take (--jit=1) is
                        // an invalid option
                        if (!name.StartsWith("--enable", StringComparison.Ordinal) &&
                            !name.StartsWith("--disable", StringComparison.Ordinal) &&
                            !name.StartsWith("--jit", StringComparison.Ordinal) &&
                            !name.StartsWith("--yjit", StringComparison.Ordinal) &&
                            !name.StartsWith("--zjit", StringComparison.Ordinal)) {
                            throw InvalidRubyOptSwitch(name);
                        }
                        break;
                }
                ParseArgument(arg);
                return;
            }

            // single-letter switches, which may be run together: -wd, -wIdir
            while (arg.Length >= 2) {
                char c = arg[1];
                switch (c) {
                    case 'd':
                    case 'v':
                    case 'w':
                    case 'U':
                        ParseArgument(arg.Substring(0, 2));
                        if (arg.Length == 2) {
                            return;
                        }
                        arg = "-" + arg.Substring(2);
                        break;

                    case 'W':
                    case 'K': {
                        // -W takes a level (or a :category, which is the whole word) and -K a letter; what follows
                        // is more switches (ParseArgument's clusters), and those are checked here as any other
                        // is: RUBYOPT=-W0c is "invalid switch in RUBYOPT: -c", not a syntax check
                        int end;
                        if (c == 'K') {
                            end = 3;
                        } else if (arg.Length > 2 && arg[2] == ':') {
                            end = arg.Length;
                        } else {
                            end = (arg.Length > 2 && arg[2] >= '0' && arg[2] <= '2') ? 3 : 2;
                        }
                        if (arg.Length <= end) {
                            ParseArgument(arg);
                            return;
                        }
                        ParseArgument(arg.Substring(0, end));
                        arg = "-" + arg.Substring(end);
                        break;
                    }

                    case 'I':
                    case 'r':
                    case 'E':
                        ParseArgument(arg);
                        return;

                    default:
                        throw InvalidRubyOptSwitch(arg.Substring(0, 2));
                }
            }
        }

        private static Exception/*!*/ InvalidRubyOptSwitch(string/*!*/ name) {
            return new InvalidOptionException(String.Format("ir: invalid switch in RUBYOPT: {0} (RuntimeError)", name));
        }

        private static string[] GetPaths(string input) {
            string[] paths = input.Split(new char[] { Path.PathSeparator }, Int32.MaxValue, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < paths.Length; i++) {
                // Trim any occurrances of "
                string[] parts = paths[i].Split(new char[] { '"' }, Int32.MaxValue, StringSplitOptions.RemoveEmptyEntries);
                paths[i] = String.Concat(parts);
            }
            return paths;
        }

        // The word after a switch that takes one, or null when the switch ends the command line.
        private string PopNextArgOrNull() {
            try {
                return PopNextArg();
            } catch (InvalidOptionException) {
                return null;
            }
        }

        // MRI's wording for a switch that needs an argument and ends the command line (proc_options)
        private string/*!*/ PopArgumentOf(string/*!*/ option) {
            return PopNextArgOrNull() ?? throw new InvalidOptionException(String.Format("ruby: missing argument for {0} (RuntimeError)", option));
        }

        // MRI changes directory as it reads each -C (-X, -x dir), so a second one is relative to the first:
        // -C base -C sub enters base/sub.
        private void ChangeDirectory(string/*!*/ directory) {
            // `-C base -C ""': Path.Combine would answer base, and MRI cannot chdir to nothing
            if (directory.Length == 0) {
                throw CannotChdir();
            }
            string current = ConsoleOptions.ChangeDirectory;
            ConsoleOptions.ChangeDirectory = (current == null) ? directory : Path.Combine(current, directory);
            ConsoleOptions.ChangeDirectorySteps.Add(directory);
        }

        // -C (and -X) with no directory: MRI tries to chdir to nothing
        private static bool IsHostSwitch(string/*!*/ arg) {
            return arg == "-h" || arg == "-help" || arg == "-?" || arg == "-D" || arg.StartsWith("-X:", StringComparison.Ordinal);
        }

        /// <summary>
        /// MRI's "invalid option": a long option is named whole, a short one by its character (proc_options' default case):
        /// as it is when Onigmo's [[:graph:]] holds it, else as ruby_escaped_char writes it (-\r, -\e, -\c? for DEL), else
        /// its code point as "\x%.2x" (-\x1f, -\xa0, -\x2028), or the first byte when it is no valid UTF-8 (-\xff).
        /// </summary>
        private static InvalidOptionException/*!*/ InvalidSwitch(string/*!*/ arg) {
            string name;
            if (arg.StartsWith("--", StringComparison.Ordinal)) {
                name = arg;
            } else {
                char c = arg[1];
                switch (c) {
                    case '\t': name = "-\\t"; break;
                    case '\n': name = "-\\n"; break;
                    case '\r': name = "-\\r"; break;
                    case '\f': name = "-\\f"; break;
                    case '\v': name = "-\\v"; break;
                    case '\a': name = "-\\a"; break;
                    case '\b': name = "-\\b"; break;
                    case '\x1b': name = "-\\e"; break;
                    case '\x7f': name = "-\\c?"; break;
                    default:
                        int invalidByte = (c == '\uFFFD') ? InvalidLeadByte(arg) : -1;
                        if (invalidByte >= 0) {
                            name = "-\\x" + invalidByte.ToString("x2", CultureInfo.InvariantCulture);
                            break;
                        }
                        bool pair = Char.IsHighSurrogate(c) && arg.Length > 2 && Char.IsLowSurrogate(arg[2]);
                        int codepoint = pair ? Char.ConvertToUtf32(c, arg[2]) : c;
                        if (CodePointRanges.Contains(UnicodeProperties.GetRanges(UnicodeProperties.FindPosix("graph")), codepoint, codepoint)) {
                            name = arg.Substring(0, pair ? 3 : 2);
                        } else {
                            name = "-\\x" + codepoint.ToString("x2", CultureInfo.InvariantCulture);
                        }
                        break;
                }
            }
            return new InvalidOptionException(String.Format("ruby: invalid option {0}  (-h will show valid options) (RuntimeError)", name));
        }

        /// <summary>
        /// The byte after the '-' of a switch that .NET decoded lossily (a U+FFFD for bytes that are no UTF-8), read back
        /// from the process's command line; -1 when the switch is not there or its character really was U+FFFD.
        /// </summary>
        private static int InvalidLeadByte(string/*!*/ arg) {
            // the host's decoder and Encoding.UTF8 need not make as many U+FFFDs of a bad sequence (an encoded surrogate)
            var arguments = RubyCommandLine.ReadProcessArguments();
            string decoded = arg.Replace("\uFFFD", "");
            if (arguments != null) {
                foreach (byte[] raw in arguments) {
                    if (raw.Length > 1 && raw[0] == (byte)'-' && System.Text.Encoding.UTF8.GetString(raw).Replace("\uFFFD", "") == decoded) {
                        System.Text.Rune rune;
                        int consumed;
                        return System.Text.Rune.DecodeFromUtf8(new ReadOnlySpan<byte>(raw, 1, raw.Length - 1), out rune, out consumed) ==
                            System.Buffers.OperationStatus.Done ? -1 : raw[1];
                    }
                }
            }
            return -1;
        }

        private static InvalidOptionException/*!*/ CannotChdir() {
            return new InvalidOptionException("ruby: Can't chdir (fatal)");
        }

        /// <exception cref="Exception">On error.</exception>
        protected override void ParseArgument(string arg) {
            ContractUtils.RequiresNotNull(arg, "arg");


            // a carriage return ending a switch, as a shebang line written with DOS line ends has: MRI's
            // proc_options takes "-\r" for nothing
            if (arg == "-\r") {
                return;
            }

            // The flags that take no argument cluster with whatever follows them, as in MRI's proc_options,
            // which reads a cluster a letter at a time: -ne 'code' is -n -e 'code', -cw is -c -w, -yc is
            // -y -c, -Uw is -U -w and -wr lib is -w -r lib. -W takes a digit (or nothing) and -K a letter
            // before the rest goes on: -Wx is -W -x, -wKe is -w -Ke. Peeling one off at a time covers the
            // longer clusters. IronRuby's own -profile and -compileRegexps are words, not clusters.
            if (arg.Length > 2 && arg[0] == '-' && arg != "-profile" && arg != "-compileRegexps") {
                if ("npladscvwyU".IndexOf(arg[1]) >= 0) {
                    ParseArgument(arg.Substring(0, 2));
                    ParseArgument("-" + arg.Substring(2));
                    return;
                }
                int levelEnd = (arg[2] >= '0' && arg[2] <= '2') ? 3 : 2;
                if (arg[1] == 'W' && arg[2] != ':' && arg.Length > levelEnd) {
                    ParseArgument(arg.Substring(0, levelEnd));
                    ParseArgument("-" + arg.Substring(levelEnd));
                    return;
                }
                if (arg[1] == 'K' && arg.Length > 3) {
                    ParseArgument(arg.Substring(0, 3));
                    ParseArgument("-" + arg.Substring(3));
                    return;
                }
            }

            if (arg.StartsWith("-e", StringComparison.Ordinal)) {
                string command;
                if (arg == "-e") {
                    command = PopNextArgOrNull() ?? throw new InvalidOptionException("ruby: no code specified for -e (RuntimeError)");
                } else {
                    command = arg.Substring(2);
                }

                LanguageSetup.Options["MainFile"] = "-e";
                if (CommonConsoleOptions.Command == null) {
                    CommonConsoleOptions.Command = String.Empty;
                } else {
                    CommonConsoleOptions.Command += "\n";
                }
                CommonConsoleOptions.Command += command;
                return;
            }

            // MRI's JIT switches - --jit, --yjit and --zjit, and the --yjit-x and --zjit-x settings - and --crash-report,
            // the template of the report MRI writes when it crashes: IronRuby's JIT is the CLR's and it writes no such
            // report, so they are taken and do nothing. --jit=1, --yjitx and --yjit- are invalid options, as in MRI.
            if (arg == "--jit" || arg == "--yjit" || arg == "--zjit" || arg.Length > "--yjit-".Length &&
                (arg.StartsWith("--yjit-", StringComparison.Ordinal) || arg.StartsWith("--zjit-", StringComparison.Ordinal))) {
                return;
            }
            if (arg == "--crash-report" || arg.StartsWith("--crash-report=", StringComparison.Ordinal)) {
                string template = (arg == "--crash-report") ? PopArgumentOf(arg) : arg.Substring("--crash-report=".Length);
                if (template.Length == 0) {
                    throw new InvalidOptionException("ruby: missing argument for --crash-report (RuntimeError)");
                }
                return;
            }

            // --parser=prism / --parser=parse.y (MRI 3.3 on): IronRuby parses with prism, whichever is named
            if (arg == "--parser" || arg.StartsWith("--parser=", StringComparison.Ordinal)) {
                string parser = (arg == "--parser") ? PopArgumentOf(arg) : arg.Substring("--parser=".Length);
                if (parser != "prism" && parser != "parse.y") {
                    throw new InvalidOptionException(String.Format("ruby: unknown parser {0} (RuntimeError)", parser));
                }
                return;
            }

            // --debug=feature,... and --debug-feature name MRI's debugging aids, of which there is one; an empty
            // --debug= is --debug, and --debug- names nothing (an invalid option, below).
            if (arg.StartsWith("--debug=", StringComparison.Ordinal) ||
                arg.StartsWith("--debug-", StringComparison.Ordinal) && arg.Length > "--debug-".Length) {
                string features = arg.Substring("--debug=".Length);
                if (features.Length == 0) {
                    ParseArgument("--debug");
                    return;
                }
                foreach (var feature in EachWord(features)) {
                    if (NameMatches("frozen_string_literal", feature)) {
                        LanguageSetup.Options["DebugFrozenStringLiteral"] = true;
                    } else {
                        Console.Error.WriteLine("ruby: warning: unknown argument for --debug: '{0}'", feature);
                        Console.Error.WriteLine("ruby: warning: debug features are [frozen_string_literal].");
                    }
                }
                return;
            }

            // --dump=item,... (MRI's process_options and dump_option): what is dumped instead of running the program, each
            // word naming the first item it matches (NameMatches, against "version-" and so on). version, usage and help
            // are the switches of those names, syntax is -c and yydebug is -y; a parse tree and the instructions are MRI's
            // own, and refused. An item's +modifiers (parsetree+error_tolerant), and a word that is only a +modifier or a
            // -modifier, change nothing here, but one MRI does not know is warned about as MRI does.
            if (arg == "--dump" || arg.StartsWith("--dump=", StringComparison.Ordinal)) {
                string items = (arg == "--dump") ? PopArgumentOf(arg) : arg.Substring("--dump=".Length);
                if (items.Length == 0) {
                    throw new InvalidOptionException("ruby: missing argument for --dump (RuntimeError)");
                }
                foreach (var word in EachWord(items)) {
                    if (word[0] == '+' || word[0] == '-') {
                        CheckDumpModifier(word.Substring(1), word[0] == '+');
                        continue;
                    }
                    int plus = word.IndexOf('+');
                    string name = (plus >= 0) ? word.Substring(0, plus) : word;
                    string item = Array.Find(DumpNames, dump => NameMatches(dump + "-", name));
                    if (item == null) {
                        Console.Error.WriteLine("ruby: warning: don't know how to dump '{0}',", word);
                        Console.Error.WriteLine("ruby: warning: but only [version, copyright, usage, help, yydebug, syntax, parsetree, insns].");
                        continue;
                    }
                    if (plus >= 0) {
                        CheckDumpModifiers(word.Substring(plus));
                    }
                    switch (item) {
                        case "version": ParseArgument("--version"); break;
                        case "usage": case "help": ParseArgument("-h"); break;
                        case "syntax": ParseArgument("-c"); break;
                        case "yydebug": ParseArgument("-y"); break;
                        case "copyright": ParseArgument("--copyright"); break;
                        default:
                            throw new InvalidOptionException(String.Format("ruby: --dump={0} is not supported (RuntimeError)", item));
                    }
                }
                return;
            }

            // --backtrace-limit=N caps how many frames an uncaught exception prints; Ruby code
            // reads the setting back through Thread::Backtrace.limit.
            if (arg.StartsWith("--backtrace-limit", StringComparison.Ordinal)) {
                string value = (arg == "--backtrace-limit") ? PopArgumentOf(arg) : arg.Substring("--backtrace-limit".Length).TrimStart('=');
                // a C long, -1 for no limit (MRI's proc_options)
                if (value.Length == 0) {
                    throw new InvalidOptionException("ruby: missing argument for --backtrace-limit (RuntimeError)");
                }
                long limit;
                if (!Int64.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out limit) || limit < -1) {
                    throw new InvalidOptionException("ruby: wrong limit for backtrace length (RuntimeError)");
                }
                LanguageSetup.Options["BacktraceLimit"] = limit;
                return;
            }

            // -S is a switch of the cluster (-Sw is -S -w), as in MRI's proc_options: the script, the first argument that is
            // no switch, is then looked for in RUBYPATH and PATH. With no script the program is the standard input, as without.
            if (arg.StartsWith("-S", StringComparison.Ordinal)) {
                _searchScript = true;
                if (arg.Length > 2) {
                    ParseArgument("-" + arg.Substring(2));
                }
                return;
            }

            if (arg.StartsWith("-I", StringComparison.Ordinal)) {
                string includePaths;
                if (arg == "-I") {
                    // MRI ignores a -I that ends the command line
                    includePaths = PopNextArgOrNull() ?? String.Empty;
                } else {
                    includePaths = arg.Substring(2);
                }

                foreach (string path in GetPaths(includePaths)) {
                    _loadPaths.Add(ExpandIncludePath(path));
                }
                return;
            }

            // -Kx names the source encoding of the main program, and the external encoding too
            // unless something already has (MRI). An unknown letter is ignored.
            if (arg.StartsWith("-K", StringComparison.Ordinal)) {
                RubyEncoding encoding = null;
                if (arg.Length >= 3) {
                    encoding = (arg[2] == 'a' || arg[2] == 'A' || arg[2] == 'n' || arg[2] == 'N')
                        ? RubyEncoding.Binary : RubyEncoding.GetEncodingByNameInitial(arg[2]);
                }
                if (encoding != null) {
                    _defaultEncoding = encoding;
                    if (_externalEncodingName == null) {
                        _externalEncodingName = encoding.Name;
                    }
                }
                return;
            }

            // -Eext, -E ext, -Eext:int and the long spellings. Unlike -K this says nothing about
            // how the source is read: it sets Encoding.default_external (and default_internal).
            if (arg.StartsWith("-E", StringComparison.Ordinal) || arg.StartsWith("--encoding", StringComparison.Ordinal)) {
                string value, option;
                if (arg == "-E" || arg == "--encoding") {
                    option = arg;
                    value = PopArgumentOf(arg);
                } else if (arg.StartsWith("--encoding=", StringComparison.Ordinal)) {
                    option = "--encoding";
                    value = arg.Substring("--encoding=".Length);
                } else if (arg.StartsWith("-E", StringComparison.Ordinal)) {
                    option = "-E";
                    value = arg.Substring(2);
                } else {
                    throw new InvalidOptionException(String.Format("Option '{0}' not supported", arg));
                }

                SetEncodings(option, value);
                return;
            }

            if (arg.StartsWith("--external-encoding", StringComparison.Ordinal)) {
                SetEncodingOnce("default_external", ref _externalEncodingName, (arg == "--external-encoding")
                    ? PopArgumentOf(arg) : arg.Substring("--external-encoding=".Length));
                return;
            }

            if (arg.StartsWith("--internal-encoding", StringComparison.Ordinal)) {
                SetEncodingOnce("default_internal", ref _internalEncodingName, (arg == "--internal-encoding")
                    ? PopArgumentOf(arg) : arg.Substring("--internal-encoding=".Length));
                return;
            }

            // -U is -E's internal half on its own: default_internal becomes UTF-8 and the external
            // encoding is left alone.
            if (arg == "-U") {
                SetEncodingOnce("default_internal", ref _internalEncodingName, "UTF-8");
                return;
            }

            // --enable a,b, --enable=a,b and the hyphenated --enable-a (and --disable's): a list of words separated by
            // commas or white space (ruby_each_words), possibly none. --enable- and --enablex are invalid options (below).
            string featurePrefix = arg.StartsWith("--enable", StringComparison.Ordinal) ? "--enable" :
                arg.StartsWith("--disable", StringComparison.Ordinal) ? "--disable" : null;
            if (featurePrefix != null && (arg.Length == featurePrefix.Length || arg[featurePrefix.Length] == '=' ||
                arg[featurePrefix.Length] == '-' && arg.Length > featurePrefix.Length + 1)) {
                bool enable = featurePrefix == "--enable";
                string features = (arg == featurePrefix) ? PopArgumentOf(arg) : arg.Substring(featurePrefix.Length + 1);
                if (features.Length == 0) {
                    throw new InvalidOptionException(String.Format("ruby: missing argument for {0} (RuntimeError)", featurePrefix));
                }
                foreach (var feature in EachWord(features)) {
                    SetFeature(feature, enable);
                }
                return;
            }

            if (arg.StartsWith("-r", StringComparison.Ordinal)) {
                // MRI ignores a -r that ends the command line
                string feature = (arg == "-r") ? PopNextArgOrNull() : arg.Substring(2);
                if (feature != null) {
                    _requiredPaths.Add(feature);
                }
                return;
            }

            if (arg.StartsWith("-C", StringComparison.Ordinal)) {
                // -Cdir and -C dir are both valid, as for -r above
                ChangeDirectory((arg == "-C") ? PopNextArgOrNull() ?? throw CannotChdir() : arg.Substring(2));
                return;
            }

            // -0 alone means "\0", -0<octal> names the byte, as in -072 for ':'; as in MRI a value of
            // 0 given in digits (-00) is paragraph mode ("") and one of 0400 or more (-0777) is nil.
            // MRI's proc_options reads at most three digits (scan_oct), and what follows them is more
            // switches: -0e is -0 -e, -0141e is -0141 -e.
            if (arg.StartsWith("-0", StringComparison.Ordinal)) {
                int separator = 0;
                int end = 2;
                while (end < arg.Length && end < 5 && arg[end] >= '0' && arg[end] <= '7') {
                    separator = separator * 8 + (arg[end] - '0');
                    end++;
                }
                if (separator >= 0x100) {
                    LanguageSetup.Options["NoInputRecordSeparator"] = true;
                } else {
                    LanguageSetup.Options["InputRecordSeparator"] = (separator == 0 && end > 2) ? "" : ((char)separator).ToString();
                }
                if (end < arg.Length) {
                    ParseArgument("-" + arg.Substring(end));
                }
                return;
            }

            if (arg.StartsWith("-i", StringComparison.Ordinal)) {
                // -i[extension] edits in place; an extension keeps the original as a backup and no
                // extension throws it away. The empty string is a real answer here, so the option
                // has to carry it rather than being absent.
                LanguageSetup.Options["InplaceMode"] = arg.Substring(2);
                return;
            }

            // -Fpattern: $; for -a's split, compiled as a Regexp. An empty -F is ignored, as by MRI.
            if (arg.StartsWith("-F", StringComparison.Ordinal)) {
                if (arg.Length > 2) {
                    LanguageSetup.Options["FieldSeparator"] = arg.Substring(2);
                }
                return;
            }

            // -x[dir]: the script starts at its first #!...ruby line; a directory is cd'ed to first.
            if (arg.StartsWith("-x", StringComparison.Ordinal)) {
                LanguageSetup.Options["SkipToRubyShebang"] = true;
                if (arg.Length > 2) {
                    ChangeDirectory(arg.Substring(2));
                }
                return;
            }

            // -X dir / -Xdir is MRI's other spelling of -C. -X:Name stays IronRuby's own option.
            if (arg.StartsWith("-X", StringComparison.Ordinal) && !arg.StartsWith("-X:", StringComparison.Ordinal)) {
                ChangeDirectory((arg == "-X") ? PopNextArgOrNull() ?? throw CannotChdir() : arg.Substring(2));
                return;
            }

            if (arg == "-s") {
                LanguageSetup.Options["ScriptSwitches"] = true;
                return;
            }

            // "--" ends the interpreter's options: what follows is the script and its arguments,
            // or with -e only arguments. -S looks for a script given after it as for one before it: MRI's
            // process_options searches whatever opt->script is, so `ruby -S -- irb` runs the irb in PATH.
            if (arg == "--") {
                string[] rest = PopRemainingArgs();
                if (ConsoleOptions.Command != null) {
                    LanguageSetup.Options["MainFile"] = "-e";
                    LanguageSetup.Options["Arguments"] = rest;
                } else if (rest.Length > 0) {
                    if (_searchScript && rest[0] != "-") {
                        rest[0] = FindMainFileFromPath(rest[0]);
                    }
                    ConsoleOptions.FileName = rest[0];
                    LanguageSetup.Options["MainFile"] = RubyUtils.CanonicalizePath(rest[0]);
                    LanguageSetup.Options["Arguments"] = ArrayUtils.ShiftLeft(rest, 1);
                }
                return;
            }

            // -T was $SAFE's switch (-C is handled above)
            if (arg.StartsWith("-T", StringComparison.Ordinal)) {
                throw new InvalidOptionException(String.Format("Option '{0}' not supported", arg));
            }

            int colon = arg.IndexOf(':');
            string optionName, optionValue;
            if (colon >= 0) {
                optionName = arg.Substring(0, colon);
                optionValue = arg.Substring(colon + 1);
            } else {
                optionName = arg;
                optionValue = null;
            }

            switch (optionName) {
                #region Ruby options

                // -c: compile the program and report "Syntax OK" instead of running it
                case "-c":
                    LanguageSetup.Options["CheckSyntaxOnly"] = true;
                    LanguageSetup.Options.Remove("SyntaxCheckQuiet");
                    break;

                // -y and --yydebug trace MRI's parse.y parser; prism has no such trace, and `ruby -y' with prism parses
                // the program and neither runs it nor prints anything. With -c as well, "Syntax OK" is still said.
                case "-y":
                case "--yydebug":
                    if (!LanguageSetup.Options.ContainsKey("CheckSyntaxOnly")) {
                        LanguageSetup.Options["CheckSyntaxOnly"] = true;
                        LanguageSetup.Options["SyntaxCheckQuiet"] = true;
                    }
                    break;

                case "--copyright":
                    ConsoleOptions.PrintCopyright = true;
                    ConsoleOptions.Exit = true;
                    break;

                case "-n":
                    LanguageSetup.Options["LoopOverInput"] = true;
                    break;

                case "-p":
                    LanguageSetup.Options["LoopOverInput"] = true;
                    LanguageSetup.Options["PrintEachLine"] = true;
                    break;

                case "-a":
                    LanguageSetup.Options["AutoSplit"] = true;
                    break;

                case "-l":
                    LanguageSetup.Options["ChopLines"] = true;
                    break;

                case "-d":
                case "--debug":
                    LanguageSetup.Options["DebugVariable"] = true; // $DEBUG = true
                    LanguageSetup.Options["Verbosity"] = 2; // and $VERBOSE = true, as in MRI
                    // --debug turns on every debugging aid MRI has, which includes naming the
                    // place a string literal was written.
                    LanguageSetup.Options["DebugFrozenStringLiteral"] = true;
                    break;

                // MRI's long form of -h. test/unit's EnvUtil.invoke_ruby runs `ruby --help` before every
                // child Ruby it starts (it looks for a --parser= line), and an IronRuby that took --help for a
                // script name started a whole runtime to fail on it.
                case "--help":
                    base.ParseArgument("-h");
                    break;

                case "--version":
                    ConsoleOptions.PrintVersion = true;
                    ConsoleOptions.Exit = true;
                    _versionSwitch = true;
                    break;

                // A -v once -v or --verbose has been given is nothing, as MRI's proc_options passes over it once opt->verbose
                // is set: `--verbose -v' prints no version and leaves -w's warning categories alone.
                case "-v":
                    if (_verbose) {
                        break;
                    }
                    _verbose = true;
                    ConsoleOptions.DisplayVersion = true;
                    goto case "-W2";

                // --verbose is -v without the version and without -w's warning categories: $VERBOSE becomes true whatever
                // came before, and with no program the run ends there (AfterParse).
                case "--verbose":
                    _verbose = true;
                    LanguageSetup.Options["Verbosity"] = 2;
                    break;

                // -W:deprecated, -W:no-deprecated and the other category switches. The parser has
                // already split the colon off, so optionValue is the category.
                case "-W":
                    if (optionValue == null) {
                        goto case "-W2";
                    }
                    string category = optionValue.StartsWith("no-", StringComparison.Ordinal) ? optionValue.Substring(3) : optionValue;
                    if (Array.IndexOf(RubyContext.WarningCategories, category) < 0) {
                        // MRI's rb_warn, under the $VERBOSE the switches before it set (-W0 -W:qux says nothing)
                        object verbosity;
                        if (!LanguageSetup.Options.TryGetValue("Verbosity", out verbosity) || !(verbosity is int) || (int)verbosity != 0) {
                            Console.Error.Write("ruby: warning: unknown warning category: '{0}'\n", category);
                        }
                        break;
                    }
                    _warningCategoryFlags.Add(optionValue);
                    break;

                // The -W numeric levels also move the category bits, exactly as MRI's
                // proc_W_option does over RB_WARN_CATEGORY_DEFAULT_BITS (deprecated|experimental).
                // They share the ordered list with -W:category so that the later flag wins per bit.
                case "-W0":
                    SetWarningLevel(0); // $VERBOSE = nil
                    _warningCategoryFlags.Add("no-deprecated");
                    _warningCategoryFlags.Add("no-experimental");
                    break;

                case "-W1":
                    SetWarningLevel(1); // $VERBOSE = false
                    _warningCategoryFlags.Add("no-deprecated");
                    break;

                case "-w":
                case "-W2":
                    SetWarningLevel(2); // $VERBOSE = true
                    _warningCategoryFlags.Add("deprecated");
                    _warningCategoryFlags.Add("experimental");
                    break;

                #endregion

#if DEBUG
                case "-DT*":
                    SetTraceFilter(String.Empty, false);
                    break;

                case "-DT":
                    SetTraceFilter(PopNextArg(), false);
                    break;

                case "-ET*":
                    SetTraceFilter(String.Empty, true);
                    break;

                case "-ET":
                    SetTraceFilter(PopNextArg(), true);
                    break;

                case "-ER":
                    RubyOptions.ShowRules = true;
                    break;

                case "-compileRegexps":
                    RubyOptions.CompileRegexps = true;
                    break;
#endif
                case "-trace":
                    LanguageSetup.Options["EnableTracing"] = ScriptingRuntimeHelpers.True;
                    break;

                case "-profile":
                    LanguageSetup.Options["Profile"] = ScriptingRuntimeHelpers.True;
                    break;

                case "-1.8.6":
                case "-1.8.7":
                case "-1.9":
                case "-2.0":
                    throw new InvalidOptionException(String.Format("Option '{0}' is no longer supported: IronRuby targets Ruby 4.0 only.", optionName));

                case "-X":
                    switch (optionValue) {
                        case "AutoIndent":
                        case "TabCompletion":
                        case "ColorfulConsole":
                            throw new InvalidOptionException(String.Format("Option '{0}' not supported", optionName));

                        case "ObjectSpace":
                            LanguageSetup.Options["ObjectSpace"] = ScriptingRuntimeHelpers.True;
                            return;

                        case "JIT":
                            LanguageSetup.Options["JIT"] = ScriptingRuntimeHelpers.True;
                            return;

                        case "NoJIT":
                            LanguageSetup.Options["JIT"] = ScriptingRuntimeHelpers.False;
                            return;

                        case "OSR":
                            LanguageSetup.Options["OSR"] = ScriptingRuntimeHelpers.True;
                            return;

                        case "NoOSR":
                            LanguageSetup.Options["OSR"] = ScriptingRuntimeHelpers.False;
                            return;

                        // a prototype: the method JIT's code as static methods of a runtime assembly
                        // (Runtime/Jit/JitMethodEmitter.cs, which lists the options)
                        case "JITMethods":
                            LanguageSetup.Options["JITMethods"] = "run";
                            return;

                        // a typed body calls the typed bodies of other methods of its receiver directly
                        // (Runtime/Jit/JitStub.cs, BindCallee); on by default
                        case "JITCalls":
                            LanguageSetup.Options["JITCalls"] = ScriptingRuntimeHelpers.True;
                            return;

                        case "NoJITCalls":
                            LanguageSetup.Options["JITCalls"] = ScriptingRuntimeHelpers.False;
                            return;

                        // stage 1 of Docs/jit-resume-deopt.md: an attribute operation after a typed body's first
                        // effect falls back to its own call instead of restarting the body (Runtime/Jit/JitResume.cs)
                        case "JITResume":
                            LanguageSetup.Options["JITResume"] = ScriptingRuntimeHelpers.True;
                            return;
                    }

                    if (optionValue != null && optionValue.StartsWith("JITMethods=", StringComparison.Ordinal)) {
                        LanguageSetup.Options["JITMethods"] = optionValue.Substring("JITMethods=".Length);
                        return;
                    }

                    // -X:StdLib=dir[:dir...] names the standard library directories. They go on
                    // $LOAD_PATH after -I, RUBYOPT's -I and RUBYLIB, where MRI keeps its own.
                    if (optionValue != null && optionValue.StartsWith("StdLib=", StringComparison.Ordinal)) {
                        foreach (string path in GetPaths(optionValue.Substring("StdLib=".Length))) {
                            if (!_stdLibPaths.Contains(path)) {
                                _stdLibPaths.Add(path);
                            }
                        }
                        return;
                    }
                    goto default;
                    
               default:
                    // MRI's proc_options: a switch it does not know is an error, not the name of the script. "-" is the
                    // standard input; -h, -?, -D and the -X: options are the host's.
                    if (arg.Length > 1 && arg[0] == '-' && !IsHostSwitch(arg)) {
                        throw InvalidSwitch(arg);
                    }
                    base.ParseArgument(arg);

                    if (ConsoleOptions.FileName != null) {
                        if (_searchScript && ConsoleOptions.Command == null && ConsoleOptions.FileName != "-") {
                            ConsoleOptions.FileName = FindMainFileFromPath(ConsoleOptions.FileName);
                        }

                        if (ConsoleOptions.Command == null) {
                            SetupOptionsForMainFile();
                        } else {
                            SetupOptionsForCommand();
                        }
                    } 
                    break;
            }
        }

        /// <summary>
        /// The $VERBOSE of a -w, -W or -v. RUBYOPT's give way to the command line's, as MRI's proc_options sets
        /// ruby_verbose for them only while opt->warning, which the command line's pass sets, is not; --verbose
        /// and -d, which do not look at it, set $VERBOSE from RUBYOPT as well.
        /// </summary>
        private void SetWarningLevel(int level) {
            if (!_parsingRubyOpt) {
                _commandLineWarningLevel = true;
            } else if (_commandLineWarningLevel) {
                return;
            }
            LanguageSetup.Options["Verbosity"] = level;
        }

        private void SetupOptionsForMainFile() {
            // "-" is stdin, not a path: MRI leaves $0 spelled exactly that way.
            LanguageSetup.Options["MainFile"] = ConsoleOptions.FileName == "-"
                ? "-"
                : RubyUtils.CanonicalizePath(ConsoleOptions.FileName);
            LanguageSetup.Options["Arguments"] = PopRemainingArgs();;
        }

        private void SetupOptionsForCommand() {
            string firstArg = ConsoleOptions.FileName;
            ConsoleOptions.FileName = null;

            List<string> args = new List<string>(new string[] { firstArg });
            args.AddRange(PopRemainingArgs());

            LanguageSetup.Options["MainFile"] = "-e";
            LanguageSetup.Options["Arguments"] = args.ToArray();
        }

        /// <summary>
        /// -S looks for the script in RUBYPATH and then in PATH; a name found in neither is taken
        /// as it is.
        /// </summary>
        // -S: the script is looked for in RUBYPATH and then PATH
        private bool _searchScript;

        /// <summary>
        /// MRI's -S search (dln_find_file_r): RUBYPATH's directories and then PATH's, a leading ~ in one being $HOME; a name
        /// with a directory in it is not looked for. A directory that with the name does not fit a path buffer (PATH_MAX,
        /// bytes) is passed over, with a warning under -w that names what had been copied of it (openpath). An empty element
        /// is the current directory, where the name is found as it is. The name itself when it is found nowhere, which the
        /// script's loading then reports missing. MRI enters -C's directory (and -x's) before it searches (process_options
        /// runs the chdir as it reads the option), so a relative directory of the path is one in -C's.
        /// </summary>
        private string FindMainFileFromPath(string mainFileFromPath) {
            if (mainFileFromPath.StartsWith("/", StringComparison.Ordinal) || mainFileFromPath.StartsWith("./", StringComparison.Ordinal) ||
                mainFileFromPath.StartsWith("../", StringComparison.Ordinal)) {
                return mainFileFromPath;
            }
            foreach (string variable in new[] { "RUBYPATH", "PATH" }) {
                string path = Platform.GetEnvironmentVariable(variable);
                if (String.IsNullOrEmpty(path)) {
                    continue;
                }
                foreach (string p in path.Split(Path.PathSeparator)) {
                    string fullPath;
                    if (p.Length == 0) {
                        fullPath = mainFileFromPath;
                    } else {
                        string directory = ExpandSearchDirectory(p, mainFileFromPath);
                        if (directory == null) {
                            continue;
                        }
                        fullPath = RubyUtils.CombinePaths(directory, mainFileFromPath);
                    }
                    string changeDirectory = ConsoleOptions.ChangeDirectory;
                    if (Platform.FileExists(changeDirectory != null ? Path.Combine(changeDirectory, fullPath) : fullPath)) {
                        return fullPath;
                    }
                }
            }
            return mainFileFromPath;
        }

        // dln_find_1's buffer: MAXPATHLEN less the two bytes it keeps back
        private const int SearchPathSpace = 4096 - 2;

        /// <summary>
        /// A directory of the -S search with its ~ expanded, or null when it and the name do not fit dln_find_1's buffer.
        /// </summary>
        private string ExpandSearchDirectory(string directory, string fileName) {
            var encoding = System.Text.Encoding.UTF8;
            int space = SearchPathSpace;
            string copied = "";
            string rest = directory;
            if (rest.StartsWith("~", StringComparison.Ordinal) && (rest.Length == 1 || rest[1] == '/')) {
                string home = Environment.GetEnvironmentVariable("HOME") ?? "";
                int homeLength = encoding.GetByteCount(home);
                if (space < homeLength) {
                    return PathnameTooLong(copied, fileName);
                }
                space -= homeLength;
                copied = home;
                rest = rest.Substring(1);
            }
            if (rest.Length > 0) {
                int restLength = encoding.GetByteCount(rest);
                if (space < restLength) {
                    return PathnameTooLong(copied, fileName);
                }
                space -= restLength;
                copied += rest;
            }
            string withSeparator = copied.EndsWith("/", StringComparison.Ordinal) ? copied : copied + "/";
            if (space < encoding.GetByteCount(fileName)) {
                return PathnameTooLong(withSeparator, fileName);
            }
            // dln_find_1 puts a '/' after the directory whatever it came to: a ~ with HOME unset or empty is "/", so the
            // name is looked for at the root, not in the current directory, which only an empty element of the path means
            return copied.Length == 0 ? "/" : copied;
        }

        private string PathnameTooLong(string copied, string fileName) {
            object verbosity;
            if (LanguageSetup.Options.TryGetValue("Verbosity", out verbosity) && verbosity is int level && level >= 2) {
                Console.Error.Write("ruby: warning: openpath: pathname too long (ignored)\n\tDirectory \"{0}\"{1}\n\tFile \"{2}\"{3}\n\n",
                    copied.Length > 100 ? copied.Substring(0, 100) : copied, copied.Length > 100 ? "..." : "",
                    fileName.Length > 100 ? fileName.Substring(0, 100) : fileName, fileName.Length > 100 ? "..." : "");
            }
            return null;
        }

        protected override void AfterParse() {
            if (!_disableRubyOpt) {
                string rubyopt = Environment.GetEnvironmentVariable("RUBYOPT");
                if (rubyopt != null) {
                    ProcessRubyOpt(rubyopt);
                }
            }

            var existingSearchPaths =
                LanguageOptions.GetSearchPathsOption(LanguageSetup.Options) ??
                LanguageOptions.GetSearchPathsOption(RuntimeSetup.Options);

            if (existingSearchPaths != null) {
                _loadPaths.InsertRange(0, existingSearchPaths);
            }

            string rubylib = Environment.GetEnvironmentVariable("RUBYLIB");
            if (rubylib != null) {
                _loadPaths.AddRange(GetPaths(rubylib));
            }
            _loadPaths.AddRange(_stdLibPaths);
            LanguageSetup.Options["SearchPaths"] = _loadPaths;

            if (!_disableRubyGems) {
                // in MRI's order: did_you_mean's suggestions follow error_highlight's snippet
                if (!_disableSyntaxSuggest) {
                    _requiredPaths.Insert(0, "ironruby/syntax_suggest");
                }
                if (!_disableDidYouMean) {
                    _requiredPaths.Insert(0, "ironruby/did_you_mean");
                }
                if (!_disableErrorHighlight) {
                    _requiredPaths.Insert(0, "ironruby/error_highlight");
                }
                _requiredPaths.Insert(0, "gem_prelude.rb");
            } else {
                // gem_prelude.rb ends by requiring ruby4.rb, the Ruby half of the core library
                // (Set, pattern matching, ...). --disable-gems only turns off RubyGems in MRI,
                // so the core layer is still loaded.
                _requiredPaths.Insert(0, "ruby4.rb");
            }

            LanguageSetup.Options["RequiredPaths"] = _requiredPaths;

            LanguageSetup.Options["DefaultEncoding"] = _defaultEncoding;
            // MRI's process_options warns about -K, under -w, before anything runs (rb_warning: no location yet)
            object verbosity;
            if (_defaultEncoding != null && LanguageSetup.Options.TryGetValue("Verbosity", out verbosity) && verbosity is int && (int)verbosity == 2) {
                Console.Error.Write("ruby: warning: -K is specified; it is for 1.8 compatibility and may cause odd behavior\n");
            }
            LanguageSetup.Options["WarningCategoryFlags"] = _warningCategoryFlags;
            LanguageSetup.Options["ExternalEncoding"] = _externalEncodingName;
            LanguageSetup.Options["InternalEncoding"] = _internalEncodingName;
            LanguageSetup.Options["LocaleEncoding"] = GetLocaleEncoding();

#if DEBUG
            // Can be set to nl-BE, ja-JP, etc
            string culture = Environment.GetEnvironmentVariable("IR_CULTURE");
            if (culture != null) {
                System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo(culture, false);
            }
#endif
            // MRI's process_options: with neither -e nor a script, -v prints the version and the run ends there, as it does
            // after --verbose, which prints nothing: the standard input is not read for a program, under -c or -n either.
            if (_verbose && ConsoleOptions.Command == null && ConsoleOptions.FileName == null) {
                if (ConsoleOptions.DisplayVersion) {
                    ConsoleOptions.PrintVersion = true;
                }
                ConsoleOptions.Exit = true;
            }

            // What process_options prints in its order: the usage (-h, --help, --dump=usage) alone; else the version, -v's
            // or --version's, which then ends the run; else --copyright's RUBY_COPYRIGHT, after -v's version (which the
            // console prints as the program's banner when there is a program).
            if (ConsoleOptions.PrintUsage) {
                ConsoleOptions.PrintVersion = ConsoleOptions.DisplayVersion = ConsoleOptions.PrintCopyright = false;
            } else if (ConsoleOptions.PrintCopyright) {
                if (_versionSwitch) {
                    ConsoleOptions.PrintCopyright = false;
                } else {
                    ConsoleOptions.PrintVersion = true;
                }
            }

            // `ruby` with neither -e nor a script reads the program from stdin until EOF, as if "-"
            // had been given, and $0 is "-" (MRI, JRuby); so does `ironruby` when stdin is a pipe
            // or a file. At a terminal it starts irb instead, as `python` starts its interactive
            // interpreter there: `ironruby` alone is then `iirb`, the -S irb that ironruby.cmd and
            // ironruby find in RUBYPATH. An explicit "-", and -n, -p, -c and -x, which are about
            // stdin, still read it. ironrubyw, which has no console, reads nothing and exits, as
            // rubyw does. Only an irb found in RUBYPATH or PATH runs: FindMainFileFromPath hands
            // back a name it did not find unchanged, and that would be a file called irb in the
            // current directory.
            if (!ConsoleOptions.Exit && ConsoleOptions.Command == null && ConsoleOptions.FileName == null) {
                NoProgramGiven = true;
                string irb = StartsInteractive() ? FindMainFileFromPath("irb") : null;
                if (irb != null && irb != "irb" && Platform.FileExists(irb)) {
                    ConsoleOptions.FileName = irb;
                    SetupOptionsForMainFile();
                } else {
                    ConsoleOptions.FileName = "-";
                    LanguageSetup.Options["MainFile"] = "-";
                }
            }
        }

        /// <summary>
        /// Whether stdin is a terminal, for a host whose own descriptor 0 is not the program's - a warm-start
        /// worker (WarmStart) runs a request with the client's descriptors; null asks the console.
        /// </summary>
        internal bool? StdinIsTerminal { get; set; }

        /// <summary>Set by Parse when there was neither -e nor a script, and it chose irb or stdin itself.</summary>
        internal bool NoProgramGiven { get; private set; }

        /// <summary>
        /// Whether `ironruby` with no program should be interactive: stdin is a terminal (a
        /// console on Windows, which .NET tells apart from NUL), and no option asked for stdin.
        /// </summary>
        private bool StartsInteractive() {
            if (LanguageSetup.Options.ContainsKey("LoopOverInput") || LanguageSetup.Options.ContainsKey("CheckSyntaxOnly") ||
                LanguageSetup.Options.ContainsKey("SkipToRubyShebang")) {
                return false;
            }
            if (StdinIsTerminal.HasValue) {
                return StdinIsTerminal.Value;
            }
            try {
                return !Console.IsInputRedirected;
            } catch (IOException) {
                return false;
            }
        }

        /// <summary>
        /// MRI's locale encoding: the encoding named by the codeset of the environment's locale
        /// (nl_langinfo), UTF-8 if Ruby has no such encoding. So LANG=C is US-ASCII, and so is a
        /// LANG naming a locale that is not installed, which .NET would answer UTF-8 for.
        /// </summary>
        private static RubyEncoding/*!*/ GetLocaleEncoding() {
            string charmap = RubyEncoding.LocaleCharmap;
            if (charmap != null) {
                return RubyEncoding.FindByName(charmap) ?? RubyEncoding.UTF8;
            }
            return RubyEncoding.GetRubyEncoding(Console.InputEncoding);
        }

        public override void GetHelp(out string commandLine, out string[,] options, out string[,] environmentVariables, out string comments) {
            commandLine = "[options] [file] [arguments]";
            environmentVariables = null;
            comments = null;

            options = new string[,] {
             // { "-0[octal]",                   "specify record separator (\0, if no argument)" },
             // { "-a",                          "autosplit mode with -n or -p (splits $_ into $F)" },
             // { "-c",                          "check syntax only" },
                { "-Cdirectory",                 "cd to directory, before executing your script" },
                { "-d",                          "set debugging flags (set $DEBUG to true)" },
                { "-D",                          "emit debugging information (PDBs) for Visual Studio debugger" },
                { "-e 'command'",                "one line of script. Several -e's allowed. Omit [file]" },
             // { "-Fpattern",                   "split() pattern for autosplit (-a)" },
                { "-h[elp]",                     "Display usage" },
             // { "-i[extension]",               "edit ARGV files in place (make backup if extension supplied)" },
                { "-Idirectory",                 "specify $LOAD_PATH directory (may be used more than once)" },
                { "-Kkcode",                     "specifies KANJI (Japanese) code-set" },
             // { "-l",                          "enable line ending processing" },
             // { "-n",                          "assume 'while gets(); ... end' loop around your script" },
             // { "-p",                          "assume loop like -n but print line also like sed" },
                { "-rlibrary",                   "require the library, before executing your script" },
             // { "-s",                          "enable some switch parsing for switches after script name" },
                { "-S",                          "look for the script using PATH environment variable" },
                { "-v",                          "print version number, then turn on verbose mode" },
                { "-w",                          "turn warnings on for your script" },
                { "-W[level]",                   "set warning level; 0=silence, 1=medium (default), 2=verbose" },
             // { "-x[directory]",               "strip off text before #!ruby line and perhaps cd to directory" },
             // { "--copyright",                 "print the copyright" },
                { "--version",                   "print the version" },

                { "-trace",                      "compile every frame in full (set_trace_func and TracePoint work without it)" },
                { "-profile",                    "enable support for 'pi = IronRuby::Clr.profile { block_to_profile }'" },
                
                { "-X:ExceptionDetail",          "enable ExceptionDetail mode" },
                { "-X:ObjectSpace",              "let ObjectSpace.each_object find objects, not just modules (slows down Object#new)" },
                { "-X:NoJIT",                    "disable the method JIT (type-specialized method bodies), which is on by default" },
                { "-X:NoOSR",                    "disable on-stack replacement (specializing a loop while it runs), on by default" },
                { "-X:NoJITCalls",               "the method JIT does not bind a compiled method's calls of other compiled methods on self" },
                { "-X:NoAdaptiveCompilation",    "disable adaptive compilation - all code will be compiled" },
                { "-X:CompilationThreshold",     "the number of iterations before the interpreter starts compiling" },
                { "-X:PassExceptions",           "do not catch exceptions that are unhandled by script code" },
                { "-X:PrivateBinding",           "enable binding to private members" },
                { "-X:ShowClrExceptions",        "display CLS Exception information" },
                { "-X:RemoteRuntimeChannel",     "remote console channel" }, 
             // { "-X:AutoIndent",               "Enable auto-indenting in the REPL loop" },
             // { "-X:TabCompletion",            "Enable TabCompletion mode" },
             // { "-X:ColorfulConsole",          "Enable ColorfulConsole" },

#if DEBUG
                { "-DT",                         "disables tracing of specified events [debug only]" },
                { "-DT*",                        "disables tracing of all events [debug only]" },
                { "-ET",                         "enables tracing of specified events [debug only]" },
                { "-ET*",                        "enables tracing of all events [debug only]" },
                { "-compileRegexps",             "faster throughput, slower startup [debug only]" },
                { "-X:AssembliesDir <dir>",      "set the directory for saving generated assemblies [debug only]" },
                { "-X:SaveAssemblies",           "save generated assemblies [debug only]" },
                { "-X:TrackPerformance",         "track performance sensitive areas [debug only]" },
                { "-X:PerfStats",                "print performance stats when the process exists [debug only]" },
#endif
            };
        }
    }
}
