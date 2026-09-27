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
//   EmbedTest --scope ...         run the code in a ScriptScope holding x = 41, and print its value
//   EmbedTest --threads N ...     run the code on N threads at once, as the engine's first code
//   EmbedTest --engines N ...     create N engines one after another, each running the code
//   EmbedTest --time ...          report how long creating each engine and running the code took

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using IronRuby;
using Microsoft.Scripting.Hosting;

string stdlib = null, code = null;
bool rubygems = false, noPrelude = false, time = false, withScope = false;
int threads = 0, engines = 1;

for (int i = 0; i < args.Length; i++) {
    switch (args[i]) {
        case "--stdlib": stdlib = args[++i]; break;
        case "--rubygems": rubygems = true; break;
        case "--no-prelude": noPrelude = true; break;
        case "--scope": withScope = true; break;
        case "--threads": threads = int.Parse(args[++i]); break;
        case "--engines": engines = int.Parse(args[++i]); break;
        case "--time": time = true; break;
        case "-e": code = args[++i]; break;
        default: code = File.ReadAllText(args[i]); break;
    }
}
if (code == null) {
    Console.Error.WriteLine("usage: EmbedTest [--stdlib DIR] [--rubygems] [--no-prelude] [--scope] [--threads N] [--engines N] [--time] (FILE | -e CODE)");
    return 2;
}

for (int e = 0; e < engines; e++) {
    var clock = Stopwatch.StartNew();
    TimeSpan cpu0 = Process.GetCurrentProcess().TotalProcessorTime;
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
    TimeSpan cpu1 = Process.GetCurrentProcess().TotalProcessorTime;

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
                } catch (Exception ex) {
                    results[n] = ex.GetType().Name + ": " + ex.Message;
                }
            });
            worker.Start();
            workers.Add(worker);
        }
        start.Set();
        foreach (var worker in workers) worker.Join();
        foreach (var result in results) Console.WriteLine(result);
    } else if (withScope) {
        // The other common way in: variables handed over in a scope, the result taken back.
        ScriptScope scope = engine.CreateScope();
        scope.SetVariable("x", 41);
        Console.WriteLine(engine.Execute(code, scope));
    } else {
        engine.Execute(code);
    }

    if (time) {
        TimeSpan cpu2 = Process.GetCurrentProcess().TotalProcessorTime;
        Console.Error.WriteLine("create {0:F0} ms (cpu {1:F0} ms), run {2:F0} ms (cpu {3:F0} ms)",
            created, (cpu1 - cpu0).TotalMilliseconds, clock.Elapsed.TotalMilliseconds - created, (cpu2 - cpu1).TotalMilliseconds);
    }
}
return 0;
