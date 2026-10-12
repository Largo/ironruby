/* ****************************************************************************
 *
 * Copyright (c) Microsoft Corporation. 
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A 
 * copy of the license can be found in the License.html file at the root of this distribution. If 
 * you cannot locate the  Apache License, Version 2.0, please send an email to 
 * ironruby@microsoft.com. By using this source code in any fashion, you are agreeing to be bound 
 * by the terms of the Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 *
 * ***************************************************************************/

using System;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Hosting;
using IronRuby.Runtime;
using Microsoft.Scripting.Hosting;
using Microsoft.Scripting.Hosting.Providers;
using Microsoft.Scripting.Hosting.Shell;
using System.IO;

internal sealed class Host : RubyConsoleHost {
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    private static void OnCancelKey(ConsoleCancelEventArgs ev, RubyContext context, Thread mainThread) {
        if (ev.SpecialKey == ConsoleSpecialKey.ControlC) {
            ev.Cancel = true;
            Action handler = context.InterruptSignalHandler;

            if (handler != null) {
                try {
                    handler();
                } catch (Exception e) {
                    RubyUtils.RaiseAsyncException(mainThread, e);
                }
            }
        }
    }

    protected override IConsole CreateConsole(ScriptEngine engine, CommandLine commandLine, ConsoleOptions options) {
        IConsole console = base.CreateConsole(engine, commandLine, options);

        Thread mainThread = Thread.CurrentThread;
        RubyContext context = (RubyContext)HostingHelpers.GetLanguageContext(engine);
        context.InterruptSignalHandler = delegate() { RubyUtils.RaiseAsyncException(mainThread, new Interrupt()); };
        ((BasicConsole)console).ConsoleCancelEventHandler = delegate(object sender, ConsoleCancelEventArgs e) {
            OnCancelKey(e, context, mainThread); 
        };

        return console;
    }

    protected override ConsoleOptions ParseOptions(string/*!*/[]/*!*/ args, ScriptRuntimeSetup/*!*/ runtimeSetup, LanguageSetup/*!*/ languageSetup) {
        var rubyOptions = (RubyConsoleOptions)base.ParseOptions(args, runtimeSetup, languageSetup);
        if (rubyOptions == null) {
            return null;
        }

        if (rubyOptions.ChangeDirectory != null) {
            Environment.CurrentDirectory = rubyOptions.ChangeDirectory;
        }

        if (rubyOptions.DisplayVersion && (rubyOptions.Command != null || rubyOptions.FileName != null)) {
            Console.WriteLine(RubyContext.MakeDescriptionString(), Style.Out);
        }

        return rubyOptions;
    }

    // ruby -v / --version print RUBY_DESCRIPTION
    protected override void PrintVersion() {
        Console.WriteLine(RubyContext.MakeDescriptionString());
    }

    protected override void ReportInvalidOption(InvalidOptionException e) {
        Console.Error.WriteLine(e.Message);
    }

    // Start-up - the runtime, the prelude and RubyGems - allocates about 130 MB, a third of which stays
    // alive, and the workstation GC's gen0 budget of a few MB turned that into ~36 collections (4 of
    // them gen2): ~280 ms of GC pauses in `ir -e 1`. So the process starts in a no-GC region covering
    // the first 192 MB it allocates. A short script never collects at all; a longer one runs into the
    // end of the region, gets one collection there, and from then on the GC runs with its defaults.
    // GC.start ends the region early, as it should. The price is peak memory: nothing allocated in
    // the first 192 MB is freed before that first collection.
    private const long StartupNoGCRegionBytes = 192L << 20;

    private static void BeginStartupNoGCRegion() {
        try {
            GC.TryStartNoGCRegion(StartupNoGCRegionBytes);
        } catch (ArgumentOutOfRangeException) {
            // more than a GC heap hard limit (a small container) allows: start up as usual
        } catch (InvalidOperationException) {
        }
    }

    [STAThread]
    [RubyStackTraceHidden]
    static int Main(string[] args) {
        BeginStartupNoGCRegion();
        if (Array.IndexOf(args, "-X:UsePrism") >= 0) {
            args = Array.FindAll(args, a => a != "-X:UsePrism");
            RubyContext.AlternativeParser = IronRuby.Prism.PrismAstBridge.Parse;
        }
        return new Host().Run(args);
    }
}
