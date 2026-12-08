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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting;
using Microsoft.Scripting.Interpreter;

namespace IronRuby.Runtime {
    public sealed class RubyStackTraceBuilder {
#if FEATURE_STACK_TRACE
        private readonly RubyArray/*!*/ _trace;
        private readonly bool _hasFileAccessPermission;
        private readonly bool _needsClrFileInfo;
        private readonly bool _exceptionDetail;
        private readonly RubyEncoding/*!*/ _encoding;
        private IList<InterpretedFrameInfo> _interpretedFrames;
        private int _interpretedFrameIndex;
        // Frames reported with the source info of the next frame out that has its own: a library
        // method's, and a core method written in Ruby (see IsInternalFile). Innermost first.
        private readonly List<string>/*!*/ _deferredMethodNames = new List<string>();
        private bool _lastDeferredIsLibrary;
        private readonly RubyContext/*!*/ _context;
        // TracePoint's c_call location needs the frame that really made the call, which inside a
        // core method written in Ruby is that method's own, not its caller's.
        private bool _keepInternalFrames;
        // The interpreted frames themselves, parallel to _interpretedFrames, when the trace is of
        // the live stack: the scope of one that is running a compiled loop knows the loop's line.
        private List<InterpretedFrame> _liveInterpretedFrames;
        // Frames whose line is still the first line of their lambda (see CompiledFrameLines); null
        // while there are none.
        private CompiledFrameLines _compiledFrameLines;
        // The lambda id of the Ruby frame added last, to tell a JIT entry stub from the Ruby
        // frame it has already been reported as (see JitEntryPrefix).
        private int _lastFrameId;

        private RubyStackTraceBuilder(RubyContext/*!*/ context) {
            _context = context;
            _needsClrFileInfo = NeedsClrFileInfo(context);
            _hasFileAccessPermission = _needsClrFileInfo && DetectFileAccessPermissions();
            _exceptionDetail = context.Options.ExceptionDetail;
            _encoding = context.GetPathEncoding();
            _trace = new RubyArray();
        }
        
        internal RubyStackTraceBuilder(RubyContext/*!*/ context, Exception/*!*/ exception, StackTrace catchSiteTrace, bool isCatchSiteInterpreted) 
            : this(context) {
            // Compiled trace: contains frames starting with the throw site up to the first filter/catch that the exception was caught by:
            StackTrace throwSiteTrace = GetClrStackTrace(exception, _needsClrFileInfo);
            _interpretedFrames = InterpretedFrame.GetExceptionStackTrace(exception);

            AddCalleeFrame(RubyExceptionData.TryGetInstance(exception));

            StackFrame[] throwSiteFrames = throwSiteTrace.GetFrames();
            AddBacktrace(throwSiteFrames, 0, false);

            // Compiled trace: contains frames above and including the first Ruby filter/catch site that the exception was caught by:
            if (catchSiteTrace != null) {
                // Interpreted: skip one interpreter Run method frame - it was already matched with the last processed
                // interpreted frame. Unless the exception was raised by one of that frame's own handlers (a `raise' in
                // a rescue clause): the interpreter runs a handler in a helper called from Run, and the helper is what
                // caught the exception, so the throw-site trace stops short of the frame's Run method and the frame is
                // still to come. Skipping it there cost the backtrace its outermost frame (a script's '<main>').
                // Compiled: skip the catch-site frame, the first Ruby frame of the trace - it is already included. (Not
                // the first entry: a core method written in Ruby adds none of its own, and skipping an entry there
                // dropped the frame of the builtin it called - RubyGems' Kernel#require lost 'Kernel#require'.)
                AddBacktrace(catchSiteTrace.GetFrames(), 0,
                    isCatchSiteInterpreted && EndsInInterpretedFrame(throwSiteFrames), !isCatchSiteInterpreted);
            }
        }

        /// <summary>
        /// The frame of the method an error was raised on entry to (RubyExceptionData.SetCalleeFrame):
        /// a method written in Ruby at its own line, a builtin - or a core method written in Ruby -
        /// at the line of the frame that called it, which is the first one to follow.
        /// </summary>
        private void AddCalleeFrame(RubyExceptionData data) {
            if (data == null || data.CalleeFrameLabel == null) {
                return;
            }
            if (data.CalleeFrameFile != null && !IsInternalFile(data.CalleeFrameFile)) {
                _trace.Add(MutableString.Create(FormatFrame(data.CalleeFrameFile, data.CalleeFrameLine, data.CalleeFrameLabel), _encoding));
            } else {
                _deferredMethodNames.Add(data.CalleeFrameLabel);
                // a builtin that made the call keeps its own frame ("Kernel#public_send")
                _lastDeferredIsLibrary = false;
            }
        }

        private static bool EndsInInterpretedFrame(StackFrame[] frames) {
            if (frames == null) {
                return false;
            }
            for (int i = frames.Length - 1; i >= 0; i--) {
                MethodBase method = frames[i].GetMethod();
                if (method != null) {
                    return InterpretedFrame.IsInterpretedFrame(method);
                }
            }
            return false;
        }

