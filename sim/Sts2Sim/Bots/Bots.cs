using System.Diagnostics;

namespace Sts2Sim.Bots;

/// <summary>A combat policy. Bots may restore other states while thinking (game state is global), so they return
/// the live session to continue with.</summary>
public interface ICombatBot
{
    string Name { get; }
    /// <summary>Play from the current decision through the end of the player's turn (or the end of combat).</summary>
    Task<CombatSession> PlayTurn(CombatSession s);
}

public static class BotRunner
{
    public sealed record Result(bool Won, int Hp, int MaxHp, int HpLost, int Turns, int Actions, double Ms, string? Error, double EnemyLeft = 0);

    /// <summary>Fraction of the enemies' total max HP still standing (0 when won).</summary>
    public static double EnemyLeft(CombatSession s)
    {
        var es = s.State?.Enemies;
        if (es == null || es.Count == 0) return 0;
        double max = es.Sum(e => Math.Max(1, e.MaxHp));
        return es.Where(e => e.IsAlive).Sum(e => e.CurrentHp) / max;
    }

    // a combat must end: the game itself has no turn limit, so a fight neither side can finish (or a bot that stops making
    // progress) would otherwise spin forever. COMBAT_MAX_TURNS / COMBAT_MAX_SEC; such a fight counts as lost, Error "limit: ...".
    static readonly int MaxTurns = int.TryParse(Environment.GetEnvironmentVariable("COMBAT_MAX_TURNS"), out var t) ? t : 60;
    static readonly int MaxSec = int.TryParse(Environment.GetEnvironmentVariable("COMBAT_MAX_SEC"), out var x) ? x : 3600;
    static readonly bool Trace = Environment.GetEnvironmentVariable("FIGHT_TRACE") == "1";

    public static async Task<Result> PlayCombat(ICombatBot bot, CombatScenario scenario)
    {
        var sw = Stopwatch.StartNew();
        CombatSession? s = null;
        int startHp = scenario.Loadout.CurrentHp;
        try
        {
            s = await scenario.Start();
            startHp = s.Player.Creature.CurrentHp;
            int stalls = 0;
            while (!s.IsOver)
            {
                int steps = s.StepCount;
                s = await bot.PlayTurn(s);
                int turn = s.Player.PlayerCombatState?.TurnNumber ?? 0;
                if (Trace) Console.Error.WriteLine($"FTURN turn {turn} steps {s.StepCount} hp {s.Player.Creature.CurrentHp} decision {(s.IsOver ? "over" : s.Decision.ToString())} " +
                    $"enemies [{string.Join(", ", s.State?.Enemies.Select(e => $"{e.Monster?.Id.Entry} {e.CurrentHp}/{e.MaxHp} +{e.Block}") ?? [])}] sec {sw.Elapsed.TotalSeconds:F0}");
                if (Trace && !s.IsOver && s.Decision == DecisionKind.CardSelect && s.PendingSelect is { } ps)
                    Console.Error.WriteLine($"FSELECT turn {turn} min {ps.MinSelect} max {ps.MaxSelect} options [{string.Join(",", ps.Options.Select(c => c.Id.Entry))}] legal {s.LegalActions().Count} last [{string.Join(" | ", s.Snapshot.Actions.TakeLast(4))}] " +
                        $"hand [{string.Join(",", s.Player.PlayerCombatState!.Hand.Cards.Select(c => c.Id.Entry))}]");
                // heartbeat on stdout: a long fight that still advances is not a stuck one (the loop's stall watchdog reads this)
                if (!s.IsOver) Console.WriteLine($"FBEAT turn {turn} sec {sw.Elapsed.TotalSeconds:F0}");
                if (s.IsOver) break;
                stalls = s.StepCount == steps ? stalls + 1 : 0;
                string? limit = stalls >= 3 ? "no progress" : turn > MaxTurns ? $"{MaxTurns} turns" : sw.Elapsed.TotalSeconds > MaxSec ? $"{MaxSec} s" : null;
                if (limit != null)
                    return new Result(false, 0, s.Player.Creature.MaxHp, startHp, turn, s.StepCount, sw.Elapsed.TotalMilliseconds, $"limit: {limit}", EnemyLeft(s));
            }
            return new Result(s.Won, s.Player.Creature.CurrentHp, s.Player.Creature.MaxHp, startHp - s.Player.Creature.CurrentHp,
                s.Player.PlayerCombatState?.TurnNumber ?? 0, s.StepCount, sw.Elapsed.TotalMilliseconds, null, s.Won ? 0 : EnemyLeft(s));
        }
        catch (Exception e)
        {
            return new Result(false, 0, 0, startHp, s?.Player.PlayerCombatState?.TurnNumber ?? 0, s?.StepCount ?? 0,
                sw.Elapsed.TotalMilliseconds, $"{e.GetType().Name}: {e.Message.Split('\n')[0]}");
        }
    }
}

