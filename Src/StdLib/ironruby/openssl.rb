# ****************************************************************************
#
# Copyright (c) Microsoft Corporation. 
#
# This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
# copy of the license can be found in the License.html file at the root of this distribution. If 
# you cannot locate the  Apache License, Version 2.0, please send an email to 
# ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
# by the terms of the Apache License, Version 2.0.
#
# You must not remove this notice, or any other, from this software.
#
#
# ****************************************************************************

load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.OpenSsl'

module OpenSSL
  class Digest
    # CRuby defines OpenSSL::Digest::SHA256 and friends in C (ossl_digest.c);
    # each is a subclass that pins the algorithm name.
    class DigestError < OpenSSLError; end unless const_defined?(:DigestError, false)

    # RIPEMD160, BLAKE2 and the SHA512/t truncations are deliberately absent:
    # .NET has no implementation and none of them is a few lines of Ruby.
    # SHA3-224 is absent because .NET bound only the other three SHA-3 sizes.
    # Whether the platform's crypto backend has SHA-3 is a runtime question, so
    # the constants are those the C# half actually accepts.
    names = %w[MD5 SHA1 SHA224 SHA256 SHA384 SHA512 SHA3-256 SHA3-384 SHA3-512].select do |name|
      begin
        Digest.new(name)
        true
      rescue OpenSSLError
        false
      end
    end

    names.each do |algorithm|
      subclass = Class.new(Digest) do
        define_method(:initialize) do |data = nil|
          if data.nil?
            super(algorithm)
          else
            super(algorithm, data)
          end
        end
      end

      subclass.singleton_class.send(:define_method, :digest) do |data|
        Digest.digest(algorithm, data)
      end
      subclass.singleton_class.send(:define_method, :hexdigest) do |data|
        Digest.hexdigest(algorithm, data)
      end
      subclass.singleton_class.send(:define_method, :base64digest) do |data|
        Digest.base64digest(algorithm, data)
      end

      # OpenSSL spells the SHA-3 algorithms with a hyphen; a constant cannot have
      # one, so the class is OpenSSL::Digest::SHA3_256 and #name is "SHA3-256".
      const_set(algorithm.tr("-", "_"), subclass)
    end
  end

  # OpenSSL::KDF's public API is all keyword arguments; the C# half only exposes
  # the positional primitives.
  module KDF
    # The C# half registers the class as OpenSSL::KDFError (nested classes of a
    # static class cannot be nested inside the KDF module there); CRuby's name
    # for it is OpenSSL::KDF::KDFError.
    KDFError = OpenSSL::KDFError

    # :N: cannot be written as a formal keyword argument in Ruby, so the
    # keywords are taken as a hash and checked by hand, the way the C code does.
    def self.__kw(opts, *names) # :nodoc:
      missing = names.reject { |n| opts.key?(n) }
      unless missing.empty?
        if missing.size == 1
          raise ArgumentError, "missing keyword: :#{missing[0]}"
        else
          raise ArgumentError, "missing keywords: #{missing.map { |n| ":#{n}" }.join(', ')}"
        end
      end
      names.map { |n| opts[n] }
    end
    private_class_method :__kw

    def self.pbkdf2_hmac(pass, **opts)
      salt, iterations, length, hash = send(:__kw, opts, :salt, :iterations, :length, :hash)
      hash = hash.name if hash.kind_of?(OpenSSL::Digest)
      __pbkdf2_hmac__(pass, salt, iterations, length, hash)
    end

    def self.scrypt(pass, **opts)
      salt, n, r, p, length = send(:__kw, opts, :salt, :N, :r, :p, :length)
      __scrypt__(pass, salt, n, r, p, length)
    end

    def self.hkdf(ikm, **opts)
      salt, info, length, hash = send(:__kw, opts, :salt, :info, :length, :hash)
      hash = hash.name if hash.kind_of?(OpenSSL::Digest)
      prk = OpenSSL::HMAC.digest(OpenSSL::Digest.new(hash), salt.to_s, ikm.to_s)
      hash_len = OpenSSL::Digest.new(hash).digest_length
      raise OpenSSL::KDF::KDFError, "length too large" if length > 255 * hash_len
      okm = "".b
      previous = "".b
      counter = 1
      while okm.bytesize < length
        previous = OpenSSL::HMAC.digest(OpenSSL::Digest.new(hash), prk,
                                        previous + info.to_s + counter.chr)
        okm << previous
        counter += 1
      end
      okm[0, length]
    end
  end

  # HMAC (RFC 2104) over OpenSSL::Digest.  The construction is written out rather
  # than handed to IncrementalHash.CreateHMAC so that every digest OpenSSL::Digest
  # offers has an HMAC -- .NET's HMAC classes stop at SHA-2, and SHA-224 has no
  # .NET hash at all.
  class HMAC
    class HMACError < OpenSSLError; end

    def initialize(key, digest)
      @digest_name = Digest.new(digest).name
      key = String.try_convert(key) or
        raise TypeError, "no implicit conversion of #{key.class} into String"
      block_length = Digest.new(@digest_name).block_length
      key = Digest.digest(@digest_name, key) if key.bytesize > block_length
      key = key.b + ("\x00".b * (block_length - key.bytesize))
      @inner_pad = key.each_byte.map { |b| (b ^ 0x36).chr }.join.b
      @outer_pad = key.each_byte.map { |b| (b ^ 0x5C).chr }.join.b
      reset
    end

    def update(data)
      @inner.update(String.try_convert(data) ||
                    (raise TypeError, "no implicit conversion of #{data.class} into String"))
      self
    end
    alias_method :<<, :update

    def reset
      @inner = Digest.new(@digest_name)
      @inner.update(@inner_pad)
      self
    end

    def digest
      outer = Digest.new(@digest_name)
      outer.update(@outer_pad)
      outer.update(@inner.digest)
      outer.digest
    end

    def hexdigest
      digest.unpack1("H*")
    end
    alias_method :to_s, :hexdigest
    alias_method :inspect, :hexdigest

    def base64digest
      [digest].pack("m0")
    end

    def ==(other)
      other.is_a?(HMAC) && OpenSSL.fixed_length_secure_compare(digest, other.digest)
    end

    class << self
      def digest(digest, key, data)
        new(key, digest).update(data).digest
      end

      def hexdigest(digest, key, data)
        new(key, digest).update(data).hexdigest
      end

      def base64digest(digest, key, data)
        new(key, digest).update(data).base64digest
      end
    end
  end

  # The ASN.1 universal tag numbers X509::Name uses for its entry types.
  module ASN1
    EOC = 0
    BOOLEAN = 1
    INTEGER = 2
    BIT_STRING = 3
    OCTET_STRING = 4
    NULL = 5
    OBJECT = 6
    OBJECT_DESCRIPTOR = 7
    EXTERNAL = 8
    REAL = 9
    ENUMERATED = 10
    EMBEDDED_PDV = 11
    UTF8STRING = 12
    RELATIVE_OID = 13
    SEQUENCE = 16
    SET = 17
    NUMERICSTRING = 18
    PRINTABLESTRING = 19
    T61STRING = 20
    VIDEOTEXSTRING = 21
    IA5STRING = 22
    UTCTIME = 23
    GENERALIZEDTIME = 24
    GRAPHICSTRING = 25
    ISO64STRING = 26
    GENERALSTRING = 27
    UNIVERSALSTRING = 28
    CHARACTER_STRING = 29
    BMPSTRING = 30
  end unless defined?(ASN1)

  module X509
    class NameError < OpenSSLError; end

    # A distinguished name as a list of [short name, value, ASN.1 type]
    # entries, in Ruby; the C# half defines only the class. MRI keeps an
    # X509_NAME and lets OpenSSL resolve and print the attribute names; the
    # table below covers the attributes OpenSSL knows by name that turn up
    # in certificates, and dotted OIDs are accepted as they are.
    # DER (Name.new(der), #to_der) is not supported.
    class Name
      include Comparable

      COMPAT = 0
      RFC2253 = 17892119
      ONELINE = 8520479
      MULTILINE = 44302342

      DEFAULT_OBJECT_TYPE = ASN1::UTF8STRING
      OBJECT_TYPE_TEMPLATE = Hash.new(DEFAULT_OBJECT_TYPE).update(
        "C" => ASN1::PRINTABLESTRING,
        "countryName" => ASN1::PRINTABLESTRING,
        "serialNumber" => ASN1::PRINTABLESTRING,
        "dnQualifier" => ASN1::PRINTABLESTRING,
        "DC" => ASN1::IA5STRING,
        "domainComponent" => ASN1::IA5STRING,
        "emailAddress" => ASN1::IA5STRING
      )

      # [short name, long name, OID]
      ATTRIBUTES = [ # :nodoc:
        ["C", "countryName", "2.5.4.6"],
        ["ST", "stateOrProvinceName", "2.5.4.8"],
        ["L", "localityName", "2.5.4.7"],
        ["O", "organizationName", "2.5.4.10"],
        ["OU", "organizationalUnitName", "2.5.4.11"],
        ["CN", "commonName", "2.5.4.3"],
        ["SN", "surname", "2.5.4.4"],
        ["GN", "givenName", "2.5.4.42"],
        ["initials", "initials", "2.5.4.43"],
        ["title", "title", "2.5.4.12"],
        ["serialNumber", "serialNumber", "2.5.4.5"],
        ["street", "streetAddress", "2.5.4.9"],
        ["postalCode", "postalCode", "2.5.4.17"],
        ["postOfficeBox", "postOfficeBox", "2.5.4.18"],
        ["telephoneNumber", "telephoneNumber", "2.5.4.20"],
        ["dnQualifier", "dnQualifier", "2.5.4.46"],
        ["pseudonym", "pseudonym", "2.5.4.65"],
        ["generationQualifier", "generationQualifier", "2.5.4.44"],
        ["name", "name", "2.5.4.41"],
        ["description", "description", "2.5.4.13"],
        ["businessCategory", "businessCategory", "2.5.4.15"],
        ["organizationIdentifier", "organizationIdentifier", "2.5.4.97"],
        ["DC", "domainComponent", "0.9.2342.19200300.100.1.25"],
        ["UID", "userId", "0.9.2342.19200300.100.1.1"],
        ["emailAddress", "emailAddress", "1.2.840.113549.1.9.1"],
        ["unstructuredName", "unstructuredName", "1.2.840.113549.1.9.2"],
        ["jurisdictionL", "jurisdictionLocalityName", "1.3.6.1.4.1.311.60.2.1.1"],
        ["jurisdictionST", "jurisdictionStateOrProvinceName", "1.3.6.1.4.1.311.60.2.1.2"],
        ["jurisdictionC", "jurisdictionCountryName", "1.3.6.1.4.1.311.60.2.1.3"],
      ].freeze

      def self.__attribute(oid) # :nodoc:
        ATTRIBUTES.find { |attr| attr.include?(oid) } ||
          (oid.match?(/\A[0-2](\.\d+)+\z/) ? [oid, oid, oid] : nil)
      end

      def self.__string(value) # :nodoc:
        String.try_convert(value) or
          raise TypeError, "no implicit conversion of #{value.nil? ? 'nil' : value.class} into String"
      end

      class << self
        def parse_openssl(str, template = OBJECT_TYPE_TEMPLATE)
          if str.start_with?("/")
            # /A=B/C=D format
            ary = str[1..-1].split("/").map { |i| i.split("=", 2) }
          else
            # Comma-separated
            ary = str.split(",").map { |i| i.strip.split("=", 2) }
          end
          new(ary, template)
        end

        alias parse parse_openssl

        # An X500DistinguishedName, entry by entry in encoding order (its string form is
        # most-specific first, the reverse of the order MRI's X509::Name keeps).
        def __from_clr(dn) # :nodoc:
          entries = dn.EnumerateRelativeDistinguishedNames(false).map do |rdn|
            oid = rdn.GetSingleElementType.Value.to_s
            attr = Name.__attribute(oid)
            [attr ? attr[0] : oid, rdn.GetSingleElementValue.to_s]
          end
          new(entries)
        rescue StandardError
          parse_openssl(dn.Name.to_s.split(/,\s*(?=[A-Za-z0-9.]+=)/).reverse.join(","))
        end

        # A distinguished name in .NET's string form ("CN=CA, DC=ruby-lang, DC=org").
        def __from_clr_dn(text) # :nodoc:
          __from_clr(IronRubyOpenSSL__::X509::X500DistinguishedName.new(text.to_s.to_clr_string))
        rescue StandardError
          parse_openssl(text.to_s.split(/,\s*(?=[A-Za-z0-9.]+=)/).reverse.join(","))
        end
      end

      def initialize(name = nil, template = OBJECT_TYPE_TEMPLATE)
        @entries = []
        return if name.nil?
        if name.is_a?(String)
          raise NotImplementedError, "OpenSSL::X509::Name.new(der) is not supported"
        end
        name.to_ary.each do |entry|
          unless entry.is_a?(Array)
            raise TypeError, "wrong argument type #{entry.class} (expected Array)"
          end
          oid, value, type = entry
          add_entry(oid, value, type || template[oid])
        end
      end

      def add_entry(oid, value, type = nil, loc: -1, set: 0)
        oid = Name.__string(oid)
        value = Name.__string(value)
        attr = Name.__attribute(oid) or
          raise NameError, "X509_NAME_add_entry_by_txt: invalid field name (name=#{oid})"
        type ||= OBJECT_TYPE_TEMPLATE[oid]
        entry = [attr, value.b.freeze, Integer(type)]
        if loc < 0
          @entries << entry
        else
          @entries.insert(loc, entry)
        end
        self
      end

      def to_a
        @entries.map { |attr, value, type| [attr[0], value.dup, type] }
      end

      def to_s(format = nil)
        case format
        when nil
          @entries.map { |attr, value| "/#{attr[0]}=#{__oneline_escape(value)}" }.join
        when COMPAT
          @entries.map { |attr, value| "#{attr[0]}=#{__oneline_escape(value)}" }.join(", ")
        when ONELINE
          @entries.map { |attr, value| "#{attr[0]} = #{__quote(value)}" }.join(", ")
        when MULTILINE
          @entries.map { |attr, value|
            label = attr[0] == attr[2] ? "#{attr[1]} " : attr[1].ljust(26)
            "#{label}= #{__multiline_escape(value)}"
          }.join("\n")
        else
          @entries.reverse.map { |attr, value| "#{attr[0]}=#{__rfc2253_escape(value, true)}" }.join(",")
        end
      end

      def to_utf8
        @entries.reverse.map { |attr, value| "#{attr[0]}=#{__rfc2253_escape(value, false)}" }.join(",").force_encoding(Encoding::UTF_8)
      end

      def inspect
        "#<#{self.class} #{to_s(RFC2253)}>"
      end

      def cmp(other)
        __compare_key <=> other.__compare_key
      end

      def <=>(other)
        other.is_a?(Name) ? cmp(other) : nil
      end

      def eql?(other)
        other.is_a?(Name) && cmp(other) == 0
      end

      def hash
        __compare_key.hash
      end

      def __compare_key # :nodoc:
        @entries.map { |attr, value, _| [attr[2], value] }
      end
      protected :__compare_key

      private

      def __oneline_escape(value)
        value.each_byte.map { |b|
          if b == 0x2B || b == 0x2F # + and /
            "\\" + b.chr
          elsif b < 0x20 || b >= 0x7F
            "\\x%02X" % b
          else
            b.chr
          end
        }.join
      end

      def __rfc2253_escape(value, escape_msb)
        bytes = value.bytes
        out = bytes.each_with_index.map { |b, i|
          c = b.chr
          if ",+\"\\<>;".include?(c) || (i == 0 && (c == "#" || c == " ")) || (i == bytes.size - 1 && c == " ")
            "\\" + c
          elsif b < 0x20 || b == 0x7F || (escape_msb && b >= 0x80)
            "\\%02X" % b
          else
            c
          end
        }
        out.join.b
      end

      def __multiline_escape(value)
        utf8 = value.dup.force_encoding(Encoding::UTF_8)
        chars = utf8.valid_encoding? ? utf8.each_char.map(&:ord) : value.bytes
        chars.map { |c|
          if c == 0x5C
            "\\\\"
          elsif c < 0x20 || c == 0x7F || (c >= 0x80 && c <= 0xFF)
            "\\%02X" % c
          elsif c > 0xFFFF
            "\\W%08X" % c
          elsif c > 0xFF
            "\\U%04X" % c
          else
            c.chr
          end
        }.join
      end

      def __quote(value)
        needs_quotes = value.match?(/[,+"\\<>;]/n) || value.start_with?("#", " ") || value.end_with?(" ")
        body = value.each_byte.map { |b|
          c = b.chr
          if needs_quotes && (c == "\"" || c == "\\")
            "\\" + c
          elsif !needs_quotes && ",+\"\\<>;".include?(c)
            "\\" + c
          elsif b < 0x20 || b >= 0x7F
            "\\%02X" % b
          else
            c
          end
        }.join
        needs_quotes ? "\"#{body}\"" : body
      end
    end
  end

  # OpenSSL.secure_compare hashes first so that unequal lengths do not leak, and
  # then re-checks the originals for equality (ossl.c).
  def self.secure_compare(a, b)
    hashed_a = OpenSSL::Digest.digest("SHA256", a)
    hashed_b = OpenSSL::Digest.digest("SHA256", b)
    OpenSSL.fixed_length_secure_compare(hashed_a, hashed_b) && a == b
  end
end

# The certificate half of OpenSSL, on System.Security.Cryptography.X509Certificates:
# CertificateRequest builds and signs, X509Chain verifies.  The C# library defines
# only the error classes and X509::Name's placeholder; everything that needs the
# .NET certificate API is here, where the CLR types can be driven directly.
module IronRubyOpenSSL__ # :nodoc: all
  Kernel.load_assembly 'System.Security.Cryptography'
  Kernel.load_assembly 'System.Net.Primitives'

  X509 = ::System::Security::Cryptography::X509Certificates
  Crypto = ::System::Security::Cryptography
  EPOCH = ::System::DateTime.new(1970, 1, 1, 0, 0, 0, ::System::DateTimeKind.Utc)

  # A CLR byte[] as a binary Ruby String.
  def self.bytes(array)
    array.to_a.map { |b| b.to_i }.pack("C*")
  end

  # A Ruby String as a CLR byte[].  A Ruby String converts to both byte[] and
  # String, so an overload set that has one of each -- X509Certificate2's
  # constructor, say -- is ambiguous until the array is built explicitly.
  def self.clr_bytes(string)
    bytes = string.bytes
    array = ::System::Array.of(::System::Byte).new(bytes.size)
    bytes.each_with_index { |byte, index| array[index] = byte }
    array
  end

  # A CLR String as a Ruby String.  The .NET PEM writers hand back one of these
  # and it has to be a real Ruby String before anything indexes or matches it.
  def self.string(value)
    value.to_s
  end

  # An OpenSSL::X509::Name as an X500DistinguishedName.  Name#to_s(RFC2253) is
  # already the escaped, most-significant-last form the CLR parser reads; the
  # explicit to_clr_string picks the String overload of a constructor that also
  # takes a byte[], which a Ruby String converts to as well.
  def self.dn(name)
    unless name.kind_of?(::OpenSSL::X509::Name)
      raise TypeError, "wrong argument type #{name.class} (expected OpenSSL::X509::Name)"
    end
    X509::X500DistinguishedName.new(name.to_s(::OpenSSL::X509::Name::RFC2253).to_clr_string)
  end

  def self.hash_algorithm(digest)
    name = digest.respond_to?(:name) ? digest.name : digest.to_s
    case name.upcase
    when "SHA1" then Crypto::HashAlgorithmName.SHA1
    when "SHA256" then Crypto::HashAlgorithmName.SHA256
    when "SHA384" then Crypto::HashAlgorithmName.SHA384
    when "SHA512" then Crypto::HashAlgorithmName.SHA512
    else
      raise ::OpenSSL::X509::CertificateError, "unsupported signature digest: #{name}"
    end
  end

  def self.time(value, what)
    raise ::OpenSSL::X509::CertificateError, "#{what} is not set" if value.nil?
    seconds = value.kind_of?(::Time) ? value.to_f : Kernel.Float(value)
    ::System::DateTimeOffset.new(EPOCH.AddSeconds(seconds), ::System::TimeSpan.Zero)
  end

  # A serial number as the big-endian, unsigned byte string CertificateRequest#Create
  # wants.  MRI takes any non-negative Integer; zero still needs one byte.
  def self.serial_bytes(serial)
    value = Kernel.Integer(serial)
    raise ::OpenSSL::X509::CertificateError, "negative serial number" if value < 0
    hex = value.to_s(16)
    hex = "0" + hex if hex.length.odd?
    [hex].pack("H*")
  end
end

module OpenSSL
  module X509
    class ExtensionError < OpenSSLError; end unless const_defined?(:ExtensionError, false)
    class StoreError < OpenSSLError; end unless const_defined?(:StoreError, false)

    # A certificate extension.  The value is kept as the OpenSSL configuration
    # string it was created from; the DER lives in the CLR extension object.
    class Extension
      # MRI's forms: Extension.new(der), Extension.new(oid, value [, critical]) where value is the
      # DER of extnValue's contents (a String, or an ASN1Data to encode).
      def initialize(*args)
        if args.size == 1
          seq = OpenSSL::ASN1.decode(args[0].respond_to?(:to_der) ? args[0].to_der : args[0].to_str)
          items = seq.value
          oid = items[0].oid
          critical = items.size == 3 ? items[1].value : false
          der = items.last.value
        elsif args.size == 2 || args.size == 3
          oid = OpenSSL::ASN1::ObjectId.new(args[0].to_s).oid
          value = args[1]
          der = value.respond_to?(:to_der) ? value.to_der : value.to_str
          critical = args.size == 3 ? !!args[2] : false
        else
          raise ArgumentError, "wrong number of arguments (given #{args.size}, expected 1..3)"
        end
        clr = IronRubyOpenSSL__::X509::X509Extension.new(oid.to_clr_string, IronRubyOpenSSL__.clr_bytes(der.b), critical)
        __init_from_clr(clr)
      end

      def self.__wrap(clr, oid, value, critical) # :nodoc:
        ext = allocate
        ext.__init(clr, oid, value, critical)
        ext
      end

      def __init(clr, oid, value, critical) # :nodoc:
        @clr = clr
        @oid = oid
        @value = value
        @critical = critical
      end

      attr_reader :oid, :value

      def __clr # :nodoc:
        @clr
      end

      def critical?
        @critical
      end

      def to_s
        "#{@oid} = #{@critical ? 'critical, ' : ''}#{@value}"
      end

      def to_h
        { "oid" => @oid, "value" => @value, "critical" => @critical }
      end

      def to_a
        [@oid, @value, @critical]
      end

      # Extension ::= SEQUENCE { extnID, critical BOOLEAN DEFAULT FALSE, extnValue OCTET STRING }
      def to_der
        dotted = @clr.Oid.Value.to_s
        parts = [OpenSSL::ASN1::ObjectId.new(dotted)]
        parts << OpenSSL::ASN1::Boolean.new(true) if @critical
        parts << OpenSSL::ASN1::OctetString.new(IronRubyOpenSSL__.bytes(@clr.RawData))
        OpenSSL::ASN1::Sequence.new(parts).to_der
      end

      def value_der
        IronRubyOpenSSL__.bytes(@clr.RawData)
      end

      # An extension read out of a certificate: the value in OpenSSL's print form where that is
      # simple to give (subjectAltName), the platform's otherwise.
      def self.__from_clr(clr) # :nodoc:
        ext = allocate
        ext.__init_from_clr(clr)
        ext
      end

      def __init_from_clr(clr) # :nodoc:
        dotted = clr.Oid.Value.to_s
        name = OpenSSL::ASN1::ObjectId::NAMES[dotted]&.first || dotted
        value = begin
          if dotted == "2.5.29.17"
            san = IronRubyOpenSSL__::X509::X509SubjectAlternativeNameExtension.new(clr.RawData, clr.Critical)
            entries = san.EnumerateDnsNames.map { |dns| "DNS:#{dns}" }
            entries.concat(san.EnumerateIPAddresses.map { |ip| "IP Address:#{ip}" })
            entries.join(", ")
          else
            clr.Format(false).to_s
          end
        rescue StandardError
          clr.Format(false).to_s rescue ""
        end
        __init(clr, name, value, clr.Critical)
      end

      def inspect
        "#<#{self.class} oid=#{@oid.inspect}, value=#{@value.inspect}, critical=#{@critical}>"
      end
    end

    # MRI's ExtensionFactory turns an "oid = value" pair from an OpenSSL config
    # file into DER, resolving "hash" and "keyid" against the two certificates it
    # was handed.  The CLR has a class per extension rather than a config parser,
    # so the handful of names certificates actually use are mapped by hand and
    # anything else is refused rather than silently encoded wrong.
    class ExtensionFactory
      attr_accessor :issuer_certificate, :subject_certificate,
                    :subject_request, :crl, :config

      def initialize(issuer_certificate = nil, subject_certificate = nil,
                     subject_request = nil, crl = nil)
        @issuer_certificate = issuer_certificate
        @subject_certificate = subject_certificate
        @subject_request = subject_request
        @crl = crl
      end

      def create_extension(*args)
        if args.size == 1 && args[0].kind_of?(Array)
          oid, value, critical = args[0]
        elsif args.size == 1
          oid, value = args[0].to_str.split("=", 2)
          oid = oid.strip
          value = value.to_s.strip
          if value.start_with?("critical,")
            critical = true
            value = value[9..-1].strip
          end
        else
          oid, value, critical = args
        end
        critical = !!critical
        Extension.__wrap(__clr_extension(oid.to_s, value.to_s, critical), oid.to_s, value.to_s, critical)
      end

      def create_ext(*args)
        create_extension(*args)
      end

      KEY_USAGE = { # :nodoc:
        "digitalsignature" => "DigitalSignature",
        "nonrepudiation" => "NonRepudiation",
        "keyencipherment" => "KeyEncipherment",
        "dataencipherment" => "DataEncipherment",
        "keyagreement" => "KeyAgreement",
        "keycertsign" => "KeyCertSign",
        "crlsign" => "CrlSign",
        "encipheronly" => "EncipherOnly",
        "decipheronly" => "DecipherOnly",
      }.freeze

      private

      def __public_key_of(certificate, what)
        unless certificate.respond_to?(:public_key) && certificate.public_key
          raise ExtensionError, "a #{what} certificate with a public key is required"
        end
        IronRubyOpenSSL__::X509::PublicKey.new(certificate.public_key.__clr_key)
      end

      def __subject_key_identifier(certificate, what, critical)
        IronRubyOpenSSL__::X509::X509SubjectKeyIdentifierExtension.new(
          __public_key_of(certificate, what), critical)
      end

      EXTENDED_KEY_USAGE = { # :nodoc:
        "serverauth" => "1.3.6.1.5.5.7.3.1",
        "clientauth" => "1.3.6.1.5.5.7.3.2",
        "codesigning" => "1.3.6.1.5.5.7.3.3",
        "emailprotection" => "1.3.6.1.5.5.7.3.4",
        "timestamping" => "1.3.6.1.5.5.7.3.8",
        "ocspsigning" => "1.3.6.1.5.5.7.3.9",
      }.freeze

      def __clr_extension(oid, value, critical)
        case oid
        when "subjectAltName"
          builder = IronRubyOpenSSL__::X509::SubjectAlternativeNameBuilder.new
          value.split(",").each do |entry|
            kind, name = entry.strip.split(":", 2)
            raise ExtensionError, "invalid subjectAltName entry: #{entry.strip}" if name.nil?
            case kind.strip
            when "DNS" then builder.AddDnsName(name.strip.to_clr_string)
            when "IP"
              builder.AddIpAddress(::System::Net::IPAddress.Parse(name.strip.to_clr_string))
            when "email" then builder.AddEmailAddress(name.strip.to_clr_string)
            when "URI" then builder.AddUri(::System::Uri.new(name.strip.to_clr_string))
            else
              raise ExtensionError, "unsupported subjectAltName entry: #{kind.strip}"
            end
          end
          builder.Build(critical)
        when "extendedKeyUsage"
          oids = ::System::Security::Cryptography::OidCollection.new
          value.split(",").each do |usage|
            dotted = EXTENDED_KEY_USAGE[usage.strip.downcase] ||
              (usage.strip.match?(/\A\d+(\.\d+)+\z/) ? usage.strip : nil) or
              raise ExtensionError, "unknown extended key usage: #{usage.strip}"
            oids.Add(::System::Security::Cryptography::Oid.new(dotted.to_clr_string))
          end
          IronRubyOpenSSL__::X509::X509EnhancedKeyUsageExtension.new(oids, critical)
        when "basicConstraints"
          ca = false
          path_length = 0
          has_path_length = false
          value.split(",").each do |part|
            key, val = part.strip.split(":", 2)
            case key
            when "CA" then ca = val.to_s.upcase == "TRUE"
            when "pathlen" then path_length = val.to_i; has_path_length = true
            end
          end
          IronRubyOpenSSL__::X509::X509BasicConstraintsExtension.new(ca, has_path_length, path_length, critical)
        when "keyUsage"
          flags = IronRubyOpenSSL__::X509::X509KeyUsageFlags.None
          value.split(",").each do |name|
            member = KEY_USAGE[name.strip.downcase] or
              raise ExtensionError, "unknown key usage: #{name.strip}"
            flags |= IronRubyOpenSSL__::X509::X509KeyUsageFlags.send(member)
          end
          IronRubyOpenSSL__::X509::X509KeyUsageExtension.new(flags, critical)
        when "subjectKeyIdentifier"
          unless value == "hash"
            raise ExtensionError, "only subjectKeyIdentifier=hash is supported"
          end
          __subject_key_identifier(@subject_certificate, "subject", critical)
        when "authorityKeyIdentifier"
          parts = value.split(",").map(&:strip)
          unless parts.all? { |part| part.start_with?("keyid") || part.start_with?("issuer") }
            raise ExtensionError, "only authorityKeyIdentifier=keyid[,issuer] is supported"
          end
          ski = __subject_key_identifier(@issuer_certificate, "issuer", false)
          if parts.any? { |part| part.start_with?("issuer") }
            # keyid plus the issuer's own issuer name and serial number, as OpenSSL writes
            # "issuer:always".
            IronRubyOpenSSL__::X509::X509AuthorityKeyIdentifierExtension.Create(
              IronRubyOpenSSL__.clr_bytes([ski.SubjectKeyIdentifier.to_s].pack("H*")),
              IronRubyOpenSSL__.dn(@issuer_certificate.issuer),
              IronRubyOpenSSL__.clr_bytes(IronRubyOpenSSL__.serial_bytes(@issuer_certificate.serial)))
          else
            IronRubyOpenSSL__::X509::X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(ski)
          end
        when "nsComment"
          IronRubyOpenSSL__::X509::X509Extension.new(
            "2.16.840.1.113730.1.13".to_clr_string,
            IronRubyOpenSSL__.clr_bytes(OpenSSL::ASN1::IA5String.new(value).to_der), critical)
        else
          raise ExtensionError, "unsupported certificate extension: #{oid}"
        end
      end
    end

    # A certificate, built field by field the way MRI's is and turned into DER by
    # CertificateRequest at #sign time.  Everything before the signature is held
    # in Ruby; afterwards the signed X509Certificate2 is what #to_der, #to_pem and
    # Store#verify work from.
    class Certificate
      def initialize(data = nil)
        @version = 0
        @serial = 0
        @subject = Name.new
        @issuer = Name.new
        @public_key = nil
        @not_before = nil
        @not_after = nil
        @extensions = []
        @clr = nil
        __load(data) unless data.nil?
      end

      attr_accessor :version, :serial, :subject, :issuer, :public_key,
                    :not_before, :not_after

      def __clr # :nodoc:
        @clr
      end

      # The signed certificate as an X509Certificate2, for SslStream.
      def __clr_certificate # :nodoc:
        raise CertificateError, "certificate is not signed" if @clr.nil?
        @clr
      end

      def extensions
        @extensions.dup
      end

      def extensions=(list)
        @extensions = list.to_a.dup
      end

      def add_extension(extension)
        @extensions << extension
        extension
      end

      def signed?
        !@clr.nil?
      end

      # CertificateRequest signs with the issuer's key: the subject's public key
      # goes into the request, the issuer's name and a signature generator over
      # the signing key into Create.
      def sign(key, digest)
        hash = IronRubyOpenSSL__.hash_algorithm(digest)
        # The generator is the issuer's key; the request carries the subject's public key as a
        # PublicKey, which may be of another type -- an RSA CA signing an EC server
        # certificate is the usual case.  (An EC key is its own public key: CertificateRequest
        # reads only the public half.)
        generator = case key
          when OpenSSL::PKey::RSA
            IronRubyOpenSSL__::X509::X509SignatureGenerator.CreateForRSA(
              key.__clr_key, IronRubyOpenSSL__::Crypto::RSASignaturePadding.Pkcs1)
          when OpenSSL::PKey::EC
            IronRubyOpenSSL__::X509::X509SignatureGenerator.CreateForECDsa(key.__clr_key)
          else
            raise CertificateError,
                  "only OpenSSL::PKey::RSA and OpenSSL::PKey::EC keys can sign here"
          end
        subject_key = @public_key || key
        unless subject_key.respond_to?(:__clr_key)
          raise CertificateError, "the certificate's public key is not a key: #{subject_key.class}"
        end
        request = IronRubyOpenSSL__::X509::CertificateRequest.new(
          IronRubyOpenSSL__.dn(@subject),
          IronRubyOpenSSL__::X509::PublicKey.new(subject_key.__clr_key),
          hash)
        @extensions.each { |extension| request.CertificateExtensions.Add(extension.__clr) }
        @clr = request.Create(IronRubyOpenSSL__.dn(@issuer), generator,
                              IronRubyOpenSSL__.time(@not_before, "not_before"),
                              IronRubyOpenSSL__.time(@not_after, "not_after"),
                              IronRubyOpenSSL__.serial_bytes(@serial))
        self
      end

      def to_der
        raise CertificateError, "certificate is not signed" if @clr.nil?
        IronRubyOpenSSL__.bytes(@clr.RawData)
      end

      def to_pem
        body = [to_der].pack("m0").scan(/.{1,64}/).join("\n")
        "-----BEGIN CERTIFICATE-----\n#{body}\n-----END CERTIFICATE-----\n"
      end
      alias_method :to_s, :to_pem

      # OpenSSL's X509_print, in outline: the fields that identify the certificate.
      def to_text
        lines = ["Certificate:", "    Data:",
                 "        Version: #{@version + 1} (0x#{@version.to_s(16)})",
                 "        Serial Number: #{@serial}",
                 "        Issuer: #{@issuer.to_s(Name::COMPAT)}",
                 "        Validity",
                 "            Not Before: #{@not_before&.utc&.strftime('%b %e %H:%M:%S %Y GMT')}",
                 "            Not After : #{@not_after&.utc&.strftime('%b %e %H:%M:%S %Y GMT')}",
                 "        Subject: #{@subject.to_s(Name::COMPAT)}"]
        unless @extensions.empty?
          lines << "        X509v3 extensions:"
          @extensions.each do |ext|
            lines << "            #{ext.oid}:#{ext.critical? ? ' critical' : ''}"
            lines << "                #{ext.value}"
          end
        end
        lines.join("\n") + "\n"
      end

      # MRI compares certificates by their encoding (X509_cmp).
      def ==(other)
        other.is_a?(Certificate) && !@clr.nil? && !other.__clr.nil? && to_der == other.to_der
      end

      def inspect
        "#<#{self.class} subject=#{@subject}, issuer=#{@issuer}, serial=#{@serial}, " \
          "not_before=#{@not_before.inspect}, not_after=#{@not_after.inspect}>"
      end

      private

      def __load(data)
        der = data.to_str
        if der.include?("-----BEGIN CERTIFICATE-----")
          body = der[/-----BEGIN CERTIFICATE-----(.*?)-----END CERTIFICATE-----/m, 1]
          der = body.to_s.unpack1("m")
        end
        @clr = IronRubyOpenSSL__::X509::X509Certificate2.new(IronRubyOpenSSL__.clr_bytes(der))
        @serial = @clr.SerialNumber.to_s.to_i(16)
        @version = @clr.Version - 1
        @subject = Name.__from_clr(@clr.SubjectName)
        @issuer = Name.__from_clr(@clr.IssuerName)
        # UTC, as MRI answers.  This used Time.parse, which only exists once "time" is
        # required - and the `rescue nil` after it turned that NoMethodError into a
        # certificate with no validity period at all.
        @extensions = @clr.Extensions.to_a.map { |clr| Extension.__from_clr(clr) }
        @public_key = nil
        @not_before = ::Time.at(::System::DateTimeOffset.new(@clr.NotBefore.ToUniversalTime).ToUnixTimeSeconds).utc
        @not_after = ::Time.at(::System::DateTimeOffset.new(@clr.NotAfter.ToUniversalTime).ToUnixTimeSeconds).utc
        self
      rescue ::System::Security::Cryptography::CryptographicException => error
        raise CertificateError, error.message
      end
    end

    # X509_STORE: a bag of certificates to build and check a chain against.
    # X509Chain does the building; the trust anchors are the self-signed
    # certificates in the bag, which is how OpenSSL's store behaves for the
    # chains these are used for -- a certificate whose issuer is also in the
    # store is verified through that issuer, not trusted on its own, so an
    # expired issuer still fails the certificate it signed.
    class Store
      attr_accessor :verify_callback, :time, :flags, :purpose, :trust
      attr_reader :error, :error_string, :chain

      def initialize
        @certificates = []
        @error = nil
        @error_string = nil
        @chain = nil
      end

      def add_cert(certificate)
        unless certificate.kind_of?(Certificate)
          raise TypeError, "wrong argument type #{certificate.class} (expected OpenSSL::X509::Certificate)"
        end
        @certificates << certificate
        self
      end

      def add_file(path)
        ::File.read(path).scan(/-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----/m).each do |pem|
          add_cert(Certificate.new(pem))
        end
        self
      end

      def add_path(path)
        ::Dir[::File.join(path, "*")].each { |file| add_file(file) if ::File.file?(file) }
        self
      end

      # The platform's trust store joins the certificates added here: what an SSLContext with
      # this store verifies a peer against (DEFAULT_CERT_STORE, which set_params installs).
      def set_default_paths
        @default_paths = true
        self
      end

      def __certificates # :nodoc:
        @certificates.dup
      end

      def __default_paths? # :nodoc:
        @default_paths ? true : false
      end

      def verify(certificate, chain = nil)
        clr = certificate.__clr
        if clr.nil?
          @chain = nil
          @error = 20
          @error_string = "unable to get local issuer certificate"
          return false
        end

        builder = IronRubyOpenSSL__::X509::X509Chain.new
        policy = builder.ChainPolicy
        policy.RevocationMode = IronRubyOpenSSL__::X509::X509RevocationMode.NoCheck
        policy.TrustMode = IronRubyOpenSSL__::X509::X509ChainTrustMode.CustomRootTrust
        policy.VerificationTime = IronRubyOpenSSL__.time(@time, "time") unless @time.nil?
        (@certificates + Array(chain)).each do |other|
          next if other.__clr.nil?
          policy.ExtraStore.Add(other.__clr)
          policy.CustomTrustStore.Add(other.__clr) if other.subject.eql?(other.issuer)
        end

        result = builder.Build(clr)
        @chain = result ? [certificate] : nil
        if result
          @error = 0
          @error_string = "ok"
        else
          @error, @error_string = __first_error(builder)
        end
        result
      end

      private

      # X509Chain reports a set of flags; MRI reports the X509_V_ERR_* code of the
      # first problem OpenSSL hit.  Only the codes these flags correspond to are
      # mapped, in roughly the order OpenSSL would notice them.
      def __first_error(builder)
        builder.ChainStatus.to_a.each do |status|
          case status.Status.to_s
          when "NotTimeValid", "CtlNotTimeValid"
            return [10, "certificate has expired"]
          when "NotSignatureValid"
            return [7, "certificate signature failure"]
          when "UntrustedRoot", "ExplicitDistrust"
            return [19, "self signed certificate in certificate chain"]
          when "InvalidBasicConstraints"
            return [24, "invalid CA certificate"]
          end
        end
        [20, "unable to get local issuer certificate"]
      end
    end
  end
end

module OpenSSL
  # MRI's name for HMAC's error class is OpenSSL::HMACError.
  HMACError = HMAC::HMACError unless const_defined?(:HMACError, false)

  # PKCS5 is the older, positional spelling of what OpenSSL::KDF answers with
  # keywords; openssl still ships it and code still calls it - ActiveSupport's
  # KeyGenerator, for one.  Both go to the same PBKDF2.
  module PKCS5
    def self.pbkdf2_hmac(pass, salt, iter, keylen, digest)
      digest = digest.name if digest.kind_of?(OpenSSL::Digest)
      OpenSSL::KDF.pbkdf2_hmac(pass.to_s, salt: salt.to_s, iterations: Integer(iter),
                               length: Integer(keylen), hash: digest)
    end

    def self.pbkdf2_hmac_sha1(pass, salt, iter, keylen)
      pbkdf2_hmac(pass, salt, iter, keylen, "SHA1")
    end
  end
end

module OpenSSL
  module X509
    # X509_V_OK and the X509_V_ERR_* verification results, with OpenSSL 3.5's numbers.
    V_OK = 0 unless const_defined?(:V_OK, false)
    V_ERR_UNSPECIFIED = 1 unless const_defined?(:V_ERR_UNSPECIFIED, false)
    V_ERR_UNABLE_TO_GET_ISSUER_CERT = 2 unless const_defined?(:V_ERR_UNABLE_TO_GET_ISSUER_CERT, false)
    V_ERR_UNABLE_TO_GET_CRL = 3 unless const_defined?(:V_ERR_UNABLE_TO_GET_CRL, false)
    V_ERR_UNABLE_TO_DECRYPT_CERT_SIGNATURE = 4 unless const_defined?(:V_ERR_UNABLE_TO_DECRYPT_CERT_SIGNATURE, false)
    V_ERR_UNABLE_TO_DECRYPT_CRL_SIGNATURE = 5 unless const_defined?(:V_ERR_UNABLE_TO_DECRYPT_CRL_SIGNATURE, false)
    V_ERR_UNABLE_TO_DECODE_ISSUER_PUBLIC_KEY = 6 unless const_defined?(:V_ERR_UNABLE_TO_DECODE_ISSUER_PUBLIC_KEY, false)
    V_ERR_CERT_SIGNATURE_FAILURE = 7 unless const_defined?(:V_ERR_CERT_SIGNATURE_FAILURE, false)
    V_ERR_CRL_SIGNATURE_FAILURE = 8 unless const_defined?(:V_ERR_CRL_SIGNATURE_FAILURE, false)
    V_ERR_CERT_NOT_YET_VALID = 9 unless const_defined?(:V_ERR_CERT_NOT_YET_VALID, false)
    V_ERR_CERT_HAS_EXPIRED = 10 unless const_defined?(:V_ERR_CERT_HAS_EXPIRED, false)
    V_ERR_CRL_NOT_YET_VALID = 11 unless const_defined?(:V_ERR_CRL_NOT_YET_VALID, false)
    V_ERR_CRL_HAS_EXPIRED = 12 unless const_defined?(:V_ERR_CRL_HAS_EXPIRED, false)
    V_ERR_ERROR_IN_CERT_NOT_BEFORE_FIELD = 13 unless const_defined?(:V_ERR_ERROR_IN_CERT_NOT_BEFORE_FIELD, false)
    V_ERR_ERROR_IN_CERT_NOT_AFTER_FIELD = 14 unless const_defined?(:V_ERR_ERROR_IN_CERT_NOT_AFTER_FIELD, false)
    V_ERR_ERROR_IN_CRL_LAST_UPDATE_FIELD = 15 unless const_defined?(:V_ERR_ERROR_IN_CRL_LAST_UPDATE_FIELD, false)
    V_ERR_ERROR_IN_CRL_NEXT_UPDATE_FIELD = 16 unless const_defined?(:V_ERR_ERROR_IN_CRL_NEXT_UPDATE_FIELD, false)
    V_ERR_OUT_OF_MEM = 17 unless const_defined?(:V_ERR_OUT_OF_MEM, false)
    V_ERR_DEPTH_ZERO_SELF_SIGNED_CERT = 18 unless const_defined?(:V_ERR_DEPTH_ZERO_SELF_SIGNED_CERT, false)
    V_ERR_SELF_SIGNED_CERT_IN_CHAIN = 19 unless const_defined?(:V_ERR_SELF_SIGNED_CERT_IN_CHAIN, false)
    V_ERR_UNABLE_TO_GET_ISSUER_CERT_LOCALLY = 20 unless const_defined?(:V_ERR_UNABLE_TO_GET_ISSUER_CERT_LOCALLY, false)
    V_ERR_UNABLE_TO_VERIFY_LEAF_SIGNATURE = 21 unless const_defined?(:V_ERR_UNABLE_TO_VERIFY_LEAF_SIGNATURE, false)
    V_ERR_CERT_CHAIN_TOO_LONG = 22 unless const_defined?(:V_ERR_CERT_CHAIN_TOO_LONG, false)
    V_ERR_CERT_REVOKED = 23 unless const_defined?(:V_ERR_CERT_REVOKED, false)
    V_ERR_PATH_LENGTH_EXCEEDED = 25 unless const_defined?(:V_ERR_PATH_LENGTH_EXCEEDED, false)
    V_ERR_INVALID_PURPOSE = 26 unless const_defined?(:V_ERR_INVALID_PURPOSE, false)
    V_ERR_CERT_UNTRUSTED = 27 unless const_defined?(:V_ERR_CERT_UNTRUSTED, false)
    V_ERR_CERT_REJECTED = 28 unless const_defined?(:V_ERR_CERT_REJECTED, false)
    V_ERR_SUBJECT_ISSUER_MISMATCH = 29 unless const_defined?(:V_ERR_SUBJECT_ISSUER_MISMATCH, false)
    V_ERR_AKID_SKID_MISMATCH = 30 unless const_defined?(:V_ERR_AKID_SKID_MISMATCH, false)
    V_ERR_AKID_ISSUER_SERIAL_MISMATCH = 31 unless const_defined?(:V_ERR_AKID_ISSUER_SERIAL_MISMATCH, false)
    V_ERR_KEYUSAGE_NO_CERTSIGN = 32 unless const_defined?(:V_ERR_KEYUSAGE_NO_CERTSIGN, false)
    V_ERR_UNABLE_TO_GET_CRL_ISSUER = 33 unless const_defined?(:V_ERR_UNABLE_TO_GET_CRL_ISSUER, false)
    V_ERR_UNHANDLED_CRITICAL_EXTENSION = 34 unless const_defined?(:V_ERR_UNHANDLED_CRITICAL_EXTENSION, false)
    V_ERR_KEYUSAGE_NO_CRL_SIGN = 35 unless const_defined?(:V_ERR_KEYUSAGE_NO_CRL_SIGN, false)
    V_ERR_UNHANDLED_CRITICAL_CRL_EXTENSION = 36 unless const_defined?(:V_ERR_UNHANDLED_CRITICAL_CRL_EXTENSION, false)
    V_ERR_INVALID_NON_CA = 37 unless const_defined?(:V_ERR_INVALID_NON_CA, false)
    V_ERR_PROXY_PATH_LENGTH_EXCEEDED = 38 unless const_defined?(:V_ERR_PROXY_PATH_LENGTH_EXCEEDED, false)
    V_ERR_KEYUSAGE_NO_DIGITAL_SIGNATURE = 39 unless const_defined?(:V_ERR_KEYUSAGE_NO_DIGITAL_SIGNATURE, false)
    V_ERR_PROXY_CERTIFICATES_NOT_ALLOWED = 40 unless const_defined?(:V_ERR_PROXY_CERTIFICATES_NOT_ALLOWED, false)
    V_ERR_INVALID_EXTENSION = 41 unless const_defined?(:V_ERR_INVALID_EXTENSION, false)
    V_ERR_INVALID_POLICY_EXTENSION = 42 unless const_defined?(:V_ERR_INVALID_POLICY_EXTENSION, false)
    V_ERR_NO_EXPLICIT_POLICY = 43 unless const_defined?(:V_ERR_NO_EXPLICIT_POLICY, false)
    V_ERR_DIFFERENT_CRL_SCOPE = 44 unless const_defined?(:V_ERR_DIFFERENT_CRL_SCOPE, false)
    V_ERR_UNSUPPORTED_EXTENSION_FEATURE = 45 unless const_defined?(:V_ERR_UNSUPPORTED_EXTENSION_FEATURE, false)
    V_ERR_UNNESTED_RESOURCE = 46 unless const_defined?(:V_ERR_UNNESTED_RESOURCE, false)
    V_ERR_PERMITTED_VIOLATION = 47 unless const_defined?(:V_ERR_PERMITTED_VIOLATION, false)
    V_ERR_EXCLUDED_VIOLATION = 48 unless const_defined?(:V_ERR_EXCLUDED_VIOLATION, false)
    V_ERR_SUBTREE_MINMAX = 49 unless const_defined?(:V_ERR_SUBTREE_MINMAX, false)
    V_ERR_APPLICATION_VERIFICATION = 50 unless const_defined?(:V_ERR_APPLICATION_VERIFICATION, false)
    V_ERR_UNSUPPORTED_CONSTRAINT_TYPE = 51 unless const_defined?(:V_ERR_UNSUPPORTED_CONSTRAINT_TYPE, false)
    V_ERR_UNSUPPORTED_CONSTRAINT_SYNTAX = 52 unless const_defined?(:V_ERR_UNSUPPORTED_CONSTRAINT_SYNTAX, false)
    V_ERR_UNSUPPORTED_NAME_SYNTAX = 53 unless const_defined?(:V_ERR_UNSUPPORTED_NAME_SYNTAX, false)
    V_ERR_CRL_PATH_VALIDATION_ERROR = 54 unless const_defined?(:V_ERR_CRL_PATH_VALIDATION_ERROR, false)
    V_ERR_PATH_LOOP = 55 unless const_defined?(:V_ERR_PATH_LOOP, false)
    V_ERR_HOSTNAME_MISMATCH = 62 unless const_defined?(:V_ERR_HOSTNAME_MISMATCH, false)
    V_ERR_EMAIL_MISMATCH = 63 unless const_defined?(:V_ERR_EMAIL_MISMATCH, false)
    V_ERR_IP_ADDRESS_MISMATCH = 64 unless const_defined?(:V_ERR_IP_ADDRESS_MISMATCH, false)
    V_ERR_EE_KEY_TOO_SMALL = 66 unless const_defined?(:V_ERR_EE_KEY_TOO_SMALL, false)
    V_ERR_CA_KEY_TOO_SMALL = 67 unless const_defined?(:V_ERR_CA_KEY_TOO_SMALL, false)
    V_ERR_CA_MD_TOO_WEAK = 68 unless const_defined?(:V_ERR_CA_MD_TOO_WEAK, false)
    V_ERR_INVALID_CALL = 69 unless const_defined?(:V_ERR_INVALID_CALL, false)
    V_ERR_STORE_LOOKUP = 70 unless const_defined?(:V_ERR_STORE_LOOKUP, false)
    V_ERR_INVALID_CA = 79 unless const_defined?(:V_ERR_INVALID_CA, false)

    PURPOSE_SSL_CLIENT = 1 unless const_defined?(:PURPOSE_SSL_CLIENT, false)
    PURPOSE_SSL_SERVER = 2 unless const_defined?(:PURPOSE_SSL_SERVER, false)
    PURPOSE_NS_SSL_SERVER = 3 unless const_defined?(:PURPOSE_NS_SSL_SERVER, false)
    PURPOSE_SMIME_SIGN = 4 unless const_defined?(:PURPOSE_SMIME_SIGN, false)
    PURPOSE_SMIME_ENCRYPT = 5 unless const_defined?(:PURPOSE_SMIME_ENCRYPT, false)
    PURPOSE_CRL_SIGN = 6 unless const_defined?(:PURPOSE_CRL_SIGN, false)
    PURPOSE_ANY = 7 unless const_defined?(:PURPOSE_ANY, false)
    PURPOSE_OCSP_HELPER = 8 unless const_defined?(:PURPOSE_OCSP_HELPER, false)
    PURPOSE_TIMESTAMP_SIGN = 9 unless const_defined?(:PURPOSE_TIMESTAMP_SIGN, false)

    VERIFY_ERROR_STRINGS__ = { # :nodoc:
      0 => "ok",
      1 => "unspecified certificate verification error",
      2 => "unable to get issuer certificate",
      3 => "unable to get certificate CRL",
      4 => "unable to decrypt certificate's signature",
      5 => "unable to decrypt CRL's signature",
      6 => "unable to decode issuer public key",
      7 => "certificate signature failure",
      8 => "CRL signature failure",
      9 => "certificate is not yet valid",
      10 => "certificate has expired",
      11 => "CRL is not yet valid",
      12 => "CRL has expired",
      13 => "format error in certificate's notBefore field",
      14 => "format error in certificate's notAfter field",
      15 => "format error in CRL's lastUpdate field",
      16 => "format error in CRL's nextUpdate field",
      17 => "out of memory",
      18 => "self-signed certificate",
      19 => "self-signed certificate in certificate chain",
      20 => "unable to get local issuer certificate",
      21 => "unable to verify the first certificate",
      22 => "certificate chain too long",
      23 => "certificate revoked",
      25 => "path length constraint exceeded",
      26 => "unsuitable certificate purpose",
      27 => "certificate not trusted",
      28 => "certificate rejected",
      29 => "subject issuer mismatch",
      30 => "authority and subject key identifier mismatch",
      31 => "authority and issuer serial number mismatch",
      32 => "key usage does not include certificate signing",
      33 => "unable to get CRL issuer certificate",
      34 => "unhandled critical extension",
      35 => "key usage does not include CRL signing",
      36 => "unhandled critical CRL extension",
      37 => "invalid non-CA certificate (has CA markings)",
      38 => "proxy path length constraint exceeded",
      39 => "key usage does not include digital signature",
      40 => "proxy certificates not allowed, please set the appropriate flag",
      41 => "invalid or inconsistent certificate extension",
      42 => "invalid or inconsistent certificate policy extension",
      43 => "no explicit policy",
      44 => "different CRL scope",
      45 => "unsupported extension feature",
      46 => "RFC 3779 resource not subset of parent's resources",
      47 => "permitted subtree violation",
      48 => "excluded subtree violation",
      49 => "name constraints minimum and maximum not supported",
      50 => "application verification failure",
      51 => "unsupported name constraint type",
      52 => "unsupported or invalid name constraint syntax",
      53 => "unsupported or invalid name syntax",
      54 => "CRL path validation error",
      55 => "path loop",
      62 => "hostname mismatch",
      63 => "email address mismatch",
      64 => "IP address mismatch",
      66 => "EE certificate key too weak",
      67 => "CA certificate key too weak",
      68 => "CA signature digest algorithm too weak",
      69 => "invalid certificate verification context",
      70 => "issuer certificate lookup error",
      79 => "invalid CA certificate",
    }.freeze

    class StoreContextError < OpenSSLError; end unless const_defined?(:StoreContextError, false)

    # X509_STORE_CTX: one verification.  Built by #verify here, and handed to an SSLContext's
    # verify_callback during a handshake with the verdict SslStream's chain check reached.
    class StoreContext
      attr_reader :chain, :current_cert, :current_crl
      attr_accessor :error_depth, :flags, :purpose, :trust, :time

      def initialize(store, cert = nil, chain = nil)
        @store = store
        @cert = cert
        @untrusted = chain
        @error = 0
        @error_depth = 0
        @chain = nil
        @current_cert = cert
        @current_crl = nil
      end

      def self.__for_callback(chain, error) # :nodoc:
        ctx = allocate
        ctx.__init_callback(chain, error)
        ctx
      end

      def __init_callback(chain, error) # :nodoc:
        @chain = chain
        @current_cert = chain.first
        @error = error
        @error_depth = 0
        @current_crl = nil
      end

      def verify
        raise StoreContextError, "no certificate to verify" if @cert.nil?
        result = @store.verify(@cert, @untrusted)
        @error = @store.error
        @chain = @store.chain
        result = @store.verify_callback.call(result, self) ? true : false if @store.verify_callback
        result
      end

      def error
        @error
      end

      def error=(code)
        @error = Integer(code)
      end

      def error_string
        VERIFY_ERROR_STRINGS__[@error] || "unknown certificate verification error"
      end

      def cleanup
        raise NotImplementedError, "cleanup is not supported"
      end
    end
  end
end

# The rest of OpenSSL, each part on the piece of System.Security.Cryptography
# that corresponds to it.  They are separate files because each is a self
# contained translation of one of libcrypto's object models.
require 'openssl/bn'
require 'openssl/asn1'
require 'openssl/cipher'
require 'openssl/pkey'
require 'openssl/ssl'
