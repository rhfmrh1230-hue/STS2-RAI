using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace Sts2Sim.Learning;

/// <summary>Simulator adapter for <see cref="Encoder"/>.</summary>
public static class EncoderSession
{
    public static Encoder.Context ContextOf(CombatSession s) => new(s.Player, s.State!, s.Run, s.RoomType, s.Decision, s.PendingSelect);
    public static void WriteState(Utf8JsonWriter w, CombatSession s, IReadOnlyList<SimAction> cands) => Encoder.WriteState(w, ContextOf(s), cands);
    public static List<Creature> UnitOrder(CombatSession s) => Encoder.UnitOrder(ContextOf(s));
}
