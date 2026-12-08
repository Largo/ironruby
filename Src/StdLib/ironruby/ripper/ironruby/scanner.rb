# frozen_string_literal: true

# Ripper's scanner events, out of prism's token stream.
#
# The prism token type -> Ripper event table below is taken from ruby/prism's
# lib/prism/lex_compat.rb, which is distributed under the MIT license:
#
#   Copyright (c) Shopify
#
#   Permission is hereby granted, free of charge, to any person obtaining a copy
#   of this software and associated documentation files (the "Software"), to deal
#   in the Software without restriction, including without limitation the rights
#   to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
#   copies of the Software, and to permit persons to whom the Software is
#   furnished to do so, subject to the following conditions:
#
#   The above copyright notice and this permission notice shall be included in
#   all copies or substantial portions of the Software.

class Ripper
  # One scanner event: the token, where it is, the lexer state MRI reports with
  # it, and whether MRI's parser sees it at all. Whitespace, comments and
  # ignored newlines are dispatched but never reach the grammar; everything
  # else is a token the parser shifts, which is what decides when a rule that
  # needs one token of lookahead is reduced.
  class Token # :nodoc:
    attr_accessor :event, :value, :start, :length, :state, :line, :column,
                  :significant, :terminator, :position_after, :raw_state, :newline_state

    def initialize(event, value, start, length, state, line, column, significant)
      @event = event
      @value = value
      @start = start
      @length = length
      @state = state
      @line = line
      @column = column
      @significant = significant
      @terminator = false
    end

    def end_offset
      @start + @length
    end
  end

  # Maps byte offsets in a source string onto [line, column] pairs. Ripper
  # reports columns in bytes, which is also what prism's locations are in.
  class LineMap # :nodoc:
    attr_reader :start_line

    def initialize(source, start_line)
      @start_line = start_line
      @offsets = [0]
      offset = 0
      source.each_line { |line| offset += line.bytesize; @offsets << offset }
      @size = source.bytesize
      @hint = 0
      # The end of a source whose last line has no newline is still on it.
      @open_end = @size > 0 && !source.end_with?("\n")
    end

    # Mostly asked for offsets in order, so the line of the last answer is
    # tried first.
    def position(offset)
      if @open_end && offset >= @size
        line = @offsets.size - 2
        return [line + @start_line, offset - @offsets[line]]
      end
      low = @hint
      if @offsets[low] <= offset && (low + 1 >= @offsets.size || @offsets[low + 1] > offset)
        return [low + @start_line, offset - @offsets[low]]
      end
      if low + 2 < @offsets.size && @offsets[low + 1] <= offset && @offsets[low + 2] > offset
        @hint = low + 1
        return [low + 1 + @start_line, offset - @offsets[low + 1]]
      end
      low = 0
      high = @offsets.size - 1
      while low < high
        mid = (low + high + 1) / 2
        if @offsets[mid] <= offset then low = mid else high = mid - 1 end
      end
      @hint = low
      [low + @start_line, offset - @offsets[low]]
    end

    # The length in bytes of +line+, its terminator included.
    def line_length(line)
      index = line - @start_line
      return 0 if index < 0 || index + 1 >= @offsets.size
      @offsets[index + 1] - @offsets[index]
    end
  end

  class Scanner # :nodoc:
    # prism token type => Ripper scanner event (from ruby/prism's lex_compat.rb).
    RIPPER_EVENTS = {
      'AMPERSAND' => :on_op,
      'AMPERSAND_AMPERSAND' => :on_op,
      'AMPERSAND_AMPERSAND_EQUAL' => :on_op,
      'AMPERSAND_DOT' => :on_op,
      'AMPERSAND_EQUAL' => :on_op,
      'BACK_REFERENCE' => :on_backref,
      'BACKTICK' => :on_backtick,
      'BANG' => :on_op,
      'BANG_EQUAL' => :on_op,
      'BANG_TILDE' => :on_op,
      'BRACE_LEFT' => :on_lbrace,
      'BRACE_LEFT_ARGUMENT' => :on_lbrace,
      'BRACE_LEFT_HASH' => :on_lbrace,
      'BRACE_RIGHT' => :on_rbrace,
      'BRACKET_LEFT' => :on_lbracket,
      'BRACKET_LEFT_ARRAY' => :on_lbracket,
      'BRACKET_LEFT_RIGHT' => :on_op,
      'BRACKET_LEFT_RIGHT_EQUAL' => :on_op,
      'BRACKET_RIGHT' => :on_rbracket,
      'CARET' => :on_op,
      'CARET_EQUAL' => :on_op,
      'CHARACTER_LITERAL' => :on_CHAR,
      'CLASS_VARIABLE' => :on_cvar,
      'COLON' => :on_op,
      'COLON_COLON' => :on_op,
      'COMMA' => :on_comma,
      'COMMENT' => :on_comment,
      'CONSTANT' => :on_const,
      'DOT' => :on_period,
      'DOT_DOT' => :on_op,
      'DOT_DOT_DOT' => :on_op,
      'EMBDOC_BEGIN' => :on_embdoc_beg,
      'EMBDOC_END' => :on_embdoc_end,
      'EMBDOC_LINE' => :on_embdoc,
      'EMBEXPR_BEGIN' => :on_embexpr_beg,
      'EMBEXPR_END' => :on_embexpr_end,
      'EMBVAR' => :on_embvar,
      'EQUAL' => :on_op,
      'EQUAL_EQUAL' => :on_op,
      'EQUAL_EQUAL_EQUAL' => :on_op,
      'EQUAL_GREATER' => :on_op,
      'EQUAL_TILDE' => :on_op,
      'FLOAT' => :on_float,
      'FLOAT_IMAGINARY' => :on_imaginary,
      'FLOAT_RATIONAL' => :on_rational,
      'FLOAT_RATIONAL_IMAGINARY' => :on_imaginary,
      'GREATER' => :on_op,
      'GREATER_EQUAL' => :on_op,
      'GREATER_GREATER' => :on_op,
      'GREATER_GREATER_EQUAL' => :on_op,
      'GLOBAL_VARIABLE' => :on_gvar,
      'HEREDOC_END' => :on_heredoc_end,
      'HEREDOC_START' => :on_heredoc_beg,
      'IDENTIFIER' => :on_ident,
      'IGNORED_NEWLINE' => :on_ignored_nl,
      'INTEGER' => :on_int,
      'INTEGER_IMAGINARY' => :on_imaginary,
      'INTEGER_RATIONAL' => :on_rational,
      'INTEGER_RATIONAL_IMAGINARY' => :on_imaginary,
      'INSTANCE_VARIABLE' => :on_ivar,
      'KEYWORD___ENCODING__' => :on_kw,
      'KEYWORD___LINE__' => :on_kw,
      'KEYWORD___FILE__' => :on_kw,
      'KEYWORD_ALIAS' => :on_kw,
      'KEYWORD_AND' => :on_kw,
      'KEYWORD_BEGIN' => :on_kw,
      'KEYWORD_BEGIN_UPCASE' => :on_kw,
      'KEYWORD_BREAK' => :on_kw,
      'KEYWORD_CASE' => :on_kw,
      'KEYWORD_CLASS' => :on_kw,
      'KEYWORD_DEF' => :on_kw,
      'KEYWORD_DEFINED' => :on_kw,
      'KEYWORD_DO' => :on_kw,
      'KEYWORD_DO_BLOCK' => :on_kw,
      'KEYWORD_DO_LAMBDA' => :on_kw,
      'KEYWORD_DO_LOOP' => :on_kw,
      'KEYWORD_ELSE' => :on_kw,
      'KEYWORD_ELSIF' => :on_kw,
      'KEYWORD_END' => :on_kw,
      'KEYWORD_END_UPCASE' => :on_kw,
      'KEYWORD_ENSURE' => :on_kw,
      'KEYWORD_FALSE' => :on_kw,
      'KEYWORD_FOR' => :on_kw,
      'KEYWORD_IF' => :on_kw,
      'KEYWORD_IF_MODIFIER' => :on_kw,
      'KEYWORD_IN' => :on_kw,
      'KEYWORD_MODULE' => :on_kw,
      'KEYWORD_NEXT' => :on_kw,
      'KEYWORD_NIL' => :on_kw,
      'KEYWORD_NOT' => :on_kw,
      'KEYWORD_OR' => :on_kw,
      'KEYWORD_REDO' => :on_kw,
      'KEYWORD_RESCUE' => :on_kw,
      'KEYWORD_RESCUE_MODIFIER' => :on_kw,
      'KEYWORD_RETRY' => :on_kw,
      'KEYWORD_RETURN' => :on_kw,
      'KEYWORD_SELF' => :on_kw,
      'KEYWORD_SUPER' => :on_kw,
      'KEYWORD_THEN' => :on_kw,
      'KEYWORD_TRUE' => :on_kw,
      'KEYWORD_UNDEF' => :on_kw,
      'KEYWORD_UNLESS' => :on_kw,
      'KEYWORD_UNLESS_MODIFIER' => :on_kw,
      'KEYWORD_UNTIL' => :on_kw,
      'KEYWORD_UNTIL_MODIFIER' => :on_kw,
      'KEYWORD_WHEN' => :on_kw,
      'KEYWORD_WHILE' => :on_kw,
      'KEYWORD_WHILE_MODIFIER' => :on_kw,
      'KEYWORD_YIELD' => :on_kw,
      'LABEL' => :on_label,
      'LABEL_END' => :on_label_end,
      'LAMBDA_BEGIN' => :on_tlambeg,
      'LESS' => :on_op,
      'LESS_EQUAL' => :on_op,
      'LESS_EQUAL_GREATER' => :on_op,
      'LESS_LESS' => :on_op,
      'LESS_LESS_EQUAL' => :on_op,
      'METHOD_NAME' => :on_ident,
      'MINUS' => :on_op,
      'MINUS_EQUAL' => :on_op,
      'MINUS_GREATER' => :on_tlambda,
      'NEWLINE' => :on_nl,
      'NUMBERED_REFERENCE' => :on_backref,
      'PARENTHESIS_LEFT' => :on_lparen,
      'PARENTHESIS_LEFT_GROUPING' => :on_lparen,
      'PARENTHESIS_LEFT_PARENTHESES' => :on_lparen,
      'PARENTHESIS_RIGHT' => :on_rparen,
      'PERCENT' => :on_op,
      'PERCENT_EQUAL' => :on_op,
      'PERCENT_LOWER_I' => :on_qsymbols_beg,
      'PERCENT_LOWER_W' => :on_qwords_beg,
      'PERCENT_LOWER_X' => :on_backtick,
      'PERCENT_UPPER_I' => :on_symbols_beg,
      'PERCENT_UPPER_W' => :on_words_beg,
      'PIPE' => :on_op,
      'PIPE_EQUAL' => :on_op,
      'PIPE_PIPE' => :on_op,
      'PIPE_PIPE_EQUAL' => :on_op,
      'PLUS' => :on_op,
      'PLUS_EQUAL' => :on_op,
      'QUESTION_MARK' => :on_op,
      'RATIONAL_FLOAT' => :on_rational,
      'RATIONAL_INTEGER' => :on_rational,
      'REGEXP_BEGIN' => :on_regexp_beg,
      'REGEXP_END' => :on_regexp_end,
      'SEMICOLON' => :on_semicolon,
      'SLASH' => :on_op,
      'SLASH_EQUAL' => :on_op,
      'STAR' => :on_op,
      'STAR_EQUAL' => :on_op,
      'STAR_STAR' => :on_op,
      'STAR_STAR_EQUAL' => :on_op,
      'STRING_BEGIN' => :on_tstring_beg,
      'STRING_CONTENT' => :on_tstring_content,
      'STRING_END' => :on_tstring_end,
      'SYMBOL_BEGIN' => :on_symbeg,
      'TILDE' => :on_op,
      'UAMPERSAND' => :on_op,
      'UCOLON_COLON' => :on_op,
      'UDOT_DOT' => :on_op,
      'UDOT_DOT_DOT' => :on_op,
      'UMINUS' => :on_op,
      'UMINUS_NUM' => :on_op,
      'UPLUS' => :on_op,
      'USTAR' => :on_op,
      'USTAR_STAR' => :on_op,
      'WORDS_SEP' => :on_words_sep,
      'XSTRING_BEGIN' => :on_backtick,
      '__END__' => :on___end__,
    }.freeze

    # What never reaches MRI's grammar: the lexer skips it on the way to the
    # next real token.
    INSIGNIFICANT = {
      on_sp: true, on_ignored_nl: true, on_comment: true, on_embdoc_beg: true,
      on_embdoc: true, on_embdoc_end: true, on_ignored_sp: true,
    }.freeze

    NEWLINES = { 'NEWLINE' => true, 'IGNORED_NEWLINE' => true }.freeze

    attr_reader :tokens, :map

    def initialize(source, start_line)
      @src = source
      @map = LineMap.new(source, start_line)
      @tokens = scan
    end

    private

    # Every token, in the order MRI's lexer reads them - which is the order
    # prism reports them in: a heredoc's body straight after the token that
    # opens it, ahead of the rest of that line. The whitespace between tokens
    # is found in source order; the lexer states are then worked out in the
    # order the lexer reads the tokens.
    def scan
      raw = Ripper.__lex__(@src)
      eof_end = @src.bytesize
      entries = []
      newline_types = {}
      raw.each_with_index do |(type, start, length, state), index|
        if type == 'EOF'
          eof_end = start + length
          next
        end
        next if RIPPER_EVENTS[type].nil?
        newline_types[start] = type if NEWLINES[type]
        entries << [type, start, length, state, index]
      end
      # (integer keys: comparing arrays makes a sort of a big file slow)
      count = raw.size + 1
      entries.sort_by! { |_type, start, _length, _state, index| start * count + index }

      # [token, key, sub] - key is the prism index of the token the entry
      # belongs to, which puts heredoc bodies where the lexer reads them.
      result = []
      pending = []
      previous_end = 0
      skip_newline_at = nil
      comment = nil

      entries.each do |type, start, length, state, key|
        event = RIPPER_EVENTS[type]
        if skip_newline_at == start && (event == :on_nl || event == :on_ignored_nl)
          # Part of the comment before it, but still the newline that resets
          # the lexer state for whatever follows.
          skip_newline_at = nil
          previous_end = start + length
          comment.newline_state = state
          next
        end
        next if start < previous_end

        value = @src.byteslice(start, length)
        significant = !INSIGNIFICANT[event]
        terminator = event == :on_nl || event == :on_semicolon
        if event == :on_comment
          # Ripper's comment token takes the line terminator with it; the
          # newline is still a token to the parser when it is a real one.
          absorbed = newline_types[start + length]
          after = @src.byteslice(start + length, 2)
          if after && after.start_with?("\r\n")
            value += "\r\n"
            skip_newline_at = start + length
            length += 2
          elsif after && after.start_with?("\n")
            value += "\n"
            skip_newline_at = start + length
            length += 1
          end
          significant = terminator = absorbed == 'NEWLINE'
        elsif event == :on___end__
          # The rest of the file is DATA, not part of the token.
          line_end = value.index("\n")
          value = value[0..line_end] if line_end
        end

        add_spaces(pending, previous_end, start) if start > previous_end
        pending.each { |token| result << [token, key, -1] }
        pending.clear

        if event == :on_words_sep && value.include?("\n")
          # Ripper reports one separator per line of a %w/%i list; the parser
          # sees a single one.
          offset = start
          pieces = value.lines
          pieces.each_with_index do |line, index|
            token = make_token(event, line, offset, state, index == pieces.size - 1)
            result << [token, key, 0]
            offset += line.bytesize
          end
        else
          token = make_token(event, value, start, state, significant)
          token.terminator = terminator
          result << [token, key, 0]
          comment = token if event == :on_comment
        end
        previous_end = start + length
      end

      if previous_end < eof_end
        add_spaces(pending, previous_end, eof_end)
        pending.each { |token| result << [token, raw.size, -1] }
      end

      order = 0
      size = result.size + 1
      result.each { |entry| entry << (order += 1) }
      result.sort_by! { |_token, key, sub, seq| (key * 2 + (sub < 0 ? 0 : 1)) * size + seq }
      result.map! { |token, _key, _sub, _seq| token }
      report_states(result)
      comments_before_newlines(result)
    end

    # The lexer state each token is reported with, from prism's state after
    # each token (raw_state), in the order the lexer reads them. Whitespace is
    # reported with the state the token before it left. MRI scans a regexp's
    # closing delimiter before it moves to EXPR_END, so the state it reports
    # there is still the one from the token before - and after an
    # interpolation, the one the interpolation started in. A heredoc's
    # terminator and a comment are reported with the state that was current
    # when the scanner reached them, which for a comment an ignored newline in
    # between does not change.
    def report_states(tokens)
      previous = EXPR_BEG
      significant_state = EXPR_BEG
      tokens.each_with_index do |token, index|
        raw = token.raw_state
        token.state =
          case token.event
          when :on_sp then previous
          when :on_regexp_end then state_before_regexp_end(tokens, index, previous)
          when :on_heredoc_end then previous
          when :on_comment then significant_state
          else raw
          end
        next if token.event == :on_sp
        # A real newline puts MRI's lexer back in EXPR_BEG; an ignored one and a
        # comment leave the state where the last real token left it.
        case token.event
        when :on_nl then significant_state = EXPR_BEG
        when :on_ignored_nl, :on_comment then nil
        else significant_state = raw
        end
        previous = raw
        if token.event == :on_comment && token.newline_state
          # ... unless the comment took the newline with it.
          previous = token.newline_state
          significant_state = EXPR_BEG if token.significant
        end
      end
    end

    # MRI's lexer, at the newline that ends a statement, looks ahead for a line
    # that starts with `.` (a method chain continuing) - and the comment lines
    # it passes on the way are scanned, and dispatched, before the newline is.
    # The parser gets the newline token only after the last of them: a comment
    # that took the newline with it passes that on to the last comment line.
    def comments_before_newlines(tokens)
      index = 0
      while index < tokens.size
        token = tokens[index]
        peeks =
          case token.event
          when :on_nl then true
          when :on_comment then token.significant
          when :on_ignored_nl then continuation_newline?(token.state)
          else false
          end
        unless peeks
          index += 1
          next
        end
        last = comment_run_end(tokens, index + 1)
        if last.nil?
          index += 1
          next
        end
        final = tokens[last]
        # Scanned before the newline, they are reported with the lexer state
        # the newline has not yet reset.
        before = token.state
        if token.event != :on_comment
          previous = index - 1
          previous -= 1 while previous > 0 && tokens[previous].event == :on_sp
          before = tokens[previous].raw_state if previous >= 0
        end
        ((index + 1)..last).each { |run| tokens[run].state = before }
        if token.event == :on_comment
          token.significant = token.terminator = false
          final.significant = final.terminator = true
          index = last + 1
        else
          line, column = @map.position(final.end_offset - 1)
          token.position_after = [line, column + 1]
          tokens.insert(last, tokens.delete_at(index))
          index = last + 1
        end
      end
      tokens
    end

    # The index of the last comment of the whole-line comments that start at
    # +index+ (each perhaps indented), or nil when there are none.
    def comment_run_end(tokens, index)
      last = nil
      while index < tokens.size
        token = tokens[index]
        if token.event == :on_sp && token.column == 0 && index + 1 < tokens.size &&
           tokens[index + 1].event == :on_comment && tokens[index + 1].line == token.line
          index += 1
          token = tokens[index]
        end
        break unless token.event == :on_comment && token.value.end_with?("\n") &&
                     (token.column == 0 || tokens[index - 1].event == :on_sp && tokens[index - 1].column == 0)
        last = index
        index += 1
      end
      last
    end

    # An ignored newline the lexer only ignores after looking at the next line.
    def continuation_newline?(state)
      beginning = (state & (EXPR_BEG | EXPR_CLASS | EXPR_FNAME | EXPR_DOT)) != 0 && (state & EXPR_LABELED) == 0
      !beginning && (state & (EXPR_ARG | EXPR_LABELED)) != (EXPR_ARG | EXPR_LABELED)
    end

    def make_token(event, value, start, raw_state, significant)
      line, column = @map.position(start)
      token = Token.new(event, value, start, value.bytesize, raw_state, line, column, significant)
      token.raw_state = raw_state
      token
    end

    def state_before_regexp_end(tokens, at, previous)
      return previous if at == 0 || tokens[at - 1].event != :on_embexpr_end
      depth = 1
      index = at - 1
      while depth > 0 && index > 0
        index -= 1
        case tokens[index].event
        when :on_embexpr_end then depth += 1
        when :on_embexpr_beg then depth -= 1
        end
      end
      tokens[index].state
    end

    # Whatever prism skipped between two tokens is whitespace, which Ripper
    # reports as :on_sp. A line continuation is split into up to three of them,
    # as MRI's lexer scans the backslash, the newline and the next line's indent
    # separately.
    def add_spaces(pending, from, to, state = EXPR_BEG)
      value = @src.byteslice(from, to - from)
      index = value.index('\\')
      if index
        tail = index + 1
        tail += 1 if value[tail] == "\r"
        tail += 1
        head = value[0...index]
        pending << make_token(:on_sp, head, from, state, false) unless head.empty?
        pending << make_token(:on_sp, value[index...tail], from + index, state, false)
        rest = value[tail..-1] || ''
        pending << make_token(:on_sp, rest, from + tail, state, false) unless rest.empty?
      else
        pending << make_token(:on_sp, value, from, state, false)
      end
    end
  end
end
