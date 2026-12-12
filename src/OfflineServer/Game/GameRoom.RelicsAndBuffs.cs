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
    private readonly Dictionary<long, int> _actorCounterStacks = new();
    private readonly Dictionary<long, int> _actorCrimeStacks = new();
    private readonly Dictionary<long, int> _actorMindStacks = new();
    private readonly Dictionary<long, int> _actorWarmFlameStacks = new();
    private readonly Dictionary<long, int> _actorSuperEnergyStacks = new();

    private readonly Dictionary<long, int> _relicTotalMoveAccum = new();
    private readonly Dictionary<long, int> _relicEffectCardCounter = new();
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
        _actorSalaryStacks.Clear();
        _actorEnergyStacks.Clear();
        _actorCounterStacks.Clear();
        _actorCrimeStacks.Clear();
        _actorMindStacks.Clear();
        _actorWarmFlameStacks.Clear();
        _actorSuperEnergyStacks.Clear();
        _relicTotalMoveAccum.Clear();
        _relicEffectCardCounter.Clear();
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
        int next = Math.Max(0, ori + delta);
        _actorEnergyStacks[p.Id] = next;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            EnergyNum = new HeroEnergyNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        return next;
    }

    private int AddCounterStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return _actorCounterStacks.GetValueOrDefault(p?.Id ?? 0);
        int ori = _actorCounterStacks.GetValueOrDefault(p.Id);
        int next = Math.Max(0, ori + delta);
        _actorCounterStacks[p.Id] = next;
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
        int ori = _actorCrimeStacks.GetValueOrDefault(p.Id);
        int next = Math.Max(0, ori + delta);
        _actorCrimeStacks[p.Id] = next;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            CrimeNum = new HeroCrimeNumChangeS2C { PlayerId = p.Id, ChangeNum = next - ori, OriNum = ori, CurrNum = next }
        });
        return next;
    }

    private void ChangeMindStacksLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || delta == 0) return;
        int ori = _actorMindStacks.GetValueOrDefault(p.Id, 3);
        int next = Math.Max(0, ori + delta);
        _actorMindStacks[p.Id] = next;
        // 50077 原初意识：心智增加 -> 生命值上限永久 +1；心智减少 -> 攻击力永久 +1
        if (HasRelic(p, 50077))
        {
            if (next > ori)
            {
                p.Hero.MaxHp += 1;
                p.Hero.Hp += 1;
                effects.Add(new HeroAttrEffect { PlayerId = p.Id, Hp = new HeroHpChangeS2C { PlayerId = p.Id, ChangeHp = 1, OriHp = p.Hero.Hp - 1, CurrHp = p.Hero.Hp, RealChangeHp = 1, RealHp = p.Hero.Hp, MaxHp = p.Hero.MaxHp } });
            }
            else if (next < ori)
            {
                p.Hero.Attack += 1;
                effects.Add(new HeroAttrEffect { PlayerId = p.Id, Atk = new HeroAtkChangeS2C { PlayerId = p.Id, CurrAtk = p.Hero.Attack } });
            }
        }
    }

    // ==================== 1. 动态属性计算 (替代原分散的小段判断) ====================

    private int GetRelicTotalMoveBonusLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return 0;
        int bonus = 0;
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
            hero.Hp = Math.Min(hero.MaxHp, hero.Hp + d);
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = hero.Hp - ori, OriHp = ori, CurrHp = hero.Hp, RealChangeHp = hero.Hp - ori, RealHp = hero.Hp, MaxHp = hero.MaxHp } });
        }
        void AddDist(int d)
        {
            hero.CardDistance += d;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, CardDistance = new CardDistanceChangeS2C { PlayerId = player.Id, CurrDistance = hero.CardDistance } });
        }
        void SyncUseCardMax()
        {
            hero.UseCardMaxNum = GetPlayerUseCardMaxNum(player);
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, UseCardNum = new HeroUseCardNumChangeS2C { PlayerId = player.Id, UseCardNum = _turnCardUsedCount.GetValueOrDefault(player.Id), UseCardMaxNum = hero.UseCardMaxNum } });
        }

        switch (relicId)
        {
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
            case 50037: // 诅咒之剑：施加青之诅咒 Buff 10091202（永久不显示回合数 99）
            {
                var curse = CreateBuff(10091202, 0, 1, buff_source.Types.source.Unknown, 50037);
                hero.Buffs[curse.UniqueId] = curse;
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = curse.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert } });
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
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, CardAtk = new CardAtkChangeS2C { PlayerId = player.Id, Atk = 2 } });
                break;
            case 50083: // 循环往复：+3 次筹码免费刷新，3 回合后送 1 筹码
                hero.ReRollNum += 3;
                _relicLoopDelayRounds[player.Id] = 3;
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Reroll = new HeroReRollChangeS2C { PlayerId = player.Id, ReRollNum = hero.ReRollNum } });
                break;
            case 50090: // 永动机：立获 6 充能
                if (_actorEnergyStacks.GetValueOrDefault(player.Id) < 6)
                    AddEnergyStacksLocked(player, 6 - _actorEnergyStacks.GetValueOrDefault(player.Id), effects);
                break;
            case 50091: AddAtk(2); break; // 电磁炮：攻击 +2
        }
        ApplyNewRelicAcquireLocked(player, relicId, effects);
    }

    // ==================== 3. 回合开始 / 回合结束筹码钩子 ====================

    private void OnRelicTurnStartLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        var hero = player.Hero;
        _relicCandyUsedThisTurn.Remove(player.Id);
        _relicQuiverUsedThisTurn.Remove(player.Id);
        _relicSnakeReduction.Remove(player.Id);
        _relicGongReduction.Remove(player.Id);

        // 50074 时间怀表：倒地后下一轮开始立即满血复活，且本轮怪物时间静止，随后变为 50080(破碎)
        if (hero.Hp <= 0 && HasRelic(player, 50074))
        {
            hero.Hp = hero.MaxHp;
            hero.ReviveRoundNum = 0;
            hero.SelectRelics.Remove(50074);
            hero.SelectRelics[50080] = true;
            _timeWatchFreezeMonstersThisRound = true;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = hero.MaxHp, OriHp = 0, CurrHp = hero.MaxHp, RealChangeHp = hero.MaxHp, RealHp = hero.MaxHp, MaxHp = hero.MaxHp } });
            Console.WriteLine($"[Relic/50074] {player.Nick} 触发【时间怀表】满血复活，本轮怪物时间静止！");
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
            hero.Attack -= 1;
            effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
        }

        // 50034 大碗炖肉：5 格内所有友方获得 1 治愈并回复 1 血
        if (HasRelic(player, 50034))
        {
            foreach (var ally in Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 5))
            {
                AddCureStacksLocked(ally, 1, effects);
                if (ally.Hero.Hp < ally.Hero.MaxHp)
                {
                    int ori = ally.Hero.Hp;
                    ally.Hero.Hp += 1;
                    effects.Add(new HeroAttrEffect { PlayerId = ally.Id, Hp = new HeroHpChangeS2C { PlayerId = ally.Id, ChangeHp = 1, OriHp = ori, CurrHp = ally.Hero.Hp, RealChangeHp = 1, RealHp = ally.Hero.Hp, MaxHp = ally.Hero.MaxHp } });
                }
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
        }

        // 50083 循环往复：3 回合后自动送 1 个未持有的强化筹码
        if (_relicLoopDelayRounds.TryGetValue(player.Id, out int rem) && rem > 0)
        {
            rem--;
            if (rem == 0)
            {
                _relicLoopDelayRounds.Remove(player.Id);
                var pool = _configs.Relic?.Infos.Where(r => IsRelicEligibleForRandomPoolLocked(r, hero)).ToList();
                if (pool != null && pool.Count > 0)
                {
                    int giftRelic = pool[Random.Shared.Next(pool.Count)].Id;
                    hero.SelectRelics[giftRelic] = true;
                    ApplyFullRelicAcquireLocked(player, giftRelic, effects);
                    Console.WriteLine($"[Relic/50083] {player.Nick} 触发【循环往复】，自动获得筹码 {giftRelic}！");
                }
            }
            else
            {
                _relicLoopDelayRounds[player.Id] = rem;
            }
        }
        OnNewRelicTurnStartLocked(player, effects);
    }

    private void OnRelicTurnEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || player.Hero.Hp <= 0 || IsMonsterActor(player)) return;
        var hero = player.Hero;
        int limit = _configs.GetHandCardLimit(Room.MapType);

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
        OnNewRelicTurnEndLocked(player, effects);
    }

    // ==================== 4. 抽牌 / 移动 / 出牌 / 技能 / 转账筹码钩子 ====================

    private void OnPlayerGainCardRelicHookLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        // 50027 维生素药丸：每获得 1 张卡牌获得 1 层治愈
        if (HasRelic(player, 50027)) player.Hero.CureNum += 1;
        // 50056 惊涛御守：获得卡牌回复 1 点生命值
        if (HasRelic(player, 50056) && player.Hero.Hp > 0 && player.Hero.Hp < player.Hero.MaxHp)
            player.Hero.Hp += 1;
    }

    private void OnRelicAfterMoveLocked(Player player, int movePoints, LandType landedType, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player) || movePoints <= 0) return;
        int prevTotal = _relicTotalMoveAccum.GetValueOrDefault(player.Id);
        int nextTotal = prevTotal + movePoints;
        _relicTotalMoveAccum[player.Id] = nextTotal;

        // 50036 “8面”骰子：最终点数==8 得 8 星币；每累计 8 点移动得 1 薪资
        if (HasRelic(player, 50036))
        {
            if (movePoints == 8)
            {
                int ori = player.Hero.Gold;
                player.Hero.Gold += 8;
                effects.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = 8, OriGold = ori, CurrGold = player.Hero.Gold } });
            }
            int salaryTicks = (nextTotal / 8) - (prevTotal / 8);
            if (salaryTicks > 0) AddSalaryStacksLocked(player, salaryTicks, effects);
        }

        // 50054 梦想号模型：每累计 15 点移动，主动技能 CD -1
        if (HasRelic(player, 50054))
        {
            int cdTicks = (nextTotal / 15) - (prevTotal / 15);
            if (cdTicks > 0) ReduceHeroSkillCdLocked(player, cdTicks, effects);
        }

        // 50084 能量回收：每累计 5 点移动，获得 2 充能
        if (HasRelic(player, 50084))
        {
            int eTicks = (nextTotal / 5) - (prevTotal / 5);
            if (eTicks > 0) AddEnergyStacksLocked(player, eTicks * 2, effects);
        }

        // 50088 跃迁引擎：停在怪物突击门或疾行格时，获得 3 充能并下次移速 +2（延迟到下个自己回合开始生效）
        if (HasRelic(player, 50088) && (landedType == LandType.MonsterPursuit || landedType == LandType.MoveAgain))
        {
            AddEnergyStacksLocked(player, 3, effects);
            _nextTurnMoveBonus[player.Id] = _nextTurnMoveBonus.GetValueOrDefault(player.Id) + 2;
        }
    }

    private void OnRelicAfterEffectCardLocked(
        Player caster,
        int cardId,
        CardInfoConfigure cfg,
        Player target,
        bool dealtDamageToMonster,
        bool healedAlly,
        List<HeroAttrEffect> effects)
    {
        if (caster?.Hero == null || IsMonsterActor(caster)) return;
        var hero = caster.Hero;
        int limit = _configs.GetHandCardLimit(Room.MapType);

        int usedCount = _relicEffectCardCounter.GetValueOrDefault(caster.Id) + 1;
        _relicEffectCardCounter[caster.Id] = usedCount;

        // 50029 魔法秘典：每使用 3 张效果牌复制最后 1 张加入手牌
        if (HasRelic(caster, 50029) && usedCount % 3 == 0 && hero.Cards.Count < limit)
        {
            hero.Cards.Add(CreateCardInfo(cardId));
            effects.Add(BuildCardChangeEffect(caster.Id, hero));
        }

        // 50032 标记喷罐：使用效果牌对怪物造成伤害后 +1 标记
        if (HasRelic(caster, 50032) && dealtDamageToMonster && target != null && target.Hero.Hp > 0)
        {
            AddMarkStacksLocked(target, 1, effects);
        }

        // 50033 可口糖果：打牌 +1 治愈，满血时本回合出牌数 +1（每回合限 1 次）
        if (HasRelic(caster, 50033))
        {
            AddCureStacksLocked(caster, 1, effects);
            if (hero.Hp >= hero.MaxHp && _relicCandyUsedThisTurn.Add(caster.Id))
            {
                GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
            }
        }

        // 50035 小猪存钱罐：每使用 2 张效果牌得 3 星币
        if (HasRelic(caster, 50035) && usedCount % 2 == 0)
        {
            int ori = hero.Gold;
            hero.Gold += 3;
            effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = 3, OriGold = ori, CurrGold = hero.Gold } });
        }

        // 50041 友情徽章：治疗友方时双方 +2 治愈
        if (HasRelic(caster, 50041) && healedAlly && target != null && target.Id != caster.Id)
        {
            AddCureStacksLocked(caster, 2, effects);
            AddCureStacksLocked(target, 2, effects);
        }

        // 50047 魔法箭袋：每回合一次，对有标记的怪物用效果牌，+1 标记并复制回手
        if (HasRelic(caster, 50047) && target != null && IsMonsterActor(target) &&
            target.Hero.MarkNum > 0 && _relicQuiverUsedThisTurn.Add(caster.Id))
        {
            AddMarkStacksLocked(target, 1, effects);
            if (hero.Cards.Count < limit)
            {
                hero.Cards.Add(CreateCardInfo(cardId));
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
            }
        }

        // 50056 惊涛御守：使用效果牌受到 1 点伤害（铁处女免疫）
        if (HasRelic(caster, 50056) && hero.Hp > 1 && !IsAlanaDamageImmuneLocked(caster))
        {
            int ori = hero.Hp;
            hero.Hp -= 1;
            effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Hp = new HeroHpChangeS2C { PlayerId = caster.Id, ChangeHp = -1, OriHp = ori, CurrHp = hero.Hp, RealChangeHp = -1, RealHp = hero.Hp, MaxHp = hero.MaxHp } });
        }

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
            if (fc % 3 == 0 && _configs.Relic != null)
            {
                var pool = _configs.Relic.Infos.Where(r => IsRelicEligibleForRandomPoolLocked(r, hero)).ToList();
                if (pool.Count > 0)
                {
                    int g = pool[Random.Shared.Next(pool.Count)].Id;
                    hero.SelectRelics[g] = true;
                    ApplyFullRelicAcquireLocked(caster, g, effects);
                }
            }
        }

        // 50071 节日红包：使用高升炮(21009) 出牌 +1，每 3 张全队随机祝福(+6星币+回2血)
        if (HasRelic(caster, 50071) && cardId == 21009)
        {
            GrantExtraCardPlayThisTurnLocked(caster, 1, effects);
            int rc = _relicRocketCounter.GetValueOrDefault(caster.Id) + 1;
            _relicRocketCounter[caster.Id] = rc;
            if (rc % 3 == 0)
            {
                foreach (var p in Room.Players.Where(x => x.Hero != null && x.Hero.Hp > 0))
                {
                    int oriG = p.Hero.Gold;
                    p.Hero.Gold += 6;
                    effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = 6, OriGold = oriG, CurrGold = p.Hero.Gold } });
                }
            }
        }

        // 50094 采集篮：使用建筑牌 (21026~21031) 获得 1 张牌与 3 星币
        if (HasRelic(caster, 50094) && cardId >= 21026 && cardId <= 21031)
        {
            int ori = hero.Gold;
            hero.Gold += 3;
            effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = 3, OriGold = ori, CurrGold = hero.Gold } });
            if (hero.Cards.Count < limit)
            {
                DrawCardsIntoHero(hero, 1, null);
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
            }
        }
        OnNewRelicAfterEffectCardLocked(caster, cardId, effects);
    }

    private void OnRelicAfterSkillUsedLocked(Player caster, List<HeroAttrEffect> effects, List<Player> killedMonsters)
    {
        if (caster?.Hero == null || IsMonsterActor(caster)) return;
        var hero = caster.Hero;
        int limit = _configs.GetHandCardLimit(Room.MapType);

        // 50030 手持风扇-小 & 50048 手持风扇-大：6 格内怪物 +1 标记（大风扇还抽 1 牌）
        if (HasRelic(caster, 50030) || HasRelic(caster, 50048))
        {
            foreach (var m in Room.Monsters.Where(x => x.Hero != null && x.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, x.Hero.NodeId) <= 6))
            {
                AddMarkStacksLocked(m, 1, effects);
            }
            if (HasRelic(caster, 50048) && hero.Cards.Count < limit)
            {
                DrawCardsIntoHero(hero, 1, null);
                effects.Add(BuildCardChangeEffect(caster.Id, hero));
            }
        }

        // 50055 三叉戟：给一名友方永久 +1 攻 +1 防
        if (HasRelic(caster, 50055))
        {
            var ally = Room.Players.FirstOrDefault(p => p.Id != caster.Id && p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId) ?? caster;
            ally.Hero.Attack += 1;
            ally.Hero.Defense += 1;
            effects.Add(new HeroAttrEffect { PlayerId = ally.Id, Atk = new HeroAtkChangeS2C { PlayerId = ally.Id, CurrAtk = ally.Hero.Attack } });
            effects.Add(new HeroAttrEffect { PlayerId = ally.Id, Def = new HeroDefChangeS2C { PlayerId = ally.Id, CurrDef = ally.Hero.Defense } });
        }

        // 50061 小鲤鱼玩偶：+1 层反击
        if (HasRelic(caster, 50061)) AddCounterStacksLocked(caster, 1, effects);

        // 50067 飞羽手环：获得 1 张彩羽 (21020)
        if (HasRelic(caster, 50067) && hero.Cards.Count < limit)
        {
            hero.Cards.Add(CreateCardInfo(21020));
            effects.Add(BuildCardChangeEffect(caster.Id, hero));
        }

        // 50070 大铜锣：4 格内所有友方本轮攻击 +1、受伤 -1
        if (HasRelic(caster, 50070))
        {
            foreach (var ally in Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 4))
            {
                _relicGongReduction[ally.Id] = 1;
                _turnTempAtk[ally.Id] = _turnTempAtk.GetValueOrDefault(ally.Id) + 1;
                ally.Hero.Attack += 1;
                effects.Add(new HeroAttrEffect { PlayerId = ally.Id, Atk = new HeroAtkChangeS2C { PlayerId = ally.Id, CurrAtk = ally.Hero.Attack } });
            }
        }

        // 50087 电击手套：3 格内所有怪物 2 伤，每命中 1 只本轮攻击 +2 并 +1 充能
        if (HasRelic(caster, 50087))
        {
            int hits = 0;
            foreach (var m in Room.Monsters.Where(x => x.Hero != null && x.Hero.Hp > 0 && _board.GetDistance(hero.NodeId, x.Hero.NodeId) <= 3).ToList())
            {
                hits++;
                int ori = m.Hero.Hp;
                m.Hero.Hp = Math.Max(0, ori - 2);
                effects.Add(new HeroAttrEffect { PlayerId = m.Id, Hp = new HeroHpChangeS2C { PlayerId = m.Id, ChangeHp = m.Hero.Hp - ori, OriHp = ori, CurrHp = m.Hero.Hp, RealChangeHp = m.Hero.Hp - ori, RealHp = m.Hero.Hp, MaxHp = m.Hero.MaxHp, Killer = m.Hero.Hp == 0 ? caster.Id : 0 } });
                if (m.Hero.Hp == 0)
                {
                    HandleHeroKilledLocked(caster, m, effects);
                    killedMonsters.Add(m);
                }
            }
            if (hits > 0)
            {
                _turnTempAtk[caster.Id] = _turnTempAtk.GetValueOrDefault(caster.Id) + hits * 2;
                hero.Attack += hits * 2;
                effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Atk = new HeroAtkChangeS2C { PlayerId = caster.Id, CurrAtk = hero.Attack } });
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
        // 50041 友情徽章：转账双方 +2 治愈
        if (HasRelic(sender, 50041))
        {
            AddCureStacksLocked(sender, 2, effects);
            AddCureStacksLocked(receiver, 2, effects);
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
        // 50071 节日红包：转账后获得 1 张高升炮(21009)
        if (HasRelic(sender, 50071) && sender.Hero.Cards.Count < _configs.GetHandCardLimit(Room.MapType))
        {
            sender.Hero.Cards.Add(CreateCardInfo(21009));
            effects.Add(BuildCardChangeEffect(sender.Id, sender.Hero));
        }
        // 50093 汉娜人偶：转账后 +1 层罪证
        if (HasRelic(sender, 50093)) AddCrimeStacksLocked(sender, 1, effects);
        OnNewRelicGoldTransferLocked(sender, receiver, effects);
    }

    // ==================== 5. 战斗全程筹码钩子 (开战/减伤/免死/命中/闪避/放过) ====================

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
            bool halfHp = ah.MaxHp > 0 && ah.Hp * 2 <= ah.MaxHp;
            bool fullHp = ah.Hp >= ah.MaxHp;

            // 50009 夹心饼干-美味：每 2 点额外最大生命值 +1 攻
            if (HasRelic(attacker, 50009))
            {
                int baseMax = _baseMaxHpSnapshot.GetValueOrDefault(attacker.Id, 10);
                int extraHp = Math.Max(0, ah.MaxHp - baseMax);
                atkAdd += extraHp / 2;
            }
            // 50010/50011 美工刀：满血 +2/+4 攻，且额外加上治愈层数的攻击
            if (HasRelic(attacker, 50010))
            {
                if (fullHp) atkAdd += 2;
                atkAdd += ah.CureNum;
            }
            if (HasRelic(attacker, 50011))
            {
                if (fullHp) atkAdd += 4;
                atkAdd += ah.CureNum;
            }
            // 50013 手电筒-强光：攻击怪物时每 4 层薪资 +1 攻
            if (HasRelic(attacker, 50013) && IsMonsterActor(defender))
                atkAdd += _actorSalaryStacks.GetValueOrDefault(attacker.Id) / 4;
            // 50024 肾上腺素-高效
            if (halfHp && HasRelic(attacker, 50024)) { atkAdd += 8; noCounter = true; }
            // 50038 复仇之戟：有青之诅咒 +5 攻
            if (HasRelic(attacker, 50038) && ah.Buffs.Values.Any(b => b.BuffId == 10091202)) atkAdd += 5;
            // 50043 星币锤：星币 > 20 加 30% 星币攻击并消耗 6 星币
            if (HasRelic(attacker, 50043) && ah.Gold > 20)
            {
                atkAdd += Math.Max(1, ah.Gold * 30 / 100);
                int oriG = ah.Gold;
                ah.Gold = Math.Max(0, ah.Gold - 6);
                preEffects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Gold = new HeroGoldChangeS2C { PlayerId = attacker.Id, ChangeGold = ah.Gold - oriG, OriGold = oriG, CurrGold = ah.Gold } });
            }
            // 50044 鹰眼瞄具：先 +1 标记，再加目标标记层数 * 2 的攻击
            if (HasRelic(attacker, 50044))
            {
                int m = AddMarkStacksLocked(defender, 1, preEffects);
                atkAdd += m * 2;
            }
            // 50052 普通瞄具：攻击时 +1 标记
            if (HasRelic(attacker, 50052)) AddMarkStacksLocked(defender, 1, preEffects);
            // 50049 佐茶蛋糕：攻击茶壶(1023/1024) 攻击 +1
            if (HasRelic(attacker, 50049) && (defender.Hero.HeroId == 1023 || defender.Hero.HeroId == 1024)) atkAdd += 1;
            // 50059 交错双鲤：不可反击
            if (HasRelic(attacker, 50059)) noCounter = true;
            // 50061 小鲤鱼玩偶：反击时永久 +1 攻 +1 防
            if (isFightBack && HasRelic(attacker, 50061))
            {
                ah.Attack += 1;
                ah.Defense += 1;
                preEffects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Atk = new HeroAtkChangeS2C { PlayerId = attacker.Id, CurrAtk = ah.Attack } });
                preEffects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Def = new HeroDefChangeS2C { PlayerId = attacker.Id, CurrDef = ah.Defense } });
            }
            // 50072/50075 心智加攻
            int mind = _actorMindStacks.GetValueOrDefault(attacker.Id, 3);
            if (HasRelic(attacker, 50072) && mind >= 3) atkAdd += 2;
            if (HasRelic(attacker, 50075) && mind >= 3) atkAdd += 2;
            // 50073 运动手环：防御方减速时 +4 攻
            if (HasRelic(attacker, 50073) && _turnMoveBonus.GetValueOrDefault(defender.Id) < 0) atkAdd += 4;
            // 50082 磨刀石：半血 +4 攻
            if (halfHp && HasRelic(attacker, 50082)) atkAdd += 4;
            // 50085 电流剑：充能 > 7 时 +2 攻
            if (HasRelic(attacker, 50085) && _actorEnergyStacks.GetValueOrDefault(attacker.Id) > 7) atkAdd += 2;
            // 50092 放大镜：每层罪证 +1 攻(最高 4)
            if (HasRelic(attacker, 50092)) atkAdd += Math.Min(4, _actorCrimeStacks.GetValueOrDefault(attacker.Id));
            // 50096 完美的树枝：每层超强精力 +2 攻
            if (HasRelic(attacker, 50096)) atkAdd += _actorSuperEnergyStacks.GetValueOrDefault(attacker.Id) * 2;
        }

        if (!IsMonsterActor(defender) && defender.Hero != null)
        {
            var dh = defender.Hero;
            // 50038 复仇之戟：赤红之毒 +5 防
            if (HasRelic(defender, 50038) && dh.Buffs.Values.Any(b => b.BuffId == 10081102)) defAdd += 5;
            // 50040 缓冲盾牌：被攻击获得 2 治愈与 3 星币
            if (HasRelic(defender, 50040))
            {
                AddCureStacksLocked(defender, 2, preEffects);
                int o = dh.Gold;
                dh.Gold += 3;
                preEffects.Add(new HeroAttrEffect { PlayerId = defender.Id, Gold = new HeroGoldChangeS2C { PlayerId = defender.Id, ChangeGold = 3, OriGold = o, CurrGold = dh.Gold } });
            }
            // 50051 精品剑盾：有罪证/问题学生 +4 防
            if (HasRelic(defender, 50051) && _actorCrimeStacks.GetValueOrDefault(defender.Id) > 0) defAdd += 4;
            // 50069 孔雀扇：被挑战时消耗 3 温焰，+1 反击并回 3 血
            if (HasRelic(defender, 50069) && _actorWarmFlameStacks.GetValueOrDefault(defender.Id) >= 3)
            {
                _actorWarmFlameStacks[defender.Id] -= 3;
                AddCounterStacksLocked(defender, 1, preEffects);
                int heal = Math.Min(3, dh.MaxHp - dh.Hp);
                if (heal > 0)
                {
                    int o = dh.Hp;
                    dh.Hp += heal;
                    preEffects.Add(new HeroAttrEffect { PlayerId = defender.Id, Hp = new HeroHpChangeS2C { PlayerId = defender.Id, ChangeHp = heal, OriHp = o, CurrHp = dh.Hp, RealChangeHp = heal, RealHp = dh.Hp, MaxHp = dh.MaxHp } });
                }
            }
            // 50072 电击枪：心智 >= 3 时 +2 防
            if (HasRelic(defender, 50072) && _actorMindStacks.GetValueOrDefault(defender.Id, 3) >= 3) defAdd += 2;
            // 50092 放大镜：每层罪证 +1 防(最高 4)
            if (HasRelic(defender, 50092)) defAdd += Math.Min(4, _actorCrimeStacks.GetValueOrDefault(defender.Id));
            // 50096 完美的树枝：被挑战失去 1 层超强精力
            if (HasRelic(defender, 50096) && _actorSuperEnergyStacks.GetValueOrDefault(defender.Id) > 0)
                _actorSuperEnergyStacks[defender.Id] -= 1;
        }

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
        // 50086 安全气囊：若受到致命伤害且有 >= 6 充能，消耗 6 充能免除全部伤害！
        if (d >= defender.Hero.Hp && HasRelic(defender, 50086) && _actorEnergyStacks.GetValueOrDefault(defender.Id) >= 6)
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
            if (HasRelic(attacker, 50069)) _actorWarmFlameStacks[attacker.Id] = _actorWarmFlameStacks.GetValueOrDefault(attacker.Id) + 2; // 孔雀扇 +2 温焰
            if (HasRelic(attacker, 50085)) AddEnergyStacksLocked(attacker, 2, effects); // 电流剑 +2 充能

            // 50091 电磁炮：挑战怪物后，若有 >= 4 充能则消耗 4 充能对目标格所有怪造成 50% 攻击伤害
            if (IsMonsterActor(defender) && HasRelic(attacker, 50091) && _actorEnergyStacks.GetValueOrDefault(attacker.Id) >= 4)
            {
                AddEnergyStacksLocked(attacker, -4, effects);
                int aoeDmg = Math.Max(1, attacker.Hero.Attack / 2);
                int targetNode = defender.Hero.NodeId;
                foreach (var m in Room.Monsters.Where(x => x.Hero != null && x.Hero.Hp > 0 && x.Hero.NodeId == targetNode).ToList())
                {
                    int o = m.Hero.Hp;
                    m.Hero.Hp = Math.Max(0, o - aoeDmg);
                    effects.Add(new HeroAttrEffect { PlayerId = m.Id, Hp = new HeroHpChangeS2C { PlayerId = m.Id, ChangeHp = m.Hero.Hp - o, OriHp = o, CurrHp = m.Hero.Hp, RealChangeHp = m.Hero.Hp - o, RealHp = m.Hero.Hp, MaxHp = m.Hero.MaxHp, Killer = m.Hero.Hp == 0 ? attacker.Id : 0 } });
                    if (m.Hero.Hp == 0 && m.Id != defender.Id)
                    {
                        HandleHeroKilledLocked(attacker, m, effects);
                        extraKilledMonsters.Add(m);
                    }
                }
            }
        }

        // 防御方受击 / 闪避钩子
        if (!IsMonsterActor(defender))
        {
            if (dodgedSuccess && HasRelic(defender, 50065)) // 优雅之羽：闪避成功 +1 攻(最多 4 层)
            {
                int cur = _relicDodgeAtkStacks.GetValueOrDefault(defender.Id);
                if (cur < 4)
                {
                    _relicDodgeAtkStacks[defender.Id] = cur + 1;
                    defender.Hero.Attack += 1;
                    effects.Add(new HeroAttrEffect { PlayerId = defender.Id, Atk = new HeroAtkChangeS2C { PlayerId = defender.Id, CurrAtk = defender.Hero.Attack } });
                }
            }
            if (realDmg > 0)
            {
                if (HasRelic(defender, 50053)) // 大铁锚：受伤攻击 +1
                {
                    _relicAnchorTempAtk[defender.Id] = _relicAnchorTempAtk.GetValueOrDefault(defender.Id) + 1;
                    defender.Hero.Attack += 1;
                    effects.Add(new HeroAttrEffect { PlayerId = defender.Id, Atk = new HeroAtkChangeS2C { PlayerId = defender.Id, CurrAtk = defender.Hero.Attack } });
                }
                if (HasRelic(defender, 50060)) // 小蛇玩偶：受伤后减伤 2、本轮攻击 +2
                {
                    _relicSnakeReduction[defender.Id] = 2;
                    _turnTempAtk[defender.Id] = _turnTempAtk.GetValueOrDefault(defender.Id) + 2;
                    defender.Hero.Attack += 2;
                    effects.Add(new HeroAttrEffect { PlayerId = defender.Id, Atk = new HeroAtkChangeS2C { PlayerId = defender.Id, CurrAtk = defender.Hero.Attack } });
                }
                if (HasRelic(defender, 50086)) AddEnergyStacksLocked(defender, 1, effects); // 安全气囊：受伤 +1 充能
            }
            // 50063 重生人偶：被击倒后攻击、防御、血量上限永久 +1
            if (defenderDied && HasRelic(defender, 50063))
            {
                defender.Hero.Attack += 1;
                defender.Hero.Defense += 1;
                defender.Hero.MaxHp += 1;
                effects.Add(new HeroAttrEffect { PlayerId = defender.Id, Atk = new HeroAtkChangeS2C { PlayerId = defender.Id, CurrAtk = defender.Hero.Attack } });
                effects.Add(new HeroAttrEffect { PlayerId = defender.Id, Def = new HeroDefChangeS2C { PlayerId = defender.Id, CurrDef = defender.Hero.Defense } });
            }
        }

        // 击杀怪物钩子
        if (defenderDied && IsMonsterActor(defender) && !IsMonsterActor(attacker))
        {
            if (HasRelic(attacker, 50037)) // 诅咒之剑：每击倒 1 怪永久攻击 +1
            {
                attacker.Hero.Attack += 1;
                effects.Add(new HeroAttrEffect { PlayerId = attacker.Id, Atk = new HeroAtkChangeS2C { PlayerId = attacker.Id, CurrAtk = attacker.Hero.Attack } });
            }
            if (HasRelic(attacker, 50072) && defender.Hero.MonsterType == Hero.Types.MonsterType.PveEliteMonster)
            {
                ChangeMindStacksLocked(attacker, 1, effects); // 电击枪：击倒精英 +1 心智
            }
        }
    }

    private void OnRelicSpareMonsterLocked(Player player, Player monster, List<HeroAttrEffect> effects, List<Player> killedMonsters)
    {
        if (player?.Hero == null || monster?.Hero == null || !IsMonsterActor(monster)) return;
        int dmg = 0;
        if (HasRelic(player, 50078)) // 紫色飞星：放过怪造成 1 伤 + 1 薪资
        {
            dmg += 1;
            AddSalaryStacksLocked(player, 1, effects);
        }
        if (HasRelic(player, 50079)) // 金色飞星：放过怪造成 2 伤 + 1 薪资（若为 Boss 额外加薪资层数伤）
        {
            int sal = AddSalaryStacksLocked(player, 1, effects);
            dmg += 2;
            if (monster.Hero.MonsterType == Hero.Types.MonsterType.PveBoss) dmg += sal;
        }
        if (dmg > 0)
        {
            int o = monster.Hero.Hp;
            monster.Hero.Hp = Math.Max(0, o - dmg);
            effects.Add(new HeroAttrEffect { PlayerId = monster.Id, Hp = new HeroHpChangeS2C { PlayerId = monster.Id, ChangeHp = monster.Hero.Hp - o, OriHp = o, CurrHp = monster.Hero.Hp, RealChangeHp = monster.Hero.Hp - o, RealHp = monster.Hero.Hp, MaxHp = monster.Hero.MaxHp, Killer = monster.Hero.Hp == 0 ? player.Id : 0 } });
            if (monster.Hero.Hp == 0)
            {
                HandleHeroKilledLocked(player, monster, effects);
                killedMonsters.Add(monster);
            }
        }
    }
}
