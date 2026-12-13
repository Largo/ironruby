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
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting;
using Microsoft.Scripting.Hosting;
using Microsoft.Scripting.Hosting.Shell;
using Microsoft.Scripting.Runtime;
using System.IO;
using System.Globalization;
using System.Text;

namespace IronRuby.Hosting {
   
    /// <summary>
    /// A simple Ruby command-line should mimic the standard irb.exe
    /// </summary>
    public class RubyCommandLine : CommandLine {
        public RubyCommandLine() {
        }

        internal new RubyConsoleOptions Options {
            get { return (RubyConsoleOptions)base.Options; }
        }

        protected override string Logo {
            get { return GetLogo(); }
        }

        public static string GetLogo() {
            return String.Format(CultureInfo.InvariantCulture,
                "IronRuby {1} on {2}{0}Copyright (c) Microsoft Corporation. All rights reserved.{0}{0}",
                Environment.NewLine, IronRuby.CurrentVersion.DisplayVersion, RubyContext.MakeRuntimeDesriptionString());
        }

        protected override int? TryInteractiveAction() {
            try {
                return base.TryInteractiveAction();
            } catch (SystemExit e) {
                return e.Status;
            }
        }

        // overridden to set the default encoding to -KX
        protected override int Run() {
            StartupTrace.Mark("command line runs (preludes and program next)");
            // Kernel#chomp, #chop, #sub and #gsub exist only under -n and -p, which is what
            // `Kernel.private_instance_methods(false)` is asked to show; so they are added here,
            // where the options are known, rather than declared with [RubyMethod].
            if (((RubyContext)Language).RubyOptions.LoopOverInput) {
                InputLoopOps.Define((RubyContext)Language);
            }

            if (((RubyContext)Language).RubyOptions.ScriptSwitches) {
                int? status = ProcessScriptSwitches((RubyContext)Language);
                if (status.HasValue) {
                    return status.Value;
                }
            }

            // A script argument of "-" says to read the program from stdin, and is how the CRuby
            // test suite runs a program in a child process; ARGV is what follows it. The options
            // parser gives "-" when there is neither -e nor a script and stdin is not a terminal
            // (at one it gives irb), so `ironruby` alone reads a piped program as `ruby` does. A
            // host that skips the parser and gives neither still gets stdin when it is redirected.
            if (Options.Command == null &&
                (Options.FileName == "-" || (Options.FileName == null && System.Console.IsInputRedirected))) {
                // The program is read as bytes: a magic comment may say they are not UTF-8, and
                // decoding them before the parser has seen it mangles them.
                var program = new MemoryStream();
                using (var stdin = System.Console.OpenStandardInput()) {
                    stdin.CopyTo(program);
                }
                // a program read from stdin has its #!...ruby line's switches taken as a file's are
                string shebang = StdinShebang(program.GetBuffer(), (int)program.Length);
                if (shebang != null) {
                    int? status = ApplyShebangSwitches(shebang, "-");
                    if (status.HasValue) {
                        return status.Value;
                    }
                }
                byte[] programBytes = program.ToArray();
                // what follows an __END__ in it is DATA, read from STDIN (RubyOps.SetDataConstant)
                ((RubyContext)Language).StandardInputProgram = programBytes;
                return RunFile(Engine.CreateScriptSource(new BinaryContentProvider(programBytes), "-",
                    GetSourceCodeEncoding(), SourceCodeKind.File));
            }

            return base.Run();
        }

        // The program's first line, if it is a #! line that names ruby.
        internal static string StdinShebang(byte[]/*!*/ bytes, int length) {
            if (length < 2 || bytes[0] != '#' || bytes[1] != '!') {
                return null;
            }
            int end = Array.IndexOf(bytes, (byte)'\n', 0, length);
            string line = Encoding.Latin1.GetString(bytes, 0, end < 0 ? length : end).TrimEnd('\r');
            return (line.IndexOf("ruby", StringComparison.Ordinal) >= 0 || RubyUtils.ShebangNamesIronRuby(line)) ? line : null;
        }

