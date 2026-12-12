# Differential checks for JSON.parse's on_load and what is made of each value around it, against the json gem
# (2.18.3, CRuby 4.0.10): the order in which on_load sees the values of a document (a key before its value, a
# container after its contents), what it sees with symbolize_names, freeze, decimal_class, object_class,
# array_class and create_additions (ParserOptions.prepare's procs, which run first), through JSON.parse,
# JSON.load, unsafe_load, JSON::Parser, Parser.parse, ParserConfig and Coder; and JSON.load's
# create_additions deprecation warning, JSON.restore's and the default-option accessors', with where they
# are attributed. The output must be CRuby's:
#
#   ruby Util/json-onload-matrix.rb > /tmp/cruby.txt
#   IR_CONFIG=Release ./ir.sh Util/json-onload-matrix.rb > /tmp/ir.txt && diff /tmp/cruby.txt /tmp/ir.txt
#   ... -X:CompilationThreshold 0 / -X:CompilationThreshold 2147483647 as well
#
# Left out: on_load given an Integer, a Symbol or a Method - the gem's parser hands it to rb_proc_call, and
# CRuby 4.0.10 crashes (IronRuby raises a TypeError) - and include JSON; restore(...), a NameError inside the
# gem (its instance load calls _load_default_options on self).
$stdout.sync = true
require 'json'
require 'json/add/core'
require 'stringio'
$log = []
def rec
  ->(v) { $log << "#{v.inspect}:#{v.class}#{v.frozen? ? ':F' : ''}"; v }
end
def run(label, &b)
  $log = []
  r = begin; b.call.inspect; rescue Exception => e; "#{e.class}: #{e.message}"; end
  puts "#{label}\n  calls: #{$log.join(' | ')}\n  => #{r}"
end
class MyHash < Hash; def []=(k, v); super(k.to_s.upcase, v); end; end
class MyArr < Array; end
DOC = '{"a":[1,{"b":2.5}],"c":"s","d":null,"e":true}'
run('plain') { JSON.parse(DOC, on_load: rec) }
run('scalars') { [JSON.parse('1', on_load: rec), JSON.parse('"s"', on_load: rec), JSON.parse('[]', on_load: rec), JSON.parse('{}', on_load: rec)] }
run('transform') { JSON.parse(DOC, on_load: ->(v) { $log << v.inspect; v.is_a?(Integer) ? v + 1 : v.is_a?(Array) ? v.reverse : v }) }
run('hash replace') { JSON.parse('{"a":{"b":1}}', on_load: ->(v) { $log << v.inspect; v.is_a?(Hash) ? v.to_a : v }) }
run('symbolize') { JSON.parse(DOC, on_load: rec, symbolize_names: true) }
run('freeze') { JSON.parse(DOC, on_load: rec, freeze: true) }
run('freeze transform') { r = JSON.parse('{"a":[1]}', on_load: ->(v) { $log << "#{v.inspect}#{v.frozen?}"; v.is_a?(Array) ? v + [2] : v }, freeze: true); [r, r.frozen?, r['a'].frozen?] }
run('decimal') { JSON.parse('[1.5, 2]', on_load: rec, decimal_class: Rational) }
run('object_class') { JSON.parse(DOC, on_load: rec, object_class: MyHash) }
run('array_class') { JSON.parse(DOC, on_load: rec, array_class: MyArr) }
run('both classes') { JSON.parse(DOC, on_load: rec, object_class: MyHash, array_class: MyArr) }
run('object_class only') { JSON.parse(DOC, object_class: MyHash, array_class: MyArr) }
run('object_class freeze') { r = JSON.parse('{"a":[1]}', object_class: MyHash, freeze: true); [r, r.frozen?, r['A'].frozen?] }
run('create_additions') { JSON.parse('{"x":{"json_class":"Range","a":[1,2,false]}}', on_load: rec, create_additions: true) }
run('create_additions+object_class') { JSON.parse('{"x":{"json_class":"Range","a":[1,2,false]}}', on_load: rec, create_additions: true, object_class: MyHash) }
run('create_additions false') { JSON.parse('{"json_class":"Range","a":[1,2,false]}', on_load: rec, create_additions: false) }
run('create_additions nil') { JSON.parse('{"json_class":"Range","a":[1,2,false]}', create_additions: nil) }
run('match_string') { JSON.parse('["2020-01-01"]', create_additions: true, match_string: { /\A\d{4}/ => Date }) rescue $! }
run('dup keys') { JSON.parse('{"a":1,"a":2}', on_load: rec, allow_duplicate_key: true) }
run('load proc') { JSON.load(DOC, rec) }
run('load proc opts') { JSON.load(DOC, rec, symbolize_names: true) }
run('load lambda result') { JSON.load('[1,[2]]', ->(v) { $log << v.inspect; v.is_a?(Integer) ? v * 10 : v }) }
run('load symbol proc') { JSON.load('[1]', :to_s) }
run('unsafe_load proc') { JSON.unsafe_load('{"json_class":"Range","a":[1,2,false]}', rec) }
run('load create_additions') { JSON.load('{"json_class":"Range","a":[1,2,false]}', nil, create_additions: true) }
run('Parser.new') { JSON::Parser.new(DOC, on_load: rec).parse }
run('Parser.new object_class') { JSON::Parser.new(DOC, on_load: rec, object_class: MyHash).parse }
run('Parser.parse') { JSON::Parser.parse('[1]', on_load: rec) }
run('ParserConfig') { JSON::Ext::ParserConfig.new(on_load: rec).parse('[1,{"a":2}]') }
run('on_load nil') { JSON.parse('[1]', on_load: nil) }
run('on_load false') { JSON.parse('[1]', on_load: false) }
run('on_load raises') { JSON.parse('[1,2]', on_load: ->(v) { $log << v.inspect; raise 'x' if v == 2; v }) }
run('on_load error later') { JSON.parse('[1,2,', on_load: rec) }
run('nan') { JSON.parse('[NaN]', on_load: rec, allow_nan: true) }
run('big') { JSON.parse('[12345678901234567890, -1.0e400]', on_load: rec) rescue $! }
run('generic') { require 'json/generic_object'; JSON.parse('{"a":{"b":1}}', on_load: rec, object_class: JSON::GenericObject) }
run('coder') { JSON::Coder.new(on_load: rec).load('[1]') }

