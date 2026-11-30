using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Sim.Learning;

/// <summary>Stable id -> index tables for model types (0 = padding/unknown), shared with the Python side via vocab.json.</summary>
public static class Vocab
{
    public static readonly Dictionary<string, int> Cards = Build<CardModel>();
    public static readonly Dictionary<string, int> Powers = Build<PowerModel>();
    public static readonly Dictionary<string, int> Monsters = Build<MonsterModel>();
    public static readonly Dictionary<string, int> Relics = Build<RelicModel>();
    public static readonly Dictionary<string, int> Potions = Build<PotionModel>();
    public static readonly Dictionary<string, int> Characters = Build<CharacterModel>();
    public static readonly Dictionary<string, int> Encounters = Build<EncounterModel>();

    static Dictionary<string, int> Build<T>() where T : AbstractModel =>
        ModelDb.All.OfType<T>().Select(m => m.Id.Entry).Distinct().OrderBy(e => e, StringComparer.Ordinal)
            .Select((e, i) => (e, i + 1)).ToDictionary(x => x.e, x => x.Item2);

    public static int Card(string id) => Cards.GetValueOrDefault(id);
    public static int Power(string id) => Powers.GetValueOrDefault(id);

    public static void Write(string path)
    {
        var o = new Dictionary<string, object>
        {
            ["cards"] = Cards, ["powers"] = Powers, ["monsters"] = Monsters, ["relics"] = Relics,
            ["potions"] = Potions, ["characters"] = Characters, ["encounters"] = Encounters,
            ["intent_types"] = Enum.GetNames<IntentType>(), ["max_hand"] = Encoder.MaxHand, ["max_units"] = Encoder.MaxUnits,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true }));
    }
}

/// <summary>
/// Encodes a decision point (visible state + legal candidate actions) as JSON for learning. Only information the player
/// can see: hand, pile contents as multisets (not draw order), creatures with displayed intents, powers, relics, potions.
/// </summary>
public static class Encoder
{
    public const int MaxHand = 12, MaxUnits = 8;
    public const int SchemaVersion = 1;

    /// <summary>What the encoder needs from a decision point: filled by the simulator session or by the in-game mod.</summary>
    public sealed record Context(Player Player, ICombatState State, IRunState Run, RoomType RoomType, DecisionKind Decision, CardSelectPrompt? PendingSelect);

