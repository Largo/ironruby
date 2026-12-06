# Differential matrix for a method that runs in a light frame with a match sink and reads its own $~ ($~, $1..$9, $&,
# $`, $', $+, defined?($1)): MethodDefinition.IsMatchSink with IR_LIGHT_MATCH_READ, LightFrameRewriter's reads of
# the frame's $~ (from its scope if it has made one, else from its sink, else nil). CRuby's rules, which each row checks:
#
# - $~ is the frame's own: nil when the method starts, whatever its caller's is; a match sets it, a failed one clears it;
#   the method's match leaves its caller's $~ as it was;
# - a call in between (a method of the receiver's own =~, a recursive call, a method that matches) does not change it;
# - a call that needs the frame's scope (local_variables, a refined =~) makes it, and the reads after it see the same $~;
# - a TracePoint's binding reads the frame's $~; per thread too;
# - `$~' is a global variable that `alias $~ $x' rebinds (RubyOps.IsLightMatchGlobal): the last rows, since it stays so.
#
# Every method is called hot (N times) so that its sites are bound and compiled, then once more for the row.
#
#   ruby Util/light-match-read-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/light-match-read-matrix.rb > /tmp/ir.txt && diff /tmp/mri.txt /tmp/ir.txt
#   IR_LIGHT_MATCH_READ=1 ./ir.sh Util/light-match-read-matrix.rb > /tmp/on.txt && diff /tmp/mri.txt /tmp/on.txt   # the switch is off by default
#
# Every row must match, and the last line be `end'.

$stdout.sync = true
N = 2000

def row(name, value)
  puts "#{name}: #{value.inspect}"
end

def hot(n = N)
  r = nil
  n.times { r = yield }
  r
end

class OwnEq
  def =~(other) = 42
end

module RefineEq
  refine String do
    def =~(other) = :refined
  end
end

