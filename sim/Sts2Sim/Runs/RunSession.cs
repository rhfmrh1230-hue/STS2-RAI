using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;
using Sts2Sim.Bots;

namespace Sts2Sim.Runs;

/// <summary>Decisions of a full run. Combat goes through <see cref="ICombatBot"/>; everything else through these hooks.</summary>
public interface IRunPolicy
{
    ICombatBot Combat { get; }
    MapPoint ChooseMapPoint(RunSession r, IReadOnlyList<MapPoint> options);
    int ChooseEventOption(RunSession r, EventModel ev, IReadOnlyList<EventOption> options);
    int ChooseRestOption(RunSession r, IReadOnlyList<RestSiteOption> options);
    /// <summary>Index into options, or -1 to skip (or an alternative via <paramref name="alternatives"/>).</summary>
    CardRewardSelection ChooseCardReward(RunSession r, IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives);
    IReadOnlyList<int> ChooseCards(RunSession r, IReadOnlyList<CardModel> options, int min, int max);
    bool TakeReward(RunSession r, Reward reward);
    /// <summary>Next purchase, or null to leave the shop.</summary>
    MerchantEntry? ChoosePurchase(RunSession r, IReadOnlyList<MerchantEntry> affordable);
}

public sealed record RunResult(bool Won, int Floor, int Act, int Hp, int MaxHp, int Combats, int CombatsWon, string? KilledBy, string? Error, double Ms, int Gold, int DeckSize);

/// <summary>
/// Plays a full run headless inside one game state: Neow, map navigation, combats (via the combat bot on a session
/// attached to the native combat), rewards, events, rest sites, shops, treasure, act transitions, victory.
/// </summary>
public sealed class RunSession
{
    public RunState Run { get; private set; }

    /// <summary>
    /// Map combats (Monster/Elite/Boss points) start from a pre-combat save through <see cref="CombatSession.FromRun"/>,
    /// so search bots can snapshot/restore. Combats that start elsewhere (unknown rooms, events) stay native and use
    /// <see cref="NativeCombat"/> (or the policy's bot if it doesn't need restores).
    /// </summary>
    public bool SnapshotCombats;
    public ICombatBot? NativeCombat;
    public Player Player => Run.Players[0];
    public IRunPolicy Policy { get; }
    public int Combats { get; private set; }
    public int CombatsWon { get; private set; }
    public string? LastEncounter { get; private set; }
    public List<string> Trace { get; } = [];
    public bool Verbose;

    readonly SimCardSelector _selector = new();
    AbstractRoom? _handledRoom;

    public static int MaxSteps = 5000;
    public static int TraceCap = 400;

    RunSession(RunState run, IRunPolicy policy) { Run = run; Policy = policy; }

    static RunSession? _live;
    IDisposable? _selectorScope;

    /// <summary>Release this run's hooks so the next run (in the same process) can start cleanly.</summary>
    public void Dispose()
    {
        _selector.Abandon();
        _selectorScope?.Dispose();
        _selectorScope = null;
        if (RewardsSet.testSelector == (Func<RewardsSet, Task>)HandleRewards) RewardsSet.testSelector = null;
        if (ReferenceEquals(_live, this)) _live = null;
    }

    bool _resumed;

    /// <summary>Called before each map move with a serialized checkpoint of the run (between rooms).</summary>
    public Action<RunSession, byte[]>? CheckpointSink;

    /// <summary>Checked between steps: true ends <see cref="Play"/> early (branch evaluation up to a horizon). Null = play to the end.</summary>
    public Func<RunSession, bool>? Halt;
    /// <summary>The caller already launched the run and loaded the current room (live game save, LoadIntoLatestMapCoord).</summary>
    public bool SkipLaunch;
    public bool Halted { get; private set; }

    /// <summary>Called right before walking into a boss room (deck snapshots for deck-power analysis).</summary>
    public Action<RunSession>? BossSink;

    /// <summary>One JSON line describing the current loadout (deck, relics, max HP) for <see cref="Bots.DeckPower"/>.</summary>
    public string LoadoutJson(string runId) => System.Text.Json.JsonSerializer.Serialize(LoadoutObject(runId));

