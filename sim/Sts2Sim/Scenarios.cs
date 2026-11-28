using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2Sim;

/// <summary>A player's state entering a combat, in the game's own serializable types (upgrades, enchantments, relic props).</summary>
public sealed record Loadout(
    List<SerializableCard> Deck,
    List<SerializableRelic> Relics,
    List<SerializablePotion> Potions,
    int MaxPotionSlots,
    int CurrentHp,
    int MaxHp);

/// <summary>A reproducible combat: who, against what, with which loadout.</summary>
public sealed record CombatScenario(string Name, string Character, int Ascension, string Encounter, Loadout Loadout, string Seed)
{
    public Task<CombatSession> Start() => CombatSession.StartWithLoadout(Character, Ascension, Seed, Encounter, Loadout);
}

/// <summary>Builds benchmark scenarios from the game's run-history files (profile*/saves/history/*.run).</summary>
public static class RunHistoryScenarios
{
    public const string DefaultGlob = "/mnt/c/Users/*/AppData/Roaming/SlayTheSpire2/steam/*/profile*/saves/history";

    public static RunHistory Load(string path) =>
        JsonSerializer.Deserialize(File.ReadAllText(path), JsonSerializationUtility.GetTypeInfo<RunHistory>())
        ?? throw new InvalidDataException(path);

    public static IEnumerable<string> FindHistoryFiles(string? dir = null)
    {
        if (dir != null) return Directory.GetFiles(dir, "*.run", SearchOption.AllDirectories).OrderBy(f => f);
        // expand the default glob: /mnt/c/Users/*/.../steam/*/profile*/saves/history
        var roots = new List<string>();
        foreach (var user in SafeDirs("/mnt/c/Users"))
            foreach (var steam in SafeDirs(Path.Combine(user, "AppData/Roaming/SlayTheSpire2/steam")))
                foreach (var profile in SafeDirs(steam).Where(p => Path.GetFileName(p).StartsWith("profile")))
                    roots.Add(Path.Combine(profile, "saves/history"));
        var found = roots.Where(Directory.Exists).SelectMany(r => Directory.GetFiles(r, "*.run")).OrderBy(f => f).ToList();
        if (found.Count > 0) return found;
        // no Windows game install visible (plain Linux / Docker): the copy restored by tools/setup_userdata.sh
        foreach (var local in new[] { "_userdata/history", "userdata/history" })
            if (Directory.Exists(local)) return Directory.GetFiles(local, "*.run", SearchOption.AllDirectories).OrderBy(f => f);
        return found;
    }

    static IEnumerable<string> SafeDirs(string d) => Directory.Exists(d) ? Directory.GetDirectories(d) : [];

    /// <summary>
    /// The fight that ended each lost (non-abandoned) single-player run: final deck/relics, potions held at death plus
    /// those used on that floor, and HP on entering the fight (hp after + damage taken - healed).
    /// Scenarios referencing content missing from the current build are skipped.
    /// </summary>
    public static List<CombatScenario> DeathFights(IEnumerable<string> files, out List<string> skipped)
    {
        skipped = [];
        var list = new List<CombatScenario>();
        foreach (var f in files)
        {
            string name = Path.GetFileNameWithoutExtension(f);
            try
            {
                var h = Load(f);
                if (h.Win || h.WasAbandoned || h.Players.Count != 1 || h.KilledByEncounter == ModelId.none) continue;
                var p = h.Players[0];
                var lastFloor = h.MapPointHistory.Last().Last();
                var stats = lastFloor.PlayerStats.First();
                int enterHp = stats.CurrentHp + stats.DamageTaken - stats.HpHealed;
                var potions = p.Potions.ToList();
                int slot = potions.Count == 0 ? 0 : potions.Max(x => x.SlotIndex) + 1;
                foreach (var used in stats.PotionUsed)
                    if (potions.Count < p.MaxPotionSlotCount)
                        potions.Add(new SerializablePotion { Id = used, SlotIndex = FreeSlot(potions, p.MaxPotionSlotCount) });
                var loadout = new Loadout(p.Deck.ToList(), p.Relics.ToList(), potions, p.MaxPotionSlotCount,
                    Math.Clamp(enterHp, 1, stats.MaxHp), stats.MaxHp);
                string why = Validate(p.Character, h.KilledByEncounter, loadout);
                if (why != "") { skipped.Add($"{name}: {why}"); continue; }
                list.Add(new CombatScenario($"{name}:{p.Character.Entry}:{h.KilledByEncounter.Entry}",
                    p.Character.Entry, h.Ascension, h.KilledByEncounter.Entry, loadout, $"H{name}"));
            }
            catch (Exception e) { skipped.Add($"{name}: {e.GetType().Name} {e.Message.Split('\n')[0]}"); }
        }
        return list;
    }

