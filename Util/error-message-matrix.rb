# Differential matrix for exception messages and backtraces: the message, the class, and
# every backtrace frame's file, line and label, for a spread of failing snippets.
#
#   ruby    Util/error-message-matrix.rb > /tmp/cruby-em.txt
#   ./ir.sh Util/error-message-matrix.rb > /tmp/ir-em.txt
#   diff -u /tmp/cruby-em.txt /tmp/ir-em.txt
#
# Each snippet is written to a file of its own and loaded, so its line numbers are its own
# and its top level is labelled '<top (required)>'; frames of this script (the harness) are
# cut off, absolute paths are stripped and object addresses blanked.
#
# Three sections:
#   in-process  every snippet, loaded once (IronRuby: mostly interpreted code)
#   compiled    the same snippets again in a child process that runs everything compiled
#               (IronRuby: -X:NoAdaptiveCompilation) - the frames must report the same lines
#   report      a few scripts run as `ruby FILE`, whose uncaught error report (stderr) is compared
#               - '<main>', the "(Class)" suffix, cause chains, detailed_message
#
# The child processes are this interpreter again: RbConfig.ruby for CRuby, ./ir.sh for
# IronRuby (override with MATRIX_RUBY).
#
# ruby/spec pins some messages with raise_consistent_error (see
# spec/core/*/try_convert_spec.rb): IronRuby keeps those wordings ("can't convert X into Y")
# even where CRuby 4.0 differs, so a diff in one of them is expected, not a bug.

require 'tmpdir'
require 'fileutils'
require 'rbconfig'

CASES = []
def snippet(label, code, warm: false)
  CASES << [label, code, warm]
end

# --- NoMethodError --------------------------------------------------------------------------

snippet "nomethod instance", <<~'RUBY'
  class Foo; end
  Foo.new.nope
RUBY
snippet "nomethod nil", "nil.nope\n"
snippet "nomethod true", "true.nope\n"
snippet "nomethod false", "false.nope\n"
snippet "nomethod Integer", "12.nope\n"
snippet "nomethod Float", "1.5.nope\n"
snippet "nomethod String", "'abc'.nope\n"
snippet "nomethod Symbol", ":sym.nope\n"
snippet "nomethod Array", "[1, 2].nope\n"
snippet "nomethod Hash", "{a: 1}.nope\n"
snippet "nomethod class", "String.nope\n"
snippet "nomethod module", "Comparable.nope\n"
snippet "nomethod main explicit self", "self.nope\n"
snippet "nomethod main parens", "nope()\n"
snippet "nomethod main args", "nope(1)\n"
snippet "nomethod singleton object", <<~'RUBY'
  o = Object.new
  def o.x; end
  o.nope
RUBY
snippet "nomethod anonymous class instance", "Class.new.new.nope\n"
snippet "nomethod anonymous class", "Class.new.nope\n"
snippet "nomethod anonymous module", "Module.new.nope\n"
snippet "nomethod singleton class", "Object.new.singleton_class.nope\n"
snippet "nomethod BasicObject", "BasicObject.new.nope\n"
snippet "nomethod nested class", <<~'RUBY'
  module Outer; class Inner; end; end
  Outer::Inner.new.nope
RUBY
snippet "nomethod custom inspect", <<~'RUBY'
  class Loud; def inspect; "LOUD"; end; end
  Loud.new.nope
RUBY
snippet "nomethod custom name", <<~'RUBY'
  class Named; def self.name; "Renamed"; end; end
  Named.new.nope
RUBY
snippet "nomethod in instance_eval", "Object.new.instance_eval { nope }\n"
snippet "nomethod via send", "Object.new.send(:nope)\n"
snippet "nomethod via public_send", "Object.new.public_send(:nope)\n"
snippet "nomethod safe nav ok then fail", "nil&.nope; 1.nope\n"
snippet "private method", <<~'RUBY'
  class Foo; private def priv; end; end
  Foo.new.priv
RUBY
snippet "private method Kernel#puts", "1.puts\n"
snippet "protected method", <<~'RUBY'
  class Foo; protected def prot; end; end
  Foo.new.prot
RUBY
snippet "private method on class", <<~'RUBY'
  class Foo; def self.x; end; private_class_method :x; end
  Foo.x
RUBY
snippet "private setter via send ok, public_send fails", <<~'RUBY'
  class Foo; private def v=(x); end; end
  Foo.new.public_send(:v=, 1)
