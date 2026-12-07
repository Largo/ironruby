// Ruby -> a saved .NET assembly whose IL is the compiled Ruby.
//
//   IronRuby.Aot compile -o out/app.dll main.rb [lib.rb ...] [--prelude]
//
// 1. Each file is parsed and transformed to IronRuby's DLR expression tree, exactly as `ir`
//    would; every `def' body (which IronRuby otherwise compiles lazily from the AST at the first
//    call) is transformed too, with its declaring scope and module as lambda parameters.
// 2. A rewriter removes what a saved assembly cannot hold: every live object the tree embeds
//    becomes a static field initialized at load time from an expression that re-creates it, and
//    every dynamic call site becomes a static CallSite<T> field whose binder is re-created.
// 3. The ported System.Core LambdaCompiler (ExpressionCompiler/) compiles the rewritten trees
//    into static methods of a PersistedAssemblyBuilder type, which is saved with an entry point.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using IronRuby.Aot.Runtime;
using IronRuby.Runtime.Precompiled;
using IronRuby.Builtins;
using IronRuby.Compiler;
using IronRuby.Compiler.Ast;
using Expression = System.Linq.Expressions.Expression;
using MethodDefinition = IronRuby.Compiler.Ast.MethodDefinition;
using ModuleDefinition = IronRuby.Compiler.Ast.ModuleDefinition;
using LocalVariable = IronRuby.Compiler.Ast.LocalVariable;
using ExpressionCompiler = IronRuby.Aot.Compiler.ExpressionCompiler;
using IronRuby.Runtime;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting;
using Microsoft.Scripting.Runtime;

namespace IronRuby.Aot {
    internal sealed class AotCompiler {
        private readonly RubyContext _context;
        private readonly PersistedAssemblyBuilder _assembly;
        // the type the current file's methods and constant fields go to: one per file in a library, so that
        // loading a file's code loads only that file's fields (RubyStartup<i>)
        private TypeBuilder _type;
        private readonly ModuleBuilder _module;
        private readonly List<KeyValuePair<FieldBuilder, Expression>> _constants = new();
        private readonly Dictionary<object, Expression> _constantFields = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<FieldInfo, bool> _siteFieldsUnused = new();
        private readonly Dictionary<string, string> _frameOwners = new();
        private readonly List<string> _entryPoints = new();
        private readonly List<MethodBuilder> _entryMethods = new();
        // per file, method name -> (IL offset, line) pairs, in emit order: the startup library's line table, one per file so
        // that formatting a frame decodes only its own file's (the whole table of a library of the tools' files is ~3 MB)
        private readonly List<Dictionary<string, List<int>>> _lines = new();
        private Dictionary<object, FieldInfo> _wellKnownStatics;
        private int _fieldCounter;
        public readonly Dictionary<string, int> Stats = new();

        /// <summary>
        /// A library rather than a program: no main file and no entry point; the files are listed in a
        /// PrecompiledFilesAttribute with the hashes of their sources, for IronRuby's loader to pick up
        /// (IronRuby.Startup.dll, see PrecompiledCode.TryRegisterStartupLibrary).
        /// </summary>
        public readonly bool Library;

        /// <summary>A library's "name=mvid" of the host assemblies it is compiled for (see PrecompiledFilesAttribute.Assemblies).</summary>
        public string[] DependencyIds;

        /// <summary>
        /// A library's IronRuby tree, which all its files are in, and where that is from the directory the library goes to.
        /// Paths under it that the code holds (__FILE__, a block's or a method's file) are compiled as calls of
        /// PrecompiledCode.Rooted, so that a copy of the tree elsewhere runs them with its own paths.
        /// </summary>
        public string Root, RootFromLibrary;

        // a path under Root in something other than a string constant (a symbol, a frozen string's bytes): the library
        // then only runs from where it was compiled
        private bool _unrelocatable;
        // compiling an eval's text (CompileEvals), not a file
        private bool _compilingEval;
        private readonly Dictionary<string, Expression> _rootedStrings = new();

        private string RootPrefix => Root == null ? null : Root + "/";

        private bool IsRooted(string s) => RootPrefix != null && s != null && s.Contains(RootPrefix, StringComparison.Ordinal);

        /// <summary>A string that may hold a path under Root: as is, or rebased onto the run-time tree.</summary>
        private Expression StringExpression(string s) {
            if (!IsRooted(s)) {
                return Expression.Constant(s, typeof(string));
            }
            Count("paths moved with the tree");
            return Expression.Call(typeof(PrecompiledCode).GetMethod("Rooted"),
                Expression.Constant(s.Replace(RootPrefix, PrecompiledCode.RootMarker.ToString()), typeof(string)));
        }

        // in the code itself, once per file and string: a lazily set static field
        private Expression RootedStringField(string s) {
            if (!_rootedStrings.TryGetValue(s, out var field)) {
                _rootedStrings[s] = field = NewField(typeof(string), StringExpression(s), "path");
            }
            return field;
        }

        private void CheckUnrelocatable(string what, string text) {
            if (IsRooted(text)) {
                _unrelocatable = true;
                Count("UNRELOCATABLE: a path under the tree in a " + what);
            }
        }

        public AotCompiler(RubyContext context, string assemblyName, bool library = false) {
            _context = context;
            Library = library;
            _assembly = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
            var module = _module = _assembly.DefineDynamicModule(assemblyName);
            _type = module.DefineType(library ? "RubyStartup0" : "RubyProgram", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
        }

        private void Count(string what, int n = 1) {
            Stats.TryGetValue(what, out int c);
            Stats[what] = c + n;
        }

        #region Driver

        public void Compile(string mainFile, IList<string> files, string outputPath) {
            var paths = files.Select(Path.GetFullPath).ToArray();
            if (Library) {
                IronRuby.Aot.Compiler.LambdaCompiler.LineRecorder = (method, offset, line) => {
                    var lines = _lines[_lines.Count - 1];
                    if (!lines.TryGetValue(method, out var list)) lines[method] = list = new List<int>();
                    // one entry per offset: the last sequence point emitted there wins
                    if (list.Count >= 2 && list[list.Count - 2] == offset) { list[list.Count - 1] = line; return; }
                    list.Add(offset); list.Add(line);
                };
            }
            if (Library && LoopMethodsJitted) {
                IronRuby.Aot.Compiler.LambdaCompiler.MethodImplFlags = lambda => {
                    if (!IsMethodOrBlock(lambda) || !LoopFinder.HasLoop(lambda)) return MethodImplAttributes.IL;
                    Count("methods and blocks with a loop left to the JIT (AggressiveOptimization)");
                    return MethodImplAttributes.AggressiveOptimization;
                };
            }
            // see LargeMethodsJittedOver: a method or block that large, as a file's top level (below)
            var fileMethods = new List<MethodBuilder>();
            var tooLarge = new HashSet<int>();
            if (Library && LargeMethodsJittedOver > 0) {
                IronRuby.Aot.Compiler.LambdaCompiler.MethodCompiled = method => {
                    fileMethods.Add(method);
                    int size = method.GetILGenerator().ILOffset;
                    if (size < LargeMethodsJittedOver) return;
                    method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
                    Count("methods and blocks too large for ReadyToRun code on arm64, left to the JIT (AggressiveOptimization)");
                    Console.Error.WriteLine($"too large for ReadyToRun code, left to the JIT: {method.Name} ({size:N0} bytes of IL)");
                };
            }
            // each file parsed first: the frame labels of one file's methods depend on what the others do with its modules
            var parsed = new List<(string Path, SourceUnit Unit, RubyCompilerOptions Options, SourceUnitTree Ast)>();
            var extended = new HashSet<string>();
            foreach (var path in paths) {
                var unit = _context.CreateFileUnit(path);
                bool isMain = mainFile != null && path == Path.GetFullPath(mainFile);
                var options = new RubyCompilerOptions() { FactoryKind = isMain ? TopScopeFactoryKind.Main : TopScopeFactoryKind.File };
                var tree = IronRuby.Prism.PrismAstBridge.Parse(unit, options, ErrorSink.Default);
                if (tree == null) throw new InvalidOperationException("syntax error in " + path);
                // a library leaves out a file whose compiled code would not do what its source does; requiring it then
                // compiles it from source, as without the library
                if (Library && UnsupportedFinder.Find(tree) is string why) {
                    LeftOut.Add((path, why));
                    Console.Error.WriteLine($"left out {path}: {why}");
                    continue;
                }
                parsed.Add((path, unit, options, tree));
                new ExtendWalker(extended).Walk(tree);
            }
            paths = parsed.Select(f => f.Path).ToArray();
            var units = parsed.Select(f => f.Unit).ToArray();
            var unitOptions = parsed.Select(f => f.Options).ToArray();
            var asts = parsed.Select(f => f.Ast).ToArray();
            parsed.Clear();
            for (int i = 0; i < paths.Length; i++) {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                // file i's methods are RubyStartup<i>'s, and so is its line table (DefineLineTable)
                _lines.Add(new Dictionary<string, List<int>>());
                if (Library && i > 0) {
                    _type = _module.DefineType("RubyStartup" + i, TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
                    // a field of another file's type would load that type too
                    _constantFields.Clear();
                    _rootedStrings.Clear();
                    _boxedLiterals.Clear();
                }
                var unit = units[i];
                var options = unitOptions[i];
                var ast = asts[i];
                asts[i] = null;
                new FrameLabelWalker(_frameOwners, _context, extended).Walk(ast);
                var lambda = _context.TransformTree<Func<RubyScope, object, object>>(ast, unit, options);

                var rewritten = (LambdaExpression)Rewrite(lambda);
                if (SplitTopLevelOver > 0) rewritten = SplitTopLevel(rewritten);
                // the name is what the backtrace builder decodes into "file:line:in '<main>'"
                var method = _type.DefineMethod(lambda.Name, MethodAttributes.Public | MethodAttributes.Static);
                _entryPoints.Add(lambda.Name);
                _entryMethods.Add(method);
                ExpressionCompiler.CompileToMethod(rewritten, method);
                // see LargeMethodsJittedOver
                int topLevelSize = method.GetILGenerator().ILOffset;
                if (LargeMethodsJittedOver > 0 && topLevelSize >= LargeMethodsJittedOver) {
                    method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
                    if (Library) {
                        // Left to the JIT, a top level this large costs more than the library saves on it (prism/node.rb's,
                        // 934 KB of IL, made irb 850 ms slower than with the file compiled from source; measured on x64): the
                        // file is left out, and its methods' code too (crossgen2 skips them; their IL stays, never run).
                        foreach (var m in fileMethods) m.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
                        tooLarge.Add(i);
                        string why = $"its top level is {topLevelSize:N0} bytes of IL, too large for ReadyToRun code on arm64, and more than it saves left to the JIT";
                        LeftOut.Add((paths[i], why));
                        Console.Error.WriteLine($"left out {paths[i]}: {why}");
                    } else {
                        Count("top levels too large for ReadyToRun code on arm64, left to the JIT (AggressiveOptimization)");
                    }
                }
                fileMethods.Clear();
                if (Library) {
                    DefineLineTable(_lines[i]);
                    _type.CreateType();
                }
                Console.Error.WriteLine($"compiled {paths[i]} in {sw.ElapsedMilliseconds} ms");
                if (Environment.GetEnvironmentVariable("IR_AOT_CHECK_BRANCHES") == "1") CheckBranches();
            }

            if (Library && Evals != null) {
                CompileEvals(paths.Length, extended);
            }

            // load-time initialization of the constants, in chunks to keep methods a sane size
            const int ChunkSize = 200;
            int chunks = 0;
            for (int start = 0; start < _constants.Count; start += ChunkSize, chunks++) {
                var assigns = _constants.Skip(start).Take(ChunkSize)
                    .Select(kv => (Expression)Expression.Assign(Expression.Field(null, kv.Key), kv.Value)).ToList();
                assigns.Add(Expression.Empty());
                var init = Expression.Lambda<Action>(Expression.Block(assigns), "__init" + chunks, null);
                ExpressionCompiler.CompileToMethod(init, _type.DefineMethod("__init" + chunks, MethodAttributes.Public | MethodAttributes.Static));
            }

            if (Library) {
                if (chunks != 0) throw new NotSupportedException("a startup library initializes its constants lazily");
                IronRuby.Aot.Compiler.LambdaCompiler.LineRecorder = null;
                IronRuby.Aot.Compiler.LambdaCompiler.MethodImplFlags = null;
                IronRuby.Aot.Compiler.LambdaCompiler.MethodCompiled = null;
                // the files relative to the tree, if they are in it
                var recorded = paths.Select(p => RootPrefix != null && p.StartsWith(RootPrefix, StringComparison.Ordinal) ? p.Substring(RootPrefix.Length) : p).ToArray();
                DefineStartupIndex(new CustomAttributeBuilder(
                    typeof(PrecompiledFilesAttribute).GetConstructors()[0],
                    // a file left out after it was compiled (tooLarge) has no hash: its code is not used
                    new object[] { recorded, _entryPoints.ToArray(), paths.Select((p, i) => tooLarge.Contains(i) ? null : PrecompiledCode.HashFile(p)).ToArray(), DependencyIds ?? new string[0],
                        Root, RootFromLibrary, !_unrelocatable }));
                Count("line table: methods", _lines.Sum(f => f.Count));
                Count("line table: entries", _lines.Sum(f => f.Values.Sum(l => l.Count / 2)));
                Save(outputPath, PEHeaderBuilder.CreateLibraryHeader(), default);
                return;
            }

            // Main(string[] args) => AotRuntime.Main(typeof(RubyProgram), args)
            var main = _type.DefineMethod("Main", MethodAttributes.Public | MethodAttributes.Static, typeof(int), new[] { typeof(string[]) });
            var il = main.GetILGenerator();
            il.Emit(OpCodes.Ldtoken, _type);
            il.Emit(OpCodes.Call, typeof(Type).GetMethod("GetTypeFromHandle"));
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, typeof(AotRuntime).GetMethod("Main"));
            il.Emit(OpCodes.Ret);
            main.SetCustomAttribute(new CustomAttributeBuilder(typeof(RubyStackTraceHiddenAttribute).GetConstructor(Type.EmptyTypes), new object[0]));

            _type.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(AotProgramAttribute).GetConstructors()[0],
                new object[] { Path.GetFullPath(mainFile), paths, _entryPoints.ToArray(), chunks, SearchPaths }));
            _type.CreateType();

