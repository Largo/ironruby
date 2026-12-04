/* ****************************************************************************
 *
 * The Ruby frames of typed bodies, for backtraces (RubyStackTraceBuilder).
 *
 * A typed body is a DynamicMethod: compiled on its own (a body a caller calls directly, or one that calls
 * itself), or made part of its entry (JitStub.BuildEntry), whose frame is then the entry's. Ruby code runs under
 * such a frame only through a few calls of its own (JitCompiler.Lines.cs): a direct call of another typed body or
 * of itself, a construction, the call a direct call falls back to (JitSelfCallSite). A frame of the body is then
 * on the stack, and CRuby reports it with the line of that call.
 *
 * The runtime keeps no IL offsets for a DynamicMethod, so the line is not found from the frame's own position. It
 * is found from the frame above it: each call that may run Ruby code calls a method that no other such call of the
 * same body on another line calls (the first line the callee itself, every other line a trampoline named for it), and
 * the body records which method each line calls. The walk looks the frame up when a backtrace is taken; a call through
 * a trampoline pays for one more call and return.
 *
 * ***************************************************************************/

using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace IronRuby.Runtime.Jit {

    /// <summary>A call of a typed body that may run Ruby code: what it calls, and its line.</summary>
    internal sealed class JitLinePoint {
        // a Delegate (the callee's typed body, a trampoline), the StrongBox<Delegate> a self-call goes through (holding the
        // body or a trampoline to it), or a MethodBase
        internal readonly object/*!*/ Key;
        internal readonly int Line;

        internal JitLinePoint(object/*!*/ key, int line) {
            Key = key;
            Line = line;
        }

        /// <summary>The method whose frame is right above the body's while the call runs, or null if not known yet.</summary>
        internal MethodBase Method {
            get {
                var d = Key as Delegate;
                if (d != null) { return d.Method; }
                var cell = Key as StrongBox<Delegate>;
                if (cell != null) { return (cell.Value != null) ? cell.Value.Method : null; }
                return Key as MethodBase;
            }
        }
    }

    internal static class JitFrames {
        private sealed class Info {
            internal readonly JitLinePoint[]/*!*/ Points;
            // the method's frame name (RubyStackTraceBuilder.EncodeMethodName), for an entry whose frame is the body's
            internal readonly string/*!*/ Name;

            internal Info(JitLinePoint[]/*!*/ points, string/*!*/ name) {
                Points = points;
                Name = name;
            }
        }

        private static readonly ConditionalWeakTable<MethodBase, Info>/*!*/ _frames = new ConditionalWeakTable<MethodBase, Info>();

        /// <summary>
        /// Records the frames of <paramref name="compiled"/>, a delegate of a typed body or of an entry that has the bodies
        /// <paramref name="codes"/> as part of it. Nothing for bodies that run no Ruby code.
        /// </summary>
        internal static void Register(Delegate/*!*/ compiled, params JitCode[]/*!*/ codes) {
            JitLinePoint[] points = null;
            string name = null;
            foreach (var code in codes) {
                if (code == null || code.LinePoints == null) { continue; }
                name = name ?? code.Lambda.Name;
                if (points == null) {
                    points = code.LinePoints;
                } else {
                    var all = new JitLinePoint[points.Length + code.LinePoints.Length];
                    points.CopyTo(all, 0);
                    code.LinePoints.CopyTo(all, points.Length);
                    points = all;
                }
            }
            if (points != null && name != null) {
                _frames.AddOrUpdate(compiled.Method, new Info(points, name));
            }
        }

        /// <summary>
        /// The frame of <paramref name="method"/>, a typed body or an entry with one as part of it, while it calls
        /// <paramref name="callee"/> (the method of the frame right above it): the body's frame name and the line of the call.
        /// False if the frame is not one or the call is not one that may run Ruby code.
        /// </summary>
        internal static bool TryGetFrame(MethodBase/*!*/ method, MethodBase callee, out string name, out int line) {
            name = null;
            line = 0;
            Info info;
            if (callee == null || !_frames.TryGetValue(method, out info)) { return false; }
            foreach (var point in info.Points) {
                if (point.Method == callee) {
                    name = info.Name;
                    line = point.Line;
                    return true;
                }
            }
            return false;
        }
    }
}
