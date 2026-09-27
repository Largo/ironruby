# TLS client and server behaviour, both ends in this process on 127.0.0.1.  Run it under
# IronRuby and under CRuby and diff the output: every line should match.
#
#   ./ir.sh Util/tls-server-matrix.rb > /tmp/ir.txt; ruby Util/tls-server-matrix.rb > /tmp/mri.txt
#   diff /tmp/mri.txt /tmp/ir.txt
#
# Certificates are made here with OpenSSL::PKey and X509::Certificate#sign (an RSA CA, an EC
# server certificate, an RSA client certificate), so this also checks that certificates Ruby
# code makes work as server and client certificates.
require 'openssl'
require 'socket'

def t(label)
  puts "#{label}: #{yield.inspect}"
rescue Exception => e
  puts "#{label}: RAISED #{e.class}"
end

def cert(subject, key, issuer, issuer_key, serial, exts)
  c = OpenSSL::X509::Certificate.new
  c.version = 2
  c.serial = serial
  c.subject = OpenSSL::X509::Name.parse(subject)
  c.issuer = issuer ? issuer.subject : c.subject
  c.public_key = key.is_a?(OpenSSL::PKey::EC) ? key : key.public_key
  c.not_before = Time.now - 60
  c.not_after = Time.now + 3600
  ef = OpenSSL::X509::ExtensionFactory.new
  ef.subject_certificate = c
  ef.issuer_certificate = issuer || c
  exts.each { |e| c.add_extension(ef.create_extension(*e)) }
  c.sign(issuer_key || key, "SHA256")
  c
end

CA_KEY = OpenSSL::PKey::RSA.new(2048)
CA = cert("/CN=Matrix CA", CA_KEY, nil, nil, 1,
          [["basicConstraints", "CA:TRUE", true], ["keyUsage", "keyCertSign,cRLSign", true]])
SRV_KEY = OpenSSL::PKey::EC.generate("prime256v1")
SRV = cert("/CN=localhost", SRV_KEY, CA, CA_KEY, 2, [["subjectAltName", "DNS:localhost,IP:127.0.0.1"]])
CLI_KEY = OpenSSL::PKey::RSA.new(2048)
CLI = cert("/CN=matrix client", CLI_KEY, CA, CA_KEY, 3, [])

def store
  OpenSSL::X509::Store.new.tap { |s| s.add_cert(CA) }
end

# Runs server_proc on an accepted SSLSocket in a thread and client_proc on a connected-ish
# client; answers [client result, server result] with exceptions as their class.
def pair(server_ctx, client_ctx, hostname: nil)
  tcp = TCPServer.new("127.0.0.1", 0)
  server = OpenSSL::SSL::SSLServer.new(tcp, server_ctx)
  th = Thread.new do
    begin
      ssl = server.accept
      begin
        yield(:server, ssl)
      ensure
        ssl.close
      end
    rescue Exception => e
      e.class
    end
  end
  sock = TCPSocket.new("127.0.0.1", tcp.addr[1])
  ssl = OpenSSL::SSL::SSLSocket.new(sock, client_ctx)
  ssl.hostname = hostname if hostname
  ssl.sync_close = true
  client = begin
    ssl.connect
    yield(:client, ssl)
  rescue Exception => e
    e.class
  ensure
    ssl.close rescue nil
  end
  [client, th.value]
ensure
  tcp&.close
end

def server_ctx(**opts)
  ctx = OpenSSL::SSL::SSLContext.new
  ctx.cert = SRV
  ctx.key = SRV_KEY
  opts.each { |k, v| ctx.__send__("#{k}=", v) }
  ctx
end

def client_ctx(**opts)
  ctx = OpenSSL::SSL::SSLContext.new
  opts.each { |k, v| ctx.__send__("#{k}=", v) }
  ctx
end

echo = proc do |side, ssl|
  if side == :server
    line = ssl.gets
    ssl.write(line.upcase)
    :served
  else
    ssl.puts "hello"
    ssl.gets
  end
end

t("echo, no verification") { pair(server_ctx, client_ctx, &echo) }
t("verified against the CA") { pair(server_ctx, client_ctx(verify_mode: OpenSSL::SSL::VERIFY_PEER, cert_store: store), &echo) }
t("verify_result") { pair(server_ctx, client_ctx(verify_mode: OpenSSL::SSL::VERIFY_PEER, cert_store: store)) { |s, ssl| s == :client ? ssl.verify_result : ssl.gets } }
t("unknown CA rejected") { pair(server_ctx, client_ctx(verify_mode: OpenSSL::SSL::VERIFY_PEER, cert_store: OpenSSL::X509::Store.new), &echo) }
t("hostname ok") { pair(server_ctx, client_ctx(verify_mode: OpenSSL::SSL::VERIFY_PEER, verify_hostname: true, cert_store: store), hostname: "localhost", &echo) }
t("hostname mismatch") { pair(server_ctx, client_ctx(verify_mode: OpenSSL::SSL::VERIFY_PEER, verify_hostname: true, cert_store: store), hostname: "example.com", &echo) }
t("post_connection_check") { pair(server_ctx, client_ctx) { |s, ssl| s == :client ? [ssl.post_connection_check("localhost"), (ssl.post_connection_check("other") rescue $!.class)] : ssl.gets } }
t("peer_cert subject") { pair(server_ctx, client_ctx) { |s, ssl| s == :client ? ssl.peer_cert.subject.to_s : ssl.gets } }

