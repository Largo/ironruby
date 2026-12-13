# Differential matrix for the neighbours of searching a String that perf/strsearch2 (the second
# branch of that name, ledger gap 21) answers in C# without the caller's scope: #partition and
# #rpartition with a String separator, #end_with?, #count, #tr, #tr_s, #delete and #squeeze with
# short sets, and String#==/#eql?/#=== between Strings of every content kind.
#
#   ruby    Util/string-search2-matrix.rb > /tmp/strsearch2.mri
#   ./ir.sh Util/string-search2-matrix.rb > /tmp/strsearch2.ir
#   diff -u /tmp/strsearch2.mri /tmp/strsearch2.ir
#
# The receivers are those of Util/string-search-matrix.rb (ASCII, UTF-8 with two- and three-byte
# characters, one above U+FFFF, BINARY with high bytes, broken UTF-8, US-ASCII, EUC-JP, Shift_JIS,
# UTF-16LE, empty), each in the content kinds a String can be in here, a subclass and a frozen one.
# A row prints the answer with the class, encoding and frozenness of every String in it, whether
# the separator in the answer is the argument itself, and $~ after the call ("kept" when the call
# left it alone); or the exception's class and message.

def desc(v)
  case v
  when String then "#{v.inspect}<#{v.class} #{v.encoding}#{v.frozen? ? ' frozen' : ''}>"
  when Array then "[" + v.map { |x| desc(x) }.join(", ") + "]"
  when MatchData then "#<MatchData #{v[0].inspect} #{v.begin(0)}>"
  else v.inspect
  end
end

SENTINEL = /sentinel/
def try(label)
  v, before, after = yield
  m = after.equal?(before) ? "kept" : (after ? after.begin(0).inspect : "nil")
  puts "#{label}\t#{desc(v)}\t$~=#{m}"
rescue Exception => e
  puts "#{label}\t#{e.class}: #{e.message}"
end

class SubStr < String; end
class ToStr; def initialize(s) = @s = s; def to_str = @s; end

def kinds(base)
  out = {}
  out[:lit] = base.dup
  b = String.new(encoding: base.encoding); base.each_char { |c| b << c }; out[:built] = b
  out[:slice] = ("_".encode(base.encoding) + base)[1..]
  out[:forced] = base.b.force_encoding(base.encoding)
  ix = base.dup; ix[0] if ix.size > 0; ix.size; out[:indexed] = ix
  out[:sub] = SubStr.new(base)
  out[:frozen] = base.dup.freeze
  out
end

RECEIVERS = {
  ascii:  'ab"cd-ab"cd  q"z end',
  utf8:   'éa"日cd-é"b  q"z fin',
  astral: "😀a\"𝒳c-q\"z  😀\"",
  binary: "ab\"\xE9\xFFcd-\xE9\"q\"z".b,
  broken: "ab\"\xE9cd-q\"z \xFF\"".dup.force_encoding("UTF-8"),
  broken_tail: "ab\"cd\xE3\x81".dup.force_encoding("UTF-8"),
  usascii: 'ab"cd-q"z'.dup.force_encoding("US-ASCII"),
  eucjp:  "a\"\xA4\xA2\"q\"z\xA4\xA2".dup.force_encoding("EUC-JP"),
  sjis:   "Abc\x83\x41".dup.force_encoding("Shift_JIS"),
  utf16:  'a"b q"z'.encode("UTF-16LE"),
  one:    '"',
  empty:  "",
}

NEEDLES = {
  q1: '"', q3: 'q"z', none: '#', empty: "", dash: "-", tail1: "d", z: "z",
  nonascii: "é", kanji: "日", astral: "😀", bin1: '"'.b, binhi: "\xE9".b, bincont: "\xA9".b,
  broken: "\xE9".dup.force_encoding("UTF-8"), cont: "\x81".dup.force_encoding("UTF-8"),
  eucjp: "\xA4\xA2".dup.force_encoding("EUC-JP"), euctrail: "\xA2".dup.force_encoding("EUC-JP"),
  sjis_a: "A".dup.force_encoding("Shift_JIS"), utf16: '"'.encode("UTF-16LE"),
  usascii: '"'.dup.force_encoding("US-ASCII"), tostr: ToStr.new('"'), sub: SubStr.new('q"z'),
  frozen: '"'.freeze, nil: nil, int: 1, sym: :a,
}

