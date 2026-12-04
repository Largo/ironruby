# What a call costs that resumes in the interpreter (IR_JIT_RESUME_INTERP=1, Src/Ruby/Runtime/Jit/JitResumeInterp.cs):
# W#run(o, 8) typed with no deopt, then with a Float at index 5 (the iteration's `s = s + @a[i]' fails its guard after
# `@count += 1' of the same iteration, and the call resumes at that statement in the loop) and at index 0 - the call's
# value is then a Float, which the body's Integer type cannot hold; the entry calls the wrapping whose value is boxed
# (JitCode.EntryLambda), so it is the call's value without more - and with an `o' of another class (`o.v = s' fails
# inside the attribute write's helper, which throws, in the first iteration, and the value stays an Integer). Resumes
# count as deopts of the body (JitResumeInterp.ResumeTyped), and a body that resumes on every call retires to its
# generic body: IR_JIT_RESUME_RETIRE=0 keeps it, to time the resume.
#
#   IR_JIT_RESUME_INTERP=1 IR_JIT_RESUME_RETIRE=0 IR_CONFIG=Release ./ir.sh Util/perf/resume-cost.rb
#   ruby Util/perf/resume-cost.rb                  # CRuby's (--yjit) for the same calls
#
# ns per call, wall clock and the thread's CPU time (the least of three rounds; CPU time moves less on a loaded machine).
class Acc; attr_accessor :v; def initialize; @v = 0; end; end
class W
  def initialize(a); @count = 0; @a = a; end
  attr_accessor :a
  def run(o, n)
    i = 0
    s = 0
    while i < n
      @count += 1
      s = s + @a[i]
      o.v = s
      i += 1
    end
    s
  end
end
class Other; attr_reader :sets; def initialize; @sets = 0; end; def v=(x); @sets += 1; end; end
# (defined before the warm-up: a method defined after it moves the method version, and the first timed call would
# not find its typed body current)
def time(n)
  w0 = Process.clock_gettime(Process::CLOCK_MONOTONIC)
  c0 = Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID)
  n.times { yield }
  [(Process.clock_gettime(Process::CLOCK_MONOTONIC) - w0) * 1e9 / n, (Process.clock_gettime(Process::CLOCK_THREAD_CPUTIME_ID) - c0) * 1e9 / n]
end
w = W.new([1, 2, 3, 4, 5, 6, 7, 8]); o = Acc.new; other = Other.new
200_000.times { w.run(o, 8) }
best = Hash.new { |h, k| h[k] = [Float::INFINITY, Float::INFINITY] }
cases = [['no deopt', [1, 2, 3, 4, 5, 6, 7, 8], o, 500_000], ['deopt at iteration 6', [1, 2, 3, 4, 5, 6.5, 7, 8], o, 100_000],
         ['deopt at iteration 1', [1.5, 2, 3, 4, 5, 6, 7, 8], o, 100_000],
         ['deopt at 1, value fits', [1, 2, 3, 4, 5, 6, 7, 8], other, 100_000]]
3.times do
  cases.each do |label, a, receiver, n|
    w.a = a
    wall, cpu = time(n) { w.run(receiver, 8) }
    best[label] = [[best[label][0], wall].min, [best[label][1], cpu].min]
  end
end
cases.each { |label, _, _, _| printf "%-24s %8.0f ns/call wall %8.0f ns/call cpu\n", label, *best[label] }
