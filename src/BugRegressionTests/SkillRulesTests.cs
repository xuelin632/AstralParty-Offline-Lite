using Google.Protobuf;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    private static async Task RestockThreshold()
    {
        using var f = F(108, 10801);
        var p = f.Player;
        var g = f.Game;
        var h = p.Hero;
        for (int i = 0; i < 5; i++)
        {
            h.Cards.Clear();
            for (int j = 0; j < 5; j++) Card(f, p, 10001);
            h.SkillCds[10801] = 0;
            await Cast(f);
            if (i == 3) Require(Buff(p, 1081201) == 24 && h.SelectRelics.Count == 0, "Early chip");
        }
        Require(h.SelectRelics.Count == 0 && Buff(p, 1081201) == 30, "Restock fired mid-turn");
        await Call(g, "EndCurrentTurnLockedAsync");
        var menu = SelectRelicC2S.Parser.ParseFrom(LastRelicPrompt(f).Single().Data);
        Require(menu.Relics.Count == 3 && Buff(p, 1081201) == 5, "Restock choices or remainder");
        await g.HandleSelectRelicAsync(31, new SelectRelicC2S { Idx = 1 }, p.Id);
        Require(h.SelectRelics.Count == 1 && f.Sink.Frames.Select(x => x.Message).OfType<SelectRelicS2C>().Last().RelicId == menu.Relics[1], "Restock ignored selection");
        int before = Buff(p, 1081201);
        var hand = (HeroAttrEffect)Invoke(g, "BuildCardChangeEffect", p.Id, h);
        await Call(g, "PushHeroAttrsLockedAsync", p.Id, CauseOrigin.Types.source.Unknown, 0L, new[] { hand });
        Require(h.SelectRelics.Count == 1 && Buff(p, 1081201) == before, "Hand sync counted twice");
    }

    private static async Task PullBoundary()
    {
        foreach (var (attack, hp) in new[] { (6, 12), (7, 5) })
        {
            using var f = F(109, 10901);
            f.First.Hero.Hp = hp;
            f.Player.Hero.Attack = attack;
            await f.Game.HandleUseEffectCardAsync(2, new UseEffectCardC2S
            {
                UseSkill = true, SkillId = 10903, TargetIds = { f.First.Id }
            }, f.Player.Id);
            Require(f.Player.Hero.UseSkillNum == 1 && f.First.Hero.Hp == hp - 5, "Pull did not hit");
            Require(f.Player.Hero.SkillCds[10903] == _configs.Skill.InfoDict[10903].Round - (hp == 5 ? 2 : 0),
                "Kill should reduce pull cooldown by two");
            Require(f.Sink.BattlePrompts().Length == 0, "Challenge without surviving target or attack > 6");
        }
    }

    private static async Task AbyssEntry()
    {
        using var f = F(129);
        f.Game.Room.MapType = 1;
        f.Game.Room.Monsters.Clear();
        var x = Add(f, 113, 6);
        x.Hero.TeamId = 11;
        await Cast(f, node: 3);
        x.Hero.NodeId = 2;
        bool Enter() => (bool)Invoke(f.Game, "ApplyAbyssEntry", x, true, new List<HeroAttrEffect>());
        Require(Enter() && !Enter() && Buff(x, 1290101) == 1, "Stop must fire once per round");
    }

    private static async Task SkillRule(int role, bool pvp)
    {
        using var f = F(role, pvp ? 0 : _configs.GetHeroBreakIds(role).FirstOrDefault());
        var g = f.Game;
        var p = f.Player;
        var h = p.Hero;
        var ally = Add(f, role == 113 ? 123 : 113, 3);
        var enemy = f.First;
        var other = f.Second;
        if (pvp)
        {
            f.Game.Room.MapType = 1;
            f.Game.Room.Monsters.Clear();
        }
        else g.Room.MapId = 82007;
        foreach (var e in new[] { enemy, other })
        {
            e.Hero.NodeId = e == enemy ? 3 : 6;
            e.Hero.Hp = e.Hero.MaxHp = 20;
            e.Hero.PlayerId = e.Id;
            e.Hero.Gold = 10;
            if (!pvp) continue;
            e.Hero.HeroId = 106;
            e.Hero.MonsterType = 0;
            e.Hero.TeamId = 11;
            e.IsBot = false;
            g.Room.Players.Add(e);
        }
        h.Attack = 7;
        h.Defense = 3;
        h.Hp = 6;
        h.Gold = 20;
        int skill = (int)Invoke(g, "GetPlayerActiveSkillId", p);
        async Task Request(long target = 0, int node = 0, long shadow = 0, params int[] cards)
        {
            var req = new UseEffectCardC2S { UseSkill = true, SkillId = skill };
            if (target != 0) req.TargetIds.Add(target);
            if (node != 0) req.TargetNodeIds.Add(node);
            if (shadow != 0) req.LandBuffUniqueIds.Add(shadow);
            req.CardUniqueIds.AddRange(cards);
            await g.HandleUseEffectCardAsync(50, req, p.Id);
        }
        void Rejected() => Require(h.UseSkillNum == 0 && h.SkillCds.GetValueOrDefault(skill) == 0, "Invalid choice consumed skill");
        Task Play(int card, Player target) => Call(g, "ResolveEffectCardLockedAsync", p,
            new UseEffectCardC2S { CardId = card, TargetIds = { target.Id } }, false, false);
        switch (role)
        {
            case 101:
                await Call(g, "OpenShopForPlayerLockedAsync", p);
                Require(h.Gold == 21, "Missing shop visit");
                await g.HandlePveShopBuyAsync(3, new PVEShopBuyC2S { AssistPlayer = ally.Id }, p.Id);
                var shop = PVEShopBuyC2S.Parser.ParseFrom(f.Sink.Pushes.OfType<PredictActionS2C>().Last().Actions.Single().Data);
                int index = shop.TalentSkillFreeCard.IndexOf(true);
                Require(index >= 0 && shop.TalentSkillFreeCard.Count == shop.Cards.Count, "Discount missing from prompt");
                int old = h.Gold;
                await g.HandlePveShopBuyAsync(4, new PVEShopBuyC2S { BuyCards = { index } }, p.Id);
                Require(h.Gold == old - 1 && h.Cards.Count == 1, "Discounted slot price");
                break;
            case 107: case 112: case 114 when !pvp: case 115: case 120 when !pvp: case 123 when !pvp:
            case 124 when !pvp: case 125 when !pvp: case 127: case 307:
                await Request(role is 107 or 112 or 123 or 124 ? enemy.Id : ally.Id);
                Rejected();
                Require(ally.Hero.Hp == 10 && !B(ally).Any() && Get<object>(g, "_battle") == null, "Wrong side accepted");
                if (role is 115 or 307)
                {
                    enemy.Hero.NodeId = 13;
                    await Request(enemy.Id);
                    Rejected();
                }
                if (role == 123)
                {
                    await Cast(f, target: ally.Id);
                    await Play(20027, ally);
                    Require(ally.Hero.Attack == 6 && Buff(ally, 1131201) == 1, "Overflow or sister focus");
                }
                if (role == 120)
                {
                    enemy.Hero.NodeId = 10;
                    await Cast(f, target: enemy.Id);
                    Require(h.Cards.Count == 1 && B(p).Contains(1201302), "Long shot missed firewall");
                }
                break;
            case 108:
                for (int i = 0; i <= _configs.GetHandCardLimit(g.Room.MapType); i++) Card(f, p, 10001);
                await Call(g, "TryPromptAbandonCardIfOverflowLockedAsync", p, null);
                if (!pvp)
                {
                    Require(PendingCommand(g) != CmdIds.AbandonCardC2S, "Unexpected mid-turn discard");
                    await Call(g, "EndCurrentTurnLockedAsync");
                }
                Require(PendingCommand(g) == CmdIds.AbandonCardC2S, "Mimi overflow prompt");
                int beforeDiscard = h.Cards.Count;
                await g.HandleAbandonCardAsync(1, new AbandonCardC2S { CardUniqueIds = { h.Cards[0].UniqueId } }, p.Id);
                Require(h.Gold == 21 && h.Cards.Count == beforeDiscard - 1, "Discard reward");
                break;
            case 109:
                if (pvp)
                {
                    await Play(20014, p);
                    Require(g.Room.LandBuffs[1].Buffs.Count == 1, "No trash summon");
                    break;
                }
                await Request(ally.Id);
                Rejected();
                await Cast(f, target: enemy.Id);
                Require(enemy.Hero.Hp == 15 && enemy.Hero.NodeId == 1 && f.Sink.BattlePrompts().Single() == enemy.Id, "Pull prompt");
                await g.HandleAskBattleAsync(51, new AskBattleC2S { IsBattle = true }, ally.Id);
                long question = Get<long>(Get<object>(g, "_pending"), "Sn");
                await g.HandleAskBattleAsync(52, new AskBattleC2S { IsBattle = true, Info = new ActionInfo { Sn = question + 1 } }, p.Id);
                Require(f.Sink.Frames.Single(x => x.UpSn == 52).Error != 0 && Get<object>(g, "_battle") == null &&
                    Get<long>(Get<object>(g, "_pending"), "Sn") == question, "Wrong prompt started a fight");
                f.RequireTarget(enemy.Id);
                await f.Decline();
                await CheckSkillMenuAndSkip(f);
                break;
            case 111:
                await Begin(f);
                h.NodeId = 5;
                var uid = g.Room.LandBuffs[1].Buffs.Keys.Single();
                if (!pvp)
                {
                    await Request(shadow: uid + 1);
                    Rejected();
                }
                await Request(shadow: pvp ? 0 : uid);
                Require(h.NodeId == (pvp ? 5 : 1) && h.Attack == 8 && h.Defense == (pvp ? 4 : 3), "Shadow selection or count");
                break;
            case 113:
                await Cast(f);
                Require(h.Attack == 7 && Cards(ally).Contains(20027), "Focus condition or partner missing");
                await End(f);
                Require(Buff(p, 1131201) == 1 && h.Attack == 9, "No focus");
                var effects = new List<HeroAttrEffect>();
                await Call(g, "ChangeFocus", p, 6, effects);
                Require(Buff(p, 1131201) == 5, "Focus cap");
                other.Hero.NodeId = 2;
                await Call(g, "ResolveFocusStrike", p, enemy, 10, effects, new List<Player>());
                Require(other.Hero.Hp == 11 && Buff(p, 1131201) == 3, "Only two extra stacks are spent on impact");
                await Call(g, "FinishChallengeAsync", p, enemy);
                Require(other.Hero.Hp == 11 && Buff(p, 1131201) == 2, "Focus splash");
                break;
            case 114:
                enemy.Hero.Hp = 10;
                await Cast(f, target: enemy.Id);
                await Call(g, "ProcessTurnStartBuffsLockedAsync", enemy);
                await Call(g, "ProcessTurnStartBuffsLockedAsync", enemy);
                Require(enemy.Hero.Hp == 10, "Destiny must not expire on turn start");
                Invoke(g, "DecayLanDestinyOnActionEndLocked", enemy, new List<HeroAttrEffect>());
                Invoke(g, "DecayLanDestinyOnActionEndLocked", enemy, new List<HeroAttrEffect>());
                Require(enemy.Hero.Hp == 14, "Expired vulnerability");
                break;
            case 118:
                for (int i = 0; i < 6; i++)
                {
                    Card(f, p, 10002);
                    int key = h.Cards.Single().UniqueId;
                    if (i == 0)
                    {
                        await Request(ally.Id);
                        await Request(ally.Id, 0, 0, key, key);
                        Rejected();
                    }
                    h.SkillCds[skill] = 0;
                    await Request(ally.Id, 0, 0, key);
                }
                Require(h.Attack == 8 && h.Defense == 4 && h.SalaryNum == 6 && ally.Hero.SalaryNum == 6, "Starlight threshold");
                while (ally.Hero.Cards.Count < 8) Card(f, ally, 10001);
                Card(f, p, 10001);
                h.SkillCds[skill] = 0;
                int gift = h.Cards.Single().UniqueId;
                await Request(ally.Id, 0, 0, gift);
                Require(h.Cards.Count == 0 && h.UseSkillNum == 7 && h.Gold == 27 && ally.Hero.Cards.Any(c => c.UniqueId == gift)
                    && PendingCommand(g) != CmdIds.AbandonCardC2S, "The gift cannot interrupt another seat");
                await CheckOwnerOverflow(f, ally);
                await g.HandleAbandonCardAsync(51, new AbandonCardC2S { CardUniqueIds = { gift } }, ally.Id);
                Require(ally.Hero.Cards.Count == _configs.GetHandCardLimit(g.Room.MapType) && !ally.Hero.Cards.Any(c => c.UniqueId == gift),
                    "Gift discard did not resolve");
                break;
            case 119:
                Card(f, p, 20001);
                await Request(cards: new[] { h.Cards[0].UniqueId });
                Rejected();
                Require(h.Cards.Count == 1, "Effect card discarded");
                break;
            case 120:
                await Request(enemy.Id);
                Rejected();
                enemy.Hero.NodeId = 10;
                await Begin(f);
                Require(h.Cards.Count == 1 && h.Attack == 8 && h.Defense == 4, "Firewall");
                await Cast(f, target: enemy.Id);
                Require(Get<object>(g, "_battle") != null && Get<bool>(g, "_returnToPreMovePhaseAfterRemoteBattle"), "No remote return");
                break;
            case 121:
                Get<CancellationTokenSource>(g, "_roomCts").Cancel();
                await Call(g, "ResolveRandomEventAndEndTurnAsync", p.Id, 30008);
                Require(Cards(p).Contains(20031), "Event page");
                await Play(20031, enemy);
                Card(f, p, 20031);
                await Play(20031, other);
                Require(enemy.Hero.Hp == 18 && other.Hero.Hp == 17, "Permanent page growth");
                break;
            case 122: case 130:
                Card(f, p, 10001);
                Card(f, p, 10002);
                await Request(node: 14);
                Rejected();
                Require(h.Cards.Count == 2 && g.Room.LandBuffs.Count == 0, "Invalid placement");
                break;
            case 123:
                await Call(g, "GrantDiceCardsAsync", p, new[] { 1, 6 });
                Require(Cards(p).SequenceEqual(new[] { 20028, 20027 }), "Fortune dice");
                h.Hp = h.MaxHp;
                await Cast(f);
                await Play(20027, p);
                Require(h.Gold == 22, "Blessing overflow");
                break;
            case 124:
                await Call(g, "GainFoxlightLocked", p, 2, new List<HeroAttrEffect>());
                Require(Buff(p, 1241101) == 1, "Foxfire missing");
                await Call(g, "GainFoxlightLocked", p, 2, new List<HeroAttrEffect>());
                enemy.Hero.Buffs[1] = new Buff { UniqueId = 1, BuffId = 1241101, Progress = 1 };
                await Cast(f, target: enemy.Id);
                Require(enemy.Hero.Gold == 8 && h.Gold == 22, "Foxfire theft");
                break;
            case 125:
                await Cast(f, target: enemy.Id);
                Require(h.Attack == 7 && (int)Invoke(g, "LimitWeaknessDie", enemy, 6) == 3, "Weakness cap");
                await Call(g, "ResolveStrikeBuffsLocked", p, enemy, false, false, false, new List<HeroAttrEffect>());
                Require((int)Invoke(g, "LimitWeaknessDie", enemy, 6) == 6, "Weakness persisted");
                break;
            case 126:
                other.Hero.NodeId = 4;
                for (int i = 0; i < 4; i++) Card(f, enemy, 10001);
                for (int i = 0; i < 3; i++) Card(f, other, 10001);
                await Cast(f);
                Require(enemy.Hero.Hp == 20 && other.Hero.Hp == 18 && Cards(enemy).Length == 3 && Cards(other).Length == 2, "Pre-discard threshold");
                break;
            case 128:
                other.Hero.NodeId = 4;
                await Cast(f, dice: 5);
                await g.HandleThrowDiceAsync(1, new(), p.Id);
                await ConfirmSingleExitMoveAsync(f);
                await Until(() => PendingCommand(g) == CmdIds.AskBattleC2S, "Charge prompt");
                Require(h.NodeId == 6 && enemy.Hero.NodeId == 6 && other.Hero.NodeId == 6 && enemy.Hero.Defense == 0, "Charge carry");
                await f.Decline();
                f.RequireTarget(other.Id);
                break;
            case 129:
                await Cast(f, node: 3);
                Require(g.Room.LandBuffs.Count == 3 && enemy.Hero.Hp == 19 && Buff(enemy, 1290101) == 1, "Abyss hit/slow");
                await Call(g, "ClearAbyssZonesAsync", p.Id);
                Require(g.Room.LandBuffs.Values.Sum(x => x.Buffs.Count) == 1, "Tentacle should persist");
                break;
            case 301:
                await Cast(f);
                Require(h.Hp == 6 && h.Gold == 22, "Counted non-fans");
                break;
            case 303:
                foreach (int card in new[] { 10001, 10002, 20001 }) Card(f, p, card);
                await Request(ally.Id, 0, 0, h.Cards[0].UniqueId);
                Rejected();
                Require(h.Cards.Count == 3, "Partial drink");
                await Request(ally.Id, 0, 0, h.Cards.Select(c => c.UniqueId).ToArray());
                Require(h.UseSkillNum == 1 && h.Gold == 23, "Complete drink");
                break;
            case 304:
                h.NodeId = 3;
                h.BackNodeId = 2;
                await Cast(f);
                Require(h.Attack == 7 && h.BackNodeId == -1 && h.FrontNodeIds.Contains(2), "Cannot reverse");
                break;
            case 305:
                await Call(g, "OnPlayerMoveDiceRolledLockedAsync", p, 6);
                Require(h.Gold == 21, "Six-step reward");
                break;
            case 306:
                await Cast(f, node: 6);
                Require(enemy.Hero.NodeId == 6 && enemy.Hero.Hp == 18 && other.Hero.Hp == 18, "Destination damage");
                break;
            case 308:
                await Call(g, "InitHero307And308PassivesOnMatchStartLocked");
                await Cast(f, target: ally.Id);
                await g.HandleHero308DiscoverCardRawAsync(7, new SelectCardC2S { Idx = 999 }.ToByteArray(), p.Id);
                Require(PendingCommand(g) == CmdIds.SelectCardC2S && Cards(ally).Length == 0, "Invalid discover consumed");
                await g.HandleHero308DiscoverCardRawAsync(8, Array.Empty<byte>(), p.Id);
                await g.HandleHero308DiscoverCardRawAsync(9, Array.Empty<byte>(), p.Id);
                Require(Cards(ally).Length == 1 && Cards(p).Length == 1, "Discovery replay or zero index");
                break;
            default: throw new ArgumentOutOfRangeException(nameof(role));
        }
    }
}
