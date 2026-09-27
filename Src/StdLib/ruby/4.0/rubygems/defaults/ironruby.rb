# frozen_string_literal: true
#
# RubyGems defaults for IronRuby.  rubygems.rb requires
# "rubygems/defaults/#{RUBY_ENGINE}" after rubygems/defaults.rb, which is the
# hook upstream reserves for an alternative implementation - see the comment at
# the top of rubygems.rb.  Everything IronRuby-specific about gem locations,
# the Ruby command RubyGems re-executes, and the platform a gem is built for
# lives here rather than in a patched copy of the vendored files.

module Gem
  ##
  # IronRuby ships the Ruby 4.0 standard library, so its gems live under
  # <libdir>/ruby/gems/4.0.0 - not under RbConfig's "ruby_version", which is
  # still the 1.9.1 the load path and the C# Loader use for the legacy tree.

  def self.default_dir
    @default_dir ||= File.join(RbConfig::CONFIG["rubylibprefix"], "gems", ruby_api_version)
  end

  ##
  # The API version gems are installed under.  RbConfig::CONFIG["ruby_version"]
  # is "1.9.1" for the legacy standard library directory; the gem tree follows
  # RUBY_VERSION instead, as it does on CRuby.

  def self.ruby_api_version
    @ruby_api_version ||= RUBY_VERSION.split(".").first(2).push(0).join(".")
  end

  ##
  # Path for gems in the user's home directory.  Same layout as CRuby, but
  # keyed by engine ("ironruby") and the 4.0.0 API version, so IronRuby's
  # user gems never collide with the host Ruby's.

  def self.user_dir
    gem_dir = File.join(Gem.user_home, ".gem")
    gem_dir = File.join(Gem.data_home, "gem") unless File.exist?(gem_dir)
    File.join(gem_dir, ruby_engine, ruby_api_version)
  end

  ##
  # Gem trees belonging to a matching host CRuby installation.
  #
  # IronRuby is a drop-in for the CRuby release whose standard library it
  # vendors, and pure-Ruby gems installed for that CRuby load unchanged here.
  # Rather than force every user to set GEM_PATH, look for a `ruby` on PATH and
  # offer its <prefix>/lib/ruby/gems/<api version> read-only, when the API
  # version matches ours.  Set IRONRUBY_NO_HOST_GEMS=1 to opt out.
  #
  # What these trees may provide, and what they may not
  # ----------------------------------------------------
  # They are a convenience for *third-party* gems only.  Nothing IronRuby ships
  # may come from them: not a default gem (the gemspecs in
  # specifications/default, see default_specifications_dir) and not a bundled
  # gem (the gems Util/install-bundled-gems.rb installs into default_dir -
  # rake, rexml, minitest, csv, logger, ...).  IronRubyHostGemFilter at the end
  # of this file drops the host's copy of every gem whose name IronRuby's own
  # gem home has, whatever its version, so `require "rexml/document"` and
  # `ir -S rake` resolve to the same files on every machine: the ones in this
  # tree, or a newer release the user installed *for IronRuby*.
  #
  # That used to be otherwise.  Before the bundled gems were shipped here, a
  # machine with CRuby 4.0 installed got rake 13 and rexml 3.4 from the host,
  # and one without it - Windows, CI, most users - got a LoadError or a 1.9-era
  # copy, with nothing in between to say which it was.
  #
  # Why this is still on by default
  # -------------------------------
  # Turning it into an opt-in was considered and not done.  With the filter it
  # can no longer change what the standard library is, so what is left is the
  # convenience - a Gemfile or a script that uses a gem the host CRuby already
  # has works without installing it again for IronRuby - and the ruby-bench,
  # Rails and popular-gem setups on this project's machines are built on it.
  # IRONRUBY_NO_HOST_GEMS=1 is what makes a run behave like a machine with no
  # CRuby at all, and is how the self-containment check is run.
  #
  # Bundler narrows GEM_HOME and GEM_PATH to its bundle_path on every command,
  # which would hide these trees and default_dir alike; Gem.path below keeps
  # both.

  def self.host_ruby_dirs # :nodoc:
    return @host_ruby_dirs if defined?(@host_ruby_dirs) && @host_ruby_dirs

    @host_ruby_dirs = []
    return @host_ruby_dirs if ENV["IRONRUBY_NO_HOST_GEMS"]

    seen = {}
    (ENV["PATH"] || "").split(File::PATH_SEPARATOR).each do |dir|
      next if dir.empty?

      exe = File.join(dir, "ruby#{RbConfig::CONFIG["EXEEXT"]}")
      next unless File.file?(exe)

      prefix = File.dirname(File.dirname(exe))
      gems = File.join(prefix, "lib", "ruby", "gems", ruby_api_version)
      next unless File.directory?(gems)
      next if seen[gems]

      seen[gems] = true
      @host_ruby_dirs << gems
    end
    @host_ruby_dirs
  rescue StandardError
    @host_ruby_dirs = []
  end

  ##
  # Where the default gems' specifications live.
  #
  # IronRuby ships its own, in <default_dir>/specifications/default, generated
  # by Util/gen-default-gemspecs.rb: one per library it provides itself, C#
  # implementations (bigdecimal, json, psych, openssl, zlib, prism, ...) and
  # vendored Ruby ones alike.  They are what tells the resolver that a library
  # is already here - without them `gem install activesupport` downloads
  # bigdecimal's C sources and tries to compile them.
  #
  # They are committed, so the directory always exists.  There is deliberately
  # no fallback to a host CRuby's specifications/default: that would make the
  # list of libraries IronRuby claims to provide depend on the machine.

  def self.default_specifications_dir
    @default_specifications_dir ||= File.join(default_dir, "specifications", "default")
  end

  ##
  # The standard library directories this interpreter was started with, in
  # $LOAD_PATH order.  -X:StdLib puts them at the front (behind -I, RUBYLIB and
  # RUBYOPT's -I, which come first), which is where the Ruby 4.0 tree, the
  # IronRuby tree and the legacy 1.9 tree all live.

  def self.ironruby_stdlib_dirs # :nodoc:
    @ironruby_stdlib_dirs ||= begin
      lib = ironruby_lib_dir                                # <root>/Src/StdLib/ruby/4.0
      stdlib = File.expand_path("../..", lib)               # <root>/Src/StdLib
      [lib,
       File.join(stdlib, "ironruby"),
       File.join(stdlib, "ruby", RbConfig::CONFIG["ruby_version"])].select {|d| Dir.exist?(d) }
    end
  end

  ##
  # Where an activated gem's directories go on $LOAD_PATH.
  #
  # Upstream looks for RbConfig's sitelibdir, because on CRuby that entry sits
  # *ahead* of the standard library's own - so a gem that replaces a gemified
  # stdlib library wins.  Here the -X:StdLib directories are in front of
  # sitelibdir, so upstream's answer would insert activated gems *behind* the
  # bundled standard library: `gem "logger", "2.0"` would resolve, and then
  # `require "logger"` would load IronRuby's bundled 1.7.0 anyway.  Rails
  # depends on exactly this working (it installs newer logger, csv, base64,
  # benchmark, ... over the versions shipped here).
  #
  # So insert at the first standard library directory instead, which is the
  # same position relative to the library that CRuby uses, and still behind -I
  # and RUBYLIB.

  def self.load_path_insert_index
    indexes = ironruby_stdlib_dirs.filter_map {|dir| $LOAD_PATH.index(dir) }
    indexes.min || $LOAD_PATH.index(RbConfig::CONFIG["sitelibdir"]) || 0
  end

  ##
  # The gems whose version here is the only one this interpreter can have.
  # Their gemspecs carry metadata["ironruby_pinned"], written by
  # Util/gen-default-gemspecs.rb, which is also where the list and the reason for
  # each entry live.
  #
  # Two things put a library on it.  Most of them - bigdecimal, json, psych,
  # openssl, sqlite3, nokogiri, cgi, erb - have a C extension for their real
  # gem, and there is no compiler at the other end of a download.  The rest, irb
  # and reline, are part of IronRuby's standard library and their upstream
  # dependency tree ends at one: irb depends on rdoc, rdoc 8 on rbs, and rbs is
  # a C extension.
  #
  # A resolver that does not know this picks the newest release, as resolvers
  # do, and the install stops at extconf.rb: `gem "activerecord"` fails on
  # bigdecimal, and `gem "railties"` on rbs, for libraries IronRuby has been
  # providing all along.  So the answer for these names is fixed, and Bundler
  # uses this to say so.
  #
  # Returns name => Gem::Version.

  def self.ironruby_pinned_gems
    @ironruby_pinned_gems ||= begin
      pinned = {}
      begin
        Gem::Specification.default_stubs("*.gemspec").each do |stub|
          next unless stub.respond_to?(:to_spec)
          spec = begin
            stub.to_spec
          rescue StandardError
            nil
          end
          next unless spec
          next unless spec.metadata.is_a?(Hash) && spec.metadata["ironruby_pinned"]
          pinned[spec.name] = spec.version
        end
      rescue StandardError
        pinned = {}
      end
      pinned.freeze
    end
  end

  def self.default_path
    path = []
    path << user_dir if user_home && File.exist?(user_home)
    path << default_dir
    path << vendor_dir if vendor_dir && File.directory?(vendor_dir)
    path.concat(host_ruby_dirs)
    path
  end

  ##
  # IronRuby's own gem home and the host trees stay on Gem.path even when
  # something narrows GEM_HOME and GEM_PATH - which Bundler does on every
  # command, pinning both to its bundle_path (and GEM_PATH to nothing at all
  # when a path is configured).  On CRuby that loses little, because
  # bundle_path defaults to the very directory the bundled gems are in; here it
  # would hide them, and a Gemfile that names rake or minitest would go to
  # rubygems.org for a gem this tree already has.  default_dir holds the
  # bundled gems IronRuby ships (Util/install-bundled-gems.rb) and the host
  # trees are filtered (IronRubyHostGemFilter), so both are read-only extra
  # sources, like a vendor directory, and appending them is always safe.  They
  # go last, so a gem installed into GEM_HOME or GEM_PATH is found first.

  def self.path
    paths.path | [default_dir] | host_ruby_dirs
  end

  ##
  # RbConfig.ruby names the `ir` apphost, which starts without the -X:UsePrism
  # and -X:StdLib arguments that make it a Ruby 4 interpreter.  RubyGems and
  # Bundler shell out to Gem.ruby to run binstubs and extconf.rb, so point it
  # at the ir.sh (ir.cmd on Windows) wrapper next to the source tree when there
  # is one.

  def self.ruby
    @ruby ||= begin
      wrapper = nil
      begin
        # <root>/Src/StdLib/ruby/4.0/rubygems/defaults/ironruby.rb -> <root>
        root = File.expand_path("../../../../../..", __dir__)
        name = Gem.win_platform? ? "ir.cmd" : "ir.sh"
        candidate = File.join(root, name)
        wrapper = candidate if File.file?(candidate)
      rescue StandardError
        wrapper = nil
      end

      ruby = wrapper || RbConfig.ruby
      ruby = "\"#{ruby}\"" if /\s/.match?(ruby)
      ruby
    end
  end

  ##
  # A binstub RubyGems writes gets `#!/usr/bin/env <ruby_install_name>` by
  # default, and RbConfig's ruby_install_name here is "ir" - the apphost, which
  # is not on PATH and which would start without the arguments that make it a
  # Ruby 4 interpreter anyway.  Turn the env shebang off for every install, so
  # the line becomes `#!<Gem.ruby>`, the ir.sh wrapper.  That also makes
  # Bundler's CLI::Exec#ruby_shebang? recognise the binstub - it matches
  # "#!#{Gem.ruby}" - so `bundle exec <gem executable>` loads it in this process
  # instead of exec'ing it into whatever `ruby` is on PATH.
  #
  # This is a pre_install hook rather than a reopened Gem::Installer because
  # rubygems/installer.rb is loaded long after this file and would overwrite the
  # method.  A hook that returns false aborts the install, so it returns true.
  pre_install do |installer|
    if installer.respond_to?(:instance_variable_set) && !Gem.configuration[:custom_shebang]
      installer.instance_variable_set(:@env_shebang, false)
    end
    true
  end

  ##
  # Gems whose C extensions IronRuby cannot load, collected while scanning the
  # gem index.  See BasicSpecification#ignored? below.

  def self.ironruby_ignored_gems # :nodoc:
    @ironruby_ignored_gems ||= []
  end

  ##
  # The names of the gems IronRuby ships gemspecs for in
  # default_specifications_dir - the libraries it implements itself.  Read from
  # the file names rather than from the gemspecs, so that nothing is evaluated.

  def self.ironruby_default_gem_names # :nodoc:
    @ironruby_default_gem_names ||=
      Dir.glob(File.join(default_specifications_dir, "*.gemspec")).map do |file|
        File.basename(file, ".gemspec")[/\A(.+)-[^-]+\z/, 1]
      end.compact
  rescue StandardError
    @ironruby_default_gem_names = []
  end

  ##
  # Lazy loading of the host CRuby's default gemspecs.
  #
  # Upstream's Gem::Specification.load_defaults evaluates every gemspec in
  # Gem.default_specifications_dir at boot, purely to feed
  # Gem.register_default_spec - which only wants, per gem, the list of paths
  # that `require` should map to it.  On CRuby that directory holds a handful
  # of specs and the eval is compiled C; here it is the host's 46 default
  # gemspecs, and evaluating them is by far the largest single cost of
  # `require "rubygems"`.
  #
  # Nothing at boot needs the Gem::Specification objects themselves, so the
  # require-name -> gemspec-file mapping is computed once and cached on disk.
  # A later boot restores the mapping from the cache and stores the gemspec's
  # *path* in Gem's map; Gem.find_default_spec - the only reader of that map -
  # evaluates the gemspec the first time a require actually hits it, and then
  # replaces the placeholders through the ordinary register_default_spec, so
  # the map ends up holding exactly what upstream would have put there.
  #
  # Set IRONRUBY_NO_GEM_CACHE=1 to fall back to upstream's eager scan.

  IRONRUBY_DEFAULT_SPEC_INDEX_VERSION = 1 # :nodoc:

  ##
  # The standard library this process is running out of.  A source tree can be
  # checked out many times over - every worktree on this box shares one home
  # directory and one host CRuby - so it is part of the cache's identity: the
  # recorded feature paths point into *this* tree, and requiring another
  # worktree's copy of rubygems/dependency.rb would be a real bug.

  def self.ironruby_lib_dir # :nodoc:
    @ironruby_lib_dir ||= File.expand_path("../..", __dir__)
  end

  def self.ironruby_cache_file(kind) # :nodoc:
    # A plain deterministic checksum: String#hash is salted per process, and
    # requiring digest at boot would cost more than this whole cache saves.
    tag = ironruby_lib_dir.each_byte.inject(17) {|a, b| (a * 31 + b) & 0xffffffff }
    File.join(Gem.cache_home, "ironruby", "#{kind}-#{ruby_api_version}-#{tag.to_s(36)}.cache")
  end

  def self.ironruby_default_spec_index_file # :nodoc:
    ironruby_cache_file("default-specs")
  end

  ##
  # Write +data+ to the cache file +file+ with Marshal: into a temporary file
  # first and renamed over the old one, so that a concurrent reader sees either
  # the old cache or the new one, never half of one.  A cache that cannot be
  # written is simply not written.

  def self.ironruby_write_cache(file, data) # :nodoc:
    return if ENV["IRONRUBY_NO_GEM_CACHE"]

    require "fileutils"
    FileUtils.mkdir_p File.dirname(file)
    tmp = "#{file}.#{Process.pid}"
    File.open(tmp, "wb") {|io| io.write Marshal.dump(data) }
    File.rename tmp, file
  rescue StandardError, NotImplementedError
    begin
      File.delete tmp if tmp && File.exist?(tmp)
    rescue StandardError
      nil
    end
  end

  def self.ironruby_read_cache(file) # :nodoc:
    return nil if ENV["IRONRUBY_NO_GEM_CACHE"]

    data = Marshal.load(File.open(file, "rb", &:read))
    data.is_a?(Hash) ? data : nil
  rescue StandardError, NotImplementedError
    nil
  end

  ##
  # Cheap fingerprint of the default specifications directory: every gemspec's
  # name, size and mtime.  Installing, removing or updating a default gem
  # changes it, which is exactly when the mapping has to be rebuilt.

  def self.ironruby_default_spec_stamp(files) # :nodoc:
    files.sort.map do |file|
      stat = File.stat(file)
      [File.basename(file), stat.size, stat.mtime.to_i]
    end
  end

  ##
  # Evaluate +file+, a default gemspec, and let upstream's
  # register_default_spec put the real Gem::Specification into the map under
  # every name it owns.  Returns the spec, or nil when the gemspec is bad.

  def self.ironruby_register_default_spec_file(file) # :nodoc:
    spec = Gem::Specification.load(file)
    return nil unless spec

    register_default_spec spec
    spec
  end

  def self.find_default_spec(path) # :nodoc:
    spec = @path_to_default_spec_map[path]
    return spec unless spec.is_a?(String)

    # A placeholder: the gemspec has not been evaluated yet.  Doing so rewrites
    # every entry this gemspec owns, this one included.
    ironruby_register_default_spec_file(spec)
    spec = @path_to_default_spec_map[path]
    spec.is_a?(String) ? nil : spec
  end

  ##
  # Replacement for Gem::Specification.load_defaults.  Uses the on-disk
  # mapping when it is still valid, and otherwise does what upstream does
  # while recording the mapping for next time.

  def self.ironruby_load_default_specs # :nodoc:
    dir = Gem.default_specifications_dir
    files = Gem::Util.glob_files_in_dir("*.gemspec", dir)
    return if files.empty?

    stamp = nil
    cached = nil
    features = nil
    unless ENV["IRONRUBY_NO_GEM_CACHE"]
      begin
        stamp = ironruby_default_spec_stamp(files)
        data = ironruby_read_cache(ironruby_default_spec_index_file)
        if data &&
           data[:version] == IRONRUBY_DEFAULT_SPEC_INDEX_VERSION &&
           data[:dir] == dir && data[:lib] == ironruby_lib_dir &&
           data[:stamp] == stamp
          cached = data[:map]
          features = data[:features]
        end
      rescue StandardError, NotImplementedError
        cached = nil
      end
    end

    if cached
      # Evaluating the gemspecs pulls a few of RubyGems' own autoloaded files
      # in - a gemspec with a dependency loads rubygems/dependency.rb.  Load
      # them here so that $LOADED_FEATURES is the same either way.
      Array(features).each {|f| require f if File.file?(f) }
      @path_to_default_spec_map.update(cached)
      ironruby_activate_already_loaded_defaults(cached)
      return
    end

    loaded_before = $LOADED_FEATURES.dup

    # Cache miss: do exactly what upstream does, and note which gemspec each
    # registered name came from so the next boot can skip the evaluation.
    origin = {}
    files.each do |file|
      spec = Gem::Specification.load(file)
      next unless spec

      origin[spec.object_id] = file
      register_default_spec spec
    end

    return unless stamp

    map = {}
    @path_to_default_spec_map.each do |name, spec|
      file = origin[spec.object_id]
      map[name] = file if file
    end
    ironruby_write_default_spec_index(dir, stamp, map, $LOADED_FEATURES - loaded_before)
  end

  def self.ironruby_write_default_spec_index(dir, stamp, map, features) # :nodoc:
    ironruby_write_cache(ironruby_default_spec_index_file,
                         version: IRONRUBY_DEFAULT_SPEC_INDEX_VERSION,
                         dir: dir, lib: ironruby_lib_dir,
                         stamp: stamp, map: map, features: features)
  end

  ##
  # register_default_spec activates a default gem whose file the interpreter
  # has already loaded.  With placeholders in the map that check has to run the
  # other way round - over $LOADED_FEATURES rather than over every name - so
  # that the same gems end up activated without evaluating the other 45
  # gemspecs.

  def self.ironruby_activate_already_loaded_defaults(map) # :nodoc:
    return if $LOADED_FEATURES.empty?

    prefixes = default_gem_load_paths.map {|lp| "#{lp}/" }
    pending = nil
    $LOADED_FEATURES.each do |feature|
      prefixes.each do |prefix|
        next unless feature.start_with?(prefix)

        file = map[feature[prefix.length..-1]]
        next unless file.is_a?(String)

        (pending ||= []) << file
      end
    end
    return unless pending

    pending.uniq.each {|file| ironruby_register_default_spec_file(file) }
  end

  class Specification
    def self.load_defaults # :nodoc:
      Gem.ironruby_load_default_specs
    end

    ##
    # Never compile a C extension.
    #
    # RubyGems builds a gem's extensions lazily, the first time something
    # activates it - installing a gem builds its dependencies' extensions too.
    # On IronRuby that can only fail: there is no ruby.h and no CRuby ABI to
    # compile against.  Worse, the gem whose extension is missing is usually one
    # in the *host* CRuby's tree (which is offered read-only, see
    # host_ruby_dirs), so the attempt writes a half-built Makefile and a
    # gem_make.out into someone else's installation before it fails, and takes
    # the whole `gem install` down with it.
    #
    # Doing nothing leaves the gem exactly as it is: its .rb files load, the
    # missing .so raises a plain LoadError if something really reaches for it,
    # and the pure-Ruby fallback most such gems carry (racc/parser.rb rescues
    # the LoadError of racc/cparse) is used instead.  The name is recorded so
    # that `gem env` and -w can report it.

    def build_extensions # :nodoc:
      return if extensions.empty?
      return if default_gem?

      Gem.ironruby_ignored_gems << full_name unless Gem.ironruby_ignored_gems.include?(full_name)
      nil
    end
  end

  ##
  # ... and do not compile one while *installing* a gem either.
  #
  # Gem::Installer#build_extensions is a different method from the one above -
  # it runs as part of `gem install` / `bundle install`, before the gem is ever
  # activated - and it is the one that runs extconf.rb.  Leaving it alone makes
  # every Gemfile that mentions a gem with an extension uninstallable, even when
  # the extension is beside the point: liquid's Gemfile.lock pins bigdecimal
  # 3.2.2, and bundler would rather abort the whole bundle than install the
  # .rb files of a gem whose .so will not build.
  #
  # Skipping the build installs the gem's Ruby files and nothing else, which is
  # what is actually usable here - and for a library IronRuby provides itself
  # (bigdecimal, json, psych, ...) BasicSpecification#ignored? below then routes
  # `require` to the implementation in Src/Libraries rather than to the .so that
  # was never built.
  #
  # Prepended rather than reopened: rubygems/installer.rb would overwrite a
  # plain definition.
  #
  # And prepended from a pre_install hook rather than here.  rubygems.rb
  # registers Gem::Installer as an autoload before it loads this file, so even
  # `class Installer; end` here loads rubygems/installer.rb - and with it
  # rubygems/package, rubygems/security and all of openssl - in every process,
  # which was a quarter of `ir -e 1`.  Every caller of Installer#build_extensions
  # runs the pre_install hooks first: Installer#install, Bundler's
  # RubyGemsGemInstaller#install and Source::Path::Installer#post_install, and
  # Resolver::GitSpecification#install.

  module IronRubyNoExtensionBuild # :nodoc:
    def build_extensions
      return if spec.extensions.empty?

      name = spec.full_name
      Gem.ironruby_ignored_gems << name unless Gem.ironruby_ignored_gems.include?(name)
      nil
    end
  end

  def self.ironruby_prepend_no_extension_build # :nodoc:
    installer = Gem::Installer
    installer.prepend(IronRubyNoExtensionBuild) unless installer <= IronRubyNoExtensionBuild
  end

  if autoload?(:Installer)
    pre_install do |_installer|
      ironruby_prepend_no_extension_build
      true
    end
  else
    ironruby_prepend_no_extension_build
  end

  class BasicSpecification; end

  module IronRubyProvidedGem # :nodoc:
    ##
    # An *installed* gem that is the Ruby half of a C extension IronRuby
    # implements itself: bigdecimal, json, psych, ...  Its lib/<name>.rb is a
    # one-line stub that requires <name>.so, so it has nothing to offer here and
    # everything to break - the complete implementation is in Src/Libraries.
    #
    # Decided from the gemspec's own extensions rather than from
    # missing_extensions?, which is not a reliable answer to this question:
    # Bundler replaces it (Bundler::StubSpecification#missing_extensions? has an
    # IronRuby carve-out of its own, so that extension gems stay resolvable),
    # and under `bundle exec` it reports false for exactly these gems.

    def ironruby_provided_library? # :nodoc:
      return @ironruby_provided_library unless @ironruby_provided_library.nil?

      @ironruby_provided_library =
        begin
          !default_gem? &&
            Gem.ironruby_default_gem_names.include?(name) &&
            respond_to?(:extensions) && !extensions.empty?
        rescue StandardError
          false
        end
    end

    ##
    # Upstream marks a gem "ignored" when its extensions are not built for the
    # running Ruby, and Gem::Dependency#matching_specs then rejects it.  On
    # IronRuby a C extension is never built, so that rule would make every gem
    # with an extension - and every gem that merely depends on one - impossible
    # to activate: parser depends on racc, and racc's .so exists only for the
    # host CRuby.  Most such gems carry a pure-Ruby fallback that the extension
    # merely accelerates (racc/parser.rb rescues the LoadError of racc/cparse),
    # and the ones that do not fail at require time with a plain LoadError for
    # the extension file, which is a better answer than refusing to resolve.
    #
    # The one case where upstream's rule is still right is a library IronRuby
    # provides itself: there the default gem must win.
    #
    # The names are recorded so `gem env` and -w can report them.

    def ignored?
      if @ironruby_ignored.nil?
        @ironruby_ignored = ironruby_provided_library?
        if @ironruby_ignored || super
          Gem.ironruby_ignored_gems << full_name unless Gem.ironruby_ignored_gems.include?(full_name)
        end
      end

      @ironruby_ignored
    end

    ##
    # ... and say nothing about it.
    #
    # The warning upstream prints from contains_requirable_file? - "Ignoring
    # bigdecimal-4.0.1 because its extensions are not built.  Try: gem pristine
    # bigdecimal" - is good advice on CRuby and wrong here twice over: the
    # extension cannot be built at all, and the library is not missing, it is in
    # Src/Libraries.  Nothing is being lost, so nothing is worth warning about.
    # A gem IronRuby does *not* provide still warns, which is the case the
    # message was written for.

    def contains_requirable_file?(file)
      return false if ironruby_provided_library?

      super
    end

    ##
    # Nor may such a gem put its lib directory on $LOAD_PATH.
    #
    # contains_requirable_file? above covers the gem *activation* route, but not
    # Bundler's: Bundler resolves a Gemfile itself and then unshifts every
    # selected gem's load paths (Bundler::Runtime#setup -> spec.load_paths,
    # which is this method).  bigdecimal's lib/bigdecimal.rb is a one-line stub
    # that requires bigdecimal.so, so a Gemfile.lock pinning bigdecimal 3.2.2 -
    # liquid's does - would otherwise put that stub ahead of IronRuby's own
    # implementation and turn `require "bigdecimal"` into a LoadError for a .so
    # that was never built and never can be.  With no require paths the gem is
    # installed and resolved but invisible to require, which is exactly right:
    # what it provides is already here.

    def full_require_paths
      return [] if ironruby_provided_library?

      super
    end
  end

  BasicSpecification.prepend(IronRubyProvidedGem)

  ##
  # A host CRuby's copy of a gem IronRuby ships is never used.
  #
  # host_ruby_dirs offers a matching CRuby's gem tree read-only, which is right
  # for third-party pure-Ruby gems.  It also offers that CRuby's *installed*
  # bigdecimal, json, psych and bundler, though, and an installed gem sorts
  # ahead of a default gem of the same version - so the host's bigdecimal-4.0.1
  # shadowed the one in Src/Libraries, and, worse, the host's bundler shadowed
  # the bundler shipped here: a Gemfile.lock saying `BUNDLED WITH 4.0.12` made
  # Bundler::SelfManager switch to the host's 4.0.12, an upstream release with
  # none of IronRuby's carve-outs, which then dropped every extension gem from
  # its index and aborted the bundle.
  #
  # The same goes for the bundled gems in default_dir, for a quieter reason: the
  # host's rake-13.4.2 is newer than the rake-13.3.1 shipped here, so on a
  # machine with CRuby it would win activation, and `ir -S rake` would run a
  # different rake there than everywhere else.
  #
  # So drop the host's copy of every gem IronRuby has its own of - a default
  # gem, or any gem in its own gem home - from the index entirely.  Only the
  # host trees are filtered: a gem the user installed *for IronRuby* over a
  # shipped one is still an upgrade and still wins, exactly as on CRuby.
  #
  # Defined ahead of rubygems/specification_record.rb (which reopens the class)
  # and prepended, so the real definition cannot overwrite it.

  ##
  # The names of the gems in IronRuby's own gem home, default and installed:
  # the ones a host tree may not provide.  Read from file names, so that
  # nothing is evaluated.

  def self.ironruby_own_gem_names # :nodoc:
    @ironruby_own_gem_names ||= begin
      installed = Dir.glob(File.join(default_dir, "specifications", "*.gemspec")).map do |file|
        File.basename(file, ".gemspec")[/\A(.+)-[^-]+\z/, 1]
      end
      (ironruby_default_gem_names + installed.compact).uniq
    end
  rescue StandardError
    @ironruby_own_gem_names = ironruby_default_gem_names
  end

  class SpecificationRecord; end

  module IronRubyHostGemFilter # :nodoc:
    private

    def installed_stubs(pattern)
      stubs = super
      host = Gem.host_ruby_dirs
      return stubs if host.empty?

      names = Gem.ironruby_own_gem_names
      return stubs if names.empty?

      stubs.reject {|stub| host.include?(stub.base_dir) && names.include?(stub.name) }
    end
  end

  SpecificationRecord.prepend(IronRubyHostGemFilter)

  ##
  # Which gem has this file?  A persistent answer.
  #
  # `require "rake"` - any require of a gem that is not activated yet - fails on
  # $LOAD_PATH and lands in Gem.try_activate, which asks
  # Gem::Specification.find_by_path.  Upstream answers by building a stub for
  # every gemspec on Gem.path (reading the head of each file) and trying each
  # one's require paths in turn.  Here that is ~90 gemspecs with no host CRuby
  # and ~300 with one, all of it cold interpreted code: 0.4-0.7 s, paid by the
  # first activating require of every process.
  #
  # So each answer is written down - require path => the gemspec file of the
  # gem upstream picked, or "in no gem" - and the next process asks the index
  # first.  An answer is valid only for the specification directories it was
  # computed over (the record's dirs, which follow GEM_HOME, GEM_PATH and the
  # host trees) and only while those directories are as they were: the index
  # carries a stamp of every one of them - its modification time and its
  # listing - plus the modification time of the gems/ directory beside it.
  # `gem install`, `gem uninstall`, `gem update`, `gem pristine` and
  # `bundle install` all add, remove or rewrite a gemspec and replace a gem's
  # directory, and each of those changes the stamp, which throws every answer
  # away.  The listing is there for filesystems whose timestamps are too coarse
  # to tell two changes in the same second apart.
  #
  # A remembered gem is still checked before it is used: its gemspec must still
  # be there and still contain the file (a handful of File.file? calls, the
  # same check upstream makes).  If it does not, the answer is recomputed the
  # upstream way.
  #
  # Only answers the upstream scan produced after the stamp was taken are
  # recorded, and none once the record has been changed in memory
  # (Gem::Specification.all=, which is how Bundler installs a bundle's specs,
  # add_spec or remove_spec): from then on the record is not a picture of the
  # directories any more.  IRONRUBY_NO_GEM_CACHE=1 turns the index off.

  IRONRUBY_PATH_INDEX_VERSION = 3 # :nodoc:

  # Keep answers for this many different sets of gem directories: a plain run,
  # `bundle exec` and a GEM_HOME or two.
  IRONRUBY_PATH_INDEX_KEYS = 8 # :nodoc:

  def self.ironruby_path_index_file # :nodoc:
    ironruby_cache_file("find-by-path")
  end

  def self.ironruby_dir_stamp(dir, list) # :nodoc:
    # Asked first: the user gem directory usually does not exist, and an
    # exception for it would cost more than the rest of the stamp.
    return [dir, nil] unless File.directory?(dir)

    mtime = File.stat(dir).mtime
    stamp = [dir, mtime.to_i, mtime.nsec]
    # One string rather than an array of them: Marshal is per object.
    stamp << Dir.children(dir).sort.join("/") if list
    stamp
  rescue SystemCallError
    [dir, nil]
  end

  ##
  # The state of everything find_by_path's answer depends on: each
  # specification directory (listed) and the gems/ directory beside it, and the
  # default specifications, which are both answers themselves and what
  # IronRubyHostGemFilter decides by.

  def self.ironruby_path_index_stamp(dirs) # :nodoc:
    own = File.join(default_dir, "specifications")
    stamp = (dirs | [own]).map do |dir|
      [ironruby_dir_stamp(dir, true),
       ironruby_dir_stamp(File.join(File.dirname(dir), "gems"), false)]
    end
    stamp << ironruby_dir_stamp(default_specifications_dir, true)
    stamp
  end

  ##
  # Returns a fresh index for +dirs+: {stamp:, map:}, with the answers the
  # cache file holds for them if its stamp still matches.

  def self.ironruby_load_path_index(dirs) # :nodoc:
    stamp = ironruby_path_index_stamp(dirs)
    map = nil
    names = nil
    data = ironruby_read_cache(ironruby_path_index_file)
    if data && data[:version] == IRONRUBY_PATH_INDEX_VERSION && data[:lib] == ironruby_lib_dir &&
       data[:platform] == RUBY_PLATFORM && data[:rubygems] == Gem::VERSION && data[:keys].is_a?(Hash)
      entry = data[:keys][dirs.join("\n")]
      if entry.is_a?(Hash) && entry[:stamp] == stamp && entry[:map].is_a?(Hash) && entry[:names].is_a?(Hash)
        map = entry[:map]
        names = entry[:names]
      end
    end
    # Keyed by one string rather than by the array: a Hash probe with an Array
    # key hashes it in Ruby.
    { dirs: dirs.join("\n"), stamp: stamp, map: map || {}, names: names || {} }
  end

  ##
  # Write +index+ back when the process ends rather than at every new answer:
  # a first `require "rails"` records about a hundred of them.  A process that
  # exec's or dies before that just leaves the answers for the next one to
  # find again.

  def self.ironruby_save_path_index_later(index) # :nodoc:
    pending = (@ironruby_pending_indexes ||= {})
    return if pending.key?(index.object_id)

    pending[index.object_id] = index
    return if @ironruby_save_registered

    @ironruby_save_registered = true
    at_exit do
      indexes = @ironruby_pending_indexes.values
      @ironruby_pending_indexes = {}
      indexes.each {|i| ironruby_save_path_index(i) }
    end
  end

  def self.ironruby_save_path_index(index) # :nodoc:
    file = ironruby_path_index_file
    data = ironruby_read_cache(file)
    keys = {}
    map = index[:map]
    names = index[:names]
    if data && data[:version] == IRONRUBY_PATH_INDEX_VERSION && data[:lib] == ironruby_lib_dir &&
       data[:platform] == RUBY_PLATFORM && data[:rubygems] == Gem::VERSION && data[:keys].is_a?(Hash)
      keys = data[:keys]
      # Another process may have recorded answers of its own under the same stamp.
      other = keys.delete(index[:dirs])
      if other.is_a?(Hash) && other[:stamp] == index[:stamp] &&
         other[:map].is_a?(Hash) && other[:names].is_a?(Hash)
        map = other[:map].merge(map)
        names = other[:names].merge(names)
      end
      keys.delete(keys.keys.first) while keys.size >= IRONRUBY_PATH_INDEX_KEYS
    end
    keys[index[:dirs]] = { stamp: index[:stamp], map: map, names: names }
    ironruby_write_cache(file, version: IRONRUBY_PATH_INDEX_VERSION, lib: ironruby_lib_dir,
                               platform: RUBY_PLATFORM, rubygems: Gem::VERSION, keys: keys)
  end

  ##
  # The stub a remembered answer names, if it still holds: nil otherwise.

  def self.ironruby_path_index_stub(entry, path) # :nodoc:
    stub = ironruby_stub_for_entry(entry)
    stub && stub.valid? && stub.contains_requirable_file?(path) ? stub : nil
  rescue StandardError, ScriptError
    nil
  end

  ##
  # The stub for a remembered [gemspec file, default?] pair, made the way the
  # upstream scan makes it, or nil when the gemspec is gone.

  def self.ironruby_stub_for_entry(entry) # :nodoc:
    file, default = entry
    return nil unless file.is_a?(String) && File.file?(file)

    if default
      Gem::StubSpecification.default_gemspec_stub(file, default_dir, File.join(default_dir, "gems"))
    else
      base = File.dirname(File.dirname(file))
      Gem::StubSpecification.gemspec_stub(file, base, File.join(base, "gems"))
    end
  end

  ##
  # What to remember of a stub: its gemspec file and whether it is a default
  # gem's, or nil for something that is not a plain on-disk stub.

  def self.ironruby_index_entry(stub) # :nodoc:
    return nil unless stub.is_a?(Gem::StubSpecification) && stub.loaded_from

    [stub.loaded_from, stub.default_gem?]
  end

  ##
  # A name reduced to what can be compared across "foo", "foo.rb" and
  # "foo.bar": everything before the first dot.

  def self.ironruby_name_key(name) # :nodoc:
    dot = name.index(".")
    dot ? name[0, dot] : name
  end

  ##
  # The key of the first segment of a require path, or nil when the path is
  # not one this shortcut understands (".", "..", empty).  A leading slash is
  # dropped: contains_requirable_file? File.join's the path onto each require
  # directory, which does the same.

  def self.ironruby_path_head(path) # :nodoc:
    path = path.to_s
    slash = 0
    slash += 1 while path[slash] == "/"
    stop = path.index("/", slash) || path.length
    head = path[slash, stop - slash]
    return nil if head.nil? || head.empty? || head == "." || head == ".."

    ironruby_name_key(head)
  end

  ##
  # The keys of the entries directly inside +spec+'s require directories (and
  # its extension directory), listed once per spec.  nil when they cannot be
  # listed, which callers take as "might have anything".

  def self.ironruby_top_level_names(spec) # :nodoc:
    memo = (@ironruby_top_level_names ||= {}.compare_by_identity)
    return memo[spec] if memo.key?(spec)

    memo[spec] = begin
      names = {}
      spec.full_require_paths.each do |dir|
        # A default gem's directories do not exist; asking first spares an
        # exception, which is not cheap here.
        next unless File.directory?(dir)

        Dir.children(dir).each {|entry| names[ironruby_name_key(entry)] = true }
      end
      names
    rescue StandardError
      nil
    end
  end

  ##
  # Could +spec+ have a file whose path starts with the segment +head+?

  def self.ironruby_may_contain?(spec, head) # :nodoc:
    names = ironruby_top_level_names(spec)
    names.nil? || names.include?(head)
  end

  module IronRubyPathIndex # :nodoc:
    def find_by_path(path)
      index = ironruby_path_index
      return super unless index

      key = path.to_s
      memo = instance_variable_get(:@spec_with_requirable_file)
      unless memo.key?(key)
        entry = index[:map][key]
        if entry == false
          memo[key.dup.freeze] = self.class.const_get(:NOT_FOUND)
        elsif entry
          stub = Gem.ironruby_path_index_stub(entry, key)
          if stub
            memo[key.dup.freeze] = stub
          else
            index[:map].delete(key)
          end
        end
      end

      spec = super
      ironruby_path_index_record(index, key, memo[key]) unless index[:map].key?(key)
      spec
    end

    ##
    # The installed and default stubs of one gem, by name - what Kernel#gem,
    # Gem::Dependency#to_specs and so every activation asks, once per name.
    # Upstream globs "<name>-*.gemspec" in every specification directory, reads
    # the head of each match, drops the host trees' copies of IronRuby's own
    # gems and sorts what is left.  The index remembers the resulting list of
    # gemspec files, in order, under the same stamp as find_by_path's answers,
    # and a later process makes the stubs straight from it.

    def stubs_for(name)
      return super if instance_variable_get(:@stubs)

      by_name = instance_variable_get(:@stubs_by_name)
      return by_name[name] if by_name[name]

      index = ironruby_path_index
      return super unless index

      entries = index[:names][name]
      if entries
        stubs = entries.map {|entry| Gem.ironruby_stub_for_entry(entry) }
        return by_name[name] = stubs unless stubs.include?(nil)

        index[:names].delete(name)
      end

      stubs = super
      entries = stubs.map {|stub| Gem.ironruby_index_entry(stub) }
      unless entries.include?(nil) || !@ironruby_path_index
        index[:names][name] = entries
        Gem.ironruby_save_path_index_later(index)
      end
      stubs
    rescue StandardError
      super
    end

    ##
    # Which *activated* gem has this file?
    #
    # Once any dependency is ambiguous (two installed versions satisfy it - Rails
    # has a few), RubyGems' #require asks this for every file it is given.
    # Upstream answers from the full stub list: it builds it (the scan
    # find_by_path above avoids), and then walks all of it for each new path
    # asking every stub whether it is activated - ~300 stubs times every file
    # Rails requires.  The activated ones are exactly Gem.loaded_specs, so walk
    # those, in the order the stub list would have them (by name; two activated
    # gems never share one).
    #
    # And each of them is asked only if it could have the file at all: a gem
    # whose require directories have no entry named like the path's first
    # segment cannot.  contains_requirable_file? is a handful of File.file?
    # calls behind a few hundred microseconds of Ruby, and 50 activated gems
    # times ~700 files was seconds of `require "rails"`.  The listing is taken
    # once per activated gem, so a top-level file or directory created inside
    # an activated gem afterwards is not seen here - which only means RubyGems
    # also looks among the unresolved gems before requiring the file, as it
    # does for any file no activated gem has.  The memo, and what it remembers,
    # are upstream's.

    def find_active_stub_by_path(path)
      return super if ENV["IRONRUBY_NO_GEM_CACHE"]

      memo = instance_variable_get(:@active_stub_with_requirable_file)
      stub = memo[path]
      unless stub
        head = Gem.ironruby_path_head(path)
        candidates = Gem.loaded_specs.values
        candidates = candidates.select {|spec| Gem.ironruby_may_contain?(spec, head) } if head
        candidates.sort_by!(&:name) if candidates.size > 1
        stub = candidates.find {|spec| spec.contains_requirable_file?(path) } ||
               self.class.const_get(:NOT_FOUND)
        memo[path] = stub
      end
      stub.this
    end

    def all=(specs)
      @ironruby_path_index = false
      super
    end

    def add_spec(spec)
      @ironruby_path_index = false
      super
    end

    def remove_spec(spec)
      @ironruby_path_index = false
      super
    end

    private

    def ironruby_path_index
      return @ironruby_path_index unless @ironruby_path_index.nil?

      # A record whose stubs were scanned before now cannot be vouched for by
      # a stamp taken now.
      @ironruby_path_index =
        if ENV["IRONRUBY_NO_GEM_CACHE"] || instance_variable_get(:@stubs)
          false
        else
          begin
            Gem.ironruby_load_path_index(instance_variable_get(:@dirs))
          rescue StandardError
            false
          end
        end
    end

    def ironruby_path_index_record(index, key, found)
      return unless @ironruby_path_index

      answer =
        if found.equal?(self.class.const_get(:NOT_FOUND))
          false
        elsif found.is_a?(Gem::StubSpecification) && found.loaded_from
          [found.loaded_from, found.default_gem?]
        end
      return if answer.nil?

      index[:map][key] = answer
      Gem.ironruby_save_path_index_later(index)
    rescue StandardError
      nil
    end
  end

  SpecificationRecord.prepend(IronRubyPathIndex)
end
