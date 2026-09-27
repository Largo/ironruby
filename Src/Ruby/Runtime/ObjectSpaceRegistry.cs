/* ****************************************************************************
 *
 * This source code is subject to terms and conditions of the Apache License, Version 2.0. A
 * copy of the license can be found in the License.html file at the root of this distribution.
 * By using this source code in any fashion, you are agreeing to be bound by the terms of the
 * Apache License, Version 2.0.
 *
 * You must not remove this notice, or any other, from this software.
 *
 * ***************************************************************************/

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using IronRuby.Compiler.Ast;

namespace IronRuby.Runtime {
    /// <summary>
    /// Weakly remembers objects so that ObjectSpace.each_object can find them: the CLR cannot walk
    /// its heap, and each_object must also see objects created before it is first called, so they
    /// are recorded as they are created.
    ///
    /// One weak GC handle per slot, no wrapper object. A slot whose object has been collected is
    /// handed to the next object - setting the target of a handle costs a fraction of allocating
    /// and later freeing one - so the table is walked round and round like a clock: a new object
    /// takes the next free slot after the last one given out. When a whole pass round the table
    /// found less than half of it free, the table doubles, so a pass costs at most two probes per
    /// object and growing is amortized O(1). The table is as large as the most objects alive at
    /// once plus those created between two collections; its handles are freed with it.
    /// </summary>
    internal sealed class ObjectSpaceRegistry {
        private const int InitialCapacity = 256;

        private readonly object _lock = new object();
        // _handles[0, _allocated) hold allocated weak handles; the rest of the array is room to grow.
        private IntPtr[]/*!*/ _handles = new IntPtr[InitialCapacity];
        private int _allocated;
        // The next slot to try, and the slots given out since the pass round the table began.
        private int _cursor;
        private int _givenOut;

        public void Add(object/*!*/ obj) {
            lock (_lock) {
                var handles = _handles;
                while (true) {
                    while (_cursor < _allocated) {
                        var handle = GCHandle.FromIntPtr(handles[_cursor++]);
                        if (handle.Target == null) {
                            handle.Target = obj;
                            _givenOut++;
                            return;
                        }
                    }

                    if (_allocated < handles.Length) {
                        handles[_allocated++] = GCHandle.ToIntPtr(GCHandle.Alloc(obj, GCHandleType.Weak));
                        _cursor = _allocated;
                        _givenOut++;
                        return;
                    }

                    // The pass has reached the end of a full table: go round again if it found at
                    // least half of the table free, otherwise make room and carry on past the end.
                    if (_givenOut >= handles.Length / 2) {
                        _cursor = 0;
                        _givenOut = 0;
                    } else {
                        Array.Resize(ref _handles, handles.Length * 2);
                        handles = _handles;
                    }
                }
            }
        }

        /// <summary>
        /// The recorded objects that have not been collected yet.
        /// </summary>
        public List<object>/*!*/ GetObjects() {
            lock (_lock) {
                var result = new List<object>();
                for (int i = 0; i < _allocated; i++) {
                    object target = GCHandle.FromIntPtr(_handles[i]).Target;
                    if (target != null) {
                        result.Add(target);
                    }
                }
                return result;
            }
        }

        ~ObjectSpaceRegistry() {
            for (int i = 0; i < _allocated; i++) {
                GCHandle.FromIntPtr(_handles[i]).Free();
            }
        }
    }

    /// <summary>
    /// Without -X:ObjectSpace, a RubyContext starts recording the instances of Ruby classes when
    /// code that looks for them is parsed: a call to each_object - but not each_object(Class) or
    /// each_object(Module), which only walk modules, and those are always recorded - or to _id2ref,
    /// or a symbol naming either (send, method). The code is parsed before it runs, so each_object
    /// finds every object created from then on: by that code, by what it loads, and by the rest of
    /// a file that defines a method calling each_object. What was created before the code was
    /// loaded is not found; -X:ObjectSpace records from the start. A program that never asks never
    /// pays for the recording - a weak GC handle per object, which is several times the cost of
    /// Object#new itself.
    /// </summary>
    internal static class ObjectSpaceUse {
        /// <summary>
        /// Set while parsing, on the parsing thread; RubyContext.ParseSourceCode clears it before a
        /// parse and acts on it afterwards.
        /// </summary>
        [ThreadStatic]
        internal static bool Parsed;

        internal static void CallParsed(string/*!*/ methodName, Arguments args) {
            if (methodName == "each_object" ? !WalksOnlyModules(args) : methodName == "_id2ref") {
                Parsed = true;
            }
        }

        internal static void SymbolParsed(string/*!*/ name) {
            if (name == "each_object" || name == "_id2ref") {
                Parsed = true;
            }
        }

        // each_object(Class), each_object(::Module), ... - what test-unit and irb ask for.
        private static bool WalksOnlyModules(Arguments args) {
            if (args == null || args.Expressions.Length != 1) {
                return false;
            }
            var constant = args.Expressions[0] as ConstantVariable;
            return constant != null && constant.Qualifier == null && (constant.Name == "Class" || constant.Name == "Module");
        }
    }
}
