using System.Diagnostics;
using HeadlessProbe;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;

// Feasibility probe: boot sts2.dll game logic without the Godot engine and play one combat.
return HeadlessLoop.Run(MainAsync);

static async Task<int> MainAsync()
{
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    GodotShim.ResDir = Path.Combine(root, "_gamelib");
    GodotShim.UserDir = Directory.CreateDirectory(Path.Combine(root, "_userdata")).FullName;
    GodotShim.Verbose = Environment.GetEnvironmentVariable("PROBE_VERBOSE") == "1";
    string seed = Environment.GetEnvironmentVariable("PROBE_SEED") ?? "PROBE1";

    var boot = Stopwatch.StartNew();
    GodotShim.Install();
    GameShim.Install();
    TestMode.TurnOnInternal();
    typeof(ModManager).GetProperty("State")!.SetValue(null, ModManagerState.Skipped);
    AssemblyInfo.Init();
    ModelDb.Init();
    ModelIdSerializationCache.Init();
    ModelDb.InitIds();
    ActionTypes.Initialize();
    // Saves/prefs: in-memory defaults (test store), instant animations, profile 0.
    var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
    saves.InitSettingsDataForTest();
    saves.InitPrefsDataForTest();
    saves.PrefsSave.FastMode = MegaCrit.Sts2.Core.Settings.FastModeType.Instant;
    typeof(MegaCrit.Sts2.Core.Saves.SaveManager).GetField("_currentProfileId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(saves, (int?)0);
    Console.WriteLine($"[boot] models: cards={ModelDb.AllCards.Count()} relics={ModelDb.AllRelics.Count()} encounters={ModelDb.AllEncounters.Count()} ({boot.ElapsedMilliseconds}ms)");

    if (Environment.GetEnvironmentVariable("PROBE_MODE") == "one")
    {
        var ch = ModelDb.AllCharacters.First(c => c.Id.Entry == (Environment.GetEnvironmentVariable("PROBE_CHAR") ?? "IRONCLAD"));
        var enc = ModelDb.AllEncounters.First(e => e.Id.Entry == Environment.GetEnvironmentVariable("PROBE_ENC"));
        try { var r = await PlayOneCombat($"ONE_{ch.Id.Entry}/{enc.Id.Entry}/0", 0, log: true, character: ch, encounter: enc, extraCards: 15); Console.WriteLine($"[one] won={r.won}"); }
        catch (Exception e) { Console.WriteLine($"[one] FAIL {e.Message}"); if (Environment.GetEnvironmentVariable("PROBE_HANG") == "1") { Console.WriteLine("HUNG - attach now"); Console.Out.Flush(); await Task.Delay(-1); } }
        return 0;
    }

    if (Environment.GetEnvironmentVariable("PROBE_MODE") == "sweep")
    {
        var chars = ModelDb.AllCharacters.ToList();
        var encs = ModelDb.AllEncounters.ToList();
        int ok = 0, won = 0; var fails = new List<string>();
        var swp = Stopwatch.StartNew();
        int reps = int.Parse(Environment.GetEnvironmentVariable("PROBE_REPS") ?? "1");
        for (int rep = 0; rep < reps; rep++)
        foreach (var ch in chars)
            foreach (var enc in encs)
            {
                string tag = $"{ch.Id.Entry}/{enc.Id.Entry}/{rep}";
                Console.Error.WriteLine("SWEEP " + tag);
                try
                {
                    var combat = PlayOneCombat($"SW{rep}_{tag}", policySeed: (rep * 1000 + fails.Count + ok), log: false, character: ch, encounter: enc, extraCards: 15);
                    var idle = HeadlessLoop.Current!.WhenIdle();
                    if (await Task.WhenAny(combat, idle) == idle)
                        throw new TimeoutException($"loop went idle (game awaiting something): {Diag()}");
                    var r = await combat;
                    ok++; if (r.won) won++;
                }
                catch (Exception e) { fails.Add($"{tag}: {e.GetType().Name}: {e.Message.Split('\n')[0]}\n      {string.Join("\n      ", e.StackTrace?.Split('\n').Where(l => l.Contains("MegaCrit")).Take(4) ?? [])}"); }
            }
        int total = chars.Count * encs.Count * reps;
        Console.WriteLine($"[sweep] {chars.Count} chars x {encs.Count} encounters x {reps}: ok={ok}/{total} won={won} fails={fails.Count} time={swp.ElapsedMilliseconds}ms distinctCardsPlayed={Timing.CardsPlayed.Count}/{ModelDb.AllCards.Count()}");
        Console.WriteLine($"[errors] {GodotShim.Errors.Count} distinct game error sites:");
        foreach (var (k, v) in GodotShim.Errors.OrderByDescending(kv => kv.Value).Take(30)) Console.WriteLine($"  E x{v}: {k}");
        foreach (var f in fails.GroupBy(f => f[(f.IndexOf(':') + 1)..].Split('\n')[0]).OrderByDescending(g => g.Count())) Console.WriteLine($"  x{f.Count()} e.g. {f.First()}");
        return 0;
    }

    int n = int.Parse(Environment.GetEnvironmentVariable("PROBE_N") ?? "1");
    var results = new List<(bool won, int hp, int turns, string trace)>();
    var bench = Stopwatch.StartNew();
    for (int i = 0; i < n; i++)
    {
        var r = await PlayOneCombat(n == 1 ? seed : $"{seed}_{i}", policySeed: i, log: n == 1);
        results.Add(r);
        if (i == 0) { Console.WriteLine($"[first combat incl. JIT] {bench.ElapsedMilliseconds}ms"); bench.Restart(); }
    }
    if (n > 1)
    {
        double ms = bench.Elapsed.TotalMilliseconds / (n - 1);
        Console.WriteLine($"[bench] {n - 1} combats after warmup: {ms:F2} ms/combat = {1000 / ms:F0} combats/s/thread; " +
            $"winrate(random policy)={results.Count(r => r.won) * 100.0 / n:F0}% avgTurns={results.Average(r => r.turns):F1}");
        // determinism: replay the first 20 seeds and compare traces
        int mismatches = 0;
        for (int i = 0; i < Math.Min(20, n); i++)
        {
            var again = await PlayOneCombat($"{seed}_{i}", policySeed: i, log: false);
            if (again.trace != results[i].trace) { mismatches++; if (mismatches == 1) Console.WriteLine($"  MISMATCH seed {i}:\n   A={results[i].trace[..Math.Min(300, results[i].trace.Length)]}\n   B={again.trace[..Math.Min(300, again.trace.Length)]}"); }
        }
        Console.WriteLine($"[timing] setup={Timing.Setup / n:F2}ms/combat  combat={Timing.Combat / n:F2}ms/combat  distinct encounters={Timing.Encounters.Count}: {string.Join(", ", Timing.Encounters.OrderByDescending(k => k.Value).Select(k => $"{k.Key}x{k.Value}"))}");
        Console.WriteLine($"[determinism] replayed {Math.Min(20, n)} combats: {(mismatches == 0 ? "IDENTICAL" : $"{mismatches} MISMATCHES")}");
    }
    return 0;
}

static async Task<(bool won, int hp, int turns, string trace)> PlayOneCombat(string seed, int policySeed, bool log,
    CharacterModel? character = null, EncounterModel? encounter = null, int extraCards = 0)
{
    Timing.Mark();
    RunManager.Instance.CleanUp();
    var player = Player.CreateForNewRun(character ?? ModelDb.Character<Ironclad>(), UnlockState.all, 1uL);
    var state = RunState.CreateForTest(players: [player], ascensionLevel: 10, seed: seed);
    LocalContext.NetId = 1;
    RunManager.Instance.SetUpTest(state, new NetSingleplayerGameService());
    RunManager.Instance.GenerateRooms();
    var deckRng = new Random(policySeed * 7919 + 1);
    var pool = player.Character.CardPool.AllCards.ToList();
    for (int k = 0; k < extraCards && pool.Count > 0; k++)
        player.Deck.AddInternal(state.CreateCard(pool[deckRng.Next(pool.Count)], player));
    using var selector = MegaCrit.Sts2.Core.Commands.CardSelectCmd.UseSelector(
        new MegaCrit.Sts2.Core.AutoSlay.Helpers.AutoSlayCardSelector(new MegaCrit.Sts2.Core.Random.Rng((uint)policySeed)));
    if (log) Console.WriteLine($"[run] {player.Character.Id.Entry} A{state.AscensionLevel} seed={seed} hp={player.Creature.CurrentHp} deck={player.Deck.Cards.Count}");

    Timing.Setup += Timing.Mark();
    var sw = Stopwatch.StartNew();
    var room = await RunManager.Instance.EnterRoomDebug(RoomType.Monster, model: encounter?.ToMutable(), showTransition: false);
    var cm = CombatManager.Instance;
    var exec = RunManager.Instance.ActionExecutor;
    if (log) Console.WriteLine($"[combat] entered {room.GetType().Name}");

    bool CanAct()
    {
        var cs = cm.DebugOnlyGetState();
        return cs != null && cm.IsInProgress && !cm.IsOverOrEnding && !cm.IsStarting && !cm.PlayerActionsDisabled
            && cs.CurrentSide == CombatSide.Player && !cm.EndingPlayerTurnPhaseOne && !cm.EndingPlayerTurnPhaseTwo
            && !exec.IsRunning;
    }

    // Yield to the loop until the player can act, or combat is over.
    async Task<bool> WaitUntilCanActOrOver()
    {
        for (int spins = 0; spins < 200_000; spins++)
        {
            if (!cm.IsInProgress && !cm.IsStarting) return false;
            if (CanAct()) return true;
            await Task.Yield();
        }
        throw new TimeoutException($"spin-wait exceeded: {Diag()}");
    }

    var rng = new Random(policySeed);
    var trace = new System.Text.StringBuilder();
    int lastTurn = -1, actions = 0, actionsThisTurn = 0;
    while (await WaitUntilCanActOrOver())
    {
        if (player.PlayerCombatState!.TurnNumber > 60) throw new TimeoutException($"turn limit (60) reached: {Diag()}");
        if (actionsThisTurn > 300) throw new TimeoutException($"turn not advancing after end-turn requests: {Diag()} hand=[{string.Join(",", player.PlayerCombatState.Hand.Cards.Select(c => c.Id.Entry))}]");
        var cs = cm.DebugOnlyGetState()!;
        var pcs = player.PlayerCombatState!;
        var enemies = cs.Enemies.Where(e => e.IsAlive).ToList();
        if (pcs.TurnNumber != lastTurn)
        {
            lastTurn = pcs.TurnNumber;
            actionsThisTurn = 0;
            string line = ($"  turn {pcs.TurnNumber}: hp={player.Creature.CurrentHp} blk={player.Creature.Block} energy={pcs.Energy} " +
                $"hand=[{string.Join(",", pcs.Hand.Cards.Select(c => c.Id.Entry))}] " +
                $"enemies=[{string.Join(",", enemies.Select(e => $"{e.Monster?.Id.Entry}:{e.CurrentHp}+{e.Block}"))}]");
            trace.AppendLine(line);
            if (log) Console.WriteLine(line);
        }
        var card = ++actionsThisTurn > 40 ? null : pcs.Hand.Cards.Where(c => c.CanPlay()).OrderBy(_ => rng.Next()).FirstOrDefault();
        if (card != null)
        {
            Creature? target = null;
            if (!card.CanPlayTargeting(null))
            {
                var targets = cs.Creatures.Where(c => c.IsAlive && card.CanPlayTargeting(c)).ToList();
                if (targets.Count == 0) throw new InvalidOperationException($"no valid target for {card.Id.Entry} ({card.TargetType})");
                target = targets[rng.Next(targets.Count)];
            }
            if (!card.TryManualPlay(target)) throw new InvalidOperationException($"TryManualPlay failed for {card.Id.Entry}");
            Timing.CardsPlayed.Add(card.Id.Entry);
        }
        else
        {
            RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, pcs.TurnNumber));
        }
        actions++;
        await Task.Yield();
    }

    Timing.Combat += Timing.Mark();
    Timing.Encounters[cm.DebugOnlyGetState()?.Encounter?.Id.Entry ?? (room as CombatRoom)?.Encounter?.Id.Entry ?? "?"] = 1 + Timing.Encounters.GetValueOrDefault((room as CombatRoom)?.Encounter?.Id.Entry ?? "?");
    bool won = player.Creature.IsAlive;
    if (log) Console.WriteLine($"[combat] {(won ? "WON" : "LOST")} hp={player.Creature.CurrentHp}/{player.Creature.MaxHp} turns={lastTurn} actions={actions} " +
        $"time={sw.ElapsedMilliseconds}ms loopItems={HeadlessLoop.Current!.Executed}");
    return (won, player.Creature.CurrentHp, lastTurn, trace.ToString());
}

static string Diag()
{
    var cm = CombatManager.Instance;
    var cs = cm.DebugOnlyGetState();
    var p = cs?.Players.FirstOrDefault();
    return $"inProgress={cm.IsInProgress} starting={cm.IsStarting} ending={cm.IsOverOrEnding} disabled={cm.PlayerActionsDisabled} side={cs?.CurrentSide} " +
           $"execRunning={RunManager.Instance.ActionExecutor?.IsRunning} turn={p?.PlayerCombatState?.TurnNumber} hp={p?.Creature.CurrentHp} " +
           $"enemies=[{string.Join(",", cs?.Enemies.Select(e => $"{e.Monster?.Id.Entry}:{e.CurrentHp}") ?? [])}]";
}

static class Timing
{
    static readonly Stopwatch Sw = Stopwatch.StartNew();
    static double _last;
    public static double Setup, Combat;
    public static readonly Dictionary<string, int> Encounters = new();
    public static readonly HashSet<string> CardsPlayed = new();
    public static double Mark() { var now = Sw.Elapsed.TotalMilliseconds; var d = now - _last; _last = now; return d; }
}