/// <summary>Baseline: random legal actions, biased toward playing cards over ending the turn.</summary>
public sealed class RandomBot(int seed = 0) : ICombatBot
{
    readonly Random _rng = new(seed);
    public string Name => "random";

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        while (!s.IsOver)
        {
            var legal = s.LegalActions();
            var nonEnd = legal.Where(a => a is not EndTurn and not UsePotion).ToList();
            bool end = s.Decision == DecisionKind.Play && (nonEnd.Count == 0 || _rng.NextDouble() < 0.15);
            var a = end ? new EndTurn() : (nonEnd.Count > 0 ? nonEnd : legal)[_rng.Next((nonEnd.Count > 0 ? nonEnd : legal).Count)];
            await s.Step(a);
            if (a is EndTurn) break;
        }
        return s;
    }
}

/// <summary>
/// Turn-level beam search. Expands this turn's action sequences (cards, potions, card-select answers), ranking
/// partial lines with <see cref="Heuristic.BeforeEndTurn"/> (intent-based) and deduplicating transpositions by game
/// checksum. The best few complete lines are then verified by simulating the end of turn and the enemy turn, and
/// scored with <see cref="Heuristic.AfterEnemyTurn"/> (which ignores the newly drawn hand).
/// <para>Information leak (documented): card effects that draw/generate mid-turn are resolved by the real RNG during
/// search, and the enemy turn's own randomness is seen in verification.</para>
/// </summary>
public sealed class BeamBot(int width = 6, int maxDepth = 14, int verify = 5, int maxNodes = 600, HeuristicWeights? weights = null,
    int rolloutSeeds = 0, int rolloutTurns = 2, Func<CombatSession, double>? value = null, int valueSeeds = 3) : ICombatBot
{
    /// <summary>
    /// Value-based verification: each candidate line is ended (after Reseed, so the enemy turn and next draw are not the
    /// real future), and the start of the next player turn is scored by <paramref name="value"/> (all candidates compared at
    /// the same phase). Potion use costs Learning.Reward.PotionCost.
    /// </summary>
    public BeamBot WithValue(Func<CombatSession, double> v, int seeds = 3) => new(width, maxDepth, verify, maxNodes, weights, 0, rolloutTurns, v, seeds);
    readonly HeuristicWeights _w = weights ?? new HeuristicWeights();
    readonly Random _rng = new(12345);
    /// <summary>Policy for rollout turns (e.g. the combat net); default = power-weighted random play.</summary>
    public ICombatBot? RolloutBot { get; init; }
    /// <summary>Value mode: turns played by <see cref="RolloutBot"/> after the candidate line before the value net scores the state.</summary>
    public int ValueTurns { get; init; }
    public string Name => value != null ? $"vbeam{width}v{verify}s{valueSeeds}{(ValueTurns > 0 ? $"t{ValueTurns}" : "")}{(Diverse ? "d" : "")}" : verify <= 0 ? $"greedy{width}" : rolloutSeeds > 0 ? $"beam{width}v{verify}r{rolloutSeeds}x{rolloutTurns}{(RolloutBot != null ? "n" : "")}{(Diverse ? "d" : "")}{(_w.JunkCard != 0 ? "j" : "")}{(_w.Threat != 0 ? $"t{_w.Threat}" : "")}" : $"beam{width}v{verify}";
    public long NodesExpanded { get; private set; }

    sealed record Line(CombatSnapshot Snap, double Quick, bool CanStop, bool Terminal, (int, int, int, int) Sig = default);

    /// <summary>Verify distinct outcomes, not reorderings of one line; always include the most defensive line.</summary>
    public bool Diverse { get; init; }

    static List<Line> PickDiverse(List<Line> stops, int k)
    {
        var distinct = stops.GroupBy(l => l.Sig).Select(g => g.OrderByDescending(l => l.Quick).First()).ToList();
        var pick = distinct.OrderByDescending(l => l.Quick).Take(Math.Max(1, k - 1)).ToList();
        var guard = distinct.OrderByDescending(l => l.Sig.Item2).ThenByDescending(l => l.Quick).FirstOrDefault();
        if (guard != null && !pick.Contains(guard)) pick.Add(guard);
        else if (distinct.Count > pick.Count) pick.Add(distinct.OrderByDescending(l => l.Quick).Skip(pick.Count).First());
        return pick;
    }

    internal static (int, int, int, int) Signature(CombatSession s)
    {
        var me = s.Player.Creature;
        int enemyHp = 0, enemyBlock = 0;
        if (s.State != null) foreach (var e in s.State.Enemies.Where(e => e.IsAlive)) { enemyHp += e.CurrentHp; enemyBlock += e.Block; }
        return (me.CurrentHp, me.Block, enemyHp * 1000 + enemyBlock, (s.Player.PlayerCombatState?.Hand.Cards.Count ?? 0) * 100 + s.Player.Potions.Count());
    }

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        int rootPotions = s.Player.Potions.Count();
        var root = new Line(s.Snapshot, Heuristic.BeforeEndTurn(s, rootPotions, _w), s.Decision == DecisionKind.Play, false, Diverse ? Signature(s) : default);
        var stops = new List<Line>();
        if (root.CanStop) stops.Add(root);
        var seen = new HashSet<int> { s.StateKey() };
        var beam = new List<Line> { root };
        CombatSession live = s;
        int nodes = 0;

        for (int depth = 0; depth < maxDepth && beam.Count > 0 && nodes < maxNodes; depth++)
        {
            var next = new List<Line>();
            foreach (var node in beam)
            {
                if (!IsAt(live, node.Snap)) { SimProfile.AddCount("bot.restore.beamNode", node.Snap.Actions.Count); live = await CombatSession.Restore(node.Snap); }
                var actions = live.LegalActions().Where(a => a is not EndTurn).ToList();
                foreach (var a in actions)
                {
                    if (++nodes > maxNodes) break;
                    if (!IsAt(live, node.Snap)) { SimProfile.AddCount("bot.restore.beamChild", node.Snap.Actions.Count); live = await CombatSession.Restore(node.Snap); }
                    await live.Step(a);
                    if (!seen.Add(live.StateKey())) continue;
                    var q = Heuristic.BeforeEndTurn(live, rootPotions, _w);
                    var line = new Line(live.Snapshot, q, live.Decision == DecisionKind.Play || live.IsOver, live.IsOver, Diverse ? Signature(live) : default);
                    if (line.CanStop) stops.Add(line);
                    if (!live.IsOver) next.Add(line);
                }
            }
            beam = next.OrderByDescending(l => l.Quick).Take(width).ToList();
            // a winning line can't be improved by more search beyond HP/potion bookkeeping already in its score
            if (stops.Any(l => l.Terminal && l.Quick > 0)) break;
        }
        NodesExpanded += nodes;

        // choose: a won line if any; else verify the top stop candidates by simulating the enemy turn
        var won = stops.Where(l => l.Terminal && l.Quick > 0).OrderByDescending(l => l.Quick).FirstOrDefault();
        if (won != null) return await ContinueFrom(live, won.Snap, endTurn: false);

        var candidates = Diverse ? PickDiverse(stops.Where(l => !l.Terminal).ToList(), Math.Max(1, verify))
            : stops.Where(l => !l.Terminal).OrderByDescending(l => l.Quick).Take(Math.Max(1, verify)).ToList();
        if (candidates.Count == 0) // only losing terminal lines (shouldn't happen: ending the turn is always possible)
            return await ContinueFrom(live, stops.OrderByDescending(l => l.Quick).First().Snap, endTurn: false);
        if (verify <= 0) return await ContinueFrom(live, candidates[0].Snap, endTurn: true);

        if (value != null)
        {
            CombatSnapshot? bestLine = null;
            double bestAvg = double.NegativeInfinity;
            ulong seedBase = (ulong)(s.StepCount * 7919 + 3);
            double potionCost = Learning.Reward.PotionCost(s.RoomType);
            foreach (var c in candidates)
            {
                double sum = 0;
                for (int k = 0; k < valueSeeds; k++)
                {
                    var r = await CombatSession.Restore(c.Snap);
                    await r.Step(new Reseed(seedBase + (ulong)k));
                    await r.Step(new EndTurn());
                    for (int t = 0; t < ValueTurns && !r.IsOver && RolloutBot != null; t++) r = await RolloutBot.PlayTurn(r);
                    double v = r.IsOver ? Learning.Reward.Terminal(r) : value(r);
                    sum += v - potionCost * Math.Max(0, rootPotions - r.Player.Potions.Count());
                }
                double avg = sum / valueSeeds;
                if (avg > bestAvg) { bestAvg = avg; bestLine = c.Snap; }
            }
            return await ContinueFrom(CombatSession.Live!, bestLine!, endTurn: true);
        }

        if (rolloutSeeds > 0)
        {
            // Honest look-ahead: for each candidate line, re-randomize hidden info (draw order, monster AI, ...) and
            // play out a few turns with a fast policy; pick the best average. Then execute it in the real world.
            CombatSnapshot? bestLine = null;
            double bestAvg = double.NegativeInfinity;
            ulong seedBase = (ulong)(s.StepCount * 7919 + 1);
            foreach (var c in candidates)
            {
                double sum = 0;
                for (int k = 0; k < rolloutSeeds; k++)
                {
                    SimProfile.AddCount("bot.restore.rollout", c.Snap.Actions.Count);
                    var r = await CombatSession.Restore(c.Snap);
                    await r.Step(new Reseed(seedBase + (ulong)k));
                    await r.Step(new EndTurn());
                    for (int t = 0; t < rolloutTurns && !r.IsOver; t++)
                        if (RolloutBot != null) r = await RolloutBot.PlayTurn(r);
                        else await RolloutPolicy.PlayTurn(r, _rng);
                    sum += Heuristic.AfterEnemyTurn(r, rootPotions, _w);
                }
                double avg = sum / rolloutSeeds;
                if (avg > bestAvg) { bestAvg = avg; bestLine = c.Snap; }
            }
            return await ContinueFrom(CombatSession.Live!, bestLine!, endTurn: true);
        }

        CombatSession? bestSession = null;
        double best = double.NegativeInfinity;
        foreach (var c in candidates)
        {
            var r = await CombatSession.Restore(c.Snap);
            await r.Step(new EndTurn());
            double v = Heuristic.AfterEnemyTurn(r, rootPotions, _w);
            if (v > best) { best = v; bestSession = r; }
        }
        // the best verified session is the true continuation (deterministic); re-materialize it if superseded
        return ReferenceEquals(CombatSession.Live, bestSession) ? bestSession! : await CombatSession.Restore(bestSession!.Snapshot);
    }

    static bool IsAt(CombatSession s, CombatSnapshot snap) => ReferenceEquals(CombatSession.Live, s) && ReferenceEquals(s.Snapshot, snap);

    static async Task<CombatSession> ContinueFrom(CombatSession live, CombatSnapshot snap, bool endTurn)
    {
        var s = IsAt(live, snap) ? live : await CombatSession.Restore(snap);
        if (endTurn && !s.IsOver) await s.Step(new EndTurn());
        return s;
    }
}

