using System.Collections.Immutable;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Rngs;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2Sim;

// ---------------------------------------------------------------- actions

/// <summary>An agent decision. Serializable by value; a combat is fully determined by its base + action list.</summary>
public abstract record SimAction;
/// <summary>Play the card at <paramref name="HandIndex"/>; <paramref name="TargetId"/> is a Creature.CombatId (null = untargeted).</summary>
public sealed record PlayCard(int HandIndex, uint? TargetId) : SimAction;
public sealed record EndTurn : SimAction;
public sealed record UsePotion(int Slot, uint? TargetId) : SimAction;
/// <summary>Answer a pending card-selection prompt with option indices.</summary>
public sealed record Choose(ImmutableArray<int> Indices) : SimAction
{
    public override string ToString() => $"Choose([{string.Join(",", Indices)}])";
    // value equality on contents (ImmutableArray compares by reference)
    public bool Equals(Choose? other) => other is not null && Indices.AsSpan().SequenceEqual(other.Indices.AsSpan());
    public override int GetHashCode() { var h = new HashCode(); foreach (var i in Indices) h.Add(i); return h.ToHashCode(); }
}

/// <summary>
/// Determinization: re-randomize hidden information (draw pile order and all combat RNG streams: shuffles, generated
/// cards, monster AI, random targets, ...) from <paramref name="Seed"/>. Used before look-ahead so search cannot exploit
/// the real future. Recorded like any action, so snapshots containing it restore exactly.
/// </summary>
public sealed record Reseed(ulong Seed) : SimAction;

public enum DecisionKind { Play, CardSelect, CombatOver }

/// <summary>A pending card-selection prompt raised by a card/power effect.</summary>
public sealed record CardSelectPrompt(IReadOnlyList<CardModel> Options, int MinSelect, int MaxSelect);

// ---------------------------------------------------------------- setup / snapshot

/// <summary>Builds a fresh test run. For real-game states use <see cref="CombatSession.FromRun"/> with a save instead.</summary>
public sealed record CombatSetup(
    string Seed,
    string Character = "IRONCLAD",
    int Ascension = 10,
    string? Encounter = null,
    ImmutableArray<string> ExtraCards = default,
    ImmutableArray<string> Potions = default);

/// <summary>Immutable combat snapshot: pre-combat run save + encounter + actions taken since combat start.</summary>
public sealed record CombatSnapshot(byte[] BaseRun, string EncounterId, ImmutableList<SimAction> Actions)
{
    public CombatSnapshot With(SimAction a) => this with { Actions = Actions.Add(a) };
}

// ---------------------------------------------------------------- session

/// <summary>
/// Step-able combat on top of the real game logic. Only one live session per process (the game uses singletons);
/// <see cref="Restore"/> rebuilds global state from a snapshot by replaying actions (deterministic).
/// All methods must run on the <see cref="HeadlessLoop"/> thread.
/// </summary>
public sealed class CombatSession
{
    public CombatSnapshot Snapshot { get; private set; }
    public DecisionKind Decision { get; private set; }
    public CardSelectPrompt? PendingSelect => _selector.Pending;
    public Player Player { get; }
    public RunState Run { get; }
    public CombatState? State => CombatManager.Instance.DebugOnlyGetState();
    public bool IsOver => Decision == DecisionKind.CombatOver;
    public bool Won => IsOver && Player.Creature.IsAlive;
    public int StepCount => Snapshot.Actions.Count;
    public RoomType RoomType { get; private set; }

    /// <summary>Safety limits so a broken policy or game state can't hang a worker.</summary>
    public static int MaxTurns = 80, MaxSpins = 200_000, MaxActionsPerTurn = 200;

    readonly SimCardSelector _selector;
    readonly IDisposable? _selectorScope;
    bool _native;
    /// <summary>True for sessions attached to a combat inside a full run (see RunSession): no snapshot/restore.</summary>
    public bool IsNative => _native;
    int _actionsThisTurn, _turnOfLastAction = -1;

