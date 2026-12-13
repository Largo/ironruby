# The neighbours of searching a String (ledger gap 21, second branch): count, scan, split, tr,
# delete, squeeze, end_with?, rindex, partition and the Regexp entry points on the Strings ordinary
# code has - a line of 60 characters, ASCII (a) and UTF-8 with non-ASCII characters (u) - and on
# 10 KB (the names ending in 10k); and `case`/`when` over Integers, Symbols, Strings, classes and
# ranges in a method. ns per call of a method on H, the caller a `while` loop; the sum of the
# results is the checksum.
#
#   ruby Util/perf/ab.rb -i Util/bench/strsearch2-shapes.rb "base=env IR_CONFIG=Release ../wt-base/ir.sh" \
#        "new=env IR_CONFIG=Release ./ir.sh" -- count1_a split1_a tr1_a
#   ruby Util/bench/strsearch2-shapes.rb --list
#
# The methods are written out, one per shape (a method made by define_method costs more than what
# is measured). Controls: size, eq.
$stdout.sync = true

LINE_A = "alpha,beta,gamma delta,epsilon-zeta eta_theta,iota kappa,lambda"
LINE_U = "älpha,béta,gamma délta,epsilon-zêta eta_thêta,iota kappa,lambdà"
BIG_A = ("abcdefghi\n" * 1000)
BIG_U = ("abcdéfghî\n" * 1000)
C1 = "a"
CN = "\n"
CSET = "aeiou"
CRANGE = "a-f"
COMMA = ","
COMMASP = ", "
SPACE = " "
DASH = "-"
UNDER = "_"
TRFROM = "a-y"
TRTO = "b-z"
LAMBDA = "lambda"
KAPPA = "kappa"
RE_W = /\w+/
RE_COMMA = /,/
RE_KAPPA = /kappa/
RE_END = /lambd.\z/
RE_CLASS = /[-_]/
RE_NUM = /\d+/

class Kase1; end
class Kase2; end
class Kase3; end

