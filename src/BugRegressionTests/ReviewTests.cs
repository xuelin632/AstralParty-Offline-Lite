using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name,Func<Task> Run)> FollowupCases()
    {
        yield return ("Garden table and held card types", ReviewTable);
        yield return ("Garden warmth survives two endings", WarmEndings);
        yield return ("Garden warmth lethal clears without purifying", WarmDeath);
        yield return ("Garden ash accumulates across actions then purifies", WarmCycle);
        yield return ("Garden full cake via requested heal amount", FullCake);
        yield return ("Garden capped Cangli drink", FullDrink);
        yield return ("Garden capped fan after three stacks spent", FullFan);
        yield return ("Garden capped stew", FullStew);
        yield return ("Garden capped heal with no actual HP gain", () => HealGate(0));
        yield return ("Garden plain HP sync and damage", () => HealGate(1));
        yield return ("Garden capacity and revive are not heals", () => HealGate(2));
        yield return ("Garden no plume without peacock", () => HealGate(3));
        yield return ("Garden non PvE control", () => HealGate(4));
        yield return ("Garden ash server request rejected", () => AshGuard(0));
        yield return ("Garden ash direct resolution rejected", () => AshGuard(1));
        yield return ("Garden ash counter payload ignored", () => AshGuard(2));
        yield return ("Garden ash cannot disguise as active skill", () => AshGuard(3));
        yield return ("Garden ash does not block a legal card", () => AshGuard(4));
        foreach (var pair in new[] { (20005,20005),(20032,20032),(20005,20032),(20032,20005) })
        {
            foreach(int speed in new[]{0,5,-4})
                yield return ($"Fixed final {pair.Item1}+{pair.Item2} speed={speed}", () => FixedPair(pair.Item1,pair.Item2,speed));
        }
        foreach(int id in new[]{20005,20032})
        {
            yield return ("Fixed bot exact point "+id, () => FixedBot(id));
            yield return ("Fixed Luka immediate consumption "+id, () => LukaOverride(id,false));
            yield return ("Fixed Luka bot immediate consumption "+id, () => LukaOverride(id,true));
            yield return ("Fixed Luka and subsequent dash "+id, () => LukaDash(id));
        }
        yield return ("Fixed stale point ignored", StalePoint);
        yield return ("Fixed separate player choices", SeparateChoices);
        yield return ("Fixed three plays 6 2 5 with skates", ThreePlays);
        yield return ("Fixed late duplicate after movement", LateDuplicate);
    }

    private static Fixture GardenScene(int hero=102)
    {
        var f=F(hero);
        f.Game.Room.MapId=82015;
        f.Game.Room.Difficulty=3;
        Set(f.Game,"_pveProgressLimit",30);
        Get<CancellationTokenSource>(f.Game,"_roomCts").Cancel();
        return f;
    }
    private static Task ReviewTable()
    {
        var b=_configs.Buff.InfoDict[10490101];
        Require(b.KeepRound==0 && !b.IsTriggerClear && b.IsDeathClear,"verify the current warmth table");
        Require(_configs.Card.InfoDict[21022].CardType.ToString()=="Curse","incorrect ash type");
        return Task.CompletedTask;
    }
    private static async Task WarmEndings()
    {
        using var f=GardenScene();var g=f.Game;var p=f.Player;
        Seed(f,10490101,3);Card(f,p,21022);
        long uid=Status(p,10490101).UniqueId;
        for(int i=1;i<=2;i++)
        {
            Set(g,"_currentTurnIndex",0);
            await Call(g,"EndCurrentTurnLockedAsync");
            Console.WriteLine($"OBS end={i} hp={p.Hero.Hp} warmth={Buff(p,10490101)} ash={p.Hero.Cards[0].PurifyNum}");
            Require(p.Hero.Hp==10-2*i && Buff(p,10490101)==3 && Status(p,10490101).UniqueId==uid &&
                p.Hero.Cards[0].PurifyNum==0,"warmth cleared, damage stacked, or false purification");
            g.Room.Round++;
        }
    }
    private static async Task WarmDeath()
    {
        using var f=GardenScene();var g=f.Game;var p=f.Player;
        Seed(f,10490101,5);Card(f,p,21022);
        p.Hero.Hp=2;p.Hero.Gold=19;
        await Call(g,"EndCurrentTurnLockedAsync");
        Require(p.Hero.Hp==0 && !B(p).Contains(10490101) && p.Hero.Cards[0].PurifyNum==0 &&
            Get<Dictionary<long,int>>(g,"_playerDeaths")[1]==1,"lethal tick");
        using var other=GardenScene();
        Seed(other,10490101,4);Card(other,other.Player,21022);
        Invoke(other.Game,"DealEventDamageLocked",other.Player,20,new List<HeroAttrEffect>());
        Require(other.Player.Hero.Hp==0 && !B(other.Player).Contains(10490101) &&
                other.Player.Hero.Cards[0].PurifyNum==0,"non-warmth death must clear without purifying");
    }
    private static async Task WarmCycle()
    {
        using var f=GardenScene();var g=f.Game;var p=f.Player;
        p.Hero.SelectRelics[50069]=true;Card(f,p,21022);var c=p.Hero.Cards[0];
        var uid=c.UniqueId;
        await Begin(f);
        Invoke(g,"OnRelicBattleStrikeResolvedLocked",p,f.First,1,false,false,new List<HeroAttrEffect>(),new List<Player>());
        Require(Buff(p,10490101)==3,"one ash and one fan hit");
        await Call(g,"EndCurrentTurnLockedAsync");
        Set(g,"_currentTurnIndex",0);g.Room.Round++;
        await Begin(f);
        Require(Buff(p,10490101)==4 && c.PurifyNum==0 && p.Hero.Hp==8,"saved stacks for fan");
        int atk=p.Hero.Attack;
        var fx=new List<HeroAttrEffect>();
        Invoke(g,"ComputeRelicBattleStartBonusesLocked",f.First,p,false,fx);
        Require(c.PurifyNum==3 && Buff(p,10490101)==1,"fan spend");
        Invoke(g,"OnHealingLocked",fx,0L);
        Require(c.CardId==21020 && c.PurifyNum==0 && c.UniqueId==uid && Buff(p,10490101)==0 &&
            p.Hero.Hp==10 && p.Hero.Attack==atk+1 && p.Hero.CounterNum==1,"heal spends fourth layer");
        await Call(g,"EndCurrentTurnLockedAsync");
        Require(p.Hero.Hp==10,"no tick after last layer");
        Invoke(g,"ExpireRoundChips",new List<HeroAttrEffect>());
        Require(p.Hero.Attack==atk,"temp bonus expiry");
    }
    private static async Task FullCake()
    {
        using var f=GardenScene();
        Seed(f,10490101,2);
        await PlayChipCard(f,20002,f.Player);
        Require(Buff(f.Player,10490101)==1 && f.Player.Hero.Hp==10 && f.Player.Hero.Attack==3,"ordinary full cake heal");
    }
    private static async Task FullDrink()
    {
        using var f=GardenScene(130);var g=f.Game;var p=f.Player;
        Seed(f,10490101,2);Card(f,p,21022);
        await Call(g,"PlaceLandTrapLockedAsync",2,13012,p.Id);
        await Call(g,"ResolveCangliDrinksOnNodeLockedAsync",p,2);
        var hp=f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x=>x.EffectDatas).First(e=>e.Hp!=null).Hp;
        Console.WriteLine($"OBS drink requested={hp.ChangeHp} actual={hp.RealChangeHp} warmth={Buff(p,10490101)}");
        Require(hp.ChangeHp==2 && hp.RealChangeHp is 0 or 2 && p.Hero.Hp==10 &&
            Buff(p,10490101)==1 && p.Hero.Cards[0].PurifyNum==1 && p.Hero.Attack==6,"capped drink");
    }
    private static Task FullFan()
    {
        using var f=GardenScene();var p=f.Player;
        Seed(f,10490101,4);Card(f,p,21022);p.Hero.SelectRelics[50069]=true;
        var fx=new List<HeroAttrEffect>();
        Invoke(f.Game,"ComputeRelicBattleStartBonusesLocked",f.First,p,false,fx);
        Invoke(f.Game,"OnHealingLocked",fx,0L);
        Require(p.Hero.Hp==10 && p.Hero.Attack==3 && p.Hero.CounterNum==1 &&
                Buff(p,10490101)==0 && Cards(p).Single()==21020,"full fan should spend 3 then 1");
        return Task.CompletedTask;
    }
    private static Task FullStew()
    {
        using var f=GardenScene();
        Seed(f,10490101,2);f.Player.Hero.SelectRelics[50034]=true;
        var fx=new List<HeroAttrEffect>();
        Invoke(f.Game,"OnRelicTurnStartLocked",f.Player,fx);
        Invoke(f.Game,"OnHealingLocked",fx,0L);
        Require(f.Player.Hero.Hp==10 && Buff(f.Player,10490101)==1,"full stew heal");
        return Task.CompletedTask;
    }
    private static Task HealGate(int test)
    {
        using var f=GardenScene();var p=f.Player;
        var bird=AuditMonster(f,82015,1046);
        Seed(f,10490101,3);Seed(f,10460101,1);Card(f,p,21022);
        if (test==3)bird.Hero.Hp=0;
        if (test==4)f.Game.Room.MapType=1;
        void Feed(int before,int after,int requested,int actual,long cause=0,bool star=false)
        {
            var fx=new List<HeroAttrEffect>();
            if(star)fx.Add(new HeroAttrEffect{PlayerId=p.Id,Lv=new()});
            fx.Add(new HeroAttrEffect{PlayerId=p.Id,Hp=new HeroHpChangeS2C{
                PlayerId=p.Id,ChangeHp=requested,RealChangeHp=actual,OriHp=before,CurrHp=after,RealHp=after,MaxHp=10}});
            Invoke(f.Game,"OnHealingLocked",fx,cause);
        }
        if(test==1){Feed(10,10,0,0);Feed(10,9,-1,-1);Feed(8,8,1,0);}
        else if(test==2){Feed(7,10,3,3,50009);Feed(7,10,3,3,0,true);Feed(0,10,10,10);}
        else Feed(10,10,3,0);
        bool paid=test==0 || test==3;
        Require(Buff(p,10490101)==(paid?2:3) && Buff(p,10460101)==(test==0?2:1) &&
            p.Hero.Attack==(paid?3:2) && p.Hero.Cards[0].PurifyNum==(paid?1:0),"healing filter "+test);
        return Task.CompletedTask;
    }
    private static async Task AshGuard(int entry)
    {
        using var f=GardenScene(104);var g=f.Game;var p=f.Player;
        Card(f,p,21022);var ash=p.Hero.Cards[0];ash.PurifyNum=2;
        var req=new UseEffectCardC2S{CardId=21022};
        int max=p.Hero.UseCardMaxNum;
        if(entry==0)await g.HandleUseEffectCardAsync(55,req,p.Id);
        if(entry==1)await Call(g,"ResolveEffectCardLockedAsync",p,req,false,false);
        if(entry==2)await Call(g,"ResolveCardInstanceAsync",p,req,true,false,null,null);
        if(entry==3){req.UseSkill=true;req.SkillId=(int)Invoke(g,"GetPlayerActiveSkillId",p);await g.HandleUseEffectCardAsync(55,req,p.Id);}
        if(entry==4){p.Hero.Hp=6;await PlayChipCard(f,20002,p);}
        Require(p.Hero.Cards.Count==1 && p.Hero.Cards[0].UniqueId==ash.UniqueId && ash.CardId==21022 && ash.PurifyNum==2,"ash removed");
        int n=Get<Dictionary<long,int>>(g,"_turnCardUsedCount").GetValueOrDefault(p.Id);
        int k=Get<Dictionary<long,int>>(g,"_komachiEffectCardCount").GetValueOrDefault(p.Id);
        Console.WriteLine($"OBS ash entry={entry} used={n} copies={k} skill={p.Hero.UseSkillNum}");
        Require(n==(entry==4?1:0) && k==n && p.Hero.UseSkillNum==0 && p.Hero.UseCardMaxNum==max,"triggered action");
        if(entry==0||entry==3)Require(f.Sink.Frames.Any(x=>x.UpSn==55&&x.Error!=0),"missing rejection");
        if(entry==4)Require(p.Hero.Hp==8,"legal card blocked");
    }

    private static async Task<long> SelectPoint(Fixture f,int id,int face,long stale=0)
    {
        var p=f.Player;var g=f.Game;
        await PlayChipCard(f,id,p);
        Require(PendingCommand(g)==CmdIds.ThrowDiceResultC2S,"missing selection");
        long sn=Get<long>(Get<object>(g,"_pending"),"Sn");
        if(stale>0)
        {
            int prev=Get<Dictionary<long,int>>(g,"_turnFixedDice")[p.Id];
            await g.HandleThrowDiceResultAsync(62,new ThrowDiceResultC2S{Point=1,Info=new ActionInfo{Sn=stale}},p.Id);
            Require(PendingCommand(g)==CmdIds.ThrowDiceResultC2S &&
                Get<Dictionary<long,int>>(g,"_turnFixedDice")[p.Id]==prev,"old reply consumed newer prompt");
        }
        await g.HandleThrowDiceResultAsync(63,new ThrowDiceResultC2S{Point=face,Info=new ActionInfo{Sn=sn}},p.Id);
        Require(Get<Dictionary<long,int>>(g,"_turnFixedDice")[p.Id]==face,"selection did not replace");
        return sn;
    }
    private static async Task FixedPair(int first,int last,int speed)
    {
        using var f=GardenScene();var p=f.Player;var g=f.Game;
        p.Hero.UseCardMaxNum=4;p.Hero.SkillCds[10202]=4;
        g.Room.Monsters.Clear();Get<Dictionary<long,int>>(g,"_turnMoveBonus")[p.Id]=speed;
        int extra=(first==20032?1:0)+(last==20032?1:0);
        await SelectPoint(f,first,6);
        await SelectPoint(f,last,2);
        Require(p.Hero.UseCardMaxNum==4+extra && p.Hero.SkillCds[10202]==4-extra &&
             Get<Dictionary<long,int>>(g,"_turnCardUsedCount")[p.Id]==2,"guidance per-card effects");
        await g.HandleThrowDiceAsync(64,new ThrowDiceC2S(),p.Id);
        await ConfirmSingleExitMoveAsync(f);
        var roll=f.Sink.Frames.Select(x=>x.Message).OfType<ThrowDiceS2C>().Single();
        Console.WriteLine($"OBS {first}(6) {last}(2) speed={speed} move={roll.MovePoint} CD={p.Hero.SkillCds[10202]} limit={p.Hero.UseCardMaxNum}");
        Require(roll.MovePoint==2 && roll.Vals.SequenceEqual(new[]{2}) && roll.IsControlMovePoint &&
            p.Hero.NodeId==3 && !Get<Dictionary<long,int>>(g,"_turnFixedDice").ContainsKey(p.Id),"unexpected final movement");
    }

    private static async Task FixedBot(int id)
    {
        using var f=GardenScene();var p=f.Player;var g=f.Game;
        p.IsBot=true;p.Hero.SelectRelics[50006]=true;
        Card(f,p,id);
        await Call(g,"ResolveEffectCardLockedAsync",p,new UseEffectCardC2S{CardId=id,TargetIds={p.Id}},false,false);
        var dice=Get<Dictionary<long,int>>(g,"_turnFixedDice");
        Require(dice.ContainsKey(p.Id) && PendingCommand(g)!=CmdIds.ThrowDiceResultC2S,"bot waiting for human prompt");
        int face=dice[p.Id];
        await Call(g,"ExecuteBotTurnAsync",p.Id);
        Require(face>=1 && face<=6 && p.Hero.MovePoint==face,"bot speed changed fixed result");
    }

    private static async Task LukaOverride(int id,bool bot)
    {
        using var f=GardenScene(119);var g=f.Game;var p=f.Player;
        await Call(g,"ResolveActiveSkillLockedAsync",p,new UseEffectCardC2S{SkillId=11902,UseSkill=true},0L);
        await SelectPoint(f,id,3);
        p.IsBot=bot;
        Get<Dictionary<long,bool>>(g,"_turnDoubleDice")[p.Id]=true;
        if(bot)await Call(g,"ExecuteBotTurnAsync",p.Id);
        else await g.HandleThrowDiceAsync(64,new ThrowDiceC2S(),p.Id);
        Require(!Get<HashSet<long>>(g,"_lukaDice").Contains(p.Id) && p.Hero.MovePoint==3 &&
            Get<HashSet<long>>(g,"_turnUnstoppable").Contains(p.Id) &&
            Get<Dictionary<long,bool>>(g,"_turnDoubleDice").GetValueOrDefault(p.Id),"stale skill roll or unrelated buff consumed");
    }

    private static async Task LukaDash(int id)
    {
        using var f=GardenScene(119);var g=f.Game;var p=f.Player;
        g.Room.Monsters.Clear();
        await Call(g,"ResolveActiveSkillLockedAsync",p,new UseEffectCardC2S{SkillId=11903,UseSkill=true},0L);
        await SelectPoint(f,id,3);
        await g.HandleThrowDiceAsync(64,new ThrowDiceC2S(),p.Id);
        await ConfirmSingleExitMoveAsync(f);
        Require(p.Hero.NodeId==4,"did not reach target");
        Get<BoardMap>(g,"_board").GetNode(4).LandType=(int)LandType.MoveAgain;
        await Call(g,"ResolveLandingNodeLockedAsync",p);
        Require(PendingCommand(g)==CmdIds.MoveAgainC2S,"no dash");
        Get<Dictionary<long,int>>(g,"_turnMoveBonus")[p.Id]=2;
        await g.HandleMoveAgainAsync(65,new MoveAgainC2S{DevPoint=4},p.Id);
        var dash=f.Sink.Frames.Select(x=>x.Message).OfType<MoveAgainS2C>().Single();
        Require(dash.MovePoint==6 && p.Hero.MovePoint==6,"dash must use its own roll and speed");
    }
    private static async Task StalePoint()
    {
        using var f=GardenScene();var p=f.Player;var g=f.Game;
        long old=await SelectPoint(f,20005,5);
        await SelectPoint(f,20032,3,old);
        await g.HandleThrowDiceResultAsync(66,new ThrowDiceResultC2S{Point=1,Info=new ActionInfo{Sn=old}},1);
        Require(Get<Dictionary<long,int>>(g,"_turnFixedDice")[1]==3,"stale reply overwrote the last point");
    }
    private static async Task SeparateChoices()
    {
        using var f=GardenScene();
        var ally=Add(f,121,4);
        var chosen=Get<Dictionary<long,int>>(f.Game,"_turnFixedDice");
        chosen[ally.Id]=6;
        await SelectPoint(f,20032,5);await SelectPoint(f,20005,1);
        Require(chosen[ally.Id]==6 && chosen[1]==1,"fixed point altered another seat");
    }
    private static async Task ThreePlays()
    {
        using var f=GardenScene();var p=f.Player;var g=f.Game;
        g.Room.Monsters.Clear();
        p.Hero.UseCardMaxNum=4;p.Hero.SkillCds[10202]=4;
        p.Hero.SelectRelics[50006]=true;
        Get<HashSet<long>>(g,"_nextBlockMove").Add(p.Id);
        await SelectPoint(f,20032,6);
        await SelectPoint(f,20005,2);
        await SelectPoint(f,20032,5);
        await g.HandleThrowDiceAsync(70,new ThrowDiceC2S { DevPoint=1 },p.Id);
        await ConfirmSingleExitMoveAsync(f);
        var roll=f.Sink.Frames.Select(x=>x.Message).OfType<ThrowDiceS2C>().Single();
        Console.WriteLine($"OBS points=6,2,5 skates=4 block=2 move={roll.MovePoint} CD={p.Hero.SkillCds[10202]} limit={p.Hero.UseCardMaxNum}");
        Require(roll.MovePoint==5 && roll.IsControlMovePoint && roll.Vals.SequenceEqual(new[]{5}) &&
            p.Hero.NodeId==6 && p.Hero.SkillCds[10202]==2 && p.Hero.UseCardMaxNum==6 &&
            Get<Dictionary<long,int>>(g,"_turnCardUsedCount")[p.Id]==3,"last choice with boosts");
    }
    private static async Task LateDuplicate()
    {
        using var f=GardenScene();var p=f.Player;var g=f.Game;
        g.Room.Monsters.Clear();
        long sn=await SelectPoint(f,20005,4);
        await g.HandleThrowDiceAsync(71,new ThrowDiceC2S(),p.Id);
        await g.HandleThrowDiceResultAsync(72,new ThrowDiceResultC2S{Point=6,Info=new ActionInfo{Sn=sn}},p.Id);
        Require(!Get<Dictionary<long,int>>(g,"_turnFixedDice").ContainsKey(p.Id) && p.Hero.MovePoint==4,"late reply restored consumed point");
    }
}