RUBY
snippet "super without superclass method", <<~'RUBY'
  class Foo
    def bar
      super
    end
  end
  Foo.new.bar
RUBY
snippet "zsuper in module", <<~'RUBY'
  module M
    def hi(a)
      super
    end
  end
  class Foo; include M; end
  Foo.new.hi(1)
RUBY
snippet "method_missing re-raise", <<~'RUBY'
  class Ghost
    def method_missing(name, *args)
      name == :boo ? :boo : super
    end
  end
  Ghost.new.nope
RUBY
snippet "NoMethodError#name/receiver/args", <<~'RUBY'
  begin
    [1].nope(2, 3)
  rescue NoMethodError => e
    raise "#{e.name.inspect} #{e.receiver.inspect} #{e.args.inspect}"
  end
RUBY

# --- NameError ------------------------------------------------------------------------------

snippet "undefined local main", "xyz\n"
snippet "undefined local in method", <<~'RUBY'
  class Foo
    def bar
      baz
    end
  end
  Foo.new.bar
RUBY
snippet "undefined local in class body", <<~'RUBY'
  class Foo
    baz
  end
RUBY
snippet "undefined local in module body", <<~'RUBY'
  module Mod
    baz
  end
RUBY
snippet "uninitialized constant", "Xyz\n"
snippet "uninitialized constant scoped", "String::Xyz\n"
snippet "uninitialized constant nested lookup", <<~'RUBY'
  module A
    class B
      def c
        Missing
      end
    end
  end
  A::B.new.c
RUBY
snippet "uninitialized constant top ::", "::Xyz\n"
snippet "uninitialized constant anonymous module", "Module.new::Xyz\n"
snippet "const_get bad name", "Object.const_get(:bad)\n"
snippet "uninitialized class variable", <<~'RUBY'
  class Foo
    def x
      @@nope
    end
  end
  Foo.new.x
RUBY
snippet "instance_variable_get bad name", "Object.new.instance_variable_get('bad')\n"
snippet "method(:nope)", "Object.new.method(:nope)\n"
snippet "instance_method(:nope)", "String.instance_method(:nope)\n"
snippet "remove_method missing", <<~'RUBY'
  class Foo
    remove_method :nope
  end
RUBY
snippet "undef_method missing", <<~'RUBY'
  class Foo
    undef_method :nope
  end
RUBY
snippet "alias_method missing", <<~'RUBY'
  class Foo
    alias_method :a, :nope
  end
RUBY
snippet "public missing", <<~'RUBY'
  class Foo
    public :nope
  end
RUBY
snippet "NameError#name/receiver", <<~'RUBY'
  begin
    self.instance_eval { undefined_thing }
  rescue NameError => e
    raise "#{e.name.inspect} #{e.receiver.inspect}"
  end
RUBY

# --- ArgumentError --------------------------------------------------------------------------

snippet "arity ruby method too few", <<~'RUBY'
  def m(a)
  end
  m
RUBY
snippet "arity ruby method too many", <<~'RUBY'
  def m(a)
  end
  m(1, 2)
RUBY
snippet "arity ruby method optional", <<~'RUBY'
  def m(a, b = 1)
  end
  m(1, 2, 3)
RUBY
snippet "arity ruby method rest", <<~'RUBY'
  def m(a, *r)
  end
  m
RUBY
snippet "arity ruby instance method", <<~'RUBY'
  class Foo
    def bar(a)
    end
  end
  Foo.new.bar
RUBY
snippet "arity ruby singleton method", <<~'RUBY'
  class Foo
    def self.bar(a)
    end
  end
  Foo.bar
RUBY
snippet "missing keyword", <<~'RUBY'
  def m(a:)
  end
  m
RUBY
snippet "missing keywords", <<~'RUBY'
  def m(a:, b:)
  end
  m
RUBY
snippet "unknown keyword", <<~'RUBY'
  def m(a: 1)
  end
  m(b: 2)
RUBY
snippet "unknown keywords", <<~'RUBY'
  def m(a: 1)
  end
  m(b: 2, c: 3)
RUBY
snippet "arity builtin", "'abc'.center\n"
snippet "arity builtin too many", "[].fetch(1, 2, 3)\n"
snippet "arity builtin module function", "Math.sqrt\n"
snippet "arity lambda", "->(x) { }.call\n"
snippet "arity lambda too many", "->() { }.call(1)\n"
snippet "arity define_method", <<~'RUBY'
  class Foo
    define_method(:dm) { |a| }
  end
  Foo.new.dm
