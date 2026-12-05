# Ruby code without tiered PGO: measurement and design note

Status: measured (round fifteen of perf/aotosr, 2026-11-29), nothing built. Any change to the compile pipeline goes on
a branch of its own, after Largo/ironruby#303.

## The finding

Every Ruby method and block IronRuby compiles at run time is a `DynamicMethod`: `RubyScriptCode.CompileLambda` light-
compiles the body (`LambdaExpression.LightCompile`), and the DLR's interpreter compiles it to IL after its threshold
through `System.Linq.Expressions`' LambdaCompiler, which only targets `DynamicMethod` on .NET Core. A `DynamicMethod`
is compiled once, fully optimized, and never again: it is not part of tiered compilation, so it gets no Dynamic PGO
(guarded devirtualization of the sites' `Target` delegates and of virtual calls, hot/cold layout, profile-driven
inlining). The C# runtime around it does get PGO, and so does the startup library's precompiled code
(IronRuby.Startup.dll, `Util/aot`), whose bodies are ordinary static methods.

This is why some core methods ran faster precompiled than compiled from source once the startup library's tier-up
(`PrecompiledTierStub`) compiled them from source. On the R2R host, `Util/bench/core-small.rb`, `ab.rb -r 4`, ns:

| shape | static method, PGO | static method, `DOTNET_TieredPGO=0` | DynamicMethod, `TieredPGO=0` | DynamicMethod | static/DM |
|---|---|---|---|---|---|
| `filter_map` | 427.9 | 542.8 | 563.9 | 503.3 | 0.85 |
| `hash_group_by` | 731.9 | 1021.0 | 1015.6 | 852.6 | 0.86 |
| `hash_each_w_obj` | 709.2 | 895.0 | 912.4 | 779.8 | 0.91 |
| `hash_filter_map` | 554.6 | 802.1 | 752.0 | 639.1 | 0.87 |
| `inject_sym` | 285.9 | 405.9 | 383.5 | 287.8 | 0.99 |
| `zip` | 455.1 | 595.7 | 586.8 | 491.3 | 0.93 |

"Static method" is the precompiled body run with `DOTNET_ReadyToRun=0 IR_AOT_TIER_UP=0` (the JIT compiles it, tiered);
"DynamicMethod" is the same def compiled from source with `-X:NoAdaptiveCompilation` (compiled directly, without the
interpreter first) and `IR_STARTUP_DLL=none`. With PGO off the two are the same (543 against 564, 1,021 against
1,016): the gap is the Ruby body's own PGO, not its constants (perf/lconst already took their casts out) nor the code
the two compilers emit. Turning PGO off also slows the DynamicMethod (564 against 503): the C# helpers it calls lose
theirs.

