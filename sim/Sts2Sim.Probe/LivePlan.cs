using System.Diagnostics;
using System.Text.Json;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2Sim;
using Sts2Sim.Bots;
using Sts2Sim.Runs;

/// <summary>
/// Live combat plan for the real game (overlay MVP). Reads the game's current_run.save (written when the player enters
/// a map point, before the room is built), rebuilds the same combat in the simulator (same RNG state = same draws and
/// intents), solves it with the oracle (future known; stronger bots if the first one loses) and writes the turn-by-turn
/// plan as JSON. Env: LIVE_SAVE (path), LIVE_OUT (json path), BOTS (default oracle10fnv), LIVE_RETRY (comma list),
/// NET_MODEL, VALUE_MODEL.
/// </summary>
static partial class Modes
{
    static string CardName(MegaCrit.Sts2.Core.Models.CardModel c) => c.Id.Entry + (c.CurrentUpgradeLevel > 0 ? "+" : "");

    // enemies keep the number of their position at the start of the fight (left to right); later spawns get the next ones
    static readonly Dictionary<uint, int> EnemyNo = new();

    static void NumberEnemies(CombatSession s)
    {
        foreach (var e in s.State!.Enemies)
            if (e.CombatId is uint cid && !EnemyNo.ContainsKey(cid)) EnemyNo[cid] = EnemyNo.Count + 1;
    }

    static string EnemyLabel(CombatSession s, uint? id)
    {
        if (id == null) return "";
        var e = s.State!.Enemies.FirstOrDefault(x => x.CombatId == id);
        return e == null ? "" : $"적{EnemyNo.GetValueOrDefault(e.CombatId ?? 0u)} {e.Monster?.Id.Entry} (HP {HpText(e.CurrentHp)})";
    }

    /// <summary>The game sets a "dying but not dead" HP (Waterfall Giant's self-destruct) to a huge number.</summary>
    static string HpText(int hp) => hp >= 99_999_999 ? "자폭 대기" : hp.ToString();

    static string Arrow(string label) => label.Length > 0 ? " → " + label : "";

    static string DescribeAction(CombatSession s, SimAction a)
    {
        var pcs = s.Player.PlayerCombatState!;
        return a switch
        {
            PlayCard p => $"카드 {CardName(pcs.Hand.Cards[p.HandIndex])}" + Arrow(EnemyLabel(s, p.TargetId)),
            UsePotion u => $"포션 {s.Player.PotionSlots[u.Slot]?.Id.Entry}" + Arrow(EnemyLabel(s, u.TargetId)),
            Choose ch when s.PendingSelect is { } sel => "선택: " + (ch.Indices.Length == 0 ? "(없음)" : string.Join(", ", ch.Indices.Select(i => CardName(sel.Options[i])))),
            EndTurn => "턴 종료",
            _ => a.ToString(),
        };
    }

    static object TurnState(CombatSession s)
    {
        var pcs = s.Player.PlayerCombatState!;
        return new
        {
            turn = pcs.TurnNumber, hp = s.Player.Creature.CurrentHp, maxHp = s.Player.Creature.MaxHp, block = s.Player.Creature.Block, energy = pcs.Energy,
            hand = pcs.Hand.Cards.Select(CardName).ToList(),
            potions = s.Player.PotionSlots.Select(p => p?.Id.Entry).ToList(),
            enemies = s.State!.Enemies.Where(e => e.IsAlive).Select(e => new
            {
                name = $"적{EnemyNo.GetValueOrDefault(e.CombatId ?? 0u)} {e.Monster?.Id.Entry}", hp = HpText(e.CurrentHp), maxHp = HpText(e.MaxHp), block = e.Block,
                intent = e.Monster == null ? "" : string.Join(" ", e.Monster.NextMove.Intents.Select(i => i is MegaCrit.Sts2.Core.MonsterMoves.Intents.AttackIntent at
                    ? $"공격 {at.GetTotalDamage([s.Player.Creature], e)}" : i.GetType().Name.Replace("Intent", ""))),
                powers = e.Powers.Select(p => $"{p.Id.Entry.Replace("_POWER", "")} {p.Amount}").ToList(),
            }).ToList(),
        };
    }

    /// <summary>Shallow merge of two anonymous objects into one JSON object.</summary>
    static Dictionary<string, object?> Merge(object a, object b)
    {
        var d = new Dictionary<string, object?>();
        foreach (var o in new[] { a, b })
            foreach (var p in o.GetType().GetProperties()) d[p.Name] = p.GetValue(o);
        return d;
    }

