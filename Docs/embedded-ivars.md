# Instance variables in the object: design

Status: design and its bound (round thirty-seven, perf/ivars). Nothing here is built; the measurements are of
the harness `IronRuby.Tests /ivarcost` (`Src/IronRuby.Tests/Perf/IvarCostHarness.cs`) and of Ruby end to end.

## 1. What an object costs today

A Ruby object of a plain class is a `RubyObject` (32 bytes: header, `_immediateClass`, `_instanceData`). Its first
instance variable makes a `RubyInstanceData` (40 bytes: object id, frozen, the singleton class, `_ivars`) and the slot
array `_ivars` (24 bytes of header and length, then element 0, the shape, then the slots: 56 bytes for three
variables). A `P3.new` that sets `@a`, `@b`, `@c` is three allocations and 128 bytes; CRuby embeds up to three
variables in its 40-byte RVALUE.

| make an object with three variables (harness, best of five, 10,000,000) | ns | bytes |
|---|---|---|
| today: `RubyObject` + `RubyInstanceData` + slots, published by a compare-exchange (`CommitInitialIVars`) | 39-43 | 128 |
| B: the instance data merged into the object, the slot array kept | 31-32 | 96 |
| A: one object, shape and four slots embedded, published by a compare-exchange | 23.5-24 | 72 |
| A, published by a release write (a fresh object no other thread can have seen) | 17.4-18 | 72 |
| a `RubyObject` with no variables | 7.2-8.5 | 32 |

| read `@b`, the site's shape cached | ns |
|---|---|
| today (type test, `_instanceData`, `_ivars`, acquire of element 0, slot) | 1.4-1.5 |
| A (type test, acquire of the shape field, slot) | 1.1 |

