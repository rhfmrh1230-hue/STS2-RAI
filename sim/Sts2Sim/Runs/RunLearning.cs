using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.TestSupport;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Sts2Sim.Bots;
using Sts2Sim.Learning;

namespace Sts2Sim.Runs;

public enum RunDecision { Map = 0, CardReward = 1, Rest = 2, Event = 3, Shop = 4, DeckSelect = 5 }

/// <summary>
/// Run-level tensors (state + candidate options). One token space for everything a candidate can be:
/// cards, relics, potions, room types, rest options, event options (hashed), and special tokens.
/// </summary>
public static class RunFeatures
{
    public const int G = 24, Deck = 64, RelicN = 40, PotionN = 5, Cands = 32, CandF = 8;
    static readonly int CardBase = 0, RelicBase = Vocab.Cards.Count + 1, PotionBase = RelicBase + Vocab.Relics.Count + 1,
        RoomBase = PotionBase + Vocab.Potions.Count + 1, RestBase = RoomBase + 16, SpecialBase = RestBase + 32, EventBase = SpecialBase + 16;
    public const int EventBuckets = 2048;
    static readonly int EncounterBase = EventBase + EventBuckets + 1;
    public static int TokenCount => EncounterBase + Vocab.Encounters.Count + 1;
    public static int EncounterTok(string id) => EncounterBase + Vocab.Encounters.GetValueOrDefault(id);
    /// <summary>The last two "relic" bag slots carry public context tokens: this act's boss(es), revealed at act start.</summary>
    public const int ContextSlots = 2;
    public const int SkipToken = 1, LeaveToken = 2, ProceedToken = 3;

    public static int CardTok(string id) => CardBase + Vocab.Card(id);
    public static int RelicTok(string id) => RelicBase + Vocab.Relics.GetValueOrDefault(id);
    public static int PotionTok(string id) => PotionBase + Vocab.Potions.GetValueOrDefault(id);
    public static int RoomTok(MapPointType t) => RoomBase + 1 + (int)t;
    public static int RestTok(string id) => RestBase + 1 + (int)((uint)StableHash(id) % 30);
    public static int SpecialTok(int k) => SpecialBase + k;
    public static int EventTok(string key) => EventBase + 1 + (int)((uint)StableHash(key) % EventBuckets);
    /// <summary>Ancient options are relics: the relic token when the key is a relic id, else a hashed event token.</summary>
    public static int AncientTok(string key) => Vocab.Relics.ContainsKey(key) ? RelicTok(key) : EventTok("ANCIENT|" + key);

    static int StableHash(string s) { unchecked { int h = 23; foreach (var c in s) h = h * 31 + c; return h; } }

    public sealed class Sample
    {
        public readonly float[] G = new float[RunFeatures.G];
        public readonly long[] Ch = new long[1];
        public readonly long[] DeckC = new long[Deck];
        public readonly float[] DeckN = new float[Deck * 2];      // count, upgraded count
        public readonly long[] Relics = new long[RelicN];
        public readonly long[] Potions = new long[PotionN];
        public readonly long[] CandTok = new long[Cands];
        public readonly float[] CandF = new float[Cands * RunFeatures.CandF];
        public readonly float[] CandMask = new float[Cands];
        public int NCands;
    }

