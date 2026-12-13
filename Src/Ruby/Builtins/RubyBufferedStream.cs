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
using System.Diagnostics;
using System.IO;
using IronRuby.Runtime;
using Microsoft.Scripting.Utils;

namespace IronRuby.Builtins {
    /// <summary>
    /// Not thread-safe.
    /// </summary>
    public class RubyBufferedStream : Stream {
        private readonly Stream/*!*/ _stream;

        // read buffer [...xxxxxxx...]
        //                 ^      ^
        //           read pos     stream pos
        private byte[] _buffer;
        private int _defaultBufferSize;

        // the position of the first buffered byte in buffer
        private int _bufferStart;          

        // the number of buffered bytes
        private int _bufferCount;

        // the number of bytes pushed back by ungetc:
        private int _pushedBackCount;

        private bool _pushBackPreservesPosition;

        // MRI's rbuf.capa: how many bytes the read buffer holds, unread and pushed back together.
        // It is IO_RBUF_CAPA_MIN once anything was read, or the first #ungetc's length when that
        // is longer and came first; 0 until then. Past it #ungetc raises, so that pushing back in
        // a loop fails instead of growing the buffer forever.
        private int _pushBackCapacity;
        private const int MinPushBackCapacity = 8192;

        // Whether something was written since the last flush or seek. Writes go straight to the
        // underlying stream, but MRI would still hold them in its write buffer, and that is what
        // IO#syswrite and IO#sysseek warn about.
        private bool _writePending;
        private bool _writeFlushFailed;

        // Whether the stream was read since the last seek or write (HasReadAheadInMri).
        private bool _readSinceSeek;

        // Whether a stream that cannot seek has had its read-ahead discarded once (FlushRead):
        // MRI marks it FMODE_DUPLEX then, and keeps what it reads ahead from that point on.
        private bool _keepsReadAhead;

        // IO#timeout: the IO whose timeout bounds a read or a write that has to wait for the
        // underlying stream; null when it has none.
        private RubyIO _timeoutOwner;

        private const byte CR = (byte)'\r';
        private const byte LF = (byte)'\n';

        public RubyBufferedStream(Stream/*!*/ stream)
            : this(stream, false) {
        }
        
        public RubyBufferedStream(Stream/*!*/ stream, bool pushBackPreservesPosition)
            : this(stream, pushBackPreservesPosition, 0x1000) {
        }

        public RubyBufferedStream(Stream/*!*/ stream, bool pushBackPreservesPosition, int bufferSize) {
            ContractUtils.RequiresNotNull(stream, "stream");
            ContractUtils.Requires(bufferSize > 0, "bufferSize", "Buffer size must be positive.");

            _stream = stream;
            _defaultBufferSize = bufferSize;
            _pushBackPreservesPosition = pushBackPreservesPosition;
        }

        public bool WritePending {
            get { return _writePending; }
        }

        public bool WriteFlushFailed {
            get { return _writeFlushFailed; }
        }

        public Stream/*!*/ BaseStream {
            get { return _stream; }
        }

        internal RubyIO TimeoutOwner {
            get { return _timeoutOwner; }
            set { _timeoutOwner = value; }
        }

        private int BaseRead(byte[]/*!*/ buffer, int offset, int count) {
            _readSinceSeek = true;
            var owner = _timeoutOwner;
            if (owner == null || count == 0) {
                return _stream.Read(buffer, offset, count);
            }
            owner.WaitForStream(true);
            try {
                return _stream.Read(buffer, offset, count);
            } catch (TimeoutException) {
                throw owner.CreateTimeoutError();
            }
        }

        /// <summary>
        /// Whether MRI's read buffer would hold something here. MRI fills its buffer with what a
        /// file has whenever it reads, where this one reads as little as it is asked for; so
        /// the answer is that a seekable stream was read since it was last positioned, and has
        /// not been read to its end. What MRI does when it gives its read-ahead back (io_unread)
        /// depends on it.
        /// </summary>
        public bool HasReadAheadInMri {
            get { return _readSinceSeek && _stream.CanSeek && PeekByte(0) != -1; }
        }

        /// <summary>
        /// MRI has given its read-ahead back (io_unread: before a seek, a #pos, a write or a
        /// flush), and has none until it reads again.
        /// </summary>
        public void ReadAheadGivenBack() {
            _readSinceSeek = false;
        }

