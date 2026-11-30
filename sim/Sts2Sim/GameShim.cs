using System.Reflection;
using HarmonyLib;

namespace Sts2Sim;

/// <summary>Patches to sts2.dll itself for subsystems irrelevant to simulation (saves, UI, platform).</summary>
public static class GameShim
{
    /// <summary>When true, RunManager.SetUpTest skips new-run initialization (used when loading a saved run).</summary>
    public static bool SkipNewRunInit;

    /// <summary>Set when the game calls RunManager.WinRun (victory ends the run by killing the player afterwards).</summary>
    public static bool RunWon;

    /// <summary>Called with "relic:ID" / "power:ID" whenever the game flashes a relic or power (it triggered). Null = off.</summary>
    public static Action<string>? OnFlash;
    static void RelicFlashPostfix(object __instance) { if (OnFlash != null && __instance is MegaCrit.Sts2.Core.Models.RelicModel r) OnFlash("relic:" + r.Id.Entry); }
    static void PowerFlashPostfix(object __instance) { if (OnFlash != null && __instance is MegaCrit.Sts2.Core.Models.PowerModel p) OnFlash("power:" + p.Id.Entry); }

    /// <summary>Set by the pending "choose a card" screen when it has no Skip button; consumed by the sim's card selector.</summary>
    public static bool ChooseScreenMustPick;
    static void ChooseScreenPrefix(IReadOnlyList<MegaCrit.Sts2.Core.Models.CardModel> cards, bool canSkip) => ChooseScreenMustPick = !canSkip && cards.Count > 0;