RUBY
snippet "arity initialize", <<~'RUBY'
  class Foo
    def initialize(a)
    end
  end
  Foo.new
RUBY
snippet "arity Struct", "Struct.new(:a).new(1, 2)\n"
snippet "Integer() invalid", "Integer('x')\n"
snippet "Float() invalid", "Float('x')\n"
snippet "comparison failed", "[3, 'a'].sort\n"
snippet "comparison failed max", "[3, 'a'].max\n"
snippet "negative array size", "Array.new(-1)\n"
snippet "raise ArgumentError", "raise ArgumentError\n"

# --- TypeError (some wordings are pinned by ruby/spec, see the header) ----------------------

snippet "coerce nil into Integer", "1 + nil\n"
snippet "coerce String into Integer", "1 + 'a'\n"
snippet "coerce into Float", "1.5 * 'a'\n"
snippet "no implicit conversion into String", "'a' + 1\n"
snippet "no implicit conversion of nil into String", "'a' + nil\n"
snippet "no implicit conversion into Integer", "[1].first('x')\n"
snippet "no implicit conversion into Array", "[1] + 1\n"
snippet "Integer([])", "Integer([])\n"
snippet "superclass mismatch", <<~'RUBY'
  class Foo; end
  class Foo < String; end
RUBY
snippet "not a class", <<~'RUBY'
  Foo = 1
  class Foo; end
RUBY
snippet "wrong argument type", "Comparable.instance_method(:clamp).bind(1).call(:a, :b)\n"
snippet "can't be coerced (compare)", "1 < 'a'\n"

# --- FrozenError ----------------------------------------------------------------------------

snippet "frozen String <<", "'a'.freeze << 'b'\n"
snippet "frozen String upcase!", "'a'.freeze.upcase!\n"
snippet "frozen literal", "# frozen_string_literal: true\n'lit'.concat('x')\n"
snippet "frozen Array <<", "[1].freeze << 2\n"
snippet "frozen Array push", "[1].freeze.push(2)\n"
snippet "frozen Hash []=", "{}.freeze[:a] = 1\n"
snippet "frozen Object ivar", <<~'RUBY'
  class Foo; def set; @a = 1; end; end
  Foo.new.freeze.set
RUBY
snippet "frozen Object instance_variable_set", "Object.new.freeze.instance_variable_set(:@a, 1)\n"
snippet "frozen Symbol ivar", ":sym.instance_variable_set(:@a, 1)\n"
snippet "singleton of Integer", "1.singleton_class\n"
snippet "FrozenError#receiver", <<~'RUBY'
  begin
    'abc'.freeze << 'd'
  rescue FrozenError => e
    raise "receiver=#{e.receiver.inspect}"
  end
RUBY

# --- other builtin errors ------------------------------------------------------------------

snippet "ZeroDivisionError", "1 / 0\n"
snippet "ZeroDivisionError divmod", "1.divmod(0)\n"
snippet "KeyError", "{a: 1}.fetch(:b)\n"
snippet "KeyError string key", "{'a' => 1}.fetch('b')\n"
snippet "KeyError ENV", "ENV.fetch('NO_SUCH_VARIABLE_HERE')\n"
snippet "IndexError", "[1, 2].fetch(5)\n"
snippet "IndexError negative", "[1, 2].fetch(-5)\n"
snippet "StopIteration", "[].each.next\n"
snippet "RangeError", "[1].pack('C') ; 2**64.to_s(99)\n"
snippet "FloatDomainError", "(0.0 / 0.0).to_i\n"
snippet "LocalJumpError yield", <<~'RUBY'
  def m
    yield
  end
  m
RUBY
snippet "LocalJumpError proc return", <<~'RUBY'
  pr = proc { return 1 }
  def call_it(pr)
    pr.call
  end
  t = Thread.new { call_it(pr) }
  t.report_on_exception = false
  t.join