    public static void WriteState(Utf8JsonWriter w, Context s, IReadOnlyList<SimAction> cands)
    {
        var pcs = s.Player.PlayerCombatState!;
        var me = s.Player.Creature;
        w.WriteStartObject();
        w.WriteNumber("v", SchemaVersion);
        w.WriteNumber("dk", (int)s.Decision);

        // globals
        w.WriteStartArray("g");
        foreach (var x in new double[]
                 {
                     me.CurrentHp, me.MaxHp, me.Block, pcs.Energy, pcs.MaxEnergy, pcs.Stars, pcs.TurnNumber,
                     s.RoomType == RoomType.Monster ? 1 : 0, s.RoomType == RoomType.Elite ? 1 : 0, s.RoomType == RoomType.Boss ? 1 : 0,
                     s.Run.CurrentActIndex, s.Run.AscensionLevel, pcs.DrawPile.Cards.Count, pcs.DiscardPile.Cards.Count,
                     pcs.ExhaustPile.Cards.Count, pcs.Hand.Cards.Count, IncomingDamage(s),
                     s.Player.PotionSlots.Count, s.Player.Potions.Count(),
                 })
            w.WriteNumberValue(x);
        w.WriteEndArray();
        w.WriteNumber("ch", Vocab.Characters.GetValueOrDefault(s.Player.Character.Id.Entry));

        WriteIds(w, "relics", s.Player.Relics.Select(r => Vocab.Relics.GetValueOrDefault(r.Id.Entry)));
        WriteIds(w, "potions", s.Player.PotionSlots.Select(p => p == null ? 0 : Vocab.Potions.GetValueOrDefault(p.Id.Entry)));

        // hand: [card, upgraded, cost, costsX, playable, type]
        w.WriteStartArray("hand");
        foreach (var c in pcs.Hand.Cards.Take(MaxHand))
        {
            w.WriteStartArray();
            w.WriteNumberValue(Vocab.Card(c.Id.Entry)); w.WriteNumberValue(c.CurrentUpgradeLevel);
            w.WriteNumberValue(c.EnergyCost.GetResolved()); w.WriteNumberValue(c.EnergyCost.CostsX ? 1 : 0);
            w.WriteNumberValue(c.CanPlay() ? 1 : 0); w.WriteNumberValue((int)c.Type);
            w.WriteEndArray();
        }
        w.WriteEndArray();

        WriteBag(w, "draw", pcs.DrawPile.Cards.Select(c => Vocab.Card(c.Id.Entry)));
        WriteBag(w, "disc", pcs.DiscardPile.Cards.Select(c => Vocab.Card(c.Id.Entry)));
        WriteBag(w, "exh", pcs.ExhaustPile.Cards.Select(c => Vocab.Card(c.Id.Entry)));

        // units: every creature (player first). [monster, isPlayer, isEnemy, alive, hp, maxHp, block, intentDmg, intentHits, intentTypeBits]
        var units = UnitOrder(s);
        w.WriteStartArray("units");
        foreach (var u in units)
        {
            w.WriteStartObject();
            w.WriteNumber("m", u.Monster == null ? 0 : Vocab.Monsters.GetValueOrDefault(u.Monster.Id.Entry));
            int dmg = 0, hits = 0, bits = 0;
            if (u.Monster != null && u.IsAlive)
                foreach (var intent in u.Monster.NextMove.Intents)
                {
                    bits |= 1 << (int)intent.IntentType;
                    if (intent is AttackIntent atk)
                    {
                        dmg += atk.GetTotalDamage([me], u);
                        hits += intent is MultiAttackIntent ma ? ma.Repeats : 1;
                    }
                }
            w.WriteStartArray("f");
            foreach (var x in new double[] { u.IsPlayer ? 1 : 0, u.Side == s.Player.Creature.Side ? 0 : 1, u.IsAlive ? 1 : 0, u.CurrentHp, u.MaxHp, u.Block, dmg, hits })
                w.WriteNumberValue(x);
            w.WriteEndArray();
            w.WriteNumber("ib", bits);
            w.WriteStartArray("p");
            foreach (var p in u.Powers) { w.WriteStartArray(); w.WriteNumberValue(Vocab.Power(p.Id.Entry)); w.WriteNumberValue(p.Amount); w.WriteEndArray(); }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        if (s.PendingSelect is { } sel)
        {
            w.WriteStartObject("sel");
            WriteIds(w, "opts", sel.Options.Select(c => Vocab.Card(c.Id.Entry)));
            w.WriteNumber("min", sel.MinSelect); w.WriteNumber("max", sel.MaxSelect);
            w.WriteEndObject();
        }

        // candidates: [type, handIdx, unitIdx, potionSlot] + chosen option indices for Choose
        w.WriteStartArray("cands");
        foreach (var a in cands)
        {
            w.WriteStartArray();
            switch (a)
            {
                case PlayCard pc: Row(w, 0, pc.HandIndex, UnitIndex(units, pc.TargetId), -1); break;
                case EndTurn: Row(w, 1, -1, -1, -1); break;
                case UsePotion up: Row(w, 2, -1, UnitIndex(units, up.TargetId), up.Slot); break;
                case Choose ch: Row(w, 3, -1, -1, -1); foreach (var i in ch.Indices) w.WriteNumberValue(i); break;
                default: Row(w, 4, -1, -1, -1); break;
            }
            w.WriteEndArray();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>Damage the displayed intents will deal to the player this enemy turn (before block).</summary>
    public static int IncomingDamage(Context s)
    {
        var me = s.Player.Creature;
        int total = 0;
        foreach (var e in s.State.Enemies)
        {
            if (!e.IsAlive || e.Monster == null) continue;
            foreach (var intent in e.Monster.NextMove.Intents)
                if (intent is AttackIntent atk)
                    total += atk.GetTotalDamage([me], e);
        }
        return total;
    }

    public static List<Creature> UnitOrder(Context s)
    {
        var all = s.State.Creatures;
        return all.Where(c => c == s.Player.Creature).Concat(all.Where(c => c != s.Player.Creature)).Take(MaxUnits).ToList();
    }

    static int UnitIndex(List<Creature> units, uint? id) => id == null ? -1 : units.FindIndex(u => u.CombatId == id);

    static void Row(Utf8JsonWriter w, int t, int h, int u, int p)
    {
        w.WriteNumberValue(t); w.WriteNumberValue(h); w.WriteNumberValue(u); w.WriteNumberValue(p);
    }

    static void WriteIds(Utf8JsonWriter w, string name, IEnumerable<int> ids)
    {
        w.WriteStartArray(name);
        foreach (var i in ids) w.WriteNumberValue(i);
        w.WriteEndArray();
    }

    static void WriteBag(Utf8JsonWriter w, string name, IEnumerable<int> ids)
    {
        w.WriteStartArray(name);
        foreach (var g in ids.GroupBy(i => i)) { w.WriteStartArray(); w.WriteNumberValue(g.Key); w.WriteNumberValue(g.Count()); w.WriteEndArray(); }
        w.WriteEndArray();
    }
}
