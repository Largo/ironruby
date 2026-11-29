# lbr-agg.rb PERFMAP BRSTACK.txt [top]: share of call targets in LBR records.
map, file, top = ARGV[0], ARGV[1], (ARGV[2] || 35).to_i
syms = File.readlines(map).map do |l|
  a, s, n = l.split(' ', 3)
  [a.hex, a.hex + s.hex, n.strip]
end.sort_by(&:first)
starts = syms.map(&:first)
name = lambda do |addr|
  i = starts.bsearch_index { |s| s > addr }
  i = (i || starts.size) - 1
  next 'native (runtime helper, write barrier, ...)' if i < 0 || addr >= syms[i][1]
  n = syms[i][2]
  n = n.sub(/\(.*/, '')
  n = n.sub(/^\[\w+\]\s*/, '')
  n.sub(%r{^.*?::(IR\|[^|]+)\|.*}, '\1').sub(/^.*::/, '').then { |x| n.include?('IR|') ? n[/IR\|[^|]+/] : (n.split(/\s/).last || n) }
end
counts = Hash.new(0); total = 0
File.foreach(file) do |line|
  line.split.each do |e|
    from, to = e.split('/')
    next unless to&.start_with?('0x')
    counts[name.(to.hex)] += 1; total += 1
  end
end
puts "#{total} calls sampled"
counts.sort_by { |_, c| -c }.first(top).each { |n, c| printf "%6.2f%%  %s\n", 100.0 * c / total, n[0, 130] }
