#!/usr/bin/env ruby
# Generates Src/Ruby/Builtins/UnicodeCaseFolding.Generated.cs: the case-folding tables Onigmo
# matches /i with, for the Onigmo -> .NET regex translation in RegexpTransformer.cs.
#
#   ruby Util/gen-unicode-casefold.rb [path/to/casefold.h] [output.cs]
#
# The input is CRuby's enc/unicode/<version>/casefold.h, the table Onigmo is compiled with
# (made by CRuby's enc/unicode/case-folding.rb from CaseFolding.txt and SpecialCasing.txt of
# that Unicode version). It holds four tables, all of which the translation needs as they are:
#
#   CaseFold_11    code point -> its full case folding, one to three code points
#                  ("A" -> "a", "\u00df" -> "ss", "\u0390" -> "\u03b9\u0308\u0301")
#   CaseUnfold_11  a folded code point -> the other code points that fold to it
#                  ("k" -> "K", KELVIN SIGN)
#   CaseUnfold_12  a folded pair -> the code points that fold to it ("ss" -> "\u00df", "\u1e9e")
#   CaseUnfold_13  the same for a folded triple ("ffi" -> "\ufb03")
#
# Each ends with its "_Locale" entries (I -> i, "\u0130" -> "i\u0307"), which Onigmo uses unless
# it is built for Turkish/Azeri folding - CRuby is not. Onigmo walks the three unfold tables in
# this order to case-fold a character class (onigenc_unicode_apply_all_case_fold), and what it
# adds can depend on that order, so the unfold tables keep it. Re-run when the oracle CRuby
# moves to a new Unicode version, together with Util/gen-unicode-properties.rb.
#
# The tables are stored as a base64 string of LEB128 varints, decoded on first use of /i:
#
#   CaseFold_11    count, then per entry (sorted by code point): the gap from the previous
#                  entry's code point (minus one), the fold's length, and each folded code
#                  point as a zigzag delta from the entry's own
#   CaseUnfold_11  count, then per entry: its code point as a zigzag delta from the previous
#                  entry's, the list's length, each code point as a zigzag delta from the entry's
#   CaseUnfold_12  count, then per entry: the two folded code points, the list's length, the list
#   CaseUnfold_13  count, then per entry: the three folded code points, the list's length, the list

require "base64"

src = ARGV[0] || "/root/workspace/cosmoruby-upgrade/ruby-4.0.6/enc/unicode/17.0.0/casefold.h"
out = ARGV[1] || File.expand_path("../Src/Ruby/Builtins/UnicodeCaseFolding.Generated.cs", __dir__)

