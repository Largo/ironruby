# ARGF - the files named on the command line read as though they were one
# stream, or standard input when there are none.  CRuby implements it in C
# (argf.c); this is the same object built on File and IO.
#
# Two pieces of state carry most of the behaviour:
#
#   @__current__   the IO being read.  It is *kept* after it has been read to the
#              end and closed, because ARGF.file and ARGF.filename go on
#              answering for the file that was read last.
#   @__spent__     the current file has nothing more to give, so the next read has
#              to move on.  Separate from @__current__.closed? because the file is
#              only closed when it is left behind.
#
# ARGV is consumed as files are opened - ARGF.argv is the same array, and what
# it holds is what is still to come.

ARGF_CLASS = Class.new do
  include Enumerable

  def initialize(*argv)
    @__argv__ = argv
    @__current__ = nil
    @__current_name__ = nil
    @__started__ = false      # a first file has been taken (so an empty ARGV means "done", not "stdin")
    @__ended__ = false        # there is nothing left to open
    @__spent__ = true
    @__lineno__ = 0
    @__global__ = false       # the ARGF, whose line number $. = sets (see __lineno__)
    @__binmode__ = false
    @__external__ = nil
    @__internal__ = nil
    @__inplace__ = nil
    @__output__ = nil
    @__saved_stdout__ = nil
    @__backup_name__ = nil
  end

  # MRI's argf_initialize_copy: the copy reads from where the original is, but has its own
  # ARGV to go on with, and its own line number.
  def initialize_copy(original)
    super
    @__argv__ = @__argv__.dup
    @__lineno__ = __lineno__
    @__global__ = false
    self
  end
  private :initialize_copy

  def argv
    @__argv__
  end

  def to_s
    "ARGF"
  end
  alias_method :inspect, :to_s

  # ---- the current file ----

  def file
    open_first
    @__current__
  end
  alias_method :to_io, :file

  def filename
    open_first
    @__current_name__
  end
  alias_method :path, :filename
  # What $FILENAME reads (SpecialGlobalVariableInfo): MRI's $FILENAME takes ARGF's current file
  # name directly, so a #filename redefined on ARGF or its class does not change it (#138).
  alias_method :__ir_filename__, :filename
  private :__ir_filename__

  def fileno
    open_first
    raise ArgumentError, "no stream" if @__current__.nil? || @__current__.closed?
    @__current__.fileno
  end
  alias_method :to_i, :fileno

  def closed?
    open_first
    @__current__.nil? || @__current__.closed?
  end

  def close
    open_first
    unless @__current__.nil? || @__current__.closed? || @__current__.equal?($stdin)
      @__current__.close
    end
    # the in-place output stays $stdout (see start_inplace)
    @__spent__ = true
    self
  end

  # Abandons the rest of the current file.  Doing it twice in a row, or before
  # anything has been read, is not an error - it simply has nothing to skip.
  def skip
    return self if @__spent__
    leave_current
    self
  end

  # These four work on the current file, opening the first one - or the next, when the current
  # one has been read to its end - as MRI's next_argv does before each of them.
  def rewind
    raise ArgumentError, "no stream to rewind" unless prepare_current
    # MRI's argf_rewind (and rb_io_rewind for ARGF's own file): the line number goes back by
    # what was read of this file; $. is left as it was
    self.__lineno__ = __lineno__ - @__current__.lineno
    @__current__.rewind
  end

  def pos
    raise ArgumentError, "no stream to tell" unless prepare_current
    @__current__.pos
  end
  alias_method :tell, :pos

  def pos=(position)
    raise ArgumentError, "no stream to set position" unless prepare_current
    @__current__.pos = position
  end

  def seek(amount, whence = IO::SEEK_SET)
    raise ArgumentError, "no stream to seek" unless prepare_current
    @__current__.seek(amount, whence)
  end

  # ARGF.eof? is the end of the *current* file, not of the whole stream: with
  # two files it is true twice.  So it opens a first file if none is open yet,
  # but never steps over one that has been read to the end.
  def eof?
    # MRI's argf_eof starts with next_argv: after ARGF.skip or ARGF.close that is the next file
    open_next if @__spent__ && !@__ended__
    raise IOError, "closed stream" if @__current__.nil? || @__current__.closed?
    @__current__.eof?
  end
  alias_method :eof, :eof?

  def lineno
    __lineno__
  end

  # MRI's argf_set_lineno sets this ARGF's last_lineno, which is $. only for ARGF itself. The
  # value is NUM2INT'd first, for a copy as for ARGF (`lineno = 2.7` is 2, a String a TypeError).
  def lineno=(value)
    n = __lineno_int__(value)
    self.__lineno__ = n
    $. = n if @__global__
    value
  end

  # The line number. ARGF's own lives with $. in the runtime (MRI's ARGF.lineno, which an
  # assignment to $. sets as well); a copy's is its own.
  def __lineno__
    @__global__ ? __ir_argf_lineno__ : @__lineno__
  end

  def __lineno__=(value)
    if @__global__
      self.__ir_argf_lineno__ = value
    else
      @__lineno__ = value
    end
  end
  # MRI's NUM2INT: an Integer within an int's range, a Float truncated, nil a TypeError of its
  # own, anything else what an implicit #to_int answers.
  def __lineno_int__(value)
    if ::Integer === value
      n = value
    elsif ::Float === value
      if value.nan? || value.infinite? || value < -9223372036854775808.0 || value >= 9223372036854775808.0
        text = value.nan? ? "NaN" : (value.infinite? ? (value > 0 ? "Inf" : "-Inf") : ("%-.10g" % value))
        raise ::RangeError, "float #{text} out of range of integer"
      end
      n = value.truncate
    elsif ::NilClass === value
      raise ::TypeError, "no implicit conversion from nil to integer"
    else
      unless __ir_responds_to__(value, :to_int)
        raise ::TypeError, "no implicit conversion of #{__ir_conversion_result_name__(value)} into Integer"
      end
      n = __ir_int_result__(value, value.__send__(:to_int))
    end
    unless n.between?(-0x8000000000000000, 0x7fffffffffffffff)
      raise ::RangeError, "bignum too big to convert into 'long'"
    end
    raise ::RangeError, "integer #{n} too big to convert to 'int'" if n > 0x7fffffff
    raise ::RangeError, "integer #{n} too small to convert to 'int'" if n < -0x80000000
    n
  end
  private :__lineno__, :__lineno__=, :__lineno_int__

  # ---- reading ----

  def __ir_gets__(*args)
    # counted before there is anything to read: at the end too, as MRI's argf_getline does
    positional = args.last.is_a?(Hash) ? args.size - 1 : args.size
    raise ArgumentError, "wrong number of arguments (given #{positional}, expected 0..2)" if positional > 2
    return nil unless prepare_read
    # chomp: arrives here as a trailing positional Hash (through the C# alias); IO#gets takes
    # no Hash positionally, so hand it back as keywords
    line = args.last.is_a?(Hash) ? @__current__.gets(*args[0...-1], **args.last) : @__current__.gets(*args)
    count_line(line)
  end

  def __ir_readline__(*args)
    line = __ir_gets__(*args)
    raise EOFError, "end of file reached" if line.nil?
    line
  end

  # These are C# (Kernel#__ir_argf_gets__ and friends) so that the line lands in
  # the caller's $_, as it does in MRI.
  alias_method :gets, :__ir_argf_gets__
  alias_method :readline, :__ir_argf_readline__
  public :gets, :readline

  # MRI's rb_io_readlines and rb_io_each_line refuse a limit of 0, which would read empty lines
  # for ever; the arguments are read as extract_getline_args reads them: one is the separator
  # unless it is not a String (or nil), two are the separator and the limit. The limit is
  # converted here, once, and the arguments answered carry the Integer, so that the
  # #gets of every line does not call its #to_int again (MRI converts it once a file).
  def __argf_check_limit__(args, name)
    n = args.last.is_a?(::Hash) ? args.size - 1 : args.size
    at = case n
         when 1 then (args[0].nil? || args[0].respond_to?(:to_str)) ? nil : 0
         when 2 then 1
         end
    return args if at.nil? || args[at].nil?
    # rb_to_int: a TypeError when there is no #to_int (a Symbol), and a private one is called
    limit = args[at]
    unless ::Integer === limit
      unless __ir_responds_to__(limit, :to_int)
        ::Kernel.raise(::TypeError, "no implicit conversion of #{__ir_conversion_result_name__(limit)} into Integer")
      end
      converted = limit.__send__(:to_int)
      unless ::Integer === converted
        ::Kernel.raise(::TypeError,
          "can't convert #{limit.class} to Integer (#{limit.class}#to_int gives #{__ir_message_type_name__(converted)})")
      end
      limit = converted
    end
    raise ::ArgumentError, "invalid limit: 0 for #{name}" if limit == 0
    args = args.dup
    args[at] = limit
    args
  end
  private :__argf_check_limit__

  def readlines(*args)
    args = __argf_check_limit__(args, "readlines")
    result = []
    while (line = gets(*args))
      result << line
    end
    result
  end
  alias_method :to_a, :readlines

  def each_line(*args)
    return to_enum(__callee__, *args) unless block_given?
    args = __argf_check_limit__(args, "each_line")
    while (line = gets(*args))
      yield line
    end
    self
  end
  alias_method :each, :each_line

  def each_byte
    return to_enum(:each_byte) unless block_given?
    while (byte = getbyte)
      yield byte
    end
    self
  end

  def each_char
    return to_enum(:each_char) unless block_given?
    while (char = getc)
      yield char
    end
    self
  end

  def each_codepoint
    return to_enum(:each_codepoint) unless block_given?
    each_char { |char| yield char.ord }
    self
  end

  def getc
    return nil unless prepare_read
    @__current__.getc
  end

  def getbyte
    return nil unless prepare_read
    @__current__.getbyte
  end

  def readchar
    char = getc
    raise EOFError, "end of file reached" if char.nil?
    char
  end

  def readbyte
    byte = getbyte
    raise EOFError, "end of file reached" if byte.nil?
    byte
  end

  # read spans files; read(length) counts bytes across all of them and comes
  # back binary, the way IO#read does.  Both answer nil - not "" - once every
  # file has been read and left behind, unless they were given a buffer, which
  # comes back empty.
  def read(length = nil, buffer = nil)
    buffer = clear_buffer(buffer)

    # A file that is open but finished still answers "" rather than nothing at
    # all, which is why this asks for a current file rather than for a readable
    # one: ARGF.pos = 1000 followed by ARGF.read is "", and only a stream with
    # no files left at all is nil.
    if length.nil?
      result = nil
      while prepare_current
        chunk = @__current__.read
        result = result.nil? ? chunk : (result + chunk)
        leave_current
      end
      # nothing left at all: the buffer, emptied, when one was given (argf_read returns str)
      return buffer if result.nil?
      buffer ? buffer.replace(result) : result
    else
      length = Integer(length)
      raise ArgumentError, "negative length #{length} given" if length < 0

      result = nil
      loop do
        break unless prepare_current
        chunk = @__current__.read(length)
        if chunk.nil?
          leave_current
          next
        end
        result = result.nil? ? chunk : (result + chunk)
        length -= chunk.bytesize
        break if length <= 0
        leave_current
      end
      # nothing left at all: the buffer, emptied, when one was given (argf_read returns str)
      return buffer if result.nil?
      buffer ? buffer.replace(result) : result
    end
  end

  # readpartial and read_nonblock take from one file at a time.  Running out
  # while another file is still to come is not the end of anything, so they
  # answer "" and move on; running out on the last file is an EOFError.
  def readpartial(maxlen, buffer = nil)
    read_one(:readpartial, maxlen, buffer, {})
  end

  def read_nonblock(maxlen, buffer = nil, exception: true)
    unless exception == true || exception == false
      raise ArgumentError, "expected true or false as exception: #{exception.inspect}"
    end
    read_one(:read_nonblock, maxlen, buffer, { exception: exception })
  end

  # ---- encoding ----

  def binmode
    @__binmode__ = true
    @__external__ = Encoding::BINARY
    @__internal__ = nil
    @__current__.binmode if @__current__ && !@__current__.closed?
    self
  end

  def binmode?
    @__binmode__
  end

  # MRI's argf_encoding opens nothing: before a first file both answer the default external
  # encoding, the internal one included.
  def external_encoding
    return @__external__ if @__external__
    return Encoding.default_external if @__current__.nil?
    return @__current__.external_encoding unless @__current__.closed?
    Encoding.default_external
  end

  def internal_encoding
    return @__internal__ if @__internal__
    return Encoding.default_external if @__current__.nil?
    return @__current__.internal_encoding unless @__current__.closed?
    Encoding.default_internal
  end

  def set_encoding(external, internal = nil, **options)
    if external.is_a?(String) && internal.nil? && external.include?(":")
      external, internal = external.split(":", 2)
    end
    @__external__ = external.nil? ? nil : Encoding.find(external)
    @__internal__ = (internal.nil? || internal == "") ? nil : Encoding.find(internal)
    if @__current__ && !@__current__.closed?
      @__current__.set_encoding(*[@__external__, @__internal__].compact, **options)
    end
    self
  end

  # ---- in-place editing ----

  # MRI keeps the extension as a C string (argf_inplace_mode_get, argf_inplace_mode_set): a copy is read and a copy kept, of
  # a String or what #to_str makes one (StringValue)
  def inplace_mode
    @__inplace__ && ::String.new(@__inplace__)
  end

  def inplace_mode=(extension)
    # nil and false turn in-place editing off (argf_inplace_mode_set's RTEST); "" turns it on
    unless extension
      @__inplace__ = nil
    else
      unless extension.is_a?(::String)
        converted = ::String.try_convert(extension)
        raise ::TypeError, "no implicit conversion of #{extension.class} into String" unless converted
        extension = converted
      end
      # StringValueCStr: in an encoding whose characters are two or four bytes (UTF-16LE, UTF-32BE...)
      # a NUL character, which is not any zero byte, is "null char"; in any other a zero byte
      # is "null byte"
      if extension.encoding.name.match?(/\AUTF-(16|32)[BL]E\z/)
        nul = extension.each_char.any? { |c| c.valid_encoding? && c.ord == 0 }
        raise ::ArgumentError, "string contains null char" if nul
      elsif extension.b.include?("\0")
        raise ::ArgumentError, "string contains null byte"
      end
      @__inplace__ = ::String.new(extension)
      register_inplace_exit
    end
    self
  end
  # $-i is ARGF.inplace_mode (SpecialGlobalVariableInfo.GetInplaceMode), whatever a program makes of ARGF's own methods
  alias_method :__ir_inplace_mode__, :inplace_mode
  alias_method :__ir_set_inplace_mode__, :inplace_mode=
  private :__ir_inplace_mode__, :__ir_set_inplace_mode__

  def to_write_io
    raise IOError, "not opened for writing" unless @__output__
    @__output__
  end

  def write(*args)
    to_write_io.write(*args)
  end

  def print(*args)
    to_write_io.print(*args)
  end

  def printf(*args)
    to_write_io.printf(*args)
  end

  def putc(object)
    to_write_io.putc(object)
  end

  def puts(*args)
    to_write_io.puts(*args)
  end

  private

  # Points this ARGF at an array that already exists, so that ARGF.argv is
  # ARGV itself rather than a copy of it - what is left in it is what ARGF has
  # still to read.
  def replace_argv!(argv)
    @__argv__ = argv
    self
  end

  # This is ARGF itself: its line number is the runtime's, which $. = sets (__lineno__).
  def mark_global!
    @__global__ = true
    self
  end

  def open_first
    open_next if @__spent__ && !@__ended__ && @__current__.nil?
  end

  # Ensures there is something to read, moving through files as they run out.
  # False means every file has been read.
  def prepare_read
    loop do
      if @__spent__
        return false unless open_next
      end
      if @__current__.closed?
        @__spent__ = true
        next
      end
      return true unless @__current__.eof?
      leave_current
    end
  end

  # Opens the next file, or answers false and leaves the last one in place.
  def open_next
    # MRI's next_argv goes round again for a file it skips: a loop, not a call per file, so that
    # thousands of files that cannot be moved aside do not use up the stack
    while true
      if @__argv__.empty?
        if @__started__
          @__ended__ = true
          return false
        end
        @__started__ = true
        # MRI's argf_next_argv: standard input cannot be edited in place (rb_warn, at the caller's line)
        warn("Can't do inplace edit for stdio", uplevel: 0) if @__inplace__
        set_current($stdin, "-")
        return true
      end

      @__started__ = true
      name = @__argv__.shift
      name = name.to_path if name.respond_to?(:to_path)
      # a path, as MRI's next_argv takes it (FilePathValue): a String or what #to_str makes one,
      # and a TypeError for anything else - nil included, which String() made ""
      unless name.is_a?(::String)
        converted = ::String.try_convert(name)
        raise ::TypeError, "no implicit conversion of #{name.nil? ? "nil" : name.class} into String" unless converted
        name = converted
      end

      if name == "-"
        if @__inplace__
          # and a "-" among the files is passed over, not read
          warn("Can't do inplace edit for stdio; skipping", uplevel: 0)
          next
        end
        set_current($stdin, name)
      else
        input = open_input(name)
        # a file that could not be moved aside is skipped (start_inplace)
        next unless input
        set_current(input, name)
      end
      return true
    end
  end

  def open_input(name)
    if @__inplace__
      start_inplace(name)
    else
      File.open(name, @__binmode__ ? "rb" : "r")
    end
  end

  def set_current(io, name)
    @__current__ = io
    @__current_name__ = name
    @__spent__ = false
    io.binmode if @__binmode__ && !io.equal?($stdin)
    if @__external__ && !io.equal?($stdin)
      io.set_encoding(*[@__external__, @__internal__].compact)
    end
  end

  # Closes the current file and marks it spent, keeping it and its name for
  # ARGF.file and ARGF.filename to go on answering with.
  def leave_current
    if @__current__ && !@__current__.closed? && !@__current__.equal?($stdin)
      @__current__.close
    end
    # the in-place output stays $stdout (see start_inplace)
    @__spent__ = true
  end

  def count_line(line)
    return nil if line.nil?
    # MRI's argf_getline: $. is ARGF's line number when ARGF reads; a copy leaves it as the
    # file's own gets set it.
    self.__lineno__ = __lineno__ + 1
    $. = __lineno__ if @__global__
    line
  end

  def clear_buffer(buffer)
    return nil if buffer.nil?
    buffer = String(buffer)
    buffer.replace("")
    buffer
  end

  def read_one(operation, maxlen, buffer, options)
    buffer = clear_buffer(buffer)
    arguments = buffer ? [maxlen, buffer] : [maxlen]

    loop do
      unless prepare_current
        raise EOFError, "end of file reached"
      end

      begin
        if options.empty?
          return @__current__.send(operation, *arguments)
        else
          return @__current__.send(operation, *arguments, **options)
        end
      rescue EOFError
        leave_current
        raise EOFError, "end of file reached" if @__argv__.empty?
        return buffer ? buffer.replace("") : +""
      end
    end
  end

  # A current file, open, whether or not there is anything left in it.  The
  # partial reads must not ask whether it is at the end: on standard input that
  # waits for data, which is the one thing read_nonblock is there to avoid.
  # They find out by trying instead.
  def prepare_current
    loop do
      if @__spent__
        return false unless open_next
      end
      return true unless @__current__.closed?
      @__spent__ = true
    end
  end

  # In-place editing: the file being read is moved aside and a new one takes its name, with $stdout pointed at it until
  # the next file is opened, as MRI's next_argv does: reading a file to its end, ARGF.close and ARGF.skip leave it there,
  # so what `ruby -i -e "print ARGF.read.upcase" a b' prints after the last file is read goes to that file - restoring
  # $stdout there wrote it to the terminal and left the file empty. The last one is closed at exit.
  def start_inplace(name)
    finish_inplace
    register_inplace_exit
    if @__inplace__.empty?
      backup = name + ".ARGF-inplace"
    else
      # MRI's next_argv appends the suffix converted to the name's encoding
      # (rb_str_cat_conv_enc_opts), and its bytes when it cannot be
      begin
        backup = name + @__inplace__.encode(name.encoding)
      rescue ::EncodingError
        backup = name.dup.force_encoding(::Encoding::BINARY) << @__inplace__.b
      end
    end

    # MRI's next_argv opens the file before it moves it aside: one that cannot be opened is
    # that Errno (rb_sysopen's), not a file skipped
    File.open(name, "rb") { }
    begin
      File.delete(backup) if File.exist?(backup)
      File.rename(name, backup)
    rescue ::SystemCallError => e
      # MRI warns and goes on to the next file
      reason = e.message[/\A(.*?)(?: @ \S+)? - /m, 1] || e.message
      warn("Can't rename #{name} to #{backup}: #{reason}, skipping file", uplevel: 0)
      return nil
    end
    @__backup_name__ = @__inplace__.empty? ? backup : nil

    input = File.open(backup, @__binmode__ ? "rb" : "r")
    @__output__ = File.open(name, @__binmode__ ? "wb" : "w")
    @__saved_stdout__ = $stdout
    $stdout = @__output__
    input
  end

  # The last file's output is closed (and a backup -i made without an extension deleted) at exit, after the program's
  # own at_exit blocks, which still print into it, as MRI's ruby_finalize does after them. The global ARGF registers this
  # as the prelude creates it, before any block of the program's (they run last first); one made with ARGF.class.new
  # registers it when its in-place mode is turned on.
  def register_inplace_exit
    return if @__inplace_at_exit__
    @__inplace_at_exit__ = true
    argf = self
    at_exit { argf.__send__(:finish_inplace) }
  end

  def finish_inplace
    return unless @__output__
    $stdout = @__saved_stdout__ if @__saved_stdout__
    @__saved_stdout__ = nil
    @__output__.close unless @__output__.closed?
    @__output__ = nil
    if @__backup_name__
      File.delete(@__backup_name__) if File.exist?(@__backup_name__)
      @__backup_name__ = nil
    end
  end
end

# CRuby calls the class "ARGF.class", which is not a constant name any amount
# of const_set will accept - it names the class directly in C.  Answering it
# from the three methods that report a name is as close as Ruby gets.
class << ARGF_CLASS
  def name
    "ARGF.class"
  end
  alias_method :to_s, :name
  alias_method :inspect, :name
end

# CRuby's ARGF is native data Marshal cannot write; this one is a Ruby object, which
# Marshal.dump wrote as an instance of a class no load could find.
ARGF_CLASS.class_eval do
  def marshal_dump
    ::Kernel.raise(::TypeError, "no _dump_data is defined for class #{self.class}")
  end
  private :marshal_dump
end

# ruby -i[extension] asks for in-place editing: the runtime holds the extension as $-i
# until ARGF exists, and then $-i is ARGF.inplace_mode
inplace = $-i
Object.send(:remove_const, :ARGF) if Object.const_defined?(:ARGF, false)
ARGF = ARGF_CLASS.new
ARGF.send(:mark_global!)
ARGF.send(:replace_argv!, ARGV)
ARGF.send(:register_inplace_exit)
ARGF.inplace_mode = inplace if inplace
Object.send(:remove_const, :ARGF_CLASS)
