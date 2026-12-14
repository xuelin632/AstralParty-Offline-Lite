using OfflineServer.Data;
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task DrinkExpiresOnce(int summon)
    {
        using var f = new Fixture();
        var g = f.Game;
        var p = f.Player;
        int status = summon == 13013 ? 1301207 : 1301205;
        int extra = summon == 13013 ? 4 : 3;
        int initial = p.Hero.Attack;
        await Call(g, "PlaceLandTrapLockedAsync", 1, summon, p.Id);
        await Call(g, "ResolveCangliDrinksOnNodeLockedAsync", p, 1);
        int first = p.Hero.Attack;
        await Call(g, "ClearTurnTempBonusesLockedAsync", p.Id);
        g.Room.Round++;
        await Call(g, "ProcessTurnStartBuffsLockedAsync", p);
        bool active = Status(p, status) != null;
        int second = p.Hero.Attack;
        await Call(g, "ClearTurnTempBonusesLockedAsync", p.Id);
        g.Room.Round++;
        await Call(g, "ProcessTurnStartBuffsLockedAsync", p);
        int last = p.Hero.Attack;
        string actual = $"id={summon} initial={initial} first={first} second={second} active={active} third={last}";
        Console.WriteLine("OBS " + actual);
        Require(first == initial + extra && second == first && active && last == initial && Status(p,status)==null, actual);
    }

    private static async Task DrinkAtZero()
    {
        using var f = new Fixture();
        var g = f.Game;
        var p = f.Player;
        var board = new MapTopologyData { AssetName = "ZeroNode" };
        board.Nodes.Add(new MapNodeData { Id=0, LandType=(int)LandType.DrawCard, NeighborLandIds=new List<int>{1} });
        board.Nodes.Add(new MapNodeData { Id=1, LandType=(int)LandType.DrawCard, NeighborLandIds=new List<int>{0} });
        Set(g, "_board", new BoardMap(board));
        p.Hero.NodeId=1;
        int initial=p.Hero.Attack;
        await Call(g, "PlaceLandTrapLockedAsync", 0, 13012, p.Id);
        Set(g,"_currentMoveRemaining",3);
        await Call(g,"ExecuteMoveStepsLockedAsync",p,0);
        bool retained=(bool)Invoke(g,"HasCangliDrinkAtNodeLocked",0);
        int steps=Get<int>(g,"_currentMoveRemaining");
        string actual=$"tile={p.Hero.NodeId} steps={steps} retained={retained} attackDelta={p.Hero.Attack-initial}";
        Console.WriteLine("OBS " + actual);
        Require(p.Hero.NodeId==0 && !retained && steps==0 && p.Hero.Attack==initial+3,actual);
    }
}
