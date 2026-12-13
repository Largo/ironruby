# JSON.parse and JSON.load, ns per call, on a small document and a large one (about 3 MB of nested
# objects and arrays), plain and with the options that change how values are made: symbolize_names,
# freeze, object_class and on_load, and JSON.load. For a change to the parser: is any shape slower?
#
#   IR_CONFIG=Release ./ir.sh Util/bench/json-parse.rb
#   ruby Util/bench/json-parse.rb
#   ... json-parse.rb small large_freeze      # only these
#   ruby Util/perf/ab.rb Util/bench/json-parse.rb "base=..." "new=..."            # two builds, taking turns
#   ruby Util/perf/ab.rb -i Util/bench/json-parse.rb "base=..." "new=..."         # instructions
#
# Every line prints a checksum of its results next to its time; it must be CRuby's, and the same
# in every trial (t raises otherwise). The checksum counts values, so it cannot see an option that was
# ignored: each line's check, run once before it is timed, raises unless the option did its work.
require 'json'
$stdout.sync = true

SMALL = '{"id":12345,"name":"Zürich","tags":["a","b","c"],"price":12.5,"ok":true,"none":null,' \
        '"nested":{"x":[1,2,3],"y":{"z":"w"}}}'

# deterministic: 3000 records of a few nested objects and arrays
LARGE = begin
  records = (0...3000).map do |i|
    {
      "id" => i, "name" => "record #{i}", "score" => i * 1.25, "active" => i.even?,
      "tags" => ["t#{i % 7}", "u#{i % 11}", "v#{i % 13}"],
      "address" => { "street" => "#{i} Main St", "city" => "City #{i % 50}", "zip" => format("%05d", i) },
      "history" => (0...8).map { |j| { "at" => i * 100 + j, "kind" => j.odd? ? "in" : "out", "amount" => j * 3.5 } },
    }
  end
  JSON.generate({ "count" => records.size, "records" => records })
end

class LoadedHash < Hash; end

def count(value)
  case value
  when Hash then value.sum { |k, v| 1 + count(v) }
  when Array then value.sum { |v| count(v) }
  else 1
  end
end

# what on_load is called for: every value, containers included, and every key
def nodes(value)
  case value
  when Hash then 1 + value.sum { |k, v| 1 + nodes(v) }
  when Array then 1 + value.sum { |v| nodes(v) }
  else 1
  end
end

def all_values(value, &block)
  yield value
  case value
  when Hash then value.each { |k, v| yield k; all_values(v, &block) }
  when Array then value.each { |v| all_values(v, &block) }
  end
end

def check(name, ok)
  raise "#{name}: the option did not do its work" unless ok
end

def cpu; File.read("/proc/thread-self/schedstat").to_i / 1e9; end
INSTR = ENV["INSTR"] && (require_relative "../perf/instructions"; Instructions.open || warn("no instruction counter (perf_event_open)"))
def t(name, n, check = nil)
  return puts(name) if ARGV == ['--list']
  return unless ARGV.empty? || ARGV.include?(name)
  check(name, check.call) if check
  best = 1e9; fewest = nil; counted = !!INSTR; sum = nil
  7.times do
    c0 = INSTR && INSTR.read; t0 = cpu; trial = yield n; d = cpu - t0; c1 = INSTR && INSTR.read
    raise "#{name}: checksum #{trial} after #{sum} in an earlier trial" if sum && trial != sum
    sum = trial
    best = d if d < best
    if c0 && c1 then c = c1 - c0; fewest = c if fewest.nil? || c < fewest else counted = false end
  end
  printf "%-16s %9.1f ns  %d%s\n", name, best * 1e9 / n, sum, counted ? format("  %.1f instr", fewest.to_f / n) : ""
end

N = (ENV["N"] || 20_000).to_i
L = [N / 4000, 1].max
on_load = ->(v) { v }
symbolized = ->(doc) { v = JSON.parse(doc, symbolize_names: true); all_values(v) { |x| return false if x.is_a?(Hash) && !x.keys.all?(Symbol) }; v.is_a?(Hash) }
frozen = ->(doc) { all_values(JSON.parse(doc, freeze: true)) { |x| return false unless x.frozen? }; true }
loaded_hash = ->(doc) { v = JSON.parse(doc, object_class: LoadedHash); all_values(v) { |x| return false if x.is_a?(Hash) && !x.instance_of?(LoadedHash) }; v.instance_of?(LoadedHash) }
on_loaded = ->(doc) { calls = 0; v = JSON.parse(doc, on_load: ->(x) { calls += 1; x }); calls == nodes(v) }
same_as_parse = ->(doc) { JSON.load(doc) == JSON.parse(doc) }
t("small", N) { |n| i = 0; s = 0; while i < n; s += JSON.parse(SMALL).size; i += 1; end; s }
t("small_symbolize", N, -> { symbolized.(SMALL) }) { |n| i = 0; s = 0; while i < n; s += JSON.parse(SMALL, symbolize_names: true).size; i += 1; end; s }
t("small_freeze", N, -> { frozen.(SMALL) }) { |n| i = 0; s = 0; while i < n; s += JSON.parse(SMALL, freeze: true).size; i += 1; end; s }
t("small_object_class", N, -> { loaded_hash.(SMALL) }) { |n| i = 0; s = 0; while i < n; s += JSON.parse(SMALL, object_class: LoadedHash).size; i += 1; end; s }
t("small_on_load", N, -> { on_loaded.(SMALL) }) { |n| i = 0; s = 0; while i < n; s += JSON.parse(SMALL, on_load: on_load).size; i += 1; end; s }
t("small_load", N, -> { same_as_parse.(SMALL) }) { |n| i = 0; s = 0; while i < n; s += JSON.load(SMALL).size; i += 1; end; s }
t("large", L) { |n| i = 0; s = 0; while i < n; s += count(JSON.parse(LARGE)); i += 1; end; s }
t("large_symbolize", L, -> { symbolized.(LARGE) }) { |n| i = 0; s = 0; while i < n; s += count(JSON.parse(LARGE, symbolize_names: true)); i += 1; end; s }
t("large_freeze", L, -> { frozen.(LARGE) }) { |n| i = 0; s = 0; while i < n; s += count(JSON.parse(LARGE, freeze: true)); i += 1; end; s }
t("large_object_class", L, -> { loaded_hash.(LARGE) }) { |n| i = 0; s = 0; while i < n; s += count(JSON.parse(LARGE, object_class: LoadedHash)); i += 1; end; s }
t("large_load", L, -> { same_as_parse.(LARGE) }) { |n| i = 0; s = 0; while i < n; s += count(JSON.load(LARGE)); i += 1; end; s }