# the sets #count, #delete, #squeeze and #tr read: one character, a range, a negation, the
# characters that are special only in some places, and the ones that are not sets at all
SETS = {
  q1: '"', a: "a", dash: "-", caret: "^", bslash: "\\", range: "a-c", neg: "^a", negq: '^"',
  two: 'a"', esc: "\\-", escq: '\\"', empty: "", nonascii: "é", kanji: "日", astral: "😀",
  urange: "é-日", bin1: '"'.b, binhi: "\xE9".b, broken: "\xE9".dup.force_encoding("UTF-8"),
  eucjp: "\xA4\xA2".dup.force_encoding("EUC-JP"), utf16: '"'.encode("UTF-16LE"),
  usascii: '"'.dup.force_encoding("US-ASCII"), space: " ", tostr: ToStr.new('"'), sub: SubStr.new('"'),
  nil: nil, int: 1, badrange: "c-a",
}
TR_TO = { under: "_", q: "'", empty: "", two: "xy", range: "A-C", nonascii: "é", astral: "😀",
          bin: "_".b, binhi: "\xE9".b, caret: "^", dash: "-", tostr: ToStr.new("_"), nil: nil,
          broken: "\xE9".dup.force_encoding("UTF-8"), utf16: "_".encode("UTF-16LE") }

