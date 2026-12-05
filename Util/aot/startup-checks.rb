# Behaviour the startup library (IronRuby.Startup.dll, Util/aot/README.md part D) must not change: what this
# prints has to be the same with the library and without it (IR_STARTUP_DLL=none). check-startup.sh runs it both
# ways and compares.
require "coverage"
require "tmpdir"

def frames(n = 3)
  yield
  "no exception"
rescue Exception => e
  e.backtrace.first(n).map { |f| f.sub(/^.*\//, "") }.join(" | ")
end

# Coverage started at run time (SimpleCov, test runners) measures what is required after it, precompiled or not.
Coverage.start(lines: true)
require "optparse"
require "delegate"
result = Coverage.result
%w[optparse.rb delegate.rb].each do |f|
  key = result.keys.find { |k| k.end_with?("/" + f) }
  puts "coverage #{f}: #{key ? result[key][:lines].compact.size : 'MISSING'}"
end

# Frame labels the runtime gives a method when its def runs: module functions (both copies), class << Time,
# Dir::Tmpname's module_function, a Kernel function called with a receiver.
require "fileutils"
require "time"
puts "FileUtils.mkdir_p: " + frames { FileUtils.mkdir_p("/proc/startup-checks/x") }
puts "Time.parse: " + frames(1) { Time.parse("garbage!!") }
puts "Time.iso8601: " + frames(1) { Time.iso8601("bad") }
# the line of a raise in an if's branch of a precompiled method with a loop (its frame record's line, not the line table's)
puts "Time.strptime: " + frames(1) { Time.strptime("x", "%Y") }
puts "Integer: " + frames(2) { Integer("zz") }
puts "Kernel.Integer: " + frames(2) { Kernel.Integer("zz") }
puts "Dir::Tmpname.create: " + frames(4) { Dir::Tmpname.create("x", "/proc/startup-checks") { |p| Dir.mkdir(p) } }
included = Object.new.extend(FileUtils)
puts "FileUtils#mkdir_p: " + frames { included.send(:mkdir_p, "/proc/startup-checks/y") }

# A def compiled from its source (the instance copy of a module function) keeps its file's frozen_string_literal.
class String
  alias_method :__startup_checks_chomp, :chomp
  def chomp(*args)
    $startup_checks_frozen = args[0].frozen?
    __startup_checks_chomp(*args)
  end
end
included.send(:remove_trailing_slash, "a/")
puts "frozen literal (instance copy): #{$startup_checks_frozen}"
FileUtils.send(:remove_trailing_slash, "b/")
puts "frozen literal (module function): #{$startup_checks_frozen}"
class String
  alias_method :chomp, :__startup_checks_chomp
end

# irb's Tab completion: irb/completion.rb refines Binding (eval_methods), which compiled code does not run, so the
# compiler leaves it out of the library; compiled, completion raised NoMethodError.
require "irb"
require "irb/completion"
puts "irb completion: " + IRB::RegexpCompletor.new.completion_candidates("", "Strin", "", bind: binding).inspect

# Interpolated strings with literal parts, which precompiled code makes from text.
f = Fiber.new { 1 }
puts "Fiber#inspect: " + f.inspect.sub(/0x\h+/, "0x").sub(/ \S+:\d+/, " file:line")
puts "interpolation: " + "#{[:a, 1].map(&:to_s).join}:#{1 + 1}-x".inspect

# Another thread's backtrace shows the precompiled methods and blocks that run a block or a loop (PrecompiledFrames),
# among its interpreted frames. (Consecutive repeats are folded: without the library Kernel#sleep, which ruby4.rb
# wraps, is reported twice.)
require "set"
require "monitor"
monitor = Monitor.new
mixin = Object.new.extend(MonitorMixin)
threads = {
  "loop" => Thread.new { loop { sleep } },
  "Set#each" => Thread.new { Set[1].each { sleep } },
  "Monitor#synchronize" => Thread.new { monitor.synchronize { sleep } },
  "MonitorMixin#mon_synchronize" => Thread.new { mixin.mon_synchronize { Set[1, 2].each { |x| loop { sleep } } } },
  "then" => Thread.new { 1.then { sleep } },
}
sleep 0.05 until threads.values.all? { |t| t.status == "sleep" }
threads.each do |name, t|
  frames = t.backtrace.map { |f| f.sub(/^.*\//, "") }.chunk_while { |a, b| a == b }.map(&:first)
  puts "Thread#backtrace (#{name}): " + frames.join(" | ")
end
puts "Thread#backtrace_locations: " + threads["Set#each"].backtrace_locations.map(&:label).chunk_while { |a, b| a == b }.map(&:first).join(" | ")
threads.each_value(&:kill)

# Kernel#require_relative and #__dir__ called from precompiled code take the caller's file from what that code noted
# for the call (PrecompiledCode.TakeNotedCallerPath), not from the stack: RubyGems' __dir__s at the top level and in a
# method, and the require_relatives of RubyGems' list command, resolve to the same files either way.
stdlib = ->(s) { s.to_s.sub(%r{.*/Src/StdLib/}, "") }
puts "Gem::RUBYGEMS_DIR: " + stdlib.(Gem::RUBYGEMS_DIR)
puts "Gem.autoload?(:Installer): " + stdlib.(Gem.autoload?(:Installer))
# ... and an autoload whose path argument calls __dir__ still records where the autoload is (its own noted location).
puts "Gem.const_source_location(:Installer): " + Gem.const_source_location(:Installer).map(&stdlib).join(":")
puts "Gem.ironruby_stdlib_dirs: " + Gem.ironruby_stdlib_dirs.map(&stdlib).join(" ")
before = $LOADED_FEATURES.size
require "rubygems/commands/list_command"
puts "list_command: #{$LOADED_FEATURES.size - before} files, " + $LOADED_FEATURES[before..].map(&stdlib).first(5).join(" ")
