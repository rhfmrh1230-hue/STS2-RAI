using System.Collections.Immutable;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models.Powers;

namespace Sts2Sim.Bots;

/// <summary>
/// Go-Explore for one (deterministic, future-known) combat. Every player-turn start that is reached is filed in an
/// archive under a coarse "cell" (turn, HP buckets of the player and of each enemy, junk cards in the deck, strength,
/// potions, encounter mechanics such as Aeonglass's Wither counter). A cell keeps its best state. The search repeatedly
/// picks a cell (rarely chosen and far-progressed cells first), restores it and plays one or two turns with sampled
/// actions (combat net with a random temperature, plus uniform noise). Unlike the beam oracle nothing is thrown away for
/// looking worse right now, so set-up lines (fewer cards, more stacked power) survive as their own cells.
/// Plays the best winning line found within EXPLORE_SEC seconds; without a win, the line that got furthest.
/// Env: EXPLORE_SEC (default 1200), EXPLORE_SEED, EXPLORE_TRACE=1 (progress lines on stderr).
/// EXPLORE_PARETO=1 (user's pruning idea): a cell keeps up to EXPLORE_FRONT states that do not clearly beat each other.
/// With identical hidden state (card piles, draw order, relic counters, enemy move, random counters) a state that is
/// equal or worse in every value (HP, block, powers, potions, enemy HP and powers) is deleted; one that is only worse in
/// those values while its cards differ is kept but revisited less often.
/// EXPLORE_WINSCORE=1: winning lines are compared by HP left minus EXPLORE_POTION_HP per potion used (not HP alone),
/// and the search goes on longer after the first win to find a cheaper one.
/// </summary>
public sealed class ExploreBot(Learning.OnnxModel? policy, double seconds = 1200, int seed = 1) : ICombatBot
{
    public string Name => "explore";
    readonly Random _rng = new(seed);
    static readonly bool Trace = Environment.GetEnvironmentVariable("EXPLORE_TRACE") == "1";
    CombatSnapshot? _plan;
    bool _gaveUp;

    static readonly bool Pareto = Environment.GetEnvironmentVariable("EXPLORE_PARETO") == "1";
    static readonly bool WinScore = Environment.GetEnvironmentVariable("EXPLORE_WINSCORE") == "1";
    static readonly int FrontCap = int.TryParse(Environment.GetEnvironmentVariable("EXPLORE_FRONT"), out var fc) ? fc : 4;
    static readonly double PotionHp = double.TryParse(Environment.GetEnvironmentVariable("EXPLORE_POTION_HP"), System.Globalization.CultureInfo.InvariantCulture, out var ph) ? ph : 8;
    long _filed, _exactDropped, _weakFiled;

    sealed class Entry
    {
        public required CombatSnapshot Snap;
        public double Score;
        public int Hp, Chosen;
        public long Hidden;                              // equal = same cards, counters, enemy moves, random state
        public Dictionary<string, int> Values = new();   // higher is better in every key; missing = 0
        public bool Weak;                                // another state of the cell is at least as good in every value
    }

    sealed class Cell
    {
        public readonly List<Entry> States = [];
        public double Progress;   // 1 - enemy HP fraction
        public int Turn, Chosen;
        public int Hp => States.Count == 0 ? 0 : States.Max(e => e.Hp);
        public double Score => States.Count == 0 ? 0 : States.Max(e => e.Score);
    }

    /// <summary>a is equal or better than b in every value.</summary>
    static bool AtLeast(Dictionary<string, int> a, Dictionary<string, int> b)
    {
        foreach (var (k, v) in b) if (a.GetValueOrDefault(k) < v) return false;
        foreach (var (k, v) in a) if (v < 0 && !b.ContainsKey(k)) return false;
        return true;
    }

    // fights where "less enemy HP" is not automatically better (sleeping, phase / threshold, revive or death effects):
    // there enemy HP and block must be equal for two states to be compared
    static readonly HashSet<string> EnemyHpNotMonotone = ["LAGAVULIN_MATRIARCH_BOSS", "CEREMONIAL_BEAST_BOSS", "TEST_SUBJECT_BOSS",
        "WATERFALL_GIANT_BOSS", "DECIMILLIPEDE_ELITE"];

