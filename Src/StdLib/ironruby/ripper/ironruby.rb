# frozen_string_literal: true

# What ripper.so is to CRuby: the Ripper class itself, a parser that reports
# what it parses by calling on_* methods on itself - one per scanner event (a
# token) and one per parser event (a grammar rule's action) - in the order
# CRuby's LALR parser dispatches them. CRuby's lib/ripper/*.rb (core, lexer,
# filter, sexp) run on top of this unchanged; everything that uses Ripper's
# event API (Ripper::SexpBuilder, Ripper::Lexer, YARD, rdoc) subclasses it.
#
# prism does the actual parsing, through two primitives in
# Src/Libraries/Ripper/RipperOps.cs:
#
#   Ripper.__lex__    prism's token stream, each token with the MRI lexer state
#                     it left behind, in the order prism scanned it
#   Ripper.__parse__  prism's tree as plain hashes, plus its syntax errors
#
# Ripper::Scanner (ripper/ironruby/scanner.rb) turns the first into Ripper's
# scanner events; Ripper::Dispatcher (ripper/ironruby/dispatcher.rb) walks the
# second, dispatching the parser events MRI's grammar would and interleaving
# the scanner events with them where MRI's parser would have read each token.

load_assembly 'IronRuby.Libraries', 'IronRuby.StandardLibrary.Ripper'

