using System;
using System.Collections.Generic;
using System.Linq;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// GameRoom 全量 93 个 PVE 筹码 (Relic 50001~50096) 与 6 大官方原生层数/Buff 统一引擎：
/// CureNum(治愈)、MarkNum(标记)、SalaryNum(薪资)、EnergyNum(充能)、CounterNum(反击)、CrimeNum(罪证)
/// 以及心智(Mind)、温焰(WarmFlame)、超强精力(SuperEnergy)等核心流派机制。
/// </summary>
public sealed partial class GameRoom
{
    private readonly Dictionary<long, int> _actorSalaryStacks = new();
    private readonly Dictionary<long, int> _actorEnergyStacks = new();
    private readonly Dictionary<long, int> _actorCrimeStacks = new();
    private readonly Dictionary<long, int> _actorMindStacks = new();
    private readonly Dictionary<long, int> _actorSuperEnergyStacks = new();

    private readonly Dictionary<(long Player, int Chip), int> _relicTotalMoveAccum = new();
    private readonly Dictionary<long, List<int>> _candySpeed = new();
    private readonly Dictionary<long, int> _relicFeatherCounter = new();
    private readonly Dictionary<long, int> _relicRocketCounter = new();
    private readonly Dictionary<long, int> _relicAnchorTempAtk = new();
    private readonly Dictionary<long, int> _relicSnakeReduction = new();
    private readonly Dictionary<long, int> _relicGongReduction = new();
    private readonly Dictionary<long, int> _relicDodgeAtkStacks = new();
    private readonly Dictionary<long, int> _relicLoopDelayRounds = new();
    private readonly Dictionary<long, int> _baseMaxHpSnapshot = new();
    private readonly HashSet<long> _relicCandyUsedThisTurn = new();
    private readonly HashSet<long> _relicQuiverUsedThisTurn = new();
    private bool _timeWatchFreezeMonstersThisRound;

    private void ResetRelicsAndBuffsStateLocked()
    {
        _relicPanel.Clear();
        _actorSalaryStacks.Clear();
        _actorEnergyStacks.Clear();
        _actorCrimeStacks.Clear();
        _actorMindStacks.Clear();
        _actorSuperEnergyStacks.Clear();
        _relicTotalMoveAccum.Clear();
        _knownHands.Clear();
        _generatedCardUids.Clear();
        _loopReady.Clear();
        _loopSelection = null;
        _roundChipStats.Clear();
        _candySpeed.Clear();
        _relicFeatherCounter.Clear();
        _relicRocketCounter.Clear();
        _relicAnchorTempAtk.Clear();
        _relicSnakeReduction.Clear();
        _relicGongReduction.Clear();
        _relicDodgeAtkStacks.Clear();
        _relicLoopDelayRounds.Clear();
        _baseMaxHpSnapshot.Clear();
        _relicCandyUsedThisTurn.Clear();
        _relicQuiverUsedThisTurn.Clear();
        _timeWatchFreezeMonstersThisRound = false;
        ResetNewRelicsStateLocked();
    }

    private static bool HasRelic(Player p, int relicId) =>
        p?.Hero != null && p.Hero.SelectRelics.TryGetValue(relicId, out bool active) && active;

    // ==================== 6 大官方原生层数增减与协议同步 ====================

