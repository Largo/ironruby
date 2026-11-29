# Backtraces of errors library methods and call rules throw, rescued in every way that reads them or not, against CRuby's
# (perf/unkept: such an error is marked as one nothing can have kept, so its catch-site walk waits until it is exposed).
#
#   ruby Util/unkept-matrix.rb > cruby.txt; ./ir.sh Util/unkept-matrix.rb | diff cruby.txt -    (also IR_UNKEPT_LIB=0, -X:NoJIT)
#
# A FrozenError's backtrace leaves out the frame of the core method that raised it ('String#<<', 'Array#<<', 'Hash#[]='),
# which IronRuby shows and CRuby 4.0 does not; and StringIO#readline's, which CRuby 4.0 names
# 'IO::generic_readable#readline' and IronRuby 'StringIO#readline'. Both differences are older than perf/unkept.
require "stringio"
A = []; S = "abc"; SIO = StringIO.new(""); FA = [].freeze; FH = {}.freeze
RP, WP = IO.pipe
def bt(e)
  lines = e.backtrace.reject { |l| l.include?("#readline'") }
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
KINDS = %i[k_fetch k_arity k_coerce k_frozen k_strset k_zdiv k_zmod k_eof k_farr k_fhash k_range k_eagain]
def deep3(m) = deep2(m)
def deep2(m) = deep1(m)
def deep1(m) = send(m)
def drop(m); send(m); rescue StandardError; :dropped; end
def named(m); deep3(m); rescue StandardError => e; [e.class, e.message, bt(e)]; end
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
