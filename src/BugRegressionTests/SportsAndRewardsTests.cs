using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    static IEnumerable<(string Name, Func<Task> Run)> SportsAndRewardCases()
    {
        foreach (int map in new[] { 83001, 83002, 83003 })
            yield return ($"Sports seats {map}", () => SportsSeats(map));
        yield return ("Sports change and capacity guard", SportsSwitch);
        yield return ("Academy configured gold and wave", AcademyGold);
        yield return ("No generic gold or draw for branch missions", NoFallbackLoot);
        yield return ("Rin page chain before discard", RinPageChain);
        yield return ("Rin overflow resolved by spending", RinSpend);
        yield return ("Luka homes and stations", LukaStations);
    }

    static async Task SportsSeats(int map)
    {
        var dir = Directory.CreateTempSubdirectory("ap-sports-");
        try
        {
            var store = new AccountStore(_configs, dir.FullName);
            foreach (int mode in new[] { 4, 12 })
            foreach (int n in new[] { 1, 3 })
            {
                var g = new GameRoom(_configs, store, new Sink());
                try
                {
                    var room = g.CreateRoom(new CreateRoomC2S { MapId = map, Mode = mode, Difficulty = 3 }, store.BuildRoomHostPlayer());
                    for (int i = 1; i < n; i++)
                    {
                        var guest = store.BuildBotPlayer(i, i);
                        guest.IsBot = false;
                        room.Players.Add(guest);
                    }
                    Require(room.MapType == 12, "incorrect room summary");
                    g.StartGame(new StartGameC2S());
                    Require(room.Players.Count == 3 && room.Players.Count(p => p.IsBot) == 3 - n &&
                        room.Players.All(p => p.Slot < 3), "wrong seat allocation");
                    foreach (var p in room.Players) room.Box.Box[p.Id].HeroId = 102 + p.Slot;
                    await Call(g, "EnterReadyLoadingStateLockedAsync");
                    Require(room.Players.Select(p => p.Hero.NodeId).Distinct().Count() == 3 &&
                        room.Monsters.Count(m => m.Hero.HeroId == 1061) == 1, "duplicate spawn or referee");
                    Require(room.RoomTerms.Count == 2 && room.Players[0].Hero.UseCardMaxNum >= 2, "missing initial terms");
                }
                finally { g.DisposeRoom(); }
            }
        }
        finally { dir.Delete(true); }
    }

    static Task SportsSwitch()
    {
        using var f = F(102);
        var g = f.Game;
        var r = g.Room;
        r.MapId = 82012;
        r.Pwd = "123";
        Add(f, 103, 2);
        Add(f, 104, 3);
        var fourth = Add(f, 105, 4);
        foreach (int mode in new[] { 0, 4, 12 })
            Require(g.ChangeRoom(new ChangeRoomC2S { MapId = 83001, Mode = mode }) == null &&
                r.MapId == 82012 && r.MapType == 4 && r.Pwd == "123" && r.Players.Count == 4, "partial room change");
        r.Players.Remove(fourth);
        g.ChangeRoom(new ChangeRoomC2S { MapId = 83002 });
        g.ChangeRoom(new ChangeRoomC2S { Mode = 4, Difficulty = 3 });
        Require(r.MapType == 12, "omitted map bypass");
        r.Players.Add(fourth);
        Require(g.StartGame(new StartGameC2S()) == null, "overfull start");
        g.ChangeRoom(new ChangeRoomC2S { MapId = 82012 });
        Require(r.MapType == 4, "sports leaked into ordinary co-op");
        return Task.CompletedTask;
    }

    static async Task AcademyGold()
    {
        using var f = F(102);
        var g = f.Game;
        var r = g.Room;
        r.MapId = 82012;
        r.Difficulty = 3;
        r.MapEventIds.Add(32045);
        Add(f, 103, 3, 4);
        Add(f, 104, 4, 7);
        Add(f, 105, 5, 8);
        var before = r.Players.Select(p => (p.Hero.Gold, p.Hero.Cards.Count)).ToArray();
        var mission = (MapMission)Invoke(g, "BuildMapMissionFromConfig", 320390);
        r.MapMissions.Add(mission);
        f.First.Hero.HeroId = 1020;
        f.First.Hero.Hp = 0;
        await Call(g, "OnMonsterKilledInPveLockedAsync", f.Player, f.First);
        Require(mission.MissionState == MapMission.Types.State.Accept && mission.Targets[0].TargetNum == 0, "early award");
        await Call(g, "OfferRoundMissionRewardsLockedAsync");
        await Call(g, "OfferRoundMissionRewardsLockedAsync");
        Require(mission.MissionState == MapMission.Types.State.Complete &&
            r.Players.Select(p => (p.Hero.Gold - 6, p.Hero.Cards.Count)).SequenceEqual(before), "gold or card delta");
        Require(f.Sink.Pushes.OfType<MapEventS2C>().Count(e => e.EventId == 32045) == 1, "wave lost or duplicated");
    }

    static async Task NoFallbackLoot()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82015;
        Add(f, 103, 3, 4);
        Add(f, 104, 4, 7);
        Add(f, 105, 5, 1);
        var players = g.Room.Players;
        var before = players.Select(p => (p.Hero.Gold, p.Hero.Cards.Count)).ToArray();
        foreach (int id in new[] { 320800, 320880 })
            await Call(g, "GrantCompletedMissionRewardAsync", (MapMission)Invoke(g, "BuildMapMissionFromConfig", id), f.Player.Id, false);
        Require(players.Select(p => (p.Hero.Gold, p.Hero.Cards.Count)).SequenceEqual(before), "generic mission loot");
    }

    static async Task RinPageChain()
    {
        using var f = F(121);
        var p = f.Player;
        FillHand(f, p);
        Card(f, p, 20031);
        Card(f, p, 20031);
        await Cast(f);
        Require(p.Hero.Cards.Count == 11, "page lost");
        for (int i = 0; i < 2; i++)
            await f.Game.HandleUseEffectCardAsync(200 + i, new UseEffectCardC2S { CardId = 20031, TargetIds = { f.First.Id } }, p.Id);
        Require(p.Hero.Cards.Count == 9 && PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "discard interrupted pages");
        await Call(f.Game, "EndCurrentTurnLockedAsync");
        Require(PendingCommand(f.Game) == CmdIds.AbandonCardC2S, "missing final discard");
        await f.Game.HandleAbandonCardAsync(300, new AbandonCardC2S(), p.Id);
        Require(p.Hero.Cards.Count == 8, "wrong number discarded");
    }

    static async Task RinSpend()
    {
        using var f = F(121);
        var p = f.Player;
        FillHand(f, p);
        await Cast(f);
        await f.Game.HandleUseEffectCardAsync(200, new UseEffectCardC2S { CardId = 20031, TargetIds = { f.First.Id } }, p.Id);
        Require(p.Hero.Cards.Count == 8, "could not spend excess");
        await Call(f.Game, "EndCurrentTurnLockedAsync");
        Require(PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "discarded at cap");
    }

    static async Task LukaStations()
    {
        foreach (int talent in new[] { 0, 11901 })
        {
            using var f = F(119, talent);
            var g = f.Game;
            g.Room.MapId = 82013;
            g.Room.Monsters.Clear();
            var p = f.Player;
            p.Hero.BeBornNodeId = 2;
            int skill = (int)Invoke(g, "GetPlayerActiveSkillId", p);
            p.Hero.SkillCds[skill] = 3;
            var board = Get<BoardMap>(g, "_board");
            // This fixture drives each step itself. Do not also schedule landings that can
            // end this same turn while the next simulated step is being checked.
            Get<CancellationTokenSource>(g, "_roomCts").Cancel();
            foreach (int node in new[] { 2, 3, 4, 5 })
            {
                board.GetNode(node).LandType = (int)(node <= 3 ? LandType.Born : LandType.FillingStation);
                Set(g, "_currentMoveRemaining", 1);
                await Call(g, "ExecuteMoveStepsLockedAsync", p, node);
                Require(p.Hero.NodeId == node, $"Unexpected path at node {node}");
                Require(p.Hero.SkillCds[skill] == (node <= 3 ? 3 : 1), $"CD after node {node}");
            }
        }
    }
}