            Count("constant fields initialized at load time", _constants.Count);
            Count("init chunks", chunks);

            Save(outputPath, PEHeaderBuilder.CreateExecutableHeader(), MetadataTokens.MethodDefinitionHandle(main.MetadataToken));
        }

        /// <summary>
        /// A method or block whose own code has a loop is left to the JIT (AggressiveOptimization: crossgen2 does not compile it,
        /// and the JIT compiles it optimized at its first call). ReadyToRun code is only replaced by optimized code after it has
        /// been called often enough, and never while it runs: a loop that runs long in a method called once - Kernel#loop,
        /// a fiber thread's loop - would run as ReadyToRun code to the end, calling every helper the JIT would have inlined.
        /// File and class bodies, which run once, keep their ReadyToRun code. IR_AOT_LOOP_JIT=1 turns this on.
        /// Off by default: it was off in effect from #246 on (the encoded frame names changed, and IsMethodOrBlock found none),
        /// and once that was fixed it made `gem list' take 10-11 s instead of 0.86: the JIT spent 10.5 s on a handful of these
        /// methods compiled FullOpts at their first call (optparse's parse_in_order block, 21 KB of IL; Gem::Version#<=>,
        /// String#each_line, about 10 KB each). A hot method of the library is compiled from source by then anyway
        /// (RubyMethodBody's tier-up, PrecompiledTierStub), and its loops get their OSR copies there.
        /// </summary>
        public bool LoopMethodsJitted = Environment.GetEnvironmentVariable("IR_AOT_LOOP_JIT") == "1";

        /// <summary>
        /// A method of at least this many bytes of IL - a file's top level, or a method or block (prism/serialize.rb's
        /// load_nodes, ~370 KB of IL, 1.6 MB of arm64 code) - is left to the JIT (AggressiveOptimization: crossgen2 does not
        /// compile it); 0 compiles every one. For an arm64 library (StartupCommand): RyuJIT's arm64 code for a method over
        /// 1 MB - ruby4.rb's top level is ~480 KB of IL and 2.1 MB of code - reaches the method's read-only data with
        /// adrp+add computed as if it knew the method's place in the image, which in a ReadyToRun image it does not: the
        /// 16-byte constants of its coalesced stores were read from its own instructions (crossgen2 10.0.15 and 11.0.0, osx
        /// and linux alike; the osx-arm64 archive of 58099b4e died on a Symbol made of them). The JIT at run time knows
        /// where the method is, and gets it right - but JITting a method this large costs more startup than the library
        /// saves (osx-arm64: `ir -e 1` 698 ms with it, 467 ms without), so SplitTopLevel comes first, and this is only
        /// what keeps a top level it could not split correct - in a program. A library leaves such a file out instead
        /// (prism/node.rb's top level, 934 KB of IL with its class bodies, which SplitTopLevel does not split: left to the JIT,
        /// irb took 850 ms more, measured on x64), so it is compiled from source as without the library. The methods and
        /// blocks this large are run seldom if at all (load_nodes is CRuby's branch of an `if RUBY_ENGINE == "ruby"`; IronRuby
        /// runs the other), so the JIT's cost is not paid at startup.
        /// </summary>
        public int LargeMethodsJittedOver;

        /// <summary>
        /// A file's top level of more than this many expression nodes (not counting the methods and blocks it defines, which
        /// are methods of their own) is split into nested lambdas of about SplitChunkNodes each, called in order: see
        /// SplitTopLevel. 0 splits none.
        /// </summary>
        public int SplitTopLevelOver;
        public int SplitChunkNodes = 1500;

        /// <summary>
        /// Splits the statements of a large top level into chunks, each a nested lambda the top level calls in turn: one
        /// method per chunk, so that no method's code is over 1 MB (LargeMethodsJittedOver says why that matters on arm64:
        /// ruby4.rb's top level alone is 2.1 MB of arm64 code). The chunks share the top level's variables through the
        /// closure the compiler gives any nested lambda, as a block's code does. A statement that jumps out of itself (a
        /// top-level `return`, which goes to the top level's return label) cannot move into a lambda, and stays where it
        /// is, between chunks. The chunks are unnamed, so a backtrace leaves them out; a frame of the top level itself
        /// then has no line of the statements they hold: only an error raised by the top level of a file this large while
        /// it loads (in the library, ruby4.rb's) would show it.
        /// </summary>
        private LambdaExpression SplitTopLevel(LambdaExpression lambda) {
            var block = LargestBlockFinder.Find(lambda.Body);
            if (block == null || block.Type != typeof(void)) return lambda;
            var sizes = block.Expressions.Select(NodeCounter.Count).ToList();
            if (sizes.Sum() <= SplitTopLevelOver) return lambda;
            // the top level's return label (TransformTree's lambda body is Label(return, ...)): a statement may jump there,
            // which from a chunk becomes: note the value, leave the chunk, and jump on from the top level after it
            var returnLabel = (lambda.Body as LabelExpression)?.Target;
            ParameterExpression returned = null, returnValue = null;
            var statements = new List<Expression>();
            var chunk = new List<Expression>();
            bool chunkReturns = false;
            long chunkSize = 0;
            void Flush() {
                if (chunk.Count == 0) return;
                Count("top-level chunks (SplitTopLevel)");
                var end = Expression.Label("chunk_end");
                System.Linq.Expressions.BlockExpression body;
                if (chunkReturns) {
                    // A return jumps to chunk_returned, where the flag is set: set at the jump, it stayed set when
                    // an ensure clause on the way out raised and a rescue in the same statement went on (`begin;
                    // begin; return; ensure; raise; end; rescue; end'), and the top level then returned after the
                    // chunk, skipping the rest of the file.
                    var returnedHere = Expression.Label("chunk_returned");
                    var statementsOfChunk = (System.Linq.Expressions.BlockExpression)new ReturnForwarder(returnLabel, returnValue, returnedHere)
                        .Visit(Expression.Block(typeof(void), chunk));
                    body = Expression.Block(typeof(void),
                        statementsOfChunk,
                        Expression.Goto(end),
                        Expression.Label(returnedHere),
                        Expression.Assign(returned, Expression.Constant(true)),
                        Expression.Label(end));
                } else {
                    chunk.Add(Expression.Label(end));
                    body = Expression.Block(typeof(void), chunk);
                }
                // a call of the delegate's Invoke, not Expression.Invoke, which the compiler inlines into the caller
                statements.Add(Expression.Call(Expression.Lambda<Action>(body), typeof(Action).GetMethod("Invoke")));
                if (chunkReturns) statements.Add(Expression.IfThen(returned, Expression.Return(returnLabel, returnValue)));
                chunk = new List<Expression>();
                chunkReturns = false;
                chunkSize = 0;
            }
            for (int i = 0; i < block.Expressions.Count; i++) {
                var e = block.Expressions[i];
                var outside = JumpFinder.TargetsOutside(e);
                bool returns = false;
                if (outside.Count > 0) {
                    if (returnLabel == null || returnLabel.Type == typeof(void) || outside.Any(t => t != returnLabel)) {
                        Count("top-level statements that jump out, left in place (SplitTopLevel)");
                        Flush();
                        statements.Add(e);
                        continue;
                    }
                    returned ??= Expression.Variable(typeof(bool), "#returned");
                    returnValue ??= Expression.Variable(returnLabel.Type, "#returnValue");
                    returns = true;
                }
                if (chunkSize > 0 && chunkSize + sizes[i] > SplitChunkNodes) Flush();
                // Only now, for the chunk the statement goes into: set before the Flush above, the flag went to the chunk
                // that Flush closed and was cleared with it, and a returning statement that started a chunk kept its jump
                // to the top level's label, which the chunk's lambda does not define (LabelTargetUndefined).
                chunkReturns |= returns;
                chunk.Add(e);
                chunkSize += sizes[i];
            }
            Flush();
            var variables = block.Variables.ToList();
            if (returned != null) variables.AddRange(new[] { returned, returnValue });
            var split = Expression.Block(typeof(void), variables, statements);
            return Expression.Lambda(lambda.Type, new NodeReplacer(block, split).Visit(lambda.Body), lambda.Name, lambda.TailCall, lambda.Parameters);
        }

