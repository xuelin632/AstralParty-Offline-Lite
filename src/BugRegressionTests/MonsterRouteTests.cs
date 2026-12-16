using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task RunQueuedMonster(GameRoom g, Player m)
    {
        Set(g, "_inMonsterPhase", true);
        Get<Queue<long>>(g, "_monsterTurnQueue").Enqueue(m.Id);
        await Call(g, "ExecuteNextMonsterTurnAsync");
    }

    private static void FaceMonster(Player m, int tile, int forward)
    {
        m.Hero.NodeId = tile;
        m.Hero.BackNodeId = -1;
        m.Hero.FrontNodeIds.Clear();
        m.Hero.FrontNodeIds.Add(forward);
    }

    private static async Task SpawnDirection(int map, int kind, int tile, int forward, int target)
    {
        using var f = OrderRoom(map);
        var g = f.Game;
        var m = AddForOrder(g, kind, 1);
        FaceMonster(m, tile, forward);
        f.Player.Hero.NodeId = target;
        await RunQueuedMonster(g,m);
        var move = f.Sink.Pushes.OfType<MoveS2C>().Single(x => x.PlayerId == m.Id);
        Require(!move.End && move.NodeIds.First() == forward, "Spawn facing lost on " + map);
    }

    private static Task MonsterJunctions()
    {
        using var f = OrderRoom(82007);
        var g = f.Game;
        var m = AddForOrder(g,1002,1);
        int Step(bool start, params Player[] pool) =>
            (int)Invoke(g, "ChooseMonsterStep", m, pool.ToList(), start);
        f.Player.Hero.NodeId = 36;
        m.Hero.NodeId = 35;
        m.Hero.BackNodeId = 34;
        Require(Step(true,f.Player) == 39, "G9 blue exit confused with unmarked third path");
        Require(Step(false,f.Player) == 36, "Mid-move fork must chase forward");
        FaceMonster(m,35,36);
        f.Player.Hero.NodeId = 34;
        Require(Step(true,f.Player) == 36, "Unmarked spawn exit lost");
        var other = Actor(9,112,39,false);
        f.Player.Slot = 3;
        other.Slot = 0;
        m.Hero.BackNodeId = 36;
        Require(Step(false,f.Player,other) == 39, "Tied targets must use slot, not list order");
        m.Hero.NodeId = 51;
        m.Hero.BackNodeId = 53;
        f.Player.Hero.NodeId = 33;
        Require(Step(true,f.Player) == 50 && Step(false,f.Player) == 52, "Restart and pass-through must differ");
        other.Hero.NodeId = 53;
        Require(Step(false,other,f.Player) == 52, "Target behind should not divert a forward chase");
        int checkedCount = 0;
        foreach(var map in new[]{82007,82008,82010,82012,82013,82014,82015,82016,82017})
        for(int ix=0;ix<_configs.Map.InfoDict[map].Mids.Count;ix++)
        {
            var board = new BoardMap(_configs.GetMapTopology(map,ix));
            Set(g,"_board",board);
            foreach(var node in board.Nodes.Values.Where(n=>n.NeighborLandIds.Count==3))
            {
                var (red,blue) = ((int,int))Invoke(g,"MonsterArrows",board.AssetName,node.Id);
                Require(red != blue && node.NeighborLandIds.Contains(red) && node.NeighborLandIds.Contains(blue),
                    $"Invalid arrow {board.AssetName} at {node.Id}");
                m.Hero.NodeId = node.Id;
                foreach(int back in node.NeighborLandIds)
                {
                    m.Hero.BackNodeId = back;
                    foreach(int goal in board.Nodes.Keys)
                    {
                        f.Player.Hero.NodeId = goal;
                        Require(Step(true,f.Player) == (red == back ? blue : red), "Arrow priority lost");
                        checkedCount++;
                    }
                }
            }
        }
        Require(checkedCount == 8370, "Incomplete fork coverage");
        return Task.CompletedTask;
    }

    private static async Task MonsterContactPath(int map, bool killed)
    {
        using var f = OrderRoom(map);
        var g = f.Game;
        bool library = map == 82016;
        var m = AddForOrder(g, library ? 1069 : 1002,1);
        int hit = library ? 31 : 51;
        int red = library ? 32 : 50;
        FaceMonster(m,library ? 30 : 53,hit);
        f.Player.Hero.NodeId = hit;
        g.Room.Players.Add(Actor(23,112,red,false));
        g.Room.Players.Last().Slot = 1;
        Get<Dictionary<long,int>>(g,"_turnMoveBonus")[m.Id]=4;
        await RunQueuedMonster(g,m);
        var dice = f.Sink.Pushes.OfType<ThrowDiceS2C>().Single(x=>x.PlayerId==m.Id);
        Require(dice.MovePoint >= 5 && m.Hero.NodeId == hit, "First contact did not interrupt the roll");
        await Call(g,"ExecuteNextMonsterTurnAsync");
        var battle=Get<object>(g,"_battle");
        Require(battle != null && Get<Player>(battle,"DefenderPlayer").Id == f.Player.Id, "Wrong contact");
        if(killed)
        {
            m.Hero.Hp=0;
            Set(g,"_battle",null);
            Require(!(bool)await (Task<bool>)Invoke(g,"ResumeContactWalkAsync"), "Dead monster resumed");
        }
        else
        {
            Set(battle,"PendingDamage",1);
            Set(battle,"PendingNeedFightBack",false);
            await Call(g,"FinalizeSingleStrikeAndNextAsync");
            await Call(g,"ExecuteNextMonsterTurnAsync");
        }
        var paths=f.Sink.Pushes.OfType<MoveS2C>().Where(x=>x.PlayerId==m.Id).ToArray();
        Require(paths.Length==(killed?1:2) && paths[0].NodeIds.SequenceEqual(new[]{hit}), "Wrong path segments");
        if(!killed)
        {
            Require(paths[1].NodeIds.First()==red && paths[1].NodeIds.Count==dice.MovePoint-1,
                "Wrong route or missing remainder on " + map);
            Require(Get<Queue<(long,long,int)>>(g,"_contactFights").Count==0 &&
                Get<object>(g,"_battle")==null,"Re-engaged a player on the second tile");
        }
        Require(Get<object>(g,"_contactRemainder")==null && f.Sink.Pushes.OfType<ThrowDiceS2C>().Count(x=>x.PlayerId==m.Id)==1 &&
            f.Sink.Pushes.OfType<ActionStartNotifyS2C>().Count(x=>x.PlayerId==m.Id)==1,"Repeated start or movement roll");
    }

    private static async Task DragonPartner(int survivor)
    {
        foreach(int diff in new[]{0,1,2,3})
        {
            using var f = OrderRoom(82013);
            var g = f.Game;
            g.Room.Difficulty=diff;
            Invoke(g,"InitPveMissionsAndMonstersLocked");
            f.Player.Hero.NodeId=0;
            var speaker = g.Room.Monsters.Single(m=>m.Hero.HeroId==1031);
            var guard = g.Room.Monsters.Single(m=>m.Hero.HeroId==1032);
            Require(speaker.Hero.NodeId==19 && guard.Hero.NodeId==36 &&
                !speaker.Hero.CanCounter && guard.Hero.CanCounter, "Wrong public points or counter flags");
            Require(speaker.Hero.MonsterIndex==1 && guard.Hero.MonsterIndex==1 &&
                speaker.Hero.ActionWeight==30 && guard.Hero.ActionWeight==20,"Incorrect spawn metadata");
            var m=survivor==1031?speaker:guard;
            var dead=survivor==1031?guard:speaker;
            var h=m.Hero;
            int atk=h.Attack,def=h.Defense;
            await RunQueuedMonster(g,m);
            Require(!f.Sink.Pushes.OfType<MoveS2C>().Any(),"Moved before losing partner");
            g.Room.Round++;
            dead.Hero.Hp=0;
            await Call(g,"OnMonsterKilledInPveLockedAsync",f.Player,dead);
            Require(h.Attack==atk+(survivor==1031?2:3) && h.Defense==def+(survivor==1031?2:0) &&
                h.CanCounter,"Missing partner stats");
            await RunQueuedMonster(g,m);
            if(survivor==1032)
            {
                Require(f.Sink.Pushes.OfType<MoveS2C>().Count(x=>x.PlayerId==guard.Id)==1 &&
                    f.Sink.Pushes.OfType<ThrowDiceS2C>().Count(x=>x.PlayerId==guard.Id)==1,
                    "Guard should move on the death round, difficulty " + diff);
                continue;
            }
            Require(!f.Sink.Pushes.OfType<MoveS2C>().Any(),"Speaker moved on partner death round");
            g.Room.Round++;
            await RunQueuedMonster(g,m);
            Require(Status(m,10311102)!=null && h.NodeId==19 &&
                !f.Sink.Pushes.OfType<MoveS2C>().Any() &&
                f.Sink.Pushes.OfType<UseEffectCardS2C>().Any(x=>x.SkillId==103101),
                "Speaker must keep casting without walking");
        }
    }

    private static async Task DragonGuardQueue()
    {
        foreach(bool acted in new[]{false,true})
        {
            using var f=OrderRoom(82013);
            var g=f.Game;
            var guard=AddForOrder(g,1032,1);
            var speaker=AddForOrder(g,1031,1);
            await Call(g,"StartMonsterPhaseLockedAsync");
            var queue=Get<Queue<long>>(g,"_monsterTurnQueue");
            Require(queue.Peek()==guard.Id,"Missing guard turn");
            if(acted) await Call(g,"ExecuteNextMonsterTurnAsync");
            speaker.Hero.Hp=0;
            await Call(g,"OnMonsterKilledInPveLockedAsync",f.Player,speaker);
            Require(queue.Count(id=>id==guard.Id)==(acted?0:1) &&
                !f.Sink.Pushes.OfType<MoveS2C>().Any(),"Death must not grant a bonus action");
            if(acted)
            {
                g.Room.Round++;
                await Call(g,"StartMonsterPhaseLockedAsync");
            }
            await Call(g,"ExecuteNextMonsterTurnAsync");
            Require(!queue.Contains(guard.Id) &&
                f.Sink.Pushes.OfType<MoveS2C>().Count(x=>x.PlayerId==guard.Id)==1 &&
                f.Sink.Pushes.OfType<ThrowDiceS2C>().Count(x=>x.PlayerId==guard.Id)==1,
                "Guard must move exactly once on its next scheduled turn");
        }
    }

    private static async Task DragonFriendlyWalk(int kind)
    {
        using var f=OrderRoom(82013);
        var g=f.Game;
        var m=AddForOrder(g,kind,1);
        m.Hero.TeamId=10;
        m.Hero.NotSelect=true;
        FaceMonster(m,27,26);
        f.Player.Hero.NodeId=26;
        await RunQueuedMonster(g,m);
        Require(f.Sink.Pushes.OfType<MoveS2C>().Single(x=>x.PlayerId==m.Id).NodeIds.First()==26 &&
            Get<Queue<(long,long,int)>>(g,"_contactFights").Count==0, "Friendly movement or combat");
    }

    private static async Task MonsterWeightPairs()
    {
        foreach(var (map,a,b) in new[]{(82013,1001,2026),(82016,1070,1001),(82016,1001,1070),(82013,2026,1001)})
        {
            using var f=OrderRoom(map);
            var g=f.Game;
            var first=AddForOrder(g,a,2);
            var second=AddForOrder(g,b,1);
            Require(first.Hero.ActionWeight==10 && second.Hero.ActionWeight==10,"Wire weights");
            await Call(g,"StartMonsterPhaseLockedAsync");
            Require(OrderKinds(g).SequenceEqual(new[]{a,b}),"Equal weights must follow appearance order");
        }
    }

    private static async Task LibraryGuardDirection()
    {
        using var f=OrderRoom(82016);
        var g=f.Game;
        var wave=(Player)Invoke(g,"CreateMonsterActor",1068,9);
        Require(wave.Hero.FrontNodeIds.SequenceEqual(new[]{10}),"Event guard must face 10");
        await Call(g,"PlaceLibraryGuardGravestoneLockedAsync",9,1,25);
        await Call(g,"TickLibrary82016GuardGravestonesLockedAsync");
        await Call(g,"TickLibrary82016GuardGravestonesLockedAsync");
        var revived=g.Room.Monsters.Single(m=>m.Hero.HeroId==1068);
        int front=revived.Hero.FrontNodeIds.Single();
        Require(front is 8 or 10 && Status(revived,10681202)!=null,"Guard revival state");
        f.Player.Hero.NodeId=18-front;
        await RunQueuedMonster(g,revived);
        Require(f.Sink.Pushes.OfType<MoveS2C>().Single(x=>x.PlayerId==revived.Id).NodeIds.First()==front,
            "Re-rolled guard direction on its first turn");
    }

    private static async Task MonsterTauntDirection()
    {
        using var f=OrderRoom(82016);
        var g=f.Game;
        var m=AddForOrder(g,1023,1);
        FaceMonster(m,8,38);
        f.Player.Hero.NodeId=7;
        Get<Dictionary<long,long>>(g,"_tauntedBy")[m.Id]=f.Player.Id;
        Invoke(g,"PutHeroStatus",m,10011,11013,1,1,new List<HeroAttrEffect>(),buff_source.Types.source.Skill);
        await RunQueuedMonster(g,m);
        Require(f.Sink.Pushes.OfType<MoveS2C>().Single(x=>x.PlayerId==m.Id).NodeIds.First()==7,
            "Taunt must override initial facing");
    }
}
