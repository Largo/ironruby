# Differential matrix for the literal blocks of core iterators compiled inline in a method's typed body
# (Integer#times, #upto, #downto, Array#each, #each_index with a `do |i| ... end' written at the call; see
# Docs/jit-resume-deopt.md, "Iterator blocks inline"). Every case is a method written once per iterator, run hot
# with what it is specialized for, then made to break, next, return, raise, deopt in its first, a middle or its last
# iteration, redefine the iterator, mutate or swap its receiver, enable a TracePoint, and show a backtrace from inside
# the block. The output must match CRuby's:
#
#   ruby Util/iter-inline-matrix.rb > /tmp/cruby.txt
#   ./ir.sh Util/iter-inline-matrix.rb > /tmp/ir.txt
#   diff /tmp/cruby.txt /tmp/ir.txt
#
# (also with -X:NoJIT -X:NoOSR, IR_LIGHT_FRAMES=0, IR_PARKED_SCOPES=0 and IR_JIT_INLINE_BLOCKS=0)
#
# The methods are written to a file of their own and loaded, so that each is a def of a source file as the method JIT
# takes them (not an eval). A row marked typed checks on IronRuby that its method is a typed body before and after the
# probe (on stderr, exit status 1 if not: stdout is the same on every engine); IR_ITER_MATRIX_LIST=1 lists every row
# with whether its method was typed.
require 'tmpdir'
$stdout.sync = true
WARM = 3000

if RUBY_ENGINE == 'ironruby'
  JIT_I = System::Reflection::BindingFlags.NonPublic | System::Reflection::BindingFlags.Public | System::Reflection::BindingFlags.Instance
  jit_type = ->(name, assembly = 'IronRuby') { System::Type.get_type("#{name}, #{assembly}") }
  JIT_STUB = jit_type['IronRuby.Runtime.Jit.JitStub']
  JIT_METHOD_INFO = jit_type['IronRuby.Runtime.Calls.RubyMethodInfo']
  JIT_INFO = jit_type['IronRuby.Builtins.UnboundMethod', 'IronRuby.Libraries'].get_property('Info', JIT_I)
  JIT_BODY = JIT_METHOD_INFO.get_property('Body', JIT_I)
  JIT_DELEGATE = jit_type['IronRuby.Runtime.Calls.RubyMethodBody'].get_field('_delegate', JIT_I)
  JIT_TARGET = System::Delegate.to_clr_type.get_property('Target')
  JIT_STATE = JIT_STUB.get_field('_state', JIT_I)
  JIT_CURRENT = JIT_STUB.get_field('_current', JIT_I)
  JIT_REFERENCE_EQUALS = System::Object.to_clr_type.get_method('ReferenceEquals')
  # the JIT is on in this run (not -X:NoJIT, IR_JIT_INLINE_BLOCKS not 0): rows are checked
  # (nor with -X:NoJIT, -X:NoOSR or -X:NoJITCalls: the bodies are other ones there, or none)
  JIT_ARGS = System::Environment.get_command_line_args.map(&:to_s)
  JIT_ON = !$*.include?('--no-check') && ENV['IR_JIT_INLINE_BLOCKS'] != '0' &&
    !JIT_ARGS.include?('-X:NoJIT') && !JIT_ARGS.include?('-X:NoJITCalls') &&
    jit_type['IronRuby.Runtime.Jit.JitResumeInterp'].get_field('Enabled', System::Reflection::BindingFlags.NonPublic |
      System::Reflection::BindingFlags.Static).get_value(nil)

  def jit_current(mod, name)
    info = JIT_INFO.get_value(mod.instance_method(name), nil)
    return nil unless JIT_METHOD_INFO.is_instance_of_type(info)
    d = JIT_DELEGATE.get_value(JIT_BODY.get_value(info, nil))
    stub = d && JIT_TARGET.get_value(d, nil)
    return nil unless JIT_STUB.is_instance_of_type(stub)
    JIT_STATE.get_value(stub) == 1 ? JIT_CURRENT.get_value(stub) : nil
  end

  def jit_same(a, b) = JIT_REFERENCE_EQUALS.invoke(nil, System::Array[System::Object].new([a, b]))

  # (each reflection method once, before the first warm-up: the first call of a CLR method defines methods)
  jit_current(Object, :inspect)
  JIT_STATE.get_value(nil) rescue nil
  JIT_TARGET.get_value(nil, nil) rescue nil
  jit_same(nil, nil)
