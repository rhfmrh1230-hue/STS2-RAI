using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2Sim;

/// <summary>
/// Same-seed reconstruction of a recorded run's combats. The game seeds each monster's AI RNG from
/// run seed + map column + map row + act index + combat id (CombatState.CreateCreature), so with the run's real seed
/// and the map coordinate of each fight the enemies roll exactly as in the human's game. The map coordinates are not in
/// the run history: regenerate every act's map from the seed (same generator the game uses) and find the path whose
/// room types match the recorded floors. (The draw-pile shuffle and monster HP rolls come from run-wide RNG streams
/// that depend on all earlier play, so they still differ.)
/// </summary>
public static class SeedReplay
{
    public sealed record FloorCoord(int Floor, int Act, int Col, int Row);

    public sealed record PathResult(Dictionary<int, FloorCoord> Floors, int Paths, string? Error)
    {
        /// <summary>Per floor: the rooms reachable from the previous floor (map order) and which one the human entered.</summary>
        public Dictionary<int, (List<MapPoint> options, int chosen)> Choices { get; } = new();
        /// <summary>Value added to the run seed for monsters spawned on this floor (col + row + act index).</summary>
        public long? Offset(int floor) => Floors.TryGetValue(floor, out var c) ? c.Col + c.Row + c.Act : null;
    }

    public static PathResult FindPath(RunHistory h)
    {
        var floors = new Dictionary<int, FloorCoord>();
        var choices = new Dictionary<int, (List<MapPoint> options, int chosen)>();
        PathResult Result(int paths, string? err) { var r = new PathResult(floors, paths, err); foreach (var kv in choices) r.Choices[kv.Key] = kv.Value; return r; }
        try
        {
            CombatSession.ResetGlobals();
            var p = h.Players[0];
            var player = Player.CreateForNewRun(ModelDb.AllCharacters.First(c => c.Id == p.Character), UnlockState.all, 1uL);
            var acts = h.Acts.Select(id => ModelDb.All.OfType<ActModel>().First(a => a.Id == id)).ToList();
            var run = RunState.CreateForTest(players: [player], acts: acts, ascensionLevel: h.Ascension, seed: h.Seed);
            LocalContext.NetId = 1;
            RunManager.Instance.SetUpTest(run, new NetSingleplayerGameService());
            RunManager.Instance.GenerateRooms();
            int floorBase = 0, paths = 1;
            var added = new HashSet<MegaCrit.Sts2.Core.Saves.Runs.SerializableRelic>();
            var addedCards = new HashSet<(int floor, ModelId id)>();
            for (int ai = 0; ai < h.MapPointHistory.Count && ai < run.Acts.Count; ai++)
            {
                run.CurrentActIndex = ai;
                var want = h.MapPointHistory[ai].Select(e => e.MapPointType).ToList();
                // relics held when this act's map is generated (incl. the act-start ancient's pick, e.g. Golden Compass
                // regenerates the map on pickup): their map hooks run exactly as in RunManager.GenerateMap
                foreach (var rel in p.Relics.Where(r => (r.FloorAddedToDeck ?? 0) <= floorBase + 1 && r.Id != null && !added.Contains(r)))
                {
                    added.Add(rel);
                    if (ModelDb.GetByIdOrNull<RelicModel>(rel.Id!) is { } model) player.AddRelicInternal(model.ToMutable(), -1, silent: true);
                }
                // map-changing cards held at this act's start (Spoils Map from an act-1 event replaces act 2's map)
                foreach (var (floor, id) in MapCards(h).Where(c => c.floor <= floorBase + 1 && !addedCards.Contains(c)).ToList())
                {
                    addedCards.Add((floor, id));
                    if (ModelDb.GetByIdOrNull<CardModel>(id) is { } cm)
                    {
                        var card = cm.ToMutable();
                        player.Deck.AddInternal(card, -1, silent: true);
                        run.AddCard(card, player);
                        card.AfterCreated();
                    }
                }
                // same hook chain as RunManager.GenerateMap (ModifyGeneratedMap also runs ModifyGeneratedMapLate)
                var map = MegaCrit.Sts2.Core.Hooks.Hook.ModifyGeneratedMap(run, run.Act.CreateMap(run, replaceTreasureWithElites: false), ai);

                var found = new List<List<MapPoint>>();
                void Dfs(MapPoint at, List<MapPoint> path)
                {
                    if (found.Count >= 64) return;
                    if (!Matches(at.PointType, want[path.Count])) return;
                    path.Add(at);
                    if (path.Count == want.Count) found.Add([.. path]);
                    else foreach (var c in at.Children.OrderBy(c => c.coord.col)) Dfs(c, path);
                    path.RemoveAt(path.Count - 1);
                }
                int deepest = 0; string? atDeepest = null;
                void Probe(MapPoint at, int depth)
                {
                    if (depth >= want.Count || !Matches(at.PointType, want[depth])) return;
                    if (depth + 1 > deepest) { deepest = depth + 1; atDeepest = depth + 1 < want.Count ? $"recorded {want[depth + 1]}, map offers {string.Join("/", at.Children.Select(c => c.PointType))}" : "end"; }
                    foreach (var c in at.Children) Probe(c, depth + 1);
                }
                Dfs(map.StartingMapPoint, []);
                if (found.Count == 0)
                {
                    Probe(map.StartingMapPoint, 0);
                    return Result(0, $"act {ai + 1}: no map path matches the recorded rooms: matched {deepest}/{want.Count} floors, then {atDeepest} (start {map.StartingMapPoint.PointType}, recorded start {want[0]})");
                }
                paths *= found.Count;
                var path = found[0];
                for (int k = 0; k < path.Count; k++)
                {
                    floors[floorBase + k + 1] = new FloorCoord(floorBase + k + 1, ai, path[k].coord.col, path[k].coord.row);
                    if (k > 0)
                    {
                        var opts = path[k - 1].Children.OrderBy(c => c.coord.col).ToList();
                        choices[floorBase + k + 1] = (opts, opts.IndexOf(path[k]));
                    }
                }
                floorBase += want.Count;
            }
            return Result(paths, null);
        }
        catch (Exception e) { return Result(0, $"{e.GetType().Name}: {e.Message.Split('\n')[0]}"); }
    }

    static readonly HashSet<string> MapCardIds = ["SPOILS_MAP"];

    /// <summary>Map-changing cards gained during the run: (floor gained, card id).</summary>
    static IEnumerable<(int floor, ModelId id)> MapCards(RunHistory h)
    {
        int floor = 0;
        foreach (var act in h.MapPointHistory)
            foreach (var e in act)
            {
                floor++;
                if (e.PlayerStats.Count == 0) continue;
                foreach (var c in e.PlayerStats[0].CardsGained)
                    if (c.Id is { } id && MapCardIds.Contains(id.Entry)) yield return (floor, id);
            }
    }

    /// <summary>"?" rooms are recorded as what they turned out to be (monster, event, shop...) on the map's Unknown point.</summary>
    static bool Matches(MapPointType onMap, MapPointType recorded) =>
        onMap == recorded || onMap == MapPointType.Unknown && recorded is MapPointType.Unknown or MapPointType.Monster or MapPointType.Shop
            or MapPointType.Treasure or MapPointType.Elite;
}
