// Adapted from @YouBaoWW’s cooperative mode regression cases.
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> CoopTransportCases()
    {
        yield return ("Transport support two exits", () => TransportSupport(false));
        yield return ("Transport support junction", () => TransportSupport(true));
        yield return ("Transport support once and per seat", TransportOnce);
        foreach (bool gate in new[] { true, false })
        foreach (bool fork in new[] { false, true })
            yield return ($"Transport {(gate ? "gate" : "assault")} fork={fork}", () => TransportAttack(gate, fork));
        foreach (bool chip in new[] { false, true })
        foreach (bool outside in new[] { false, true })
            yield return ($"Transport feather satellite={chip} outside={outside}", () => TransportFeather(chip, outside));
        yield return ("Transport reject invalid ally and distant assault", TransportInvalid);
        foreach (int distance in new[] { 6, 7, 9, 10 })
        foreach (bool satellite in new[] { false, true })
            yield return ($"Transport assault range {distance} satellite={satellite}", () => AssaultRange(distance, satellite));
        foreach (int count in new[] { 2, 3, 4 })
            yield return ($"Transport walk contact {count}", () => TransportGroup(count, 0));
        foreach (int card in new[] { 21008, 21020, 21034, -1 })
            yield return ($"Transport group before encounter {card}", () => TransportGroup(4, card));
        yield return ("Transport link bystander exclusions", TransportExclusions);
    }

    private static BoardMap TravelBoard(Fixture f) => Get<BoardMap>(f.Game, "_board");

    private static void TravelStand(Fixture f, Player p, int node, int back)
    {
        p.Hero.NodeId = node;
        p.Hero.BackNodeId = back;
        p.Hero.FrontNodeIds.Clear();
        p.Hero.FrontNodeIds.AddRange(TravelBoard(f).GetForwardCandidates(node, back));
    }

    private static Player TravelMate(Fixture f, int node, int back)
    {
        var p = Actor(1 + f.Game.Room.Players.Count, 102, node, false);
        p.Slot = f.Game.Room.Players.Count;
        f.Game.Room.Players.Add(p);
        TravelStand(f, p, node, back);
        return p;
    }

    private static bool TravelSame(IEnumerable<int> values, params int[] ids) =>
        values.Order().SequenceEqual(ids.Order());

    private static async Task TravelCard(Fixture f, UseEffectCardC2S req)
    {
        f.Player.Hero.Cards.Add((CardInfo)Invoke(f.Game, "CreateCardInfo", req.CardId));
        await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, req, false, false);
    }

    private static async Task TransportSupport(bool fork)
    {
        using var f = OrderRoom(82016);
        TravelStand(f, f.Player, 3, 2);
        var mate = TravelMate(f, fork ? 31 : 0, fork ? 30 : 1);
        int[] original = mate.Hero.FrontNodeIds.ToArray();
        await PlayChipCard(f, 21008, mate);
        var place = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas)
            .Last(x => x.PlayerId == f.Player.Id && x.Place != null).Place.Place;
        Require(place.BackNodeId == -1 && place.NodeId == mate.Hero.NodeId &&
            TravelSame(place.FrontNodeIds, original) && TravelSame(mate.Hero.FrontNodeIds, original),
            "support must first display the ally's direction");
        Get<Dictionary<long, int>>(f.Game, "_turnFixedDice")[f.Player.Id] = 1;
        await f.Game.HandleThrowDiceAsync(0, new ThrowDiceC2S(), f.Player.Id);
        Require(f.Sink.Pushes.OfType<ThrowDiceS2C>().Single().ForceDir, "support roll missing ForceDir");
        int step = fork ? 30 : 1;
        await f.Game.HandleMoveAsync(8, new MoveC2S { Direction = step }, f.Player.Id);
        Require(f.Player.Hero.NodeId == step && f.Player.Hero.BackNodeId == mate.Hero.NodeId,
            "a supported player can take the ally's rear exit");
    }

    private static async Task TransportOnce()
    {
        using var f = OrderRoom(82016);
        var mate = TravelMate(f, 0, 1);
        await TravelCard(f, new UseEffectCardC2S { CardId = 21008, TargetIds = { mate.Id } });
        for (int i = 0; i < 2; i++)
        {
            Set(f.Game, "_pending", null);
            Get<Dictionary<long, int>>(f.Game, "_turnFixedDice")[1] = 1;
            await f.Game.HandleThrowDiceAsync(0, new ThrowDiceC2S(), f.Player.Id);
            Require(f.Sink.Pushes.OfType<ThrowDiceS2C>().Last().ForceDir == (i == 0), "wrong support flag");
        }
        Require(mate.Hero.BackNodeId == 1 && TravelSame(mate.Hero.FrontNodeIds, 34), "ally was changed");
    }

    private static async Task TransportAttack(bool gate, bool fork)
    {
        using var f = OrderRoom(82016);
        var mob = AddForOrder(f.Game, 1023, 1);
        int dest = fork ? 31 : 0;
        TravelStand(f, f.Player, fork ? 30 : 1, -1);
        int prior = fork ? 30 : TravelBoard(f).GetInitialDirection(TravelBoard(f).GetNode(dest)).FrontIds[0];
        TravelStand(f, mob, dest, prior);
        if (!fork) mob.Hero.BackNodeId = -1; // Newly spawned and facing away from the tile default.
        int[] want = fork ? new[] { 30, 32, 35 } : mob.Hero.FrontNodeIds.ToArray();
        if (gate)
        {
            await Call(f.Game, "ExecutePursuitToTargetLockedAsync", f.Player, mob, 0L, true);
            var msg = f.Sink.Pushes.OfType<MonsterPursuitS2C>().Single();
            Require(msg.BackId == -1 && TravelSame(msg.FrontIds, want), "incorrect gate facing");
            Require(Get<object>(f.Game, "_battle") == null && Get<bool>(f.Game, "_skipLandingAfterBattle"),
                "gate should wait for encounter");
        }
        else
        {
            await TravelCard(f, new UseEffectCardC2S { CardId = 21034, TargetIds = { mob.Id } });
            var ask = f.Sink.Pushes.OfType<PredictActionS2C>()
                .SelectMany(x => x.Actions)
                .Where(x => x.Id == CmdIds.AskBattleC2S)
                .Select(x => AskBattleC2S.Parser.ParseFrom(x.Data))
                .LastOrDefault();
            Require(ask != null && ask.IsPursuit && ask.AskPlayerId == mob.Id && Get<bool>(f.Game, "_libAssaultChallengeReturnToTurnPrompt"),
                "assault should prompt pursuit battle and resume the turn afterwards");
            await f.Game.HandleAskBattleAsync(21034, new AskBattleC2S { AskPlayerId = mob.Id, IsBattle = true, IsPursuit = true }, f.Player.Id);
            Require(Get<object>(f.Game, "_battle") != null && Get<bool>(f.Game, "_libAssaultChallengeReturnToTurnPrompt"),
                "assault should start combat and resume the turn afterwards");
        }
        var h = f.Player.Hero;
        Require(h.NodeId == dest && TravelSame(h.FrontNodeIds, want) &&
            TravelSame(TravelBoard(f).GetForwardCandidates(dest, h.BackNodeId), want), "wrong legal exits");
    }

    private static async Task TransportFeather(bool chip, bool outside)
    {
        using var f = OrderRoom(82015);
        var h = f.Player.Hero;
        TravelStand(f, f.Player, 27, 24);
        h.Hp = 5;
        if (chip) await GiveChips(f, 50066);
        int span = (chip ? 8 : 5) + (outside ? 1 : 0);
        var board = TravelBoard(f);
        int dest = board.Nodes.Keys.First(n => board.GetDistance(27, n) == span);
        var boss = AddForOrder(f.Game, 1053, 1);
        int layers = Status(boss, 10531201).Progress;
        var req = new UseEffectCardC2S { CardId = 21020, TargetNodeIds = { dest } };
        bool allowed = (bool)Invoke(f.Game, "ValidateSpecialCardTarget", f.Player, req);
        await TravelCard(f, req);
        if (outside)
            Require(!allowed && h.Hp == 5 && h.NodeId == 27 && h.Cards.Any(c => c.CardId == 21020) &&
                Status(boss, 10531201).Progress == layers, "out-of-range feather spent or applied");
        else
            Require(allowed && h.Hp == 8 && h.NodeId == dest && h.BackNodeId == -1 &&
                TravelSame(h.FrontNodeIds, board.GetNode(dest).NeighborLandIds.ToArray()) &&
                Status(boss, 10531201).Progress == layers - 1, "legal feather at maximum range");
    }

    private static async Task AssaultRange(int distance, bool satellite)
    {
        using var f = OrderRoom(82016);
        var p = f.Player;
        TravelStand(f, p, 0, -1);
        var target = AddForOrder(f.Game, 1023, 1);
        var board = TravelBoard(f);
        int dest = board.Nodes.Keys.First(n => board.GetDistance(0, n) == distance);
        TravelStand(f, target, dest, -1);
        TravelStand(f, AddForOrder(f.Game, 1023, 2), 1, -1);
        if (satellite) await GiveChips(f, 50066);
        await PlayChipCard(f, 21034, target);
        bool valid = distance <= (satellite ? 9 : 6);
        var ask = f.Sink.Pushes.OfType<PredictActionS2C>()
            .SelectMany(x => x.Actions)
            .Where(x => x.Id == CmdIds.AskBattleC2S)
            .Select(x => AskBattleC2S.Parser.ParseFrom(x.Data))
            .LastOrDefault();
        Require(p.Hero.NodeId == (valid ? dest : 0) && Cards(p).Contains(21034) != valid &&
            (ask != null && ask.IsPursuit && ask.AskPlayerId == target.Id) == valid, "assault range or target substitution");
    }

    private static async Task TransportInvalid()
    {
        using var f = OrderRoom(82016);
        var p = f.Player;
        var mob = AddForOrder(f.Game, 1023, 1);
        TravelStand(f, p, 0, 1);
        TravelStand(f, mob, TravelBoard(f).Nodes.Keys.First(n => TravelBoard(f).GetDistance(0, n) == 7), -1);
        AddForOrder(f.Game, 1023, 2); // Do not silently switch targets.
        foreach (int card in new[] { 21008, 21034 })
        {
            var req = new UseEffectCardC2S { CardId = card, TargetIds = { mob.Id } };
            await TravelCard(f, req);
            Require(p.Hero.NodeId == 0 && p.Hero.Cards.Any(c => c.CardId == card) &&
                Get<object>(f.Game, "_battle") == null, "invalid transfer consumed a card");
        }
    }

    private static void TravelLink(Fixture f, Player p)
    {
        p.Hero.Hp = 4;
        Invoke(f.Game, "PutHeroStatus", p, 10470101, 104701, 1, 3, new List<HeroAttrEffect>(),
            buff_source.Types.source.Skill);
    }

    private static async Task TransportGroup(int count, int card)
    {
        using var f = OrderRoom(82015);
        var g = f.Game;
        TravelStand(f, f.Player, 27, 24);
        while (g.Room.Players.Count < count) TravelMate(f, 0, 17);
        foreach (var p in g.Room.Players) TravelLink(f, p);
        await GiveChips(f, 50068);
        int atk = f.Player.Hero.Attack, def = f.Player.Hero.Defense;
        if (card == 0)
        {
            Set(g, "_currentMoveRemaining", 2);
            await Call(g, "ExecuteMoveStepsLockedAsync", f.Player, 0);
        }
        else if (card == 21008) await TravelCard(f, new UseEffectCardC2S { CardId = card, TargetIds = { 2 } });
        else if (card == 21020) await TravelCard(f, new UseEffectCardC2S { CardId = card, TargetNodeIds = { 0 } });
        else
        {
            var mob = AddForOrder(g, 1047, 1);
            TravelStand(f, mob, 0, 17);
            if (card == -1) await Call(g, "ExecutePursuitToTargetLockedAsync", f.Player, mob, 0L, true);
            else await TravelCard(f, new UseEffectCardC2S { CardId = card, TargetIds = { mob.Id } });
        }
        Require(g.Room.Players.All(p => Status(p, 10470101) == null), "contact missed before encounter");
        Invoke(g, "ResolveLinkContact", f.Player, new List<HeroAttrEffect>());
        Require(g.Room.Players.All(p => Status(p, 10470101) == null &&
            p.Hero.Hp == (p == f.Player && card == 21020 ? 9 : 6)), "missed or duplicate group heal");
        Require(f.Player.Hero.Attack == atk + 1 && f.Player.Hero.Defense == def + 1, "pendant trigger count");
    }

    private static Task TransportExclusions()
    {
        using var f = OrderRoom(82015);
        TravelStand(f, f.Player, 0, 17);
        var a = TravelMate(f, 0, 17);
        var b = TravelMate(f, 0, 17);
        var c = TravelMate(f, 0, 17);
        TravelLink(f, a); TravelLink(f, b); TravelLink(f, c);
        c.Hero.Hp = 0;
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game, "ResolveLinkContact", f.Player, fx);
        Require(fx.Count == 0, "unlinked bystander released a group");
        Invoke(f.Game, "ResolveLinkContact", a, fx);
        Require(a.Hero.Hp == 6 && b.Hero.Hp == 6 && c.Hero.Hp == 0 && Status(c, 10470101) != null &&
            f.Player.Hero.Hp == 10, "unlinked or dead bystander affected");
        return Task.CompletedTask;
    }
}
