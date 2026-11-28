using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using Sts2Sim.Learning;

namespace Sts2Sim.Runs;

/// <summary>
/// The human's card-reward decisions from run-history files, as run-net training samples in exactly the
/// <see cref="NetRunPolicy"/> record format (same <see cref="RunFeatures"/> state/candidate layout, decision kind
/// CardReward, candidates = offered cards + Skip). The deck/relics/potions at each reward are rebuilt backwards from the
/// final deck (<see cref="RunHistoryScenarios.LoadoutEntering"/>: cards gained on that floor are not in it yet).
/// The act boss context comes from the boss rooms the human reached in that act (0 when the run ended earlier).
/// </summary>
public static class HumanPicks
{
    public static (int samples, int runs) Write(IEnumerable<string> files, string outPath, List<string> skipped, string kindsCsv = "card")
    {
        var kinds = kindsCsv.Split(',').ToHashSet();
        using var w = new StreamWriter(new GZipStream(File.Create(outPath), CompressionLevel.Fastest), new UTF8Encoding(false));
        int n = 0, runs = 0;
        foreach (var f in files)
        {
            string name = Path.GetFileNameWithoutExtension(f);
            RunHistory h;
            try { h = RunHistoryScenarios.Load(f); } catch (Exception e) { skipped.Add($"{name}: {e.Message.Split('\n')[0]}"); continue; }
            if (h.Players.Count != 1 || h.GameMode != GameMode.Standard) continue; // abandoned runs kept: picks before quitting are still the human's
            var p = h.Players[0];
            var floors = h.MapPointHistory.SelectMany((act, ai) => act.Select((e, k) => (entry: e, act: ai, actFloor: k + 1))).ToList();
            int final = floors.Count;
            double ret = final / 50.0 + (h.Win ? 1 : 0);
            var bosses = h.MapPointHistory.Select(act => act.SelectMany(e => e.Rooms).Where(r => r.RoomType == RoomType.Boss && r.ModelId != null)
                .Select(r => r.ModelId!.Entry).ToList()).ToList();
            int before = n;
            // map choices need the regenerated map (same seed); runs whose path does not reconstruct just skip them
            var path = kinds.Contains("map") ? SeedReplay.FindPath(h) : null;
            void Emit(RunFeatures.Sample x, int a, int floor, string kind)
            {
                using var ms = new MemoryStream();
                using (var jw = new Utf8JsonWriter(ms))
                {
                    jw.WriteStartObject();
                    jw.WriteString("run", "H" + name);
                    jw.WriteNumber("ret", ret);
                    jw.WriteNumber("won", h.Win ? 1 : 0);
                    jw.WriteNumber("final", final);
                    jw.WriteNumber("asc", h.Ascension);
                    jw.WriteString("kind", kind);
                    jw.WriteNumber("a", a);
                    jw.WriteNumber("lp", 0);
                    jw.WriteNumber("floor", floor);
                    RunFeatures.WriteJson(jw, x);
                    jw.WriteEndObject();
                }
                w.WriteLine(Encoding.UTF8.GetString(ms.ToArray()));
                n++;
            }
            for (int i = 0; i < floors.Count; i++)
            {
                var (entry, act, actFloor) = floors[i];
                if (entry.PlayerStats.Count == 0) continue;
                var st = entry.PlayerStats[0];
                int floor = i + 1;
                Loadout lo;
                try
                {
                    var later = floors.Skip(i).Select(x => x.entry.PlayerStats[0]).Reverse().ToList();
                    var prev = i > 0 && floors[i - 1].entry.PlayerStats.Count > 0 ? floors[i - 1].entry.PlayerStats[0] : null;
                    lo = RunHistoryScenarios.LoadoutEntering(p, floor, later, st, prev);
                }
                catch (Exception e) { skipped.Add($"{name}@{floor}: {e.GetType().Name}"); continue; }
                var bossCtx = act < bosses.Count ? bosses[act] : [];
                // map: which of the reachable rooms the human walked into (state = entering this floor)
                if (path?.Choices.TryGetValue(floor, out var mc) == true && mc.options.Count > 1)
                {
                    var x = State(h, p.Character.Entry, lo, st, act, actFloor, floor, bossCtx, RunDecision.Map, lo.CurrentHp);
                    foreach (var o in mc.options.Take(RunFeatures.Cands)) RunFeatures.AddCand(x, RunFeatures.RoomTok(o.PointType), RunFeatures.PathStats(o));
                    if (mc.chosen < x.NCands) Emit(x, mc.chosen, floor, "map");
                }
                // rest site: heal / smith (+ the relic-granted option the human used)
                if (kinds.Contains("rest") && st.RestSiteChoices.Count > 0)
                {
                    var opts = new List<string> { "HEAL", "SMITH" };
                    foreach (var c in st.RestSiteChoices) if (!opts.Contains(c)) opts.Add(c);
                    var x = State(h, p.Character.Entry, lo, st, act, actFloor, floor, bossCtx, RunDecision.Rest, lo.CurrentHp);
                    foreach (var o in opts) RunFeatures.AddCand(x, RunFeatures.RestTok(o));
                    Emit(x, opts.IndexOf(st.RestSiteChoices[0]), floor, "rest");
                }
                // smith: which upgradable card the human upgraded (same candidates/features as NetRunPolicy.ChooseCards)
                if (kinds.Contains("upgrade") && st.RestSiteChoices.Contains("SMITH") && st.UpgradedCards.Count == 1)
                {
                    var opts = lo.Deck.Select(c => (c, m: c.Id is { } cid ? ModelDb.GetByIdOrNull<CardModel>(cid) : null))
                        .Where(t => t.m != null && t.c.CurrentUpgradeLevel < t.m.MaxUpgradeLevel).ToList();
                    int pick = opts.FindIndex(t => t.c.Id == st.UpgradedCards[0]);
                    if (pick >= 0 && opts.Count > 1 && opts.Count <= RunFeatures.Cands)
                    {
                        var x = State(h, p.Character.Entry, lo, st, act, actFloor, floor, bossCtx, RunDecision.DeckSelect, lo.CurrentHp, 1, 1);
                        foreach (var (c, m) in opts) RunFeatures.AddCand(x, RunFeatures.CardTok(c.Id!.Entry), c.CurrentUpgradeLevel, (int)m!.Type / 5f);
                        Emit(x, pick, floor, "upgrade");
                    }
                }
                // ancients (Neow and act-start ancients): offered relics, the one taken
                if (kinds.Contains("ancient") && st.AncientChoices.Count > 1 && st.AncientChoices.Any(c => c.WasChosen))
                {
                    var x = State(h, p.Character.Entry, lo, st, act, actFloor, floor, bossCtx, RunDecision.Event, lo.CurrentHp);
                    foreach (var c in st.AncientChoices.Take(RunFeatures.Cands)) RunFeatures.AddCand(x, RunFeatures.AncientTok(c.TextKey), 0, 0, 1);
                    Emit(x, st.AncientChoices.FindIndex(c => c.WasChosen), floor, "ancient");
                }
                if (!kinds.Contains("card") || st.CardChoices.Count == 0) continue;
                if (!entry.Rooms.Any(r => r.RoomType is RoomType.Monster or RoomType.Elite or RoomType.Boss)) continue; // combat rewards only
                foreach (var group in Chunks(st.CardChoices))
                {
                    var x = State(h, p.Character.Entry, lo, st, act, actFloor, floor, bossCtx);
                    int pick = -1;
                    for (int k = 0; k < group.Count && k < RunFeatures.Cands - 1; k++)
                    {
                        var c = group[k].Card;
                        var model = c.Id is { } id ? ModelDb.GetByIdOrNull<CardModel>(id) : null;
                        RunFeatures.AddCand(x, RunFeatures.CardTok(c.Id?.Entry ?? ""), c.CurrentUpgradeLevel, (int)(model?.Rarity ?? 0) / 5f);
                        if (group[k].wasPicked) pick = k;
                    }
                    int nCards = x.NCands;
                    RunFeatures.AddCand(x, RunFeatures.SpecialTok(RunFeatures.SkipToken));
                    Emit(x, pick >= 0 ? pick : nCards, floor, "card");
                }
            }
            if (n > before) runs++;
        }
        return (n, runs);
    }

