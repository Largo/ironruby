# File.open of paths that are not there, not directories, and there (perf/enoent: on Linux a faccessat(2) finds ENOENT and
# ENOTDIR before the CLR's open does, and anything else goes on to that open). The output must be the same with
# IR_NATIVE_MISSING=0 and on the base build. CRuby's messages differ from IronRuby's by "@ rb_sysopen", which is older.
#
#   ./ir.sh Util/file-missing-matrix.rb; IR_NATIVE_MISSING=0 ./ir.sh Util/file-missing-matrix.rb
P = __FILE__
paths = ["/nonexistent/zz", "/tmp/zz_missing_file", P + "/x", "", "zz_rel_missing", "/tmp", "/proc/self/zz", "/tmp/aé_missing", "/dev/null", P]
paths.each do |path|
  begin
    f = File.open(path); p [path.sub(P, "P"), :ok, f.class]; f.close
  rescue SystemCallError, IOError => e
    p [path.sub(P, "P"), e.class, e.message.sub(P, "P"), e.errno]
  end
end
p((File.read("/nonexistent") rescue $!.class), (File.new("/nope/x", "r") rescue $!.class), (IO.read("/nope") rescue $!.class))
p((File.open("/tmp/zz_w_missing_#{$$}", "w") { 1 }), File.exist?("/tmp/zz_w_missing_#{$$}"))
File.delete("/tmp/zz_w_missing_#{$$}")
# relative paths after a chdir, a dangling symlink, a symlink loop, a name too long
require "tmpdir"
Dir.mktmpdir do |d|
  Dir.chdir(d) do
    File.write("here", "x")
    File.symlink("gone", "dangling")
    File.symlink("loop", "loop")
    ["here", "nothere", "here/x", "dangling", "loop", "a" * 300, "./sub/../here"].each do |path|
      begin
        File.open(path) { |f| p [path[0, 20], :ok, f.read] }
      rescue SystemCallError => e
        p [path[0, 20], e.class, e.message.sub(d, "D")[0, 60]]
      end
    end
  end
end