    static readonly PacketWriter Writer = new();
    static readonly System.Reflection.MethodInfo InitializeSavedRun =
        typeof(RunManager).GetMethod("InitializeSavedRun", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    CombatSession(CombatSnapshot snapshot, RunState run, SimCardSelector selector, IDisposable? scope)
    {
        Snapshot = snapshot;
        Run = run;
        Player = run.Players[0];
        _selector = selector;
        _selectorScope = scope;
    }

    // ---------- construction

    /// <summary>Create a test run from <paramref name="setup"/>, then start the combat (same code path as Restore).</summary>
    public static Task<CombatSession> Start(CombatSetup setup)
    {
        ResetGlobals();
        var character = ModelDb.AllCharacters.First(c => c.Id.Entry == setup.Character);
        var player = Player.CreateForNewRun(character, UnlockState.all, 1uL);
        var run = RunState.CreateForTest(players: [player], ascensionLevel: setup.Ascension, seed: setup.Seed);
        if (!setup.ExtraCards.IsDefaultOrEmpty)
            foreach (var id in setup.ExtraCards)
                player.Deck.AddInternal(run.CreateCard(ModelDb.AllCards.First(c => c.Id.Entry == id), player));
        LocalContext.NetId = 1;
        RunManager.Instance.SetUpTest(run, new NetSingleplayerGameService()); // applies ascension effects (e.g. fewer potion slots)
        if (!setup.Potions.IsDefaultOrEmpty)
            foreach (var id in setup.Potions)
                if (player.HasOpenPotionSlots)
                    player.AddPotionInternal(ModelDb.AllPotions.First(p => p.Id.Entry == id).ToMutable());
        RunManager.Instance.GenerateRooms();
        string encounter = setup.Encounter ?? run.Act.PullNextEncounter(RoomType.Monster).Id.Entry;
        return FromRun(SerializeRun(RunManager.Instance.ToSave(null)), encounter);
    }

    /// <summary>
    /// Start a combat with an explicit player loadout (e.g. reconstructed from run history). A fresh test run supplies
    /// the run-level state (seeded RNG, acts, grab bags); the player's deck/relics/potions/HP are replaced in its save.
    /// </summary>
    public static Task<CombatSession> StartWithLoadout(string character, int ascension, string seed, string encounter, Loadout loadout)
    {
        ResetGlobals();
        var player = Player.CreateForNewRun(ModelDb.AllCharacters.First(c => c.Id.Entry == character), UnlockState.all, 1uL);
        var run = RunState.CreateForTest(players: [player], ascensionLevel: ascension, seed: seed);
        LocalContext.NetId = 1;
        RunManager.Instance.SetUpTest(run, new NetSingleplayerGameService());
        RunManager.Instance.GenerateRooms();
        var save = RunManager.Instance.ToSave(null);
        var sp = save.Players[0];
        sp.Deck = [.. loadout.Deck];
        sp.Relics = [.. loadout.Relics];
        sp.Potions = [.. loadout.Potions];
        sp.MaxPotionSlotCount = loadout.MaxPotionSlots;
        sp.MaxHp = loadout.MaxHp;
        sp.CurrentHp = loadout.CurrentHp;
        return FromRun(SerializeRun(save), encounter);
    }

    /// <summary>Start a combat against <paramref name="encounterId"/> from a serialized pre-combat run.</summary>
    public static async Task<CombatSession> FromRun(byte[] baseRun, string encounterId)
    {
        long t0 = SimProfile.Now;
        ResetGlobals();
        SimProfile.Since("restore.cleanup", ref t0);
        var save = DeserializeCached(baseRun);
        SimProfile.Since("restore.deserialize", ref t0);
        var run = RunState.FromSerializable(save);
        SimProfile.Since("restore.runFromSave", ref t0);
        LocalContext.NetId = 1;
        GameShim.SkipNewRunInit = true;
        try { RunManager.Instance.SetUpTest(run, new NetSingleplayerGameService()); }
        finally { GameShim.SkipNewRunInit = false; }
        InitializeSavedRun.Invoke(RunManager.Instance, [save]);
        SimProfile.Since("restore.setUpRun", ref t0);
        var selector = new SimCardSelector();
        var scope = CardSelectCmd.UseSelector(selector);
        var session = new CombatSession(new CombatSnapshot(baseRun, encounterId, []), run, selector, scope);
        Live = session;
        var encounter = (ModelDb.AllEncounters.FirstOrDefault(e => e.Id.Entry == encounterId)
                         ?? ModelDb.All.OfType<EncounterModel>().First(e => e.Id.Entry == encounterId)).ToMutable();
        session.RoomType = encounter.RoomType;
        await RunManager.Instance.EnterRoomDebug(encounter.RoomType, model: encounter, showTransition: false);
        SimProfile.Since("restore.enterRoom", ref t0);
        await session.AdvanceToDecision();
        SimProfile.Since("restore.combatStart", ref t0);
        return session;
    }

    /// <summary>Attach to a combat that the running game started natively (full-run simulation). The run owns the selector.</summary>
    internal static async Task<CombatSession> AttachNative(RunState run, SimCardSelector selector)
    {
        var s = new CombatSession(new CombatSnapshot([], "native", []), run, selector, null) { _native = true };
        s.RoomType = run.CurrentRoom?.RoomType ?? RoomType.Monster;
        Live = s;
        await s.AdvanceToDecision();
        return s;
    }

    /// <summary>Rebuild the exact state of <paramref name="snapshot"/> (resets the process' game state).</summary>
    public static async Task<CombatSession> Restore(CombatSnapshot snapshot)
    {
        if (snapshot.EncounterId == "native") throw new InvalidOperationException("Native (full-run) combats cannot be restored.");
        // Shortcut: the live session is an un-poisoned prefix of the target -> just step the remaining actions.
        if (!DisableRestoreShortcuts && Live is { } live && !live._poisoned && !live.IsOver
            && ReferenceEquals(live.Snapshot.BaseRun, snapshot.BaseRun) && live.Snapshot.EncounterId == snapshot.EncounterId
            && live.Snapshot.Actions.Count <= snapshot.Actions.Count && IsPrefix(live.Snapshot.Actions, snapshot.Actions))
        {
            long tp = SimProfile.Now;
            for (int i = live.Snapshot.Actions.Count; i < snapshot.Actions.Count; i++) await live.Step(snapshot.Actions[i]);
            live.Snapshot = snapshot;
            SimProfile.Since("restore.prefixExtend", ref tp);
            return live;
        }
        var s = await FromRun(snapshot.BaseRun, snapshot.EncounterId);
        long t0 = SimProfile.Now;
        foreach (var a in snapshot.Actions) await s.Step(a);
        SimProfile.Since("restore.replayActions", ref t0);
        s.Snapshot = snapshot; // value-equal; keep the caller's instance so reference checks work
        return s;
    }

    static bool IsPrefix(ImmutableList<SimAction> prefix, ImmutableList<SimAction> full)
    {
        if (ReferenceEquals(prefix, full)) return true;
        for (int i = 0; i < prefix.Count; i++) if (!Equals(prefix[i], full[i])) return false;
        return true;
    }

    /// <summary>Set if a step threw midway: the game state may no longer match <see cref="Snapshot"/>.</summary>
    bool _poisoned;

    /// <summary>The single live session (game state is global); replaced whenever a new one starts.</summary>
    public static CombatSession? Live { get; private set; }

    internal static void ResetGlobals()
    {
        Live?.Cleanup();
        Live = null;
        RunManager.Instance.CleanUp();
        CardSelectCmd.Reset();
    }

    // ---------- stepping

    public async Task Step(SimAction action)
    {
        long t0 = SimProfile.Now;
        long items0 = HeadlessLoop.Current?.Executed ?? 0;
        try { await StepCore(action); }
        catch { _poisoned = true; throw; }
        finally
        {
            SimProfile.Add("step." + action.GetType().Name, SimProfile.Now - t0);
            SimProfile.AddCount("loopItems." + action.GetType().Name, (HeadlessLoop.Current?.Executed ?? 0) - items0);
        }
    }

    async Task StepCore(SimAction action)
    {
        if (Live != this) throw new InvalidOperationException("This session was superseded by a newer one (game state is global).");
        if (IsOver) throw new InvalidOperationException("Combat is over.");
        switch (action)
        {
            case Choose ch:
                if (Decision != DecisionKind.CardSelect) throw new InvalidOperationException($"{ch} but decision is {Decision}");
                _selector.Answer(ch.Indices);
                break;
            case PlayCard pc:
            {
                RequirePlay(action);
                var hand = Player.PlayerCombatState!.Hand.Cards;
                if (pc.HandIndex < 0 || pc.HandIndex >= hand.Count) throw new ArgumentOutOfRangeException(nameof(action), $"{pc}: hand has {hand.Count}");
                var card = hand[pc.HandIndex];
                if (!card.CanPlay()) throw new InvalidOperationException($"{pc}: {card.Id.Entry} not playable");
                if (!card.TryManualPlay(FindTarget(pc.TargetId))) throw new InvalidOperationException($"{pc}: {card.Id.Entry} rejected target");
                break;
            }
            case UsePotion up:
            {
                RequirePlay(action);
                var potion = Player.PotionSlots.ElementAtOrDefault(up.Slot) ?? throw new InvalidOperationException($"{up}: empty slot");
                if (!CanUseNow(potion)) throw new InvalidOperationException($"{up}: {potion.Id.Entry} not usable");
                var target = FindTarget(up.TargetId);
                if (!potion.IsValidTarget(target)) throw new InvalidOperationException($"{up}: invalid target");
                potion.EnqueueManualUse(target);
                break;
            }
            case Reseed rs:
                if (Decision != DecisionKind.Play) throw new InvalidOperationException($"{rs} but decision is {Decision}");
                ApplyReseed(rs.Seed);
                break;
            case EndTurn:
                RequirePlay(action);
                RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(Player, Player.PlayerCombatState!.TurnNumber));
                break;
            default:
                throw new NotSupportedException(action.ToString());
        }
        Snapshot = Snapshot.With(action);
        await AdvanceToDecision();
    }

