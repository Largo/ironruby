# Differential matrix for instance_exec, instance_eval, class_exec and module_exec with a block: constant lookup in the
# block, `def' in the block and its definee, class variables, return/break/next, lambdas passed with & (strict arity),
# keyword arguments and ruby2_keywords, block_given? and yield in the block, frozen, BasicObject and special-constant
# receivers, one Proc run on two objects, a Method#to_proc, instance_eval of a String, nesting, a Fiber and a Thread
# started in the block. Each row runs cold (its first call) and warm (the 40th, at a call site that has seen the others).
# Run under CRuby and under ./ir.sh and diff the output - it must be identical.
#
#   ruby Util/iexec-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/iexec-matrix.rb > /tmp/ir.txt
#   ./ir.sh -X:CompilationThreshold 0 Util/iexec-matrix.rb > /tmp/compiled.txt
#   diff /tmp/mri.txt /tmp/ir.txt && diff /tmp/mri.txt /tmp/compiled.txt
#
# As built, a block of a file being loaded is compiled after 200 calls, in the background, so the warm row runs the
# interpreted block with its call sites warm; with -X:CompilationThreshold 0 every block is compiled, synchronously, at
# its first call, and both rows run the compiled one. (Util/perf/gate-matrices.rb ... --mode 'compiled=-X:CompilationThreshold 0'
# runs the third.)
$VERBOSE = nil
$step = 0
def show
  yield.inspect
rescue Exception => e
  "#{e.class}: #{e.message.sub(/0x\h+/, 'X')}"
end
# The row's block runs once (cold), then 39 times more; the last result is printed beside the first.
def t(label, &b)
  $step += 1
  cold = show(&b)
  warm = nil
  39.times { warm = show(&b) }
  print "#{$step}. ", label.ljust(50), ' => ', cold, (warm == cold ? '' : "  WARM: #{warm}"), "\n"
end

class Obj
  CONST = :obj_const
  @@cv = :obj_cv
  def initialize(a = 3) = (@a = a)
  def y1(x) = yield(x)
  def pass(*a, **k, &b) = instance_exec(*a, **k, &b)
end
CONST = :top_const
module Lex
  CONST = :lex_const
  def self.run(o) = o.instance_exec { CONST }
  def self.run_eval(o) = o.instance_eval { CONST }
  def self.run_cexec = Obj.class_exec { CONST }
end
o = Obj.new

t('ivar of the receiver') { o.instance_exec(1) { |x| @a + x } }
t('instance_exec with no arguments') { o.instance_exec { @a } }
t('self in the block') { o.instance_exec { self.class } }
t('constant: lexical, not the receiver\'s') { [Lex.run(o), Lex.run_eval(o), Lex.run_cexec] }
t('constant at top level') { o.instance_exec { CONST } }
t('class variable in the block (lexical)') { o.instance_exec { defined?(@@cv) ? :seen : :not_seen } }
class Obj
  def self.cv_in(x) = x.instance_exec { @@cv }
  def self.cv_set(x) = x.instance_exec { @@cv2 = :set_in_block }
end
t('class variable in the block, written in the class') { [Obj.cv_in(1), Obj.cv_set(nil), Obj.class_variable_get(:@@cv2)] }
t('def in instance_exec: the singleton class') {
  x = Obj.new; x.instance_exec { def ie_m = :ie }; [x.singleton_methods, Obj.method_defined?(:ie_m)]
}
t('def in instance_eval: the singleton class') {
  x = Obj.new; x.instance_eval { def iv_m = :iv }; [x.singleton_methods, x.iv_m]
}
t('def in class_exec: the class') {
  k = Class.new; k.class_exec(1) { |_| def ce_m = :ce }; [k.instance_methods(false), k.singleton_methods]
}
t('def in module_exec: the module') {
  m = Module.new; m.module_exec { def me_m = :me }; m.instance_methods(false)
}
t('def in instance_exec on a class: its singleton') {
  k = Class.new; k.instance_exec { def ke_m = :ke }; [k.singleton_methods, k.instance_methods(false)]
}
t('def in instance_exec on a frozen object') { Obj.new.freeze.instance_exec { def fz = 1 } }
t('ivar set in instance_exec on a frozen object') { Obj.new.freeze.instance_exec { @a = 9 } }
t('def in instance_exec on 1, :sym, nil') {
  [1, :sym, nil].map { |v| show { v.instance_exec { def sc = 1 } } }
}
t('instance_exec on 1, :sym, nil, 2.5') { [1.instance_exec(2) { |x| self + x }, :s.instance_exec { to_s }, nil.instance_exec { self }, 2.5.instance_exec { floor }] }
t('BasicObject receiver') {
  b = BasicObject.new; b.instance_exec(5) { |x| @v = x; @v * 2 }
}
t('BasicObject: def and constant') {
  b = BasicObject.new; b.instance_eval { def bm = 7 }; [b.bm, b.instance_exec { CONST }]
}
t('return from a proc in instance_exec (in a method)') {
  def ret_in(o) = (o.instance_exec { return :returned }; :after)
  ret_in(o)
}
t('break from the block') { o.instance_exec { break :broken } }
t('next from the block') { o.instance_exec(4) { |x| next x * 2; :never } }
t('lambda with &: strict arity, too few') { o.instance_exec(&lambda { |x, y| [x, y] }) }
t('lambda with &: right arity') { o.instance_exec(1, 2, &lambda { |x, y| [x, y, @a] }) }
t('lambda with &: return inside') { o.instance_exec(&lambda { return :lam; :no }) }
t('proc with &: loose arity') { o.instance_exec(1, 2, 3, &proc { |x, y| [x, y] }) }
t('proc with &: one array spread') { o.instance_exec([1, 2], &proc { |x, y| [x, y] }) }
t('more arguments: 0 to 5') { (0..5).map { |n| o.instance_exec(*Array.new(n) { |i| i }) { |*a| a.sum + @a } } }
t('keyword arguments') { o.instance_exec(1, k: 2) { |x, k:| [x, k, @a] } }
t('keyword arguments: optional and rest') { o.instance_exec(k: 1, z: 3) { |k: 0, **r| [k, r] } }
t('keyword missing') { o.instance_exec(1) { |x, k:| [x, k] } }
t('hash to a block without keywords') { o.instance_exec({ k: 2 }) { |h| h } }
t('keywords passed through a method') { o.pass(1, k: 2) { |x, k:| [x, k] } }
module R2K
  class << self
    ruby2_keywords def fwd(o, *a, &b) = o.instance_exec(*a, &b)
  end
