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

namespace IronRuby.Tests {
    // Reduced from CRuby's test_regexp, test_sprintf, test_mixed_unicode_escapes, test_pack and test_string: the
    // expected output is CRuby 4.0's.
    public partial class Tests {
        public void Regexp_WideEncodingSource1() {
            TestOutput(@"
%w[UTF-16LE UTF-32BE].each do |enc|
  r = Regexp.new(""ab\u3042"".encode(enc))
  s = r.to_s
  p s.encoding, s == ""(?-mix:ab\u3042)"".encode(enc)
  p Regexp.new(""\\x{1F600}"".encode(enc)).match?(""\u{1F600}"".encode(enc))
  p Regexp.new(""[\\x{1F600}]"".encode(enc)).match?(""\u{1F600}"".encode(enc))
  p Regexp.new(""\\x{41}"".encode(enc)).match?(""A"".encode(enc))
  [""\\x{D801}"", ""a\\x{110000}"", ""[\\x{DC00}]""].each do |src|
    begin; Regexp.new(src.encode(enc)); rescue RegexpError => e; p e.class; end
  end
  p Regexp.new('(?#\)\x{110000})a'.encode(enc)).match?(""xa"".encode(enc))
  p Regexp.new(""# \\x{110000}\na"".encode(enc), Regexp::EXTENDED).match?(""xa"".encode(enc))
end
$VERBOSE = nil
re = Regexp.new('(?:[](?#\x{7FFFFFFF})])')
p re.to_s, re.source
p Regexp.new('a(?#\x{41})b') =~ ""xab""
begin; Regexp.new('\x{41}'); rescue RegexpError => e; p e; end
begin; Regexp.new(""a # x(?#y\n)b"", Regexp::EXTENDED); rescue RegexpError => e; p e.class; end
begin; Regexp.new(""(?x)a # x(?#y\n)b""); rescue RegexpError => e; p e.class; end
p Regexp.new(""(?x:a # x)(?#y\n)b"") =~ ""ab""
p Regexp.new(""a # [\n(?#c)b"", Regexp::EXTENDED) =~ ""ab""
", @"
#<Encoding:UTF-16LE>
true
true
true
true
RegexpError
RegexpError
RegexpError
true
true
#<Encoding:UTF-32BE>
true
true
true
true
RegexpError
RegexpError
RegexpError
true
true
""(?-mix:[](?#\\x{7FFFFFFF})])""
""(?:[](?#\\x{7FFFFFFF})])""
1
#<RegexpError: invalid hex escape: /\x{41}/>
RegexpError
RegexpError
0
0
");
        }

        public void Sprintf_ArrayModifiedAndWidth1() {
            TestOutput(@"
ary = [o = Object.new, ""x"", ""y""]
o.define_singleton_method(:to_s) { ary.replace([]); ""X"" }
begin; ""%s%s%s"" % ary; rescue => e; p e; end
ary = [o = Object.new, ""x""]
o.define_singleton_method(:to_s) { ary << ""z""; ""X"" }
begin; ""%s%s"" % ary; rescue => e; p e; end
p sprintf(""%s%s"", *[""a"", ""b""])
begin; sprintf(""%*c"", 2**31 - 1, 0x80); rescue => e; p e; end
begin; sprintf(""%*s"", 2**31 - 2, ""\u3042""); rescue => e; p e; end
s = ""%s"" % ""\u0141"".encode(""UTF-16LE"")
p s.encoding, s == ""\u0141"".encode(""UTF-16LE"")
begin; ""a%s"" % ""\u0141"".encode(""UTF-16BE""); rescue => e; p e; end
w = ""\u0141"".encode(""UTF-16LE"")
begin; ""%s%s"" % [w, ""a""]; rescue => e; p e; end
p((""%s"" % """".encode(""UTF-16LE"")).encoding)
p((""%s%s"" % [w, """".encode(""UTF-16BE"")]) == w)
", @"
#<RuntimeError: array modified during formatting>
#<RuntimeError: array modified during formatting>
""ab""
#<ArgumentError: width too big>
#<ArgumentError: width too big>
#<Encoding:UTF-16LE>
true
#<Encoding::CompatibilityError: incompatible character encodings: UTF-8 and UTF-16BE>
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
#<Encoding:UTF-8>
true
");
        }

        public void Regexp_LiteralFragments1() {
            TestOutput(@"
src = '/#{""\u1234""}#{""X""}/'.b.sub(""X"", ""\x82\xA0"".b).force_encoding(""Windows-31J"")
begin; eval(src); rescue Exception => e; p e.class, e.message.encode(""UTF-8""); end
src = '/\u{1234}#{nil}X/'.b.sub(""X"", ""\x82\xA0"".b).force_encoding(""Windows-31J"")
begin; eval(src); rescue Exception => e; p e.class, e.message.encode(""UTF-8""); end
begin; eval('/#{""\\\\""}y/'); rescue SyntaxError => e; p e.message[/too short.*/]; end
begin; eval('s = """"; /\u#{ s }/'); rescue SyntaxError => e; p e.message[/too short.*/]; end
p eval('/a#{""b""}c/')
", @"
Encoding::CompatibilityError
""incompatible character encodings: UTF-8 and Windows-31J""
RegexpError
""encoding mismatch in dynamic regexp : UTF-8 and Windows-31J""
""too short escape sequence: /\\/""
""too short escape sequence: /\\u/""
/abc/
");
        }

        public void Regexp_NoEncodingFixed1() {
            TestOutput(@"
[[""\\u3042"", Regexp::NOENCODING], [""\\u3042"".b, Regexp::NOENCODING], [""\\u0061"", Regexp::NOENCODING],
 [""\\xE3\\x81\\x82"", Regexp::NOENCODING], [""\\u3042"".encode(""EUC-JP""), Regexp::FIXEDENCODING]].each do |src, o|
  begin; r = Regexp.new(src, o); p [r, r.encoding]; rescue RegexpError => e; p e; end
end
$s = ""a""
begin; p eval(%q(/\u3042#{$s}/n)); rescue RegexpError => e; p e; end
begin; p eval(%q(/#{$s}\u3042/n)); rescue RegexpError => e; p e; end
", @"
#<RegexpError: incompatible character encoding: /\u3042/>
#<RegexpError: incompatible character encoding: /\u3042/>
[/\u0061/n, #<Encoding:US-ASCII>]
[/\xE3\x81\x82/n, #<Encoding:BINARY (ASCII-8BIT)>]
#<RegexpError: incompatible character encoding: /\u3042/>
#<RegexpError: incompatible character encoding: /\u3042a/>
#<RegexpError: incompatible character encoding: /a\u3042/>
");
        }

        public void MatchData_GroupNameEncoding1() {
            TestOutput(@"
""abc"".sub(""a"", """")
m = $~
%w[Shift_JIS EUC-JP].each do |enc|
  key = ""\u{3042}"".encode(enc)
  [:[], :begin, :end, :offset].each do |meth|
    begin
      m.send(meth, key)
    rescue IndexError => e
      p [meth, e.message.encoding, e.message.encode(""UTF-8"")]
    end
  end
end
$VERBOSE = nil
Encoding.default_internal = ""Shift_JIS""
begin; m[""\u{3042}"".encode(""Shift_JIS"")]; rescue IndexError => e; p [e.message.encoding, e.message.encode(""UTF-8"")]; end
Encoding.default_internal = nil
", @"
[:[], #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{82A0}""]
[:begin, #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{82A0}""]
[:end, #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{82A0}""]
[:offset, #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{82A0}""]
[:[], #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{A4A2}""]
[:begin, #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{A4A2}""]
[:end, #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{A4A2}""]
[:offset, #<Encoding:BINARY (ASCII-8BIT)>, ""undefined group name reference: \\x{A4A2}""]
[#<Encoding:Shift_JIS>, ""undefined group name reference: \u3042""]
");
        }

        public void Regexp_BinaryMatchWarning1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
pat = Regexp.new(""b.."", Regexp::NOENCODING)
s = ""foobarbaz\u3042""
p s.rindex(pat, 5)
p s.index(pat)
p s =~ pat
pat = Regexp.new(""b.."", Regexp::NOENCODING)
p s.index(pat)
p s.scan(Regexp.new(""b.."", Regexp::NOENCODING))
e = s.encode(""EUC-JP"")
p [pat =~ e, pat =~ s, pat =~ s, pat =~ e]
p [pat =~ ""bar"", pat =~ e, pat =~ ""b\xff"".b, pat =~ e]
s.scan(Regexp.new(""b.."", Regexp::NOENCODING)) { |m| p m }
", @"
historical binary regexp match /.../n against UTF-8 string
3
3
3
historical binary regexp match /.../n against UTF-8 string
3
historical binary regexp match /.../n against UTF-8 string
[""bar"", ""baz""]
historical binary regexp match /.../n against EUC-JP string
historical binary regexp match /.../n against UTF-8 string
historical binary regexp match /.../n against EUC-JP string
[3, 3, 3, 3]
historical binary regexp match /.../n against EUC-JP string
historical binary regexp match /.../n against EUC-JP string
[0, 3, nil, 3]
historical binary regexp match /.../n against UTF-8 string
""bar""
""baz""
", 0, 9);
        }

        public void String_CapacityPointer1() {
            TestOutput(@"
require 'ruby4'
buf = String.new(capacity: 100)
addr = [buf].pack('p')
[0xDEAD_BEEF].pack('N', buffer: buf)
[0xBABE_F00D].pack('@4N', buffer: buf)
p buf, addr == [buf].pack('p')
p String.new(""ab"", capacity: 10), String.new(capacity: 10).encoding
", @"
""\xDE\xAD\xBE\xEF\xBA\xBE\xF0\r""
true
""ab""
#<Encoding:BINARY (ASCII-8BIT)>
");
        }

        public void String_AppendAsBytesOrder1() {
            TestOutput(@"
require 'ruby4'
$target = +""abcdefghij""
$value = ""x"" * 5
def Warning.warn(message, category: nil)
  $value.replace(""w"" * 3) if category == :deprecated
end
Warning[:deprecated] = true
$target.append_as_bytes($value, 0x41, $value)
p $target
c = ""chilled""
c.append_as_bytes($value, 0x42, $value)
p c
begin; ""x"".freeze.append_as_bytes(1); rescue => e; p e.class; end
begin; (+""x"").append_as_bytes(1, :a); rescue => e; p e; end
class S < String; def replace(*) = raise(""replace""); end
begin; S.new(""x"").append_as_bytes(:a); rescue => e; p e; end
p S.new(""y"").append_as_bytes
", @"
""abcdefghijxxxxxAxxxxx""
""chilledwwwBwww""
FrozenError
#<TypeError: wrong argument type Symbol (expected String or Integer)>
#<TypeError: wrong argument type Symbol (expected String or Integer)>
""y""
");
        }

        public void Pack_BufferIntoItself1() {
            TestOutput(@"
%w[a* B* h* m u M p].each do |f|
  s = ""xy"".b
  begin
    [s].pack(f, buffer: s)
  rescue ArgumentError => e
    puts ""#{f}: #{e.message}""
  end
end
s = ""xy"".b
p [1, ""z""].pack(""Ca"", buffer: s)
", @"
a*: cannot pack buffer object into itself
B*: cannot pack buffer object into itself
h*: cannot pack buffer object into itself
m: cannot pack buffer object into itself
u: cannot pack buffer object into itself
M: cannot pack buffer object into itself
p: cannot pack buffer object into itself
""xy\x01z""
");
        }
    }
}
