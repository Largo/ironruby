# The share of each call target in LBR records (lbr.sh): lbr-agg.rb PERFMAP BRSTACK.txt [top]
# A target outside every method the perf map names is reported as unresolved: native code of the
# runtime (a write barrier, an allocation or cast helper) or a ReadyToRun method the map leaves out.
# Compiled Ruby bodies are named IR|label|... and are merged by label, as profile-agg.rb does; other
# methods keep their declaring type (Type::Method).
map, file, top = ARGV[0], ARGV[1], Integer(ARGV[2] || 35)
syms = File.readlines(map).map do |l|
  addr, size, name = l.split(' ', 3)
  [addr.hex, addr.hex + size.hex, name.strip]
end.sort_by(&:first)
starts = syms.map(&:first)
name_of = lambda do |addr|
  i = (starts.bsearch_index { |s| s > addr } || starts.size) - 1
  next 'unresolved (outside the perf map: runtime native code, ReadyToRun)' if i < 0 || addr >= syms[i][1]
  name = syms[i][2]
  next name[/IR\|[^|]+/] if name.include?('IR|')
  # `ret [Assembly] Namespace.Type::Method(args)[tier]' -> `Type::Method'
  name = name.sub(/\(.*/, '').split(/\s/).last || name
  name = name.sub(/^\[[^\]]*\]/, '')
  # the namespace before the type, not the dots inside its generic arguments (List`1[System.__Canon]::get_Count)
  type, member = name.split('::', 2)
  next name unless member
  depth = 0
  cut = 0
  type.each_char.with_index do |ch, i|
    depth += 1 if ch == '['
    depth -= 1 if ch == ']'
    cut = i + 1 if ch == '.' && depth == 0
  end
  "#{type[cut..]}::#{member}"
end
counts = Hash.new(0)
total = 0
File.foreach(file) do |line|
  line.split.each do |entry|
    _from, to = entry.split('/')
    next unless to&.start_with?('0x')
    counts[name_of.(to.hex)] += 1
    total += 1
  end
end
puts "#{total} calls sampled"
counts.sort_by { |_, c| -c }.first(top).each { |n, c| printf "%6.2f%%  %s\n", 100.0 * c / total, n[0, 130] }
