using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task StatusCards18()
    {
        using var f = F(102);
        var p = f.Player;
        var fx = new List<HeroAttrEffect>();
        await PlayChipCard(f,21003,p);
        await PlayChipCard(f,21003,p);
        Invoke(f.Game,"SetDoubleDice",p,true,fx);
        await Begin(f);
        await Begin(f);
        Require(p.Hero.Buffs.Values.Count(b => b.BuffId == 3000201) == 1, "lost or duplicated double dice");
        await PlayChipCard(f,20006,p);
        await PlayChipCard(f,20006,p);
        p.Hero.Hp = 1;
        await Begin(f);
        Require(p.Hero.Hp == 7 && p.Hero.Buffs.Values.Count(b => b.BuffId == 2000601 && b.KeepRound == 1)==2,
            "independent recovery timers");
        await Begin(f);
        Require(Status(p,2000601)==null,"expired recovery status");
        await Call(f.Game,"PlaceLandTrapLockedAsync",p.Hero.NodeId,2101,p.Id);
        await Call(f.Game,"CrossRoadblockLockedAsync",p,null);
        Require(Status(p,210102)!=null && (int)Invoke(f.Game,"GetEffectiveMoveBonusLocked",p)==2,"roadblock bonus");
        await Call(f.Game,"ConsumeMoveBonusAsync",p);
        Require(Status(p,210102)==null && (int)Invoke(f.Game,"GetEffectiveMoveBonusLocked",p)==0,"roadblock consumption");
    }

    private static async Task StatusResources18()
    {
        using var f = F(104,10401);
        var p = f.Player;
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game,"AddEnergyStacksLocked",p,15,fx);
        Invoke(f.Game,"AddEnergyStacksLocked",p,1,fx);
        Require(p.Hero.EnergyNum==15 && fx.Count(x=>x.EnergyNum!=null)==1,"energy snapshot/cap");
        Invoke(f.Game,"ApplyModification",p,2,21015,fx);
        Require(p.Hero.ModityNum==2 && fx.Any(x=>x.ModifyNum?.CurrNum==2),"modify snapshot");
        for(int i=1;i<=9;i++)
        {
            await PlayChipCard(f,21003,p);
            if (i==3) await GiveChips(f,50081);
        }
        var values = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x=>x.EffectDatas)
            .Where(x=>x.CardAtk!=null).Select(x=>x.CardAtk.Atk);
        Require(p.Hero.CardAtk==5 && values.SequenceEqual(new[]{1,3,4,5}),"card attack total");
        await GiveChips(f,50053,50060,50065);
        Invoke(f.Game,"OnChipDamaged",p,fx);
        Invoke(f.Game,"OnChipDamaged",p,fx);
        Require(Status(p,5005301)?.Progress==2 && Status(p,5006001)?.Progress==1 &&
            Status(p,5006501)?.Progress==0,"chip progress");
        Invoke(f.Game,"OnRelicTurnStartLocked",p,fx);
        Require(Status(p,5005301)?.Progress==1 && Status(p,5006001)?.Progress==0,"chip decay");
    }

    private static Task StatusEnemies18()
    {
        using var f = OrderRoom(82010);
        var g = f.Game;
        g.Room.Difficulty = 4;
        var a = AddForOrder(g,1013,1);
        var b = AddForOrder(g,1014,2);
        Require(a.Hero.IsLockHp && b.Hero.IsLockHp && Status(a,10131103)!=null && Status(b,10141401)!=null && Status(b,10141101)?.Progress==0,"water lock");
        var fx = new List<HeroAttrEffect>();
        Invoke(g,"CommitMonsterDamage",b,1,fx,false);
        Require(Status(b,10141101)?.Progress==1,"platform hits");
        g.Room.Round++;
        Invoke(g,"RefreshMonsterStatuses",fx);
        Require(Status(b,10141101)?.Progress==0,"platform reset");
        using var z=OrderRoom(82013);
        Require(Status(AddForOrder(z.Game,1030,1),20004)!=null,"gold fish dodge");
        using var s=OrderRoom(82017);
        var d=AddForOrder(s.Game,1072,1);
        Require(Status(d,10721101)?.Progress==0,"dino initial");
        Invoke(s.Game,"GrowForestMonster",d,107211,fx);
        Require(Status(d,10721101)?.Progress==1,"dino growth");
        return Task.CompletedTask;
    }

    private static async Task StatusForest18()
    {
        using var f=OrderRoom(82017);
        var g=f.Game;
        var p=f.Player;
        Invoke(g,"InitializeForest");
        Require(g.Room.Buildings[1]==30000 && g.Room.SwordMissions.Count==2,"sword setup");
        p.Hero.NodeId=3;
        g.Room.Buildings[2]=30001;
        await Call(g,"ForestLandingAsync",p);
        Require((int)Invoke(g,"GetEffectiveMoveBonusLocked",p)==3,"mushroom speed");
        await Call(g,"ConsumeMoveBonusAsync",p);
        Require(Status(p,8000101)==null,"mushroom consumed");
        int hp=p.Hero.MaxHp;
        p.Hero.NodeId=4;
        g.Room.Buildings[3]=30002;
        await Call(g,"ForestLandingAsync",p);
        Require(p.Hero.MaxHp==hp+1,"starfruit max hp");
        p.Hero.NodeId=5;
        g.Room.Buildings[4]=30005;
        await Call(g,"ForestLandingAsync",p);
        Require(p.Hero.CounterNum>0 && Status(p,8000501)!=null,"cactus");
        for(int i=5;i<=11;i++)
        {
            g.Room.Buildings[i]=30003;
            await Call(g,"UpdateSwordMissionsAsync",p);
            if(i==7) await Call(g,"ForestRoundAsync");
            if(i<11) Require(Status(p,8000002)==null,"early sword hero");
        }
        Require(Status(p,8000001)!=null && Status(p,8000002)!=null,"sword unlock");
        int attack=p.Hero.Attack;
        await Call(g,"ForestRoundAsync");
        Require(p.Hero.Attack==attack,"double sword guard");
        var m=AddForOrder(g,1072,1);
        m.Hero.Hp=m.Hero.MaxHp=40;
        m.Hero.NodeId=p.Hero.NodeId;
        await Call(g,"EndCurrentTurnLockedAsync");
        Require(m.Hero.Hp==30,"sword area damage");
    }

    private static Task StatusMind18()
    {
        using var f=OrderRoom(83003);
        var g=f.Game;
        var a=AddForOrder(g,1065,1);
        var b=AddForOrder(g,1066,2);
        var fx=new List<HeroAttrEffect>();
        int attack=a.Hero.Attack, def=b.Hero.Defense;
        foreach(int delta in new[]{1,2,4})
        {
            Invoke(g,"TrackLostMind",3,fx);
            Require(a.Hero.Attack==attack+delta && b.Hero.Defense==def+delta,"analysis threshold "+delta);
        }
        var ship=AddForOrder(g,1066,3);
        Require(ship.Hero.Defense==def+4 && (int)Invoke(g,"MonsterSpeed",ship)==2,"summoned ship stats");
        return Task.CompletedTask;
    }

    private static async Task StatusSports18()
    {
        using var f=OrderRoom(83001);
        var g=f.Game;
        g.Room.MapType=12;
        g.Room.RoomTerms.Add(60008);
        g.Room.RoomTerms.Add(60157);
        Invoke(g,"AddTermSpawns");
        var barrel=g.Room.Monsters.Single(x=>x.Hero.HeroId==1059);
        Require(!(bool)Invoke(g,"EligibleForMonsterPhase",barrel) && !barrel.Hero.CanCounter &&
            (int)Invoke(g,"PreviewMonsterDamage",barrel,7)==1,"barrel properties");
        var fx=new List<HeroAttrEffect>();
        int atk=f.Player.Hero.Attack;
        Invoke(g,"ApplyOpeningTermEffectsLocked",fx);
        await Call(g,"ProcessTermRoundAsync",true,fx);
        Require(f.Player.Hero.Attack==atk+2 && Status(f.Player,6015702)!=null,"relay start");
        g.Room.Round=6;
        await Call(g,"ProcessTermRoundAsync",true,fx);
        await Call(g,"ProcessTermRoundAsync",true,fx);
        Require(g.Room.Monsters.Count(x=>x.Hero.HeroId==1059)==2 && f.Player.Hero.Attack==atk+2,"barrel interval/relay");
        barrel.Hero.Hp=0;
        await Call(g,"ResolveTermDefeatAsync",f.Player,barrel,fx);
        int chips=f.Player.Hero.SelectRelics.Count;
        await Call(g,"ResolveTermDefeatAsync",f.Player,barrel,fx);
        Require(chips>0 && f.Player.Hero.SelectRelics.Count==chips,"barrel reward once");
    }

    private static async Task StatusReferee18()
    {
        using var f=OrderRoom(83002);
        var g=f.Game;
        g.Room.MapType=12;
        g.Room.RoomTerms.AddRange(new[]{60151,60152,60106});
        var judge=AddForOrder(g,1061,1);
        var m=AddForOrder(g,1028,2);
        var p=f.Player;
        var fx=new List<HeroAttrEffect>();
        int a=p.Hero.Attack,d=p.Hero.Defense;
        await Call(g,"RefereeSkillsAsync",judge);
        Require(Status(p,6015102)!=null && (p.Hero.Attack<a || p.Hero.Defense<d),"referee penalties");
        await Call(g,"ResolveTermDefeatAsync",p,m,fx);
        Require(p.Hero.Attack==a && p.Hero.Defense==d,"penalty return");
        var boss=AddForOrder(g,3003,3);
        a=boss.Hero.Attack;
        Invoke(g,"AdvanceDragon",boss,4,fx);
        Invoke(g,"AdvanceDragon",boss,2,fx);
        Invoke(g,"AdvanceDragon",boss,5,fx);
        Require(boss.Hero.Attack==a+4 && Status(boss,6010602)==null && Status(boss,6010603)!=null,"dragon transform once");
    }

    private static async Task StatusDestiny18()
    {
        foreach(int mod in new[]{-2,2})
        {
            using var f=F(102);
            var p=f.Player;
            var g=f.Game;
            int id=mod<0?40003:40004;
            var fx=new List<HeroAttrEffect>();
            Get<Dictionary<long,int>>(g,"_destinyNextDmgMod")[p.Id]=mod;
            Invoke(g,"PutHeroStatus",p,id*100+1,id,1,0,fx,buff_source.Types.source.Destiny);
            Require((int)Invoke(g,"ApplyIncomingDamageLocked",p,5,fx,true)==5+mod &&
                Status(p,id*100+1)==null && (int)Invoke(g,"ApplyIncomingDamageLocked",p,5,fx,false)==5,"destiny once");
        }
        await Task.CompletedTask;
    }

    private static async Task StatusGarden18()
    {
        using var f=OrderRoom(82015);
        var g=f.Game;
        var p=f.Player;
        g.Room.SkipStory=false;
        var boss=AddForOrder(g,1049,1);
        boss.Hero.Hp=0;
        await Call(g,"OnMonsterKilledInPveLockedAsync",p,boss);
        var ally=g.Room.Monsters.Single(m=>m.Hero.HeroId==1050);
        Require(!Get<bool>(g,"_bossDefeated") && Cards(p).Contains(21021) && ally.Hero.TeamId==p.Hero.TeamId,"garden release");
        Require(!(bool)Invoke(g,"ValidateSpecialCardTarget",p,new UseEffectCardC2S { CardId=21021,TargetIds={p.Id} }),"encouragement self target");
        await g.HandleUseEffectCardAsync(12,new UseEffectCardC2S { CardId=21021,TargetIds={ally.Id} },p.Id);
        Require(Status(ally,2102101)?.Progress==1 && !Cards(p).Contains(21021),"garden encouragement");
        Require(!Get<bool>(g,"_bossDefeated"),"garden should wait until turn end");
        await Call(g,"EndCurrentTurnLockedAsync");
        Require(Get<bool>(g,"_bossDefeated") && g.Room.State != Room.Types.State.Running,"garden turn end");
        using var quick=OrderRoom(82015);
        quick.Game.Room.SkipStory=true;
        var phoenix=AddForOrder(quick.Game,1053,1);
        phoenix.Hero.Hp=0;
        await Call(quick.Game,"OnMonsterKilledInPveLockedAsync",quick.Player,phoenix);
        Require(Get<bool>(quick.Game,"_bossDefeated") && quick.Game.Room.Monsters.All(x=>x.Hero.HeroId!=1050),"skip story");
    }

    private static async Task StatusBomb18()
    {
        using var f=F(102);
        var g=f.Game;
        g.Room.MapType=1;
        var b=Add(f,103,2);
        var c=Add(f,104,3);
        var fx=new List<HeroAttrEffect>();
        await PlayChipCard(f,20021,f.Player);
        Require(b.Hero.Bombs.Single().CardId==20021,"next seat");
        Invoke(g,"ResolveBomb",b,2,fx);
        Require(b.Hero.Bombs.Count==0 && c.Hero.Bombs.Count==1 && fx.Count(e=>e.Bomb!=null)==2,"roll two passes to next seat");
        Invoke(g,"ResolveBomb",c,1,fx);
        Require(c.Hero.Hp==0 && c.Hero.Bombs.Count==0,"bomb explosion");
    }

    private static async Task StatusDango18()
    {
        using var f=OrderRoom(81005);
        var g=f.Game;
        g.Room.MapType=1;
        var p=f.Player;
        var fx=new List<HeroAttrEffect>();
        p.Hero.NodeId=2;
        int attack=p.Hero.Attack;
        await Call(g,"PlaceLandTrapLockedAsync",2,2001,p.Id);
        foreach(int id in new[]{2010,2010,2010,2010,2011})
        {
            await Call(g,"PlaceLandTrapLockedAsync",2,id,p.Id);
            await Call(g,"CollectDangoAsync",p,fx);
        }
        Require(g.Room.LandBuffs[2].Buffs.Count==1 && p.Hero.Attack==attack+3 && Status(p,201102)!=null,"dango cap and trap");
        Invoke(g,"ConsumeDangoAttack",p,fx);
        await Call(g,"ConsumeMoveBonusAsync",p);
        Require(p.Hero.Attack==attack && Status(p,201002)==null && Status(p,201102)==null,"dango expiry");
        await Call(g,"RefreshDangoAsync");
        Require(g.Room.LandBuffs.Values.Sum(b=>b.Buffs.Values.Count(x=>x.BuffId is >=200701 and <=201101))==15,"festival drop");
    }
}
