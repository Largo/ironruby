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
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace IronRuby.Runtime {
    /// <summary>
    /// The Ruby half of the core library as it travels inside IronRuby.Libraries.dll: ruby4.rb and
    /// every file the core loads by itself - at boot, through the autoloads it declares, and on the
    /// first call of a core method (Kernel#pp needs pp.rb, Set#divide tsort.rb). A host that
    /// deploys nothing but the assemblies has no standard library on disk; the loader then serves
    /// these files instead (see Loader.LoadCoreLibrary). The list itself is the EmbeddedResource
    /// items of Src/Libraries/IronRuby.Libraries.csproj.
    /// </summary>
    /// <remarks>
    /// Each resource is named <see cref="ResourcePrefix"/> plus the file's path in the standard
    /// library's layout ("ironruby/ruby4.rb", "ruby/4.0/pp.rb"), and appears to Ruby at that path
    /// under <see cref="Root"/>: the assembly's own file name used as a directory, so __FILE__ in
    /// ruby4.rb reads ".../IronRuby.Libraries.dll/ironruby/ruby4.rb". Keeping the layout keeps the
    /// files' references to each other working unchanged - ruby4.rb autoloads Set by the path of
    /// set.rb next to it and Pathname by "../ruby/1.9.1/pathname.rb" - and a path inside a DLL can
    /// never name a real file, so nothing on disk is ever shadowed or mistaken for these.
    /// </remarks>
    internal sealed class EmbeddedLibrary {
        internal const string ResourcePrefix = "IronRuby.CoreLibrary/";

        // Where a feature is searched for, in the order the standard library's directories take on
        // $LOAD_PATH.
        private static readonly string[]/*!*/ _SearchDirectories = { "ironruby", "ruby/4.0", "ruby/1.9.1" };

        private readonly Assembly/*!*/ _assembly;
        private readonly string/*!*/ _root;

        // full path (forward slashes) => resource name
        private readonly Dictionary<string, string>/*!*/ _files;

        private EmbeddedLibrary(Assembly/*!*/ assembly, string/*!*/ root, Dictionary<string, string>/*!*/ files) {
            _assembly = assembly;
            _root = root;
            _files = files;
        }

        /// <summary>The directory the files appear under, with forward slashes and no trailing one.</summary>
        public string/*!*/ Root {
            get { return _root; }
        }

        /// <summary>The full path of ruby4.rb, the file that loads the rest.</summary>
        public string/*!*/ PreludePath {
            get { return _root + "/ironruby/ruby4.rb"; }
        }

        /// <summary>The library the assembly carries, or null when it carries none.</summary>
        public static EmbeddedLibrary Create(Assembly/*!*/ assembly) {
            string location;
            try {
                location = assembly.Location;
            } catch (Exception) {
                location = null;
            }
            if (String.IsNullOrEmpty(location)) {
                // loaded from bytes (a single-file bundle): name the file it would have been
                location = Path.Combine(AppContext.BaseDirectory, assembly.GetName().Name + ".dll");
            }
            string root = location.Replace('\\', '/').TrimEnd('/');

            // Windows paths may come back with the drive letter or a directory in another case.
            var files = new Dictionary<string, string>(
                RubyUtils.FileSystemUsesDriveLetters ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (string name in assembly.GetManifestResourceNames()) {
                if (name.StartsWith(ResourcePrefix, StringComparison.Ordinal)) {
                    files[root + "/" + name.Substring(ResourcePrefix.Length)] = name;
                }
            }
            var result = new EmbeddedLibrary(assembly, root, files);
            return files.ContainsKey(result.PreludePath) ? result : null;
        }

        /// <summary>
        /// The directories a feature is searched for in, as full paths: they act as if they ended
        /// $LOAD_PATH, which does not show them.
        /// </summary>
        public IEnumerable<string>/*!*/ SearchDirectories {
            get {
                foreach (string dir in _SearchDirectories) {
                    yield return _root + "/" + dir;
                }
            }
        }

        public bool FileExists(string path) {
            return path != null && _files.ContainsKey(Normalize(path));
        }

        /// <summary>The file's content, or null if the path is not a file of the library.</summary>
        public byte[] ReadFile(string path) {
            string resource;
            if (path == null || !_files.TryGetValue(Normalize(path), out resource)) {
                return null;
            }
            using (Stream stream = _assembly.GetManifestResourceStream(resource)) {
                if (stream == null) {
                    return null;
                }
                var result = new MemoryStream();
                stream.CopyTo(result);
                return result.ToArray();
            }
        }

        private static string/*!*/ Normalize(string/*!*/ path) {
            return path.Replace('\\', '/');
        }
    }
}
