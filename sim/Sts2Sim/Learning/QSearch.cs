using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Rooms;
using Sts2Sim.Bots;

namespace Sts2Sim.Learning;

/// <summary>Reward definition shared by search, self-play records and training.</summary>
public static class Reward
{
    /// <summary>Terminal reward: won * (1 + 0.5 * hp fraction).</summary>
    public static double Terminal(CombatSession s) => s.Won ? 1 + 0.5 * s.Player.Creature.CurrentHp / (double)Math.Max(1, s.Player.Creature.MaxHp) : 0;

    /// <summary>Immediate cost of using a potion (a run resource): cheaper in fights that matter more.</summary>
    public static double PotionCost(RoomType room) => room switch { RoomType.Boss => 0.02, RoomType.Elite => 0.05, _ => 0.08 };

    public static double Immediate(CombatSession s, SimAction a) => a is UsePotion ? -PotionCost(s.RoomType) : 0;
}

/// <summary>
/// One-ply honest search with the network's value: Q(a) = r(a) + V(s') where s' is reached after re-randomizing hidden
/// information (Reseed) so the search never sees the real draw order or monster RNG. V = P(win) + 0.5 * E[hp fraction].
/// </summary>
public sealed class QSearch(OnnxModel model, int endTurnSamples = 2)
{
    public long Restores;

    public double Value(CombatSession s)
    {
        if (s.IsOver) return Reward.Terminal(s);
        var x = OnnxModel.Featurize(s, s.LegalActions());
        if (x == null) return 0.5;
        var o = model.Run(x);
        return o.Win + 0.5 * o.HpFrac;
    }

    /// <summary>Q for each candidate at <paramref name="snap"/>. Leaves the global game state at an arbitrary search node.</summary>
    public async Task<double[]> Evaluate(CombatSnapshot snap, IReadOnlyList<SimAction> cands, DecisionKind decision, RoomType room, Random rng)
    {
        var q = new double[cands.Count];
        for (int i = 0; i < cands.Count; i++)
        {
            int samples = cands[i] is EndTurn ? endTurnSamples : 1;
            double sum = 0;
            for (int k = 0; k < samples; k++)
            {
                var r = await CombatSession.Restore(snap);
                Restores++;
                if (decision == DecisionKind.Play) await r.Step(new Reseed((ulong)rng.NextInt64()));
                double imm = Reward.Immediate(r, cands[i]);
                await r.Step(cands[i]);
                sum += imm + Value(r);
            }
            q[i] = sum / samples;
        }
        return q;
    }

    public static double[] Softmax(double[] q, double tau)
    {
        double max = q.Max(), sum = 0;
        var p = new double[q.Length];
        for (int i = 0; i < q.Length; i++) { p[i] = Math.Exp((q[i] - max) / tau); sum += p[i]; }
        for (int i = 0; i < q.Length; i++) p[i] /= sum;
        return p;
    }
}

/// <summary>Evaluation bot: argmax over one-ply search Q (or the policy head when there is a single candidate).</summary>
public sealed class SearchBot(OnnxModel model, int seed = 0) : ICombatBot
{
    readonly QSearch _search = new(model);
    readonly Random _rng = new(seed);
    public string Name => "netsearch";

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        for (int guard = 0; guard < 200 && !s.IsOver; guard++)
        {
            var cands = s.LegalActions();
            SimAction a = cands[0];
            if (cands.Count > 1)
            {
                var snap = s.Snapshot;
                var q = await _search.Evaluate(snap, cands, s.Decision, s.RoomType, _rng);
                int best = 0;
                for (int i = 1; i < q.Length; i++) if (q[i] > q[best]) best = i;
                a = cands[best];
                s = await CombatSession.Restore(snap);
            }
            await s.Step(a);
            if (a is EndTurn) break;
        }
        return s;
    }
}

/// <summary>
/// Expert-iteration self-play: every decision is searched; the improved distribution softmax(Q/tau) is recorded as the
/// policy target ("pi"), the action is sampled from it, and step rewards ("r", potion costs) plus the outcome are kept
/// for TD(lambda) value targets.
/// </summary>
public sealed class SearchSelfPlay(OnnxModel model, string outPath, double tau = 0.03, int seed = 0) : IDisposable
{
    readonly StreamWriter _out = new(new GZipStream(File.Create(outPath), CompressionLevel.Fastest), new UTF8Encoding(false));
    readonly QSearch _search = new(model);
    readonly Random _rng = new(seed);
    public int Decisions, Combats, Failed;
    public long Restores => _search.Restores;

    public async Task<BotRunner.Result> Play(CombatScenario sc, string combatId, string split)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        CombatSession s;
        try { s = await sc.Start(); }
        catch (Exception e) { Combats++; Failed++; return new(false, 0, 0, 0, 0, 0, 0, $"start: {e.Message}"); }
        int hp0 = s.Player.Creature.CurrentHp;
        var lines = new List<string>();
        string? error = null;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        try
        {
            for (int guard = 0; !s.IsOver && guard < 2000; guard++)
            {
                var cands = s.LegalActions();
                var snap = s.Snapshot;
                string stateJson = Encode(s, cands);
                double[] pi;
                if (cands.Count == 1) pi = [1.0];
                else
                {
                    var q = await _search.Evaluate(snap, cands, s.Decision, s.RoomType, _rng);
                    pi = QSearch.Softmax(q, tau);
                    s = await CombatSession.Restore(snap);
                }
                int pick = SampleIndex(pi);
                var a = cands[pick];
                double r = Reward.Immediate(s, a);
                if (cands.Count <= Featurizer.Cands)
                    lines.Add($"\"a\":{pick},\"r\":{r.ToString("R", inv)},\"pi\":[{string.Join(",", pi.Select(p => p.ToString("0.#####", inv)))}],\"s\":{stateJson}");
                await s.Step(a);
            }
            if (!s.IsOver) error = "decision limit";
        }
        catch (Exception e) { error = $"{e.GetType().Name}: {e.Message.Split('\n')[0]}"; }

        bool won = error == null && s.Won;
        int hpEnd = won ? s.Player.Creature.CurrentHp : 0;
        if (error == null)
        {
            var head = $"{{\"cid\":{JsonSerializer.Serialize(combatId)},\"split\":\"{split}\",\"won\":{(won ? 1 : 0)},\"hp0\":{hp0},\"hpEnd\":{hpEnd},\"maxHp\":{s.Player.Creature.MaxHp},\"n\":{lines.Count},";
            for (int i = 0; i < lines.Count; i++) _out.WriteLine(head + $"\"t\":{i}," + lines[i] + "}");
            Decisions += lines.Count;
        }
        else Failed++;
        _out.Flush();
        Combats++;
        return new(won, hpEnd, s.Player.Creature.MaxHp, hp0 - hpEnd, s.Player.PlayerCombatState?.TurnNumber ?? 0, s.StepCount, sw.Elapsed.TotalMilliseconds, error);
    }

    int SampleIndex(double[] p)
    {
        double r = _rng.NextDouble();
        for (int i = 0; i < p.Length - 1; i++) { r -= p[i]; if (r <= 0) return i; }
        return p.Length - 1;
    }

    static string Encode(CombatSession s, IReadOnlyList<SimAction> cands)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) EncoderSession.WriteState(w, s, cands);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose() => _out.Dispose();
}