End to end (`ir.sh`, a method's `while` loop, CPU time, best of five): `P3.new` 89.6 ns against CRuby's 93.7, `P6.new`
98.5 against 117, `o.b` through `attr_reader` 7.6 against 23.9. **Time is not the gap; bytes are.** Of what Havlak
allocates (1.18 GB an iteration after perf/heldrfc), `Object[]` is 20% - mostly these slot arrays and the Vectors'
storage - and every object with variables carries 56 bytes more than layout A would give it. Layout A takes an object
with three variables from 128 to 72 bytes (CRuby 40) and its making from about 40 ns to 18-24; a read gets no slower.
These are the prototype's bounds, not what a `RubyObject4` will cost: the harness's `Embedded` runs no `RubyObject`
constructor (today's object pays its registry and tracking checks there) and has no move, retry or dispatch path. The
bytes follow from the layout; the time of the real thing is stage 1's measurement to make.
Layout B saves a third of that for a fifth of the work.

## 2. The layout (A)

- `RubyObject` stays what it is: the base class of 38 C# classes (`RubyStruct`, `BasicObject`, the C API's
  `DataObject`, Yajl's, Fiddle's...) and the type of a plain class's object while the class has not told how many
  variables its objects get.
- **Sized variants**: sealed `RubyObject4` and `RubyObject8` (and perhaps `RubyObject2`), each with a `_shape` field and
  an `[InlineArray(N)]` struct of slots. Which one an allocation makes is the class's choice, read once per allocation
  from `RubyClass.InstanceVariableCapacity`, the hint `RubyInstanceData.UpdateCapacityHint` already keeps ("how many
  variables its instances got"). A class's first objects are plain; once the hint says three, its allocator makes
  `RubyObject4`s. A new variant is a new allocator delegate, which a class's `new` rule already keys on its version.
- The **rare state** - object id, frozen (but see section 7), the singleton class's immediate class, and the slot array
  of an object that outgrew its inline slots - stays in `RubyInstanceData`, made on demand as now. An object that never
  asks for its id, is never frozen and keeps to its inline slots has none.
- **Overflow** (a fifth variable on a `RubyObject4`): the object *moves* to today's layout - `RubyInstanceData._ivars`
  holds every variable from then on, and `_shape` holds `InstanceVariableShape.Moved` for good. A move is the operation
  today's design already has (growing past the capacity, removing a variable, going "too complex", raw promotion), with
  the inline slots in the role of the old array.

Why not B: it keeps the slot array and its 56 bytes, and only drops the `RubyInstanceData` object's header and
duplicated fields (128 -> 96). It is the fallback if the exact-type checks of section 6 make the variants too costly.

## 3. Concurrency (no GVL)

Today's protocol (`RubyInstanceData`'s remarks) rests on one fact: element 0 of the slot array describes that array, so
one acquire read gives a reader a consistent pair. With the slots in the object, `_shape` describes the inline slots
of *this object*, and the same reasoning holds field for field:

- **Read**: `shape = Volatile.Read(o._shape)`; if it is the site's cached shape, `value = o._slots[i]`. The acquire
  orders the slot read after it: a reader that sees a shape an add published sees the value the add stored first.
- **Write of an existing variable**: store the slot, re-read `_shape`; if it is no longer the shape the write was made
  for, redo the write the slow way (it may have moved).
- **Add with room**: compare-exchange `_shape` from S to `Busy`, store the value, release-write the child shape S'. Two
  threads adding the first and the second variable: one wins the exchange, the other sees `Busy` (spins: two stores) or
  S' (takes the next slot). Two threads adding the first and the **fifth** variable of a `RubyObject4` (the object had
  three): the first is an add with room as above; the fifth is a move. The move takes `lock(rare state)`, reads a shape
  that is neither `Busy` nor `Moved` - waiting out `Busy` as `RubyInstanceData.GetStable` does today - and
  compare-exchanges `_shape` from that shape to `Moved`, starting over if an add got in first (today's `TryRetire`); only
  then does it run `Interlocked.MemoryBarrierProcessWide`, copies the slots into a new array and publishes it in
  `RubyInstanceData._ivars`. The asymmetric Dekker argument of today's move holds unchanged: a writer that stored into
  an inline slot without a fence either has its store visible before the copy (and copied) or re-reads `_shape` after
  the barrier and sees `Moved` (and redoes the write into the array). The adder that raced the move either won its
  exchange first (the move then copies its value) or sees `Busy`/`Moved` and retries the slow way.
- **A shape change racing a read**: the reader's acquire of `_shape` either sees the old shape (and reads the slot the
  old shape describes, which an add never reuses - it only fills slots past the shape's count, and a removal moves) or
  the new one (and its slot, stored before the release). A reader that saw `Moved` goes the slow way: `lock`, then
  `RubyInstanceData._ivars`.
- **Raw Floats** (`FloatLocation`, "Float locations"): rawness belongs to the shape as now; a raw twin shape in `_shape`
  lets a `FloatLocation` into an inline slot. Raw promotion is a move today and stays one (to the array).
- A fresh object's first variables (`BeginInitialIVars`/`CommitInitialIVars`, the method JIT's constructor path) fill
  the inline slots directly and publish the shape. Where the object provably has not escaped, by a release write after
  the fills, 17.5 ns in the harness. Otherwise (an `initialize` may have published `self` before its first assignment)
  the initializer claims the object first: a compare-exchange of `_shape` from the empty shape to `Busy`, then the
  fills, then a release write of the shape. (The harness measured the fills followed by one compare-exchange, 23.5 ns:
  that order, not this one, which has a release write more and is still to be measured in stage 1.) Filling before the claim would be wrong: another thread's add of
  `@x` could take the first slot and publish its shape, the fill would overwrite the slot with `@a`'s value, and the
  failed exchange would leave a shape that says `@x` over `@a`'s value. An adder that sees `Busy` retries the slow way,
  as it does during a move; an initializer whose claim fails writes its variables one by one, the slow way.

## 4. Several runtimes in a process

The shape tree is process-wide and holds only names (`InstanceVariableShape.Root`, a static: as today). The variant
types are static CLR types with no state. The capacity hint and the allocator are per class, so per runtime. Nothing
new is keyed by one runtime's objects.

## 5. CLR-subclassed Ruby classes, CLR objects, and the instance data filter

