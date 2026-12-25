using OfflineServer.Data;
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task Map18Contact()
    {
        foreach (var (map,id) in new[]{(82008,1010),(82010,1016),(82014,1033),(82008,1009)})
        {
            using var f=OrderRoom(map);
            var m=AddForOrder(f.Game,id,1);
            FaceMonster(m,1,2);f.Player.Hero.NodeId=2;
            Get<Dictionary<long,int>>(f.Game,"_monsterSkillCd")[m.Id]=9;
            await RunQueuedMonster(f.Game,m);
            var path=f.Sink.Pushes.OfType<MoveS2C>().Single(x=>x.PlayerId==m.Id);
            Require(path.NodeIds[0]==2,"no first step");
            Require(Get<Queue<(long,long,int)>>(f.Game,"_contactFights").Count==(id==1009?1:0),"bad contact "+id);
        }
    }

    private static async Task Map18Fog()
    {
        foreach(bool mod in new[]{false,true})
        {
            using var f=OrderRoom(82014);
            var p=f.Player;var g=f.Game;
            Invoke(g,"PlaceWaveObjects");p.Hero.Hp=6;p.Hero.NodeId=37;
            if(mod)Invoke(g,"ApplyModification",p,3,103301,new List<HeroAttrEffect>());
            await Call(g,"ResolveLandingNodeLockedAsync",p);
            Require(p.Hero.Hp==(mod?8:4),"unexpected landing HP");
        }
    }
    private static int[] Map18FogCells(GameRoom g)=>g.Room.LandBuffs
        .Where(pair=>pair.Value.Buffs.Values.Any(b=>b.BuffId==240001)).Select(x=>x.Key).Order().ToArray();
    private static async Task Map18FogCast()
    {
        using var f=OrderRoom(82014);
        var g=f.Game;
        Invoke(g,"PlaceWaveObjects");
        var m=AddForOrder(g,1033,1);
        m.Hero.NodeId=5;await Call(g,"TryCastMonsterActiveSkillLockedAsync",m);
        var cells=Map18FogCells(g);
        m.Hero.NodeId=25;g.Room.Round=4;
        Require(cells.Contains(5)&&cells.SequenceEqual(Map18FogCells(g)),"mist moved before new cast");
        Get<Dictionary<long,int>>(g,"_monsterSkillCd")[m.Id]=0;
        await Call(g,"TryCastMonsterActiveSkillLockedAsync",m);
        Require(Map18FogCells(g).SequenceEqual(new[]{23,24,25,26,27,37,38,39,40,41}),"stale or missing fog");
    }
    private static async Task Map18Cups()
    {
        using var f=OrderRoom(82013);
        var g=f.Game;var p=f.Player;
        g.Room.CampId=2027;
        var ally=AddForOrder(g,2027,1);var b=AddForOrder(g,1026,1);
        int before=p.Hero.Attack,hp=b.Hero.Hp;
        await Call(g,"ActivateBranchMissionAsync",320560);
        var job=g.Room.MapMissions.Single(t=>t.MissionId==320560);
        for(int i=1;i<=5;i++)
        {
            p.Hero.NodeId=i;
            await Call(g,"PlaceLandTrapLockedAsync",i,2300,ally.Id);
            await Call(g,"GatherGourdAsync",p);
            await Call(g,"GatherGourdAsync",p);
            Require(job.Targets[0].TargetNum==4-i&&job.MissionState==MapMission.Types.State.Accept&&p.Hero.Attack==before+i,"gourd counted incorrectly");
        }
        await Call(g,"DragonObjective",p.Id);
        await Call(g,"DragonObjective",p.Id);
        Require(job.MissionState==MapMission.Types.State.Complete&&p.Hero.SelectRelics.ContainsKey(50059)&&b.Hero.Hp==hp-b.Hero.MaxHp/5,"gourd reward not exactly once");
    }
    private static async Task Map18Scales()
    {
        using var f=OrderRoom(82013);
        var g=f.Game;g.Room.CampId=2026;
        var boss=AddForOrder(g,1027,1);int a=boss.Hero.Attack,d=boss.Hero.Defense;
        await Call(g,"ActivateBranchMissionAsync",320570);
        for(int i=0;i<11;i++){
            Invoke(g,"ScaleUp",boss,1,new List<HeroAttrEffect>());
            await Call(g,"CheckVictoryLockedAsync");
        }
        Require(g.Room.MapMissions.Single(t=>t.MissionId==320570).MissionState==MapMission.Types.State.Accept,"scale mission settled before round end");
        await Call(g,"DragonObjective",0L);
        Require(boss.Hero.Attack==a&&boss.Hero.Defense==d&&Status(boss,10271101)?.Progress==0&&
            f.Player.Hero.SelectRelics.ContainsKey(50058),"scale mission or rollback failed");
    }
    private static async Task Map18Plant()
    {
        using var f=OrderRoom(82017);
        var g=f.Game;var p=f.Player;
        var invalid=new UseEffectCardC2S{CardId=21028};invalid.TargetNodeIds.Add(1);
        Require(!(bool)Invoke(g,"ValidateSpecialCardTarget",p,invalid),"non-plot accepted");
        var ok=new UseEffectCardC2S{CardId=21028};ok.TargetBuildingGuids.Add(2);
        Require((bool)Invoke(g,"ValidateSpecialCardTarget",p,ok)&&ok.TargetNodeIds.Single()==3,"slot lookup");
        var n=Get<BoardMap>(g,"_board").GetNode(3);int before=n.LandType;
        p.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",21028));
        await Call(g,"ResolveEffectCardLockedAsync",p,ok,false,false);
        Require(g.Room.Buildings[2]==30003&&n.LandType==before&&!(bool)Invoke(g,"ValidateSpecialCardTarget",p,ok),"stale plant or changed tile");
        p.Hero.Hp=5;p.Hero.NodeId=3;
        await Call(g,"CrossForestBuilding18",p);
        var peachPush = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Last();
        Require(p.Hero.Hp==7 && peachPush.Cause?.S==CauseOrigin.Types.source.Building && peachPush.Cause.Id==30003
            && peachPush.EffectDatas.Any(e=>e.BuildingTrigger is { LandBuildingGuid: 2 }),"peach crossing failed");
    }
    private static async Task Map18Pot()
    {
        using var f=OrderRoom(82016);
        var g=f.Game;var p=f.Player;var m=AddForOrder(g,1069,1);
        Invoke(g,"InitLibrary82016MonsterSpawnStateLocked",m,true);
        Invoke(g,"ChangeLibraryCrimeStacksLocked",p,3,new List<HeroAttrEffect>());
        int old=m.Hero.Attack;
        Set(g,"_inMonsterPhase",true);
        await Call(g,"StartFightLockedAsync",m,p,false,true,0);
        object b=Get<object>(g,"_battle");
        Require(Get<Battle>(b,"Proto").Attacker.InitAtk==old&&p.Hero.CrimeNum==3,"pot advanced before roll");
        Set(b,"PendingDamage",1);Set(b,"PendingNeedFightBack",false);
        await Call(g,"FinalizeSingleStrikeAndNextAsync");
        Require(m.Hero.Attack==old+1&&p.Hero.CrimeNum==2&&m.Hero.CrimeNum==2,"pot transfer failed");
        await Call(g,"FinishChallengeAsync",p,m);
        Require(m.Hero.Attack==old+1&&p.Hero.CrimeNum==2,"retaliation stole evidence");
    }
    private static async Task Map18Dodge()
    {
        foreach (int id in new[]{1030,1040,1028})
        {
            using var f=OrderRoom(id==1040?82014:82013);
            var g=f.Game;var m=AddForOrder(g,id,1);
            await Call(g,"StartFightLockedAsync",f.Player,m,false,true,0);
            await Call(g,"ExecuteBattleDefendChoiceAsync",0L,m.Id,false,0);
            var reply=f.Sink.Pushes.OfType<BattleChoiceS2C>().Last();
            Require(reply.Dodge==(id!=1028)&&(id!=1040||reply.Val==4),"bad defense "+id);
        }
    }
    private static async Task Map18Queue()
    {
        using var f=OrderRoom(82007);var g=f.Game;
        foreach(int kind in new[]{1004,1002,1005,1025,1005,1025,1005,1005,1001})
            AddForOrder(g,kind,g.Room.Monsters.Count(a=>a.Hero.HeroId==kind)+1);
        await Call(g,"StartMonsterPhaseLockedAsync");
        Require(OrderKinds(g).SequenceEqual(new[]{1001,1025,1005,1005,1025,1005,1005,1002,1004}),"mixed dream wave");
    }
}