        /// <summary>In a chunk (SplitTopLevel): a jump to the top level's return label notes the value and leaves the chunk.</summary>
        private sealed class ReturnForwarder : ExpressionVisitor {
            private readonly LabelTarget _target, _end;
            private readonly ParameterExpression _value;

            public ReturnForwarder(LabelTarget target, ParameterExpression value, LabelTarget end) {
                _target = target; _value = value; _end = end;
            }

            protected override Expression VisitGoto(GotoExpression node) {
                if (node.Target != _target) return base.VisitGoto(node);
                return Expression.Block(typeof(void),
                    Expression.Assign(_value, node.Value != null ? Visit(node.Value) : Expression.Default(_value.Type)),
                    Expression.Return(_end));
            }

            protected override Expression VisitLambda<T>(Expression<T> node) => node;
            // the jump may be inside a node of IronRuby's that reduces to it
            protected override Expression VisitExtension(Expression node) =>
                node.CanReduce && JumpFinder.TargetsOutside(node).Contains(_target) ? Visit(node.Reduce()) : node;
        }

        /// <summary>The block with the most statements in a lambda's own code (not in the lambdas it has).</summary>
        private sealed class LargestBlockFinder : ExpressionVisitor {
            private System.Linq.Expressions.BlockExpression _best;

            public static System.Linq.Expressions.BlockExpression Find(Expression body) {
                var finder = new LargestBlockFinder();
                finder.Visit(body);
                return finder._best;
            }

            protected override Expression VisitBlock(System.Linq.Expressions.BlockExpression node) {
                if (_best == null || node.Expressions.Count > _best.Expressions.Count) _best = node;
                return base.VisitBlock(node);
            }

            protected override Expression VisitLambda<T>(Expression<T> node) => node;
            protected override Expression VisitExtension(Expression node) => node;
        }

        /// <summary>How many nodes an expression has in its lambda's own code: a measure of the IL it compiles to.</summary>
        private sealed class NodeCounter : ExpressionVisitor {
            private long _count;

            public static long Count(Expression e) {
                var counter = new NodeCounter();
                counter.Visit(e);
                return counter._count;
            }

            public override Expression Visit(Expression node) {
                if (node != null) _count++;
                return base.Visit(node);
            }

            protected override Expression VisitLambda<T>(Expression<T> node) => node;
            protected override Expression VisitExtension(Expression node) => node.CanReduce ? Visit(node.Reduce()) : node;
        }

        /// <summary>Whether an expression jumps to a label it does not define, which a lambda around it could not reach.</summary>
        private sealed class JumpFinder : ExpressionVisitor {
            private readonly HashSet<LabelTarget> _defined = new();
            private readonly HashSet<LabelTarget> _used = new();

            public static List<LabelTarget> TargetsOutside(Expression e) {
                var finder = new JumpFinder();
                finder.Visit(e);
                return finder._used.Where(t => !finder._defined.Contains(t)).ToList();
            }

            // a rethrow outside the catch it is in (a block in a catch handler being the one split) could not move either
            private static readonly LabelTarget Rethrow = Expression.Label("rethrow");
            private int _catches;

            protected override CatchBlock VisitCatchBlock(CatchBlock node) {
                _catches++;
                try { return base.VisitCatchBlock(node); } finally { _catches--; }
            }

            protected override Expression VisitUnary(UnaryExpression node) {
                if (node.NodeType == ExpressionType.Throw && node.Operand == null && _catches == 0) _used.Add(Rethrow);
                return base.VisitUnary(node);
            }

            protected override Expression VisitGoto(GotoExpression node) {
                _used.Add(node.Target);
                return base.VisitGoto(node);
            }

            protected override LabelTarget VisitLabelTarget(LabelTarget node) {
                return node;
            }

            protected override Expression VisitLabel(LabelExpression node) {
                _defined.Add(node.Target);
                return base.VisitLabel(node);
            }

            protected override Expression VisitLoop(LoopExpression node) {
                if (node.BreakLabel != null) _defined.Add(node.BreakLabel);
                if (node.ContinueLabel != null) _defined.Add(node.ContinueLabel);
                return base.VisitLoop(node);
            }

            protected override Expression VisitLambda<T>(Expression<T> node) => node;
            protected override Expression VisitExtension(Expression node) => node.CanReduce ? Visit(node.Reduce()) : node;
        }

        private sealed class NodeReplacer : ExpressionVisitor {
            private readonly Expression _from, _to;
            public NodeReplacer(Expression from, Expression to) { _from = from; _to = to; }
            public override Expression Visit(Expression node) => ReferenceEquals(node, _from) ? _to : base.Visit(node);
            protected override Expression VisitLambda<T>(Expression<T> node) => node;
            protected override Expression VisitExtension(Expression node) => node;
        }

        private static bool IsMethodOrBlock(LambdaExpression lambda) {
            // the encoded Ruby frame name (RubyStackTraceBuilder.EncodeMethodName), read by the runtime's own parser: its format
            // changed (#246: "IR|label|line|id|file"), and a copy of the old one here made every lambda fail this test - no
            // def or block got its frame for other threads' backtraces (ThreadFrameAdder) and none with a loop was left to the
            // JIT (LoopMethodsJitted). File and class bodies are labelled <top (required)>, <main>, <class:X>...
            string label = lambda.Name, file = null;
            int line = 0;
            return label != null && RubyStackTraceBuilder.TryParseRubyMethodName(ref label, ref file, ref line) &&
                label != null && label.Length > 0 && label[0] != '<';
        }

        // the line of the def or block an encoded frame name was made for (RubyStackTraceBuilder.EncodeMethodName); 0 if none
        private static int EncodedLine(string name) {
            string file = null;
            int line = 0;
            return name != null && RubyStackTraceBuilder.TryParseRubyMethodName(ref name, ref file, ref line) ? line : 0;
        }

        // a loop in the lambda's own code, not in the lambdas nested in it
        private sealed class LoopFinder : ExpressionVisitor {
            private bool _found;

            public static bool HasLoop(LambdaExpression lambda) {
                var finder = new LoopFinder();
                finder.Visit(lambda.Body);
                return finder._found;
            }

            public override Expression Visit(Expression node) => _found ? node : base.Visit(node);

            protected override Expression VisitLoop(LoopExpression node) {
                _found = true;
                return node;
            }

            protected override Expression VisitLambda<T>(Expression<T> node) => node;

            protected override Expression VisitExtension(Expression node) => node.CanReduce ? Visit(node.Reduce()) : node;
        }

        /// <summary>
        /// A string eval a startup command ran (Util/aot/startup-evals.txt, which IR_EVAL_RECORD records): its text and what it
        /// was compiled for (RubyUtils.Evaluate, CreateCompilerOptionsForEval).
        /// </summary>
        public sealed class EvalUnit {
            public byte[] Code;
            public string Encoding, Path, BaseLabel, MethodName;
            // a module_eval's module (its name), null for a plain eval
            public string Module;
            public int Line, Verbosity, BlockLevels;
            public bool InMethod, HasUnsplat;
            public string[] ParameterNames, LocalNames, ModuleNames;
        }

        /// <summary>A library's evals, compiled after its files (see PrecompiledEvalsAttribute).</summary>
        public List<EvalUnit> Evals;

        private readonly List<MethodBuilder> _evalEntryMethods = new();
        private readonly List<string> _evalKeys = new(), _evalCodes = new();
        private int _firstEvalClass;