    public object LoadoutObject(string runId) => (new
    {
        run = runId, character = Player.Character.Id.Entry, asc = Run.AscensionLevel, floor = Run.TotalFloor, act = Run.CurrentActIndex + 1,
        maxHp = Player.Creature.MaxHp,
        deck = Player.Deck.Cards.Select(c => new { id = c.Id.Entry, up = c.CurrentUpgradeLevel }).ToList(),
        relics = Player.Relics.Select(r => r.Id.Entry).ToList(),
        hp = Player.Creature.CurrentHp, gold = Player.Gold,
        // public encounter context: this act's boss(es) and elite pool, the next act's pools
        boss = Run.Act.BossEncounter?.Id.Entry, boss2 = Run.Act.SecondBossEncounter?.Id.Entry,
        elites = Run.Act.AllEliteEncounters.Select(e => e.Id.Entry).Distinct().ToList(),
        nextElites = Run.CurrentActIndex + 1 < Run.Acts.Count ? Run.Acts[Run.CurrentActIndex + 1].AllEliteEncounters.Select(e => e.Id.Entry).Distinct().ToList() : [],
        nextBosses = Run.CurrentActIndex + 1 < Run.Acts.Count ? Run.Acts[Run.CurrentActIndex + 1].AllBossEncounters.Select(e => e.Id.Entry).Distinct().ToList() : [],
    });

    static readonly System.Reflection.MethodInfo InitSavedRun =
        typeof(RunManager).GetMethod("InitializeSavedRun", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    /// <summary>
    /// Resume a run from a checkpoint written by <see cref="CheckpointSink"/>. With <paramref name="reseed"/>, every run RNG
    /// stream is re-randomized (exploration: a different future from the same position).
    /// </summary>
    public static async Task<RunSession> FromCheckpoint(byte[] checkpoint, IRunPolicy policy, ulong? reseed = null)
    {
        _live?.Dispose();
        CombatSession.ResetGlobals();
        GameShim.RunWon = false;
        var save = CombatSession.DeserializeRun(checkpoint);
        var run = RunState.FromSerializable(save);
        LocalContext.NetId = 1;
        GameShim.SkipNewRunInit = true;
        try { RunManager.Instance.SetUpTest(run, new NetSingleplayerGameService()); }
        finally { GameShim.SkipNewRunInit = false; }
        InitSavedRun.Invoke(RunManager.Instance, [save]);
        if (reseed is { } seed)
            foreach (var t in Enum.GetValues<MegaCrit.Sts2.Core.Entities.Rngs.RunRngType>())
                run.Rng.MockRng(t, unchecked(seed * 0x9E3779B97F4A7C15UL + (ulong)t * 0xD1B54A32D192ED03UL + 7));
        var rs = new RunSession(run, policy) { _resumed = true };
        rs._selectorScope = CardSelectCmd.UseSelector(rs._selector);
        _live = rs;
        rs._selector.RewardChooser = (o, a) => policy.ChooseCardReward(rs, o, a);
        RewardsSet.testSelector = rs.HandleRewards;
        await RunManager.Instance.GenerateMap();
        return rs;
    }

    public static RunSession Create(string character, int ascension, string seed, IRunPolicy policy)
    {
        _live?.Dispose();
        CombatSession.ResetGlobals();
        GameShim.RunWon = false;
        var player = Player.CreateForNewRun(ModelDb.AllCharacters.First(c => c.Id.Entry == character), UnlockState.all, 1uL);
        var run = RunState.CreateForTest(players: [player], ascensionLevel: ascension, seed: seed);
        LocalContext.NetId = 1;
        RunManager.Instance.SetUpTest(run, new NetSingleplayerGameService());
        RunManager.Instance.GenerateRooms();
        var rs = new RunSession(run, policy);
        rs._selectorScope = CardSelectCmd.UseSelector(rs._selector);
        _live = rs;
        rs._selector.RewardChooser = (o, a) => policy.ChooseCardReward(rs, o, a);
        RewardsSet.testSelector = rs.HandleRewards;
        return rs;
    }

    void Log(string s)
    {
        Trace.Add(s);
        if (Trace.Count > TraceCap) Trace.RemoveAt(0);
        if (Verbose) Console.WriteLine(s);
    }

    public async Task<RunResult> Play()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string? error = null;
        try
        {
            if (_resumed) { if (!SkipLaunch) RunManager.Instance.Launch(); }
            else
            {
                await RunManager.Instance.FinalizeStartingRelics();
                RunManager.Instance.Launch();
                await RunManager.Instance.EnterAct(0, doTransition: false);
            }
            for (int step = 0; step < MaxSteps; step++)
            {
                await Settle();
                if (IsOver()) break;
                if (Halt != null && Halt(this)) { Halted = true; break; }
                await Next();
            }
            if (!IsOver() && !Halted) error = "step limit";
        }
        catch (Exception e) { error = $"{e.GetType().Name}: {e.Message.Split('\n')[0]} @ {e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains("MegaCrit") || l.Contains("Sts2Sim"))?.Trim()}"; }
        finally { RewardsSet.testSelector = null; WriteFloorStats(Run); }
        bool won = GameShim.RunWon;
        return new RunResult(won && error == null, Run.TotalFloor, Run.CurrentActIndex + 1, Player.Creature.CurrentHp, Player.Creature.MaxHp,
            Combats, CombatsWon, Player.Creature.IsDead && !won ? LastEncounter : null, error, sw.Elapsed.TotalMilliseconds, Player.Gold, Player.Deck.Cards.Count);
    }

