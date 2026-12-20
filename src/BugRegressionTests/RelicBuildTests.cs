using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static List<int> RegularOffers(Fixture f, bool upgrade, HashSet<int> exclude = null) =>
        (List<int>)Invoke(f.Game, "PickRelicOffers", f.Player, 3, upgrade, exclude);

    private static async Task RelicKeywordCap()
    {
        using var f = new Fixture();
        var hero = f.Player.Hero;
        hero.SelectRelics[50021] = true; // Cure
        hero.SelectRelics[50085] = true; // Energy
        var seen = new HashSet<int>();
        for (int n = 0; n < 90; n++)
        {
            int tier = hero.Lv = 1 + n % 3;
            var prev = MissionOffers(f, tier);
            var redraw = MissionOffers(f, tier, prev.ToHashSet());
            Require(!redraw.Intersect(prev).Any(), "Reroll reused an offer despite available alternatives");
            foreach (var batch in new[] { prev, redraw, RegularOffers(f, false), RegularOffers(f, true) })
            {
                Require(batch.Distinct().Count() == 3, "Short or duplicated build offers");
                foreach (int id in batch)
                {
                    var kw = _configs.Relic.InfoDict[id].KeyWordType;
                    Require(kw is RelicKeyWordType.None or RelicKeyWordType.Cure or RelicKeyWordType.Energy,
                        "An unrelated third keyword entered the pool");
                    Require(!hero.SelectRelics.ContainsKey(id), "Owned relic was offered");
                    seen.Add(id);
                }
            }
        }
        Require(seen.Any(id => _configs.Relic.InfoDict[id].KeyWordType == RelicKeyWordType.None), "Generic relics blocked");

        ExhaustRelics(f);
        hero.SelectRelics[50021] = hero.SelectRelics[50085] = true;
        hero.SelectRelics.Remove(50015); // Only Salary remains.
        Require(MissionOffers(f, 2).Count == 0 && RegularOffers(f, true).Count == 0, "Keyword cap bypassed on empty pool");
        hero.Gold = 100;
        await Call(f.Game, "TriggerRelicLandLockedAsync", f.Player);
        Require(hero.Gold == 100 && PendingCommand(f.Game) != CmdIds.BuyRelicC2S, "Empty build still opened a shop");
        hero.SelectRelics[50021] = false;
        Require(MissionOffers(f, 2).SequenceEqual(new[] { 50015 }), "Inactive keyword still occupied a slot");
    }

    private static Task RelicKeywordBias()
    {
        using var f = new Fixture();
        ExhaustRelics(f);
        var held = f.Player.Hero.SelectRelics;
        foreach (int id in new[] { 50021, 50001, 50004, 50007, 50018 }) held.Remove(id);
        // Restrict fresh candidates to one Cure and one neutral blue, then fill from previously seen items.
        var prev = new HashSet<int> { 50004, 50007, 50018 };
        foreach (bool active in new[] { false, true })
        {
            held[50010] = active;
            held[50011] = active;
            int hits = 0;
            const int trials = 3200;
            for (int i = 0; i < trials; i++)
            {
                var offers = MissionOffers(f, 3, prev);
                Require(offers.Count == 3 && prev.Contains(offers[2]) && !prev.Contains(offers[0]) && !prev.Contains(offers[1]),
                    "Reroll must use all fresh items first");
                if (offers[0] == 50021) hits++;
            }
            Require(Math.Abs((double)hits / trials - (active ? 2.0 / 3 : 0.5)) < 0.055,
                "Matching keyword weight should apply once and only to active builds");
        }
        return Task.CompletedTask;
    }

    private static Task RelicRoleSlot()
    {
        using var f = new Fixture();
        var h = f.Player.Hero;
        h.Lv = 1;
        int CountAttack()
        {
            int hits = 0;
            for (int n = 0; n < 1800; n++)
            {
                var r = _configs.Relic.InfoDict[RegularOffers(f, n % 2 == 0)[0]];
                Require(r.RelicQualityType == RelicQualityType.Blue, "First slot wrong tier");
                if (r.TagType.Contains(CharacterTagType.Attack)) hits++;
            }
            return hits;
        }
        h.HeroId = 115;
        h.SelectRelics[50032] = h.SelectRelics[50026] = false;
        int initial = CountAttack();
        h.SelectRelics[50032] = h.SelectRelics[50026] = true;
        int shifted = CountAttack();
        h.HeroId = 104;
        int cardRole = CountAttack();
        Require(initial > 1080 && shifted < initial - 200 && shifted > cardRole + 300,
            $"First slot ignored base role or active build: {initial}, {shifted}, {cardRole}");
        return Task.CompletedTask;
    }

    private static async Task RelicSourcePrompts()
    {
        foreach (int lv in new[] { 1, 2, 3 })
        {
            using var f = new Fixture();
            var hero = f.Player.Hero;
            hero.Lv = lv;
            hero.Gold = 100;
            hero.ReRollNum = 1;
            var quality = lv == 1 ? RelicQualityType.Blue : lv == 2 ? RelicQualityType.Purple : RelicQualityType.Orange;
            var prior = new HashSet<int>();
            for (int n = 0; n < 50; n++)
            {
                var offers = RegularOffers(f, true, prior);
                Require(!prior.Overlaps(offers) && _configs.Relic.InfoDict[offers[0]].RelicQualityType == quality,
                    "Upgrade lost tier or repeated old offers");
                prior = offers.ToHashSet();
            }
            SelectRelicC2S Read() => SelectRelicC2S.Parser.ParseFrom(f.Sink.Pushes.OfType<PredictActionS2C>()
                .Last().Actions.Single(a => a.Id == CmdIds.SelectRelicC2S).Data);
            await Call(f.Game, "TriggerRelicLandLockedAsync", f.Player);
            await f.Game.HandleBuyRelicAsync(1, new BuyRelicC2S { Select = 2 }, f.Player.Id);
            var shop = Read();
            await f.Game.HandleSelectRelicAsync(2, new SelectRelicC2S { IsReroll = true }, f.Player.Id);
            var reroll = Read();
            Require(!shop.Relics.Intersect(reroll.Relics).Any(), "Shop reroll repeated old offers");
            foreach (var action in new[] { shop, reroll })
                Require(action.Lv == lv && action.SupLv == lv && _configs.Relic.InfoDict[action.Relics[0]].RelicQualityType == quality,
                    "Shop should follow current star including reroll");
        }
        using var loop = new Fixture();
        loop.Player.Hero.Lv = 2;
        loop.Player.Hero.ReRollNum = 1;
        Get<HashSet<long>>(loop.Game, "_loopReady").Add(loop.Player.Id);
        await Call(loop.Game, "StartCurrentPlayerTurnAsync");
        await loop.Game.HandleSelectRelicAsync(3, new SelectRelicC2S { IsReroll = true }, loop.Player.Id);
        var prompts = loop.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions)
            .Where(x => x.Id == CmdIds.SelectRelicC2S).Select(x => SelectRelicC2S.Parser.ParseFrom(x.Data)).ToList();
        Require(prompts.Count == 2 && prompts.All(x => x.Lv == 2 && x.SupLv == 0), "Delayed reward forced a shop slot");
    }

    private static Task RelicBotDecision()
    {
        using var f = new Fixture();
        f.Player.IsBot = true;
        int Choose(params int[] ids) => (int)Invoke(f.Game, "ChooseBotRelic", f.Player, ids.ToList());
        f.Player.Hero.HeroId = 104;
        Require(Choose(50025, 50029) == 50029, "Bot ignored role recommendation");
        f.Player.Hero.HeroId = 115;
        Require(Choose(50029, 50025) == 50025, "Bot ignored base score");
        f.Player.Hero.SelectRelics[50021] = true;
        Require(Choose(50007, 50040) == 50040 && Choose() == 0, "Bot ignored synergy or empty pool");
        return Task.CompletedTask;
    }

    private static async Task RelicMapRewards(int map)
    {
        using var f = new Fixture();
        var g = f.Game;
        var room = g.Room;
        room.MapId = room.MapDifficultyId = map;
        room.Difficulty = 3;
        room.UpgradePlan = 4;
        var board = new BoardMap(_configs.GetMapTopology(map));
        Set(g, "_board", board);
        var p = f.Player;
        p.Hero.NodeId = board.BornNodes.First().Id;
        Invoke(g, "InitPveMissionsAndMonstersLocked");
        var ally = Add(f, 102, p.Hero.NodeId);
        ally.IsBot = true;
        int oldGold = p.Hero.Gold, oldRound = room.Round;
        bool garden = map == 82017;
        int missionId = garden ? 321210 : 320020;
        var m = room.MapMissions.First(x => x.MissionId == missionId);
        async Task CompleteKill(MapMission task)
        {
            var target = task.Targets.First();
            int required = target.TargetNum;
            for (int i = 0; i < required; i++)
            {
                var enemy = Actor(990001+i, target.TargetId[0], p.Hero.NodeId, true);
                enemy.Hero.Hp = 0;
                await Call(g, "OnMonsterKilledInPveLockedAsync", p, enemy);
            }
            Require(task.MissionState == MapMission.Types.State.Accept && task.Targets.All(x => x.TargetNum == 0), $"Early or missing mission {task.MissionId}");
        }
        await CompleteKill(m);
        if (!garden) await Call(g, "AdvancePveProgressLockedAsync", 8);
        var boss = room.Monsters.FirstOrDefault(b => b.Hero.HeroId == 1004);
        int defense = boss?.Hero.Defense ?? 0;
        if (garden)
        {
            var build = room.MapMissions.Single(x => x.MissionId == 321250);
            Invoke(g, "AdvanceNonKillMissionsLocked", MapMissionTarget.Types.Type.BuildBuilding,
                build.Targets[0].TargetNum, p.Id);
        }
        else await CompleteKill(room.MapMissions.Single(x => x.MissionId is 320060 or 320050));
        Require(p.Hero.Gold == oldGold && PendingCommand(g) != CmdIds.SelectRelicC2S, "Early reward or placeholder gold");
        await Call(g, "BeginNextRoundLockedAsync");
        Require(room.Round == oldRound && Get<int>(g, "_roundMissionRelicTier") == 1 &&
            ally.Hero.SelectRelics.Count == 1, "First reward missing or bot skipped");
        if (garden) Require(Cards(p).Any(x => x is >= 21026 and <= 21031), "Missing plant reward");
        p.Hero.ReRollNum = 1;
        await g.HandleSelectRelicAsync(1, new SelectRelicC2S { IsReroll = true }, p.Id);
        Require(Get<int>(g, "_roundMissionRelicTier") == 1 && ally.Hero.SelectRelics.Count == 1,
            "Reroll granted a second bot reward");
        await g.HandleSelectRelicAsync(2, new SelectRelicC2S { Idx = 0 }, p.Id);
        Require(room.Round == oldRound && Get<int>(g, "_roundMissionRelicTier") == (garden ? 3 : 2),
            "Second reward missing or out of order");
        if (!garden) Require(boss?.Hero.Defense == defense - 6, "Missing pirate mission defense change");
        await g.HandleSelectRelicAsync(3, new SelectRelicC2S { Idx = 0 }, p.Id);
        Require(room.Round == oldRound + 1 && p.Hero.SelectRelics.Count == 2 && ally.Hero.SelectRelics.Count == 2,
            "Round did not resume after both mission choices");
    }
}