    /// <summary>A floor's card choices can hold several rewards (e.g. Prayer Wheel): split them into equal screens.</summary>
    static IEnumerable<List<CardChoiceHistoryEntry>> Chunks(List<CardChoiceHistoryEntry> all)
    {
        int n = all.Count, size = n <= 5 ? n : n % 3 == 0 ? 3 : n % 4 == 0 ? 4 : n % 5 == 0 ? 5 : 0;
        if (size == 0) yield break;
        for (int i = 0; i < n; i += size) yield return all.GetRange(i, size);
    }

    static RunFeatures.Sample State(RunHistory h, string character, Loadout lo, PlayerMapPointHistoryEntry st, int act, int actFloor, int floor, List<string> bosses,
        RunDecision kind = RunDecision.CardReward, int? hpOverride = null, int promptMin = 0, int promptMax = 0)
    {
        var x = new RunFeatures.Sample();
        var cards = lo.Deck.Select(c => (c, m: c.Id is { } id ? ModelDb.GetByIdOrNull<CardModel>(id) : null)).ToList();
        int hp = hpOverride ?? st.CurrentHp, maxHp = Math.Max(1, hpOverride != null ? lo.MaxHp : st.MaxHp);
        double[] g =
        [
            hp / 100.0, maxHp / 100.0, hp / (double)maxHp, st.CurrentGold / 300.0,
            act / 3.0, floor / 50.0, actFloor / 17.0, h.Ascension / 10.0,
            cards.Count / 40.0, lo.Potions.Count / 5.0, lo.MaxPotionSlots / 5.0, lo.Relics.Count / 20.0,
            promptMin / 5.0, promptMax / 5.0, cards.Count(k => k.c.CurrentUpgradeLevel > 0) / 20.0,
            cards.Count(k => k.m?.Type == CardType.Attack) / 20.0, cards.Count(k => k.m?.Type == CardType.Skill) / 20.0,
            cards.Count(k => k.m?.Type == CardType.Power) / 10.0,
        ];
        for (int i = 0; i < g.Length; i++) x.G[i] = (float)Math.Clamp(g[i], -10, 10);
        x.G[18 + (int)kind] = 1;
        x.Ch[0] = Vocab.Characters.GetValueOrDefault(character);
        int d = 0;
        foreach (var grp in cards.GroupBy(k => k.c.Id?.Entry ?? ""))
        {
            if (d >= RunFeatures.Deck) break;
            x.DeckC[d] = RunFeatures.CardTok(grp.Key);
            x.DeckN[d * 2] = grp.Count() / 3f;
            x.DeckN[d * 2 + 1] = grp.Count(k => k.c.CurrentUpgradeLevel > 0) / 3f;
            d++;
        }
        int ri = 0;
        foreach (var rel in lo.Relics) { if (ri >= RunFeatures.RelicN - RunFeatures.ContextSlots) break; x.Relics[ri++] = RunFeatures.RelicTok(rel.Id?.Entry ?? ""); }
        if (bosses.Count > 0) x.Relics[RunFeatures.RelicN - 2] = RunFeatures.EncounterTok(bosses[0]);
        if (bosses.Count > 1) x.Relics[RunFeatures.RelicN - 1] = RunFeatures.EncounterTok(bosses[1]);
        int pi = 0;
        foreach (var pot in lo.Potions.OrderBy(q => q.SlotIndex)) { if (pi >= RunFeatures.PotionN) break; x.Potions[pi++] = RunFeatures.PotionTok(pot.Id?.Entry ?? ""); }
        return x;
    }
}
