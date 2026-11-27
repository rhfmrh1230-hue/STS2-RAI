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
        int hpAfter = me.CurrentHp - Math.Max(0, IncomingDamage(s) - me.Block);
        return Score(s, hpAfter, rootPotions, w);
    }

    /// <summary>Value after the enemy turn was actually simulated (start of the next player turn).</summary>
    public static double AfterEnemyTurn(CombatSession s, int rootPotions, HeuristicWeights w) =>
        s.IsOver ? Terminal(s, rootPotions, w) : Score(s, s.Player.Creature.CurrentHp, rootPotions, w);

    public static double Terminal(CombatSession s, int rootPotions, HeuristicWeights w)
    {
        int used = Math.Max(0, rootPotions - s.Player.Potions.Count());
        return s.Won
            ? w.Win + s.Player.Creature.CurrentHp * w.Hp - used * w.PotionCost
            : -w.Death;
    }

    static double Score(CombatSession s, int hpEstimate, int rootPotions, HeuristicWeights w)
    {
        if (hpEstimate <= 0) return -w.Death / 2 + hpEstimate; // dying is catastrophic but rank by how badly
        double v = hpEstimate * w.Hp;
        var cs = s.State;
        if (cs != null)
            foreach (var e in cs.Enemies.Where(e => e.IsAlive))
            {
                v -= e.CurrentHp * w.EnemyHp + e.Block * w.EnemyBlock + w.EnemyAlive;
                v += PowerTerm(e, buff: -w.EnemyBuff, debuff: w.EnemyDebuff);
            }
        v += PowerTerm(s.Player.Creature, buff: w.PlayerBuff, debuff: -w.PlayerDebuff);
        v -= Math.Max(0, rootPotions - s.Player.Potions.Count()) * w.PotionCost;
        return v;
    }

    static double PowerTerm(Creature c, double buff, double debuff)
    {
        double v = 0;
        foreach (var p in c.Powers)
        {
            double mag = Math.Clamp(Math.Abs(p.Amount), 1, 10);
            v += p.Type switch { PowerType.Buff => buff * mag, PowerType.Debuff => debuff * mag, _ => 0 };
        }
        return v;
    }
}
