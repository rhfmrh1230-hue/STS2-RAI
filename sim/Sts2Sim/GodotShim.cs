using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace Sts2Sim;

/// <summary>Thrown instead of segfaulting when game code calls a Godot native API we haven't stubbed.</summary>
public sealed class GodotUnavailableException(string api) : Exception($"Godot API called headless: {api}");

/// <summary>
/// Patches Godot's static engine APIs so sts2.dll can run without the engine.
/// Known-harmless calls get managed stubs; everything else throws a managed exception
/// (with a stack trace) instead of jumping through a null native function pointer.
/// </summary>
public static class GodotShim
{
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    public static bool Verbose;
    /// <summary>Directory standing in for res:// (game install files).</summary>
    public static string ResDir = "";
    /// <summary>Directory standing in for user:// (scratch user data).</summary>
    public static string UserDir = "";
    public static int Patched, Failed;
    public static readonly List<string> FailedNames = [];

    static readonly string[] ThrowingTypes =
    [
        "Godot.GD", "Godot.OS", "Godot.Engine", "Godot.Time", "Godot.ResourceLoader",
        "Godot.ProjectSettings", "Godot.FileAccess", "Godot.DirAccess", "Godot.DisplayServer", "Godot.Input",
    ];

    public static void Install()
    {
        var harmony = new Harmony("sts2rai.godotshim");
        var godot = typeof(Godot.GD).Assembly;
        var stubbed = new HashSet<MethodBase>();

        void Stub(string type, string name, string prefix)
        {
            var pre = new HarmonyMethod(typeof(GodotShim).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)!);
            foreach (var m in godot.GetType(type, true)!.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == name && !m.IsGenericMethodDefinition))
            {
                harmony.Patch(m, prefix: pre);
                stubbed.Add(m);
                Patched++;
            }
        }

        // Callable.CallDeferred -> run on the headless main loop next "frame"
        harmony.Patch(AccessTools.Method(typeof(Godot.Callable), "CallDeferred"),
            prefix: new HarmonyMethod(typeof(GodotShim).GetMethod(nameof(CallDeferredPrefix), BindingFlags.Static | BindingFlags.NonPublic)!));
        Patched++;

        // Logging -> console (or silence)
        foreach (var n in new[] { "Print", "PrintRich", "PrintErr", "PrintRaw", "PrintS", "PrintT", "PushError", "PushWarning" })
            Stub("Godot.GD", n, nameof(PrintPrefix));
        Stub("Godot.OS", "GetCmdlineArgs", nameof(EmptyStringArray));
        Stub("Godot.OS", "GetCmdlineUserArgs", nameof(EmptyStringArray));
        Stub("Godot.OS", "HasFeature", nameof(False));
        Stub("Godot.OS", "IsDebugBuild", nameof(False));
        Stub("Godot.OS", "GetName", nameof(OsName));
        Stub("Godot.OS", "GetExecutablePath", nameof(ExePath));
        Stub("Godot.OS", "GetEnvironment", nameof(GetEnv));
        Stub("Godot.OS", "HasEnvironment", nameof(HasEnv));
        Stub("Godot.Engine", "IsEditorHint", nameof(False));
        Stub("Godot.Time", "GetTicksMsec", nameof(TicksMsec));
        Stub("Godot.Time", "GetTicksUsec", nameof(TicksUsec));
        Stub("Godot.ResourceLoader", "Exists", nameof(False));
        Stub("Godot.ResourceLoader", "Load", nameof(NullResource)); // textures/scenes: cosmetic, callers null-check nodes
        Stub("Godot.ProjectSettings", "GlobalizePath", nameof(GlobalizePath));
        Stub("Godot.FileAccess", "FileExists", nameof(FileExists));
        Stub("Godot.DirAccess", "DirExistsAbsolute", nameof(DirExists));
        Stub("Godot.DirAccess", "MakeDirRecursiveAbsolute", nameof(MakeDir));
        Stub("Godot.DirAccess", "GetFilesAt", nameof(GetFilesAt));
        Stub("Godot.DirAccess", "GetDirectoriesAt", nameof(GetDirsAt));

        InstallNativeTrap();
        var thrower = new HarmonyMethod(typeof(GodotShim).GetMethod(nameof(ThrowPrefix), BindingFlags.Static | BindingFlags.NonPublic)!);
        foreach (var tn in ThrowingTypes)
        {
            var t = godot.GetType(tn);
            if (t == null) continue;
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (stubbed.Contains(m) || m.IsGenericMethodDefinition) continue;
                try { harmony.Patch(m, prefix: thrower); Patched++; }
                catch { Failed++; }
            }
        }
    }

    /// <summary>
    /// Catch-all: every managed->native call in GodotSharp goes through function pointers in
    /// NativeFuncs._unmanagedCallbacks (normally filled by the engine). We fill every slot with a trap
    /// that prints the managed stack and exits, so unknown native calls are diagnosable instead of segfaults.
    /// </summary>
    public static unsafe void InstallNativeTrap()
    {
        var nf = typeof(Godot.GD).Assembly.GetType("Godot.NativeInterop.NativeFuncs", true)!;
        var cbType = nf.GetNestedType("UnmanagedCallbacks", BindingFlags.NonPublic)!;
        int slots = cbType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length;
        int size = slots * sizeof(nint);
        var table = (nint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)size);
        delegate* unmanaged<void> trap = &NativeTrap;
        for (int i = 0; i < slots; i++) table[i] = (nint)trap;
        foreach (var (slot, fn) in FakeNatives.Table)
        {
            var field = cbType.GetField(slot, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(cbType.Name, slot);
            table[(int)System.Runtime.InteropServices.Marshal.OffsetOf(cbType, field.Name) / sizeof(nint)] = fn;
        }
        nf.GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [(nint)table, size]);
        NativeSlots = slots;
    }

    public static int NativeSlots;

    [System.Runtime.InteropServices.UnmanagedCallersOnly]
    static void NativeTrap()
    {
        Console.Out.Flush();
        Console.Error.WriteLine("=== GODOT NATIVE CALL (no engine) ===\n" + Environment.StackTrace);
        Console.Error.Flush();
        Environment.Exit(134);
    }

    // ---- prefixes (return false = skip original) ----
    static bool ThrowPrefix(MethodBase __originalMethod) =>
        throw new GodotUnavailableException($"{__originalMethod.DeclaringType?.Name}.{__originalMethod.Name}");

    /// <summary>Game error logs (PrintErr), grouped by first line + first game stack frame.</summary>
    public static readonly Dictionary<string, int> Errors = new();
    /// <summary>Full text of every game error log, in order (capped).</summary>
    public static readonly List<string> ErrorLog = new();

    public static long PrintCount;

    static bool PrintPrefix(MethodBase __originalMethod, object[] __args)
    {
        PrintCount++;
        if (__originalMethod.Name is "PrintErr" or "PushError")
        {
            var text = string.Concat(__args.SelectMany(a => a is object[] arr ? arr : [a]));
            var lines = text.Split('\n');
            var key = lines[0].Trim();
            if (key.Length > 160) key = key[..160];
            var frame = lines.Skip(1).FirstOrDefault(l => l.Contains("MegaCrit") && !l.Contains("Logging") && !l.Contains("TaskHelper"))?.Trim();
            key += " @ " + frame;
            lock (Errors)
            {
                Errors[key] = Errors.GetValueOrDefault(key) + 1;
                if (ErrorLog.Count < 10_000) ErrorLog.Add(text);
            }
        }
        if (Verbose)
        {
            var parts = __args.SelectMany(a => a is object[] arr ? arr : [a]);
            Console.Error.WriteLine($"[godot:{__originalMethod.Name}] {string.Concat(parts)}");
        }
        return false;
    }

    static bool GlobalizePath(string __0, ref string __result)
    {
        __result = __0.StartsWith("res://") ? Path.Combine(ResDir, __0[6..])
                 : __0.StartsWith("user://") ? Path.Combine(UserDir, __0[7..])
                 : __0;
        return false;
    }

    static string Real(string p) { string r = p; GlobalizePath(p, ref r); return r; }
    static bool FileExists(string __0, ref bool __result) { __result = File.Exists(Real(__0)); return false; }
    static bool DirExists(string __0, ref bool __result) { __result = Directory.Exists(Real(__0)); return false; }
    static bool MakeDir(string __0, ref Godot.Error __result) { Directory.CreateDirectory(Real(__0)); __result = Godot.Error.Ok; return false; }
    static bool GetFilesAt(string __0, ref string[] __result)
    { var d = Real(__0); __result = Directory.Exists(d) ? Directory.GetFiles(d).Select(Path.GetFileName).ToArray()! : []; return false; }
    static bool GetDirsAt(string __0, ref string[] __result)
    { var d = Real(__0); __result = Directory.Exists(d) ? Directory.GetDirectories(d).Select(Path.GetFileName).ToArray()! : []; return false; }

    static bool CallDeferredPrefix(ref Godot.Callable __instance)
    {
        var del = __instance.Delegate ?? throw new GodotUnavailableException("Callable.CallDeferred on a non-delegate Callable");
        void Invoke() => del.DynamicInvoke(del.Method.GetParameters().Length == 0 ? null : new object?[del.Method.GetParameters().Length]);
        if (HeadlessLoop.Current is { } loop) loop.Defer(Invoke); else Invoke();
        return false;
    }

    static bool NullResource(ref Godot.Resource? __result) { __result = null; return false; }

    static bool EmptyStringArray(ref string[] __result) { __result = []; return false; }
    static bool False(ref bool __result) { __result = false; return false; }
    static bool OsName(ref string __result) { __result = "Linux"; return false; }
    static bool ExePath(ref string __result) { __result = Environment.ProcessPath ?? ""; return false; }
    static bool GetEnv(string __0, ref string __result) { __result = Environment.GetEnvironmentVariable(__0) ?? ""; return false; }
    static bool HasEnv(string __0, ref bool __result) { __result = Environment.GetEnvironmentVariable(__0) != null; return false; }
    static bool TicksMsec(ref ulong __result) { __result = (ulong)Clock.ElapsedMilliseconds; return false; }
    static bool TicksUsec(ref ulong __result) { __result = (ulong)(Clock.Elapsed.TotalMilliseconds * 1000); return false; }
}
