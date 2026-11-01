# Ahead-of-time IronRuby: Ruby -> IL in a saved DLL, and NativeAOT

This is a research prototype. Nothing in the main build or solution depends on `Util/aot`.
The short answers:

- **A. Ruby -> IL in a saved DLL: yes, it works.** `IronRuby.Aot compile` turns a Ruby
  program, and optionally IronRuby's own Ruby-level prelude (`ruby4.rb` and the files it
  requires, about 15k lines), into a .NET assembly. The assembly's methods are the compiled
  Ruby. A stock `dotnet app.dll` runs it with **zero Ruby parser calls**; a tripwire checks this.
- **B. The interpreter under NativeAOT: yes, it works, but only as an interpreter.** A 35-39 MB
  native `ir` runs the prelude and the samples. Getting there needed a DLR patch, trimming
  roots and a host change. Call-site rules can never be compiled to IL, so they are always
  interpreted.
- **C. The two combined: yes, it works.** Ruby -> IL -> ILC produces one native executable
  (`demo-native`, 51 MB). It starts with no parser and no JIT. Method dispatch still goes
  through DLR call sites whose rules are built and interpreted at run time.

All numbers below were taken on a shared 8-core box with a load average of 60-90 from other
agents. Wall times are very noisy. CPU times are a bit better but still inflated. Treat the
numbers as rough.

## A. Ruby -> IL in a saved assembly

### What was known, and what was verified

- `LambdaExpression.CompileToMethod` does not exist on .NET Core. The DLR still has the old
  save-to-disk infrastructure (`SavableScriptCode`, `ToDiskRewriter`, `LegacyScriptCode`), but
  it is compiled out (`FEATURE_LAMBDAEXPRESSION_COMPILETOMETHOD`) because it calls the missing
  API. The DLR's `ILGen` is only an emit helper. **The DLR carries no expression-tree compiler
  of its own.**
- Existing ports:
  - FastExpressionCompiler has `CompileFastToIL(ILGenerator)`. It only handles lambdas without
    closures: its nested lambdas and constants go through its own runtime closure objects.
    IronRuby's blocks are closures, so it does not fit.
  - The .NET Framework compiler in the MIT-licensed Microsoft Reference Source
    (`System.Core/Microsoft/Scripting/Compiler`) still has the MethodBuilder code path. That
    code path is what CompileToMethod used, including nested lambdas as private static
    methods closed over a `Closure` argument. **I ported that one.**

### The tree census (`IronRuby.Aot census file.rb`)

The census does two things:

- It transforms files as `ir` would. It also transforms every `def` body, which IronRuby
  otherwise compiles lazily from the AST at the first call.
- It reduces extension nodes and counts what a saved assembly cannot hold.

| | `samples/demo.rb` | `ruby4.rb` (the prelude) |
|---|---|---|
| expression nodes | 1,822 | 356,678 |
| lambdas / `def` bodies | 9 / 4 | 1,747 / 1,076 |
| dynamic call sites | 27 | 10,827 |
| live-object constants | 57 (14 kinds) | 14,373 (22 kinds) |
| calls to non-public members | 0 | 0 |

The live objects in `ruby4.rb`, and how each is re-created at load time:

| Live object | Count | Re-created as |
|---|---|---|
| `RubyContext` | 2,137 | `AotRuntime.Context` (one runtime per process) |
| `ConstantSiteCache` / `IsDefinedConstantSiteCache` | 2,117 / 20 | `new ...()` |
| `RubyEncoding` | 2,077 | its `IExpressionSerializable`, or a well-known static field |
| `RubySymbol` | 1,914 | `context.CreateSymbol(bytes, encoding)` |
| `WeakReference` | 1,911 | the `ConstantSiteCache.WeakMissingConstant` static field (found by identity) |
| `string[]` (local variable names) | 1,463 | array literal |
| `RubyMethodBody` | 1,076 | see below; this is the hard one |
| `BlockDispatcher*` | 970 | `BlockDispatcher.Create(...)` from its private fields, plus the parameter signature |
| `CallSite<T>` constants | 482 | a static `CallSite<T>` field made with `Create(binder)` |
| `BinaryOpStorage` | 94 | `new BinaryOpStorage(context)` |
| `StrongBox<RubyRegex>` / `StrongBox<MutableString>` (empty caches) | 41 / 28 | `new StrongBox<T>()` |
| `Range` (integer literal) | 39 | `new Range(int, int, bool)` |
| `byte[]` | 4 | array literal |