/// <summary>Fast search-free policy for rollouts: plays cards until none is playable (powers favoured), random targets.</summary>
public static class RolloutPolicy
{
    public static async Task PlayTurn(CombatSession s, Random rng)
    {
        for (int i = 0; i < 40 && !s.IsOver; i++)
        {
            var legal = s.LegalActions();
            if (s.Decision == DecisionKind.CardSelect) { await s.Step(legal[rng.Next(legal.Count)]); continue; }
            var plays = legal.OfType<PlayCard>().ToList();
            if (plays.Count == 0) break;
            var hand = s.Player.PlayerCombatState!.Hand.Cards;
            double total = 0;
            var weights = plays.Select(p => hand[p.HandIndex].Type == MegaCrit.Sts2.Core.Entities.Cards.CardType.Power ? 3.0 : 1.0).ToArray();
            foreach (var w in weights) total += w;
            double x = rng.NextDouble() * total;
            int pick = 0;
            for (; pick < plays.Count - 1; pick++) { x -= weights[pick]; if (x <= 0) break; }
            await s.Step(plays[pick]);
        }
        if (!s.IsOver && s.Decision == DecisionKind.Play) await s.Step(new EndTurn());
    }
}

/// <summary>Spend more search where it matters: one bot for hallway fights, a stronger one for elites and bosses.</summary>
public sealed class RoomAdaptiveBot(ICombatBot hallway, ICombatBot hard) : ICombatBot
{
    public string Name => $"adaptive({hallway.Name}|{hard.Name})";
    public Task<CombatSession> PlayTurn(CombatSession s) =>
        (s.RoomType is MegaCrit.Sts2.Core.Rooms.RoomType.Elite or MegaCrit.Sts2.Core.Rooms.RoomType.Boss ? hard : hallway).PlayTurn(s);
}

