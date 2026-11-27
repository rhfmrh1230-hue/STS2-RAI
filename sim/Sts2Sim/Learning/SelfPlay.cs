using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Sts2Sim.Bots;

namespace Sts2Sim.Learning;

/// <summary>
/// On-policy self-play for PPO: the network samples actions (temperature T); every decision is written with the
/// behaviour log-probability of the chosen candidate and, at the end, the combat outcome. Same line format as
/// <see cref="DataGen"/> plus "lp".
/// </summary>
public sealed class SelfPlay(OnnxModel model, string outPath, double temperature = 1.0, int seed = 0) : IDisposable
{
    readonly StreamWriter _out = new(new GZipStream(File.Create(outPath), CompressionLevel.Fastest), new UTF8Encoding(false));
    readonly Random _rng = new(seed);
    public int Decisions, Combats, Failed;

    public async Task<BotRunner.Result> Play(CombatScenario sc, string combatId, string split)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        CombatSession s;
        try { s = await sc.Start(); }
        catch (Exception e) { Combats++; Failed++; return new(false, 0, 0, 0, 0, 0, 0, $"start: {e.Message}"); }
        int hp0 = s.Player.Creature.CurrentHp;
        var lines = new List<string>();
        string? error = null;
        try
        {
            for (int guard = 0; !s.IsOver && guard < 2000; guard++)
            {
                var cands = s.LegalActions();
                string stateJson = EncodeState(s, cands);
                using var doc = JsonDocument.Parse(stateJson);
                var x = new Featurizer.Sample();
                int pick;
                double lp = 0;
                if (!Featurizer.Fill(doc.RootElement, x))
                    pick = Math.Max(0, cands.ToList().FindIndex(c => c is EndTurn));
                else
                {
                    var logits = model.Run(x).Logits;
                    int n = Math.Min(cands.Count, Featurizer.Cands);
                    (pick, lp) = Sample(logits, n);
                    lines.Add($"\"a\":{pick},\"lp\":{lp.ToString("R", System.Globalization.CultureInfo.InvariantCulture)},\"s\":{stateJson}");
                }
                await s.Step(cands[pick]);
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

    (int, double) Sample(float[] logits, int n)
    {
        double max = double.NegativeInfinity;
        for (int i = 0; i < n; i++) max = Math.Max(max, logits[i] / temperature);
        var p = new double[n];
        double sum = 0;
        for (int i = 0; i < n; i++) { p[i] = Math.Exp(logits[i] / temperature - max); sum += p[i]; }
        double r = _rng.NextDouble() * sum;
        int k = 0;
        for (; k < n - 1; k++) { r -= p[k]; if (r <= 0) break; }
        return (k, Math.Log(p[k] / sum));
    }

    static string EncodeState(CombatSession s, IReadOnlyList<SimAction> cands)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) Encoder.WriteState(w, s, cands);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose() => _out.Dispose();
}
