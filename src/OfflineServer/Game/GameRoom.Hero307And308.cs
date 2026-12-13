using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// 新联动角色 307（二阶堂希罗）与 308（樱羽艾玛）的完整 PVP &amp; PVE 机制实现模块。
/// <para>
/// - 二阶堂希罗(307)：
///   PVP 主动 30701【正义审判】、被动 30711【从头开始】(3071101) / 30712【正义的执行者】(3071201, 3071202)；
///   PVE 主动 30702【正义审判】、被动 30713【从头开始】(3071301) / 30714【正义的执行者】(3071401, 3071402) / 30715【挚友的期许】(3071501)。
/// - 樱羽艾玛(308)：
///   PVP 主动 30801【可能性】、被动 30811【成长】(3081101, 3081102)；
///   PVE 主动 30802【可能性】(3080101【拿出勇气】/ 3080102【运用智慧】)、被动 30812【成长】(3081201, 3081202) / 30813【挚友的信任】。
/// </para>
/// </summary>
public sealed partial class GameRoom
{
    // ==================== 角色、技能、Buff 与协议常量 ====================

    private const int HeroIdHiro = 307;
    private const int HeroIdEma = 308;

    // 二阶堂希罗(307) 技能与 Buff ID
    private const int SkillHiroPvpActive = 30701;
    private const int SkillHiroPveActive = 30702;
    private const int SkillHiroPvpRevive = 30711;
    private const int SkillHiroPvpJustice = 30712;
    private const int SkillHiroPveRevive = 30713;
    private const int SkillHiroPveJustice = 30714;
    private const int SkillHiroPveBond = 30715;

    private const int BuffHiroPvpRevive = 3071101;         // 从头开始(PVP)：IsDeathClear=False
    private const int BuffHiroPvpJusticePassive = 3071201; // 正义的执行者隐藏判定(PVP)
    private const int BuffHiroPvpIncorrect = 3071202;      // 不正确(PVP)：挂在敌方角色，希罗攻击+3 ATK，IsDeathClear=True
    private const int BuffHiroPveRevive = 3071301;         // 从头开始(PVE)：IsDeathClear=False
    private const int BuffHiroPveJusticePassive = 3071401; // 正义的执行者团队挂载(PVE)
    private const int BuffHiroPveIncorrect = 3071402;      // 不正确(PVE)：挂在怪物，希罗攻击+2 ATK且无法放过，IsDeathClear=True
    private const int BuffHiroPveBond = 3071501;           // 挚友的期许(PVE)：倒地时艾玛使希罗获1张随机牌

    // 樱羽艾玛(308) 技能与 Buff ID
    private const int SkillEmaPvpActive = 30801;
    private const int SkillEmaPveActive = 30802;
    private const int SkillEmaPvpGrowth = 30811;
    private const int SkillEmaPveGrowth = 30812;
    private const int SkillEmaPveBond = 30813;

    private const int BuffEmaCourage = 3080101;            // 拿出勇气：ATK+2、造成伤害+1，KeepRound=1，IsDeathClear=False，Replace
    private const int BuffEmaWisdom = 3080102;             // 运用智慧：下次移动速度+2，KeepRound=0，IsTriggerClear=True，IsDeathClear=False，Replace
    private const int BuffEmaPvpGrowthPassive = 3081101;   // 成长隐藏被动(PVP)
    private const int BuffEmaPvpGrowthCard = 3081102;      // 成长(PVP)：本回合出牌数+1，KeepRound=1，IsDeathClear=False
    private const int BuffEmaPveGrowthPassive = 3081201;   // 成长隐藏被动(PVE)
    private const int BuffEmaPveGrowthCard = 3081202;      // 成长(PVE)：本回合出牌数+1，KeepRound=1，IsDeathClear=False

    // 官服 12.08 新增「发现 3 选 1 卡牌」协议号（统一对齐 CmdIds.SelectCardC2S/S2C）
    public const int CmdHeroDiscoverCardC2S = CmdIds.SelectCardC2S;
    public const int CmdHeroDiscoverCardS2C = CmdIds.SelectCardS2C;

    // ==================== 307 & 308 局内追踪状态 ====================

    // 追踪当前持有 3080101【拿出勇气】的玩家所获攻击力加成，确保目标回合结束移除时精准平账回退
    private readonly Dictionary<long, int> _emaCourageAtkBonus = new();
    // 追踪当前持有 3080102【运用智慧】的玩家下次移动速度加成（掷骰移动后消耗，不随回合结束清空）
    private readonly Dictionary<long, int> _emaWisdomMoveBonus = new();
    // 追踪 308 本回合因 3081102/3081202【成长】获得的额外出牌次数上限
    private readonly Dictionary<long, int> _emaGrowthExtraCardBonus = new();
    // 标记 307 PVE 主动技 30702 触发远程挑战后，战斗结束且希罗存活时返回掷骰前出牌阶段（不直接结束回合）
    private bool _returnToPreMovePhaseAfterRemoteBattle;

    private sealed class PendingEmaDiscoverContext
    {
        public long CasterId { get; init; }
        public long TargetPlayerId { get; init; }
        public int SkillId { get; init; }
        public List<int> CandidateCardIds { get; init; } = new();
    }

    /// <summary>
    /// 重置 307 与 308 的全部局内状态（由 ResetPveAndSkillStateLocked 统一调用）。
    /// </summary>
    private void ResetHero307And308StateLocked()
    {
        _emaCourageAtkBonus.Clear();
        _emaWisdomMoveBonus.Clear();
        _emaGrowthExtraCardBonus.Clear();
        _returnToPreMovePhaseAfterRemoteBattle = false;
    }

    /// <summary>
    /// 判断指定 BuffId 是否由 307/308 专属回合末逻辑托管（避免在 ProcessTurnStartBuffsLockedAsync 的通用 KeepRound 衰减中被提前误删）。
    /// </summary>
    private static bool IsHero307Or308ManagedTurnEndBuff(int buffId)
        => buffId is BuffEmaCourage or BuffEmaPvpGrowthCard or BuffEmaPveGrowthCard;

    // ==================== 开局被动与羁绊初始化 ====================