class H
  def initialize
    @a = LINE_A.dup
    @u = LINE_U.dup
    @biga = BIG_A.dup
    @bigu = BIG_U.dup
    @other = LINE_A.dup
    @ints = [1, 5, 9, 42, 7]
    @syms = [:alpha, :delta, :omega, :beta, :gamma]
    @strs = ["get", "put", "zzz", "post", "delete"].map(&:dup)
    @objs = [1, "s", :y, 2.5, nil, [1], Kase3.new]
    @rng = [3, 15, 150, 1500, -4]
  end

  def count1_a = @a.count(C1)
  def count1_u = @u.count(C1)
  def countset_a = @a.count(CSET)
  def countset_u = @u.count(CSET)
  def countrange_a = @a.count(CRANGE)
  def countnl_a10k = @biga.count(CN)
  def countnl_u10k = @bigu.count(CN)
  def scanstr_a = @a.scan(COMMA).size
  def scanstr_u = @u.scan(COMMA).size
  def scanre_a = @a.scan(RE_W).size
  def scanre_u = @u.scan(RE_W).size
  def split1_a = @a.split(COMMA).size
  def split1_u = @u.split(COMMA).size
  def splitsp_a = @a.split(SPACE).size
  def splitsp_u = @u.split(SPACE).size
  def splitnil_a = @a.split.size
  def splitnil_u = @u.split.size
  def split2_a = @a.split(COMMASP).size
  def splitre_a = @a.split(RE_COMMA).size
  def splitre_u = @u.split(RE_COMMA).size
  def splitlim_a = @a.split(COMMA, 2).size
  def splitnl_a10k = @biga.split(CN).size
  def splitnl_u10k = @bigu.split(CN).size
  def lines_a10k = @biga.lines.size
  def eachline_a10k = (c = 0; @biga.each_line { |l| c += 1 }; c)
  def tr1_a = @a.tr(DASH, UNDER).size
  def tr1_u = @u.tr(DASH, UNDER).size
  def trrange_a = @a.tr(TRFROM, TRTO).size
  def trrange_u = @u.tr(TRFROM, TRTO).size
  def delete1_a = @a.delete(DASH).size
  def delete1_u = @u.delete(DASH).size
  def squeeze_a = @a.squeeze.size
  def squeeze1_a = @a.squeeze(SPACE).size
  def ew_a = (@a.end_with?(LAMBDA) ? 1 : 0)
  def ew_u = (@u.end_with?(KAPPA) ? 1 : 0)
  def ridx1_a = (@a.rindex(COMMA) || -1)
  def ridx1_u = (@u.rindex(COMMA) || -1)
  def idx1_a = (@a.index(DASH) || -1)
  def idx1_u = (@u.index(DASH) || -1)
  def idxoff_a = (@a.index(COMMA, 12) || -1)
  def idxoff_u = (@u.index(COMMA, 12) || -1)
  def inc_a = (@a.include?(KAPPA) ? 1 : 0)
  def inc_u = (@u.include?(KAPPA) ? 1 : 0)
  def part_a = @a.partition(DASH)[0].size
  def part_u = @u.partition(DASH)[0].size
  def rpart_a = @a.rpartition(COMMA)[2].size
  def mp_a = (RE_KAPPA.match?(@a) ? 1 : 0)
  def mp_u = (RE_KAPPA.match?(@u) ? 1 : 0)
  def smp_a = (@a.match?(RE_KAPPA) ? 1 : 0)
  def tilde_a = (RE_KAPPA =~ @a || -1)
  def tilde_u = (RE_KAPPA =~ @u || -1)
  def stilde_a = (@a =~ RE_CLASS || -1)
  def stilde_u = (@u =~ RE_CLASS || -1)
  def mpend_a = (RE_END.match?(@a) ? 1 : 0)
  def mpend_u = (RE_END.match?(@u) ? 1 : 0)
  def mpnum_a = (RE_NUM.match?(@a) ? 1 : 0)
  def mpnum_u = (RE_NUM.match?(@u) ? 1 : 0)
  def match_a = ((m = RE_KAPPA.match(@a)) ? m.begin(0) : -1)
  def match_u = ((m = RE_KAPPA.match(@u)) ? m.begin(0) : -1)
  def sub_a = @a.sub(RE_KAPPA, LAMBDA).size
  def gsubstr_a = @a.gsub(COMMA, SPACE).size
  def gsubstr_u = @u.gsub(COMMA, SPACE).size
  def size = @a.size
  def eq = (@a == @other ? 1 : 0)

  def kint(x)
    case x
    when 1 then 10
    when 5 then 20
    when 9 then 30
    when 42 then 40
    else 50
    end
  end
  def ksym(x)
    case x
    when :alpha then 1
    when :beta then 2
    when :gamma then 3
    when :delta then 4
    else 5
    end
  end
  def kstr(x)
    case x
    when "get" then 1
    when "put" then 2
    when "post" then 3
    when "delete" then 4
    else 5
    end
  end
  def kclass(x)
    case x
    when Integer then 1
    when String then 2
    when Symbol then 3
    when Float then 4
    when nil then 5
    when Array then 6
    else 7
    end
  end
  def krange(x)
    case x
    when 0..9 then 1
    when 10..99 then 2
    when 100..999 then 3
    when 1000.. then 4
    else 5
    end
  end
  def kmulti(x)
    case x
    when 1, 2, 3 then 1
    when 5, 7 then 2
    when 9, 42 then 3
    else 4
    end
  end
  def knone(x)
    if x == 1 then 10
    elsif x == 5 then 20
    elsif x == 9 then 30
    elsif x == 42 then 40
    else 50
    end
  end
  def kint_all = (a = @ints; kint(a[0]) + kint(a[1]) + kint(a[2]) + kint(a[3]) + kint(a[4]))
  def ksym_all = (a = @syms; ksym(a[0]) + ksym(a[1]) + ksym(a[2]) + ksym(a[3]) + ksym(a[4]))
  def kstr_all = (a = @strs; kstr(a[0]) + kstr(a[1]) + kstr(a[2]) + kstr(a[3]) + kstr(a[4]))
  def kclass_all = (a = @objs; kclass(a[0]) + kclass(a[1]) + kclass(a[2]) + kclass(a[3]) + kclass(a[4]) + kclass(a[5]) + kclass(a[6]))
  def krange_all = (a = @rng; krange(a[0]) + krange(a[1]) + krange(a[2]) + krange(a[3]) + krange(a[4]))
  def kmulti_all = (a = @ints; kmulti(a[0]) + kmulti(a[1]) + kmulti(a[2]) + kmulti(a[3]) + kmulti(a[4]))
  def knone_all = (a = @ints; knone(a[0]) + knone(a[1]) + knone(a[2]) + knone(a[3]) + knone(a[4]))
end

def cpu; File.read("/proc/thread-self/schedstat").to_i / 1e9; end
# INSTR=1 (Util/perf/ab.rb -i) adds a column: the instructions of a call, from the least of the
# seven sections as the time is. See Util/perf/instructions.rb.
INSTR = ENV["INSTR"] && (require_relative "../perf/instructions"; Instructions.open || warn("no instruction counter (perf_event_open)"))
def t(name, n)
  return puts(name) if ARGV == ['--list']
  return unless ARGV.empty? || ARGV.include?(name)
  best = 1e9; fewest = nil; counted = !!INSTR; sum = nil
  7.times do
    c0 = INSTR && INSTR.read; t0 = cpu; sum = yield n; d = cpu - t0; c1 = INSTR && INSTR.read
    best = d if d < best
    if c0 && c1 then c = c1 - c0; fewest = c if fewest.nil? || c < fewest else counted = false end
  end
  printf "%-16s %9.1f ns  %d%s\n", name, best * 1e9 / n, sum, counted ? format("  %.1f instr", fewest.to_f / n) : ""
