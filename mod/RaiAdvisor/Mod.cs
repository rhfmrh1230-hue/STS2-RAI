using System.Text;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using Sts2Sim;
using Sts2Sim.Learning;
using Encoder = Sts2Sim.Learning.Encoder;

namespace RaiAdvisor;

/// <summary>
/// A few times per second, while the player can act in combat, encode the visible state (same encoder as the training
/// data) plus the legal actions, and write it to &lt;user data&gt;/rai_advisor/state.json when it changed.
/// </summary>
[ModInitializer(nameof(Init))]
public static class Mod
{
    static string _dir = "", _last = "";
    static int _frame;
    static long _lastWrite;
    static bool _loggedError;
    static ICombatState? _combat;
    static readonly Dictionary<uint, int> EnemyNo = new();

    public static void Init()
    {
        _dir = Path.Combine(OS.GetUserDataDir(), "rai_advisor");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "mod.log"), $"{DateTime.Now:HH:mm:ss} loaded\n");
        ((SceneTree)Engine.GetMainLoop()).ProcessFrame += OnFrame;
    }

    static void OnFrame()
    {
        if (++_frame % 6 != 0) return;
        try { Publish(); }
        catch (Exception e)
        {
            if (!_loggedError) { _loggedError = true; File.AppendAllText(Path.Combine(_dir, "mod.log"), $"{DateTime.Now:HH:mm:ss} {e}\n"); }
        }
    }

    static void Publish()
    {
        var cm = CombatManager.Instance;
        if (!cm.IsInProgress) { Write("{\"status\":\"idle\"}"); return; }
        var cs = cm.DebugOnlyGetState();
        var run = RunManager.Instance.DebugOnlyGetState();
        var player = cs == null ? null : LocalContext.GetMe(cs);
        if (cs == null || run == null || player?.PlayerCombatState == null)
        { Write("{\"status\":\"busy\"}"); return; }
        CardSelectPrompt? prompt = null;
        if (NOverlayStack.Instance?.Peek() is NChooseACardSelectionScreen screen && screen.IsVisibleInTree())
        {
            var cards = screen.GetNode<Control>("CardRow").GetChildren().OfType<NGridCardHolder>()
                .Select(holder => holder.CardModel).ToList();
            if (!CardSelectPrompt.IsKnowledgeCurse(cards)) { Write("{\"status\":\"busy\"}"); return; }
            prompt = new(cards, 1, 1);
        }
        if (prompt == null && (cm.IsOverOrEnding || cm.IsStarting || cm.PlayerActionsDisabled || cs.CurrentSide != CombatSide.Player
            || cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo || RunManager.Instance.ActionExecutor.IsRunning
            || player.PlayerCombatState.Phase != PlayerTurnPhase.Play || NPlayerHand.Instance?.IsInCardSelection == true))
        { Write("{\"status\":\"busy\"}"); return; }

        if (!ReferenceEquals(_combat, cs)) { _combat = cs; EnemyNo.Clear(); }
        foreach (var e in cs.Enemies)
            if (e.CombatId is uint id && !EnemyNo.ContainsKey(id)) EnemyNo[id] = EnemyNo.Count + 1;

        var room = run.CurrentRoom?.RoomType ?? RoomType.Monster;
        var ctx = new Encoder.Context(player, cs, run, room, prompt == null ? DecisionKind.Play : DecisionKind.CardSelect, prompt);
        var (cands, labels) = prompt == null ? LegalActions(player, cs) :
            (prompt.Options.Select((_, i) => (SimAction)new Choose([i])).ToList(),
             prompt.Options.Select((c, i) => (object)new { type = "저주 선택", name = c.Id.Entry, target = "", slot = i + 1 }).ToList());

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("status", "play");
            w.WritePropertyName("s"); Encoder.WriteState(w, ctx, cands);
            w.WritePropertyName("view"); JsonSerializer.Serialize(w, View(player, cs, run));
            w.WritePropertyName("labels"); JsonSerializer.Serialize(w, labels);
            w.WritePropertyName("vocab"); JsonSerializer.Serialize(w, new[] { Vocab.Cards.Count, Vocab.Powers.Count, Vocab.Monsters.Count, Vocab.Relics.Count, Vocab.Potions.Count });
            w.WriteEndObject();
        }
        Write(Encoding.UTF8.GetString(ms.ToArray()));
    }

    /// <summary>Same enumeration order as the simulator's CombatSession.LegalActions (play phase).</summary>
    static (List<SimAction>, List<object>) LegalActions(Player player, ICombatState cs)
    {
        var list = new List<SimAction>();
        var labels = new List<object>();
        var creatures = cs.Creatures.Where(c => c.IsAlive).ToList();
        var hand = player.PlayerCombatState!.Hand.Cards;
        string Target(Creature? c) => c == null || c.Monster == null ? "" : $"적{EnemyNo.GetValueOrDefault(c.CombatId ?? 0u)} {c.Monster.Id.Entry} (HP {c.CurrentHp})";
        for (int i = 0; i < hand.Count; i++)
        {
            var card = hand[i];
            if (!card.CanPlay()) continue;
            string name = card.Id.Entry + (card.CurrentUpgradeLevel > 0 ? "+" : "");
            if (card.CanPlayTargeting(null)) { list.Add(new PlayCard(i, null)); labels.Add(new { type = "카드", name, target = "", slot = i + 1 }); }
            else foreach (var c in creatures)
                if (card.CanPlayTargeting(c)) { list.Add(new PlayCard(i, c.CombatId)); labels.Add(new { type = "카드", name, target = Target(c), slot = i + 1 }); }
        }
        for (int s = 0; s < player.PotionSlots.Count; s++)
        {
            var potion = player.PotionSlots[s];
            if (potion == null || potion.IsQueued || potion.Usage is not (PotionUsage.CombatOnly or PotionUsage.AnyTime) || !potion.PassesCustomUsabilityCheck) continue;
            if (potion.IsValidTarget(null)) { list.Add(new UsePotion(s, null)); labels.Add(new { type = "포션", name = potion.Id.Entry, target = "", slot = s + 1 }); }
            foreach (var c in creatures)
                if (potion.IsValidTarget(c)) { list.Add(new UsePotion(s, c.CombatId)); labels.Add(new { type = "포션", name = potion.Id.Entry, target = Target(c), slot = s + 1 }); }
        }
        list.Add(new EndTurn());
        labels.Add(new { type = "턴 종료", name = "", target = "", slot = 0 });
        return (list, labels);
    }

    static object View(Player player, ICombatState cs, IRunState run)
    {
        var pcs = player.PlayerCombatState!;
        var me = player.Creature;
        return new
        {
            floor = run.TotalFloor, turn = pcs.TurnNumber, hp = me.CurrentHp, maxHp = me.MaxHp, block = me.Block, energy = pcs.Energy,
            hand = pcs.Hand.Cards.Select(c => c.Id.Entry + (c.CurrentUpgradeLevel > 0 ? "+" : "")).ToList(),
            enemies = cs.Enemies.Where(e => e.IsAlive).Select(e => new
            {
                name = $"적{EnemyNo.GetValueOrDefault(e.CombatId ?? 0u)} {e.Monster?.Id.Entry}",
                hp = e.CurrentHp >= 99_999_999 ? "자폭 대기" : e.CurrentHp.ToString(), block = e.Block,
                intent = e.Monster == null ? "" : string.Join(" ", e.Monster.NextMove.Intents.Select(i => i is AttackIntent a
                    ? $"공격 {a.GetTotalDamage([me], e)}" : i.GetType().Name.Replace("Intent", ""))),
            }).ToList(),
        };
    }

    static void Write(string json)
    {
        long now = System.Environment.TickCount64;
        if (json == _last && now - _lastWrite < 1000) return;
        var path = Path.Combine(_dir, "state.json");
        var tmp = path + ".tmp";
        try { File.WriteAllText(tmp, json); File.Move(tmp, path, true); _last = json; _lastWrite = now; }
        catch (IOException) { /* the reader has the file open: retry on a later frame */ }
    }
}
