using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Sts2Sim.Bots;

namespace Sts2Sim.Learning;

/// <summary>
/// Records (state, legal candidates, chosen candidate, final outcome) for every decision a bot makes in a combat.
/// The bot plays a turn; the turn is then replayed from its start to encode each decision exactly as it was taken.
/// </summary>
public sealed class DataGen(string outPath) : IDisposable
{
    readonly StreamWriter _out = new(new GZipStream(File.Create(outPath), CompressionLevel.Fastest), new UTF8Encoding(false));
    public int Decisions, Combats, Missing, Failed;

    public async Task<BotRunner.Result> Record(ICombatBot bot, CombatScenario sc, string combatId, string split)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lines = new List<string>();
        CombatSession s;
        try { s = await sc.Start(); }
        catch (Exception e)
        {
            Combats++; Failed++;
            return new BotRunner.Result(false, 0, 0, 0, 0, 0, sw.Elapsed.TotalMilliseconds, $"start: {e.GetType().Name}: {e.Message.Split('\n')[0]}");
        }
        int hp0 = s.Player.Creature.CurrentHp;
        string? error = null;
        try
        {
            while (!s.IsOver)
            {
                var turnStart = s.Snapshot;
                int k0 = turnStart.Actions.Count;
                s = await bot.PlayTurn(s);
                var taken = s.Snapshot.Actions.Skip(k0).ToList();
                var r = await CombatSession.Restore(turnStart);
                foreach (var a in taken)
                {
                    var cands = r.LegalActions();
                    int idx = -1;
                    for (int i = 0; i < cands.Count; i++) if (Equals(cands[i], a)) { idx = i; break; }
                    if (idx < 0) Missing++;
                    else lines.Add(EncodeDecision(r, cands, idx));
                    await r.Step(a);
                }
                s = r;
            }
        }
        catch (Exception e) { error = $"{e.GetType().Name}: {e.Message.Split('\n')[0]}"; }

        bool won = error == null && s.Won;
        int hpEnd = won ? s.Player.Creature.CurrentHp : 0;
        var head = $"{{\"cid\":{JsonSerializer.Serialize(combatId)},\"split\":\"{split}\",\"won\":{(won ? 1 : 0)},\"hp0\":{hp0},\"hpEnd\":{hpEnd},\"maxHp\":{s.Player.Creature.MaxHp},\"n\":{lines.Count},";
        if (error == null)
            for (int i = 0; i < lines.Count; i++) _out.WriteLine(head + $"\"t\":{i}," + lines[i] + "}");
        _out.Flush();
        Decisions += error == null ? lines.Count : 0;
        Combats++;
        if (error != null) Failed++;
        return new BotRunner.Result(won, hpEnd, s.Player.Creature.MaxHp, hp0 - hpEnd, s.Player.PlayerCombatState?.TurnNumber ?? 0, s.StepCount, sw.Elapsed.TotalMilliseconds, error);
    }

    static string EncodeDecision(CombatSession s, IReadOnlyList<SimAction> cands, int chosen)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("a", chosen);
            w.WritePropertyName("s");
            EncoderSession.WriteState(w, s, cands);
            w.WriteEndObject();
        }
        var json = Encoding.UTF8.GetString(ms.ToArray());
        return json[1..^1]; // strip braces: merged into the line object
    }

    public void Dispose() => _out.Dispose();
}

/// <summary>
/// Wraps a (search) combat bot and records each turn's decisions for imitation, exactly like <see cref="DataGen"/>:
/// the turn is replayed from its start to encode every decision with its legal candidates. Works on restorable sessions
/// (snapshot combats inside full runs). Each combat is written with its outcome when it ends.
/// </summary>
/// <summary>How a recorded combat ended. EnemyHpLeft is the enemies' total HP at the start of the last turn played.</summary>
public sealed record CombatEndInfo(string EncounterId, MegaCrit.Sts2.Core.Rooms.RoomType RoomType, bool Won, int Turns, int EnemyHpLeft,
    int EnemyMaxHp, int HpEnd, int Hp0, CombatSnapshot Base, IReadOnlyList<string> Lines);

public sealed class RecordingTeacherBot(ICombatBot teacher, StreamWriter output, string tag) : ICombatBot
{
    readonly List<string> _lines = [];
    CombatSnapshot? _combatBase;
    int _hp0, _combatNo;
    public string Name => "rec-" + teacher.Name;
    public int Decisions, Missing;
    int _turns, _enemyHp, _enemyMaxHp;

    /// <summary>Called when a combat ends, with its written lines and the pre-combat run (to replay the fight).</summary>
    public Action<CombatEndInfo>? CombatEnded;

    void TrackEnemies(CombatSession r)
    {
        if (r.State is not { } cs) return;
        var en = cs.Enemies.Where(e => e.IsAlive).ToList();
        _enemyHp = en.Sum(e => e.CurrentHp);
        _enemyMaxHp = Math.Max(_enemyMaxHp, cs.Enemies.Sum(e => e.MaxHp));
    }

    public async Task<CombatSession> PlayTurn(CombatSession s)
    {
        if (!ReferenceEquals(s.Snapshot.BaseRun, _combatBase?.BaseRun))
        {
            _combatBase = s.Snapshot; _lines.Clear(); _hp0 = s.Player.Creature.CurrentHp; _turns = 0; _enemyMaxHp = 0;
            TrackEnemies(s);
        }
        _turns++;
        var turnStart = s.Snapshot;
        int k0 = turnStart.Actions.Count;
        var after = await teacher.PlayTurn(s);
        var taken = after.Snapshot.Actions.Skip(k0).ToList();
        var r = await CombatSession.Restore(turnStart);
        foreach (var a in taken)
        {
            var cands = r.LegalActions();
            int idx = -1;
            for (int i = 0; i < cands.Count; i++) if (Equals(cands[i], a)) { idx = i; break; }
            if (idx < 0) Missing++;
            else
            {
                using var ms = new MemoryStream();
                using (var w = new Utf8JsonWriter(ms))
                {
                    w.WriteStartObject();
                    w.WriteNumber("a", idx);
                    w.WritePropertyName("s");
                    EncoderSession.WriteState(w, r, cands);
                    w.WriteEndObject();
                }
                var json = Encoding.UTF8.GetString(ms.ToArray());
                _lines.Add(json[1..^1]);
            }
            await r.Step(a);
        }
        if (!r.IsOver) TrackEnemies(r);
        if (r.IsOver)
        {
            bool won = r.Won;
            int hpEnd = won ? r.Player.Creature.CurrentHp : 0;
            var head = $"{{\"cid\":{JsonSerializer.Serialize($"{tag}.{_combatNo++}")},\"split\":\"train\",\"won\":{(won ? 1 : 0)},\"hp0\":{_hp0},\"hpEnd\":{hpEnd},\"maxHp\":{r.Player.Creature.MaxHp},\"n\":{_lines.Count},";
            var written = _lines.Select((l, i) => head + $"\"t\":{i}," + l + "}").ToList();
            foreach (var l in written) output.WriteLine(l);
            output.Flush();
            CombatEnded?.Invoke(new CombatEndInfo(_combatBase!.EncounterId, r.RoomType, won, _turns, won ? 0 : _enemyHp, _enemyMaxHp, hpEnd, _hp0, _combatBase, written));
            Decisions += _lines.Count;
            _lines.Clear();
            _combatBase = null;
        }
        return r;
    }
}
