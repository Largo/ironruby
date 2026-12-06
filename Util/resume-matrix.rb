# Differential matrix for a typed body's deopt resumed in the interpreter (on by default, IR_JIT_RESUME_INTERP=0 off,
# Src/Ruby/Runtime/Jit/JitResumeInterp.cs, JitCompiler.ResumeInterp.cs): a typed body that fails a guard after an
# effect hands the rest of the call to the generic body at the statement that failed. Run under CRuby and IronRuby
# with the switch on and off; all must print the same:
#
#   ruby Util/resume-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/resume-matrix.rb > /tmp/on.txt
#   IR_JIT_RESUME_INTERP=0 ./ir.sh Util/resume-matrix.rb > /tmp/off.txt
#
# Every method is called past the JIT's thresholds with what it is specialized for, then made to deopt after an
# effect: in the method body, in a while loop (iteration 1, a middle one, the last), in a begin block with rescue
# and ensure clauses, in an if branch, on a receiver of another class, with a method redefined, a singleton method
# added, a TracePoint enabled and a binding taken half way, with a value its typed return cannot hold, from a
# callee called directly (its value dropped, returned, and returned on by a body that does not resume), in a deep
# self-recursion, and at a loop's safe point after a condition that writes a local. What a resume must not do is run an effect twice or skip one, report another backtrace
# line than CRuby's, or miss a TracePoint event. To see that the probes reach the resumes - a line per method, with the
# line of the statement it first resumed at:
#
#   IR_JIT_RESUME_VERBOSE=1 ./ir.sh Util/resume-matrix.rb 2>&1 >/dev/null | grep -a 'first resume'
#
# Report values with inspect: lines are compared as text.
$stdout.sync = true
WARM = 20000

# A row about typed bodies tests something only if the bodies it names are typed when it runs: a method defined after their
# warm-up moves the method version, their next call fails its entry's guard and runs the generic body, and the row prints
# CRuby's output having tested nothing. jit_check makes sure of it on IronRuby with the switch on, through JitStub and
# JitInterpResumeInfo (internal, read by reflection): each method of `typed' has the same specialization before the probe
# and after it, and each of `resumed' resumed in the interpreter during it. A failed check writes to stderr and makes the
# exit status 1, so stdout is the same on every engine. Nothing is checked on CRuby, with -X:NoJIT, -X:NoJITCalls (the
# bodies are other ones there) or with the switch off. The reflection calls only methods of the reflection types, each
# made once here, before any warm-up: the first call of a CLR type's method in a program defines its methods, which moves
# the method version as a definition does.
if RUBY_ENGINE == 'ironruby'
  JIT_I = System::Reflection::BindingFlags.NonPublic | System::Reflection::BindingFlags.Public | System::Reflection::BindingFlags.Instance
  jit_type = ->(name, assembly = 'IronRuby') { System::Type.get_type("#{name}, #{assembly}") }
  JIT_ON = jit_type['IronRuby.Runtime.Jit.JitResumeInterp'].get_field('Enabled', System::Reflection::BindingFlags.NonPublic |
    System::Reflection::BindingFlags.Static).get_value(nil)
  JIT_STUB = jit_type['IronRuby.Runtime.Jit.JitStub']
  JIT_METHOD_INFO = jit_type['IronRuby.Runtime.Calls.RubyMethodInfo']
  JIT_INFO = jit_type['IronRuby.Builtins.UnboundMethod', 'IronRuby.Libraries'].get_property('Info', JIT_I)
  JIT_BODY = JIT_METHOD_INFO.get_property('Body', JIT_I)
  JIT_DELEGATE = jit_type['IronRuby.Runtime.Calls.RubyMethodBody'].get_field('_delegate', JIT_I)
  JIT_TARGET = System::Delegate.to_clr_type.get_property('Target')
  JIT_STATE = JIT_STUB.get_field('_state', JIT_I)
  JIT_CURRENT = JIT_STUB.get_field('_current', JIT_I)
  JIT_DIRECT_CALLS = JIT_STUB.get_field('_directCalls', JIT_I)
  JIT_CODE = jit_type['IronRuby.Runtime.Jit.JitStub+Specialization'].get_field('Code', JIT_I)
  JIT_INTERP_INFO = jit_type['IronRuby.Runtime.Jit.JitCode'].get_field('InterpInfo', JIT_I)
  JIT_RESUMES = jit_type['IronRuby.Runtime.Jit.JitInterpResumeInfo'].get_field('Resumes', JIT_I)

  # mod#name's JitStub, or nil when the method is not wrapped (the JIT is off, or the screen turned it away)
  def jit_stub(mod, name)
    info = JIT_INFO.get_value(mod.instance_method(name), nil)
    return nil unless JIT_METHOD_INFO.is_instance_of_type(info)
    d = JIT_DELEGATE.get_value(JIT_BODY.get_value(info, nil))
    stub = d && JIT_TARGET.get_value(d, nil)
    stub if JIT_STUB.is_instance_of_type(stub)
  end

  # the specialization mod#name's calls run now, or nil
  def jit_current(mod, name)
    stub = jit_stub(mod, name)
    stub && JIT_STATE.get_value(stub) == 1 ? JIT_CURRENT.get_value(stub) : nil
  end

  def jit_interp_info(spec) = spec && JIT_INTERP_INFO.get_value(JIT_CODE.get_value(spec))
  JIT_REFERENCE_EQUALS = System::Object.to_clr_type.get_method('ReferenceEquals')
  def jit_same(a, b) = JIT_REFERENCE_EQUALS.invoke(nil, System::Array[System::Object].new([a, b]))

  # (each reflection method once, before the first warm-up)
  jit_stub(Object, :inspect)
  JIT_STATE.get_value(nil) rescue nil
  JIT_TARGET.get_value(nil, nil) rescue nil
  jit_same(nil, nil)
end
$jit_check_failed = false
at_exit { exit!(1) if $jit_check_failed }

def jit_check(label, typed: [], resumed: [])
  before = jit_before(typed, resumed) if RUBY_ENGINE == 'ironruby' && JIT_ON && jit_checking?
  # (one line that yields, so that a backtrace taken in the block is the same on every engine)
  yield
ensure
  jit_after(label, typed, resumed, *before) if before
end

if RUBY_ENGINE == 'ironruby'
  def jit_checking?
    if $jit_checking.nil?
      stub = jit_stub(RmTowers, :push_disk)
      $jit_checking = !!(stub && JIT_DIRECT_CALLS.get_value(stub))
    end
    $jit_checking
  end

  def jit_before(typed, resumed)
    infos = resumed.map { |m, n| jit_interp_info(jit_current(m, n)) }
    [typed.map { |m, n| jit_current(m, n) }, infos, infos.map { |info| info && JIT_RESUMES.get_value(info) }]
  end

  def jit_after(label, typed, resumed, specs, infos, counts)
    typed.each_with_index do |(m, n), i|
      next if specs[i] && jit_same(specs[i], jit_current(m, n))
      warn "resume-matrix: #{label}: #{m}##{n} was #{specs[i] ? 'dropped during the probe' : 'not typed'}: the row tests its generic body"
      $jit_check_failed = true
    end
    resumed.each_with_index do |(m, n), i|
      next if infos[i] && JIT_RESUMES.get_value(infos[i]) > counts[i]
      warn "resume-matrix: #{label}: #{m}##{n} #{infos[i] ? 'did not resume' : 'is not a typed body that resumes'}: the row tests its generic body"
      $jit_check_failed = true
    end
  end
