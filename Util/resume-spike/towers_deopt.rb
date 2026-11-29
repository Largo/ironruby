# Towers' push_disk with deopts forced after its effect (`disk.next = top'), checked against CRuby.
class TowersDisk
  attr_accessor :next
  attr_reader   :size
  def initialize(size)
    @size = size
    @next = nil
  end
end

# a disk whose `next=' counts its calls: a resume must not run statement 2 twice
class CountingDisk < TowersDisk
  @@sets = 0
  def self.sets; @@sets; end
  def next=(v); @@sets += 1; super; end
end

class Piles < Array
  def []=(i, v)
    $log << "Piles#[]=(#{i}) from #{caller(1, 1)[0].sub(/^.*\//, "")}"
    super
  end
end

class T
  def initialize; @piles = Array.new(3); end
  attr_accessor :piles

  def push_disk(disk, pile)
    top = @piles[pile]
    if top && disk.size >= top.size
      raise 'Cannot put a big disk on a smaller one'
    end

    disk.next = top
    @piles[pile] = disk
  end

  def pop_disk_from(pile)
    top = @piles[pile]
    raise 'Attempting to remove a disk from an empty pile' unless top

    @piles[pile] = top.next
    top.next = nil
    top
  end
end

$stdout.sync = true
$log = []
t = T.new
# warm up: the JIT specializes push_disk on TowersDisk, Integer sizes, a plain Array of piles
20000.times do |k|
  t.piles = Array.new(3)
  3.downto(0) { |s| t.push_disk(TowersDisk.new(s), k % 3) }
  4.times { t.pop_disk_from(k % 3) }
end

def show(label, t)
  p [label, t.piles.map { |d| d && [d.class, d.size, d.next && d.next.size] }, $log]
  $log.clear
end

# 1. deopt in statement 3 (`@piles[pile] = disk' on an Array subclass with its own []=) after statement 2's effect
t.piles = Piles.new(3)
t.push_disk(CountingDisk.new(5), 1)
t.push_disk(CountingDisk.new(4), 1)
show(:subclass, t)
p [:sets, CountingDisk.sets]

# 2. deopt in statement 1: a Float size where an Integer was speculated (before any effect)
t.piles = Array.new(3)
t.push_disk(TowersDisk.new(3), 0)
t.push_disk(TowersDisk.new(2.5), 0)
show(:float, t)

# 3. a Bignum size: statement 1 again
t.push_disk(TowersDisk.new(-(2**70)), 0)
show(:bignum, t)

# 4. frozen piles: statement 3 raises FrozenError in the resumed (generic) code, after statement 2's write
t.piles = Array.new(3)
t.push_disk(TowersDisk.new(9), 2)
t.piles.freeze
d = CountingDisk.new(1)
before = CountingDisk.sets
begin
  t.push_disk(d, 2)
rescue => e
  p [:frozen, e.class, d.next && d.next.size, CountingDisk.sets - before]
  puts e.backtrace.first(3).map { |l| l.sub(/^.*\//, '') }
end

# 4b. frozen piles with a plain disk: statement 2 typed, statement 3 deopts after it (resumes at statement 3)
t.piles = Array.new(3)
t.push_disk(TowersDisk.new(9), 2)
t.piles.freeze
d = TowersDisk.new(1)
begin
  t.push_disk(d, 2)
rescue => e
  p [:frozen_plain, e.class, d.next && d.next.size]
  puts e.backtrace.first(2).map { |l| l.sub(/^.*\//, '') }
end

# 5. a method redefined between the effect and the store: next= redefined mid-loop by a disk's own writer
class RedefDisk < TowersDisk
  def next=(v)
    super
    Array.prepend(Module.new { def []=(i, v); $log << "redefined []=(#{i})"; super; end }) unless $redefined
    $redefined = true
  end
end
t.piles = Array.new(3)
t.push_disk(TowersDisk.new(7), 0)
t.push_disk(RedefDisk.new(6), 0)
t.push_disk(TowersDisk.new(5), 0)
show(:redefined, t)

# 6. the raise in statement 1, from a resumed call: `caller' and backtrace of the method
t2 = T.new
t2.push_disk(TowersDisk.new(1), 0)
begin
  t2.push_disk(TowersDisk.new(3), 0)
rescue => e
  p [:raise, e.message]
  puts e.backtrace.first(2).map { |l| l.sub(/^.*\//, '') }
end
