#!/bin/bash
# Checks IronRuby embedded the plain way: a .NET program (Program.cs) that references the
# assemblies and calls Ruby.CreateEngine() and engine.Execute(code), nothing else.  The build
# output is copied into an otherwise empty directory - the assemblies and libprism, no Lib/, no
# source tree above it - and run from there:
#
#   1. checks.rb, a spread of the core library, prints what CRuby 4.0.6 prints
#      (checks.expected, from `ruby --disable-gems checks.rb`);
#   2. the files the core loads on demand are there (Kernel#pp, Monitor, Pathname#mkpath, ...),
#      the standard library proper is not (require "json" is a LoadError), nor is RubyGems;
#   3. threads racing to run an engine's first code all see the core library;
#   4. a host that names a standard library gets the prelude from there, and RubyGems only
#      when it asks; one that asks for the builtins alone ("NoPrelude") gets them.
#
# Usage: Util/embed-test/run.sh [--update]
#   --update     rewrite checks.expected with the `ruby` on PATH (must be CRuby 4.0.6)
#   TFM          target framework to build and run (default net8.0)
#   IR_CONFIG    Debug (default) or Release
#   DLR_SOURCE_DIR  the DLR's src/core, when it is not ../dlr next to the tree
set -e
HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="$(cd "$HERE/../.." && pwd)"
TFM="${TFM:-net8.0}"
IR_CONFIG="${IR_CONFIG:-Debug}"
DOTNET="${DOTNET:-dotnet}"
if ! command -v "$DOTNET" >/dev/null 2>&1 && [ -x /usr/local/dotnet/dotnet ]; then
  DOTNET=/usr/local/dotnet/dotnet
fi

if [ "$1" = "--update" ]; then
  version="$(ruby -e 'print RUBY_ENGINE, " ", RUBY_VERSION')"
  if [ "$version" != "ruby 4.0.6" ]; then
    echo "run.sh: checks.expected comes from CRuby 4.0.6, and \`ruby\` is $version" >&2
    exit 1
  fi
  ruby --disable-gems "$HERE/checks.rb" > "$HERE/checks.expected"
  echo "run.sh: wrote $HERE/checks.expected"
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

build_args=(-c "$IR_CONFIG" -p:IronRubyTargetFrameworks="$TFM" -nologo)
[ -n "$DLR_SOURCE_DIR" ] && build_args+=(-p:DlrSourceDir="$DLR_SOURCE_DIR")
if ! "$DOTNET" build "$HERE/EmbedTest.csproj" "${build_args[@]}" > "$work/build.log" 2>&1; then
  grep -E "error|Error" "$work/build.log" || tail -20 "$work/build.log"
  echo "run.sh: building EmbedTest failed" >&2
  exit 1
fi

# app/ one level down, so that even the loader's last-resort guess (../Lib next to the
# assemblies) names a directory that does not exist.
mkdir "$work/app"
cp -R "$HERE/bin/$IR_CONFIG/$TFM/." "$work/app/"
host() {
  "$DOTNET" "$work/app/EmbedTest.dll" "$@" 2>&1 | tr -d '\r'
}

failed=0
check() {  # check NAME EXPECTED ACTUAL
  if [ "$2" = "$3" ]; then
    echo "ok   $1"
  else
    echo "FAIL $1"
    diff <(printf '%s\n' "$2") <(printf '%s\n' "$3") | sed 's/^/     /' || true
    failed=1
  fi
}

# 1. The core library, compared with CRuby.
check "core library (checks.rb vs CRuby 4.0.6)" "$(tr -d '\r' < "$HERE/checks.expected")" "$(host "$HERE/checks.rb")"

# 2. What the core loads by itself, and where the line to the standard library is.
probe='
autoload = Object.autoload?(:Set)
dir = File.join(ENV.fetch("EMBED_TMP"), "a", "b")
Pathname(dir).mkpath
puts "Pathname#mkpath: #{File.directory?(dir)}"
puts "Monitor: #{Monitor.new.synchronize { :ok }}"
puts "ErrorHighlight: #{ErrorHighlight.respond_to?(:spot)}"
puts "Set#divide: #{Set[1, 2, 4].divide { |a, b| (a - b).abs == 1 }.size}"
puts "RubyGems: #{defined?(Gem).inspect}"
begin
  require "json"
  puts "json: loaded"
rescue LoadError => e
  puts "json: #{e.class}"
end
puts "core library from: #{autoload && File.basename(File.dirname(File.dirname(autoload)))}"
'
tmp="$work"
command -v cygpath >/dev/null 2>&1 && tmp="$(cygpath -m "$work")"   # a path Windows' dotnet can use
check "bare host" "$(printf '%s\n' \
  "Pathname#mkpath: true" "Monitor: ok" "ErrorHighlight: true" "Set#divide: 2" "RubyGems: nil" \
  "json: LoadError" "core library from: IronRuby.Libraries.dll")" "$(EMBED_TMP="$tmp" host -e "$probe")"

# 3. Threads racing to run the first code: whichever wins loads the core library, the
#    others wait for it.
check "threads" "$(printf '9\n%.0s' 1 2 3 4 5 6 7 8)" "$(host --threads 8 -e '[1, 2, 3].sum + (1..).first(2).sum')"

# 3b. The same through a ScriptScope the host filled, the other common way in.
check "scope" "42" "$(host --scope -e 'x + [1].sum')"

# 4. A host that names a standard library, asks for RubyGems, or wants the builtins alone.
stdlib_probe='
autoload = Object.autoload?(:Set)
begin
  require "json"
  puts "json: #{JSON.generate([1])}"
rescue LoadError => e
  puts "json: #{e.class}"
end
puts "core library from: #{autoload && File.basename(File.dirname(File.dirname(autoload)))}"
puts "RubyGems: #{defined?(Gem).inspect}"
'
check "standard library" "$(printf '%s\n' "json: [1]" "core library from: StdLib" "RubyGems: nil")" \
  "$(host --stdlib "$ROOT/Src/StdLib" -e "$stdlib_probe")"
check "RubyGems on request" '"constant" [3]' \
  "$(host --stdlib "$ROOT/Src/StdLib" --rubygems -e 'puts "#{defined?(Gem).inspect} #{[[1, 2].sum]}"')"
check "builtins alone" "false" "$(host --no-prelude -e 'puts [].respond_to?(:sum)')"

if [ "$failed" != 0 ]; then
  echo "run.sh: embedding checks failed"
  exit 1
fi
echo "run.sh: all embedding checks passed ($TFM, $IR_CONFIG)"
