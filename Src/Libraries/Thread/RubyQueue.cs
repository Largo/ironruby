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

using System.Runtime.CompilerServices;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using IronRuby.Builtins;
using IronRuby.Runtime;
using Microsoft.Scripting.Runtime;

namespace IronRuby.StandardLibrary.Threading {
    /// <summary>
    /// Thread::Queue - an unbounded blocking queue. Waits are Monitor waits, so Thread#kill and
    /// Thread#raise (which are delivered with Thread.Interrupt on .NET Core) unblock them.
    /// MRI undefines #initialize_copy, so #dup and #clone are a NoMethodError ([Bug #9440]) rather
    /// than a second queue.
    /// </summary>
    [RubyClass("Queue", DefineIn = typeof(ThreadOps))]
    [UndefineMethod("initialize_copy")]
    public class RubyQueue {

        /// <summary>MRI's #&lt;Thread::Queue:0x...&gt;, rather than the CLR type name.</summary>
        [RubyMethod("inspect")]
        [RubyMethod("to_s")]
        public static MutableString/*!*/ Inspect(RubyContext/*!*/ context, RubyQueue/*!*/ self) {
            return RubyUtils.ObjectToMutableString(context, self);
        }
        protected readonly Queue<object>/*!*/ _queue;
        protected int _waiting;
        protected bool _closed;

        // MRI's queue_ptr check: what Queue.allocate makes, or a subclass whose #initialize does not call super, has no
        // buffer until Queue#initialize gives it one, and every method that reads or writes the buffer raises meanwhile.
        protected bool _initialized;

        /// <summary>What Class#allocate makes (and a Ruby subclass is allocated with): not initialized yet.</summary>
        public RubyQueue() {
            _queue = new Queue<object>();
        }

        protected RubyQueue(int capacity) {
            _queue = new Queue<object>(capacity);
        }

        internal object SyncRoot { get { return _queue; } }

        /// <summary>
        /// A snapshot of the queued values, for ObjectSpace.reachable_objects_from.
        /// </summary>
        internal object[]/*!*/ GetContents() {
            lock (_queue) {
                return _queue.ToArray();
            }
        }
        internal bool Closed { get { return _closed; } }

