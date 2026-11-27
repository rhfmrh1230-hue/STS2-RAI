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
