# Differential matrix for the frames a backtrace shows between a probe's block and what raises in it: the core methods that
# call back into Ruby (each, map, tap, then, instance_eval, define_method bodies, Comparable through <=>, Enumerable through
# each...), a method sent (send, public_send, __send__ of an operator and of a method with a frame of its own), and library
# methods that raise themselves. IronRuby finds a library method's frame on the CLR stack, where optimized code may leave
# none: a method whose last call is a tail call, or one inlined into its caller. So each probe runs cold, then thousands of
# times, then again after a pause in which .NET's tiered compilation optimizes what was called, and every distinct answer is
# printed: an answer that changes is a frame that comes and goes. Run it under CRuby and under ./ir.sh as built and with
# every method optimized from its first call, and diff:
#
#   ruby Util/backtrace-frames-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/backtrace-frames-matrix.rb > /tmp/jit.txt
#   DOTNET_TieredCompilation=0 ./ir.sh Util/backtrace-frames-matrix.rb > /tmp/notiered.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/notiered.txt
#
# (Util/perf/gate-matrices.rb ... --mode notiered=DOTNET_TieredCompilation=0 runs the second.)

WARM = 3000

def labels
  yield
  :none
rescue Exception => e
  e.backtrace_locations.map(&:label).take_while { |l| l != "Object#labels" }.join(" < ")
end

def t(name, &probe)
  seen = [labels(&probe)]
  # every distinct answer of the warm-up too: a frame missing from some calls in between is an answer of its own
  WARM.times { v = labels(&probe); seen << v unless seen.include?(v) }
  sleep 0.3
  2.times { v = labels(&probe); seen << v unless seen.include?(v) }
  puts "#{name.ljust(40)} => #{seen.join('  |  ')}"
end

FS = "s".freeze
FA = [1].freeze
FH = {}.freeze
class User
  def go = raise("x")
  def <<(x) = raise("x")
  def [](x) = raise("x")
  def <=>(o) = raise("x")
  include Comparable
end
U = User.new
class Raiser
  include Enumerable
  def each
    yield 1
    yield 2
  end
end
R = Raiser.new

# ---------------------------------------------------------------- 1. a method sent

t("send String#<<")            { FS.send(:<<, "x") }
t("public_send String#<<")     { FS.public_send(:<<, "x") }
t("__send__ String#<<")        { FS.__send__(:<<, "x") }
t("send String#concat")        { FS.send(:concat, "x") }
t("send Array#<<")             { FA.send(:<<, 1) }
t("public_send Array#[]=")     { FA.public_send(:[]=, 0, 1) }
t("send Array#push")           { FA.send(:push, 1) }
t("send Hash#[]=")             { FH.send(:[]=, 1, 2) }
t("public_send Hash#store")    { FH.public_send(:store, 1, 2) }
t("send Integer#+")            { 1.send(:+, nil) }
t("public_send Integer#/")     { 1.public_send(:/, 0) }
t("send Array#fetch")          { [].send(:fetch, 3) }
t("send String name")          { FS.send("<<", "x") }
t("send user method")          { U.send(:go) }
t("public_send user <<")       { U.public_send(:<<, 1) }
t("send with a block")         { [1].send(:each) { raise "x" } }
t("public_send map")           { [1].public_send(:map) { raise "x" } }
t("__send__ tap")              { 1.__send__(:tap) { raise "x" } }
t("send send")                 { FS.send(:send, :<<, "x") }
t("method(:<<).call")          { FS.method(:<<).call("x") }
t("instance_method bind_call") { String.instance_method(:<<).bind_call(FS, "x") }

# ---------------------------------------------------------------- 2. operators called as operators

t("String#<< operator")        { FS << "x" }
t("Array#[]= operator")        { FA[0] = 1 }
t("Hash#[]= operator")         { FH[1] = 2 }
t("Integer#+ operator")        { 1 + nil }
t("Integer#/ operator")        { 1 / 0 }
t("user << operator")          { U << 1 }
t("user [] operator")          { U[1] }

# ---------------------------------------------------------------- 3. core methods that yield