    /// <summary>Replay a line from the fight start, describing every action and its effects against the state it is played in.</summary>
    static async Task<(List<object> turns, int startHp)> DescribeLine(byte[] baseRun, string encounter, CombatSnapshot line)
    {
        var r = await CombatSession.FromRun(baseRun, encounter);
        var turns = new List<object>();
        List<object>? acts = null;
        int? displayedTurn = null;
        int startHp = r.Player.Creature.CurrentHp;
        EnemyNo.Clear();
        var flashes = new List<string>();
        GameShim.OnFlash = f => flashes.Add(f);
        foreach (var a in line.Actions)
        {
            NumberEnemies(r);
            int turn = r.Player.PlayerCombatState!.TurnNumber;
            if (acts == null || displayedTurn != turn)
            {
                displayedTurn = turn;
                acts = [];
                turns.Add(new { state = TurnState(r), actions = acts });
            }
            string text = DescribeAction(r, a);
            int php = r.Player.Creature.CurrentHp, pblk = r.Player.Creature.Block, pstars = r.Player.PlayerCombatState?.Stars ?? 0;
            var before = r.State!.Enemies.Where(e => e.CombatId != null).ToDictionary(e => e.CombatId!.Value, e => (hp: e.CurrentHp, blk: e.Block, alive: e.IsAlive));
            flashes.Clear();
            await r.Step(a);
            var fx = new List<string>();
            foreach (var f in flashes.Distinct())
                fx.Add(f.StartsWith("relic:") ? $"유물 발동: {f[6..]}" : $"{f[6..]} 발동");
            if (r.IsOver) { fx.Add(r.Won ? "전투 승리" : "패배"); acts?.Add(new { text, effects = fx }); continue; }
            if (a is not EndTurn && (r.Player.PlayerCombatState?.Stars ?? 0) != pstars) fx.Add($"별 {pstars}→{r.Player.PlayerCombatState?.Stars}");
            if (a is not EndTurn && r.Player.Creature.Block > pblk) fx.Add($"방어도 +{r.Player.Creature.Block - pblk}");
            if (a is not EndTurn && r.Player.Creature.CurrentHp != php) fx.Add($"내 HP {php}→{r.Player.Creature.CurrentHp}");
            foreach (var e in r.State?.Enemies ?? [])
            {
                if (e.CombatId is not uint id) continue;
                string who = $"적{EnemyNo.GetValueOrDefault(id)} {e.Monster?.Id.Entry}";
                if (!before.TryGetValue(id, out var b)) { if (e.IsAlive) fx.Add($"{who} 등장"); continue; }
                if (b.alive && !e.IsAlive) fx.Add($"{who} 처치");
                else if (e.CurrentHp != b.hp) fx.Add($"{who} HP {HpText(b.hp)}→{HpText(e.CurrentHp)}");
                if (e.IsAlive && e.Block != b.blk && a is not EndTurn) fx.Add($"{who} 방어도 {b.blk}→{e.Block}");
            }
            acts?.Add(new { text, effects = fx });
        }
        GameShim.OnFlash = null;
        return (turns, startHp);
    }

