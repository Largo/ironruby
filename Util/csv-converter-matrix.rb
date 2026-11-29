# Differential matrix for CSV's :integer and :float converters (IronRuby passes exception: false instead of
# rescuing a raise): OLD is the converters as CRuby's csv writes them; each line prints both results and must say
# no MISMATCH, and the whole output must be CRuby's (`ruby Util/csv-converter-matrix.rb`).
require 'csv'
E = Encoding.find("UTF-8")
OLD = { integer: lambda { |f| Integer(f.encode(E)) rescue f }, float: lambda { |f| Float(f.encode(E)) rescue f } }
ins = ["1", " 12 ", "-3", "+4", "0x1A", "0b11", "0o17", "017", "08", "1_000", "1__0", "_1", "1_", "", " ", "1.5", "1e5", "1.e5", ".5", "5.",
  "1e", "Infinity", "NaN", "item 1", "2026-01-11", "1\0", "\0", "１２", "12abc", "0x", "-0", "1e400", "-1e400", "0.1E-3", "  -1.25e+3\n",
  "1" * 30, "\xff".dup.force_encoding("BINARY"), "\xff1".dup.force_encoding("UTF-8"), "12".encode("UTF-16LE"), "3".encode("ISO-8859-1"),
  "é", nil, 5, 2.5, :sym, "1".freeze, "0d12", "1/2", "1r"]
ins.each do |x|
  %i[integer float].each do |k|
    a = (OLD[k].call(x.dup) rescue "raised #{$!.class}") rescue nil
    b = (CSV::Converters[k].call(x.frozen? ? x : (x.dup rescue x)) rescue "raised #{$!.class}")
    puts "#{k} #{x.inspect}: #{a.inspect} #{a.class} #{a.equal?(x) ? 'same' : ''} | #{b.inspect} #{b.class}" + (a == b || (a.is_a?(Float) && a.nan? && b.is_a?(Float) && b.nan?) ? "" : "   MISMATCH")
  end
end
p $!
p CSV.parse("a,b\n1,x\n2.5,\"q\"\n", headers: true, converters: :numeric).map(&:to_h)
p CSV.parse_line("1,2.0,x,,\"\"", converters: :all)
