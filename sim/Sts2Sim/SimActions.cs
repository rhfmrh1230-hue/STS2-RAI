using System.Collections.Immutable;
using MegaCrit.Sts2.Core.Models;

namespace Sts2Sim;

// Decision types shared by the simulator and the in-game advisor mod (mod/RaiAdvisor links this file).

/// <summary>An agent decision. Serializable by value; a combat is fully determined by its base + action list.</summary>
public abstract record SimAction;
/// <summary>Play the card at <paramref name="HandIndex"/>; <paramref name="TargetId"/> is a Creature.CombatId (null = untargeted).</summary>
public sealed record PlayCard(int HandIndex, uint? TargetId) : SimAction;
public sealed record EndTurn : SimAction;
public sealed record UsePotion(int Slot, uint? TargetId) : SimAction;
/// <summary>Answer a pending card-selection prompt with option indices.</summary>
public sealed record Choose(ImmutableArray<int> Indices) : SimAction
{
    public override string ToString() => $"Choose([{string.Join(",", Indices)}])";
    // value equality on contents (ImmutableArray compares by reference)
    public bool Equals(Choose? other) => other is not null && Indices.AsSpan().SequenceEqual(other.Indices.AsSpan());
    public override int GetHashCode() { var h = new HashCode(); foreach (var i in Indices) h.Add(i); return h.ToHashCode(); }
}

/// <summary>
/// Determinization: re-randomize hidden information (draw pile order and all combat RNG streams: shuffles, generated
/// cards, monster AI, random targets, ...) from <paramref name="Seed"/>. Used before look-ahead so search cannot exploit
/// the real future. Recorded like any action, so snapshots containing it restore exactly.
/// </summary>
public sealed record Reseed(ulong Seed) : SimAction;

public enum DecisionKind { Play, CardSelect, CombatOver }

public sealed record CardSelectPrompt(IReadOnlyList<CardModel> Options, int MinSelect, int MaxSelect)
{
    public static bool IsKnowledgeCurse(IReadOnlyList<CardModel> cards) =>
        cards.Count == 2 && cards.All(c => c is MegaCrit.Sts2.Core.Models.Monsters.KnowledgeDemon.IChoosable);
}
