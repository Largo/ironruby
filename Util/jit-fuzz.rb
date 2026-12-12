# A differential fuzzer for the method JIT and OSR: it writes small deterministic Ruby programs
# that warm a method past the JIT's thresholds and then change the world under it (another
# receiver whose method answers a Float, nil, a String, a Bignum or raises; a method, constant or
# singleton method redefined; an extend, a freeze, an instance variable that appears late), runs
# each on CRuby and on IronRuby in the modes Util/perf/gate-matrices.rb uses, and shrinks every
# difference to a few lines. The hand-written matrices keep missing faults where a typed body
# hands back to the interpreter, where a call site's guessed type misses and where a value
# changes type mid-loop - the fault of PR #316 (a kept call result overwriting an iterator
# parameter the next iteration had just rebound) showed only with a callee answering a literal.
# Run it on CRuby:
#
#   ruby Util/jit-fuzz.rb gen SEED [UNITS]            print the program of SEED
#   ruby Util/jit-fuzz.rb run [options] TREE          fuzz TREE (an IronRuby checkout, built Release)
#     --seed S        first seed (default 1)          --count N   programs (default 1000)
#     --batch B       programs per process (default 20: a process starts in about a second)
#     --modes a,b     of jit,nojit,nojitcalls,nolight,noparked,tiered (default: all)
#     --mode NAME=SPEC one more mode, e.g. --mode osr=IR_OSR_THRESHOLD=20
#     --jobs J        (default: the CPUs)             --out DIR   (default: a new directory under /tmp)
#     --no-shrink     report differences without shrinking them
#   ruby Util/jit-fuzz.rb shrink [--mode NAME | --spec SPEC] [--all] TREE FILE
#                                                     shrink FILE, which differs from CRuby in that mode
#   ruby Util/jit-fuzz.rb check TREE [FILE...]        run the corpus (Util/jit-fuzz/*.rb) or FILEs in
#                                                     every mode against the .out next to each
#
# A program is a set of units, each a module of its own that prints its own lines, so that one
# IronRuby process runs many: a unit's world changes stay in its module, except that every unit
# bumps the global method version, which the comparison does not see. A unit that differs is run
# again alone; one that alone does not differ is reported `batch', with its process's program.
#
# What is compared: stdout and the exit status. A difference is `jit' when the run with
# -X:NoJIT -X:NoOSR prints what CRuby prints (that run is made for the purpose when --modes leaves
# it out) and `all' when it differs too (a fault outside the JIT: shrunk once per message). A
# shrunk program keeps its kind. The exit status is 1 when anything differed.
#
# Each mode runs IronRuby with IR_CONFIG=Release, from TREE/ir.sh; build it first:
#   dotnet build Src/Console/Ruby.Console.csproj -c Release -p:IronRubyTargetFrameworks=net10.0
require 'optparse'
require 'fileutils'
require 'tmpdir'
require 'etc'
require 'open3'
require 'shellwords'
require 'timeout'

