using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static BoardMap InitMap(Fixture f,int key,int level)
    {
        var r=f.Game.Room;
        r.MapDifficultyId=key;
        r.MapId=key>=1000000 ? key/100 : key;
        r.MapType=r.MapId>=83000 ? 12 : 4;
        r.Difficulty=level;
        var board=new BoardMap(_configs.GetMapTopology(r.MapId));
        Set(f.Game,"_board",board);
        f.Player.Hero.NodeId=board.BornNodes.First().Id;
        Invoke(f.Game,"InitPveMissionsAndMonstersLocked");
        return board;
    }

    private static async Task MapPhaseCoverage()
    {
        int count=0;
        foreach(var (key,d) in _configs.Map.GameDifficultyDict.Where(x=>x.Key>=82000))
        foreach(var row in d.MapGameDifficultyConfigureItems)
        {
            using var f=new Fixture();
            var g=f.Game;
            var board=InitMap(f,key,row.Index);
            Require(Get<int>(g,"_pveProgressLimit")==Math.Max(6,row.ProgressLimit>0?row.ProgressLimit:10),$"Limit {key}/{row.Index}");
            for(int i=1;i<=Math.Min(10,row.ProgressLimit);i++)
            {
                g.Room.Round=i;
                await Call(g,"MapRoundAsync");
                await Call(g,"AdvancePveProgressLockedAsync",1);
                foreach(var m in g.Room.Monsters.Where(x=>x.Hero.Hp>0))
                    Require(board.GetNode(m.Hero.NodeId)!=null && m.Hero.MaxHp>=m.Hero.Hp,$"Invalid spawn {key}/{row.Index}/{m.Hero.HeroId}");
            }
            count++;
        }
        Console.WriteLine($"Map variants tested: {count}");
        Require(count>=65,"Missing map data");
    }

    private static async Task MonsterSkillCoverage()
    {
        int count=0;
        foreach(var (id,attr) in _configs.Monster.AttributeDict)
        foreach(var row in attr.MonsterAttributeConfigureItems)
        {
            if(!_configs.Monster.InfoDict.ContainsKey(id)) continue;
            using var f=new Fixture();
            var g=f.Game;
            int key=id switch
            {
                >=1013 and <=1017 or 1054 or 1055 => 82010,
                >=1018 and <=1024 or 1077 or 1078 => 8201202,
                >=1025 and <=1032 or 2026 or 2027 => 82013,
                >=1033 and <=1040 => 82014,
                >=1041 and <=1053 => 82015,
                >=1061 and <=1066 => 8300301,
                >=1067 and <=1070 or 1076 => 82016,
                >=1071 and <=1075 => 82017,
                >=1008 and <=1012 => 82008,
                _ => 82007
            };
            InitMap(f,key,row.Index);
            g.Room.Monsters.Clear();
            var m=(Player)Invoke(g,"CreateMonsterActor",id,f.Player.Hero.NodeId);
            Require(m!=null && m.Hero.MaxHp==Math.Max(1,row.Blood),$"HP {id}/{row.Index}");
            g.Room.Monsters.Add(m);
            g.Room.Round=3;
            var fx=new List<HeroAttrEffect>();
            try
            {
                await Call(g,"StartMapMonsterAsync",m);
                bool cast=await CallBool(g,"TryCastMonsterActiveSkillLockedAsync",m);
                if(row.PveActiveSkill==0 && row.PveActiveSkillExtra.Count==0 && id!=1014)
                    Require(!cast,$"Disabled active {id}/{row.Index}");
                Invoke(g,"EndMapMonster",m,fx);
                Invoke(g,"DealEventDamageLocked",m,1,fx);
                Require(m.Hero.Hp>=0 && m.Hero.Hp<=m.Hero.MaxHp,"Invalid monster hp");
            }
            catch(Exception ex) { throw new Exception($"Monster {id}/{row.Index} {ex.GetBaseException().Message}",ex); }
            count++;
        }
        Console.WriteLine($"Monster rows tested: {count}");
        Require(count>=375,"Missing monster data");
    }

    private static async Task ExtremeWater()
    {
        foreach(bool timed in new[]{true,false})
        {
            using var f=new Fixture();
            var g=f.Game;
            InitMap(f,82010,4);
            await Call(g,"AdvancePveProgressLockedAsync",2);
            var lion=g.Room.Monsters.Single(m=>m.Hero.HeroId==1013);
            var pad=g.Room.Monsters.Single(m=>m.Hero.HeroId==1014);
            g.Room.Round=7;
            await Call(g,"FuseLionAsync");
            Require(lion.Hero.Hp>188,"Early fusion");
            if(timed) g.Room.Round++;
            else
            {
                Invoke(g,"DealEventDamageLocked",pad,999,new List<HeroAttrEffect>());
                Require(pad.Hero.Hp==188 && lion.Hero.Hp==188,"Shared floor");
            }
            await Call(g,"FuseLionAsync");
            await Call(g,"FuseLionAsync");
            Require(pad.Hero.Hp==0 && lion.Hero.Hp==0 && !Get<bool>(g,"_bossDefeated") &&
                g.Room.Monsters.Count(m=>m.Hero.HeroId==1055 && m.Hero.Hp>0)==1,"Fusion counted as kill or duplicated");
        }
    }

    private static async Task PlatformPreview()
    {
        using var f=new Fixture();
        var g=f.Game;
        InitMap(f,82010,3);
        await Call(g,"AdvancePveProgressLockedAsync",2);
        var pad=g.Room.Monsters.Single(m=>m.Hero.HeroId==1014);
        var lion=g.Room.Monsters.Single(m=>m.Hero.HeroId==1013);
        for(int i=0;i<2;i++) Invoke(g,"DealEventDamageLocked",pad,1,new List<HeroAttrEffect>());
        int start=pad.Hero.Hp;
        Get<CancellationTokenSource>(g,"_roomCts").Cancel();
        await Call(g,"StartFightLockedAsync",f.Player,pad,false,true,-1);
        var b=Get<Battle>(Get<object>(g,"_battle"),"Proto");
        b.Attacker.Atk=6+b.Defender.InitDef;
        await Call(g,"ExecuteBattleDefendChoiceAsync",0L,pad.Id,false,1);
        await Call(g,"SendBattleStrikeResultAsync");
        int preview=f.Sink.Pushes.OfType<BattleS2C>().Last(x=>x.Battle.IsEnd).Battle.Defender.IncHp;
        Require(preview==-7 && pad.Hero.Hp==start,$"Preview {preview}");
        await Call(g,"FinalizeSingleStrikeAndNextAsync");
        Require(start-pad.Hero.Hp==7 && lion.Hero.Hp==pad.Hero.Hp,"Shared final damage");
    }

    private static async Task ThiefMove()
    {
        using var f=MonsterFixture();
        f.First.Hero.HeroId=1001;
        var turn=await RunMonsterTurn(f);
        VerifyMonsterMovement(f,turn,3);
        f.First.Hero.NodeId=f.Player.Hero.NodeId;
        f.Player.Hero.Gold=3;
        int before=f.First.Hero.Gold;
        await Call(f.Game,"MonsterPassingAsync",f.First,new List<Player>{f.Player});
        Require(f.Player.Hero.Gold==0 && f.First.Hero.Gold==before+3,"Theft amount");
    }

    private static async Task KingThreshold()
    {
        using var f=new Fixture();
        var g=f.Game;
        InitMap(f,82017,3);
        await Call(g,"AdvancePveProgressLockedAsync",2);
        var king=g.Room.Monsters.Single(m=>m.Hero.HeroId==1071);
        king.Hero.Hp=king.Hero.MaxHp*3/5+1;
        await Call(g,"StartFightLockedAsync",f.Player,king,false,true,-1);
        var battle=Get<object>(g,"_battle");
        var proto=Get<Battle>(battle,"Proto");
        proto.Attacker.Atk=2+proto.Defender.InitDef;
        await Call(g,"ExecuteBattleDefendChoiceAsync",0L,king.Id,false,1);
        Require(Get<bool>(battle,"PendingNeedFightBack"),"Counter at 60%");
    }

    private static async Task ExtremeAcademy()
    {
        foreach(int id in new[]{1018,1019})
        {
            using var f=new Fixture();
            var g=f.Game;
            InitMap(f,8201202,4);
            g.Room.Monsters.Clear();
            var boss=(Player)Invoke(g,"CreateMonsterActor",id,f.Player.Hero.NodeId);
            g.Room.Monsters.Add(boss);
            Set(g,"_academyWinner",id==1018?1021:1022);
            int floor=boss.Hero.MaxHp*(id==1018?70:60)/100;
            var fx=new List<HeroAttrEffect>();
            Invoke(g,"DealEventDamageLocked",boss,999,fx);
            Require(boss.Hero.Hp==floor,"Academy floor");
            await Call(g,"BranchRoundStartAsync");
            await Call(g,"BranchRoundStartAsync");
            Require(g.Room.Monsters.Count(m=>m.Hero.HeroId==(id==1018?1077:1078))==1,"Deputy count");
            Invoke(g,"DealEventDamageLocked",boss,2,fx);
            Require(boss.Hero.Hp==floor-2,"Shield remained after reinforcement");
            if(id==1019)
            {
                var pot=(Player)Invoke(g,"CreateMonsterActor",1023,boss.Hero.NodeId);
                g.Room.Monsters.Add(pot);
                int attack=boss.Hero.Attack;
                await Call(g,"TryCastMonsterActiveSkillLockedAsync",boss);
                int hp=boss.Hero.Hp;
                Invoke(g,"EndMapMonster",boss,fx);
                Require(boss.Hero.Hp==hp && hp>floor-2 && pot.Hero.Hp==0 && boss.Hero.Attack==attack+1,"Tea absorption");
            }
            else
            {
                for(int i=0;i<2;i++) g.Room.Players.Add(Actor(90010+i,103,f.Player.Hero.NodeId,false));
                foreach(var p in g.Room.Players)
                    Invoke(g,"PutHeroStatus",p,2101001,101802,1,0,fx,buff_source.Types.source.Skill);
                Invoke(g,"EndMapMonster",boss,fx);
                Require(Get<Queue<(long,long)>>(g,"_monsterChallenges").Count==3,"Officer remote challenges");
            }
        }
    }

    private static async Task MonsterCadence()
    {
        using var f=new Fixture();
        var g=f.Game;
        InitMap(f,82017,3);
        var dino=(Player)Invoke(g,"CreateMonsterActor",1072,f.Player.Hero.NodeId);
        g.Room.Monsters.Add(dino);
        int hp=f.Player.Hero.Hp, attack=dino.Hero.Attack;
        for(int i=0;i<2;i++)
        {
            await Call(g,"TryCastMonsterActiveSkillLockedAsync",dino);
            g.Room.Round++;
        }
        Require(f.Player.Hero.Hp==hp-4 && dino.Hero.Attack==attack+2,"CD 1 must fire every turn");
    }

    private static async Task MonsterExpiry()
    {
        using var f=new Fixture();
        int defense=f.Player.Hero.Defense=3;
        Invoke(f.Game,"MonsterTag",f.Player,new List<HeroAttrEffect>());
        Require(f.Player.Hero.Defense==defense-1,"Tag defense");
        f.Game.Room.Round+=2;
        await Call(f.Game,"MapRoundAsync");
        Require(f.Player.Hero.Defense==defense-1,"Tag must wait for holder action end");
        Invoke(f.Game,"DecayCurrentActionMonsterAndCardStatusesOnActionEndLocked",f.Player,new List<HeroAttrEffect>());
        Invoke(f.Game,"DecayCurrentActionMonsterAndCardStatusesOnActionEndLocked",f.Player,new List<HeroAttrEffect>());
        Require(f.Player.Hero.Defense==defense,"Tag cleanup");
    }
}
