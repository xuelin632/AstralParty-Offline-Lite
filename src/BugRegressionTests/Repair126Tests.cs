using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Repair126Cases()
    {
        yield return ("Repair126 mutator transfer, shop and income", Gold126);
        yield return ("Repair126 pirate events, spawn, speech", Pirates126);
        yield return ("Repair126 defense, bonuses and shield consumption", Guard126);
        yield return ("Repair126 red penalty and referee reward", Red126);
        yield return ("Repair126 dragon transformation and companion", Scale126);
        yield return ("Repair126 mutator battle cards and dodge", Cost126);
        yield return ("Repair126 wizard objective consumes two distinct deaths", Wizard126);
        yield return ("Repair126 analysis shared stacks and summoned stats", Analysis126);
        yield return ("Repair126 referee debuff and round seven progress", Mind126);
        yield return ("Repair126 effect copies, charge and end of turn", PlayedCopies126);
        yield return ("Repair126 assignment temporary card cleanup", Assignment126);
        yield return ("Repair126 temporary copies and costs", TempCopies126);
        yield return ("Repair126 election speed, tea and referee", MonsterTerms126);
        yield return ("Repair126 active skill and gourd pickup", Gourds126);
        yield return ("Repair126 theme and actual payout choices", Rewards126);
        yield return ("Repair126 expressions and short chat", Chat126);
        foreach (int id in _configs.Mutator.Infos.Select(x=>x.Id).Distinct())
        {
            yield return ($"Repair126 term {id} opening and round smoke", async () =>
            {
                using var f = new Fixture(40);
                var g=f.Game;
                g.Room.MapId = id switch { >=60201 => 82012, >=60111 => 83003, >=60106 => 83002, >=60101 => 83001, _ => 82007 };
                g.Room.RoomTerms.Add(id);
                var fx = new List<HeroAttrEffect>();
                Invoke(g, "InitTermStartRoundTrackingLocked");
                Invoke(g, "ApplyOpeningTermEffectsLocked", fx);
                Invoke(g, "AddTermSpawns");
                await Call(g, "ProcessTermRoundAsync", true, fx);
                await Call(g, "ProcessTermRoundAsync", true, fx);
                Require(g.Room.Players.All(p=>p.Hero.Hp<=p.Hero.MaxHp), "invalid opening hp");
            });
        }
    }

    private static async Task Gold126()
    {
        using var f=new Fixture();
        var g=f.Game;
        var r=g.Room;
        var h=f.Player.Hero;
        var fx=new List<HeroAttrEffect>();
        r.RoomTerms.AddRange(new[]{60012,60154,60156,60253});
        h.Gold=13;
        r.GameProgress=1;
        Invoke(g,"ApplyOpeningTermEffectsLocked",fx);
        Invoke(g,"ApplyOpeningTermEffectsLocked",fx);
        Require(r.GameProgress==1,"robbery skipped initial wave");
        await Call(g,"FlushRobberyProgressAsync");
        await Call(g,"FlushRobberyProgressAsync");
        Require(h.Gold==19 && r.GameProgress==2 && (bool)Invoke(g,"IsTerm60012ShopPriceFrozen"),"opening bonus");
        Invoke(g,"OnTerm60156TurnEndLocked",f.Player,fx);
        Require(h.Gold==20,"income was not floored");
        Invoke(g,"OnTerm60253LeaveShopLocked",f.Player,true,fx);
        Require(h.Gold==20,"charged after shopping");
        Invoke(g,"OnTerm60253LeaveShopLocked",f.Player,false,fx);
        Require(h.Gold==18,"missing shop fee");
        h.Gold=1;
        Invoke(g,"OnTerm60253LeaveShopLocked",f.Player,false,fx);
        Require(h.Gold==0,"negative gold");
        for(int n=0;n<150 && h.Gold==0;n++) Invoke(g,"OnTerm60154TransferLocked",f.Player,fx);
        Require(h.Gold==8,"transfer payout");
    }

    private static async Task Pirates126()
    {
        using var f=OrderRoom(82007);
        var g=f.Game;
        var r=g.Room;
        r.RoomTerms.AddRange(new[]{60001,60002,60003});
        Invoke(g,"AddTermSpawns");
        Require(r.MapEventIds.Contains(32111) && r.MapEventIds.Contains(32112),"pirate events");
        var fx=new List<HeroAttrEffect>();
        var h=f.Player.Hero;
        int initial=h.Hp;
        h.Gold=0;
        await Call(g,"RecordRoomSpeechAsync",f.Player.Id);
        await Call(g,"ResolveTerm60001RoundEndLockedAsync",fx);
        Require(h.Hp==initial,"penalized speaker");
        await Call(g,"ResolveTerm60001RoundEndLockedAsync",fx);
        Require(h.Hp==initial-1,"speech carried over");
        await Call(g,"OnTerm60003BadLandLandedLockedAsync");
        Require((bool)Invoke(g,"IsTerm60003RecoveryConverted") && r.Monsters.Single().Hero.HeroId==1056,"converted land");
        var target=AddForOrder(g,1001,2);
        var boss=AddForOrder(g,1004,3);
        for(int i=0;i<180;i++) await Call(g,"ResolveTermDefeatAsync",f.Player,boss,fx);
        Require(r.Monsters.Count==3,"boss triggered mechanical return");
        for(int i=0;i<180 && r.Monsters.Count==3;i++) await Call(g,"ResolveTermDefeatAsync",f.Player,target,fx);
        Require(r.Monsters.Last().Hero.HeroId==1056 && r.Monsters.Last().Hero.NodeId==target.Hero.NodeId,"mechanical return");
    }

    private static async Task Guard126()
    {
        using var f=OrderRoom(82012);
        var g=f.Game;
        var r=g.Room;
        var fx=new List<HeroAttrEffect>();
        var baseBoss=(Player)Invoke(g,"CreateMonsterActor",1019,2);
        r.RoomTerms.AddRange(new[]{60005,60015,60201});
        var boss=AddForOrder(g,1019,1);
        Require(boss.Hero.MaxHp==(int)Math.Round(baseBoss.Hero.MaxHp*0.8) &&
            boss.Hero.Attack==baseBoss.Hero.Attack+1 && boss.Hero.Defense==baseBoss.Hero.Defense+1,"elite spawn stats");
        var guard=AddForOrder(g,1021,2);
        guard.Hero.Hp-=4;
        Invoke(g,"OnTerm60015BossCastSkillLocked",fx);
        Require(guard.Hero.Hp==guard.Hero.MaxHp-1,"boss group heal");
        await Call(g,"ProcessTermRoundAsync",true,fx);
        Require(Status(guard,6020102)!=null,"guard meal shield missing");
        int first=(int)Invoke(g,"ApplyDirectDamageModsLocked",guard,4,fx);
        int second=(int)Invoke(g,"ApplyDirectDamageModsLocked",guard,4,fx);
        Require(second-first==3 && Status(guard,6020102)==null,"meal shield not one-shot");
    }

    private static async Task Red126()
    {
        using var f=OrderRoom(83003);
        var g=f.Game;
        var r=g.Room;
        r.RoomTerms.AddRange(new[]{60152,60113});
        var amy=AddForOrder(g,1061,1);
        var target=AddForOrder(g,1062,2);
        var h=f.Player.Hero;
        h.Attack=4;
        h.Defense=0;
        int atk=target.Hero.Attack;
        await Call(g,"RefereeSkillsAsync",amy);
        Require(h.Attack==2 && target.Hero.Attack==atk+2 && Status(f.Player,6015202)!=null,"red penalty");
        target.Hero.Hp=0;
        await Call(g,"OnMonsterKilledInPveLockedAsync",f.Player,target);
        Require(h.Attack==4 && Status(f.Player,6015202)==null,"missing refund");
        var ally=Actor(2,103,2,false);
        r.Players.Add(ally);
        amy.Hero.Hp=0;
        for(int i=0;i<2;i++) await Call(g,"OnMonsterKilledInPveLockedAsync",f.Player,amy);
        Require(ally.Hero.Cards.Count(c=>c.CardId==21024)==1 && Get<bool>(g,"_term60113RewardPending"),"referee reward");
        Require(await (Task<bool>)Invoke(g,"TryOfferTerm60113RewardAsync") &&
            !await (Task<bool>)Invoke(g,"TryOfferTerm60113RewardAsync"),"referee relic reward count");
    }

    private static async Task Scale126()
    {
        using var f=OrderRoom(83002);
        var g=f.Game;
        var r=g.Room;
        r.RoomTerms.AddRange(new[]{60106,60108});
        var dragon=AddForOrder(g,3003,1);
        var koi=AddForOrder(g,3006,2);
        var fx=new List<HeroAttrEffect>();
        int initial=dragon.Hero.Attack;
        f.Player.Hero.Cards.Clear();
        await Call(g,"TryCastMonsterActiveSkillLockedAsync",dragon);
        Require(Status(dragon,6010602)?.Progress==1,"nearby companion did not add a stack");
        koi.Hero.Hp=0;
        await Call(g,"OnMonsterKilledInPveLockedAsync",f.Player,koi);
        Require(Status(dragon,6010602)==null,"companion death failed to reset");
        Invoke(g,"AdvanceDragon",dragon,5,fx);
        Invoke(g,"AdvanceDragon",dragon,5,fx);
        Require(Status(dragon,6010603)!=null && dragon.Hero.Attack==initial+4,"transformation repeated");
    }

    private static Task Cost126()
    {
        using var f=new Fixture();
        var g=f.Game;
        var h=f.Player.Hero;
        var fx=new List<HeroAttrEffect>();
        g.Room.RoomTerms.AddRange(new[]{60004,60010,60014});
        h.Cards.Clear();
        var battle=(CardInfo)Invoke(g,"CreateCardInfo",10001);
        var other=(CardInfo)Invoke(g,"CreateCardInfo",21003);
        h.Cards.Add(battle);
        h.Cards.Add(other);
        other.BattleCost=battle.BattleCost=12;
        Invoke(g,"OnTerm60004TurnStartLocked",f.Player,fx);
        Require(battle.BattleCost is >=0 and <=4 && other.BattleCost==12,"random battle price");
        Invoke(g,"OnTerm60010DodgeSucceededLocked",f.Player,fx);
        Require(f.Player.Hero.CounterNum==1 && Status(f.Player,10008)==null,"dodge reward");
        Require(!(bool)Invoke(g,"ShouldPlaceTerm60014Trap",8) && (bool)Invoke(g,"ShouldPlaceTerm60014Trap",9),"trap threshold");
        return Task.CompletedTask;
    }

    private static async Task Wizard126()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        var r = g.Room;
        r.Difficulty = 4;
        r.Players.Add(Actor(2,103,2,false));
        r.RoomTerms.Add(60202);
        Invoke(g,"ApplyOpeningTermEffectsLocked",new List<HeroAttrEffect>());
        var mission=r.MapMissions.Single(x=>x.MissionId==321300);
        var backlog=Get<Queue<int>>(g,"_pendingMissionIds");
        backlog.Enqueue(320390);
        for(int n=1;n<=2;n++)
        {
            var wizard=AddForOrder(g,1022,n);
            wizard.Hero.Hp=0;
            for(int repeat=0;repeat<2;repeat++)
                await Call(g,"OnMonsterKilledInPveLockedAsync",f.Player,wizard);
            Require(mission.Targets.Single().TargetNum==2-n,"wizard progress after "+n);
            Require(r.Players.All(p=>p.Hero.SelectRelics.GetValueOrDefault(50050)==(n==2)),"wizard reward timing");
        }
        Require(mission.MissionState==MapMission.Types.State.Complete && backlog.Count==1,"mission stole a slot");
        Require(f.Sink.Pushes.OfType<SelectRelicS2C>().Count(x=>x.RelicId==50050)==r.Players.Count,"staff duplicated");
    }

    private static async Task Analysis126()
    {
        using var f = OrderRoom(83003);
        var g = f.Game;
        var r = g.Room;
        r.RoomTerms.Add(60114);
        var boss=AddForOrder(g,1065,1);
        var fx=new List<HeroAttrEffect>();
        int baseAtk=boss.Hero.Attack, baseHp=boss.Hero.MaxHp;
        var plain=(Player)Invoke(g,"CreateMonsterActor",1066,2);
        Invoke(g,"TrackLostMind",2,fx);
        Invoke(g,"OnTerm60114BossCastSkillLocked",boss,fx);
        Require(Status(boss,10651101)?.Progress==3 && boss.Hero.Attack==baseAtk+1,"cast did not combine with mind losses");
        Invoke(g,"TrackLostMind",6,fx);
        r.Round=3;
        await Call(g,"StartMapMonsterAsync",boss);
        var ship=r.Monsters.Single(x=>x.Hero.HeroId==1066);
        Require(ship.Hero.MaxHp==plain.Hero.MaxHp+18 && ship.Hero.Attack==plain.Hero.Attack+4 && ship.Hero.Defense==plain.Hero.Defense+4,"airship gained analysis twice");
        Invoke(g,"TrackLostMind",3,fx);
        Require(Status(boss,6011402)!=null && boss.Hero.MaxHp==baseHp+50,"mind loss missed apex");
        Invoke(g,"OnTerm60114BossCastSkillLocked",boss,fx);
        Require(boss.Hero.MaxHp==baseHp+50 && Status(boss,10651101)?.Progress==13,"apex repeated");
    }

    private static async Task Mind126()
    {
        using var f=OrderRoom(83003);
        var g=f.Game;
        var r=g.Room;
        r.Round=7;
        r.GameProgress=6;
        r.RoomTerms.Add(60111);
        Get<Dictionary<long,int>>(g,"_actorMindStacks")[f.Player.Id]=5;
        Require(await (Task<bool>)Invoke(g,"TryProcessTerm60111BeforeMonsterTurnLockedAsync"),"did not skip");
        Require(!await (Task<bool>)Invoke(g,"TryProcessTerm60111BeforeMonsterTurnLockedAsync") &&
            r.GameProgress==5 && f.Sink.Pushes.OfType<GameProgressChangeS2C>().Single().Progress==5,"skip sync");
        r.RoomTerms.Clear();
        r.RoomTerms.AddRange(new[]{60113,60151,60011});
        var amy=AddForOrder(g,1061,1);
        await Call(g,"RefereeSkillsAsync",amy);
        Require(Status(f.Player,6015102)!=null && (int)Invoke(g,"Mind",f.Player)==4,"yellow card");
        Require(Get<Dictionary<int,int>>(g,"_refereeNextRound")[60151]==9,"yellow card cooldown");
    }

    private static async Task PlayedCopies126()
    {
        using var f = new Fixture();
        var g = f.Game;
        var h = f.Player.Hero;
        var fx = new List<HeroAttrEffect>();
        h.Cards.Clear();
        await GiveChips(f, 50029);
        var source = (CardInfo)Invoke(g, "CreateCardInfo", 21003);
        source.IsTemp = true;
        g.Room.RoomTerms.AddRange(new[]{60007,60155});
        int a=h.Attack, hp=h.Hp;
        for(int i=0;i<2;i++)
        {
            Invoke(g,"OnTerm60007EffectCardUsedLocked",f.Player,fx);
            Invoke(g,"OnTerm60155EffectCardUsedLocked",f.Player,21003,1,fx,source);
        }
        Require(h.Cards.Count==1 && h.Cards.Single().IsTemp,"single temporary copy");
        Require(h.Attack==a+2 && h.Hp==hp-2, "rain trigger count");
        for(int i=0;i<3;i++)
            Invoke(g,"OnRelicAfterEffectCardLocked",f.Player,21003,_configs.Card.InfoDict[21003],f.Player,fx,i==2,source);
        Require(h.Cards.Count==3 && h.Cards.All(c=>c.IsTemp) && h.Cards.Select(c=>c.UniqueId).Distinct().Count()==3,"relic copies");
        Require((int)Invoke(g,"PublicHeld",21003,h,false)==0,"copied cards consumed stock");
        await Call(g,"ClearTurnTempBonusesLockedAsync",f.Player.Id);
        Require(h.Cards.Count==0 && h.Attack==a,"rain leaked or temp survived");
    }

    private static async Task Assignment126()
    {
        using var f=new Fixture();
        var g=f.Game;
        var h=f.Player.Hero;
        h.Cards.Clear();
        g.Room.RoomTerms.Add(60251);
        for(int i=0;i<2;i++) h.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",21003));
        for(int i=0;i<2;i++) await Call(g,"ProcessTermRoundAsync",true,new List<HeroAttrEffect>());
        Require(h.Cards.Count(c=>c.IsTemp)==1,"assignment marked twice");
        await Call(g,"ClearTurnTempBonusesLockedAsync",f.Player.Id);
        Require(h.Cards.Count==1 && !h.Cards.Single().IsTemp,"assignment discarded the wrong card");
    }

    private static async Task TempCopies126()
    {
        using var f = new Fixture();
        var g = f.Game;
        var h = f.Player.Hero;
        h.Cards.Clear();
        var src = (CardInfo)Invoke(g, "CreateGeneratedCard", 10011);
        src.IsTemp = true;
        src.BattleCost = 3;
        h.Cards.Add(src);
        g.Room.RoomTerms.Add(60009);
        for(int k=0;k<150 && h.Cards.Count==1;k++) Invoke(g,"TryTerm60009CopyCardLocked", f.Player, src);
        Require(h.Cards.Count==2 && h.Cards[1].IsTemp && h.Cards[1].BattleCost==3 && h.Cards[1].UniqueId!=src.UniqueId,"incorrect copy");
        await Call(g,"ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(h.Cards.Count==0,"temporary card survived");
    }

    private static async Task MonsterTerms126()
    {
        using var f = new Fixture(32);
        var g = f.Game;
        var fx = new List<HeroAttrEffect>();
        var boss = (Player)Invoke(g,"CreateMonsterActor",1019,1);
        var rf = (Player)Invoke(g,"CreateMonsterActor",1061,2);
        var pot = (Player)Invoke(g,"CreateMonsterActor",1023,3);
        g.Room.Monsters.Add(rf);
        g.Room.Monsters.Add((Player)Invoke(g,"CreateMonsterActor",1065,4));
        g.Room.RoomTerms.AddRange(new[]{60203,60113,60101});
        var initial = f.Player.Hero.Gold;
        int speed = (int)Invoke(g,"MonsterSpeed",boss);
        for(int k=0;k<2;k++){
            Invoke(g,"OnTerm60203ElectionEndedLocked",3,boss,fx);
            Invoke(g,"ApplyMonsterSpawnTermsLocked",rf);
        }
        Require((int)Invoke(g,"MonsterSpeed",boss)==speed+3 && f.Player.Hero.Gold==initial+15, "election applied incorrectly");
        Require(Get<HashSet<long>>(g,"_joinedBattle").Contains(rf.Id) && !rf.Hero.NotSelect,"referee not active");
        int atk=rf.Hero.Attack;
        Invoke(g,"TrackLostMind",9,fx);
        Require(rf.Hero.Attack>atk && (int)Invoke(g,"MonsterSpeed",rf)>=2, "referee lost brain buff");
        var h=f.Player.Hero;
        int a=h.Attack, d=h.Defense;
        await Call(g,"ResolveTermDefeatAsync",f.Player,pot,fx);
        Require(Math.Abs(a-h.Attack)+Math.Abs(d-h.Defense)==1,"tea stat change missing");
    }

    private static async Task Gourds126()
    {
        using var f=new Fixture(40);
        var g=f.Game;
        g.Room.MapId=83002;
        g.Room.RoomTerms.Add(60107);
        var boss=(Player)Invoke(g,"CreateMonsterActor",3004,3);
        g.Room.Monsters.Add(boss);
        Require(await (Task<bool>)Invoke(g,"TryCastMonsterActiveSkillLockedAsync",boss),"carp did not cast");
        var nodes=Enumerable.Range(0,42).Where(i=>(bool)Invoke(g,"HasGourdAt",i)).ToArray();
        Require(nodes.Length==3,"gourd count "+nodes.Length);
        var h=f.Player.Hero;
        h.Cards.Clear();
        h.NodeId=nodes[0];
        await Call(g,"GatherGourdAsync",f.Player);
        await Call(g,"GatherGourdAsync",f.Player);
        Require(h.Cards.Count==2 && h.Cards.Any(c=>c.CardId==10011),"gourd reward");
    }

    private static async Task Rewards126()
    {
        foreach(int id in new[]{60101,60102,60106,60107,60252}){
            using var f=new Fixture(20);
            var g=f.Game;
            var r=g.Room;
            r.MapId=id==60252?82012:id<60106?83001:83002;
            r.Round=1;
            r.RoomTerms.Add(id);
            string method=id==60252?"OfferRoundRewardsLockedAsync":"OfferDragonRewardAsync";
            if(id==60252)
                while(_configs.GetRoundDistributeRewardForSeat(r.MapType,r.Round,r.Difficulty,0)==(0,0) && r.Round<12){
                    Require(!await (Task<bool>)Invoke(g,method),"premature reward");
                    r.Round++;
                }
            Require(await (Task<bool>)Invoke(g,method) && PendingCommand(g)==CmdIds.SelectRelicC2S,"missing reward "+id);
            Require(!await (Task<bool>)Invoke(g,method),"double reward");
            if(id==60252){
                int round=r.Round;
                var act=f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.First();
                var msg=SelectRelicC2S.Parser.ParseFrom(act.Data);
                msg.Info=new ActionInfo{Sn=act.Sn};
                await g.HandleSelectRelicAsync(15,msg,f.Player.Id);
                Require(r.Round==round && !Get<bool>(g,"_resumeTurnAfterTermReward"),"did not resume the same round");
            }
        }
    }

    private static Task Chat126()
    {
        using var f=new Fixture();
        Require((bool)Invoke(f.Game,"ValidExpression",120101001) && !(bool)Invoke(f.Game,"ValidExpression",999999),"expression");
        Require((bool)Invoke(f.Game,"ValidShortChat",20001) && !(bool)Invoke(f.Game,"ValidShortChat",1) && !(bool)Invoke(f.Game,"ValidShortChat",999999),"short chat");
        return Task.CompletedTask;
    }
}
