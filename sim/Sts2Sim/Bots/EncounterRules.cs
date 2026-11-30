using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Monsters;

namespace Sts2Sim.Bots;

/// <summary>
/// Encounter-specific evaluation terms for the oracle's frontier (states kept between turns). The learned value net
/// has seen few fights of each elite/boss, so mechanics whose cost shows up several turns later are added explicitly.
/// Terms are in frontier-score units (oracle value scale: 60 = one whole win probability) and are added to the value.
///
/// Source of the per-encounter strategy: the Korean wiki page "Slay the Spire 2/몬스터" (patterns + counters, read in
/// full 2026-11-29) and the game code. Generic terms, weighted per encounter:
///   Junk   status/curse cards still in hand/draw/discard (Infection, Burn, Wound, Wither, Dazed, Beckon ...)
///   Str    enemy Strength (growing damage: kill before it scales)
///   Race   remaining enemy HP fraction (tempo: the fight gets worse every turn)
///   Debuff Weak/Frail/Vulnerable on the player
/// plus encounter mechanics (thresholds, countdowns, revives, kill priority).
/// The whole profile of an encounter is scaled by ENC_SCALE_&lt;ENCOUNTER&gt; (or ENC_SCALE for all) for tuning;
/// ENC_RULES=0 disables everything.
/// </summary>
public static class EncounterRules
{
    public sealed record Profile(double Junk = 0, double Str = 0, double Race = 0, double Debuff = 0);

    static readonly Dictionary<string, Profile> Profiles = new()
    {
        // ---- act 1 elites
        ["PHROG_PARASITE_ELITE"] = new(Junk: 4, Str: 2, Race: 20),          // Infection x3 every 2 turns; kill the body within ~4 turns
        ["BYGONE_EFFIGY_ELITE"] = new(Race: 25),                            // asleep, +10 Str, then 23-25 every turn: kill in ~3 turns
        ["BYRDONIS_ELITE"] = new(Str: 2, Race: 15),                         // +1 Str every turn
        ["TERROR_EEL_ELITE"] = new(Race: 10, Debuff: 1),                    // vigor + 99 Vulnerable after the 50% stun
        ["SKULKING_COLONY_ELITE"] = new(Str: 1),                            // 20/turn damage cap: a long, balanced fight
        ["PHANTASMAL_GARDENERS_ELITE"] = new(Str: 1, Race: 10),             // 4 bodies, block on first hit: focus fire / AoE
        // ---- act 2 elites
        ["INFESTED_PRISMS_ELITE"] = new(Race: 15),
        ["DECIMILLIPEDE_ELITE"] = new(Str: 1, Debuff: 1),                   // + revive rule below
        ["ENTOMANCER_ELITE"] = new(Junk: 2, Str: 1, Race: 15),              // attack hits add Dazed; kill fast
        // ---- act 3 elites
        ["MECHA_KNIGHT_ELITE"] = new(Junk: 3, Str: 1.5, Race: 15),          // Burn x4, +5 Str cycle
        ["KNIGHTS_ELITE"] = new(Str: 1.5, Race: 10, Debuff: 1),             // + Magi Knight first (rule below)
        ["SOUL_NEXUS_ELITE"] = new(Race: 10, Debuff: 1.5),
        // ---- act 1 bosses
        ["VANTOM_BOSS"] = new(Junk: 3, Str: 1.5, Race: 15),                 // Wound x3 per cycle, +2/3 Str
        ["THE_KIN_BOSS"] = new(Str: 1, Race: 10, Debuff: 1),
        ["CEREMONIAL_BEAST_BOSS"] = new(Str: 3),                            // + race to the 150/160 HP stun (rule below)
        ["SOUL_FYSH_BOSS"] = new(Junk: 2, Debuff: 1),                       // Beckon stays in the deck (HP loss)
        ["WATERFALL_GIANT_BOSS"] = new(Debuff: 1),                          // + Steam Eruption rule below
        ["LAGAVULIN_MATRIARCH_BOSS"] = new(Junk: 2),                        // + asleep setup / awake race (rule below; user notes)
        // ---- act 2 bosses
        ["KNOWLEDGE_DEMON_BOSS"] = new(Junk: 1.5, Str: 2, Race: 15),        // fastest-scaling boss (+Str, heals 30)
        ["THE_INSATIABLE_BOSS"] = new(Str: 1.5, Race: 10),                  // + Sandpit countdown rule below
        ["KAISER_CRAB_BOSS"] = new(Str: 1.5, Race: 10, Debuff: 1),          // + Rocket first (rule below)
        // ---- act 3 bosses
        ["TEST_SUBJECT_BOSS"] = new(Junk: 3, Str: 2, Race: 15),             // skills feed Enrage in phase 1; Burns in phase 3
        ["QUEEN_BOSS"] = new(Str: 1.5, Race: 10, Debuff: 1.5),
        ["AEONGLASS_BOSS"] = new(Junk: 1.5, Str: 2, Race: 25),              // tempo matters more than Withers (wiki)
    };

    static double Env(string name, double def) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : def;

    public static readonly bool Enabled = Environment.GetEnvironmentVariable("ENC_RULES") != "0";
    static readonly Dictionary<string, double> ScaleCache = new();

