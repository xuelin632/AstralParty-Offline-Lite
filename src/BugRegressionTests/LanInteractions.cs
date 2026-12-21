using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task CheckInteraction(string test)
    {
        using var f = new Fixture(test == "pirate" ? 55 : 7);
        var g = f.Game;
        var p = f.Player;
        var h = p.Hero;
        var room = g.Room;
        room.GameMaxProgress = 16;
        party.model.Action[] Offers(int cmd) => f.Sink.Pushes.OfType<PredictActionS2C>()
            .SelectMany(x => x.Actions).Where(x => x.Id == cmd).ToArray();
        Task<bool> Auto(party.model.Action action) => (Task<bool>)Invoke(g, "TryBotDecisionAsync", action);
        if (test == "award")
        {
            for (int i = 1; i <= 9; i++)
            {
                room.Round = i;
                var preview = (GetHeroRoundEffectS2C)Invoke(g, "BuildRoundAwardPreview");
                Require((preview.Gold, preview.CardNum) == _configs.GetRoundDistributeReward(room.MapType, i), "wrong reward");
            }
            return;
        }
        if (test == "mutator")
        {
            room.MapType = 12;
            room.MapId = 83001;
            int before = (int)Invoke(g, "GetPlayerUseCardMaxNum", p);
            room.RoomTerms.Add(1);
            room.RoomTerms.Add(2);
            Require((int)Invoke(g, "GetPlayerUseCardMaxNum", p) == before + 1, "mutator cap lost");
            return;
        }
        if (test == "gamble")
        {
            var guest = Actor(9000001, 108, 1, false);
            room.Players.Add(guest);
            h.Gold = guest.Hero.Gold = 30;
            await Call(g, "TriggerGambleLandLockedAsync", p, null);
            var asks = Offers(CmdIds.StartGambleC2S);
            Require(asks.Length == 2, "missing guess");
            await g.HandleStartGambleAsync(17, new StartGambleC2S
                { Info = new ActionInfo { Sn = asks[1].Sn }, GuessCode = 1 }, guest.Id);
            Require(!await Auto(asks[1]) && await Auto(asks[0]) && !await Auto(asks[0]), "guess timeout consumed wrong seat");
            var roll = Offers(CmdIds.GambleThrowDicC2S);
            Require(roll.Length == 2 && await Auto(roll[1]) && !await Auto(roll[1]) && await Auto(roll[0]), "roll timeout failed");
            Require(Get<Gamble>(g, "_activeGamble") == null && f.Sink.Pushes.OfType<GambleChangeS2C>()
                .Single(x => x.Hall.S == Gamble.Types.state.Result).Hall.Roles.All(x => x.Point > 0), "gamble not settled");
            return;
        }
        if (test == "basic")
        {
            Get<CancellationTokenSource>(g, "_roomCts").Cancel();
            await Call(g, "ResolveActiveSkillLockedAsync", p, new UseEffectCardC2S { UseSkill = true, SkillId = 10201 }, 55L);
            Require(h.Gold == 0 && Offers(CmdIds.SelectEventC2S).Length == 0, "base skill paid immediately");
            await Call(g, "EndCurrentTurnLockedAsync");
            Require(PendingCommand(g) == CmdIds.TriggerEventC2S, "no extra event");
            await Call(g, "ResolveRandomEventAndEndTurnAsync", p.Id, 30008);
            Require(h.Gold == 3 && Offers(CmdIds.TriggerEventC2S).Length == 1 && Get<int>(g, "_currentTurnIndex") == 1,
                "extra event repeated or passive missing");
            return;
        }
        if (test is "select" or "auto")
        {
            int talent = _configs.GetHeroBreakIds(102).FirstOrDefault(t => _configs.GetHeroActiveSkillId(102, true, t) == 10202);
            h.PveHeroStrengthen = new PveHeroStrengthen { Talent = { talent } };
            await g.HandleUseEffectCardAsync(10, new UseEffectCardC2S { UseSkill = true, SkillId = 10202 }, p.Id);
            var ask = Offers(CmdIds.SelectEventC2S).Single();
            var choice = SelectEventC2S.Parser.ParseFrom(ask.Data);
            Require(choice.Events.Distinct().Count() == 2 && h.Gold == 0 && h.SkillCds[10202] > 0, "wrong offer or payment");
            choice.Info = new ActionInfo { Sn = ask.Sn - 1 };
            await g.HandleSelectEventAsync(11, choice, p.Id);
            choice.Info.Sn = ask.Sn;
            choice.Idx = 2;
            await g.HandleSelectEventAsync(12, choice, p.Id);
            choice.Idx = 1;
            var forged = choice.Clone();
            forged.Events[1] = 999999;
            await g.HandleSelectEventAsync(13, forged, p.Id);
            await g.HandleSelectEventAsync(14, choice, f.First.Id);
            Require(f.Sink.Frames.Count(x => x.Error != 0) == 4 && PendingCommand(g) == CmdIds.SelectEventC2S, "invalid event accepted");
            if (test == "auto") Require(await Auto(ask), "no auto selection");
            else await g.HandleSelectEventAsync(15, choice, p.Id);
            await g.HandleSelectEventAsync(16, choice, p.Id);
            var result = (SelectEventS2C)f.Sink.Frames.Single(x => x.CmdId == CmdIds.SelectEventS2C && x.Error == 0).Message;
            Require(choice.Events.Contains(result.EventId) && (test == "auto" || choice.Events[1] == result.EventId)
                && f.Sink.Pushes.OfType<TriggerEventS2C>().Count() == 1, "wrong or repeated event");
            await Until(() => Offers(CmdIds.ThrowDiceC2S).Length + Offers(CmdIds.UseEffectCardC2S).Length == 1, "did not resume");
            Require(Get<int>(g, "_currentTurnIndex") == 0 && h.Gold == (result.EventId == 30014 ? 6 : 3), "wrong passive or turn");
            return;
        }

        h.HeroId = 108;
        if (test == "pirate")
        {
            room.MapId = 82007;
            room.Difficulty = 4;
            h.NodeId = 44;
            h.BackNodeId = 43;
            h.BeBornNodeId = f.First.Hero.NodeId = f.Second.Hero.NodeId = 47;
            f.First.Hero.HeroId = f.Second.Hero.HeroId = 1002;
            Get<BoardMap>(g, "_board").GetNode(47).LandType = (int)LandType.Born;
            Set(g, "_currentMoveRemaining", 6);
            await Call(g, "ExecuteMoveStepsLockedAsync", p, 45);
            await Until(() => f.Sink.BattlePrompts().Length == 1, "no shark");
            foreach (var shark in new[] { f.First, f.Second })
            {
                f.RequireTarget(shark.Id);
                Require(Offers(CmdIds.StopOrContinueC2S).Length == 0, "prompt before last shark");
                await f.Accept();
                object fight = Get<object>(g, "_battle");
                Set(fight, "PendingDamage", 1);
                Set(fight, "PendingNeedFightBack", false);
                await Call(g, "FinalizeSingleStrikeAndNextAsync");
            }
            Require(h.NodeId == 47 && Offers(CmdIds.StopOrContinueC2S).Single().PlayerId == p.Id &&
                Get<int>(g, "_currentMoveRemaining") == 3, "absent checkpoint after second shark");
            await g.HandleStopOrContinueAsync(45, new StopOrContinueC2S { Stop = false }, p.Id);
            await ConfirmSingleExitMoveAsync(f);
            Require(h.NodeId == 50 && Offers(CmdIds.StopOrContinueC2S).Length == 1, "bad continuation after sharks");
            return;
        }
        h.BeBornNodeId = test == "other" ? 1 : 2;
        Get<BoardMap>(g, "_board").GetNode(2).LandType = (int)(test == "shop" ? LandType.Pveshop : LandType.Born);
        await f.EnterMonsterTile(test == "zero" ? 1 : 4);
        await f.Decline();
        f.RequireTarget(f.Second.Id);
        Require(Offers(CmdIds.StopOrContinueC2S).Length == 0, "interrupted second encounter");
        if (test == "death") h.Hp = 0;
        if (test == "displaced") h.NodeId = 3;
        await f.Decline();
        if (test == "shop")
        {
            Require(PendingCommand(g) == CmdIds.PVEShopBuyC2S, "shop skipped");
            var ally = Actor(9010001, 102, 1, false);
            var bot = Actor(90002, 103, 1, false);
            bot.IsBot = true;
            room.Players.Add(ally);
            room.Players.Add(bot);
            async Task<long> Send(long target)
            {
                await g.HandlePveShopBuyAsync(44, new PVEShopBuyC2S { AssistPlayer = target }, p.Id);
                return f.Sink.Frames.Select(x => x.Message).OfType<PVEShopBuyS2C>().Last().AssistPlayer;
            }
            h.Gold = 4;
            ally.Hero.Gold = 10;
            Require(await Send(ally.Id) == 0 && h.Gold == 4 && ally.Hero.Gold == 10, "reported failed transfer");
            h.Gold = 14;
            Require(await Send(ally.Id) == ally.Id && h.Gold == 9 && ally.Hero.Gold == 15, "wrong transfer");
            Require(await Send(bot.Id) == 0 && bot.Hero.Gold == 0 && h.Gold == 9, "duplicate transfer");
            Require(PVEShopBuyC2S.Parser.ParseFrom(Offers(CmdIds.PVEShopBuyC2S).Last().Data).AssistPlayer == ally.Id,
                "recipient changed");
            return;
        }
        if (test is "pass" or "stop")
        {
            Require(h.NodeId == 2 && Get<int>(g, "_currentMoveRemaining") == 3 &&
                Offers(CmdIds.StopOrContinueC2S).Single().PlayerId == p.Id, "missed own checkpoint");
            await g.HandleStopOrContinueAsync(44, new StopOrContinueC2S { Stop = test == "stop" }, p.Id);
            if (test == "pass") await ConfirmSingleExitMoveAsync(f);
            Require(h.NodeId == (test == "stop" ? 2 : 5) && Offers(CmdIds.StopOrContinueC2S).Length == 1,
                "movement did not respect checkpoint choice");
        }
        else Require(Offers(CmdIds.StopOrContinueC2S).Length == 0, "false checkpoint prompt");
    }
}
