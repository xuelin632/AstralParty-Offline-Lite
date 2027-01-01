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
    private bool _asymmetricalSpeedRoundTriggered;
    private long _asymmetricalDefenderId;
    private int _asymmetricalGuardCdFix;
    private int _asymmetricalGuardExtraUseCard;
    private readonly Dictionary<long, int> _luckyStarDamageDealt = new();
    private readonly Dictionary<long, int> _luckyStarDiceOnes = new();
    private readonly Dictionary<long, int> _luckyStarDeaths = new();
    private readonly Dictionary<long, int> _luckyStarCardsGained = new();
    private readonly Dictionary<long, int> _luckyStarTrapsHit = new();
    private readonly HashSet<int> _luckyStarPoorAwardedRounds = new();

    private void ResetBossAndModesStateLocked()
    {
        _monsterSkillCd.Clear();
        _hero302OverdoseStacks.Clear();
        _hero304DorotheaStacks.Clear();
        _asymmetricalDeliveredGifts = 0;
        _asymmetricalDefenderKills = 0;
        _asymmetricalSpeedRoundTriggered = false;
        _asymmetricalDefenderId = 0;
        _asymmetricalGuardCdFix = 0;
        _asymmetricalGuardExtraUseCard = 0;
        _luckyStarDamageDealt.Clear();
        _luckyStarDiceOnes.Clear();
        _luckyStarDeaths.Clear();
        _luckyStarCardsGained.Clear();
        _pendingLuckyStar.Clear();
        _roundRewards.Clear();
        _rewardOffer = null;
        _luckyStarTrapsHit.Clear();
        _luckyStarPoorAwardedRounds.Clear();
    }

    // ==================== 1. Boss 与精英怪物真实主动技能引擎 ====================

    /// <summary>
    /// 在怪物行动开始前检查并释放其官方主动技能（Skill.bin）。
    /// 返回 true 表示本回合成功施放了 Boss/怪物技能。
    /// </summary>
    private async Task<bool> TryCastMonsterActiveSkillLockedAsync(Player monster)
    {
        if (monster?.Hero == null || monster.Hero.Hp <= 0 || !IsMonsterActor(monster)) return false;
        if (IsWaterTrial && monster.Hero.HeroId == 1014) return await WaterRefill(monster);
        if (_configs.Monster == null || !_configs.Monster.InfoDict.TryGetValue(monster.Hero.HeroId, out var monCfg))
            return false;

        var row = _configs.GetMonsterAttributeForDifficulty(monster.Hero.HeroId, Room.Difficulty);
        // Zero in a difficulty row explicitly disables the active skill.
        int skillId = row?.PveActiveSkill ?? monCfg.ActiveSkill;
        if (skillId == 0 || _silenced.Contains(monster.Id)) return false;
        if (await TryCastLibrary82016MonsterActiveSkillLockedAsync(monster)) return true;
        if (skillId is 107101 or 100501 or 101101 or 101102)
        {
            int remaining = _monsterSkillCd.GetValueOrDefault(monster.Id);
            if (remaining > 0)
            {
                _monsterSkillCd[monster.Id] = remaining - 1;
                return false;
            }
            int cooldown = Math.Max(1, _configs.Skill.InfoDict[skillId].Round + GetTermCoolDownFixLocked());
            _monsterSkillCd[monster.Id] = cooldown - 1;
            await SummonForMonsterSkillLockedAsync(monster, skillId, cooldown);
            return true;
        }
        int cd = _monsterSkillCd.GetValueOrDefault(monster.Id);
        if (cd > 0)
        {
            _monsterSkillCd[monster.Id] = cd - 1;
            return false;
        }

        // 无配置主动技能的普通小怪不放技能；无主动技能的 Boss 每 3 轮释放一次范围震击


        SkillInfoConfigure skillCfg = (skillId > 0 && _configs.Skill != null && _configs.Skill.InfoDict.TryGetValue(skillId, out var sc)) ? sc : null;
        int nextCd = Math.Max(1, (skillCfg?.Round ?? 3) + GetTermCoolDownFixLocked());


        var alivePlayers = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();
        if (alivePlayers.Count == 0) return false;

        var effects = new List<HeroAttrEffect>();
        var summonBatch = new List<(int MonsterId, int Count)>();

        void DamageHeroByBoss(Player victim, int rawDmg)
        {
            if (victim?.Hero == null || victim.Hero.Hp <= 0) return;
            int d = ApplyDirectDamageModsLocked(victim, FirewallDamage(monster, victim, rawDmg), effects);
            if (d <= 0) return;
            int ori = victim.Hero.Hp;
            int minHp = HasMonsterPassive(monster, 100312) && ori > 1 ? 1 : 0;
            victim.Hero.Hp = Math.Max(minHp, ori - d);
            int realDmg = ori - victim.Hero.Hp;
            if (victim.Hero.Hp == 0) victim.Hero.ReviveRoundNum = 2;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = victim.Id,
                    ChangeHp = IsPveRoom ? -d : victim.Hero.Hp - ori,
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
            case 107201:
                foreach (var p in alivePlayers.Where(t => Distance(monster,t) <= 2))
                {
                    int before = p.Hero.Hp;
                    DamageHeroByBoss(p, 2);
                    if (p.Hero.Hp < before && HasMonsterPassive(monster,107211)) GrowForestMonster(monster,107211,effects);
                }
                break;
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
            case 101801:
            case 300101:
            case 101802:
                GiveReports(monster,skillId,alivePlayers,effects);
                break;
            case 101901:
            case 101902:
                if (skillId == 101902) await PublishCastAsync();
                await TeaTimeAsync(monster,skillId,effects);
                break;
            case 102601:
            {
                bool dragon = HasStatus(monster, 6010603);
                int lost = 0;
                var inRange = alivePlayers.Where(p => dragon || Distance(monster, p) <= 5).ToList();
                foreach (var t in inRange)
                {
                    int before = t.Hero.Cards.Count;
                    var effCard = t.Hero.Cards.FirstOrDefault(c => _configs.Card != null && _configs.Card.InfoDict.TryGetValue(c.CardId, out var cc) && cc.CardType == CardType.Effect);
                    if (effCard != null)
                    {
                        t.Hero.Cards.Remove(effCard);
                        lost++;
                        effects.Add(BuildCardChangeEffect(t.Id, t.Hero));
                    }
                    if (before < 4) DamageHeroByBoss(t, 3);
                }
                if (Room.RoomTerms.Contains(60108) && LivingMonsters(3006, 3004, 1027).Any(m => dragon || Distance(monster, m) <= 5))
                    lost++;
                AdvanceDragon(monster, lost, effects);
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【连锁反应】影响 {inRange.Count} 名玩家");
                break;
            }
            case 300401:
            case 102701: // 天川苍鲤：召唤眷属 — 召唤金小鱼(1030)
            {
                summonBatch.Add((skillId == 300401 ? 3051 : 1030, 1));
                if (Room.RoomTerms.Contains(60107))
                    foreach (int tile in PickFreeMonsterSpawnNodes(_board.Nodes.Count).Where(x => !HasGourdAt(x)).Take(3))
                        await PlaceLandTrapLockedAsync(tile, 2300, monster.Id);
                Console.WriteLine($"[BossSkill] {monster.Nick} 施放【召唤眷属】召唤金小鱼 1030");
                break;
            }
            case 103301: // 身体改造
            {
                var target = alivePlayers.Where(p => !HasModification(p))
                    .OrderBy(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId)).FirstOrDefault();
                if (target != null) ApplyModification(target, 3, skillId, effects);
                await ReplaceScientistFog18(monster);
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
                if (t != null) TryApplyBlueCurseLocked(monster, t, 2, effects);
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
                if (!await CastMapMonsterAsync(monster, skillId, alivePlayers, effects, DamageHeroByBoss)) return false;
                break;
        }

        _monsterSkillCd[monster.Id] = nextCd - 1;
        OnTerm60011SkillUsedLocked(monster, effects);
        OnTerm60114BossCastSkillLocked(monster, effects);
        if (monster.Hero.MonsterType is Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss)
        {
            OnTerm60015BossCastSkillLocked(effects);
        }
        if (skillId > 0 && skillId != 101902) await PublishCastAsync();

        async Task PublishCastAsync()
        {
            var skillPush = new UseEffectCardS2C { PlayerId = monster.Id, UseSkill = true, SkillId = skillId };
            skillPush.SkillCds[skillId] = nextCd;
            await _sink.SendPushAsync(CmdIds.UseEffectCardS2C, skillPush);
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(monster.Id, skillId > 0 ? CauseOrigin.Types.source.Skill : CauseOrigin.Types.source.Unknown, skillId, effects);
        }
        else if (AcademyElection && skillId is 107701 or 107801)
        {
            // 无合法目标仍会施法并计入冷却，巫师 102201 只有施法通知。
            await SendHeroAttrsAsync(monster.Id, CauseOrigin.Types.source.Skill, skillId, effects);
        }
        if (summonBatch.Count > 0)
        {
            await SpawnBossSummonsBatchLockedAsync(summonBatch, "Boss召唤");
        }
        return true;
    }

    // 批量召唤统一当轮入队并分段推送；CreateMonsterActor 已应用全局攻防强化，绝不重复叠加。
    private async Task SpawnBossSummonsBatchLockedAsync(List<(int MonsterId, int Count)> spawns, string reasonTag)
    {
        foreach (var (monId, count) in spawns)
        {
            bool isBoss = _configs.Monster?.InfoDict.TryGetValue(monId, out var mc) == true && mc.MonsterType == MonsterType.Boss;
            if (isBoss && Room.Monsters.Any(m => m.Hero?.HeroId == monId && m.Hero.Hp > 0)) continue;

            int actualCount = isBoss ? Math.Min(1, count) : count;
            if (actualCount <= 0) continue;

            var nodes = PickFreeMonsterSpawnNodes(actualCount);
            for (int i = 0; i < nodes.Count; i++)
            {
                var summoned = CreateMonsterActor(monId, nodes[i]);
                if (summoned == null) continue;
                if (IsLibrary82016Room) InitLibrary82016MonsterSpawnStateLocked(summoned);
                Room.Monsters.Add(summoned);
                RegisterLateMonster(summoned);
                if (isBoss) _bossSpawned = true;
                Console.WriteLine($"[PVE/{reasonTag}] 刷新怪物: {summoned.Nick}(Cfg={summoned.Hero.HeroId}, Type={summoned.Hero.MonsterType}, HP={summoned.Hero.Hp}, ATK={summoned.Hero.Attack}, DEF={summoned.Hero.Defense}) @ 格子 {nodes[i]}");
                await PublishMonsterSpawnLockedAsync(summoned);
            }
        }
    }

    // ==================== 2. PVE 队友同格连携追击 (ChainAttacker) ====================

    /// <summary>
    /// 只有技能建立了连携关系才追击。站在同格本身不会追加伤害。
    /// </summary>
    private (long chainAllyId, int chainDamage) TryResolvePveChainAttackLocked(Player attacker, Player defender, int primaryDamage)
    {
        if (!IsPveRoom || IsMonsterActor(attacker) || !IsMonsterActor(defender)) return (0, 0);
        if (defender.Hero.Hp - primaryDamage <= 0) return (0, 0); // 已被主攻击击杀无需连携
        var fox = FindDescentAlly(attacker);
        if (fox != null)
        {
            int light = fox.Hero.Buffs.Values.First(b => b.BuffId == 1241201).Progress;
            int damage = Math.Max(1, fox.Hero.Attack + light + KnifeCureBonus(fox) - defender.Hero.Defense);
            if (defender.Hero.MarkNum > 0) damage++;
            return (fox.Id, damage);
        }

        return (0, 0);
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
            if (mm.Targets.All(t => t.TargetNum <= 0) && !DeferObjectiveUntilRoundEnd(mm.MissionId))
            {
                mm.MissionState = MapMission.Types.State.Complete;
                _ = GrantCompletedMissionRewardAsync(mm, triggerPlayerId);
            }
            else
            {
                _ = _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm.Clone() });
            }
        }
    }

    private bool IsAcademyOpeningMission(MapMission mission) =>
        Room.MapId == 82012 && mission.MissionId is 320390 or 320400;

    private async Task GrantCompletedMissionRewardAsync(MapMission done, long triggerPlayerId, bool notify = true)
    {
        if (done.MissionId != 321300) QueueConfiguredRelicReward(done.MissionId);
        if (notify) await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = done.Clone() });

        // 321300 is counted by the standard kill objective. Award the fixed relic once
        // only after the second wizard, without a second decrement or random relic menu.
        if (done.MissionId == 321300 && Room.RoomTerms.Contains(60202))
        {
            foreach (var p in Room.Players.Where(x => x.Hero != null && !HasRelic(x, 50050)))
            {
                await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C { PlayerId = p.Id, RelicId = 50050 });
                await GrantAndApplyRelicLockedAsync(p, 50050);
            }
            return;
        }

        // 两条魔法学院路线都把每人星币数放在第三项，第一项为二阶段新棋盘 MapIndex (1=Map_013, 2=Map_014)。
        // 安全官的专属牌由事件 32046 发放。其他任务的参数可能是怪物、事件或道具 ID，不能当作通用钱牌奖励。
        if (IsAcademyOpeningMission(done) &&
            _configs.PVEMission.InfoDict.TryGetValue(done.MissionId, out var mission) &&
            mission.RewardParam.Count == 3)
        {
            if (mission.RewardParam[2] > 0)
            {
                int amount = mission.RewardParam[2];
                var effects = new List<HeroAttrEffect>();
                foreach (var p in Room.Players.Where(x => x.Hero != null))
                {
                    int before = p.Hero.Gold;
                    p.Hero.Gold += amount;
                    effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C
                        { PlayerId = p.Id, ChangeGold = amount, OriGold = before, CurrGold = p.Hero.Gold } });
                }
                if (effects.Count > 0)
                    await PushHeroAttrsLockedAsync(triggerPlayerId, CauseOrigin.Types.source.Mission, done.MissionId, effects);
            }
            if (mission.RewardParam[0] is 1 or 2)
                await SwitchAcademyMapIndexLockedAsync(mission.RewardParam[0]);
        }
        await ApplyMissionProgressLockedAsync(done.MissionId);
    }

    // ==================== 5. 4 大隐藏模式专属规则与水乡线索驱动 ====================

    private void InitSpecialModeRulesOnMatchStartLocked()
    {
        if (Room == null) return;
        var initFx = new List<HeroAttrEffect>();

        // A. 非对称模式 (Mode=7)：1v3 阵营划分，严格按 GameMode.ChristmasParams 强化守卫
        if (Room.MapType == 7)
        {
            var cp = _configs.GetGameModeChristmasParams();
            int guardBuffId = cp.Count > 0 ? cp[0] : 10003;
            int guardMaxHpAdd = cp.Count > 1 ? cp[1] : 12;
            int guardAtkAdd = cp.Count > 2 ? cp[2] : 1;
            int guardDefAdd = cp.Count > 3 ? cp[3] : 1;
            int guardUseCardAdd = cp.Count > 4 ? cp[4] : 1;
            int guardCdFix = cp.Count > 5 ? cp[5] : -1;
            int guardCard1 = cp.Count > 8 ? cp[8] : 20025;
            int guardCard2 = cp.Count > 9 ? cp[9] : 20026;

            for (int i = 0; i < Room.Players.Count; i++)
            {
                var p = Room.Players[i];
                if (p.Hero == null) continue;
                bool isDefender = (i == 0);
                p.Hero.TeamId = isDefender ? 20 : 10;
                if (isDefender)
                {
                    _asymmetricalDefenderId = p.Id;
                    _asymmetricalGuardCdFix = guardCdFix;
                    _asymmetricalGuardExtraUseCard = guardUseCardAdd;
                    p.Hero.MaxHp += guardMaxHpAdd;
                    p.Hero.Hp = p.Hero.MaxHp;
                    p.Hero.Attack += guardAtkAdd;
                    p.Hero.Defense += guardDefAdd;
                    p.Hero.UseCardMaxNum = Math.Min(MaxUseCardNumCap, p.Hero.UseCardMaxNum + guardUseCardAdd);
                    if (guardBuffId > 0)
                        PutHeroStatus(p, guardBuffId, guardBuffId, 1, 0, initFx, buff_source.Types.source.GameMode);
                    if (guardCard1 > 0) p.Hero.Cards.Add(CreateCardInfo(guardCard1));
                    if (guardCard2 > 0) p.Hero.Cards.Add(CreateCardInfo(guardCard2));
                }
            }
            Console.WriteLine($"[Mode/Asymmetrical] 非对称 1v3 阵营初始化完成：守卫 Buff={guardBuffId} +{guardMaxHpAdd}HP/+{guardAtkAdd}ATK/+{guardDefAdd}DEF/出牌+{guardUseCardAdd}/CD{guardCdFix}");
        }

        // B. 合作练习模式 (Mode=9)：按 GameMode.Buffs（默认 [10007]）全员挂载强化 Buff
        if (Room.MapType == 9)
        {
            var buffs = _configs.GetGameModeBuffs(Room.MapType);
            IEnumerable<int> modeBuffs = buffs.Count > 0 ? buffs : new[] { 10007 };
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                foreach (int buffId in modeBuffs)
                {
                    PutHeroStatus(p, buffId, buffId, 1, 0, initFx, buff_source.Types.source.GameMode);
                    if (buffId == 10007)
                    {
                        p.Hero.Attack += 2;
                        p.Hero.Defense += 2;
                    }
                }
            }
            Console.WriteLine($"[Mode/PracticePve] 合作练习模式开局 Buff 已挂载: [{string.Join(",", modeBuffs)}]");
        }

        // C. 幸运星模式 (Mode=11)：2v2 阵营划分（TeamId=10/11）并初始化 41001–41008 任务
        if (Room.MapType == 11)
        {
            Room.GameLuckyStar.Clear();
            Room.GameLuckyStar[10] = 0;
            Room.GameLuckyStar[11] = 0;
            for (int i = 0; i < Room.Players.Count; i++)
            {
                var p = Room.Players[i];
                if (p.Hero == null) continue;
                p.Hero.TeamId = (i % 2 == 0) ? 10 : 11;
            }
            InitLuckyStarMissionsLocked();
            Console.WriteLine("[Mode/LuckyStar] 幸运星 2v2 阵营(10/11)、积分与任务初始化完成");
        }

        // D. 畸变词条初始化：依据地图配置 ExtraModes 含 Mutator 或 MutatorPool > 0（兼容 82012/83001/83002/83003）
        bool enableMutator = _configs.Mutator != null && _configs.Mutator.Infos.Count > 0 &&
                             (_configs.MapSupportsMutator(Room.MapId, Room.MapDifficultyId, Room.Difficulty) || Room.MapType == 12);
        if (enableMutator)
        {
            if (!AcademyElection || Room.RoomTerms.Count == 0) SelectInitialRoomTermsByComposeLocked();
            InitTermStartRoundTrackingLocked();
            // The opening wave was created before we knew the terms.
            foreach (var player in Room.Players) ApplyTerm60159OnActorSpawnLocked(player, initFx);
            foreach (var monster in Room.Monsters) ApplyMonsterSpawnTermsLocked(monster);
            ApplyOpeningTermEffectsLocked(initFx);
            Console.WriteLine($"[Mode/Mutator] 异变词条已生效: [{string.Join(",", Room.RoomTerms)}]");
        }

        // E. 仅 83003 初始化【心智】10012，且初始层数严格由主题词条决定（60111→2, 60112→1, 60113→2, 60114→3）
        if (IsPveRoom && Room.MapId == 83003)
        {
            int initMind = GetInitialMindStacksForRoomTerms();
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                _actorMindStacks[p.Id] = initMind;
                PutHeroStatus(p, 10012, 106511, initMind, 0, initFx);
            }
            // 主题词条开局筹码发放：60112 → 50072（电击枪），60114 → 50077（原初意识）
            // 需在心智初值写入后发放，避免 50077 在初始同步阶段误触加血/加攻。
            if (Room.RoomTerms.Contains(60112))
            {
                foreach (var p in Room.Players.Where(x => x.Hero != null))
                {
                    if (HasRelic(p, 50072)) continue;
                    p.Hero.SelectRelics[50072] = true;
                    ApplyFullRelicAcquireLocked(p, 50072, initFx);
                    if (initMind >= 3) AdjustHeroStats(p, 2, 2, initFx);
                }
            }
            if (Room.RoomTerms.Contains(60114))
            {
                foreach (var p in Room.Players.Where(x => x.Hero != null))
                {
                    if (HasRelic(p, 50077)) continue;
                    p.Hero.SelectRelics[50077] = true;
                    ApplyFullRelicAcquireLocked(p, 50077, initFx);
                }
            }
            Console.WriteLine($"[Mode/83003] 心智初始化完成：初值={initMind}（词条=[{string.Join(",", Room.RoomTerms)}]）");
        }

        if (IsPveRoom) AddTermSpawns();
    }

    private void SelectInitialRoomTermsByComposeLocked()
    {
        Room.RoomTerms.Clear();
        var diff = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
        var mutatorCfg = _configs.Mutator;
        if (mutatorCfg == null) return;

        List<MutatorInfoConfigure> poolList;
        if (diff != null && diff.MutatorPool > 0 && mutatorCfg.PoolDict.TryGetValue(diff.MutatorPool, out var allowed))
        {
            var ids = allowed.MutatorPoolConfigureItems.Select(x => x.MutatorId).ToHashSet();
            poolList = mutatorCfg.Infos.Where(m => ids.Contains(m.Id)).ToList();
        }
        else
        {
            poolList = mutatorCfg.Infos.ToList();
        }

        if (poolList.Count == 0) return;

        // 按官方 PoolComposes 规则查找：优先 poolId * 10 + (diff.Index + 1)，再退回 poolId * 10 + 1 / poolId。
        MutatorPoolComposeConfigure composeCfg = null;
        if (diff != null && diff.MutatorPool > 0)
        {
            int[] candidateComposeIds =
            {
                diff.MutatorPool * 10 + (diff.Index + 1),
                diff.MutatorPool * 10 + 1,
                diff.MutatorPool
            };
            if (Room.MapId == 82012 && diff.Index == 4)
            {
                candidateComposeIds = new[] { 12051, 12011, diff.MutatorPool * 10 + 1 };
            }
            foreach (int cid in candidateComposeIds)
            {
                if (mutatorCfg.PoolComposeDict.TryGetValue(cid, out var found) &&
                    found.MutatorPoolComposeConfigureItems.Count > 0)
                {
                    composeCfg = found;
                    break;
                }
            }
        }

        var chosen = new List<int>();
        if (composeCfg != null)
        {
            var items = composeCfg.MutatorPoolComposeConfigureItems;
            var pickedCompose = items[Random.Shared.Next(items.Count)];
            // A theme can also satisfy a general slot. Reserve it for the theme
            // slot and never let two incompatible starting rules coexist.
            foreach (var slotType in pickedCompose.ComposeTypes)
            {
                var candidates = poolList
                    .Where(m => !chosen.Contains(m.Id) && m.MutatorType.Contains(slotType))
                    .Where(m => Room.MapId != 83003 || m.Id is < 60111 or > 60114 ||
                        !chosen.Any(id => id is >= 60111 and <= 60114))
                    .ToList();
                if (candidates.Count == 0) continue;
                chosen.Add(candidates[Random.Shared.Next(candidates.Count)].Id);
            }
        }
        else
        {
            var fallback = poolList.Where(m => Room.MapId != 83003 || m.Id is < 60111 or > 60114);
            chosen.AddRange(fallback.OrderBy(_ => Random.Shared.Next()).Take(2).Select(m => m.Id));
        }

        // 确保 83003 必定包含 1 条主题词条（60111–60114）。
        if (Room.MapId == 83003 && !chosen.Any(id => id is >= 60111 and <= 60114))
        {
            var themeCandidates = poolList.Where(m => m.Id is >= 60111 and <= 60114).ToList();
            if (themeCandidates.Count == 0)
                themeCandidates = mutatorCfg.Infos.Where(m => m.Id is >= 60111 and <= 60114).ToList();
            if (themeCandidates.Count > 0)
                chosen.Insert(0, themeCandidates[Random.Shared.Next(themeCandidates.Count)].Id);
        }

        foreach (int id in chosen.Distinct())
        {
            Room.RoomTerms.Add(id);
        }
    }

    private int GetInitialMindStacksForRoomTerms()
    {
        if (Room == null) return 3;
        if (Room.RoomTerms.Contains(60114)) return 3;
        if (Room.RoomTerms.Contains(60112)) return 1;
        if (Room.RoomTerms.Contains(60111)) return 2;
        if (Room.RoomTerms.Contains(60113)) return 2;
        return 3;
    }

    private bool IsRelic50072ThresholdActive(Player p) =>
        p?.Hero != null && HasRelic(p, 50072) && Mind(p) >= 3;

    private void OnEliteKilledForTermAndRelicLocked(Player killer, Player monster, List<HeroAttrEffect> fx)
    {
        if (killer?.Hero == null || monster?.Hero == null || IsMonsterActor(killer)) return;
        if (!HasRelic(killer, 50072)) return;
        if (monster.Hero.MonsterType is not (Hero.Types.MonsterType.PveEliteMonster or Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss))
            return;
        int beforeMind = Mind(killer);
        ChangeMindStacksLocked(killer, 1, fx);
        int afterMind = Mind(killer);
        if (beforeMind < 3 && afterMind >= 3)
            AdjustHeroStats(killer, 2, 2, fx);
    }

    private (int AttackerWinScore, int DefenderWinRound, int AttackerReviveRound, int SpeedRound) GetAsymmetricalWinConfig()
    {
        var cfg = _configs.GetAsymmetricalBattleConfig();
        if (cfg != null)
        {
            return (
                cfg.AsymmetricalAttackerWinScore > 0 ? cfg.AsymmetricalAttackerWinScore : 7,
                cfg.AsymmetricalDefenderWinRound > 0 ? cfg.AsymmetricalDefenderWinRound : 12,
                cfg.AsymmetricalAttackerReviveRound > 0 ? cfg.AsymmetricalAttackerReviveRound : 3,
                cfg.AsymmetricalSpeedRound > 0 ? cfg.AsymmetricalSpeedRound : 7
            );
        }
        return (7, 12, 3, 7);
    }

    private int GetAsymmetricalGuardCdFixLocked(Player player) =>
        Room?.MapType == 7 && player?.Hero?.TeamId == 20 && player.Id == _asymmetricalDefenderId
            ? _asymmetricalGuardCdFix
            : 0;

    private int GetAsymmetricalGuardExtraUseCardLocked(Player player) =>
        Room?.MapType == 7 && player?.Hero?.TeamId == 20 && player.Id == _asymmetricalDefenderId
            ? _asymmetricalGuardExtraUseCard
            : 0;

    private async Task GrantAsymmetricalGuardRoundSupplyLockedAsync()
    {
        if (Room?.MapType != 7) return;
        var guard = Room.Players.FirstOrDefault(p => p.Hero != null && p.Hero.TeamId == 20);
        if (guard == null) return;
        var cp = _configs.GetGameModeChristmasParams();
        int goldPerRound = cp.Count > 6 ? cp[6] : 3;
        int cardInterval = cp.Count > 7 ? Math.Max(1, cp[7]) : 3;
        int card1 = cp.Count > 8 ? cp[8] : 20025;
        int card2 = cp.Count > 9 ? cp[9] : 20026;

        var fx = new List<HeroAttrEffect>();
        if (goldPerRound > 0)
        {
            int ori = guard.Hero.Gold;
            guard.Hero.Gold += goldPerRound;
            fx.Add(new HeroAttrEffect { PlayerId = guard.Id, Gold = new HeroGoldChangeS2C { PlayerId = guard.Id, ChangeGold = goldPerRound, OriGold = ori, CurrGold = guard.Hero.Gold } });
        }
        if (Room.Round > 1 && (Room.Round - 1) % cardInterval == 0)
        {
            int cardToGive = ((Room.Round - 1) / cardInterval) % 2 == 1 ? card1 : card2;
            if (cardToGive > 0)
            {
                guard.Hero.Cards.Add(CreateCardInfo(cardToGive));
                fx.Add(BuildCardChangeEffect(guard.Id, guard.Hero));
            }
        }
        if (fx.Count > 0)
            await PushHeroAttrsLockedAsync(guard.Id, CauseOrigin.Types.source.RoundAward, 0, fx);
    }

    private async Task TryTriggerAsymmetricalSpeedRoundLockedAsync()
    {
        if (Room?.MapType != 7 || _asymmetricalSpeedRoundTriggered) return;
        var (_, _, _, speedRound) = GetAsymmetricalWinConfig();
        if (Room.Round < speedRound) return;
        _asymmetricalSpeedRoundTriggered = true;
        await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = 32034 });

        var cfg = _configs.GetAsymmetricalBattleConfig();
        var guard = Room.Players.FirstOrDefault(p => p.Hero != null && p.Hero.TeamId == 20);
        if (guard?.Hero != null && cfg?.SpeedRoundAttrUp.Count >= 3)
        {
            var fx = new List<HeroAttrEffect>();
            int hpUp = cfg.SpeedRoundAttrUp[0];
            int atkUp = cfg.SpeedRoundAttrUp[1];
            int defUp = cfg.SpeedRoundAttrUp[2];
            if (hpUp > 0)
            {
                int ori = guard.Hero.Hp;
                guard.Hero.MaxHp += hpUp;
                if (guard.Hero.Hp > 0) guard.Hero.Hp = Math.Min(guard.Hero.MaxHp, guard.Hero.Hp + hpUp);
                fx.Add(new HeroAttrEffect { PlayerId = guard.Id, Hp = new HeroHpChangeS2C { PlayerId = guard.Id, ChangeHp = guard.Hero.Hp - ori, OriHp = ori, CurrHp = guard.Hero.Hp, RealChangeHp = guard.Hero.Hp - ori, RealHp = guard.Hero.Hp, MaxHp = guard.Hero.MaxHp } });
            }
            if (atkUp != 0 || defUp != 0) AdjustHeroStats(guard, atkUp, defUp, fx);
            if (fx.Count > 0) await PushHeroAttrsLockedAsync(guard.Id, CauseOrigin.Types.source.MapEvent, 32034, fx);
        }
        Console.WriteLine($"[Mode/Asymmetrical] 第 {Room.Round} 轮触发【最终冲刺】32034");
    }

    private void OnAsymmetricalBattleResolvedLocked(Player attacker, Player defender, bool defenderKilled, List<HeroAttrEffect> fx)
    {
        if (Room?.MapType != 7 || attacker?.Hero == null || defender?.Hero == null) return;
        if (attacker.Hero.TeamId == defender.Hero.TeamId || IsMonsterActor(attacker) || IsMonsterActor(defender)) return;
        int before = defender.Hero.SpecialScore;
        if (before <= 0) return;
        int stolen = defenderKilled ? before : 1;
        int held = attacker.Hero.SpecialScore;
        defender.Hero.SpecialScore -= stolen;
        attacker.Hero.SpecialScore += stolen;
        fx.Add(new HeroAttrEffect { PlayerId = defender.Id, SpecialScore = new HeroSpecialScoreChangeS2C
            { PlayerId = defender.Id, ChangeScore = -stolen, OriScore = before, CurrScore = before - stolen } });
        fx.Add(new HeroAttrEffect { PlayerId = attacker.Id, SpecialScore = new HeroSpecialScoreChangeS2C
            { PlayerId = attacker.Id, ChangeScore = stolen, OriScore = held, CurrScore = held + stolen } });
    }

    private bool OnAsymmetricalPlayerKilledLocked(Player killer, Player victim, List<HeroAttrEffect> fx)
    {
        if (Room?.MapType != 7 || victim?.Hero == null) return false;
        var (_, _, reviveRound, _) = GetAsymmetricalWinConfig();
        if (victim.Hero.TeamId == 10)
        {
            victim.Hero.ReviveRoundNum = reviveRound;
            if (victim.Hero.SpecialScore > 0)
            {
                int lost = victim.Hero.SpecialScore;
                victim.Hero.SpecialScore = 0;
                fx.Add(new HeroAttrEffect { PlayerId = victim.Id, SpecialScore = new HeroSpecialScoreChangeS2C { PlayerId = victim.Id, ChangeScore = -lost, OriScore = lost, CurrScore = 0 } });
            }
            if (killer?.Hero?.TeamId == 20)
                _asymmetricalDefenderKills++;
            bool allAttackersDown = Room.Players
                .Where(p => p.Hero != null && p.Hero.TeamId == 10)
                .All(p => p.Hero.Hp <= 0);
            return allAttackersDown;
        }
        if (victim.Hero.TeamId == 20 && victim.Hero.SpecialScore > 0)
        {
            int lost = victim.Hero.SpecialScore;
            victim.Hero.SpecialScore = 0;
            fx.Add(new HeroAttrEffect { PlayerId = victim.Id, SpecialScore = new HeroSpecialScoreChangeS2C { PlayerId = victim.Id, ChangeScore = -lost, OriScore = lost, CurrScore = 0 } });
        }
        return false;
    }

    private async Task ResolveAsymmetricalGiftLandLockedAsync(Player player, MapNodeData node)
    {
        if (player?.Hero == null) return;
        var (_, _, _, speedRound) = GetAsymmetricalWinConfig();
        int gain = Room.Round >= speedRound ? 2 : 1;
        if (player.Hero.TeamId == 10)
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
        else if (player.Hero.SpecialScore > 0)
        {
            // 守卫踩礼物格且携带抢夺礼物时，归还/销毁所持礼物。
            int held = player.Hero.SpecialScore;
            int returned = Math.Min(held, gain);
            player.Hero.SpecialScore -= returned;
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, new[]
            {
                new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    SpecialScore = new HeroSpecialScoreChangeS2C { PlayerId = player.Id, ChangeScore = -returned, OriScore = held, CurrScore = held - returned }
                }
            });
            Console.WriteLine($"[Mode/Asymmetrical] 守卫 {player.Nick} 踩礼物格归还 {returned} 份抢夺礼物");
        }
        else
        {
            // 守卫空手踩礼物格获得 4 星币巡逻奖励
            int ori = player.Hero.Gold;
            player.Hero.Gold += 4;
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, new[]
            {
                new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = 4, OriGold = ori, CurrGold = player.Hero.Gold } }
            });
        }
    }

    private void InitLuckyStarMissionsLocked()
    {
        Room.LuckyStarMissionInfo.Clear();
        var luckPool = new List<int> { 41001, 41003, 41005, 41007 };
        var jinxPool = new List<int> { 41002, 41004, 41006, 41008 };
        int luckCount = 2;
        int jinxCount = 2;

        if (_configs.LuckyStarBattle != null)
        {
            if (_configs.LuckyStarBattle.Infos.Count > 0)
            {
                var l = _configs.LuckyStarBattle.Infos.Where(x => x.LuckyStarMissionType == LuckyStarMissionType.Luck).Select(x => x.Id).ToList();
                var j = _configs.LuckyStarBattle.Infos.Where(x => x.LuckyStarMissionType == LuckyStarMissionType.Jinx).Select(x => x.Id).ToList();
                if (l.Count > 0) luckPool = l;
                if (j.Count > 0) jinxPool = j;
            }
            if (_configs.LuckyStarBattle.Params.Count > 0 && _configs.LuckyStarBattle.Params[0].MissionCount.Count >= 2)
            {
                luckCount = Math.Max(1, _configs.LuckyStarBattle.Params[0].MissionCount[0]);
                jinxCount = Math.Max(1, _configs.LuckyStarBattle.Params[0].MissionCount[1]);
            }
        }

        var selected = luckPool.OrderBy(_ => Random.Shared.Next()).Take(luckCount)
            .Concat(jinxPool.OrderBy(_ => Random.Shared.Next()).Take(jinxCount))
            .ToList();

        foreach (int teamId in new[] { 10, 11 })
        {
            var info = new LuckyStarMissionInfo();
            foreach (int mid in selected)
            {
                info.LuckyStarMission[mid] = new LuckyStarMission
                {
                    DefId = mid,
                    LuckyStarMissionState = LuckyStarMission.Types.State.Accept,
                    Targets = { 0 }
                };
            }
            Room.LuckyStarMissionInfo[teamId] = info;
        }
    }

    private int GetLuckyStarWinScore()
    {
        if (_configs.LuckyStarBattle != null && _configs.LuckyStarBattle.Params.Count > 0 &&
            _configs.LuckyStarBattle.Params[0].NeedLuckyStar > 0)
        {
            return _configs.LuckyStarBattle.Params[0].NeedLuckyStar;
        }
        return 7;
    }

    private int GetLuckyStarMissionTargetValue(int missionId)
    {
        if (_configs.LuckyStarBattle != null && _configs.LuckyStarBattle.InfoDict.TryGetValue(missionId, out var cfg) &&
            cfg.MissionParam.Count > 0)
        {
            return cfg.MissionParam[0];
        }
        return missionId switch
        {
            41001 => 3,
            41002 => 3,
            41003 => 30,
            41004 => 2,
            41005 => 35,
            41006 => 5,
            41007 => 12,
            41008 => 2,
            _ => 1
        };
    }

    private async Task AdvanceLuckyStarMissionLockedAsync(Player player, int missionId, int delta = 1)
    {
        if (Room == null || Room.MapType != 11 || player?.Hero == null || delta <= 0) return;
        int teamId = player.Hero.TeamId;
        if (!Room.LuckyStarMissionInfo.TryGetValue(teamId, out var teamInfo)) return;
        if (!teamInfo.LuckyStarMission.TryGetValue(missionId, out var mission)) return;
        if (mission.LuckyStarMissionState != LuckyStarMission.Types.State.Accept) return;

        int target = GetLuckyStarMissionTargetValue(missionId);
        int curVal = mission.Targets.Count > 0 ? mission.Targets[0] : 0;
        int nextVal = missionId switch
        {
            41001 => Math.Max(curVal, player.Hero.Lv),
            41005 => Math.Max(curVal, player.Hero.Gold),
            41006 => Room.Round >= target ? target : curVal,
            _ => curVal + delta
        };

        if (mission.Targets.Count == 0) mission.Targets.Add(nextVal);
        else mission.Targets[0] = nextVal;

        if (nextVal < target)
        {
            await _sink.SendPushAsync(CmdIds.LuckyStarMissionChangeS2C, new LuckyStarMissionChangeS2C
            {
                PlayerId = player.Id,
                LuckyStarMission = mission.Clone()
            });
            return;
        }

        mission.LuckyStarMissionState = LuckyStarMission.Types.State.Complete;
        int starReward = 1;
        if (_configs.LuckyStarBattle != null && _configs.LuckyStarBattle.InfoDict.TryGetValue(missionId, out var cfg))
            starReward = Math.Max(0, cfg.LuckyStarReward);
        else if (missionId == 41001)
            starReward = 3;

        AdvanceLuckyStarScoreLocked(player, starReward);
        await _sink.SendPushAsync(CmdIds.LuckyStarMissionChangeS2C, new LuckyStarMissionChangeS2C
        {
            PlayerId = player.Id,
            LuckyStarMission = mission.Clone()
        });

        var fx = new List<HeroAttrEffect>();
        switch (missionId)
        {
            case 41001:
                // 权杖：仅奖励 3 颗幸运星
                break;
            case 41002:
                // 缓慢：移动速度 +3
                PutHeroStatus(player, 4100201, 41002, 1, 0, fx, buff_source.Types.source.LuckyStar);
                AppendAddMoveSyncEffectLocked(player, fx);
                break;
            case 41003:
                // 力量：获得 2 张战斗卡牌（允许超上限）
                DrawCardsAllowOverflowLocked(player, 2, CardType.Attack);
                fx.Add(BuildCardChangeEffect(player.Id, player.Hero));
                break;
            case 41004:
                // 忍耐：防御力 +3
                PutHeroStatus(player, 4100401, 41004, 1, 0, fx, buff_source.Types.source.LuckyStar);
                AdjustHeroStats(player, 0, 3, fx);
                break;
            case 41005:
                // 财富：生命值上限 +2，立刻恢复满生命值
                PutHeroStatus(player, 4100501, 41005, 1, 0, fx, buff_source.Types.source.LuckyStar);
                {
                    int ori = player.Hero.Hp;
                    player.Hero.MaxHp += 2;
                    player.Hero.Hp = player.Hero.MaxHp;
                    fx.Add(new HeroAttrEffect { PlayerId = player.Id, Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = player.Hero.Hp - ori, OriHp = ori, CurrHp = player.Hero.Hp, RealChangeHp = player.Hero.Hp - ori, RealHp = player.Hero.Hp, MaxHp = player.Hero.MaxHp } });
                }
                break;
            case 41006:
                // 贫穷：立刻获得 10 星币
                PutHeroStatus(player, 4100601, 41006, 1, 0, fx, buff_source.Types.source.LuckyStar);
                {
                    int ori = player.Hero.Gold;
                    player.Hero.Gold += 10;
                    fx.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = 10, OriGold = ori, CurrGold = player.Hero.Gold } });
                }
                break;
            case 41007:
                // 智慧：出牌数 +1
                PutHeroStatus(player, 4100701, 41007, 1, 0, fx, buff_source.Types.source.LuckyStar);
                player.Hero.UseCardMaxNum = Math.Min(MaxUseCardNumCap, player.Hero.UseCardMaxNum + 1);
                fx.Add(new HeroAttrEffect { PlayerId = player.Id, UseCardNum = new HeroUseCardNumChangeS2C { PlayerId = player.Id, UseCardNum = Math.Max(0, player.Hero.UseCardMaxNum - _turnCardUsedCount.GetValueOrDefault(player.Id)), UseCardMaxNum = player.Hero.UseCardMaxNum } });
                break;
            case 41008:
                // 霉运：受到伤害 -1，主动技能冷却缩减 1
                PutHeroStatus(player, 4100801, 41008, 1, 0, fx, buff_source.Types.source.LuckyStar);
                ReduceHeroSkillCdLocked(player, 1, fx);
                break;
        }
        if (fx.Count > 0)
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.LuckyStar, missionId, fx);
    }

    private async Task CheckLuckyStarRoundStartMissionsLockedAsync()
    {
        if (Room == null || Room.MapType != 11) return;
        if (Room.Round == 5 && _luckyStarPoorAwardedRounds.Add(5))
        {
            var alive = Room.Players.Where(p => p.Hero != null).ToList();
            if (alive.Count > 0)
            {
                int minGold = alive.Min(p => p.Hero.Gold);
                var poorest = alive.Where(p => p.Hero.Gold == minGold).ToList();
                var chosen = poorest[Random.Shared.Next(poorest.Count)];
                await AdvanceLuckyStarMissionLockedAsync(chosen, 41006, 1);
            }
        }
        foreach (var p in Room.Players.Where(x => x.Hero != null))
        {
            if (p.Hero.Gold >= 35)
                await AdvanceLuckyStarMissionLockedAsync(p, 41005, 1);
        }
    }

    private Task OnLuckyStarPlayerDamagedLockedAsync(Player attacker, int damage)
    {
        if (Room?.MapType != 11 || attacker?.Hero == null || damage <= 0) return Task.CompletedTask;
        _luckyStarDamageDealt[attacker.Id] = _luckyStarDamageDealt.GetValueOrDefault(attacker.Id) + damage;
        return AdvanceLuckyStarMissionLockedAsync(attacker, 41003, damage);
    }

    private Task OnLuckyStarDiceRolledLockedAsync(Player player, int diceValue)
    {
        if (Room?.MapType != 11 || player?.Hero == null || diceValue != 1) return Task.CompletedTask;
        _luckyStarDiceOnes[player.Id] = _luckyStarDiceOnes.GetValueOrDefault(player.Id) + 1;
        return AdvanceLuckyStarMissionLockedAsync(player, 41002, 1);
    }

    private Task OnLuckyStarPlayerDiedLockedAsync(Player victim)
    {
        if (Room?.MapType != 11 || victim?.Hero == null) return Task.CompletedTask;
        _luckyStarDeaths[victim.Id] = _luckyStarDeaths.GetValueOrDefault(victim.Id) + 1;
        return AdvanceLuckyStarMissionLockedAsync(victim, 41004, 1);
    }

    // Publish the original card/KO first. Mission rewards may themselves change hands.
    private readonly Queue<(Player Player, int Cards)> _pendingLuckyStar = new();
    private bool _publishingLuckyStar;

    private async Task FlushLuckyStarEventsLockedAsync()
    {
        if (_publishingLuckyStar || _pendingLuckyStar.Count == 0) return;
        _publishingLuckyStar = true;
        try
        {
            while (_pendingLuckyStar.TryDequeue(out var entry))
            {
                if (entry.Cards == 0) await OnLuckyStarPlayerDiedLockedAsync(entry.Player);
                else await OnLuckyStarCardGainedLockedAsync(entry.Player, entry.Cards);
            }
        }
        finally { _publishingLuckyStar = false; }
    }

    private Task OnLuckyStarCardGainedLockedAsync(Player player, int count = 1)
    {
        if (Room?.MapType != 11 || player?.Hero == null || count <= 0) return Task.CompletedTask;
        _luckyStarCardsGained[player.Id] = _luckyStarCardsGained.GetValueOrDefault(player.Id) + count;
        return AdvanceLuckyStarMissionLockedAsync(player, 41007, count);
    }

    private Task OnLuckyStarTrapOrBadLandHitLockedAsync(Player player)
    {
        if (Room?.MapType != 11 || player?.Hero == null) return Task.CompletedTask;
        _luckyStarTrapsHit[player.Id] = _luckyStarTrapsHit.GetValueOrDefault(player.Id) + 1;
        return AdvanceLuckyStarMissionLockedAsync(player, 41008, 1);
    }

    private int GetLuckyStarMoveBonusLocked(Player player) =>
        Room?.MapType == 11 && player?.Hero != null && HasStatus(player, 4100201) ? 3 : 0;

    private int GetLuckyStarExtraUseCardLocked(Player player) =>
        Room?.MapType == 11 && player?.Hero != null && HasStatus(player, 4100701) ? 1 : 0;

    private int GetLuckyStarDamageReductionLocked(Player player) =>
        Room?.MapType == 11 && player?.Hero != null && HasStatus(player, 4100801) ? 1 : 0;

    private int GetLuckyStarCdFixLocked(Player player) =>
        Room?.MapType == 11 && player?.Hero != null && HasStatus(player, 4100801) ? -1 : 0;

    private void AdvanceLuckyStarScoreLocked(Player player, int stars)
    {
        if (Room == null || Room.MapType != 11 || player?.Hero == null || stars <= 0) return;
        int teamId = player.Hero.TeamId;
        int cur = Room.GameLuckyStar.GetValueOrDefault(teamId);
        Room.GameLuckyStar[teamId] = cur + stars;
    }
}
