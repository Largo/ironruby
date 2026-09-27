/* ****************************************************************************
 *
 * Copyright (c) IronRuby contributors.
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution.
 *
 * ***************************************************************************/
#if FEATURE_CRYPTOGRAPHY && FEATURE_SYNC_SOCKETS

// The Ruby face of TlsEngine.cs: OpenSSL::SSL::Settings__ (what an SSLContext resolves to) and
// OpenSSL::SSL::Engine__ (one connection).  Neither is an MRI class; OpenSSL::SSL::SSLContext and
// SSLSocket in openssl/ssl.rb are written on top of them.  The non-blocking calls answer an
// Integer -1 for "wait for the socket to be readable" and -2 for "writable".

using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using IronRuby.Builtins;
using IronRuby.Runtime;
using IronRuby.StandardLibrary.Sockets;
using Microsoft.Scripting.Runtime;

namespace IronRuby.StandardLibrary.OpenSsl {

    public static partial class OpenSsl {
        public static partial class SSL {

            [RubyClass("Settings__")]
            public sealed class Settings {
                internal readonly TlsSettings/*!*/ Value = new TlsSettings();

                [RubyConstructor]
                public static Settings/*!*/ Create(RubyClass/*!*/ self) {
                    return new Settings();
                }

                /// <summary>Our certificate (already carrying its key) and the chain sent after it.</summary>
                [RubyMethod("certificate")]
                public static void SetCertificate(Settings/*!*/ self, X509Certificate2 certificate, IList<object> chain) {
                    self.Value.Certificate = certificate;
                    self.Value.Chain = Certificates(chain);
                }

                [RubyMethod("verify")]
                public static void SetVerify(Settings/*!*/ self, bool peer, bool failIfNoPeerCert) {
                    self.Value.VerifyPeer = peer;
                    self.Value.FailIfNoPeerCert = failIfNoPeerCert;
                }

                /// <summary>
                /// Trust anchors (self-signed certificates from the store and CA files), the other
                /// certificates found there (which only help to build a path), and whether the platform's
                /// own roots count too.
                /// </summary>
                [RubyMethod("trust")]
                public static void SetTrust(Settings/*!*/ self, IList<object> anchors, IList<object> intermediates, bool system) {
                    self.Value.Anchors = Certificates(anchors) ?? new X509Certificate2Collection();
                    self.Value.Intermediates = Certificates(intermediates) ?? new X509Certificate2Collection();
                    self.Value.TrustSystem = system;
                }

                /// <summary>
                /// The protocol versions allowed, as OpenSSL numbers (0x0301..0x0304); an empty list
                /// leaves the choice to the platform.
                /// </summary>
                [RubyMethod("protocols")]
                public static void SetProtocols(Settings/*!*/ self, [NotNull]IList<object>/*!*/ versions) {
                    self.Value.Protocols = ProtocolSet(versions);
                    self.Value.NoProtocols = versions.Count > 0 && self.Value.Protocols == SslProtocols.None;
                }

                [RubyMethod("alpn")]
                public static void SetAlpn(Settings/*!*/ self, IList<object> protocols) {
                    if (protocols == null || protocols.Count == 0) {
                        self.Value.Alpn = null;
                        return;
                    }
                    var list = new List<SslApplicationProtocol>();
                    foreach (object protocol in protocols) {
                        var name = protocol as MutableString;
                        list.Add(new SslApplicationProtocol(name != null ? name.ToByteArray() : Encoding.UTF8.GetBytes(protocol.ToString())));
                    }
                    self.Value.Alpn = list;
                }

                /// <summary>IANA cipher suite names (TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256); nil for the default.</summary>
                [RubyMethod("cipher_suites")]
                public static void SetCipherSuites(Settings/*!*/ self, IList<object> names) {
                    if (names == null) {
                        self.Value.CipherSuites = null;
                        return;
                    }
                    var list = new List<TlsCipherSuite>();
                    foreach (object name in names) {
                        TlsCipherSuite suite;
                        if (Enum.TryParse(name.ToString(), out suite)) {
                            list.Add(suite);
                        }
                    }
                    self.Value.CipherSuites = list;
                }

