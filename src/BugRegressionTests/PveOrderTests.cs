using OfflineServer.Game;
using party.model;

internal static partial class Program
{
    // Cancel automatic continuation so tests can examine the queue, not wall clock timing.
    private static Fixture OrderRoom(int map)
    {
        var f = new Fixture(50);
        var g = f.Game;
        Get<CancellationTokenSource>(g, "_roomCts").Cancel();
        g.Room.Monsters.Clear();
        g.Room.MapId = map;
        g.Room.Difficulty = 3;
        g.Room.MapDifficultyId = map == 82012 ? 8201201 : map;
        Set(g, "_bossAwakened", true);
        Set(g, "_pveProgressLimit", 18);
        Set(g, "_board", new BoardMap(_configs.GetMapTopology(map)));
        return f;
    }

    private static Player AddForOrder(GameRoom g, int kind, int index)
    {
        var actor = (Player)Invoke(g, "CreateMonsterActor", kind, 2);
        actor.Hero.MonsterIndex = index;
        g.Room.Monsters.Add(actor);
        return actor;
    }

    private static int[] OrderKinds(GameRoom g) =>
        Get<Queue<long>>(g, "_monsterTurnQueue").Select(id => g.Room.Monsters.Single(m => m.Id == id).Hero.HeroId).ToArray();

    // Issue #6, YouBaoWW. 顺序另以 12 月 16 日两局官服行动通知校正。
    private static async Task PveDragonLiveOrder()
    {
        using var f = OrderRoom(82013);
        var g = f.Game;
        foreach (int id in new[]{4,2,1,3}) AddForOrder(g,1028,id);
        AddForOrder(g,1031,1);
        AddForOrder(g,1001,2);
        AddForOrder(g,1001,1);
        await Call(g, "StartMonsterPhaseLockedAsync");
        Require(OrderKinds(g).SequenceEqual(new[]{1001,1001,1031,1028,1028,1028,1028}),
            "Dragon palace #454–540: speaker acts before crabs");
    }

    private static async Task PvePirateLiveOrder()
    {
        using var f = OrderRoom(82007);
        var g = f.Game;
        AddForOrder(g,1004,1);
        AddForOrder(g,1005,2);
        AddForOrder(g,1005,1);
        await Call(g, "StartMonsterPhaseLockedAsync");
        var queue = Get<Queue<long>>(g,"_monsterTurnQueue");
        queue.Dequeue();
        await Call(g,"SpawnAtAsync",1002,3);
        queue.Dequeue();
        await Call(g,"SpawnAtAsync",1002,4);
        Require(OrderKinds(g).SequenceEqual(new[]{1004,1002,1002}),"New sharks cut in before king");
        queue.Clear();
        g.Room.Round++;
        await Call(g, "StartMonsterPhaseLockedAsync");
        Require(OrderKinds(g).SequenceEqual(new[]{1005,1005,1002,1002,1004}),
            "Pirates #1502–1524: elites, sharks, king");
    }

    private static async Task PveAlleyOrdinaryOrder()
    {
        using var f = OrderRoom(82014);
        var g = f.Game;
        int[] expected = { 1001,1040,1035,1034,1036,1033,1037 };
        int i = 1;
        foreach (int kind in expected.Reverse()) AddForOrder(g,kind,i++);
        await Call(g, "StartMonsterPhaseLockedAsync");
        Require(OrderKinds(g).SequenceEqual(expected), "Alley " + string.Join(",", OrderKinds(g)));
    }