class Ripper
  Version = '0.1.0'

  # The parser events and how many arguments each takes, in CRuby 4.0's order.
  PARSER_EVENT_TABLE = {
    BEGIN: 1, END: 1, alias: 2, alias_error: 2, aref: 2, aref_field: 2, arg_ambiguous: 1,
    arg_paren: 1, args_add: 2, args_add_block: 2, args_add_star: 2, args_forward: 0,
    args_new: 0, array: 1, aryptn: 4, assign: 2, assign_error: 2, assoc_new: 2,
    assoc_splat: 1, assoclist_from_args: 1, bare_assoc_hash: 1, begin: 1, binary: 3,
    block_var: 2, blockarg: 1, bodystmt: 4, brace_block: 2, break: 1, call: 3, case: 2,
    class: 3, class_name_error: 2, command: 2, command_call: 4, const_path_field: 2,
    const_path_ref: 2, const_ref: 1, def: 3, defined: 1, defs: 5, do_block: 2, dot2: 2,
    dot3: 2, dyna_symbol: 1, else: 1, elsif: 3, ensure: 1, excessed_comma: 0, fcall: 1,
    field: 3, fndptn: 4, for: 3, hash: 1, heredoc_dedent: 2, hshptn: 3, if: 3, if_mod: 2,
    ifop: 3, in: 3, kwrest_param: 1, lambda: 2, magic_comment: 2, massign: 2,
    method_add_arg: 2, method_add_block: 2, mlhs_add: 2, mlhs_add_post: 2,
    mlhs_add_star: 2, mlhs_new: 0, mlhs_paren: 1, module: 2, mrhs_add: 2,
    mrhs_add_star: 2, mrhs_new: 0, mrhs_new_from_args: 1, next: 1, nokw_param: 1,
    opassign: 3, operator_ambiguous: 2, param_error: 2, params: 7, paren: 1,
    parse_error: 1, program: 1, qsymbols_add: 2, qsymbols_new: 0, qwords_add: 2,
    qwords_new: 0, redo: 0, regexp_add: 2, regexp_literal: 2, regexp_new: 0, rescue: 4,
    rescue_mod: 2, rest_param: 1, retry: 0, return: 1, return0: 0, sclass: 2,
    stmts_add: 2, stmts_new: 0, string_add: 2, string_concat: 2, string_content: 0,
    string_dvar: 1, string_embexpr: 1, string_literal: 1, super: 1, symbol: 1,
    symbol_literal: 1, symbols_add: 2, symbols_new: 0, top_const_field: 1,
    top_const_ref: 1, unary: 2, undef: 1, unless: 3, unless_mod: 2, until: 2,
    until_mod: 2, var_alias: 2, var_field: 1, var_ref: 1, vcall: 1, void_stmt: 0,
    when: 3, while: 2, while_mod: 2, word_add: 2, word_new: 0, words_add: 2,
    words_new: 0, xstring_add: 2, xstring_literal: 1, xstring_new: 0, yield: 1,
    yield0: 0, zsuper: 0,
  }

  # The scanner events. Not frozen: ripper/lexer.rb adds :ignored_sp, as it does
  # to CRuby's.
  SCANNER_EVENT_TABLE = {
    CHAR: 1, __end__: 1, backref: 1, backtick: 1, comma: 1, comment: 1, const: 1,
    cvar: 1, embdoc: 1, embdoc_beg: 1, embdoc_end: 1, embexpr_beg: 1, embexpr_end: 1,
    embvar: 1, float: 1, gvar: 1, heredoc_beg: 1, heredoc_end: 1, ident: 1,
    ignored_nl: 1, imaginary: 1, int: 1, ivar: 1, kw: 1, label: 1, label_end: 1,
    lbrace: 1, lbracket: 1, lparen: 1, nl: 1, op: 1, period: 1, qsymbols_beg: 1,
    qwords_beg: 1, rational: 1, rbrace: 1, rbracket: 1, regexp_beg: 1, regexp_end: 1,
    rparen: 1, semicolon: 1, sp: 1, symbeg: 1, symbols_beg: 1, tlambda: 1, tlambeg: 1,
    tstring_beg: 1, tstring_content: 1, tstring_end: 1, words_beg: 1, words_sep: 1,
  }

  # MRI's lexer states (enum lex_state_e).
  # (These are CRuby's C constants; its lib/ripper/*.rb use them.)
  EXPR_BEG     = 1 << 0
  EXPR_END     = 1 << 1
  EXPR_ENDARG  = 1 << 2
  EXPR_ENDFN   = 1 << 3
  EXPR_ARG     = 1 << 4
  EXPR_CMDARG  = 1 << 5
  EXPR_MID     = 1 << 6
  EXPR_FNAME   = 1 << 7
  EXPR_DOT     = 1 << 8
  EXPR_CLASS   = 1 << 9
  EXPR_LABEL   = 1 << 10
  EXPR_LABELED = 1 << 11
  EXPR_FITEM   = 1 << 12
  EXPR_VALUE   = EXPR_BEG
  EXPR_BEG_ANY = EXPR_BEG | EXPR_MID | EXPR_CLASS
  EXPR_ARG_ANY = EXPR_ARG | EXPR_CMDARG
  EXPR_END_ANY = EXPR_END | EXPR_ENDARG | EXPR_ENDFN
  EXPR_NONE    = 0

  # Bit order is the order MRI's rb_parser_lex_state_name joins the names in.
  LEX_STATE_NAMES = [
    [EXPR_BEG, 'BEG'], [EXPR_END, 'END'], [EXPR_ENDARG, 'ENDARG'], [EXPR_ENDFN, 'ENDFN'],
    [EXPR_ARG, 'ARG'], [EXPR_CMDARG, 'CMDARG'], [EXPR_MID, 'MID'], [EXPR_FNAME, 'FNAME'],
    [EXPR_DOT, 'DOT'], [EXPR_CLASS, 'CLASS'], [EXPR_LABEL, 'LABEL'],
    [EXPR_LABELED, 'LABELED'], [EXPR_FITEM, 'FITEM'],
  ].freeze
  private_constant :LEX_STATE_NAMES

  # Ripper.lex_state_name(state) -> string
  def self.lex_state_name(state)
    state = Integer(state)
    names = LEX_STATE_NAMES.select { |bit, _| (state & bit) != 0 }.map { |_, name| name }
    names.empty? ? 'NONE' : names.join('|')
  end

  TAB_WIDTH = 8
  private_constant :TAB_WIDTH

  # Takes up to +width+ columns of leading whitespace off +input+, in place, and
  # returns how many bytes that was - the dedent a `<<~` heredoc gets.
  def self.dedent_string(input, width)
    input = input.to_str
    width = Integer(width)
    column = 0
    index = 0
    while index < input.bytesize && column < width
      case input.getbyte(index)
      when 0x20
        column += 1
      when 0x09
        stop = TAB_WIDTH * (column / TAB_WIDTH + 1)
        break if stop > width
        column = stop
      else
        break
      end
      index += 1
    end
    return 0 if index == 0
    input.replace(input.byteslice(index, input.bytesize - index))
    index
  end

  # Everything a Ripper knows about the source it was made for and where its
  # parse has got to. Kept in one instance variable, out of the way of the
  # ones a subclass defines.
  class ParserState # :nodoc:
    attr_accessor :source, :filename, :start_line, :lineno, :column, :lex_state,
                  :token, :parsing, :parsed, :error, :end_seen, :encoding,
                  :yydebug, :debug_output

    def initialize(source, filename, start_line)
      @source = source
      @filename = filename
      @start_line = start_line
      @parsing = false
      @parsed = false
      @error = false
      @end_seen = false
      @yydebug = false
      @debug_output = $stderr
      @encoding = source.is_a?(String) ? source.encoding : Encoding::UTF_8
    end
  end

  # Ripper.new(src, filename = "(ripper)", lineno = 1)
  #
  # +src+ is a String, or anything that answers #gets.
  def initialize(src, filename = nil, lineno = nil)
    if src.is_a?(String)
      source = src
    elsif src.respond_to?(:gets)
      source = src
    else
      source = String.try_convert(src) or
        raise TypeError, "no implicit conversion of #{src.nil? ? 'nil' : src.class} into String"
    end
    filename = filename.nil? ? '(ripper)' : String.try_convert(filename) ||
      raise(TypeError, "no implicit conversion of #{filename.class} into String")
    lineno = lineno.nil? ? 1 : Integer(lineno)
    @__ripper = ParserState.new(source, filename, lineno)
  end

  # Starts the parse; returns the value of the on_program event.
  def parse
    state = __ripper_state
    raise RuntimeError, 'Ripper#parse is not reentrant' if state.parsing

    state.parsing = true
    begin
      if state.parsed
        # A second parse finds the input used up, as MRI's does.
        state.lineno = state.start_line
        state.column = 0
        list = __send__(:on_stmts_add, __send__(:on_stmts_new), __send__(:on_void_stmt))
        return __send__(:on_program, list)
      end
      source = __ripper_read_source(state)
      Dispatcher.new(self, state, source).run
    ensure
      state.parsing = false
      state.parsed = true
      state.lineno = nil
      state.column = nil
      state.lex_state = nil
      state.token = nil
    end
  end

  # The line of the current parse position (nil outside a parse).
  def lineno
    __ripper_state.lineno
  end

  # The column, in bytes, of the current parse position (nil outside a parse).
  def column
    __ripper_state.column
  end

  # The lexer state at the current parse position (nil outside a parse).
  def state
    __ripper_state.lex_state
  end

  # The text of the current token (nil outside a parse).
  def token
    __ripper_state.token
  end

  def filename
    __ripper_state.filename
  end

  def encoding
    __ripper_state.encoding
  end

  def end_seen?
    __ripper_state.end_seen
  end

  def error?
    __ripper_state.error
  end

  def yydebug
    __ripper_state.yydebug
  end

  def yydebug=(flag)
    __ripper_state.yydebug = flag
  end

  def debug_output
    __ripper_state.debug_output
  end

  def debug_output=(output)
    __ripper_state.debug_output = output
  end

  # Object#inspect, without the parser's own state.
  def inspect
    base = Kernel.instance_method(:to_s).bind_call(self)
    ivars = instance_variables - [:@__ripper]
    return base if ivars.empty?
    base.chomp('>') + ' ' +
      ivars.map { |name| "#{name}=#{instance_variable_get(name).inspect}" }.join(', ') + '>'
  end

  private

  def dedent_string(input, width)
    Ripper.dedent_string(input, width)
  end

  def __ripper_state
    @__ripper or raise ArgumentError, 'method called for uninitialized object'
  end

  def __ripper_read_source(state)
    source = state.source
    unless source.is_a?(String)
      text = +''
      while (line = source.gets)
        text << line
      end
      source = text
    end
    source = Ripper.__source_with_magic_encoding(source)
    state.encoding = source.encoding
    source
  end

  # Ripper reports its tokens in the encoding the source says it is in, which
  # for a file read as UTF-8 is what its magic comment names.
  MAGIC_ENCODING = /\A[ \t\v]*\#.*coding[:=][ \t]*([A-Za-z0-9_-]+)/
  private_constant :MAGIC_ENCODING

  def self.__source_with_magic_encoding(src) # :nodoc:
    lines = src.lines
    line = lines[0]
    line = lines[1] if line && line.start_with?('#!') && !(MAGIC_ENCODING =~ line)
    match = line && MAGIC_ENCODING.match(line)
    return src unless match
    begin
      src.dup.force_encoding(match[1])
    rescue ArgumentError
      src
    end
  end
end

require 'ripper/ironruby/scanner'
require 'ripper/ironruby/dispatcher'