                [RubyMethod("client_cas")]
                public static void SetClientCas(Settings/*!*/ self, IList<object> certificates) {
                    self.Value.ClientCas = Certificates(certificates);
                }

                /// <summary>A certificate and its private key as one object SslStream can present.</summary>
                [RubyMethod("certificate_with_key", RubyMethodAttributes.PublicSingleton)]
                public static X509Certificate2/*!*/ CertificateWithKey(RubyClass/*!*/ self, [NotNull]X509Certificate2/*!*/ certificate,
                    [NotNull]AsymmetricAlgorithm/*!*/ key) {
                    try {
                        return TlsConnection.WithPrivateKey(certificate, key);
                    } catch (CryptographicException e) {
                        throw new SSLError(e.Message);
                    }
                }

                /// <summary>The suite names this platform can negotiate, for SSLContext#ciphers.</summary>
                [RubyMethod("platform_cipher_suites", RubyMethodAttributes.PublicSingleton)]
                public static RubyArray/*!*/ PlatformCipherSuites(RubyClass/*!*/ self) {
                    var result = new RubyArray();
                    foreach (string name in Enum.GetNames(typeof(TlsCipherSuite))) {
                        result.Add(MutableString.CreateAscii(name));
                    }
                    return result;
                }

                internal static X509Certificate2Collection Certificates(IList<object> list) {
                    if (list == null) {
                        return null;
                    }
                    var result = new X509Certificate2Collection();
                    foreach (object item in list) {
                        var certificate = item as X509Certificate2;
                        if (certificate == null) {
                            throw RubyExceptions.CreateTypeError("expected a certificate");
                        }
                        result.Add(certificate);
                    }
                    return result;
                }

                internal static SslProtocols ProtocolSet(IList<object>/*!*/ versions) {
                    int result = 0;
                    foreach (object version in versions) {
                        // The TLS 1.0 and 1.1 members are obsolete in .NET's enum; the values are not.
                        switch (version is int ? (int)version : 0) {
                            case 0x0301: result |= 0x00C0; break;
                            case 0x0302: result |= 0x0300; break;
                            case 0x0303: result |= 0x0C00; break;
                            case 0x0304: result |= 0x3000; break;
                        }
                    }
                    return (SslProtocols)result;
                }
            }

            [RubyClass("Engine__")]
            public sealed class Engine : ITlsCallbacks {
                private readonly TlsConnection/*!*/ _connection;
                private readonly RubyBasicSocket _socket;
                private Proc _hello, _clientCertificate, _verify;
                private RubyContext _context;

                private Engine(TlsConnection/*!*/ connection, RubyBasicSocket socket) {
                    _connection = connection;
                    _socket = socket;
                }

                internal TlsConnection/*!*/ Connection { get { return _connection; } }

                /// <summary>An engine on a socket, or with io nil one that is fed with #inject and drained with #extract.</summary>
                [RubyConstructor]
                public static Engine/*!*/ Create(RubyClass/*!*/ self, object io, bool server) {
                    RubyBasicSocket socket = null;
                    if (io != null) {
                        socket = io as RubyBasicSocket;
                        if (socket == null) {
                            throw RubyExceptions.CreateTypeError("SSLSocket needs a socket to run on");
                        }
                    }
                    var engine = new Engine(new TlsConnection(socket != null ? socket.Socket : null, server), socket);
                    engine._context = self.Context;
                    return engine;
                }

                /// <summary>
                /// Begins the handshake.  hostname is the client's SNI name (and the name checked when
                /// check_hostname is true); the procs are the Ruby halves of servername_cb/alpn_select_cb,
                /// client_cert_cb and verify_callback, each nil when the context has none.
                /// </summary>
                [RubyMethod("start")]
                public static void Start(Engine/*!*/ self, [NotNull]Settings/*!*/ settings, MutableString hostname, bool checkHostname,
                    Proc hello, Proc clientCertificate, Proc verify) {
                    TlsSettings copy = Copy(settings.Value);
                    copy.HostName = hostname != null ? hostname.ConvertToString() : null;
                    copy.CheckHostName = checkHostname;
                    self._hello = hello;
                    self._clientCertificate = clientCertificate;
                    self._verify = verify;
                    self._connection.Start(copy, self);
                }

