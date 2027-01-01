using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// GameRoom 扩展模块：负责 PVE 怪物刷新/AI 回合、地图任务与进度条推进、
/// 全角色主动技能释放与冷却管理，以及 PVE 专属地块结算。
/// </summary>
public sealed partial class GameRoom
{
    private long _nextBuffUid = 1;
    private readonly Dictionary<int, int> _monsterCounts = new();
    private bool _bossSpawned;
    private bool _bossAwakened = true;
    private bool _bossDefeated;
    private bool _inMonsterPhase;
    private int _pveProgressLimit = 10;
    private bool _shopOpenedBySkill;
    private bool _skipLandingAfterBattle;
    private readonly Queue<long> _monsterTurnQueue = new();
    private readonly Queue<int> _pendingMissionIds = new();
    private readonly Dictionary<long, int> _turnMoveBonus = new();
    private readonly HashSet<long> _lukaDice = new();
    private readonly HashSet<long> _lukaForceDir = new();
    private readonly Dictionary<long, bool> _turnDoubleDice = new();
    private readonly Dictionary<long, int> _turnFixedDice = new();
    private readonly Dictionary<long, int> _turnTempAtk = new();
    private readonly Dictionary<long, int> _turnTempDef = new();
    private readonly Dictionary<long, int> _turnCardUsedCount = new();
    private readonly Dictionary<long, int> _turnDamageShield = new();
    private readonly Dictionary<long, int> _turnCardDistBonus = new();
    private readonly HashSet<long> _turnUnstoppable = new();
    private readonly HashSet<long> _turnExtraEvent = new();
    private readonly Dictionary<long, int> _vulnerableTargets = new(); // 怪物虚弱印记或狂暴，宿命回响由独立标记管理。
    private readonly HashSet<int> _triggeredProgressEvents = new();    // 已触发的 PVE 进度条事件 ID
    private readonly List<(long Target, int RemainingRounds, int HealPerTurn)> _poisonHealHot = new(); // 20006 以毒攻毒
    private readonly List<(long Target, int RemainingRounds, int DmgPerTurn, long OwnerId)> _expiredBentoDot = new(); // 20019 过期便当
    private readonly List<(long A, long B, int RemainingRounds, Buff Left, Buff Right)> _soulLinks = new(); // 20007 灵魂链接
    private readonly Dictionary<long, List<(int DeltaAtk, int DeltaDef, int RemainingRounds)>> _timedStatBuffs = new(); // 多回合攻防增益（狂暴/王之力/岿然不动）
    private readonly HashSet<long> _madnessNextAttack = new(); // 20020 丧心病狂
    private readonly Dictionary<int, List<(long BuffUid, int SummonId, long OwnerId)>> _landTraps = new(); // 棋盘陷阱/路障 (2001/2002/2005/2100)
    private List<int> _currentRelicOffers = new(); // 当前筹码三选一候选列表

    // ===== 角色专属机制状态 =====
    private readonly Dictionary<long, int> _misakiSwordQiStacks = new();       // 美咲(115) 剑气层数 (0..3)
    private readonly Dictionary<long, int> _misakiSwordQiAtkBonus = new();     // 美咲(115) 剑气当前附加的永久攻击力 (0/1/2/5)
    private readonly HashSet<long> _paparaLifestealThisRound = new();          // 帕帕拉(106) 本轮吸血状态
    private readonly Dictionary<long, HashSet<int>> _tempHandCardUids = new(); // 娜蒂斯(116) 等技能生成的临时手牌 UID（回合末丢弃）
    private readonly Dictionary<long, int> _streamerLoveStacks = new();        // 主播女孩(302) 无法承受的爱(3021101) 层数 (0..4)
    private readonly HashSet<long> _streamerConsumeLoveAtTurnEnd = new();      // 主播女孩(302) 发动技能后回合末扣除 4 层
    private readonly HashSet<long> _paparaLowHpAtkActive = new();              // 帕帕拉(106) 半血被动「可爱即正义」(+3 攻) 是否处于激活态
    private readonly HashSet<long> _hero119CdReducedThisTurn = new();          // 星魅琉华(119) 本回合已触发「蓄势待发」保障点减 CD
    private readonly HashSet<long> _alanaCourageActive = new();                // 阿兰娜(103) 被动「鼓起勇气」(+3 攻击) 激活标记
    private readonly HashSet<long> _alanaDamagedSinceLastTurn = new();         // 阿兰娜(103) 上次自己回合开始后是否受到过伤害
    private readonly Dictionary<long, int> _komachiEffectCardCount = new();    // 小町(104) 被动「复制忍者」效果牌使用计数
    private readonly Dictionary<long, int> _komachiEffectDmgBonus = new();     // 小町(104) 突破 10401 永久效果牌伤害加成
    private readonly HashSet<long> _padmanNextAtkDiceSix = new();              // 派德曼(105) 突破 10501 攻骰<2 后下次攻骰必为 6
    private readonly Dictionary<long, int> _z3000KillCount = new();            // Z3000(109) 突破 10901 累计击倒怪物计数（每 2 只永久 ATK+1）
    private readonly Dictionary<long, int> _streamerLoveMaxCap = new();        // 主播女孩(302) 突破 30201 永久提升的层数上限（基础 4）
    private readonly Dictionary<long, int> _mollyMoveChargePoints = new();     // 茉莉(117) 被动「移动充能」累计移动点数 (0..12)
    private readonly Dictionary<long, int> _mollyChargeTriggerCount = new();   // 茉莉(117) 移动充能触发次数（偶攻奇防交替永久 +1）
    private readonly HashSet<long> _mollyBreakPendingNextMove = new();         // 茉莉(117) 突破 11701 开技能后待判定下次移动点数 (>=10 攻+2，反之防+2)
    private readonly HashSet<long> _mollyOverloadActive = new();               // 茉莉(117) 主动技「能量过载」移速+3 持续 1 轮标记
    private readonly Dictionary<long, int> _mollyOverloadDefDebt = new();      // CORE-13: 茉莉(117) 过载 -3 防跌破 0 时保留的负防欠债
    private readonly Dictionary<long, int> _mollyTurnDefDebtOffset = new();    // CORE-13: 茉莉(117) 本回合临时 +2 防抵消的负防欠债额
    private readonly Dictionary<long, int> _nadisCoercionAtkBonus = new();     // CORE-12: 娜蒂斯(116) 威压写入面板的攻击增益（持续至回合末）
    private readonly Dictionary<long, List<(int DeltaAtk, int KeepActions)>> _kingPowerStacks = new(); // CORE-33: 21004 王之力按行动末递减
    private bool _propagatingSoulLink;                                         // SYS-107: 灵魂链接传导防重入守卫
    private readonly List<int> _pendingTrainTrackNodes = new();                // SYS-31: 31003 列车预告轨迹（下轮结算 -5 伤害）
    private readonly HashSet<int> _thunderCloudNodes = new();                  // SYS-15: 30016 导电危机雷云中心节点
    private int _thunderCloudRoundsLeft;                                       // SYS-15: 30016 雷云剩余轮数
    private long _bountyStarChosenId;                                          // SYS-33: PVP 悬赏星选者（10002 辉冠）
    private readonly Dictionary<long, int> _lastMovePointByPlayer = new();     // 60014 晕船 / 30018 口袋漏了记录本次移动点数

    private bool HasHeroBreak(Player player, int breakId)
        => IsPveRoom && player?.Hero?.PveHeroStrengthen?.Talent?.Contains(breakId) == true;

    /// <summary>
    /// 阿兰娜(103) 是否正处于铁处女（1030101 / 1030201）持续期间：免疫陷阱/路障，且无法被怪物或敌方玩家挑战。
    /// </summary>
    private bool IsAlanaIronMaidenActiveLocked(Player player)
        => player?.Hero != null && !IsMonsterActor(player) && player.Hero.HeroId == 103
           && player.Hero.Buffs.Values.Any(b => b.BuffId == 1030101 || b.BuffId == 1030201);

    /// <summary>
    /// 阿兰娜(103) 是否正处于铁处女全免伤状态（1030201 且仍在发动回合）：免疫一切来源的伤害，且攻击时无法被反击。
    /// </summary>
    private bool IsAlanaDamageImmuneLocked(Player player)
        => player?.Hero != null && !IsMonsterActor(player) && player.Hero.HeroId == 103
           && player.Hero.Buffs.Values.Any(b => b.BuffId == 1030201 && _ironGuard.Contains(player.Id));

