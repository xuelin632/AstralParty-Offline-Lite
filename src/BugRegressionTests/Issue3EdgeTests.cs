using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task IssueThreeAsh()
    {
        using var f = new Fixture();
        var p = f.Player;
        var g = f.Game;
        var foe = AuditMonster(f,82015,1049);
        var fx = new List<HeroAttrEffect>();
        p.Hero.Hp = 4;
        p.Hero.SelectRelics[50069] = true;
        var ash = (CardInfo)Invoke(g,"CreateCardInfo",21022);
        p.Hero.Cards.Add(ash);
        int uid = ash.UniqueId;
        int atk = p.Hero.Attack;
        await Call(g,"ProcessTurnStartBuffsLockedAsync",p);
        Require(!((List<int>)Invoke(g,"GetUsableEffectCardIds",p.Hero)).Contains(21022),"Ash should not be playable");
        Invoke(g,"OnRelicBattleStrikeResolvedLocked",p,foe,0,true,false,fx,new List<Player>());
        Require(Buff(p,10490101)==1,"Dodging should not activate fan");
        Invoke(g,"OnRelicBattleStrikeResolvedLocked",p,foe,1,false,false,fx,new List<Player>());
        Require(Buff(p,10490101)==3,"Ash and fan should share warmth");
        fx.Clear();
        Invoke(g,"ComputeRelicBattleStartBonusesLocked",foe,p,false,fx);
        Invoke(g,"PrepareHeroAttrsLocked",0L,fx);
        Require(p.Hero.Hp==7 && p.Hero.Attack==atk && Buff(p,10490101)==0 && ash.PurifyNum==3 && ash.CardId==21022,
            "Fan must spend before healing, with no phantom warmth");
        var later=(CardInfo)Invoke(g,"CreateCardInfo",21022);
        p.Hero.Cards.Add(later);
        Invoke(g,"BurnFeathers",p,2,new List<HeroAttrEffect>());
        await PlayChipCard(f,20002,p);
        Require(ash.UniqueId==uid && ash.CardId==21020 && ash.PurifyNum==0 && later.CardId==21022 && later.PurifyNum==1,
            "Four explicit removals should only transform qualifying copies");
        Require(p.Hero.Attack==atk+1 && Buff(p,10490101)==1,"Healing did not spend exactly one layer");
        Invoke(g,"ExpireRoundChips",fx);
        Invoke(g,"ExpireRoundChips",fx);
        Require(p.Hero.Attack==atk,"Temporary warmth attack must expire once");
    }

    private static async Task IssueThreeDiceOverride()
    {
        using var f=new Fixture(20);
        var g=f.Game; var p=f.Player;
        p.Hero.HeroId=119;
        await Call(g,"ResolveActiveSkillLockedAsync",p,new UseEffectCardC2S{SkillId=11902,UseSkill=true},0L);
        Get<Dictionary<long,int>>(g,"_turnFixedDice")[p.Id]=4;
        await g.HandleThrowDiceAsync(0,new ThrowDiceC2S(),p.Id);
        Require(f.Sink.Pushes.OfType<ThrowDiceS2C>().Single().Vals.SequenceEqual(new[]{4}),"Fixed die lost priority");
        await Call(g,"ClearTurnTempBonusesLockedAsync",p.Id);
        Require(!Get<HashSet<long>>(g,"_lukaDice").Contains(p.Id) && !Get<Dictionary<long,bool>>(g,"_turnDoubleDice").GetValueOrDefault(p.Id),
            "A turn-bound skill roll leaked into next turn");
    }

    private static async Task IssueThreeSpareQueue()
    {
        using var f=new Fixture();
        var p=f.Player;
        f.Game.Room.MapId=82007;
        f.First.Hero.HeroId=1002;
        f.Second.Hero.HeroId=1002;
        f.First.Hero.Hp=1;
        int hp=f.Second.Hero.Hp;
        p.Hero.SelectRelics[50078]=true;
        await f.EnterMonsterTile(2);
        await f.Decline();
        f.RequireTarget(f.Second.Id);
        Require(f.First.Hero.Hp==0 && p.Hero.SalaryNum==1,"First spare was missed or duplicated");
        await f.Decline();
        await ConfirmSingleExitMoveAsync(f);
        Require(f.Second.Hero.Hp==hp-1 && p.Hero.SalaryNum==2 && p.Hero.NodeId==3,"Bad follow-up spare");
    }

    private static async Task IssueThreeNoPlume()
    {
        using var f=new Fixture();
        var g=f.Game; var p=f.Player;
        var other=AuditMonster(f,82015,1047);
        Invoke(g,"PutHeroStatus",p,10460101,104601,3,0,new List<HeroAttrEffect>(),buff_source.Types.source.Skill);
        p.Hero.Hp=5;
        await PlayChipCard(f,20002,p);
        Require(Buff(p,10460101)==3,"Missing peacock should not give more stacks");
        await Call(g,"StartFightLockedAsync",p,other,false,true,0);
        Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Attacker.InitAtk==p.Hero.Attack,"Plume applied against non-peacock");
    }
}
