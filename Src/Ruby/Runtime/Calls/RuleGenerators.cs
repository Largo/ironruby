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
using System.Linq.Expressions;
using IronRuby.Builtins;

namespace IronRuby.Runtime.Calls {
    using AstUtils = Microsoft.Scripting.Ast.Utils;

    public delegate void RuleGenerator(MetaObjectBuilder/*!*/ result, CallArguments/*!*/ args, string/*!*/ name);

    public static class RuleGenerators {
        public static void InstanceConstructor(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, string/*!*/ name) {
            ((RubyClass)args.Target).BuildObjectConstruction(metaBuilder, args, name);
        }

        public static void InstanceAllocator(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, string/*!*/ name) {
            ((RubyClass)args.Target).BuildObjectAllocation(metaBuilder, args, name);
        }

        public static void MethodCall(MetaObjectBuilder/*!*/ metaBuilder, CallArguments/*!*/ args, string/*!*/ name) {
            ((RubyMethod)args.Target).BuildInvoke(metaBuilder, args);
            // the frame of Method#call (#[], #===), which MRI shows (MethodCallFrames); not for UnboundMethod#bind_call's call or a
            // Method's Proc's, which mark their sites so: MRI's calls the method itself
            if (metaBuilder.Result != null && !args.Signature.HidesMethodCallFrame) {
                Expression body = metaBuilder.Result;
                if (metaBuilder.Error) {
                    // the rule's own error - a wrong number of arguments, raised in the method's frame (AddCalleeFrame) - is thrown
                    // from under Method#call's frame too, as MRI's is: the throw is the lifted body (setting Result clears Error)
                    body = Expression.Throw(RubyExceptionData.UnkeptLibraryErrors
                        ? Expression.Call(typeof(RubyExceptionData).GetMethod("MarkUnkept"), AstUtils.Convert(body, typeof(Exception)))
                        : body, typeof(object));
                }
                metaBuilder.Result = MethodCallFrames.Wrap(body, name);
            }
        }
    }
}
