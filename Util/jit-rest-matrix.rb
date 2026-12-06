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
# After optional parameters with literal defaults too (`def m(a, b = 1, *r)'): left out, the entry fills in the default
# and the rest is empty; a default that is not a literal keeps the method out (its per-count bodies), as do keywords.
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
  def store_lead(a, *r)
    @kept = a
    r.size
  end
  def store_rest(a, *r)
    @kept = r
    a
  end
  def ret_opt(a, val = 0, *r) = val
  def ret_opt_nil(opt = nil, val = nil, *) = val
  attr_reader :kept
  def opt1(a, b = 1, *r) = [a, b, r]
  def opt_sum(a, b = 10, *r) = a + b + r.size
  def opt_nil(a = nil, *r) = a.nil? ? r.size : a
  def opt_float(x = 1.5, *r) = x * 2 + r.size
  def opt_true(f = true, *r) = f ? r : r.size
  def opt2(a, b = 2, c = 3, *r) = a * 100 + b * 10 + c + r.size
  def opt_expr(a, b = a + 1, *r) = [a, b, r]
  def opt_kw(a, b = 1, *r, k: 0) = [a, b, r, k]
  def opt_big(a, b = 2, *r) = a * b * 3_000_000_000 + r.size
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
t("opt1, hot")                                     { warm { |i| o.opt1(i, i, i) }; [o.opt1(1), o.opt1(1, 2), o.opt1(1, 2, 3, 4)] }
t("opt1, too few")                                 { o.opt1 }
t("opt_sum")                                       { warm { |i| o.opt_sum(i) }; [o.opt_sum(1), o.opt_sum(1, 2), o.opt_sum(1, 2, :x, :y)] }
t("opt_sum, mixed calls hot")                      { warm { |i| i.odd? ? o.opt_sum(i, 1, 2) : o.opt_sum(i) }; o.opt_sum(5) }
t("opt_sum, Float")                                { o.opt_sum(1.5, 2) }
t("opt_nil")                                       { warm { |i| o.opt_nil }; [o.opt_nil, o.opt_nil(7), o.opt_nil(nil, 1, 2)] }
t("opt_float")                                     { warm { |i| o.opt_float }; [o.opt_float, o.opt_float(2), o.opt_float(2.5, :a)] }
t("opt_true")                                      { warm { o.opt_true }; [o.opt_true, o.opt_true(false, 1, 2), o.opt_true(nil, 1)] }
t("opt2")                                          { warm { |i| o.opt2(i) }; [o.opt2(1), o.opt2(1, 5), o.opt2(1, 5, 6), o.opt2(1, 5, 6, 7, 8)] }
t("opt_expr (not a literal)")                      { warm { |i| o.opt_expr(i) }; [o.opt_expr(1), o.opt_expr(1, 5, 6)] }
t("opt_kw (keywords)")                             { warm { |i| o.opt_kw(i) }; [o.opt_kw(1), o.opt_kw(1, 2, 3, k: 4)] }
t("opt_big: overflow after a default")             { warm { |i| o.opt_big(i) }; [o.opt_big(1), o.opt_big(2**62), o.opt_big(1, 3, :x)] }
t("opt via send and splat")                        { warm { o.send(:opt1, *[1, 2, 3]) }; [o.send(:opt1, *[1]), o.method(:opt2).call(1, *[2, 3, 4])] }
t("opt arity and parameters")                      { [o.method(:opt1).arity, o.method(:opt1).parameters] }
t("a parameter only stored")                        { warm { |i| o.store_lead(i, 1) }; [o.store_lead(:a, 1, 2), o.kept] }
t("the rest only stored")                          { warm { |i| o.store_rest(i, 1) }; [o.store_rest(:a, 1, 2), o.kept] }
t("an optional returned, the rest empty")          { warm { |i| o.ret_opt(i, i) }; [o.ret_opt(1), o.ret_opt(1, 2), o.ret_opt(1, 2, 3), o.ret_opt(1, :s)] }
t("two nil optionals and *")                       { warm { |i| o.ret_opt_nil(i, i) }; [o.ret_opt_nil, o.ret_opt_nil(1), o.ret_opt_nil(1, 2, 3)] }
t("redefined after hot")                           { warm { o.size(1) }; RS.class_eval { def size(*r) = -r.size }; o.size(1, 2) }

# A caller bound to a callee's typed body (-X:JITCalls), the callee then redefined with a rest: the rebound caller must
# not pass its argument as the rest (JitStub.BindCallee)
class RSB
  def take(x) = x + 1
  def wrap(x) = take(x)
end
rb = RSB.new
t("bound callee, before")                          { warm { |i| rb.wrap(i) }; rb.wrap(7) }
class RSB
  def take(*r) = r
end
t("bound callee redefined with a rest")            { warm { |i| rb.wrap(i); rb.take(i) }; warm { |i| rb.wrap(i) }; [rb.wrap(7), rb.take(1, 2)] }
puts "end"