    static readonly System.Reflection.FieldInfo RngCounter =
        typeof(MegaCrit.Sts2.Core.Random.Rng).GetField("_counter", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    static string CardKey(MegaCrit.Sts2.Core.Models.CardModel c) =>
        $"{c.Id.Entry}+{c.CurrentUpgradeLevel}/{c.Enchantment?.Id.Entry}/{c.Affliction?.Id.Entry}";

    static (long hidden, Dictionary<string, int> values) Compare(CombatSession r)
    {
        var pcs = r.Player.PlayerCombatState!;
        var h = new HashCode(); var h2 = new HashCode();
        void Add(object? o) { h.Add(o); h2.Add(o is string str ? "#" + str : o); }
        string Sorted(IEnumerable<MegaCrit.Sts2.Core.Models.CardModel> cs) => string.Join(",", cs.Select(CardKey).OrderBy(x => x, StringComparer.Ordinal));
        Add(Sorted(pcs.Hand.Cards)); Add(Sorted(pcs.DiscardPile.Cards)); Add(Sorted(pcs.ExhaustPile.Cards));  // order irrelevant (reshuffle sorts first)
        Add(string.Join(",", pcs.DrawPile.Cards.Select(CardKey)));                                             // draw order is the future
        Add(pcs.Energy); Add(pcs.Stars);
        foreach (var t in CombatSession.CombatRngs)
            Add((int)RngCounter.GetValue(r.Run.Rng.GetRng(t))!);
        foreach (var relic in r.Player.Relics) Add($"{relic.Id.Entry}:{relic.DisplayAmount}");
        var v = new Dictionary<string, int>();
        void Val(string k, int x) { if (x != 0) v[k] = v.GetValueOrDefault(k) + x; }
        var p = r.Player.Creature;
        Val("hp", p.CurrentHp); Val("blk", p.Block);
        foreach (var pw in p.Powers)
        {
            if (pw is WitheringPresencePower w) { Val("witherLeft", w.DisplayAmount); continue; }
            Val("my:" + pw.Id.Entry, pw.TypeForCurrentAmount == MegaCrit.Sts2.Core.Entities.Powers.PowerType.Debuff ? -Math.Abs(pw.Amount) : pw.Amount);
        }
        foreach (var potion in r.Player.Potions) Val("potion:" + potion.Id.Entry, 1);
        bool fixedHp = EnemyHpNotMonotone.Contains(r.Snapshot.EncounterId);
        foreach (var e in r.State!.Enemies)
        {
            Add($"{e.CombatId}:{e.IsAlive}:{e.Monster?.NextMove.Id}");
            if (e.Monster is MegaCrit.Sts2.Core.Models.Monsters.Aeonglass ag) Add(ag.WitherUpgradeCount);
            if (!e.IsAlive) { if (!fixedHp) Val($"dead:{e.CombatId}", 1); continue; }
            if (fixedHp) { Add($"{e.CurrentHp}+{e.Block}/{e.MaxHp}"); }
            else { Val($"ehp:{e.CombatId}", -e.CurrentHp); Val($"eblk:{e.CombatId}", -e.Block); }
            foreach (var pw in e.Powers)
                Val($"en:{e.CombatId}:{pw.Id.Entry}", pw.TypeForCurrentAmount == MegaCrit.Sts2.Core.Entities.Powers.PowerType.Debuff ? Math.Abs(pw.Amount) : -pw.Amount);
        }
        return (((long)h.ToHashCode() << 32) | (uint)h2.ToHashCode(), v);
    }

    /// <summary>Put a state into its cell. Without EXPLORE_PARETO the cell keeps only its highest score.</summary>
    void Put(Cell cell, Entry n)
    {
        _filed++;
        if (!Pareto)
        {
            if (cell.States.Count == 0) cell.States.Add(n);
            else if (n.Score > cell.States[0].Score) { n.Chosen = cell.States[0].Chosen; cell.States[0] = n; }
            return;
        }
        // an enemy that is dead has no ehp key; give the comparison a floor so "dead" beats any HP left
        foreach (var x in cell.States)
            if (x.Hidden == n.Hidden && AtLeast(x.Values, n.Values)) { _exactDropped++; return; }
        _exactDropped += cell.States.RemoveAll(x => x.Hidden == n.Hidden && AtLeast(n.Values, x.Values));
        cell.States.Add(n);
        foreach (var x in cell.States) x.Weak = cell.States.Any(y => !ReferenceEquals(x, y) && AtLeast(y.Values, x.Values) && !AtLeast(x.Values, y.Values));
        if (n.Weak) _weakFiled++;
        if (cell.States.Count > FrontCap)
            cell.States.Remove(cell.States.OrderByDescending(x => x.Weak).ThenBy(x => x.Score).First());
    }

    Entry Choose(Cell cell)
    {
        if (cell.States.Count == 1) return cell.States[0];
        var w = cell.States.Select(e => (e.Weak ? 0.25 : 1.0) / Math.Sqrt(1 + e.Chosen)).ToArray();
        double u = _rng.NextDouble() * w.Sum(); int k = 0;
        for (; k < w.Length - 1; k++) { u -= w[k]; if (u <= 0) break; }
        return cell.States[k];
    }

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        var start = s.Snapshot;
        if (_gaveUp && (_plan == null || _plan.Actions.Count <= start.Actions.Count || !IsPrefix(start, _plan)))
        {
            var r0 = await CombatSession.Restore(start);
            if (!r0.IsOver && r0.Decision == DecisionKind.Play) await r0.Step(new EndTurn());
            else if (!r0.IsOver) await r0.Step(r0.LegalActions()[0]);
            return r0;
        }
        if (_plan == null || _plan.Actions.Count <= start.Actions.Count || !IsPrefix(start, _plan)) _plan = await Search(s);
        var acts = _plan.Actions;
        int i = start.Actions.Count;
        while (i < acts.Count && acts[i] is not EndTurn) i++;
        int stop = Math.Min(acts.Count, i + 1);
        bool endsTurn = stop > start.Actions.Count && acts[stop - 1] is EndTurn;
        var r = await CombatSession.Restore(new CombatSnapshot(start.BaseRun, start.EncounterId, acts.Take(stop).ToImmutableList()));
        if (!r.IsOver && stop >= acts.Count && !endsTurn && r.Decision == DecisionKind.Play) await r.Step(new EndTurn());
        if (!r.IsOver && r.Decision == DecisionKind.CardSelect && r.Snapshot.Actions.Count <= start.Actions.Count) await r.Step(r.LegalActions()[0]);
        return r;
    }