text = File.read(src)
unicode_version = text[/#define ONIG_UNICODE_VERSION_STRING "([^"]+)"/, 1] or abort "no Unicode version in #{src}"

def table(text, name)
  body = text[/static const \w+ #{name}_Table\[\] = \{(.*?)\n\};/m, 1] or abort "no #{name}_Table"
  body.lines.grep(/^\s*\{/)
end

def hexes(s)
  s.scan(/0x\h+/).map { |h| Integer(h) }
end

# {0x00df, {2|F|ST|SU|I(1), {0x0073, 0x0073}}},
fold = table(text, "CaseFold_11").map do |line|
  line =~ /\A\s*\{(0x\h+), \{(\d+)[^{]*\{([^}]*)\}\}\},?\s*\z/ or abort "bad CaseFold line: #{line}"
  from, count, codes = Integer($1), Integer($2), hexes($3)
  abort "bad count: #{line}" unless codes.size == count && (1..3).cover?(count)
  [from, codes]
end

# {0x006b, {2|U, {0x004b, 0x212a}}},
unfold11 = table(text, "CaseUnfold_11").map do |line|
  line =~ /\A\s*\{(0x\h+), \{(\d+)[^{]*\{([^}]*)\}\}\},?\s*\z/ or abort "bad CaseUnfold_11 line: #{line}"
  from, count, codes = Integer($1), Integer($2), hexes($3)
  abort "bad count: #{line}" unless codes.size == count && (1..3).cover?(count)
  [from, codes]
end

# {{0x0073, 0x0073}, {2, {0x00df, 0x1e9e}}},
def unfold_n(text, name, width)
  table(text, name).map do |line|
    line =~ /\A\s*\{\{([^}]*)\}, \{(\d+), \{([^}]*)\}\}\},?\s*\z/ or abort "bad #{name} line: #{line}"
    from, count, codes = hexes($1), Integer($2), hexes($3)
    abort "bad entry: #{line}" unless from.size == width && codes.size == count && (1..2).cover?(count)
    [from, codes]
  end
end
unfold12 = unfold_n(text, "CaseUnfold_12", 2)
unfold13 = unfold_n(text, "CaseUnfold_13", 3)

expected = { "CaseFold_11" => fold.size, "CaseUnfold_11" => unfold11.size, "CaseUnfold_12" => unfold12.size, "CaseUnfold_13" => unfold13.size }
expected.each do |name, n|
  declared = text.scan(/\(\*\(\w+ \(\*\)\[(\d+)\]\)\(#{name}_Table\+\d+\)\)/).flatten.sum { |x| Integer(x) }
  abort "#{name}: #{n} entries, #{declared} declared" unless declared == n
end

# RegexpTransformer relies on the unfold tables being the exact inverses of CaseFold: the
# characters whose folding is "f" are f itself and unfold(f). Check that it holds.
inverse = Hash.new { |h, k| h[k] = [] }
fold.each { |from, codes| inverse[codes] << from }
abort "duplicate fold" unless fold.map(&:first).uniq.size == fold.size
unfolds = {}
unfold11.each { |from, codes| unfolds[[from]] = codes }
unfold12.each { |from, codes| unfolds[from] = codes }
unfold13.each { |from, codes| unfolds[from] = codes }
abort "unfold tables are not the inverse of CaseFold" unless inverse.transform_values(&:sort) == unfolds.transform_values(&:sort)
fold.each { |_, codes| codes.each { |c| abort "fold of U+#{c.to_s(16)} is not stable" if fold.assoc(c) } }

def leb128(n, bytes)
  raise "negative #{n}" if n < 0
  loop do
    b = n & 0x7f
    n >>= 7
    bytes << (n.zero? ? b : b | 0x80)
    break if n.zero?
  end
end

def zigzag(n)
  n >= 0 ? n * 2 : -n * 2 - 1
end

bytes = []
leb128(fold.size, bytes)
prev = -1
fold.sort_by(&:first).each do |from, codes|
  leb128(from - prev - 1, bytes)
  leb128(codes.size, bytes)
  codes.each { |c| leb128(zigzag(c - from), bytes) }
  prev = from
end

leb128(unfold11.size, bytes)
prev = 0
unfold11.each do |from, codes|
  leb128(zigzag(from - prev), bytes)
  leb128(codes.size, bytes)
  codes.each { |c| leb128(zigzag(c - from), bytes) }
  prev = from
end

[unfold12, unfold13].each do |tbl|
  leb128(tbl.size, bytes)
  tbl.each do |from, codes|
    from.each { |c| leb128(c, bytes) }
    leb128(codes.size, bytes)
    codes.each { |c| leb128(c, bytes) }
  end
end

data = Base64.strict_encode64(bytes.pack("C*"))

cs = +""
cs << "// <auto-generated> generated by Util/gen-unicode-casefold.rb from CRuby's " \
      "enc/unicode/#{unicode_version}/casefold.h - do not edit </auto-generated>\r\n"
cs << "namespace IronRuby.Builtins {\r\n"
cs << "    internal static partial class UnicodeCaseFolding {\r\n"
cs << "        internal const string UnicodeVersion = \"#{unicode_version}\";\r\n\r\n"
cs << "        // Onigmo's CaseFold_11, CaseUnfold_11, CaseUnfold_12 and CaseUnfold_13 (see the generator\r\n"
cs << "        // for the layout): LEB128 varints, base64.\r\n"
cs << "        private const string _data =\r\n"
chunks = data.scan(/.{1,120}/)
chunks.each_with_index { |c, i| cs << "            \"#{c}\"" << (i == chunks.size - 1 ? ";\r\n" : " +\r\n") }
cs << "    }\r\n"
cs << "}\r\n"

File.binwrite(out, cs)
warn "#{fold.size} folds, #{unfold11.size}/#{unfold12.size}/#{unfold13.size} unfolds, #{bytes.size} bytes -> #{out}"
