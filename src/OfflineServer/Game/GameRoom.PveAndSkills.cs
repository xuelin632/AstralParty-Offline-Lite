using System;
using System.Collections.Generic;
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
    private long _nextMonsterEntityId = 200001;
    private long _nextBuffUid = 1;
    private int _monsterIndexSeq = 1;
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
    private readonly Dictionary<long, bool> _turnDoubleDice = new();
    private readonly Dictionary<long, int> _turnFixedDice = new();
    private readonly Dictionary<long, int> _turnTempAtk = new();
    private readonly Dictionary<long, int> _turnTempDef = new();
    private readonly Dictionary<long, int> _turnCardUsedCount = new();
    private readonly Dictionary<long, int> _turnDamageShield = new();
    private readonly Dictionary<long, int> _turnCardDistBonus = new();
    private readonly HashSet<long> _turnUnstoppable = new();
    private readonly HashSet<long> _turnExtraEvent = new();
    private readonly Dictionary<long, int> _vulnerableTargets = new(); // 易伤 (+1 受伤，蓝海晴/狂暴共用)
    private readonly HashSet<int> _triggeredProgressEvents = new();    // 已触发的 PVE 进度条事件 ID
    private readonly Dictionary<long, (int RemainingRounds, int HealPerTurn)> _poisonHealHot = new(); // 20006 以毒攻毒
    private readonly Dictionary<long, (int RemainingRounds, int DmgPerTurn, long OwnerId)> _expiredBentoDot = new(); // 20019 过期便当
    private readonly List<(long A, long B, int RemainingRounds)> _soulLinks = new(); // 20007 灵魂链接
    private readonly Dictionary<long, List<(int DeltaAtk, int DeltaDef, int RemainingRounds)>> _timedStatBuffs = new(); // 多回合攻防增益（狂暴/王之力/岿然不动）
    private readonly HashSet<long> _madnessNextAttack = new(); // 20020 丧心病狂
    private long _bombHolderPlayerId; // 20021 传递炸弹持有者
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

    private bool HasHeroBreak(Player player, int breakId)
        => player?.Hero?.PveHeroStrengthen?.Talent?.Contains(breakId) == true;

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
        return _turnMoveBonus.GetValueOrDefault(player.Id)
            + _padmanRolls.GetValueOrDefault(player.Id).Move
            + overload
            + GetRelicMoveBonus(player)
            + GetLibrary82016ExtraMoveBonusLocked(player)
            + GetHero308WisdomMoveBonusLocked(player);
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
        if (IsPveRoom && hero.HeroId == 305 && finalMovePoint >= 6) AddEdgeGold(player, 1, effects);
        if (RemoveBuffByIdLocked(player, 3051302, effects)) AppendAddMoveSyncEffectLocked(player, effects);
        if (RemoveBuffByIdLocked(player, 5008802, effects)) AppendAddMoveSyncEffectLocked(player, effects);
        OnRelicRollLocked(player, finalMovePoint, effects);
        int causeSkillId = 0;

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
            causeSkillId = IsPveRoom ? 11712 : 11711;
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
                    hero.Defense += 2;
                    _turnTempDef[player.Id] = _turnTempDef.GetValueOrDefault(player.Id) + 2;
                    effects.Add(new HeroAttrEffect { PlayerId = player.Id, Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense } });
                    Console.WriteLine($"[Break/117] {player.Nick} 移动点数={finalMovePoint}(<10)，本回合防御力 +2 -> {hero.Defense}");
                }
            }

            if (finalMovePoint > 0)
            {
                int acc = _mollyMoveChargePoints.GetValueOrDefault(player.Id, 0) + finalMovePoint;
                int atkGain = 0;
                int defGain = 0;
                while (acc >= 13)
                {
                    acc -= 13;
                    int trig = _mollyChargeTriggerCount.GetValueOrDefault(player.Id, 0);
                    _mollyChargeTriggerCount[player.Id] = trig + 1;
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
                }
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

        var existing = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1150101);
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
                var buff = CreateBuff(1150101, 0, clamped, buff_source.Types.source.Skill, 11511);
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

    private bool IsMonsterActor(Player actor) => actor != null && actor.Id >= 200000;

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
        Room.MonsterAtkAdd = 0;
        Room.MonsterDefAdd = 0;
        _libPendingDeathProgressDelta = 0;
        _triggeredProgressEvents.Clear();
        _nextMonsterEntityId = 200001;
        _monsterIndexSeq = 1;
        _bossSpawned = false;
        _bossAwakened = true;
        _bossDefeated = false;
        _inMonsterPhase = false;
        _pveProgressLimit = 0;

        if (!IsPveRoom)
        {
            Room.GameProgress = 0;
            Room.GameMaxProgress = 0;
            return;
        }

        if (TryInitLibrary82016OnMatchStartLocked()) return;

        var diffItem = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
        _pveProgressLimit = Math.Max(6, diffItem?.ProgressLimit > 0 ? diffItem.ProgressLimit : 10);
        // 同步写入官方进度事件列表 Room.MapEventIds
        Room.MapEventIds.Clear();
        if (diffItem != null)
        {
            Room.MapEventIds.AddRange(diffItem.ProgressEvents);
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

        int activeLimit = Room.MapId is 82007 or 82008 or 82013 or 82014 or 82015 or 82017 || AcademyElection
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

        // 优先激活击杀怪物类任务，让玩家开局即可直接通过战斗推进任务并领取全队奖励
        foreach (var item in builtMissions.OrderByDescending(x => x.IsKillMonster ? 1 : 0))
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
        SpawnInitialPveMonstersLocked(diffItem);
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
                TargetType = hasMonsterTarget
                    ? MapMissionTarget.Types.Type.KillMonster
                    : MapMissionTarget.Types.Type.CollectSummon,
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

    private List<int> PickFreeMonsterSpawnNodes(int needed)
    {
        if (needed <= 0) return new();
        var occupied = Room.Players.Concat(Room.Monsters)
            .Where(x => x.Hero?.Hp > 0).Select(x => x.Hero.NodeId).ToHashSet();
        // Unspecified wave locations include ordinary tiles. Sample without replacement.
        var available = _board.Nodes.Values
            .Where(n => n.LandType != (int)LandType.Born && !occupied.Contains(n.Id))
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

        long entityId = _nextMonsterEntityId++;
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
            ActionWeight = SpawnActionWeight(mon.Id, mon.MonsterType == MonsterType.Boss),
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
            MonsterIndex = _monsterIndexSeq++
        };
        if (Room.MapId == 82008) InitFestivalSpirit(hero);
        int[] scripted = (Room.MapId, mon.Id, nodeId) switch
        {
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
        hero.FrontNodeIds.AddRange(scripted.Where(fronts.Contains));
        if (hero.FrontNodeIds.Count == 0 && fronts.Length > 0)
            hero.FrontNodeIds.Add(fronts[Random.Shared.Next(fronts.Length)]);

        return new Player
        {
            Id = entityId,
            Nick = name,
            IsBot = true,
            Slot = -1,
            Progress = 100,
            Level = 1,
            Hero = hero
        };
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
                    if (isBoss) _bossSpawned = true;
                    Console.WriteLine($"[PVE/{reasonTag}] 刷新怪物: {mon.Nick}(Cfg={mon.Hero.HeroId}, Type={mon.Hero.MonsterType}, HP={mon.Hero.Hp}, ATK={mon.Hero.Attack}, DEF={mon.Hero.Defense}) @ 格子 {nodes[i]}");
                    await _sink.SendPushAsync(CmdIds.MonsterRefreshS2C, new MonsterRefreshS2C { Monster = mon });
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
                if (p.Count == 1 && p[0] == step ||
                    p.Count == 2 && _waveStart.TryGetValue(p[0], out int start) && step == start + p[1])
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
        if (await TryMaintainLibrary82016OnRoundStartLockedAsync()) return;

        // 第 1 回合补推一次进度与活跃任务，确保 HUD 立即显示（开局进度 1 已刷好首波主题怪）
        if (Room.Round == 1)
        {
            await _sink.SendPushAsync(CmdIds.GameProgressChangeS2C, new GameProgressChangeS2C
            {
                Progress = Room.GameProgress,
                MaxProgress = Room.GameMaxProgress
            });
            // First-wave actors are already present in RunningGameS2C.
            foreach (int id in Room.MapEventIds.Where(id => _triggeredProgressEvents.Contains(id)))
                await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = id });
            foreach (var mm in Room.MapMissions)
            {
                await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm });
            }
            return;
        }

        // 从第 2 回合起，每回合推进 1 点地图进度（严格由官方 ProgressEvents 控制各波次精英/Boss 登场）
        await AdvancePveProgressLockedAsync(1);
    }

    private async Task AdvancePveProgressLockedAsync(int delta)
    {
        if (!IsPveRoom || delta <= 0) return;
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

        if (Room.MapId is 82012 or 82013 or 82014 or 82015 && !_waveDefeats.Add(monster.Id)) return;
        await OnBranchDefeatAsync(killer, monster);
        int cfgId = monster.Hero.HeroId;
        bool isBoss = monster.Hero.MonsterType == Hero.Types.MonsterType.PveBoss ||
                      monster.Hero.MonsterType == Hero.Types.MonsterType.Boss;
        bool isElite = monster.Hero.MonsterType == Hero.Types.MonsterType.PveEliteMonster;

        Console.WriteLine($"[PVE] 怪物被击杀: {monster.Nick}(Cfg={cfgId}, Boss={isBoss})，击杀者={killer?.Nick}");

        if (isBoss && !IsLibrary82016Room)
        {
            _bossDefeated = true;
        }

        // 0. 角色 PVE 击倒怪物专属被动与突破结算（Z3000 109 / 蓝海晴 114）
        var killPassiveEffects = new List<HeroAttrEffect>();
        // Also handle direct skill deaths that skip the battle payout.
        FestivalDefeat(killer, monster, killPassiveEffects);
        // 0.1 Z3000(109)：PVE 被动 10912 击倒怪物主动技 CD -2；突破 10901 每击倒 2 只怪物永久攻击力 +1
        if (killer?.Hero != null && !IsMonsterActor(killer) && killer.Hero.HeroId == 109)
        {
            ReduceHeroSkillCdLocked(killer, 2, killPassiveEffects);
            if (HasHeroBreak(killer, 10901))
            {
                int kills = _z3000KillCount.GetValueOrDefault(killer.Id, 0) + 1;
                _z3000KillCount[killer.Id] = kills;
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
            int limit = _configs.GetHandCardLimit(Room.MapType);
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
            foreach (var t in mm.Targets)
            {
                if (t.TargetType == MapMissionTarget.Types.Type.KillMonster && t.TargetNum > 0)
                {
                    // 目标 ID 匹配（或未指定 ID 任意怪）均推进计数
                    if (t.TargetId.Count == 0 || t.TargetId.Contains(cfgId))
                    {
                        t.TargetNum = Math.Max(0, t.TargetNum - 1);
                        changed = true;
                    }
                }
            }
            if (!changed) continue;

            mm.LastProgressPlayerId = killer?.Id ?? 0;
            bool allDone = mm.Targets.All(t => t.TargetNum <= 0);
            if (allDone && Room.MapId != 82008)
            {
                mm.MissionState = MapMission.Types.State.Complete;
                newlyCompleted.Add(mm);
            }
            await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = mm });
        }

        // 2. 发放任务完成全队奖励并激活下一条任务
        foreach (var done in newlyCompleted)
        {
            Console.WriteLine($"[PVE] 地图任务完成: MissionId={done.MissionId}，发放全队星币+抽牌奖励！");
            var rewardEffects = new List<HeroAttrEffect>();
            foreach (var p in Room.Players.Where(x => x.Hero != null))
            {
                int ori = p.Hero.Gold;
                p.Hero.Gold += 8;
                rewardEffects.Add(new HeroAttrEffect
                {
                    PlayerId = p.Id,
                    Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 8, OriGold = ori, CurrGold = p.Hero.Gold }
                });
                if (p.Hero.Cards.Count < 8)
                {
                    DrawCardsIntoHero(p.Hero, 1, null);
                    rewardEffects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                }
            }
            if (rewardEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(killer?.Id ?? Room.Players[0].Id, CauseOrigin.Types.source.Mission, done.MissionId, rewardEffects);
            }
            await ApplyMissionProgressLockedAsync(done.MissionId);

            // 激活下一条排队中的地图任务
            if (_pendingMissionIds.Count > 0)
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

        // 注：官方 PVE 顶部进度条按大回合推进（每轮 +1），击杀普通小怪不额外跳转进度条，避免第 2 轮提前刷出后期 Boss。
    }

    // ==================== PVE 怪物行动回合 ====================

    private async Task StartMonsterPhaseLockedAsync()
    {
        _monsterTurnQueue.Clear();
        if (_timeWatchFreezeMonstersThisRound)
        {
            _timeWatchFreezeMonstersThisRound = false;
            _inMonsterPhase = false;
            Console.WriteLine("[Relic/50074] 时间怀表生效，本轮所有怪物冻结跳过行动！");
            await BeginNextRoundLockedAsync();
            return;
        }

        var aliveMonsters = IsLibrary82016Room
            ? GetLibrary82016MonsterTurnOrderLocked()
            : Room.Monsters
                .Where(m => m.Hero != null && m.Hero.Hp > 0)
                .Where(m => !IsBranchAlly(m))
                .Where(m => _bossAwakened || m.Hero.MonsterType != Hero.Types.MonsterType.PveBoss)
                .OrderBy(m => m.Hero.ActionWeight)
                .ThenBy(m => m.Hero.MonsterIndex)
                .ToList();

        if (aliveMonsters.Count == 0)
        {
            _inMonsterPhase = false;
            if (await TryRunLibrary82016RoundEndBeforeNextRoundLockedAsync()) return;
            await BeginNextRoundLockedAsync();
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
        Player monster = null;
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;

            await FinishMonsterStatusesLockedAsync();
            while (_monsterTurnQueue.Count > 0)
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
                _inMonsterPhase = false;
                if (await TryRunLibrary82016RoundEndBeforeNextRoundLockedAsync()) return;
                await BeginNextRoundLockedAsync();
                return;
            }

            _actingMonsterId = monster.Id;
            if (Room.MapId == 82014 && monster.Hero.HeroId == 1033)
                await ReviveCreationAsync(monster);
            // 行动前先检查并释放 Boss/精英怪物真实主动技能
            await TryCastMonsterActiveSkillLockedAsync(monster);
            if (await CheckVictoryLockedAsync())
            {
                _inMonsterPhase = false;
                return;
            }

            // 找距离最近的存活且未开启铁处女（不可被挑战）的玩家作为追击目标
            var alivePlayers = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0 && !IsAlanaIronMaidenActiveLocked(p)
                && !p.Hero.Buffs.Values.Any(b => b.BuffId == 1270202)).ToList();
            FilterTauntedTargetsLocked(monster, alivePlayers);
            if (alivePlayers.Count == 0)
            {
                // 若仍有存活玩家（全员开启铁处女无法被挑战），跳过本怪追击直接切下一只怪
                if (Room.Players.Any(p => p.Hero != null && p.Hero.Hp > 0))
                {
                    Console.WriteLine($"[Monster] {monster.Nick} 无可攻击目标（玩家处于铁处女不可挑战状态），跳过本回合追击");
                    _ = RunDelayedAsync(450, ExecuteNextMonsterTurnAsync);
                    return;
                }
                _inMonsterPhase = false;
                if (!await CheckVictoryLockedAsync())
                    await BeginNextRoundLockedAsync();
                return;
            }

            if (await TryExecuteLibrary82016MonsterMoveLockedAsync(monster, alivePlayers)) return;

            var targetPlayer = alivePlayers
                .OrderBy(p => _board.GetDistance(monster.Hero.NodeId, p.Hero.NodeId))
                .First();

            // 怪物使用十面移动骰，技能移速修正在骰点之后计算。
            int baseSteps = Random.Shared.Next(1, 11);
            await ConsumeAbyssSlowAsync(monster);
            int moveMod = _turnMoveBonus.Remove(monster.Id, out int modVal) ? modVal : 0;
            int steps = monster.Hero.HeroId == 1008 ? 3 : Math.Max(0, baseSteps + moveMod - RoarPenalty(monster));
            Console.WriteLine($"[Monster] {monster.Nick} 移动骰={baseSteps} + 移速修正({moveMod}) = {steps} 步");

            var path = new List<int>();
            Player collidedPlayer = null;
            var mh = monster.Hero;
            mh.MovePoint = steps;

            // 仅 1070 大盗永不主动发起战斗；保留 1001 供传统模式/回归夹具测试怪物追击停格遭遇
            bool skipActiveFight = mh.HeroId == 1070;
            for (int s = 0; s < steps; s++)
            {
                int nextNode = _board.PickStepToward(mh.NodeId, mh.BackNodeId, targetPlayer.Hero.NodeId);
                if (nextNode == mh.NodeId) break;

                mh.BackNodeId = mh.NodeId;
                mh.NodeId = nextNode;
                path.Add(nextNode);

                await EnterAbyssAsync(monster);
                var cands = _board.GetForwardCandidates(mh.NodeId, mh.BackNodeId);
                mh.FrontNodeIds.Clear();
                mh.FrontNodeIds.AddRange(cands);

                if (!skipActiveFight)
                {
                    var hit = alivePlayers.FirstOrDefault(p => p.Hero.NodeId == mh.NodeId && !IsFloating(p));
                    if (hit != null)
                    {
                        collidedPlayer = hit;
                        break;
                    }
                }
            }

            await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C, new ActionStartNotifyS2C
            {
                PlayerId = monster.Id,
                IsDie = false,
                IsHospital = false,
                IsStopRound = false
            });

            var dicePush = new ThrowDiceS2C
            {
                PlayerId = monster.Id,
                MovePoint = steps
            };
            dicePush.Vals.Add(baseSteps);
            await _sink.SendPushAsync(CmdIds.ThrowDiceS2C, dicePush);

            if (path.Count > 0)
            {
                var moveBroadcast = new MoveS2C
                {
                    PlayerId = monster.Id,
                    End = true
                };
                moveBroadcast.NodeIds.AddRange(path);
                Console.WriteLine($"[Monster] {monster.Nick} 追击移动: [{string.Join(" -> ", path)}] (目标={targetPlayer.Nick}, 遭遇={collidedPlayer?.Nick ?? "无"})");
                await _sink.SendPushAsync(CmdIds.MoveS2C, moveBroadcast);
            }

            if (mh.HeroId == 1008 && collidedPlayer != null)
            {
                await BurstCrimsonSpiritAsync(monster);
                _ = RunDelayedAsync(600, ExecuteNextMonsterTurnAsync);
                return;
            }
            if (await ResolveShadowStopLockedAsync(monster)) return;
            int waitMs = Math.Max(600, path.Count * 360 + 350);
            if (collidedPlayer != null)
            {
                var monRef = monster;
                var plyRef = collidedPlayer;
                _ = RunDelayedAsync(waitMs, async () =>
                {
                    await _gate.WaitAsync();
                    try
                    {
                        if (Room == null || Room.State != Room.Types.State.Running) return;
                        // 摩西可对携带破绽的挑战者反击。
                        await StartFightLockedAsync(monRef, plyRef, allowCounter: HasMosesWeakness(monRef, plyRef));
                    }
                    finally { _gate.Release(); }
                });
            }
            else
            {
                _ = RunDelayedAsync(waitMs, ExecuteNextMonsterTurnAsync);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task BeginNextRoundLockedAsync()
    {
        if (await OfferFestivalRewardsLockedAsync()) return;
        if (await OfferBranchVoteAsync()) return;
        await TickRoundEventsLockedAsync();
        Room.Round++;
        if (Room.Round > 50)
        {
            await FinishGameByScoreLockedAsync();
            return;
        }
        _ = RunDelayedAsync(800, StartRoundAsync);
    }

    // ==================== 全角色主动技能释放与冷却系统 ====================

    private PveHeroStrengthen BuildHeroPveStrengthen(HeroBar bar)
    {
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
        if (IsPveRoom && player.Hero.HeroId == 111 &&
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
        int skillId = req.SkillId > 0 ? req.SkillId : GetPlayerActiveSkillId(caster);
        var skCfg = _configs.Skill?.InfoDict.GetValueOrDefault(skillId);
        int cd = Math.Max(1, (skCfg?.Round ?? 3) - (HasRelic(caster, 50025) ? 1 : 0));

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
        int handLimit = _configs.GetHandCardLimit(Room.MapType);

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
            if (_vulnerableTargets.GetValueOrDefault(victim.Id, 0) > 0) dmg += 1;
            dmg = ApplyDirectDamageModsLocked(victim, dmg, effects);
            if (dmg <= 0) return;
            int ori = victim.Hero.Hp;
            victim.Hero.Hp = Math.Max(0, victim.Hero.Hp - dmg);
            int realDmg = ori - victim.Hero.Hp;
            _playerDamage[caster.Id] = _playerDamage.GetValueOrDefault(caster.Id) + realDmg;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = victim.Id,
                    ChangeHp = -realDmg,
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
            if (target?.Hero == null || amount <= 0) return;
            if (IsPveRoom && target.Hero.Hp > 0)
            {
                HealWithOverflowLocked(target, amount, effects);
                SyncPaparaLowHpPassiveLocked(target, effects);
                return;
            }
            if (!IsPveRoom && target.Hero.HeroId == 110) amount += 2; // 潘大猛被动：所有回血 +2
            int ori = target.Hero.Hp;
            int newHp = Math.Min(target.Hero.MaxHp, ori + amount);
            int realHeal = newHp - ori;
            target.Hero.Hp = newHp;
            if (realHeal > 0)
            {
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = target.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = target.Id,
                        ChangeHp = realHeal,
                        OriHp = ori,
                        CurrHp = newHp,
                        RealChangeHp = realHeal,
                        RealHp = newHp,
                        MaxHp = target.Hero.MaxHp
                    }
                });
                SyncPaparaLowHpPassiveLocked(target, effects);
            }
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
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                AddMove = new HeroAddMoveChangeS2C
                {
                    PlayerId = target.Id,
                    CurrAddMove = Math.Max(0, next),
                    CurrDecMove = Math.Max(0, -next)
                }
            });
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

        List<Player> GetNearbyEnemies(int maxDist)
        {
            var enemies = new List<Player>();
            foreach (var m in Room.Monsters.Where(x => x.Hero != null && x.Hero.Hp > 0))
            {
                if (_board.GetDistance(hero.NodeId, m.Hero.NodeId) <= maxDist) enemies.Add(m);
            }
            if (!IsPveRoom)
            {
                foreach (var p in Room.Players.Where(x => x.Id != caster.Id && x.Hero != null && x.Hero.Hp > 0 && x.Hero.TeamId != hero.TeamId))
                {
                    if (_board.GetDistance(hero.NodeId, p.Hero.NodeId) <= maxDist) enemies.Add(p);
                }
            }
            return enemies;
        }

        List<Player> GetNearbyAllies(int maxDist, bool includeSelf = true)
        {
            return Room.Players
                .Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId && (includeSelf || p.Id != caster.Id) &&
                            _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= maxDist)
                .ToList();
        }

        var selectedTargets = req.TargetIds.Select(GetActor).Where(x => x != null && x.Hero != null).ToList();

        // 角色主动技能
        switch (heroFamily)
        {
            case 101: // 帕露南：网络购物（远程打开商店 + 被动进店获 1 星币）
                GiveGold(caster, 1);
                openedRemoteShop = true;
                break;

            case 102: // 芬妮：麻烦制造者（本回合落脚后额外触发 1 次事件 + 被动 3 星币）
                _turnExtraEvent.Add(caster.Id);
                GiveGold(caster, 3);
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

            case 104: // 小町：忍术连击（本回合出牌数 +1）
                hero.UseCardMaxNum += 1;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = caster.Id,
                    UseCardNum = new HeroUseCardNumChangeS2C
                    {
                        PlayerId = caster.Id,
                        UseCardNum = _turnCardUsedCount.GetValueOrDefault(caster.Id),
                        UseCardMaxNum = hero.UseCardMaxNum
                    }
                });
                break;

            case 105:
                SetPadmanRoll(caster, true, effects);
                ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                break;

            case 106: // 帕帕拉：嘬你一口（未突破血量>50%自损3血；PVE突破 10602 不再自损；挂本轮50%战斗吸血 Buff）
                if (!HasHeroBreak(caster, 10601) && hero.Hp * 2 > hero.MaxHp)
                {
                    int ori = hero.Hp;
                    hero.Hp = Math.Max(1, hero.Hp - 3);
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = caster.Id,
                        Hp = new HeroHpChangeS2C { PlayerId = caster.Id, ChangeHp = hero.Hp - ori, OriHp = ori, CurrHp = hero.Hp, RealChangeHp = hero.Hp - ori, RealHp = hero.Hp, MaxHp = hero.MaxHp }
                    });
                }
                _paparaLifestealThisRound.Add(caster.Id);
                AddOrStackBuff(caster, 1060101, keepRound: 1, addStacks: 0);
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
                    AddOrStackBuff(target, 1071102, keepRound: 2, addStacks: 0);
                    if (hasBreak107) ChangeCounterNum(target, +1);

                    if (target.Id != caster.Id && target.Hero != null && target.Hero.TeamId == hero.TeamId && target.Hero.Hp * 2 <= target.Hero.MaxHp)
                    {
                        _turnDamageShield[caster.Id] = 99;
                        AddOrStackBuff(caster, 1071102, keepRound: 2, addStacks: 0);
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
                        if (hero.Cards.Count < handLimit)
                        {
                            hero.Cards.Add(stolen);
                            effects.Add(BuildCardChangeEffect(caster.Id, hero));
                        }
                        if (_configs.Card?.InfoDict.TryGetValue(stolen.CardId, out var sc) == true && sc.CardType == CardType.Effect)
                        {
                            _turnDamageShield[caster.Id] = 99;
                            AddOrStackBuff(caster, 1071102, keepRound: 2, addStacks: 0);
                        }
                    }
                    else
                    {
                        DrawPublicCards(caster, 1, null);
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
                int drawCount = Math.Clamp(oldCount + 1, 1, handLimit);
                DrawCardsIntoHero(hero, drawCount, null);
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
                if (battleCardCount > 0) GiveGold(caster, battleCardCount);
                break;
            }

            case 109: // Z3000：过来吧你（拉取 7 格内敌方/怪物至身前，PVP 1 伤+移速-2；PVE 5 伤）
            {
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(7).FirstOrDefault();
                if (target != null)
                {
                    target.Hero.NodeId = hero.NodeId;
                    effects.Add(new HeroAttrEffect { PlayerId = target.Id, Place = new HeroPlaceChangeS2C { PlayerId = target.Id, Place = BuildHeroPlace(target.Hero) } });
                    DealDamageToActor(target, IsPveRoom ? 5 : 1);
                    if (!IsPveRoom)
                    {
                        ChangeMoveBonus(target, -2);
                        ApplySkillBuffs(target, keepRound: 1, stacks: 1);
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
                    var (front, back) = _board.GetInitialDirection(_board.GetNode(node));
                    SyncSkillPlace(caster, node, back, front, effects);
                    int count = await UpdateShadowsLockedAsync(caster.Id, true);
                    ChangeAtkDef(caster, count, 0);
                    ApplySkillBuffs(caster, keepRound: 1, stacks: count);
                }
                else
                {
                    ChangeAtkDef(caster, 2, 2);
                    ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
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
                        var nearMonsters = Room.Monsters
                            .Where(m => m.Hero != null && m.Hero.Hp > 0 && _board.GetDistance(target.Hero.NodeId, m.Hero.NodeId) <= 4)
                            .ToList();
                        foreach (var m in nearMonsters)
                        {
                            _turnMoveBonus[m.Id] = _turnMoveBonus.GetValueOrDefault(m.Id) - 3;
                            AddOrStackBuff(m, 1120101, keepRound: 1, addStacks: 0);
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
                        ChangeMoveBonus(target, -3);
                        ApplySkillBuffs(target, keepRound: 2, stacks: 0);
                    }
                }
                break;

            case 113: // 姬梦枫：运功（回复 2 点生命 + 养精蓄锐本回合 ATK+3 / PVE +4）
                HealActor(caster, 2);
                ChangeAtkDef(caster, IsPveRoom ? +4 : +3, 0);
                ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                break;

            case 114: // 蓝海晴：宿命回响/虚弱印记（目标受伤害 +1 持续 2 回合；PVE 突破 11403 将手牌 20005 转为 20032 命运的指引）
            {
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(99).FirstOrDefault();
                if (target != null)
                {
                    _vulnerableTargets[target.Id] = 2;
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
                if (hasBreak && curQi >= 3)
                {
                    // PVE 突破 11503：满 3 层时改为消耗 2 层剑气（剩余 1 层），获得 1 张名刀：嘎呜切 (10007)
                    SetMisakiSwordQiLocked(caster, curQi - 2, effects);
                    var bladeCard = CreateCardInfo(10007);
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
                DrawPublicCards(caster, 3, null);
                if (!_tempHandCardUids.TryGetValue(caster.Id, out var tempSet))
                {
                    tempSet = new HashSet<int>();
                    _tempHandCardUids[caster.Id] = tempSet;
                }
                foreach (var c in hero.Cards)
                {
                    if (!beforeUids.Contains(c.UniqueId))
                    {
                        tempSet.Add(c.UniqueId);
                    }
                }
                break;
            }

            case 117: // 茉莉：能量过载（防御力 -3，移动速度 +3，持续 1 轮；PVE 突破 11701 下次移动点数 >=10 本回合攻+2 否则防+2）
            {
                // 防御力 -3（最低降至 0），持续 1 轮（下回合开始由 _timedStatBuffs 自动退回真实扣除量）
                int oriDef117 = hero.Defense;
                int nextDef117 = Math.Max(0, oriDef117 - 3);
                int actualDefDelta117 = nextDef117 - oriDef117;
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
                int curDispMove = _turnMoveBonus.GetValueOrDefault(caster.Id) + 3;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = caster.Id,
                    AddMove = new HeroAddMoveChangeS2C
                    {
                        PlayerId = caster.Id,
                        CurrAddMove = Math.Max(0, curDispMove),
                        CurrDecMove = Math.Max(0, -curDispMove)
                    }
                });

                if (IsPveRoom && HasHeroBreak(caster, 11701))
                {
                    _mollyBreakPendingNextMove.Add(caster.Id);
                }
                ApplySkillBuffs(caster, keepRound: 1, stacks: 0);
                break;
            }

            case 118: // 阿尔：强者怜悯（优先按玩家选取 UniqueId 给出 1~3 张牌；PVP 夺取 数量*3 星币，PVE 得 数量 星币并触发钞能力 ATK+2 DEF+1）
            {
                var target = selectedTargets.FirstOrDefault()
                    ?? (IsPveRoom ? GetNearbyAllies(99, includeSelf: false).FirstOrDefault() : GetNearbyEnemies(99).FirstOrDefault());
                int giveCount = Math.Min(Math.Max(1, req.CardUniqueIds.Count), Math.Min(3, hero.Cards.Count));
                if (target != null && giveCount > 0)
                {
                    int gave = 0;
                    foreach (int uid in req.CardUniqueIds)
                    {
                        if (gave >= giveCount) break;
                        int idx = hero.Cards.ToList().FindIndex(c => c.UniqueId == uid);
                        if (idx >= 0)
                        {
                            var c = hero.Cards[idx];
                            hero.Cards.RemoveAt(idx);
                            if (target.Hero.Cards.Count < handLimit) target.Hero.Cards.Add(c);
                            gave++;
                        }
                    }
                    while (gave < giveCount && hero.Cards.Count > 0)
                    {
                        var c = hero.Cards[0];
                        hero.Cards.RemoveAt(0);
                        if (target.Hero.Cards.Count < handLimit) target.Hero.Cards.Add(c);
                        gave++;
                    }
                    effects.Add(BuildCardChangeEffect(caster.Id, hero));
                    effects.Add(BuildCardChangeEffect(target.Id, target.Hero));
                    int goldGain = IsPveRoom ? giveCount : giveCount * 3;
                    if (!IsPveRoom) GiveGold(target, -Math.Min(target.Hero.Gold, goldGain));
                    GiveGold(caster, goldGain);
                    ChangeAtkDef(caster, +2, +1); // 钞能力被动
                }
                else
                {
                    GiveGold(caster, 2);
                    ChangeAtkDef(caster, +2, +1);
                }
                break;
            }

            case 119: // 星魅琉华：无可阻挡（双骰移动 + 丢弃所选战斗牌按星级与卡牌费用增加本回合攻击力 + PVE 自由选方向）
            {
                _turnDoubleDice[caster.Id] = true;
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
                    if (IsPveRoom && _board.GetDistance(hero.NodeId, target.Hero.NodeId) > 2)
                    {
                        remoteFightAllowCounter = false;
                    }
                }
                break;
            }

            case 121: // 凛：活体书页（获得 1 张专属卡 20030/20031 + 本回合效果牌射程 +3）
                GiveSpecificCard(caster, IsPveRoom ? 20031 : 20030);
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
                int blasts = IsPveRoom ? totalCards / 2 : Math.Max(1, totalCards / 2);
                int perDmg = IsPveRoom ? 3 + (totalCost / 3) : 2;
                if (totalCards > 0)
                {
                    hero.Cards.Clear();
                    effects.Add(BuildCardChangeEffect(caster.Id, hero));
                }
                var enemies = GetNearbyEnemies(IsPveRoom ? 6 : 99);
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
                bool converted = false;
                foreach (var c in hero.Cards)
                {
                    if (c.CardId == 20028 || c.CardId == 20029)
                    {
                        c.CardId = 20027;
                        converted = true;
                    }
                }
                if (hero.Cards.Count < handLimit)
                {
                    hero.Cards.Add(CreateCardInfo(20027));
                    converted = true;
                }
                if (converted) effects.Add(BuildCardChangeEffect(caster.Id, hero));
                var target = IsPveRoom ? (selectedTargets.FirstOrDefault() ?? caster) : caster;
                ApplySkillBuffs(target, keepRound: 1, stacks: 1);
                break;
            }

            case 124: // 照：降神（指定目标挂降神 Buff，自身增加目标 50%~100% 攻防）
            {
                var target = selectedTargets.FirstOrDefault() ?? Room.Players.FirstOrDefault(p => p.Id != caster.Id && p.Hero.Hp > 0) ?? caster;
                if (IsPveRoom)
                {
                    ClearDescentLocked(caster, effects);
                    _descentTargets[caster.Id] = target.Id;
                    AddOrStackBuff(caster, 1240201, keepRound: 1, addStacks: 0);
                }
                int addAtk = IsPveRoom ? Math.Max(0, (target.Hero.Attack + 1) / 2) : Math.Max(1, target.Hero.Attack);
                int addDef = IsPveRoom ? Math.Max(0, (target.Hero.Defense + 1) / 2) : Math.Max(1, target.Hero.Defense);
                if (IsPveRoom)
                {
                    ChangeBattleAttack(caster, addAtk, effects);
                    hero.Defense += addDef;
                    effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Def = new HeroDefChangeS2C { PlayerId = caster.Id, CurrDef = hero.Defense } });
                    if (!_timedStatBuffs.TryGetValue(caster.Id, out var timed)) _timedStatBuffs[caster.Id] = timed = new();
                    timed.Add((addAtk, addDef, 1));
                }
                else ChangeAtkDef(caster, addAtk, addDef);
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
                    if (target != null) ApplySkillBuffs(target, keepRound: 2, stacks: 1);
                    ChangeAtkDef(caster, +2, 0);
                }
                break;
            }

            case 126: // 真梦梓：PVP 丢弃 4 格敌方 1 牌(<4牌再造2伤)；PVE 自身得 1 张撕咬(10012)+5格内友方摸 1~2 张公共牌
                if (IsPveRoom)
                {
                    bool transformed = Layers(caster, 1261204) > 0;
                    GiveSpecificCard(caster, transformed ? 10013 : 10012);
                    foreach (var ally in GetNearbyAllies(transformed ? int.MaxValue : 5, includeSelf: true))
                    {
                        int beforeDraw = ally.Hero.Cards.Count;
                        int draw = beforeDraw < 4 ? 2 : 1;
                        DrawPublicCards(ally, draw, null);
                        // 真梦梓被动 12613「来喝一杯吗」：通过主动技能使苍鲤(130)摸牌时，苍鲤获得 1 层反击
                        if (ally.Hero.HeroId == 130 && ally.Hero.Cards.Count > beforeDraw) ChangeCounterNum(ally, +1);
                    }
                }
                else
                {
                    foreach (var e in GetNearbyEnemies(4))
                    {
                        if (e.Hero.Cards.Count > 0)
                        {
                            e.Hero.Cards.RemoveAt(Random.Shared.Next(e.Hero.Cards.Count));
                            effects.Add(BuildCardChangeEffect(e.Id, e.Hero));
                        }
                        if (e.Hero.Cards.Count < 4) DealDamageToActor(e, 2);
                    }
                }
                break;

            case 127: // 邦妮：隐匿行动（施加隐匿 Buff + 印记层数 MarkNum，PVE 获 目标印记*2 星币）
            {
                var target = selectedTargets.FirstOrDefault() ?? GetNearbyEnemies(99).FirstOrDefault();
                if (target != null)
                {
                    if (IsPveRoom) AddOrStackBuff(target, 1270201, keepRound: 0, addStacks: 0);
                    else ApplySkillBuffs(target, keepRound: 2, stacks: 1);
                    AddMarkStacksLocked(target, IsPveRoom ? +1 : +2, effects);
                    if (IsPveRoom) GiveGold(caster, target.Hero.MarkNum * 2);
                }
                break;
            }

            case 128: // 玲玲：阻拦冲撞（指定点数移动 + 冲锋增益）
                if (IsPveRoom)
                {
                    _charges[caster.Id] = new ChargePlan { Points = req.DicePoint };
                    PutHeroStatus(caster, 1280203, 12802, 1, 1, effects);
                    break;
                }
                if (req.DicePoint >= 1 && req.DicePoint <= 7)
                {
                    _turnFixedDice[caster.Id] = req.DicePoint;
                }
                else
                {
                    ChangeMoveBonus(caster, +2);
                }
                ChangeAtkDef(caster, +2, 0);
                ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                break;

            case 129:
            {
                int center = req.TargetNodeIds.FirstOrDefault();
                if (IsPveRoom) await CastAbyssAsync(caster, center, effects, killedMonsters);
                else
                {
                    if (center <= 0) center = hero.NodeId;
                    var victims = GetNearbyEnemies(99).Where(e => _board.GetDistance(center, e.Hero.NodeId) <= 2).ToList();
                    if (victims.Count == 0) victims = GetNearbyEnemies(6).Take(2).ToList();
                    foreach (var v in victims)
                    {
                        DealDamageToActor(v, 2);
                        ChangeMoveBonus(v, -2);
                    }
                }
                break;
            }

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
                int count = IsPveRoom ? fans.Count : Room.Players.Count - 1;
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

            case 303: // 吉尔·斯汀雷：调制饮料（优先按客户端选取的 CardUniqueIds 置换最多 3 张手牌）
            {
                var target = IsPveRoom ? (selectedTargets.FirstOrDefault() ?? caster) : caster;
                int pickCount = req.CardUniqueIds.Count > 0
                    ? Math.Min(3, Math.Min(req.CardUniqueIds.Count, hero.Cards.Count))
                    : Math.Min(3, hero.Cards.Count);
                var types = new HashSet<CardType>();
                int healSum = 0, atkSum = 0, defSum = 0;
                int picked = 0;
                void ConsumeOne(CardInfo card)
                {
                    var ct = _configs.Card?.InfoDict.GetValueOrDefault(card.CardId)?.CardType ?? CardType.Effect;
                    types.Add(ct);
                    if (ct == CardType.Attack) atkSum++;
                    else if (ct == CardType.Defend) defSum++;
                    else healSum++;
                    picked++;
                }
                foreach (int uid in req.CardUniqueIds)
                {
                    if (picked >= pickCount) break;
                    int idx = hero.Cards.ToList().FindIndex(c => c.UniqueId == uid);
                    if (idx >= 0)
                    {
                        var card = hero.Cards[idx];
                        hero.Cards.RemoveAt(idx);
                        ConsumeOne(card);
                    }
                }
                while (picked < pickCount && hero.Cards.Count > 0)
                {
                    var card = hero.Cards[0];
                    hero.Cards.RemoveAt(0);
                    ConsumeOne(card);
                }
                if (picked > 0) DrawCardsIntoHero(hero, picked, null);
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
                if (healSum > 0) HealActor(target, healSum);
                if (atkSum > 0 || defSum > 0) ChangeAtkDef(target, atkSum, defSum);
                if (types.Count >= 3) GiveGold(caster, 3);
                else if (picked == 3 && types.Count == 1) ChangeMoveBonus(target, +3);
                ApplySkillBuffs(target, keepRound: 1, stacks: 1);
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
                    HealActor(caster, 1);
                    ChangeAtkDef(caster, +1, 0);
                    ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                }
                break;

            case 305: // 远野汉娜：飘浮魔法（挂飘浮 Buff 3050101 + 移速 +2）
                ChangeMoveBonus(caster, +2);
                ApplySkillBuffs(caster, keepRound: 1, stacks: 1);
                break;

            case 306: // 橘雪莉：怪力投掷（将周围 2~3 格敌方/怪物掷向目标格并造成 2 伤）
            {
                int targetNode = req.TargetNodeIds.FirstOrDefault();
                var victims = selectedTargets.Count > 0 ? selectedTargets : GetNearbyEnemies(IsPveRoom ? 3 : 2);
                if (victims.Count == 0) victims = GetNearbyEnemies(6).Take(2).ToList();
                foreach (var v in victims)
                {
                    if (targetNode > 0 && _board.GetNode(targetNode) != null)
                    {
                        v.Hero.NodeId = targetNode;
                        effects.Add(new HeroAttrEffect { PlayerId = v.Id, Place = new HeroPlaceChangeS2C { PlayerId = v.Id, Place = BuildHeroPlace(v.Hero) } });
                    }
                    DealDamageToActor(v, 2);
                }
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
        ApplySupportHealing(caster, effects);
        OnRelicAfterSkillUsedLocked(caster, effects, killedMonsters);
        CheckGrantedCardsLocked(caster, priorHands, effects);

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.Skill, skillId, effects);
        }

        // 若技能击杀了 PVE 怪物，联动推进任务与进度条
        foreach (var km in killedMonsters)
        {
            await OnMonsterKilledInPveLockedAsync(caster, km);
        }
        if (await CheckVictoryLockedAsync()) return true;

        if (pendingHero308Discover && await ExecuteHero308ActiveSkillLockedAsync(caster, req, skillId))
        {
            return true;
        }

        if (openedRemoteShop)
        {
            _shopOpenedBySkill = true;
            await OpenShopForPlayerLockedAsync(caster);
            return true;
        }

        if (triggeredRemoteFight && remoteFightTarget?.Hero?.Hp > 0 && caster.Hero.Hp > 0)
        {
            if (caster.Hero.HeroId == HeroIdHiro && IsPveRoom)
            {
                await StartHero307RemoteBattleLockedAsync(caster, remoteFightTarget);
                return true;
            }
            if (caster.Hero.HeroId == 120 && IsPveRoom) _returnToPreMovePhaseAfterRemoteBattle = true;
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
        bool shouldActive = hero.Hp > 0 && (hero.Hp * 2 <= hero.MaxHp || (HasHeroBreak(player, 10601) && _paparaLifestealThisRound.Contains(player.Id)));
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
        if (victim?.Hero == null || IsMonsterActor(victim)) return;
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

        if (IsPveRoom && hero.HeroId == 129) await ClearAbyssZonesAsync(player.Id);
        SyncPaparaLowHpPassiveLocked(player, effects);

        // 0.1 阿兰娜(103) 被动「鼓起勇气！」：若上个回合未受到伤害，本回合开始获得 +3 永久攻击与 1031101
        if (hero.HeroId == 103)
        {
            bool damagedLastCycle = _alanaDamagedSinceLastTurn.Remove(player.Id);
            if (Room != null && Room.Round > 1 && !damagedLastCycle)
            {
                SetAlanaCourageLocked(player, true, effects);
            }
        }
        // 0.2 茉莉(117) 主动技「能量过载」持续 1 轮，回到自己下回合开始时结束移速 +3 状态
        if (_mollyOverloadActive.Remove(player.Id))
        {
            int curBonus = _turnMoveBonus.GetValueOrDefault(player.Id);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                AddMove = new HeroAddMoveChangeS2C
                {
                    PlayerId = player.Id,
                    CurrAddMove = Math.Max(0, curBonus),
                    CurrDecMove = Math.Max(0, -curBonus)
                }
            });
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
            if (hero.Hp < hero.MaxHp)
            {
                int heal = !IsPveRoom && hero.HeroId == 110 ? 3 : 1; // 潘大猛回血 +2
                int oriHp = hero.Hp;
                hero.Hp = Math.Min(hero.MaxHp, oriHp + heal);
                int realHeal = hero.Hp - oriHp;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = player.Id,
                        ChangeHp = realHeal,
                        OriHp = oriHp,
                        CurrHp = hero.Hp,
                        RealChangeHp = realHeal,
                        RealHp = hero.Hp,
                        MaxHp = hero.MaxHp
                    }
                });
            }
        }

        TickChipStatuses(player, effects);
        ClearDescentLocked(player, effects);
        // 2. 递减限时 Buff 持续回合（KeepRound < 50 视为限时 Buff，到期自动移除）
        var expired = new List<Buff>();
        foreach (var b in hero.Buffs.Values.ToList())
        {
            if (b.BuffId is 1280201 or 1280202 or 5007002 or 5008702 or 1201202 or 1201302) continue;
            if (IsHero307Or308ManagedTurnEndBuff(b.BuffId) || b.BuffId == Lib82016BuffInspire || IsRoundEventBuff(b.BuffId) || b.BuffId is 3020801 or 1240202) continue;
            if (b.KeepRound > 0 && b.KeepRound < 50)
            {
                b.KeepRound--;
                if (b.KeepRound <= 0)
                {
                    expired.Add(b);
                }
            }
        }
        foreach (var b in expired)
        {
            OnChipStatusRemoved(player, b.BuffId, effects);
            hero.Buffs.Remove(b.UniqueId);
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

        // 3. 递减蓝海晴/狂暴易伤计数
        if (_vulnerableTargets.TryGetValue(player.Id, out int vuln))
        {
            if (vuln <= 1) _vulnerableTargets.Remove(player.Id);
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
        if (_poisonHealHot.TryGetValue(player.Id, out var hot) && hero.Hp > 0)
        {
            int healAmt = !IsPveRoom && hero.HeroId == 110 ? hot.HealPerTurn + 2 : hot.HealPerTurn;
            int oriHp = hero.Hp;
            hero.Hp = Math.Min(hero.MaxHp, oriHp + healAmt);
            if (IsPveRoom && hero.HeroId == 304 && hero.Hp == oriHp)
                HealWithOverflowLocked(player, healAmt, effects);
            else if (hero.Hp > oriHp)
            {
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = hero.Hp - oriHp, OriHp = oriHp, CurrHp = hero.Hp, RealChangeHp = hero.Hp - oriHp, RealHp = hero.Hp, MaxHp = hero.MaxHp }
                });
            }
            if (hot.RemainingRounds <= 1) _poisonHealHot.Remove(player.Id);
            else _poisonHealHot[player.Id] = (hot.RemainingRounds - 1, hot.HealPerTurn);
        }

        // 6. 结算 20019 过期便当：回合开始扣 2 血持续 2 回合，结束时在当前格放 2005 陷阱（扣 3 血）
        if (_expiredBentoDot.TryGetValue(player.Id, out var dot) && hero.Hp > 0)
        {
            int actualDotDmg = ApplyDirectDamageModsLocked(player, dot.DmgPerTurn, effects);
            if (actualDotDmg > 0)
            {
                int oriHp = hero.Hp;
                hero.Hp = Math.Max(0, oriHp - actualDotDmg);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = hero.Hp - oriHp, OriHp = oriHp, CurrHp = hero.Hp, RealChangeHp = hero.Hp - oriHp, RealHp = hero.Hp, MaxHp = hero.MaxHp, Killer = hero.Hp == 0 ? dot.OwnerId : 0 }
                });
                if (hero.Hp == 0) HandleHeroKilledLocked(GetActor(dot.OwnerId), player, effects);
                else if (hero.Hp < oriHp) TryTriggerDamagedPassiveLocked(player, effects);
            }
            if (dot.RemainingRounds <= 1)
            {
                _expiredBentoDot.Remove(player.Id);
                await PlaceLandTrapLockedAsync(hero.NodeId, 2005, dot.OwnerId);
            }
            else
            {
                _expiredBentoDot[player.Id] = (dot.RemainingRounds - 1, dot.DmgPerTurn, dot.OwnerId);
            }
        }

        // 7. 结算 20021 传递炸弹：Bot 回合开始自动判定（人类玩家由 StartCurrentPlayerTurnAsync 弹出 5059 亲自投骰）
        if (_bombHolderPlayerId == player.Id && hero.Hp > 0 && player.IsBot)
        {
            int roll = Random.Shared.Next(1, 7);
            bool exploded = roll == 1;
            await _sink.SendPushAsync(CmdIds.BombThrowDiceS2C, new BombThrowDiceS2C
            {
                PlayerId = player.Id,
                Point = roll,
                IsNext = !exploded
            });
            if (exploded)
            {
                _bombHolderPlayerId = 0;
                int bombDmg = ApplyDirectDamageModsLocked(player, hero.Hp, effects);
                if (bombDmg > 0)
                {
                    int oriHp = hero.Hp;
                    hero.Hp = Math.Max(0, oriHp - bombDmg);
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = hero.Hp - oriHp, OriHp = oriHp, CurrHp = hero.Hp, RealChangeHp = hero.Hp - oriHp, RealHp = hero.Hp, MaxHp = hero.MaxHp }
                    });
                    if (hero.Hp == 0) HandleHeroKilledLocked(null, player, effects);
                    else if (hero.Hp < oriHp) TryTriggerDamagedPassiveLocked(player, effects);
                }
                Console.WriteLine($"[Card/20021] {player.Nick} 炸弹掷出 1 点引爆！(实际伤害={bombDmg})");
            }
            else
            {
                var nextHolder = FindNextAlivePlayer(player.Id);
                _bombHolderPlayerId = nextHolder?.Id ?? 0;
                Console.WriteLine($"[Card/20021] {player.Nick} 炸弹掷出 {roll} 点，传递给 {nextHolder?.Nick ?? "无"}");
            }
        }

        // 8. 递减 20007 灵魂链接轮数（当链接首方回到自己回合时计数 -1）
        for (int i = _soulLinks.Count - 1; i >= 0; i--)
        {
            if (_soulLinks[i].A == player.Id)
            {
                if (_soulLinks[i].RemainingRounds <= 1) _soulLinks.RemoveAt(i);
                else _soulLinks[i] = (_soulLinks[i].A, _soulLinks[i].B, _soulLinks[i].RemainingRounds - 1);
            }
        }

        if (hero.Hp > 0 && hero.HeroId == 105)
            SetPadmanRoll(player, false, effects);
        if (IsPveRoom && hero.Hp > 0 && hero.HeroId == 111)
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
        if (summonId is 12912 or 12922)
        {
            var abyss = new Buff
            {
                UniqueId = uid, BuffIndex = ++_landBuffIndexCounter, NodeId = nodeId,
                BuffId = summonId == 12912 ? 1291203 : 1292201,
                Priority = summonId == 12912 ? 100 : -10,
                Source = new buff_source { S = buff_source.Types.source.Summon, Id = summonId }
            };
            abyss.Params[31] = ownerId;
            abyss.Chain.Add(abyss.Source.Clone());
            if (summonId == 12922) abyss.Chain.Add(new buff_source { S = buff_source.Types.source.Skill, Id = 12902 });
            buffArr.Buffs[uid] = abyss;
        }
        else if (summonId is 11111 or 2100 or 2101)
        {
            var b = new Buff
            {
                UniqueId = uid, BuffIndex = ++_landBuffIndexCounter, Priority = 2, NodeId = nodeId,
                BuffId = summonId == 11111 ? 1111103 : summonId * 100 + 1,
                KeepRound = summonId == 11111 ? 2 : 5, Progress = 1,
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
            buffArr.Buffs[uid] = new Buff
            {
                UniqueId = uid,
                BuffId = summonId,
                KeepRound = 5,
                NodeId = nodeId,
                Progress = 1,
                Source = new buff_source { S = buff_source.Types.source.Summon, Id = summonId }
            };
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

        var triggered = list.Where(x => x.SummonId == 2001 || x.SummonId == 2002 || x.SummonId == 2005).ToList();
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
            else if (trap.SummonId == 2002 || trap.SummonId == 2005)
            {
                // 20018 爆破专家 / 20019 便当陷阱：停留的角色受到 3 点伤害（受统一免伤与鼠鼠护盾过滤）
                if (victim.Hero.Hp > 0)
                {
                    int trapDmg = ApplyDirectDamageModsLocked(victim, 3, effects);
                    if (trapDmg > 0)
                    {
                        int oriHp = victim.Hero.Hp;
                        victim.Hero.Hp = Math.Max(0, oriHp - trapDmg);
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = victim.Id,
                            Hp = new HeroHpChangeS2C { PlayerId = victim.Id, ChangeHp = victim.Hero.Hp - oriHp, OriHp = oriHp, CurrHp = victim.Hero.Hp, RealChangeHp = victim.Hero.Hp - oriHp, RealHp = victim.Hero.Hp, MaxHp = victim.Hero.MaxHp, Killer = victim.Hero.Hp == 0 ? trap.OwnerId : 0 }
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
        return victim.Hero.Hp <= 0;
    }

    /// <summary>
    /// 若角色存在 20007 灵魂链接，将受到的真实伤害传导给关联伙伴。
    /// </summary>
    private void PropagateSoulLinkDamageLocked(Player victim, int dmg, List<HeroAttrEffect> effects, List<Player> killedMonsters, long killerId)
    {
        if (victim == null || dmg <= 0 || _soulLinks.Count == 0) return;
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
            partner.Hero.Hp = Math.Max(0, ori - actualLinkDmg);
            int real = ori - partner.Hero.Hp;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = partner.Id,
                Hp = new HeroHpChangeS2C { PlayerId = partner.Id, ChangeHp = -real, OriHp = ori, CurrHp = partner.Hero.Hp, RealChangeHp = -real, RealHp = partner.Hero.Hp, MaxHp = partner.Hero.MaxHp, Killer = partner.Hero.Hp == 0 ? killerId : 0 }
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
        ResetHeroEffectsLocked();
        _actingMonsterId = 0;
        _investigationEvent = 12702;
        _descentTargets.Clear();
        _saleDiscount.Clear();
        _monsterTurnQueue.Clear();
        _pendingMissionIds.Clear();
        _turnMoveBonus.Clear();
        _turnDoubleDice.Clear();
        _turnFixedDice.Clear();
        _turnTempAtk.Clear();
        _turnTempDef.Clear();
        _turnCardUsedCount.Clear();
        _turnDamageShield.Clear();
        _turnCardDistBonus.Clear();
        _turnUnstoppable.Clear();
        _turnExtraEvent.Clear();
        _vulnerableTargets.Clear();
        _triggeredProgressEvents.Clear();
        _poisonHealHot.Clear();
        _expiredBentoDot.Clear();
        _soulLinks.Clear();
        _timedStatBuffs.Clear();
        _madnessNextAttack.Clear();
        _bombHolderPlayerId = 0;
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
        _ironGuard.Remove(playerId);
        _charges.Remove(playerId);
        if (actor?.Hero != null)
        {
            FinishVisitLocked(actor, effects);
            if (actor.Hero.HeroId == 111) RemoveBuffByIdLocked(actor, 1110201, effects);
        }
        bool hadMoveBonus = _turnMoveBonus.Remove(playerId);
        // 注意：_turnDoubleDice（21003 加急加快 / 30002 疾走）为「下一次移动生效一次」，仅在真正掷出双骰时消耗，不在回合结束时误清
        _turnFixedDice.Remove(playerId);
        _turnCardUsedCount.Remove(playerId);
        _turnUnstoppable.Remove(playerId);
        _turnExtraEvent.Remove(playerId);
        _hero119CdReducedThisTurn.Remove(playerId);

        if (actor?.Hero != null)
        {
            if (IsPveRoom && actor.Hero.CureNum > 0)
                AddCureStacksLocked(actor, actor.Hero.CureNum / 2 - actor.Hero.CureNum, effects);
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
            if (_turnCardDistBonus.Remove(playerId, out int distDelta) && distDelta != 0)
            {
                actor.Hero.CardDistance = Math.Max(0, actor.Hero.CardDistance - distDelta);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = playerId,
                    CardDistance = new CardDistanceChangeS2C { PlayerId = playerId, CurrDistance = actor.Hero.CardDistance }
                });
            }
            if (hadMoveBonus)
            {
                int remainMove = _mollyOverloadActive.Contains(playerId) ? 3 : 0;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = playerId,
                    AddMove = new HeroAddMoveChangeS2C { PlayerId = playerId, CurrAddMove = remainMove, CurrDecMove = 0 }
                });
            }

            // 娜蒂斯(116) 等技能生成的临时手牌：回合结束自动丢弃未打出的临时牌
            if (_tempHandCardUids.Remove(playerId, out var tempUids) && tempUids.Count > 0)
            {
                int removed = 0;
                for (int i = actor.Hero.Cards.Count - 1; i >= 0; i--)
                {
                    if (tempUids.Contains(actor.Hero.Cards[i].UniqueId))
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

            // 帕帕拉(106) 本轮吸血状态回合结束清理
            if (_paparaLifestealThisRound.Remove(playerId))
            {
                var lsBuff = actor.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1060101);
                if (lsBuff != null)
                {
                    actor.Hero.Buffs.Remove(lsBuff.UniqueId);
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = playerId,
                        Buff = new HeroBuffChangeS2C { PlayerId = playerId, Buff = lsBuff, Op = HeroBuffChangeS2C.Types.Oper.Delete }
                    });
                }
                SyncPaparaLowHpPassiveLocked(actor, effects);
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

    private int PickRandomEventId()
    {
        // 官方 Event.bin 公共安全事件池（均能在客户端 UI.LandEventWindow 完整展示翻牌动画并准确结算）
        int[] pvePool =
        {
            30002, // 疾走
            30006, // 食品安全
            30012, // 商店大酬宾
            30013, // 拥挤通道
            30208, // 金钱炸弹
            30209, // 筹码大甩卖
            30008, // 天使降临（全员回 2 血）
            30009, // 天崩地裂（全员受 2 伤）
            30010, // 手牌抹X（全员弃 1 牌）
            30014, // 天降之物（全员 +3 星币 + 1 张牌）
            30019, // 战斗，爽！（全员得 1 张攻击(特大)）
            30201, // 雷暴将至（进度+1，全员摸 1 牌）
            30202, // 红温警告（全员 ATK+5）
            30203, // 小浣熊繁殖季（刷 2 只小偷）
            30204, // 海盗偷袭（刷 2 只海盗鲨鱼）
            30205, // 天降神兵（进度-1）
            30206  // 取长补短（最低血回 4，最高血扣 4）
        };
        int[] pvpPool = { 30001, 30002, 30003, 30005, 30008, 30009, 30010, 30014, 30019 };
        int[] pool = IsPveRoom ? pvePool : pvpPool;
        if (IsPveRoom && FindBonnie() != null) pool = pool.Append(_investigationEvent).ToArray();
        var valid = pool.Where(id => _configs.Event == null || _configs.Event.InfoDict.ContainsKey(id)).ToArray();
        return valid.Length > 0 ? valid[Random.Shared.Next(valid.Length)] : 30014;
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
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.TriggerEventS2C, upSn, new TriggerEventS2C { PlayerId = playerId });
                return;
            }
            evtId = PickRandomEventId();
            var s2c = BuildEventNoticeLocked(playerId, evtId);
            Console.WriteLine($"[Event] {GetPlayer(playerId)?.Nick} 踩事件格，弹出全员事件卡 {evtId}({_configs.GetEventName(evtId)})");
            await _sink.SendAckAsync(CmdIds.TriggerEventS2C, upSn, s2c);
        }
        finally { _gate.Release(); }

        // 等待客户端 LandEventWindow.RefreshEventData 播放完事件翻牌大动画后再推送全员属性结算并结束回合
        _ = RunDelayedAsync(2400, () => ResolveRandomEventAndEndTurnAsync(playerId, evtId));
    }

    private async Task ResolveRandomEventAndEndTurnAsync(long triggerPlayerId, int eventId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;
            var triggerPlayer = GetPlayer(triggerPlayerId) ?? Room.Players.FirstOrDefault();
            var effects = new List<HeroAttrEffect>();
            int handLimit = _configs.GetHandCardLimit(Room.MapType);
            var alivePlayers = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0).ToList();

            switch (eventId)
            {
                case 30001: // 平均分配：首富和最穷均分星币
                    if (Room.Players.Count >= 2)
                    {
                        var rich = Room.Players.OrderByDescending(p => p.Hero.Gold).First();
                        var poor = Room.Players.OrderBy(p => p.Hero.Gold).First();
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
                    foreach (var p in alivePlayers) _turnDoubleDice[p.Id] = true;
                    break;

                case 30003: // 慷慨解囊：星币最多的角色失去 5 星币
                {
                    var rich = Room.Players.OrderByDescending(p => p.Hero.Gold).First();
                    int ori = rich.Hero.Gold;
                    rich.Hero.Gold = Math.Max(0, ori - 5);
                    effects.Add(new HeroAttrEffect { PlayerId = rich.Id, Gold = new HeroGoldChangeS2C { PlayerId = rich.Id, ChangeGold = rich.Hero.Gold - ori, OriGold = ori, CurrGold = rich.Hero.Gold } });
                    break;
                }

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
                        if (IsPveRoom && p.Hero.HeroId == 304)
                        {
                            HealWithOverflowLocked(p, 2, effects);
                            continue;
                        }
                        int heal = !IsPveRoom && p.Hero.HeroId == 110 ? 4 : 2;
                        int ori = p.Hero.Hp;
                        p.Hero.Hp = Math.Min(p.Hero.MaxHp, ori + heal);
                        if (p.Hero.Hp > ori)
                        {
                            effects.Add(new HeroAttrEffect { PlayerId = p.Id, Hp = new HeroHpChangeS2C { PlayerId = p.Id, ChangeHp = p.Hero.Hp - ori, OriHp = ori, CurrHp = p.Hero.Hp, RealChangeHp = p.Hero.Hp - ori, RealHp = p.Hero.Hp, MaxHp = p.Hero.MaxHp } });
                        }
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
                            p.Hero.Cards.RemoveAt(Random.Shared.Next(p.Hero.Cards.Count));
                            effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        }
                    }
                    break;

                case 30014: // 天降之物：所有角色获得 3 星币和 1 张公共牌
                    foreach (var p in Room.Players)
                    {
                        int ori = p.Hero.Gold;
                        p.Hero.Gold += 3;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 3, OriGold = ori, CurrGold = p.Hero.Gold } });
                        if (p.Hero.Cards.Count < handLimit)
                        {
                            DrawCardsIntoHero(p.Hero, 1, null);
                            effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        }
                    }
                    break;

                case 30019: // 战斗，爽！：所有角色获得 1 张 攻击(特大) (10005)
                    foreach (var p in Room.Players)
                    {
                        if (p.Hero.Cards.Count < handLimit)
                        {
                            p.Hero.Cards.Add(CreateCardInfo(10005));
                            effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        }
                    }
                    break;

                case 30201: // 雷暴将至：进度+1，所有人获得 1 张公共牌
                    foreach (var p in Room.Players)
                    {
                        if (p.Hero.Cards.Count < handLimit)
                        {
                            DrawCardsIntoHero(p.Hero, 1, null);
                            effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
                        }
                    }
                    if (IsPveRoom) await AdvancePveProgressLockedAsync(1);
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
                case 30209:
                    ApplyGroupEventLocked(eventId, alivePlayers, effects);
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

                case 30206: // 取长补短：生命值最低的角色回 4 血，生命值最高的角色受 4 伤
                    if (alivePlayers.Count >= 2)
                    {
                        var low = alivePlayers.OrderBy(p => p.Hero.Hp).First();
                        var high = alivePlayers.OrderByDescending(p => p.Hero.Hp).First();
                        int lOri = low.Hero.Hp;
                        low.Hero.Hp = Math.Min(low.Hero.MaxHp, lOri + 4);
                        effects.Add(new HeroAttrEffect { PlayerId = low.Id, Hp = new HeroHpChangeS2C { PlayerId = low.Id, ChangeHp = low.Hero.Hp - lOri, OriHp = lOri, CurrHp = low.Hero.Hp, RealChangeHp = low.Hero.Hp - lOri, RealHp = low.Hero.Hp, MaxHp = low.Hero.MaxHp } });
                        if (high.Id != low.Id)
                        {
                            int actualHighDmg = ApplyDirectDamageModsLocked(high, 4, effects);
                            if (actualHighDmg > 0)
                            {
                                int hOri = high.Hero.Hp;
                                high.Hero.Hp = Math.Max(0, hOri - actualHighDmg);
                                effects.Add(new HeroAttrEffect { PlayerId = high.Id, Hp = new HeroHpChangeS2C { PlayerId = high.Id, ChangeHp = high.Hero.Hp - hOri, OriHp = hOri, CurrHp = high.Hero.Hp, RealChangeHp = high.Hero.Hp - hOri, RealHp = high.Hero.Hp, MaxHp = high.Hero.MaxHp } });
                                if (high.Hero.Hp == 0) HandleHeroKilledLocked(null, high, effects);
                                else TryTriggerDamagedPassiveLocked(high, effects);
                            }
                        }
                    }
                    break;
            }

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

            await EndCurrentTurnLockedAsync();
        }
        finally { _gate.Release(); }
    }

    // ==================== 疾行格自动再掷骰 (5043/5044) ====================

    private async Task TriggerMoveAgainLandLockedAsync(Player player)
    {
        if (player?.Hero == null || Room == null || Room.State != Room.Types.State.Running)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        // 茉莉(117) PVE 潜能突破 11701：停留在疾行地块后，主动技能冷却时间 -2
        if (IsPveRoom && !IsMonsterActor(player) && player.Hero.HeroId == 117 && HasHeroBreak(player, 11701))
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
        int moveBonus = GetEffectiveMoveBonusLocked(player);
        int movePt = Math.Max(1, dice + moveBonus);
        player.Hero.MovePoint = movePt;
        _currentMoveRemaining = movePt;
        Console.WriteLine($"[Land/MoveAgain] {player.Nick} 踩中疾行格，自动再掷出 {dice}{(moveBonus != 0 ? $" + 移速加成({moveBonus})" : "")} = {movePt} 步");
        await _sink.SendPushAsync(CmdIds.MoveAgainS2C, new MoveAgainS2C { PlayerId = player.Id, MovePoint = movePt });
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

    public async Task HandleMoveAgainAsync(long upSn, MoveAgainC2S req, long playerId)
    {
        Player playerRef = null;
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            if (Room == null || Room.State != Room.Types.State.Running || player?.Hero == null)
            {
                await _sink.SendAckAsync(CmdIds.MoveAgainS2C, upSn, new MoveAgainS2C { PlayerId = playerId, MovePoint = 1 });
                return;
            }
            playerRef = player;
            int dice = (req.DevPoint >= 1 && req.DevPoint <= 6) ? req.DevPoint : RollMovementDie();
            int moveBonus = GetEffectiveMoveBonusLocked(player);
            int movePt = Math.Max(1, dice + moveBonus);
            player.Hero.MovePoint = movePt;
            _currentMoveRemaining = movePt;

            Console.WriteLine($"[Land/MoveAgain] {player.Nick} 疾行自动再投骰子 = {dice}{(moveBonus != 0 ? $" + 移速加成({moveBonus})" : "")} (总步数={movePt})");
            await _sink.SendAckAsync(CmdIds.MoveAgainS2C, upSn, new MoveAgainS2C
            {
                PlayerId = player.Id,
                MovePoint = movePt
            });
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
                    if (Room == null || Room.State != Room.Types.State.Running) return;
                    await AdvanceMovementAfterDiceLockedAsync(playerRef);
                }
                finally { _gate.Release(); }
            });
        }
    }

    // ==================== 筹码商店 (5249) + 筹码三选一 (5211) + 真实属性加成 ====================

    private int GetPlayerUseCardMaxNum(Player player)
    {
        return _configs.GetBaseUseCardMaxNum(Room?.MapType ?? 1)
            + GetRelicExtraUseCardMaxLocked(player)
            + GetLibrary82016ExtraUseCardMaxLocked(player)
            + GetHero308ExtraUseCardMaxLocked(player);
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

    private (int BlueProb, int PurpleProb, int OrangeProb) GetRelicQualityProbabilities(int tier)
    {
        return tier switch
        {
            <= 1 => (55, 35, 10),
            2 => (25, 45, 30),
            _ => (10, 35, 55)
        };
    }

    private RelicQualityType RollRelicQuality(int tier)
    {
        var (pBlue, pPurple, _) = GetRelicQualityProbabilities(tier);
        int roll = Random.Shared.Next(100);
        if (roll < pBlue) return RelicQualityType.Blue;
        if (roll < pBlue + pPurple) return RelicQualityType.Purple;
        return RelicQualityType.Orange;
    }

    /// <summary>
    /// 按官方 Relic.bin 完整筹码体系（CharacterRelic 四维倾向 + RelicParams 体系打分 + 关键词联动/KeyWordLimit=2 聚焦 + 星级品质概率）抽取筹码。
    /// </summary>
    private List<int> PickRelicOffers(Player player, int count, bool forUpgradeStar = false, HashSet<int> excludeIds = null)
    {
        var hero = player?.Hero;
        var owned = new HashSet<int>(hero?.SelectRelics.Keys ?? Enumerable.Empty<int>());
        int heroId = hero?.HeroId ?? 0;
        int tier = hero != null
            ? (forUpgradeStar ? Math.Clamp(hero.Lv, 1, 3) : Math.Clamp(hero.Lv + 1, 1, 3))
            : 1;

        var candidates = new List<RelicInfoConfigure>();
        if (_configs.Relic != null)
        {
            foreach (var r in _configs.Relic.Infos)
            {
                if (!IsRelicEligibleForRandomPoolLocked(r, hero, excludeIds)) continue;
                candidates.Add(r);
            }
            // 若排除上次刷新的筹码后候选不足，放宽 excludeIds 限制
            if (candidates.Count < count && excludeIds != null && excludeIds.Count > 0)
            {
                foreach (var r in _configs.Relic.Infos)
                {
                    if (!IsRelicEligibleForRandomPoolLocked(r, hero, excludeIds: null)) continue;
                    if (candidates.All(c => c.Id != r.Id)) candidates.Add(r);
                }
            }
        }

        if (candidates.Count == 0)
        {
            return new List<int> { 50001, 50004, 50007 }.Take(count).ToList();
        }

        // 1. 读取官方 RelicParams 参数与角色基础四维流派点数
        var rp = _configs.Relic?.ParamsDict.Values.FirstOrDefault();
        int kwLimit = rp?.KeyWordLimit > 0 ? rp.KeyWordLimit : 2;
        int roleNormalScore = rp?.RelicRecRoleNormalScore > 0 ? rp.RelicRecRoleNormalScore : 50;
        int roleCoreScore = rp?.RelicRecRoleScore > 0 ? rp.RelicRecRoleScore : 100;
        int growthScore = rp?.RelicRecGrowthScore > 0 ? rp.RelicRecGrowthScore : 50;
        int tagNeedPt = rp?.RelicRecTagTypeNdPt > 0 ? rp.RelicRecTagTypeNdPt : 100;
        int tagBonusScore = rp?.RelicRecTagTypeScore > 0 ? rp.RelicRecTagTypeScore : 40;
        int kwBonusScore = rp?.RelicRecWordTypeScore > 0 ? rp.RelicRecWordTypeScore : 30;
        int blueScore = rp?.RelicRecBlueScore > 0 ? rp.RelicRecBlueScore : 10;
        int purpleScore = rp?.RelicRecPurpleScore > 0 ? rp.RelicRecPurpleScore : 20;
        int orangeScore = rp?.RelicRecOrangeScore > 0 ? rp.RelicRecOrangeScore : 30;

        int atkPt = 15, cardPt = 15, supPt = 15, tankPt = 15;
        if (_configs.Relic != null && _configs.Relic.CharacterRelicDict.TryGetValue(heroId, out var cr))
        {
            atkPt = cr.AttackPt;
            cardPt = cr.CardPt;
            supPt = cr.SupportPt;
            tankPt = cr.TankPt;
        }

        // 2. 累加已拥有筹码的流派点数与关键词体系分布
        var ownedKwCounts = new Dictionary<RelicKeyWordType, int>();
        if (_configs.Relic != null)
        {
            foreach (int oid in owned)
            {
                if (_configs.Relic.InfoDict.TryGetValue(oid, out var or))
                {
                    atkPt += or.AttackPt;
                    cardPt += or.CardPt;
                    supPt += or.SupportPt;
                    tankPt += or.TankPt;
                    if (or.KeyWordType != RelicKeyWordType.None)
                    {
                        ownedKwCounts[or.KeyWordType] = ownedKwCounts.GetValueOrDefault(or.KeyWordType) + 1;
                    }
                }
            }
        }

        // 3. 计算每个候选筹码的体系推荐权重
        double ComputeWeight(RelicInfoConfigure r)
        {
            double w = Math.Max(15, 25 + r.RelicRecBaseScore);
            w += r.RelicQualityType switch
            {
                RelicQualityType.Blue => blueScore,
                RelicQualityType.Purple => purpleScore,
                RelicQualityType.Orange => orangeScore,
                _ => blueScore
            };

            if (heroId > 0)
            {
                if (r.RelicRecRole.Contains(heroId)) w += roleCoreScore;
                else if (r.RelicRecRoleNormal.Contains(heroId)) w += roleNormalScore;
            }

            // 四维流派倾向点数达标加权（越契合当前角色/已构筑流派，权重越高）
            foreach (var tag in r.TagType)
            {
                switch (tag.ToString())
                {
                    case "Attack": if (atkPt >= tagNeedPt) w += tagBonusScore; break;
                    case "Card": if (cardPt >= tagNeedPt) w += tagBonusScore; break;
                    case "Support": if (supPt >= tagNeedPt) w += tagBonusScore; break;
                    case "Tank": if (tankPt >= tagNeedPt) w += tagBonusScore; break;
                }
            }

            // 关键词体系联动（治愈/星光/锁定/充能）+ KeyWordLimit=2 聚焦衰减
            if (r.KeyWordType != RelicKeyWordType.None)
            {
                if (ownedKwCounts.TryGetValue(r.KeyWordType, out int sameKwCount))
                {
                    w += kwBonusScore * Math.Min(3, sameKwCount);
                }
                else if (ownedKwCounts.Count >= kwLimit)
                {
                    w *= 0.25;
                }
            }

            // 成长类筹码在低星前期加权
            if (r.RelicRecGrowth > 0 && tier <= 1)
            {
                w += growthScore;
            }

            return Math.Max(1.0, w);
        }

        var scoredPool = candidates.Select(r => (Relic: r, Weight: ComputeWeight(r))).ToList();
        var picks = new List<int>();

        for (int i = 0; i < count && scoredPool.Count > 0; i++)
        {
            var desiredQuality = RollRelicQuality(tier);
            var subPool = scoredPool.Where(x => x.Relic.RelicQualityType == desiredQuality).ToList();
            if (subPool.Count == 0) subPool = scoredPool;

            double totalW = subPool.Sum(x => x.Weight);
            double roll = Random.Shared.NextDouble() * totalW;
            double acc = 0;
            var chosen = subPool[0];
            foreach (var item in subPool)
            {
                acc += item.Weight;
                if (roll <= acc)
                {
                    chosen = item;
                    break;
                }
            }
            picks.Add(chosen.Relic.Id);
            scoredPool.RemoveAll(x => x.Relic.Id == chosen.Relic.Id);
        }

        return picks;
    }

    private async Task TriggerRelicLandLockedAsync(Player player)
    {
        if (player?.Hero == null || Room == null || Room.State != Room.Types.State.Running)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        int price = RelicPriceLocked(player);
        if (!player.IsBot)
        {
            // 官方筹码商店弹窗：PredictAction(5249 BuyRelicC2S { RelicGold = 10 })
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.BuyRelicC2S, PlayerId = player.Id };
            Console.WriteLine($"[RelicShop] 为 {player.Nick} 打开筹码商店 (单价={price}星币, 剩余步数={_currentMoveRemaining})");
            await PushPredictActionLockedAsync(CmdIds.BuyRelicC2S, player.Id, sn, new BuyRelicC2S { RelicGold = price });
            return;
        }

        // Bot 经过/停留筹码格：钱够自动买 1 个筹码并生效
        if (player.Hero.Gold >= price)
        {
            var offers = PickRelicOffers(player, 1);
            if (offers.Count > 0)
            {
                int ori = player.Hero.Gold;
                player.Hero.Gold -= price;
                _saleDiscount.Remove(player.Id);
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, player.Hero.NodeId, new[]
                {
                    new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -price, OriGold = ori, CurrGold = player.Hero.Gold } }
                });
                await GrantAndApplyRelicLockedAsync(player, offers[0]);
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
            if (Room == null || Room.State != Room.Types.State.Running || hero == null)
            {
                await _sink.SendAckAsync(CmdIds.BuyRelicS2C, upSn, new BuyRelicS2C { PlayerId = playerId, Select = 0, Exit = true });
                return;
            }

            int price = RelicPriceLocked(player);
            bool wantsBuy = req.Select == 2 && hero.Gold >= price;
            await _sink.SendAckAsync(CmdIds.BuyRelicS2C, upSn, new BuyRelicS2C
            {
                PlayerId = playerId,
                Select = wantsBuy ? 2 : 0,
                Exit = !wantsBuy
            });

            if (!wantsBuy)
            {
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
            _saleDiscount.Remove(player.Id);
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, hero.NodeId, new[]
            {
                new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -price, OriGold = oriGold, CurrGold = hero.Gold } }
            });

            await PushRelicSelectionPromptLockedAsync(player);
        }
        finally { _gate.Release(); }
    }

    private async Task PushRelicSelectionPromptLockedAsync(Player player, bool forUpgradeStar = false, HashSet<int> excludeIds = null)
    {
        _currentRelicForUpgradeStar = forUpgradeStar;
        _currentRelicOffers = PickRelicOffers(player, 3, forUpgradeStar, excludeIds);
        long sn = NextSn();
        int displayLv = forUpgradeStar ? Math.Clamp(player.Hero.Lv, 1, 3) : Math.Clamp(player.Hero.Lv + 1, 1, 3);
        var data = new SelectRelicC2S { Lv = displayLv, SupLv = displayLv };
        data.Relics.AddRange(_currentRelicOffers);
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.SelectRelicC2S, PlayerId = player.Id };
        string detail = string.Join(", ", _currentRelicOffers.Select(id =>
        {
            if (_configs.Relic?.InfoDict.TryGetValue(id, out var ri) == true)
                return $"{id}({ri.RelicQualityType}/{ri.KeyWordType})";
            return id.ToString();
        }));
        Console.WriteLine($"[Relic] 为 {player.Nick} 弹出筹码三选一(来源={(forUpgradeStar ? "升星" : "商店")}, 档位={displayLv}星): [{detail}] (剩余刷新={player.Hero.ReRollNum})");
        await PushPredictActionLockedAsync(CmdIds.SelectRelicC2S, player.Id, sn, data);
    }

    public async Task HandleSelectRelicAsync(long upSn, SelectRelicC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            var hero = player?.Hero;
            if (Room == null || Room.State != Room.Types.State.Running || hero == null || _pending?.CmdId != CmdIds.SelectRelicC2S || _pending.PlayerId != playerId || _currentRelicOffers.Count == 0)
            {
                await _sink.SendAckAsync(CmdIds.SelectRelicS2C, upSn, new SelectRelicS2C { PlayerId = playerId, RelicId = 0, IsReroll = false });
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
                if (_festivalRelicTier > 0 && await PromptFestivalRelicLockedAsync(player, _festivalRelicTier, prevOffers)) return;
                if (await TryHandleLibrary82016MissionRelicRerollLockedAsync(player, prevOffers)) return;
                await PushRelicSelectionPromptLockedAsync(player, _currentRelicForUpgradeStar, prevOffers);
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

            if (await CheckVictoryLockedAsync()) return;

            if (_loopSelection == player.Id)
            {
                _loopSelection = null;
                await PromptAfterTurnEffectsAsync(player);
                return;
            }
            if (_festivalRelicTier > 0)
            {
                _festivalRelicTier = 0;
                _pending = null;
                await BeginNextRoundLockedAsync();
                return;
            }
            if (await TryHandleLibrary82016PostSelectRelicLockedAsync(player, picked)) return;

            // 若是路过筹码格触发且还有剩余步数，立即继续走完剩下的步数！
            if (_currentMoveRemaining > 0)
                await AdvanceMovementAfterDiceLockedAsync(player);
            else
                await EndCurrentTurnLockedAsync();
        }
        finally { _gate.Release(); }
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