    public static Sample State(RunSession r, RunDecision kind, int promptMin = 0, int promptMax = 0)
    {
        var x = new Sample();
        var p = r.Player;
        var c = p.Creature;
        double[] g =
        [
            c.CurrentHp / 100.0, c.MaxHp / 100.0, c.CurrentHp / (double)Math.Max(1, c.MaxHp), p.Gold / 300.0,
            r.Run.CurrentActIndex / 3.0, r.Run.TotalFloor / 50.0, r.Run.ActFloor / 17.0, r.Run.AscensionLevel / 10.0,
            p.Deck.Cards.Count / 40.0, p.Potions.Count() / 5.0, p.PotionSlots.Count / 5.0, p.Relics.Count / 20.0,
            promptMin / 5.0, promptMax / 5.0, p.Deck.Cards.Count(k => k.CurrentUpgradeLevel > 0) / 20.0,
            p.Deck.Cards.Count(k => k.Type == CardType.Attack) / 20.0, p.Deck.Cards.Count(k => k.Type == CardType.Skill) / 20.0,
            p.Deck.Cards.Count(k => k.Type == CardType.Power) / 10.0,
        ];
        for (int i = 0; i < g.Length; i++) x.G[i] = (float)Math.Clamp(g[i], -10, 10);
        x.G[18 + (int)kind] = 1; // decision kind one-hot (6)
        x.Ch[0] = Vocab.Characters.GetValueOrDefault(p.Character.Id.Entry);
        int d = 0;
        foreach (var grp in p.Deck.Cards.GroupBy(k => k.Id.Entry))
        {
            if (d >= Deck) break;
            x.DeckC[d] = CardTok(grp.Key);
            x.DeckN[d * 2] = grp.Count() / 3f;
            x.DeckN[d * 2 + 1] = grp.Count(k => k.CurrentUpgradeLevel > 0) / 3f;
            d++;
        }
        int ri = 0;
        foreach (var rel in p.Relics) { if (ri >= RelicN - ContextSlots) break; x.Relics[ri++] = RelicTok(rel.Id.Entry); }
        var act = r.Run.Act;
        if (act?.BossEncounter is { } boss) x.Relics[RelicN - 2] = EncounterTok(boss.Id.Entry);
        if (act?.SecondBossEncounter is { } boss2) x.Relics[RelicN - 1] = EncounterTok(boss2.Id.Entry);
        int pi = 0;
        foreach (var pot in p.PotionSlots) { if (pi >= PotionN) break; x.Potions[pi++] = pot == null ? 0 : PotionTok(pot.Id.Entry); }
        return x;
    }

    public static void AddCand(Sample x, int token, params float[] f)
    {
        if (x.NCands >= Cands) return;
        x.CandTok[x.NCands] = token;
        for (int i = 0; i < Math.Min(f.Length, CandF); i++) x.CandF[x.NCands * CandF + i] = Math.Clamp(f[i], -10, 10);
        x.CandMask[x.NCands] = 1;
        x.NCands++;
    }

    /// <summary>Room-type counts reachable within the next few floors from a map point (normalized).</summary>
    public static float[] PathStats(MapPoint start, int depth = 5)
    {
        var counts = new Dictionary<MapPointType, int>();
        var frontier = new HashSet<MapPoint> { start };
        for (int k = 0; k < depth && frontier.Count > 0; k++)
        {
            foreach (var mp in frontier) counts[mp.PointType] = counts.GetValueOrDefault(mp.PointType) + 1;
            frontier = frontier.SelectMany(m => m.Children).ToHashSet();
        }
        float total = Math.Max(1, counts.Values.Sum());
        float F(MapPointType t) => counts.GetValueOrDefault(t) / total;
        return [F(MapPointType.Elite), F(MapPointType.RestSite), F(MapPointType.Shop), F(MapPointType.Unknown), F(MapPointType.Monster), F(MapPointType.Treasure)];
    }

    public static void WriteJson(Utf8JsonWriter w, Sample x)
    {
        void F(string n, float[] a) { w.WriteStartArray(n); foreach (var v in a) w.WriteNumberValue(MathF.Round(v, 4)); w.WriteEndArray(); }
        void I(string n, long[] a) { w.WriteStartArray(n); foreach (var v in a) w.WriteNumberValue(v); w.WriteEndArray(); }
        F("g", x.G); I("ch", x.Ch); I("deck_c", x.DeckC); F("deck_n", x.DeckN); I("relics", x.Relics); I("potions", x.Potions);
        I("cand_tok", x.CandTok); F("cand_f", x.CandF); F("cand_mask", x.CandMask);
    }
}

