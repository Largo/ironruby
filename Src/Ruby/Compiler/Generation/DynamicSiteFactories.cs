using System;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;

namespace IronRuby.Compiler.Generation {
    /// <summary>
    /// Runtime replacement for LambdaExpression.CompileToMethod, which is unavailable on .NET Core.
    /// Dynamic-site initializer lambdas reference static FieldBuilders of the emitted type, so they
    /// cannot be compiled at emit time. They are registered here and compiled from the emitted type's
    /// static constructor, after the runtime type (and its real FieldInfos) exist.
    /// </summary>
    public static class DynamicSiteFactories {
        private sealed class Factory {
            internal LambdaExpression Lambda;
            // sites made from a binder (ClsTypeEmitter.AllocateDynamicSite): by field name, created by reflection, nothing compiled
            internal string[] SiteFields;
            internal CallSiteBinder[] SiteBinders;
        }

        private static readonly ConcurrentDictionary<int, Factory> _factories = new ConcurrentDictionary<int, Factory>();
        private static int _nextId;

        public static int Register(LambdaExpression/*!*/ factory) {
            return Register(factory, null, null);
        }

        public static int Register(LambdaExpression factory, string[] siteFields, CallSiteBinder[] siteBinders) {
            int id = Interlocked.Increment(ref _nextId);
            _factories[id] = new Factory { Lambda = factory, SiteFields = siteFields, SiteBinders = siteBinders };
            return id;
        }

        [Emitted]
        public static void RunFactory(int id, RuntimeTypeHandle typeHandle) {
            Factory factory;
            if (!_factories.TryRemove(id, out factory)) {
                throw new InvalidOperationException("Dynamic site factory already consumed: " + id);
            }
            Type type = Type.GetTypeFromHandle(typeHandle);
            if (factory.SiteFields != null) {
                for (int i = 0; i < factory.SiteFields.Length; i++) {
                    FieldInfo field = type.GetField(factory.SiteFields[i], BindingFlags.NonPublic | BindingFlags.Static);
                    // the field is a CallSite<T>: T is the site's delegate type
                    field.SetValue(null, CallSite.Create(field.FieldType.GetGenericArguments()[0], factory.SiteBinders[i]));
                }
            }
            if (factory.Lambda != null) {
                var rewritten = (LambdaExpression)new BuilderFieldRewriter(type).Visit(factory.Lambda);
                rewritten.Compile().DynamicInvoke();
            }
        }

        private sealed class BuilderFieldRewriter : ExpressionVisitor {
            private readonly Type/*!*/ _type;

            internal BuilderFieldRewriter(Type/*!*/ type) {
                _type = type;
            }

            protected override Expression VisitMember(MemberExpression node) {
                FieldInfo field = node.Member as FieldInfo;
                if (field != null && node.Expression == null && field.DeclaringType is TypeBuilder) {
                    FieldInfo runtimeField = _type.GetField(field.Name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                    if (runtimeField != null) {
                        return Expression.Field(null, runtimeField);
                    }
                }
                return base.VisitMember(node);
            }
        }
    }
}