    void RequirePlay(SimAction a)
    {
        if (Decision != DecisionKind.Play) throw new InvalidOperationException($"{a} but decision is {Decision}");
        int turn = Player.PlayerCombatState!.TurnNumber;
        if (turn != _turnOfLastAction) { _turnOfLastAction = turn; _actionsThisTurn = 0; }
        if (++_actionsThisTurn > MaxActionsPerTurn)
            throw new SimStuckException($"more than {MaxActionsPerTurn} actions in turn {turn}: {Describe()} last=[{string.Join("; ", Snapshot.Actions.TakeLast(6))}]");
    }

    static readonly RunRngType[] CombatRngs =
    [
        RunRngType.Shuffle, RunRngType.CombatCardGeneration, RunRngType.CombatPotionGeneration, RunRngType.CombatCardSelection,
        RunRngType.CombatEnergyCosts, RunRngType.CombatTargets, RunRngType.MonsterAi, RunRngType.Niche, RunRngType.CombatOrbs,
    ];
    static readonly System.Reflection.FieldInfo PileCards =
        typeof(CardPile).GetField("_cards", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    void ApplyReseed(ulong seed)
    {
        foreach (var t in CombatRngs)
            Run.Rng.MockRng(t, unchecked(seed * 0x9E3779B97F4A7C15UL + (ulong)t * 0xBF58476D1CE4E5B9UL + 1));
        // Draw-pile order is hidden. (Approximation: cards placed at a known position by effects are also shuffled.)
        var draw = (List<CardModel>)PileCards.GetValue(Player.PlayerCombatState!.DrawPile)!;
        Run.Rng.Shuffle.Shuffle(draw);
    }

    Creature? FindTarget(uint? id) =>
        id is null ? null : State!.Creatures.FirstOrDefault(c => c.CombatId == id) ?? throw new ArgumentException($"no creature with CombatId {id}");

    static bool CanUseNow(PotionModel p) =>
        !p.IsQueued && p.Usage is PotionUsage.CombatOnly or PotionUsage.AnyTime && p.PassesCustomUsabilityCheck;

    /// <summary>Run the game until the agent must decide (play phase or card prompt) or the combat ends.</summary>
    async Task AdvanceToDecision()
    {
        var cm = CombatManager.Instance;
        var exec = RunManager.Instance.ActionExecutor;
        for (int spins = 0; ; spins++)
        {
            if (_selector.Pending != null) { Decision = DecisionKind.CardSelect; return; }
            if (!cm.IsInProgress && !cm.IsStarting) { Decision = DecisionKind.CombatOver; Cleanup(); return; }
            var cs = cm.DebugOnlyGetState();
            // Play phase proper: turn-start hooks finished (Phase=Play) and the action queue accepts player actions.
            if (cs != null && !cm.IsOverOrEnding && !cm.IsStarting && !cm.PlayerActionsDisabled && cs.CurrentSide == CombatSide.Player
                && !cm.EndingPlayerTurnPhaseOne && !cm.EndingPlayerTurnPhaseTwo && !exec.IsRunning
                && Player.PlayerCombatState?.Phase == PlayerTurnPhase.Play
                && RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase)
            {
                if (Player.PlayerCombatState!.TurnNumber > MaxTurns) throw new SimStuckException($"turn limit {MaxTurns}");
                Decision = DecisionKind.Play;
                return;
            }
            SimProfile.AddCount("advance.spins", 1);
            if (spins > MaxSpins) throw new SimStuckException($"no decision after {MaxSpins} loop turns: {Describe()} | {Internals()}");
            await Task.Yield();
        }
    }

    bool _cleanedUp;
    void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        if (_native) return; // the run session owns the selector
        // An abandoned session may have the game awaiting a card selection; cancel it so that combat's turn loop
        // ends (the next combat's turn loop waits for the previous one to finish).
        _selector.Abandon();
        _selectorScope?.Dispose();
    }