    public static void Install()
    {
        var h = new Harmony("sts2rai.gameshim");
        var asm = typeof(MegaCrit.Sts2.Core.Models.ModelDb).Assembly;
        // Save-file migrations: irrelevant to simulation; registering them touches controller config (Godot StringName).
        Skip(h, asm, "MegaCrit.Sts2.Core.Saves.Migrations.MigrationRegistry", "RegisterAllMigrations");
        Skip(h, asm, "MegaCrit.Sts2.Core.Saves.Migrations.MigrationManager", "ValidateMigrationPaths");

        // Command line: no args headless. Its cctor builds a Godot.Collections.Dictionary.
        var clh = asm.GetType("MegaCrit.Sts2.Core.Helpers.CommandLineHelper", true)!;
        h.Patch(AccessTools.Constructor(clh, searchForStatic: true), prefix: P(nameof(SkipPrefix)));
        h.Patch(AccessTools.Method(clh, "HasArg"), prefix: P(nameof(FalsePrefix)));
        h.Patch(AccessTools.Method(clh, "TryGetValue"), prefix: P(nameof(TryGetNullPrefix)));
        h.Patch(AccessTools.Method(clh, "GetValue"), prefix: P(nameof(NullStringPrefix)));

        h.Patch(AccessTools.Method(asm.GetType("MegaCrit.Sts2.Core.Runs.RunManager", true), "InitializeNewRun"), prefix: P(nameof(NewRunInitPrefix)));

        h.Patch(AccessTools.Method(asm.GetType("MegaCrit.Sts2.Core.Runs.RunManager", true), "WinRun"), prefix: P(nameof(WinRunPrefix)));
        // NetCombatCardDb only drops its pile subscriptions when a combat ends; sessions abandoned mid-combat (every search
        // restore) would otherwise keep every earlier combat's piles, cards and players alive (~100 MB per deck-power run).
        var cardDb = asm.GetType("MegaCrit.Sts2.Core.GameActions.Multiplayer.NetCombatCardDb", true)!;
        _cardDbEnd = AccessTools.Method(cardDb, "OnCombatEnded");
        h.Patch(AccessTools.Method(cardDb, "StartCombat"), prefix: P(nameof(CardDbStartPrefix)));
        // same-seed reconstruction (SeedReplay): reseed monster AI like the game does at the recorded map coordinate
        h.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Combat.CombatState), "CreateCreature"), postfix: P(nameof(CreateCreaturePostfix)));

        // "choose a card" screens: the selector API always receives 0..1, the real screen only allows skipping when canSkip
        h.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Commands.CardSelectCmd), "FromChooseACardScreen"), prefix: P(nameof(ChooseScreenPrefix)));

        // Effect log for the live overlay: relic / power "flash" = the game's own "this triggered" signal (no effect when unused)
        h.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Models.RelicModel), "Flash", [typeof(IEnumerable<MegaCrit.Sts2.Core.Entities.Creatures.Creature>)]),
            postfix: P(nameof(RelicFlashPostfix)));
        h.Patch(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Models.PowerModel), "Flash"), postfix: P(nameof(PowerFlashPostfix)));

        // Speech bubbles: pure VFX, returns a node (null = none shown).
        h.Patch(AccessTools.Method(asm.GetType("MegaCrit.Sts2.Core.Commands.TalkCmd", true), "Play"), prefix: P(nameof(NullObjectPrefix)));

        // Fake Merchant flavour lines read loc tables directly.
        h.Patch(AccessTools.Method(asm.GetType("MegaCrit.Sts2.Core.Models.Monsters.FakeMerchantMonster", true), "GetLinesForMove"), prefix: P(nameof(NoLinesPrefix)));

        // Monster death VFX/audio that dereference UI singletons without null checks (Kaiser Crab arms, Soul Nexus).
        foreach (var t in new[] { "Rocket", "Crusher" })
            h.Patch(AccessTools.Method(asm.GetType($"MegaCrit.Sts2.Core.Models.Monsters.{t}", true), "BeforeDeath"), prefix: P(nameof(CompletedTaskPrefix)));
        h.Patch(AccessTools.Method(asm.GetType("MegaCrit.Sts2.Core.Models.Monsters.SoulNexus", true), "AfterDeath", [typeof(MegaCrit.Sts2.Core.Entities.Creatures.Creature)]), prefix: P(nameof(SkipPrefix)));

        // --- performance (semantics-preserving) ---
        // CombatState.Players: original builds 3 lists via LINQ (Concat/Where/Select) and is called ~100x per action.
        if (Environment.GetEnvironmentVariable("STS2SIM_NO_PERF_PATCHES") != "1")
        {
            var csType = asm.GetType("MegaCrit.Sts2.Core.Combat.CombatState", true)!;
            h.Patch(AccessTools.PropertyGetter(csType, "Players"), prefix: P(nameof(FastPlayersPrefix)));
        }

        // Relics that read the current map point / map, which a simulated combat doesn't have (null => not marked).
        var fur = asm.GetType("MegaCrit.Sts2.Core.Models.Relics.FurCoat", true)!;
        h.Patch(AccessTools.Method(fur, "BeforeCombatStart"), prefix: P(nameof(NoMapPointPrefix)));
        h.Patch(AccessTools.Method(fur, "AfterCreatureAddedToCombat"), prefix: P(nameof(NoMapPointPrefix)));
        h.Patch(AccessTools.Method(asm.GetType("MegaCrit.Sts2.Core.Models.Relics.Pantograph", true), "AfterRoomEntered"), prefix: P(nameof(NoMapPointPrefix)));

        // Localization: no loc tables headless; text is cosmetic, return the key.
        var loc = asm.GetType("MegaCrit.Sts2.Core.Localization.LocString", true)!;
        h.Patch(AccessTools.Method(loc, "GetFormattedText"), prefix: P(nameof(LocKeyPrefix)));
        h.Patch(AccessTools.Method(loc, "GetRawText"), prefix: P(nameof(LocKeyPrefix)));
        foreach (var m in AccessTools.GetDeclaredMethods(loc).Where(m => m.Name == "Exists"))
            h.Patch(m, prefix: P(nameof(TruePrefix)));
    }

    static void Skip(Harmony h, Assembly asm, string type, string method)
    {
        var m = AccessTools.Method(asm.GetType(type, true), method) ?? throw new MissingMethodException(type, method);
        h.Patch(m, prefix: new HarmonyMethod(typeof(GameShim).GetMethod(nameof(SkipPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
    }

    static HarmonyMethod P(string name) => new(typeof(GameShim).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

    /// <summary>When set: map column + row + act index of the fight being reconstructed (see <see cref="SeedReplay"/>).</summary>
    public static long? MonsterRngOffset;
    static readonly bool SeedDebug = Environment.GetEnvironmentVariable("SEED_DEBUG") == "1";

    static void CreateCreaturePostfix(MegaCrit.Sts2.Core.Combat.CombatState __instance, MegaCrit.Sts2.Core.Entities.Creatures.Creature __result)
    {
        if (SeedDebug) Console.WriteLine($"[seeddbg] seed={__instance.RunState.Rng.StringSeed} act={__instance.RunState.CurrentActIndex} coord={__instance.RunState.CurrentMapCoord?.col},{__instance.RunState.CurrentMapCoord?.row} id={__result.CombatId} offsetOverride={MonsterRngOffset} visited={string.Join(" ", ((MegaCrit.Sts2.Core.Runs.RunState)__instance.RunState).VisitedMapCoords.Select(c => $"({c.col},{c.row})"))}");
        if (MonsterRngOffset is not { } off || __result.Monster is not { } m || __result.CombatId is not { } id) return;
        m.Rng = new MegaCrit.Sts2.Core.Random.Rng((ulong)((long)__instance.RunState.Rng.Seed + off + id));
    }

    static System.Reflection.MethodInfo? _cardDbEnd;
    static void CardDbStartPrefix(object __instance) => _cardDbEnd?.Invoke(__instance, [null]);

    static bool SkipPrefix() => false;
    static bool WinRunPrefix() { RunWon = true; return true; }

    static bool NoMapPointPrefix(MegaCrit.Sts2.Core.Models.RelicModel __instance, ref Task __result)
    {
        var rs = __instance.Owner.RunState;
        if (rs.CurrentMapPoint != null && rs.Map != null) return true;
        __result = Task.CompletedTask;
        return false;
    }

    static readonly AccessTools.FieldRef<MegaCrit.Sts2.Core.Combat.CombatState, List<MegaCrit.Sts2.Core.Entities.Creatures.Creature>> Allies =
        AccessTools.FieldRefAccess<MegaCrit.Sts2.Core.Combat.CombatState, List<MegaCrit.Sts2.Core.Entities.Creatures.Creature>>("_allies");
    static readonly AccessTools.FieldRef<MegaCrit.Sts2.Core.Combat.CombatState, List<MegaCrit.Sts2.Core.Entities.Creatures.Creature>> Enemies =
        AccessTools.FieldRefAccess<MegaCrit.Sts2.Core.Combat.CombatState, List<MegaCrit.Sts2.Core.Entities.Creatures.Creature>>("_enemies");

    static bool FastPlayersPrefix(MegaCrit.Sts2.Core.Combat.CombatState __instance, ref IReadOnlyList<MegaCrit.Sts2.Core.Entities.Players.Player> __result)
    {
        var list = new List<MegaCrit.Sts2.Core.Entities.Players.Player>(2);
        foreach (var c in Allies(__instance)) if (c.Player != null) list.Add(c.Player);
        foreach (var c in Enemies(__instance)) if (c.Player != null) list.Add(c.Player);
        __result = list;
        return false;
    }
    static bool CompletedTaskPrefix(ref Task __result) { __result = Task.CompletedTask; return false; }
    static bool NewRunInitPrefix() => !SkipNewRunInit;
    static bool NoLinesPrefix(ref IEnumerable<MegaCrit.Sts2.Core.Localization.LocString> __result) { __result = []; return false; }
    static bool NullObjectPrefix(ref object? __result) { __result = null; return false; }
    static bool LocKeyPrefix(MegaCrit.Sts2.Core.Localization.LocString __instance, ref string __result)
    { __result = __instance.LocTable + "." + __instance.LocEntryKey; return false; }
    static bool FalsePrefix(ref bool __result) { __result = false; return false; }
    static bool TruePrefix(ref bool __result) { __result = true; return false; }
    static bool NullStringPrefix(ref string? __result) { __result = null; return false; }
    static bool TryGetNullPrefix(ref bool __result, ref string? __1) { __1 = null; __result = false; return false; }
}
