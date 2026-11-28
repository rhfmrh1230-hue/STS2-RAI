using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;

namespace Sts2Sim.Bots;

/// <summary>Hand-tuned weights; scores are in "HP-equivalents".</summary>
public sealed record HeuristicWeights(
    double Hp = 1.0,
    double EnemyHp = 0.35,
    double EnemyBlock = 0.15,
    double EnemyAlive = 8.0,
    double PlayerBuff = 1.5,
    double PlayerDebuff = 1.5,
    double EnemyDebuff = 1.0,
    double EnemyBuff = 1.0,
    double PotionCost = 12.0,
    double PotionCostEliteFactor = 0.6,
    double PotionCostBossFactor = 0.25,
    double Star = 1.0,
    double JunkCard = 0.0,
    double Threat = 0.0,
    bool FlatPotionCost = false,
    double Win = 1000.0,
    double Death = 1000.0);

/// <summary>
/// Combat state evaluation from information visible to the player (HP, block, enemy HP, powers, displayed intents).
/// Never looks at the draw pile order or future intents.
/// </summary>
public static class Heuristic
{
    /// <summary>Damage the displayed intents will deal to the player this enemy turn (before player block).</summary>
    public static int IncomingDamage(CombatSession s)
    {
        var cs = s.State;
        if (cs == null) return 0;
        var me = s.Player.Creature;
        int total = 0;
        foreach (var e in cs.Enemies)
        {
            if (!e.IsAlive || e.Monster == null) continue;
            foreach (var intent in e.Monster.NextMove.Intents)
                if (intent is AttackIntent atk)
                    total += atk.GetTotalDamage([me], e);
        }
        return total;
    }

    /// <summary>Value of ending the turn now, estimating the enemy turn from intents.</summary>
    public static double BeforeEndTurn(CombatSession s, int rootPotions, HeuristicWeights w)
    {
        if (s.IsOver) return Terminal(s, rootPotions, w);
        var me = s.Player.Creature;
        int unblocked = Math.Max(0, IncomingDamage(s) - me.Block);
        int hpAfter = me.CurrentHp - unblocked;
        if (unblocked > 0 && me.Powers.Any(p => p.Id.Entry == "THE_GAMBIT_POWER")) hpAfter = 0; // dies when damaged
        return Score(s, hpAfter, rootPotions, w, beforeEnemyTurn: true);
    }

    /// <summary>Value after the enemy turn was actually simulated (start of the next player turn).</summary>
    public static double AfterEnemyTurn(CombatSession s, int rootPotions, HeuristicWeights w) =>
        s.IsOver ? Terminal(s, rootPotions, w) : Score(s, s.Player.Creature.CurrentHp, rootPotions, w);

    public static double Terminal(CombatSession s, int rootPotions, HeuristicWeights w)
    {
        int used = Math.Max(0, rootPotions - s.Player.Potions.Count());
        return s.Won
            ? w.Win + s.Player.Creature.CurrentHp * w.Hp - used * PotionCost(s, w)
            : -w.Death;
    }

    /// <summary>Potions are a run resource; spending them is cheaper in fights that matter more.</summary>
    public static double PotionCost(CombatSession s, HeuristicWeights w) => w.FlatPotionCost ? w.PotionCost : s.RoomType switch
    {
        MegaCrit.Sts2.Core.Rooms.RoomType.Boss => w.PotionCost * w.PotionCostBossFactor,
        MegaCrit.Sts2.Core.Rooms.RoomType.Elite => w.PotionCost * w.PotionCostEliteFactor,
        _ => w.PotionCost,
    };

    /// <summary>Powers whose meaning is "you/they die at a threshold"; handled explicitly, not as generic buffs.</summary>
    static readonly HashSet<string> SpecialPowers = ["SANDPIT_POWER", "DOOM_POWER", "THE_GAMBIT_POWER"];

    static double Score(CombatSession s, int hpEstimate, int rootPotions, HeuristicWeights w, bool beforeEnemyTurn = false)
    {
        if (hpEstimate <= 0) return -w.Death / 2 + hpEstimate; // dying is catastrophic but rank by how badly
        double v = hpEstimate * w.Hp;
        var cs = s.State;
        if (cs != null)
            foreach (var e in cs.Enemies.Where(e => e.IsAlive))
            {
                // Doom kills at end of turn once HP <= doom: count stacked doom as damage already dealt
                int doom = e.Powers.Where(p => p.Id.Entry == "DOOM_POWER").Sum(p => p.Amount);
                if (doom >= e.CurrentHp) { v -= 2; continue; }
                v -= (e.CurrentHp - doom) * w.EnemyHp + e.Block * w.EnemyBlock + w.EnemyAlive;
                // a living attacker keeps hitting: weigh it by its displayed attack (rewards focus-firing the dangerous one)
                if (w.Threat != 0 && e.Monster != null)
                    foreach (var intent in e.Monster.NextMove.Intents)
                        if (intent is AttackIntent atk) v -= w.Threat * atk.GetTotalDamage([s.Player.Creature], e);
                v += PowerTerm(e, buff: -w.EnemyBuff, debuff: w.EnemyDebuff);
                // Sandpit (The Insatiable): counts down each enemy turn; at 0 the player is eaten
                foreach (var sp in e.Powers.Where(p => p.Id.Entry == "SANDPIT_POWER"))
                {
                    int turnsLeft = beforeEnemyTurn ? sp.Amount - 1 : sp.Amount;
                    v -= turnsLeft <= 0 ? w.Death : w.Death * 0.5 / (turnsLeft * turnsLeft);
                }
            }
        v += PowerTerm(s.Player.Creature, buff: w.PlayerBuff, debuff: -w.PlayerDebuff);
        v -= Math.Max(0, rootPotions - s.Player.Potions.Count()) * PotionCost(s, w);
        v += (s.Player.PlayerCombatState?.Stars ?? 0) * w.Star;
        if (w.JunkCard != 0 && s.Player.PlayerCombatState is { } pcs)
        {
            // status/curse cards still in circulation dilute every future draw (Dazed from Entomancer, Infection, Burns...)
            int junk = pcs.Hand.Cards.Concat(pcs.DrawPile.Cards).Concat(pcs.DiscardPile.Cards)
                .Count(c => c.Type is MegaCrit.Sts2.Core.Entities.Cards.CardType.Status or MegaCrit.Sts2.Core.Entities.Cards.CardType.Curse);
            v -= junk * w.JunkCard;
        }
        return v;
    }

    static double PowerTerm(Creature c, double buff, double debuff)
    {
        double v = 0;
        foreach (var p in c.Powers)
        {
            if (SpecialPowers.Contains(p.Id.Entry)) continue;
            double mag = Math.Clamp(Math.Abs(p.Amount), 1, 10);
            v += p.Type switch { PowerType.Buff => buff * mag, PowerType.Debuff => debuff * mag, _ => 0 };
        }
        return v;
    }
}
