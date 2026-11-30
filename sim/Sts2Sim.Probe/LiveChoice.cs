using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using Sts2Sim;
using Sts2Sim.Bots;
using Sts2Sim.Runs;

/// <summary>Thrown after the next map choice was recorded: the live choice analysis is complete.</summary>
sealed class StopPlanning : Exception { }

/// <summary>
/// Wraps the run net policy and records every decision it makes with readable option labels and the net's
/// probabilities (softmax of its logits). Stops (StopPlanning) after the first map choice.
/// </summary>
sealed class ExplainPolicy : IRunPolicy
{
    readonly NetRunPolicy _inner;
    List<string> _labels = [];
    string _kind = "";
    public readonly List<object> Decisions = [];
    bool _untrained;  // decision kind absent from the human data the run net learned from (shop, normal events)

    public ExplainPolicy(ICombatBot combat, RunModel model, int seed)
    {
        _inner = new NetRunPolicy(combat, model, 0, seed);
        _inner.Hook = (ord, x, pick, logits) =>
        {
            int n = Math.Min(x.NCands, _labels.Count);
            if (n >= 2)
            {
                double mx = logits.Take(n).Max();
                var e = logits.Take(n).Select(v => Math.Exp(v - mx)).ToArray();
                double sum = e.Sum();
                var opts = Enumerable.Range(0, n).Select(i => new { label = _labels[i], prob = Math.Round(e[i] / sum, 3) })
                    .OrderByDescending(o => o.prob).ToList();
                Decisions.Add(new { kind = _kind, pick = _labels[pick], options = opts, untrained = _untrained });
            }
            return pick;
        };
    }

    public ICombatBot Combat => _inner.Combat;

    public MapPoint ChooseMapPoint(RunSession r, IReadOnlyList<MapPoint> options)
    {
        _kind = "다음 칸"; _untrained = false; _labels = options.Take(RunFeatures.Cands).Select(o => $"{RoomKo(o.PointType)} (열 {o.coord.col})").ToList();
        _inner.ChooseMapPoint(r, options);
        throw new StopPlanning();
    }

    static string RoomKo(MapPointType t) => t switch
    {
        MapPointType.Monster => "일반 적", MapPointType.Elite => "엘리트", MapPointType.RestSite => "휴식", MapPointType.Shop => "상점",
        MapPointType.Treasure => "보물", MapPointType.Unknown => "?", MapPointType.Boss => "보스", _ => t.ToString(),
    };

    public int ChooseEventOption(RunSession r, EventModel ev, IReadOnlyList<EventOption> options)
    {
        _kind = ev is AncientEventModel ? $"고대의 존재 ({ev.Id.Entry})" : $"이벤트 ({ev.Id.Entry})";
        _untrained = ev is not AncientEventModel;
        _labels = options.Take(RunFeatures.Cands).Select(o => o.Relic != null ? $"유물 {o.Relic.Id.Entry}" : o.TextKey).ToList();
        return _inner.ChooseEventOption(r, ev, options);
    }

    public int ChooseRestOption(RunSession r, IReadOnlyList<RestSiteOption> options)
    {
        _kind = "휴식 장소"; _untrained = false; _labels = options.Take(RunFeatures.Cands).Select(o => o.OptionId switch { "HEAL" => "휴식(회복)", "SMITH" => "강화", _ => o.OptionId }).ToList();
        return _inner.ChooseRestOption(r, options);
    }

