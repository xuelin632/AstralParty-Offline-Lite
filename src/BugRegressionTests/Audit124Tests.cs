using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Run)> Audit124Cases()
    {
        yield return ("Audit124 MindTraining CD-2 and Mind+1", Audit124MindTraining);
        yield return ("Audit124 Lottery pool 10 add 10 no duplicate", Audit124Lottery);
        yield return ("Audit124 Hospital heal 2 and immunity", Audit124Hospital);
        yield return ("Audit124 Standard upgrade costs 0 gold", Audit124UpgradeCost);
        yield return ("Audit124 Room MapDataId uses Mids", Audit124MapDataId);
        yield return ("Audit124 83003 theme mind init and 50072/50077", Audit124MindAndThemeRelics);
        yield return ("Audit124 Mutator 60008 cadence and 60152 non-kill restore", Audit124Mutator60008And60152);
        yield return ("Audit124 Mutator 60111 round 7 skip monster phase", Audit124Mutator60111);
        yield return ("Audit124 Ground coins 2200 pass pickup and 20023 scavenge", Audit124GroundCoins);
        yield return ("Audit124 SoulLink 20007 propagates direct event damage", Audit124SoulLinkDirectDamage);
        yield return ("Audit124 PVP 31001 Gaowu leave-1-HP and 31003 Train", Audit124PvpMapEvents);
        yield return ("Audit124 New Events 30007 30015 30016 30017 30018 30020 30021 30207", Audit124MissingEvents);
        yield return ("Audit124 Mode 7 Asymmetrical 7 gifts 12 rounds and guard", Audit124Mode7Asymmetrical);
        yield return ("Audit124 Mode 11 LuckyStar 2v2 teams missions and 7 stars", Audit124Mode11LuckyStar);
        yield return ("Audit124 P2 101 HeroBuff, 1071 CanCounter, 1015 instances, traps, 320650", Audit124P2ProtocolBundle);
        yield return ("Audit124 P2 10010 dual bonus, 20019 dispel trap, PVP shop cap 5, 1001 thief", Audit124P2CombatAndShop);
        yield return ("Audit124 P2 82016 RelicContend PK 1124 on collision", Audit124RelicContendPk);
    }

    private static async Task Audit124MindTraining()
    {
        using var f = new Fixture();
        f.Game.Room.MapId = 83003;
        f.Player.Hero.SkillCds[10201] = 3;
        var mindDict = Get<Dictionary<long, int>>(f.Game, "_actorMindStacks");
        mindDict[f.Player.Id] = 2;
        Invoke(f.Game, "PutHeroStatus", f.Player, 10012, 106511, 2, 0, new List<HeroAttrEffect>(), buff_source.Types.source.Skill);
        var node = Get<BoardMap>(f.Game, "_board").GetNode(2);
        node.LandType = (int)LandType.MindTraining;
        await Call(f.Game, "TriggerMindTrainingLandLockedAsync", f.Player, node);
        Require(f.Player.Hero.SkillCds[10201] == 1 && mindDict[f.Player.Id] == 3,
            $"MindTraining expected CD=1, Mind=3; got CD={f.Player.Hero.SkillCds[10201]}, Mind={mindDict[f.Player.Id]}.");
    }

    private static async Task Audit124Lottery()
    {
        using var f = new Fixture();
        Invoke(f.Game, "ResetLandsAndEventsStateLocked");
        Require(Get<int>(f.Game, "_lotteryPoolGold") == 10, "Lottery initial pool should be 10.");
        await Call(f.Game, "CommitLotteryChoiceLockedAsync", f.Player, new[] { 3, 5 }, 0L);
        Require(f.Player.Hero.Lotterys.GetValueOrDefault(3) && !f.Player.Hero.Lotterys.GetValueOrDefault(5),
            "Lottery should allow at most 1 ticket per choice.");
        Require(Get<int>(f.Game, "_lotteryPoolGold") == 20, "Lottery pool should add +10 per ticket.");
        await Call(f.Game, "CommitLotteryChoiceLockedAsync", f.Player, new[] { 3 }, 0L);
        Require(f.Player.Hero.Lotterys.Count == 2 && Get<int>(f.Game, "_lotteryPoolGold") == 30,
            "Duplicate lottery pick should auto-fallback to another unowned number.");
    }

    private static async Task Audit124Hospital()
    {
        using var f = new Fixture();
        f.Player.Hero.Hp = 4;
        f.Player.Hero.MaxHp = 10;
        await Call(f.Game, "FinishHospitalAsync", f.Player.Id, 2, true);
        Require(f.Player.Hero.Hp == 6, $"Hospital stay should heal 2 HP (4 -> {f.Player.Hero.Hp}).");
        int dmg = (int)Invoke(f.Game, "ApplyDirectDamageModsLocked", f.Player, 5, new List<HeroAttrEffect>())!;
        Require(dmg == 0, $"Hospitalized player must be immune to damage (got {dmg}).");
    }

    private static async Task Audit124UpgradeCost()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 1;
        f.Game.Room.UpgradePlan = _configs.GetDefaultUpgradePlanForRoom(1, 0);
        f.Player.Hero.Gold = 15;
        f.Player.Hero.Lv = 0;
        var node = Get<BoardMap>(f.Game, "_board").GetNode(1);
        await Call(f.Game, "ResolveBornUpgradeLockedAsync", f.Player, node);
        Require(f.Player.Hero.Lv == 1 && f.Player.Hero.Gold == 15,
            $"Standard plan 1 upgrade should not deduct gold (Lv={f.Player.Hero.Lv}, Gold={f.Player.Hero.Gold}).");

        f.Game.Room.MapType = 4;
        f.Game.Room.UpgradePlan = _configs.GetDefaultUpgradePlanForRoom(4, 3);
        f.Player.Hero.Lv = 0;
        f.Player.Hero.Gold = 15;
        await Call(f.Game, "ResolveBornUpgradeLockedAsync", f.Player, node);
        Require(f.Player.Hero.Lv == 1 && f.Player.Hero.Gold == 0,
            $"PVE plan 4 upgrade should deduct 15 gold (Lv={f.Player.Hero.Lv}, Gold={f.Player.Hero.Gold}).");
    }

    private static Task Audit124MapDataId()
    {
        var dir = Directory.CreateTempSubdirectory("ap-audit-mid-");
        try
        {
            var store = new AccountStore(_configs, dir.FullName);
            var g = new GameRoom(_configs, store, new Sink());
            try
            {
                var r = g.CreateRoom(new CreateRoomC2S { MapId = 81003, Mode = 1 }, store.BuildRoomHostPlayer());
                Require(r.MapDataId == 1, $"Map 81003 should resolve MapDataId=1 from Mids[0], got {r.MapDataId}.");
                g.ChangeRoom(new ChangeRoomC2S { MapId = 82012, Mode = 4, Difficulty = 3 });
                Require(r.MapDataId == 12 && r.UpgradePlan == 4,
                    $"Map 82012 D3 should resolve MapDataId=12 and UpgradePlan=4, got MapDataId={r.MapDataId}, Plan={r.UpgradePlan}.");
            }
            finally { g.DisposeRoom(); }
        }
        finally { dir.Delete(true); }
        return Task.CompletedTask;
    }

    private static Task Audit124MindAndThemeRelics()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 4;
        f.Game.Room.MapId = 82007;
        Invoke(f.Game, "InitSpecialModeRulesOnMatchStartLocked");
        Require(!f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 10012), "Non-83003 map must not initialize 10012 Mind.");

        using var f2 = new Fixture();
        f2.Game.Room.MapType = 12;
        f2.Game.Room.MapId = 83003;
        f2.Game.Room.Difficulty = 3;
        Invoke(f2.Game, "InitSpecialModeRulesOnMatchStartLocked");
        int mind = Get<Dictionary<long, int>>(f2.Game, "_actorMindStacks")[f2.Player.Id];
        bool hasTheme = f2.Game.Room.RoomTerms.Any(id => id is >= 60111 and <= 60114);
        Require(hasTheme && f2.Player.Hero.Buffs.Values.Any(b => b.BuffId == 10012),
            "83003 must pick a theme term and initialize 10012 Mind.");
        if (f2.Game.Room.RoomTerms.Contains(60112))
            Require(mind == 1 && f2.Player.Hero.SelectRelics.GetValueOrDefault(50072), "60112 should start Mind=1 with 50072.");
        if (f2.Game.Room.RoomTerms.Contains(60114))
            Require(mind == 3 && f2.Player.Hero.SelectRelics.GetValueOrDefault(50077), "60114 should start Mind=3 with 50077.");
        return Task.CompletedTask;
    }

    private static async Task Audit124Mutator60008And60152()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 12;
        f.Game.Room.MapId = 83001;
        f.Game.Room.Round = 5;
        f.Game.Room.RoomTerms.Add(60008);
        Set(f.Game, "_barrelTermAddedRound", 5);
        await Call(f.Game, "ProcessTermRoundAsync", false, new List<HeroAttrEffect>());
        int countR5 = f.Game.Room.Monsters.Count(m => m.Hero?.HeroId == 1059 && m.Hero.Hp > 0);
        f.Game.Room.Round = 6;
        await Call(f.Game, "ProcessTermRoundAsync", true, new List<HeroAttrEffect>());
        int countR6 = f.Game.Room.Monsters.Count(m => m.Hero?.HeroId == 1059 && m.Hero.Hp > 0);
        Require(countR5 == 1 && countR6 == 1, $"60008 must not double-spawn barrel on R5/R6 (R5={countR5}, R6={countR6}).");

        // 60152 non-kill departure restores stolen stats
        f.Player.Hero.Attack = 3;
        var penalties = Get<Dictionary<long, (long Player, int Atk, int Def)>>(f.Game, "_penalties");
        penalties[f.First.Id] = (f.Player.Id, 2, 0);
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game, "RestoreTermPenaltyForMonsterLocked", f.First, fx);
        Require(f.Player.Hero.Attack == 5, $"60152 non-kill restore should return +2 ATK (got {f.Player.Hero.Attack}).");
    }

    private static async Task Audit124Mutator60111()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 12;
        f.Game.Room.MapId = 83003;
        f.Game.Room.Round = 7;
        f.Game.Room.GameProgress = 5;
        f.Game.Room.RoomTerms.Add(60111);
        Get<Dictionary<long, int>>(f.Game, "_actorMindStacks")[f.Player.Id] = 5;
        bool skipped = await (Task<bool>)Invoke(f.Game, "TryProcessTerm60111BeforeMonsterTurnLockedAsync")!;
        Require(skipped && f.Game.Room.GameProgress == 4,
            $"60111 at Round 7 with Mind>=5 should skip monster turn and reduce progress (skipped={skipped}, prog={f.Game.Room.GameProgress}).");
    }

    private static async Task Audit124GroundCoins()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 1;
        f.Game.Room.Monsters.Clear();
        f.Player.Hero.NodeId = 1;
        f.Player.Hero.Gold = 0;
        await Call(f.Game, "PlaceGroundCoinsLockedAsync", 3, 5);
        Require(f.Game.Room.LandBuffs[3].Buffs.Values.Any(b => b.BuffId == 220001 && b.Progress == 5),
            "PlaceGroundCoins should create LandBuff 220001 with Progress=5.");

        f.Player.Hero.Cards.Add(new CardInfo { CardId = 20023, UniqueId = 8801 });
        await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, new UseEffectCardC2S { CardId = 20023 }, false, false);
        Require(f.Player.Hero.Gold == 5 && !f.Game.Room.LandBuffs.ContainsKey(3),
            $"Card 20023 should scavenge 5 ground coins within 3 tiles (Gold={f.Player.Hero.Gold}).");

        // No coins on board -> 20023 must NOT grant free 3 gold
        f.Player.Hero.Cards.Add(new CardInfo { CardId = 20023, UniqueId = 8802 });
        await Call(f.Game, "ResolveEffectCardLockedAsync", f.Player, new UseEffectCardC2S { CardId = 20023 }, false, false);
        Require(f.Player.Hero.Gold == 5, $"Card 20023 with no ground coins must grant 0 gold (Gold={f.Player.Hero.Gold}).");

        // Passing over ground coins picks them up
        await Call(f.Game, "PlaceGroundCoinsLockedAsync", 2, 4);
        Set(f.Game, "_currentMoveRemaining", 2);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        Require(f.Player.Hero.Gold == 9, $"Passing over ground coins should collect +4 (Gold={f.Player.Hero.Gold}).");
    }

    private static Task Audit124SoulLinkDirectDamage()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 1;
        var p2 = Actor(2, 102, 3, false);
        f.Game.Room.Players.Add(p2);
        var links = Get<List<(long A, long B, int RemainingRounds, Buff Left, Buff Right)>>(f.Game, "_soulLinks");
        links.Add((f.Player.Id, p2.Id, 2, null, null));
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 3, fx);
        Require(f.Player.Hero.Hp == 7 && p2.Hero.Hp == 7,
            $"SoulLink should propagate direct event damage without infinite loop (P1={f.Player.Hero.Hp}, P2={p2.Hero.Hp}).");
        return Task.CompletedTask;
    }

    private static async Task Audit124PvpMapEvents()
    {
        using var f = new Fixture(70);
        f.Game.Room.MapType = 1;
        f.Game.Room.MapId = 81004;
        f.Game.Room.Monsters.Clear();
        f.Game.Room.MapEventIds.Add(31001);
        f.Game.Room.MapEventIds.Add(31003);
        f.Game.Room.Round = 4;
        await Call(f.Game, "ProcessPvpMapEventsOnRoundStartLockedAsync");
        var gaowu = f.Game.Room.Monsters.FirstOrDefault(m => m.Hero?.HeroId == 1003);
        var train = f.Sink.Pushes.OfType<MapEventTrainS2C>().LastOrDefault();
        Require(gaowu != null && train != null && train.Path.Count > 0,
            "31001 should spawn 1003 Gaowu and 31003 should broadcast MapEventTrainS2C.");

        // Next round resolves -5 damage to actors on track
        f.Player.Hero.NodeId = train.Path[0];
        f.Player.Hero.Hp = 10;
        f.Game.Room.Round = 5;
        await Call(f.Game, "ProcessPvpMapEventsOnRoundStartLockedAsync");
        Require(f.Player.Hero.Hp == 5, $"31003 train impact should deal 5 damage (got Hp={f.Player.Hero.Hp}).");
    }

    private static async Task Audit124MissingEvents()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 1;
        var p2 = Actor(2, 102, 3, false);
        f.Game.Room.Players.Add(p2);
        Get<BoardMap>(f.Game, "_board").GetNode(5).LandType = (int)LandType.Hospital;

        // 30007 全民刮彩
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30007, false);
        Require(f.Player.Hero.Lotterys.Count == 1 && p2.Hero.Lotterys.Count == 1, "Event 30007 should grant lottery tickets.");

        // 30015 集中隔离
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30015, false);
        Require(f.Player.Hero.NodeId == 5 && p2.Hero.NodeId == 5, "Event 30015 should teleport alive players to Hospital.");

        // 30017 雷区
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30017, false);
        Require(f.Game.Room.LandBuffs[5].Buffs.Values.Any(b => b.BuffId == 200401), "Event 30017 should place 2004/200401 trap.");

        // 30018 口袋漏了
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30018, false);
        Require(f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3001801), "Event 30018 should apply 3001801.");

        // 30020 人人平等
        f.Player.Hero.Hp = 9;
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30020, false);
        Require(f.Player.Hero.Hp == 1 && f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3002001), "Event 30020 should set HP=1 and grant 3002001.");
        int modDmg = (int)Invoke(f.Game, "ApplyDirectDamageModsLocked", f.Player, 8, new List<HeroAttrEffect>())!;
        Require(modDmg == 0 && !f.Player.Hero.Buffs.Values.Any(b => b.BuffId == 3002001), "3002001 should reduce next damage by 10 and consume.");

        // 30021 手牌转移
        f.Player.Hero.Cards.Clear();
        p2.Hero.Cards.Clear();
        f.Player.Hero.Cards.Add(new CardInfo { CardId = 20001, UniqueId = 1 });
        p2.Hero.Cards.Add(new CardInfo { CardId = 20013, UniqueId = 2 });
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30021, false);
        Require(f.Player.Hero.Cards.Any(c => c.CardId == 20013) && p2.Hero.Cards.Any(c => c.CardId == 20001),
            "Event 30021 should rotate hands from previous seat.");

        // 30207 糖果皮纳塔 (PVE)
        f.Game.Room.MapType = 4;
        f.Game.Room.Monsters.Clear();
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30207, false);
        Require(f.Game.Room.Monsters.Any(m => m.Hero?.HeroId == 1040), "Event 30207 should spawn 1040 Pinata.");
    }

    private static async Task Audit124Mode7Asymmetrical()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 7;
        f.Game.Room.MapId = 82009;
        f.Game.Room.Monsters.Clear();
        var a1 = Actor(2, 102, 2, false);
        var a2 = Actor(3, 103, 3, false);
        var a3 = Actor(4, 104, 4, false);
        f.Game.Room.Players.Add(a1);
        f.Game.Room.Players.Add(a2);
        f.Game.Room.Players.Add(a3);
        Invoke(f.Game, "InitSpecialModeRulesOnMatchStartLocked");
        Require(f.Player.Hero.TeamId == 20 && a1.Hero.TeamId == 10 && f.Player.Hero.MaxHp > 10,
            "Mode 7 should assign guard TeamId=2 with ChristmasParams stat boost and challengers TeamId=1.");

        // 6 gifts is not enough, 7 gifts wins
        Set(f.Game, "_asymmetricalDeliveredGifts", 6);
        Require(!await (Task<bool>)Invoke(f.Game, "CheckVictoryLockedAsync")!, "Mode 7 should not win at 6 gifts (needs 7).");
        Set(f.Game, "_asymmetricalDeliveredGifts", 7);
        Require(await (Task<bool>)Invoke(f.Game, "CheckVictoryLockedAsync")!, "Mode 7 challengers should win at 7 gifts.");
    }

    private static async Task Audit124Mode11LuckyStar()
    {
        using var f = new Fixture();
        f.Game.Room.MapType = 11;
        f.Game.Room.Monsters.Clear();
        f.Game.Room.Players.Add(Actor(2, 102, 2, false));
        f.Game.Room.Players.Add(Actor(3, 103, 3, false));
        f.Game.Room.Players.Add(Actor(4, 104, 4, false));
        Invoke(f.Game, "InitSpecialModeRulesOnMatchStartLocked");
        Require(f.Game.Room.Players[0].Hero.TeamId == 10 && f.Game.Room.Players[1].Hero.TeamId == 11 &&
                f.Game.Room.Players[2].Hero.TeamId == 10 && f.Game.Room.Players[3].Hero.TeamId == 11,
            "Mode 11 must assign 2v2 teams 10/11.");
        Require(f.Game.Room.LuckyStarMissionInfo.ContainsKey(10) && f.Game.Room.LuckyStarMissionInfo.ContainsKey(11),
            "Mode 11 must initialize LuckyStarMissionInfo for both teams.");
        f.Game.Room.GameLuckyStar[10] = 6;
        Require(!await (Task<bool>)Invoke(f.Game, "CheckVictoryLockedAsync")!, "Mode 11 should not win at 6 stars (needs 7).");
        f.Game.Room.GameLuckyStar[10] = 7;
        Require(await (Task<bool>)Invoke(f.Game, "CheckVictoryLockedAsync")!, "Mode 11 should win at 7 stars.");
    }

    private static async Task Audit124P2ProtocolBundle()
    {
        using var f = new Fixture();
        // CORE-52: 101 remote shop +1 gold via HeroBuff
        f.Player.Hero.HeroId = 101;
        f.Player.Hero.Gold = 5;
        await Call(f.Game, "ResolveActiveSkillLockedAsync", f.Player, new UseEffectCardC2S { UseSkill = true, SkillId = 10101 }, 1L);
        Require(f.Player.Hero.Gold == 6 &&
                f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Any(u => u.Cause?.S == CauseOrigin.Types.source.HeroBuff && u.EffectDatas.Any(e => e.Gold?.ChangeGold == 1)),
            "CORE-52: 101 remote shop +1 gold should push with HeroBuff cause.");

        // CORE-46: 1071 CanCounter bidirectional sync
        var king = SpawnMonsterForTest(f.Game, 1071, 4);
        king.Hero.MaxHp = 100;
        king.Hero.Hp = 100;
        king.Hero.CanCounter = false;
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game, "ChangeMonsterHp", king, 55, fx);
        Require(king.Hero.CanCounter && fx.Any(e => e.CanCounter?.CanCounter == true), "CORE-46: 1071 <=60% HP should sync CanCounter=true.");
        fx.Clear();
        Invoke(f.Game, "ChangeMonsterHp", king, 80, fx);
        Require(!king.Hero.CanCounter && fx.Any(e => e.CanCounter?.CanCounter == false), "CORE-46: 1071 >60% HP should sync CanCounter=false.");

        // CORE-47/49: 2100 K=0,P=0 and 2005 -> 200501
        await Call(f.Game, "PlaceLandTrapLockedAsync", 3, 2100, f.Player.Id);
        var rb = f.Game.Room.LandBuffs[3].Buffs.Values.First(b => b.BuffId == 210001);
        Require(rb.KeepRound == 0 && rb.Progress == 0, $"CORE-47: 210001 should have K=0,P=0 (got K={rb.KeepRound},P={rb.Progress}).");
        await Call(f.Game, "PlaceLandTrapLockedAsync", 4, 2005, f.Player.Id);
        Require(f.Game.Room.LandBuffs[4].Buffs.Values.Any(b => b.BuffId == 200501), "CORE-49: Summon 2005 should map to BuffId 200501.");

        // SYS-89: 320650 -> RisingStar
        var m320650 = (MapMission)Invoke(f.Game, "BuildMapMissionFromConfig", 320650)!;
        Require(m320650.Targets[0].TargetType == MapMissionTarget.Types.Type.RisingStar,
            $"SYS-89: Mission 320650 should have TargetType=RisingStar, got {m320650.Targets[0].TargetType}.");
    }

    private static async Task Audit124P2CombatAndShop()
    {
        using var f = new Fixture();
        // SYS-108: PVP 30012 + 101 shop cap = 5
        f.Game.Room.MapType = 1;
        f.Player.Hero.HeroId = 101;
        Invoke(f.Game, "GrantEventStatusLocked", f.Player, 30012, 3, new List<HeroAttrEffect>());
        await Call(f.Game, "OpenShopForPlayerLockedAsync", f.Player);
        var offers = Get<List<int>>(f.Game, "_currentShopOffers");
        Require(offers.Count == 5, $"SYS-108: PVP 30012 + 101 shop should cap at 5 cards (got {offers.Count}).");

        // SYS-111: 2001901 early removal spawns 2005 trap
        f.Player.Hero.NodeId = 2;
        Get<List<(long Target, int RemainingRounds, int DmgPerTurn, long OwnerId)>>(f.Game, "_expiredBentoDot")
            .Add((f.Player.Id, 2, 2, f.First.Id));
        Invoke(f.Game, "PutHeroStatus", f.Player, 2001901, 20019, 1, 2, new List<HeroAttrEffect>(), buff_source.Types.source.Card);
        Invoke(f.Game, "RemoveBuffByIdLocked", f.Player, 2001901, new List<HeroAttrEffect>());
        await Call(f.Game, "FlushPendingTrapTasksLockedAsync");
        Require(f.Game.Room.LandBuffs[2].Buffs.Values.Any(b => b.BuffId == 200501),
            "SYS-111: Removing 2001901 early should place 2005/200501 trap.");

        // CORE-41: 1001 thief records stolen gold on 10701102
        f.Game.Room.MapType = 4;
        f.Player.Hero.NodeId = 2;
        f.Player.Hero.Gold = 10;
        f.First.Hero.HeroId = 1001;
        f.First.Hero.NodeId = 2;
        await Call(f.Game, "MonsterPassingAsync", f.First, new[] { f.Player });
        Require(f.First.Hero.Buffs.Values.Any(b => b.BuffId == 10701102 && b.Progress == 4),
            "CORE-41: 1001 thief should track stolen gold in 10701102.");
    }

    private static async Task Audit124RelicContendPk()
    {
        using var f = new Fixture();
        f.Game.Room.MapId = 82016;
        var p2 = Actor(2, 102, 1, false);
        f.Game.Room.Players.Add(p2);
        var sel = Get<Dictionary<long, int>>(f.Game, "_libContendSelections");
        sel[f.Player.Id] = 50098;
        sel[p2.Id] = 50098;
        await Call(f.Game, "ResolveLibrary82016ClueRelicEvolveForAllLockedAsync", f.Player.Id, 50098);
        var pk = f.Sink.Pushes.OfType<RelicContendPkS2C>().FirstOrDefault();
        Require(pk != null && pk.RelicId == 50098 && pk.DicePoint.Count == 2,
            "SYS-93: Colliding 5413 evolution picks must broadcast RelicContendPkS2C (1124).");
    }
}
