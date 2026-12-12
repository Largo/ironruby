# Differential checks for the json API around the parser and the generator, against the json gem (2.18.3, CRuby
# 4.0.10): max_nesting read as parser_config_init reads it (NUM2INT and its errors) through every entry point;
# the constants json/common.rb defines and GenericObject's autoload; JSON::Fragment, the generator's strict and
# as_json, and State#generate's IO; JSON::Coder. The output must be CRuby's (object addresses are X):
#
#   ruby Util/json-api-matrix.rb > /tmp/cruby.txt
#   IR_CONFIG=Release ./ir.sh Util/json-api-matrix.rb > /tmp/ir.txt && diff /tmp/cruby.txt /tmp/ir.txt
#
# Left out: a BINARY String that is not valid UTF-8, which the gem's generator reports as '"\xFF" from
# ASCII-8BIT to UTF-8' (String#encode's message) and IronRuby's as "source sequence is illegal/malformed utf-8";
# as_json given a Method, which crashes CRuby 4.0.10.
$stdout.sync = true
require 'json'
require 'stringio'
def t(label)
  r = yield
  puts "#{label}: #{r.inspect.gsub(/0x\h+/, 'X')}"
rescue Exception => e
  puts "#{label}: #{e.class}: #{e.message.gsub(/0x\h+/, 'X')}"
end

# max_nesting
deep = '[[[1]]]'
['x', true, 1.5, 2.9, nil, false, 0, -1, 2, 3, 2**40, 2**64, Rational(5,2), :a, Object.new.tap { def _1.to_int = 2 }, 1e20].each do |v|
  l = v.is_a?(Object) && !v.is_a?(Numeric) && !v.is_a?(String) && !v.is_a?(Symbol) && ![true,false,nil].include?(v) ? 'to_int obj' : v.inspect
  t("parse #{l}") { JSON.parse(deep, max_nesting: v) }
  t("Parser.new #{l}") { JSON::Parser.new(deep, max_nesting: v) ; :created }
  t("Parser.new.parse #{l}") { JSON::Parser.new(deep, max_nesting: v).parse }
  t("Parser.parse #{l}") { JSON::Parser.parse(deep, max_nesting: v) }
  t("parse! #{l}") { JSON.parse!(deep, max_nesting: v) }
  t("load #{l}") { JSON.load(deep, nil, max_nesting: v) }
end
[2**31, 2**31-1, -2**31, -2**31-1, -2**40, 2**63-1, 2**63, -2**63, -2**63-1, -2**64, 3e9, -3e9, 2.0**31, Float::NAN, Float::INFINITY].each do |v|
  r = (JSON.parse('[1]', max_nesting: v) rescue "#{$!.class}: #{$!.message}")
  puts "#{v.inspect} #{r.inspect}"
end

# constants (GenericObject last: it is autoloaded)
p JSON.constants.sort
%i[NaN Infinity MinusInfinity JSON_LOADED ParserOptions Coder Fragment GenericObject].each do |c|
  v = JSON.const_get(c) rescue (puts "#{c}: #{$!.class} #{$!.message}"; next)
  puts "#{c}: #{v.inspect} #{v.class} frozen=#{v.frozen?} autoload=#{JSON.autoload?(c).inspect}"
end
p JSON::Coder.instance_methods(false).sort, JSON::Coder.instance_method(:initialize).arity
p JSON::Fragment.ancestors.take(3), JSON::Fragment.instance_methods(false).sort, JSON::Fragment.members rescue p $!
p JSON::ParserOptions.singleton_methods.sort, JSON::ParserOptions.class
p JSON.private_constant_list rescue nil
p JSON.constants.include?(:PARSE_L_OPTIONS), (JSON::PARSE_L_OPTIONS rescue $!)
p JSON.autoload?(:GenericObject)
p JSON.const_defined?(:GenericObject, false)
g = JSON::GenericObject[a: 1, b: 2]
p g.class.ancestors.take(2), g.a, g[:b], JSON.autoload?(:GenericObject)
p g.to_json, JSON::GenericObject.json_creatable?
p JSON::GenericObject.load('{"x":{"y":1}}').x.y rescue p $!