                internal static TlsSettings/*!*/ Copy(TlsSettings/*!*/ s) {
                    return new TlsSettings {
                        Certificate = s.Certificate, Chain = s.Chain, VerifyPeer = s.VerifyPeer,
                        FailIfNoPeerCert = s.FailIfNoPeerCert, Anchors = s.Anchors, Intermediates = s.Intermediates,
                        TrustSystem = s.TrustSystem, Protocols = s.Protocols, NoProtocols = s.NoProtocols, Alpn = s.Alpn, HostName = s.HostName,
                        CheckHostName = s.CheckHostName, CipherSuites = s.CipherSuites, ClientCas = s.ClientCas,
                    };
                }

                [RubyMethod("started?")]
                public static bool Started(Engine/*!*/ self) {
                    return self._connection.HandshakeStarted;
                }

                [RubyMethod("established?")]
                public static bool Established(Engine/*!*/ self) {
                    return self._connection.HandshakeDone;
                }

                /// <summary>true when the handshake is complete, otherwise -1 / -2.</summary>
                [RubyMethod("handshake")]
                public static object Handshake(Engine/*!*/ self) {
                    TlsWant want;
                    try {
                        want = self._connection.Handshake();
                    } catch (Exception e) {
                        throw self.Translate(e, true);
                    }
                    return want == TlsWant.None ? (object)true : Want(want);
                }

                /// <summary>A String of up to length bytes, nil at the end of the stream, or -1 / -2.</summary>
                [RubyMethod("read")]
                public static object Read(Engine/*!*/ self, int length, MutableString buffer) {
                    if (length < 0) {
                        throw RubyExceptions.CreateArgumentError("negative length {0} given", length);
                    }
                    byte[] bytes = new byte[Math.Min(length, 16 * 1024 + 512)];
                    int n;
                    try {
                        n = self._connection.Read(bytes);
                    } catch (Exception e) {
                        throw self.Translate(e, false);
                    }
                    if (n < 0) {
                        return ScriptingRuntimeHelpers.Int32ToObject(n);
                    }
                    if (n == 0 && length > 0) {
                        return null;
                    }
                    if (buffer != null) {
                        buffer.Clear();
                        buffer.Append(bytes, 0, n);
                        return buffer;
                    }
                    var result = MutableString.CreateBinary(n);
                    result.Append(bytes, 0, n);
                    return result;
                }

                /// <summary>The number of bytes written (all of them), or -1 / -2.</summary>
                [RubyMethod("write")]
                public static object Write(Engine/*!*/ self, [NotNull]MutableString/*!*/ data) {
                    byte[] bytes = data.ToByteArray();
                    int n;
                    try {
                        n = self._connection.Write(bytes);
                    } catch (Exception e) {
                        throw self.Translate(e, false);
                    }
                    return ScriptingRuntimeHelpers.Int32ToObject(n);
                }

                [RubyMethod("pending")]
                public static int Pending(Engine/*!*/ self) {
                    return self._connection.Pending;
                }

                /// <summary>Memory mode: ciphertext from the peer.</summary>
                [RubyMethod("inject")]
                public static int Inject(Engine/*!*/ self, [NotNull]MutableString/*!*/ data) {
                    byte[] bytes = data.ToByteArray();
                    self._connection.Pipe.Inject(bytes, 0, bytes.Length);
                    return bytes.Length;
                }

                /// <summary>Memory mode: ciphertext for the peer, or nil.</summary>
                [RubyMethod("extract")]
                public static MutableString Extract(Engine/*!*/ self) {
                    byte[] bytes = self._connection.Pipe.Extract(Int32.MaxValue);
                    return bytes == null ? null : MutableString.CreateBinary(bytes);
                }

                [RubyMethod("shutdown")]
                public static void Shutdown(Engine/*!*/ self) {
                    self._connection.Shutdown();
                }

                [RubyMethod("close")]
                public static void Close(Engine/*!*/ self) {
                    self._connection.Close();
                }

