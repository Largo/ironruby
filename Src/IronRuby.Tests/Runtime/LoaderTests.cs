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

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Hosting.Providers;
using IronRuby.Runtime.Calls;

namespace IronRuby.Tests {
    public partial class Tests {

        public void Loader_Assemblies1() {
            string assembly;
            string type;
            string str;
            bool b;
            
            str = "a.rb";
            b = Loader.TryParseAssemblyName(str, out type, out assembly);
            Assert(b == false);

            str = "IronRuby";
            b = Loader.TryParseAssemblyName(str, out type, out assembly);
            Assert(b == false);
            
            str = @"..\foo\bar\a,b.rb";
            b = Loader.TryParseAssemblyName(str, out type, out assembly);
            Assert(b == false);
            
            str = "IronRuby.Runtime.RubyContext, IronRuby, Version=" + IronRuby.CurrentVersion.DisplayVersion + ", Culture=neutral, PublicKeyToken=31bf3856ad364e35";
            b = Loader.TryParseAssemblyName(str, out type, out assembly);
            Assert(b == true &&
                assembly == "IronRuby, Version=" + IronRuby.CurrentVersion.DisplayVersion + ", Culture=neutral, PublicKeyToken=31bf3856ad364e35" &&
                type == "IronRuby.Runtime.RubyContext"
            );

            str = "IronRuby, Version=" + IronRuby.CurrentVersion.DisplayVersion + ", Culture=neutral, PublicKeyToken=31bf3856ad364e35";
            b = Loader.TryParseAssemblyName(str, out type, out assembly);
            Assert(b == true && assembly == str && type == null);

            str = "IronRuby, Culture=neutral, PublicKeyToken=31bf3856ad364e35";
            b = Loader.TryParseAssemblyName(str, out type, out assembly);
            Assert(b == true && assembly == str && type == null);

            str = "IronRuby, Version=" + IronRuby.CurrentVersion.DisplayVersion;
            b = Loader.TryParseAssemblyName(str, out type, out assembly);
            Assert(b == true && assembly == str && type == null);
        }

