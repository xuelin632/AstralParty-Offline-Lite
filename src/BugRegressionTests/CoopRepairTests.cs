using System.Reflection;
using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    // These probes use the existing public handlers or pre-existing internal entry points so
    // that the same test binary can be run against the published 1.1.20-lan.1 assembly.
    private static IEnumerable<(string Name, Func<Task> Run)> CoopRepairCases()
    {
        yield return ("CoopFix M02 ordinary ally is not a chain skill", NormalAllyNoChain);
        yield return ("CoopFix A29 four players, reroll, stale reply, arbitrary order", BatchChoices);
        yield return ("CoopFix A29 mixed bots and timeouts", BatchTimeout);
        yield return ("CoopFix A07 library choices gate next mission", LibraryTwoRewards);
        yield return ("CoopFix U14 library death paid exactly once", LibraryDeathOnce);
        yield return ("CoopFix A24 ninth regular card at personal end", OwnerEndOnly);
        yield return ("CoopFix A25 outside-turn page cannot interrupt", RewardSeatOrder);
        yield return ("CoopFix C13 combat UID stays distinct from face", () => CombatConfirmation(true, 3, 2));
        foreach (int id in new[] { 20008, 20029, 20031, 21001, 21007, 21009, 21012, 21013, 21033, 21034 })
            yield return ($"CoopFix C01 C02 C09 range and target {id}", () => ValidateAim(id));
        yield return ("CoopFix C08 overkill packet vs actual damage", OverkillPacket);
        yield return ("CoopFix C04 C12 Papara half HP and donut", VirtualHalf);
        yield return ("CoopFix C05 Jill heals per ingredient", MixThree);
        yield return ("CoopFix C06 C07 candy overflow and echo", CandyGift);
        foreach (int id in new[] { 118, 126, 308 })
            yield return ($"CoopFix C11 tied flower gifts {id}", () => FlowerGrants(id));
        foreach (int id in new[] { 1023, 1024 })
            yield return ($"CoopFix T01 library teapot {id} paid once", () => SingleTeapotReward(id));
        foreach (int key in new[] { 82010, 8201201, 8201202, 8300101, 8300102, 8300201, 8300202, 8300301 })
            yield return ($"CoopFix A03 A04 A15 active objectives {key}", () => ActiveObjectives(key));
        foreach (int id in new[] { 321040, 321430, 321530 })
            yield return ($"CoopFix A14 deadline and HP {id}", () => Deadline(id));
        yield return ("CoopFix A05 objective publishes count first", DelayedMission);
        yield return ("CoopFix A06 forest mission order", ForestTaskOrder);
        yield return ("CoopFix A08 scale reward before HP change", ScaleOrder);
        yield return ("CoopFix M06 full-hand first star gum", FirstStarCandy);
        yield return ("CoopFix T02 forest sword drop before cap", SwordDrop);
        foreach (int skill in new[] { 106701, 106702, 107001, 102201, 107601 })
            yield return ($"CoopFix M07 cast before movement {skill}", () => LibraryNotice(skill));
        foreach (int kind in new[] { 1073, 1070 })
            yield return ($"CoopFix M08 M09 empty cast cooldown {kind}", () => EmptyCooldown(kind));
        yield return ("CoopFix M10 speed sources stack and expire", StackSpeed);
        foreach (int kind in new[] { 1004, 1011 })
            yield return ($"CoopFix R06 dormant start only {kind}", () => DormantNotice(kind));
        yield return ("CoopFix C03 shield is not a dodge", ShieldedMiss);
        yield return ("CoopFix C10 fang updates the active strike", FangDefense);
        yield return ("CoopFix R01 tea taunt overrides heading", TauntStep);
        yield return ("CoopFix R02 independent throw headings", ThrowHeadings);
        yield return ("CoopFix R03 pull shows every junction exit", PullToFork);
        yield return ("CoopFix R04 tile zero and invalid shadow UID", ShadowZero);
        yield return ("CoopFix R05 full knockdown patrol without challenge", PatrolAfterWipe);
        yield return ("CoopFix U09 path beats absent scalar at fork zero", PathOverZero);
        yield return ("CoopFix U15 paths before settlement", ArrivalOrder);
        yield return ("CoopFix M03 plant quote payment stale selection", PlantPurchaseFlow);
        yield return ("CoopFix M04 plant decline unaffordable and timeout", PlantCancel);
        yield return ("CoopFix M05 vendor transit buy and decline", VendorTransit);
        yield return ("CoopFix M05 vendor after monster on same tile", VendorAfterEncounter);
        yield return ("CoopFix U03 sync remaining not original roll", ProjectSteps);
        yield return ("CoopFix E01 shop free card at cap", ShopGift);
        yield return ("CoopFix E02 same-pool draw pairs", DrawPair);
        yield return ("CoopFix E03 gourd crossing and landing", GourdStay);
        foreach (int id in new[] { 107, 108, 110, 113, 114, 115, 118, 121, 123, 126, 303 })
            yield return ($"CoopFix A16-A27 full hand hero {id}", () => FullHandGrant(id));
        foreach (int id in new[] { 30014, 30019, 30201 })
            yield return ($"CoopFix A22 full hand event {id}", () => FullEvent(id));
        yield return ("CoopFix A20 share and third-card copy", ShareAndCopy);
        yield return ("CoopFix A21 excess hand can still play", ExcessEffect);
        yield return ("CoopFix A29 legacy duplicate across missions", LegacyChoice);
        yield return ("CoopFix A24 versus mode retains its own cap", VersusCap);
    }

    private static MapMission ReadyObjective(GameRoom g, int id)
    {
        var mission = new MapMission { MissionId = id, MissionState = MapMission.Types.State.Accept };
        mission.Targets.Add(new MapMissionTarget { TargetType = MapMissionTarget.Types.Type.KillMonster, TargetNum = 0 });
        g.Room.MapMissions.Add(mission);
        return mission;
    }

    private static async Task WaitForPatrol(Func<bool> done)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!done()) await Task.Delay(20, timer.Token);
    }

    private static async Task CheckOwnerOverflow(Fixture f, Player owner)
    {
        var g = f.Game;
        Set(g, "_currentTurnIndex", g.Room.Players.IndexOf(owner));
        await Call(g, "EndCurrentTurnLockedAsync");
        Require(PendingCommand(g) == CmdIds.AbandonCardC2S && Get<long>(Value(g, "_pending"), "PlayerId") == owner.Id,
            "Only the owner must discard at turn end.");
    }

    private static party.model.Action[] LastRelicPrompt(Fixture f) =>
        f.Sink.Pushes.OfType<PredictActionS2C>().Last(x => x.Actions.Any(a => a.Id == CmdIds.SelectRelicC2S))
            .Actions.Where(x => x.Id == CmdIds.SelectRelicC2S).ToArray();

    private static Task NormalAllyNoChain()
    {
        using var f = F(102);
        var ally = Add(f, 103, 1);
        foreach (int tile in new[] { 1, 2, 3 })
        {
            ally.Hero.NodeId = tile;
            var hit = ((long, int))Invoke(f.Game, "TryResolvePveChainAttackLocked", f.Player, f.First, 1);
            Require(hit == (0L, 0), $"ordinary ally added {hit.Item2} damage at tile {tile}");
        }
        return Task.CompletedTask;
    }

    private static async Task OwnerEndOnly()
    {
        using var f = F(102);
        FillHand(f, f.Player);
        Card(f, f.Player, 20031);
        Card(f, f.Player, 20029);
        f.Player.Hero.Cards.Last().IsTemp = true;
        await CheckOwnerOverflow(f, f.Player);
        var id = f.Player.Hero.Cards[0].UniqueId;
        await f.Game.HandleAbandonCardAsync(11, new AbandonCardC2S { CardUniqueIds = { id } }, f.Player.Id);
        Require(f.Player.Hero.Cards.All(x => x.UniqueId != id) && f.Player.Hero.Cards.Count(x => !x.IsTemp) == 8 &&
            Get<int>(f.Game, "_currentTurnIndex") == 1, "discard skipped, counted temporary cards or ran twice");
    }

    private static async Task LibraryDeathOnce()
    {
        using var f = new Fixture();
        InitMap(f, 82016, 3);
        var g = f.Game;
        int before = g.Room.GameProgress;
        Set(g, "_libPendingDeathProgressDelta", 1);
        await Call(g, "CheckVictoryLockedAsync");
        await Call(g, "CheckVictoryLockedAsync");
        Require(g.Room.GameProgress == before + 1 && Get<int>(g, "_libPendingDeathProgressDelta") == 0,
            $"death should settle once before victory, {before} -> {g.Room.GameProgress}");
    }

    private static async Task LibraryTwoRewards()
    {
        using var f = new Fixture();
        var g = f.Game;
        g.Room.MapId = 82016;
        g.Room.UpgradePlan = 4;
        g.Room.GameProgress = 5;
        ReadyObjective(g, 321110);
        var second = ReadyObjective(g, 321130);
        await Call(g, "TryRunLibrary82016RoundEndBeforeNextRoundLockedAsync");
        Require(g.Room.GameProgress == 5 && second.MissionState == MapMission.Types.State.Accept,
            "guard reward or rewind before the previous choice");
        await g.HandleSelectRelicAsync(1, new SelectRelicC2S(), f.Player.Id);
        Require(g.Room.Round == 1 && g.Room.GameProgress == 4 && second.MissionState == MapMission.Types.State.Complete &&
            SelectRelicC2S.Parser.ParseFrom(LastRelicPrompt(f).Single().Data).Lv == 3, "next reward not opened once");
    }

    private static async Task BatchChoices()
    {
        using var f = new Fixture();
        var g = f.Game;
        g.Room.MapId = 82007;
        g.Room.UpgradePlan = 4;
        var seats = new[] { f.Player, Add(f, 106, 2), Add(f, 121, 3), Add(f, 127, 4) };
        for (int i = 0; i < seats.Length; i++) seats[i].Slot = i;
        await Call(g, "GrantRoundMissionRelicsLockedAsync", 320020, 1);
        var before = LastRelicPrompt(f);
        Require(before.Length == 4 && before.Select(a => a.Sn).Distinct().Count() == 4, $"expected four tickets, got {before.Length}");
        party.model.Action GetFor(Player player) => LastRelicPrompt(f).Single(a => a.PlayerId == player.Id);
        var reroller = seats[3];
        var previous = GetFor(reroller);
        reroller.Hero.ReRollNum = 1;
        await g.HandleSelectRelicAsync(11, new SelectRelicC2S { IsReroll = true, Info = new ActionInfo { Sn = previous.Sn } }, reroller.Id);
        Require(previous.Sn != GetFor(reroller).Sn && reroller.Hero.ReRollNum == 0 &&
            before.Take(3).All(x => GetFor(seats.Single(s => s.Id == x.PlayerId)).Equals(x)), "reroll disturbed another seat");
        await g.HandleSelectRelicAsync(12, new SelectRelicC2S { Info = new ActionInfo { Sn = previous.Sn } }, reroller.Id);
        await g.HandleSelectRelicAsync(13, new SelectRelicC2S { Idx = 3 }, reroller.Id);
        await g.HandleSelectRelicAsync(14, new SelectRelicC2S { Relics = { -1 } }, reroller.Id);
        Require(reroller.Hero.SelectRelics.Count == 0 &&
            f.Sink.Frames.Count(x => x.UpSn is >= 12 and <= 14 && x.Error != 0) == 3 &&
            LastRelicPrompt(f).Single().PlayerId == reroller.Id, "stale choice was accepted or resent to other seats");
        int n = 0;
        foreach (int slot in new[] { 3, 0, 2, 1 })
        {
            var player = seats[slot];
            var ticket = GetFor(player);
            int pick = SelectRelicC2S.Parser.ParseFrom(ticket.Data).Relics[0];
            await g.HandleSelectRelicAsync(20 + n++, new SelectRelicC2S { Info = new ActionInfo { Sn = ticket.Sn } }, player.Id);
            Require(player.Hero.SelectRelics.ContainsKey(pick) && player.Hero.SelectRelics.Count == 1, $"wrong grant to {slot + 1}");
            if (n == 4) break;
            await g.HandleSelectRelicAsync(50 + n, new SelectRelicC2S { Info = new ActionInfo { Sn = ticket.Sn } }, player.Id);
            Require(g.Room.Round == 1 && LastRelicPrompt(f).Length == 4 - n && player.Hero.SelectRelics.Count == 1, "duplicate or early resume");
        }
        Require(g.Room.Round == 2 && PendingCommand(g) != CmdIds.SelectRelicC2S, "round should resume exactly once");
    }

    private static async Task BatchTimeout()
    {
        using var f = new Fixture();
        var g = f.Game;
        g.Room.MapId = 82007;
        g.Room.UpgradePlan = 4;
        var other = Add(f, 121, 3);
        var bot = Add(f, 106, 2);
        bot.IsBot = true;
        await Call(g, "GrantRoundMissionRelicsLockedAsync", 320020, 1);
        var prompts = LastRelicPrompt(f);
        Require(prompts.Length == 2 && bot.Hero.SelectRelics.Count == 1, "human/bot split");
        var last = prompts.Single(a => a.PlayerId == other.Id);
        await Call(g, "TryBotDecisionAsync", last);
        await Call(g, "TryBotDecisionAsync", last);
        Require(other.Hero.SelectRelics.Count == 1 && !other.IsBot && bot.Hero.SelectRelics.Count == 1 &&
            g.Room.Round == 1 && LastRelicPrompt(f).Single().PlayerId == f.Player.Id, "timeout did not keep other player pending");
        await Call(g, "TryBotDecisionAsync", prompts.First(a => a.PlayerId == f.Player.Id));
        Require(g.Room.Round == 2 && f.Player.Hero.SelectRelics.Count == 1, "failed to close after timeout");
    }

    private static Task PayCard(Fixture f, Player who, int id, Player target)
    {
        Card(f, who, id);
        return Call(f.Game, "ResolveEffectCardLockedAsync", who,
            new UseEffectCardC2S { CardId = id, TargetIds = { target.Id } }, false, false);
    }

    private static async Task ValidateAim(int id)
    {
        foreach (int bonus in new[] { 0, 3 })
        {
            using var f = new Fixture(26);
            var p = f.Player;
            var ally = Add(f, 102, 1);
            f.Game.Room.MapId = 82016;
            f.Game.Room.Difficulty = 3;
            var target = id is 20008 or 21033 ? ally : f.First;
            if (id == 21034) target.Hero.HeroId = 1069;
            var req = new UseEffectCardC2S { CardId = id, TargetIds = { target.Id } };
            if (bonus > 0) await Call(f.Game, "GrantAndApplyRelicLockedAsync", p, 50066);
            Require(p.Hero.CardDistance == bonus, "bad test range");
            int distance = _configs.Card.InfoDict[id].Params[0] + bonus;
            bool Valid() => (bool)Invoke(f.Game, "ValidateSpecialCardTarget", p, req);
            target.Hero.NodeId = 1 + distance;
            Require(Valid(), $"rejected valid edge +{bonus}");
            target.Hero.NodeId++;
            bool menu = Valid();
            int atk = target.Hero.Attack, hp = target.Hero.Hp;
            Card(f, p, id);
            int uid = p.Hero.Cards.Single().UniqueId;
            await Call(f.Game, "ResolveEffectCardLockedAsync", p, req, false, false);
            Require(!menu && p.Hero.Cards.Any(c => c.UniqueId == uid) && target.Hero.Attack == atk &&
                target.Hero.Hp == hp && p.Hero.NodeId == 1, $"out-of-range menu or payment at {distance + 1} tiles");
            target.Hero.NodeId--;
            req.TargetIds.Add(target.Id);
            Require(!Valid(), "duplicate target accepted");
            req.TargetIds.RemoveAt(1);
            if (id != 21034)
            {
                req.TargetNodeIds.Add(1);
                Require(!Valid(), "mixed tile and actor targets accepted");
                req.TargetNodeIds.Clear();
                req.TargetIds[0] = target == ally ? f.First.Id : ally.Id;
                Require(!Valid(), "wrong side accepted");
                req.TargetIds[0] = target.Id;
            }
            await Call(f.Game, "ResolveEffectCardLockedAsync", p, req, false, false);
            Require(!p.Hero.Cards.Any(c => c.UniqueId == uid), $"valid edge refused +{bonus}");
        }
    }

    private static async Task OverkillPacket()
    {
        foreach (int hp in new[] { 2, 6, 9 })
        {
            using var f = F(115);
            var g = f.Game;
            f.First.Hero.HeroId = 1069;
            f.First.Hero.Hp = hp;
            await PayCard(f, f.Player, 21001, f.First);
            var h = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas)
                .First(x => x.PlayerId == f.First.Id && x.Hp != null).Hp;
            Require(h.ChangeHp == -6 && h.RealChangeHp == -6 && h.CurrHp == Math.Max(0, hp - 6),
                $"railgun vs HP {hp}: packet {h.ChangeHp}/{h.RealChangeHp}, left {h.CurrHp}");
            Require(Get<Dictionary<long,int>>(g, "_playerDamage").GetValueOrDefault(f.Player.Id) == Math.Min(6, hp),
                "excess damage entered statistics");
        }
    }

    private static async Task VirtualHalf()
    {
        using var f = F(106, 10601);
        var p = f.Player;
        var g = f.Game;
        p.Hero.MaxHp = 20;
        p.Hero.Hp = 13;
        var other = Add(f, 102, 2);
        await Call(g, "GrantAndApplyRelicLockedAsync", p, 50024);
        await Call(g, "GrantAndApplyRelicLockedAsync", p, 50082);
        int initial = p.Hero.Attack;
        await Cast(f);
        Require(p.Hero.Attack == initial + 15 && (int)Invoke(g, "ApplyDirectDamageModsLocked", p, 4,
            new List<HeroAttrEffect>()) == 3, $"virtual-half attack delta {p.Hero.Attack - initial}");
        await PayCard(f, other, 21033, p);
        Require(p.Hero.Hp == 18, $"donut should heal five, got {p.Hero.Hp - 13}");
        await Call(g, "ProcessTurnStartBuffsLockedAsync", p);
        Require(p.Hero.Attack == initial && (int)Invoke(g, "ApplyDirectDamageModsLocked", p, 4,
            new List<HeroAttrEffect>()) == 4, "expired virtual half still active");
    }

    private static async Task MixThree()
    {
        using var f = F(303);
        f.Game.Room.MapId = 82015;
        var t = Add(f, 104, 2);
        Invoke(f.Game, "BurnFeathers", t, 4, new List<HeroAttrEffect>());
        int atk = t.Hero.Attack;
        for (int i = 0; i < 3; i++) Card(f, f.Player, 20014);
        var request = new UseEffectCardC2S { UseSkill = true, SkillId = 30302, TargetIds = { t.Id } };
        request.CardUniqueIds.AddRange(f.Player.Hero.Cards.Select(c => c.UniqueId));
        await f.Game.HandleUseEffectCardAsync(44, request, f.Player.Id);
        Require(t.Hero.Hp == t.Hero.MaxHp && t.Hero.Attack == atk + 3 && Buff(t, 10490101) == 1,
            $"expected 3 heal triggers, got +{t.Hero.Attack - atk} ATK, stacks {Buff(t, 10490101)}");
    }

    private static async Task CandyGift()
    {
        using var f = F(308);
        f.Game.Room.MapId = 82014;
        var recipient = Add(f, 104, 2, 8);
        await Call(f.Game, "InitHero307And308PassivesOnMatchStartLocked");
        await PayCard(f, f.Player, 21016, recipient);
        Require(recipient.Hero.Cards.Count == 11 && f.Player.Hero.Cards.Count == 3 &&
            Cards(recipient).Skip(8).SequenceEqual(Cards(f.Player)), $"recipient {recipient.Hero.Cards.Count}, copies {f.Player.Hero.Cards.Count}");
        Require(f.Game.Room.Players.SelectMany(p => p.Hero.Cards).Select(c => c.UniqueId).Distinct().Count() == 14,
            "copy reused a hand UID");
        await CheckOwnerOverflow(f, recipient);
    }

    private static async Task FlowerGrants(int id)
    {
        using var f = F(102);
        var p = Add(f, id, 2);
        Add(f, 110, 4);
        Add(f, 115, 5);
        var g = f.Game;
        await Call(g, "InitHero307And308PassivesOnMatchStartLocked");
        await Call(g, "GrantAndApplyRelicLockedAsync", p, 50101);
        var fx = new List<HeroAttrEffect>();
        Invoke(g, "OnRelicTurnStartLocked", p, fx);
        Require(g.Room.Players.All(a => a.Hero.Cards.Count == (id == 308 && a == p ? 4 : 1)), "tie was not snapshotted");
        if (id == 118) Require(p.Hero.SalaryNum == 3 && f.Player.Hero.SalaryNum == 1, "recipient or donor salary missing");
        if (id == 126) Require(Buff(p, 1261201) > 0 || Status(p, 1261204) != null, "grants did not advance awakening");
    }

    private static async Task SingleTeapotReward(int id)
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82016;
        g.Room.Difficulty = 3;
        var pot = (Player)Invoke(g, "CreateMonsterActor", id, 2);
        g.Room.Monsters.Add(pot);
        var p = f.Player;
        p.Hero.Hp = 5;
        pot.Hero.Hp = 0;
        await Call(g, "OnMonsterKilledInPveLockedAsync", p, pot);
        Require(p.Hero.Hp == (id == 1023 ? 7 : 5) && p.Hero.Cards.Count == (id == 1024 ? 1 : 0),
            $"one callback: HP {p.Hero.Hp}, hand {p.Hero.Cards.Count}");
        await Call(g, "OnMonsterKilledInPveLockedAsync", p, pot);
        Require(p.Hero.Hp == (id == 1023 ? 7 : 5) && p.Hero.Cards.Count == (id == 1024 ? 1 : 0),
            $"after repeated callback: HP {p.Hero.Hp}, hand {p.Hero.Cards.Count}");
    }

    private static Player RepairMonster(Fixture f, int id, int tile)
    {
        f.Game.Room.Monsters.Remove(f.First);
        f.Game.Room.Monsters.Remove(f.Second);
        var m = (Player)Invoke(f.Game, "CreateMonsterActor", id, tile);
        f.Game.Room.Monsters.Add(m);
        return m;
    }

    private static Task ActiveObjectives(int key)
    {
        using var f = new Fixture();
        InitMap(f, key, 3);
        int count = f.Game.Room.MapMissions.Count(x => x.MissionState == MapMission.Types.State.Accept);
        int min = key switch { 8300301 => 5, >= 8300101 => 4, _ => 3 };
        Require(count >= min, $"config {key} has only {count} active objectives, expected at least {min}");
        return Task.CompletedTask;
    }

    private static MapMission Objective(GameRoom g, int id)
    {
        var m = (MapMission)Invoke(g, "BuildMapMissionFromConfig", id);
        g.Room.MapMissions.Add(m);
        return m;
    }

    private static async Task Deadline(int id)
    {
        foreach (int round in new[] { 6, 7, 8 })
        foreach (int gap in new[] { -1, 0, 1 })
        {
            using var f = F(102);
            var g = f.Game;
            g.Room.MapId = id == 321040 ? 82010 : 82012;
            g.Room.Difficulty = 4;
            g.Room.Round = round;
            g.Room.UpgradePlan = 4;
            var m = Objective(g, id);
            var hp = m.Targets.SingleOrDefault(x => x.TargetType == MapMissionTarget.Types.Type.BossHpChanged);
            Require(hp?.TargetId.Count == 3 && m.Targets.Any(x => x.TargetType == MapMissionTarget.Types.Type.GameRoundRange),
                $"misclassified as {string.Join(",", m.Targets.Select(t => t.TargetType))}");
            var boss = RepairMonster(f, hp.TargetId[0], 3);
            boss.Hero.Hp = hp.TargetId[2] + gap;
            await Call(g, "OfferRoundMissionRewardsLockedAsync");
            var expected = round > 7 && id == 321040 ? MapMission.Types.State.Failed :
                round <= 7 && gap < 0 ? MapMission.Types.State.Complete : MapMission.Types.State.Accept;
            if (id != 321040 && round >= 7 && expected == MapMission.Types.State.Accept)
                Require(m.Targets.All(t => t.TargetNum == 1), "expired Academy objective must remain unmet");
            Require(m.MissionState == expected, $"{id}, round {round}, delta {gap}: {m.MissionState}, expected {expected}");
        }
    }

    private static async Task DelayedMission()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82017;
        g.Room.GameProgress = g.Room.GameMaxProgress = 7;
        g.Room.Difficulty = 3;
        var m = Objective(g, 321230);
        var t = m.Targets.First();
        t.TargetNum = 1;
        var enemy = RepairMonster(f, t.TargetId[0], 2);
        enemy.Hero.Hp = 0;
        await Call(g, "OnMonsterKilledInPveLockedAsync", f.Player, enemy);
        Require(t.TargetNum == 0 && m.MissionState == MapMission.Types.State.Accept && g.Room.GameProgress == 7,
            $"early completion: {m.MissionState}, progress {g.Room.GameProgress}");
        await Call(g, "OfferRoundMissionRewardsLockedAsync");
        Require(m.MissionState == MapMission.Types.State.Complete && g.Room.GameProgress == 6 && g.Room.GameMaxProgress == 7,
            "missing or repeated rewind");
    }

    private static async Task ForestTaskOrder()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82017;
        g.Room.Difficulty = 3;
        var a = Objective(g, 321220);
        var b = Objective(g, 321250);
        a.Targets[0].TargetNum = b.Targets[0].TargetNum = 1;
        Invoke(g, "AdvanceNonKillMissionsLocked", MapMissionTarget.Types.Type.BuildBuilding, 1, f.Player.Id);
        var bear = RepairMonster(f, 1073, 2);
        bear.Hero.Hp = 0;
        await Call(g, "OnMonsterKilledInPveLockedAsync", f.Player, bear);
        await Call(g, "OfferRoundMissionRewardsLockedAsync");
        int[] Complete() => f.Sink.Pushes.OfType<MapMissionNotifyS2C>()
            .Where(e => e.Mission.MissionState == MapMission.Types.State.Complete).Select(e => e.Mission.MissionId).ToArray();
        Require(Complete().SequenceEqual(new[] { 321220 }), $"first completions: {string.Join(",", Complete())}");
        await g.HandleSelectRelicAsync(1, new SelectRelicC2S(), f.Player.Id);
        Require(Complete().SequenceEqual(new[] { 321220, 321250 }) && g.Room.Round == 1, "second objective skipped");
    }

    private static async Task ScaleOrder()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82013;
        g.Room.CampId = 2026;
        g.Room.Difficulty = 3;
        Add(f, 106, 2);
        Add(f, 121, 3);
        Add(f, 127, 4);
        var job = Objective(g, 320570);
        var boss = RepairMonster(f, 1027, 3);
        Invoke(g, "PutHeroStatus", boss, 10271101, 102711, 11, 0, new List<HeroAttrEffect>(), buff_source.Types.source.Skill);
        int before = boss.Hero.Hp;
        await Call(g, "DragonObjective", f.Player.Id);
        await Call(g, "DragonObjective", f.Player.Id);
        var messages = f.Sink.Pushes;
        int hp = Array.FindIndex(messages, x => x is UpdateHeroAttrS2C h &&
            h.EffectDatas.Any(y => y.PlayerId == boss.Id && y.Hp != null));
        Require(hp >= 0 && messages.Take(hp).OfType<SelectRelicS2C>().Where(x => x.RelicId == 50058)
            .Select(x => x.PlayerId).Distinct().Count() == 4, "four grants must precede scale HP change");
        Require(messages.OfType<SelectRelicS2C>().Count(x => x.RelicId == 50058) == 4 &&
            job.MissionState == MapMission.Types.State.Complete && boss.Hero.Hp == before - boss.Hero.MaxHp / 5,
            "wrong HP or duplicate grant");
    }

    private static async Task FirstStarCandy()
    {
        using var f = F(102);
        var g = f.Game;
        var p = f.Player;
        g.Room.MapId = 82014;
        g.Room.UpgradePlan = 4;
        g.Room.Difficulty = 3;
        p.Hero.Gold = 100;
        var m = Objective(g, 320650);
        FillHand(f, p);
        var node = Get<BoardMap>(g, "_board").GetNode(1);
        node.LandType = (int)LandType.Born;
        await Call(g, "ResolveBornUpgradeLockedAsync", p, node);
        Require(m.MissionState == MapMission.Types.State.Complete && Cards(p).Length == 9 && Cards(p).Last() == 21014,
            $"task {m.MissionState}, hand {Cards(p).Length} on first star");
        Require(f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Count(x => x.Cause.Id == 320650) == 1 &&
            f.Sink.Pushes.OfType<MapMissionNotifyS2C>().Count(x => x.Mission.MissionId == 320650) == 1 &&
            PendingCommand(g) == CmdIds.SelectRelicC2S, "missing reward notice or early discard");
    }

    private static async Task SwordDrop()
    {
        using var f = F(102);
        var g = f.Game;
        var p = f.Player;
        g.Room.MapId = 82017;
        g.Room.Difficulty = 3;
        g.Room.Monsters.Clear();
        FillHand(f, p);
        Seed(f, 8000002, 1);
        g.Room.Buildings[2] = 30001;
        var bear = RepairMonster(f, 1073, 2);
        var witness = RepairMonster(f, 1073, 3);
        bear.Hero.Hp = 1;
        witness.Hero.Hp = 9;
        await CheckOwnerOverflow(f, p);
        Require(bear.Hero.Hp == 0 && Cards(p).Length == 9 && Cards(p).Last() is >= 21026 and <= 21031, "late forest drop");
        await g.HandleAbandonCardAsync(11, new AbandonCardC2S { CardUniqueIds = { p.Hero.Cards.Last().UniqueId } }, p.Id);
        Require(witness.Hero.Hp == 8 && Cards(p).Length == 8 && Get<int>(g, "_currentTurnIndex") == 1, "sword repeated after reply");
    }

    private static async Task RunRepairTurn(Fixture f, Player m)
    {
        var g = f.Game;
        Get<CancellationTokenSource>(g, "_roomCts").Cancel();
        Set(g, "_inMonsterPhase", true);
        Get<Queue<long>>(g, "_monsterTurnQueue").Enqueue(m.Id);
        await Call(g, "ExecuteNextMonsterTurnAsync");
    }

    private static async Task LibraryNotice(int skill)
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82016;
        g.Room.Difficulty = 3;
        g.Room.Round = skill == 106702 ? 8 : 3;
        if (skill == 106702) Set(g, "_libCulpritRevealed", true);
        var m = RepairMonster(f, skill / 100, 2);
        f.Player.Hero.NodeId = skill is 107601 or 102201 ? 9 : 2;
        f.Player.Hero.Gold = 10;
        await RunRepairTurn(f, m);
        var rows = f.Sink.Pushes;
        int first = Array.FindIndex(rows, x => x is ActionStartNotifyS2C a && a.PlayerId == m.Id);
        int cast = Array.FindIndex(rows, x => x is UseEffectCardS2C a && a.SkillId == skill && a.PlayerId == m.Id);
        int change = Array.FindIndex(rows, x => x is UpdateHeroAttrS2C a && a.Cause?.Id == skill);
        int dice = Array.FindIndex(rows, x => x is ThrowDiceS2C a && a.PlayerId == m.Id);
        Require(cast >= 0 && cast < change && change < first && first < dice, $"start/cast/change/dice {first}/{cast}/{change}/{dice}");
        var notice = (UseEffectCardS2C)rows[cast];
        Require(notice.UseSkill && notice.SkillCds[skill] == _configs.Skill.InfoDict[skill].Round &&
            rows.OfType<ActionStartNotifyS2C>().Count(a => a.PlayerId == m.Id) == 1, "period or duplicate action");
    }

    private static async Task EmptyCooldown(int id)
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = id == 1073 ? 82017 : 82016;
        g.Room.Difficulty = 3;
        var m = RepairMonster(f, id, 2);
        f.Player.Hero.Gold = 10;
        int period = id == 1073 ? 2 : 3;
        for (int i = 0; i <= period; i++)
        {
            g.Room.Round = 3 + i;
            f.Player.Hero.NodeId = i == 0 ? 9 : 3;
            await Call(g, "TryCastMonsterActiveSkillLockedAsync", m);
            int casts = f.Sink.Pushes.OfType<UseEffectCardS2C>().Count(x => x.SkillId == id * 100 + 1);
            int remaining = Get<Dictionary<long,int>>(g, "_monsterSkillCd").GetValueOrDefault(m.Id);
            Require(casts == 1 + i / period && remaining == period - 1 - i % period,
                $"turn {i}: {casts} casts, remaining CD {remaining}");
            Require(f.Player.Hero.Hp == (id == 1073 && i == period ? 8 : 10) &&
                f.Player.Hero.Gold == (id == 1070 && i == period ? 6 : 10), "early or missing effect");
        }
    }

    private static Task StackSpeed()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82015;
        g.Room.Difficulty = 3;
        var m = RepairMonster(f, 1053, 2);
        Get<HashSet<long>>(g, "_lowPhoenix").Add(m.Id);
        Get<Dictionary<long,int>>(g, "_swiftUntil")[m.Id] = g.Room.Round + 1;
        int Speed() => (int)Invoke(g, "MonsterSpeed", m);
        Require(Speed() == 4, $"swift + phoenix = {Speed()}");
        g.Room.Round += 2;
        Require(Speed() == 2, "permanent low HP state expired with swift");
        return Task.CompletedTask;
    }

    private static async Task DormantNotice(int kind)
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.Monsters.Clear();
        g.Room.MapId = kind == 1004 ? 82007 : 82008;
        g.Room.Difficulty = 3;
        var m = RepairMonster(f, kind, 2);
        Set(g, "_bossAwakened", false);
        Require((bool)Invoke(g, "EligibleForMonsterPhase", m), "dormant monster omitted from queue");
        await RunRepairTurn(f, m);
        Require(f.Sink.Pushes.OfType<ActionStartNotifyS2C>().Count(x => x.PlayerId == m.Id) == 1 &&
            !f.Sink.Pushes.OfType<UseEffectCardS2C>().Any(x => x.PlayerId == m.Id) &&
            !f.Sink.Pushes.OfType<ThrowDiceS2C>().Any(x => x.PlayerId == m.Id), "dormant boss must announce only");
    }

    private static async Task ShieldedMiss()
    {
        foreach (bool success in new[] { false, true })
        {
            using var f = F(115);
            var g = f.Game;
            Get<CancellationTokenSource>(g, "_roomCts").Cancel();
            Get<Dictionary<long, int>>(g, "_turnDamageShield")[f.Player.Id] = 99;
            await Call(g, "StartFightLockedAsync", f.First, f.Player, false, false, -1);
            var state = Value(g, "_battle");
            var atk = Get<Battle>(state, "Proto").Attacker;
            atk.Point = 6;
            atk.Atk = 8;
            await g.HandleBattleChoiceAsync(2, new BattleChoiceC2S { Dodge = true, DevPoint = success ? 6 : 1 }, f.Player.Id);
            Require(Get<int>(state, "PendingDamage") == 0, "test needs a shield or dodge");
            Set(g, "_inMonsterPhase", true);
            await Call(g, "FinalizeSingleStrikeAndNextAsync");
            int qi = Get<Dictionary<long,int>>(g, "_misakiSwordQiStacks").GetValueOrDefault(f.Player.Id);
            Require(qi == (success ? 1 : 0) && f.Player.Hero.Hp == 10, $"dodge {success}, sword energy {qi}");
        }
    }

    private static async Task FangDefense()
    {
        foreach (int layers in new[] { 0, 1, 2, 4 })
        {
            using var f = F(127);
            var g = f.Game;
            g.Room.MapId = 82013;
            var target = f.First;
            target.Hero.HeroId = 1027;
            target.Hero.Defense = 4;
            if (layers > 0) Invoke(g, "ScaleUp", target, layers, new List<HeroAttrEffect>());
            Card(f, f.Player, 10011);
            Get<CancellationTokenSource>(g, "_roomCts").Cancel();
            await Call(g, "StartFightLockedAsync", f.Player, target, false, true, -1);
            var state = Value(g, "_battle");
            var battle = Get<Battle>(state, "Proto");
            var fang = f.Player.Hero.Cards.Single();
            int before = battle.Defender.InitDef;
            Invoke(g, "ApplyBattleCardEffectLocked", f.Player, target, battle.Attacker, battle.Defender, true,
                fang, _configs.Card.InfoDict[10011], 1, new List<HeroAttrEffect>());
            Require(battle.Defender.InitDef == before - Math.Min(2, layers) &&
                target.Hero.Defense == 4 + Math.Max(0, layers - 2) && !Get<bool>(state, "AllowCounter"),
                $"scales {layers}: initial DEF {before} -> {battle.Defender.InitDef}, panel {target.Hero.Defense}");
        }
    }

    private static Task TauntStep()
    {
        using var f = F(110, 11001);
        var m = f.First;
        m.Hero.HeroId = 1023;
        m.Hero.NodeId = 3;
        m.Hero.BackNodeId = 2;
        m.Hero.FrontNodeIds.Add(4);
        int Step() => (int)Invoke(f.Game, "ChooseMonsterStep", m, new List<Player> { f.Player }, true);
        Require(Step() == 4, "normal heading changed");
        Invoke(f.Game, "ApplyPandaTaunt", f.Player, new List<Player> { m }, new List<HeroAttrEffect>());
        Require(Step() == 2, "taunted teapot did not turn around");
        return Task.CompletedTask;
    }

    private static BoardMap RepairFork(Fixture f)
    {
        var topology = new MapTopologyData { AssetName = "CoopProbe" };
        foreach (int tile in new[] { 0, 1, 2, 3, 4 })
        {
            int[] edges = tile switch { 1 => new[] { 0, 2, 3 }, 2 => new[] { 1, 4 }, 4 => new[] { 2 }, _ => new[] { 1 } };
            topology.Nodes.Add(new MapNodeData { Id = tile, NeighborLandIds = edges.ToList() });
        }
        var board = new BoardMap(topology);
        Set(f.Game, "_board", board);
        return board;
    }

    private static async Task ThrowHeadings()
    {
        using var f = F(306);
        RepairFork(f);
        await Cast(f, node: 2);
        var moved = new[] { f.First, f.Second };
        Require(moved.All(m => m.Hero.NodeId == 2 && m.Hero.BackNodeId == -1 && m.Hero.FrontNodeIds.Count == 1 &&
            m.Hero.FrontNodeIds[0] is 1 or 4 && m.Hero.Hp == 8), "throw must reset each heading, keep one legal exit and damage");
    }

    private static async Task PullToFork()
    {
        using var f = F(109);
        RepairFork(f);
        await Cast(f, target: f.First.Id);
        var h = f.First.Hero;
        Require(h.NodeId == 1 && h.BackNodeId == -1 && h.FrontNodeIds.Order().SequenceEqual(new[] { 0, 2, 3 }),
            $"pull exits: {string.Join(",",h.FrontNodeIds)}");
    }

    private static async Task ShadowZero()
    {
        using var f = F(111);
        RepairFork(f);
        await Call(f.Game, "PlaceLandTrapLockedAsync", 0, 11111, f.Player.Id);
        var traps = Get<Dictionary<int,List<(long BuffUid, int SummonId, long OwnerId)>>>(f.Game, "_landTraps");
        long uid = traps[0].Single().BuffUid;
        bool Valid(UseEffectCardC2S req) => (bool)Invoke(f.Game, "ValidSkillSelection", f.Player, req);
        var req = new UseEffectCardC2S { UseSkill = true, LandBuffUniqueIds = { uid } };
        Require(Valid(req) && req.TargetNodeIds.SequenceEqual(new[] { 0 }), "valid zero tile rejected");
        Require(!Valid(new UseEffectCardC2S { LandBuffUniqueIds = { uid + 7 } }) &&
            !Valid(new UseEffectCardC2S { LandBuffUniqueIds = { uid }, TargetNodeIds = { 1 } }), "unknown or inconsistent shadow");
    }

    private static async Task PatrolAfterWipe()
    {
        using var f = F(102);
        f.Game.Room.MapId = 82016;
        f.Game.Room.Difficulty = 3;
        f.Player.Hero.Hp = 0;
        var m = RepairMonster(f, 1070, 2);
        await RunRepairTurn(f, m);
        Require(f.Sink.Pushes.OfType<MoveS2C>().Any(x => x.PlayerId == m.Id && x.NodeIds.Count > 0) &&
            !f.Sink.Pushes.OfType<AskBattleS2C>().Any(), "patrol omitted or knocked-out seat challenged");
    }

    private static async Task PathOverZero()
    {
        foreach (int direction in new[] { 2, 0 })
        {
            using var f = F(102);
            RepairFork(f);
            var g = f.Game;
            g.Room.Monsters.Clear();
            f.Player.Hero.BackNodeId = 3;
            Set(g, "_currentMoveRemaining", 1);
            await Call(g, "PromptMoveDirectionLockedAsync", f.Player);
            await g.HandleMoveAsync(3, new MoveC2S { Path = { 1, direction } }, f.Player.Id);
            Require(f.Player.Hero.NodeId == direction, $"path to {direction} moved to {f.Player.Hero.NodeId}");
        }
    }

    private static async Task ArrivalOrder()
    {
        using var f = F(119);
        var g = f.Game;
        g.Room.Monsters.Clear();
        var board = Get<BoardMap>(g, "_board");
        board.GetNode(2).LandType = (int)LandType.FillingStation;
        int skill = (int)Invoke(g, "GetPlayerActiveSkillId", f.Player);
        f.Player.Hero.SkillCds[skill] = 4;
        Set(g, "_currentMoveRemaining", 1);
        await Call(g, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        var rows = f.Sink.Pushes;
        int move = Array.FindIndex(rows, x => x is MoveS2C);
        int cd = Array.FindIndex(rows, x => x is UpdateHeroAttrS2C u && u.EffectDatas.Any(e => e.Cd != null));
        Require(move >= 0 && cd > move && f.Player.Hero.SkillCds[skill] == 2, $"movement {move} / CD {cd}");
    }

    private static party.model.Action LastTicket(Fixture f, int cmd)
    {
        var row = f.Sink.Pushes.OfType<PredictActionS2C>().SelectMany(x => x.Actions).LastOrDefault(x => x.Id == cmd);
        Require(row != null, $"missing action {cmd}, actual {PendingCommand(f.Game)}");
        return row;
    }

    private static Fixture PlantTile()
    {
        var f = F(102);
        f.Game.Room.Monsters.Clear();
        f.Game.Room.MapId = 82017;
        f.Game.Room.Difficulty = 3;
        f.Game.Room.UpgradePlan = 4;
        f.Player.Hero.NodeId = 2;
        f.Player.Hero.Gold = 12;
        Get<BoardMap>(f.Game, "_board").GetNode(2).LandType = (int)LandType.PlantBuildingShop;
        return f;
    }

    private static async Task PlantPurchaseFlow()
    {
        using var f = PlantTile();
        var g = f.Game;
        var p = f.Player;
        await Call(g, "ResolveLandingNodeLockedAsync", p);
        long sn = LastTicket(f, CmdIds.BuyPlantC2S).Sn;
        Require(p.Hero.Gold == 12 && p.Hero.Cards.Count == 0, "charged without consent");
        Task Buy(long n) => Call(g, "HandleBuyPlantAsync", 55L, new BuyPlantC2S { IsBuy = true, Info = new ActionInfo { Sn = n } }, p.Id);
        await Buy(sn + 20);
        Require(p.Hero.Gold == 12, "stale quote charged");
        await Buy(sn);
        await Buy(sn);
        var selection = LastTicket(f, CmdIds.SelectPlantCardC2S);
        var menu = SelectPlantCardC2S.Parser.ParseFrom(selection.Data);
        Require(menu.CardIds.Count == 3 && menu.CardIds.Distinct().Count() == 3 &&
            p.Hero.Gold == 7 && p.Hero.Cards.Count == 0, "payment or choice count incorrect");
        Task Pick(int i) => Call(g, "HandleSelectPlantCardAsync", 60L,
            new SelectPlantCardC2S { Idx = i, Info = new ActionInfo { Sn = selection.Sn } }, p.Id);
        await Pick(3);
        Require(p.Hero.Cards.Count == 0 && PendingCommand(g) == CmdIds.SelectPlantCardC2S, "accepted invalid index");
        await Pick(1);
        await Pick(1);
        Require(Cards(p).SequenceEqual(new[] { menu.CardIds[1] }) && p.Hero.Gold == 7 &&
            Get<int>(g, "_currentTurnIndex") == 1, "duplicate grant, payment or advance");
    }

    private static async Task PlantCancel()
    {
        foreach (bool buy in new[] { false, true })
        {
            using var f = PlantTile();
            var p = f.Player;
            var g = f.Game;
            p.Hero.Gold = buy ? 6 : 4;
            await Call(g, "ResolveLandingNodeLockedAsync", p);
            Require(p.Hero.Gold == (buy ? 6 : 4), "plant landing fell through to gold");
            var ticket = LastTicket(f, CmdIds.BuyPlantC2S);
            await Call(g, "HandleBuyPlantAsync", 2L, new BuyPlantC2S
                { IsBuy = true, Info = new ActionInfo { Sn = ticket.Sn } }, p.Id);
            if (!buy) Require(p.Hero.Gold == 4 && PendingCommand(g) == CmdIds.BuyPlantC2S, "insufficient gold changed state");
            await Call(g, "TryBotDecisionAsync", buy ? LastTicket(f, CmdIds.SelectPlantCardC2S) : ticket);
            Require(p.Hero.Gold == (buy ? 1 : 4) && p.Hero.Cards.Count == (buy ? 1 : 0) &&
                Get<int>(g, "_currentTurnIndex") == 1 && !p.IsBot, "timeout did not finish correctly");
        }
    }

    private static async Task VendorTransit()
    {
        foreach (bool buy in new[] { false, true })
        {
            using var f = F(102);
            var g = f.Game;
            var p = f.Player;
            p.Hero.Gold = 10;
            g.Room.MapId = 82014;
            g.Room.Monsters.Clear();
            Get<BoardMap>(g, "_board").GetNode(2).LandType = (int)LandType.Vendor;
            Set(g, "_currentMoveRemaining", 2);
            await Call(g, "ExecuteMoveStepsLockedAsync", p, 2);
            await Until(() => PendingCommand(g) != 0 || p.Hero.NodeId == 3, "vendor skipped");
            Require(p.Hero.NodeId == 2 && Get<int>(g, "_currentMoveRemaining") == 1 && p.Hero.Gold == 10, "passed vendor without consent");
            var ticket = LastTicket(f, CmdIds.VendorBuyCardC2S);
            var req = new VendorBuyCardC2S { IsBuy = buy, Info = new ActionInfo { Sn = ticket.Sn } };
            await g.HandleVendorBuyCardAsync(9, req, p.Id);
            await g.HandleVendorBuyCardAsync(10, req, p.Id);
            await ConfirmSingleExitMoveAsync(f);
            Require(p.Hero.NodeId == 3 && p.Hero.Gold == (buy ? 5 : 10) &&
                p.Hero.Cards.Count == (buy ? 1 : 0), "vendor lost steps or paid twice");
        }
    }

    private static async Task VendorAfterEncounter()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82014;
        g.Room.Monsters.Remove(f.Second);
        Get<BoardMap>(g, "_board").GetNode(2).LandType = (int)LandType.Vendor;
        await f.EnterMonsterTile(2);
        await f.Decline();
        Require(PendingCommand(g) == CmdIds.VendorBuyCardC2S && Get<int>(g, "_currentMoveRemaining") == 1,
            "declining a monster skipped the same tile's vendor");
    }

    private static async Task ProjectSteps()
    {
        using var f = F(102);
        var g = f.Game;
        var other = Add(f, 121, 4);
        other.Hero.MovePoint = 5;
        f.Player.Hero.MovePoint = 6;
        Set(g, "_currentMoveRemaining", 2);
        // No sockets: PublicRoom reads only the session's Game reference.
        var hostType = typeof(GameRoom).Assembly.GetType("OfflineServer.Net.HostedRoom", true);
        var host = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(hostType);
        Set(host, "Game", g);
        g.Room.Pwd = "test-only";
        var snapshot = (Room)Invoke(host, "PublicRoom");
        Require(snapshot.Pwd == "" && g.Room.Pwd == "test-only", "room copy must hide the lobby password");
        Require(snapshot.Players[0].Hero.MovePoint == 2 && snapshot.Players[1].Hero.MovePoint == 0 &&
            f.Player.Hero.MovePoint == 6 && other.Hero.MovePoint == 5, "room copy or roll mutated");
        Set(g, "_currentMoveRemaining", 0);
        Require(((Room)Invoke(host, "PublicRoom")).Players[0].Hero.MovePoint == 0, "stale roll after landing");
        await Task.CompletedTask;
    }

    private static async Task ShopGift()
    {
        using var f = F(121);
        f.Game.Room.MapId = 82007;
        var h = f.Player.Hero;
        FillHand(f, f.Player);
        Get<BoardMap>(f.Game, "_board").GetNode(h.NodeId).LandType = (int)LandType.Pveshop;
        await Call(f.Game, "ResolveLandingNodeLockedAsync", f.Player);
        Require(h.Cards.Count == 9 && _configs.Card.InfoDict[h.Cards.Last().CardId].CardType == CardType.Effect &&
            PendingCommand(f.Game) == CmdIds.PVEShopBuyC2S, $"shop gift, hand {h.Cards.Count}, cmd {PendingCommand(f.Game)}");
    }

    private static async Task DrawPair()
    {
        for (int n = 0; n < 48; n++)
        {
            using var f = F(102);
            f.Game.Room.MapId = 82007;
            f.Player.Hero.NodeId = 2;
            await Call(f.Game, "ResolveLandingNodeLockedAsync", f.Player);
            var pair = f.Player.Hero.Cards.Select(x => _configs.Card.InfoDict[x.CardId].CardType).ToArray();
            Require(pair.Length == 2 && pair.All(k => k == CardType.Effect) ||
                pair.Length == 2 && pair.All(k => k is CardType.Attack or CardType.Defend),
                $"mixed draw: {string.Join(",", pair)}");
        }
    }

    private static async Task GourdStay()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82013;
        g.Room.CampId = 2027;
        g.Room.Difficulty = 3;
        var p = f.Player;
        var ally = RepairMonster(f, 2027, 7);
        var board = Get<BoardMap>(g, "_board");
        board.GetNode(2).LandType = (int)LandType.Heal;
        Get<CancellationTokenSource>(g, "_roomCts").Cancel();
        await Call(g, "PlaceLandTrapLockedAsync", 2, 2300, ally.Id);
        Set(g, "_currentMoveRemaining", 2);
        await Call(g, "ExecuteMoveStepsLockedAsync", p, 2);
        Require(p.Hero.NodeId == 3 && (bool)Invoke(g, "HasGourdAt", 2) && p.Hero.Cards.Count == 0,
            "passing claimed a gourd");
        p.Hero.NodeId = 2;
        int atk = p.Hero.Attack;
        await Call(g, "ResolveLandingNodeLockedAsync", p);
        Require(!(bool)Invoke(g, "HasGourdAt", 2) && p.Hero.Cards.Count == 3 && p.Hero.Attack == atk + 1,
            "landing must count, give three cards and increase ATK");
    }

    private static async Task FullHandGrant(int id)
    {
        if (id == 303) { await AuditDrink(); return; }
        if (id == 118) { await RewardGift(); return; }
        if (id is 113 or 115) { await AuditHands(id); return; }
        using var f = F(id, id == 114 ? 11401 : 0);
        var g = f.Game;
        var p = f.Player;
        var ally = Add(f, 104, 2, 8);
        FillHand(f, p);
        int before = p.Hero.Cards.Count;
        if (id == 114)
        {
            await Cast(f, target: f.First.Id);
            f.First.Hero.Hp = 0;
            await Call(g, "OnMonsterKilledInPveLockedAsync", ally, f.First);
        }
        else if (id is 107 or 123) await Cast(f, target: ally.Id);
        else await Cast(f);
        var recipient = id is 107 or 114 ? ally : p;
        if (id == 114) Require(p.Hero.Gold == 3 && Cards(ally).Contains(20032), "marked kill must reward the killer and Lan");
        Require(recipient.Hero.Cards.Count > before && PendingCommand(g) != CmdIds.AbandonCardC2S,
            $"hero {id}: hand {recipient.Hero.Cards.Count}, pending {PendingCommand(g)}");
        if (id == 108) Require(p.Hero.Cards.Count == before + 1 && p.Hero.Gold == before, "exchange amount or discard money");
        if (id == 126) Require(ally.Hero.Cards.Count == 9 && p.Hero.Cards.Count == 9, "bite or allied gift missing");
        await CheckOwnerOverflow(f, recipient);
    }

    private static async Task RewardGift()
    {
        using var f = F(118);
        var p = f.Player;
        var ally = Add(f, 104, 2, 8);
        for (int i = 0; i < 3; i++) Card(f, p, 10001);
        var req = new UseEffectCardC2S { UseSkill = true, SkillId = (int)Invoke(f.Game, "GetPlayerActiveSkillId", p), TargetIds = { ally.Id } };
        req.CardUniqueIds.AddRange(p.Hero.Cards.Select(c => c.UniqueId));
        await f.Game.HandleUseEffectCardAsync(1, req, p.Id);
        Require(ally.Hero.Cards.Count == 11 && p.Hero.Cards.Count == 0 && PendingCommand(f.Game) != CmdIds.AbandonCardC2S,
            $"gift count or timing: recipient {ally.Hero.Cards.Count}, donor {p.Hero.Cards.Count}, pending {PendingCommand(f.Game)}");
        await CheckOwnerOverflow(f, ally);
    }

    private static async Task FullEvent(int id)
    {
        using var f = F(102);
        var q = Add(f, 104, 2, 8);
        f.Game.Room.MapId = 82007;
        f.Game.Room.Difficulty = 3;
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, id, true);
        Require(q.Hero.Cards.Count == 9 && PendingCommand(f.Game) != CmdIds.AbandonCardC2S, $"event {id}, recipient {q.Hero.Cards.Count}");
    }

    private static async Task ShareAndCopy()
    {
        using var f = F(102);
        var p = f.Player;
        var other = Add(f, 110, 2, 8);
        await PayCard(f, p, 21002, other);
        Require(other.Hero.Cards.Count == 9 && p.Hero.Cards.Count == 1, "shared card lost at cap");
        FillHand(f, p);
        await Call(f.Game, "GrantAndApplyRelicLockedAsync", p, 50029);
        for (int i = 0; i < 3; i++)
            Invoke(f.Game, "OnRelicAfterEffectCardLocked", p, 21003, _configs.Card.InfoDict[21003], other,
                new List<HeroAttrEffect>(), false, null);
        Require(p.Hero.Cards.Count == 9 && p.Hero.Cards.Last().CardId == 21003, "third effect not copied");
    }

    private static async Task ExcessEffect()
    {
        using var f = F(102);
        var other = Add(f, 110, 2);
        FillHand(f, f.Player);
        Card(f, f.Player, 20002);
        await PayCard(f, f.Player, 21003, other);
        Require(f.Player.Hero.Cards.Count == 9 && PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "effect card prompted mid-turn");
        await CheckOwnerOverflow(f, f.Player);
    }

    private static async Task LegacyChoice()
    {
        using var f = F(102);
        var g = f.Game;
        g.Room.MapId = 82016;
        g.Room.UpgradePlan = 4;
        ReadyObjective(g, 321100);
        ReadyObjective(g, 321110);
        await Call(g, "TryRunLibrary82016RoundEndBeforeNextRoundLockedAsync");
        await g.HandleSelectRelicAsync(40, new SelectRelicC2S(), 1);
        await g.HandleSelectRelicAsync(40, new SelectRelicC2S(), 1);
        Require(g.Room.Round == 1 && f.Player.Hero.SelectRelics.Count == 1 && PendingCommand(g) == CmdIds.SelectRelicC2S,
            "duplicate without ActionInfo paid the next mission");
        await g.HandleSelectRelicAsync(41, new SelectRelicC2S(), 1);
        Require(g.Room.Round == 2 && f.Player.Hero.SelectRelics.Count == 2, "next legitimate choice rejected");
    }

    private static async Task VersusCap()
    {
        using var f = F(102);
        f.Game.Room.MapType = 1;
        FillHand(f, f.Player);
        int limit = f.Player.Hero.Cards.Count;
        Invoke(f.Game, "DrawCardsIntoHero", f.Player.Hero, 2, null);
        Require(f.Player.Hero.Cards.Count == limit, "versus draw cap changed");
        Card(f, f.Player, 10001);
        await Call(f.Game, "TryPromptAbandonCardIfOverflowLockedAsync", f.Player, null);
        Require(PendingCommand(f.Game) == CmdIds.AbandonCardC2S, "versus prompt changed");
    }
}
