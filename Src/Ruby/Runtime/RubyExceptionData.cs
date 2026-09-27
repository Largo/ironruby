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
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Runtime.Calls;
using Microsoft.Scripting;
using Microsoft.Scripting.Interpreter;
using Microsoft.Scripting.Utils;
using System.Globalization;

namespace IronRuby.Runtime {
    /// <summary>
    /// Stores extra instance data associated with Ruby exceptions
    /// </summary>
    [Serializable]
    public sealed class RubyExceptionData {
        private static readonly object/*!*/ _DataKey = typeof(RubyExceptionData);

        // An exception class can implement singleton method "new" that returns an arbitrary instance of an exception.
        // This mapping needs to be applied on exceptions created in libraries as well (they should be created "dynamically").
        // That would however need to pass RubyContext to every method that might throw an exception. Instead, we call
        // "new" on the exception's class as soon as it gets to the first Ruby EH handler (rescue/ensure/else).
        //
        // True if the exception has already been handled by Ruby EH clause or if it was constructed "dynamically" via Class#new.
        internal bool Handled { get; set; }

        // Real exception begin propagated by the CLR. Needed for lazy initialization of message, backtrace
        private Exception/*!*/ _exception;
        // For asynchronous exceptions (Thread#raise), the user-visible exception (accessible via _visibleException)
        // is wrapped in a TheadAbortException (accessible via _exception)
        private Exception/*!*/ _visibleException;

#if DEBUG && FEATURE_THREAD
#pragma warning disable 414 // msc: unused field
        // For asynchronous exceptions, this is useful to figure out which thread raised the exception
        [NonSerialized]
        private Thread/*!*/ _throwingThread;
#pragma warning restore 414
#endif

        // if this is set to null we need to initialize it
        private object _message; 
        
        // can be set explicitly by the user (even to nil):
        private RubyArray _backtrace;

        // Exception#cause; _hasCause tells "decided" from "not raised yet", see TrySetCause.
        private Exception _cause;
        private bool _hasCause;

        // NameError#name / NameError#receiver. Both NameError and NoMethodError are backed by
        // framework exception types (MemberAccessException, MissingMethodException) that cannot
        // carry extra fields, so they live here alongside the message and backtrace.
        private object _name;
        private object _receiver;
        private bool _hasReceiver;

        // NoMethodError#args: the arguments of the call that found no method (nil if unknown).
        private object _arguments;

#if FEATURE_STACK_TRACE
        // Compiled frames of _backtrace still waiting for their line, filled in as the exception
        // passes them on the way to its handler; null once there are none, or it has arrived.
        [NonSerialized]
        private CompiledFrameLines _compiledFrameLines;
#endif

        // The frame of a method the exception was raised on entry to, before the method had a frame
        // of its own (an arity error): its label, and its file and line - no file for a builtin,
        // which is reported at its caller's line. The backtrace starts with it.
        internal string CalleeFrameLabel { get; private set; }
        internal string CalleeFrameFile { get; private set; }
        internal int CalleeFrameLine { get; private set; }

        internal void SetCalleeFrame(string/*!*/ label, string file, int line) {
            CalleeFrameLabel = label;
            CalleeFrameFile = file;
            CalleeFrameLine = line;
        }

        [NonSerialized]
        private CallSite<Func<CallSite, RubyContext, Exception, RubyArray, object>> _setBacktraceCallSite;

        private RubyExceptionData(Exception/*!*/ exception) {
            _exception = exception;
            _visibleException = exception;
#if DEBUG && FEATURE_THREAD
            _throwingThread = Thread.CurrentThread;
#endif
        }

        public static RubyArray/*!*/ CreateBacktrace(RubyContext/*!*/ context, int skipFrames) {
#if FEATURE_STACK_TRACE
            return new RubyStackTraceBuilder(context, skipFrames).RubyTrace;
#else
            return new RubyArray();
#endif
        }

        /// <summary>
        /// Like CreateBacktrace, but frames of core methods written in Ruby keep their own file and line
        /// instead of being reported at their caller's (TracePoint needs to see where a call really is).
        /// </summary>
        internal static RubyArray/*!*/ CreateRawBacktrace(RubyContext/*!*/ context) {
#if FEATURE_STACK_TRACE
            return new RubyStackTraceBuilder(context, 0, true).RubyTrace;
#else
            return new RubyArray();
#endif
        }

        /// <summary>
        /// The backtrace of a thread other than the calling one, or null if that thread has no Ruby
        /// stack to speak of - it has not started, it has finished, or it has never run Ruby code.
        /// </summary>
        public static RubyArray CreateBacktrace(RubyContext/*!*/ context, Thread/*!*/ thread) {
#if FEATURE_STACK_TRACE && FEATURE_THREAD
            if (thread == Thread.CurrentThread) {
                return CreateBacktrace(context, 0);
            }

            InterpretedFrame frame;
            if (!InterpretedFrame.CurrentFrame.TryGetValue(thread, out frame) || frame == null) {
                return null;
            }

            return new RubyStackTraceBuilder(context, frame).RubyTrace;
#else
            return null;
#endif
        }

