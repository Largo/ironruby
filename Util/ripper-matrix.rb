#!/usr/bin/env ruby
# Differential matrix for Ripper: CRuby 4.0 (`ruby`) against IronRuby, over a
# corpus of Ruby sources.
#
#   ruby Util/ripper-matrix.rb [options] [FILE|DIR ...]
#
#     --ironruby CMD   how to run IronRuby (default: ./ir.sh next to this Util/)
#     --ruby CMD       how to run CRuby (default: ruby)
#     --jobs N         IronRuby processes to split the corpus over (default 4)
#     --only KINDS     comma-separated subset of the kinds below
#     --show N         print the first N differing files per kind (default 5)
#     --keep DIR       keep the per-implementation dumps in DIR
#
# The default corpus is Src/StdLib/ruby/4.0. For each file both
# implementations compute, and the driver compares:
#
#   sexp      Ripper.sexp(src)
#   sexp_raw  Ripper.sexp_raw(src)
#   lex       Ripper.lex(src)
#   tokenize  Ripper.tokenize(src)
#   events    every event a Ripper subclass sees, parser and scanner, in order,
#             each with the lineno and column it was dispatched at (a scanner
#             event with its token too) - what YARD, rdoc and irb build on
#
# For events a file that differs also reports how far the two streams agree.
#
# Run as `ruby Util/ripper-matrix.rb --dump OUT FILE...` it is the worker each
# implementation runs; OUT gets a Marshal dump of the results.

require 'rbconfig'
require 'tmpdir'

KINDS = %w[sexp sexp_raw lex tokenize events].freeze

def dump_mode(out, kinds, files)
  require 'ripper'
  tracer = Class.new(Ripper) do
    attr_reader :log

    def initialize(*)
      super
      @log = []
    end

    Ripper::PARSER_EVENT_TABLE.each_key do |event|
      define_method(:"on_#{event}") do |*_args|
        @log << [:P, event, lineno, column]
        event
      end
    end

    Ripper::SCANNER_EVENTS.each do |event|
      define_method(:"on_#{event}") do |token|
        @log << [:S, event, lineno, column, token]
        event
      end
    end

    def on_parse_error(_message)
      @log << [:E, :parse_error, lineno, column]
    end

    def compile_error(_message)
      @log << [:E, :compile_error, lineno, column]
    end

    def warn(*); end
    def warning(*); end
  end

  results = {}
  files.each do |file|
    src = File.binread(file).force_encoding(Encoding::UTF_8)
    entry = {}
    kinds.each do |kind|
      entry[kind] =
        begin
          case kind
          when 'sexp' then Ripper.sexp(src)
          when 'sexp_raw' then Ripper.sexp_raw(src)
          when 'lex'
            Ripper.lex(src).map { |pos, event, tok, state, *rest| [pos, event, tok, state.to_i, *rest] }
          when 'tokenize' then Ripper.tokenize(src)
          when 'events'
            parser = tracer.new(src, file)
            parser.parse
            parser.log
          end
        rescue Exception => e
          [:raised, e.class.name, e.message.to_s[0, 200]]
        end
    end
    results[file] = entry
  end
  File.binwrite(out, Marshal.dump(results))
end

def matching_prefix(a, b)
  return a.size if a == b
  return 0 unless a.is_a?(Array) && b.is_a?(Array)
  index = 0
  index += 1 while index < a.size && index < b.size && a[index] == b[index]
  index
end

def run_driver(argv)
  root = File.expand_path('..', __dir__)
  ironruby = File.join(root, 'ir.sh')
  cruby = 'ruby'
  jobs = 4
  kinds = KINDS
  show = 5
  keep = nil
  paths = []
  until argv.empty?
    arg = argv.shift
    case arg
    when '--ironruby' then ironruby = argv.shift
    when '--ruby' then cruby = argv.shift
    when '--jobs' then jobs = Integer(argv.shift)
    when '--only' then kinds = argv.shift.split(',')
    when '--show' then show = Integer(argv.shift)
    when '--keep' then keep = argv.shift
    else paths << arg
    end
  end
  paths << File.join(root, 'Src', 'StdLib', 'ruby', '4.0') if paths.empty?
  files = paths.flat_map { |path| File.directory?(path) ? Dir.glob(File.join(path, '**', '*.rb')).sort : [path] }
  abort 'no files' if files.empty?

  work = keep || Dir.mktmpdir('ripper-matrix')
  Dir.mkdir(work) unless File.directory?(work)
  script = File.expand_path(__FILE__)
  kind_arg = kinds.join(',')

  started = Time.now
  cruby_out = File.join(work, 'cruby.dump')
  system(*cruby.split, script, '--dump', cruby_out, kind_arg, *files) or abort 'CRuby worker failed'
  cruby_seconds = Time.now - started

  started = Time.now
  slices = files.each_slice((files.size + jobs - 1) / jobs).to_a
  workers = slices.each_with_index.map do |slice, index|
    out = File.join(work, "ironruby-#{index}.dump")
    [out, Process.spawn(*ironruby.split, script, '--dump', out, kind_arg, *slice)]
  end
  workers.each { |_out, pid| Process.wait(pid) }
  ironruby_seconds = Time.now - started

  expected = Marshal.load(File.binread(cruby_out))
  actual = {}
  workers.each do |out, _pid|
    abort "IronRuby worker did not write #{out}" unless File.exist?(out)
    actual.update(Marshal.load(File.binread(out)))
  end

  puts "#{files.size} files; CRuby #{cruby_seconds.round(1)}s, IronRuby #{ironruby_seconds.round(1)}s (#{jobs} jobs)"
  kinds.each do |kind|
    differing = files.reject { |file| expected[file][kind] == (actual[file] || {})[kind] }
    line = "#{kind.ljust(9)} #{files.size - differing.size}/#{files.size} files identical"
    if kind == 'events'
      total = files.sum { |file| expected[file][kind].size }
      agreed = files.sum { |file| matching_prefix(expected[file][kind], (actual[file] || {})[kind]) }
      line << "; #{agreed}/#{total} events agree before a file's first difference"
    end
    puts line
    differing.first(show).each do |file|
      a = expected[file][kind]
      b = (actual[file] || {})[kind]
      if a.is_a?(Array) && b.is_a?(Array) && kind != 'sexp' && kind != 'sexp_raw'
        index = matching_prefix(a, b)
        puts "  #{file}: first difference at #{index}/#{a.size}: CRuby #{a[index].inspect[0, 90]}, IronRuby #{b[index].inspect[0, 90]}"
      else
        puts "  #{file}"
      end
    end
  end
ensure
  FileUtils.rm_rf(work) if work && keep.nil? && defined?(FileUtils)
end

if ARGV[0] == '--dump'
  _flag, out, kinds, *files = ARGV
  dump_mode(out, kinds.split(','), files)
else
  require 'fileutils'
  require 'ripper'
  run_driver(ARGV.dup)
end
