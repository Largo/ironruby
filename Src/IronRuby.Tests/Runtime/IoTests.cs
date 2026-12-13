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
using System.Collections.Generic;
using IronRuby.Runtime;
using Microsoft.Scripting;
using System.IO;
using Microsoft.Scripting.Utils;

namespace IronRuby.Tests {
    public partial class Tests {
        public void File1() {
            TestOutput(@"
stdout = IO.open(1, 'w', &nil) 
stdout.puts('hello')
", @"
hello
");
        }

        /// <summary>
        /// IO.popen(cmd, "r+") moves bytes: ones that are not valid UTF-8 used to be decoded by the
        /// pipe writer's encoding (and raise), and #getbyte returned a decoded character.
        /// </summary>
        public void IO_PopenDuplexBytes1() {
            if (OperatingSystem.IsWindows()) {
                return;
            }

            TestOutput(@"
IO.popen('cat', 'r+b') do |io|
  io.write(""\xff\x00\x80\xC3\xA9"".force_encoding(""BINARY""))
  io.close_write
  p io.read.bytes
end
IO.popen('cat', 'r+') do |io|
  io.write(""hé!"")
  io.close_write
  p io.getc, io.getbyte, io.getbyte
end
", @"
[255, 0, 128, 195, 169]
""h""
195
169
");
        }

        /// <summary>
        /// IO.pipe, IO.popen, backquotes and spawn on pipe(2) and F_SETFD instead of pipe2(2), the path
        /// macOS takes, whose libc has no pipe2: all four raised EntryPointNotFoundException there.
        /// Both ends have to be close-on-exec, or a child inherits the write end and the read end never
        /// sees end of file; an end the child is handed explicitly (w => w) is open in it.
        /// </summary>
        public void IO_PipeWithoutPipe2() {
            if (OperatingSystem.IsWindows()) {
                return;
            }

            var noPipe2 = typeof(RubyProcess).GetField("_noPipe2",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert(noPipe2 != null);
            object saved = noPipe2.GetValue(null);
            noPipe2.SetValue(null, true);
            try {
                TestOutput(@"
require 'ruby4'
r, w = IO.pipe
p [r.close_on_exec?, w.close_on_exec?]
w.write 'piped'
w.close
p r.read
r.close
p IO.popen('echo popen', &:read), $?.success?
p `echo back`
r, w = IO.pipe
pid = spawn('bash', '-c', ""echo given >&#{w.fileno}"", w => w)
w.close
Process.wait(pid)
p r.read
r.close
r, w = IO.pipe
pid = spawn('bash', '-c', ""exec 2>/dev/null; exec >&#{w.fileno} || exit 1; echo leaked"")
w.close
Process.wait(pid)
p r.read, $?.success?
", @"
[true, true]
""piped""
""popen\n""
true
""back\n""
""given\n""
""""
false
");
            } finally {
                noPipe2.SetValue(null, saved);
            }
        }

        private class TestStream : MemoryStream {
            public TestStream(byte[] data) 
                : base(data) {
            }

            public override bool CanSeek {
                get { return false; }
            }
        }

        private byte[] B(string str) {
            return BinaryEncoding.Instance.GetBytes(str);
        }

        /// <summary>
        /// Under a US-ASCII path encoding (LANG=C) File#path and File#inspect give a path that is not ASCII in
        /// the encoding of the string the file was opened with, as MRI does: File#path came back with each of its
        /// UTF-8 bytes made a character of its own, and File#inspect was an invalid US-ASCII string.
        /// </summary>
        public void File_PathUnderAsciiLocale1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |dir|
  path = File.join(dir, ""é.txt"")
  File.write(path, """")
  Encoding.default_external = Encoding::US_ASCII
  File.open(path) do |f|
    s = f.inspect
    p s.encoding, s.valid_encoding?, s.end_with?(""é.txt>"")
  end
  Encoding.default_external = Encoding::UTF_8
end
", @"
#<Encoding:UTF-8>
true
true
");
        }

        [Options(NoRuntime = true)]
        public void File_AppendBytes1() {
            string s;
            string crlf = "\r\n";
            var stream = new TestStream(B(
                "ab\r\r\n" +
                "e" + (s = "fgh" + crlf + "ijkl" + crlf + "mnop" + crlf + crlf + crlf + crlf + "qrst") +
                crlf + "!"
            ));
            int s_crlf_count = 6;

            var io = new RubyBufferedStream(stream);
            Assert(io.PeekByte() == (byte)'a');

            var buffer = MutableString.CreateBinary(B("foo:"));
            Assert(io.AppendBytes(buffer, 4, false) == 4);
            Assert(buffer.ToString() == "foo:ab\r\n");

            buffer = MutableString.CreateBinary();
            Assert(io.AppendBytes(buffer, 1, false) == 1);
            Assert(buffer.ToString() == "e");

            buffer = MutableString.CreateMutable("x:", RubyEncoding.Binary);
            int c = s.Length - s_crlf_count - 2;
            Assert(io.AppendBytes(buffer, c, false) == c);
            Assert(buffer.ToString() == "x:" + s.Replace(crlf, "\n").Substring(0, c));

            buffer = MutableString.CreateBinary();
            Assert(io.AppendBytes(buffer, 10, false) == 4);
            Assert(buffer.ToString() == "st\n!");

            buffer = MutableString.CreateBinary();
            Assert(io.AppendBytes(buffer, 10, false) == 0);
            Assert(buffer.ToString() == "");

            stream = new TestStream(B(s = "abcd" + crlf + "xyz" + crlf + "qqq;"));
            io = new RubyBufferedStream(stream);
            buffer = MutableString.CreateBinary();
            Assert(io.AppendBytes(buffer, Int32.MaxValue, true) == s.Length);
            io.BaseStream.Seek(0, SeekOrigin.Begin);
            Assert(io.AppendBytes(buffer, Int32.MaxValue, false) == s.Length - 2);
            Assert(buffer.ToString() == s + s.Replace(crlf, "\n"));
        }

        [Options(NoRuntime = true)]
        public void File_WriteBytes1() {
            var stream = new MemoryStream();
            var io = new RubyBufferedStream(stream);

            io.Write(new byte[] { 0, 1, 2, 3 }, 1, 2);
            Assert(stream.ToArray().ValueEquals(new byte[] { 1, 2 }));
            stream.Seek(0, SeekOrigin.Begin);

            Assert(io.WriteBytes(new byte[] { 0, 1, 2, 3 }, 1, 2, true) == 2);
            Assert(stream.ToArray().ValueEquals(new byte[] { 1, 2 }));
            stream.Seek(0, SeekOrigin.Begin);

            Assert(io.WriteBytes(new byte[] { 0, 1, 2, 3 }, 1, 2, false) == 2);
            Assert(stream.ToArray().ValueEquals(new byte[] { 1, 2 }));
            stream.Seek(0, SeekOrigin.Begin);

            Assert(io.WriteBytes(new byte[] { 0, 1, (byte)'\n', 2 }, 1, 2, false) == 3);
            Assert(stream.ToArray().ValueEquals(new byte[] { 1, (byte)'\r', (byte)'\n' }));
            stream.Seek(0, SeekOrigin.Begin);
        }

        [Options(NoRuntime = true)]
        public void File_ReadLine1() {
            var stream = new TestStream(B(
                "a\r\n\r\nbbbbbbbbbbbbbbbbbbbbb1bbbbbbbbbbbbb2bbbbbbbbbbbbbbbbbbbbb3bbbbbbbbbbbbb4\rc\nd\n\n\n\nef")
            );

            foreach (int bufferSize in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 100 }) {
                stream.Seek(0, SeekOrigin.Begin);
                var io = new RubyBufferedStream(stream, false, bufferSize);

                TestReadLine(io, true, "a\r\n");
                TestReadLine(io, true, "\r\n");
                TestReadLine(io, true, "bbbbbbbbbbbbbbbbbbbbb1bbbbbbbbbbbbb2bbbbbbbbbbbbbbbbbbbbb3bbbbbbbbbbbbb4\rc\n");
                TestReadLine(io, true, "d\n");
                TestReadLine(io, true, "\n");
                TestReadLine(io, true, "\n");
                TestReadLine(io, true, "\n");
                TestReadLine(io, true, "ef");
                TestReadLine(io, true, null);

                stream.Seek(0, SeekOrigin.Begin);
                TestReadLine(io, false, "a\n");
                TestReadLine(io, false, "\n");
                TestReadLine(io, false, "bbbbbbbbbbbbbbbbbbbbb1bbbbbbbbbbbbb2bbbbbbbbbbbbbbbbbbbbb3bbbbbbbbbbbbb4\rc\n");
                TestReadLine(io, false, "d\n");
                TestReadLine(io, false, "\n");
                TestReadLine(io, false, "\n");
                TestReadLine(io, false, "\n");
                TestReadLine(io, false, "ef");
                TestReadLine(io, false, null);
            }
        }

        /// <summary>
        /// A non-seekable stream that hands its data back in the given pieces, the way a pipe does.
        /// </summary>
        private class ChunkedStream : MemoryStream {
            private readonly int[] _chunks;
            private int _next;

            public ChunkedStream(byte[] data, params int[] chunks)
                : base(data) {
                _chunks = chunks;
            }

            public override bool CanSeek => false;

            public override int Read(byte[] buffer, int offset, int count) {
                int chunk = _next < _chunks.Length ? _chunks[_next++] : count;
                return base.Read(buffer, offset, Math.Min(count, chunk));
            }
        }

        /// <summary>
        /// Topping up a buffer whose data no longer starts at its beginning: the new bytes go after
        /// the buffered ones, not over the bytes the earlier reads have already consumed.
        /// </summary>
        [Options(NoRuntime = true)]
        public void File_LoadBufferOffset1() {
            var io = new RubyBufferedStream(new ChunkedStream(B("ab\n\r\ncd"), 4, 2), false, 16);

            TestReadLine(io, true, "ab\n");
            // "\r" is buffered after the consumed line; peeking past it reads the "\n" of the next chunk
            Assert(io.PeekByteNormalizeEoln(false) == '\n');
            Assert(io.ReadByteNormalizeEoln(false) == '\n');
            Assert(io.ReadByte() == 'c');
            Assert(io.ReadByte() == 'd');
            Assert(io.ReadByte() == -1);
        }

        /// <summary>
        /// A read that answers fewer bytes than were asked for, none of them a line end, is not the
        /// end of the stream: the line goes on in the next read. Io_GetsLongLineFromPipe1 needs a
        /// thread to be slow for this; here the stream answers short by itself.
        /// </summary>
        [Options(NoRuntime = true)]
        public void File_ReadLineShortRead1() {
            var io = new RubyBufferedStream(new ChunkedStream(B("aaaa\r\nb"), 4, 2), false, 16);
            TestReadLine(io, true, "aaaa\r\n");
            TestReadLine(io, true, "b");
            TestReadLine(io, true, null);

            io = new RubyBufferedStream(new ChunkedStream(B("aaaa\r\nb"), 4, 2), false, 16);
            TestReadLine(io, false, "aaaa\n");
            TestReadLine(io, false, "b");
            TestReadLine(io, false, null);
        }

        private void TestReadLine(RubyBufferedStream/*!*/ io, bool preserveEolns, string expected) {
            var s = io.ReadLine(RubyEncoding.Binary, preserveEolns, -1);
            Assert(s == null && expected == null || s.ToString() == expected);
        }

        [Options(NoRuntime = true)]
        public void File_ReadLineSeparator1() {
            // A separator is found wherever it ends first, also where a partial match of it starts
            // over: "aab" ends with "ab". Each case is: content, separator, limit (-1 for none), lines.
            var cases = new[] {
                new[] { "aabxxaab", "ab", "-1", "aab", "xxaab" },
                new[] { "xxaaab yy", "aab", "-1", "xxaaab", " yy" },
                new[] { "abababc", "ababc", "-1", "abababc" },
                new[] { "abaabab", "abab", "-1", "abaabab" },
                new[] { "1--2---3----", "--", "-1", "1--", "2--", "-3--", "--" },
                new[] { "no separator", "xy", "-1", "no separator" },
                new[] { "x\r\ny\r\n\r\nz", "\r\n", "-1", "x\r\n", "y\r\n", "\r\n", "z" },
                new[] { "aabxxaab", "ab", "2", "aa", "bx", "xa", "ab" },
                new[] { "aabxxaab", "ab", "3", "aab", "xxa", "ab" },
                new[] { "aabxxaab", "aab", "100", "aab", "xxaab" },
                new[] { "", "ab", "-1" },
            };

            foreach (var c in cases) {
                foreach (int bufferSize in new[] { 1, 2, 3, 4, 5, 7, 100 }) {
                    foreach (bool seekable in new[] { false, true }) {
                        var stream = seekable ? new MemoryStream(B(c[0])) : new TestStream(B(c[0]));
                        var io = new RubyBufferedStream(stream, false, bufferSize);
                        var separator = MutableString.CreateBinary(B(c[1]));
                        int limit = Int32.Parse(c[2]);
                        for (int i = 3; i <= c.Length; i++) {
                            var line = io.ReadLine(separator, RubyEncoding.Binary, true, limit < 0 ? Int32.MaxValue : limit);
                            Assert(i == c.Length ? line == null : line != null && line.ToString() == c[i]);
                        }
                    }
                }
            }

            // a limit that splits a character is stretched to its end:
            var utf8 = new RubyBufferedStream(new MemoryStream(Encoding.UTF8.GetBytes("hé€llo")), false, 2);
            var nl = MutableString.CreateBinary(B("ll"));
            Assert(utf8.ReadLine(nl, RubyEncoding.UTF8, true, 2).ToByteArray().ValueEquals(Encoding.UTF8.GetBytes("hé")));
            Assert(utf8.ReadLine(nl, RubyEncoding.UTF8, true, 1).ToByteArray().ValueEquals(Encoding.UTF8.GetBytes("€")));
            Assert(utf8.ReadLine(nl, RubyEncoding.UTF8, true, 100).ToString() == "ll");
            Assert(utf8.ReadLine(nl, RubyEncoding.UTF8, true, 100).ToString() == "o");
            Assert(utf8.ReadLine(nl, RubyEncoding.UTF8, true, 100) == null);
        }

        [Options(NoRuntime = true)]
        public void File_AppendBytesToEnd1() {
            // Reading to the end of a stream that knows its length, and of one that doesn't, after
            // part of it has been buffered.
            var data = new byte[10000];
            for (int i = 0; i < data.Length; i++) {
                data[i] = (byte)(i * 7);
            }

            foreach (bool seekable in new[] { false, true }) {
                var stream = seekable ? new MemoryStream(data) : new TestStream(data);
                var io = new RubyBufferedStream(stream, false, 16);
                Assert(io.PeekByte() == data[0]);

                var buffer = MutableString.CreateBinary(B("x"));
                Assert(io.AppendBytes(buffer, Int32.MaxValue, true) == data.Length);
                byte[] result = buffer.ToByteArray();
                Assert(result.Length == data.Length + 1 && result[0] == (byte)'x');
                Assert(new ReadOnlySpan<byte>(result, 1, data.Length).SequenceEqual(data));

                buffer = MutableString.CreateBinary();
                Assert(io.AppendBytes(buffer, Int32.MaxValue, true) == 0);
            }
        }

        // A stream that, like a socket's, must not be read once its data is all in the buffer: a
        // socket's Read waits for the socket to become readable even when asked for no bytes.
        private sealed class NoReadStream : TestStream {
            public bool Forbidden;

            public NoReadStream(byte[] data)
                : base(data) {
            }

            public override int Read(byte[] buffer, int offset, int count) {
                if (Forbidden) {
                    throw new InvalidOperationException("read from a stream whose data is all buffered");
                }
                return base.Read(buffer, offset, count);
            }
        }

        [Options(NoRuntime = true)]
        public void File_AppendBytesFromBuffer1() {
            // `gets' then `read(n)' of bytes gets has already buffered (Net::HTTP's test server reads a
            // request body that way): the read is answered from the buffer alone.
            foreach (bool preserveEndOfLines in new[] { true, false }) {
                var stream = new NoReadStream(B("POST /\r\n\r\ntest=test"));
                var io = new RubyBufferedStream(stream, false, 64);
                Assert(io.ReadLineOrParagraph(MutableString.CreateAscii("\r\n\r\n"), RubyEncoding.Binary, true, Int32.MaxValue).ToString() == "POST /\r\n\r\n");
                stream.Forbidden = true;
                var buffer = MutableString.CreateBinary();
                Assert(io.AppendBytes(buffer, 9, preserveEndOfLines) == 9);
                Assert(buffer.ToString() == "test=test");
                Assert(!io.DataBuffered);
            }
        }

        public class Pal1 : PlatformAdaptationLayer {
            // case sensitive
            public readonly Dictionary<string, bool> Entries = new Dictionary<string, bool>();

            public override void CreateDirectory(string path) {
                Entries[path] = true;
            }

            public override string[] GetFileSystemEntries(string path, string searchPattern, bool includeFiles, bool includeDirectories) {
                List<string> result = new List<string>();
                foreach (var entry in Entries) {
                    if (entry.Key.StartsWith(path)) {
                        result.Add(entry.Key);
                    }
                }
                return result.ToArray();
            }

            public override bool DirectoryExists(string path) {
                bool isDir;
                return Entries.TryGetValue(path, out isDir) && isDir;
            }

            public override bool FileExists(string path) {
                bool isDir;
                return Entries.TryGetValue(path, out isDir) && !isDir;
            }
        }

        [Options(Pal = typeof(Pal1))]
        public void Dir2() {
            RubyClass dir = Context.GetClass(typeof(RubyDir));
            Pal1 pal = (Pal1)Context.Platform;
            var sjis = RubyEncoding.SJIS.StrictEncoding.GetBytes("ﾎ");
            var toPath = new ConversionStorage<MutableString>(Context);

            // use the string encoding if given
            RubyDir.MakeDirectory(toPath, new ConversionStorage<int>(Context), dir, MutableString.CreateBinary(sjis, RubyEncoding.SJIS), null);
            Assert(pal.Entries["ﾎ"]);

            // IO system returns UTF8 encoded strings:
            var entries = RubyDir.GetEntries(toPath, dir, MutableString.CreateEmpty());
            Assert(entries.Count == 3);
            Assert(((MutableString)entries[0]).Equals(MutableString.CreateAscii(".")));
            Assert(((MutableString)entries[1]).Equals(MutableString.CreateAscii("..")));
            Assert(((MutableString)entries[2]).Equals(MutableString.Create("ﾎ", RubyEncoding.UTF8)));

            pal.Entries.Clear();
        }

        /// <summary>
        /// Dir.glob reads each entry's type from the directory listing rather than asking the file
        /// system about every match again (#89). Dangling links, links to files and to directories
        /// are reported as before; the expected output is CRuby 4.0's.
        /// </summary>
        public void Dir_GlobListing1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require ""ruby4""
require ""tmpdir""
dir = Dir.mktmpdir
begin
  Dir.chdir(dir) do
    Dir.mkdir(""a""); Dir.mkdir(""a/sub""); Dir.mkdir(""b"")
    %w[a/x.rb a/y.txt a/sub/z.rb b/w.rb .hidden].each { File.write(it, """") }
    File.symlink(""nowhere"", ""a/dangling.rb"")
    File.symlink(""../b"", ""a/blink"")
    File.symlink(""x.rb"", ""a/flink.rb"")
    p Dir[""a/*""]
    p Dir[""a/*.rb""]
    p Dir[""a/*/""]
    p Dir[""a/*/*""]
    p Dir[""*/*.rb""]
    p Dir[""**/*.rb""].sort
    p Dir[""**/""]
    p Dir[""**/*""].sort
    p Dir[""a/**/*.rb""].sort
    p Dir[""a/dangling.rb""], Dir[""a/dangling.rb/""], Dir[""a/x.rb/""], Dir[""a/x.rb/*""]
    p Dir[""{b,a}/*.rb""]
    p Dir.glob(""*"", File::FNM_DOTMATCH).sort
    p Dir.glob(""*.rb"", base: ""a""), Dir.glob(""**/*.rb"", base: ""a"").sort, Dir.glob(""*/"", base: ""a"")
    p Dir.glob(""a/*"", sort: false).sort == Dir.glob(""a/*"")
    p Dir[""nonexistent/*""], Dir[""a/nonexistent/*""]
  end
ensure
  require 'fileutils'
  FileUtils.rm_rf(dir)
end
", @"
[""a/blink"", ""a/dangling.rb"", ""a/flink.rb"", ""a/sub"", ""a/x.rb"", ""a/y.txt""]
[""a/dangling.rb"", ""a/flink.rb"", ""a/x.rb""]
[""a/blink/"", ""a/sub/""]
[""a/blink/w.rb"", ""a/sub/z.rb""]
[""a/dangling.rb"", ""a/flink.rb"", ""a/x.rb"", ""b/w.rb""]
[""a/dangling.rb"", ""a/flink.rb"", ""a/sub/z.rb"", ""a/x.rb"", ""b/w.rb""]
[""a/"", ""a/sub/"", ""b/""]
[""a"", ""a/blink"", ""a/dangling.rb"", ""a/flink.rb"", ""a/sub"", ""a/sub/z.rb"", ""a/x.rb"", ""a/y.txt"", ""b"", ""b/w.rb""]
[""a/dangling.rb"", ""a/flink.rb"", ""a/sub/z.rb"", ""a/x.rb""]
[""a/dangling.rb""]
[]
[]
[]
[""b/w.rb"", ""a/dangling.rb"", ""a/flink.rb"", ""a/x.rb""]
[""."", "".hidden"", ""a"", ""b""]
[""dangling.rb"", ""flink.rb"", ""x.rb""]
[""dangling.rb"", ""flink.rb"", ""sub/z.rb"", ""x.rb""]
[""blink/"", ""sub/""]
true
[]
[]
");
        }

        /// <summary>
        /// File.expand_path and File.absolute_path ask for the current directory only when the path is relative and no
        /// base is given; with a base, or for an absolute path, there is no getcwd. Expected output is CRuby 4.0's.
        /// </summary>
        public void File_ExpandPathLazyCwd1() {
            // drive letters
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir(""ep"") { |tmp| Dir.chdir(tmp) do
  cwd = Dir.pwd
  home = File.expand_path(ENV[""HOME""])
  parent = File.dirname(cwd)
  clean = lambda { |s| s == parent ? ""PARENT"" : s.sub(cwd, ""CWD"").sub(home, ""HOME"") }
  ["""", ""."", "".."", ""a/b"", ""./a/../b"", ""/x/../y"", ""/a/./b//c/"", ""/.."", ""~/x""].each do |pa|
    row = [nil, ""/z"", ""rel"", ""rel/../q"", ""~/base"", "".""].map do |b|
      clean[b ? File.expand_path(pa, b) : File.expand_path(pa)]
    end
    p [pa, *row]
  end
  p [File.absolute_path(""a""), File.absolute_path(""~""), File.absolute_path(""x"", ""b"")].map(&clean)
  Dir.mkdir(""sub"")
  Dir.chdir(""sub"") { p clean[File.expand_path(""q"")] }
end }
", @"
["""", ""CWD"", ""/z"", ""CWD/rel"", ""CWD/q"", ""HOME/base"", ""CWD""]
[""."", ""CWD"", ""/z"", ""CWD/rel"", ""CWD/q"", ""HOME/base"", ""CWD""]
["".."", ""PARENT"", ""/"", ""CWD"", ""CWD"", ""HOME"", ""PARENT""]
[""a/b"", ""CWD/a/b"", ""/z/a/b"", ""CWD/rel/a/b"", ""CWD/q/a/b"", ""HOME/base/a/b"", ""CWD/a/b""]
[""./a/../b"", ""CWD/b"", ""/z/b"", ""CWD/rel/b"", ""CWD/q/b"", ""HOME/base/b"", ""CWD/b""]
[""/x/../y"", ""/y"", ""/y"", ""/y"", ""/y"", ""/y"", ""/y""]
[""/a/./b//c/"", ""/a/b/c"", ""/a/b/c"", ""/a/b/c"", ""/a/b/c"", ""/a/b/c"", ""/a/b/c""]
[""/.."", ""/"", ""/"", ""/"", ""/"", ""/"", ""/""]
[""~/x"", ""HOME/x"", ""HOME/x"", ""HOME/x"", ""HOME/x"", ""HOME/x"", ""HOME/x""]
[""CWD/a"", ""CWD/~"", ""CWD/b/x""]
""CWD/sub/q""
");
        }

        /// <summary>A file system of its own: a host's PAL that globbing must ask, not bypass.</summary>
        public class GlobPal1 : PlatformAdaptationLayer {
            public readonly Dictionary<string, bool> Entries = new Dictionary<string, bool> {
                { "./a", true }, { "./a/x.rb", false }, { "./a/sub", true }, { "./a/sub/y.rb", false }, { "./b.rb", false },
            };

            public override string[] GetFileSystemEntries(string path, string searchPattern, bool includeFiles, bool includeDirectories) {
                var result = new List<string>();
                string prefix = path.EndsWith("/") ? path : path + "/";
                foreach (var entry in Entries.Keys) {
                    if (entry.StartsWith(prefix) && entry.IndexOf('/', prefix.Length) < 0) {
                        result.Add(entry);
                    }
                }
                // listed, but the PAL says it does not exist
                if (path == ".") {
                    result.Add("./ghost.rb");
                }
                return result.ToArray();
            }

            public override bool DirectoryExists(string path) {
                path = path.Length > 1 ? path.TrimEnd('/') : path;
                return path == "." || Entries.TryGetValue(path, out bool isDir) && isDir;
            }

            public override bool FileExists(string path) {
                return Entries.TryGetValue(path, out bool isDir) && !isDir;
            }
        }

        public void Dir_GlobVirtualPal1() {
            var pal = new GlobPal1();
            Func<string, string> glob = pattern => String.Join(",", Glob.GetMatches(pal, pattern, 0));
            Assert(glob("*") == "a,b.rb");
            Assert(glob("*.rb") == "b.rb");
            Assert(glob("*/") == "a/");
            Assert(glob("a/*") == "a/sub,a/x.rb");
            // MRI's order: depth first, each directory sorted
            Assert(glob("**/*.rb") == "a/sub/y.rb,a/x.rb,b.rb");
            Assert(glob("a/sub/y.rb") == "a/sub/y.rb");
            Assert(glob("a/nothing.rb") == "");
        }

        /// <summary>
        /// Dir.glob walks the tree in MRI's order (#178): depth first, each directory's entries
        /// sorted, every entry matched against all the pattern parts active there - so "**/*" gives
        /// "a", "a/a", "a/a/c", "a/b", "b", ... - and with FNM_DOTMATCH "." sorts with the other
        /// names instead of coming last. Braces are expanded when the walk reaches them, or, after
        /// "**", matched in the listing. The expected output is CRuby 4.0's.
        /// </summary>
        public void Dir_GlobOrder1() {
            TestOutput(@"
require ""ruby4""
require ""tmpdir""
dir = Dir.mktmpdir
begin
  Dir.chdir(dir) do
    %w[a a/a b b/sub c .dot sub].each { |d| Dir.mkdir(d) }
    %w[a/a/c a/b b/sub/y b/x c/x c/y .dot/z -dash e.rb sub/f.rb sub/g.txt].each { |f| File.write(f, """") }
    p Dir[""**/*""]
    p Dir[""**/c""], Dir[""**/a/*""], Dir[""**/""]
    p Dir.glob(""**/*"", File::FNM_DOTMATCH)
    p Dir.glob(""*"", File::FNM_DOTMATCH), Dir.glob(""a/**/*"", File::FNM_DOTMATCH), Dir.glob(""*/*"", File::FNM_DOTMATCH)
    p Dir["".*""], Dir[""**/.""], Dir[""**/a/**/c""], Dir[""a/**//c""], Dir[""**//c""]
    p Dir[""**/{x,y}""], Dir[""*/{y,x}""], Dir[""**/*.{txt,rb}""], Dir[""{c,b}/*""]
    p Dir.glob(""**/*"", base: ""a""), Dir.glob(""**/"", base: ""b"")
    p Dir.glob(""**/*"", sort: false).sort == Dir.glob(""**/*"")
  end
ensure
  require 'fileutils'
  FileUtils.rm_rf(dir)
end
", @"
[""-dash"", ""a"", ""a/a"", ""a/a/c"", ""a/b"", ""b"", ""b/sub"", ""b/sub/y"", ""b/x"", ""c"", ""c/x"", ""c/y"", ""e.rb"", ""sub"", ""sub/f.rb"", ""sub/g.txt""]
[""a/a/c"", ""c""]
[""a/a"", ""a/a/c"", ""a/b""]
[""a/"", ""a/a/"", ""b/"", ""b/sub/"", ""c/"", ""sub/""]
[""-dash"", ""."", "".dot"", "".dot/z"", ""a"", ""a/a"", ""a/a/c"", ""a/b"", ""b"", ""b/sub"", ""b/sub/y"", ""b/x"", ""c"", ""c/x"", ""c/y"", ""e.rb"", ""sub"", ""sub/f.rb"", ""sub/g.txt""]
[""-dash"", ""."", "".dot"", ""a"", ""b"", ""c"", ""e.rb"", ""sub""]
[""a/."", ""a/a"", ""a/a/c"", ""a/b""]
[""./-dash"", ""./.dot"", ""./a"", ""./b"", ""./c"", ""./e.rb"", ""./sub"", "".dot/z"", ""a/a"", ""a/b"", ""b/sub"", ""b/x"", ""c/x"", ""c/y"", ""sub/f.rb"", ""sub/g.txt""]
[""."", "".dot""]
[]
[""a/a/c""]
[""a/a/c""]
[""a/a/c"", ""c""]
[""b/sub/y"", ""b/x"", ""c/x"", ""c/y""]
[""b/x"", ""c/y"", ""c/x""]
[""e.rb"", ""sub/f.rb"", ""sub/g.txt""]
[""c/x"", ""c/y"", ""b/sub"", ""b/x""]
[""a"", ""a/c"", ""b""]
[""/"", ""sub/""]
true
");
        }

        /// <summary>
        /// ".." and "." in a glob pattern are resolved by the kernel, not by .NET's path
        /// normalisation (#178): "d1/ln/.." is the parent of the directory the link points to,
        /// and "file/.." and "file/." do not exist. The expected output is CRuby 4.0's.
        /// </summary>
        public void Dir_GlobDotDot1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require ""ruby4""
require ""tmpdir""
dir = Dir.mktmpdir
begin
  Dir.chdir(dir) do
    Dir.mkdir(""d1""); Dir.mkdir(""d1/sub""); Dir.mkdir(""real"")
    %w[d1/only_d1 top_only real/r].each { |f| File.write(f, """") }
    File.symlink(""../real"", ""d1/ln"")
    p Dir[""d1/*/../only_d1""], Dir[""d1/*/../top_only""], Dir[""d1/ln/../top_only""]
    p Dir[""top_only/../d1""], Dir[""top_only/..""], Dir[""top_only/.""], Dir[""*/.""], Dir[""d1/*/.""]
    p Dir[""d1/ln/../*""], Dir[""d1/ln/../**/r""], Dir[""d1/sub/../*""]
    p Dir.glob(""*"", base: ""d1/ln/..""), Dir.glob(""t*"", base: ""d1/ln/../"")
    p Dir[""#{dir}/d1/ln/../t*""].map { |x| x.sub(dir, ""DIR"") }, Dir[""#{dir}/d1/ln/../only_d1""]
  end
ensure
  require 'fileutils'
  FileUtils.rm_rf(dir)
end
", @"
[""d1/sub/../only_d1""]
[""d1/ln/../top_only""]
[""d1/ln/../top_only""]
[]
[]
[]
[""d1/."", ""real/.""]
[""d1/ln/."", ""d1/sub/.""]
[""d1/ln/../d1"", ""d1/ln/../real"", ""d1/ln/../top_only""]
[""d1/ln/../real/r""]
[""d1/sub/../ln"", ""d1/sub/../only_d1"", ""d1/sub/../sub""]
[""d1"", ""real"", ""top_only""]
[""top_only""]
[""DIR/d1/ln/../top_only""]
[]
");
        }

        /// <summary>
        /// Dir.glob raises Errno::ELOOP where MRI's opendir meets a symbolic link loop - when it
        /// has to list the loop - and stays silent where MRI only stats one (#178). The expected
        /// output is CRuby 4.0's.
        /// </summary>
        public void Dir_GlobSymlinkLoop1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require ""ruby4""
require ""tmpdir""
dir = Dir.mktmpdir
begin
  Dir.chdir(dir) do
    Dir.mkdir(""sub""); File.write(""sub/f"", """")
    File.symlink(""l2"", ""l1""); File.symlink(""l1"", ""l2""); File.symlink(""self"", ""self"")
    File.symlink(""../l1"", ""sub/lp"")
    [""l1/*"", ""self/**/x"", ""*/*/"", ""**/l1/*"", ""sub/*/*"", ""l1/../*"", ""*"", ""**/*"", ""*/"", ""l1/x"", ""*/x"", ""l1/"", ""l1/../x""].each do |pattern|
      begin
        p [pattern, Dir[pattern]]
      rescue SystemCallError => e
        p [pattern, e.class, e.message]
      end
    end
    p Dir.glob(""*/**/"", File::FNM_DOTMATCH)
    begin
      Dir.glob(""*"", base: ""l1"")
    rescue SystemCallError => e
      p [e.class, e.message]
    end
  end
ensure
  require 'fileutils'
  FileUtils.rm_rf(dir)
end
", @"
[""l1/*"", Errno::ELOOP, ""Too many levels of symbolic links - l1""]
[""self/**/x"", Errno::ELOOP, ""Too many levels of symbolic links - self""]
[""*/*/"", Errno::ELOOP, ""Too many levels of symbolic links - l1""]
[""**/l1/*"", Errno::ELOOP, ""Too many levels of symbolic links - l1""]
[""sub/*/*"", Errno::ELOOP, ""Too many levels of symbolic links - sub/lp""]
[""l1/../*"", Errno::ELOOP, ""Too many levels of symbolic links - l1/..""]
[""*"", [""l1"", ""l2"", ""self"", ""sub""]]
[""**/*"", [""l1"", ""l2"", ""self"", ""sub"", ""sub/f"", ""sub/lp""]]
[""*/"", [""sub/""]]
[""l1/x"", []]
[""*/x"", []]
[""l1/"", []]
[""l1/../x"", []]
[""./"", ""./sub/"", ""sub/""]
[Errno::ELOOP, ""Too many levels of symbolic links - l1""]
");
        }

        /// <summary>
        /// MRI warns the first time an IO::Buffer is allocated, by new or any other way, and decides then and only
        /// then (io_buffer_experimental): CRuby's test_io_buffer allocates one with the experimental category off to
        /// keep the warning out of its output.
        /// </summary>
        public void IOBuffer_ExperimentalWarning1() {
            TestOutput(@"
require 'ruby4'
err = Object.new
def err.write(*s) = (($w ||= +'') << s.join; 0)
$stderr = err
IO::Buffer.new(4)
IO::Buffer.for('x')
$stderr = STDERR
puts $w.sub(/\A.*:(\d+): /, 'line \\1: ')
", @"
line 6: warning: IO::Buffer is experimental and both the Ruby and C interface may change in the future!
");
        }

        /// <summary>
        /// IO#puts goes into an array with rb_exec_recursive on the object it was given, as MRI's rb_io_puts does, and
        /// writes "[...]" when it meets that object again: an object whose to_ary answers a new [self] each time was
        /// followed until the process died (CRuby's TestIO#test_puts_recursive_ary).
        /// </summary>
        public void IO_PutsRecursiveToAry1() {
            TestOutput(@"
o = Object.new
def o.to_ary
  [self]
end
puts [o, 1]
a = [1]
a << a
puts a
puts [[], nil, [2, [3]]], 'x'
", @"
[...]
1
1
[...]

2
3
x
");
        }

        private sealed class WriteRecorder : Stream {
            public readonly List<string> Writes = new List<string>();

            public override void Write(byte[] buffer, int offset, int count) {
                Writes.Add(Encoding.ASCII.GetString(buffer, offset, count));
            }

            public override bool CanRead { get { return false; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return true; } }
            public override void Flush() { }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override int Read(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
        }

        /// <summary>
        /// A line and its end reach the stream in one write, as MRI's rb_io_puts (rb_io_writev) and its text-mode
        /// conversion on Windows give them to one write(2): puts wrote the line and "\n" in two writes, and on
        /// Windows the "\n" went out as a "\r" and a "\n" of their own, so a reader at a pipe could read a line
        /// whose end had not all arrived - Git Bash's grep then kept the CR and `ir -e 'puts 42' | grep -x 42`
        /// failed now and then in CI. A #write of its own on $stdout still gets the line and its end apart.
        /// </summary>
        public void IO_PutsOneWrite1() {
            var recorder = new WriteRecorder();
            Runtime.IO.SetOutput(recorder, TextWriter.Null);
            try {
                Engine.Execute(@"
puts 42
puts 'a', 'b'
$stdout.puts 'c'
print ""d\ne\n""
def $stdout.write(*args) = super(*args.map { it.to_s.upcase })
puts 'f'
");
            } finally {
                Runtime.IO.RedirectToConsole();
            }
            string nl = Environment.OSVersion.Platform == PlatformID.Win32NT ? "\r\n" : "\n";
            string actual = String.Join("|", recorder.Writes).Replace("\r", "\\r").Replace("\n", "\\n");
            string expected = String.Join("|", "42" + nl, "a" + nl, "b" + nl, "c" + nl, "d" + nl + "e" + nl, "F", nl)
                .Replace("\r", "\\r").Replace("\n", "\\n");
            Assert(actual == expected, actual);
        }

        /// <summary>
        /// Text written to an IO whose external encoding is not ASCII-compatible goes to that encoding's
        /// ASCII-compatible one (UTF-8) first, as in MRI's do_writeconv, so a byte that cannot get there is
        /// reported on that leg alone.
        /// </summary>
        public void Io_WriteViaAsciiCompat1() {
            TestOutput(@"
require 'ruby4'
p((""\xFF"".b.encode(""UTF-16BE"") rescue $!))
p((""\xFF"".b.encode(""EUC-JP"") rescue $!))
p((""\xFF"".b.encode(""UTF-8"") rescue $!))
_r, w = IO.pipe
w.set_encoding(""UTF-16BE"")
p((w.write(""\xFF"".b) rescue $!))
p((w.write(""\xFF"".dup.force_encoding(""ISO-8859-1"")) rescue $!))
w.set_encoding(""EUC-JP"")
p((w.write(""\xFF"".b) rescue $!))
r, w = IO.pipe
w.set_encoding(""UTF-16LE"")
w.write(""ab"", ""\u00e9"".encode(""ISO-8859-1""), ""\xA4\xA2"".dup.force_encoding(""EUC-JP""))
w.close
p r.read.b
r, w = IO.pipe
w.set_encoding(""UTF-16BE"", invalid: :replace, undef: :replace)
w.write(""\xFF"".b, ""a\xFFb"".dup.force_encoding(""UTF-8""))
w.close
p r.read.b
", @"
#<Encoding::UndefinedConversionError: ""\xFF"" to UTF-8 in conversion from ASCII-8BIT to UTF-8 to UTF-16BE>
#<Encoding::UndefinedConversionError: ""\xFF"" to UTF-8 in conversion from ASCII-8BIT to UTF-8 to EUC-JP>
#<Encoding::UndefinedConversionError: ""\xFF"" from ASCII-8BIT to UTF-8>
#<Encoding::UndefinedConversionError: ""\xFF"" from ASCII-8BIT to UTF-8>
2
#<Encoding::UndefinedConversionError: ""\xFF"" to UTF-8 in conversion from ASCII-8BIT to UTF-8 to EUC-JP>
""a\x00b\x00\xE9\x00B0""
""\xFF\xFD\x00a\xFF\xFD\x00b""
");
        }

        /// <summary>
        /// IO#ungetc on a stream that converts what it reads - text mode, or an internal encoding - puts the text in
        /// a buffer of characters already converted, as MRI's rb_io_ungetc puts it in fptr->cbuf: the readers of
        /// characters hand it back as it is ("\r" stays "\r", and what #getc gave of a UTF-16 file is not decoded
        /// from UTF-16 again), the readers of bytes raise IOError while it holds something, and a seek, a #pos or a
        /// write after a read drops it (Util/ungetc-matrix.rb).
        /// </summary>
        public void Io_UngetcConverted1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
def bin(x) = x.is_a?(String) ? x.b : x.is_a?(Array) ? x.map { |y| bin(y) } : x
def t(label)
  r = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{label}: #{bin(r).inspect}""
end
u = File.join(dir, 'u.txt')
File.binwrite(u, ""a\nb\r\nc\rd"")
o = ->(mode = 'rt', path = u, &b) { File.open(path, mode, &b) }
t('getc') { o.() { |io| io.ungetc(""\r""); [io.getc, io.getc, io.pos] } }
t('gets') { o.() { |io| io.getc; io.ungetc(""X\r""); [io.gets, io.gets, io.gets, io.lineno] } }
t('read') { o.() { |io| io.ungetc(""\r\n""); io.read } }
t('readlines') { o.() { |io| io.ungetc(""\r\n""); io.readlines(chomp: true) } }
t('paragraph') { o.() { |io| io.getc; io.ungetc(""\n\n\r\n\n""); [io.gets(''), io.gets('')] } }
t('limit') { o.('rt:utf-8') { |io| io.ungetc(""éé""); [io.gets(1), io.gets(3), io.gets(1)] } }
t('half') { o.('rt:utf-8') { |io| io.ungetc(""\xc3""); [io.getc, io.getc] } }
t('eof?') { o.() { |io| io.read; io.ungetc('q'); [io.eof?, io.readchar, io.eof?, io.getc] } }
%w[getbyte readbyte read(1) read(0) readpartial(1) sysread(1) each_byte{} ungetbyte(1) pread(1,0) sysseek(0)].each do |m|
  t(m) { o.() { |io| io.ungetc(""\r""); io.instance_eval(m) } }
end
t('copy_stream') { o.() { |io| io.ungetc(""\r""); IO.copy_stream(io, File::NULL) } }
t('drained') { o.() { |io| io.ungetc(""\r""); io.getc; io.getbyte } }
t('rewind') { o.() { |io| io.ungetc('Z'); io.rewind; io.getc } }
t('seek') { o.() { |io| io.ungetc('Z'); io.seek(1); io.getc } }
t('getc, seek') { o.() { |io| io.getc; io.ungetc('Z'); io.seek(0); io.getc } }
t('getc, pos') { o.() { |io| io.getc; io.ungetc('Z'); [io.pos, io.getc] } }
t('read, pos') { o.() { |io| io.read; io.ungetc('Z'); [io.pos, io.getc] } }
t('getc, write') { o.('r+t') { |io| io.getc; io.ungetc('Z'); io.write(""\n""); io.getc } }
t('binmode') { o.() { |io| io.ungetc('Z'); io.binmode; io.getc } }
t('full') { o.() { |io| io.ungetc('x' * 131072); [(io.ungetc('y') rescue $!.message), io.read.size, io.ungetc('y' * 200000)] } }
t('r') { o.('r') { |io| io.ungetc(""\r""); [io.getbyte, io.getc] } }
t('newline: :lf') { File.open(u, 'r', newline: :lf) { |io| io.ungetc(""\r""); io.getbyte } }
w = File.join(dir, 'w.txt')
File.binwrite(w, ""é\nü"".encode('utf-16le'))
e = ->(x) { x.is_a?(String) ? [x, x.encoding.to_s] : x }
m = 'rb:utf-16le:utf-8'
t('utf-16 getc') { o.(m, w) { |io| c = io.getc; io.ungetc(c); [e[io.getc], e[io.getc], io.pos] } }
t('utf-16 read') { o.(m, w) { |io| io.ungetc(""ß""); e[io.read] } }
t('utf-16 codepoint') { o.(m, w) { |io| io.ungetc(0xdf); io.ungetc(65); io.each_char.to_a } }
t('utf-16 getbyte') { o.(m, w) { |io| io.ungetc(65); io.getbyte } }
t('to utf-16') { o.('r:utf-8:utf-16le') { |io| io.ungetc(65); io.ungetc('x'); io.each_char.first(3).map(&:b) } }
t('us-ascii') { o.('rt:us-ascii') { |io| io.ungetc(0xe9) } }
", @"
getc: [""\r"", ""a"", 1]
gets: [""X\r\n"", ""b\n"", ""c\n"", 3]
read: ""\r\na\nb\nc\nd""
readlines: ["""", ""a"", ""b"", ""c"", ""d""]
paragraph: [""\r\n\n"", ""b\nc\nd""]
limit: [""\xC3\xA9"", ""\xC3\xA9a"", ""\n""]
half: [""\xC3"", ""a""]
eof?: [false, ""q"", true, nil]
getbyte: [IOError, ""byte oriented read for character buffered IO""]
readbyte: [IOError, ""byte oriented read for character buffered IO""]
read(1): [IOError, ""byte oriented read for character buffered IO""]
read(0): [IOError, ""byte oriented read for character buffered IO""]
readpartial(1): [IOError, ""byte oriented read for character buffered IO""]
sysread(1): [IOError, ""byte oriented read for character buffered IO""]
each_byte{}: [IOError, ""byte oriented read for character buffered IO""]
ungetbyte(1): [IOError, ""byte oriented read for character buffered IO""]
pread(1,0): [IOError, ""byte oriented read for character buffered IO""]
sysseek(0): [IOError, ""sysseek for buffered IO""]
copy_stream: [IOError, ""byte oriented read for character buffered IO""]
drained: 97
rewind: ""a""
seek: ""Z""
getc, seek: ""a""
getc, pos: [1, ""\n""]
read, pos: [8, ""Z""]
getc, write: ""b""
binmode: ""a""
full: [""ungetc failed"", 131079, nil]
r: [13, ""a""]
newline: :lf: [IOError, ""byte oriented read for character buffered IO""]
utf-16 getc: [[""\xC3\xA9"", ""UTF-8""], [""\n"", ""UTF-8""], 4]
utf-16 read: [""\xC3\x9F\xC3\xA9\n\xC3\xBC"", ""UTF-8""]
utf-16 codepoint: [""A"", ""\xC3\x9F"", ""\xC3\xA9"", ""\n"", ""\xC3\xBC""]
utf-16 getbyte: [IOError, ""byte oriented read for character buffered IO""]
to utf-16: [""xA"", ""\x00a"", ""\x00\n""]
us-ascii: [RangeError, ""invalid codepoint 0xE9 in US-ASCII""]
");
        }

        /// <summary>
        /// A seek from the current position, or a write, after a read gives the whole read buffer back to the file,
        /// what #ungetc put in front of it included (MRI's io_unread), so it lands where #pos said the stream was. A
        /// buffer reaching back past the start of the file is not given back. IO.copy_stream writes through its
        /// destination IO the same way, and to the end of a file opened for appending.
        /// </summary>
        /// <summary>
        /// A line longer than the read buffer that reaches a pipe in two writes is one line: a
        /// short read is not the end of the stream (test_io's test_gets_chomp_default_rs).
        /// </summary>
        public void Io_GetsLongLineFromPipe1() {
            TestOutput(@"
[8188, 20000].each do |n|
  r, w = IO.pipe
  t = Thread.new { w.write('a' * n); sleep 0.2; w.write(""\r\na\r\n""); w.close }
  first = r.gets
  p [first.size, first.end_with?(""\r\n""), r.gets(chomp: true), r.gets]
  t.join
  r.close
end
", @"
[8190, true, ""a"", nil]
[20002, true, ""a"", nil]
");
        }

        public void Io_UnreadPushedBack1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
f = File.join(dir, 'f')
def t(f, mode = 'w+b')
  File.open(f, mode) { |io| io.write ""abcd\n""; io.rewind; yield io; io.rewind; p io.read }
end
t(f) { |io| io.read(3); io.ungetc 'c'; io.write 'Z' }
t(f) { |io| io.read(3); io.ungetc 'xy'; io.seek(0, IO::SEEK_CUR); p io.pos }
t(f) { |io| io.read; io.ungetc 'c'; io.write 'Z' }
t(f) { |io| io.ungetc 'xy'; io.write 'Z' }
t(f) { |io| io.read(2); io.ungetc 'q'; io.seek(1, IO::SEEK_CUR); p io.read(1) }
r, w = IO.pipe
w << 'xyz'; w.close
t(f) { |io| io.read(3); io.ungetc 'c'; IO.copy_stream(r, io) }
g = File.join(dir, 'g')
File.write(g, 'foo')
File.write(f, 'preface')
File.open(f, 'ab') { |io| IO.copy_stream(g, io) }
p File.read(f)
", @"
""abZd\n""
1
""abcd\n""
""abcdZ""
""Zbcd\n""
""c""
""abcd\n""
""abxyz""
""prefacefoo""
");
        }

        /// <summary>
        /// The line readers of a stream that converts from a wide encoding (UTF-16, UTF-32) look for the separator in
        /// the text they converted, as MRI's do: the byte of a "\n" is half of that character there, or part of
        /// another one (U+0A00, U+010A), and a line cut at it could not be converted - #gets on a UTF-16 file raised
        /// Encoding::InvalidByteSequenceError. Universal newlines are folded as characters too
        /// (Util/wide-lines-matrix.rb).
        /// </summary>
        public void Io_WideLineReaders1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
dir = Dir.mktmpdir
def bin(x) = x.is_a?(String) ? x.b : x.is_a?(Array) ? x.map { |y| bin(y) } : x
def t(label)
  r = begin; yield; rescue => e; [e.class, e.message]; end
  puts ""#{label}: #{bin(r).inspect}""
end
text = ""ab\ncd\r\n\n\u00e9\rf\u0a00\u010a\n\n\ng""
%w[utf-16le utf-16be utf-32le].each do |ext|
  path = File.join(dir, ext)
  File.binwrite(path, text.encode(ext))
  o = ->(**kw, &b) { File.open(path, ""rb:#{ext}:utf-8"", **kw, &b) }
  t(""#{ext} gets"") { o.() { |io| [io.gets, io.gets, io.lineno, io.gets.encoding.to_s] } }
  t(""#{ext} readlines"") { o.() { |io| io.readlines } }
  t(""#{ext} chomp"") { o.() { |io| io.each_line(chomp: true).to_a } }
  t(""#{ext} paragraphs"") { o.() { |io| io.readlines('') } }
  t(""#{ext} limit"") { o.() { |io| io.each_line(4).first(5) } }
  t(""#{ext} separator"") { o.() { |io| [io.gets(""\u00e9""), io.gets(nil)] } }
  t(""#{ext} gets, getc, pos"") { o.() { |io| [io.gets, io.getc, io.pos, io.gets] } }
  t(""#{ext} foreach"") { File.foreach(path, mode: 'rb', encoding: ""#{ext}:utf-8"").to_a.size }
  u = ->(&b) { File.open(path, ""r:#{ext}:utf-8"", universal_newline: true, &b) }
  t(""#{ext} universal read"") { u.() { |io| io.read } }
  t(""#{ext} universal readlines"") { u.() { |io| io.readlines } }
  t(""#{ext} universal each_char"") { u.() { |io| io.each_char.to_a.join } }
end
", @"
utf-16le gets: [""ab\n"", ""cd\r\n"", 2, ""UTF-8""]
utf-16le readlines: [""ab\n"", ""cd\r\n"", ""\n"", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A\n"", ""\n"", ""\n"", ""g""]
utf-16le chomp: [""ab"", ""cd"", """", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A"", """", """", ""g""]
utf-16le paragraphs: [""ab\ncd\r\n\n"", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A\n\n"", ""g""]
utf-16le limit: [""ab\n"", ""cd\r\n"", ""\n"", ""\xC3\xA9\rf"", ""\xE0\xA8\x80\xC4\x8A""]
utf-16le separator: [""ab\ncd\r\n\n\xC3\xA9"", ""\rf\xE0\xA8\x80\xC4\x8A\n\n\ng""]
utf-16le gets, getc, pos: [""ab\n"", ""c"", 8, ""d\r\n""]
utf-16le foreach: 7
utf-16le universal read: ""ab\ncd\n\n\xC3\xA9\nf\xE0\xA8\x80\xC4\x8A\n\n\ng""
utf-16le universal readlines: [""ab\n"", ""cd\n"", ""\n"", ""\xC3\xA9\n"", ""f\xE0\xA8\x80\xC4\x8A\n"", ""\n"", ""\n"", ""g""]
utf-16le universal each_char: ""ab\ncd\n\n\xC3\xA9\nf\xE0\xA8\x80\xC4\x8A\n\n\ng""
utf-16be gets: [""ab\n"", ""cd\r\n"", 2, ""UTF-8""]
utf-16be readlines: [""ab\n"", ""cd\r\n"", ""\n"", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A\n"", ""\n"", ""\n"", ""g""]
utf-16be chomp: [""ab"", ""cd"", """", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A"", """", """", ""g""]
utf-16be paragraphs: [""ab\ncd\r\n\n"", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A\n\n"", ""g""]
utf-16be limit: [""ab\n"", ""cd\r\n"", ""\n"", ""\xC3\xA9\rf"", ""\xE0\xA8\x80\xC4\x8A""]
utf-16be separator: [""ab\ncd\r\n\n\xC3\xA9"", ""\rf\xE0\xA8\x80\xC4\x8A\n\n\ng""]
utf-16be gets, getc, pos: [""ab\n"", ""c"", 8, ""d\r\n""]
utf-16be foreach: 7
utf-16be universal read: ""ab\ncd\n\n\xC3\xA9\nf\xE0\xA8\x80\xC4\x8A\n\n\ng""
utf-16be universal readlines: [""ab\n"", ""cd\n"", ""\n"", ""\xC3\xA9\n"", ""f\xE0\xA8\x80\xC4\x8A\n"", ""\n"", ""\n"", ""g""]
utf-16be universal each_char: ""ab\ncd\n\n\xC3\xA9\nf\xE0\xA8\x80\xC4\x8A\n\n\ng""
utf-32le gets: [""ab\n"", ""cd\r\n"", 2, ""UTF-8""]
utf-32le readlines: [""ab\n"", ""cd\r\n"", ""\n"", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A\n"", ""\n"", ""\n"", ""g""]
utf-32le chomp: [""ab"", ""cd"", """", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A"", """", """", ""g""]
utf-32le paragraphs: [""ab\ncd\r\n\n"", ""\xC3\xA9\rf\xE0\xA8\x80\xC4\x8A\n\n"", ""g""]
utf-32le limit: [""ab\n"", ""cd\r\n"", ""\n"", ""\xC3\xA9\rf"", ""\xE0\xA8\x80\xC4\x8A""]
utf-32le separator: [""ab\ncd\r\n\n\xC3\xA9"", ""\rf\xE0\xA8\x80\xC4\x8A\n\n\ng""]
utf-32le gets, getc, pos: [""ab\n"", ""c"", 16, ""d\r\n""]
utf-32le foreach: 7
utf-32le universal read: ""ab\ncd\n\n\xC3\xA9\nf\xE0\xA8\x80\xC4\x8A\n\n\ng""
utf-32le universal readlines: [""ab\n"", ""cd\n"", ""\n"", ""\xC3\xA9\n"", ""f\xE0\xA8\x80\xC4\x8A\n"", ""\n"", ""\n"", ""g""]
utf-32le universal each_char: ""ab\ncd\n\n\xC3\xA9\nf\xE0\xA8\x80\xC4\x8A\n\n\ng""
");
        }

        /// <summary>
        /// MRI's IO::Buffer value types: lower case little-endian, upper case big-endian, the 128-bit ones, and
        /// the conversions and errors of IO_BUFFER_DECLARE_TYPE (CRuby's TestIOBuffer#test_get_set_values, #test_128_bit_integers).
        /// </summary>
        public void IOBuffer_Values1() {
            TestOutput(@"
require 'ruby4'
Warning[:experimental] = false
b = IO::Buffer.new(32)
p IO::Buffer.size_of(:u128), IO::Buffer.size_of([:U8, :f64])
p b.set_value(:u16, 0, 0x1234), b.get_value(:U16, 0)
p b.set_values([:s32, :F32, :S8], 2, [-2, 1.5, -1])
p b.get_values([:s32, :F32, :S8], 2)
b.set_value(:U128, 16, 2**127 + 5)
p b.get_value(:U128, 16), b.get_value(:S128, 16)
p b.values(:U8, 0, 4), b.each(:u16, 0, 2).to_a, b.each_byte(0, 3).to_a
[[:U8, 2**40], [:u128, -1], [:s64, 2**63], [:X8, 0], [""U8"", 0]].each do |t, v|
  begin
    b.set_value(t, 0, v)
  rescue => e
    puts ""#{e.class}: #{e.message}""
  end
end
begin
  b.get_value(:u32, 30)
rescue => e
  puts ""#{e.class}: #{e.message}""
end
", @"
16
9
2
13330
11
[-2, 1.5, -1]
170141183460469231731687303715884105733
-170141183460469231731687303715884105723
[52, 18, 254, 255]
[[0, 4660], [2, 65534]]
[52, 18, 254]
RangeError: integer 1099511627776 too big to convert to 'unsigned int'
RangeError: negative integer cannot be converted to unsigned 128-bit integer
RangeError: bignum too big to convert into 'long long'
ArgumentError: Invalid type name!
TypeError: wrong argument type String (expected Symbol)
ArgumentError: Type extends beyond end of buffer! (offset=30 > size=32)
");
        }

        /// <summary>
        /// IO::Buffer#dup makes a writable internal copy, #copy moves bytes as memmove does, #clear and #hexdump take an
        /// offset and length, and the in-place masks refuse an empty or overlapping mask (CRuby's TestIOBuffer).
        /// </summary>
        public void IOBuffer_CopyAndMasks1() {
            TestOutput(@"
require 'ruby4'
Warning[:experimental] = false
buf = IO::Buffer.for('0123456789').dup
p buf.readonly?, buf.copy(buf, 3, 7), buf.get_string
p buf.copy(buf, 0, 7, 3), buf.get_string
buf.clear(0x141, 1, 2)
p buf.get_string
puts buf.hexdump(0, 10, 4)
[-> { buf.hexdump(0, 1, 0) }, -> { buf.get_string(-1) }, -> { buf.clear(0, 11) },
 -> { buf.and!(IO::Buffer.new(0)) }, -> { buf.xor!(buf.slice(2, 2)) }].each do |f|
  f.call
rescue => e
  puts ""#{e.class}: #{e.message}""
end
s = +'Hello'
t = IO::Buffer.for(s, &:transfer)
s.freeze
begin
  t.set_string('J')
rescue => e
  puts ""#{e.class}: #{e.message}""
end
", @"
false
7
""0120123456""
7
""0123456456""
""0AA3456456""
0x00000000  30 41 41 33 0AA3
0x00000004  34 35 36 34 4564
0x00000008  35 36       56
ArgumentError: Width must be at least 1!
ArgumentError: Offset can't be negative!
ArgumentError: The given offset is bigger than the buffer size!
IO::Buffer::MaskError: Zero-length mask given!
IO::Buffer::MaskError: Mask overlaps source buffer!
IO::Buffer::AccessError: Buffer is not writable!
");
        }

        /// <summary>
        /// IO.read, .readlines, .foreach, .write, .binwrite and .binread take the file's name through MRI's FilePathValue (#to_path,
        /// #to_str): an Integer is a TypeError, not a descriptor (File.write(1, 'x') wrote to standard output); a negative offset is
        /// reported before the name, a negative length after it.
        /// </summary>
        public void IO_ClassReadPathValue1() {
            TestOutput(@"
require 'ruby4'
def t
  p yield
rescue => e
  puts ""#{e.class}: #{e.message}""
end
path = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_iopath_#{$$}"")
File.write(path, ""a\nb\n"")
o = Object.new
o.define_singleton_method(:to_path) { path }
begin
  t { File.read(1) }
  t { IO.read(1) }
  t { File.read(1.5) }
  t { IO.readlines(1) }
  t { File.readlines(1) }
  t { IO.foreach(1) { } }
  t { IO.foreach(1).class }
  t { File.binread(1) }
  t { File.write(1, ""x"") }
  t { IO.binwrite(1, ""x"") }
  t { IO.read(1, -1) }
  t { IO.read(o) }
  t { IO.readlines(o) }
  t { IO.foreach(o).to_a }
  t { IO.binread(o, 1) }
  t { File.write(o, ""c"") }
  t { File.read(path) }
ensure
  File.delete(path)
end
", @"
TypeError: no implicit conversion of Integer into String
TypeError: no implicit conversion of Integer into String
TypeError: no implicit conversion of Float into String
TypeError: no implicit conversion of Integer into String
TypeError: no implicit conversion of Integer into String
TypeError: no implicit conversion of Integer into String
Enumerator
TypeError: no implicit conversion of Integer into String
TypeError: no implicit conversion of Integer into String
TypeError: no implicit conversion of Integer into String
TypeError: no implicit conversion of Integer into String
""a\nb\n""
[""a\n"", ""b\n""]
[""a\n"", ""b\n""]
""a""
1
""c""
");
        }

        /// <summary>
        /// IO#read_nonblock with nothing to read leaves its buffer as it was, raising or not: MRI's io_getpartial sets the buffer's
        /// length only once read(2) has answered. Data replaces it, and the end of the stream and a length of 0 empty it; a frozen
        /// buffer is refused first. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReadNonblockKeepsBuffer1() {
            TestOutput(@"
require 'ruby4'
r, w = IO.pipe
buf = +""keep""
p r.read_nonblock(5, buf, exception: false), buf
begin
  r.read_nonblock(5, buf)
rescue IO::WaitReadable => e
  p e.class, buf
end
w << ""hi""
p r.read_nonblock(5, buf), buf
p r.read_nonblock(0, buf), buf
w.close
buf = +""keep""
p r.read_nonblock(5, buf, exception: false), buf
p((IO.pipe[0].read_nonblock(1, ""keep"".freeze, exception: false) rescue $!.class))
", @"
:wait_readable
""keep""
IO::EAGAINWaitReadable
""keep""
""hi""
""hi""
""""
""""
nil
""""
FrozenError
");
        }

        /// <summary>
        /// Unix: File.open of a path with a `..' component opens what open(2) reaches, as MRI's rb_sysopen does: `sub/..' with no
        /// sub is ENOENT, `here/..' with a file here is ENOTDIR, and `link/..' leads out of the directory the link points at.
        /// Errors name the path as written. Expected output is CRuby 4.0's.
        /// </summary>
        public void File_OpenParentComponents1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
dir = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_parent_#{$$}"")
Dir.mkdir(dir)
begin
  Dir.chdir(dir) do
    File.write(""here"", ""hi"")
    Dir.mkdir(""real"")
    Dir.mkdir(""real/inner"")
    File.write(""real/x"", ""deep"")
    File.symlink(""real/inner"", ""link"")
    [""./sub/../here"", ""here/../here"", ""sub/../new""].each do |path|
      begin
        File.open(path, ""a"") { }
        puts ""opened #{path}""
      rescue SystemCallError => e
        puts ""#{e.class}: #{e.message.sub(' @ rb_sysopen', '')}""
      end
    end
    p File.read(""link/../x"")
    File.write(""link/../made"", ""m"")
    p File.exist?(""real/made""), File.exist?(""made""), File.exist?(""new"")
  end
ensure
  Dir.glob(""#{dir}/**/*"").sort.reverse.each { |f| File.symlink?(f) || File.file?(f) ? File.delete(f) : Dir.rmdir(f) }
  Dir.rmdir(dir)
end
", @"
Errno::ENOENT: No such file or directory - ./sub/../here
Errno::ENOTDIR: Not a directory - here/../here
Errno::ENOENT: No such file or directory - sub/../new
""deep""
true
false
false
");
        }

        /// <summary>
        /// Unix: Dir.exist? is File.directory? (rb_file_directory_p): stat(2) of the path as written, so `sub/..' with no sub is
        /// false and `link/..' is the link target's parent, or fstat(2) of an IO. Expected output is CRuby 4.0's.
        /// </summary>
        public void Dir_ExistParentComponents1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
dir = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_direxist_#{$$}"")
Dir.mkdir(dir)
begin
  Dir.chdir(dir) do
    File.open(""here"", ""w"") { |f| f.write(""hi"") }
    Dir.mkdir(""real"")
    Dir.mkdir(""real/inner"")
    File.open(""real/x"", ""w"") { |f| f.write(""deep"") }
    File.symlink(""real/inner"", ""link"")
    p Dir.exist?(""sub/..""), Dir.exist?(""link/..""), Dir.exist?(""here"")
    File.open(""real"") { |d| p Dir.exist?(d) }
  end
ensure
  Dir.glob(""#{dir}/**/*"").sort.reverse.each { |f| File.symlink?(f) || File.file?(f) ? File.delete(f) : Dir.rmdir(f) }
  Dir.rmdir(dir)
end
", @"
false
true
false
true
");
        }

        /// <summary>
        /// Unix: a directory opened through a path with a '..' component reads as any directory does, Errno::EISDIR,
        /// as MRI's io_fread and io_fillbuf say, not the IOError of a FileStream around its descriptor.
        /// </summary>
        public void File_OpenDirectoryParentComponents1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
dir = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_dotdot_dir_#{$$}"")
Dir.mkdir(dir)
begin
  Dir.chdir(dir) do
    Dir.mkdir(""real"")
    %w[real real/.. real/../real].each do |path|
      File.open(path) do |f|
        [:read, :gets].each do |m|
          begin
            f.send(m)
          rescue SystemCallError => e
            puts ""#{path} #{m}: #{e.class}: #{e.message.sub(/ @ \w+ - (fd:\d+ )?/, ' - ')}""
          end
        end
      end
    end
  end
ensure
  Dir.rmdir(""#{dir}/real"")
  Dir.rmdir(dir)
end
", @"
real read: Errno::EISDIR: Is a directory - real
real gets: Errno::EISDIR: Is a directory - real
real/.. read: Errno::EISDIR: Is a directory - real/..
real/.. gets: Errno::EISDIR: Is a directory - real/..
real/../real read: Errno::EISDIR: Is a directory - real/../real
real/../real gets: Errno::EISDIR: Is a directory - real/../real
");
        }

        /// <summary>
        /// Unix: File.realpath takes `..' where it stands, after what comes before it is resolved (MRI's realpath(3), then
        /// realpath_rec): `link/..' leaves the directory the link points at, `sub/..' needs a sub, and `file/../file' resolves.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void File_RealpathParentComponents1() {
            // (macOS has no Posix.IsAvailable: realpath there expands the path as text and resolves no link)
            if (Environment.OSVersion.Platform == PlatformID.Win32NT || OperatingSystem.IsMacOS()) {
                return;
            }
            TestOutput(@"
require 'ruby4'
dir = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_realpath_#{$$}"")
Dir.mkdir(dir)
begin
  Dir.chdir(dir) do
    root = File.realpath(""."")
    File.open(""here"", ""w"") { |f| f.write(""hi"") }
    Dir.mkdir(""real"")
    Dir.mkdir(""real/inner"")
    File.open(""real/x"", ""w"") { |f| f.write(""deep"") }
    File.symlink(""real/inner"", ""link"")
    show = ->(label, &b) do
      r = begin
        b.call.sub(root, ""."")
      rescue SystemCallError => e
        e.class
      end
      puts ""#{label}: #{r}""
    end
    show.(""link/../x"") { File.realpath(""link/../x"") }
    show.(""here/../here"") { File.realpath(""here/../here"") }
    show.(""sub/../here"") { File.realpath(""sub/../here"") }
    show.(""here/nope"") { File.realpath(""here/nope"") }
    show.(""base link"") { File.realpath(""../x"", ""link"") }
    show.(""realdirpath"") { File.realdirpath(""link/../new"") }
  end
ensure
  Dir.glob(""#{dir}/**/*"").sort.reverse.each { |f| File.symlink?(f) || File.file?(f) ? File.delete(f) : Dir.rmdir(f) }
  Dir.rmdir(dir)
end
", @"
link/../x: ./real/x
here/../here: ./here
sub/../here: Errno::ENOENT
here/nope: Errno::ENOTDIR
base link: ./real/x
realdirpath: ./real/new
");
        }

        /// <summary>
        /// Linux: Thread#native_thread_id is the thread's gettid(), the id /proc/self/task lists (the main thread's is the
        /// process id), and Thread#name= names the native thread, which a thread that has ended no longer has (CRuby's
        /// TestThread#test_thread_name_native and #test_thread_name_after_join). Expected output is CRuby 4.0's.
        /// </summary>
        public void Thread_NativeIdAndName1() {
            if (!OperatingSystem.IsLinux()) {
                return;
            }
            TestOutput(@"
require 'ruby4'
p Thread.new { Thread.main.native_thread_id }.value == Process.pid
p Thread.current.native_thread_id == Process.pid
t = Thread.start { sleep }
sleep 0.001 until t.stop?
t.name = ""foo""
p File.read(""/proc/self/task/#{t.native_thread_id}/comm"").chomp
t.kill.join
p t.native_thread_id
tid = nil
t1 = Thread.new { tid = Thread.current.native_thread_id }
t1.join
sleep 0.001 while File.exist?(""/proc/self/task/#{tid}"")
q = Thread::Queue.new
t2 = Thread.new { q.pop }
sleep 0.001 until t2.stop?
t1.name = ""bar""
p File.read(""/proc/self/task/#{t2.native_thread_id}/comm"").chomp == ""bar""
q << nil
t2.join
", @"
true
true
""foo""
nil
false
");
        }

        /// <summary>
        /// Linux: a link whose target is not there while the link itself can be stat'ed resolves to the link, as in MRI's
        /// realpath_rec (its fallback): /proc/PID/fd/N of a pipe reads "pipe:[1234]", and File.realpath of /dev/fd/N gives
        /// /proc/PID/fd/N rather than ENOENT. Expected output is CRuby 4.0's.
        /// </summary>
        public void File_RealpathPipeDescriptor1() {
            if (!OperatingSystem.IsLinux()) {
                return;
            }
            TestOutput(@"
require 'ruby4'
IO.pipe do |r, _w|
  path = ""/dev/fd/#{r.fileno}""
  p File.pipe?(path)
  puts File.realpath(path).sub(""/#{$$}/"", ""/PID/"").sub(/\d+\z/, ""N"")
  puts File.realdirpath(path).sub(""/#{$$}/"", ""/PID/"").sub(/\d+\z/, ""N"")
  puts File.realpath(""/proc/self/fd/#{r.fileno}"").sub(""/#{$$}/"", ""/PID/"").sub(/\d+\z/, ""N"")
end
", @"
true
/proc/PID/fd/N
/proc/PID/fd/N
/proc/PID/fd/N
");
        }

        /// <summary>
        /// Unix: an error from opening a file names rb_sysopen, the C function MRI names (rb_syserr_fail_path_in): ENOENT, EISDIR,
        /// EEXIST, ENOTDIR, from File.open, File.new, IO.read and IO.copy_stream. Expected output is CRuby 4.0's.
        /// </summary>
        public void File_OpenErrorMessages1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
dir = File.join(ENV[""TMPDIR""] || ""/tmp"", ""ir_sysopen_#{$$}"")
Dir.mkdir(dir)
begin
  Dir.chdir(dir) do
    File.open(""mine"", ""w"") { |f| f.write(""x"") }
    Dir.mkdir(""adir"")
    show = ->(&b) do
      b.call
      puts ""ok""
    rescue SystemCallError => e
      puts ""#{e.class}: #{e.message} (#{e.errno})""
    end
    show.() { File.open(""nope"") }
    show.() { File.open(""adir"", ""w"") }
    show.() { File.open(""mine"", ""wx"") }
    show.() { File.new("""") }
    show.() { File.open(""mine/x"", ""w"") }
    show.() { IO.read(""nope"") }
    show.() { IO.copy_stream(""nope"", ""mine"") }
    p Errno::ENOENT.new(""x"").message, Errno::ENOENT.new(""x"", ""f"").message
  end
ensure
  Dir.glob(""#{dir}/**/*"").sort.reverse.each { |f| File.file?(f) ? File.delete(f) : Dir.rmdir(f) }
  Dir.rmdir(dir)
end
", @"
Errno::ENOENT: No such file or directory @ rb_sysopen - nope (2)
Errno::EISDIR: Is a directory @ rb_sysopen - adir (21)
Errno::EEXIST: File exists @ rb_sysopen - mine (17)
Errno::ENOENT: No such file or directory @ rb_sysopen -  (2)
Errno::ENOTDIR: Not a directory @ rb_sysopen - mine/x (20)
Errno::ENOENT: No such file or directory @ rb_sysopen - nope (2)
Errno::ENOENT: No such file or directory @ rb_sysopen - nope (2)
""No such file or directory - x""
""No such file or directory @ f - x""
");
        }

        /// <summary>
        /// The message of an error from opening a file or a directory names the path in the path's own encoding, as MRI's
        /// rb_syserr_fail_path writes it ([ruby-dev:45279], CRuby's TestIO_M17N#test_error_nonascii and
        /// TestDir_M17N#test_error_nonascii). Expected output is CRuby 4.0's.
        /// </summary>
        public void File_OpenErrorPathEncoding1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  Dir.chdir(d) do
    [""あ"".encode(""sjis""), ""ÿ"".encode(""iso-8859-1""), ""あ"".encode(""euc-jp""), ""あ""].each do |path|
      [-> { File.open(path) }, -> { Dir.open(path) }, -> { open(path) }].each do |f|
        f.call
      rescue SystemCallError => e
        p [e.class, e.message.encoding, e.message.b.end_with?(path.b)]
      end
    end
  end
end
", @"
[Errno::ENOENT, #<Encoding:Windows-31J>, true]
[Errno::ENOENT, #<Encoding:Windows-31J>, true]
[Errno::ENOENT, #<Encoding:Windows-31J>, true]
[Errno::ENOENT, #<Encoding:ISO-8859-1>, true]
[Errno::ENOENT, #<Encoding:ISO-8859-1>, true]
[Errno::ENOENT, #<Encoding:ISO-8859-1>, true]
[Errno::ENOENT, #<Encoding:EUC-JP>, true]
[Errno::ENOENT, #<Encoding:EUC-JP>, true]
[Errno::ENOENT, #<Encoding:EUC-JP>, true]
[Errno::ENOENT, #<Encoding:UTF-8>, true]
[Errno::ENOENT, #<Encoding:UTF-8>, true]
[Errno::ENOENT, #<Encoding:UTF-8>, true]
");
        }

        /// <summary>
        /// A stream that converts what it reads hands its converter what MRI's transcoder would read at a time: a UTF-16 high
        /// surrogate with the unit after it, a UTF-32 unit, a UTF-8 sequence with the byte that breaks it off. An invalid one fails
        /// with MRI's error and readagain bytes, and what comes out as more than one character (invalid: :replace) is read a
        /// character at a time. With only a newline decorator, a UTF-8 character cut short by the end of the stream is read a
        /// byte at a time (CRuby's TestIO_M17N#test_getc_invalid3, #test_getc_newlineconv_invalid,
        /// #test_read_utf16le_invalid_surrogate_split_across_reads). Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_GetcConvertedInvalid1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
path = File.join(Dir.tmpdir, ""ir_getc_invalid_#{$$}"")
read = ->(mode) do
  a = []
  File.open(path, mode) do |f|
    loop do
      c = f.getc rescue (a << [$!.error_bytes, $!.readagain_bytes]; next)
      break unless c
      a << c.b
    end
  end
  p a
end
[[""UTF-16LE"", ""\x42\x30\x00\xd8\x46\x30\x00\xdc\x3d\xd8\x00\xde\x00\xd8""], [""UTF-16BE"", ""\x30\x42\xd8\x00\x30\x46\xd8\x3d\xde\x00\xd8""],
 [""UTF-32LE"", ""\x42\x30\x00\x00\x00\xd8\x00\x00\x41\x00\x00""]].each do |enc, data|
  File.binwrite(path, data)
  read.(""rb:#{enc}:UTF-8"")
end
[""\xE3\x81"", ""\xE3\x81a""].each do |data|
  File.binwrite(path, data)
  [""rt:UTF-8"", ""r:UTF-8"", ""rt:UTF-8:EUC-JP""].each { |mode| read.(mode) }
end
File.binwrite(path, ""\x00\xD8\x41\x00\x42\x00\x0a\x00C\x00"")
File.open(path, ""rb:UTF-16LE:UTF-8"") do |f|
  begin; f.gets; rescue => e; p e, e.error_bytes, e.readagain_bytes; end
  p f.gets, f.gets
end
File.binwrite(path, ""\xE3\x81ab"")
File.open(path, ""r:UTF-8:EUC-JP"", invalid: :replace) { |f| p f.getc, f.getc, f.getc }
File.binwrite(path, ""\x00\xD8\x46\x30\x41\x00"")
File.open(path, ""rb:UTF-16LE:UTF-8"", invalid: :replace) { |f| p f.each_char.map(&:b) }
File.delete(path)
", @"
[""\xE3\x81\x82"", [""\x00\xD8"", ""F0""], ""\xE3\x81\x86"", [""\x00\xDC"", nil], ""\xF0\x9F\x98\x80"", [""\x00\xD8"", nil]]
[""\xE3\x81\x82"", [""\xD8\x00"", ""0""], ""\xE3\x81\x86"", ""\xF0\x9F\x98\x80"", [""\xD8"", nil]]
[""\xE3\x81\x82"", [""\x00\xD8\x00\x00"", nil], [""A\x00\x00"", nil]]
[""\xE3"", ""\x81""]
[""\xE3\x81""]
[[""\xE3\x81"", nil]]
[""\xE3"", ""\x81"", ""a""]
[""\xE3"", ""\x81"", ""a""]
[[""\xE3\x81"", ""a""], ""a""]
#<Encoding::InvalidByteSequenceError: ""\x00\xD8"" followed by ""A\x00"" on UTF-16LE>
""\x00\xD8""
""A\x00""
""AB\n""
""C""
""?""
""a""
""b""
[""\xEF\xBF\xBD"", ""\xE3\x81\x86"", ""A""]
");
        }

        /// <summary>
        /// A universal newline stream that reads a stateful encoding (ISO-2022-JP) turns its "\r\n" and "\r" into "\n" as any
        /// other, where the decorator's String#gsub on the dummy encoding's text raised Encoding::CompatibilityError (CRuby's
        /// TestIO_M17N#test_read_mode). Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_UniversalNewlineStatefulEncoding1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
path = File.join(Dir.tmpdir, ""ir_iso2022jp_newline_#{$$}"")
File.binwrite(path, ""a\rb\r\nc\n\e$B\x42\x22\e(B"")
%w[rt:iso-2022-jp:euc-jp rb:iso-2022-jp:euc-jp rt:iso-2022-jp:utf-8].each do |m|
  open(path, m) { |f| s = f.read; p [s.encoding, s.b] }
end
open(path, ""rt:iso-2022-jp:euc-jp"") { |f| p f.gets, f.gets, f.gets, f.gets }
open(path, ""rt:iso-2022-jp:euc-jp"") { |f| a = []; while c = f.getc; a << c; end; p a }
File.delete(path)
", @"
[#<Encoding:EUC-JP>, ""a\nb\nc\n\xC2\xA2""]
[#<Encoding:EUC-JP>, ""a\rb\r\nc\n\xC2\xA2""]
[#<Encoding:UTF-8>, ""a\nb\nc\n\xE8\x94\xB5""]
""a\n""
""b\n""
""c\n""
""\x{C2A2}""
[""a"", ""\n"", ""b"", ""\n"", ""c"", ""\n"", ""\x{C2A2}""]
");
        }

        /// <summary>
        /// An escaped character in a bracket expression is that character: "[a\-c]" is 'a', '-' and 'c', not the range
        /// a-c, and an escaped '!' does not negate (CRuby's TestFnmatch#test_escape).
        /// </summary>
        public void File_FnmatchEscapedInBracket1() {
            TestOutput(@"
p File.fnmatch('[a\-c]', '-'), File.fnmatch('[a\-c]', 'a'), File.fnmatch('[a\-c]', 'c'), File.fnmatch('[a\-c]', 'b')
p File.fnmatch('[a-c]', 'b'), File.fnmatch('[\!a]', '!'), File.fnmatch('[\!a]', 'b'), File.fnmatch('[!a]', 'b')
p File.fnmatch('[a\-c]', '-', File::FNM_NOESCAPE), File.fnmatch('[a\-c]', 'b', File::FNM_NOESCAPE)
", @"
true
true
true
false
true
true
false
true
false
true
");
        }

        /// <summary>
        /// File.fnmatch reads its pattern as a C string: a NUL in it is an ArgumentError (CRuby's TestFnmatch#test_nullchar).
        /// </summary>
        public void File_FnmatchNullPattern1() {
            TestOutput(@"
begin
  File.fnmatch(""a\0z"", ""a"")
rescue ArgumentError => e
  p e.message
end
begin
  File.fnmatch(""a"", ""a\0z"")
rescue ArgumentError => e
  p e.message
end
", @"
""string contains null byte""
""path name contains null byte""
");
        }

        /// <summary>
        /// A conversion error in a read leaves what follows the bad bytes to be read next, as MRI's read buffer keeps it: read and
        /// gets raise, and the next one answers the rest; what came before the error is gone. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReadAfterConversionError1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
path = File.join(Dir.tmpdir, ""ir_invalid_read_#{$$}.txt"")
begin
  File.binwrite(path, ""あい\x80うえ\n2\n"")
  open(path, ""r:utf-8:euc-jp"") { |f| (f.read rescue p [$!.class, $!.error_bytes]); p f.read }
  open(path, ""r:utf-8:euc-jp"") { |f| (f.gets rescue p [$!.class, $!.error_bytes]); p f.gets, f.gets }
  File.binwrite(path, ""a�b"")
  open(path, ""r:utf-8:euc-jp"", invalid: :replace) { |f| (f.read rescue p $!.class); p f.read }
  open(path, ""r:utf-8:euc-jp"", undef: :replace) { |f| p f.read }
ensure
  File.delete(path)
end
", @"
[Encoding::InvalidByteSequenceError, ""\x80""]
""\x{A4A6}\x{A4A8}\n2\n""
[Encoding::InvalidByteSequenceError, ""\x80""]
""\x{A4A6}\x{A4A8}\n""
""2\n""
Encoding::UndefinedConversionError
""b""
""a?b""
");
        }

        /// <summary>
        /// IO#read of a length past an Int32 that the host's memory could hold reads, as CRuby's does once io_setstrbuf has
        /// made room for it; only a stream with more left than a string holds is the NoMemoryError. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReadLongLength1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
r, w = IO.pipe
w.write ""foo\nbar""
w.close
p r.read(2**31)
path = File.join(Dir.tmpdir, ""ir_bigread_#{$$}.txt"")
File.write(path, ""abc"")
p File.open(path) { |f| f.read(2**32 + 5) }
p File.open(path) { |f| f.read(2**31 - 1) }
p File.open(path) { |f| f.read(2**32, +"""") }
File.delete(path)
", @"
""foo\nbar""
""abc""
""abc""
""abc""
");
        }

        /// <summary>
        /// IO.sysopen of a directory asks open(2) for the access the mode names: for writing (File::WRONLY, File::RDWR, "w", "r+")
        /// it raises Errno::EISDIR "Is a directory @ rb_sysopen - path", as MRI does, where it handed back a read-only descriptor;
        /// read-only it still answers a descriptor. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_SysopenDirectoryForWriting1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) { return; }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  { ""WRONLY"" => File::WRONLY, ""RDWR"" => File::RDWR, ""WRONLY|CREAT"" => File::WRONLY | File::CREAT, ""w"" => ""w"", ""r+"" => ""r+"",
    ""RDONLY"" => File::RDONLY, ""r"" => ""r"" }.each do |label, mode|
    r = (IO.sysopen(d, mode) rescue $!)
    if r.is_a?(Integer)
      p [label, :fd]
      IO.for_fd(r).close
    else
      p [label, r.class, r.message.sub(d, ""DIR"")]
    end
  end
end
", @"
[""WRONLY"", Errno::EISDIR, ""Is a directory @ rb_sysopen - DIR""]
[""RDWR"", Errno::EISDIR, ""Is a directory @ rb_sysopen - DIR""]
[""WRONLY|CREAT"", Errno::EISDIR, ""Is a directory @ rb_sysopen - DIR""]
[""w"", Errno::EISDIR, ""Is a directory @ rb_sysopen - DIR""]
[""r+"", Errno::EISDIR, ""Is a directory @ rb_sysopen - DIR""]
[""RDONLY"", :fd]
[""r"", :fd]
");
        }

        /// <summary>
        /// A converting read that fails gives back all the bytes it read and did not use, however many: after getbyte set up the push-back
        /// room, a read past an invalid byte followed by 64K more raised IOError "ungetbyte failed" in place of the conversion error, and
        /// the rest was lost. A program's own #ungetbyte of as much is still refused. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReadAfterConversionErrorLong1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  path = File.join(d, ""f"")
  File.binwrite(path, ""A\xFF"".b + ""x"" * 65536)
  File.open(path, ""r:UTF-8:UTF-16LE"") do |f|
    p f.getbyte
    p((f.read rescue $!.class))
    r = f.read
    p r.bytesize, r.encoding, r[0, 2]
  end
  File.binwrite(path, ""A\xFFbc"".b)
  File.open(path, ""r:UTF-8:UTF-16LE"") do |f|
    p f.getbyte, (f.read rescue $!.class), f.read
  end
  File.binwrite(path, ""abc"")
  File.open(path, ""r:UTF-8:UTF-16LE"") { |f| p f.read }
  File.open(path) do |f|
    f.getbyte
    p((f.ungetbyte(""y"" * 65536) rescue $!))
  end
end
", @"
65
Encoding::InvalidByteSequenceError
131072
#<Encoding:UTF-16LE>
""xx""
65
Encoding::InvalidByteSequenceError
""bc""
""abc""
#<IOError: ungetbyte failed>
");
        }

        /// <summary>
        /// A write pipe whose reader is gone, with nothing written to it, flushes, closes and is
        /// reopened onto without an error, as MRI's empty buffer is; a copy of STDERR reopened onto
        /// it takes the pipe's mode and raises Errno::EPIPE rather than SIGPIPE (CRuby's
        /// TestPipe#test_stdout_epipe). With bytes written the flush and the close still say
        /// EPIPE.
        /// </summary>
        public void IO_EpipeAfterReopen1() {
            TestOutput(@"
require 'ruby4'
r, w = IO.pipe
r.close
o = STDERR.dup
o.reopen(w)
begin
  o.print ""foo\n""
rescue => e
  p e.class
end
o.close
w.close
p :closed
r, w = IO.pipe
w.sync = false
w.write ""foo""
r.close
[-> { w.flush }, -> { w.close }].each { |f| f.call rescue p $!.class }
r, w = IO.pipe
w.write_nonblock ""x""
w.syswrite ""y""
r.close
w.flush
w.close
p :quiet
", @"
Errno::EPIPE
:closed
Errno::EPIPE
Errno::EPIPE
:quiet
");
        }

        /// <summary>
        /// O_NOFOLLOW refuses a symbolic link with ELOOP, as open(2) does (CRuby's TestIO#test_nofollow).
        /// </summary>
        public void File_OpenNoFollow1() {
            // File::NOFOLLOW is not defined on Windows (as in CRuby, which has no O_NOFOLLOW there)
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  Dir.chdir(d) do
    File.write(""f"", ""x"")
    File.symlink(""f"", ""l"")
    File.open(""f"", File::RDONLY | File::NOFOLLOW) { |f| p f.read }
    begin
      File.open(""l"", File::RDONLY | File::NOFOLLOW)
    rescue SystemCallError => e
      p e.message
    end
  end
end
", @"
""x""
""Too many levels of symbolic links @ rb_sysopen - l""
");
        }

        /// <summary>
        /// O_NOFOLLOW is for the open it is given to: a File opened or reopened with it and then reopened by path alone
        /// follows a symbolic link, as MRI's rb_io_reopen does (its fmode keeps no such flag).
        /// </summary>
        public void File_ReopenNoFollow1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  Dir.chdir(d) do
    File.write(""f"", ""x\n"")
    File.write(""g"", ""y\n"")
    File.symlink(""g"", ""l"")
    io = File.open(""f"")
    io.reopen(""f"", File::RDONLY | File::NOFOLLOW)
    io.reopen(""l"")
    p io.read
    io.close
    c = File.open(""f"")
    c.close
    c.reopen(""f"", File::RDONLY | File::NOFOLLOW)
    c.reopen(""l"")
    p c.read
    c.close
    File.open(""f"", File::RDONLY | File::NOFOLLOW) do |f|
      f.reopen(""l"")
      p f.read
    end
  end
end
", @"
""y\n""
""y\n""
""y\n""
");
        }

        /// <summary>
        /// IO#read(n, buffer) leaves the buffer as it was when Thread#kill ends the read while it
        /// waits (CRuby's TestIO#test_read_buffer_error); a frozen buffer is still refused first.
        /// </summary>
        public void IO_ReadBufferKilled1() {
            TestOutput(@"
r, w = IO.pipe
s = +""xxx""
t = Thread.new { r.read(2, s) }
Thread.pass until t.stop?
t.kill
t.join
p s
w.write ""abc""
p r.read(2, s), s
begin
  r.read(1, """".freeze)
rescue FrozenError => e
  p e.class
end
p r.read(1)
", @"
""xxx""
""ab""
""ab""
FrozenError
""c""
");
        }

        /// <summary>
        /// puts to a $stdout whose #write takes one argument hands it the line and its end one at a
        /// time, with MRI's deprecation warning under -w (rb_io_writev; TestIO#test_puts_old_write).
        /// </summary>
        public void IO_PutsOldWrite1() {
            TestOutput(@"
require 'ruby4'
capture = +""""
def capture.write(str) = self << str
$VERBOSE = true
Warning[:deprecated] = true
log = +""""
def log.write(*s) = concat(*s)
$stderr = log
$stdout = capture
puts ""hey""
puts ""there\n""
$stdout = STDOUT
$stderr = STDERR
p capture
puts log.lines.map { |l| l.sub(/\A.*?warning: /, """") }
", @"
""hey\nthere\n""
"""".write is outdated interface which accepts just one argument
");
        }

        /// <summary>
        /// File.fnmatch of a path whose encoding is incompatible with the pattern's is false; under
        /// FNM_EXTGLOB MRI's fnmatch_brace refuses a non-ASCII alternative with FNM_NOMATCH, which
        /// ruby_brace_expand counts as a match (CRuby's TestFnmatch#test_unmatched_encoding).
        /// </summary>
        public void File_FnMatchIncompatibleEncoding1() {
            TestOutput(@"
path = ""\u{3042}""
eucjp = path.encode(""EUC-JP"")
ascii = ""a"".encode(""US-ASCII"")
p File.fnmatch(eucjp, path)
p File.fnmatch(eucjp, path, File::FNM_CASEFOLD)
p File.fnmatch(ascii, path)
p File.fnmatch(""{*,#{eucjp}}"", path, File::FNM_EXTGLOB)
p File.fnmatch(""{x,#{eucjp}}"", path, File::FNM_EXTGLOB)
p File.fnmatch(""{x,y}"".encode(""EUC-JP""), path, File::FNM_EXTGLOB)
p File.fnmatch(""*"", path)
p File.fnmatch(path, path)
", @"
false
false
false
true
true
false
true
true
");
        }

        /// <summary>
        /// File.fnmatch? under FNM_EXTGLOB matches a non-ASCII path's bytes in the encoding of a pattern of another
        /// encoding (MRI's fnmatch_brace): a BINARY "?" is one byte of a UTF-8 "\u00E9". Expected output is CRuby 4.0's.
        /// </summary>
        public void File_FnMatchBinaryPattern1() {
            TestOutput(@"
e = ""\u00e9""
p File.fnmatch(""?"".b, e, File::FNM_EXTGLOB), File.fnmatch(""??"".b, e, File::FNM_EXTGLOB)
p File.fnmatch(""{?,x}"".b, e, File::FNM_EXTGLOB), File.fnmatch(""{??,x}"".b, e, File::FNM_EXTGLOB)
p File.fnmatch(""*"".b, e, File::FNM_EXTGLOB), File.fnmatch(""?"".b, e), File.fnmatch(""??"".b, e)
p File.fnmatch(""?"".dup.force_encoding(""EUC-JP""), e, File::FNM_EXTGLOB), File.fnmatch(""??"".dup.force_encoding(""EUC-JP""), e, File::FNM_EXTGLOB)
", @"
false
true
false
true
true
true
false
true
false
");
        }

        /// <summary>
        /// File#path answers the bytes the file was opened with, even where the name the system was asked for came from
        /// them read as UTF-8 ("\xC2\xA1" in ISO-8859-1 opens "\u00A1"), from which the string's own encoding would make
        /// other bytes. Expected output is CRuby 4.0's.
        /// </summary>
        public void File_PathKeepsOpenedBytes1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |dir|
  Dir.chdir(dir) do
    File.write(""\u00A1"", ""x"")
    n = ""\xC2\xA1"".dup.force_encoding(""ISO-8859-1"")
    File.open(n) { |f| p f.path.encoding, f.path.bytes, f.read }
    File.open(""\xC2\xA1"".dup.force_encoding(""EUC-JP"")) { |f| p f.path.encoding, f.path.bytes }
    p File.new(n).to_path.bytes
  end
end
", @"
#<Encoding:ISO-8859-1>
[194, 161]
""x""
#<Encoding:EUC-JP>
[194, 161]
[194, 161]
");
        }

        /// <summary>
        /// A converting #getc with invalid: :replace replaces a UTF-8 sequence that a byte breaks off and reads the
        /// character that byte starts whole, not as a sequence the end of the input cut short. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_GetcReplaceBrokenSequence1() {
            TestOutput(@"
require 'ruby4'
require 'tempfile'
Tempfile.create(""getc"") do |t|
  [""\xE3\x81\xC3\xA9x"", ""\xE3\x81ax"", ""\xE3\x81\xE3\x81a"", ""\xE3\x81\xC3""].each do |s|
    File.binwrite(t.path, s.b)
    File.open(t.path, ""r:UTF-8:UTF-16LE"", invalid: :replace) { |f| a = []; while c = f.getc; a << c.encode(""UTF-8"").ord; end; p a }
  end
  File.binwrite(t.path, ""\xE3\x81\xC3\xA9"".b)
  File.open(t.path, ""r:UTF-8:UTF-16LE"") { |f| begin; f.getc; rescue => e; p e.message; end; p f.getc.encode(""UTF-8"").ord }
end
", @"
[65533, 233, 120]
[65533, 97, 120]
[65533, 65533, 97]
[65533, 65533]
""\""\\xE3\\x81\"" followed by \""\\xC3\"" on UTF-8""
233
");
        }

        /// <summary>
        /// A converting #getc of ISO-2022-JP answers a character of a two-byte set as soon as it has it, without waiting
        /// for the byte after it: on a pipe whose writer waits for that answer it would never come. Expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void IO_GetcIso2022JPPipe1() {
            TestOutput(@"
require 'ruby4'
r, w = IO.pipe
r.set_encoding(""ISO-2022-JP:UTF-8"")
w.write(""\e$B\x23\x30"".b)
w.flush
t = Thread.new { r.getc }
p t.join(5)&.value&.ord
w.write(""\x23\x31\e(Bz"")
w.close
p [r.getc, r.getc, r.getc].map { |c| c&.ord }
", @"
65296
[65297, 122, nil]
");
        }

        /// <summary>
        /// Signal.list's names are the interned frozen strings, the same objects on every call
        /// (CRuby's TestSignal#test_signal_list_dedupe_keys).
        /// </summary>
        public void Signal_ListKeysInterned1() {
            TestOutput(@"
a = Signal.list.keys
b = Signal.list.keys
p a.zip(b).all? { |x, y| x.equal?(y) }
p a.all?(&:frozen?)
", @"
true
true
");
        }

        /// <summary>
        /// #readpartial and #read_nonblock answer only what the read buffer holds when it holds
        /// something, and a look-ahead of a pipe (#getc, #eof?) fills the buffer with what the
        /// pipe has, as MRI's io_fillbuf does (CRuby's TestReadPartial#test_with_stdio).
        /// </summary>
        public void IO_ReadpartialBuffered1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
r, w = IO.pipe
w << ""abc\ndef\n""
p r.gets
w << ""ghi\n""
p r.readpartial(2)
p r.readpartial(4096)
p r.getc
w << ""jkl""
p r.readpartial(100)
w << ""mn""
p r.eof?
w << ""op""
p r.read_nonblock(100)
w << ""qr""
p r.getc
r.ungetc(""Z"")
w << ""st""
p r.readpartial(100)
p r.readpartial(100)
", @"
""abc\n""
""de""
""f\n""
""g""
""hi\n""
false
""jklmn""
""o""
""Zpqr""
""st""
");
        }

        /// <summary>
        /// The buffer given to #read, #readpartial or #sysread is locked while the read waits, so
        /// another thread changing it gets MRI's RuntimeError (CRuby's TestIO#test_read_lock,
        /// test_sysread_locktmp [ruby-dev:45297]).
        /// </summary>
        public void IO_ReadBufferLocked1() {
            TestOutput(@"
require 'ruby4'
r, w = IO.pipe
[[:read, 5], [:readpartial, 5], [:sysread, 5]].each do |m, n|
  s = +""buf""
  t = Thread.new { r.__send__(m, n, s) }
  Thread.pass until t.stop?
  begin
    s.replace("""")
  rescue RuntimeError => e
    p e.message
  end
  w.write ""foobar""
  p t.value, s
  r.read_nonblock(100, exception: false)
end
", @"
""can't modify string; temporarily locked""
""fooba""
""fooba""
""can't modify string; temporarily locked""
""fooba""
""fooba""
""can't modify string; temporarily locked""
""fooba""
""fooba""
");
        }

        /// <summary>
        /// A LoadError for a name that is not ASCII is in the name's encoding, message and #path
        /// alike (CRuby's TestRequire#test_require_nonascii [ruby-core:31915]).
        /// </summary>
        public void Require_NonAsciiLoadErrorEncoding1() {
            TestOutput(@"
require 'ruby4'
[""\u{221e}"", ""\x82\xa0"".dup.force_encoding(""cp932""), ""\xff"".b].each do |path|
  begin
    require path
  rescue LoadError => e
    p e.message.encoding, e.message.end_with?(path), e.path.encoding, e.path == path
  end
end
", @"
#<Encoding:UTF-8>
true
#<Encoding:UTF-8>
true
#<Encoding:Windows-31J>
true
#<Encoding:Windows-31J>
true
#<Encoding:BINARY (ASCII-8BIT)>
true
#<Encoding:BINARY (ASCII-8BIT)>
true
");
        }

        /// <summary>
        /// A ""~"" in $LOAD_PATH is expanded with the HOME of the moment (CRuby's
        /// TestRequire#test_require_changed_home [ruby-core:47970]).
        /// </summary>
        public void Require_HomeInLoadPath1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  Dir.mkdir(File.join(d, ""a""))
  File.write(File.join(d, ""ir_home_feature1.rb""), ""p 1"")
  File.write(File.join(d, ""a"", ""ir_home_feature2.rb""), ""p 2"")
  home = ENV[""HOME""]
  $:.unshift(""~"")
  begin
    ENV[""HOME""] = d
    p require(""ir_home_feature1"")
    ENV[""HOME""] = File.join(d, ""a"")
    p require(""ir_home_feature2"")
  ensure
    ENV[""HOME""] = home
    $:.shift
  end
end
", @"
1
true
2
true
");
        }

        /// <summary>
        /// STDIN.reopen points descriptor 0 at the new file, so a child reads it too, and reads
        /// from it afresh after an earlier file reached its end (CRuby's
        /// TestProcess#test_argv0_noarg, which runs a child with STDIN reopened).
        /// </summary>
        public void IO_ReopenStandardInput1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  a = File.join(d, ""a"")
  File.write(a, ""l1\nl2\n"")
  b = File.join(d, ""b"")
  File.write(b, ""m1\n"")
  old = STDIN.dup
  begin
    STDIN.reopen(a)
    p STDIN.gets
    STDIN.reopen(File.open(b))
    p STDIN.gets, STDIN.gets
    STDIN.reopen(a)
    p IO.popen(""cat"", &:read)
  ensure
    STDIN.reopen(old)
    old.close
  end
end
", @"
""l1\n""
""m1\n""
nil
""l1\nl2\n""
");
        }

        /// <summary>
        /// Spawn's redirections are checked as MRI's check_exec_redirect and check_exec_fds check
        /// them, with MRI's messages (CRuby's TestProcess#test_execopts_redirect_fd,
        /// test_execopts_popen, test_execopts_popen_stdio, test_execopts_duplex_io).
        /// </summary>
        public void Process_SpawnRedirectChecks1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
def t
  yield
  puts ""ok""
rescue ArgumentError, Errno::ENOENT => e
  puts ""#{e.class}: #{e.message}""
end
t { IO.popen([""echo bar""]) {} }
t { IO.popen([""echo"", ""qux"", STDOUT=>STDOUT]) {} }
t { IO.popen(""cat"", :out=>""/dev/null"") {} }
t { IO.popen(""cat"", ""w"", :in=>""/dev/null"") {} }
t { IO.popen(""cat"", ""r+"") { |d| system(""true"", d=>STDOUT) } }
t { IO.popen(""cat"", ""r+"") { |d| system(""true"", STDOUT=>d) } }
t { Process.wait Process.spawn(""true"", 1=>Process) }
t { Process.wait Process.spawn(""true"", [Process]=>1) }
t { Process.wait Process.spawn(""true"", [1, STDOUT]=>2) }
t { Process.wait Process.spawn(""true"", -1=>2) }
t { Process.wait Process.spawn(""true"", :out=>:foo) }
t { Process.wait Process.spawn(""true"", :out=>[:child, :err]) }
t { Process.wait Process.spawn(""true"", Object.new=>2) }
t { Process.wait Process.spawn(""true"", 1=>""/dev/null"", [1]=>""/dev/null"") }
t { IO.popen([""sh"", ""-c"", ""echo err >&2"", :out=>[:child, :err], :err=>""/dev/null""]) { |io| p io.read } }
", @"
Errno::ENOENT: No such file or directory - echo bar
ArgumentError: fd 1 specified twice
ArgumentError: fd 1 specified twice
ArgumentError: fd 0 specified twice
ArgumentError: duplex IO redirection
ArgumentError: duplex IO redirection
ArgumentError: wrong exec redirect action
ArgumentError: wrong exec redirect
ArgumentError: fd 1 specified twice
ArgumentError: negative file descriptor
ArgumentError: wrong exec redirect symbol: foo
ArgumentError: child fd 2 is not redirected
ArgumentError: wrong exec option
ArgumentError: fd 1 specified twice
ArgumentError: fd 1 specified twice
");
        }

        /// <summary>
        /// A chain of [:child, fd] redirections comes down to the descriptor at its end, whatever
        /// order they are given in; the :chdir of a child happens after its redirections, so a file
        /// one creates is there when the directory is not; and an Array or a String argument is
        /// never asked for #to_hash (CRuby's TestProcess#test_execopts_redirect_dup2_child,
        /// test_execopts_after_chdir_failure, test_to_hash_on_arguments).
        /// </summary>
        public void Process_SpawnChildChainChdir1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |d|
  out = File.join(d, ""out"")
  Process.wait spawn(""sh"", ""-c"", ""printf err >&2; printf out"", STDOUT=>out, STDERR=>[:child, 3], 3=>[:child, 4], 4=>[:child, STDOUT])
  p File.read(out)
  begin
    Process.spawn(""pwd"", out: File.join(d, ""child.out""), chdir: File.join(d, ""notexist""))
  rescue Errno::ENOENT => e
    p e.message.end_with?(""/notexist""), File.exist?(File.join(d, ""child.out""))
  end
  begin
    Process.spawn(""ir_no_such_command"", chdir: File.join(d, ""notexist""))
  rescue Errno::ENOENT => e
    p e.message.end_with?(""/notexist"")
  end
end
Dir.mktmpdir do |d|
  log = File.join(d, ""log"")
  Process.wait spawn(""sh"", ""-c"", ""printf o; printf e >&2"", [:out, :err] => [:child, 3], 3 => [log, ""w""])
  p File.read(log)
  [{[:out, :err] => [:child, 2]}, {[:out, :err] => [:child, 1]}].each do |opts|
    begin
      spawn(""true"", opts)
    rescue ArgumentError => e
      p e.message
    end
  end
  begin
    exec(""true"", chdir: log)
  rescue SystemCallError => e
    p e.class
  end
end
class Array; def to_hash; raise ""Array#to_hash""; end; end
class String; def to_hash; raise ""String#to_hash""; end; end
p system([""true"", ""true""], ""-e"", """")
o = Object.new
def o.to_hash; {""IR_SPAWN_TEST"" => ""x""}; end
p IO.popen([o, ""sh"", ""-c"", ""echo $IR_SPAWN_TEST""], &:read)
p((IO.popen([o, ""echo $IR_SPAWN_TEST""], &:read) rescue $!.class))
", @"
""errout""
true
true
true
""oe""
""cyclic child fd redirection from 2""
""cyclic child fd redirection from 1""
Errno::ENOTDIR
true
""x\n""
Errno::ENOENT
");
        }

        /// <summary>
        /// :uid and :gid name a user or group by number or name; a child can be started as the
        /// ids this process has (CRuby's TestProcess#test_execopts_uid, test_execopts_gid).
        /// </summary>
        public void Process_SpawnUidGid1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
p system(""true"", uid: Process.uid, gid: Process.gid)
begin
  system(""true"", uid: ""no-such-user-here"")
rescue ArgumentError => e
  p e.message
end
begin
  system(""true"", gid: Object.new)
rescue TypeError => e
  p e.message
end
", @"
true
""can't find user for no-such-user-here""
""no implicit conversion of Object into Integer""
");
        }

        /// <summary>
        /// CRuby on Windows is built without setuid and setgid, and refuses :uid and :gid whatever
        /// they name (rb_execarg_addopt), rather than start the child as this process.
        /// </summary>
        public void Process_SpawnUidGidWindows1() {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
[{uid: 0}, {gid: Process.gid}].each do |opts|
  begin
    system(""cmd"", ""/c"", ""exit"", opts)
  rescue NotImplementedError => e
    p e.message
  end
end
", @"
""uid option is unimplemented on this machine""
""gid option is unimplemented on this machine""
");
        }

        /// <summary>
        /// A spawned child's standard streams are made blocking, and the flag belongs to the open
        /// file the parent's end shares, so a pipe end given to a child as its STDOUT is blocking
        /// afterwards (MRI's run_exec_dup2; CRuby's TestIO#test_nonblock of a child).
        /// </summary>
        public void Process_SpawnStandardBlocking1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'io/nonblock'
r, w = IO.pipe
p w.nonblock?
Process.wait spawn(""true"", out: w)
p w.nonblock?
p r.nonblock?
", @"
true
false
true
");
        }

        /// <summary>
        /// Process.setproctitle takes a C string, as MRI's StringValueCStr does (CRuby's
        /// TestRubyOptions#test_setproctitle).
        /// </summary>
        public void Process_SetProcTitleNullByte1() {
            TestOutput(@"
p((Process.setproctitle(""hello\0"") rescue $!))
p((Process.setproctitle(""a\0"".encode(""UTF-16LE"")) rescue $!))
p Process.setproctitle(""ok"")
", @"
#<ArgumentError: string contains null byte>
#<ArgumentError: string contains null char>
""ok""
");
        }

        /// <summary>
        /// STDIN reopened onto a descriptor opened "r+" can be written to, as dup2(2) makes it in MRI; it kept the console
        /// stream that only reads and raised Errno::EBADF (CRuby's TestIO_M17N#test_stdin_external_encoding_with_reopen).
        /// Reopened again onto another file it reads that file from its start, not from where the first one's stream was.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReopenStdinReadWrite1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
path = File.join(Dir.tmpdir, ""ir_stdin_reopen_#{$$}"")
saved = STDIN.dup
f = File.open(path, ""w+"")
STDIN.reopen(IO.new(f.fileno, ""r+"", autoclose: false))
STDIN.write ""あ""
STDIN.flush
File.write(path + ""b"", ""hello"")
g = File.open(path + ""b"")
STDIN.reopen(g)
p STDIN.read
STDIN.reopen(saved)
g.close
f.rewind
p f.read.b
f.close
File.delete(path, path + ""b"")
", @"
""hello""
""\xE3\x81\x82""
");
        }

        /// <summary>
        /// #reopen onto a #dup of the same file that was seeked elsewhere reads from where the dup was: asking this IO's
        /// own stream for its handle, which seeks the shared offset back to where that stream was, came after the source's
        /// offset had been put right, and the reopened IO read from the start. STDIN's stream of descriptor 0 the same.
        /// Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_ReopenSeekedDup1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |tmp|
  path = File.join(tmp, ""f"")
  File.write(path, ""abcdef"")
  f = File.open(path, ""r+"")
  g = f.dup
  g.seek(3)
  f.reopen(g)
  p f.read(1)
  saved = STDIN.dup
  h = File.open(path, ""r+"")
  STDIN.reopen(h)
  d = STDIN.dup
  d.seek(2)
  STDIN.reopen(d)
  p STDIN.read(1)
  STDIN.reopen(saved)
  [f, g, h, d].each(&:close)
end
", @"
""d""
""c""
");
        }

        /// <summary>
        /// Read-ahead that a pipe or socket cannot give back is kept to be read after a #write or a #flush, as MRI keeps
        /// it for an FMODE_DUPLEX stream: a socket's #getbyte, which fills the buffer, and then a #write raised, seeking.
        /// A pipe that is not duplex loses it at its first #flush, and keeps it after that (MRI's io_unread). Expected
        /// output is CRuby 4.0's.
        /// </summary>
        public void IO_UnseekableReadAheadKept1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'socket'
r, w = IO.pipe
w.write ""abc""; w.flush
p r.getc
r.ungetc ""x""
r.flush
p((r.read_nonblock(10) rescue $!.class))
w.write ""def""; w.flush
p r.getc
r.flush
p r.read_nonblock(10)
a, b = UNIXSocket.pair
a.write ""ab""
p b.getbyte
b.flush
p b.read_nonblock(10)
a.write ""cd""
p b.getbyte
b.write ""x""
p a.readpartial(10)
p b.getbyte
", @"
""a""
IO::EAGAINWaitReadable
""d""
""ef""
97
""b""
99
""x""
100
");
        }

        /// <summary>
        /// io/nonblock answers a standard stream from the kernel's O_NONBLOCK, and #nonblock= set only a remembered value
        /// for one, so STDOUT.nonblock = true was followed by a false #nonblock?. Expected output is CRuby 4.0's.
        /// </summary>
        public void IO_NonblockStandardStream1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'io/nonblock'
before = STDERR.nonblock?
STDERR.nonblock(true) { STDOUT.puts STDERR.nonblock? }
p STDERR.nonblock? == before
", @"
true
true
");
        }

        /// <summary>
        /// Off Windows a file name is bytes, which MRI tags with the filesystem encoding (the default external one, BINARY
        /// included) without converting them, and takes as they are whatever the encoding of the string naming a file
        /// (CRuby's TestDir_M17N#test_filename_utf8_raw_jp_name and #test_filename_as_bytes_extutf8). Expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void Dir_RawFileNameBytes1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |dir|
  File.write(File.join(dir, ""\u00a1""), """")
  verbose, $VERBOSE = $VERBOSE, nil
  saved = Encoding.default_external
  begin
    %w[ASCII-8BIT EUC-JP ISO-8859-1].each do |e|
      Encoding.default_external = e
      names = Dir.children(dir)
      p [e, names.map(&:b), names.map(&:encoding), Encoding.find(""filesystem"")]
      p File.exist?(File.join(dir, ""\xC2\xA1"".dup.force_encoding(e)))
    end
  ensure
    Encoding.default_external = saved
    $VERBOSE = verbose
  end
  p File.exist?(File.join(dir, ""\xC2\xA1"".dup.force_encoding(""euc-jp"")))
end
", @"
[""ASCII-8BIT"", [""\xC2\xA1""], [#<Encoding:BINARY (ASCII-8BIT)>], #<Encoding:BINARY (ASCII-8BIT)>]
true
[""EUC-JP"", [""\xC2\xA1""], [#<Encoding:EUC-JP>], #<Encoding:EUC-JP>]
true
[""ISO-8859-1"", [""\xC2\xA1""], [#<Encoding:ISO-8859-1>], #<Encoding:ISO-8859-1>]
true
true
");
        }

        /// <summary>
        /// A backtrace frame names its file as the path layer hands the name out (RubyContext.EncodePath): under a BINARY
        /// default external encoding a file named "\u3042.rb" is its UTF-8 bytes, where converting the name to BINARY had no
        /// character for U+3042 and caller, __dir__ and the backtrace of an error raised there failed. Expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void Dir_RawFileNameFrames1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |dir|
  $dir = File.realpath(dir)
  File.write(File.join($dir, ""\u3042.rb""), <<~'RUBY')
    $r = [caller(0, 1)[0].b.include?(""\u3042.rb"".b), __dir__ == $dir, (raise 'x' rescue $!.backtrace[0].b.include?(""\u3042.rb"".b))]
  RUBY
  verbose, $VERBOSE = $VERBOSE, nil
  saved = Encoding.default_external
  begin
    %w[ASCII-8BIT ISO-8859-1].each do |e|
      Encoding.default_external = e
      load File.join($dir, ""\u3042.rb"")
      p $r
    end
  ensure
    Encoding.default_external = saved
    $VERBOSE = verbose
  end
end
", @"
[true, true, true]
[true, true, true]
");
        }
    }
}