    static bool IsPrefix(CombatSnapshot a, CombatSnapshot b)
    {
        if (a.Actions.Count > b.Actions.Count || !ReferenceEquals(a.BaseRun, b.BaseRun) && !a.BaseRun.AsSpan().SequenceEqual(b.BaseRun)) return false;
        for (int i = 0; i < a.Actions.Count; i++) if (!Equals(a.Actions[i], b.Actions[i])) return false;
        return true;
    }

    static int Pw(MegaCrit.Sts2.Core.Entities.Creatures.Creature c, string id) => c.Powers.Where(p => p.Id.Entry == id).Sum(p => p.Amount);

    /// <summary>Cell key and in-cell score of a player-turn start.</summary>
    static (string key, double score, double progress, int turn, int hp) Describe(CombatSession r)
    {
        var p = r.Player.Creature;
        var pcs = r.Player.PlayerCombatState!;
        int turn = pcs.TurnNumber;
        var enemies = r.State!.Enemies.ToList();
        double emax = enemies.Sum(e => Pool(e).total), ehp = enemies.Sum(e => Pool(e).left);
        int junk = pcs.Hand.Cards.Concat(pcs.DrawPile.Cards).Concat(pcs.DiscardPile.Cards).Count(c => c.Type is CardType.Status or CardType.Curse);
        // Aeonglass: a Wither every 6 cards played; the counter left before the next one is part of the cell
        int witherLeft = p.Powers.OfType<WitheringPresencePower>().Select(w => w.DisplayAmount).FirstOrDefault(-1);
        var key = string.Join("|",
            turn, Math.Min(10, p.CurrentHp * 10 / Math.Max(1, p.MaxHp)),
            string.Join(",", enemies.Select(e => (e.IsAlive ? Math.Min(10, e.CurrentHp * 10 / Math.Max(1, e.MaxHp)) : -1) + "p" + Pool(e).phase)),
            Math.Min(12, junk), witherLeft, Math.Clamp(Pw(p, "STRENGTH_POWER"), -5, 20), Math.Clamp(Pw(p, "DEXTERITY_POWER"), -5, 20),
            Math.Min(30, enemies.Where(e => e.IsAlive).Sum(e => Math.Max(0, Pw(e, "STRENGTH_POWER"))) / 2),
            r.Player.Potions.Count());
        double score = p.CurrentHp + 8 * r.Player.Potions.Count() - 0.05 * ehp + p.Block * 0.1;
        return (key, score, 1 - ehp / Math.Max(1, emax), turn, p.CurrentHp);
    }