    public static async Task<int> LivePlan()
    {
        var sw = Stopwatch.StartNew();
        string savePath = Environment.GetEnvironmentVariable("LIVE_SAVE") ?? throw new ArgumentException("LIVE_SAVE");
        string part = Environment.GetEnvironmentVariable("LIVE_PART") ?? "oracle";
        string outPath = part == "honest"
            ? Environment.GetEnvironmentVariable("LIVE_HONEST_OUT") ?? "honest.json"
            : Environment.GetEnvironmentVariable("LIVE_OUT") ?? "plan.json";
        void Write(object o) { var tmp = outPath + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true })); File.Move(tmp, outPath, true); }

        var save = JsonSerializer.Deserialize(File.ReadAllBytes(savePath), JsonSerializationUtility.GetTypeInfo<SerializableRun>())
                   ?? throw new InvalidOperationException("cannot read save");
        string choiceOut = Environment.GetEnvironmentVariable("LIVE_CHOICE_OUT") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outPath))!, "choices.json");
        if (part == "honest" && save.PreFinishedRoom != null) { Write(new { status = "none" }); return 0; }
        if (save.PreFinishedRoom != null)
        {
            Write(new { status = "done", message = "전투가 끝났습니다. 아래 선택 추천(보상·다음 칸)을 보세요." });
            await LiveChoice(save, choiceOut);
            return 0;
        }

        // rebuild the run, find the room being entered, pull its encounter like RunManager does when it builds the room
        var rs = await RunSession.FromCheckpoint(CombatSession.SerializeRun(save), new SimpleRunPolicy(new BeamBot()));
        var run = rs.Run;
        var mp = run.CurrentMapPoint;
        if (mp != null) run.ActFloor = mp.coord.row + 1;
        var roomType = mp?.PointType switch
        {
            MapPointType.Monster => RoomType.Monster,
            MapPointType.Elite => RoomType.Elite,
            MapPointType.Boss => RoomType.Boss,
            MapPointType.Unknown => run.Odds.UnknownMapPoint.Roll(
                RunManager.BuildRoomTypeBlacklist(run.CurrentMapPointHistoryEntry, mp.Children), run),
            _ => RoomType.Unassigned,
        };
        // On entry the game saves before it appends this room to map history.
        int floor = run.TotalFloor + (mp == null ? 0 : 1);
        if (roomType is not (RoomType.Monster or RoomType.Elite or RoomType.Boss))
        {
            rs.Dispose();
            if (part == "honest") { Write(new { status = "none" }); return 0; }
            Write(new { status = "skip", message = $"{floor}층은 전투 방이 아닙니다 ({mp?.PointType}). 아래 선택 추천을 보세요." });
            await LiveChoice(save, choiceOut);
            return 0;
        }
        var encounter = run.Act.PullNextEncounter(roomType).Id.Entry;
        var baseRun = CombatSession.SerializeRun(RunManager.Instance.ToSave(null));
        rs.Dispose();
        if (part == "honest")
        {
            // the same fight played by a bot that does not use the future (honest advice, one action at a time on the page)
            Write(new { status = "computing", encounter, floor });
            string hb = Environment.GetEnvironmentVariable("LIVE_HONEST_BOT") ?? "vb3t1";
            var h = await CombatSession.FromRun(baseRun, encounter);
            int hp0 = h.Player.Creature.CurrentHp;
            var hbot = MakeBot(hb);
            while (!h.IsOver) h = await hbot.PlayTurn(h);
            var (hturns, _) = await DescribeLine(baseRun, encounter, h.Snapshot);
            Write(new { status = "ready", encounter, floor, bot = hb, won = h.Won, startHp = hp0, endHp = h.Player.Creature.CurrentHp,
                hpLost = hp0 - h.Player.Creature.CurrentHp, seconds = Math.Round(sw.Elapsed.TotalSeconds), turns = hturns });
            Console.WriteLine($"[liveplan honest] {encounter} floor {floor}: {(h.Won ? "WON" : "LOST")} ({sw.Elapsed.TotalSeconds:F0}s)");
            return 0;
        }
        Write(new { status = "computing", message = $"{floor}층 {encounter} 계산 중...", encounter, floor });
        // entering a fight: the previous room's choice recommendations no longer apply
        File.WriteAllText(choiceOut, JsonSerializer.Serialize(new { status = "none", floor }));

        var bots = new[] { Environment.GetEnvironmentVariable("BOTS") ?? "oracle10fnv" }
            .Concat((Environment.GetEnvironmentVariable("LIVE_RETRY") ?? "oracle16fnv,oracle24fnv").Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList();
        CombatSnapshot? best = null; string usedBot = ""; bool won = false; int endHp = 0;
        var tried = new List<object>();
        foreach (var bn in bots)
        {
            var s = await CombatSession.FromRun(baseRun, encounter);
            var bot = MakeBot(bn);
            var t0 = sw.Elapsed.TotalSeconds;
            while (!s.IsOver) s = await bot.PlayTurn(s);
            tried.Add(new { bot = bn, won = s.Won, hp = s.Player.Creature.CurrentHp, seconds = Math.Round(sw.Elapsed.TotalSeconds - t0) });
            if (best == null || s.Won && (!won || s.Player.Creature.CurrentHp > endHp)) { best = s.Snapshot; usedBot = bn; won = s.Won; endHp = s.Player.Creature.CurrentHp; }
            if (s.Won) break;
            Write(new { status = "computing", message = $"{floor}층 {encounter}: {bn} 패배, 더 넓은 탐색으로 다시 계산 중...", encounter, floor, tried });
        }

        var (turns, startHp) = await DescribeLine(baseRun, encounter, best!);
        object Oracle() => new
        {
            status = "ready", encounter, floor, room = roomType.ToString(), won, startHp, endHp, hpLost = startHp - endHp, bot = usedBot, tried,
            seconds = Math.Round(sw.Elapsed.TotalSeconds), turns,
        };
        var oracle = Oracle();
        Write(oracle);
        Console.WriteLine($"[liveplan] {encounter} floor {floor}: {(won ? "WON" : "LOST")} hp {startHp}->{endHp} bot {usedBot} ({sw.Elapsed.TotalSeconds:F0}s)");
        return 0;
    }
}