- A Ruby class deriving from a CLR type (`RubyTypeBuilder`/`RubyTypeEmitter` emit a type with `_immediateClass` and
  `_instanceData` fields implementing `IRubyObject`) keeps today's layout. Its objects are not `RubyObject`s, so they
  never meet the inline paths; the emitter is untouched.
- An object of a CLR type (a `MutableString`, a `Hash`, an `Array`) keeps its instance data in the runtime's lookaside
  table, and perf/datafilter's 65,536-bit filter by identity hash keeps objects without data out of it. Neither changes.
- The 38 C# subclasses of `RubyObject` (`RubyStruct`, `BasicObject`, `DataObject`...) stay plain: the variants are only
  what a plain Ruby class's allocator makes. A Ruby class deriving from `Struct` or from a C# library class allocates
  that class's C# type, as now.

## 6. Where the layout is read

- **`RubyOps`' fast paths** (`GetInstanceVariable`, `TryReadCached`, `TryReadCachedRaw`, the setters,
  `RubyOps.cs` 5915-6200) read `obj._instanceData._ivars`. Each gains a first test: `self is RubyObject4 o &&
  Volatile.Read(ref o._shape) == entry.Shape` -> `o._slots[i]`; then today's path for a plain or moved object. The site's
  cache stays `(shape, index)`: a shape is the same object whether its slots are inline or in an array.