RECEIVERS.each do |rname, base|
  kinds(base).each do |kname, s|
    puts "== #{rname}/#{kname} #{s.encoding} valid=#{s.valid_encoding?} size=#{s.size} bytesize=#{s.bytesize}"
    NEEDLES.each do |nname, n|
      try("partition(#{nname})") { "sentinel" =~ SENTINEL; b = $~; r = s.partition(n); [[r, r[1].equal?(n), r[0].equal?(s)], b, $~] }
      try("rpartition(#{nname})") { "sentinel" =~ SENTINEL; b = $~; r = s.rpartition(n); [[r, r[1].equal?(n), r[2].equal?(s)], b, $~] }
      try("end_with?(#{nname})") { "sentinel" =~ SENTINEL; b = $~; [s.end_with?(n), b, $~] }
      try("s == #{nname}") { "sentinel" =~ SENTINEL; b = $~; [[s == n, s.eql?(n), s === n, s != n], b, $~] }
    end
    try("end_with?()") { "sentinel" =~ SENTINEL; b = $~; [s.end_with?, b, $~] }
    try("end_with?(#, z, \")") { "sentinel" =~ SENTINEL; b = $~; [s.end_with?("#", "z", '"'), b, $~] }
    try("end_with?(#, nil)") { "sentinel" =~ SENTINEL; b = $~; [s.end_with?("#", nil), b, $~] }
    try("end_with?(self)") { "sentinel" =~ SENTINEL; b = $~; [s.end_with?(s), b, $~] }
    try("end_with?(dup)") { "sentinel" =~ SENTINEL; b = $~; [s.end_with?(s.dup), b, $~] }
    try("end_with?(tail)") { "sentinel" =~ SENTINEL; b = $~; [s.end_with?(s.byteslice(1..) || ""), b, $~] }
    try("s == dup") { "sentinel" =~ SENTINEL; b = $~; d = s.dup; [[s == d, s.eql?(d), s === d, s == s, d == s], b, $~] }
    try("s == dup.b") { "sentinel" =~ SENTINEL; b = $~; d = s.b; [[s == d, s.eql?(d), d == s], b, $~] }
    try("s == built") { "sentinel" =~ SENTINEL; b = $~; d = String.new(encoding: s.encoding); s.each_char { |c| d << c }; [[s == d, s.eql?(d), d == s], b, $~] }
    try("s == dup+x") { "sentinel" =~ SENTINEL; b = $~; d = s.b + "x".b; [[s == d, s.eql?(d), d == s], b, $~] }
    try("s == chop") { "sentinel" =~ SENTINEL; b = $~; d = s.b.chop; [[s == d, d == s], b, $~] }
    try("partition(//)") { "sentinel" =~ SENTINEL; b = $~; [s.partition(/"/), b, $~] }
    try("rpartition(//)") { "sentinel" =~ SENTINEL; b = $~; [s.rpartition(/"/), b, $~] }
    try("partition()") { "sentinel" =~ SENTINEL; b = $~; [s.partition, b, $~] }
    SETS.each do |cname, c|
      try("count(#{cname})") { "sentinel" =~ SENTINEL; b = $~; [s.count(c), b, $~] }
      try("delete(#{cname})") { "sentinel" =~ SENTINEL; b = $~; r = s.delete(c); [[r, r.equal?(s)], b, $~] }
      try("squeeze(#{cname})") { "sentinel" =~ SENTINEL; b = $~; r = s.squeeze(c); [[r, r.equal?(s)], b, $~] }
      try("delete!(#{cname})") { "sentinel" =~ SENTINEL; b = $~; d = s.frozen? ? s : s.dup; r = d.delete!(c); [[r, r.equal?(d), d], b, $~] }
      TR_TO.each do |tname, t|
        try("tr(#{cname}, #{tname})") { "sentinel" =~ SENTINEL; b = $~; r = s.tr(c, t); [[r, r.equal?(s)], b, $~] }
        try("tr_s(#{cname}, #{tname})") { "sentinel" =~ SENTINEL; b = $~; [s.tr_s(c, t), b, $~] }
        try("tr!(#{cname}, #{tname})") { "sentinel" =~ SENTINEL; b = $~; d = s.frozen? ? s : s.dup; r = d.tr!(c, t); [[r, r.equal?(d), d], b, $~] }
      end
    end
    try("count()") { "sentinel" =~ SENTINEL; b = $~; [s.count, b, $~] }
    try("count(a-z, ^b)") { "sentinel" =~ SENTINEL; b = $~; [s.count("a-z", "^b"), b, $~] }
    try("count(\", \")") { "sentinel" =~ SENTINEL; b = $~; [s.count('"', '"'), b, $~] }
    try("squeeze()") { "sentinel" =~ SENTINEL; b = $~; [s.squeeze, b, $~] }
    try("delete()") { "sentinel" =~ SENTINEL; b = $~; [s.delete, b, $~] }
    try("tr(a)") { "sentinel" =~ SENTINEL; b = $~; [s.tr("a"), b, $~] }
  end
end

puts "== what the answer shares with the receiver"
s = +'ab"cd'
q = +'"'
r = s.partition(q)
r[0] << "X"; r[1] << "Y"; r[2] << "Z"
puts desc([s, q, r])
s = +'ab"cd'
q = +'"'
r = s.rpartition(q)
r[0] << "X"; r[1] << "Y"; r[2] << "Z"
puts desc([s, q, r])
r = s.partition("#"); r[0] << "X"; r[1] << "Y"; r[2] << "Z"; puts desc([s, r])
r = s.rpartition("#"); r[0] << "X"; r[1] << "Y"; r[2] << "Z"; puts desc([s, r])
t = s.tr('"', "'"); t << "!"; puts desc([s, t])
t = s.tr("#", "'"); t << "!"; puts desc([s, t])
puts desc(["a-b-c".tr("-", "_"), "a-b-c".tr("-", "é"), "a-b-c".b.tr("-", "\xE9".b), "aéb".tr("é", "-"), "a-b".tr("-", "")])
puts desc(["hello".count("l"), "hello".count("lo"), "héllo".count("é"), "he-llo".count("-"), "he^llo".count("^"), "he\\llo".count("\\")])
class String; alias __old_index index; def index(*) = raise("index called"); def rindex(*) = raise("rindex called"); end
begin
  puts desc(['ab"cd'.partition('"'), 'ab"cd'.rpartition('"')])
rescue => e
  puts "redefined index: #{e.message}"
end