    /// <summary>
    /// 在开局全员 Hero 构建完成后统一初始化 307 与 308 的全部开局被动 Buff 及 PVE 羁绊效果（30714 团队挂载、30813 挚友的信任）。
    /// 注意：必须在 Room.Players 所有人的 p.Hero 均赋值完毕后调用，确保跨角色羁绊不受站位顺序影响。
    /// </summary>
    private void InitHero307And308PassivesOnMatchStartLocked()
    {
        if (Room == null || Room.Players.Count == 0) return;

        // 第一遍：挂载 307 / 308 各自的基础被动与全队共享被动
        foreach (var player in Room.Players)
        {
            if (player?.Hero == null || IsMonsterActor(player)) continue;

            if (player.Hero.HeroId == HeroIdHiro)
            {
                if (IsPveRoom)
                {
                    EnsureHeroBuffExistsLocked(player, BuffHiroPveRevive, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillHiroPveRevive);
                    EnsureHeroBuffExistsLocked(player, BuffHiroPveBond, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillHiroPveBond);

                    // 30714【正义的执行者】：PVE 对同队全部玩家（含希罗自身）挂载 3071401
                    foreach (var ally in Room.Players)
                    {
                        if (ally?.Hero == null || IsMonsterActor(ally) || ally.Hero.TeamId != player.Hero.TeamId) continue;
                        EnsureHeroBuffExistsLocked(ally, BuffHiroPveJusticePassive, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillHiroPveJustice);
                    }
                }
                else
                {
                    // PVP 30711【从头开始】：开局自带 1 层 3071101
                    EnsureHeroBuffExistsLocked(player, BuffHiroPvpRevive, keepRound: 0, progress: 1, buff_source.Types.source.Skill, SkillHiroPvpRevive);
                    EnsureHeroBuffExistsLocked(player, BuffHiroPvpJusticePassive, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillHiroPvpJustice);
                }
            }
            else if (player.Hero.HeroId == HeroIdEma)
            {
                if (IsPveRoom)
                {
                    EnsureHeroBuffExistsLocked(player, BuffEmaPveGrowthPassive, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillEmaPveGrowth);
                }
                else
                {
                    EnsureHeroBuffExistsLocked(player, BuffEmaPvpGrowthPassive, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillEmaPvpGrowth);
                }
            }
        }

        // 第二遍：结算 PVE 樱羽艾玛(308) 羁绊被动 30813【挚友的信任】
        // 游戏开始时：友方二阶堂希罗(307) +1 层 3071301；友方橘雪莉(306) +2 层 3061201；友方远野汉娜(305) +1 层 3051201。
        if (!IsPveRoom) return;

        var dummyEffects = new List<HeroAttrEffect>();
        foreach (var ema in Room.Players)
        {
            if (ema?.Hero == null || IsMonsterActor(ema) || ema.Hero.HeroId != HeroIdEma) continue;

            foreach (var ally in Room.Players)
            {
                if (ally?.Hero == null || IsMonsterActor(ally) || ally.Id == ema.Id || ally.Hero.TeamId != ema.Hero.TeamId) continue;

                switch (ally.Hero.HeroId)
                {
                    case HeroIdHiro:
                    {
                        var b = EnsureHeroBuffExistsLocked(ally, BuffHiroPveRevive, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillHiroPveRevive);
                        b.Progress += 1;
                        Console.WriteLine($"[Passive/30813] 樱羽艾玛【挚友的信任】触发：{ally.Nick}(307) 开局获得 1 层从头开始(3071301={b.Progress})");
                        break;
                    }
                    case 306:
                    {
                        int cur = ally.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 3061201)?.Progress ?? 0;
                        SetSherryReasoningStacksLocked(ally, cur + 2, dummyEffects);
                        Console.WriteLine($"[Passive/30813] 樱羽艾玛【挚友的信任】触发：{ally.Nick}(306) 开局获得 2 层推理时间(3061201, ATK={ally.Hero.Attack})");
                        break;
                    }
                    case 305:
                    {
                        var b305 = ally.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 3051201);
                        if (b305 != null)
                        {
                            b305.Progress += 1;
                        }
                        else
                        {
                            b305 = CreateBuff(3051201, 0, 1, buff_source.Types.source.Skill, 30512);
                            b305.Priority = 99;
                            b305.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = 30512 });
                            ally.Hero.Buffs[b305.UniqueId] = b305;
                        }
                        Console.WriteLine($"[Passive/30813] 樱羽艾玛【挚友的信任】触发：{ally.Nick}(305) 开局获得 1 层幻想千金(3051201={b305.Progress})");
                        break;
                    }
                }
            }
        }
    }

    private Buff EnsureHeroBuffExistsLocked(Player player, int buffId, int keepRound, int progress, buff_source.Types.source sourceType, int sourceId)
    {
        var existing = player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
        if (existing != null) return existing;

        var buff = CreateBuff(buffId, keepRound, progress, sourceType, sourceId);
        buff.Priority = 100;
        buff.Chain.Add(new buff_source { S = sourceType, Id = sourceId });
        player.Hero.Buffs[buff.UniqueId] = buff;
        return buff;
    }

    // ==================== 回合开始：307 从头开始复活 + 308 成长出牌上限 ====================

    /// <summary>
    /// 307 二阶堂希罗被动 30711(PVP) / 30713(PVE)【从头开始】：
    /// 回合开始时若处于倒地状态且层数 &gt;= 1，消耗 1 层原地满血复活并立即恢复行动，
    /// 永久攻击力 +1、生命上限 +1（同步当前生命 +1）；PVE 额外对所有存活怪物施加 3071402【不正确】且游戏进度 -1。
    /// 返回 true 表示已原地复活，调用方将跳过住院倒计时直接进入正常回合。
    /// </summary>
    private async Task<bool> TryReviveHero307OnTurnStartLockedAsync(Player player)
    {
        if (Room == null || player?.Hero == null || IsMonsterActor(player)) return false;
        if (player.Hero.HeroId != HeroIdHiro || player.Hero.Hp > 0) return false;

        int reviveBuffId = IsPveRoom ? BuffHiroPveRevive : BuffHiroPvpRevive;
        int reviveSkillId = IsPveRoom ? SkillHiroPveRevive : SkillHiroPvpRevive;
        var reviveBuff = player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == reviveBuffId);
        if (reviveBuff == null || reviveBuff.Progress < 1) return false;

        var hero = player.Hero;
        hero.ReviveRoundNum = 0;

        // 1. 原地满血复活（不重置 NodeId）
        int oriHp = hero.Hp;
        int preGrowMaxHp = Math.Max(1, hero.MaxHp);
        hero.Hp = preGrowMaxHp;

        // 2. 消耗 1 层从头开始（保留 Buff 实体并用 Op=Update 同步 Progress，对齐官服 IsShowIconProgressZero=False）
        reviveBuff.Progress = Math.Max(0, reviveBuff.Progress - 1);
        reviveBuff.UseTime += 1;

        // 3. 永久 ATK +1、永久 MaxHp +1 且当前生命同步 +1
        hero.Attack += 1;
        hero.MaxHp = preGrowMaxHp + 1;
        hero.Hp = preGrowMaxHp + 1;

        var effects = new List<HeroAttrEffect>
        {
            new()
            {
                PlayerId = player.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = player.Id,
                    ChangeHp = preGrowMaxHp - oriHp,
                    OriHp = oriHp,
                    CurrHp = preGrowMaxHp,
                    RealChangeHp = preGrowMaxHp - oriHp,
                    RealHp = preGrowMaxHp,
                    MaxHp = preGrowMaxHp
                }
            },
            new()
            {
                PlayerId = player.Id,
                UseCardNum = new HeroUseCardNumChangeS2C
                {
                    PlayerId = player.Id,
                    UseCardNum = hero.UseCardMaxNum,
                    UseCardMaxNum = hero.UseCardMaxNum
                }
            },
            new()
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = player.Id,
                    Buff = reviveBuff.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Update
                }
            },
            new()
            {
                PlayerId = player.Id,
                Atk = new HeroAtkChangeS2C
                {
                    PlayerId = player.Id,
                    CurrAtk = hero.Attack
                }
            },
            new()
            {
                PlayerId = player.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = player.Id,
                    ChangeHp = 1,
                    OriHp = preGrowMaxHp,
                    CurrHp = hero.Hp,
                    RealChangeHp = 1,
                    RealHp = hero.Hp,
                    MaxHp = hero.MaxHp
                }
            }
        };

        // 4. PVE 专属：对场上所有存活且尚无 3071402 的怪物施加【不正确】
        if (IsPveRoom)
        {
            foreach (var monster in Room.Monsters)
            {
                if (monster?.Hero == null || monster.Hero.Hp <= 0) continue;
                if (monster.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPveIncorrect)) continue;

                var markBuff = CreateBuff(BuffHiroPveIncorrect, keepRound: 0, progress: 0, buff_source.Types.source.Skill, reviveSkillId);
                markBuff.Priority = 100;
                markBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = reviveSkillId });
                monster.Hero.Buffs[markBuff.UniqueId] = markBuff;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = monster.Id,
                    Buff = new HeroBuffChangeS2C
                    {
                        PlayerId = monster.Id,
                        Buff = markBuff.Clone(),
                        Op = HeroBuffChangeS2C.Types.Oper.Insert
                    }
                });
            }
        }

        await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.HeroBuff, reviveBuff.UniqueId, effects);

        // 5. PVE 专属：游戏进度 -1
        if (IsPveRoom && Room.GameProgress > 0)
        {
            Room.GameProgress = Math.Max(0, Room.GameProgress - 1);
            await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
            {
                Progress = Room.GameProgress,
                MaxProgress = Room.GameMaxProgress
            });
        }

        Console.WriteLine($"[Passive/307] {player.Nick} 触发【从头开始】原地复活！剩余层数={reviveBuff.Progress}, 永久ATK={hero.Attack}, MaxHp={hero.MaxHp}, GameProgress={Room.GameProgress}");
        return true;
    }

    /// <summary>
    /// 308 樱羽艾玛当前回合因【成长】(3081102/3081202) 获得的额外出牌上限（接入 GetPlayerUseCardMaxNum）。
    /// </summary>
    private int GetHero308ExtraUseCardMaxLocked(Player player)
        => player == null ? 0 : _emaGrowthExtraCardBonus.GetValueOrDefault(player.Id, 0);

    /// <summary>
    /// 308 樱羽艾玛回合开始被动 30811(PVP) / 30812(PVE)【成长】：
    /// 回合开始时若当前手牌数 &gt; 5（即 &gt;= 6 张），本回合出牌数 +1 并挂载 3081102 / 3081202（KeepRound=1）。
    /// </summary>
    private void ProcessHero308TurnStartGrowthLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player) || player.Hero.Hp <= 0) return;
        if (player.Hero.HeroId != HeroIdEma) return;
        if (player.Hero.Cards.Count <= 5) return;

        int buffId = IsPveRoom ? BuffEmaPveGrowthCard : BuffEmaPvpGrowthCard;
        int skillId = IsPveRoom ? SkillEmaPveGrowth : SkillEmaPvpGrowth;

        _emaGrowthExtraCardBonus[player.Id] = 1;
        player.Hero.UseCardMaxNum = GetPlayerUseCardMaxNum(player);
        int remainUse = Math.Max(0, player.Hero.UseCardMaxNum - _turnCardUsedCount.GetValueOrDefault(player.Id));

        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            UseCardNum = new HeroUseCardNumChangeS2C
            {
                PlayerId = player.Id,
                UseCardNum = remainUse,
                UseCardMaxNum = player.Hero.UseCardMaxNum
            }
        });

        var existing = player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
        if (existing != null)
        {
            existing.KeepRound = 1;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = player.Id,
                    Buff = existing.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Update
                }
            });
        }
        else
        {
            var growthBuff = CreateBuff(buffId, keepRound: 1, progress: 0, buff_source.Types.source.Skill, skillId);
            growthBuff.Priority = 100;
            growthBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = skillId });
            player.Hero.Buffs[growthBuff.UniqueId] = growthBuff;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = player.Id,
                    Buff = growthBuff.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Insert
                }
            });
        }

        Console.WriteLine($"[Passive/308] {player.Nick} 回合开始手牌 {player.Hero.Cards.Count} 张(&gt;5)，触发【成长】本回合出牌数上限 -> {player.Hero.UseCardMaxNum}");
    }

    // ==================== 307 主动技能：30701(PVP) & 30702(PVE) 正义审判 ====================

    /// <summary>
    /// 执行二阶堂希罗(307) 主动技能：
    /// - PVP 30701：对 6 格内 1 名敌方角色造成 2 点伤害，若击倒目标则获得 1 层 3071101。
    /// - PVE 30702：对 6 格内 1 只怪物造成 3 次 1 点伤害，获得 1 层 3071301；随后若目标存活且拥有 3071402，触发远程挑战。
    /// </summary>
    private (bool TriggeredRemoteFight, Player RemoteFightTarget) ExecuteHero307ActiveSkillLocked(
        Player caster,
        UseEffectCardC2S req,
        int skillId,
        List<HeroAttrEffect> effects,
        List<Player> killedMonsters,
        int extraAllDamageBonus = 0)
    {
        if (Room == null || caster?.Hero == null || _board == null) return (false, null);

        var target = ResolveHero307SkillTargetLocked(caster, req);
        if (target?.Hero == null || target.Hero.Hp <= 0)
        {
            // 若 6 格内无目标：PVE 依然给予 1 层从头开始兜底，避免白耗冷却
            if (IsPveRoom)
            {
                IncrementHiroReviveStackLocked(caster, BuffHiroPveRevive, SkillHiroPveRevive, effects);
            }
            return (false, null);
        }

        if (!IsPveRoom)
        {
            // PVP 30701：单体 2 点伤害，击倒则 +1 层 3071101
            bool killed = ApplyHero307SkillDamageHitLocked(caster, target, baseDamage: 2, extraAllDamageBonus, effects, killedMonsters);
            if (killed)
            {
                IncrementHiroReviveStackLocked(caster, BuffHiroPvpRevive, SkillHiroPvpRevive, effects);
            }
            Console.WriteLine($"[Skill/30701] {caster.Nick} 施放【正义审判】命中 {target.Nick}(HP={target.Hero.Hp}/{target.Hero.MaxHp}, Killed={killed})");
            return (false, null);
        }

        // PVE 30702：对目标造成 3 次 1 点伤害（中途击倒即停止后续段数）
        for (int hit = 0; hit < 3; hit++)
        {
            if (target.Hero.Hp <= 0) break;
            ApplyHero307SkillDamageHitLocked(caster, target, 1, extraAllDamageBonus + GetNewRelicAllDamageBonusLocked(caster, target, true), effects, killedMonsters);
        }

        // 获得 1 层 3071301【从头开始】
        IncrementHiroReviveStackLocked(caster, BuffHiroPveRevive, SkillHiroPveRevive, effects);

        // 若目标仍存活且带有 3071402【不正确】，随后远程挑战该目标
        bool hasIncorrect = target.Hero.Hp > 0 && target.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPveIncorrect);
        Console.WriteLine($"[Skill/30702] {caster.Nick} 施放【正义审判】命中 {target.Nick}(HP={target.Hero.Hp}/{target.Hero.MaxHp}, RemoteFight={hasIncorrect})");
        return (hasIncorrect, hasIncorrect ? target : null);
    }

    private Player ResolveHero307SkillTargetLocked(Player caster, UseEffectCardC2S req)
    {
        const int maxRange = 6;
        int origin = caster.Hero.NodeId;

        bool IsValidEnemy(Player candidate)
        {
            if (candidate?.Hero == null || candidate.Hero.Hp <= 0) return false;
            if (IsPveRoom) return IsMonsterActor(candidate);
            return !IsMonsterActor(candidate) && candidate.Id != caster.Id && candidate.Hero.TeamId != caster.Hero.TeamId;
        }

        if (req?.TargetIds != null && req.TargetIds.Count > 0)
        {
            foreach (long tid in req.TargetIds)
            {
                var t = GetActor(tid);
                if (IsValidEnemy(t) && _board.GetDistance(origin, t.Hero.NodeId) <= maxRange)
                {
                    return t;
                }
            }
            foreach (long tid in req.TargetIds)
            {
                var t = GetActor(tid);
                if (IsValidEnemy(t)) return t;
            }
        }

        IEnumerable<Player> pool = IsPveRoom
            ? Room.Monsters.Where(IsValidEnemy)
            : Room.Players.Where(IsValidEnemy);

        var inRange = pool.Where(e => _board.GetDistance(origin, e.Hero.NodeId) <= maxRange).ToList();
        if (inRange.Count == 0) return null;

        if (IsPveRoom)
        {
            // Bot 或自动选目标：优先选择带 3071402【不正确】可接远程挑战的怪物，其次选剩余血量最低者
            return inRange
                .OrderByDescending(m => m.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPveIncorrect) ? 1 : 0)
                .ThenBy(m => m.Hero.Hp)
                .First();
        }

        // PVP 自动选目标：优先选可 2 伤斩杀的敌方角色，其次选带 3071202 或血量最低者
        return inRange
            .OrderByDescending(e => e.Hero.Hp <= 2 ? 1 : 0)
            .ThenBy(e => e.Hero.Hp)
            .First();
    }

    private bool ApplyHero307SkillDamageHitLocked(
        Player caster,
        Player victim,
        int baseDamage,
        int extraAllDamageBonus,
        List<HeroAttrEffect> effects,
        List<Player> killedMonsters, bool isTentacle = false)
    {
        if (victim?.Hero == null || victim.Hero.Hp <= 0 || baseDamage <= 0) return false;

        int dmg = baseDamage + GetHero308CourageDamageBonusLocked(caster) + extraAllDamageBonus;
        if (_vulnerableTargets.GetValueOrDefault(victim.Id, 0) > 0) dmg += 1;
        dmg = ApplyDirectDamageModsLocked(victim, dmg, effects);
        if (dmg <= 0) return false;

        int ori = victim.Hero.Hp;
        victim.Hero.Hp = Math.Max(0, ori - dmg);
        int realDmg = ori - victim.Hero.Hp;
        _playerDamage[caster.Id] = _playerDamage.GetValueOrDefault(caster.Id) + realDmg;

        effects.Add(new HeroAttrEffect
        {
            PlayerId = victim.Id,
            Hp = new HeroHpChangeS2C
            {
                PlayerId = victim.Id,
                ChangeHp = -dmg,
                OriHp = ori,
                CurrHp = victim.Hero.Hp,
                RealChangeHp = -realDmg,
                RealHp = victim.Hero.Hp,
                MaxHp = victim.Hero.MaxHp,
                DamageType = 1,
                Killer = caster.Id
            }
        });

        if (!isTentacle) ApplyErosion(caster, victim, effects);
        if (victim.Hero.Hp == 0)
        {
            HandleHeroKilledLocked(caster, victim, effects);
            if (IsMonsterActor(victim) && !killedMonsters.Contains(victim))
            {
                killedMonsters.Add(victim);
            }
            return true;
        }

        if (realDmg > 0)
        {
            TryTriggerDamagedPassiveLocked(victim, effects);
        }
        return false;
    }

    private void IncrementHiroReviveStackLocked(Player hiro, int buffId, int skillId, List<HeroAttrEffect> effects)
    {
        if (hiro?.Hero == null) return;
        var existing = hiro.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
        if (existing != null)
        {
            existing.Progress += 1;
            existing.UseTime += 1;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = hiro.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = hiro.Id,
                    Buff = existing.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Update
                }
            });
        }
        else
        {
            var created = CreateBuff(buffId, keepRound: 0, progress: 1, buff_source.Types.source.Skill, skillId);
            created.Priority = 100;
            created.UseTime = 1;
            created.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = skillId });
            hiro.Hero.Buffs[created.UniqueId] = created;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = hiro.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = hiro.Id,
                    Buff = created.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Insert
                }
            });
        }
    }

    /// <summary>
    /// 307 PVE 主动技 30702 远程挑战启动辅助：标记战后返回出牌/掷骰阶段，并在推送 AskBattleS2C 后开战。
    /// </summary>
    private async Task StartHero307RemoteBattleLockedAsync(Player caster, Player targetMonster)
    {
        if (Room == null || caster?.Hero == null || targetMonster?.Hero == null) return;
        if (caster.Hero.Hp <= 0 || targetMonster.Hero.Hp <= 0) return;

        _returnToPreMovePhaseAfterRemoteBattle = true;
        await _sink.SendPushAsync(CmdIds.AskBattleS2C, new AskBattleS2C
        {
            PlayerId = caster.Id,
            AskPlayerId = targetMonster.Id,
            IsBattle = true
        });
        await StartFightLockedAsync(caster, targetMonster, isFightBack: false, allowCounter: true);
    }

    /// <summary>
    /// 战斗结束后检查是否属于 307 远程挑战，若是则返回掷骰前的出牌/移动阶段（不跳过本回合移动）。
    /// 返回 true 表示已接管后续流程。
    /// </summary>
    private async Task<bool> TryResumeAfterHero307RemoteBattleLockedAsync(Player turnOwner)
    {
        if (!_returnToPreMovePhaseAfterRemoteBattle) return false;
        _returnToPreMovePhaseAfterRemoteBattle = false;

        if (turnOwner?.Hero == null || turnOwner.Hero.Hp <= 0)
        {
            await EndCurrentTurnLockedAsync();
            return true;
        }

        if (turnOwner.IsBot)
        {
            long botId = turnOwner.Id;
            _ = RunDelayedAsync(600, () => ExecuteBotTurnAsync(botId));
        }
        else
        {
            await PromptPostEffectCardNextActionLockedAsync(turnOwner);
        }
        return true;
    }

    // ==================== 308 主动技能：30801(PVP) & 30802(PVE) 可能性（含 5403 发现 3 选 1） ====================

    /// <summary>
    /// 执行樱羽艾玛(308) 主动技能【可能性】（建议在 OnRelicAfterSkillUsedLocked 与技能基础特效推送之后调用，完全对齐官服 190459 seq=2055-&gt;2056 时序）：
    /// - PVP 30801：发现 3 张随机卡牌选择 1 张自己获得；
    /// - PVE 30802：指定 1 名友方角色，发现 3 张随机卡牌选择 1 张给予该角色；
    ///   若为战斗牌：目标获得 3080101【拿出勇气】(ATK+2, 造成伤害+1, 持续 1 回合)；
    ///   若为效果牌：目标回复 2 点生命并获得 3080102【运用智慧】(下次移动速度 +2)；
    ///   若目标为其他角色：触发 30812【成长】使艾玛自身获得该卡牌的 1 张复制。
    /// 返回 true 表示已向人类客户端推送 5403 发现选牌交互并接管后续流程。
    /// </summary>
    private async Task<bool> ExecuteHero308ActiveSkillLockedAsync(
        Player caster,
        UseEffectCardC2S req,
        int skillId)
    {
        if (Room == null || caster?.Hero == null) return false;

        var target = ResolveHero308SkillTargetLocked(caster, req);
        var candidates = PickEmaDiscoverCandidatesLocked(3);
        if (candidates.Count == 0)
        {
            Console.WriteLine($"[Skill/{skillId}] 公共牌池为空，无法执行【可能性】发现选牌");
            return false;
        }

        // 人类玩家：通过官服 5403 协议推送 3 选 1 发现卡牌弹窗
        if (!caster.IsBot)
        {
            long sn = NextSn();
            var ctx = new PendingEmaDiscoverContext
            {
                CasterId = caster.Id,
                TargetPlayerId = target.Id,
                SkillId = skillId,
                CandidateCardIds = candidates
            };
            _pending = new PendingAction
            {
                Sn = sn,
                CmdId = CmdHeroDiscoverCardC2S,
                PlayerId = caster.Id,
                Context = ctx
            };

            byte[] actionBytes = EncodeDiscoverCardActionBytes(candidates, target.Id, skillId);
            var pa = new PredictActionS2C { RoomRound = Room.Round };
            pa.Actions.Add(new party.model.Action
            {
                Id = CmdHeroDiscoverCardC2S,
                PlayerId = caster.Id,
                Sn = sn,
                Data = ByteString.CopyFrom(actionBytes),
                NotBro = false
            });
            await _sink.SendPushAsync(CmdIds.PredictActionS2C, pa);
            Console.WriteLine($"[Skill/{skillId}] {caster.Nick} 推送 5403 发现选牌 -> 目标={target.Nick}, 候选=[{string.Join(",", candidates)}]");
            return true;
        }

        // Bot 玩家：智能从 3 张候选牌中选 1 张立即结算
        int chosenCardId = PickBotBestDiscoverCardLocked(target, candidates);
        await ResolveHero308DiscoverSelectionLockedAsync(caster, target, skillId, chosenCardId);
        return false;
    }

    /// <summary>
    /// 处理客户端上行的 5403 发现卡牌选择请求（由 ClientSession 路由原始帧 Body 至此）。
    /// 兼容客户端回传下标 (0..N-1) 或直接回传 CardId 两种线协议编码，并回传 5404 成功确认包。
    /// </summary>
    public async Task HandleHero308DiscoverCardRawAsync(long upSn, byte[] payload, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdHeroDiscoverCardS2C, upSn, null);
                return;
            }

            var ctx = _pending?.CmdId == CmdHeroDiscoverCardC2S
                ? _pending.Context as PendingEmaDiscoverContext
                : null;
            _pending = null;

            var caster = GetPlayer(ctx?.CasterId ?? playerId) ?? GetPlayer(playerId);
            if (caster?.Hero == null)
            {
                await _sink.SendAckAsync(CmdHeroDiscoverCardS2C, upSn, null);
                return;
            }

            var target = GetPlayer(ctx?.TargetPlayerId ?? caster.Id) ?? caster;
            int skillId = ctx?.SkillId ?? (IsPveRoom ? SkillEmaPveActive : SkillEmaPvpActive);
            var candidates = ctx?.CandidateCardIds ?? PickEmaDiscoverCandidatesLocked(3);

            int chosenCardId = upSn == 0 ? PickBotBestDiscoverCardLocked(target, candidates)
                : DecodeSelectedDiscoverCardId(payload, candidates);

            // 先回传 SelectCardS2C(5404) 成功确认包（双 DLL 兼容：12.08 新 DLL 走原生 SelectCardS2C，旧 DLL 走 wire 编码）
            await _sink.SendAckAsync(CmdIds.SelectCardS2C, upSn, BuildSelectCardS2CMessage(caster.Id, chosenCardId));

            await ResolveHero308DiscoverSelectionLockedAsync(caster, target, skillId, chosenCardId);
            if (Room == null || Room.State != Room.Types.State.Running) return;

            // 选牌结算完成后衔接本回合后续出牌/掷骰阶段（对齐官服 152224 seq=223）
            await PromptPostEffectCardNextActionLockedAsync(caster);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ResolveHero308DiscoverSelectionLockedAsync(Player caster, Player target, int skillId, int chosenCardId)
    {
        if (Room == null || caster?.Hero == null || target?.Hero == null || chosenCardId <= 0) return;

        // 1. 给予目标玩家所选卡牌（官服允许暂超手牌上限，回合末再由弃牌流程裁剪）
        target.Hero.Cards.Add(CreateCardInfo(chosenCardId));
        await PushHeroAttrsLockedAsync(
            target.Id,
            CauseOrigin.Types.source.Unknown,
            0,
            new[] { BuildCardChangeEffect(target.Id, target.Hero) });
        await SendRoomHeroCardsIfHumanLockedAsync(target);

        // 2. PVE 30802 根据卡牌类型附加【拿出勇气】或【运用智慧】
        if (IsPveRoom && skillId == SkillEmaPveActive)
        {
            bool isCombatCard = IsCombatCardIdLocked(chosenCardId);
            var skillEffects = new List<HeroAttrEffect>();

            if (isCombatCard)
            {
                ApplyHero308CourageBuffLocked(target, skillId, skillEffects);
            }
            else
            {
                ApplyHero308WisdomAndHealLocked(target, skillId, skillEffects);
            }

            if (skillEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.Skill, skillId, skillEffects);
            }

            Console.WriteLine($"[Skill/30802] {caster.Nick} 发现卡牌 {chosenCardId}({(isCombatCard ? "战斗牌->拿出勇气" : "效果牌->回血2+运用智慧")}) 给予 {target.Nick}");
        }
        else
        {
            Console.WriteLine($"[Skill/30801] {caster.Nick} 发现卡牌 {chosenCardId} 入手");
        }

        // 3. PVE 30812【成长】：使其它角色获得卡牌后，自身获得该卡牌的复制
        if (IsPveRoom && caster.Id != target.Id)
        {
            var copyEffects = new List<HeroAttrEffect>();
            long growthBuffUid = OnHero308GrantedCardToOtherLocked(caster, target, chosenCardId, copyEffects);
            if (copyEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.HeroBuff, growthBuffUid, copyEffects);
                await SendRoomHeroCardsIfHumanLockedAsync(caster);
            }
        }
    }

    private void ApplyHero308CourageBuffLocked(Player target, int skillId, List<HeroAttrEffect> effects)
    {
        if (target?.Hero == null) return;
        const int atkBonus = 2;

        var existing = target.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == BuffEmaCourage);
        if (existing != null)
        {
            // BuffConflictManagementType = Replace：刷新 1 回合持续时间，不重复叠加 +2 ATK
            existing.KeepRound = 1;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = target.Id,
                    Buff = existing.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Update
                }
            });
        }
        else
        {
            var buff = CreateBuff(BuffEmaCourage, keepRound: 1, progress: 0, buff_source.Types.source.Skill, skillId);
            buff.Priority = 100;
            buff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = skillId });
            target.Hero.Buffs[buff.UniqueId] = buff;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = target.Id,
                    Buff = buff.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Insert
                }
            });
        }

        int alreadyApplied = _emaCourageAtkBonus.GetValueOrDefault(target.Id, 0);
        if (alreadyApplied < atkBonus)
        {
            int delta = atkBonus - alreadyApplied;
            target.Hero.Attack += delta;
            _emaCourageAtkBonus[target.Id] = atkBonus;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Atk = new HeroAtkChangeS2C
                {
                    PlayerId = target.Id,
                    CurrAtk = target.Hero.Attack
                }
            });
        }
    }

    private void ApplyHero308WisdomAndHealLocked(Player target, int skillId, List<HeroAttrEffect> effects)
    {
        if (target?.Hero == null) return;

        // 1. 回复 2 点生命值（潘大猛被动回血 +2；即使满血也推送恢复特效对齐官服 seq=219）
        int healAmt = !IsPveRoom && target.Hero.HeroId == 110 ? 4 : 2;
        int oriHp = target.Hero.Hp;
        int newHp = oriHp > 0 ? Math.Min(target.Hero.MaxHp, oriHp + healAmt) : oriHp;
        target.Hero.Hp = newHp;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = target.Id,
            Hp = new HeroHpChangeS2C
            {
                PlayerId = target.Id,
                ChangeHp = healAmt,
                OriHp = oriHp,
                CurrHp = newHp,
                RealChangeHp = healAmt,
                RealHp = newHp,
                MaxHp = target.Hero.MaxHp,
                DamageType = 1
            }
        });
        SyncPaparaLowHpPassiveLocked(target, effects);

        // 2. 挂载 3080102【运用智慧】（KeepRound=0, IsTriggerClear=True, Replace）并赋予下次移速 +2
        var existing = target.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == BuffEmaWisdom);
        if (existing != null)
        {
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = target.Id,
                    Buff = existing.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Update
                }
            });
        }
        else
        {
            var buff = CreateBuff(BuffEmaWisdom, keepRound: 0, progress: 0, buff_source.Types.source.Skill, skillId);
            buff.Priority = 100;
            buff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = skillId });
            target.Hero.Buffs[buff.UniqueId] = buff;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = target.Id,
                    Buff = buff.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Insert
                }
            });
        }

        _emaWisdomMoveBonus[target.Id] = 2;
        int dispMove = GetDisplayAddMoveForHero308Locked(target.Id);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = target.Id,
            AddMove = new HeroAddMoveChangeS2C
            {
                PlayerId = target.Id,
                CurrAddMove = Math.Max(0, dispMove),
                CurrDecMove = Math.Max(0, -dispMove)
            }
        });
    }

    private Player ResolveHero308SkillTargetLocked(Player caster, UseEffectCardC2S req)
    {
        if (!IsPveRoom) return caster;

        bool IsValidFriendly(Player p)
            => p?.Hero != null && !IsMonsterActor(p) && p.Hero.Hp > 0 && p.Hero.TeamId == caster.Hero.TeamId;

        if (req?.TargetIds != null && req.TargetIds.Count > 0)
        {
            foreach (long tid in req.TargetIds)
            {
                var t = GetPlayer(tid);
                if (IsValidFriendly(t)) return t;
            }
        }

        // Bot 或缺省目标：优先辅助攻击力最高的存活队友（同时触发 30812 复制一张给自己），否则选自己
        return Room.Players
            .Where(p => IsValidFriendly(p) && p.Id != caster.Id)
            .OrderByDescending(p => p.Hero.Attack)
            .ThenBy(p => p.Hero.Hp)
            .FirstOrDefault() ?? caster;
    }

    private List<int> PickEmaDiscoverCandidatesLocked(int count)
    {
        int mapId = Room?.MapId ?? 0;
        int mapType = Room?.MapType ?? 1;

        var pool = new List<int>();
        var effCards = _configs.GetPublicDeckCards(mapId, mapType, CardType.Effect);
        var batCards = _configs.GetPublicBattleCards(mapId, mapType, null);
        if (effCards != null) pool.AddRange(effCards.Select(c => c.Id));
        if (batCards != null) pool.AddRange(batCards.Select(c => c.Id));

        if (pool.Count == 0)
        {
            var fallback = _configs.GetPublicDeckCards(mapId, mapType, null);
            if (fallback != null) pool.AddRange(fallback.Select(c => c.Id));
        }

        var result = new List<int>(count);
        if (pool.Count == 0) return result;

        // 优先尽量抽 3 张互异卡牌，池子不足 3 张时允许重复
        var distinctPool = pool.Distinct().ToList();
        if (distinctPool.Count >= count)
        {
            var bag = new List<int>(distinctPool);
            for (int i = 0; i < count; i++)
            {
                int pickIdx = Random.Shared.Next(bag.Count);
                result.Add(bag[pickIdx]);
                bag.RemoveAt(pickIdx);
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                result.Add(pool[Random.Shared.Next(pool.Count)]);
            }
        }
        return result;
    }

    private bool IsCombatCardIdLocked(int cardId)
    {
        if (_configs.Card != null && _configs.Card.InfoDict.TryGetValue(cardId, out var cfg))
        {
            return cfg.CardType == CardType.Attack || cfg.CardType == CardType.Defend;
        }
        // 兜底：星趴战斗牌 ID 均在 10000..19999 区间
        return cardId >= 10000 && cardId < 20000;
    }

    private int PickBotBestDiscoverCardLocked(Player target, List<int> candidates)
    {
        if (candidates == null || candidates.Count == 0) return 0;
        if (!IsPveRoom || target?.Hero == null) return candidates[0];

        bool needHeal = target.Hero.Hp * 10 <= target.Hero.MaxHp * 6;
        if (needHeal)
        {
            int eff = candidates.FirstOrDefault(id => !IsCombatCardIdLocked(id));
            if (eff > 0) return eff;
        }
        int combat = candidates.FirstOrDefault(IsCombatCardIdLocked);
        return combat > 0 ? combat : candidates[0];
    }

    /// <summary>
    /// 轻量 SelectCardS2C(5404) 兜底编码器：仅在旧版 10/30 Runtime DLL 不含 SelectCardS2C 类型时启用。
    /// </summary>
    private sealed class FallbackSelectCardS2CMessage : IMessage
    {
        private readonly long _playerId;
        private readonly int _cardId;

        public FallbackSelectCardS2CMessage(long playerId, int cardId)
        {
            _playerId = playerId;
            _cardId = cardId;
        }

        public MessageDescriptor Descriptor => null;

        public int CalculateSize()
        {
            int size = 0;
            if (_playerId != 0) size += 1 + CodedOutputStream.ComputeFixed64Size((ulong)_playerId);
            if (_cardId != 0) size += 1 + CodedOutputStream.ComputeFixed32Size((uint)_cardId);
            return size;
        }

        public void MergeFrom(CodedInputStream input) { }

        public void WriteTo(CodedOutputStream output)
        {
            if (_playerId != 0)
            {
                output.WriteTag(1, WireFormat.WireType.Fixed64);
                output.WriteFixed64((ulong)_playerId);
            }
            if (_cardId != 0)
            {
                output.WriteTag(2, WireFormat.WireType.Fixed32);
                output.WriteFixed32((uint)_cardId);
            }
        }
    }

    /// <summary>
    /// 双 DLL 兼容构造 SelectCardS2C(5404)：12.08 新 DLL 走原生强类型属性，旧 DLL 走精确 wire format 兜底。
    /// </summary>
    private static IMessage BuildSelectCardS2CMessage(long playerId, int cardId)
    {
        var s2cType = typeof(UseEffectCardS2C).Assembly.GetType("party.protocol.SelectCardS2C");
        if (s2cType != null && Activator.CreateInstance(s2cType) is IMessage nativeMsg)
        {
            s2cType.GetProperty("PlayerId")?.SetValue(nativeMsg, playerId);
            s2cType.GetProperty("CardId")?.SetValue(nativeMsg, cardId);
            return nativeMsg;
        }

        return new FallbackSelectCardS2CMessage(playerId, cardId);
    }

    /// <summary>
    /// 按官服 12.08 SelectCardC2S(5403) 结构编码 PredictAction.Data（双 DLL 兼容）：
    /// 12.08 新 DLL 优先走原生 SelectCardC2S 序列化，旧 DLL 走精确 wire format（f2=packed fixed32 CardIds, f4=fixed64 TargetPlayerId, f5=fixed32 SkillId）。
    /// </summary>
    private static byte[] EncodeDiscoverCardActionBytes(List<int> cardIds, long targetPlayerId, int skillId)
    {
        var c2sType = typeof(UseEffectCardC2S).Assembly.GetType("party.protocol.SelectCardC2S");
        if (c2sType != null && Activator.CreateInstance(c2sType) is IMessage nativeMsg)
        {
            if (c2sType.GetProperty("CardIds")?.GetValue(nativeMsg) is IList list && cardIds != null)
            {
                foreach (int cid in cardIds) list.Add(cid);
            }
            c2sType.GetProperty("TargetPlayerId")?.SetValue(nativeMsg, targetPlayerId);
            c2sType.GetProperty("SkillId")?.SetValue(nativeMsg, skillId);
            return nativeMsg.ToByteArray();
        }

        using var ms = new MemoryStream();
        using (var cos = new CodedOutputStream(ms, leaveOpen: true))
        {
            if (cardIds != null && cardIds.Count > 0)
            {
                cos.WriteTag(2, WireFormat.WireType.LengthDelimited);
                cos.WriteLength(cardIds.Count * 4);
                foreach (int cid in cardIds)
                {
                    cos.WriteFixed32((uint)cid);
                }
            }
            if (targetPlayerId != 0)
            {
                cos.WriteTag(4, WireFormat.WireType.Fixed64);
                cos.WriteFixed64((ulong)targetPlayerId);
            }
            if (skillId != 0)
            {
                cos.WriteTag(5, WireFormat.WireType.Fixed32);
                cos.WriteFixed32((uint)skillId);
            }
            cos.Flush();
        }
        return ms.ToArray();
    }

    /// <summary>
    /// 从客户端上行 SelectCardC2S(5403) 原始字节中解析玩家选中的卡牌 ID（双 DLL 兼容）：
    /// 优先通过 12.08 原生 SelectCardC2S.Parser 解析 Idx，旧 DLL 兜底用 CodedInputStream 解析 field 3（同时兼容 0-based 下标与直接 CardId）。
    /// </summary>
    private static int DecodeSelectedDiscoverCardId(byte[] payload, List<int> candidates)
    {
        int fallback = candidates != null && candidates.Count > 0 ? candidates[0] : 0;
        if (payload == null || payload.Length == 0 || candidates == null || candidates.Count == 0)
            return fallback;

        try
        {
            var c2sType = typeof(UseEffectCardC2S).Assembly.GetType("party.protocol.SelectCardC2S");
            var parser = c2sType?.GetProperty("Parser")?.GetValue(null) as MessageParser;
            if (parser != null)
            {
                var parsed = parser.ParseFrom(payload);
                if (c2sType.GetProperty("Idx")?.GetValue(parsed) is int idx)
                {
                    if (idx >= 0 && idx < candidates.Count) return candidates[idx];
                    if (candidates.Contains(idx)) return idx;
                }
            }

            using var cis = new CodedInputStream(payload);
            while (!cis.IsAtEnd)
            {
                uint tag = cis.ReadTag();
                if (tag == 0) break;
                int fieldNum = WireFormat.GetTagFieldNumber(tag);
                var wireType = WireFormat.GetTagWireType(tag);

                if (fieldNum == 3)
                {
                    int rawVal = wireType switch
                    {
                        WireFormat.WireType.Fixed32 => (int)cis.ReadFixed32(),
                        WireFormat.WireType.Varint => cis.ReadInt32(),
                        _ => -1
                    };
                    if (rawVal >= 0 && rawVal < candidates.Count)
                    {
                        return candidates[rawVal];
                    }
                    if (candidates.Contains(rawVal))
                    {
                        return rawVal;
                    }
                }
                else
                {
                    cis.SkipLastField();
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Skill/5403] 解析客户端选牌包异常，回退第一张候选牌: {ex.Message}");
        }

        return fallback;
    }

    private async Task SendRoomHeroCardsIfHumanLockedAsync(Player player)
    {
        if (player?.Hero == null || player.IsBot) return;
        var msg = new RoomHeroCardChangeS2C { PlayerId = player.Id };
        msg.Cards.AddRange(player.Hero.Cards);
        await _sink.SendPushAsync(CmdIds.RoomHeroCardChangeS2C, msg);
    }

    // ==================== 308 被动 30812：使他人获牌后复制入手 ====================

    /// <summary>
    /// 樱羽艾玛(308) PVE 被动 30812【成长】统一触发钩子：
    /// 每当 granter（樱羽艾玛）使其他角色（receiver.Id != granter.Id）获得一张卡牌（cardId）时，
    /// 艾玛自身获得该卡牌的 1 张复制并追加手牌变更特效。
    /// 返回触发的 3081201 Buff UniqueId（未触发返回 0）。
    /// 可供 30802、30715、效果牌 21002/21021/21025 及新筹码 50101【花型头饰】统一调用。
    /// </summary>
    private long OnHero308GrantedCardToOtherLocked(Player granter, Player receiver, int cardId, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || cardId <= 0 || granter?.Hero == null || receiver?.Hero == null) return 0;
        if (IsMonsterActor(granter) || granter.Hero.HeroId != HeroIdEma) return 0;
        if (granter.Id == receiver.Id) return 0;

        var passiveBuff = granter.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == BuffEmaPveGrowthPassive);
        if (passiveBuff == null) return 0;

        granter.Hero.Cards.Add(CreateCardInfo(cardId));
        passiveBuff.UseTime += 1;
        effects.Add(BuildCardChangeEffect(granter.Id, granter.Hero));
        Console.WriteLine($"[Passive/30812] {granter.Nick} 使 {receiver.Nick} 获得卡牌 {cardId}，触发【成长】复制 1 张入手(当前手牌={granter.Hero.Cards.Count})");
        return passiveBuff.UniqueId;
    }

    // ==================== 战斗攻防、增伤、强制开战与受击/击杀被动钩子 ====================

    /// <summary>
    /// 307 二阶堂希罗攻击带有【不正确】(PVP:3071202 +3 / PVE:3071402 +2) 目标时的战斗攻击力加成（接入 StartFightLockedAsync）。
    /// </summary>
    private int GetHero307IncorrectAtkBonusLocked(Player attacker, Player defender)
    {
        if (attacker?.Hero == null || defender?.Hero == null) return 0;
        if (IsMonsterActor(attacker) || attacker.Hero.HeroId != HeroIdHiro) return 0;

        if (IsPveRoom)
        {
            return IsMonsterActor(defender) && defender.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPveIncorrect)
                ? 2
                : 0;
        }

        return !IsMonsterActor(defender) && defender.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPvpIncorrect)
            ? 3
            : 0;
    }

    /// <summary>
    /// 308 赋予的 3080101【拿出勇气】全伤害 +1 加成（接入战斗伤害、效果牌伤害、主动技能伤害）。
    /// </summary>
    private int GetHero308CourageDamageBonusLocked(Player attacker)
    {
        if (attacker?.Hero == null || IsMonsterActor(attacker)) return 0;
        return attacker.Hero.Buffs.Values.Any(b => b.BuffId == BuffEmaCourage) ? 1 : 0;
    }

    /// <summary>
    /// 307 PVE 被动 30714【正义的执行者】：希罗自身无法放过拥有 3071402【不正确】的怪物。
    /// </summary>
    private bool MustHero307ForceBattleLocked(Player attacker, Player defender)
    {
        if (!IsPveRoom || attacker?.Hero == null || defender?.Hero == null) return false;
        if (IsMonsterActor(attacker) || attacker.Hero.HeroId != HeroIdHiro) return false;
        if (!IsMonsterActor(defender) || defender.Hero.Hp <= 0) return false;
        return defender.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPveIncorrect);
    }

    /// <summary>
    /// 307 PVE 被动 30714【正义的执行者】：怪物对任意友方角色造成实际伤害(&gt;0)后（无论是否击倒），对该怪物施加 3071402【不正确】（不叠加）。
    /// </summary>
    private void OnMonsterDamagedPlayerForHero307Locked(Player monster, Player victim, int realDamage, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || realDamage <= 0) return;
        if (monster?.Hero == null || monster.Hero.Hp <= 0 || !IsMonsterActor(monster)) return;
        if (victim?.Hero == null || IsMonsterActor(victim)) return;

        // 检查受击玩家身上是否带有 3071401 团队光环（或队内存在 307）
        bool hasAura = victim.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPveJusticePassive)
            || (Room != null && Room.Players.Any(p => p.Hero != null && p.Hero.HeroId == HeroIdHiro && p.Hero.TeamId == victim.Hero.TeamId));
        if (!hasAura) return;

        // 不可叠加：已存在 3071402 时跳过
        if (monster.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPveIncorrect)) return;

        var markBuff = CreateBuff(BuffHiroPveIncorrect, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillHiroPveJustice);
        markBuff.Priority = 100;
        markBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = SkillHiroPveJustice });
        monster.Hero.Buffs[markBuff.UniqueId] = markBuff;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = monster.Id,
            Buff = new HeroBuffChangeS2C
            {
                PlayerId = monster.Id,
                Buff = markBuff.Clone(),
                Op = HeroBuffChangeS2C.Types.Oper.Insert
            }
        });
        Console.WriteLine($"[Passive/30714] 怪物 {monster.Nick} 对 {victim.Nick} 造成 {realDamage} 点伤害，被施加【不正确】(3071402)");
    }

    /// <summary>
    /// 角色或怪物被击倒时的 307/308 统一结算钩子（接入 HandleHeroKilledLocked）：
    /// 1) 清除倒地目标身上 IsDeathClear=True 的 3071202 / 3071402【不正确】；
    /// 2) PVP 30712：敌方角色击倒怪物或角色时，对该敌方角色施加 3071202【不正确】；
    /// 3) PVE 30715【挚友的期许】：307 被击倒时若樱羽艾玛(308)为友方，艾玛使希罗获得 1 张随机卡牌，并触发艾玛 30812 复制该牌。
    /// 注：3071101/3071301/3080101/3080102/3081102/3081202 均为 IsDeathClear=False，倒地时严格保留。
    /// </summary>
    private void OnActorKilledForHero307And308Locked(Player killer, Player victim, List<HeroAttrEffect> effects)
    {
        if (Room == null || victim?.Hero == null) return;

        // 1. 清除倒地目标身上 IsDeathClear=True 的【不正确】标记
        int clearBuffId = IsPveRoom ? BuffHiroPveIncorrect : BuffHiroPvpIncorrect;
        var toClear = victim.Hero.Buffs.Values.Where(b => b.BuffId == clearBuffId).ToList();
        foreach (var b in toClear)
        {
            victim.Hero.Buffs.Remove(b.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = victim.Id,
                    Buff = b.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
        }

        // 2. PVP 30712【正义的执行者】：敌方角色击倒任意角色或怪物时，对其施加 3071202
        if (!IsPveRoom && killer?.Hero != null && killer.Hero.Hp > 0 && !IsMonsterActor(killer))
        {
            bool hasHostileHiro = Room.Players.Any(p =>
                p?.Hero != null && !IsMonsterActor(p) &&
                p.Hero.HeroId == HeroIdHiro &&
                p.Id != killer.Id &&
                p.Hero.TeamId != killer.Hero.TeamId);

            if (hasHostileHiro && !killer.Hero.Buffs.Values.Any(b => b.BuffId == BuffHiroPvpIncorrect))
            {
                var pvpMark = CreateBuff(BuffHiroPvpIncorrect, keepRound: 0, progress: 0, buff_source.Types.source.Skill, SkillHiroPvpJustice);
                pvpMark.Priority = 100;
                pvpMark.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = SkillHiroPvpJustice });
                killer.Hero.Buffs[pvpMark.UniqueId] = pvpMark;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = killer.Id,
                    Buff = new HeroBuffChangeS2C
                    {
                        PlayerId = killer.Id,
                        Buff = pvpMark.Clone(),
                        Op = HeroBuffChangeS2C.Types.Oper.Insert
                    }
                });
                Console.WriteLine($"[Passive/30712] PVP {killer.Nick} 击倒 {victim.Nick}，被二阶堂希罗施加【不正确】(3071202)");
            }
        }

        // 3. PVE 30715【挚友的期许】：希罗被击倒时，若友方存在樱羽艾玛(308)，艾玛使希罗获得 1 张随机卡牌（同步触发艾玛 30812 复制）
        if (IsPveRoom && !IsMonsterActor(victim) && victim.Hero.HeroId == HeroIdHiro)
        {
            var ema = Room.Players.FirstOrDefault(p =>
                p?.Hero != null && !IsMonsterActor(p) &&
                p.Hero.HeroId == HeroIdEma &&
                p.Hero.TeamId == victim.Hero.TeamId);

            if (ema != null)
            {
                var randCards = PickEmaDiscoverCandidatesLocked(1);
                if (randCards.Count > 0)
                {
                    int drawnId = randCards[0];
                    victim.Hero.Cards.Add(CreateCardInfo(drawnId));
                    effects.Add(BuildCardChangeEffect(victim.Id, victim.Hero));
                    Console.WriteLine($"[Passive/30715] {victim.Nick}(307) 被击倒，友方 {ema.Nick}(308) 触发【挚友的期许】使其获得卡牌 {drawnId}");

                    // 联动触发樱羽艾玛 30812【成长】：因艾玛使希罗获牌，艾玛自身获得该卡牌的复制
                    OnHero308GrantedCardToOtherLocked(ema, victim, drawnId, effects);
                }
            }
        }
    }

    // ==================== 308 运用智慧移速消耗 & 回合结束 Buff 平账衰减 ====================

    /// <summary>
    /// 获取玩家当前由 3080102【运用智慧】提供的下次移动速度加成（接入 GetEffectiveMoveBonusLocked）。
    /// </summary>
    private int GetHero308WisdomMoveBonusLocked(Player player)
        => player == null ? 0 : _emaWisdomMoveBonus.GetValueOrDefault(player.Id, 0);

    private int GetDisplayAddMoveForHero308Locked(long playerId)
    {
        int turnBonus = _turnMoveBonus.GetValueOrDefault(playerId, 0);
        int overload = _mollyOverloadActive.Contains(playerId) ? 3 : 0;
        int wisdom = _emaWisdomMoveBonus.GetValueOrDefault(playerId, 0);
        return turnBonus + overload + wisdom;
    }

    /// <summary>
    /// 玩家掷出移动骰子后消耗 3080102【运用智慧】（KeepRound=0, IsTriggerClear=True）：
    /// 推送 MovePointBuffS2C(+2)、移除 3080102 Buff 并刷新 AddMove 显示（接入 OnPlayerMoveDiceRolledLockedAsync）。
    /// </summary>
    private async Task ConsumeHero308WisdomOnMoveRolledLockedAsync(Player player)
    {
        if (Room == null || player?.Hero == null || IsMonsterActor(player)) return;
        if (!_emaWisdomMoveBonus.Remove(player.Id, out int bonus) || bonus <= 0) return;

        var effects = new List<HeroAttrEffect>();
        long causeUid = 0;
        var wisdomBuff = player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == BuffEmaWisdom);
        if (wisdomBuff != null)
        {
            causeUid = wisdomBuff.UniqueId;
            player.Hero.Buffs.Remove(wisdomBuff.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = player.Id,
                    Buff = wisdomBuff.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
        }

        // 推送移速 Buff 触发表现（双 DLL 兼容：12.08 新 DLL 写 MovePoint，旧 10/30 DLL 回退写 Attrs）
        var mpMsg = new MovePointBuffS2C { PlayerId = player.Id };
        var mpProp = typeof(MovePointBuffS2C).GetProperty("MovePoint");
        if (mpProp != null && mpProp.CanWrite)
        {
            mpProp.SetValue(mpMsg, bonus);
        }
        else if (typeof(MovePointBuffS2C).GetProperty("Attrs")?.GetValue(mpMsg) is IList attrsList)
        {
            attrsList.Add(new AdditionAttribute { UniqueId = causeUid, MovePoint = bonus });
        }
        await _sink.SendPushAsync(CmdIds.MovePointBuffS2C, mpMsg);

        int remainDisp = GetDisplayAddMoveForHero308Locked(player.Id);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            AddMove = new HeroAddMoveChangeS2C
            {
                PlayerId = player.Id,
                CurrAddMove = Math.Max(0, remainDisp),
                CurrDecMove = Math.Max(0, -remainDisp)
            }
        });

        await PushHeroAttrsLockedAsync(
            player.Id,
            causeUid > 0 ? CauseOrigin.Types.source.HeroBuff : CauseOrigin.Types.source.Skill,
            causeUid > 0 ? causeUid : SkillEmaPveActive,
            effects);
    }

    /// <summary>
    /// 玩家回合结束时平账清理 3080101【拿出勇气】与 3081102/3081202【成长】（接入 ClearTurnTempBonusesLockedAsync）。
    /// 注意：3080102【运用智慧】为“下次移动生效一次”，不在回合结束清除。
    /// </summary>
    private void DecayHero307And308BuffsOnTurnEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        var hero = player.Hero;

        // 1. 清理 3080101【拿出勇气】(KeepRound=1，在持有者自身回合结束到期并平账退回 ATK)
        var courageBuffs = hero.Buffs.Values.Where(b => b.BuffId == BuffEmaCourage).ToList();
        bool removedCourage = false;
        foreach (var b in courageBuffs)
        {
            hero.Buffs.Remove(b.UniqueId);
            removedCourage = true;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = player.Id,
                    Buff = b.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
        }
        if (_emaCourageAtkBonus.Remove(player.Id, out int atkBonus) && atkBonus > 0)
        {
            hero.Attack = Math.Max(0, hero.Attack - atkBonus);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Atk = new HeroAtkChangeS2C
                {
                    PlayerId = player.Id,
                    CurrAtk = hero.Attack
                }
            });
        }
        else if (removedCourage)
        {
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Atk = new HeroAtkChangeS2C
                {
                    PlayerId = player.Id,
                    CurrAtk = hero.Attack
                }
            });
        }

        // 2. 清理 3081102 / 3081202【成长】(KeepRound=1，回合结束恢复出牌上限)
        bool hadExtraCard = _emaGrowthExtraCardBonus.Remove(player.Id);
        var growthBuffs = hero.Buffs.Values
            .Where(b => b.BuffId is BuffEmaPvpGrowthCard or BuffEmaPveGrowthCard)
            .ToList();
        foreach (var b in growthBuffs)
        {
            hero.Buffs.Remove(b.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = player.Id,
                    Buff = b.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
        }
        if (hadExtraCard || growthBuffs.Count > 0)
        {
            hero.UseCardMaxNum = GetPlayerUseCardMaxNum(player);
        }
    }
}