                [RubyMethod("peer_certificate")]
                public static MutableString PeerCertificate(Engine/*!*/ self) {
                    X509Certificate2 certificate = self._connection.PeerCertificate;
                    return certificate == null ? null : MutableString.CreateBinary(certificate.RawData);
                }

                [RubyMethod("peer_chain")]
                public static RubyArray PeerChain(Engine/*!*/ self) {
                    IList<X509Certificate2> chain = self._connection.PeerChain;
                    if (chain == null || chain.Count == 0) {
                        return null;
                    }
                    var result = new RubyArray();
                    foreach (X509Certificate2 certificate in chain) {
                        result.Add(MutableString.CreateBinary(certificate.RawData));
                    }
                    return result;
                }

                [RubyMethod("error_certificate")]
                public static MutableString ErrorCertificate(Engine/*!*/ self) {
                    X509Certificate2 certificate = self._connection.VerifyFailed ? self._connection.ErrorCertificate : null;
                    return certificate == null ? null : MutableString.CreateBinary(certificate.RawData);
                }

                [RubyMethod("local_certificate")]
                public static MutableString LocalCertificate(Engine/*!*/ self) {
                    X509Certificate2 certificate = self._connection.LocalCertificate;
                    return certificate == null ? null : MutableString.CreateBinary(certificate.RawData);
                }

                [RubyMethod("protocol")]
                public static MutableString Protocol(Engine/*!*/ self) {
                    string name = self._connection.ProtocolName;
                    return name == null ? null : MutableString.CreateAscii(name);
                }

                /// <summary>The IANA name of the negotiated suite.</summary>
                [RubyMethod("cipher_suite")]
                public static MutableString CipherSuite(Engine/*!*/ self) {
                    string name = self._connection.CipherSuiteName;
                    return name == null ? null : MutableString.CreateAscii(name);
                }

                [RubyMethod("alpn_protocol")]
                public static MutableString AlpnProtocol(Engine/*!*/ self) {
                    string name = self._connection.ApplicationProtocol;
                    return name == null ? null : MutableString.CreateBinary(Encoding.ASCII.GetBytes(name));
                }

                [RubyMethod("server_name")]
                public static MutableString ServerName(Engine/*!*/ self) {
                    string name = self._connection.ServerName;
                    return name == null ? null : MutableString.CreateAscii(name);
                }

                [RubyMethod("verify_result")]
                public static int VerifyResult(Engine/*!*/ self) {
                    return self._connection.VerifyResult;
                }

                /// <summary>The distinguished names of the CAs the server asked for a client certificate from.</summary>
                [RubyMethod("acceptable_issuers")]
                public static RubyArray AcceptableIssuers(Engine/*!*/ self) {
                    string[] issuers = self._connection.AcceptableIssuers;
                    if (issuers == null) {
                        return null;
                    }
                    var result = new RubyArray();
                    foreach (string issuer in issuers) {
                        result.Add(MutableString.Create(issuer, RubyEncoding.UTF8));
                    }
                    return result;
                }

                private static object/*!*/ Want(TlsWant want) {
                    return ScriptingRuntimeHelpers.Int32ToObject(want == TlsWant.Write ? -2 : -1);
                }

                /// <summary>
                /// A failure as the Ruby exception MRI raises for it: an exception a Ruby callback raised
                /// comes back out as itself, a transport error as its Errno, the rest as SSLError.
                /// </summary>
                private Exception/*!*/ Translate(Exception/*!*/ error, bool handshake) {
                    error = TlsConnection.Unwrap(error);
                    if (_connection.CallbackError != null) {
                        return _connection.CallbackError;
                    }
                    if (error is SSLError || error is ObjectDisposedException && _connection.IsClosed) {
                        return error is SSLError ? error : RubyExceptions.CreateIOError("closed stream");
                    }
                    if (handshake && _connection.NoPeerCertificate) {
                        return new SSLError("peer did not return a certificate");
                    }
                    if (handshake && _connection.VerifyFailed) {
                        int code = _connection.VerifyResult;
                        return new SSLError("certificate verify failed (" + VerifyErrorString(code) + ")");
                    }
                    if (error is InvalidOperationException && !_connection.HandshakeDone) {
                        return new SSLError("SSL session is not started yet");
                    }
                    SocketException socketError = TlsConnection.FindSocketError(error);
                    if (socketError != null) {
                        switch (socketError.SocketErrorCode) {
                            case System.Net.Sockets.SocketError.ConnectionReset:
                                return new Errno.ConnectionResetError();
                            case System.Net.Sockets.SocketError.ConnectionAborted:
                                return new Errno.ConnectionAbortedError();
                            case System.Net.Sockets.SocketError.Shutdown:
                                return new Errno.PipeError();
                            case System.Net.Sockets.SocketError.NotConnected:
                                return new Errno.NotConnectedError();
                        }
                    }
                    return new SSLError(TlsConnection.Describe(error));
                }

