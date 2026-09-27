# OpenSSL::SSL -- SSLContext, SSLSocket and SSLServer, client and server -- over .NET's
# SslStream.
#
# The TLS itself is Src/Libraries/OpenSSL/TlsEngine.cs; its header explains how a blocking
# SslStream is made to answer non-blocking calls.  This file is the part of MRI's C extension
# that is policy rather than protocol (what an SSLContext resolves to, how a would-block becomes
# IO::WaitReadable or a wait on the socket), plus MRI's own lib/openssl/ssl.rb, most of which is
# taken over unchanged: SocketForwarder, verify_certificate_identity, SSLServer.
#
# What differs from MRI, because SslStream does not offer it:
#
#   * no session resumption objects (SSLSocket#session is nil, session_new_cb is never called),
#     no NPN, no renegotiation (renegotiation_cb sees the first handshake only), no keylog_cb,
#     no tmp_dh/ecdh_curves/groups/sigalgs (the platform chooses; #tmp_key is nil), no
#     finished messages or export_keying_material;
#   * a context has one certificate: add_certificate keeps the first key type added;
#   * a self-signed root in the chain is not sent (SslStreamCertificateContext drops it), so a
#     peer's #peer_cert_chain ends at the last intermediate;
#   * #ciphers= narrows the TLS 1.2 suites where the platform allows it (Linux/macOS; SChannel
#     takes them from system policy), and #security_level is recorded, not enforced;
#   * verify_callback is called once, for the peer's certificate, with the verdict on the whole
#     chain -- not once per chain element;
#   * the certificate check runs where .NET runs it, once the rest of the handshake is done; a
#     rejected certificate still fails #connect/#accept (our Finished is withheld and an alert
#     sent instead), as with OpenSSL.
#
# The non-blocking contract is MRI's: #connect_nonblock, #accept_nonblock, #read_nonblock and
# #write_nonblock raise SSLErrorWaitReadable / SSLErrorWaitWritable (or return :wait_readable /
# :wait_writable with exception: false), IO.select on the SSLSocket (its #to_io) is an honest
# readiness test for the ciphertext, and #pending counts decrypted bytes held here.  A
# write_nonblock that raised WaitWritable must be retried with the same data.

require 'openssl/buffering'
require 'ipaddr'
require 'socket'