/// <summary>ONNX run-level policy/value net (ml/run_model.py).</summary>
public sealed class RunModel : IDisposable
{
    readonly InferenceSession _s;
    public RunModel(string path) => _s = new InferenceSession(path, new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 });

    public (float[] logits, float value) Run(RunFeatures.Sample x)
    {
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("g", new DenseTensor<float>(x.G, [1, RunFeatures.G])),
            NamedOnnxValue.CreateFromTensor("ch", new DenseTensor<long>(x.Ch, [1, 1])),
            NamedOnnxValue.CreateFromTensor("deck_c", new DenseTensor<long>(x.DeckC, [1, RunFeatures.Deck])),
            NamedOnnxValue.CreateFromTensor("deck_n", new DenseTensor<float>(x.DeckN, [1, RunFeatures.Deck, 2])),
            NamedOnnxValue.CreateFromTensor("relics", new DenseTensor<long>(x.Relics, [1, RunFeatures.RelicN])),
            NamedOnnxValue.CreateFromTensor("potions", new DenseTensor<long>(x.Potions, [1, RunFeatures.PotionN])),
            NamedOnnxValue.CreateFromTensor("cand_tok", new DenseTensor<long>(x.CandTok, [1, RunFeatures.Cands])),
            NamedOnnxValue.CreateFromTensor("cand_f", new DenseTensor<float>(x.CandF, [1, RunFeatures.Cands, RunFeatures.CandF])),
            NamedOnnxValue.CreateFromTensor("cand_mask", new DenseTensor<float>(x.CandMask, [1, RunFeatures.Cands])),
        };
        using var res = _s.Run(inputs);
        var arr = res.ToArray();
        return (arr[0].AsTensor<float>().ToArray(), arr[1].AsTensor<float>().GetValue(0));
    }

    public void Dispose() => _s.Dispose();
}

/// <summary>
/// Learned out-of-combat policy. Every decision is scored by the run net (or uniformly at random if no model yet);
/// with <paramref name="temperature"/> > 0 actions are sampled and (state, choice, log-prob) is recorded for PPO.
/// </summary>
public sealed class NetRunPolicy(ICombatBot combat, RunModel? model, double temperature, int seed) : IRunPolicy
{
    readonly Random _rng = new(seed);
    readonly SimpleRunPolicy _fallback = new(combat, seed);
    public ICombatBot Combat => combat;
    public readonly List<string> Records = [];
    /// <summary>Called at every card-reward screen with the offered cards and the run-net input (teacher data dumps).</summary>
    public Action<RunSession, IReadOnlyList<CardModel>, RunFeatures.Sample>? RewardSink;
    public int Decisions;
    /// <summary>
    /// Called at every decision with 2+ candidates: (decision ordinal = <see cref="Decisions"/> - 1, input, policy's pick,
    /// logits) -> the pick to play. Used by the same-seed choice teacher to record decision points and force alternatives.
    /// </summary>
    public Func<int, RunFeatures.Sample, int, double[], int>? Hook;