module JitFuzz
  MODES = {
    'jit' => '',
    'nojit' => '-X:NoJIT -X:NoOSR',
    'nojitcalls' => '-X:NoJITCalls',
    'nolight' => 'IR_LIGHT_FRAMES=0',
    'noparked' => 'IR_PARKED_SCOPES=0',
    'tiered' => 'DOTNET_TieredCompilation=0',
  }

  # Prints a value so that both implementations print it alike and it stays short: an object
  # prints as its class (no address), a big Integer as its size and a residue.
  PRELUDE = <<~'RUBY'
    $stdout.sync = true
    FZ = Object.new
    def FZ.show(x, d = 0)
      case x
      when Integer then x.bit_length > 200 ? "I#{x.bit_length}:#{x % 1000000007}" : x.inspect
      when Float, NilClass, TrueClass, FalseClass, Symbol, Rational then x.inspect
      when String then (x.size > 40 ? x[0, 20] + "..#{x.size}" : x).inspect
      when Array then d > 2 ? "[#{x.size}]" : "[" + x.first(8).map { |e| show(e, d + 1) }.join(", ") + (x.size > 8 ? ", ..#{x.size}" : "") + "]"
      when Range then show(x.begin, d + 1) + (x.exclude_end? ? "..." : "..") + show(x.end, d + 1)
      else x.class.name || "anon"
      end
    end
    def FZ.err(e)
      "!#{e.class}: #{e.message[0, 80]}"
    end
    def FZ.call(tag)
      r = begin
        yield
      rescue StandardError => e
        err(e)
      end
      puts "#{tag} #{r.is_a?(String) && r.start_with?("!") ? r : show(r)}"
    end
  RUBY

  INTS = [0, 1, 2, 3, 5, 7, -1, -3, 100, 2**30, 2**31 - 1, 2**31, 2**32, 2**61, 2**62 - 1, 2**62, -2**62, 2**63 - 1, 2**63, -2**63, 2**64]
  SMALL = [0, 1, 2, 3, 4, 5, -1, -2, 7, 10]
  FLOATS = ['1.5', '-0.0', '0.0', '0.1', '2.5', '-3.25', '1e300', '(0.0 / 0.0)', 'Float::INFINITY', '-Float::INFINITY', '4611686018427387904.0']
  EXCS = 'ZeroDivisionError, TypeError, NoMethodError, ArgumentError, FloatDomainError, RangeError, FrozenError, IndexError'

  # One program: a list of units, each a String of source.
  class Gen
    attr_reader :rnd

    def initialize(seed)
      @seed = seed
      @rnd = Random.new(seed)
    end

    def pick(a) = a[@rnd.rand(a.size)]
    def chance(p) = @rnd.rand < p
    def int(range) = @rnd.rand(range)

    def program(units = 1)
      PRELUDE + (0...units).map { |i| unit(i) }.join
    end

    # ---- a unit ----------------------------------------------------------------------------
    def unit(index)
      @name = "U#{@seed}_#{index}"
      @ctr = 0
      @ivars = chance(0.3)
      @uses_k = false
      # Most units keep to what the method JIT's screen takes (JitScreen: arithmetic, while,
      # an inline times/upto/downto/each, calls on self and on a parameter, instance variables,
      # rescue), so that the method under test gets a typed body; the others are free.
      r = @rnd.rand
      @tiny = r < 0.35
      @narrow = r < 0.8
      # Calls that yield (h3, ea) and (a..b).each: master's screen refuses them, PR #317's takes them.
      @yields = !@narrow || chance(0.35)
      lines = []
      # The receivers are top-level classes: the screen takes `o.m(x)' only when a top-level
      # class defines an m it may inline (JitStub.IsLeafMethod).
      receivers = receiver_classes
      receivers.each { |src| lines.concat(src) }
      lines << "module #{@name}"
      lines << "  S = [false]"
      lines << "  K = #{pick(['3', '7', '2**62', '1.5', '-1'])}"
      lines << "  module Mx"
      lines << "    def m(x) = #{receiver_result('x')}"
      lines << "  end"
      lines << "  class W"
      lines.concat(helpers.map { |l| "    " + l })
      lines.concat(run_method.map { |l| "    " + l })
      lines << "  end"
      lines.concat(driver(receivers.size))
      lines << "end"
      lines << "#{@name}.go"
      # Integer#** keeps a body out of the JIT: big constants are written out.
      lines.join("\n").gsub(/2\*\*(\d+)/) { (2**$1.to_i).to_s } + "\n"
    end

    # Receivers R0..Rn: R0 answers an Integer (the warm-up receiver), the others what the
    # world turns into.
    def receiver_classes
      n = 2 + int(3)
      (0...n).map do |i|
        # R0 is often a method with an effect: not a leaf, so the typed caller calls it through a site
        # rather than inlining it, the path of #316's fault.
        kind = if i == 0 then pick(%i[int lit0 eff eff eff_count])
               elsif i == 1 && @narrow then pick(%i[float float nil big string raise_late]) # the type changes
               else pick(%i[int float nil string big rational raise raise_late lit0 self_arg eff])
               end
        ["class #{@name}R#{i}", "  def m(x)", *receiver_body(kind).map { |l| "    " + l }, "  end", "end"]
      end
    end

    def receiver_body(kind)
      case kind
      when :int then [pick(['x + 1', 'x * 2', 'x - 3', '0', 'x', 'x % 7', '-x'])]
      when :float then [pick(['x * 1.5', '1.5', 'x.to_f / 2', '-0.0', '(0.0 / 0.0)', 'x + 0.25'])]
      when :nil then ['nil']
      when :string then [pick(['"s#{x}"', '"a"', 'x.to_s'])]
      when :big then [pick(['x + 2**64', 'x * 2**62', '2**63 - x', '-(2**64)'])]
      when :rational then [pick(['Rational(x, 3)', 'x.to_r / 2', '1/3r'])]
      when :raise then ['raise ArgumentError, "r#{x}"']
      when :raise_late then ["raise IndexError, \"late\" if #{@name}::S[0]", 'x + 2']
      when :lit0 then ['0']
      when :eff then ['@k = x', pick(['0', 'x + 1', 'x', 'x * 2'])]
      when :eff_count then ['@n = (@n || 0) + 1', pick(['x * 2', 'x - 1', '@n % 5'])]
      when :self_arg then ['x']
      end
    end

    def receiver_result(x)
      pick(["#{x} * 3", "#{x}.to_f", "nil", "#{x} + 2**63", "\"m\"", "#{x}"])
    end

    def helpers
      l = []
      l << "def h1(a, b)"
      l << "  #{pick(@narrow ? ['a + b', 'a * 2 + b', 'a - b', 'b', '(a > b ? a : b)'] : ['a + b', 'a * 2 + b', 'a - b', 'b', '(a > b ? a : b)', 'a.to_i + 1', '[a, b].max'])}"
      l << "end"
      l << "def h2(a, b = 2, *r, k: 1)"
      l << "  #{pick(['a + b + r.size + k', '[a, b, r.size, k].sum', 'a * k - b', 'r.empty? ? a : r[0] + k'])}"
      l << "end"
      l << "def h3(a)"
      l << "  #{pick(['yield(a) + 1', 'yield(a, a + 1)', 'v = yield(a); v.nil? ? 0 : v', 'yield(yield(a))'])}"
      l << "end"
      # Redefines h1 from inside the method under test, in the middle of a loop.
      l << "def chg"
      l << "  W.class_eval do"
      l << "    def h1(a, b) = #{pick(['a.to_f + b', 'nil', 'a + 9223372036854775807', 'b'])}"
      l << "  end"
      l << "end"
      l << "def ea(n)"
      l << "  return n * 2 unless block_given?" if chance(0.3)
      l << "  i = 0"
      l << "  while i < n"
      l << "    #{pick(['yield i', 'yield i, i * 2', 'yield i + 1'])}"
      l << "    i += 1"
      l << "  end"
      l << "  #{pick(['n', 'nil', 'i'])}"
      l << "end"
      l
    end

    # ---- the method under test -------------------------------------------------------------
    def run_method
      @vars = %w[t u v]
      @long = chance(0.25)
      @retry = false
      return tiny_run if @tiny
      # A smaller body is more often one the JIT compiles whole.
      body = @narrow ? stmts(2 + int(2), { loop: false, block: false, depth: 0 }, 1 + int(4)) : stmts(3, { loop: false, block: false, depth: 0 }, 2 + int(4))
      pre = ["t = #{pick(['0', 'n', '1', '0.0', 'n * 2**61'])}", "u = n", "v = #{pick(['1', '1.5', 'n', 'K', '-1', 'nil', '2**62'])}"]
      pre << "rt = 0" if @retry
      ["def run(o, n)", *pre.map { |s| "  " + s }, *indent(body, 1), "  #{pick(['[t, u, v]', 't', '[t, v]', 'u'])}", "end"]
    end

    def indent(lines, n) = lines.map { |l| ("  " * n) + l }

    # One loop of a few statements, its parameter often rebound from a call (#316's shape), in a body
    # small enough that the JIT nearly always compiles it.
    def tiny_run
      @vars = %w[t u]
      @long = false
      @retry = false
      j = fresh('j')
      kind = pick(%i[times times upto downto each range while ea ea h3])
      # A loop long enough for OSR (2000 back edges) whose values or world change half way.
      long = kind != :each && kind != :h3 && chance(0.3)
      lim = 900 + int(300)
      head, pre, params = case kind
                          when :times then ["#{pick([2, 3, 'n'])}.times do |#{j}|", [], [j]]
                          when :upto then ["#{pick([0, 1])}.upto(#{pick([2, 3, 'n'])}) do |#{j}|", [], [j]]
                          when :downto then ["#{pick([2, 3, 'n'])}.downto(0) do |#{j}|", [], [j]]
                          when :each then ["a.each do |#{j}|", ["a = [#{(0...(1 + int(3))).map { pick(SMALL) }.join(', ')}]"], [j]]
                          when :range then ["(0..#{pick([2, 'n'])}).each do |#{j}|", [], [j]]
                          when :ea then ["ea(#{pick([2, 3, 'n'])}) do |#{j}|", [], [j]]
                          when :h3 then ["t = h3(#{pick(['n', 't', '1'])}) do |#{j}|", [], [j]]
                          when :while then ["while (#{j} += 1) <= #{pick([2, 3, 'n'])}", ["#{j} = 0"], []]
                          end
      ctx = { loop: true, block: kind != :while, value: false, depth: 1, params: params, counters: kind == :while ? [j] : [] }
      call = -> { pick(["o.m(#{j})", "o.m(#{j})", "o.m(t)", "h1(#{j}, t)", "o.m(#{j}) + 1", "h1(o.m(#{j}), 1)"]) }
      tgt = kind == :while ? 'u' : j
      stm = [
        -> { "t += #{j}" }, -> { "t += #{tgt}" }, -> { "#{tgt} = #{call.()}" }, -> { "#{tgt} = #{call.()}" },
        -> { "u = #{call.()}" }, -> { "t = #{call.()}" }, -> { "t = t + u.to_i" }, -> { jump(ctx)[0] },
        -> { "@k = #{j}" }, -> { "t *= 2" },
      ]
      body = (0...(1 + int(3))).map { pick(stm).() }
      body << pick([j, 't', "#{j} + 1", "o.m(#{j})"]) if kind == :h3 # the block's value
      if long
        body.unshift(pick(["chg if #{j} == #{lim}", "t += #{j} > #{lim} ? 0.5 : 1", "t += 4611686018427387903 if #{j} == #{lim}",
                           "u = #{j} > #{lim} ? nil : #{j}", "@k = 1.5 if #{j} == #{lim}", "t = t.to_f if #{j} == #{lim}"]))
        # the bound is the head's first 2, 3 or n (0.upto(3), 3.downto(0), (0..n), `<= 2')
        head = head.sub(/\b(?:2|3|n)\b/, (2100 + int(200)).to_s)
      end
      body.insert(int(body.size + 1), "#{tgt} = #{call.()}") unless body.any? { |l| l.start_with?("#{tgt} = ") }
      init = ["t = #{pick(['0', '0', 'n', '0.0'])}", "u = #{pick(['0', 'n', 'nil'])}"]
      tail = chance(0.15) ? ["  u = ea(#{pick([1, 2])})"] : [] # without a block: LocalJumpError, or block_given?
      ["def run(o, n)", *indent(init + pre, 1), "  " + head, *indent(body, 2), "  end", *tail, "  #{pick(['t', '[t, u]', 't'])}", "end"]
    end

    def fresh(prefix)
      @ctr += 1
      "#{prefix}#{@ctr}"
    end

    def stmts(depth, ctx, n)
      (0...n).flat_map { stmt(depth, ctx) }
    end

    def stmt(depth, ctx)
      choices = [[:assign, 6], [:opassign, 5], [:masgn, 1], [:call_stmt, 2]]
      if depth > 0
        choices += [[:if, 2], [:loop, 5], [:rescue, 1]]
        choices << [:proc, 1] unless @narrow
      end
      choices += [[:jump, 2]] if ctx[:loop] || ctx[:block]
      choices += [[:ivar, 1]] if @ivars
      case weighted(choices)
      when :assign then ["#{assignable(ctx)} = #{expr(2, ctx)}"]
      when :opassign
        v = assignable(ctx)
        [pick(["#{v} += #{expr(1, ctx)}", "#{v} -= #{expr(1, ctx)}", "#{v} *= #{pick(SMALL)}", "#{v} += 1", "#{v} = #{v} + #{expr(1, ctx)}"])]
      when :masgn
        a, b = assignable(ctx), assignable(ctx)
        opts = ["#{a}, #{b} = #{b}, #{a}", "#{a}, #{b} = #{expr(1, ctx)}, #{expr(1, ctx)}"]
        opts << "#{a}, *#{fresh('r')} = #{expr(1, ctx)}, #{expr(1, ctx)}, #{expr(0, ctx)}" unless @narrow
        [pick(opts)]
      when :call_stmt
        ["#{assignable(ctx)} = #{call_expr(ctx)}"]
      when :ivar
        [pick(["@k = #{expr(1, ctx)}", "#{assignable(ctx)} = (@k || #{pick(SMALL)})", "#{assignable(ctx)} = defined?(@k) ? 1 : 0", "@c = (@c || 0) + 1"])]
      when :if
        c = cond(ctx)
        then_ = stmts(depth - 1, ctx, 1 + int(2))
        if chance(0.4)
          ["if #{c}", *indent(then_, 1), "else", *indent(stmts(depth - 1, ctx, 1 + int(2)), 1), "end"]
        else
          [pick(['if', 'unless']) + " #{c}", *indent(then_, 1), "end"]
        end
      when :loop then loop_stmt(depth, ctx)
      when :rescue then rescue_stmt(depth, ctx)
      when :proc then proc_stmt(depth, ctx)
      when :jump then jump(ctx)
      end
    end

    def weighted(choices)
      total = choices.sum { |_, w| w }
      r = int(total)
      choices.each { |c, w| return c if (r -= w) < 0 }
    end

    def assignable(ctx)
      pick(@vars + (ctx[:params] || []) * 2)
    end

    def readable(ctx)
      pick(@vars + (ctx[:params] || []) * 2 + (ctx[:counters] || []) + %w[n])
    end

    # At most one long loop a method (past OSR's 2000 back edges in one entry), never inside
    # another loop; the loops inside a long one run a few times.
    def bound(ctx)
      if @long && !ctx[:loop] && !ctx[:block] && chance(0.4)
        @long = false
        ctx[:long] = true
        return 2100 + int(200)
      end
      ctx[:inlong] ? pick([1, 2, 3]) : pick([1, 2, 3, 4, 5, 8, 20])
    end

    def cond(ctx)
      pick(["#{readable(ctx)} #{pick(%w[< > <= >= == !=])} #{expr(1, ctx)}",
            "#{readable(ctx)}.is_a?(Integer)", "#{readable(ctx)}.nil?", "#{readable(ctx)}.is_a?(Float)",
            "#{readable(ctx)} == #{readable(ctx)}", @narrow ? "#{readable(ctx)} > 0" : "(#{readable(ctx)} <=> #{expr(0, ctx)}) == 1",
            "defined?(@k)", @narrow ? "#{readable(ctx)} < #{pick(SMALL)}" : "S[0]", @narrow ? "#{readable(ctx)}.to_i % 2 == 0" : "#{readable(ctx)}.to_i.even?", "#{readable(ctx)} && #{readable(ctx)}"])
    end

    def literal
      case int(3)
      when 0 then pick(@narrow ? INTS.select { |i| i.bit_length < 64 } : INTS).to_s
      when 1 then pick(FLOATS)
      else pick(SMALL).to_s
      end
    end

    def expr(depth, ctx)
      return (chance(0.6) ? readable(ctx) : literal) if depth <= 0
      case int(14)
      when 0, 1 then "#{expr(depth - 1, ctx)} + #{expr(depth - 1, ctx)}"
      when 2 then "#{expr(depth - 1, ctx)} - #{expr(depth - 1, ctx)}"
      when 3 then "#{expr(depth - 1, ctx)} * #{pick(SMALL + ['2**40', '1.5'])}"
      when 4 then "#{expr(depth - 1, ctx)} #{pick(%w[/ % divmod(3)[0]].first(2))} #{pick([3, 7, -2, '2.0', 2**33])}"
      when 5 then call_expr(ctx)
      when 6 then "(#{cond(ctx)} ? #{expr(depth - 1, ctx)} : #{expr(depth - 1, ctx)})"
      when 7 then "#{readable(ctx)}.#{pick(@narrow ? %w[to_i abs] : %w[to_i to_f abs -@ succ])}"
      when 8 then @uses_k = true; 'K'
      when 9 then @narrow ? "(#{expr(depth - 1, ctx)} == #{expr(depth - 1, ctx)} ? 1 : 0)" : "(#{expr(depth - 1, ctx)} <=> #{expr(depth - 1, ctx)}).to_i"
      when 10 then @narrow ? "0 - #{expr(0, ctx)}" : "-#{expr(0, ctx)}"
      else (chance(0.6) ? readable(ctx) : literal)
      end
    end

    def call_expr(ctx)
      a = expr(0, ctx)
      case @narrow ? pick(@yields ? [0, 0, 0, 3, 3, 6, 7, 8, 5] : [0, 0, 0, 3, 3, 6, 7, 8]) : int(9)
      when 0, 1, 2 then "o.m(#{a})"
      when 3 then "h1(#{a}, #{expr(0, ctx)})"
      when 4 then pick(["h2(#{a})", "h2(#{a}, #{expr(0, ctx)}, k: #{expr(0, ctx)})", "h2(*[#{a}, 1, 2])", "h2(#{a}, *[#{expr(0, ctx)}], k: 3)"])
      when 5 then "h3(#{a}) { |q| #{pick(['q + 1', 'q * 2', 'o.m(q)', 'q', "q.to_i + #{readable(ctx)}.to_i"])} }"
      when 6 then "self.h1(#{a}, 1)"
      when 7 then "o.m(o.m(#{a}))"
      else "(o.m(#{a}) || #{pick(SMALL)})"
      end
    end

    def jump(ctx)
      c = cond(ctx)
      if ctx[:block] && ctx[:value] && chance(0.3)
        return ["next #{expr(1, ctx)} if #{c}"]
      end
      opts = ["next if #{c}", "break if #{c}"]
      opts << "break #{expr(1, ctx)} if #{c}" if ctx[:block]
      opts << "redo if (#{ctx[:redo]} += 1) < 3 && #{c}" if ctx[:redo]
      opts << "return #{expr(1, ctx)} if #{c}" if chance(0.4)
      [pick(opts)]
    end

    def body_ctx(ctx, params: [], block:, value: false)
      { loop: true, block: block, value: value, depth: ctx[:depth] + 1, params: (ctx[:params] || []) + params,
        counters: ctx[:counters] || [], inlong: ctx[:inlong] }
    end

    def loop_stmt(depth, ctx)
      ctx = ctx.merge(long: false)
      n = bound(ctx)
      ctx[:inlong] = true if ctx[:long]
      kind = if @narrow
               # The screen takes one inline iterator, not inside another's block or a while.
               iter_ok = !ctx[:block] && !ctx[:loop]
               iter_ok ? pick(%i[while until times times upto downto each each] + (@yields ? %i[range ea h3] : [])) : pick(%i[while until])
             else
               pick(%i[while until loop times upto downto step fstep range xrange each map ewi inject ea h3 nested_each])
             end
      case kind
      when :while, :until, :loop
        c = fresh('c')
        inner = body_ctx(ctx, block: kind == :loop)
        inner[:counters] = inner[:counters] + [c]
        b = stmts(depth - 1, inner, 1 + int(3))
        head = case kind
               when :while then ["while (#{c} += 1) <= #{n}"]
               when :until then ["until (#{c} += 1) > #{n}"]
               else ["loop do", "  break if (#{c} += 1) > #{n}"]
               end
        ["#{c} = 0", head[0], *head[1..], *indent(b, 1), "end"]
      else
        p1, p2 = fresh('i'), fresh('j')
        pre_each = nil
        redo_var = nil
        if !@narrow && chance(0.15)
          redo_var = fresh('rd')
        end
        params, head, value =
          case kind
          when :times then [[p1], "#{n}.times do |#{p1}|", false]
          when :upto then [[p1], "#{pick([0, 1, -2])}.upto(#{n}) do |#{p1}|", false]
          when :downto then [[p1], "#{n}.downto(#{pick([0, 1, -1])}) do |#{p1}|", false]
          when :step then [[p1], "0.step(#{n * 2}, #{pick([1, 2, 3])}) do |#{p1}|", false]
          when :fstep then [[p1], "0.5.step(#{n}.0, 0.5) do |#{p1}|", false]
          when :range then [[p1], "(#{pick([0, 1])}..#{@narrow ? pick([n, 'n']) : n}).each do |#{p1}|", false]
          when :xrange then [[p1], "(#{readable(ctx)}.to_i % 3...#{n}).each do |#{p1}|", false]
          when :each
            if @narrow
              arr = fresh('a')
              pre_each = ["#{arr} = #{array_lit(n)}"]
              [[p1], "#{arr}.each do |#{p1}|", false]
            else
              [[p1], "#{array_lit(n)}.each do |#{p1}|", false]
            end
          when :map then [[p1], "#{assignable(ctx)} = #{array_lit(n)}.map do |#{p1}|", true]
          when :ewi then [[p1, p2], "#{array_lit(n)}.each_with_index do |#{p1}, #{p2}|", false]
          when :inject then [[p1, p2], "#{assignable(ctx)} = #{array_lit(n)}.inject(#{expr(0, ctx)}) do |#{p1}, #{p2}|", true]
          when :ea then [[p1, p2], "ea(#{n}) do |#{p1}, #{p2}|", false]
          when :h3 then [[p1], "#{assignable(ctx)} = h3(#{expr(0, ctx)}) do |#{p1}|", true]
          when :nested_each then [[p1], "#{array_lit([n, 4].min)}.each do |#{p1}|", false]
          end
        inner = body_ctx(ctx, params: params, block: true, value: value)
        inner[:redo] = redo_var if redo_var
        b = stmts(depth - 1, inner, 1 + int(3))
        b = [*b, "#{p1} = #{call_expr(inner)}"] if chance(0.35) # rebinds the parameter, as in #316
        b << (kind == :inject ? "#{p1} + #{p2}" : expr(1, inner)) if value
        pre = redo_var ? ["#{redo_var} = 0"] : []
        pre.concat(pre_each) if pre_each
        if kind == :nested_each
          q = fresh('i')
          inner2 = body_ctx(inner, params: [q], block: true)
          b2 = stmts(depth - 1, inner2, 1 + int(2))
          b2 << "#{q} = #{call_expr(inner2)}" if chance(0.4)
          b = [*b, "#{pick([2, 3, n])}.times do |#{q}|", *indent(b2, 1), "end"]
        end
        [*pre, head, *indent(b, 1), "end"]
      end
    end

    def array_lit(n)
      n = [n, 30].min
      return "[#{(0...[n, 6].min).map { literal }.join(', ')}]" if @narrow
      pick(["(1..#{n}).to_a", "[#{(0...[n, 6].min).map { literal }.join(', ')}]", "Array.new(#{n}) { |z| z * 2 }", "[1, 2.5, nil, 3][0, #{[n, 4].min}]"])
    end

    def rescue_stmt(depth, ctx)
      b = stmts(depth - 1, ctx, 1 + int(3))
      h = stmts(0, ctx, 1)
      out = ["begin", *indent(b, 1), "rescue #{EXCS} => e#{@ctr += 1}", *indent(h, 1)]
      if chance(0.3)
        @retry = true
        out << "  retry if (rt += 1) < 3"
      end
      out << "ensure" << "  #{assignable(ctx)} = #{expr(0, ctx)}" if chance(0.4)
      out << "end"
    end

    def proc_stmt(depth, ctx)
      pr = fresh('pr')
      z = fresh('z')
      inner = { loop: false, block: false, value: false, depth: ctx[:depth] + 1, params: (ctx[:params] || []) + [z], counters: ctx[:counters] || [], inlong: ctx[:inlong] }
      b = stmts(depth - 1, inner, 1 + int(2))
      head = pick(["#{pr} = proc do |#{z}|", "#{pr} = lambda do |#{z}|"])
      [head, *indent(b, 1), "  #{expr(1, inner)}", "end",
       "#{assignable(ctx)} = #{pick(["#{pr}.call(#{expr(0, ctx)})", "[1, 2, 3].map(&#{pr}).last", "#{pr}.(#{readable(ctx)})"])}"]
    end

    # ---- the driver: warm up, change the world, go on ------------------------------------------
    def driver(nrecv)
      warm = chance(0.5) ? 45 + int(30) : 150 + int(200)
      l = []
      l << "  def self.go"
      l << "    w = W.new"
      l << "    rs = [#{(0...nrecv).map { |i| "#{@name}R#{i}.new" }.join(', ')}]"
      l << "    #{warm}.times { |i| FZ.call(\"#{@name} w\#{i}\") { w.run(rs[0], i % #{pick([1, 3, 4])}) } }"
      changes = (0...(1 + int(2))).map { change }
      changes.each_with_index do |c, k|
        l << "    FZ.call(\"#{@name} c#{k}\") do"
        l.concat(c.map { |s| "      " + s })
        l << "      nil"
        l << "    end"
      end
      after = 10 + int(12)
      sel = pick(["rs[i % rs.size]", "rs[0]", "rs[-1]", "(i.even? ? rs[0] : rs[1])"])
      l << "    #{after}.times { |i| FZ.call(\"#{@name} a\#{i}\") { w.run(#{sel}, i % 4) } }"
      if chance(0.4)
        l << "    #{warm}.times { |i| FZ.call(\"#{@name} b\#{i}\") { w.run(rs[0], #{pick(['i % 3', 'i', '2'])}) } }"
      end
      l << "  end"
      l
    end

    def change
      case int(11)
      when 0 then ["#{@name}R0.class_eval do", "  def m(x) = #{receiver_result('x')}", "end"]
      when 1 then ["W.class_eval do", "  def h1(a, b) = #{pick(['a.to_f + b', 'nil', '"h"', 'a + 2**64', 'raise TypeError, "h1"'])}", "end"]
      when 2 then ["remove_const(:K)", "const_set(:K, #{pick(['1.5', 'nil', '2**64', '"k"', '0'])})"]
      when 3 then ["def (rs[0]).m(x) = #{receiver_result('x')}"]
      when 4 then ["rs[0].extend(Mx)"]
      when 5 then ["S[0] = true"]
      when 6 then ["w.instance_variable_set(:@k, #{pick(['5', '1.5', 'nil', '2**63', '"k"'])})"]
      when 7 then ["w.freeze"]
      when 8 then ["W.class_eval do", "  def h2(a, b = 2, *r, k: 1) = #{pick(['a.to_s', 'k * 1.5', 'nil', 'r'])}", "end"]
      when 9 then ["W.class_eval do", "  def ea(n)", "    #{pick(['yield 1.5, nil', 'yield nil, 0', 'n.times { |q| yield q * 2**62, q }', 'raise IndexError, "ea"'])}", "    n", "  end", "end"]
      else ["W.class_eval { remove_method(:h3) }", "W.class_eval do", "  def h3(a) = #{pick(['yield(a.to_f)', 'yield(nil).to_i', 'yield(a) * 2**62'])}", "end"]
      end
    end
  end

  # ---- running ---------------------------------------------------------------------------------
  Result = Struct.new(:out, :status, :seconds)

  def self.clock = Process.clock_gettime(Process::CLOCK_MONOTONIC)

  # Runs FILE and captures stdout (stderr carries warnings and JIT chatter that are not compared),
  # or both merged for a report. One deadline covers the child's exit and the pipes' EOF: a
  # descendant that keeps a pipe open must not hold the run past it. At the deadline the process
  # group is killed and the output so far is kept, marked <timeout>.
  def self.run_stdout(cmd_env, argv, file, timeout, merged: false)
    t0 = clock
    spawn_opts = { pgroup: true }
    spawn_opts[:err] = [:child, :out] if merged
    Open3.popen3(cmd_env, *argv, file, **spawn_opts) do |stdin, o, e, wait|
      stdin.close
      buf = +''
      ro = Thread.new { begin; while (chunk = o.readpartial(65536)); buf << chunk; end; rescue EOFError, IOError; end }
      re = Thread.new { e.read rescue nil }
      left = -> { [t0 + timeout - clock, 0].max }
      if wait.join(left.()) && ro.join(left.()) && re.join(left.())
        st = wait.value
        return Result.new(buf, st.exitstatus || "sig#{st.termsig}", clock - t0)
      end
      begin; Process.kill('KILL', -wait.pid); rescue SystemCallError; end
      wait.join(5)
      ro.join(5)
      re.join(5)
      [o, e].each { |io| io.close rescue nil }
      Result.new(buf.dup + "\n<timeout>", :timeout, timeout)
    end
  end

  def self.parse_spec(spec)
    env = {}
    args = Shellwords.split(spec)
    while args[0] && args[0] =~ /\A([A-Za-z_]\w*)=(.*)\z/
      env[$1] = $2
      args.shift
    end
    [env, args]
  end

  def self.cruby(file, timeout = 120, merged: false)
    run_stdout({}, [ENV['CRUBY'] || 'ruby', '--disable-gems'], file, timeout, merged: merged)
  end

  def self.ironruby(tree, spec, file, timeout = 300, merged: false)
    env, args = parse_spec(spec)
    env = { 'IR_CONFIG' => 'Release' }.merge(env)
    run_stdout(env, [File.join(tree, 'ir.sh'), *args], file, timeout, merged: merged)
  end

  # Object addresses (FrozenError's message inspects the receiver) are written alike.
  def self.norm(s) = s.gsub(/0x\h{4,}/, '0x?')
  def self.same?(a, b) = norm(a.out) == norm(b.out) && a.status == b.status

  # Splits a program's output into its units' lines, by the unit name each line starts with.
  def self.by_unit(out)
    h = Hash.new { |hh, k| hh[k] = [] }
    norm(out).each_line { |l| h[l[/\AU\d+_\d+/] || '?'] << l }
    h
  end

  # ---- shrinking ---------------------------------------------------------------------------------
  # ddmin over lines, with two structural passes that use the generator's indentation: drop a
  # block (its header to its `end'), or unwrap it (keep the body). A candidate is kept when CRuby
  # accepts its syntax, CRuby exits 0, and it still differs in the same way: in the mode it differs
  # from CRuby, and -X:NoJIT -X:NoOSR still prints what CRuby prints (a `jit' difference) or
  # still does not (an `all' one).
  class Shrinker
    # SPEC is the mode as the run resolved it (an overridden or added --mode included), not its name.
    def initialize(tree, spec, kind, dir, log: $stderr)
      @tree, @spec, @kind, @dir, @log = tree, spec, kind, dir, log
      @n = 0
      @cache = {}
    end

    def interesting?(src)
      src = (@head || '') + src unless @head.nil? || src.start_with?(@head)
      return @cache[src] if @cache.key?(src)
      @cache[src] = begin
        f = File.join(@dir, "cand#{@n += 1}.rb")
        File.write(f, src)
        _, st = Open3.capture2e(ENV['CRUBY'] || 'ruby', '-c', f)
        if !st.success?
          false
        else
          c = JitFuzz.cruby(f, 60)
          if c.status != 0
            false
          else
            r = JitFuzz.ironruby(@tree, @spec, f, 120)
            if JitFuzz.same?(c, r)
              false
            elsif @spec == MODES['nojit']
              @kind == 'all'
            else
              # A `jit' difference must stay one the tiers-off run does not have, an `all' one
              # must keep it: either may otherwise turn into the other while it shrinks.
              tiers_off_same = JitFuzz.same?(c, JitFuzz.ironruby(@tree, MODES['nojit'], f, 120))
              @kind == 'jit' ? tiers_off_same : !tiers_off_same
            end
          end
        end
      end
    end

    # The prelude that prints is kept whole: a program that prints nothing differs only in its exit.
    def shrink(src)
      head = src.start_with?(PRELUDE) ? PRELUDE : ''
      src = src.delete_prefix(head)
      @head = head
      lines = src.lines
      changed = true
      round = 0
      while changed && round < 12
        round += 1
        changed = false
        [:blocks, :unwrap, :ddmin, :simplify].each do |pass|
          nl = send(pass, lines)
          # Another round only for a program that got smaller: halving numbers alone goes on forever.
          changed = true if nl.join.size < lines.join.size
          lines = nl
        end
        @log.puts "  shrink round #{round}: #{lines.size} lines, #{@n} runs"
      end
      head + lines.join
    end

    def block_end(lines, i)
      ind = lines[i][/\A */].size
      return nil unless lines[i] =~ /(\bdo( \|[^|]*\|)?|\A *(if|unless|while|until|begin|class|module|def(?!.*=)) .*|\A *(begin|loop do|else|ensure)|\{ *(\|[^|]*\|)?) *\n\z/ && lines[i] !~ /\}\s*\n\z/
      j = i + 1
      j += 1 while j < lines.size && (lines[j].strip.empty? || lines[j][/\A */].size > ind || lines[j] =~ /\A {#{ind}}(else|elsif|rescue|ensure)\b/)
      j < lines.size && lines[j] =~ /\A {#{ind}}(end|\})/ ? j : nil
    end

    def blocks(lines)
      i = 0
      while i < lines.size
        j = block_end(lines, i)
        if j
          cand = lines[0...i] + lines[(j + 1)..]
          if interesting?(cand.join)
            lines = cand
            next
          end
        end
        i += 1
      end
      lines
    end

    def unwrap(lines)
      i = 0
      while i < lines.size
        j = block_end(lines, i)
        if j
          ind = lines[i][/\A */].size
          body = lines[(i + 1)...j].reject { |l| l =~ /\A {#{ind}}(else|rescue|ensure)\b/ }.map { |l| l.sub(/\A  /, '') }
          cand = lines[0...i] + body + lines[(j + 1)..]
          if interesting?(cand.join)
            lines = cand
            next
          end
        end
        i += 1
      end
      lines
    end

    def ddmin(lines)
      n = 2
      while lines.size >= 2
        chunk = (lines.size.to_f / n).ceil
        reduced = false
        (0...n).each do |k|
          from = k * chunk
          break if from >= lines.size
          cand = lines[0...from] + lines[(from + chunk)..].to_a
          if interesting?(cand.join)
            lines = cand
            n = [n - 1, 2].max
            reduced = true
            break
          end
        end
        unless reduced
          break if chunk <= 1
          n = [n * 2, lines.size].min
        end
      end
      lines
    end

    # Smaller numbers and fewer iterations: the warm-up counts stay, a loop of 2100 becomes 20.
    REWRITES = [
      [/\b2\d{3}\b/, '20'], [/\b(\d+)\.times \{ \|i\| FZ/, nil],
      [/\(o\.m\(o\.m\(([^()]*)\)\)\)/, 'o.m(\1)'], [/ FZ\.call\(("[^"]*")\) \{ (.*) \} \}\n/, nil],
    ]

    def simplify(lines)
      lines = lines.dup
      lines.each_index do |i|
        l = lines[i]
        cands = []
        cands << l.sub(/\b(\d{2,})\b(?!\.times \{ \|i\| FZ)/) { ($1.to_i / 2).to_s } if l =~ /\b\d{2,}\b/ && l !~ /FZ\.call/
        cands << l.sub(/ \d+\.times \{ \|i\| FZ/) { |m| m.sub(/\d+/) { |d| (d.to_i - 5).to_s } } if l =~ / (\d+)\.times \{ \|i\| FZ/ && $1.to_i > 45
        cands << l.sub(/ if .*\n\z/, "\n") if l =~ /\A *(next|break|return|redo)\b.* if /
        cands << l.sub(/ = .*\n\z/, " = 0\n") if l =~ /\A *\w+ = (?!0\n)/ && l !~ /( do| \{)( \|[^|]*\|)? *\n\z/
        cands.each do |c|
          next if c == l
          cand = lines.dup
          cand[i] = c
          if interesting?(cand.join)
            lines = cand
            break
          end
        end
      end
      lines
    end
  end

  # ---- the run command ---------------------------------------------------------------------------
  class Runner
    def initialize(opts)
      @tree = File.realpath(opts[:tree])
      @modes = opts[:modes]
      @seed = opts[:seed]
      @count = opts[:count]
      @batch = opts[:batch]
      @jobs = opts[:jobs]
      @out = opts[:out]
      @shrink = opts[:shrink]
      @units = opts[:units]
      FileUtils.mkdir_p(@out)
      @mutex = Mutex.new
      @counts = Hash.new(0)
      @found = []
      @report = File.open(File.join(@out, 'report.txt'), 'a')
      @report.sync = true
    end

    def log(s)
      @mutex.synchronize do
        puts s
        @report.puts s
      end
    end

    def go
      seeds = (@seed...(@seed + @count)).each_slice(@batch).to_a
      q = Queue.new
      seeds.each { |s| q << s }
      @jobs.times { q << nil }
      done = 0
      t0 = Time.now
      workers = (0...@jobs).map do
        Thread.new do
          while (b = q.pop)
            batch(b)
            @mutex.synchronize { done += 1 }
            if done % 10 == 0
              log "# #{done}/#{seeds.size} batches, #{(Time.now - t0).round}s, #{counts_line}"
            end
          end
        end
      end
      workers.each(&:join)
      log "# done: #{counts_line}"
      log "# differences: #{@found.size}"
      @found
    end

    def counts_line
      @counts.sort.map { |k, v| "#{k}=#{v}" }.join(' ')
    end

    # One process of @batch programs; each program is @units units (seed s gives U<s>_0..).
    def batch(seeds)
      dir = File.join(@out, "b#{seeds[0]}")
      FileUtils.mkdir_p(dir)
      srcs = seeds.to_h { |s| [s, Gen.new(s).program(@units).sub(PRELUDE, '')] }
      file = File.join(dir, 'prog.rb')
      File.write(file, PRELUDE + srcs.values.join)
      c = JitFuzz.cruby(file)
      if c.status != 0
        log "! cruby failed on batch #{seeds[0]}: #{c.status} #{c.out.lines.last(2).join.strip}"
        # Keep the programs CRuby runs: each alone.
        good = srcs.select do |s, src|
          f = File.join(dir, "s#{s}.rb")
          File.write(f, PRELUDE + src)
          JitFuzz.cruby(f).status == 0
        end
        return if good.empty?
        srcs = good
        File.write(file, PRELUDE + srcs.values.join)
        c = JitFuzz.cruby(file)
        return if c.status != 0
      end
      cu = JitFuzz.by_unit(c.out)
      bad = Hash.new { |h, k| h[k] = {} } # seed => mode => result
      @modes.each do |m, spec|
        r = JitFuzz.ironruby(@tree, spec, file)
        @mutex.synchronize { @counts[m] += srcs.size }
        next if JitFuzz.same?(c, r)
        ru = JitFuzz.by_unit(r.out)
        diff_seeds = srcs.keys.select { |s| (cu.keys | ru.keys).any? { |u| u.start_with?("U#{s}_") && cu[u] != ru[u] } }
        # A crash or a timeout loses the units after it: run each unit's program alone.
        diff_seeds = srcs.keys if diff_seeds.empty? || r.status != c.status
        diff_seeds.each { |s| bad[s][m] = true }
      end
      bad.each_key { |s| investigate(s, srcs[s], dir) }
    end

    def investigate(seed, src, dir)
      file = File.join(dir, "s#{seed}.rb")
      File.write(file, PRELUDE + src)
      c = JitFuzz.cruby(file)
      return if c.status != 0
      results = @modes.to_h { |m, spec| [m, JitFuzz.ironruby(@tree, spec, file)] }
      differing = results.select { |_, r| !JitFuzz.same?(c, r) }.keys
      if differing.empty?
        # Alone it prints what CRuby prints: the difference needs the programs run before it in
        # the batch. Counted as found (the run fails), not shrunk.
        batch_file = File.join(dir, 'prog.rb')
        @mutex.synchronize do
          @counts['diff_batch'] += 1
          @found << { seed: seed, kind: 'batch', modes: [], file: batch_file, first: nil }
        end
        log "~ seed #{seed} [batch]: differs only beside other programs: #{batch_file}"
        return
      end
      # `all' when the run with the tiers off differs too, whichever modes --modes named: the
      # tiers-off result of a configured mode with that exact spec, else a run of its own.
      tiers_off_mode = @modes.key(MODES['nojit'])
      tiers_off = tiers_off_mode ? results[tiers_off_mode] : JitFuzz.ironruby(@tree, MODES['nojit'], file)
      kind = JitFuzz.same?(c, tiers_off) ? 'jit' : 'all'
      first = first_diff(c.out, results[differing[0]].out)
      @mutex.synchronize do
        @counts["diff_#{kind}"] += 1
        @found << { seed: seed, kind: kind, modes: differing, file: file, first: first }
      end
      log "* seed #{seed} [#{kind}] differs in #{differing.join(',')}: #{first}"
      # An `all' difference (outside the JIT) is shrunk once per message, its numbers left out.
      key = first[:cruby].sub(/\AU\d+_\d+ \w+ /, '').gsub(/-?\d+(\.\d+)?|NaN|nil|Infinity/, 'N')
      if @shrink && (kind == 'jit' || !@shrunk_all_seen&.include?(key))
        (@shrunk_all_seen ||= []) << key if kind == 'all'
        mode = differing.include?('jit') ? 'jit' : differing[0]
        sdir = File.join(dir, "shrink#{seed}")
        FileUtils.mkdir_p(sdir)
        sh = Shrinker.new(@tree, @modes[mode], kind, sdir, log: File.open(File.join(sdir, 'log'), 'w'))
        small = sh.shrink(PRELUDE + src)
        sf = File.join(dir, "min#{seed}.rb")
        File.write(sf, small)
        cc = JitFuzz.cruby(sf, 120, merged: true)
        rr = JitFuzz.ironruby(@tree, @modes[mode], sf, 300, merged: true)
        d = first_diff(cc.out, rr.out)
        log "  minimal (#{small.lines.size - PRELUDE.lines.size} lines past the prelude, mode #{mode}): #{sf}"
        log small.sub(PRELUDE, '').gsub(/^/, '  | ')
        log "  CRuby    (exit #{cc.status}) line #{d[:line]}: #{d[:cruby]}"
        log "  IronRuby (exit #{rr.status}) line #{d[:line]}: #{d[:ir]}"
      end
    end

    def first_diff(a, b)
      al, bl = a.lines, b.lines
      i = (0...[al.size, bl.size].max).find { |k| al[k] != bl[k] } || 0
      { line: i + 1, cruby: al[i].to_s.chomp, ir: bl[i].to_s.chomp }
    end
  end

  def self.check(tree, files, modes)
    files = Dir[File.join(__dir__, 'jit-fuzz', '*.rb')].sort if files.empty?
    failed = 0
    files.each do |f|
      exp = File.read(f.sub(/\.rb\z/, '.out'))
      modes.each do |m, spec|
        r = ironruby(tree, spec, f)
        ok = r.out == exp && r.status == 0
        failed += 1 unless ok
        puts "#{ok ? 'same' : 'DIFF'}  #{m.ljust(11)} #{File.basename(f)}"
      end
    end
    failed
  end
end

if __FILE__ == $0
  cmd = ARGV.shift
  case cmd
  when 'gen'
    seed = Integer(ARGV[0] || 1)
    abort 'jit-fuzz: a seed is 0 or more (it names the module U<seed>_<unit>)' if seed < 0
    print JitFuzz::Gen.new(seed).program(Integer(ARGV[1] || 1))
  when 'run'
    opts = { seed: 1, count: 1000, batch: 20, jobs: Etc.nprocessors, modes: JitFuzz::MODES.dup, shrink: true, units: 1 }
    OptionParser.new do |o|
      o.on('--seed S', Integer) { |v| opts[:seed] = v }
      o.on('--count N', Integer) { |v| opts[:count] = v }
      o.on('--batch B', Integer) { |v| opts[:batch] = v }
      o.on('--units U', Integer) { |v| opts[:units] = v }
      o.on('--jobs J', Integer) { |v| opts[:jobs] = v }
      o.on('--modes LIST') { |l| opts[:modes] = l.split(',').to_h { |m| [m, JitFuzz::MODES.fetch(m)] } }
      o.on('--mode NAME_SPEC') { |s| n, spec = s.split('=', 2); opts[:modes][n] = spec.to_s }
      o.on('--out DIR') { |d| opts[:out] = d }
      o.on('--no-shrink') { opts[:shrink] = false }
    end.parse!
    opts[:tree] = ARGV.shift or abort 'usage: jit-fuzz.rb run [options] TREE'
    abort 'jit-fuzz: --seed is 0 or more (it names the module U<seed>_<unit>)' if opts[:seed] < 0
    %i[count batch units jobs].each { |k| abort "jit-fuzz: --#{k} must be at least 1" if opts[k] < 1 }
    opts[:out] ||= Dir.mktmpdir('jit-fuzz-')
    puts "# out: #{opts[:out]}"
    found = JitFuzz::Runner.new(opts).go
    exit(found.empty? ? 0 : 1)
  when 'shrink'
    spec = JitFuzz::MODES['jit']
    kind = 'jit'
    OptionParser.new do |o|
      o.on('--mode NAME') { |v| spec = JitFuzz::MODES.fetch(v) { abort "jit-fuzz: no mode #{v}; --spec SPEC for another" } }
      o.on('--spec SPEC') { |v| spec = v }
      o.on('--all') { kind = 'all' }
    end.parse!
    tree, file = ARGV
    dir = Dir.mktmpdir('jit-fuzz-shrink-')
    sh = JitFuzz::Shrinker.new(File.realpath(tree), spec, kind, dir)
    abort 'jit-fuzz: the program does not differ that way to begin with' unless sh.interesting?(File.read(file))
    print sh.shrink(File.read(file))
  when 'check'
    tree = ARGV.shift or abort 'usage: jit-fuzz.rb check TREE [FILE...]'
    exit(JitFuzz.check(File.realpath(tree), ARGV, JitFuzz::MODES) == 0 ? 0 : 1)
  else
    abort File.read(__FILE__).lines.drop(10).take(13).map { |l| l.sub(/\A# ?/, '') }.join
  end
end