        public void Require1() {
            try {
                string temp = _driver.MakeTempDir();
                Context.Loader.SetLoadPaths(new[] { temp });
                File.WriteAllText(Path.Combine(temp, "a.rb"), @"C = 123");

                AssertOutput(delegate() {
                    CompilerTest(@"
puts(require('a'))
puts C
");
                }, @"
true
123
");

                AssertOutput(delegate() {
                    CompilerTest(@"
puts(require('a.rb'))
puts C
");
                }, @"
false
123
");
            } finally {
                File.Delete("a.rb");
            }
        }

        /// <summary>
        /// A new runtime's $LOAD_PATH has no "." (MRI dropped it in 1.9.2): `require "foo"` does not find ./foo.rb.
        /// </summary>
        public void LoadPath_NoCurrentDirectory1() {
            var engine = Ruby.CreateEngine();
            Assert(!engine.GetSearchPaths().Contains("."));
        }

        public void Load1() {
            try {
                string temp = _driver.MakeTempDir();
                Context.Loader.SetLoadPaths(new[] { temp });

                File.WriteAllText(Path.Combine(temp, "a.rb"), @"C = 123");
                
                AssertOutput(delegate() {
                    CompilerTest(@"
puts(load('a.rb', true))
puts C rescue puts 'error'
");
                }, @"
true
error
");
            } finally {
                File.Delete("a.rb");
            }
        }

        public class TestLibraryInitializer1 : LibraryInitializer {
            protected override void LoadModules() {
                Context.ObjectClass.SetConstant("TEST_LIBRARY", "hello from library");
                ExtendClass(typeof(Object), 0, null, ObjectMonkeyPatch, null, null, RubyModule.EmptyArray);  
            }

            private void ObjectMonkeyPatch(RubyModule/*!*/ module) {
                Debug.Assert(module == Context.ObjectClass);

                DefineLibraryMethod(module, "object_monkey", 0x9, new[] {
                    LibraryOverload.Reflect(new Func<object, string>(MonkeyWorker)),
                });
            }

            public static string MonkeyWorker(object obj) {
                return "This is monkey!";
            }
        }

        public void LibraryLoader1() {
            Context.DefineGlobalVariable("lib_name", MutableString.CreateAscii(typeof(TestLibraryInitializer1).AssemblyQualifiedName));

            AssertOutput(delegate() {
                CompilerTest(@"
require($lib_name)
puts TEST_LIBRARY
puts object_monkey
");
            }, @"
hello from library
This is monkey!
");

        }

        public class TestLibraryInitializer2 : LibraryInitializer {
            protected override void LoadModules() {
                DefineGlobalModule("LibModule", typeof(Object), 0, null, LibModuleSingletonMethods, null, RubyModule.EmptyArray);
            }

            private void LibModuleSingletonMethods(RubyModule/*!*/ module) {
                DefineLibraryMethod(module, "bar", (int)RubyMethodAttributes.PublicSingleton, new[] {
                    LibraryOverload.Reflect(new Func<RubyModule, string>(Bar)),
                });
            }

            public static string Bar(RubyModule/*!*/ self) {
                return "bar";
            }
        }

        public void LibraryLoader2() {
            Context.DefineGlobalVariable("lib_name", MutableString.CreateAscii(typeof(TestLibraryInitializer2).AssemblyQualifiedName));

            TestOutput(@"
module LibModule
  def self.foo
    'foo'
  end
end
require($lib_name)
puts LibModule.foo
puts LibModule.bar
", @"
foo
bar
");

        }

        #region DLLs required by path

        // The fixtures are PathLoadedWidgets.dll, with a class PathLoadedFixture.Widget, and DLLs built against it, each with a
        // static class PathLoadedFixture.WidgetExtensions whose extension method Shout(this Widget) returns "shout". require
        // loads a DLL by path with Assembly.LoadFile, which gives it a load context of its own: a reference it makes to
        // another DLL isn't found there by name, so the Loader's AssemblyResolve handler is asked.

        /// <summary>
        /// Two DLLs required by path, the second built against the first. Once extension methods are active, each
        /// assembly's are read as it loads, and reading Shout's parameter needs Widget: the second require raised a
        /// LoadError, as the handler looked for PathLoadedWidgets on $LOAD_PATH only.
        /// </summary>
        public void Require_PathLoadedDependency1() {
            string dir = MakeFixtureDir();
            WriteFixtureAssembly(dir, "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(dir, "PathLoadedExtensions", "1.0.0.0", "1.0.0.0");

            // what using_clr_extensions does: from here on, an assembly's extension methods are read as it loads
            Context.ActivateExtensions("PathLoadedFixture");

            TestOutput(@"
require ""#{$fixtures}/PathLoadedWidgets.dll""
w = PathLoadedFixture::Widget.new
puts((w.shout rescue $!.class))
require ""#{$fixtures}/PathLoadedExtensions.dll""
puts w.shout
", @"
NoMethodError
shout
");
        }

        /// <summary>
        /// A reference that no loaded DLL and nothing on $LOAD_PATH resolves is looked for next to the DLL making it,
        /// as .NET Framework's LoadFrom context did; the DLL found there is loaded as require would load it.
        /// </summary>
        public void Require_PathLoadedDependency2() {
            string dir = MakeFixtureDir();
            WriteFixtureAssembly(dir, "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(dir, "PathLoadedExtensions", "1.0.0.0", "1.0.0.0");
            Context.ActivateExtensions("PathLoadedFixture");

            TestOutput(@"
require ""#{$fixtures}/PathLoadedExtensions.dll""
puts PathLoadedFixture::Widget.new.shout
puts IronRuby.loaded_assemblies.map { |a| a.get_name.name.to_s }.grep(/PathLoaded/).sort
", @"
shout
PathLoadedExtensions
PathLoadedWidgets
");
        }

        /// <summary>
        /// A reference to a DLL that is loaded already is to that one, though there are copies of it on $LOAD_PATH and
        /// next to the DLL making the reference. A copy would be loaded a second time with types of its own, and Shout
        /// would not take the Widgets Ruby made from the first.
        /// </summary>
        public void Require_PathLoadedDependency3() {
            string dir = MakeFixtureDir();
            WriteFixtureAssembly(Path.Combine(dir, "a"), "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedExtensions", "1.0.0.0", "1.0.0.0");
            WriteFixtureAssembly(Path.Combine(dir, "c"), "PathLoadedWidgets", "1.0.0.0", null);
            Context.ActivateExtensions("PathLoadedFixture");

            TestOutput(@"
$LOAD_PATH << ""#{$fixtures}/c""
require ""#{$fixtures}/a/PathLoadedWidgets.dll""
w = PathLoadedFixture::Widget.new
require ""#{$fixtures}/b/PathLoadedExtensions.dll""
puts w.shout
puts System::AppDomain.current_domain.get_assemblies.count { |a|
  a.get_name.name.to_s == 'PathLoadedWidgets' && a.location.to_s.tr('\\', '/').start_with?($fixtures)
}
", @"
shout
1
");
        }

        /// <summary>
        /// A loaded DLL resolves a reference to the version it has or an earlier one, as .NET's binder lets an
        /// application's assemblies do, and not a reference to a later version.
        /// </summary>
        public void Require_PathLoadedDependency4() {
            string dir = MakeFixtureDir();
            WriteFixtureAssembly(Path.Combine(dir, "a"), "PathLoadedWidgets", "2.0.0.0", null);
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedOlderExtensions", "1.0.0.0", "1.0.0.0");
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedNewerExtensions", "1.0.0.0", "3.0.0.0");
            Context.ActivateExtensions("PathLoadedFixture");

            TestOutput(@"
require ""#{$fixtures}/a/PathLoadedWidgets.dll""
require ""#{$fixtures}/b/PathLoadedOlderExtensions.dll""
puts PathLoadedFixture::Widget.new.shout
begin
  require ""#{$fixtures}/b/PathLoadedNewerExtensions.dll""
rescue LoadError
  puts $!.class
end
", @"
shout
LoadError
");
        }

        /// <summary>
        /// $LOAD_PATH is searched as it was, and before the directory of the DLL making the reference.
        /// </summary>
        public void Require_PathLoadedDependency5() {
            string dir = MakeFixtureDir();
            WriteFixtureAssembly(Path.Combine(dir, "a"), "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedExtensions", "1.0.0.0", "1.0.0.0");
            Context.ActivateExtensions("PathLoadedFixture");

            TestOutput(@"
$LOAD_PATH << ""#{$fixtures}/a""
require ""#{$fixtures}/b/PathLoadedExtensions.dll""
puts PathLoadedFixture::Widget.new.shout
puts PathLoadedFixture::Widget.to_clr_type.assembly.location.to_s.tr('\\', '/') == ""#{$fixtures}/a/PathLoadedWidgets.dll""
", @"
shout
true
");
        }

        /// <summary>
        /// AssemblyResolve is the process's event, and of the runtimes in a process the one that hooked it first is
        /// asked first. A reference made by a DLL another runtime loaded is left to that runtime: answered with this
        /// runtime's copy of PathLoadedWidgets, found on its $LOAD_PATH or loaded, it would make Shout take this
        /// runtime's Widgets and not the other's.
        /// </summary>
        public void Require_PathLoadedDependency6() {
            string dir = MakeFixtureDir();
            foreach (string subdir in new[] { "a", "b", "c" }) {
                WriteFixtureAssembly(Path.Combine(dir, subdir), "PathLoadedWidgets", "1.0.0.0", null);
            }
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedExtensions", "1.0.0.0", "1.0.0.0");
            WriteFixtureAssembly(Path.Combine(dir, "c"), "PathLoadedExtensions", "1.0.0.0", "1.0.0.0");

            Engine.Execute(@"$LOAD_PATH << ""#{$fixtures}/a""");
            Assert(ShoutInAnotherRuntime(Path.Combine(dir, "b")) == "shout");

            Engine.Execute(@"require 'PathLoadedWidgets.dll'");
            Assert(ShoutInAnotherRuntime(Path.Combine(dir, "c")) == "shout");
        }

        private static string/*!*/ ShoutInAnotherRuntime(string/*!*/ dir) {
            var engine = Ruby.CreateEngine();
            try {
                var context = (RubyContext)HostingHelpers.GetLanguageContext(engine);
                context.DefineGlobalVariable("dir", MutableString.Create(dir.Replace('\\', '/'), RubyEncoding.UTF8));
                context.ActivateExtensions("PathLoadedFixture");

                return engine.Execute(@"
require ""#{$dir}/PathLoadedWidgets.dll""
require ""#{$dir}/PathLoadedExtensions.dll""
PathLoadedFixture::Widget.new.shout
").ToString();
            } finally {
                engine.Runtime.Shutdown();
            }
        }

        /// <summary>
        /// A require that fails reading the DLL's extension methods, because a type in their signatures can't be found,
        /// can be retried once it can: the DLL isn't in $LOADED_FEATURES, and the second require reads them. It used to
        /// return true without reading them, as the runtime had seen the assembly already.
        /// </summary>
        public void Require_UnreadableExtensions1() {
            string dir = MakeFixtureDir();
            WriteFixtureAssembly(Path.Combine(dir, "a"), "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(Path.Combine(dir, "b"), "PathLoadedExtensions", "1.0.0.0", "1.0.0.0");
            Context.ActivateExtensions("PathLoadedFixture");

            TestOutput(@"
begin
  require ""#{$fixtures}/b/PathLoadedExtensions.dll""
rescue LoadError
  puts $!.class
end
puts $LOADED_FEATURES.grep(/PathLoadedExtensions/).size
require ""#{$fixtures}/a/PathLoadedWidgets.dll""
puts require(""#{$fixtures}/b/PathLoadedExtensions.dll"")
puts PathLoadedFixture::Widget.new.shout
", @"
LoadError
0
true
shout
");
        }

        /// <summary>
        /// The extension methods of DLLs required before any are asked for are read when they first are. One DLL whose
        /// extension methods can't be read gets a warning and doesn't cost the others theirs. The activation (using_clr_extensions
        /// or `using') used to raise, and the DLLs queued after that one never had theirs read. The next activation of its
        /// namespace tries it again.
        /// </summary>
        public void Require_UnreadableExtensions2() {
            string dir = MakeFixtureDir();
            WriteFixtureAssembly(dir, "PathLoadedWidgets", "1.0.0.0", null);
            WriteFixtureAssembly(dir, "PathLoadedNewerExtensions", "1.0.0.0", "3.0.0.0");
            WriteFixtureAssembly(dir, "PathLoadedWhisper", "1.0.0.0", "1.0.0.0", "Whisper");

            TestOutput(@"
require ""#{$fixtures}/PathLoadedWidgets.dll""
require ""#{$fixtures}/PathLoadedNewerExtensions.dll""
require ""#{$fixtures}/PathLoadedWhisper.dll""
puts :required
", @"
required
");

            Context.ActivateExtensions("PathLoadedFixture");
            Assert(Context.RuntimeErrorSink.WarningCount == 1);

            TestOutput(@"
w = PathLoadedFixture::Widget.new
puts w.whisper
puts((w.shout rescue $!.class))
", @"
whisper
NoMethodError
", 0, 1);

            // PathLoadedWidgets 3.0 still can't be found: reported again rather than raised
            Context.ActivateExtensions("PathLoadedFixture");
            Assert(Context.RuntimeErrorSink.WarningCount == 2);
        }

        /// <summary>
        /// The test's temp directory, emptied, as $fixtures. A DLL loaded from it stays loaded until the process
        /// exits, and on Windows can't be deleted until then, so each run starts over rather than cleaning up.
        /// </summary>
        private string/*!*/ MakeFixtureDir() {
            string dir = _driver.MakeTempDir();
            Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            Context.DefineGlobalVariable("fixtures", MutableString.Create(dir.Replace('\\', '/'), RubyEncoding.UTF8));
            return dir;
        }

        /// <summary>
        /// Writes <paramref name="name"/>.dll, version <paramref name="version"/>, to <paramref name="dir"/>: with the Widget
        /// class, or, given the version of PathLoadedWidgets to build against, with WidgetExtensions. Its method is Shout, or
        /// <paramref name="method"/> in a class named after it, and returns its name in lower case. It is emitted with
        /// System.Reflection.Metadata (written when these tests also ran on .NET 8, which has no PersistedAssemblyBuilder).
        /// </summary>
        private static void WriteFixtureAssembly(string/*!*/ dir, string/*!*/ name, string/*!*/ version, string widgetsVersion, string method = "Shout") {
            var metadata = new MetadataBuilder();
            var il = new BlobBuilder();
            var bodies = new MethodBodyStreamEncoder(il);

            metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default(GuidHandle), default(GuidHandle));
            var assembly = metadata.AddAssembly(metadata.GetOrAddString(name), new Version(version), default(StringHandle), default(BlobHandle), 0,
                AssemblyHashAlgorithm.None);

            AssemblyName coreLibrary = typeof(object).Assembly.GetName();
            var core = metadata.AddAssemblyReference(metadata.GetOrAddString(coreLibrary.Name), coreLibrary.Version, default(StringHandle),
                metadata.GetOrAddBlob(coreLibrary.GetPublicKeyToken()), 0, default(BlobHandle));
            var objectType = metadata.AddTypeReference(core, metadata.GetOrAddString("System"), metadata.GetOrAddString("Object"));

            var ctorSignatureBlob = new BlobBuilder();
            new BlobEncoder(ctorSignatureBlob).MethodSignature(isInstanceMethod: true).Parameters(0, r => r.Void(), p => { });
            var ctorSignature = metadata.GetOrAddBlob(ctorSignatureBlob);

            metadata.AddTypeDefinition(0, default(StringHandle), metadata.GetOrAddString("<Module>"), default(EntityHandle),
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

            var code = new InstructionEncoder(new BlobBuilder());
            if (widgetsVersion == null) {
                // public class Widget { }
                code.LoadArgument(0);
                code.Call(metadata.AddMemberReference(objectType, metadata.GetOrAddString(".ctor"), ctorSignature));
                code.OpCode(ILOpCode.Ret);
                var ctor = metadata.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    MethodImplAttributes.IL, metadata.GetOrAddString(".ctor"), ctorSignature, bodies.AddMethodBody(code),
                    MetadataTokens.ParameterHandle(1));

                metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.BeforeFieldInit,
                    metadata.GetOrAddString("PathLoadedFixture"), metadata.GetOrAddString("Widget"), objectType,
                    MetadataTokens.FieldDefinitionHandle(1), ctor);
            } else {
                // public static class WidgetExtensions { public static string Shout(this Widget w) => "shout"; }
                var widgets = metadata.AddAssemblyReference(metadata.GetOrAddString("PathLoadedWidgets"), new Version(widgetsVersion),
                    default(StringHandle), default(BlobHandle), 0, default(BlobHandle));
                var widget = metadata.AddTypeReference(widgets, metadata.GetOrAddString("PathLoadedFixture"), metadata.GetOrAddString("Widget"));
                var extensionAttribute = metadata.AddMemberReference(
                    metadata.AddTypeReference(core, metadata.GetOrAddString("System.Runtime.CompilerServices"), metadata.GetOrAddString("ExtensionAttribute")),
                    metadata.GetOrAddString(".ctor"), ctorSignature);
                var noArguments = metadata.GetOrAddBlob(new byte[] { 1, 0, 0, 0 });

                var shoutSignature = new BlobBuilder();
                new BlobEncoder(shoutSignature).MethodSignature().Parameters(1, r => r.Type().String(), p => p.AddParameter().Type().Type(widget, false));
                code.LoadString(metadata.GetOrAddUserString(method.ToLowerInvariant()));
                code.OpCode(ILOpCode.Ret);
                var shout = metadata.AddMethodDefinition(
                    MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                    MethodImplAttributes.IL, metadata.GetOrAddString(method), metadata.GetOrAddBlob(shoutSignature), bodies.AddMethodBody(code),
                    metadata.AddParameter(ParameterAttributes.None, metadata.GetOrAddString("w"), 1));

                var extensions = metadata.AddTypeDefinition(
                    TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                    metadata.GetOrAddString("PathLoadedFixture"), metadata.GetOrAddString(method == "Shout" ? "WidgetExtensions" : method + "Extensions"), objectType,
                    MetadataTokens.FieldDefinitionHandle(1), shout);

                metadata.AddCustomAttribute(assembly, extensionAttribute, noArguments);
                metadata.AddCustomAttribute(extensions, extensionAttribute, noArguments);
                metadata.AddCustomAttribute(shout, extensionAttribute, noArguments);
            }

            var image = new BlobBuilder();
            new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), il).Serialize(image);
            Directory.CreateDirectory(dir);
            using (var file = File.Create(Path.Combine(dir, name + ".dll"))) {
                image.WriteContentTo(file);
            }
        }

        #endregion

        /// <summary>
        /// MRI's transcoders are libraries that code may require by name (enc/trans/single_byte); IronRuby's are built
        /// in, and requiring one loads a shim that has nothing to do (CRuby's TestRequire#prepare_require_path).
        /// </summary>
        public void Require_EncTransShims1() {
            TestOutput(@"
p require(""enc/trans/single_byte""), require(""enc/trans/single_byte""), require(""enc/trans/japanese"")
p (+""\xA4\xA2"").force_encoding(""EUC-JP"").encode(""UTF-8"") == ""あ""
", @"
true
false
true
true
");
        }

        /// <summary>
        /// A feature is loaded once, whatever the encoding of the path it was required by: MRI compares the bytes, and a
        /// non-ASCII path in $" (UTF-8) and the one tested (the filesystem encoding, US-ASCII under LANG=C) did not compare
        /// equal as Strings (CRuby's TestRequire#test_require_nonascii_path_utf8).
        /// </summary>
        public void Require_NonAsciiFeatureBytes1() {
            TestOutput(@"
require 'ruby4'
require ""tmpdir""
$feature_loads = 0
Dir.mktmpdir do |tmp|
  dir = File.join(tmp, ""あい"")
  Dir.mkdir(dir)
  path = File.join(dir, ""feature.rb"")
  File.write(path, ""$feature_loads += 1\n"")
  p require(path), require(path.encode(""UTF-8"").b.force_encoding(""US-ASCII"")), require(path), $feature_loads
end
", @"
true
false
false
1
");
        }

        /// <summary>
        /// Requiring a file while $LOADED_FEATURES is frozen is MRI's RuntimeError from rb_provide_feature, not a FrozenError
        /// from appending to the array (CRuby's TestRequire#test_frozen_loaded_features).
        /// </summary>
        public void Require_FrozenLoadedFeatures1() {
            TestOutput(@"
require 'ruby4'
require ""tempfile""
Tempfile.create([""frozen_features"", "".rb""]) do |t|
  t.puts ""$frozen_feature_loaded = true""
  t.close
  $LOADED_FEATURES.freeze
  begin
    require t.path
  rescue => e
    p e.class, e.message, $frozen_feature_loaded
  end
end
", @"
RuntimeError
""$LOADED_FEATURES is frozen; cannot append feature""
true
");
        }

        /// <summary>
        /// main.public and main.private in a wrapped load work on the wrapper module, where the file's methods went, as
        /// MRI's rb_top_main_class has it, rather than on Object (CRuby's TestRequire#test_private_in_wrapped_load).
        /// </summary>
        public void Load_WrappedMainVisibility1() {
            TestOutput(@"
require 'ruby4'
require ""tempfile""
Tempfile.create([""wrapped"", "".rb""]) do |t|
  t.puts ""def foo_in_wrap; end"", ""private :foo_in_wrap"", ""public :foo_in_wrap"", ""$wrap_main = self""
  t.close
  verbose, $VERBOSE = $VERBOSE, false
  p load(t.path, true)
  $VERBOSE = verbose
  p Object.method_defined?(:foo_in_wrap), Object.private_method_defined?(:foo_in_wrap)
  p $wrap_main.singleton_class.method_defined?(:foo_in_wrap)
end
", @"
true
false
false
true
");
        }

        /// <summary>
        /// Module#autoload?(name, false) looks in the module's own constants only, not in the modules it includes (CRuby's
        /// TestAutoload#test_autoload_p).
        /// </summary>
        public void Autoload_QueryNotInherited1() {
            TestOutput(@"
a = Module.new { autoload :X, ""/nonexistent/foo.rb"" }
b = Module.new { include a }
p a.autoload?(:X), b.autoload?(:X), a.autoload?(:X, false), a.autoload?(:X, nil), b.autoload?(:X, false), b.autoload?(:X, nil)
", @"
""/nonexistent/foo.rb""
""/nonexistent/foo.rb""
""/nonexistent/foo.rb""
""/nonexistent/foo.rb""
nil
nil
");
        }

        /// <summary>
        /// Two threads autoloading two constants of one file: the second thread used to begin its
        /// autoload after the first had taken it over for the file, and the two then waited for
        /// each other (CRuby's TestAutoload#test_autoload_same_file [Bug #14742]).
        /// </summary>
        public void Autoload_SameFileTwoThreads1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |tmp|
  path = File.join(tmp, ""ir_autoload_same_file.rb"")
  File.write(path, ""module IrSameFileFoo; end\nmodule IrSameFileBar; end\n"")
  values = []
  100.times do
    autoload :IrSameFileFoo, path
    autoload :IrSameFileBar, path
    t1 = Thread.new { IrSameFileFoo }
    t2 = Thread.new { IrSameFileBar }
    values << [t1.value, t2.value].map(&:class)
    Object.send(:remove_const, :IrSameFileFoo)
    Object.send(:remove_const, :IrSameFileBar)
    $LOADED_FEATURES.delete(path)
  end
  p values.uniq
end
", @"
[[Module, Module]]
");
        }

        /// <summary>
        /// A #require of main's that returns without waiting while another thread's require of the
        /// autoloaded file is still running it: the autoload that thread took over was removed as one
        /// that defined nothing, and the constant it then assigned was lost. Expected output is
        /// CRuby 4.0's.
        /// </summary>
        public void Autoload_RequireTakenOver1() {
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |tmp|
  path = File.join(tmp, ""ir_autoload_taken_over.rb"")
  File.write(path, ""IrTakenOver = 42\n$q1 << :defined\n$q2.pop\n"")
  $q1 = Queue.new
  $q2 = Queue.new
  $returned = false
  autoload :IrTakenOver, path
  main = self
  def main.require(p)
    $b = Thread.new { Kernel.require p }
    $q1.pop
    $returned = true
    false
  end
  a = Thread.new { begin; IrTakenOver; rescue NameError => e; e.class; end }
  Thread.pass until ($returned && a.status == ""sleep"") || !a.alive?
  $q2 << :go
  p a.value
  $b.join
  p IrTakenOver, Object.const_defined?(:IrTakenOver)
  main.singleton_class.send(:remove_method, :require)
end
", @"
42
42
true
");
        }

        /// <summary>
        /// A file reached through a symlink and through its own path is loaded once: MRI compares
        /// the realpaths of the features too (CRuby's TestRequire#test_relative_symlink_realpath
        /// [Bug #17885]).
        /// </summary>
        public void Require_SymlinkRealpath1() {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) {
                return;
            }
            TestOutput(@"
require 'ruby4'
require 'tmpdir'
Dir.mktmpdir do |tmp|
  Dir.mkdir(File.join(tmp, ""a""))
  Dir.mkdir(File.join(tmp, ""b""))
  File.write(File.join(tmp, ""a"", ""ir_link_a.rb""), 'require_relative ""ir_link_b""')
  File.write(File.join(tmp, ""a"", ""ir_link_b.rb""), '$ir_link_loads += 1')
  File.symlink(""../a/ir_link_a.rb"", File.join(tmp, ""b"", ""ir_link_a.rb""))
  File.symlink(""../a/ir_link_b.rb"", File.join(tmp, ""b"", ""ir_link_b.rb""))
  $ir_link_loads = 0
  $:.unshift(File.join(tmp, ""b""))
  begin
    p require(""ir_link_b""), require(""ir_link_a""), $ir_link_loads
  ensure
    $:.shift
  end
end
", @"
true
true
1
");
        }
    }
}
