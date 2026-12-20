using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    // Issue #5: reproduction cases contributed by @YouBaoWW, extended with online capture controls.
    private static IEnumerable<(string Name, Func<Task> Run)> IssueFiveCases()
    {
        foreach (int chip in new[] { 50027, 50056 })
            foreach (int gained in new[] { 0, 1 })
                yield return ($"Late card relic {chip} gain {gained}", () => CheckLateCardRelic(chip, gained));
        yield return ("Card relics count new instances once", CardRelicSnapshots);
        foreach (int roll in new[] { 1, 6 })
            foreach (bool bot in new[] { false, true })
                yield return ($"Dice reward overflow {roll} bot={bot}", () => DiceRewardOverflow(roll, bot));
        yield return ("Dice neutral and temporary cards", DiceTemporaryLimit);
        yield return ("Dice reward and pages resolve at each owner end", RewardSeatOrder);
        yield return ("Dice reward waits for combat to finish", RewardDuringBattle);
        yield return ("Dice reward rechecks count after spending", RewardSpentBeforePrompt);
        yield return ("Dice reward in versus mode", DiceVersusLimit);
        yield return ("Investigation expires after monster actions", InvestigationRoundEnd);
        yield return ("Investigation counter and challenge", InvestigationCounter);
        foreach (var pair in new[] { new[] { 50052 }, new[] { 50044 }, new[] { 50052, 50044 }, new[] { 50044, 50052 } })
            yield return ("Sight order " + string.Join(",", pair), () => SightMarks(pair));
        yield return ("Fox pursuit knives require full HP", KnifePursuit);
        yield return ("Page and quiver in both orders", PageOrder);
    }

    private static Task SyncRewardHand(Fixture f)
    {
        var fx = (HeroAttrEffect)Invoke(f.Game, "BuildCardChangeEffect", f.Player.Id, f.Player.Hero);
        return SendPanel(f, new() { fx, fx.Clone() });
    }

    private static async Task CheckLateCardRelic(int chip, int gained)
    {
        using var f = F(102);
        await Init(f);
        var h = f.Player.Hero;
        Require(h.Cards.Count == 4, "opening hand");
        h.Hp = 2;
        Card(f, f.Player, 10001);
        Card(f, f.Player, 10001);
        await SyncRewardHand(f);
        await GiveChips(f, chip);
        int before = chip == 50027 ? h.CureNum : h.Hp;
        if (gained > 0) Card(f, f.Player, 10001);
        await SyncRewardHand(f);
        await SyncRewardHand(f);
        Require((chip == 50027 ? h.CureNum : h.Hp) - before == gained, "credited pre-pickup cards or duplicate snapshots");
    }

    private static async Task CardRelicSnapshots()
    {
        using var f = F(102);
        var h = f.Player.Hero;
        h.Hp = 2;
        await GiveChips(f, 50027);
        Card(f, f.Player, 10001);
        await SyncRewardHand(f);
        await GiveChips(f, 50056);
        h.Cards.Clear();
        Card(f, f.Player, 10001);
        await SyncRewardHand(f);
        Require(h.CureNum == 2 && h.Hp == 3, "same face with a new instance should count once");
    }

    private static async Task DiceRewardOverflow(int roll, bool bot)
    {
        using var f = F(123);
        var p = f.Player;
        p.IsBot = bot;
        FillHand(f, p);
        int limit = p.Hero.Cards.Count;
        await Call(f.Game, "GrantDiceCardsAsync", p, new[] { roll });
        if (bot)
        {
            await Call(f.Game, "EndCurrentTurnLockedAsync");
            Require(p.Hero.Cards.Count == limit && PendingCommand(f.Game) == 0, "bot overflow or unexpected prompt");
            return;
        }
        await Call(f.Game, "PromptThrowDiceLockedAsync", p, false);
        Require(PendingCommand(f.Game) == CmdIds.ThrowDiceC2S, "premature dice reward discard");
        await CheckOwnerOverflow(f, p);
        await f.Game.HandleAbandonCardAsync(2, new AbandonCardC2S { CardUniqueIds = { p.Hero.Cards[0].UniqueId } }, p.Id);
        Require(p.Hero.Cards.Count == limit && Cards(p).Contains(roll == 1 ? 20029 : 20027), "wrong card discarded");
        Require(Get<int>(f.Game, "_currentTurnIndex") == 1, "end did not advance once");
    }

    private static async Task DiceTemporaryLimit()
    {
        using var f = F(123);
        FillHand(f, f.Player);
        f.Player.Hero.Cards[0].IsTemp = true;
        await Call(f.Game, "GrantDiceCardsAsync", f.Player, new[] { 3, 6 });
        await Call(f.Game, "PromptThrowDiceLockedAsync", f.Player, false);
        Require(PendingCommand(f.Game) == CmdIds.ThrowDiceC2S &&
            f.Player.Hero.Cards.Count(c => !c.IsTemp) == _configs.GetHandCardLimit(f.Game.Room.MapType), "temporary cards counted");
    }

    private static async Task RewardSeatOrder()
    {
        using var f = F(123);
        var p = f.Player;
        var rin = Add(f, 121, 2);
        p.Slot = 2;
        rin.Slot = 1;
        FillHand(f, p);
        FillHand(f, rin);
        int limit = p.Hero.Cards.Count;
        await Call(f.Game, "GrantDiceCardsAsync", p, new[] { 1, 6 });
        Invoke(f.Game, "GrantEventPages", new List<HeroAttrEffect>());
        await Call(f.Game, "PromptThrowDiceLockedAsync", p, false);
        long Owner() => Get<long>(Value(f.Game, "_pending"), "PlayerId");
        Require(PendingCommand(f.Game) == CmdIds.ThrowDiceC2S && Owner() == p.Id, "another seat interrupted actor");
        await CheckOwnerOverflow(f, p);
        await f.Game.HandleAbandonCardAsync(0, new AbandonCardC2S(), p.Id);
        Require(p.Hero.Cards.Count == limit && rin.Hero.Cards.Count == limit + 1, "wrong owner was capped");
        await CheckOwnerOverflow(f, rin);
        long sn = Get<long>(Value(f.Game, "_pending"), "Sn");
        await f.Game.HandleAbandonCardAsync(1, new AbandonCardC2S { Info = new ActionInfo { Sn = sn - 1 } }, rin.Id);
        Require(rin.Hero.Cards.Count == limit + 1 && Owner() == rin.Id, "stale discard consumed the queue");
        await f.Game.HandleAbandonCardAsync(2, new AbandonCardC2S { Info = new ActionInfo { Sn = sn } }, rin.Id);
        Require(rin.Hero.Cards.Count == limit && PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "duplicate discard");
        Require(f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions).Count(x => x.Id == CmdIds.ThrowDiceC2S) == 1,
            "original prompt repeated");
    }

    private static async Task RewardDuringBattle()
    {
        using var f = F(123);
        FillHand(f, f.Player);
        await Call(f.Game, "StartFightLockedAsync", f.First, f.Player, false, false, -1);
        await Call(f.Game, "GrantDiceCardsAsync", f.Player, new[] { 6 });
        Require(PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "discard interrupted combat");
        await SettleTestStrike(f);
        Require(PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "interrupted the monster phase");
        await CheckOwnerOverflow(f, f.Player);
        Set(f.Game, "_inMonsterPhase", true);
        await f.Game.HandleAbandonCardAsync(0, new AbandonCardC2S(), f.Player.Id);
        Require(f.Player.Hero.Cards.Count == _configs.GetHandCardLimit(f.Game.Room.MapType), "timeout overflow");
    }

    private static async Task RewardSpentBeforePrompt()
    {
        using var f = F(123);
        FillHand(f, f.Player);
        await Call(f.Game, "GrantDiceCardsAsync", f.Player, new[] { 6 });
        f.Player.Hero.Cards.RemoveAt(0);
        await Call(f.Game, "PromptThrowDiceLockedAsync", f.Player, false);
        Require(PendingCommand(f.Game) == CmdIds.ThrowDiceC2S, "obsolete overflow");
    }

    private static async Task DiceVersusLimit()
    {
        using var f = F(123);
        f.Game.Room.MapType = 1;
        FillHand(f, f.Player);
        await Call(f.Game, "GrantDiceCardsAsync", f.Player, new[] { 1 });
        await Call(f.Game, "PromptThrowDiceLockedAsync", f.Player, false);
        Require(Cards(f.Player).Contains(20028) && PendingCommand(f.Game) == CmdIds.AbandonCardC2S, "versus reward or limit");
    }

    private static async Task InvestigationRoundEnd()
    {
        using var f = F(127);
        var ally = Add(f, 121, 2);
        Invoke(f.Game, "ApplyInvestigationLocked", 12704, ally, new List<HeroAttrEffect>());
        await End(f);
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", ally.Id);
        Require(Status(f.Player, 1270202) != null && Status(ally, 1270202) != null, "lost protection before monsters");
        await Call(f.Game, "TickRoundEventsLockedAsync");
        Require(Status(f.Player, 1270202) == null && Status(ally, 1270202) == null, "stealth carried into next round");
    }

    private static Task InvestigationCounter()
    {
        using var f = F(127);
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game, "ApplyInvestigationLocked", 12702, f.Player, fx);
        Invoke(f.Game, "InvestigationAttackLocked", f.Player, f.First, true, fx);
        Require(Status(f.Player, 1270202) != null, "counter spent stealth");
        Invoke(f.Game, "InvestigationAttackLocked", f.Player, f.First, false, fx);
        Require(Status(f.Player, 1270202) == null, "active challenge did not spend stealth");
        return Task.CompletedTask;
    }

    private static async Task SightMarks(int[] gear)
    {
        using var f = F(102);
        await GiveChips(f, gear);
        f.First.Hero.MarkNum = 7;
        var result = PanelFight(f);
        int marks = 7 + gear.Length;
        Require(f.First.Hero.MarkNum == marks && result.A == (gear.Contains(50044) ? marks * 2 : 0), "eagle sight used partial marks");
    }

    private static async Task KnifePursuit()
    {
        using var f = F(124);
        var ally = Add(f, 115, 6);
        await Cast(f, target: ally.Id);
        await Call(f.Game, "GainFoxlightLocked", ally, 2, new List<HeroAttrEffect>());
        await GiveChips(f, 50010, 50011);
        var h = f.Player.Hero;
        h.CureNum = 3;
        foreach (int hp in new[] { 10, 9, 10 })
        {
            h.Hp = hp;
            await SendPanel(f);
            var hit = ((long, int))Invoke(f.Game, "TryResolvePveChainAttackLocked", ally, f.First, 1);
            int baseline = h.Attack + Status(f.Player, 1241201).Progress - f.First.Hero.Defense;
            Require(hit == (f.Player.Id, baseline + (hp == 10 ? 6 : 0)), "pursuit knife bonus");
        }
    }

    private static async Task PageOrder()
    {
        foreach (var order in new[] { new[] { 50032, 50047 }, new[] { 50047, 50032 } })
        {
            using var f = F(121);
            await GiveChips(f, order);
            f.First.Hero.Hp = f.First.Hero.MaxHp = 100;
            f.Player.Hero.UseCardMaxNum = 2;
            Card(f, f.Player, 20031);
            Card(f, f.Player, 20031);
            for (int n = 1; n <= 2; n++)
                await f.Game.HandleUseEffectCardAsync(n, new UseEffectCardC2S { CardId = 20031, TargetIds = { f.First.Id } }, f.Player.Id);
            Require(f.First.Hero.MarkNum == 5 && f.Player.Hero.UseCardMaxNum == 3 && Cards(f.Player).Count(x => x == 20031) == 1,
                "page/quiver order changed");
        }
    }
}