    /// <summary>
    /// What RunManager.UpdatePlayerStatsInMapPointHistory records (gold, HP, max HP at the end of a floor); the game
    /// skips it in test mode, which left these fields 0 in sim run histories.
    /// </summary>
    public static void WriteFloorStats(RunState run)
    {
        foreach (var p in run.Players)
            if (run.CurrentMapPointHistoryEntry?.GetEntry(p.NetId) is { } e)
            {
                e.CurrentGold = p.Gold;
                e.CurrentHp = p.Creature.CurrentHp;
                e.MaxHp = p.Creature.MaxHp;
            }
    }

    bool IsOver() => GameShim.RunWon || Player.Creature.IsDead || Run.IsGameOver;

    /// <summary>
    /// Let pending game work run, answering any out-of-combat card prompt it raises (an event, reward or shop task may be
    /// waiting on one). Never blocks on a game task directly, so prompts can't deadlock the run.
    /// </summary>
    async Task Settle()
    {
        var done = RunManager.Instance.ActionExecutor.FinishedExecutingActions();
        for (int i = 0; i < 64; i++) { AnswerPrompt(); await Task.Yield(); }
        await PumpUntil(done);
        for (int i = 0; i < 64; i++) { AnswerPrompt(); await Task.Yield(); }
    }

    bool AnswerPrompt()
    {
        if (_selector.Pending is not { } p || CombatManager.Instance.IsInProgress) return false;
        var pick = Policy.ChooseCards(this, p.Options, p.MinSelect, p.MaxSelect);
        Log($"  choose cards [{string.Join(",", pick.Select(i => p.Options[i].Id.Entry))}] of {p.Options.Count} (min {p.MinSelect} max {p.MaxSelect})");
        _selector.Answer([.. pick]);
        return true;
    }

    async Task Next()
    {
        // 1) a card prompt outside combat (smith, removal, transform, event effects ...)
        if (AnswerPrompt()) return;
        // 2) combat
        if (CombatManager.Instance.IsInProgress)
        {
            await PlayCombat();
            return;
        }
        var room = Run.CurrentRoom;
        if (room != null && !ReferenceEquals(room, _handledRoom))
        {
            switch (room)
            {
                case EventRoom:
                    if (await StepEvent()) return;
                    break;
                case RestSiteRoom:
                    await RestSite();
                    break;
                case MerchantRoom mr:
                    await Shop(mr);
                    break;
                case TreasureRoom:
                    // headless: the chest UI normally picks; single player gets the offered relic
                    RunManager.Instance.TreasureRoomRelicSynchronizer.PickRelicLocally(0);
                    await Settle();
                    Log($"F{Run.TotalFloor} treasure (relics {Player.Relics.Count}, gold {Player.Gold})");
                    break;
                case CombatRoom cr when cr.RoomType == RoomType.Boss:
                    _handledRoom = room;
                    await AfterBoss();
                    return;
            }
            _handledRoom = room;
            if (Run.CurrentRoomCount > 1) // e.g. a combat started from an event: resume the event
            {
                await RunManager.Instance.ProceedFromTerminalRewardsScreen();
                return;
            }
        }
        await MoveOnMap();
    }

    async Task PlayCombat()
    {
        Combats++;
        LastEncounter = (Run.CurrentRoom as CombatRoom)?.Encounter?.Id.Entry ?? Run.CurrentRoom?.GetType().Name;
        int hp0 = Player.Creature.CurrentHp;
        var s = await CombatSession.AttachNative(Run, _selector);
        var bot = NativeCombat ?? Policy.Combat;
        while (!s.IsOver) s = await bot.PlayTurn(s);
        if (Player.Creature.IsAlive) CombatsWon++;
        Log($"F{Run.TotalFloor} combat {LastEncounter}: {(Player.Creature.IsAlive ? "won" : "LOST")} hp {hp0}->{Player.Creature.CurrentHp}/{Player.Creature.MaxHp}");
        // Headless there is no combat UI, which is what offers the rewards after the victory animation (NCombatUi.OnCombatWon).
        if (Player.Creature.IsAlive && Run.CurrentRoom is CombatRoom cr && cr.Encounter.ShouldGiveRewards)
        {
            await Settle();
            await cr.OfferRoomEndRewards();
            await Settle();
        }
    }

