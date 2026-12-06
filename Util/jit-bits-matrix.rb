# Differential matrix for Integer#anybits?, #allbits? and #nobits? in methods the method JIT compiles
# (JitCompiler.EmitBitsQuery): prism's `flags.anybits?(NodeFlags::NEWLINE)' and the like. Run under CRuby and under ./ir.sh
# in every mode, and diff:
#
#   ruby Util/jit-bits-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-bits-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-bits-matrix.rb > /tmp/nojit.txt
#   IR_JIT_BITS=0 ./ir.sh Util/jit-bits-matrix.rb > /tmp/off.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt && diff /tmp/mri.txt /tmp/off.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-bits-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep BQ
# The traps: negative numbers (infinite two's complement), a mask of 0, a Bignum beyond 64 bits on either side, a Float, a
# String, nil or an object with to_int as the mask, nil as the receiver, Integer#anybits? redefined after the method is hot,
# a refinement, a protected attr_reader as the receiver (prism's `flags').

def t(label)
  print label.ljust(52), ' => '
  begin
    v = yield
    puts v.inspect
  rescue Exception => e
    puts "#{e.class}: #{e.message[0, 70]}"
  end
end

HOT = 300

def warm(n = HOT)
  i = 0
  r = nil
  while i < n
    r = yield i
    i += 1
  end
  r
end

module BQFlags
  NEWLINE = 1
  STATIC = 2
  HIGH = 1 << 40
end
class BQ
  def initialize(flags) = (@flags = flags)
  attr_reader :flags
  protected :flags
  attr_writer :flags
  def newline? = flags.anybits?(BQFlags::NEWLINE)
  def static? = flags.anybits?(BQFlags::STATIC)
  def high? = flags.anybits?(BQFlags::HIGH)
  def both? = flags.allbits?(BQFlags::NEWLINE | BQFlags::STATIC)
  def none? = flags.nobits?(BQFlags::STATIC)
  def ivar_any(m) = @flags.anybits?(m)
  def ivar_all(m) = @flags.allbits?(m)
  def ivar_no(m) = @flags.nobits?(m)
  def local(x, m) = x.anybits?(m)
end
class ToIntMask
  def to_int = 2
end
module BQRefine
  refine Integer do
    def anybits?(m) = :refined
  end
end
class BQRefined
  using BQRefine
  def any(x) = x.anybits?(1)
end

o = BQ.new(3)
t("anybits? via protected flags")                  { warm { |i| o.flags = i; o.newline? }; [o.newline?, (o.flags = 2; o.newline?)] }
t("anybits? STATIC")                               { warm { |i| o.flags = i; o.static? }; o.flags = 6; o.static? }
t("allbits?")                                      { warm { |i| o.flags = i; o.both? }; [(o.flags = 3; o.both?), (o.flags = 1; o.both?)] }
t("nobits?")                                       { warm { |i| o.flags = i; o.none? }; [(o.flags = 1; o.none?), (o.flags = 2; o.none?)] }
t("a 41-bit mask")                                 { warm { |i| o.flags = i; o.high? }; [(o.flags = 1 << 40; o.high?), (o.flags = 1; o.high?)] }
t("negative receiver")                             { warm { |i| o.flags = -i; o.ivar_any(1) }; [o.ivar_any(2), (o.flags = -1; o.ivar_all(255)), (o.flags = -2; o.ivar_no(1))] }
t("negative mask")                                 { o.flags = 6; warm { |i| o.ivar_all(i) }; [o.ivar_all(-1), o.ivar_any(-8), o.ivar_no(-1), (o.flags = ~1; o.ivar_all(-2))] }
t("mask 0")                                        { o.flags = 5; warm { |i| o.ivar_any(i & 1) }; [o.ivar_any(0), o.ivar_all(0), o.ivar_no(0)] }
t("Bignum receiver")                               { warm { |i| o.flags = i; o.ivar_any(1) }; [(o.flags = 2**70 + 1; o.ivar_any(1)), o.ivar_all(2**70), o.ivar_no(2)] }
t("Bignum mask")                                   { o.flags = 3; warm { |i| o.ivar_any(i) }; [o.ivar_any(2**70), o.ivar_all(2**70 + 1), o.ivar_no(2**70)] }
t("Float mask")                                    { o.flags = 3; warm { |i| o.ivar_any(i) }; o.ivar_any(1.0) }
t("String mask")                                   { o.ivar_any("1") }
t("nil mask")                                      { o.ivar_any(nil) }
t("to_int mask")                                   { [o.ivar_any(ToIntMask.new), o.ivar_all(ToIntMask.new)] }
t("nil receiver")                                  { warm { |i| o.local(i, 1) }; o.local(nil, 1) }
t("Float receiver")                                { o.local(1.5, 1) }
t("local, hot")                                    { warm { |i| o.local(i, 3) }; [o.local(4, 3), o.local(5, 3)] }
t("refined")                                       { r = BQRefined.new; warm { |i| r.any(i) }; r.any(1) }
class Integer
  alias_method :__orig_anybits, :anybits?
  def anybits?(m) = :redefined
end
t("Integer#anybits? redefined after hot")          { [o.ivar_any(1), o.local(1, 1), (o.flags = 1; o.newline?)] }
class Integer
  alias_method :anybits?, :__orig_anybits
end
t("restored")                                      { [o.ivar_any(1), o.local(1, 1)] }
puts "end"
