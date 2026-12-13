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
using MSA = System.Linq.Expressions;

using Microsoft.Scripting;
using System.Numerics;
using Microsoft.Scripting.Runtime;
using AstUtils = Microsoft.Scripting.Ast.Utils;

namespace IronRuby.Compiler.Ast {
    
    public partial class Literal : Expression {
        private readonly object _value;
        
        public object Value {
            get { return _value; }
        }

        private Literal(object value, SourceSpan location)
            : base(location) {
            _value = value;
        }

        public static Literal/*!*/ Integer(int value, SourceSpan location) {
            return new Literal(ScriptingRuntimeHelpers.Int32ToObject(value), location);
        }

        public static Literal/*!*/ Long(long value, SourceSpan location) {
            return new Literal(value, location);
        }

        public static Literal/*!*/ Double(double value, SourceSpan location) {
            return new Literal(value, location);
        }

        public static Literal/*!*/ BigInteger(BigInteger/*!*/ value, SourceSpan location) {
            return new Literal(value, location);
        }

        public static Literal/*!*/ Nil(SourceSpan location) {
            return new Literal(null, location);
        }

        public static Literal/*!*/ True(SourceSpan location) {
            return new Literal(ScriptingRuntimeHelpers.True, location);
        }

        public static Literal/*!*/ False(SourceSpan location) {
            return new Literal(ScriptingRuntimeHelpers.False, location);
        }

        /// <summary>
        /// IR_LITERAL_BOXES=0: a Float literal, or an Integer literal that fits in 64 bits, is a typed constant, boxed again wherever it
        /// goes as an object - an argument, a local, an array element - as it was.
        /// </summary>
        internal static readonly bool SharedBoxesEnabled = Environment.GetEnvironmentVariable("IR_LITERAL_BOXES") != "0";

        internal override MSA.Expression/*!*/ TransformReadCore(AstGenerator/*!*/ gen) {
            // A numeric literal is an object constant holding the one box made when the literal was parsed: typed as a
            // double (or int, long) the constant was converted to object wherever it was used, which allocated a new box on
            // every evaluation (`system.advance(0.01)', NBody's 24 bytes per call). The box is never written - Floats and
            // Integers are immutable - and CRuby's flonums and fixnums are the same object at every evaluation too.
            if (SharedBoxesEnabled && (_value is double || _value is int || _value is long)) {
                return MSA.Expression.Constant(_value, typeof(object));
            }
            return AstUtils.Constant(_value);
        }

        internal override string/*!*/ GetNodeName(AstGenerator/*!*/ gen) {
            if (_value == null) {
                return "nil";
            } else if (_value is bool) {
                return (bool)_value ? "true" : "false";
            } else {
                return base.GetNodeName(gen);
            }
        }
    }
}