# Fragment, strict, as_json, State
t('as_json int') { JSON.generate([1r], strict: true, as_json: 1) }
t('as_json sym') { JSON.generate([1r], strict: true, as_json: :to_s) }
t('as_json str') { JSON.generate([1r], strict: true, as_json: 'x') }
t('as_json false') { JSON.generate([1r], strict: true, as_json: false) }
t('as_json nil') { JSON.generate([1r], strict: true, as_json: nil) }
o = Object.new
def o.x; end
t('singleton') { JSON.generate([o], strict: true).sub(/0x\h+/, 'X') }
t('anon') { JSON.generate([Class.new.new], strict: true).sub(/0x\h+/, 'X') }
t('anon key') { JSON.generate({ Class.new.new => 1 }, strict: true).sub(/0x\h+/, 'X') }
t('nil key') { JSON.generate({ nil => 1 }, strict: true) }
t('int key') { JSON.generate({ 1 => 1 }, strict: true) }
t('keys') { JSON.generate({ 1 => 2, nil => 3, 1.5 => 4 }) }
t('sym strict') { JSON.generate([:a, { b: :c }], strict: true) }
t('bad utf8 -> 1') { JSON.generate(["\xff".b], strict: true, as_json: ->(o, k) { 1 }) }
t('bad utf8 key -> 1') { JSON.generate({ "\xff".b => 1 }, strict: true, as_json: ->(o, k) { 1 }) }
t('bad utf8 -> ok') { JSON.generate(["\xff".b], strict: true, as_json: ->(o, k) { 'ok' }) }
t('bad utf8 -> bad') { JSON.generate(["\xff".b], strict: true, as_json: ->(o, k) { "\xfe".b }) }
t('nan -> same') { JSON.generate([0.0/0], strict: true, as_json: ->(o, k) { o }) }
t('nan -> arr') { JSON.generate([0.0/0], strict: true, as_json: ->(o, k) { [1] }, indent: ' ', array_nl: "\n") }
t('nan -> nest') { JSON.generate([[0.0/0]], strict: true, max_nesting: 2, as_json: ->(o, k) { [1] }) }
t('nan -> obj') { JSON.generate([1.0/0], strict: true, as_json: ->(o, k) { Object.new }) }
t('obj -> obj') { JSON.generate([1r], strict: true, as_json: ->(o, k) { 2r }) }
t('obj -> nested') { JSON.generate([1r], strict: true, as_json: ->(o, k) { [2r] }) }
t('obj -> hash') { JSON.generate([1r], strict: true, as_json: ->(o, k) { { o.to_s => k } }) }
t('key -> obj') { JSON.generate({ 1r => 1 }, strict: true, as_json: ->(o, k) { 2r }) }
t('key -> sym') { JSON.generate({ 1r => 1 }, strict: true, as_json: ->(o, k) { :s }) }
t('strsub') { JSON.generate([Class.new(String).new('s')], strict: true).sub(/0x\h+/, 'X') }
t('strsub as') { JSON.generate([Class.new(String).new('s')], strict: true, as_json: ->(o, k) { o.to_str * 2 }) }
t('hashsub') { JSON.generate([Class.new(Hash).new], strict: true).sub(/0x\h+/, 'X') }
t('big') { JSON.generate([2**70, 1.5, true, nil], strict: true) }
t('fragment strict') { JSON.generate([JSON::Fragment.new('{ }')], strict: true) }
t('fragment sub') { JSON.generate([Class.new(JSON::Fragment).new('1')]) }
t('fragment sub strict') { JSON.generate([Class.new(JSON::Fragment).new('1')], strict: true).sub(/0x\h+/, 'X') }
t('fragment override') { f = JSON::Fragment.new('1'); def f.to_json(*) = '2'; JSON.generate([f]) }
t('state strict') { s = JSON::State.new(strict: true); [s.strict, s.strict?, s.as_json] }
t('state generate io') { io = StringIO.new; s = JSON::State.new; [s.generate([1], io).equal?(io), io.string] }
t('state generate nil io') { JSON::State.new.generate([1], nil) }
t('pretty strict') { JSON.pretty_generate([1r], strict: true, as_json: ->(o, k) { [o.to_s] }) }
t('to_json state') { [1r].to_json(JSON::State.new(strict: true)) }
t('dump strict') { JSON.dump([1r], strict: true) }