    private int AddCureStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return p?.Hero?.CureNum ?? 0;
        if (delta > 0 && p.Hero.Hp <= 0) return p.Hero.CureNum;
        int ori = p.Hero.CureNum;
        int next = Math.Max(0, ori + delta);
        p.Hero.CureNum = next;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            CureNum = new HeroCureNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        return next;
    }

    private int AddMarkStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return p?.Hero?.MarkNum ?? 0;
        int ori = p.Hero.MarkNum;
        int next = Math.Max(0, ori + delta);
        p.Hero.MarkNum = next;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            MarkNum = new HeroMarkNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        return next;
    }

    private int AddSalaryStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return _actorSalaryStacks.GetValueOrDefault(p?.Id ?? 0);
        int ori = _actorSalaryStacks.GetValueOrDefault(p.Id);
        int next = Math.Max(0, ori + delta);
        _actorSalaryStacks[p.Id] = next;
        p.Hero.SalaryNum = next;
        if (IsPveRoom && p.Hero.HeroId == 118 && next / 6 != ori / 6)
        {
            int gain = next / 6 - ori / 6;
            AdjustHeroStats(p, gain, gain, effects);
        }
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            SalaryNum = new HeroSalaryNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        return next;
    }

    private int AddEnergyStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return _actorEnergyStacks.GetValueOrDefault(p?.Id ?? 0);
        int ori = _actorEnergyStacks.GetValueOrDefault(p.Id);
        int next = Math.Clamp(ori + delta, 0, 15);
        _actorEnergyStacks[p.Id] = next;
        p.Hero.EnergyNum = next;
        if (ori == next) return next;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            EnergyNum = new HeroEnergyNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        if (HasRelic(p, 50084) && (ori > 5) != (next > 5)) AppendAddMoveSyncEffectLocked(p, effects);
        if (HasRelic(p, 50085)) SyncRelicPanel(p, effects);
        return next;
    }

    private int AddCounterStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return p?.Hero?.CounterNum ?? 0;
        int ori = p.Hero.CounterNum;
        int next = Math.Max(0, ori + delta);
        p.Hero.CounterNum = next;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            CounterNum = new HeroCounterNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        return next;
    }

    private int AddCrimeStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return _actorCrimeStacks.GetValueOrDefault(p?.Id ?? 0);
        int ori = _actorCrimeStacks.GetValueOrDefault(p.Id, p.Hero.CrimeNum);
        int next = Math.Max(0, ori + delta);
        _actorCrimeStacks[p.Id] = next;
        p.Hero.CrimeNum = next;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            CrimeNum = new HeroCrimeNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        if (HasRelic(p, 50092)) SyncRelicPanel(p, effects);
        return next;
    }

    private void ChangeMindStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return;
        int ori = _actorMindStacks.GetValueOrDefault(p.Id, 3);
        int next = Math.Max(0, ori + delta);
        _actorMindStacks[p.Id] = next;
        if (Room.MapId is 83001 or 83002 or 83003)
        {
            TrackLostMind(ori-next,effects);
            if (next==0) RemoveBuffByIdLocked(p,10012,effects);
            else PutHeroStatus(p,10012,106511,next,0,effects);
        }
        // 50077 原初意识：心智增加 -> 生命值上限永久 +|delta|（仅存活时同步当前血量）；心智减少 -> 攻击力永久 +|delta|
        if (HasRelic(p, 50077))
        {
            int diff = next - ori;
            if (diff > 0)
            {
                int oriHp = p.Hero.Hp;
                p.Hero.MaxHp += diff;
                int realDelta = 0;
                if (p.Hero.Hp > 0)
                {
                    p.Hero.Hp = Math.Min(p.Hero.MaxHp, p.Hero.Hp + diff);
                    realDelta = p.Hero.Hp - oriHp;
                }
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = p.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = p.Id,
                        ChangeHp = realDelta,
                        OriHp = oriHp,
                        CurrHp = p.Hero.Hp,
                        RealChangeHp = realDelta,
                        RealHp = p.Hero.Hp,
                        MaxHp = p.Hero.MaxHp
                    }
                });
            }
            else if (diff < 0)
            {
                p.Hero.Attack += Math.Abs(diff);
                effects.Add(new HeroAttrEffect { PlayerId = p.Id, Atk = new HeroAtkChangeS2C { PlayerId = p.Id, CurrAtk = p.Hero.Attack } });
            }
        }
        SyncRelicPanel(p, effects);
    }

    // ==================== 1. 动态属性计算 (替代原分散的小段判断) ====================

    private int GetRelicTotalMoveBonusLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return 0;
        int bonus = 2 * Layers(player, 5008802);
        if (_candySpeed.TryGetValue(player.Id, out var sugars)) bonus += 2 * sugars.Count;
        if (Layers(player, 5007102) > 0) bonus += 2;
        if (HasRelic(player, 50004)) bonus += 1;
        if (HasRelic(player, 50005)) bonus += 2;
        if (HasRelic(player, 50006)) bonus += 4;
        if (HasRelic(player, 50054)) bonus += 2; // 梦想号模型
        if (HasRelic(player, 50090)) bonus += 2; // 永动机
        if (HasRelic(player, 50084) && _actorEnergyStacks.GetValueOrDefault(player.Id) > 5) bonus += 1; // 能量回收
        if (HasRelic(player, 50068) && player.Hero.Buffs.Values.Any(b => b.BuffId == 10470101)) bonus += 2; // 鸳鸯玉佩
        if (HasRelic(player, 50095))
        {
            // 妖精之翼：场上每 2 个由植物建筑牌实际种植的改造格移动速度 +1（最多 +4），绝不按原生地图格白嫖加速
            int plantLands = _plantedLandNodeIds.Count;
            bonus += Math.Min(4, plantLands / 2);
        }
        bonus += GetNewRelicMoveBonusLocked(player);
        return bonus;
    }

    private int GetRelicExtraUseCardMaxLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return 0;
        int extra = 0;
        if (HasRelic(player, 50028)) extra += 1; // 大背包
        if (HasRelic(player, 50045)) extra += 1; // 忍术飞镖
        if (HasRelic(player, 50050)) extra += 1; // 古老法杖
        if (HasRelic(player, 50058)) extra += 1; // 无限之蛇
        extra += GetNewRelicExtraUseCardMaxLocked(player);
        return extra;
    }

    private int GetRelicEffectCardDamageBonusLocked(Player caster, Player target)
    {
        if (caster?.Hero == null || IsMonsterActor(caster)) return 0;
        int bonus = 0;
        if (HasRelic(caster, 50081)) bonus += 2; // 书签：效果牌伤害 +2
        if (HasRelic(caster, 50039) && target?.Hero != null) bonus += Math.Max(0, target.Hero.Defense); // 贯穿之铳：附加目标防御伤害
        if (HasRelic(caster, 50045) && target != null && IsMonsterActor(target))
            bonus += target.Hero.MarkNum; // 忍术飞镖：额外受标记层数伤害
        bonus += GetNewRelicAllDamageBonusLocked(caster, target, recordUsage: true);
        return bonus;
    }

    private int GetRelicShopCardPriceLocked(Player player)
    {
        int basePrice = _configs.ShopCardPrice; // 3
        if (HasRelic(player, 50026)) basePrice = Math.Max(1, basePrice - 1); // 会员推荐信：商店 -1 星币
        return basePrice;
    }

    private int GetRelicRoundBonusGoldAllLocked()
    {
        if (Room == null) return 0;
        int extra = 0;
        foreach (var p in Room.Players)
        {
            if (HasRelic(p, 50017)) extra += 3; // 银行卡-用不完：所有角色轮次奖励星币 +3
        }
        return extra;
    }

    // ==================== 2. 获取筹码瞬间效果 (全部 93 个筹码完整覆盖) ====================

    private void ApplyFullRelicAcquireLocked(Player player, int relicId, List<HeroAttrEffect> effects)
    {
        var hero = player.Hero;
        if (!_baseMaxHpSnapshot.ContainsKey(player.Id))
        {
            _baseMaxHpSnapshot[player.Id] = hero.MaxHp;
        }

        void AddAtk(int d)
        {
            hero.Attack += d;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
        }
        void AddDef(int d)
        {
            hero.Defense += d;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense } });
        }
        void AddMaxHp(int d)
        {
            int ori = hero.Hp;
            hero.MaxHp += d;
            if (hero.Hp > 0)
            {
                hero.Hp = Math.Min(hero.MaxHp, hero.Hp + d);
            }
            int change = hero.Hp - ori;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = change, OriHp = ori, CurrHp = hero.Hp, RealChangeHp = change, RealHp = hero.Hp, MaxHp = hero.MaxHp } });
        }
        void AddDist(int d)
        {
            hero.CardDistance += d;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, CardDistance = new CardDistanceChangeS2C { PlayerId = player.Id, CurrDistance = hero.CardDistance } });
        }
        void SyncUseCardMax()
        {
            hero.UseCardMaxNum = Math.Min(MaxUseCardNumCap, Math.Max(hero.UseCardMaxNum + 1, GetPlayerUseCardMaxNum(player)));
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, UseCardNum = new HeroUseCardNumChangeS2C { PlayerId = player.Id, UseCardNum = Math.Max(0, hero.UseCardMaxNum - _turnCardUsedCount.GetValueOrDefault(player.Id)), UseCardMaxNum = hero.UseCardMaxNum } });
        }

        switch (relicId)
        {
            case 50027:
            case 50056:
                // 新筹码从当前手牌快照起算，开局或上次同步的旧牌不触发。
                _knownHands[player.Id] = hero.Cards.Select(c => c.UniqueId).ToHashSet();
                break;
            case 50001: AddAtk(1); break;
            case 50002: AddAtk(2); break;
            case 50003: AddAtk(5); break;
            case 50007: AddMaxHp(2); break;
            case 50008: AddMaxHp(3); break;
            case 50009: AddMaxHp(3); break; // 额外血量转攻击在战斗钩子中动态计算
            case 50015: AddSalaryStacksLocked(player, 4, effects); break;
            case 50016: AddSalaryStacksLocked(player, 7, effects); break;
            case 50017: AddSalaryStacksLocked(player, 3, effects); break;
            case 50018: AddDef(1); break;
            case 50019: AddDef(2); break;
            case 50020: AddDef(3); break;
            case 50025: // 额外电池：主动技能冷却 -1
                ReduceHeroSkillCdLocked(player, 1, effects);
                break;
            case 50028: // 大背包：出牌数 +1
            case 50045: // 忍术飞镖：出牌数 +1
            case 50058: // 无限之蛇：出牌数 +1
                SyncUseCardMax();
                break;
            case 50037: // 诅咒之剑：施加青之诅咒 Buff 10091202（永久不显示回合数，面板扣防 -2）
            {
                TryApplyBlueCurseLocked(null, player, 0, effects);
                break;
            }
            case 50043: AddSalaryStacksLocked(player, 5, effects); break; // 星币锤 +5 薪资
            case 50046: AddAtk(1); break; // 标靶 +1 攻
            case 50049: AddAtk(1); break; // 佐茶蛋糕 +1 攻
            case 50050: AddDist(3); SyncUseCardMax(); break; // 古老法杖：射程 +3，出牌数 +1
            case 50051: AddAtk(4); break; // 精品剑盾：攻击 +4
            case 50052: AddAtk(2); break; // 普通瞄具：攻击 +2
            case 50066: AddDist(3); break; // 探天卫星：效果牌射程 +3
            case 50073: AddAtk(1); break; // 运动手环：攻击 +1
            case 50076: AddAtk(4); AddDef(4); break; // 娱乐终端：攻+4 防+4
            case 50081: // 书签：效果牌伤害 +2
                SyncCardAttack(player, effects, true);
                if (!HasStatus(player, 5008101))
                    PutHeroStatus(player, 5008101, 50081, 0, 0, effects, buff_source.Types.source.Relic);
                break;
            case 50083: // 循环往复：+3 次筹码免费刷新，3 次行动结束后送 1 筹码
                hero.ReRollNum += 3;
                _relicLoopDelayRounds[player.Id] = 3;
                EnsureNewRelicBuffLocked(hero, 5008301, 50083, 0, 3, 0, effects, player.Id);
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Reroll = new HeroReRollChangeS2C { PlayerId = player.Id, ReRollNum = hero.ReRollNum } });
                break;
            case 50091: AddAtk(2); break; // 电磁炮：攻击 +2
        }
        if (relicId is 50029 or 50035 or 50036 or 50054 or 50084 or 50037 or 50053 or 50060 or 50061 or 50063 or 50065 or 50067 or 50068 or 50071)
            PutHeroStatus(player, relicId * 100 + 1, relicId, 0, 0, effects, buff_source.Types.source.Relic);
        ApplyNewRelicAcquireLocked(player, relicId, effects);
        SyncRelicPanel(player, effects);
        if (relicId is 50004 or 50005 or 50006 or 50054 or 50090 or 50068 or 50084 or 50095)
            AppendAddMoveSyncEffectLocked(player, effects);
    }

    // ==================== 3. 回合开始 / 回合结束筹码钩子 ====================

    private void OnRelicTurnStartLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        var hero = player.Hero;
        _relicCandyUsedThisTurn.Remove(player.Id);
        _relicQuiverUsedThisTurn.Remove(player.Id);
        if (_relicSnakeReduction.Remove(player.Id))
        {
            AdjustHeroStats(player, -2, 0, effects);
            ChipProgress(player, 50060, effects, 0);
        }
        if (hero.Hp <= 0) return;

        if (IsPveRoom)
        {
            if (HasRelic(player, 50021)) AddCureStacksLocked(player, 1, effects);
            if (HasRelic(player, 50022)) AddCureStacksLocked(player, 3, effects);
        }

        // 50053 大铁锚：回合开始失去 1 点临时攻击加成
        if (_relicAnchorTempAtk.TryGetValue(player.Id, out int anc) && anc > 0)
        {
            _relicAnchorTempAtk[player.Id] = anc - 1;
            ChipProgress(player, 50053, effects, anc - 1);
            hero.Attack -= 1;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
        }

        // 50034 大碗炖肉：5 格内所有友方获得 1 治愈并回复 1 血
        if (HasRelic(player, 50034))
        {
            foreach (var ally in Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 5))
            {
                AddCureStacksLocked(ally, 1, effects);
                if (ally.Id != player.Id && HasRelic(player, 50041))
                {
                    AddCureStacksLocked(ally, 2, effects);
                    AddCureStacksLocked(player, 2, effects);
                }
                HealWithOverflowLocked(ally, 1, effects);
            }
        }

        // 50046 标靶：对 4 格内最近怪物施加 1 层标记
        if (HasRelic(player, 50046))
        {
            var nearMon = Room.Monsters
                .Where(m => m.Hero != null && m.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, m.Hero.NodeId) <= 4)
                .OrderBy(m => _board.GetDistance(hero.NodeId, m.Hero.NodeId))
                .FirstOrDefault();
            if (nearMon != null) AddMarkStacksLocked(nearMon, 1, effects);
        }

        // 50058 无限之蛇：回合开始补牌至 8 张
        if (HasRelic(player, 50058) && hero.Cards.Count < 8)
        {
            DrawCardsIntoHero(hero, 8 - hero.Cards.Count, null);
            effects.Add(BuildCardChangeEffect(player.Id, hero));
        }

        // 50090 永动机：回合开始充能低于 6 则补足到 6
        if (HasRelic(player, 50090))
        {
            int curE = _actorEnergyStacks.GetValueOrDefault(player.Id);
            if (curE < 6) AddEnergyStacksLocked(player, 6 - curE, effects);
        }

        // 50096 完美的树枝：回合开始 +1 层超强精力
        if (HasRelic(player, 50096))
        {
            _actorSuperEnergyStacks[player.Id] = _actorSuperEnergyStacks.GetValueOrDefault(player.Id) + 1;
            SyncRelicPanel(player, effects);
        }

        // 50083 循环往复已移至持有者行动结束递减（AdvanceLoopRelicOnActionEndLocked）
        OnNewRelicTurnStartLocked(player, effects);
    }

    /// <summary>
    /// 50083 循环往复：持有者行动结束时递减剩余回合数，到期后保留 5008301（Progress=0, UseTime=3）不删图标并加入 _loopReady。
    /// 已在 OnRelicTurnEndLocked 中自动调用，切勿重复调用。
    /// </summary>
    private void AdvanceLoopRelicOnActionEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        if (!_relicLoopDelayRounds.TryGetValue(player.Id, out int rem) || rem <= 0) return;
        rem--;
        int useTime = 3 - rem;
        EnsureNewRelicBuffLocked(player.Hero, 5008301, 50083, 0, rem, useTime, effects, player.Id);
        if (rem == 0)
        {
            _relicLoopDelayRounds.Remove(player.Id);
            _loopReady.Add(player.Id);
        }
        else
        {
            _relicLoopDelayRounds[player.Id] = rem;
        }
    }

    private void OnRelicTurnEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        ExpireFestivalBlessingOnActionEndLocked(player, effects);
        OnNewRelicTurnEndLocked(player, effects);
        if (player.Hero.Hp <= 0) return;
        AdvanceLoopRelicOnActionEndLocked(player, effects);
        var hero = player.Hero;
        int limit = DealLimit(Room.MapType);

        // 50031 智能手表：手牌 < 5 则抽 1 张牌
        if (HasRelic(player, 50031) && hero.Cards.Count < 5 && hero.Cards.Count < limit)
        {
            DrawCardsIntoHero(hero, 1, null);
            effects.Add(BuildCardChangeEffect(player.Id, hero));
        }

        // 50066 探天卫星：手牌 < 6 则获得 1 张轨道炮 (21001)
        if (HasRelic(player, 50066) && hero.Cards.Count < 6 && hero.Cards.Count < limit)
        {
            hero.Cards.Add(CreateCardInfo(21001));
            effects.Add(BuildCardChangeEffect(player.Id, hero));
        }

        // 50076 娱乐终端：回合结束心智 -1
        if (HasRelic(player, 50076))
        {
            ChangeMindStacksLocked(player, -1, effects);
        }

        // 50093 汉娜人偶：回合结束获得 罪证层数 * 2 星币
        if (HasRelic(player, 50093))
        {
            int crime = _actorCrimeStacks.GetValueOrDefault(player.Id);
            if (crime > 0)
            {
                int gain = crime * 2;
                int ori = hero.Gold;
                hero.Gold += gain;
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = gain, OriGold = ori, CurrGold = hero.Gold } });
            }
        }
    }

    // ==================== 4. 抽牌 / 移动 / 出牌 / 技能 / 转账筹码钩子 ====================

    private void OnRelicRollLocked(Player player, int movePoints, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player) || movePoints <= 0) return;
        int Ticks(int chip, int threshold)
        {
            var key = (player.Id, chip);
            int previous = _relicTotalMoveAccum.GetValueOrDefault(key);
            int sum = previous + movePoints;
            _relicTotalMoveAccum[key] = sum;
            PutHeroStatus(player, chip * 100 + 1, chip, chip == 50084 ? sum % threshold : sum, 0, effects, buff_source.Types.source.Relic);
            return sum / threshold - previous / threshold;
        }
        // 50036 “8面”骰子：最终点数==8 得 8 星币；每累计 8 点移动得 1 薪资
        if (HasRelic(player, 50036))
        {
            if (movePoints == 8)
            {
                int ori = player.Hero.Gold;
                player.Hero.Gold += 8;
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = 8, OriGold = ori, CurrGold = player.Hero.Gold } });
            }
            int salaryTicks = Ticks(50036, 8);
            if (salaryTicks > 0) AddSalaryStacksLocked(player, salaryTicks, effects);
        }

        // 50054 梦想号模型：每累计 15 点移动，主动技能 CD -1
        if (HasRelic(player, 50054))
        {
            int cdTicks = Ticks(50054, 15);
            if (cdTicks > 0) ReduceHeroSkillCdLocked(player, cdTicks, effects);
        }

        // 50084 能量回收：每累计 5 点移动，获得 2 充能
        if (HasRelic(player, 50084))
        {
            int eTicks = Ticks(50084, 5);
            if (eTicks > 0) AddEnergyStacksLocked(player, eTicks * 2, effects);
        }

    }

    /// <summary>
    /// 50047 魔法箭袋前置触发（单目标兼容重载）：每回合一次，对已有标记的存活怪物使用效果牌时，在结算前先 +1 标记，
    /// 使本次效果牌伤害（标记易伤 / 忍术飞镖 50045）与凛活体书页(20031)的标记层数判定均吃到最新层数。
    /// </summary>
    private bool TryApplyQuiverPreMarkLocked(Player caster, Player target, List<HeroAttrEffect> effects) =>
        TryApplyQuiverPreMarkLocked(caster, target == null ? Array.Empty<Player>() : new[] { target }, effects);

    /// <summary>
    /// 50047 魔法箭袋前置触发（多目标/AOE 重载）：遍历效果牌实际命中的全部目标，
    /// 只要存在至少一只已有标记的存活怪物即对其前置 +1 标记并返回 true。
    /// </summary>
    private bool TryApplyQuiverPreMarkLocked(Player caster, IEnumerable<Player> targets, List<HeroAttrEffect> effects)
    {
        if (caster?.Hero == null || IsMonsterActor(caster) || targets == null) return false;
        if (!HasRelic(caster, 50047) || _relicQuiverUsedThisTurn.Contains(caster.Id))
            return false;
        var markedTarget = targets.FirstOrDefault(t =>
            t?.Hero != null && IsMonsterActor(t) && t.Hero.Hp > 0 && t.Hero.MarkNum > 0);
        if (markedTarget == null || !_relicQuiverUsedThisTurn.Add(caster.Id))
            return false;
        AddMarkStacksLocked(markedTarget, 1, effects);
        return true;
    }

    private void OnRelicAfterEffectCardLocked(
        Player caster,
        int cardId,
        CardInfoConfigure cfg,
        Player target,
        List<HeroAttrEffect> effects,
        bool quiverTriggered = false,
        CardInfo sourceCard = null)
    {
        if (caster?.Hero == null || IsMonsterActor(caster)) return;
        var hero = caster.Hero;
        bool isEffectCard = cfg?.CardType == CardType.Effect;

        // 50029 魔法秘典：每使用 3 张效果牌（不含建筑牌）复制最后 1 张加入手牌（允许超手牌上限）
        if (isEffectCard && AdvanceCardCounter(caster, 50029, 3, effects))
        {
            hero.Cards.Add(CopyCardInstance(cardId, sourceCard));
            NormalizeHeroCards(hero);
            effects.Add(BuildCardChangeEffect(caster.Id, hero));
        }

        // 50033 可口糖果：打牌（含建筑牌）+1 治愈，满血时本回合出牌数 +1（每回合限 1 次）
        if (HasRelic(caster, 50033))
        {
            AddCureStacksLocked(caster, 1, effects);
            if (hero.Hp >= hero.MaxHp && _relicCandyUsedThisTurn.Add(caster.Id))
            {
                GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
            }
        }

        // 50035 小猪存钱罐：每使用 2 张效果牌（不含建筑牌）得 3 星币
        if (isEffectCard && AdvanceCardCounter(caster, 50035, 2, effects))
        {
            int ori = hero.Gold;
            hero.Gold += 3;
            effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = 3, OriGold = ori, CurrGold = hero.Gold } });
        }

        // 50047 魔法箭袋后置回手：+1 标记已于效果牌结算前叠加，此处仅复制回手（允许超手牌上限）
        if (quiverTriggered)
        {
            hero.Cards.Add(CopyCardInstance(cardId, sourceCard));
            NormalizeHeroCards(hero);
            effects.Add(BuildCardChangeEffect(caster.Id, hero));
        }

        // 50056 惊涛御守：使用效果牌（不含建筑牌）受到 1 点伤害（铁处女免疫）
        ApplyChipCardGains(effects);
        if (isEffectCard && HasRelic(caster, 50056)) DealEventDamageLocked(caster, 1, effects);

        // 50064 糖果会员证：使用糖果牌(21014/21015/21016) 主动技能 CD -1
        if (HasRelic(caster, 50064) && (cardId == 21014 || cardId == 21015 || cardId == 21016))
        {
            ReduceHeroSkillCdLocked(caster, 1, effects);
        }

        // 50067 飞羽手环：每使用 3 张彩羽(21020) 获得 1 个新筹码
        if (HasRelic(caster, 50067) && cardId == 21020)
        {
            int fc = _relicFeatherCounter.GetValueOrDefault(caster.Id) + 1;
            _relicFeatherCounter[caster.Id] = fc;
            ChipProgress(caster, 50067, effects, fc % 3);
            if (fc % 3 == 0 && _configs.Relic != null)
            {
                var build = GetRelicBuild(hero);
                var pool = AvailableRelics(hero, build).ToList();
                if (pool.Count > 0)
                {
                    int g = pool[KeywordPickIndex(pool, build)].Id;
                    hero.SelectRelics[g] = true;
                    ApplyFullRelicAcquireLocked(caster, g, effects);
                }
            }
        }

        // 50071 每使用三次高升炮，随机抽取新春祝福。
        if (HasRelic(caster, 50071) && cardId == 21009)
        {
            GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
            int rc = _relicRocketCounter.GetValueOrDefault(caster.Id) + 1;
            _relicRocketCounter[caster.Id] = rc;
            ChipProgress(caster, 50071, effects, rc % 3);
            if (rc % 3 == 0) GrantFestivalBlessings(effects);
        }

        // 50094 采集篮：使用建筑牌 (21026~21031) 获得 1 张牌与 3 星币
        if (HasRelic(caster, 50094) && cardId >= 21026 && cardId <= 21031)
        {
            int ori = hero.Gold;
            hero.Gold += 3;
            effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = 3, OriGold = ori, CurrGold = hero.Gold } });
            DrawCardsAllowOverflowLocked(caster, 1);
            effects.Add(BuildCardChangeEffect(caster.Id, hero));
        }
        OnNewRelicAfterEffectCardLocked(caster, cardId, effects);
    }

    private void OnRelicAfterSkillUsedLocked(Player caster, List<HeroAttrEffect> effects, List<Player> killedMonsters)
    {
        if (caster?.Hero == null || IsMonsterActor(caster)) return;
        var hero = caster.Hero;

        // 50030 手持风扇-小 & 50048 手持风扇-大：6 格内怪物 +1 标记（大风扇还抽 1 牌，允许超手牌上限）
        if (HasRelic(caster, 50030) || HasRelic(caster, 50048))
        {
            foreach (var m in Room.Monsters.Where(x => x.Hero != null && x.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, x.Hero.NodeId) <= 6))
            {
                AddMarkStacksLocked(m, HasRelic(caster, 50030) && HasRelic(caster, 50048) ? 2 : 1, effects);
            }
            if (HasRelic(caster, 50048))
            {
                DrawCardsAllowOverflowLocked(caster, 1);
                NormalizeHeroCards(hero);
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
            }
        }

        // 50055 三叉戟：随机使一名未被强化的存活友方（含自身）获得 10250101（+1 攻 +1 防，倒地清除回退）
        if (HasRelic(caster, 50055))
        {
            var candidates = Room.Players.Where(p => p.Hero?.Hp > 0 &&
                p.Hero.TeamId == hero.TeamId && !p.Hero.Buffs.Values.Any(b => b.BuffId == 10250101)).ToList();
            if (candidates.Count > 0)
            {
                var ally = candidates[Random.Shared.Next(candidates.Count)];
                PutHeroStatus(ally, 10250101, 50055, 1, 0, effects);
                AdjustHeroStats(ally, 1, 1, effects);
            }
        }

        // 50061 小鲤鱼玩偶：+1 层反击
        if (HasRelic(caster, 50061)) AddCounterStacksLocked(caster, 1, effects);

        // 50067 飞羽手环：获得 1 张彩羽 (21020)（允许超手牌上限）
        if (HasRelic(caster, 50067))
        {
            hero.Cards.Add(CreateCardInfo(21020));
            NormalizeHeroCards(hero);
            effects.Add(BuildCardChangeEffect(caster.Id, hero));
        }

        // 50070 大铜锣：4 格内所有友方本轮攻击 +1、受伤 -1
        if (HasRelic(caster, 50070))
        {
            foreach (var ally in Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 4))
            {
                if (_relicGongReduction.TryAdd(ally.Id, 1))
                {
                    GiveRoundStats(ally, 1, 0, effects);
                    PutHeroStatus(ally, 5007002, 50070, 1, 1, effects);
                }
            }
        }

        // 50087 电击手套：3 格内所有怪物 2 伤，每命中 1 只本轮攻击 +2 并 +1 充能
        if (HasRelic(caster, 50087))
        {
            int hits = 0;
            foreach (var m in Room.Monsters.Where(x => x.Hero != null && x.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, x.Hero.NodeId) <= 3).ToList())
            {
                if (DealChipHit(caster, m, 2, effects, killedMonsters)) hits++;
            }
            if (hits > 0)
            {
                GiveRoundStats(caster, 2 * hits, 0, effects);
                PutHeroStatus(caster, 5008702, 50087, Layers(caster, 5008702) + hits, 1, effects);
                AddEnergyStacksLocked(caster, hits, effects);
            }
        }

        // 50089 电流核心：出牌数 +1；若有 >= 5 充能则消耗 5 充能令主动技能 CD -1
        if (HasRelic(caster, 50089))
        {
            GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
            if (_actorEnergyStacks.GetValueOrDefault(caster.Id) >= 5)
            {
                AddEnergyStacksLocked(caster, -5, effects);
                ReduceHeroSkillCdLocked(caster, 1, effects);
            }
        }
    }

    private void OnRelicAtmTransferLocked(Player sender, Player receiver, List<HeroAttrEffect> effects)
    {
        if (sender == null || receiver == null) return;
        TransferMoneyBombLocked(sender, receiver, effects);
        // 50041 友情徽章：转账双方 +2 治愈（倒地目标不叠加治愈）
        if (HasRelic(sender, 50041))
        {
            AddCureStacksLocked(sender, 2, effects);
            if (receiver.Hero?.Hp > 0) AddCureStacksLocked(receiver, 2, effects);
        }
        // 50042 ATM机：转账双方 +1 薪资 +1 星币
        if (HasRelic(sender, 50042))
        {
            AddSalaryStacksLocked(sender, 1, effects);
            AddSalaryStacksLocked(receiver, 1, effects);
            foreach (var x in new[] { sender, receiver })
            {
                int o = x.Hero.Gold;
                x.Hero.Gold += 1;
                effects.Add(new HeroAttrEffect { PlayerId = x.Id, Gold = new HeroGoldChangeS2C { PlayerId = x.Id, ChangeGold = 1, OriGold = o, CurrGold = x.Hero.Gold } });
            }
        }
        // 50071 节日红包：转账后获得 1 张高升炮(21009)（允许超手牌上限）
        if (HasRelic(sender, 50071))
        {
            sender.Hero.Cards.Add(CreateCardInfo(21009));
            NormalizeHeroCards(sender.Hero);
            effects.Add(BuildCardChangeEffect(sender.Id, sender.Hero));
        }
        // 50093 汉娜人偶：转账后 +1 层罪证
        if (HasRelic(sender, 50093)) AddCrimeStacksLocked(sender, 1, effects);
        OnNewRelicGoldTransferLocked(sender, receiver, effects);
    }

    // ==================== 5. 战斗全程筹码钩子 (开战/减伤/免死/命中/闪避/放过) ====================

    // 满血固定攻击已计入面板。进战与照的追击只追加满血时的治愈层数。
    private static int KnifeCureBonus(Player attacker)
    {
        var h = attacker.Hero;
        if (h.MaxHp <= 0 || h.Hp < h.MaxHp) return 0;
        return h.CureNum * ((HasRelic(attacker, 50010) ? 1 : 0) + (HasRelic(attacker, 50011) ? 1 : 0));
    }

    private (int atkBonus, int defBonus, bool noCounter) ComputeRelicBattleStartBonusesLocked(
        Player attacker,
        Player defender,
        bool isFightBack,
        List<HeroAttrEffect> preEffects)
    {
        int atkAdd = 0;
        int defAdd = 0;
        bool noCounter = false;

        if (!IsMonsterActor(attacker) && attacker.Hero != null)
        {
            var ah = attacker.Hero;
            bool halfHp = CountsAsHalfHealth(attacker);

            atkAdd += KnifeCureBonus(attacker);
            // 50013 手电筒-强光：攻击怪物时每 4 层薪资 +1 攻
            if (HasRelic(attacker, 50013) && IsMonsterActor(defender))
                atkAdd += _actorSalaryStacks.GetValueOrDefault(attacker.Id) / 4;
            // 50024 肾上腺素-高效（半血加攻已进面板，战斗期保留禁反击）
            if (halfHp && HasRelic(attacker, 50024)) noCounter = true;
            // 50043 星币锤：星币 > 20 加 30% 星币攻击（向上取整）并消耗 6 星币
            if (HasRelic(attacker, 50043) && ah.Gold > 20)
            {
                atkAdd += (ah.Gold * 3 + 9) / 10;
                int oriG = ah.Gold;
                ah.Gold = Math.Max(0, ah.Gold - 6);
                preEffects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Gold = new HeroGoldChangeS2C { PlayerId = attacker.Id, ChangeGold = ah.Gold - oriG, OriGold = oriG, CurrGold = ah.Gold } });
            }
            // 两种获取顺序均先结算普通瞄具，鹰眼按追加自身标记后的总层数加攻。
            if (HasRelic(attacker, 50052)) AddMarkStacksLocked(defender, 1, preEffects);
            if (HasRelic(attacker, 50044)) atkAdd += 2 * AddMarkStacksLocked(defender, 1, preEffects);
            if (HasRelic(attacker, 50049) && defender.Hero.HeroId is 1023 or 1024)
                GiveRoundStats(attacker, 1, 1, preEffects);
            // 50059 交错双鲤：不可反击
            if (HasRelic(attacker, 50059)) noCounter = true;
            // 50061 小鲤鱼玩偶：反击时永久 +1 攻 +1 防
            if (isFightBack && HasRelic(attacker, 50061))
            {
                ChipProgress(attacker, 50061, preEffects);
                ah.Attack += 1;
                ah.Defense += 1;
                preEffects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Atk = new HeroAtkChangeS2C { PlayerId = attacker.Id, CurrAtk = ah.Attack } });
                preEffects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Def = new HeroDefChangeS2C { PlayerId = attacker.Id, CurrDef = ah.Defense } });
            }
            // 50073 运动手环：防御方移速受到影响（加速或减速）时 +4 攻
            if (HasRelic(attacker, 50073) && (GetEffectiveMoveBonusLocked(defender) != 0 || RoarPenalty(defender) > 0)) atkAdd += 4;
        }

        if (!IsMonsterActor(defender) && defender.Hero != null)
        {
            var dh = defender.Hero;
            // 10091202 青之诅咒已改为挂载时直接扣面板防御并在移除时回退，此处不再战时重复减防。
            // 50040 缓冲盾牌已移至受击结算完成后专用方法 ApplyBufferShieldAfterHitLocked
            // 50069 孔雀扇：被挑战时消耗 3 温焰，+1 反击并回 3 血（仅非反击阶段触发）
            if (!isFightBack && HasRelic(defender, 50069) && SpendWarmth(defender, 3, preEffects))
            {
                AddCounterStacksLocked(defender, 1, preEffects);
                HealWithOverflowLocked(defender, 3, preEffects);
            }
            // 50096 完美的树枝已移至战后专用方法 TryConsumePerfectBranchAfterChallengedLocked
        }

        SyncRelicPanel(attacker, preEffects);
        SyncRelicPanel(defender, preEffects);
        return (atkAdd, defAdd, noCounter);
    }

    private int ApplyRelicDefenderDamageModLocked(Player defender, int damage, List<HeroAttrEffect> effects)
    {
        if (defender?.Hero == null || IsMonsterActor(defender) || damage <= 0) return damage;
        int d = damage;
        // 50060 小蛇玩偶减伤 -2
        if (_relicSnakeReduction.TryGetValue(defender.Id, out int sr) && sr > 0) d = Math.Max(1, d - sr);
        // 50070 大铜锣减伤 -1
        if (_relicGongReduction.TryGetValue(defender.Id, out int gr) && gr > 0) d = Math.Max(1, d - gr);
        // 50075 自适应核心：心智 <= 3 减伤 -1
        if (HasRelic(defender, 50075) && _actorMindStacks.GetValueOrDefault(defender.Id, 3) <= 3) d = Math.Max(1, d - 1);
        if (HasRelic(defender, 50082) && CountsAsHalfHealth(defender)) d = Math.Max(1, d - 1);
        // 50086 安全气囊：减伤后超过当前生命值且有 >= 6 充能，消耗 6 充能免除全部伤害！
        if (d > defender.Hero.Hp && HasRelic(defender, 50086) && _actorEnergyStacks.GetValueOrDefault(defender.Id) >= 6)
        {
            AddEnergyStacksLocked(defender, -6, effects);
            Console.WriteLine($"[Relic/50086] {defender.Nick} 触发【安全气囊】，消耗 6 充能免除 {d} 点致命伤害！");
            return 0;
        }
        return d;
    }

    private void OnRelicBattleStrikeResolvedLocked(
        Player attacker,
        Player defender,
        int realDmg,
        bool dodgedSuccess,
        bool defenderDied,
        List<HeroAttrEffect> effects,
        List<Player> extraKilledMonsters)
    {
        // 攻击命中钩子
        if (realDmg > 0 && !IsMonsterActor(attacker))
        {
            if (HasRelic(attacker, 50013) && IsMonsterActor(defender)) AddSalaryStacksLocked(attacker, 1, effects); // 手电筒-强光
            if (HasRelic(attacker, 50069)) BurnFeathers(attacker, 2, effects); // 孔雀扇 +2 温焰
            if (HasRelic(attacker, 50085)) AddEnergyStacksLocked(attacker, 2, effects); // 电流剑 +2 充能

        }

        // 50091 电磁炮已移至整场挑战（含反击）结束后专用方法 TryTriggerRailgunAfterChallengeLocked

        // 防御方受击 / 闪避钩子
        if (realDmg > 0 && IsMonsterActor(attacker) && attacker.Hero.HeroId == 1009 &&
            !IsMonsterActor(defender) && !defenderDied)
            TryApplyBlueCurseLocked(attacker, defender, 2, effects);
        if (!IsMonsterActor(defender))
        {
            if (dodgedSuccess && HasRelic(defender, 50065)) // 优雅之羽：闪避成功 +1 攻(最多 4 层)
            {
                int cur = _relicDodgeAtkStacks.GetValueOrDefault(defender.Id);
                if (cur < 4)
                {
                    _relicDodgeAtkStacks[defender.Id] = cur + 1;
                    ChipProgress(defender, 50065, effects, cur + 1);
                    defender.Hero.Attack += 1;
                    effects.Add(new HeroAttrEffect { PlayerId = defender.Id, Atk = new HeroAtkChangeS2C { PlayerId = defender.Id, CurrAtk = defender.Hero.Attack } });
                }
            }
            }
    }

    /// <summary>
    /// 50040 缓冲盾牌：受击伤害结算完成后调用（反击阶段同样触发）。
    /// 存活时获得 2 层治愈与 3 星币；倒地（Hp == 0）时仅获得 3 星币，不获得治愈。
    /// </summary>
    private void ApplyBufferShieldAfterHitLocked(Player defender, List<HeroAttrEffect> effects)
    {
        if (defender?.Hero == null || IsMonsterActor(defender) || !HasRelic(defender, 50040)) return;
        var dh = defender.Hero;
        if (dh.Hp > 0)
        {
            AddCureStacksLocked(defender, 2, effects);
        }
        int ori = dh.Gold;
        dh.Gold += 3;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = defender.Id,
            Gold = new HeroGoldChangeS2C { PlayerId = defender.Id, ChangeGold = 3, OriGold = ori, CurrGold = dh.Gold }
        });
    }

    /// <summary>
    /// 50096 完美的树枝：被挑战整场战斗结束后扣除 1 层超强精力（仅 !isFightBack 时触发）。
    /// </summary>
    private void TryConsumePerfectBranchAfterChallengedLocked(Player defender, bool isFightBack, List<HeroAttrEffect> effects)
    {
        if (isFightBack || defender?.Hero == null || IsMonsterActor(defender) || !HasRelic(defender, 50096)) return;
        int cur = _actorSuperEnergyStacks.GetValueOrDefault(defender.Id);
        if (cur <= 0) return;
        _actorSuperEnergyStacks[defender.Id] = cur - 1;
        SyncRelicPanel(defender, effects);
    }

    /// <summary>
    /// 50091 电磁炮：整场挑战（含反击）彻底结束后调用。
    /// 先确认目标格存在存活怪物再扣除 4 层充能；伤害为当前攻击力 50% 向上取整 (Attack + 1) / 2。
    /// </summary>
    private void TryTriggerRailgunAfterChallengeLocked(
        Player challengeAttacker,
        Player challengeDefender,
        List<HeroAttrEffect> effects,
        List<Player> extraKilledMonsters)
    {
        if (challengeAttacker?.Hero == null || challengeDefender?.Hero == null) return;
        if (challengeAttacker.Hero.Hp <= 0 || IsMonsterActor(challengeAttacker) || !IsMonsterActor(challengeDefender)) return;
        if (!HasRelic(challengeAttacker, 50091) || _actorEnergyStacks.GetValueOrDefault(challengeAttacker.Id) < 4) return;
        int targetNode = challengeDefender.Hero.NodeId;
        var targets = Room.Monsters
            .Where(x => x.Hero != null && x.Hero.Hp > 0 && x.Hero.NodeId == targetNode)
            .ToList();
        if (targets.Count == 0) return;
        AddEnergyStacksLocked(challengeAttacker, -4, effects);
        int aoeDmg = Math.Max(1, (challengeAttacker.Hero.Attack + 1) / 2);
        foreach (var m in targets)
        {
            DealChipHit(challengeAttacker, m, aoeDmg, effects, extraKilledMonsters);
        }
    }

    private void OnRelicSpareMonsterLocked(Player player, Player monster, List<HeroAttrEffect> effects, List<Player> killedMonsters)
    {
        if (player?.Hero == null || monster?.Hero == null || !IsMonsterActor(monster)) return;
        if (HasRelic(player, 50078)) // 紫色飞星：放过怪造成 1 伤 + 1 薪资
        {
            DealChipHit(player, monster, 1, effects, killedMonsters);
            AddSalaryStacksLocked(player, 1, effects);
        }
        if (HasRelic(player, 50079)) // 金色飞星：先按原薪资层数结算伤害，再 +1 薪资
        {
            int oriSal = _actorSalaryStacks.GetValueOrDefault(player.Id);
            int dmg = 2 + (monster.Hero.MonsterType == Hero.Types.MonsterType.PveBoss ? oriSal : 0);
            DealChipHit(player, monster, dmg, effects, killedMonsters);
            AddSalaryStacksLocked(player, 1, effects);
        }
    }
}