Every binder is a `RubyMetaBinder` and therefore implements `IExpressionSerializable`. All
of them describe themselves as `X.MakeShared(...)`. The compiler rewrites that to the
runtime-bound `X.Make(context, ...)`, which avoids the cross-runtime checks shared binders
put in their rules.

One call site has more than 16 arguments. Its delegate type is created in an in-memory
assembly. The compiler re-makes it in a tiny saved assembly of its own
(`<name>.Delegate0.dll`) and loads that back.

**This list decides feasibility, and it is short and tractable.** The one real design
problem is `RubyMethodBody`. Two things make it hard:

- A `def` is compiled from the AST at the first call.
- The declaring scope and module are baked into that compilation as constants.

The prototype solves it in three steps:

1. It transforms each body with the scope and module as lambda parameters, producing a
   factory `(RubyScope, RubyModule) => Delegate` that is compiled into the assembly.
2. It keeps only a stub AST at run time: a header with the name, parameters, signature,
   location and `UsesBlock`. `Method#arity`, `#parameters`, dispatch and similar features
   read from that header.
3. It adds a `RubyMethodBody` constructor that takes the factory in place of compiling the
   AST.

### What the compiler does (`IronRuby.Aot compile`)

1. **Parse and transform** with prism, exactly as `ir` does. This also transforms every
   `def` body as described above.
2. **Rewrite** (`AotCompiler.Rewriter`):
   - Every extension node is reduced.
   - Every live constant becomes a static field. The field is initialized **lazily on first
     use** (`field ?? (field = init)`), because eager initialization of the prelude's
     ~19.6k constants cost 2.3-3.4 s before any Ruby ran; lazy initialization brought that
     to 0.8 s.
   - Every `DynamicExpression` becomes `site.Target(site, args)` over a static
     `CallSite<T>` field.
3. **Compile** with the ported LambdaCompiler (`ExpressionCompiler/`, about 10.8k lines) into
   `PersistedAssemblyBuilder` methods. The assembly is saved with an entry point, a
   `runtimeconfig.json` and the IronRuby DLLs, but without prism.
4. **Run** through `AotRuntime.Main`:
   - It sets up the runtime the way `ir` does.
   - It registers the precompiled library files with the loader
     (`Loader.RegisterPrecompiledFile`). `require` still resolves the file on the load path,
     then runs the compiled code instead of parsing the file.
   - It runs the main file.
   - `RubyContext.AlternativeParser` is replaced by a counter. `IR_AOT_FORBID_PARSE=1` makes
     any parse fatal.

Porting notes:

- The Framework compiler used internal members of the expression node classes. These are
  re-expressed over the public API with C# 14 extension members (`Compat.cs`). The
  `StackSpiller` constructors became public factories.
- `Closure` and `RuntimeOps` are not public on .NET Core, so the saved IL references
  `IronRuby.Aot.Runtime.Closure`.
- **.NET 10 bug found:** `ControlFlowBuilder.CopyCodeAndFixupBranches` (System.Reflection.Metadata,
  used by `PersistedAssemblyBuilder` at save time) corrupts the IL when a short branch's
  operand is the last byte of a BlobBuilder chunk. Saving `ruby4.rb` failed with
  `ArgumentOutOfRangeException ('start')`. The workaround is to emit only long branch forms.

Changes to IronRuby itself. All are small and internal; none changes the behaviour of a
normal build.

- `InternalsVisibleTo("IronRuby.Aot")`.
- A `MethodDefinition.TransformBody` overload that takes the scope and module as
  expressions. The old overload now calls it.
- A precompiled-factory constructor on `RubyMethodBody`.
- `Loader.RegisterPrecompiledFile`.
- For part C: in `MethodDispatcher`, a check that applies only when dynamic code is
  unsupported (see below).

### Reproduce