        /// <summary>
        /// Each eval as RubyUtils.Evaluate compiles it - the same options, from the same record - into a class of its own after
        /// the files' (RubyStartup&lt;firstClass + i&gt;, with its line table), its entry an EvalEntryPointDelegate. An eval the
        /// compiler leaves out (refinements, a syntax error, a text it cannot transform) is compiled from its text at run time.
        /// </summary>
        private void CompileEvals(int firstClass, HashSet<string> extended) {
            _firstEvalClass = firstClass;
            foreach (var e in Evals) {
                var encoding = RubyEncoding.FindByName(e.Encoding);
                if (encoding == null) {
                    Console.Error.WriteLine($"left out eval at {e.Path}:{e.Line}: encoding {e.Encoding}");
                    continue;
                }
                // CreateCompilerOptionsForEval, from the record
                var options = new RubyCompilerOptions() {
                    IsEval = true,
                    EvalFrameBaseLabel = e.BaseLabel,
                    EvalFrameBlockLevels = e.BlockLevels,
                    FactoryKind = e.Module != null ? TopScopeFactoryKind.ModuleEval : TopScopeFactoryKind.None,
                    LocalNames = e.LocalNames != null ? new List<string>(e.LocalNames) : null,
                    TopLevelMethodName = e.InMethod ? e.MethodName : null,
                    TopLevelParameterNames = e.InMethod ? e.ParameterNames : null,
                    TopLevelHasUnsplatParameter = e.InMethod && e.HasUnsplat,
                    InitialLocation = new SourceLocation(0, e.Line <= 0 ? 1 : e.Line, 1),
                    EvalSourceEncoding = e.Code.Length >= 3 && encoding.IsAsciiIdentity && e.Code[0] == 0xEF && e.Code[1] == 0xBB && e.Code[2] == 0xBF ? RubyEncoding.UTF8 : encoding,
                };
                var unit = _context.CreateSourceUnit(new BinaryContentProvider(e.Code), e.Path, encoding.Encoding, SourceCodeKind.File);
                SourceUnitTree ast;
                Expression<Func<RubyScope, object, RubyModule, Proc, object>> lambda;
                try {
                    ast = IronRuby.Prism.PrismAstBridge.Parse(unit, options, ErrorSink.Default);
                    if (ast == null) throw new InvalidOperationException("syntax error");
                    if (UnsupportedFinder.Find(ast) is string why) throw new InvalidOperationException(why);
                    new ExtendWalker(extended).Walk(ast);
                    // a module_eval's defs are the module's methods, as a module body's are
                    var labels = new FrameLabelWalker(_frameOwners, _context, extended);
                    if (e.Module != null) labels.EnterModule(e.Module);
                    labels.Walk(ast);
                    lambda = _context.TransformTree<Func<RubyScope, object, RubyModule, Proc, object>>(ast, unit, options);
                } catch (Exception ex) {
                    Console.Error.WriteLine($"left out eval at {e.Path}:{e.Line}: {ex.Message}");
                    continue;
                }
                int index = firstClass + _evalEntryMethods.Count;
                _lines.Add(new Dictionary<string, List<int>>());
                _type = _module.DefineType("RubyStartup" + index, TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
                _constantFields.Clear();
                _rootedStrings.Clear();
                _boxedLiterals.Clear();
                var method = _type.DefineMethod(lambda.Name, MethodAttributes.Public | MethodAttributes.Static);
                bool unrelocatable = _unrelocatable;
                _compilingEval = true;
                try {
                    ExpressionCompiler.CompileToMethod((LambdaExpression)Rewrite(lambda), method);
                } finally {
                    _compilingEval = false;
                }
                DefineLineTable(_lines[_lines.Count - 1]);
                _type.CreateType();
                _evalEntryMethods.Add(method);
                // an eval that would tie the library to this tree (a symbol naming it) is not worth the library's other code
                // in a tree that has moved: it stays in the assembly, under a key no eval computes
                if (_unrelocatable && !unrelocatable) {
                    _unrelocatable = false;
                    Console.Error.WriteLine($"left out eval at {e.Path}:{e.Line}: it names the tree where it cannot move with it");
                    _evalKeys.Add("\u0003");
                    _evalCodes.Add("");
                    continue;
                }
                // the key the runtime computes for the eval (PrecompiledCode.EvalKey), with the tree's root as the marker that
                // PrecompiledCode.Rooted replaces by the tree the library runs from
                string path = RootPrefix != null ? e.Path.Replace(RootPrefix, PrecompiledCode.RootMarker.ToString()) : e.Path;
                _evalKeys.Add(PrecompiledCode.EvalKey(e.Encoding, path, e.Line, e.Verbosity, e.InMethod, e.BaseLabel, e.BlockLevels,
                    e.MethodName, e.ParameterNames, e.HasUnsplat, e.LocalNames, e.ModuleNames, e.Module));
                _evalCodes.Add(PrecompiledCode.HashEvalCode(e.Code, RootPrefix));
                Count("evals compiled");
                Console.Error.WriteLine($"compiled eval at {e.Path}:{e.Line} ({e.Code.Length} bytes)");
            }
        }

        /// <summary>
        /// RubyStartupIndex, the library's small entry class (the files' code is in RubyStartup&lt;i&gt;, one class per
        /// file, which is loaded when the file is), carrying the PrecompiledFilesAttribute:
        ///   Entry(i): the delegate of file i's top level, in PrecompiledFilesAttribute order;
        /// </summary>
        private void DefineStartupIndex(CustomAttributeBuilder files) {
            var index = _module.DefineType("RubyStartupIndex",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
            index.SetCustomAttribute(files);
            var funcType = typeof(Func<RubyScope, object, object>);
            var entry = index.DefineMethod("Entry", MethodAttributes.Public | MethodAttributes.Static, funcType, new[] { typeof(int) });
            var il = entry.GetILGenerator();
            var labels = _entryMethods.Select(_ => il.DefineLabel()).ToArray();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Switch, labels);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
            for (int i = 0; i < _entryMethods.Count; i++) {
                il.MarkLabel(labels[i]);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, _entryMethods[i]);
                il.Emit(OpCodes.Newobj, funcType.GetConstructor(new[] { typeof(object), typeof(IntPtr) }));
                il.Emit(OpCodes.Ret);
            }

            // EvalEntry(i): the delegate of eval i's code, in PrecompiledEvalsAttribute order
            if (_evalEntryMethods.Count > 0) {
                index.SetCustomAttribute(new CustomAttributeBuilder(typeof(PrecompiledEvalsAttribute).GetConstructors()[0],
                    new object[] { _evalKeys.ToArray(), _evalCodes.ToArray(), _firstEvalClass }));
                var evalType = typeof(Func<RubyScope, object, RubyModule, Proc, object>);
                var evalEntry = index.DefineMethod("EvalEntry", MethodAttributes.Public | MethodAttributes.Static, evalType, new[] { typeof(int) });
                var eil = evalEntry.GetILGenerator();
                var evalLabels = _evalEntryMethods.Select(_ => eil.DefineLabel()).ToArray();
                eil.Emit(OpCodes.Ldarg_0);
                eil.Emit(OpCodes.Switch, evalLabels);
                eil.Emit(OpCodes.Ldnull);
                eil.Emit(OpCodes.Ret);
                for (int i = 0; i < _evalEntryMethods.Count; i++) {
                    eil.MarkLabel(evalLabels[i]);
                    eil.Emit(OpCodes.Ldnull);
                    eil.Emit(OpCodes.Ldftn, _evalEntryMethods[i]);
                    eil.Emit(OpCodes.Newobj, evalType.GetConstructor(new[] { typeof(object), typeof(IntPtr) }));
                    eil.Emit(OpCodes.Ret);
                }
            }

            index.CreateType();
        }

        /// <summary>
        /// RubyStartup&lt;i&gt;.&lt;lines&gt;(): the line table of file i's methods, "method\u0001offset,line,offset,line...\n" per
        /// method (there is no PDB), read when the first frame of the file is formatted. One method per file, not one for the
        /// library: the first call of a method resolves all of its string literals, and the table of a library with the
        /// tools' files is ~3 MB.
        /// </summary>
        private void DefineLineTable(Dictionary<string, List<int>> lines) {
            var sb = new System.Text.StringBuilder();
            foreach (var kv in lines) {
                sb.Append(kv.Key).Append('\u0001').Append(string.Join(",", kv.Value)).Append('\n');
            }
            var il = _type.DefineMethod(PrecompiledCode.LineTableMethod, MethodAttributes.Public | MethodAttributes.Static, typeof(string), Type.EmptyTypes).GetILGenerator();
            il.Emit(OpCodes.Ldstr, sb.ToString());
            il.Emit(OpCodes.Ret);
        }

        private void Save(string outputPath, PEHeaderBuilder header, MethodDefinitionHandle entryPoint) {
            var metadata = _assembly.GenerateMetadata(out BlobBuilder ilStream, out BlobBuilder fieldData);
            var peBuilder = new ManagedPEBuilder(
                header: header,
                metadataRootBuilder: new MetadataRootBuilder(metadata),
                ilStream: ilStream,
                mappedFieldData: fieldData,
                entryPoint: entryPoint);
            var blob = new BlobBuilder();
            peBuilder.Serialize(blob);
            using (var fs = File.Create(outputPath)) {
                blob.WriteContentTo(fs);
            }
            int reordered = ExceptionClauses.Reorder(outputPath);
            if (reordered > 0) Count("methods whose exception clauses were put in nesting order (ExceptionClauses)", reordered);
        }