RUBY
snippet "Encoding::CompatibilityError", "'\\xff'.force_encoding('BINARY') + 'é'.encode('UTF-16LE')\n"
snippet "IOError closed stream", "r, w = IO.pipe; r.close; r.read\n"
snippet "Errno::ENOENT", "File.read('/nonexistent/for/matrix')\n"
snippet "SystemStackError-free deep recursion ok", "def d(n) = n == 0 ? raise('bottom') : d(n - 1)\nd(20)\n"
snippet "throw uncaught", "throw :nope\n"
snippet "NotImplementedError fork-free", "raise NotImplementedError, 'nope'\n"
snippet "RuntimeError string", "raise 'boom'\n"
snippet "RuntimeError fail", "fail 'boom'\n"
snippet "raise class with message", "raise IOError, 'io boom'\n"
snippet "raise instance", "raise TypeError.new('typed')\n"
snippet "raise custom", <<~'RUBY'
  class MyError < StandardError
    def initialize(msg = "my default")
      super
    end
  end
  raise MyError
RUBY
snippet "raise custom message override", <<~'RUBY'
  class MyError < StandardError
    def message; "overridden"; end
  end
  raise MyError, "orig"
RUBY
snippet "raise with backtrace", "raise ArgumentError, 'bt', ['x.rb:1', 'y.rb:2']\n"
snippet "re-raise keeps backtrace", <<~'RUBY'
  def inner
    raise "first"
  end
  e = (inner rescue $!)
  def outer(e)
    raise e
  end
  outer(e)
RUBY

# --- backtrace labels -------------------------------------------------------------------------

snippet "label Integer#times block", "3.times { |i| raise 'x' if i == 2 }\n"
snippet "label nested blocks", <<~'RUBY'
  [1].each do
    [2].each do
      raise 'deep'
    end
  end
RUBY
snippet "label block in method", <<~'RUBY'
  class Foo
    def bar
      [1].map { raise 'in block' }
    end
  end
  Foo.new.bar
RUBY
snippet "label class body", <<~'RUBY'
  class Foo
    raise 'cls'
  end
RUBY
snippet "label module body", <<~'RUBY'
  module Mod
    raise 'mod'
  end
RUBY
snippet "label singleton class body", <<~'RUBY'
  class Foo
    class << self
      raise 'sing'
    end
  end
RUBY
snippet "label nested module class", <<~'RUBY'
  module A
    class B
      raise 'nested'
    end
  end
RUBY
snippet "label singleton method", <<~'RUBY'
  class Foo
    def self.bar
      raise 'smeth'
    end
  end
  Foo.bar
RUBY
snippet "label module method", <<~'RUBY'
  module Mod
    def self.bar
      raise 'mmeth'
    end
  end
  Mod.bar
RUBY
snippet "label module_function", <<~'RUBY'
  module Mod
    module_function
    def mf
      raise 'mf'
    end
  end
  Mod.mf
RUBY
snippet "label included module method", <<~'RUBY'
  module Mod
    def im
      raise 'im'
    end
  end
  class Foo; include Mod; end
  Foo.new.im
RUBY
snippet "label object singleton method", <<~'RUBY'
  o = Object.new
  def o.sm
    raise 'osm'
  end
  o.sm
RUBY
snippet "label define_method", <<~'RUBY'
  class Foo
    define_method(:dm) do
      raise 'dm'
    end
  end
  Foo.new.dm
RUBY
snippet "label instance_eval", "Object.new.instance_eval { raise 'ie' }\n"
snippet "label class_eval", "String.class_eval { raise 'ce' }\n"
snippet "label Proc#call", "pr = proc { raise 'pc' }\npr.call\n"
snippet "label lambda", "l = lambda { raise 'lam' }\nl.()\n"
snippet "label Method#call", <<~'RUBY'
  def mc
    raise 'mc'
  end
  method(:mc).call
RUBY
snippet "label send", <<~'RUBY'
  def sn
    raise 'sn'
  end
  send(:sn)
RUBY
snippet "label Kernel#loop", "loop { raise 'lp' }\n"
snippet "label tap / then", "1.tap { raise 'tp' }\n"
snippet "label each_with_index", "[1].each_with_index { raise 'ewi' }\n"
snippet "label Hash#each", "{a: 1}.each { raise 'he' }\n"
snippet "label Array#map!", "[1].map! { raise 'mb' }\n"
snippet "label Enumerable#inject", "[1, 2].inject { raise 'inj' }\n"
snippet "label Comparable via <=>", <<~'RUBY'
  class V
    include Comparable
    def <=>(o)
      raise 'cmp'
    end
  end
  V.new < V.new
