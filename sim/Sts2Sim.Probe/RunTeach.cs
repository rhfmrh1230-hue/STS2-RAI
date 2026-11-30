using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Sts2Sim;
using Sts2Sim.Bots;
using Sts2Sim.Runs;

/// <summary>Combat bot that can be replaced by a fresh instance (search bots keep RNG state across fights).</summary>
sealed class FreshBot(Func<ICombatBot> make) : ICombatBot
{
    ICombatBot _cur = make();
    public string Name => _cur.Name;
    public void Reset() => _cur = make();
    public Task<CombatSession> PlayTurn(CombatSession s) => _cur.PlayTurn(s);
}

static partial class Modes
{
    sealed record TeachPoint(int Ck, int Rel, string Kind, int N, string Features, int Default, double[] Logits, int Floor, int Act, string Sig);

    static string KindOf(RunSession r, Sts2Sim.Runs.RunFeatures.Sample x)
    {
        int k = 0;
        for (int i = 0; i < 6; i++) if (x.G[18 + i] > 0.5f) k = i;
        return k switch
        {
            0 => "map",
            1 => "card",
            2 => "rest",
            3 => RunManager.Instance.EventSynchronizer.GetLocalEvent() is AncientEventModel ? "ancient" : "event",
            4 => "shop",
            _ => r.Run.CurrentRoom is RestSiteRoom ? "upgrade" : "deck",
        };
    }

    /// <summary>Decision identity: candidates + the state numbers (a replay must reach the same decision). G[6] (act floor)
    /// is left out: a restored checkpoint has ActFloor 0 until the next map move sets it again.</summary>
    static string SigOf(Sts2Sim.Runs.RunFeatures.Sample x) =>
        string.Join(",", x.CandTok.Take(x.NCands)) + "|" + string.Join(",", x.G.Where((_, i) => i != 6).Select(v => MathF.Round(v, 3))) + "|" + string.Join(",", x.DeckC);