end
$jit_check_failed = 0
$jit_rows = 0
at_exit do
  if $jit_check_failed > 0
    warn "iter-inline-matrix: #{$jit_check_failed} of #{$jit_rows} typed rows ran a generic body"
    exit!(1)
  end
end

# A row: the probe's output on stdout; on IronRuby, whether the method stayed one typed body through it.
def row(label, mod, name, typed)
  spec = (RUBY_ENGINE == 'ironruby' && JIT_ON && typed) ? jit_current(mod, name) : :unchecked
  result = begin
    yield
  rescue Exception => e
    [:raised, e.class, e.message[0, 60]]
  end
  puts "#{label}: #{result.inspect}"
  return if spec == :unchecked
  $jit_rows += 1
  # (typed: :before - the probe redefines a method or enables a TracePoint, which retires the body: typed when it starts)
  ok = spec && (typed == :before || jit_same(spec, jit_current(mod, name)))
  warn "iter-inline-matrix: #{label}: #{mod}##{name} #{spec ? 'was dropped during the probe' : 'was not typed'}" unless ok
  warn "row #{label}: #{ok ? 'typed' : 'generic'}" if ENV['IR_ITER_MATRIX_LIST'] == '1'
  $jit_check_failed += 1 unless ok
end

def bt(e, n) = e.backtrace.first(n).map { |l| l.sub(/^.*\//, '') }
def btl(e, n) = e.backtrace_locations.first(n).map { |l| "#{l.label}:#{l.lineno}" }

KINDS = %i[times upto downto each each_index]

# The iterator call of a kind, on the receiver `r' (an Integer n, or the Array [0, ..., n - 1]): the block's parameter
# runs over 0...n (downward for downto). PRE sets up its bounds; they are locals, as the inline form takes them.
PRE = { times: '', upto: 'lo = 0; hi = r - 1', downto: 'hi = r - 1', each: '', each_index: '' }
OPEN = { times: 'r.times', upto: 'lo.upto(hi)', downto: 'hi.downto(0)', each: 'r.each', each_index: 'r.each_index' }

def recv(kind, n) = %i[each each_index].include?(kind) ? (0...n).to_a : n

# name => [source template, typed, probe]: the template's PRE is the bounds, ITER(params) the call with its block's
# parameters, KIND the kind; the probe gets the method (as a lambda over the receiver's size and more arguments).
CASES = {}
def kase(name, typed: true, kinds: KINDS, &probe)
  src = yield_self { $template }
  CASES[name] = [src, typed, kinds, probe]
end

def t(src) = ($template = src)

# ---------------------------------------------------------------- plain loops and their values

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += i
    end
    s
  end
R
kase(:sum) { |m| [m.(0), m.(1), m.(4), m.(100)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    v = ITER(i)
      s += i * 2
    end
    [s, v]
  end
R
kase(:value) { |m| [m.(0), m.(3)] }

t <<~R
  def NAME(r)
    PRE
    @n = 0
    ITER(i)
      @n += i
    end
  end
R
kase(:last_value) { |m| [m.(0), m.(5), @n] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    if s == 0
      ITER(i)
        s = s * 3 + i
      end
    end
  end
R
kase(:value_in_if) { |m| [m.(0), m.(4)] }

# ---------------------------------------------------------------- next, break, return

t <<~R
  def NAME(r)
    PRE
    s = 0
    v = ITER(i)
      next if i == 1
      s += i
    end
    [s, v]
  end
R
kase(:next) { |m| [m.(1), m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    v = ITER(i)
      next 99 if i == 1
      s += i
    end
    [s, v]
  end
R
kase(:next_value) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    v = ITER(i)
      break if i == 2
      s += i
    end
    [s, v]
  end
R
kase(:break) { |m| [m.(1), m.(2), m.(3), m.(5)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    v = ITER(i)
      s += i
      break s * 10 if i == 2
    end
    [s, v]
  end
R
kase(:break_value) { |m| [m.(2), m.(3), m.(5)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += 1
      return s * 100 + i if i == 2
    end
    0 - s
  end
R
kase(:return) { |m| [m.(2), m.(3), m.(5)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    begin
      ITER(i)
        s += 1
        return s if i == 2
      end
      s = -1
    ensure
      @log << [:ensure, s]
    end
    s
  end
R
kase(:return_ensure, typed: false) { |m| @log = []; [m.(2), m.(4), @log] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    v = ITER(i)
      if i == 1
        next
      elsif i == 3
        break s
      end
      s += i
    end
    v
  end
R
kase(:jumps_in_branches) { |m| [m.(2), m.(5)] }

# ---------------------------------------------------------------- exceptions

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += 1
      raise "boom at \#{i}" if i == 2
    end
    s
  end
R
kase(:raise) do |m|
  begin
    m.(5)
  rescue => e
    [e.message, bt(e, 3), btl(e, 3)]
  end
end

class Object
  def iim_boom(i)
    raise ArgumentError, "callee #{i}" if i == 2
    i
  end
end

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += boom(i)
    end
    s
  end
R
kase(:raise_in_callee) do |m|
  begin
    [m.(2), m.(5)]
  rescue => e
    [e.message, bt(e, 4), btl(e, 4)]
  end
end

t <<~R
  def NAME(r)
    PRE
    s = 0
    begin
      ITER(i)
        s += boom(i)
      end
    rescue ArgumentError => e
      return [:rescued, s, e.message]
    end
    s
  end
R
kase(:rescue_in_method, typed: false) { |m| [m.(2), m.(5)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      begin
        s += boom(i)
      rescue ArgumentError
        s += 100
      end
    end
    s
  end
R
kase(:rescue_in_block, typed: false) { |m| [m.(2), m.(5)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += 1
      s += boom(i)
    end
    s
  ensure
    @log << [:ensure, s]
  end
R
kase(:ensure_method, typed: false) do |m|
  @log = []
  r = begin
    m.(5)
  rescue => e
    e.message
  end
  [m.(2), r, @log]
end

# ---------------------------------------------------------------- locals

t <<~R
  def NAME(r)
    PRE
    t = 10
    u = 1
    ITER(i)
      t += i
      u = t * 2
    end
    [t, u]
  end
R
kase(:outer_locals) { |m| [m.(0), m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    x = 5
    ITER(i; x)
      x = i * 2
      s += x
    end
    [s, x]
  end
R
kase(:block_local) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    i = 100
    s = 0
    ITER(i)
      s += i
    end
    [s, i]
  end
R
kase(:param_shadows) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = []
    ITER(i)
      y = 7 if i == 0
      s << y
    end
    s
  end
R
kase(:fresh_local, typed: false) { |m| [m.(3)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      z = i + 1
      z *= 2
      s += z
    end
    s
  end
R
kase(:block_local_ops) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      i += 10
      s += i
    end
    s
  end
R
kase(:param_written) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER()
      s += _1
    end
    s
  end
R
kase(:numbered) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER()
      s += it * 3
    end
    s
  end
R
kase(:it) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER()
      s += 1
    end
    s
  end
R
kase(:no_param) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    a = nil
    b = true
    c = 0
    ITER(i)
      a ||= i + 1
      b &&= i < 2
      c += 1 if b
    end
    [a, b, c]
  end
R
kase(:or_and_assign) { |m| [m.(1), m.(4)] }

t <<~R
  def NAME(r)
    PRE
    @a = nil
    @c = 0
    ITER(i)
      @a ||= i + 5
      @c += i
    end
    [@a, @c]
  end
R
kase(:ivar_ops) { |m| [m.(3)] }

# ---------------------------------------------------------------- calls in the block

class Object
  def iim_add(i)
    @acc += i
    i * 2
  end
end

t <<~R
  def NAME(r)
    PRE
    @acc = 0
    s = 0
    ITER(i)
      s += add(i)
      add(1)
    end
    [s, @acc]
  end
R
kase(:self_calls, typed: false) { |m| [m.(4)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += rec(i)
    end
    s
  end
R
kase(:recursion) { |m| [m.(4)] }

# Permute's shape: a self-recursion inside the block, with effects on either side of it
t <<~R
  def NAME(r)
    @count += 1
    if r != 0
      n1 = r - 1
      NAME(n1)
      n1.downto(0) do |i|
        swap(n1, i)
        NAME(n1)
        swap(n1, i)
      end
    end
  end
R
kase(:permute, kinds: [:downto]) do |m|
  @count = 0
  @v = Array.new(6, 0)
  m.(5)
  r = @count
  @v = [1, 2.5, :x, nil, 'a', 7]
  m.(4)
  [r, @count, @v]
end

# Queens' shape: a return from inside a branch, a recursion, and a call whose value is a condition
t <<~R
  def NAME(c)
    8.times do |r|
      if free(r, c)
        @rows[r] = c
        set_free(r, c, false)
        return true if c == 7
        return true if NAME(c + 1)
        set_free(r, c, true)
      end
    end
    false
  end
R
kase(:queens, kinds: [:times]) do |m|
  out = []
  2.times do
    @free_rows = Array.new(8, true)
    @free_maxs = Array.new(16, true)
    @free_mins = Array.new(16, true)
    @rows = Array.new(8, -1)
    out << [m.(0), @rows.dup]
  end
  out
end

# ---------------------------------------------------------------- deopts inside the block

t <<~R
  def NAME(r, vals)
    PRE
    s = 0
    @log = Array.new(6)
    @n = 0
    ITER(i)
      @log[@n] = i
      @n += 1
      s += vals[i]
      @log[@n] = s
      @n += 1
    end
    [s, @log]
  end
R
kase(:deopt_first) { |m| [m.(3, [1.5, 2, 3]), m.(3, [1, 2, 3])] }
kase(:deopt_middle) { |m| [m.(3, [1, 2.5, 3])] }
kase(:deopt_last) { |m| [m.(3, [1, 2, 2**70])] }
kase(:deopt_nil) { |m| [m.(3, [1, nil, 3])] }

t <<~R
  def NAME(r, vals)
    PRE
    s = 0
    v = ITER(i)
      @log[@n] = i
      @n += 1
      s += vals[i]
      break s if i == 1
      @log[@n] = s
      @n += 1
    end
    [s, v, @log]
  end
R
kase(:deopt_then_break) { |m| @log = Array.new(12); @n = 0; [m.(3, [1, 2.5, 3]), m.(3, [0.5, 2, 3])] }

t <<~R
  def NAME(r, vals)
    PRE
    s = 0
    ITER(i)
      s += vals[i]
      next if i == 1
      @log[@n] = s
      @n += 1
    end
    [s, @log]
  end
R
kase(:deopt_then_next) { |m| @log = Array.new(4); @n = 0; [m.(3, [1, 2.5, 3])] }

t <<~R
  def NAME(r, vals)
    PRE
    s = 0
    ITER(i)
      s += vals[i]
      return [:ret, s] if i == 1
      @log[@n] = s
      @n += 1
    end
    [s, @log]
  end
R
kase(:deopt_then_return) { |m| @log = Array.new(4); @n = 0; [m.(3, [1, 2.5, 3]), @log] }

class IimHook
  attr_reader :fire
  def initialize(v) = @fire = v
end

# the hook is an attribute while the method warms up, and a method that runs Ruby code in the probe
class IimLoudHook
  def initialize(&b) = @b = b
  def fire = @b.call
end

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += 1
      s += @hook.fire
      s += 10
    end
    s
  end
R
kase(:hook_returns_other) { |m| @hook = IimLoudHook.new { 2.5 }; [m.(3)] }
# the hook calls the method again while the call that gave up goes on in the interpreter: each call goes on with its
# own iteration (the continuation is its frame's)
kase(:hook_recurses) { |m| n = 2; @hook = IimLoudHook.new { n > 0 ? (n -= 1; m.(3)) : 1 }; [m.(3), n] }
kase(:hook_recurses_other) { |m| n = 2; @hook = IimLoudHook.new { n > 0 ? (n -= 1; m.(3) + 0.5) : 1 }; [m.(3), n] }
kase(:hook_redefines_iterator, typed: :before) do |m|
  @hook = IimLoudHook.new do
    unless $redefined
      $redefined = true
      Integer.class_eval { alias_method :iim_old_times, :times; def times = yield(42) }
      Array.class_eval { alias_method :iim_old_each, :each; def each = yield(42) }
    end
    1
  end
  $redefined = false
  r = [m.(3), m.(3)]
  Integer.class_eval { alias_method :times, :iim_old_times; remove_method :iim_old_times }
  Array.class_eval { alias_method :each, :iim_old_each; remove_method :iim_old_each }
  r
end
kase(:hook_raises, typed: :before) do |m|
  @hook = IimLoudHook.new { raise IndexError, 'hook' }
  begin
    m.(3)
  rescue IndexError => e
    [e.message, btl(e, 4)]
  end
end
kase(:hook_backtrace, typed: :before) do |m|
  @hook = IimLoudHook.new { $bt = caller_locations(1, 4).map { |l| "#{l.label}:#{l.lineno}" }; 1 }
  [m.(3), $bt]
end
kase(:hook_binding, typed: :before) do |m|
  @hook = IimLoudHook.new { $lv = binding.local_variables.size; 0 }
  [m.(3), $lv.is_a?(Integer)]
end
kase(:hook_tracepoint, typed: :before) do |m|
  events = []
  tp = TracePoint.new(:line, :b_call, :b_return, :c_call, :c_return) do |t|
    events << [t.event, t.lineno, (t.method_id if %i[c_call c_return].include?(t.event))] if t.path == __FILE__ || t.path == CASE_FILE
  end
  @hook = IimLoudHook.new { tp.enable unless tp.enabled?; 1 }
  r = m.(3)
  tp.disable
  [r, events.reject { |e| e[0] == :line && e[1] > 600 }.size > 0]
end

class Object
  def iim_eff(i)
    @c += 1
    @fired = @hook.fire
    i
  end
end

t <<~R
  def NAME(r)
    PRE
    @c = 0
    s = 0
    ITER(i)
      eff(i)
      s += i + 1
    end
    [s, @c]
  end
R
kase(:callee_resumes) { |m| @hook = IimLoudHook.new { :not_an_int }; [m.(3)] }
kase(:callee_redefines, typed: :before) do |m|
  @hook = IimLoudHook.new do
    unless $redefined
      $redefined = true
      Object.class_eval { alias_method :iim_old_eff, :iim_eff; def iim_eff(i) = (@c += 100; i) }
    end
    0
  end
  $redefined = false
  r = [m.(3), m.(3)]
  Object.class_eval { alias_method :iim_eff, :iim_old_eff; remove_method :iim_old_eff }
  r
end
# (not checked: the TracePoint of the row before retires the callee, which each_index's body then waits for)
kase(:callee_tracepoint, typed: false) do |m|
  events = []
  tp = TracePoint.new(:b_call, :b_return, :c_call, :c_return) do |t|
    events << [t.event, t.lineno, t.method_id] if %i[times upto downto each each_index].include?(t.method_id) || t.event.to_s.start_with?('b_')
  end
  @hook = IimLoudHook.new { tp.enable unless tp.enabled?; 0 }
  r = m.(3)
  tp.disable
  [r, events.first(8)]
end
# Ruby code that runs between the resume and the iterator call it goes on in (the :line event of the iterator's
# statement, when tracing came on in the block) calls the method again: the continuation is the outer call's, not the
# inner one's, and the outer call does not run its iterations again; one the handler leaves by a raise is not kept
# (not checked: as above)
kase(:callee_line_reenters, typed: false) do |m|
  log = []
  tp = TracePoint.new(:line) do |t|
    if t.path == CASE_FILE && log.empty?
      log << :inner
      log << m.(2)
    end
  end
  @hook = IimLoudHook.new { tp.enable unless tp.enabled? || !log.empty?; 0 }
  r = m.(3)
  tp.disable
  [r, log]
end
kase(:callee_trace_func_reenters, typed: false) do |m|
  log = []
  on = false
  @hook = IimLoudHook.new do
    unless on
      on = true
      set_trace_func(proc do |event, file, *|
        if event == 'line' && file == CASE_FILE && log.empty?
          log << :inner
          log << m.(2)
        end
      end)
    end
    0
  end
  r = m.(3)
  set_trace_func(nil)
  [r, log]
end
kase(:callee_line_raises, typed: false) do |m|
  raised = false
  tp = TracePoint.new(:line) do |t|
    if t.path == CASE_FILE && !raised
      raised = true
      raise IndexError, 'line'
    end
  end
  @hook = IimLoudHook.new { tp.enable unless raised || tp.enabled?; 0 }
  r = begin
    m.(3)
  rescue IndexError => e
    e.message
  end
  tp.disable
  @hook = IimHook.new(1)
  [r, @c, m.(2), m.(3)]
end

# ---------------------------------------------------------------- the receiver

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s = s * 10 + i
      r[r.size] = i + 10 if r.size < 6
    end
    [s, r]
  end
R
kase(:array_grows, typed: false, kinds: %i[each each_index]) { |m| [m.((0...3).to_a)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s = s * 10 + i
      r.pop
    end
    [s, r]
  end
R
kase(:array_shrinks, typed: false, kinds: %i[each each_index]) { |m| [m.((0...5).to_a)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s = s * 10 + i
      r[i] = -1 if i < 2
    end
    [s, r]
  end
R
kase(:array_frozen, kinds: %i[each each_index]) { |m| [m.((0...3).to_a.freeze)] }

class IimArray < Array
  def each = (yield 42; self)
  def each_index = (yield 0; self)
end

t <<~R
  def NAME(r)
    PRE
    s = 0
    v = ITER(i)
      s += i
    end
    [s, v]
  end
R
kase(:subclass, kinds: %i[each each_index]) { |m| [m.(IimArray.new([1, 2, 3])), m.([1, 2])] }
kase(:not_an_integer, kinds: %i[times upto downto]) { |m| [m.(2.0)] }
kase(:not_an_array, kinds: %i[each each_index]) { |m| [m.({ a: 1 })] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += 1
      break [s, i] if s == 3
    end
  end
R
# a bound past an Int32 (2**31 + 1), past an Int64 (2**63 + 1, 2**64 + 1) - upto's upper one, downto's start - or a
# huge count: the generic call takes it, and the break ends it after three steps; then one that fits
kase(:bignum_bound, kinds: %i[times upto downto]) { |m| [m.(2**31 + 2), m.(2**63 + 2), m.(2**64 + 2), m.(5)] }

# ---------------------------------------------------------------- nesting

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      2.times do |j|
        s += i * 10 + j
      end
    end
    s
  end
R
kase(:nested_times, typed: false) { |m| [m.(3)] }

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += 1
    end
    ITER(j)
      s += j
    end
    s
  end
R
kase(:two_loops) { |m| [m.(3)] }

t <<~R
  def NAME(r)
    PRE
    procs = []
    ITER(i)
      procs << -> { i }
    end
    procs.map(&:call)
  end
R
kase(:closure_captures_param, typed: false) { |m| [m.(3)] }

t <<~R
  def NAME(r)
    PRE
    s = []
    ITER(i)
      s << [block_given?, local_variables.size > 0, binding.local_variable_get(:i)]
    end
    s
  end
R
kase(:introspection, typed: false) { |m| [m.(2)] }

# ---------------------------------------------------------------- shareable procs

# the generic block puts its locals back for a continuation (BlockDefinition.MakeIterResumeEntry): no assignment of the
# source, so a parameter and a local assigned once are not ones that "may be reassigned" to a shareable proc
t <<~R
  def NAME(r)
    PRE
    v = nil
    ITER(i)
      w = i + 1
      v = Ractor.shareable_proc { [i, w] }.call
    end
    v
  end
R
kase(:shareable_proc, typed: false) { |m| [m.(3)] }

# ---------------------------------------------------------------- threads and fibers

t <<~R
  def NAME(r)
    PRE
    s = 0
    ITER(i)
      s += i
    end
    s
  end
R
kase(:threads) do |m|
  4.times.map { Thread.new { 200.times.map { m.(5) }.uniq } }.map(&:value)
end
kase(:fiber) do |m|
  f = Fiber.new { m.(4) }
  [f.resume]
end

# ---------------------------------------------------------------- write, load, run

class Object
  def iim_rec(i) = i == 0 ? 1 : i * iim_rec(i - 1)
  def iim_swap(i, j)
    tmp = @v[i]
    @v[i] = @v[j]
    @v[j] = tmp
  end
  def iim_free(r, c) = @free_rows[r] && @free_maxs[c + r] && @free_mins[c - r + 7]
  def iim_set_free(r, c, v)
    @free_rows[r] = v
    @free_maxs[c + r] = v
    @free_mins[c - r + 7] = v
  end
end

dir = Dir.mktmpdir('iter-inline-')
at_exit { require 'fileutils'; FileUtils.rm_rf(dir) }
CASE_FILE = File.join(dir, 'iter_inline_cases.rb')
src = +"class IimCases\n"
CASES.each do |name, (template, _, kinds, _)|
  kinds.each do |kind|
    params = ->(p) { p.empty? ? ' do' : " do |#{p}|" }
    body = template.gsub(/ITER\(([^)]*)\)(?: do)?/) { OPEN[kind] + params.($1) }
                   .gsub('PRE', PRE[kind]).gsub('NAME', "#{name}_#{kind}")
                   .gsub(/\b(boom|add|rec|swap|free|set_free|eff)\(/) { "iim_#{$1}(" }
    src << body.gsub(/^/, '  ') << "\n"
  end
end
src << "end\n"
File.write(CASE_FILE, src)
load CASE_FILE

# the probe runs on the instance its method warmed up on: the probes set the instance variables they need
cases = IimCases.new
ONLY = ENV['IR_ITER_ONLY'] && ENV['IR_ITER_ONLY'].split(',').map(&:to_sym)
CASES.each do |name, (_, typed, kinds, probe)|
  next if ONLY && !ONLY.include?(name)
  kinds.each do |kind|
    meth = :"#{name}_#{kind}"
    arity = IimCases.instance_method(meth).arity
    call = ->(n, *rest) { cases.send(meth, n.is_a?(Integer) && %i[each each_index].include?(kind) ? recv(kind, n) : n, *rest) }
    warm = case name
           when :permute then -> { cases.instance_eval { @count = 0; @v = Array.new(6, 0) }; call.(4) }
           when :queens then lambda {
             cases.instance_eval { @free_rows = Array.new(8, true); @free_maxs = Array.new(16, true); @free_mins = Array.new(16, true); @rows = Array.new(8, -1) }
             call.(0)
           }
           else
             vals = [1, 2, 3, 4]
             lambda {
               cases.instance_eval { @log = Array.new(12); @n = 0; @hook = IimHook.new(1); @acc = 0; @c = 0; @v = [1, 2, 3, 4, 5, 6] }
               arity == 2 ? call.(2, vals) : call.(2)
             }
           end
    (name == :permute || name == :queens ? 600 : WARM).times { warm.() }
    cases.instance_eval { @log = Array.new(12); @n = 0; @hook = IimHook.new(1); @acc = 0; @c = 0 }
    row("#{name}/#{kind}", IimCases, meth, typed) { cases.instance_exec(call, &probe) }
  end
end