        private void BaseWrite(byte[]/*!*/ buffer, int offset, int count) {
            var owner = _timeoutOwner;
            if (owner == null || count == 0) {
                _stream.Write(buffer, offset, count);
                return;
            }
            owner.WaitForStream(false);
            try {
                _stream.Write(buffer, offset, count);
            } catch (TimeoutException) {
                throw owner.CreateTimeoutError();
            }
        }

        public bool DataBuffered {
            get { return _bufferCount > 0; }
        }

        /// <summary>
        /// Whether the buffer holds what MRI's would: bytes read ahead from the stream, or any
        /// bytes at all of a pipe, socket or terminal, whose look-aheads fill the buffer as MRI's
        /// do (UnseekableFillCount). Bytes only pushed back into a file's buffer are not: MRI's
        /// would hold the file's next block behind them.
        /// </summary>
        public bool HoldsWhatMriBuffers {
            get { return _bufferCount > 0 && (ReadAheadCount > 0 || !StreamCanSeek); }
        }

        private int LoadBuffer(int count) {
            Debug.Assert(_bufferCount + count <= (_buffer != null ? _buffer.Length : _defaultBufferSize));

            int bytesRead;
            if (_buffer == null) {
                Debug.Assert(_bufferCount == 0 && _bufferStart == 0);
                _buffer = new byte[_defaultBufferSize];
                if (_pushBackCapacity == 0) {
                    _pushBackCapacity = MinPushBackCapacity;
                }
            } else if (_bufferStart + _bufferCount + count > _buffer.Length) {
                // shift left:
                Buffer.BlockCopy(_buffer, _bufferStart, _buffer, 0, _bufferCount);
                _bufferStart = 0;
            }

            // the buffered bytes start at _bufferStart: the new ones go right after them
            bytesRead = BaseRead(_buffer, _bufferStart + _bufferCount, count);
            _bufferCount += bytesRead;
            return bytesRead;
        }

        private void ConsumeBuffered(int count) {
            _bufferCount -= count;
            _pushedBackCount -= Math.Min(_pushedBackCount, count);
            if (_bufferCount == 0) {
                _bufferStart = 0;
            } else {
                _bufferStart += count;
            }
        }
        
        private int ReadAheadCount {
            get { return _bufferCount - _pushedBackCount; }
        }