    // ---------- legal actions

    public IReadOnlyList<SimAction> LegalActions()
    {
        long t0 = SimProfile.Now;
        try { return LegalActionsCore(); }
        finally { SimProfile.Add("legalActions", SimProfile.Now - t0); }
    }

    IReadOnlyList<SimAction> LegalActionsCore()
    {
        var list = new List<SimAction>();
        if (Decision == DecisionKind.CardSelect)
        {
            var p = _selector.Pending!;
            // enumerate subsets of size [min, max] (capped for large prompts)
            foreach (var subset in Subsets(p.Options.Count, p.MinSelect, Math.Min(p.MaxSelect, p.Options.Count), cap: 64))
                list.Add(new Choose([.. subset]));
            return list;
        }
        if (Decision != DecisionKind.Play) return list;

        var creatures = State!.Creatures.Where(c => c.IsAlive).ToList();
        var hand = Player.PlayerCombatState!.Hand.Cards;
        for (int i = 0; i < hand.Count; i++)
        {
            var card = hand[i];
            if (!card.CanPlay()) continue;
            if (card.CanPlayTargeting(null)) list.Add(new PlayCard(i, null));
            else foreach (var c in creatures) if (card.CanPlayTargeting(c)) list.Add(new PlayCard(i, c.CombatId));
        }
        for (int s = 0; s < Player.PotionSlots.Count; s++)
        {
            var potion = Player.PotionSlots[s];
            if (potion == null || !CanUseNow(potion)) continue;
            if (potion.IsValidTarget(null)) list.Add(new UsePotion(s, null));
            foreach (var c in creatures) if (potion.IsValidTarget(c)) list.Add(new UsePotion(s, c.CombatId));
        }
        list.Add(new EndTurn());
        return list;
    }