RUBY
snippet "label to_s via interpolation", <<~'RUBY'
  class T
    def to_s
      raise 'ts'
    end
  end
  "#{T.new}"
RUBY
snippet "label initialize", <<~'RUBY'
  class Foo
    def initialize
      raise 'init'
    end
  end
  Foo.new
RUBY
snippet "label method_missing", <<~'RUBY'
  class Ghost
    def method_missing(name, *)
      raise "mm #{name}"
    end
  end
  Ghost.new.whatever
RUBY
snippet "label rescue retry ensure", <<~'RUBY'
  n = 0
  begin
    n += 1
    raise 'retry' if n < 3
    raise 'done'
  rescue ArgumentError
    retry
  ensure
    n
  end
RUBY
snippet "label eval", "eval('raise \"ev\"')\n"
snippet "label eval with file", "eval(\"\\n\\nraise 'evf'\", binding, 'virtual.rb', 10)\n"
snippet "label instance_exec", "1.instance_exec { raise 'ix' }\n"
snippet "label require", <<~'RUBY'
  path = File.join(File.dirname(__FILE__), "req_#{rand(1 << 30)}.rb")
  File.write(path, "\n\nraise 'in required file'\n")
  begin
    require path
  ensure
    File.delete(path)
  end
RUBY
snippet "label multi-line call", <<~'RUBY'
  def two(a, b)
  end
  two(1,
      nope_multi)
RUBY
snippet "label block-pass Symbol#to_proc", "[1].each(&:nope)\n"
snippet "label Struct method", "S = Struct.new(:a) do\n  def boom\n    raise 'st'\n  end\nend\nS.new(1).boom\n"
snippet "label Kernel#Integer frame", "Integer(nil)\n"
snippet "label Array#each_slice", "[1, 2].each_slice(1) { raise 'es' }\n"

# --- hot code: a method, a block and a loop that the runtime has compiled -----------------

snippet "hot method line", <<~'RUBY', warm: true
  def hot(i)
    x = i + 1
    raise "hot #{i}" if i == 400
    x
  end
  401.times { |i| hot(i) }
RUBY
snippet "hot method caller line", <<~'RUBY', warm: true
  def leaf(i)
    raise "leaf" if i == 400
    i
  end
  def mid(i)
    y = 1
    leaf(i) + y
  end
  401.times { |i| mid(i) }
RUBY
snippet "hot block line", <<~'RUBY', warm: true
  def each_twice
    yield 1
    yield 2
  end
  401.times do |i|
    each_twice do |k|
      z = k
      raise "blk" if i == 400 && k == 2
    end
  end
RUBY
snippet "hot while loop", <<~'RUBY'
  def spin
    i = 0
    while true
      i += 1
      raise "spun" if i == 100_000
    end
  end
  spin
RUBY
snippet "hot while loop at top level", <<~'RUBY'
  j = 0
  while j < 1_000_000
    j += 1
    [j].fetch(5) if j == 200_000
  end
RUBY
snippet "hot until loop in block", <<~'RUBY'
  [1].each do
    k = 0
    until k > 1_000_000
      k += 1
      nil.nope if k == 150_000
    end
  end
RUBY
snippet "Thread#raise into hot loop", <<~'RUBY'
  t = Thread.new do
    i = 0
    while true
      i += 1
    end
  end
  sleep 0.3
  t.report_on_exception = false
  t.raise("interrupted")
  t.join
RUBY
snippet "Thread#raise into hot loop in method", <<~'RUBY'
  def busy
    n = 0
    until n < 0
      n += 1
    end
  end
  t = Thread.new { busy }
  t.report_on_exception = false
  sleep 0.3
  t.raise(IOError, "stop")
  t.join
RUBY

# --- full_message / detailed_message ---------------------------------------------------------

snippet "full_message of NoMethodError", <<~'RUBY'
  begin
    nil.nope
  rescue => e
    raise e.full_message(highlight: false, order: :top).lines.first(1).join
  end