        internal RubyStackTraceBuilder(RubyContext/*!*/ context, int skipFrames)
            : this(context, skipFrames, false) {
        }

        internal RubyStackTraceBuilder(RubyContext/*!*/ context, int skipFrames, bool keepInternalFrames)
            : this(context) {
            _keepInternalFrames = keepInternalFrames;
            var trace = GetClrStackTrace(null, _needsClrFileInfo);

            var current = InterpretedFrame.CurrentFrame.Value;
            if (current != null) {
                _interpretedFrames = new List<InterpretedFrameInfo>(current.GetStackTraceDebugInfo());
                _liveInterpretedFrames = new List<InterpretedFrame>(_interpretedFrames.Count);
                for (var frame = current; frame != null; frame = frame.Parent) {
                    _liveInterpretedFrames.Add(frame);
                }
            }

            AddBacktrace(trace.GetFrames(), skipFrames, false);
        }

        /// <summary>
        /// Builds a backtrace for a thread other than the caller's from that thread's interpreted frame
        /// chain, which the interpreter maintains as a linked list hanging off a thread-local and which
        /// any thread may read.  A CLR stack walk is not an option here - .NET Core has no
        /// StackTrace(Thread) and no Thread.Suspend - so this is what there is, and it costs nothing
        /// when nobody asks: the chain is already there for the owning thread's own backtraces.
        ///
        /// The thread is running while we read, so the result is a snapshot rather than an instant.
        /// Frames are not recycled, so a frame that was left while we were walking still points at its
        /// old parent and the walk terminates; the depth cap is there for the case where it somehow
        /// does not.
        /// </summary>
        internal RubyStackTraceBuilder(RubyContext/*!*/ context, InterpretedFrame frame)
            : this(context) {

            for (int depth = 0; frame != null && depth < MaxThreadBacktraceDepth; depth++, frame = frame.Parent) {
                string methodName = frame.Name;
                if (methodName == InterpretedCallSiteName) {
                    continue;
                }

                string file;
                int line;
                var debugInfo = frame.GetDebugInfo(frame.InstructionIndex);
                bool cleared = debugInfo != null && debugInfo.IsClear;
                if (debugInfo != null) {
                    file = debugInfo.FileName;
                    line = cleared ? 0 : debugInfo.StartLine;
                } else {
                    file = null;
                    line = 0;
                }

                // Frames the interpreter runs on behalf of the DLR rather than of Ruby have no encoded
                // Ruby name; they are not part of a Ruby backtrace and MRI has nothing to put in their
                // place, so leave them out.
                int frameId;
                if (!TryParseRubyMethodName(ref methodName, ref file, ref line, out frameId)) {
                    continue;
                }

                // spinning in a loop the interpreter compiled: the loop keeps its line in the scope
                if (cleared) {
                    TryGetScopeLine(frame, frameId, ref line);
                }

                if (IsInternalFile(file)) {
                    if (IsInternalMethodFrame(methodName)) {
                        _deferredMethodNames.Add(methodName);
                    }
                    continue;
                }

                foreach (var deferred in _deferredMethodNames) {
                    _trace.Add(MutableString.Create(FormatFrame(file, line, deferred), _encoding));
                }
                _deferredMethodNames.Clear();

                _trace.Add(MutableString.Create(FormatFrame(file, line, methodName), _encoding));
            }
        }

        private const int MaxThreadBacktraceDepth = 10000;

        /// <summary>
        /// The file and line of the innermost Ruby frame, taken from the interpreter's own frame
        /// chain rather than from a CLR stack walk. This is what backtrace[0] reports, but without
        /// the cost of `new StackTrace(true)` (~1ms: it reads the PDBs of every frame on the CLR
        /// stack), which matters for the callers that only want a location - Module#const_set and
        /// Module#autoload, which the core library runs hundreds of times at startup.
        ///
        /// Returns false when there is no interpreted frame to read, in which case the caller falls
        /// back to the stack walk.
        /// </summary>
        internal static bool TryGetInterpretedFrameLocation(out string file, out int line) {
            file = null;
            line = 0;
#if FEATURE_STACK_TRACE
            var frame = InterpretedFrame.CurrentFrame.Value;
            for (int depth = 0; frame != null && depth < MaxThreadBacktraceDepth; depth++, frame = frame.Parent) {
                string methodName = frame.Name;
                if (methodName == InterpretedCallSiteName) {
                    continue;
                }

                string frameFile;
                int frameLine;
                var debugInfo = frame.GetDebugInfo(frame.InstructionIndex);
                bool cleared = debugInfo != null && debugInfo.IsClear;
                if (debugInfo != null) {
                    frameFile = debugInfo.FileName;
                    frameLine = cleared ? 0 : debugInfo.StartLine;
                } else {
                    frameFile = null;
                    frameLine = 0;
                }

                int frameId;
                if (!TryParseRubyMethodName(ref methodName, ref frameFile, ref frameLine, out frameId)) {
                    continue;
                }
                if (cleared) {
                    TryGetScopeLine(frame, frameId, ref frameLine);
                }

                // A frame of the Ruby half of the core library is reported at its caller's location,
                // so it is not the answer either - keep walking out.
                if (IsInternalFile(frameFile)) {
                    continue;
                }

                if (frameFile == null) {
                    return false;
                }

                file = frameFile;
                line = frameLine;
                return true;
            }
#endif
            return false;
        }

