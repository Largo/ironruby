# frozen_string_literal: true

# Ripper's parser events, out of prism's tree.
#
# MRI's Ripper is its LALR parser with each grammar action calling a method:
# a rule's events are dispatched when the parser reduces it, and the parser
# reads a token (dispatching its scanner event, and the whitespace and comments
# in front of it) whenever it shifts one or needs one to look ahead at. Walking
# prism's tree in the order the parser reduces rules gives the parser events in
# MRI's order; what places the scanner events among them is knowing, for each
# rule, whether it is reduced as soon as its last token is shifted or only once
# the parser has read the token after it (the lookahead). That is a property of
# MRI's parse tables (ext/ripper/ripper.y as lrama builds it) and is what the
# two primitives below express:
#
#   thru(offset)  the rule ends with the token ending at +offset+ and is
#                 reduced right after it (a state with a default reduction)
#   la(offset)    the rule is reduced once the next significant token after
#                 the one ending at +offset+ has been read
#
# Each rule's action is noted next to the code that dispatches its events.
# Values flow the way they do in MRI: a token's value is whatever its scanner
# event handler returned, a rule's value whatever its parser event handler did.

class Ripper
  class Dispatcher # :nodoc:
    # Raised for a tree this dispatcher has no events for; the parse then ends
    # in a parse error rather than half-dispatched.
    class Unsupported < StandardError; end

    CALL_SAFE_NAVIGATION = 1 << 2
    CALL_VARIABLE        = 1 << 3
    CALL_ATTRIBUTE_WRITE = 1 << 4
    RANGE_EXCLUDE_END    = 1 << 2
    LOOP_BEGIN_MODIFIER  = 1 << 2

    UNARY_OPERATORS = { '!' => :!, '-@' => :-@, '+@' => :+@, '~' => :~ }.freeze

    # A squiggly heredoc with no indented line at all is dedented by INT_MAX.
    NO_DEDENT = 2147483647

    PARSER_METHODS = Hash.new { |hash, event| hash[event] = :"on_#{event}" }

    def initialize(ripper, state, source)
      @r = ripper
      @st = state
      @src = source
      scanner = Scanner.new(source, state.start_line)
      @toks = scanner.tokens
      @map = scanner.map
      @vals = []
      @cursor = 0
      @ppos = [state.start_line, 0]
      index_tokens
    end

    def run
      tree, errors = Ripper.__parse__(@src)
      if errors.empty?
        visit(tree)
      else
        dispatch_with_errors(errors)
      end
    rescue Unsupported => e
      raise if ENV['IRONRUBY_RIPPER_DEBUG']
      scan_to(@toks.size)
      @st.error = true
      ev(:parse_error, "ripper: #{e.message}")
      nil
    end

    private

    # ---- tokens ------------------------------------------------------------

    def index_tokens
      @start_idx = {}
      @end_idx = {}
      @toks.each_with_index do |token, index|
        @start_idx[token.start] ||= index
        next if token.length == 0
        finish = token.end_offset
        @end_idx[finish] = index if @end_idx[finish].nil? || index > @end_idx[finish]
      end

      @next_sig = Array.new(@toks.size + 1, @toks.size)
      following = @toks.size
      (@toks.size - 1).downto(0) do |index|
        @next_sig[index] = following
        following = index if @toks[index].significant
      end
      @first_sig = following

      # A heredoc's terminator is read after its body, and puts the lexer back
      # on the line that opened it.
      @heredoc_end = {}
      @heredoc_restore = {}
      @heredoc_line_end = {}
      @heredoc_content = {}
      open = []
      literals = []
      @toks.each_with_index do |token, index|
        case token.event
        when :on_heredoc_beg
          open.push(index)
          literals.push(token.value.start_with?('<<~') ? :squiggly : :other)
        when :on_heredoc_end
          literals.pop
          opener = open.pop
          next unless opener
          @heredoc_end[opener] = index
          start = @toks[opener]
          @heredoc_restore[index] = [start.line, start.column + start.length]
          @heredoc_line_end[start.line] = [token.line, token.end_offset]
        when :on_tstring_beg, :on_regexp_beg, :on_backtick, :on_embexpr_beg, :on_words_beg,
             :on_qwords_beg, :on_symbols_beg, :on_qsymbols_beg
          literals.push(:other)
        when :on_symbeg
          literals.push(:other) if token.length > 1
        when :on_tstring_end, :on_regexp_end, :on_label_end, :on_embexpr_end
          literals.pop
        when :on_tstring_content
          @heredoc_content[index] = true if literals.last == :squiggly
        when :on___end__
          @st.end_seen = true
        end
      end
    end

    # Dispatches the scanner events up to and including token +index+.
    def scan_to(index)
      last = @toks.size - 1
      index = last if index > last
      while @cursor <= index
        dispatch_token(@cursor)
        @cursor += 1
      end
    end

    def dispatch_token(index)
      token = @toks[index]
      magic_comments(token) if token.event == :on_comment
      @st.lineno = token.line
      @st.column = token.column
      @st.lex_state = token.state
      @st.token = token.value
      @vals[index] = @r.__send__(token.event, token.value)
      @ppos = position_after(index)
    end

    # Where the lexer is once it has read token +index+ - what a parser event
    # dispatched then reports as its lineno and column.
    def position_after(index)
      token = @toks[index]
      return token.position_after if token.position_after
      case token.event
      when :on_heredoc_beg
        # The lexer moves to the end of the line to read the heredoc's body.
        return [token.line, @map.line_length(token.line)]
      when :on_heredoc_end
        restore = @heredoc_restore[index]
        return restore if restore
      when :on_tstring_content
        # A string's lexer reads on into the next line before it hands over
        # the text; a `<<~` heredoc's has it one line at a time.
        return @map.position(token.end_offset) unless @heredoc_content[index]
      end
      return [token.line, token.column] if token.length == 0
      line, column = @map.position(token.end_offset - 1)
      column += 1
      if token.significant && token.value.end_with?("\n")
        # After a newline MRI peeks at the next line; on a line that opened a
        # heredoc that is the one after the terminator, and reading it leaves
        # the line number at the terminator's.
        heredoc_line, heredoc_end = @heredoc_line_end[token.line]
        line = heredoc_line if heredoc_line && heredoc_end < @src.bytesize
      end
      [line, column]
    end

    # The index of the last token of a construct that ends at +offset+; for a
    # heredoc, its terminator, which is read after the rest of its opening.
    def last_index(offset)
      index = @end_idx[offset] || last_index_before(offset)
      return -1 if index.nil?
      closing = @toks[index].event == :on_heredoc_beg ? @heredoc_end[index] : nil
      closing || index
    end

    def last_index_before(offset)
      @ends ||= @toks.each_with_index.map { |token, index| [token.end_offset, index] }
                     .select { |finish, index| @toks[index].length > 0 }.sort
      low = 0
      high = @ends.size
      while low < high
        mid = (low + high) / 2
        if @ends[mid][0] <= offset then low = mid + 1 else high = mid end
      end
      low == 0 ? nil : @ends[low - 1][1]
    end

    def next_significant(index)
      index < 0 ? @first_sig : @next_sig[index]
    end

    # The rule ending with the token that ends at +offset+ is reduced as soon
    # as that token is read.
    def thru(offset)
      scan_to(last_index(offset))
    end

    # The rule is reduced once the parser has read the next significant token.
    def la(offset)
      scan_to(next_significant(last_index(offset)))
    end

    # The value of the token starting at +offset+, dispatching it if it has not
    # been yet.
    def tok(offset)
      index = @start_idx[offset] or raise Unsupported, "no token at offset #{offset}"
      scan_to(index)
      @vals[index]
    end

    def tok_index(offset)
      @start_idx[offset] or raise Unsupported, "no token at offset #{offset}"
    end

    # A grammar action that sets the lexer state (MRI's SET_LEX_STATE in a
    # rule): the whitespace, comments and ignored newlines the lexer reads
    # before its next real token are reported with it.
    def lex_state_after(offset, state)
      index = last_index(offset) + 1
      finish = next_significant(index - 1)
      # a comment that ends the line is read before the newline it took along
      finish += 1 if finish < @toks.size && @toks[finish].event == :on_comment
      while index < finish && index < @toks.size
        @toks[index].state = state if index >= @cursor
        index += 1
      end
    end

    def ev(event, *args)
      @st.lineno, @st.column = @ppos
      @r.__send__(PARSER_METHODS[event], *args)
    end

    # ---- errors ------------------------------------------------------------

    # A source prism cannot parse: its tokens still go out, with a parse error
    # where each syntax error is, but no parser events - MRI's error recovery
    # does not match prism's closely enough for those to mean anything.
    #
    # Each error is reported where it is (MRI's parser_yyerror moves the lexer
    # to the error's location), once the token it is in has been read.
    #
    # prism reports every problem it recovers from, often several for one
    # mistake (a missing `)`, and the missing `end` after it), and puts an
    # unclosed construct's error at its opening. MRI's parser reports the
    # first point where the input cannot go on - for anything left open, the
    # end of the input, which it reports as "unexpected end-of-input" (what irb
    # looks for to tell unfinished code from wrong code) at the last token it
    # read. That one error is what is reported here, once its token is read.
    def dispatch_with_errors(errors)
      @st.error = true
      message, start, length, at_end = first_error(errors)
      if at_end
        scan_to(@toks.size)
        last = @toks.rindex(&:significant)
        @ppos = last ? position_after(last) : [@map.start_line, 0]
        @st.token = String.new
      else
        index = last_index_before(start + [length, 1].max) || @toks.size
        scan_to(index)
        @ppos = @map.position(start)
        @st.token = @src.byteslice(start, length) || ''
      end
      ev(:parse_error, message)
      scan_to(@toks.size)
      nil
    end

    UNCLOSED = /to close|a matching|to end with|meets end of file|end-of-input/

    def first_error(errors)
      size = @src.bytesize
      ranked = errors.map do |message, start, length|
        at_end = start >= size || UNCLOSED.match?(message)
        [at_end ? size : start, message.include?('unexpected') ? 0 : 1, start, message, length, at_end]
      end
      _detected, _preference, start, message, length, at_end = ranked.min_by { |detected, preference, begins| [detected, preference, begins] }
      if at_end && !message.include?('end-of-input') && !message.include?('end of file')
        message = "unexpected end-of-input; #{message}"
      end
      # the way bison words it
      message = "syntax error, #{message}" if message.start_with?('unexpected')
      [message, start, length, at_end]
    end

    # ---- magic comments ----------------------------------------------------

    # MRI's parser_magic_comment: a comment that is nothing but `name: value`
    # pairs (or an emacs -*- line) reports each pair before the comment itself.
    def magic_comments(token)
      text = token.value.b
      return if text.bytesize <= 8 || !text.include?(':')
      text = text.byteslice(1, text.bytesize - 1)
      indicator = false
      marker = text.index('-*-')
      if marker
        rest = text.byteslice(marker + 3, text.bytesize)
        closing = rest.index('-*-')
        return unless closing
        indicator = true
        base = 1 + marker + 3
        text = rest.byteslice(0, closing)
      else
        # The common case, and the only one outside an emacs -*- line: the
        # whole comment is one `name: value`.
        match = MAGIC_COMMENT.match(text) or return
        name = match[1].tr('-', '_')
        value = match[2] || match[3]
        column = token.column
        # a known name moves the lexer to its value (the quote, if quoted)
        if MAGIC_COMMENT_NAMES.include?(name.downcase)
          column += 1 + (match[2] ? match.begin(2) - 1 : match.begin(3))
        end
        @st.lineno = token.line
        @st.column = column
        @r.__send__(:on_magic_comment, name.force_encoding(token.value.encoding),
                    value.force_encoding(token.value.encoding))
        return
      end

      value_column = token.column
      pairs = []
      position = 0
      length = text.bytesize
      while position < length
        position += 1 while position < length && (text[position] =~ /[\s'":;]/)
        name_start = position
        position += 1 while position < length && text[position] !~ /[\s'":;]/
        name_end = position
        position += 1 while position < length && text[position] =~ /\s/
        break if position >= length
        if text[position] != ':'
          return unless indicator
          next
        end
        position += 1
        position += 1 while position < length && text[position] =~ /\s/
        break if position >= length
        value_start = position
        if text[position] == '"'
          position += 1
          value_begin = position
          while position < length && text[position] != '"'
            position += 1 if text[position] == '\\'
            position += 1
          end
          value_end = position
          position += 1 if position < length
        else
          value_begin = position
          position += 1 while position < length && text[position] !~ /["; \t\n\v\f\r]/
          value_end = position
        end
        if indicator
          position += 1 while position < length && text[position] =~ /[;\s]/
        else
          position += 1 while position < length && text[position] =~ /\s/
          return if position < length
        end
        name = text.byteslice(name_start, name_end - name_start).tr('-', '_')
        value = text.byteslice(value_begin, value_end - value_begin)
        if MAGIC_COMMENT_NAMES.include?(name.downcase)
          value_column = token.column + base + value_start
        end
        pairs << [name, value, value_column]
      end
      pairs.each do |name, value, column|
        @st.lineno = token.line
        @st.column = column
        @r.__send__(:on_magic_comment, name, value)
      end
    end

    MAGIC_COMMENT_NAMES = %w[coding encoding frozen_string_literal shareable_constant_value warn_indent].freeze

    # name: value, or name: "value", and nothing else.
    MAGIC_COMMENT = /\A[\s'":;]*([^\s'":;]+)\s*:\s*(?:"((?:\\.|[^"\\])*)"?|([^"\s;]+))\s*\z/n

    # ---- helpers -----------------------------------------------------------

    def visit(node)
      return nil if node.nil?
      name = VISITORS[node['type']]
      raise Unsupported, "no events for prism #{node['type']}" unless name
      __send__(name, node)
    end

    VISITORS = Hash.new do |hash, type|
      method = :"visit_#{type}"
      hash[type] = private_method_defined?(method) ? method : nil
    end

    # A node reduced to MRI's `arg`, `expr` or `stmt`: all of those rules need
    # the token after the node before they are reduced.
    def arg(node)
      value = visit_in(:arg, node)
      la(node_end(node))
      value
    end

    # A statement guarded by a modifier: `stmt modifier_if expr_value`.
    def stmt(node)
      value = visit_in(:stmt, node)
      la(node_end(node))
      value
    end

    # Where a node is: :stmt (a statement, which may be a command), :rhs (the
    # value of an assignment, likewise), :arg (an argument or operand, which
    # may not) or :primary (a block parameter's default). A handful of rules
    # are reduced with or without lookahead depending on which: `next` alone
    # is a complete primary in an argument, but might be the start of
    # `next value` in a statement.
    def visit_in(context, node)
      saved = @context
      @context = context
      visit(node)
    ensure
      @context = saved
    end

    def node_end(node)
      node['start'] + node['length']
    end

    def loc_end(location)
      location[0] + location[1]
    end

    def text(location)
      @src.byteslice(location[0], location[1])
    end

    def node_text(node)
      @src.byteslice(node['start'], node['length'])
    end

    # ---- statements --------------------------------------------------------

    # stmts: none                      { stmts_add(stmts_new, void_stmt) }
    #      | stmt_or_begin             { stmts_add(stmts_new, $1) }
    #      | stmts terms stmt_or_begin { stmts_add($1, $3) }
    #
    # +from+ is the index of the last token of whatever comes before the body;
    # +skip+ how many terminators that construct's own rule takes (a
    # paren-less `def`'s `f_arglist term`). An empty body, or one that opens
    # with another terminator, starts with `none`, reduced on the token after.
    def statements(statements, from, skip = 0, top = false)
      body = statements ? statements['body'] : []
      list = nil
      if body.empty? || leading_terminators(from, body[0]) > skip
        index = next_significant(from)
        skip.times { index = next_significant(index) if index < @toks.size && @toks[index].terminator }
        scan_to(index)
        list = ev(:stmts_add, ev(:stmts_new), ev(:void_stmt))
      end
      body.each do |statement|
        value = visit_in(:stmt, statement)
        # `top_stmt: keyword_BEGIN begin_block` needs no lookahead.
        la(node_end(statement)) unless top && statement['type'] == 'PreExecutionNode'
        list = list ? ev(:stmts_add, list, value) : ev(:stmts_add, ev(:stmts_new), value)
      end
      list
    end

    def leading_terminators(from, first)
      finish = @start_idx[first['start']]
      return 0 if finish.nil?
      count = 0
      index = from + 1
      while index < finish
        count += 1 if @toks[index].terminator
        index += 1
      end
      count
    end

    # The index of the token before a body that starts after +offset+.
    def body_from(offset)
      last_index(offset)
    end

    def body_statements(body)
      body && body['type'] == 'BeginNode' && body['begin_keyword_loc'].nil? ? body['statements'] : body
    end

    # bodystmt: compstmt opt_rescue k_else compstmt opt_ensure
    #             { bodystmt($1, $2, $4, $5) }
    #         | compstmt opt_rescue opt_ensure  { bodystmt($1, $2, nil, $3) }
    #
    # Reduced once `end` has been read: opt_ensure is `none` or ends in
    # opt_terms, both of which need it.
    def bodystmt(body, from, skip, finish)
      if body && body['type'] == 'BeginNode'
        stmts = statements(body['statements'], from, skip)
        rescued = rescue_clause(body['rescue_clause'])
        otherwise = nil
        if (clause = body['else_clause'])
          otherwise = statements(clause['statements'], body_from(loc_end(clause['else_keyword_loc'])))
        end
        ensured = ensure_clause(body['ensure_clause'])
      else
        stmts = statements(body, from, skip)
        rescued = otherwise = ensured = nil
      end
      thru(finish)
      ev(:bodystmt, stmts, rescued, otherwise, ensured)
    end

    # opt_rescue: k_rescue exc_list exc_var then compstmt opt_rescue
    #               { rescue($2, $3, $5, $6) }
    #
    # Each is reduced once the clause after it has been: the last one's `none`
    # needs the token after its body.
    def rescue_clause(node)
      return nil unless node
      tok(node['keyword_loc'][0])
      exceptions = node['exceptions']
      caught =
        if exceptions.empty?
          nil
        elsif exceptions.size == 1 && exceptions[0]['type'] != 'SplatNode'
          # exc_list: arg_value { [$1] }
          [arg(exceptions[0])]
        else
          mrhs(exceptions)
        end
      reference = node['reference'] ? lhs(node['reference']) : nil
      # `then: term`: the terminator after the exception list belongs to the
      # rule, not to the body.
      header =
        if node['then_keyword_loc'] then [loc_end(node['then_keyword_loc']), 0]
        elsif node['reference'] then [node_end(node['reference']), 1]
        elsif !exceptions.empty? then [node_end(exceptions[-1]), 1]
        else [loc_end(node['keyword_loc']), 1]
        end
      stmts = statements(node['statements'], body_from(header[0]), header[1])
      following = rescue_clause(node['subsequent'])
      if following.nil?
        # opt_rescue: none - reduced on the token after the body and the
        # terminators that close it (the `else`, `ensure` or `end`).
        last = node['statements'] ? node_end(node['statements']) : header[0]
        la_past_terms(last)
      end
      ev(:rescue, caught, reference, stmts, following)
    end

    # compstmt: stmts opt_terms - the lookahead after a body is the first
    # token past its trailing terminators.
    def la_past_terms(offset)
      index = next_significant(last_index(offset))
      index = next_significant(index) while index < @toks.size && @toks[index].terminator
      scan_to(index)
    end

    # opt_ensure: k_ensure stmts opt_terms { ensure($2) }
    def ensure_clause(node)
      return nil unless node
      tok(node['ensure_keyword_loc'][0])
      stmts = statements(node['statements'], body_from(loc_end(node['ensure_keyword_loc'])))
      thru(loc_end(node['end_keyword_loc']))
      ev(:ensure, stmts)
    end

    # program: top_compstmt { program($1) } - reduced at the end of the input.
    def visit_ProgramNode(node)
      list = statements(node['statements'], -1, 0, true)
      scan_to(@toks.size)
      ev(:program, list)
    end

    def visit_StatementsNode(node)
      raise Unsupported, 'statements outside a body'
    end

    # top_stmt: keyword_BEGIN begin_block
    # begin_block: block_open top_compstmt '}' { BEGIN($2) }
    def visit_PreExecutionNode(node)
      tok(node['keyword_loc'][0])
      tok(node['opening_loc'][0])
      stmts = statements(node['statements'], tok_index(node['opening_loc'][0]))
      thru(loc_end(node['closing_loc']))
      ev(:BEGIN, stmts)
    end

    # stmt: k_END allow_exits '{' compstmt '}' { END($4) }
    def visit_PostExecutionNode(node)
      tok(node['keyword_loc'][0])
      tok(node['opening_loc'][0])
      stmts = statements(node['statements'], tok_index(node['opening_loc'][0]))
      thru(loc_end(node['closing_loc']))
      ev(:END, stmts)
    end

    # primary: tLPAREN compstmt ')' { paren($2) }
    def visit_ParenthesesNode(node)
      tok(node['opening_loc'][0])
      from = tok_index(node['opening_loc'][0])
      body = node['body']
      stmts =
        if body && body['type'] == 'BeginNode' && body['begin_keyword_loc'].nil? &&
           (body['rescue_clause'] || body['ensure_clause'] || body['else_clause'])
          bodystmt(body, from, 0, loc_end(node['closing_loc']))
        else
          statements(body_statements(body), from)
        end
      thru(loc_end(node['closing_loc']))
      ev(:paren, stmts)
    end

    # primary: k_begin bodystmt k_end { begin($2) }
    def visit_BeginNode(node)
      if node['begin_keyword_loc'].nil?
        raise Unsupported, 'implicit begin' unless node['statements']
        return visit_implicit_begin(node)
      end
      tok(node['begin_keyword_loc'][0])
      from = tok_index(node['begin_keyword_loc'][0])
      finish = loc_end(node['end_keyword_loc'])
      body = bodystmt(node, from, 0, finish)
      thru(finish)
      ev(:begin, body)
    end

    def visit_implicit_begin(node)
      raise Unsupported, 'implicit begin'
    end

    # ---- literals ----------------------------------------------------------

    def visit_IntegerNode(node) numeric(node) end
    def visit_FloatNode(node) numeric(node) end
    def visit_RationalNode(node) numeric(node) end
    def visit_ImaginaryNode(node) numeric(node) end

    # prism folds a literal's sign into the literal; MRI scans the minus as an
    # operator of its own:  numeric: tUMINUS_NUM simple_numeric { unary(-@, $2) }
    def numeric(node)
      return tok(node['start']) unless @src.getbyte(node['start']) == 0x2d # '-'
      value = tok(node['start'] + 1)
      la(node_end(node)) unless @context == :primary
      ev(:unary, :-@, value)
    end

    def visit_TrueNode(node) keyword_ref(node) end
    def visit_FalseNode(node) keyword_ref(node) end
    def visit_NilNode(node) keyword_ref(node) end
    def visit_SelfNode(node) keyword_ref(node) end
    def visit_SourceFileNode(node) keyword_ref(node) end
    def visit_SourceLineNode(node) keyword_ref(node) end
    def visit_SourceEncodingNode(node) keyword_ref(node) end

    # var_ref: keyword_variable { var_ref($1) } - read with its lookahead.
    def keyword_ref(node)
      value = tok(node['start'])
      la(node_end(node)) unless @context == :primary
      ev(:var_ref, value)
    end

    # ---- strings -----------------------------------------------------------

    def visit_StringNode(node)
      opening = node['opening_loc']
      return tok(node['start']) if opening && text(opening) == '?'
      raise Unsupported, 'string without delimiters' if opening.nil?
      string_literal(node, [node])
    end

    def visit_InterpolatedStringNode(node)
      parts = node['parts']
      if node['opening_loc'].nil?
        # Adjacent literals: string: string string1 { string_concat($1, $2) }
        return parts[1..-1].inject(visit(parts[0])) { |left, part| ev(:string_concat, left, visit(part)) }
      end
      string_literal(node, parts)
    end

    # string1: tSTRING_BEG string_contents tSTRING_END
    #            { heredoc_dedent($2, indent) if <<~; string_literal($2) }
    # string_contents: none { string_content } | string_contents string_content
    #                    { string_add($1, $2) }
    def string_literal(node, parts)
      opening = node['opening_loc']
      heredoc = text(opening).start_with?('<<')
      squiggly = heredoc && text(opening).start_with?('<<~')
      first = tok_index(opening[0])
      tok(opening[0])
      finish = heredoc ? (@heredoc_end[first] or raise Unsupported, 'heredoc without an end') : tok_index(node['closing_loc'][0])
      list = ev(:string_content)
      list = string_body(:string_add, list, parts, first, finish, heredoc && !squiggly)
      scan_to(finish)
      list = ev(:heredoc_dedent, list, dedent_width(first, finish)) if squiggly
      ev(:string_literal, list)
    end

    # The contents between the token at +first+ and the one at +finish+, walked
    # token by token (prism's own parts merge and split them differently):
    # each piece of text, each #{} and each #@var is one string_content.
    # +delay_last+ is for a plain heredoc, whose last piece of text MRI reads
    # together with the terminator.
    def string_body(add, list, parts, first, finish, delay_last = false)
      embedded = {}
      collect_embedded(parts, embedded)
      index = first + 1
      while index < finish
        token = @toks[index]
        case token.event
        when :on_tstring_content
          value = tok(token.start)
          scan_to(finish) if delay_last && index == finish - 1
          list = ev(add, list, value)
          index += 1
        when :on_embexpr_beg, :on_embvar
          part = embedded[token.start] or raise Unsupported, "no interpolation at #{token.start}"
          list = ev(add, list, string_part(part))
          index = last_index(node_end(part)) + 1
        else
          index += 1
        end
      end
      list
    end

    def collect_embedded(parts, into)
      parts.each do |part|
        case part['type']
        when 'EmbeddedStatementsNode', 'EmbeddedVariableNode'
          into[part['start']] = part
        when 'InterpolatedStringNode'
          collect_embedded(part['parts'], into)
        end
      end
    end

    # string_content: tSTRING_DBEG compstmt string_dend { string_embexpr($2) }
    #               | tSTRING_DVAR string_dvar        { string_dvar($2) }
    def string_part(node)
      case node['type']
      when 'EmbeddedStatementsNode'
        tok(node['opening_loc'][0])
        stmts = statements(node['statements'], tok_index(node['opening_loc'][0]))
        thru(loc_end(node['closing_loc']))
        ev(:string_embexpr, stmts)
      when 'EmbeddedVariableNode'
        tok(node['operator_loc'][0])
        variable = node['variable']
        # string_dvar: nonlocal_var { var_ref($1) } | backref
        value = tok(variable['start'])
        unless %w[BackReferenceReadNode NumberedReferenceReadNode].include?(variable['type'])
          value = ev(:var_ref, value)
        end
        ev(:string_dvar, value)
      else
        raise Unsupported, "string part #{node['type']}"
      end
    end

    # MRI's heredoc_indent: the least indentation of any line of a `<<~`
    # heredoc that has something on it besides whitespace (a line that opens
    # with an interpolation counts with the whitespace in front of it).
    def dedent_width(first, finish)
      width = nil
      line_start = true
      index = first + 1
      while index < finish
        token = @toks[index]
        case token.event
        when :on_tstring_content
          @src.byteslice(token.start, token.length).each_line do |line|
            if line_start && line.strip != ''
              indent = indent_width(line)
              width = indent if width.nil? || indent < width
            end
            line_start = line.end_with?("\n")
          end
          index += 1
        when :on_embexpr_beg, :on_embvar
          line_begin = token.start - token.column
          prefix = @src.byteslice(line_begin, token.column)
          if prefix =~ /\A[ \t]*\z/
            indent = indent_width(prefix)
            width = indent if width.nil? || indent < width
          end
          line_start = false
          index = matching_close(index) + 1
        else
          index += 1
        end
      end
      width || NO_DEDENT
    end

    def matching_close(index)
      depth = 0
      while index < @toks.size
        case @toks[index].event
        when :on_embexpr_beg then depth += 1
        when :on_embexpr_end
          depth -= 1
          return index if depth == 0
        when :on_embvar
          # #@var: the variable is the next token
          return index + 1 if depth == 0
        end
        index += 1
      end
      index
    end

    def indent_width(line)
      column = 0
      line.each_char do |char|
        case char
        when ' ' then column += 1
        when "\t" then column = column / 8 * 8 + 8
        else break
        end
      end
      column
    end

    # xstring: tXSTRING_BEG xstring_contents tSTRING_END
    #            { heredoc_dedent($2, indent) if <<~; xstring_literal($2) }
    def visit_XStringNode(node) xstring(node, [node]) end
    def visit_InterpolatedXStringNode(node) xstring(node, node['parts']) end

    def xstring(node, parts)
      opening = node['opening_loc']
      heredoc = text(opening).start_with?('<<')
      squiggly = heredoc && text(opening).start_with?('<<~')
      first = tok_index(opening[0])
      tok(opening[0])
      finish = heredoc ? (@heredoc_end[first] or raise Unsupported, 'heredoc without an end') : tok_index(node['closing_loc'][0])
      list = ev(:xstring_new)
      list = string_body(:xstring_add, list, parts, first, finish, heredoc && !squiggly)
      scan_to(finish)
      list = ev(:heredoc_dedent, list, dedent_width(first, finish)) if squiggly
      ev(:xstring_literal, list)
    end

    # regexp: tREGEXP_BEG regexp_contents tREGEXP_END { regexp_literal($2, $3) }
    def visit_RegularExpressionNode(node) regexp(node, [node]) end
    def visit_InterpolatedRegularExpressionNode(node) regexp(node, node['parts']) end
    def visit_MatchLastLineNode(node) regexp(node, [node]) end
    def visit_InterpolatedMatchLastLineNode(node) regexp(node, node['parts']) end

    def regexp(node, parts)
      first = tok_index(node['opening_loc'][0])
      tok(node['opening_loc'][0])
      finish = tok_index(node['closing_loc'][0])
      list = ev(:regexp_new)
      list = string_body(:regexp_add, list, parts, first, finish)
      closing = tok(node['closing_loc'][0])
      ev(:regexp_literal, list, closing)
    end

    # ---- symbols -----------------------------------------------------------

    def visit_SymbolNode(node)
      opening = node['opening_loc']
      raise Unsupported, 'symbol without delimiters' if opening.nil?
      if text(opening).bytesize > 1
        # dsym: tSYMBEG string_contents tSTRING_END { dyna_symbol($2) }
        return dyna_symbol(node, [node])
      end
      # ssym: tSYMBEG sym { SET_LEX_STATE(EXPR_END); symbol_literal(symbol($2)) }
      tok(opening[0])
      name = tok(node['value_loc'][0])
      lex_state_after(loc_end(node['value_loc']), EXPR_END)
      ev(:symbol_literal, ev(:symbol, name))
    end

    def visit_InterpolatedSymbolNode(node)
      dyna_symbol(node, node['parts'])
    end

    # After `:"` the parser cannot tell dsym from ssym yet: the empty
    # string_contents is reduced on the token after it.
    def dyna_symbol(node, parts)
      first = tok_index(node['opening_loc'][0])
      tok(node['opening_loc'][0])
      finish = tok_index(node['closing_loc'][0])
      scan_to(next_significant(first))
      list = ev(:string_content)
      list = string_body(:string_add, list, parts, first, finish)
      scan_to(finish)
      lex_state_after(@toks[finish].end_offset, EXPR_END)
      ev(:dyna_symbol, list)
    end

    # ---- arrays and hashes -------------------------------------------------

    WORD_LISTS = { 'w' => :qwords, 'W' => :words, 'i' => :qsymbols, 'I' => :symbols }.freeze

    def visit_ArrayNode(node)
      opening = node['opening_loc']
      raise Unsupported, 'array without brackets' if opening.nil?
      open_text = text(opening)
      return word_list(node, WORD_LISTS[open_text[1, 1]]) if open_text.start_with?('%')

      # primary: tLBRACK aref_args ']' { array($2) }
      tok(opening[0])
      elements = node['elements']
      value = elements.empty? ? nil : args(elements, node['closing_loc'][0])
      thru(loc_end(node['closing_loc']))
      ev(:array, value)
    end

    # words: tWORDS_BEG ' ' word_list tSTRING_END { array($3) }
    # word_list: none { words_new } | word_list word ' ' { words_add($1, $2) }
    #
    # The lexer hands the parser a separator right after the opening, even
    # when there is no whitespace there; the empty list is reduced on the
    # token after that, and each word once the token after its separators has
    # been read.
    def word_list(node, kind)
      opening = node['opening_loc']
      first = tok_index(opening[0])
      tok(opening[0])
      scan_to(past_separators(first + 1))
      list = ev(:"#{kind}_new")
      node['elements'].each do |element|
        value =
          if kind == :qwords || kind == :qsymbols
            location = element['type'] == 'SymbolNode' ? element['value_loc'] : element['content_loc']
            tok(location[0])
          else
            word(element)
          end
        scan_to(past_separators(last_index(node_end(element)) + 1))
        list = ev(:"#{kind}_add", list, value)
      end
      thru(loc_end(node['closing_loc']))
      ev(:array, list)
    end

    def past_separators(index)
      index += 1 while index < @toks.size && @toks[index].event == :on_words_sep
      index
    end

    # word: string_content { word_add(word_new, $1) } | word string_content
    #         { word_add($1, $2) }
    def word(element)
      first = @start_idx[element['start']] or raise Unsupported, 'word without tokens'
      finish = last_index(node_end(element))
      parts = element['parts'] || [element]
      embedded = {}
      collect_embedded(parts, embedded)
      list = nil
      index = first
      while index <= finish
        token = @toks[index]
        case token.event
        when :on_tstring_content
          value = tok(token.start)
          index += 1
        when :on_embexpr_beg, :on_embvar
          part = embedded[token.start] or raise Unsupported, "no interpolation at #{token.start}"
          value = string_part(part)
          index = last_index(node_end(part)) + 1
        else
          index += 1
          next
        end
        list = list ? ev(:word_add, list, value) : ev(:word_add, ev(:word_new), value)
      end
      list
    end

    # primary: tLBRACE assoc_list '}' { hash($2) }
    # assoc_list: none | assocs trailer { assoclist_from_args($1) }
    def visit_HashNode(node)
      tok(node['opening_loc'][0])
      elements = node['elements']
      list = nil
      unless elements.empty?
        assocs = elements.map { |element| assoc(element) }
        # trailer: opt_nl | ',' - either way reduced on the closing brace.
        la(node_end(elements[-1]))
        la(trailing_comma_end(node_end(elements[-1]), node['closing_loc'][0]))
        list = ev(:assoclist_from_args, assocs)
      end
      thru(loc_end(node['closing_loc']))
      ev(:hash, list)
    end

    def trailing_comma_end(from, before)
      index = next_significant(last_index(from))
      index < @toks.size && @toks[index].event == :on_comma && @toks[index].start < before ? @toks[index].end_offset : from
    end

    # assoc: arg_value tASSOC arg_value { assoc_new($1, $3) }
    #      | tLABEL arg_value           { assoc_new($1, $2) }
    #      | tLABEL                     { assoc_new($1, nil) }
    #      | tSTRING_BEG string_contents tLABEL_END arg_value
    #                                   { assoc_new(dyna_symbol($2), $4) }
    #      | tDSTAR arg_value           { assoc_splat($2) }
    #      | tDSTAR                     { assoc_splat(nil) }
    def assoc(node)
      if node['type'] == 'AssocSplatNode'
        tok(node['operator_loc'][0])
        value = node['value'] ? arg(node['value']) : nil
        la(node_end(node))
        return ev(:assoc_splat, value)
      end
      key = node['key']
      value = node['value']
      value = nil if value && value['type'] == 'ImplicitNode'
      if key['type'] == 'SymbolNode' && key['closing_loc'] && text(key['closing_loc']).end_with?(':')
        if key['opening_loc'].nil?
          label = tok(key['start'])
          given = value ? arg(value) : nil
          la(node_end(node))
          return ev(:assoc_new, label, given)
        end
        contents = label_contents(key)
        given = value ? arg(value) : nil
        la(node_end(node))
        return ev(:assoc_new, ev(:dyna_symbol, contents), given)
      end
      if key['type'] == 'InterpolatedSymbolNode' && key['closing_loc'] && text(key['closing_loc']).end_with?(':')
        contents = label_contents(key)
        given = value ? arg(value) : nil
        la(node_end(node))
        return ev(:assoc_new, ev(:dyna_symbol, contents), given)
      end
      name = arg(key)
      given = arg(value)
      ev(:assoc_new, name, given)
    end

    # tSTRING_BEG string_contents tLABEL_END - the contents, with no symbol
    # event of their own.
    def label_contents(key)
      first = tok_index(key['opening_loc'][0])
      tok(key['opening_loc'][0])
      finish = tok_index(key['closing_loc'][0])
      list = ev(:string_content)
      list = string_body(:string_add, list, key['parts'] || [key], first, finish)
      scan_to(finish)
      list
    end

    # ---- arguments ---------------------------------------------------------

    # args: arg_value            { args_add(args_new, $1) }
    #     | tSTAR arg_value      { args_add_star(args_new, $2) }
    #     | args ',' arg_value   { args_add($1, $3) }
    #     | args ',' tSTAR arg_value { args_add_star($1, $4) }
    #
    # Each is reduced once the argument is, which takes the token after it. A
    # bare hash at the end (`f(a, k: 1)`) is added by the rule that contains
    # the whole list, once that is reduced.
    def args(elements, closing = nil)
      list, assocs = args_list(elements)
      return list unless assocs
      la(closing ? trailing_comma_end(node_end(elements[-1]), closing) : node_end(elements[-1]))
      add_bare_hash(list, assocs)
    end

    # The argument list, and the assocs of a bare hash that ends it (not yet
    # added to it).
    def args_list(elements)
      list = nil
      assocs = nil
      elements.each do |element|
        if element['type'] == 'KeywordHashNode'
          assocs = element['elements'].map { |e| assoc(e) }
          next
        end
        if element['type'] == 'SplatNode'
          tok(element['operator_loc'][0])
          value = element['expression'] ? arg(element['expression']) : nil
          la(node_end(element))
          list = list ? ev(:args_add_star, list, value) : ev(:args_add_star, ev(:args_new), value)
        else
          value = arg(element)
          list = list ? ev(:args_add, list, value) : ev(:args_add, ev(:args_new), value)
        end
      end
      [list, assocs]
    end

    # ... ',' assocs  { args_add($1, bare_assoc_hash($3)) }
    #   | assocs      { args_add(args_new, bare_assoc_hash($1)) }
    def add_bare_hash(list, assocs)
      return list unless assocs
      if list
        ev(:args_add, list, ev(:bare_assoc_hash, assocs))
      else
        base = ev(:args_new)
        ev(:args_add, base, ev(:bare_assoc_hash, assocs))
      end
    end

    def forwarding_arguments?(arguments)
      arguments && arguments['arguments'].any? { |a| a['type'] == 'ForwardingArgumentsNode' }
    end

    # call_args: command                   { args_add(args_new, $1) }
    #          | args opt_block_arg        { args_add_block($1, $2) }
    #          | assocs opt_block_arg      { args_add_block(args_add(args_new, bare_assoc_hash($1)), $2) }
    #          | args ',' assocs opt_block_arg
    #          | block_arg                 { args_add_block(args_new, $1) }
    #
    # +closing+ is the offset of the `)` or `]` that ends a parenthesized list:
    # there, `f(a, b,)` is `opt_call_args: args ','`, with no args_add_block.
    def call_args(arguments, block, closing = nil)
      given = arguments ? arguments['arguments'] : []
      block_arg = block && block['type'] == 'BlockArgumentNode' ? block : nil
      if forwarding_arguments?(arguments)
        return forwarded_args(given, closing)
      end
      return nil if given.empty? && block_arg.nil?

      if block_arg.nil? && given.size == 1 && command?(given[0])
        value = arg(given[0])
        return ev(:args_add, ev(:args_new), value)
      end

      list, assocs = given.empty? ? [nil, nil] : args_list(given)
      if block_arg.nil? && closing && trailing_comma?(given[-1], closing)
        # opt_call_args: args ',' | args ',' assocs ',' | assocs ','
        #   - reduced on the closing parenthesis
        la(trailing_comma_end(node_end(given[-1]), closing))
        return add_bare_hash(list, assocs)
      end
      if block_arg
        tok(block_arg['operator_loc'][0])
        value = block_arg['expression'] ? arg(block_arg['expression']) : nil
        la(node_end(block_arg))
        list = add_bare_hash(list, assocs) if assocs
        list ||= ev(:args_new)
        return ev(:args_add_block, list, value)
      end
      # opt_block_arg: none - reduced on the token after the arguments.
      la(node_end(given[-1]))
      ev(:args_add_block, add_bare_hash(list, assocs), false)
    end

    # paren_args: '(' args ',' args_forward rparen { arg_paren(args_add($2, $4)) }
    #           | '(' args_forward rparen          { arg_paren($2) }
    def forwarded_args(given, closing)
      leading = given.reject { |a| a['type'] == 'ForwardingArgumentsNode' }
      forward = given.find { |a| a['type'] == 'ForwardingArgumentsNode' }
      list = leading.empty? ? nil : args(leading)
      tok(forward['start'])
      # args_forward: tBDOT3 - reduced on the `)` in a call
      la(node_end(forward))
      value = ev(:args_forward)
      list ? ev(:args_add, list, value) : value
    end

    def trailing_comma?(last, closing)
      index = next_significant(last_index(node_end(last)))
      index < @toks.size && @toks[index].event == :on_comma && @toks[index].start < closing
    end

    # MRI's `command` rule - what `call_args: command` accepts.
    def command?(node)
      case node['type']
      when 'CallNode'
        return false if node['opening_loc'] || (node['flags'] & CALL_VARIABLE) != 0
        return false if node['receiver'] && node['call_operator_loc'].nil?
        return false if (node['flags'] & CALL_ATTRIBUTE_WRITE) != 0
        return false if node['block'] && node['block']['type'] == 'BlockNode' && text(node['block']['opening_loc']) == '{'
        !node['arguments'].nil? || (node['block'] && node['block']['type'] == 'BlockArgumentNode')
      when 'YieldNode' then !node['arguments'].nil? && node['lparen_loc'].nil?
      when 'SuperNode' then node['lparen_loc'].nil? && !node['arguments'].nil?
      when 'ReturnNode', 'BreakNode', 'NextNode' then !node['arguments'].nil?
      else false
      end
    end

    # paren_args: '(' opt_call_args rparen { arg_paren($2) }
    def paren_args(opening, arguments, block, closing)
      tok(opening[0])
      inner = call_args(arguments, block, closing[0])
      thru(loc_end(closing))
      ev(:arg_paren, inner)
    end

    # ---- variables ---------------------------------------------------------

    # var_ref: user_variable { var_ref($1) or vcall($1) } - with its lookahead.
    def variable_ref(node, event = :var_ref)
      value = tok(node['start'])
      la(node_end(node))
      ev(event, value)
    end

    def visit_LocalVariableReadNode(node) variable_ref(node) end
    def visit_InstanceVariableReadNode(node) variable_ref(node) end
    def visit_ClassVariableReadNode(node) variable_ref(node) end
    def visit_GlobalVariableReadNode(node) variable_ref(node) end
    def visit_ConstantReadNode(node) variable_ref(node) end
    def visit_ItLocalVariableReadNode(node) variable_ref(node, :vcall) end

    # primary: backref - no event of its own
    def visit_BackReferenceReadNode(node) tok(node['start']) end
    def visit_NumberedReferenceReadNode(node) tok(node['start']) end

    # primary: primary_value tCOLON2 tCONSTANT { const_path_ref($1, $3) }
    #        | tCOLON3 tCONSTANT               { top_const_ref($2) }
    def visit_ConstantPathNode(node)
      if node['parent']
        parent = visit(node['parent'])
        tok(node['delimiter_loc'][0])
        name = tok(node['name_loc'][0])
        la(node_end(node))
        ev(:const_path_ref, parent, name)
      else
        tok(node['delimiter_loc'][0])
        name = tok(node['name_loc'][0])
        la(node_end(node))
        ev(:top_const_ref, name)
      end
    end

    # ---- assignment --------------------------------------------------------

    # lhs: user_variable { var_field($1) } | ... - all of them reduced on the
    # token after (the `=`, or the `,` of a multiple assignment).
    def lhs(node)
      case node['type']
      when 'LocalVariableTargetNode', 'InstanceVariableTargetNode', 'ClassVariableTargetNode',
           'GlobalVariableTargetNode', 'ConstantTargetNode'
        value = tok(node['start'])
        la(node_end(node))
        ev(:var_field, value)
      when 'BackReferenceReadNode', 'NumberedReferenceReadNode'
        value = tok(node['start'])
        la(node_end(node))
        ev(:var_field, value)
      when 'ConstantPathTargetNode', 'ConstantPathNode'
        const_path_field(node)
      when 'CallTargetNode'
        receiver = visit(node['receiver'])
        operator = tok(node['call_operator_loc'][0])
        name = tok(node['message_loc'][0])
        la(node_end(node))
        ev(:field, receiver, operator, name)
      when 'IndexTargetNode'
        receiver = visit(node['receiver'])
        inner = index_args(node)
        la(node_end(node))
        ev(:aref_field, receiver, inner)
      when 'MultiTargetNode'
        mlhs_value(node)
      when 'SplatNode'
        raise Unsupported, 'splat target'
      else
        raise Unsupported, "assignment target #{node['type']}"
      end
    end

    def const_path_field(node)
      if node['parent']
        parent = visit(node['parent'])
        tok(node['delimiter_loc'][0])
        name = tok(node['name_loc'][0])
        la(node_end(node))
        ev(:const_path_field, parent, name)
      else
        tok(node['delimiter_loc'][0])
        name = tok(node['name_loc'][0])
        la(node_end(node))
        ev(:top_const_field, name)
      end
    end

    # The `[...]` of an index target or index assignment: opt_call_args rbracket.
    def index_args(node)
      tok(node['opening_loc'][0])
      inner = call_args(node['arguments'], node['block'], node['closing_loc'][0])
      thru(loc_end(node['closing_loc']))
      inner
    end

    # asgn_arg_rhs: lhs '=' lex_ctxt arg_rhs { assign($1, $4) }
    # asgn_mrhs:    lhs '=' lex_ctxt mrhs    { assign($1, $4) }
    def write(node, target)
      value = assigned_value(node['value'])
      ev(:assign, target, value)
    end

    def simple_target(node)
      value = tok(node['name_loc'][0])
      la(loc_end(node['name_loc']))
      ev(:var_field, value)
    end

    def visit_LocalVariableWriteNode(node) write(node, simple_target(node)) end
    def visit_InstanceVariableWriteNode(node) write(node, simple_target(node)) end
    def visit_ClassVariableWriteNode(node) write(node, simple_target(node)) end
    def visit_GlobalVariableWriteNode(node) write(node, simple_target(node)) end
    def visit_ConstantWriteNode(node) write(node, simple_target(node)) end
    def visit_ConstantPathWriteNode(node) write(node, const_path_field(node['target'])) end

    # arg_rhs: arg, or an mrhs (`a = 1, 2`) for a bare list.
    def assigned_value(node)
      if node && node['type'] == 'ArrayNode' && node['opening_loc'].nil?
        value = mrhs(node['elements'])
        la(node_end(node))
        return value
      end
      value = visit_in(:rhs, node)
      la(node_end(node))
      value
    end

    # op_asgn: var_lhs tOP_ASGN lex_ctxt arg_rhs { opassign($1, $2, $4) }
    OPERATOR_WRITES = %w[
      LocalVariableOperatorWriteNode LocalVariableAndWriteNode LocalVariableOrWriteNode
      InstanceVariableOperatorWriteNode InstanceVariableAndWriteNode InstanceVariableOrWriteNode
      ClassVariableOperatorWriteNode ClassVariableAndWriteNode ClassVariableOrWriteNode
      GlobalVariableOperatorWriteNode GlobalVariableAndWriteNode GlobalVariableOrWriteNode
      ConstantOperatorWriteNode ConstantAndWriteNode ConstantOrWriteNode
    ].freeze

    OPERATOR_WRITES.each do |type|
      define_method(:"visit_#{type}") do |node|
        target = simple_target(node)
        opassign(node, target)
      end
      private :"visit_#{type}"
    end

    def opassign(node, target)
      location = node['binary_operator_loc'] || node['operator_loc']
      operator = tok(location[0])
      value = arg(node['value'])
      ev(:opassign, target, operator, value)
    end

    # op_asgn: primary_value tCOLON2 tCONSTANT tOP_ASGN lex_ctxt arg_rhs
    #            { opassign(const_path_field($1, $3), $4, $6) }
    # - the field is dispatched with the assignment, after the value.
    def visit_ConstantPathOperatorWriteNode(node) constant_path_opassign(node) end
    def visit_ConstantPathAndWriteNode(node) constant_path_opassign(node) end
    def visit_ConstantPathOrWriteNode(node) constant_path_opassign(node) end

    def constant_path_opassign(node)
      target = node['target']
      location = node['binary_operator_loc'] || node['operator_loc']
      if target['parent']
        parent = visit(target['parent'])
        tok(target['delimiter_loc'][0])
        name = tok(target['name_loc'][0])
        operator = tok(location[0])
        value = arg(node['value'])
        ev(:opassign, ev(:const_path_field, parent, name), operator, value)
      else
        tok(target['delimiter_loc'][0])
        name = tok(target['name_loc'][0])
        operator = tok(location[0])
        value = arg(node['value'])
        ev(:opassign, ev(:top_const_field, name), operator, value)
      end
    end

    # op_asgn: primary_value call_op tIDENTIFIER tOP_ASGN lex_ctxt arg_rhs
    #            { opassign(field($1, $2, $3), $4, $6) }
    def visit_CallOperatorWriteNode(node) call_opassign(node) end
    def visit_CallAndWriteNode(node) call_opassign(node) end
    def visit_CallOrWriteNode(node) call_opassign(node) end

    def call_opassign(node)
      receiver = visit(node['receiver'])
      call_operator = tok(node['call_operator_loc'][0])
      name = tok(node['message_loc'][0])
      location = node['binary_operator_loc'] || node['operator_loc']
      operator = tok(location[0])
      value = arg(node['value'])
      ev(:opassign, ev(:field, receiver, call_operator, name), operator, value)
    end

    # op_asgn: primary_value '[' opt_call_args rbracket tOP_ASGN lex_ctxt arg_rhs
    #            { opassign(aref_field($1, $3), $5, $7) }
    def visit_IndexOperatorWriteNode(node) index_opassign(node) end
    def visit_IndexAndWriteNode(node) index_opassign(node) end
    def visit_IndexOrWriteNode(node) index_opassign(node) end

    def index_opassign(node)
      receiver = visit(node['receiver'])
      inner = index_args(node)
      location = node['binary_operator_loc'] || node['operator_loc']
      operator = tok(location[0])
      value = arg(node['value'])
      ev(:opassign, ev(:aref_field, receiver, inner), operator, value)
    end

    # ---- multiple assignment -----------------------------------------------

    # stmt: mlhs '=' lex_ctxt mrhs_arg { massign($1, $4) }
    def visit_MultiWriteNode(node)
      targets = mlhs_value(node)
      value = node['value']
      rhs =
        if value['type'] == 'ArrayNode' && value['opening_loc'].nil?
          mrhs(value['elements'])
        else
          arg(value)
        end
      la(node_end(node))
      ev(:massign, targets, rhs)
    end

    # mlhs: mlhs_basic | tLPAREN mlhs_inner rparen { mlhs_paren($2) }
    def mlhs_value(node)
      inner = mlhs_basic(node['lefts'], node['rest'], node['rights']) { |target| mlhs_item(target) }
      if node['lparen_loc']
        thru(loc_end(node['rparen_loc']))
        la(loc_end(node['rparen_loc'])) unless nested_target?(node)
        inner = ev(:mlhs_paren, inner)
      end
      inner
    end

    def nested_target?(node)
      @nested_targets && @nested_targets[node['start']]
    end

    # mlhs_item: mlhs_node | tLPAREN mlhs_inner rparen { mlhs_paren($2) }
    def mlhs_item(node)
      if node['type'] == 'MultiTargetNode'
        (@nested_targets ||= {})[node['start']] = true
        tok(node['lparen_loc'][0]) if node['lparen_loc']
        return mlhs_value(node)
      end
      lhs(node)
    end

    # mlhs_head: mlhs_item ',' { mlhs_add(mlhs_new, $1) } | mlhs_head mlhs_item ','
    # mlhs_basic: mlhs_head | mlhs_head mlhs_item | mlhs_head tSTAR mlhs_node
    #           | mlhs_head tSTAR mlhs_node ',' mlhs_items | tSTAR mlhs_node | ...
    #
    # An item followed by a comma is added as soon as the comma is read; the
    # last item, the star and what follows it once the token after the whole
    # list is (they are all in mlhs_basic, which needs it).
    def mlhs_basic(lefts, rest, rights, &item)
      rest = nil if rest && rest['type'] == 'ImplicitRestNode' && !rights.empty?
      head = nil
      lefts.each_with_index do |left, index|
        value = item.call(left)
        last = index == lefts.size - 1 && (rest.nil? || rest['type'] == 'ImplicitRestNode') && rights.empty?
        if last && rest.nil?
          la(node_end(left))
          head = head ? ev(:mlhs_add, head, value) : ev(:mlhs_add, ev(:mlhs_new), value)
        else
          comma = next_significant(last_index(node_end(left)))
          scan_to(comma)
          head = head ? ev(:mlhs_add, head, value) : ev(:mlhs_add, ev(:mlhs_new), value)
        end
      end
      return head if rest.nil? || rest['type'] == 'ImplicitRestNode'

      tok(rest['operator_loc'][0])
      star = rest['expression'] ? item.call(rest['expression']) : nil
      if rights.empty?
        la(node_end(rest))
        base = head || ev(:mlhs_new)
        return ev(:mlhs_add_star, base, star)
      end
      post = nil
      rights.each do |right|
        value = item.call(right)
        la(node_end(right))
        post = post ? ev(:mlhs_add, post, value) : ev(:mlhs_add, ev(:mlhs_new), value)
      end
      base = head || ev(:mlhs_new)
      ev(:mlhs_add_post, ev(:mlhs_add_star, base, star), post)
    end

    # mrhs: args ',' arg_value        { mrhs_add(mrhs_new_from_args($1), $3) }
    #     | args ',' tSTAR arg_value  { mrhs_add_star(mrhs_new_from_args($1), $4) }
    #     | tSTAR arg_value           { mrhs_add_star(mrhs_new, $2) }
    def mrhs(elements)
      last = elements[-1]
      head = elements[0...-1]
      if head.empty?
        raise Unsupported, 'mrhs of one value' unless last['type'] == 'SplatNode'
        tok(last['operator_loc'][0])
        value = arg(last['expression'])
        return ev(:mrhs_add_star, ev(:mrhs_new), value)
      end
      list = args(head)
      if last['type'] == 'SplatNode'
        tok(last['operator_loc'][0])
        value = last['expression'] ? arg(last['expression']) : nil
        la(node_end(last))
        return ev(:mrhs_add_star, ev(:mrhs_new_from_args, list), value)
      end
      value = arg(last)
      ev(:mrhs_add, ev(:mrhs_new_from_args, list), value)
    end

    # ---- calls -------------------------------------------------------------

    def visit_CallNode(node)
      receiver = node['receiver']
      flags = node['flags']
      if (flags & CALL_ATTRIBUTE_WRITE) != 0
        return attribute_write(node)
      end
      if receiver && node['call_operator_loc'].nil?
        return operator_call(node)
      end

      block = node['block']
      block_node = block && block['type'] == 'BlockNode' ? block : nil
      braces = block_node && text(block_node['opening_loc']) == '{'

      if receiver.nil?
        name_loc = node['message_loc']
        if (flags & CALL_VARIABLE) != 0
          return variable_ref(node, :vcall)
        end
        if node['opening_loc']
          # method_call: fcall paren_args { method_add_arg(fcall($1), $2) }
          name = tok(name_loc[0])
          arguments = paren_args(node['opening_loc'], node['arguments'], block, node['closing_loc'])
          call = ev(:method_add_arg, ev(:fcall, name), arguments)
          return block_node ? add_block(call, block_node) : call
        end
        if node['arguments'] || (block && block['type'] == 'BlockArgumentNode')
          name = tok(name_loc[0])
          arguments = call_args(node['arguments'], block)
          if block_node && braces
            # command: fcall command_args cmd_brace_block
            #            { method_add_block(command($1, $2), $3) }
            body = block_value(block_node)
            return ev(:method_add_block, ev(:command, name, arguments), body)
          end
          # command: fcall command_args { command($1, $2) }
          la(node_end(node['arguments'] || block)) unless block_node
          command = ev(:command, name, arguments)
          return block_node ? add_block(command, block_node) : command
        end
        name = tok(name_loc[0])
        unless block_node
          # primary: tFID { method_add_arg(fcall($1), args_new) } - `foo?`
          la(loc_end(name_loc))
          fcall = ev(:fcall, name)
          return ev(:method_add_arg, fcall, ev(:args_new))
        end
        # primary: fcall brace_block
        #            { method_add_block(method_add_arg(fcall($1), args_new), $2) }
        body = block_value(block_node)
        fcall = ev(:fcall, name)
        call = ev(:method_add_arg, fcall, ev(:args_new))
        return ev(:method_add_block, call, body)
      end

      receiver_call(node, block, block_node, braces)
    end

    def add_block(call, block_node)
      body = block_value(block_node)
      ev(:method_add_block, call, body)
    end

    def receiver_call(node, block, block_node, braces)
      recv = visit(node['receiver'])
      operator = tok(node['call_operator_loc'][0])
      message = node['message_loc']
      if message.nil?
        # method_call: primary_value call_op2 paren_args
        #                { method_add_arg(call($1, $2, :call), $3) }
        arguments = paren_args(node['opening_loc'], node['arguments'], block, node['closing_loc'])
        call = ev(:method_add_arg, ev(:call, recv, operator, :call), arguments)
        return block_node ? add_block(call, block_node) : call
      end
      name = tok(message[0])
      if node['opening_loc']
        # method_call: primary_value call_op operation2 opt_paren_args
        #                { method_add_arg(call($1, $2, $3), $4) }
        arguments = paren_args(node['opening_loc'], node['arguments'], block, node['closing_loc'])
        call = ev(:method_add_arg, ev(:call, recv, operator, name), arguments)
        return block_node ? add_block(call, block_node) : call
      end
      if node['arguments'] || (block && block['type'] == 'BlockArgumentNode')
        arguments = call_args(node['arguments'], block)
        if block_node && braces
          # command: primary_value call_op operation2 command_args cmd_brace_block
          body = block_value(block_node)
          return ev(:method_add_block, ev(:command_call, recv, operator, name, arguments), body)
        end
        # command: primary_value call_op operation2 command_args
        la(node_end(node['arguments'] || block)) unless block_node
        command = ev(:command_call, recv, operator, name, arguments)
        return block_node ? add_block(command, block_node) : command
      end
      # method_call: primary_value call_op operation2 opt_paren_args - the
      # empty opt_paren_args needs the token after the name.
      la(loc_end(message))
      call = ev(:call, recv, operator, name)
      block_node ? add_block(call, block_node) : call
    end

    # binary and unary operators, and a[...]
    def operator_call(node)
      name = node['name']
      receiver = node['receiver']
      given = node['arguments'] ? node['arguments']['arguments'] : []
      if name == '[]'
        # method_call: primary_value '[' opt_call_args rbracket { aref($1, $3) }
        recv = visit(receiver)
        inner = index_args(node)
        la(node_end(node))
        call = ev(:aref, recv, inner)
        block = node['block']
        return block && block['type'] == 'BlockNode' ? add_block(call, block) : call
      end
      if given.empty? && node['block'].nil?
        message = text(node['message_loc'])
        if message == 'not'
          return not_call(node)
        end
        operator = UNARY_OPERATORS.fetch(name, name.to_sym)
        # arg: tUMINUS arg | tUPLUS arg | '!' arg | '~' arg { unary(op, $2) }
        tok(node['message_loc'][0])
        value = arg(receiver)
        return ev(:unary, operator, value)
      end
      # arg: arg op arg { binary($1, op, $3) }
      if name == '**' && receiver['type'] == 'IntegerNode' || receiver['type'] == 'FloatNode'
        # fall through: prism already applied tUMINUS_NUM to the base
      end
      left = arg(receiver)
      tok(node['message_loc'][0])
      right = arg(given[0])
      ev(:binary, left, name.to_sym, right)
    end

    # expr: keyword_not opt_nl expr { unary(:not, $3) }
    # primary: keyword_not '(' expr rparen | keyword_not '(' rparen
    def not_call(node)
      tok(node['message_loc'][0])
      receiver = node['receiver']
      if node['opening_loc'] || receiver.nil?
        raise Unsupported, 'not()' if receiver.nil?
      end
      paren = receiver && receiver['type'] == 'ParenthesesNode' && receiver['start'] > node['start'] &&
              @src.byteslice(node['message_loc'][0] + 3, receiver['start'] - node['message_loc'][0] - 3) == ''
      if paren
        body = receiver['body'] && receiver['body']['body']
        tok(receiver['opening_loc'][0])
        value = body && !body.empty? ? arg(body[0]) : nil
        thru(loc_end(receiver['closing_loc']))
        return ev(:unary, :not, value)
      end
      value = arg(receiver)
      ev(:unary, :not, value)
    end

    # lhs: primary_value call_op tIDENTIFIER { field($1, $2, $3) }
    #    | primary_value '[' opt_call_args rbracket { aref_field($1, $3) }
    def attribute_write(node)
      given = node['arguments']['arguments']
      receiver = visit(node['receiver'])
      if node['name'] == '[]='
        tok(node['opening_loc'][0])
        index = given[0...-1]
        inner =
          if index.empty?
            nil
          else
            list = args(index)
            la(node_end(index[-1]))
            ev(:args_add_block, list, false)
          end
        thru(loc_end(node['closing_loc']))
        la(loc_end(node['closing_loc']))
        target = ev(:aref_field, receiver, inner)
      else
        operator = tok(node['call_operator_loc'][0])
        name = tok(node['message_loc'][0])
        la(loc_end(node['message_loc']))
        target = ev(:field, receiver, operator, name)
      end
      value = assigned_value(given[-1])
      ev(:assign, target, value)
    end

    def visit_SuperNode(node)
      block = node['block']
      block_node = block && block['type'] == 'BlockNode' ? block : nil
      tok(node['keyword_loc'][0])
      if node['lparen_loc']
        # method_call: keyword_super paren_args { super($2) }
        arguments = paren_args(node['lparen_loc'], node['arguments'], block, node['rparen_loc'])
        value = ev(:super, arguments)
        return block_node ? add_block(value, block_node) : value
      end
      # command: keyword_super command_args { super($2) }
      arguments = call_args(node['arguments'], block)
      if block_node && text(block_node['opening_loc']) == '{'
        body = block_value(block_node)
        return ev(:method_add_block, ev(:super, arguments), body)
      end
      la(node_end(node['arguments'] || block)) unless block_node
      value = ev(:super, arguments)
      block_node ? add_block(value, block_node) : value
    end

    # method_call: keyword_super { zsuper }
    def visit_ForwardingSuperNode(node)
      tok(node['keyword_loc'][0])
      la(loc_end(node['keyword_loc']))
      value = ev(:zsuper)
      node['block'] ? add_block(value, node['block']) : value
    end

    # primary: k_yield { yield0 } | k_yield '(' call_args rparen { yield(paren($3)) }
    #        | k_yield '(' rparen { yield(paren(args_new)) }
    # command: k_yield command_args { yield($2) }
    def visit_YieldNode(node)
      tok(node['keyword_loc'][0])
      if node['lparen_loc']
        tok(node['lparen_loc'][0])
        inner = call_args(node['arguments'], nil, node['rparen_loc'][0])
        thru(loc_end(node['rparen_loc']))
        inner ||= ev(:args_new)
        return ev(:yield, ev(:paren, inner))
      end
      unless node['arguments']
        la(loc_end(node['keyword_loc']))
        return ev(:yield0)
      end
      arguments = call_args(node['arguments'], nil)
      ev(:yield, arguments)
    end

    # primary: k_return { return0 }   command: k_return call_args { return($2) }
    def visit_ReturnNode(node)
      tok(node['keyword_loc'][0])
      unless node['arguments']
        # Alone in an argument it is a whole primary; in a statement the
        # parser needs the next token to know no arguments follow.
        la(loc_end(node['keyword_loc'])) unless @context == :arg
        return ev(:return0)
      end
      jump(:return, node)
    end

    # primary: keyword_break { break(args_new) }  command: keyword_break call_args
    def visit_BreakNode(node)
      tok(node['keyword_loc'][0])
      unless node['arguments']
        # Alone in an argument it is a whole primary; in a statement the
        # parser needs the next token to know no arguments follow.
        la(loc_end(node['keyword_loc'])) unless @context == :arg
        return ev(:break, ev(:args_new))
      end
      jump(:break, node)
    end

    def visit_NextNode(node)
      tok(node['keyword_loc'][0])
      unless node['arguments']
        # Alone in an argument it is a whole primary; in a statement the
        # parser needs the next token to know no arguments follow.
        la(loc_end(node['keyword_loc'])) unless @context == :arg
        return ev(:next, ev(:args_new))
      end
      jump(:next, node)
    end

    # `return obj.each do ... end` is `block_call: command do_block` in MRI's
    # grammar: the block belongs to the return, not to the call inside it.
    def jump(event, node)
      given = node['arguments']['arguments']
      sole = given.size == 1 ? given[0] : nil
      if sole && sole['type'] == 'CallNode' && sole['block'] && sole['block']['type'] == 'BlockNode' &&
         text(sole['block']['opening_loc']) != '{' && command_without_block?(sole)
        inner = command_part(sole)
        value = ev(event, ev(:args_add, ev(:args_new), inner))
        return add_block(value, sole['block'])
      end
      arguments = call_args(node['arguments'], nil)
      ev(event, arguments)
    end

    def command_without_block?(node)
      return false if node['opening_loc'] || (node['flags'] & CALL_VARIABLE) != 0
      return false if node['receiver'] && node['call_operator_loc'].nil?
      !node['arguments'].nil?
    end

    # The command of a `command do_block`, without the block.
    def command_part(node)
      if node['receiver']
        recv = visit(node['receiver'])
        operator = tok(node['call_operator_loc'][0])
        name = tok(node['message_loc'][0])
        arguments = call_args(node['arguments'], nil)
        la(node_end(node['arguments']))
        ev(:command_call, recv, operator, name, arguments)
      else
        name = tok(node['message_loc'][0])
        arguments = call_args(node['arguments'], nil)
        la(node_end(node['arguments']))
        ev(:command, name, arguments)
      end
    end

    def visit_RedoNode(node) tok(node['start']); ev(:redo) end
    def visit_RetryNode(node) tok(node['start']); ev(:retry) end

    # primary: keyword_defined opt_nl '(' expr rparen { defined($4) }
    # arg: keyword_defined opt_nl arg { defined($3) }
    def visit_DefinedNode(node)
      tok(node['keyword_loc'][0])
      if node['lparen_loc']
        tok(node['lparen_loc'][0])
        value = arg(node['value'])
        thru(loc_end(node['rparen_loc']))
        return ev(:defined, value)
      end
      value = arg(node['value'])
      ev(:defined, value)
    end

    # arg: arg tANDOP arg | arg tOROP arg        { binary($1, op, $3) }
    # expr: expr keyword_and expr | expr keyword_or expr
    def visit_AndNode(node) logical(node) end
    def visit_OrNode(node) logical(node) end

    def logical(node)
      operator = text(node['operator_loc']).to_sym
      # `and` and `or` join exprs, which may be commands; && and || args.
      if operator == :and || operator == :or
        left = stmt(node['left'])
        tok(node['operator_loc'][0])
        right = stmt(node['right'])
      else
        left = arg(node['left'])
        tok(node['operator_loc'][0])
        right = arg(node['right'])
      end
      ev(:binary, left, operator, right)
    end

    # arg: arg tDOT2 arg | arg tDOT2 | tBDOT2 arg  { dot2($1, $3) }
    def visit_RangeNode(node) range(node) end
    def visit_FlipFlopNode(node) range(node) end

    def range(node)
      event = (node['flags'] & RANGE_EXCLUDE_END) != 0 ? :dot3 : :dot2
      left = node['left'] ? arg(node['left']) : nil
      tok(node['operator_loc'][0])
      right = node['right'] ? arg(node['right']) : nil
      la(node_end(node))
      ev(event, left, right)
    end

    def visit_ForwardingArgumentsNode(node)
      tok(node['start'])
      ev(:args_forward)
    end

    def visit_ImplicitNode(node)
      visit(node['value'])
    end

    def visit_ShareableConstantNode(node)
      visit(node['write'])
    end

    def visit_MatchWriteNode(node)
      visit(node['call'])
    end

    # ---- blocks ------------------------------------------------------------

    # brace_block: '{' brace_body '}'   brace_body: opt_block_param compstmt
    #                                      { brace_block($1, $2) }
    # do_block: k_do_block do_body k_end do_body: opt_block_param bodystmt
    #                                      { do_block($1, $2) }
    def block_value(node)
      opening = node['opening_loc']
      tok(opening[0])
      variables = block_var(node['parameters'])
      from =
        if variables.equal?(NO_PARAMS)
          variables = nil
          tok_index(opening[0])
        else
          last_index(loc_end(node['parameters']['closing_loc']))
        end
      closing = loc_end(node['closing_loc'])
      if text(opening) == '{'
        stmts = statements(body_statements(node['body']), from)
        thru(closing)
        ev(:brace_block, variables, stmts)
      else
        body = bodystmt(node['body'], from, 0, closing)
        value = ev(:do_block, variables, body)
        thru(closing)
        value
      end
    end

    NO_PARAMS = Object.new.freeze

    # block_param_def: '|' opt_block_param opt_bv_decl '|' { block_var($2, $3) }
    def block_var(node)
      return NO_PARAMS if node.nil? || node['type'] != 'BlockParametersNode' || node['opening_loc'].nil?
      tok(node['opening_loc'][0])
      params = parameters(node['parameters'], loc_end(node['opening_loc']), true)
      locals = node['locals']
      bvars = locals.nil? || locals.empty? ? false : locals.map { |local| tok(local['start']) }
      thru(loc_end(node['closing_loc']))
      ev(:block_var, params, bvars)
    end

    # ---- parameters --------------------------------------------------------

    EMPTY_PARAMS = [nil, nil, nil, nil, nil, nil, nil].freeze

    # f_args / block_param { params(pre, opt, rest, post, kw, kwrest, block) }
    #
    # Reduced once its last part is: straight after a `&blk`, `*rest` or
    # `**kw` that ends it, otherwise (an optional args_tail left empty) on the
    # token after the last parameter.
    # +before+ is the end of the token in front of the list: an empty list is
    # reduced on the token after it.
    #
    # A block's defaults are primaries (f_opt_primary_value, f_kw_primary_value),
    # a method's args (f_opt_arg_value, f_kw_arg_value).
    def parameters(node, before, block = false)
      if node.nil? || node['type'] != 'ParametersNode'
        # f_args: none
        la(before)
        return ev(:params, *EMPTY_PARAMS)
      end

      requireds = node['requireds'].map { |p| parameter_target(p) }
      optionals = node['optionals'].map do |p|
        name = tok(p['name_loc'][0])
        tok(p['operator_loc'][0])
        [name, block ? visit_in(:primary, p['value']) : arg(p['value'])]
      end
      rest = node['rest']
      rest_value =
        case rest && rest['type']
        when nil then nil
        when 'RestParameterNode'
          tok(rest['operator_loc'][0])
          if rest['name_loc']
            ev(:rest_param, tok(rest['name_loc'][0]))
          else
            la(node_end(rest))
            ev(:rest_param, nil)
          end
        when 'ImplicitRestNode'
          # excessed_comma: ',' { excessed_comma }
          la(node_end(rest))
          ev(:excessed_comma)
        else visit(rest)
        end
      posts = node['posts'].map { |p| parameter_target(p) }
      keywords = node['keywords'].map do |p|
        label = tok(p['name_loc'][0])
        if p['type'] == 'OptionalKeywordParameterNode'
          [label, block ? visit_in(:primary, p['value']) : arg(p['value'])]
        else
          la(loc_end(p['name_loc']))
          [label, false]
        end
      end
      keyword_rest = node['keyword_rest']
      keyword_rest_value =
        case keyword_rest && keyword_rest['type']
        when nil then nil
        when 'KeywordRestParameterNode'
          tok(keyword_rest['operator_loc'][0])
          if keyword_rest['name_loc']
            ev(:kwrest_param, tok(keyword_rest['name_loc'][0]))
          else
            la(node_end(keyword_rest))
            ev(:kwrest_param, nil)
          end
        when 'NoKeywordsParameterNode'
          tok(keyword_rest['operator_loc'][0])
          tok(keyword_rest['keyword_loc'][0])
          ev(:nokw_param, nil)
        when 'ForwardingParameterNode'
          tok(keyword_rest['start'])
          ev(:args_forward)
        else visit(keyword_rest)
        end
      block = node['block']
      block_value =
        if block.nil?
          nil
        elsif block['type'] == 'BlockParameterNode'
          tok(block['operator_loc'][0])
          if block['name_loc']
            ev(:blockarg, tok(block['name_loc'][0]))
          else
            la(node_end(block))
            ev(:blockarg, nil)
          end
        else
          nil
        end
      named_block = block && block['type'] == 'BlockParameterNode' && block['name_loc']
      forward = block.nil? && keyword_rest && keyword_rest['type'] == 'ForwardingParameterNode'
      unless named_block || forward
        # opt_args_tail: none - where the list does not end in an args_tail
        # that completes it (`&blk`, `...`)
        la(node_end(node))
      end
      ev(:params,
         requireds.empty? ? nil : requireds,
         optionals.empty? ? nil : optionals,
         rest_value,
         posts.empty? ? nil : posts,
         keywords.empty? ? nil : keywords,
         keyword_rest_value,
         block_value)
    end

    # f_arg_item: f_arg_asgn | tLPAREN f_margs rparen { mlhs_paren($2) }
    def parameter_target(node)
      case node['type']
      when 'RequiredParameterNode' then tok(node['start'])
      when 'MultiTargetNode'
        tok(node['lparen_loc'][0])
        inner = f_margs(node)
        thru(loc_end(node['rparen_loc']))
        ev(:mlhs_paren, inner)
      else
        raise Unsupported, "parameter #{node['type']}"
      end
    end

    # f_margs: f_marg_list | f_marg_list ',' f_rest_marg | ...
    # f_marg_list: f_marg { mlhs_add(mlhs_new, $1) } | f_marg_list ',' f_marg
    def f_margs(node)
      head = nil
      node['lefts'].each do |left|
        value = parameter_target(left)
        head = head ? ev(:mlhs_add, head, value) : ev(:mlhs_add, ev(:mlhs_new), value)
      end
      rest = node['rest']
      return head if rest.nil? || rest['type'] == 'ImplicitRestNode'
      tok(rest['operator_loc'][0])
      star = rest['expression'] ? tok(rest['expression']['start']) : nil
      la(node_end(rest)) unless star
      rights = node['rights']
      if rights.empty?
        la(node_end(node['lefts'].empty? && rights.empty? ? rest : rest))
        return ev(:mlhs_add_star, head || ev(:mlhs_new), star)
      end
      post = nil
      rights.each do |right|
        value = parameter_target(right)
        post = post ? ev(:mlhs_add, post, value) : ev(:mlhs_add, ev(:mlhs_new), value)
      end
      la(node_end(rights[-1]))
      base = head || ev(:mlhs_new)
      ev(:mlhs_add_post, ev(:mlhs_add_star, base, star), post)
    end

    # lambda: tLAMBDA f_larglist lambda_body { lambda($2, $3) }
    # f_larglist: '(' f_args opt_bv_decl ')' { paren($2) } | f_args
    # lambda_body: tLAMBEG compstmt '}' | keyword_do_LAMBDA bodystmt k_end
    def visit_LambdaNode(node)
      tok(node['operator_loc'][0])
      parameters_node = node['parameters']
      params =
        if parameters_node && parameters_node['type'] == 'BlockParametersNode'
          if parameters_node['opening_loc']
            tok(parameters_node['opening_loc'][0])
            inner = parameters(parameters_node['parameters'], loc_end(parameters_node['opening_loc']))
            thru(loc_end(parameters_node['closing_loc']))
            ev(:paren, inner)
          else
            parameters(parameters_node['parameters'], loc_end(node['operator_loc']))
          end
        else
          # f_args: none, reduced on the `{` or `do`
          parameters(nil, loc_end(node['operator_loc']))
        end
      opening = node['opening_loc']
      tok(opening[0])
      from = tok_index(opening[0])
      closing = loc_end(node['closing_loc'])
      body =
        if text(opening) == '{'
          stmts = statements(body_statements(node['body']), from)
          thru(closing)
          stmts
        else
          bodystmt(node['body'], from, 0, closing)
        end
      thru(closing)
      ev(:lambda, params, body)
    end

    # ---- control flow ------------------------------------------------------

    # `a ? b : c` carries no keyword at all; `a if b` has one, behind the
    # statement it guards.
    def modifier?(node, keyword)
      location = node[keyword]
      return false if location.nil?
      statements = node['statements']
      statements && !statements['body'].empty? && statements['body'][0]['start'] < location[0]
    end

    # then: term | keyword_then | term keyword_then
    # The terminator in front of `then` is eaten by the rule; one after it
    # opens the body with a void statement.
    def clause_body(statements, keyword, header)
      # prism gives an `elsif` without `then` the `then` of the `if` it
      # continues; only one after the condition is its own.
      keyword = nil if keyword && keyword[0] < node_end(header)
      if keyword
        statements(statements, last_index(loc_end(keyword)), 0)
      else
        statements(statements, last_index(node_end(header)), 1)
      end
    end

    def visit_IfNode(node)
      if node['if_keyword_loc'].nil?
        # ternary: arg '?' arg opt_nl ':' arg { ifop($1, $3, $6) }
        condition = arg(node['predicate'])
        tok(node['then_keyword_loc'][0])
        consequent = arg(node['statements']['body'][0])
        otherwise = node['subsequent']
        tok(otherwise['else_keyword_loc'][0])
        alternative = arg(otherwise['statements']['body'][0])
        return ev(:ifop, condition, consequent, alternative)
      end
      if modifier?(node, 'if_keyword_loc')
        # stmt: stmt modifier_if expr_value { if_mod($3, $1) }
        statement = stmt(node['statements']['body'][0])
        tok(node['if_keyword_loc'][0])
        condition = arg(node['predicate'])
        return ev(:if_mod, condition, statement)
      end
      # primary: k_if expr_value then compstmt if_tail k_end { if($2, $4, $5) }
      tok(node['if_keyword_loc'][0])
      condition = arg(node['predicate'])
      body = clause_body(node['statements'], node['then_keyword_loc'], node['predicate'])
      tail = node['subsequent'] ? if_tail(node['subsequent'], node['end_keyword_loc']) : nil
      thru(loc_end(node['end_keyword_loc']))
      ev(:if, condition, body, tail)
    end

    # if_tail: opt_else | k_elsif expr_value then compstmt if_tail
    #            { elsif($2, $4, $5) }
    def if_tail(node, end_keyword)
      if node['type'] == 'IfNode'
        tok(node['if_keyword_loc'][0])
        condition = arg(node['predicate'])
        body = clause_body(node['statements'], node['then_keyword_loc'], node['predicate'])
        tail = node['subsequent'] ? if_tail(node['subsequent'], end_keyword) : nil
        # opt_else: none - reduced on the `end`
        scan_to(tok_index(end_keyword[0])) if tail.nil?
        ev(:elsif, condition, body, tail)
      else
        else_clause(node, end_keyword)
      end
    end

    # opt_else: k_else compstmt { else($2) }
    def else_clause(node, end_keyword)
      tok(node['else_keyword_loc'][0])
      stmts = statements(node['statements'], last_index(loc_end(node['else_keyword_loc'])))
      scan_to(tok_index(end_keyword[0]))
      ev(:else, stmts)
    end

    def visit_UnlessNode(node)
      if modifier?(node, 'unless_keyword_loc')
        statement = stmt(node['statements']['body'][0])
        tok(node['unless_keyword_loc'][0])
        condition = arg(node['predicate'])
        return ev(:unless_mod, condition, statement)
      end
      # primary: k_unless expr_value then compstmt opt_else k_end
      tok(node['unless_keyword_loc'][0])
      condition = arg(node['predicate'])
      body = clause_body(node['statements'], node['then_keyword_loc'], node['predicate'])
      tail = node['else_clause'] ? else_clause(node['else_clause'], node['end_keyword_loc']) : nil
      thru(loc_end(node['end_keyword_loc']))
      ev(:unless, condition, body, tail)
    end

    def visit_WhileNode(node) loop_node(node, :while, 'while_keyword_loc') end
    def visit_UntilNode(node) loop_node(node, :until, 'until_keyword_loc') end

    # primary: k_while expr_value_do compstmt k_end { while($2, $3) }
    # stmt: stmt modifier_while expr_value            { while_mod($3, $1) }
    def loop_node(node, event, keyword)
      if node['end_keyword_loc'].nil? && (modifier?(node, keyword) || (node['flags'] & LOOP_BEGIN_MODIFIER) != 0)
        statement = stmt(node['statements']['body'][0])
        tok(node[keyword][0])
        condition = arg(node['predicate'])
        return ev(:"#{event}_mod", condition, statement)
      end
      tok(node[keyword][0])
      condition = arg(node['predicate'])
      body = clause_body(node['statements'], node['do_keyword_loc'], node['predicate'])
      thru(loc_end(node['end_keyword_loc']))
      ev(event, condition, body)
    end

    # primary: k_for for_var keyword_in expr_value_do compstmt k_end
    #            { for($2, $4, $5) }
    def visit_ForNode(node)
      tok(node['for_keyword_loc'][0])
      index = node['index']
      target =
        if index['type'] == 'MultiTargetNode' && index['lparen_loc'].nil?
          # for_var: mlhs
          mlhs_basic(index['lefts'], index['rest'], index['rights']) { |t| mlhs_item(t) }
        else
          lhs(index)
        end
      tok(node['in_keyword_loc'][0])
      collection = arg(node['collection'])
      body = clause_body(node['statements'], node['do_keyword_loc'], node['collection'])
      thru(loc_end(node['end_keyword_loc']))
      ev(:for, target, collection, body)
    end

    # stmt: stmt modifier_rescue stmt { rescue_mod($1, $3) }
    #     | arg modifier_rescue arg (arg_rhs, the value of an assignment)
    def visit_RescueModifierNode(node)
      expression = node['expression']
      statement = @context == :stmt || (@context == :rhs && command?(expression))
      left = arg(expression)
      tok(node['keyword_loc'][0])
      rescued = node['rescue_expression']
      right = visit_in(statement ? :stmt : :arg, rescued)
      la(node_end(rescued))
      ev(:rescue_mod, left, right)
    end

    # primary: k_case expr_value opt_terms case_body k_end { case($2, $4) }
    # case_body: k_when case_args then compstmt cases { when($2, $4, $5) }
    def visit_CaseNode(node)
      tok(node['case_keyword_loc'][0])
      predicate = node['predicate'] ? arg(node['predicate']) : nil
      clauses = when_clauses(node['conditions'], node['else_clause'], node['end_keyword_loc'])
      thru(loc_end(node['end_keyword_loc']))
      ev(:case, predicate, clauses)
    end

    def when_clauses(conditions, else_node, end_keyword)
      if conditions.empty?
        return else_node ? else_clause(else_node, end_keyword) : nil
      end
      first = conditions[0]
      tok(first['when_keyword_loc'][0])
      arguments = case_args(first['conditions'])
      body = clause_body(first['statements'], first['then_keyword_loc'], first['conditions'][-1])
      following = when_clauses(conditions[1..-1], else_node, end_keyword)
      scan_to(tok_index(end_keyword[0])) if following.nil?
      ev(:when, arguments, body, following)
    end

    # case_args: arg_value { args_add(args_new, $1) } | tSTAR arg_value
    #          | case_args ',' arg_value | case_args ',' tSTAR arg_value
    def case_args(elements)
      args(elements)
    end

    # primary: k_case expr_value opt_terms p_case_body k_end { case($2, $4) }
    # p_case_body: keyword_in p_top_expr then compstmt p_cases { in($2, $4, $5) }
    def visit_CaseMatchNode(node)
      tok(node['case_keyword_loc'][0])
      predicate = node['predicate'] ? arg(node['predicate']) : nil
      clauses = in_clauses(node['conditions'], node['else_clause'], node['end_keyword_loc'])
      thru(loc_end(node['end_keyword_loc']))
      ev(:case, predicate, clauses)
    end

    def in_clauses(conditions, else_node, end_keyword)
      if conditions.empty?
        return else_node ? else_clause(else_node, end_keyword) : nil
      end
      first = conditions[0]
      tok(first['in_keyword_loc'][0])
      # p_in_kwarg: { SET_LEX_STATE(EXPR_BEG|EXPR_LABEL) }
      lex_state_after(loc_end(first['in_keyword_loc']), EXPR_BEG | EXPR_LABEL)
      pattern = top_pattern(first['pattern'])
      body = clause_body(first['statements'], first['then_keyword_loc'], first['pattern'])
      following = in_clauses(conditions[1..-1], else_node, end_keyword)
      scan_to(tok_index(end_keyword[0])) if following.nil?
      ev(:in, pattern, body, following)
    end

    # expr: arg tASSOC p_top_expr_body { case($1, in($3, nil, nil)) }
    #     | arg keyword_in p_top_expr_body
    def visit_MatchRequiredNode(node) match_expression(node) end
    def visit_MatchPredicateNode(node) match_expression(node) end

    def match_expression(node)
      value = arg(node['value'])
      keyword = node['operator_loc'] || node['keyword_loc']
      tok(keyword[0])
      lex_state_after(loc_end(keyword), EXPR_BEG | EXPR_LABEL)
      pattern = top_pattern(node['pattern'])
      la(node_end(node['pattern']))
      ev(:case, value, ev(:in, pattern, nil, nil))
    end

    # ---- patterns ----------------------------------------------------------

    # p_top_expr: p_top_expr_body | p_top_expr_body modifier_if expr_value
    def top_pattern(node)
      if node['type'] == 'IfNode' || node['type'] == 'UnlessNode'
        body = node['statements']['body'][0]
        pattern = top_pattern(body)
        la(node_end(body))
        keyword = node['if_keyword_loc'] || node['unless_keyword_loc']
        tok(keyword[0])
        condition = arg(node['predicate'])
        return ev(node['type'] == 'IfNode' ? :if_mod : :unless_mod, condition, pattern)
      end
      value = pattern(node, true)
      la(node_end(node))
      value
    end

    def pattern(node, top = false)
      case node['type']
      when 'LocalVariableTargetNode'
        # p_variable: tIDENTIFIER { var_field($1) }
        ev(:var_field, tok(node['start']))
      when 'ArrayPatternNode' then array_pattern(node, top)
      when 'FindPatternNode' then find_pattern(node)
      when 'HashPatternNode' then hash_pattern(node, top)
      when 'AlternationPatternNode'
        # p_alt: p_alt '|' p_expr_basic { binary($1, :|, $3) }
        left = pattern(node['left'])
        la(node_end(node['left']))
        tok(node['operator_loc'][0])
        right = pattern(node['right'])
        la(node_end(node['right']))
        ev(:binary, left, :|, right)
      when 'CapturePatternNode'
        # p_as: p_expr tASSOC p_variable { binary($1, :"=>", $3) }
        value = pattern(node['value'])
        la(node_end(node['value']))
        tok(node['operator_loc'][0])
        target = ev(:var_field, tok(node['target']['start']))
        ev(:binary, value, :"=>", target)
      when 'PinnedVariableNode'
        # p_var_ref: '^' tIDENTIFIER { var_ref($2) } | '^' nonlocal_var
        tok(node['operator_loc'][0])
        ev(:var_ref, tok(node['variable']['start']))
      when 'PinnedExpressionNode'
        # p_expr_ref: '^' tLPAREN expr_value rparen { begin($3) }
        tok(node['operator_loc'][0])
        tok(node['lparen_loc'][0])
        value = arg(node['expression'])
        thru(loc_end(node['rparen_loc']))
        ev(:begin, value)
      when 'ParenthesesNode'
        # p_expr_basic: tLPAREN p_expr rparen - no event of its own
        tok(node['opening_loc'][0])
        inner = node['body']
        inner = inner['body'][0] if inner && inner['type'] == 'StatementsNode'
        value = pattern(inner)
        la(node_end(inner))
        thru(loc_end(node['closing_loc']))
        value
      when 'ConstantReadNode'
        # p_const: tCONSTANT { var_ref($1) }
        ev(:var_ref, tok(node['start']))
      when 'ConstantPathNode' then pattern_const(node)
      when 'TrueNode', 'FalseNode', 'NilNode', 'SelfNode', 'SourceFileNode', 'SourceLineNode',
           'SourceEncodingNode'
        # p_primitive: keyword_variable { var_ref($1) }
        ev(:var_ref, tok(node['start']))
      when 'RangeNode'
        event = (node['flags'] & RANGE_EXCLUDE_END) != 0 ? :dot3 : :dot2
        left = node['left'] ? pattern(node['left']) : nil
        tok(node['operator_loc'][0])
        right = node['right'] ? pattern(node['right']) : nil
        la(node_end(node)) if right.nil?
        ev(event, left, right)
      else
        visit(node)
      end
    end

    # p_const: tCOLON3 cname { top_const_ref($2) } | p_const tCOLON2 cname
    #            { const_path_ref($1, $3) }
    def pattern_const(node)
      if node['parent']
        parent = pattern_const_part(node['parent'])
        tok(node['delimiter_loc'][0])
        name = tok(node['name_loc'][0])
        ev(:const_path_ref, parent, name)
      else
        tok(node['delimiter_loc'][0])
        ev(:top_const_ref, tok(node['name_loc'][0]))
      end
    end

    def pattern_const_part(node)
      node['type'] == 'ConstantPathNode' ? pattern_const(node) : ev(:var_ref, tok(node['start']))
    end

    def pattern_constant(node)
      node['type'] == 'ConstantPathNode' ? pattern_const(node) : pattern_const_part(node)
    end

    # A pattern's rest is a splat (`[1, *rest]`) or an assoc splat (`{a:, **rest}`);
    # an anonymous one still gets a var_field, with nothing in it.
    def pattern_rest(node)
      return nil if node.nil? || node['type'] == 'ImplicitRestNode'
      tok(node['operator_loc'][0])
      inner = node['expression'] || node['value']
      if inner
        ev(:var_field, tok(inner['start']))
      else
        la(node_end(node))
        ev(:var_field, nil)
      end
    end

    # p_expr_basic: p_const p_lparen p_args rparen { aryptn($1, ...) }
    #             | tLBRACK p_args rbracket         { aryptn(nil, ...) }
    # p_top_expr_body: p_expr ',' | p_expr ',' p_args | p_args_tail
    def array_pattern(node, top)
      constant = node['constant'] ? pattern_constant(node['constant']) : nil
      tok(node['opening_loc'][0]) if node['opening_loc']
      requireds = node['requireds'].map do |p|
        value = pattern(p)
        la(node_end(p))
        value
      end
      rest = pattern_rest(node['rest'])
      posts = node['posts'].map do |p|
        value = pattern(p)
        la(node_end(p))
        value
      end
      if node['closing_loc']
        thru(loc_end(node['closing_loc']))
      else
        la(node_end(node))
      end
      ev(:aryptn, constant, requireds.empty? ? nil : requireds, rest, posts.empty? ? nil : posts)
    end

    def find_pattern(node)
      constant = node['constant'] ? pattern_constant(node['constant']) : nil
      tok(node['opening_loc'][0]) if node['opening_loc']
      left = pattern_rest(node['left'])
      requireds = node['requireds'].map do |p|
        value = pattern(p)
        la(node_end(p))
        value
      end
      right = pattern_rest(node['right'])
      if node['closing_loc']
        thru(loc_end(node['closing_loc']))
      else
        la(node_end(node))
      end
      ev(:fndptn, constant, left, requireds.empty? ? nil : requireds, right)
    end

    # p_expr_basic: tLBRACE p_kwargs rbrace { hshptn(nil, ...) } | ...
    def hash_pattern(node, top)
      constant = node['constant'] ? pattern_constant(node['constant']) : nil
      tok(node['opening_loc'][0]) if node['opening_loc']
      elements = node['elements'].map do |element|
        key = pattern_key(element['key'])
        value = element['value']
        value = nil if value && value['type'] == 'ImplicitNode'
        given = value ? pattern(value) : nil
        la(node_end(element))
        [key, given]
      end
      rest = node['rest']
      rest_value =
        if rest.nil?
          nil
        elsif rest['type'] == 'NoKeywordsParameterNode'
          tok(rest['operator_loc'][0])
          tok(rest['keyword_loc'][0])
          ev(:var_field, :nil)
        elsif rest['value'].nil?
          tok(rest['operator_loc'][0])
          la(node_end(rest))
          nil
        else
          tok(rest['operator_loc'][0])
          ev(:var_field, tok(rest['value']['start']))
        end
      if node['closing_loc']
        thru(loc_end(node['closing_loc']))
      else
        la(node_end(node))
      end
      ev(:hshptn, constant, elements.empty? && rest.nil? ? nil : elements, rest_value)
    end

    # p_kw_label: tLABEL | tSTRING_BEG string_contents tLABEL_END
    def pattern_key(node)
      if node['opening_loc']
        label_contents(node)
      else
        tok(node['start'])
      end
    end

    # ---- definitions -------------------------------------------------------

    # primary: defn_head f_arglist bodystmt k_end { def($1, $2, $3) }
    #        | defs_head f_arglist bodystmt k_end { defs(...) }
    # defn_head: k_def def_name  defs_head: k_def singleton dot_or_colon def_name
    def visit_DefNode(node)
      tok(node['def_keyword_loc'][0])
      if node['receiver']
        singleton = singleton(node['receiver'])
        operator = tok(node['operator_loc'][0])
      end
      name = tok(node['name_loc'][0])
      # defs_head: ... def_name { SET_LEX_STATE(EXPR_ENDFN|EXPR_LABEL) }
      lex_state_after(loc_end(node['name_loc']), EXPR_ENDFN | EXPR_LABEL) if node['receiver']

      params =
        if node['lparen_loc']
          # f_paren_args: '(' f_args rparen { paren($2) }
          tok(node['lparen_loc'][0])
          inner = parameters(node['parameters'], loc_end(node['lparen_loc']))
          thru(loc_end(node['rparen_loc']))
          # ... and puts the lexer in EXPR_BEG, which is what the whitespace
          # and comments after it are reported with.
          lex_state_after(loc_end(node['rparen_loc']), EXPR_BEG)
          ev(:paren, inner)
        else
          # f_opt_paren_args: none - reduced on the `=`
          # f_arglist: f_args term
          parameters(node['parameters'], loc_end(node['name_loc']))
        end

      if node['equal_loc']
        # defn_head f_opt_paren_args '=' endless_arg
        #   { def($1, $2, bodystmt($4, nil, nil, nil)) }
        tok(node['equal_loc'][0])
        body_node = node['body']
        statement = body_node['type'] == 'StatementsNode' ? body_node['body'][0] : body_node
        value = arg(statement)
        body = ev(:bodystmt, value, nil, nil, nil)
      else
        from = node['rparen_loc'] ? loc_end(node['rparen_loc']) :
               node['parameters'] ? node_end(node['parameters']) : loc_end(node['name_loc'])
        skip = node['lparen_loc'] ? 0 : 1
        body = bodystmt(node['body'], last_index(from), skip, loc_end(node['end_keyword_loc']))
        thru(loc_end(node['end_keyword_loc']))
      end
      if node['receiver']
        ev(:defs, singleton, operator, name, params, body)
      else
        ev(:def, name, params, body)
      end
    end

    # singleton: var_ref | '(' expr rparen { paren($2) }
    def singleton(node)
      if node['type'] == 'ParenthesesNode'
        tok(node['opening_loc'][0])
        inner = node['body']
        inner = inner['body'][0] if inner && inner['type'] == 'StatementsNode'
        value = arg(inner)
        thru(loc_end(node['closing_loc']))
        return ev(:paren, value)
      end
      case node['type']
      when 'InstanceVariableReadNode', 'ClassVariableReadNode', 'GlobalVariableReadNode'
        # `def @x.y`: nothing else can follow an instance variable there, so
        # it is reduced without looking at the `.`; `self` could still be the
        # method's own name (`def self`), and waits.
        ev(:var_ref, tok(node['start']))
      else
        visit(node)
      end
    end

    # primary: k_class cpath superclass bodystmt k_end { class($2, $3, $4) }
    # superclass: '<' expr_value term | none
    def visit_ClassNode(node)
      tok(node['class_keyword_loc'][0])
      path = cpath(node['constant_path'])
      if node['superclass']
        tok(node['inheritance_operator_loc'][0])
        superclass = arg(node['superclass'])
        from = last_index(node_end(node['superclass']))
        skip = 1
      else
        superclass = nil
        from = last_index(node_end(node['constant_path']))
        skip = 0
      end
      body = bodystmt(node['body'], from, skip, loc_end(node['end_keyword_loc']))
      thru(loc_end(node['end_keyword_loc']))
      ev(:class, path, superclass, body)
    end

    # primary: k_module cpath bodystmt k_end { module($2, $3) }
    def visit_ModuleNode(node)
      tok(node['module_keyword_loc'][0])
      path = cpath(node['constant_path'])
      body = bodystmt(node['body'], last_index(node_end(node['constant_path'])), 0, loc_end(node['end_keyword_loc']))
      thru(loc_end(node['end_keyword_loc']))
      ev(:module, path, body)
    end

    # primary: k_class tLSHFT expr_value term bodystmt k_end { sclass($3, $5) }
    def visit_SingletonClassNode(node)
      tok(node['class_keyword_loc'][0])
      tok(node['operator_loc'][0])
      expression = arg(node['expression'])
      body = bodystmt(node['body'], last_index(node_end(node['expression'])), 1, loc_end(node['end_keyword_loc']))
      thru(loc_end(node['end_keyword_loc']))
      ev(:sclass, expression, body)
    end

    # cpath: tCOLON3 cname { top_const_ref($2) } | cname { const_ref($1) }
    #      | primary_value tCOLON2 cname { const_path_ref($1, $3) }
    # cname is read with its lookahead.
    def cpath(node)
      if node['type'] == 'ConstantReadNode'
        value = tok(node['start'])
        la(node_end(node))
        return ev(:const_ref, value)
      end
      if node['parent']
        parent = visit(node['parent'])
        tok(node['delimiter_loc'][0])
        name = tok(node['name_loc'][0])
        la(node_end(node))
        ev(:const_path_ref, parent, name)
      else
        tok(node['delimiter_loc'][0])
        name = tok(node['name_loc'][0])
        la(node_end(node))
        ev(:top_const_ref, name)
      end
    end

    # stmt: keyword_alias fitem fitem { alias($2, $3) }
    #     | keyword_alias tGVAR tGVAR { var_alias($2, $3) }
    def visit_AliasMethodNode(node)
      tok(node['keyword_loc'][0])
      new_name = fitem(node['new_name'])
      # keyword_alias fitem { SET_LEX_STATE(EXPR_FNAME|EXPR_FITEM) } fitem
      lex_state_after(node_end(node['new_name']), EXPR_FNAME | EXPR_FITEM)
      old_name = fitem(node['old_name'])
      ev(:alias, new_name, old_name)
    end

    def visit_AliasGlobalVariableNode(node)
      tok(node['keyword_loc'][0])
      new_name = tok(node['new_name']['start'])
      old_name = tok(node['old_name']['start'])
      ev(:var_alias, new_name, old_name)
    end

    # fitem: fname { symbol_literal($1) } | symbol
    def fitem(node)
      if node['type'] == 'SymbolNode' && node['opening_loc'].nil?
        name = tok(node['value_loc'][0])
        # fname: op { SET_LEX_STATE(EXPR_ENDFN) }
        lex_state_after(loc_end(node['value_loc']), EXPR_ENDFN) if @toks[@start_idx[node['value_loc'][0]]].event == :on_op
        return ev(:symbol_literal, name)
      end
      visit(node)
    end

    # stmt: keyword_undef undef_list { undef($2) }
    def visit_UndefNode(node)
      tok(node['keyword_loc'][0])
      names = node['names'].each_with_index.map do |name, index|
        if index > 0
          # undef_list ',' { SET_LEX_STATE(EXPR_FNAME|EXPR_FITEM) } fitem
          comma = next_significant(last_index(node_end(node['names'][index - 1])))
          scan_to(comma)
          lex_state_after(@toks[comma].end_offset, EXPR_FNAME | EXPR_FITEM)
        end
        fitem(name)
      end
      la(node_end(node))
      ev(:undef, names)
    end
  end
end
