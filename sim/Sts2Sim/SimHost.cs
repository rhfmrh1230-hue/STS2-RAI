using System.Diagnostics;
using System.Reflection;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Settings;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2Sim;

/// <summary>
/// One-time process boot of the game's logic without Godot (mirrors OneTimeInitialization.ExecuteEssential).
/// Must be called on the <see cref="HeadlessLoop"/> thread before using any game API. One simulation per process.
/// </summary>
public static class SimHost
{
    public static bool Booted { get; private set; }
    public static long BootMs { get; private set; }
    /// <summary>Last few exceptions thrown inside game code (first-chance), for stall diagnostics.</summary>
    public static readonly Queue<string> RecentGameExceptions = new();
    public static long FirstChanceCount;
    public static Dictionary<string, int>? ExceptionTypes;

    public static void Boot(string? gameLibDir = null, bool verbose = false)
    {
        if (Booted) return;
        var sw = Stopwatch.StartNew();
        gameLibDir ??= FindGameLib();
        GodotShim.ResDir = gameLibDir;
        GodotShim.UserDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(gameLibDir.TrimEnd('/'))!, "_userdata")).FullName;
        GodotShim.Verbose = verbose;
        GodotShim.Install();
        GameShim.Install();

        TestMode.TurnOnInternal(); // game skips VFX / waits / platform services in test mode
        typeof(ModManager).GetProperty("State")!.SetValue(null, ModManagerState.Skipped);
        AssemblyInfo.Init();
        ModelDb.Init();
        ModelIdSerializationCache.Init();
        ModelDb.InitIds();
        ActionTypes.Initialize();

        // Saves/prefs: in-memory defaults (test store), instant animations, profile 0.
        var saves = SaveManager.Instance;
        saves.InitSettingsDataForTest();
        saves.InitPrefsDataForTest();
        saves.PrefsSave.FastMode = FastModeType.Instant;
        typeof(SaveManager).GetField("_currentProfileId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(saves, (int?)0);

        // Game code sometimes throws inside fire-and-forget tasks (e.g. a UI singleton dereferenced headless) and the
        // exception vanishes; remember recent ones from game code so stalls can be diagnosed.
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            FirstChanceCount++;
            if (ExceptionTypes != null) lock (ExceptionTypes) { var k = e.Exception.GetType().Name + ": " + e.Exception.Message.Split('\n')[0][..Math.Min(80, e.Exception.Message.Split('\n')[0].Length)]; ExceptionTypes[k] = ExceptionTypes.GetValueOrDefault(k) + 1; }
            if (e.Exception is OperationCanceledException or GodotUnavailableException) return;
            var st = e.Exception.StackTrace;
            if (st == null || !st.Contains("MegaCrit.Sts2")) return;
            lock (RecentGameExceptions)
            {
                RecentGameExceptions.Enqueue($"{e.Exception.GetType().Name}: {e.Exception.Message} @ {st.Split('\n').FirstOrDefault(l => l.Contains("MegaCrit"))?.Trim()}");
                while (RecentGameExceptions.Count > 5) RecentGameExceptions.Dequeue();
            }
        };
        Booted = true;
        BootMs = sw.ElapsedMilliseconds;
    }

    /// <summary>Looks for env STS2_GAMELIB, else a "_gamelib" directory above the executable.</summary>
    public static string FindGameLib()
    {
        if (Environment.GetEnvironmentVariable("STS2_GAMELIB") is { Length: > 0 } env) return env;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "_gamelib");
            if (File.Exists(Path.Combine(candidate, "sts2.dll"))) return candidate;
        }
        throw new DirectoryNotFoundException("Could not find _gamelib/sts2.dll (set STS2_GAMELIB). See sim/README.md.");
    }
}