- **The method JIT** (jitbody's area): its typed bodies read the layout through `JitRuntime.GetIVar`, `SetIVar`, the
  `*Double` variants and the constructor pair `BeginInitialIVars`/`CommitInitialIVars` (`JitRuntime.cs` 740-1210), and the
  sink (`JitCompiler.Sink.cs`) calls the same helpers - with the exceptions jitbody found, below.
- **What jitbody found on the JIT side** (its review of this section, at 4ff6769b), four places that assume more than the
  helpers do:
  1. *Emitted code writes the slot array.* The initial-ivars run of a compiled `initialize` (`JitCompiler.cs` ~1036-1060)
     emits `slots[i + 1] = #ivI` into the `object[]` that `BeginInitialIVars` returns, laid out as `_ivars`, and
     `CommitInitialIVars` publishes that array. Either `BeginInitialIVars` keeps handing out a scratch array of that layout and
     `CommitInitialIVars` copies it into the inline slots (no emitter change, one copy and one short-lived array more, which
     gives back part of the 128 -> 72 bytes on exactly the objects a compiled `initialize` makes), or the emitter learns the
     variants and stores into the object. Stage 1 takes the scratch array first and measures what the copy costs.
  2. *The undo log keeps the instance data.* `JitUndoLog.Replaced` and `ReplacedFloat` (`JitIntrinsics.cs` ~43-160) store the
     `RubyInstanceData` as an entry's target and roll back with `data.SetInstanceVariable(name, old)`; they are called from
     `JitRuntime.WriteSelfAttr` and `WriteSelfAttrDouble` (an `attr_writer`'s store in an outlined loop). With the variables in
     the object the entry keeps the object and rolls back through the shape-aware setter.
  3. *Observed types.* `JitStub.ObserveType` (`JitStub.cs`:394) records `value.GetType()` for self and every argument, two
     CLR types making MixedTypes, and `JitCompiler.cs` ~3409 and ~3443 compare the observed type with `typeof(RubyObject)`
     (the identity path of `==`/`!=`/`equal?`, and the unsampled local). A `RubyObject4` receiver would bail, and a parameter
     that sees a `RubyObject4` and a `RubyObject8` would become MixedTypes. The cheapest fix is for ObserveType to map the
     variants to `typeof(RubyObject)`; the other tests are `is RubyObject`, which the variants pass.
  4. *Shapes in the helpers* (`JitRuntime.cs` ~1016-1170) take the slot array as an `object[]`; their cached entries key on
     the shape object, so only the helpers change.
  Nothing else on the JIT side reads `_instanceData`, `_ivars` or a slot index across calls: the OSR loops, the sink and the
  inliner go through `GetIVar`/`SetIVar` and the `*Double` helpers. The JIT matrices for stage 1: `Util/jit-matrix.rb` (its
  ivar sections), `Util/jit-objops-matrix.rb`, `Util/perf/hot-shapes-matrix.rb`, and the outlined-loop ivar rows
  (`Util/perf/inline-matrix.rb`, loopivar).
- **Exact type tests**: `MethodDispatcher` (four places), `DispatchIntrinsics` (two, among them the shared `!=` rule
  for plain objects), `JitIntrinsics.cs:418`, `RubyTypeDispenser`. Each has to accept the variants: a
  `RubyObject.IsPlainType(Type)` (three reference compares), or the variants recorded on the class. Missing one is
  not wrong, only slower (that object takes the generic rule), but `DispatchIntrinsics`' shared `!=` rule must accept
  them or it builds a rule per variant.
- **`RubyInstanceData` callers outside the class** (`RubyUtils`, `RubyContext`, `RubyModule`, `RubyArray`, `RubyStruct`,
  `Enumerator`, `ObjectSpace`, the debug view): those that enumerate or copy variables go through one accessor that
  knows both layouts (section 7); those that read the object id or frozen state are unchanged.

## 7. dup, clone, Marshal, ObjectSpace, freeze

- **dup/clone**: `RubyInstanceData.CopyInstanceVariablesTo` copies the slot array. The copy is allocated by the class's
  allocator, which is usually the same variant: copy `_shape` and the inline slots (a moved source copies into the
  copy's array, as now). It need not be: the class's hint may have grown since the source was allocated, or shrunk, so a
  `RubyObject4` is copied to a `RubyObject8` or the reverse. The copy takes the source's shape and as many values as its
  own inline slots hold, and is moved to its array when the source has more variables than that (as an add past the
  inline slots moves it). `FloatLocation`s become boxes, as now (a location belongs to one object).
- **Marshal** (`Marshal.cs` 1166-1220) and `instance_variables`, `instance_variable_get`/`set`/`defined?`/`remove`,
  `inspect`, `==` of Structs: through an enumerator of (name, value) pairs over either layout - today's code walks the
  shape's names and reads the array; it reads the inline slots for an unmoved variant.
- **ObjectSpace** (`ObjectSpace.cs` 395, `TryGetInstanceData` for ids and `_id2ref`): unchanged, the id is rare state.
- **freeze**: `_frozen` is rare state today, so freezing an object with no data makes a `RubyInstanceData`. Two choices,
  and the design does not need either: keep it (frozen objects are few), or a frozen bit in the shape tree (CRuby 3.2's
  frozen shape), which makes a write's frozen check the shape compare it already makes. The second also serves
  `Data` and `Struct`; it is a step of its own after A.
- **The instance data filter**: concerns CLR objects only (section 5), untouched.

## 8. Stages

0. **This document and the harness** (done): the bound above.
1. **The variants and the allocator**, the inline fast paths in `RubyOps` and `JitRuntime`, moves to the array, the
   exact-type tests. Matrix first: a new `Util/ivar-layout-matrix.rb` with two threads adding the first and the fifth
   variable of one object a million times (every value read back, none lost), a removal racing reads, a raw Float
   promotion racing a write, `instance_variables` order across a move, dup/clone/Marshal round trips of each variant
   and of a moved one, an object whose `initialize` publishes `self` before its first assignment, `Class.new` objects,
   a class whose instances vary in their variables, a Struct subclass, a CLR-subclassed class; with the existing
   ivar matrices (`jit-construct`, the sink's, `loop-ivar`) in every mode and the switch off. Measure: Havlak's,
   CD's, DeltaBlue's and Richards' bytes and time; `P3.new`, `P6.new`, a reader and a writer; the census.
2. **The frozen shape**, if stage 1 shows freezes on the hot paths.

The upper bound of stage 1: an object with three variables 128 -> 72 bytes and its making 40 -> 18-24 ns; Havlak's
`Object[]` share (20% of its bytes) mostly gone; reads level. The times are the prototype's (section 1), bounds to measure
the implementation against, not its expected cost.
