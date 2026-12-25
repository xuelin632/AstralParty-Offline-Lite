using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Release121Cases()
    {
        yield return ("Coop121 legacy replay after intervening mission", DelayedReply121);
        yield return ("Coop121 deadline damage lower bound and heal", Deadline121);
        yield return ("Coop121 sold out ATM and close", SoldOut121);
        yield return ("Coop121 paid shop counters and retries", Price121);
        yield return ("Coop121 per-seat preview and payout order", Awards121);
        yield return ("Coop121 Mimi discards before double restock", Restock121);
    }

    private static async Task DelayedReply121()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82016;
        g.Room.UpgradePlan = 4;
        foreach (int id in new[] {321100,321110,321120}) ReadyObjective(g,id);
        await Call(g,"TryRunLibrary82016RoundEndBeforeNextRoundLockedAsync");
        foreach (long n in new long[] {40,41,40})
            await g.HandleSelectRelicAsync(n, new SelectRelicC2S(), f.Player.Id);
        Require(g.Room.Round == 1 && f.Player.Hero.SelectRelics.Count == 2, "Reused old reply");
        await g.HandleSelectRelicAsync(42, new SelectRelicC2S(), f.Player.Id);
        Require(g.Room.Round == 2 && f.Player.Hero.SelectRelics.Count == 3, "Fresh reply lost");
    }

    private static async Task Deadline121()
    {
        foreach (int id in new[] {321040,321430,321530})
        {
            using var f = F(102);
            var g = f.Game;
            g.Room.MapId = id == 321040 ? 82010 : 82012;
            g.Room.Difficulty = 4;
            g.Room.Round = 7;
            var mission = Objective(g,id);
            var hp = mission.Targets.Single(x => x.TargetType == MapMissionTarget.Types.Type.BossHpChanged);
            var boss = RepairMonster(f,hp.TargetId[0],3);
            foreach (int after in new[]{0, hp.TargetId[2], 1})
            {
                var fx = new List<HeroAttrEffect> { new HeroAttrEffect {PlayerId = boss.Id,
                    Hp = new HeroHpChangeS2C { PlayerId = boss.Id, OriHp = hp.TargetId[2]+1, CurrHp = after }} };
                await Call(g,"ObserveBossDeadlinesAsync",f.Player.Id,fx);
                Require(hp.TargetNum == (after == 1 ? 0 : 1), "Wrong HP bound " + id);
            }
            boss.Hero.Hp = hp.TargetId[2]+1;
            await Call(g,"OfferRoundMissionRewardsLockedAsync");
            Require(mission.MissionState == MapMission.Types.State.Complete,"Lost threshold after heal");
        }
    }

    private static async Task SoldOut121()
    {
        using var f = F(108);
        var p = f.Player;
        var g = f.Game;
        var ally = Add(f,102,3);
        int start = ally.Hero.Gold;
        p.Hero.Gold = 14;
        await Call(g,"OpenShopForPlayerLockedAsync",p);
        await g.HandlePveShopBuyAsync(1,new PVEShopBuyC2S {BuyCards={0,1,2}},p.Id);
        var menu = PVEShopBuyC2S.Parser.ParseFrom(LastTicket(f,CmdIds.PVEShopBuyC2S).Data);
        Require(menu.Alreadys.Count == 3 && menu.Alreadys.All(x=>x) && p.Hero.Gold == 5, "Lost sold-out menu");
        await g.HandlePveShopBuyAsync(2,new PVEShopBuyC2S {AssistPlayer=ally.Id},p.Id);
        Require(ally.Hero.Gold == start+5 && p.Hero.Gold == 0,"ATM unavailable");
        await g.HandlePveShopBuyAsync(3,new PVEShopBuyC2S {IsClose=true},p.Id);
        Require(Get<int>(g,"_currentTurnIndex")==1,"Shop failed to close");
    }

    private static async Task Price121()
    {
        using var f = F(102);
        var p = f.Player;
        var g = f.Game;
        var ally = Add(f,103,2);
        p.Hero.Gold = 100;
        int Price(Player a) => (int)Invoke(g,"RelicPriceLocked",a);
        for(int n=0;n<4;n++)
        {
            Require(Price(p)==10+5*n && Price(ally)==10, "Wrong per-seat price");
            Set(g,"_currentTurnIndex",0);
            await Call(g,"TriggerRelicLandLockedAsync",p);
            var buy = new BuyRelicC2S {Select=2};
            await g.HandleBuyRelicAsync(101+n,buy,p.Id);
            await g.HandleBuyRelicAsync(101+n,buy,p.Id);
            Require(PendingCommand(g)==CmdIds.SelectRelicC2S,"Duplicate displaced menu");
            await g.HandleSelectRelicAsync(201+n,new SelectRelicC2S(),p.Id);
        }
        Require(p.Hero.Gold==30 && Price(p)==30,"Wrong cumulative spend");
        Set(g,"_currentTurnIndex",0);
        await Call(g,"TriggerRelicLandLockedAsync",p);
        await g.HandleBuyRelicAsync(301,new BuyRelicC2S {Exit=true},p.Id);
        Require(Price(p)==30 && p.Hero.Gold==30,"Cancellation changed price");
    }

    private static async Task Awards121()
    {
        using var f = new Fixture(16);
        var g = f.Game;
        g.Room.Difficulty = 3;
        var ally = Actor(2,102,5,false);
        g.Room.Players.Add(ally);
        await GiveChips(f,50017,50026,50015);
        g.Room.Round=2;
        GetHeroRoundEffectS2C Preview(Player p) => (GetHeroRoundEffectS2C)Invoke(g,"PreviewForSeat",p.Id);
        Require(Preview(f.Player).Gold==15 && Preview(ally).Gold==8 && Preview(f.Player).CardNum==1,"Wrong preview");
        g.Room.Round=3;
        await Call(g,"StartRoundAsync");
        var rows=f.Sink.Pushes;
        int at=Array.FindIndex(rows,x=>x is RoundStartS2C);
        int pay=Array.FindIndex(rows,x=>x is UpdateHeroAttrS2C a && a.Cause.S==CauseOrigin.Types.source.RoundAward);
        int bank=Array.FindIndex(rows,x=>x is UpdateHeroAttrS2C a && a.Cause.Id==50017 && a.EffectDatas.Any(e=>e.Gold!=null));
        int card=Array.FindIndex(rows,x=>x is UpdateHeroAttrS2C a && a.Cause.Id==50026 && a.EffectDatas.Any(e=>e.Card!=null));
        Require(pay>=0 && pay<bank && bank<card && card<at && f.Player.Hero.Gold==15 && ally.Hero.Gold==8,"Bonus order or total");
    }

    private static async Task Restock121()
    {
        using var f = F(108,10801);
        var g=f.Game;
        var p=f.Player;
        FillHand(f,p);
        Card(f,p,10001);
        Invoke(g,"PutHeroStatus",p,1081201,10812,51,0,new List<HeroAttrEffect>(),buff_source.Types.source.Skill);
        Get<Dictionary<long,HashSet<int>>>(g,"_knownHands")[p.Id]=p.Hero.Cards.Select(c=>c.UniqueId).ToHashSet();
        await CheckOwnerOverflow(f,p);
        await g.HandleAbandonCardAsync(2,new AbandonCardC2S {CardUniqueIds={p.Hero.Cards[0].UniqueId}},p.Id);
        for(int n=0;n<2;n++)
        {
            var prompt=LastRelicPrompt(f).Single();
            Require(PendingCommand(g)==CmdIds.SelectRelicC2S && Buff(p,1081201)==26-25*n,"Invalid restock sequence");
            await g.HandleSelectRelicAsync(n+3,new SelectRelicC2S{Info=new ActionInfo{Sn=prompt.Sn}},p.Id);
        }
        Require(p.Hero.SelectRelics.Count==2 && Get<int>(g,"_currentTurnIndex")==1,"Missing second restock or extra turn");
    }
}