force = OpenSSL::SSL::VERIFY_PEER | OpenSSL::SSL::VERIFY_FAIL_IF_NO_PEER_CERT
t("client cert required, none sent") { pair(server_ctx(verify_mode: force, cert_store: store), client_ctx) { |s, ssl| s == :client ? (ssl.puts("x"); ssl.gets) : ssl.gets } }
subject = proc do |side, ssl|
  if side == :server
    ssl.gets
    ssl.puts "ok"
    ssl.peer_cert.subject.to_s
  else
    ssl.puts "x"
    ssl.gets
  end
end
t("client cert accepted") { pair(server_ctx(verify_mode: force, cert_store: store), client_ctx(cert: CLI, key: CLI_KEY), &subject) }
t("client_cert_cb") { pair(server_ctx(verify_mode: force, cert_store: store), client_ctx(client_cert_cb: ->(_) { [CLI, CLI_KEY] }), &subject) }

t("ALPN") { pair(server_ctx(alpn_select_cb: ->(ps) { ps.last }), client_ctx(alpn_protocols: ["h2", "http/1.1"])) { |s, ssl| r = ssl.alpn_protocol; s == :server ? (ssl.gets; r) : (ssl.puts("x"); r) } }
fooctx = server_ctx.tap { |c| c.cert = CLI; c.key = CLI_KEY }
t("SNI via servername_cb") { pair(server_ctx(servername_cb: ->((_, name)) { name == "foo" ? fooctx : nil }), client_ctx, hostname: "foo") { |s, ssl| s == :client ? ssl.peer_cert.subject.to_s : ssl.gets } }
t("TLS 1.2 only") { pair(server_ctx(max_version: OpenSSL::SSL::TLS1_2_VERSION), client_ctx) { |s, ssl| s == :client ? ssl.ssl_version : ssl.gets } }
t("TLS 1.3 only") { pair(server_ctx(min_version: OpenSSL::SSL::TLS1_3_VERSION), client_ctx) { |s, ssl| s == :client ? ssl.ssl_version : ssl.gets } }
t("no common version") { pair(server_ctx(min_version: OpenSSL::SSL::TLS1_3_VERSION), client_ctx(max_version: OpenSSL::SSL::TLS1_2_VERSION), &echo) }

t("read_nonblock when idle") { pair(server_ctx, client_ctx) { |s, ssl| s == :client ? [ssl.read_nonblock(5, exception: false), (ssl.read_nonblock(5) rescue $!.class)] : ssl.gets } }
t("read_nonblock with data") { pair(server_ctx, client_ctx) { |s, ssl| s == :server ? ssl.write("data!") : (IO.select([ssl]); ssl.read_nonblock(5)) } }
t("EOF after close") { pair(server_ctx, client_ctx) { |s, ssl| s == :server ? ssl.write("bye") : [ssl.read, ssl.read(1), (ssl.sysread(1) rescue $!.class)] } }
t("1 MB each way") do
  data = Random.new(7).bytes(1 << 20)
  pair(server_ctx, client_ctx) { |s, ssl| s == :server ? ssl.write(ssl.read(data.bytesize)) : (w = Thread.new { ssl.write(data) }; r = ssl.read(data.bytesize); w.join; r == data) }
end
t("accept_nonblock / connect_nonblock") do
  a, b = UNIXSocket.pair
  s = OpenSSL::SSL::SSLSocket.new(a, server_ctx)
  c = OpenSSL::SSL::SSLSocket.new(b, client_ctx)
  first = s.accept_nonblock(exception: false)
  done = nil
  20.times do
    cr = c.connect_nonblock(exception: false)
    sr = s.accept_nonblock(exception: false)
    break done = [cr.class, sr.class] if cr == c && sr == s
    IO.select([a, b], nil, nil, 1)
  end
  [first, done]
end
t("unstarted sysread") { OpenSSL::SSL::SSLSocket.new(UNIXSocket.pair[0]).sysread(1) rescue $!.class }
t("SSLContext#setup freezes") { c = client_ctx; [c.setup, c.frozen?, c.setup] }
t("verify_mode default") { OpenSSL::SSL::SSLContext.new.verify_mode }
