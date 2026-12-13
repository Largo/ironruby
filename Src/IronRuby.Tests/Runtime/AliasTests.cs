/* ****************************************************************************
 *
 * Copyright (c) Microsoft Corporation. 
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
 * copy of the license can be found in the License.html file at the root of this distribution. If 
 * you cannot locate the  Apache License, Version 2.0, please send an email to 
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 *
 * ***************************************************************************/


namespace IronRuby.Tests {

    public partial class Tests {

        /// <summary>
        /// alias keyword binds lexically while alias_method binds to self.class.
        /// </summary>
        public void Scenario_MethodAliases1() {
            AssertOutput(delegate() {
                CompilerTest(@"
module M
    def y
		puts 'M::y'
    end
    
	def do_alias
		alias aliased_y y		
	end
	
	def do_alias_method
		self.class.send :alias_method, :method_aliased_y, :y
	end
end

class C
	include M
	
	def y
		puts 'C::y'
	end
end

c = C.new
c.do_alias
c.do_alias_method
c.aliased_y
c.method_aliased_y
");
            }, @"
M::y
C::y
");
        }

        public void Scenario_MethodAliases2() {
            TestOutput(@"
class C
  private
  def foo; end
  
  public
  alias bar foo 
  
  p private_instance_methods(false).sort
  p public_instance_methods(false).sort
  
  public :bar
  
  p private_instance_methods(false).sort
  p public_instance_methods(false).sort
end
", @"
[:bar, :foo]
[]
[:foo]
[:bar]
");
        }

        /// <summary>
        /// An alias of a method define_method made is the same method to Method#== and
        /// UnboundMethod#==, as an alias of a def is (Socket.pack_sockaddr_in == sockaddr_in).
        /// </summary>
        public void Scenario_MethodAliases3() {
            TestOutput(@"
class C
  define_method(:x) { |*a| a }
  alias_method :y, :x
  class << self
    define_method(:s) { 1 }
    alias_method :t, :s
  end
end
c = C.new
p c.method(:x) == c.method(:y), c.method(:x).hash == c.method(:y).hash
p C.instance_method(:x) == C.instance_method(:y), C.method(:s) == C.method(:t)
p C.new.method(:x) == C.new.method(:y)
class D; define_method(:x) { 1 }; end
p D.instance_method(:x) == C.instance_method(:x)
", @"
true
true
true
true
false
false
");
        }

        /// <summary>
        /// Module#class_eval and #module_eval (and the _exec pair) are one method to Method#==, as in
        /// MRI, though each is its own CLR method so that a backtrace names the one called.
        /// </summary>
        public void Scenario_MethodAliases4() {
            TestOutput(@"
p Module.instance_method(:class_eval) == Module.instance_method(:module_eval)
p Module.instance_method(:class_exec) == Module.instance_method(:module_exec)
p Module.instance_method(:class_eval) == Module.instance_method(:module_exec)
p Module.instance_method(:class_eval).hash == Module.instance_method(:module_eval).hash
p String.method(:class_eval) == String.method(:module_eval), String.method(:class_eval) == Array.method(:module_eval)
puts((String.class_eval { raise 'x' } rescue $!.backtrace.grep(/Module#/).map { it[/'.*'/] }))
", @"
true
true
false
true
true
false
'Module#class_eval'
");
        }

        /// <summary>
        /// An alias statement marks its own line: the method redefinition warning it gives is reported there,
        /// not at the line of the statement before it.
        /// </summary>
        public void AliasRedefinitionWarningLine1() {
            TestOutput(@"
$w = []
def Warning.warn(m, **) = $w << m.lines.first[/:(\d+: warning: .*)/, 1]
B = Class.new
B.class_eval do
  def m; end
  def n; end
  alias m n
  def o; end
end
p $w
", @"
[""8: warning: method redefined; discarding old m""]
", 0, 1);
        }

        /// <summary>
        /// A top-level alias that redefines a method warns once, though a hosted top level makes it in two
        /// modules, main's singleton class and Object (RubyOps.AliasMethod).
        /// </summary>
        public void AliasTopLevelWarnsOnce1() {
            TestOutput(@"
$w = []
def Warning.warn(m, **) = $w << m.lines.first[/:(\d+: warning: .*)/, 1]
def m; end
def n; end
alias m n
def o; end
p $w
", @"
[""6: warning: method redefined; discarding old m""]
", 0, 1);
        }

        /// <summary>
        /// Alias (unlike undef) looks up the method in Object.
        /// </summary>
        public void AliasMethodLookup1() {
            AssertOutput(delegate() {
                CompilerTest(@"
module Kernel; def m_kernel; end; end
class Object;  def m_object; end; end

module N
  def m_n
  end

  module M
    alias x m_object rescue puts '!alias m_object'
    alias x m_kernel rescue puts '!alias m_kernel'
    alias x m_n rescue puts '!alias m_n'
  end
end
");
            }, @"
!alias m_n
");
        }

        /// <summary>
        /// Alias in define_method.
        /// </summary>
        public void AliasMethodLookup3() {
            TestOutput(@"
class D
end

class E
  D.send(:define_method, :bar) {
    alias g f rescue p $!
  }
end

d = D.new
d.bar
", @"
#<NameError: undefined method 'f' for class 'E'>
");
        }

        /// <summary>
        /// "alias" uses the same lookup algorithm as method definition (see RubyScope.GetMethodDefinitionOwner).
        /// </summary>
        public void AliasInModuleEval1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class D
  def foo
    puts 'D::foo'
  end
end

class C
  def foo
    puts 'C::foo'
  end

  D.module_eval {
    alias bar foo
  }
end

D.new.bar
");
            }, @"
D::foo
");
        }

        public void MethodAliasInModuleEval1() {
            AssertOutput(delegate() {
                CompilerTest(@"
class D
  def foo
    puts 'D::foo'
  end
end

class E
  def foo
    puts 'E::foo'
  end
end

class C
  def foo
    puts 'C::foo'
  end

  D.module_eval {
    E.send :alias_method, :bar, :foo
  }
end

E.new.bar
");
            }, @"
E::foo
");
        }

        public void MethodLookup1() {
            AssertOutput(delegate() {
                CompilerTest(@"
module Kernel
  def k__; end
end

class Module
  def m__; end;
end

module MyModule  
end

puts x = ((MyModule.send(:alias_method, :x, :k__); true) rescue false)  
puts x = ((MyModule.send(:alias_method, :x, :m__); true) rescue false)

puts x = ((MyModule.send(:public, :k__); true) rescue false)  
puts x = ((MyModule.send(:public, :m__); true) rescue false)

puts x = ((MyModule.send(:method, :k__); true) rescue false)  
puts x = ((MyModule.send(:method, :m__); true) rescue false)

puts x = ((MyModule.send(:undef_method, :k__); true) rescue false)  
puts x = ((MyModule.send(:undef_method, :m__); true) rescue false)
");
            }, @"
true
false
true
false
true
true
false
false
");
        }

        public void MethodAliasExpression() {
            AssertOutput(delegate() {
                CompilerTest(@"
def b; end
p ((alias a b))
", 0, 0);
            }, "nil");
        }

        public void AliasUndefWithQuotedSymbols() {
            TestOutput(@"
class A
  def ab
  end

  def c
  end

  alias :'d' :'c'  
  
  p instance_methods(false).sort
  
  undef :""a#{'b'}"", :'c'
  
  p instance_methods(false).sort
end
", @"
[:ab, :c, :d]
[:d]
");
        }

        /// <summary>
        /// alias_method of a name a module only made private (a super forwarder) needs a method above the module to lead
        /// to: rb_alias follows the ZSUPER entry without falling back to Object, so Module.new { private :class } has no
        /// #class to alias (CRuby's TestAlias#test_undef_method_error_message_with_zsuper_method).
        /// </summary>
        public void Alias_SuperForwarderWithoutTarget1() {
            TestOutput(@"
class A; def x; :ax; end; end
class B < A; private :x; alias y x; public :y; end
p B.new.y, B.private_method_defined?(:x)
class Foo; private :inspect; alias_method :insp, :inspect; end
p Foo.private_method_defined?(:insp)
m = Module.new { private :class }
begin; m.alias_method :xyz, :class; rescue NameError => e; p e.class; end
m2 = Module.new { prepend Module.new { private :class } }
begin; m2.alias_method :xyz, :class; rescue NameError => e; p e.class; end
c = Class.new { private :class; alias_method :klass, :class }
p c.private_method_defined?(:klass)
", @"
:ax
true
true
NameError
NameError
true
");
        }

        /// <summary>
        /// An alias of a super-forwarder (`public :foo' in a subclass, `private :mm' over an included module) aliases the method the
        /// forwarder reaches, with the forwarder's visibility, as rb_alias follows a ZSUPER entry: the alias keeps that body when the
        /// method is removed or redefined later, and a lookup of the alias that the class's cache carried across the removal of foo
        /// (another name) agrees with the call.
        /// </summary>
        public void Alias_ForwarderTarget1() {
            TestOutput(@"
class A; private def foo = :a_foo; end
class B < A; public :foo; alias bar foo; end
class C < A; protected :foo; alias_method :qux, :foo; end
module M; def mm = :m; end
class F; include M; private :mm; alias mm2 mm; end
b = B.new
p [b.respond_to?(:bar), b.bar, B.instance_method(:bar).owner, B.instance_method(:bar).original_name]
p [C.protected_method_defined?(:qux), B.instance_method(:bar) == A.instance_method(:foo)]
class A; remove_method :foo; end
module M; remove_method :mm; end
p [b.respond_to?(:bar), B.method_defined?(:bar), b.bar, C.new.send(:qux), F.new.send(:mm2), (b.foo rescue $!.class)]
class A; def foo = :a_foo2; end
p [b.bar, b.foo]
", @"
[true, :a_foo, B, :foo]
[true, true]
[true, true, :a_foo, :a_foo, :m, NoMethodError]
[:a_foo, :a_foo2]
");
        }
    }
}