        /// <summary>
        /// Builds backtrace for the exception if it wasn't built yet. 
        /// Captures a full stack trace starting with the current frame and combines it with the trace of the exception.
        /// Called from compiled code.
        /// </summary>
        internal void CaptureExceptionTrace(RubyScope/*!*/ scope) {
            if (_backtrace == null) {
#if FEATURE_STACK_TRACE
                StackTrace catchSiteTrace = RubyStackTraceBuilder.GetClrStackTrace(null,
                    scope.RubyContext.DomainManager.Configuration.DebugMode);
                var builder = new RubyStackTraceBuilder(scope.RubyContext, _exception, catchSiteTrace, scope.InterpretedFrame != null);
                _backtrace = builder.RubyTrace;
                _compiledFrameLines = builder.CompiledFrameLines;
                if (_compiledFrameLines != null) {
                    _compiledFrameLines.Complete(scope, _backtrace);
                }
#else
                _backtrace = new RubyArray();
#endif
                DynamicSetBacktrace(scope.RubyContext, _backtrace);
            }
#if FEATURE_STACK_TRACE
            else if (_compiledFrameLines != null) {
                // a frame further out, which the exception is passing on its way to a handler
                _compiledFrameLines.Complete(scope, _backtrace);
            }
#endif
        }

        /// <summary>
        /// The exception has been handled, or is being raised again from somewhere else: the frames
        /// it passes from now on are not the ones its backtrace was taken in, so they must not fill
        /// in the lines of those (see CompiledFrameLines).
        /// </summary>
        public void StopCompletingBacktrace() {
#if FEATURE_STACK_TRACE
            _compiledFrameLines = null;
#endif
        }

        /// <summary>
        /// This is called by the IronRuby runtime to set the backtrace for an exception that has being raised.
        /// Note that the backtrace may be set directly by user code as well. However, that uses a different code path.
        /// </summary>
        private void DynamicSetBacktrace(RubyContext/*!*/ context, RubyArray backtrace) {
            // MRI calls #set_backtrace only when it has been redefined (setup_exception's
            // rb_method_basic_definition_p). The core definition would only store what is stored
            // already - IronRuby's, in the prelude, would also turn every frame into a
            // Thread::Backtrace::Location at every raise, which #backtrace_locations does when asked.
            if (IsCoreSetBacktrace(context)) {
                return;
            }

            if (_setBacktraceCallSite == null) {
                Interlocked.CompareExchange(ref _setBacktraceCallSite, CallSite<Func<CallSite, RubyContext, Exception, RubyArray, object>>.
                    Create(RubyCallAction.MakeShared("set_backtrace", RubyCallSignature.WithImplicitSelf(1))), null);
            }
            _setBacktraceCallSite.Target(_setBacktraceCallSite, context, _exception, backtrace);
        }

        [ThreadStatic]
        private static bool _formattingErrorReport;

        private static CallSite<Func<CallSite, RubyContext, object, object>> _errorReportSite;

        /// <summary>
        /// The report of an uncaught exception, as Exception#__error_report__ (the prelude) makes it
        /// with #full_message and #detailed_message; or null when that cannot be had - the prelude
        /// is not loaded, the exception is not a Ruby object, or Ruby code raised or answered
        /// something other than a String - and the runtime's own report has to do.
        /// </summary>
        internal static string TryFormatErrorReport(RubyContext/*!*/ context, Exception/*!*/ exception) {
            if (_formattingErrorReport) {
                return null;
            }
            _formattingErrorReport = true;
            try {
                object self = RubyUtils.GetVisibleException(exception) ?? exception;
                var method = context.ResolveMethod(self, "__error_report__", VisibilityContext.AllVisible).Info;
                if (method == null) {
                    return null;
                }
                if (_errorReportSite == null) {
                    Interlocked.CompareExchange(ref _errorReportSite, CallSite<Func<CallSite, RubyContext, object, object>>.
                        Create(RubyCallAction.MakeShared("__error_report__", RubyCallSignature.WithImplicitSelf(0))), null);
                }
                var report = _errorReportSite.Target(_errorReportSite, context, self) as MutableString;
                return (report != null && !report.IsBinary && !report.ContainsInvalidCharacters()) ? report.ToString() : null;
            } catch (Exception) {
                return null;
            } finally {
                _formattingErrorReport = false;
            }
        }

