using System.Collections.Immutable;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Models;
using Sts2Sim;
using Sts2Sim.Bots;

// Test driver for the headless simulator. Modes (env PROBE_MODE): one | bench | sweep | snapshot
if (Env("PROBE_MODE") == "advisor") return await Modes.Advisor();

return HeadlessLoop.Run(async () =>
{
    SimHost.Boot(verbose: Env("PROBE_VERBOSE") == "1");
    Console.WriteLine($"[boot] {SimHost.BootMs}ms cards={ModelDb.AllCards.Count()} encounters={ModelDb.AllEncounters.Count()}");
    return (Env("PROBE_MODE") ?? "one") switch
    {
        "one" => await Modes.One(),
        "bench" => await Modes.Bench(),
        "sweep" => await Modes.Sweep(),
        "snapshot" => await Modes.SnapshotTest(),
        "replay" => await Modes.Replay(),
        "bots" => await Modes.Bots(),
        "fights" => Modes.Fights(),
        "profile" => await Modes.Profile(),
        "micro" => await Modes.Micro(),
        "leak" => await Modes.Leak(),
        "gen" => await Modes.Gen(),
        "vocab" => Modes.WriteVocab(),
        "humanpicks" => Modes.HumanPicks(),
        "deckpower" => await Modes.DeckPowerProbe(),
        "rewardeval" => await Modes.RewardEval(),
        "gauntlet" => await Modes.Gauntlet(),
        "trace" => await Modes.Trace(),
        "seedpath" => Modes.SeedPath(),
        "featurize" => Modes.Featurize(),
        "selfplay" => await Modes.SelfPlayMode(),
        "xit" => await Modes.XitMode(),
        "run" => await Modes.RunMode(),
        "explore" => await Modes.Explore(),
        "runteach" => await Modes.RunTeach(),
        "liveplan" => await Modes.LivePlan(),
        "resume" => await Modes.Resume(),
        "fight" => await Modes.Fight(),
        var m => throw new ArgumentException($"unknown PROBE_MODE {m}"),
    };
});

static string? Env(string k) => Environment.GetEnvironmentVariable(k);

static partial class Modes
{
    static int EnvInt(string k, int d) => int.TryParse(Environment.GetEnvironmentVariable(k), out var v) ? v : d;

    /// <summary>Random setup: character, encounter (optional) and a random 15-card addition from the character pool.</summary>
    static CombatSetup RandomSetup(int i, string? character = null, string? encounter = null, int extra = 15)
    {
        var rng = new Random(i * 7919 + 17);
        var ch = character != null ? ModelDb.AllCharacters.First(c => c.Id.Entry == character) : ModelDb.AllCharacters.ElementAt(rng.Next(5));
        var pool = ch.CardPool.AllCards.ToList();
        var cards = Enumerable.Range(0, extra).Select(_ => pool[rng.Next(pool.Count)].Id.Entry).ToImmutableArray();
        var potionPool = ModelDb.AllPotions.ToList();
        var potions = Enumerable.Range(0, EnvInt("PROBE_POTIONS", 0)).Select(_ => potionPool[rng.Next(potionPool.Count)].Id.Entry).ToImmutableArray();
        return new CombatSetup($"S{i}", ch.Id.Entry, 10, encounter, cards, potions);
    }

    /// <summary>Uniform random legal action.</summary>
    static SimAction RandomAction(CombatSession s, Random rng)
    {
        var legal = s.LegalActions();
        // bias toward playing cards over ending turn so fights actually progress
        var nonEnd = legal.Where(a => a is not EndTurn).ToList();
        if (s.Decision == DecisionKind.Play && nonEnd.Count > 0 && rng.NextDouble() < 0.85) return nonEnd[rng.Next(nonEnd.Count)];
        return legal[rng.Next(legal.Count)];
    }

    static async Task<CombatSession> PlayOut(CombatSession s, Random rng, List<uint>? checksums = null, bool log = false)
    {
        while (!s.IsOver)
        {
            var a = RandomAction(s, rng);
            if (log) Console.WriteLine($"  {s.Describe()}\n    -> {a}");
            await s.Step(a);
            checksums?.Add(s.Checksum());
        }
        return s;
    }

    /// <summary>Validate the simulator against real-game replays (.mcr). PROBE_REPLAY = file or directory.</summary>
    public static async Task<int> Replay()
    {
        var path = Environment.GetEnvironmentVariable("PROBE_REPLAY") ?? throw new ArgumentException("set PROBE_REPLAY");
        var files = Directory.Exists(path) ? Directory.GetFiles(path, "*.mcr").OrderBy(f => f).ToArray() : [path];
        int bad = 0;
        foreach (var f in files)
        {
            var bytes = File.ReadAllBytes(f);
            var info = ReplayRunner.Describe(ReplayRunner.Read(bytes));
            Console.WriteLine($"[replay] {Path.GetFileName(f)}: game {info.Version} ({info.GitCommit}) {info.Character} A{info.Ascension} " +
                $"events={info.Events} [{string.Join(" ", info.EventTypes.Select(kv => $"{kv.Key}:{kv.Value}"))}] recordedChecksums={info.RecordedChecksums}");
            var raw = ReplayRunner.Read(bytes);
            foreach (var ev in raw.events) Console.WriteLine($"    event {ev.eventType} player={ev.playerId} action={ev.action} hook={ev.hookId} actionId={ev.actionId} choice={ev.choiceId} result={ev.playerChoiceResult}");
            foreach (var c in raw.checksumData) Console.WriteLine($"    recorded checksum id={c.checksumData.id} ctx='{c.context}'");
            Console.WriteLine($"    nextActionId={raw.nextActionId} nextChecksumId={raw.nextChecksumId} nextHookId={raw.nextHookId} choiceIds=[{string.Join(",", raw.choiceIds)}] preFinishedRoom={raw.serializableRun.PreFinishedRoom != null}");
            var r = await ReplayRunner.Run(bytes);
            Console.WriteLine($"  modelHashMatches={r.ModelHashMatches} applied={r.EventsApplied}/{info.Events} checksumsGenerated={r.ChecksumsGenerated.Count} " +
                $"DIVERGENCES={r.Divergences.Count} otherErrors={r.OtherErrors.Count} combatOver={r.CombatOver}");
            Console.WriteLine($"  final: {r.FinalState}");
            foreach (var c in r.ChecksumsGenerated) Console.WriteLine($"    generated {c}");
            foreach (var d in r.Divergences.Take(2)) Console.WriteLine("  --- divergence ---\n" + string.Join("\n", d.Split('\n').Take(60)));
            foreach (var e in r.OtherErrors.Take(5)) Console.WriteLine("  error: " + string.Join(" | ", e.Split('\n').Take(4)));
            if (r.Divergences.Count > 0 || r.OtherErrors.Count > 0) bad++;
        }
        return bad == 0 ? 0 : 1;
    }

    /// <summary>
    /// Benchmark bots on the fights that ended the user's lost runs (from run history).
    /// Env: BOTS=random,greedy,beam  PROBE_SHARD=k/N  PROBE_LIMIT=n. Prints one "RESULT {json}" line per (bot, scenario).
    /// </summary>
    static Sts2Sim.Learning.OnnxModel? _valueModel;
    /// <summary>Value for search: P(win) + 0.5 * E[hp fraction] from VALUE_MODEL (default NET_MODEL).</summary>
    static Func<CombatSession, double> ValueFn()
    {
        var path = Environment.GetEnvironmentVariable("VALUE_MODEL");
        var m = path is { Length: > 0 } ? (_valueModel ??= new Sts2Sim.Learning.OnnxModel(path)) : NetModel();
        return s =>
        {
            var x = Sts2Sim.Learning.OnnxModel.Featurize(s, s.LegalActions());
            if (x == null) return 0.5;
            var o = m.Run(x);
            return o.Win + 0.5 * o.HpFrac;
        };
    }

    static Sts2Sim.Learning.OnnxModel? _netModel;
    static Sts2Sim.Learning.OnnxModel NetModel() =>
        _netModel ??= new Sts2Sim.Learning.OnnxModel(Environment.GetEnvironmentVariable("NET_MODEL") ?? throw new ArgumentException("NET_MODEL"));

    public static async Task<int> Bots()
    {
        var all = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out _);
        string build = Environment.GetEnvironmentVariable("PROBE_BUILD") ?? "v0.111.1";
        string? only = Environment.GetEnvironmentVariable("PROBE_SCENARIO");
        var fights = all.Where(f => (build == "all" || f.Build == build) && (only == null || f.Scenario.Name.Contains(only))).ToList();
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        int limit = EnvInt("PROBE_LIMIT", int.MaxValue);
        if (Environment.GetEnvironmentVariable("PROBE_SPLIT") is { } wantSplit) fights = fights.Where(f => SplitOf(f.Scenario.Name) == wantSplit).ToList();
        if (Environment.GetEnvironmentVariable("PROBE_HARD") == "1") fights = fights.Where(f => f.RoomType.ToLowerInvariant() is "elite" or "boss").ToList();
        if (Environment.GetEnvironmentVariable("PROBE_LIST") is { Length: > 0 } listFile)
        {
            var want = File.ReadAllLines(listFile).Select(l => l.Trim()).Where(l => l.Length > 0).ToHashSet();
            fights = fights.Where(f => want.Contains(f.Scenario.Name)).ToList();
        }
        int benchReps = EnvInt("PROBE_REPS", 1);
        // repeat each fight with different shuffles (seed suffix) to reduce evaluation noise
        fights = fights.SelectMany(f => Enumerable.Range(0, benchReps).Select(r => r == 0 ? f : f with { Scenario = f.Scenario with { Name = f.Scenario.Name + "#r" + r, Seed = f.Scenario.Seed + "#r" + r } })).ToList();
        // PROBE_QUEUE=dir: dynamic work queue shared by all processes (claim a fight by creating dir/<index>; heavy fights
        // first so no core idles at the tail). Otherwise static sharding by index.
        string? queue = Environment.GetEnvironmentVariable("PROBE_QUEUE");
        var mine = queue != null
            ? (Environment.GetEnvironmentVariable("PROBE_ORDER") == "random"
                ? fights.Select((f, i) => (f, i)).OrderBy(x => StableHash(x.f.Scenario.Name + "#order"))   // same shuffled order in every process
                : fights.Select((f, i) => (f, i)).OrderByDescending(x => x.f.Act * 10 + (x.f.RoomType == "Boss" ? 5 : x.f.RoomType == "Elite" ? 3 : 0) + x.f.Scenario.Loadout.Deck.Count / 10.0))
                .Where(x => TryClaim(queue, x.i)).Select(x => x.f).Take(limit)
            : fights.Where((_, i) => i % shard[1] == shard[0]).Take(limit).ToList();
        Console.Error.WriteLine($"[bots] {fights.Count} fights (build {build}), {(queue != null ? "queue " + queue : $"shard {shard[0]}/{shard[1]}")}");
        var botNames = (Environment.GetEnvironmentVariable("BOTS") ?? "random,greedy,beam").Split(',');
        // TEACH_OUT: record every decision of the bot (training data from individual history fights, e.g. elites/bosses)
        using StreamWriter? benchTeach = Environment.GetEnvironmentVariable("TEACH_OUT") is { Length: > 0 } bt
            ? new StreamWriter(new System.IO.Compression.GZipStream(File.Create(Path.Combine(Directory.CreateDirectory(bt).FullName,
                $"fights_{Environment.ProcessId}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest)) : null;
        foreach (var f in mine)
            foreach (var bn in botNames)
            {
                ICombatBot bot = bn switch
                {
                    "random" => new RandomBot(f.Scenario.Name.GetHashCode()),
                    "greedy" => new BeamBot(width: 1, verify: 0),
                    "beam" => new BeamBot(),
                    "beamwide" => new BeamBot(width: 12, verify: 8, maxNodes: 1500),
                    "rollout" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2),
                "netrollfull" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 40) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "rolld" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rolldj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rollj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2),
                "netroll" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "netroll3" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 3) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "adaptive" => new RoomAdaptiveBot(new BeamBot(rolloutSeeds: 4, rolloutTurns: 2), new BeamBot(width: 8, rolloutSeeds: 8, rolloutTurns: 3)),
                    "vbeam" => new BeamBot().WithValue(ValueFn()),
                    "vbeamwide" => new BeamBot(width: 8, verify: 8, maxNodes: 900).WithValue(ValueFn(), 3),
                    "net" => new Sts2Sim.Learning.NetBot(NetModel()),
                    "netsearch" => new Sts2Sim.Learning.SearchBot(NetModel(), f.Scenario.Name.GetHashCode()),
                    _ => MakeBot(bn),
                };
                if (benchTeach != null) bot = new Sts2Sim.Learning.RecordingTeacherBot(bot, benchTeach, $"b_{f.Scenario.Name}");
                Console.WriteLine($"FSTART {f.Scenario.Name} bot {bot.Name}");
                var r = await BotRunner.PlayCombat(bot, f.Scenario);
                bool firstWon = r.Won;
                string? retryBot = null;
                // BOTS_RETRY: a lost fight is replayed with stronger bots (decisions recorded too: winning lines of hard fights)
                foreach (var rb in (Environment.GetEnvironmentVariable("BOTS_RETRY") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (r.Won || r.Error?.StartsWith("limit") == true) break;
                    ICombatBot b2 = MakeBot(rb);
                    if (benchTeach != null) b2 = new Sts2Sim.Learning.RecordingTeacherBot(b2, benchTeach, $"b_{f.Scenario.Name}#{rb}");
                    r = await BotRunner.PlayCombat(b2, f.Scenario);
                    retryBot = rb;
                    Console.WriteLine("BRETRY " + System.Text.Json.JsonSerializer.Serialize(new { scenario = f.Scenario.Name, encounter = f.Scenario.Encounter, bot = rb, won = r.Won, hp = r.Hp }));
                }
                Console.WriteLine("RESULT " + System.Text.Json.JsonSerializer.Serialize(new
                {
                    bot = bot.Name, scenario = f.Scenario.Name, character = f.Scenario.Character, encounter = f.Scenario.Encounter,
                    room = f.RoomType, act = f.Act, split = SplitOf(f.Scenario.Name), startHp = f.Scenario.Loadout.CurrentHp, maxHp = f.Scenario.Loadout.MaxHp,
                    humanHpAfter = f.HumanHpAfter, humanDied = f.HumanDied,
                    won = r.Won, hp = r.Hp, turns = r.Turns, actions = r.Actions, ms = Math.Round(r.Ms), error = r.Error, firstWon, retryBot,
                }));
            }
        return 0;
    }