```sh
dotnet build Util/aot/IronRuby.Aot -c Release -p:DlrSourceDir=/root/workspace/dlr/src/core
A=Util/aot/IronRuby.Aot/bin/Release/net10.0/IronRuby.Aot
$A census Util/aot/samples/demo.rb Src/StdLib/ironruby/ruby4.rb
$A selftest /tmp/st                                   # the ported compiler alone: closures, try/catch, switch
$A compile --prelude -o /tmp/demo Util/aot/samples/demo.rb
IR_AOT_TRACE=1 IR_AOT_FORBID_PARSE=1 dotnet /tmp/demo/demo.dll   # "parser calls: 0"
Util/aot/build-samples.sh /tmp/ironruby-aot            # hello/demo/bench x {noprelude, prelude, r2r}
python3 Util/aot/measure.py -n 5 'a=cmd' 'b=cmd'       # best-of-N wall and CPU
```

`--r2r` runs crossgen2 (ReadyToRun) over the saved assembly and over IronRuby's assemblies.
`--eager-init` switches back to initializing all constants at load time.

### Results

All five samples produce the same output as `./ir.sh`:

- `demo.rb`: fib, a class with state, blocks, string interpolation, an exception.
- `errors.rb`: backtraces and an uncaught error, including the exit code.
- `hello.rb`, `bench.rb`, `loop.rb`.

Backtrace frame labels (`Widget#explode`, `block in ...`, `<main>`) are correct. Paths are
absolute, where `ir` prints them relative.

Output sizes:

| Build | `.dll` size |
|---|---|
| `demo.rb` alone | 21 KB |
| with the prelude (lazy initialization) | 4.3 MB |
| with the prelude, ReadyToRun | 13.3 MB |

Compiling with the prelude takes 15-21 s. It produces about 19.6k constant fields, 12,328
call sites and 1,273 `def` bodies compiled ahead of time.

**Startup, `hello.rb`, best of 5 (load average ~90):**

| | wall | CPU |
|---|---|---|
| `./ir.sh` Release net10.0 | 9.60 s | 4.02 s |
| `./ir.sh` ReadyToRun (`Util/publish-r2r.sh`) | 6.60 s | 2.92 s |
| AOT dll + prelude | 7.30 s | 3.07 s |
| AOT dll + prelude + `--r2r` | **3.75 s** | **1.50 s** |

The `noprelude` row is not a fair comparison and is left out. It ran in 1.20 s wall /
0.44 s CPU, but without `ruby4.rb` there is no `Array#sum`, so `hello.rb` failed.

Where the time goes (single `IR_AOT_TRACE` runs, so unsure):

- **Without R2R:** 4,574 methods were JIT-compiled, taking 4.0 s of JIT time.
- **With `--r2r`:** the runtime was ready in 0.29 s, and the `ruby4.rb` top level took
  1.47 s. 908 methods were still JIT-compiled (0.7 s). In another run, 376 of the 961
  JIT-compiled methods were `CallSite.Target` rule delegates, which the DLR compiles at run
  time.

**The IL is there. Startup is now bounded by run-time rule creation, not by parsing.**

**Steady state, `bench.rb`, best round of 5, in ms. UNSURE: runs varied up to 3x between
repeats under this load:**

| | fib(25) | vectors | strings |
|---|---|---|---|
| CRuby 4.0.6 | 26 | 383 | 143 |
| `ir` default (`-X:JIT`/`-X:OSR` on) | 2.3 | 804 | 588 |
| `ir -X:NoJIT -X:NoOSR` | 203 | 1,291 | 368 |
| AOT dll (3 runs) | 199-248 | 681-1,071 | 338-1,291 |

The AOT dll is roughly on par with `ir` without its method JIT. **It cannot use `-X:JIT`:**
that JIT specializes from the `def`'s AST body, which the saved assembly does not have. So
`fib` is about 100x slower than `ir`'s default.

## B. The interpreter under NativeAOT

B2 below supersedes this host with the real `ir`; this section is the first prototype's record.
To build and run it (the DLR patch is applied to a private copy; the shared checkout is not
touched):

```sh
Util/aot/NativeAot/make-dlr-copy.sh /tmp/dlr-aot
dotnet publish Util/aot/NativeAot/ir-native.csproj -c Release -p:DlrSourceDir=/tmp/dlr-aot/src/core
Util/aot/NativeAot/ir-native.sh -X:NoJIT -X:NoOSR --disable-gems Util/aot/samples/demo.rb
```