        /// <summary>
        /// Whether a CLR stack walk has to read file and line info out of the PDBs. Only a debug-mode
        /// run has any use for it: a Ruby frame carries its own file and line (in the interpreter's
        /// debug info, or encoded in the method name), and the frames that would answer from a PDB are
        /// IronRuby's own, which never reach the Ruby backtrace. Asking for it costs on the order of a
        /// millisecond per stack walk - i.e. per raise - since the CLR then loads and reads the PDB of
        /// every assembly on the stack.
        /// </summary>
        private static bool NeedsClrFileInfo(RubyContext/*!*/ context) {
            // only the modes that report CLR frames pay for symbol resolution
            return context.Options.ExceptionDetail || context.DomainManager.Configuration.DebugMode;
        }

        [MethodImpl(MethodImplOptions.NoInlining)] // CF
        internal static StackTrace GetClrStackTrace(Exception exception, bool needFileInfo) {
            return exception != null ? new StackTrace(exception, needFileInfo) : new StackTrace(needFileInfo);
        }

        [MethodImpl(MethodImplOptions.NoInlining)] // CF
        private static string GetFileName(StackFrame/*!*/ frame) {
            return frame.GetFileName();
        }

        [MethodImpl(MethodImplOptions.NoInlining)] // CF
        private static string/*!*/ GetAssemblyName(Assembly/*!*/ assembly) {
            return assembly.GetName().Name;
        }

        private void InitializeInterpretedFrames() {
        }

        public RubyArray/*!*/ RubyTrace {
            get { return _trace; }
        }

        private const int NextFrameLine = Int32.MinValue;
        internal const string InterpretedCallSiteName = "CallSite.Target";

        private void AddBacktrace(IEnumerable<StackFrame> stackTrace, int skipFrames, bool skipInterpreterRunMethod) {
            AddBacktrace(stackTrace, skipFrames, skipInterpreterRunMethod, false);
        }

        private void AddBacktrace(IEnumerable<StackFrame> stackTrace, int skipFrames, bool skipInterpreterRunMethod, bool skipCompiledRubyFrame) {
            if (stackTrace != null) {
                foreach (var frame in InterpretedFrame.GroupStackFrames(stackTrace)) {
                    string methodName, file;
                    int line;
                    // The id of the Ruby lambda the frame runs (0 for any other frame), and whether
                    // its line is the one it is at rather than the one its lambda starts on.
                    int frameId;
                    bool lineKnown;

                    if (_interpretedFrames != null && _interpretedFrameIndex < _interpretedFrames.Count
                        && InterpretedFrame.IsInterpretedFrame(frame.GetMethod())) {

                        if (skipInterpreterRunMethod) {
                            skipInterpreterRunMethod = false;
                            continue;
                        }

                        int index = _interpretedFrameIndex++;
                        InterpretedFrameInfo info = _interpretedFrames[index];

                        // A cleared sequence point (0xFEEFEE) is where a frame waits on a loop the
                        // interpreter compiled: the line is in the frame's scope, where the loop's own
                        // compiled sequence points keep it (see TryGetScopeLine).
                        lineKnown = info.DebugInfo == null || !info.DebugInfo.IsClear;
                        if (info.DebugInfo != null) {
                            file = info.DebugInfo.FileName;
                            line = lineKnown ? info.DebugInfo.StartLine : 0;
                        } else {
                            file = null;
                            line = 0;
                        }
                        methodName = info.MethodName;

                        // TODO: We need some more general way to recognize and parse non-Ruby interpreted frames
                        TryParseRubyMethodName(ref methodName, ref file, ref line, out frameId);

                        if (methodName == InterpretedCallSiteName) {
                            // ignore ruby interpreted call sites
                            continue;
                        }

                        if (!lineKnown && _liveInterpretedFrames != null && index < _liveInterpretedFrames.Count) {
                            lineKnown = TryGetScopeLine(_liveInterpretedFrames[index], frameId, ref line);
                        }
                    } else if (TryGetStackFrameInfo(frame, out methodName, out file, out line, out frameId, out lineKnown)) {
                        // special case: the frame will be added with the next frame's source info:
                        if (line == NextFrameLine) {
                            // of library methods calling one another only the outermost is reported
                            if (_lastDeferredIsLibrary) {
                                _deferredMethodNames[_deferredMethodNames.Count - 1] = methodName;
                            } else {
                                _deferredMethodNames.Add(methodName);
                            }
                            _lastDeferredIsLibrary = true;
                            continue;
                        }

                        if (skipCompiledRubyFrame && frameId != 0) {
                            skipCompiledRubyFrame = false;
                            continue;
                        }
                    } else {
                        continue;
                    }

                    if (!_keepInternalFrames && IsInternalFile(file)) {
                        if (IsInternalMethodFrame(methodName)) {
                            int last = _deferredMethodNames.Count - 1;
                            if (last >= 0 && (_deferredMethodNames[last] == methodName ||
                                !_lastDeferredIsLibrary && HaveSameOwner(_deferredMethodNames[last], methodName))) {
                                // A core method and the one it is written in terms of are one method
                                // to MRI (Enumerator#next over #next_values, Kernel#Integer over the
                                // builtin it wraps): only the outer one, the one that was called, is
                                // reported.
                                _deferredMethodNames[last] = methodName;
                            } else {
                                _deferredMethodNames.Add(methodName);
                            }
                            _lastDeferredIsLibrary = false;
                        }
                        continue;
                    }

                    // A compiled frame's line is filled in later, as the exception passes the frame
                    // (CompiledFrameLines); so are the library frames reported at its line.
                    CompiledFrameLines.Frame pending = (!lineKnown && frameId != 0) ? new CompiledFrameLines.Frame(frameId, file) : null;

                    foreach (var deferred in _deferredMethodNames) {
                        if (skipFrames == 0) {
                            AddFrame(file, line, deferred, pending);
                        } else {
                            skipFrames--;
                        }
                    }
                    _deferredMethodNames.Clear();
                    _lastDeferredIsLibrary = false;

                    if (skipFrames == 0) {
                        AddFrame(file, line, methodName, pending);
                    } else {
                        skipFrames--;
                    }

                    if (pending != null && pending.HasEntries) {
                        if (_compiledFrameLines == null) {
                            _compiledFrameLines = new CompiledFrameLines(_trace, _encoding);
                        }
                        _compiledFrameLines.Add(pending);
                    }
                    if (frameId != 0) {
                        _lastFrameId = frameId;
                    }
                }
            }
        }

