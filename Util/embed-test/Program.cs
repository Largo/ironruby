// A .NET program embedding IronRuby.  The default is the plain way - Ruby.CreateEngine() and
// engine.Execute(code), nothing configured - which is what the core library has to be complete
// under.  The options exist to check the other ways a host may set an engine up.
//
//   EmbedTest FILE.rb             run the file's text with engine.Execute
//   EmbedTest -e CODE             run CODE with engine.Execute
//   EmbedTest --stdlib DIR ...    first give the engine a standard library (the Lib layout:
//                                 DIR/ironruby, DIR/ruby/4.0, ...) through the
//                                 "StandardLibrary" option
//   EmbedTest --rubygems ...      also boot RubyGems (needs --stdlib): RequiredPaths
//   EmbedTest --no-prelude ...    ask for the builtins only ("NoPrelude")
//   EmbedTest --threads N ...     run the code on N threads at once, as the engine's first code
//   EmbedTest --time ...          report how long creating the engine and running the code took

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using IronRuby;
using Microsoft.Scripting.Hosting;

string stdlib = null, code = null;
bool rubygems = false, noPrelude = false, time = false;
int threads = 0;

for (int i = 0; i < args.Length; i++) {
    switch (args[i]) {
        case "--stdlib": stdlib = args[++i]; break;
        case "--rubygems": rubygems = true; break;
        case "--no-prelude": noPrelude = true; break;
        case "--threads": threads = int.Parse(args[++i]); break;
        case "--time": time = true; break;
        case "-e": code = args[++i]; break;
        default: code = File.ReadAllText(args[i]); break;
    }
}
if (code == null) {
    Console.Error.WriteLine("usage: EmbedTest [--stdlib DIR] [--rubygems] [--no-prelude] [--threads N] [--time] (FILE | -e CODE)");
    return 2;
}

var clock = Stopwatch.StartNew();
ScriptEngine engine;
if (stdlib == null && !rubygems && !noPrelude) {
    engine = Ruby.CreateEngine();
} else {
    engine = Ruby.CreateEngine(setup => {
        if (stdlib != null) setup.Options["StandardLibrary"] = Path.GetFullPath(stdlib);
        if (rubygems) setup.Options["RequiredPaths"] = new List<string> { "gem_prelude.rb" };
        if (noPrelude) setup.Options["NoPrelude"] = true;
    });
}
double created = clock.Elapsed.TotalMilliseconds;

if (threads > 0) {
    // All of them start the engine's very first code together: whichever gets there first
    // loads the core library and the others must wait for it, not run without it.
    var results = new string[threads];
    var start = new ManualResetEventSlim();
    var workers = new List<Thread>();
    for (int t = 0; t < threads; t++) {
        int n = t;
        var worker = new Thread(() => {
            start.Wait();
            try {
                results[n] = Convert.ToString(engine.Execute(code));
            } catch (Exception e) {
                results[n] = e.GetType().Name + ": " + e.Message;
            }
        });
        worker.Start();
        workers.Add(worker);
    }
    start.Set();
    foreach (var worker in workers) worker.Join();
    foreach (var result in results) Console.WriteLine(result);
} else {
    engine.Execute(code);
}

if (time) {
    Console.Error.WriteLine("create {0:F1} ms, run {1:F1} ms", created, clock.Elapsed.TotalMilliseconds - created);
}
return 0;