t("Array#each")                { [1].each { raise "x" } }
t("Array#map")                 { [1].map { raise "x" } }
t("Array#select")              { [1].select { raise "x" } }
t("Array#each_with_index")     { [1].each_with_index { raise "x" } }
t("Array#each_slice")          { [1].each_slice(1) { raise "x" } }
t("Array#sort block")          { [2, 1].sort { raise "x" } }
t("Array#sort_by")             { [2, 1].sort_by { raise "x" } }
t("Array#max_by")              { [2, 1].max_by { raise "x" } }
t("Array#inject")              { [2, 1].inject { raise "x" } }
t("Array#sum block")           { [1].sum { raise "x" } }
t("Array#delete_if")           { [1].delete_if { raise "x" } }
t("Array#fill block")          { [1].fill { raise "x" } }
t("Array.new block")           { Array.new(1) { raise "x" } }
t("Array#zip block")           { [1].zip([2]) { raise "x" } }
t("Array#cycle")               { [1].cycle { raise "x" } }
t("Hash#each")                 { {a: 1}.each { raise "x" } }
t("Hash#map")                  { {a: 1}.map { raise "x" } }
t("Hash#fetch block")          { {}.fetch(:a) { raise "x" } }
t("Hash default proc")         { Hash.new { raise "x" }[:a] }
t("Hash#transform_values")     { {a: 1}.transform_values { raise "x" } }
t("Integer#times")             { 1.times { raise "x" } }
t("Integer#upto")              { 1.upto(2) { raise "x" } }
t("Integer#step")              { 1.step(2) { raise "x" } }
t("Range#each")                { (1..2).each { raise "x" } }
t("Range#map")                 { (1..2).map { raise "x" } }
t("String#each_char")          { "ab".each_char { raise "x" } }
t("String#gsub block")         { "ab".gsub(/a/) { raise "x" } }
t("String#scan block")         { "ab".scan(/a/) { raise "x" } }
t("Kernel#tap")                { 1.tap { raise "x" } }
t("Kernel#then")               { 1.then { raise "x" } }
t("Kernel#loop")               { loop { raise "x" } }
t("Kernel#catch")              { catch(:t) { raise "x" } }
t("instance_eval")             { 1.instance_eval { raise "x" } }
t("instance_exec")             { 1.instance_exec { raise "x" } }
t("class_eval")                { User.class_eval { raise "x" } }
t("Proc#call")                 { proc { raise "x" }.call }
t("lambda.()")                 { -> { raise "x" }.() }
t("Symbol#to_proc")            { [1].each(&:nope) }
t("Method#to_proc")            { [1].each(&U.method(:go)) rescue raise "x" }
t("Enumerator#next")           { [].each.next }
t("Enumerator#each")           { [1].each.each { raise "x" } }
t("Enumerator#with_index")     { [1].each.with_index { raise "x" } }
t("Object#to_enum each")       { [1].to_enum.each { raise "x" } }

# ---------------------------------------------------------------- 4. through the protocol methods

t("Comparable#<")              { U < U }
t("Comparable#==")             { U == 1 ? nil : raise("x") }
t("Comparable#clamp")          { U.clamp(U, U) }
t("Comparable#between?")       { U.between?(U, U) }
t("Enumerable#map")            { R.map { raise "x" } }
t("Enumerable#select")         { R.select { raise "x" } }
t("Enumerable#min_by")         { R.min_by { raise "x" } }
t("Enumerable#sort_by")        { R.sort_by { raise "x" } }
t("Enumerable#inject")         { R.inject { raise "x" } }
t("Enumerable#each_slice")     { R.each_slice(1) { raise "x" } }
t("Enumerable#to_a, sort")     { [U, U].sort }
t("Array#max <=>")             { [U, U].max }

# ---------------------------------------------------------------- 5. a library method that raises

t("Kernel#Integer")            { Integer("zz") }
t("Kernel.Integer")            { Kernel.Integer("zz") }
t("Kernel#Float")              { Float("zz") }
t("Array#fetch")               { [].fetch(3) }
t("Hash#fetch")                { {}.fetch(:a) }
t("String#%")                  { "%d" % "x" }
t("Array#first(-1)")           { [].first(-1) }
t("Integer#chr")               { -1.chr }
t("String#to_sym bad")         { "a".encode("UTF-16LE").to_sym rescue raise "x" }
t("Kernel#raise")              { raise "x" }
t("Kernel#require")            { require "no_such_feature_xyz" }
t("Object#method missing")     { method(:no_such_xyz) }
t("define_method body")        { User.define_method(:dm) { raise "x" }; U.dm }
t("method_missing")            { U.no_such_xyz }
t("Comparable on Integer")     { 1.clamp(2, 1) }
# constructors whose frame (X#initialize) optimized code inlined or tail-called away, and Method#call's frame at the calls
# that send #call, with more than eight values, and around the rule's own arity error
t("Range.new")                 { Range.new(1, "a") }
t("Time.new")                  { Time.new(2000, 13) }
t("Thread::Queue.new")         { Thread::Queue.new(1) }
t("Dir.new")                   { Dir.new("/no_such_dir_xyz") }
t("Regexp.new")                { Regexp.new("(") }
t("Encoding::Converter.new")   { Encoding::Converter.new("x", "y") }
class User
  def boom(*) = raise("x")
  def boom1(a) = raise("x")
end
BM = U.method(:boom)
BM1 = U.method(:boom1)
t("Method public_send(:call)") { BM.public_send(:call, 1) }
t("Method send(:call)")        { BM.send(:call, 1) }
t("Method __send__(:call)")    { BM.__send__(:call, 1) }
t("Method method(:call).call") { BM.method(:call).call(1) }
t("Method public_send(:[])")   { BM.public_send(:[], 1) }
t("bind_call public_send")     { User.instance_method(:boom).public_send(:bind_call, U, 1) }
t("Method#to_proc public_send"){ BM.to_proc.public_send(:call, 1) }
t("Method#call 9 arguments")   { BM.call(1, 2, 3, 4, 5, 6, 7, 8, 9) }
t("Method#call arity")         { BM1.call }
t("Method#[] arity")           { BM1[] }
t("Method#=== arity")          { BM1.===() }