    /// <summary>
    /// 同步设置阿兰娜(103) 被动「鼓起勇气！」(10311 / Buff 1031101)：不叠加 +3 永久攻，受伤或倒地时清除。
    /// </summary>
    private void SetAlanaCourageLocked(Player player, bool active, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player) || player.Hero.HeroId != 103) return;
        var hero = player.Hero;
        if (active && hero.Hp > 0)
        {
            if (_alanaCourageActive.Add(player.Id))
            {
                hero.Attack += 3;
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
                if (!hero.Buffs.Values.Any(b => b.BuffId == 1031101))
                {
                    var buff = CreateBuff(1031101, 0, 0, buff_source.Types.source.Skill, 10311);
                    hero.Buffs[buff.UniqueId] = buff;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = buff, Op = HeroBuffChangeS2C.Types.Oper.Insert }
                    });
                }
            }
        }
        else if (_alanaCourageActive.Remove(player.Id))
        {
            hero.Attack = Math.Max(0, hero.Attack - 3);
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
            RemoveBuffByIdLocked(player, 1031101, effects);
        }
    }

    /// <summary>
    /// 统一获取玩家当前的全部移动速度加成（含本回合临时移速、茉莉持续 1 轮的能量过载 +3 以及筹码/星级永久移速）。
    /// 普通掷骰与疾行格再投骰子均必须调用此方法，确保本回合移速加成在多次移动中始终生效。
    /// </summary>
    private int GetEffectiveMoveBonusLocked(Player player)
    {
        if (player?.Hero == null) return 0;
        int overload = _mollyOverloadActive.Contains(player.Id) ? 3 : 0;
        return _turnMoveBonus.GetValueOrDefault(player.Id) + SingleMoveBonus(player)
            + (HasStatus(player, 6015702) ? 2 : 0)
            + _padmanRolls.GetValueOrDefault(player.Id).Move
            + overload
            + GetRelicMoveBonus(player)
            + GetLibrary82016ExtraMoveBonusLocked(player)
            + GetHero308WisdomMoveBonusLocked(player)
            + GetLuckyStarMoveBonusLocked(player)
            + GetTermMoveSpeedBonusLocked()
            + (Room.RoomTerms.Contains(60102) && Layers(player, 2101001) > 0 ? 2 : 0)
            + 3 * Layers(player, 3031102)
            + (IsFloating(player) ? 2 : 0)
            + 2 * (Layers(player, 3051203) + Layers(player, 3051302) + Layers(player, 1281102))
            - (Layers(player, 1090101) > 0 ? 2 : 0)
            - (Layers(player, 1120101) > 0 ? 3 : 0)
            - (Layers(player,10711103) > 0 ? 1 : 0)
            - (Layers(player, 1290101) > 0 ? 2 : 0);
    }

    /// <summary>
    /// 掷出最终移动点数后触发的角色专属被动与突破统一入口（普通掷骰、Bot 掷骰、疾行格再掷骰全部经过）：
    /// 1) 蓝海晴(114) 被动「幸运6」：最终点数 == 6 获得 6 星币；
    /// 2) 茉莉(117) 突破 11701：开技能后下次移动点数 >= 10 本回合 ATK+2，反之 DEF+2；
    /// 3) 茉莉(117) 被动「移动充能」：每累计 13 点移动点数交替永久 ATK+1、DEF+1，并更新 1171101 图标进度。
    /// </summary>
    private async Task OnPlayerMoveDiceRolledLockedAsync(Player player, int finalMovePoint)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        var hero = player.Hero;
        var effects = new List<HeroAttrEffect>();
        _academyPursuit = null;
        _lastMovePointByPlayer[player.Id] = finalMovePoint;
        OnTerm60006MoveFinishedLocked(player, finalMovePoint, effects);
        bool refresh = Room.MapId == 82017 && RemoveBuffByIdLocked(player, 8000101, effects);
        foreach (int id in new[] { 1090101, 1281102, 1290101, 3051203, 3051302, 5008802 })
            refresh |= RemoveBuffByIdLocked(player, id, effects);
        if (refresh) AppendAddMoveSyncEffectLocked(player, effects);
        if (hero.HeroId == 305 && finalMovePoint >= 6) AddEdgeGold(player, 1, effects);
        OnRelicRollLocked(player, finalMovePoint, effects);
        int causeSkillId = hero.HeroId == 305 ? (IsPveRoom ? 30512 : 30511) : 0;

        // 1. 蓝海晴(114)：移动最终点数为 6 获得 6 星币
        if (hero.HeroId == 114 && finalMovePoint == 6)
        {
            int ori = hero.Gold;
            hero.Gold += 6;
            causeSkillId = 11411;
            Console.WriteLine($"[Passive/114] {player.Nick} 移动点数为 6，触发被动获得 6 星币 ({ori} -> {hero.Gold})");
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = 6, OriGold = ori, CurrGold = hero.Gold }
            });
        }

        // 2. 茉莉(117)：突破 11701 下次移动点数判定 + 被动「移动充能」累计 13 点交替永久加攻/加防
        if (hero.HeroId == 117)
        {
            causeSkillId = IsPveRoom && HasHeroBreak(player, 11701) ? 11712 : 11711;
            if (_mollyBreakPendingNextMove.Remove(player.Id))
            {
                if (finalMovePoint >= 10)
                {
                    hero.Attack += 2;
                    _turnTempAtk[player.Id] = _turnTempAtk.GetValueOrDefault(player.Id) + 2;
                    effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
                    Console.WriteLine($"[Break/117] {player.Nick} 移动点数={finalMovePoint}(>=10)，本回合攻击力 +2 -> {hero.Attack}");
                }
                else
                {
                    // CORE-13: 若过载存在负防欠债，先以 +2 防抵消欠债，仅超出部分写入面板防御。
                    int debt = _mollyOverloadDefDebt.GetValueOrDefault(player.Id);
                    int absorbed = Math.Min(debt, 2);
                    int visibleGain = 2 - absorbed;
                    if (absorbed > 0)
                    {
                        _mollyOverloadDefDebt[player.Id] = debt - absorbed;
                        _mollyTurnDefDebtOffset[player.Id] = _mollyTurnDefDebtOffset.GetValueOrDefault(player.Id) + absorbed;
                    }
                    if (visibleGain > 0)
                    {
                        hero.Defense += visibleGain;
                        _turnTempDef[player.Id] = _turnTempDef.GetValueOrDefault(player.Id) + visibleGain;
                        effects.Add(new HeroAttrEffect { PlayerId = player.Id, Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense } });
                    }
                    Console.WriteLine($"[Break/117] {player.Nick} 移动点数={finalMovePoint}(<10)，本回合防御力 +2 (抵债={absorbed}, 面板+{visibleGain}) -> {hero.Defense}");
                }
            }

            if (finalMovePoint > 0)
            {
                // CORE-36: 1171101 保留累计总步数而非取模余数，每满 13 步交替永久加攻/加防。
                int acc = _mollyMoveChargePoints.GetValueOrDefault(player.Id, 0) + finalMovePoint;
                int atkGain = 0;
                int defGain = 0;
                int trig = _mollyChargeTriggerCount.GetValueOrDefault(player.Id, 0);
                while (acc >= (trig + 1) * 13)
                {
                    if (trig % 2 == 0)
                    {
                        hero.Attack += 1;
                        atkGain++;
                    }
                    else
                    {
                        hero.Defense += 1;
                        defGain++;
                    }
                    trig++;
                }
                _mollyChargeTriggerCount[player.Id] = trig;
                _mollyMoveChargePoints[player.Id] = acc;

                if (atkGain > 0)
                {
                    effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
                }
                if (defGain > 0)
                {
                    effects.Add(new HeroAttrEffect { PlayerId = player.Id, Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense } });
                }

                // 同步更新左下角「移动充能」图标 1171101 的当前累计进度 (0..12)
                var chargeBuff = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1171101);
                if (chargeBuff != null)
                {
                    chargeBuff.KeepRound = 0;
                    chargeBuff.Progress = acc;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = chargeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                    });
                }
                else
                {
                    chargeBuff = CreateBuff(1171101, 0, acc, buff_source.Types.source.Skill, 11711);
                    hero.Buffs[chargeBuff.UniqueId] = chargeBuff;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = chargeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                    });
                }

                if (atkGain > 0 || defGain > 0)
                {
                    Console.WriteLine($"[Passive/117] {player.Nick} 移动充能触发！(永久攻+{atkGain}/防+{defGain} -> 攻{hero.Attack}/防{hero.Defense}，剩余进度={acc}/13)");
                }
            }
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, causeSkillId, effects);
        }

        await ConsumeHero308WisdomOnMoveRolledLockedAsync(player);
    }

    private Task TryTriggerLanHaiQingSixGoldLockedAsync(Player player, int finalMovePoint)
        => OnPlayerMoveDiceRolledLockedAsync(player, finalMovePoint);

    private static int GetMisakiSwordQiBonus(int stacks) => stacks switch
    {
        1 => 1,
        2 => 2,
        >= 3 => 5,
        _ => 0
    };

    /// <summary>
    /// 同步设置美咲(115)的剑气层数(0..3)：
    /// - 攻击力永久随层数动态变为 +0/+1/+2/+5（不会在回合结束被清零）
    /// - Buff 1150101 使用 KeepRound=0（永久无回合数字）、Progress=层数（右下角显示 1/2/3 层）
    /// </summary>
    private void SetMisakiSwordQiLocked(Player player, int newStacks, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || player.Hero.HeroId != 115) return;
        var hero = player.Hero;
        int clamped = Math.Clamp(newStacks, 0, 3);
        int prevBonus = _misakiSwordQiAtkBonus.GetValueOrDefault(player.Id, 0);
        int nextBonus = GetMisakiSwordQiBonus(clamped);

        _misakiSwordQiStacks[player.Id] = clamped;
        _misakiSwordQiAtkBonus[player.Id] = nextBonus;

        int atkDelta = nextBonus - prevBonus;
        if (atkDelta != 0)
        {
            hero.Attack = Math.Max(0, hero.Attack + atkDelta);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack }
            });
        }

        int qiId = HasHeroBreak(player, 11501) ? 1151201 : 1150101;
        var existing = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == qiId);
        if (clamped > 0)
        {
            if (existing != null)
            {
                existing.KeepRound = 0;
                existing.Progress = clamped;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = existing, Op = HeroBuffChangeS2C.Types.Oper.Update }
                });
            }
            else
            {
                var buff = CreateBuff(qiId, 0, clamped, buff_source.Types.source.Skill, qiId == 1151201 ? 11512 : 11511);
                hero.Buffs[buff.UniqueId] = buff;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = buff, Op = HeroBuffChangeS2C.Types.Oper.Insert }
                });
            }
        }
        else if (existing != null)
        {
            hero.Buffs.Remove(existing.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = existing, Op = HeroBuffChangeS2C.Types.Oper.Delete }
            });
        }
    }

    /// <summary>
    /// 同步设置主播女孩(302)的「无法承受的爱」(3021101)层数(0..上限，基础 4 层，突破 30201 可永久提高)，KeepRound=0、Progress=层数。
    /// </summary>
    private void SetStreamerLoveLocked(Player player, int newStacks, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || (player.Hero.HeroId != 302 && !(player.Hero.HeroId == 301 && HasAngelPartner(player, 302)))) return;
        var hero = player.Hero;
        int cap = _streamerLoveMaxCap.GetValueOrDefault(player.Id, 4);
        int clamped = Math.Clamp(newStacks, 0, cap);
        AdjustLoveStats(player, _streamerLoveStacks.GetValueOrDefault(player.Id), clamped, effects);
        _streamerLoveStacks[player.Id] = clamped;

        var existing = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 3021101);
        if (clamped > 0)
        {
            if (existing != null)
            {
                existing.KeepRound = 0;
                existing.Progress = clamped;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = existing, Op = HeroBuffChangeS2C.Types.Oper.Update }
                });
            }
            else
            {
                var buff = CreateBuff(3021101, 0, clamped, buff_source.Types.source.Skill, hero.HeroId == 301 ? 30113 : 30211);
                hero.Buffs[buff.UniqueId] = buff;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = buff, Op = HeroBuffChangeS2C.Types.Oper.Insert }
                });
            }
        }
        else if (existing != null)
        {
            hero.Buffs.Remove(existing.UniqueId);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = existing, Op = HeroBuffChangeS2C.Types.Oper.Delete }
            });
        }
    }

    private bool IsPveRoom => Room != null && _configs.IsPveMode(Room.MapType);

    // 每个房间独立抽取临时编号。只记录已交换的槽位，避免为每局预分配整张表。
    private const int MonsterIdBase = 200_000;
    private const int MonsterIdCount = 1 << 19;
    private readonly Dictionary<int, int> _monsterIdSlots = new();
    private readonly Dictionary<long, long> _monsterSpawnOrder = new();
    private int _monsterIdCursor;

    private void ResetMonsterIds()
    {
        _monsterIdCursor = 0;
        _monsterIdSlots.Clear();
        _monsterSpawnOrder.Clear();
    }

    private long NextMonsterEntityId()
    {
        // 固定输入字节序，独立于地图、掉落与战斗用的随机数。仅在房间锁内调用。
        Span<byte> input = stackalloc byte[12];
        Span<byte> digest = stackalloc byte[32];
        BinaryPrimitives.WriteInt64LittleEndian(input, Room.Id);
        while (_monsterIdCursor < MonsterIdCount)
        {
            int remaining = MonsterIdCount - _monsterIdCursor;
            BinaryPrimitives.WriteInt32LittleEndian(input[8..], _monsterIdCursor++);
            SHA256.HashData(input, digest);
            int pick = (int)(BinaryPrimitives.ReadUInt32LittleEndian(digest) % (uint)remaining);
            int last = remaining - 1;
            int slot = _monsterIdSlots.GetValueOrDefault(pick, pick);
            if (pick != last)
                _monsterIdSlots[pick] = _monsterIdSlots.GetValueOrDefault(last, last);
            _monsterIdSlots.Remove(last);

            // 已消耗的编号永不放回，防止旧帧或延时效果命中新实体。
            long id = MonsterIdBase + slot;
            if (GetActor(id) != null) continue;
            _monsterSpawnOrder.Add(id, _monsterIdCursor);
            return id;
        }
        return 0;
    }

    // 以房间内的实体表为准，序列化后的快照也能按编号识别。
    private bool IsMonsterActor(Player actor) =>
        actor != null && Room?.Monsters.Any(monster => monster.Id == actor.Id) == true;

    /// <summary>
    /// 统一按实体 ID 查找玩家或怪物（技能、卡牌、战斗与击杀均走此方法）。
    /// </summary>
    private Player GetActor(long id)
    {
        if (Room == null) return null;
        return Room.Players.FirstOrDefault(p => p.Id == id)
               ?? Room.Monsters.FirstOrDefault(m => m.Id == id);
    }

    // ==================== PVE 地图任务 & 怪物初始化 ====================

    private void InitPveMissionsAndMonstersLocked()
    {
        Room.Monsters.Clear();
        ResetFestival();
        ResetWaveBranches();
        Room.MapMissions.Clear();
        _pendingMissionIds.Clear();
        _monsterTurnQueue.Clear();
        _contactFights.Clear();
        _contactRemainder = null;
        Room.MonsterAtkAdd = 0;
        Room.MonsterDefAdd = 0;
        _libPendingDeathProgressDelta = 0;
        _platformAttempt = -1;
        _reportsPlayed = 0;
        ResetTermState();
        ResetMonsterRules();
        _waterSuppressed.Clear();
        _triggeredProgressEvents.Clear();
        ResetMonsterIds();
        _monsterCounts.Clear();
        ResetLateMonsterOrder();
        _bossSpawned = false;
        _bossAwakened = true;
        _bossDefeated = false;
        _inMonsterPhase = false;
        _pveProgressLimit = 0;
        _pendingTrainTrackNodes.Clear();
        _thunderCloudNodes.Clear();
        _thunderCloudRoundsLeft = 0;
        _bountyStarChosenId = 0;
        _lastMovePointByPlayer.Clear();

        if (!IsPveRoom)
        {
            Room.GameProgress = 0;
            Room.GameMaxProgress = 0;
            Room.MapEventIds.Clear();
            if (_configs.Map != null && _configs.Map.InfoDict.TryGetValue(Room.MapId, out var pvpMapCfg) && pvpMapCfg.MapeventIDs.Count > 0)
            {
                Room.MapEventIds.AddRange(pvpMapCfg.MapeventIDs.Distinct());
            }
            return;
        }

        if (TryInitLibrary82016OnMatchStartLocked()) return;

        var diffItem = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
        _pveProgressLimit = Math.Max(6, diffItem?.ProgressLimit > 0 ? diffItem.ProgressLimit : 10);
        // 同步写入官方进度事件列表 Room.MapEventIds（合并地图静态 MapeventIDs 以兼容 34003 等）
        Room.MapEventIds.Clear();
        if (_configs.Map != null && _configs.Map.InfoDict.TryGetValue(Room.MapId, out var pveMapCfg) && pveMapCfg.MapeventIDs.Count > 0)
        {
            foreach (int mid in pveMapCfg.MapeventIDs)
            {
                if (!Room.MapEventIds.Contains(mid)) Room.MapEventIds.Add(mid);
            }
        }
        if (diffItem != null)
        {
            foreach (int pe in diffItem.ProgressEvents)
            {
                if (!Room.MapEventIds.Contains(pe)) Room.MapEventIds.Add(pe);
            }
            // 若当前难度的后续进度事件包含“开始行动”（如御魂图进度 3 天王寺开始行动、海盗图进度 9/11 Boss 开始行动），则开局 Boss 处于待机状态
            foreach (int peId in diffItem.ProgressEvents)
            {
                if (_configs.MapEvent?.InfoDict.TryGetValue(peId, out var me) == true
                    && me.Triggerparams.Count > 0 && me.Triggerparams[0] > 1)
                {
                    string peDesc = _configs.GetMapEventDesc(peId);
                    if (!string.IsNullOrEmpty(peDesc) && peDesc.Contains("开始行动"))
                    {
                        _bossAwakened = false;
                        break;
                    }
                }
            }
        }
        // 官方 PVE 地图第 1 回合处于进度 1；注意 Room.GameMaxProgress 表示本局已到达过的最高进度（而非上限），
        // 客户端 UIBattleInfo_Button_PVEProgressItem 据 progress >= GameMaxProgress 决定是否渲染怪物/Boss 预告图标！
        Room.GameProgress = 1;
        Room.GameMaxProgress = 1;

        // 1. 初始化 PVE 地图任务（优先读取当前地图难度的 PveMissions 配置）
        var missionIds = new List<int>();
        if (diffItem != null && diffItem.PveMissions.Count > 0)
        {
            missionIds.AddRange(diffItem.PveMissions.Distinct());
        }
        else if (_configs.PVEMission != null)
        {
            // 兜底：若该地图未配任务，则挑选 2 个通用击杀任务
            missionIds.AddRange(_configs.PVEMission.Infos
                .Where(m => m.MissionTargetConfigs.ContainsKey((int)PVEMissionTargetType.KillMonster))
                .Take(2)
                .Select(m => m.Id));
        }

        int activeLimit = Room.MapId is 82007 or 82008 or 82013 or 82014 or 82015 or 82017 or 82010 or 82012 or 83001 or 83002 or 83003
            ? missionIds.Count : 2;
        var builtMissions = new List<(int Id, MapMission Mission, bool IsKillMonster)>();
        foreach (int mid in missionIds)
        {
            if (Room.MapId is 82013 or 82015 && _configs.PVEMission.InfoDict.TryGetValue(mid, out var branch)
                && branch.PveMissionTriggerType == PVEMissionTriggerType.VoteResult) continue;
            var mm = BuildMapMissionFromConfig(mid);
            if (mm == null) continue;
            bool isKillMon = mm.Targets.Any(t => t.TargetType == MapMissionTarget.Types.Type.KillMonster && t.TargetId.Count > 0);
            builtMissions.Add((mid, mm, isKillMon));
        }

        // Preserve the configured task list when all objectives are active together.
        foreach (var item in activeLimit >= builtMissions.Count
            ? builtMissions.AsEnumerable() : builtMissions.OrderByDescending(x => x.IsKillMonster))
        {
            if (Room.MapMissions.Count < activeLimit)
            {
                item.Mission.MissionState = MapMission.Types.State.Accept;
                Room.MapMissions.Add(item.Mission);
            }
            else
            {
                _pendingMissionIds.Enqueue(item.Id);
            }
        }

        // 2. 初始化开局地图怪物（严格按本图当前难度的进度 1 官方事件刷怪，绝不私自刷出小偷）
        if (!AcademyElection || !_academyOpeningPending) SpawnInitialPveMonstersLocked(diffItem);
        PlaceWaveObjects();

        Console.WriteLine($"[PVE] 初始化完成: MapId={Room.MapId}, Progress={Room.GameProgress}/{_pveProgressLimit}(MaxReached={Room.GameMaxProgress}), BossAwakened={_bossAwakened}, 初始怪物={Room.Monsters.Count}只, 初始任务={Room.MapMissions.Count}条(待触发={_pendingMissionIds.Count})");
    }

    private MapMission BuildMapMissionFromConfig(int missionId)
    {
        if (_configs.PVEMission == null || !_configs.PVEMission.InfoDict.TryGetValue(missionId, out var cfg))
        {
            return null;
        }

        var mission = new MapMission
        {
            MissionId = missionId,
            MissionState = MapMission.Types.State.Accept
        };

        if (cfg.MissionTargetConfigs.Count > 0)
        {
            foreach (var kv in cfg.MissionTargetConfigs)
            {
                var pveType = (PVEMissionTargetType)kv.Key;
                var vals = kv.Value?.Values;
                if (vals == null || vals.Count == 0) continue;

                var target = new MapMissionTarget();
                if (HasBossDeadline(missionId) && kv.Key is 2 or 15)
                {
                    target.TargetType = kv.Key == 2 ? MapMissionTarget.Types.Type.BossHpChanged : MapMissionTarget.Types.Type.GameRoundRange;
                    // 学院在有效期内轮次条件为 0，超时才变为未达成。
                    target.TargetNum = AcademyElection && missionId is 321430 or 321530 && kv.Key == 15 ? 0 : 1;
                    target.TargetId.AddRange(vals);
                    mission.Targets.Add(target);
                    continue;
                }
                switch (pveType)
                {
                    case PVEMissionTargetType.KillMonster:
                        target.TargetType = MapMissionTarget.Types.Type.KillMonster;
                        target.TargetNum = Math.Max(1, vals[0]);
                        for (int i = 1; i < vals.Count; i++) target.TargetId.Add(vals[i]);
                        break;
                    case PVEMissionTargetType.AccRoleStar:
                        target.TargetType = MapMissionTarget.Types.Type.RisingStar;
                        target.TargetNum = Math.Max(1, vals[0]);
                        break;
                    case PVEMissionTargetType.BuildBuildingCount:
                        target.TargetType = MapMissionTarget.Types.Type.BuildBuilding;
                        target.TargetNum = Math.Max(1, vals[0]);
                        break;
                    default:
                        target.TargetType = MapMissionTarget.Types.Type.KillMonster;
                        target.TargetNum = Math.Max(1, vals[0]);
                        for (int i = 1; i < vals.Count; i++) target.TargetId.Add(vals[i]);
                        break;
                }
                mission.Targets.Add(target);
            }
        }
        else if (cfg.MissionParam.Count > 0)
        {
            // 旧格式地图（幽魂暗巷/冰原/魔法学院/机械迷城/奇幻梦境等）：
            // MissionTarget 存放的是目标 ID 列表（如怪物 ID [1035]、[1010,1009] 或特殊对象 [1]/[2300]），
            // MissionParam[0] 存放的是目标数量。客户端 MapMissionTargetData.GetTitleByMissionTargetType 会读取 targetIds[0]！
            bool hasMonsterTarget = cfg.MissionTarget.Any(id => _configs.Monster != null && _configs.Monster.InfoDict.ContainsKey(id));
            var target = new MapMissionTarget
            {
                TargetType = missionId == 320650
                    ? MapMissionTarget.Types.Type.RisingStar
                    : (hasMonsterTarget ? MapMissionTarget.Types.Type.KillMonster : MapMissionTarget.Types.Type.CollectSummon),
                TargetNum = Math.Max(1, cfg.MissionParam[0])
            };
            target.TargetId.AddRange(cfg.MissionTarget);
            mission.Targets.Add(target);
        }
        else
        {
            // 跳过配置为空的占位任务（如 350210/350510），避免客户端渲染越界
            return null;
        }

        if (mission.Targets.Count == 0)
        {
            return null;
        }
        return mission;
    }

    /// <summary>
    /// 按官方 Map.bin 当前难度的 MonsterIds 权重表抽取一只基础普通小怪（绝不混入精英怪或后期进度事件怪）。
    /// </summary>
    private int PickWeightedNormalMonsterId(MapGameDifficultyConfigureItem diffItem)
    {
        if (diffItem != null && diffItem.MonsterIds.Count > 0 && _configs.Monster != null)
        {
            var weighted = new List<(int Id, int Weight)>();
            int totalWeight = 0;
            foreach (var kv in diffItem.MonsterIds)
            {
                if (_configs.Monster.InfoDict.TryGetValue(kv.Key, out var mon) && mon.MonsterType == MonsterType.Normal)
                {
                    int w = Math.Max(1, kv.Value);
                    weighted.Add((kv.Key, w));
                    totalWeight += w;
                }
            }
            if (Room.RoomTerms.Any(t => t is 60001 or 60002) && !weighted.Any(x => x.Id == 1056)
                && _configs.Monster.InfoDict.ContainsKey(1056))
            {
                int weight = Math.Max(1, totalWeight / Math.Max(1, weighted.Count));
                weighted.Add((1056, weight));
                totalWeight += weight;
            }
            if (totalWeight > 0)
            {
                int roll = Random.Shared.Next(totalWeight);
                int acc = 0;
                foreach (var item in weighted)
                {
                    acc += item.Weight;
                    if (roll < acc) return item.Id;
                }
                return weighted[0].Id;
            }
        }

        // 兜底：若该图未配基础小怪表，仅从普通小怪中挑选
        var fallback = _configs.Monster?.Infos.FirstOrDefault(m => m.HeroType == CharacterType.Monster && m.MonsterType == MonsterType.Normal && m.Blood > 0);
        return fallback?.Id ?? 1001;
    }

    private List<int> BuildPveMonsterPool(MapGameDifficultyConfigureItem diffItem, bool includeBoss = false)
    {
        var pool = new List<int>();
        if (diffItem != null && _configs.Monster != null)
        {
            foreach (int mid in diffItem.MonsterIds.Keys)
            {
                if (_configs.Monster.InfoDict.TryGetValue(mid, out var mon) && (includeBoss || mon.MonsterType != MonsterType.Boss))
                {
                    pool.Add(mid);
                }
            }
        }
        if (pool.Count == 0 && _configs.Monster != null)
        {
            pool.AddRange(_configs.Monster.Infos
                .Where(m => m.HeroType == CharacterType.Monster && m.MonsterType == MonsterType.Normal && m.Blood > 0)
                .Take(2)
                .Select(m => m.Id));
        }
        return pool.Distinct().ToList();
    }

    private int PickBossMonsterId(MapGameDifficultyConfigureItem diffItem)
    {
        if (_configs.Monster == null) return 1004;
        int fixedTermBoss = GetFixedBossIdForRoomTerms();
        if (fixedTermBoss > 0 && _configs.Monster.InfoDict.ContainsKey(fixedTermBoss)) return fixedTermBoss;

        // 1) 优先从当前难度的 ProgressEvents 中查找 Boss 怪物（如海盗图 32001/32007 的 1004 海盗王嘎呜）
        if (diffItem != null && _configs.MapEvent != null)
        {
            foreach (int peId in diffItem.ProgressEvents)
            {
                foreach (var entry in ReadMonsterWave(peId))
                {
                    if (_configs.Monster.InfoDict.TryGetValue(entry.Id, out var mon) && mon.MonsterType == MonsterType.Boss)
                    {
                        return entry.Id;
                    }
                }
            }
            foreach (int mid in diffItem.PreloadCharacterIds)
            {
                if (_configs.Monster.InfoDict.TryGetValue(mid, out var mon) && mon.MonsterType == MonsterType.Boss)
                {
                    return mid;
                }
            }
        }

        // 2) 查与当前地图普通怪 ID 同区间（如 1074 -> 1071）的 Boss
        var pool = BuildPveMonsterPool(diffItem, includeBoss: true);
        foreach (int mid in pool)
        {
            int band = (mid / 10) * 10;
            var nearBoss = _configs.Monster.Infos.FirstOrDefault(m => m.MonsterType == MonsterType.Boss && m.Id >= band && m.Id < band + 10);
            if (nearBoss != null) return nearBoss.Id;
        }

        // 3) 兜底任意 Boss
        return _configs.Monster.Infos.FirstOrDefault(m => m.MonsterType == MonsterType.Boss && m.Blood > 0)?.Id ?? 1004;
    }

    /// <summary>
    /// 开局第 1 回合（进度 1）严格按本图当前难度的官方 ProgressEvents(Trigger==1) 刷新首波怪物，
    /// 例如海盗图疯狂难度直接刷 4 只海盗鲨鱼，绝不从 MonsterIds 私自刷出小偷（小偷仅由怪物格或事件格触发）。
    /// </summary>
    private void SpawnInitialPveMonstersLocked(MapGameDifficultyConfigureItem diffItem)
    {
        if (diffItem != null && _configs.MapEvent != null)
        {
            foreach (int peId in diffItem.ProgressEvents)
            {
                if (!_configs.MapEvent.InfoDict.TryGetValue(peId, out var me)) continue;
                if (me.Triggerparams.Count == 0 || me.Triggerparams[0] != 1) continue;

                if (_triggeredProgressEvents.Add(peId)) AddProgressWaveLocked(peId);
            }
        }

        // 兜底：若极少数特殊图（如教学图）进度 1 未配置怪物，仅挑选 2 只非小偷(1001)的本图主题小怪
        if (Room.Monsters.Count == 0 && diffItem != null && _configs.Monster != null)
        {
            var themedNormal = diffItem.MonsterIds.Keys
                .Where(id => id != 1001 && _configs.Monster.InfoDict.TryGetValue(id, out var m) && m.MonsterType == MonsterType.Normal)
                .ToList();
            if (themedNormal.Count > 0)
            {
                var nodes = PickFreeMonsterSpawnNodes(2);
                for (int i = 0; i < Math.Min(2, nodes.Count); i++)
                {
                    var monster = CreateMonsterActor(themedNormal[i % themedNormal.Count], nodes[i]);
                    if (monster != null) Room.Monsters.Add(monster);
                }
            }
        }
    }

    /// <summary>
    /// 踩到怪物格（LandType.Monster）时调用：严格按当前难度官方 MonsterIds 权重池随机刷新 1 只怪物（如小偷/主题小怪）。
    /// </summary>
    private async Task TriggerMonsterLandLockedAsync(Player player, MapNodeData node)
    {
        if (!IsPveRoom)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        var diffItem = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
        int monId = PickWeightedNormalMonsterId(diffItem);

        // 若当前脚下格子已有其他存活怪（如刚打完未击杀），不往地图别处额外刷怪，直接结束回合
        bool curHasMonster = Room.Monsters.Any(m => m.Hero != null && m.Hero.Hp > 0 && m.Hero.NodeId == node.Id);
        if (curHasMonster)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }
        int spawnNodeId = node.Id;

        if (_board.GetNode(spawnNodeId) == null)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        var monster = CreateMonsterActor(monId, spawnNodeId);
        if (monster == null)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        if (IsLibrary82016Room) InitLibrary82016MonsterSpawnStateLocked(monster);
        Room.Monsters.Add(monster);
        Console.WriteLine($"[PVE/怪物格] {player.Nick} 踩中怪物格 {node.Id}，刷出 {monster.Nick}(Cfg={monId}, HP={monster.Hero.Hp}, ATK={monster.Hero.Attack}, DEF={monster.Hero.Defense}) @ 格子 {spawnNodeId}");
        await PublishMonsterSpawnLockedAsync(monster);

        if (spawnNodeId == node.Id && player.Hero != null && player.Hero.Hp > 0)
        {
            // 脚下刷怪直接遭遇，标记战后/逃跑后直接结束回合，避免二次踩中怪物格死循环
            _skipLandingAfterBattle = true;
            _currentMoveRemaining = 0;
            var pRef = player;
            var mRef = monster;
            _ = RunDelayedAsync(700, () => TriggerEncounterAsync(pRef, mRef));
        }
        else
        {
            await EndCurrentTurnLockedAsync();
        }
    }

    private List<int> PickFreeMonsterSpawnNodes(int needed) => PickMonsterTiles(needed, false);

    private List<int> PickMonsterTiles(int needed, bool includeBorn)
    {
        if (needed <= 0) return new();
        var occupied = Room.Players.Concat(Room.Monsters)
            .Where(x => x.Hero?.Hp > 0).Select(x => x.Hero.NodeId).ToHashSet();
        // Unspecified wave locations include ordinary tiles. Sample without replacement.
        var available = _board.Nodes.Values
            .Where(n => (includeBorn || n.LandType != (int)LandType.Born) && !occupied.Contains(n.Id))
            .Select(n => n.Id).ToArray();
        Random.Shared.Shuffle(available);
        return available.Take(needed).ToList();
    }

    private Player CreateMonsterActor(int monsterConfigId, int nodeId)
    {
        if (_configs.Monster == null || !_configs.Monster.InfoDict.TryGetValue(monsterConfigId, out var mon))
        {
            return null;
        }

        var node = _board.GetNode(nodeId);
        if (node == null) return null;
        var fronts = node.NeighborLandIds.Where(id => _board.GetNode(id) != null).ToArray();

        var protoMonsterType = mon.MonsterType switch
        {
            MonsterType.Boss => Hero.Types.MonsterType.PveBoss,
            MonsterType.Elite => Hero.Types.MonsterType.PveEliteMonster,
            _ => Hero.Types.MonsterType.PveMonster
        };

        // 严格读取当前难度下标对应的官方怪物血量、固有攻击、固有防御（来自 Monster.AttributeDict）
        var (hp, atk, def) = _configs.GetMonsterStatsForDifficulty(mon.Id, Room?.Difficulty ?? 0);
        if (!IsLibrary82016Room)
        {
            atk += Room.MonsterAtkAdd;
            def += Room.MonsterDefAdd;
        }

        long entityId = NextMonsterEntityId();
        if (entityId == 0) return null;
        string name = _configs.GetMonsterName(mon.Id);

        var hero = new Hero
        {
            PlayerId = entityId,
            HeroId = mon.Id,
            NodeId = node.Id,
            BeBornNodeId = -1,
            // A newly spawned monster has no previous tile, even when it has a facing.
            BackNodeId = -1,
            Round = Room?.Round ?? 1,
            Gold = Math.Max(0, mon.Gold),
            ActionWeight = AcademyElection ? AcademyWeight(mon.Id, mon.MonsterType == MonsterType.Boss) :
                Room.MapId == 82013 ? DragonWeight(mon.Id, mon.MonsterType == MonsterType.Boss) : SpawnActionWeight(mon.Id, mon.MonsterType == MonsterType.Boss),
            Hp = hp,
            MaxHp = hp,
            Attack = atk,
            Defense = def,
            Lv = 0,
            StandingPainting = 0,
            TeamId = 0, // BattleConfig.MonsterTeamId = 0
            UseCardMaxNum = 0,
            CardDistance = 0,
            CanCounter = mon.CanCounter,
            MonsterType = protoMonsterType,
            MonsterIndex = _monsterCounts[mon.Id] = _monsterCounts.GetValueOrDefault(mon.Id) + 1
        };
        if (Room.MapId == 82008) InitFestivalSpirit(hero);
        int[] scripted = (Room.MapId, mon.Id, nodeId) switch
        {
            (82013,2026,27) => new[] { 26 },
            (82013,1027,47) => new[] { 48 },
            (82014,1037,22) => new[] { 23,21 },
            (82015,1043,20) => new[] { 32 },
            (82015,1043,19) => new[] { 31 },
            (82016,1067,29) => new[] { 30 },
            (82016,1068,26) => new[] { 25 },
            (82016,1068,9) => new[] { 10 },
            (82017,1071,4) => new[] { 5 },
            (82017,1073,38) when _triggeredProgressEvents.Contains(32132) && !_inMonsterPhase => new[] { 39 },
            (83001,1061,8) => new[] { 7 },
            (83003,1065,0) => new[] { 1 },
            _ => Array.Empty<int>()
        };
        if (mon.Id == 1053 && _configs.GetMonsterAttributeForDifficulty(mon.Id, Room.Difficulty)?.PvePassiveSkills.Contains(105312)==true)
        {
            var shield = CreateBuff(10531201,0,6,buff_source.Types.source.Skill,105312);
            hero.Buffs[shield.UniqueId] = shield;
        }
        if (mon.Id==1066)
        {
            hero.MaxHp += 2*_mindLost;
            hero.Hp=hero.MaxHp;
            hero.Attack += AnalysisStats(_mindLost);
            hero.Defense += AnalysisStats(_mindLost);
        }
        InitializeMonsterStatuses(hero);
        hero.FrontNodeIds.AddRange(scripted.Where(fronts.Contains));
        if (hero.FrontNodeIds.Count == 0 && fronts.Length > 0)
            hero.FrontNodeIds.Add(fronts[Random.Shared.Next(fronts.Length)]);

        var actor = new Player
        {
            Id = entityId,
            RoomId = Room.Id,
            Nick = name,
            IsBot = true,
            Slot = -1,
            Progress = 100,
            Level = 1,
            Hero = hero
        };
        ApplyMonsterSpawnTermsLocked(actor);
        return actor;
    }

    private async Task SpawnMonstersBatchLockedAsync(List<(int MonsterId, int Count)> spawns, string reasonTag)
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
                var mon = CreateMonsterActor(monId, nodes[i]);
                if (mon != null)
                {
                    if (IsLibrary82016Room) InitLibrary82016MonsterSpawnStateLocked(mon);
                    Room.Monsters.Add(mon);
                    RegisterLateMonster(mon);
                    if (isBoss) _bossSpawned = true;
                    Console.WriteLine($"[PVE/{reasonTag}] 刷新怪物: {mon.Nick}(Cfg={mon.Hero.HeroId}, Type={mon.Hero.MonsterType}, HP={mon.Hero.Hp}, ATK={mon.Hero.Attack}, DEF={mon.Hero.Defense}) @ 格子 {nodes[i]}");
                    await PublishMonsterSpawnLockedAsync(mon);
                }
            }
        }
    }

    /// <summary>
    /// 检查并触发当前进度区间 (prevProgress, newProgress] 内的官方 MapEvent 进度刷怪事件。
    /// </summary>
    private async Task TriggerProgressEventsLockedAsync(int prevProgress, int newProgress)
    {
        if (!IsPveRoom || _configs.MapEvent == null) return;
        var diffItem = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
        if (diffItem == null) return;

        var events = Room.MapEventIds.Count > 0 ? Room.MapEventIds.ToArray() : diffItem.ProgressEvents.ToArray();
        // Resolve crossed steps in order, including waves anchored to another event.
        for (int step = prevProgress + 1; step <= newProgress; step++)
        {
            foreach (int id in events)
            {
                if (_triggeredProgressEvents.Contains(id) || !_configs.MapEvent.InfoDict.TryGetValue(id, out var e)) continue;
                var p = e.Triggerparams;
                bool due = p.Count == 1 && p[0] == step;
                if (p.Count == 2)
                    due = AcademyElection
                        ? Room.DelayProgressMapEvent.TryGetValue(id, out int scheduled) && scheduled == step
                        : _waveStart.TryGetValue(p[0], out int start) && step == start + p[1];
                if (due)
                {
                    await RunWaveEventLockedAsync(id);
                    _waveStart[id] = step;
                }
            }
        }
    }

    /// <summary>
    /// 每回合开始时同步 PVE 进度/任务，并按官方进度刻度推进进度事件（绝不私自每回合乱塞小偷）。
    /// </summary>
    private async Task MaintainPveMonstersOnRoundStartLockedAsync()
    {
        if (!IsPveRoom) return;
        if (await TryMaintainLibrary82016OnRoundStartLockedAsync())
        {
            await FlushRobberyProgressAsync();
            return;
        }

        // 第 1 回合补推一次进度与活跃任务，确保 HUD 立即显示（开局进度 1 已刷好首波主题怪）
        if (Room.Round == 1)
        {
            await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
            {
                Progress = Room.GameProgress,
                MaxProgress = Room.GameMaxProgress
            });
            if (AcademyElection && _academyOpeningPending)
            {
                _academyOpeningPending = false;
                await RunWaveEventLockedAsync(32141);
            }
            else
            {
                // 其他地图首波已在 RunningGameS2C 内。
                foreach (int id in Room.MapEventIds.Where(id => _triggeredProgressEvents.Contains(id)))
                    await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = id });
            }
            foreach (var mm in Room.MapMissions)
            {
                await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm.Clone() });
            }
            await FlushRobberyProgressAsync();
            return;
        }

        // 支持战役/合作地图静态事件 34003（每轮刷 1 只小偷，场上上限 4 只）
        if (Room.MapEventIds.Contains(34003) && LivingMonsters(1001).Count() < 4)
        {
            await SpawnMonstersBatchLockedAsync(new List<(int, int)> { (1001, 1) }, "MapEvent34003");
        }

        // 从第 2 回合起，每回合推进 1 点地图进度（严格由官方 ProgressEvents 控制各波次精英/Boss 登场）
        await AdvancePveProgressLockedAsync(1);
    }

    private async Task ProcessPvpMapEventsOnRoundStartLockedAsync()
    {
        if (Room == null || IsPveRoom || Room.State != Room.Types.State.Running) return;

        // 1. 31003 列车通过：若上一轮已发出轨道预告，本轮初沿轨道造成 -5 伤害并清理预告
        if (_pendingTrainTrackNodes.Count > 0)
        {
            var trackSet = _pendingTrainTrackNodes.ToHashSet();
            _pendingTrainTrackNodes.Clear();
            var fx = new List<HeroAttrEffect>();
            foreach (var p in Room.Players.Where(x => x.Hero?.Hp > 0 && trackSet.Contains(x.Hero.NodeId)))
            {
                DealEventDamageLocked(p, 5, fx);
            }
            foreach (var m in Room.Monsters.Where(x => x.Hero?.Hp > 0 && trackSet.Contains(x.Hero.NodeId)))
            {
                DealEventDamageLocked(m, 5, fx);
            }
            if (fx.Count > 0)
            {
                await PushHeroAttrsLockedAsync(fx[0].PlayerId, CauseOrigin.Types.source.MapEvent, 31003, fx);
            }
            if (await CheckVictoryLockedAsync()) return;
        }

        // 2. 31001 小怪兽登陆：每轮检查场上至多 1 只 1003 嘎呜
        if (Room.MapEventIds.Contains(31001) && !LivingMonsters(1003).Any())
        {
            await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = 31001 });
            await SpawnMonstersBatchLockedAsync(new List<(int, int)> { (1003, 1) }, "Pvp31001");
        }

        // 3. 31002 浣熊出没：每 3 轮刷 1 只 1001 小偷（场上上限 2 只）
        if (Room.MapEventIds.Contains(31002) && Room.Round % 3 == 0 && LivingMonsters(1001).Count() < 2)
        {
            await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = 31002 });
            await SpawnMonstersBatchLockedAsync(new List<(int, int)> { (1001, 1) }, "Pvp31002");
        }

        // 4. 31003 列车通过预告：每 4 轮随机挑选两条轨道之一并广播 MapEventTrainS2C，下轮结算伤害
        if (Room.MapEventIds.Contains(31003) && Room.Round % 4 == 0 &&
            _configs.MapEvent?.InfoDict.TryGetValue(31003, out var trainCfg) == true &&
            !string.IsNullOrWhiteSpace(trainCfg.Params3))
        {
            var tracks = trainCfg.Params3.Split(';', StringSplitOptions.RemoveEmptyEntries);
            if (tracks.Length > 0)
            {
                string chosenTrack = tracks[Random.Shared.Next(tracks.Length)];
                var nodes = chosenTrack.Split('|', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.TryParse(s, out int n) ? n : -1)
                    .Where(n => n >= 0 && _board.GetNode(n) != null)
                    .ToList();
                if (nodes.Count > 0)
                {
                    _pendingTrainTrackNodes.Clear();
                    _pendingTrainTrackNodes.AddRange(nodes);
                    await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = 31003 });
                    var trainMsg = new MapEventTrainS2C();
                    trainMsg.Path.AddRange(nodes);
                    await _sink.SendPushAsync(CmdIds.MapEventTrainS2C, trainMsg);
                    Console.WriteLine($"[PvpEvent/31003] 预告下轮列车通过路径: [{string.Join("->", nodes)}]");
                }
            }
        }
    }

    private async Task UpdateBountyStarChosenLockedAsync()
    {
        // SYS-33: Standard(1)/Ultra(3)/PracticePvp(5) 每 3 轮选出领先玩家挂 10002【辉冠】悬赏
        if (Room == null || IsPveRoom || Room.MapType is not (1 or 3 or 5) || Room.Round < 3 || Room.Round % 3 != 0)
            return;
        var candidates = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();
        if (candidates.Count == 0) return;

        int maxLv = candidates.Max(p => p.Hero.Lv);
        var topByLv = candidates.Where(p => p.Hero.Lv == maxLv).ToList();
        int maxGold = topByLv.Max(p => p.Hero.Gold);
        var leaders = topByLv.Where(p => p.Hero.Gold == maxGold).ToList();
        var chosen = leaders[Random.Shared.Next(leaders.Count)];
        if (chosen.Id == _bountyStarChosenId && HasStatus(chosen, 10002)) return;

        var fx = new List<HeroAttrEffect>();
        if (_bountyStarChosenId != 0 && GetPlayer(_bountyStarChosenId) is Player prev && prev.Hero != null)
        {
            RemoveBuffByIdLocked(prev, 10002, fx);
        }
        _bountyStarChosenId = chosen.Id;
        PutHeroStatus(chosen, 10002, 10002, 1, 0, fx, buff_source.Types.source.Unknown);
        if (fx.Count > 0)
        {
            await PushHeroAttrsLockedAsync(chosen.Id, CauseOrigin.Types.source.Unknown, 10002, fx);
        }
        Console.WriteLine($"[Pvp/Bounty] 第 {Room.Round} 轮【辉冠】星选者锁定为 {chosen.Nick}(Lv={chosen.Hero.Lv}, Gold={chosen.Hero.Gold})");
    }

    private async Task ResolveThunderCloudsOnRoundStartLockedAsync()
    {
        if (Room == null || _thunderCloudNodes.Count == 0) return;
        var fx = new List<HeroAttrEffect>();
        foreach (var p in Room.Players.Where(x => x.Hero?.Hp > 0))
        {
            if (_thunderCloudNodes.Any(c => _board.GetDistance(c, p.Hero.NodeId) <= 2))
            {
                int dmg = Math.Clamp(1 + p.Hero.Gold / 5, 1, 5);
                DealEventDamageLocked(p, dmg, fx);
            }
        }
        if (fx.Count > 0)
        {
            await PushHeroAttrsLockedAsync(fx[0].PlayerId, CauseOrigin.Types.source.Event, 30016, fx);
        }
        _thunderCloudRoundsLeft--;
        if (_thunderCloudRoundsLeft <= 0)
        {
            var oldNodes = _thunderCloudNodes.ToArray();
            _thunderCloudNodes.Clear();
            foreach (int nid in oldNodes)
            {
                if (Room.LandBuffs.TryGetValue(nid, out var arr))
                {
                    foreach (var b in arr.Buffs.Values.Where(x => x.BuffId == 200301).ToList())
                        arr.Buffs.Remove(b.UniqueId);
                    await BroadcastLandBuffNodeLockedAsync(nid);
                }
            }
        }
    }

    private bool HasProgressClock => IsPveRoom && !IsLibrary82016Room &&
        Room.MapId is 82007 or 82008 or 82010 or 82012 or 82013 or 82014 or 82015 or 82017 or 83001 or 83002 or 83003
        && _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty)?.ProgressLimit > 0;

    private async Task AdvancePveProgressLockedAsync(int delta)
    {
        if (!IsPveRoom || delta <= 0 || Room.State == Room.Types.State.Finish) return;
        if (IsLibrary82016Room)
        {
            await AdvanceLibrary82016ProgressLockedAsync(delta, "地图事件");
            return;
        }
        int prev = Room.GameProgress;
        int limit = _pveProgressLimit > 0 ? _pveProgressLimit : 10;
        Room.GameProgress = Math.Min(limit, Room.GameProgress + delta);
        if (Room.GameProgress > Room.GameMaxProgress)
        {
            Room.GameMaxProgress = Room.GameProgress;
        }
        if (Room.GameProgress != prev || prev == 0)
        {
            await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
            {
                Progress = Room.GameProgress,
                MaxProgress = Room.GameMaxProgress
            });
        }

        // 按进度刻度精准触发当前难度配置的官方 ProgressEvents（精英怪、Boss 均按真实进度登场！）
        if (Room.GameProgress > prev)
        {
            await TriggerProgressEventsLockedAsync(prev, Room.GameProgress);
        }

        if (HasProgressClock && Room.GameProgress >= limit)
        {
            if (!_bossDefeated && Room.State == Room.Types.State.Running) await FinishGameLockedAsync(0);
            return;
        }

        // 兜底：若进度条已满且地图进度事件未召唤 Boss，则自动召唤本图 Boss
        if (!_bossSpawned && limit > 0 && Room.GameProgress >= limit && Room.MapId is not (82012 or 82013 or 82015))
        {
            var diffItem = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
            int bossId = PickBossMonsterId(diffItem);
            var spawnNodes = PickFreeMonsterSpawnNodes(1);
            if (spawnNodes.Count > 0)
            {
                var boss = CreateMonsterActor(bossId, spawnNodes[0]);
                if (boss != null)
                {
                    _bossSpawned = true;
                    Room.Monsters.Add(boss);
                    Console.WriteLine($"[PVE] 进度已满，地图 Boss 登场: {boss.Nick}(Cfg={boss.Hero.HeroId}, HP={boss.Hero.Hp}, ATK={boss.Hero.Attack}, DEF={boss.Hero.Defense}) @ 格子 {spawnNodes[0]}");
                    await _sink.SendPushAsync(CmdIds.MonsterRefreshS2C, new MonsterRefreshS2C { Monster = boss });
                }
            }
        }
    }

    /// <summary>
    /// 怪物被击杀后的 PVE 联动：推进地图任务计数、发放任务完成奖励、推进进度条并判定 Boss 击杀胜利。
    /// </summary>
    private async Task OnMonsterKilledInPveLockedAsync(Player killer, Player monster)
    {
        if (!IsPveRoom || monster?.Hero == null) return;
        if (IsLibrary82016Room && monster.Hero.HeroId is 1023 or 1024 && _ruleDeaths.Contains(monster.Id)) return;

        if (Room.MapId is 82012 or 82013 or 82014 or 82015 or 83001 or 83002 or 83003 && !_waveDefeats.Add(monster.Id)) return;
        await OnBranchDefeatAsync(killer, monster);
        int cfgId = monster.Hero.HeroId;
        bool isBoss = monster.Hero.MonsterType == Hero.Types.MonsterType.PveBoss ||
                      monster.Hero.MonsterType == Hero.Types.MonsterType.Boss;
        bool isElite = monster.Hero.MonsterType == Hero.Types.MonsterType.PveEliteMonster;

        Console.WriteLine($"[PVE] 怪物被击杀: {monster.Nick}(Cfg={cfgId}, Boss={isBoss})，击杀者={killer?.Nick}");

        if (Room.MapId == 82015 && !Room.SkipStory && cfgId is 1048 or 1049 or 1053)
            await FreeGardenAllyAsync();
        else if ((isBoss || IsWaterTrial && cfgId is 1014 or 1055) && !IsLibrary82016Room)
        {
            _bossDefeated = true;
        }

        // 0. 角色 PVE 击倒怪物专属被动与突破结算（Z3000 109 / 蓝海晴 114）
        var killPassiveEffects = new List<HeroAttrEffect>();
        await ResolveTermDefeatAsync(killer, monster, killPassiveEffects);
        // Also handle direct skill deaths that skip the battle payout.
        var teapotEffects = cfgId is 1023 or 1024 ? new List<HeroAttrEffect>() : null;
        MonsterDrops(killer, monster, killPassiveEffects, teapotEffects);
        if (teapotEffects?.Count > 0)
            await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, cfgId == 1023 ? 102311 : 102411, teapotEffects);
        FestivalDefeat(killer, monster, killPassiveEffects);
        // 0.1 Z3000(109)：PVE 被动 10912 击倒怪物主动技 CD -2；突破 10901 每击倒 2 只怪物永久攻击力 +1
        if (killer?.Hero != null && !IsMonsterActor(killer) && killer.Hero.HeroId == 109)
        {
            ReduceHeroSkillCdLocked(killer, 2, killPassiveEffects);
            if (HasHeroBreak(killer, 10901))
            {
                int kills = _z3000KillCount.GetValueOrDefault(killer.Id, 0) + 1;
                _z3000KillCount[killer.Id] = kills;
                PutHeroStatus(killer, 1091301, 10913, kills, 0, killPassiveEffects);
                if (kills % 2 == 0)
                {
                    killer.Hero.Attack += 1;
                    killPassiveEffects.Add(new HeroAttrEffect { PlayerId = killer.Id, Atk = new HeroAtkChangeS2C { PlayerId = killer.Id, CurrAtk = killer.Hero.Attack } });
                    Console.WriteLine($"[Break/109] {killer.Nick} 累计击倒 {kills} 只怪物，永久攻击力 +1 -> {killer.Hero.Attack}");
                }
            }
        }
        // 0.2 蓝海晴(114) 突破 11401/11403：携带虚弱印记(1140102/1140101)的怪物被击倒时，蓝海晴 +3 星币，击倒者获 1 张命运的指引(20032)
        bool hasLanMark = monster.Hero.Buffs.Values.Any(b => b.BuffId == 1140102 || b.BuffId == 1140101);
        if (hasLanMark)
        {
            int limit = DealLimit(Room.MapType);
            bool anyBreakLan = false;
            foreach (var p in Room.Players.Where(x => x.Hero != null && x.Hero.HeroId == 114))
            {
                anyBreakLan |= HasHeroBreak(p, 11401) || GetPlayerActiveSkillId(p) == 11403;
                int ori = p.Hero.Gold;
                p.Hero.Gold += 3;
                killPassiveEffects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 3, OriGold = ori, CurrGold = p.Hero.Gold } });
            }
            if (anyBreakLan && killer?.Hero != null && !IsMonsterActor(killer) && killer.Hero.Cards.Count < limit)
            {
                killer.Hero.Cards.Add(CreateCardInfo(20032));
                killPassiveEffects.Add(BuildCardChangeEffect(killer.Id, killer.Hero));
                Console.WriteLine($"[Break/114] 带虚弱印记的 {monster.Nick} 被击倒，蓝海晴 +3 星币，{killer.Nick} 获得命运的指引(20032)");
            }
        }
        if (killPassiveEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(killer?.Id ?? Room.Players[0].Id, CauseOrigin.Types.source.Skill, 0, killPassiveEffects);
        }

        await ResolveInvestigationKillLockedAsync(killer, monster);
        if (await TryHandleLibrary82016MonsterKilledLockedAsync(killer, monster)) return;

        // 1. 推进活跃地图任务
        var newlyCompleted = new List<MapMission>();
        foreach (var mm in Room.MapMissions)
        {
            if (mm.MissionState != MapMission.Types.State.Accept) continue;
            bool changed = false;
            bool deferMission = DeferObjectiveUntilRoundEnd(mm.MissionId);
            foreach (var t in mm.Targets)
            {
                if (t.TargetType == MapMissionTarget.Types.Type.KillMonster && (t.TargetNum > 0 || deferMission))
                {
                    // 目标 ID 匹配（或未指定 ID 任意怪）均推进计数；轮末结案任务允许超额击杀记录负数（SYS-86）
                    if (t.TargetId.Count == 0 || t.TargetId.Contains(cfgId))
                    {
                        t.TargetNum = deferMission ? t.TargetNum - 1 : Math.Max(0, t.TargetNum - 1);
                        changed = true;
                    }
                }
            }
            if (!changed) continue;

            mm.LastProgressPlayerId = killer?.Id ?? 0;
            bool allDone = mm.Targets.All(t => t.TargetNum <= 0);
            bool skipGardenStoryComplete = Room.MapId == 82015 && Room.SkipStory && mm.MissionId == 320880;
            if (allDone && !deferMission && !IsAcademyOpeningMission(mm) && !skipGardenStoryComplete)
            {
                mm.MissionState = MapMission.Types.State.Complete;
                newlyCompleted.Add(mm);
            }
            await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm.Clone() });
        }

        // 任务完成通知已在上方发送，奖励与非击杀任务共用同一条路径。
        foreach (var done in newlyCompleted)
        {
            await CompleteKillMissionAsync(done, notify: false);
        }

        // 注：官方 PVE 顶部进度条按大回合推进（每轮 +1），击杀普通小怪不额外跳转进度条，避免第 2 轮提前刷出后期 Boss。
    }

    private async Task CompleteKillMissionAsync(MapMission done, bool notify)
    {
        await GrantCompletedMissionRewardAsync(done,
            done.LastProgressPlayerId != 0 ? done.LastProgressPlayerId : Room.Players[0].Id, notify);

        // Component objectives do not consume a slot in the ordinary mission queue.
        if (done.MissionId != 321300 && _pendingMissionIds.Count > 0)
        {
            int nextId = _pendingMissionIds.Dequeue();
            var nextMission = BuildMapMissionFromConfig(nextId);
            if (nextMission != null)
            {
                nextMission.MissionState = MapMission.Types.State.Accept;
                Room.MapMissions.Add(nextMission);
                await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = nextMission });
            }
        }
    }

    // ==================== PVE 怪物行动回合 ====================

    private async Task EndMonsterPhaseLockedAsync()
    {
        _inMonsterPhase = false;
        if (await TryRunLibrary82016RoundEndBeforeNextRoundLockedAsync()) return;
        await BeginNextRoundLockedAsync();
    }

    private async Task StartMonsterPhaseLockedAsync()
    {
        _monsterTurnQueue.Clear();
        _contactFights.Clear();
        _contactRemainder = null;
        if (_timeWatchFreezeMonstersThisRound)
        {
            _timeWatchFreezeMonstersThisRound = false;
            Console.WriteLine("[Relic/50074] 时间怀表生效，本轮所有怪物冻结跳过行动！");
            await EndMonsterPhaseLockedAsync();
            return;
        }
        if (await TryProcessTerm60111BeforeMonsterTurnLockedAsync())
        {
            await EndMonsterPhaseLockedAsync();
            return;
        }

        var aliveMonsters = IsLibrary82016Room
            ? GetLibrary82016MonsterTurnOrderLocked()
            : Room.Monsters
                .Where(EligibleForMonsterPhase)
                .OrderBy(PveOrderKey)
                .ToList();

        if (aliveMonsters.Count == 0)
        {
            await EndMonsterPhaseLockedAsync();
            return;
        }

        _inMonsterPhase = true;
        foreach (var m in aliveMonsters)
        {
            _monsterTurnQueue.Enqueue(m.Id);
        }
        _ = RunDelayedAsync(600, ExecuteNextMonsterTurnAsync);
    }

    private async Task ExecuteNextMonsterTurnAsync()
    {
        Player monster;
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;

            // Finish contacts before expiring the monster's turn or starting another action.
            if (_contactFights.Count != 0 && await ContinueContactFightsLockedAsync()) return;
            if (await ResumeContactWalkAsync()) return;
            List<Player> alivePlayers;
            while (true)
            {
                monster = null;
                if (!_resumeMonsterMove) await FinishMonsterStatusesLockedAsync();
                if (await CheckVictoryLockedAsync() || await TryMonsterChallengeAsync()) return;
                if (_resumeMonsterMove)
                {
                    monster=GetActor(_actingMonsterId);
                    if (monster?.Hero?.Hp is not > 0) { monster=null; _resumeMonsterMove=false; }
                }
                while (monster==null && _monsterTurnQueue.Count > 0)
                {
                    long mid = _monsterTurnQueue.Dequeue();
                    var candidate = Room.Monsters.FirstOrDefault(m => m.Id == mid && m.Hero != null && m.Hero.Hp > 0);
                    if (candidate != null)
                    {
                        monster = candidate;
                        break;
                    }
                }

                if (monster == null)
                {
                    await EndMonsterPhaseLockedAsync();
                    return;
                }

                _actingMonsterId = monster.Id;
                if (!_resumeMonsterMove)
                {
                    if (IsDormantBoss(monster))
                    {
                        await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C,
                            new ActionStartNotifyS2C { PlayerId = monster.Id });
                        _actingMonsterId = 0;
                        continue;
                    }
                    if (Room.MapId == 82014 && monster.Hero.HeroId == 1033)
                        await ReviveCreationAsync(monster);
                    if (AcademyElection)
                    {
                        await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C,
                            new ActionStartNotifyS2C { PlayerId = monster.Id });
                        // 宝藏桶有行动通知，但不进行施法、掷骰和接战。
                        if (monster.Hero.HeroId == 1059) { _actingMonsterId = 0; continue; }
                    }
                    await StartMapMonsterAsync(monster);
                    if (monster.Hero.Hp > 0 && monster.Hero.HeroId == 1061) await RefereeSkillsAsync(monster);
                    if (monster.Hero.Hp>0) await TryCastMonsterActiveSkillLockedAsync(monster);
                    if (await TryMonsterChallengeAsync()) { _resumeMonsterMove=true; return; }
                }
                _resumeMonsterMove=false;
                if (await CheckVictoryLockedAsync())
                {
                    _inMonsterPhase = false;
                    return;
                }

                alivePlayers = MonsterTargets(monster);
                if (alivePlayers.Count > 0 || CanBranchAllyInitiateAttack(monster) || !Room.Players.Any(p => p.Hero?.Hp > 0)) break;
                // Everybody is hidden or temporarily untargetable.
                _ = RunDelayedAsync(450, ExecuteNextMonsterTurnAsync);
                return;
            }

            // 大嗓门倒下后，练家子当轮尚未结算的行动即可移动，不额外入队。
            if (monster.Hero.Hp <= 0 || (monster.Hero.HeroId == 1032 && !_partnerLost.Contains(monster.Id)))
            {
                _ = RunDelayedAsync(450, ExecuteNextMonsterTurnAsync);
                return;
            }
            if (await TryExecuteLibrary82016MonsterMoveLockedAsync(monster, alivePlayers)) return;

            // 怪物使用十面移动骰，技能移速修正在骰点之后计算；指挥平台(1014)原始骰点保留随机 Vals，最终 MovePoint 固定 3 格（SYS-83）。
            bool fixedPlatformMove = IsWaterTrial && monster.Hero.HeroId == 1014;
            int baseSteps = Random.Shared.Next(1, 11);
            await ConsumeAbyssSlowAsync(monster);
            int moveMod = _turnMoveBonus.Remove(monster.Id, out int modVal) ? modVal : 0;
            moveMod += MonsterSpeed(monster);
            if (HasMonsterPassive(monster,100112) && !alivePlayers.Any(p=>Distance(monster,p)<=6)) moveMod+=3;
            int steps = (monster.Hero.HeroId == 1008 || fixedPlatformMove)
                ? 3
                : Math.Max(0, baseSteps + moveMod - RoarPenalty(monster));
            if (HasMonsterPassive(monster,104011)) steps=4;
            if (HasMonsterPassive(monster,106111)) steps = _joinedBattle.Contains(monster.Id) ? 6 + MonsterSpeed(monster) : 2;

            // 大嗓门每轮仍施法并投骰。搭档倒下只解锁反击，不解锁移动。
            if (monster.Hero.HeroId == 1031) steps = 0;
            var path = new List<int>();
            Player collidedPlayer = null;
            var mh = monster.Hero;
            mh.MovePoint = steps;
            // 新掷骰首步允许安全官折返，保留初登场朝向与同一次移动遭遇后的来路。
            if (AcademyElection && mh.HeroId == 1018 && steps > 0 && mh.BackNodeId >= 0)
            {
                mh.BackNodeId = -1;
                mh.FrontNodeIds.Clear();
            }

            // 友方、偷窃和路过伤害单位能移动，但不主动接战；82013 友方 2027 苍鲤允许主动攻击敌方怪物。
            bool branchAllyAttack = CanBranchAllyInitiateAttack(monster);
            bool skipActiveFight = !branchAllyAttack && (mh.HeroId is 1070 or 1040 or 1001 or 1010 or 1016 or 1033 or 1042 or 1054 || SkipBranchEncounter(monster)
                || HasMonsterPassive(monster,106111) && !_joinedBattle.Contains(monster.Id));
            List<Player> fightTargets = branchAllyAttack
                ? Room.Monsters.Where(x => x.Id != monster.Id && x.Hero?.Hp > 0 && !SkipBranchEncounter(x) && !x.Hero.NotSelect).ToList()
                : alivePlayers;
            for (int s = 0; s < steps; s++)
            {
                if (!await WalkMonsterStepAsync(monster, alivePlayers, path)) break;
                if (mh.HeroId is 1001 or 1040)
                    await MonsterPassingAsync(monster,alivePlayers);
                if (!skipActiveFight)
                {
                    var hit = fightTargets.FirstOrDefault(p => p.Hero.NodeId == mh.NodeId && !IsFloating(p));
                    if (hit != null)
                    {
                        collidedPlayer = hit;
                        break;
                    }
                }
            }

            if (!AcademyElection)
                await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C,
                    new ActionStartNotifyS2C { PlayerId = monster.Id });
            var dicePush = new ThrowDiceS2C
            {
                PlayerId = monster.Id,
                MovePoint = steps
            };
            dicePush.Vals.Add(baseSteps);
            await _sink.SendPushAsync(CmdIds.ThrowDiceS2C, dicePush);

            await PushMonsterPathAsync(monster, path);
            OnTerm60006MoveFinishedLocked(monster, steps, null);
            await ResolveMonsterCloudStopAsync(monster);
            await FinishSlimeSlowAsync(monster);

            if (mh.HeroId == 1008 && collidedPlayer != null)
            {
                await BurstCrimsonSpiritAsync(monster);
                _ = RunDelayedAsync(600, ExecuteNextMonsterTurnAsync);
                return;
            }
            if (await ResolveShadowStopLockedAsync(monster)) return;
            int waitMs = Math.Max(600, path.Count * 360 + 350);
            if (collidedPlayer != null) QueueContactFights(monster, fightTargets, steps - path.Count);
            _ = RunDelayedAsync(waitMs, ExecuteNextMonsterTurnAsync);
        }
        finally { _gate.Release(); }
    }

    private async Task BeginNextRoundLockedAsync()
    {
        // The palace unlocks its vote by settling the elite objective. Garden
        // story votes retain their original priority over unrelated rewards.
        if (_missionChoices.Count != 0 || _pending?.CmdId == CmdIds.VoteC2S) return;
        if (Room.MapId != 82013 && await OfferBranchVoteAsync()) return;
        if (await OfferRoundMissionRewardsLockedAsync()) return;
        if (Room.MapId == 82013 && await OfferBranchVoteAsync()) return;
        if (await OfferDragonRewardAsync()) return;
        if (await TryOfferTerm60113RewardAsync()) return;
        if (AcademyElection && Room.Round == 2 && !_term60252Rewarded && Room.RoomTerms.Contains(60252))
        {
            _term60252Rewarded = true;
            if (await BeginMissionChoicesAsync(60252, 1)) return;
        }
        await ResolveTerm60001RoundEndLockedAsync(new List<HeroAttrEffect>());
        if (Room.MapId == 82017) await EndForestGuardAsync();
        await TickRoundEventsLockedAsync();
        if (Room.State != Room.Types.State.Running) return;
        await TickDragonPalaceCrabLockedAsync();
        if (Room.State != Room.Types.State.Running) return;
        if (Room.Round >= 50)
        {
            if (IsPveRoom)
            {
                // 最后一轮击倒首领仍可获胜，未完成目标才判负。
                if (!await CheckVictoryLockedAsync()) await FinishGameLockedAsync(0);
            }
            else await FinishGameByScoreLockedAsync();
            return;
        }
        if (AcademyElection && _academyWinner == 0 && Room.Round + 1 >= _configs.PVEMission.S4ConfigDict[1].Params[0])
            await FinishAcademyElectionAsync();
        await TransferRelayAtRoundEndAsync();
        Room.Round++;
        _ = RunDelayedAsync(800, StartRoundAsync);
    }

    // ==================== 全角色主动技能释放与冷却系统 ====================

    private PveHeroStrengthen BuildHeroPveStrengthen(HeroBar bar)
    {
        if (!IsPveRoom) return new PveHeroStrengthen();
        int maxLv = _configs.GetMaxPveHeroLevel();
        var s = new PveHeroStrengthen
        {
            Level = bar != null && bar.PveLevel > 0 ? bar.PveLevel : maxLv,
            Exp = 0
        };
        if (bar != null && bar.PveTalentId > 0)
        {
            s.Talent.Add(bar.PveTalentId);
        }
        return s;
    }

    private int GetPlayerActiveSkillId(Player player)
    {
        if (player?.Hero == null) return 0;
        int talentId = player.Hero.PveHeroStrengthen?.Talent.FirstOrDefault() ?? 0;
        return _configs.GetHeroActiveSkillId(player.Hero.HeroId, IsPveRoom, talentId);
    }

    private bool CanUseActiveSkill(Player player)
    {
        if (player?.Hero == null || player.Hero.Hp <= 0) return false;
        int skillId = GetPlayerActiveSkillId(player);
        if (skillId <= 0) return false;
        if (IsPveRoom && player.Hero.HeroId == 304 &&
            !Room.Players.Any(x => x != player && x.Hero?.Hp > 0 && x.Hero.TeamId == player.Hero.TeamId)) return false;
        if (player.Hero.HeroId == 111 &&
            !_landTraps.Keys.Any(node => HasShadow(player, node))) return false;
        return player.Hero.SkillCds.GetValueOrDefault(skillId, 0) <= 0;
    }

    /// <summary>
    /// 结算玩家主动技能：设置 CD、通知客户端播大招演出，并执行对应角色的主动技能效果。
    /// 返回 true 表示技能已接管后续交互（如帕露南远程打开商店），无需立刻推送下一动作。
    /// </summary>
    private async Task<bool> ResolveActiveSkillLockedAsync(Player caster, UseEffectCardC2S req, long upSn)
    {
        var hero = caster.Hero;
        // 自动选敌也要在扣冷却之前完成，避免无目标空放或命中后换目标。
        if (hero.HeroId == HeroIdHiro)
        {
            var selected = ResolveHero307SkillTargetLocked(caster, req);
            if (selected == null) return false;
            if (req.TargetIds.Count == 0) req.TargetIds.Add(selected.Id);
        }
        int skillId = req.SkillId > 0 ? req.SkillId : GetPlayerActiveSkillId(caster);
        var skCfg = _configs.Skill?.InfoDict.GetValueOrDefault(skillId);
        int cd = Math.Max(1, (skCfg?.Round ?? 3)
            - (HasRelic(caster, 50025) ? 1 : 0)
            + _configs.GetCoolDownFix(Room.MapType)
            + GetAsymmetricalGuardCdFixLocked(caster)
            + GetLuckyStarCdFixLocked(caster)
            + GetTermCoolDownFixLocked());

        // 写入冷却并回包 UseEffectCardS2C（客户端 OnUseEffectCardS2C 看到 UseSkill=true 会更新 CD 并播大招立绘！）
        hero.SkillCds[skillId] = cd;
        hero.UseSkillNum++;

        var s2c = new UseEffectCardS2C
        {
            PlayerId = caster.Id,
            CardId = 0,
            UseSkill = true,
            SkillId = skillId
        };
        s2c.TargetIds.AddRange(req.TargetIds);
        s2c.TargetNodeIds.AddRange(req.TargetNodeIds);
        foreach (var kv in hero.SkillCds)
        {
            s2c.SkillCds[kv.Key] = kv.Value;
        }
        await _sink.SendAckAsync(CmdIds.UseEffectCardS2C, upSn, s2c);

        string skillName = _configs.GetSkillName(skillId);
        string skillDesc = _configs.GetSkillDesc(skillId);
        Console.WriteLine($"[Skill] {caster.Nick}(Hero={hero.HeroId}) 释放主动技能 {skillId}({skillName}), CD={cd}, Targets=[{string.Join(",", req.TargetIds)}], Nodes=[{string.Join(",", req.TargetNodeIds)}], Dice={req.DicePoint}");

        var effects = new List<HeroAttrEffect>();
        var killedMonsters = new List<Player>();
        var priorHands = RememberHands(caster);
        int heroFamily = hero.HeroId;
        bool openedRemoteShop = false;
        bool triggeredRemoteFight = false;
        bool remoteFightAllowCounter = true;
        bool pendingHero308Discover = false;
        Player remoteFightTarget = null;
        int handLimit = DealLimit(Room.MapType);

        // 挂载或叠加 Buff（统一确保 Progress >= 1，使客户端 BuffContainer 正常显示图标和层数）
        void AddOrStackBuff(Player target, int buffId, int keepRound = 2, int addStacks = 1, int maxStacks = 99)
        {
            if (buffId <= 0 || target?.Hero == null) return;
            var existing = target.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
            if (existing != null)
            {
                if (addStacks > 0)
                {
                    existing.Progress = Math.Min(maxStacks, Math.Max(0, existing.Progress) + addStacks);
                }
                existing.KeepRound = Math.Max(existing.KeepRound, keepRound);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = target.Id,
                    Buff = new HeroBuffChangeS2C
                    {
                        PlayerId = target.Id,
                        Buff = existing,
                        Op = HeroBuffChangeS2C.Types.Oper.Update
                    }
                });
            }
            else
            {
                var buff = CreateBuff(
                    buffId,
                    keepRound,
                    addStacks > 0 ? Math.Clamp(addStacks, 1, maxStacks) : 0,
                    buff_source.Types.source.Skill,
                    skillId);
                target.Hero.Buffs[buff.UniqueId] = buff;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = target.Id,
                    Buff = new HeroBuffChangeS2C
                    {
                        PlayerId = target.Id,
                        Buff = buff,
                        Op = HeroBuffChangeS2C.Types.Oper.Insert
                    }
                });
            }
        }

        void ApplySkillBuffs(Player target, int keepRound = 2, int stacks = 1)
        {
            if (skCfg == null || skCfg.BuffId.Count == 0 || target?.Hero == null) return;
            foreach (int bid in skCfg.BuffId)
            {
                AddOrStackBuff(target, bid, keepRound, stacks);
            }
        }

        void ChangeCureNum(Player target, int delta)
        {
            if (target?.Hero == null || delta == 0) return;
            int ori = target.Hero.CureNum;
            target.Hero.CureNum = Math.Max(0, ori + delta);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                CureNum = new HeroCureNumChangeS2C
                {
                    PlayerId = target.Id,
                    ChangeNum = target.Hero.CureNum - ori,
                    OriNum = ori,
                    CurrNum = target.Hero.CureNum
                }
            });
        }

        void ChangeCounterNum(Player target, int delta)
        {
            if (target?.Hero == null || delta == 0) return;
            int ori = target.Hero.CounterNum;
            target.Hero.CounterNum = Math.Max(0, ori + delta);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                CounterNum = new HeroCounterNumChangeS2C
                {
                    PlayerId = target.Id,
                    ChangeNum = target.Hero.CounterNum - ori,
                    OriNum = ori,
                    CurrNum = target.Hero.CounterNum
                }
            });
        }

        void DealDamageToActor(Player victim, int dmg)
        {
            if (victim?.Hero == null || victim.Hero.Hp <= 0 || dmg <= 0) return;
            dmg += GetNewRelicAllDamageBonusLocked(caster, victim, recordUsage: true);
            dmg += GetHero308CourageDamageBonusLocked(caster);
            dmg = ApplyDirectDamageModsLocked(victim, dmg, effects);
            if (dmg <= 0) return;
            int ori = victim.Hero.Hp;
            int committedDamage = CommitMonsterDamage(victim, dmg, effects);
            victim.Hero.Hp = Math.Max(0, ori - committedDamage);
            int realDmg = ori - victim.Hero.Hp;
            _playerDamage[caster.Id] = _playerDamage.GetValueOrDefault(caster.Id) + realDmg;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = victim.Id,
                    ChangeHp = IsPveRoom ? -committedDamage : -realDmg,
                    OriHp = ori,
                    CurrHp = victim.Hero.Hp,
                    RealChangeHp = -realDmg,
                    RealHp = victim.Hero.Hp,
                    MaxHp = victim.Hero.MaxHp,
                    Killer = victim.Hero.Hp == 0 ? caster.Id : 0
                }
            });
            ApplyErosion(caster, victim, effects);
            if (victim.Hero.Hp == 0)
            {
                HandleHeroKilledLocked(caster, victim, effects);
                if (IsMonsterActor(victim)) killedMonsters.Add(victim);
            }
            else if (realDmg > 0)
            {
                TryTriggerDamagedPassiveLocked(victim, effects);
            }
        }

        void HealActor(Player target, int amount)
        {
            if (target?.Hero?.Hp is not > 0 || amount <= 0) return;
            HealWithOverflowLocked(target, amount, effects);
            SyncPaparaLowHpPassiveLocked(target, effects);
        }

        void GiveGold(Player target, int amount)
        {
            if (target?.Hero == null || amount == 0) return;
            int ori = target.Hero.Gold;
            target.Hero.Gold = Math.Max(0, ori + amount);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Gold = new HeroGoldChangeS2C { PlayerId = target.Id, ChangeGold = target.Hero.Gold - ori, OriGold = ori, CurrGold = target.Hero.Gold }
            });
        }

        void ChangeAtkDef(Player target, int deltaAtk, int deltaDef)
        {
            if (target?.Hero == null) return;
            if (deltaAtk != 0)
            {
                int oriAtk = target.Hero.Attack;
                int nextAtk = Math.Max(0, oriAtk + deltaAtk);
                int actualAtk = nextAtk - oriAtk;
                target.Hero.Attack = nextAtk;
                if (actualAtk != 0)
                {
                    _turnTempAtk[target.Id] = _turnTempAtk.GetValueOrDefault(target.Id) + actualAtk;
                    effects.Add(new HeroAttrEffect { PlayerId = target.Id, Atk = new HeroAtkChangeS2C { PlayerId = target.Id, CurrAtk = target.Hero.Attack } });
                }
            }
            if (deltaDef != 0)
            {
                int oriDef = target.Hero.Defense;
                int nextDef = Math.Max(0, oriDef + deltaDef);
                int actualDef = nextDef - oriDef;
                target.Hero.Defense = nextDef;
                if (actualDef != 0)
                {
                    _turnTempDef[target.Id] = _turnTempDef.GetValueOrDefault(target.Id) + actualDef;
                    effects.Add(new HeroAttrEffect { PlayerId = target.Id, Def = new HeroDefChangeS2C { PlayerId = target.Id, CurrDef = target.Hero.Defense } });
                }
            }
        }

        void ChangeMoveBonus(Player target, int delta)
        {
            if (target?.Hero == null || delta == 0) return;
            int next = _turnMoveBonus.GetValueOrDefault(target.Id) + delta;
            _turnMoveBonus[target.Id] = next;
            AppendAddMoveSyncEffectLocked(target, effects);
        }

        void GiveSpecificCard(Player target, int cardId)
        {
            if (target?.Hero == null || target.Hero.Cards.Count >= handLimit) return;
            target.Hero.Cards.Add(CreateCardInfo(cardId));
            effects.Add(BuildCardChangeEffect(target.Id, target.Hero));
        }

        void DrawPublicCards(Player target, int count, CardType? filter = null)
        {
            if (target?.Hero == null || count <= 0) return;
            int roomLeft = Math.Max(0, handLimit - target.Hero.Cards.Count);
            int actual = Math.Min(count, roomLeft);
            if (actual <= 0) return;
            DrawCardsIntoHero(target.Hero, actual, filter);
            effects.Add(BuildCardChangeEffect(target.Id, target.Hero));
        }

        List<Player> GetNearbyEnemies(int maxDist) => SkillEnemies(caster)
            .Where(x => _board.GetDistance(hero.NodeId, x.Hero.NodeId) <= maxDist).ToList();

        List<Player> GetNearbyAllies(int maxDist, bool includeSelf = true)
        {
            return Room.Players
                .Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId && (includeSelf || p.Id != caster.Id) &&
                            _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= maxDist)
                .ToList();
        }

        var selectedTargets = req.TargetIds.Select(GetActor).Where(x => x != null && x.Hero != null).ToList();
        List<HeroAttrEffect> dragonCangliCounterEffects = null;
        long dragonCangliBuffUid = 0;

        // 角色主动技能
        switch (heroFamily)
        {
            case 101: // 帕露南：网络购物（远程打开商店；被动进店 +1 星币在主技能推送后、开店前以 HeroBuff 来源独立推送，见 CORE-52）
                openedRemoteShop = true;
                break;

            case 102: // 10201 停留后触发，10202 在技能及筹码结算后立即选择。星币由事件被动发放。
                if (skillId == 10201) _turnExtraEvent.Add(caster.Id);
                break;

            case 103: // 阿兰娜：铁处女（持续 1 轮免疫陷阱/不可被挑战；PVE 突破 10302 全伤害免疫且不被反击；未触发被动时立即触发鼓起勇气 ATK+3）
                if (skCfg != null && skCfg.BuffId.Count > 0)
                {
                    ApplySkillBuffs(caster, keepRound: 1, stacks: 0);
                }
                else
                {
                    int ironBuffId = (skillId == 10302 || HasHeroBreak(caster, 10301)) ? 1030201 : 1030101;
                    AddOrStackBuff(caster, ironBuffId, keepRound: 1, addStacks: 0);
                }
                if (skillId == 10302) _ironGuard.Add(caster.Id);
                SetAlanaCourageLocked(caster, true, effects);
                break;

            case 104: // 小町：忍术连击（本回合出牌数 +1，全局封顶 9）
                hero.UseCardMaxNum = Math.Min(MaxUseCardNumCap, hero.UseCardMaxNum + 1);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = caster.Id,
                    UseCardNum = new HeroUseCardNumChangeS2C
                    {
                        PlayerId = caster.Id,
                        UseCardNum = Math.Max(0, hero.UseCardMaxNum - _turnCardUsedCount.GetValueOrDefault(caster.Id)),
                        UseCardMaxNum = hero.UseCardMaxNum
                    }
                });
                break;

            case 105:
                SetPadmanRoll(caster, true, effects);
                ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                break;

            case 106: // 帕帕拉：嘬你一口（未突破血量>50%自损3血；PVE突破 10602 不再自损；挂本轮50%战斗吸血 Buff）
                if (skillId != 10602 && hero.Hp * 2 > hero.MaxHp)
                    DealEventDamageLocked(caster, 3, effects);
                if (hero.Hp <= 0) break;
                _paparaLifestealThisRound.Add(caster.Id);
                ApplySkillBuffs(caster, keepRound: 1, stacks: 0);
                // PVE 突破 10601：主动技能持续时间内无论生命值为多少都视为一半以下
                SyncPaparaLowHpPassiveLocked(caster, effects);
                break;

            case 107: // 恋：熊孩子特权
                if (IsPveRoom)
                {
                    // PVE：指定一名角色获取 1 张卡牌并获得鼠鼠护盾（下次任意伤害 -99）；突破 10701 额外给目标 +1 层反击；
                    // PVE 被动 10712：对其他半血及以下友方使用时，自身也获得鼠鼠护盾并抽 1 张牌
                    var target = selectedTargets.FirstOrDefault() ?? caster;
                    bool hasBreak107 = HasHeroBreak(caster, 10701) || skillId == 10703;
                    DrawPublicCards(target, 1, null);
                    _turnDamageShield[target.Id] = 99;
                    PutHeroStatus(target, 1071101, skillId, 1, 0, effects);
                    if (hasBreak107) ChangeCounterNum(target, +1);

                    if (target.Id != caster.Id && target.Hero.TeamId == hero.TeamId &&
                        CountsAsHalfHealth(target))
                    {
                        _turnDamageShield[caster.Id] = 99;
                        PutHeroStatus(caster, 1071101, 10712, 1, 0, effects);
                        if (hasBreak107) ChangeCounterNum(caster, +1);
                        DrawPublicCards(caster, 1, null);
                        Console.WriteLine($"[Passive/107] {caster.Nick} 对半血友方 {target.Nick} 施放技能，自身同步获得鼠鼠护盾并抽 1 牌");
                    }
                }
                else
                {
                    // PVP：夺取 8 格内敌方随机 1 张卡牌，若为效果牌则获得鼠鼠护盾
                    var enemy = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(8).FirstOrDefault();
                    if (enemy != null && enemy.Hero.Cards.Count > 0)
                    {
                        var stolen = enemy.Hero.Cards[Random.Shared.Next(enemy.Hero.Cards.Count)];
                        enemy.Hero.Cards.Remove(stolen);
                        effects.Add(BuildCardChangeEffect(enemy.Id, enemy.Hero));
                        hero.Cards.Add(stolen);
                        effects.Add(BuildCardChangeEffect(caster.Id, hero));
                        if (_configs.Card?.InfoDict.TryGetValue(stolen.CardId, out var sc) == true && sc.CardType == CardType.Effect)
                        {
                            _turnDamageShield[caster.Id] = 3;
                            PutHeroStatus(caster, 1071102, 10711, 1, 0, effects);
                        }
                    }
                }
                break;

            case 108: // 米米：商品补货（丢弃全部手牌，每弃1张战斗牌触发被动+1星币，重抽原数量+1张公共牌）
            {
                int oldCount = hero.Cards.Count;
                int battleCardCount = hero.Cards.Count(c =>
                    _configs.Card?.InfoDict.TryGetValue(c.CardId, out var cfg) == true &&
                    (cfg.CardType == CardType.Attack || cfg.CardType == CardType.Defend));
                hero.Cards.Clear();
                int drawCount = Math.Max(1, oldCount + 1);
                DrawCardsAllowOverflowLocked(caster, drawCount);
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
                if (battleCardCount > 0) GiveGold(caster, battleCardCount);
                break;
            }

            case 109: // Z3000：过来吧你（拉取 7 格内敌方/怪物至身前，PVP 1 伤+移速-2；PVE 5 伤）
            {
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(7).FirstOrDefault();
                if (target != null)
                {
                    var (front, _) = _board.GetInitialDirection(_board.GetNode(hero.NodeId));
                    var exits = _board.GetNode(hero.NodeId).NeighborLandIds;
                    if (IsPveRoom && IsMonsterActor(target) && exits.Count >= 3)
                        SyncSkillPlace(target, hero.NodeId, -1, exits, effects);
                    else SyncSkillPlace(target, hero.NodeId, -1, front, effects);
                    DealDamageToActor(target, IsPveRoom ? 5 : 1);
                    if (IsPveRoom && skillId == 10903 && hero.Attack > 6 && target.Hero.Hp > 0)
                    {
                        triggeredRemoteFight = true;
                        remoteFightTarget = target;
                    }
                    if (!IsPveRoom && target.Hero.Hp > 0)
                    {
                        PutHeroStatus(target, 1090101, 10901, 1, 0, effects);
                        AppendAddMoveSyncEffectLocked(target, effects);
                    }
                }
                break;
            }

            case 110: // 潘大猛：PVP 搞事情(20009自爆/20015以牙还牙)；PVE 大吃特吃(20002巧克力蛋糕/20014汉堡)
            {
                int cardId = IsPveRoom
                    ? (Random.Shared.Next(2) == 0 ? 20002 : 20014)
                    : (Random.Shared.Next(2) == 0 ? 20009 : 20015);
                GiveSpecificCard(caster, cardId);
                if (IsPveRoom) ApplyPandaTaunt(caster, GetNearbyEnemies(5), effects);
                break;
            }

            case 111:
            {
                if (IsPveRoom)
                {
                    int node = req.TargetNodeIds.FirstOrDefault();
                    if (!HasShadow(caster, node)) break;
                    var (front, _) = _board.GetInitialDirection(_board.GetNode(node));
                    SyncSkillPlace(caster, node, -1, front, effects);
                    int count = await UpdateShadowsLockedAsync(caster.Id, true);
                    ChangeAtkDef(caster, count, 0);
                    ApplySkillBuffs(caster, keepRound: 1, stacks: count);
                }
                else
                {
                    int count = await UpdateShadowsLockedAsync(caster.Id, true);
                    if (count > 0)
                    {
                        ChangeAtkDef(caster, count, count);
                        ApplySkillBuffs(caster, keepRound: 1, stacks: count);
                    }
                }
                break;
            }

            case 112: // 璐璐（史莱姆）：PVE 治愈粘液（目标+3治愈；突破11203额外使目标4格内所有怪物下次移速-3）；PVP 附着粘液（移速-3）
                if (IsPveRoom)
                {
                    var target = selectedTargets.FirstOrDefault() ?? caster;
                    ChangeCureNum(target, +3);
                    if (skillId == 11203 || HasHeroBreak(caster, 11201))
                    {
                        var nearMonsters = SkillEnemies(caster)
                            .Where(m => _board.GetDistance(target.Hero.NodeId, m.Hero.NodeId) <= 4)
                            .ToList();
                        foreach (var m in nearMonsters)
                        {
                            if (Layers(m, 1120301) == 0) _turnMoveBonus[m.Id] = _turnMoveBonus.GetValueOrDefault(m.Id) - 3;
                            PutHeroStatus(m, 1120301, 11203, 1, 0, effects);
                            SyncMonsterMove(m, _turnMoveBonus[m.Id], effects);
                        }
                        if (nearMonsters.Count > 0)
                        {
                            Console.WriteLine($"[Break/112] {caster.Nick} 治愈粘液使 {target.Nick} 周围 4 格内 {nearMonsters.Count} 只怪物下次移速 -3");
                        }
                    }
                }
                else
                {
                    var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(10).FirstOrDefault();
                    if (target != null)
                    {
                        PutHeroStatus(target, 1120101, 11201, 1, 2, effects);
                        AppendAddMoveSyncEffectLocked(target, effects);
                    }
                }
                break;

            case 113:
                HealActor(caster, 2);
                if (Layers(caster, 1131201) > 0)
                {
                    ChangeAtkDef(caster, IsPveRoom ? 4 : 3, 0);
                    ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                }
                if (IsPveRoom)
                    foreach (var sister in GetNearbyAllies(int.MaxValue, false).Where(x => x.Hero.HeroId == 123))
                        if (sister.Hero.Cards.Count < handLimit) GrantSkillCard(sister, 20027, effects);
                break;

            case 114: // 蓝海晴：宿命回响/虚弱印记（目标受伤害 +1 持续 2 回合；PVE 突破 11403 将手牌 20005 转为 20032 命运的指引）
            {
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(99).FirstOrDefault();
                if (target != null)
                {
                    if (IsPveRoom) _vulnerableTargets[target.Id] = 2;
                    else _vulnerableCaster[target.Id] = caster.Id;
                    if (IsPveRoom) AddOrStackBuff(target, 1140102, keepRound: 2, addStacks: 0);
                    else ApplySkillBuffs(target, keepRound: 2, stacks: 0);
                }
                if (IsPveRoom && (skillId == 11403 || HasHeroBreak(caster, 11401)))
                {
                    bool convertedDice = false;
                    foreach (var c in hero.Cards)
                    {
                        if (c.CardId == 20005)
                        {
                            c.CardId = 20032;
                            convertedDice = true;
                        }
                    }
                    if (convertedDice)
                    {
                        effects.Add(BuildCardChangeEffect(caster.Id, hero));
                        Console.WriteLine($"[Break/114] {caster.Nick} 手牌中的遥控骰子(20005)已转化为命运的指引(20032)");
                    }
                }
                break;
            }

            case 115: // 美咲：樱花裂空斩（4格/突破6格造成2伤；突破且满3层时消耗2层换1张名刀10007，否则叠1层剑气）
            {
                bool hasBreak = HasHeroBreak(caster, 11501);
                int range = hasBreak ? 6 : 4;
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(range).FirstOrDefault();
                if (target != null) DealDamageToActor(target, 2);

                int curQi = _misakiSwordQiStacks.GetValueOrDefault(caster.Id, 0);
                if (hasBreak && curQi >= 3 && hero.Cards.Count < handLimit)
                {
                    // PVE 突破 11503：满 3 层时改为消耗 2 层剑气（剩余 1 层），获得 1 张名刀：嘎呜切 (10007)
                    SetMisakiSwordQiLocked(caster, curQi - 2, effects);
                    var bladeCard = CreateGeneratedCard(10007);
                    bladeCard.BattleCost = Math.Max(0, bladeCard.BattleCost - 1); // 突破被动 11512：名刀减费 1 点
                    hero.Cards.Add(bladeCard);
                    effects.Add(BuildCardChangeEffect(caster.Id, hero));
                    Console.WriteLine($"[Skill/115] {caster.Nick} 满3层剑气消耗2层(剩1层)，获得减费名刀 10007 (Cost={bladeCard.BattleCost})");
                }
                else
                {
                    SetMisakiSwordQiLocked(caster, curQi + 1, effects);
                }
                break;
            }

            case 116: // 娜蒂斯：女王特权（获得 3 张临时公共牌，回合结束时自动丢弃）
            {
                var beforeUids = new HashSet<int>(hero.Cards.Select(c => c.UniqueId));
                DrawCardsAllowOverflowLocked(caster, 3);
                if (!_tempHandCardUids.TryGetValue(caster.Id, out var tempSet))
                {
                    tempSet = new HashSet<int>();
                    _tempHandCardUids[caster.Id] = tempSet;
                }
                foreach (var c in hero.Cards)
                {
                    if (!beforeUids.Contains(c.UniqueId))
                    {
                        c.IsTemp = true;
                        tempSet.Add(c.UniqueId);
                    }
                }
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
                break;
            }

            case 117: // 茉莉：能量过载（防御力 -3，移动速度 +3，持续 1 轮；CORE-13 保留负防欠债避免提前截断）
            {
                int oriDef117 = hero.Defense;
                int rawDef117 = oriDef117 - 3;
                int nextDef117 = Math.Max(0, rawDef117);
                int actualDefDelta117 = nextDef117 - oriDef117;
                int debt117 = rawDef117 < 0 ? -rawDef117 : 0;
                _mollyOverloadDefDebt[caster.Id] = debt117;
                _mollyTurnDefDebtOffset.Remove(caster.Id);
                hero.Defense = nextDef117;
                if (actualDefDelta117 != 0)
                {
                    if (!_timedStatBuffs.TryGetValue(caster.Id, out var statList117))
                    {
                        statList117 = new List<(int, int, int)>();
                        _timedStatBuffs[caster.Id] = statList117;
                    }
                    statList117.Add((0, actualDefDelta117, 1));
                    effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Def = new HeroDefChangeS2C { PlayerId = caster.Id, CurrDef = hero.Defense } });
                }

                // 移动速度 +3，持续 1 轮（含本回合普通掷骰及多次疾行格再投骰子，持续至下回合开始）
                _mollyOverloadActive.Add(caster.Id);
                AppendAddMoveSyncEffectLocked(caster, effects);

                if (IsPveRoom && HasHeroBreak(caster, 11701))
                {
                    _mollyBreakPendingNextMove.Add(caster.Id);
                }
                ApplySkillBuffs(caster, keepRound: 1, stacks: 0);
                break;
            }

            case 118:
            {
                var target = selectedTargets.Single();
                foreach (int uid in req.CardUniqueIds)
                {
                    var selected = hero.Cards.Single(c => c.UniqueId == uid);
                    hero.Cards.Remove(selected);
                    target.Hero.Cards.Add(selected);
                }
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
                effects.Add(BuildCardChangeEffect(target.Id, target.Hero));
                int coins = IsPveRoom ? req.CardUniqueIds.Count : Math.Min(target.Hero.Gold, 3 * req.CardUniqueIds.Count);
                if (!IsPveRoom) GiveGold(target, -coins);
                GiveGold(caster, coins);
                break;
            }

            case 119: // 星魅琉华：无可阻挡（双骰移动 + 丢弃所选战斗牌按星级与卡牌费用增加本回合攻击力 + PVE 自由选方向）
            {
                _lukaDice.Add(caster.Id);
                _turnUnstoppable.Add(caster.Id);
                if (req.CardUniqueIds.Count > 0)
                {
                    CardInfo discarded = null;
                    foreach (int uid in req.CardUniqueIds)
                    {
                        discarded = hero.Cards.FirstOrDefault(c => c.UniqueId == uid);
                        if (discarded != null) break;
                    }
                    if (discarded != null)
                    {
                        hero.Cards.Remove(discarded);
                        effects.Add(BuildCardChangeEffect(caster.Id, hero));
                        int cardCost = GetEffectiveBattleCardCostLocked(caster, discarded);
                        if (cardCost <= 0 && _configs.Card?.InfoDict.TryGetValue(discarded.CardId, out var cCfg) == true)
                        {
                            cardCost = Math.Max(0, cCfg.Cost);
                        }
                        int atkGain = Math.Max(1, hero.Lv + cardCost);
                        ChangeAtkDef(caster, +atkGain, 0);
                        Console.WriteLine($"[Skill/119] {caster.Nick} 丢弃战斗牌 {discarded.CardId}(Uid={discarded.UniqueId}, Cost={cardCost})，本回合攻击力 +{atkGain} -> {hero.Attack}");
                    }
                }
                if (skillId == 11903 || HasHeroBreak(caster, 11901))
                {
                    _lukaForceDir.Add(caster.Id);
                    // 客户端 Skill_11903 会调用 ResetFromLandId(-1)，服务端同步放开掉头限制
                    var curNode = _board.GetNode(hero.NodeId);
                    if (curNode != null)
                    {
                        hero.BackNodeId = -1;
                        hero.FrontNodeIds.Clear();
                        hero.FrontNodeIds.AddRange(curNode.NeighborLandIds);
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = caster.Id,
                            Place = new HeroPlaceChangeS2C { PlayerId = caster.Id, Place = BuildHeroPlace(hero) }
                        });
                    }
                }
                ApplySkillBuffs(caster, keepRound: 1, stacks: 0);
                break;
            }

            case 120: // 南希露：远程侵入（远程开战；PVE 距离 > 2 格不被反击）
            {
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(99).FirstOrDefault();
                if (target != null)
                {
                    triggeredRemoteFight = true;
                    remoteFightTarget = target;
                    if (IsPveRoom && skillId == 12003 && _board.GetDistance(hero.NodeId, target.Hero.NodeId) > 6)
                    {
                        if (Layers(caster, 1201302) == 0)
                        {
                            PutHeroStatus(caster, 1201302, 12013, 1, 1, effects);
                            SetActionStats(caster, 2, 2, effects);
                        }
                        DealCombatCard(caster, effects);
                    }
                    if (IsPveRoom && _board.GetDistance(hero.NodeId, target.Hero.NodeId) > 2)
                    {
                        remoteFightAllowCounter = false;
                    }
                }
                break;
            }

            case 121: // 凛：活体书页（获得 1 张专属卡 20030/20031 + 本回合效果牌射程 +3）
                GrantSkillCard(caster, IsPveRoom ? 20031 : 20030, effects);
                hero.CardDistance += 3;
                _turnCardDistBonus[caster.Id] = _turnCardDistBonus.GetValueOrDefault(caster.Id) + 3;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = caster.Id,
                    CardDistance = new CardDistanceChangeS2C { PlayerId = caster.Id, CurrDistance = hero.CardDistance }
                });
                ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                break;

            case 122: // 梅加斯：轨道轰炸（突破 12203 先传送到 3 格内目标格；弃全部手牌每 2 张轰炸敌方；突破弃>=6牌给轨道炮 21001 否则给 1 随机牌）
            {
                bool hasBreak122 = IsPveRoom && (skillId == 12203 || HasHeroBreak(caster, 12201));
                if (hasBreak122 && req.TargetNodeIds.Count > 0)
                {
                    int destId = req.TargetNodeIds[0];
                    var destNode = _board.GetNode(destId);
                    if (destNode != null && _board.GetDistance(hero.NodeId, destId) <= 3)
                    {
                        hero.NodeId = destId;
                        hero.BackNodeId = -1;
                        hero.FrontNodeIds.Clear();
                        hero.FrontNodeIds.AddRange(destNode.NeighborLandIds);
                        effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Place = new HeroPlaceChangeS2C { PlayerId = caster.Id, Place = BuildHeroPlace(hero) } });
                    }
                }
                int totalCards = hero.Cards.Count;
                int totalCost = hero.Cards.Sum(c => c.BattleCost);
                int blasts = totalCards / 2;
                int perDmg = IsPveRoom ? 3 + (totalCost / 3) : 2;
                if (totalCards > 0)
                {
                    hero.Cards.Clear();
                    effects.Add(BuildCardChangeEffect(caster.Id, hero));
                }
                var enemies = IsPveRoom ? GetNearbyEnemies(6) : SkillEnemies(caster).ToList();
                for (int i = 0; i < blasts && enemies.Count > 0; i++)
                {
                    var alive = enemies.Where(e => e.Hero.Hp > 0).ToList();
                    if (alive.Count == 0) break;
                    var hit = alive[Random.Shared.Next(alive.Count)];
                    DealDamageToActor(hit, perDmg + (IsPveRoom && Layers(hit, 1221202) > 0 ? 1 : 0));
                }
                if (hasBreak122)
                {
                    if (totalCards >= 6) GiveSpecificCard(caster, 21001);
                    else DrawPublicCards(caster, 1, null);
                }
                break;
            }

            case 123: // 姬梦朝：白泽赐福（获得 1 张符卡-福 20027，手牌符卡-祸转为福 + 挂赐福 Buff）
            {
                foreach (var c in hero.Cards)
                {
                    if (c.CardId == 20028 || c.CardId == 20029)
                    {
                        c.CardId = 20027;
                    }
                }
                hero.Cards.Add(CreateCardInfo(20027));
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
                var target = IsPveRoom ? (selectedTargets.FirstOrDefault() ?? caster) : caster;
                ApplySkillBuffs(target, keepRound: 1, stacks: 1);
                break;
            }

            case 124: // 照：降神（指定目标挂降神 Buff，自身增加目标 50%~100% 攻防）
            {
                var target = selectedTargets.FirstOrDefault() ?? Room.Players.FirstOrDefault(p => p.Id != caster.Id && p.Hero.Hp > 0) ?? caster;
                ClearDescentLocked(caster, effects);
                _descentTargets[caster.Id] = target.Id;
                AddOrStackBuff(caster, IsPveRoom ? 1240201 : 1240101, keepRound: 1, addStacks: 0);
                int addAtk = IsPveRoom ? (target.Hero.Attack + 1) / 2 : target.Hero.Attack;
                int addDef = IsPveRoom ? (target.Hero.Defense + 1) / 2 : target.Hero.Defense;
                SetActionStats(caster, addAtk, addDef, effects);
                if (!IsPveRoom)
                {
                    int take = Math.Min(target.Hero.Gold, Layers(caster, 1241101));
                    if (take > 0)
                    {
                        GiveGold(target, -take);
                        GiveGold(caster, take);
                    }
                }
                AddOrStackBuff(target, IsPveRoom ? 1240202 : 1240102, keepRound: 1, addStacks: IsPveRoom ? 0 : 1);
                break;
            }

            case 125: // 摩西
            {
                if (IsPveRoom)
                {
                    var monster = selectedTargets.FirstOrDefault(p => IsMonsterActor(p) && p.Hero.Hp > 0)
                        ?? GetNearbyEnemies(99).FirstOrDefault(p => IsMonsterActor(p) && p.Hero.Hp > 0);
                    if (monster != null) AddOrStackBuff(monster, 1250201, keepRound: 0, addStacks: 0);
                }
                else
                {
                    var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(99).FirstOrDefault();
                    if (target != null) PutHeroStatus(target, 1250101, 12501, 1, 0, effects);
                }
                break;
            }

            case 126: // 真梦梓：PVP 丢弃 4 格敌方 1 牌(<4牌再造2伤)；PVE 自身仅得 1 张撕咬(10012)/龙吼(10013)，5格内(觉醒后全图)其他友方摸 1~2 张公共牌
                if (IsPveRoom)
                {
                    bool transformed = HasStatus(caster, 1261204);
                    GiveSpecificCard(caster, transformed ? 10013 : 10012);
                    var passive12613 = caster.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1261301);
                    foreach (var ally in GetNearbyAllies(transformed ? int.MaxValue : 5, includeSelf: false))
                    {
                        int beforeDraw = ally.Hero.Cards.Count;
                        int draw = beforeDraw < 4 ? 2 : 1;
                        DrawPublicCards(ally, draw, null);
                        // 真梦梓被动 12613「小心思」：通过主动技能使苍鲤(130)摸牌时，以 1261301 为来源使苍鲤获得 1 层反击
                        if (ally.Hero.HeroId == 130 && ally.Hero.Cards.Count > beforeDraw)
                        {
                            if (passive12613 != null)
                            {
                                int ori = ally.Hero.CounterNum;
                                ally.Hero.CounterNum += 1;
                                dragonCangliBuffUid = passive12613.UniqueId;
                                dragonCangliCounterEffects ??= new List<HeroAttrEffect>();
                                dragonCangliCounterEffects.Add(new HeroAttrEffect
                                {
                                    PlayerId = ally.Id,
                                    CounterNum = new HeroCounterNumChangeS2C
                                    {
                                        PlayerId = ally.Id,
                                        ChangeNum = 1,
                                        OriNum = ori,
                                        CurrNum = ally.Hero.CounterNum
                                    }
                                });
                            }
                            else
                            {
                                ChangeCounterNum(ally, +1);
                            }
                        }
                    }
                }
                else
                {
                    foreach (var e in GetNearbyEnemies(4))
                    {
                        int initialCards = e.Hero.Cards.Count;
                        if (initialCards > 0)
                        {
                            DiscardRandomCard(e, effects);
                            effects.Add(BuildCardChangeEffect(e.Id, e.Hero));
                        }
                        if (initialCards < 4) DealDamageToActor(e, 2);
                    }
                }
                break;

            case 127: // 邦妮：隐匿行动（施加隐匿 Buff + 印记层数 MarkNum，PVE 获 目标印记*2 星币）
            {
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(99).FirstOrDefault();
                if (target != null)
                {
                    if (IsPveRoom) AddOrStackBuff(target, 1270201, keepRound: 0, addStacks: 0);
                    else
                    {
                        _investigationOwners[target.Id] = caster.Id;
                        PutHeroStatus(target, 1270101, 12701, 1, 0, effects);
                    }
                    AddMarkStacksLocked(target, IsPveRoom ? +1 : +2, effects);
                    if (IsPveRoom) GiveGold(caster, target.Hero.MarkNum * 2);
                }
                break;
            }

            case 128:
                _charges[caster.Id] = new ChargePlan { Points = req.DicePoint };
                PutHeroStatus(caster, IsPveRoom ? 1280203 : 1280102, skillId, 1, 1, effects);
                break;

            case 129:
                await CastAbyssAsync(caster, req.TargetNodeIds.Single(), effects, killedMonsters);
                break;

            case 130: // 苍鲤：把酒言欢（在 5/10 格内目标格放置葫芦饮 13011/13012 或觉醒后的仙酿 13013，自身获得 1 层反击）
            {
                int targetNode = ResolveCangliSkillTargetNodeLocked(caster, req);
                int summonId = !IsPveRoom
                    ? CangliPvpDrinkSummonId
                    : (IsCangliAwakenedLocked(caster) ? CangliPveXianNiangSummonId : CangliPveDrinkSummonId);
                await PlaceLandTrapLockedAsync(targetNode, summonId, caster.Id);
                ChangeCounterNum(caster, +1);
                break;
            }

            case 301:
            {
                var fans = Room.Monsters.Where(x => x.Hero?.Hp > 0 && Layers(x, 3011202) > 0).ToList();
                int count = Layers(caster, IsPveRoom ? 3011201 : 3010101);
                bool upgraded = IsPveRoom && skillId == 30103;
                GiveGold(caster, Math.Min(upgraded ? 10 : 7, (IsPveRoom ? 1 : 2) + count));
                if (count >= 3) HealActor(caster, 3);
                if (upgraded && count >= 9)
                {
                    foreach (var monster in fans)
                        if (_fanWeakened.Add(monster.Id)) AdjustHeroStats(monster, -1, 0, effects);
                    foreach (var ally in GetNearbyAllies(int.MaxValue, false)) GiveGold(ally, 3);
                }
                break;
            }

            case 302: // 主播女孩：感情过量摄入（按当前 3021101 层数回血 + 等量移速，回合末扣除 4 层；突破 30201 满 4 层及以上释放时永久 MaxHp+1 且层数上限+1）
            {
                int curLove = _streamerLoveStacks.GetValueOrDefault(caster.Id, 0);
                if (HasHeroBreak(caster, 30201) && curLove >= 4)
                {
                    hero.MaxHp += 1;
                    _streamerLoveMaxCap[caster.Id] = _streamerLoveMaxCap.GetValueOrDefault(caster.Id, 4) + 1;
                    PutHeroStatus(caster, 3021402, 30214, _streamerLoveMaxCap[caster.Id] - 4, 0, effects);
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = caster.Id,
                        Hp = new HeroHpChangeS2C { PlayerId = caster.Id, ChangeHp = 0, OriHp = hero.Hp, CurrHp = hero.Hp, RealChangeHp = 0, RealHp = hero.Hp, MaxHp = hero.MaxHp }
                    });
                    Console.WriteLine($"[Break/302] {caster.Nick} 满 {curLove} 层释放主动技，永久生命上限+1({hero.MaxHp})、爱意上限+1({_streamerLoveMaxCap[caster.Id]})");
                }
                if (curLove > 0)
                {
                    HealActor(caster, curLove);
                    ChangeMoveBonus(caster, curLove);
                }
                _streamerConsumeLoveAtTurnEnd.Add(caster.Id);
                ApplySkillBuffs(caster, keepRound: 1, stacks: Math.Max(0, curLove));
                break;
            }

            case 303: // Request validation guarantees three distinct cards.
            {
                var target = IsPveRoom ? (selectedTargets.FirstOrDefault() ?? caster) : caster;
                var types = new HashSet<CardType>();
                int atkSum = 0, defSum = 0;
                foreach (int uid in req.CardUniqueIds)
                {
                    var card = hero.Cards.Single(c => c.UniqueId == uid);
                    hero.Cards.Remove(card);
                    var ct = _configs.Card.InfoDict.GetValueOrDefault(card.CardId)?.CardType ?? CardType.Effect;
                    types.Add(ct is CardType.Attack or CardType.Defend ? ct : CardType.Effect);
                    if (ct == CardType.Attack) atkSum++;
                    else if (ct == CardType.Defend) defSum++;
                    else HealActor(target, 1); // CORE-21: PVP 与 PVE 均逐张独立执行治疗
                }
                DrawCardsAllowOverflowLocked(caster, 3);
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
                if (atkSum > 0 || defSum > 0) ChangeAtkDef(target, atkSum, defSum);
                if (types.Count >= 3) GiveGold(caster, 3);
                else if (types.Count == 1)
                {
                    PutHeroStatus(target, 3031102, 30311, 1, 1, effects);
                    AppendAddMoveSyncEffectLocked(target, effects);
                }
                ApplySkillBuffs(target, keepRound: 1, stacks: Math.Max(1, types.Count));
                break;
            }

            case 304:
                if (IsPveRoom)
                {
                    var ally = selectedTargets.FirstOrDefault(t => t.Id != caster.Id && t.Hero.Hp > 0
                        && !IsMonsterActor(t) && t.Hero.TeamId == hero.TeamId);
                    if (ally == null) break;
                    await StartDorothyVisitLockedAsync(caster, ally, effects);
                }
                else
                {
                    bool charged = Layers(caster, 3041101) >= 5;
                    HealActor(caster, 1);
                    if (charged)
                    {
                        // 先结算满层时的治疗，避免消层后由同一笔治疗重新叠层。
                        await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.Skill, skillId, effects);
                        effects.Clear();
                        ChangeAtkDef(caster, hero.Defense, 0);
                        AdjustHeroStats(caster, 0, -5, effects);
                        RemoveBuffByIdLocked(caster, 3041101, effects);
                    }
                    var node = _board.GetNode(hero.NodeId);
                    if (node != null) SyncSkillPlace(caster, hero.NodeId, -1, node.NeighborLandIds, effects);
                }
                break;

            case 305: // 远野汉娜：飘浮魔法（挂飘浮 Buff 3050101 + 移速 +2）
                PutHeroStatus(caster, 3050101, skillId, 1, 1, effects);
                AppendAddMoveSyncEffectLocked(caster, effects);
                break;

            case 306: // 橘雪莉：怪力投掷（将周围 2~3 格敌方/怪物掷向目标格并造成 2 伤）
            {
                int targetNode = req.TargetNodeIds.Single();
                var movers = SkillEnemies(caster).Where(x =>
                    _board.GetDistance(hero.NodeId, x.Hero.NodeId) <= (IsPveRoom ? 3 : 2)).ToList();
                var (front, back) = _board.GetInitialDirection(_board.GetNode(targetNode));
                var exits = _board.GetNode(targetNode).NeighborLandIds;
                foreach (var v in movers)
                {
                    // Each thrown monster has its own heading. There is no previous tile.
                    if (IsPveRoom && IsMonsterActor(v) && exits.Count > 0)
                        SyncSkillPlace(v, targetNode, -1, new[] { exits[Random.Shared.Next(exits.Count)] }, effects);
                    else SyncSkillPlace(v, targetNode, back, front, effects);
                }
                foreach (var v in SkillEnemies(caster).Where(x => x.Hero.NodeId == targetNode).ToArray())
                    DealDamageToActor(v, 2);
                break;
            }

            case 307: // 二阶堂希罗：PVP 30701 / PVE 30702
            {
                var (remFight, remTarget) = ExecuteHero307ActiveSkillLocked(caster, req, skillId, effects, killedMonsters);
                if (remFight && remTarget != null)
                {
                    triggeredRemoteFight = true;
                    remoteFightTarget = remTarget;
                }
                break;
            }

            case 308: // 樱羽艾玛：PVP 30801 / PVE 30802（走 5403/5404 发现 3 选 1）
                pendingHero308Discover = true;
                break;

            default:
                ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                GiveGold(caster, 3);
                break;
        }

        // 触发所有「使用主动技能后」联动筹码（50030/50048/50055/50061/50067/50070/50087/50089）
        OnTerm60011SkillUsedLocked(caster, effects);
        ApplySupportHealing(caster, effects);
        OnRelicAfterSkillUsedLocked(caster, effects, killedMonsters);
        CheckGrantedCardsLocked(caster, priorHands, effects);

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.Skill, skillId, effects);
        }
        if (dragonCangliCounterEffects is { Count: > 0 } && dragonCangliBuffUid != 0)
        {
            await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.HeroBuff, dragonCangliBuffUid, dragonCangliCounterEffects);
        }

        // 若技能击杀了 PVE 怪物，联动推进任务与进度条
        foreach (var km in killedMonsters)
        {
            await OnMonsterKilledInPveLockedAsync(caster, km);
        }
        await FlushPendingBonniePvpInvestigationsLockedAsync();
        if (await CheckVictoryLockedAsync()) return true;

        if (hero.Hp <= 0)
        {
            await EndCurrentTurnLockedAsync();
            return true;
        }
        if (hero.HeroId is 107 or 108 or 118 or 121 or 123 or 128 or 303 &&
            await TryPromptAbandonCardIfOverflowLockedAsync(hero.HeroId == 118 ? selectedTargets.Single() : caster,
            () => PromptPostEffectCardNextActionLockedAsync(caster))) return true;

        if (hero.HeroId == 102 && skillId == 10202 && hero.Hp > 0)
        {
            await BeginFannyEventLockedAsync(caster);
            return true;
        }

        if (pendingHero308Discover && await ExecuteHero308ActiveSkillLockedAsync(caster, req, skillId))
        {
            return true;
        }

        if (openedRemoteShop)
        {
            if (hero.HeroId == 101)
            {
                var p101Buff = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1011101);
                if (p101Buff == null)
                {
                    p101Buff = CreateBuff(1011101, 0, 0, buff_source.Types.source.Skill, 10111);
                    hero.Buffs[p101Buff.UniqueId] = p101Buff;
                }
                int ori = hero.Gold;
                hero.Gold += 1;
                await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.HeroBuff, p101Buff.UniqueId, new[]
                {
                    new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = 1, OriGold = ori, CurrGold = hero.Gold } }
                });
            }
            _shopOpenedBySkill = true;
            await OpenShopForPlayerLockedAsync(caster);
            return true;
        }

        if (triggeredRemoteFight && remoteFightTarget?.Hero?.Hp > 0 && caster.Hero.Hp > 0)
        {
            if (IsPveRoom && caster.Hero.HeroId is HeroIdHiro or 109)
            {
                await OfferSkillBattleAsync(caster, remoteFightTarget);
                return true;
            }
            if (caster.Hero.HeroId == 120) _returnToPreMovePhaseAfterRemoteBattle = true;
            await StartFightLockedAsync(caster, remoteFightTarget, allowCounter: remoteFightAllowCounter);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 同步帕帕拉(106) 半血被动「可爱即正义」：当前生命值不超过上限 50% 时永久攻击力 +3 并挂 1061101；高于 50% 或倒地则移除。
    /// </summary>
    private void SyncPaparaLowHpPassiveLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || player.Hero.HeroId != 106) return;
        var hero = player.Hero;
        bool shouldActive = CountsAsHalfHealth(player);
        if (shouldActive && !_paparaLowHpAtkActive.Contains(player.Id))
        {
            _paparaLowHpAtkActive.Add(player.Id);
            hero.Attack += 3;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
            var existing = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1061101);
            if (existing == null)
            {
                var buff = CreateBuff(1061101, 0, 0, buff_source.Types.source.Skill, 10611);
                hero.Buffs[buff.UniqueId] = buff;
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = buff, Op = HeroBuffChangeS2C.Types.Oper.Insert } });
            }
        }
        else if (!shouldActive && _paparaLowHpAtkActive.Remove(player.Id))
        {
            hero.Attack = Math.Max(0, hero.Attack - 3);
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
            var existing = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1061101);
            if (existing != null)
            {
                hero.Buffs.Remove(existing.UniqueId);
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = existing, Op = HeroBuffChangeS2C.Types.Oper.Delete } });
            }
        }
    }

    /// <summary>
    /// 角色受伤时触发的被动效果（如 103 阿兰娜清除鼓起勇气、112 璐璐「细胞分裂」、302 主播女孩「无法承受的爱」、106 帕帕拉半血被动）。
    /// </summary>
    private void TryTriggerDamagedPassiveLocked(Player victim, List<HeroAttrEffect> effects)
    {
        OnChipDamaged(victim, effects);
        OnMapMonsterHit(victim, effects);
        if (IsMonsterActor(victim) && victim.Hero.Hp > 0) OnTerm60005MonsterDamagedLocked(victim, effects);
        if (victim?.Hero == null || IsMonsterActor(victim)) return;
        if (!IsPveRoom && victim.Hero.HeroId == 126 && victim.Hero.Hp > 0)
        {
            PutHeroStatus(victim, 1261101, 12611, Layers(victim, 1261101) + 1, 0, effects);
            AdjustHeroStats(victim, 1, 0, effects);
        }
        if (victim.Hero.HeroId == 103)
        {
            _alanaDamagedSinceLastTurn.Add(victim.Id);
            SetAlanaCourageLocked(victim, false, effects);
        }
        else if (victim.Hero.HeroId == 112)
        {
            int skId = GetPlayerActiveSkillId(victim);
            if (skId > 0 && victim.Hero.SkillCds.TryGetValue(skId, out int curCd) && curCd > 0)
            {
                victim.Hero.SkillCds[skId] = curCd - 1;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = victim.Id,
                    Cd = new HeroCdChangeS2C { PlayerId = victim.Id, Cd = curCd - 1 }
                });
            }
            if (IsPveRoom)
            {
                // 璐璐(112) PVE 被动 11212/11214：受到伤害时除 CD-1 外，同步获得 +1 层治愈
                int oriCure = victim.Hero.CureNum;
                victim.Hero.CureNum = oriCure + 1;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = victim.Id,
                    CureNum = new HeroCureNumChangeS2C { PlayerId = victim.Id, ChangeNum = 1, OriNum = oriCure, CurrNum = victim.Hero.CureNum }
                });
            }
        }
        else if (victim.Hero.HeroId == 302 || (victim.Hero.HeroId == 301 && HasAngelPartner(victim, 302)))
        {
            // 主播女孩(302)被动「无法承受的爱」：受到伤害时获得 1 层 3021101（上限由基础 4 层随突破提升）
            int curLove = _streamerLoveStacks.GetValueOrDefault(victim.Id, 0);
            SetStreamerLoveLocked(victim, curLove + 1, effects);
        }
        else if (victim.Hero.HeroId == 106)
        {
            SyncPaparaLowHpPassiveLocked(victim, effects);
        }
    }

    /// <summary>
    /// 角色回合开始时自动结算持续类层数与 Buff（如史莱姆赋予的「治愈」层数：回合开始消耗 1 层回复 1 生命）。
    /// </summary>
    private async Task ProcessTurnStartBuffsLockedAsync(Player player)
    {
        if (player?.Hero == null || player.Hero.Hp <= 0) return;
        var hero = player.Hero;
        var effects = new List<HeroAttrEffect>();

        ClearActionStats(player, effects);
        ExpireErosion(player, effects);
        int ash = hero.Cards.Count(c => c.CardId == 21022);
        if (ash > 0) BurnFeathers(player, ash, effects);

        if (hero.HeroId == 129) await ClearAbyssZonesAsync(player.Id);
        SyncPaparaLowHpPassiveLocked(player, effects);

        // 0.1 阿兰娜(103) 被动「鼓起勇气！」：首回合及上轮未受伤时回合开始获得 +3 永久攻击与 1031101（CORE-04）
        if (hero.HeroId == 103)
        {
            bool damagedLastCycle = _alanaDamagedSinceLastTurn.Remove(player.Id);
            if (Room != null && !damagedLastCycle)
            {
                SetAlanaCourageLocked(player, true, effects);
            }
        }
        // 0.2 茉莉(117) 主动技「能量过载」持续 1 轮，回到自己下回合开始时结束移速 +3 与负防欠债状态
        if (_mollyOverloadActive.Remove(player.Id))
        {
            _mollyOverloadDefDebt.Remove(player.Id);
            _mollyTurnDefDebtOffset.Remove(player.Id);
            AppendAddMoveSyncEffectLocked(player, effects);
        }

        // PVP 保留原结算。PVE 需等待医疗箱和炖肉加层。
        if (!IsPveRoom && hero.CureNum > 0)
        {
            int oriCure = hero.CureNum;
            hero.CureNum = Math.Max(0, oriCure - 1);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                CureNum = new HeroCureNumChangeS2C
                {
                    PlayerId = player.Id,
                    ChangeNum = -1,
                    OriNum = oriCure,
                    CurrNum = hero.CureNum
                }
            });
            HealWithOverflowLocked(player, 1, effects);
        }

        TickChipStatuses(player, effects);
        ApplyFoodDamageOnTurnStartLocked(player, effects);
        ClearDescentLocked(player, effects);
        // 2. 递减限时 Buff 持续回合（KeepRound < 50 视为限时 Buff，到期自动移除）
        var expired = new List<Buff>();
        foreach (var b in hero.Buffs.Values.ToList())
        {
            if (b.BuffId is 3030101 or 3031102 or 1230101 or 1230201 or 1240102 or 3040202 or 1120101) continue;
            if (b.BuffId is 1280101 or 1280201 or 1280202 or 5007002 or 5008702 or 1201202 or 1201302) continue;
            if (IsHero307Or308ManagedTurnEndBuff(b.BuffId) || b.BuffId == Lib82016BuffInspire || IsRoundEventBuff(b.BuffId) || b.BuffId is 3020801 or 1240202 or 3000601 or 5007102) continue;
            // DecayCangliDrinkBuffsLocked owns each drink's timer and attack rollback.
            if (b.BuffId is 1301205 or 1301207) continue;
            if (b.BuffId is 2002501 or 10711103 or 3000201 or 2100901 or 2000701 or 10640101 or 10430101 or 8000001 or 1140101 or 2100401) continue;
            if (b.KeepRound > 0 && b.KeepRound < 50)
            {
                b.KeepRound--;
                if (b.KeepRound <= 0)
                {
                    expired.Add(b);
                }
                else if (b.Source?.S == buff_source.Types.source.Card || b.BuffId is 10081102 or 10091202)
                    PublishStatus(player, b, false, effects);
            }
        }
        foreach (var b in expired)
        {
            if (b.BuffId == 1030201) _ironGuard.Remove(player.Id);
            if (b.BuffId == 1140101 && _vulnerableCaster.Remove(player.Id)) HealWithOverflowLocked(player, 4, effects);
            if (b.BuffId is 1071101 or 1071102) _turnDamageShield.Remove(player.Id);
            if (b.BuffId == 10091202) OnBlueCurseRemovedRollbackLocked(player, effects);
            OnChipStatusRemoved(player, b.BuffId, effects);
            hero.Buffs.Remove(b.UniqueId);
            if (b.BuffId == 3050101) AppendAddMoveSyncEffectLocked(player, effects);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = player.Id,
                    Buff = b,
                    Op = HeroBuffChangeS2C.Types.Oper.Delete
                }
            });
        }

        // 狂暴独立倒计时，宿命回响随自身图标结算。
        if (_vulnerableTargets.TryGetValue(player.Id, out int vuln))
        {
            if (vuln <= 1)
            {
                _vulnerableTargets.Remove(player.Id);
            }
            else _vulnerableTargets[player.Id] = vuln - 1;
        }

        if (_candySpeed.TryGetValue(player.Id, out var candies))
        {
            int previous = candies.Count;
            for (int i = candies.Count - 1; i >= 0; i--)
                if (--candies[i] <= 0) candies.RemoveAt(i);
            if (candies.Count == 0) _candySpeed.Remove(player.Id);
            if (previous != candies.Count) AppendAddMoveSyncEffectLocked(player, effects);
        }
        // 4. 结算多回合攻防 Buff（20008 狂暴、21004 王之力、21005 岿然不动）到期回退
        if (_timedStatBuffs.TryGetValue(player.Id, out var statList) && statList.Count > 0)
        {
            int atkRevert = 0;
            int defRevert = 0;
            for (int i = statList.Count - 1; i >= 0; i--)
            {
                var entry = statList[i];
                if (entry.RemainingRounds <= 1)
                {
                    atkRevert += entry.DeltaAtk;
                    defRevert += entry.DeltaDef;
                    statList.RemoveAt(i);
                }
                else
                {
                    statList[i] = (entry.DeltaAtk, entry.DeltaDef, entry.RemainingRounds - 1);
                }
            }
            if (atkRevert != 0)
            {
                hero.Attack = Math.Max(0, hero.Attack - atkRevert);
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
            }
            if (defRevert != 0)
            {
                hero.Defense = Math.Max(0, hero.Defense - defRevert);
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense } });
            }
        }

        // 5. 结算 20006 以毒攻毒：回合开始恢复 3 点生命，持续 2 回合
        foreach (var hot in _poisonHealHot.Where(x => x.Target == player.Id).ToArray())
        {
            _poisonHealHot.Remove(hot);
            if (hero.Hp <= 0) continue;
            HealWithOverflowLocked(player, hot.HealPerTurn, effects);
            if (hot.RemainingRounds > 1) _poisonHealHot.Add((player.Id, hot.RemainingRounds - 1, hot.HealPerTurn));
        }

        // 6. 结算 20019 过期便当：回合开始扣 2 血持续 2 回合，结束时在当前格放 2005 陷阱（扣 3 血）
        foreach (var dot in _expiredBentoDot.Where(x => x.Target == player.Id).ToArray())
        {
            _expiredBentoDot.Remove(dot);
            if (hero.Hp <= 0) continue;
            int actualDotDmg = ApplyDirectDamageModsLocked(player, dot.DmgPerTurn, effects);
            if (actualDotDmg > 0)
            {
                int oriHp = hero.Hp;
                hero.Hp = Math.Max(0, oriHp - actualDotDmg);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = IsPveRoom ? -actualDotDmg : hero.Hp - oriHp, OriHp = oriHp, CurrHp = hero.Hp, RealChangeHp = hero.Hp - oriHp, RealHp = hero.Hp, MaxHp = hero.MaxHp, Killer = hero.Hp == 0 ? dot.OwnerId : 0 }
                });
                if (hero.Hp == 0) HandleHeroKilledLocked(GetActor(dot.OwnerId), player, effects);
                else if (hero.Hp < oriHp) TryTriggerDamagedPassiveLocked(player, effects);
            }
            if (dot.RemainingRounds <= 1)
            {
                await PlaceLandTrapLockedAsync(hero.NodeId, 2005, dot.OwnerId);
            }
            else
            {
                _expiredBentoDot.Add((player.Id, dot.RemainingRounds - 1, dot.DmgPerTurn, dot.OwnerId));
            }
        }

        // Each bomb rolls independently. Human and bot decisions share the same resolution.
        while (hero.Hp > 0 && player.IsBot && HasBomb(player))
        {
            int roll = Random.Shared.Next(1,7);
            await _sink.SendPushAsync(CmdIds.BombThrowDiceS2C, new BombThrowDiceS2C
                { PlayerId = player.Id, Point = roll, IsNext = roll != 1 });
            ResolveBomb(player,roll,effects);
        }

        // 8. 递减 20007 灵魂链接轮数（当链接首方回到自己回合时计数 -1）
        for (int i = _soulLinks.Count - 1; i >= 0; i--)
        {
            if (_soulLinks[i].A == player.Id)
            {
                var link = _soulLinks[i];
                link.RemainingRounds--;
                TickLinkEnd(link.A, link.Left, link.RemainingRounds, effects);
                TickLinkEnd(link.B, link.Right, link.RemainingRounds, effects);
                if (link.RemainingRounds <= 0) _soulLinks.RemoveAt(i);
                else _soulLinks[i] = link;
            }
        }

        if (hero.Hp > 0 && hero.HeroId == 105)
            SetPadmanRoll(player, false, effects);
        if (hero.Hp > 0 && hero.HeroId == 111)
            await PlaceLandTrapLockedAsync(hero.NodeId, 11111, player.Id);

        // 9. 全量回合开始筹码钩子（医疗箱 50021/50022、循环装置 50031、充能/心智/护盾等）
        StartFirewall(player, effects);
        OnRelicTurnStartLocked(player, effects);
        if (IsPveRoom && hero.Hp > 0 && hero.CureNum > 0)
            HealWithOverflowLocked(player, hero.CureNum, effects);
        TickLibraryInspireBuffsOnTurnStartLocked(player, effects);
        ProcessHero308TurnStartGrowthLocked(player, effects);

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 0, effects);
        }
    }

    private Player FindNextAlivePlayer(long currentPlayerId)
    {
        if (Room == null || Room.Players.Count <= 1) return null;
        int curIdx = Room.Players.ToList().FindIndex(p => p.Id == currentPlayerId);
        if (curIdx < 0) curIdx = 0;
        for (int step = 1; step <= Room.Players.Count; step++)
        {
            var cand = Room.Players[(curIdx + step) % Room.Players.Count];
            if (cand.Id != currentPlayerId && cand.Hero != null && cand.Hero.Hp > 0)
            {
                return cand;
            }
        }
        return null;
    }

    /// <summary>
    /// 在指定地块放置官方陷阱或路障（2001 钓鱼执法 / 2002 爆破专家 / 2005 便当陷阱 / 2100 路障），并推送 LandBuffsS2C 显示在棋盘上。
    /// </summary>
    private async Task PlaceLandTrapLockedAsync(int nodeId, int summonId, long ownerId)
    {
        if (Room == null || _board.GetNode(nodeId) == null) return;
        long uid = Interlocked.Increment(ref _nextBuffUid);
        if (!_landTraps.TryGetValue(nodeId, out var list))
        {
            list = new List<(long, int, long)>();
            _landTraps[nodeId] = list;
        }
        list.Add((uid, summonId, ownerId));

        if (!Room.LandBuffs.TryGetValue(nodeId, out var buffArr))
        {
            buffArr = new BuffArray();
            Room.LandBuffs[nodeId] = buffArr;
        }
        if (summonId is 2300 or 2400 or (>= 2007 and <= 2011))
        {
            var wave = new Buff { UniqueId=uid, BuffIndex=++_landBuffIndexCounter, NodeId=nodeId,
                BuffId=summonId*100+1, Progress=1, Source=new buff_source { S=buff_source.Types.source.Summon,Id=summonId } };
            wave.Chain.Add(wave.Source.Clone());
            buffArr.Buffs[uid]=wave;
        }
        else if (summonId is 12911 or 12912 or 12921 or 12922)
        {
            var abyss = new Buff
            {
                UniqueId = uid, BuffIndex = ++_landBuffIndexCounter, NodeId = nodeId,
                BuffId = summonId switch { 12911 => 1291102, 12912 => 1291203, 12921 => 1292101, _ => 1292201 },
                Priority = summonId is 12911 or 12912 ? 100 : -10,
                Source = new buff_source { S = buff_source.Types.source.Summon, Id = summonId }
            };
            abyss.Params[31] = ownerId;
            abyss.Chain.Add(abyss.Source.Clone());
            if (summonId is 12921 or 12922) abyss.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = summonId == 12922 ? 12902 : 12901 });
            buffArr.Buffs[uid] = abyss;
        }
        else if (summonId is 11111 or 11211 or 2100 or 2101)
        {
            var b = new Buff
            {
                UniqueId = uid, BuffIndex = ++_landBuffIndexCounter, Priority = 2, NodeId = nodeId,
                BuffId = summonId switch { 11111 => 1111103, 11211 => 1121104, _ => summonId * 100 + 1 },
                KeepRound = summonId switch { 11111 => 2, 11211 or 2100 => 0, _ => 5 },
                Progress = summonId == 2100 ? 0 : 1,
                Source = new buff_source { S = buff_source.Types.source.Summon, Id = summonId }
            };
            b.Params[31] = ownerId;
            b.Chain.Add(b.Source.Clone());
            buffArr.Buffs[uid] = b;
        }
        else if (IsCangliDrinkSummon(summonId))
        {
            var drinkBuff = new Buff
            {
                UniqueId = uid,
                BuffId = GetCangliDrinkLandBuffId(summonId),
                KeepRound = 0,
                Priority = 2,
                BuffIndex = ++_landBuffIndexCounter,
                NodeId = nodeId,
                Progress = 0,
                Source = new buff_source { S = buff_source.Types.source.Summon, Id = summonId }
            };
            drinkBuff.Params[31] = ownerId;
            drinkBuff.Chain.Add(new buff_source { S = buff_source.Types.source.Summon, Id = summonId });
            buffArr.Buffs[uid] = drinkBuff;
        }
        else
        {
            int mappedBuffId = summonId is 2001 or 2002 or 2004 or 2005 ? summonId * 100 + 1 : summonId;
            var trapBuff = new Buff
            {
                UniqueId = uid,
                BuffIndex = ++_landBuffIndexCounter,
                BuffId = mappedBuffId,
                KeepRound = summonId is 2001 or 2002 or 2004 or 2005 ? 0 : 5,
                NodeId = nodeId,
                Progress = summonId is 2001 or 2002 or 2004 or 2005 ? 0 : 1,
                Source = new buff_source { S = buff_source.Types.source.Summon, Id = summonId }
            };
            trapBuff.Params[31] = ownerId;
            trapBuff.Chain.Add(trapBuff.Source.Clone());
            buffArr.Buffs[uid] = trapBuff;
        }

        await BroadcastLandBuffNodeLockedAsync(nodeId);
        Console.WriteLine($"[Trap] 在格子 {nodeId} 放置地块召唤物 SummonId={summonId} (Owner={ownerId}, Uid={uid})");
    }

    private async Task BroadcastLandBuffNodeLockedAsync(int nodeId)
    {
        if (Room == null) return;
        var arr = Room.LandBuffs.TryGetValue(nodeId, out var existing) ? existing : new BuffArray();
        var push = new LandBuffsS2C();
        push.Buffs.Add(new LandBuffsS2C.Types.LandBuffsWrap
        {
            NodeId = nodeId,
            BuffArr = arr
        });
        await _sink.SendPushAsync(CmdIds.LandBuffsS2C, push);
    }

    /// <summary>
    /// 经过地块时检查是否有 2100 路障：若命中则消耗该路障并返回 true，迫使移动立刻停止。
    /// </summary>
    private async Task<bool> TryConsumeRoadblockOnNodeLockedAsync(int nodeId)
    {
        if (!_landTraps.TryGetValue(nodeId, out var list)) return false;
        int idx = list.FindIndex(x => x.SummonId == 2100);
        if (idx < 0) return false;

        long uid = list[idx].BuffUid;
        list.RemoveAt(idx);
        if (Room != null && Room.LandBuffs.TryGetValue(nodeId, out var arr))
        {
            arr.Buffs.Remove(uid);
        }
        await BroadcastLandBuffNodeLockedAsync(nodeId);
        Console.WriteLine($"[Trap] 经过格子 {nodeId} 撞上路障(2100)，强制停步并移除路障！");
        return true;
    }

    /// <summary>
    /// 停留在地块时触发钓鱼执法(2001)、爆破专家(2002)、便当陷阱(2005)，返回角色是否因陷阱阵亡。
    /// </summary>
    private async Task<bool> TriggerLandTrapsOnStayLockedAsync(Player victim, MapNodeData node)
    {
        if (IsFloating(victim)) return false;
        if (victim?.Hero == null || victim.Hero.Hp <= 0 || node == null) return false;
        // 阿兰娜(103) 开启铁处女期间免疫一切地块陷阱
        if (IsAlanaIronMaidenActiveLocked(victim)) return false;
        if (!_landTraps.TryGetValue(node.Id, out var list) || list.Count == 0) return false;

        if (!IsPveRoom)
        {
            foreach (var shadow in list.Where(x => x.SummonId == 11111).ToArray())
            {
                var owner = GetPlayer(shadow.OwnerId);
                if (owner?.Hero == null || owner.Hero.TeamId == victim.Hero.TeamId) continue;
                var damage = new List<HeroAttrEffect>();
                ApplyHero307SkillDamageHitLocked(owner, victim, 1, 0, damage, new());
                await PushHeroAttrsLockedAsync(owner.Id, CauseOrigin.Types.source.Skill, 11111, damage);
                if (victim.Hero.Hp <= 0) return true;
            }
        }
        var triggered = list.Where(x => x.SummonId is 2001 or 2002 or 2004 or 2005).ToList();
        if (triggered.Count == 0) return false;

        var effects = new List<HeroAttrEffect>();
        foreach (var trap in triggered)
        {
            list.Remove(trap);
            if (Room != null && Room.LandBuffs.TryGetValue(node.Id, out var arr))
            {
                arr.Buffs.Remove(trap.BuffUid);
            }

            if (trap.SummonId == 2001)
            {
                // 20004 钓鱼执法：停留的角色支付给放置者 5 星币
                int pay = Math.Min(5, victim.Hero.Gold);
                if (pay > 0)
                {
                    int vOri = victim.Hero.Gold;
                    victim.Hero.Gold -= pay;
                    effects.Add(new HeroAttrEffect { PlayerId = victim.Id, Gold = new HeroGoldChangeS2C { PlayerId = victim.Id, ChangeGold = -pay, OriGold = vOri, CurrGold = victim.Hero.Gold } });
                    var owner = GetActor(trap.OwnerId);
                    if (owner?.Hero != null && owner.Id != victim.Id)
                    {
                        int oOri = owner.Hero.Gold;
                        owner.Hero.Gold += pay;
                        effects.Add(new HeroAttrEffect { PlayerId = owner.Id, Gold = new HeroGoldChangeS2C { PlayerId = owner.Id, ChangeGold = pay, OriGold = oOri, CurrGold = owner.Hero.Gold } });
                    }
                }
                Console.WriteLine($"[Trap] {victim.Nick} 踩中钓鱼执法(2001) @ {node.Id}，支付 {pay} 星币");
            }
            else if (trap.SummonId is 2002 or 2004 or 2005)
            {
                // 20018 爆破专家 / 30017 雷区(2004) / 20019 便当陷阱：停留的角色受到 3 点伤害（受统一免伤与鼠鼠护盾过滤）
                if (victim.Hero.Hp > 0)
                {
                    int trapDmg = ApplyDirectDamageModsLocked(victim, 3, effects);
                    if (trapDmg > 0)
                    {
                        int oriHp = victim.Hero.Hp;
                        trapDmg = CommitMonsterDamage(victim, trapDmg, effects);
            victim.Hero.Hp = Math.Max(0, oriHp - trapDmg);
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = victim.Id,
                            Hp = new HeroHpChangeS2C { PlayerId = victim.Id, ChangeHp = IsPveRoom ? -trapDmg : victim.Hero.Hp - oriHp, OriHp = oriHp, CurrHp = victim.Hero.Hp, RealChangeHp = victim.Hero.Hp - oriHp, RealHp = victim.Hero.Hp, MaxHp = victim.Hero.MaxHp, Killer = victim.Hero.Hp == 0 ? trap.OwnerId : 0 }
                        });
                        if (victim.Hero.Hp == 0) HandleHeroKilledLocked(GetActor(trap.OwnerId), victim, effects);
                        else if (victim.Hero.Hp < oriHp) TryTriggerDamagedPassiveLocked(victim, effects);
                    }
                    Console.WriteLine($"[Trap] {victim.Nick} 踩中伤害陷阱({trap.SummonId}) @ {node.Id}，受到 {trapDmg} 点伤害");
                }
            }
        }

        await BroadcastLandBuffNodeLockedAsync(node.Id);
        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(victim.Id, CauseOrigin.Types.source.Land, node.Id, effects);
        }
        if (!IsMonsterActor(victim) && triggered.Count > 0)
        {
            await OnLuckyStarTrapOrBadLandHitLockedAsync(victim);
        }
        return victim.Hero.Hp <= 0;
    }

    /// <summary>
    /// 若角色存在 20007 灵魂链接，将受到的真实伤害传导给关联伙伴。
    /// </summary>
    private void PropagateSoulLinkDamageLocked(Player victim, int dmg, List<HeroAttrEffect> effects, List<Player> killedMonsters, long killerId)
    {
        if (victim == null || dmg <= 0 || _soulLinks.Count == 0 || _propagatingSoulLink) return;
        _propagatingSoulLink = true;
        try
        {
            var partners = new List<long>();
            foreach (var link in _soulLinks)
            {
                if (link.A == victim.Id && !partners.Contains(link.B)) partners.Add(link.B);
                else if (link.B == victim.Id && !partners.Contains(link.A)) partners.Add(link.A);
            }
            foreach (long pid in partners)
            {
                var partner = GetActor(pid);
                if (partner?.Hero == null || partner.Hero.Hp <= 0) continue;
                int actualLinkDmg = ApplyDirectDamageModsLocked(partner, dmg, effects);
                if (actualLinkDmg <= 0) continue;
                int ori = partner.Hero.Hp;
                actualLinkDmg = CommitMonsterDamage(partner, actualLinkDmg, effects);
                partner.Hero.Hp = Math.Max(0, ori - actualLinkDmg);
                int real = ori - partner.Hero.Hp;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = partner.Id,
                    Hp = new HeroHpChangeS2C { PlayerId = partner.Id, ChangeHp = IsPveRoom ? -actualLinkDmg : -real, OriHp = ori, CurrHp = partner.Hero.Hp, RealChangeHp = -real, RealHp = partner.Hero.Hp, MaxHp = partner.Hero.MaxHp, Killer = partner.Hero.Hp == 0 ? killerId : 0 }
                });
                if (partner.Hero.Hp == 0)
                {
                    var killer = GetActor(killerId);
                    HandleHeroKilledLocked(killer, partner, effects);
                    if (IsMonsterActor(partner)) killedMonsters?.Add(partner);
                }
                else if (real > 0)
                {
                    TryTriggerDamagedPassiveLocked(partner, effects);
                }
            }
        }
        finally
        {
            _propagatingSoulLink = false;
        }
    }

    // CORE-12: 116 娜蒂斯「威压」写入面板与 1161101（持续至回合结束，按当前差值更新防重复累计）。
    private void ApplyNadisCoercionAtAttackLocked(Player attacker, Player defender, List<HeroAttrEffect> effects)
    {
        if (attacker?.Hero == null || defender?.Hero == null || IsMonsterActor(attacker) || attacker.Hero.HeroId != 116) return;
        int defCardCount = IsMonsterActor(defender) ? 0 : defender.Hero.Cards.Count;
        int targetBonus = Math.Clamp(attacker.Hero.Cards.Count - defCardCount, 0, 3);
        int currentBonus = _nadisCoercionAtkBonus.GetValueOrDefault(attacker.Id, 0);
        if (targetBonus <= currentBonus) return;
        int delta = targetBonus - currentBonus;
        _nadisCoercionAtkBonus[attacker.Id] = targetBonus;
        attacker.Hero.Attack += delta;
        effects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Atk = new HeroAtkChangeS2C { PlayerId = attacker.Id, CurrAtk = attacker.Hero.Attack } });
        PutHeroStatus(attacker, 1161101, 11611, targetBonus, 1, effects);
    }

    private void ClearNadisCoercionLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null) return;
        if (_nadisCoercionAtkBonus.Remove(player.Id, out int bonus) && bonus > 0)
        {
            player.Hero.Attack = Math.Max(0, player.Hero.Attack - bonus);
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = player.Hero.Attack } });
        }
        RemoveBuffByIdLocked(player, 1161101, effects);
    }

    // CORE-11: 114 蓝海晴 PVP 宿命回响 1140101 改按目标行动结束递减，到期移除易伤并回复 4 点生命。
    private void DecayLanDestinyOnActionEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        var destiny = player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1140101);
        if (destiny == null) return;
        if (--destiny.KeepRound <= 0)
        {
            RemoveBuffByIdLocked(player, 1140101, effects);
            if (_vulnerableCaster.Remove(player.Id) && player.Hero.Hp > 0)
            {
                HealWithOverflowLocked(player, 4, effects);
            }
        }
        else
        {
            PublishStatus(player, destiny, false, effects);
        }
    }

    // CORE-33: 21004 王之力按持有者行动结束递减 KeepRound（3->2->1->0），到期或倒地精确回退攻增。
    private void ApplyKingPowerLocked(Player caster, int atkDelta, int keepActions, int buffId, List<HeroAttrEffect> effects)
    {
        if (caster?.Hero == null || atkDelta <= 0) return;
        caster.Hero.Attack += atkDelta;
        effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Atk = new HeroAtkChangeS2C { PlayerId = caster.Id, CurrAtk = caster.Hero.Attack } });
        if (!_kingPowerStacks.TryGetValue(caster.Id, out var list))
        {
            list = new List<(int, int)>();
            _kingPowerStacks[caster.Id] = list;
        }
        list.Add((atkDelta, Math.Max(1, keepActions)));
        int visualId = buffId > 0 ? buffId : 2100401;
        var buff = CreateBuff(visualId, keepActions, 0, buff_source.Types.source.Card, 21004);
        caster.Hero.Buffs[buff.UniqueId] = buff;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = caster.Id,
            Buff = new HeroBuffChangeS2C { PlayerId = caster.Id, Buff = buff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
        });
    }

    private void DecayKingPowerOnActionEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        if (_kingPowerStacks.TryGetValue(player.Id, out var list) && list.Count > 0)
        {
            int revert = 0;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].KeepActions <= 1)
                {
                    revert += list[i].DeltaAtk;
                    list.RemoveAt(i);
                }
                else
                {
                    list[i] = (list[i].DeltaAtk, list[i].KeepActions - 1);
                }
            }
            if (list.Count == 0) _kingPowerStacks.Remove(player.Id);
            if (revert != 0)
            {
                player.Hero.Attack = Math.Max(0, player.Hero.Attack - revert);
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = player.Hero.Attack } });
            }
        }
        foreach (var b in player.Hero.Buffs.Values.Where(x => x.BuffId == 2100401).ToList())
        {
            if (--b.KeepRound <= 0)
            {
                player.Hero.Buffs.Remove(b.UniqueId);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = b, Op = HeroBuffChangeS2C.Types.Oper.Delete }
                });
            }
            else
            {
                PublishStatus(player, b, false, effects);
            }
        }
    }

    private void ClearKingPowerOnDeathLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null) return;
        if (_kingPowerStacks.Remove(player.Id, out var list) && list.Count > 0)
        {
            int revert = list.Sum(x => x.DeltaAtk);
            if (revert != 0)
            {
                player.Hero.Attack = Math.Max(0, player.Hero.Attack - revert);
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = player.Hero.Attack } });
            }
        }
    }

    // CORE-19: 127 邦妮 PVP 调查目标倒地后派发 12701 秘密调查事件（全员 +2 标记与通用事件联动）。
    private async Task FlushPendingBonniePvpInvestigationsLockedAsync()
    {
        while (TryDequeuePendingBonniePvpInvestigationLocked(out long bonnieId, out _))
        {
            if (Room == null || Room.State != Room.Types.State.Running) break;
            var trigger = GetPlayer(bonnieId) ?? Room.Players.FirstOrDefault(p => p.Hero != null);
            if (trigger == null) continue;
            var notice = BuildEventNoticeLocked(trigger.Id, 12701);
            await _sink.SendPushAsync(CmdIds.TriggerEventS2C, notice);
            var evFx = new List<HeroAttrEffect>();
            foreach (var member in Room.Players.Where(p => p.Hero?.Hp > 0))
            {
                AddMarkStacksLocked(member, 2, evFx);
            }
            GrantEventPages(evFx);
            GrantEventGoldForFannyLocked(evFx);
            if (evFx.Count > 0)
            {
                await PushHeroAttrsLockedAsync(trigger.Id, CauseOrigin.Types.source.Event, 12701, evFx);
            }
        }
    }

    /// <summary>
    /// 20005 遥控骰子选择点数回调（CmdId = 5067 ThrowDiceResultC2S -> 5068 ThrowDiceResultS2C）。
    /// </summary>
    public async Task HandleThrowDiceResultAsync(long upSn, ThrowDiceResultC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            int chosen = Math.Clamp(req.Point > 0 ? req.Point : 1, 1, 6);
            var player = GetPlayer(playerId);
            var hero = player?.Hero;
            if (Room == null || Room.State != Room.Types.State.Running || hero == null)
            {
                await _sink.SendAckAsync(CmdIds.ThrowDiceResultS2C, upSn, new ThrowDiceResultS2C { PlayerId = playerId, MaxPoint = 6, Point = chosen });
                return;
            }

            if (IsPveRoom && (_pending?.CmdId != CmdIds.ThrowDiceResultC2S ||
                _pending.PlayerId != playerId || (req.Info?.Sn > 0 && req.Info.Sn != _pending.Sn)))
            {
                if (upSn != 0)
                    await _sink.SendAckAsync(CmdIds.ThrowDiceResultS2C, upSn,
                        new ThrowDiceResultS2C { PlayerId = playerId, MaxPoint = 6 }, 1);
                return;
            }
            if (IsPveRoom) _pending = null;
            // 同回合重复使用选点牌时，保留最后一次有效选点
            _turnFixedDice[playerId] = chosen;
            Console.WriteLine($"[Card/20005] {player.Nick} 遥控骰子选定下次移动点数 = {chosen}");

            await _sink.SendAckAsync(CmdIds.ThrowDiceResultS2C, upSn, new ThrowDiceResultS2C
            {
                PlayerId = playerId,
                MaxPoint = 6,
                Point = chosen
            });

            int usedCount = _turnCardUsedCount.GetValueOrDefault(player.Id);
            var nextCards = usedCount < hero.UseCardMaxNum ? GetUsableEffectCardIds(hero) : new List<int>();
            bool canStillUseSkill = CanUseActiveSkill(player);
            if (nextCards.Count > 0 || canStillUseSkill)
            {
                await PromptUseEffectCardLockedAsync(player, nextCards, canStillUseSkill);
            }
            else
            {
                await PromptThrowDiceLockedAsync(player);
            }
        }
        finally { _gate.Release(); }
    }

    private void ResetPveAndSkillStateLocked()
    {
        ResetMonsterIds();
        ResetHeroEffectsLocked();
        _actingMonsterId = 0;
        _investigationOwners.Clear();
        _pendingHandLimits.Clear();
        _shopOverflowUntilTurnEnd.Clear();
        ClearMovePreview();
        _freeMoveSeat = null;
        _actionStats.Clear();
        _erosion.Clear();
        _investigationEvent = 12702;
        _descentTargets.Clear();
        _saleDiscount.Clear();
        _paidRelicPurchases.Clear();
        _monsterTurnQueue.Clear();
        _contactFights.Clear();
        _contactRemainder = null;
        _pendingMissionIds.Clear();
        _roundRelicRewards.Clear();
        ClearMissionChoices();
        _missionReplies.Clear();
        ResetLateMonsterOrder();
        _turnMoveBonus.Clear();
        _turnDoubleDice.Clear();
        _lukaDice.Clear();
        _lukaForceDir.Clear();
        _supportFreeRoll.Clear();
        _turnFixedDice.Clear();
        _turnTempAtk.Clear();
        _turnTempDef.Clear();
        _turnCardUsedCount.Clear();
        _turnDamageShield.Clear();
        _turnCardDistBonus.Clear();
        _turnUnstoppable.Clear();
        _turnExtraEvent.Clear();
        _challengedThisTurn.Clear();
        _vulnerableCaster.Clear();
        _abyssStopped.Clear();
        _stockSelection = null;
        _vulnerableTargets.Clear();
        _triggeredProgressEvents.Clear();
        _poisonHealHot.Clear();
        _expiredBentoDot.Clear();
        _soulLinks.Clear();
        _timedStatBuffs.Clear();
        _madnessNextAttack.Clear();
        _landTraps.Clear();
        _currentRelicOffers.Clear();
        _misakiSwordQiStacks.Clear();
        _misakiSwordQiAtkBonus.Clear();
        _paparaLifestealThisRound.Clear();
        _tempHandCardUids.Clear();
        _streamerLoveStacks.Clear();
        _streamerConsumeLoveAtTurnEnd.Clear();
        _paparaLowHpAtkActive.Clear();
        _hero119CdReducedThisTurn.Clear();
        _alanaCourageActive.Clear();
        _alanaDamagedSinceLastTurn.Clear();
        _komachiEffectCardCount.Clear();
        _komachiEffectDmgBonus.Clear();
        _padmanNextAtkDiceSix.Clear();
        _z3000KillCount.Clear();
        _streamerLoveMaxCap.Clear();
        _mollyMoveChargePoints.Clear();
        _mollyChargeTriggerCount.Clear();
        _mollyBreakPendingNextMove.Clear();
        _mollyOverloadActive.Clear();
        _mollyOverloadDefDebt.Clear();
        _mollyTurnDefDebtOffset.Clear();
        _nadisCoercionAtkBonus.Clear();
        _kingPowerStacks.Clear();
        _propagatingSoulLink = false;
        _pendingTrainTrackNodes.Clear();
        _thunderCloudNodes.Clear();
        _thunderCloudRoundsLeft = 0;
        _bountyStarChosenId = 0;
        _lastMovePointByPlayer.Clear();
        _bossSpawned = false;
        _bossDefeated = false;
        _inMonsterPhase = false;
        _shopOpenedBySkill = false;
        _skipLandingAfterBattle = false;
        ResetLandsAndEventsStateLocked();
        ResetCardsAndCountersStateLocked();
        ResetRelicsAndBuffsStateLocked();
        ResetBossAndModesStateLocked();
        ResetCangliStateLocked();
        ResetLibrary82016StateLocked();
        ResetHero307And308StateLocked();
    }

    private async Task ClearTurnTempBonusesLockedAsync(long playerId)
    {
        var actor = GetActor(playerId);
        var effects = new List<HeroAttrEffect>();
        if (!_challengedThisTurn.Remove(playerId) && actor?.Hero?.HeroId == 113 && actor.Hero.Hp > 0)
            ChangeFocus(actor, 1, effects);
        // CORE-03: 不在本人回合末提前移除 _ironGuard，保留至下回合初 1030201 到期或倒地。
        _charges.Remove(playerId);
        if (actor?.Hero != null)
        {
            FinishHeroAction(actor, effects);
            ClearNadisCoercionLocked(actor, effects);
        }
        bool hadMoveBonus = _turnMoveBonus.Remove(playerId);
        RemoveBuffByIdLocked(actor,2002501,effects);
        // 注意：_turnDoubleDice（21003 加急加快 / 30002 疾走）为「下一次移动生效一次」，仅在真正掷出双骰时消耗，不在回合结束时误清
        _turnFixedDice.Remove(playerId);
        _turnCardUsedCount.Remove(playerId);
        _turnUnstoppable.Remove(playerId);
        _lukaDice.Remove(playerId);
        _lukaForceDir.Remove(playerId);
        _supportFreeRoll.Remove(playerId);
        _turnExtraEvent.Remove(playerId);
        _hero119CdReducedThisTurn.Remove(playerId);

        if (actor?.Hero != null)
        {
            if (IsPveRoom && actor.Hero.CureNum > 0)
            {
                int lost = actor.Hero.CureNum - actor.Hero.CureNum / 2;
                AddCureStacksLocked(actor, -lost, effects);
                if (actor.Hero.HeroId == 112 && HasHeroBreak(actor, 11201))
                    await SpawnMiniSlimesAsync(actor, lost);
            }
            if (IsPveRoom && actor.Hero.HeroId == 125) ChangePrecisionLocked(actor, -1, effects);
            DecaySherryReasoningLocked(actor, effects);
            DecayCangliDrinkBuffsLocked(actor, effects);
            DecayHero307And308BuffsOnTurnEndLocked(actor, effects);

            if (_turnTempAtk.Remove(playerId, out int atkDelta) && atkDelta != 0)
            {
                actor.Hero.Attack = Math.Max(0, actor.Hero.Attack - atkDelta);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = playerId,
                    Atk = new HeroAtkChangeS2C { PlayerId = playerId, CurrAtk = actor.Hero.Attack }
                });
            }
            if (_turnTempDef.Remove(playerId, out int defDelta) && defDelta != 0)
            {
                actor.Hero.Defense = Math.Max(0, actor.Hero.Defense - defDelta);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = playerId,
                    Def = new HeroDefChangeS2C { PlayerId = playerId, CurrDef = actor.Hero.Defense }
                });
            }
            if (_mollyTurnDefDebtOffset.Remove(playerId, out int debtOffset) && debtOffset > 0 && _mollyOverloadActive.Contains(playerId))
            {
                _mollyOverloadDefDebt[playerId] = _mollyOverloadDefDebt.GetValueOrDefault(playerId) + debtOffset;
            }
            if (_turnCardDistBonus.Remove(playerId, out int distDelta) && distDelta != 0)
            {
                actor.Hero.CardDistance = Math.Max(0, actor.Hero.CardDistance - distDelta);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = playerId,
                    CardDistance = new CardDistanceChangeS2C { PlayerId = playerId, CurrDistance = actor.Hero.CardDistance }
                });
            }
            if (hadMoveBonus) AppendAddMoveSyncEffectLocked(actor, effects);

            // 娜蒂斯(116) 等技能生成的临时手牌：回合结束自动丢弃未打出的临时牌
            _tempHandCardUids.Remove(playerId, out var tempUids);
            if (actor.Hero.Cards.Count > 0)
            {
                int removed = 0;
                for (int i = actor.Hero.Cards.Count - 1; i >= 0; i--)
                {
                    if (actor.Hero.Cards[i].IsTemp || tempUids?.Contains(actor.Hero.Cards[i].UniqueId) == true)
                    {
                        actor.Hero.Cards.RemoveAt(i);
                        removed++;
                    }
                }
                if (removed > 0)
                {
                    effects.Add(BuildCardChangeEffect(playerId, actor.Hero));
                    Console.WriteLine($"[Card/Temp] {actor.Nick} 回合结束自动丢弃 {removed} 张临时卡牌");
                }
            }

            // 主播女孩(302) 发动「感情过量摄入」后，回合结束扣除 4 层 3021101
            if (_streamerConsumeLoveAtTurnEnd.Remove(playerId))
            {
                int curLove = _streamerLoveStacks.GetValueOrDefault(playerId, 0);
                SetStreamerLoveLocked(actor, Math.Max(0, curLove - 4), effects);
            }


            // 梅加斯(122) 被动 12211：回合结束时若存活且手牌少于 6 张，自动摸 1 张公共牌
            if (!IsMonsterActor(actor) && actor.Hero.HeroId == 122 && actor.Hero.Hp > 0 && actor.Hero.Cards.Count < 6)
            {
                DrawCardsIntoHero(actor.Hero, 1, null);
                effects.Add(BuildCardChangeEffect(playerId, actor.Hero));
                Console.WriteLine($"[Passive/122] {actor.Nick} 回合结束手牌不足 6 张，自动摸 1 张牌 (当前={actor.Hero.Cards.Count})");
            }
        }
        else
        {
            _turnTempAtk.Remove(playerId);
            _turnTempDef.Remove(playerId);
            _turnCardDistBonus.Remove(playerId);
        }

        if (effects.Count > 0 && Room != null && Room.State == Room.Types.State.Running)
        {
            await PushHeroAttrsLockedAsync(playerId, CauseOrigin.Types.source.Unknown, 0, effects);
        }
    }

    // ==================== 事件格（LandType.Event）弹窗与官方随机事件结算 ====================

    private int PickRandomEventId(int exclude = 0)
    {
        // SYS-15: 优先按官方 Map.MapPoolDict + Event.PeriodDict 精准隔离各图与各模式的事件池
        List<int> configuredPool = null;
        if (Room != null && _configs.Map != null && _configs.Event != null)
        {
            int periodId = 0;
            if (_configs.Map.MapPoolDict.TryGetValue(Room.MapId * 1000 + Room.MapType, out var mapPool) && mapPool.EventPool > 0)
            {
                periodId = mapPool.EventPool;
            }
            else if (_configs.Event.PeriodDict.ContainsKey(Room.MapId))
            {
                periodId = Room.MapId;
            }
            else if (_configs.Event.PeriodDict.ContainsKey(1000 + Room.MapType))
            {
                periodId = 1000 + Room.MapType;
            }
            if (periodId > 0 && _configs.Event.PeriodDict.TryGetValue(periodId, out var period) &&
                period.EventPeriodConfigureItems.Count > 0)
            {
                configuredPool = period.EventPeriodConfigureItems.Select(x => x.EventId).Distinct().ToList();
            }
        }

        int[] pveFallback =
        {
            30002, 30006, 30012, 30013, 30208, 30209, 30008, 30009, 30010,
            30014, 30019, 30201, 30202, 30203, 30204, 30205, 30206, 30207
        };
        int[] pvpFallback =
        {
            30001, 30002, 30003, 30005, 30006, 30007, 30008, 30009, 30010,
            30012, 30013, 30014, 30015, 30016, 30017, 30018, 30019, 30020, 30021
        };
        IEnumerable<int> pool = configuredPool != null && configuredPool.Count > 0
            ? configuredPool
            : (IsPveRoom ? pveFallback : pvpFallback);
        if (FindBonnie() != null) pool = pool.Append(IsPveRoom ? _investigationEvent : 12701);
        var valid = pool.Where(id => id != exclude && (_configs.Event == null || _configs.Event.InfoDict.ContainsKey(id))).Distinct().ToArray();
        return valid.Length > 0 ? valid[Random.Shared.Next(valid.Length)] : (exclude == 0 ? 30014 : 0);
    }

    /// <summary>
    /// 踩到事件格（LandType.Event）时调用：
    /// 人类玩家先推送 PredictAction(5053 TriggerEventC2S) 由客户端自动拉起，Bot 直接推送 TriggerEventS2C 弹出全员事件大卡！
    /// </summary>
    private async Task TriggerEventLandLockedAsync(Player player)
    {
        if (!player.IsBot)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.TriggerEventC2S, PlayerId = player.Id };
            await PushPredictActionLockedAsync(CmdIds.TriggerEventC2S, player.Id, sn, new TriggerEventC2S());
            return;
        }

        // Bot 踩事件格直接广播 TriggerEventS2C 弹出全员事件大卡，待动画播完后结算
        int evtId = PickRandomEventId();
        var s2c = BuildEventNoticeLocked(player.Id, evtId);
        Console.WriteLine($"[Event] {player.Nick} 踩事件格，触发全员事件 {evtId}({_configs.GetEventName(evtId)})");
        await _sink.SendPushAsync(CmdIds.TriggerEventS2C, s2c);
        _ = RunDelayedAsync(2400, () => ResolveRandomEventAndEndTurnAsync(player.Id, evtId));
    }

    public async Task HandleTriggerEventAsync(long upSn, TriggerEventC2S req, long playerId)
    {
        int evtId;
        await _gate.WaitAsync();
        try
        {
            if (Room?.State != Room.Types.State.Running || _pending?.CmdId != CmdIds.TriggerEventC2S
                || _pending.PlayerId != playerId || (upSn != 0 && req.Info?.Sn != _pending.Sn))
            {
                await _sink.RetryActionAsync(CmdIds.TriggerEventS2C, upSn, new TriggerEventS2C { PlayerId = playerId });
                return;
            }
            _pending = null;
            evtId = PickRandomEventId();
            var s2c = BuildEventNoticeLocked(playerId, evtId);
            Console.WriteLine($"[Event] {GetPlayer(playerId)?.Nick} 踩事件格，弹出全员事件卡 {evtId}({_configs.GetEventName(evtId)})");
            await _sink.SendAckAsync(CmdIds.TriggerEventS2C, upSn, s2c);
        }
        finally { _gate.Release(); }

        // 等待客户端 LandEventWindow.RefreshEventData 播放完事件翻牌大动画后再推送全员属性结算并结束回合
        _ = RunDelayedAsync(2400, () => ResolveRandomEventAndEndTurnAsync(playerId, evtId));
    }

    private Task ResolveRandomEventAndEndTurnAsync(long triggerPlayerId, int eventId)
        => ResolveEventAsync(triggerPlayerId, eventId, resumeSkill: false);

    private async Task ResolveEventAsync(long triggerPlayerId, int eventId, bool resumeSkill)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;
            var triggerPlayer = GetPlayer(triggerPlayerId) ?? Room.Players.FirstOrDefault();
            var effects = new List<HeroAttrEffect>();
            int handLimit = DealLimit(Room.MapType);
            var alivePlayers = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();

            switch (eventId)
            {
                case 30001: // 平均分配：首富和最穷均分星币（并列极值随机抽取）
                    if (Room.Players.Count >= 2)
                    {
                        int maxG = Room.Players.Max(p => p.Hero.Gold);
                        int minG = Room.Players.Min(p => p.Hero.Gold);
                        var richList = Room.Players.Where(p => p.Hero.Gold == maxG).ToList();
                        var poorList = Room.Players.Where(p => p.Hero.Gold == minG).ToList();
                        var rich = richList[Random.Shared.Next(richList.Count)];
                        var poorCandidates = poorList.Where(p => p.Id != rich.Id).ToList();
                        var poor = poorCandidates.Count > 0 ? poorCandidates[Random.Shared.Next(poorCandidates.Count)] : rich;
                        if (rich.Id != poor.Id)
                        {
                            int avg = (rich.Hero.Gold + poor.Hero.Gold) / 2;
                            int rOri = rich.Hero.Gold, pOri = poor.Hero.Gold;
                            rich.Hero.Gold = avg;
                            poor.Hero.Gold = avg;
                            effects.Add(new HeroAttrEffect { PlayerId = rich.Id, Gold = new HeroGoldChangeS2C { PlayerId = rich.Id, ChangeGold = avg - rOri, OriGold = rOri, CurrGold = avg } });
                            effects.Add(new HeroAttrEffect { PlayerId = poor.Id, Gold = new HeroGoldChangeS2C { PlayerId = poor.Id, ChangeGold = avg - pOri, OriGold = pOri, CurrGold = avg } });
                        }
                    }
                    break;

                case 30002: // 疾走：所有角色下一次移动投 2 个骰子
                    foreach (var p in alivePlayers) SetDoubleDice(p, true, effects);
                    break;

                case 30003: // 慷慨解囊：星币最多的角色失去 5 星币（并列随机抽取）
                {
                    int maxG = Room.Players.Max(p => p.Hero.Gold);
                    var richest = Room.Players.Where(p => p.Hero.Gold == maxG).ToList();
                    var rich = richest[Random.Shared.Next(richest.Count)];
                    int ori = rich.Hero.Gold;
                    rich.Hero.Gold = Math.Max(0, ori - 5);
                    effects.Add(new HeroAttrEffect { PlayerId = rich.Id, Gold = new HeroGoldChangeS2C { PlayerId = rich.Id, ChangeGold = rich.Hero.Gold - ori, OriGold = ori, CurrGold = rich.Hero.Gold } });
                    break;
                }

                case 30007: // 全民刮彩：所有存活角色各获得 1 张随机未持有的彩票号码并叠加奖池
                {
                    int limit = _configs.GetGlobalInt("GAME_LAND_LOTTERY_NUMB_LIMIT", 12);
                    int addPerTicket = GetLotteryAddGold();
                    foreach (var p in alivePlayers)
                    {
                        var avail = Enumerable.Range(1, limit).Where(n => !p.Hero.Lotterys.GetValueOrDefault(n)).ToList();
                        if (avail.Count == 0) continue;
                        int pick = avail[Random.Shared.Next(avail.Count)];
                        p.Hero.Lotterys[pick] = true;
                        _lotteryPoolGold += addPerTicket;
                        _lotteryTotalTickets++;
                        var lc = new HeroLotteryChangeS2C { PlayerId = p.Id };
                        lc.Lotterys[pick] = true;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Lottery = lc });
                    }
                    break;
                }

                case 30015: // 集中隔离：所有存活角色传送到医院格
                {
                    var hospitals = _board.Nodes.Values.Where(n => n.LandType == (int)LandType.Hospital).ToList();
                    if (hospitals.Count > 0)
                    {
                        foreach (var p in alivePlayers)
                        {
                            var hosp = hospitals[Random.Shared.Next(hospitals.Count)];
                            var (fronts, back) = _board.GetInitialDirection(hosp);
                            p.Hero.NodeId = hosp.Id;
                            p.Hero.BackNodeId = back;
                            p.Hero.FrontNodeIds.Clear();
                            p.Hero.FrontNodeIds.AddRange(fronts);
                            effects.Add(new HeroAttrEffect { PlayerId = p.Id, Place = new HeroPlaceChangeS2C { PlayerId = p.Id, Place = BuildHeroPlace(p.Hero) } });
                        }
                    }
                    break;
                }

                case 30016: // 导电危机：地图随机 2 个区域出现雷云，每轮开始对 2 格内所有角色造成随星币递增的伤害
                {
                    var cloudNodes = _board.Nodes.Values
                        .Where(n => n.LandType != (int)LandType.Born)
                        .OrderBy(_ => Random.Shared.Next())
                        .Take(2)
                        .Select(n => n.Id)
                        .ToList();
                    _thunderCloudNodes.Clear();
                    _thunderCloudRoundsLeft = 5;
                    foreach (int cn in cloudNodes)
                    {
                        _thunderCloudNodes.Add(cn);
                        if (!Room.LandBuffs.TryGetValue(cn, out var arr)) Room.LandBuffs[cn] = arr = new BuffArray();
                        var cb = CreateBuff(200301, 5, 1, buff_source.Types.source.Summon, 2003);
                        cb.NodeId = cn;
                        cb.BuffIndex = ++_landBuffIndexCounter;
                        cb.Chain.Add(cb.Source.Clone());
                        arr.Buffs[cb.UniqueId] = cb;
                        await BroadcastLandBuffNodeLockedAsync(cn);
                    }
                    break;
                }

                case 30017: // 雷区：所有存活角色脚底放置一个 2004 陷阱（停留受 3 点伤害）
                    foreach (var p in alivePlayers)
                    {
                        await PlaceLandTrapLockedAsync(p.Hero.NodeId, 2004, triggerPlayerId);
                    }
                    break;

                case 30018: // 口袋漏了：所有存活角色挂 3001801，下次移动后掉落等同于移动步数的星币(2200)
                    foreach (var p in alivePlayers)
                    {
                        GrantEventStatusLocked(p, 30018, 0, effects);
                    }
                    break;

                case 30020: // 人人平等：所有存活角色生命值变为 1，下次受到伤害 -10（3002001）
                    foreach (var p in alivePlayers)
                    {
                        int oriHp = p.Hero.Hp;
                        if (oriHp != 1)
                        {
                            p.Hero.Hp = 1;
                            effects.Add(new HeroAttrEffect
                            {
                                PlayerId = p.Id,
                                Hp = new HeroHpChangeS2C { PlayerId = p.Id, ChangeHp = 1 - oriHp, OriHp = oriHp, CurrHp = 1, RealChangeHp = 1 - oriHp, RealHp = 1, MaxHp = p.Hero.MaxHp }
                            });
                        }
                        GrantEventStatusLocked(p, 30020, 0, effects);
                    }
                    break;

                case 30021: // 手牌转移：每名存活角色获得上一行动顺位角色的手牌
                    if (alivePlayers.Count >= 2)
                    {
                        var snapshots = alivePlayers.Select(p => p.Hero.Cards.Select(c => c.Clone()).ToList()).ToList();
                        for (int i = 0; i < alivePlayers.Count; i++)
                        {
                            int prevIdx = (i - 1 + alivePlayers.Count) % alivePlayers.Count;
                            var target = alivePlayers[i];
                            target.Hero.Cards.Clear();
                            foreach (var c in snapshots[prevIdx])
                            {
                                target.Hero.Cards.Add(c);
                            }
                            effects.Add(BuildCardChangeEffect(target.Id, target.Hero));
                            QueueHandLimitCheck(target);
                        }
                    }
                    break;

                case 30207: // 失控的糖果皮纳塔：随机地块生成 1 只糖果皮纳塔(1040)
                    if (IsPveRoom) await SpawnMonstersBatchLockedAsync(new List<(int, int)> { (1040, 1) }, "事件30207");
                    break;

                case 30005: // 服务器BUG：随机交换所有存活角色位置
                    if (alivePlayers.Count >= 2)
                    {
                        var nodes = alivePlayers.Select(p => p.Hero.NodeId).ToList();
                        // 简单循环右移确保每个人都换位
                        for (int i = 0; i < alivePlayers.Count; i++)
                        {
                            int newNodeId = nodes[(i + 1) % nodes.Count];
                            var p = alivePlayers[i];
                            p.Hero.NodeId = newNodeId;
                            var node = _board.GetNode(newNodeId);
                            var (fronts, back) = _board.GetInitialDirection(node);
                            p.Hero.BackNodeId = back;
                            p.Hero.FrontNodeIds.Clear();
                            p.Hero.FrontNodeIds.AddRange(fronts);
                            effects.Add(new HeroAttrEffect { PlayerId = p.Id, Place = new HeroPlaceChangeS2C { PlayerId = p.Id, Place = BuildHeroPlace(p.Hero) } });
                        }
                    }
                    break;

                case 30008: // 天使降临：所有角色恢复 2 点生命值
                    foreach (var p in alivePlayers)
                    {
                        HealWithOverflowLocked(p, 2, effects);
                    }
                    break;

                case 30009: // 天崩地裂：所有角色受到 2 点伤害
                    foreach (var p in alivePlayers)
                    {
                        DealEventDamageLocked(p, 2, effects);
                    }
                    break;

                case 30010: // 手牌抹X：所有角色丢弃 1 张手牌
                    foreach (var p in Room.Players)
                    {
                        if (p.Hero.Cards.Count > 0)
                        {
                            DiscardRandomCard(p, effects);
                            effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        }
                    }
                    break;

                case 30014: // 天降之物：所有存活角色获得 3 星币和 1 张公共牌（允许超上限入手）
                    foreach (var p in alivePlayers)
                    {
                        int ori = p.Hero.Gold;
                        p.Hero.Gold += 3;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 3, OriGold = ori, CurrGold = p.Hero.Gold } });
                        DrawCardsAllowOverflowLocked(p, 1);
                        NormalizeHeroCards(p.Hero);
                        effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        QueueHandLimitCheck(p);
                    }
                    break;

                case 30019: // 战斗，爽！：所有角色获得 1 张 攻击(特大) (10005)（允许超上限入手）
                    foreach (var p in alivePlayers)
                    {
                        p.Hero.Cards.Add(TakeNamedPublicCard(p.Hero, 10005));
                        NormalizeHeroCards(p.Hero);
                        effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        QueueHandLimitCheck(p);
                    }
                    break;

                case 30201: // 雷暴将至：进度+1，所有人获得 1 张公共牌（允许超上限入手）
                    foreach (var p in alivePlayers)
                    {
                        DrawCardsAllowOverflowLocked(p, 1);
                        NormalizeHeroCards(p.Hero);
                        effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        QueueHandLimitCheck(p);
                    }
                    if (IsPveRoom) await AdvancePveProgressLockedAsync(1);
                    break;

                case 12701:
                    if (!IsPveRoom) foreach (var p in alivePlayers) AddMarkStacksLocked(p, 2, effects);
                    break;

                case 12702:
                case 12703:
                case 12704:
                case 12705:
                    if (IsPveRoom) ApplyInvestigationLocked(eventId, triggerPlayer, effects);
                    break;

                case 30208:
                    if (triggerPlayer?.Hero?.Hp > 0) GrantEventStatusLocked(triggerPlayer, 30208, 3, effects);
                    break;

                case 30006:
                case 30012:
                case 30013:
                case 30202:
                    ApplyGroupEventLocked(eventId, alivePlayers, effects);
                    break;

                case 30209: // 筹码大甩卖包含倒地玩家（官服录像实锤）
                    ApplyGroupEventLocked(eventId, Room.Players.Where(p => p.Hero != null).ToList(), effects);
                    break;

                case 30203: // 小浣熊繁殖季：随机地块生成 2 只小偷 (1001)
                    if (IsPveRoom) await SpawnMonstersBatchLockedAsync(new List<(int, int)> { (1001, 2) }, "事件30203");
                    break;

                case 30204: // 海盗偷袭：随机地块生成 2 只海盗鲨鱼 (1002)
                    if (IsPveRoom) await SpawnMonstersBatchLockedAsync(new List<(int, int)> { (1002, 2) }, "事件30204");
                    break;

                case 30205: // 天降神兵：进度-1
                    if (IsPveRoom && Room.GameProgress > 0)
                    {
                        Room.GameProgress = Math.Max(0, Room.GameProgress - 1);
                        await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C { Progress = Room.GameProgress, MaxProgress = Room.GameMaxProgress });
                    }
                    break;

                case 30206: // 取长补短：生命值最低的角色回 4 血，生命值最高的角色受 4 伤（并列随机抽取）
                    if (alivePlayers.Count >= 2)
                    {
                        int minHp = alivePlayers.Min(p => p.Hero.Hp);
                        int maxHp = alivePlayers.Max(p => p.Hero.Hp);
                        var lowList = alivePlayers.Where(p => p.Hero.Hp == minHp).ToList();
                        var highList = alivePlayers.Where(p => p.Hero.Hp == maxHp).ToList();
                        var low = lowList[Random.Shared.Next(lowList.Count)];
                        var highCandidates = highList.Where(p => p.Id != low.Id).ToList();
                        var high = highCandidates.Count > 0 ? highCandidates[Random.Shared.Next(highCandidates.Count)] : low;
                        HealWithOverflowLocked(low, 4, effects);
                        if (high.Id != low.Id)
                        {
                            DealEventDamageLocked(high, 4, effects);
                        }
                    }
                    break;
            }

            GrantEventPages(effects);

            // 芬妮被动：触发事件后获得 3 星币
            if (triggerPlayer?.Hero != null && triggerPlayer.Hero.HeroId == 102)
            {
                int ori = triggerPlayer.Hero.Gold;
                triggerPlayer.Hero.Gold += 3;
                effects.Add(new HeroAttrEffect { PlayerId = triggerPlayer.Id, Gold = new HeroGoldChangeS2C { PlayerId = triggerPlayer.Id, ChangeGold = 3, OriGold = ori, CurrGold = triggerPlayer.Hero.Gold } });
            }

            if (effects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(triggerPlayerId, CauseOrigin.Types.source.Event, eventId, effects);
            }

            async Task ContinueEventAsync()
            {
                if (Room.State != Room.Types.State.Running || await CheckVictoryLockedAsync()) return;
                if (resumeSkill && triggerPlayer?.Hero?.Hp > 0)
                    await PromptCardsOrDiceLockedAsync(triggerPlayer, afterSkill: true);
                else await EndCurrentTurnLockedAsync();
            }
            await ResolvePendingHandLimitsAsync(ContinueEventAsync);
        }
        finally { _gate.Release(); }
    }

    // ==================== 疾行格自动再掷骰 (5043/5044) ====================

    private async Task TriggerMoveAgainLandLockedAsync(Player player, bool fromLand = true)
    {
        if (player?.Hero == null || Room == null || Room.State != Room.Types.State.Running)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        // 茉莉(117) PVE 潜能突破 11701：停留在疾行地块后，主动技能冷却时间 -2
        if (fromLand && IsPveRoom && !IsMonsterActor(player) && player.Hero.HeroId == 117 && HasHeroBreak(player, 11701))
        {
            var cdEffects = new List<HeroAttrEffect>();
            ReduceHeroSkillCdLocked(player, 2, cdEffects);
            if (cdEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, 11712, cdEffects);
                Console.WriteLine($"[Break/117] {player.Nick} 停留在疾行格，主动技能冷却 -2");
            }
        }

        if (!player.IsBot)
        {
            // 官方协议：推送 PredictAction(5043 MoveAgainC2S)，客户端 ActionLogic.DealMoveAgain 自动发包再投骰子，无需玩家手动点移动！
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.MoveAgainC2S, PlayerId = player.Id };
            await PushPredictActionLockedAsync(CmdIds.MoveAgainC2S, player.Id, sn, new MoveAgainC2S());
            return;
        }

        // Bot 踩中疾行格：自动广播 MoveAgainS2C 并延时前进（包含本回合/持续移速加成）
        int dice = RollMovementDie();
        int moveBonus = await ConsumeMoveBonusAsync(player);
        int movePt = Math.Max(1, dice + moveBonus);
        player.Hero.MovePoint = movePt;
        _currentMoveRemaining = movePt;
        Console.WriteLine($"[Land/MoveAgain] {player.Nick} 踩中疾行格，自动再掷出 {dice}{(moveBonus != 0 ? $" + 移速加成({moveBonus})" : "")} = {movePt} 步");
        await _sink.SendPushAsync(CmdIds.MoveAgainS2C, new MoveAgainS2C { PlayerId = player.Id, MovePoint = movePt });
        await GrantDiceCardsAsync(player, new[] { dice });
        await OnPlayerMoveDiceRolledLockedAsync(player, movePt);
        var pRef = player;
        _ = RunDelayedAsync(450, async () =>
        {
            await _gate.WaitAsync();
            try
            {
                if (Room == null || Room.State != Room.Types.State.Running) return;
                await AdvanceMovementAfterDiceLockedAsync(pRef);
            }
            finally { _gate.Release(); }
        });
    }

    public Task HandleMoveAgainAsync(long upSn, MoveAgainC2S req, long playerId)
        => ResolveMoveAgainInputAsync(upSn, req, playerId, null);

    private async Task ResolveMoveAgainInputAsync(long upSn, MoveAgainC2S req, long playerId, long? ticket)
    {
        Player playerRef = null;
        await _gate.WaitAsync();
        try
        {
            if (ticket.HasValue && _pending?.Sn != ticket.Value) return;
            var player = Room == null ? null : GetPlayer(playerId);
            if (!CurrentWalker(player) || _pending?.CmdId != CmdIds.MoveAgainC2S || _pending.PlayerId != playerId)
            {
                if (upSn != 0) await _sink.SendAckAsync(CmdIds.MoveAgainS2C, upSn, new MoveAgainS2C { PlayerId = playerId }, 1);
                return;
            }
            _pending = null;
            playerRef = player;
            int dice = (_sink is not OfflineServer.Net.HostedRoom && req.DevPoint >= 1 && req.DevPoint <= 6) ? req.DevPoint : RollMovementDie();
            int moveBonus = await ConsumeMoveBonusAsync(player);
            int movePt = Math.Max(1, dice + moveBonus);
            if (IsPveRoom && !player.IsBot)
            {
                ClearMovePreview();
                _freeMoveSeat = null;
            }
            player.Hero.MovePoint = movePt;
            _currentMoveRemaining = movePt;

            Console.WriteLine($"[Land/MoveAgain] {player.Nick} 疾行自动再投骰子 = {dice}{(moveBonus != 0 ? $" + 移速加成({moveBonus})" : "")} (总步数={movePt})");
            var reroll = new MoveAgainS2C { PlayerId = player.Id, MovePoint = movePt };
            if (ticket.HasValue) await _sink.SendPushAsync(CmdIds.MoveAgainS2C, reroll);
            else await _sink.SendAckAsync(CmdIds.MoveAgainS2C, upSn, reroll);
            await GrantDiceCardsAsync(player, new[] { dice });
            await OnPlayerMoveDiceRolledLockedAsync(player, movePt);
        }
        finally { _gate.Release(); }

        // 客户端串行队列会先完整播完 MoveAgainS2C 再掷骰动画再消费后续 MoveS2C，无需额外长等待
        if (playerRef != null)
        {
            _ = RunDelayedAsync(150, async () =>
            {
                await _gate.WaitAsync();
                try
                {
                    if (!CurrentWalker(playerRef) || _currentMoveRemaining <= 0) return;
                    await AdvanceMovementAfterDiceLockedAsync(playerRef);
                }
                finally { _gate.Release(); }
            });
        }
    }

    // ==================== 筹码商店 (5249) + 筹码三选一 (5211) + 真实属性加成 ====================

    private const int MaxUseCardNumCap = 9;

    private int GetPlayerUseCardMaxNum(Player player)
    {
        int baseWithTerms = GetTerm60011UseCardBonusLocked(_configs.GetBaseUseCardMaxNum(Room?.MapType ?? 1));
        int total = baseWithTerms
            + GetRelicExtraUseCardMaxLocked(player)
            + GetLibrary82016ExtraUseCardMaxLocked(player)
            + GetHero308ExtraUseCardMaxLocked(player)
            + GetAsymmetricalGuardExtraUseCardLocked(player)
            + GetLuckyStarExtraUseCardLocked(player);
        return Math.Min(MaxUseCardNumCap, total);
    }

    private int GetRelicMoveBonus(Player player)
    {
        int bonus = GetRelicTotalMoveBonusLocked(player);
        // 严格按官方 PVENurturance + STRPVENurturance 累计当前已达星级的永久移速加成
        if (IsPveRoom && player?.Hero != null && player.Hero.Lv > 0)
        {
            int pveLv = player.Hero.PveHeroStrengthen?.Level ?? 0;
            var nurtProfile = _configs.GetHeroPveNurturanceProfile(player.Hero.HeroId, pveLv);
            for (int star = 1; star <= player.Hero.Lv; star++)
            {
                if (nurtProfile.StarBonuses.TryGetValue(star, out var sb))
                {
                    bonus += sb.MoveSpeed;
                }
            }
        }
        return bonus;
    }

    private int GetRelicCardDamageBonus(Player player, Player target = null) => GetRelicEffectCardDamageBonusLocked(player, target);

    private bool _currentRelicForUpgradeStar; // 当前筹码三选一是否由升星触发

    private async Task TriggerRelicLandLockedAsync(Player player)
    {
        if (player?.Hero == null || Room == null || Room.State != Room.Types.State.Running)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        int price = RelicPriceLocked(player);
        if (!player.IsBot && HasAvailableRelicLocked(player.Hero))
        {
            // 官方筹码商店弹窗：PredictAction(5249 BuyRelicC2S)，RelicGold 为实付价，Discount < 0 控制打折角标，保留 DivinationGold=5
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.BuyRelicC2S, PlayerId = player.Id };
            int discount = -GetRelicSaleDiscountLocked(player.Id);
            Console.WriteLine($"[RelicShop] 为 {player.Nick} 打开筹码商店 (单价={price}星币, 折扣={discount}, 剩余步数={_currentMoveRemaining})");
            await PushPredictActionLockedAsync(CmdIds.BuyRelicC2S, player.Id, sn, new BuyRelicC2S
            {
                RelicGold = price,
                Discount = discount,
                DivinationGold = 5
            });
            return;
        }

        // Bot 经过/停留筹码格：钱够自动买 1 个筹码并生效
        if (player.IsBot && player.Hero.Gold >= price)
        {
            var offers = PickRelicOffers(player, 3);
            if (offers.Count > 0)
            {
                int ori = player.Hero.Gold;
                player.Hero.Gold -= price;
                RecordRelicPurchase(player);
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, player.Hero.NodeId, new[]
                {
                    new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -price, OriGold = ori, CurrGold = player.Hero.Gold } }
                });
                await GrantAndApplyRelicLockedAsync(player, ChooseBotRelic(player, offers));
            }
        }

        if (_currentMoveRemaining > 0)
            await AdvanceMovementAfterDiceLockedAsync(player);
        else
            await EndCurrentTurnLockedAsync();
    }

    public async Task HandleBuyRelicAsync(long upSn, BuyRelicC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            var hero = player?.Hero;
            if (Room == null || Room.State != Room.Types.State.Running || hero == null ||
                _pending?.CmdId != CmdIds.BuyRelicC2S || _pending.PlayerId != playerId ||
                (req.Info?.Sn is > 0 && req.Info.Sn != _pending.Sn))
            {
                await _sink.SendAckAsync(CmdIds.BuyRelicS2C, upSn, new BuyRelicS2C { PlayerId = playerId, Select = 0, Exit = true });
                return;
            }

            int price = RelicPriceLocked(player);
            // 先确定能发放的候选，空池时不扣星币，也不消耗折扣。
            var offers = req.Select == 2 && hero.Gold >= price ? PickRelicOffers(player, 3) : null;
            bool wantsBuy = offers is { Count: > 0 };
            await _sink.SendAckAsync(CmdIds.BuyRelicS2C, upSn, new BuyRelicS2C
            {
                PlayerId = playerId,
                Select = wantsBuy ? 2 : 0,
                Exit = !wantsBuy
            });

            if (!wantsBuy)
            {
                _pending = null;
                Console.WriteLine($"[RelicShop] {player.Nick} 离开筹码商店，剩余步数={_currentMoveRemaining}");
                if (_currentMoveRemaining > 0)
                    await AdvanceMovementAfterDiceLockedAsync(player);
                else
                    await EndCurrentTurnLockedAsync();
                return;
            }

            // 扣除星币并立即弹出 5211 SelectRelicC2S 三选一筹码界面！
            int oriGold = hero.Gold;
            hero.Gold -= price;
            RecordRelicPurchase(player);
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, hero.NodeId, new[]
            {
                new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -price, OriGold = oriGold, CurrGold = hero.Gold } }
            });

            await PushRelicSelectionPromptLockedAsync(player, prepared: offers);
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> PushRelicSelectionPromptLockedAsync(Player player, bool forUpgradeStar = false,
        HashSet<int> excludeIds = null, List<int> prepared = null)
    {
        _currentRelicOffers = prepared ?? PickRelicOffers(player, 3, forUpgradeStar, excludeIds);
        if (_currentRelicOffers.Count == 0) return false;
        _currentRelicForUpgradeStar = forUpgradeStar;
        long sn = NextSn();
        int displayLv = CurrentRelicTier(player);
        var data = new SelectRelicC2S { Lv = displayLv, SupLv = _loopSelection == player.Id ? 0 : displayLv };
        data.Relics.AddRange(_currentRelicOffers);
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.SelectRelicC2S, PlayerId = player.Id };
        string detail = string.Join(", ", _currentRelicOffers.Select(id =>
        {
            if (_configs.Relic?.InfoDict.TryGetValue(id, out var ri) == true)
                return $"{id}({ri.RelicQualityType}/{ri.KeyWordType})";
            return id.ToString();
        }));
        Console.WriteLine($"[Relic] 为 {player.Nick} 弹出筹码三选一(来源={(forUpgradeStar ? "升星" : _loopSelection == player.Id ? "回合奖励" : "商店")}, 档位={displayLv}星): [{detail}] (剩余刷新={player.Hero.ReRollNum})");
        await PushPredictActionLockedAsync(CmdIds.SelectRelicC2S, player.Id, sn, data);
        return true;
    }

    public async Task HandleSelectRelicAsync(long upSn, SelectRelicC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (_missionChoices.Count != 0)
            {
                await ResolveMissionChoiceAsync(upSn, req, playerId);
                return;
            }
            var player = GetPlayer(playerId);
            var hero = player?.Hero;
            if (Room == null || Room.State != Room.Types.State.Running || hero == null || _pending?.CmdId != CmdIds.SelectRelicC2S || _pending.PlayerId != playerId || _currentRelicOffers.Count == 0)
            {
                await _sink.SendAckAsync(CmdIds.SelectRelicS2C, upSn, new SelectRelicS2C { PlayerId = playerId, RelicId = 0, IsReroll = false });
                return;
            }

            if ((req.Info?.Sn is > 0 && req.Info.Sn != _pending.Sn) ||
                (req.Relics.Count > 0 && !req.Relics.SequenceEqual(_currentRelicOffers)) ||
                (req.IsReroll ? hero.ReRollNum <= 0 : req.Idx < 0 || req.Idx >= _currentRelicOffers.Count))
            {
                await _sink.RetryActionAsync(CmdIds.SelectRelicS2C, upSn, new SelectRelicS2C { PlayerId = playerId });
                return;
            }
            // 弹窗期间若池子已耗尽，按不领取结算，保留刷新次数并恢复原流程。
            if (!HasAvailableRelicLocked(hero))
            {
                _currentRelicOffers.Clear();
                await _sink.SendAckAsync(CmdIds.SelectRelicS2C, upSn, new SelectRelicS2C { PlayerId = playerId });
                await ResumeAfterRelicChoiceLockedAsync(player, 0);
                return;
            }

            // 刷新三选一筹码（排除本批刚展示过的 3 个筹码，避免刷新出重复项）
            if (req.IsReroll && hero.ReRollNum > 0)
            {
                var prevOffers = new HashSet<int>(_currentRelicOffers);
                hero.ReRollNum--;
                await _sink.SendAckAsync(CmdIds.SelectRelicS2C, upSn, new SelectRelicS2C
                {
                    PlayerId = playerId,
                    RelicId = 0,
                    IsReroll = true
                });
                await PushHeroAttrsLockedAsync(playerId, CauseOrigin.Types.source.Unknown, 0, new[]
                {
                    new HeroAttrEffect
                    {
                        PlayerId = playerId,
                        Reroll = new HeroReRollChangeS2C { PlayerId = playerId, ReRollNum = hero.ReRollNum }
                    }
                });
                if (!await PushRelicSelectionPromptLockedAsync(player, _currentRelicForUpgradeStar, prevOffers))
                    await ResumeAfterRelicChoiceLockedAsync(player, 0);
                return;
            }

            int picked = (req.Idx >= 0 && req.Idx < _currentRelicOffers.Count)
                ? _currentRelicOffers[req.Idx]
                : _currentRelicOffers[0];
            _currentRelicOffers.Clear();

            await _sink.SendAckAsync(CmdIds.SelectRelicS2C, upSn, new SelectRelicS2C
            {
                PlayerId = playerId,
                RelicId = picked,
                IsReroll = false
            });

            if (picked > 0)
            {
                await GrantAndApplyRelicLockedAsync(player, picked);
            }

            await ResumeAfterRelicChoiceLockedAsync(player, picked);
        }
        finally { _gate.Release(); }
    }

    private async Task ResumeAfterRelicChoiceLockedAsync(Player player, int picked)
    {
        _pending = null;
        if (await CheckVictoryLockedAsync()) return;

        if (_stockSelection == player.Id)
        {
            _stockSelection = null;
            if (player.Hero.Hp > 0 &&
                await ResolveHandOverflowAsync(player, () => EndTurnWithDropsAsync(true))) return;
            await EndTurnWithDropsAsync(true);
            return;
        }
        if (_loopSelection == player.Id)
        {
            _loopSelection = null;
            await PromptAfterTurnEffectsAsync(player);
            return;
        }

        if (await TryHandleLibrary82016PostSelectRelicLockedAsync(player, picked)) return;

        // 若是路过筹码格触发且还有剩余步数，立即继续走完剩下的步数！
        if (_currentMoveRemaining > 0)
            await AdvanceMovementAfterDiceLockedAsync(player);
        else
            await EndCurrentTurnLockedAsync();
    }

    private async Task GrantAndApplyRelicLockedAsync(Player player, int relicId)
    {
        var hero = player?.Hero;
        if (hero == null || relicId <= 0) return;

        hero.SelectRelics[relicId] = true;

        // 1. 广播 SyncRelicsS2C (1112)，更新左下角「查看筹码」列表
        await SyncChipListAsync(player);

        // 2. 全量 93 筹码获取即时效果引擎（含属性/射程/出牌上限/层数/刷新次数/抽牌等）
        var effects = new List<HeroAttrEffect>();
        ApplyFullRelicAcquireLocked(player, relicId, effects);

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, relicId, effects);
        }
        Console.WriteLine($"[Relic] {player.Nick} 获得筹码 {relicId}（总持有={hero.SelectRelics.Count}，射程加成={hero.CardDistance}，出牌上限={hero.UseCardMaxNum}）");
    }
}