module OpenSSL
  # OpenSSL's thread-local error queue.  Errors here are raised as they happen, so it is always
  # empty -- which is what callers (and CRuby's own test suite) check it for.
  def self.errors
    []
  end

  # The library in use; here that is the same thing OPENSSL_VERSION describes.
  OPENSSL_LIBRARY_VERSION = OPENSSL_VERSION unless const_defined?(:OPENSSL_LIBRARY_VERSION, false)

  module SSL
    class SSLError < OpenSSLError; end unless const_defined?(:SSLError, false)

    class SSLErrorWaitReadable < SSLError
      include IO::WaitReadable
    end

    class SSLErrorWaitWritable < SSLError
      include IO::WaitWritable
    end

    VERIFY_NONE = 0x00
    VERIFY_PEER = 0x01
    VERIFY_FAIL_IF_NO_PEER_CERT = 0x02
    VERIFY_CLIENT_ONCE = 0x04

    # OpenSSL 3.5's values, which is what CRuby 4.0 reports.
    OP_ALL = 0x80000850
    OP_ALLOW_CLIENT_RENEGOTIATION = 0x100
    OP_ALLOW_NO_DHE_KEX = 0x400
    OP_ALLOW_UNSAFE_LEGACY_RENEGOTIATION = 0x40000
    OP_CIPHER_SERVER_PREFERENCE = 0x400000
    OP_CLEANSE_PLAINTEXT = 0x2
    OP_CRYPTOPRO_TLSEXT_BUG = 0x80000000
    OP_DISABLE_TLSEXT_CA_NAMES = 0x200
    OP_DONT_INSERT_EMPTY_FRAGMENTS = 0x800
    OP_ENABLE_KTLS = 0x8
    OP_ENABLE_MIDDLEBOX_COMPAT = 0x100000
    OP_EPHEMERAL_RSA = 0x0
    OP_IGNORE_UNEXPECTED_EOF = 0x80
    OP_LEGACY_SERVER_CONNECT = 0x4
    OP_MICROSOFT_BIG_SSLV3_BUFFER = 0x0
    OP_MICROSOFT_SESS_ID_BUG = 0x0
    OP_MSIE_SSLV2_RSA_PADDING = 0x0
    OP_NETSCAPE_CA_DN_BUG = 0x0
    OP_NETSCAPE_CHALLENGE_BUG = 0x0
    OP_NETSCAPE_DEMO_CIPHER_CHANGE_BUG = 0x0
    OP_NETSCAPE_REUSE_CIPHER_CHANGE_BUG = 0x0
    OP_NO_ANTI_REPLAY = 0x1000000
    OP_NO_COMPRESSION = 0x20000
    OP_NO_ENCRYPT_THEN_MAC = 0x80000
    OP_NO_RENEGOTIATION = 0x40000000
    OP_NO_SESSION_RESUMPTION_ON_RENEGOTIATION = 0x10000
    OP_NO_SSLv2 = 0x0
    OP_NO_SSLv3 = 0x2000000
    OP_NO_TICKET = 0x4000
    OP_NO_TLSv1 = 0x4000000
    OP_NO_TLSv1_1 = 0x10000000
    OP_NO_TLSv1_2 = 0x8000000
    OP_NO_TLSv1_3 = 0x20000000
    OP_PKCS1_CHECK_1 = 0x0
    OP_PKCS1_CHECK_2 = 0x0
    OP_PRIORITIZE_CHACHA = 0x200000
    OP_SAFARI_ECDHE_ECDSA_BUG = 0x40
    OP_SINGLE_DH_USE = 0x0
    OP_SINGLE_ECDH_USE = 0x0
    OP_SSLEAY_080_CLIENT_DH_BUG = 0x0
    OP_SSLREF2_REUSE_CERT_TYPE_BUG = 0x0
    OP_TLSEXT_PADDING = 0x10
    OP_TLS_BLOCK_PADDING_BUG = 0x0
    OP_TLS_D5_BUG = 0x0
    OP_TLS_ROLLBACK_BUG = 0x800000

    SSL2_VERSION = 0x0002
    SSL3_VERSION = 0x0300
    TLS1_VERSION = 0x0301
    TLS1_1_VERSION = 0x0302
    TLS1_2_VERSION = 0x0303
    TLS1_3_VERSION = 0x0304

    # [OpenSSL name, IANA name (.NET's TlsCipherSuite), protocol, bits, authentication].  The
    # suites SslStream can negotiate, strongest first as `openssl ciphers` lists them.
    CIPHER_TABLE__ = [
      ["TLS_AES_256_GCM_SHA384", "TLS_AES_256_GCM_SHA384", "TLSv1.3", 256, :any],
      ["TLS_CHACHA20_POLY1305_SHA256", "TLS_CHACHA20_POLY1305_SHA256", "TLSv1.3", 256, :any],
      ["TLS_AES_128_GCM_SHA256", "TLS_AES_128_GCM_SHA256", "TLSv1.3", 128, :any],
      ["ECDHE-ECDSA-AES256-GCM-SHA384", "TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384", "TLSv1.2", 256, :ECDSA],
      ["ECDHE-RSA-AES256-GCM-SHA384", "TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384", "TLSv1.2", 256, :RSA],
      ["DHE-RSA-AES256-GCM-SHA384", "TLS_DHE_RSA_WITH_AES_256_GCM_SHA384", "TLSv1.2", 256, :RSA],
      ["ECDHE-ECDSA-CHACHA20-POLY1305", "TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256", "TLSv1.2", 256, :ECDSA],
      ["ECDHE-RSA-CHACHA20-POLY1305", "TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256", "TLSv1.2", 256, :RSA],
      ["DHE-RSA-CHACHA20-POLY1305", "TLS_DHE_RSA_WITH_CHACHA20_POLY1305_SHA256", "TLSv1.2", 256, :RSA],
      ["ECDHE-ECDSA-AES128-GCM-SHA256", "TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256", "TLSv1.2", 128, :ECDSA],
      ["ECDHE-RSA-AES128-GCM-SHA256", "TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256", "TLSv1.2", 128, :RSA],
      ["DHE-RSA-AES128-GCM-SHA256", "TLS_DHE_RSA_WITH_AES_128_GCM_SHA256", "TLSv1.2", 128, :RSA],
      ["ECDHE-ECDSA-AES256-SHA384", "TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA384", "TLSv1.2", 256, :ECDSA],
      ["ECDHE-RSA-AES256-SHA384", "TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA384", "TLSv1.2", 256, :RSA],
      ["DHE-RSA-AES256-SHA256", "TLS_DHE_RSA_WITH_AES_256_CBC_SHA256", "TLSv1.2", 256, :RSA],
      ["ECDHE-ECDSA-AES128-SHA256", "TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA256", "TLSv1.2", 128, :ECDSA],
      ["ECDHE-RSA-AES128-SHA256", "TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256", "TLSv1.2", 128, :RSA],
      ["DHE-RSA-AES128-SHA256", "TLS_DHE_RSA_WITH_AES_128_CBC_SHA256", "TLSv1.2", 128, :RSA],
      ["ECDHE-ECDSA-AES256-SHA", "TLS_ECDHE_ECDSA_WITH_AES_256_CBC_SHA", "TLSv1", 256, :ECDSA],
      ["ECDHE-RSA-AES256-SHA", "TLS_ECDHE_RSA_WITH_AES_256_CBC_SHA", "TLSv1", 256, :RSA],
      ["DHE-RSA-AES256-SHA", "TLS_DHE_RSA_WITH_AES_256_CBC_SHA", "SSLv3", 256, :RSA],
      ["ECDHE-ECDSA-AES128-SHA", "TLS_ECDHE_ECDSA_WITH_AES_128_CBC_SHA", "TLSv1", 128, :ECDSA],
      ["ECDHE-RSA-AES128-SHA", "TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA", "TLSv1", 128, :RSA],
      ["DHE-RSA-AES128-SHA", "TLS_DHE_RSA_WITH_AES_128_CBC_SHA", "SSLv3", 128, :RSA],
      ["AES256-GCM-SHA384", "TLS_RSA_WITH_AES_256_GCM_SHA384", "TLSv1.2", 256, :RSA, :kRSA],
      ["AES128-GCM-SHA256", "TLS_RSA_WITH_AES_128_GCM_SHA256", "TLSv1.2", 128, :RSA, :kRSA],
      ["AES256-SHA256", "TLS_RSA_WITH_AES_256_CBC_SHA256", "TLSv1.2", 256, :RSA, :kRSA],
      ["AES128-SHA256", "TLS_RSA_WITH_AES_128_CBC_SHA256", "TLSv1.2", 128, :RSA, :kRSA],
      ["AES256-SHA", "TLS_RSA_WITH_AES_256_CBC_SHA", "SSLv3", 256, :RSA, :kRSA],
      ["AES128-SHA", "TLS_RSA_WITH_AES_128_CBC_SHA", "SSLv3", 128, :RSA, :kRSA],
      ["ADH-AES256-GCM-SHA384", "TLS_DH_anon_WITH_AES_256_GCM_SHA384", "TLSv1.2", 256, :NULL],
      ["ADH-AES128-GCM-SHA256", "TLS_DH_anon_WITH_AES_128_GCM_SHA256", "TLSv1.2", 128, :NULL],
      ["AECDH-AES256-SHA", "TLS_ECDH_anon_WITH_AES_256_CBC_SHA", "TLSv1", 256, :NULL],
      ["AECDH-AES128-SHA", "TLS_ECDH_anon_WITH_AES_128_CBC_SHA", "TLSv1", 128, :NULL],
    ].freeze

    class SSLContext
      SESSION_CACHE_OFF = 0x0000
      SESSION_CACHE_CLIENT = 0x0001
      SESSION_CACHE_SERVER = 0x0002
      SESSION_CACHE_BOTH = 0x0003
      SESSION_CACHE_NO_AUTO_CLEAR = 0x0080
      SESSION_CACHE_NO_INTERNAL_LOOKUP = 0x0100
      SESSION_CACHE_NO_INTERNAL_STORE = 0x0200
      SESSION_CACHE_NO_INTERNAL = 0x0300

      DEFAULT_PARAMS = { # :nodoc:
        :verify_mode => OpenSSL::SSL::VERIFY_PEER,
        :verify_hostname => true,
        :options => -> {
          opts = OpenSSL::SSL::OP_ALL
          opts &= ~OpenSSL::SSL::OP_DONT_INSERT_EMPTY_FRAGMENTS
          opts |= OpenSSL::SSL::OP_NO_COMPRESSION
          opts
        }.call
      }.freeze

      DEFAULT_CERT_STORE = OpenSSL::X509::Store.new # :nodoc:
      DEFAULT_CERT_STORE.set_default_paths

      # What OpenSSL starts a context with: OP_NO_COMPRESSION | OP_ENABLE_MIDDLEBOX_COMPAT.
      DEFAULT_OPTIONS__ = 0x120000 # :nodoc:

      attr_accessor :cert, :key, :client_ca, :ca_file, :ca_path, :timeout, :verify_mode,
                    :verify_depth, :renegotiation_cb, :verify_callback, :cert_store,
                    :extra_chain_cert, :client_cert_cb, :session_id_context, :tmp_dh_callback,
                    :session_get_cb, :session_new_cb, :session_remove_cb, :verify_hostname,
                    :keylog_cb, :alpn_protocols, :alpn_select_cb,
                    :servername_cb, :security_level, :session_cache_mode, :session_cache_size
      alias ssl_timeout timeout
      alias ssl_timeout= timeout=

      def initialize(version = nil)
        @options = DEFAULT_OPTIONS__
        @min_version = @max_version = nil
        @ciphers = nil
        @ciphersuites = nil
        @certificates = []
        @session_cache_mode = SESSION_CACHE_SERVER
        @session_cache_size = 1024 * 20
        @security_level = 2
        @enable_fallback_scsv = false
        self.ssl_version = version if version
        self.verify_mode = OpenSSL::SSL::VERIFY_NONE
        self.verify_hostname = false
      end

      # A context holds state that cannot be copied; MRI undefines this too.
      undef_method :initialize_copy

      def set_params(params = {})
        params = DEFAULT_PARAMS.merge(params)
        self.options |= params.delete(:options) # set before min_version/max_version
        params.each { |name, value| __send__("#{name}=", value) }
        if verify_mode != OpenSSL::SSL::VERIFY_NONE
          unless ca_file or ca_path or cert_store
            self.cert_store = DEFAULT_CERT_STORE
          end
        end
        params
      end

      def ssl_version=(meth)
        meth = meth.to_s if meth.is_a?(Symbol)
        if /(?<type>_client|_server)\z/ =~ meth
          meth = $`
          warn "#{caller(1, 1)[0]}: method type #{type.inspect} is ignored" if $VERBOSE
        end
        version = METHODS_MAP[meth.intern] or
          raise ArgumentError, "unknown SSL method `%s'" % meth
        self.min_version = self.max_version = version
      end

      METHODS_MAP = {
        SSLv23: 0,
        SSLv2: OpenSSL::SSL::SSL2_VERSION,
        SSLv3: OpenSSL::SSL::SSL3_VERSION,
        TLSv1: OpenSSL::SSL::TLS1_VERSION,
        TLSv1_1: OpenSSL::SSL::TLS1_1_VERSION,
        TLSv1_2: OpenSSL::SSL::TLS1_2_VERSION,
      }.freeze
      private_constant :METHODS_MAP

      METHODS = METHODS_MAP.flat_map { |name,| [name, :"#{name}_client", :"#{name}_server"] }.freeze
      deprecate_constant :METHODS

      def min_version=(version)
        __check_frozen
        @min_version = __proto_version(version)
      end

      def max_version=(version)
        __check_frozen
        @max_version = __proto_version(version)
      end

      def options
        @options
      end

      def options=(value)
        __check_frozen
        @options = value.nil? ? OpenSSL::SSL::OP_ALL : Integer(value)
      end

      def enable_fallback_scsv
        @enable_fallback_scsv = true
        nil
      end

      # The TLS 1.2-and-older suites, as [name, version, bits, algorithm bits].
      def ciphers
        list = @ciphers || __default_ciphers
        tls13 = @ciphersuites || CIPHER_TABLE__.select { |row| row[2] == "TLSv1.3" }
        (tls13 + list).map { |name, _, version, bits| [name, version, bits, bits] }
      end

      def ciphers=(value)
        __check_frozen
        @ciphers = value.nil? ? nil : __parse_ciphers(value, false)
      end

      def ciphersuites=(value)
        __check_frozen
        @ciphersuites = value.nil? ? nil : __parse_ciphers(value, true)
      end

      def ecdh_curves=(value)
        __check_frozen
        @groups = value
      end

      def groups=(value)
        __check_frozen
        @groups = value
      end

      def sigalgs=(value)
        __check_frozen
        @sigalgs = value
      end

      def client_sigalgs=(value)
        __check_frozen
        @client_sigalgs = value
      end

      def tmp_dh=(dh)
        __check_frozen
        @tmp_dh = dh
      end

      def add_certificate(cert, key, extra_certs = nil)
        __check_frozen
        unless cert.is_a?(OpenSSL::X509::Certificate)
          raise TypeError, "wrong argument type #{cert.class} (expected OpenSSL/X509)"
        end
        unless key.is_a?(OpenSSL::PKey::PKey)
          raise TypeError, "wrong argument type #{key.class} (expected OpenSSL/EVP_PKEY)"
        end
        __certificate_with_key(cert, key)
        @certificates << [cert, key, extra_certs ? Array(extra_certs) : nil]
        self
      end

      def session_add(session)
        false
      end

      def session_remove(session)
        false
      end

      def session_cache_stats
        { cache_num: 0, connect: 0, connect_good: 0, connect_renegotiate: 0, accept: 0,
          accept_good: 0, accept_renegotiate: 0, cache_hits: 0, cb_hits: 0, cache_misses: 0,
          cache_full: 0, timeouts: 0 }
      end

      def flush_sessions(time = nil)
        self
      end

      # Resolves the context into the settings a connection is made with, and freezes it.
      # true the first time, nil after that.
      def setup
        return nil if frozen?
        __resolve
        __freeze__
        true
      end

      alias __freeze__ freeze
      private :__freeze__
      alias freeze setup

      def __settings # :nodoc:
        setup
        @settings__
      end

      private

      def __check_frozen
        raise FrozenError, "can't modify frozen #{self.class}: #{inspect}" if frozen?
      end

      PROTO_NAMES__ = {
        "SSL2" => OpenSSL::SSL::SSL2_VERSION, "SSL3" => OpenSSL::SSL::SSL3_VERSION,
        "TLS1" => OpenSSL::SSL::TLS1_VERSION, "TLS1_1" => OpenSSL::SSL::TLS1_1_VERSION,
        "TLS1_2" => OpenSSL::SSL::TLS1_2_VERSION, "TLS1_3" => OpenSSL::SSL::TLS1_3_VERSION,
      }.freeze

      def __proto_version(version)
        case version
        when nil then nil
        when Integer then version
        when Symbol, String
          PROTO_NAMES__[version.to_s] or raise ArgumentError, "unrecognized version #{version.inspect}"
        else
          raise TypeError, "no implicit conversion of #{version.class} into Integer"
        end
      end

      def __default_ciphers
        CIPHER_TABLE__.reject { |row| row[2] == "TLSv1.3" || row[4] == :NULL }
      end

      # OpenSSL's cipher-list syntax, for the names and keywords that mean something to the
      # suites in CIPHER_TABLE__.
      def __parse_ciphers(value, tls13)
        spec = value.is_a?(Array) ? value.map { |v| v.is_a?(Array) ? v.first : v }.join(":") : value.to_str
        pool = CIPHER_TABLE__.select { |row| (row[2] == "TLSv1.3") == tls13 }
        chosen = []
        banned = []
        spec.split(/[:, ]+/).each do |token|
          next if token.empty?
          if token.start_with?("@")
            chosen.sort_by! { |row| -row[3] } if token == "@STRENGTH"
            next
          end
          op = token[0] if "!-+".include?(token[0])
          token = token[1..] if op
          rows = token.split("+").inject(pool) { |set, word| set & __cipher_keyword(word, pool) }
          case op
          when "!" then banned |= rows; chosen -= rows
          when "-" then chosen -= rows
          when "+" then moved = chosen & rows; chosen = (chosen - moved) + moved
          else chosen |= (rows - banned)
          end
        end
        if chosen.empty?
          raise SSLError, tls13 ? "SSL_CTX_set_ciphersuites: no cipher match" :
                                  "SSL_CTX_set_cipher_list: no cipher match"
        end
        chosen
      end

      def __cipher_keyword(word, pool)
        case word
        when "ALL", "DEFAULT", "HIGH", "COMPLEMENTOFDEFAULT", "SECURE" then pool.reject { |r| r[4] == :NULL && word != "ALL" }
        when "aNULL", "ADH", "AECDH", "eNULL", "NULL", "COMPLEMENTOFALL" then pool.select { |r| r[4] == :NULL }
        when "aRSA", "RSA" then pool.select { |r| r[4] == :RSA }
        when "kRSA" then pool.select { |r| r[5] == :kRSA }
        when "aECDSA", "ECDSA" then pool.select { |r| r[4] == :ECDSA }
        when "ECDHE", "EECDH", "kECDHE", "ECDH" then pool.select { |r| r[0].start_with?("ECDHE") || r[0].start_with?("AECDH") }
        when "DHE", "EDH", "kDHE", "DH" then pool.select { |r| r[0].start_with?("DHE") || r[0].start_with?("ADH") }
        when "AES", "AES128", "AES256" then pool.select { |r| r[0].include?(word == "AES" ? "AES" : word) }
        when "AESGCM" then pool.select { |r| r[0].include?("GCM") }
        when "CHACHA20" then pool.select { |r| r[0].include?("CHACHA20") }
        when "SHA", "SHA1" then pool.select { |r| r[0].end_with?("-SHA") }
        when "SHA256", "SHA384" then pool.select { |r| r[0].end_with?(word) }
        when "TLSv1.2" then pool.select { |r| r[2] == "TLSv1.2" }
        when "TLSv1", "SSLv3" then pool.select { |r| r[2] == word }
        when "MEDIUM", "LOW", "EXPORT", "RC4", "MD5", "DES", "3DES", "PSK", "SRP", "CAMELLIA", "ARIA" then []
        else pool.select { |r| r[0] == word || r[1] == word }
        end
      end

      def __certificate_with_key(cert, key)
        OpenSSL::SSL::Settings__.certificate_with_key(cert.__clr_certificate, key.__clr_key)
      rescue OpenSSL::SSL::SSLError => e
        raise OpenSSL::SSL::SSLError, "SSL_CTX_use_PrivateKey: #{e.message}"
      end

      # Everything a connection needs, computed once.
      def __resolve
        s = OpenSSL::SSL::Settings__.new
        cert, key, chain = @certificates.first
        if @cert || @key
          raise OpenSSL::SSL::SSLError, "SSL_CTX_use_PrivateKey: no certificate assigned" if @cert.nil?
          raise OpenSSL::SSL::SSLError, "SSL_CTX_use_certificate: no private key assigned" if @key.nil?
          cert, key, chain = @cert, @key, @extra_chain_cert
        end

        anchors, intermediates, system = __trust
        if cert
          if chain.nil?
            # OpenSSL completes the chain from the context's certificate store when
            # extra_chain_cert is not given.
            chain = __auto_chain(cert, anchors + intermediates)
          end
          s.certificate(__certificate_with_key(cert, key), chain.map { |c| c.__clr_certificate })
        end

        mode = @verify_mode || OpenSSL::SSL::VERIFY_NONE
        s.verify(mode & OpenSSL::SSL::VERIFY_PEER != 0, mode & OpenSSL::SSL::VERIFY_FAIL_IF_NO_PEER_CERT != 0)
        s.trust(anchors.map(&:__clr_certificate), intermediates.map(&:__clr_certificate), system)

        s.protocols(__protocol_versions)

        s.alpn(__alpn_list(@alpn_protocols)) if @alpn_protocols
        if @ciphers || @ciphersuites
          tls13 = @ciphersuites || CIPHER_TABLE__.select { |row| row[2] == "TLSv1.3" }
          s.cipher_suites((tls13 + (@ciphers || __default_ciphers)).map { |row| row[1] })
        end
        if @client_ca
          s.client_cas(Array(@client_ca).map(&:__clr_certificate))
        end
        @settings__ = s
      end

      def __trust
        certificates = []
        system = false
        if @cert_store
          certificates.concat(@cert_store.__certificates)
          system = @cert_store.__default_paths?
        end
        if @ca_file
          unless File.file?(@ca_file)
            raise OpenSSL::SSL::SSLError, "SSL_CTX_load_verify_locations: no certificate or crl found"
          end
          loaded = OpenSSL::X509::Store.new.add_file(@ca_file).__certificates
          raise OpenSSL::SSL::SSLError, "SSL_CTX_load_verify_locations: no certificate or crl found" if loaded.empty?
          certificates.concat(loaded)
          # The file is read into the context's store, which the caller can see.
          loaded.each { |c| @cert_store.add_cert(c) } if @cert_store
        end
        if @ca_path
          certificates.concat(OpenSSL::X509::Store.new.add_path(@ca_path).__certificates)
        end
        certificates.uniq! { |c| c.to_der }
        anchors, intermediates = certificates.partition { |c| c.subject.eql?(c.issuer) }
        [anchors, intermediates, system]
      end

      def __auto_chain(cert, pool)
        chain = []
        current = cert
        10.times do
          break if current.subject.eql?(current.issuer)
          issuer = pool.find { |c| c.subject.eql?(current.issuer) }
          break if issuer.nil? || chain.include?(issuer)
          chain << issuer
          current = issuer
        end
        chain
      end

      VERSION_OPTIONS__ = {
        OpenSSL::SSL::TLS1_VERSION => OpenSSL::SSL::OP_NO_TLSv1,
        OpenSSL::SSL::TLS1_1_VERSION => OpenSSL::SSL::OP_NO_TLSv1_1,
        OpenSSL::SSL::TLS1_2_VERSION => OpenSSL::SSL::OP_NO_TLSv1_2,
        OpenSSL::SSL::TLS1_3_VERSION => OpenSSL::SSL::OP_NO_TLSv1_3,
      }.freeze

      # The versions min_version, max_version and the OP_NO_* options leave, for SslStream; an
      # empty list when none of them is set, which leaves the choice to the platform.  An open
      # bottom is TLS 1.2, the platform's own floor.  SSL 3.0 and older do not exist here, so a
      # context asking only for them gets no versions, and every handshake fails.
      def __protocol_versions
        disabled = VERSION_OPTIONS__.values.inject(:|)
        min = @min_version.to_i
        max = @max_version.to_i
        return [] if min == 0 && max == 0 && (@options & disabled) == 0
        # 0, like nil, leaves that end to the library.
        lo = min == 0 ? OpenSSL::SSL::TLS1_2_VERSION : min
        hi = max == 0 ? OpenSSL::SSL::TLS1_3_VERSION : max
        allowed = VERSION_OPTIONS__.keys.select do |v|
          v >= lo && v <= hi && (@options & VERSION_OPTIONS__[v]) == 0
        end
        allowed.empty? ? [0] : allowed
      end

      def __alpn_list(protocols)
        protocols.map do |p|
          p = p.to_s
          raise ArgumentError, "protocol name too long" if p.bytesize > 255
          p
        end
      end
    end

    module SocketForwarder
      def fileno
        to_io.fileno
      end

      def addr
        to_io.addr
      end

      def peeraddr
        to_io.peeraddr
      end

      def local_address
        to_io.local_address
      end

      def remote_address
        to_io.remote_address
      end

      def setsockopt(level, optname, optval)
        to_io.setsockopt(level, optname, optval)
      end

      def getsockopt(level, optname)
        to_io.getsockopt(level, optname)
      end

      def fcntl(*args)
        to_io.fcntl(*args)
      end

      def closed?
        to_io.closed?
      end

      def do_not_reverse_lookup=(flag)
        to_io.do_not_reverse_lookup = flag
      end

      def close_on_exec=(value)
        to_io.close_on_exec = value
      end

      def close_on_exec?
        to_io.close_on_exec?
      end

      def wait(*args)
        to_io.wait(*args)
      end

      def wait_readable(*args)
        to_io.wait_readable(*args)
      end

      def wait_writable(*args)
        to_io.wait_writable(*args)
      end

      if IO.method_defined?(:timeout)
        def timeout
          to_io.timeout
        end

        def timeout=(value)
          to_io.timeout = value
        end
      end
    end

    def verify_certificate_identity(cert, hostname)
      should_verify_common_name = true
      cert.extensions.each { |ext|
        next if ext.oid != "subjectAltName"
        ostr = OpenSSL::ASN1.decode(ext.to_der).value.last
        sequence = OpenSSL::ASN1.decode(ostr.value)
        sequence.value.each { |san|
          case san.tag
          when 2 # dNSName in GeneralName (RFC5280)
            should_verify_common_name = false
            return true if verify_hostname(hostname, san.value)
          when 7 # iPAddress in GeneralName (RFC5280)
            should_verify_common_name = false
            if san.value.size == 4 || san.value.size == 16
              begin
                return true if san.value == IPAddr.new(hostname).hton
              rescue IPAddr::InvalidAddressError
              end
            end
          end
        }
      }
      if should_verify_common_name
        cert.subject.to_a.each { |oid, value|
          if oid == "CN"
            return true if verify_hostname(hostname, value)
          end
        }
      end
      return false
    end
    module_function :verify_certificate_identity

    def verify_hostname(hostname, san) # :nodoc:
      return false unless san.ascii_only?
      return false unless hostname.ascii_only?

      san_parts = san.downcase.split(".")
      return san == hostname if san_parts.size < 2

      host_parts = hostname.downcase.split(".")
      return false unless san_parts.size == host_parts.size
      return false unless verify_wildcard(host_parts.shift, san_parts.shift)

      san_parts.join(".") == host_parts.join(".")
    end
    module_function :verify_hostname

    def verify_wildcard(domain_component, san_component) # :nodoc:
      parts = san_component.split("*", -1)

      return false if parts.size > 2
      return san_component == domain_component if parts.size == 1
      return false if domain_component.start_with?("xn--") && san_component != "*"

      parts[0].length + parts[1].length < domain_component.length &&
      domain_component.start_with?(parts[0]) &&
      domain_component.end_with?(parts[1])
    end
    module_function :verify_wildcard

    class SSLSocket
      include Buffering
      include SocketForwarder

      attr_reader :io, :context
      alias to_io io
      attr_accessor :sync_close

      undef_method :initialize_copy

      def initialize(io, context = nil, sync_close: false)
        if context.nil?
          context = OpenSSL::SSL::SSLContext.new
        elsif !context.is_a?(OpenSSL::SSL::SSLContext)
          raise TypeError, "wrong argument type #{context.class} (expected OpenSSL/SSL/CTX)"
        end
        unless io.is_a?(IO) && io.respond_to?(:fileno)
          raise TypeError, "wrong argument type #{io.class} (expected File)"
        end
        @io = io
        @context = context
        @context.setup
        @sync_close = sync_close
        @hostname = nil
        @engine = nil
        @server = nil
        super()
        @sync = true
      end

      def hostname
        @hostname
      end

      def hostname=(name)
        raise OpenSSL::SSL::SSLError, "SSL_set_tlsext_host_name: handshake already started" if @engine&.started?
        @hostname = name.nil? ? nil : name.to_str
      end

      def connect
        __start(false)
        __handshake(false, true)
        self
      end

      def connect_nonblock(exception: true)
        __start(false)
        result = __handshake(true, exception)
        result == true ? self : result
      end

      def accept
        __start(true)
        __handshake(false, true)
        self
      end

      def accept_nonblock(exception: true)
        __start(true)
        result = __handshake(true, exception)
        result == true ? self : result
      end

      def sysread(length, buffer = nil)
        __read(length, buffer, false, true)
      end

      def syswrite(data)
        __write(data, false, true)
      end

      def stop
        @engine&.shutdown
        nil
      end
      private :stop

      def sysclose
        return if closed?
        stop
        @engine&.close
        io.close if sync_close
        nil
      end

      def closed?
        @io.closed?
      end

      def post_connection_check(hostname)
        if peer_cert.nil?
          raise SSLError, "Peer verification enabled, but no certificate received."
        end
        unless OpenSSL::SSL.verify_certificate_identity(peer_cert, hostname)
          raise SSLError, "hostname \"#{hostname}\" does not match the server certificate"
        end
        true
      end

      # There are no resumable session objects; see the file header.
      def session
        nil
      end

      def session=(session)
        session
      end

      def session_reused?
        __started!
        false
      end

      def close_read
      end

      def close_write
        stop
      end

      def cert
        return nil unless @engine&.established?
        der = @engine.local_certificate
        der && OpenSSL::X509::Certificate.new(der)
      end

      def peer_cert
        return nil if @engine.nil?
        der = @engine.peer_certificate
        der && OpenSSL::X509::Certificate.new(der)
      end

      def peer_cert_chain
        return nil if @engine.nil?
        ders = @engine.peer_chain
        ders && ders.map { |der| OpenSSL::X509::Certificate.new(der) }
      end

      def ssl_version
        @engine&.protocol
      end

      def cipher
        suite = @engine&.cipher_suite
        return nil if suite.nil?
        row = CIPHER_TABLE__.find { |r| r[1] == suite }
        return [row[0], ssl_version, row[3], row[3]] if row
        [suite, ssl_version, 0, 0]
      end

      def state
        return "SSLNONE" if @engine.nil? || !@engine.started?
        @engine.established? ? "SSLOK " : "SSLHS "
      end

      def pending
        @engine ? @engine.pending : 0
      end

      def verify_result
        @engine ? @engine.verify_result : OpenSSL::X509::V_OK
      end

      def client_ca
        if @server
          return nil unless @context.client_ca
          return Array(@context.client_ca).map(&:subject)
        end
        issuers = @engine&.acceptable_issuers
        issuers && issuers.map { |dn| OpenSSL::X509::Name.__from_clr_dn(dn) }
      end

      def alpn_protocol
        @engine&.alpn_protocol
      end

      def npn_protocol
        nil
      end

      def tmp_key
        nil
      end

      def finished_message
        nil
      end

      def peer_finished_message
        nil
      end

      def export_keying_material(label, length, context = nil)
        raise NotImplementedError, "export_keying_material: SslStream does not expose the TLS exporter"
      end

      def inspect
        "#<#{self.class}:0x%016x>" % (object_id << 1)
      end

      class << self
        def open(remote_host, remote_port, local_host = nil, local_port = nil, context: nil)
          sock = ::TCPSocket.open(remote_host, remote_port, local_host, local_port)
          if context.nil?
            OpenSSL::SSL::SSLSocket.new(sock)
          else
            OpenSSL::SSL::SSLSocket.new(sock, context)
          end
        end
      end

      private

      def sysread_nonblock(length, buffer = nil, exception: true)
        __read(length, buffer, true, exception)
      end

      def syswrite_nonblock(data, exception: true)
        __write(data, true, exception)
      end

      def client_cert_cb
        @context.client_cert_cb
      end

      def session_new_cb
        @context.session_new_cb
      end

      def session_get_cb
        @context.session_get_cb
      end

      def using_anon_cipher?
        false
      end

      def __started!
        unless @engine&.established?
          raise OpenSSL::SSL::SSLError, "SSL session is not started yet"
        end
      end

      def __start(server)
        return if @engine
        @server = server
        @engine = OpenSSL::SSL::Engine__.new(@io, server)
        ctx = @context
        # MRI calls renegotiation_cb at the start of every server handshake, the first included;
        # SslStream allows no renegotiation, so the first is the only one.
        ctx.renegotiation_cb.call(self) if server && ctx.renegotiation_cb
        hello = if server && (ctx.servername_cb || ctx.alpn_select_cb)
          method(:__hello).to_proc
        end
        client_cert = if !server && ctx.client_cert_cb && ctx.cert.nil?
          method(:__client_cert).to_proc
        end
        verify = if ctx.verify_callback
          method(:__verify).to_proc
        end
        check = !server && ctx.verify_hostname && (ctx.verify_mode || 0) & OpenSSL::SSL::VERIFY_PEER != 0
        @engine.start(ctx.__settings, server ? nil : @hostname, check ? true : false, hello, client_cert, verify)
      end

      def __handshake(nonblock, exception)
        loop do
          result = begin
            @engine.handshake
          rescue OpenSSL::SSL::SSLError => e
            raise e.class, __handshake_message(e.message)
          end
          return true if result == true
          if nonblock
            unless exception
              return result == -1 ? :wait_readable : :wait_writable
            end
            if result == -1
              raise OpenSSL::SSL::SSLErrorWaitReadable, "read would block"
            else
              raise OpenSSL::SSL::SSLErrorWaitWritable, "write would block"
            end
          end
          __wait(result)
        end
      end

      def __handshake_message(reason)
        peer = begin
          address = @io.remote_address
          address.ip? ? "#{address.ip_address}:#{address.ip_port}" : "(null)"
        rescue StandardError
          "(null)"
        end
        "SSL_#{@server ? 'accept' : 'connect'} returned=1 errno=0 peeraddr=#{peer} state=error: #{reason}"
      end

      def __wait(want)
        timeout = @io.respond_to?(:timeout) ? @io.timeout : nil
        ready = want == -1 ? @io.wait_readable(timeout) : @io.wait_writable(timeout)
        raise IO::TimeoutError, "Blocking operation timed out!" unless ready
      end

      def __read(length, buffer, nonblock, exception)
        length = Integer(length)
        raise ArgumentError, "negative length #{length} given" if length < 0
        buffer = buffer.to_str unless buffer.nil?
        __started!
        if length == 0
          buffer&.clear
          return buffer || "".b
        end
        loop do
          result = @engine.read(length, nil)
          case result
          when String
            return buffer ? buffer.replace(result) : result
          when nil
            return nil if nonblock && !exception
            raise EOFError, "end of file reached"
          else
            if nonblock
              unless exception
                return result == -1 ? :wait_readable : :wait_writable
              end
              if result == -1
                raise OpenSSL::SSL::SSLErrorWaitReadable, "read would block"
              else
                raise OpenSSL::SSL::SSLErrorWaitWritable, "write would block"
              end
            end
            __wait(result)
          end
        end
      end

      def __write(data, nonblock, exception)
        data = data.to_s unless data.respond_to?(:to_str)
        data = data.to_str
        __started!
        loop do
          result = @engine.write(data)
          return result if result >= 0
          if nonblock
            unless exception
              return result == -1 ? :wait_readable : :wait_writable
            end
            if result == -1
              raise OpenSSL::SSL::SSLErrorWaitReadable, "read would block"
            else
              raise OpenSSL::SSL::SSLErrorWaitWritable, "write would block"
            end
          end
          __wait(result)
        end
      end

      # Server: the ClientHello is in.  Answers [settings of the context to continue with or nil,
      # the ALPN protocol chosen or nil].
      def __hello(servername, offered)
        settings = nil
        if servername && (cb = @context.servername_cb)
          chosen = cb.call([self, servername])
          unless chosen.nil?
            unless chosen.is_a?(OpenSSL::SSL::SSLContext)
              raise ArgumentError, "servername_cb must return an OpenSSL::SSL::SSLContext object or nil"
            end
            chosen.setup
            @context = chosen
            settings = chosen.__settings
          end
        end
        selected = nil
        if (cb = @context.alpn_select_cb) && !offered.empty?
          selected = cb.call(offered)
          selected = String.try_convert(selected) or
            raise TypeError, "no implicit conversion of #{selected.nil? ? 'nil' : selected.class} into String"
          unless offered.include?(selected)
            raise OpenSSL::SSL::SSLError, "alpn_select_cb returned a protocol the client did not offer"
          end
        end
        [settings, selected]
      end

      # Client: the server asked for a certificate.
      def __client_cert
        cert, key = @context.client_cert_cb.call(self)
        return nil unless cert && key
        OpenSSL::SSL::Settings__.certificate_with_key(cert.__clr_certificate, key.__clr_key)
      rescue Exception
        nil
      end

      def __verify(preverify_ok, error, chain_ders)
        chain = chain_ders.map { |der| OpenSSL::X509::Certificate.new(der) }
        store_ctx = OpenSSL::X509::StoreContext.__for_callback(chain, error)
        ok = @context.verify_callback.call(preverify_ok, store_ctx)
        [ok ? true : false, store_ctx.error]
      rescue Exception
        warn "exception in verify_callback is ignored", uplevel: 0 if $VERBOSE
        [false, OpenSSL::X509::V_ERR_CERT_REJECTED]
      end
    end

    class SSLServer
      include SocketForwarder
      attr_accessor :start_immediately

      def initialize(svr, ctx)
        @svr = svr
        @ctx = ctx
        unless ctx.session_id_context
          prng = ::Random.new($0.hash)
          session_id = prng.bytes(16).unpack1('H*')
          @ctx.session_id_context = session_id
        end
        @start_immediately = true
      end

      def to_io
        @svr
      end

      def listen(backlog = Socket::SOMAXCONN)
        @svr.listen(backlog)
      end

      def shutdown(how = Socket::SHUT_RDWR)
        @svr.shutdown(how)
      end

      def accept
        sock, = @svr.accept
        begin
          ssl = OpenSSL::SSL::SSLSocket.new(sock, @ctx)
          ssl.sync_close = true
          ssl.accept if @start_immediately
          ssl
        rescue Exception => ex
          if ssl
            ssl.close
          else
            sock.close
          end
          raise ex
        end
      end

      def close
        @svr.close
      end
    end

    # Session resumption objects are not available over SslStream; the class exists so that
    # code which names it (rescues SessionError, checks is_a?) loads.
    class Session
      class SessionError < OpenSSLError; end

      def initialize(*)
        raise SessionError, "SSL sessions are not available on IronRuby"
      end
    end
  end
end