        // Debugging aid: the branch fixups PersistedAssemblyBuilder does at save time need every
        // method's branches in increasing operand order.
        private static void CheckBranches() {
            foreach (var mb in IronRuby.Aot.Compiler.LambdaCompiler.CreatedMethods) {
                var il = mb.GetILGenerator();
                var cf = il.GetType().GetField("_cfBuilder", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(il);
                var branches = (System.Collections.IList)cf.GetType().GetField("_branches", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(cf);
                int last = -1;
                foreach (var b in branches) {
                    int off = (int)b.GetType().GetField("OperandOffset", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(b);
                    object op = b.GetType().GetField("OpCode", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(b);
                    if (off <= last) {
                        Console.Error.WriteLine($"BAD BRANCH ORDER in {mb.Name}: operand at {off} after {last} ({op})");
                        break;
                    }
                    last = off;
                }
            }
            IronRuby.Aot.Compiler.LambdaCompiler.CreatedMethods.Clear();
        }

        #endregion

        #region Rewriting

        private Expression Rewrite(Expression node) => new Rewriter(this).Visit(node);

        private sealed class Rewriter : DynamicExpressionVisitor {
            private readonly AotCompiler _c;
            public Rewriter(AotCompiler c) { _c = c; }

            // the statement being rewritten: the last sequence point visited (see NoteCallLocation)
            private string _file;
            private int _line;

            protected override Expression VisitDebugInfo(DebugInfoExpression node) {
                if (!node.IsClear) {
                    _file = node.Document.FileName;
                    _line = node.StartLine;
                }
                return base.VisitDebugInfo(node);
            }

            protected override Expression VisitExtension(Expression node) {
                // The frame a runtime-compiled lambda keeps its line in: saved code has its line table (and the frames
                // ThreadFrameAdder adds, where another thread's backtrace needs them).
                if (node is IronRuby.Compiler.Ast.CompiledFrameExpression frame) {
                    return Visit(frame.Body);
                }
                if (node is IronRuby.Compiler.Ast.SourceLineMarker) {
                    return Expression.Empty();
                }
                if (!node.CanReduce) {
                    throw new NotSupportedException("irreducible extension node " + node.GetType());
                }
                string file = _file;
                int line = _line;
                // A call site the interpreter would run gets the interpreter's site shape: every argument and the result
                // an object (DynamicInstructionN.CreateUntypedInstruction). Reduced, it would be typed after its
                // arguments ((CallSite, RubyScope, object, int) and so on): a delegate type, CallSite<T> and rule
                // instantiations of its own that are JIT-compiled at startup (~110 methods for `ir -e 1'), rules its
                // binder caches apart from the interpreted code's, and shared-rule records ahead of the program's own
                // compiled code (see RuleVersionSet.MakeTest).
                if (node is Microsoft.Scripting.Ast.LightDynamicExpression && node.Type == typeof(object) &&
                    node.Reduce() is DynamicExpression reduced && reduced.Type == typeof(object) && reduced.Arguments.Count <= MaxUntypedSiteArguments) {
                    var args = Visit(reduced.Arguments);
                    return _c.NoteCallLocation(reduced.Binder, args, file, line, a => _c.UntypedDynamic(reduced.Binder, a));
                }
                return Visit(node.Reduce());
            }

            protected override Expression VisitConstant(ConstantExpression node) {
                if (node.Value is string s && _c.IsRooted(s)) {
                    var path = _c.RootedStringField(s);
                    return path.Type == node.Type ? path : Expression.Convert(path, node.Type);
                }
                if (Census.IsLiteral(node.Value, node.Type)) {
                    return node;
                }
                var field = _c.ConstantField(node.Value, node.Type);
                return field.Type == node.Type ? field : Expression.Convert(field, node.Type);
            }

            protected override Expression VisitDynamic(DynamicExpression node) {
                string file = _file;
                int line = _line;
                var args = Visit(node.Arguments);
                var siteExpr = _c.SiteField(node.DelegateType, node.Binder);
                return _c.NoteCallLocation(node.Binder, args, file, line, a => {
                    var site = Expression.Variable(siteExpr.Type, "#site");
                    var invokeArgs = new List<Expression> { site };
                    invokeArgs.AddRange(a);
                    return Expression.Block(node.Type, new[] { site },
                        Expression.Assign(site, siteExpr),
                        Expression.Invoke(Expression.Field(site, "Target"), invokeArgs));
                });
            }
        }

        // the builtins that record or need where they were called from (RubyUtils.TryGetCallerSourceLocation,
        // PrecompiledCode.TakeNotedCallerPath)
        private static readonly HashSet<string> _locationRecordingMethods = new() { "const_set", "autoload", "require_relative", "__dir__" };

        /// <summary>
        /// A call of Module#const_set or #autoload records its caller's location, and Kernel#require_relative and #__dir__
        /// work from their caller's file, which compiled code only has on the CLR stack: the call says where it is first
        /// (PrecompiledCode.NoteCallLocation), with the scope the method is then called from. Not in the Ruby half of the
        /// core library, whose frames report their caller's location.
        /// <paramref name="makeCall"/> makes the call from its arguments. The scope argument is evaluated once: a method's is
        /// a parameter, a block's an expression (the block's scope out of its closure), which is held in a temporary.
        /// </summary>
        private Expression NoteCallLocation(CallSiteBinder binder, IList<Expression> args, string file, int line, Func<IList<Expression>, Expression> makeCall) {
            if (!(binder is RubyCallAction action) || !_locationRecordingMethods.Contains(action.MethodName) || !action.Signature.HasScope ||
                args.Count == 0 || file == null || line <= 0 || RubyStackTraceBuilder.IsInternalFile(file)) {
                return makeCall(args);
            }
            var variables = new List<ParameterExpression>();
            var setup = new List<Expression>();
            var scope = args[0];
            while (scope is UnaryExpression u && u.NodeType == ExpressionType.Convert) {
                scope = u.Operand;
            }
            if (!(scope is ParameterExpression)) {
                var held = Expression.Variable(args[0].Type, "#scope");
                variables.Add(held);
                setup.Add(Expression.Assign(held, args[0]));
                args = new List<Expression>(args) { [0] = held };
                scope = held;
            }
            // The arguments are evaluated before the note, in their order: a noted call among them
            // (`autoload :X, File.expand_path("x", __dir__)`) would take or clear this call's note first. Once one is
            // held, so is every one before it: an argument passed as a variable (a local, a temporary) would be read at
            // the call, after a later argument assigned to it (`const_set(n, (n = :Y; v))`).
            var heldArgs = new List<Expression>(args);
            int last = heldArgs.Count - 1;
            while (last > 0 && (heldArgs[last] is ParameterExpression || heldArgs[last] is ConstantExpression)) {
                last--;
            }
            for (int i = 1; i <= last; i++) {
                if (!(heldArgs[i] is ConstantExpression)) {
                    var held = Expression.Variable(heldArgs[i].Type, "#arg" + i);
                    variables.Add(held);
                    setup.Add(Expression.Assign(held, heldArgs[i]));
                    heldArgs[i] = held;
                }
            }
            args = heldArgs;
            var call = makeCall(args);
            Count("const_set/autoload/require_relative/__dir__ calls noting their location");
            var note = Expression.Call(typeof(PrecompiledCode).GetMethod(nameof(PrecompiledCode.NoteCallLocation)),
                Expression.Convert(scope, typeof(object)), IsRooted(file) ? RootedStringField(file) : Expression.Constant(file, typeof(string)),
                Expression.Constant(line));
            // In a finally: a call that went elsewhere (a receiver's own const_set), or raised before it took the note (an
            // invalid constant name), leaves no note for a later one - an eval in this scope - nor keeps the scope alive.
            var clear = Expression.Call(typeof(PrecompiledCode).GetMethod(nameof(PrecompiledCode.ClearCallLocation)));
            if (call.Type == typeof(void)) {
                return Expression.Block(variables, setup.Append(Expression.TryFinally(Expression.Block(note, call), clear)));
            }
            var result = Expression.Variable(call.Type, "#noted");
            variables.Add(result);
            return Expression.Block(call.Type, variables,
                setup.Append(Expression.TryFinally(Expression.Block(typeof(void), note, Expression.Assign(result, call)), clear)).Append(result));
        }

        // DynamicInstructionN.CreateUntypedInstruction's limit
        private const int MaxUntypedSiteArguments = 15;

        private static readonly Dictionary<int, Type> _untypedSiteTypes = new();
        private readonly Dictionary<string, Expression> _boxedLiterals = new();

        private Expression UntypedDynamic(CallSiteBinder binder, IList<Expression> args) {
            if (!_untypedSiteTypes.TryGetValue(args.Count, out var delegateType)) {
                var types = new Type[args.Count + 2];
                types[0] = typeof(CallSite);
                for (int i = 1; i < types.Length; i++) types[i] = typeof(object);
                _untypedSiteTypes[args.Count] = delegateType = Expression.GetDelegateType(types);
            }
            Count("call sites in the interpreter's shape");
            var siteExpr = SiteField(delegateType, binder);
            var site = Expression.Variable(siteExpr.Type, "#site");
            var invokeArgs = new List<Expression> { site };
            foreach (var arg in args) {
                invokeArgs.Add(arg.Type == typeof(object) ? arg : BoxArgument(arg));
            }
            return Expression.Block(typeof(object), new[] { site },
                Expression.Assign(site, siteExpr),
                Expression.Invoke(Expression.Field(site, "Target"), invokeArgs));
        }

        // a value-type literal is boxed once, into a static field; anything else as it comes
        private Expression BoxArgument(Expression arg) {
            if (arg is ConstantExpression c && c.Value != null && c.Type.IsValueType) {
                var key = c.Type.FullName + ":" + c.Value;
                if (!_boxedLiterals.TryGetValue(key, out var field)) {
                    Count("boxed literal arguments");
                    _boxedLiterals[key] = field = NewField(typeof(object), Expression.Convert(c, typeof(object)), "box");
                }
                return field;
            }
            return Expression.Convert(arg, typeof(object));
        }

        /// <summary>
        /// Initialize constants when first used rather than all at load time: a program (and the
        /// prelude above all) has thousands of call sites and `def's that never run. The price is
        /// a null check per use; two threads racing through a first use may both create the value.
        /// </summary>
        public bool LazyInit = true;

        private Expression NewField(Type type, Expression init, string hint) {
            var field = _type.DefineField("k" + (_fieldCounter++) + "_" + hint, type, FieldAttributes.Public | FieldAttributes.Static);
            var access = Expression.Field(null, field);
            if (LazyInit && !type.IsValueType) {
                Count("constant fields (lazily initialized)");
                return Expression.Coalesce(access, Expression.Assign(access, init));
            }
            _constants.Add(new KeyValuePair<FieldBuilder, Expression>(field, init));
            return access;
        }

        private readonly Dictionary<Type, Type> _persistedDelegates = new();
        public readonly List<string> ExtraAssemblies = new();
        public string OutputDirectory;
        public string[] SearchPaths;

        /// <summary>
        /// The DLR makes delegate types for call sites with more arguments than Func has in an
        /// in-memory assembly, which a saved assembly cannot reference. Each is re-made in a small
        /// saved assembly of its own, loaded back right away so the rest of the compilation can use
        /// it as a real type.
        /// </summary>
        private Type PersistDelegateType(Type inMemory) {
            if (_persistedDelegates.TryGetValue(inMemory, out var result)) return result;
            var invoke = inMemory.GetMethod("Invoke");
            string name = _type.Assembly.GetName().Name + ".Delegate" + _persistedDelegates.Count;
            var ab = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
            var tb = ab.DefineDynamicModule(name).DefineType("D", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.AutoClass, typeof(MulticastDelegate));
            tb.DefineConstructor(MethodAttributes.RTSpecialName | MethodAttributes.HideBySig | MethodAttributes.Public,
                CallingConventions.Standard, new[] { typeof(object), typeof(IntPtr) }).SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);
            tb.DefineMethod("Invoke", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual,
                invoke.ReturnType, invoke.GetParameters().Select(p => p.ParameterType).ToArray()).SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);
            tb.CreateType();
            string path = Path.Combine(OutputDirectory, name + ".dll");
            ab.Save(path);
            // from its bytes, not the file: a loaded file is locked on Windows, and crossgen2's ReadyToRun image of it
            // (StartupCommand --r2r) must replace it there (UnauthorizedAccessException in the win-x64 package job of 58099b4e)
            result = Assembly.Load(File.ReadAllBytes(path)).GetType("D");
            ExtraAssemblies.Add(path);
            return _persistedDelegates[inMemory] = result;
        }

        private Expression ContextExpression => Expression.Property(null, typeof(PrecompiledCode).GetProperty("Context"));

        /// <summary>A static CallSite field for a dynamic site: `CallSite<T>.Create(binder)` at load time.</summary>
        private Expression SiteField(Type delegateType, CallSiteBinder binder) {
            if (delegateType.Assembly.IsDynamic) {
                delegateType = PersistDelegateType(delegateType);
                Count("call sites needing a delegate type of their own (> 16 arguments)");
            }
            Count("call sites");
            var siteType = typeof(CallSite<>).MakeGenericType(delegateType);
            var init = Expression.Call(siteType.GetMethod("Create"), BinderExpression(binder));
            return NewField(siteType, init, "site");
        }

        /// <summary>
        /// The binder, bound to the runtime the program runs in. IronRuby's binders describe
        /// themselves as `X.MakeShared(args)` - a binder usable from any runtime, which pays for
        /// cross-runtime checks in every rule - so that is turned into `X.Make(context, args)`.
        /// </summary>
        private Expression BinderExpression(CallSiteBinder binder) {
            if (binder is not IExpressionSerializable ser) {
                throw new NotSupportedException("binder " + binder.GetType() + " cannot describe itself as an expression");
            }
            var expr = ser.CreateExpression();
            if (expr is MethodCallExpression call && call.Method.Name == "MakeShared") {
                var types = new[] { typeof(RubyContext) }.Concat(call.Method.GetParameters().Select(p => p.ParameterType)).ToArray();
                var make = call.Method.DeclaringType.GetMethod("Make", BindingFlags.Public | BindingFlags.Static, null, types, null);
                if (make != null) {
                    Count("binders bound to the runtime");
                    expr = Expression.Call(make, new[] { ContextExpression }.Concat(call.Arguments));
                } else {
                    Count("binders left shared (no Make(RubyContext, ...))");
                }
            }
            return Rewrite(expr);
        }

        /// <summary>The static field that holds a live object of the tree, created on first sight.</summary>
        private Expression ConstantField(object value, Type type) {
            if (_constantFields.TryGetValue(value, out var existing)) {
                return existing;
            }
            if (value is RubyContext) {
                Count("constants: RubyContext");
                return ContextExpression;
            }
            if (WellKnownStatics.TryGetValue(value, out var staticField)) {
                Count("constants: well-known static " + staticField.DeclaringType.Name + "." + staticField.Name);
                return _constantFields[value] = Expression.Field(null, staticField);
            }
            Expression init = Serialize(value, out string hint);
            Count("constants: " + (hint.StartsWith("def_") ? "def (method body)" : hint));
            var fieldType = type.IsVisible ? type : value.GetType();
            if (!fieldType.IsVisible) fieldType = typeof(object);
            var field = NewField(fieldType, init.Type == fieldType ? init : Expression.Convert(init, fieldType), hint);
            _constantFields[value] = field;
            return field;
        }

        private Dictionary<object, FieldInfo> WellKnownStatics {
            get {
                if (_wellKnownStatics == null) {
                    _wellKnownStatics = new Dictionary<object, FieldInfo>(ReferenceEqualityComparer.Instance);
                    foreach (var t in typeof(RubyContext).Assembly.GetExportedTypes()) {
                        if (t.ContainsGenericParameters) continue;
                        foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Static)) {
                            if (!f.IsInitOnly || f.FieldType.IsValueType) continue;
                            try {
                                object v = f.GetValue(null);
                                if (v != null && !(v is string) && !_wellKnownStatics.ContainsKey(v)) _wellKnownStatics[v] = f;
                            } catch (Exception) { }
                        }
                    }
                }
                return _wellKnownStatics;
            }
        }