    static IEnumerable<int[]> Subsets(int n, int min, int max, int cap)
    {
        int produced = 0;
        for (int k = Math.Max(0, min); k <= max; k++)
        {
            var idx = Enumerable.Range(0, k).ToArray();
            while (true)
            {
                yield return (int[])idx.Clone();
                if (++produced >= cap) yield break;
                int i = k - 1;
                while (i >= 0 && idx[i] == n - k + i) i--;
                if (i < 0) break;
                idx[i]++;
                for (int j = i + 1; j < k; j++) idx[j] = idx[j - 1] + 1;
            }
        }
    }

    // ---------- inspection

    /// <summary>Game's own full-state checksum (same one multiplayer uses to detect desyncs).</summary>
    public uint Checksum()
    {
        long t0 = SimProfile.Now;
        var c = RunManager.Instance.ChecksumTracker.GenerateChecksum(NetFullCombatState.FromRun(Run, null));
        SimProfile.Add("checksum", SimProfile.Now - t0);
        return c;
    }

    /// <summary>Engine-level state for diagnosing stalls.</summary>
    public string Internals()
    {
        var cm = CombatManager.Instance;
        var rm = RunManager.Instance;
        var cur = rm.ActionExecutor.CurrentlyRunningAction;
        return $"side={State?.CurrentSide} phase={Player.PlayerCombatState?.Phase} sync={rm.ActionQueueSynchronizer.CombatState} " +
               $"disabled={cm.PlayerActionsDisabled} starting={cm.IsStarting} ending={cm.IsOverOrEnding} endP1={cm.EndingPlayerTurnPhaseOne} endP2={cm.EndingPlayerTurnPhaseTwo} " +
               $"exec(running={rm.ActionExecutor.IsRunning} paused={rm.ActionExecutor.IsPaused} current={cur}:{cur?.State}) " +
               $"selector(ours={ReferenceEquals(CardSelectCmd.Selector, _selector)} pending={_selector.Pending != null}) live={ReferenceEquals(Live, this)} " +
               $"recentGameExceptions=[{string.Join(" || ", SimHost.RecentGameExceptions)}]";
    }

