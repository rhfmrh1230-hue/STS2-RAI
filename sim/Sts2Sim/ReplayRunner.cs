using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2Sim;

public sealed record ReplayInfo(
    string Version, string GitCommit, uint ModelIdHash, int Events, int RecordedChecksums,
    string Character, int Ascension, IReadOnlyDictionary<CombatReplayEventType, int> EventTypes);

public sealed record ReplayResult(
    ReplayInfo Info, bool ModelHashMatches, int EventsApplied, IReadOnlyList<string> ChecksumsGenerated,
    IReadOnlyList<string> Divergences, IReadOnlyList<string> OtherErrors, string FinalState, bool CombatOver);

/// <summary>
/// Plays a real-game combat replay (.mcr, written by the game to profile*/replays/latest.mcr) through the headless
/// simulator, following the game's own debug replay player (NMultiplayerTest.RunReplay). The game's ChecksumTracker
/// compares every checksum it generates against the one recorded by the real game and logs any divergence.
/// </summary>
public static class ReplayRunner
{
    public static CombatReplay Read(byte[] bytes)
    {
        var reader = new PacketReader();
        reader.Reset(bytes);
        return reader.Read<CombatReplay>();
    }

    public static ReplayInfo Describe(CombatReplay r)
    {
        var p = r.serializableRun.Players[0];
        return new ReplayInfo(r.version, r.gitCommit, r.modelIdHash, r.events.Count, r.checksumData.Count,
            p.CharacterId?.Entry ?? "?", r.serializableRun.Ascension,
            r.events.GroupBy(e => e.eventType).ToDictionary(g => g.Key, g => g.Count()));
    }

