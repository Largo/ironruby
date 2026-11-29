# A TracePoint enabled by Ruby code the resumed part of a typed body calls: the rest of the method is traced.
$stdout.sync = true
class D
  attr_accessor :next
  attr_reader :size
  def initialize(s); @size = s; end
end
class TracingDisk < D
  def next=(v)
    $tp = TracePoint.new(:line, :return) { |t| $events << [t.event, t.lineno, t.method_id] if t.path == __FILE__ }
    $tp.enable
    super
  end
end
class T
  def initialize; @piles = Array.new(3); end
  attr_accessor :piles
  def push_disk(disk, pile)
    top = @piles[pile]
    if top && disk.size >= top.size
      raise 'big'
    end

    disk.next = top
    @piles[pile] = disk
  end
end
t = T.new
30000.times { |k| t.piles = Array.new(3); t.push_disk(D.new(2), 0); t.push_disk(D.new(1), 0) }
$events = []
t.piles = Array.new(3)
t.push_disk(D.new(5), 1)
t.push_disk(TracingDisk.new(4), 1)
$tp.disable
p $events