        /// <summary>
        /// MRI's io_ungetbyte: whether count more bytes fit in the read buffer beside those
        /// already there; IOError "ungetbyte failed" if not.
        /// </summary>
        public void RequirePushBackRoom(int count) {
            if (_pushBackCapacity == 0) {
                _pushBackCapacity = Math.Max(count, MinPushBackCapacity);
            }
            if (_pushBackCapacity < _bufferCount + count) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateIOError("ungetbyte failed"));
            }
        }

        public void PushBack(byte b) {
            if (_bufferStart > 0) {
                _buffer[--_bufferStart] = b;
            } else if (_buffer != null) {
                Utils.InsertAt(ref _buffer, _bufferCount, 0, b, 1);
            } else {
                _buffer = new byte[_defaultBufferSize];
                _buffer[0] = b;
            }
            _pushedBackCount++;
            _bufferCount++;
        }

        public override long Position {
            get {
                // TODO: this seems to be bug in MRI: you can read(0); ungetc(x); at the beginning of a stream, yet
                // you can't do ungetc(x) at the beginning of the stream.
                // (see http://redmine.ruby-lang.org/issues/show/1909)
                if (_pushBackPreservesPosition) {
                    // MRI counts pushed back bytes as unread, even past the start: after
                    // getc and ungetc the position is back where it was, and ungetc("xy") at
                    // the very start reports -2.
                    return _stream.Position - _bufferCount;
                } else {
                    return Math.Max(_stream.Position - _bufferCount, 0);
                }
            }
            set {
                ContractUtils.Requires(value >= 0, "value", "Value must be positive");
                Seek(value, SeekOrigin.Begin);
            }
        }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                _buffer = null;
                _bufferCount = _bufferStart = _pushedBackCount = 0;
                _stream.Dispose();
            }

            base.Dispose(disposing);
        }

        public override long Seek(long pos, SeekOrigin origin) {
            if (origin == SeekOrigin.Current) {
                if (_pushBackPreservesPosition) {
                    // MRI's io_unread gives the whole read buffer back to the file, what #ungetc
                    // put in front of it included, so the position is the one #pos reports. A
                    // buffer reaching back past the start of the file is not given back at all
                    // (its lseek fails), and the position stays where the file is.
                    long back = _bufferCount;
                    if (_stream.CanSeek && _stream.Position < back) {
                        back = 0;
                    }
                    pos -= back;
                } else {
                    origin = SeekOrigin.Begin;
                    pos += Position;
                }
            }

            // try seek first, it may fail and we shouldn't change the buffer if so:
            var result = _stream.Seek(pos, origin);

            // TODO: we might keep the buffered data if we seek within the buffered data (but not in pushed back data):
            // clear any buffer content (including ungetc):
            _bufferStart = _bufferCount = _pushedBackCount = 0;
            _writePending = false;
            _readSinceSeek = false;

            return result;
        }

        private void FlushRead() {
            // A pipe, socket or terminal cannot give its read-ahead back. MRI keeps it, to be read
            // after the write or the flush, for a stream it marks FMODE_DUPLEX - a socket, a popen
            // pipe that reads and writes - and for any other once an lseek of it has failed with
            // ESPIPE; that first failure discards it (io_unread). Seeking failed here, so a
            // socket's #getbyte, which fills the buffer, followed by a #write raised.
            if (_bufferCount > 0 && !StreamCanSeek) {
                if (_keepsReadAhead || _stream.CanRead && _stream.CanWrite) {
                    return;
                }
                _keepsReadAhead = true;
                _bufferStart = _bufferCount = _pushedBackCount = 0;
                return;
            }

            // Unwind cached data. Seek already reckons "current" from the position reads have
            // reached rather than from the one the underlying stream is at, so this asks to stay
            // where it is - subtracting the read-ahead here would take it off twice.
            if (ReadAheadCount > 0 || (_bufferCount > 0 && _pushBackPreservesPosition && _stream.CanSeek)) {
                Seek(0, SeekOrigin.Current);
            }

            _bufferStart = _bufferCount = _pushedBackCount = 0;
        }

        public override void Write(byte[]/*!*/ buffer, int offset, int count) {
            FlushRead();
            BaseWrite(buffer, offset, count);
            _writePending = true;
            _readSinceSeek = false;
        }

        public int WriteBytes(MutableString/*!*/ buffer, int offset, int count, bool preserveEndOfLines) {
            // TODO: this is not safe, we are passing an internal pointer to the byte[] content of MutableString to the Stream:
            byte[] bytes = buffer.SwitchToBytes().GetByteArrayChecked(ref offset, count);
            return WriteBytes(bytes, offset, count, preserveEndOfLines);
        }

        public int WriteBytes(byte[]/*!*/ buffer, int offset, int count, bool preserveEndOfLines) {
            ContractUtils.RequiresArrayRange(buffer.Length, offset, count, "offset", "count");
            FlushRead();
            // MRI gives its read-ahead back before it writes (HasReadAheadInMri).
            _readSinceSeek = false;

            // pending once something went out: a write that timed out (IO#timeout) left nothing
            if (preserveEndOfLines) {
                BaseWrite(buffer, offset, count);
                _writePending |= count > 0;
                return count;
            } else {
                // Text mode on Windows: every LF goes out as CR LF, in the same single write as the
                // bytes around it, as MRI's write buffer does it. Writing the CR and the LF as two
                // one-byte writes of their own let a reader at a pipe see a line end in "\r" with the
                // "\n" still to come; an MSYS reader such as Git Bash's grep, which drops the CR of a
                // CR LF it reads in one piece, then kept that CR and `ir -e 'puts 42' | grep -x 42`
                // failed now and then.
                int end = offset + count;
                int lineFeeds = 0;
                for (int k = offset; k < end; k++) {
                    if (buffer[k] == LF) {
                        lineFeeds++;
                    }
                }

                if (lineFeeds == 0) {
                    BaseWrite(buffer, offset, count);
                } else {
                    byte[] translated = new byte[count + lineFeeds];
                    int t = 0;
                    for (int k = offset; k < end; k++) {
                        if (buffer[k] == LF) {
                            translated[t++] = CR;
                        }
                        translated[t++] = buffer[k];
                    }
                    BaseWrite(translated, 0, translated.Length);
                }
                _writePending |= count > 0;
                return count + lineFeeds;
            }
        }

        public int PeekByte() {
            return PeekByte(0);
        }

        /// <summary>
        /// Peeks i-th byte. Assumes small <c>i</c>.
        /// </summary>
        private int PeekByte(int i) {
            Debug.Assert(i < (_buffer != null ? _buffer.Length : _defaultBufferSize));

            if (i >= _bufferCount) {
                LoadBuffer(Math.Max(i + 1 - _bufferCount, UnseekableFillCount()));
            }

            // end of stream:
            if (i >= _bufferCount) {
                return -1;
            }

            return _buffer[_bufferStart + i];
        }

        private byte ReadBufferByte() {
            Debug.Assert(_bufferCount > 0);
            var result = _buffer[_bufferStart];
            ConsumeBuffered(1);
            return result;
        }

        // TODO: read in full buffer (underlying FileStream will buffer it anyways)
        public override int ReadByte() {
            if (_bufferCount > 0) {
                // A byte that a look ahead loaded is one MRI has read ahead of; one that was
                // pushed back is not (HasReadAheadInMri).
                if (_pushedBackCount == 0) {
                    _readSinceSeek = true;
                }
                return ReadBufferByte();
            }
            // MRI's getbyte fills its read buffer (io_fillbuf), which sets the room #ungetbyte
            // has, even though the byte is read here without one.
            if (_pushBackCapacity == 0) {
                _pushBackCapacity = MinPushBackCapacity;
            }
            int fill = UnseekableFillCount();
            if (fill > 0) {
                LoadBuffer(fill);
                return _bufferCount > 0 ? ReadBufferByte() : -1;
            }
            if (_timeoutOwner != null) {
                var one = new byte[1];
                return BaseRead(one, 0, 1) == 1 ? one[0] : -1;
            }
            _readSinceSeek = true;
            return _stream.ReadByte();
        }

        /// <summary>
        /// How much a look-ahead of a pipe, socket or terminal asks for: all the room the buffer
        /// has, as MRI's io_fillbuf reads whatever the descriptor has ready (up to its buffer)
        /// when it needs one byte - so #getc and #eof? leave in the buffer what MRI's holds, and
        /// #readpartial and #read_nonblock, which answer only that, answer what MRI's do. Such
        /// a read waits no longer than a read of one byte. A file is read as little as asked,
        /// so that its position stays simple (HasReadAheadInMri); 0 for one.
        /// </summary>
        // Whether the stream can seek, false for one that cannot say (RubyPipe once threw from it).
        private bool StreamCanSeek {
            get {
                try {
                    return _stream.CanSeek;
                } catch (NotImplementedException) {
                    return false;
                } catch (NotSupportedException) {
                    return false;
                }
            }
        }

        private int UnseekableFillCount() {
            if (StreamCanSeek) {
                return 0;
            }
            return (_buffer != null ? _buffer.Length : _defaultBufferSize) - _bufferCount;
        }

        public override int Read(byte[]/*!*/ buffer, int offset, int count) {
            int c = Math.Min(_bufferCount, count);
            if (c > 0) {
                Buffer.BlockCopy(_buffer, _bufferStart, buffer, offset, c);
                ConsumeBuffered(c);
            }
            // what is buffered is answered without waiting for more
            return c + ((c > 0 && _timeoutOwner != null) ? 0 : BaseRead(buffer, offset + c, count - c));
        }

        /// <summary>
        /// Reads <paramref name="count"/> bytes from the stream and appends them to the given <paramref name="buffer"/>.
        /// If <paramref name="count"/> is <c>Int32.MaxValue</c> the stream is read to the end.
        /// Unless <paramref name="preserveEndOfLines"/> is set the line endings in the appended data are normalized to "\n".
        /// </summary>
        public int AppendBytes(MutableString/*!*/ buffer, int count, bool preserveEndOfLines) {
            ContractUtils.RequiresNotNull(buffer, "buffer");
            ContractUtils.Requires(count >= 0, "count");

            if (count == 0) {
                return 0;
            }

            bool readAll = count == Int32.MaxValue;

            buffer.SwitchToBytes();
            int initialBufferSize = buffer.GetByteCount();
            if (preserveEndOfLines) {
                AppendRawBytes(buffer, count);
            } else {
                // allocate 3 more bytes at the end for a backstop and possible LF:
                byte[] bytes = Utils.EmptyBytes;

                int done = initialBufferSize;
                bool eof;
                do {
                    AppendRawBytes(buffer, readAll ? 1024 : count);
                    int end = buffer.GetByteCount();
                    int bytesRead = end - done;
                    if (bytesRead == 0) {
                        break;
                    }

                    eof = bytesRead < count;

                    buffer.EnsureCapacity(end + 3);
                    int byteCount;
                    bytes = buffer.GetWritableByteArray(out byteCount);

                    if (bytes[end - 1] == CR && PeekByte(0) == LF) {
                        ReadByte();
                        bytes[end++] = LF;
                    }

                    // insert backstop:
                    bytes[end] = CR;
                    bytes[end + 1] = LF;

                    int last = IndexOfCrLf(bytes, done);
                    count -= last - done;
                    done = last;
                    while (last < end) {
                        int next = IndexOfCrLf(bytes, last + 2);
                        int chunk = next - last - 1;
                        Buffer.BlockCopy(bytes, last + 1, bytes, done, chunk);
                        done += chunk;
                        count -= chunk;
                        last = next;
                    }
                    buffer.Remove(done);
                } while (readAll || count > 0 && !eof);
            }

            if (readAll) {
                buffer.TrimExcess();
            }

            return buffer.GetByteCount() - initialBufferSize;
        }

        /// <summary>
        /// The bytes that are here already, up to count of them, and only when there are none
        /// a single read of at most count - which is what IO#readpartial is: it blocks only
        /// when there is nothing at all to hand back.
        /// </summary>
        public int AppendAvailableBytes(MutableString/*!*/ buffer, int count) {
            ContractUtils.RequiresNotNull(buffer, "buffer");
            if (count <= 0) {
                return 0;
            }

            buffer.SwitchToBytes();
            if (_bufferCount > 0) {
                int buffered = Math.Min(_bufferCount, count);
                buffer.Append(_buffer, _bufferStart, buffered);
                ConsumeBuffered(buffered);
                return buffered;
            }

            // MRI's read of what is available goes to the caller's buffer and reads nothing ahead
            // (HasReadAheadInMri).
            bool readSinceSeek = _readSinceSeek;
            var bytes = new byte[count];
            int read = BaseRead(bytes, 0, count);
            _readSinceSeek = readSinceSeek;
            if (read > 0) {
                buffer.Append(bytes, 0, read);
            }
            return read;
        }

        private void AppendRawBytes(MutableString/*!*/ buffer, int count) {
            Debug.Assert(count > 0);

            int remaining = count;

            if (_bufferCount > 0) {
                int c = Math.Min(_bufferCount, count);
                buffer.Append(_buffer, _bufferStart, c);
                ConsumeBuffered(c);
                remaining -= c;
            }

            if (count == Int32.MaxValue) {
                const int chunk = 1024;

                // When the stream can tell how much is left the string is sized for all of it up
                // front (and one byte more, so that the read that finds the end needs no room of
                // its own): growing it a chunk at a time copied everything read so far on each
                // doubling, and once more when the excess was trimmed off at the end.
                int done = buffer.GetByteCount();
                int expected = GetRemainingLength();
                bool sized = expected > 0 && expected < Int32.MaxValue - 1 - done;
                if (sized) {
                    buffer.EnsureCapacity(done + expected + 1);
                }

                int bytesRead;
                do {
                    // Read into all the room there is, and a chunk at least when there is none. A
                    // stream of unknown length is read in pieces of moderate size: a pipe hands
                    // back what it has anyway, and its stream may allocate as much as is asked for.
                    int free = buffer.Capacity - done;
                    AppendFromStream(buffer, sized && free > 0 ? free : Math.Min(Math.Max(free, chunk), MaxUnsizedChunk));
                    bytesRead = buffer.GetByteCount() - done;
                    done += bytesRead;
                    // read until the stream really ends: a short read is normal on a pipe,
                    // where the child may not have written the rest yet
                } while (bytesRead > 0);
            } else if (remaining > 0) {
                // Only for bytes the buffer did not have: a read of none from a socket still waits for
                // it to become readable, which kept `gets' then `read(n)' of what gets had already
                // buffered waiting for more data that might never come.
                AppendFromStream(buffer, remaining);
            }
        }

        // MRI's read of a number of bytes fills the caller's buffer from the descriptor once its
        // own is empty, and reads nothing ahead (HasReadAheadInMri): this is not a read to count.
        private void AppendFromStream(MutableString/*!*/ buffer, int count) {
            var owner = _timeoutOwner;
            if (owner == null) {
                buffer.Append(_stream, count);
                return;
            }
            owner.WaitForStream(true);
            try {
                buffer.Append(_stream, count);
            } catch (TimeoutException) {
                throw owner.CreateTimeoutError();
            }
        }

        private const int MaxUnsizedChunk = 0x10000;

        /// <summary>
        /// The number of bytes between the position of the underlying stream and its end, or -1
        /// if the stream doesn't know (it can't seek, or it is a file like those in /proc that
        /// reports no length).
        /// </summary>
        private int GetRemainingLength() {
            try {
                if (_stream.CanSeek) {
                    long remaining = _stream.Length - _stream.Position;
                    if (remaining > 0 && remaining < Int32.MaxValue) {
                        return (int)remaining;
                    }
                }
            } catch (Exception) {
                // Only a hint: a stream that can't answer (some throw from CanSeek itself, a pipe
                // throws NotImplementedException) is read the way one of unknown length is.
            }
            return -1;
        }

        private static int IndexOfCrLf(byte[]/*!*/ array, int i) {
            while (true) {
                if (array[i++] == CR && array[i] == LF) {
                    return i - 1;
                }
            }
        }

        public int ReadByteNormalizeEoln(bool preserveEndOfLines) {
            int first = ReadByte();
            if (first == '\r' && !preserveEndOfLines) {
                int second = PeekByte(0);
                if (second == '\n') {
                    return ReadByte();
                }
            }

            return first;
        }

        public int PeekByteNormalizeEoln(bool preserveEndOfLines) {
            int first = PeekByte(0);
            if (first == -1) {
                return -1;
            }

            if (first == '\r' && !preserveEndOfLines && PeekByte(1) == '\n') {
                return '\n';
            }

            return first;
        }

        public MutableString ReadLineOrParagraph(MutableString separator, RubyEncoding/*!*/ encoding, bool preserveEndOfLines, int limit) {
            ContractUtils.Requires(limit >= 0);

            if (limit == 0) {
                return MutableString.CreateEmpty();
            } else if (separator == null) {
                // The whole of what is left, in the stream's own encoding rather than as bytes.
                var result = MutableString.CreateBinary(encoding);
                if (AppendBytes(result, limit, preserveEndOfLines) == 0) {
                    return null;
                }
                if (limit != Int32.MaxValue) {
                    // A byte limit is relaxed while the last character is incomplete, by 16 bytes
                    // at most (extra_limit in io.c): gets(nil, 1) on "é" answers "é", not "\xC3".
                    for (int extra = 16; extra > 0 && EndsWithIncompleteCharacter(encoding, result); extra--) {
                        if (AppendBytes(result, 1, preserveEndOfLines) == 0) {
                            break;
                        }
                    }
                }
                return result;
            } else if (separator.StartsWith('\n') && separator.GetLength() == 1) {
                // The buffer-scanning reader has no way to stop part way through a line, so a
                // read with a byte limit goes through the general one.
                return limit == Int32.MaxValue
                    ? ReadLine(encoding, preserveEndOfLines, limit)
                    : ReadLine(separator, encoding, preserveEndOfLines, limit);
            } else if (separator.IsEmpty) {
                return ReadParagraph(encoding, preserveEndOfLines, limit);
            } else {
                return ReadLine(separator, encoding, preserveEndOfLines, limit);
            }
        }

        public MutableString ReadLine(RubyEncoding/*!*/ encoding, bool preserveEndOfLines, int limit) {
            // TODO: limit

            if (_bufferCount == 0) {
                if (LoadBuffer(_defaultBufferSize) == 0) {
                    return null;
                }
            }

            bool bufferResized = false;
            int lf = Array.IndexOf(_buffer, LF, _bufferStart, _bufferCount);
            while (lf < 0) {
                if (_bufferCount == _buffer.Length) {
                    Debug.Assert(_bufferStart == 0);
                    Array.Resize(ref _buffer, _buffer.Length << 1);
                    bufferResized = true;
                }

                // Only a read of nothing is the end of the stream. A pipe or a socket hands over
                // what it has so far, so a short read used to end the line there: a line longer
                // than the buffer that arrived in two writes came back as two lines.
                int s = _bufferCount;
                int loaded = LoadBuffer(_buffer.Length - _bufferCount);
                Debug.Assert(_bufferStart == 0);
                if (loaded == 0) {
                    return ConsumeLine(encoding, _bufferCount, _bufferCount, bufferResized);
                }

                lf = Array.IndexOf(_buffer, LF, s, _bufferCount - s);
            }

            int lineLength;
            int consume = lf + 1 - _bufferStart;
            if (!preserveEndOfLines && lf - 1 >= _bufferStart && _buffer[lf - 1] == CR) {
                _buffer[lf - 1] = LF;
                lineLength = consume - 1;
            } else {
                lineLength = consume;
            }

            return ConsumeLine(encoding, lineLength, consume, bufferResized);
        }

        private MutableString/*!*/ ConsumeLine(RubyEncoding/*!*/ encoding, int lineLength, int consume, bool bufferResized) {
            Debug.Assert(consume >= lineLength);
            Debug.Assert(consume <= _bufferCount);

            MutableString line;
            if (bufferResized || _bufferStart == 0 && !Utils.IsSparse(lineLength, _buffer.Length)) {
                Debug.Assert(_bufferStart == 0);
                line = new MutableString(_buffer, lineLength, encoding);

                if (_bufferCount > consume) {
                    var newBuffer = new byte[Math.Max(_defaultBufferSize, _bufferCount - consume)];
                    Buffer.BlockCopy(_buffer, consume, newBuffer, 0, _bufferCount - consume);
                    _buffer = newBuffer;
                } else {
                    _buffer = null;
                }

                // consume as if we kept the same buffer and then adjust start:
                ConsumeBuffered(consume);
                _bufferStart = 0;
            } else {
                line = MutableString.CreateBinary(encoding).Append(_buffer, _bufferStart, lineLength);
                ConsumeBuffered(consume);
            }
            return line;
        }

        public MutableString ReadParagraph(RubyEncoding/*!*/ encoding, bool preserveEndOfLines, int limit) {
            // A paragraph starts at its first line that is not empty: MRI swallows the newlines
            // before it as well as the ones after it.
            SkipNewlines(preserveEndOfLines);
            var result = ReadLine(MutableString.CreateAscii("\n\n"), encoding, preserveEndOfLines, limit);
            SkipNewlines(preserveEndOfLines);
            return result;
        }

        private void SkipNewlines(bool preserveEndOfLines) {
            int c;
            while ((c = PeekByteNormalizeEoln(preserveEndOfLines)) != -1) {
                if (c != '\n') {
                    break;
                }
                ReadByteNormalizeEoln(preserveEndOfLines);
            }
        }

        /// <summary>
        /// Whether the bytes end part way through a character, so that a byte limit that lands
        /// there has to be stretched to the end of that character - which is what MRI does, and
        /// why a limit of 2 can return three bytes.
        /// </summary>
        private static bool EndsWithIncompleteCharacter(RubyEncoding/*!*/ encoding, MutableString/*!*/ str) {
            int start, count;
            byte[] bytes = str.GetByteArray(out start, out count);
            return encoding.EndsInsideCharacter(bytes, start, count);
        }

        /// <summary>
        /// Whether the line read so far ends with the separator, and the separator begins a
        /// character of the line (MRI's rb_io_getline_0 checks rb_enc_left_char_head): in
        /// EUC-JP the bytes "\xA4\xA4" also turn up as the second half of one character and the
        /// first half of the next.
        /// </summary>
        private static bool EndsWithSeparator(MutableString/*!*/ str, byte[]/*!*/ sep, RubyEncoding/*!*/ encoding) {
            int boundary = 0;
            return EndsWithSeparator(str, sep, encoding, ref boundary);
        }

        /// <summary>
        /// EndsWithSeparator for a line that only grows, with a character boundary of it kept
        /// in <paramref name="boundary"/> from one call to the next, so that a long line with
        /// many false matches is not walked from its start for each of them.
        /// </summary>
        private static bool EndsWithSeparator(MutableString/*!*/ str, byte[]/*!*/ sep, RubyEncoding/*!*/ encoding, ref int boundary) {
            int start, count;
            byte[] bytes = str.GetByteArray(out start, out count);
            return new ReadOnlySpan<byte>(bytes, start, count).EndsWith(sep) &&
                encoding.IsCharacterBoundary(bytes, start, count, count - sep.Length, ref boundary);
        }

        public MutableString ReadLine(MutableString/*!*/ separator, RubyEncoding/*!*/ encoding, bool preserveEndOfLines, int limit) {
            byte[] sep = separator.ToByteArray();
            Debug.Assert(sep.Length > 0 && limit > 0);

            if (!preserveEndOfLines) {
                return ReadLineNormalizingEoln(sep, encoding, limit);
            }

            // The line is looked for in the read buffer, which is filled (and grown) until it holds
            // the separator, the limit, or the rest of the stream - rather than a byte at a time.
            if (_bufferCount == 0 && LoadBuffer(_buffer != null ? _buffer.Length : _defaultBufferSize) == 0) {
                return null;
            }

            // The number of buffered bytes already searched: no separator ends within them.
            int searched = 0;
            // A character boundary of the line before every separator candidate still to be
            // checked; candidates come in increasing order, so the line is walked once.
            int boundary = 0;
            while (true) {
                int window = Math.Min(_bufferCount, limit);

                // A separator that ends past the searched bytes may start up to sep.Length - 1 bytes before their end.
                int from = Math.Max(0, searched - (sep.Length - 1));
                int index = new ReadOnlySpan<byte>(_buffer, _bufferStart + from, window - from).IndexOf(sep);
                while (index >= 0 && !encoding.IsCharacterBoundary(_buffer, _bufferStart, window, from + index, ref boundary)) {
                    // the separator's bytes straddle two characters: look again past them
                    int next = new ReadOnlySpan<byte>(_buffer, _bufferStart + from + index + 1, window - from - index - 1).IndexOf(sep);
                    index = (next >= 0) ? index + 1 + next : -1;
                }
                if (index >= 0) {
                    int length = from + index + sep.Length;
                    return ConsumeLine(encoding, length, length, false);
                }

                if (window == limit) {
                    var result = ConsumeLine(encoding, limit, limit, false);

                    // MRI relaxes the limit a byte at a time while the last character is
                    // incomplete, but by 16 bytes at most (extra_limit in io.c).
                    for (int extra = 16; extra > 0 && EndsWithIncompleteCharacter(encoding, result); extra--) {
                        int b = ReadByte();
                        if (b == -1) {
                            break;
                        }
                        result.Append((byte)b);
                        if (EndsWithSeparator(result, sep, encoding)) {
                            break;
                        }
                    }
                    return result;
                }

                searched = window;
                if (_bufferCount == _buffer.Length) {
                    Debug.Assert(_bufferStart == 0);
                    Array.Resize(ref _buffer, _buffer.Length << 1);
                }

                // end of stream:
                if (LoadBuffer(_buffer.Length - _bufferCount) == 0) {
                    return ConsumeLine(encoding, _bufferCount, _bufferCount, false);
                }
            }
        }

        private MutableString ReadLineNormalizingEoln(byte[]/*!*/ sep, RubyEncoding/*!*/ encoding, int limit) {
            int b = ReadByteNormalizeEoln(false);
            if (b == -1) {
                return null;
            }

            int extraLimit = 16;
            MutableString result = MutableString.CreateBinary(encoding);
            int boundary = 0;

            do {
                result.Append((byte)b);

                if (b == sep[sep.Length - 1] && EndsWithSeparator(result, sep, encoding, ref boundary)) {
                    break;
                }

                if (result.GetByteCount() >= limit) {
                    // MRI relaxes the limit a byte at a time while the last character is
                    // incomplete, but by 16 bytes at most (extra_limit in io.c).
                    if (extraLimit == 0 || !EndsWithIncompleteCharacter(encoding, result)) {
                        break;
                    }
                    extraLimit--;
                }

                b = ReadByteNormalizeEoln(false);
            } while (b != -1);

            return result;
        }

        public override bool CanRead {
            get { return _stream.CanRead; }
        }

        public override bool CanSeek {
            get { return _stream.CanSeek; }
        }

        public override bool CanWrite {
            get { return _stream.CanWrite; }
        }

        public override void Flush() {
            FlushRead();
            try {
                _stream.Flush();
                _writePending = false;
                _writeFlushFailed = false;
            } catch {
                _writeFlushFailed = true;
                throw;
            }
        }

        public override long Length {
            get { return _stream.Length; }
        }

        public override void SetLength(long value) {
            _stream.SetLength(value);
        }
    }
}