    /// <summary>Time breakdown of a realistic workload (rollout bot on a fixed sample of history fights).</summary>
    public static async Task<int> Profile()
    {
        var fights = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(null), out _).Where(f => f.Build == "v0.111.1").ToList();
        int n = EnvInt("PROBE_N", 12);
        var sample = Enumerable.Range(0, n).Select(i => fights[(i * 37) % fights.Count]).ToList();
        await BotRunner.PlayCombat(new BeamBot(rolloutSeeds: 4), sample[0].Scenario); // warm-up / JIT
        SimProfile.Reset();
        SimHost.ExceptionTypes = new();
        long ex0 = SimHost.FirstChanceCount, pr0 = GodotShim.PrintCount;
        var sw = Stopwatch.StartNew();
        int wins = 0;
        foreach (var f in sample) wins += (await BotRunner.PlayCombat(new BeamBot(rolloutSeeds: 4), f.Scenario)).Won ? 1 : 0;
        Console.WriteLine($"[profile] {n} fights in {sw.ElapsedMilliseconds} ms ({sw.ElapsedMilliseconds / n} ms/fight), won {wins}");
        Console.WriteLine(SimProfile.Report());
        Console.WriteLine($"  first-chance exceptions: {SimHost.FirstChanceCount - ex0}   godot prints: {GodotShim.PrintCount - pr0}");
        foreach (var (k, v) in SimHost.ExceptionTypes.OrderByDescending(kv => kv.Value).Take(8)) Console.WriteLine($"    x{v} {k}");
        return 0;
    }

    public static async Task<int> Micro()
    {
        var fights = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(null), out _).Where(f => f.Build == "v0.111.1").ToList();
        var f = fights.First(x => x.Scenario.Loadout.Relics.Count > 8);
        var s = await f.Scenario.Start();
        var cs = s.State!;
        Console.WriteLine($"[micro] {f.Scenario.Name} relics={s.Player.Relics.Count} deck={s.Player.Deck.Cards.Count} creatures={cs.Creatures.Count} hookListeners={cs.IterateHookListeners().Count()}");
        void Bench(string name, Action a, int n = 20000)
        {
            for (int i = 0; i < 200; i++) a();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++) a();
            Console.WriteLine($"  {name,-40} {sw.Elapsed.TotalMilliseconds * 1000 / n,8:F2} µs");
        }
        var h = new HarmonyLib.Harmony("probe.count");
        h.Patch(HarmonyLib.AccessTools.Method(typeof(MegaCrit.Sts2.Core.Combat.CombatState), "IterateHookListeners"),
            prefix: new HarmonyLib.HarmonyMethod(typeof(Counter).GetMethod(nameof(Counter.Hit))));
        // count hook iterations during real play
        long c0 = Counter.N; var swp = Stopwatch.StartNew(); int plays = 0, ends = 0;
        var rng = new Random(3);
        for (int t = 0; t < 4 && !s.IsOver; t++)
        {
            while (!s.IsOver)
            {
                var legal = s.LegalActions();
                var pc = legal.Where(a => a is PlayCard || s.Decision == DecisionKind.CardSelect).ToList();
                if (pc.Count == 0) { await s.Step(new EndTurn()); ends++; break; }
                await s.Step(pc[rng.Next(pc.Count)]); plays++;
            }
        }
        Console.WriteLine($"  during play: {plays} plays + {ends} end turns -> {Counter.N - c0} hook iterations ({(Counter.N - c0) / (double)(plays + ends):F0}/action), {swp.Elapsed.TotalMilliseconds:F0} ms");
        s = await f.Scenario.Start(); cs = s.State!;
        Bench("CombatState.Players", () => _ = cs.Players.Count);
        Bench("IterateHookListeners (enumerate)", () => { foreach (var _ in cs.IterateHookListeners()) { } });
        var card = s.Player.PlayerCombatState!.Hand.Cards[0];
        Bench("card.CanPlay()", () => card.CanPlay());
        Bench("LegalActions()", () => s.LegalActions(), 2000);
        Bench("Checksum()", () => s.Checksum(), 2000);
        Bench("Heuristic.IncomingDamage", () => Heuristic.IncomingDamage(s), 5000);
        Bench("Log.Info", () => MegaCrit.Sts2.Core.Logging.Log.Info($"test {card.Id.Entry} {cs.Creatures.Count}"));
        Bench("Time.GetTicksMsec (patched)", () => Godot.Time.GetTicksMsec());
        return 0;
    }

    public static async Task<int> Leak()
    {
        var fights = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(null), out _).Where(f => f.Build == "v0.111.1").ToList();
        var s = await fights[5].Scenario.Start();
        var rng = new Random(1);
        for (int i = 0; i < 12 && !s.IsOver; i++) { var l = s.LegalActions(); await s.Step(l[rng.Next(l.Count)]); }
        var snap = s.Snapshot;
        var allies = typeof(MegaCrit.Sts2.Core.Combat.CombatState).GetField("_allies", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        for (int round = 0; round < 6; round++)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 100; i++) s = await CombatSession.Restore(snap);
            var cs = s.State!;
            Console.WriteLine($"[leak] restores {(round + 1) * 100}: {sw.Elapsed.TotalMilliseconds / 100:F2} ms/restore  allies={((System.Collections.IList)allies.GetValue(cs)!).Count} enemies={cs.Enemies.Count} " +
                $"players={cs.Players.Count} runPlayers={s.Run.Players.Count} gcHeap={GC.GetTotalMemory(false) / 1048576}MB");
        }
        return 0;
    }

    /// <summary>FEAT_IN: dir with *.jsonl.gz (searched recursively); FEAT_OUT: output dir for .npy tensors.</summary>
    public static int Featurize()
    {
        var inDirs = (Environment.GetEnvironmentVariable("FEAT_IN") ?? throw new ArgumentException("FEAT_IN")).Split(',');
        var files = inDirs.SelectMany(d => Directory.GetFiles(d, "*.jsonl.gz", SearchOption.AllDirectories)).OrderBy(f => f).ToList();
        Console.WriteLine($"[featurize] {files.Count} files");
        Sts2Sim.Learning.Featurizer.ConvertToNpy(files, Environment.GetEnvironmentVariable("FEAT_OUT") ?? throw new ArgumentException("FEAT_OUT"));
        return 0;
    }

    /// <summary>The human's card-reward decisions from run history as run-net samples. Env: HP_OUT (file), PROBE_HISTORY.</summary>
    public static int HumanPicks()
    {
        var skipped = new List<string>();
        string outPath = Environment.GetEnvironmentVariable("HP_OUT") ?? "human_picks.jsonl.gz";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var (n, runs) = Sts2Sim.Runs.HumanPicks.Write(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), outPath, skipped,
            Environment.GetEnvironmentVariable("HP_KINDS") ?? "card");
        Console.WriteLine($"[humanpicks] {n} card rewards from {runs} runs -> {outPath} ({skipped.Count} skipped)");
        foreach (var g in skipped.GroupBy(s => s[(s.IndexOf(": ") + 2)..]).OrderByDescending(g => g.Count()).Take(5)) Console.WriteLine($"  skip x{g.Count()}: {g.Key}");
        return 0;
    }

    /// <summary>Deck power curves for history loadouts. Env: PROBE_SCENARIO (name filter), DP_TURNS, DP_SHUFFLES.</summary>
    public static async Task<int> DeckPowerProbe()
    {
        if (Environment.GetEnvironmentVariable("DP_FILE") is { Length: > 0 } dpFile) return await DeckPowerFile(dpFile);
        var all = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out _);
        string? only = Environment.GetEnvironmentVariable("PROBE_SCENARIO");
        var dpShard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        bool hard = Environment.GetEnvironmentVariable("PROBE_HARD") == "1";
        foreach (var f in all.Where(f => (only == null || f.Scenario.Name.Contains(only)) && (!hard || f.RoomType.ToLowerInvariant() is "elite" or "boss")).Where((_, i) => i % dpShard[1] == dpShard[0]))
        {
            var sw = Stopwatch.StartNew();
            var r = await DeckPower.Measure(f.Scenario.Character, f.Scenario.Ascension, f.Scenario.Loadout, EnvInt("DP_TURNS", 8), EnvInt("DP_SHUFFLES", 4));
            Console.WriteLine($"DP {f.Scenario.Name} deck {f.Scenario.Loadout.Deck.Count}: {r} ({sw.Elapsed.TotalSeconds:F1}s) mem {GC.GetTotalMemory(true) / 1048576}MB ws {Environment.WorkingSet / 1048576}MB");
        }
        return 0;
    }

    /// <summary>Deck power of loadouts dumped as BOSSDECK lines (run mode with DECK_DUMP=1); sharded by PROBE_SHARD.</summary>
    static async Task<int> DeckPowerFile(string path)
    {
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        var cards = ModelDb.AllCards.ToDictionary(c => c.Id.Entry, c => c.Id);
        var relics = ModelDb.All.OfType<RelicModel>().GroupBy(r => r.Id.Entry).ToDictionary(g => g.Key, g => g.First().Id);
        var lines = File.ReadLines(path).Where(l => l.StartsWith("BOSSDECK ")).Where((_, i) => i % shard[1] == shard[0]).ToList();
        foreach (var line in lines)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line["BOSSDECK ".Length..]);
            var j = doc.RootElement;
            var deck = j.GetProperty("deck").EnumerateArray().Where(c => cards.ContainsKey(c.GetProperty("id").GetString()!))
                .Select(c => new MegaCrit.Sts2.Core.Saves.Runs.SerializableCard { Id = cards[c.GetProperty("id").GetString()!], CurrentUpgradeLevel = c.GetProperty("up").GetInt32() }).ToList();
            var rel = j.GetProperty("relics").EnumerateArray().Select(r => r.GetString()!).Where(relics.ContainsKey)
                .Select(r => new MegaCrit.Sts2.Core.Saves.Runs.SerializableRelic { Id = relics[r] }).ToList();
            int maxHp = j.GetProperty("maxHp").GetInt32();
            var lo = new Loadout(deck, rel, [], 3, maxHp, maxHp);
            string run = j.GetProperty("run").GetString()!, ch = j.GetProperty("character").GetString()!;
            int floor = j.GetProperty("floor").GetInt32();
            try
            {
                var r = await DeckPower.Measure(ch, j.GetProperty("asc").GetInt32(), lo, EnvInt("DP_TURNS", 8), EnvInt("DP_SHUFFLES", 4));
                Console.WriteLine("DPRESULT " + System.Text.Json.JsonSerializer.Serialize(new { run, character = ch, floor, deck = deck.Count, dmg = r.Damage, blk = r.Block }));
            }
            catch (Exception e) { Console.Error.WriteLine($"[dp] {run}@{floor}: {e.GetType().Name} {e.Message.Split('\n')[0]}"); }
        }
        return 0;
    }

    /// <summary>
    /// Card-reward teacher data: for each dumped reward screen (run mode REWARD_OUT), the deck power of the deck with each
    /// offered card added and of the unchanged deck (skip). Env: RE_IN (file), PROBE_SHARD, DP_SHUFFLES. Prints RERESULT lines.
    /// </summary>
    public static async Task<int> RewardEval()
    {
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        var cards = ModelDb.AllCards.ToDictionary(c => c.Id.Entry, c => c.Id);
        var relics = ModelDb.All.OfType<RelicModel>().GroupBy(r => r.Id.Entry).ToDictionary(g => g.Key, g => g.First().Id);
        var files = (Environment.GetEnvironmentVariable("RE_IN") ?? throw new ArgumentException("RE_IN")).Split(',');
        var lines = files.SelectMany(f => File.ReadLines(f).Select((l, i) => (key: $"{Path.GetFileName(f)}:{i}", l))).Where((_, i) => i % shard[1] == shard[0]).ToList();
        foreach (var (key, line) in lines)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(line);
            var j = doc.RootElement.GetProperty("loadout");
            MegaCrit.Sts2.Core.Saves.Runs.SerializableCard Card(string id, int up) => new() { Id = cards[id], CurrentUpgradeLevel = up };
            var deck = j.GetProperty("deck").EnumerateArray().Where(c => cards.ContainsKey(c.GetProperty("id").GetString()!))
                .Select(c => Card(c.GetProperty("id").GetString()!, c.GetProperty("up").GetInt32())).ToList();
            var rel = j.GetProperty("relics").EnumerateArray().Select(r => r.GetString()!).Where(relics.ContainsKey)
                .Select(r => new MegaCrit.Sts2.Core.Saves.Runs.SerializableRelic { Id = relics[r] }).ToList();
            int maxHp = j.GetProperty("maxHp").GetInt32();
            string ch = j.GetProperty("character").GetString()!;
            int asc = j.GetProperty("asc").GetInt32();
            var opts = doc.RootElement.GetProperty("options").EnumerateArray().Select(o => (id: o.GetProperty("id").GetString()!, up: o.GetProperty("up").GetInt32())).ToList();
            // fights that decide the run: this act's boss, this act's elites, the next act's elites and bosses
            List<string> Strs(string name) => j.TryGetProperty(name, out var a) && a.ValueKind == System.Text.Json.JsonValueKind.Array
                ? a.EnumerateArray().Select(x => x.GetString()!).ToList() : [];
            string? boss = j.TryGetProperty("boss", out var bp) ? bp.GetString() : null;
            int hp = j.GetProperty("hp").GetInt32(), act = j.GetProperty("act").GetInt32();
            var rng = new Random(StableHash(key));
            var fights = new List<(string enc, int hp, string group)>();
            int n = EnvInt("RE_FIGHTS", 4);
            if (boss != null) for (int k = 0; k < n; k++) fights.Add((boss, maxHp * 9 / 10, "boss"));
            var el = Strs("elites"); if (el.Count > 0) for (int k = 0; k < n; k++) fights.Add((el[rng.Next(el.Count)], hp, "elite"));
            var nx = Strs("nextElites").Concat(Strs("nextBosses")).ToList(); if (nx.Count > 0) for (int k = 0; k < n; k++) fights.Add((nx[rng.Next(nx.Count)], maxHp * 9 / 10, "next"));
            var bot = new Sts2Sim.Learning.NetBot(NetModel());
            var results = new List<object>();
            try
            {
                foreach (var o in opts.Select(o => ((string, int)?)o).Append(null)) // each card, then skip
                {
                    var d = o is { } c && cards.ContainsKey(c.Item1) ? deck.Append(Card(c.Item1, c.Item2)).ToList() : deck;
                    var fr = new List<object>();
                    for (int k = 0; k < fights.Count; k++)
                    {
                        var (enc, fhp, grp) = fights[k];
                        var sc = new CombatScenario(key, ch, asc, enc, new Loadout(d, rel, [], 3, Math.Max(1, fhp), maxHp), $"RE{StableHash(key)}_{k}");
                        var res = await BotRunner.PlayCombat(bot, sc);
                        fr.Add(new { grp, enc, won = res.Won, hp = res.Hp, left = Math.Round(res.EnemyLeft, 3), err = res.Error });
                    }
                    results.Add(fr);
                }
                Console.WriteLine("RERESULT " + System.Text.Json.JsonSerializer.Serialize(new { key, act, maxHp, results }));
            }
            catch (Exception e) { Console.Error.WriteLine($"[re] {key}: {e.GetType().Name} {e.Message.Split('\n')[0]}"); }
        }
        return 0;
    }

    /// <summary>Atomically claim work item <paramref name="i"/> in a queue directory shared by several processes.</summary>
    static bool TryClaim(string dir, int i)
    {
        Directory.CreateDirectory(dir);
        try { using var _ = new FileStream(Path.Combine(dir, i.ToString()), FileMode.CreateNew); return true; }
        catch (IOException) { return false; }
    }

    static ICombatBot MakeBot(string name) => name switch
    {
        "rollout" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2),
        "rolldj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
        "rolldjt" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3, Threat: 0.5), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
        "rolldjt1" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3, Threat: 1.0), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
        "vb3" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), value: ValueFn(), valueSeeds: 3) { Diverse = true },
        "vb6" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), value: ValueFn(), valueSeeds: 6) { Diverse = true },
        "vb3t1" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), value: ValueFn(), valueSeeds: 3) { Diverse = true, RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()), ValueTurns = 1 },
        "vb4t2" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), value: ValueFn(), valueSeeds: 4) { Diverse = true, RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()), ValueTurns = 2 },
        "oracle" => new OracleBot(),
        "oracle10" => new OracleBot(frontier: 10, linesPerNode: 6),
        "oracle16" => new OracleBot(frontier: 16, linesPerNode: 6),
        "oraclef" => new OracleBot(threatTurns: 3),
        "oracle10f" => new OracleBot(frontier: 10, linesPerNode: 6, threatTurns: 3),
        "oracle10v" => new OracleBot(frontier: 10, linesPerNode: 6, value: ValueFn()),
        "oracle10fv" => new OracleBot(frontier: 10, linesPerNode: 6, threatTurns: 3, value: ValueFn(), threatWeight: 0.3),
        "oracle10fnv" => new OracleBot(frontier: 10, linesPerNode: 6, threatTurns: 3, threatWeight: 0.3, policy: NetModel(), netLines: 4, value: ValueFn()),
        "oracle16fnv" => new OracleBot(frontier: 16, linesPerNode: 8, threatTurns: 3, threatWeight: 0.3, policy: NetModel(), netLines: 6, value: ValueFn()),
        "oracle24fnv" => new OracleBot(frontier: 24, linesPerNode: 10, threatTurns: 3, threatWeight: 0.3, policy: NetModel(), netLines: 8, value: ValueFn()),
        "explore" => new ExploreBot(NetModel(), EnvInt("EXPLORE_SEC", 1200), EnvInt("EXPLORE_SEED", 1)),
        "oracle48fnv" => new OracleBot(frontier: 48, linesPerNode: 12, threatTurns: 3, threatWeight: 0.3, policy: NetModel(), netLines: 12, value: ValueFn()),
        "oracle6fnv" => new OracleBot(frontier: 6, linesPerNode: 5, threatTurns: 3, threatWeight: 0.3, policy: NetModel(), netLines: 3, value: ValueFn()),
        "oracle10fn" => new OracleBot(frontier: 10, linesPerNode: 6, threatTurns: 3, policy: NetModel(), netLines: 4),
        "oraclen" => new OracleBot(policy: NetModel(), netLines: 4),
        "oracle10n" => new OracleBot(frontier: 10, linesPerNode: 6, policy: NetModel(), netLines: 6),
        "rolldj8" => new BeamBot(width: 8, weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 8, rolloutTurns: 2) { Diverse = true },
        "vbeam" => new BeamBot().WithValue(ValueFn()),
        "beam" => new BeamBot(),
        "net" => new Sts2Sim.Learning.NetBot(NetModel()),
        _ => throw new ArgumentException(name),
    };

    /// <summary>
    /// Human-trajectory gauntlet: follow each of the user's runs fight by fight with the human's deck/relics/potions at
    /// that point, but carry the BOT's HP forward (bot enters each fight with the human's entering HP minus the bot's
    /// accumulated deficit; out-of-combat healing/damage follows the human run). Stops when the bot dies.
    /// Env: BOTS (one name), PROBE_SHARD (by run), PROBE_BUILD (default all), TEACH_OUT (record decisions).
    /// Prints GFIGHT per fight and GAUNTLET per run.
    /// </summary>
    public static async Task<int> Gauntlet()
    {
        var all = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out _);
        string build = Environment.GetEnvironmentVariable("PROBE_BUILD") ?? "all";
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        string botName = Environment.GetEnvironmentVariable("BOTS") ?? "rollout";
        var allRuns = all.Where(f => build == "all" || f.Build == build).GroupBy(f => f.Scenario.Name.Split('@')[0]).OrderBy(g => g.Key).ToList();
        string? gq = Environment.GetEnvironmentVariable("PROBE_QUEUE");
        // queue mode: longest runs first, each process claims the next unclaimed run
        IEnumerable<IGrouping<string, RunHistoryScenarios.HistoryFight>> runs = gq != null
            ? allRuns.Select((g, i) => (g, i)).OrderByDescending(x => x.g.Count()).Where(x => TryClaim(gq, x.i)).Select(x => x.g)
            : allRuns.Where((_, i) => i % shard[1] == shard[0]).ToList();
        string? teachDir = Environment.GetEnvironmentVariable("TEACH_OUT");
        using StreamWriter? teach = teachDir == null ? null : new StreamWriter(new System.IO.Compression.GZipStream(
            File.Create(Path.Combine(Directory.CreateDirectory(teachDir).FullName, $"gauntlet_{botName}_{shard[0]}_{Environment.ProcessId}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest));
        bool sameSeed = Environment.GetEnvironmentVariable("GAUNTLET_SEED") != "0";
        var files = RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")).ToDictionary(Path.GetFileNameWithoutExtension, x => x);
        foreach (var run in runs)
        {
            var fights = run.OrderBy(f => f.Floor).ToList();
            // same-seed reconstruction: the run's real seed + each fight's map coordinate => the human's monster rolls
            string? seed = null; SeedReplay.PathResult? path = null;
            if (sameSeed && files.TryGetValue(run.Key, out var file))
            {
                var hist = RunHistoryScenarios.Load(file);
                path = SeedReplay.FindPath(hist);
                if (path.Floors.Count > 0) seed = hist.Seed; // acts whose map matched (a later act may fail to match)
            }
            bool humanWon = !fights.Any(f => f.HumanDied);
            // GAUNTLET_ROOMS=elite,boss (independent mode only): play only fights in these rooms; "cleared" then means all of
            // those were won, and "humanWon" still refers to the whole run
            if (Environment.GetEnvironmentVariable("GAUNTLET_ROOMS") is { Length: > 0 } roomsEnv)
            {
                if (Environment.GetEnvironmentVariable("GAUNTLET_INDEPENDENT") != "1") throw new ArgumentException("GAUNTLET_ROOMS needs GAUNTLET_INDEPENDENT=1");
                var rooms = roomsEnv.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => r.ToLowerInvariant()).ToHashSet();
                fights = fights.Where(f => rooms.Contains(f.RoomType.ToLowerInvariant())).ToList();
                if (fights.Count == 0) continue;
            }
            var sw = Stopwatch.StartNew();
            // Save-scum gauntlet (future known, retries allowed): a lost fight is replayed with stronger bots
            // (GAUNTLET_RETRY, comma list); if all lose, the previous K fights (GAUNTLET_BACK, comma list of depths) are
            // replayed with the strongest bot from their entering HP and kept if the fight we died in is entered with more
            // HP, then the retries run again. GFIGHT lines are printed for the final trajectory at the end of the run.
            var retryBots = (Environment.GetEnvironmentVariable("GAUNTLET_RETRY") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            var backDepths = (Environment.GetEnvironmentVariable("GAUNTLET_BACK") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            string strongBot = retryBots.Length > 0 ? retryBots[^1] : botName;
            int n = fights.Count;
            var res = new (BotRunner.Result r, int enter, string bot)?[n];
            int retries = 0, backtracks = 0;
            // GAUNTLET_INDEPENDENT=1: every fight starts from the human's recorded HP (no carry-over); a lost fight does not
            // end the run (cleared = every fight won)
            bool independent = Environment.GetEnvironmentVariable("GAUNTLET_INDEPENDENT") == "1";
            int Enter(int i, double g) => independent ? fights[i].Scenario.Loadout.CurrentHp
                : (int)Math.Min(fights[i].Scenario.Loadout.MaxHp, Math.Round(fights[i].Scenario.Loadout.CurrentHp - g));
            var firstWon = new bool[n];
            double GapAfter(int i) => (fights[i].Scenario.Loadout.CurrentHp - fights[i].HumanDamageTaken) - res[i]!.Value.r.Hp;
            double GapBefore(int i) => i == 0 ? 0 : GapAfter(i - 1);
            async Task<BotRunner.Result> Play(int i, int enter, string bn)
            {
                var f = fights[i];
                var sc = f.Scenario with { Loadout = f.Scenario.Loadout with { CurrentHp = enter } };
                if (seed != null && path!.Offset(f.Floor) is { } off) { sc = sc with { Seed = seed }; GameShim.MonsterRngOffset = off; }
                else GameShim.MonsterRngOffset = null;
                ICombatBot bot = MakeBot(bn);
                if (teach != null) bot = new Sts2Sim.Learning.RecordingTeacherBot(bot, teach, $"g_{f.Scenario.Name}{(bn == botName ? "" : "#" + bn)}");
                // one line per attempt: shows which fight a worker is on, and keeps the stall watchdog informed
                Console.WriteLine($"FSTART {f.Scenario.Name} bot {bn} hp {enter}");
                var pr = await BotRunner.PlayCombat(bot, sc);
                if (pr.Error != null) Console.WriteLine($"FLIMIT {f.Scenario.Name} bot {bn} turns {pr.Turns} sec {pr.Ms / 1000:F0}: {pr.Error}");
                return pr;
            }
            async Task<bool> PlayWithRetries(int i, int enter)
            {
                var r = await Play(i, enter, botName); res[i] = (r, enter, botName); firstWon[i] = r.Won;
                foreach (var rb in retryBots)
                {
                    if (res[i]!.Value.r.Won || res[i]!.Value.r.Error?.StartsWith("limit") == true) break;
                    retries++;
                    var r2 = await Play(i, enter, rb);
                    Console.WriteLine("GRETRY " + System.Text.Json.JsonSerializer.Serialize(new { run = run.Key, fights[i].Floor, enc = fights[i].Scenario.Encounter, enter, bot = rb, won = r2.Won, hp = r2.Hp }));
                    res[i] = (r2, enter, rb);
                }
                return res[i]!.Value.r.Won;
            }
            int botDiedFloor = -1, survived = 0;
            // GAUNTLET_ONLY_FLOOR=f (with GAUNTLET_INDEPENDENT=1): play only the fight on that floor (quick probes)
            int onlyFloor = EnvInt("GAUNTLET_ONLY_FLOOR", -1);
            for (int i = 0; i < n; i++)
            {
                if (onlyFloor >= 0 && fights[i].Floor != onlyFloor) { if (independent) res[i] = (new BotRunner.Result(true, fights[i].Scenario.Loadout.CurrentHp - fights[i].HumanDamageTaken, fights[i].Scenario.Loadout.MaxHp, 0, 0, 0, 0, "skipped"), fights[i].Scenario.Loadout.CurrentHp, "skip"); continue; }
                int enter = Enter(i, GapBefore(i));
                if (enter <= 0) { botDiedFloor = fights[i].Floor; break; }
                if (await PlayWithRetries(i, enter)) continue;
                if (independent) { if (botDiedFloor < 0) botDiedFloor = fights[i].Floor; continue; }
                bool saved = false;
                foreach (int depth in backDepths)
                {
                    int j0 = Math.Max(0, i - depth);
                    if (j0 == i) continue;
                    backtracks++;
                    var keep = res.ToArray();
                    int oldEnter = enter;
                    bool ok = true;
                    for (int j = j0; j < i && ok; j++)
                    {
                        int ej = Enter(j, GapBefore(j));
                        if (ej <= 0) { ok = false; break; }
                        var rj = await Play(j, ej, strongBot);
                        if (!rj.Won) { ok = false; break; }
                        // keep the better of the old and new result when the entering HP is unchanged
                        if (keep[j] is { } kj && kj.enter == ej && kj.r.Won && kj.r.Hp > rj.Hp) res[j] = kj; else res[j] = (rj, ej, strongBot);
                    }
                    int newEnter = ok ? Enter(i, GapBefore(i)) : -1;
                    Console.WriteLine("GBACK " + System.Text.Json.JsonSerializer.Serialize(new { run = run.Key, fights[i].Floor, enc = fights[i].Scenario.Encounter, depth, oldEnter, newEnter }));
                    if (!ok || newEnter <= oldEnter) { res = keep; continue; }
                    enter = newEnter;
                    if (await PlayWithRetries(i, enter)) { saved = true; break; }
                }
                if (!saved) { botDiedFloor = fights[i].Floor; break; }
            }
            double botLoss = 0, humanLoss = 0;
            for (int i = 0; i < n && res[i] is { } x; i++)
            {
                bool fw = firstWon[i];
                var f = fights[i];
                int lost = x.r.Won ? x.enter - x.r.Hp : x.enter;
                Console.WriteLine("GFIGHT " + System.Text.Json.JsonSerializer.Serialize(new { run = run.Key, f.Floor, f.Act, room = f.RoomType, enc = f.Scenario.Encounter,
                    enter = x.enter, humanEnter = f.Scenario.Loadout.CurrentHp, maxHp = f.Scenario.Loadout.MaxHp, won = x.r.Won, botLost = lost, humanLost = f.HumanDamageTaken,
                    humanDied = f.HumanDied, x.r.Turns, ms = Math.Round(x.r.Ms), x.r.Error, bot = x.bot, firstWon = fw }));
                if (x.r.Won) { survived++; botLoss += lost; humanLoss += f.HumanDamageTaken; }
                if (!x.r.Won && !independent) break;
            }
            Console.WriteLine("GAUNTLET " + System.Text.Json.JsonSerializer.Serialize(new { run = run.Key, character = fights[0].Scenario.Character, asc = fights[0].Scenario.Ascension,
                humanWon, fights = fights.Count, survived, cleared = botDiedFloor < 0, botDiedFloor, humanLastFloor = fights[^1].Floor,
                botLoss, humanLoss, minutes = Math.Round(sw.Elapsed.TotalMinutes, 1), bot = botName, retries, backtracks, independent, sameSeed = seed != null, paths = path?.Paths ?? 0, seededFloors = path?.Floors.Count ?? 0, pathError = path?.Error }));
            GameShim.MonsterRngOffset = null;
        }
        return 0;
    }

    /// <summary>Play one history fight with a bot and print every turn's actions and the resulting state.
    /// Env: PROBE_SCENARIO (exact name prefix), BOTS, TRACE_HP (override entering HP).</summary>
    public static async Task<int> Trace()
    {
        var all = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out _);
        var f = all.First(x => x.Scenario.Name.StartsWith(Environment.GetEnvironmentVariable("PROBE_SCENARIO") ?? throw new ArgumentException("PROBE_SCENARIO")));
        var sc = f.Scenario;
        if (Environment.GetEnvironmentVariable("TRACE_HP") is { Length: > 0 } th) sc = sc with { Loadout = sc.Loadout with { CurrentHp = int.Parse(th) } };
        Console.WriteLine($"[trace] {sc.Name} hp {sc.Loadout.CurrentHp}/{sc.Loadout.MaxHp} human lost {f.HumanDamageTaken}");
        Console.WriteLine("  deck: " + string.Join(",", sc.Loadout.Deck.Select(c => c.Id!.Entry + (c.CurrentUpgradeLevel > 0 ? "+" : ""))));
        Console.WriteLine("  relics: " + string.Join(",", sc.Loadout.Relics.Select(r => r.Id!.Entry)) + "  potions: " + string.Join(",", sc.Loadout.Potions.Select(p => p.Id!.Entry)));
        var bot = MakeBot(Environment.GetEnvironmentVariable("BOTS") ?? "rolldj");
        var s = await sc.Start();
        int done = s.Snapshot.Actions.Count;
        for (int t = 0; t < 60 && !s.IsOver; t++)
        {
            string intents = string.Join(" ", s.State!.Enemies.Where(e => e.IsAlive && e.Monster != null).Select(e =>
                $"{e.Monster!.Id.Entry}:{e.Monster.NextMove.Id}[{string.Join(",", e.Monster.NextMove.Intents.Select(i => i is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent a ? $"atk{a.GetTotalDamage([s.Player.Creature], e)}" : i.GetType().Name.Replace("Intent", "")))}]"));
            Console.WriteLine($"T{t + 1} start: {s.Describe()}\n   intents: {intents}  incoming={Heuristic.IncomingDamage(s)}");
            s = await bot.PlayTurn(s);
            var acts = s.Snapshot.Actions.Skip(done).ToList(); done = s.Snapshot.Actions.Count;
            Console.WriteLine("   played: " + string.Join(" | ", acts));
        }
        Console.WriteLine($"[trace] {(s.Won ? "WON" : "LOST")} hp {s.Player.Creature.CurrentHp}: {s.Describe()}");
        if (Environment.GetEnvironmentVariable("TRACE_PROFILE") == "1") Console.WriteLine(SimProfile.Report());
        return 0;
    }

    /// <summary>Same-seed map path reconstruction for every history run (PROBE_HISTORY): matched paths / errors.</summary>
    public static int SeedPath()
    {
        int ok = 0, amb = 0, bad = 0;
        var errs = new Dictionary<string, int>();
        foreach (var file in RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")))
        {
            MegaCrit.Sts2.Core.Runs.RunHistory h;
            try { h = RunHistoryScenarios.Load(file); } catch { continue; }
            if (h.Players.Count != 1) continue;
            var r = SeedReplay.FindPath(h);
            if (r.Error != null) { bad++; var k = r.Error.Length > 60 ? r.Error[..60] : r.Error; errs[k] = errs.GetValueOrDefault(k) + 1; }
            else if (r.Paths > 1) amb++; else ok++;
            if (Environment.GetEnvironmentVariable("SP_VERBOSE") == "1") Console.WriteLine($"  {Path.GetFileName(file)} {h.BuildId} paths={r.Paths} {r.Error}");
            if (Environment.GetEnvironmentVariable("SP_FLOORS") == "1")
                foreach (var c in r.Floors.Values.OrderBy(c => c.Floor)) Console.WriteLine($"    F{c.Floor} act{c.Act + 1} ({c.Col},{c.Row})");
        }
        Console.WriteLine($"[seedpath] unique {ok}, ambiguous {amb}, failed {bad}");
        foreach (var (k, v) in errs.OrderByDescending(x => x.Value).Take(8)) Console.WriteLine($"  x{v} {k}");
        return 0;
    }

    public static int WriteVocab()
    {
        var path = Environment.GetEnvironmentVariable("GEN_VOCAB") ?? "vocab.json";
        Sts2Sim.Learning.Vocab.Write(path);
        Console.WriteLine($"[vocab] cards={Sts2Sim.Learning.Vocab.Cards.Count} powers={Sts2Sim.Learning.Vocab.Powers.Count} monsters={Sts2Sim.Learning.Vocab.Monsters.Count} relics={Sts2Sim.Learning.Vocab.Relics.Count} potions={Sts2Sim.Learning.Vocab.Potions.Count} -> {path}");
        return 0;
    }

    /// <summary>
    /// Imitation data: a bot plays every history fight (all builds) GEN_REPS times with different shuffles; ~20% of runs
    /// (by run id hash) are marked "test". Env: GEN_OUT dir, GEN_BOT (rollout|beam|greedy), PROBE_SHARD k/N, PROBE_LIMIT.
    /// </summary>
    public static async Task<int> Gen()
    {
        var all = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out _);
        int reps = EnvInt("GEN_REPS", 2), limit = EnvInt("PROBE_LIMIT", int.MaxValue);
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        string outDir = Environment.GetEnvironmentVariable("GEN_OUT") ?? "gen";
        Directory.CreateDirectory(outDir);
        var jobs = all.SelectMany(f => Enumerable.Range(0, reps).Select(r => (f, r))).Where((_, i) => i % shard[1] == shard[0]).Take(limit).ToList();
        string botName = Environment.GetEnvironmentVariable("GEN_BOT") ?? "rollout";
        using var gen = new Sts2Sim.Learning.DataGen(Path.Combine(outDir, $"{botName}_{shard[0]}of{shard[1]}.jsonl.gz"));
        var sw = Stopwatch.StartNew(); int wins = 0;
        foreach (var (f, rep) in jobs)
        {
            ICombatBot bot = botName switch
            {
                "rollout" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2),
                "netrollfull" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 40) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "rolld" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rolldj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rollj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2),
                "netroll" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "netroll3" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 3) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "adaptive" => new RoomAdaptiveBot(new BeamBot(rolloutSeeds: 4, rolloutTurns: 2), new BeamBot(width: 8, rolloutSeeds: 8, rolloutTurns: 3)),
                "beam" => new BeamBot(),
                "greedy" => new BeamBot(width: 1, verify: 0),
                _ => throw new ArgumentException(botName),
            };
            string runId = f.Scenario.Name.Split('@')[0];
            string split = (Math.Abs(StableHash(runId)) % 5 == 0) ? "test" : "train";
            var sc = f.Scenario with { Seed = f.Scenario.Seed + "#" + rep };
            var r = await gen.Record(bot, sc, $"{f.Scenario.Name}#{rep}", split);
            wins += r.Won ? 1 : 0;
            if (gen.Combats % 10 == 0) Console.Error.WriteLine($"[gen] {gen.Combats}/{jobs.Count} combats, {gen.Decisions} decisions, won {wins}, failed {gen.Failed}, missing {gen.Missing}, {sw.Elapsed.TotalMinutes:F1} min");
        }
        Console.WriteLine($"[gen] done: {gen.Combats} combats, {gen.Decisions} decisions, won {wins}, failed {gen.Failed}, missing {gen.Missing}, {sw.Elapsed.TotalMinutes:F1} min");
        return 0;
    }

    public static string SplitOf(string scenarioName) =>
        Math.Abs(StableHash(scenarioName.Split('@')[0])) % 5 == 0 ? "test" : "train";

    /// <summary>
    /// PPO self-play on train-split history fights. Env: NET_MODEL, SP_OUT dir, SP_N combats per process, SP_ITER (seed
    /// salt), SP_T temperature (1 = on-policy), PROBE_SHARD k/N.
    /// </summary>
    public static async Task<int> SelfPlayMode()
    {
        var all = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out _);
        var train = all.Where(f => SplitOf(f.Scenario.Name) == "train").ToList();
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        int n = EnvInt("SP_N", 100), iter = EnvInt("SP_ITER", 0);
        double t = double.Parse(Environment.GetEnvironmentVariable("SP_T") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        string outDir = Environment.GetEnvironmentVariable("SP_OUT") ?? "selfplay";
        Directory.CreateDirectory(outDir);
        var rng = new Random(iter * 1000 + shard[0]);
        using var sp = new Sts2Sim.Learning.SelfPlay(NetModel(), Path.Combine(outDir, $"sp_{iter}_{shard[0]}.jsonl.gz"), t, iter * 7919 + shard[0]);
        int wins = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            var f = train[rng.Next(train.Count)];
            var sc = f.Scenario with { Seed = $"{f.Scenario.Seed}#sp{iter}.{shard[0]}.{i}" };
            var r = await sp.Play(sc, $"{f.Scenario.Name}#sp{iter}.{shard[0]}.{i}", "train");
            wins += r.Won ? 1 : 0;
        }
        Console.WriteLine($"[selfplay] iter {iter} shard {shard[0]}: {sp.Combats} combats, {sp.Decisions} decisions, won {wins}, failed {sp.Failed}, {sw.Elapsed.TotalSeconds:F0}s");
        return 0;
    }

    /// <summary>Expert-iteration self-play (search targets). Env: NET_MODEL, SP_OUT, SP_N, SP_ITER, XIT_TAU, PROBE_SHARD.</summary>
    public static async Task<int> XitMode()
    {
        var all = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out _);
        var train = all.Where(f => SplitOf(f.Scenario.Name) == "train").ToList();
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        int n = EnvInt("SP_N", 20), iter = EnvInt("SP_ITER", 0);
        double tau = double.Parse(Environment.GetEnvironmentVariable("XIT_TAU") ?? "0.03", System.Globalization.CultureInfo.InvariantCulture);
        string outDir = Environment.GetEnvironmentVariable("SP_OUT") ?? "xit";
        Directory.CreateDirectory(outDir);
        var rng = new Random(iter * 1000 + shard[0] + 17);
        using var sp = new Sts2Sim.Learning.SearchSelfPlay(NetModel(), Path.Combine(outDir, $"xit_{iter}_{shard[0]}.jsonl.gz"), tau, iter * 7919 + shard[0]);
        int wins = 0;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++)
        {
            var f = train[rng.Next(train.Count)];
            var sc = f.Scenario with { Seed = $"{f.Scenario.Seed}#x{iter}.{shard[0]}.{i}" };
            var r = await sp.Play(sc, $"{f.Scenario.Name}#x{iter}.{shard[0]}.{i}", "train");
            wins += r.Won ? 1 : 0;
        }
        Console.WriteLine($"[xit] iter {iter} shard {shard[0]}: {sp.Combats} combats, {sp.Decisions} decisions, won {wins}, failed {sp.Failed}, restores {sp.Restores}, {sw.Elapsed.TotalSeconds:F0}s");
        return 0;
    }

    /// <summary>
    /// Full runs. Env: RUN_N, RUN_CHAR (or cycle), RUN_ASC, NET_MODEL (combat), RUN_POLICY simple|net, RUN_MODEL (run net onnx,
    /// optional), RUN_T (sampling temperature; 0 = greedy), SP_OUT (record decisions for PPO), SP_ITER, RUN_VERBOSE, PROBE_SHARD.
    /// </summary>
    public static async Task<int> RunMode()
    {
        int n = EnvInt("RUN_N", 3), asc = EnvInt("RUN_ASC", 10), iter = EnvInt("SP_ITER", 0);
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        var chars = ModelDb.AllCharacters.Select(c => c.Id.Entry).ToList();
        var model = NetModel();
        string policyName = Environment.GetEnvironmentVariable("RUN_POLICY") ?? "simple";
        var runModelPath = Environment.GetEnvironmentVariable("RUN_MODEL");
        using var runModel = runModelPath is { Length: > 0 } ? new Sts2Sim.Runs.RunModel(runModelPath) : null;
        double temp = double.Parse(Environment.GetEnvironmentVariable("RUN_T") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        string? outDir = Environment.GetEnvironmentVariable("SP_OUT");
        StreamWriter? rec = null, combatRec = null, teacherRec = null;
        using StreamWriter? rewardOut = Environment.GetEnvironmentVariable("REWARD_OUT") is { Length: > 0 } rwo
            ? new StreamWriter(Path.Combine(Directory.CreateDirectory(rwo).FullName, $"rewards_{iter}_{shard[0]}.jsonl")) : null;
        double combatT = double.Parse(Environment.GetEnvironmentVariable("COMBAT_T") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        if (outDir != null)
        {
            Directory.CreateDirectory(outDir);
            rec = new StreamWriter(new System.IO.Compression.GZipStream(File.Create(Path.Combine(outDir, $"runs_{iter}_{shard[0]}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest));
            if (combatT > 0)
            {
                Directory.CreateDirectory(Path.Combine(outDir, "combat"));
                combatRec = new StreamWriter(new System.IO.Compression.GZipStream(File.Create(Path.Combine(outDir, "combat", $"combat_{iter}_{shard[0]}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest));
            }
        }
        for (int i = 0; i < n; i++)
        {
            int gi = i * shard[1] + shard[0];
            string ch = Environment.GetEnvironmentVariable("RUN_CHAR") ?? chars[gi % chars.Count];
            Sts2Sim.Runs.NetRunPolicy? netPolicy = null;
            string combatName = Environment.GetEnvironmentVariable("RUN_COMBAT") ?? "net";
            teacherRec ??= Environment.GetEnvironmentVariable("TEACH_OUT") is { Length: > 0 } tdir
                ? new StreamWriter(new System.IO.Compression.GZipStream(File.Create(Path.Combine(Directory.CreateDirectory(tdir).FullName, $"teach_{iter}_{shard[0]}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest))
                : null;
            ICombatBot combatBot = combatRec != null
                ? new Sts2Sim.Learning.RecordingNetBot(model, combatRec, combatT, iter * 100003 + gi, $"run{iter}_{gi}")
                : combatName switch
                {
                    "net" => new Sts2Sim.Learning.NetBot(model),
                    "rollout" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2),
                "netrollfull" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 40) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "rolld" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rolldj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rollj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2),
                "netroll" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "netroll3" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 3) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "adaptive" => new RoomAdaptiveBot(new BeamBot(rolloutSeeds: 4, rolloutTurns: 2), new BeamBot(width: 8, rolloutSeeds: 8, rolloutTurns: 3)),
                    "beam" => new BeamBot(),
                    "vbeam" => new BeamBot().WithValue(ValueFn()),
                    "vbeamwide" => new BeamBot(width: 8, verify: 8, maxNodes: 900).WithValue(ValueFn(), 3),
                    "netsearch" => new Sts2Sim.Learning.SearchBot(model, gi),
                    _ => MakeBot(combatName), // oracle variants etc.
                };
            if (teacherRec != null) combatBot = new Sts2Sim.Learning.RecordingTeacherBot(combatBot, teacherRec, $"run{iter}_{gi}");
            Sts2Sim.Runs.IRunPolicy policy = policyName == "net"
                ? netPolicy = new Sts2Sim.Runs.NetRunPolicy(combatBot, runModel, temp, iter * 100003 + gi)
                : new Sts2Sim.Runs.SimpleRunPolicy(combatBot, gi);
            var rs = Sts2Sim.Runs.RunSession.Create(ch, asc, $"RUN{iter}_{gi}", policy);
            rs.SnapshotCombats = Environment.GetEnvironmentVariable("RUN_SNAP") == "1" || combatName != "net";
            rs.NativeCombat = new Sts2Sim.Learning.NetBot(model);
            rs.Verbose = Environment.GetEnvironmentVariable("RUN_VERBOSE") == "1";
            if (rewardOut != null && netPolicy != null)
            {
                string rid = $"RUN{iter}_{gi}";
                netPolicy.RewardSink = (r, opts, x) =>
                {
                    using var ms = new MemoryStream();
                    using (var w = new System.Text.Json.Utf8JsonWriter(ms))
                    {
                        w.WriteStartObject();
                        w.WritePropertyName("loadout"); System.Text.Json.JsonSerializer.Serialize(w, r.LoadoutObject(rid));
                        w.WriteStartArray("options");
                        foreach (var c in opts) { w.WriteStartObject(); w.WriteString("id", c.Id.Entry); w.WriteNumber("up", c.CurrentUpgradeLevel); w.WriteEndObject(); }
                        w.WriteEndArray();
                        Sts2Sim.Runs.RunFeatures.WriteJson(w, x);
                        w.WriteEndObject();
                    }
                    rewardOut.WriteLine(System.Text.Encoding.UTF8.GetString(ms.ToArray()));
                    rewardOut.Flush();
                };
            }
            if (Environment.GetEnvironmentVariable("DECK_DUMP") == "1") { string rid = $"RUN{iter}_{gi}"; rs.BossSink = r => Console.WriteLine("BOSSDECK " + r.LoadoutJson(rid)); }
            if (Environment.GetEnvironmentVariable("RUN_GODMODE") == "1") // flow testing only: reach late acts
            {
                rs.Player.Creature.SetMaxHpInternal(9999);
                rs.Player.Creature.SetCurrentHpInternal(9999);
            }
            var r = await rs.Play();
            rs.Dispose();
            if (rec != null && netPolicy != null && r.Error == null) netPolicy.Flush(rec, r, $"{iter}_{gi}");
            netPolicy?.Records.Clear();
            Console.WriteLine("RUNRESULT " + System.Text.Json.JsonSerializer.Serialize(new { run = gi, character = ch, policy = policyName, r.Won, r.Floor, r.Act, r.Hp, r.MaxHp, r.Combats, r.CombatsWon, r.KilledBy, r.Error, ms = Math.Round(r.Ms), r.Gold, r.DeckSize }));
            if (r.Error != null) foreach (var t in rs.Trace.TakeLast(12)) Console.WriteLine("   | " + t);
        }
        rec?.Dispose();
        combatRec?.Dispose();
        teacherRec?.Dispose();
        return 0;
    }

    /// <summary>
    /// Go-Explore over full runs: checkpoint before every map move; on death restore a few floors back with all run RNG
    /// re-randomized and keep going until the run is won (or the budget runs out). Combat = RUN_COMBAT bot; every combat's
    /// decisions are recorded to TEACH_OUT (honest search decisions, valid training data even on failed branches).
    /// Winning trajectories' checkpoints go to CKPT_OUT/&lt;char&gt;_&lt;id&gt;/ for curriculum self-play.
    /// Env: RUN_N targets per process, RUN_ASC, RUN_CHAR, NET_MODEL, RUN_MODEL, RUN_T, RUN_COMBAT, EXPLORE_MAX (attempts),
    /// EXPLORE_MIN (minutes per target), PROBE_SHARD, SP_ITER.
    /// </summary>
    public static async Task<int> Explore()
    {
        int n = EnvInt("RUN_N", 1), asc = EnvInt("RUN_ASC", 10), iter = EnvInt("SP_ITER", 0), maxAttempts = EnvInt("EXPLORE_MAX", 80);
        double budgetMin = double.Parse(Environment.GetEnvironmentVariable("EXPLORE_MIN") ?? "60", System.Globalization.CultureInfo.InvariantCulture);
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        var chars = ModelDb.AllCharacters.Select(c => c.Id.Entry).ToList();
        var model = NetModel();
        using var runModel = Environment.GetEnvironmentVariable("RUN_MODEL") is { Length: > 0 } rp ? new Sts2Sim.Runs.RunModel(rp) : null;
        double temp = double.Parse(Environment.GetEnvironmentVariable("RUN_T") ?? "0.5", System.Globalization.CultureInfo.InvariantCulture);
        string combatName = Environment.GetEnvironmentVariable("RUN_COMBAT") ?? "rollout";
        string? teachDir = Environment.GetEnvironmentVariable("TEACH_OUT"), ckptDir = Environment.GetEnvironmentVariable("CKPT_OUT");
        using StreamWriter? teach = teachDir == null ? null : new StreamWriter(new System.IO.Compression.GZipStream(
            File.Create(Path.Combine(Directory.CreateDirectory(teachDir).FullName, $"explore_{iter}_{shard[0]}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest));
        using StreamWriter? runOut = Environment.GetEnvironmentVariable("SP_OUT") is { Length: > 0 } spo ? new StreamWriter(new System.IO.Compression.GZipStream(
            File.Create(Path.Combine(Directory.CreateDirectory(spo).FullName, $"winpath_{iter}_{shard[0]}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest)) : null;
        for (int i = 0; i < n; i++)
        {
            int gi = i * shard[1] + shard[0];
            string ch = Environment.GetEnvironmentVariable("RUN_CHAR") ?? chars[(gi + iter) % chars.Count];
            ICombatBot inner = combatName switch
            {
                "rollout" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2),
                "netrollfull" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 40) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "rolld" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rolldj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rollj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2),
                "netroll" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "netroll3" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 3) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "adaptive" => new RoomAdaptiveBot(new BeamBot(rolloutSeeds: 4, rolloutTurns: 2), new BeamBot(width: 8, rolloutSeeds: 8, rolloutTurns: 3)),
                "vbeam" => new BeamBot().WithValue(ValueFn()),
                "beam" => new BeamBot(),
                "net" => new Sts2Sim.Learning.NetBot(model),
                _ => MakeBot(combatName),
            };
            ICombatBot combat = teach != null && combatName != "net" ? new Sts2Sim.Learning.RecordingTeacherBot(inner, teach, $"exp{iter}_{gi}") : inner;
            var policy = new Sts2Sim.Runs.NetRunPolicy(combat, runModel, temp, iter * 7919 + gi);
            var ckpts = new List<(int floor, byte[] bytes, int recs)>();
            var path = new List<string>(); // run decisions along the surviving branch (self-imitation data)
            var chain = new List<(int floor, byte[] bytes, int recs)>();
            var chainPath = new List<string>();
            int chainFloor = -1;
            var tries = new Dictionary<int, int>();
            var rng = new Random(iter * 104729 + gi);
            var sw = Stopwatch.StartNew();
            var rs = Sts2Sim.Runs.RunSession.Create(ch, asc, $"EXP{iter}_{gi}", policy);
            rs.SnapshotCombats = combatName != "net";
            rs.NativeCombat = new Sts2Sim.Learning.NetBot(model);
            int attempts = 0, best = 0;
            bool won = false;
            string? lastErr = null;
            while (true)
            {
                attempts++;
                rs.CheckpointSink = (r, b) => ckpts.Add((r.Run.TotalFloor, b, path.Count + policy.Records.Count));
                var res = await rs.Play();
                rs.Dispose();
                path.AddRange(policy.Records);
                policy.Records.Clear();
                best = Math.Max(best, res.Floor);
                Console.Error.WriteLine($"[explore] {ch} #{gi} attempt {attempts}: floor {res.Floor} act {res.Act} won {res.Won} err {res.Error} ({sw.Elapsed.TotalMinutes:F1} min)");
                if (res.Won) { won = true; break; }
                if (res.Error != null) lastErr = res.Error;
                if (attempts >= maxAttempts || sw.Elapsed.TotalMinutes > budgetMin || ckpts.Count == 0) break;
                // keep the furthest branch as the archive; restart a few floors back from it (further the more often
                // we died around there, plus a random extra), so a bad retry never loses progress
                if (res.Floor >= chainFloor) { chainFloor = res.Floor; chain = [.. ckpts]; chainPath = [.. path]; }
                int bucket = res.Floor / 3;
                int t = tries[bucket] = tries.GetValueOrDefault(bucket) + 1;
                int back = 1 + Math.Min(8, t / 2);
                while (rng.NextDouble() < 0.4) back++;
                int idx = Math.Max(0, chain.Count - back);
                var (_, bytes, recs) = chain[idx];
                ckpts = chain.Take(idx).ToList(); // the restored checkpoint is re-added when the resumed run reaches the map
                path = chainPath.Take(recs).ToList();
                rs = await Sts2Sim.Runs.RunSession.FromCheckpoint(bytes, policy, (ulong)rng.NextInt64());
                rs.SnapshotCombats = combatName != "net";
                rs.NativeCombat = new Sts2Sim.Learning.NetBot(model);
            }
            if (won && ckptDir != null)
            {
                var dir = Directory.CreateDirectory(Path.Combine(ckptDir, $"{ch}_A{asc}_{iter}_{gi}")).FullName;
                foreach (var (floor, bytes, _) in ckpts) File.WriteAllBytes(Path.Combine(dir, $"floor_{floor:D2}.bin"), bytes);
            }
            if (won && runOut != null)
            {
                foreach (var rec in path)
                    runOut.WriteLine($"{{\"run\":\"exp{iter}_{gi}\",\"ret\":{(best / 50.0 + 1).ToString("R", System.Globalization.CultureInfo.InvariantCulture)},\"won\":1,\"final\":{best}," + rec[1..]);
                runOut.Flush();
            }
            Console.WriteLine("EXPLORERESULT " + System.Text.Json.JsonSerializer.Serialize(new { run = gi, character = ch, asc, won, attempts, bestFloor = best, minutes = Math.Round(sw.Elapsed.TotalMinutes, 1), error = lastErr }));
        }
        return 0;
    }

    /// <summary>
    /// Re-attack one fight from a saved pre-combat run (e.g. a resume pre_*.bin) with a grid of deep-search
    /// configurations (HP weight x potion thrift x diverse x width x rollout turns); this process plays configs
    /// shard, shard+J, ... Each fight's decisions go to TEACH_OUT; prints FIGHTRESULT per config.
    /// Env: FIGHT_RUN, FIGHT_ENC, PROBE_SHARD, TEACH_OUT, BOSS_R, BOSS_NODES.
    /// </summary>
    public static async Task<int> Fight()
    {
        var bytes = File.ReadAllBytes(Environment.GetEnvironmentVariable("FIGHT_RUN") ?? throw new ArgumentException("FIGHT_RUN"));
        string enc = Environment.GetEnvironmentVariable("FIGHT_ENC") ?? throw new ArgumentException("FIGHT_ENC");
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        var grid = (from hp in new[] { 1.0, 2.0, 3.0, 5.0 }
                    from pot in new[] { 0.25, 1.0 }
                    from diverse in new[] { false, true }
                    from width in new[] { 12, 16 }
                    from turns in new[] { 4, 6 }
                    select (hp, pot, diverse, width, turns)).ToList();
        StreamWriter? teach = Environment.GetEnvironmentVariable("TEACH_OUT") is { Length: > 0 } td
            ? new StreamWriter(new System.IO.Compression.GZipStream(File.Create(Path.Combine(Directory.CreateDirectory(td).FullName, $"fight_{shard[0]}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest))
            : null;
        for (int k = shard[0]; k < grid.Count; k += shard[1])
        {
            var c = grid[k];
            ICombatBot bot = new BeamBot(width: c.width, verify: c.width, maxNodes: EnvInt("BOSS_NODES", 2000),
                weights: new HeuristicWeights(Hp: c.hp, PotionCostBossFactor: c.pot), rolloutSeeds: EnvInt("BOSS_R", 16), rolloutTurns: c.turns) { Diverse = c.diverse };
            Sts2Sim.Learning.CombatEndInfo? end = null;
            if (teach != null) bot = new Sts2Sim.Learning.RecordingTeacherBot(bot, teach, $"fight{k}") { CombatEnded = e => end = e };
            var sw = Stopwatch.StartNew();
            var s = await CombatSession.FromRun(bytes, enc);
            int hp0 = s.Player.Creature.CurrentHp;
            while (!s.IsOver) s = await bot.PlayTurn(s);
            Console.WriteLine("FIGHTRESULT " + System.Text.Json.JsonSerializer.Serialize(new
            {
                cfg = k, c.hp, c.pot, c.diverse, c.width, c.turns, won = s.Won, hp0, hpEnd = s.Player.Creature.CurrentHp,
                potions = s.Player.Potions.Count(), turnsPlayed = end?.Turns, enemyHpLeft = end?.EnemyHpLeft, sec = Math.Round(sw.Elapsed.TotalSeconds),
            }));
        }
        teach?.Dispose();
        return 0;
    }

    /// <summary>
    /// Resume a real run from its history file at a floor (default: start of the last act reached) and play it out.
    /// The history only has the player's state, so run-level state (RNG positions, relic pools, odds) comes from a fresh
    /// run of the same seed. Each of RESUME_N targets is Go-Explored: checkpoint before every map move, on death restore a
    /// few floors back with re-randomized run RNG, until won or EXPLORE_MAX attempts / EXPLORE_MIN minutes. The first
    /// segment keeps the seed's own RNG. RESUME_FORCE=OPTION[:CARD] forces an event option (e.g. EMPTY_CAGE)
    /// and fills the card prompt it raises with CARD (e.g. STRIKE_SILENT); restores never go back before that choice.
    /// Env: RESUME_FILE, RESUME_FLOOR, RESUME_N, RESUME_FORCE, EXPLORE_MAX, EXPLORE_MIN, RUN_COMBAT, NET_MODEL, RUN_MODEL,
    /// RUN_T, RUN_VERBOSE, PROBE_SHARD, EXPLORE_RESEED.
    /// </summary>
    /// <summary>
    /// Write the just-finished sim run as a game run-history file (same fields as RunHistoryUtilities.CreateRunHistoryEntry,
    /// no badges), keeping per target only the furthest attempt (floor, then HP entering the last floor).
    /// File: HIST_OUT/&lt;real start time&gt;_sim_t&lt;target&gt;.run
    /// </summary>
    static void SaveSimHistory(MegaCrit.Sts2.Core.Runs.RunHistory real, string dir, int target, Sts2Sim.Runs.RunResult res, ref double best)
    {
        var rm = MegaCrit.Sts2.Core.Runs.RunManager.Instance;
        var run = rm.ToSave(null);
        var last = run.MapPointHistory.LastOrDefault(a => a.Count > 0);
        var prev = run.MapPointHistory.SelectMany(a => a).Reverse().Skip(1).FirstOrDefault();
        double score = res.Won ? 1e9 : res.Floor * 1000 + (prev?.PlayerStats.FirstOrDefault()?.CurrentHp ?? 0);
        if (score <= best) return;
        best = score;
        var room = last?.LastOrDefault()?.Rooms.LastOrDefault();
        var killedEnc = MegaCrit.Sts2.Core.Models.ModelId.none;
        var killedEv = MegaCrit.Sts2.Core.Models.ModelId.none;
        if (!res.Won && room?.ModelId is { } mid)
        {
            if (room.RoomType is MegaCrit.Sts2.Core.Rooms.RoomType.Monster or MegaCrit.Sts2.Core.Rooms.RoomType.Elite or MegaCrit.Sts2.Core.Rooms.RoomType.Boss) killedEnc = mid;
            else if (room.RoomType == MegaCrit.Sts2.Core.Rooms.RoomType.Event) killedEv = mid;
        }
        var hist = new MegaCrit.Sts2.Core.Runs.RunHistory
        {
            SchemaVersion = real.SchemaVersion,
            BuildId = real.BuildId,
            PlatformType = real.PlatformType,
            GameMode = real.GameMode,
            Win = res.Won,
            KilledByEncounter = killedEnc,
            KilledByEvent = killedEv,
            WasAbandoned = false,
            Seed = real.Seed,
            StartTime = real.StartTime,
            RunTime = real.RunTime,
            Ascension = real.Ascension,
            Players = [.. run.Players.Select(p => new MegaCrit.Sts2.Core.Runs.RunHistoryPlayer
            {
                Id = p.NetId, Character = p.CharacterId!, Deck = p.Deck, Relics = p.Relics, Potions = p.Potions, Badges = [], MaxPotionSlotCount = p.MaxPotionSlotCount,
            })],
            Acts = real.Acts,
            Modifiers = real.Modifiers,
            MapPointHistory = run.MapPointHistory,
        };
        var json = MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.ToJson(hist);
        var file = Path.Combine(dir, $"{real.StartTime}_sim_t{target}.run");
        File.WriteAllText(file, json);
        Console.Error.WriteLine($"[resume] t{target} history -> {Path.GetFileName(file)} (floor {res.Floor}, killed {killedEnc.Entry})");
    }

    public static async Task<int> Resume()
    {
        string file = Environment.GetEnvironmentVariable("RESUME_FILE") ?? throw new ArgumentException("RESUME_FILE");
        int? floor = int.TryParse(Environment.GetEnvironmentVariable("RESUME_FLOOR"), out var fl) ? fl : null;
        int n = EnvInt("RESUME_N", 1), maxAttempts = EnvInt("EXPLORE_MAX", 1);
        double budgetMin = double.Parse(Environment.GetEnvironmentVariable("EXPLORE_MIN") ?? "600", System.Globalization.CultureInfo.InvariantCulture);
        var force = Environment.GetEnvironmentVariable("RESUME_FORCE")?.Split(':');
        // EXPLORE_RESEED=0: keep the seed's RNG on restores; branches then differ only by decisions (needs RUN_T > 0)
        bool reseed = Environment.GetEnvironmentVariable("EXPLORE_RESEED") != "0";
        var shard = (Environment.GetEnvironmentVariable("PROBE_SHARD") ?? "0/1").Split('/').Select(int.Parse).ToArray();
        var (h, lo, gold, act, seen) = RunHistoryScenarios.StateEntering(file, floor);
        string ch = h.Players[0].Character.Entry;
        var model = NetModel();
        using var runModel = Environment.GetEnvironmentVariable("RUN_MODEL") is { Length: > 0 } rp ? new Sts2Sim.Runs.RunModel(rp) : null;
        double temp = double.Parse(Environment.GetEnvironmentVariable("RUN_T") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
        string combatName = Environment.GetEnvironmentVariable("RUN_COMBAT") ?? "rollout";
        Console.Error.WriteLine($"[resume] {ch} A{h.Ascension} seed {h.Seed} act {act + 1} hp {lo.CurrentHp}/{lo.MaxHp} gold {gold} " +
            $"deck {lo.Deck.Count} relics [{string.Join(",", lo.Relics.Select(r => r.Id!.Entry))}] potions [{string.Join(",", lo.Potions.Select(x => x.Id!.Entry))}]");
        var teachWriters = new List<StreamWriter>();
        var sw0 = Stopwatch.StartNew();
        string? histDir = Environment.GetEnvironmentVariable("HIST_OUT") is { Length: > 0 } hd ? Directory.CreateDirectory(hd).FullName : null;
        for (int i = 0; i < n; i++)
        {
            int gi = i * shard[1] + shard[0];
            ICombatBot combat = combatName switch
            {
                "rollout" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2),
                "netrollfull" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 40) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "rolld" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rolldj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2) { Diverse = true },
                "rollj" => new BeamBot(weights: new HeuristicWeights(JunkCard: 3), rolloutSeeds: 4, rolloutTurns: 2),
                "netroll" => new BeamBot(rolloutSeeds: 4, rolloutTurns: 2) { RolloutBot = new Sts2Sim.Learning.NetBot(NetModel()) },
                "adaptive" => new RoomAdaptiveBot(new BeamBot(rolloutSeeds: 4, rolloutTurns: 2), new BeamBot(width: 8, rolloutSeeds: 8, rolloutTurns: 3)),
                // bosses get a much deeper search: BOSS_W beam width/verify, BOSS_R rollout seeds, BOSS_T rollout turns
                "bossdeep" => new TieredBot(new BeamBot(rolloutSeeds: 4, rolloutTurns: 2), new BeamBot(width: 8, rolloutSeeds: 8, rolloutTurns: 3),
                    new BeamBot(width: EnvInt("BOSS_W", 12), verify: EnvInt("BOSS_W", 12), maxNodes: EnvInt("BOSS_NODES", 2000),
                        rolloutSeeds: EnvInt("BOSS_R", 16), rolloutTurns: EnvInt("BOSS_T", 4))),
                // like bossdeep, but BESTOF_ENC (default the act-3 first boss) is played out by several deep configurations that
                // value HP / potions differently, committing to the win with the most HP + potions left (for the next boss)
                "bossbest" => new TieredBot(new BeamBot(rolloutSeeds: 4, rolloutTurns: 2), new BeamBot(width: 8, rolloutSeeds: 8, rolloutTurns: 3),
                    new BestOfBot([.. new (double hp, double potBoss, bool diverse)[] { (1, 0.25, false), (2, 0.25, false), (3, 1.0, false), (2, 0.6, false), (2, 0.6, true), (4, 1.0, true) }
                        .Select(c => (ICombatBot)new BeamBot(width: EnvInt("BOSS_W", 12), verify: EnvInt("BOSS_W", 12), maxNodes: EnvInt("BOSS_NODES", 2000),
                            weights: new HeuristicWeights(Hp: c.hp, PotionCostBossFactor: c.potBoss), rolloutSeeds: EnvInt("BOSS_R", 16), rolloutTurns: EnvInt("BOSS_T", 4)) { Diverse = c.diverse })],
                        r => r.Won ? 1000 + r.Player.Creature.CurrentHp + 12 * r.Player.Potions.Count() : 0,
                        Environment.GetEnvironmentVariable("BESTOF_ENC") ?? "AEONGLASS_BOSS", m => Console.Error.WriteLine($"[resume] t{gi} {m}"))),
                "beam" => new BeamBot(),
                _ => new Sts2Sim.Learning.NetBot(model),
            };
            // TEACH_OUT: record every (snapshot) combat's search decisions; the best fight against BEST_ENC (won first, then
            // least enemy HP left) is also kept on its own with its pre-combat run, so it can be replayed or featurized
            if (Environment.GetEnvironmentVariable("TEACH_OUT") is { Length: > 0 } tdir)
            {
                var dir = Directory.CreateDirectory(tdir).FullName;
                var w = new StreamWriter(new System.IO.Compression.GZipStream(File.Create(Path.Combine(dir, $"resume_{gi}.jsonl.gz")), System.IO.Compression.CompressionLevel.Fastest));
                teachWriters.Add(w);
                var rec = new Sts2Sim.Learning.RecordingTeacherBot(combat, w, $"resume{gi}");
                string bestEnc = Environment.GetEnvironmentVariable("BEST_ENC") ?? "TEST_SUBJECT_BOSS";
                double bestScore = double.NegativeInfinity;
                int fights = 0, target = gi;
                rec.CombatEnded = e =>
                {
                    if (e.EncounterId != bestEnc) return;
                    fights++;
                    double score = e.Won ? 1e6 + e.HpEnd : -e.EnemyHpLeft;
                    Console.Error.WriteLine($"[resume] target {target} {bestEnc} fight {fights}: won {e.Won} turns {e.Turns} enemy hp left {e.EnemyHpLeft}/{e.EnemyMaxHp} player hp {e.Hp0}->{e.HpEnd}");
                    // every entry state, so the fight can be re-attacked from the best one (PROBE_MODE=fight)
                    File.WriteAllBytes(Path.Combine(dir, $"pre_{bestEnc}_t{target}_f{fights}_hp{e.Hp0}.bin"), e.Base.BaseRun);
                    if (score <= bestScore) return;
                    bestScore = score;
                    var stem = Path.Combine(dir, $"best_{bestEnc}_t{target}");
                    File.WriteAllLines(stem + ".jsonl", e.Lines);
                    File.WriteAllBytes(stem + ".prerun.bin", e.Base.BaseRun);
                    File.WriteAllText(stem + ".json", System.Text.Json.JsonSerializer.Serialize(new
                    {
                        encounter = e.EncounterId, e.Won, e.Turns, e.EnemyHpLeft, e.EnemyMaxHp, e.Hp0, e.HpEnd, decisions = e.Lines.Count,
                        fight = fights, minutes = Math.Round(sw0.Elapsed.TotalMinutes, 1),
                    }));
                };
                combat = rec;
            }
            Sts2Sim.Runs.IRunPolicy policy = runModel != null
                ? new Sts2Sim.Runs.NetRunPolicy(combat, runModel, temp, 7919 + gi)
                : new Sts2Sim.Runs.SimpleRunPolicy(combat, gi);
            if (force != null) policy = new Sts2Sim.Runs.ForcedChoicePolicy(policy, force[0], force.Length > 1 ? force[1] : null);
            var fresh = Sts2Sim.Runs.RunSession.Create(ch, h.Ascension, h.Seed, policy);
            var save = MegaCrit.Sts2.Core.Runs.RunManager.Instance.ToSave(null);
            fresh.Dispose();
            var sp = save.Players[0];
            sp.Deck = [.. lo.Deck]; // the save is serialized right away, so sharing the history objects is fine
            sp.Relics = [.. lo.Relics];
            sp.Potions = [.. lo.Potions];
            sp.MaxPotionSlotCount = lo.MaxPotionSlots;
            sp.MaxHp = lo.MaxHp;
            sp.CurrentHp = lo.CurrentHp;
            sp.Gold = gold;
            save.CurrentActIndex = act;
            save.VisitedMapCoords = [];
            // the real acts before `act` (and floors of this act before the resume floor): floor numbers (TotalFloor sums
            // these), floor_added_to_deck and the written history then continue the real run
            int actFloor0 = (floor ?? 0) == 0 ? 0 : floor!.Value - 1 - h.MapPointHistory.Take(act).Sum(a => a.Count);
            save.MapPointHistory = [.. h.MapPointHistory.Take(act).Select(a => a.ToList()), h.MapPointHistory[act].Take(Math.Max(0, actFloor0)).ToList()];
            foreach (var e in seen) if (!save.EventsSeen.Contains(e)) save.EventsSeen.Add(e);
            var start = CombatSession.SerializeRun(save);

            var rng = new Random(104729 + gi);
            var sw = Stopwatch.StartNew();
            var ckpts = new List<(int floor, byte[] bytes, int trace)>();
            var chain = new List<(int floor, byte[] bytes, int trace)>();
            var path = new List<string>();      // trace of the surviving branch
            var chainPath = new List<string>();
            int chainFloor = -1, attempts = 0, best = 0;
            double bestHistScore = double.NegativeInfinity;
            var tries = new Dictionary<int, int>();
            Sts2Sim.Runs.RunResult res;
            Sts2Sim.Runs.RunSession.TraceCap = 1_000_000; // checkpoints index into the trace
            // every target starts on the seed's own RNG (so the ancient offers what the real game offered); they diverge on restores
            var rs = await Sts2Sim.Runs.RunSession.FromCheckpoint(start, policy);
            while (true)
            {
                attempts++;
                rs.SnapshotCombats = combatName != "net";
                rs.NativeCombat = new Sts2Sim.Learning.NetBot(model);
                rs.Verbose = Environment.GetEnvironmentVariable("RUN_VERBOSE") == "1";
                var seg = rs;
                rs.CheckpointSink = (r, b) => ckpts.Add((r.Run.TotalFloor, b, path.Count + seg.Trace.Count));
                res = await rs.Play();
                if (histDir != null)
                {
                    try { SaveSimHistory(h, histDir, gi, res, ref bestHistScore); }
                    catch (Exception ex) { Console.Error.WriteLine($"[resume] history dump failed: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"); }
                }
                rs.Dispose();
                path.AddRange(rs.Trace);
                best = Math.Max(best, res.Floor);
                Console.Error.WriteLine($"[resume] target {gi} attempt {attempts}: floor {res.Floor} won {res.Won} killed {res.KilledBy} err {res.Error} ({sw.Elapsed.TotalMinutes:F1} min)");
                if (res.Won || attempts >= maxAttempts || sw.Elapsed.TotalMinutes > budgetMin || ckpts.Count < 2) break;
                if (res.Floor >= chainFloor) { chainFloor = res.Floor; chain = [.. ckpts]; chainPath = [.. path]; }
                int t = tries[res.Floor / 3] = tries.GetValueOrDefault(res.Floor / 3) + 1;
                int back = 1 + Math.Min(8, t / 2);
                while (rng.NextDouble() < 0.4) back++;
                // checkpoint 0 is before the act's first room (the ancient): with re-randomized RNG its offer would change
                int idx = Math.Clamp(chain.Count - back, force != null && reseed ? 1 : 0, chain.Count - 1);
                var (_, bytes, tr) = chain[idx];
                ckpts = chain.Take(idx).ToList();
                path = chainPath.Take(tr).ToList();
                rs = await Sts2Sim.Runs.RunSession.FromCheckpoint(bytes, policy, reseed ? (ulong)rng.NextInt64() : null);
            }
            Console.WriteLine("RESUMERESULT " + System.Text.Json.JsonSerializer.Serialize(new { target = gi, res.Won, attempts, bestFloor = best, res.Floor, res.Hp, res.MaxHp, res.KilledBy, res.Error, minutes = Math.Round(sw.Elapsed.TotalMinutes, 1), res.Gold, res.DeckSize }));
            if (res.Won) foreach (var line in path) Console.WriteLine("   | " + line);
            else foreach (var line in path.TakeLast(15)) Console.WriteLine("   | " + line);
        }
        foreach (var w in teachWriters) w.Dispose();
        return 0;
    }

    static int StableHash(string s) { unchecked { int h = 23; foreach (var c in s) h = h * 31 + c; return h; } }

    public static class Counter { public static long N; public static void Hit() => N++; }

    public static int Fights()
    {
        var fights = RunHistoryScenarios.AllFights(RunHistoryScenarios.FindHistoryFiles(Environment.GetEnvironmentVariable("PROBE_HISTORY")), out var skipped);
        Console.WriteLine($"[fights] {fights.Count} fights, {skipped.Count} skipped");
        foreach (var g in fights.GroupBy(f => f.Build).OrderByDescending(g => g.Count()))
            Console.WriteLine($"  {g.Key}: {g.Count()} fights, {g.Count(f => f.HumanDied)} deaths, avg human dmg {g.Average(f => f.HumanDamageTaken):F1}");
        foreach (var sk in skipped.GroupBy(s => s[(s.IndexOf(": ") + 2)..]).OrderByDescending(g => g.Count()).Take(8)) Console.WriteLine($"  skip x{sk.Count()}: {sk.Key}");
        // sanity: first fights of one run, deck size growth
        var run = fights.First().Scenario.Name.Split('@')[0];
        foreach (var f in fights.Where(f => f.Scenario.Name.StartsWith(run)).Take(12))
            Console.WriteLine($"  {f.Scenario.Name} act{f.Act} {f.RoomType} hp {f.Scenario.Loadout.CurrentHp}/{f.Scenario.Loadout.MaxHp} deck={f.Scenario.Loadout.Deck.Count} " +
                $"(+{f.Scenario.Loadout.Deck.Count(c => c.CurrentUpgradeLevel > 0)} upg) relics={f.Scenario.Loadout.Relics.Count} potions={f.Scenario.Loadout.Potions.Count} humanDmg={f.HumanDamageTaken}{(f.HumanDied ? " DIED" : "")}");
        var first = fights.First();
        Console.WriteLine("  first fight deck: " + string.Join(",", first.Scenario.Loadout.Deck.Select(c => c.Id!.Entry + (c.CurrentUpgradeLevel > 0 ? "+" : ""))));
        return 0;
    }

    public static async Task<int> One()
    {
        var setup = RandomSetup(EnvInt("PROBE_SEED", 0), Environment.GetEnvironmentVariable("PROBE_CHAR"), Environment.GetEnvironmentVariable("PROBE_ENC"));
        var s = await CombatSession.Start(setup);
        Console.WriteLine($"[one] {setup.Character} vs {s.Snapshot.EncounterId}");
        await PlayOut(s, new Random(EnvInt("PROBE_POLICY", 1)), log: true);
        Console.WriteLine($"[one] {(s.Won ? "WON" : "LOST")} after {s.StepCount} actions: {s.Describe()}");
        return 0;
    }

    public static async Task<int> Bench()
    {
        int n = EnvInt("PROBE_N", 300);
        var sw = Stopwatch.StartNew();
        int wins = 0, steps = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == 1) { Console.WriteLine($"[bench] first combat incl. JIT {sw.ElapsedMilliseconds}ms"); sw.Restart(); steps = 0; }
            var s = await PlayOut(await CombatSession.Start(RandomSetup(i, extra: 0)), new Random(i));
            wins += s.Won ? 1 : 0; steps += s.StepCount;
        }
        double ms = sw.Elapsed.TotalMilliseconds / (n - 1);
        Console.WriteLine($"[bench] {ms:F2} ms/combat ({1000 / ms:F0}/s/thread), {sw.Elapsed.TotalMilliseconds * 1000 / steps:F0} µs/action, random-policy winrate {wins * 100 / n}%");
        return 0;
    }

    public static async Task<int> Sweep()
    {
        int reps = EnvInt("PROBE_REPS", 1);
        var chars = ModelDb.AllCharacters.Select(c => c.Id.Entry).ToList();
        var encs = ModelDb.AllEncounters.Select(e => e.Id.Entry).ToList();
        int ok = 0, won = 0, i = 0;
        var fails = new List<string>();
        var played = new HashSet<string>();
        var sw = Stopwatch.StartNew();
        for (int rep = 0; rep < reps; rep++)
            foreach (var ch in chars)
                foreach (var enc in encs)
                {
                    i++;
                    try
                    {
                        var s = await CombatSession.Start(RandomSetup(i, ch, enc));
                        var rng = new Random(i);
                        var idle = HeadlessLoop.Current!.WhenIdle();
                        var play = PlayTracking(s, rng, played);
                        if (await Task.WhenAny(play, idle) == idle) throw new SimStuckException($"loop idle: {s.Describe()}");
                        await play;
                        ok++; won += s.Won ? 1 : 0;
                    }
                    catch (Exception e) { fails.Add($"{ch}/{enc}#{rep}: {e.GetType().Name}: {e.Message.Split('\n')[0]}"); }
                }
        Console.WriteLine($"[sweep] ok={ok}/{i} won={won} fails={fails.Count} time={sw.ElapsedMilliseconds}ms cards+potions used={played.Count} (cards {ModelDb.AllCards.Count()}, potions {ModelDb.AllPotions.Count()})");
        Console.WriteLine($"[errors] {GodotShim.Errors.Count} distinct game error sites");
        foreach (var (k, v) in GodotShim.Errors.OrderByDescending(kv => kv.Value).Take(20)) Console.WriteLine($"  E x{v}: {k}");
        foreach (var f in fails.Take(30)) Console.WriteLine($"  FAIL {f}");
        return fails.Count == 0 && GodotShim.Errors.Count == 0 ? 0 : 1;
    }

    static async Task PlayTracking(CombatSession s, Random rng, HashSet<string> played)
    {
        while (!s.IsOver)
        {
            var a = RandomAction(s, rng);
            if (a is PlayCard pc) played.Add(s.Player.PlayerCombatState!.Hand.Cards[pc.HandIndex].Id.Entry);
            if (a is UsePotion up) played.Add(s.Player.PotionSlots[up.Slot]!.Id.Entry);
            await s.Step(a);
        }
    }

    /// <summary>
    /// Snapshot fidelity: play a random combat recording the game checksum after every action; then restore
    /// random prefixes and check (a) the checksum matches at the restore point, (b) replaying the remaining actions
    /// reproduces every later checksum and the outcome.
    /// </summary>
    public static async Task<int> SnapshotTest()
    {
        int n = EnvInt("PROBE_N", 60), restoresPer = EnvInt("PROBE_RESTORES", 4);
        int restores = 0, mismatches = 0, combats = 0;
        double restoreMsTotal = 0; long restoreActionsTotal = 0;
        var restoreCost = new List<(int prefix, double ms)>();
        for (int i = 0; i < n; i++)
        {
            var setup = RandomSetup(1000 + i);
            var s = await CombatSession.Start(setup);
            var start = s.Checksum();
            var sums = new List<uint>();
            try { await PlayOut(s, new Random(i), sums); }
            catch (Exception e) { Console.WriteLine($"  ORIGINAL PLAY FAILED combat {i} {setup.Character}/{s.Snapshot.EncounterId} after {s.StepCount}: {e.Message[..Math.Min(300, e.Message.Length)]}"); throw; }
            var full = s.Snapshot;
            bool won = s.Won;
            combats++;

            // restore at start: must equal the original start checksum
            var r0 = await CombatSession.Restore(full with { Actions = [] });
            if (r0.Checksum() != start) { mismatches++; Console.WriteLine($"  MISMATCH {setup.Character}/{full.EncounterId} at start"); }

            var rng = new Random(i + 99);
            for (int t = 0; t < restoresPer; t++)
            {
                int k = rng.Next(1, full.Actions.Count + 1);
                var sw = Stopwatch.StartNew();
                var r = await CombatSession.Restore(full with { Actions = full.Actions.Take(k).ToImmutableList() });
                double ms = sw.Elapsed.TotalMilliseconds;
                restoreMsTotal += ms; restoreActionsTotal += k; restoreCost.Add((k, ms));
                restores++;
                bool ok = r.Checksum() == sums[k - 1];
                // continue with the recorded remainder; every checksum and the outcome must match
                for (int j = k; ok && j < full.Actions.Count; j++)
                {
                    await r.Step(full.Actions[j]);
                    ok = r.Checksum() == sums[j];
                }
                ok &= r.IsOver && r.Won == won;
                if (!ok) { mismatches++; Console.WriteLine($"  MISMATCH {setup.Character}/{full.EncounterId} restore@{k}/{full.Actions.Count}"); }
            }
        }
        Console.WriteLine($"[snapshot] combats={combats} restores={restores} mismatches={mismatches}");
        var small = restoreCost.Where(c => c.prefix <= 5).ToList();
        Console.WriteLine($"[snapshot] restore cost: avg {restoreMsTotal / restores:F2}ms for avg prefix {(double)restoreActionsTotal / restores:F1} actions; " +
                          $"prefix<=5: {(small.Count > 0 ? small.Average(c => c.ms) : 0):F2}ms");
        return mismatches == 0 ? 0 : 1;
    }
}