end
t('ruby2_keywords forwarding') { R2K.fwd(o, 1, k: 2) { |x, k:| [x, k] } }
t('block_given? in the block (the method\'s)') {
  def bg_in(o) = o.instance_exec { block_given? }
  [bg_in(o), bg_in(o) {}]
}
t('yield in the block (the method\'s block)') {
  def yi_in(o) = o.instance_exec { yield 5 }
  yi_in(o) { |v| v + 1 }
}
t('the same Proc on two objects') {
  pr = proc { @a }; [Obj.new(1).instance_exec(&pr), Obj.new(2).instance_exec(&pr), pr.call]
}
t('a Method#to_proc') { o.instance_exec(3, &Obj.new(10).method(:y1).to_proc.curry) rescue $!.class }
t('a Method#to_proc keeps its receiver') { o.instance_exec(&Obj.new(10).method(:inspect).to_proc).sub(/0x\h+/, 'X') }
t('a Symbol#to_proc') { o.instance_exec(o, &:class) }
t('instance_eval with a String') { o.instance_eval('@a + 1') }
t('instance_eval String: def and constant') { x = Obj.new; x.instance_eval('def se = CONST'); x.se }
t('instance_eval String with file and line') { o.instance_eval('[__FILE__, __LINE__]', 'f.rb', 7) }
t('nested instance_exec') { Obj.new(1).instance_exec(Obj.new(2)) { |p| [@a, p.instance_exec { @a }, @a] } }
t('nested class_exec in instance_exec') { o.instance_exec { Obj.class_exec { self } } }
t('a Fiber started in the block') { o.instance_exec { Fiber.new { @a * 3 }.resume } }
t('a Thread started in the block') { o.instance_exec { Thread.new { [self.class, @a] }.value } }
t('class_exec with arguments') { Obj.class_exec(1, 2) { |a, b| [self, a + b] } }
t('module_exec keyword arguments') { Module.new.module_exec(k: 1) { |k:| k } }
t('instance_exec without a block') { o.instance_exec(1) }
t('class_exec without a block') { Obj.class_exec }
t('instance_exec of a block that takes a block') { o.instance_exec(1) { |x, &b| [x, b] } }
t('result of def in the block') { o.instance_exec { def rd = 1 } }
t('the block\'s binding sees outer locals') { outer = 41; o.instance_exec { outer + 1 } }
t('outer local assigned in the block') { v = 1; o.instance_exec { v = @a }; v }
t('self after the call') { o.instance_exec { 1 }; self.to_s }
t('__method__ in the block') { def mm(o) = o.instance_exec { __method__ }; mm(o) }
t('super in the block raises, naming the block\'s self') {
  def sup_in(o) = o.instance_exec { super() }
  begin; sup_in(o); rescue NoMethodError => e; [e.message.sub(/0x\h+/, 'X'), e.name, e.receiver.equal?(o)]; end
}
class SupP; def m = [:p, @tag]; end
class SupC < SupP; def initialize(t) = (@tag = t); def m(o) = o.instance_exec { super() }; end
t('super in the block runs on the block\'s self') { SupC.new(:a).m(SupC.new(:b)) }
t('super in the block, self of another class') { SupC.new(:a).m(Object.new) }
t('throw/catch across the block') { catch(:t) { o.instance_exec { throw :t, @a } } }
t('exception from the block') { o.instance_exec { raise ArgumentError, "x#{@a}" } }
t('singleton made by instance_exec def is the receiver\'s') {
  x = Obj.new; x.instance_exec { def sm1 = 1 }; x.singleton_class.instance_methods(false)
}
# (singleton_methods is [] with an empty singleton class too: ObjectSpace finds one without making it)
def singleton_class_made?(x) = ObjectSpace.each_object(Class).any? { |c| c.singleton_class? && c.attached_object.equal?(x) }
t('instance_exec does not make a singleton class') {
  x = Obj.new; x.instance_exec { 1 }; singleton_class_made?(x)
}
