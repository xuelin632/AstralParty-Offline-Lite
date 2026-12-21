using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

internal static partial class Program
{
    // 直接提交本次战斗结果，隔离随后自动触发的落地和下一回合。
    private static async Task SettleTestStrike(Fixture f, int damage = 1, bool counter = false, int chain = 0)
    {
        var battle = Value(f.Game, "_battle");
        Set(battle, "PendingDamage", damage);
        Set(battle, "PendingChainDamage", chain);
        Set(battle, "PendingNeedFightBack", counter);
        Set(f.Game, "_inMonsterPhase", true);
        await Call(f.Game, "FinalizeSingleStrikeAndNextAsync");
        Set(f.Game, "_inMonsterPhase", false);
    }

    private static readonly (string Name, Func<Task> Run)[] HeroAuditCases =
    {
        ("技能体检 FullHeal", AuditFullHeal),
        ("技能体检 Fan", AuditFan),
        ("技能体检 Warmth", AuditWarmth),
        ("技能体检 Ash", AuditAsh),
        ("技能体检 Komachi", AuditKomachi),
        ("技能体检 ControlledDice false", () => AuditControlledDice(false)),
        ("技能体检 ControlledDice true", () => AuditControlledDice(true)),
        ("技能体检 Pool 2026", () => AuditPool(2026)),
        ("技能体检 Pool 2027", () => AuditPool(2027)),
        ("技能体检 Pool 1033", () => AuditPool(1033)),
        ("技能体检 Papara", AuditPapara),
        ("技能体检 SelfDamage", AuditSelfDamage),
        ("技能体检 Shield false", () => AuditShield(false)),
        ("技能体检 Shield true", () => AuditShield(true)),
        ("技能体检 Slimes", AuditSlimes),
        ("技能体检 Slows 109", () => AuditSlows(109)),
        ("技能体检 Slows 112", () => AuditSlows(112)),
        ("技能体检 Counter 113", () => AuditCounter(113)),
        ("技能体检 Counter 120", () => AuditCounter(120)),
        ("技能体检 Counter 306", () => AuditCounter(306)),
        ("技能体检 Splash false", () => AuditSplash(false)),
        ("技能体检 Splash true", () => AuditSplash(true)),
        ("技能体检 Stats 118", () => AuditStats(118)),
        ("技能体检 Stats 120", () => AuditStats(120)),
        ("技能体检 DicePassive 105, true", () => AuditDicePassive(105, true)),
        ("技能体检 DicePassive 105, false", () => AuditDicePassive(105, false)),
        ("技能体检 DicePassive 123, true", () => AuditDicePassive(123, true)),
        ("技能体检 DicePassive 123, false", () => AuditDicePassive(123, false)),
        ("技能体检 AllyBlessing", AuditAllyBlessing),
        ("技能体检 Descent false", () => AuditDescent(false)),
        ("技能体检 Descent true", () => AuditDescent(true)),
        ("技能体检 Dragon", AuditDragon),
        ("技能体检 DragonPvp", AuditDragonPvp),
        ("技能体检 BonniePvp", AuditBonniePvp),
        ("技能体检 Investigation", AuditInvestigation),
        ("技能体检 Roadblock false", () => AuditRoadblock(false)),
        ("技能体检 Roadblock true", () => AuditRoadblock(true)),
        ("技能体检 BotCharge", AuditBotCharge),
        ("技能体检 Abyss", AuditAbyss),
        ("技能体检 Fans false", () => AuditFans(false)),
        ("技能体检 Fans true", () => AuditFans(true)),
        ("技能体检 Drink", AuditDrink),
        ("技能体检 Pass 304", () => AuditPass(304)),
        ("技能体检 Pass 305", () => AuditPass(305)),
        ("技能体检 Throw", AuditThrow),
        ("技能体检 Shop", AuditShop),
        ("技能体检 Fanny", AuditFanny),
        ("技能体检 Mimi", AuditMimi),
        ("技能体检 Panda", AuditPanda),
        ("技能体检 Taunt", AuditTaunt),
        ("技能体检 Echo", AuditEcho),
        ("技能体检 Hands 113", () => AuditHands(113)),
        ("技能体检 Hands 115", () => AuditHands(115)),
        ("技能体检 Hands 116", () => AuditHands(116)),
        ("技能体检 Hands 121", () => AuditHands(121)),
        ("技能体检 Ram", AuditRam),
        ("技能体检 Megas", AuditMegas),
        ("技能体检 Moses", AuditMoses),
        ("技能体检 Hiro", AuditHiro),
        ("技能体检 Wisdom", AuditWisdom),
        ("技能体检 Dash", AuditDash),
        ("技能体检 双骰 11902", () => AuditLukaDirection(false)),
        ("技能体检 双骰 11903", () => AuditLukaDirection(true)),
        ("技能体检 满血葫芦酒", () => AuditDrinkHeal(13012, 2, 3)),
        ("技能体检 满血仙酿", () => AuditDrinkHeal(13013, 3, 4)),
        ("技能体检 取长补短", AuditBalance),
        ("技能体检 PVP治愈", AuditCure),
        ("技能体检 墨影传送", () => AuditShadow(false)),
        ("技能体检 墨影收招", () => AuditShadow(true)),
        ("技能体检 爱意移速", AuditLove),
        ("技能体检 原地复活不漂移", AuditReviveInPlace)
    };

    private static Player Rival(Fixture f, int id = 102, int node = 2)
    {
        f.Game.Room.MapType = 1;
        f.Game.Room.Monsters.Clear();
        var r = Add(f, id, node);
        r.Hero.TeamId = 11;
        return r;
    }

    private static void FillHand(Fixture f, Player player)
    {
        while (player.Hero.Cards.Count < _configs.GetHandCardLimit(f.Game.Room.MapType))
            Card(f, player, 10001);
    }

    private static void Defeat(Fixture f, Player victim, Player killer = null)
    {
        victim.Hero.Hp = 0;
        Invoke(f.Game, "HandleHeroKilledLocked", killer, victim, new List<HeroAttrEffect>());
    }

    private static IEnumerable<HeroAttrEffect> Changes(Fixture f) =>
        f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().SelectMany(x => x.EffectDatas);