RUBY
snippet "full_message with cause", <<~'RUBY'
  begin
    begin
      raise 'inner cause'
    rescue
      raise IOError, 'outer'
    end
  rescue => e
    raise e.full_message(highlight: false, order: :top).lines.grep_v(/error-message-matrix|tmpdir\.rb/).join.gsub(/^.*\//, '')
  end
RUBY
snippet "detailed_message override", <<~'RUBY'
  class DetErr < StandardError
    def detailed_message(highlight: false, **)
      "detailed(#{super})"
    end
  end
  begin
    raise DetErr, 'base'
  rescue => e
    raise e.full_message(highlight: false).lines.first.sub(/^.*\//, '')
  end
RUBY
snippet "message multi-line full_message", <<~'RUBY'
  begin
    raise "line one\nline two"
  rescue => e
    raise e.full_message(highlight: false).lines.grep_v(/error-message-matrix|tmpdir\.rb/).join.sub(/^.*\//, '')
  end
RUBY

# --- runner ---------------------------------------------------------------------------------

def normalize(text, dir)
  text.to_s.gsub(dir + "/", "").gsub(dir, "").gsub(/0x\h+/, "0xX")
end

def top_level_methods
  Object.private_instance_methods(false) + Object.public_instance_methods(false)
end

def run_cases(dir)
  CASES.each_with_index do |(label, code, _warm), i|
    file = File.join(dir, format("c%03d.rb", i))
    File.write(file, code)
    puts "== #{label}"
    constants, methods = Object.constants, top_level_methods
    begin
      load file
      puts "  (no exception)"
    rescue Exception => e
      puts "  #{e.class}: #{normalize(e.message, dir).inspect}"
      bt = e.backtrace || []
      # the snippet's frames and what it called: everything up to its outermost frame
      last = bt.rindex { |l| l.start_with?(dir) || !l.include?("/") }
      bt[0..last].each { |l| puts "    #{normalize(l, dir)}" } if last
    ensure
      # every snippet starts from a clean top level: no constant or method of an earlier one
      (Object.constants - constants).each { |c| Object.send(:remove_const, c) }
      (top_level_methods - methods).each { |m| Object.send(:remove_method, m) rescue nil }
    end
  end
end

REPORTS = {
  "report RuntimeError" => "def m\n  raise 'top level boom'\nend\nm\n",
  "report NoMethodError" => "x = nil\nx.upcase\n",
  "report NameError did_you_mean" => "value = 1\nvalu\n",
  "report ArgumentError arity" => "def m(a)\nend\nm\n",
  "report empty message" => "raise RuntimeError, ''\n",
  "report multi-line message" => "raise \"first\\nsecond\"\n",
  "report cause chain" => "begin\n  raise 'root'\nrescue\n  raise ArgumentError, 'wrapped'\nend\n",
  "report custom class" => "class Oops < StandardError; end\nraise Oops, 'custom'\n",
  "report anonymous class" => "raise Class.new(StandardError), 'anon'\n",
  "report detailed_message" => "class D < StandardError\n  def detailed_message(**) = 'DETAILED'\nend\nraise D, 'plain'\n",
  "report SystemExit silent" => "exit 3\n",
  "report exit! silent" => "abort 'aborted message'\n",
  "report frozen" => "'a'.freeze << 'b'\n",
  "report block in method" => "def each_one\n  yield\nend\neach_one do\n  1 / 0\nend\n",
  "report deep backtrace" => "def r(n)\n  n == 0 ? raise('deep') : r(n - 1)\nend\nr(3)\n",
}

def child_ruby
  return ENV["MATRIX_RUBY"].split if ENV["MATRIX_RUBY"]
  if RUBY_ENGINE == "ironruby"
    [File.expand_path("../ir.sh", __dir__)]
  else
    [RbConfig.ruby]
  end
end

def run_reports(dir)
  REPORTS.each_with_index do |(label, code), i|
    file = File.join(dir, format("r%03d.rb", i))
    File.write(file, code)
    out = IO.popen([*child_ruby, file, err: [:child, :out]], &:read)
    puts "== #{label} (exit #{$?.exitstatus})"
    out.each_line { |l| puts "  #{normalize(l.chomp, dir)}" }
  end
end

if ARGV[0] == "--cases"
  dir = ARGV[1]
  run_cases(dir)
  exit
end

$stdout.sync = true
Dir.mktmpdir("errmatrix") do |dir|
  puts "### in-process"
  run_cases(dir)

  puts "### compiled"
  compiled = RUBY_ENGINE == "ironruby" ? ["-X:NoAdaptiveCompilation"] : []
  out = IO.popen([*child_ruby, *compiled, __FILE__, "--cases", dir, err: [:child, :out]], &:read)
  print out

  puts "### report"
  run_reports(dir)
end
