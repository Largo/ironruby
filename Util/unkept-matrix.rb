# Backtraces of errors library methods and call rules throw, rescued in every way that reads them or not, against CRuby's
# (perf/unkept: such an error is marked as one nothing can have kept, so its catch-site walk waits until it is exposed).
#
#   ruby Util/unkept-matrix.rb > cruby.txt; ./ir.sh Util/unkept-matrix.rb | diff cruby.txt -    (also IR_UNKEPT_LIB=0, -X:NoJIT)
#
# The frozen String's backtrace leaves out 'String#<<', which IronRuby shows and CRuby 4.0 does not (a difference older than
# perf/unkept, with or without it).
A = []; S = "abc"
def bt(e) = e.backtrace.reject { |l| l.include?("in 'String#<<'") }.map { |l| l.sub(/^.*\//, '') }.first(6)
def k_fetch = A.fetch(1)
def k_arity = k_fetch(1)
def k_coerce = 1 + nil
def k_frozen = "x".freeze << "y"
def k_strset = (S[10, 1] = "z")
KINDS = %i[k_fetch k_arity k_coerce k_frozen k_strset]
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
