# Differential matrix for a Proc's frozen and shareable state, which a Proc keeps itself (Proc._stateFlags) rather than
# in the weak tables of other objects that are not IRubyObjects: freeze, dup and clone, instance variables of a frozen
# proc, lambdas, Ractor.shareable_proc and Ractor.make_shareable (outer variables shareable or not), a subclass of Proc
# (whose instances keep their frozen flag in their own instance data), and threads freezing and sharing new procs.
# Run under CRuby and under ./ir.sh and diff the output - it must be identical.
#
#   ruby Util/proc-state-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/proc-state-matrix.rb > /tmp/ir.txt
#   diff /tmp/mri.txt /tmp/ir.txt
$VERBOSE = nil
$step = 0
def t(label)
  $step += 1
  print "#{$step}. ", label.ljust(44), ' => '
  begin
    puts yield.inspect
  rescue Exception => e
    puts "#{e.class}: #{e.message}"
  end
end

pr = proc { 1 }
t('new proc frozen?') { pr.frozen? }
pr.instance_variable_set(:@a, 1)
pr.freeze
t('frozen, dup, clone') { [pr.frozen?, pr.dup.frozen?, pr.clone.frozen?] }
t('ivar of a frozen proc kept, copied') { [pr.instance_variable_get(:@a), pr.clone.instance_variable_get(:@a)] }
t('ivar set on a frozen proc') { pr.instance_variable_set(:@b, 2) }
t('frozen proc still calls') { pr.call }
lm = lambda { 2 }.freeze
t('frozen lambda') { [lm.frozen?, lm.lambda?, lm.call] }
sp = Ractor.shareable_proc { 3 }
t('shareable_proc') { [sp.frozen?, Ractor.shareable?(sp), sp.call] }
t('plain proc shareable?') { Ractor.shareable?(proc { 4 }) }
name = :x
t('shareable_proc of a symbol local') { sp2 = Ractor.shareable_proc { name }; [Ractor.shareable?(sp2), sp2.call] }
str = "str"
t('shareable_proc of a string local') { Ractor.shareable_proc { str } }
t('shareable_lambda') { sl = Ractor.shareable_lambda { 9 }; [sl.lambda?, sl.frozen?, Ractor.shareable?(sl)] }
pp2 = nil.instance_eval { proc { 5 } }
t('make_shareable of a proc') { Ractor.make_shareable(pp2); [Ractor.shareable?(pp2), pp2.frozen?] }
t('make_shareable of a proc with an outer') { Ractor.make_shareable(proc { str }) }
t('frozen? of a fresh proc, a method proc') { [proc { 7 }.frozen?, method(:p).to_proc.frozen?] }
class MyProc < Proc; end
mp = MyProc.new { 6 }
t('Proc subclass') { [mp.frozen?, mp.freeze.frozen?, mp.class, mp.dup.frozen?, mp.clone.frozen?] }
t('shareable proc in a frozen array') { Ractor.shareable?([Ractor.shareable_proc { 1 }].freeze) }
t('threads freezing and sharing procs') {
  (1..4).map { Thread.new { 300.times.count { q = proc { 1 }; q.freeze; q.frozen? && Ractor.shareable?(Ractor.shareable_proc { 2 }) } } }.map(&:value)
}