    public static async Task<ReplayResult> Run(byte[] bytes, int playerIndex = 0)
    {
        var replay = Read(bytes);
        var info = Describe(replay);
        CombatSession.ResetGlobals();
        CardSelectCmd.Reset(); // choices come from the replay via PlayerChoiceSynchronizer, not a selector

        int errorsBefore = GodotShim.ErrorLog.Count;
        var runState = RunState.FromSerializable(replay.serializableRun);
        ulong netId = runState.Players[playerIndex].NetId;
        LocalContext.NetId = netId;
        var rm = RunManager.Instance;
        rm.SetUpReplay(runState, replay, netId);
        rm.CombatStateSynchronizer.IsDisabled = true;
        rm.ChecksumTracker.IsEnabled = true; // disabled under TestMode by default; we want the game's own comparison
        var contexts = new List<string>();
        rm.ChecksumTracker.ChecksumGenerated += (d, ctx, _) => contexts.Add($"{d.id}:{ctx}");
        // In NonInteractiveMode the executor skips its JustBeforeFinished wiring, so the game's post-action checksum
        // (RunManager.SendPostActionChecksum) never fires. Re-create it at the same moment the real game does.
        // An action that pauses for a player choice is "executed" again on resume: subscribe only once per action.
        var wired = new HashSet<GameAction>(ReferenceEqualityComparer.Instance);
        rm.ActionExecutor.BeforeActionExecuted += a => { if (wired.Add(a)) a.JustBeforeFinished += PostActionChecksum; };
        rm.Launch();
        await rm.GenerateMap();
        rm.ActionQueueSet.FastForwardNextActionId(replay.nextActionId);
        rm.ActionQueueSynchronizer.FastForwardHookId(replay.nextHookId);
        rm.ChecksumTracker.LoadReplayChecksums(replay.checksumData, replay.nextChecksumId);
        rm.PlayerChoiceSynchronizer.FastForwardChoiceIds(replay.choiceIds);
        rm.RewardsSetSynchronizer.FastForwardRewardIds(replay.rewardIds);
        await rm.LoadIntoLatestMapCoord(AbstractRoom.FromSerializable(replay.serializableRun.PreFinishedRoom, runState));
        await WaitWhile(() => rm.ActionExecutor.IsPaused, "executor paused after room load");

        int applied = 0;
        foreach (var ev in replay.events)
        {
            switch (ev.eventType)
            {
                case CombatReplayEventType.GameAction:
                {
                    var cm = CombatManager.Instance;
                    await WaitWhile(() => cm.EndingPlayerTurnPhaseOne || cm.EndingPlayerTurnPhaseTwo, "end-turn phases");
                    var action = ev.action!.ToGameAction(runState.GetPlayer(ev.playerId!.Value));
                    if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
                        await WaitWhile(() => cm.DebugOnlyGetState()?.CurrentSide == CombatSide.Enemy, "enemy turn");
                    rm.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                    if (action is EndPlayerTurnAction or ReadyToBeginEnemyTurnAction)
                        await rm.ActionExecutor.FinishedExecutingActions();
                    break;
                }
                case CombatReplayEventType.HookAction:
                    rm.ActionQueueSet.EnqueueWithoutSynchronizing(
                        rm.ActionQueueSynchronizer.GetHookActionForId(ev.hookId!.Value, ev.playerId!.Value, ev.gameActionType!.Value));
                    break;
                case CombatReplayEventType.ResumeAction:
                    rm.ActionQueueSet.ResumeActionWithoutSynchronizing(ev.actionId!.Value);
                    break;
                case CombatReplayEventType.PlayerChoice:
                    rm.PlayerChoiceSynchronizer.ReceiveReplayChoice(runState.GetPlayer(ev.playerId!.Value), ev.choiceId!.Value, ev.playerChoiceResult!.Value);
                    break;
            }
            applied++;
        }
        // let the last actions (and the enemy turn they may trigger) finish
        for (int i = 0; i < 2000; i++) await Task.Yield();
        await rm.ActionExecutor.FinishedExecutingActions();

        var newErrors = GodotShim.ErrorLog.Skip(errorsBefore).ToList();
        var cmEnd = CombatManager.Instance;
        var cs = cmEnd.DebugOnlyGetState();
        var player = runState.Players[playerIndex];
        string final = $"inProgress={cmEnd.IsInProgress} turn={player.PlayerCombatState?.TurnNumber} hp={player.Creature.CurrentHp}/{player.Creature.MaxHp} " +
                       $"enemies=[{string.Join(",", cs?.Enemies.Select(e => $"{e.Monster?.Id.Entry}:{e.CurrentHp}/{e.MaxHp}+{e.Block}") ?? [])}] " +
                       $"exec(running={rm.ActionExecutor.IsRunning} paused={rm.ActionExecutor.IsPaused} current={rm.ActionExecutor.CurrentlyRunningAction}:{rm.ActionExecutor.CurrentlyRunningAction?.State}) " +
                       $"phase={player.PlayerCombatState?.Phase} sync={rm.ActionQueueSynchronizer.CombatState} energy={player.PlayerCombatState?.Energy} " +
                       $"hand=[{string.Join(",", player.PlayerCombatState?.Hand.Cards.Select(c => c.Id.Entry) ?? [])}]";
        return new ReplayResult(info, info.ModelIdHash == ModelIdSerializationCache.Hash, applied, contexts,
            newErrors.Where(e => e.Contains("Replay state diverg")).ToList(),
            newErrors.Where(e => !e.Contains("Replay state diverg")).ToList(),
            final, !cmEnd.IsInProgress);
    }

    static void PostActionChecksum(GameAction action)
    {
        action.JustBeforeFinished -= PostActionChecksum;
        if (action.State == GameActionState.Finished && CombatManager.Instance.IsInProgress && action is not (EndPlayerTurnAction or ReadyToBeginEnemyTurnAction))
            RunManager.Instance.ChecksumTracker.GenerateChecksum($"finished action execution {action}", action);
    }

    static async Task WaitWhile(Func<bool> cond, string what, int maxSpins = 200_000)
    {
        for (int i = 0; cond(); i++)
        {
            if (i > maxSpins) throw new SimStuckException($"replay stuck waiting for: {what}");
            await Task.Yield();
        }
    }
}