        private static readonly FieldInfo _dispatcherAttributes = typeof(BlockDispatcher).GetField("_attributesAndArity", BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>An expression that re-creates <paramref name="value"/> at load time.</summary>
        private Expression Serialize(object value, out string hint) {
            switch (value) {
                case CallSite site:
                    hint = "site";
                    return Expression.Call(site.GetType().GetMethod("Create"), BinderExpression(site.Binder));

                case RubyMethodBody body:
                    hint = "def_" + Sanitize(body.Name);
                    return SerializeMethodBody(body);

                case BlockDispatcher dispatcher: {
                    hint = "block";
                    int postCount = 0;
                    var postField = dispatcher.GetType().GetField("_postCount", BindingFlags.NonPublic | BindingFlags.Instance);
                    if (postField != null) postCount = (int)postField.GetValue(dispatcher);
                    int attributes = (int)(BlockSignatureAttributes)_dispatcherAttributes.GetValue(dispatcher);
                    var args = new List<Expression> {
                        Expression.Constant(dispatcher.ParameterCount), Expression.Constant(postCount), Expression.Constant(attributes),
                        StringExpression(dispatcher.SourcePath), Expression.Constant(dispatcher.SourceLine),
                        SerializeSignature(dispatcher.ParameterSignature)
                    };
                    // the locals of enclosing scopes the block uses, which Ractor.new checks
                    if (dispatcher.OuterVariableNames != null) {
                        args.Add(Strings(dispatcher.OuterVariableNames));
                        args.Add(Strings(dispatcher.AssignedOuterVariableNames));
                        args.Add(Strings(dispatcher.ReassignedOuterVariableNames));
                    }
                    return Expression.Call(typeof(PrecompiledCode).GetMethods()
                        .Single(m => m.Name == "CreateBlockDispatcher" && m.GetParameters().Length == args.Count), args);
                }

                case RubySymbol symbol:
                    hint = "sym";
                    CheckUnrelocatable("symbol", symbol.ToString());
                    return Expression.Call(typeof(PrecompiledCode).GetMethod("Symbol"),
                        ByteArray(symbol.String.ToByteArray()), ConstantField(symbol.Encoding, typeof(RubyEncoding)));

                case string[] strings:
                    hint = "strings";
                    return Expression.NewArrayInit(typeof(string), strings.Select(StringExpression));

                case byte[] bytes:
                    hint = "bytes";
                    return ByteArray(bytes);

                case Array array when array.Rank == 1 && !value.GetType().GetElementType().IsValueType: {
                    var elementType = value.GetType().GetElementType();
                    hint = elementType.Name + "s";
                    var items = new List<Expression>();
                    foreach (var item in array) {
                        items.Add(item == null ? Expression.Constant(null, elementType)
                            : Census.IsLiteral(item, elementType) ? Expression.Constant(item, elementType)
                            : ConvertTo(ConstantField(item, elementType), elementType));
                    }
                    return Expression.NewArrayInit(elementType, items);
                }

                case MutableString str when str.IsFrozen:
                    // literal parts of an interpolated string: frozen, only ever copied from; made of what the compiler
                    // made them of, characters or bytes (appending one kind to the other converts)
                    hint = "str";
                    // An eval's text that names the tree was made from a location in it (Forwardable's delegators), and
                    // it is claimed only by the same text in the tree the library runs from (PrecompiledCode.HashEvalCode):
                    // its strings name that tree.
                    if (_compilingEval && !str.IsBinary && IsRooted(str.ToString())) {
                        Count("eval strings moved with the tree");
                        return Expression.Call(typeof(PrecompiledCode).GetMethod("FrozenString", new[] { typeof(string), typeof(RubyEncoding) }),
                            StringExpression(str.ToString()), ConstantField(str.Encoding, typeof(RubyEncoding)));
                    }
                    CheckUnrelocatable("string literal", str.ToString());
                    if (!str.IsBinary) {
                        Count("frozen strings (characters)");
                        return Expression.Call(typeof(PrecompiledCode).GetMethod("FrozenString", new[] { typeof(string), typeof(RubyEncoding) }),
                            Expression.Constant(str.ToString(), typeof(string)), ConstantField(str.Encoding, typeof(RubyEncoding)));
                    }
                    Count("frozen strings (bytes)");
                    return Expression.Call(typeof(PrecompiledCode).GetMethod("FrozenString", new[] { typeof(byte[]), typeof(RubyEncoding) }),
                        ByteArray(str.ToByteArray()), ConstantField(str.Encoding, typeof(RubyEncoding)));

                case InstanceVariableSite ivar:
                    hint = "ivar";
                    return Expression.New(typeof(InstanceVariableSite).GetConstructor(new[] { typeof(string), typeof(bool) }),
                        Expression.Constant(ivar.Name), Expression.Constant(ivar.IsCoreLibrary));

                case GlobalVariableSite gvar:
                    hint = "gvar";
                    return Expression.New(typeof(GlobalVariableSite).GetConstructor(new[] { typeof(string), typeof(bool) }),
                        Expression.Constant(gvar.Name), Expression.Constant(gvar.IsCoreLibrary));

                case ConstantSiteCache cache when cache.IsCoreLibrary:
                    hint = "constcache";
                    return Expression.New(typeof(ConstantSiteCache).GetConstructor(new[] { typeof(bool) }), Expression.Constant(true));

                case ExpressionQualifiedConstantSiteCache cache when cache.IsCoreLibrary:
                    hint = "constcache";
                    return Expression.New(typeof(ExpressionQualifiedConstantSiteCache).GetConstructor(new[] { typeof(bool) }), Expression.Constant(true));

                case ExpressionQualifiedConstantSiteCache:
                case ExpressionQualifiedIsDefinedConstantSiteCache:
                case ConstantSiteCache:
                case IsDefinedConstantSiteCache:
                    hint = "constcache";
                    return Expression.New(value.GetType());

                case ArrayExtremeSite extreme:
                    hint = "extreme";
                    return Expression.New(typeof(ArrayExtremeSite).GetConstructor(new[] { typeof(bool) }), Expression.Constant(extreme.IsMax));

                case CaseStringSite caseSite:
                    hint = "casestr";
                    return Expression.New(typeof(CaseStringSite).GetConstructor(new[] { typeof(string[]), typeof(int[]) }),
                        Expression.NewArrayInit(typeof(string), caseSite.Literals.Select(l => (Expression)Expression.Constant(l))),
                        Expression.NewArrayInit(typeof(int), caseSite.Clauses.Select(c => (Expression)Expression.Constant(c))));

                case BinaryOpStorage:
                    hint = "opstorage";
                    return Expression.New(typeof(BinaryOpStorage).GetConstructor(new[] { typeof(RubyContext) }), ContextExpression);

                case IronRuby.Builtins.Range range when range.Begin is int && range.End is int:
                    hint = "range";
                    return Expression.New(typeof(IronRuby.Builtins.Range).GetConstructor(new[] { typeof(int), typeof(int), typeof(bool) }),
                        Expression.Constant(range.Begin), Expression.Constant(range.End), Expression.Constant(range.ExcludeEnd));

                case IStrongBox box when value.GetType().IsGenericType && value.GetType().GetGenericTypeDefinition() == typeof(StrongBox<>):
                    if (box.Value != null) throw new NotSupportedException("StrongBox holding " + box.Value.GetType());
                    hint = "cache";
                    return Expression.New(value.GetType());

                case IExpressionSerializable ser:
                    hint = value.GetType().Name;
                    return Rewrite(ser.CreateExpression());

                // a number, a string or an enum the code holds as an object (Census.IsLiteral): the box made once, at load
                case var boxed when Type.GetTypeCode(boxed.GetType()) is not (TypeCode.Object or TypeCode.DBNull or TypeCode.DateTime):
                    hint = "box";
                    return Expression.Convert(Expression.Constant(boxed, boxed.GetType()), typeof(object));
            }
            Count("UNSUPPORTED constant " + value.GetType().FullName);
            throw new NotSupportedException("cannot re-create a " + value.GetType().FullName + " at load time");
        }

        private static Expression ConvertTo(Expression e, Type type) => e.Type == type ? e : Expression.Convert(e, type);

        private static Expression ByteArray(byte[] bytes) =>
            Expression.NewArrayInit(typeof(byte), bytes.Select(b => Expression.Constant(b)));

        private static string Sanitize(string s) => new string(s.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());

        private static Expression Strings(IEnumerable<string> strings) =>
            strings == null ? (Expression)Expression.Constant(null, typeof(string[]))
                : Expression.NewArrayInit(typeof(string), strings.Select(s => Expression.Constant(s, typeof(string))));

        private static readonly Func<RubyParameterSignature, object>[] _sigFields = null;

        private static T SigField<T>(RubyParameterSignature sig, string name) =>
            (T)typeof(RubyParameterSignature).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sig);

        private Expression SerializeSignature(RubyParameterSignature sig) {
            if (sig == null) return Expression.Constant(null, typeof(RubyParameterSignature));
            var ps = SigField<RubyParameterSignature.Parameter[]>(sig, "_parameters");
            return Expression.Call(typeof(PrecompiledCode).GetMethod("Signature"),
                Strings(ps.Select(p => p.Kind)), Strings(ps.Select(p => p.Name)),
                Expression.Constant(SigField<int>(sig, "_leadingCount")), Expression.Constant(SigField<int>(sig, "_optionalCount")),
                Expression.Constant(SigField<int>(sig, "_postCount")), Expression.Constant(SigField<bool>(sig, "_hasRest")),
                Expression.Constant(SigField<int>(sig, "_requiredKeywordCount")), Expression.Constant(SigField<bool>(sig, "_hasKeywords")),
                Expression.Constant(SigField<bool>(sig, "_hasKeywordRest")), Strings(sig.ImplicitParameterNames));
        }

