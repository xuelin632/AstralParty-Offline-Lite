// Adapted from @YouBaoWW’s cooperative mode regression cases.
using OfflineServer.Game;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static Fixture ForestFixture20()
    {
        var f = OrderRoom(82017);
        Invoke(f.Game, "InitializeForest");
        return f;
    }

    private static BoardMap ForestBoard20(Fixture f) => Get<BoardMap>(f.Game, "_board");

    private static IEnumerable<HeroAttrEffect> ForestEvents20(Fixture f) =>
        f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(e => e.EffectDatas);

    private static int ForestTriggers20(Fixture f, int building, int slot) =>
        f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Count(m =>
            m.Cause?.S == CauseOrigin.Types.source.Building && m.Cause.Id == building &&
            m.EffectDatas.Any(e => e.BuildingTrigger?.LandBuildingGuid == slot));

    private static async Task<int> Sow20(Fixture f, int slot, int card = 21031, Player owner = null)
    {
        var p = owner ?? f.Player;
        var req = new UseEffectCardC2S { CardId = card, TargetBuildingGuids = { slot } };
        Require((bool)Invoke(f.Game, "ValidateSpecialCardTarget", p, req), $"plant slot {slot}");
        int node = req.TargetNodeIds.Single();
        p.Hero.Cards.Add((CardInfo)Invoke(f.Game, "CreateCardInfo", card));
        await Call(f.Game, "ResolveEffectCardLockedAsync", p, req, false, false);
        Require(f.Game.Room.Buildings[slot] == card - 21026 + 30001, "missing building");
        return node;
    }

    private static async Task ForestMushroom20(bool bot)
    {
        using var f = ForestFixture20();
        var g = f.Game;
        var p = f.Player;
        p.IsBot = bot;
        p.Hero.NodeId = await Sow20(f, 2, 21026);
        await GiveChips(f, 50006);
        int before = (int)Invoke(g, "GetEffectiveMoveBonusLocked", p);
        await Call(g, "ResolveLandingNodeLockedAsync", p);
        if (!bot)
        {
            Require((int)Invoke(g, "GetEffectiveMoveBonusLocked", p) == before + 3, "not ready on landing");
            await g.HandleMoveAgainAsync(0, new MoveAgainC2S { DevPoint = 4 }, p.Id);
            Require(p.Hero.MovePoint == 7 + before, "mushroom +3 and normal move speed");
        }
        var fx = ForestEvents20(f).ToArray();
        Require(ForestTriggers20(f, 30001, 2) == 1 && fx.Any(e => e.AddMove?.CurrAddMove == before + 3),
            "mushroom panel or trigger missing");
        Require(fx.Any(e => e.Buff?.Buff?.BuffId == 8000101 && e.Buff.Op == HeroBuffChangeS2C.Types.Oper.Delete)
            && Status(p, 8000101) == null && (int)Invoke(g, "GetEffectiveMoveBonusLocked", p) == before,
            "mushroom bonus leaked after the extra roll");
    }

    private static async Task ForestFixed20()
    {
        using var f = ForestFixture20();
        var p = f.Player;
        p.Hero.NodeId = await Sow20(f, 2, 21026);
        await Call(f.Game, "ResolveLandingNodeLockedAsync", p);
        Require(Status(p, 8000101) != null, "missing mushroom status");
        Set(f.Game, "_pending", null);
        Get<Dictionary<long,int>>(f.Game, "_turnFixedDice")[p.Id] = 4;
        await f.Game.HandleThrowDiceAsync(0, new ThrowDiceC2S(), p.Id);
        Require(f.Sink.Pushes.OfType<ThrowDiceS2C>().Last().MovePoint == 4 && Status(p, 8000101) == null,
            "a controlled roll must not gain extra steps");
    }

    private static async Task ForestStarfruit20(bool voluntary)
    {
        using var f = ForestFixture20();
        var p = f.Player;
        var h = p.Hero;
        h.NodeId = await Sow20(f, 2, 21027);
        h.Hp = 8;
        h.MaxHp = 12;
        h.Gold = 0;
        if (voluntary)
        {
            Set(f.Game, "_currentMoveRemaining", 2);
            await Call(f.Game, "TriggerStopOrContinuePassLockedAsync", p, ForestBoard20(f).GetNode(h.NodeId));
            await f.Game.HandleStopOrContinueAsync(0, new StopOrContinueC2S { Stop = true }, p.Id);
        }
        else await Call(f.Game, "ResolveLandingNodeLockedAsync", p);
        var hp = ForestEvents20(f).Where(e => e.PlayerId == p.Id && e.Hp != null).Select(e => e.Hp).ToArray();
        Require(ForestTriggers20(f, 30002, 2) == 1 && h.MaxHp == 13 && hp.Length >= 2 &&
            hp[0].OriHp == 8 && hp[0].CurrHp == 9 && hp[0].MaxHp == 13 &&
            hp[1].OriHp == 9 && hp[1].CurrHp == 11, "expected capacity +1 before station +2");
    }

    private static async Task ForestPass20()
    {
        using var f = ForestFixture20();
        var p = f.Player;
        int slot = 2;
        foreach (int id in new[] { 21026, 21027, 21030 })
        {
            p.Hero.NodeId = await Sow20(f, slot++, id);
            await Call(f.Game, "CrossForestBuilding18", p);
        }
        Require(Status(p, 8000101) == null && Status(p, 8000501) == null &&
            p.Hero.CounterNum == 0 && p.Hero.MaxHp == 10, "passing is not a stop");
    }

    private static async Task ForestCross20()
    {
        using var f = ForestFixture20();
        var p = f.Player;
        var map = ForestBoard20(f);
        int oldPeach = map.GetNode(3).LandType, oldDandelion = map.GetNode(4).LandType;
        p.Hero.NodeId = await Sow20(f, 2, 21028);
        p.Hero.Hp = 6;
        Invoke(f.Game, "PutHeroStatus", p, 10711103, 107111, 1, 2,
            new List<HeroAttrEffect>(), buff_source.Types.source.Skill);
        await Call(f.Game, "CrossForestBuilding18", p);
        Require(p.Hero.Hp == 8 && Status(p, 10711103) == null && ForestTriggers20(f, 30003, 2) == 1,
            "peach contact should heal and clear focus once");
        p.Hero.NodeId = await Sow20(f, 3, 21031);
        int skill = (int)Invoke(f.Game, "GetPlayerActiveSkillId", p);
        p.Hero.SkillCds[skill] = 2;
        await Call(f.Game, "CrossForestBuilding18", p);
        Require(p.Hero.SkillCds[skill] == 1 && ForestTriggers20(f, 30006, 3) == 1 &&
            map.GetNode(3).LandType == oldPeach && map.GetNode(4).LandType == oldDandelion,
            "dandelion CD or base tile mismatch");
    }

    private static async Task ForestTrees20()
    {
        using var f = ForestFixture20();
        int a = await Sow20(f, 2, 21029), b = await Sow20(f, 3, 21029);
        var map = ForestBoard20(f);
        var p = f.Player;
        p.Hero.NodeId = a;
        var edge = Add(f, 112, map.Nodes.Keys.First(n => map.GetDistance(n, a) == 5));
        var far = Add(f, 121, map.Nodes.Keys.First(n => map.GetDistance(n, a) > 5 && map.GetDistance(n, b) > 5));
        var down = Add(f, 127, b);
        down.Hero.Hp = 0;
        down.Hero.ReviveRoundNum = 2;
        await Call(f.Game, "StartRoundAsync");
        var paid = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>()
            .Where(m => m.Cause.S == CauseOrigin.Types.source.Building && m.Cause.Id == 30004)
            .SelectMany(m => m.EffectDatas).Where(e => e.Gold != null).ToArray();
        Require(paid.Count(e => e.PlayerId == p.Id && e.Gold.ChangeGold == 3) == 2 &&
            paid.Any(e => e.PlayerId == edge.Id) && paid.All(e => e.PlayerId != far.Id && e.PlayerId != down.Id),
            "tree payouts must include distance five, overlap, and exclude KO/out-of-range");
        int before = p.Hero.Gold;
        await Call(f.Game, "ForestRoundAsync");
        Require(p.Hero.Gold == before, "replayed tree income");
    }

    private static async Task ForestCactus20(bool counter)
    {
        using var f = ForestFixture20();
        var p = f.Player;
        var g = f.Game;
        int node = await Sow20(f, 2, 21030);
        p.Hero.NodeId = node;
        var m = AddForOrder(g, 1073, 1);
        m.Hero.Defense = 9;
        await Call(g, "ResolveLandingNodeLockedAsync", p);
        Require(p.Hero.CounterNum == 1 && Status(p, 8000501) != null &&
            ForestTriggers20(f, 30005, 2) == 1 && ForestEvents20(f).Any(e => e.CounterNum?.ChangeNum == 1),
            "cactus must apply before pursuit");
        Set(g, "_pending", null);
        if (counter) await Call(g, "OnDefenderCounterAttackTriggeredLockedAsync", p);
        await Call(g, "StartFightLockedAsync", p, m, counter, true, -1);
        Battle BattleView() => Get<Battle>(Get<object>(g, "_battle"), "Proto");
        Require(BattleView().Defender.InitDef == 9 && Status(p, 8000501) != null, "early pierce before attack die");
        await g.HandleBattleThrowDiceAsync(0, new BattleThrowDiceC2S { DevPoint = 4 }, p.Id);
        Require(f.Sink.Pushes.OfType<BattleS2C>().Last().Battle.Defender.InitDef == 0,
            "pierce missing in attack die packet");
        Require(BattleView().Defender.InitDef == 0 && m.Hero.Defense == 9 &&
            Status(p, 8000501) == null && ForestEvents20(f).Any(e =>
                e.Buff?.Buff?.BuffId == 8000501 && e.Buff.Op == HeroBuffChangeS2C.Types.Oper.Delete),
            "pierce should remove base defence only for this strike");
        Require(p.Hero.CounterNum == (counter ? 0 : 1), "wrong counter charge");
        Set(g, "_battle", null);
        Set(g, "_pending", null);
        await Call(g, "StartFightLockedAsync", p, m, false, true, -1);
        Require(BattleView().Defender.InitDef == 9, "pierce leaked into next strike");
    }

    private static async Task ForestGuard20()
    {
        using var f = ForestFixture20();
        var g = f.Game;
        var p = f.Player;
        var low = Add(f, 112, 3);
        low.Hero.Hp = 4;
        for (int i = 2; i < 7; i++) await Sow20(f, i);
        await Call(g, "StartRoundAsync");
        Require(Status(low, 8000001) == null, "guard before sixth plant");
        await Sow20(f, 7);
        int atk = low.Hero.Attack;
        g.Room.Round++;
        await Call(g, "StartRoundAsync");
        Require(Status(low, 8000001)?.KeepRound == 1 && low.Hero.Attack == atk + 2 &&
            Status(p, 8000001) == null, "six plants should grant lowest living player guard");
        await Call(g, "ProcessTurnStartBuffsLockedAsync", low);
        foreach (bool battle in new[] { true, false })
            Require((int)Invoke(g, "ApplyIncomingDamageLocked", low, 5, new List<HeroAttrEffect>(), battle) == 3,
                "guard must absorb two points once per hit");
        p.Hero.Hp = 2;
        g.Room.Round++;
        await Call(g, "StartRoundAsync");
        Require(Status(p, 8000001) != null && Status(low, 8000001) == null && low.Hero.Attack == atk,
            "guard stacked or failed to transfer");
    }

    private static async Task ForestHero20()
    {
        using var f = ForestFixture20();
        var g = f.Game;
        var owner = Add(f, 112, 3);
        for (int i = 2; i <= 10; i++) await Sow20(f, i);
        Require(g.Room.Players.All(x => Status(x, 8000002) == null), "hero before tenth plant");
        await Sow20(f, 11, 21031, owner);
        await Sow20(f, 12);
        Require(Status(owner, 8000002) != null && Status(f.Player, 8000002) == null, "wrong tenth planter");
        var map = ForestBoard20(f);
        var near = AddForOrder(g, 1073, 1);
        var far = AddForOrder(g, 1073, 2);
        near.Hero.NodeId = map.Nodes.Keys.First(n => map.GetDistance(n, owner.Hero.NodeId) == 4);
        far.Hero.NodeId = map.Nodes.Keys.First(n => map.GetDistance(n, owner.Hero.NodeId) == 5);
        near.Hero.Hp = near.Hero.MaxHp = far.Hero.Hp = far.Hero.MaxHp = 50;
        Set(g, "_currentTurnIndex", 1);
        await Call(g, "EndCurrentTurnLockedAsync");
        Require(near.Hero.Hp == 39 && far.Hero.Hp == 50, "sword damage must use live count and radius four");
        Require(f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Any(m => m.Cause.S == CauseOrigin.Types.source.HeroBuff &&
            m.Cause.Id == Status(owner, 8000002).UniqueId && m.EffectDatas.Any(e => e.PlayerId == near.Id && e.Hp != null)),
            "sword hit missing buff source");
        await Call(g, "SwordHeroEndAsync", owner);
        Require(near.Hero.Hp == 39, "duplicate pulse on resume");
    }

    private static async Task ForestKill20()
    {
        using var f = ForestFixture20();
        for (int i = 2; i <= 11; i++) await Sow20(f, i);
        var m = AddForOrder(f.Game, 1073, 1);
        m.Hero.NodeId = f.Player.Hero.NodeId;
        m.Hero.Hp = 1;
        await Call(f.Game, "EndCurrentTurnLockedAsync");
        Require(m.Hero.Hp == 0 && Get<Dictionary<long,int>>(f.Game, "_playerKills").GetValueOrDefault(f.Player.Id) == 1,
            "sword kill must be credited once");
    }

    private static async Task ForestKnockout20()
    {
        using var f = ForestFixture20();
        var g = f.Game;
        var p = f.Player;
        int atk = p.Hero.Attack;
        for (int i = 2; i <= 11; i++) await Sow20(f, i);
        await Call(g, "StartRoundAsync");
        Require(Status(p, 8000001) != null && Status(p, 8000002) != null, "sword buffs missing");
        foreach (int status in new[] { 8000101, 8000501 })
            Invoke(g, "PutHeroStatus", p, status, status == 8000101 ? 30001 : 30005, 0, 0,
                new List<HeroAttrEffect>(), buff_source.Types.source.Build);
        p.Hero.Hp = 0;
        Invoke(g, "HandleHeroKilledLocked", null, p, new List<HeroAttrEffect>());
        Require(p.Hero.Attack == atk && Status(p, 8000001) == null && Status(p, 8000002) != null &&
            Status(p, 8000101) == null && Status(p, 8000501) == null, "wrong knockout cleanup");
    }

    private static async Task ForestIsolation20()
    {
        using var f = OrderRoom(82010);
        var p = f.Player;
        f.Game.Room.Buildings[2] = 30004;
        p.Hero.NodeId = 3;
        await Call(f.Game, "StartRoundAsync");
        Require(ForestTriggers20(f, 30004, 2) == 0 && Status(p, 8000001) == null, "forest effects on another map");
    }
}
