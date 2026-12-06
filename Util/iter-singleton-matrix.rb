# An Array with a singleton class has the same CLR type as a plain one, so a typed body that runs `each' or
# `each_index' inline (Docs/jit-resume-deopt.md, "Iterator blocks inline") must not take its built-in loop for an Array
# whose own `each' is another method. The output must match CRuby's:
#
#   ruby Util/iter-singleton-matrix.rb > /tmp/cruby.txt
#   ./ir.sh Util/iter-singleton-matrix.rb > /tmp/ir.txt
#   diff /tmp/cruby.txt /tmp/ir.txt
#
# A file of its own, not rows of iter-inline-matrix.rb: once some Array has a singleton `each', no later method of the
# process runs Array#each inline, and that matrix's rows would test nothing.
class IsmSum
  def each1(a)
    s = 0
    a.each do |x|
      s += x
    end
    s
  end

  def index1(a)
    s = []
    a.each_index do |i|
      s << i
    end
    s
  end
end

k = IsmSum.new
3000.times { k.each1([1, 2, 3]); k.index1([1, 2]) }
puts "plain: #{k.each1([1, 2, 3])} #{k.index1([1, 2]).inspect}"

# defined after the bodies are hot
a = [1, 2, 3]
def a.each; yield 100; self; end
def a.each_index; yield 50; self; end
puts "singleton: #{k.each1(a)} #{k.index1(a).inspect}"
3000.times { k.each1([1, 2, 3]); k.index1([1, 2]) }
puts "singleton, hot again: #{k.each1(a)} #{k.index1(a).inspect}"

b = [1, 2, 3]
b.extend(Module.new { def each; yield 200; self; end; def each_index; yield 60; self; end })
puts "extended: #{k.each1(b)} #{k.index1(b).inspect}"

c = [1, 2, 3]
class << c
  private
  def each; yield 300; end
  def each_index; yield 70; end
end
puts "private: #{(k.each1(c) rescue $!.class)} #{(k.index1(c) rescue $!.class)}"

d = [1, 2, 3]
def d.method_missing(name, *) = name == :nothing ? 1 : super
puts "method_missing: #{k.each1(d)} #{k.index1(d).inspect}"
puts "plain again: #{k.each1([4, 5])} #{k.index1([7, 8, 9]).inspect}"
