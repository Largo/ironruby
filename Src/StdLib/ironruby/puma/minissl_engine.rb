# frozen_string_literal: true
#
# Puma::MiniSSL's native half - SSLContext, Engine and SSLError, which puma's C extension
# (ext/puma_http11/mini_ssl.c) defines over OpenSSL memory BIOs - for IronRuby.
#
# The engine is the one OpenSSL::SSL::SSLSocket runs on (Src/Libraries/OpenSSL/TlsEngine.cs):
# .NET's SslStream over an in-memory pipe.  Here the pipe is not attached to a socket: puma reads
# the socket itself and hands the ciphertext to #inject, asks #read for plaintext (nil: need more
# input), and sends what #extract gives it.  That is exactly the memory-BIO contract of the C
# extension, so puma's own Ruby (puma/minissl.rb, unchanged) drives it without knowing.
#
# The handshake runs inside #read, as SSL_read does it; #init? is true until it is done.  Messages
# of Puma::MiniSSL::SSLError follow the C extension's ("OpenSSL certificate verification error:
# ... - N", "OpenSSL error: ... - N"), because puma's log lines and its tests quote them.
#
# OpenSSL (the Ruby library) is loaded only when a context is made, so a plain-HTTP puma does
# not pay for it at boot.

module Puma
  module MiniSSL
    # Puma prints these at boot and compares the version with 1.1.1 to decide HAS_TLS1_3.
    OPENSSL_VERSION = "OpenSSL 3.0.0 (IronRuby, .NET SslStream)"
    OPENSSL_LIBRARY_VERSION = OPENSSL_VERSION
    OPENSSL_NO_SSL3 = true
    OPENSSL_NO_TLS1 = false
    OPENSSL_NO_TLS1_1 = false

    class SSLError < StandardError; end

    def self.check
      nil
    end

    # What a Puma::MiniSSL::Context resolves to: an OpenSSL::SSL::SSLContext, set up once and
    # shared by every connection of the listener.
    class SSLContext
      def initialize(mini_ssl_ctx)
        require 'openssl'
        ctx = OpenSSL::SSL::SSLContext.new

        chain = []
        if (path = mini_ssl_ctx.cert)
          chain = __certificates(__read(path, "SSL_CTX_use_certificate_chain_file", path),
                                 "SSL_CTX_use_certificate_chain_file", "error in file '#{path}'")
        end

        password = nil
        if mini_ssl_ctx.key_password_command
          password = mini_ssl_ctx.key_password
        end

        key = nil
        if (path = mini_ssl_ctx.key)
          key = __key(__read(path, "SSL_CTX_use_PrivateKey_file", path), password,
                      "SSL_CTX_use_PrivateKey_file", "error in file '#{path}'")
        end

        if (pem = mini_ssl_ctx.cert_pem)
          chain = __certificates(pem, "PEM_read_bio_X509", "error with parameter 'cert_pem'")
        end

        if (pem = mini_ssl_ctx.key_pem)
          key = __key(pem, password, "SSL_CTX_use_PrivateKey", "error with parameter 'key_pem'")
        end

        unless chain.empty?
          ctx.cert = chain.first
          # A lone certificate is completed from the CA file, as OpenSSL does.
          ctx.extra_chain_cert = chain[1..] if chain.size > 1
        end
        ctx.key = key if key

        if (path = mini_ssl_ctx.ca)
          store = OpenSSL::X509::Store.new
          begin
            store.add_file(path)
          rescue StandardError, SystemCallError => e
            raise SSLError, "SSL_CTX_load_verify_locations: error in file '#{path}': #{e.message}"
          end
          if store.__certificates.empty?
            raise SSLError, "SSL_CTX_load_verify_locations: error in file '#{path}': no certificate or crl found"
          end
          ctx.cert_store = store
        end

        ctx.verify_mode = mini_ssl_ctx.verify_mode || OpenSSL::SSL::VERIFY_NONE

        if mini_ssl_ctx.no_tlsv1_1 && mini_ssl_ctx.no_tlsv1_1 != 'false'
          ctx.min_version = OpenSSL::SSL::TLS1_2_VERSION
        elsif mini_ssl_ctx.no_tlsv1 && mini_ssl_ctx.no_tlsv1 != 'false'
          ctx.min_version = OpenSSL::SSL::TLS1_1_VERSION
        end

        # The C extension ignores a cipher list OpenSSL rejects, and so does this.
        if (filter = mini_ssl_ctx.ssl_cipher_filter)
          begin
            ctx.ciphers = filter
          rescue OpenSSL::SSL::SSLError
          end
        end
        if (suites = mini_ssl_ctx.ssl_ciphersuites)
          begin
            ctx.ciphersuites = suites
          rescue OpenSSL::SSL::SSLError
          end
        end

        begin
          ctx.setup
        rescue OpenSSL::SSL::SSLError, OpenSSL::X509::CertificateError => e
          raise SSLError, e.message
        end
        @context = ctx
        freeze
      end

      def __context # :nodoc:
        @context
      end

      private

      def initialize_copy(*)
        raise TypeError, "can't copy #{self.class}"
      end

      def __read(path, function, filename)
        File.binread(path)
      rescue SystemCallError, IOError => e
        raise SSLError, "#{function}: error in file '#{filename}': #{e.message}"
      end

      def __certificates(pem, function, where)
        blocks = pem.scan(/-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----/m)
        raise SSLError, "#{function}: #{where}: no start line" if blocks.empty?
        blocks.map { |block| OpenSSL::X509::Certificate.new(block) }
      rescue OpenSSL::X509::CertificateError, ArgumentError => e
        raise SSLError, "#{function}: #{where}: #{e.message}"
      end

      def __key(pem, password, function, where)
        OpenSSL::PKey.read(pem, password)
      rescue OpenSSL::PKey::PKeyError, ArgumentError, TypeError => e
        raise SSLError, "#{function}: #{where}: #{e.message}"
      end
    end

    class Engine
      class << self
        def server(sslctx)
          unless sslctx.is_a?(SSLContext)
            raise TypeError, "wrong argument type #{sslctx.class} (expected Puma::MiniSSL::SSLContext)"
          end
          new(sslctx.__context)
        end

        # The C extension's client engine is a DTLS client nothing in puma uses.
        def client
          raise NotImplementedError, "Puma::MiniSSL::Engine.client is not available on IronRuby"
        end

        private :new
      end

      def initialize(context)
        @engine = OpenSSL::SSL::Engine__.new(nil, true)
        @engine.start(context.__settings, nil, false, nil, nil, nil)
        @failed = false
      end

      def inject(data)
        @engine.inject(data.to_str)
      end

      # Plaintext, or nil when more ciphertext is needed first.  Runs the handshake until it is
      # done.  EOFError when the peer closed the TLS session.
      def read
        unless @engine.established?
          result = __ssl { @engine.handshake }
          return nil unless result == true
        end
        result = __ssl { @engine.read(16384, nil) }
        case result
        when String then result
        when nil then raise EOFError, "end of file reached"
        else nil
        end
      end

      def write(data)
        data = data.to_str
        result = __ssl { @engine.write(data) }
        result.is_a?(Integer) && result >= 0 ? result : nil
      end

      def extract
        @engine.extract
      end

      # true once close_notify has been exchanged (or there is no session to close yet); false
      # after queueing ours, which the caller then sends.
      def shutdown
        return true unless @engine.established?
        @engine.shutdown
        false
      end

      def init?
        !@engine.established?
      end

      # The client's certificate as DER; after a failed verification, the certificate it
      # failed at.
      def peercert
        @engine.error_certificate || @engine.peer_certificate
      end

      def ssl_vers_st
        state = if @failed then "SSLERR"
                elsif @engine.established? then "SSLOK "
                else "PINIT "
                end
        [@engine.protocol || "TLSv1.3", state]
      end

      private

      def __ssl
        yield
      rescue OpenSSL::SSL::SSLError => e
        @failed = true
        code = @engine.verify_result
        message = if code != 0
          "OpenSSL certificate verification error: #{OpenSSL::X509::VERIFY_ERROR_STRINGS__[code]} - #{code}"
        elsif e.message.include?("peer did not return a certificate")
          "OpenSSL error: error:0A0000C7:SSL routines::peer did not return a certificate - 199"
        else
          "OpenSSL error: #{e.message} - 0"
        end
        raise SSLError, message
      rescue SystemCallError, IOError => e
        @failed = true
        raise SSLError, "System error: #{e.message} - #{e.respond_to?(:errno) ? e.errno : 0}"
      end
    end
  end
end
