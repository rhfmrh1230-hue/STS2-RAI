using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Sts2Sim.Bots;

namespace Sts2Sim.Learning;

/// <summary>ONNX policy/value network exported by ml/export_onnx.py, fed by the shared <see cref="Featurizer"/>.</summary>
public sealed class OnnxModel : IDisposable
{
    readonly InferenceSession _session;

    public OnnxModel(string path)
    {
        var opts = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1, GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        _session = new InferenceSession(path, opts);
    }

    public sealed record Output(float[] Logits, float Win, float HpFrac, float Ret);

    public Output Run(Featurizer.Sample x)
    {
        var inputs = new List<NamedOnnxValue>(Featurizer.Spec.Length);
        foreach (var (name, shape, isInt) in Featurizer.Spec)
        {
            int[] dims = [1, .. shape];
            inputs.Add(isInt
                ? NamedOnnxValue.CreateFromTensor(name, new DenseTensor<long>(x.I[name], dims))
                : NamedOnnxValue.CreateFromTensor(name, new DenseTensor<float>(x.F[name], dims)));
        }
        using var res = _session.Run(inputs);
        var arr = res.ToArray();
        return new Output(arr[0].AsTensor<float>().ToArray(), arr[1].AsTensor<float>().GetValue(0), arr[2].AsTensor<float>().GetValue(0),
            arr.Length > 3 ? arr[3].AsTensor<float>().GetValue(0) : float.NaN);
    }

    /// <summary>Encode + featurize the session's current decision with the given candidates.</summary>
    public static Featurizer.Sample? Featurize(CombatSession s, IReadOnlyList<SimAction> cands)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) EncoderSession.WriteState(w, s, cands);
        using var doc = JsonDocument.Parse(ms.ToArray());
        var x = new Featurizer.Sample();
        return Featurizer.Fill(doc.RootElement, x) ? x : null;
    }

    /// <summary>Win probability of the current state (null if it can't be featurized).</summary>
    public float? Value(CombatSession s)
    {
        if (s.IsOver) return s.Won ? 1f : 0f;
        var x = Featurize(s, s.LegalActions());
        return x == null ? null : Run(x).Win;
    }

    public void Dispose() => _session.Dispose();
}

/// <summary>Plays with the network's policy head: greedy (temperature 0) or sampled.</summary>
public sealed class NetBot(OnnxModel model, double temperature = 0, int seed = 0, string name = "net") : ICombatBot
{
    readonly Random _rng = new(seed);
    public string Name => temperature > 0 ? $"{name}T{temperature}" : name;
    public long Decisions, Fallbacks;

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        for (int guard = 0; guard < 200 && !s.IsOver; guard++)
        {
            var cands = s.LegalActions();
            var a = Choose(s, cands);
            await s.Step(a);
            if (a is EndTurn) break;
        }
        return s;
    }

    public SimAction Choose(CombatSession s, IReadOnlyList<SimAction> cands)
    {
        Decisions++;
        var x = OnnxModel.Featurize(s, cands);
        if (x == null)
        {
            Fallbacks++;
            return cands.FirstOrDefault(c => c is EndTurn) ?? cands[0];
        }
        var logits = model.Run(x).Logits;
        int n = Math.Min(cands.Count, Featurizer.Cands);
        int best = 0;
        if (temperature <= 0)
        {
            for (int i = 1; i < n; i++) if (logits[i] > logits[best]) best = i;
        }
        else
        {
            double max = logits.Take(n).Max(), sum = 0;
            var p = new double[n];
            for (int i = 0; i < n; i++) { p[i] = Math.Exp((logits[i] - max) / temperature); sum += p[i]; }
            double r = _rng.NextDouble() * sum;
            for (best = 0; best < n - 1; best++) { r -= p[best]; if (r <= 0) break; }
        }
        return cands[best];
    }
}