/// <summary>Three tiers by room: hallway fights, elites, bosses (e.g. a much deeper search only where it matters most).</summary>
public sealed class TieredBot(ICombatBot hallway, ICombatBot elite, ICombatBot boss) : ICombatBot
{
    public string Name => $"tiered({hallway.Name}|{elite.Name}|{boss.Name})";
    public Task<CombatSession> PlayTurn(CombatSession s) => s.RoomType switch
    {
        MegaCrit.Sts2.Core.Rooms.RoomType.Boss => boss.PlayTurn(s),
        MegaCrit.Sts2.Core.Rooms.RoomType.Elite => elite.PlayTurn(s),
        _ => hallway.PlayTurn(s),
    };
}

/// <summary>
/// For one encounter (or every fight if null): at the start of the fight, play it to the end with each candidate bot
/// from the same start (combats are deterministic for a fixed run RNG), then commit to the best outcome by `score`
/// (e.g. win with the most HP and potions left). Other fights go to the first candidate.
/// </summary>
public sealed class BestOfBot(IReadOnlyList<ICombatBot> candidates, Func<CombatSession, double> score, string? encounter = null,
    Action<string>? log = null) : ICombatBot
{
    public string Name => $"bestof{candidates.Count}({string.Join("|", candidates.Select(c => c.Name))})";
    byte[]? _decidedFor;
    ICombatBot? _fallback;

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        if (encounter != null && s.Snapshot.EncounterId != encounter) return await candidates[0].PlayTurn(s);
        if (ReferenceEquals(_decidedFor, s.Snapshot.BaseRun)) return await (_fallback ?? candidates[0]).PlayTurn(s);
        _decidedFor = s.Snapshot.BaseRun;
        var start = s.Snapshot;
        double bestScore = double.NegativeInfinity;
        CombatSnapshot? best = null;
        int bestK = 0;
        for (int k = 0; k < candidates.Count; k++)
        {
            var r = await CombatSession.Restore(start);
            while (!r.IsOver) r = await candidates[k].PlayTurn(r);
            double sc = score(r);
            log?.Invoke($"  bestof {start.EncounterId} candidate {k} {candidates[k].Name}: won {r.Won} hp {r.Player.Creature.CurrentHp} potions {r.Player.Potions.Count()} score {sc:F1}");
            if (sc > bestScore) { bestScore = sc; best = r.Snapshot; bestK = k; }
        }
        _fallback = candidates[bestK];
        log?.Invoke($"  bestof {start.EncounterId}: commit candidate {bestK} (score {bestScore:F1})");
        return await CombatSession.Restore(best!); // the whole fight replayed: the session comes back finished
    }
}
