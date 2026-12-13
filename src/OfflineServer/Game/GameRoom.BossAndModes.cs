using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// GameRoom Boss/怪物主动技能引擎、PVE 队友连携追击(ChainAttacker)、
/// Hero 301~308 联动角色主动技能、非击杀类地图任务推进、以及 4 大隐藏模式专属规则模块。
/// </summary>
public sealed partial class GameRoom
{
    private readonly Dictionary<long, int> _monsterSkillCd = new();
    private readonly Dictionary<long, int> _hero302OverdoseStacks = new();
    private readonly Dictionary<long, int> _hero304DorotheaStacks = new();
    private int _asymmetricalDeliveredGifts;
    private int _asymmetricalDefenderKills;

    private void ResetBossAndModesStateLocked()
    {
        _monsterSkillCd.Clear();
        _hero302OverdoseStacks.Clear();
        _hero304DorotheaStacks.Clear();
        _asymmetricalDeliveredGifts = 0;
        _asymmetricalDefenderKills = 0;
    }

    // ==================== 1. Boss 与精英怪物真实主动技能引擎 ====================

    /// <summary>
    /// 在怪物行动开始前检查并释放其官方主动技能（Skill.bin）。
    /// 返回 true 表示本回合成功施放了 Boss/怪物技能。
    /// </summary>
    private async Task<bool> TryCastMonsterActiveSkillLockedAsync(Player monster)
    {
        if (monster?.Hero == null || monster.Hero.Hp <= 0 || !IsMonsterActor(monster)) return false;
        if (await TryCastLibrary82016MonsterActiveSkillLockedAsync(monster)) return true;
        if (_configs.Monster == null || !_configs.Monster.InfoDict.TryGetValue(monster.Hero.HeroId, out var monCfg))
            return false;

        int skillId = monCfg.ActiveSkill;
        int pveSkill = _configs.GetMonsterAttributeForDifficulty(monster.Hero.HeroId, Room.Difficulty)?.PveActiveSkill ?? 0;
        if (pveSkill is 107101 or 100501 or 101101 or 101102) skillId = pveSkill;
        if (skillId is 107101 or 100501 or 101101 or 101102)
        {
            int remaining = _monsterSkillCd.GetValueOrDefault(monster.Id);
            if (remaining > 0)
            {
                _monsterSkillCd[monster.Id] = remaining - 1;
                return false;
            }
            int cooldown = Math.Max(1, _configs.Skill.InfoDict[skillId].Round);
            _monsterSkillCd[monster.Id] = cooldown - 1;
            await SummonForMonsterSkillLockedAsync(monster, skillId, cooldown);
            return true;
        }
        if (skillId == 0 && monster.Hero.HeroId is 1047 or 1048) skillId = monster.Hero.HeroId * 100 + 1;
        bool isBoss = monster.Hero.MonsterType == Hero.Types.MonsterType.PveBoss || monCfg.MonsterType == MonsterType.Boss;

        // 递减怪物技能冷却
        bool spiritSkill = Room.MapId == 82008 && skillId is 101001 or 104101 or 104201;
        int cd = _monsterSkillCd.GetValueOrDefault(monster.Id, spiritSkill ? 0 : isBoss ? 1 : 2);
        if (cd > 0)
        {
            _monsterSkillCd[monster.Id] = cd - 1;
            return false;
        }

        // 无配置主动技能的普通小怪不放技能；无主动技能的 Boss 每 3 轮释放一次范围震击
        if (skillId <= 0 && !isBoss) return false;

        SkillInfoConfigure skillCfg = (skillId > 0 && _configs.Skill != null && _configs.Skill.InfoDict.TryGetValue(skillId, out var sc)) ? sc : null;
        int nextCd = Math.Max(1, skillCfg?.Round ?? 3);
        _monsterSkillCd[monster.Id] = spiritSkill ? nextCd - 1 : nextCd;

        var alivePlayers = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();
        if (alivePlayers.Count == 0) return false;

        var effects = new List<HeroAttrEffect>();
        var summonBatch = new List<(int MonsterId, int Count)>();

        void DamageHeroByBoss(Player victim, int rawDmg)
        {
            if (victim?.Hero == null || victim.Hero.Hp <= 0) return;
            int d = ApplyDirectDamageModsLocked(victim, rawDmg, effects);
            if (d <= 0) return;
            int ori = victim.Hero.Hp;
            victim.Hero.Hp = Math.Max(0, ori - d);
            int realDmg = ori - victim.Hero.Hp;
            if (victim.Hero.Hp == 0) victim.Hero.ReviveRoundNum = 2;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = victim.Id,
                    ChangeHp = victim.Hero.Hp - ori,
                    OriHp = ori,
                    CurrHp = victim.Hero.Hp,
                    RealChangeHp = victim.Hero.Hp - ori,
                    RealHp = victim.Hero.Hp,
                    MaxHp = victim.Hero.MaxHp,
                    Killer = victim.Hero.Hp == 0 ? monster.Id : 0
                }
            });
            if (realDmg > 0) OnMonsterDamagedPlayerForHero307Locked(monster, victim, realDmg, effects);
            if (victim.Hero.Hp == 0) HandleHeroKilledLocked(monster, victim, effects);
            else if (victim.Hero.Hp < ori) TryTriggerDamagedPassiveLocked(victim, effects);
        }

        switch (skillId)
        {
            case 100301: // 嘎呜：吐息 — 对累计伤害/仇恨最高角色造成 3 点伤害
            {
                var target = alivePlayers.OrderByDescending(p => _playerDamage.GetValueOrDefault(p.Id)).First();
                DamageHeroByBoss(target, 3);
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【吐息】命中 {target.Nick}(-3HP)");
                break;
            }
            case 100401: // 海盗王嘎呜：火枪打击 — 对当前生命值最高角色造成 4 点伤害
            {
                var target = alivePlayers.OrderByDescending(p => p.Hero.Hp).First();
                DamageHeroByBoss(target, 4);
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【火枪打击】命中 {target.Nick}(-4HP)");
                break;
            }
            case 101401: // 指挥平台：过节就是要放烟花 — 召唤爆竹呱呱(1016)
            {
                summonBatch.Add((1016, 1));
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【过节就是要放烟花】召唤 1016");
                break;
            }
            case 101801: // 学院安全官：指示 — 最近 1 名（半血以下 2 名）角色获得诅咒牌 21010 是他干的
            {
                int count = monster.Hero.Hp * 2 <= monster.Hero.MaxHp ? 2 : 1;
                var targets = alivePlayers.OrderBy(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId)).Take(count).ToList();
                foreach (var t in targets)
                {
                    t.Hero.Cards.Add(CreateCardInfo(21010));
                    effects.Add(BuildCardChangeEffect(t.Id, t.Hero));
                }
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【指示】塞给 {targets.Count} 名玩家诅咒卡 21010");
                break;
            }
            case 101901: // 代理院长：下午茶时间 — 5 格内吸收茶壶攻防 +1，否则召唤魔法茶壶(1023)（半血额外召 1024）
            {
                var teapot = Room.Monsters.FirstOrDefault(m => m.Id != monster.Id && m.Hero != null && m.Hero.Hp > 0 &&
                    (m.Hero.HeroId == 1023 || m.Hero.HeroId == 1024) &&
                    _board.GetDistance(monster.Hero.NodeId, m.Hero.NodeId) <= 5);
                if (teapot != null)
                {
                    int o = teapot.Hero.Hp;
                    teapot.Hero.Hp = 0;
                    monster.Hero.Attack += 1;
                    monster.Hero.Defense += 1;
                    effects.Add(new HeroAttrEffect { PlayerId = teapot.Id, Hp = new HeroHpChangeS2C { PlayerId = teapot.Id, ChangeHp = -o, OriHp = o, CurrHp = 0, RealChangeHp = -o, RealHp = 0, MaxHp = teapot.Hero.MaxHp } });
                    effects.Add(new HeroAttrEffect { PlayerId = monster.Id, Atk = new HeroAtkChangeS2C { PlayerId = monster.Id, CurrAtk = monster.Hero.Attack } });
                    effects.Add(new HeroAttrEffect { PlayerId = monster.Id, Def = new HeroDefChangeS2C { PlayerId = monster.Id, CurrDef = monster.Hero.Defense } });
                    Console.WriteLine($"[BossSkill] {monster.Nick} 吸收茶壶 {teapot.Nick}，永久攻防 +1！");
                }
                else
                {
                    summonBatch.Add((1023, 1));
                    if (monster.Hero.Hp * 2 <= monster.Hero.MaxHp) summonBatch.Add((1024, 1));
                    Console.WriteLine($"[BossSkill] {monster.Nick} 施放【下午茶时间】召唤茶壶");
                }
                break;
            }
            case 102601: // 天川真梦梓：连锁反应 — 弃 5 格内角色 1 张效果牌，手牌 < 4 额外受到 3 点伤害
            {
                var inRange = alivePlayers.Where(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) <= 5).ToList();
                foreach (var t in inRange)
                {
                    var effCard = t.Hero.Cards.FirstOrDefault(c => _configs.Card != null && _configs.Card.InfoDict.TryGetValue(c.CardId, out var cc) && cc.CardType == CardType.Effect);
                    if (effCard != null)
                    {
                        t.Hero.Cards.Remove(effCard);
                        effects.Add(BuildCardChangeEffect(t.Id, t.Hero));
                    }
                    if (t.Hero.Cards.Count < 4) DamageHeroByBoss(t, 3);
                }
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【连锁反应】影响 {inRange.Count} 名玩家");
                break;
            }
            case 102701: // 天川苍鲤：召唤眷属 — 召唤金小鱼(1030)
            {
                summonBatch.Add((1030, 1));
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【召唤眷属】召唤金小鱼 1030");
                break;
            }
            case 103301: // 身体改造
            {
                var target = alivePlayers.Where(p => !HasModification(p))
                    .OrderBy(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId)).FirstOrDefault();
                if (target != null) ApplyModification(target, 3, skillId, effects);
                PlaceLandTrapLocked(monster, monster.Hero.NodeId, summonId: 2005);
                break;
            }
            case 103501:
            {
                var t = alivePlayers.Where(p => !HasModification(p) && _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) <= 6)
                    .OrderBy(_ => Random.Shared.Next()).FirstOrDefault();
                if (t == null) return false;
                HealWithOverflowLocked(t, 1, effects);
                ApplyModification(t, 3, skillId, effects);
                break;
            }
            case 104701:
            case 104801:
            {
                var available = alivePlayers.Where(p => Layers(p, 10470101) == 0);
                var targets = skillId == 104701
                    ? available.OrderBy(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId)).Take(1)
                    : available.OrderBy(_ => Random.Shared.Next()).Take(2);
                foreach (var t in targets.ToList()) PutHeroStatus(t, 10470101, skillId, 1, 3, effects);
                break;
            }
            case 101001:
            case 104201:
            {
                var t = alivePlayers.Where(p => skillId == 104201 || _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) <= 7)
                    .OrderByDescending(p => p.Hero.Hp).FirstOrDefault();
                if (t == null) return false;
                DamageHeroByBoss(t, 2);
                if (t.Hero.Hp > 0) PutHeroStatus(t, 10081102, skillId, 1, 3, effects);
                if (skillId == 104201)
                    foreach (var p in alivePlayers.Where(p => p.Hero.Hp > 0 && Layers(p, 10081102) > 0))
                        DamageHeroByBoss(p, 1);
                break;
            }
            case 104101:
            {
                var t = alivePlayers.Where(p => Layers(p, 10091202) == 0).OrderBy(_ => Random.Shared.Next()).FirstOrDefault();
                if (t != null) PutHeroStatus(t, 10091202, skillId, 1, 2, effects);
                int layers = Layers(monster, 10410101) + alivePlayers.Count(p => Layers(p, 10091202) > 0);
                if (layers >= 5)
                {
                    if (FestivalBoss() is { } owner)
                        HealWithOverflowLocked(owner, Math.Max(1, owner.Hero.MaxHp / 10), effects);
                    // 10410101 checks the threshold without clearing. 104111 removes one layer after combat.
                }
                if (layers > 0) PutHeroStatus(monster, 10410101, skillId, layers, 0, effects);
                else RemoveBuffByIdLocked(monster, 10410101, effects);
                break;
            }
            case 106501: // 科技巨头嘎呜：物理主义者 — 移除最高心智者 1 层心智，若全员 0 心智则全体 -3HP
            {
                var highest = alivePlayers.OrderByDescending(p => _actorMindStacks.GetValueOrDefault(p.Id, 3)).First();
                if (_actorMindStacks.GetValueOrDefault(highest.Id, 3) > 0)
                {
                    ChangeMindStacksLocked(highest, -1, effects);
                }
                else
                {
                    foreach (var p in alivePlayers) DamageHeroByBoss(p, 3);
                }
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【物理主义者】");
                break;
            }
            default:
            {
                // 其余无专属 ActiveSkill 的 Boss：对 3 格内玩家释放范围震击（-2HP）
                var inRange = alivePlayers.Where(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId) <= 3).ToList();
                if (inRange.Count == 0) return false;
                foreach (var t in inRange) DamageHeroByBoss(t, 2);
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放首领威压震击，命中 {inRange.Count} 名玩家(-2HP)");
                break;
            }
        }

        if (skillId > 0)
        {
            var skillPush = new UseEffectCardS2C { PlayerId = monster.Id, UseSkill = true, SkillId = skillId };
            skillPush.SkillCds[skillId] = nextCd;
            await _sink.SendPushAsync(CmdIds.UseEffectCardS2C, skillPush);
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(monster.Id, skillId > 0 ? CauseOrigin.Types.source.Skill : CauseOrigin.Types.source.Unknown, skillId, effects);
        }
        if (summonBatch.Count > 0)
        {
            await SpawnMonstersBatchLockedAsync(summonBatch, "Boss召唤");
        }
        return true;
    }

    // ==================== 2. PVE 队友同格连携追击 (ChainAttacker) ====================

    /// <summary>
    /// PVE 中玩家主动攻击怪物且未一击毙命时，若攻击方同格存在存活友方英雄，触发官方连携追击！
    /// </summary>
    private (long chainAllyId, int chainDamage) TryResolvePveChainAttackLocked(Player attacker, Player defender, int primaryDamage)
    {
        if (!IsPveRoom || IsMonsterActor(attacker) || !IsMonsterActor(defender)) return (0, 0);
        if (defender.Hero.Hp - primaryDamage <= 0) return (0, 0); // 已被主攻击击杀无需连携
        var fox = FindDescentAlly(attacker);
        if (fox != null)
        {
            int light = fox.Hero.Buffs.Values.First(b => b.BuffId == 1241201).Progress;
            // 追击不再掷骰。美工刀按治愈层数加攻，标记按每次受伤加 1。
            int cureBonus = (HasRelic(fox, 50010) ? fox.Hero.CureNum : 0)
                          + (HasRelic(fox, 50011) ? fox.Hero.CureNum : 0);
            int damage = Math.Max(1, fox.Hero.Attack + light + cureBonus - defender.Hero.Defense);
            if (defender.Hero.MarkNum > 0) damage++;
            return (fox.Id, damage);
        }

        var ally = Room.Players.FirstOrDefault(p =>
            p.Id != attacker.Id &&
            p.Hero != null &&
            p.Hero.Hp > 0 &&
            p.Hero.TeamId == attacker.Hero.TeamId &&
            (p.Hero.NodeId == attacker.Hero.NodeId || p.Hero.NodeId == defender.Hero.NodeId));

        if (ally == null) return (0, 0);
        int chainDmg = Math.Max(1, ally.Hero.Attack + 1);
        Console.WriteLine($"[ChainAttack] 触发同格连携追击！{ally.Nick} 助战 {attacker.Nick} 追加 {chainDmg} 点连携伤害！");
        return (ally.Id, chainDmg);
    }

    // ==================== 3. HeroId 301~308 全部 8 名联动角色主动技能 ====================

    private bool TryApplyLinkageHeroActiveSkillLocked(
        Player caster,
        List<Player> targets,
        List<HeroAttrEffect> effects,
        List<Player> killedMonsters,
        Action<Player, int> damageTarget,
        Action<Player, int> healTarget,
        Action<Player, int> giveGold,
        Action<Player, int> drawCards,
        Action<Player, int, int, int> buffAtkDef,
        ref bool keepPlayPhase)
    {
        var hero = caster.Hero;
        switch (hero.HeroId)
        {
            case 301: // 超绝最可爱天使酱：基础 +2 币，周围 6 格每有 1 名角色/怪物粉丝 +1 币（上限 7），粉丝 >= 3 额外回 3 血
            {
                int fans = Room.Players.Count(p => p.Id != caster.Id && p.Hero != null && p.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 6)
                         + Room.Monsters.Count(m => m.Hero != null && m.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, m.Hero.NodeId) <= 6);
                int goldGain = Math.Min(7, 2 + fans);
                giveGold(caster, goldGain);
                if (fans >= 3) healTarget(caster, 3);
                Console.WriteLine($"[Skill/301] 超绝最可爱天使酱【网络天使】：粉丝={fans} -> +{goldGain} 星币");
                return true;
            }
            case 302: // 主播女孩：按过载层数（默认最少 3 层）回复生命值并本回合移动速度 +层数
            {
                int stacks = Math.Max(3, _hero302OverdoseStacks.GetValueOrDefault(caster.Id, 3));
                healTarget(caster, stacks);
                _turnMoveBonus[caster.Id] = _turnMoveBonus.GetValueOrDefault(caster.Id) + stacks;
                _hero302OverdoseStacks[caster.Id] = Math.Max(0, stacks - 4);
                Console.WriteLine($"[Skill/302] 主播女孩【感情过量摄入】：层数={stacks} -> 回血+{stacks}、移速+{stacks}");
                return true;
            }
            case 303: // 吉尔·斯汀雷：调制饮料 — 弃最多 3 张牌按类型回血/+1攻/+1防并重抽等量卡牌
            {
                int take = Math.Min(3, hero.Cards.Count);
                int healCnt = 0, atkCnt = 0, defCnt = 0;
                for (int i = 0; i < take; i++)
                {
                    var c = hero.Cards[0];
                    hero.Cards.RemoveAt(0);
                    var ct = _configs.Card != null && _configs.Card.InfoDict.TryGetValue(c.CardId, out var cc) ? cc.CardType : CardType.Effect;
                    if (ct == CardType.Attack) atkCnt++;
                    else if (ct == CardType.Defend) defCnt++;
                    else healCnt++;
                }
                if (healCnt > 0) healTarget(caster, healCnt);
                if (atkCnt > 0 || defCnt > 0) buffAtkDef(caster, atkCnt, defCnt, 1);
                if (take > 0)
                {
                    DrawCardsIntoHero(hero, take, null);
                    effects.Add(BuildCardChangeEffect(caster.Id, hero));
                }
                Console.WriteLine($"[Skill/303] 吉尔·斯汀雷【调制饮料】：换牌 {take} 张 -> 回血+{healCnt} 攻+{atkCnt} 防+{defCnt}");
                return true;
            }
            case 304: // 多萝西·海兹：回 1 血，叠层满 5 层时本回合攻击 +当前防御力
            {
                healTarget(caster, 1);
                int st = _hero304DorotheaStacks.GetValueOrDefault(caster.Id) + 2;
                if (st >= 5)
                {
                    _hero304DorotheaStacks[caster.Id] = 0;
                    int bonus = Math.Max(1, hero.Defense);
                    buffAtkDef(caster, bonus, 0, 1);
                    Console.WriteLine($"[Skill/304] 多萝西【真正的我】满 5 层爆发：攻+{bonus}");
                }
                else
                {
                    _hero304DorotheaStacks[caster.Id] = st;
                    Console.WriteLine($"[Skill/304] 多萝西【真正的我】：回 1 血，当前层数={st}/5");
                }
                return true;
            }
            case 305: // 远野汉娜：飘浮魔法 — 本回合移动 +3 且免疫路障停步
            {
                _turnMoveBonus[caster.Id] = _turnMoveBonus.GetValueOrDefault(caster.Id) + 3;
                _turnUnstoppable.Add(caster.Id);
                Console.WriteLine("[Skill/305] 远野汉娜【飘浮魔法】：移速+3 且无视阻挡");
                return true;
            }
            case 306: // 橘雪莉：怪力投掷 — 2 格内所有敌方造成 2 伤并击飞 3 步
            {
                var enemies = (IsPveRoom ? Room.Monsters : Room.Players)
                    .Where(e => e.Id != caster.Id && e.Hero != null && e.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, e.Hero.NodeId) <= 2)
                    .ToList();
                var farNodes = _board.Nodes.Values.Where(n => _board.GetDistance(hero.NodeId, n.Id) >= 3 && _board.GetDistance(hero.NodeId, n.Id) <= 5).ToList();
                int throwNode = farNodes.Count > 0 ? farNodes[Random.Shared.Next(farNodes.Count)].Id : hero.NodeId;
                foreach (var e in enemies)
                {
                    if (throwNode != e.Hero.NodeId)
                    {
                        var tn = _board.GetNode(throwNode);
                        var (fronts, back) = _board.GetInitialDirection(tn);
                        e.Hero.NodeId = throwNode;
                        e.Hero.BackNodeId = back;
                        e.Hero.FrontNodeIds.Clear();
                        e.Hero.FrontNodeIds.AddRange(fronts);
                        effects.Add(new HeroAttrEffect { PlayerId = e.Id, Place = new HeroPlaceChangeS2C { PlayerId = e.Id, Place = BuildHeroPlace(e.Hero) } });
                    }
                    damageTarget(e, 2);
                }
                Console.WriteLine($"[Skill/306] 橘雪莉【怪力投掷】：命中 {enemies.Count} 名敌方(-2HP)");
                return true;
            }
            case 307: // 6 格内敌方单体造成 2 伤 + 1 层标记
            {
                var tgt = targets.FirstOrDefault(t => t.Id != caster.Id)
                       ?? (IsPveRoom ? Room.Monsters : Room.Players).FirstOrDefault(e => e.Id != caster.Id && e.Hero != null && e.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, e.Hero.NodeId) <= 6);
                if (tgt != null)
                {
                    damageTarget(tgt, 2);
                    AddMarkStacksLocked(tgt, 1, effects);
                }
                return true;
            }
            case 308: // 本回合移速 +3 并抽 1 张牌
            {
                _turnMoveBonus[caster.Id] = _turnMoveBonus.GetValueOrDefault(caster.Id) + 3;
                drawCards(caster, 1);
                return true;
            }
        }
        return false;
    }

    // ==================== 4. 非击杀类地图任务推进 (RisingStar / BuildBuilding / CollectSummon) ====================

    private void AdvanceNonKillMissionsLocked(MapMissionTarget.Types.Type targetType, int amount, long triggerPlayerId)
    {
        if (!IsPveRoom || Room == null || amount <= 0) return;
        foreach (var mm in Room.MapMissions)
        {
            if (mm.MissionState != MapMission.Types.State.Accept) continue;
            bool changed = false;
            foreach (var t in mm.Targets)
            {
                if (t.TargetType == targetType && t.TargetNum > 0)
                {
                    t.TargetNum = Math.Max(0, t.TargetNum - amount);
                    changed = true;
                }
            }
            if (!changed) continue;
            mm.LastProgressPlayerId = triggerPlayerId;
            if (mm.Targets.All(t => t.TargetNum <= 0))
            {
                mm.MissionState = MapMission.Types.State.Complete;
                _ = GrantCompletedMissionRewardAsync(mm, triggerPlayerId);
            }
            else
            {
                _ = _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm });
            }
        }
    }

    private async Task GrantCompletedMissionRewardAsync(MapMission done, long triggerPlayerId, bool notify = true)
    {
        bool hasRelic = QueueConfiguredRelicReward(done.MissionId);
        if (notify) await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = done });
        if (hasRelic)
        {
            await ApplyMissionProgressLockedAsync(done.MissionId);
            return;
        }
        var rewardEffects = new List<HeroAttrEffect>();
        int handLimit = _configs.GetHandCardLimit(Room.MapType);
        foreach (var p in Room.Players.Where(x => x.Hero != null))
        {
            int ori = p.Hero.Gold;
            p.Hero.Gold += 8;
            rewardEffects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 8, OriGold = ori, CurrGold = p.Hero.Gold } });
            if (p.Hero.Cards.Count < handLimit)
            {
                DrawCardsIntoHero(p.Hero, 1, null);
                rewardEffects.Add(BuildCardChangeEffect(p.Id, p.Hero));
            }
        }
        if (rewardEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(triggerPlayerId, CauseOrigin.Types.source.Mission, done.MissionId, rewardEffects);
        }
        await ApplyMissionProgressLockedAsync(done.MissionId);
    }

    // ==================== 5. 4 大隐藏模式专属规则与水乡线索驱动 ====================

    private void InitSpecialModeRulesOnMatchStartLocked()
    {
        if (Room == null) return;

        // A. 非对称模式 (Mode=7)：1v3 阵营划分（Slot 0 为守卫方 TeamId=2 强化属性，其余 3 人为挑战方 TeamId=1 抢夺礼物）
        if (Room.MapType == 7)
        {
            for (int i = 0; i < Room.Players.Count; i++)
            {
                var p = Room.Players[i];
                if (p.Hero == null) continue;
                bool isDefender = (i == 0);
                p.Hero.TeamId = isDefender ? 2 : 1;
                if (isDefender)
                {
                    p.Hero.MaxHp += 6;
                    p.Hero.Hp = p.Hero.MaxHp;
                    p.Hero.Attack += 1;
                }
            }
            Console.WriteLine("[Mode/Asymmetrical] 非对称 1v3 阵营初始化完成：1 号位守卫强化 +6HP/+1ATK");
        }

        // B. 幸运星模式 (Mode=11)：为每位玩家初始化幸运星积分与任务
        if (Room.MapType == 11)
        {
            Room.GameLuckyStar.Clear();
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                Room.GameLuckyStar[p.Hero.TeamId] = 0;
            }
            Console.WriteLine("[Mode/LuckyStar] 幸运星模式团队积分初始化完成");
        }

        // C. 异变运动会 3 人本 (Mode=12)：自动挂载 2 条 Mutator.bin 异变词条并应用增益/加强
        if (Room.MapType == 12 && _configs.Mutator != null && _configs.Mutator.Infos.Count > 0)
        {
            Room.RoomTerms.Clear();
            var diff = _configs.GetMapDifficultyItem(Room.MapId,Room.MapDifficultyId,Room.Difficulty);
            IEnumerable<MutatorInfoConfigure> pool = _configs.Mutator.Infos;
            if (diff != null && _configs.Mutator.PoolDict.TryGetValue(diff.MutatorPool, out var allowed))
            {
                var ids = allowed.MutatorPoolConfigureItems.Select(x => x.MutatorId).ToHashSet();
                pool = pool.Where(m => ids.Contains(m.Id));
            }
            var picked = pool.OrderBy(_ => Random.Shared.Next()).Take(2).ToList();
            foreach (var mt in picked)
            {
                Room.RoomTerms.Add(mt.Id);
            }
            // 异变全局效果：所有英雄出牌上限 +1、初始攻击 +1
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                p.Hero.Attack += 1;
                p.Hero.UseCardMaxNum = GetPlayerUseCardMaxNum(p);
            }
            Console.WriteLine($"[Mode/Mutator] 异变词条已生效: [{string.Join(",", Room.RoomTerms)}]");
        }
        if (IsPveRoom) AddTermSpawns();
    }

    private async Task ResolveAsymmetricalGiftLandLockedAsync(Player player, MapNodeData node)
    {
        if (player?.Hero == null) return;
        int gain = Room.Round >= 10 ? 2 : 1;
        if (player.Hero.TeamId == 1)
        {
            int ori = player.Hero.SpecialScore;
            player.Hero.SpecialScore += gain;
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, new[]
            {
                new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    SpecialScore = new HeroSpecialScoreChangeS2C { PlayerId = player.Id, ChangeScore = gain, OriScore = ori, CurrScore = player.Hero.SpecialScore }
                }
            });
            Console.WriteLine($"[Mode/Asymmetrical] 挑战方 {player.Nick} 收集 {gain} 份礼物（当前持有={player.Hero.SpecialScore}）");
        }
        else
        {
            // 守卫踩礼物格获得 4 星币巡逻奖励
            int ori = player.Hero.Gold;
            player.Hero.Gold += 4;
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, new[]
            {
                new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = 4, OriGold = ori, CurrGold = player.Hero.Gold } }
            });
        }
    }

    private void AdvanceLuckyStarScoreLocked(Player player, int stars)
    {
        if (Room == null || Room.MapType != 11 || player?.Hero == null || stars <= 0) return;
        int teamId = player.Hero.TeamId;
        int cur = Room.GameLuckyStar.GetValueOrDefault(teamId);
        Room.GameLuckyStar[teamId] = cur + stars;
    }
}