class Reads
  def group(s) = (s =~ /(b+)(c)?/ ? [$1, $2, $3] : :none)
  def all(s) = (s =~ /(b+)/ ? [$~.class, $~[0], $&, $`, $', $+, $1] : [$~, $&, $`, $', $+, $1])
  def before(s)
    early = [$~, $1]
    s =~ /(b)/
    [early, $1]
  end
  def twice(s, t)
    s =~ /(b+)/
    first = $1
    t =~ /(c+)/
    [first, $1]
  end
  def defined_group(s)
    s =~ /(b)/
    [defined?($1), defined?($2), defined?($~)]
  end
  def match_m(s) = (s.match(/(b+)/) ? $1 : nil)
  def treq(s) = (/(b+)/ === s ? $1 : nil)
  def kase(s)
    case s
    when /(z)/ then [:z, $1]
    when /(b+)/ then [:b, $1]
    else [:none, $~]
    end
  end
  def gsub_then(s)
    r = s.gsub(/(b)/, "x")
    [r, $~ && $~[0], $1]
  end
  def gsub_hash_then(s)
    r = s.gsub(/(b)/, "b" => "y")
    [r, $1]
  end
  def sub_then(s) = [s.sub(/(b)/, "x"), $1]
  def scan_then(s) = [s.scan(/(b)/), $1, $~ && $~.begin(0)]
  def split_then(s) = [s.split(/(b)/), $~ && $~[0]]
  def index_then(s) = [s.index(/(b)/), $1]
  def slice_then(s) = [s[/(b+)/], $1]
  def start_then(s) = [s.start_with?(/(a)/), $1]
  def partition_then(s) = [s.partition(/(b)/), $1]
  def symbol_then(s) = [s.to_sym =~ /(b)/, $1]
  def regexp_then(s) = [/(b)/.match?(s), /(b+)/ =~ s, $1]
  def receiver_any(x) = [x =~ /(b)/, $1]
  def own_eq(o, s)
    s =~ /(b+)/
    r = o =~ /(z)/
    [r, $1]
  end
  def recurse(s, depth)
    s =~ /(b+)/
    inner = depth > 0 ? recurse("c" + "b" * depth, depth - 1) : nil
    [$1, inner]
  end
  def calls_matcher(s)
    s =~ /(b+)/
    Helper.matches("zzz")
    $1
  end
  def lv(s)
    s =~ /(b+)/
    names = local_variables
    t = s + "c"
    t =~ /(b+c)/
    [names, $1]
  end
  def lv_then_read(s)
    s =~ /(b+)/
    local_variables
    $1
  end
  def in_loop(list)
    out = []
    i = 0
    while i < list.size
      out << $1 if list[i] =~ /(\d+)/
      i += 1
    end
    out
  end
  def interp(s) = (s =~ /(b+)/ ? "got #{$1}" : "none")
  def raises(s)
    s =~ /(b+)/
    raise ArgumentError, $1
  end
  def clears(s)
    s =~ /(b+)/
    s =~ /(z)/
    [$~, $1]
  end
  def assign_nil(s)
    s =~ /(b+)/
    $~ = nil
    $1
  end
  def paused(s)
    s =~ /(b+)/
    Fiber.yield
    $1
  end
  def tilde(s) = (s =~ /(b+)/ ? [$~.class, $~.pre_match, $~[1]] : $~)
  def tilde_before(s)
    early = $~
    s =~ /b/
    [early, $~ && $~[0]]
  end
  def tilde_md(s)
    s.match(/(b+)/)
    $~
  end
  def tilde_write(s)
    s =~ /(b+)/
    $~ = nil
    [$~, $1]
  end
  def tilde_masgn(s)
    s =~ /(b+)/
    a, $~ = 1, nil
    [a, $~]
  end
  def tilde_rescue(s)
    s =~ /(b+)/
    begin
      raise "x"
    rescue => $~
      :unreached
    end
  rescue TypeError => e
    e.class
  end
  def tilde_defined(s)
    s =~ /b/
    [defined?($~), $~.nil?]
  end
  def mutated(s)
    s =~ /(b+)/
    s.replace("zzz")
    [$1, $~.pre_match]
  end
end

module Helper
  def self.matches(s) = (s =~ /(z)/ ? $1 : nil)
end

class Refined
  using RefineEq
  def eq(s) = [s =~ /(b)/, $1]
end

o = Reads.new

row "1 groups", [hot { o.group("abbc") }, o.group("abb"), o.group("xyz")]
row "2 all specials", [hot { o.all("abbc") }, o.all("xyz")]
"zz" =~ /(z)/
row "3 starts nil, caller kept", [hot { o.before("ab") }, $1]
row "4 two matches", hot { o.twice("abb", "xcc") }
row "4b second fails", o.twice("abb", "x")
row "5 defined?", [hot { o.defined_group("ab") }, o.defined_group("x")]
row "6 match", [hot { o.match_m("abb") }, o.match_m("x")]
row "7 ===", [hot { o.treq("abb") }, o.treq("x")]
row "8 when", [hot { o.kase("abb") }, o.kase("zz"), o.kase("q")]
row "9 gsub", [hot { o.gsub_then("abcb") }, o.gsub_then("x")]
row "9b gsub hash", hot { o.gsub_hash_then("abcb") }
row "10 sub", [hot { o.sub_then("abcb") }, o.sub_then("x")]
row "11 scan", [hot { o.scan_then("abcb") }, o.scan_then("x")]
row "12 split", [hot { o.split_then("abcb") }, o.split_then("x")]
row "13 index", [hot { o.index_then("abcb") }, o.index_then("x")]
row "14 []", [hot { o.slice_then("abb") }, o.slice_then("x")]
row "15 start_with?", [hot { o.start_then("ab") }, o.start_then("x")]
row "16 partition", hot { o.partition_then("abc") }
row "17 Symbol", hot { o.symbol_then("abc") }
row "18 Regexp", hot { o.regexp_then("abb") }
row "19 receivers", [hot { o.receiver_any("ab") }, o.receiver_any(:ab), (o.receiver_any(nil) rescue $!.class), o.receiver_any(OwnEq.new)]
row "20 own =~ between", hot { o.own_eq(OwnEq.new, "abb") }
row "21 recursion", hot { o.recurse("abbb", 2) }
row "22 a callee matches", hot { o.calls_matcher("abb") }
row "23 local_variables, then a match", hot { o.lv("abb") }
row "23b local_variables, then a read", hot { o.lv_then_read("abb") }
row "24 loop", hot { o.in_loop(["a1", "b", "c22"]) }
row "25 interpolation", [hot { o.interp("abb") }, o.interp("x")]
row "26 raise", hot { begin; o.raises("abb"); rescue ArgumentError => e; [e.message, $1]; end }
row "27 cleared", hot { o.clears("abb") }
row "28 $~ = nil", hot { o.assign_nil("abb") }
row "29 receiver mutated", hot { o.mutated(+"abb") }
row "30 refined =~", hot { Refined.new.eq("ab") }

seen = []
tp = TracePoint.new(:return) { |t| seen << t.binding.eval("$1") if t.method_id == :group }
hot(5) { o.group("abb") }
tp.enable { o.group("abbb") }
row "31 TracePoint binding", seen

seen = []
tp = TracePoint.new(:line) { |t| seen << t.binding.eval("$1") if t.method_id == :twice }
tp.enable { o.twice("abb", "xcc") }
row "32 TracePoint line", seen.compact.uniq

results = 4.times.map { |k| Thread.new { s = "a" + "b" * (k + 1); hot(500) { o.group(s) } } }.map(&:value)
row "33 threads", results

hot(5) { Fiber.new { o.paused("ab") }.tap(&:resume).resume }
f1 = Fiber.new { o.paused("abb") }
f2 = Fiber.new { o.paused("abbbb") }
f1.resume
f2.resume
row "34 fibers", [f1.resume, f2.resume]

row "36 $~", [hot { o.tilde("abbc") }, o.tilde("x")]
"zz" =~ /(z)/
row "37 $~ starts nil, caller kept", [hot { o.tilde_before("ab") }, $~[0]]
row "38 $~ after match", [hot { o.tilde_md("abb") }, o.tilde_md("x")]
row "39 $~ = nil", hot { o.tilde_write("abb") }
row "40 a, $~ =", hot { o.tilde_masgn("abb") }
row "41 rescue => $~", hot { o.tilde_rescue("abb") }
row "42 defined?($~)", [hot { o.tilde_defined("ab") }, o.tilde_defined("x")]
$aliased = :aliased
eval("alias $~ $aliased")
row "43 alias $~ $x, after hot", [(o.tilde("abbc") rescue $!.class), o.tilde_before("ab"), o.tilde_md("abb"), o.group("abb")]
row "35 after all, the caller's", $~ && $~[0]
puts "end"
