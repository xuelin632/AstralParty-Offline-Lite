using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task ConfirmSingleExitMoveAsync(Fixture f, Player p = null)
    {
        p ??= f.Player;
        var g = f.Game;
        var board = Get<BoardMap>(g, "_board");
        for (int guard = 0; guard < 8; guard++)
        {
            var pending = Get<object>(g, "_pending");
            if (pending == null || Get<int>(pending, "CmdId") != CmdIds.MoveC2S || Get<long>(pending, "PlayerId") != p.Id)
                break;
            var exits = board.GetForwardCandidates(p.Hero.NodeId, p.Hero.BackNodeId);
            if (exits.Count != 1)
                break;
            long sn = Get<long>(pending, "Sn");
            await g.HandleMoveAsync(0, new MoveC2S { Direction = exits[0], Info = new ActionInfo { Sn = sn } }, p.Id);
        }
    }

    private static (string Name, Func<Task> Run)[] Release122Cases() => new (string, Func<Task>)[]
    {
        ("Release122 academy stage2 switch dean", () => AcademyStageSwitch(320390, 2, "Map_014", 32045, 1019)),
        ("Release122 academy stage2 switch officer", () => AcademyStageSwitch(320400, 1, "Map_013", 32046, 1018)),
        ("Release122 academy extreme election switch", AcademyExtremeElectionSwitch),
        ("Release122 dragon palace crab cycle and stop", DragonPalaceCrabCycle),
        ("Release122 single exit move prompt pve", () => SingleExitMovePrompt(true)),
        ("Release122 single exit move prompt pvp", () => SingleExitMovePrompt(false)),
        ("Release122 zhenmengzi passive and grant count", ZhenmengziAuditFixes),
        ("Release122 water platform vulnerable hub lifecycle", WaterPlatformVulnerableHub),
        ("Release122 global boost two stage spawn", GlobalBoostTwoStageSpawn),
        ("Release122 relic shop discount and divination", RelicShopDiscountAndDivination),
        ("Release122 trap card range checks", TrapCardRangeChecks),
        ("Release122 pvp attack card range checks", PvpAttackCardRangeChecks),
        ("Release122 phoenix low hp speed sync", PhoenixLowHpSpeedSync),
        ("Release122 water town portal 13-14-48 exit 47", WaterTownPortalExit47)
    };

    private static async Task AcademyStageSwitch(int missionId, int expectedIndex, string expectedAsset, int expectedEvent, int expectedBoss)
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        g.Room.Difficulty = 3;
        var mapInfo = _configs.Map.InfoDict[82012];
        var route = mapInfo.DifficultyIds
            .Select(did => (did, item: _configs.GetMapDifficultyItem(82012, did, 3)))
            .First(x => x.item != null && x.item.ProgressEvents.Contains(expectedEvent));
        g.Room.MapDifficultyId = route.did;
        g.Room.MapEventIds.Clear();
        g.Room.MapEventIds.AddRange(route.item.ProgressEvents);
        // 补足 4 个席位并放在旧图 Map_012 节点上，同时放一个旧陷阱和旧怪验证清理
        for (int s = 1; s < 4; s++)
        {
            var mate = Actor(10 + s, 102, 20 + s, false);
            mate.Slot = s;
            mate.Hero.BeBornNodeId = 100 + s;
            g.Room.Players.Add(mate);
        }
        f.Player.Hero.NodeId = 44; // Map_014 仅 42 格，44 号格在切图前必须被重置为 100
        await Call(g, "PlaceLandTrapLockedAsync", 10, 2100, f.Player.Id);
        var staleMob = AddForOrder(g, 1020, 45);
        Require(staleMob.Hero.Hp > 0 && g.Room.LandBuffs.ContainsKey(10), "setup failed");

        var mission = new MapMission { MissionId = missionId, MissionState = MapMission.Types.State.Complete };
        int mark = f.Sink.Frames.Count();
        await Call(g, "GrantCompletedMissionRewardAsync", mission, f.Player.Id, true);

        var board = Get<BoardMap>(g, "_board");
        Require(g.Room.MapIndex == expectedIndex && board.AssetName == expectedAsset,
            $"expected MapIndex={expectedIndex}({expectedAsset}), got {g.Room.MapIndex}({board.AssetName})");
        Require(staleMob.Hero.Hp == 0, "stale stage1 monster was not cleared before map switch");
        Require(g.Room.LandBuffs.Count == 0, "old land traps were not cleared");
        Require(g.Room.Players.All(p => p.Hero.Gold == 6 && p.Hero.NodeId == 100 + p.Slot && p.Hero.BackNodeId == -1),
            "players were not rewarded and teleported to new born tiles 100~103");
        if (expectedIndex == 2)
        {
            int[] wantFronts = { 8, 43, 27, 37 };
            for (int s = 0; s < 4; s++)
                Require(g.Room.Players[s].Hero.FrontNodeIds.SequenceEqual(new[] { wantFronts[s] }),
                    $"slot {s} wrong Map_014 front {string.Join(",", g.Room.Players[s].Hero.FrontNodeIds)}");
        }

        // 验证关键发包顺序：UpdateHeroAttr(Place 100~103) -> LandBuffsS2C({}) -> MapIndexChangeS2C -> MapEventS2C(expectedEvent)
        var frames = f.Sink.Frames.Skip(mark).ToList();
        int idxPlace = frames.FindIndex(x => x.Message is UpdateHeroAttrS2C u && u.EffectDatas.Any(e => e.Place?.Place?.NodeId == 100));
        int idxClearTrap = frames.FindIndex(x => x.CmdId == CmdIds.LandBuffsS2C && x.Message is LandBuffsS2C lb && lb.CalculateSize() == 0);
        int idxSwitch = frames.FindIndex(x => x.Message is MapIndexChangeS2C m && m.MapId == 82012 && m.NewIndex == expectedIndex);
        int idxEvent = frames.FindIndex(x => x.Message is MapEventS2C me && me.EventId == expectedEvent);
        Require(idxPlace >= 0 && idxClearTrap > idxPlace && idxSwitch > idxClearTrap && idxEvent > idxSwitch,
            $"wrong academy transition order: place={idxPlace}, traps={idxClearTrap}, switch={idxSwitch}, event={idxEvent}");
        Require(g.Room.Monsters.Any(m => m.Hero?.HeroId == expectedBoss && m.Hero.Hp > 0),
            $"expected stage2 boss {expectedBoss} to spawn after switch");
    }

    private static async Task AcademyExtremeElectionSwitch()
    {
        using var f = OrderRoom(82012);
        var g = f.Game;
        g.Room.Difficulty = 4;
        g.Room.MapDifficultyId = _configs.GetDefaultMapDifficultyId(82012, 4);
        g.Room.MapEventIds.Clear();
        g.Room.MapEventIds.AddRange(_configs.GetMapDifficultyItem(82012, g.Room.MapDifficultyId, 4).ProgressEvents);
        // 放置 2 只剑盾党(1021) > 1 只甜点党(1022)，预期 1021 胜选并切到 MapIndex=1 (Map_013)
        var v1 = AddForOrder(g, 1021, 10);
        var v2 = AddForOrder(g, 1021, 11);
        var v3 = AddForOrder(g, 1022, 12);
        g.Room.Round = _configs.PVEMission.S4ConfigDict[1].Params[0];
        int mark = f.Sink.Frames.Count();
        await Call(g, "BranchRoundStartAsync");

        var board = Get<BoardMap>(g, "_board");
        Require(g.Room.MapIndex == 1 && board.AssetName == "Map_013",
            $"extreme election did not switch to MapIndex=1(Map_013), got {g.Room.MapIndex}({board.AssetName})");
        Require(new[] { v1, v2, v3 }.All(m => m.Hero.Hp > 0 && g.Room.Monsters.Any(x => ReferenceEquals(x, m))
            && board.GetNode(m.Hero.NodeId) != null), "lost or replaced living voters during election");
        var frames = f.Sink.Frames.Skip(mark).ToList();
        int idxElection = frames.FindIndex(x => x.CmdId == CmdIds.S4ElectionResultS2C);
        int idxSwitch = frames.FindIndex(x => x.Message is MapIndexChangeS2C m && m.MapId == 82012 && m.NewIndex == 1);
        Require(idxElection >= 0 && idxSwitch > idxElection, "extreme election switch order wrong");
    }

    private static async Task DragonPalaceCrabCycle()
    {
        using var f = OrderRoom(82013);
        var g = f.Game;
        var p = f.Player;
        g.Room.Round = 1;
        g.Room.CampId = 0;
        p.Hero.NodeId = 32; // 在 PathA 上
        p.Hero.Hp = 10;
        p.Hero.MaxHp = 10;

        // 1) 首轮开始前：MapEventS2C(31006) + MapEventCrabS2C(PathA)
        int mark = f.Sink.Frames.Count();
        await Call(g, "AnnounceInitialDragonPalaceCrabLockedAsync");
        var seg0 = f.Sink.Frames.Skip(mark).ToList();
        var ev0 = seg0.Select(x => x.Message).OfType<MapEventS2C>().SingleOrDefault();
        var crab0 = seg0.Select(x => x.Message).OfType<MapEventCrabS2C>().SingleOrDefault();
        Require(ev0?.EventId == 31006 && crab0 != null && crab0.Path.SequenceEqual(new[] { 32, 33, 34, 35, 36, 38, 39, 40, 41, 42 }),
            "initial crab announcement mismatch");

        // 2) R1 轮末冲锋结算：命中路径 A 上的玩家 -2 HP
        mark = f.Sink.Frames.Count();
        await Call(g, "TickDragonPalaceCrabLockedAsync");
        var hit1 = f.Sink.Frames.Skip(mark).Select(x => x.Message).OfType<UpdateHeroAttrS2C>()
            .SingleOrDefault(u => u.Cause?.S == CauseOrigin.Types.source.MapEvent && u.Cause.Id == 31006);
        Require(p.Hero.Hp == 8 && hit1 != null && hit1.EffectDatas.Single().Hp?.ChangeHp == -2,
            "crab charge did not deal 2 damage to player on PathA");

        // 3) R2 轮末交替预告 PathB
        mark = f.Sink.Frames.Count();
        await Call(g, "TickDragonPalaceCrabLockedAsync");
        var crab2 = f.Sink.Frames.Skip(mark).Select(x => x.Message).OfType<MapEventCrabS2C>().SingleOrDefault();
        Require(crab2 != null && crab2.Path.SequenceEqual(new[] { 52, 51, 53, 54, 55, 19, 20, 21, 22, 23 }),
            "second crab announcement did not alternate to PathB");

        // 4) R3 轮末冲锋结算且无人位于 PathB：依然发空 EffectDatas 的 MapEvent:31006 通知客户端播放动画并清红线
        p.Hero.NodeId = 10;
        mark = f.Sink.Frames.Count();
        await Call(g, "TickDragonPalaceCrabLockedAsync");
        var emptyHit = f.Sink.Frames.Skip(mark).Select(x => x.Message).OfType<UpdateHeroAttrS2C>()
            .SingleOrDefault(u => u.Cause?.S == CauseOrigin.Types.source.MapEvent && u.Cause.Id == 31006);
        Require(p.Hero.Hp == 8 && emptyHit != null && emptyHit.EffectDatas.Count == 0,
            "empty crab charge did not send MapEvent:31006 animation packet");

        // 5) 投票完成后（CampId != 0）停止预告与冲锋
        await Call(g, "TickDragonPalaceCrabLockedAsync"); // R4 预告 PathA
        g.Room.CampId = 2026;
        Set(g, "_crabActivePath", null);
        mark = f.Sink.Frames.Count();
        await Call(g, "TickDragonPalaceCrabLockedAsync");
        Require(!f.Sink.Frames.Skip(mark).Any(x => x.CmdId == CmdIds.MapEventCrabS2C || x.CmdId == CmdIds.UpdateHeroAttrS2C),
            "crab continued after faction vote");
    }

    private static async Task SingleExitMovePrompt(bool pve)
    {
        using var f = F(102);
        var g = f.Game;
        var p = f.Player;
        g.Room.Monsters.Clear();
        if (!pve) g.Room.MapType = 1;
        p.Hero.NodeId = 7;
        p.Hero.BackNodeId = 6; // 仅有 1 个前进出口 8

        await g.HandleThrowDiceAsync(11, new ThrowDiceC2S { DevPoint = 3 }, p.Id);
        // 必须先发 PredictAction(MoveC2S) 触发客户端 RoadLineManager 画蓝圈，不能绕过直接走完
        Require(PendingCommand(g) == CmdIds.MoveC2S && p.Hero.NodeId == 7 && !f.Sink.Pushes.OfType<MoveS2C>().Any(),
            $"single-exit roll(pve={pve}) must prompt MoveC2S before moving");

        // 模拟客户端单出口自动秒回 MoveC2S
        await ConfirmSingleExitMoveAsync(f);
        var move = f.Sink.Pushes.OfType<MoveS2C>().Single(m => m.NodeIds.Count > 0);
        Require(p.Hero.NodeId == 10 && move.NodeIds.SequenceEqual(new[] { 8, 9, 10 }),
            $"single-exit MoveC2S reply(pve={pve}) did not advance correctly");
    }

    private static async Task ZhenmengziAuditFixes()
    {
        using var f = F(126);
        var g = f.Game;
        var p = f.Player;
        // 1) 开局挂载可见被动 1261301
        Invoke(g, "AttachInitialMonsterBuffLocked", p.Hero, 1261301, 12613, 0);
        var passive12613 = Status(p, 1261301);
        Require(passive12613 != null, "1261301 passive missing");

        var cangli = Add(f, 130, 2, 3); // <4 张 -> 摸 2 张
        var ally = Add(f, 102, 3, 4);   // >=4 张 -> 摸 1 张
        for (int i = 0; i < 3; i++) Card(f, p, 10001); // 自身手牌 3 张，不能白嫖公共牌

        int mark = f.Sink.Frames.Count();
        await Cast(f);

        // 自身仅拿到 1 张 10012（3 -> 4），苍鲤拿到 2 张（3 -> 5），普通队友拿到 1 张（4 -> 5）
        Require(p.Hero.Cards.Count == 4 && Cards(p).Count(c => c == 10012) == 1,
            $"zhenmengzi self hand wrong: {p.Hero.Cards.Count}");
        Require(cangli.Hero.Cards.Count == 5 && ally.Hero.Cards.Count == 5, "ally draw counts wrong");
        // 被动 12612 按实际新增张数(2+1=3)叠层
        Require(Status(p, 1261201)?.Progress == 3, $"1261201 stacks should be 3, got {Status(p, 1261201)?.Progress}");
        // 苍鲤反击来源为 HeroBuff(1261301.UniqueId)
        Require(cangli.Hero.CounterNum == 1 && f.Sink.Frames.Skip(mark).Select(x => x.Message).OfType<UpdateHeroAttrS2C>().Any(u =>
            u.Cause?.S == CauseOrigin.Types.source.HeroBuff && u.Cause.Id == passive12613.UniqueId &&
            u.EffectDatas.Any(e => e.PlayerId == cangli.Id && e.CounterNum?.ChangeNum == 1)),
            "cangli counter gain missing HeroBuff(1261301) cause");

        // 满 8 层觉醒：保留 1261201(Progress=0) 并插入 1261204(Progress=0)，且觉醒态可识别
        var fx = new List<HeroAttrEffect>();
        Invoke(g, "AwakenDragonLocked", p, 5, fx);
        Require(Status(p, 1261201)?.Progress == 0 && Status(p, 1261204)?.Progress == 0 &&
            (bool)Invoke(g, "HasStatus", p, 1261204), "awakening buff state mismatch");
    }

    private static async Task WaterPlatformVulnerableHub()
    {
        foreach (int diff in new[] { 0, 3 })
        {
            using var f = OrderRoom(82010);
            var g = f.Game;
            g.Room.Difficulty = diff;
            var pad = AddForOrder(g, 1014, 2);
            // 出生即自带 0 层 10141101
            Require(Status(pad, 10141101)?.Progress == 0, $"diff={diff}: platform missing initial 10141101(0)");
            var fx = new List<HeroAttrEffect>();
            Invoke(g, "CommitMonsterDamage", pad, 2, fx, false);
            Invoke(g, "CommitMonsterDamage", pad, 2, fx, false);
            Require(Status(pad, 10141101)?.Progress == 2 && (int)Invoke(g, "PreviewMonsterDamage", pad, 5) == 7,
                $"diff={diff}: vulnerable hub stack/damage mismatch");

            // 自身开始行动前重置进度为 0 且不删除图标
            await Call(g, "StartMapMonsterAsync", pad);
            Require(Status(pad, 10141101)?.Progress == 0 && (int)Invoke(g, "PreviewMonsterDamage", pad, 5) == 5,
                $"diff={diff}: platform action start did not reset 10141101 to 0 while keeping icon");
        }
    }

    private static async Task GlobalBoostTwoStageSpawn()
    {
        using var f = OrderRoom(82010);
        var g = f.Game;
        g.Room.Difficulty = 3;
        var existing = AddForOrder(g, 1016, 5);
        int baseExistingAtk = existing.Hero.Attack;
        int baseExistingDef = existing.Hero.Defense;

        // 模拟水乡古镇推进到全局 +1/+1 波次事件 32104 (含所有怪物攻+1防+1与新怪)
        await Call(g, "RunWaveEventLockedAsync", 32104);
        Require(g.Room.MonsterAtkAdd >= 1 || g.Room.MonsterDefAdd >= 1, "test event 32104 did not increase global monster stats");
        Require(existing.Hero.Attack == baseExistingAtk + g.Room.MonsterAtkAdd &&
                existing.Hero.Defense == baseExistingDef + g.Room.MonsterDefAdd, "existing monster missed global boost");

        // 再验证本图后续新召唤的怪物也走二段推送：MonsterRefreshS2C(基础攻防) -> UpdateHeroAttrS2C(强化后攻防)
        int mark = f.Sink.Frames.Count();
        var (baseHp, baseAtk, baseDef) = _configs.GetMonsterStatsForDifficulty(1016, 3);
        var summoned = (Player)Invoke(g, "CreateMonsterActor", 1016, 10);
        g.Room.Monsters.Add(summoned);
        await Call(g, "PublishMonsterSpawnLockedAsync", summoned);

        var seg = f.Sink.Frames.Skip(mark).ToList();
        var refresh = seg.Select(x => x.Message).OfType<MonsterRefreshS2C>().Single();
        var boostMsg = seg.Select(x => x.Message).OfType<UpdateHeroAttrS2C>().SingleOrDefault(u => u.Cause?.S == CauseOrigin.Types.source.Unknown);
        Require(refresh.Monster.Hero.Attack == baseAtk && refresh.Monster.Hero.Defense == baseDef,
            $"non-82008 spawn snapshot should send base stats ({baseAtk}/{baseDef}), got ({refresh.Monster.Hero.Attack}/{refresh.Monster.Hero.Defense})");
        Require(boostMsg != null &&
                boostMsg.EffectDatas.Any(e => e.Atk?.CurrAtk == baseAtk + g.Room.MonsterAtkAdd) &&
                boostMsg.EffectDatas.Any(e => e.Def?.CurrDef == baseDef + g.Room.MonsterDefAdd),
            "non-82008 spawn missing second-stage boosted attr push");
    }

    private static async Task RelicShopDiscountAndDivination()
    {
        using var f = F(102);
        var g = f.Game;
        var p = f.Player;
        p.Hero.Gold = 30;

        // 无折扣：RelicGold=10, Discount=0, DivinationGold=5
        await Call(g, "TriggerRelicLandLockedAsync", p);
        var reqNormal = BuyRelicC2S.Parser.ParseFrom(LastTicket(f, CmdIds.BuyRelicC2S).Data);
        Require(reqNormal.RelicGold == 10 && reqNormal.Discount == 0 && reqNormal.DivinationGold == 5,
            $"normal shop payload mismatch: gold={reqNormal.RelicGold}, disc={reqNormal.Discount}, div={reqNormal.DivinationGold}");

        // 有大酬宾打折：RelicGold=5, Discount=-5, DivinationGold=5
        Get<Dictionary<long, int>>(g, "_saleDiscount")[p.Id] = 1;
        Set(g, "_pending", null);
        await Call(g, "TriggerRelicLandLockedAsync", p);
        var reqSale = BuyRelicC2S.Parser.ParseFrom(LastTicket(f, CmdIds.BuyRelicC2S).Data);
        Require(reqSale.RelicGold == 5 && reqSale.Discount == -5 && reqSale.DivinationGold == 5,
            $"sale shop payload mismatch: gold={reqSale.RelicGold}, disc={reqSale.Discount}, div={reqSale.DivinationGold}");
    }

    private static async Task TrapCardRangeChecks()
    {
        foreach (var (cardId, range) in new[] { (20004, 3), (20018, 3), (20010, 10), (20033, 10) })
        {
            using var f = OrderRoom(82015);
            var g = f.Game;
            var p = f.Player;
            var board = Get<BoardMap>(g, "_board");
            p.Hero.NodeId = 0;
            int inTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == range);
            int outTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == range + 1);

            // 超射程必须拒绝且不扣牌
            Card(f, p, cardId);
            await g.HandleUseEffectCardAsync(1, new UseEffectCardC2S { CardId = cardId, TargetNodeIds = { outTile } }, p.Id);
            Require(Cards(p).Contains(cardId) && !g.Room.LandBuffs.ContainsKey(outTile),
                $"trap card {cardId} exceeded range {range} at dist {range + 1}");

            // 射程内合法放置
            await g.HandleUseEffectCardAsync(2, new UseEffectCardC2S { CardId = cardId, TargetNodeIds = { inTile } }, p.Id);
            Require(!Cards(p).Contains(cardId) && g.Room.LandBuffs.ContainsKey(inTile),
                $"trap card {cardId} failed within range {range}");

            // 探天卫星(+3 射程) 加成后原 outTile 合法
            await GiveChips(f, 50066);
            p.Hero.UseCardMaxNum = 5;
            Card(f, p, cardId);
            await g.HandleUseEffectCardAsync(3, new UseEffectCardC2S { CardId = cardId, TargetNodeIds = { outTile } }, p.Id);
            Require(!Cards(p).Contains(cardId) && g.Room.LandBuffs.ContainsKey(outTile),
                $"trap card {cardId} did not honor CardDistance bonus");
        }
    }

    private static async Task PvpAttackCardRangeChecks()
    {
        foreach (var (cardId, range) in new[] { (20001, 6), (20012, 10), (20013, 3), (20019, 6), (20025, 9), (20028, 10), (20030, 5) })
        {
            using var f = OrderRoom(82015);
            var g = f.Game;
            g.Room.MapType = 1; // PVP 模式
            var p = f.Player;
            var board = Get<BoardMap>(g, "_board");
            p.Hero.NodeId = 0;
            p.Hero.TeamId = 1;
            int inTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == range);
            int outTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == range + 1);

            var enemy = Actor(2, 102, outTile, false);
            enemy.Hero.TeamId = 2;
            enemy.Hero.Hp = 10;
            enemy.Hero.MaxHp = 10;
            g.Room.Players.Add(enemy);

            // 超射程必须拒绝且不扣牌不伤血
            Card(f, p, cardId);
            await g.HandleUseEffectCardAsync(1, new UseEffectCardC2S { CardId = cardId, TargetIds = { enemy.Id } }, p.Id);
            Require(Cards(p).Contains(cardId) && enemy.Hero.Hp == 10,
                $"PVP card {cardId} hit target outside range {range}");

            // 移入射程内后合法命中
            enemy.Hero.NodeId = inTile;
            await g.HandleUseEffectCardAsync(2, new UseEffectCardC2S { CardId = cardId, TargetIds = { enemy.Id } }, p.Id);
            Require(!Cards(p).Contains(cardId) && enemy.Hero.Hp < 10,
                $"PVP card {cardId} failed within range {range}");
        }
    }

    private static Task PhoenixLowHpSpeedSync()
    {
        using var f = OrderRoom(82015);
        var g = f.Game;
        var phoenix = AddForOrder(g, 1053, 5);
        phoenix.Hero.MaxHp = 100;
        phoenix.Hero.Hp = 45; // 跌入半血
        var fx = new List<HeroAttrEffect>();
        Invoke(g, "PhoenixLoss", phoenix, 10, fx);
        Require(fx.Any(e => e.PlayerId == phoenix.Id && e.AddMove?.CurrAddMove == 2),
            "phoenix entering half hp did not sync AddMove=+2");

        // 回血脱离半血：同步 AddMove=0
        phoenix.Hero.Hp = 60;
        fx.Clear();
        Invoke(g, "PhoenixLoss", phoenix, 0, fx);
        Require(fx.Any(e => e.PlayerId == phoenix.Id && e.AddMove?.CurrAddMove == 0),
            "phoenix leaving half hp did not sync AddMove=0");
        return Task.CompletedTask;
    }

    private static Task WaterTownPortalExit47()
    {
        using var f = OrderRoom(82010);
        var g = f.Game;
        var p = f.Player;
        p.Hero.BackNodeId = 13;
        p.Hero.NodeId = 14;
        var fx = new List<HeroAttrEffect>();
        Invoke(g, "TransportByHeading", p, 48, fx);
        Require(p.Hero.NodeId == 48 && p.Hero.FrontNodeIds.SequenceEqual(new[] { 47 }),
            $"Map_010 portal 13->14->48 expected Front=[47], got [{string.Join(",", p.Hero.FrontNodeIds)}]");
        return Task.CompletedTask;
    }
}