# Coder
F = JSON::Fragment
t('fragment') { F.new('[1, 2]') }
t('fragment members') { [F.members, F.new('1').json, F.new('1').to_json, F.new('1').to_json(nil, 1)] }
t('fragment to_str') { F.new(Class.new { def to_str = '"s"' }.new).json }
t('fragment int') { F.new(1) }
t('fragment nil') { F.new(nil) }
t('fragment no arg') { F.new }
t('fragment kw') { F.new(json: '1') }
t('generate') { JSON.generate({ count: 2, items: F.new('[1, 2]') }) }
t('generate top') { JSON.generate(F.new('{"a" : 1}')) }
t('pretty') { JSON.pretty_generate([F.new('[1,2]'), { 'a' => F.new('x y') }]) }
t('dump') { JSON.dump([F.new('1')]) }
t('to_json') { [F.new('1')].to_json }
t('strict') { JSON.generate([F.new('1')], strict: true) }
t('strict obj') { JSON.generate([Object.new], strict: true) }
t('strict sym') { JSON.generate([:a], strict: true) }
t('strict nan') { JSON.generate([0.0/0], strict: true) }
t('strict nan allow') { JSON.generate([0.0/0], strict: true, allow_nan: true) }
t('as_json') { JSON.generate([Object.new, :sym, 1r], strict: true, as_json: ->(o) { o.class.name }) }
t('as_json no strict') { JSON.generate([1r], as_json: ->(o) { o.class.name }) }
t('as_json bad') { JSON.generate([1r], strict: true, as_json: ->(o) { o }) }
t('as_json key') { JSON.generate({ 1r => 1 }, strict: true, as_json: ->(o, *r) { "k#{r.inspect}" }) }
t('as_json args') { JSON.generate([1r], strict: true, as_json: ->(*a) { a.inspect }) }
C = JSON::Coder
c = C.new { |o| o.to_s }
t('coder dump') { c.dump([1, Time.at(0).utc, 1r, :s, { 2r => nil }]) }
t('coder generate') { c.generate(F.new('{}')) }
t('coder load') { c.load('{"a":[1,2.5]}') }
t('coder parse') { c.parse('[1]') }
t('coder io') { io = StringIO.new; [c.dump([1], io).class, io.string] }
t('coder plain') { C.new.dump([Object.new]) }
t('coder plain sym') { C.new.dump(:a) }
t('coder opts') { C.new(symbolize_names: true, allow_trailing_comma: true).load('{"a":1,}') }
t('coder opts gen') { C.new(indent: '  ', object_nl: "\n").dump({ 'a' => 1 }) }
t('coder nan') { C.new(allow_nan: true).dump([0.0/0]) }
t('coder frozen') { [c.instance_variable_get(:@state).frozen?, c.instance_variable_get(:@parser_config).frozen?] }
t('coder ivars') { c.instance_variables }
t('coder strict') { C.new(strict: false).dump([Object.new]) }
t('coder load_file') { require 'tempfile'; f = Tempfile.new; f.write('[3]'); f.flush; c.load_file(f.path) }
t('coder dup') { h = { strict: false }; C.new(h); h }
t('coder create_add') { C.new(create_additions: true).load('{"json_class":"String","raw":[97]}') rescue $! }
t('coder not hash') { C.new(1) }
t('coder dump depth') { C.new(max_nesting: 1).dump([[1]]) }
t('coder load nest') { C.new(max_nesting: 1).load('[[1]]') }
