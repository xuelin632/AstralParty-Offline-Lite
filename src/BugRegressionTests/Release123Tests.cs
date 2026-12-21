using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static (string Name, Func<Task> Run)[] Release123Cases() => new (string, Func<Task>)[]
    {
        ("Release123 pve ranged card gold border", PveRangedCardGoldBorder),
        ("Release123 pvp ranged and hospital gold border", PvpRangedAndHospitalGoldBorder),
        ("Release123 pve conditional card gold border", PveConditionalCardGoldBorder),
        ("Release123 unusable hand keeps manual move prompt", UnusableHandKeepsManualMovePrompt),
    };

    private static List<int> UsableCards(GameRoom g, Hero h) => (List<int>)Invoke(g, "GetUsableEffectCardIds", h);

    private static async Task PveRangedCardGoldBorder()
    {
        foreach (var (cardId, range) in new[]
        {
            (21013, 3), (21001, 5), (20031, 5), (21012, 6), (21007, 6), (21034, 6), (21009, 10), (20029, 10)
        })
        {
            using var f = OrderRoom(82015);
            var g = f.Game;
            var p = f.Player;
            var board = Get<BoardMap>(g, "_board");
            p.Hero.NodeId = 0;
            int inTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == range);
            int outTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == range + 1);

            Card(f, p, cardId);
            // 场上无怪时不亮金边
            Require(!UsableCards(g, p.Hero).Contains(cardId), $"card {cardId} lit up with no monsters");

            // 怪物超射程时不亮金边
            var mob = AddForOrder(g, 1012, 1);
            mob.Hero.NodeId = outTile;
            Require(!UsableCards(g, p.Hero).Contains(cardId), $"card {cardId} lit up with monster at dist {range + 1}");

            // 怪物在射程内但 NotSelect=true 时不亮金边
            mob.Hero.NodeId = inTile;
            mob.Hero.NotSelect = true;
            Require(!UsableCards(g, p.Hero).Contains(cardId), $"card {cardId} lit up for NotSelect monster");

            // 正常射程内怪物亮金边
            mob.Hero.NotSelect = false;
            Require(UsableCards(g, p.Hero).Contains(cardId), $"card {cardId} missing gold border at dist {range}");

            // 移回超射程灭灯，装备探天卫星(+3 射程)后重新亮金边
            mob.Hero.NodeId = outTile;
            Require(!UsableCards(g, p.Hero).Contains(cardId), $"card {cardId} stayed lit after moving out of range");
            await GiveChips(f, 50066);
            Require(UsableCards(g, p.Hero).Contains(cardId), $"card {cardId} did not light up after CardDistance +3");
        }
    }

    private static Task PvpRangedAndHospitalGoldBorder()
    {
        using var f = OrderRoom(81003);
        var g = f.Game;
        g.Room.MapType = 1;
        var p = f.Player;
        var board = Get<BoardMap>(g, "_board");
        p.Hero.TeamId = 1;
        int hospTile = board.Nodes.Values.First(n => n.LandType == (int)LandType.Hospital).Id;
        int srcTile = board.Nodes.Keys.First(id => board.GetDistance(id, hospTile) == 2);
        int normalIn = board.Nodes.Keys.First(id => id != hospTile && board.GetNode(id).LandType != (int)LandType.Hospital && board.GetDistance(srcTile, id) == 3);
        int normalOut = board.Nodes.Keys.First(id => board.GetNode(id).LandType != (int)LandType.Hospital && board.GetDistance(srcTile, id) == 7);
        p.Hero.NodeId = srcTile;

        var enemy = Actor(2, 102, normalOut, false);
        enemy.Hero.TeamId = 2;
        enemy.Hero.Hp = 10;
        enemy.Hero.MaxHp = 10;
        g.Room.Players.Add(enemy);

        Card(f, p, 20013); // 3 格, 不含医院
        Card(f, p, 20001); // 6 格, 不含医院
        Card(f, p, 20019); // 6 格, 含医院

        // 7 格全超射程
        var uOut = UsableCards(g, p.Hero);
        Require(!uOut.Contains(20013) && !uOut.Contains(20001) && !uOut.Contains(20019), "PVP cards lit outside range");

        // 3 格普通格三张全亮
        enemy.Hero.NodeId = normalIn;
        var uIn = UsableCards(g, p.Hero);
        Require(uIn.Contains(20013) && uIn.Contains(20001) && uIn.Contains(20019), "PVP cards missing inside normal range");

        // 2 格医院格：仅 20019(含医院)亮，20013/20001 不亮
        enemy.Hero.NodeId = hospTile;
        var uHosp = UsableCards(g, p.Hero);
        Require(!uHosp.Contains(20013) && !uHosp.Contains(20001) && uHosp.Contains(20019),
            $"PVP hospital filter mismatch: [{string.Join(",", uHosp)}]");

        // 隐匿不可选时全灭
        enemy.Hero.NotSelect = true;
        var uHidden = UsableCards(g, p.Hero);
        Require(!uHidden.Contains(20013) && !uHidden.Contains(20001) && !uHidden.Contains(20019),
            "PVP cards lit for NotSelect enemy");
        return Task.CompletedTask;
    }

    private static Task PveConditionalCardGoldBorder()
    {
        // 1. 支援(21008)、你有我有(21002)、是他干的(21010) 依赖存活队友
        using (var f = OrderRoom(82012))
        {
            var g = f.Game;
            var p = f.Player;
            Card(f, p, 21008);
            Card(f, p, 21002);
            Card(f, p, 21010);
            var solo = UsableCards(g, p.Hero);
            Require(!solo.Contains(21008) && !solo.Contains(21002) && !solo.Contains(21010),
                $"ally cards lit with no living ally: [{string.Join(",", solo)}]");

            var mate = Actor(2, 103, 1, false);
            mate.Hero.TeamId = p.Hero.TeamId;
            mate.Hero.Hp = 0;
            g.Room.Players.Add(mate);
            var deadMate = UsableCards(g, p.Hero);
            Require(!deadMate.Contains(21008) && !deadMate.Contains(21002) && !deadMate.Contains(21010),
                "ally cards lit when only ally is dead");

            mate.Hero.Hp = 10;
            var aliveMate = UsableCards(g, p.Hero);
            Require(aliveMate.Contains(21008) && aliveMate.Contains(21002) && aliveMate.Contains(21010),
                "ally cards missing when living ally exists");
        }

        // 2. 能量补充棒(21015) 依赖场上存在改造状态
        using (var f = OrderRoom(82014))
        {
            var g = f.Game;
            var p = f.Player;
            Card(f, p, 21015);
            Require(!UsableCards(g, p.Hero).Contains(21015), "21015 lit without modification");
            var fx = new List<HeroAttrEffect>();
            Invoke(g, "ApplyModification", p, 1, 21015, fx);
            Require(UsableCards(g, p.Hero).Contains(21015), "21015 missing after modification applied");
        }

        // 3. 魂灵卡(21017/21018/21019) 按青魂非1001与赤魂6格判断
        using (var f = OrderRoom(82015))
        {
            var g = f.Game;
            var p = f.Player;
            var board = Get<BoardMap>(g, "_board");
            p.Hero.NodeId = 0;
            int farTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == 8);
            int nearTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == 6);
            Card(f, p, 21017);
            Card(f, p, 21018);
            Card(f, p, 21019);

            var onlyBossFar = AddForOrder(g, 1001, 1);
            onlyBossFar.Hero.NodeId = farTile;
            var u0 = UsableCards(g, p.Hero);
            Require(!u0.Contains(21017) && !u0.Contains(21018) && !u0.Contains(21019),
                "spirit cards lit when only far 1001 exists");

            var mobFar = AddForOrder(g, 1012, 2);
            mobFar.Hero.NodeId = farTile;
            var u1 = UsableCards(g, p.Hero);
            Require(u1.Contains(21017) && u1.Contains(21018) && !u1.Contains(21019),
                "spirit cards mismatch with far non-1001 mob");

            mobFar.Hero.NodeId = nearTile;
            Require(UsableCards(g, p.Hero).Contains(21019), "21019 missing when monster enters 6-tile range");
        }

        // 4. 森秋植物建筑牌(21026) 在 16 个槽全满时不亮金边
        using (var f = OrderRoom(82017))
        {
            var g = f.Game;
            var p = f.Player;
            Card(f, p, 21026);
            Require(UsableCards(g, p.Hero).Contains(21026), "21026 missing when forest slots free");
            for (int slot = 2; slot < 18; slot++) g.Room.Buildings[slot] = 30001;
            Require(!UsableCards(g, p.Hero).Contains(21026), "21026 lit when all 16 forest slots are full");
        }

        return Task.CompletedTask;
    }

    private static async Task UnusableHandKeepsManualMovePrompt()
    {
        using var f = OrderRoom(82015);
        var g = f.Game;
        var p = f.Player;
        var board = Get<BoardMap>(g, "_board");
        p.Hero.NodeId = 0;
        int farTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == 5);
        int nearTile = board.Nodes.Keys.First(id => board.GetDistance(0, id) == 2);

        // 1. 仅持有超射程板砖(21013) 且技能在 CD：进入等待玩家手动掷骰，绝不自动移动
        var farMob = AddForOrder(g, 1012, 1);
        farMob.Hero.NodeId = farTile;
        Card(f, p, 21013);
        int skId = (int)Invoke(g, "GetPlayerActiveSkillId", p);
        p.Hero.SkillCds[skId] = 2;
        await Call(g, "PromptAfterTurnEffectsAsync", p);
        Require(PendingCommand(g) == CmdIds.ThrowDiceC2S, $"expected ThrowDiceC2S, got {PendingCommand(g)}");
        var diceReq = ThrowDiceC2S.Parser.ParseFrom(LastTicket(f, CmdIds.ThrowDiceC2S).Data);
        Require(!diceReq.IsMoveNow && !diceReq.IsNoOper,
            $"manual move must not auto-roll: IsMoveNow={diceReq.IsMoveNow}, IsNoOper={diceReq.IsNoOper}");

        // 2. 仅持有超射程板砖(21013) 但技能就绪：进入出牌/技能阶段，但 CanUseCardIds 为空（不亮金边）
        p.Hero.SkillCds[skId] = 0;
        await Call(g, "PromptAfterTurnEffectsAsync", p);
        Require(PendingCommand(g) == CmdIds.UseEffectCardC2S, $"expected UseEffectCardC2S when skill ready");
        var cardReq = UseEffectCardC2S.Parser.ParseFrom(LastTicket(f, CmdIds.UseEffectCardC2S).Data);
        Require(cardReq.CanUseCardIds.Count == 0 && !cardReq.NotUseSkill,
            $"expected empty CanUseCardIds with skill ready, got [{string.Join(",", cardReq.CanUseCardIds)}]");

        // 3. 用激光(21012)击杀唯一近距小怪后，仅剩射程外板砖(21013)且技能在 CD：切到手动掷骰（非自动移动）
        var nearMob = AddForOrder(g, 1073, 2);
        nearMob.Hero.NodeId = nearTile;
        nearMob.Hero.Hp = 2;
        nearMob.Hero.MaxHp = 2;
        p.Hero.SkillCds[skId] = 2;
        p.Hero.UseCardMaxNum = 3;
        Card(f, p, 21012);
        await g.HandleUseEffectCardAsync(10, new UseEffectCardC2S { CardId = 21012, TargetIds = { nearMob.Id } }, p.Id);
        Require(nearMob.Hero.Hp == 0, "near monster should be defeated by laser");
        Require(!UsableCards(g, p.Hero).Contains(21013),
            $"21013 should lose gold border after nearMob dies; cards=[{string.Join(",", p.Hero.Cards.Select(c => c.CardId))}]");
        // 若击杀奖励掉落了额外手牌，只保留超射程板砖(21013)后验证后续流程进入手动掷骰（绝不自动移动）
        for (int i = p.Hero.Cards.Count - 1; i >= 0; i--)
            if (p.Hero.Cards[i].CardId != 21013) p.Hero.Cards.RemoveAt(i);
        await Call(g, "PromptPostEffectCardNextActionLockedAsync", p);
        Require(PendingCommand(g) == CmdIds.ThrowDiceC2S,
            $"expected ThrowDiceC2S after last valid target dies, got {PendingCommand(g)}, usable=[{string.Join(",", UsableCards(g, p.Hero))}], skillReady={(bool)Invoke(g, "CanUseActiveSkill", p)}");
        var afterKillDice = ThrowDiceC2S.Parser.ParseFrom(LastTicket(f, CmdIds.ThrowDiceC2S).Data);
        Require(!afterKillDice.IsMoveNow && !afterKillDice.IsNoOper,
            "post-kill transition must wait for manual move click");
    }
}
