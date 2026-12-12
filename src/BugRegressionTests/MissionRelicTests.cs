using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static List<int> MissionOffers(Fixture f, int tier, HashSet<int> exclude = null) =>
        (List<int>)Invoke(f.Game, "PickLibraryRelicOffersForTierLocked", f.Player, 3, tier, exclude);

    private static Task MissionRelicWeights()
    {
        using var f = new Fixture();
        var room = f.Game.Room;
        f.Player.Hero.Lv = 3;
        foreach (var (map, plan) in new[] { (82016, 4), (82008, 4), (82016, 5) })
        {
            room.MapId = map;
            room.UpgradePlan = plan;
            foreach (var item in _configs.Upgrade.DataDict[plan].UpgradeDataConfigureItems)
            {
                var weights = item.RelicWeights;
                if (weights.Count != 3) continue;
                const int batches = 4000;
                var counts = new int[3];
                int mixed = 0;
                for (int n = 0; n < batches; n++)
                {
                    var picks = MissionOffers(f, item.Star);
                    Require(picks.Distinct().Count() == 3, "Mission must offer three distinct relics");
                    var qualities = picks.Select(id => _configs.Relic.InfoDict[id].RelicQualityType).ToList();
                    if (qualities.Distinct().Count() > 1) mixed++;
                    foreach (var q in qualities)
                        counts[q switch { RelicQualityType.Blue => 0, RelicQualityType.Purple => 1,
                            RelicQualityType.Orange => 2, _ => throw new Exception("Unexpected quality") }]++;
                }
                Console.WriteLine($"Mission {map} plan {plan} tier {item.Star}: {string.Join("/", counts)} mixed {mixed}/{batches}");
                Require(mixed > 0 && mixed < batches, "Mission quality must be rolled per slot");
                for (int i = 0; i < 3; i++)
                    Require(Math.Abs(counts[i] / (3.0 * batches) - (double)weights[i] / weights.Sum()) < 0.035,
                        $"Mission quality disagrees with plan {plan} tier {item.Star}");
            }
        }
        return Task.CompletedTask;
    }

    private static async Task MissionRelicPool()
    {
        using var f = new Fixture();
        f.Game.Room.MapId = 82016;
        f.Game.Room.UpgradePlan = 0;
        var keep = new HashSet<int> { 50001, 50004, 50007, 50010 };
        foreach (var r in _configs.Relic.Infos)
            if (!keep.Contains(r.Id) && r.Id != 50080 && r.Id is not (>= 50097 and <= 50103))
                f.Player.Hero.SelectRelics[r.Id] = r.Id != 50002;
        var previous = new HashSet<int> { 50001, 50004, 50007 };
        var picks = MissionOffers(f, 3, previous);
        Require(picks.Contains(50010) && picks.Distinct().Count() == 3 && picks.All(keep.Contains),
            "Use fresh candidates before reusing prior offers, never owned, expired or special relics");
        foreach (int id in previous) f.Player.Hero.SelectRelics[id] = true;
        Require(MissionOffers(f, 2).SequenceEqual(new[] { 50010 }), "Do not pad a short pool with invalid relics");
        f.Player.Hero.SelectRelics[50010] = true;
        Require(MissionOffers(f, 1).Count == 0, "No available mission relics");
        Get<Queue<(int, int)>>(f.Game, "_libPendingMissionRelicQueue").Enqueue((321100, 1));
        await Call(f.Game, "ContinueLibrary82016RoundEndPipelineLockedAsync");
        Require(PendingCommand(f.Game) != CmdIds.SelectRelicC2S && !Get<bool>(f.Game, "_libWaitingMissionRelicChoice"),
            "No empty prompt when the player has exhausted the pool");
    }

    private static async Task MissionRelicReroll()
    {
        using var f = new Fixture();
        var g = f.Game;
        g.Room.MapId = 82016;
        g.Room.UpgradePlan = 4;
        f.Player.Hero.ReRollNum = 1;
        var queue = Get<Queue<(int, int)>>(g, "_libPendingMissionRelicQueue");
        queue.Enqueue((321110, 2));
        queue.Enqueue((321130, 3));
        SelectRelicC2S Prompt() => SelectRelicC2S.Parser.ParseFrom(f.Sink.Pushes.OfType<PredictActionS2C>()
            .Last().Actions.Single(a => a.Id == CmdIds.SelectRelicC2S).Data);
        await Call(g, "ContinueLibrary82016RoundEndPipelineLockedAsync");
        var before = Prompt();
        await g.HandleSelectRelicAsync(1, new SelectRelicC2S { IsReroll = true }, f.Player.Id);
        var after = Prompt();
        Require(before.Lv == 2 && after.Lv == 2 && after.SupLv == 0 && after.Relics.Count == 3 &&
            !before.Relics.Intersect(after.Relics).Any() && f.Player.Hero.ReRollNum == 0, "Reroll kept wrong offers or tier");
        await g.HandleSelectRelicAsync(2, new SelectRelicC2S { Idx = 0 }, f.Player.Id);
        Require(Prompt().Lv == 3 && !Prompt().Relics.Contains(after.Relics[0]) && g.Room.Round == 1,
            "Next mission tier should not repeat the awarded relic or advance the round");
    }

    private static void ExhaustRelics(Fixture f)
    {
        // Mark the entire pool as previously held so unrelated chip effects do not change the fixture.
        foreach (var r in _configs.Relic.Infos) f.Player.Hero.SelectRelics[r.Id] = false;
    }

    private static async Task EmptyRelicShop()
    {
        foreach (bool bot in new[] { false, true })
        {
            using var f = new Fixture();
            ExhaustRelics(f);
            f.Player.IsBot = bot;
            f.Player.Hero.Gold = 100;
            await Call(f.Game, "TriggerRelicLandLockedAsync", f.Player);
            Require(f.Player.Hero.Gold == 100 && Get<int>(f.Game, "_currentTurnIndex") == 1 &&
                !f.Sink.Pushes.OfType<PredictActionS2C>().Any(a => a.Actions.Any(x =>
                    x.Id == CmdIds.SelectRelicC2S || x.Id == CmdIds.BuyRelicC2S)), "Empty shop must skip purchase and end turn");
        }
        using var active = new Fixture();
        active.Player.Hero.Gold = 100;
        await Call(active.Game, "TriggerRelicLandLockedAsync", active.Player);
        Require(PendingCommand(active.Game) == CmdIds.BuyRelicC2S, "Expected normal purchase dialog");
        ExhaustRelics(active);
        Set(active.Game, "_currentMoveRemaining", 1);
        await active.Game.HandleBuyRelicAsync(70, new BuyRelicC2S { Select = 2 }, active.Player.Id);
        await Until(() => PendingCommand(active.Game) == CmdIds.AskBattleC2S, "Did not resume movement after empty shop");
        Require(active.Player.Hero.Gold == 100 && active.Player.Hero.NodeId == 2, "Empty shop charged the player or lost a step");
    }

    private static async Task EmptyRelicRewards()
    {
        using var f = new Fixture();
        ExhaustRelics(f);
        f.Game.Room.UpgradePlan = 4;
        f.Player.Hero.Gold = 100;
        bool paused = await (Task<bool>)Invoke(f.Game, "ResolveBornUpgradeLockedAsync", f.Player, new MapNodeData { Id = 1 });
        Require(!paused && f.Player.Hero.Lv == 1 && PendingCommand(f.Game) != CmdIds.SelectRelicC2S,
            "Upgrade must finish without waiting for a relic");
        Get<HashSet<long>>(f.Game, "_loopReady").Add(f.Player.Id);
        await Call(f.Game, "StartCurrentPlayerTurnAsync");
        Require(PendingCommand(f.Game) is CmdIds.UseEffectCardC2S or CmdIds.ThrowDiceC2S,
            "Empty turn-start choice must resume player action");
        using var spirit = new Fixture();
        spirit.Game.Room.MapId = 82008;
        ExhaustRelics(spirit);
        bool prompt = await (Task<bool>)Invoke(spirit.Game, "PromptRoundMissionRelicLockedAsync", spirit.Player, 3, null);
        Require(!prompt && Get<int>(spirit.Game, "_roundMissionRelicTier") == 0, "Empty festival selection");
    }

    private static async Task EmptyRelicLastPick()
    {
        using var f = new Fixture();
        f.Game.Room.MapId = 82016;
        ExhaustRelics(f);
        f.Player.Hero.SelectRelics.Remove(50001);
        var queue = Get<Queue<(int, int)>>(f.Game, "_libPendingMissionRelicQueue");
        queue.Enqueue((321100, 1));
        queue.Enqueue((321110, 2));
        await Call(f.Game, "ContinueLibrary82016RoundEndPipelineLockedAsync");
        Require(Get<List<int>>(f.Game, "_currentRelicOffers").SequenceEqual(new[] { 50001 }), "Last relic not offered");
        await f.Game.HandleSelectRelicAsync(1, new SelectRelicC2S { Idx = 0 }, f.Player.Id);
        Require(f.Player.Hero.SelectRelics[50001] && f.Game.Room.Round == 2 && queue.Count == 0 &&
            PendingCommand(f.Game) != CmdIds.SelectRelicC2S, "Queue stalled after last eligible relic");

        using var reroll = new Fixture();
        reroll.Player.Hero.ReRollNum = 1;
        Get<HashSet<long>>(reroll.Game, "_loopReady").Add(reroll.Player.Id);
        await Call(reroll.Game, "StartCurrentPlayerTurnAsync");
        Require(PendingCommand(reroll.Game) == CmdIds.SelectRelicC2S, "Missing initial selection");
        ExhaustRelics(reroll);
        await reroll.Game.HandleSelectRelicAsync(2, new SelectRelicC2S { IsReroll = true }, reroll.Player.Id);
        Require(reroll.Player.Hero.ReRollNum == 1 && PendingCommand(reroll.Game) is CmdIds.UseEffectCardC2S or CmdIds.ThrowDiceC2S,
            "Reroll on exhausted pool must resume without spending a reroll");
    }
}
