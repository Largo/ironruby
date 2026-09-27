# The core library, as a program sees it without requiring anything.  Util/embed-test/run.sh
# runs this in a .NET host that embeds IronRuby with Ruby.CreateEngine() and nothing else, and
# compares the output with checks.expected, which is CRuby 4.0.6's:
#
#   ruby --disable-gems Util/embed-test/checks.rb > Util/embed-test/checks.expected
#
# --disable-gems because that is what an embedding host gets: the core, not RubyGems.  Every
# check prints one line, so a missing method shows up as that line's difference and the rest
# still run.

def check(label)
  result = yield
  puts "#{label}: #{result.inspect}"
rescue Exception => e
  puts "#{label}: #{e.class}: #{e.message}"
end

# Enumerable and Array
check("Array#sum") { [1, 2, 3].sum }
check("Array#sum floats") { [0.1, 0.2, 0.3].sum }
check("Array#sum init") { [[1], [2]].sum([]) }
check("Enumerable#sum") { (1..4).each_slice(2).sum { |a, b| a * b } }
check("Enumerable#tally") { %w[a b a c a].tally }
check("Enumerable#filter_map") { (1..6).filter_map { |i| i * 10 if i.even? } }
check("Enumerable#each_cons") { (1..4).each_cons(2).to_a }
check("Enumerable#chunk_while") { [1, 2, 4, 5, 7].chunk_while { |a, b| b == a + 1 }.to_a }
check("Enumerable#compact") { [1, nil, 2].each.compact }
check("Enumerable#min(n)") { [5, 1, 4, 2].min(2) }
check("Array#intersect?") { [1, 2].intersect?([2, 3]) }
check("Array#dig") { [[1, [2, 3]]].dig(0, 1, 0) }
check("Array#take_while") { [1, 2, 5, 1].take_while { |x| x < 3 } }
check("Array#rotate") { [1, 2, 3].rotate(-1) }

# Ranges and enumerators
check("Range#first(n)") { (1..).first(3) }
check("Range#step") { (1..10).step(4).to_a }
check("Range#overlap?") { (1..5).overlap?(5..7) }
check("Range#reverse_each") { (1..3).reverse_each.to_a }
check("Range#sum") { (1..100).sum }
check("Enumerator.produce") { Enumerator.produce(1) { |x| x * 2 }.take(5) }
check("Enumerator::Lazy") { (1..).lazy.map { |x| x * 3 }.select(&:even?).first(3) }

# Hash
check("Hash#except") { { a: 1, b: 2, c: 3 }.except(:b) }
check("Hash#transform_keys") { { a: 1, b: 2 }.transform_keys(a: :x) }
check("Hash#sum") { { a: 1, b: 2 }.sum { |_, v| v } }
check("Hash#dig") { { a: { b: [10, 20] } }.dig(:a, :b, 1) }
check("Hash#filter_map") { { a: 1, b: 2 }.filter_map { |k, v| k if v > 1 } }

# Numeric
check("Integer#ceildiv") { [7.ceildiv(2), -7.ceildiv(2)] }
check("Integer.sqrt") { Integer.sqrt(10**20 + 1) }
check("Integer#digits") { 1234.digits }
check("Integer#pow(mod)") { 3.pow(200, 1000) }
check("Comparable#clamp(range)") { [15.clamp(..10), 3.clamp(5..)] }
check("Rational") { Rational(1, 3) + Rational(1, 6) }
check("Complex") { Complex(1, 2) * Complex(3, 4) }
check("Float#floor(n)") { 3.14159.floor(2) }

# String and Symbol
check("String#bytesplice") { "hello".bytesplice(0, 2, "XY") }
check("String#delete_prefix") { "ruby4.rb".delete_prefix("ruby").delete_suffix(".rb") }
check("String#byteindex") { "héllo".byteindex("l") }
check("String#each_grapheme_cluster") { "e\u0301x".each_grapheme_cluster.to_a.size }
check("String#casecmp?") { "ÄB".casecmp?("äb") }
check("String#unicode_normalize") { "e\u0301".unicode_normalize.codepoints }
check("Symbol#name") { :abc.name.frozen? }

# Pattern matching
check("case/in hash") do
  case { name: "prism", version: [1, 2] }
  in { name: String => name, version: [Integer => major, *] }
    [name, major]
  end
end
check("case/in find pattern") do
  case [1, 42, "x", :y]
  in [*, Integer => n, String => s, *]
    [n, s]
  end
end
check("NoMatchingPatternError") do
  begin
    case 5
    in String then :string
    end
  rescue NoMatchingPatternError => e
    [e.class, e.message.start_with?("5")]
  end
end
check("NoMatchingPatternKeyError") do
  begin
    { a: 1 } => { b: }
  rescue NoMatchingPatternKeyError => e
    [e.class.superclass, e.key, e.matchee]
  end
end
check("in predicate") { [1, "a"] in [Integer, String] }
check("deconstruct_keys") { Struct.new(:x, :y).new(1, 2) => { x:, y: }; x + y }

# Data, Struct, Set, Pathname
check("Data.define") do
  point = Data.define(:x, :y) do
    def norm2 = x * x + y * y
  end
  pt = point.new(x: 3, y: 4)
  [pt.norm2, pt.with(y: 0).to_h, pt.frozen?]
end
check("Data pattern") do
  coord = Data.define(:lat, :lng)
  case coord.new(lat: 1, lng: 2)
  in { lat: Integer => lat } then lat
  end
end
check("Struct keyword_init") { Struct.new(:a, :b, keyword_init: true).new(a: 1, b: 2).to_a }
check("Set") { s = Set[3, 1, 2]; [s.include?(2), (s | Set[4]).size, s.sort] }
check("Set#divide") { Set[1, 3, 4, 6, 9, 10, 11].divide { |i, j| (i - j).abs == 1 }.map(&:to_a).sort }
check("require set") { require "set" }
check("Pathname") { Pathname("/usr/lib").join("ruby").basename.to_s }

# Kernel, Object, Module
check("Kernel#then") { 5.then { |x| x + 1 } }
check("Object#itself") { [1, 1, 2].group_by(&:itself) }
check("Kernel#frozen literals") { "abc".frozen? }
check("Module#const_source_location") { Module.new.respond_to?(:const_source_location) }
check("Method#owner") { [].method(:sum).owner }
check("Proc#curry") { ->(a, b, c) { a + b + c }.curry[1][2][3] }
check("Kernel#Integer exception:") { Integer("zz", exception: false) }
check("Kernel#pp") { pp({ a: 1 }) }

# Syntax the core library's own files are written in
check("endless def") { def twice(x) = x * 2; twice(21) }
check("it") { [1, 2].map { it * 10 } }
check("hash shorthand") { x = 1; y = 2; { x:, y: } }
check("anonymous args") { def fwd(*, **, &) = inner(*, **, &); def inner(*a, **k) = [a, k]; fwd(1, z: 2) }

# Threads and fibers
check("Queue") { q = Queue.new; Thread.new { q << 42 }.join; q.pop }
check("Thread#value") { Thread.new { 6 * 7 }.value }
check("Fiber") { f = Fiber.new { Fiber.yield 1; 2 }; [f.resume, f.resume] }
check("Mutex#synchronize") { Mutex.new.synchronize { :locked } }

# What an embedding host has and has not: the core, not RubyGems
check("RubyGems") { defined?(Gem) }
check("did_you_mean") { defined?(DidYouMean) }
check("provided features") { %w[set.rb enumerator.so thread.rb].map { |f| $LOADED_FEATURES.include?(f) } }
