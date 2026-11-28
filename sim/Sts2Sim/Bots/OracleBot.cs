using System.Collections.Immutable;

namespace Sts2Sim.Bots;

/// <summary>
/// Save-scum combat planner: the combat is deterministic given the actions (same draws, same enemy rolls, as when the
/// player reloads a save), so plan with the real future. Turn-level beam search to the end of the fight: from each
/// frontier state, generate this turn's candidate lines (within-turn beam on the heuristic, distinct outcomes, plus the
/// most defensive line), end the turn for real, and keep the best next-turn states. The best won line (most HP left,
/// minus a potion cost) is executed turn by turn. Plans are recomputed only if the live state leaves the plan.
/// </summary>
public sealed class OracleBot(int frontier = 6, int linesPerNode = 5, int innerWidth = 5, int innerNodes = 300, int maxTurns = 40,
    HeuristicWeights? weights = null, Learning.OnnxModel? policy = null, int netLines = 0, double temperature = 1.0,
    int threatTurns = 0, double threatWeight = 0.5, double threatDecay = 0.7, Func<CombatSession, double>? value = null, double valueScale = 60) : ICombatBot
{
    readonly Random _rng = new(4242);
    // potions are worth a fixed amount of HP wherever they are used: drink one only if it saves more HP than that
    readonly HeuristicWeights _w = weights ?? new HeuristicWeights(JunkCard: 3, PotionCost: 8, FlatPotionCost: true);
    CombatSnapshot? _plan;
    public string Name => $"oracle{frontier}x{linesPerNode}{(netLines > 0 ? $"n{netLines}" : "")}{(threatTurns > 0 ? $"f{threatTurns}" : "")}{(value != null ? "v" : "")}";

    /// <summary>
    /// Enemy pattern look-ahead: with the real future fixed, let the next <paramref name="turns"/> enemy turns play out while
    /// the player does nothing and add up the attacks the enemies actually announce (discounted). States where the enemies
    /// about to hit hard are dead or crippled score better; turns with no incoming attack leave room to set up.
    /// </summary>
    async Task<double> FutureThreat(CombatSnapshot snap, int turns)
    {
        var r = await CombatSession.Restore(snap);
        double total = 0, f = 1;
        for (int t = 0; t < turns && !r.IsOver; t++, f *= threatDecay)
        {
            if (r.State != null)
                foreach (var e in r.State.Enemies.Where(e => e.IsAlive && e.Monster != null))
                    foreach (var intent in e.Monster!.NextMove.Intents)
                        if (intent is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent atk) total += f * atk.GetTotalDamage([r.Player.Creature], e);
            for (int g = 0; g < 10 && !r.IsOver && r.Decision != DecisionKind.Play; g++) await r.Step(r.LegalActions()[0]);
            if (r.IsOver) break;
            await r.Step(new EndTurn());
        }
        return total;
    }
    public long Nodes { get; private set; }

    sealed record Node(CombatSnapshot Snap, double Score, int Hp = 0, int EnemyHp = 0);

    /// <summary>Frontier: best by score, plus the most aggressive (least enemy HP) and the safest (most HP) states.</summary>
    List<Node> Diverse(List<Node> all)
    {
        var pick = all.OrderByDescending(n => n.Score).Take(Math.Max(1, frontier - frontier / 3)).ToList();
        foreach (var n in all.OrderBy(n => n.EnemyHp).ThenByDescending(n => n.Score)) { if (pick.Count >= frontier - frontier / 6) break; if (!pick.Contains(n)) pick.Add(n); }
        foreach (var n in all.OrderByDescending(n => n.Hp).ThenByDescending(n => n.Score)) { if (pick.Count >= frontier) break; if (!pick.Contains(n)) pick.Add(n); }
        return pick;
    }

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        if (_plan == null || !IsPrefix(s.Snapshot, _plan)) _plan = await Search(s);
        // execute through the end of this turn (or the whole plan if it ends the fight)
        var acts = _plan.Actions;
        int i = s.Snapshot.Actions.Count;
        while (i < acts.Count && acts[i] is not EndTurn) i++;
        int stop = Math.Min(acts.Count, i + 1);
        var target = new CombatSnapshot(s.Snapshot.BaseRun, s.Snapshot.EncounterId, acts.Take(stop).ToImmutableList());
        var r = await CombatSession.Restore(target);
        if (!r.IsOver && stop >= acts.Count && r.Decision == DecisionKind.Play) await r.Step(new EndTurn()); // plan ran out
        return r;
    }

    static bool IsPrefix(CombatSnapshot a, CombatSnapshot b)
    {
        if (a.Actions.Count > b.Actions.Count || !ReferenceEquals(a.BaseRun, b.BaseRun) && !a.BaseRun.AsSpan().SequenceEqual(b.BaseRun)) return false;
        for (int i = 0; i < a.Actions.Count; i++) if (!Equals(a.Actions[i], b.Actions[i])) return false;
        return true;
    }

    async Task<CombatSnapshot> Search(CombatSession s)
    {
        int rootPotions = s.Player.Potions.Count();
        var front = new List<Node> { new(s.Snapshot, 0) };
        Node? bestWin = null, bestAlive = null;
        int? winTurn = null;
        for (int turn = 0; turn < maxTurns && front.Count > 0; turn++)
        {
            var next = new List<Node>();
            var seen = new HashSet<int>();
            foreach (var node in front)
            {
                foreach (var line in await TurnLines(node.Snap, rootPotions))
                {
                    var r = await CombatSession.Restore(line);
                    if (!r.IsOver && r.Decision == DecisionKind.Play) await r.Step(new EndTurn());
                    for (int g = 0; g < 10 && !r.IsOver && r.Decision != DecisionKind.Play; g++) await r.Step(r.LegalActions()[0]);
                    if (r.IsOver)
                    {
                        if (r.Won)
                        {
                            double v = Heuristic.Terminal(r, rootPotions, _w);
                            if (bestWin == null || v > bestWin.Score) bestWin = new Node(r.Snapshot, v, r.Player.Creature.CurrentHp);
                            winTurn ??= turn;
                        }
                        continue;
                    }
                    if (!seen.Add(r.StateKey())) continue;
                    // frontier score: learned value of this next-turn-start state (win prob + HP) if available, else the heuristic
                    double score = value != null
                        ? valueScale * value(r) - _w.PotionCost * Math.Max(0, rootPotions - r.Player.Potions.Count())
                        : Heuristic.AfterEnemyTurn(r, rootPotions, _w);
                    int hpNow = r.Player.Creature.CurrentHp, enemyHp = r.State?.Enemies.Where(e => e.IsAlive).Sum(e => e.CurrentHp + e.Block) ?? 0;
                    var snapNow = r.Snapshot;
                    if (threatTurns > 0) score -= threatWeight * await FutureThreat(snapNow, threatTurns);
                    var n = new Node(snapNow, score, hpNow, enemyHp);
                    next.Add(n);
                    if (bestAlive == null || n.Score > bestAlive.Score) bestAlive = n;
                }
            }
            front = Diverse(next);
            // after the first win keep looking a few turns for a win with more HP, only through states that still have more HP
            if (bestWin != null)
            {
                front = front.Where(n => n.Hp > bestWin.Hp).ToList();
                if (turn >= winTurn + 3) break;
            }
        }
        return (bestWin ?? bestAlive ?? new Node(s.Snapshot, 0)).Snap;
    }

    /// <summary>Candidate lines for the turn starting at <paramref name="start"/>: snapshots at a point where EndTurn is legal
    /// (or the fight is over).</summary>
    async Task<List<CombatSnapshot>> TurnLines(CombatSnapshot start, int rootPotions)
    {
        var live = await CombatSession.Restore(start);
        var stops = new List<(CombatSnapshot snap, double q, (int, int, int, int) sig, bool won)>();
        void Consider(CombatSession x)
        {
            if (x.IsOver) { if (x.Won) stops.Add((x.Snapshot, Heuristic.Terminal(x, rootPotions, _w), default, true)); return; }
            if (x.Decision == DecisionKind.Play) stops.Add((x.Snapshot, Heuristic.BeforeEndTurn(x, rootPotions, _w), BeamBot.Signature(x), false));
        }
        Consider(live);
        var beam = new List<(CombatSnapshot snap, double q)> { (start, 0) };
        var seen = new HashSet<int> { live.StateKey() };
        int nodes = 0;
        for (int depth = 0; depth < 14 && beam.Count > 0 && nodes < innerNodes; depth++)
        {
            var nx = new List<(CombatSnapshot, double)>();
            foreach (var (snap, _) in beam)
            {
                if (!ReferenceEquals(live.Snapshot, snap)) live = await CombatSession.Restore(snap);
                var actions = live.LegalActions().Where(a => a is not EndTurn).ToList();
                foreach (var a in actions)
                {
                    if (++nodes > innerNodes) break;
                    if (!ReferenceEquals(live.Snapshot, snap)) live = await CombatSession.Restore(snap);
                    await live.Step(a);
                    if (!seen.Add(live.StateKey())) continue;
                    Consider(live);
                    if (!live.IsOver) nx.Add((live.Snapshot, Heuristic.BeforeEndTurn(live, rootPotions, _w)));
                }
            }
            beam = nx.OrderByDescending(x => x.Item2).Take(innerWidth).ToList();
        }
        Nodes += nodes;
        var won = stops.Where(x => x.won).OrderByDescending(x => x.q).Take(1).Select(x => x.snap).ToList();
        if (won.Count > 0) return won;
        var distinct = stops.Where(x => !x.won).GroupBy(x => x.sig).Select(g => g.OrderByDescending(x => x.q).First()).ToList();
        var pick = distinct.OrderByDescending(x => x.q).Take(Math.Max(1, linesPerNode - 1)).ToList();
        var guard = distinct.OrderByDescending(x => x.sig.Item2).ThenByDescending(x => x.q).FirstOrDefault();
        if (guard.snap != null && !pick.Contains(guard)) pick.Add(guard);
        var result = pick.Select(x => x.snap).ToList();
        // lines the combat net would play (sampled): plans the heuristic does not think of
        if (policy != null)
        {
            var sigs = new HashSet<(int, int, int, int)>(pick.Select(x => x.sig));
            for (int k = 0; k < netLines; k++)
            {
                var r = await CombatSession.Restore(start);
                for (int g = 0; g < 40 && !r.IsOver; g++)
                {
                    var cands = r.LegalActions();
                    var x = Learning.OnnxModel.Featurize(r, cands);
                    int pickIdx = x == null ? Math.Max(0, cands.ToList().FindIndex(c => c is EndTurn)) : Sample(policy.Run(x).Logits, Math.Min(cands.Count, Learning.Featurizer.Cands));
                    if (cands[pickIdx] is EndTurn) break;
                    await r.Step(cands[pickIdx]);
                }
                if (r.IsOver) { if (r.Won) return [r.Snapshot]; continue; }
                if (r.Decision != DecisionKind.Play) continue;
                if (sigs.Add(BeamBot.Signature(r))) result.Add(r.Snapshot);
            }
        }
        return result;
    }

    int Sample(float[] logits, int n)
    {
        double max = double.NegativeInfinity;
        for (int i = 0; i < n; i++) max = Math.Max(max, logits[i] / temperature);
        var p = new double[n]; double sum = 0;
        for (int i = 0; i < n; i++) { p[i] = Math.Exp(logits[i] / temperature - max); sum += p[i]; }
        double u = _rng.NextDouble() * sum;
        int k = 0;
        for (; k < n - 1; k++) { u -= p[k]; if (u <= 0) break; }
        return k;
    }
}