    /// <summary>A combat from the user's history, with what the human actually achieved in it.</summary>
    public sealed record HistoryFight(CombatScenario Scenario, string Build, int Floor, int Act, string RoomType,
        int HumanHpAfter, int HumanDamageTaken, bool HumanDied);

    /// <summary>
    /// Every combat in the given runs (single-player, not abandoned). The loadout entering floor F is rebuilt backwards
    /// from the final deck: keep cards/relics added before F, then undo every later floor's removals, transforms,
    /// upgrades, downgrades and enchantments (and potion gains/uses). Upgrade/enchant matching is by card id, so
    /// duplicates may be resolved to a different copy than in the real run.
    /// </summary>
    public static List<HistoryFight> AllFights(IEnumerable<string> files, out List<string> skipped)
    {
        skipped = [];
        var list = new List<HistoryFight>();
        foreach (var f in files)
        {
            string name = Path.GetFileNameWithoutExtension(f);
            RunHistory h;
            try { h = Load(f); } catch (Exception e) { skipped.Add($"{name}: {e.Message.Split('\n')[0]}"); continue; }
            if (h.WasAbandoned || h.Players.Count != 1) continue;
            var p = h.Players[0];
            var floors = h.MapPointHistory.SelectMany((act, ai) => act.Select(e => (entry: e, act: ai + 1))).ToList();
            for (int i = 0; i < floors.Count; i++)
            {
                var (entry, act) = floors[i];
                var room = entry.Rooms.FirstOrDefault(r => r.RoomType is MegaCrit.Sts2.Core.Rooms.RoomType.Monster
                    or MegaCrit.Sts2.Core.Rooms.RoomType.Elite or MegaCrit.Sts2.Core.Rooms.RoomType.Boss);
                if (room?.ModelId is not { } encounter || entry.PlayerStats.Count == 0) continue;
                int floor = i + 1; // floor numbers in floor_added_to_deck are 1-based over the whole run
                try
                {
                    var later = floors.Skip(i).Select(x => x.entry.PlayerStats[0]).Reverse().ToList();
                    var prev = i > 0 && floors[i - 1].entry.PlayerStats.Count > 0 ? floors[i - 1].entry.PlayerStats[0] : null;
                    var loadout = LoadoutEntering(p, floor, later, entry.PlayerStats[0], prev);
                    string why = Validate(p.Character, encounter, loadout);
                    if (why != "") { skipped.Add($"{name}@{floor}: {why}"); continue; }
                    var st = entry.PlayerStats[0];
                    bool died = !h.Win && i == floors.Count - 1;
                    var sc = new CombatScenario($"{name}@{floor}:{p.Character.Entry}:{encounter.Entry}", p.Character.Entry,
                        h.Ascension, encounter.Entry, loadout, $"H{name}F{floor}");
                    list.Add(new HistoryFight(sc, h.BuildId, floor, act, room.RoomType.ToString(), st.CurrentHp, st.DamageTaken, died));
                }
                catch (Exception e) { skipped.Add($"{name}@{floor}: {e.GetType().Name} {e.Message.Split('\n')[0]}"); }
            }
        }
        return list;
    }

    /// <summary>
    /// The player's state entering 1-based run floor <paramref name="floor"/> of a history file (default: the first floor
    /// of the last act reached), with gold, the act index and the events already seen — to resume the run in the sim.
    /// </summary>
    public static (RunHistory h, Loadout loadout, int gold, int act, List<ModelId> eventsSeen) StateEntering(string path, int? floor = null)
    {
        var h = Load(path);
        var p = h.Players[0];
        var floors = h.MapPointHistory.SelectMany((act, ai) => act.Select(e => (entry: e, act: ai))).ToList();
        int f = floor ?? floors.Count - h.MapPointHistory[^1].Count + 1;
        if (f < 1 || f > floors.Count) throw new ArgumentOutOfRangeException(nameof(floor), $"floor {f} of {floors.Count}");
        int i = f - 1;
        var later = floors.Skip(i).Select(x => x.entry.PlayerStats[0]).Reverse().ToList();
        var prev = i > 0 ? floors[i - 1].entry.PlayerStats[0] : null;
        var here = floors[i].entry.PlayerStats[0];
        var lo = LoadoutEntering(p, f, later, here, prev);
        int gold = prev?.CurrentGold ?? here.CurrentGold - here.GoldGained + here.GoldSpent + here.GoldLost + here.GoldStolen;
        var seen = floors.Take(i).SelectMany(x => x.entry.Rooms).Where(r => r.RoomType == MegaCrit.Sts2.Core.Rooms.RoomType.Event && r.ModelId != null)
            .Select(r => r.ModelId!).Distinct().ToList();
        return (h, lo, gold, floors[i].act, seen);
    }