    public CardRewardSelection ChooseCardReward(RunSession r, IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
    {
        _kind = "카드 보상"; _untrained = false;
        _labels = options.Take(RunFeatures.Cands - 1).Select(o => o.Card.Id.Entry + (o.Card.CurrentUpgradeLevel > 0 ? "+" : "")).Append("건너뛰기").ToList();
        return _inner.ChooseCardReward(r, options, alternatives);
    }

    /// <summary>Card removal (shop): rule, not the net (the net only learned upgrade picks): curses, statuses, basic Strikes,
    /// basic Defends, then the rest (unupgraded before upgraded).</summary>
    static int RemovalRank(CardModel c) =>
        c.Type == CardType.Curse ? 0 : c.Type == CardType.Status ? 1 : c.Id.Entry.StartsWith("STRIKE_") ? 2 : c.Id.Entry.StartsWith("DEFEND_") ? 3 : 10;

    public IReadOnlyList<int> ChooseCards(RunSession r, IReadOnlyList<CardModel> options, int min, int max)
    {
        if (r.Run.CurrentRoom is MerchantRoom && max >= 1)
        {
            var order = Enumerable.Range(0, options.Count).OrderBy(i => RemovalRank(options[i])).ThenBy(i => options[i].CurrentUpgradeLevel).ToList();
            var label = (int i) => options[i].Id.Entry + (options[i].CurrentUpgradeLevel > 0 ? "+" : "");
            Decisions.Add(new { kind = "제거할 카드 (규칙: 저주 > 상태이상 > 기본 타격 > 기본 수비)", pick = label(order[0]),
                options = order.Take(6).Select(i => new { label = label(i), prob = (double?)null }).ToList(), untrained = false });
            return order.Take(Math.Max(min, 1)).ToList();
        }
        _kind = r.Run.CurrentRoom is RestSiteRoom ? "강화할 카드" : $"카드 선택 ({min}~{max}장)";
        _labels = options.Select(o => o.Id.Entry + (o.CurrentUpgradeLevel > 0 ? "+" : "")).ToList();
        return _inner.ChooseCards(r, options, min, max);
    }

    public bool TakeReward(RunSession r, Reward reward) => _inner.TakeReward(r, reward);

    public MerchantEntry? ChoosePurchase(RunSession r, IReadOnlyList<MerchantEntry> affordable)
    {
        _kind = $"상점 (골드 {r.Player.Gold})"; _untrained = true;
        _labels = affordable.Where(e => e is not MerchantPotionEntry || r.Player.HasOpenPotionSlots).Take(RunFeatures.Cands - 1).Select(e => e switch
        {
            MerchantCardEntry c => $"카드 {c.CreationResult?.Card?.Id.Entry} ({e.Cost})",
            MerchantRelicEntry rl => $"유물 {rl.Model?.Id.Entry} ({e.Cost})",
            MerchantPotionEntry pt => $"포션 {pt.Model?.Id.Entry} ({e.Cost})",
            _ => $"카드 제거 ({e.Cost})",
        }).Append("나가기").ToList();
        return _inner.ChoosePurchase(r, affordable);
    }
}

static partial class Modes
{
    /// <summary>
    /// Choice recommendations for the room the live save is in (after a won combat: its rewards; rest / event / shop /
    /// treasure / ancient on entry), up to and including the next map choice. Writes LIVE_CHOICE_OUT.
    /// </summary>
    static async Task LiveChoice(SerializableRun save, string outPath)
    {
        void Write(object o) { var tmp = outPath + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(o, new JsonSerializerOptions { WriteIndented = true })); File.Move(tmp, outPath, true); }
        using var model = new RunModel(Environment.GetEnvironmentVariable("RUN_MODEL") ?? throw new ArgumentException("RUN_MODEL"));
        var policy = new ExplainPolicy(new Sts2Sim.Learning.NetBot(NetModel()), model, 1);
        var rs = await RunSession.FromCheckpoint(CombatSession.SerializeRun(save), policy);
        rs.NativeCombat = new Sts2Sim.Learning.NetBot(NetModel());
        int floor = rs.Run.TotalFloor + (save.PreFinishedRoom == null && rs.Run.CurrentMapPoint != null ? 1 : 0);
        Write(new { status = "computing", message = $"{floor}층 선택 추천 계산 중...", floor });
        RunManager.Instance.Launch();
        await RunManager.Instance.LoadIntoLatestMapCoord(AbstractRoom.FromSerializable(save.PreFinishedRoom, rs.Run));
        // a pre-finished combat room offers its rewards again by itself when loaded (same RNG state as the save), like the game
        // does on "continue" - do not offer them a second time
        rs.SkipLaunch = true;
        var res = await rs.Play();
        if (Environment.GetEnvironmentVariable("LIVE_TRACE") == "1") foreach (var t in rs.Trace) Console.WriteLine("  | " + t);
        rs.Dispose();
        bool complete = res.Error?.Contains(nameof(StopPlanning)) == true;
        Write(new { status = "ready", floor, decisions = policy.Decisions, complete, error = complete ? null : res.Error,
            note = "선택 모델(run_tf1)은 고수 기보를 따라 배운 모델입니다: 확률 = 고수가 이걸 골랐을 가능성" });
        Console.WriteLine($"[livechoice] floor {floor}: {policy.Decisions.Count} decisions ({(complete ? "complete" : res.Error)})");
    }
}
