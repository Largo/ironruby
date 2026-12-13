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
using System.Text.RegularExpressions;
using IronRuby.Builtins;

namespace IronRuby.Tests {
    public partial class Tests {
        public void Regex1() {
            AssertOutput(delegate() {
                CompilerTest(@"
r = /foo/imx
puts r.to_s
puts r.inspect

puts s = /xx#{r}xx#{r}xx/i.to_s
puts t = /yy#{s}yy/.to_s
");
            }, @"
(?mix:foo)
/foo/mix
(?i-mx:xx(?mix:foo)xx(?mix:foo)xx)
(?-mix:yy(?i-mx:xx(?mix:foo)xx(?mix:foo)xx)yy)
");
        }

        public void Regex2() {
            TestOutput(@"
puts(/#{/a/}/)
puts(/#{nil}#{/a/}#{nil}/)
puts(/#{/a/}b/)
puts(/b#{/a/}/)
", @"
(?-mix:a)
(?-mix:a)
(?-mix:(?-mix:a)b)
(?-mix:b(?-mix:a))
");

            // A MatchData keeps the subject as it was when it matched: a later change to the
            // string must not show through #pre_match, #[] or #string. Regexp#match,
            // String#match and the $~ String#scan leaves behind used to share the live string.
            TestOutput(@"
def show(md) p [md.pre_match, md[0], md[1], md.post_match, md.string, md.string.frozen?] end
s = 'hello world'.dup; md = /o (w)/.match(s); s.replace('ZZZZZZZZZZZZZZZZ'); show md
s = 'hello world'.dup; md = s.match(/o (w)/); s.replace('ZZZZZZZZZZZZZZZZ'); show md
s = 'hello world'.dup; md = s.match(/o(r)/, 5); s[0, 1] = 'J'; show md
s = 'hello world'.dup; s.scan(/o(.)/); md = $~; s << '!!'; s[0] = 'J'; show md
s = 'hello world'.dup; s =~ /o (w)/; md = $~; s.insert(0, 'AAA'); show md
s = ""h\u00e9llo w\u00f6rld"".dup; md = /\u00f6(r)/.match(s); s.upcase!; p [md.begin(0), md.pre_match.size, md[1], md.post_match, md.string.ascii_only?, md.string.frozen?]
s = 'hello world'.dup; mds = []; s.scan(/o(.)/) { mds << $~ }; s.clear; mds.each { |m| show m }
", @"
[""hell"", ""o w"", ""w"", ""orld"", ""hello world"", true]
[""hell"", ""o w"", ""w"", ""orld"", ""hello world"", true]
[""hello w"", ""or"", ""r"", ""ld"", ""hello world"", true]
[""hello w"", ""or"", ""r"", ""ld"", ""hello world"", true]
[""hell"", ""o w"", ""w"", ""orld"", ""hello world"", true]
[7, 7, ""r"", ""ld"", false, true]
[""hell"", ""o "", "" "", ""world"", ""hello world"", true]
[""hello w"", ""or"", ""r"", ""ld"", ""hello world"", true]
");
        }

        [Options(NoRuntime = true)]
        public void RegexTransform1() {
            TestCorrectPatternTranslation(@"", @"");

            // escapes
            TestCorrectPatternTranslation(@"\\", @"\\");
            TestCorrectPatternTranslation(@"\_", @"_");
            // An octal escape is decoded to the character it denotes, the same way \x is.
            TestCorrectPatternTranslation(@"abc\0\01\011", "abc\u0000\u0001\\\t");
            TestCorrectPatternTranslation(@"\n\t\r\f\v\a\e\b\A\B\Z\z", "\\\n\\\t\\\r\\\f\\\v\a\u001B\\b\\A\\B\\Z\\z");
            TestCorrectPatternTranslation(@"[\n\t\r\f\v\a\e\b\A\B\Z\z]", "[\\\n\\\t\\\r\\\f\\\v\a\u001B\bABZz]");
            TestCorrectPatternTranslation(@"\G", RubyRegexOptions.NONE, @"\G", true);
            
            // meta-characters
            TestCorrectPatternTranslation(@"\xd", "\\\u000d");
            TestCorrectPatternTranslation(@"\xdz", "\\\u000dz");
            TestCorrectPatternTranslation(@"\*", @"\*");
            TestCorrectPatternTranslation(@"\[", @"\[");
            TestCorrectPatternTranslation(@"\#", @"\#");
            TestCorrectPatternTranslation(@"\0", "\u0000");
            TestCorrectPatternTranslation(@"\x09\x0a\x0d\x20\u0009\u000a\u000d\u0020\u{9 a d 20}",
                                           "\\\u0009\\\u000a\\\u000d\\\u0020\\\u0009\\\u000a\\\u000d\\\u0020\\\u0009\\\u000a\\\u000d\\\u0020");
            TestCorrectPatternTranslation(@"[a\-z]", @"[a\-z]");

            // Unicode escapes
            TestCorrectPatternTranslation(@"\u002a", @"\*");
            TestCorrectPatternTranslation(@"\u005b", @"\[");
            TestCorrectPatternTranslation(@"\u{005b}", @"\[");
            TestCorrectPatternTranslation(@"\u{5b 2a}", @"\[\*");

            // POSIX classes and properties are spelled out from Onigmo's own tables (see
            // UnicodeProperties), so these check what the translation matches rather than its
            // text; every expectation was checked against CRuby 4.0.6. A class with members
            // outside the BMP gets surrogate-pair alternatives, which the non-BMP characters here
            // exercise.
            TestClassTranslation(@"[x[:alnum:]y]", "xyaZ5\u00e9\u0663\U0001D400", "-_ \U0001F600");
            TestClassTranslation(@"[a[^:alnum:]b]", "abxZ5-\U0001F600", ":lnum");
            TestClassTranslation(@"[[:alpha:]]", "aZ\u00e9\u03b1\u6f22\U00020000", "5_- \U0001F600");
            TestClassTranslation(@"[[:^alpha:]]", "5_- \U0001F600", "aZ\u00e9\u6f22\U00020000");
            TestClassTranslation(@"[[:ascii:]]", "\u0000A\u007f", "\u0080\u00e9\U0001F600");
            TestClassTranslation(@"[[:^ascii:]]", "\u0080\u00e9\U0001F600", "\u0000A\u007f");
            TestClassTranslation(@"[[:blank:]]", " \u0009\u3000", "\u000aa");
            TestClassTranslation(@"[[:cntrl:]]", "\u0000\u001f\u007f\u0085", "a \u00a0");
            TestClassTranslation(@"[[:digit:]]", "09\u0663\uff10\U0001D7CE", "a\u00b2\u00bd");
            TestClassTranslation(@"[[:^digit:]]", "a\u00b2\U0001F600", "0\u0663\U0001D7CE");
            TestClassTranslation(@"[[:lower:]]", "a\u00df\u03b1\U00010428", "A1\U00010400");
            TestClassTranslation(@"[[:punct:]]", "!$+<^`|~\u00bf", "a1 ");
            TestClassTranslation(@"[[:space:]]", " \u0009\u000a\u000b\u000c\u000d\u0085\u00a0\u2028\u3000", "a\u200b");
            TestClassTranslation(@"[[:upper:]]", "A\u03a9\U00010400", "a1\U00010428");
            TestClassTranslation(@"[[:xdigit:]]", "09afAF", "gG\uff10");
            TestClassTranslation(@"[[:word:]]", "a_1\u00e9\u0301\u200c\U0001D400", "-! \U0001F600");
            TestClassTranslation(@"(?a)[[:alpha:]]", "aZ", "\u00e9\u03b1\U00020000");
            TestClassTranslation(@"(?a)[[:^alpha:]]", "1\u00e9\u3042\U00020000", "aZ");
            TestClassTranslation(@"\p{L}", "a\u00e9\u6f22\U0001D400", "1_ ");
            TestClassTranslation(@"\P{L}", "1_ \U0001F600", "a\u00e9\u6f22\U0001D400");
            TestClassTranslation(@"\p{^L}", "1_ \U0001F600", "a\u00e9\u6f22\U0001D400");
            TestClassTranslation(@"\P{^L}", "a\u00e9\u6f22\U0001D400", "1_ ");
            TestClassTranslation(@"\p{Alnum}", "a1\u0663\U0001D400", "-_\U0001F600");
            TestClassTranslation(@"[a\p{Alnum}b]", "ab1\U0001D400", "-_\U0001F600");
            TestClassTranslation(@"[^\p{Alnum}]", "-_ \U0001F600", "a1\U0001D400");
            TestClassTranslation(@"[\P{Alnum}]", "-_ \U0001F600", "a1\U0001D400");
            TestClassTranslation(@"[\p{Alnum}-]", "a1-", "_ ");
            TestClassTranslation(@"\p{Punct}", "!_\u00bf", "$+a");
            TestClassTranslation(@"\p{Word}", "a_\u0301\U0001D400", "-\U0001F600");
            TestClassTranslation(@"\p{XDigit}", "0aF", "g\uff10");
            TestClassTranslation(@"\p{Emoji}", "#*09\u00a9\u263a\U0001F600", "a \u00e9");
            TestClassTranslation(@"\P{Emoji}", "a\u00e9\U00010400", "#0\u263a\U0001F600");
            TestClassTranslation(@"[\p{Emoji}&&[^\d#*]]", "\u00a9\u263a\U0001F600\U0001F44D", "#*09a");
            TestClassTranslation(@"[^\p{Emoji}&&[^\d#*]]", "#*0a\U00010400", "\u00a9\u263a\U0001F600");
            TestClassTranslation(@"[\p{Emoji}&&[^\u{1f600}-\u{1f64f}]]", "\u263a\U0001F44D1", "\U0001F600\U0001F64Fa");
            TestClassTranslation(@"\p{Emoji_Presentation}", "\u231a\U0001F600", "\u263a1");
            TestClassTranslation(@"\p{Extended_Pictographic}", "\u00a9\u263a\U0001F600\U0001FFFD", "1#");
            TestClassTranslation(@"\p{Han}", "\u6f22\u3005\U00020000", "a\u3042");
            TestClassTranslation(@"\p{Hiragana}", "\u3042\u309d", "\u30a2\u309b");
            TestClassTranslation(@"\p{Greek}", "\u03b1\u1f00\U00010140", "a\u03e2");
            TestClassTranslation(@"\p{In_Greek_and_Coptic}", "\u03b1\u03e2", "\u1f00a");
            TestClassTranslation(@"\p{Latin}", "a\u00e9\u1e00\uff21", "\u03b11");
            TestClassTranslation(@"\p{Any}", "\u0000a\uffff\U0001F600\U0010FFFF", "");
            TestClassTranslation(@"\p{Assigned}", "a\U0001F600", "\u0378\U0010FFFF");
            TestClassTranslation(@"\p{Age=6.0}", "a\U0001F601", "\U0001F600\U0001F97A");
            TestClassTranslation(@"\p{alpha}", "a\u00e9", "1");
            TestClassTranslation(@"\p{ ALPHA }", "a\u00e9", "1");
            TestClassTranslation(@"\p{Lc}", "aA\u01c5", "\u02b01");
            TestClassTranslation(@"\p{Cs}", "", "a\U0001F600");

            // the rendering itself, for small sets
            TestCorrectPatternTranslation(@"[[:xdigit:]]", "[0-9A-Fa-f]");
            TestCorrectPatternTranslation(@"\p{XDigit}", "[0-9A-Fa-f]");
            TestCorrectPatternTranslation(@"[[:^xdigit:]]", "(?:[\0-\uffff-[0-9A-Fa-f\\ud800-\\udfff]]|[\\ud800-\\udbff][\\udc00-\\udfff])");
            TestCorrectPatternTranslation(@"\p{Emoji_Modifier}", "(?:\\ud83c[\\udffb-\\udfff])");
            // a * or + loop over a class holding every non-BMP character stays a class loop,
            // and may not stop between the halves of a surrogate pair
            TestCorrectPatternTranslation(@"\P{XDigit}*", "[\0-\uffff-[0-9A-Fa-f]]*(?<![\\ud800-\\udbff])");
            TestCorrectPatternTranslation(@"[^a]+?", "[\0-\uffff-[a]]+?(?<![\\ud800-\\udbff])");
       
            // possessive quantifiers
            TestCorrectPatternTranslation(@"xyza*+", @"xyz(?>a*)");
            TestCorrectPatternTranslation(@"x[a-b]*+", @"x(?>[a-b]*)");
            TestCorrectPatternTranslation(@"x[a-b]*+*+", @"x(?>(?>[a-b]*)*)");
            TestCorrectPatternTranslation(@"x[a-b]{1,2}+", @"x(?:[a-b]{1,2})+");
            TestCorrectPatternTranslation(@"x{1,2,*+", @"x{1,2(?>,*)");
            TestCorrectPatternTranslation(@"x{1,2*+", @"x{1,(?>2*)");
            TestCorrectPatternTranslation(@"x{1,*+", @"x{1(?>,*)");
            TestCorrectPatternTranslation(@"x{,*+", @"x{(?>,*)");
            TestCorrectPatternTranslation(@"x{1*+", @"x{(?>1*)");
            TestCorrectPatternTranslation(@"x{*+", @"x(?>{*)");

            // ranges
            TestCorrectPatternTranslation("[a-z]", "[a-z]");
            TestCorrectPatternTranslation(@"[\u{40}-z]", "[\u0040-z]");
            TestCorrectPatternTranslation(@"[\u{40}-\u{60}]", "[\u0040-\u0060]");
            TestCorrectPatternTranslation(@"[\x40-\x60]", "[\u0040-\u0060]");
            TestCorrectPatternTranslation(@"[\001-\7]", "[\u0001-\u0007]");
            TestCorrectPatternTranslation(@"[\u{2a}-\u{2b}]", "[\\*-\\+]");
            TestCorrectPatternTranslation(@"[x-]", @"[x\-]");
            TestCorrectPatternTranslation(@"[---]", @"[\u002d-\u002d]");
            TestCorrectPatternTranslation(@"[\u{1 2 40}-\u{60 3 4}]", "[\u0001\u0002\u0040-\u0060\u0003\u0004]");
            TestCorrectPatternTranslation(@"[\u{1 2 40}-\u0060]", "[\u0001\u0002\u0040-\u0060]");
            TestCorrectPatternTranslation(@"[\u{1 2 40}-z]", "[\u0001\u0002\u0040-z]");
            TestCorrectPatternTranslation(@"[\x3f-\u{40 1 2}]", "[\\\u003f-\u0040\u0001\u0002]");
            // \w is ASCII only in Ruby unless (?u) is in effect, so it is expanded rather than
            // handed to .NET, whose \w is Unicode aware. Checked against CRuby 4.0.6:
            //   /[\w-]+/.match("a-\u3042")  =>  "a-"
            TestCorrectPatternTranslation(@"[\w-]", @"[a-zA-Z0-9_\-]");

            // character set operations
            TestCorrectPatternTranslation("[a-z&&d-e]", "[de]");
            TestCorrectPatternTranslation("[a-z&&[d-e&&e-f]]", "[e]");
            TestCorrectPatternTranslation("[a-z&&^[b[^c]]]", "[abd-z]");
            TestCorrectPatternTranslation("[a-z&&[^b[^c]]]", "[c]");
            TestCorrectPatternTranslation("[[^a-z][e-f][^b-q]]", "(?:[\0-\uffff-[b-dg-q\\ud800-\\udfff]]|[\\ud800-\\udbff][\\udc00-\\udfff])");
            TestCorrectPatternTranslation("[&&d-e]", "[a-[a]]");
            TestCorrectPatternTranslation("[a-z&&[d-e&&e-f]x&&^[b[^c]]]", "[ex]");
            TestCorrectPatternTranslation("[^[a-b][c-d][^e-f]&&[a-z&&[^d-e]]]", "(?:[\0-\uffff-[a-cg-z\\ud800-\\udfff]]|[\\ud800-\\udbff][\\udc00-\\udfff])");

            // groups
            TestCorrectPatternTranslation("((((a))))", "((((a))))");
            TestCorrectPatternTranslation("(?<name>a)", "(?<name>a)");
            TestCorrectPatternTranslation("(?:a)", "(?:a)");
            TestCorrectPatternTranslation("(?:a)", "(?:a)");
            TestCorrectPatternTranslation("(?mix-mix)", "(?six-six)");
            TestCorrectPatternTranslation("(?mix-mix:)", "(?six-six:)");
            TestCorrectPatternTranslation("(?mix-mix:a)", "(?six-six:a)");
            TestCorrectPatternTranslation("(?-mix:a)", "(?-six:a)");
            TestCorrectPatternTranslation("(?m:a)", "(?s:a)");
            TestCorrectPatternTranslation("(?mi:a)", "(?si:a)");
            TestCorrectPatternTranslation("(?m)", "(?s)");
            // In Ruby "name1-name2" is just a group name (CRuby: names => ["name2", "name1-name2"]),
            // not a .NET balancing group, so it is given a .NET-safe name.
            TestCorrectPatternTranslation("(?<name2>)(?<name1-name2>a)", "(?<name2>)(?<__irnname1_002dname2>a)");
            TestCorrectPatternTranslation("(?'name2')(?'name1-name2'a)", "(?'name2')(?'__irnname1_002dname2'a)");
            TestCorrectPatternTranslation("(?=)", "(?=)");
            TestCorrectPatternTranslation("(?=x)", "(?=x)");
            TestCorrectPatternTranslation("(?<=)", "(?<=)");
            TestCorrectPatternTranslation("(?<=x)", "(?<=x)");
            TestCorrectPatternTranslation("(?<!)", "(?<!)");
            TestCorrectPatternTranslation("(?<!x)", "(?<!x)");
            TestCorrectPatternTranslation("(?>)", "(?>)");
            TestCorrectPatternTranslation("(?>x)", "(?>x)");
            TestCorrectPatternTranslation("(?>(?=(?<!f)(o)(o))(?<bar>))", "(?>(?=(?<!f)(?:o)(?:o))(?<bar>))");
            
            // backreferences:
            // A numbered backreference is invalid once the pattern declares a named group, so
            // the two forms cannot appear together. Both halves checked against CRuby 4.0.6:
            //   Regexp.new("(x) (?'name') \\k<1>")  =>  numbered backref/call is not allowed. (use name)
            TestCorrectPatternTranslation(@"(x) (y) \k<1> \k'2'", @"(x) (y) \k<1> \k<2>");
            // once a pattern has a named group its plain groups do not capture (Onigmo)
            TestCorrectPatternTranslation(@"(x) (?'name') \k<name> \k'name'", @"(?:x) (?'name') \k<name> \k<name>");
            // a backreference inside the group it refers to never matches (Onigmo resets the group)
            TestCorrectPatternTranslation(@"(a\1?){2}", @"(a(?!)?){2}");

            // subexpression calls: the called group is copied under its own number, nested groups too
            TestCorrectPatternTranslation(@"((a)b)\g<1>", @"((a)b)(?<1>(?<2>a)b)");

            // error: TestCorrectPatternTranslation("(?<a)b>c)", "(?<a)b>c)");
        }

        // Translates a class and checks, with the .NET regex, that it matches each character of
        // members as a whole and none of those of nonMembers (a surrogate pair is one character).
        private void TestClassTranslation(string/*!*/ pattern, string/*!*/ members, string/*!*/ nonMembers) {
            bool hasGAnchor;
            string actual = RegexpTransformer.Transform(pattern, RubyRegexOptions.NONE, out hasGAnchor);
            var regex = new Regex(@"\A(?:" + actual + @")\z", RubyRegex.ToClrOptions(RubyRegexOptions.NONE));
            for (int i = 0; i < members.Length; i += Char.IsHighSurrogate(members[i]) ? 2 : 1) {
                string c = members.Substring(i, Char.IsHighSurrogate(members[i]) ? 2 : 1);
                Assert(regex.IsMatch(c), pattern + " should match U+" + Char.ConvertToUtf32(c, 0).ToString("X4"));
            }
            for (int i = 0; i < nonMembers.Length; i += Char.IsHighSurrogate(nonMembers[i]) ? 2 : 1) {
                string c = nonMembers.Substring(i, Char.IsHighSurrogate(nonMembers[i]) ? 2 : 1);
                Assert(!regex.IsMatch(c), pattern + " should not match U+" + Char.ConvertToUtf32(c, 0).ToString("X4"));
            }
            Assert(!hasGAnchor);
        }

        //[DebuggerHidden]
        private void TestCorrectPatternTranslation(string/*!*/ pattern, string/*!*/ expected) {
            TestCorrectPatternTranslation(pattern, RubyRegexOptions.NONE, expected, false);
        }

        //[DebuggerHidden]
        private void TestCorrectPatternTranslation(string/*!*/ pattern, RubyRegexOptions options, string/*!*/ expected, bool expectedGAnchor) {
            bool hasGAnchor;
            string actual = RegexpTransformer.Transform(pattern, options, out hasGAnchor);
            // a class with members outside the BMP gets a surrogate-pair alternative after it (see
            // TestClassTranslation); the BMP part is what these expectations spell out
            if (actual != expected && actual.StartsWith("(?:" + expected + "|", StringComparison.Ordinal) && actual.EndsWith(")", StringComparison.Ordinal)) {
                expected = actual;
            }
            AreEqual(expected, actual);
            new Regex(expected);
            Assert(hasGAnchor == expectedGAnchor);
        }

        [Options(NoRuntime = true)]
        public void RegexTransform2() {
            string p = @"^
        ([a-zA-Z][-+.a-zA-Z\d]*):                     (?# 1: scheme)
        (?:
           ((?:[-_.!~*'()a-zA-Z\d;?:@&=+$,]|%[a-fA-F\d]{2})(?:[-_.!~*'()a-zA-Z\d;/?:@&=+$,\[\]]|%[a-fA-F\d]{2})*)              (?# 2: opaque)
        |
           (?:(?:
             //(?:
                 (?:(?:((?:[-_.!~*'()a-zA-Z\d;:&=+$,]|%[a-fA-F\d]{2})*)@)?  (?# 3: userinfo)
                   (?:((?:(?:(?:[a-zA-Z\d](?:[-a-zA-Z\d]*[a-zA-Z\d])?)\.)*(?:[a-zA-Z](?:[-a-zA-Z\d]*[a-zA-Z\d])?)\.?|\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}|\[(?:(?:[a-fA-F\d]{1,4}:)*(?:[a-fA-F\d]{1,4}|\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})|(?:(?:[a-fA-F\d]{1,4}:)*[a-fA-F\d]{1,4})?::(?:(?:[a-fA-F\d]{1,4}:)*(?:[a-fA-F\d]{1,4}|\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}))?)\]))(?::(\d*))?))?(?# 4: host, 5: port)
               |
                 ((?:[-_.!~*'()a-zA-Z\d$,;+@&=+]|%[a-fA-F\d]{2})+)           (?# 6: registry)
               )
             |
             (?!//))                              (?# XXX: '//' is the mark for hostport)
             (/(?:[-_.!~*'()a-zA-Z\d:@&=+$,]|%[a-fA-F\d]{2})*(?:;(?:[-_.!~*'()a-zA-Z\d:@&=+$,]|%[a-fA-F\d]{2})*)*(?:/(?:[-_.!~*'()a-zA-Z\d:@&=+$,]|%[a-fA-F\d]{2})*(?:;(?:[-_.!~*'()a-zA-Z\d:@&=+$,]|%[a-fA-F\d]{2})*)*)*)?              (?# 7: path)
           )(?:\?((?:[-_.!~*'()a-zA-Z\d;/?:@&=+$,\[\]]|%[a-fA-F\d]{2})*))?           (?# 8: query)
        )
        (?:\#((?:[-_.!~*'()a-zA-Z\d;/?:@&=+$,\[\]]|%[a-fA-F\d]{2})*))?            (?# 9: fragment)
      $";

            // ^ is expanded: .NET's Multiline ^ also matches the empty line it considers a
            // trailing \n to open, which Ruby has no equivalent of.
            string e = @"(?:\A|(?<=\n)(?!\z))([a-zA-Z][\-+.a-zA-Z0-9]*):(?:((?:[\-_.!~*'()a-zA-Z0-9;?:@&=+$,]|%[a-fA-F0-9]{2})(?:[\-_.!~*'()a-zA-Z0-9;/?:@&=+$,\[\]]|%[a-fA-F0-9]{2})*)|(?:(?://(?:(?:(?:((?:[\-_.!~*'()a-zA-Z0-9;:&=+$,]|%[a-fA-F0-9]{2})*)@)?(?:((?:(?:(?:[a-zA-Z0-9](?:[\-a-zA-Z0-9]*[a-zA-Z0-9])?)\.)*(?:[a-zA-Z](?:[\-a-zA-Z0-9]*[a-zA-Z0-9])?)\.?|[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}|\[(?:(?:[a-fA-F0-9]{1,4}:)*(?:[a-fA-F0-9]{1,4}|[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3})|(?:(?:[a-fA-F0-9]{1,4}:)*[a-fA-F0-9]{1,4})?::(?:(?:[a-fA-F0-9]{1,4}:)*(?:[a-fA-F0-9]{1,4}|[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}))?)\]))(?::([0-9]*))?))?|((?:[\-_.!~*'()a-zA-Z0-9$,;+@&=+]|%[a-fA-F0-9]{2})+))|(?!//))(/(?:[\-_.!~*'()a-zA-Z0-9:@&=+$,]|%[a-fA-F0-9]{2})*(?:;(?:[\-_.!~*'()a-zA-Z0-9:@&=+$,]|%[a-fA-F0-9]{2})*)*(?:/(?:[\-_.!~*'()a-zA-Z0-9:@&=+$,]|%[a-fA-F0-9]{2})*(?:;(?:[\-_.!~*'()a-zA-Z0-9:@&=+$,]|%[a-fA-F0-9]{2})*)*)*)?)(?:\?((?:[\-_.!~*'()a-zA-Z0-9;/?:@&=+$,\[\]]|%[a-fA-F0-9]{2})*))?)(?:\#((?:[\-_.!~*'()a-zA-Z0-9;/?:@&=+$,\[\]]|%[a-fA-F0-9]{2})*))?$";
            
            bool hasGAnchor;
            string t = RegexpTransformer.Transform(p, RubyRegexOptions.Extended | RubyRegexOptions.Multiline, out hasGAnchor);
            Assert(e == t);
            Assert(!hasGAnchor);
            new Regex(t);
        }

        public void RegexEscape1() {
            string[] patterns = new string[] {
                @"", 
                @"",

                @"\", 
                @"\\",

                @"(*)", 
                @"\(\*\)",

                "$_^_|_[_]_(_)_\\_._#_-_{_}_*_+_?_\t_\n_\r_\f_\v_\a_\b",
                @"\$_\^_\|_\[_\]_\(_\)_\\_\._\#_\-_\{_\}_\*_\+_\?_\t_\n_\r_\f_\v_" + "\a_\b"
            };

            for (int i = 0; i < patterns.Length; i += 2) {
                string expected = patterns[i + 1];
                string actual = RubyRegex.Escape(patterns[i]);
                Assert(actual == expected);
            }
        }

        public void RegexCondition1() {
            AssertOutput(delegate() {
                CompilerTest(@"
$_ = 'foo'
if /(foo)/ then
  puts $1
end
", 1, 0);
            }, @"
foo
");
        }

        public void RegexCondition2() {
            AssertOutput(delegate() {
                CompilerTest(@"
z = /foo/
puts(z =~ 'xxxfoo')

class Regexp
  def =~ a
    '=~'    
  end
end

z = /foo/
puts(z =~ 'foo')

puts(/foo/ =~ 'xxxfoo')     # a literal calls a redefined Regexp#=~ too (MRI 1.9+)
");
            }, @"
3
=~
=~
");
        }

        /// <summary>
        /// Byte escapes in a regexp of a multibyte encoding spell characters of it (/\xa4\xa2/e is one
        /// character), and every match operation answers character offsets: the regex runs on the
        /// string's own characters rather than on a k-coded decoding of its bytes.
        /// </summary>
        public void Regex_ByteEscapes1() {
            TestOutput(@"
s = ""あaいbあ"".encode(""EUC-JP"")
re = Regexp.new('\xa4\xa2'.force_encoding(""EUC-JP""))
p s =~ re, s.index(re, 1), s.rindex(re), re.encoding
m = s.match(re, 1)
p [m.begin(0), m.end(0), m.byteoffset(0), m.pre_match.size, $~.begin(0)]
p s.scan(re).size, s.gsub(re, ""x"").encode(""UTF-8""), s.index(/b/e, 2), s =~ /\xa4\xa4/e
w = ""あaいb"".encode(""Windows-31J"")
p w =~ /\x82\xa2/s, w.split(/\x82\xa2/s).map(&:bytesize)
p ""ああ"".encode(""EUC-JP"") =~ Regexp.new('\xa4\xa2*'.force_encoding(""EUC-JP"")), $~[0].bytesize
p ""あaいb"" =~ /\xe3\x81\x84/, ""あaいb"".match(/b/u).byteoffset(0), ""あaいb"".match(/[\xe3\x81\x82-\xe3\x81\x84]+/)[0].size
p((Regexp.new('\xe3\x81') rescue $!), (Regexp.new('\xff', Regexp::IGNORECASE) rescue $!))
require 'strscan'
ss = StringScanner.new(s)
p ss.scan(re).bytesize, ss.scan(/a/e), ss.scan(/./e).bytesize, ss.pos, ss.charpos
p((""abc"".encode(""UTF-16LE"") =~ /b/ rescue $!), (""abc"".encode(""UTF-16LE"") =~ /b/n rescue $!))
p((""\xff"".force_encoding(""BINARY"").sub(""é"", """") rescue $!), (""abc"".encode(""UTF-16LE"").sub(""b"", """") rescue $!))
", @"
0
4
4
#<Encoding:EUC-JP>
[4, 5, [6, 8], 4, 4]
2
""xaいbx""
3
2
2
[3, 1]
0
4
2
[7, 8]
1
#<RegexpError: too short escaped multibyte character: /\xe3\x81/>
#<RegexpError: invalid multibyte escape: /\xff/i>
2
""a""
2
5
3
#<Encoding::CompatibilityError: incompatible encoding regexp match (US-ASCII regexp with UTF-16LE string)>
#<Encoding::CompatibilityError: incompatible encoding regexp match (US-ASCII regexp with UTF-16LE string)>
#<Encoding::CompatibilityError: incompatible character encodings: BINARY (ASCII-8BIT) and UTF-8>
#<Encoding::CompatibilityError: incompatible character encodings: UTF-16LE and UTF-8>
");
        }

        /// <summary>
        /// Onigmo reads no escape inside a comment, so a byte escape that spells no character there
        /// is no error: (?#...), and under /x, or (?x) for the rest of a group, # to the end of the line.
        /// </summary>
        public void Regex_ByteEscapeComments1() {
            TestOutput(@"
p Regexp.new(""a(?#\\xff)b"") =~ ""ab"", Regexp.new(""a # \\xff\nb"", Regexp::EXTENDED) =~ ""ab""
p Regexp.new(""(?x)a # \\xff\nb"") =~ ""ab"", Regexp.new(""(?x:a # \\xff\n)b"") =~ ""ab"", Regexp.new(""a(?#\\)\\xff)b"") =~ ""ab""
p /a#\xff/x =~ ""a"", /a(?#\xff)/ =~ ""a"", Regexp.new(""a # caf\\xc3\\xa9\n\\xc3\\xa9"", Regexp::EXTENDED) =~ ""aé""
p((Regexp.new(""(?x:a)# \\xff"") rescue $!), (Regexp.new(""[#\\xff]"", Regexp::EXTENDED) rescue $!))
", @"
0
0
0
0
0
0
0
0
#<RegexpError: invalid multibyte escape: /(?x:a)# \xff/>
#<RegexpError: invalid multibyte escape: /[#\xff]/x>
");
        }

        
        /// <summary>
        /// $~ after a String#sub or #sub! with a block is what the block left it: a match made inside it, nil after
        /// a failed one (#137). rb_str_sub_bang does not set it again after the block; IronRuby reset it to the
        /// sub's own match. #gsub and #gsub! do reset it to their last match, and #scan leaves the block's. The
        /// expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_BackrefAfterBlockSub1() {
            TestOutput(@"
def a; r = ""ab"".sub(/(.)/) { ""x"".match(/(.)/); ""z"" }; puts ""sub blk match: #{$~&.[](0).inspect} #{r.inspect}""; end
def b; r = ""ab"".sub(/(.)/) { ""z"" }; puts ""sub blk none: #{$~&.[](0).inspect} #{r.inspect}""; end
def c; r = ""ab"".sub(/(.)/) { ""x"".match(/q/); ""z"" }; puts ""sub blk failed: #{$~&.[](0).inspect} #{r.inspect}""; end
def d; s = +""ab""; r = s.sub!(/(.)/) { ""x"".match(/(.)/); ""z"" }; puts ""sub! blk match: #{$~&.[](0).inspect} #{r.inspect}""; end
def e; r = ""ab"".gsub(/(.)/) { ""x"".match(/(.)/); ""z"" }; puts ""gsub blk match: #{$~&.[](0).inspect} #{r.inspect}""; end
def f; r = ""ab"".gsub(/(.)/) { $1.upcase }; puts ""gsub blk none: #{$~&.[](0).inspect} #{r.inspect}""; end
def g; r = ""ab"".gsub(/(.)/) { ""x"".match(/q/); ""z"" }; puts ""gsub blk failed: #{$~&.[](0).inspect} #{r.inspect}""; end
def h; s = +""ab""; r = s.gsub!(/(.)/) { ""y"".match(/(.)/); ""z"" }; puts ""gsub! blk match: #{$~&.[](0).inspect} #{r.inspect}""; end
def i; r = ""ab"".sub(""b"") { ""x"" =~ /x/; ""z"" }; puts ""sub str blk: #{$~&.[](0).inspect} #{r.inspect}""; end
def j; ""12"".scan(/(.)/) { ""y"".match(/(.)/) }; puts ""scan blk: #{$~&.[](0).inspect}""; end
def k; ""12"".scan(/(.)/) { ""y"".match(/(.)/); break }; puts ""scan blk break: #{$~&.[](0).inspect}""; end
def l; r = []; ""ab"".gsub(/(.)/) { r << $~[0]; ""x"".match(/./); r << $~[0]; ""z"" }; puts ""gsub inside: #{r.inspect} after #{$~&.[](0).inspect}""; end
def m; ""ab"".sub(/(.)/) { ""x"".match(/(.)/); ""z"" }; puts ""sub then $1: #{$1.inspect} #{$`.inspect}""; end
def n; ""ab"".sub(/z/) { 1 }; puts ""sub nomatch: #{$~.inspect}""; end
%i[a b c d e f g h i j k l m n].each { |x| send(x) }
", @"
sub blk match: ""x"" ""zb""
sub blk none: ""a"" ""zb""
sub blk failed: nil ""zb""
sub! blk match: ""x"" ""zb""
gsub blk match: ""b"" ""zz""
gsub blk none: ""b"" ""AB""
gsub blk failed: ""b"" ""zz""
gsub! blk match: ""b"" ""zz""
sub str blk: ""x"" ""az""
scan blk: ""2""
scan blk break: ""y""
gsub inside: [""a"", ""x"", ""b"", ""x""] after ""b""
sub then $1: ""x"" """"
sub nomatch: nil
");
        }

        /// <summary>
        /// $~.string keeps a String subclass's class and is a frozen receiver itself (rb_str_new_frozen),
        /// except after String#sub: rb_str_sub matches on str_duplicate(rb_cString, str), so there it is
        /// a String copy even for a subclass or a frozen receiver (#89). The expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_MatchStringClassAndIdentity1() {
            TestOutput(@"
class S < String; end
def t(label, src, m) = puts([label, m.string.class, m.string.equal?(src), m.string.frozen?, m.string].inspect)
s = S.new(""abc""); f = ""xyz"".freeze; fs = S.new(""xyz"").freeze; u = +""hello""
s =~ /b/; t(:match_sub, s, $~)
f =~ /y/; t(:match_frozen, f, $~)
fs =~ /y/; t(:match_frozen_sub, fs, $~)
u =~ /l/; t(:match_plain, u, $~)
s.sub(/a/, ""q""); t(:sub, s, $~)
f.sub(/x/, ""q""); t(:sub_frozen, f, $~)
fs.sub(/x/) { ""q"" }; t(:sub_blk_frozen_sub, fs, $~)
s.sub(/a/, ""a"" => ""q""); t(:sub_hash, s, $~)
s.sub(""a"", ""q""); t(:sub_strpat, s, $~)
u.sub(/l/, ""q""); t(:sub_plain, u, $~)
s1 = S.new(""abc""); s1.sub!(/a/, ""q""); t(:sub_bang, s1, $~)
s.gsub(/a/, ""q""); t(:gsub, s, $~)
f.gsub(/x/, ""q""); t(:gsub_frozen, f, $~)
f.scan(/./); t(:scan_frozen, f, $~)
s2 = S.new(""abc""); m = s2.match(/b/); s2 << ""zz""; t(:mutated, s2, m)
", @"
[:match_sub, S, false, true, ""abc""]
[:match_frozen, String, true, true, ""xyz""]
[:match_frozen_sub, S, true, true, ""xyz""]
[:match_plain, String, false, true, ""hello""]
[:sub, String, false, true, ""abc""]
[:sub_frozen, String, false, true, ""xyz""]
[:sub_blk_frozen_sub, String, false, true, ""xyz""]
[:sub_hash, String, false, true, ""abc""]
[:sub_strpat, String, false, true, ""abc""]
[:sub_plain, String, false, true, ""hello""]
[:sub_bang, S, false, true, ""abc""]
[:gsub, S, false, true, ""abc""]
[:gsub_frozen, String, true, true, ""xyz""]
[:scan_frozen, String, true, true, ""xyz""]
[:mutated, S, false, true, ""abc""]
");
        }

        /// <summary>
        /// Regexps of the same pattern, options and timeout share the translated CLR regex (#89):
        /// errors are still raised every time, \G and named groups still work, and each Regexp
        /// still counts its own way up to being compiled. The expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_SharedTranslation1() {
            TestOutput(@"
r = (1..3).map { Regexp.new(""(?<w>\\w+)@(\\w+)"") }
p [r.map(&:names).uniq, r.map { ""joe@ex"" =~ it }, r[0] == r[2], r[0].equal?(r[1])]
p [Regexp.new(""ab"", Regexp::IGNORECASE) =~ ""xAB"", Regexp.new(""ab"") =~ ""xAB"", Regexp.new(""a.c"", Regexp::MULTILINE) =~ ""a\nc"", Regexp.new(""a.c"") =~ ""a\nc""]
g = Regexp.new(""\\Gab""); h = Regexp.new(""\\Gab"")
p [""xab"".index(g, 1), ""xab"".index(h, 0), ""abab"".scan(h), ""xabab"".scan(g)]
3.times { p((Regexp.new(""a(b"") rescue $!.class)) }
t1 = Regexp.new(""a+"", timeout: 1.5); t2 = Regexp.new(""a+"")
p [t1.timeout, t2.timeout, ""baa""[t1], ""baa""[t2]]
x = ""ab""
p (0...9000).map { |i| ""zab#{i % 3}"" =~ /#{x}#{i % 3}/ }.uniq
p (1..5).map { |i| /(#{i})-(?<n>x)?/.names }
src = ""(\\w+)@(\\w+)\\.com""
12000.times { ""joe@example.com"" =~ Regexp.new(src) }
hot = Regexp.new(src)
12000.times { ""joe@example.com"" =~ hot }
p [""a joe@example.com b"".match(Regexp.new(src)).captures, $~.begin(0), ""no"" =~ Regexp.new(src)]
", @"
[[[""w""]], [0, 0, 0], true, false]
[1, nil, 0, nil]
[1, nil, [""ab"", ""ab""], []]
RegexpError
RegexpError
RegexpError
[1.5, nil, ""aa"", ""aa""]
[1]
[[""n""], [""n""], [""n""], [""n""], [""n""]]
[[""joe"", ""example""], 2, nil]
");
        }

        public void Regex_SharedTranslation2() {
            var field = typeof(RubyRegex).GetField("_cachedRegex", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var pattern = "shared(tr)+anslation2";
            var a = new RubyRegex(MutableString.CreateAscii(pattern), RubyRegexOptions.NONE);
            var b = new RubyRegex(MutableString.CreateAscii(pattern), RubyRegexOptions.NONE);
            var c = new RubyRegex(MutableString.CreateAscii(pattern), RubyRegexOptions.IgnoreCase);
            Assert(field.GetValue(a) != null && field.GetValue(a) == field.GetValue(b));
            Assert(field.GetValue(a) != field.GetValue(c));

            // a tiers up on its own uses; b, which already has its regex, is not affected, and a
            // Regexp made afterwards starts with the compiled one
            var input = MutableString.CreateAscii("x sharedtrtranslation2 y");
            for (int i = 0; i < 10001; i++) {
                Assert(a.Match(input) != null);
            }
            var compiled = (Regex)field.GetValue(a);
            Assert((compiled.Options & RegexOptions.Compiled) != 0);
            Assert(field.GetValue(b) != compiled);
            var d = new RubyRegex(MutableString.CreateAscii(pattern), RubyRegexOptions.NONE);
            Assert(field.GetValue(d) == compiled);
            Assert(d.Match(input).GetGroupStart(1) == 10); // the last "tr"
        }

        /// <summary>
        /// The encoding of a regexp literal and MRI's preprocessing of its pieces: a \x escape above
        /// 0x7f makes a US-ASCII file's literal binary, a literal interpolating only string literals
        /// is built once and a SyntaxError if it is invalid, each literal piece of an interpolated
        /// one must be valid alone, and the interpolated pieces must be valid and agree on an
        /// encoding (rb_reg_preprocess_dregexp). A \u escape cannot meet bytes of another encoding.
        /// </summary>
        public void Regex_LiteralEncodings1() {
            TestOutput(@"
require 'ruby4'
def t(code)
  eval(code).encoding
rescue SyntaxError, RegexpError, ArgumentError => e
  e.class
end
p t(%Q{# encoding: US-ASCII\n/\\x80/})
p t(%Q{/a\#{""\\x80""}/})
p t(%Q{/\\xc2\#{ }\\xa1/u})
p t(%Q{/\\xc2\\xa1\#{ }/u})
s1, s2 = '\xc2', '\xa1'
p((/#{s1}#{s2}/ rescue $!))
x = ""\x80""
p((/#{x}/ rescue $!))
p((Regexp.new(""\xc2\xa1\\u{6666}"".b) rescue $!))
p((Regexp.new(""\\u{6666}\\xc2\\xa1"".b) rescue $!))
p 2.times.map { /a#{""b""}c/ }.uniq(&:object_id).size
r = Regexp.new(""\xa4\xa2"".b.force_encoding(""EUC-JP""))
s = ""\x82\xa0"".b.force_encoding(""Windows-31J"")
p((/#{s}#{r}/ rescue $!))
", @"
#<Encoding:BINARY (ASCII-8BIT)>
SyntaxError
SyntaxError
#<Encoding:UTF-8>
#<ArgumentError: too short escaped multibyte character>
#<ArgumentError: invalid multibyte character>
#<RegexpError: UTF-8 character in non UTF-8 regexp: /\xC2\xA1\u{6666}/>
#<RegexpError: escaped non ASCII character in UTF-8 regexp: /\u{6666}\xc2\xa1/>
1
#<RegexpError: encoding mismatch in dynamic regexp : Windows-31J and EUC-JP>
");
        }

        /// <summary>
        /// A character property pins a regexp to the encoding of its source, as MRI's
        /// rb_reg_preprocess does (Regexp::FIXEDENCODING, and no match against a string of another
        /// encoding that is not ASCII only); a property name an encoding does not know is a RegexpError.
        /// Util/regexp-property-matrix.rb has the rest.
        /// </summary>
        public void Regex_PropertyEncoding1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  v = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.inspect}""
end
def d(r) = [r.options, r.encoding, r.fixed_encoding?]
t('literal') { d(/\p{L}/) + [/\p{L}/.to_s.encoding] }
t('escaped') { d(/\\p{L}/) }
t('comment') { [d(/(?#\p{L})x/), d(/x # \p{L}
/x)] }
t('union') { d(Regexp.union(/x/, /\p{L}/)) }
t('interpolation') { d(/#{/x/}\p{N}/) }
t('binary') { d(Regexp.new('\p{Alpha}'.b)) }
t('match euc-jp') { [0xa4a2].pack('n').force_encoding('EUC-JP') =~ /\p{L}/ }
t('match ascii only') { 'ab'.encode('EUC-JP') =~ /\p{L}/ }
t('match utf-16') { 'ab'.encode('UTF-16LE') =~ /\p{L}/ }
t('name in us-ascii') { Regexp.new('\p{L}'.encode('US-ASCII')) }
t('name in euc-jp') { [Regexp.new('\p{Hiragana}'.encode('EUC-JP')).encoding, (Regexp.new('\p{Hangul}'.encode('EUC-JP')) rescue $!.message)] }
t('marshal') { d(Marshal.load(Marshal.dump(/\p{L}/))) }
t('fragment') { d(/#{'\p{Alpha}'.encode('US-ASCII')}/) }
t('fragments') { /#{'\p{Alpha}'.encode('US-ASCII')}\p{L}/ }
", @"
literal: [16, #<Encoding:UTF-8>, true, #<Encoding:UTF-8>]
escaped: [0, #<Encoding:US-ASCII>, false]
comment: [[0, #<Encoding:US-ASCII>, false], [2, #<Encoding:US-ASCII>, false]]
union: [16, #<Encoding:UTF-8>, true]
interpolation: [16, #<Encoding:UTF-8>, true]
binary: [16, #<Encoding:BINARY (ASCII-8BIT)>, true]
match euc-jp: [Encoding::CompatibilityError, ""incompatible encoding regexp match (UTF-8 regexp with EUC-JP string)""]
match ascii only: 0
match utf-16: [Encoding::CompatibilityError, ""incompatible encoding regexp match (UTF-8 regexp with UTF-16LE string)""]
name in us-ascii: [RegexpError, ""invalid character property name {L}: /\\p{L}/""]
name in euc-jp: [#<Encoding:EUC-JP>, ""invalid character property name {Hangul}: /\\p{Hangul}/""]
marshal: [16, #<Encoding:UTF-8>, true]
fragment: [16, #<Encoding:US-ASCII>, true]
fragments: [RegexpError, ""encoding mismatch in dynamic regexp : US-ASCII and UTF-8""]
");
        }

        /// <summary>
        /// Regexp#inspect writes for the default internal encoding, or else the default external one
        /// (rb_reg_desc), as String#inspect does: under LANG=C, Regexp.new("\u3042").inspect is
        /// "/\\u3042/", not the character. A pattern that has to be escaped at all - a '/' in it, or
        /// an unprintable ASCII character - has every non-ASCII character escaped, even one the result
        /// could hold: \uXXXX in a Unicode regexp, \x{NNNN} (its bytes) in EUC-JP, \xNN for a byte.
        /// </summary>
        public void Regex_InspectResultEncoding1() {
            TestOutput(@"
require 'ruby4'
def t(ext, int = nil)
  Encoding.default_external = ext
  Encoding.default_internal = int
  rs = [Regexp.new(""\u3042""), Regexp.new(""\u3042/""), Regexp.new(""\u{1F600}\x01""), Regexp.new(""\\\u3042""),
        Regexp.new(""\xA4\xA2/"".b.force_encoding(""EUC-JP"")), Regexp.new(""\xA4\xA2"".b.force_encoding(""EUC-JP"")),
        Regexp.new(""\xE9"".b.force_encoding(""Windows-1252"")), Regexp.new(""a\x80"".b), Regexp.new(""\u3042"", Regexp::IGNORECASE)]
  puts ""#{ext} #{int}: "" + rs.map { |r| s = r.inspect; s.ascii_only? ? s : ""<#{s.encoding} #{s.b.unpack1('H*')}>"" }.join(' ')
ensure
  Encoding.default_internal = nil
  Encoding.default_external = 'UTF-8'
end
t('UTF-8')
t('US-ASCII')
t('EUC-JP')
t('BINARY')
t('US-ASCII', 'UTF-8')
", @"
UTF-8 : <UTF-8 2fe381822f> /\u3042\// /\u{1F600}\x01/ <UTF-8 2f5ce381822f> /\x{A4A2}\// /\x{A4A2}/ /\xE9/ /a\x80/ <UTF-8 2fe381822f69>
US-ASCII : /\u3042/ /\u3042\// /\u{1F600}\x01/ <UTF-8 2f5ce381822f> /\x{A4A2}\// /\x{A4A2}/ /\xE9/ /a\x80/ /\u3042/i
EUC-JP : /\u3042/ /\u3042\// /\u{1F600}\x01/ <UTF-8 2f5ce381822f> /\x{A4A2}\// <EUC-JP 2fa4a22f> /\xE9/ /a\x80/ /\u3042/i
BINARY : /\u3042/ /\u3042\// /\u{1F600}\x01/ <UTF-8 2f5ce381822f> /\x{A4A2}\// /\x{A4A2}/ /\xE9/ <ASCII-8BIT 2f61802f> /\u3042/i
US-ASCII UTF-8: <UTF-8 2fe381822f> /\u3042\// /\u{1F600}\x01/ <UTF-8 2f5ce381822f> /\x{A4A2}\// /\x{A4A2}/ /\xE9/ /a\x80/ <UTF-8 2fe381822f69>
");
        }

        /// <summary>
        /// A non-ASCII byte right after a backslash, in a single byte encoding, does not pin the
        /// regexp to the source's encoding (MRI's unescape_nonascii copies it "as is"), so
        /// Regexp.new("\\\xFF".b) is US-ASCII and not fixed; it is compiled again in the encoding of
        /// a non-ASCII string it is matched against, and fails where the byte is no character.
        /// Util/regexp-escaped-byte-matrix.rb has the rest.
        /// </summary>
        public void Regex_EscapedByteEncoding1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  v = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.inspect}""
end
def d(r) = [r.encoding, r.source.encoding, r.fixed_encoding?, r.options]
r = Regexp.new(""\\\xFF"".b)
t('escaped byte') { d(r) + [r.inspect.encoding, r =~ ""a"", r =~ ""\xFF"".b] }
t('preceded') { d(Regexp.new(""a\\\xFF"".b)) }
t('escaped backslash') { d(Regexp.new(""\\\\\xFF"".b)) }
t('unescaped byte') { d(Regexp.new(""\xFF"".b)) }
t('two bytes') { d(Regexp.new(""\\\xA4\xA2"".b)) }
t('latin-1') { d(Regexp.new(""\\\xFF"".b.force_encoding(""ISO-8859-1""))) }
t('euc-jp') { d(Regexp.new(""\\\xA4\xA2"".b.force_encoding(""EUC-JP""))) }
t('euc-jp invalid') { Regexp.new(""\\\xFF"".b.force_encoding(""EUC-JP"")) }
t('utf-8 invalid') { Regexp.new(""\\\xFF"".b.force_encoding(""UTF-8""), Regexp::IGNORECASE).encoding }
t('noencoding') { d(Regexp.new(""\\\xFF"".b, Regexp::NOENCODING)) }
t('noencoding latin-1') { Regexp.new(""\\\xFF"".b.force_encoding(""ISO-8859-1""), Regexp::NOENCODING) }
t('fixedencoding') { d(Regexp.new(""\\\xFF"".b, Regexp::FIXEDENCODING)) }
t('match latin-1') { Regexp.new(""\\\xFF"".b) =~ ""\xFF"".b.force_encoding(""ISO-8859-1"") }
t('match utf-8') { Regexp.new(""\\\xFF"".b) =~ ""\u00FF"" }
t('source again') { Regexp.new(r.source) }
t('interpolated') { /#{r}/ }
", @"
escaped byte: [#<Encoding:US-ASCII>, #<Encoding:US-ASCII>, false, 0, #<Encoding:US-ASCII>, nil, 0]
preceded: [#<Encoding:US-ASCII>, #<Encoding:US-ASCII>, false, 0]
escaped backslash: [#<Encoding:BINARY (ASCII-8BIT)>, #<Encoding:BINARY (ASCII-8BIT)>, true, 16]
unescaped byte: [#<Encoding:BINARY (ASCII-8BIT)>, #<Encoding:BINARY (ASCII-8BIT)>, true, 16]
two bytes: [#<Encoding:BINARY (ASCII-8BIT)>, #<Encoding:BINARY (ASCII-8BIT)>, true, 16]
latin-1: [#<Encoding:US-ASCII>, #<Encoding:US-ASCII>, false, 0]
euc-jp: [#<Encoding:EUC-JP>, #<Encoding:EUC-JP>, true, 16]
euc-jp invalid: [RegexpError, ""invalid multibyte character: /\\\xFF/""]
utf-8 invalid: [RegexpError, ""invalid multibyte character: /\\\xFF/i""]
noencoding: [#<Encoding:US-ASCII>, #<Encoding:US-ASCII>, false, 32]
noencoding latin-1: [RegexpError, ""/.../n has a non escaped non ASCII character in non ASCII-8BIT script: /\\\xFF/""]
fixedencoding: [#<Encoding:BINARY (ASCII-8BIT)>, #<Encoding:BINARY (ASCII-8BIT)>, true, 16]
match latin-1: 0
match utf-8: [ArgumentError, ""regexp preprocess failed: invalid multibyte character""]
source again: [RegexpError, ""invalid multibyte character: /\\\xFF/""]
interpolated: [ArgumentError, ""invalid multibyte character""]
");
        }

        /// <summary>
        /// MRI's unescape_nonascii (RubyRegex.Preprocess) beyond an escaped byte: a comment pins the
        /// encoding only in UTF-8, and the bytes of a # comment in extended mode are not checked;
        /// it stops at the first thing wrong, so an escape's error comes before the bytes after it.
        /// A US-ASCII regexp holding bytes outside ASCII writes those as \xHH in its text, is
        /// compiled again in the encoding of the string it is matched against, makes a union fail
        /// as rb_str_append does, and equals a regexp with the same source bytes.
        /// </summary>
        public void Regex_EscapedByteEncoding2() {
            TestOutput(@"
require 'ruby4'
def t(l)
  v = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.inspect}""
end
def d(r) = [r.encoding, r.fixed_encoding?, r.to_s.b]
t('comment') { d(Regexp.new(""(?#\xFF)a"".b)) }
t('comment utf-8') { d(Regexp.new(""(?#\xC3\xA9)a"".b.force_encoding(""UTF-8""))) }
t('extended comment') { d(Regexp.new(""a # \xFF"".b, Regexp::EXTENDED)) }
t('inline extended') { d(Regexp.new(""(?x:a # \xFF\n)\xFE"".b)) }
t('unchecked comment') { d(Regexp.new(""a # \xFF"".b.force_encoding(""UTF-8""), Regexp::EXTENDED)) }
t('hex escape first') { Regexp.new(""\\x\xFF"".b.force_encoding(""UTF-8"")) }
t('control escape') { Regexp.new(""\\c\xFF"".b) }
t('unmatched') { Regexp.new(""(?i:a"") }
t('windows-1252') { Regexp.new(""\\\x80"".b) =~ ""\x80"".b.force_encoding(""Windows-1252"") }
t('euro') { Regexp.new(""\\\x80"".b.force_encoding(""Windows-1252"")) =~ ""\u20AC"".encode(""Windows-1252"") }
r = Regexp.new(""\\\xFF"".b)
t('union') { [Regexp.union(r, ""a"").encoding, (Regexp.union(r, ""\u00FF"") rescue $!.message), (Regexp.union(""\u00FF"", r) rescue $!.message)] }
t('union utf-8') { Regexp.union(r, /\u00FF/) }
t('equal') { m = Regexp.new(""a # \xFF"".b, Regexp::EXTENDED); [m == Regexp.new(m.source, m.options), Marshal.load(Marshal.dump(m)).encoding] }
", @"
comment: [#<Encoding:US-ASCII>, false, ""(?-mix:(?#\\xFF)a)""]
comment utf-8: [#<Encoding:UTF-8>, true, ""(?-mix:(?#\xC3\xA9)a)""]
extended comment: [#<Encoding:US-ASCII>, false, ""(?x-mi:a # \\xFF)""]
inline extended: [#<Encoding:BINARY (ASCII-8BIT)>, true, ""(?-mix:(?x:a # \xFF\n)\xFE)""]
unchecked comment: [#<Encoding:UTF-8>, true, ""(?x-mi:a # \\xFF)""]
hex escape first: [RegexpError, ""invalid hex escape: /\\x\\xFF/""]
control escape: [RegexpError, ""too short control escape: /\\c\\xFF/""]
unmatched: [RegexpError, ""end pattern with unmatched parenthesis: /(?i:a/""]
windows-1252: 0
euro: 0
union: [#<Encoding:US-ASCII>, ""incompatible character encodings: US-ASCII and UTF-8"", ""incompatible character encodings: UTF-8 and US-ASCII""]
union utf-8: [RegexpError, ""invalid multibyte character: /(?-mix:\\\xFF)|(?-mix:\\u00FF)/""]
equal: [true, #<Encoding:US-ASCII>]
");
        }

        /// <summary>
        /// MRI's unescape_nonascii keeps one fixed encoding: a character, an escape of bytes and a
        /// \u escape that disagree are an error, and escaped bytes outside ASCII have to make a
        /// whole character. An interpolated regexp reads each fragment so, /n ones as BINARY, and
        /// Regexp.union classifies a string by its encoding and ASCII content alone.
        /// </summary>
        public void Regex_EscapedByteEncoding3() {
            TestOutput(@"
require 'ruby4'
def t(l)
  v = begin; r = yield; r.is_a?(Regexp) ? [r.encoding, r.fixed_encoding?] : r; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.inspect}""
end
L = ->(s) { s.encode(""ISO-8859-1"") }
t('escape then literal') { Regexp.new(L[""\\u00E9\u00e9""]) }
t('escape then byte') { Regexp.new(L[""\\u00E9\\xE9""]) }
t('byte then escape') { Regexp.new('\xFF\u00e9'.b) }
t('class') { Regexp.new('[\u00e9-\xFF]'.b) }
t('escaped character') { Regexp.new('\xC3\xA9') }
t('cut short') { Regexp.new('\xC3') }
t('not a character') { Regexp.new('\xC3\x41') }
t('meta') { Regexp.new('\M-\C-a') }
t('surrogate') { Regexp.new('\uD800\x') }
t('list space') { r = Regexp.new('\u{ 41 42 }'); r =~ ""AB"" }
t('fragment') { s = '\xC3z'; /#{s}/ }
t('fragment n') { s = '\x'; /#{s}/n }
t('fragments') { s = '\u00e9'; /#{s}\xE9/n }
t('union string') { Regexp.union('\M-a', L[""\u00e9""]) }
t('retry') { r = Regexp.allocate; (r.send(:initialize, ""\u00e9"", Regexp::NOENCODING) rescue nil); r.send(:initialize, ""a""); r.source }
t('translated') { Regexp.new('\xC3\xA9)') }
", @"
escape then literal: [RegexpError, ""non ASCII character in UTF-8 regexp: /\\u00E9\\xE9/""]
escape then byte: [RegexpError, ""escaped non ASCII character in UTF-8 regexp: /\\u00E9\\xE9/""]
byte then escape: [RegexpError, ""UTF-8 character in non UTF-8 regexp: /\\xFF\\u00e9/""]
class: [RegexpError, ""escaped non ASCII character in UTF-8 regexp: /[\\u00e9-\\xFF]/""]
escaped character: [#<Encoding:UTF-8>, true]
cut short: [RegexpError, ""too short escaped multibyte character: /\\xC3/""]
not a character: [RegexpError, ""invalid multibyte escape: /\\xC3\\x41/""]
meta: [RegexpError, ""invalid multibyte escape: /\\M-\\C-a/""]
surrogate: [RegexpError, ""invalid Unicode range: /\\uD800\\x/""]
list space: 0
fragment: [ArgumentError, ""too short escaped multibyte character""]
fragment n: [ArgumentError, ""invalid hex escape""]
fragments: [RegexpError, ""encoding mismatch in dynamic regexp : UTF-8 and ASCII-8BIT""]
union string: [#<Encoding:ISO-8859-1>, true]
retry: ""a""
translated: [RegexpError, ""unmatched close parenthesis: /\\xC3\\xA9)/""]
");
        }

        /// <summary>
        /// From a scan pointer inside a character of a valid subject, MRI's strscan matches the rest as a
        /// string of its own: the split character's bytes are characters there ("\xA9llo"). A subject that
        /// is broken as a whole still raises.
        /// </summary>
        public void StringScanner_InsideCharacter1() {
            TestOutput(@"
require 'strscan'
s = StringScanner.new(""h\u00e9llo w, x"")
s.pos = 2
p s.scan(/\S+/), s.pos, s.matched, s.pre_match.bytes, s[0]
s.pos = 2
p s.skip(/\s+/), s.exist?(/ /), s.match?(/\w+/), s.scan_until(/,/), s.pos
e = StringScanner.new(""\xA4\xA2a b"".dup.force_encoding(""EUC-JP""))
e.pos = 1
p e.scan(/\S+/), e.pos, e.rest
e.pos = 1
p e.scan_until(/ /), e.charpos
b = StringScanner.new(""ab\xE9c d"".dup.force_encoding(""UTF-8""))
b.pos = 2
p((b.scan(/\S+/) rescue $!))
", @"
""\xA9llo""
6
""\xA9llo""
[104, 195]
""\xA9llo""
nil
5
nil
""\xA9llo w,""
9
""\xA2a""
3
"" b""
""\xA2a ""
3
#<ArgumentError: invalid byte sequence in UTF-8>
");
        }

        /// <summary>
        /// A subject replaced by a shorter one under the scan pointer: MRI's scans answer nil, #rest is
        /// empty, #bol? is nil and #charpos counts the bytes beyond the end as characters.
        /// </summary>
        public void StringScanner_ShorterSubject1() {
            TestOutput(@"
require 'strscan'
s = +""hello world""
ss = StringScanner.new(s)
ss.scan(/\S+/); ss.skip(/\s+/)
s.replace(""a b"")
p [ss.scan(/\S+/), ss[0], ss.pos, ss.matched, ss.pre_match, ss.rest, ss.charpos, ss.getch, ss.bol?, ss.eos?]
p [ss.peek(2), ss.rest_size, ss.check(/x/), ss.skip(""a""), ss.exist?(/a/), ss.rest?, ss.inspect]
", @"
[nil, nil, 6, nil, nil, """", 6, nil, nil, true]
["""", 0, nil, nil, nil, false, ""#<StringScanner fin>""]
");
        }

        /// <summary>
        /// A String pattern whose encoding is incompatible with the subject's is an error to MRI's strscan
        /// (rb_enc_check), not a miss; an ASCII pattern, or an ASCII-only subject, is compatible.
        /// </summary>
        public void StringScanner_LiteralEncoding1() {
            TestOutput(@"
require 'strscan'
b = StringScanner.new(""ab\xE9c"".b)
p((b.scan(""\u00e9"") rescue $!), (b.scan(""a"") rescue $!), (b.skip_until(""\u00e9"") rescue $!))
e = StringScanner.new(""\xA4\xA2a"".dup.force_encoding(""EUC-JP""))
e.pos = 3
p((e.scan(""\u00e9"") rescue $!), (e.check("""") rescue $!))
a = StringScanner.new(""abc"")
p((a.scan(""\u00e9"") rescue $!))
u = StringScanner.new(""h\u00e9"")
p((u.scan(""\xE9"".b) rescue $!))
", @"
#<Encoding::CompatibilityError: incompatible character encodings: BINARY (ASCII-8BIT) and UTF-8>
""a""
#<Encoding::CompatibilityError: incompatible character encodings: BINARY (ASCII-8BIT) and UTF-8>
#<Encoding::CompatibilityError: incompatible character encodings: EUC-JP and UTF-8>
""""
nil
#<Encoding::CompatibilityError: incompatible character encodings: UTF-8 and BINARY (ASCII-8BIT)>
");
        }

        /// <summary>
        /// From a scan pointer inside a character, '.' (and \A., (?m:.)) matches a byte of the split character
        /// as a character of its own, as Onigmo does: such a byte reaches .NET as a lone U+DC00-U+DCFF.
        /// </summary>
        public void StringScanner_DotOnSplitByte1() {
            TestOutput(@"
require 'ruby4'
require 'strscan'
def at(s, pos) = StringScanner.new(s).tap { |x| x.pos = pos }
p at(""h\u00e9llo"", 2).check(/./), at(""h\u00e9llo"", 2).scan(/\A./), at(""h\u00e9llo"", 2).scan_full(/./, false, true)
p at(""a\u{1F600}b"", 2).scan(/./), at(""a\u{1F600}b"", 3).scan(/(?m:.)/), at(""a\u{1F600}b"", 4).scan(/./)
e = at(""\xA4\xA2a"".dup.force_encoding(""EUC-JP""), 1)
p e.check(/./), e.scan(/\A.a/)
p at(""h\u00e9llo"", 2).scan(/.l/), at(""h\u00e9llo"", 2).scan(/..+/)
", @"
""\xA9""
""\xA9""
""\xA9""
""\x9F""
""\x98""
""\x80""
""\xA2""
""\xA2a""
""\xA9l""
""\xA9llo""
");
        }

        /// <summary>
        /// From a scan pointer inside a character, Onigmo matches a byte of the split character with a negated escape
        /// (\S \D \W \H), a class negated at its top ([^l]) and \X, but not with a positive class ([\S], \w, \p{Any}).
        /// </summary>
        public void StringScanner_NegatedClassOnSplitByte1() {
            TestOutput(@"
require 'ruby4'
require 'strscan'
def at(s, pos) = StringScanner.new(s).tap { |x| x.pos = pos }
p ['.', (at(""h\u00e9llo"", 2).scan(Regexp.new('.')) rescue $!.class)]
p ['\\S', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\S')) rescue $!.class)]
p ['[^l]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^l]')) rescue $!.class)]
p ['[^a-z]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^a-z]')) rescue $!.class)]
p ['\\D', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\D')) rescue $!.class)]
p ['\\W', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\W')) rescue $!.class)]
p ['\\H', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\H')) rescue $!.class)]
p ['[[:^space:]]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[[:^space:]]')) rescue $!.class)]
p ['[^\\s]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^\\s]')) rescue $!.class)]
p ['P{Space}', (at(""h\u00e9llo"", 2).scan(Regexp.new('P{Space}')) rescue $!.class)]
p ['[\\s\\S]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[\\s\\S]')) rescue $!.class)]
p ['[\\S]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[\\S]')) rescue $!.class)]
p ['\\w', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\w')) rescue $!.class)]
p ['\\s', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\s')) rescue $!.class)]
p ['[^\\w]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^\\w]')) rescue $!.class)]
p ['[\\W]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[\\W]')) rescue $!.class)]
p ['[^l]+', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^l]+')) rescue $!.class)]
p ['\\S+', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\S+')) rescue $!.class)]
p ['\\X', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\X')) rescue $!.class)]
p ['\\R', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\R')) rescue $!.class)]
p ['[^\\n]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^\\n]')) rescue $!.class)]
p ['(?i)[^l]', (at(""h\u00e9llo"", 2).scan(Regexp.new('(?i)[^l]')) rescue $!.class)]
p ['[^\\u00e9]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^\\u00e9]')) rescue $!.class)]
p ['\\p{Any}', (at(""h\u00e9llo"", 2).scan(Regexp.new('\\p{Any}')) rescue $!.class)]
p ['[\\x80-\\xff]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[\\x80-\\xff]')) rescue $!.class)]
p ['[^l\\u3042]', (at(""h\u00e9llo"", 2).scan(Regexp.new('[^l\\u3042]')) rescue $!.class)]
", @"
[""."", ""\xA9""]
[""\\S"", ""\xA9""]
[""[^l]"", ""\xA9""]
[""[^a-z]"", ""\xA9""]
[""\\D"", ""\xA9""]
[""\\W"", ""\xA9""]
[""\\H"", ""\xA9""]
[""[[:^space:]]"", nil]
[""[^\\s]"", ""\xA9""]
[""P{Space}"", nil]
[""[\\s\\S]"", nil]
[""[\\S]"", nil]
[""\\w"", nil]
[""\\s"", nil]
[""[^\\w]"", ""\xA9""]
[""[\\W]"", nil]
[""[^l]+"", ""\xA9""]
[""\\S+"", ""\xA9llo""]
[""\\X"", ""\xA9""]
[""\\R"", nil]
[""[^\\n]"", ""\xA9""]
[""(?i)[^l]"", ""\xA9""]
[""[^\\u00e9]"", ""\xA9""]
[""\\p{Any}"", nil]
[""[\\x80-\\xff]"", RegexpError]
[""[^l\\u3042]"", ""\xA9""]
");
        }

        /// <summary>
        /// A BINARY subject is matched with Onigmo's ASCII-8BIT ctype table (MRI's
        /// rb_reg_prepare_enc compiles a regexp that is not fixed-encoding for the subject's
        /// encoding): no letters, punctuation, word characters or case pairs above 0x7F, where .NET
        /// sees U+0080-U+00FF. ISO-8859-1 and UTF-8 subjects keep their own letters, and a BINARY
        /// regexp's \p{Punct} is [[:punct:]] even on ASCII text.
        /// </summary>
        /// <summary>
        /// Against an ISO-8859-1 subject Onigmo uses its ISO-8859-1 ctype table, not Unicode's:
        /// the superscripts and vulgar fractions are word characters, U+00A7 and U+00B6 are not
        /// punctuation but the soft hyphen is, U+0085 is neither a space nor a line break, and
        /// /i folds no case pair onto U+00DF, U+00FF or U+00B5.
        /// </summary>
        public void Regex_Latin1Ctype1() {
            TestOutput(@"
def l(s) = s.dup.force_encoding(""ISO-8859-1"")
s = l(""\xAA\xA7\xB2\xA0\xD7\xB6\xAD\xBC"")
p s.scan(/[[:word:]]/).map(&:ord)
p s.scan(/(?u)\w/).map(&:ord)
p s.scan(/[[:punct:]]/).map(&:ord)
p s.scan(/[[:space:]]|\s/).map(&:ord)
p s.scan(/(?a)[[:alpha:]]/).map(&:ord)
p s.scan(/\b./).map(&:ord)
p l(""a\x85"").scan(/\R/).size
p l(""\xDF\xFF\xB5\xC0"").scan(/[[:upper:]]/i).map(&:ord)
p l(""abc"").scan(/\w/).size
", @"
[170, 178, 188]
[170, 178, 188]
[173]
[160]
[170]
[170, 167, 178, 160, 188]
0
[192]
3
");
        }

        /// <summary>
        /// Under /i a character or class takes the characters Onigmo's case folding takes for it, which .NET's IgnoreCase
        /// leaves out in part: U+017F folds to s, U+00B5 to mu, U+212A to k, astral letters to their pairs. The ASCII
        /// ctypes (\w) fold nothing, and a class takes nothing .NET would add (U+212A into \w).
        /// </summary>
        public void Regex_CaseFoldGroups1() {
            TestOutput(@"
c = [""µ"", ""ſ"", ""K"", ""ͅ"", ""ς"", ""ı"", ""s"", ""k""]
[/[[:upper:]]/i, /[a-z]/i, /[^[:upper:]]/i, /\w/i, /[s\w]/i, /[a-z&&\w]/i, /s/i, /Μ/i, /\p{Lu}/i, /(?i:s)/, /(?i)(?-i:s)/].each_with_index do |r, i|
  puts ""#{i}: #{c.map { |x| (x =~ r) ? 1 : 0 }.join}""
end
p ""\u{10428}"" =~ /\u{10400}/i, ""\u{10428}"" =~ /[\u{10400}]/i, ""a\u{10428}\u{10400}b"".gsub(/\u{10400}/i, ""-"")
", @"
0: 11111011
1: 01100011
2: 00000100
3: 00000011
4: 01000011
5: 00000011
6: 01000010
7: 10000000
8: 11111011
9: 01000010
10: 00000010
0
0
""a--b""
", 1);
        }

        public void Regex_BinaryCtype1() {
            TestOutput(@"
require 'ruby4'
def t(l)
  v = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{l}: #{v.inspect}""
end
s = ""a\xE9b\xFF c\xC9"".b
t('property /n') { ""\xff"".b =~ /\p{Alpha}/n }
t('posix') { ""\xff"".b =~ Regexp.new('[[:alpha:]]'.b) }
t('word') { ""\xff"".b =~ Regexp.new('\p{Word}'.b) }
t('lower') { ""\xff"".b =~ Regexp.new('\p{Lower}'.b) }
t('negated') { [""\xff"".b =~ /[[:^alpha:]]/, ""\xff"".b =~ /\P{Alpha}/n] }
t('\w') { [""\xff"".b =~ /\w/n, ""\xff"".b =~ /(?u)\w/] }
t('punct') { [""$"".b =~ Regexp.new('\p{Punct}'.b), ""$\xff"".b =~ /[[:punct:]]+/, ""\xab"".b =~ /[[:punct:]]/] }
t('\b') { [s.scan(/\b./), s.split(/\b/)] }
t('\R') { [""\x85"".b =~ /\R/, ""\r\n\x85"".b[/\R+/]] }
t('scan') { s.scan(/[[:alpha:]]+/) }
t('gsub') { s.gsub(/\p{^Alpha}/n, '.') }
t('/i literal') { [""\xC9"".b =~ /\xE9/in, ""\xC9"".b =~ Regexp.new(""\xE9"".b, Regexp::IGNORECASE), ""\xE9"".b =~ /\xE9/in] }
t('/i class') { [""\xC9"".b =~ /[\xE0-\xEF]/in, ""\xC9"".b =~ /[^\xE9]/in, ""A\xE9"".b =~ /[^a]/in, ""A\xE9"".b =~ /a/in] }
t('/i posix') { s.scan(/[[:upper:]]+/i) }
t('(?i)') { ""\xC9a"".b =~ /(?i:\xE9)|(?i)A/n }
t('one regexp') { re = /[[:alpha:]]/; [re.match?(""\u00e9""), re.match?(""\xE9"".b), re.match?(""\u00e9""), re.match?(""\xE9"".dup.force_encoding(""ISO-8859-1""))] }
t('iso-8859-1') { [""\xE9"".dup.force_encoding(""ISO-8859-1"") =~ /[[:alpha:]]/, ""\xC9"".dup.force_encoding(""ISO-8859-1"") =~ Regexp.new(""\xE9"".dup.force_encoding(""ISO-8859-1""), Regexp::IGNORECASE)] }
t('utf-8') { [""\u00e9"" =~ /\p{Alpha}/, ""\u00e9"" =~ /\b/] }
t('absent /i') { a = ""\xE9a"".b; [a.match(/(?~\xE9a)/in, 0)[0], a.match(/(?~\xE9a)/in, 1)[0], ""\xC9a"".b.match(/(?~\xE9a)/in)[0], a.match(/(?~\xC9a)/in)[0]] }
", @"
property /n: nil
posix: nil
word: nil
lower: nil
negated: [0, 0]
\w: [nil, nil]
punct: [0, 0, nil]
\b: [[""a"", ""\xE9"", ""b"", ""\xFF"", ""c"", ""\xC9""], [""a"", ""\xE9"", ""b"", ""\xFF "", ""c"", ""\xC9""]]
\R: [nil, ""\r\n""]
scan: [""a"", ""b"", ""c""]
gsub: ""a.b..c.""
/i literal: [nil, nil, 0]
/i class: [nil, 0, 1, 0]
/i posix: [""a"", ""b"", ""c""]
(?i): 1
one regexp: [true, false, true, true]
iso-8859-1: [0, 0]
utf-8: [0, 0]
absent /i: [""\xE9"", ""a"", ""\xC9a"", ""\xE9a""]
");
        }

        /// <summary>
        /// MatchData#match and #match_length take a Symbol or a String as a group's name and read anything else as an index, as
        /// MRI's match_getter does (NUM2INT): match(Object.new) is "no implicit conversion of Object into Integer", match(1.9) is
        /// group 1, not an undefined group named "1.9".
        /// </summary>
        public void MatchData_MatchIndex1() {
            TestOutput(@"
require 'ruby4'
class TI; def initialize(v) = @v = v; def to_int = @v; end
class Odd; end
def t(s); r = yield; puts ""#{s}: #{r.inspect}""; rescue Exception => e; puts ""#{s}: #{e.class}: #{e.message} | #{e.backtrace_locations.map(&:label).first(1).join}""; end
md = /(?<x>b)(c)?/.match(""abd"")
[[""nil"", nil], [""true"", true], [""1.0"", 1.0], [""1.9"", 1.9], [""-0.5"", -0.5], [""2**40"", 2**40], [""2**70"", 2**70], [""-2**31-1"", -2**31-1],
 [""1e20"", 1e20], [""NaN"", Float::NAN], [""to_int 1"", TI.new(1)], [""to_int str"", TI.new(""x"")], [""odd"", Odd.new],
 [""\""x\"""", ""x""], ["":x"", :x], [""\""y\"""", ""y""], [""0"", 0], [""2"", 2], [""-1"", -1]].each do |label, a|
  t(""match #{label}"") { md.match(a) }
  t(""match_length #{label}"") { md.match_length(a) }
end
", @"
match nil: TypeError: no implicit conversion from nil to integer | MatchData#match
match_length nil: TypeError: no implicit conversion from nil to integer | MatchData#match_length
match true: TypeError: no implicit conversion of true into Integer | MatchData#match
match_length true: TypeError: no implicit conversion of true into Integer | MatchData#match_length
match 1.0: ""b""
match_length 1.0: 1
match 1.9: ""b""
match_length 1.9: 1
match -0.5: ""b""
match_length -0.5: 1
match 2**40: RangeError: integer 1099511627776 too big to convert to 'int' | MatchData#match
match_length 2**40: RangeError: integer 1099511627776 too big to convert to 'int' | MatchData#match_length
match 2**70: RangeError: bignum too big to convert into 'long' | MatchData#match
match_length 2**70: RangeError: bignum too big to convert into 'long' | MatchData#match_length
match -2**31-1: RangeError: integer -2147483649 too small to convert to 'int' | MatchData#match
match_length -2**31-1: RangeError: integer -2147483649 too small to convert to 'int' | MatchData#match_length
match 1e20: RangeError: float 1e+20 out of range of integer | MatchData#match
match_length 1e20: RangeError: float 1e+20 out of range of integer | MatchData#match_length
match NaN: RangeError: float NaN out of range of integer | MatchData#match
match_length NaN: RangeError: float NaN out of range of integer | MatchData#match_length
match to_int 1: ""b""
match_length to_int 1: 1
match to_int str: TypeError: can't convert TI to Integer (TI#to_int gives String) | MatchData#match
match_length to_int str: TypeError: can't convert TI to Integer (TI#to_int gives String) | MatchData#match_length
match odd: TypeError: no implicit conversion of Odd into Integer | MatchData#match
match_length odd: TypeError: no implicit conversion of Odd into Integer | MatchData#match_length
match ""x"": ""b""
match_length ""x"": 1
match :x: ""b""
match_length :x: 1
match ""y"": IndexError: undefined group name reference: y | MatchData#match
match_length ""y"": IndexError: undefined group name reference: y | MatchData#match_length
match 0: ""b""
match_length 0: 1
match 2: IndexError: index 2 out of matches | MatchData#match
match_length 2: IndexError: index 2 out of matches | MatchData#match_length
match -1: IndexError: index -1 out of matches | MatchData#match
match_length -1: IndexError: index -1 out of matches | MatchData#match_length
");
        }

        /// <summary>
        /// MRI keeps a regexp timeout as nanoseconds in a uint64 (double2hrtime) and answers it back in seconds: from
        /// 2**63 s up it is the largest count, a product of 10**9 too big for a uint64 is 0, and under a nanosecond is no
        /// timeout (CRuby's TestRegexp#test_s_timeout_corner_cases, #test_timeout_corner_cases).
        /// </summary>
        public void Regex_TimeoutNanoseconds1() {
            TestOutput(@"
require 'ruby4'
Regexp.timeout = Float::INFINITY
p Regexp.timeout
Regexp.timeout = 1e300
p Regexp.timeout
Regexp.timeout = 1.23456789012
p Regexp.timeout
Regexp.timeout = 1e-10
p Regexp.timeout
Regexp.timeout = 1e11
p Regexp.timeout
Regexp.timeout = nil
p Regexp.new(""a"", timeout: Float::INFINITY).timeout, Regexp.new(""a"", timeout: 2.5).timeout
", @"
18446744073.709553
18446744073.709553
1.23456789
nil
nil
18446744073.709553
2.5
");
        }

        /// <summary>
        /// Onigmo reads (?:X) as X, so a quantifier after a group whose body is a single quantified atom is applied to that
        /// atom's quantifier, and set_quantifier warns about the pair as it does for a** (not for a capture, an option group, an
        /// alternation or a possessive quantifier). Regexp.new reports the warnings (rb_reg_initialize), and none if $VERBOSE is nil.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_NestedRepeatThroughGroup1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
%w[(?:a?)? (?:a+)? (?:(?:a*))+ (?:[ab]*)* (?:a*){0,1} (a?)? (?i:a?)? (?:a?b)? (?:a?|b)? (?:a?+)?].each do |s|
  Regexp.new(s)
end
eval('/^(?:a{0,1})*$/')
$VERBOSE = nil
Regexp.new(""(?:a*)+"")
", @"
regular expression has redundant nested repeat operator '?': /(?:a?)?/
nested repeat operator '+' and '?' was replaced with '*' in regular expression: /(?:a+)?/
regular expression has redundant nested repeat operator '*': /(?:(?:a*))+/
regular expression has redundant nested repeat operator '*': /(?:[ab]*)*/
regular expression has redundant nested repeat operator '*': /(?:a*){0,1}/
nested repeat operator '?' and '*' was replaced with '*' in regular expression: /^(?:a{0,1})*$/
", 0, 6);
        }

        /// <summary>
        /// Onigmo's warnings about a '-' or ']' that is not escaped (CC_ESC_WARN, CLOSE_BRACKET_WITHOUT_ESC_WARN): [-a], [a-],
        /// [a-b-], [\w-] and a ']' that starts the pattern are allowed; [--x], [a-b-c], [!--x], [a-&&b], [a&&-x], a] and []a] are
        /// warned about. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_UnescapedInClassWarnings1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
%w([0-1-\s] [-a] [--x] [a-] [a-b-] [a-b-c] [!--x] [a-&&b] [a&&-x] [[ab]-c] [\w-] a] ]a []a]).each do |s|
  Regexp.new(s)
end
eval('/[a-b-c]/')
", @"
character class has '-' without escape: /[0-1-\s]/
character class has '-' without escape: /[--x]/
character class has '-' without escape: /[a-b-c]/
character class has '-' without escape: /[!--x]/
character class has '-' without escape: /[a-&&b]/
character class has '-' without escape: /[a&&-x]/
regular expression has ']' without escape: /a]/
character class has ']' without escape: /[]a]/
character class has '-' without escape: /[a-b-c]/
", 0, 9);
        }

        /// <summary>
        /// A warning about a pattern ends with the pattern as Onigmo's onig_vsnprintf_with_pattern writes it: a character of
        /// more than one byte as it is (each byte as \xHH in UTF-16), '/' as '\/', and a control character, a tab or newline as
        /// \xHH; and without it when it may not fit in the 256-byte buffer. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_WarningPatternText1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
Regexp.new(""[\n]**"")
Regexp.new(""a**/"", ""i"")
Regexp.new(""a**/"".encode(""UTF-16LE""))
Regexp.new(""\xff**"".b)
Regexp.new(""あ**"")
Regexp.new(""a** \t"")
Regexp.new(""a**"" + ""b"" * 45)
Regexp.new(""a**"" + ""b"" * 46)
eval('/a**\//')
", @"
regular expression has redundant nested repeat operator '*': /[\x0a]**/
regular expression has redundant nested repeat operator '*': /a**\//
regular expression has redundant nested repeat operator '*': /\x61\x00\x2a\x00\x2a\x00\x2f\x00/
regular expression has redundant nested repeat operator '*': /\xff**/
regular expression has redundant nested repeat operator '*': /あ**/
regular expression has redundant nested repeat operator '*': /a** \x09/
regular expression has redundant nested repeat operator '*': /a**bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/
regular expression has redundant nested repeat operator '*'
regular expression has redundant nested repeat operator '*': /a**\//
", 0, 9);
        }

        /// <summary>
        /// The warnings Onigmo gives only with $VERBOSE: a class member that overlaps one before it in the same operand (once a
        /// pattern, CC_DUP_WARN; not what /i folds into a member), and an escaped letter that means nothing (conv_backslash_value's
        /// UNKNOWN_ESC_WARN; not \o, nor \Q outside a class). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_VerboseWarnings1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
$VERBOSE = true
%w([aa] [a-cb-d] [\w\d] [[:^alpha:]0] [a[a]] [a-z&&aa] [aA] [ab] [a-c&&b] [aabb] \j [\j] \Q [\Q] \o \E).each do |s|
  Regexp.new(s)
end
Regexp.new(""[aa]"", Regexp::IGNORECASE)
eval('/\A\Qfoo\E\z/')
$VERBOSE = false
Regexp.new(""[aa]"")
Regexp.new(""\\j"")
", @"
character class has duplicated range: /[aa]/
character class has duplicated range: /[a-cb-d]/
character class has duplicated range: /[\w\d]/
character class has duplicated range: /[[:^alpha:]0]/
character class has duplicated range: /[a[a]]/
character class has duplicated range: /[a-z&&aa]/
character class has duplicated range: /[aabb]/
Unknown escape \j is ignored: /\j/
Unknown escape \j is ignored: /[\j]/
Unknown escape \Q is ignored: /[\Q]/
Unknown escape \E is ignored: /\E/
character class has duplicated range: /[aa]/
Unknown escape \E is ignored: /\A\Qfoo\E\z/
", 0, 13);
        }

        /// <summary>
        /// Onigmo's fetch_token reads \p or \P that no '{' follows, and \g or \k that no name follows, as the letter itself, after
        /// a warning (none for \g or \k at the end of the pattern), inside a class too. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_EscapeWithoutArgument1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
%w[\p \pa \P [\p] \gx \kx \g \k].each do |s|
  r = Regexp.new(s)
  puts ""#{r.source} #{r.match(s.delete('\\[]'))&.[](0).inspect}""
end
eval('/\p%s/')
p Regexp.new(""\\p"", ""i"").match?(""P"")
", @"
invalid Unicode Property \p: /\p/
\p ""p""
invalid Unicode Property \p: /\pa/
\pa ""pa""
invalid Unicode Property \P: /\P/
\P ""P""
invalid Unicode Property \p: /[\p]/
[\p] ""p""
invalid subexp call: /\gx/
\gx ""gx""
invalid back reference: /\kx/
\kx ""kx""
\g ""g""
\k ""k""
invalid Unicode Property \p: /\p%s/
invalid Unicode Property \p: /\p/
true
", 0, 8);
        }

        /// <summary>
        /// A '[' followed by ':' in a class starts a POSIX bracket only if an unescaped ':]' comes before any unescaped ']'
        /// (fetch_token_in_cc), else a nested class: [[:alpha\:]], [[:alpha:foo]]. In a bracket a known name that ':]' does not
        /// follow is an error, as is ':]' after an unknown name of up to 20 characters; a longer one leaves the '[' a member of the
        /// class, with a warning (parse_posix_bracket). A warning given before the error is still given. Expected output is CRuby
        /// 4.0's.
        /// </summary>
        public void Regex_PosixBracketOpen1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
['[[:alpha\:]]', '[[:alpha:foo]0]', '[[:abcdefghijklmnopqrstu:]]+', '[[:alp:]]', '[[:alphax:]]', '[[:alpha', '[[:^digit:]x]'].each do |s|
  r = Regexp.new(s)
  puts ""#{s} #{%w(a : [ ] f 0 1 x).select { r.match?(_1) }.join}""
rescue RegexpError => e
  puts e.message
end
$VERBOSE = true
Regexp.new('[[:alpha:') rescue puts $!.message
", @"
character class has duplicated range: /[[:alpha\:]]/
[[:alpha\:]] a:
character class has duplicated range: /[[:alpha:foo]0]/
[[:alpha:foo]0] a:f0
character class has '[' without escape: /[[:abcdefghijklmnopqrstu:]]+/
character class has duplicated range: /[[:abcdefghijklmnopqrstu:]]+/
regular expression has ']' without escape: /[[:abcdefghijklmnopqrstu:]]+/
[[:abcdefghijklmnopqrstu:]]+ 
invalid POSIX bracket type: /[[:alp:]]/
invalid POSIX bracket type: /[[:alphax:]]/
premature end of char-class: /[[:alpha/
character class has duplicated range: /[[:^digit:]x]/
[[:^digit:]x] a:[]fx
character class has duplicated range: /[[:alpha:/
premature end of char-class: /[[:alpha:/
", 0, 7);
        }

        /// <summary>
        /// A look-behind's body may hold only what Onigmo can match backwards (check_type_tree: no look-ahead, atomic group,
        /// backreference, \z, \R, possessive quantifier; no capture in a negative one) and must have a fixed length
        /// (get_char_length_tree: alternatives of different lengths only at its top, a (?:...) group being its body). .NET takes
        /// any look-behind, so this is checked by itself. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LookBehindPattern1() {
            TestOutput(@"
['(?<=.*)', '(?<=a{1,3})', '(?<=a{2})', '(?<=a|bc)', '(?<=(?:a|bc))', '(?<=x(?:a|bc))', '(?<=(a|bc))', '(?<=(?i:a|bc))',
 '(?<=a(?=b))', '(?<=(?>a))', '(?<=a?+)', '(?<=a{2}?)', '(?<=a\z)', '(?<=\Aa\b)', '(?<=\R)', '(?<=(a)\1)', '(?<=\12)',
 '(?<!(a))', '(?<!(?:a))', '(?<=(?<n>ab)\g<n>)', '(?<=(?<n>a|bc)\g<n>)', '(?<=a(?<!b)c)', '(?<!a(?<=(b))c)', '(?<=(?#x)a|bc)',
 '(?<=\u{61 62}|c)'].each do |s|
  r = begin; Regexp.new(s); ""ok""; rescue RegexpError => e; e.message; end
  puts ""#{s} #{r}""
end
p ""BXC"".match?(/(?<=A|B.)C/), ""BC"" =~ /(?<!A|B.)C/
", @"
(?<=.*) invalid pattern in look-behind: /(?<=.*)/
(?<=a{1,3}) invalid pattern in look-behind: /(?<=a{1,3})/
(?<=a{2}) ok
(?<=a|bc) ok
(?<=(?:a|bc)) ok
(?<=x(?:a|bc)) invalid pattern in look-behind: /(?<=x(?:a|bc))/
(?<=(a|bc)) invalid pattern in look-behind: /(?<=(a|bc))/
(?<=(?i:a|bc)) invalid pattern in look-behind: /(?<=(?i:a|bc))/
(?<=a(?=b)) invalid pattern in look-behind: /(?<=a(?=b))/
(?<=(?>a)) invalid pattern in look-behind: /(?<=(?>a))/
(?<=a?+) invalid pattern in look-behind: /(?<=a?+)/
(?<=a{2}?) invalid pattern in look-behind: /(?<=a{2}?)/
(?<=a\z) invalid pattern in look-behind: /(?<=a\z)/
(?<=\Aa\b) ok
(?<=\R) invalid pattern in look-behind: /(?<=\R)/
(?<=(a)\1) invalid pattern in look-behind: /(?<=(a)\1)/
(?<=\12) ok
(?<!(a)) invalid pattern in look-behind: /(?<!(a))/
(?<!(?:a)) ok
(?<=(?<n>ab)\g<n>) ok
(?<=(?<n>a|bc)\g<n>) invalid pattern in look-behind: /(?<=(?<n>a|bc)\g<n>)/
(?<=a(?<!b)c) ok
(?<!a(?<=(b))c) invalid pattern in look-behind: /(?<!a(?<=(b))c)/
(?<=(?#x)a|bc) ok
(?<=\u{61 62}|c) ok
true
1
");
        }

        /// <summary>
        /// An interpolated regexp reports Onigmo's warnings about its pattern each time it is made (once with /o), as MRI's
        /// rb_reg_new_ary does through rb_reg_initialize, and those given before what is wrong with it when it is refused; $VERBOSE
        /// decides the verbose ones when it is made. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_InterpolatedWarnings1() {
            TestOutput(@"
def Warning.warn(m, **) = print(m.sub(/\A.*?warning: /, """"))
x = ""a""
r = nil
2.times { r = /#{x}**/ }
r = /#{x}**/o
r = /#{x}*#{x}**/
$VERBOSE = true
re = ""[[:alpha:""
(%r""#{re}"" rescue puts ""#{$!.class}: #{$!.message}"")
y = ""[aa]""
r = /#{y}/
$VERBOSE = false
r = /#{y}/
p r
", @"
regular expression has redundant nested repeat operator '*': /a**/
regular expression has redundant nested repeat operator '*': /a**/
regular expression has redundant nested repeat operator '*': /a**/
regular expression has redundant nested repeat operator '*': /a*a**/
character class has duplicated range: /[[:alpha:/
RegexpError: premature end of char-class: /[[:alpha:/
character class has duplicated range: /[aa]/
/[aa]/
", 0, 6);
        }

        /// <summary>
        /// An interpolated /.../o runs its interpolations once, as MRI's `once' instruction does, and a thread that reaches it while
        /// another is still running them waits for that one's regexp (CRuby's TestRegexp#test_once_multithread). An interpolation
        /// that raises leaves it to be tried again. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_OnceInterpolation1() {
            TestOutput(@"
require 'ruby4'
3.times { /#{p 1}/o }
def f(x) = /#{x}/o
p f(1), f(2)
2.times { begin; /#{raise ""x""}/o; rescue => e; p e; end }
eval(%q{2.times { /#{p 2}/o }})
m = Thread::Mutex.new
pr = proc { |i| /#{m.unlock; sleep 0.2; i}/o }
ary = []
n = 0
th1 = Thread.new { m.lock; ary << pr.call(n += 1) }
th2 = Thread.new { m.lock; ary << pr.call(n += 1) }
th1.join; th2.join
p ary
", @"
1
/1/
/1/
#<RuntimeError: x>
#<RuntimeError: x>
2
[/1/, /1/]
");
        }

        /// <summary>
        /// A fiber that switches away inside an interpolated /.../o does not keep another fiber of its thread from reaching
        /// the literal: that one builds it too, as MRI's vm_once_dispatch lets the running thread in again, and the last
        /// build to finish is the regexp. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_OnceInterpolationFiber1() {
            TestOutput(@"
require 'ruby4'
def once; /#{Fiber.yield}/o; end
f1 = Fiber.new { once }
f2 = Fiber.new { once }
f1.resume
f2.resume
p f2.resume(""b"")
p f1.resume(""a"")
p once
", @"
/b/
/a/
/a/
");
        }

        /// <summary>
        /// /#{x}/ starts from an empty literal fragment as /a#{x}/ starts from ""a"", and in a US-ASCII file an ASCII fragment of a
        /// regexp is BINARY (MRI's reg_fragment_setenc), so a byte escape interpolated alone fixes the regexp to BINARY there too
        /// (CRuby's TestM17N#test_regexp_ascii). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_SingleInterpolationUsAsciiSource1() {
            TestOutput(@"
$u = ""\u3042""
eval(<<'RUBY')
# coding: US-ASCII
s = '\xc2\xa1'
x = 'z'
[/#{s}/, /a#{s}/, /#{s}a/, /#{x}/, /#{$u}/, /#{s}/n].each { |r| p [r.encoding, r.fixed_encoding?] }
RUBY
s = '\xc2\xa1'
p [/#{s}/.encoding, /#{s}/.fixed_encoding?]
", @"
[#<Encoding:BINARY (ASCII-8BIT)>, true]
[#<Encoding:BINARY (ASCII-8BIT)>, true]
[#<Encoding:US-ASCII>, false]
[#<Encoding:US-ASCII>, false]
[#<Encoding:UTF-8>, true]
[#<Encoding:BINARY (ASCII-8BIT)>, true]
[#<Encoding:UTF-8>, true]
");
        }

        /// <summary>
        /// In extended mode Onigmo skips white space before it reads the next token, so a space is nothing: not an atom of a group's
        /// body ((?:a* )+ warns of its redundant nested '*' as (?:a*)+ does) and no end of the entity a quantifier after it applies to
        /// (a* * is a**, which .NET refused as a nested quantifier). Without /x the space is a character. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ExtendedWhitespace1() {
            TestOutput(@"
def Warning.warn(message, **) = puts(message.sub(/\A.*?warning: /, """"))
x = Regexp::EXTENDED
Regexp.new('(?:a* )+', x)
Regexp.new('(?:a* )+')
p ""aaab""[Regexp.new('a *', x)], ""abab""[Regexp.new('(?:ab) {2}', x)], ""aab""[Regexp.new('a * ? b', x)]
p ""aaa""[Regexp.new('a* *', x)], ""a b""[Regexp.new('a b')], ""ab""[Regexp.new('a\ b', x)]
", @"
regular expression has redundant nested repeat operator '*': /(?:a* )+/
regular expression has redundant nested repeat operator '*': /a * ? b/
""aaa""
""abab""
""aab""
regular expression has redundant nested repeat operator '*': /a* */
""aaa""
""a b""
nil
", 0, 3);
        }

        /// <summary>
        /// A \u{...} list in a group's body is as many atoms as the characters it names: (?:\u{61 62}*)+ is (?:ab*)+ and has no
        /// redundant nested repeat, while (?:\u{61}*)+ still does. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_UnicodeListAtoms1() {
            TestOutput(@"
def Warning.warn(message, **) = puts(message[/redundant nested repeat operator '.'/])
r = Regexp.new('(?:\u{61 62}*)+')
p r =~ ""abbab"", $~[0]
Regexp.new('(?:\u{61}*)+')
", @"
0
""abbab""
redundant nested repeat operator '*'
", 0, 1);
        }

        /// <summary>
        /// A \p or \P with no braces is a literal p (P) in Onigmo, with a verbose warning, even in an encoding without Unicode's
        /// property tables: it names no property, so it is not refused as an unknown one ({}). MRI's unescape_nonascii still counts it as
        /// a property, so the regexp keeps its source's encoding (fixed_encoding?). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_BracelessProperty1() {
            TestOutput(@"
def Warning.warn(message, **) = puts(message.sub(/\A.*?warning: /, """"))
['\p'.b, '\P'.b, '\p'.encode('US-ASCII'), '[\p]'.b, '\pL'.b, '\p{}'.b, '\p{L}'.b, '\p{Alpha}'.b].each do |s|
  r = (Regexp.new(s) rescue $!)
  p r.is_a?(Exception) ? r : [r, r.encoding, r.fixed_encoding?, r =~ ""xp"", r =~ ""xP""]
end
", @"
invalid Unicode Property \p: /\p/
[/\p/, #<Encoding:BINARY (ASCII-8BIT)>, true, 1, nil]
invalid Unicode Property \P: /\P/
[/\P/, #<Encoding:BINARY (ASCII-8BIT)>, true, nil, 1]
invalid Unicode Property \p: /\p/
[/\p/, #<Encoding:US-ASCII>, true, 1, nil]
invalid Unicode Property \p: /[\p]/
[/[\p]/, #<Encoding:BINARY (ASCII-8BIT)>, true, 1, nil]
invalid Unicode Property \p: /\pL/
[/\pL/, #<Encoding:BINARY (ASCII-8BIT)>, true, nil, nil]
#<RegexpError: invalid character property name {}: /\p{}/>
#<RegexpError: invalid character property name {L}: /\p{L}/>
[/\p{Alpha}/, #<Encoding:BINARY (ASCII-8BIT)>, true, 0, 0]
", 0, 5);
        }

        /// <summary>
        /// A (?#...) comment is no token (Onigmo skips it as it fetches the next one): (?:a*(?#note))+ warns about the nested
        /// repeat as (?:a*)+ does, and a quantifier after a comment applies to what came before it. Expected output is CRuby 4.0's
        /// (the pattern after the warning, where CRuby writes a comment as (?#), is left out).
        /// </summary>
        public void Regex_CommentNotAtom1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """").sub(/: \/.*\z/m, ""\n""))
%w[(?:a*(?#note))+ (?:a*(?#n)b)+ (?:(?#n)a*)+ a*(?#x)* a(?#x)*].each { |s| Regexp.new(s) }
p Regexp.new(""a(?#x)*"").match(""aaa"")[0], Regexp.new(""(?:a*(?#n))+"").match(""aa"")[0]
", @"
regular expression has redundant nested repeat operator '*'
regular expression has redundant nested repeat operator '*'
regular expression has redundant nested repeat operator '*'
regular expression has redundant nested repeat operator '*'
""aaa""
""aa""
", 0, 4);
        }

        /// <summary>
        /// Extended mode skips a space, \t, \n, \f and \r, as Onigmo does, but not \v, which stays a literal character.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ExtendedVerticalTab1() {
            TestOutput(@"
["" "", ""\t"", ""\n"", ""\v"", ""\f"", ""\r""].each { |c| r = Regexp.new(""a#{c}b"", Regexp::EXTENDED); p [c, r =~ ""ab"", r =~ ""a#{c}b""] }
p(/a b/x =~ ""a\vb"", /a[ ]b/x =~ ""a b"")
", @"
["" "", 0, nil]
[""\t"", 0, nil]
[""\n"", 0, nil]
[""\v"", nil, 0]
[""\f"", 0, nil]
[""\r"", 0, nil]
nil
0
");
        }

        /// <summary>
        /// A regexp literal whose pattern is all literal text is compiled with the file, as MRI's is: a character class
        /// left open, or a folded pattern that is not valid in its encoding, is a SyntaxError even where the literal is
        /// never reached (CRuby's TestSyntax#test_invalid_regexp, TestParse#test_invalid_character_regexp_error).
        /// </summary>
        public void Regex_StaticLiteralErrors1() {
            TestOutput(@"
def t(src)
  eval(""BEGIN{throw :tag, :ok}\n"" + src)
rescue SyntaxError => e
  e.message.lines.first.sub(/\A.*?:\d+: /, '')
end
puts catch(:tag) { t('/[/=~s') }
puts catch(:tag) { t('/a[/') }
puts catch(:tag) { t('/#{""\xcd""}/') }
p catch(:tag) { t('/[a]\]/') }
p catch(:tag) { t(""/caf\u00e9[/"") } == ""premature end of char-class: /caf\u00e9[/""
# in US-ASCII source a string with a byte above 0x7F is binary, and so is the regexp: no error
p eval((+'/[#{""\x80""}]/').force_encoding('US-ASCII')).encoding
p eval((+'/a#{""\xcd""}b/').force_encoding('US-ASCII')).source.bytes
# folded text is read in its own encoding: a UTF-8 string makes a UTF-8 regexp in EUC-JP source
p eval((+'/#{""\u3042""}/').force_encoding('EUC-JP')).encoding
p eval((+'/a#{""\u3042""}/').force_encoding('EUC-JP')).source == ""a\u3042""
", @"
premature end of char-class: /[/
premature end of char-class: /a[/
invalid multibyte character: /\xCD/
:ok
true
#<Encoding:BINARY (ASCII-8BIT)>
[97, 205, 98]
#<Encoding:UTF-8>
true
");
        }

        /// <summary>
        /// In extended mode a { that Onigmo does not read as an interval (a{ 2}, a{1, 2}) is a literal, and the white space
        /// skipped after it does not make one (a{2} for .NET); a {2} is still a repeat of a. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ExtendedLiteralBrace1() {
            TestOutput(@"
['a{ 2}', 'a {2}', 'a{2 }', 'a{1, 2}', 'a{ 1,2}', 'a{2}', 'a{,2}'].each do |s|
  r = Regexp.new(s, Regexp::EXTENDED)
  p [s, r =~ ""aa"", r =~ ""a{2}"", r =~ ""a{1,2}"", r =~ ""a{,2}""]
end
", @"
[""a{ 2}"", nil, 0, nil, nil]
[""a {2}"", 0, nil, nil, nil]
[""a{2 }"", nil, 0, nil, nil]
[""a{1, 2}"", nil, nil, 0, nil]
[""a{ 1,2}"", nil, nil, 0, nil]
[""a{2}"", 0, nil, nil, nil]
[""a{,2}"", 0, 0, 0, 0]
");
        }

        /// <summary>
        /// A look-behind's length counts a character that is white space only to Unicode (U+00A0, U+2003) in extended
        /// mode, which skips only a space, \t, \n, \f and \r. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LookBehindExtendedSpace1() {
            TestOutput(@"
def t(s, opt, str) = (Regexp.new(s, opt) =~ str rescue $!.class)
p t(""(?<=x(?:a| ))b"", Regexp::EXTENDED, ""x b""), t(""(?<=x )b"", Regexp::EXTENDED, ""x b"")
p t(""(?<=x(?:a| ))b"", Regexp::EXTENDED, ""xb""), t(""(?<=x (?:a| ))b"", Regexp::EXTENDED, ""x b""), t(""(?<=x \t\n)b"", Regexp::EXTENDED, ""xb"")
", @"
2
2
RegexpError
2
1
");
        }

        /// <summary>
        /// In a look-behind {n,n}? is a lazy interval that still takes n characters, while {n}? is the optional {n}:
        /// the first is allowed, the second has no fixed length. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LookBehindLazyInterval1() {
            TestOutput(@"
%w[a{2,2}? a{2}? a{2,}? a{,2}? a{0,0}? a{3,3} (?:ab){2,2}?].each do |s|
  p [s, (Regexp.new(""(?<=#{s})b"") =~ ""aaab"" rescue $!.message)]
end
", @"
[""a{2,2}?"", 3]
[""a{2}?"", ""invalid pattern in look-behind: /(?<=a{2}?)b/""]
[""a{2,}?"", ""invalid pattern in look-behind: /(?<=a{2,}?)b/""]
[""a{,2}?"", ""invalid pattern in look-behind: /(?<=a{,2}?)b/""]
[""a{0,0}?"", 3]
[""a{3,3}"", 3]
[""(?:ab){2,2}?"", nil]
");
        }

        /// <summary>
        /// A relative call in a look-behind (\g<-1>) is measured as the group it calls, counted back from the groups before
        /// it: (a+)(?<=\g<-1>) has no fixed length, (aa)(?<=\g<-1>) has. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LookBehindRelativeCall1() {
            TestOutput(@"
%w[(a+)(?<=\g<-1>) (aa)(?<=\g<-1>) (a+)(?<=\g<1>) (aa)(b+)(?<=\g<-2>) (aa)(b+)(?<=\g<-1>) (a+)(?<=(b)\g<-1>)].each do |s|
  p [s, (Regexp.new(s) =~ ""aab"" rescue $!.message)]
end
", @"
[""(a+)(?<=\\g<-1>)"", ""invalid pattern in look-behind: /(a+)(?<=\\g<-1>)/""]
[""(aa)(?<=\\g<-1>)"", 0]
[""(a+)(?<=\\g<1>)"", ""invalid pattern in look-behind: /(a+)(?<=\\g<1>)/""]
[""(aa)(b+)(?<=\\g<-2>)"", nil]
[""(aa)(b+)(?<=\\g<-1>)"", ""invalid pattern in look-behind: /(aa)(b+)(?<=\\g<-1>)/""]
[""(a+)(?<=(b)\\g<-1>)"", nil]
");
        }

        /// <summary>
        /// A pattern whose backreference names no group (a**\1) is an error after its warnings too: Regexp.new reports
        /// them before it raises, as MRI has by then. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_FailedPatternWarnings1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """").sub(/: \/.*\z/m, ""\n""))
['a**\1', '(a**)\1', 'a{2}*\2'].each do |s|
  begin
    p Regexp.new(s).source
  rescue RegexpError => e
    puts ""#{e.class}: #{e.message.sub(/: \/.*/, '')}""
  end
end
", @"
regular expression has redundant nested repeat operator '*'
RegexpError: invalid backref number/name
regular expression has redundant nested repeat operator '*'
""(a**)\\1""
RegexpError: invalid backref number/name
", 0, 2);
        }

        /// <summary>
        /// A pattern with a call or a level backreference is scanned twice, and when the first scan fails the warnings
        /// Onigmo gave before the error are still reported (a**\gx[). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_PrescanFailureWarnings1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """").sub(/: \/.*\z/m, ""\n""))
['a**\gx[', 'a**(?<=\g<1>', '(a)\g<1>*+'].each do |s|
  begin
    p Regexp.new(s).source
  rescue RegexpError => e
    puts ""#{e.class}: #{e.message.sub(/: \/.*/, '')}""
  end
end
", @"
regular expression has redundant nested repeat operator '*'
invalid subexp call
RegexpError: premature end of char-class
regular expression has redundant nested repeat operator '*'
RegexpError: end pattern with unmatched parenthesis
""(a)\\g<1>*+""
", 0, 3);
        }

        /// <summary>
        /// An interpolated regexp of literal text only (/a#{"b"}**/) is folded into one pattern that is warned about when
        /// the code is compiled, as /ab**/ is; one with a variable part when it is made. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_FoldedInterpolationWarnings1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """").sub(/: \/.*\z/m, ""\n""))
eval('p 1; r = /a#{""b""}**/; p r.source')
eval('p 2; p(/#{""b""}#{""c""}**/.source)')
eval('p 3; x = ""q""; p(/#{x}**/.source)')
eval('p 4; p(/a#{1}+*/.source)')
eval('p 5; def m = /m#{""x""}?*/; p 6')
", @"
regular expression has redundant nested repeat operator '*'
1
""ab**""
regular expression has redundant nested repeat operator '*'
2
""bc**""
3
regular expression has redundant nested repeat operator '*'
""q**""
4
nested repeat operator '+' and '*' was replaced with '*' in regular expression
""a1+*""
nested repeat operator '?' and '*' was replaced with '*' in regular expression
5
6
", 0, 5);
        }

        /// <summary>
        /// An extended-mode # comment is no token, as white space is not: (?:a*)#note\n+ warns about the nested repeat as
        /// (?:a*)+ does. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ExtendedCommentNotToken1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """").sub(/: \/.*\z/m, ""\n""))
[""(?:a*)#note\n+"", ""(?:a*) #c\n #d\n+"", ""a*#x\n*"", ""(?:a*)#n\nb+""].each { |s| Regexp.new(s, Regexp::EXTENDED) }
p Regexp.new(""a*#x\n*"", Regexp::EXTENDED).match(""aa"")[0]
", @"
regular expression has redundant nested repeat operator '*'
regular expression has redundant nested repeat operator '*'
regular expression has redundant nested repeat operator '*'
regular expression has redundant nested repeat operator '*'
""aa""
", 0, 4);
        }

        /// <summary>
        /// A quantifier after a \u{...} list in a look-behind repeats its last character only: \u{61 62}{2} is ab{2}, three
        /// characters, as long as abb. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LookBehindUnicodeList1() {
            TestOutput(@"
['(?<=(\u{61 62}{2}|abb))c', '(?<=\u{61 62}{2})c', '(?<=\u{61 62})c', '(?<=(\u{61 62 63}?|ab))c', '(?<=\u{61 62}*)c', '(?<=(\u{61 62}{2}|ab))c'].each do |s|
  p [s, (Regexp.new(s) =~ ""abbc"" rescue $!.message)]
end
", @"
[""(?<=(\\u{61 62}{2}|abb))c"", 3]
[""(?<=\\u{61 62}{2})c"", 3]
[""(?<=\\u{61 62})c"", nil]
[""(?<=(\\u{61 62 63}?|ab))c"", ""invalid pattern in look-behind: /(?<=(\\u{61 62 63}?|ab))c/""]
[""(?<=\\u{61 62}*)c"", ""invalid pattern in look-behind: /(?<=\\u{61 62}*)c/""]
[""(?<=(\\u{61 62}{2}|ab))c"", ""invalid pattern in look-behind: /(?<=(\\u{61 62}{2}|ab))c/""]
");
        }

        /// <summary>
        /// A numeric escape in a look-behind is read as the rest of the pattern reads it: \10 with fewer than ten groups
        /// before it is an octal escape (one character), though the pattern has ten; \1 to \9, and a number of a group before it, are
        /// backreferences, which a look-behind may not hold. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LookBehindNumericEscape1() {
            TestOutput(@"
['(?<=\10)(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)\g<1>', '(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)(?<=\10)', '(?<=\1)(a)', '(?<=\8)(a)(b)', '(?<=\08)x', '(a)(?<=\1)'].each do |s|
  p [s, (Regexp.new(s).source rescue $!.message)]
end
p((Regexp.new('(?<=\10)(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)\g<1>') =~ ""\babcdefghija"" rescue $!.class))
", @"
[""(?<=\\10)(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)\\g<1>"", ""(?<=\\10)(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)\\g<1>""]
[""(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)(?<=\\10)"", ""invalid pattern in look-behind: /(a)(b)(c)(d)(e)(f)(g)(h)(i)(j)(?<=\\10)/""]
[""(?<=\\1)(a)"", ""invalid pattern in look-behind: /(?<=\\1)(a)/""]
[""(?<=\\8)(a)(b)"", ""invalid pattern in look-behind: /(?<=\\8)(a)(b)/""]
[""(?<=\\08)x"", ""(?<=\\08)x""]
[""(a)(?<=\\1)"", ""invalid pattern in look-behind: /(a)(?<=\\1)/""]
1
");
        }

        /// <summary>
        /// A regexp made with warnings warns again where a match compiles it again for a string in another encoding, as MRI's
        /// rb_reg_prepare_re does: once per change of encoding (the compiled one takes the regexp's place), not for an ASCII-only string
        /// of a US-ASCII one, not for a fixed-encoding one; a dup warns only then. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_RecompileWarnings1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """"))
r = Regexp.new(""[^a]**"")
puts ""-- ascii""; ""abc"" =~ r
puts ""-- utf8""; ""é"" =~ r
puts ""-- utf8 again""; ""ü"".scan(r) {}
puts ""-- binary""; ""\xff"".b =~ r
puts ""-- utf8 after binary""; ""é"".match?(r)
puts ""-- latin1 ascii only""; ""abc"".dup.force_encoding(""ISO-8859-1"") =~ r
puts ""-- latin1""; ""\xe9"".dup.force_encoding(""ISO-8859-1"") =~ r
puts ""-- dup""; d = r.dup
puts ""-- dup match""; d =~ ""é""
puts ""-- no warnings""; Regexp.new(""[^a]*"") =~ ""é""
puts ""-- fixed""; Regexp.new(""d**"".encode(""UTF-8""), Regexp::FIXEDENCODING) =~ ""é""
", @"
regular expression has redundant nested repeat operator '*': /[^a]**/
-- ascii
-- utf8
regular expression has redundant nested repeat operator '*': /[^a]**/
-- utf8 again
-- binary
regular expression has redundant nested repeat operator '*': /[^a]**/
-- utf8 after binary
regular expression has redundant nested repeat operator '*': /[^a]**/
-- latin1 ascii only
regular expression has redundant nested repeat operator '*': /[^a]**/
-- latin1
-- dup
-- dup match
regular expression has redundant nested repeat operator '*': /[^a]**/
-- no warnings
-- fixed
regular expression has redundant nested repeat operator '*': /d**/
", 0, 7);
        }

        /// <summary>
        /// The errors of a backreference to no group, as Onigmo gives them: a name is resolved as \k reads it, against the groups
        /// named so far (\k<x>[ is "undefined name <x> reference", not the class's error that comes later); a number, and a condition's,
        /// against all the pattern's groups once it is read ("invalid backref number/name", not .NET's error); a relative one before the
        /// first group is "invalid backref number/name" too; and \k<0> shows the rest of the pattern after the name (Onigmo's
        /// fetch_name). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_BackreferenceErrors1() {
            TestOutput(@"
def Warning.warn(message, category: nil) = print(message.sub(/\A.*?warning: /, """").sub(/: \/.*\z/m, ""\n""))
['a**\k<x>[', '\k<x>[', 'a\k<x>', '\k<x>(', '(?<y>a)\k<x>[', '\k<x>\k<y>', '\k\'x\'[', '\k<x+0>(?<x>a)', '\k<x-0>(?<x>a)',
 '(?<x>a\k<x>)', '(?<x>a)\k<x+0>', '(?<x>a)|\k<x>', '(?<x>a)(?<x>b)\k<x>',
 '\k<1>[', '\k<1>', '(a)\k<2>', '\k<2>(a)(b)', '(?(<1>)a|b)', '(?(1)a|b)(a)',
 '\k<-1>(a)', '\g<-1>(a)', '(a)\g<-2>', '(?(<-1>)a|b)', '(?<x>a)\k<-1>',
 '\k<0>', '\k<0>xyz', '\k\'0\'', '(?(<0>)a)b', '(?(0)a|b)'].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
regular expression has redundant nested repeat operator '*'
[""a**\\k<x>["", ""RegexpError: undefined name <x> reference""]
[""\\k<x>["", ""RegexpError: undefined name <x> reference""]
[""a\\k<x>"", ""RegexpError: undefined name <x> reference""]
[""\\k<x>("", ""RegexpError: undefined name <x> reference""]
[""(?<y>a)\\k<x>["", ""RegexpError: undefined name <x> reference""]
[""\\k<x>\\k<y>"", ""RegexpError: undefined name <x> reference""]
[""\\k'x'["", ""RegexpError: undefined name <x> reference""]
[""\\k<x+0>(?<x>a)"", ""RegexpError: undefined name <x> reference""]
[""\\k<x-0>(?<x>a)"", ""RegexpError: undefined name <x> reference""]
[""(?<x>a\\k<x>)"", ""(?<x>a\\k<x>)""]
[""(?<x>a)\\k<x+0>"", ""(?<x>a)\\k<x+0>""]
[""(?<x>a)|\\k<x>"", ""(?<x>a)|\\k<x>""]
[""(?<x>a)(?<x>b)\\k<x>"", ""(?<x>a)(?<x>b)\\k<x>""]
[""\\k<1>["", ""RegexpError: premature end of char-class""]
[""\\k<1>"", ""RegexpError: invalid backref number/name""]
[""(a)\\k<2>"", ""RegexpError: invalid backref number/name""]
[""\\k<2>(a)(b)"", ""\\k<2>(a)(b)""]
[""(?(<1>)a|b)"", ""RegexpError: invalid backref number/name""]
[""(?(1)a|b)(a)"", ""(?(1)a|b)(a)""]
[""\\k<-1>(a)"", ""RegexpError: invalid backref number/name""]
[""\\g<-1>(a)"", ""RegexpError: invalid backref number/name""]
[""(a)\\g<-2>"", ""RegexpError: invalid backref number/name""]
[""(?(<-1>)a|b)"", ""RegexpError: invalid backref number/name""]
[""(?<x>a)\\k<-1>"", ""RegexpError: numbered backref/call is not allowed. (use name)""]
[""\\k<0>"", ""RegexpError: invalid group name <0>>""]
[""\\k<0>xyz"", ""RegexpError: invalid group name <0>xyz>""]
[""\\k'0'"", ""RegexpError: invalid group name <0'>""]
[""(?(<0>)a)b"", ""RegexpError: invalid group name <0>)a)b>""]
[""(?(0)a|b)"", ""RegexpError: invalid group name <0>""]
", 0, 1);
        }

        /// <summary>
        /// A warning shows the pattern as MRI's rb_reg_preprocess hands it to Onigmo: a \u escape as the character, or as \xHH when it
        /// is ASCII; a (?#...) comment outside a class as (?#), and an extended-mode # comment, its line end included, too ((?x) and (?-x)
        /// for the rest of their group, (?x:...) inside their own). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_WarningPreprocessedSource1() {
            TestOutput(@"
def Warning.warn(m, category: nil) = print(m.sub(/\A.*?warning: [^\/]*/, """"))
u = ""\\"" + ""u""
pats = [""#{u}{61}**"", ""#{u}{61 62}**"", ""#{u}0061**"", ""x#{u}0062**"", ""#{u}{e9}**"", ""#{u}00e9**"", ""#{u}{1F600}**"", ""\\x61**"", ""[#{u}{61}]**"", ""#{u}{zz}a**"",
  'a**(?#hi)', ""a**(?#x\\)y)b"", '[(?#x)]a**', '(?#a)(?:b*)+', 'a(?#unterminated**']
pats.each { |s| Regexp.new(s) rescue puts ""E #{$!.message}"" }
[""a** # c\nb"", ""a**  # c\n # d\n b #e"", ""[#x]a** #y"", ""a**\\# z"", ""(?:a** # c\n)b # d""].each { |s| Regexp.new(s, Regexp::EXTENDED) }
[""(?x) a** # c\nb"", ""a**(?x) # c\nb(?-x) # d"", ""(?x:a** # c\n)# d"", ""(?x)(?-x:a** # c\n)# d"", ""(?i)a** # c""].each { |s| Regexp.new(s) }
", @"
/\x61**/
/\x61\x62**/
/\x61**/
/x\x62**/
/é**/
/é**/
/😀**/
/\x61**/
/[\x61]**/
E invalid Unicode list: /\u{zz}a**/
/a**(?#)/
/a**(?#)b/
/[(?#x)]a**/
/(?#)(?:b*)+/
E end pattern in group: /a(?#unterminated**/
/a** (?#)b/
/a**  (?#) (?#) b (?#)/
/[#x]a** (?#)/
/a**\# z/
/(?:a** (?#))b (?#)/
/(?x) a** (?#)b/
/a**(?x) (?#)b(?-x) # d/
/(?x:a** (?#))# d/
/(?x)(?-x:a** # c\x0a)(?#)/
/(?i)a** # c/
", 0, 23);
        }

        /// <summary>
        /// A quantifier with nothing before it in its alternative is Onigmo's "target of repeat operator is not specified", not .NET's
        /// "Quantifier following nothing": at the start of the pattern or a group, after '|', after an option group like (?i) (whose
        /// rest is a new body) or a comment. An anchor, a look-around and an empty group can be repeated. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_RepeatTargetErrors1() {
            TestOutput(@"
[""***"", ""*"", ""+"", ""?"", ""{2}"", ""a|*"", ""x|{2,3}"", ""(*)"", ""(?:*)"", ""(|*)"", ""a(|+)"", ""(?=*)"", ""(?i)*"", ""(?i:*)"", ""(?i)+a"", ""a(?i)*"", ""(?i){2}"", ""(?\#c)*"", ""a(?\#c)*"", ""^*"", ""$+"", ""(?=a)*"", ""()*"", ""(?i:)*"", ""a{"", ""{"", ""{,}"", ""a**""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""***"", ""RegexpError: target of repeat operator is not specified""]
[""*"", ""RegexpError: target of repeat operator is not specified""]
[""+"", ""RegexpError: target of repeat operator is not specified""]
[""?"", ""RegexpError: target of repeat operator is not specified""]
[""{2}"", ""RegexpError: target of repeat operator is not specified""]
[""a|*"", ""RegexpError: target of repeat operator is not specified""]
[""x|{2,3}"", ""RegexpError: target of repeat operator is not specified""]
[""(*)"", ""RegexpError: target of repeat operator is not specified""]
[""(?:*)"", ""RegexpError: target of repeat operator is not specified""]
[""(|*)"", ""RegexpError: target of repeat operator is not specified""]
[""a(|+)"", ""RegexpError: target of repeat operator is not specified""]
[""(?=*)"", ""RegexpError: target of repeat operator is not specified""]
[""(?i)*"", ""RegexpError: target of repeat operator is not specified""]
[""(?i:*)"", ""RegexpError: target of repeat operator is not specified""]
[""(?i)+a"", ""RegexpError: target of repeat operator is not specified""]
[""a(?i)*"", ""RegexpError: target of repeat operator is not specified""]
[""(?i){2}"", ""RegexpError: target of repeat operator is not specified""]
[""(?#c)*"", ""RegexpError: target of repeat operator is not specified""]
[""a(?#c)*"", ""a(?#c)*""]
[""^*"", ""^*""]
[""$+"", ""$+""]
[""(?=a)*"", ""(?=a)*""]
[""()*"", ""()*""]
[""(?i:)*"", ""(?i:)*""]
[""a{"", ""a{""]
[""{"", ""{""]
[""{,}"", ""{,}""]
[""a**"", ""a**""]
", 0, 1);
        }

        /// <summary>
        /// A conditional group has two branches at most: (?(1)a|b|c) is "invalid conditional pattern" (not .NET's "Too many |"),
        /// once the pattern is read and its references checked. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ConditionalBranches1() {
            TestOutput(@"
[""(?(1)a|b|c)(a)"", ""(?(1)|||)(a)"", ""(?(1)a|b)(a)"", ""(?(1)a|b|c)"", ""(?(2)a|b|c)(a)"", ""(?(1)a|b|c)(a)["", ""(?(1))(a)"", ""(?(1)|)(a)""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""(?(1)a|b|c)(a)"", ""RegexpError: invalid conditional pattern""]
[""(?(1)|||)(a)"", ""RegexpError: invalid conditional pattern""]
[""(?(1)a|b)(a)"", ""(?(1)a|b)(a)""]
[""(?(1)a|b|c)"", ""RegexpError: invalid backref number/name""]
[""(?(2)a|b|c)(a)"", ""RegexpError: invalid backref number/name""]
[""(?(1)a|b|c)(a)["", ""RegexpError: premature end of char-class""]
[""(?(1))(a)"", ""(?(1))(a)""]
[""(?(1)|)(a)"", ""(?(1)|)(a)""]
");
        }

        /// <summary>
        /// A conditional group's name has to be a group read before it, as a \k<name> does: (?(<a>)b) is "undefined name <a>
        /// reference". Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ConditionalUndefinedName1() {
            TestOutput(@"
[""(?(<a>)b)"", ""(?<a>x)(?(<b>)y)"", ""(?(<x>)a|b|c)(?<x>y)"", ""(?<a>x)(?(<a>)y|z)"", ""(?<a>(?(<a>)y))""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""(?(<a>)b)"", ""RegexpError: undefined name <a> reference""]
[""(?<a>x)(?(<b>)y)"", ""RegexpError: undefined name <b> reference""]
[""(?(<x>)a|b|c)(?<x>y)"", ""RegexpError: undefined name <x> reference""]
[""(?<a>x)(?(<a>)y|z)"", ""(?<a>x)(?(<a>)y|z)""]
[""(?<a>(?(<a>)y))"", ""(?<a>(?(<a>)y))""]
");
        }

        /// <summary>
        /// A group name, a \k or \g reference or a condition the pattern ends in is reported as Onigmo's fetch_name reports it: the
        /// name as far as the pattern goes ("invalid group name <a>"), "group name is empty" for none, and its own messages for a condition
        /// cut off or not closed. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_UnterminatedNames1() {
            TestOutput(@"
[""(?<a"", ""(?<ab"", ""(?'ab"", ""(?<"", ""(?<>a)"", ""\\k<a"", ""\\k<ab"", ""\\k<"", ""\\k'a"", ""\\g<"", ""\\g<a"", ""\\g'a"", ""(?(<a"", ""(?(<"", ""(?('a"", ""(?<a>x)\\k<a"", ""(?(1"", ""(?("", ""(?(1"", ""(?(12"", ""(?(a"", ""(?(1a"", ""(?(<1>"", ""(?(<1>x)"", ""(?(<a>"", ""(?(1x)"", ""(?(<1)"", ""(?<a>.)(?(<a>x)""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""(?<a"", ""RegexpError: invalid group name <a>""]
[""(?<ab"", ""RegexpError: invalid group name <ab>""]
[""(?'ab"", ""RegexpError: invalid group name <ab>""]
[""(?<"", ""RegexpError: end pattern with unmatched parenthesis""]
[""(?<>a)"", ""RegexpError: group name is empty""]
[""\\k<a"", ""RegexpError: invalid group name <a>""]
[""\\k<ab"", ""RegexpError: invalid group name <ab>""]
[""\\k<"", ""RegexpError: group name is empty""]
[""\\k'a"", ""RegexpError: invalid group name <a>""]
[""\\g<"", ""RegexpError: group name is empty""]
[""\\g<a"", ""RegexpError: invalid group name <a>""]
[""\\g'a"", ""RegexpError: invalid group name <a>""]
[""(?(<a"", ""RegexpError: invalid group name <a>""]
[""(?(<"", ""RegexpError: group name is empty""]
[""(?('a"", ""RegexpError: invalid group name <a>""]
[""(?<a>x)\\k<a"", ""RegexpError: invalid group name <a>""]
[""(?(1"", ""RegexpError: invalid group name <1>""]
[""(?("", ""RegexpError: undefined group option""]
[""(?(1"", ""RegexpError: invalid group name <1>""]
[""(?(12"", ""RegexpError: invalid group name <12>""]
[""(?(a"", ""RegexpError: invalid conditional pattern""]
[""(?(1a"", ""RegexpError: invalid group name <1a>""]
[""(?(<1>"", ""RegexpError: undefined group option""]
[""(?(<1>x)"", ""RegexpError: undefined group option""]
[""(?(<a>"", ""RegexpError: undefined name <a> reference""]
[""(?(1x)"", ""RegexpError: invalid group name <1x)>""]
[""(?(<1)"", ""RegexpError: invalid group name <1)>""]
[""(?<a>.)(?(<a>x)"", ""RegexpError: undefined group option""]
");
        }

        /// <summary>
        /// \g<+n> calls the n-th group after it (\g<+1>(a) matches "aa"), and one the pattern does not have is "undefined group <n>
        /// reference"; -0 counts back nothing ("invalid group name <-0>", with the rest of the pattern for \k). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_RelativeCalls1() {
            TestOutput(@"
[""\\g<+1>(a)"", ""(a)\\g<+1>(b)"", ""(a)\\g<+1>"", ""\\g<+2>(a)"", ""(a)\\g<-0>"", ""\\k<-0>(a)"", ""\\k<-00>x"", ""(?(<-0>)a|b)(a)"", ""(a)\\g<-1>"", ""\\g<-1>(a)""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""\\g<+1>(a)"", ""\\g<+1>(a)""]
[""(a)\\g<+1>(b)"", ""(a)\\g<+1>(b)""]
[""(a)\\g<+1>"", ""RegexpError: undefined group <1> reference""]
[""\\g<+2>(a)"", ""RegexpError: undefined group <2> reference""]
[""(a)\\g<-0>"", ""RegexpError: invalid group name <-0>""]
[""\\k<-0>(a)"", ""RegexpError: invalid group name <-0>(a)>""]
[""\\k<-00>x"", ""RegexpError: invalid group name <-00>x>""]
[""(?(<-0>)a|b)(a)"", ""RegexpError: invalid group name <-0>)a|b)(a)>""]
[""(a)\\g<-1>"", ""(a)\\g<-1>""]
[""\\g<-1>(a)"", ""RegexpError: invalid backref number/name""]
");
        }

        /// <summary>
        /// A character class mode (a, d, u) is set, never turned off: (?-a) and (?d-u) are "undefined group option". Expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void Regex_OptionsOff1() {
            TestOutput(@"
[""(?d-u)"", ""(?u-u)"", ""(?a-u)"", ""(?-d)"", ""(?-a)"", ""(?i-d)"", ""(?i-m)"", ""(?-i)a"", ""(?a)"", ""(?d)"", ""(?u:x)"", ""(?-a:x)""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""(?d-u)"", ""RegexpError: undefined group option""]
[""(?u-u)"", ""RegexpError: undefined group option""]
[""(?a-u)"", ""RegexpError: undefined group option""]
[""(?-d)"", ""RegexpError: undefined group option""]
[""(?-a)"", ""RegexpError: undefined group option""]
[""(?i-d)"", ""RegexpError: undefined group option""]
[""(?i-m)"", ""(?i-m)""]
[""(?-i)a"", ""(?-i)a""]
[""(?a)"", ""(?a)""]
[""(?d)"", ""(?d)""]
[""(?u:x)"", ""(?u:x)""]
[""(?-a:x)"", ""RegexpError: undefined group option""]
");
        }

        /// <summary>
        /// A class the pattern ends in after && ([a&&) is "premature end of char-class". Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ClassIntersectionEnd1() {
            TestOutput(@"
[""[a&&"", ""[a&&b"", ""[&&"", ""[a&&b]"", ""[&&a]"", ""[a&&&&b]"", ""[a-z&&]""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""[a&&"", ""RegexpError: premature end of char-class""]
[""[a&&b"", ""RegexpError: premature end of char-class""]
[""[&&"", ""RegexpError: premature end of char-class""]
[""[a&&b]"", ""[a&&b]""]
[""[&&a]"", ""[&&a]""]
[""[a&&&&b]"", ""[a&&&&b]""]
[""[a-z&&]"", ""[a-z&&]""]
");
        }

        /// <summary>
        /// A \p{ the pattern ends in reports the name as Onigmo does, one character short (\p{Alpha: "{Alph}"). Expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void Regex_UnterminatedProperty1() {
            TestOutput(@"
[""\\p{Alpha"", ""\\p{Al"", ""\\p{"", ""\\p{^Alpha"", ""\\P{Alpha"", ""\\p{A"", ""\\p{Alpha}"", ""\\p{Foo}""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""\\p{Alpha"", ""RegexpError: invalid character property name {Alph}""]
[""\\p{Al"", ""RegexpError: invalid character property name {A}""]
[""\\p{"", ""RegexpError: invalid character property name {}""]
[""\\p{^Alpha"", ""RegexpError: invalid character property name {Alph}""]
[""\\P{Alpha"", ""RegexpError: invalid character property name {Alph}""]
[""\\p{A"", ""RegexpError: invalid character property name {}""]
[""\\p{Alpha}"", ""\\p{Alpha}""]
[""\\p{Foo}"", ""RegexpError: invalid character property name {Foo}""]
");
        }

        /// <summary>
        /// A \k<name+n> whose level is no number (\k<a+x>, \k<a+>) is "invalid group name" with the rest of the pattern after the
        /// name, as Onigmo's fetch_name shows it, before the name is looked up. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_InvalidLevelName1() {
            TestOutput(@"
[""\\k<a+x>(?<a>)"", ""(?<a>.)\\k<a-1x>"", ""(?<a>.)\\k<a-x>"", ""\\k<a+>"", ""(?<a>.)\\k<a+0>"", ""(?<a>.)\\k<a-1>""].each do |s|
  p [s, (Regexp.new(s).source rescue ""#{$!.class}: #{$!.message.sub(/: \/.*/m, '')}"")]
end
", @"
[""\\k<a+x>(?<a>)"", ""RegexpError: invalid group name <a+x>(?<a>)>""]
[""(?<a>.)\\k<a-1x>"", ""RegexpError: invalid group name <a-1x>>""]
[""(?<a>.)\\k<a-x>"", ""RegexpError: invalid group name <a-x>>""]
[""\\k<a+>"", ""RegexpError: invalid group name <a+>>""]
[""(?<a>.)\\k<a+0>"", ""(?<a>.)\\k<a+0>""]
[""(?<a>.)\\k<a-1>"", ""(?<a>.)\\k<a-1>""]
");
        }

        /// <summary>
        /// A backreference with a level to a group number (\k<1+0>, \k<-1+0>) resolves the number as one without a level does;
        /// only a name (\k<y+0>) has to be defined. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_NumberedLevelReference1() {
            TestOutput(@"
[""(a)\\k<1+0>"", ""(a)\\k<1-0>"", ""(a)(b)\\k<-1+0>"", ""(?<x>a)\\k<x+0>"", ""(a)\\k<y+0>"", ""(?<x>a)\\k<1+0>""].each do |s|
  p((Regexp.new(s).match(""aabb"") rescue $!))
end
", @"
#<MatchData ""aa"" 1:""a"">
#<MatchData ""aa"" 1:""a"">
#<MatchData ""abb"" 1:""a"" 2:""b"">
#<MatchData ""aa"" x:""a"">
#<RegexpError: undefined name <y> reference: /(a)\k<y+0>/>
#<RegexpError: numbered backref/call is not allowed. (use name): /(?<x>a)\k<1+0>/>
");
        }

        /// <summary>
        /// {} and {,} carry no count, so Onigmo reads their '{' as a literal character: a quantifier after them applies to the '}'
        /// ({}* is '{' and '}*'), and it has a target even at the start of the pattern or of an alternative. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_EmptyBraces1() {
            TestOutput(@"
[""{}*"", ""{,}+"", ""x|{}*"", ""({}*)"", ""a{}*"", ""{}?"", ""*""].each do |s|
  p((Regexp.new(s).match(""a{}}{,}}"") rescue $!))
end
", @"
#<MatchData ""{}}"">
#<MatchData ""{,}}"">
#<MatchData ""{}}"">
#<MatchData ""{}}"" 1:""{}}"">
#<MatchData ""a{}}"">
#<MatchData ""{}"">
#<RegexpError: target of repeat operator is not specified: /*/>
");
        }

        /// <summary>
        /// A warning shows an extended-mode comment as (?#) only where extended mode is on: (?x) and (?-x) switch it for the rest of
        /// the pattern, past the end of their group too, and (?x:...) and (?-x:...) inside their own. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_InlineOptionScope1() {
            TestOutput(@"
def Warning.warn(m, category: nil) = print(m.sub(/\A.*?warning: [^\/]*/, """"))
[""(a**(?-x)b#c)d"", ""x(a**(?-x)b)d#e"", ""x(a**(?-x)b#c)d #e\nf"", ""a**((?-x)a)(?x)b#c"", ""a**(?-x:b(?x)c)#d"", ""x(?-x:a**b#c)d#e""].each { |s| Regexp.new(s, Regexp::EXTENDED) }
Regexp.new(""a**(?-x)b#c(?x)d#e"")
", @"
/(a**(?-x)b#c)d/
/x(a**(?-x)b)d#e/
/x(a**(?-x)b#c)d #e\x0af/
/a**((?-x)a)(?x)b(?#)/
/a**(?-x:b(?x)c)(?#)/
/x(?-x:a**b#c)d(?#)/
/a**(?-x)b#c(?x)d(?#)/
", 0, 7);
        }

        /// <summary>
        /// A ']' straight after '[' is a member of the class only when another ']' closes it, and under /x a ']' in a comment does
        /// not: [ ]#] (without the space) is an empty char-class there, and [ ]#\n] is not. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LeadingBracketComment1() {
            TestOutput(@"
def Warning.warn(m, category: nil) = print(m.sub(/\A.*?warning: /, """"))
[""[]#]"", ""[]a]"", ""[]#\n]"", ""[]a#]"", ""[]\\#]"", ""[]#]]"", ""([]#)])"", ""[]]"", ""[]\\]]""].each do |s|
  p((Regexp.new(s, Regexp::EXTENDED).match(""]#a"") rescue $!))
end
p Regexp.new(""[]#]"").match(""#"")
", @"
#<RegexpError: empty char-class: /[]#]/x>
character class has ']' without escape: /[]a]/
#<MatchData ""]"">
character class has ']' without escape: /[](?#)]/
#<MatchData ""]"">
#<RegexpError: empty char-class: /[]a#]/x>
character class has ']' without escape: /[]\#]/
#<MatchData ""]"">
#<RegexpError: empty char-class: /[]#]]/x>
#<RegexpError: empty char-class: /([]#)])/x>
character class has ']' without escape: /[]]/
#<MatchData ""]"">
character class has ']' without escape: /[]\]]/
character class has duplicated range: /[]\]]/
#<MatchData ""]"">
character class has ']' without escape: /[]#]/
#<MatchData ""#"">
", 0, 7);
        }

        /// <summary>
        /// A backreference with a level to a group the pattern does not have (\k<2+0> with one group) is "invalid backref
        /// number/name" once the pattern is read, as \k<2> is; one to a later group (\k<1+0>(a)) is valid. A number past INT_MAX
        /// is "too big number" (onig_scan_unsigned_number), not one that wrapped round to a group. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LevelReferenceBounds1() {
            TestOutput(@"
['(a)\k<2+0>', '(a)\k<2-1>', '\k<1+0>(a)', '(a)\k<1+0>', '(a)(b)\k<2+0>', '(a)\k<-2+0>',
 '(a)\k<4294967297+0>', '(a)\k<2147483648>', '(a)\g<2147483648>', '(a)\k<2147483647>'].each do |s|
  p((Regexp.new(s).match(""aabb"") rescue $!))
end
", @"
#<RegexpError: invalid backref number/name: /(a)\k<2+0>/>
#<RegexpError: invalid backref number/name: /(a)\k<2-1>/>
nil
#<MatchData ""aa"" 1:""a"">
#<MatchData ""abb"" 1:""a"" 2:""b"">
#<RegexpError: invalid backref number/name: /(a)\k<-2+0>/>
#<RegexpError: too big number: /(a)\k<4294967297+0>/>
#<RegexpError: too big number: /(a)\k<2147483648>/>
#<RegexpError: too big number: /(a)\g<2147483648>/>
#<RegexpError: invalid backref number/name: /(a)\k<2147483647>/>
");
        }

        /// <summary>
        /// An eval of the same text from the same place warns about a regexp literal as $VERBOSE says each time. The eval tree cache
        /// (EvalAstCache) kept the tree parsed without $VERBOSE, which had reported nothing because the warnings only $VERBOSE shows
        /// were not looked for; the same eval under $VERBOSE = true got that tree and no warning. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_EvalVerboseWarnings1() {
            TestOutput(@"
def Warning.warn(m, **) = puts(m.sub(/\A.*?warning: /, """"))
def ev = eval('/[aa]/')
[false, true, nil, true, true, false].each { |v| $VERBOSE = v; puts ""verbose=#{v.inspect}""; ev }
def ev2(code) = eval(code, nil, ""f.rb"", 1)
[false, true].each { |v| $VERBOSE = v; ev2('/[aa]/'); ev2('x = 1 if true') }
puts :end
", @"
verbose=false
verbose=true
character class has duplicated range: /[aa]/
verbose=nil
verbose=true
character class has duplicated range: /[aa]/
verbose=true
character class has duplicated range: /[aa]/
verbose=false
character class has duplicated range: /[aa]/
end
", 0, 4);
        }

        /// <summary>
        /// MatchData#match and Enumerable#min_by/max_by take an index or a count from any object, as MRI's C does: the type tests ask
        /// the classes (a BasicObject has no #is_a? or #nil?, and an object's own ones are not consulted), and an implicit #to_int is
        /// called whatever its visibility. Expected output is CRuby 4.0's.
        /// </summary>
        public void MatchData_MatchIndexAnyObject1() {
            TestOutput(@"
require 'ruby4'
md = /(a)(b)/.match(""ab"")
class B < BasicObject; def to_int = 1; end
o = Object.new; def o.to_int = 2; o.singleton_class.send(:private, :to_int)
n = Object.new; def n.is_a?(*) = raise(""is_a? called""); def n.to_int = 1
s = Object.new; def s.nil? = true; def s.to_int = 1
p md.match(B.new), md.match(o), md[o], md.match(n), md.match(s)
p((md.match(nil) rescue $!), (md.match(:x) rescue $!), (md.match(Object.new) rescue $!))
p [3, 1, 2].each.min_by(o) { _1 }, [3, 1, 2].each.max_by(o) { _1 }, [3, 1, 2].each.min_by(B.new) { _1 }, [3, 1, 2].each.max_by(s) { _1 }
p [3, 1, 2].min(o), [3, 1, 2].max(o)
", @"
""a""
""b""
""b""
""a""
""a""
#<TypeError: no implicit conversion from nil to integer>
#<IndexError: undefined group name reference: x>
#<TypeError: no implicit conversion of Object into Integer>
[1, 2]
[3, 2]
[1]
[3]
[1, 2]
[3, 2]
");
        }

        /// <summary>
        /// Enumerable#zip visits each of its arguments whatever Integer#+ does: the prelude's loop counts with Integer#succ, so an
        /// Integer#+ redefined to skip one still has the argument that does not respond to #each refused. Expected output is CRuby 4.0's.
        /// </summary>
        public void Enumerable_ZipSuccIndex1() {
            TestOutput(@"
require 'ruby4'
class Integer
  alias plus_before_test +
  def +(o) = (self == 0 && o == 1) ? 2 : plus_before_test(o)
end
p(({}.zip([], Object.new) rescue $!))
p [1].zip([2], [3])
", @"
#<TypeError: wrong argument type Object (must respond to :each)>
[[1, 2, 3]]
");
        }

        /// <summary>
        /// Enumerator#with_index takes its offset from any object, as MRI's C does: the type tests ask the classes (a BasicObject has
        /// no #nil? or #is_a?, and an object's own #nil? is not consulted), a private #to_int converts it, and the errors name the class
        /// through Kernel#class ("no implicit conversion of BasicObject into Integer", "(Object#to_int gives String)"), as
        /// MatchData#match's do. Expected output is CRuby 4.0's.
        /// </summary>
        public void Enumerator_WithIndexAnyOffset1() {
            TestOutput(@"
require 'ruby4'
class B < BasicObject; def to_int = 1; end
pv = Object.new; def pv.to_int = 2; pv.singleton_class.send(:private, :to_int)
bad = Object.new; def bad.to_int = ""x""
n = Object.new; def n.nil? = true; def n.to_int = 3
[B.new, BasicObject.new, pv, bad, n, Object.new, nil, 5, 1.5].each do |o|
  e = [10, 20].each.with_index(o)
  r = (e.to_a rescue $!)
  r2 = ([10, 20].each.with_index(o) { } rescue $!)
  p [e.class, r, r2.is_a?(Exception) ? r2 : :ok]
end
p((/a/.match(""a"").match(BasicObject.new) rescue $!))
", @"
[Enumerator, [[10, 1], [20, 2]], :ok]
[Enumerator, #<TypeError: no implicit conversion of BasicObject into Integer>, #<TypeError: no implicit conversion of BasicObject into Integer>]
[Enumerator, [[10, 2], [20, 3]], :ok]
[Enumerator, #<TypeError: can't convert Object to Integer (Object#to_int gives String)>, #<TypeError: can't convert Object to Integer (Object#to_int gives String)>]
[Enumerator, [[10, 3], [20, 4]], :ok]
[Enumerator, #<TypeError: no implicit conversion of Object into Integer>, #<TypeError: no implicit conversion of Object into Integer>]
[Enumerator, [[10, 0], [20, 1]], :ok]
[Enumerator, [[10, 5], [20, 6]], :ok]
[Enumerator, [[10, 1], [20, 2]], :ok]
#<TypeError: no implicit conversion of BasicObject into Integer>
");
        }

        /// <summary>
        /// White space Onigmo keeps under /x (\v, U+0085, U+00A0, U+3000, U+2028) is a character, in a class and under a
        /// quantifier, on every .NET: which of them IgnorePatternWhitespace drops differs between .NET 10 and .NET 11.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ExtendedOnigmoKeepsSpace1() {
            TestOutput(@"
[""\v"", ""\u0085"", ""\u00a0"", ""\u3000"", ""\u2028""].each do |w|
  r = Regexp.new(""a#{w}b"", Regexp::EXTENDED)
  p [w.ord, r =~ ""ab"", r =~ ""a#{w}b"", Regexp.new(""a#{w}*b"", Regexp::EXTENDED) =~ ""a#{w}#{w}b"", Regexp.new(""[#{w}]"", Regexp::EXTENDED) =~ w]
end
p(/a\vb/x =~ ""a\vb"", /(?i)a\v/x =~ ""A\v"")
", @"
[11, nil, 0, 0, 0]
[133, nil, 0, 0, 0]
[160, nil, 0, 0, 0]
[12288, nil, 0, 0, 0]
[8232, nil, 0, 0, 0]
0
0
");
        }

        /// <summary>
        /// An absent expression whose body has white space Onigmo keeps under /x (written to .NET as \uXXXX) is still a
        /// fixed-length literal, so a match that starts after its first character finds it. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ExtendedSpaceAbsent1() {
            TestOutput(@"
p Regexp.new(""(?~a\v)"", Regexp::EXTENDED).match(""a\v"", 1)[0].ord
p Regexp.new(""(?~a\u00a0)"", Regexp::EXTENDED).match(""a\u00a0"", 1)[0].ord
p Regexp.new(""(?~ab)"", Regexp::EXTENDED).match(""ab"", 1)[0]
", @"
11
160
""b""
");
        }

        /// <summary>
        /// In extended mode Onigmo skips a space, \t, \n, \f and \r, but not a vertical tab, which stays a character a quantifier
        /// applies to (Regex_ExtendedWhitespace1 skipped all of \t-\r). Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_ExtendedVerticalTab2() {
            TestOutput(@"
p ["" "", ""\t"", ""\n"", ""\v"", ""\f"", ""\r""].map { |w| [Regexp.new(""a#{w}b"", Regexp::EXTENDED) =~ ""ab"", Regexp.new(""a#{w}b"", Regexp::EXTENDED) =~ ""a#{w}b""] }
p Regexp.new(""a\v*b"", Regexp::EXTENDED) =~ ""a\v\vb"", Regexp.new(""(?:a\v)+"", Regexp::EXTENDED).match(""a\va\v"")[0].size
", @"
[[0, nil], [0, nil], [0, nil], [nil, 0], [0, nil], [0, nil]]
0
4
");
        }

        /// <summary>
        /// String#scrub and #scrub! refuse a replacement given with a block whatever the replacement is: the class is asked, not the
        /// replacement, so a BasicObject is refused with ArgumentError (not a NoMethodError for nil?) and an object whose own #nil? says
        /// true is refused too; nil with a block is the block form. Expected output is CRuby 4.0's.
        /// </summary>
        public void String_ScrubReplacementAnyObject1() {
            TestOutput(@"
require 'ruby4'
n = Object.new; def n.nil? = true
p((""ok"".scrub!(BasicObject.new) { ""?"" } rescue $!))
p((""ok"".scrub!(n) { ""?"" } rescue $!))
p (+""ok"").scrub!(nil) { ""?"" }, (+""a\xFFb"").scrub!(nil) { ""?"" }, (+""a\xFFb"").scrub!(""*"")
p((""ok"".scrub(BasicObject.new) { ""?"" } rescue $!), (""ok"".scrub(n) { ""?"" } rescue $!))
", @"
#<ArgumentError: both of block and replacement given>
#<ArgumentError: both of block and replacement given>
""ok""
""a?b""
""a*b""
#<ArgumentError: both of block and replacement given>
#<ArgumentError: both of block and replacement given>
");
        }

        /// <summary>
        /// Regexp.linear_time? answers as MRI's onig_check_linear_time does: a capture group inside a look-ahead or an
        /// atomic group, a subexpression call, a conditional and the absent operator are not linear, besides back
        /// references; a capture inside a look-behind is (CRuby's TestRegexp#test_linear_time_p). Expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void Regex_LinearTime1() {
            TestOutput(@"
p %w[a (a)\1 (?=(a)) (?!(a)) (?=a) (?<=(a)) (?>(a)) (?~a) (?<x>a)\g<x> (?=(?:a)) (a)(?(1)a|b) (?=(?<x>a)) [(]a (?=[(]a) (?=\(a) (?>a(?:b))(c)].map { |s| Regexp.linear_time?(s) }
p Regexp.linear_time?(/(?=(a))/), Regexp.linear_time?(/(?<=(a))/)
p %w[(a)*+ (a)?+ (a)++ (?:(a))*+ (?:(a)b)?+ (?<x>a)*+ (a)*+? (a)*? (a){2}+ (?:a|b)++ (?:a)*+(b) a*+].map { |s| Regexp.linear_time?(s) }
Regexp.linear_time?(Regexp.allocate) rescue p $!
", @"
[true, false, false, false, true, true, false, false, false, true, false, false, true, true, true, true]
false
true
[false, false, false, false, false, false, false, true, true, true, true, true]
#<TypeError: uninitialized Regexp>
");
        }

        /// <summary>
        /// \X follows more of UAX #29, as Onigmo's: ZWJ extends any character (GB9) but joins the next one only after an
        /// extended pictographic one (GB11), a control character takes no extending marks (GB4, GB5), and a prepended
        /// concatenation mark joins what follows it (GB9b) (CRuby's TestRegexp#test_cclass_X). Expected output is CRuby
        /// 4.0's.
        /// </summary>
        public void Regex_GraphemeCluster2() {
            TestOutput(@"
[""\u{20 200d}"", ""\u{600 600}"", ""\u{600 20}"", ""\u{261d 1F3FB}"", ""\u{20 324}"", ""\u{a 324}"", ""\u{d 324}"",
 ""\u{1F477 1F3FF 200D 2640 FE0F}"", ""\u{1F468 200D 1F393}"", ""\u{1f469 200d 2764 fe0f 200d 1f469}"", ""a\u{200d}b"",
 ""\u{1F1EF 1F1F5 1F1FA}"", ""\u0600\n"", ""\r\n\u0301""].each { |s| p s.scan(/\X/).map(&:dump) }
p [""\u{1F600 200D}"", ""\u{1F600 200D 1F3FB}"", ""\u{1F600 200D 301 1F600}"", ""\u{1F600 301 200D 1F600}"", ""\u{AD 301}"", ""\u{200B 301}"",
   ""\u{FEFF 301}"", ""\u{202A 301}"", ""\u{600 AD}"", ""\u{600 200B}"", ""a\u{200D 200D}""].map { |s| s.scan(/\X/).size }
", @"
[""\"" \\u200D\""""]
[""\""\\u0600\\u0600\""""]
[""\""\\u0600 \""""]
[""\""\\u261D\\u{1F3FB}\""""]
[""\"" \\u0324\""""]
[""\""\\n\"""", ""\""\\u0324\""""]
[""\""\\r\"""", ""\""\\u0324\""""]
[""\""\\u{1F477}\\u{1F3FF}\\u200D\\u2640\\uFE0F\""""]
[""\""\\u{1F468}\\u200D\\u{1F393}\""""]
[""\""\\u{1F469}\\u200D\\u2764\\uFE0F\\u200D\\u{1F469}\""""]
[""\""a\\u200D\"""", ""\""b\""""]
[""\""\\u{1F1EF}\\u{1F1F5}\"""", ""\""\\u{1F1FA}\""""]
[""\""\\u0600\"""", ""\""\\n\""""]
[""\""\\r\\n\"""", ""\""\\u0301\""""]
[1, 1, 2, 1, 2, 2, 2, 2, 2, 2, 1]
");
        }

        /// <summary>
        /// Regexp.linear_time? reads the pattern as Onigmo does: \g without a '<' or a quote is the letter, a plain group
        /// does not capture in a pattern with named groups, and under the x option (given to the literal, to linear_time?
        /// with a String, or inline) a '#' starts a comment to the end of the line. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_LinearTime2() {
            TestOutput(@"
p ['\g', '(a)\g<1>', ""(a)\\g'1'"", '(?<n>a)(?=(b))', '(?<n>a)(?=(?<m>b))', '(?<n>a)(?>(b))', '(?<n>a)(b)*+'].map { |s| Regexp.linear_time?(s) }
p Regexp.linear_time?(/a # (?=(b))
/x), Regexp.linear_time?(/(?x)a # (?=(b))
/), Regexp.linear_time?(/(?x:a # (?=(b))
)/), Regexp.linear_time?(/(?x-x)a # (?=(b))
/), Regexp.linear_time?(/a # (?=(b))
(?=(c))/x), Regexp.linear_time?(/a [#] (?=(b))/x)
p Regexp.linear_time?(""a # (?=(b))\n"", Regexp::EXTENDED), Regexp.linear_time?(""a # (?=(b))\n"", ""x""), Regexp.linear_time?(""a # (?=(b))\n"")
Regexp.linear_time?(""a"", ""q"") rescue p $!
", @"
[true, false, false, true, false, true, true]
true
true
true
false
false
false
true
true
false
#<ArgumentError: unknown regexp option: q>
");
        }

        /// <summary>
        /// \X: prepended concatenation marks go with a regional indicator pair after them (GB9b, GB12), a flag takes
        /// extending marks, and an extended pictographic character joins the next one through one ZWJ (GB11), so that a
        /// second ZWJ ends the cluster. Expected output is CRuby 4.0's.
        /// </summary>
        public void Regex_GraphemeCluster3() {
            TestOutput(@"
[[0x600, 0x1F1FA, 0x1F1F8], [0x600, 0x1F1FA, 0x1F1F8, 0x1F1FA], [0x1F1FA, 0x1F1F8, 0x301], [0x1F600, 0x200D, 0x200D, 0x1F600],
 [0x1F600, 0x200D, 0x200D], [0x1F600, 0x301, 0x200D, 0x1F600, 0x200D, 0x1F600], [0x600, 0x1F600, 0x200D, 0x1F600], [0x600, 0x1F1FA]].each do |cps|
  p cps.pack(""U*"").scan(/\X/).map { |c| c.codepoints.map { |q| q.to_s(16) }.join("" "") }
end
", @"
[""600 1f1fa 1f1f8""]
[""600 1f1fa 1f1f8"", ""1f1fa""]
[""1f1fa 1f1f8 301""]
[""1f600 200d 200d"", ""1f600""]
[""1f600 200d 200d""]
[""1f600 301 200d 1f600 200d 1f600""]
[""600 1f600 200d 1f600""]
[""600 1f1fa""]
");
        }
    }
}