    internal static Loadout LoadoutEntering(RunHistoryPlayer p, int floor, List<PlayerMapPointHistoryEntry> laterFloorsReversed,
        PlayerMapPointHistoryEntry here, PlayerMapPointHistoryEntry? previous)
    {
        static SerializableCard Clone(SerializableCard c) => new()
        {
            Id = c.Id, CurrentUpgradeLevel = c.CurrentUpgradeLevel, Enchantment = c.Enchantment, Props = c.Props, FloorAddedToDeck = c.FloorAddedToDeck,
        };
        bool Before(int? added) => (added ?? 0) < floor;

        var deck = p.Deck.Where(c => Before(c.FloorAddedToDeck)).Select(Clone).ToList();
        var relics = p.Relics.Where(r => Before(r.FloorAddedToDeck)).ToList();
        var potions = p.Potions.Select(x => x.Id!).ToList();

        foreach (var g in laterFloorsReversed) // undo from the last floor back to (and including) this one
        {
            foreach (var t in g.CardsTransformed)
            {
                // a result added on/after `floor` was never in `deck`; otherwise remove that exact card, not another copy
                if (Before(t.FinalCard.FloorAddedToDeck))
                {
                    int k = deck.FindIndex(c => c.Id == t.FinalCard.Id && c.FloorAddedToDeck == t.FinalCard.FloorAddedToDeck);
                    if (k >= 0) deck.RemoveAt(k);
                }
                if (Before(t.OriginalCard.FloorAddedToDeck)) deck.Add(Clone(t.OriginalCard));
            }
            foreach (var c in g.CardsRemoved) if (Before(c.FloorAddedToDeck)) deck.Add(Clone(c));
            foreach (var id in g.UpgradedCards)
            {
                var c = deck.Where(c => c.Id == id && c.CurrentUpgradeLevel > 0).OrderByDescending(c => c.CurrentUpgradeLevel).FirstOrDefault();
                if (c != null) c.CurrentUpgradeLevel--;
            }
            foreach (var id in g.DowngradedCards)
            {
                var c = deck.FirstOrDefault(c => c.Id == id);
                if (c != null) c.CurrentUpgradeLevel++;
            }
            foreach (var e in g.CardsEnchanted)
            {
                var c = deck.FirstOrDefault(c => c.Id == e.Card.Id && c.Enchantment != null && c.Enchantment.Id == e.Enchantment);
                if (c != null) c.Enchantment = null;
            }
            foreach (var id in g.RelicsRemoved) relics.Add(new SerializableRelic { Id = id });
            // potions: gained on/after this floor didn't exist yet; used/discarded ones were still held
            foreach (var ch in g.PotionChoices.Where(c => c.wasPicked)) potions.Remove(ch.choice);
            foreach (var id in g.BoughtPotions) potions.Remove(id);
            potions.AddRange(g.PotionUsed);
            potions.AddRange(g.PotionDiscarded);
        }
        // undoing downgrades / older builds can exceed a card's current max upgrade level
        foreach (var c in deck)
            if (c.Id is { } id && ModelDb.GetByIdOrNull<CardModel>(id) is { } model)
                c.CurrentUpgradeLevel = Math.Clamp(c.CurrentUpgradeLevel, 0, model.MaxUpgradeLevel);
        int slots = p.MaxPotionSlotCount;
        var potionList = potions.Take(slots).Select((id, i) => new SerializablePotion { Id = id, SlotIndex = i }).ToList();
        // HP entering = HP at the end of the previous floor (this floor's stats also include post-combat healing)
        int maxHp = previous?.MaxHp ?? here.MaxHp - here.MaxHpGained + here.MaxHpLost;
        int enterHp = previous?.CurrentHp ?? here.CurrentHp + here.DamageTaken - here.HpHealed;
        return new Loadout(deck, relics, potionList, slots, Math.Clamp(enterHp, 1, Math.Max(1, maxHp)), Math.Max(1, maxHp));
    }

    static int FreeSlot(List<SerializablePotion> potions, int max)
    {
        for (int i = 0; i < max; i++) if (potions.All(p => p.SlotIndex != i)) return i;
        return max - 1;
    }

    static string Validate(ModelId character, ModelId encounter, Loadout l)
    {
        if (ModelDb.GetByIdOrNull<CharacterModel>(character) == null) return $"unknown character {character}";
        if (ModelDb.GetByIdOrNull<EncounterModel>(encounter) == null) return $"unknown encounter {encounter}";
        foreach (var c in l.Deck) if (c.Id is not { } id || ModelDb.GetByIdOrNull<CardModel>(id) == null) return $"unknown card {c.Id}";
        foreach (var r in l.Relics) if (r.Id is not { } id || ModelDb.GetByIdOrNull<RelicModel>(id) == null) return $"unknown relic {r.Id}";
        foreach (var p in l.Potions) if (p.Id is not { } id || ModelDb.GetByIdOrNull<PotionModel>(id) == null) return $"unknown potion {p.Id}";
        return "";
    }
}