        /// <summary>
        /// MRI's "#&lt;Thread::Queue:0x...&gt; not initialized" (a TypeError) for a queue no #initialize has set up.
        /// </summary>
        internal void RequireInitialized(RubyContext/*!*/ context) {
            if (!_initialized) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("{0} not initialized",
                    context.Inspect(this).ToString()));
            }
        }

        protected void CheckOpen() {
            if (_closed) {
                throw new ClosedQueueError("queue closed");
            }
        }

        private void Enqueue(object value) {
            lock (_queue) {
                CheckOpen();
                _queue.Enqueue(value);
                Monitor.PulseAll(_queue);
            }
        }

        /// <summary>
        /// Blocking dequeue. Returns false via <paramref name="timedOut"/> when the wait expired or the
        /// queue was closed while empty; the result is then null, which is what Ruby returns.
        /// </summary>
        protected object Dequeue(int timeoutMilliseconds) {
            lock (_queue) {
                long deadline = timeoutMilliseconds < 0 ? 0 : Environment.TickCount64 + timeoutMilliseconds;
                _waiting++;
                try {
                    while (_queue.Count == 0) {
                        if (_closed) {
                            return null;
                        }
                        if (timeoutMilliseconds < 0) {
                            WaitOnQueue(Timeout.Infinite);
                        } else {
                            int remaining = (int)(deadline - Environment.TickCount64);
                            if (remaining <= 0 || !WaitOnQueue(remaining)) {
                                return null;
                            }
                        }
                    }
                } finally {
                    _waiting--;
                }
                object value = _queue.Dequeue();
                Monitor.PulseAll(_queue);
                return value;
            }
        }

        // How long the main thread waits on the queue between looks for a trap handler.
        private const int SignalPollMilliseconds = 50;

        /// <summary>
        /// MRI's Queue#pop is an interrupt check: a trap handler runs on the main thread while it waits, and may push the value it
        /// waits for (TestThread#test_ignore_deadlock). A signal wakes a sleeping main thread (ThreadOps.WakeForSignal), not a
        /// Monitor wait, so the main thread waits in slices and runs what was parked for it between them, the queue's lock
        /// released while the handler runs. True when the caller is to look at the queue again, false when the time ran out.
        /// </summary>
        private bool WaitOnQueue(int milliseconds) {
            if (!IronRuby.Builtins.PosixSignals.IsMainThread) {
                return WaitOnQueueOnce(milliseconds);
            }
            long deadline = (milliseconds == Timeout.Infinite) ? 0 : Environment.TickCount64 + milliseconds;
            while (true) {
                int slice = SignalPollMilliseconds;
                if (milliseconds != Timeout.Infinite) {
                    slice = (int)Math.Max(0, Math.Min(slice, deadline - Environment.TickCount64));
                }
                if (WaitOnQueueOnce(slice)) {
                    return true;
                }
                if (IronRuby.Builtins.PosixSignals.HasPending) {
                    Monitor.Exit(_queue);
                    bool nudged;
                    try {
                        RubyUtils.CheckAsyncException();
                    } finally {
                        nudged = EnterQueueUninterrupted();
                    }
                    if (nudged) {
                        // The Thread#raise whose nudge came while the lock was being taken back, raised with the lock held as
                        // WaitOnQueueOnce's catch raises one. An exception of the handler's own goes first; the raise stays parked.
                        RubyUtils.TranslateThreadInterrupt();
                    }
                    return true;
                }
                if (milliseconds != Timeout.Infinite && Environment.TickCount64 >= deadline) {
                    return false;
                }
                // The caller looks at the queue again: a slice that timed out has to take the lock back, and a push that took it
                // first pulsed no one - the main thread then waited on beside the value it was waiting for, for ever when no other
                // push came (respond-to-matrix's threads section hung about once in twenty runs under load).
                return true;
            }
        }

        /// <summary>
        /// Takes the queue's lock back after a trap handler ran without it. Not Monitor.Enter alone: Thread.Interrupt breaks a contended
        /// Monitor.Enter off (see RubyUtils.UninterruptedLock), and Dequeue's `lock` then released a monitor the thread no longer held -
        /// a SynchronizationLockException in place of the Thread#raise or of the handler's own exception. True when a nudge came while
        /// the lock was being taken.
        /// </summary>
        private bool EnterQueueUninterrupted() {
            bool taken = false, nudged = false;
            while (!taken) {
                try {
                    Monitor.Enter(_queue, ref taken);
                } catch (ThreadInterruptedException) {
                    nudged = true;
                }
            }
            return nudged;
        }

        private bool WaitOnQueueOnce(int milliseconds) {
            string previous = IronRuby.Builtins.ThreadOps.EnterBlockingMethod(this is SizedQueue ? "Thread::SizedQueue#pop" : "Thread::Queue#pop");
            try {
                using (RubyUtils.BlockingWait.Enter()) {
                    return milliseconds == Timeout.Infinite ? Monitor.Wait(_queue) : Monitor.Wait(_queue, milliseconds);
                }
            } catch (ThreadInterruptedException) {
                RubyUtils.TranslateThreadInterrupt();
                return true;
            } finally {
                IronRuby.Builtins.ThreadOps.ExitBlockingMethod(previous);
            }
        }

        internal static int GetTimeoutMilliseconds(RubyContext/*!*/ context, object timeout) {
            if (timeout == null) {
                return Timeout.Infinite;
            }
            double seconds;
            if (timeout is int) {
                seconds = (int)timeout;
            } else if (timeout is double) {
                seconds = (double)timeout;
            } else if (timeout is System.Numerics.BigInteger) {
                seconds = (double)(System.Numerics.BigInteger)timeout;
            } else {
                // The class has to be spelled the way Ruby spells it, not the way the CLR does:
                // MutableString is String, and true/false are spelled by value.
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateImplicitConversionError(context.GetClassDisplayName(timeout), "Float"));
            }
            double ms = seconds * 1000;
            return ms > Int32.MaxValue ? Timeout.Infinite : (ms < 0 ? 0 : (int)ms);
        }

        #region initialize

        [RubyConstructor]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static RubyQueue/*!*/ CreateQueue(RubyClass/*!*/ self) {
            return new RubyQueue() { _initialized = true };
        }

        [RubyConstructor]
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static RubyQueue/*!*/ CreateQueue(ConversionStorage<IList>/*!*/ toA, RubyContext/*!*/ context, RubyClass/*!*/ self, object items) {
            RubyQueue result = new RubyQueue() { _initialized = true };
            Fill(toA, context, result, items);
            return result;
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static RubyQueue/*!*/ Reinitialize(RubyQueue/*!*/ self) {
            self._initialized = true;
            return self;
        }

        [RubyMethod("initialize", RubyMethodAttributes.PrivateInstance)]
        public static RubyQueue/*!*/ Reinitialize(ConversionStorage<IList>/*!*/ toA, RubyContext/*!*/ context, RubyQueue/*!*/ self, object items) {
            // MRI converts the argument before it sets up the queue: a failed first #initialize leaves
            // the queue uninitialized.
            Fill(toA, context, self, items);
            self._initialized = true;
            return self;
        }

        /// <summary>
        /// MRI seeds a Queue from an Enumerable with #to_a, not with the #to_ary implicit-conversion
        /// protocol, and words the failure as an explicit conversion ("can't convert X into Array").
        /// </summary>
        private static void Fill(ConversionStorage<IList>/*!*/ toA, RubyContext/*!*/ context, RubyQueue/*!*/ queue, object items) {
            // Queue.new(nil) is an empty queue
            if (items == null) {
                return;
            }
            IList list = items as IList;
            if (list == null) {
                list = Protocols.TryConvertToArray(toA, items);
                if (list == null) {
                    throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeConversionError(context.GetClassDisplayName(items), "Array"));
                }
            }
            lock (queue._queue) {
                foreach (object item in list) {
                    queue._queue.Enqueue(item);
                }
            }
        }

        #endregion

        [RubyMethod("enq")]
        [RubyMethod("push")]
        [RubyMethod("<<")]
        public static RubyQueue/*!*/ Enqueue(RubyContext/*!*/ context, RubyQueue/*!*/ self, object value) {
            // MRI checks for a closed queue first: #close works on a queue no #initialize set up,
            // and a push to it then raises ClosedQueueError, not "not initialized".
            self.CheckOpen();
            self.RequireInitialized(context);
            self.Enqueue(value);
            return self;
        }

        [RubyMethod("deq")]
        [RubyMethod("pop")]
        [RubyMethod("shift")]
        public static object Dequeue(RubyContext/*!*/ context, RubyQueue/*!*/ self, [Optional]bool nonBlocking) {
            self.RequireInitialized(context);
            if (nonBlocking) {
                lock (self._queue) {
                    if (self._queue.Count == 0) {
                        throw new ThreadError("queue empty");
                    }
                    object value = self._queue.Dequeue();
                    Monitor.PulseAll(self._queue);
                    return value;
                }
            }
            return self.Dequeue(Timeout.Infinite);
        }

        // Ruby 3.2's pop(timeout: seconds). IronRuby has no keyword arguments, so the caller's
        // "timeout: x" arrives as a trailing hash.
        [RubyMethod("deq")]
        [RubyMethod("pop")]
        [RubyMethod("shift")]
        public static object Dequeue(RubyContext/*!*/ context, RubyQueue/*!*/ self, [Keywords, NotNull]Hash/*!*/ options) {
            self.RequireInitialized(context);
            return self.Dequeue(GetTimeoutMilliseconds(context, GetTimeoutOption(context, options)));
        }

        [RubyMethod("deq")]
        [RubyMethod("pop")]
        [RubyMethod("shift")]
        public static object Dequeue(RubyContext/*!*/ context, RubyQueue/*!*/ self, bool nonBlocking, [Keywords, NotNull]Hash/*!*/ options) {
            if (nonBlocking && options.Count > 0) {
                throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("can't set a timeout if non_block is enabled"));
            }
            return Dequeue(context, self, options);
        }

        // pop takes the non-blocking flag and the timeout: keyword, nothing more
        [RubyMethod("deq")]
        [RubyMethod("pop")]
        [RubyMethod("shift")]
        public static object Dequeue(RubyQueue/*!*/ self, object nonBlocking, object other) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateArgumentError("wrong number of arguments (given 2, expected 0..1)"));
        }

        internal static object GetTimeoutOption(RubyContext/*!*/ context, Hash/*!*/ options) {
            object value;
            if (options.TryGetValue(context.CreateAsciiSymbol("timeout"), out value)) {
                return value;
            }
            return null;
        }

        [RubyMethod("size")]
        [RubyMethod("length")]
        public static int GetCount(RubyContext/*!*/ context, RubyQueue/*!*/ self) {
            self.RequireInitialized(context);
            lock (self._queue) {
                return self._queue.Count;
            }
        }

        [RubyMethod("clear")]
        public static RubyQueue/*!*/ Clear(RubyContext/*!*/ context, RubyQueue/*!*/ self) {
            self.RequireInitialized(context);
            lock (self._queue) {
                self._queue.Clear();
                Monitor.PulseAll(self._queue);
            }
            return self;
        }

        [RubyMethod("empty?")]
        public static bool IsEmpty(RubyContext/*!*/ context, RubyQueue/*!*/ self) {
            return GetCount(context, self) == 0;
        }

        [RubyMethod("num_waiting")]
        public static int GetNumberOfWaitingThreads(RubyQueue/*!*/ self) {
            lock (self._queue) {
                return self._waiting;
            }
        }

        [RubyMethod("close")]
        public static RubyQueue/*!*/ Close(RubyQueue/*!*/ self) {
            lock (self._queue) {
                self._closed = true;
                // everyone blocked in #pop gets nil
                Monitor.PulseAll(self._queue);
            }
            return self;
        }

        [RubyMethod("closed?")]
        public static bool IsClosed(RubyQueue/*!*/ self) {
            lock (self._queue) {
                return self._closed;
            }
        }

        [RubyMethod("freeze")]
        public static object Freeze(RubyContext/*!*/ context, RubyQueue/*!*/ self) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("cannot freeze {0}",
                context.Inspect(self).ToString()));
        }

        /// <summary>MRI's Queue (and so SizedQueue) refuses Marshal by name.</summary>
        [RubyMethod("marshal_dump")]
        public static object MarshalDump(RubyContext/*!*/ context, RubyQueue/*!*/ self) {
            throw IronRuby.Runtime.RubyExceptionData.Unkept(RubyExceptions.CreateTypeError("can't dump {0}", context.GetClassDisplayName(self)));
        }
    }
}
