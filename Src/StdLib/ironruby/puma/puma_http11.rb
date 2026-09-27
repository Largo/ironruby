# frozen_string_literal: true
#
# puma's native half, provided by IronRuby itself - what `require "puma/puma_http11"` loads in
# place of the C extension ext/puma_http11 builds.
#
# `gem install puma` cannot work here: the extension is C (a Ragel-generated HTTP parser, and
# MiniSSL over OpenSSL's memory BIOs).  IronRuby ships puma's Ruby half unchanged
# (Src/StdLib/ironruby/puma.rb and puma/, from puma 8.0.2) and implements the native half itself:
#
#   * Puma::HttpParser and Puma::HttpParserError, in Src/Libraries/Puma/PumaHttp11.cs, a port of
#     the same state machine with the C extension's messages and limits.
#   * Puma::MiniSSL's Engine, SSLContext and SSLError (puma/minissl_engine.rb), on the TLS engine
#     OpenSSL::SSL uses (.NET's SslStream, Src/Libraries/OpenSSL/TlsEngine.cs), so Puma.ssl? is
#     true and ssl:// binds serve HTTPS.
#
# Not implemented: cluster mode.  .NET cannot fork(2), so Process.respond_to?(:fork) is false and
# puma refuses `workers N` with its own "worker mode not supported on ironruby on this platform"
# message.  Single mode - one process, a thread pool - is fully supported.

load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Puma'
require 'puma/minissl_engine'
