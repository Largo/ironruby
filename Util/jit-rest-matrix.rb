# Differential matrix for a rest parameter in methods the method JIT compiles (JitStub.IsTypedRest: `def m(a, *r)', the
# rest the typed body's last parameter, an object holding the call's Array). Run under CRuby and under ./ir.sh in every
# mode, and diff:
#
#   ruby Util/jit-rest-matrix.rb > /tmp/mri.txt
#   ./ir.sh Util/jit-rest-matrix.rb > /tmp/jit.txt
#   ./ir.sh -X:NoJIT -X:NoOSR Util/jit-rest-matrix.rb > /tmp/nojit.txt
#   IR_JIT_REST=0 ./ir.sh Util/jit-rest-matrix.rb > /tmp/off.txt
#   diff /tmp/mri.txt /tmp/jit.txt && diff /tmp/mri.txt /tmp/nojit.txt && diff /tmp/mri.txt /tmp/off.txt
#
# Which ones are specialized:
#   IR_JIT_VERBOSE=1 ./ir.sh Util/jit-rest-matrix.rb 2>&1 >/dev/null | grep -a 'jit\]' | grep RS
# The traps: the rest is the callee's own Array (a change to it is not the caller's, a splatted Array is copied, an Array
# subclass splatted in arrives as a plain Array); empty, one, many; the arity checks (too few arguments); a call by
# send, by Method#call, by a block's &method; self-recursion with a rest; a deopt after it is read (an Integer
# overflowing); reassigning it; keywords beside it (lowered differently, not taken); a block given to the method.

def t(label)
  print label.ljust(52), ' => '
  begin
    v = yield
    puts v.inspect
  rescue Exception => e
    puts "#{e.class}: #{e.message[0, 70]}"
  end
end

HOT = 300

def warm(n = HOT)
  i = 0
  r = nil
  while i < n
    r = yield i
    i += 1
  end
  r
end

class RS
  def all(*r) = r
  def size(*r) = r.size
  def first(*r) = r[0]
  def lead(a, *r) = [a, r.length]
  def two_lead(a, b, *r) = a + b + r.size
  def empty(*r) = r.empty?
  def sum3(*r) = r[0] + r[1] + r[2]
  def count_to(n, *r) = n * 2 + r.size
  def push_own(*r)
    r << :added
    r
  end
  def set_elem(*r)
    r[0] = :changed
    r
  end
  def reassign(a, *r)
    r = [a, a]
    r
  end
  def recurse(n, *r) = n <= 0 ? r.size : recurse(n - 1, *r, n)
  def self_call(n, *r) = n <= 0 ? r : self_call(n - 1)
  def big(a, *r) = a * 3_000_000_000 + r.size
  def nil_check(*r) = r.nil?
  def kw(a, *r, k: 1) = [a, r, k]
  def with_block(*r) = block_given? ? r.size : -1
  def frozen(*r) = r.frozen?
  def cls(*r) = r.class
  def anon(a, *) = a
  def ident(*r) = r.object_id
end

o = RS.new
shared = [1, 2, 3]

class MyArray < Array; end

t("all, hot")                                      { warm { |i| o.all(i, i) }; o.all(1, 2, 3) }
t("all, none")                                     { o.all }
t("size")                                          { warm { |i| o.size(i, i) }; [o.size, o.size(1), o.size(1, 2, 3)] }
t("first")                                         { warm { |i| o.first(i) }; [o.first, o.first(:x, :y)] }
t("lead")                                          { warm { |i| o.lead(i, i) }; [o.lead(1), o.lead(1, 2, 3)] }
t("lead, too few")                                 { o.lead }
t("two_lead")                                      { warm { |i| o.two_lead(i, 1, 2) }; [o.two_lead(1, 2), o.two_lead(1, 2, 3, 4)] }
t("two_lead, too few")                             { o.two_lead(1) }
t("two_lead, Floats")                              { o.two_lead(1.5, 2.5, :x) }
t("empty")                                         { warm { |i| o.empty(i) }; [o.empty, o.empty(nil)] }
t("sum3")                                          { warm { |i| o.sum3(i, 1, 2) }; [o.sum3(1, 2, 3), o.sum3(1.5, 2, 3)] }
t("sum3, too few elements")                        { o.sum3(1, 2) }
t("sum3, Strings")                                 { o.sum3("a", "b", "c") }
t("count_to")                                      { warm { |i| o.count_to(i) }; [o.count_to(5), o.count_to(5, 6, 7)] }
t("splatted Array copied")                         { warm { o.all(*shared) }; r = o.all(*shared); [r.equal?(shared), r] }
t("push to own")                                   { warm { o.push_own(*shared) }; [o.push_own(*shared), shared] }
t("element write to own")                          { warm { o.set_elem(*shared) }; [o.set_elem(*shared), shared] }
t("reassign")                                      { warm { |i| o.reassign(i, 1) }; o.reassign(7, 8, 9) }
t("recurse with a splat")                          { warm { o.recurse(3) }; o.recurse(4, :a) }
t("self call, the rest empty")                     { warm { o.self_call(2, 1) }; o.self_call(3, :a, :b) }
t("deopt: Integer overflow")                       { warm { |i| o.big(i) }; [o.big(5, 1), o.big(2**62, 1, 2)] }
t("nil?")                                          { warm { o.nil_check }; o.nil_check(1) }
t("keyword beside it")                             { warm { |i| o.kw(i, 1) }; [o.kw(1), o.kw(1, 2, k: 3), o.kw(1, {k: 4})] }
t("a block given")                                 { warm { o.with_block(1) }; [o.with_block(1, 2), o.with_block(1) { }] }
t("frozen?")                                       { warm { o.frozen(1) }; o.frozen(*[1].freeze) }
t("class, an Array subclass splatted")             { warm { o.cls(1) }; [o.cls(*MyArray[1, 2]), o.all(*MyArray[1, 2]).class] }
t("anonymous rest")                                { warm { |i| o.anon(i, 1) }; [o.anon(1), o.anon(1, 2, 3)] }
t("a fresh Array per call")                        { warm { o.ident(1) }; o.ident(1) != o.ident(1) }
t("send")                                          { warm { o.send(:size, 1, 2) }; o.send(:size, 1, 2, 3) }
t("Method#call")                                   { m = o.method(:lead); warm { m.call(1, 2) }; m.call(5, 6, 7) }
t("&method")                                       { [[1, 2], [3]].map(&o.method(:all)) }
t("public_send with a splat of a Hash")            { o.public_send(:all, *{a: 1}) }
t("redefined after hot")                           { warm { o.size(1) }; RS.class_eval { def size(*r) = -r.size }; o.size(1, 2) }
puts "end"
