/* ****************************************************************************
 *
 * Copyright (c) Microsoft Corporation. 
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
 * copy of the license can be found in the License.html file at the root of this distribution. If 
 * you cannot locate the  Apache License, Version 2.0, please send an email to 
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 *
 * ***************************************************************************/

using System;
using IronRuby.Builtins;
using System.Text;

namespace IronRuby.Tests {
    public partial class Tests {
        public void StringsPlus() {
            AssertExceptionThrown<InvalidOperationException>(delegate() {
                CompilerTest(@"
puts 'foo' + nil
");
            });
        }

        public void Strings0() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts ""foo""
puts ""foo"" 'bar' ""baz""
");
            }, @"
foo
foobarbaz
");
        }

        public void Strings1() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts ""foo#{""bar""}baz""
");
            }, @"
foobarbaz
");
        }

        public void Strings2() {
            TestOutput(@"
puts ""foo#{1;2;3}baz""
", @"
foo3baz
", 2);
        }

        public void Strings3() {
            TestOutput(@"
class String; def to_s; 'S'; end; end
class Integer; def to_s; 'N'; end; end

p """"
puts ""#{1}""
puts ""#{1}-""
puts ""-#{1}""
puts ""-#{1}-""
puts ""#{1}#{1}""
puts ""#{1}+#{1}""
puts ""-#{1}+#{1}""
puts ""-#{1}+#{1}-""

puts ""-#{x = 'bob'}-""
", @"
""""
N
N-
-N
-N-
NN
N+N
-N+N
-N+N-
-bob-
", 1);
        }

        public void Strings4() {
            AssertOutput(delegate() {
                CompilerTest(@"
p ""#{nil}""
p ""#{nil}-""
p ""-#{nil}""
p ""-#{nil}-""
p ""#{nil}#{nil}""
p ""-#{nil}+#{nil}-""
");
            }, @"
""""
""-""
""-""
""--""
""""
""-+-""
");
        }

        public void Strings5() {
            AssertOutput(delegate() {
                CompilerTest(@"
class String; def to_s; 'S'; end; end
class Integer; def to_s; 'N'; end; end

puts :""#{1}""
puts :""#{1}-""
puts :""-#{1}""
puts :""-#{1}-""
puts :""#{1}#{1}""
puts :""#{1}+#{1}""
puts :""-#{1}+#{1}""
puts :""-#{1}+#{1}-""

puts ""-#{x = 'bob'}-""
", 1, 0);
            }, @"
N
N-
-N
-N-
NN
N+N
-N+N
-N+N-
-bob-
");
        }

        public void Strings6() {
            TestOutput(@"
p :""#{}""
p :""#{}#{}""
p :""#{}#{''}#{}""

p :""#{nil}a""
p :""a#{nil}""
p :""a#{nil}b""
p :""a#{nil}b#{nil}c""
", @"
:""""
:""""
:""""
:a
:a
:ab
:abc
");
        }

        public void Strings7() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts 'foobarbaz'[3,3]
");
            }, "bar");
        }

        public void Strings8() {
            AssertOutput(delegate() {
                CompilerTest(@"
puts 'foo  bar'.split
");
            }, @"
foo
bar
");
        }

        /// <summary>
        /// Mixing incompatible encodings: a \u escape makes a literal UTF-8, so a non-ASCII byte of
        /// a binary source cannot join it in the same literal (a syntax error) or later (+).
        /// </summary>
        public void Strings9() {
            var log = new LoggingErrorSink();
            CompilerTest("# encoding: ascii-8bit\n\"\\u03a3\\xff\"", log);
            Assert(log.Errors.Count == 1 && log.Errors[0].Message.Contains("UTF-8 mixed within ASCII-8BIT source"), DescribeLog(log));

            TestOutput(@"
begin
  ""\xff"".force_encoding(Encoding::BINARY) + ""\u03a3""
rescue => e
  p e.class
end
", @"
Encoding::CompatibilityError
");
        }

        /// <summary>
        /// Embedded string does call "to_s" w/o calling "respond_to?" first.
        /// </summary>
        public void ToSConversion1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class X
  def respond_to? name
    puts name
  end
  
  def to_s
    'TO_S'
  end

  puts ""#{new}""
end
");
            }, @"
TO_S
");
        }

        public void ToSConversion2() {
            AssertOutput(delegate() {
                CompilerTest(@"
class NilClass
  def to_s; 'NULL1'; end
  puts ""#{nil}""

  def to_s; 'NULL2'; end
  puts ""#{nil}""
end

class SubString < String
  def to_s; 'XXX'; end
  puts ""#{new 'SUB'}""
end
");
            }, @"
NULL1
NULL2
SUB
");
        }

        public void Symbols1() {

            RubySymbol a, b;
            a = Context.CreateSymbol(MutableString.CreateBinary(Encoding.ASCII.GetBytes("foo"), RubyEncoding.Binary), false);
            b = Context.CreateSymbol(MutableString.CreateMutable("foo", RubyEncoding.UTF8), false);
            Assert(a.Equals(b));
        }
        
        [Options(NoRuntime = true)]
        private void Inspect2() {
            const char sq = '\'';

            var sjisEncoding = RubyEncoding.SJIS;
            // あ
            var sjisWide = new byte[] { 0x82, 0xa0 };
            // \u{12345} in UTF-8:
            var utf8 = new byte[] { 0xF0, 0x92, 0x8D, 0x85 };
            // \u{12345} in UTF-16: U+d808 U+df45 
            var utf16 = Encoding.UTF8.GetString(utf8);

            string s;

            s = MutableStringOps.GetQuotedStringRepresentation(MutableString.CreateBinary(utf8, RubyEncoding.Binary), false, sq).ToString();
            Assert(s == @"'\xF0\x92\x8D\x85'");

            s = MutableStringOps.GetQuotedStringRepresentation(MutableString.CreateBinary(utf8, RubyEncoding.Binary), true, sq).ToString();
            Assert(s == @"'\xF0\x92\x8D\x85'");

            // #inspect prints characters the encoding can represent (Ruby >= 2.0);
            // only #dump escapes them all.
            s = MutableStringOps.GetQuotedStringRepresentation(MutableString.CreateBinary(utf8, RubyEncoding.UTF8), false, sq).ToString();
            Assert(s == sq + utf16 + sq);

            s = MutableStringOps.GetQuotedStringRepresentation(MutableString.CreateBinary(utf8, RubyEncoding.UTF8), true, sq).ToString();
            Assert(s == @"'\u{12345}'");

            // incomplete character:
            s = MutableStringOps.GetQuotedStringRepresentation(MutableString.Create("\ud808\udf45\ud808", RubyEncoding.UTF8), false, sq).ToString();
            Assert(s == sq + utf16 + @"\u{d808}" + sq);
            
            s = MutableStringOps.GetQuotedStringRepresentation(MutableString.CreateBinary(sjisWide, sjisEncoding), false, sq).ToString();
            Assert(s == @"'\x82\xA0'");

            s = MutableStringOps.GetQuotedStringRepresentation(MutableString.CreateBinary(sjisWide, sjisEncoding), true, sq).ToString();
            Assert(s == @"'\x82\xA0'");
        }

        /// <summary>
        /// #start_with? and #end_with? insist on a character boundary the way MRI does, which is not the
        /// same test for both on bytes that are invalid UTF-8: #end_with? needs the suffix to start on a
        /// lead byte, #start_with? steps over the character the offset is in (a truncated sequence
        /// counting with the length its lead byte announces). Neither walks the string from its start
        /// any more, and a single byte encoding answers without looking. String#sum adds in 64 bits.
        /// </summary>
        public void String_CharacterBoundaries1() {
            TestOutput(@"
require 'ruby4'
u = ->(s) { s.dup.force_encoding(""UTF-8"") }
[[""\xA9\xA9"", ""\xA9""], [""\xA9"" * 6, ""\xA9"" * 5], [""\xC3\xA9"", ""\xC3""], [""\xC3\xA9"", ""\xA9""],
 [""\xE3\x81"", ""\xE3""], [""\xE3\x81"", ""\x81""], [""\xED\xA0\x80"", ""\xED""], [""\xC3\xC3\xA9"", ""\xC3""],
 [""\xC3\xC3\xA9"", ""\xC3\xA9""], [""\xF0\x9F\x98"", ""\xF0\x9F""], [""xx\xBF"", ""\xBF""], [""\xE3\x81\x82\x81"", ""\xE3\x81\x82""],
 [""aé"", ""é""], [""éa"", ""a""]].each do |s, a|
  p [u.(s).start_with?(u.(a)), u.(s).end_with?(u.(a))]
end
b = (""x"" * 1000 + ""yz"").b
p [b.end_with?(""yz""), b.end_with?(""y""), b.start_with?(""xx""), b.force_encoding(""ISO-8859-1"").end_with?(""z"")]
p [""abc"".sum, ""abc"".sum(0), ""abc"".sum(1), (""\xFF"" * 1000).b.sum(8), (""\xFF"" * 20000).b.sum(64), (""\xFF"" * 20000).b.sum(16), ""x"".sum(100), """".sum]
", @"
[true, false]
[false, false]
[false, false]
[false, false]
[false, false]
[false, false]
[true, false]
[true, false]
[false, true]
[false, false]
[false, false]
[true, false]
[false, true]
[false, true]
[true, false, true, true]
[294, 294, 0, 24, 5100000, 53728, 120, 0]
");
        }

        /// <summary>
        /// U+FFFF is an ordinary character once a string has been mutated into its char-array form;
        /// it used to be mistaken for a decoder placeholder and #chars raised.
        /// </summary>
        public void String_NonCharacter1() {
            TestOutput(@"
s = ""a\uFFFFb"".dup
s << ""c""
s[0] = ""x""
p s.length, s.chars.map(&:ord), s.each_char.count
t = ""ab\u{1F600}"".dup
t[0] = ""Z""
p t.chars.map(&:ord)
", @"
4
[120, 65535, 98, 99]
4
[90, 98, 128512]
");
        }

        /// <summary>
        /// A frozen String raises FrozenError from #<< whatever it is given, before any conversion of the
        /// argument: an object with no #to_str, nil, a Float, a Symbol.
        /// </summary>
        public void String_AppendFrozenAnyArgument1() {
            TestOutput(@"
require 'ruby4'
s = ""a"".freeze
[Object.new, nil, 1.5, :sym, [1]].each { |x| begin; s << x; rescue => e; p [e.class, e.message]; end }
begin; s.concat(Object.new); rescue => e; p [e.class, e.message]; end
begin; s.prepend(Object.new); rescue => e; p [e.class, e.message]; end
begin; s.replace(Object.new); rescue => e; p [e.class, e.message]; end
begin; s.insert(0, Object.new); rescue => e; p [e.class, e.message]; end
t = +""a""
o = Object.new; def o.to_str = ""Z""
[o, ""b"", 99, 2**40 % 0x110000].each { |x| t << x }
p t.bytes
[Object.new, nil, 1.5].each { |x| begin; t << x; rescue => e; p [e.class, e.message]; end }
class S < String; end
p((+""q"") << S.new(""r""))
", @"
[FrozenError, ""can't modify frozen String: \""a\""""]
[FrozenError, ""can't modify frozen String: \""a\""""]
[FrozenError, ""can't modify frozen String: \""a\""""]
[FrozenError, ""can't modify frozen String: \""a\""""]
[FrozenError, ""can't modify frozen String: \""a\""""]
[FrozenError, ""can't modify frozen String: \""a\""""]
[FrozenError, ""can't modify frozen String: \""a\""""]
[FrozenError, ""can't modify frozen String: \""a\""""]
[TypeError, ""no implicit conversion of Object into String""]
[97, 90, 98, 99, 240, 144, 128, 128]
[TypeError, ""no implicit conversion of Object into String""]
[TypeError, ""no implicit conversion of nil into String""]
[TypeError, ""no implicit conversion of Float into String""]
""qr""
");
        }

        /// <summary>
        /// A chilled literal warns at the first method that checks it can be changed, as MRI's str_modifiable does, even where the
        /// method then changes nothing (force_encoding to its own encoding, upcase! of an upper-case string, sub! with no match); a
        /// frozen string is refused before the argument is converted. Expected output is CRuby 4.0's.
        /// </summary>
        public void String_ChilledNoOpBang1() {
            TestOutput(@"
require 'ruby4'
Warning[:deprecated] = true
module Warning
  def self.warn(message, category: nil)
    print message.sub(/\A.*?warning: /, ""warning: "").sub(/ \(run with.*/, """")
  end
end
def t(name)
  puts name
  yield
end
t(:force_encoding_same) { ""abc"".force_encoding(""UTF-8"") }
t(:upcase_unchanged) { ""ABC"".upcase! }
t(:strip_unchanged) { ""abc"".strip! }
t(:sub_no_match) { ""abc"".sub!(/z/, """") }
t(:tr_no_match) { ""abc"".tr!(""z"", ""y"") }
t(:replace_self) { s = ""abc""; s.replace(s) }
t(:delete_prefix_none) { ""abc"".delete_prefix!(""z"") }
t(:encode_same) { ""abc"".encode!(""UTF-8"") }
t(:scrub_nothing) { ""abc"".scrub! }
t(:freeze) { ""abc"".freeze }
t(:frozen_first) { p((""a"".freeze.delete_prefix!(1) rescue $!.class)) }
", @"
force_encoding_same
warning: literal string will be frozen in the future
upcase_unchanged
warning: literal string will be frozen in the future
strip_unchanged
warning: literal string will be frozen in the future
sub_no_match
warning: literal string will be frozen in the future
tr_no_match
warning: literal string will be frozen in the future
replace_self
warning: literal string will be frozen in the future
delete_prefix_none
warning: literal string will be frozen in the future
encode_same
warning: literal string will be frozen in the future
scrub_nothing
freeze
frozen_first
FrozenError
");
        }

        /// <summary>
        /// #count, #delete and #squeeze answer an ASCII character from a bitmask CharacterSelector
        /// computes when it is parsed, negation and intersection included; anything else goes
        /// through the selector's sets and ranges as before.
        /// </summary>
        /// <summary>
        /// String#<<, #concat and #prepend check that the receiver can be modified before they look at what they are given
        /// (MRI's rb_str_concat, rb_str_update): a frozen string raises FrozenError rather than the encoding, range or
        /// conversion error the argument would bring. #insert checks the encodings first, as MRI's does.
        /// </summary>
        public void String_AppendFrozenFirst1() {
            TestOutput(@"
require 'ruby4'
c = ""b"".encode(""UTF-16LE"").freeze
[-> { c << ""x"" }, -> { c.concat(""x"") }, -> { c.prepend(""x"") }, -> { c.prepend(1) }, -> { c << -1 },
 -> { c << 2**80 }, -> { c << 0x110000 }, -> { ""b"".freeze.prepend(Object.new) }, -> { c.insert(0, ""x"") },
 -> { c.dup << ""x"" }].each { |l| p((l.call rescue $!)) }
d = +""ab""; d << ""c"" << 0x64; p d
", @"
#<FrozenError: can't modify frozen String: ""b"">
#<FrozenError: can't modify frozen String: ""b"">
#<FrozenError: can't modify frozen String: ""b"">
#<FrozenError: can't modify frozen String: ""b"">
#<FrozenError: can't modify frozen String: ""b"">
#<FrozenError: can't modify frozen String: ""b"">
#<FrozenError: can't modify frozen String: ""b"">
#<FrozenError: can't modify frozen String: ""b"">
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
""abcd""
");
        }

        /// <summary>
        /// A carry out of a wrapped digit or letter skips over a separator to the next
        /// alphanumeric only when the two are of the same kind (rb_str_succ).
        /// </summary>
        public void String_SuccSeparators1() {
            TestOutput(@"
p ""a-9"".succ, ""1.9"".succ, ""a.z"".succ, ""9-z"".succ, ""Az-9"".succ, ""Zz"".succ, ""zz-99"".succ, ""a-b-9"".succ
", @"
""a-10""
""2.0""
""b.a""
""9-aa""
""Az-10""
""AAa""
""zz-100""
""a-b-10""
");
        }

        public void String_CountDeleteSqueeze1() {
            TestOutput(@"
require 'ruby4'
s = ""hello world""
p [s.count(""lo""), s.count(""a-y""), s.count(""^l""), s.count(""lo"", ""o""), s.count(""^""), s.count(""\\^""), ""a^b"".count(""^""), ""x-y"".count(""x-""), s.count(""a-z"", ""^aeiou""), s.count(""^a-z"")]
e = ""héllo wörld""
p [e.count(""é-ö""), e.count(""^l""), e.delete(""é"").size, e.delete(""^é"").bytes, e.squeeze.size, ""a\u{1F600}\u{1F600}b"".count(""\u{1F600}""), ""a\u{1F600}\u{1F600}b"".squeeze.size]
p [s.delete(""l""), s.delete(""a-z""), s.delete(""^l""), s.delete(""lo"", ""o""), ""aaabbb  ccc"".squeeze, ""aaabbb"".squeeze(""a""), ""aa"".squeeze!(""b"")]
x = +""abc""
p [x.delete!(""x""), x.delete!(""b""), x]
y = ""\xFF\xFF\x80"".b
p [y.count(""\xFF"".b), y.delete(""\x80"".b).bytes, y.squeeze.bytes]
p((""abc"".count(""c-a"") rescue $!.message))
", @"
[5, 10, 8, 2, 0, 0, 1, 2, 7, 1]
[2, 8, 10, [195, 169], 10, 2, 3]
[""heo word"", "" "", ""lll"", ""hell wrld"", ""ab c"", ""abbb"", nil]
[nil, ""ac"", ""ac""]
[2, [255, 255], [255, 128]]
""invalid range \""c-a\"" in string transliteration""
");
        }

        /// <summary>
        /// #count, #delete and #squeeze read the characters in place, from a string held as bytes as well as one
        /// held as characters (#89). #squeeze! and #delete! check in MRI's order: #delete! answers nil for an empty
        /// receiver before anything else, both set up the character sets before refusing a frozen receiver, and
        /// #squeeze! refuses a frozen one even with nothing to squeeze. The expected output is CRuby 4.0's.
        /// </summary>
        public void String_CountDeleteSqueeze2() {
            TestOutput(@"
require 'ruby4'
class S < String; end
bin = [0x61, 0x61, 0x20, 0x20, 0x62, 0xff, 0xff].pack(""C*"")
asc = [0x61, 0x61, 0x6c, 0x6c, 0x20, 0x20, 0x62].pack(""C*"").force_encoding(""UTF-8"")
lat = ""caf\xE9\xE9  x"".force_encoding(""ISO-8859-1"")
p [bin.count(""a\xff"".b), bin.delete(""a"").bytes, bin.squeeze.bytes, bin.squeeze(""\xff"".b).bytes, bin.delete(""^a"").bytes]
p [asc.count(""l ""), asc.delete(""l""), asc.squeeze, asc.squeeze(""l""), asc.delete(""a-z""), asc.count(""^a-z"")]
p [lat.count(""\xE9"".force_encoding(""ISO-8859-1"")), lat.squeeze.bytes, lat.delete("" "").bytes, lat.squeeze.encoding]
p [S.new(""aab"").squeeze.class, S.new(""aab"").delete(""z"").class, S.new(""ab"").squeeze.class]
x = +""aabbcc""; p [x.squeeze!, x, x.squeeze!, x.delete!(""z""), x.delete!(""b""), x]
p [("""".delete rescue $!), """".delete!, """".freeze.delete!(""a""), ("""".freeze.squeeze! rescue $!.class)]
p [(""a"".freeze.delete!(""z"") rescue $!.class), (""a"".freeze.squeeze!(""z"") rescue $!.class), (""a"".freeze.delete!(""z-a"") rescue $!.class), (""a"".freeze.squeeze!(""z-a"") rescue $!.class)]
s = ""ab"" * 3000; p [s.count(""a""), s.delete(""a"").size, (s + s.reverse).squeeze.size, (""x"" * 5000).squeeze]
y = +""aab""; z = y.squeeze; y << ""b""; p [z, y]
", @"
[4, [32, 32, 98, 255, 255], [97, 32, 98, 255], [97, 97, 32, 32, 98, 255], [97, 97]]
[4, ""aa  b"", ""al b"", ""aal  b"", ""  "", 2]
[2, [99, 97, 102, 233, 32, 120], [99, 97, 102, 233, 233, 120], #<Encoding:ISO-8859-1>]
[String, String, String]
[""ac"", ""ac"", nil, nil, ""ac"", ""ac""]
["""", nil, nil, FrozenError]
[FrozenError, FrozenError, ArgumentError, ArgumentError]
[3000, 3000, 11999, ""x""]
[""ab"", ""aabb""]
");
        }

        /// <summary>
        /// #count, #delete and #squeeze read ASCII characters through a table, count a single
        /// character with a vectorized search and skip the non-ASCII test when no non-ASCII
        /// character can be selected (#89). The expected output is CRuby 4.0's.
        /// </summary>
        public void String_CountDeleteSqueeze3() {
            TestOutput(@"
require 'ruby4'
s = ""hello world, all well "" * 60
u = ""héllo wörld ああ "" * 40
b = (""hello\xff\xffworld  "".b) * 50
p [s.count(""l""), s.count(""lo""), s.count(""a-y""), s.count(""^l""), s.count(""a-z"", ""^l""), s.count(""^a-k"", ""lo""), s.count(""l"", ""^あ"")]
p [s.delete(""l"").size, s.delete(""lo"").size, s.delete(""^l"").size, s.delete(""a-z"", ""^l"").size, s.delete("" "")[0, 20]]
p [s.squeeze.size, s.squeeze(""l"").size, s.squeeze(""a-z"").size, s.squeeze(""^l"").size, s.squeeze[0, 20]]
p [u.count(""l""), u.count(""é""), u.count(""^l""), u.count(""lあ""), u.count(""あ"", ""^a""), u.count(""a-z"", ""\u0000-ÿ"")]
p [u.delete(""l"")[0, 12], u.delete(""あ"").size, u.delete(""^あ"").size, u.squeeze(""あ"")[0, 12], u.squeeze[0, 12]]
p [b.count(""l""), b.count(""\xff"".b), b.count(""^l""), b.count(""\x80-\xff"".b), b.delete(""\xff"".b).size, b.squeeze.size, b.squeeze(""\xff"".b).size, b.squeeze("" "").bytes.first(14)]
t = +""aaaああbbb""; p [t.squeeze!(""あ""), t, t.delete!(""b""), t, t.squeeze!(""^a""), t]
p [""xyz"".count(""x""), """".count(""x""), ""x"".squeeze, ""xx"".squeeze, ""ああ"".squeeze, ""aab"".count(""a"", ""a""), ""aあ"".count(""a-あ"")]
", @"
[420, 540, 1020, 900, 600, 540, 420]
[900, 780, 420, 720, ""helloworld,allwellhe""]
[1140, 1140, 1140, 1320, ""helo world, al wel h""]
[120, 40, 480, 200, 80, 320]
[""héo wörd ああ "", 520, 80, ""héllo wörld "", ""hélo wörld あ""]
[150, 100, 550, 100, 600, 550, 650, [104, 101, 108, 108, 111, 255, 255, 119, 111, 114, 108, 100, 32, 104]]
[""aaaあ"", ""aaaあ"", ""aaaあ"", ""aaaあ"", nil, ""aaaあ""]
[1, 0, ""x"", ""x"", ""あ"", 2, 2]
");
        }

        /// <summary>
        /// String#dump writes a non-ASCII byte of a string outside UTF-8 as \xHH, as MRI's rb_str_dump does. A string
        /// that had been read by character (#length, #inspect) wrote its characters inspect's way ("\x{A4A2}"), or an
        /// invalid byte as the byte itself, which made CRuby's test_m17n_comb fail on its own descriptions.
        /// </summary>
        public void String_DumpNonUnicode1() {
            TestOutput(@"
s = ""\xA4\xA2"".dup.force_encoding('EUC-JP')
s.length
puts s.dump
t = ""\xA1"".dup.force_encoding('EUC-JP')
t.inspect
puts t.dump
u = ""\x82\xA0#{'#'}{\""\\"".dup.force_encoding('Shift_JIS')
u.size
puts u.dump
", @"
""\xA4\xA2""
""\xA1""
""\x82\xA0\#{\""\\""
");
        }

        /// <summary>
        /// String#&lt;=&gt; with an object that cannot be a String asks it the other way round and answers -rb_cmpint of its
        /// answer, as MRI's rb_invcmp does: -1, 0 or 1, whatever number came back. 2**100 came back as -(2**100).
        /// </summary>
        public void String_CompareInverse1() {
            TestOutput(@"
def cmp(answer)
  o = Object.new
  o.define_singleton_method(:<=>) { |_| answer }
  'foo' <=> o
rescue => e
  e
end
p cmp(2**100), cmp(-(2**100)), cmp(1.5), cmp(0), cmp(nil), cmp('x')
", @"
-1
1
-1
0
nil
#<ArgumentError: comparison of String with 0 failed>
");
        }

        /// <summary>
        /// each_line('', chomp: true) takes the newline and the blank line off a paragraph a blank line ended, and leaves
        /// the last paragraph, which none ended, as it is, trailing newline and all (rb_str_enumerate_lines).
        /// </summary>
        public void String_EachLineParagraphChomp1() {
            TestOutput(@"
require 'ruby4'
p ""hello\n\n\nworld\n"".each_line('', chomp: true).to_a
p ""a\n\n\nb\n\n"".lines('', chomp: true), ""a\r\n\r\nb\r\n"".lines('', chomp: true), ""\n\na\n\n"".lines('', chomp: true)
p ""a\n\n\nb\n"".lines(''), ""a\nb\n\nc"".lines('', chomp: true)
", @"
[""hello"", ""world\n""]
[""a"", ""b""]
[""a"", ""b\r\n""]
["""", ""a""]
[""a\n\n"", ""b\n""]
[""a\nb"", ""c""]
");
        }

        /// <summary>
        /// String#upto (MRI's str_upto_each) yields a copy of the receiver and works out the next string before the
        /// block runs, so a block that changes the string it got changes neither the receiver nor the walk; and the walk
        /// starts whenever the receiver sorts before the end, a longer receiver included.
        /// </summary>
        public void String_UptoCopies1() {
            TestOutput(@"
require 'ruby4'
first = +""ぁ""
count = 0
r = first.upto(""ん"") { |s| count += 1; s.replace(""ん"") }
p r.equal?(first), first == ""\u3041"", count
def t(a, b, *x) = (r = []; a.upto(b, *x) { |s| r << s }; r)
p t('aa', 'b'), t('b', 'aa'), t('az', 'bb', true), t('y', 'ab'), t('a', 'a', true)
", @"
true
true
83
[""aa""]
[]
[""az"", ""ba""]
[]
[]
");
        }

        /// <summary>
        /// start_with?(regexp) matches at the start only (rb_reg_start_with_p): a match further on is no match, and leaves
        /// $~ nil rather than set to it.
        /// </summary>
        public void String_StartWithRegexpLastMatch1() {
            TestOutput(@"
p 'hello'.start_with?(/hel/), $&
p 'hello'.start_with?(/el/), $~
p 'hello'.start_with?(/x/), $~
", @"
true
""hel""
false
nil
false
nil
");
        }

        /// <summary>
        /// A string in a dummy encoding (ISO-2022-JP) inspects byte by byte, but the control characters with a C escape keep
        /// its short form, as in MRI's rb_str_inspect: "\e", not "\x1B".
        /// </summary>
        public void String_InspectDummyControl1() {
            TestOutput(@"
puts ""\n\r\t\f\v\b\a\e\""\\#a\x7f"".dup.force_encoding('ISO-2022-JP').inspect
", @"
""\n\r\t\f\v\b\a\e\x22\x5C\x23\x61\x7F""
");
        }

        /// <summary>
        /// MRI's lstrip reads characters only as far as the leading whitespace goes, and an invalid one there is an
        /// ArgumentError; rstrip refuses any string with an invalid byte, and a dummy encoding, with
        /// Encoding::CompatibilityError; strip does the left side first. IronRuby raised ArgumentError for any invalid
        /// string lstrip or strip met, and stripped a dummy-encoded string from the right.
        /// </summary>
        public void String_StripInvalid1() {
            TestOutput(@"
def u(s) = s.dup.force_encoding('UTF-8')
[u(""a\x80""), u("" \x80""), u(""  a \x80 "")].each do |s|
  p [:lstrip, :rstrip, :strip, :lstrip!, :rstrip!, :strip!].map { |m| (s.dup.send(m) rescue $!.class) }
end
j = "" ab "".dup.force_encoding('ISO-2022-JP')
p((j.rstrip rescue $!), (j.strip rescue $!), j.lstrip.bytes)
", @"
[""a\x80"", Encoding::CompatibilityError, Encoding::CompatibilityError, nil, Encoding::CompatibilityError, Encoding::CompatibilityError]
[ArgumentError, Encoding::CompatibilityError, ArgumentError, ArgumentError, Encoding::CompatibilityError, ArgumentError]
[""a \x80 "", Encoding::CompatibilityError, Encoding::CompatibilityError, ""a \x80 "", Encoding::CompatibilityError, Encoding::CompatibilityError]
#<Encoding::CompatibilityError: incompatible encoding with this operation: ISO-2022-JP>
#<Encoding::CompatibilityError: incompatible encoding with this operation: ISO-2022-JP>
[97, 98, 32]
");
        }

        /// <summary>
        /// String#initialize takes encoding: and capacity:, as MRI's rb_str_init does, so a subclass's super and a call
        /// through #send can give them: the keywords and the argument are checked first, then a frozen receiver is a
        /// FrozenError, and the string is emptied when there is nothing to copy. They were "no implicit conversion of
        /// Hash into String".
        /// </summary>
        public void String_InitializeKeywords1() {
            TestOutput(@"
require 'ruby4'
def t; yield; rescue Exception => e; e; end
s = +'abc'
p t { s.send(:initialize, capacity: 10) }, s
p t { s.send(:initialize, 'xy', encoding: 'euc-jp', capacity: 3) }, s.encoding
p t { s.send(:initialize, foo: 1, bar: 2) }, t { s.send(:initialize, 1, capacity: 1) }, t { s.send(:initialize, 'a', capacity: 'x') }
f = 'x'.freeze
p t { f.send(:initialize, capacity: 1) }, t { f.send(:initialize, encoding: 'utf-8') }, t { f.send(:initialize, foo: 1) }, t { f.send(:initialize) }
class S2 < String; def initialize(*a, **k); super; @x = 1; end; end
p S2.new('abc', capacity: 5), S2.new(encoding: 'euc-jp').encoding
", @"
""""
""""
""xy""
#<Encoding:EUC-JP>
#<ArgumentError: unknown keywords: :foo, :bar>
#<TypeError: no implicit conversion of Integer into String>
#<TypeError: no implicit conversion of String into Integer>
#<FrozenError: can't modify frozen String: ""x"">
#<FrozenError: can't modify frozen String: ""x"">
#<ArgumentError: unknown keyword: :foo>
""x""
""abc""
#<Encoding:EUC-JP>
");
        }

        /// <summary>
        /// to_i, hex and oct read digits as ASCII bytes and refuse an encoding that does not write them so, as MRI's
        /// rb_must_asciicompat does: "0" in UTF-32LE was 0.
        /// </summary>
        public void String_ToIntAsciiIncompatible1() {
            TestOutput(@"
require 'ruby4'
def t; yield; rescue Exception => e; e; end
p t { '0'.encode('utf-32le').to_i }, t { '12'.encode('utf-16be').to_i(16) }, t { '1'.encode('utf-16le').hex }, t { '7'.dup.force_encoding('ISO-2022-JP').oct }
p '12'.to_i, '12'.b.to_i(16), 'ff'.hex
", @"
#<Encoding::CompatibilityError: ASCII incompatible encoding: UTF-32LE>
#<Encoding::CompatibilityError: ASCII incompatible encoding: UTF-16BE>
#<Encoding::CompatibilityError: ASCII incompatible encoding: UTF-16LE>
#<Encoding::CompatibilityError: ASCII incompatible encoding: ISO-2022-JP>
12
18
255
");
        }

        /// <summary>
        /// String#undump answers UTF-8 once it has read a \u escape, whatever the receiver's encoding, and refuses \u
        /// next to a \x escape of a non-ASCII byte, as MRI's undump_after_backslash does.
        /// </summary>
        public void String_UndumpUnicodeEncoding1() {
            TestOutput(@"
require 'ruby4'
def t; yield; rescue Exception => e; e; end
p t { '""\\u3042""'.encode('EUC-JP').undump.encoding }, t { '""\\xA4\\xA2""'.encode('EUC-JP').undump.encoding }
p t { '""\\xE3\\u3042""'.undump }, t { '""\\u3042\\xE3""'.undump }, t { '""\\x41\\u0042""'.undump }
", @"
#<Encoding:UTF-8>
#<Encoding:EUC-JP>
#<RuntimeError: hex escape and Unicode escape are mixed>
#<RuntimeError: hex escape and Unicode escape are mixed>
""AB""
");
        }

        /// <summary>
        /// String#ord and #codepoints answer the character's code in its encoding. A four byte character whose
        /// first byte is above 0x7F (GB18030's, EUC-TW's) has a code above the int range - 2217845808, where
        /// the bytes shifted into an int came out negative - and #ord of a UTF-16 or UTF-32 string held as
        /// bytes answered its first byte instead of its first character (issue 214's leftovers).
        /// </summary>
        public void String_OrdWide1() {
            TestOutput(@"
def t(l) = puts(""#{l}: #{(yield rescue [$!.class, $!.message]).inspect}"")
{ 'GB18030' => ['843130a4', '8431a430', '81308130', '90308130', 'e3329a35', 'a1a1', '61'], 'EUC-TW' => ['8ea1a1a1', '8ea2c1c1', 'a4a1'],
  'EUC-JP' => ['8fb0a1', 'a4a2'], 'Shift_JIS' => ['82a0'], 'UTF-16LE' => ['4230', '3dd800de', '6100'], 'UTF-16BE' => ['3042'],
  'UTF-32LE' => ['42300000', '00f60100'], 'UTF-32BE' => ['00003042', '0010ffff'], 'UTF-8' => ['e38182', 'f09f9880'] }.each do |e, list|
  list.each do |hex|
    s = [hex].pack('H*').force_encoding(e)
    t(""#{e} #{hex}"") { [s.ord, s.ord.class, s.codepoints, (s * 2).each_codepoint.to_a, (s + s).ord] }
  end
end
", @"
GB18030 843130a4: [ArgumentError, ""invalid byte sequence in GB18030""]
GB18030 8431a430: [2217845808, Integer, [2217845808], [2217845808, 2217845808], 2217845808]
GB18030 81308130: [2167439664, Integer, [2167439664], [2167439664, 2167439664], 2167439664]
GB18030 90308130: [2419097904, Integer, [2419097904], [2419097904, 2419097904], 2419097904]
GB18030 e3329a35: [3811744309, Integer, [3811744309], [3811744309, 3811744309], 3811744309]
GB18030 a1a1: [41377, Integer, [41377], [41377, 41377], 41377]
GB18030 61: [97, Integer, [97], [97, 97], 97]
EUC-TW 8ea1a1a1: [2392957345, Integer, [2392957345], [2392957345, 2392957345], 2392957345]
EUC-TW 8ea2c1c1: [2393031105, Integer, [2393031105], [2393031105, 2393031105], 2393031105]
EUC-TW a4a1: [42145, Integer, [42145], [42145, 42145], 42145]
EUC-JP 8fb0a1: [9416865, Integer, [9416865], [9416865, 9416865], 9416865]
EUC-JP a4a2: [42146, Integer, [42146], [42146, 42146], 42146]
Shift_JIS 82a0: [33440, Integer, [33440], [33440, 33440], 33440]
UTF-16LE 4230: [12354, Integer, [12354], [12354, 12354], 12354]
UTF-16LE 3dd800de: [128512, Integer, [128512], [128512, 128512], 128512]
UTF-16LE 6100: [97, Integer, [97], [97, 97], 97]
UTF-16BE 3042: [12354, Integer, [12354], [12354, 12354], 12354]
UTF-32LE 42300000: [12354, Integer, [12354], [12354, 12354], 12354]
UTF-32LE 00f60100: [128512, Integer, [128512], [128512, 128512], 128512]
UTF-32BE 00003042: [12354, Integer, [12354], [12354, 12354], 12354]
UTF-32BE 0010ffff: [1114111, Integer, [1114111], [1114111, 1114111], 1114111]
UTF-8 e38182: [12354, Integer, [12354], [12354, 12354], 12354]
UTF-8 f09f9880: [128512, Integer, [128512], [128512, 128512], 128512]
");
        }

        /// <summary>
        /// A code above 0xFF in a single byte encoding is "invalid codepoint 0x100 in US-ASCII" to Integer#chr and to
        /// String#&lt;&lt; (CRuby 4.0's onigmo: ONIGERR_INVALID_CODE_POINT_VALUE), but "256 out of char range" for #&lt;&lt; onto a BINARY or
        /// US-ASCII string (rb_str_concat) and for #chr with no argument and no default_internal (Util/chr-matrix.rb).
        /// </summary>
        public void Integer_ChrSingleByte1() {
            TestOutput(@"
[-> { 256.chr(""US-ASCII"") }, -> { 0x110000.chr(""UTF-8"") }, -> { -1.chr }, -> { 256.chr }, -> { (2**32).chr(""UTF-8"") },
 -> { 0xd800.chr(""UTF-8"") }, -> { """".b << 256 }, -> { ""a"".encode(""ISO-8859-1"") << 300 }, -> { (2**40).chr(""UTF-8"") },
 -> { 256.chr(""ISO-8859-1"") }, -> { 0x80.chr(""US-ASCII"") }, -> { 0x100.chr(""Windows-1252"") }, -> { 0x81.chr(""Windows-1252"") },
 -> { 0xffff_ffff.chr(""ISO-8859-1"") }, -> { 0x1_0000_0000.chr(""ISO-8859-1"") }, -> { 0x8140.chr(""Shift_JIS"") }, -> { 0xffff.chr(""Shift_JIS"") },
 -> { $VERBOSE = nil; Encoding.default_internal = ""US-ASCII""; 256.chr }, -> { 0x80.chr }].each { |l| p((l.call rescue $!)) }
", @"
#<RangeError: invalid codepoint 0x100 in US-ASCII>
#<RangeError: 1114112 out of char range>
#<RangeError: -1 out of char range>
#<RangeError: 256 out of char range>
#<RangeError: 4294967296 out of char range>
#<RangeError: invalid codepoint 0xD800 in UTF-8>
#<RangeError: 256 out of char range>
#<RangeError: invalid codepoint 0x12C in ISO-8859-1>
#<RangeError: 1099511627776 out of char range>
#<RangeError: invalid codepoint 0x100 in ISO-8859-1>
#<RangeError: invalid codepoint 0x80 in US-ASCII>
#<RangeError: invalid codepoint 0x100 in Windows-1252>
""\x81""
#<RangeError: invalid codepoint 0xFFFFFFFF in ISO-8859-1>
#<RangeError: 4294967296 out of char range>
""\x{8140}""
#<RangeError: invalid codepoint 0xFFFF in Shift_JIS>
#<RangeError: invalid codepoint 0x100 in US-ASCII>
""\x80""
");
        }

        /// <summary>
        /// #tr! and #tr_s! (MRI's tr_trans): an empty string is nil, frozen or not; the sets' encodings are checked
        /// against the string's before the string is required to be modifiable.
        /// </summary>
        public void String_TranslateCheckOrder1() {
            TestOutput(@"
f = ""abc"".freeze; e = """".freeze; u = ""b"".encode(""UTF-16LE"").freeze
[-> { f.tr!(""x"", ""y"") }, -> { f.tr!(""a"", ""y"") }, -> { e.tr!(""a"", ""b"") }, -> { u.tr!(""b"", ""x"") },
 -> { f.tr_s!(""x"", ""y"") }, -> { e.tr_s!(""a"", ""b"") }, -> { u.tr_s!(""b"", ""x"") }, -> { f.tr!("""", ""y"") },
 -> { f.delete!(""x"") }, -> { e.delete!(""x"") }, -> { f.squeeze! }, -> { e.squeeze! }, -> { u.delete!(""x"") }, -> { u.squeeze!(""x"") },
 -> { u.count(""x"") }, -> { f.tr!(1, 2) }].each { |l| p((l.call rescue $!)) }
", @"
#<FrozenError: can't modify frozen String: ""abc"">
#<FrozenError: can't modify frozen String: ""abc"">
nil
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<FrozenError: can't modify frozen String: ""abc"">
nil
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<FrozenError: can't modify frozen String: ""abc"">
#<FrozenError: can't modify frozen String: ""abc"">
nil
#<FrozenError: can't modify frozen String: ""abc"">
#<FrozenError: can't modify frozen String: """">
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<TypeError: no implicit conversion of Integer into String>
");
        }

        /// <summary>
        /// Integer#chr and String#&lt;&lt; with an Integer, in the multibyte encodings: MRI's rb_enc_uint_chr takes the
        /// bytes of the number and accepts them when they are exactly one well formed character of the encoding -
        /// "invalid codepoint" when they are not, "out of char range" when the number is wider than the encoding's
        /// longest character. 0x80 and 0x100 were bytes of EUC-KR, 0x8431A430 (GB18030) and 0x8EA1A1A1 (EUC-TW)
        /// were out of range, and #&lt;&lt; refused every number above the int range as a bignum (Util/chr-matrix.rb).
        /// </summary>
        public void Integer_ChrMultibyte1() {
            TestOutput(@"
def t(l)
  v = begin; yield; rescue => e; ""#{e.class}: #{e.message}""; end
  puts ""#{l}: #{v.is_a?(String) && v.encoding != Encoding::UTF_8 ? v.unpack1('H*') : v}""
end
big = 2**64
{ 'GB18030' => [0x80, 0x100, 0x8130, 0x8140, 0x817f, 0x10000, 0x81308130, 0x84328130, 0x81308140, 0xffffffff],
  'EUC-TW' => [0xa1a1, 0x8ea1, 0x8ea1a1a1, 0x8eb1a1a1], 'EUC-KR' => [0x80, 0x100, 0xa1a1, 0xfe40, 0x10000],
  'Big5' => [0xa140, 0xff40, 0x10000], 'GBK' => [0x81, 0x8130, 0x8140], 'EUC-JP' => [0x8ee0, 0x8fa1a1, 0x1000000],
  'Emacs-Mule' => [0x80, 0x81fe, 0x8180, 0x90a1a1, 0x9ae0a0, 0x9aa0a1, 0x9cf0a0a0, 0x9df4a0a0],
  'stateless-ISO-2022-JP' => [0xa1a1, 0x8ea1], 'UTF8-MAC' => [0x80, 0x3042, 0x10ffff, 0x110000],
  'UTF-8' => [0xfffffffd, 0xfffffffe], 'UTF-32BE' => [0x3042, 0xd800, 0x110000, 0x7fffffff, 0x80000000],
  'UTF-32LE' => [0x81308130], 'UTF-16LE' => [0x110000, 0x81308130], 'US-ASCII' => [0x80, 0x100] }.each do |e, list|
  (list + [2**32, big, -1]).each do |n|
    t(""#{e} #{n.to_s(16)} chr"") { n.chr(e) }
    t(""#{e} #{n.to_s(16)} <<"") { (+'').force_encoding(e) << n }
  end
end
t('concat') { (+'').force_encoding('GB18030').concat(0x41, 0x8431a430, 0xa1a1) }
t('round trip') { s = [0x84, 0x31, 0xa4, 0x30].pack('C*').force_encoding('GB18030'); [s.ord, s.ord.chr('GB18030') == s] }
# %c puts the bytes of the number and does not ask whether they are a character
t('%c EUC-KR 0x100') { format('%c'.encode('EUC-KR'), 0x100) }
t('%c Big5 0x3042') { format('<%c>'.encode('Big5'), 0x3042) }
t('%c EUC-KR 0xa1a1') { '%c'.encode('EUC-KR') % 0xa1a1 }
", @"
GB18030 80 chr: RangeError: invalid codepoint 0x80 in GB18030
GB18030 80 <<: RangeError: invalid codepoint 0x80 in GB18030
GB18030 100 chr: RangeError: invalid codepoint 0x100 in GB18030
GB18030 100 <<: RangeError: invalid codepoint 0x100 in GB18030
GB18030 8130 chr: RangeError: invalid codepoint 0x8130 in GB18030
GB18030 8130 <<: RangeError: invalid codepoint 0x8130 in GB18030
GB18030 8140 chr: 8140
GB18030 8140 <<: 8140
GB18030 817f chr: RangeError: invalid codepoint 0x817F in GB18030
GB18030 817f <<: RangeError: invalid codepoint 0x817F in GB18030
GB18030 10000 chr: RangeError: invalid codepoint 0x10000 in GB18030
GB18030 10000 <<: RangeError: invalid codepoint 0x10000 in GB18030
GB18030 81308130 chr: 81308130
GB18030 81308130 <<: 81308130
GB18030 84328130 chr: 84328130
GB18030 84328130 <<: 84328130
GB18030 81308140 chr: RangeError: invalid codepoint 0x81308140 in GB18030
GB18030 81308140 <<: RangeError: invalid codepoint 0x81308140 in GB18030
GB18030 ffffffff chr: RangeError: invalid codepoint 0xFFFFFFFF in GB18030
GB18030 ffffffff <<: RangeError: invalid codepoint 0xFFFFFFFF in GB18030
GB18030 100000000 chr: RangeError: 4294967296 out of char range
GB18030 100000000 <<: RangeError: 4294967296 out of char range
GB18030 10000000000000000 chr: RangeError: bignum out of char range
GB18030 10000000000000000 <<: RangeError: bignum out of char range
GB18030 -1 chr: RangeError: -1 out of char range
GB18030 -1 <<: RangeError: -1 out of char range
EUC-TW a1a1 chr: a1a1
EUC-TW a1a1 <<: a1a1
EUC-TW 8ea1 chr: RangeError: invalid codepoint 0x8EA1 in EUC-TW
EUC-TW 8ea1 <<: RangeError: invalid codepoint 0x8EA1 in EUC-TW
EUC-TW 8ea1a1a1 chr: 8ea1a1a1
EUC-TW 8ea1a1a1 <<: 8ea1a1a1
EUC-TW 8eb1a1a1 chr: RangeError: invalid codepoint 0x8EB1A1A1 in EUC-TW
EUC-TW 8eb1a1a1 <<: RangeError: invalid codepoint 0x8EB1A1A1 in EUC-TW
EUC-TW 100000000 chr: RangeError: 4294967296 out of char range
EUC-TW 100000000 <<: RangeError: 4294967296 out of char range
EUC-TW 10000000000000000 chr: RangeError: bignum out of char range
EUC-TW 10000000000000000 <<: RangeError: bignum out of char range
EUC-TW -1 chr: RangeError: -1 out of char range
EUC-TW -1 <<: RangeError: -1 out of char range
EUC-KR 80 chr: RangeError: invalid codepoint 0x80 in EUC-KR
EUC-KR 80 <<: RangeError: invalid codepoint 0x80 in EUC-KR
EUC-KR 100 chr: RangeError: invalid codepoint 0x100 in EUC-KR
EUC-KR 100 <<: RangeError: invalid codepoint 0x100 in EUC-KR
EUC-KR a1a1 chr: a1a1
EUC-KR a1a1 <<: a1a1
EUC-KR fe40 chr: RangeError: invalid codepoint 0xFE40 in EUC-KR
EUC-KR fe40 <<: RangeError: invalid codepoint 0xFE40 in EUC-KR
EUC-KR 10000 chr: RangeError: 65536 out of char range
EUC-KR 10000 <<: RangeError: 65536 out of char range
EUC-KR 100000000 chr: RangeError: 4294967296 out of char range
EUC-KR 100000000 <<: RangeError: 4294967296 out of char range
EUC-KR 10000000000000000 chr: RangeError: bignum out of char range
EUC-KR 10000000000000000 <<: RangeError: bignum out of char range
EUC-KR -1 chr: RangeError: -1 out of char range
EUC-KR -1 <<: RangeError: -1 out of char range
Big5 a140 chr: a140
Big5 a140 <<: a140
Big5 ff40 chr: RangeError: invalid codepoint 0xFF40 in Big5
Big5 ff40 <<: RangeError: invalid codepoint 0xFF40 in Big5
Big5 10000 chr: RangeError: 65536 out of char range
Big5 10000 <<: RangeError: 65536 out of char range
Big5 100000000 chr: RangeError: 4294967296 out of char range
Big5 100000000 <<: RangeError: 4294967296 out of char range
Big5 10000000000000000 chr: RangeError: bignum out of char range
Big5 10000000000000000 <<: RangeError: bignum out of char range
Big5 -1 chr: RangeError: -1 out of char range
Big5 -1 <<: RangeError: -1 out of char range
GBK 81 chr: RangeError: invalid codepoint 0x81 in GBK
GBK 81 <<: RangeError: invalid codepoint 0x81 in GBK
GBK 8130 chr: RangeError: invalid codepoint 0x8130 in GBK
GBK 8130 <<: RangeError: invalid codepoint 0x8130 in GBK
GBK 8140 chr: 8140
GBK 8140 <<: 8140
GBK 100000000 chr: RangeError: 4294967296 out of char range
GBK 100000000 <<: RangeError: 4294967296 out of char range
GBK 10000000000000000 chr: RangeError: bignum out of char range
GBK 10000000000000000 <<: RangeError: bignum out of char range
GBK -1 chr: RangeError: -1 out of char range
GBK -1 <<: RangeError: -1 out of char range
EUC-JP 8ee0 chr: 8ee0
EUC-JP 8ee0 <<: 8ee0
EUC-JP 8fa1a1 chr: 8fa1a1
EUC-JP 8fa1a1 <<: 8fa1a1
EUC-JP 1000000 chr: RangeError: 16777216 out of char range
EUC-JP 1000000 <<: RangeError: 16777216 out of char range
EUC-JP 100000000 chr: RangeError: 4294967296 out of char range
EUC-JP 100000000 <<: RangeError: 4294967296 out of char range
EUC-JP 10000000000000000 chr: RangeError: bignum out of char range
EUC-JP 10000000000000000 <<: RangeError: bignum out of char range
EUC-JP -1 chr: RangeError: -1 out of char range
EUC-JP -1 <<: RangeError: -1 out of char range
Emacs-Mule 80 chr: RangeError: invalid codepoint 0x80 in Emacs-Mule
Emacs-Mule 80 <<: RangeError: invalid codepoint 0x80 in Emacs-Mule
Emacs-Mule 81fe chr: 81fe
Emacs-Mule 81fe <<: 81fe
Emacs-Mule 8180 chr: RangeError: invalid codepoint 0x8180 in Emacs-Mule
Emacs-Mule 8180 <<: RangeError: invalid codepoint 0x8180 in Emacs-Mule
Emacs-Mule 90a1a1 chr: 90a1a1
Emacs-Mule 90a1a1 <<: 90a1a1
Emacs-Mule 9ae0a0 chr: 9ae0a0
Emacs-Mule 9ae0a0 <<: 9ae0a0
Emacs-Mule 9aa0a1 chr: RangeError: invalid codepoint 0x9AA0A1 in Emacs-Mule
Emacs-Mule 9aa0a1 <<: RangeError: invalid codepoint 0x9AA0A1 in Emacs-Mule
Emacs-Mule 9cf0a0a0 chr: 9cf0a0a0
Emacs-Mule 9cf0a0a0 <<: 9cf0a0a0
Emacs-Mule 9df4a0a0 chr: RangeError: invalid codepoint 0x9DF4A0A0 in Emacs-Mule
Emacs-Mule 9df4a0a0 <<: RangeError: invalid codepoint 0x9DF4A0A0 in Emacs-Mule
Emacs-Mule 100000000 chr: RangeError: 4294967296 out of char range
Emacs-Mule 100000000 <<: RangeError: 4294967296 out of char range
Emacs-Mule 10000000000000000 chr: RangeError: bignum out of char range
Emacs-Mule 10000000000000000 <<: RangeError: bignum out of char range
Emacs-Mule -1 chr: RangeError: -1 out of char range
Emacs-Mule -1 <<: RangeError: -1 out of char range
stateless-ISO-2022-JP a1a1 chr: RangeError: invalid codepoint 0xA1A1 in stateless-ISO-2022-JP
stateless-ISO-2022-JP a1a1 <<: RangeError: invalid codepoint 0xA1A1 in stateless-ISO-2022-JP
stateless-ISO-2022-JP 8ea1 chr: 8ea1
stateless-ISO-2022-JP 8ea1 <<: 8ea1
stateless-ISO-2022-JP 100000000 chr: RangeError: 4294967296 out of char range
stateless-ISO-2022-JP 100000000 <<: RangeError: 4294967296 out of char range
stateless-ISO-2022-JP 10000000000000000 chr: RangeError: bignum out of char range
stateless-ISO-2022-JP 10000000000000000 <<: RangeError: bignum out of char range
stateless-ISO-2022-JP -1 chr: RangeError: -1 out of char range
stateless-ISO-2022-JP -1 <<: RangeError: -1 out of char range
UTF8-MAC 80 chr: c280
UTF8-MAC 80 <<: c280
UTF8-MAC 3042 chr: e38182
UTF8-MAC 3042 <<: e38182
UTF8-MAC 10ffff chr: f48fbfbf
UTF8-MAC 10ffff <<: f48fbfbf
UTF8-MAC 110000 chr: RangeError: 1114112 out of char range
UTF8-MAC 110000 <<: RangeError: 1114112 out of char range
UTF8-MAC 100000000 chr: RangeError: 4294967296 out of char range
UTF8-MAC 100000000 <<: RangeError: 4294967296 out of char range
UTF8-MAC 10000000000000000 chr: RangeError: bignum out of char range
UTF8-MAC 10000000000000000 <<: RangeError: bignum out of char range
UTF8-MAC -1 chr: RangeError: -1 out of char range
UTF8-MAC -1 <<: RangeError: -1 out of char range
UTF-8 fffffffd chr: RangeError: 4294967293 out of char range
UTF-8 fffffffd <<: RangeError: 4294967293 out of char range
UTF-8 fffffffe chr: RangeError: invalid codepoint 0xFFFFFFFE in UTF-8
UTF-8 fffffffe <<: RangeError: invalid codepoint 0xFFFFFFFE in UTF-8
UTF-8 100000000 chr: RangeError: 4294967296 out of char range
UTF-8 100000000 <<: RangeError: 4294967296 out of char range
UTF-8 10000000000000000 chr: RangeError: bignum out of char range
UTF-8 10000000000000000 <<: RangeError: bignum out of char range
UTF-8 -1 chr: RangeError: -1 out of char range
UTF-8 -1 <<: RangeError: -1 out of char range
UTF-32BE 3042 chr: 00003042
UTF-32BE 3042 <<: 00003042
UTF-32BE d800 chr: RangeError: invalid codepoint 0xD800 in UTF-32BE
UTF-32BE d800 <<: RangeError: invalid codepoint 0xD800 in UTF-32BE
UTF-32BE 110000 chr: RangeError: invalid codepoint 0x110000 in UTF-32BE
UTF-32BE 110000 <<: RangeError: invalid codepoint 0x110000 in UTF-32BE
UTF-32BE 7fffffff chr: RangeError: invalid codepoint 0x7FFFFFFF in UTF-32BE
UTF-32BE 7fffffff <<: RangeError: invalid codepoint 0x7FFFFFFF in UTF-32BE
UTF-32BE 80000000 chr: RangeError: invalid codepoint 0x80000000 in UTF-32BE
UTF-32BE 80000000 <<: RangeError: invalid codepoint 0x80000000 in UTF-32BE
UTF-32BE 100000000 chr: RangeError: 4294967296 out of char range
UTF-32BE 100000000 <<: RangeError: 4294967296 out of char range
UTF-32BE 10000000000000000 chr: RangeError: bignum out of char range
UTF-32BE 10000000000000000 <<: RangeError: bignum out of char range
UTF-32BE -1 chr: RangeError: -1 out of char range
UTF-32BE -1 <<: RangeError: -1 out of char range
UTF-32LE 81308130 chr: RangeError: invalid codepoint 0x81308130 in UTF-32LE
UTF-32LE 81308130 <<: RangeError: invalid codepoint 0x81308130 in UTF-32LE
UTF-32LE 100000000 chr: RangeError: 4294967296 out of char range
UTF-32LE 100000000 <<: RangeError: 4294967296 out of char range
UTF-32LE 10000000000000000 chr: RangeError: bignum out of char range
UTF-32LE 10000000000000000 <<: RangeError: bignum out of char range
UTF-32LE -1 chr: RangeError: -1 out of char range
UTF-32LE -1 <<: RangeError: -1 out of char range
UTF-16LE 110000 chr: RangeError: invalid codepoint 0x110000 in UTF-16LE
UTF-16LE 110000 <<: RangeError: invalid codepoint 0x110000 in UTF-16LE
UTF-16LE 81308130 chr: RangeError: invalid codepoint 0x81308130 in UTF-16LE
UTF-16LE 81308130 <<: RangeError: invalid codepoint 0x81308130 in UTF-16LE
UTF-16LE 100000000 chr: RangeError: 4294967296 out of char range
UTF-16LE 100000000 <<: RangeError: 4294967296 out of char range
UTF-16LE 10000000000000000 chr: RangeError: bignum out of char range
UTF-16LE 10000000000000000 <<: RangeError: bignum out of char range
UTF-16LE -1 chr: RangeError: -1 out of char range
UTF-16LE -1 <<: RangeError: -1 out of char range
US-ASCII 80 chr: RangeError: invalid codepoint 0x80 in US-ASCII
US-ASCII 80 <<: 80
US-ASCII 100 chr: RangeError: invalid codepoint 0x100 in US-ASCII
US-ASCII 100 <<: RangeError: 256 out of char range
US-ASCII 100000000 chr: RangeError: 4294967296 out of char range
US-ASCII 100000000 <<: RangeError: 4294967296 out of char range
US-ASCII 10000000000000000 chr: RangeError: bignum out of char range
US-ASCII 10000000000000000 <<: RangeError: bignum out of char range
US-ASCII -1 chr: RangeError: -1 out of char range
US-ASCII -1 <<: RangeError: -1 out of char range
concat: 418431a430a1a1
round trip: [2217845808, true]
%c EUC-KR 0x100: 0100
%c Big5 0x3042: 3c30423e
%c EUC-KR 0xa1a1: a1a1
");
        }

        /// <summary>
        /// CESU-8 (MRI's enc/cesu_8.c): a character outside the BMP is a surrogate pair in six
        /// bytes, a lone surrogate is invalid, and the code points are Unicode's, as they are in
        /// UTF-8's carrier variants. Util/cesu8-matrix.rb has the rest.
        /// </summary>
        public void String_Cesu8_1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  v = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.inspect}""
end
def hex(s) = s.unpack1('H*')
['e38182', 'eda0bdedb880', 'edb280', 'eda080', 'eda0', 'f09f9880', '7f', 'eda08061', '61eda080eda080'].each do |h|
  s = [h].pack('H*').force_encoding('CESU-8')
  t(h) { [s.valid_encoding?, s.length, s.chars.map { hex(_1) }, hex(s.scrub), s.inspect] }
  t(""#{h} ord"") { [s.ord, s.codepoints, hex(s.succ)] }
  t(""#{h} encode"") { hex(s.encode('UTF-8')) }
end
t('U+1F600') { c = ""\u{1f600}"".encode('CESU-8'); [hex(c), c.length, c.encode('UTF-8') == ""\u{1f600}""] }
t('KDDI') { s = [0xe3, 0x81, 0x82].pack('C*').force_encoding('UTF8-KDDI'); [s.ord, s.inspect, hex(s.succ)] }
", @"
e38182: [true, 1, [""e38182""], ""e38182"", ""\""\\u3042\""""]
e38182 ord: [12354, [12354], ""e38183""]
e38182 encode: ""e38182""
eda0bdedb880: [true, 1, [""eda0bdedb880""], ""eda0bdedb880"", ""\""\\u{1F600}\""""]
eda0bdedb880 ord: [128512, [128512], ""eda0bdedb881""]
eda0bdedb880 encode: ""f09f9880""
edb280: [false, 3, [""ed"", ""b2"", ""80""], ""3f3f3f"", ""\""\\xED\\xB2\\x80\""""]
edb280 ord: [ArgumentError, ""invalid byte sequence in CESU-8""]
edb280 encode: [Encoding::InvalidByteSequenceError, ""\""\\xED\"" followed by \""\\xB2\"" on CESU-8""]
eda080: [false, 3, [""ed"", ""a0"", ""80""], ""3f"", ""\""\\xED\\xA0\\x80\""""]
eda080 ord: [ArgumentError, ""invalid byte sequence in CESU-8""]
eda080 encode: [Encoding::InvalidByteSequenceError, ""incomplete \""\\xED\\xA0\\x80\"" on CESU-8""]
eda0: [false, 2, [""ed"", ""a0""], ""3f"", ""\""\\xED\\xA0\""""]
eda0 ord: [ArgumentError, ""invalid byte sequence in CESU-8""]
eda0 encode: [Encoding::InvalidByteSequenceError, ""incomplete \""\\xED\\xA0\"" on CESU-8""]
f09f9880: [false, 4, [""f0"", ""9f"", ""98"", ""80""], ""3f3f3f3f"", ""\""\\xF0\\x9F\\x98\\x80\""""]
f09f9880 ord: [ArgumentError, ""invalid byte sequence in CESU-8""]
f09f9880 encode: [Encoding::InvalidByteSequenceError, ""\""\\xF0\"" on CESU-8""]
7f: [true, 1, [""7f""], ""7f"", ""\""\\u007F\""""]
7f ord: [127, [127], ""0100""]
7f encode: ""7f""
eda08061: [false, 4, [""ed"", ""a0"", ""80"", ""61""], ""3f61"", ""\""\\xED\\xA0\\x80a\""""]
eda08061 ord: [ArgumentError, ""invalid byte sequence in CESU-8""]
eda08061 encode: [Encoding::InvalidByteSequenceError, ""\""\\xED\\xA0\\x80\"" followed by \""a\"" on CESU-8""]
61eda080eda080: [false, 7, [""61"", ""ed"", ""a0"", ""80"", ""ed"", ""a0"", ""80""], ""613f3f3f"", ""\""a\\xED\\xA0\\x80\\xED\\xA0\\x80\""""]
61eda080eda080 ord: [ArgumentError, ""invalid byte sequence in CESU-8""]
61eda080eda080 encode: [Encoding::InvalidByteSequenceError, ""\""\\xED\\xA0\\x80\\xED\"" followed by \""\\xA0\"" on CESU-8""]
U+1F600: [""eda0bdedb880"", 1, true]
KDDI: [12354, ""\""\\u3042\"""", ""e38183""]
");
        }

        /// <summary>
        /// Emacs-Mule (MRI's enc/emacs_mule.c) reads characters of two to four bytes, numbered by
        /// their bytes, and Onigmo calls each of them ALPHA, which #succ goes by.
        /// Util/emacs-mule-matrix.rb has the rest.
        /// </summary>
        public void String_EmacsMule1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  v = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.inspect}""
end
def hex(s) = s.unpack1('H*')
%w[81a0 92a4a2 9ae0a0a0 9cf0a0a0 9cf5a0a0 92a4 4192a4a2814281a0 7a8fff 7a9dfeffff 4281a0].each do |h|
  s = [h].pack('H*').force_encoding('Emacs-Mule')
  t(h) { [s.valid_encoding?, s.length, s.chars.map { hex(_1) }, hex(s.scrub), s.inspect] }
  t(""#{h} ord"") { [(s.ord rescue $!.class), hex(s.reverse), hex(s.succ)] }
end
t('stateless') { s = ""あ"".encode('EUC-JP').encode('stateless-ISO-2022-JP'); [hex(s), s.length, s.ord, hex(s.succ)] }
", @"
81a0: [true, 1, [""81a0""], ""81a0"", ""\""\\x{81A0}\""""]
81a0 ord: [33184, ""81a0"", ""81a1""]
92a4a2: [true, 1, [""92a4a2""], ""92a4a2"", ""\""\\x{92A4A2}\""""]
92a4a2 ord: [9610402, ""92a4a2"", ""92a4a3""]
9ae0a0a0: [false, 2, [""9ae0a0"", ""a0""], ""9ae0a03f"", ""\""\\x{9AE0A0}\\xA0\""""]
9ae0a0a0 ord: [10150048, ""a09ae0a0"", ""9ae0a1a0""]
9cf0a0a0: [true, 1, [""9cf0a0a0""], ""9cf0a0a0"", ""\""\\x{9CF0A0A0}\""""]
9cf0a0a0 ord: [2633015456, ""9cf0a0a0"", ""9cf0a0a1""]
9cf5a0a0: [false, 4, [""9c"", ""f5"", ""a0"", ""a0""], ""3f3f3f3f"", ""\""\\x9C\\xF5\\xA0\\xA0\""""]
9cf5a0a0 ord: [ArgumentError, ""a0a0f59c"", ""019cf5a0a0""]
92a4: [false, 2, [""92"", ""a4""], ""3f"", ""\""\\x92\\xA4\""""]
92a4 ord: [ArgumentError, ""a492"", ""0192a4""]
4192a4a2814281a0: [false, 5, [""41"", ""92a4a2"", ""81"", ""42"", ""81a0""], ""4192a4a23f4281a0"", ""\""A\\x{92A4A2}\\x81B\\x{81A0}\""""]
4192a4a2814281a0 ord: [65, ""81a0428192a4a241"", ""4192a4a2814281a1""]
7a8fff: [true, 2, [""7a"", ""8fff""], ""7a8fff"", ""\""z\\x{8FFF}\""""]
7a8fff ord: [122, ""8fff7a"", ""7a81a0""]
7a9dfeffff: [true, 2, [""7a"", ""9dfeffff""], ""7a9dfeffff"", ""\""z\\x{9DFEFFFF}\""""]
7a9dfeffff ord: [122, ""9dfeffff7a"", ""7a9cf0a0a0""]
4281a0: [true, 2, [""42"", ""81a0""], ""4281a0"", ""\""B\\x{81A0}\""""]
4281a0 ord: [66, ""81a042"", ""4281a1""]
stateless: [""92a4a2"", 1, 9610402, ""92a4a3""]
");
        }

        /// <summary>
        /// #inspect of a string in CESU-8 where the result is CESU-8 too passes its printable
        /// characters through, as UTF-8's; a legacy character of four bytes with the high bit set
        /// is still one braced escape (\x{81308130}).
        /// </summary>
        public void String_InspectUnicodeCarriers1() {
            TestOutput(@"
require 'ruby4'
class X
  def initialize(s) = @s = s
  def inspect = @s
end
p [X.new([0x81, 0x30, 0x81, 0x30].pack('C*').force_encoding('GB18030'))].inspect
p [X.new([0x9c, 0xf0, 0xa0, 0xa0].pack('C*').force_encoding('Emacs-Mule'))].inspect
verbose, $VERBOSE = $VERBOSE, nil
Encoding.default_internal = 'CESU-8'
$VERBOSE = verbose
['e38182', '7f', 'eda08062ff', 'eda0bdedb880', 'efbfbfff'].each do |h|
  i = [h].pack('H*').force_encoding('CESU-8').inspect
  p [i.encoding, i.b]
end
", @"
""[\\x{81308130}]""
""[\\x{9CF0A0A0}]""
[#<Encoding:CESU-8>, ""\""\xE3\x81\x82\""""]
[#<Encoding:CESU-8>, ""\""\\u007F\""""]
[#<Encoding:CESU-8>, ""\""\\xED\\xA0\\x80b\\xFF\""""]
[#<Encoding:CESU-8>, ""\""\xED\xA0\xBD\xED\xB8\x80\""""]
[#<Encoding:CESU-8>, ""\""\\uFFFF\\xFF\""""]
");
        }

        /// <summary>
        /// #succ steps a letter or digit outside the BMP as one code point, in UTF-8 and CESU-8:
        /// "\u{10400}!".succ is "\u{10401}!", as in CRuby, where it was "\u{10400}\"".
        /// </summary>
        public void String_SuccSupplementary1() {
            TestOutput(@"
def u(s) = s.unpack('U*').map { _1.to_s(16) }.join(',')
[0x10400, 0x1044F, 0x104A9, 0x1D7D7, 0x1F600, 0x3042].each do |c|
  ch = [c].pack('U')
  [""#{ch}!"", ""z#{ch}"", ""#{ch}9"", ""9#{ch}""].each do |s|
    puts ""#{u(s)}: #{u(s.succ)} #{u(s.encode('CESU-8').succ.encode('UTF-8'))}""
  end
end
", @"
10400,21: 10401,21 10401,21
7a,10400: 7a,10401 7a,10401
10400,39: 10401,30 10401,30
39,10400: 39,10401 39,10401
1044f,21: 10450,21 10450,21
7a,1044f: 7a,10450 7a,10450
1044f,39: 10450,30 10450,30
39,1044f: 39,10450 39,10450
104a9,21: 104a1,104a0,21 104a1,104a0,21
7a,104a9: 61,61,104a0 61,61,104a0
104a9,39: 104a1,104a0,30 104a1,104a0,30
39,104a9: 31,30,104a0 31,30,104a0
1d7d7,21: 1d7d8,21 1d7d8,21
7a,1d7d7: 7a,1d7d8 7a,1d7d8
1d7d7,39: 1d7d8,30 1d7d8,30
39,1d7d7: 39,1d7d8 39,1d7d8
1f600,21: 1f600,22 1f600,22
7a,1f600: 61,61,1f600 61,61,1f600
1f600,39: 1f600,31,30 1f600,31,30
39,1f600: 31,30,1f600 31,30,1f600
3042,21: 3043,21 3043,21
7a,3042: 7a,3043 7a,3043
3042,39: 3043,30 3043,30
39,3042: 39,3043 39,3043
");
        }

        /// <summary>
        /// Converting to UTF8-MAC writes each character decomposed by Apple's table, and converting
        /// from it composes pairs back (MRI's enc/trans/utf8_mac.c); a UTF8-MAC conversion's default
        /// replacement is "?". Util/utf8-mac-matrix.rb has the rest.
        /// </summary>
        public void String_Utf8Mac1() {
            TestOutput(@"
def h(s) = s.unpack1('H*')
['c3a9', 'e382ac', 'eab081', 'e284ab', 'e1ba9bcca3', 'c3bf', 'e0a598', 'ce90', 'f48fbfbf'].each do |x|
  u = [x].pack('H*').force_encoding('UTF-8')
  to = begin; h(u.encode('UTF8-MAC')); rescue => e; e.class; end
  from = h(u.encode('UTF8-MAC').force_encoding('UTF8-MAC').encode('UTF-8')) rescue $!.class
  puts ""#{x}: #{to} #{from}""
end
p h(['65cc81cc81', 'e18480e185a1e186a8', 'e0a495e0a4bc'].map { [_1].pack('H*') }.join.force_encoding('UTF8-MAC').encode('UTF-8'))
ec = Encoding::Converter.new('UTF8-MAC', 'UTF-8')
p [h(ec.convert('e')), h(ec.convert([0xcc, 0x81].pack('C*'))), h(ec.convert('x')), h(ec.finish)]
p [Encoding::Converter.new('UTF-8', 'UTF8-MAC').replacement, Encoding::Converter.new('UTF-8', 'CESU-8').replacement.dump]
p h(""e\xff"".dup.force_encoding('UTF8-MAC').encode('UTF-8', invalid: :replace))
", @"
c3a9: 65cc81 c3a9
e382ac: e382abe38299 e382ac
eab081: e18480e185a1e186a8 eab081
e284ab: e284ab e284ab
e1ba9bcca3: c5bfcc87cca3 e1ba9bcca3
c3bf: 79cc88 c3bf
e0a598: e0a495e0a4bc e0a495e0a4bc
ce90: ce90 ce90
f48fbfbf: Encoding::UndefinedConversionError Encoding::UndefinedConversionError
""c3a9cc81eab081e0a495e0a4bc""
["""", """", ""c3a9"", ""78""]
[""?"", ""\""\\uFFFD\""""]
""653f""
");
        }

        /// <summary>
        /// #inspect of a string in the encoding the result is in, one without Unicode's tables:
        /// a character MRI's rb_enc_isprint calls printable is written as itself, the rest escaped.
        /// Util/inspect-own-encoding-matrix.rb has the rest.
        /// </summary>
        public void String_InspectOwnEncoding1() {
            TestOutput(@"
require 'ruby4'
def inspect_in(encoding, hex)
  v, $VERBOSE = $VERBOSE, nil
  Encoding.default_internal = encoding
  $VERBOSE = v
  i = [hex].pack('H*').force_encoding(encoding).inspect
  ""#{i.encoding} #{i.b.unpack1('H*')}""
ensure
  v, $VERBOSE = $VERBOSE, nil
  Encoding.default_internal = nil
  $VERBOSE = v
end
[['EUC-JP', '61a4a20a7f23'], ['EUC-JP', 'adf4a4'], ['Shift_JIS', '82a0a1ff'], ['GBK', 'b0a180'], ['ISO-8859-1', '809fa0e9'],
 ['Windows-1252', '808285'], ['IBM437', '80'], ['TIS-620', 'a0db'], ['EUC-JP', '237ba4a2']].each do |e, h|
  puts ""#{e} #{h}: #{inspect_in(e, h)}""
end
", @"
EUC-JP 61a4a20a7f23: EUC-JP 2261a4a25c6e5c7837462322
EUC-JP adf4a4: EUC-JP 22adf45c78413422
Shift_JIS 82a0a1ff: Shift_JIS 2282a0a15c78464622
GBK b0a180: GBK 22b0a15c78383022
ISO-8859-1 809fa0e9: ISO-8859-1 225c7838305c783946a0e922
Windows-1252 808285: Windows-1252 22805c7838325c78383522
IBM437 80: IBM437 225c78383022
TIS-620 a0db: TIS-620 22a05c78444222
EUC-JP 237ba4a2: EUC-JP 225c237ba4a222
");
        }

        /// <summary>
        /// The %c directive, as MRI's rb_str_format has it: the argument is read as an int (NUM2INT, with its
        /// messages), the encoding of the format says how long the character of the number is, "invalid character"
        /// when it has no length for it, and that many bytes of the number are put without asking whether they are a
        /// well formed character - "\x80" in Shift_JIS, "\x01\x00" in EUC-KR, a surrogate's three bytes in UTF-8. A
        /// single byte encoding refuses a number above 0xFF with a RangeError instead (Util/format-c-matrix.rb).
        /// </summary>
        public void Format_Char2() {
            TestOutput(@"
def t(l)
  v = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.is_a?(String) ? ""#{v.encoding} #{v.unpack1('H*')}"" : v.inspect}""
end
{ 'UTF-8' => [0x41, 0x3042, 0xd800, 0x10ffff, 0x110000], 'US-ASCII' => [0x7f, 0x80, 0x100], 'BINARY' => [0xff, 0x100],
  'ISO-8859-1' => [0xe9, 0x100], 'Shift_JIS' => [0x80, 0x81, 0xa1, 0x100, 0x3042, 0x8140, 0x81fd, 0x10000],
  'EUC-JP' => [0x80, 0x8140, 0x8ee0, 0xa1a1, 0x8fa1a1, 0x10000], 'EUC-KR' => [0x80, 0x100, 0xa1a1, 0x10000],
  'GB18030' => [0x100, 0x10000, 0x7fffffff], 'EUC-TW' => [0x8ea1a1], 'Emacs-Mule' => [0x80, 0x8100, 0x10ffff, 0x7fffffff],
  'CESU-8' => [0x10000], 'UTF8-MAC' => [0x3042] }.each do |e, list|
  list.each { |n| t(""#{e} #{n.to_s(16)}"") { '<%c>'.dup.force_encoding(e) % n } }
end
[2**31, -2**31, -2**31 - 1, 2**64, -1, 65.9, 1e20, :a, 'xy', ''].each { |v| t(""arg #{v.inspect}"") { '%c' % [v] } }
t('width') { '%3c|%-3c|' % [0x3042, 0x41] }
t('width Shift_JIS') { format('%-3c|'.dup.force_encoding('Shift_JIS'), 0xa1) }
t('then %s') { format('%c%s'.dup.force_encoding('Shift_JIS'), 0xa1, [0x3042].pack('U')) }
t('then %s US-ASCII') { format('%c%s'.dup.force_encoding('US-ASCII'), 0xa1, [0x3042].pack('U')) }
t('%s then %c') { format('%s%c'.dup.force_encoding('Shift_JIS'), [0x3042].pack('U'), 0xa1).unpack1('H*') }
t('bytes kept') { [format('<%c>'.dup.force_encoding('EUC-JP'), 0x8fa2b7), format('<%c>'.dup.force_encoding('CESU-8'), 0xdc80)].map { _1.unpack1('H*') } }
", @"
UTF-8 41: UTF-8 3c413e
UTF-8 3042: UTF-8 3ce381823e
UTF-8 d800: UTF-8 3ceda0803e
UTF-8 10ffff: UTF-8 3cf48fbfbf3e
UTF-8 110000: [ArgumentError, ""invalid character""]
US-ASCII 7f: US-ASCII 3c7f3e
US-ASCII 80: ASCII-8BIT 3c803e
US-ASCII 100: [RangeError, ""256 out of char range""]
BINARY ff: ASCII-8BIT 3cff3e
BINARY 100: [RangeError, ""256 out of char range""]
ISO-8859-1 e9: ISO-8859-1 3ce93e
ISO-8859-1 100: [ArgumentError, ""invalid character""]
Shift_JIS 80: Shift_JIS 3c803e
Shift_JIS 81: [ArgumentError, ""invalid character""]
Shift_JIS a1: Shift_JIS 3ca13e
Shift_JIS 100: [ArgumentError, ""invalid character""]
Shift_JIS 3042: Shift_JIS 3c30423e
Shift_JIS 8140: Shift_JIS 3c81403e
Shift_JIS 81fd: [ArgumentError, ""invalid character""]
Shift_JIS 10000: [ArgumentError, ""invalid character""]
EUC-JP 80: [ArgumentError, ""invalid character""]
EUC-JP 8140: [ArgumentError, ""invalid character""]
EUC-JP 8ee0: EUC-JP 3c8ee03e
EUC-JP a1a1: EUC-JP 3ca1a13e
EUC-JP 8fa1a1: EUC-JP 3c8fa1a13e
EUC-JP 10000: [ArgumentError, ""invalid character""]
EUC-KR 80: EUC-KR 3c803e
EUC-KR 100: EUC-KR 3c01003e
EUC-KR a1a1: EUC-KR 3ca1a13e
EUC-KR 10000: [ArgumentError, ""invalid character""]
GB18030 100: GB18030 3c01003e
GB18030 10000: GB18030 3c0100003e
GB18030 7fffffff: GB18030 3c7fffffff3e
EUC-TW 8ea1a1: EUC-TW 3c8ea1a13e
Emacs-Mule 80: [ArgumentError, ""invalid character""]
Emacs-Mule 8100: Emacs-Mule 3c81003e
Emacs-Mule 10ffff: Emacs-Mule 3c10ff3e
Emacs-Mule 7fffffff: Emacs-Mule 3c7fffff3e
CESU-8 10000: CESU-8 3ceda080edb0803e
UTF8-MAC 3042: UTF8-MAC 3ce381823e
arg 2147483648: [RangeError, ""integer 2147483648 too big to convert to 'int'""]
arg -2147483648: [ArgumentError, ""invalid character""]
arg -2147483649: [RangeError, ""integer -2147483649 too small to convert to 'int'""]
arg 18446744073709551616: [RangeError, ""bignum too big to convert into 'long'""]
arg -1: [ArgumentError, ""invalid character""]
arg 65.9: UTF-8 41
arg 1.0e+20: [RangeError, ""float 1e+20 out of range of integer""]
arg :a: [TypeError, ""no implicit conversion of Symbol into Integer""]
arg ""xy"": UTF-8 78
arg """": UTF-8 
width: UTF-8 2020e381827c4120207c
width Shift_JIS: Shift_JIS a120207c
then %s: [Encoding::CompatibilityError, ""incompatible character encodings: Shift_JIS and UTF-8""]
then %s US-ASCII: [Encoding::CompatibilityError, ""incompatible character encodings: BINARY (ASCII-8BIT) and UTF-8""]
%s then %c: US-ASCII 65333831383263326131
bytes kept: [""3c8fa2b73e"", ""3cedb2803e""]
");
        }

        /// <summary>
        /// String#encode and #encode! take their options as keywords only: a positional Hash, or an object with #to_hash, is an
        /// encoding (TypeError), and a third positional argument too many; a keyword hash, **obj included, is the options. Util/encode-matrix.rb.
        /// </summary>
        public void String_EncodeKeywordOptionsOnly1() {
            TestOutput(@"
require 'ruby4'
class ToHashOptions; def to_hash = {undef: :replace}; end
s = ""あ""
[-> { s.encode(""US-ASCII"", ToHashOptions.new) }, -> { s.encode(""US-ASCII"", ""UTF-8"", ToHashOptions.new) }, -> { s.encode(""US-ASCII"", **ToHashOptions.new) },
 -> { s.encode(""US-ASCII"", {undef: :replace}) }, -> { s.encode(ToHashOptions.new) }, -> { s.dup.encode!(""US-ASCII"", ToHashOptions.new) }].each { |l| p((l.call rescue $!)) }
", @"
#<TypeError: no implicit conversion of ToHashOptions into String>
#<ArgumentError: wrong number of arguments (given 3, expected 0..2)>
""?""
#<TypeError: no implicit conversion of Hash into String>
#<TypeError: no implicit conversion of ToHashOptions into String>
#<TypeError: no implicit conversion of ToHashOptions into String>
");
        }

        /// <summary>
        /// String#lines in UTF-16 and UTF-32 splits the way MRI's rb_str_enumerate_lines does: the separator is searched for a
        /// character's width at a time (a one-byte one at any byte), and a hit that is not at a character's head moves the line's
        /// start to the next head, past the end for a broken UTF-32 tail (CRuby's TestString#test_lines).
        /// </summary>
        public void String_LinesWideBrokenSeparator1() {
            TestOutput(@"
require 'ruby4'
u32 = Encoding::UTF_32LE
p (+""AB"").force_encoding(u32).lines((+""B"").force_encoding(u32))
p (+""ABCDE"").force_encoding(Encoding::UTF_32BE).lines((+""B"").force_encoding(Encoding::UTF_32BE)).map(&:bytes)
p (+""ABC"").force_encoding(Encoding::UTF_16BE).lines((+""B"").force_encoding(Encoding::UTF_16BE)).map(&:bytes)
s = ""䉁C"".encode(""UTF-16LE"")
p s.lines(""䍂"".encode(""UTF-16LE"")).map(&:bytes)
p ""a\u{1F600}b\u{1F600}"".encode(""UTF-16LE"").lines(""b"".encode(""UTF-16LE"")).map { |l| l.encode(""UTF-8"").codepoints }
p ""ab\ncd"".encode(""UTF-32BE"").lines(""\n"".encode(""UTF-32BE"")).map { |l| l.encode(""UTF-8"").codepoints }
p (+""ABCDE"").force_encoding(u32).each_line((+""B"").force_encoding(u32)).map(&:bytes)
", @"
[]
[[69]]
[[67]]
[[65, 66, 67, 0]]
[[97, 128512, 98], [128512]]
[[97, 98, 10], [99, 100]]
[[69]]
");
        }

        /// <summary>
        /// String#setbyte and #<< report a chilled receiver's first mutation before they read its length or encoding, as MRI's
        /// rb_str_setbyte and rb_str_buf_append do: a Warning.warn that changes the string then changes what they see (CRuby's
        /// TestString#test_setbyte_chilled_string_warning and #test_concat_chilled_string_warning).
        /// </summary>
        public void String_ChilledWarningChangesReceiver1() {
            TestOutput(@"
Warning[:deprecated] = true
module ShrinkOnWarning
  def warn(message, category: nil, **kwargs)
    return super unless category == :deprecated
    $target.replace($replacement)
    nil
  end
end
Warning.extend(ShrinkOnWarning)
[7, -7].each do |i|
  $target = ""abcdefghij""
  $replacement = ""ab""
  begin
    $target.setbyte(i, 0)
  rescue IndexError => e
    p e
  end
end
$target = ""abcdefghij""
$replacement = ""\xff\xfe"".b
$target << $target
p $target, $target.encoding
$target = ""abcdefghij""
$replacement = ""abc""
p $target.setbyte(1, 66), $target
", @"
#<IndexError: index 7 out of string>
#<IndexError: index -7 out of string>
""\xFF\xFE\xFF\xFE""
#<Encoding:BINARY (ASCII-8BIT)>
66
""aBc""
");
        }

        /// <summary>
        /// #partition and #rpartition with a String separator are answered in C# (rb_str_partition): the separator in the
        /// answer is the argument itself, the other pieces are plain Strings of the receiver's encoding, and the empty
        /// pieces of a separator that is not found are two Strings.
        /// </summary>
        public void String_PartitionString1() {
            TestOutput(@"
class PS < String; end
q = '""'
r = 'ab""cd""e'.partition(q)
p r, r[1].equal?(q)
r = 'ab""cd""e'.rpartition(q)
p r, r[1].equal?(q)
f = '""'.freeze
p 'a""b'.partition(f)[1].frozen?, 'a""b'.rpartition(f)[1].equal?(f)
s = PS.new(""éa\""日cd"")
r = s.partition(PS.new('""'))
p r.map(&:size), r.map(&:class)
r = s.partition('#')
p r.map(&:size), r.map(&:class), r[0].equal?(s), r[1].equal?(r[2])
r = s.rpartition('#')
p r.map(&:size), r.map(&:class), r[2].equal?(s)
p 'abc'.partition(''), 'abc'.rpartition('')
p ""ab\""\xE9"".b.partition('""'), ""a\xFF\""b\"""".rpartition('""')
p((begin; ""é\"""".partition(""\xE9"".b); rescue => e; e.class; end))
", @"
[""ab"", ""\"""", ""cd\""e""]
true
[""ab\""cd"", ""\"""", ""e""]
true
true
true
[2, 1, 3]
[String, PS, String]
[6, 0, 0]
[String, String, String]
false
false
[0, 0, 6]
[String, String, String]
false
["""", """", ""abc""]
[""abc"", """", """"]
[""ab"", ""\"""", ""\xE9""]
[""a\xFF\""b"", ""\"""", """"]
Encoding::CompatibilityError
");
        }

        /// <summary>
        /// #end_with? with one String suffix takes no scope, and an ASCII suffix on a UTF-8 or single byte receiver is compared
        /// where the two strings are (MutableString.EndsWithAscii); in the encodings where an ASCII byte can be the second
        /// byte of a character, and for a suffix that is not ASCII, the suffix still has to start on a character boundary.
        /// </summary>
        public void String_EndWithString1() {
            TestOutput(@"
class ES < String; end
def ew(s, x) = s.end_with?(x)
u = ""café 日本-end""
p ew('hello', 'llo'), ew('hello', 'o'), ew('hello', ''), ew('hello', 'hello'), ew('hello', 'xhello'), ew('hello', 'ell')
p ew(u, '-end'), ew(u, 'd'), ew(u, ""本-end""), ew(u, 'end '), ew(u.b, '-end'), ew(u, '-end'.b)
p ew(ES.new('abc'), ES.new('bc')), ew(+'', ''), ew(+'', 'a')
# a suffix has to start on a character boundary
p ew(""é"", ""\xA9"".b) rescue p $!.class
p ew(""é"", ""\xA9"".dup.force_encoding('UTF-8')), ew(""a\xE9b"".dup.force_encoding('UTF-8'), 'b')
p ew(""Abc\x83\x41"".dup.force_encoding('Shift_JIS'), 'A'), ew(""\xA4\xA2a"".dup.force_encoding('EUC-JP'), 'a')
p ew(""ab\xFF"".b, ""\xFF"".b), ew(""ab\xFFc"".b, 'c'), ew('abc'.dup.force_encoding('US-ASCII'), 'bc')
p ew('abc'.encode('UTF-16LE'), 'c'.encode('UTF-16LE'))
p((begin; ew('abc'.encode('UTF-16LE'), 'c'); rescue => e; e.class; end))
p 'hello'.end_with?('x', 'lo'), 'hello'.end_with?, ew(u, u.dup)
x = +'abc'; x << ""é""; x.size
p ew(x, 'c'), ew(x, ""cé""), x.encoding, x.size
", @"
true
true
true
true
false
false
true
true
true
false
true
true
true
true
false
Encoding::CompatibilityError
false
true
false
true
true
true
true
true
Encoding::CompatibilityError
true
false
true
false
true
#<Encoding:UTF-8>
4
");
        }

        /// <summary>
        /// #count with one set that is a single ASCII character counts it without building the selectors (rb_str_count's own
        /// shortcut); a lone ^, - or \ is the character itself, a broken receiver raises, and Shift_JIS's second bytes are not
        /// counted.
        /// </summary>
        public void String_CountOneCharacter1() {
            TestOutput(@"
class CS < String; end
def c(s, x) = s.count(x)
u = ""café-日本-a^b\\c \u{1F600}a""
p c('hello world', 'l'), c('hello', 'z'), c(+'', 'a'), c('a-b-c', '-'), c('a^b^', '^'), c('a\\b', '\\')
p c(u, 'a'), c(u, '-'), c(u, '^'), c(u, '\\'), c(u.b, 'a'), c(u, 'a'.b), c(CS.new(u), CS.new('a'))
p c(u, ""é""), c(u, ""\u{1F600}""), c(u, 'a-c'), c(u, '^a'), c(u, ''), 'hello'.count('l', 'lo'), 'hello'.count('a-z', '^l')
p c(""a\xE9a"".b, 'a'), c(""a\xE9a"".b, ""\xE9"".b), c('aba'.dup.force_encoding('US-ASCII'), 'a')
p c(""\xA4\xA2A\x83\x41"".dup.force_encoding('Shift_JIS'), 'A') rescue p $!.class
p c(""a\x83\x41A"".dup.force_encoding('Shift_JIS'), 'A')
p c('aba'.encode('UTF-16LE'), 'a'.encode('UTF-16LE'))
[[""a\xFFa"".dup.force_encoding('UTF-8'), 'a'], ['aba'.encode('UTF-16LE'), 'a'], ['aba', nil], ['aba', 1]].each do |s, x|
  begin
    p c(s, x)
  rescue => e
    puts ""#{e.class}: #{e.message}""
  end
end
begin; 'aba'.count; rescue => e; puts ""#{e.class}: #{e.message}""; end
o = Object.new; def o.to_str = 'a'
p c('aba', o)
x = +'ab'; x << 'a'; x.setbyte(1, 97)
p c(x, 'a')
", @"
3
0
0
2
2
1
3
2
1
1
3
3
3
1
1
6
13
0
2
3
2
1
2
1
1
2
ArgumentError: invalid byte sequence in UTF-8
Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8
TypeError: no implicit conversion of nil into String
TypeError: no implicit conversion of Integer into String
ArgumentError: wrong number of arguments (given 0, expected 1+)
2
3
");
        }

        /// <summary>
        /// String#sub and #sub! with one argument that is neither a Regexp nor a String: without a block MRI's arity error
        /// (given 1, expected 2), with one the pattern of get_pat_quoted - #to_str, or "wrong argument type Odd (expected Regexp)"
        /// in String#sub's frame. The binder used to fall through to the block overload ("tried to create Proc object without a
        /// block") and named the class of the previous call's argument.
        /// </summary>
        public void String_SubPatternArgument1() {
            TestOutput(@"
require 'ruby4'
class S; def to_str = ""b""; end
class Odd; end
def t(s); r = yield; puts ""#{s}: #{r.inspect}""; rescue Exception => e; puts ""#{s}: #{e.class}: #{e.message} | #{e.backtrace_locations.map(&:label).first(1).join}""; end
t(""sub S blk"") { ""abc"".sub(S.new) { ""X"" } }
t(""sub S"") { ""abc"".sub(S.new) }
t(""sub S str"") { ""abc"".sub(S.new, ""X"") }
t(""sub odd"") { ""abc"".sub(Odd.new) }
t(""sub odd blk"") { ""abc"".sub(Odd.new) { ""X"" } }
t(""sub nil"") { ""abc"".sub(nil) }
t(""sub nil blk"") { ""abc"".sub(nil) { ""X"" } }
t(""sub 1 blk"") { ""abc"".sub(1) { ""X"" } }
t(""sub re"") { ""abc"".sub(/b/) }
t(""sub str"") { ""abc"".sub(""b"") }
t(""sub re blk"") { ""abc"".sub(/b/) { ""X"" } }
t(""sub str blk"") { ""abc"".sub(""b"") { ""X"" } }
t(""sub $~"") { ""abc"".sub(S.new) { $~[0] + ""!"" } }
t(""sub! S blk"") { (+""abc"").sub!(S.new) { ""X"" } }
t(""sub! S"") { (+""abc"").sub!(S.new) }
t(""sub! odd"") { (+""abc"").sub!(Odd.new) }
t(""sub! odd blk"") { (+""abc"").sub!(Odd.new) { ""X"" } }
t(""sub! re"") { (+""abc"").sub!(/b/) }
t(""sub! re blk"") { (+""abc"").sub!(/b/) { ""X"" } }
t(""sub! frozen odd"") { ""abc"".freeze.sub!(Odd.new) }
t(""sub! frozen odd blk"") { ""abc"".freeze.sub!(Odd.new) { ""X"" } }
", @"
sub S blk: ""aXc""
sub S: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub
sub S str: ""aXc""
sub odd: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub
sub odd blk: TypeError: wrong argument type Odd (expected Regexp) | String#sub
sub nil: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub
sub nil blk: TypeError: wrong argument type nil (expected Regexp) | String#sub
sub 1 blk: TypeError: wrong argument type Integer (expected Regexp) | String#sub
sub re: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub
sub str: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub
sub re blk: ""aXc""
sub str blk: ""aXc""
sub $~: ""ab!c""
sub! S blk: ""aXc""
sub! S: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub!
sub! odd: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub!
sub! odd blk: TypeError: wrong argument type Odd (expected Regexp) | String#sub!
sub! re: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub!
sub! re blk: ""aXc""
sub! frozen odd: ArgumentError: wrong number of arguments (given 1, expected 2) | String#sub!
sub! frozen odd blk: TypeError: wrong argument type Odd (expected Regexp) | String#sub!
");
        }

        /// <summary>
        /// String#scrub! refuses a replacement together with a block first, valid string or not, frozen or not, as #scrub and
        /// MRI's str_scrub do.
        /// </summary>
        public void String_ScrubBangPair1() {
            TestOutput(@"
require 'ruby4'
def t(s); r = yield; puts ""#{s}: #{r.inspect}""; rescue Exception => e; puts ""#{s}: #{e.class}: #{e.message} | #{e.backtrace_locations.map(&:label).first(1).join}""; end
t(""scrub! valid"") { (+""abc"").scrub!(1) { } }
t(""scrub! invalid"") { (+""a\xffc"").scrub!(""?"") { } }
t(""scrub! frozen"") { ""abc"".freeze.scrub!(""?"") { } }
t(""scrub! nil blk"") { (+""a\xffc"").scrub!(nil) { ""!"" } }
t(""scrub! repl"") { (+""a\xffc"").scrub!(""?"") }
t(""scrub! valid blk"") { (+""abc"").scrub! { raise ""x"" } }
t(""scrub pair"") { ""abc"".scrub(""?"") { } }
", @"
scrub! valid: ArgumentError: both of block and replacement given | String#scrub!
scrub! invalid: ArgumentError: both of block and replacement given | String#scrub!
scrub! frozen: ArgumentError: both of block and replacement given | String#scrub!
scrub! nil blk: ""a!c""
scrub! repl: ""a?c""
scrub! valid blk: ""abc""
scrub pair: ArgumentError: both of block and replacement given | String#scrub
");
        }

        /// <summary>
        /// #tr of one ASCII character for another copies the receiver with the one replaced, without a map of the two sets:
        /// a lone ^ or - is the character itself, the answer is a plain String in the receiver's encoding, a second byte of a
        /// Shift_JIS character is not replaced, and a broken receiver raises.
        /// </summary>
        public void String_TrOneCharacter1() {
            TestOutput(@"
class TS < String; end
def tr1(s, a, b) = s.tr(a, b)
u = ""café-日本-a^b \u{1F600}-""
p tr1('a-b-c', '-', '_'), tr1('abc', 'x', 'y'), tr1(+'', 'a', 'b'), tr1('a^b', '^', '-'), tr1('a-b', '-', '^'), tr1('a\\b', '\\', '/')
r = tr1(u, '-', '_')
p r.size, r.count('_'), r.count('-'), r.encoding, r.valid_encoding?, r.equal?(u), u.count('-')
r = tr1(u.b, '-', '_'); p r.count('_'), r.encoding, r.bytesize
s = TS.new('a-b'); r = tr1(s, '-', '_'); p r, r.class, s
r = tr1(s, 'x', '_'); r << '!'; p r, r.class, s, r.equal?(s)
p tr1('a-b', '-'.b, '_'), tr1('a-b', '-', '_'.b).encoding, tr1('a-b'.dup.force_encoding('US-ASCII'), '-', '_').encoding
p tr1('a-b'.freeze, '-', '_').frozen?, tr1(""a\xE9-"".b, '-', '_')
p tr1(""\x83\x5F_"".dup.force_encoding(""Shift_JIS""), ""_"", ""-"").bytes
p tr1('a-b', '-', ""é"").bytes, tr1(""aéb"", ""é"", '-'), tr1('a--b', '-', ''), 'a--b'.tr_s('-', '_'), tr1('abc', 'a-b', '_')
[[""a\xFF-"".dup.force_encoding('UTF-8'), '-', '_'], ['a-b'.encode('UTF-16LE'), '-', '_'], ['a-b', nil, '_'], ['a-b', '-', 1]].each do |x, a, b|
  begin
    p tr1(x, a, b)
  rescue => e
    puts ""#{e.class}: #{e.message}""
  end
end
x = +'a-b'; p x.tr!('-', '_'), x, x.tr!('-', '_')
", @"
""a_b_c""
""abc""
""""
""a-b""
""a^b""
""a/b""
14
3
0
#<Encoding:UTF-8>
true
false
3
3
#<Encoding:BINARY (ASCII-8BIT)>
22
""a_b""
String
""a-b""
""a-b!""
String
""a-b""
false
""a_b""
#<Encoding:UTF-8>
#<Encoding:US-ASCII>
false
""a\xE9_""
[131, 95, 45]
[97, 195, 169, 98]
""a-b""
""ab""
""a_b""
""__c""
ArgumentError: invalid byte sequence in UTF-8
Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8
TypeError: no implicit conversion of nil into String
TypeError: no implicit conversion of Integer into String
""a_b""
""a_b""
nil
");
        }

        /// <summary>
        /// CRuby's converters from UTF-8 write a few characters as bytes its converters to UTF-8 leave undefined - Big5-HKSCS
        /// writes U+20AC as A3E1, U+2550 as F9F9, U+FF0F as A1FE - so encoding refuses the bytes UndefinedConversions has only for a
        /// character CRuby does not write as them; read back they stay undefined. Expected output is CRuby 4.0's.
        /// </summary>
        public void Encode_OneWayToCodePage1() {
            TestOutput(@"
p ""€"".encode(""Big5-HKSCS""), ""price: 5€"".encode(""Big5-HKSCS"", undef: :replace)
p ""\u2550\uFF0F"".encode(""Big5-HKSCS""), Encoding::Converter.new(""UTF-8"", ""Big5-HKSCS"").convert(""€"")
begin
  ""\xA3\xE1"".b.force_encoding(""Big5-HKSCS"").encode(""UTF-8"")
rescue Encoding::UndefinedConversionError => e
  p e.message
end
begin
  ""\uF8F0"".encode(""Shift_JIS"")
rescue Encoding::UndefinedConversionError => e
  p e.message
end
p ""\uE000"".encode(""Windows-31J"")
", @"
""\x{A3E1}""
""price: 5\x{A3E1}""
""\x{F9F9}\x{A1FE}""
""\x{A3E1}""
""\""\\xA3\\xE1\"" from Big5-HKSCS to UTF-8""
""U+F8F0 from UTF-8 to Shift_JIS""
""\x{F040}""
");
        }
    }
}