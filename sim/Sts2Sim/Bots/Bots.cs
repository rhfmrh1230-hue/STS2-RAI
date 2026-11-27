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
    public sealed record Result(bool Won, int Hp, int MaxHp, int HpLost, int Turns, int Actions, double Ms, string? Error);

    public static async Task<Result> PlayCombat(ICombatBot bot, CombatScenario scenario)
    {
        var sw = Stopwatch.StartNew();
        CombatSession? s = null;
        int startHp = scenario.Loadout.CurrentHp;
        try
        {
            s = await scenario.Start();
            startHp = s.Player.Creature.CurrentHp;
            while (!s.IsOver) s = await bot.PlayTurn(s);
            return new Result(s.Won, s.Player.Creature.CurrentHp, s.Player.Creature.MaxHp, startHp - s.Player.Creature.CurrentHp,
                s.Player.PlayerCombatState?.TurnNumber ?? 0, s.StepCount, sw.Elapsed.TotalMilliseconds, null);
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
public sealed class BeamBot(int width = 6, int maxDepth = 14, int verify = 5, int maxNodes = 600, HeuristicWeights? weights = null) : ICombatBot
{
    readonly HeuristicWeights _w = weights ?? new HeuristicWeights();
    public string Name => verify > 0 ? $"beam{width}v{verify}" : $"greedy{width}";
    public long NodesExpanded { get; private set; }

    sealed record Line(CombatSnapshot Snap, double Quick, bool CanStop, bool Terminal);

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        int rootPotions = s.Player.Potions.Count();
        var root = new Line(s.Snapshot, Heuristic.BeforeEndTurn(s, rootPotions, _w), s.Decision == DecisionKind.Play, false);
        var stops = new List<Line>();
        if (root.CanStop) stops.Add(root);
        var seen = new HashSet<(uint, DecisionKind)> { (s.Checksum(), s.Decision) };
        var beam = new List<Line> { root };
        CombatSession live = s;
        int nodes = 0;

        for (int depth = 0; depth < maxDepth && beam.Count > 0 && nodes < maxNodes; depth++)
        {
            var next = new List<Line>();
            foreach (var node in beam)
            {
                if (!IsAt(live, node.Snap)) live = await CombatSession.Restore(node.Snap);
                var actions = live.LegalActions().Where(a => a is not EndTurn).ToList();
                foreach (var a in actions)
                {
                    if (++nodes > maxNodes) break;
                    if (!IsAt(live, node.Snap)) live = await CombatSession.Restore(node.Snap);
                    await live.Step(a);
                    if (!seen.Add((live.Checksum(), live.Decision))) continue;
                    var q = Heuristic.BeforeEndTurn(live, rootPotions, _w);
                    var line = new Line(live.Snapshot, q, live.Decision == DecisionKind.Play || live.IsOver, live.IsOver);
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

        var candidates = stops.Where(l => !l.Terminal).OrderByDescending(l => l.Quick).Take(Math.Max(1, verify)).ToList();
        if (candidates.Count == 0) // only losing terminal lines (shouldn't happen: ending the turn is always possible)
            return await ContinueFrom(live, stops.OrderByDescending(l => l.Quick).First().Snap, endTurn: false);
        if (verify <= 0) return await ContinueFrom(live, candidates[0].Snap, endTurn: true);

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