    /// <summary>
    /// Cheap fingerprint of the decision-relevant visible state (for search transposition detection; much cheaper than
    /// <see cref="Checksum"/>). Collisions only cost search quality, never simulation correctness.
    /// </summary>
    public int StateKey()
    {
        var h = new HashCode();
        h.Add(Decision);
        var pcs = Player.PlayerCombatState;
        if (pcs != null)
        {
            h.Add(pcs.TurnNumber); h.Add(pcs.Energy); h.Add(pcs.Stars);
            foreach (var c in pcs.Hand.Cards) { h.Add(c.Id.Entry); h.Add(c.CurrentUpgradeLevel); }
            h.Add(pcs.DrawPile.Cards.Count); h.Add(pcs.DiscardPile.Cards.Count); h.Add(pcs.ExhaustPile.Cards.Count);
        }
        foreach (var p in Player.PotionSlots) h.Add(p?.Id.Entry);
        if (State is { } cs)
            foreach (var c in cs.Creatures)
            {
                h.Add(c.CombatId); h.Add(c.CurrentHp); h.Add(c.Block);
                foreach (var pw in c.Powers) { h.Add(pw.Id.Entry); h.Add(pw.Amount); }
            }
        if (_selector.Pending is { } sel) { h.Add(sel.Options.Count); h.Add(sel.MinSelect); h.Add(sel.MaxSelect); }
        return h.ToHashCode();
    }