    private static async Task PveEncounterOrder()
    {
        using var f = new Fixture();
        var g = f.Game;
        g.Room.MapId = 82014;
        g.Room.Monsters.Clear();
        var last = AddForOrder(g,1034,1);
        var second = AddForOrder(g,1035,9);
        var first = AddForOrder(g,1035,2);
        Set(g, "_currentMoveRemaining", 1);
        await Call(g, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        await Until(() => f.Sink.BattlePrompts().Any(), "No same-tile prompt");
        Require(f.Sink.BattlePrompts().Last()==first.Id, "Wrong first monster");
        Require(Get<Queue<long>>(g, "_movementEncounterQueue").SequenceEqual(new[]{second.Id,last.Id}), "Wrong remaining encounters");
    }

    private static async Task PveMixedTypes()
    {
        foreach (var (map, earlier, later) in new[]{(82012,1024,1023),(82015,1047,1046),(82013,1028,1002)})
        {
            using var f = OrderRoom(map);
            var g = f.Game;
            // A later species can have a lower display number. Storage order may also change.
            var first = AddForOrder(g,earlier,2);
            AddForOrder(g,later,1);
            g.Room.Monsters.Remove(first);
            g.Room.Monsters.Add(first);
            await Call(g, "StartMonsterPhaseLockedAsync");
            Require(OrderKinds(g).SequenceEqual(new[]{earlier,later}), "Family priority on " + map);
        }
    }

    private static async Task PveLateArrivals()
    {
        using var f = OrderRoom(82014);
        var g = f.Game;
        var done = AddForOrder(g,1001,1);
        var next = AddForOrder(g,1036,2);
        Set(g,"_inMonsterPhase",true);
        Set(g,"_actingMonsterId",done.Id);
        var queue = Get<Queue<long>>(g,"_monsterTurnQueue");
        queue.Enqueue(next.Id);
        await Call(g,"SpawnAtAsync",1034,3);
        g.Room.GameProgress=9;
        g.Room.MapEventIds.Add(32062);
        Set(g,"_libPendingDeathProgressDelta",1);
        await Call(g,"FlushLibrary82016PendingDeathProgressLockedAsync");
        await Call(g,"SpawnAtAsync",1035,4);
        Require(OrderKinds(g).SequenceEqual(new[]{1036,1035,1034,1036,1034,1034}), "Resident / summons / knockout " + string.Join(",",OrderKinds(g)));
        Require(queue.Distinct().Count()==6 && !queue.Contains(done.Id), "An already acting monster was queued again");
        g.Room.Round++;
        await Call(g,"StartMonsterPhaseLockedAsync");
        Require(OrderKinds(g).SequenceEqual(new[]{1001,1035,1034,1034,1034,1036,1036}), "One-round order leaked");
    }

    private static async Task PveKnockoutGroup(int map,int wave)
    {
        using var f=OrderRoom(map);
        var g=f.Game;
        g.Room.GameProgress=wave==32087?6:9;
        g.Room.MapEventIds.Add(wave);
        Set(g,"_inMonsterPhase",true);
        Set(g,"_libPendingDeathProgressDelta",1);
        await Call(g,"FlushLibrary82016PendingDeathProgressLockedAsync");
        var expected=wave switch {
            32047 => new[]{1021,1021,1022,1022},
            32062 => new[]{1036,1034,1034},
            _ => new[]{1045,1045,1043,1043}
        };
        Require(g.Room.Monsters.Count==expected.Length, "Expected event was not triggered");
        Require(OrderKinds(g).SequenceEqual(expected), $"Wave {wave}, queue [{string.Join(",",OrderKinds(g))}]");
    }

    private static async Task PveLibraryKnockoutProgress()
    {
        using var f=OrderRoom(82016);
        var g=f.Game;
        g.Room.GameProgress=6;
        Set(g,"_inMonsterPhase",true);
        Set(g,"_libPendingDeathProgressDelta",1);
        await Call(g,"FlushLibrary82016PendingDeathProgressLockedAsync");
        Require(g.Room.Monsters.Count==4, "Library wave missing");
        Require(OrderKinds(g).SequenceEqual(new[]{1068,1076,1070,1022}), "Library death wave not appended in action order");
    }

    private static async Task PveCreationOrder()
    {
        using var f=OrderRoom(82014);
        var g=f.Game;
        var m=AddForOrder(g,1033,1);
        Set(g,"_inMonsterPhase",true);
        Set(g,"_actingMonsterId",m.Id);
        Set(g,"_nextCreation",1038);
        await Call(g,"ReviveCreationAsync",m);
        Require(OrderKinds(g).SequenceEqual(new[]{1038}), "New creation has no turn");
    }

    private static async Task PveOrdinaryWaveControl()
    {
        using var f=OrderRoom(82012);
        var g=f.Game;
        await Call(g,"RunWaveEventLockedAsync",32047);
        Require(OrderKinds(g).Length==0,"Ordinary wave started a monster phase");
        await Call(g,"StartMonsterPhaseLockedAsync");
        Require(OrderKinds(g).SequenceEqual(new[]{1022,1022,1021,1021}), "Ordinary wave must use normal priority");
    }
}
