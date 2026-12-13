# frozen_string_literal: true
# ext/-test-/sanitizers in Ruby: whether the interpreter was built with AddressSanitizer or
# LeakSanitizer. IronRuby is built with neither. Without it Test::Sanitizers is undefined, and
# TestProcess#test_rlimit_nofile, which asks it directly rather than through core_assertions'
# `sanitizers`, ended in NameError.
module Test
  class Sanitizers
    def self.asan_enabled? = false
    def self.lsan_enabled? = false
  end
end