    /// <summary>HP an enemy still has to lose, over all its forms. Test Subject revives twice (first, second, third form
    /// HP); its current form is told by its max HP. Other enemies: one form.</summary>
    static (double left, double total, int phase) Pool(MegaCrit.Sts2.Core.Entities.Creatures.Creature e)
    {
        int hp = e.IsAlive ? e.CurrentHp : 0;
        if (e.Monster is MegaCrit.Sts2.Core.Models.Monsters.TestSubject ts)
        {
            int[] forms = [ts.FirstFormHp, ts.SecondFormHp, ts.ThirdFormHp];
            int phase = Math.Max(0, Array.IndexOf(forms, e.MaxHp));
            double left = hp + forms.Skip(phase + 1).Sum();
            return (left, forms.Sum(), phase);
        }
        return (hp, Math.Max(1, e.MaxHp), 0);
    }

    async Task<CombatSnapshot> Search(CombatSession s)
    {
        var sw = Stopwatch.StartNew();
        var root = s.Snapshot;
        var archive = new Dictionary<string, Cell>();
        var cells = new List<Cell>();
        var r0 = await CombatSession.Restore(root);
        void File(CombatSession r)
        {
            var (key, score, prog, turn, hp) = Describe(r);
            if (!archive.TryGetValue(key, out var c)) { c = new Cell { Progress = prog, Turn = turn }; archive[key] = c; cells.Add(c); }
            var n = new Entry { Snap = r.Snapshot, Score = score, Hp = hp };
            if (Pareto) (n.Hidden, n.Values) = Compare(r);
            Put(c, n);
        }
        if (r0.Decision == DecisionKind.Play) File(r0);
        else { var c0 = new Cell(); c0.States.Add(new Entry { Snap = root }); cells.Add(c0); }
        int rootPotions = r0.Player.Potions.Count();

        CombatSnapshot? bestWin = null; int bestWinHp = -1, bestWinPotions = 0; double bestWinValue = double.MinValue, firstWin = -1;
        long iters = 0; double nextTrace = 30;
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            // after a win: keep looking a little longer (25% of the time spent so far) for one with more HP
            if (firstWin >= 0 && sw.Elapsed.TotalSeconds > (WinScore ? Math.Max(firstWin * 2, firstWin + 120) : firstWin * 1.25 + 30)) break;
            iters++;
            // pick a cell: rarely chosen x far progressed (squared) x a little for later turns
            double total = 0;
            var w = new double[cells.Count];
            for (int k = 0; k < cells.Count; k++)
                total += w[k] = (0.2 + cells[k].Progress * cells[k].Progress) / Math.Sqrt(1 + cells[k].Chosen) * (1 + 0.02 * cells[k].Turn);
            double u = _rng.NextDouble() * total; int ci = 0;
            for (; ci < cells.Count - 1; ci++) { u -= w[ci]; if (u <= 0) break; }
            var cell = cells[ci]; cell.Chosen++;
            var entry = Choose(cell); entry.Chosen++;

            var r = await CombatSession.Restore(entry.Snap);
            double temp = _rng.NextDouble() < 0.5 ? 1.0 : _rng.NextDouble() < 0.5 ? 0.6 : 1.8, eps = 0.15 + 0.2 * _rng.NextDouble();
            int turns = _rng.NextDouble() < 0.3 ? 2 : 1;
            for (int t = 0; t < turns && !r.IsOver; t++)
            {
                for (int g = 0; g < 60 && !r.IsOver; g++)
                {
                    var cands = r.LegalActions();
                    if (cands.Count == 0) break;
                    SimAction a = cands[Pick(r, cands, temp, eps)];
                    await r.Step(a);
                    if (a is EndTurn) break;
                }
                for (int g = 0; g < 20 && !r.IsOver && r.Decision != DecisionKind.Play; g++)
                {
                    var c = r.LegalActions(); await r.Step(c[_rng.Next(c.Count)]);
                }
                if (r.IsOver) break;
                if (r.Player.PlayerCombatState!.TurnNumber > 45) break;
                File(r);
            }
            if (r.IsOver && r.Won)
            {
                int hpLeft = r.Player.Creature.CurrentHp, used = Math.Max(0, rootPotions - r.Player.Potions.Count());
                double value = WinScore ? hpLeft - PotionHp * used : hpLeft;
                if (value > bestWinValue) { bestWin = r.Snapshot; bestWinValue = value; bestWinHp = hpLeft; bestWinPotions = used; }
                if (firstWin < 0) firstWin = sw.Elapsed.TotalSeconds;
            }
            if (Trace && sw.Elapsed.TotalSeconds > nextTrace)
            {
                nextTrace += 60;
                var far = cells.OrderByDescending(c => c.Progress).First();
                Console.Error.WriteLine($"XTRACE sec {sw.Elapsed.TotalSeconds:F0} iters {iters} cells {cells.Count} best progress {far.Progress:F2} (turn {far.Turn}, hp {far.Hp}) maxTurn {cells.Max(c => c.Turn)} win {(bestWin != null ? bestWinHp : -1)}");
            }
        }
        var best = cells.OrderByDescending(c => c.Progress).ThenByDescending(c => c.Hp).First();
        Console.WriteLine("XSTAT " + System.Text.Json.JsonSerializer.Serialize(new
        {
            enc = root.EncounterId, won = bestWin != null, hp = bestWinHp, potionsUsed = bestWinPotions, rootPotions, pareto = Pareto, winScore = WinScore,
            filed = _filed, exactDropped = _exactDropped, weakKept = _weakFiled, states = cells.Sum(c => c.States.Count), firstWinSec = Math.Round(firstWin), sec = Math.Round(sw.Elapsed.TotalSeconds),
            iters, cells = cells.Count, maxTurn = cells.Max(c => c.Turn), bestProgress = Math.Round(best.Progress, 3), bestProgressTurn = best.Turn, bestProgressHp = best.Hp,
        }));
        if (bestWin != null) return bestWin;
        _gaveUp = true;
        return best.States.OrderByDescending(e => e.Hp).First().Snap;
    }

    int Pick(CombatSession r, IReadOnlyList<SimAction> cands, double temp, double eps)
    {
        if (policy == null || _rng.NextDouble() < eps) return _rng.Next(cands.Count);
        var x = Learning.OnnxModel.Featurize(r, cands);
        if (x == null) return _rng.Next(cands.Count);
        var logits = policy.Run(x).Logits;
        int n = Math.Min(cands.Count, Learning.Featurizer.Cands);
        double max = double.NegativeInfinity;
        for (int i = 0; i < n; i++) max = Math.Max(max, logits[i] / temp);
        var pr = new double[n]; double sum = 0;
        for (int i = 0; i < n; i++) { pr[i] = Math.Exp(logits[i] / temp - max); sum += pr[i]; }
        double u = _rng.NextDouble() * sum; int k = 0;
        for (; k < n - 1; k++) { u -= pr[k]; if (u <= 0) break; }
        return k;
    }
}