`ir-native.csproj` builds the same host with `PublishAot`, rooting IronRuby, the DLR and
prism. With `-p:PublishAot=false` it builds a JIT binary that takes the same no-dynamic-code
paths, which is useful for debugging. `IR_FIRST_CHANCE=N` prints the first N distinct
exceptions; that is how the walls below were found.

The publish produces 292 IL3050 warnings (`RequiresDynamicCode`) plus about 330 trimming
warnings.

**Walls, in the order they were hit:**

1. **`System.Configuration`.** `ScriptRuntimeSetup.ReadConfiguration` fails under AOT. Fix:
   the host builds its `ScriptRuntimeSetup` directly.
2. **UTF-7 disabled.** A `RuntimeHostConfigurationOption` does not override the SDK's baked-in
   feature switch. Fix: `<EnableUnsafeUTF7Encoding>true</EnableUnsafeUTF7Encoding>`.
3. **`LightLambda.MakeRun5<...>` has no native code.** `MakeGenericMethod` over value types
   fails under AOT. This is the IL3050 wall that sits on every call site. It is fixed by
   `Build/dlr-patches/aot/0001-interpreter-only-without-dynamic-code.patch`. When
   `RuntimeFeature.IsDynamicCodeSupported` is false, the patch changes three things:
   - `LightLambda` falls back to an `object[]` thunk for delegate types that have no native
     instantiation. System.Linq.Expressions interprets the thunk.
   - Lambda and loop compilation thresholds are set to infinity. Compiling there only hands
     the code to System.Linq.Expressions' own interpreter, which is slower.
   - `CallInstruction` uses reflection invoke for signatures that contain value types,
     instead of trying the generic `FuncCallInstruction<...>` and catching the failure.

   In short, **call-site rules (the binders' output) are always interpreted.** This answers
   the question in the brief: there is a fallback, and it is the DLR's own interpreter.
4. **CLR interop hits the trimmer.** `ruby4.rb` calls `System::Type.get_type`, `System::Math`,
   `System::GC` and similar APIs through reflection, and IronRuby's binders look up
   conversion operators and members by name. Fix: `NativeAot/roots.xml` lists the needed
   types one by one.

   Rooting `System.Private.CoreLib` whole does not link (`undefined reference to
   RhIsGCBridgeActive`). So **any Ruby program that uses other .NET types through interop
   needs them rooted by hand.** This is inherent to trimming.
5. **Prelude load took minutes, then segfaulted.**
   - Every missing generic instantiation surfaced as a caught exception
     (`MissingTemplateException`, "missing native code").
   - Under that load, backtrace handling looped
     (`Exception#set_backtrace` -> `Location.__parse__` -> `MatchData#[]`).
   - `hello.rb` took 562 s wall and then segfaulted. The segfault was not investigated
     further; it went away with the wall 3 and 4 fixes.

**Results with all fixes (single runs, UNSURE):**

- The native binary is 35-39 MB. `demo.rb` and `errors.rb` produce the right output, and so
  does `hello.rb` with the full prelude.
- Backtraces contain extra `:0:in 'Throw'` / `'Run'` frames. This is cosmetic.
- `loop.rb`, in ms:

  | | while loop, 1M iterations | 200k calls |
  |---|---|---|
  | native | 1,430 | 482 |
  | `ir -X:NoJIT -X:NoOSR` | 311 | 380 |
  | `ir` default | 155 | 665 |
  | CRuby | 67 | 42 |

  Before the threshold patch the loop took 3.1-6.0 s.
- **The native `ir`'s startup time was not measured.**
- The JIT build without dynamic code ran `hello.rb` with `--disable-gems` in 3.25 s wall /
  2.77 s CPU. That was measured before the `CallInstruction` fix.

## B2. The real `ir` as a NativeAOT executable (supersedes `NativeAot/`)

`Src/Console/Ruby.Console.csproj` publishes the console host itself with NativeAOT, and
`IR_CONFIG=NativeAOT ./ir.sh` runs it the way it runs the R2R host. The DLR it is built against
must have `Build/dlr-patches/*.patch` and then `Build/dlr-patches/aot/*.patch` applied.

```sh
D="-p:DlrSourceDir=$DLR -p:IronRubyTargetFrameworks=net8.0"           # or net10.0, then IR_TFM=net10.0
dotnet publish Src/Console/Ruby.Console.csproj -c Release -r linux-x64 -f net8.0 \
  -p:IronRubyNativeAot=true $D -o Src/Console/bin/NativeAOT/net8.0 > pub.log   # about 3 min
IR_CONFIG=NativeAOT ./ir.sh -e 'puts 1'
python3 Util/aot/warn-census.py pub.log        # publish with -p:TrimmerSingleWarn=false first
```

Not `-p:PublishAot=true`: as a global property it reaches the DLR projects too, and their net462
and netstandard2.0 targets fail restore (NETSDK1207). `IronRubyNativeAot` turns it on for the
console project only. None of the changes below does anything in a process with dynamic code.

### The dynamic-code dependencies, and what the NativeAOT build does about each

| Dependency | Where | Under NativeAOT |
|---|---|---|
| call-site rules compiled after N hits (`Expression<T>.Compile()`) | DLR `DynamicUtils` `CachedBindingInfo` | rules stay in the DLR interpreter, no hit countdown (aot patch) |
| interpreted lambdas and loops compiled after N calls / iterations | DLR `LightLambda`, `EnterLoopInstruction` | thresholds infinite (aot patch) |
| typed interpreter thunks `LightLambda.MakeRunN<...>` (`MakeGenericMethod`) | DLR `LightLambda.MakeDelegate` | reference-type delegates work (canonical code); value-type ones fall back to an `object[]` thunk that System.Linq.Expressions interprets: 3 delegate types in `ir -e 1` |
| typed call instructions `FuncCallInstruction<...>` (`MakeGenericType` + `Activator`) | DLR `CallInstruction.Create` | tried first: every {object, primitive} signature up to 3 arguments is instantiated statically by `FastCreate`, the type loader builds others from canonical templates; a failure falls back to reflection invoke (0 in `ir -e 1`) |
| IronRuby's method JIT and OSR (`Lambda.Compile()`, `MakeGenericType(Func<...>)`) | `Runtime/Jit` | off by default (`RubyOptions`) |
| Ruby subclass of a CLR class (`TypeBuilder` in a dynamic assembly) | `RubyTypeDispenser`, `ClsTypeEmitter` | 159 subclasses generated ahead of time for the CLR bases of library classes (`gen-subclasses.rb`); any other base type, or a Ruby class that includes a CLR interface, raises PlatformNotSupportedException |
| precompiled rule dispatchers `RubyObjectMethodDispatcher<T...>` (`MakeGenericType` + `Activator`) | `MethodDispatcher` | none over value types (commit 469a95a4): those calls get an ordinary interpreted rule |
| `CallSite<T>.Create` / update delegates | System.Linq.Expressions | works (61 IL3050 warnings) |
| library initializers, `TryGetClrMember`, binders looking members up by name | `Loader`, `RubyClass`, DLR binders | IronRuby, its libraries, prism and the DLR are rooted whole (`TrimmerRootAssembly`) |
| CLR interop on BCL types (reflection over trimmed types) | `RubyClass.TryGetClrMember` | `NativeAot.roots.xml` keeps the ~95 types the prelude and the stdlib use; any other type has lost members (`ArrayList.new`: "allocator undefined", `Dictionary[String, Object]#add` undefined) |
| `MakeGenericType` / `MakeGenericMethod` over value types from Ruby (`List[T]`, generic methods, `StrongBox<struct>` for by-ref struct parameters, `System::Array[T]`) | `ModuleOps.Of`, `RubyMethodGroupBase`, overload resolution | works only for instantiations already in the image (`List[System::Int32]` does; `StringBuilder#append` fails over `StrongBox<AppendInterpolatedStringHandler>`) |
| `DynamicMethod` calli stubs, delegate types in a dynamic assembly | `Fiddle`, `Win32API` | PlatformNotSupportedException |
| delegate types with more than 17 parameters (`MakeNewCustomDelegate`) | DLR `DelegateHelpers` | would throw; not hit by the specs |
| `ScriptRuntimeSetup.ReadConfiguration` (System.Configuration) | host | the host builds the setup directly |
| UTF-7 feature switch baked in at compile time | SDK | `EnableUnsafeUTF7Encoding` |
| S.L.E interpreter, reflection and `ExceptionDispatchInfo` frames in backtraces | `RubyStackTraceBuilder` | hidden (they broke `require_relative`) |

`LambdaExpression.Compile()` never produces a warning: without dynamic code it quietly returns an
interpreted delegate, so the warnings undercount it. The ILCompiler's warnings
(`warn-census.py`, net8.0, `TrimmerSingleWarn=false`): 636 distinct, 148 in IronRuby, 343 in the
DLR, 129 in the BCL, 16 elsewhere (AngleSharp). By code: IL3050 (RequiresDynamicCode) 342,
IL2026 75, IL2070 54, IL2075 52, IL2060 26, IL2111 18, IL2072 13, IL2067 12, IL2057 11, IL2055 8,
IL2046 7, 8 rarer codes 18. By API: `MakeGenericType` 168, `CallSite<T>.Create` 62,
`MakeGenericMethod` 59, `Type.GetMethod` 48, `Array.CreateInstance` 30, `GetConstructor` 24,
`Expression.NewArrayInit` 20, `Activator.CreateInstance` 19, `Delegate.CreateDelegate` 18,
Reflection.Emit 16. net10.0 reports 547 (its BCL is annotated).

### Results (2026-11-01, best of 11 interleaved runs under bench-lock, load 7-8)

| | R2R host (d96bab0e) | NativeAOT net8.0 | NativeAOT net10.0 | CRuby 4.0.6 |
|---|---|---|---|---|
| `-e 1` | 0.986 s | 0.637 s | 0.590 s | 0.090 s |
| `-e 'require "set"; require "json"'` | 1.097 s | 0.733 s | 0.661 s | |
| `Util/bench/bench.rb --list` | 1.028 s | 0.657 s | 0.590 s | |
| `--disable-gems -e 1` | 0.613 s | 0.355 s | 0.326 s | 0.011 s |
| empty `ruby4.rb`, `--disable-gems -e 1` (the floor) | 0.263 s | 0.076 s | 0.083 s | |
| peak RSS, `-e 1` | 116 MB | 113 MB | 104 MB | 15 MB |
| size | 25 MB + the shared runtime (69 MB) | 49.4 MB + libprism.so 3.2 MB | 42.6 MB + 3.2 MB | |

On a quiet box (load 1-2) the R2R host runs `-e 1` in 0.82 s and the NativeAOT one in 0.53-0.58 s.
NativeAOT removes the fixed cost - runtime start, JIT, R2R fix-ups: the floor drops from 0.19-0.26 s
to 0.07 s - but running the prelude and rubygems in the interpreter costs about as much as it does
on the R2R host (0.5 s). `ir -e 1` does not get under 0.3 s this way; NativeAOT keeps whatever a
cheaper prelude saves.

Confirmation run on the same binaries (2026-11-01 17:38-17:47, N=11-15 interleaved under bench-lock,
load 1.5 rising to 7-8 while another workflow built; best / median):

| | R2R host (d96bab0e) | NativeAOT net8.0 | NativeAOT net10.0 | CRuby 4.0.6 |
|---|---|---|---|---|
| `-e 1` | 0.816 / 0.926 s | 0.525 / 0.600 s | 0.480 / 0.565 s | 0.053 / 0.088 s |
| `-e 'require "set"; require "json"'` | 1.013 / 1.166 s | 0.647 / 0.744 s | 0.597 / 0.676 s | 0.064 / 0.072 s |
| `Util/bench/bench.rb --list` | 0.999 / 1.044 s | 0.617 / 0.666 s | 0.584 / 0.602 s | 0.058 / 0.065 s |
| `--disable-gems -e 1` | 0.532 / 0.606 s | 0.294 / 0.344 s | | |
| peak RSS, `-e 1` | 116 MB | 114 MB | 105 MB | 19 MB |

This branch's own R2R host starts like the baseline's (0.874 / 0.927 s against 0.873 / 0.937 s,
N=11): the generated subclasses and the aot DLR patch cost a JIT process nothing.
`DOTNET_GCgen0size=0x4000000` does not change the NativeAOT start (0.504 / 0.598 s).

With the sp/w3-hooks commits (d96bab0e..d720cbf1: default no-op hooks left out, 1933 -> about 1130
binds) cherry-picked on top, in a scratch worktree, the NativeAOT `ir` starts 7-10% faster - more
than the 0-5% they give the R2R host, since every bind is interpreted here. N=15, best / median:
`-e 1` 0.535 / 0.582 -> 0.500 / 0.525 s (R2R baseline in the same run: 0.855 / 0.899 s),
require set/json 0.640 / 0.693 -> 0.588 / 0.617 s, `bench.rb --list` 0.582 / 0.609 -> 0.518 /
0.547 s. That build passes spec/language too (80 files, 2934 examples, 5563 expectations, 0F/0E).

Correctness: spec/language passes on the NativeAOT binary (80 files, 2934 examples, 5563
expectations, 0 failures, 0 errors; 74 s against 107 s on the R2R host), and so do the C# suite
and spec/language on the JIT build of the same tree.

Steady state (`Util/bench/bench.rb`, best of 3, seconds; the R2R host with and without
IronRuby's method JIT and OSR):

| | R2R | R2R `-X:NoJIT -X:NoOSR` | NativeAOT | CRuby |
|---|---|---|---|---|
| call_empty | 0.140 | 0.255 | 3.504 | 0.066 |
| call_kwargs | 0.250 | 0.340 | 2.700 | 0.056 |
| yield_0 | 0.355 | 0.351 | 4.801 | 0.116 |
| ivar_set | 0.188 | 0.344 | 4.347 | 0.098 |
| int_arith | 0.043 | 0.431 | 10.554 | 0.114 |
| float_arith | 0.038 | 0.287 | 8.619 | 0.179 |
| while_loop | 0.014 | 0.161 | 4.037 | 0.047 |
| each_loop | 0.218 | 0.201 | 3.982 | 0.164 |
| str_concat | 0.378 | 0.412 | 2.357 | 0.366 |
| hash_lookup | 0.235 | 0.271 | 4.156 | 0.128 |
| raise_rescue | 2.727 | 2.565 | 11.413 | 0.132 |
| method_missing | 0.151 | 0.152 | 1.863 | 0.106 |
| fib | 0.015 | 0.256 | 3.063 | 0.052 |
| mandelbrot | 0.078 | 0.246 | 6.991 | 0.166 |
| nbody | 0.246 | 0.250 | 6.105 | 0.161 |
| sort_strings | 0.994 | 0.923 | 0.776 | 0.226 |
| string_build | 0.430 | 0.366 | 1.162 | 0.147 |

Interpreter-only is 23x slower than the R2R host (geometric mean; 0.8x to 290x), 11x slower than
the R2R host without its method JIT, and 32x slower than CRuby. Code that spends its time in the
C# library (sort_strings, string_build) is not slower. The aot patch's three changes - rules stay
in the DLR interpreter, typed call instructions over value types, a cached `ProducedStack` - took
the benches 10-35% and `-e 1` 16% below the first version of this build.

### Blockers, and what each would take

- **Steady state** (inherent): no rule, block or method is ever compiled. Prebuilding rule
  shapes or typed dispatchers over value types might win 2x in 1-2 weeks; it cannot close a 10-300x gap.
- **CLR interop on arbitrary BCL types**: trimmed members. Rooting more assemblies whole, or a
  scan of `System::` constants in the program, 2-3 days; generic instantiations over value types
  stay partial.
- **Ruby subclasses of CLR types, CLR interfaces in Ruby classes**: impossible without
  Reflection.Emit beyond a pregenerated list. A clear error and documentation, 1 day.
- **Fiddle and Win32API**: `DynamicMethod` calli stubs. Precompiled function-pointer thunks for
  the common signatures, 3-5 days.
- **Shipping the DLR patch**: everything in it is guarded by `IsDynamicCodeSupported` (the
  `ProducedStack` cache is safe everywhere), so it can move up to `Build/dlr-patches/` after
  the 0100 patches (it is generated against them). Under 1 day plus review.
- **CI**: a NativeAOT publish (3-5 min) and a spec/language run on it, 1 day.

## C. Ruby -> IL -> one native executable

```sh
Util/aot/NativeProgram/build.sh Util/aot/samples/demo.rb /tmp/w   # -> /tmp/w/demo-native/demo-native
IR_AOT_TRACE=1 IR_AOT_FORBID_PARSE=1 /tmp/w/demo-native/demo-native
```

How the build works:

1. `IronRuby.Aot compile --prelude` produces the IL.
2. ILC compiles that assembly (rooted, reached through `RubyProgram.Main`) together with
   IronRuby, built against the patched DLR copy.

The result for `demo.rb` is 51 MB. It gives the right output with **0 parser calls and 0
JIT-compiled methods**:

| Step | Time (one run, UNSURE) |
|---|---|
| runtime ready | 37 ms |
| `ruby4.rb` top level | 663-867 ms |
| total | about 1.0 s |

**What stays dynamic.** Every Ruby method call, operator and conversion still goes through
a `CallSite<T>`. Its rules are built by IronRuby's binders at run time and, without a JIT,
interpreted. Pre-binding the monomorphic common case is plausible, but it is not built. It
would mean emitting a guarded direct call in the saved IL: check the receiver's class
version, then call the compiled `def` factory's delegate.
`RubyModule.GlobalMethodVersion` (see `-X:JIT`) already gives a sound one-integer guard.

**The value-type dispatcher limitation.** IronRuby's precompiled rule dispatchers
(`RubyObjectMethodDispatcher*<T1..Tn>`) are built with `MakeGenericType` over the call
site's argument types. Under NativeAOT the instantiations over value types (e.g. `<int>` in
`fib(n - 1)`) do not exist. Commit 469a95a4 makes `MethodDispatcher.CreateDispatcher` return
null in that case when dynamic code is unsupported. The binder then builds an ordinary
(interpreted) rule. Calls with `int` arguments therefore lose the fast dispatcher. Normal
builds are unaffected, because the check is behind `!IsDynamicCodeSupported`.

## Limits and next steps (rough effort)

- **Next: ReadyToRun follow-up.** `--r2r` exists and is measured above (3.75 s / 1.50 s CPU
  vs 6.60 s / 2.92 s for R2R `ir`).
  - I had started an `--inputbubble` crossgen2 build (all assemblies in one version bubble),
    to cut the remaining ~900 JIT-compiled methods. It ran once without being measured.
  - Worth doing with care on an idle box, together with a proper startup comparison against
    the native binaries. About 1 day.
- **Method JIT for AOT bodies.** Serialize enough of the `def` AST, or run the method JIT's
  specialization at compile time and emit the specialized body with its guard. 1-2 weeks.
  This would close the 100x `fib` gap.
- **Pre-bound call sites** (the monomorphic guard + direct call described in C). About 1-2
  weeks for Ruby-to-Ruby calls. It removes most run-time rule creation, which is the startup
  and NativeAOT bottleneck.
- **Correctness breadth.** Only 5 samples plus the prelude were run.
  - Not run: specs, `eval`/`binding` in compiled code, `define_method`, refinements,
    coverage, TracePoint (compiled with `SavePath` set, which turns off OSR and coverage).
  - Frame labels come from lexical nesting and may be wrong for methods defined through
    `class_eval` and similar.
  - Lazy constant initialization races benignly: two threads may create two `RubyMethodBody`
    objects for one `def` at first use.
  - `RuntimeVariablesExpression` and `Quote` are not supported by the port.
  - Standard-library files that are not compiled in are still parsed at run time; the
    tripwire counts them.

  Several weeks to run the spec suite through the AOT path.
- **NativeAOT interop** needs a per-program list of rooted .NET types. A compile-time scan of
  `::System::X` constants in the Ruby would get most of it. About 2-3 days.
- **Upstreaming.**
  - The DLR patch is small and safe: it only acts when dynamic code is unsupported.
  - The `PersistedAssemblyBuilder` short-branch bug is worth reporting to dotnet/runtime.

`Build/dlr-patches/aot/` is deliberately a subdirectory, so CI's `Build/dlr-patches/*.patch`
glob does not apply it to normal builds.

## Layout

| Path | Contents |
|---|---|
| `IronRuby.Aot/` | the compiler, the census, `Runtime/AotRuntime.cs` (load-time support) and `ExpressionCompiler/` (the ported CompileToMethod) |
| `NativeAot/` | part B's native `ir` host (superseded by `Src/Console` with `-p:IronRubyNativeAot=true`, part B2) |
| `gen-subclasses.rb` | generates the prebuilt CLR subclasses NativeAOT uses for Ruby subclasses of library classes |
| `warn-census.py` | counts a NativeAOT publish's trim and AOT warnings by code, origin and API |
| `NativeProgram/` | the part C build |
| `samples/` | the Ruby samples |
| `build-samples.sh`, `measure.py` | reproduction and measurement scripts |