        /// <summary>
        /// A `def': the header (what the runtime asks of the method's AST) plus a factory lambda
        /// (declaringScope, declaringModule) => body delegate, compiled here instead of at the first call.
        /// </summary>
        private Expression SerializeMethodBody(RubyMethodBody body) {
            var ast = body.Ast;
            var ps = ast.Parameters;
            string label;
            if (!_frameOwners.TryGetValue(LocationKey(ast), out label)) label = ast.Name;

            var gen = new AstGenerator(_context, new RubyCompilerOptions(), body.Document, AotHost.GetEncoding(body), false);
            var scopeParam = Expression.Parameter(typeof(RubyScope), "#declaringScope");
            var moduleParam = Expression.Parameter(typeof(RubyModule), "#declaringModule");
            var bodyLambda = ast.TransformBody(gen, scopeParam, moduleParam, label, null);
            var rewritten = Rewrite(bodyLambda);
            if (ThreadFrames) {
                rewritten = new ThreadFrameAdder(this, ps.Block != null).Visit(rewritten);
            }
            var factory = Expression.Lambda<Func<RubyScope, RubyModule, Delegate>>(
                Expression.Convert(rewritten, typeof(Delegate)), "def " + label, new[] { scopeParam, moduleParam });
            Count("method bodies compiled ahead of time");

            var loc = ast.Location;
            int[] location = { loc.Start.Index, loc.Start.Line, loc.Start.Column, loc.End.Index, loc.End.Line, loc.End.Column };
            var header = Expression.Call(typeof(PrecompiledCode).GetMethod("MethodHeader"),
                Expression.Constant(ast.Name), Expression.Constant(ast.Target != null), Expression.Constant(ast.UsesBlock),
                Expression.NewArrayInit(typeof(int), location.Select(i => Expression.Constant(i))),
                Strings(ps.Mandatory.Select(m => ((LocalVariable)m).Name)), Expression.Constant(ps.LeadingMandatoryCount),
                Strings(ps.Optional.Select(o => ((LocalVariable)o.Left).Name)),
                Expression.Constant(ps.Unsplat != null ? ((LocalVariable)ps.Unsplat).Name : null, typeof(string)),
                Expression.Constant(ps.Block?.Name, typeof(string)),
                SerializeSignature(ps.Signature));
            // A def with a loop is compiled from its source at run time, where OSR is on, after fewer calls than another
            // (PrecompiledTierStub.LoopCalls): this compilation has none of the loops' OSR sites, which hold runtime objects.
            // Its compiled body still serves the calls before, -X:NoOSR, and a file edited since this compilation.
            bool hasLoops = WhileFinder.HasLoop(ast);
            if (hasLoops) Count("method bodies with a loop, compiled from source sooner where OSR is on");
            return Expression.Call(typeof(PrecompiledCode).GetMethod("CreateMethodBody",
                    new[] { typeof(MethodDefinition), typeof(string), typeof(RubyEncoding), typeof(Func<RubyScope, RubyModule, Delegate>), typeof(string), typeof(string), typeof(bool) }),
                header, StringExpression(body.Document?.FileName),
                ConstantField(AotHost.GetEncoding(body), typeof(RubyEncoding)), factory,
                Expression.Constant(JitSource(body, ast), typeof(string)), Expression.Constant(label, typeof(string)),
                Expression.Constant(hasLoops));
        }

        /// <summary>
        /// Another thread's backtrace is built from the interpreter's frame chain, which compiled code is not in: a method
        /// or block that runs a block (a yield, or a block parameter of a method) or a loop keeps a frame of its own for it,
        /// PrecompiledFrames, so that Kernel#loop, Set#each or Monitor#synchronize show in a thread dump as they do without
        /// the library. These are the frames a parked or busy thread is likely to be in, below its own code (in the startup
        /// files 363 of the 2,379 methods and 68 blocks); the other methods do not pay for a frame at every call.
        /// IR_AOT_THREAD_FRAMES=0 turns this off.
        /// </summary>
        public bool ThreadFrames = Environment.GetEnvironmentVariable("IR_AOT_THREAD_FRAMES") != "0";

        // wraps a def's body lambda (the first visited) and the blocks in it, those that run a block or a loop:
        //   var #frames = PrecompiledFrames.Current; var #frameDepth = #frames.Enter(name, line);
        //   try { body, with #frames.SetLine(#frameDepth, line) after each sequence point } finally { #frames.Leave(#frameDepth); }
        private sealed class ThreadFrameAdder : ExpressionVisitor {
            private readonly AotCompiler _c;
            private bool _isMethod = true;
            private readonly bool _hasBlockParameter;

            public ThreadFrameAdder(AotCompiler c, bool hasBlockParameter) {
                _c = c;
                _hasBlockParameter = hasBlockParameter;
            }

            protected override Expression VisitLambda<T>(Expression<T> node) {
                bool isMethod = _isMethod;
                _isMethod = false;
                var body = Visit(node.Body);
                if (!IsMethodOrBlock(node) || !(isMethod && _hasBlockParameter || YieldFinder.Yields(node.Body) || LoopFinder.HasLoop(node))) {
                    return body == node.Body ? node : Expression.Lambda<T>(body, node.Name, node.TailCall, node.Parameters);
                }
                int line = EncodedLine(node.Name);
                var frames = Expression.Variable(typeof(PrecompiledFrames), "#frames");
                var depth = Expression.Variable(typeof(int), "#frameDepth");
                body = new LineSetter(frames, depth).Visit(body);
                _c.Count(isMethod ? "methods that run a block or a loop, with a frame for other threads' backtraces"
                    : "blocks that run a block or a loop, with a frame for other threads' backtraces");
                return Expression.Lambda<T>(
                    Expression.Block(node.ReturnType, new[] { frames, depth },
                        Expression.Assign(frames, Expression.Property(null, typeof(PrecompiledFrames).GetProperty(nameof(PrecompiledFrames.Current)))),
                        Expression.Assign(depth, Expression.Call(frames, typeof(PrecompiledFrames).GetMethod(nameof(PrecompiledFrames.Enter)),
                            Expression.Constant(node.Name, typeof(string)), Expression.Constant(line))),
                        Expression.TryFinally(ConvertTo(body, node.ReturnType),
                            Expression.Call(frames, typeof(PrecompiledFrames).GetMethod(nameof(PrecompiledFrames.Leave)), depth))),
                    node.Name, node.TailCall, node.Parameters);
            }

            protected override Expression VisitExtension(Expression node) => node.CanReduce ? Visit(node.Reduce()) : node;
        }

        // a yield anywhere in the lambda, its blocks included (a method whose block yields runs its block too)
        private sealed class YieldFinder : ExpressionVisitor {
            private bool _found;

            public static bool Yields(Expression body) {
                var finder = new YieldFinder();
                finder.Visit(body);
                return finder._found;
            }

            public override Expression Visit(Expression node) => _found ? node : base.Visit(node);

            protected override Expression VisitMethodCall(MethodCallExpression node) {
                if (node.Method.DeclaringType == typeof(RubyOps) &&
                    (node.Method.Name == nameof(RubyOps.MethodYield) || node.Method.Name == nameof(RubyOps.BlockYield))) {
                    _found = true;
                    return node;
                }
                return base.VisitMethodCall(node);
            }

            protected override Expression VisitExtension(Expression node) => node.CanReduce ? Visit(node.Reduce()) : node;
        }

        // the frame's line kept at each statement of the lambda's own code (not of the lambdas nested in it)
        private sealed class LineSetter : ExpressionVisitor {
            private readonly ParameterExpression _frames, _depth;

            public LineSetter(ParameterExpression frames, ParameterExpression depth) {
                _frames = frames;
                _depth = depth;
            }

            protected override Expression VisitDebugInfo(DebugInfoExpression node) {
                if (node.IsClear || node.StartLine <= 0) {
                    return node;
                }
                return Expression.Block(node,
                    Expression.Call(_frames, typeof(PrecompiledFrames).GetMethod(nameof(PrecompiledFrames.SetLine)), _depth, Expression.Constant(node.StartLine)));
            }

            protected override Expression VisitLambda<T>(Expression<T> node) => node;

            protected override Expression VisitExtension(Expression node) => node.CanReduce ? Visit(node.Reduce()) : node;
        }

        private string _sourcePath;
        private byte[] _sourceBytes;
        private string _sourceMagicComments;

        /// <summary>
        /// The source of a `def' the method JIT may specialize (JitStub.IsCandidate), which the library keeps for it: the JIT
        /// works from the method's AST, and the compiled method has none (PrecompiledCode.ParseJitSource parses this at the
        /// method's first call). Kept only if it parses back, the way the runtime will parse it, to a method the JIT takes too.
        /// The file's frozen_string_literal comment goes before it, so that the JIT's String literals are the compiled body's.
        /// </summary>
        private string JitSource(RubyMethodBody body, MethodDefinition ast) {
            string path = body.Document?.FileName;
            if (path == null || AotHost.GetEncoding(body) != RubyEncoding.UTF8 || !IronRuby.Runtime.Jit.JitStub.IsCandidate(ast, _context)) {
                return null;
            }
            if (_sourcePath != path) {
                // what prism was given: the UTF-8 bytes of the file's code, whose offsets the AST's locations are
                _sourceBytes = System.Text.Encoding.UTF8.GetBytes(_context.CreateFileUnit(path).GetCode());
                _sourceMagicComments = PrecompiledCode.MagicComments(_sourceBytes);
                _sourcePath = path;
            }
            int start = ast.Location.Start.Index, end = ast.Location.End.Index;
            string text = start >= 0 && end > start && end <= _sourceBytes.Length ? System.Text.Encoding.UTF8.GetString(_sourceBytes, start, end - start) : null;
            if (text == null || !text.StartsWith("def", StringComparison.Ordinal)) {
                text = null;
            } else if (_sourceMagicComments != null) {
                text = _sourceMagicComments + text;
            }
            var parsed = text != null ? PrecompiledCode.ParseJitSource(_context, text, ast, path) : null;
            if (parsed == null || !IronRuby.Runtime.Jit.JitStub.IsCandidate(parsed, _context)) {
                Count("JIT candidates whose source does not parse back (not kept)");
                return null;
            }
            Count("method bodies whose source is kept for the JIT");
            Count("source kept for the JIT (chars)", text.Length);
            return text;
        }

        internal static string LocationKey(MethodDefinition def) => def.Location.Start.Index + ":" + def.Location.End.Index + ":" + def.Name;

        #endregion

        /// <summary>The files a library left out, and why: for what they use (UnsupportedFinder), or a top level too large (LargeMethodsJittedOver).</summary>
        public readonly List<(string Path, string Reason)> LeftOut = new();

        /// <summary>
        /// What compiled code does not run as the interpreter does (README part A, "Not run"), so that a file using it stays
        /// out of the startup library: refinements. A call of `using', `refine' or `import_methods' (or one sent by name)
        /// anywhere in the file; the refined methods were missing in compiled code (irb/completion.rb's Binding#eval_methods,
        /// and Tab completion raised NoMethodError). The rest of that list is either checked to run the same (eval and
        /// binding, define_method and TracePoint: check-startup.sh) or turns the library off (coverage, -d, tracing).
        /// </summary>
        internal sealed class UnsupportedFinder : Walker {
            private static readonly HashSet<string> _refinementMethods = new() { "using", "refine", "import_methods" };
            private static readonly HashSet<string> _sends = new() { "send", "__send__", "public_send" };
            private string _why;

            public static string Find(SourceUnitTree tree) {
                var finder = new UnsupportedFinder();
                finder.Walk(tree);
                return finder._why;
            }

            /// <summary>
            /// IronRuby.Aot unsupported file.rb... : prints "file: why" for each file a library would leave out for what it
            /// uses (startup-files.rb leaves them out of startup-files.txt).
            /// </summary>
            public static int Run(string[] files) {
                var context = AotHost.CreateContext(out _);
                foreach (var file in files) {
                    var path = Path.GetFullPath(file);
                    var tree = IronRuby.Prism.PrismAstBridge.Parse(context.CreateFileUnit(path), new RubyCompilerOptions(), ErrorSink.Default);
                    if (tree == null) {
                        Console.Error.WriteLine("syntax error in " + path);
                        return 1;
                    }
                    if (Find(tree) is string why) Console.WriteLine(path + ": " + why);
                }
                return 0;
            }

            public override bool Enter(MethodCall node) {
                string name = node.MethodName;
                if (_sends.Contains(name) && node.Arguments?.Expressions is { Length: > 0 } args && args[0] is SymbolLiteral symbol) {
                    name = symbol.Value as string ?? name;
                }
                if (_why == null && _refinementMethods.Contains(name)) {
                    _why = $"refinements (`{name}' at line {node.Location.Start.Line}), which compiled code does not run";
                }
                if (node.Block is BlockDefinition block) block.Walk(this);
                return true;
            }
        }

