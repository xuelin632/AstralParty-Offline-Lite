using party.model;
using party.protocol;

internal static partial class Program
{
    private static bool AvailableCard(Fixture f,int id,bool reserve=false,bool generated=false) =>
        (bool)Invoke(f.Game,"PublicCardAvailable",id,f.Player.Hero,reserve,generated);

    private static async Task PveShopStock()
    {
        using var f = new Fixture();
        var g = f.Game;
        Get<CancellationTokenSource>(g,"_roomCts").Cancel();
        g.Room.MapId = 82016;
        var p = f.Player;
        p.Hero.Gold = 20;
        p.Hero.Cards.Clear();
        g.Room.GameMaxProgress = g.Room.GameProgress = 4;
        await Call(g,"OpenShopForPlayerLockedAsync",p);
        Set(g,"_currentShopOffers",new List<int>{10009,10007});
        await g.HandlePveShopBuyAsync(1,new PVEShopBuyC2S {BuyCards={0,1}},p.Id);
        Require(p.Hero.Gold==17 && p.Hero.Cards.Single().CardId==10007, "Early Charge or missing blade");
        g.Room.GameMaxProgress = g.Room.GameProgress = 5;
        var ally = Actor(42,112,3,false);
        g.Room.Players.Add(ally);
        for(int i=0;i<3;i++) ally.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",10009));
        await g.HandlePveShopBuyAsync(2,new PVEShopBuyC2S {BuyCards={0}},p.Id);
        Require(p.Hero.Gold==17 && p.Hero.Cards.Count==1, "Out-of-stock sale charged gold");
        ally.Hero.Cards.Clear();
        await g.HandlePveShopBuyAsync(3,new PVEShopBuyC2S {BuyCards={0}},p.Id);
        Require(p.Hero.Gold==14 && p.Hero.Cards.Any(c=>c.CardId==10009), "Released Charge not for sale");
    }

    private static Task PveDeckLimits()
    {
        using var f = new Fixture();
        var g=f.Game;
        g.Room.MapId=82014;
        g.Room.Round=9;
        g.Room.GameMaxProgress=g.Room.GameProgress=4;
        Require(!AvailableCard(f,10009),"Charge too early");
        g.Room.Round=2;
        g.Room.GameMaxProgress=g.Room.GameProgress=5;
        Require(AvailableCard(f,10009) && AvailableCard(f,10007) && AvailableCard(f,10008) &&
            AvailableCard(f,10001),"All unlocked cards available");
        g.Room.GameProgress=4;
        Require(AvailableCard(f,10009),"Progress rollback relocked Charge");
        foreach (int id in new[]{10007,10008,10009})
        {
            f.Player.Hero.Cards.Clear();
            int cap=id==10009?3:4;
            for (int i=0;i<cap-1;i++) f.Player.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",id));
            Require(AvailableCard(f,id),"Last copy missing");
            Set(g,"_currentShopOffers",new List<int>{id});
            Require(!AvailableCard(f,id,true) && AvailableCard(f,id),"Shelf overbooked or consumed stock");
            var other=Actor(42,112,3,false);
            g.Room.Players.Add(other);
            other.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",id));
            other.Hero.Hp=0;
            Require(!AvailableCard(f,id) && AvailableCard(f,id,false,true),"Downed hand / generated draw");
            other.Hero.Cards.Clear();
            Require(AvailableCard(f,id),"Discard did not release slot");
        }
        return Task.CompletedTask;
    }

    private static Task PveDeckNormal()
    {
        using var f = new Fixture();
        var g=f.Game;
        g.Room.MapId=82016;
        var p=f.Player;
        for (int i=0;i<30;i++) p.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",10005));
        Require(!AvailableCard(f,10005),"Ordinary card cap");
        var generated=(CardInfo)Invoke(g,"TakeNamedPublicCard",p.Hero,10005);
        p.Hero.Cards.Add(generated);
        p.Hero.Cards.RemoveAt(0);
        Require(AvailableCard(f,10005),"A generated card tied up stock");
        var fresh=new Hero();
        for (int i=0;i<4;i++) fresh.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",10008));
        Require(!(bool)Invoke(g,"PublicCardAvailable",10008,fresh,false,false),"Dealing ignored a detached hand");
        g.Room.MapType=1;
        Require(AvailableCard(f,10008) && AvailableCard(f,10001),"PvP effect");
        return Task.CompletedTask;
    }

