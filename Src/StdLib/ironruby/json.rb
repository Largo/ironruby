# MRI implements json as a C extension. IronRuby provides it in C# instead
# (Src/Libraries/Json), the same way it provides Digest, Zlib and StringIO.
load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Json'

module JSON
  # The json gem whose behaviour the C# library reproduces: 2.18.3, the one CRuby 4.0 ships. Like
  # json/version.rb it defines VERSION alone; VERSION_ARRAY, VERSION_MAJOR, VERSION_MINOR and
  # VERSION_BUILD were older gems' and CRuby 4.0's json has none of them.
  VERSION = "2.18.3"

  # json/common.rb's deprecation_warning, which the parser calls for an object that names a key twice
  # when allow_duplicate_key is not given: a warning in the deprecated category. Upstream starts
  # uplevel frames up and moves past frames inside json; the C function that parses is one frame, so
  # that is the first caller outside json - or, when the program called Parser.parse or
  # ParserConfig#parse itself, that caller's caller (nothing at the top level). The C# parse is a
  # frame here only some of the time (not once its caller is compiled), so the frame is found by
  # that rule rather than counted, and the location is written here rather than by warn's uplevel.
  def self.deprecation_warning(message, uplevel = 3) # :nodoc:
    frames = caller_locations(uplevel - 2) || []
    index = 0
    index += 1 while (frame = frames[index]) && __ir_json_frame__(frame)
    if index == 0
      # the parse was the program's own call: past the C# frame, if there is one, and its caller. A
      # library frame's label names its module in full, as CRuby 3.4's labels do.
      index += 1 if (frame = frames[index]) && frame.label =~ /\AJSON::Ext::(Parser\.parse|ParserConfig#parse)\z/
      index += 1
    end
    frame = frames[index]
    warn(frame ? "#{frame.path}:#{frame.lineno}: warning: #{message}" : "warning: #{message}", category: :deprecated)
  end

  # json/common.rb's on_mixed_keys_hash, which the generator calls for a Hash with both String and Symbol
  # keys: a GeneratorError or a deprecation warning for the first two keys whose to_s is the same
  def self.on_mixed_keys_hash(hash, do_raise)
    set = {}
    hash.each_key do |key|
      key_str = key.to_s

      if set[key_str]
        message = "detected duplicate key #{key_str.inspect} in #{hash.inspect}"
        if do_raise
          raise GeneratorError, message
        else
          deprecation_warning("#{message}.\nThis will raise an error in json 3.0 unless enabled via `allow_duplicate_key: true`")
        end
      else
        set[key_str] = true
      end
    end
  end
  private_class_method :on_mixed_keys_hash

  def self.__ir_json_frame__(frame)
    path = frame.path
    path.nil? || path == __FILE__ || path.start_with?(__dir__ + "/json/")
  end
  private_class_method :__ir_json_frame__

  # json/common.rb's create identifier, which the json/add/* files name their class under.
  def self.create_id=(new_value)
    Thread.current[:"JSON.create_id"] = new_value.dup.freeze
  end

  def self.create_id
    Thread.current[:"JSON.create_id"] || 'json_class'
  end

  # json/common.rb's JSON.dump: generate with dump_default_options, writing to an IO when given
  # one. The C# module's dump was generate under another name, so JSON.dump(obj, file) returned
  # the String and left the file empty, and a NaN raised instead of being written.
  def self.dump_default_options
    @dump_default_options ||= { max_nesting: false, allow_nan: true, script_safe: false }
  end

  def self.dump_default_options=(options)
    @dump_default_options = options
  end

  def self.dump(obj, an_io = nil, limit = nil, kwargs = nil)
    if kwargs.nil?
      if limit.nil?
        if an_io.is_a?(Hash)
          kwargs = an_io
          an_io = nil
        end
      elsif limit.is_a?(Hash)
        kwargs = limit
        limit = nil
      end
    end
    unless an_io.nil?
      if an_io.respond_to?(:to_io)
        an_io = an_io.to_io
      elsif limit.nil? && !an_io.respond_to?(:write)
        an_io, limit = nil, an_io
      end
    end
    opts = dump_default_options
    opts = opts.merge(max_nesting: limit) if limit
    opts = opts.merge(kwargs) if kwargs
    begin
      result = generate(obj, opts)
    rescue JSON::NestingError
      raise ArgumentError, "exceed depth limit"
    end
    if an_io.nil?
      result
    else
      an_io.write(result)
      an_io
    end
  end


  # MRI declares these with module_function, so "include JSON" hands them on as
  # private instance methods - which is how JSON's own test suite calls parse().
  # The C# side can only declare singleton methods, so the instance half is here.
  %i[parse load restore generate dump pretty_generate unparse pretty_unparse].each do |name|
    define_method(name) { |*args, &block| JSON.send(name, *args, &block) }
    private name
  end
end

# The json gem's generic to_json methods (generator/generator_methods): the core classes generate
# themselves, and any other object is its to_s as a JSON string. Object#to_json used to be
# JSON.generate(self), so a to_json that calls super with a State - ActiveSupport's does - went
# round JSON.generate and back into itself.
class Object
  def to_json(state = nil, *) = to_s.to_json(state)
end

[Hash, Array, String, Integer, Float, NilClass, TrueClass, FalseClass].each do |klass|
  klass.class_eval do
    def to_json(state = nil, *) = JSON.generate(self, state)
  end
end

module JSON
  ##
  # The generator's options object.
  #
  # Upstream this is JSON::Ext::Generator::State, a C struct with accessors, and
  # JSON::State is an alias for it.  It has to exist here for two reasons: a
  # Gemfile's worth of code passes a State to JSON.generate, and ActiveSupport
  # asks `options.is_a?(::JSON::State)` inside *every* to_json it defines, to
  # tell a call from JSON.generate apart from a direct one - so without the
  # constant a Rails app raises NameError from the first object it renders.
  #
  # IronRuby's generator lives in C# and takes a Hash of options, so this is that
  # Hash with the accessors upstream gives it, and #generate hands it back.
  # Upstream registers the class as JSON::Ext::Generator::State and makes
  # JSON::State the alias, and #inspect and error messages show the long name,
  # so it is defined in that place here too.
  module Ext
    module Generator
      class State
      end
    end
  end

  State = Ext::Generator::State

  class State
    ATTRIBUTES = {
      indent: "",
      space: "",
      space_before: "",
      object_nl: "",
      array_nl: "",
      as_json: false,
      allow_nan: false,
      ascii_only: false,
      script_safe: false,
      strict: false,
      max_nesting: 100,
      depth: 0,
      buffer_initial_length: 1024,
    }.freeze

    __hide_constant__ :ATTRIBUTES

    # The options are kept in one hidden Hash rather than an instance variable each: upstream's
    # State is a C struct, with no instance variables to show.
    ATTRIBUTES.each_key do |name|
      define_method(name) { @__options__[name] }
      define_method(:"#{name}=") { |value| __ir_check_frozen__; @__options__[name] = value }
    end

    # Upstream spells the predicates without the "is" and answers a boolean.
    def allow_nan? = !!@__options__[:allow_nan]
    def ascii_only? = !!@__options__[:ascii_only]
    def script_safe? = !!@__options__[:script_safe]
    def strict? = !!@__options__[:strict]

    private def allow_duplicate_key? = @__options__[:allow_duplicate_key]

    # rb_check_frozen: the options are a Hash of the State's own, which freezing the State does not freeze, so
    # every change checks the State itself - a Coder's frozen State keeps its options
    private def __ir_check_frozen__
      ::Kernel.raise ::FrozenError.new("can't modify frozen #{self.class}: #{inspect}", receiver: self) if frozen?
    end

    # Circular references are refused whenever there is a nesting limit.
    def check_circular? = !@__options__[:max_nesting].zero?

    def self.from_state(opts)
      case opts
      when self then opts
      when Hash then new(opts)
      when nil then new
      else
        opts.respond_to?(:to_hash) ? new(opts.to_hash) : new
      end
    end

    def initialize(opts = nil)
      @__options__ = ATTRIBUTES.dup
      configure(opts) if opts
    end

    def initialize_copy(other)
      super
      @__options__ = @__options__.dup
    end

    def configure(opts)
      __ir_check_frozen__
      opts = opts.to_h if !opts.is_a?(Hash) && opts.respond_to?(:to_h)
      opts.each do |key, value|
        key = key.to_sym
        @__options__[key] = value if ATTRIBUTES.key?(key) || key == :allow_duplicate_key
      end
      self
    end
    alias merge configure

    # allow_duplicate_key is kept only when it is given, as upstream's State keeps it: without it, a Hash
    # whose String and Symbol keys say the same name is a deprecation warning, not an error
    def to_h
      h = ATTRIBUTES.each_key.to_h { |name| [name, @__options__[name]] }
      h[:allow_duplicate_key] = @__options__[:allow_duplicate_key] if @__options__.key?(:allow_duplicate_key)
      h
    end
    alias to_hash to_h

    def [](name)
      name = name.to_sym
      ATTRIBUTES.key?(name) ? @__options__[name] : nil
    end

    def []=(name, value)
      __ir_check_frozen__
      @__options__[name.to_sym] = value
    end

    # cState_generate: to an IO, if one is given (nil and false are none), and then the IO is the answer
    def generate(obj, io = nil)
      json = JSON.generate(obj, to_h)
      return json unless io
      io.write(json)
      io
    end
  end

  # JSON.state is how upstream hands out the generator's state class.
  def self.state
    State
  end

  # The C# generator takes its options as a Hash; upstream's also takes a State, or anything
  # with #to_hash - a State's options were dropped.
  class << self
    alias_method :__ir_generate__, :generate
    alias_method :__ir_pretty_generate__, :pretty_generate

    def generate(obj, opts = nil)
      __ir_generate__(obj, __ir_options__(opts))
    end

    def pretty_generate(obj, opts = nil)
      __ir_pretty_generate__(obj, __ir_options__(opts))
    end

    def unparse(obj, opts = nil) = generate(obj, opts)
    def pretty_unparse(obj, opts = nil) = pretty_generate(obj, opts)

    private

    def __ir_options__(opts)
      case opts
      when nil, ::Hash then opts
      else
        if opts.is_a?(State) then opts.to_h
        elsif opts.respond_to?(:to_hash) then opts.to_hash
        else ::Kernel.raise ::TypeError, "can't convert #{opts.class} into Hash"
        end
      end
    end
  end

  GENERIC_TO_JSON = [::Object, ::Hash, ::Array, ::String, ::Integer, ::Float, ::NilClass, ::TrueClass, ::FalseClass].
    map { |klass| klass.instance_method(:to_json) }.freeze
  __hide_constant__ :GENERIC_TO_JSON

  # whether JSON::Ext::Parser.parse has been defined anew (JSON::Ext::Parser.singleton_method_added)
  PARSE_REDEFINED = [false]
  __hide_constant__ :PARSE_REDEFINED

  # json/common.rb's parsing API on top of the C# parser (JSON::Parser.parse). As upstream's, JSON.parse
  # makes object_class, array_class and create_additions on_load procs (ParserOptions.prepare), which
  # the parser calls with each value as it is completed - or, without create_additions, does what the
  # object_class and array_class procs do itself. They were a pass over the result after the
  # parse, so an on_load saw neither them nor what they made. None of these, nor JSON.load's IO and
  # blank handling, load_file, parse!, unsafe_load or Kernel#JSON, existed before.
  class << self
    def parse(source, opts = nil)
      # the parser's own fast path only while JSON::Parser is the parser: JSON.parser = another, and
      # JSON.parse, parse! and load are its parse, as upstream's call Parser.parse
      # nor for an options Hash with a default or a default proc, which can answer for keys it does not
      # have (an array_class), as only prepare's opts[:x] asks it
      if Parser.equal?(Ext::Parser) && !PARSE_REDEFINED[0] && opts.is_a?(::Hash) && !opts.default_proc && opts.default.nil? &&
          (opts.fetch(:create_additions, false) == false || !(opts[:object_class] || opts[:match_string]))
        # ParserOptions.prepare would make object_class, array_class and create_additions on_load procs;
        # the parser does what they do itself (JsonModule.Parse), without a call of a lambda for every key
        # and scalar - create_additions as __ir_create_addition__ for each object, when no object_class or
        # match_string makes its procs test anything else
        if opts.fetch(:create_additions, false) != false && opts[:symbolize_names]
          raise ArgumentError, "options :symbolize_names and :create_additions cannot be  used in conjunction"
        end
        __ir_parse__(source, opts)
      else
        opts = ParserOptions.prepare(opts) unless opts.nil?
        Parser.parse(source, opts)
      end
    end

    # ParserOptions.create_additions_proc's on_load for an object, without object_class or match_string:
    # the class it names under JSON.create_id made from it, if that class is json_creatable?, with the
    # deprecation warning when create_additions is nil (JSON.load's default)
    def __ir_create_addition__(object, create_additions) # :nodoc:
      if class_path = object[JSON.create_id]
        klass = begin
          Object.const_get(class_path)
        rescue NameError => e
          raise ArgumentError, "can't get const #{class_path}: #{e}"
        end

        if klass.respond_to?(:json_creatable?) ? klass.json_creatable? : klass.respond_to?(:json_create)
          ParserOptions.send(:create_additions_warning) if create_additions.nil?
          object = klass.json_create(object)
        end
      end
      object
    end

    def parse!(source, opts = nil)
      if opts.nil?
        parse(source, PARSE_L_OPTIONS)
      else
        parse(source, PARSE_L_OPTIONS.merge(opts))
      end
    end

    def load_file(filespec, opts = nil)
      parse(::File.read(filespec, encoding: ::Encoding::UTF_8), opts)
    end

    def load_file!(filespec, opts = nil)
      parse!(::File.read(filespec, encoding: ::Encoding::UTF_8), opts)
    end

    # json/common.rb's load and unsafe_load: the proc is the parser's on_load, and the defaults are
    # upstream's - JSON.load's create_additions is nil, which makes the objects a document names
    # under JSON.create_id with a deprecation warning, as upstream's does. They were a pass over the
    # result after the parse, with create_additions false.
    def unsafe_load(source, proc = nil, options = nil)
      opts = if options.nil?
        if proc && proc.is_a?(Hash)
          options, proc = proc, nil
          options
        else
          _unsafe_load_default_options
        end
      else
        _unsafe_load_default_options.merge(options)
      end

      unless source.is_a?(String)
        if source.respond_to? :to_str
          source = source.to_str
        elsif source.respond_to? :to_io
          source = source.to_io.read
        elsif source.respond_to?(:read)
          source = source.read
        end
      end

      if opts[:allow_blank] && (source.nil? || source.empty?)
        source = 'null'
      end

      if proc
        opts = opts.dup
        opts[:on_load] = proc.to_proc
      end

      parse(source, opts)
    end

    def load(source, proc = nil, options = nil)
      if proc && options.nil? && proc.is_a?(Hash)
        options = proc
        proc = nil
      end

      opts = if options.nil?
        if proc && proc.is_a?(Hash)
          options, proc = proc, nil
          options
        else
          _load_default_options
        end
      else
        _load_default_options.merge(options)
      end

      unless source.is_a?(String)
        if source.respond_to? :to_str
          source = source.to_str
        elsif source.respond_to? :to_io
          source = source.to_io.read
        elsif source.respond_to?(:read)
          source = source.read
        end
      end

      if opts[:allow_blank] && (source.nil? || source.empty?)
        source = 'null'
      end

      if proc
        opts = opts.dup
        opts[:on_load] = proc.to_proc
      end

      parse(source, opts)
    end

    # json/common.rb: load, with a warning in the deprecated category
    def restore(...)
      warn "JSON.restore is deprecated and will be removed in json 3.0.0, just use JSON.load", uplevel: 1, category: :deprecated
      load(...)
    end

    private

    # json/common.rb: an accessor that warns, in the deprecated category, and one without the warning
    # for the library's own use
    def deprecated_singleton_attr_accessor(*attrs)
      attrs.each do |attr|
        singleton_class.class_eval <<~RUBY, __FILE__, __LINE__ + 1
          def #{attr}
            warn "JSON.#{attr} is deprecated and will be removed in json 3.0.0", uplevel: 1, category: :deprecated
            @#{attr}
          end

          def #{attr}=(val)
            warn "JSON.#{attr}= is deprecated and will be removed in json 3.0.0", uplevel: 1, category: :deprecated
            @#{attr} = val
          end

          def _#{attr}
            @#{attr}
          end
        RUBY
      end
    end
  end

  # json/ext.rb's parser classes. JSON::Parser is JSON::Ext::Parser, which keeps the source and a
  # ParserConfig made from the options; JSON::Ext::Parser.parse and ParserConfig, which are C
  # upstream, are C# (Src/Libraries/Json). None of these existed.
  module Ext
    class Parser
      define_singleton_method(:parse, ParserMethods::Parser.instance_method(:parse))

      # JSON.parse's fast path does what this parse does; a parse defined in its place (not only a class
      # put in its place, JSON.parser=) ends it, so JSON.parse calls that parse, as upstream's always does
      def self.singleton_method_added(name)
        PARSE_REDEFINED[0] = true if name == :parse
        super
      end
      private_class_method :singleton_method_added

      def initialize(source, opts = nil)
        @source = source
        @config = Config.new(opts)
      end

      def source
        @source.dup
      end

      def parse
        @config.parse(@source)
      end
    end

    Parser::Config = ParserConfig
    remove_const :ParserMethods
  end

  class << self
    # json/common.rb: the parser class, JSON::Parser
    attr_reader :parser

    def parser=(parser) # :nodoc:
      @parser = parser
      remove_const :Parser if const_defined?(:Parser, false)
      const_set :Parser, parser
    end
  end
  self.parser = Ext::Parser

  # json/common.rb's constants and classes, as the gem defines them (none of them existed):
  # JSON::NaN, Infinity and MinusInfinity, which the parser makes for NaN, Infinity and -Infinity under
  # allow_nan; JSON_LOADED, which json/ext.rb sets; GenericObject, autoloaded from
  # json/generic_object (which needs ostruct).
  NaN           = Float::NAN
  Infinity      = Float::INFINITY
  MinusInfinity = -Infinity
  JSON_LOADED = true unless defined?(::JSON::JSON_LOADED)
  autoload :GenericObject, 'json/generic_object'

  # json/common.rb: JSON.unsafe_load's and JSON.load's defaults
  deprecated_singleton_attr_accessor :unsafe_load_default_options

  @unsafe_load_default_options = {
    :max_nesting      => false,
    :allow_nan        => true,
    :allow_blank      => true,
    :create_additions => true,
  }

  deprecated_singleton_attr_accessor :load_default_options

  @load_default_options = {
    :allow_nan        => true,
    :allow_blank      => true,
    :create_additions => nil,
  }

  # json/common.rb: JSON.parse!'s defaults
  PARSE_L_OPTIONS = {
    max_nesting: false,
    allow_nan: true,
  }.freeze
  private_constant :PARSE_L_OPTIONS

  # json/common.rb's ParserOptions: object_class, array_class and create_additions as on_load procs.
  module ParserOptions # :nodoc:
    class << self
      def prepare(opts)
        if opts[:object_class] || opts[:array_class]
          opts = opts.dup
          on_load = opts[:on_load]

          on_load = object_class_proc(opts[:object_class], on_load) if opts[:object_class]
          on_load = array_class_proc(opts[:array_class], on_load) if opts[:array_class]
          opts[:on_load] = on_load
        end

        if opts.fetch(:create_additions, false) != false
          opts = create_additions_proc(opts)
        end

        opts
      end

      private

      def object_class_proc(object_class, on_load)
        ->(obj) do
          if Hash === obj
            object = object_class.new
            obj.each { |k, v| object[k] = v }
            obj = object
          end
          on_load.nil? ? obj : on_load.call(obj)
        end
      end

      def array_class_proc(array_class, on_load)
        ->(obj) do
          if Array === obj
            array = array_class.new
            obj.each { |v| array << v }
            obj = array
          end
          on_load.nil? ? obj : on_load.call(obj)
        end
      end

      def create_additions_proc(opts)
        if opts[:symbolize_names]
          raise ArgumentError, "options :symbolize_names and :create_additions cannot be  used in conjunction"
        end

        opts = opts.dup
        create_additions = opts.fetch(:create_additions, false)
        on_load = opts[:on_load]
        object_class = opts[:object_class] || Hash

        opts[:on_load] = ->(object) do
          case object
          when String
            opts[:match_string]&.each do |pattern, klass|
              if match = pattern.match(object)
                create_additions_warning if create_additions.nil?
                object = klass.json_create(object)
                break
              end
            end
          when object_class
            if opts[:create_additions] != false
              if class_path = object[JSON.create_id]
                klass = begin
                  Object.const_get(class_path)
                rescue NameError => e
                  raise ArgumentError, "can't get const #{class_path}: #{e}"
                end

                if klass.respond_to?(:json_creatable?) ? klass.json_creatable? : klass.respond_to?(:json_create)
                  create_additions_warning if create_additions.nil?
                  object = klass.json_create(object)
                end
              end
            end
          end

          on_load.nil? ? object : on_load.call(object)
        end

        opts
      end

      def create_additions_warning
        JSON.deprecation_warning "JSON.load implicit support for `create_additions: true` is deprecated " \
          "and will be removed in 3.0, use JSON.unsafe_load or explicitly " \
          "pass `create_additions: true`"
      end
    end
  end

  # json/common.rb's Fragment: a piece of JSON written as it is; the generator writes a Fragment's
  # json, as it writes what any object's to_json answers.
  Fragment = Struct.new(:json) do
    def initialize(json)
      unless string = String.try_convert(json)
        raise TypeError, " no implicit conversion of #{json.class} into String"
      end

      super(string)
    end

    def to_json(state = nil, *)
      json
    end
  end

  # json/common.rb's Coder: a strict generator State, its as_json the block, and a ParserConfig made
  # from the same options.
  class Coder
    def initialize(options = nil, &as_json)
      if options.nil?
        options = { strict: true }
      else
        options = options.dup
        options[:strict] = true
      end
      options[:as_json] = as_json if as_json

      @state = State.new(options).freeze
      @parser_config = Ext::Parser::Config.new(ParserOptions.prepare(options)).freeze
    end

    def dump(object, io = nil)
      @state.generate(object, io)
    end
    alias_method :generate, :dump

    def load(source)
      @parser_config.parse(source)
    end
    alias_method :parse, :load

    def load_file(path)
      load(File.read(path, encoding: Encoding::UTF_8))
    end
  end

  # The decimal_class of JSON.parse, given a Float literal's text, as upstream's parser makes it:
  # Kernel#BigDecimal for BigDecimal, else the class's try_convert, its new, or the Kernel method
  # named after it (Rational).
  def self.__ir_decimal__(decimal_class, text)
    if defined?(::BigDecimal) && decimal_class == ::BigDecimal
      ::Kernel.BigDecimal(text)
    elsif decimal_class.respond_to?(:try_convert)
      decimal_class.try_convert(text)
    elsif decimal_class.respond_to?(:new)
      decimal_class.new(text)
    elsif decimal_class.is_a?(::Class) && ::Kernel.respond_to?(decimal_class.name, true)
      ::Kernel.send(decimal_class.name, text)
    else
      ::Kernel.raise ::ArgumentError, "can't create a #{decimal_class} from a JSON number"
    end
  end

  # Called by the C# generator for an object that is not exactly one of the core classes, the
  # way the json gem calls obj.to_json(state) for one: the String the object's own to_json makes,
  # or nil when its to_json is one of the generic ones above: a subclass of a core class is then
  # written as that class, and anything else as its to_s.
  def self.__ir_to_json__(obj, options, depth)
    to_json = begin
      ::Kernel.instance_method(:method).bind_call(obj, :to_json)
    rescue ::NameError
      return nil
    end
    return nil if GENERIC_TO_JSON.include?(to_json.unbind)
    # A to_json of a core subclass that calls super - HashWithIndifferentAccess and SafeBuffer under
    # ActiveSupport - comes back to JSON.generate with the same object; the gem then writes it as its
    # core class, and so does the C# writer when this answers nil for it.
    active = (::Thread.current[:__ir_json_to_json_active__] ||= {}.compare_by_identity)
    return nil if active.key?(obj)
    state = State.new(options)
    state.depth = depth
    active[obj] = true
    begin
      result = obj.to_json(state)
    ensure
      active.delete(obj)
    end
    unless result.is_a?(::String)
      ::Kernel.raise ::TypeError, "wrong argument type #{result.class} (expected String)"
    end
    result
  end

end

module Kernel
  private

  # json/common.rb's Kernel#JSON, #j and #jj
  def JSON(object, *args)
    if object.is_a?(::String)
      ::JSON.parse(object, args.first)
    elsif object.respond_to?(:to_str)
      ::JSON.parse(object.to_str, args.first)
    else
      ::JSON.generate(object, args.first)
    end
  end

  def j(*objs)
    objs.each { |obj| puts ::JSON.generate(obj, allow_nan: true, max_nesting: false) }
    nil
  end

  def jj(*objs)
    objs.each { |obj| puts ::JSON.pretty_generate(obj, allow_nan: true, max_nesting: false) }
    nil
  end
end