    public string Describe()
    {
        var cs = State;
        var pcs = Player.PlayerCombatState;
        return $"{Decision} turn={pcs?.TurnNumber} hp={Player.Creature.CurrentHp}/{Player.Creature.MaxHp} blk={Player.Creature.Block} e={pcs?.Energy} " +
               $"hand=[{string.Join(",", pcs?.Hand.Cards.Select(c => c.Id.Entry) ?? [])}] " +
               $"enemies=[{string.Join(",", cs?.Enemies.Where(e => e.IsAlive).Select(e => $"{e.Monster?.Id.Entry}#{e.CombatId}:{e.CurrentHp}+{e.Block}") ?? [])}]";
    }

    // ---------- serialization

    public static byte[] SerializeRun(SerializableRun run)
    {
        lock (Writer)
        {
            Writer.Reset();
            Writer.Write(run);
            Writer.ZeroByteRemainder();
            return Writer.Buffer.AsSpan(0, Writer.BytePosition).ToArray();
        }
    }

    static byte[]? _cachedBytes;
    static SerializableRun? _cachedRun;

    /// <summary>RunState.FromSerializable only reads the save, so the parsed object can be reused for the same base.</summary>
    static SerializableRun DeserializeCached(byte[] bytes)
    {
        if (!ReferenceEquals(bytes, _cachedBytes) || _cachedRun == null || DisableRestoreShortcuts)
        {
            _cachedRun = DeserializeRun(bytes);
            _cachedBytes = bytes;
        }
        return _cachedRun;
    }

    /// <summary>Turn off restore caches/shortcuts (for A/B fidelity checks).</summary>
    public static bool DisableRestoreShortcuts = Environment.GetEnvironmentVariable("STS2SIM_NO_RESTORE_SHORTCUTS") == "1";

    public static SerializableRun DeserializeRun(byte[] bytes)
    {
        var reader = new PacketReader();
        reader.Reset(bytes);
        return reader.Read<SerializableRun>();
    }
}

public sealed class SimStuckException(string message) : Exception(message);

/// <summary>Card-selection prompts become agent decisions: the game awaits a task we complete on <see cref="Answer"/>.</summary>
sealed class SimCardSelector : ICardSelector
{
    TaskCompletionSource<IEnumerable<CardModel>>? _tcs;
    public CardSelectPrompt? Pending { get; private set; }

    public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
    {
        if (Pending != null) throw new InvalidOperationException("Nested card selection prompts.");
        Pending = new CardSelectPrompt(options.ToList(), minSelect, maxSelect);
        _tcs = new TaskCompletionSource<IEnumerable<CardModel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _tcs.Task;
    }

    public void Answer(ImmutableArray<int> indices)
    {
        var p = Pending ?? throw new InvalidOperationException("No pending selection.");
        if (indices.Length < p.MinSelect || indices.Length > p.MaxSelect || indices.Any(i => i < 0 || i >= p.Options.Count) || indices.Distinct().Count() != indices.Length)
            throw new ArgumentException($"Invalid selection [{string.Join(",", indices)}] for {p.Options.Count} options, min {p.MinSelect} max {p.MaxSelect}");
        var tcs = _tcs!;
        Pending = null;
        _tcs = null;
        tcs.SetResult(indices.Select(i => p.Options[i]).ToList());
    }

    public void Abandon()
    {
        var tcs = _tcs;
        Pending = null;
        _tcs = null;
        tcs?.TrySetCanceled();
    }

    /// <summary>Synchronous decision hook for card rewards (the game asks synchronously). Default: take nothing.</summary>
    public Func<IReadOnlyList<CardCreationResult>, IReadOnlyList<CardRewardAlternative>, CardRewardSelection>? RewardChooser;

    public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives) =>
        RewardChooser?.Invoke(options, alternatives) ?? default;
}