    private static async Task PveDeckDerived()
    {
        using var f = new Fixture();
        var g=f.Game;
        g.Room.MapId=82014;
        g.Room.GameProgress=5;
        g.Room.UpgradePlan=4;
        Get<CancellationTokenSource>(g,"_roomCts").Cancel();
        f.Player.Hero.Lv=2;
        for (int i=0;i<3;i++) f.Player.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",10009));
        Require(!AvailableCard(f,10009),"Cap 3");
        await Call(g,"StartFightLockedAsync",f.Player,f.First,false,false,0);
        var battle=Get<Battle>(Get<object>(g,"_battle"),"Proto");
        Invoke(g,"ApplyBattleCardEffectLocked",f.Player,f.First,battle.Attacker,battle.Defender,true,
            f.Player.Hero.Cards[0],_configs.Card.InfoDict[10009],5,new List<HeroAttrEffect>());
        Require(AvailableCard(f,10009) && f.Player.Hero.Cards.Any(c=>c.CardId==10010),
            "Derived Power Attack still occupies Charge slot");
    }

    private static async Task PveDeckEvents()
    {
        using var f = new Fixture();
        var g=f.Game;
        g.Room.MapId=82016;
        g.Room.GameProgress=5;
        f.Player.Hero.HeroId=127;
        var actors=new[]{Actor(2,112,3,false),Actor(3,121,4,false),Actor(4,119,5,false)};
        g.Room.Players.Add(actors);
        int next=0;
        foreach (int id in new[]{10007,10008,10009})
            for (int i=0;i<(id==10009?3:4);i++)
                actors[next++%3].Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",id));
        var generated=Get<HashSet<int>>(g,"_generatedCardUids");
        foreach (int id in new[]{30014,12703,12704,12705})
        {
            var prior=g.Room.Players.ToDictionary(p=>p.Id,p=>p.Hero.Cards.Count);
            await Call(g,"ResolveEventAsync",f.Player.Id,id,true);
            Require(f.Player.Hero.Cards.Count>prior[f.Player.Id],"Missing event card");
            foreach (var player in g.Room.Players)
            {
                var hand=player.Hero.Cards;
                foreach(var item in hand.Skip(prior[player.Id]))
                    Require(item.CardId is not (10007 or 10008 or 10009) && !generated.Contains(item.UniqueId),
                        "Event bypassed stock");
                while(hand.Count>prior[player.Id]) hand.RemoveAt(hand.Count-1);
            }
        }
        f.First.Hero.MarkNum=1;
        f.First.Hero.Hp=0;
        await Call(g,"ResolveInvestigationKillLockedAsync",f.Player,f.First);
        Require(generated.Contains(f.Player.Hero.Cards.Single().UniqueId),"Bonnie passive spent public stock");
    }

    private static async Task PveDeckMisaki()
    {
        using var f = new Fixture();
        var g=f.Game;
        g.Room.MapId=82014;
        var p=f.Player;
        p.Hero.HeroId=115;
        p.Hero.PveHeroStrengthen=new PveHeroStrengthen{Level=6,Talent={11501}};
        for(int i=0;i<4;i++) p.Hero.Cards.Add((CardInfo)Invoke(g,"CreateCardInfo",10007));
        Invoke(g,"SetMisakiSwordQiLocked",p,3,new List<HeroAttrEffect>());
        await Call(g,"ResolveActiveSkillLockedAsync",p,new UseEffectCardC2S
            {UseSkill=true,SkillId=(int)Invoke(g,"GetPlayerActiveSkillId",p),TargetIds={f.First.Id}},0L);
        Require(p.Hero.Cards.Count==5&&p.Hero.Cards.Last().BattleCost==3,"Skill reward missing");
        p.Hero.Cards.RemoveAt(0);
        Require(AvailableCard(f,10007),"Skill blade counted as public");
    }
}