end
h = H.new
# a shape on a line takes 50 ns to 2 us, one over 10 KB up to 100 us
N = (ENV["N"] || 500_000).to_i
BIGN = [N / 100, 1].max

t("count1_a", N) { |n| i = 0; s = 0; while i < n; s += h.count1_a; i += 1; end; s }
t("count1_u", N) { |n| i = 0; s = 0; while i < n; s += h.count1_u; i += 1; end; s }
t("countset_a", N) { |n| i = 0; s = 0; while i < n; s += h.countset_a; i += 1; end; s }
t("countset_u", N) { |n| i = 0; s = 0; while i < n; s += h.countset_u; i += 1; end; s }
t("countrange_a", N) { |n| i = 0; s = 0; while i < n; s += h.countrange_a; i += 1; end; s }
t("countnl_a10k", BIGN) { |n| i = 0; s = 0; while i < n; s += h.countnl_a10k; i += 1; end; s }
t("countnl_u10k", BIGN) { |n| i = 0; s = 0; while i < n; s += h.countnl_u10k; i += 1; end; s }
t("scanstr_a", N) { |n| i = 0; s = 0; while i < n; s += h.scanstr_a; i += 1; end; s }
t("scanstr_u", N) { |n| i = 0; s = 0; while i < n; s += h.scanstr_u; i += 1; end; s }
t("scanre_a", N) { |n| i = 0; s = 0; while i < n; s += h.scanre_a; i += 1; end; s }
t("scanre_u", N) { |n| i = 0; s = 0; while i < n; s += h.scanre_u; i += 1; end; s }
t("split1_a", N) { |n| i = 0; s = 0; while i < n; s += h.split1_a; i += 1; end; s }
t("split1_u", N) { |n| i = 0; s = 0; while i < n; s += h.split1_u; i += 1; end; s }
t("splitsp_a", N) { |n| i = 0; s = 0; while i < n; s += h.splitsp_a; i += 1; end; s }
t("splitsp_u", N) { |n| i = 0; s = 0; while i < n; s += h.splitsp_u; i += 1; end; s }
t("splitnil_a", N) { |n| i = 0; s = 0; while i < n; s += h.splitnil_a; i += 1; end; s }
t("splitnil_u", N) { |n| i = 0; s = 0; while i < n; s += h.splitnil_u; i += 1; end; s }
t("split2_a", N) { |n| i = 0; s = 0; while i < n; s += h.split2_a; i += 1; end; s }
t("splitre_a", N) { |n| i = 0; s = 0; while i < n; s += h.splitre_a; i += 1; end; s }
t("splitre_u", N) { |n| i = 0; s = 0; while i < n; s += h.splitre_u; i += 1; end; s }
t("splitlim_a", N) { |n| i = 0; s = 0; while i < n; s += h.splitlim_a; i += 1; end; s }
t("splitnl_a10k", BIGN) { |n| i = 0; s = 0; while i < n; s += h.splitnl_a10k; i += 1; end; s }
t("splitnl_u10k", BIGN) { |n| i = 0; s = 0; while i < n; s += h.splitnl_u10k; i += 1; end; s }
t("lines_a10k", BIGN) { |n| i = 0; s = 0; while i < n; s += h.lines_a10k; i += 1; end; s }
t("eachline_a10k", BIGN) { |n| i = 0; s = 0; while i < n; s += h.eachline_a10k; i += 1; end; s }
t("tr1_a", N) { |n| i = 0; s = 0; while i < n; s += h.tr1_a; i += 1; end; s }
t("tr1_u", N) { |n| i = 0; s = 0; while i < n; s += h.tr1_u; i += 1; end; s }
t("trrange_a", N) { |n| i = 0; s = 0; while i < n; s += h.trrange_a; i += 1; end; s }
t("trrange_u", N) { |n| i = 0; s = 0; while i < n; s += h.trrange_u; i += 1; end; s }
t("delete1_a", N) { |n| i = 0; s = 0; while i < n; s += h.delete1_a; i += 1; end; s }
t("delete1_u", N) { |n| i = 0; s = 0; while i < n; s += h.delete1_u; i += 1; end; s }
t("squeeze_a", N) { |n| i = 0; s = 0; while i < n; s += h.squeeze_a; i += 1; end; s }
t("squeeze1_a", N) { |n| i = 0; s = 0; while i < n; s += h.squeeze1_a; i += 1; end; s }
t("ew_a", N) { |n| i = 0; s = 0; while i < n; s += h.ew_a; i += 1; end; s }
t("ew_u", N) { |n| i = 0; s = 0; while i < n; s += h.ew_u; i += 1; end; s }
t("ridx1_a", N) { |n| i = 0; s = 0; while i < n; s += h.ridx1_a; i += 1; end; s }
t("ridx1_u", N) { |n| i = 0; s = 0; while i < n; s += h.ridx1_u; i += 1; end; s }
t("idx1_a", N) { |n| i = 0; s = 0; while i < n; s += h.idx1_a; i += 1; end; s }
t("idx1_u", N) { |n| i = 0; s = 0; while i < n; s += h.idx1_u; i += 1; end; s }
t("idxoff_a", N) { |n| i = 0; s = 0; while i < n; s += h.idxoff_a; i += 1; end; s }
t("idxoff_u", N) { |n| i = 0; s = 0; while i < n; s += h.idxoff_u; i += 1; end; s }
t("inc_a", N) { |n| i = 0; s = 0; while i < n; s += h.inc_a; i += 1; end; s }
t("inc_u", N) { |n| i = 0; s = 0; while i < n; s += h.inc_u; i += 1; end; s }
t("part_a", N) { |n| i = 0; s = 0; while i < n; s += h.part_a; i += 1; end; s }
t("part_u", N) { |n| i = 0; s = 0; while i < n; s += h.part_u; i += 1; end; s }
t("rpart_a", N) { |n| i = 0; s = 0; while i < n; s += h.rpart_a; i += 1; end; s }
t("mp_a", N) { |n| i = 0; s = 0; while i < n; s += h.mp_a; i += 1; end; s }
t("mp_u", N) { |n| i = 0; s = 0; while i < n; s += h.mp_u; i += 1; end; s }
t("smp_a", N) { |n| i = 0; s = 0; while i < n; s += h.smp_a; i += 1; end; s }
t("tilde_a", N) { |n| i = 0; s = 0; while i < n; s += h.tilde_a; i += 1; end; s }
t("tilde_u", N) { |n| i = 0; s = 0; while i < n; s += h.tilde_u; i += 1; end; s }
t("stilde_a", N) { |n| i = 0; s = 0; while i < n; s += h.stilde_a; i += 1; end; s }
t("stilde_u", N) { |n| i = 0; s = 0; while i < n; s += h.stilde_u; i += 1; end; s }
t("mpend_a", N) { |n| i = 0; s = 0; while i < n; s += h.mpend_a; i += 1; end; s }
t("mpend_u", N) { |n| i = 0; s = 0; while i < n; s += h.mpend_u; i += 1; end; s }
t("mpnum_a", N) { |n| i = 0; s = 0; while i < n; s += h.mpnum_a; i += 1; end; s }
t("mpnum_u", N) { |n| i = 0; s = 0; while i < n; s += h.mpnum_u; i += 1; end; s }
t("match_a", N) { |n| i = 0; s = 0; while i < n; s += h.match_a; i += 1; end; s }
t("match_u", N) { |n| i = 0; s = 0; while i < n; s += h.match_u; i += 1; end; s }
t("sub_a", N) { |n| i = 0; s = 0; while i < n; s += h.sub_a; i += 1; end; s }
t("gsubstr_a", N) { |n| i = 0; s = 0; while i < n; s += h.gsubstr_a; i += 1; end; s }
t("gsubstr_u", N) { |n| i = 0; s = 0; while i < n; s += h.gsubstr_u; i += 1; end; s }
t("size", N) { |n| i = 0; s = 0; while i < n; s += h.size; i += 1; end; s }
t("eq", N) { |n| i = 0; s = 0; while i < n; s += h.eq; i += 1; end; s }
t("kint", N) { |n| i = 0; s = 0; while i < n; s += h.kint_all; i += 1; end; s }
t("ksym", N) { |n| i = 0; s = 0; while i < n; s += h.ksym_all; i += 1; end; s }
t("kstr", N) { |n| i = 0; s = 0; while i < n; s += h.kstr_all; i += 1; end; s }
t("kclass", N) { |n| i = 0; s = 0; while i < n; s += h.kclass_all; i += 1; end; s }
t("krange", N) { |n| i = 0; s = 0; while i < n; s += h.krange_all; i += 1; end; s }
t("kmulti", N) { |n| i = 0; s = 0; while i < n; s += h.kmulti_all; i += 1; end; s }
t("knone", N) { |n| i = 0; s = 0; while i < n; s += h.knone_all; i += 1; end; s }
