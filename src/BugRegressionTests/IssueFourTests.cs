using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static readonly (string Name, Func<Task> Run)[] CoopCases = {
        ("Coop monster hits 1 2 3 4 in seat order", () => Collision(0)),
        ("Coop battle completion resumes contacts before next monster", ContactResumes),
        ("Coop monster skips dead hidden and displaced", () => Collision(1)),
        ("Coop monster death cancels remaining fights", () => Collision(2)),
        ("Coop library crime eligible contacts only", () => Collision(3)),
        ("Coop extreme academy report", () => ReportCard(4)),
        ("Coop crazy academy report", () => ReportCard(3)),
        ("Coop report invalid target retains card", InvalidReport),
        ("Coop whetstone above half", () => Stone(6)),
        ("Coop whetstone exactly half", () => Stone(5)),
        ("Coop whetstone below half", () => Stone(4)),
        ("Coop whetstone repeated threshold crossing", StoneTransitions),
        ("Coop drink callback single use", () => DrinkReply(false)),
        ("Coop drink after sparing a monster", () => DrinkReply(true)),
        ("Coop missing drink auto reply", DrinkNoReply),
        ("Coop gate decline and fly star", () => GateReply(false)),
        ("Coop gate accept", () => GateReply(true)),
        ("Coop gate exit without target", GateExit),
        ("Coop stale direction from another seat", StaleWalk),
        ("Coop inactive seat cannot roll", StaleRoll),
        ("Coop current tile walk", NormalWalk),
        ("Coop ninja remaining plays", NinjaPlay),
        ("Coop ninja 9 plays copy 3 reduce CD 3", NinjaCopies),
        ("Coop ninja copies guidance on third effect", NinjaGuidance),
        ("Coop extra play amount on wire", ExtraPlay),
        ("Coop player down retains wallet", () => Wallet(4,false,false)),
        ("Coop event death retains wallet", () => Wallet(4,false,true)),
        ("Coop monster still drops gold", () => Wallet(4,true,false)),
        ("Control PvP player drop", () => Wallet(1,false,false)),
        ("Control asymmetric player drop", () => Wallet(7,false,false))
    };

    private static async Task Collision(int variant)
    {
        using var f = F(102);
        var g = f.Game;
        var room = g.Room;
        room.MapId = variant == 3 ? 82016 : 82007;
        room.Difficulty = 3;
        var party = new[] { f.Player, Add(f,114,2), Add(f,102,2), Add(f,102,2) };
        for (int i=0;i<4;i++) { party[i].Slot = i; party[i].Hero.NodeId=2; }
        f.First.Hero.HeroId = variant == 3 ? 1068 : 1002;
        f.First.Hero.NodeId = 1;
        f.First.Hero.BackNodeId = 0;
        f.Second.Hero.Hp=0;
        if (variant == 0) { room.Players.Clear(); room.Players.AddRange(party.Reverse()); }
        if (variant == 1) party[1].Hero.Buffs[7]=new Buff{UniqueId=7,BuffId=1270202};
        if (variant == 3)
        {
            Get<Dictionary<long,int>>(g,"_actorCrimeStacks")[2]=2;
            Get<Dictionary<long,int>>(g,"_actorCrimeStacks")[4]=1;
        }
        Set(g,"_inMonsterPhase",true);
        Set(g,"_currentTurnIndex",4);
        Get<Queue<long>>(g,"_monsterTurnQueue").Enqueue(f.First.Id);
        await Call(g,"ExecuteNextMonsterTurnAsync");
        await Until(()=> Get<object>(g,"_battle")!=null, "First fight not reached");
        int[] expected=variant switch {1=>[1,4], 2=>[1],3=>[2,4],_=>[1,2,3,4]};
        var seen = new List<long>();
        for(int i=0; i<expected.Length; ++i)
        {
            var battle=Get<object>(g,"_battle");
            Require(battle!=null, "Missing next defender after " + string.Join(",",seen));
            long id=Get<Player>(battle,"DefenderPlayer").Id;
            seen.Add(id);
            Require(id==expected[i], "Unexpected order "+string.Join(",",seen));
            if(i==0 && variant==1) party[2].Hero.NodeId=4;
            if(i==0 && variant==2) f.First.Hero.Hp=0;
            Set(g,"_battle",null);
            if(i+1<expected.Length) await Call(g,"ExecuteNextMonsterTurnAsync");
        }
        if (variant == 2 || variant == 1)
        {
            await Call(g,"ExecuteNextMonsterTurnAsync");
            Require(Get<object>(g,"_battle")==null,"Extra contact after death");
        }
        Console.WriteLine("OBS monster targets="+string.Join(",",seen));
    }

    private static async Task ContactResumes()
    {
        using var f=F(102);
        var g=f.Game;
        g.Room.MapId=82007;
        g.Room.Difficulty=3;
        var second=Add(f,114,2);
        second.Slot=1;
        f.First.Hero.HeroId=1002;
        f.First.Hero.NodeId=1;
        f.First.Hero.BackNodeId=0;
        f.Player.Hero.NodeId=2;
        f.Second.Hero.Hp=0;
        Set(g,"_inMonsterPhase",true);
        Set(g,"_currentTurnIndex",2);
        Get<Queue<long>>(g,"_monsterTurnQueue").Enqueue(f.First.Id);
        await Call(g,"ExecuteNextMonsterTurnAsync");
        await Until(()=>Get<object>(g,"_battle")!=null,"First player skipped");
        var old=Get<object>(g,"_battle");
        Require(Get<Player>(old,"DefenderPlayer").Id==1,"Wrong first defender");
        Set(old,"PendingDamage",1);
        Set(old,"PendingNeedFightBack",false);
        await Call(g,"FinalizeSingleStrikeAndNextAsync");
        await Until(()=>Get<object>(g,"_battle") is object next && Get<Player>(next,"DefenderPlayer").Id==2,
            "Completion did not advance to second player");
        Require(f.Player.Hero.Hp==9 && f.Sink.Pushes.OfType<ThrowDiceS2C>().Count(x=>x.PlayerId==f.First.Id)==1,
            "New movement roll between contacts");
    }

    private static async Task DrinkNoReply()
    {
        using var f=F(130);
        f.Game.Room.Monsters.Clear();
        Seed(f,1301203,1);
        await Call(f.Game,"ResolveActiveSkillLockedAsync",f.Player,new UseEffectCardC2S{UseSkill=true,SkillId=13002,TargetNodeIds={3}},200L);
        Set(f.Game,"_currentMoveRemaining",4);
        await Call(f.Game,"ExecuteMoveStepsLockedAsync",f.Player,2);
        await Until(()=>PendingCommand(f.Game)==CmdIds.MoveAgainC2S,"Missing drink prompt");
        var deadline=DateTime.UtcNow.AddSeconds(18);
        while(DateTime.UtcNow<deadline && f.Sink.Pushes.OfType<MoveS2C>().Count(x=>x.NodeIds.Count>0)<2)
        {
            await ConfirmSingleExitMoveAsync(f);
            if (f.Sink.Pushes.OfType<MoveS2C>().Count(x=>x.NodeIds.Count>0)>=2) break;
            await Task.Delay(100);
        }
        Require(f.Sink.Pushes.OfType<MoveAgainS2C>().Count()==1 && f.Sink.Pushes.OfType<MoveS2C>().Count(x=>x.NodeIds.Count>0)==2,
            "No progress while awaiting automatic roll");
    }

    private static async Task StaleRoll()
    {
        using var f=F(102);var b=Add(f,114,7);b.Slot=1;
        Set(f.Game,"_currentMoveRemaining",2);
        await f.Game.HandleThrowDiceAsync(32,new ThrowDiceC2S{DevPoint=3},2);
        Require(b.Hero.NodeId==7 && Get<int>(f.Game,"_currentMoveRemaining")==2,"Inactive seat rolled");
    }

    private static async Task NinjaGuidance()
    {
        using var f=F(104,10401);
        var p=f.Player;
        p.Hero.UseCardMaxNum=3;
        p.Hero.SkillCds[10401]=3;
        await PlayChipCard(f,21003,p);
        await PlayChipCard(f,21003,p);
        await PlayChipCard(f,20032,p);
        Require(p.Hero.UseCardMaxNum==4 && p.Hero.Cards.Count(c=>c.CardId==20032)==1 &&
            p.Hero.SkillCds[10401]==1 && Get<Dictionary<long,int>>(f.Game,"_komachiEffectDmgBonus")[1]==1,
            "Guidance did not copy or double-reduce cooldown");
    }

    private static async Task ReportCard(int difficulty)
    {
        using var f=F(102);
        f.Game.Room.MapId=82012;
        f.Game.Room.Difficulty=difficulty;
        var partner=Add(f,114,4);
        var h=f.Player.Hero;
        int before=h.Gold;
        await PlayChipCard(f,21010,partner);
        Console.WriteLine($"OBS difficulty={difficulty} type={_configs.Card.InfoDict[21010].CardType} hp={partner.Hero.Hp} coins={h.Gold-before}");
        Require(!Cards(f.Player).Contains(21010) && partner.Hero.Hp==9 && Buff(partner,2101001)==1 &&
            h.Gold==before+3 && Get<Dictionary<long,int>>(f.Game,"_turnCardUsedCount")[1]==1,"Report not resolved");
    }

    private static async Task InvalidReport()
    {
        using var f=F(102);
        f.Game.Room.MapId=82012;
        f.Game.Room.Difficulty=4;
        await PlayChipCard(f,21010,f.First);
        Require(Cards(f.Player).Contains(21010) && f.Player.Hero.Gold==0 && f.First.Hero.Hp==10,"Bad target consumed report");
    }

    private static async Task Stone(int hp)
    {
        using var f=F(102);
        f.Game.Room.MapId=82010;
        var h=f.Player.Hero;
        h.Hp=hp;
        await GiveChips(f,50082);
        int panel=h.Attack;
        int damage=(int)Invoke(f.Game,"ApplyIncomingDamageLocked",f.Player,3,new List<HeroAttrEffect>(),false);
        await Call(f.Game,"StartFightLockedAsync",f.Player,f.First,false,true,0);
        var b=f.Sink.Pushes.OfType<BattleS2C>().Last().Battle;
        Console.WriteLine($"OBS stone hp={hp} panel={panel} init={b.Attacker.InitAtk} damage={damage} status={B(f.Player).Contains(5008202)}");
        Require(panel==(hp<=5?6:2) && b.Attacker.InitAtk==panel && damage==(hp<=5?2:3) &&
                B(f.Player).Contains(5008201) && B(f.Player).Contains(5008202)==(hp<=5),"Whetstone panel, battle or reduction");
    }

    private static async Task StoneTransitions()
    {
        using var f=F(102); await GiveChips(f,50082);
        var h=f.Player.Hero;
        foreach(int hp in new[]{5,5,4,9,5,0,10})
        {
            h.Hp=hp;
            var fx=new List<HeroAttrEffect>{new(){PlayerId=1,Hp=new(){PlayerId=1,CurrHp=hp,MaxHp=10}}};
            await Call(f.Game,"PushHeroAttrsLockedAsync",1L,CauseOrigin.Types.source.Unknown,0L,fx);
            Require(h.Attack==(hp>0&&hp<=5?6:2) && B(f.Player).Count(x=>x==5008201)==1 && B(f.Player).Count(x=>x==5008202)==(hp>0&&hp<=5?1:0), "Transition hp="+hp);
        }
    }

    private static async Task DrinkReply(bool encounter)
    {
        using var f=F(130);
        var p=f.Player;
        f.Second.Hero.Hp=0;
        if(!encounter) f.First.Hero.Hp=0;
        Seed(f,1301203,1);
        await Call(f.Game,"ResolveActiveSkillLockedAsync",p,new UseEffectCardC2S{UseSkill=true,SkillId=13002,TargetNodeIds={2}},200L);
        Get<BoardMap>(f.Game,"_board").GetNode(2).LandType=0;
        Set(f.Game,"_currentMoveRemaining",3);
        await Call(f.Game,"ExecuteMoveStepsLockedAsync",p,2);
        if(encounter)
        {
            await Until(()=> PendingCommand(f.Game)==CmdIds.AskBattleC2S,"No drink encounter");
            await f.Decline();
        }
        await Until(()=>PendingCommand(f.Game)==CmdIds.MoveAgainC2S,"No extra roll");
        await f.Game.HandleMoveAgainAsync(31,new MoveAgainC2S{DevPoint=1},p.Id);
        await f.Game.HandleMoveAgainAsync(32,new MoveAgainC2S{DevPoint=4},p.Id);
        await Until(()=>PendingCommand(f.Game)==CmdIds.MoveC2S,"No move prompt after drink reroll");
        await ConfirmSingleExitMoveAsync(f);
        await Task.Delay(240);
        var moves=f.Sink.Pushes.OfType<MoveS2C>().Where(x=>x.PlayerId==1).ToArray();
        Console.WriteLine("OBS drink encounter="+encounter+" tile="+p.Hero.NodeId+" moves="+moves.Length);
        Require(moves.Length==2 && p.Hero.NodeId==3 && PendingCommand(f.Game)!=CmdIds.MoveAgainC2S &&
            f.Sink.Frames.Count(x=>x.CmdId==CmdIds.MoveAgainS2C&&x.Error==0)==1,"Extra roll duplicated or stale");
    }

    private static async Task GateReply(bool fight)
    {
        using var f=F(102);
        f.Game.Room.MapId=82007;
        f.First.Hero.HeroId=1002;
        f.First.Hero.NodeId=6;
        if(!fight) await GiveChips(f,50078);
        await Call(f.Game,"TriggerMonsterPursuitLandLockedAsync",f.Player,Get<BoardMap>(f.Game,"_board").GetNode(1));
        await f.Game.HandleMonsterPursuitAsync(32,new MonsterPursuitC2S{SelectId=f.First.Id},1);
        await Until(()=>PendingCommand(f.Game)==CmdIds.AskBattleC2S || Get<object>(f.Game,"_battle")!=null,"No gate outcome");
        f.RequireTarget(f.First.Id);
        Require(f.Player.Hero.NodeId==6 && Get<object>(f.Game,"_battle")==null,"Gate auto-attacked");
        if(fight) {await f.Accept();Require(Get<object>(f.Game,"_battle")!=null,"No gate fight");}
        else
        {
            await f.Decline();
            Require(f.First.Hero.Hp==9 && Get<int>(f.Game,"_currentTurnIndex")==1 &&
                !Get<bool>(f.Game,"_skipLandingAfterBattle"),"Gate spare did not finish");
        }
    }

    private static async Task GateExit()
    {
        using var f=F(102);
        await Call(f.Game,"TriggerMonsterPursuitLandLockedAsync",f.Player,Get<BoardMap>(f.Game,"_board").GetNode(1));
        await f.Game.HandleMonsterPursuitAsync(33,new MonsterPursuitC2S(),1);
        Require(PendingCommand(f.Game)==0 && f.Player.Hero.NodeId==1 && Get<int>(f.Game,"_currentTurnIndex")==1,"Gate exit");
    }

    private static async Task StaleWalk()
    {
        using var f=F(102);var b=Add(f,114,7);b.Slot=1;
        Set(f.Game,"_currentMoveRemaining",2);
        await f.Game.HandleMoveAsync(33,new MoveC2S{Direction=8},2);
        Require(b.Hero.NodeId==7 && Get<int>(f.Game,"_currentMoveRemaining")==2 && !f.Sink.Pushes.OfType<MoveS2C>().Any(),"Inactive seat walked");
    }

    private static async Task NormalWalk()
    {
        using var f=F(102);
        f.Player.Hero.NodeId=7;f.Player.Hero.BackNodeId=6;
        await f.Game.HandleThrowDiceAsync(11,new ThrowDiceC2S{DevPoint=3},1);
        await ConfirmSingleExitMoveAsync(f);
        var move=f.Sink.Pushes.OfType<MoveS2C>().Single(m=>m.NodeIds.Count>0);
        Require(move.NodeIds.SequenceEqual(new[]{8,9,10}) && f.Player.Hero.NodeId==10, "Walk did not begin at current node");
    }

    private static async Task NinjaPlay()
    {
        using var f=F(104);
        f.Player.Hero.UseCardMaxNum=1;
        await Cast(f);
        var msg=f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(a=>a.EffectDatas).Last(e=>e.UseCardNum!=null).UseCardNum;
        Console.WriteLine($"OBS ninja shown={msg.UseCardNum}/{msg.UseCardMaxNum}");
        Require(msg.UseCardNum==2 && msg.UseCardMaxNum==2,"Incorrect remaining count");
    }

    private static async Task NinjaCopies()
    {
        using var f=F(104,10401);
        var p=f.Player;
        p.Hero.UseCardMaxNum=9;
        p.Hero.SkillCds[10401]=6;
        for(int i=0;i<9;i++) await PlayChipCard(f,21003,p);
        int extra=Get<Dictionary<long,int>>(f.Game,"_komachiEffectDmgBonus").GetValueOrDefault(1);
        Console.WriteLine($"OBS ninja cards={p.Hero.Cards.Count} bonus={extra} cd={p.Hero.SkillCds[10401]}");
        Require(p.Hero.Cards.Count==3 && extra==3 && p.Hero.SkillCds[10401]==3 && B(p).Contains(1041101) && Buff(p,1041101)==0, "Wrong ninja copy, counter or talent");
    }

    private static Task ExtraPlay()
    {
        using var f=F(104);
        var fx=new List<HeroAttrEffect>();
        f.Player.Hero.UseCardMaxNum=8;
        Get<Dictionary<long,int>>(f.Game,"_turnCardUsedCount")[1]=3;
        Invoke(f.Game,"GrantExtraCardPlayThisTurnLocked",f.Player,2,fx);
        Require(fx.Last().UseCardNum.UseCardNum==6 && f.Player.Hero.UseCardMaxNum==9, "Expected 6 remaining of 9");
        return Task.CompletedTask;
    }

    private static Task Wallet(int type,bool monster,bool environmental)
    {
        using var f=F(102);
        var g=f.Game; g.Room.MapId=82007;g.Room.MapType=type;
        var victim=monster?f.First:f.Player;
        var killer=environmental?null:monster?f.Player:type==4?f.First:Add(f,114,2);
        victim.Hero.Hp=0;victim.Hero.Gold=15;
        var fx=new List<HeroAttrEffect>();
        var n=(int)Invoke(g,"HandleHeroKilledLocked",killer,victim,fx);
        int expected=monster?15:type==4?0:7;
        Console.WriteLine($"OBS mode={type} victimMonster={monster} environment={environmental} wallet={victim.Hero.Gold} drop={n}");
        Require(n==expected && victim.Hero.Gold==15-expected && (killer==null||killer.Hero.Gold==expected) &&
                (expected!=0 || !fx.Any(x=>x.Gold?.ChangeGold<0)) && Get<Dictionary<long,int>>(g,"_playerDeaths")[victim.Id]==1, "Unexpected death gold");
        return Task.CompletedTask;
    }
}