Ruled out first (no change to the source arm): `-X:NoOSR`, `-X:NoJIT`, `IR_PARKED_SCOPES=0`, `IR_LIGHT_FRAMES=0`,
`IR_NESTED_PROCS=0`, `IR_PARKED_BLOCK_SCOPES=0`, `IR_SCOPE_HELD_BLOCKS=0`, `IR_PASSED_BLOCKS=0`, `IR_LIGHT_BLOCKS=0`,
`IR_IGNORED_BLOCKS=0`. The interpreter-first compilation is a small part of its own: `-X:NoAdaptiveCompilation` takes
`filter_map` 523 -> 501 and `hash_group_by` 872 -> 841 (the DLR's closure rewrite of a light-compiled lambda). Under
`Util/perf/callgrind/count.sh`, which runs with tiered compilation off (no PGO anywhere, ReadyToRun code as it is),
`filter_map` still counts 10,300 instructions precompiled against 11,831 from source with NoAdaptive: about 1,500
instructions that this round did not explain.

## Which emitted methods tier up (.NET 10.0.15)

`Util/perf/pgoprobe` emits one body - a loop of virtual calls through an abstract class with one implementation and of
delegate calls, as a Ruby body calls its sites - three ways, and `DOTNET_JitStdOutFile=f DOTNET_JitDisasmSummary=1`
lists what the JIT made of it:

| emitted as | tiers | ns a call (best of 5, after 400,000 calls) |
|---|---|---|
| `DynamicMethod` | FullOpts, once | 129-137 |
| static method of a **collectible** `AssemblyBuilder` (`RunAndCollect`) | FullOpts, once | 133-135 |
| static method of a non-collectible `AssemblyBuilder` (`Run`) | Instrumented Tier0, Tier1 with PGO | 111-124 |

So a collectible assembly does not help: its methods are not tiered, as `DynamicMethod`s are not. Only code in an
assembly that is never unloaded gets PGO. .NET 11 was not available in this session (only the 10.0 SDK and runtime);
`dotnet run --project Util/perf/pgoprobe -p:ProbeTfm=net11.0 -- collectible` (not `-f net11.0`, whose restore writes
net10.0's assets only) with the JIT listing above answers it there, and is
the first thing to check before any building.

## What compiling hot bodies into a non-collectible assembly would cost

Measured with the probe (.NET 10, 2,000 methods each):

- **Emitting.** A `DynamicMethod` and its first call: 160-176 us. A type with one static method in an existing
  `ModuleBuilder`, `CreateType` and the first call: 186-207 us, about 15% more. One type per method, since a type
  cannot take methods once created.
- **Memory that is never freed.** About 1.3 KB of managed memory per type and method (`GC.GetTotalMemory`), plus the
  type loader's native structures and the JIT's code for each tier, which that does not count. A `DynamicMethod`
  is collected with its delegate. So only bodies that are hot, and compiled once, can go there: the tier-up's
  compilations and LightLambda's compilation of hot methods, with a cap per runtime, and never code an `eval`,
  `define_method` or `Class.new` in a loop keeps making (each compilation would leak); past the cap, a
  `DynamicMethod` as today.
- **Warm-up.** A fresh tiered method runs Tier0 and then instrumented Tier0 code first: its first 2,000 calls cost
  549-646 ns against 432-596 for the `DynamicMethod` (FullOpts from the first call). The Ruby-level thresholds before
  such a compile (1000 calls for the tier-up, the interpreter's for LightLambda) come on top.
- **No runtime objects in statics.** The library may hold runtime objects in static fields because it serves the
  first runtime of a process only; code emitted at run time serves every runtime in the process (hosting,
  `IronRuby.create_engine`), and statics of a never-unloaded assembly would keep a runtime alive for good. So the
  emitted method keeps today's closure argument (its constants in an object passed as the first parameter, as the
  LambdaCompiler's `Closure` is), and gains no constant folding - which the table above says is not where the time is.
  One `ModuleBuilder` per runtime, made on its first such compile, so that runtimes do not share types.
- **A compiler.** `System.Linq.Expressions` cannot compile to a `MethodBuilder` on .NET Core (`CompileToMethod` is
  gone). The AOT tool carries a port that can (`Util/aot/IronRuby.Aot/ExpressionCompiler`, about 11,300 lines, used with
  `PersistedAssemblyBuilder`), with a rewriter that turns runtime objects into static fields for saved code; at run
  time it would compile with closures instead, which the port's `CompileToMethod` would have to take. Moving it into
  the runtime (or into the DLR patches) is the bulk of the work, and the DLR's LightLambda compile is where it would
  plug in (`LightCompilation.Rewriter` is already a hook there, from perf/lconst).

## So

Worth 7-15% on bodies like these (Enumerable methods written in Ruby, and user code of the same shape: blocks,
calls through sites), about nothing on bodies whose time is in C# (`inject_sym`), and it costs memory that is never
given back. The order, each step measured before the next:

1. On .NET 11: rerun the probe; if collectible assemblies tier there, the memory objection goes and the design is
   simpler (a collectible assembly per runtime, or per batch of compilations).
2. A prototype on its own branch: the tier-up's compile (`RubyMethodBody.CompileTierUp`) into a per-runtime
   non-collectible `ModuleBuilder` through the port, for `filter_map` and `hash_group_by`; check the JIT listing says
   Tier1 with PGO, and time core-small against the `DynamicMethod`.
3. Only then LightLambda's compile of user methods, with the cap, and app-shapes and AWFY as the measure.