end

def bt(e, n)
  e.backtrace.first(n).map { |l| l.sub(/^.*\//, '') }
end

# ---------------------------------------------------------------- 1. Towers' push_disk

class RmDisk
  attr_accessor :next
  attr_reader   :size
  def initialize(size)
    @size = size
    @next = nil
  end
end

# a disk whose `next=' counts its calls: a resume must not run statement 2 twice
class RmCountingDisk < RmDisk
  @@sets = 0
  def self.sets; @@sets; end
  def next=(v); @@sets += 1; super; end
end

class RmPiles < Array
  def []=(i, v)
    $log << "RmPiles#[]=(#{i}) from #{caller(1, 1)[0].sub(/^.*\//, "")}"
    super
  end
end

class RmTowers
  def initialize; @piles = Array.new(3); end
  attr_accessor :piles

  def push_disk(disk, pile)
    top = @piles[pile]
    if top && disk.size >= top.size
      raise 'Cannot put a big disk on a smaller one'
    end

    disk.next = top
    @piles[pile] = disk
  end

  def pop_disk_from(pile)
    top = @piles[pile]
    raise 'Attempting to remove a disk from an empty pile' unless top

    @piles[pile] = top.next
    top.next = nil
    top
  end
end

$log = []
towers = RmTowers.new
WARM.times do |k|
  towers.piles = Array.new(3)
  3.downto(0) { |s| towers.push_disk(RmDisk.new(s), k % 3) }
  4.times { towers.pop_disk_from(k % 3) }
end

def show(label, t)
  p [label, t.piles.map { |d| d && [d.class, d.size, d.next && d.next.size] }, $log]
  $log.clear
end

# piles of an Array subclass with its own []=: the typed read in statement 1 (`@piles[pile]') takes only an exact
# Array, so the call resumes there, before statement 2's effect - a check that the subclass's []= runs once per push
# (the frozen piles below are the deopt at the store itself)
towers.piles = RmPiles.new(3)
towers.push_disk(RmCountingDisk.new(5), 1)
towers.push_disk(RmCountingDisk.new(4), 1)
show(:subclass, towers)
p [:sets, RmCountingDisk.sets]

# deopt in statement 1: a Float size where an Integer was speculated, then a Bignum (before any effect)
towers.piles = Array.new(3)
towers.push_disk(RmDisk.new(3), 0)
towers.push_disk(RmDisk.new(2.5), 0)
show(:float, towers)
towers.push_disk(RmDisk.new(-(2**70)), 0)
show(:bignum, towers)

# frozen piles: statement 3 raises FrozenError in the resumed code, after statement 2's write
towers.piles = Array.new(3)
towers.push_disk(RmDisk.new(9), 2)
towers.piles.freeze
d = RmCountingDisk.new(1)
before = RmCountingDisk.sets
begin
  towers.push_disk(d, 2)
rescue => e
  p [:frozen, e.class, d.next && d.next.size, RmCountingDisk.sets - before]
  puts bt(e, 2)
end

# frozen piles with a plain disk: statement 2 typed, statement 3 deopts after it
towers.piles = Array.new(3)
towers.push_disk(RmDisk.new(9), 2)
towers.piles.freeze
d = RmDisk.new(1)
begin
  towers.push_disk(d, 2)
rescue => e
  p [:frozen_plain, e.class, d.next && d.next.size]
  puts bt(e, 2)
end

# the raise in statement 1, from the generic code: the backtrace of the method
t2 = RmTowers.new
t2.push_disk(RmDisk.new(1), 0)
begin
  t2.push_disk(RmDisk.new(3), 0)
rescue => e
  p [:raise, e.message]
  puts bt(e, 2)
end

# pop_disk_from: a nil `next' is fine, a frozen pile raises after nothing was done
t3 = RmTowers.new
t3.push_disk(RmDisk.new(2), 1)
p [:pop, t3.pop_disk_from(1).size, t3.piles.map { |x| x && x.size }]
begin
  t3.pop_disk_from(1)
rescue => e
  p [:pop_empty, e.message]
  puts bt(e, 2)
end

# ---------------------------------------------------------------- 2. while loops and begin blocks

class RmAcc
  attr_accessor :v
  def initialize; @v = 0; end
end

class RmOther
  attr_reader :sets
  def initialize; @sets = []; end
  def v=(x); @sets << x; end
end

class RmLoop
  def initialize(a); @count = 0; @a = a; @n = 0; @ens = 0; @log = nil; @k = 1; end
  attr_reader :count, :n, :ens, :log
  attr_accessor :a, :k

  # an iteration with an effect, then something that can deopt, then another effect
  def run(o, n)
    i = 0
    s = 0
    while i < n
      @count += 1
      s = s + @a[i]
      o.v = s
      i += 1
    end
    s
  end

  # the deopt inside a begin with rescue and ensure clauses
  def guarded(x)
    @n += 1
    begin
      @n += 10
      @y = @a[x] + @k
      @n += 100
    rescue NoMethodError => e
      @log = e.class
    ensure
      @ens = @n
    end
    @n
  end

  # the deopt in a branch of a conditional, after an effect in the branch and before it
  def branch(x, flag)
    @n += 1
    if flag
      @n += 2
      @y = @a[x] + 1
      @n += 4
    else
      @n += 8
      @y = @a[x] + 2
      @n += 16
    end
    @n
  end
end

rl = RmLoop.new([1, 2, 3, 4, 5, 6, 7, 8])
acc = RmAcc.new
PLAIN = [1, 2, 3, 4, 5, 6, 7, 8]
def warm_loop(w, o)
  a, k = w.a, w.k
  w.a = PLAIN; w.k = 1
  WARM.times { |q| w.run(o, 8); w.guarded(3); w.branch(2, q.even?) }
  w.a, w.k = a, k
end
warm_loop(rl, acc)
p [:warm, rl.count, acc.v, rl.n, rl.ens, rl.log]

# a Float in the 1st, a middle and the last iteration: `s = s + @a[i]' deopts after `@count += 1' of that iteration
[0, 5, 7].each do |at|
  warm_loop(rl, acc)
  rl.a = PLAIN.dup.tap { |a| a[at] = a[at] + 0.5 }
  c0 = rl.count
  p [:loop_float, at, rl.run(acc, 8), rl.count - c0, acc.v]
end

warm_loop(rl, acc)
# a Bignum sum on iteration 3: the typed Integer value of the method no longer fits
rl.a = [1, 2, 2**62, 2**62, 5, 6, 7, 8]
c0 = rl.count
p [:loop_bignum, rl.run(acc, 8), rl.count - c0, acc.v]

warm_loop(rl, acc)
# a receiver of another class for `o.v = s' on the 1st iteration (an attribute write that deopts after @count += 1)
rl.a = PLAIN
other = RmOther.new
c0 = rl.count
p [:loop_other, rl.run(other, 8), rl.count - c0, other.sets]

warm_loop(rl, acc)
# begin/rescue/ensure: @a[x] is nil, and the resumed code raises NoMethodError inside the begin: the rescue clause
# takes it and the ensure clause runs once
rl.a = [1, 2, 3, nil]
n0 = rl.n
p [:rescue, rl.guarded(3) - n0, rl.ens - n0, rl.log]

warm_loop(rl, acc)
# a Bignum @k: the same statement deopts with no exception, and the rest of the begin runs generically
rl.a = [1, 2, 3, 4]
rl.k = 2**64
n0 = rl.n
p [:bignum_in_begin, rl.guarded(3) - n0, rl.ens - n0]

warm_loop(rl, acc)
# an exception the rescue clause does not take: the ensure runs, the backtrace is the method's
rl.k = "str"
n0 = rl.n
begin
  rl.guarded(3)
rescue TypeError => e
  p [:typeerror, rl.n - n0, rl.ens - n0]
  puts bt(e, 3)
end

warm_loop(rl, acc)
# an if branch: a Float element in each branch, after the effects before and in it
rl.a = [1, 2, 3.5, 4]
n0 = rl.n
p [:branch_then, rl.branch(2, true) - n0]
n0 = rl.n
p [:branch_else, rl.branch(2, false) - n0]
rl.a = [1, 2, nil, 4]
n0 = rl.n
begin
  rl.branch(2, true)
rescue NoMethodError => e
  p [:branch_raise, rl.n - n0]
  puts bt(e, 2)
end

# ---------------------------------------------------------------- 3. TracePoint, binding, singleton methods

class RmTracingDisk < RmDisk
  def next=(v)
    $tp = TracePoint.new(:line, :return) { |t| $events << [t.event, t.lineno - $base, t.method_id] if t.path == __FILE__ }
    $tp.enable
    super
  end
end

class RmTrace
  def initialize; @piles = Array.new(3); end
  attr_accessor :piles
  def push_disk(disk, pile)
    top = @piles[pile]
    if top && disk.size >= top.size
      raise 'big'
    end

    disk.next = top
    @piles[pile] = disk
  end
end
$base = __LINE__ - 10
tr = RmTrace.new
WARM.times { tr.piles = Array.new(3); tr.push_disk(RmDisk.new(2), 0); tr.push_disk(RmDisk.new(1), 0) }
$events = []
tr.piles = Array.new(3)
tr.push_disk(RmDisk.new(5), 1)
tr.push_disk(RmTracingDisk.new(4), 1)
$tp.disable
p [:trace, $events]

# a binding taken by the code the resumed statement calls, in the generic body's call: the callee's locals are what the
# resumed statement passed (a binding of the resumed frame itself would need the frame from its callee, which Ruby has no
# way to ask for)
class RmBindingDisk < RmDisk
  def next=(v)
    $b = binding
    super
  end
end
class RmBind
  def initialize; @piles = Array.new(3); end
  attr_accessor :piles
  def push_disk(disk, pile)
    top = @piles[pile]
    marker = pile * 10
    disk.next = top
    @piles[pile] = disk
    marker
  end
end
rb = RmBind.new
WARM.times { rb.piles = Array.new(3); rb.push_disk(RmDisk.new(2), 0) }
rb.piles = [nil, nil, RmDisk.new(7)]
p [:binding, rb.push_disk(RmBindingDisk.new(1), 2), $b.local_variable_get(:v).size, $b.receiver.size]

# a singleton method on the receiver added half way, by the code the typed body runs
class RmSingletonDisk < RmDisk
  def next=(v)
    super
    def $sg_piles.[]=(i, v); $log << "singleton []=(#{i})"; super; end
  end
end
sg = RmTowers.new
WARM.times { sg.piles = Array.new(3); sg.push_disk(RmDisk.new(2), 0) }
$sg_piles = Array.new(3)
sg.piles = $sg_piles
sg.push_disk(RmSingletonDisk.new(1), 0)
sg.push_disk(RmDisk.new(0), 0)
show(:singleton, sg)

# ---------------------------------------------------------------- 4. callees called directly

class RmCalls
  def initialize; @peer = RmAcc.new; @x = 3; end
  attr_reader :peer
  attr_accessor :x

  # an Integer typed body that resumes (a write to another object, then an operation that can deopt), and can come
  # back with a Bignum
  def bump(d)
    @peer.v = d
    @x * d * d
  end

  # its value dropped, then returned, then used
  def dropped(d)
    bump(d)
    @x
  end

  def returned(d)
    @x += 0
    bump(d)
  end

  def used(d)
    bump(d) + 1
  end

  # a body that does not resume itself, returning bump's value, and one returning that body's
  def plain(d)
    bump(d)
  end

  def chained(d)
    plain(d)
  end
end

rc = RmCalls.new
WARM.times { |q| rc.dropped(2); rc.returned(3); rc.used(4); rc.bump(5); rc.plain(6); rc.chained(7) }
rc.x = 2**30
# `@x * d * d' past Int64 (@x and d Integers of 31 bits, which every guard before the multiplication takes) after
# `@peer.v = d': the callee resumes and its value is a Bignum, which its Integer type cannot hold
p [:dropped, rc.dropped(2**30), rc.peer.v]
p [:returned, rc.returned(2**30 - 1), rc.peer.v]
p [:used, rc.used(2**30 - 2), rc.peer.v]
p [:plain, rc.plain(2**30 - 3), rc.peer.v]
p [:chained, rc.chained(2**30 - 4), rc.peer.v]
p [:direct, rc.bump(2**29), rc.peer.v]

# a body that returns bump's value from one branch and calls itself in the other, its value dropped: the inner call's
# resumed value must not leave the outer call from the middle
class RmWalk < RmCalls
  attr_accessor :log
  def walk(n, d)
    if n == 0
      bump(d)
    else
      walk(n - 1, d)
      @log += 1
      n
    end
  end
end
rw = RmWalk.new
rw.log = 0
WARM.times { rw.walk(2, 3) }
rw.x = 2**30
rw.log = 0
p [:self_pass, rw.walk(2, 2**30), rw.log]

# the same in a body whose value is an object (bump's Integer on one branch, nil on the other): its dropped self-call
# catches the inner call's resumed value too; one whose value the body uses is not specialized so
class RmWalkObj < RmCalls
  attr_accessor :log
  def walk_obj(n, d)
    if n == 0
      bump(d)
    else
      walk_obj(n - 1, d)
      @log += 1
      nil
    end
  end

  def walk_used(n, d)
    if n == 0
      bump(d)
    else
      r = walk_used(n - 1, d)
      @log += 1
      r
    end
  end
end
ro = RmWalkObj.new
ro.log = 0
WARM.times { ro.walk_obj(2, 3); ro.walk_used(2, 3) }
ro.x = 2**30
ro.log = 0
p [:self_pass_obj, ro.walk_obj(2, 2**30), ro.log]
ro.log = 0
p [:self_pass_used, ro.walk_used(2, 2**30), ro.log]

# ---------------------------------------------------------------- 5. threads

class RmSpin
  def initialize(a); @a = a; @n = 0; end
  attr_reader :n
  attr_accessor :a

  def spin(limit)
    i = 0
    s = 0
    while i < limit
      @n += 1
      s = s + @a[i % 4]
      i += 1
    end
    s
  end
end

# (the Queue and a Thread first: what they load would take the typed entries down after the warm-up)
ready = Queue.new
Thread.new { }.join
rs = RmSpin.new([1, 2, 3, 4])
WARM.times { rs.spin(8) }
# the count the warm-up left: the worker's own iterations are counted from here
warmed = rs.n
# a Thread#raise into a loop that resumed in the interpreter: delivered at a safe point of the generic loop
rs.a = [1, 2, 3.5, 4]
spinner = Thread.new do
  begin
    ready << true
    rs.spin(10**9)
    :finished
  rescue => e
    # where the raise was delivered: in the loop (perhaps in a method it calls), or before it
    [e.message, e.backtrace_locations.any? { |l| l.label == "RmSpin#spin" }]
  end
end
ready.pop
# the loop has run past its third iteration, where the Float sends it to the interpreter: 1,000 iterations of the
# worker's own, waited for no longer than 30 seconds (a worker that never gets there fails the row)
deadline = Process.clock_gettime(Process::CLOCK_MONOTONIC) + 30
Thread.pass until rs.n > warmed + 1000 || Process.clock_gettime(Process::CLOCK_MONOTONIC) > deadline
if rs.n > warmed + 1000
  spinner.raise('stopped')
  # a raise that is never delivered would leave the worker on its billion iterations
  if spinner.join(30)
    p [:thread_raise, spinner.value]
  else
    spinner.kill
    p [:thread_raise, :raise_never_delivered]
  end
else
  spinner.kill
  p [:thread_raise, :worker_never_ran]
end

# four threads, each with its own receiver, resuming at once
rq = (1..4).map { |q| RmSpin.new([1, 2, 3, q + 0.5]) }
th = rq.map { |o| Thread.new(o) { |rq_o| rq_o.spin(40) } }
p [:threads, th.map(&:value)]

# a self-call whose argument is guarded (`n - @step' reads an ivar), in a body that resumes: deep recursion is a
# SystemStackError, not the end of the process
class RmDeep
  def initialize; @peer = RmAcc.new; @step = 1; end
  def deep(n)
    @peer.v = n
    return 0 if n == 0
    deep(n - @step)
  end
end
rd = RmDeep.new
WARM.times { rd.deep(5) }
p [:deep, (begin; rd.deep(10_000_000); rescue SystemStackError => e; e.class; end)]

# a raise whose message reads a local assigned in a branch that has ended, after an effect: the resumed raise sees it
class RmBranchLocal
  def initialize; @o = RmAcc.new; end
  def m(flag, n)
    @o.v = n
    if flag
      x = 42
    end
    raise x.to_s if n == 0
    1
  end
end
rbl = RmBranchLocal.new
WARM.times { |q| rbl.m(q.odd?, 1) }
p [:branch_local, (begin; rbl.m(true, 0); rescue => e; e.message; end)]

# the same local read on the right side of a parallel assignment in the raise's message
class RmBranchMasgn
  def initialize; @o = RmAcc.new; end
  def m(flag, n)
    @o.v = n
    if flag
      x = 42
    end
    raise((a, b = [x, 1]).inspect) if n == 0
    1
  end
end
rbm = RmBranchMasgn.new
WARM.times { |q| rbm.m(q.odd?, 1) }
p [:branch_masgn, (begin; rbm.m(true, 0); rescue => e; e.message; end)]

# a while loop that is an operand (its body statements have no points of their own): a deopt in its second iteration
# would resume at the start of the enclosing statement and evaluate `i' again after the first iteration wrote it, so
# the method is not specialized to resume
class RmOperandLoop
  def initialize; @seen = 0; end
  def m(a)
    @seen = 1
    i = 0
    [i, (while i < 2; 10 / a[i]; i += 1; end)]
  end
end
rol = RmOperandLoop.new
WARM.times { rol.m([1, 1]) }
p [:operand_loop, rol.m([1, 1.0])]

# a raise whose rescue clause reads a local assigned in a branch that has ended
class RmRescueLocal
  def initialize; @seen = 0; end
  def m(n, flag)
    if flag; x = 42; end
    @seen = 1
    raise "boom" if n == 0
    1
  rescue RuntimeError
    x
  end
end
rrl = RmRescueLocal.new
WARM.times { |q| rrl.m(1, q.odd?) }
p [:rescue_local, rrl.m(0, true)]

# ---------------------------------------------------------------- 7. callers of a body that resumed

# A typed caller that called a body directly goes on after the call. If the callee resumed in the interpreter and its
# generic run changed something the caller was compiled under - a method it inlined or bound, a constant it folded, a
# TracePoint - the caller must see the change from its next statement on, as CRuby does (RubyCall, CallReturnCheck).
# Each callee resumes at its statement 1 on a peer of another class, whose writer makes the change.

class RsAcc; attr_accessor :v; end

class RsHook
  attr_reader :v
  def initialize(&b); @b = b; end
  def v=(x); @v = x; @b.call; end
end

RS_K = 1

class RsCaller
  def initialize; @peer = RsAcc.new; @box = RsAcc.new; @box.v = 1; @x = 3; @k = 0; end
  attr_accessor :peer

  # resumes: an attribute write to another object, then an operation that can deopt
  def bump(d)
    @peer.v = d
    @x * d
  end

  # the same, an Obj body (its value is used anywhere)
  def bumpo(d)
    @peer.v = d
    @x * d
    @box
  end

  def two; 2; end
  def other(d); d * 3; end
  # resumes too (so that a deopt of its own never reaches its caller)
  def put(a, b)
    a.v = b
    @x * b
  end

  def then_inline(d)
    bump(d)
    two + d
  end

  def then_call(d)
    bump(d)
    other(d)
  end

  def then_const(d)
    bump(d)
    RS_K + d
  end

  def then_assign(d)
    r = bumpo(d)
    r.v + two
  end

  def obj_two(d)
    bumpo(d)
    two + d
  end

  def in_loop(d)
    s = 0
    i = 0
    while i < 3
      s += two
      bump(d)
      i += 1
    end
    s
  end

  def in_branch(d)
    if d > 0
      bump(d)
    else
      @k += 1
    end
    two + d
  end

  def mid(d)
    bump(d)
    @k += 1
  end

  def transitive(d)
    mid(d)
    two + d
  end

  # the Towers shape: the callee's value an argument of the next direct call, which ends the statement
  def nested(d)
    put(bumpo(d), d)
    @box.v
  end

  # a value the statement goes on to use: not a call the body may make (it is declined), still right
  def used(d)
    bumpo(d) && two + d
  end

  def rec(n)
    @peer.v = n
    rec(n - 1) if n > 0
    two + n
  end
end

def rs_run(name, &hook)
  o = RsCaller.new
  WARM.times { o.send(name, 4) }
  o.peer = RsHook.new(&hook)
  r1 = o.send(name, 5)
  r2 = o.send(name, 6)
  o.peer = RsAcc.new
  [name, r1, r2, o.send(name, 7)]
end

$rs = 10
# (a def, not define_method: a body defined with a block is no typed body to inline or bind)
next_two = -> { $rs += 10; RsCaller.class_eval("def two; #{$rs}; end") }
p rs_run(:then_inline, &next_two)
p rs_run(:then_call) { RsCaller.class_eval { def other(d); d * 7; end } }
p rs_run(:then_const) { Object.send(:remove_const, :RS_K); Object.const_set(:RS_K, 100) }
p rs_run(:then_assign, &next_two)
p rs_run(:obj_two, &next_two)
p rs_run(:in_loop, &next_two)
p rs_run(:in_branch, &next_two)
p rs_run(:transitive, &next_two)
p rs_run(:nested) { RsCaller.class_eval { def put(a, b); a.v = -b; end } }
p rs_run(:used, &next_two)
p rs_run(:rec, &next_two)
# a hook that changes nothing the callers were compiled under: they go on as compiled
p rs_run(:then_inline) { $rs_nothing = true }
p rs_run(:nested) { RsCaller.instance_variable_set(:@rs_marker, 1) }

# a TracePoint enabled by the callee's generic run: the caller's next line fires :line
class RsTraced < RsCaller
  def traced(d)
    bump(d)
    x = d + 1
    x
  end
end
rt = RsTraced.new
WARM.times { rt.traced(4) }
rs_lines = []
rs_tp = nil
rt.peer = RsHook.new { rs_tp = TracePoint.new(:line) { |t| rs_lines << t.lineno - __LINE__ if t.path == __FILE__ }; rs_tp.enable }
p [:traced, rt.traced(5)]
rs_tp.disable
p [:traced_lines, rs_lines.first(3)]

# ---------------------------------------------------------------- 8. helpers that branch to the handler

# Each body writes @n and an attribute of another object, then makes one operation whose helper answers "deopt" by a branch to the handler in a body that
# resumes (BranchingGuards): on a receiver or operand it does not take, the call resumes at the operation's statement,
# @n written once.
RbStruct = Struct.new(:a)
class RbArr < Array; def [](i); [:sub, i]; end; def []=(i, v); super(i, [:sub, v]); end; def size; -1; end; end
class RbOdd; def nil?; :odd_nil; end; def ==(o); :odd_eq; end; end
class RbOps
  def initialize; @n = 0; @peer = RsAcc.new; end
  attr_reader :n
  def attr_read(o); @n += 1; @peer.v = @n; o.v; end
  def attr_write(o, x); @n += 1; @peer.v = @n; o.v = x; end
  def struct_read(s); @n += 1; @peer.v = @n; s.a; end
  def struct_write(s, x); @n += 1; @peer.v = @n; s.a = x; end
  def idx(a, i); @n += 1; @peer.v = @n; a[i]; end
  def idx_store(a, i, x); @n += 1; @peer.v = @n; a[i] = x; end
  def size(a); @n += 1; @peer.v = @n; a.size; end
  def nil_q(x); @n += 1; @peer.v = @n; x.nil?; end
  def eq(x, y); @n += 1; @peer.v = @n; x == y; end
end
rb = RbOps.new
rb_acc = RsAcc.new
rb_s = RbStruct.new(1)
rb_a = [1, 2, 3]
# (made before the warm-up: a class made after it moves the method version, and the calls below would be generic)
rb_sv = Struct.new(:v).new(7)
rb_sa = Class.new { def a; :plain_a; end }.new
rb_frozen_s = RbStruct.new(1).freeze
WARM.times do |q|
  rb.attr_read(rb_acc); rb.attr_write(rb_acc, q); rb.struct_read(rb_s); rb.struct_write(rb_s, q); rb.idx(rb_a, 1)
  rb.idx_store(rb_a, 0, q); rb.size(rb_a); rb.nil_q(rb_acc); rb.eq(rb_acc, rb_acc);
end
rb = RbOps.new
rb_hook = RsHook.new { }
rb_h = Hash.new { |h, k| [:default, k] }
p [:branch_attr_read, rb.attr_read(rb_sv), rb.n]
p [:branch_attr_write, rb.attr_write(rb_hook, 8), rb_hook.v, rb.n]
p [:branch_attr_write_frozen, (begin; rb.attr_write(RsAcc.new.freeze, 9); rescue => e; e.class; end), rb.n]
p [:branch_struct_read, rb.struct_read(rb_sa), rb.n]
p [:branch_struct_write, (begin; rb.struct_write(rb_frozen_s, 11); rescue => e; e.class; end), rb.n]
p [:branch_idx, rb.idx(RbArr.new([1, 2]), 1), rb.idx(rb_h, 5), rb.idx([1, 2], 2**40), rb.n]
p [:branch_idx_store, rb.idx_store(rb_b = RbArr.new([1, 2]), 1, 3), rb_b.to_a, rb.idx_store(rb_c = [1], 3, 4), rb_c, rb.n]
p [:branch_size, rb.size(RbArr.new([1])), rb.size("abc"), rb.n]
p [:branch_nil, rb.nil_q(RbOdd.new), rb.nil_q(nil), rb.n]
p [:branch_eq, rb.eq(RbOdd.new, 1), rb.eq("a", "a"), rb.n]

# Integer arithmetic past Int64, on an Integer instance variable the body reads as a long
class RbArith
  def initialize; @n = 0; @peer = RsAcc.new; @big = 2**40; end
  attr_reader :n
  attr_accessor :big
  def add(b); @n += 1; @peer.v = @n; @big + b; end
  def sub(b); @n += 1; @peer.v = @n; @big - b; end
  def mul(b); @n += 1; @peer.v = @n; @big * b; end
end
ra = RbArith.new
WARM.times { |q| ra.add(q); ra.sub(q); ra.mul(q) }
# (the argument of the class it was profiled as, an Integer within Int32: the instance variable takes the sum past Int64)
ra.big = 2**63 - 1
p [:branch_add, ra.add(1), ra.mul(4), ra.n]
ra.big = -2**63
p [:branch_sub, ra.sub(1), ra.n]

# a body called directly that resumes and raises: its call has one frame in the backtrace, the interpreter's, at the
# line that raised (not also the typed body's, at the line of its def). (The typed caller's own frame is missing, as a
# typed body's that makes a construction is without the switch: see Docs/jit-resume-deopt.md.)
class RbtRaise; def v=(x); raise "boom #{x}"; end; end
class RbtCallee
  def initialize; @peer = RsAcc.new; @x = 3; @n = 0; end
  attr_accessor :peer
  def bump(d)
    @peer.v = d
    @x * d
  end
  def outer(d)
    @n += 1
    bump(d)
    @n += 1
  end
end
rbt = RbtCallee.new
WARM.times { |q| rbt.outer(q) }
rbt.peer = RbtRaise.new
begin
  rbt.outer(5)
rescue => e
  p [:resumed_raise, e.message, e.backtrace.count { |l| l.include?("'RbtCallee#bump'") }, e.backtrace_locations[1].label]
end

# ---------------------------------------------------------------- 9. backtraces through typed callers

# A typed body has no Ruby frame of its own: its frame is a CLR frame, of the body or of the entry it was made part of,
# and the backtrace walk reports it with the line of the call it is in (JitFrames.cs). Each row takes a backtrace -
# an exception's, `caller', `caller_locations' - from Ruby code a call of typed bodies reached after one resumed, and
# every frame must be there with CRuby's line: one to four typed callers, a recursion that calls itself and a callee
# from two lines each, a block between the frames, the fallback of a direct call through its site, a construction.

def bt_line(l) = l.sub(/^.*\//, '')

class BtAcc; attr_accessor :v; end

# a writer that reports what it sees for the values it is told to, and is plain otherwise
class BtProbe
  attr_reader :v
  def initialize(mode); @mode = mode; end
  def v=(x)
    @v = x
    return if x < 100
    case @mode
    when :raise then raise ArgumentError, "probe #{x}"
    when :caller then $bt_seen = caller(0, 7).map { |l| bt_line(l) }
    when :locations then $bt_seen = caller_locations(0, 7).map { |l| [l.label, l.lineno, File.basename(l.path)] }
    end
  end
end

class BtChain
  def initialize; @peer = BtAcc.new; @x = 3; @n = 0; end
  attr_accessor :peer

  # resumes at its statement 1 on a peer of another class
  def bump(d)
    @peer.v = d
    @x * d
  end

  def c1(d)
    @n += 1
    bump(d)
    @n += 1
  end

  def c2(d)
    r = 0
    r = c1(d)
    r + 1
  end

  def c3(d)
    r = 0
    r = c2(d)
    r + 1
  end

  def c4(d)
    r = 0
    r = c3(d)
    r + 1
  end

  # the same callee from two lines: the frame says which
  def twice(d)
    @n += 1
    bump(d)
    @n += 1
    bump(d + 1)
    @n
  end

  def twice_caller(d)
    r = 0
    r = twice(d)
    r + 1
  end

  # a recursion that calls itself from two lines and a callee from two (Towers' move_disks)
  def rec(depth, d)
    if depth == 0
      bump(d)
    else
      rec(depth - 1, d)
      bump(d - 1)
      rec(depth - 1, d - 2)
    end
    @n += 1
  end
end

# (defined before the warm-ups below: a method defined after them would move the method version, jit_check)
def bt_row(name, chain, mode, typed: [], resumed: [])
  chain.peer = BtProbe.new(mode)
  $bt_seen = nil
  begin
    jit_check("#{name} #{mode}", typed: typed, resumed: resumed) { yield }
  rescue ArgumentError => e
    $bt_seen = [e.message, e.backtrace.first(9).map { |l| bt_line(l) }, e.backtrace_locations.first(9).map(&:label)]
  end
  p [name, mode, $bt_seen]
ensure
  chain.peer = BtAcc.new
end

btc = BtChain.new
WARM.times { |q| btc.c4(q % 50); btc.twice_caller(q % 50); btc.rec(3, q % 50) }

# (c2, c3, c4 and twice_caller are not typed: a call of a body that may run Ruby code followed by more of their statement)
c1 = { typed: [[BtChain, :c1]], resumed: [[BtChain, :bump]] }
twice = { typed: [[BtChain, :twice]], resumed: [[BtChain, :bump]] }
rec = { typed: [[BtChain, :rec]], resumed: [[BtChain, :bump]] }
%i[raise caller locations].each do |mode|
  bt_row(:depth1, btc, mode, **c1) { btc.c1(100) }
  bt_row(:depth2, btc, mode, **c1) { btc.c2(100) }
  bt_row(:depth3, btc, mode, **c1) { btc.c3(100) }
  bt_row(:depth4, btc, mode, **c1) { btc.c4(100) }
  bt_row(:twice_first, btc, mode, **twice) { btc.twice_caller(100) }
  bt_row(:twice_second, btc, mode, **twice) { btc.twice_caller(99) }
  bt_row(:rec_leaf, btc, mode, **rec) { btc.rec(2, 100) }
  bt_row(:rec_middle, btc, mode, **rec) { btc.rec(2, 101) }
  bt_row(:rec_second, btc, mode, **rec) { btc.rec(2, 102) }
  bt_row(:block, btc, mode, **c1) { [1].each { btc.c2(100) } }
  bt_row(:map_block, btc, mode, **c1) { [100].map { |d| btc.c3(d) } }
end

# the fallback of a direct call through its site, after its argument's callee resumed and redefined the method
class BtFallback
  def initialize; @peer = BtAcc.new; @box = BtAcc.new; @box.v = 1; @x = 3; end
  attr_accessor :peer
  def bumpo(d)
    @peer.v = d
    @x * d
    @box
  end
  def put(a, b)
    a.v = b
    @x * b
  end
  def nested(d)
    @x += 0
    put(bumpo(d), d)
    @box.v
  end
end
btf = BtFallback.new
# (made before the warm-up, as every class and method of a row: jit_check)
bt_redefiner = Class.new(BtAcc) {
  def v=(x); BtFallback.class_eval { def put(a, b); $bt_seen = caller(0, 4).map { |l| bt_line(l) }; :put; end }; end
}.new
WARM.times { btf.nested(4) }
btf.peer = bt_redefiner
# (nested's entry goes stale in the call, which redefines put: it resumes at its statement after the fallback)
jit_check(:fallback, resumed: [[BtFallback, :bumpo], [BtFallback, :nested]]) { btf.nested(5) }
p [:fallback, $bt_seen]

# a typed body that ends in a construction, whose initialize raises (as on master with the switch off), from two lines
class BtThing
  def initialize(d)
    raise ArgumentError, "thing #{d}" if d >= 100
    @d = d
  end
end
class BtMaker
  def initialize; @n = 0; end
  def make(d)
    @n += 1
    BtThing.new(d)
  end
  def make2(d)
    @n += 1
    if d.odd?
      BtThing.new(d)
    else
      BtThing.new(d + 2)
    end
  end
end
btm = BtMaker.new
WARM.times { |q| btm.make(q % 50); btm.make2(q % 50) }
[[:make, 100], [:make2, 101], [:make2, 100]].each do |m, d|
  r = begin
    jit_check([:construction, m, d], typed: (m == :make) ? [[BtMaker, :make]] : []) { btm.send(m, d) }
  rescue ArgumentError => e
    [e.message, e.backtrace.first(4).map { |l| bt_line(l) }]
  end
  p [:construction, m, r]
end

# a call over two lines is at the line of its method's name, as in CRuby: a receiver above the name, the name below a
# trailing dot, arguments on the next line; of a callee, a self-call, an attribute write and a construction
class BtSplit
  def initialize; @peer = BtAcc.new; @x = 3; @n = 0; end
  attr_accessor :peer
  def bump(d)
    @peer.v = d
    @x * d
  end
  def bump2(d)
    @peer.v = d
    @x * d
  end
  def recv(d)
    @n += 1
    self
      .bump(d)
    self.
      bump2(d - 1)
    self
      .bump(d - 2)
    @n
  end
  def args(d)
    @n += 1
    bump(
      d)
    bump(d +
      1)
    bump2(
      d - 2
    )
    @n
  end
  def rec(k, d)
    return bump(d) if k == 0
    rec(k - 1,
      d) if d.odd?
    rec(
      k - 1, d - 1) if d.even?
    @n += 1
  end
  def make(d)
    BtThing
      .new(d)
  end
  def make2(d)
    if d.odd?
      BtThing.
        new(d)
    else
      BtThing.new(
        d + 2)
    end
  end
end
bts = BtSplit.new
WARM.times { |q| bts.recv(q % 50); bts.args(q % 50); bts.rec(2, q % 50); bts.make(q % 50); bts.make2(q % 50) }
# (rec and make2 are not typed: a self-call with more of its statement after it, a construction that is not the value)
recv = { typed: [[BtSplit, :recv]], resumed: [[BtSplit, :bump]] }
args = { typed: [[BtSplit, :args]], resumed: [[BtSplit, :bump]] }
%i[raise caller locations].each do |mode|
  bt_row(:split_recv_first, bts, mode, **recv) { bts.recv(100) }
  bt_row(:split_recv_second, bts, mode, **recv) { bts.recv(101) }
  bt_row(:split_recv_third, bts, mode, **recv) { bts.recv(102) }
  bt_row(:split_args_first, bts, mode, **args) { bts.args(100) }
  bt_row(:split_args_second, bts, mode, **args) { bts.args(99) }
  bt_row(:split_args_third, bts, mode, **args) { bts.args(102) }
  bt_row(:split_rec_odd, bts, mode, resumed: [[BtSplit, :bump]]) { bts.rec(2, 101) }
  bt_row(:split_rec_even, bts, mode, resumed: [[BtSplit, :bump]]) { bts.rec(2, 100) }
end
[[:make, 100], [:make2, 101], [:make2, 100]].each do |m, d|
  r = begin
    jit_check([:split_construction, m, d], typed: (m == :make) ? [[BtSplit, :make]] : []) { bts.send(m, d) }
  rescue ArgumentError => e
    [e.message, e.backtrace.first(4).map { |l| bt_line(l) }]
  end
  p [:split_construction, m, r]
end

# A self-recursive typed body that resumes, then has Ruby code take a backtrace, at depths 0 to 5: every activation is there,
# the outermost one (the entry that runs the body itself, JitStub.EmbedsBody) and the recursive callers below the one that
# resumed (RubyStackTraceBuilder.SkipResumedTypedFrame leaves out only the resumed call's typed frame). The body resumes at
# its own attribute write (a branching guard's jump to its handler), or at the call of a callee that deopts (a deopt thrown
# into its catch block), or not itself: a callee it calls resumes.
class BtRecProbe
  attr_reader :v
  def initialize(mode); @mode = mode; end
  def v=(x); take(x); end
  def size = take(100)
  def take(x)
    @v = x
    return 1 unless x == 100
    case @mode
    when :raise then raise ArgumentError, "probe"
    when :caller then $bt_seen ||= caller(0, 12).map { |l| bt_line(l) }.select { |l| l.include?('BtRec') }
    when :locations then $bt_seen ||= caller_locations(0, 12).map { |l| [l.label, l.lineno] }.select { |l, _| l.include?('BtRec') }
    end
    1
  end
end
class BtRecWrite
  def initialize; @peer = BtAcc.new; @n = 0; end
  attr_accessor :peer
  def two; 2; end
  def rec(k, d)
    @n += 1
    rec(k - 1, d) if k > 0
    @peer.v = d
    two + k
  end
end
class BtRecThrown
  def initialize; @peer = [1, 2]; @n = 0; end
  attr_accessor :peer
  def two; 2; end
  # (a loop: not inlined, so that its deopt is its own, thrown into the caller)
  def look(o)
    i = 0
    while i < 1
      i += 1
    end
    o.size
  end
  def rec(k, d)
    @n += 1
    rec(k - 1, d) if k > 0
    look(@peer)
    two + k
  end
end
class BtRecCallee
  def initialize; @peer = BtAcc.new; @x = 3; @n = 0; end
  attr_accessor :peer
  def two; 2; end
  def bump(d)
    @peer.v = d
    @x * d
  end
  def rec(k, d)
    @n += 1
    rec(k - 1, d) if k > 0
    bump(d)
    two + k
  end
end
[[BtRecWrite.new, BtAcc.new, :rec], [BtRecThrown.new, [1, 2], :rec], [BtRecCallee.new, BtAcc.new, :bump]].each do |o, plain, resumer|
  WARM.times { |q| o.rec(q % 5, q % 50) }
  (0..5).each do |depth|
    %i[raise caller locations].each do |mode|
      o.peer = BtRecProbe.new(mode)
      $bt_seen = nil
      begin
        jit_check([o.class, depth, mode], typed: [[o.class, :rec]], resumed: [[o.class, resumer]]) { o.rec(depth, 100) }
      rescue ArgumentError => e
        $bt_seen = e.backtrace.first(12).map { |l| bt_line(l) }.select { |l| l.include?('BtRec') }
      end
      p [:recursion, o.class, depth, mode, $bt_seen]
      o.peer = plain
    end
  end
end

# The fallback of a direct call through its site from either of two lines of one body: a backtrace taken in the call has the
# body's frame at the line of the call that fell back (the second line's call goes through a trampoline of its own, which a
# tail call would take off the stack: JitCompiler.KeepOutOfTailPosition)
class BtLinesHook < BtAcc
  def initialize(at, k); @at = at; @k = k; end
  def v=(x)
    @v = x
    return unless x == @at
    @k.class_eval { def put(a, b); $bt_seen ||= caller(0, 3).map { |l| bt_line(l) }; :put; end }
  end
end
2.times do |i|
  eval <<~RUBY, binding, __FILE__, __LINE__ + 1
    class BtLines#{i}
      def initialize; @peer = BtAcc.new; @box = BtAcc.new; @box.v = 1; @x = 3; end
      attr_accessor :peer
      def bumpo(d)
        @peer.v = d
        @x * d
        @box
      end
      def put(a, b)
        a.v = b
        @x * b
      end
      def lines(d)
        @x += 0
        put(bumpo(d), d)
        put(bumpo(d + 1), d)
        @box.v
      end
    end
  RUBY
end
[[BtLines0, 100], [BtLines1, 101]].each do |k, at|
  o = k.new
  WARM.times { |q| o.lines(q % 50) }
  o.peer = BtLinesHook.new(at, k)
  $bt_seen = nil
  jit_check([:fallback_lines, at], resumed: [[k, :bumpo], [k, :lines]]) { o.lines(100) }
  p [:fallback_lines, at, $bt_seen]
end

# A direct call through its site after its argument's call redefined it as a method that reads the caller's scope: eval and
# instance_eval of a String see the typed body's locals and the parameters, a local eval writes is the next statement's,
# `y = m(...)' and the body's value are the call's, and a `return' in the String returns from the method
# (JitSelfCallSite.MakeScope)
class BtEvalHook < BtAcc
  def initialize(k, target); @k = k; @target = target; end
  def v=(x); @k.send(:alias_method, :capture, @target); end
end
BT_EVAL_CASES = [
  [:eval, :dropped, '$bt_eval = [x, d, local_variables]'],
  [:eval, :dropped, 'x = 7'],
  [:instance_eval, :dropped, '$bt_eval = [x, d, self.class.name]'],
  [:eval, :assigned, 'binding.local_variable_get(:x) * 10'],
  [:eval, :returned, 'x + d'],
  [:eval, :dropped, 'return [:from_eval, x]'],
  [:eval, :returned, 'return [:from_eval, x]'],
]
BT_EVAL_CASES.each_index do |i|
  eval <<~RUBY, binding, __FILE__, __LINE__ + 1
    class BtEval#{i}
      def initialize(code); @peer = BtAcc.new; @peer2 = BtAcc.new; @code = code; @x = 3; end
      attr_accessor :peer
      def change(d)
        @peer.v = d
        @x * d
        @code
      end
      # (an object: a body typed otherwise is not called through its site where its value is used)
      def capture(s)
        @peer2.v = s
        @x * 2
        @peer2
      end
      def dropped(d)
        x = d + 1
        capture(change(d))
        [x, d]
      end
      def assigned(d)
        x = d + 1
        y = capture(change(d))
        [x, y]
      end
      def returned(d)
        x = d + 1
        capture(change(d))
      end
    end
  RUBY
end
BT_EVAL_CASES.each_with_index do |(target, m, code), i|
  k = Object.const_get("BtEval#{i}")
  o = k.new(code)
  WARM.times { |q| o.send(m, q % 50) }
  o.peer = BtEvalHook.new(k, target)
  $bt_eval = nil
  # (the body's value, or a return: its entry goes stale in the call, and nothing comes after it to resume)
  resumed = (m == :returned || code.start_with?('return')) ? [[k, :change]] : [[k, :change], [k, m]]
  r = begin
    jit_check([:fallback_eval, target, m], resumed: resumed) { o.send(m, 100) }
  rescue NameError => e
    [e.class, e.name]
  end
  p [:fallback_eval, target, m, code, r, $bt_eval]
end

# TracePoint and set_trace_func while a caller resumes: a :call hook turned on by the resumed callee sees no :call of
# the caller (it began before), and the caller's :return, :line and :c_call events are CRuby's
class BtTrace
  def initialize; @peer = BtAcc.new; @x = 3; end
  attr_accessor :peer
  def bump(d)
    @peer.v = d
    @x * d
  end
  def two; 2; end
  def caller_m(d)
    bump(d)
    r = two + d
    r.to_s
    r
  end
  def caller_1(d); bump(d); two + d; end
end
class BtHook < BtAcc
  def initialize(&b); @b = b; end
  def v=(x); @v = x; @b.call; end
end
[:caller_m, :caller_1].product([[:call], [:return], [:line], [:c_call], [:call, :return, :line]]).each do |m, events|
  o = BtTrace.new
  WARM.times { o.send(m, 4) }
  seen = []
  tp = TracePoint.new(*events) { |t| seen << [t.event, t.method_id, t.lineno] if t.path == __FILE__ && t.method_id != :disable }
  o.peer = BtHook.new { tp.enable }
  r = o.send(m, 5)
  tp.disable
  p [:tracepoint, m, events, r, seen]
end
o = BtTrace.new
WARM.times { o.caller_m(4) }
seen = []
o.peer = BtHook.new { set_trace_func(proc { |ev, file, line, id, _b, _c| seen << [ev, id, line] if file == __FILE__ && id != :set_trace_func }) }
r = o.caller_m(5)
set_trace_func(nil)
p [:set_trace_func, r, seen]

# ---------------------------------------------------------------- 6. last: Array#[]= redefined for good

# a method redefined between the effect and the store, by the disk's own writer
class RmRedefDisk < RmDisk
  def next=(v)
    super
    Array.prepend(Module.new { def []=(i, v); $log << "redefined []=(#{i})"; super; end }) unless $redefined
    $redefined = true
  end
end
towers.piles = Array.new(3)
towers.push_disk(RmDisk.new(7), 0)
towers.push_disk(RmRedefDisk.new(6), 0)
towers.push_disk(RmDisk.new(5), 0)
show(:redefined, towers)

# a loop whose condition writes a local, and a method its body was compiled under (Integer#<=) redefined by another
# thread while it runs. A deopt at the loop's safe point would resume before the condition and run it again, so the
# method is not specialized (declined: a local written earlier in the statement): a check of that fallback, not of a
# resume
class RmCondition
  def initialize; @count = 0; @stop = false; end
  attr_reader :count
  attr_accessor :stop

  def run(n)
    i = 0
    s = 0
    while (i += 1) <= n
      @count += 1
      s += 1
      break if @stop
    end
    [i, s]
  end
end
rcond = RmCondition.new
WARM.times { rcond.run(8) }
rcond = RmCondition.new
redefiner = Thread.new do
  Thread.pass until rcond.count > 100_000
  Integer.class_eval { alias_method :__rm_le, :<=; def <=(o) = __rm_le(o) }
  sleep 0.05
  rcond.stop = true
end
i, s = rcond.run(2_000_000_000)
redefiner.join
p [:while_condition, s == rcond.count, i - s]

# a caller of a body that resumed, after Integer#+ was redefined for good by the callee's generic run (the last row: it
# slows every Integer#+ after it)
class RsPlus < RsCaller
  def then_plus(d)
    bump(d)
    d + 1
  end
end
rsp = RsPlus.new
WARM.times { rsp.then_plus(4) }
rsp.peer = RsHook.new { Integer.prepend(Module.new { def +(o) = $rs_plus ? :hooked : super }) unless $rs_plus; $rs_plus = true }
p [:then_plus, rsp.then_plus(5), rsp.then_plus(6)]
$rs_plus = false

p :done