        /// <summary>
        /// -s: the leading arguments that look like switches are taken out of ARGV and become
        /// global variables, -name as $name = true and -name=value as $name = "value", with the
        /// dashes after the first one turned into underscores. The first argument that is not a
        /// switch ends them, and so does "--", which is removed as well (MRI's process_sflag).
        /// Returns the exit status when a switch cannot name a global variable.
        /// </summary>
        private int? ProcessScriptSwitches(RubyContext/*!*/ context, string/*!*/ programName = "ruby") {
            RubyArray argv = context.InputProvider.CommandLineArguments;
            int consumed = 0;
            while (consumed < argv.Count) {
                string arg = argv[consumed] is MutableString str ? str.ToString() : argv[consumed] as string;
                if (arg == null || !arg.StartsWith("-", StringComparison.Ordinal)) {
                    break;
                }
                consumed++;
                if (arg == "--") {
                    break;
                }

                string name = arg.Substring(1);
                object value = true;
                int eq = name.IndexOf('=');
                if (eq >= 0) {
                    value = MutableString.Create(name.Substring(eq + 1), context.RubyOptions.LocaleEncoding);
                    name = name.Substring(0, eq);
                }
                foreach (char c in name) {
                    if (c != '-' && c != '_' && !Char.IsLetterOrDigit(c)) {
                        Console.Write(String.Format("{0}: invalid name for global variable - -{1} (NameError)\n", programName, name), Style.Error);
                        return 1;
                    }
                }
                context.SetGlobalVariable(null, name.Replace('-', '_'), value);
            }
            argv.RemoveRange(0, consumed);
            return null;
        }

        // The main script's top level, or -e's, runs as a required file's does (RubyContext.CompilationThreshold).
        protected override int RunFile(ScriptSource source) {
            Loader.EnterFile();
            try {
                return base.RunFile(source);
            } finally {
                Loader.ExitFile();
            }
        }

        protected override int RunFile(string fileName) {
            // A script that cannot be read is a LoadError in MRI, reported without a backtrace:
            // "ruby: No such file or directory -- x (LoadError)".
            string scriptPath = RubyUtils.CanonicalizePath(fileName);
            if (Directory.Exists(scriptPath) || !File.Exists(scriptPath)) {
                string reason = Directory.Exists(scriptPath) ? "Is a directory" : "No such file or directory";
                Console.Write(String.Format("ruby: {0} -- {1} (LoadError)\n", reason, fileName), Style.Error);
                return 1;
            }

            var options = ((RubyContext)Language).RubyOptions;
            string shebang;
            if (!HasRubyScript(scriptPath, options.SkipToRubyShebang, out shebang)) {
                Console.Write(String.Format("{0}: no Ruby script found in input (LoadError)\n", fileName), Style.Error);
                return 1;
            }

            int? status = ApplyShebangSwitches(shebang, fileName);
            if (status.HasValue) {
                return status.Value;
            }

            return RunFile(Engine.CreateScriptSourceFromFile(RubyUtils.CanonicalizePath(fileName), GetSourceCodeEncoding()));
        }

        /// <summary>
        /// The switches on the script's #!...ruby line count as if given on the command line (MRI's moreswitches), read
        /// before the script is parsed: the -n/-p loop, -l, -a, the verbosity and $DEBUG remake the options; -s, which the
        /// script's own arguments depend on, is taken here. Returns the exit status when a -s switch is refused, which MRI
        /// reports under the script's name.
        /// </summary>
        private int? ApplyShebangSwitches(string shebang, string/*!*/ scriptName) {
            var options = ((RubyContext)Language).RubyOptions;
            var lineSwitches = ScriptLineSwitches(shebang);
            if (lineSwitches.Count != 0) {
                var context = (RubyContext)Language;
                ApplyScriptLineKCode(context, options, lineSwitches);
                bool looped = options.LoopOverInput;
                context.ApplyScriptLineSwitches(lineSwitches);
                options = context.RubyOptions;
                if (options.LoopOverInput && !looped) {
                    InputLoopOps.Define(context);
                }
            }
            if (!options.ScriptSwitches && ShebangHasScriptSwitches(shebang)) {
                return ProcessScriptSwitches((RubyContext)Language, scriptName);
            }
            return null;
        }

