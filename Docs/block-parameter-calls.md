# A named block parameter that is used but not kept: design

Status: step 1 built (perf/aotosr's fifth round, 2026-11-29, `IR_PASSED_BLOCK_TESTS`); step 4 for Array#reverse_each,
#sort, #sort! and #sort_by (seventh round); step 2 built (tenth round, 2026-11-30, `IR_PASSED_BLOCK_CALLS`, see "As
built" below); step 3 designed, not built. The prelude and stdlib counts come from `Util/perf/block-param-uses.rb` (Prism, CRuby: run it on any files).

## What it costs

A literal block given to a light frame is made again for the caller's next call (`Proc.TryReuse`, the parked Procs) as
long as nothing may keep it. A method that names its block (`def m(&b)`) enters with
`RubyOps.EnterLightMethodNamingBlock`, which converts the literal as a frame that names it (`ConvertAsMethodFrame`):
never reusable, so the caller makes a Proc on every call. Bytes allocated per call, R2R, a literal `{ |v| v }`:

| method | bytes |
|---|---|
| `def by(x) = yield(x)` | 25 |
| `def bc(x, &b) = b.call(x)` (also `b.(x)`, `b[x]`, `b ? b.call(x) : x`) | 296 |
| `def t(&b) = b ? @a.each(&b) : :none` before step 1 / after | 296 / 72 |

The time is 10-20 ns a call on these shapes; the bytes are what the caller's GC pays for, on every call.

A method that only passes its block on (`&b` and nothing else) already takes `EnterLightMethodPassingBlock`
(perf/passedblock): each call it is passed to holds it (`HoldPassedBlock`) until the receiver confirms that it kept
nothing - a light frame on entry, or a library method marked `[BlockNotKept]` - and the literal stays reusable. Round
four let that test take optional, rest and keyword parameters (`BlockParameterOnlyPassedByFrame`).

## How the prelude and the stdlib use their block parameters

Methods with a named block parameter, by what their body does with it (`Util/perf/block-param-uses.rb`):

| use | ruby4.rb | Src/StdLib |
|---|---|---|
| only passed on (taken since perf/passedblock) | 19 | 373 |
| passed on and tested for truth, in the body itself (**step 1**) | 33 | 87 |
| also called (`b.call`, `b.()`, `b[]`, `b.yield`, `b === x`), in the body itself (**step 2**) | 5 | 26 |
| passed, called or tested inside a nested block (**step 3**) | 33 | 148 |
| unused | 1 | 61 |
| yields or calls super | 17 | 259 |
| any other use (stored, returned, compared, passed as an argument) | 36 | 173 |

## Step 1 (built): truth tests

`BlockParameterOnlyPassedByFrame` takes the parameter as the condition of an if, unless, elsif or `?:`: no method is
called for a truth test, and nothing is kept. `!b` is not taken: it calls `BasicObject#!`, which a program may redefine
on Proc to keep its receiver (`Util/passed-block-matrix.rb` has that row). Measured: `test_unless` 0.86, `test_ternary`
0.92 against the switch off (`Util/bench/passed-block-shapes.rb`), 296 -> 72 bytes a call.

What it did not reach: the prelude methods of this kind found on the way (`Array#bsearch`, `sort_by!`, `uniq!` with a
block, Enumerable's `each_slice`, `each_cons`, `to_enum`) are light frames that now take the passing entry, but each
passes its block to a C# method that is not marked `[BlockNotKept]` (`bsearch_index`, the sort, the C# walk), so the
pass is never confirmed and the literal stays held. That is step 4.

## Step 2: calls of the block parameter

`b.call(args)`, `b.(args)`, `b[args]`, `b.yield(args)` with the built-in Proc methods run the block as `yield` would and
keep nothing; what the block itself does that could keep its Proc (`binding`, a nested literal, a TracePoint) marks its
scope captured, which clears the Proc's reusability already (`RubyScope.MarkCaptured`). What can keep it is a call that
is not the built-in one:

- `Proc#call` (or `()`/`[]`/`yield`) redefined or refined, or `b` an instance of a Proc subclass (`&obj` takes whatever
  Proc `obj.to_proc` returns), or a singleton method on `b`.

So the test takes such a call when its arguments do not read `b` and it passes no block, and the code at the call keeps
today's site and adds one guard in front of it:

    RubyOps.HoldCalledBlock(b)   // b's immediate class is Proc and Proc's methods are the built-in ones (a per-context
                                 // version, bumped when Proc or a module in its ancestors changes a method), else
                                 // b.ClearReusable(): the call may keep it
    b.call(args)                 // the site, unchanged

A refinement of Proc anywhere in the method's file keeps the method out (`definitionRefinements`), as the light frames
already do. The guard costs a type compare and a version compare per call; the site and the Proc's behaviour (lambda
arity, `break`, `return`, `next`) are those of today, since the call is the same call. Reach: 5 prelude methods, 26 in the
stdlib, and user code of the `def each(&block) = @items.each { |x| block.call(x) }` kind belongs to step 3, not here.

### As built

- The test (`BlockPassFinder.AllowCalls`) takes `b.call(args)`, `b.(args)` (a call of `call`) and `b.yield(args)`; not
  `b[x]` (its own AST node) nor `b&.call` (the receiver is read for the nil test), which stay as before.
- The guard is `RubyOps.CheckCalledBlock`, put in front of the receiver by `MethodCall`. A Proc that is not reusable is
  left alone; otherwise the Proc must be a plain `Proc` (a Ruby subclass's instance is a `Proc.Subclass`), of class
  Proc (its immediate class asked only once some Proc has had a class of its own, `HasInstancesWithOwnClass`), and Proc's
  `call` and `yield` the library's own on Proc itself (`RubyContext.AreProcCallsBuiltin`, cached against
  `RubyModule.GlobalMethodVersion`). The answer is kept on the Proc for the method version it was found at
  (`Proc.CalledCheckVersion`): a first version checked at every call made a method calling `b.call` four times in a loop
  1.10 times slower than without the change; the cache took it to 0.98. Anything that changes the answer - a method
  redefined, aliased or defined on a singleton class, a module included or extended - moves the global version on.
- `Util/passed-block-matrix.rb`'s rows for it were checked against the guard switched off (always "built-in"): the row
  with a Proc#call redefined to keep its receiver then kept 1,160 different Procs for 3,000 calls. Two lessons from making
  that row bite: a file that refines or uses a refinement is compiled with them in mind and none of its literals is made
  again (the refinement row is in `Util/passed-block-matrix-refined.rb`, required last), and the rows with a Proc subclass
  and a singleton `call` (together, not either alone) leave later literals of the run not made again either, so the
  redefinition row comes before them.

## Step 3: uses inside a nested block

A nested block that reads `b` (`@items.each { |x| block.call(x) }`, the 33 and 148 above) reads it from the method's
scope, so the method is never a light frame and its literal is converted by `CreateRfcForMethod`, which, with
`IR_SCOPE_HELD_BLOCKS`, holds it for the scope (`HoldForScope`) and releases it when the scope is parked (`EndPark`).
That release needs the method's scope parked, which a nested literal that is not reusable prevents. Step 3 is therefore
about the scope, not about the block parameter: a method whose nested literals all reuse their Procs (the parked block
scopes) and whose scope is not captured parks, and with it the caller's literal is released. What has to be shown first
is which of the 33 prelude methods park today (`IR_PARKED_SCOPES` traces), and whether the held literal is what stops the
rest. Not designed further until then.

## Step 4: `[BlockNotKept]` on C# methods that keep nothing

The library methods that a prelude method passes its block to (`Array#bsearch_index`, `sort_by!`'s sort, the walks
behind `each_slice`/`each_cons`, `Enumerator.new`'s generator) are where the passing chain breaks. A C# method that only
yields to its block, and neither stores it nor hands it to anything that may, can carry `[BlockNotKept]`
(`RubyOps.CreateBfcForBlockNotKept`), which confirms the pass. Each one is a reading of its C# body; a wrong attribute
lets a reused Proc be kept, so each needs a matrix row that keeps the block through the method (`Util/passed-block-matrix.rb`
has the pattern). Measure: `bsearch`, `sort_by!`, `uniq!` with a block, `Range#each_slice` and `each_cons` allocate 368,
1,043, 816, 1,696 and 1,984 bytes a call on small receivers.

## Matrix rows each step needs

Step 1 (in `Util/passed-block-matrix.rb`): unless/if/`?:`/modifier if/elsif, tested then kept on every call, `!b` with a
`Proc#!` that keeps its receiver, called without a block. Step 2: a redefined `Proc#call` that keeps self, a refinement
of Proc#call, `&obj` with a Proc subclass, a singleton `call` on the Proc, a lambda given with `&` (arity errors), `break`
and `return` from the block through `b.call`, `b.call` with `b` nil (NoMethodError), threads. Step 4: per method, a block
kept through it (`define_method`, an Enumerator kept, `Hash.new`), and the same call hot.
