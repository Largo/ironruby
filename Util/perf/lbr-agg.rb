# The share of each call target in LBR records (lbr.sh): lbr-agg.rb PERFMAP BRSTACK.txt [top]
# A target outside every JIT-compiled method the perf map names is native code of the runtime (a
# write barrier, an allocation or cast helper). Compiled Ruby bodies are named IR|label|... and are
# merged by label, as profile-agg.rb does.
map, file, top = ARGV[0], ARGV[1], Integer(ARGV[2] || 35)
syms = File.readlines(map).map do |l|
  addr, size, name = l.split(' ', 3)
  [addr.hex, addr.hex + size.hex, name.strip]
end.sort_by(&:first)
starts = syms.map(&:first)
name_of = lambda do |addr|
  i = (starts.bsearch_index { |s| s > addr } || starts.size) - 1
  next 'native (runtime helper, write barrier, ...)' if i < 0 || addr >= syms[i][1]
  name = syms[i][2]
  next name[/IR\|[^|]+/] if name.include?('IR|')
  name = name.sub(/\(.*/, '').sub(/^\[\w+\]\s*/, '').sub(/^.*::/, '')
  name.split(/\s/).last || name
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
