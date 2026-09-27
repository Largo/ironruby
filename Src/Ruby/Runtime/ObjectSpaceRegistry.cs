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
    /// Without -X:ObjectSpace, a RubyContext records the instances of Ruby classes only once code
    /// that looks for them has been parsed - and parsing comes before running, so each_object finds
    /// what is created from then on: by that code, by what it loads, and by the rest of a file that
    /// defines a method calling each_object. What was created before is not found; -X:ObjectSpace
    /// records from the start. A program that never asks pays nothing: the recording costs a weak
    /// GC handle per object, which is several times the cost of Object#new itself.
    ///
    /// What is recorded depends on what the code asks for:
    ///  * each_object(Class), each_object(Module) walk only modules, which are always recorded.
    ///  * each_object(Name) or each_object(Outer::Name) - a constant - records the instances of the
    ///    classes held by constants called Name, and of their subclasses
    ///    (RubyContext.RecordInstancesOf), so that a library looking up its own objects costs only
    ///    those objects. concurrent-ruby's Promises does, and Rails loads it.
    ///  * Any other each_object, _id2ref, or a symbol naming either (send, method) records every
    ///    object (RubyContext.StartRecordingObjects).
    /// </summary>
    internal static class ObjectSpaceUse {
        // Set while parsing, on the parsing thread; RubyContext.ParseSourceCode clears them before
        // a parse and acts on them afterwards.
        [ThreadStatic]
        internal static bool AllObjects;
        [ThreadStatic]
        internal static List<string> ClassNames;

        internal static void Reset() {
            AllObjects = false;
            ClassNames = null;
        }

        internal static void CallParsed(string/*!*/ methodName, Arguments args) {
            if (methodName == "each_object") {
                var constant = (args != null && args.Expressions.Length == 1) ? args.Expressions[0] as ConstantVariable : null;
                if (constant == null) {
                    AllObjects = true;
                } else if (constant.Qualifier != null || (constant.Name != "Class" && constant.Name != "Module")) {
                    (ClassNames ?? (ClassNames = new List<string>())).Add(constant.Name);
                }
            } else if (methodName == "_id2ref") {
                AllObjects = true;
            }
        }

        internal static void SymbolParsed(string/*!*/ name) {
            if (name == "each_object" || name == "_id2ref") {
                AllObjects = true;
            }
        }
    }
}
