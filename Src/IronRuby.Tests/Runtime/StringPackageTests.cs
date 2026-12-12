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
end
$VERBOSE = nil
re = Regexp.new('(?:[](?#\x{7FFFFFFF})])')
p re.to_s, re.source
p Regexp.new('a(?#\x{41})b') =~ ""xab""
begin; Regexp.new('\x{41}'); rescue RegexpError => e; p e; end
", @"
#<Encoding:UTF-16LE>
true
true
true
true
RegexpError
RegexpError
RegexpError
#<Encoding:UTF-32BE>
true
true
true
true
RegexpError
RegexpError
RegexpError
""(?-mix:[](?#\\x{7FFFFFFF})])""
""(?:[](?#\\x{7FFFFFFF})])""
1
#<RegexpError: invalid hex escape: /\x{41}/>
");
        }
    }
}
