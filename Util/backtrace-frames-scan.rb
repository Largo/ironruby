# The frames of every public method of a set of core objects, called the ways that make a library method raise or call back
# into Ruby: with a block that raises, with an argument it cannot use, and both. backtrace-frames-matrix.rb probes chosen shapes;
# this walks the methods themselves, so that a method whose frame optimized code leaves out (its last call a tail call, its body
# inlined into a compiled rule) is found whichever it is - about 1,300 library methods end in `return Call(...)'. Each probe runs
# cold and again after WARM calls and a pause for .NET's tier-1 compile; a line prints every distinct answer. Diff it with CRuby's:
#
#   ruby Util/backtrace-frames-scan.rb > /tmp/mri.txt
#   ./ir.sh Util/backtrace-frames-scan.rb > /tmp/jit.txt
#   DOTNET_TieredCompilation=0 ./ir.sh Util/backtrace-frames-scan.rb > /tmp/notiered.txt
#
# Lines differ for reasons other than frames too (a method one has and the other not, a different error): read the diff, and
# narrow with ONLY=Array,String. WARM=0 skips the warm runs.

WARM = (ENV["WARM"] || 200).to_i
ONLY = ENV["ONLY"]&.split(",")

class Odd; end
ODD = Odd.new

SAMPLES = {
  "Array" => -> { [3, 1, 2] }, "Hash" => -> { {a: 1, b: 2} }, "String" => -> { +"abc" }, "Symbol" => -> { :abc },
  "Integer" => -> { 7 }, "Float" => -> { 2.5 }, "Rational" => -> { 3r }, "Range" => -> { (1..3) }, "Struct" => -> { Struct.new(:a, :b).new(1, 2) },
  "Proc" => -> { proc { |x| x } }, "Time" => -> { Time.at(0).utc }, "Regexp" => -> { /b/ }, "MatchData" => -> { /b/.match("abc") },
  "Enumerator" => -> { [1, 2].each }, "Comparable" => -> { "abc" }, "Kernel" => -> { Object.new }, "NilClass" => -> { nil },
  "Set" => -> { Set[1, 2] }, "Exception" => -> { RuntimeError.new("e") }, "Encoding" => -> { Encoding::UTF_8 },
}

# blocking, spawning, exiting, process- or global-state-changing, or taking unbounded time or memory
DENY = %i[
  exit exit! abort fork spawn system exec ` sleep loop gets readline readlines select trap syscall srand display puts print p pp
  warn require require_relative load autoload set_trace_func trace_var untrace_var binding open test catch throw callcc
  instance_variable_set remove_instance_variable freeze extend define_singleton_method singleton_method_added
  cycle repeated_combination repeated_permutation permutation combination product step upto downto times
  each_entry lazy chain itself object_id __id__ hash public_send send __send__ method public_method singleton_method
  instance_exec instance_eval tap then yield_self frozen? dup clone initialize_copy initialize_dup initialize_clone
  to_enum enum_for nonzero? !~ =~ fill replace concat prepend insert push unshift << append []= store delete clear
  compare_by_identity rehash default= default_proc= keep_if select! filter! reject! delete_if map! collect! sort!
  sort_by! uniq! compact! flatten! shuffle! reverse! rotate! slice! squeeze! gsub! sub! tr! tr_s! delete! upcase!
  downcase! capitalize! swapcase! strip! lstrip! rstrip! chomp! chop! succ! next! force_encoding encode! unicode_normalize!
  setbyte bytesplice clear_memo resume transfer
].freeze

def labels
  yield
  nil
rescue Exception => e
  locs = e.backtrace_locations || []
  "#{e.class}: " + locs.map(&:label).take_while { |l| l != "Object#labels" && l !~ /\Ablock in Object#probe/ }.join(" < ")
end

def probe(name, &body)
  seen = [labels(&body)]
  if WARM > 0
    WARM.times { labels(&body) }
    v = labels(&body)
    seen << v unless seen.include?(v)
  end
  return if seen == [nil]
  puts "#{name} => #{seen.map(&:inspect).join('  |  ')}"
end

SAMPLES.each do |cls, make|
  next if ONLY && !ONLY.include?(cls)
  names = make.().public_methods.sort - DENY
  names.each do |m|
    probe("#{cls}##{m} {raise}") { make.().public_send(m) { raise "x" } }
    probe("#{cls}##{m}(odd)") { make.().public_send(m, ODD) }
    probe("#{cls}##{m}(odd) {raise}") { make.().public_send(m, ODD) { raise "x" } }
  end
end
sleep 0.3 if WARM > 0
