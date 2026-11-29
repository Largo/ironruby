# Differential matrix for a pattern whose Regexp is made anew each time it is used (`/a#{x}/', Regexp.new): its uses
# towards being compiled (RubyRegex.SharedRegex) are counted for all its Regexps together, and StringScanner's anchored
# form is shared by them, so the compile happens part way through each row below, with Regexps made before it still
# alive and in use. Each row prints the distinct results it saw over N fresh Regexps; they must be CRuby's.
#
#   ruby Util/regex-shared-tier-matrix.rb > mri.txt
#   ./ir.sh Util/regex-shared-tier-matrix.rb > ir.txt
#   diff mri.txt ir.txt
require 'strscan'

N = 12_000   # more than the threshold (RubyRegex.CompileThreshold) in every row

def t(label)
  print label.ljust(44), ' => '
  seen = []
  begin
    N.times do |i|
      v = yield i
      seen << v unless seen.include?(v)
    end
    puts seen.map(&:inspect).join(', ')[0, 400]
  rescue Exception => e
    puts "#{seen.map(&:inspect).join(', ')[0, 200]} then #{e.class}: #{e.message[0, 70]}"
  end
end

X = "b"
EXT = "c"
SUBJECTS = ["abc", "xxabcbc", "ab\ncab", "", "aBC", "ñabcñ", "ab\u{1F600}c"]

t("=~ and groups") { |i| s = SUBJECTS[i % 7]; r = (/(a)(#{X})/ =~ s); [r, $~ && $~.to_a, $`, $'] }
t("match? (no $~)") { |i| $~ = nil; [/a#{X}c/.match?(SUBJECTS[i % 7]), $~] }
t("match with pos") { |i| m = /#{X}(.)/.match(SUBJECTS[i % 7], i % 3); m && [m.begin(0), m[1]] }
t("named captures") { |i| m = /(?<first>a)(?<second>#{X})/.match(SUBJECTS[i % 7]); m && m.named_captures }
t("scan") { |i| SUBJECTS[i % 7].scan(/[a#{X}]/) }
t("gsub with block and $~") { |i| SUBJECTS[i % 7].gsub(/(#{X})/) { $1.upcase + $~.begin(0).to_s } }
t("split") { |i| SUBJECTS[i % 7].split(/#{X}/) }
t("/i") { |i| (/a#{X}c/i =~ SUBJECTS[i % 7]) }
t("/m dot over newline") { |i| /a.#{EXT}/m.match(SUBJECTS[i % 7]).to_a }
t("/x with a trailing comment") { |i| /a #{X} # comment/x.match(SUBJECTS[i % 7]).to_a }
t("Regexp.new string") { |i| Regexp.new("a" + X).match(SUBJECTS[i % 7]).to_a }
t("Regexp.new with timeout") { |i| Regexp.new("(a)" + X, timeout: 5).match(SUBJECTS[i % 7]).to_a }
t("two options, one source") { |i| r = (i.even? ? /A#{X}/i : /A#{X}/); (r =~ SUBJECTS[i % 7]) }
t("binary subject") { |i| (/\xff#{X}/n =~ "a\xffb".b) }
t("non-ASCII in pattern") { |i| /ñ#{X}/.match(SUBJECTS[i % 7]).to_a }
t("astral subject") { |i| /.#{EXT}/.match(SUBJECTS[i % 7]).to_a }
t("StringScanner#scan") { |i| ss = StringScanner.new(SUBJECTS[i % 7]); [ss.scan(/a#{X}/), ss.pos, ss.scan(/#{EXT}/), ss.pos] }
t("StringScanner#skip, #check, #match?") { |i| ss = StringScanner.new("xxabcbc"); ss.pos = i % 4; [ss.check(/a#{X}/), ss.skip(/x*/), ss.match?(/a#{X}c/), ss[0]] }
t("StringScanner#scan_until, #search_full") { |i| ss = StringScanner.new(SUBJECTS[i % 7]); [ss.scan_until(/#{X}/), ss.search_full(/#{EXT}/, false, true)] }
t("StringScanner groups after scan") { |i| ss = StringScanner.new("abcabc"); ss.scan(/(a)(#{X})/); [ss[1], ss[2], ss.pre_match, ss.post_match] }
t("StringScanner /x anchored") { |i| ss = StringScanner.new("abc"); ss.scan(/a #{X} # c/x) }
t("ERB-like scanner") { |i|
  ss = StringScanner.new("<p><%= x -%>\n<% y %></p>")
  out = []
  until ss.eos?
    ss.scan(/(.*?)(^[ \t]*<%-|<%-|<%%|<%=|<%#|<%|-%>|%>|\z)/m)
    out << ss[1] << ss[2]
  end
  out
}
t("old Regexp after the compile") { |i| r = (@keep ||= /k#{X}/); [r =~ "kb", r.source, r.options] }
t("== and hash across instances") { |i| [/a#{X}/ == /a#{X}/, /a#{X}/.hash == /ab/.hash, /a#{X}/.eql?(/ab/i)] }