    private static async Task AuditFullHeal()
    {
        using var f = F(123);
        AuditMonster(f, 82015, 1046);
        Seed(f, 10460101, 1);
        Seed(f, 10490101, 2);
        Seed(f, 1230201, 1);
        var p = f.Player;
        var fx = new List<HeroAttrEffect>
        {
            new() { PlayerId = p.Id, Hp = new HeroHpChangeS2C { PlayerId = p.Id, OriHp = 10,
                ChangeHp = 3, RealChangeHp = 0, CurrHp = 10, RealHp = 10, MaxHp = 10 } }
        };
        await Call(f.Game, "PrepareHeroAttrsLocked", 0L, fx);
        Require(Buff(p, 10460101) == 2 && Buff(p, 10490101) == 1 && p.Hero.Attack == 6, "满血治疗只应触发一次");
        fx.Clear();
        p.Hero.Hp = 9;
        Invoke(f.Game, "HealWithOverflowLocked", p, 3, fx);
        Invoke(f.Game, "PrepareHeroAttrsLocked", 0L, fx);
        Require(p.Hero.Attack == 9 && fx[0].Hp is { OriHp: 9, CurrHp: 10, RealHp: 10, ChangeHp: 3 }, "部分溢出量错误");
    }

    private static async Task AuditFan()
    {
        using var f = F(123);
        AuditMonster(f, 82015, 1049);
        Seed(f, 10490101, 4);
        Seed(f, 1230201, 1);
        f.Player.Hero.SelectRelics[50069] = true;
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game, "ComputeRelicBattleStartBonusesLocked", f.Game.Room.Monsters.Single(), f.Player, false, fx);
        await Call(f.Game, "PrepareHeroAttrsLocked", 0L, fx);
        Require(fx.Single(x => x.Hp != null).Hp is { ChangeHp: 3, OriHp: 10, CurrHp: 10 }
            && Buff(f.Player, 10490101) == 0 && f.Player.Hero.Attack == 6, "先消耗三层，再由治疗消一层");
    }

    private static async Task AuditWarmth()
    {
        using var f = F(103);
        f.Game.Room.MapId = 82015;
        Seed(f, 10490101, 3);
        await Call(f.Game, "EndCurrentTurnLockedAsync");
        Require(f.Player.Hero.Hp == 8 && Buff(f.Player, 10490101) == 3, "回合末应扣两血并保留温焰");
    }

    private static async Task AuditAsh()
    {
        using var f = F(104);
        Card(f, f.Player, 21022);
        foreach (bool skill in new[] { false, true })
        {
            await f.Game.HandleUseEffectCardAsync(91, new UseEffectCardC2S { CardId = 21022, UseSkill = skill, SkillId = 10401 }, 1);
            Require(f.Sink.Frames.Last() is { UpSn: 91, Error: not 0 } && Cards(f.Player).Single() == 21022
                && f.Player.Hero.UseSkillNum == 0 && ChipCount(f, "_turnCardUsedCount") == 0, "非法灰烬请求必须无副作用");
        }
    }

    private static async Task AuditKomachi()
    {
        using var f = F(104, 10401);
        for (int i = 1; i <= 6; i++)
        {
            await PlayChipCard(f, 21003, f.Player);
            Require(Buff(f.Player, 1041201) == i / 3 && Buff(f.Player, 1041101) == i % 3, "复制进度和增伤不同步");
        }
        Require(B(f.Player).Count(x => x == 1041201) == 1 && Cards(f.Player).Length == 2, "重复增伤图标或缺少复制牌");
    }

    private static async Task AuditControlledDice(bool bot)
    {
        using var f = F(119, 11901);
        await Cast(f);
        Get<Dictionary<long, int>>(f.Game, "_turnFixedDice")[1] = 4;
        f.Player.IsBot = bot;
        if (bot) _ = (Task)Invoke(f.Game, "ExecuteBotTurnAsync", 1L);
        else await f.Game.HandleThrowDiceAsync(0, new ThrowDiceC2S(), 1);
        var roll = f.Sink.Pushes.OfType<ThrowDiceS2C>().Single();
        Require(roll.ForceDir && roll.IsControlMovePoint && roll.Vals.Single() == 4 &&
            !Get<HashSet<long>>(f.Game, "_lukaDice").Contains(1), "遥控骰优先、突破方向、技能骰消耗");
    }

    private static async Task AuditPool(int id)
    {
        using var f = F(109);
        var g = f.Game;
        InitMap(f, id == 1033 ? 82014 : 82013, 3);
        if (id != 1033) await Call(g, "ResolveBranchVoteAsync", id);
        var t = g.Room.Monsters.First(m => m.Hero.HeroId == id);
        f.Player.Hero.NodeId = t.Hero.NodeId;
        bool Allowed() => (bool)Invoke(g, "ValidSkillSelection", f.Player,
            new UseEffectCardC2S { TargetIds = { t.Id }, SkillId = 10902 });
        Require(t.Hero.NotSelect && !Allowed() && !((IEnumerable<Player>)Invoke(g, "SkillEnemies", f.Player)).Contains(t),
            "特殊单位仍可选");
        if (id != 1033) return;
        foreach (int part in new[] { 1037, 1038, 1039 })
        {
            await Call(g, "OnBranchDefeatAsync", f.Player, Actor(part, part, 1, true));
            Require(Allowed() == (part == 1039), "护盾剩余层数与选敌不一致");
        }
        Require(!t.Hero.NotSelect && Changes(f).Any(x => x.PlayerId == t.Id && x.NotSelect is { NotSelect: false }), "缺破盾同步");
    }

    private static async Task AuditPapara()
    {
        using var f = F(106, 10601);
        var p = f.Player;
        await Cast(f);
        await End(f);
        Require(p.Hero.Attack == 5 && p.Hero.Hp == 10 && Status(p, 1060102) != null, "半血联动提前失效");
        var ren = Add(f, 107, 3);
        await Call(f.Game, "ResolveActiveSkillLockedAsync", ren, new UseEffectCardC2S { SkillId = 10703, TargetIds = { 1 } }, 0L);
        Require(Status(ren, 1071101) != null, "未识别半血联动");
        Seed(f, 1230201, 1);
        await Call(f.Game, "StartFightLockedAsync", p, f.First, true, false, 0);
        await SettleTestStrike(f, 4);
        Require(p.Hero.Attack == 7 && Changes(f).Any(x => x.Hp is { ChangeHp: 2, OriHp: 10, CurrHp: 10 }), "反击吸血溢出");
        await Begin(f);
        Require(Status(p, 1060101) == null && Status(p, 1060102) == null && p.Hero.Attack == 4, "半血状态未按时清理");
    }

    private static async Task AuditSelfDamage()
    {
        using var f = F(106);
        f.Player.Hero.Hp = 8;
        await Cast(f);
        Require(f.Player.Hero.Hp == 5 && f.Player.Hero.Attack == 5 &&
            Changes(f).Any(x => x.Hp is { OriHp: 8, ChangeHp: -3 }), "自损后未立即同步半血");
    }

    private static async Task AuditShield(bool pvp)
    {
        using var f = F(107);
        var target = pvp ? Rival(f) : f.Player;
        if (pvp)
        {
            await f.Game.HandleUseEffectCardAsync(1, new UseEffectCardC2S { UseSkill = true, SkillId = 10701, TargetIds = { target.Id } }, 1);
            Require(f.Player.Hero.UseSkillNum == 0 && !Cards(f.Player).Any(), "空手目标消耗冷却或白摸");
            Card(f, target, 20002);
        }
        await Cast(f, target: target.Id);
        await Begin(f);
        await Begin(f);
        int id = pvp ? 1071102 : 1071101;
        Require(Status(f.Player, id)?.KeepRound == 0, "鼠鼠盾图标提前消失");
        var fx = new List<HeroAttrEffect>();
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 5, fx);
        Require(f.Player.Hero.Hp == (pvp ? 8 : 10) && Status(f.Player, id) == null && ChipCount(f, "_turnDamageShield") == 0,
            "鼠鼠盾减伤或消耗异常");
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 1, fx);
        Require(f.Player.Hero.Hp == (pvp ? 7 : 9), "隐形护盾");
    }

    private static async Task AuditSlimes()
    {
        using var f = F(112, 11201);
        f.Player.Hero.CureNum = 12;
        await End(f);
        var tiles = f.Game.Room.LandBuffs.Where(x => x.Value.Buffs.Values.Any(b => b.BuffId == 1121104)).Select(x => x.Key).ToList();
        Require(tiles.Count == 2 && tiles.All(n => n >= 1 && n <= 4), "史莱姆数量或距离错误");
        var ally = Add(f, 104, tiles[0]);
        ally.Hero.Hp = 8;
        await Call(f.Game, "CollectMiniSlimesAsync", ally);
        await Call(f.Game, "CollectMiniSlimesAsync", ally);
        Require(ally.Hero.Hp == 9 && ally.Hero.CureNum == 1 && f.Game.Room.LandBuffs[tiles[0]].Buffs.Count == 0,
            "迷你史莱姆重复领取或未生效");
    }

    private static async Task AuditSlows(int id)
    {
        using var f = F(id);
        var r = Rival(f);
        int Speed() => (int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", r);
        await Cast(f, target: r.Id);
        if (id == 109) Require(r.Hero.NodeId == 1 && r.Hero.BackNodeId == -1 && r.Hero.FrontNodeIds.Contains(2), "拉人后方向错误");
        for (int i = 0; i < (id == 109 ? 1 : 2); i++)
        {
            await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", r);
            Require(Speed() == (id == 109 ? -2 : -3), "减速提前过期");
            await Call(f.Game, "OnPlayerMoveDiceRolledLockedAsync", r, 1);
            Require(Speed() == (id == 109 ? 0 : -3), "单次移动与整回合计时混用");
            await Call(f.Game, "ClearTurnTempBonusesLockedAsync", r.Id);
        }
        Require(Speed() == 0 && Status(r, id == 109 ? 1090101 : 1120101) == null, "减速残留");
    }

    private static async Task AuditCounter(int id)
    {
        using var f = F(id);
        var p = f.Player;
        if (id == 113) Invoke(f.Game, "ChangeFocus", p, 1, new List<HeroAttrEffect>());
        if (id == 120) Card(f, p, 10002);
        await Call(f.Game, "StartFightLockedAsync", p, f.First, false, true, 0);
        await SettleTestStrike(f, 1, true);
        await Until(() => f.Sink.Pushes.OfType<BattleS2C>().Any(x => x.Battle.FightBack), "未反击");
        var reply = f.Sink.Pushes.OfType<BattleS2C>().Last().Battle;
        Require(reply.Defender.InitDef == (id == 113 ? 3 : 1) && p.Hero.Attack == (id == 113 ? 4 : 2)
            && p.Hero.Cards.Count == (id == 120 ? 1 : 0), "反击阶段提前结算挑战被动");
        await SettleTestStrike(f);
        Require(p.Hero.Defense == 1 && Buff(p, 1131201) == 0 && p.Hero.Attack == (id == 306 ? 3 : 2)
            && p.Hero.Cards.Count == 0, "完整战斗结束后被动结算错误");
    }

    private static async Task AuditSplash(bool dodge)
    {
        using var f = F(113, 11301);
        var p = f.Player;
        Invoke(f.Game, "ChangeFocus", p, 5, new List<HeroAttrEffect>());
        await Call(f.Game, "StartFightLockedAsync", p, f.First, !dodge, false, 0);
        Get<Battle>(Value(f.Game, "_battle"), "Proto").Defender.Dodge = dodge;
        await SettleTestStrike(f, dodge ? 0 : 5, false, dodge ? 0 : 3);
        Require(Buff(p, 1131201) == (dodge ? 4 : 3) && f.Second.Hero.Hp == (dodge ? 10 : 6), "溅射混入连携伤害或闪避多扣层");
        Require(f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Any(x => x.Cause is { S: CauseOrigin.Types.source.Skill, Id: 11314 }
            && x.EffectDatas.Any(e => e.PlayerId == f.Second.Id && e.Hp?.ChangeHp == -4)) == !dodge, "溅射来源错误");
    }

    private static async Task AuditStats(int id)
    {
        using var f = F(id, id == 120 ? 12001 : 0);
        var g = f.Game;
        var p = f.Player;
        if (id == 118)
        {
            Rival(f);
            for (int i = 0; i < 2; i++)
            {
                var fx = new List<HeroAttrEffect>();
                Invoke(g, "AddEdgeGold", p, 1, fx);
                Invoke(g, "PrepareHeroAttrsLocked", 0L, fx);
            }
        }
        else
        {
            f.First.Hero.NodeId = f.Second.Hero.NodeId = 6;
            await Begin(f);
        }
        await End(f);
        g.Room.Round++;
        Invoke(g, "ExpireRoundChips", new List<HeroAttrEffect>());
        Require(p.Hero.Attack == 4 && p.Hero.Defense == (id == 118 ? 2 : 3), "跨大轮清空或叠加");
        if (id == 120)
        {
            Invoke(g, "DealMonsterHit", f.First, p, 3, new List<HeroAttrEffect>());
            Require(p.Hero.Hp == 8, "远程技能减伤缺失");
            Defeat(f, p);
            Require(Status(p, 1201302) == null, "防火墙倒地未清理");
        }
        else await Begin(f);
        Require(p.Hero.Attack == 2 && p.Hero.Defense == 1, "属性未按期回收");
    }

    private static async Task AuditDicePassive(int id, bool dodge)
    {
        using var f = F(id, id == 105 ? 10501 : 0);
        var p = f.Player;
        await Call(f.Game, "StartFightLockedAsync", f.First, p, false, false, 0);
        await f.Game.HandleBattleThrowDiceAsync(1, new BattleThrowDiceC2S { DevPoint = 3 }, f.First.Id);
        await f.Game.HandleBattleChoiceAsync(2, new BattleChoiceC2S { DevPoint = 1, Dodge = dodge }, p.Id);
        Require(id == 123 ? Cards(p).Single() == 20029 : Buff(p, 1051201) == 1, "守方骰子未触发");
        await Call(f.Game, "StartFightLockedAsync", p, f.First, false, true, 0);
        await f.Game.HandleBattleThrowDiceAsync(3, new BattleThrowDiceC2S { DevPoint = id == 123 ? 6 : 0 }, p.Id);
        Require(Get<Battle>(Value(f.Game, "_battle"), "Proto").Attacker.Point == 6 &&
            (id == 123 ? Cards(p).SequenceEqual(new[] { 20029, 20027 }) : Status(p, 1051201) == null), "攻骰触发或保底消耗错误");
    }

    private static async Task AuditAllyBlessing()
    {
        using var f = F(123);
        var a = Add(f, 101, 3);
        await Cast(f, target: a.Id);
        await End(f);
        a.Hero.CureNum = 3;
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", a);
        Require(a.Hero.Attack == 5 && Status(a, 1230201) != null, "队友满血治愈转攻失败");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", a.Id);
        Require(a.Hero.Attack == 2 && Status(a, 1230201) == null, "溢出加攻未收回");
    }

    private static async Task AuditDescent(bool pvp)
    {
        using var f = F(124);
        var t = pvp ? Rival(f) : Add(f, 101, 2);
        t.Hero.Gold = 8;
        if (pvp) Seed(f, 1241101, 3);
        await Cast(f, target: t.Id);
        await End(f);
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", t);
        Require(Status(t, pvp ? 1240102 : 1240202) != null && f.Player.Hero.Attack == (pvp ? 4 : 3)
            && t.Hero.Gold == (pvp ? 5 : 8), "降神生命期或夺币错误");
        if (pvp)
        {
            await Call(f.Game, "ClearTurnTempBonusesLockedAsync", t.Id);
            Require(Status(t, 1240102) == null && f.Player.Hero.Attack == 4, "目标和施法者期限未分离");
            await Begin(f);
        }
        else Defeat(f, f.Player);
        Require(f.Player.Hero.Attack == 2 && f.Player.Hero.Defense == 1 && Status(t, 1240202) == null, "降神残留");
    }

    private static async Task AuditDragon()
    {
        using var f = F(126);
        var p = f.Player;
        var ally = Add(f, 102, 2, 3);
        for (int i = 0; i < 3; i++) Card(f, p, 10001);
        await Cast(f);
        Require(p.Hero.Cards.Count == 4 && Cards(p).Contains(10012) && ally.Hero.Cards.Count == 5, "发牌前手牌阈值错误");
        foreach (int id in new[] { 10012, 10013 })
        {
            await Call(f.Game, "StartFightLockedAsync", p, f.First, false, true, 0);
            var battle = Value(f.Game, "_battle");
            var proto = Get<Battle>(battle, "Proto");
            if (id == 10013) Card(f, p, id);
            var card = p.Hero.Cards.First(x => x.CardId == id);
            Invoke(f.Game, "ApplyBattleCardEffectLocked", p, f.First, proto.Attacker, proto.Defender, true,
                card, _configs.Card.InfoDict[id], 1, new List<HeroAttrEffect>());
            Require(!Get<bool>(battle, "AllowCounter"), "撕咬或龙之咆哮未禁反击");
            if (id == 10013) Require(proto.Defender.InitDef == 0 && proto.Defender.MinDef >= 0 && f.First.Hero.Defense == 0, "负防御");
        }
    }

    private static async Task AuditDragonPvp()
    {
        using var f = F(126);
        var r = Rival(f, node: 6);
        await f.Game.HandleUseEffectCardAsync(1, new UseEffectCardC2S { UseSkill = true, SkillId = 12601 }, 1);
        Require(f.Player.Hero.UseSkillNum == 0, "四格无敌仍可释放");
        for (int i = 0; i < 2; i++) Invoke(f.Game, "DealEventDamageLocked", f.Player, 3, new List<HeroAttrEffect>());
        Require(f.Player.Hero.Hp == 5 && f.Player.Hero.Attack == 4 && Buff(f.Player, 1261101) == 2, "湖沼之王叠层错误");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", r.Id);
        Require(f.Player.Hero.Attack == 2 && Status(f.Player, 1261101) == null, "湖沼之王未随当前回合清除");
    }

    private static async Task AuditBonniePvp()
    {
        using var f = F(127);
        var r = Rival(f);
        await Cast(f, target: r.Id);
        Require(r.Hero.MarkNum == 2 && Status(r, 1270101)?.KeepRound == 0, "调查标记丢失");
        await Call(f.Game, "StartFightLockedAsync", f.Player, r, false, true, 0);
        Require(Get<Battle>(Value(f.Game, "_battle"), "Proto").Attacker.InitAtk == 5, "标记攻击少三点");
        Defeat(f, r, f.Player);
        Require(f.Player.Hero.Gold == 5 && f.Player.Hero.Cards.Count == 1 &&
            (bool)Invoke(f.Game, "IsCombatCard", f.Player.Hero.Cards.Single()), "调查目标奖励错误");
        r.Hero.Hp = 10;
        await Call(f.Game, "ResolveEventAsync", 1L, 12701, true);
        Require(f.Player.Hero.MarkNum == 2 && r.Hero.MarkNum >= 2, "隐匿调查全员标记缺失");
    }

    private static async Task AuditInvestigation()
    {
        using var f = F(127);
        var rin = Add(f, 121, 3);
        FillHand(f, rin);
        await Cast(f, target: f.First.Id);
        f.First.Hero.Hp = 0;
        await Call(f.Game, "ResolveInvestigationKillLockedAsync", rin, f.First);
        var pushes = f.Sink.Pushes;
        int eventAt = Array.FindIndex(pushes, x => x is TriggerEventS2C { EventId: 12702 });
        Require(eventAt >= 0 && Array.FindIndex(pushes, x => x is UpdateHeroAttrS2C { Cause.Id: 12702, Cause.S: CauseOrigin.Types.source.Event }) > eventAt,
            "调查属性先于事件");
        await Call(f.Game, "PromptThrowDiceLockedAsync", f.Player, false);
        Require(PendingCommand(f.Game) == CmdIds.ThrowDiceC2S && Cards(rin).Contains(20031), "书页打断了别人的行动");
        await CheckOwnerOverflow(f, rin);
        await f.Game.HandleAbandonCardAsync(6, new AbandonCardC2S(), rin.Id);
        Require(rin.Hero.Cards.Count == _configs.GetHandCardLimit(f.Game.Room.MapType), "书页超限未结算");
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", rin);
        Require(Status(rin, 1270202) != null, "隐匿提前消失");
        Defeat(f, rin);
        Require(Status(rin, 1270202) == null, "倒地未清隐匿");
    }

    private static async Task AuditRoadblock(bool pvp)
    {
        using var f = F(128);
        var g = f.Game;
        if (pvp)
        {
            Rival(f);
            g.Room.Round = 3;
            await Call(g, "StartRoundAsync");
            Require(Cards(f.Player).Contains(20010), "轮次奖励漏路障");
            f.Player.Hero.SkillCds[12801] = 3;
            await Call(g, "PlaceLandTrapLockedAsync", 1, 2100, f.Player.Id);
            await Call(g, "CrossRoadblockLockedAsync", f.Player, null);
            Require(Move(f) == 2 && f.Player.Hero.SkillCds[12801] == 1, "路障经过奖励错误");
            await Call(g, "OnPlayerMoveDiceRolledLockedAsync", f.Player, 4);
            Require(Move(f) == 0, "路障加速未消耗");
            return;
        }
        f.Player.Hero.UseCardMaxNum = 1;
        await PlayChipCard(f, 20033, f.Player);
        Require(f.Player.Hero.UseCardMaxNum == 2 && g.Room.LandBuffs[1].Buffs.Count == 1, "强化拒止漏加出牌数");
        Invoke(g, "ApplyChargeStat", f.Player, 1280202, 2, 0, new List<HeroAttrEffect>());
        Defeat(f, f.Player);
        Require(f.Player.Hero.Attack == 2 && Status(f.Player, 1280202) == null, "冲锋增益倒地残留");
    }

    private static async Task AuditBotCharge()
    {
        using var f = F(128);
        var g = f.Game;
        g.Room.MapId = 82013;
        f.First.Hero.HeroId = 2026;
        await Cast(f, dice: 5);
        f.Player.IsBot = true;
        f.Player.Hero.SelectRelics[50006] = true;
        await Call(g, "ExecuteBotTurnAsync", 1L);
        var dice = f.Sink.Pushes.OfType<ThrowDiceS2C>().First();
        Require(dice.IsControlMovePoint && dice.MovePoint == 5 && f.First.Hero.NodeId == 2 && f.Second.Hero.NodeId == 6, "Bot 冲锋错误");
    }

    private static async Task AuditAbyss()
    {
        using var f = F(129);
        await Cast(f, node: 3);
        Require(Changes(f).Single(x => x.SelectLand != null).SelectLand.NodeIds.SequenceEqual(new[] { 3 }), "深渊动画中心错误");
        Get<Dictionary<long, int>>(f.Game, "_turnMoveBonus").Clear();
        int old = Buff(f.First, 1291202);
        var hit = f.Sink.Pushes.OfType<UpdateHeroAttrS2C>().Last(m => m.EffectDatas.Any(e => e.Hp?.DamageType == 9));
        Require(hit.Cause.S == CauseOrigin.Types.source.LandBuff &&
            f.Game.Room.LandBuffs[3].Buffs.ContainsKey(hit.Cause.Id), "触须伤害未指向地块实例");
        await Call(f.Game, "ActivateTentaclesAsync", f.Player, 3, 1, new List<HeroAttrEffect>(), new List<Player>());
        Require(old > 0 && Buff(f.First, 1291202) == old + 1, "深渊减速未触发侵蚀");
        f.Game.Room.Round++;
        Invoke(f.Game, "ExpireRoundChips", new List<HeroAttrEffect>());
        Require(Buff(f.First, 1291202) == old + 1, "侵蚀跨轮丢失");
        await Begin(f);
        Require(Status(f.First, 1291202) == null, "侵蚀未在施法者下次行动前清除");
    }

    private static async Task AuditFans(bool pvp)
    {
        using var f = F(301, pvp ? 0 : 30101);
        var g = f.Game;
        var fx = new List<HeroAttrEffect>();
        if (pvp)
        {
            var r = Rival(f);
            g.Room.Monsters.Add(f.First);
            Invoke(g, "MarkFanAtBattle", f.Player, r, fx);
            Invoke(g, "MarkFanAtBattle", f.First, f.Player, fx);
            Require(Buff(f.Player, 3010101) == 2, "人和怪未计入粉丝");
            Defeat(f, f.Player);
            Require(Status(f.First, 3010102) == null && Status(r, 3010102) == null && Status(f.Player, 3010101) == null, "倒地未清粉丝");
            return;
        }
        var ally = Add(f, 105, 2);
        for (int i = 0; i < 9; i++)
        {
            var m = Actor(300001 + i, 1001, 2, true);
            g.Room.Monsters.Add(m);
            Invoke(g, "MarkFanAtBattle", f.Player, m, fx);
            Invoke(g, "MarkFanAtBattle", m, f.Player, fx);
            g.Room.Monsters.Remove(m);
        }
        await Cast(f);
        Require(Buff(f.Player, 3011201) == 9 && ally.Hero.Gold == 3 && f.Player.Hero.Gold == 10, "粉丝未去重或退场后清零");
    }

    private static async Task AuditDrink()
    {
        using var f = F(303);
        var a = Add(f, 104, 2);
        int Speed() => (int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", a);
        foreach (int id in new[] { 20002, 20014, 21022 }) Card(f, f.Player, id);
        FillHand(f, f.Player);
        Card(f, f.Player, 10001);
        int count = f.Player.Hero.Cards.Count;
        var req = new UseEffectCardC2S { UseSkill = true, SkillId = 30302, TargetIds = { a.Id } };
        req.CardUniqueIds.AddRange(f.Player.Hero.Cards.Take(3).Select(c => c.UniqueId));
        await f.Game.HandleUseEffectCardAsync(44, req, 1);
        Require(f.Player.Hero.Cards.Count == count && PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "重抽时吞牌或提前弃牌");
        await CheckOwnerOverflow(f, f.Player);
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", a);
        Require(Status(a, 3030101) != null && Status(a, 3031102) != null && Speed() == 3, "效果牌和诅咒牌未合并");
        await Call(f.Game, "ClearTurnTempBonusesLockedAsync", a.Id);
        Require(Status(a, 3030101) == null && Status(a, 3031102) == null && Speed() == 0, "调制残留");
    }

    private static async Task AuditPass(int id)
    {
        using var f = F(id);
        var p = f.Player;
        var a = id == 304 ? Rival(f) : Add(f, 306, 2);
        f.Game.Room.Monsters.Clear();
        if (id == 304)
        {
            Seed(f, 3041101, 5);
            p.Hero.Defense = 6;
            await Cast(f);
            Require(Buff(p, 3041101) == 0 && p.Hero.Defense == 1 && p.Hero.Attack == 8, "满层消耗后残留");
        }
        else
        {
            Seed(f, 3051202, 1);
            await Cast(f);
        }
        a.Hero.Hp = 7;
        a.Hero.Gold = 2;
        Set(f.Game, "_currentMoveRemaining", 2);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", p, 2);
        var frames = f.Sink.Pushes;
        int move = Array.FindIndex(frames, x => x is MoveS2C);
        int skill = id == 304 ? 30411 : 30512;
        Require(move >= 0 && Array.FindIndex(frames, x => x is UpdateHeroAttrS2C msg && msg.Cause.Id == skill) > move, "经过效果早于移动");
        if (id == 304) Require(a.Hero.Hp == 8 && a.Hero.Gold == 1, "交际花结算错误");
        else
        {
            Require(Array.FindIndex(frames, x => x is UpdateHeroAttrS2C { Cause.Id: 30513 }) > move, "缺挚友祝福演出");
            p.Hero.NodeId = a.Hero.NodeId;
            Invoke(f.Game, "CollectFriendVisits", p, new List<HeroAttrEffect>(), new List<HeroAttrEffect>());
            Require(Buff(a, 3051203) == 1 && Buff(a, 3051302) == 1 && (int)Invoke(f.Game, "GetEffectiveMoveBonusLocked", a) == 4, "两种移速应分别替换");
            Defeat(f, a);
            Defeat(f, p);
            Require(Status(a, 3051302) == null && Status(p, 3050101) == null, "飘浮与祝福倒地残留");
        }
    }

    private static async Task AuditThrow()
    {
        using var f = F(306);
        var a = Rival(f);
        Get<BoardMap>(f.Game, "_board").GetNode(4).LandType = (int)LandType.Hospital;
        await Cast(f, node: 4);
        Require(a.Hero.NodeId == 4 && a.Hero.Hp == 10, "医院免伤无效");
    }

    private static async Task AuditShop()
    {
        using var f = F(128);
        Add(f, 101, 2);
        await Call(f.Game, "OpenShopForPlayerLockedAsync", f.Player);
        var offers = Get<List<int>>(f.Game, "_currentShopOffers");
        Require(offers.Count == 3, "未突破商人错误增加队友商品");
        offers[0] = 20010;
        f.Player.Hero.Gold = 10;
        await f.Game.HandlePveShopBuyAsync(2, new PVEShopBuyC2S { BuyCards = { 0 } }, 1);
        Require(Cards(f.Player).Single() == 20033, "商店路障未转化");
    }

    private static async Task AuditFanny()
    {
        using var f = F(102, 10201);
        Add(f, 103, 3);
        f.Player.Hero.Hp = 2;
        await Call(f.Game, "ResolveEventAsync", 1L, 30009, true);
        Require(f.Player.Hero.Hp == 0 && Get<int>(f.Game, "_currentTurnIndex") == 1
            && !f.Sink.Pushes.OfType<PredictActionS2C>().Any(x => x.Actions.Any(a => a.PlayerId == 1)), "倒地芬妮仍收到操作");
    }

    private static async Task AuditMimi()
    {
        using var f = F(108, 10801);
        await Init(f);
        var p = f.Player;
        Require(p.Hero.Cards.Count == 4 && Get<Dictionary<long, HashSet<int>>>(f.Game, "_knownHands")[1]
            .SetEquals(p.Hero.Cards.Select(c => c.UniqueId)), "初始手牌未记账");
        p.Hero.Cards.Clear();
        Card(f, p, 10001);
        int gold = p.Hero.Gold;
        await Call(f.Game, "ResolveEventAsync", 1L, 30010, true);
        Require(p.Hero.Gold == gold + 1 && p.Hero.Cards.Count == 0, "事件丢弃战斗牌未回收");
    }

    private static async Task AuditPanda()
    {
        using var f = F(110);
        var other = Rival(f);
        Invoke(f.Game, "DealEventDamageLocked", f.Player, 1, new List<HeroAttrEffect>());
        Require(f.Player.Hero.Hp == 8, "非战斗伤害未加一");
        Seed(f, 1230101, 1);
        await Call(f.Game, "ResolveEventAsync", other.Id, 30008, true);
        Require(f.Player.Hero.Hp == 10 && f.Player.Hero.Gold == 2, "回血加二与溢出不兼容");
    }

    private static async Task AuditTaunt()
    {
        using var f = F(110, 11001);
        var other = Add(f, 105, 3);
        await Cast(f);
        Defeat(f, f.Player);
        var candidates = new List<Player> { other };
        Invoke(f.Game, "FilterTauntedTargetsLocked", f.First, candidates);
        Require(candidates.Single() == other, "倒地嘲讽导致怪物跳过行动");
    }

    private static async Task AuditEcho()
    {
        using var f = F(114);
        var a = Rival(f);
        await Cast(f, target: a.Id);
        Get<Dictionary<long, int>>(f.Game, "_vulnerableTargets")[a.Id] = 1;
        int Damage() => (int)Invoke(f.Game, "ApplyDirectDamageModsLocked", a, 2, new List<HeroAttrEffect>());
        Require(Damage() == 4, "宿命与狂暴未独立叠加");
        await Call(f.Game, "ProcessTurnStartBuffsLockedAsync", a);
        Require(Damage() == 3, "狂暴抢先结束了宿命");
    }

    private static async Task AuditHands(int id)
    {
        using var f = F(id, id == 115 ? 11501 : 0);
        var p = f.Player;
        FillHand(f, p);
        int count = p.Hero.Cards.Count;
        if (id == 115)
        {
            Invoke(f.Game, "SetMisakiSwordQiLocked", p, 3, new List<HeroAttrEffect>());
            await Cast(f, target: f.First.Id);
            Require(p.Hero.Cards.Count == count + 1 && p.Hero.Cards.Last().CardId == 10007 && Buff(p, 1151201) == 1 && Status(p, 1150101) == null, "满手名刀或剑气层数错误");
        }
        else if (id == 113)
        {
            var sister = Add(f, 123, 3);
            FillHand(f, sister);
            await Cast(f);
            Require(sister.Hero.Cards.Count == count + 1 && Cards(sister).Contains(20027), "姐妹联动漏发");
            await CheckOwnerOverflow(f, sister);
        }
        else if (id == 116)
        {
            await Cast(f);
            Require(p.Hero.Cards.Count == count + 3 && p.Hero.Cards.Count(c => c.IsTemp) == 3, "临时牌标记或数量错误");
            Require(!await (Task<bool>)Invoke(f.Game, "TryPromptAbandonCardIfOverflowLockedAsync", p, null), "临时牌挤占常规手牌上限");
            await End(f);
            Require(p.Hero.Cards.Count == count && !p.Hero.Cards.Any(c => c.IsTemp), "临时牌未回收");
        }
        else
        {
            await Cast(f);
            Require(Cards(p).Contains(20031) && PendingCommand(f.Game) != CmdIds.AbandonCardC2S, "主动书页应可先出牌");
            await Call(f.Game, "EndCurrentTurnLockedAsync");
            Require(PendingCommand(f.Game) == CmdIds.AbandonCardC2S, "行动结束仍超限应弃牌");
        }
    }

    private static async Task AuditRam()
    {
        using var f = F(119);
        var a = Rival(f);
        var b = Add(f, 106, 2);
        b.Hero.TeamId = 11;
        f.Game.Room.Monsters.Add(f.First);
        await Cast(f);
        Get<Dictionary<long, int>>(f.Game, "_vulnerableTargets")[a.Id] = 2;
        f.Player.Hero.MovePoint = 4;
        Set(f.Game, "_currentMoveRemaining", 4);
        await Call(f.Game, "ExecuteMoveStepsLockedAsync", f.Player, 2);
        Require(a.Hero.Hp == 7 && b.Hero.Hp == 8 && f.First.Hero.Hp == 8, "同格角色、野怪或易伤撞击错误");
    }

    private static async Task AuditMegas()
    {
        using var f = F(122);
        var g = f.Game;
        g.Room.MapId = 82013;
        f.First.Hero.HeroId = 2026;
        f.Second.Hero.NodeId = 8;
        bool CanCast() => (bool)Invoke(g, "ValidSkillSelection", f.Player, new UseEffectCardC2S { UseSkill = true, SkillId = 12202 });
        Card(f, f.Player, 20002);
        Require(!CanCast(), "一张牌不能轰炸");
        Card(f, f.Player, 20002);
        Require(!CanCast(), "六格内只有友军");
        f.Second.Hero.NodeId = 7;
        Require(CanCast(), "六格边界误拒");
        await Cast(f);
        Require(f.Second.Hero.Hp < 10 && f.First.Hero.Hp == 10, "轰炸误伤");
    }

    private static async Task AuditMoses()
    {
        using var f = F(125);
        Invoke(f.Game, "ChangePrecisionLocked", f.Player, 2, new List<HeroAttrEffect>());
        Defeat(f, f.Player);
        Require(Buff(f.Player, 1251201) == 2 && f.Player.Hero.Attack == 6, "精密技巧倒地被清");
        using var pvp = F(125);
        Rival(pvp);
        Seed(pvp, 1251102, 1);
        Defeat(pvp, pvp.Player);
        Require(Status(pvp.Player, 1251102) == null, "精密攻击倒地保留");
        await Task.CompletedTask;
    }

    private static async Task AuditHiro()
    {
        using var f = F(307);
        Invoke(f.Game, "DealMonsterHit", f.First, f.Player, 2, new List<HeroAttrEffect>());
        Require(Status(f.First, 3071402) != null, "直伤漏标记");
        f.Game.Room.MapType = 1;
        await Cast(f, target: f.Second.Id);
        Require(f.Second.Hero.Hp == 8, "野怪未受到正义审判");
    }

    private static async Task AuditWisdom()
    {
        using var f = F(308);
        var a = Add(f, 117, 2);
        a.Hero.SelectRelics[50005] = true;
        f.Player.Hero.SelectRelics[50041] = true;
        await Call(f.Game, "ResolveHero308DiscoverSelectionLockedAsync", f.Player, a, 30802, 20002);
        Require(a.Hero.CureNum == 2 && f.Player.Hero.CureNum == 2, "支援治疗漏触发");
        Require(Changes(f).Last(x => x.PlayerId == a.Id && x.AddMove != null).AddMove.CurrAddMove == 4, "面板未叠加筹码");
        await Call(f.Game, "OnPlayerMoveDiceRolledLockedAsync", a, 5);
        Require(Changes(f).Last(x => x.PlayerId == a.Id && x.AddMove != null).AddMove.CurrAddMove == 2, "移速消耗错误");
    }

    private static async Task AuditLukaDirection(bool upgraded)
    {
        using var f = F(119, upgraded ? 11901 : 0);
        await Cast(f);
        await f.Game.HandleThrowDiceAsync(0, new ThrowDiceC2S(), f.Player.Id);
        var roll = f.Sink.Pushes.OfType<ThrowDiceS2C>().Single();
        Require(roll.ForceDir == upgraded && !roll.IsControlMovePoint && roll.Vals.Count == 2 &&
            roll.Vals.All(x => x is >= 1 and <= 6), "技能骰面数或突破方向错误");
    }

    private static async Task AuditDrinkHeal(int summon, int heal, int bonus)
    {
        using var f = F(123);
        Seed(f, 1230201, 1);
        var owner = Add(f, 130, 3);
        await Call(f.Game, "PlaceLandTrapLockedAsync", 1, summon, owner.Id);
        await Call(f.Game, "ResolveCangliDrinksOnNodeLockedAsync", f.Player, 1);
        var hp = Changes(f).Single(x => x.Hp != null).Hp;
        Require(hp is { OriHp: 10, CurrHp: 10, RealHp: 10, DamageType: 9 } && hp.ChangeHp == heal &&
            f.Player.Hero.Attack == 2 + bonus + heal, "饮酒漏发满血治疗或重复转攻");
    }

    private static async Task AuditBalance()
    {
        using var f = F(123);
        var high = Add(f, 115, 3);
        high.Hero.MaxHp = high.Hero.Hp = 12;
        Seed(f, 1230201, 1);
        await Call(f.Game, "ResolveEventAsync", f.Player.Id, 30206, true);
        Require(Changes(f).Single(x => x.PlayerId == 1 && x.Hp != null).Hp is { ChangeHp: 4, OriHp: 10, CurrHp: 10 } &&
            f.Player.Hero.Attack == 6 && high.Hero.Hp == 8, "取长补短未按两名角色各自的生命上限结算");
    }

    private static async Task AuditCure()
    {
        using var f = F(123);
        Rival(f);
        Seed(f, 1230101, 1);
        f.Player.Hero.CureNum = 1;
        await Begin(f);
        Require(f.Player.Hero.Gold == 1 && f.Player.Hero.CureNum == 0 &&
            Changes(f).Single(x => x.Hp != null).Hp is { ChangeHp: 1, OriHp: 10, CurrHp: 10 }, "满血治愈未转星币");
    }

    private static async Task AuditShadow(bool pvp)
    {
        using var f = F(111);
        if (pvp) Rival(f);
        await Begin(f);
        f.Player.Hero.NodeId = 2;
        f.Player.Hero.BackNodeId = 3;
        await Cast(f, node: pvp ? 0 : 1);
        if (!pvp)
            Require(f.Player.Hero.NodeId == 1 && f.Player.Hero.BackNodeId == -1, "传送保留了旧方向");
        else
        {
            Require(Status(f.Player, 1110101) != null, "未吸收影子");
            await End(f);
            Require(Status(f.Player, 1110101) == null && f.Player.Hero.Attack == 2, "影子加成残留");
        }
    }

    private static async Task AuditLove()
    {
        using var f = F(302);
        await Init(f);
        f.Player.Hero.SelectRelics[50005] = true;
        await Cast(f);
        int Panel() => Changes(f).Last(x => x.AddMove != null).AddMove.CurrAddMove;
        Require(Move(f) == 4 && Panel() == 4, "爱意覆盖筹码移速");
        await End(f);
        Require(Move(f) == 2 && Panel() == 2 && Status(f.Player, 3020101) == null, "爱意行动结束未正确清理");
    }

    private static async Task AuditDash()
    {
        using var f = F(117, 11701);
        f.Player.Hero.SelectRelics[50004] = true;
        await Cast(f);
        Require(Move(f) == 4 && Changes(f).Last(x => x.AddMove != null).AddMove.CurrAddMove == 4, "茉莉移速汇总");
        int id = (int)Invoke(f.Game, "GetPlayerActiveSkillId", f.Player);
        f.Player.Hero.SkillCds[id] = 3;
        await Call(f.Game, "TriggerMoveAgainLandLockedAsync", f.Player, false);
        Require(f.Player.Hero.SkillCds[id] == 3, "仙酿错误减冷却");
        await Call(f.Game, "TriggerMoveAgainLandLockedAsync", f.Player, true);
        Require(f.Player.Hero.SkillCds[id] == 1, "疾行格没有减冷却");
    }

    private static async Task AuditReviveInPlace()
    {
        using var f = F(102);
        var h = f.Player.Hero;
        h.BeBornNodeId = 0;
        h.NodeId = 5;
        h.BackNodeId = 4;
        h.Hp = 0;
        h.ReviveRoundNum = 1;
        f.Game.Room.Monsters.Clear();
        Set(f.Game, "_currentTurnIndex", 0);
        await Call(f.Game, "StartCurrentPlayerTurnAsync");
        Require(h.Hp == h.MaxHp && h.ReviveRoundNum == 0 && h.NodeId == 5 && h.BackNodeId == 4 &&
            !Changes(f).Any(x => x.PlayerId == f.Player.Id && x.Place != null),
            "普通倒地复活应留在原地且不发送回保障点位置变更");
    }
}