        /// <summary>
        /// A -K on the #! line (MRI's prism_script_shebang_callback), unless the command line had one, which moreswitches
        /// puts back: Encoding.default_external becomes the letter's encoding when the command line named none, and the
        /// script is read in the external encoding's, the command line's -E if it had one (`ruby -Eiso-8859-1` with
        /// `#!ruby -Ke` reads the script as ISO-8859-1), as CRuby 4.0 does.
        /// </summary>
        internal static void ApplyScriptLineKCode(RubyContext/*!*/ context, RubyOptions/*!*/ options, Dictionary<string, object>/*!*/ lineSwitches) {
            object value;
            if (!lineSwitches.TryGetValue("DefaultEncoding", out value)) {
                return;
            }
            lineSwitches.Remove("DefaultEncoding");
            var encoding = (RubyEncoding)value;
            if (options.DefaultEncoding != null) {
                return;
            }
            if (String.IsNullOrEmpty(options.ExternalEncodingName)) {
                context.DefaultExternalEncoding = encoding;
                lineSwitches["DefaultEncoding"] = encoding;
            } else {
                lineSwitches["DefaultEncoding"] = context.GetRubyEncoding(options.ExternalEncodingName);
            }
        }

        /// <summary>
        /// Under -x, or when the script's own #! line does not name ruby, the program starts at
        /// the first #!...ruby line (prism skips to it); a script without one is a LoadError that
        /// MRI reports without a backtrace.
        /// </summary>
        private static bool HasRubyScript(string/*!*/ path, bool skipToRubyShebang, out string shebang) {
            shebang = null;
            try {
                using (var reader = new StreamReader(path, Encoding.Latin1)) {
                    string line = reader.ReadLine();
                    if (line == null || !line.StartsWith("#!", StringComparison.Ordinal)) {
                        if (!skipToRubyShebang) {
                            return true;
                        }
                    } else if (line.IndexOf("ruby", StringComparison.Ordinal) >= 0 || RubyUtils.ShebangNamesIronRuby(line)) {
                        shebang = line;
                        return true;
                    }
                    while ((line = reader.ReadLine()) != null) {
                        if (line.StartsWith("#!", StringComparison.Ordinal) && line.IndexOf("ruby", StringComparison.Ordinal) >= 0) {
                            shebang = line;
                            return true;
                        }
                    }
                    return false;
                }
            } catch (IOException) {
                return true;
            } catch (UnauthorizedAccessException) {
                return true;
            }
        }

