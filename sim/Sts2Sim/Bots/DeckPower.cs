using MegaCrit.Sts2.Core.Entities.Powers;

namespace Sts2Sim.Bots;

/// <summary>
/// Measured deck strength: the deck fights the game's own training dummy (MOCK_NO_REWARDS_ENCOUNTER: BigDummy, 9999 HP,
/// never acts) for a number of turns, once trying to deal as much damage as possible and once trying to block as much as
/// possible, over several shuffles. Everything the real cards do (shivs, strength, poison ticks, stars, draw, exhaust,
/// relics) is in the numbers because the real game code plays them. Per-turn curves separate front-load from scaling.
/// </summary>
public static class DeckPower
{
    public const string DummyEncounter = "MOCK_NO_REWARDS_ENCOUNTER";

    public sealed record Result(double[] Damage, double[] Block)
    {
        public double Early(double[] c) => c.Take(3).Average();
        public double Late(double[] c) => c.Skip(5).DefaultIfEmpty(0).Average();
        public override string ToString() =>
            $"dmg early {Early(Damage):F1} late {Late(Damage):F1} | blk early {Early(Block):F1} late {Late(Block):F1} | dmg [{string.Join(" ", Damage.Select(d => d.ToString("F0")))}] blk [{string.Join(" ", Block.Select(d => d.ToString("F0")))}]";
    }

    public static async Task<Result> Measure(string character, int ascension, Loadout loadout, int turns = 8, int shuffles = 4, string seed = "DP")
    {
        var lo = loadout with { Potions = [], CurrentHp = loadout.MaxHp };
        var dmg = new double[turns];
        var blk = new double[turns];
        for (int k = 0; k < shuffles; k++)
        {
            var d = await Play(character, ascension, lo, turns, $"{seed}{k}", defend: false);
            var b = await Play(character, ascension, lo, turns, $"{seed}{k}", defend: true);
            for (int t = 0; t < turns; t++) { dmg[t] += d[t] / shuffles; blk[t] += b[t] / shuffles; }
        }
        return new Result(dmg, blk);
    }

    static int DummyHp(CombatSession s) => s.State?.Enemies.Where(e => e.IsAlive).Sum(e => e.CurrentHp) ?? 0;

    static double Powers(CombatSession s)
    {
        double v = 0;
        foreach (var p in s.Player.Creature.Powers) if (p.Type == PowerType.Buff) v += Math.Clamp(Math.Abs(p.Amount), 1, 10);
        if (s.State != null)
            foreach (var e in s.State.Enemies.Where(e => e.IsAlive))
                foreach (var p in e.Powers) if (p.Type == PowerType.Debuff) v += Math.Clamp(Math.Abs(p.Amount), 1, 20);
        return v;
    }

    /// <summary>Per-turn damage dealt (dummy HP lost between turn starts, so poison ticks count) or block gained.</summary>
    static async Task<double[]> Play(string character, int ascension, Loadout lo, int turns, string seed, bool defend)
    {
        var outp = new double[turns];
        var s = await CombatSession.StartWithLoadout(character, ascension, seed, DummyEncounter, lo);
        for (int t = 0; t < turns && !s.IsOver; t++)
        {
            int hp0 = DummyHp(s);
            double Score(CombatSession x) => defend ? x.Player.Creature.Block * 1.0 + Powers(x) * 0.5 : (hp0 - DummyHp(x)) + Powers(x) * 1.5;
            s = await BestLine(s, Score);
            if (defend) outp[t] = s.Player.Creature.Block;
            if (s.IsOver) break;
            if (s.Decision == DecisionKind.Play) await s.Step(new EndTurn());
            // let card-select prompts at turn start resolve with the first option
            for (int g = 0; g < 10 && !s.IsOver && s.Decision != DecisionKind.Play; g++) await s.Step(s.LegalActions()[0]);
            if (!defend) outp[t] = hp0 - DummyHp(s);
        }
        return outp;
    }

    /// <summary>Small beam over this turn's plays (no EndTurn), maximizing <paramref name="score"/>.</summary>
    static async Task<CombatSession> BestLine(CombatSession s, Func<CombatSession, double> score, int width = 3, int maxNodes = 250)
    {
        var root = s.Snapshot;
        CombatSnapshot best = root;
        double bestV = score(s);
        var beam = new List<CombatSnapshot> { root };
        var seen = new HashSet<int> { s.StateKey() };
        int nodes = 0;
        CombatSession live = s;
        for (int depth = 0; depth < 15 && beam.Count > 0 && nodes < maxNodes; depth++)
        {
            var next = new List<(CombatSnapshot snap, double v)>();
            foreach (var node in beam)
            {
                if (!ReferenceEquals(live.Snapshot, node)) live = await CombatSession.Restore(node);
                var acts = live.LegalActions().Where(a => a is not EndTurn && a is not UsePotion).ToList();
                foreach (var a in acts)
                {
                    if (++nodes > maxNodes) break;
                    if (!ReferenceEquals(live.Snapshot, node)) live = await CombatSession.Restore(node);
                    await live.Step(a);
                    if (!seen.Add(live.StateKey())) continue;
                    double v = score(live);
                    if (live.Decision == DecisionKind.Play && v > bestV) { bestV = v; best = live.Snapshot; }
                    if (!live.IsOver) next.Add((live.Snapshot, v));
                }
            }
            beam = next.OrderByDescending(x => x.v).Take(width).Select(x => x.snap).ToList();
        }
        return ReferenceEquals(live.Snapshot, best) ? live : await CombatSession.Restore(best);
    }
}