                internal static string/*!*/ VerifyErrorString(int code) {
                    switch (code) {
                        case 0: return "ok";
                        case 1: return "unspecified certificate verification error";
                        case 7: return "certificate signature failure";
                        case 9: return "certificate is not yet valid";
                        case 10: return "certificate has expired";
                        case 18: return "self-signed certificate";
                        case 19: return "self-signed certificate in certificate chain";
                        case 20: return "unable to get local issuer certificate";
                        case 21: return "unable to verify the first certificate";
                        case 23: return "certificate revoked";
                        case 26: return "unsuitable certificate purpose";
                        case 28: return "certificate rejected";
                        case 50: return "application verification failure";
                        case 62: return "hostname mismatch";
                        case 79: return "invalid CA certificate";
                        default: return "certificate verification error " + code;
                    }
                }

                #region ITlsCallbacks

                bool ITlsCallbacks.WantsHello { get { return _hello != null; } }
                bool ITlsCallbacks.WantsClientCertificate { get { return _clientCertificate != null; } }
                bool ITlsCallbacks.WantsVerify { get { return _verify != null; } }

                // The proc answers [settings or nil, selected ALPN protocol or nil].
                TlsSettings ITlsCallbacks.Hello(TlsConnection connection, string serverName, IList<string> alpnOffered, out string alpnSelected) {
                    var offered = new RubyArray();
                    foreach (string protocol in alpnOffered) {
                        offered.Add(MutableString.CreateBinary(Encoding.ASCII.GetBytes(protocol)));
                    }
                    object answer = _hello.Call(null, serverName == null ? null : MutableString.CreateAscii(serverName), offered);
                    alpnSelected = null;
                    var pair = answer as IList<object>;
                    if (pair == null) {
                        return null;
                    }
                    if (pair.Count > 1 && pair[1] != null) {
                        alpnSelected = pair[1].ToString();
                    }
                    var settings = pair.Count > 0 ? pair[0] as Settings : null;
                    if (settings == null) {
                        return null;
                    }
                    TlsSettings copy = Copy(settings.Value);
                    return copy;
                }

                // The proc answers a certificate carrying its key (Settings__.certificate_with_key), or nil.
                X509Certificate2 ITlsCallbacks.ClientCertificate(TlsConnection connection, string[] acceptableIssuers) {
                    return _clientCertificate.Call(null) as X509Certificate2;
                }

                // The proc is called with (preverify_ok, error, chain as DER strings) and answers
                // [ok, error].
                bool ITlsCallbacks.Verify(TlsConnection connection, bool preverifyOk, ref int error) {
                    var chain = new RubyArray();
                    if (connection.PeerChain != null) {
                        foreach (X509Certificate2 certificate in connection.PeerChain) {
                            chain.Add(MutableString.CreateBinary(certificate.RawData));
                        }
                    }
                    object answer = _verify.Call(null, preverifyOk, ScriptingRuntimeHelpers.Int32ToObject(error), chain);
                    var pair = answer as IList<object>;
                    if (pair == null) {
                        return RubyOps.IsTrue(answer);
                    }
                    if (pair.Count > 1 && pair[1] is int) {
                        error = (int)pair[1];
                    }
                    return pair.Count > 0 && RubyOps.IsTrue(pair[0]);
                }

                #endregion
            }
        }
    }
}

#endif
