using System.Collections.Immutable;
using System.Diagnostics;
using MegaCrit.Sts2.Core.Models;
using Sts2Sim;

// Test driver for the headless simulator. Modes (env PROBE_MODE): one | bench | sweep | snapshot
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
        var m => throw new ArgumentException($"unknown PROBE_MODE {m}"),
    };
});

static string? Env(string k) => Environment.GetEnvironmentVariable(k);

static class Modes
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