        // a `while' or `until' loop in a def's body or in a block in it, not in a nested def (see SerializeMethodBody)
        private sealed class WhileFinder : Walker {
            public bool Found;

            public static bool HasLoop(MethodDefinition def) {
                var finder = new WhileFinder();
                def.Body.Walk(finder);
                return finder.Found;
            }

            public override bool Enter(WhileLoopExpression node) {
                Found = true;
                return false;
            }

            public override bool Enter(MethodDefinition node) => false;

            public override bool Enter(MethodCall node) {
                if (node.Block is BlockDefinition block) block.Walk(this);
                return !Found;
            }
        }

        // the modules `extend M' names, by their last segment
        private sealed class ExtendWalker : Walker {
            private readonly HashSet<string> _names;
            public ExtendWalker(HashSet<string> names) { _names = names; }

            public override bool Enter(MethodCall node) {
                if (node.MethodName == "extend" && node.Arguments != null) {
                    foreach (var arg in node.Arguments.Expressions) {
                        if (arg is ConstantVariable c) _names.Add(c.Name);
                    }
                }
                if (node.Block is BlockDefinition block) block.Walk(this);
                return true;
            }
        }

        /// <summary>
        /// Frame labels ("Gem::Requirement#parse", "Gem::Requirement.create") that the runtime works out from
        /// the declaring module when the `def' runs; here they come from the lexical nesting. A qualified
        /// class name (class Gem::Requirement) is resolved the way the constant lookup most likely does it:
        /// its first segment against the enclosing modules, then against the modules compiled so far, and
        /// otherwise at the top level.
        ///
        /// A `def' run for another module than the one guessed here - the copy module_function makes of it, a def
        /// in class_eval or in a block - is compiled from its source at its first call (RubyMethodBody), so a wrong
        /// guess costs a parse, not a wrong label. So the guess is the copy most calls go to: for a module function
        /// (module_function or FileUtils' private_module_function) the module's singleton copy ("FileUtils.mkdir_p"),
        /// except in Kernel, whose functions are called without a receiver ("Kernel#sleep"), and in a module the files
        /// extend, whose functions the extended classes call (Gem::Deprecate#rubygems_deprecate, at every start).
        /// </summary>
        private sealed class FrameLabelWalker : Walker {
            private readonly Dictionary<string, string> _owners;
            private readonly RubyContext _context;
            // the names (last segment) of the modules the compiled files extend
            private readonly HashSet<string> _extended;
            // the module bodies (and blocks) the walk is in, innermost last
            private readonly List<Frame> _frames = new();
            private static readonly HashSet<string> _known = new();
            // the block of `X = Class.new do ... end' (Module.new, Struct.new, Data.define) and the module it makes
            private readonly Dictionary<MethodCall, string> _blockModules = new(ReferenceEqualityComparer.Instance);

            public FrameLabelWalker(Dictionary<string, string> owners, RubyContext context, HashSet<string> extended) {
                _owners = owners;
                _context = context;
                _extended = extended;
            }

            private sealed class Frame {
                // the full module path; null for a module whose name is not a constant path
                public string Path;
                // class << X: methods in it are singleton methods
                public bool Singleton;
                // module M (module_function applies to its methods)
                public bool IsModule;
                // after a bare `module_function' in the body: its methods are module functions
                public bool ModuleFunctions;
                // how deep in `def's the walk is in this body (a call there is not the body's)
                public int DefDepth;
                // the body's defs by name, the last one of each name
                public readonly Dictionary<string, MethodDefinition> Defs = new();
            }

            private Frame Top => _frames.Count == 0 ? null : _frames[_frames.Count - 1];

            /// <summary>Walks what follows as if in the body of the module of that full name (a module_eval's code).</summary>
            public void EnterModule(string path) {
                _frames.Add(new Frame { Path = path });
            }
            private string Enclosing => Top?.Path;

            private static List<string> Segments(ConstantVariable c, out bool global) {
                var result = new List<string>();
                global = false;
                for (IronRuby.Compiler.Ast.Expression q = null; c != null; c = q as ConstantVariable) {
                    result.Insert(0, c.Name);
                    q = null;
                    if (c.IsGlobal) { global = true; break; }
                    if (c.Qualifier == null) break;
                    q = c.Qualifier as ConstantVariable;
                    if (q == null) return null; // a computed qualifier
                }
                return result;
            }

            // the module a `class'/`module' definition names
            private string Resolve(ConstantVariable name) {
                var segments = Segments(name, out bool global);
                if (segments == null) return null;
                string rest = string.Join("::", segments);
                if (global) return rest;
                if (segments.Count == 1) {
                    return Enclosing == null ? rest : Enclosing + "::" + rest;
                }
                string first = segments[0];
                for (int i = _frames.Count - 1; i >= 0; i--) {
                    string m = _frames[i].Path;
                    if (m == null) continue;
                    if (m == first || m.EndsWith("::" + first, StringComparison.Ordinal)) {
                        return m + rest.Substring(first.Length);
                    }
                    if (_known.Contains(m + "::" + first)) {
                        return m + "::" + rest;
                    }
                }
                return rest;
            }

            // the module a constant refers to (class << Time, def Time.now): a module the enclosing ones or the top level
            // have under that name, if the files compiled so far define it or the runtime has it; null for anything else
            // (ENV, a class made by Class.new), which the runtime labels by its own name or not at all
            private string ResolveReference(ConstantVariable name) {
                var segments = Segments(name, out bool global);
                if (segments == null) return null;
                string rest = string.Join("::", segments);
                if (!global) {
                    for (int i = _frames.Count - 1; i >= 0; i--) {
                        string m = _frames[i].Path;
                        if (m != null && _known.Contains(m + "::" + segments[0])) {
                            rest = m + "::" + rest;
                            break;
                        }
                    }
                }
                return _known.Contains(rest) || IsRuntimeModule(rest) ? rest : null;
            }

            private bool IsRuntimeModule(string path) {
                object value = _context.ObjectClass;
                foreach (string segment in path.Split("::")) {
                    if (!(value is RubyModule module) || !module.TryGetConstant(null, segment, out value)) return false;
                }
                return value is RubyModule;
            }

            private void Push(string path, bool singleton, bool isModule) {
                _frames.Add(new Frame { Path = path, Singleton = singleton, IsModule = isModule });
                if (path != null) _known.Add(path);
            }

            private void Pop() {
                _frames.RemoveAt(_frames.Count - 1);
            }

            public override bool Enter(ClassDefinition node) { Push(Resolve(node.QualifiedName), false, false); return true; }
            public override void Exit(ClassDefinition node) { Pop(); }
            public override bool Enter(ModuleDefinition node) { Push(Resolve(node.QualifiedName), false, true); return true; }
            public override void Exit(ModuleDefinition node) { Pop(); }
            public override bool Enter(SingletonDefinition node) {
                // class << self: the module itself, its methods singleton ones; class << Time: Time's; class << obj: unknown
                string path = node.Singleton is SelfReference ? Enclosing
                    : node.Singleton is ConstantVariable c ? ResolveReference(c)
                    : null;
                Push(path, path != null, false);
                return true;
            }
            public override void Exit(SingletonDefinition node) { Pop(); }

            private static bool IsModuleFunctionCall(string name) => name == "module_function" || name == "private_module_function";

            // a call in a module body (not in a def of it)
            private Frame BodyOf(MethodCall node) {
                var top = Top;
                return node.Target == null && top != null && top.DefDepth == 0 ? top : null;
            }

            public override bool Enter(SimpleAssignmentExpression node) {
                if (node.Left is ConstantVariable name && node.Right is MethodCall call && call.Block is BlockDefinition &&
                    call.Target is ConstantVariable maker && maker.Qualifier == null && !maker.IsGlobal &&
                    (call.MethodName == "new" && (maker.Name == "Class" || maker.Name == "Module" || maker.Name == "Struct") ||
                     call.MethodName == "define" && maker.Name == "Data")) {
                    // its methods are first called once the module has the constant's name, which is when the runtime labels them
                    _blockModules[call] = Resolve(name);
                }
                return true;
            }

            public override bool Enter(MethodCall node) {
                // the Walker leaves out a call's block: its defs are those of a module made there (X = Class.new do ... end),
                // or of a module only the run knows (class_eval, refine), labelled by their bare name here
                if (node.Block is BlockDefinition block) {
                    _blockModules.TryGetValue(node, out string module);
                    Push(module, false, module != null && ((ConstantVariable)node.Target).Name == "Module");
                    block.Walk(this);
                    Pop();
                }
                var body = BodyOf(node);
                if (body != null && (node.Arguments == null || node.Arguments.IsEmpty)) {
                    if (node.MethodName == "module_function") {
                        body.ModuleFunctions = body.IsModule;
                    } else if (node.MethodName == "public" || node.MethodName == "private" || node.MethodName == "protected") {
                        body.ModuleFunctions = false;
                    }
                }
                return true;
            }

            // module_function :a, :b, or module_function def a ... end: once the arguments are walked
            public override void Exit(MethodCall node) {
                var body = BodyOf(node);
                if (body == null || !body.IsModule || !IsModuleFunctionCall(node.MethodName) || node.Arguments == null) {
                    return;
                }
                foreach (var arg in node.Arguments.Expressions) {
                    MethodDefinition def = arg as MethodDefinition;
                    if (def == null && arg is StringLiteral literal && literal.Value is string name) {
                        body.Defs.TryGetValue(name, out def);
                    }
                    if (def != null && def.Target == null) {
                        _owners[LocationKey(def)] = ModuleFunctionLabel(body, def.Name);
                    }
                }
            }

            private string ModuleFunctionLabel(Frame body, string name) {
                if (body.Path == null) return name;
                int colons = body.Path.LastIndexOf("::", StringComparison.Ordinal);
                string last = colons < 0 ? body.Path : body.Path.Substring(colons + 2);
                return body.Path == "Kernel" || _extended.Contains(last) ? body.Path + "#" + name : body.Path + "." + name;
            }

            public override bool Enter(MethodDefinition node) {
                var top = Top;
                string owner = top == null ? "Object" : top.Path;
                string label;
                if (node.Target != null) {
                    string target = node.Target is SelfReference ? (owner != "Object" ? owner : null)
                        : node.Target is ConstantVariable c ? ResolveReference(c)
                        : null;
                    label = target != null ? target + "." + node.Name : node.Name;
                } else if (top != null && top.Singleton) {
                    label = owner != null ? owner + "." + node.Name : node.Name;
                } else if (top != null && top.ModuleFunctions && top.DefDepth == 0) {
                    label = ModuleFunctionLabel(top, node.Name);
                } else {
                    label = owner != null ? owner + "#" + node.Name : node.Name;
                }
                _owners[LocationKey(node)] = label;
                if (top != null) {
                    if (top.DefDepth == 0 && node.Target == null) top.Defs[node.Name] = node;
                    top.DefDepth++;
                }
                return true;
            }

            public override void Exit(MethodDefinition node) {
                var top = Top;
                if (top != null) top.DefDepth--;
            }
        }
    }
}