    AbstractRoom? _eventRoom;
    int _eventChoices;

    static readonly System.Reflection.MethodInfo UpdateStats =
        typeof(RunManager).GetMethod("UpdatePlayerStatsInMapPointHistory", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    static readonly System.Reflection.MethodInfo ExitRooms =
        typeof(RunManager).GetMethod("ExitCurrentRooms", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    /// <summary>
    /// Enter a combat map point like RunManager.EnterMapPointInternal does (visit, stats, act floor, exit rooms, pull the
    /// act's next encounter), but start the fight from a serialized pre-combat run so the combat is restorable.
    /// </summary>
    async Task EnterCombatPoint(MapPoint next)
    {
        var rm = RunManager.Instance;
        Run.AddVisitedMapCoord(next.coord);
        if (Run.MapPointHistory.Count > 0) WriteFloorStats(Run);
        Run.ActFloor = next.coord.row + 1;
        await (Task)ExitRooms.Invoke(rm, null)!;
        var roomType = next.PointType switch { MapPointType.Elite => RoomType.Elite, MapPointType.Boss => RoomType.Boss, _ => RoomType.Monster };
        var encounter = Run.Act.PullNextEncounter(roomType);
        var bytes = CombatSession.SerializeRun(rm.ToSave(null));

        // the combat session installs its own card selector; hand ours back afterwards
        _selectorScope?.Dispose();
        _selectorScope = null;
        Combats++;
        LastEncounter = encounter.Id.Entry;
        int hp0 = Player.Creature.CurrentHp;
        var s = await CombatSession.FromRun(bytes, encounter.Id.Entry);
        Run = s.Run;
        while (!s.IsOver) s = await Policy.Combat.PlayTurn(s);
        if (!ReferenceEquals(CombatSession.Live, s)) throw new InvalidOperationException("combat bot returned a superseded session");
        Run = s.Run;
        _selectorScope = CardSelectCmd.UseSelector(_selector);
        await rm.GenerateMap();
        if (Player.Creature.IsAlive) CombatsWon++;
        Log($"F{Run.TotalFloor} combat {LastEncounter}: {(Player.Creature.IsAlive ? "won" : "LOST")} hp {hp0}->{Player.Creature.CurrentHp}/{Player.Creature.MaxHp} (snapshot)");
        if (Player.Creature.IsAlive && Run.CurrentRoom is CombatRoom cr && cr.Encounter.ShouldGiveRewards)
        {
            await Settle();
            await cr.OfferRoomEndRewards();
            await Settle();
        }
    }

    async Task<bool> StepEvent()
    {
        var ev = RunManager.Instance.EventSynchronizer.GetLocalEvent();
        if (ev == null || ev.IsFinished) return false;
        if (!ReferenceEquals(_eventRoom, Run.CurrentRoom)) { _eventRoom = Run.CurrentRoom; _eventChoices = 0; }
        var options = ev.CurrentOptions;
        var open = options.Where(o => !o.IsLocked).ToList();
        if (open.Count == 0) return false;
        // guard against events that loop (repeatable options) or need custom UI (e.g. Crystal Sphere's mini-game)
        if (++_eventChoices > 20) { Log($"F{Run.TotalFloor} event {ev.Id.Entry}: giving up after 20 choices"); return false; }
        int k = _eventChoices > 12 && open.FindIndex(o => o.IsProceed) is int pk && pk >= 0 ? pk : Policy.ChooseEventOption(this, ev, open);
        int index = options.ToList().IndexOf(open[k]);
        Log($"F{Run.TotalFloor} event {ev.Id.Entry}: option {open[k].TextKey}{(open[k].IsProceed ? " (proceed)" : "")}");
        RunManager.Instance.EventSynchronizer.ChooseLocalOption(index);
        await Settle();
        await PumpUntil(RunManager.Instance.EventSynchronizer.AwaitPendingOptionTasks());
        if (open[k].IsProceed) return false;
        return !ev.IsFinished || CombatManager.Instance.IsInProgress || _selector.Pending != null;
    }

    async Task RestSite()
    {
        var opts = RunManager.Instance.RestSiteSynchronizer.GetLocalOptions().Where(o => o.IsEnabled).ToList();
        if (opts.Count == 0) return;
        int k = Policy.ChooseRestOption(this, opts);
        var all = RunManager.Instance.RestSiteSynchronizer.GetLocalOptions().ToList();
        Log($"F{Run.TotalFloor} rest: {opts[k].OptionId} (hp {Player.Creature.CurrentHp}/{Player.Creature.MaxHp})");
        var t = RunManager.Instance.RestSiteSynchronizer.ChooseLocalOption(all.IndexOf(opts[k]));
        await PumpUntil(t);
    }

    async Task Shop(MerchantRoom mr)
    {
        var inv = mr.GetLocalInventory();
        for (int guard = 0; guard < 20; guard++)
        {
            var entries = new List<MerchantEntry>();
            entries.AddRange(inv.CardEntries.Where(e => e.IsStocked && e.EnoughGold));
            entries.AddRange(inv.RelicEntries.Where(e => e.IsStocked && e.EnoughGold));
            entries.AddRange(inv.PotionEntries.Where(e => e.IsStocked && e.EnoughGold));
            if (inv.CardRemovalEntry is { IsStocked: true, EnoughGold: true } rem) entries.Add(rem);
            var pick = Policy.ChoosePurchase(this, entries);
            if (pick == null) break;
            Log($"F{Run.TotalFloor} shop: buy {Describe(pick)} for {pick.Cost} (gold {Player.Gold})");
            var t = pick.OnTryPurchaseWrapper(inv);
            await PumpUntil(t);
        }
    }

    /// <summary>Drive the loop while answering card prompts until <paramref name="t"/> completes.</summary>
    async Task PumpUntil(Task t)
    {
        for (int i = 0; !t.IsCompleted; i++)
        {
            if (i > 200000) throw new SimStuckException($"run stuck waiting (room {Run.CurrentRoom?.GetType().Name}, combat {CombatManager.Instance.IsInProgress})");
            AnswerPrompt();
            await Task.Yield();
        }
        await t;
    }

    static string Describe(MerchantEntry e) => e switch
    {
        MerchantCardEntry c => "card " + c.CreationResult?.Card?.Id.Entry,
        MerchantRelicEntry r => "relic " + r.Model?.Id.Entry,
        MerchantPotionEntry p => "potion " + p.Model?.Id.Entry,
        MerchantCardRemovalEntry => "card removal",
        _ => e.GetType().Name,
    };

    async Task AfterBoss()
    {
        Log($"F{Run.TotalFloor} boss defeated (act {Run.CurrentActIndex + 1})");
        bool secondBoss = Run.Map.SecondBossMapPoint != null && Run.CurrentMapCoord == Run.Map.BossMapPoint.coord;
        if (secondBoss) { await MoveOnMap(); return; }
        RunManager.Instance.ActChangeSynchronizer.SetLocalPlayerReady();
        await Settle();
    }

    async Task MoveOnMap()
    {
        await Settle(); // e.g. The Architect's PROCEED wins the run asynchronously
        WriteFloorStats(Run); // the floor being left (the game's own update is a no-op in test mode)
        if (IsOver()) return;
        var cur = Run.CurrentMapPoint;
        IReadOnlyList<MapPoint> options = cur == null ? [Run.Map.StartingMapPoint] : cur.Children.OrderBy(c => c.coord.col).ToList();
        if (options.Count == 0) throw new InvalidOperationException($"no map options at {cur?.coord} (room {Run.CurrentRoom?.GetType().Name})");
        if (CheckpointSink != null) CheckpointSink(this, CombatSession.SerializeRun(RunManager.Instance.ToSave(null)));
        var next = Policy.ChooseMapPoint(this, options);
        Log($"F{Run.TotalFloor + 1} -> {next.PointType} {next.coord}");
        if (next.PointType == MapPointType.Boss) BossSink?.Invoke(this);
        if (SnapshotCombats && next.PointType is MapPointType.Monster or MapPointType.Elite or MapPointType.Boss)
            await EnterCombatPoint(next);
        else
            await RunManager.Instance.EnterMapCoord(next.coord);
    }

    /// <summary>TestMode reward hook: take the rewards the policy wants, then close the set.</summary>
    async Task HandleRewards(RewardsSet set)
    {
        set.ThrowInTestIfRewardsNotTaken = false;
        Log($"  rewards: {string.Join(", ", set.Rewards.Select(r => r.GetType().Name))}");
        foreach (var reward in set.Rewards.ToList())
        {
            if (!Policy.TakeReward(this, reward)) continue;
            bool ok = await RunManager.Instance.RewardsSetSynchronizer.SelectLocalReward(reward);
            Log($"    took {reward.GetType().Name}: {ok} (gold {Player.Gold}, deck {Player.Deck.Cards.Count})");
        }
        if (!RunManager.Instance.RewardsSetSynchronizer.IsRewardsSetCompleted(set))
            RunManager.Instance.RewardsSetSynchronizer.SkipLocalRewardsSet();
    }
}
