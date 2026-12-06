# Backtraces of errors library methods and call rules throw, rescued in every way that reads them or not, against CRuby's
# (perf/unkept: such an error is marked as one nothing can have kept, so its catch-site walk waits until it is exposed).
#
#   ruby Util/unkept-matrix.rb > cruby.txt; ./ir.sh Util/unkept-matrix.rb | diff cruby.txt -    (also IR_UNKEPT_LIB=0, -X:NoJIT)
#
# A FrozenError's backtrace leaves out the frame of the core method that raised it ('String#<<', 'Array#<<', 'Hash#[]='),
# which IronRuby shows and CRuby 4.0 does not; and StringIO#readline's, which CRuby 4.0 names
# 'IO::generic_readable#readline' and IronRuby 'StringIO#readline'; and File.open's 'IO.open' frame, which IronRuby does not
# show, and CRuby's " @ rb_sysopen" in an Errno's message. All these differences are older than perf/unkept.
require "stringio"
A = []; S = "abc"; SIO = StringIO.new(""); FA = [].freeze; FH = {}.freeze
RP, WP = IO.pipe
def bt(e)
  lines = e.backtrace.reject { |l| l.include?("#readline'") || l.include?("in 'IO.open'") }
  lines = lines.drop(1) if e.is_a?(FrozenError) && lines.first =~ /in '(String|Array|Hash)#/
  lines.map { |l| l.sub(/^.*\//, '') }.first(6)
end
def k_fetch = A.fetch(1)
def k_arity = k_fetch(1)
def k_coerce = 1 + nil
def k_frozen = "x".freeze << "y"
def k_strset = (S[10, 1] = "z")
def k_zdiv = 1 / 0
def k_zmod = 1 % 0
def k_eof = SIO.readline
def k_farr = FA << 1
def k_fhash = FH[1] = 2
def k_range = 300.chr
def k_eagain = RP.read_nonblock(1)
def k_enoent = File.open("/nonexistent/unkept-matrix")
def k_enotdir = File.open(__FILE__ + "/x")
def k_eexist = File.open(__FILE__, File::CREAT | File::EXCL | File::WRONLY)
KINDS = %i[k_fetch k_arity k_coerce k_frozen k_strset k_zdiv k_zmod k_eof k_farr k_fhash k_range k_eagain k_enoent k_enotdir k_eexist]
def deep3(m) = deep2(m)
def deep2(m) = deep1(m)
def deep1(m) = send(m)
def drop(m); send(m); rescue StandardError; :dropped; end
def named(m); deep3(m); rescue StandardError => e; [e.class, e.message.sub(" @ rb_sysopen", ""), bt(e)]; end
def keep(m); deep3(m); rescue StandardError => e; e; end
def via_gvar(m); begin; send(m); ensure; $seen = $! && bt($!); end; rescue StandardError; $seen; end
def reraise_inner(m); send(m); rescue StandardError; raise; end
def reraise(m); reraise_inner(m); rescue StandardError => e; bt(e); end
def in_block(m); [1].each { |_| deep2(m) }; rescue StandardError => e; bt(e); end
def caught_then_other(m); drop(m); raise "later"; rescue => e; bt(e); end
KINDS.each do |m|
  p m
  p drop(m)
  p named(m)
  e = keep(m); p bt(e)
  p via_gvar(m)
  p reraise(m)
  p in_block(m)
  p caught_then_other(m)
  # many in a row, then one looked at
  200.times { drop(m) }
  p named(m)[2]
end

# An Errno's #initialize redefined to keep what it makes: the exception the rescue gets is that one, so its backtrace is
# taken at once (RubyExceptionData.HandleException, perf/errnodefer) and read after the frame that rescued it returned.
$kept_errnos = []
class Errno::ENOENT
  alias __matrix_init__ initialize
  def initialize(*a) = (__matrix_init__(*a); $kept_errnos << self)
end
def errno_dropped; deep3(:k_enoent); rescue SystemCallError; :dropped; end
p errno_dropped
p [$kept_errnos.size, bt($kept_errnos.last), $kept_errnos.last.errno, $kept_errnos.last.message.sub(" @ rb_sysopen", "").sub(/ - .*/, "")]

# A StandardError#initialize that keeps self: the prelude's SystemCallError#initialize reaches it with `super', so an Errno
# HandleException makes again is kept there too, and its catch-site walk has to be taken at once (perf/errnodefer looked
# only at the #new and #initialize the calls resolve to, and let it wait: read once the rescuing frame was gone, the backtrace
# lost the frames above it). A bare rescue (SystemCallError.=== is the prelude's, which takes the walk), in a frame that runs
# compiled (hot), read later from elsewhere.
class StandardError
  alias __matrix_std_init__ initialize
  def initialize(*a) = (__matrix_std_init__(*a); $kept_std = self if is_a?(Errno::ENOTDIR))
end
def errno_dropped2; deep3(:k_enotdir); rescue; :dropped; end
def outer_a = errno_dropped2
def outer_b = outer_a
300.times { outer_b }
def reader = $kept_std.backtrace.map { |l| l.sub(/^.*\//, "") }.reject { |l| l.include?("in 'IO.open'") }
def reader2 = reader
p reader2
class StandardError; alias initialize __matrix_std_init__; end
