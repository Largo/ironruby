# `a != b' beside `a == b' for receivers whose `==' is not BasicObject's (gap 10): what the second dispatch through
# BasicObject#!= costs. Same driver and output as iexec-shapes.rb; run the arms with -X:NoJIT for the generic body.
INSTR = ENV['INSTR'] && (require_relative '../perf/instructions'; Instructions.open || warn('no instruction counter (perf_event_open)'))
def cpu
  File.read("/proc/thread-self/schedstat").to_i / 1e9
rescue SystemCallError
  Process.clock_gettime(Process::CLOCK_MONOTONIC)
end
def t(name, n = 2_000_000)
  return puts(name) if ARGV == ['--list']
  return unless ARGV.empty? || ARGV.include?(name)
  n = ENV['N'].to_i if ENV['N']
  best = 1e9; r = nil; fewest = nil; counted = !!INSTR
  5.times do
    c0 = INSTR && INSTR.read
    t0 = cpu
    r = yield n
    d = cpu - t0
    c1 = INSTR && INSTR.read
    best = d if d < best
    if c0 && c1
      fewest = c1 - c0 if fewest.nil? || c1 - c0 < fewest
    else
      counted = false
    end
  end
  printf "%-14s %8.1f ns %s%s\n", name, best * 1e9 / n, r, counted ? format('  %.1f instr', fewest.to_f / n) : ''
end
class Pt
  attr_reader :x
  def initialize(x) = (@x = x)
  def ==(o) = o.is_a?(Pt) && o.x == x
end
St = Struct.new(:a)
SY = [:a, :b]; FL = [1.5, 2.5]; AR = [[1], [2]]; PT = [Pt.new(1), Pt.new(2)]; SS = [St.new(1), St.new(2)]; HS = [{ a: 1 }, { a: 2 }]
{ "sym" => "SY", "float" => "FL", "ary" => "AR", "user" => "PT", "struct" => "SS", "hash" => "HS" }.each do |name, c|
  eval "def run_eq_#{name}(n) = (i = 0; c = 0; while i < n; c += 1 if #{c}[i & 1] == #{c}[0]; i += 1; end; c)"
  eval "def run_ne_#{name}(n) = (i = 0; c = 0; while i < n; c += 1 if #{c}[i & 1] != #{c}[0]; i += 1; end; c)"
  t("eq_#{name}") { |n| send(:"run_eq_#{name}", n) }
  t("ne_#{name}") { |n| send(:"run_ne_#{name}", n) }
end