# JSON.load's create_additions (nil by default) and the deprecated accessors: the warnings, their category and the
# line they name (the file name left out)
def Warning.warn(message, category: nil)
  puts "  warning #{category.inspect} #{message.sub(/\A[^:]*:(\d+): /, 'line \\1: ')}"
end
Warning[:deprecated] = true
D = '{"a":{"json_class":"Range","a":[1,2,false]},"b":{"json_class":"Range","a":[3,4,true]}}'
def load_it(d) = JSON.load(d)
run('load additions') { JSON.load(D) }
run('load additions in a method') { load_it(D) }
run('load additions in a block') { [1].map { JSON.load(D) }[0] }
run('restore') { JSON.restore(D, nil, {}) }
run('parse create_additions nil') { JSON.parse(D, create_additions: nil) }
run('parse create_additions true') { JSON.parse(D, create_additions: true) }
run('unsafe_load') { JSON.unsafe_load(D) }
run('load create_additions false') { JSON.load(D, nil, create_additions: false) }
run('load unknown class') { JSON.load('{"json_class":"NoSuchThing"}') }
run('load match_string') { JSON.load('["2020-01-02"]', nil, match_string: { /\A\d{4}-\d\d-\d\d\z/ => Date }) }
run('load_default_options') { JSON.load_default_options }
run('unsafe_load_default_options') { JSON.unsafe_load_default_options.keys }
run('load blank') { [JSON.load(nil), JSON.load('')] }
run('load blank not allowed') { JSON.load(nil, nil, allow_blank: false) }
run('load IO and read') { [JSON.load(StringIO.new('[1]')), JSON.load(Struct.new(:read).new('[2]'))] }
run('load options as proc') { JSON.load('[1]', symbolize_names: true) }
run('restore private instance') { [JSON.respond_to?(:restore), JSON.private_instance_methods.include?(:restore)] }
Warning[:deprecated] = false
run('deprecated off') { JSON.load(D) }
