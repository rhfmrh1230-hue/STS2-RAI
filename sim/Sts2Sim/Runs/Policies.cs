using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.TestSupport;
using Sts2Sim.Bots;

namespace Sts2Sim.Runs;

/// <summary>Baseline out-of-combat policy: simple rules + randomness. Combat is delegated to <paramref name="combat"/>.</summary>
public class SimpleRunPolicy(ICombatBot combat, int seed = 0) : IRunPolicy
{
    protected readonly Random Rng = new(seed);
    public ICombatBot Combat => combat;

    public virtual MapPoint ChooseMapPoint(RunSession r, IReadOnlyList<MapPoint> options) => options[Rng.Next(options.Count)];

    public virtual int ChooseEventOption(RunSession r, EventModel ev, IReadOnlyList<EventOption> options)
    {
        // avoid options flagged as lethal for the player
        var safe = Enumerable.Range(0, options.Count).Where(i => options[i].WillKillPlayer?.Invoke(r.Player) != true).ToList();
        return safe.Count > 0 ? safe[Rng.Next(safe.Count)] : 0;
    }

    public virtual int ChooseRestOption(RunSession r, IReadOnlyList<RestSiteOption> options)
    {
        var c = r.Player.Creature;
        int heal = Index(options, "HEAL"), smith = Index(options, "SMITH");
        if (heal >= 0 && (c.CurrentHp < c.MaxHp * 0.55 || smith < 0)) return heal;
        if (smith >= 0) return smith;
        return Rng.Next(options.Count);
    }

    protected static int Index(IReadOnlyList<RestSiteOption> o, string id)
    {
        for (int i = 0; i < o.Count; i++) if (o[i].OptionId == id) return i;
        return -1;
    }

    public virtual CardRewardSelection ChooseCardReward(RunSession r, IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
    {
        if (options.Count == 0 || Rng.NextDouble() < 0.15) return default; // skip
        return new CardRewardSelection { card = options[Rng.Next(options.Count)].Card };
    }

    public virtual IReadOnlyList<int> ChooseCards(RunSession r, IReadOnlyList<CardModel> options, int min, int max)
    {
        int k = Math.Clamp(Math.Max(min, Math.Min(max, 1)), 0, options.Count);
        return Enumerable.Range(0, options.Count).OrderBy(_ => Rng.Next()).Take(k).ToList();
    }

    public virtual bool TakeReward(RunSession r, Reward reward) => reward switch
    {
        PotionReward => r.Player.HasOpenPotionSlots,
        _ => true,
    };

    public virtual MerchantEntry? ChoosePurchase(RunSession r, IReadOnlyList<MerchantEntry> affordable)
    {
        if (affordable.Count == 0 || Rng.NextDouble() < 0.4) return null;
        var removal = affordable.OfType<MerchantCardRemovalEntry>().FirstOrDefault();
        if (removal != null && Rng.NextDouble() < 0.5) return removal;
        var choices = affordable.Where(e => e is not MerchantPotionEntry || r.Player.HasOpenPotionSlots).ToList();
        return choices.Count == 0 ? null : choices[Rng.Next(choices.Count)];
    }
}

/// <summary>
/// Wraps a policy and forces one event choice (an option whose text key contains <paramref name="option"/>), then
/// answers the next card prompt with cards of id <paramref name="cardId"/> (unupgraded first). E.g. Empty Cage removing
/// two Strikes. Re-arms whenever the option is chosen again (after a checkpoint restore).
/// </summary>
public sealed class ForcedChoicePolicy(IRunPolicy inner, string option, string? cardId) : IRunPolicy
{
    bool _armed;
    public ICombatBot Combat => inner.Combat;
    public MapPoint ChooseMapPoint(RunSession r, IReadOnlyList<MapPoint> options) => inner.ChooseMapPoint(r, options);

    public int ChooseEventOption(RunSession r, EventModel ev, IReadOnlyList<EventOption> options)
    {
        for (int i = 0; i < options.Count; i++)
            if (options[i].TextKey.Contains(option, StringComparison.OrdinalIgnoreCase)) { _armed = cardId != null; return i; }
        return inner.ChooseEventOption(r, ev, options);
    }

    public IReadOnlyList<int> ChooseCards(RunSession r, IReadOnlyList<CardModel> options, int min, int max)
    {
        if (!_armed) return inner.ChooseCards(r, options, min, max);
        _armed = false;
        var pick = Enumerable.Range(0, options.Count).Where(i => options[i].Id.Entry == cardId)
            .OrderBy(i => options[i].CurrentUpgradeLevel).Take(max).ToList();
        if (pick.Count < min) pick.AddRange(inner.ChooseCards(r, options, min, max).Where(i => !pick.Contains(i)).Take(min - pick.Count));
        return pick;
    }

    public int ChooseRestOption(RunSession r, IReadOnlyList<RestSiteOption> options) => inner.ChooseRestOption(r, options);
    public CardRewardSelection ChooseCardReward(RunSession r, IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives) =>
        inner.ChooseCardReward(r, options, alternatives);
    public bool TakeReward(RunSession r, Reward reward) => inner.TakeReward(r, reward);
    public MerchantEntry? ChoosePurchase(RunSession r, IReadOnlyList<MerchantEntry> affordable) => inner.ChoosePurchase(r, affordable);
}