        /// <summary>
        /// The options the switches after "ruby" on a #! line set, of those that remake the options (-s aside): -n, -p, -l
        /// and -a, -w and -W with its level, -v (which sets $VERBOSE and prints nothing: the version has been printed or
        /// not by then), -d, and -K's encoding (as "DefaultEncoding", see ApplyScriptLineKCode; the letter after -K is
        /// taken whatever it is, as proc_K_option takes it). A word that is no switch is passed over, as MRI's moreswitches
        /// does.
        /// </summary>
        internal static Dictionary<string, object>/*!*/ ScriptLineSwitches(string shebang) {
            var result = new Dictionary<string, object>();
            int ruby = (shebang != null) ? shebang.IndexOf("ruby", StringComparison.Ordinal) : -1;
            if (ruby < 0) {
                return result;
            }
            foreach (string word in shebang.Substring(ruby + 4).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)) {
                if (word.Length < 2 || word[0] != '-' || word[1] == '-') {
                    continue;
                }
                for (int i = 1; i < word.Length; i++) {
                    char c = word[i];
                    if (c == 'n') {
                        result["LoopOverInput"] = true;
                    } else if (c == 'p') {
                        result["LoopOverInput"] = true;
                        result["PrintEachLine"] = true;
                    } else if (c == 'l') {
                        result["ChopLines"] = true;
                    } else if (c == 'a') {
                        result["AutoSplit"] = true;
                    } else if (c == 'w' || c == 'v') {
                        result["Verbosity"] = 2;
                    } else if (c == 'K') {
                        if (i + 1 < word.Length) {
                            char letter = word[++i];
                            RubyEncoding encoding = (letter == 'a' || letter == 'A' || letter == 'n' || letter == 'N')
                                ? RubyEncoding.Binary : RubyEncoding.GetEncodingByNameInitial(letter);
                            if (encoding != null) {
                                result["DefaultEncoding"] = encoding;
                            }
                        }
                    } else if (c == 'i') {
                        // -i[extension]: the rest of the word (`#!ruby -pi.bak`, test_argf's test_inplace_bug_17117)
                        result["InplaceMode"] = word.Substring(i + 1);
                        break;
                    } else if (c == 'd') {
                        result["DebugVariable"] = true;
                        result["Verbosity"] = 2;
                    } else if (c == 'W') {
                        // -W:category, the rest of the word, is no level: MRI has set the warning categories up before
                        // it reads the #! line, so it changes nothing, $VERBOSE included (`#!ruby -W:deprecated` leaves
                        // both false)
                        if (i + 1 < word.Length && word[i + 1] == ':') {
                            break;
                        }
                        char level = (i + 1 < word.Length) ? word[i + 1] : '2';
                        if (level >= '0' && level <= '2') {
                            result["Verbosity"] = level - '0';
                            if (i + 1 < word.Length) {
                                i++;
                            }
                        } else {
                            result["Verbosity"] = 2;
                        }
                    } else if (c != 's') {
                        // the rest of the word belongs to a switch taken nowhere here (-x, -K, -E, -I...)
                        break;
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Whether the switches after "ruby" on a #! line include -s, alone ("-s"), among other
        /// single-letter flags ("-ws") or before a switch that takes an argument ("-si.bak").
        /// </summary>
        internal static bool ShebangHasScriptSwitches(string shebang) {
            if (shebang == null) {
                return false;
            }
            int ruby = shebang.IndexOf("ruby", StringComparison.Ordinal);
            if (ruby < 0) {
                return false;
            }
            foreach (string word in shebang.Substring(ruby + 4).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)) {
                if (word.Length < 2 || word[0] != '-' || word[1] == '-') {
                    continue;
                }
                // read as ScriptLineSwitches reads the word: an -s before a switch that takes the rest
                // of it counts (`-si.bak`, `-sKu`), an "s" inside that rest does not (`-i.bs`, `-xs`)
                for (int i = 1; i < word.Length; i++) {
                    char c = word[i];
                    if (c == 's') {
                        return true;
                    } else if (c == 'K') {
                        // -K takes one letter
                        i++;
                    } else if (c == 'W') {
                        // -W takes a level (0, 1 or 2) or a :category, which is the rest of the word
                        if (i + 1 < word.Length && word[i + 1] == ':') {
                            break;
                        }
                        if (i + 1 < word.Length && word[i + 1] >= '0' && word[i + 1] <= '2') {
                            i++;
                        }
                    } else if ("acdlnpvwy".IndexOf(c) < 0) {
                        break;
                    }
                }
            }
            return false;
        }

        protected override ScriptCodeParseResult GetCommandProperties(string code) {
            return CreateCommandSource(code, SourceCodeKind.InteractiveCode, "(ir)").GetCodeProperties(Engine.GetCompilerOptions(ScriptScope));
        }

        protected override void ExecuteCommand(string/*!*/ command) {
            ExecuteCommand(CreateCommandSource(command, SourceCodeKind.InteractiveCode, "(ir)"));
        }

        protected override int RunCommand(string/*!*/ command) {
            // -n and -p: prism wraps the loop around the parsed program itself (PrismAstBridge).
            byte[] raw = GetRawCommandBytes(command);
            if (raw != null) {
                return RunFile(Engine.CreateScriptSource(new BinaryContentProvider(raw), "-e", GetSourceCodeEncoding(), SourceCodeKind.Statements));
            }

            return RunFile(CreateCommandSource(command, SourceCodeKind.Statements, "-e"));
        }

        /// <summary>
        /// The bytes the -e arguments were given as, when .NET could not decode them as UTF-8 and
        /// put U+FFFD in their place: `-e "# encoding: big5..."` holds Big5 bytes, which only the
        /// magic comment can make sense of. On Linux the process's own command line has them.
        /// Null when there is nothing to recover or it cannot be done.
        /// </summary>
        private static byte[] GetRawCommandBytes(string/*!*/ command) {
            if (command.IndexOf('\uFFFD') < 0) {
                return null;
            }
            var args = ReadProcessArguments();
            if (args == null) {
                return null;
            }

            var joined = new List<byte>();
            bool any = false;
            for (int i = 0; i < args.Count; i++) {
                byte[] arg = args[i];
                byte[] code = null;
                if (arg.Length == 2 && arg[0] == '-' && arg[1] == 'e' && i + 1 < args.Count) {
                    code = args[++i];
                } else if (arg.Length > 2 && arg[0] == '-' && arg[1] == 'e') {
                    code = new byte[arg.Length - 2];
                    Array.Copy(arg, 2, code, 0, code.Length);
                } else if (arg.Length == 2 && arg[0] == '-' && arg[1] == '-') {
                    break;
                }
                if (code != null) {
                    if (any) {
                        joined.Add((byte)'\n');
                    }
                    joined.AddRange(code);
                    any = true;
                }
            }

            byte[] result = joined.ToArray();
            return any && Encoding.UTF8.GetString(result) == command ? result : null;
        }

        /// <summary>
        /// The process's command line as the bytes it was given (on Linux, /proc/self/cmdline), which .NET has decoded as
        /// UTF-8, U+FFFD in place of what is none. Null where it cannot be read.
        /// </summary>
        internal static List<byte[]> ReadProcessArguments() {
            try {
                const string cmdline = "/proc/self/cmdline";
                if (!File.Exists(cmdline)) {
                    return null;
                }
                byte[] data = File.ReadAllBytes(cmdline);
                var args = new List<byte[]>();
                int start = 0;
                for (int i = 0; i < data.Length; i++) {
                    if (data[i] == 0) {
                        var arg = new byte[i - start];
                        Array.Copy(data, start, arg, 0, arg.Length);
                        args.Add(arg);
                        start = i + 1;
                    }
                }
                return args;
            } catch (IOException) {
                return null;
            } catch (UnauthorizedAccessException) {
                return null;
            }
        }

        private ScriptSource/*!*/ CreateCommandSource(string/*!*/ command, SourceCodeKind kind, string/*!*/ sourceUnitId) {
            var encoding = GetSourceCodeEncoding();
            return Engine.CreateScriptSource(new BinaryContentProvider(encoding.GetBytes(command)), sourceUnitId, encoding, kind);
        }

        private Encoding/*!*/ GetSourceCodeEncoding() {
            // UTF-8, not US-ASCII: the command is already a decoded .NET string, and turning it
            // back into bytes through US-ASCII replaced every non-ASCII character with a question
            // mark. `ir -e 'p "αΣ".bytes'` printed [63, 63] while the same script in a file
            // printed the four UTF-8 bytes. UTF-8 is also what the source unit's encoding resolves
            // to further down when no magic comment says otherwise, so this only stops -e from
            // being the one input path that loses bytes before the parser ever sees them.
            // (Ruby 2.0 made UTF-8 the default script encoding; only -K overrides it.)
            return (((RubyContext)Language).RubyOptions.DefaultEncoding ?? RubyEncoding.UTF8).Encoding;
        }
        
        protected override Scope/*!*/ CreateScope() {
            Scope scope = base.CreateScope();
            RubyOps.ScopeSetMember(scope, "iron_ruby", Engine);
            return scope;
        }

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "signal")]
        private static extern IntPtr SysSignal(int signal, IntPtr handler);

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "raise")]
        private static extern int SysRaise(int signal);

        protected override void UnhandledException(Exception e) {
            // Kernel#at_exit can access $!. So we need to publish the uncaught exception
            ((RubyContext)Language).CurrentException = e;

            // A SignalException that nobody rescued is not a program error: MRI puts the
            // default disposition back and re-raises the signal, so the process dies the way
            // it would have if the signal had never been turned into an exception. Reporting
            // it instead would tell the parent "exited with 1" where it is watching for
            // "killed by SIGTERM", which is what every Process::Status predicate is about.
            // The at_exit handlers still run first, and an Interrupt is reported as well.
            var context = (RubyContext)Language;
            int signal = GetSignalToRaise(e);
            if (signal > 0) {
                try {
                    context.RunShutdownHandlers();
                } catch (Exception) {
                    // the handlers report their own failures
                }
                if (signal == SignalInterrupt) {
                    ReportError(Engine.GetService<ExceptionOperations>().FormatException(e));
                }
                RaiseSignal(signal);
                return;
            }

            // MRI runs the at_exit handlers first and reports the exception after them - except
            // for a script that does not parse, which is reported as it is parsed.
            if (!(e is SystemExit) && !context.MainScriptFailedToParse) {
                try {
                    context.RunShutdownHandlers();
                } catch (Exception) {
                    // the handlers report their own failures
                }
            }

            // The report already ends in a newline; the base class adds another.
            ReportError(Engine.GetService<ExceptionOperations>().FormatException(e));
        }

        /// <summary>
        /// MRI's error_print writes the report with rb_write_error_str: to $stderr, so to the file
        /// a STDERR.reopen pointed it at. The host's console writes to the standard error it
        /// opened at startup - a copy of descriptor 2 that a reopen leaves where it was - so a
        /// child told to `STDERR.reopen(STDOUT)` reported its error where its parent never saw
        /// it. The console is still the way out when $stderr cannot take the report.
        /// </summary>
        private void ReportError(string/*!*/ report) {
            var context = (RubyContext)Language;
            var stderr = context.StandardErrorOutput;
            if (stderr != null) {
                try {
                    Engine.Operations.InvokeMember(stderr, "write", MutableString.Create(report, RubyEncoding.UTF8));
                    Flush(stderr);
                    return;
                } catch (Exception) {
                    // a closed or broken $stderr: fall back to the console
                }
            }
            Console.Write(report, Style.Error);
        }

        private const int SignalInterrupt = 2;

        /// <summary>The number of the signal an uncaught SignalException stands for, or 0.</summary>
        private int GetSignalToRaise(Exception/*!*/ e) {
            if (Path.DirectorySeparatorChar != '/') {
                return 0;
            }

            var context = (RubyContext)Language;

            // SignalException and its #signo both live in the library assembly, which this one
            // cannot reference, so both are reached through the object model instead.
            bool isSignal = false;
            for (var cls = context.GetClassOf(e); cls != null; cls = cls.SuperClass) {
                if (cls.Name == "SignalException") {
                    isSignal = true;
                    break;
                }
            }
            if (!isSignal) {
                return 0;
            }

            object number;
            try {
                number = Engine.Operations.InvokeMember(e, "signo");
            } catch (Exception) {
                return 0;
            }
            return (number is int && (int)number > 0) ? (int)number : 0;
        }

        private void RaiseSignal(int signal) {
            var context = (RubyContext)Language;
            Flush(context.StandardOutput);
            Flush(context.StandardErrorOutput);
            SysSignal(signal, IntPtr.Zero);   // SIG_DFL
            SysRaise(signal);
        }

        private void Flush(object io) {
            if (io == null) {
                return;
            }
            try {
                Engine.Operations.InvokeMember(io, "flush");
            } catch (Exception) {
                // nothing useful to do while the process is on its way out
            }
        }

        protected override void Shutdown() {
            try {
                Engine.Runtime.Shutdown();
            } catch (SystemExit e) {
                // Kernel#at_exit runs during shutdown, and it can set the exitcode by calling exit
                ExitCode = e.Status;
            }
        }
    }
}