        private void AddFrame(string file, int line, string methodName, CompiledFrameLines.Frame pending) {
            _trace.Add(MutableString.Create(FormatFrame(file, line, methodName), _encoding));
            if (pending != null) {
                pending.AddEntry(_trace.Count - 1, methodName);
            }
        }

        /// <summary>
        /// The frames of this trace whose line is where their lambda starts rather than where they
        /// are - compiled frames - or null if there are none. See CompiledFrameLines.
        /// </summary>
        internal CompiledFrameLines CompiledFrameLines {
            get { return _compiledFrameLines; }
        }

        // "Enumerator#next" and "Enumerator#next_values", "Integer.sqrt" and "Integer#to_s"
        private static bool HaveSameOwner(string/*!*/ label1, string/*!*/ label2) {
            int end1 = Math.Max(label1.LastIndexOf('#'), label1.LastIndexOf('.'));
            int end2 = Math.Max(label2.LastIndexOf('#'), label2.LastIndexOf('.'));
            return end1 > 0 && end1 == end2 && String.CompareOrdinal(label1, 0, label2, 0, end1) == 0;
        }

        private static bool IsInternalMethodFrame(string methodName) {
            return !String.IsNullOrEmpty(methodName) && !methodName.StartsWith("block ", StringComparison.Ordinal) && methodName[0] != '<'
                && !IsInternalHelperLabel(methodName);
        }

        /// <summary>
        /// A helper the Ruby half of the core library keeps for itself, named "__x__"
        /// ("Kernel#__numeric_conversion__", "Enumerator#__iter_advance__"). MRI has no such
        /// method, so there is no frame to report for it - not even at its caller's line, which is
        /// where a core method written in Ruby is otherwise reported (IsInternalFile). The
        /// underscored names MRI does have are exempt.
        /// </summary>
        private static bool IsInternalHelperLabel(string/*!*/ label) {
            int start = Math.Max(label.LastIndexOf('#'), label.LastIndexOf('.')) + 1;
            if (label.Length - start <= 4 || String.CompareOrdinal(label, start, "__", 0, 2) != 0 || !label.EndsWith("__", StringComparison.Ordinal)) {
                return false;
            }
            switch (label.Substring(start)) {
                case "__send__":
                case "__id__":
                case "__method__":
                case "__callee__":
                case "__dir__":
                    return false;
                default:
                    return true;
            }
        }

