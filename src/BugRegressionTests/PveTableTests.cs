using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task PveTableBudget(bool attacking)
    {
        using var f = new Fixture();
        var g = f.Game;
        Get<CancellationTokenSource>(g, "_roomCts").Cancel();
        g.Room.MapId = 82016;
        g.Room.UpgradePlan = 4;
        var p = f.Player;
        p.Hero.Cards.Add((CardInfo)Invoke(g, "CreateCardInfo", 10007));
        p.Hero.Cards.Add((CardInfo)Invoke(g, "CreateCardInfo", 10009));
        var results = new List<int>();
        for (int star = 0; star <= 3; star++)
        {
            p.Hero.Lv = star;
            f.First.Hero.Lv = 3;
            await Call(g, "StartFightLockedAsync", attacking ? p : f.First,
                attacking ? f.First : p, !attacking, false, 0);
            var battle = Get<Battle>(Get<object>(g, "_battle"), "Proto");
            var role = attacking ? battle.Attacker : battle.Defender;
            var enemy = attacking ? battle.Defender : battle.Attacker;
            Require(enemy.Cost == 3 && enemy.MaxCost == 3, "Monster inherited stars");
            Require(role.Cost == role.MaxCost, "Initial cost and max cost disagree");
            results.Add(role.Cost);
        }
        Require(results.SequenceEqual(new[] { 3,4,5,6 }), $"Observed budgets {string.Join("/", results)}");
        bool Can(int id, int left) => ((List<CardInfo>)Invoke(g, "GetPlayableBattleCardsLocked", p, true, left))
            .Any(c => c.CardId == id);
        Require(!Can(10007, 3) && Can(10007, 4) && !Can(10009, 4) && Can(10009, 5), "Remaining cost ignored");
    }

    private static async Task PveNoBudgetLeak()
    {
        using var f = new Fixture();
        Get<CancellationTokenSource>(f.Game, "_roomCts").Cancel();
        f.Game.Room.MapType = 1;
        f.Game.Room.UpgradePlan = 4;
        f.Player.Hero.Lv = 3;
        await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, false, 0);
        var b = Get<Battle>(Get<object>(f.Game, "_battle"), "Proto");
        Require(b.Attacker.Cost == _configs.GetBattleCost(1), "PvP budget changed");
    }

    private static Task PveShopPool()
    {
        var ids = _configs.GetPublicBattleCards(82014, 4).Select(c => c.Id).ToArray();
        Require(ids.Contains(10007) && ids.Contains(10009) && !ids.Contains(10010), $"Shop pool {string.Join(",", ids)}");
        return Task.CompletedTask;
    }

    private static async Task PvePaidOverflow(bool spend)
    {
        using var f = new Fixture();
        var g = f.Game;
        Get<CancellationTokenSource>(g, "_roomCts").Cancel();
        g.Room.MapId = 82014;
        g.Room.UpgradePlan = 4;
        var p = f.Player;
        var h = p.Hero;
        int limit = _configs.GetHandCardLimit(g.Room.MapType);
        h.Cards.Clear();
        var charge = (CardInfo)Invoke(g, "CreateCardInfo", 10009);
        h.Cards.Add(charge);
        while (h.Cards.Count < limit) h.Cards.Add((CardInfo)Invoke(g, "CreateCardInfo", 10002));
        var temp = (CardInfo)Invoke(g, "CreateCardInfo", 10003);
        temp.IsTemp = true;
        h.Cards.Add(temp);
        h.Gold = 12;
        h.Lv = 0;
        await Call(g, "OpenShopForPlayerLockedAsync", p);
        Set(g, "_currentShopOffers", new List<int> { 10007, 21001 });
        await g.HandlePveShopBuyAsync(1, new PVEShopBuyC2S { BuyCards = { 0,0 } }, p.Id);
        int real() => h.Cards.Count(c => !c.IsTemp);
        Require(real() == limit+1 && h.Gold == 9 && h.Cards.Count(c => c.CardId==10007)==1,
            $"Paid overflow failed: non-temp {real()}, gold {h.Gold}");
        var list = (List<CardInfo>)Invoke(g, "GetPlayableBattleCardsLocked", p, true, 3);
        Require(!list.Any(c => c.CardId==10007), "Buying a blade granted extra budget");
        await Call(g, "TryPromptAbandonCardIfOverflowLockedAsync", p, null);
        Require(PendingCommand(g) != CmdIds.AbandonCardC2S, "Discard offered before movement finished");
        if (spend) h.Cards.Remove(h.Cards.First(c => c.CardId == 10002));
        await Call(g, "EndCurrentTurnLockedAsync");
        if (spend)
        {
            Require(PendingCommand(g) != CmdIds.AbandonCardC2S && real() == limit && h.Cards.Contains(charge),
                "Stale discard after paying a card");
            return;
        }
        Require(PendingCommand(g) == CmdIds.AbandonCardC2S, "Missing end-of-turn choice");
        await g.HandleAbandonCardAsync(2, new AbandonCardC2S { CardUniqueIds = { charge.UniqueId } }, p.Id);
        Require(real()==limit && !h.Cards.Contains(charge) && h.Cards.Any(c=>c.CardId==10007), "Wrong card discarded");
    }
}