    static double Scale(string enc)
    {
        if (!ScaleCache.TryGetValue(enc, out var k)) ScaleCache[enc] = k = Env("ENC_SCALE_" + enc, Env("ENC_SCALE", 1.0));
        return k;
    }

    static int Pw(Creature c, string id) => c.Powers.Where(p => p.Id.Entry == id).Sum(p => p.Amount);

    public static double Adjust(CombatSession s)
    {
        if (!Enabled || s.State == null) return 0;
        string enc = s.Snapshot.EncounterId;
        if (!Profiles.TryGetValue(enc, out var pf)) return 0;
        double k = Scale(enc);
        if (k == 0) return 0;
        var player = s.Player.Creature;
        var enemies = s.State.Enemies.ToList();
        var alive = enemies.Where(e => e.IsAlive).ToList();
        double v = 0;

        var pcs = s.Player.PlayerCombatState;
        if (pf.Junk != 0 && pcs != null)
        {
            int witherLevel = alive.Select(e => e.Monster).OfType<Aeonglass>().FirstOrDefault()?.WitherUpgradeCount ?? 0;
            double junk = 0;
            foreach (var c in pcs.Hand.Cards.Concat(pcs.DrawPile.Cards).Concat(pcs.DiscardPile.Cards))
                if (c.Type is CardType.Status or CardType.Curse) junk += c is Wither ? 1 + witherLevel : 1;
            v -= pf.Junk * junk;
        }
        if (pf.Str != 0) v -= pf.Str * alive.Sum(e => Math.Max(0, Pw(e, "STRENGTH_POWER")));
        if (pf.Race != 0)
        {
            double hp = alive.Sum(e => (double)e.CurrentHp), max = enemies.Sum(e => (double)Math.Max(1, e.MaxHp));
            v -= pf.Race * Math.Min(1.0, hp / Math.Max(1, max));
        }
        if (pf.Debuff != 0) v -= pf.Debuff * (Pw(player, "WEAK_POWER") + Pw(player, "FRAIL_POWER") + Pw(player, "VULNERABLE_POWER"));

        switch (enc)
        {
            case "DECIMILLIPEDE_ELITE":
            {
                // Reattach: a dead segment revives at 25 HP after 2 turns while another lives -> it is not really dead
                int dead = enemies.Count(e => !e.IsAlive && e.Monster is DecimillipedeSegment);
                if (alive.Any(e => e.Monster is DecimillipedeSegment)) v -= dead * 8;
                break;
            }
            case "KNIGHTS_ELITE":
                // wiki: Magi Knight first (Dampen strips upgrades, Magic Bomb 35-40)
                if (alive.Any(e => e.Monster is MagiKnight)) v -= 8;
                break;
            case "KAISER_CRAB_BOSS":
                // usually kill Rocket (31-35 laser) first
                if (alive.FirstOrDefault(e => e.Monster is Rocket) is { } rocket) v -= 10 * rocket.CurrentHp / (double)Math.Max(1, rocket.MaxHp);
                break;
            case "CEREMONIAL_BEAST_BOSS":
                // phase 1: +2 Str every turn until HP <= Plow threshold (150/160) stuns it and resets its Strength
                foreach (var e in alive)
                    if (Pw(e, "PLOW_POWER") is int th and > 0)
                        v -= 25 * Math.Clamp((e.CurrentHp - th) / (double)Math.Max(1, e.MaxHp - th), 0, 1);
                break;
            case "WATERFALL_GIANT_BOSS":
                // at 0 HP it self-destructs next turn for its Steam Eruption stacks: keep stacks low, keep HP above them
                foreach (var e in alive)
                {
                    int steam = Pw(e, "STEAM_ERUPTION_POWER");
                    v -= 0.4 * steam;
                    if (steam > 0 && e.CurrentHp < e.MaxHp * 0.25) v -= 1.0 * Math.Max(0, steam - player.CurrentHp - player.Block);
                }
                break;
            case "LAGAVULIN_MATRIARCH_BOSS":
                // (user notes) asleep for 3 turns unless it loses HP: do every setup that does not wake it - powers,
                // Doom, cycling the deck to exhaust statuses (Junk term); poison wakes it, so only when really needed.
                // Once awake it drains 2 Str/Dex every cycle: kill fast.
                foreach (var e in alive)
                {
                    if (Pw(e, "ASLEEP_POWER") > 0)
                    {
                        v += 2 * player.Powers.Count(p => p.Type == MegaCrit.Sts2.Core.Entities.Powers.PowerType.Buff);
                        v += 0.3 * Pw(e, "DOOM_POWER");
                        v -= 1.5 * Pw(e, "POISON_POWER");
                    }
                    else
                    {
                        v -= 25 * e.CurrentHp / (double)Math.Max(1, e.MaxHp);
                        v -= 2 * (Math.Max(0, -Pw(player, "STRENGTH_POWER")) + Math.Max(0, -Pw(player, "DEXTERITY_POWER")));
                    }
                }
                break;
            case "THE_INSATIABLE_BOSS":
                // Sandpit 0 = instant loss (ignores revives)
                foreach (var e in alive)
                    if (e.Powers.FirstOrDefault(p => p.Id.Entry == "SANDPIT_POWER") is { } sp)
                        v -= sp.Amount <= 1 ? 40 : 30.0 / (sp.Amount * sp.Amount);
                break;
        }
        return k * v;
    }
}