        /// <summary>
        /// Builtins MRI runs without a frame of their own: Kernel#send and BasicObject#__send__ are
        /// dispatched by the VM (vm_call_opt_send), and Module#const_missing removes its own frame
        /// (rb_vm_pop_cfunc_frame) so that a NameError points at the constant reference.
        /// </summary>
        private static bool IsFramelessLibraryMethod(string/*!*/ label) {
            switch (label) {
                case "Kernel#send":
                case "BasicObject#__send__":
                case "Module#const_missing":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// The line a loop the interpreter compiled has reached, in the interpreted frame running it.
        /// The loop's compiled sequence points keep it in the frame's RubyScope, which is one of the
        /// frame's locals (for a file's top level it is the lambda's parameter); the scope whose
        /// location carries this frame's lambda id is the one.
        /// </summary>
        private static bool TryGetScopeLine(InterpretedFrame/*!*/ frame, int frameId, ref int line) {
            if (frameId == 0) {
                return false;
            }
            foreach (var value in frame.Data) {
                if (TryGetScopeLine(value as RubyScope, frameId, ref line)) {
                    return true;
                }
            }
            if (frame.Closure != null) {
                foreach (var box in frame.Closure) {
                    if (box != null && TryGetScopeLine(box.Value as RubyScope, frameId, ref line)) {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool TryGetScopeLine(RubyScope scope, int frameId, ref int line) {
            if (scope != null) {
                long location = scope.CompiledLocation;
                if ((int)(location >> 32) == frameId && (int)location > 0) {
                    line = (int)location;
                    return true;
                }
            }
            return false;
        }

        internal static string/*!*/ FormatFrameEntry(string file, int line, string methodName) {
            return FormatFrame(file, line, methodName);
        }

        private static string/*!*/ FormatFrame(string file, int line, string methodName) {
            // an eval with a starting line below 1 (see RubyUtils.EncodeEvalLineOffset):
            line += RubyUtils.DecodeEvalLineOffset(ref file);

            if (String.IsNullOrEmpty(methodName)) {
                return String.Format("{0}:{1}", file, line);
            } else {
                // MRI 3.4 quotes the label with two apostrophes; it used to open with a backtick
                return String.Format("{0}:{1}:in '{2}'", file, line, methodName);
            }
        }

        /// <summary>
        /// The name prefix of the entry stub the method JIT puts in front of a specialized body
        /// (JitStub). The rest of the name is the Ruby method's own encoded name: the stub stands for
        /// the method's frame when the specialized body was inlined into it, and is left out when the
        /// body it called - specialized or generic - has a frame of its own.
        /// </summary>
        internal const string JitEntryPrefix = "jitentry$";

        private bool TryGetStackFrameInfo(StackFrame/*!*/ frame, out string/*!*/ methodName, out string/*!*/ fileName, out int line,
            out int frameId, out bool lineKnown) {

            MethodBase method = frame.GetMethod();
            methodName = method.Name;
            frameId = 0;
            lineKnown = true;

            bool jitEntry = methodName.StartsWith(JitEntryPrefix, StringComparison.Ordinal);
            if (jitEntry) {
                methodName = methodName.Substring(JitEntryPrefix.Length);
            }

            fileName = (_hasFileAccessPermission) ? GetFileName(frame) : null;
            var sourceLine = line = PlatformAdaptationLayer.IsCompactFramework ? 0 : frame.GetFileLineNumber();

            if (TryParseRubyMethodName(ref methodName, ref fileName, ref line, out frameId)) {
                if (jitEntry && frameId == _lastFrameId) {
                    return false;
                }

                if (sourceLine == 0) {
                    // Compiled code: the name only says where the lambda starts. The line it is at
                    // comes from a PDB-less debug map in debug mode, or else later, from the frame's
                    // scope (CompiledFrameLines).
                    lineKnown = false;
                    RubyMethodDebugInfo debugInfo;
                    if (RubyMethodDebugInfo.TryGet(method, out debugInfo)) {
                        var ilOffset = frame.GetILOffset();
                        if (ilOffset >= 0) {
                            var mappedLine = debugInfo.Map(ilOffset);
                            if (mappedLine != 0) {
                                line = mappedLine;
                                lineKnown = true;
                            }
                        }
                    }
                }

                return true;
            } else if (method.IsDefined(typeof(RubyStackTraceHiddenAttribute), false)) {
                return false;
            } else {
                object[] attrs = method.GetCustomAttributes(typeof(RubyMethodAttribute), false);
                if (attrs.Length > 0) {
                    // Ruby library method:
                    methodName = GetLibraryMethodLabel(method, attrs);

                    if (!_exceptionDetail) {
                        if (IsFramelessLibraryMethod(methodName)) {
                            return false;
                        }
                        fileName = null;
                        line = NextFrameLine;
                    }

                    return true;
                } else if (_exceptionDetail || IsVisibleClrFrame(method)) {
                    // Visible CLR method:
                    if (String.IsNullOrEmpty(fileName)) {
                        if (method.DeclaringType != null) {
                            fileName = (_hasFileAccessPermission) ? GetAssemblyName(method.DeclaringType.Assembly) : null;
                            line = 0;
                        }
                    }
                    return true;
                } else {
                    // Invisible CLR method:
                    return false;
                }
            }
        }

        private static readonly ConcurrentDictionary<MethodBase, string>/*!*/ _libraryMethodLabels =
            new ConcurrentDictionary<MethodBase, string>();

        /// <summary>
        /// MRI labels a builtin's frame with its owner, like any other method: "Integer#times",
        /// "Kernel#eval", "Integer.sqrt", "File::Stat#initialize". The owner is the module the
        /// library type defines or extends.
        /// </summary>
        private string/*!*/ GetLibraryMethodLabel(MethodBase/*!*/ method, object[]/*!*/ attrs) {
            string label;
            if (_libraryMethodLabels.TryGetValue(method, out label)) {
                return label;
            }

            // a module function is registered twice, as an instance method and a singleton one, and
            // MRI reports the instance method
            RubyMethodAttribute chosen = null;
            foreach (RubyMethodAttribute attr in attrs) {
                if ((attr.MethodAttributes & RubyMethodAttributes.Instance) != 0) {
                    chosen = attr;
                    break;
                }
            }
            bool singleton = chosen == null;
            chosen = chosen ?? (RubyMethodAttribute)attrs[0];
            chosen = PreferCommonName(attrs, chosen);

            string owner = GetLibraryModuleName(method.DeclaringType);
            label = (owner != null) ? owner + (singleton ? "." : "#") + chosen.Name : chosen.Name;
            _libraryMethodLabels.TryAdd(method, label);
            return label;
        }

        // MRI's frame carries the name a builtin was called by, which a stack walk cannot know for a
        // method registered under several; of those, the spelling Ruby code uses far more often is
        // the better guess than whichever the library happens to list first.
        private static readonly Dictionary<string, string>/*!*/ _preferredNames = new Dictionary<string, string> {
            { "collect", "map" },
            { "collect!", "map!" },
            { "module_eval", "class_eval" },
            { "module_exec", "class_exec" },
            { "reduce", "inject" },
            { "detect", "find" },
            { "find_all", "select" },
        };

        private static RubyMethodAttribute/*!*/ PreferCommonName(object[]/*!*/ attrs, RubyMethodAttribute/*!*/ chosen) {
            string preferred;
            if (_preferredNames.TryGetValue(chosen.Name, out preferred)) {
                foreach (RubyMethodAttribute attr in attrs) {
                    if (attr.Name == preferred && attr.MethodAttributes == chosen.MethodAttributes) {
                        return attr;
                    }
                }
            }
            return chosen;
        }

        private string GetLibraryModuleName(Type type) {
            if (type == null) {
                return null;
            }
            var attr = (RubyModuleAttribute)Attribute.GetCustomAttribute(type, typeof(RubyModuleAttribute), false);
            if (attr == null || attr is RubySingletonAttribute) {
                return null;
            }

            // Methods written once for several classes live in a module the classes copy in: IListOps
            // (a CLR interface) into Array, ClrFloat into Float, ClrInteger into Integer. To Ruby
            // they are the class's methods.
            string copiedInto = GetCopyingClassName(type.Assembly, attr.Extends != null && attr.Extends.IsInterface ? attr.Extends : type);
            if (copiedInto != null) {
                return copiedInto;
            }

            string name = attr.Name;
            if (name == null && attr.Extends != null) {
                try {
                    name = _context.GetModule(attr.Extends).Name;
                } catch (Exception) {
                    return null;
                }
            }
            if (name != null && attr.DefineIn != null) {
                string outer = GetLibraryModuleName(attr.DefineIn);
                if (outer != null) {
                    name = outer + "::" + name;
                }
            }
            return name;
        }

        private static readonly ConcurrentDictionary<Type, Type>/*!*/ _copyingClasses = new ConcurrentDictionary<Type, Type>();

        // The builtin class with a Ruby name of its own (Integer rather than System::Byte, say)
        // that copies the given module in, or null.
        private string GetCopyingClassName(Assembly/*!*/ assembly, Type/*!*/ included) {
            Type copying;
            if (!_copyingClasses.TryGetValue(included, out copying)) {
                copying = FindCopyingClass(assembly, included);
                _copyingClasses.TryAdd(included, copying);
            }
            return copying != null ? GetLibraryModuleName(copying) : null;
        }

        private static Type FindCopyingClass(Assembly/*!*/ assembly, Type/*!*/ included) {
            Type[] types;
            try {
                types = assembly.GetTypes();
            } catch (ReflectionTypeLoadException) {
                return null;
            }
            foreach (Type candidate in types) {
                var attr = (RubyModuleAttribute)Attribute.GetCustomAttribute(candidate, typeof(RubyModuleAttribute), false);
                if (attr == null || attr.Name == null) {
                    continue;
                }
                foreach (IncludesAttribute includes in candidate.GetCustomAttributes(typeof(IncludesAttribute), false)) {
                    if (includes.Copy && Array.IndexOf(includes.Types, included) >= 0) {
                        return candidate;
                    }
                }
            }
            return null;
        }

        private static bool IsVisibleClrFrame(MethodBase/*!*/ method) {
            if (Microsoft.Scripting.Actions.DynamicSiteHelpers.IsInvisibleDlrStackFrame(method)) {
                return false;
            }

            Type type = method.DeclaringType;

            // Code the runtime generated for itself and named for nothing Ruby knows: a loop the
            // interpreter compiled once it turned hot ("lambda_method"), the type-specialized copy
            // of a loop (OsrLoopSite, "osrjit$..."), a call site rule. The Ruby frame such code runs
            // for is on the stack as well - this one would only add ":0:in 'lambda_method12'".
            if (type == null && method is System.Reflection.Emit.DynamicMethod) {
                return false;
            }

            if (type != null) {
                if (type.Assembly == typeof(RubyOps).Assembly || type.Namespace != null && 
                    (type.Namespace.StartsWith("IronRuby.StandardLibrary", StringComparison.Ordinal) ||
                    type.Namespace.StartsWith("IronRuby.Builtins", StringComparison.Ordinal))) {
                    return false;
                }                

                // The bottom of every non-main thread's stack: the runtime's own thread entry
                // point, which calls the delegate Thread.Start was given.  It is not a Ruby frame
                // and MRI has nothing like it, so it does not belong in a backtrace.  .NET 8 never
                // showed it; .NET 10 does (Thread.StartCallback appears below the thread's block),
                // which otherwise adds a bogus "\tfrom :0:in 'StartCallback'" line to every
                // Thread#backtrace and to the report_on_exception output.
                if (type == typeof(Thread)) {
                    return false;
                }
            }

            // TODO: check loaded assemblies?
            return true;
        }

        // TODO: partial trust
        private static bool DetectFileAccessPermissions() {
#if FEATURE_FILESYSTEM
            return true;
#else
            return false;
#endif
        }
#endif
        private static readonly string[]/*!*/ _InternalFiles = { "/ironruby/ruby4.rb", "/ironruby/argf.rb", "/ironruby/thread.rb", "/ironruby/gem_compat.rb" };

        /// <summary>
        /// The Ruby half of the core library. MRI 3.4+ reports a frame of a core method written in
        /// Ruby (&lt;internal:kernel&gt; and the like) the way it reports a C method's: with the
        /// location of the code that called it. Blocks and file-level code inside such a file are
        /// implementation detail and not reported at all.
        /// </summary>
        public static bool IsInternalFile(string file) {
            if (file == null) {
                return false;
            }
            // Code evaluated under an "<internal:...>" name is MRI's way of asking for the same
            // treatment: RubyGems' Kernel#require is (rubygems.rb), and so it is reported as
            // 'Kernel#require' at the line that called it, once.
            if (file.StartsWith("<internal:", StringComparison.Ordinal)) {
                return true;
            }
            foreach (var suffix in _InternalFiles) {
                if (file.EndsWith(suffix, StringComparison.Ordinal) || file.Replace('\\', '/').EndsWith(suffix, StringComparison.Ordinal)) {
                    return true;
                }
            }
            return false;
        }

        internal const string TopLevelMethodName = "#"; 
        // Not ':': since 3.4 a method frame's label carries the owner ("M::C#foo"), which
        // contains colons, and the parser below splits on the first separator it finds.
        // U+2236 cannot occur in a label.
        private const char NamePartsSeparator = '\u2236';
        private const string RubyMethodPrefix = "\u2111\u211c:";
        private static int _Id = 0;
        internal const int MaxDebugModePathSize = 256; // PDB limit

        /// <summary>
        /// A fresh id for a lambda compiled from Ruby code. It goes into the lambda's name (see
        /// EncodeMethodName) and into every compiled sequence point of the lambda's body
        /// (RubyScope.CompiledLocation), which is how a compiled frame's current line is matched
        /// back to the frame.
        /// </summary>
        internal static int NewFrameId() {
            return Interlocked.Increment(ref _Id);
        }

        internal static string/*!*/ EncodeMethodName(string/*!*/ methodName, string sourcePath, SourceSpan location, bool debugMode) {
            return EncodeMethodName(methodName, sourcePath, location, debugMode, NewFrameId());
        }

        internal static string/*!*/ EncodeMethodName(string/*!*/ methodName, string sourcePath, SourceSpan location, bool debugMode, int frameId) {
            return new StringBuilder().
                Append(RubyMethodPrefix).
                Append(methodName).
                Append(NamePartsSeparator).
                Append(location.IsValid ? location.Start.Line : 0).
                Append(NamePartsSeparator).
                Append(frameId).
                Append(NamePartsSeparator).
                Append(debugMode && sourcePath != null && sourcePath.Length > MaxDebugModePathSize ? sourcePath.Substring(0, MaxDebugModePathSize) : sourcePath).
                ToString();
        }

        // \u2111\u211c:{method-name}:{line-number}:{unique-id}:{file-name}
        internal static bool TryParseRubyMethodName(ref string methodName, ref string fileName, ref int line) {
            int frameId;
            return TryParseRubyMethodName(ref methodName, ref fileName, ref line, out frameId);
        }

        internal static bool TryParseRubyMethodName(ref string methodName, ref string fileName, ref int line, out int frameId) {
            frameId = 0;
            if (methodName != null && methodName.StartsWith(RubyMethodPrefix, StringComparison.Ordinal)) {
                string encoded = methodName;

                // method name:
                int s = RubyMethodPrefix.Length;
                int e = encoded.IndexOf(NamePartsSeparator, s);
                if (e < 0) {
                    return false;
                }
                methodName = encoded.Substring(s, e - s);
                if (methodName == TopLevelMethodName) {
                    methodName = null;
                }

                // line number:
                s = e + 1;
                e = encoded.IndexOf(NamePartsSeparator, s);
                if (e < 0) {
                    return false;
                }
                if (line == 0 && !Int32.TryParse(encoded.Substring(s, e - s), out line)) {
                    return false;
                }

                // unique id:
                s = e + 1;
                e = encoded.IndexOf(NamePartsSeparator, s);
                if (e < 0) {
                    return false;
                }
                Int32.TryParse(encoded.Substring(s, e - s), out frameId);

                // file name:
                if (fileName == null) {
                    fileName = encoded.Substring(e + 1);
                }
                return true;
            }
            return false;
        }

        private static string ParseRubyMethodName(string/*!*/ lambdaName) {
            if (!lambdaName.StartsWith(RubyMethodPrefix, StringComparison.Ordinal)) {
                return lambdaName;
            }

            int nameEnd = lambdaName.IndexOf(NamePartsSeparator, RubyMethodPrefix.Length);
            string name = lambdaName.Substring(RubyMethodPrefix.Length, nameEnd - RubyMethodPrefix.Length);
            return (name != TopLevelMethodName) ? name : null;
        }
    }

#if FEATURE_STACK_TRACE
    /// <summary>
    /// The frames of an exception's backtrace that could only be given the line their lambda
    /// starts on when the backtrace was taken, and the entries they account for.
    ///
    /// A frame of compiled code has no line of its own to report: .NET keeps no IL offsets for
    /// dynamic methods, so a stack walk cannot tell where in one it is. What the compiled code
    /// does keep is its RubyScope's CompiledLocation, written at each sequence point - but a stack
    /// walk cannot reach a frame's scope either. The exception can: on its way out it passes every
    /// Ruby method, block, class body and file, each of which catches it to trace it and throws it
    /// on (RubyOps.IsMethodUnwinderTargetFrame, FilterBlockException, IsTopLevelReturn, CanRescue -
    /// "filters" that are catch blocks, see TryStatementBuilder), handing its own scope to
    /// RubyExceptionData.CaptureExceptionTrace. So the backtrace is built at the first of them, and
    /// each of them - the first included - then fills in the line of its own frame, found by the
    /// lambda id the scope's location carries. They do so innermost first and before a rescue
    /// clause of theirs runs; an ensure clause that runs as its frame unwinds puts the location
    /// back when it is done (PreserveCompiledLocationExpression).
    ///
    /// The frames outside the one that rescues are not passed - unless the rescue clause raises the
    /// exception again - and keep the line their lambda starts on; so do the compiled frames of a
    /// Kernel#caller, which no exception passes at all. Nothing is paid for any of this while no
    /// exception is raised but one store per statement of compiled code.
    /// </summary>
    internal sealed class CompiledFrameLines {
        internal sealed class Frame {
            internal readonly int FrameId;
            internal readonly string File;
            private List<KeyValuePair<int, string>> _entries;
            // the scope that filled the line in, once one has - held weakly: an exception can be
            // kept around long after, and must not keep the scope's locals alive with it
            private WeakReference<RubyScope> _completedBy;

            internal bool IsCompleted {
                get { return _completedBy != null; }
            }

            internal bool IsCompletedBy(RubyScope/*!*/ scope) {
                RubyScope completedBy;
                return _completedBy != null && _completedBy.TryGetTarget(out completedBy) && completedBy == scope;
            }

            internal void Complete(RubyScope/*!*/ scope) {
                _completedBy = new WeakReference<RubyScope>(scope);
            }

            internal Frame(int frameId, string file) {
                FrameId = frameId;
                File = file;
            }

            internal bool HasEntries {
                get { return _entries != null; }
            }

            internal List<KeyValuePair<int, string>> Entries {
                get { return _entries; }
            }

            internal void AddEntry(int index, string label) {
                if (_entries == null) {
                    _entries = new List<KeyValuePair<int, string>>();
                }
                _entries.Add(new KeyValuePair<int, string>(index, label));
            }
        }

        private readonly RubyArray/*!*/ _trace;
        private readonly RubyEncoding/*!*/ _encoding;
        private readonly List<Frame>/*!*/ _frames = new List<Frame>();

        internal CompiledFrameLines(RubyArray/*!*/ trace, RubyEncoding/*!*/ encoding) {
            _trace = trace;
            _encoding = encoding;
        }

        internal void Add(Frame/*!*/ frame) {
            _frames.Add(frame);
        }

        /// <summary>
        /// Called with the scope of a frame the exception is passing. If the scope's compiled code
        /// has recorded where it is, the innermost frame still waiting for a line from that lambda
        /// gets it. A frame's filters can run more than once - a rescue clause that did not match
        /// raises the exception again, and the frame's outer filter sees it a second time - so a
        /// scope that has filled in a frame already fills in no other.
        /// </summary>
        internal void Complete(RubyScope/*!*/ scope, RubyArray backtrace) {
            if (backtrace != _trace) {
                // the backtrace was replaced (Exception#set_backtrace): nothing here to fill in
                return;
            }

            long location = scope.CompiledLocation;
            int frameId = (int)(location >> 32);
            int line = (int)location;
            if (frameId == 0 || line <= 0) {
                return;
            }

            Frame match = null;
            foreach (var frame in _frames) {
                if (frame.IsCompletedBy(scope)) {
                    return;
                }
                if (match == null && !frame.IsCompleted && frame.FrameId == frameId) {
                    match = frame;
                }
            }

            if (match != null) {
                match.Complete(scope);
                foreach (var entry in match.Entries) {
                    if (entry.Key < _trace.Count) {
                        _trace[entry.Key] = MutableString.Create(RubyStackTraceBuilder.FormatFrameEntry(match.File, line, entry.Value), _encoding);
                    }
                }
            }
        }
    }
#endif
}
