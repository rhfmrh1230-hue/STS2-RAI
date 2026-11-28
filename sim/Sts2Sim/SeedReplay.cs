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
        /// <summary>Value added to the run seed for monsters spawned on this floor (col + row + act index).</summary>
        public long? Offset(int floor) => Floors.TryGetValue(floor, out var c) ? c.Col + c.Row + c.Act : null;
    }

    public static PathResult FindPath(RunHistory h)
    {
        var floors = new Dictionary<int, FloorCoord>();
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
            for (int ai = 0; ai < h.MapPointHistory.Count && ai < run.Acts.Count; ai++)
            {
                run.CurrentActIndex = ai;
                var map = run.Act.CreateMap(run, replaceTreasureWithElites: false);
                var want = h.MapPointHistory[ai].Select(e => e.MapPointType).ToList();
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
                Dfs(map.StartingMapPoint, []);
                if (found.Count == 0) return new PathResult(floors, 0, $"act {ai + 1}: no map path matches the recorded rooms ({string.Join(",", want)})");
                paths *= found.Count;
                var path = found[0];
                for (int k = 0; k < path.Count; k++)
                    floors[floorBase + k + 1] = new FloorCoord(floorBase + k + 1, ai, path[k].coord.col, path[k].coord.row);
                floorBase += want.Count;
            }
            return new PathResult(floors, paths, null);
        }
        catch (Exception e) { return new PathResult(floors, 0, $"{e.GetType().Name}: {e.Message.Split('\n')[0]}"); }
    }

    /// <summary>"?" rooms are recorded as what they turned out to be (monster, event, shop...) on the map's Unknown point.</summary>
    static bool Matches(MapPointType onMap, MapPointType recorded) =>
        onMap == recorded || onMap == MapPointType.Unknown && recorded is MapPointType.Unknown or MapPointType.Monster or MapPointType.Shop
            or MapPointType.Treasure or MapPointType.Elite;
}
