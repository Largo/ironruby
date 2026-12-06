using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;

public abstract class Site { public abstract object Invoke(object x); }
public sealed class AddSite : Site { public override object Invoke(object x) => (int)x + 1; }

public static class Probe {
    // the body every variant runs: a loop of virtual calls through an abstract class (one implementation seen: a guarded
    // devirtualization candidate under PGO) and delegate calls, as a Ruby body calls its sites' Targets
    static void EmitBody(ILGenerator il) {
        // static object Run(Site s, Func<object, object> f, int n) { object acc = 0; for (i = 0; i < n; i++) { acc = s.Invoke(acc); acc = f(acc); } return acc; }
        var acc = il.DeclareLocal(typeof(object));
        var i = il.DeclareLocal(typeof(int));
        var top = il.DefineLabel(); var cond = il.DefineLabel();
        il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Box, typeof(int)); il.Emit(OpCodes.Stloc, acc);
        il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, i);
        il.Emit(OpCodes.Br, cond);
        il.MarkLabel(top);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, acc); il.Emit(OpCodes.Callvirt, typeof(Site).GetMethod("Invoke")); il.Emit(OpCodes.Stloc, acc);
        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, acc); il.Emit(OpCodes.Callvirt, typeof(Func<object, object>).GetMethod("Invoke")); il.Emit(OpCodes.Stloc, acc);
        il.Emit(OpCodes.Ldloc, i); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, i);
        il.MarkLabel(cond);
        il.Emit(OpCodes.Ldloc, i); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Blt, top);
        il.Emit(OpCodes.Ldloc, acc); il.Emit(OpCodes.Ret);
    }

    static readonly Type[] Params = { typeof(Site), typeof(Func<object, object>), typeof(int) };

    static Func<Site, Func<object, object>, int, object> Dynamic() {
        var dm = new DynamicMethod("RunDynamic", typeof(object), Params, typeof(Probe).Module, true);
        EmitBody(dm.GetILGenerator());
        return dm.CreateDelegate<Func<Site, Func<object, object>, int, object>>();
    }

    static Func<Site, Func<object, object>, int, object> Assembly(AssemblyBuilderAccess access, string name) {
        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), access);
        var mb = ab.DefineDynamicModule(name);
        var tb = mb.DefineType("T" + name, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
        var m = tb.DefineMethod("Run" + name, MethodAttributes.Public | MethodAttributes.Static, typeof(object), Params);
        EmitBody(m.GetILGenerator());
        var t = tb.CreateType();
        return t.GetMethod("Run" + name).CreateDelegate<Func<Site, Func<object, object>, int, object>>();
    }

    static void EmitCost() {
        const int n = 2000;
        var sw = Stopwatch.StartNew();
        for (int k = 0; k < n; k++) { var f = Dynamic(); f(new AddSite(), x => x, 1); }
        Console.WriteLine($"emit+first call, DynamicMethod:        {sw.Elapsed.TotalMilliseconds * 1000 / n,7:F1} us");
        var ab = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Many"), AssemblyBuilderAccess.Run);
        var mb = ab.DefineDynamicModule("Many");
        sw.Restart();
        for (int k = 0; k < n; k++) {
            var tb = mb.DefineType("T" + k, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
            var m = tb.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(object), Params);
            EmitBody(m.GetILGenerator());
            var f = tb.CreateType().GetMethod("Run").CreateDelegate<Func<Site, Func<object, object>, int, object>>();
            f(new AddSite(), x => x, 1);
        }
        Console.WriteLine($"emit+first call, one type per method:  {sw.Elapsed.TotalMilliseconds * 1000 / n,7:F1} us");
        long before = GC.GetTotalMemory(true);
        for (int k = 0; k < n; k++) {
            var tb = mb.DefineType("U" + k, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Abstract);
            var m = tb.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(object), Params);
            EmitBody(m.GetILGenerator());
            tb.CreateType().GetMethod("Run").CreateDelegate<Func<Site, Func<object, object>, int, object>>();
        }
        Console.WriteLine($"retained managed memory per type+method: {(GC.GetTotalMemory(true) - before) / n,7} bytes (never freed: not collectible)");
        // warm-up: first calls of a fresh method, tiered (Tier0, instrumented) against FullOpts
        foreach (var kind in new[] { "dynamic", "run" }) {
            var f = kind == "dynamic" ? Dynamic() : Assembly(AssemblyBuilderAccess.Run, "W" + kind);
            var s = new AddSite(); Func<object, object> d = x => (int)x + 2;
            sw.Restart();
            for (int k = 0; k < 2000; k++) f(s, d, 8);
            Console.WriteLine($"first 2000 calls, {kind,-8}: {sw.Elapsed.TotalMilliseconds * 1e6 / 2000,7:F1} ns/call");
        }
    }

    public static void Main(string[] args) {
        if (args[0] == "cost") { EmitCost(); return; }
        var variant = args[0];
        var f = variant switch {
            "dynamic" => Dynamic(),
            "collectible" => Assembly(AssemblyBuilderAccess.RunAndCollect, "Collectible"),
            "run" => Assembly(AssemblyBuilderAccess.Run, "Run"),
            _ => throw new ArgumentException(variant)
        };
        Site s = new AddSite();
        Func<object, object> d = x => (int)x + 2;
        // many calls of a short body (as a Ruby method is called), then time
        for (int k = 0; k < 200_000; k++) f(s, d, 8);
        Thread.Sleep(300);
        for (int k = 0; k < 200_000; k++) f(s, d, 8);
        var best = double.MaxValue;
        for (int r = 0; r < 5; r++) {
            var sw = Stopwatch.StartNew();
            object o = null;
            for (int k = 0; k < 1_000_000; k++) o = f(s, d, 8);
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds * 1e6 / 1_000_000);
            GC.KeepAlive(o);
        }
        Console.WriteLine($"{variant,-12} {best,7:F1} ns/call");
    }
}