        private bool IsCoreSetBacktrace(RubyContext/*!*/ context) {
            var method = context.ResolveMethod(_visibleException, "set_backtrace", VisibilityContext.AllVisible).Info;
            if (method == null || method.DeclaringModule != context.ExceptionClass) {
                return false;
            }
            if (method is RubyLibraryMethodInfo) {
                return true;
            }
            var rubyMethod = method as RubyMethodInfo;
            return rubyMethod != null && rubyMethod.Document != null && RubyStackTraceBuilder.IsInternalFile(rubyMethod.Document.FileName);
        }

        /// <summary>
        /// Gets the instance data associated with the exception
        /// </summary>
        public static RubyExceptionData/*!*/ GetInstance(Exception/*!*/ e) {
            RubyExceptionData result = TryGetInstance(e);
            if (result == null) {
                result = AssociateInstance(e);                
            }
            return result;
        }

        internal static RubyExceptionData/*!*/ AssociateInstance(Exception/*!*/ e) {
            RubyExceptionData result;

#if FEATURE_THREAD
            Exception visibleException = RubyUtils.GetVisibleException(e);
            if (e == visibleException || visibleException == null) {
                result = new RubyExceptionData(e);
            } else {
                // Async exception

                Debug.Assert(e is ThreadAbortException);
                result = GetInstance(visibleException);

                if (result._exception == visibleException) {
                    // A different instance of ThreadAbortException is thrown at the end of every catch block (as long as
                    // Thread.ResetAbort is not called). However, we only want to remember the first one 
                    // as it will have the most complete stack trace.
                    result._exception = e;
                }
            }
#else
            result = new RubyExceptionData(e);
#endif

            e.SetData(_DataKey, result);
            return result;
        }

        internal static RubyExceptionData TryGetInstance(Exception/*!*/ e) {
            return e.GetData(_DataKey) as RubyExceptionData;
        }
        
        public object Message {
            get {
                if (_message == null) {
                    // A Ruby-defined exception class whose #initialize never set a message: MRI's
                    // default is the class name, not the CLR's "Exception of type X was thrown."
                    var rubyObject = _visibleException as IRubyObject;
                    if (rubyObject != null) {
                        var immediateClass = rubyObject.ImmediateClass;
                        if (immediateClass != null) {
                            return _message = GetDefaultMessage(immediateClass.NominalClass);
                        }
                    }
                    _message = MutableString.Create(GetRubyMessage(_visibleException), RubyEncoding.UTF8);
                }
                return _message;
            }
            set { 
                ContractUtils.RequiresNotNull(value, "value"); 
                _message = value; 
            }
        }

        private static string _clrDivideByZeroMessage;

        /// <summary>
        /// The message of an exception the CLR itself raised, in MRI's words where the CLR's
        /// differ: an Integer division by zero is the CLR's own DivideByZeroException, whose
        /// "Attempted to divide by zero." MRI spells "divided by 0".
        /// </summary>
        private static string/*!*/ GetRubyMessage(Exception/*!*/ exception) {
            string message = exception.Message;
            if (exception is DivideByZeroException) {
                var clrDefault = _clrDivideByZeroMessage ?? (_clrDivideByZeroMessage = new DivideByZeroException().Message);
                if (message == clrDefault) {
                    return "divided by 0";
                }
            }
            return message;
        }

        public RubyArray Backtrace {
            get {
                return _backtrace;
            }
            set {
                _backtrace = value;
            }
        }

        /// <summary>
        /// Exception#cause. MRI fixes the cause the first time an exception is raised and never
        /// changes it afterwards, so re-raising a rescued exception keeps the original chain.
        /// <see cref="HasCause"/> distinguishes "never raised / cause not decided yet" from an
        /// explicit `cause: nil`; both answer nil from Ruby.
        /// </summary>
        public Exception Cause {
            get { return _cause; }
        }

        public bool HasCause {
            get { return _hasCause; }
        }

        /// <summary>
        /// Assigns the cause if it has not been assigned yet. Returns true if it was assigned now.
        /// </summary>
        /// <summary>
        /// NameError#name: the symbol, string or constant name the error is about. nil if unknown.
        /// </summary>
        public object Name {
            get { return _name; }
            set { _name = value; }
        }

        /// <summary>
        /// NameError#receiver: the object the missing name was looked up on. Unset (rather than
        /// nil) when the error was built without one - MRI raises ArgumentError for that.
        /// </summary>
        public object Receiver {
            get { return _receiver; }
        }

        public bool HasReceiver {
            get { return _hasReceiver; }
        }

        public void SetReceiver(object receiver) {
            _receiver = receiver;
            _hasReceiver = true;
        }

        /// <summary>
        /// NoMethodError#args. MRI records the arguments of the failed call on the error.
        /// </summary>
        public object Arguments {
            get { return _arguments; }
            set { _arguments = value; }
        }

        public bool TrySetCause(Exception cause) {
            if (_hasCause) {
                return false;
            }
            SetCause(cause);
            return true;
        }

