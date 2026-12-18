// Adapted from @YouBaoWW’s cooperative mode regression cases.
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> CoopHeadingCases()
    {
        yield return ("Transport portal incoming edge", PortalRecordedEdges);
        yield return ("Transport dragon portal 25 to 44", () => PortalArrival(82013, 24, 25, 44, 45));
        yield return ("Transport dragon portal 44 to 25", () => PortalArrival(82013, 45, 44, 25, 26));
        yield return ("Transport portal straight and clockwise", PortalWall);
        yield return ("Transport portal junction", PortalWater);
        yield return ("Transport crane seat and heading", CraneSeats);
        yield return ("Transport crane damage range and group", CraneContacts);
    }

    private static async Task PortalArrival(int map, int back, int from, int dest, params int[] expected)
    {
        using var f = OrderRoom(map);
        var board = TravelBoard(f);
        TravelStand(f, f.Player, from, back);
        // Keep selection deterministic without changing the production random source.
        board.PortalNodes.RemoveAll(p => p.Id != dest && p.Id != from);
        await Call(f.Game, "ResolveLandingNodeLockedAsync", f.Player);
        var h = f.Player.Hero;
        Require(h.NodeId == dest && TravelSame(h.FrontNodeIds, expected) &&
            TravelSame(board.GetForwardCandidates(dest, h.BackNodeId), expected), $"wrong front {back}->{from} to {dest}");
        var msg = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().First(x => x.EffectDatas.Any(e => e.Place != null));
        var place = msg.EffectDatas.First(x => x.Place != null).Place.Place;
        Require(msg.Cause.Id == dest && place.BackNodeId == -1 && TravelSame(place.FrontNodeIds, expected),
            "portal wire destination or direction");
    }

    private static async Task PortalRecordedEdges()
    {
        await PortalArrival(82007, 14, 15, 30, 29);
        await PortalArrival(82007, 16, 15, 24, 25);
        await PortalArrival(82007, 16, 15, 30, 31);
        await PortalArrival(82007, 23, 24, 15, 14);
        await PortalArrival(82007, 8, 7, 24, 25);
    }

    private static async Task PortalWall()
    {
        await PortalArrival(82008, 1, 2, 38, 37);
        await PortalArrival(82008, 1, 2, 14, 15);
        await PortalArrival(82008, 3, 2, 14, 13);
    }

    private static Task PortalWater() => PortalArrival(82010, 26, 27, 4, 3, 5, 46);

    private static async Task CraneSeats()
    {
        using var f = OrderRoom(82015);
        var board = TravelBoard(f);
        var party = f.Game.Room.Players;
        while (party.Count < 4) TravelMate(f, 13, 20);
        var m = AddForOrder(f.Game, 1045, 1);
        TravelStand(f, m, 13, 16);
        foreach (var p in party)
        {
            TravelStand(f, p, 13, 20);
            p.Hero.BeBornNodeId = board.GetBornNodeForSlot(p.Slot).Id;
        }
        await Call(f.Game, "TryCastMonsterActiveSkillLockedAsync", m);
        int[] wanted = { 0, 41, 42, 3 };
        foreach (var p in party)
            Require(p.Hero.Hp == 8 && p.Hero.NodeId == p.Hero.BeBornNodeId &&
                TravelSame(p.Hero.FrontNodeIds, wanted[p.Slot]), "wrong return for seat " + (1 + p.Slot));
    }

    private static async Task CraneContacts()
    {
        using var f = OrderRoom(82015);
        int At(int d) => TravelBoard(f).Nodes.Keys.First(n => TravelBoard(f).GetDistance(13, n) == d);
        var m = AddForOrder(f.Game, 1045, 1);
        TravelStand(f, m, 13, 16);
        TravelStand(f, f.Player, At(3), -1);
        f.Player.Hero.BeBornNodeId = 27;
        TravelMate(f, 27, 24);
        TravelMate(f, 27, 24);
        var last = TravelMate(f, 13, 20);
        foreach (var a in f.Game.Room.Players) TravelLink(f, a);
        last.Hero.Hp = 2;
        await Call(f.Game, "TryCastMonsterActiveSkillLockedAsync", m);
        Require(last.Hero.Hp == 0 && last.Hero.NodeId == 13, "lethal target should stay");
        Require(f.Player.Hero.Hp == 4 && f.Player.Hero.NodeId == 27 &&
            f.Game.Room.Players.Take(3).All(a => Status(a, 10470101) == null) &&
            f.Game.Room.Players.Skip(1).Take(2).All(a => a.Hero.Hp == 6), "home contact after damage");
    }
}
