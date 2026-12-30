using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task GiveChips(Fixture f, params int[] ids)
    {
        foreach (var id in ids) await Call(f.Game, "GrantAndApplyRelicLockedAsync", f.Player, id);
    }

    private static async Task PlayChipCard(Fixture f, int id, Player to)
    {
        f.Player.Hero.Cards.Add((CardInfo)Invoke(f.Game, "CreateCardInfo", id));
        await f.Game.HandleUseEffectCardAsync(12, new UseEffectCardC2S { CardId = id, TargetIds = { to.Id } }, f.Player.Id);
    }

    private static int ChipCount(Fixture f, string field) =>
        Get<Dictionary<long, int>>(f.Game, field).GetValueOrDefault(f.Player.Id);

    private static async Task ChipRoundRewards()
    {
        using var f = new Fixture(16);
        f.Game.Room.Difficulty = 3;
        var ally = Actor(2, 102, 5, false);
        f.Game.Room.Players.Add(ally);
        await GiveChips(f, 50017, 50026, 50015);
        f.Game.Room.Round = 2;
        await Call(f.Game, "StartRoundAsync");
        var h = f.Player.Hero;
        Require(h.Gold == 0 && h.Cards.Count == 0 && ally.Hero.Gold == 0, "Rewards leaked to round two");
        f.Game.Room.Round = 3;
        await Call(f.Game, "StartRoundAsync");
        Require(h.Gold == 15 && h.Cards.Count == 2 && ally.Hero.Gold == 8 && ally.Hero.Cards.Count == 1, "Round three salary, team bonus or cards");
    }

    private static async Task ChipMovement()
    {
        using var f = new Fixture(16);
        var h = f.Player.Hero;
        await GiveChips(f, 50036, 50054, 50084, 50088);
        h.SkillCds[10201] = 3;
        await Call(f.Game, "OnPlayerMoveDiceRolledLockedAsync", f.Player, 8);
        await Call(f.Game, "OnPlayerMoveDiceRolledLockedAsync", f.Player, 7);
        Require(h.Gold == 8 && ChipCount(f, "_actorSalaryStacks") == 1 && h.SkillCds[10201] == 2 &&
            ChipCount(f, "_actorEnergyStacks") == 6, "Move totals must settle immediately");
        int Speed() => (int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", f.Player);
        int initial = Speed();
        Invoke(f.Game, "OnChipLandingLocked", f.Player, LandType.MoveAgain, new List<HeroAttrEffect>());
        Require(Speed() == initial + 2 && ChipCount(f, "_actorEnergyStacks") == 9, "MoveAgain did not gain speed");
        await Call(f.Game, "OnPlayerMoveDiceRolledLockedAsync", f.Player, 1);
        Require(Speed() == initial && ChipCount(f, "_actorSalaryStacks") == 2, "MoveAgain persisted or double counted");
        await Call(f.Game, "OnPlayerMoveDiceRolledLockedAsync", f.Player, 40);
        Require(ChipCount(f, "_actorEnergyStacks") == 15, "Charge cap");
    }

    private static async Task ChipCardGains()
    {
        using var f = new Fixture();
        var h = f.Player.Hero;
        h.HeroId = 116;
        h.Hp = 3;
        await GiveChips(f, 50027, 50056);
        await f.Game.HandleUseEffectCardAsync(13, new UseEffectCardC2S { UseSkill = true, SkillId = 11601 }, f.Player.Id);
        Require(h.CureNum == 3 && h.Hp == 6 && h.Cards.Count == 3, "Queen temporary cards");
        var fx = new List<HeroAttrEffect> { (HeroAttrEffect)Invoke(f.Game, "BuildCardChangeEffect", f.Player.Id, h) };
        Invoke(f.Game, "ApplyChipCardGains", fx);
        Require(h.CureNum == 3 && h.Hp == 6, "Card snapshot double counted");
    }

    private static async Task ChipGroupTargets()
    {
        using var f = new Fixture(14);
        var a = Actor(2, 102, 6, false);
        var b = Actor(3, 102, 8, false);
        f.Game.Room.Players.Add(a);
        f.Game.Room.Players.Add(b);
        a.Hero.Hp = b.Hero.Hp = 1;
        await GiveChips(f, 50041, 50055, 50030, 50048);
        await PlayChipCard(f, 21006, a);
        Require(a.Hero.CureNum == 2 && b.Hero.CureNum == 2 && f.Player.Hero.CureNum == 4, "Group cure");
        for (int i = 0; i < 3; i++)
            Invoke(f.Game, "OnRelicAfterSkillUsedLocked", f.Player, new List<HeroAttrEffect>(), new List<Player>());
        Require(a.Hero.Attack == 3 && b.Hero.Attack == 3 && f.Player.Hero.Attack == 3, "Trident duplicates");
        Require(f.First.Hero.MarkNum == 6 && f.Second.Hero.MarkNum == 6, "Both fans must apply");
    }

    private static async Task ChipSpray()
    {
        using var f = new Fixture(14);
        await GiveChips(f, 50032, 50047);
        await PlayChipCard(f, 21007, f.First);
        Require(f.First.Hero.MarkNum == 1 && f.Second.Hero.MarkNum == 1 && f.Player.Hero.MarkNum == 0, "Wrong spray targets");
        Require(f.Player.Hero.Cards.Count == 0, "Quiver used a newly applied mark");
    }

    private static async Task ChipQuiverPreMarkOrder()
    {
        // 1) 激光(基础3伤) + 魔法箭袋(50047) 命中 1 层标记怪：先上 1 层标记变 2 层，伤害为 3 + 1(标记易伤) = 4，并复制回手
        using (var f = new Fixture(14))
        {
            await GiveChips(f, 50047);
            f.First.Hero.Hp = f.First.Hero.MaxHp = 20;
            f.First.Hero.MarkNum = 1;
            await PlayChipCard(f, 21012, f.First);
            Require(f.First.Hero.MarkNum == 2, $"Quiver mark count wrong: {f.First.Hero.MarkNum}");
            Require(f.First.Hero.Hp == 16, $"Laser+Quiver expected 4 dmg (hp=16), got hp={f.First.Hero.Hp}");
            Require(f.Player.Hero.Cards.Count == 1 && f.Player.Hero.Cards[0].CardId == 21012, "Quiver did not return laser");
        }
        // 2) 激光 + 魔法箭袋(50047) + 忍术飞镖(50045) 命中 1 层标记怪：先变 2 层，伤害为 3 + 1 + 2 = 6
        using (var f = new Fixture(14))
        {
            await GiveChips(f, 50047, 50045);
            f.First.Hero.Hp = f.First.Hero.MaxHp = 20;
            f.First.Hero.MarkNum = 1;
            await PlayChipCard(f, 21012, f.First);
            Require(f.First.Hero.MarkNum == 2, $"Quiver+Dart mark count wrong: {f.First.Hero.MarkNum}");
            Require(f.First.Hero.Hp == 14, $"Laser+Quiver+Dart expected 6 dmg (hp=14), got hp={f.First.Hero.Hp}");
            Require(f.Player.Hero.Cards.Count == 1 && f.Player.Hero.Cards[0].CardId == 21012, "Quiver+Dart did not return laser");
        }
        // 3) 凛(121) 活体书页(20031) + 魔法箭袋(50047) + 忍术飞镖(50045) 命中 1 层标记怪：
        //    箭袋先 +1 -> 2 层，书页打 2(基础) + 1(标记易伤) + 2(飞镖2层) = 5 伤，书页再 +1 -> 3 层并当场触发出牌上限 +1
        using (var f = new Fixture(14))
        {
            f.Player.Hero.HeroId = 121;
            await GiveChips(f, 50047, 50045);
            f.First.Hero.Hp = f.First.Hero.MaxHp = 20;
            f.First.Hero.MarkNum = 1;
            int beforeMax = f.Player.Hero.UseCardMaxNum;
            await PlayChipCard(f, 20031, f.First);
            Require(f.First.Hero.MarkNum == 3, $"Rin+Quiver expected 3 marks, got {f.First.Hero.MarkNum}");
            Require(f.First.Hero.Hp == 15, $"Rin+Quiver+Dart expected 5 dmg (hp=15), got hp={f.First.Hero.Hp}");
            Require(f.Player.Hero.UseCardMaxNum == beforeMax + 1,
                $"Rin+Quiver expected +1 card play ({beforeMax + 1}), got {f.Player.Hero.UseCardMaxNum}");
            Require(f.Player.Hero.Cards.Count == 1 && f.Player.Hero.Cards[0].CardId == 20031, "Quiver did not return 20031");
        }
    }

    private static async Task ChipRebirth()
    {
        using var f = new Fixture();
        await GiveChips(f, 50074, 50063);
        var h = f.Player.Hero;
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 10, new List<HeroAttrEffect>());
        Require(h.Hp == 0 && h.MaxHp == 11 && h.Attack == 3 && h.Defense == 2, "Death bonus missing");
        Require(!(bool)await (Task<bool>)Invoke(f.Game, "CheckVictoryLockedAsync"), "Watch owner lost before revival");
        f.Game.Room.Round++;
        await Call(f.Game, "StartRoundAsync");
        Require(h.Hp == 11 && h.SelectRelics.TryGetValue(50074, out bool watchActive) && !watchActive && h.SelectRelics.ContainsKey(50080) &&
            Get<bool>(f.Game, "_timeWatchFreezeMonstersThisRound"), "Watch replacement");
        Require(f.Sink.Pushes.OfType<SyncRelicsS2C>().Last().SelectRelics.ContainsKey(50080), "Broken watch sync");
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 11, new List<HeroAttrEffect>());
        await Call(f.Game, "ReviveWithWatchAsync", f.Player, new List<HeroAttrEffect>());
        Require(h.Hp == 0 && h.MaxHp == 12, "Watch triggered twice");
    }

    private static async Task ChipChoice()
    {
        using var f = new Fixture(12);
        var h = f.Player.Hero;
        await GiveChips(f, 50083);
        for (int i = 0; i < 3; i++) Invoke(f.Game, "OnRelicTurnEndLocked", f.Player, new List<HeroAttrEffect>());
        Require(Status(f.Player, 5008301)?.Progress == 0 && Status(f.Player, 5008301)?.UseTime == 3, "Loop relic buff should remain at 0/3");
        await Call(f.Game, "StartCurrentPlayerTurnAsync");
        Require(PendingCommand(f.Game) == CmdIds.SelectRelicC2S && h.SelectRelics.Count == 1, "Expected a selection");
        await f.Game.HandleSelectRelicAsync(20, new SelectRelicC2S { IsReroll = true }, f.Player.Id);
        var offers = Get<List<int>>(f.Game, "_currentRelicOffers");
        Require(h.ReRollNum == 2 && offers.Count == 3, "Free reroll");
        int id = offers[1];
        await f.Game.HandleSelectRelicAsync(21, new SelectRelicC2S { Idx = 1 }, f.Player.Id);
        Require(h.SelectRelics.ContainsKey(id) && Get<int>(f.Game, "_currentTurnIndex") == 0 &&
            PendingCommand(f.Game) is CmdIds.UseEffectCardC2S or CmdIds.ThrowDiceC2S, "Did not resume action");
        await f.Game.HandleSelectRelicAsync(22, new SelectRelicC2S { Relics = { 50001 } }, f.Player.Id);
        Require(h.SelectRelics.Count == 2, "Repeated choice accepted");
    }

    private static async Task ChipDamage()
    {
        using var f = new Fixture();
        await GiveChips(f, 50082, 50086, 50053, 50060, 50090);
        var fx = new List<HeroAttrEffect>();
        var h = f.Player.Hero;
        h.Hp = 5;
        Require(ChipCount(f, "_actorEnergyStacks") == 0, "Premature charge");
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 3, fx);
        Require(h.Hp == 3 && h.Attack == 5 && ChipCount(f, "_actorEnergyStacks") == 1, "Event not reduced exactly once");
        Invoke(f.Game, "OnRelicTurnStartLocked", f.Player, fx);
        Require(h.Attack == 2 && ChipCount(f, "_actorEnergyStacks") == 6, "Expiry and charge");
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 5, fx);
        Require(h.Hp == 3 && h.Attack == 2 && ChipCount(f, "_actorEnergyStacks") == 0, "Airbag failed on excess damage");
        Invoke(f.Game, "AddEnergyStacksLocked", f.Player, 6, fx);
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 4, fx);
        Require(h.Hp == 0 && ChipCount(f, "_actorEnergyStacks") >= 6, "Airbag consumed charge on exact HP");
    }

    private static async Task ChipMonsterStatuses()
    {
        using var f = new Fixture();
        var fx = new List<HeroAttrEffect>();
        await GiveChips(f, 50062, 50068);
        async Task Cast(int hero)
        {
            f.First.Hero.HeroId = hero;
            Get<Dictionary<long, int>>(f.Game, "_monsterSkillCd")[f.First.Id] = 0;
            await Call(f.Game, "TryCastMonsterActiveSkillLockedAsync", f.First);
        }
        await Cast(1033);
        Require(Status(f.Player, 10009)?.Progress == 4, "Modification bonus");
        await PlayChipCard(f, 21015, f.Player);
        Require(Status(f.Player, 10009)?.Progress == 7, "Candy modification bonus");
        var a = Actor(2, 102, 5, false);
        f.Game.Room.Players.Add(a);
        await Cast(1048);
        Require(Status(f.Player, 10470101) != null && Status(a, 10470101) != null, "Link skill");
        int before = f.Player.Hero.Attack;
        a.Hero.NodeId = f.Player.Hero.NodeId;
        a.Hero.Hp = 5;
        Invoke(f.Game, "ResolveLinkContact", f.Player, fx);
        Invoke(f.Game, "ResolveLinkContact", f.Player, fx);
        Require(f.Player.Hero.Attack == before + 1 && a.Hero.Hp == 7 && Status(a, 10470101) == null, "Link removal");
    }

    private static async Task ChipCannon()
    {
        using var f = new Fixture(14);
        await GiveChips(f, 50037, 50072, 50091);
        Invoke(f.Game, "AddEnergyStacksLocked", f.Player, 4, new List<HeroAttrEffect>());
        f.First.Hero.Hp = 3;
        f.First.Hero.CanCounter = false;
        f.First.Hero.MonsterType = Hero.Types.MonsterType.PveEliteMonster;
        await Call(f.Game, "StartFightLockedAsync", f.Player, f.First, false, false, 0);
        await f.Game.HandleBattleThrowDiceAsync(11, new BattleThrowDiceC2S { DevPoint = 1 }, f.Player.Id);
        await f.Game.HandleBattleChoiceAsync(12, new BattleChoiceC2S { DevPoint = 2 }, f.First.Id);
        await Until(() => ChipCount(f, "_playerKills") == 1 && f.Second.Hero.Hp < 10, "Cannon primary kill");
        Console.WriteLine($"PANEL cannon second={f.Second.Hero.Hp} attack={f.Player.Hero.Attack}");
        Require(f.First.Hero.Hp == 0 && f.Second.Hero.Hp == 6 && f.Player.Hero.Attack == 7 &&
            f.Sink.Pushes.OfType<BattleS2C>().First().Battle.Attacker.InitAtk == 6 &&
            ChipCount(f, "_actorMindStacks") == 4, "Cannon kill rewards");
    }

    private static async Task ChipVendor()
    {
        using var f = new Fixture();
        await GiveChips(f, 50064);
        f.Player.Hero.Gold = 3;
        await Call(f.Game, "TriggerVendorLandLockedAsync", f.Player, new MapNodeData { Id = 1 });
        Require(Get<int>(f.Game, "_pendingVendorPrice") == 3 && PendingCommand(f.Game) == CmdIds.VendorBuyCardC2S,
            "Vendor quote");
        await f.Game.HandleVendorBuyCardAsync(1, new VendorBuyCardC2S { IsBuy = true }, f.Player.Id);
        Require(f.Player.Hero.Gold == 0 && f.Player.Hero.Cards.Single().CardId is 21014 or 21015 or 21016, "Vendor sale");
    }

    private static async Task ChipFeather()
    {
        using var f = new Fixture();
        await GiveChips(f, 50067);
        for (int i = 0; i < 3; i++)
            await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, new UseEffectCardC2S { CardId = 21020 }, false, false);
        Require(f.Player.Hero.SelectRelics.Count == 2 && f.Sink.Pushes.OfType<SyncRelicsS2C>().Last().SelectRelics.Count == 2,
            "Feather did not sync");
    }

    private static async Task ChipRoundExpiry()
    {
        using var f = new Fixture();
        await GiveChips(f, 50049, 50070, 50087);
        var fx = new List<HeroAttrEffect>();
        var h = f.Player.Hero;
        f.First.Hero.HeroId = 1023;
        Invoke(f.Game, "ComputeRelicBattleStartBonusesLocked", f.Player, f.First, false, fx);
        Invoke(f.Game, "OnRelicAfterSkillUsedLocked", f.Player, fx, new List<Player>());
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", f.Player.Id);
        Require(h.Attack == 9 && h.Defense == 2 && DirectDamage(f, 4) == 3, "Round buffs expired at turn end");
        Invoke(f.Game, "ExpireRoundChips", fx);
        Require(h.Attack == 3 && h.Defense == 1 && DirectDamage(f, 4) == 4, "Round buffs persisted");
    }

    private static async Task ChipCurse()
    {
        using var f = new Fixture(10);
        f.Game.Room.Difficulty = 3;
        await GiveChips(f, 50038);
        var fx = new List<HeroAttrEffect>();
        f.First.Hero.HeroId = 1009;
        Invoke(f.Game, "OnRelicBattleStrikeResolvedLocked", f.First, f.Player, 1, false, false, fx, new List<Player>());
        f.Second.Hero.HeroId = 1010;
        Get<Dictionary<long, int>>(f.Game, "_monsterSkillCd")[f.Second.Id] = 0;
        await Call(f.Game, "TryCastMonsterActiveSkillLockedAsync", f.Second);
        (int, int, bool) Fight(Player a, Player b) =>
            ((int, int, bool))Invoke(f.Game, "ComputeRelicBattleStartBonusesLocked", a, b, false, fx);
        int strike = Fight(f.Player, f.First).Item1;
        int guard = Fight(f.First, f.Player).Item2;
        Require(f.Player.Hero.Attack + strike == 2 + 5 && f.Player.Hero.Defense + guard == 1 + 3 &&
            strike == 0 && guard == 0, "Curse and poison stacking on panel and in battle");
        await PlayChipCard(f, 21019, f.First);
        Require(Status(f.Player, 10091202) == null && Status(f.Player, 10081102) == null, "Curse cleansing");
        await GiveChips(f, 50037);
        Require(!(bool)Invoke(f.Game, "RemoveBuffByIdLocked", f.Player, 10091202, fx), "Permanent curse removed");
    }
}
