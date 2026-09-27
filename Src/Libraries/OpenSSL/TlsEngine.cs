/* ****************************************************************************
 *
 * Copyright (c) IronRuby contributors.
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution.
 *
 * ***************************************************************************/
#if FEATURE_CRYPTOGRAPHY && FEATURE_SYNC_SOCKETS

// TLS for OpenSSL::SSL::SSLSocket (client and server) and for puma's MiniSSL, on .NET's SslStream.
//
// The problem: Ruby's TLS API is non-blocking -- SSLSocket#accept_nonblock, #read_nonblock and
// #write_nonblock answer IO::WaitReadable / IO::WaitWritable, and puma's MiniSSL is an engine that
// is handed ciphertext and asked for plaintext, never touching a socket at all.  SslStream has no
// "would block" answer: its synchronous calls block in the socket, and its asynchronous ones wait
// for the stream under them however long that takes.
//
// The design: SslStream never sees the socket.  It runs over a TlsPipe, an in-memory duplex stream
// that this file controls, and only its *asynchronous* entry points are used for anything that
// reads (the handshake, reads).
//
//   * Outbound: everything SslStream writes lands in the pipe's output queue and the write completes
//     at once.  The queue is then sent to the socket without waiting (MiniSSL: handed to #extract).
//     Whatever the socket will not take stays queued, and the caller is told WaitWritable.
//   * Inbound: when SslStream asks the pipe for ciphertext, the pipe answers from what it already
//     has, or from the socket if the socket is readable right now.  If there is nothing, it hands
//     SslStream an incomplete task and remembers the request; SslStream's operation is now parked,
//     and the caller is told WaitReadable.  The next call (after the caller has waited for the
//     socket) completes that task with the bytes that arrived, and SslStream carries on from where
//     it stopped.  The completion runs SslStream's continuation inline on the calling thread (a
//     TaskCompletionSource without RunContinuationsAsynchronously; SslStream awaits with
//     ConfigureAwait(false)); if it ever runs elsewhere, Settle waits until the operation has either
//     finished or parked again, so the outcome is the same.
//   * One step is therefore: let SslStream run until it finishes or parks, send what it wrote, and
//     if it parked for input, feed it whatever is readable; repeat until finished, or until the
//     socket has nothing to read (WaitReadable) or cannot take what is queued (WaitWritable).
//     That is OpenSSL's SSL_ERROR_WANT_READ / SSL_ERROR_WANT_WRITE contract, and the Ruby layer
//     turns it into IO::WaitReadable / IO::WaitWritable or into a wait on the socket.
//   * Reads from the socket stop at TLS record boundaries (OpenSSL's behaviour without read-ahead):
//     one pull takes the 5-byte header, the next at most the rest of that record's body.  Ciphertext
//     that SslStream has not asked for stays in the kernel, so IO.select on the socket stays an
//     honest readiness test; the only bytes that can be ready without the socket showing readable
//     are decrypted ones held here, which is what SSLSocket#pending reports -- as with OpenSSL.
//   * A write that could not be sent in full is reported WaitWritable, and the retry (with the same
//     data, as OpenSSL requires) finishes sending it and returns the count -- the ciphertext is not
//     produced twice.
//
// Nothing here blocks; waiting is the Ruby layer's business (IO#wait_readable / #wait_writable, so
// Thread#raise, Thread#kill and IO#timeout work).  Nothing here is platform specific either: the
// socket is only polled and read/written without waiting, which .NET does the same way on Windows.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IronRuby.StandardLibrary.OpenSsl {

    /// <summary>
    /// The stream SslStream reads its ciphertext from and writes it to.  See the file header.
    /// </summary>
    public sealed class TlsPipe : Stream {
        // Guards everything inbound, and is what Settle waits on.
        internal readonly object Gate = new object();
        private readonly object _outGate = new object();
        private readonly Socket _socket;

        // Ciphertext handed in by Inject (memory mode) and not yet read by SslStream.
        private byte[] _in = new byte[0];
        private int _inStart, _inEnd;
        private bool _inEof;
        private Exception _inFailure;

        // Record framing of what is pulled from the socket.
        private readonly byte[] _header = new byte[5];
        private int _headerHave;
        private int _bodyLeft;

        // The read SslStream is parked on, if any.
        private TaskCompletionSource<int> _pending;
        private Memory<byte> _pendingBuffer;

        // Ciphertext written by SslStream and not yet sent / extracted.
        private byte[] _out = new byte[4096];
        private int _outStart, _outEnd;
        private bool _sentAny;

        // Inbound bytes kept for parsing the ClientHello (server side only).
        private MemoryStream _capture;

        /// <param name="socket">The socket to pull ciphertext from and push it to; null for an engine
        /// that is fed with Inject and drained with Extract.</param>
        public TlsPipe(Socket socket, bool captureHello) {
            _socket = socket;
            if (captureHello) {
                _capture = new MemoryStream();
            }
        }

        internal Socket Socket { get { return _socket; } }

        /// <summary>True while SslStream is parked on a read.</summary>
        internal bool Waiting {
            get { lock (Gate) { return _pending != null; } }
        }

        internal bool WaitingLocked {
            get { return _pending != null; }
        }

        #region Inbound

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default(CancellationToken)) {
            lock (Gate) {
                if (_pending != null) {
                    throw new InvalidOperationException("TlsPipe: overlapping reads");
                }
                int n = TryReadLocked(buffer.Span);
                if (n >= 0) {
                    return new ValueTask<int>(n);
                }
                _pending = new TaskCompletionSource<int>();
                _pendingBuffer = buffer;
                Monitor.PulseAll(Gate);
                return new ValueTask<int>(_pending.Task);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
            return ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
        }

        // SslStream is only ever driven through its asynchronous read path.  A synchronous read
        // would have to block, which is exactly what this class exists not to do.
        public override int Read(byte[] buffer, int offset, int count) {
            throw new NotSupportedException("TlsPipe is read asynchronously");
        }

        /// <summary>
        /// Up to destination.Length bytes of ciphertext: -1 when there are none yet, 0 at the end of
        /// the stream.
        /// </summary>
        private int TryReadLocked(Span<byte> destination) {
            if (destination.Length == 0) {
                // SslStream's zero-byte read: "tell me when there is something", without taking it.
                if (_inEnd > _inStart || _inFailure != null || _inEof) {
                    return 0;
                }
                return (_socket != null && _socket.Poll(0, SelectMode.SelectRead)) ? 0 : -1;
            }
            if (_inEnd > _inStart) {
                int n = Math.Min(destination.Length, _inEnd - _inStart);
                new Span<byte>(_in, _inStart, n).CopyTo(destination);
                _inStart += n;
                Capture(destination.Slice(0, n));
                return n;
            }
            if (_inFailure != null) {
                Exception failure = _inFailure;
                _inFailure = null;
                _inEof = true;
                throw failure;
            }
            if (_inEof) {
                return 0;
            }
            if (_socket == null) {
                return -1;
            }

            int want = FrameLimit(destination.Length);
            // Readable means data, end of stream or an error; the receive below will not wait.
            if (!_socket.Poll(0, SelectMode.SelectRead)) {
                return -1;
            }
            SocketError error;
            int read = _socket.Receive(destination.Slice(0, want), SocketFlags.None, out error);
            if (error == SocketError.WouldBlock || error == SocketError.IOPending) {
                return -1;
            }
            if (error != SocketError.Success) {
                _inEof = true;
                throw new IOException("TLS transport read failed", new SocketException((int)error));
            }
            if (read == 0) {
                _inEof = true;
                return 0;
            }
            Frame(destination.Slice(0, read));
            Capture(destination.Slice(0, read));
            return read;
        }

        // How much one pull may take: the rest of the record header, or the rest of the record.
        private int FrameLimit(int room) {
            if (_headerHave < 5) {
                return Math.Min(room, 5 - _headerHave);
            }
            return Math.Min(room, _bodyLeft);
        }

        private void Frame(ReadOnlySpan<byte> data) {
            int i = 0;
            while (i < data.Length) {
                if (_headerHave < 5) {
                    int take = Math.Min(5 - _headerHave, data.Length - i);
                    data.Slice(i, take).CopyTo(new Span<byte>(_header, _headerHave, take));
                    _headerHave += take;
                    i += take;
                    if (_headerHave == 5) {
                        _bodyLeft = (_header[3] << 8) | _header[4];
                        if (_bodyLeft == 0) {
                            _headerHave = 0;
                        }
                    }
                } else {
                    int take = Math.Min(_bodyLeft, data.Length - i);
                    _bodyLeft -= take;
                    i += take;
                    if (_bodyLeft == 0) {
                        _headerHave = 0;
                    }
                }
            }
        }

        private void Capture(ReadOnlySpan<byte> data) {
            if (_capture != null && _capture.Length < 64 * 1024) {
                _capture.Write(data);
            }
        }

        /// <summary>The bytes captured so far; capturing stops.</summary>
        internal byte[] TakeCapture() {
            lock (Gate) {
                if (_capture == null) {
                    return new byte[0];
                }
                byte[] result = _capture.ToArray();
                _capture = null;
                return result;
            }
        }

        /// <summary>
        /// Completes the read SslStream is parked on, if there is one and there are bytes (or an end of
        /// stream) for it.  True when SslStream was handed something and has moved on.
        /// </summary>
        internal bool Fill() {
            TaskCompletionSource<int> waiter;
            int n;
            Exception failure = null;
            lock (Gate) {
                if (_pending == null) {
                    return false;
                }
                try {
                    n = TryReadLocked(_pendingBuffer.Span);
                } catch (Exception e) {
                    n = 0;
                    failure = e;
                }
                if (failure == null && n < 0) {
                    return false;
                }
                waiter = _pending;
                _pending = null;
                _pendingBuffer = default(Memory<byte>);
            }
            // Outside the lock: this runs SslStream's continuation, which calls back into ReadAsync.
            if (failure != null) {
                waiter.SetException(failure);
            } else {
                waiter.SetResult(n);
            }
            return true;
        }

        /// <summary>Memory mode: ciphertext from the peer.</summary>
        internal void Inject(byte[] data, int offset, int count) {
            lock (Gate) {
                if (_inStart == _inEnd) {
                    _inStart = _inEnd = 0;
                }
                if (_in.Length - _inEnd < count) {
                    int live = _inEnd - _inStart;
                    byte[] grown = (_in.Length - live >= count && _inStart > 0) ? _in : new byte[Math.Max(_in.Length * 2, live + count)];
                    Buffer.BlockCopy(_in, _inStart, grown, 0, live);
                    _in = grown;
                    _inStart = 0;
                    _inEnd = live;
                }
                Buffer.BlockCopy(data, offset, _in, _inEnd, count);
                _inEnd += count;
            }
        }

        internal int Buffered {
            get { lock (Gate) { return _inEnd - _inStart; } }
        }

        /// <summary>No more ciphertext will come.</summary>
        internal void EndOfInput() {
            lock (Gate) {
                _inEof = true;
            }
        }

        /// <summary>Fails the parked read (and any later one): the connection is going away.</summary>
        internal void Abort(Exception reason) {
            TaskCompletionSource<int> waiter;
            lock (Gate) {
                _inFailure = reason;
                waiter = _pending;
                _pending = null;
                _pendingBuffer = default(Memory<byte>);
            }
            if (waiter != null) {
                _inFailure = null;
                waiter.TrySetException(reason);
            }
        }

        #endregion

        #region Outbound

        public override void Write(byte[] buffer, int offset, int count) {
            Write(new ReadOnlySpan<byte>(buffer, offset, count));
        }

        public override void Write(ReadOnlySpan<byte> buffer) {
            lock (_outGate) {
                if (_outStart == _outEnd) {
                    _outStart = _outEnd = 0;
                }
                if (_out.Length - _outEnd < buffer.Length) {
                    int live = _outEnd - _outStart;
                    byte[] grown = new byte[Math.Max(_out.Length * 2, live + buffer.Length)];
                    Buffer.BlockCopy(_out, _outStart, grown, 0, live);
                    _out = grown;
                    _outStart = 0;
                    _outEnd = live;
                }
                buffer.CopyTo(new Span<byte>(_out, _outEnd, buffer.Length));
                _outEnd += buffer.Length;
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default(CancellationToken)) {
            Write(buffer.Span);
            return default(ValueTask);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) {
            Write(new ReadOnlySpan<byte>(buffer, offset, count));
            return Task.CompletedTask;
        }

        public override void Flush() {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) {
            return Task.CompletedTask;
        }

        internal int OutputLength {
            get { lock (_outGate) { return _outEnd - _outStart; } }
        }

        /// <summary>True once any ciphertext has gone to the peer.</summary>
        internal bool SentAny {
            get { lock (_outGate) { return _sentAny; } }
        }

        /// <summary>Drops whatever SslStream queued and has not gone out yet.</summary>
        internal void DiscardOutput() {
            lock (_outGate) {
                _outStart = _outEnd = 0;
            }
        }

        /// <summary>
        /// Queues a fatal alert as a plaintext record.  SslStream sends none when it gives up on a
        /// handshake (a rejected certificate, a failed server callback), and a peer that is never told
        /// waits for the rest of the handshake forever.  Before the server's first flight a plaintext
        /// alert is exactly what OpenSSL sends; after it, the peer takes it as the failure it is.
        /// </summary>
        internal void QueueAlert(byte description) {
            Write(new byte[] { 21, 3, 3, 0, 2, 2, description });
        }

        /// <summary>Memory mode: up to max bytes of queued ciphertext, or null if there is none.</summary>
        internal byte[] Extract(int max) {
            lock (_outGate) {
                int n = Math.Min(max, _outEnd - _outStart);
                if (n <= 0) {
                    return null;
                }
                byte[] result = new byte[n];
                Buffer.BlockCopy(_out, _outStart, result, 0, n);
                _outStart += n;
                _sentAny = true;
                return result;
            }
        }

        /// <summary>
        /// Sends queued ciphertext without waiting.  True when nothing is left queued.  In memory mode
        /// the queue is the caller's to extract, so there is never anything to send here.
        /// </summary>
        internal bool Send() {
            if (_socket == null) {
                return true;
            }
            lock (_outGate) {
                while (_outEnd > _outStart) {
                    if (!_socket.Poll(0, SelectMode.SelectWrite)) {
                        return false;
                    }
                    SocketError error;
                    int sent;
                    // The Ruby socket layer keeps Socket.Blocking true and waits by polling; a send that
                    // must not wait has to clear it for the one call, as its own *_nonblock calls do.
                    bool blocking = _socket.Blocking;
                    try {
                        if (blocking) {
                            _socket.Blocking = false;
                        }
                        sent = _socket.Send(_out, _outStart, _outEnd - _outStart, SocketFlags.None, out error);
                    } finally {
                        if (blocking) {
                            _socket.Blocking = true;
                        }
                    }
                    if (error == SocketError.WouldBlock || error == SocketError.IOPending || error == SocketError.NoBufferSpaceAvailable) {
                        return false;
                    }
                    if (error != SocketError.Success) {
                        throw new SocketException((int)error);
                    }
                    _outStart += sent;
                    _sentAny = true;
                }
                _outStart = _outEnd = 0;
                return true;
            }
        }

        #endregion

        #region Stream boilerplate

        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position {
            get { throw new NotSupportedException(); }
            set { throw new NotSupportedException(); }
        }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }

        #endregion
    }

    /// <summary>What a TLS step is waiting for.</summary>
    public enum TlsWant {
        None = 0,
        Read = 1,
        Write = 2,
    }

    /// <summary>
    /// The settings one connection is made with; the Ruby layer fills them in from an SSLContext.
    /// </summary>
    public sealed class TlsSettings {
        public X509Certificate2 Certificate;                 // ours, with its private key
        public X509Certificate2Collection Chain;             // sent after it
        public bool VerifyPeer;
        public bool FailIfNoPeerCert;
        public X509Certificate2Collection Anchors = new X509Certificate2Collection();
        public X509Certificate2Collection Intermediates = new X509Certificate2Collection();
        public bool TrustSystem;
        public SslProtocols Protocols = SslProtocols.None;
        public bool NoProtocols;                             // every version was ruled out
        public List<SslApplicationProtocol> Alpn;
        public string HostName;                              // client: SNI
        public bool CheckHostName;                           // client: verify_hostname
        public List<TlsCipherSuite> CipherSuites;
        public X509Certificate2Collection ClientCas;         // server: sent in CertificateRequest

        // Building a certificate context builds a chain, which costs more than the rest of a
        // handshake's setup; every connection made from one SSLContext shares the result.
        public CertificateContexts Contexts = new CertificateContexts();

        public sealed class CertificateContexts {
            private SslStreamCertificateContext _server, _client;

            internal SslStreamCertificateContext Server(TlsSettings/*!*/ settings) {
                lock (this) {
                    if (_server == null) {
                        SslCertificateTrust trust = null;
                        if (settings.ClientCas != null && settings.ClientCas.Count > 0) {
                            // SChannel can only announce the CAs of a certificate store, not of a
                            // list; there the client picks its certificate without the hint.
                            trust = SslCertificateTrust.CreateForX509Collection(settings.ClientCas, !OperatingSystem.IsWindows());
                        }
                        _server = SslStreamCertificateContext.Create(
                            settings.Certificate, settings.Chain ?? new X509Certificate2Collection(), true, trust);
                    }
                    return _server;
                }
            }

            internal SslStreamCertificateContext Client(TlsSettings/*!*/ settings) {
                lock (this) {
                    return _client ?? (_client = SslStreamCertificateContext.Create(settings.Certificate, settings.Chain, true));
                }
            }
        }
    }

    /// <summary>
    /// Ruby-side answers to the questions a handshake asks.  Each may be null; each is called on the
    /// thread driving the handshake.
    /// </summary>
    public interface ITlsCallbacks {
        /// <summary>Server: the ClientHello is in; answer the settings to continue with (null: unchanged).</summary>
        TlsSettings Hello(TlsConnection connection, string serverName, IList<string> alpnOffered, out string alpnSelected);

        /// <summary>Client: the server asked for a certificate and none is configured.</summary>
        X509Certificate2 ClientCertificate(TlsConnection connection, string[] acceptableIssuers);

        /// <summary>The peer's chain was checked; answer whether to accept it, possibly changing the error.</summary>
        bool Verify(TlsConnection connection, bool preverifyOk, ref int error);

        bool WantsHello { get; }
        bool WantsClientCertificate { get; }
        bool WantsVerify { get; }
    }

    /// <summary>
    /// One TLS connection over a TlsPipe.  Every method returns without waiting; see the file header.
    /// </summary>
    public sealed class TlsConnection {
        private readonly TlsPipe _pipe;
        private readonly SslStream _ssl;
        private readonly bool _server;
        private TlsSettings _settings;
        private ITlsCallbacks _callbacks;

        private Task _handshake;
        private bool _handshakeDone;
        private Task<int> _read;
        private readonly byte[] _plain = new byte[16 * 1024 + 512];
        private int _plainStart, _plainEnd;
        private bool _eof;
        private int _unsent = -1;
        private bool _shutdown;
        private bool _closed;
        private bool _abandoned;

        // What the handshake learned.
        private X509Certificate2 _peerCertificate;
        private List<X509Certificate2> _peerChain;
        private int _verifyResult;
        private bool _verifyFailed;
        private bool _noPeerCertificate;
        private X509Certificate2 _errorCertificate;
        private string _serverName;
        private Exception _callbackError;
        private string[] _acceptableIssuers;

        public TlsConnection(Socket socket, bool server) {
            _server = server;
            _pipe = new TlsPipe(socket, server);
            _ssl = new SslStream(_pipe, true);
        }

        public bool IsServer { get { return _server; } }
        public bool HandshakeStarted { get { return _handshake != null; } }
        public bool HandshakeDone { get { return _handshakeDone; } }
        public bool IsClosed { get { return _closed; } }
        public SslStream Stream { get { return _ssl; } }
        public TlsPipe Pipe { get { return _pipe; } }
        public int VerifyResult { get { return _verifyResult; } }
        public bool VerifyFailed { get { return _verifyFailed; } }
        /// <summary>The server insisted on a client certificate and got none.</summary>
        public bool NoPeerCertificate { get { return _noPeerCertificate; } }
        /// <summary>The certificate the chain check failed at (OpenSSL's current_cert then).</summary>
        public X509Certificate2 ErrorCertificate { get { return _errorCertificate; } }
        public Exception CallbackError { get { return _callbackError; } }
        public string[] AcceptableIssuers { get { return _acceptableIssuers; } }
        public X509Certificate2 PeerCertificate { get { return _peerCertificate; } }
        public IList<X509Certificate2> PeerChain { get { return _peerChain; } }

        /// <summary>Server: the name the client asked for (SNI).  Client: the name it sent.</summary>
        public string ServerName {
            get { return _server ? _serverName : (_settings != null ? _settings.HostName : null); }
        }

        #region Handshake

        public void Start(TlsSettings settings, ITlsCallbacks callbacks) {
            if (_handshake != null) {
                return;
            }
            _settings = settings ?? new TlsSettings();
            _callbacks = callbacks;
            if (_settings.NoProtocols) {
                _handshake = Task.FromException(new AuthenticationException("no protocols available"));
            } else if (_server) {
                _handshake = _ssl.AuthenticateAsServerAsync(SelectServerOptions, null, CancellationToken.None);
            } else {
                _handshake = _ssl.AuthenticateAsClientAsync(ClientOptions(_settings), CancellationToken.None);
            }
            Watch(_handshake);
        }

        /// <summary>Drives the handshake as far as it goes without waiting.</summary>
        public TlsWant Handshake() {
            if (_handshakeDone) {
                return _pipe.Send() ? TlsWant.None : TlsWant.Write;
            }
            if (_handshake == null) {
                throw new InvalidOperationException("the handshake was not started");
            }
            TlsWant want = Drive(_handshake);
            if (!_handshake.IsCompleted) {
                return want;
            }
            if (_handshake.IsFaulted || _handshake.IsCanceled) {
                Exception error = _handshake.Exception != null ? Unwrap(_handshake.Exception) : new AuthenticationException("handshake canceled");
                Abandon();
                ExceptionDispatchInfo.Capture(error).Throw();
            }
            _handshakeDone = true;
            // The handshake's last flight has to reach the peer before the handshake counts as done:
            // a client that connects and then only waits for the server to speak would otherwise
            // wait forever for a server still waiting for its Finished.
            return want == TlsWant.Write ? TlsWant.Write : TlsWant.None;
        }

        /// <summary>
        /// The handshake failed: tell the peer.  When the failure is our own verdict on its
        /// certificate, what SslStream queued is our Finished (.NET checks the certificate only once
        /// the handshake is otherwise complete), and sending it would complete the peer's handshake;
        /// OpenSSL rejects before that, so the Finished is dropped and an alert goes out instead.
        /// </summary>
        private void Abandon() {
            if (_abandoned) {
                return;
            }
            _abandoned = true;
            try {
                if (_verifyFailed || _callbackError != null) {
                    _pipe.DiscardOutput();
                }
                if (_pipe.OutputLength == 0) {
                    _pipe.QueueAlert(AlertFor());
                }
                _pipe.Send();
            } catch (Exception) {
                // The peer may be gone already.
            }
        }

        private byte AlertFor() {
            if (_callbackError != null) {
                return 112;                                   // unrecognized_name
            }
            if (_noPeerCertificate) {
                return (byte)(_server ? 116 : 40);            // certificate_required
            }
            if (_verifyFailed) {
                switch (_verifyResult) {
                    case 9: case 10: return 45;               // certificate_expired
                    case 18: case 19: case 20: return 48;     // unknown_ca
                    case 23: return 44;                       // certificate_revoked
                    default: return 42;                       // bad_certificate
                }
            }
            return 40;                                        // handshake_failure
        }

        private SslClientAuthenticationOptions/*!*/ ClientOptions(TlsSettings/*!*/ settings) {
            var options = new SslClientAuthenticationOptions();
            // SslStream sends no SNI for an empty name or an IP address, which is what OpenSSL does
            // for a nil hostname.
            options.TargetHost = settings.HostName ?? "";
            options.EnabledSslProtocols = settings.Protocols;
            options.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;
            options.RemoteCertificateValidationCallback = ValidatePeer;
            options.LocalCertificateSelectionCallback = SelectClientCertificate;
            if (settings.Certificate != null) {
                options.ClientCertificates = new X509CertificateCollection { settings.Certificate };
                if (settings.Chain != null && settings.Chain.Count > 0) {
                    // What OpenSSL sends after the client certificate: extra_chain_cert, or the
                    // issuers found in the context's store.
                    options.ClientCertificateContext = settings.Contexts.Client(settings);
                }
            }
            if (settings.Alpn != null && settings.Alpn.Count > 0) {
                options.ApplicationProtocols = settings.Alpn;
            }
            SetCipherSuites(settings, p => options.CipherSuitesPolicy = p);
            return options;
        }

        private SslServerAuthenticationOptions/*!*/ ServerOptions(TlsSettings/*!*/ settings, string alpnSelected) {
            var options = new SslServerAuthenticationOptions();
            if (settings.Certificate != null) {
                options.ServerCertificateContext = settings.Contexts.Server(settings);
            }
            options.ClientCertificateRequired = settings.VerifyPeer;
            options.RemoteCertificateValidationCallback = ValidatePeer;
            options.EnabledSslProtocols = settings.Protocols;
            options.CertificateRevocationCheckMode = X509RevocationMode.NoCheck;
            if (alpnSelected != null) {
                options.ApplicationProtocols = new List<SslApplicationProtocol> {
                    new SslApplicationProtocol(Encoding.ASCII.GetBytes(alpnSelected))
                };
            } else if (settings.Alpn != null && settings.Alpn.Count > 0) {
                options.ApplicationProtocols = settings.Alpn;
            }
            SetCipherSuites(settings, p => options.CipherSuitesPolicy = p);
            return options;
        }

        private static void SetCipherSuites(TlsSettings/*!*/ settings, Action<CipherSuitesPolicy>/*!*/ set) {
            if (settings.CipherSuites == null || OperatingSystem.IsWindows()) {
                // SChannel takes its suites from the system configuration; CipherSuitesPolicy is
                // PlatformNotSupported there.
                return;
            }
            try {
                set(new CipherSuitesPolicy(settings.CipherSuites));
            } catch (PlatformNotSupportedException) {
            }
        }

        private ValueTask<SslServerAuthenticationOptions> SelectServerOptions(SslStream stream, SslClientHelloInfo hello,
            object state, CancellationToken cancellationToken) {

            _serverName = String.IsNullOrEmpty(hello.ServerName) ? null : hello.ServerName;
            byte[] captured = _pipe.TakeCapture();
            string alpnSelected = null;
            TlsSettings settings = _settings;
            if (_callbacks != null && _callbacks.WantsHello) {
                IList<string> offered = ClientHelloParser.AlpnProtocols(captured);
                try {
                    TlsSettings replacement = _callbacks.Hello(this, _serverName, offered, out alpnSelected);
                    if (replacement != null) {
                        settings = _settings = replacement;
                    }
                } catch (Exception e) {
                    _callbackError = e;
                    throw;
                }
            }
            return new ValueTask<SslServerAuthenticationOptions>(ServerOptions(settings, alpnSelected));
        }

        private X509Certificate SelectClientCertificate(object sender, string targetHost, X509CertificateCollection localCertificates,
            X509Certificate remoteCertificate, string[] acceptableIssuers) {

            if (acceptableIssuers != null && acceptableIssuers.Length > 0) {
                _acceptableIssuers = acceptableIssuers;
            }
            if (_settings.Certificate != null) {
                return _settings.Certificate;
            }
            // Only once the server has actually asked (it has sent its certificate by then): MRI
            // calls client_cert_cb from OpenSSL's client certificate callback and nowhere else.
            if (remoteCertificate == null || _callbacks == null || !_callbacks.WantsClientCertificate) {
                return null;
            }
            try {
                X509Certificate2 chosen = _callbacks.ClientCertificate(this, acceptableIssuers ?? new string[0]);
                if (chosen != null) {
                    _settings.Certificate = chosen;
                }
                return chosen;
            } catch (Exception) {
                // MRI ignores an exception in client_cert_cb and sends no certificate.
                return null;
            }
        }

        #endregion

        #region Verification

        private bool ValidatePeer(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) {
            X509Certificate2 leaf = certificate as X509Certificate2 ?? (certificate != null ? new X509Certificate2(certificate) : null);
            _peerCertificate = leaf;
            _peerChain = new List<X509Certificate2>();
            if (leaf != null) {
                _peerChain.Add(leaf);
                if (chain != null) {
                    foreach (X509Certificate2 extra in chain.ChainPolicy.ExtraStore) {
                        if (!extra.RawDataMemory.Span.SequenceEqual(leaf.RawDataMemory.Span)) {
                            _peerChain.Add(extra);
                        }
                    }
                }
            }

            if (!_settings.VerifyPeer) {
                _verifyResult = 0;
                return true;
            }

            int error;
            if (leaf == null) {
                if (_server) {
                    // The client sent no certificate: fine unless the server insists on one.
                    _verifyResult = 0;
                    if (_settings.FailIfNoPeerCert) {
                        _verifyFailed = true;
                        _noPeerCertificate = true;
                        return false;
                    }
                    return true;
                }
                error = 20; // X509_V_ERR_UNABLE_TO_GET_ISSUER_CERT_LOCALLY
            } else {
                error = VerifyChain(leaf, _peerChain, out _errorCertificate);
                if (error == 0 && !_server && _settings.CheckHostName && !String.IsNullOrEmpty(_settings.HostName)
                    && !HostNameMatches(leaf, _settings.HostName)) {
                    error = 62; // X509_V_ERR_HOSTNAME_MISMATCH
                }
            }

            bool ok = error == 0;
            if (_callbacks != null && _callbacks.WantsVerify) {
                try {
                    ok = _callbacks.Verify(this, ok, ref error);
                } catch (Exception) {
                    // MRI treats an exception in verify_callback as a rejection.
                    ok = false;
                    error = 28; // X509_V_ERR_CERT_REJECTED
                }
                if (!ok && error == 0) {
                    error = 28;
                }
            }
            _verifyResult = ok ? error : (error == 0 ? 28 : error);
            _verifyFailed = !ok;
            return ok;
        }

        /// <summary>
        /// The X509_V_ERR_* code for the peer's chain: 0 when it leads to a trust anchor.  The anchors
        /// are the context's certificate store (self-signed certificates in it; the rest help build
        /// the path, as in OpenSSL), plus the platform's trust store when the context's store had
        /// set_default_paths.
        /// </summary>
        private int VerifyChain(X509Certificate2/*!*/ leaf, List<X509Certificate2>/*!*/ presented, out X509Certificate2 failedAt) {
            int systemError = -1;
            X509Certificate2 systemFailedAt = null;
            failedAt = null;
            if (_settings.TrustSystem) {
                using (var chain = new X509Chain()) {
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.DisableCertificateDownloads = true;
                    AddAll(chain.ChainPolicy.ExtraStore, presented);
                    chain.ChainPolicy.ExtraStore.AddRange(_settings.Intermediates);
                    chain.ChainPolicy.ExtraStore.AddRange(_settings.Anchors);
                    if (chain.Build(leaf)) {
                        return 0;
                    }
                    systemError = ChainError(chain, leaf, out systemFailedAt);
                }
            }

            if (_settings.Anchors.Count > 0) {
                using (var chain = new X509Chain()) {
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.DisableCertificateDownloads = true;
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.AddRange(_settings.Anchors);
                    AddAll(chain.ChainPolicy.ExtraStore, presented);
                    chain.ChainPolicy.ExtraStore.AddRange(_settings.Intermediates);
                    if (chain.Build(leaf)) {
                        return 0;
                    }
                    X509Certificate2 customFailedAt;
                    int customError = ChainError(chain, leaf, out customFailedAt);
                    // The more specific answer wins over "no issuer".
                    if (systemError == -1 || customError != 20) {
                        failedAt = customFailedAt;
                        return customError;
                    }
                    failedAt = systemFailedAt;
                    return systemError;
                }
            }

            if (systemError != -1) {
                failedAt = systemFailedAt;
                return systemError;
            }
            failedAt = leaf;
            return IsSelfSigned(leaf) ? 18 : 20;
        }

        private static void AddAll(X509Certificate2Collection/*!*/ store, List<X509Certificate2>/*!*/ certificates) {
            for (int i = 1; i < certificates.Count; i++) {
                store.Add(certificates[i]);
            }
        }

        internal static bool IsSelfSigned(X509Certificate2/*!*/ certificate) {
            return certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);
        }

        /// <summary>X509Chain's status flags as the X509_V_ERR_* code OpenSSL would report first.</summary>
        internal static int ChainError(X509Chain/*!*/ chain, X509Certificate2/*!*/ leaf, out X509Certificate2 failedAt) {
            X509ChainStatusFlags flags = X509ChainStatusFlags.NoError;
            foreach (X509ChainStatus status in chain.ChainStatus) {
                flags |= status.Status;
            }
            int count = chain.ChainElements.Count;
            X509Certificate2 top = count > 0 ? chain.ChainElements[count - 1].Certificate : leaf;
            failedAt = top;

            if ((flags & (X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.UntrustedRoot)) != 0) {
                if ((flags & X509ChainStatusFlags.PartialChain) != 0 || !IsSelfSigned(top)) {
                    return 20; // unable to get local issuer certificate
                }
                return count <= 1 ? 18 : 19; // self-signed certificate (in certificate chain)
            }
            if ((flags & X509ChainStatusFlags.NotSignatureValid) != 0) {
                return 7;
            }
            if ((flags & X509ChainStatusFlags.NotTimeValid) != 0) {
                foreach (X509ChainElement element in chain.ChainElements) {
                    foreach (X509ChainStatus status in element.ChainElementStatus) {
                        if ((status.Status & X509ChainStatusFlags.NotTimeValid) != 0) {
                            failedAt = element.Certificate;
                            return element.Certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow ? 9 : 10;
                        }
                    }
                }
                return 10;
            }
            if ((flags & X509ChainStatusFlags.Revoked) != 0) {
                return 23;
            }
            if ((flags & X509ChainStatusFlags.InvalidBasicConstraints) != 0) {
                return 79; // invalid CA certificate
            }
            if ((flags & X509ChainStatusFlags.NotValidForUsage) != 0) {
                return 26; // unsuitable certificate purpose
            }
            if ((flags & X509ChainStatusFlags.ExplicitDistrust) != 0) {
                return 28;
            }
            return 1; // unspecified
        }

        /// <summary>
        /// RFC 6125 matching as MRI's OpenSSL::SSL.verify_certificate_identity does it: subjectAltName
        /// dNSName and iPAddress entries, the subject CN only when there are none.
        /// </summary>
        internal static bool HostNameMatches(X509Certificate2/*!*/ certificate, string/*!*/ hostName) {
            IPAddress address;
            bool isAddress = IPAddress.TryParse(hostName.Trim('[', ']'), out address);
            bool checkCommonName = true;
            foreach (X509Extension extension in certificate.Extensions) {
                if (extension.Oid == null || extension.Oid.Value != "2.5.29.17") {
                    continue;
                }
                var san = new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical);
                foreach (string dns in san.EnumerateDnsNames()) {
                    checkCommonName = false;
                    if (!isAddress && WildcardMatches(hostName, dns)) {
                        return true;
                    }
                }
                foreach (IPAddress ip in san.EnumerateIPAddresses()) {
                    checkCommonName = false;
                    if (isAddress && ip.Equals(address)) {
                        return true;
                    }
                }
            }
            if (checkCommonName) {
                foreach (string cn in CommonNames(certificate)) {
                    if (WildcardMatches(hostName, cn)) {
                        return true;
                    }
                }
            }
            return false;
        }

        private static IEnumerable<string> CommonNames(X509Certificate2/*!*/ certificate) {
            var result = new List<string>();
            foreach (X500RelativeDistinguishedName rdn in certificate.SubjectName.EnumerateRelativeDistinguishedNames()) {
                if (rdn.GetSingleElementType().Value == "2.5.4.3") {
                    string value = rdn.GetSingleElementValue();
                    if (value != null) {
                        result.Add(value);
                    }
                }
            }
            return result;
        }

        private static bool IsAscii(string s) {
            foreach (char c in s) {
                if (c > 127) return false;
            }
            return true;
        }

        // MRI's OpenSSL::SSL.verify_hostname and verify_wildcard.
        internal static bool WildcardMatches(string/*!*/ hostName, string/*!*/ san) {
            if (!IsAscii(san) || !IsAscii(hostName)) {
                return false;
            }
            string[] sanParts = san.ToLowerInvariant().Split('.');
            if (sanParts.Length < 2) {
                return san == hostName;
            }
            string[] hostParts = hostName.ToLowerInvariant().Split('.');
            if (sanParts.Length != hostParts.Length) {
                return false;
            }
            string domain = hostParts[0];
            string pattern = sanParts[0];
            string[] pieces = pattern.Split('*');
            bool first;
            if (pieces.Length > 2) {
                first = false;
            } else if (pieces.Length == 1) {
                first = pattern == domain;
            } else if (domain.StartsWith("xn--", StringComparison.Ordinal) && pattern != "*") {
                first = false;
            } else {
                first = pieces[0].Length + pieces[1].Length < domain.Length
                    && domain.StartsWith(pieces[0], StringComparison.Ordinal)
                    && domain.EndsWith(pieces[1], StringComparison.Ordinal);
            }
            if (!first) {
                return false;
            }
            for (int i = 1; i < sanParts.Length; i++) {
                if (sanParts[i] != hostParts[i]) {
                    return false;
                }
            }
            return true;
        }

        #endregion

        #region Driving SslStream

        // Wakes Settle when an operation finishes on some other thread.
        private void Watch(Task/*!*/ operation) {
            operation.ContinueWith(_ => {
                lock (_pipe.Gate) {
                    Monitor.PulseAll(_pipe.Gate);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>Waits until SslStream has finished the operation or parked on a read.</summary>
        private void Settle(Task/*!*/ operation) {
            if (operation.IsCompleted) {
                return;
            }
            lock (_pipe.Gate) {
                while (!operation.IsCompleted && !_pipe.WaitingLocked) {
                    Monitor.Wait(_pipe.Gate, 50);
                }
            }
        }

        /// <summary>
        /// Runs the operation until it finishes or needs the socket: see the file header.  When the
        /// operation has finished, Write means some of what it wrote is still queued.
        /// </summary>
        private TlsWant Drive(Task/*!*/ operation) {
            while (true) {
                Settle(operation);
                if (operation.IsCompleted && !operation.IsCompletedSuccessfully) {
                    // What a failed operation left queued is decided on by its caller (Handshake).
                    return TlsWant.None;
                }
                bool sent = _pipe.Send();
                if (operation.IsCompleted) {
                    return sent ? TlsWant.None : TlsWant.Write;
                }
                if (_pipe.Fill()) {
                    continue;
                }
                // Nothing to read.  If what is stuck in the queue is the protocol's own (a handshake
                // flight), the peer may be waiting for it before it says anything more, so the socket
                // has to take it first.  If it is the rest of a write_nonblock the caller will retry,
                // a read does not wait for it -- as SSL_read does not wait for SSL_write.
                return (!sent && _unsent < 0) ? TlsWant.Write : TlsWant.Read;
            }
        }

        #endregion

        #region Application data

        /// <summary>Decrypted bytes already here, which no socket readiness test can see.</summary>
        public int Pending {
            get { return _plainEnd - _plainStart; }
        }

        /// <summary>
        /// Up to destination.Length plaintext bytes.  Returns the count; 0 at the end of the stream
        /// (close_notify, or the transport closed); -1 for WaitReadable, -2 for WaitWritable.
        /// </summary>
        public int Read(Span<byte> destination) {
            if (_plainEnd > _plainStart) {
                return TakePlain(destination);
            }
            if (_eof) {
                return 0;
            }
            if (destination.Length == 0) {
                return 0;
            }
            if (_read == null) {
                _plainStart = _plainEnd = 0;
                _read = _ssl.ReadAsync(_plain, 0, _plain.Length);
                Watch(_read);
            }
            TlsWant want = Drive(_read);
            if (!_read.IsCompleted) {
                return want == TlsWant.Write ? -2 : -1;
            }
            Task<int> done = _read;
            _read = null;
            if (done.IsFaulted || done.IsCanceled) {
                _eof = true;
                ExceptionDispatchInfo.Capture(Unwrap(done.Exception)).Throw();
            }
            int n = done.Result;
            if (n == 0) {
                _eof = true;
                return 0;
            }
            _plainEnd = n;
            return TakePlain(destination);
        }

        private int TakePlain(Span<byte> destination) {
            int n = Math.Min(destination.Length, _plainEnd - _plainStart);
            new Span<byte>(_plain, _plainStart, n).CopyTo(destination);
            _plainStart += n;
            if (_plainStart == _plainEnd) {
                _plainStart = _plainEnd = 0;
            }
            return n;
        }

        /// <summary>
        /// Encrypts and sends data.  Returns data.Length once it is all on its way, or -2
        /// (WaitWritable): then the caller must retry with the same data, as with OpenSSL, and the
        /// retry finishes sending what was already encrypted rather than encrypting it again.
        /// </summary>
        public int Write(ReadOnlySpan<byte> data) {
            if (_unsent >= 0) {
                if (!_pipe.Send()) {
                    return -2;
                }
                int done = _unsent;
                _unsent = -1;
                return done;
            }
            if (!_pipe.Send()) {
                return -2;
            }
            if (data.Length == 0) {
                return 0;
            }
            try {
                _ssl.Write(data);
            } catch (Exception e) {
                ExceptionDispatchInfo.Capture(Unwrap(e)).Throw();
            }
            if (_pipe.Send()) {
                return data.Length;
            }
            _unsent = data.Length;
            return -2;
        }

        /// <summary>
        /// Sends close_notify (once), as far as the socket takes it without waiting.  Reading stays
        /// possible: TLS 1.3 closes one direction at a time.
        /// </summary>
        public void Shutdown() {
            if (_shutdown || !_handshakeDone || _closed) {
                return;
            }
            _shutdown = true;
            try {
                Task shutdown = _ssl.ShutdownAsync();
                Settle(shutdown);
                _pipe.Send();
            } catch (Exception) {
                // A peer that is already gone does not need to be told.
            }
        }

        public void Close() {
            if (_closed) {
                return;
            }
            _closed = true;
            _pipe.Abort(new ObjectDisposedException("SSLSocket", "closed stream"));
            try {
                _ssl.Dispose();
            } catch (Exception) {
            }
        }

        #endregion

        #region Errors

        /// <summary>The exception that says what went wrong, out of SslStream's wrappers.</summary>
        internal static Exception/*!*/ Unwrap(Exception/*!*/ error) {
            var aggregate = error as AggregateException;
            if (aggregate != null && aggregate.InnerExceptions.Count == 1) {
                error = aggregate.InnerExceptions[0];
            }
            return error;
        }

        /// <summary>The innermost message, which is the one that names the problem.</summary>
        public static string/*!*/ Describe(Exception/*!*/ error) {
            Exception e = error;
            while (e.InnerException != null && (e is AuthenticationException || e is IOException
                || e.GetType().FullName.StartsWith("Interop", StringComparison.Ordinal))) {
                e = e.InnerException;
            }
            return e.Message;
        }

        /// <summary>The socket error underneath, if the failure was the transport's.</summary>
        public static SocketException FindSocketError(Exception error) {
            for (Exception e = error; e != null; e = e.InnerException) {
                var se = e as SocketException;
                if (se != null) {
                    return se;
                }
            }
            return null;
        }

        #endregion

        #region Information

        public string ProtocolName {
            get {
                if (!_handshakeDone) {
                    return null;
                }
                return ProtocolToName(_ssl.SslProtocol);
            }
        }

        internal static string ProtocolToName(SslProtocols protocol) {
            switch ((int)protocol) {
                case 0x0C0: return "TLSv1";
                case 0x300: return "TLSv1.1";
                case 0xC00: return "TLSv1.2";
                case 0x3000: return "TLSv1.3";
                default: return protocol.ToString();
            }
        }

        public string CipherSuiteName {
            get { return _handshakeDone ? _ssl.NegotiatedCipherSuite.ToString() : null; }
        }

        public string ApplicationProtocol {
            get {
                if (!_handshakeDone) {
                    return null;
                }
                SslApplicationProtocol p = _ssl.NegotiatedApplicationProtocol;
                return p.Protocol.Length == 0 ? null : Encoding.ASCII.GetString(p.Protocol.Span);
            }
        }

        public X509Certificate2 LocalCertificate {
            get {
                if (!_handshakeDone) {
                    return null;
                }
                X509Certificate local = _ssl.LocalCertificate;
                return local == null ? null : (local as X509Certificate2 ?? new X509Certificate2(local));
            }
        }

        #endregion

        #region Certificates

        /// <summary>
        /// The certificate with its private key attached, in the form SslStream can present.  On
        /// Windows, SChannel cannot use an ephemeral (in-memory) key for a TLS credential, so there the
        /// pair goes through a PKCS#12 round trip, which gives the key a real key container.
        /// </summary>
        public static X509Certificate2/*!*/ WithPrivateKey(X509Certificate2/*!*/ certificate, AsymmetricAlgorithm/*!*/ key) {
            X509Certificate2 bare = certificate.HasPrivateKey ? CopyWithoutKey(certificate) : certificate;
            X509Certificate2 result;
            RSA rsa;
            ECDsa ecdsa;
            DSA dsa;
            if ((rsa = key as RSA) != null) {
                result = bare.CopyWithPrivateKey(rsa);
            } else if ((ecdsa = key as ECDsa) != null) {
                result = bare.CopyWithPrivateKey(ecdsa);
            } else if ((dsa = key as DSA) != null) {
                result = bare.CopyWithPrivateKey(dsa);
            } else {
                throw new CryptographicException("unsupported private key type " + key.GetType().Name);
            }
            if (OperatingSystem.IsWindows()) {
                byte[] pfx = result.Export(X509ContentType.Pkcs12);
#if NET9_0_OR_GREATER
                result = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
#else
                result = new X509Certificate2(pfx, (string)null, X509KeyStorageFlags.Exportable);
#endif
            }
            return result;
        }

        private static X509Certificate2/*!*/ CopyWithoutKey(X509Certificate2/*!*/ certificate) {
#if NET9_0_OR_GREATER
            return X509CertificateLoader.LoadCertificate(certificate.RawData);
#else
            return new X509Certificate2(certificate.RawData);
#endif
        }

        public static X509Certificate2/*!*/ FromDer(byte[]/*!*/ der) {
#if NET9_0_OR_GREATER
            return X509CertificateLoader.LoadCertificate(der);
#else
            return new X509Certificate2(der);
#endif
        }

        #endregion
    }

    /// <summary>
    /// Reads the ALPN protocol list out of a ClientHello.  SslStream tells a server the SNI name but
    /// not what the client offered for ALPN, and MRI's alpn_select_cb is handed exactly that list.
    /// </summary>
    internal static class ClientHelloParser {
        public static IList<string>/*!*/ AlpnProtocols(byte[]/*!*/ records) {
            var result = new List<string>();
            try {
                byte[] hello = HandshakeBytes(records);
                if (hello == null || hello.Length < 4 || hello[0] != 1) {
                    return result;
                }
                int p = 4;
                p += 2 + 32;                         // client_version, random
                p += 1 + hello[p];                   // session_id
                p += 2 + ((hello[p] << 8) | hello[p + 1]);   // cipher_suites
                p += 1 + hello[p];                   // compression_methods
                if (p + 2 > hello.Length) {
                    return result;
                }
                int end = p + 2 + ((hello[p] << 8) | hello[p + 1]);
                p += 2;
                while (p + 4 <= end && p + 4 <= hello.Length) {
                    int type = (hello[p] << 8) | hello[p + 1];
                    int length = (hello[p + 2] << 8) | hello[p + 3];
                    p += 4;
                    if (type == 16 && p + 2 <= hello.Length) {
                        int listEnd = p + 2 + ((hello[p] << 8) | hello[p + 1]);
                        int q = p + 2;
                        while (q < listEnd && q < hello.Length) {
                            int n = hello[q];
                            if (q + 1 + n > hello.Length) {
                                break;
                            }
                            result.Add(Encoding.ASCII.GetString(hello, q + 1, n));
                            q += 1 + n;
                        }
                        break;
                    }
                    p += length;
                }
            } catch (IndexOutOfRangeException) {
            } catch (ArgumentException) {
            }
            return result;
        }

        // The handshake message(s) carried by the leading handshake records, joined.
        private static byte[] HandshakeBytes(byte[]/*!*/ records) {
            var body = new MemoryStream();
            int p = 0;
            while (p + 5 <= records.Length && records[p] == 22) {
                int length = (records[p + 3] << 8) | records[p + 4];
                int n = Math.Min(length, records.Length - p - 5);
                body.Write(records, p + 5, n);
                p += 5 + length;
                if (body.Length >= 4) {
                    byte[] sofar = body.GetBuffer();
                    int messageLength = (sofar[1] << 16) | (sofar[2] << 8) | sofar[3];
                    if (body.Length >= 4 + messageLength) {
                        break;
                    }
                }
            }
            return body.Length == 0 ? null : body.ToArray();
        }
    }
}

#endif
