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
        using (var w = new Utf8JsonWriter(ms)) EncoderSession.WriteState(w, s, cands);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose() => _out.Dispose();
}

/// <summary>
/// Combat bot for joint run+combat training: samples from the combat net and records every decision (state, choice,
/// behaviour log-prob, immediate potion cost) in the SelfPlay line format; each combat is written when it ends.
/// </summary>
public sealed class RecordingNetBot(OnnxModel model, StreamWriter output, double temperature = 1.0, int seed = 0, string tag = "run") : ICombatBot
{
    readonly Random _rng = new(seed);
    readonly List<string> _lines = [];
    CombatSession? _current;
    int _hp0, _combatNo;
    public string Name => "netrec";
    public int Combats, Decisions;

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        if (!ReferenceEquals(s, _current)) { _current = s; _lines.Clear(); _hp0 = s.Player.Creature.CurrentHp; }
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        for (int guard = 0; guard < 200 && !s.IsOver; guard++)
        {
            var cands = s.LegalActions();
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms)) EncoderSession.WriteState(w, s, cands);
            string stateJson = Encoding.UTF8.GetString(ms.ToArray());
            using var doc = JsonDocument.Parse(stateJson);
            var x = new Featurizer.Sample();
            SimAction a;
            if (!Featurizer.Fill(doc.RootElement, x)) a = cands.FirstOrDefault(c => c is EndTurn) ?? cands[0];
            else
            {
                var logits = model.Run(x).Logits;
                int n = Math.Min(cands.Count, Featurizer.Cands);
                double max = double.NegativeInfinity;
                for (int i = 0; i < n; i++) max = Math.Max(max, logits[i] / temperature);
                var p = new double[n];
                double sum = 0;
                for (int i = 0; i < n; i++) { p[i] = Math.Exp(logits[i] / temperature - max); sum += p[i]; }
                double u = _rng.NextDouble() * sum;
                int k = 0;
                for (; k < n - 1; k++) { u -= p[k]; if (u <= 0) break; }
                a = cands[k];
                double r = Reward.Immediate(s, a);
                _lines.Add($"\"a\":{k},\"lp\":{Math.Log(p[k] / sum).ToString("R", inv)},\"r\":{r.ToString("R", inv)},\"s\":{stateJson}");
            }
            await s.Step(a);
            if (a is EndTurn) break;
        }
        if (s.IsOver) Finish(s);
        return s;
    }

    void Finish(CombatSession s)
    {
        bool won = s.Won;
        int hpEnd = won ? s.Player.Creature.CurrentHp : 0;
        string cid = $"{tag}#{seed}.{_combatNo++}";
        var head = $"{{\"cid\":{JsonSerializer.Serialize(cid)},\"split\":\"train\",\"won\":{(won ? 1 : 0)},\"hp0\":{_hp0},\"hpEnd\":{hpEnd},\"maxHp\":{s.Player.Creature.MaxHp},\"n\":{_lines.Count},";
        for (int i = 0; i < _lines.Count; i++) output.WriteLine(head + $"\"t\":{i}," + _lines[i] + "}");
        output.Flush();
        Combats++; Decisions += _lines.Count;
        _lines.Clear();
        _current = null;
    }
}