    static string FeaturesJson(Sts2Sim.Runs.RunFeatures.Sample x)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms)) { w.WriteStartObject(); Sts2Sim.Runs.RunFeatures.WriteJson(w, x); w.WriteEndObject(); }
        var s = Encoding.UTF8.GetString(ms.ToArray());
        return s[1..^1]; // without braces, to embed
    }

    static double BranchScore(RunResult res, int floor0, int horizon)
    {
        if (res.Won) return 2;
        if (res.Hp <= 0) return -1 + 0.5 * Math.Min(1.0, (res.Floor - floor0) / (double)horizon);
        return 0.5 * res.Hp / Math.Max(1, res.MaxHp) + 0.5 * Math.Min(res.Hp, 120) / 120.0;
    }

    /// <summary>
    /// Same-seed choice teacher. Plays A10 runs with the run net (greedy) + RUN_COMBAT; checkpoints before every map move
    /// (combat bot reset there, so replays from a checkpoint are deterministic). Afterwards, for up to RT_POINTS decision
    /// points per run (kind-balanced, kinds RT_KINDS), every candidate among the net's top RT_MAXCAND (always including the
    /// net's own pick) is forced from the preceding checkpoint and the run is played on for RT_HORIZON floors (or to the end
    /// of the act / death). Best-scoring candidate = label. Writes one JSONL line per point (run-net record format + kind,
    /// a = best, default, scores) to RT_OUT/teach_{iter}_{shard}_{pid}.jsonl, flushed per line. Stops between points when
    /// the file RT_STOP exists. Env: RUN_N, RUN_ASC, SP_ITER (seed base: keep away from evaluation seeds), PROBE_SHARD,
    /// RUN_MODEL, RUN_COMBAT, NET_MODEL, VALUE_MODEL.
    /// Prints RTMAIN per run, RTPOINT per point, RTMISS when a replay did not reach the same decision.
    /// </summary>
    public static async Task<int> RunTeach()
    {
        int n = EnvInt("RUN_N", 1000), asc = EnvInt("RUN_ASC", 10), iter = EnvInt("SP_ITER", 1000);
        int horizon = EnvInt("RT_HORIZON", 10), maxPoints = EnvInt("RT_POINTS", 4), maxCand = EnvInt("RT_MAXCAND", 3);
        var kinds = (Environment.GetEnvironmentVariable("RT_KINDS") ?? "card,rest,map,ancient,upgrade,shop,event").Split(',').ToHashSet();
        string? stop = Environment.GetEnvironmentVariable("RT_STOP");
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        string combatName = Environment.GetEnvironmentVariable("RUN_COMBAT") ?? "oracle10fnv";
        using var runModel = new RunModel(Environment.GetEnvironmentVariable("RUN_MODEL") ?? throw new ArgumentException("RUN_MODEL"));
        var outDir = Directory.CreateDirectory(Environment.GetEnvironmentVariable("RT_OUT") ?? throw new ArgumentException("RT_OUT")).FullName;
        using var outW = new StreamWriter(Path.Combine(outDir, $"teach_{iter}_{shard[0]}_{Environment.ProcessId}.jsonl"));
        // every decision state of the main pass with how that run turned out (data for act-clear / run-win prediction);
        // kept in a subdirectory so the teacher-label readers (*.jsonl in RT_OUT) do not pick it up
        var stateDir = Directory.CreateDirectory(Path.Combine(outDir, "states")).FullName;
        using var stateW = new StreamWriter(Path.Combine(stateDir, $"states_{iter}_{shard[0]}_{Environment.ProcessId}.jsonl"));
        var chars = ModelDb.AllCharacters.Select(c => c.Id.Entry).ToList();
        bool Stopped() => stop != null && File.Exists(stop);
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        for (int i = 0; i < n && !Stopped(); i++)
        {
            int gi = i * shard[1] + shard[0];
            string ch = chars[(gi + iter) % chars.Count], seed = $"RT{iter}_{gi}";
            int polSeed = iter * 100003 + gi;
            var sw = Stopwatch.StartNew();

            // ---- main pass: record checkpoints and decision points
            var bot = new FreshBot(() => MakeBot(combatName));
            var pol = new NetRunPolicy(bot, runModel, 0, polSeed);
            var ckpts = new List<(byte[] bytes, int dec)>();
            var points = new List<TeachPoint>();
            RunSession? rs = null;
            pol.Hook = (ord, x, p0, lg) =>
            {
                int ck = ckpts.Count - 1;
                points.Add(new TeachPoint(ck, ord - (ck >= 0 ? ckpts[ck].dec : 0), KindOf(rs!, x), x.NCands, FeaturesJson(x), p0, lg,
                    rs!.Run.TotalFloor, rs.Run.CurrentActIndex, SigOf(x)));
                return p0;
            };
            rs = RunSession.Create(ch, asc, seed, pol);
            rs.SnapshotCombats = true;
            rs.NativeCombat = new Sts2Sim.Learning.NetBot(NetModel());
            rs.CheckpointSink = (r, b) => { ckpts.Add((b, pol.Decisions)); bot.Reset(); };
            var main = await rs.Play();
            rs.Dispose();
            Console.WriteLine("RTMAIN " + JsonSerializer.Serialize(new { run = gi, iter, character = ch, main.Won, main.Floor, main.Act, main.KilledBy, main.Error,
                points = points.Count, ms = Math.Round(main.Ms) }));
            if (main.Error != null) continue;
            foreach (var p in points)
            {
                // RunResult.Act is 1-based, TeachPoint.Act is 0-based
                bool actCleared = main.Won || main.Act > p.Act + 1;
                stateW.WriteLine($"{{\"run\":\"rt{iter}_{gi}\",\"character\":\"{ch}\",\"asc\":{asc},\"kind\":\"{p.Kind}\",\"floor\":{p.Floor},\"act\":{p.Act + 1}," +
                                 $"\"pick\":{p.Default},\"actCleared\":{(actCleared ? 1 : 0)},\"won\":{(main.Won ? 1 : 0)},\"final\":{main.Floor},{p.Features}}}");
            }
            stateW.Flush();

            // ---- choose decision points: kind-balanced random
            var rng = new Random(polSeed);
            var byKind = points.Where(p => kinds.Contains(p.Kind) && p.N >= 2).GroupBy(p => p.Kind)
                .ToDictionary(g => g.Key, g => g.OrderBy(_ => rng.Next()).ToList());
            var chosen = new List<TeachPoint>();
            while (chosen.Count < maxPoints && byKind.Values.Any(l => l.Count > 0))
                foreach (var l in byKind.Values.OrderBy(_ => rng.Next()))
                    if (l.Count > 0 && chosen.Count < maxPoints) { chosen.Add(l[0]); l.RemoveAt(0); }

            // ---- branch every candidate from the preceding checkpoint
            foreach (var p in chosen)
            {
                if (Stopped()) break;
                var psw = Stopwatch.StartNew();
                var cands = Enumerable.Range(0, p.N).OrderByDescending(j => j == p.Default ? double.MaxValue : p.Logits[j]).Take(Math.Max(2, maxCand)).ToList();
                var scores = new List<double>();
                var floors = new List<int>();
                string? miss = null;
                foreach (int j in cands)
                {
                    bool reached = false, matched = false;
                    RunSession? b = null;
                    var bb = new FreshBot(() => MakeBot(combatName));
                    var bp = new NetRunPolicy(bb, runModel, 0, polSeed);
                    bp.Hook = (ord, x, p0, lg) =>
                    {
                        if (reached || ord != p.Rel) return p0;
                        reached = true; matched = SigOf(x) == p.Sig;
                        if (!matched && Environment.GetEnvironmentVariable("RT_DEBUG") == "1")
                            Console.WriteLine($"RTDEBUG rel {p.Rel} kind {p.Kind}/{KindOf(b!, x)}\n  want {p.Sig}\n  got  {SigOf(x)}");
                        return matched ? j : p0;
                    };
                    b = p.Ck < 0 ? RunSession.Create(ch, asc, seed, bp) : await RunSession.FromCheckpoint(p.Ck >= 0 ? ckpts[p.Ck].bytes : [], bp);
                    b.SnapshotCombats = true;
                    b.NativeCombat = new Sts2Sim.Learning.NetBot(NetModel());
                    b.Halt = r => reached && (!matched || r.Run.TotalFloor >= p.Floor + horizon || r.Run.CurrentActIndex > p.Act);
                    var res = await b.Play();
                    b.Dispose();
                    if (!reached || !matched) { miss = !reached ? "not reached" : "different decision"; break; }
                    if (res.Error != null) { miss = "error " + res.Error; break; }
                    scores.Add(BranchScore(res, p.Floor, horizon)); floors.Add(res.Floor);
                }
                if (miss != null)
                {
                    Console.WriteLine("RTMISS " + JsonSerializer.Serialize(new { run = gi, iter, kind = p.Kind, floor = p.Floor, reason = miss }));
                    continue;
                }
                int best = 0;
                for (int k = 1; k < scores.Count; k++) if (scores[k] > scores[best] + 1e-9) best = k;
                if (Math.Abs(scores[best] - scores[0]) < 1e-9) best = 0; // tie -> keep the policy's own pick (cands[0])
                string sc = string.Join(",", scores.Select(v => Math.Round(v, 4).ToString(inv)));
                outW.WriteLine($"{{\"run\":\"rt{iter}_{gi}\",\"ret\":0,\"won\":{(main.Won ? 1 : 0)},\"final\":{main.Floor},\"lp\":0,\"asc\":{asc},\"kind\":\"{p.Kind}\"," +
                               $"\"a\":{cands[best]},\"default\":{p.Default},\"cands\":[{string.Join(",", cands)}],\"scores\":[{sc}],\"floor\":{p.Floor}," +
                               $"\"margin\":{Math.Round(scores[best] - scores[0], 4).ToString(inv)},{p.Features}}}");
                outW.Flush();
                Console.WriteLine("RTPOINT " + JsonSerializer.Serialize(new { run = gi, iter, kind = p.Kind, floor = p.Floor, n = p.N, cands, scores, floors,
                    changed = best != 0, ms = Math.Round(psw.Elapsed.TotalMilliseconds) }));
            }
            Console.Error.WriteLine($"[runteach] run {gi} done in {sw.Elapsed.TotalMinutes:F1} min");
        }
        return 0;
    }
}