        /// <summary>
        /// Assigns the cause whether or not one has been assigned before. Only `raise ..., cause: c'
        /// does this: MRI's exc_setup_cause writes the ivar unconditionally when a cause was named,
        /// and otherwise leaves an exception that has one alone.
        /// </summary>
        public void SetCause(Exception cause) {
            _hasCause = true;
            // an exception is never its own cause (MRI: `raise e, cause: e` leaves cause nil)
            _cause = (cause == _exception || cause == _visibleException) ? null : cause;
        }

        public static string/*!*/ GetClrMessage(RubyContext/*!*/ context, object message) {
            return Protocols.ToClrStringNoThrow(context, message);
        }

        public static string/*!*/ GetClrMessage(RubyClass/*!*/ exceptionClass, object message) {
            // RubyClass.Name is null for an anonymous class, which used to make
            // `Class.new(StandardError).new` die with ArgumentNullException. MRI's default
            // message is the class's #to_s, i.e. "#<Class:0x...>" for an anonymous one.
            return GetClrMessage(exceptionClass.Context, message ?? GetDefaultMessage(exceptionClass));
        }

        /// <summary>
        /// MRI's default Exception#message: the name of the class (its #to_s).
        /// </summary>
        public static MutableString/*!*/ GetDefaultMessage(RubyClass/*!*/ exceptionClass) {
            var context = exceptionClass.Context;
            return exceptionClass.Name != null
                ? MutableString.Create(exceptionClass.Name, context.GetIdentifierEncoding())
                : exceptionClass.GetDisplayName(context, false);
        }

        public static Exception/*!*/ InitializeException(Exception/*!*/ exception, object message) {
            RubyExceptionData data = RubyExceptionData.GetInstance(exception);
            // only set it if message is non-null. Otherwise, let lazy initialization create the default message from CLR exception message
            if (message != null) {
                data.Message = message;
            }

            return exception;
        }

        internal static Exception/*!*/ HandleException(RubyContext/*!*/ context, Exception/*!*/ exception) {
            // already handled:
            var instanceData = GetInstance(exception);
            if (instanceData.Handled) {
                return exception;
            }

            RubyClass exceptionClass = context.GetClass(exception.GetType());

            // new resolves to Class#new built-in method:
            var newMethod = exceptionClass.ImmediateClass.ResolveMethod("new", VisibilityContext.AllVisible);
            if (newMethod.Found && newMethod.Info.DeclaringModule == context.ClassClass && newMethod.Info is RubyCustomMethodInfo) {
                // initialize resolves to a built-in method:
                var initializeMethod = exceptionClass.ResolveMethod("initialize", VisibilityContext.AllVisible);
                if (initializeMethod.Found && initializeMethod.Info is RubyLibraryMethodInfo) {
                    instanceData.Handled = true;
                    return exception;
                }
            }

            var site = exceptionClass.NewSite;
            Exception newException;
            try {
                newException = site.Target(site, exceptionClass, instanceData.Message) as Exception;
            } catch (Exception e) {
                // MRI: this can lead to stack overflow:
                return HandleException(context, e);
            }

            // MRI doesn't handle this correctly, see http://redmine.ruby-lang.org/issues/show/1886:
            if (newException == null) {
                newException = RubyExceptions.CreateTypeError("exception object expected");
            }

            var newInstanceData = GetInstance(newException);
            
            newInstanceData.Handled = true;
            newInstanceData._backtrace = instanceData._backtrace;
#if FEATURE_STACK_TRACE
            newInstanceData._compiledFrameLines = instanceData._compiledFrameLines;
#endif
            return newException;
        }

#if FEATURE_THREAD && FEATURE_EXCEPTION_STATE
        public static void ActiveExceptionHandled(Exception visibleException) {
            Debug.Assert(RubyUtils.GetVisibleException(visibleException) == visibleException);

            RubyExceptionData data = RubyExceptionData.GetInstance(visibleException);
            if (data._exception != visibleException) {
                // The exception was raised asynchronously with Thread.Abort. We can not just catch and ignore 
                // the ThreadAbortException as the CLR keeps trying to re-raise it unless ResetAbort is called.
                //
                // Note that ResetAbort can cause ThreadAbortException.ExceptionState to be cleared (though it may 
                // not be cleared under some circustances), and we use that to squirrel away the Ruby exception 
                // that the user is expecting. Hence, ResetAbort should only be called when 
                // ThreadAbortException.ExceptionState no longer needs to be accessed. 
                if ((Thread.CurrentThread.ThreadState & System.Threading.ThreadState.AbortRequested) != 0) {
                    Thread.ResetAbort();
                }
            }
        }
#else
        public static void ActiveExceptionHandled(Exception visibleException) {}
#endif
    }
}