    int Decide(RunSession r, RunFeatures.Sample x)
    {
        Decisions++;
        int n = x.NCands;
        if (n <= 1) return 0;
        int pickOverride(int p0, double[] lg) => Hook == null ? p0 : Math.Clamp(Hook(Decisions - 1, x, p0, lg), 0, n - 1);
        double[] logits;
        if (model == null) logits = new double[n];
        else logits = model.Run(x).logits.Take(n).Select(v => (double)v).ToArray();
        int pick;
        double lp;
        if (temperature <= 0)
        {
            pick = pickOverride(Array.IndexOf(logits, logits.Max()), logits);
            lp = 0;
        }
        else
        {
            double max = logits.Max() / temperature, sum = 0;
            var p = logits.Select(l => Math.Exp(l / temperature - max)).ToArray();
            sum = p.Sum();
            double u = _rng.NextDouble() * sum;
            pick = 0;
            for (; pick < n - 1; pick++) { u -= p[pick]; if (u <= 0) break; }
            lp = Math.Log(p[pick] / sum);
        }
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("a", pick);
            w.WriteNumber("lp", Math.Round(lp, 6));
            w.WriteNumber("floor", r.Run.TotalFloor);
            RunFeatures.WriteJson(w, x);
            w.WriteEndObject();
        }
        Records.Add(Encoding.UTF8.GetString(ms.ToArray()));
        return pick;
    }

    public MapPoint ChooseMapPoint(RunSession r, IReadOnlyList<MapPoint> options)
    {
        var x = RunFeatures.State(r, RunDecision.Map);
        foreach (var o in options.Take(RunFeatures.Cands)) RunFeatures.AddCand(x, RunFeatures.RoomTok(o.PointType), RunFeatures.PathStats(o));
        return options[Decide(r, x)];
    }

    public int ChooseEventOption(RunSession r, EventModel ev, IReadOnlyList<EventOption> options)
    {
        var x = RunFeatures.State(r, RunDecision.Event);
        foreach (var o in options.Take(RunFeatures.Cands))
            RunFeatures.AddCand(x, o.Relic != null ? RunFeatures.RelicTok(o.Relic.Id.Entry) : RunFeatures.EventTok(ev.Id.Entry + "|" + o.TextKey), o.IsProceed ? 1 : 0, o.WillKillPlayer?.Invoke(r.Player) == true ? 1 : 0,
                o.Relic != null ? 1 : 0);
        return Decide(r, x);
    }

    public int ChooseRestOption(RunSession r, IReadOnlyList<RestSiteOption> options)
    {
        var x = RunFeatures.State(r, RunDecision.Rest);
        foreach (var o in options.Take(RunFeatures.Cands)) RunFeatures.AddCand(x, RunFeatures.RestTok(o.OptionId));
        return Decide(r, x);
    }

    public CardRewardSelection ChooseCardReward(RunSession r, IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
    {
        if (options.Count == 0) return default;
        var x = RunFeatures.State(r, RunDecision.CardReward);
        foreach (var o in options.Take(RunFeatures.Cands - 1))
            RunFeatures.AddCand(x, RunFeatures.CardTok(o.Card.Id.Entry), o.Card.CurrentUpgradeLevel, (int)o.Card.Rarity / 5f);
        RunFeatures.AddCand(x, RunFeatures.SpecialTok(RunFeatures.SkipToken));
        RewardSink?.Invoke(r, options.Take(RunFeatures.Cands - 1).Select(o => o.Card).ToList(), x);
        int k = Decide(r, x);
        return k < Math.Min(options.Count, RunFeatures.Cands - 1) ? new CardRewardSelection { card = options[k].Card } : default;
    }

    public IReadOnlyList<int> ChooseCards(RunSession r, IReadOnlyList<CardModel> options, int min, int max)
    {
        // one card at a time (most prompts are pick-1: upgrade, remove, transform, enchant)
        int want = Math.Clamp(Math.Max(min, Math.Min(max, 1)), 0, options.Count);
        if (want == 0) return [];
        if (want > 1 || options.Count > RunFeatures.Cands) return _fallback.ChooseCards(r, options, min, max);
        var x = RunFeatures.State(r, RunDecision.DeckSelect, min, max);
        foreach (var o in options) RunFeatures.AddCand(x, RunFeatures.CardTok(o.Id.Entry), o.CurrentUpgradeLevel, (int)o.Type / 5f);
        return [Decide(r, x)];
    }

    public bool TakeReward(RunSession r, MegaCrit.Sts2.Core.Rewards.Reward reward) => _fallback.TakeReward(r, reward);

    public MerchantEntry? ChoosePurchase(RunSession r, IReadOnlyList<MerchantEntry> affordable)
    {
        var usable = affordable.Where(e => e is not MerchantPotionEntry || r.Player.HasOpenPotionSlots).Take(RunFeatures.Cands - 1).ToList();
        if (usable.Count == 0) return null;
        var x = RunFeatures.State(r, RunDecision.Shop);
        foreach (var e in usable)
        {
            int tok = e switch
            {
                MerchantCardEntry c => RunFeatures.CardTok(c.CreationResult?.Card?.Id.Entry ?? ""),
                MerchantRelicEntry rl => RunFeatures.RelicTok(rl.Model?.Id.Entry ?? ""),
                MerchantPotionEntry pt => RunFeatures.PotionTok(pt.Model?.Id.Entry ?? ""),
                _ => RunFeatures.SpecialTok(4), // card removal
            };
            RunFeatures.AddCand(x, tok, e.Cost / 150f, e.Cost / (float)Math.Max(1, r.Player.Gold));
        }
        RunFeatures.AddCand(x, RunFeatures.SpecialTok(RunFeatures.LeaveToken));
        int k = Decide(r, x);
        return k < usable.Count ? usable[k] : null;
    }

    /// <summary>Write this run's decisions with its outcome to a JSONL stream.</summary>
    public void Flush(StreamWriter w, RunResult res, string runId)
    {
        double ret = res.Floor / 50.0 + (res.Won ? 1.0 : 0.0);
        foreach (var rec in Records)
            w.WriteLine($"{{\"run\":{JsonSerializer.Serialize(runId)},\"ret\":{ret.ToString("R", System.Globalization.CultureInfo.InvariantCulture)},\"won\":{(res.Won ? 1 : 0)},\"final\":{res.Floor}," + rec[1..]);
        w.Flush();
        Records.Clear();
    }
}
