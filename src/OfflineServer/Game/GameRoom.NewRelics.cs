using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// 12.08 新版本新增筹码引擎（50097 ~ 50103）：
/// - 82016 异变图书馆线索进化体系：50097 未解的形态 -> 50098 魔法扫帚 / 50099 小白鸟 / 50100 仪礼剑 / 50101 花型头饰
/// - 82012 魔法学院专属筹码：50102 甜点旗帜 / 50103 剑盾挂坠
/// - 统一抽池 MapLimit 过滤（严格排除 81005 剧情专属哨兵及非当前地图专属筹码）
/// </summary>
public sealed partial class GameRoom
{
    private const int RelicIdUnresolvedForm = 50097;     // 未解的形态 (Blue, MapLimit=[81005])
    private const int RelicIdMagicBroom = 50098;         // 魔法扫帚 (Orange, MapLimit=[81005])
    private const int RelicIdLittleWhiteBird = 50099;    // 小白鸟 (Orange, MapLimit=[81005])
    private const int RelicIdRitualSword = 50100;        // 仪礼剑 (Orange, MapLimit=[81005])
    private const int RelicIdFlowerHeadwear = 50101;     // 花型头饰 (Orange, MapLimit=[81005])
    private const int RelicIdDessertBanner = 50102;      // 甜点旗帜 (Orange, MapLimit=[82012])
    private const int RelicIdSwordShieldPendant = 50103; // 剑盾挂坠 (Purple, MapLimit=[82012])

    private const int BuffIdRelic50097 = 5009701; // 未解的形态（隐藏）
    private const int BuffIdRelic50098 = 5009801; // 魔法扫帚（显式，Progress=累计转账次数）
    private const int BuffIdRelic50099 = 5009901; // 小白鸟（显式，Progress=累计主动挑战加攻层数）
    private const int BuffIdRelic50100 = 5010001; // 仪礼剑（显式，Progress=当前造成伤害加成，初始为1）
    private const int BuffIdRelic50101 = 5010101; // 花型头饰（隐藏）
    private const int BuffIdRelic50102 = 5010201; // 甜点旗帜（显式，Progress=本回合使用巧克力蛋糕叠加造伤层数）
    private const int BuffIdRelic50103 = 5010301; // 剑盾挂坠（隐藏）

    private const int RelicNonRandomPoolMapLimit = 81005; // 官方禁止进常规随机池哨兵 ID
    private const int CardIdChocolateCake = 20002;        // 巧克力蛋糕

    private readonly Dictionary<long, int> _relic50098TransferCount = new();
    private readonly Dictionary<long, int> _relic50099TriggerCount = new();
    private readonly Dictionary<long, int> _relic50100DamageBonus = new();
    private readonly Dictionary<long, int> _relic50100UseTime = new();
    private readonly Dictionary<long, int> _relic50102TurnDmgBonus = new();
    private readonly HashSet<long> _relic50103CounterUsedThisRound = new();

    /// <summary>
    /// 重置 12.08 新增筹码的全部局内运行态（在房间开局/重置时调用）。
    /// </summary>
    private void ResetNewRelicsStateLocked()
    {
        _relic50098TransferCount.Clear();
        _relic50099TriggerCount.Clear();
        _relic50100DamageBonus.Clear();
        _relic50100UseTime.Clear();
        _relic50102TurnDmgBonus.Clear();
        _relic50103CounterUsedThisRound.Clear();
    }

    /// <summary>
    /// 严格判断角色当前是否「有效持有」指定筹码（SelectRelics[id] == true）。
    /// 官服中 50097 进化为 50098~50101 时会将 SelectRelics[50097] 置为 false 而非移除键，
    /// 因此不能用 ContainsKey 代替有效性判断。
    /// </summary>
    private static bool HasActiveRelic(Player player, int relicId) =>
        player?.Hero != null &&
        player.Hero.SelectRelics.TryGetValue(relicId, out bool active) &&
        active;

    /// <summary>
    /// 统一校验某个筹码是否允许进入当前对局的随机抽池（商店三选一 / 升星三选一 / 50083 循环往复 / 50067 飞羽手环）。
    /// 严格排除：
    /// 1) 50080（时间怀表失效占位）；
    /// 2) 玩家已持有或曾持有已转化失效的筹码（如 50097:false）；
    /// 3) MapLimit 包含 81005 的剧情专属筹码（50097~50101）；
    /// 4) 配置了 MapLimit 但不包含当前房间 MapId 的跨图专属筹码（如非 82012 排除 50102/50103）。
    /// </summary>
    private bool IsRelicEligibleForRandomPoolLocked(RelicInfoConfigure relic, Hero hero, HashSet<int> excludeIds = null)
    {
        if (relic == null) return false;
        if (relic.Id == 50080) return false;
        if (hero != null && hero.SelectRelics.ContainsKey(relic.Id)) return false;
        if (excludeIds != null && excludeIds.Contains(relic.Id)) return false;
        if (relic.MapLimit.Count > 0)
        {
            if (relic.MapLimit.Contains(RelicNonRandomPoolMapLimit)) return false;
            if (Room != null && !relic.MapLimit.Contains(Room.MapId)) return false;
        }
        return true;
    }

    private Buff CreateNewRelicBuffLocked(int buffId, int relicId, int keepRound, int progress, int useTime = 0)
    {
        var buff = CreateBuff(buffId, keepRound, progress, buff_source.Types.source.Relic, relicId);
        buff.Priority = 100;
        buff.UseTime = useTime;
        buff.Chain.Add(new buff_source { S = buff_source.Types.source.Relic, Id = relicId });
        return buff;
    }

    private Buff EnsureNewRelicBuffLocked(Hero hero, int buffId, int relicId, int keepRound, int progress, int useTime, List<HeroAttrEffect> effects, long playerId)
    {
        var existing = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
        if (existing != null)
        {
            existing.KeepRound = keepRound;
            existing.Progress = progress;
            existing.UseTime = useTime;
            if (existing.Source == null)
            {
                existing.Source = new buff_source { S = buff_source.Types.source.Relic, Id = relicId };
            }
            effects.Add(new HeroAttrEffect
            {
                PlayerId = playerId,
                Buff = new HeroBuffChangeS2C
                {
                    PlayerId = playerId,
                    Buff = existing.Clone(),
                    Op = HeroBuffChangeS2C.Types.Oper.Update
                }
            });
            return existing;
        }

        var created = CreateNewRelicBuffLocked(buffId, relicId, keepRound, progress, useTime);
        hero.Buffs[created.UniqueId] = created;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = playerId,
            Buff = new HeroBuffChangeS2C
            {
                PlayerId = playerId,
                Buff = created.Clone(),
                Op = HeroBuffChangeS2C.Types.Oper.Insert
            }
        });
        return created;
    }

    private void RemoveNewRelicBuffLocked(Hero hero, int buffId, List<HeroAttrEffect> effects, long playerId)
    {
        var existing = hero.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
        if (existing == null) return;
        if (existing.Source == null)
        {
            existing.Source = new buff_source { S = buff_source.Types.source.Relic, Id = buffId / 100 };
        }
        hero.Buffs.Remove(existing.UniqueId);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = playerId,
            Buff = new HeroBuffChangeS2C
            {
                PlayerId = playerId,
                Buff = existing.Clone(),
                Op = HeroBuffChangeS2C.Types.Oper.Delete
            }
        });
    }

    private void AppendAddMoveSyncEffectLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        int totalMoveBonus = GetEffectiveMoveBonusLocked(player);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            AddMove = new HeroAddMoveChangeS2C
            {
                PlayerId = player.Id,
                CurrAddMove = Math.Max(0, totalMoveBonus),
                CurrDecMove = Math.Max(0, -totalMoveBonus)
            }
        });
    }

    // ==================== 1. 动态属性计算钩子 ====================

    /// <summary>
    /// 12.08 新增筹码提供的常驻移动速度加成：
    /// - 50097 未解的形态：+1
    /// - 50098 魔法扫帚：+2，且每累计转账 2 次额外 +1
    /// </summary>
    private int GetNewRelicMoveBonusLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return 0;
        int bonus = 0;
        if (HasActiveRelic(player, RelicIdUnresolvedForm))
        {
            bonus += 1;
        }
        if (HasActiveRelic(player, RelicIdMagicBroom))
        {
            bonus += 2 + (_relic50098TransferCount.GetValueOrDefault(player.Id) / 2);
        }
        return bonus;
    }

    /// <summary>
    /// 12.08 新增筹码提供的每回合出牌上限加成：
    /// - 50101 花型头饰：出牌数 +1
    /// </summary>
    private int GetNewRelicExtraUseCardMaxLocked(Player player)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return 0;
        return HasActiveRelic(player, RelicIdFlowerHeadwear) ? 1 : 0;
    }

    /// <summary>
    /// 12.08 新增筹码提供的「所有来源造成伤害加成」（战斗伤害、效果牌伤害、技能伤害统一适用，排除自伤）：
    /// - 50100 仪礼剑：基础 +1，每次被击倒后永久额外 +1
    /// - 50102 甜点旗帜：本回合每使用 1 张巧克力蛋糕(20002)，本回合造成伤害 +1
    /// 注意：仅当原始伤害 > 0 时叠加（闪避成功 0 伤不触发）。
    /// </summary>
    private int GetNewRelicAllDamageBonusLocked(Player attacker, Player target, bool recordUsage = false)
    {
        if (attacker?.Hero == null || IsMonsterActor(attacker)) return 0;
        if (target != null && target.Id == attacker.Id) return 0;

        int bonus = attacker.Hero.HeroId == 129 ? Layers(target, 1291202) : 0;
        if (HasActiveRelic(attacker, RelicIdRitualSword))
        {
            int swordBonus = _relic50100DamageBonus.TryGetValue(attacker.Id, out int stored)
                ? Math.Max(1, stored)
                : 1;
            bonus += swordBonus;

            if (recordUsage)
            {
                int nextUse = _relic50100UseTime.GetValueOrDefault(attacker.Id) + 1;
                _relic50100UseTime[attacker.Id] = nextUse;
                var buff = attacker.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == BuffIdRelic50100);
                if (buff != null)
                {
                    buff.UseTime = nextUse;
                }
            }
        }

        if (HasActiveRelic(attacker, RelicIdDessertBanner))
        {
            int bannerBonus = _relic50102TurnDmgBonus.GetValueOrDefault(attacker.Id);
            if (bannerBonus > 0)
            {
                bonus += bannerBonus;
            }
        }

        return bonus;
    }

    // ==================== 2. 获取与进化替换钩子 ====================

    /// <summary>
    /// 获得 12.08 新增筹码（50097 ~ 50103）时的 Buff 挂载与即时面板同步。
    /// 供 ApplyFullRelicAcquireLocked 末尾调用。
    /// </summary>
    private void ApplyNewRelicAcquireLocked(Player player, int relicId, List<HeroAttrEffect> effects)
    {
        var hero = player?.Hero;
        if (hero == null || IsMonsterActor(player)) return;

        switch (relicId)
        {
            case RelicIdUnresolvedForm: // 50097 未解的形态：移速 +1，挂隐藏 Buff 5009701
                EnsureNewRelicBuffLocked(hero, BuffIdRelic50097, RelicIdUnresolvedForm, 0, 0, 0, effects, player.Id);
                AppendAddMoveSyncEffectLocked(player, effects);
                break;

            case RelicIdMagicBroom: // 50098 魔法扫帚：移速 +2，挂显式 Buff 5009801
                _relic50098TransferCount.TryAdd(player.Id, 0);
                EnsureNewRelicBuffLocked(hero, BuffIdRelic50098, RelicIdMagicBroom, 0, _relic50098TransferCount[player.Id], _relic50098TransferCount[player.Id], effects, player.Id);
                AppendAddMoveSyncEffectLocked(player, effects);
                break;

            case RelicIdLittleWhiteBird: // 50099 小白鸟：挂显式 Buff 5009901（初始 Progress=0）
                _relic50099TriggerCount.TryAdd(player.Id, 0);
                EnsureNewRelicBuffLocked(hero, BuffIdRelic50099, RelicIdLittleWhiteBird, 0, _relic50099TriggerCount[player.Id], _relic50099TriggerCount[player.Id], effects, player.Id);
                break;

            case RelicIdRitualSword: // 50100 仪礼剑：造成伤害 +1，挂显式 Buff 5010001（官服实测初始 Progress=1）
                if (!_relic50100DamageBonus.ContainsKey(player.Id))
                {
                    _relic50100DamageBonus[player.Id] = 1;
                }
                _relic50100UseTime.TryAdd(player.Id, 0);
                EnsureNewRelicBuffLocked(hero, BuffIdRelic50100, RelicIdRitualSword, 0, _relic50100DamageBonus[player.Id], _relic50100UseTime[player.Id], effects, player.Id);
                break;

            case RelicIdFlowerHeadwear: // 50101 花型头饰：出牌上限 +1，挂隐藏 Buff 5010101
                EnsureNewRelicBuffLocked(hero, BuffIdRelic50101, RelicIdFlowerHeadwear, 0, 0, 0, effects, player.Id);
                hero.UseCardMaxNum = Math.Min(MaxUseCardNumCap, Math.Max(hero.UseCardMaxNum + 1, GetPlayerUseCardMaxNum(player)));
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    UseCardNum = new HeroUseCardNumChangeS2C
                    {
                        PlayerId = player.Id,
                        UseCardNum = Math.Max(0, hero.UseCardMaxNum - _turnCardUsedCount.GetValueOrDefault(player.Id)),
                        UseCardMaxNum = hero.UseCardMaxNum
                    }
                });
                break;

            case RelicIdDessertBanner: // 50102 甜点旗帜：获取即挂载常驻 5010201 (Progress=0)
                _relic50102TurnDmgBonus.TryAdd(player.Id, 0);
                EnsureNewRelicBuffLocked(hero, BuffIdRelic50102, RelicIdDessertBanner, 0, _relic50102TurnDmgBonus[player.Id], 0, effects, player.Id);
                break;

            case RelicIdSwordShieldPendant: // 50103 剑盾挂坠：攻击 +1、防御 +1，挂隐藏 Buff 5010301
                EnsureNewRelicBuffLocked(hero, BuffIdRelic50103, RelicIdSwordShieldPendant, 0, 0, 0, effects, player.Id);
                hero.Attack += 1;
                hero.Defense += 1;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack }
                });
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense }
                });
                break;
        }
    }

    /// <summary>
    /// 移除/失效 50097【未解的形态】：按官服协议将 SelectRelics[50097] 置为 false，删除 Buff 5009701，
    /// 并同步回退移动速度加成与攻防面板（供 82016 线索 3 条进化流程调用）。
    /// </summary>
    private void RemoveUnresolvedFormRelicLocked(Player player, List<HeroAttrEffect> effects)
    {
        var hero = player?.Hero;
        if (hero == null || !HasActiveRelic(player, RelicIdUnresolvedForm)) return;

        hero.SelectRelics[RelicIdUnresolvedForm] = false;
        RemoveNewRelicBuffLocked(hero, BuffIdRelic50097, effects, player.Id);
        AppendAddMoveSyncEffectLocked(player, effects);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack }
        });
        effects.Add(new HeroAttrEffect
        {
            PlayerId = player.Id,
            Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense }
        });
    }

    /// <summary>
    /// 完整执行官服 82016 协议流的「50097 未解的形态 -> 50098~50101」单人进化转化：
    /// 1) 删除 5009701 并推送 Cause=SelectRelic(50097) 属性更新；
    /// 2) 广播 SelectRelicS2C(targetRelicId)；
    /// 3) 写入 SelectRelics[targetRelicId]=true，挂载新筹码 Buff 与属性并推送 Cause=SelectRelic(targetRelicId)；
    /// 4) 广播 SyncRelicsS2C（包含 50097:false 与 targetRelicId:true）。
    /// </summary>
    private async Task EvolveUnresolvedFormRelicLockedAsync(Player player, int targetRelicId)
    {
        var hero = player?.Hero;
        if (hero == null || targetRelicId <= 0) return;

        // 1. 若持有 50097，先删除 5009701 并将其置为 false
        var removeEffects = new List<HeroAttrEffect>();
        RemoveUnresolvedFormRelicLocked(player, removeEffects);
        if (removeEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.SelectRelic, RelicIdUnresolvedForm, removeEffects);
        }

        // 2. 广播 SelectRelicS2C
        await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C
        {
            PlayerId = player.Id,
            RelicId = targetRelicId,
            IsReroll = false
        });

        // 3. 写入并激活目标筹码
        hero.SelectRelics[targetRelicId] = true;
        var acquireEffects = new List<HeroAttrEffect>();
        ApplyFullRelicAcquireLocked(player, targetRelicId, acquireEffects);
        if (acquireEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.SelectRelic, targetRelicId, acquireEffects);
        }

        // 4. 同步全量筹码字典（含 50097:false 与新筹码:true）
        var sync = new SyncRelicsS2C { PlayerId = player.Id };
        foreach (var kv in hero.SelectRelics)
        {
            sync.SelectRelics[kv.Key] = kv.Value;
        }
        await _sink.SendPushAsync(CmdIds.SyncRelicsS2C, sync);
        Console.WriteLine($"[Relic/Evolve] {player.Nick} 的【未解的形态(50097)】进化为筹码 {targetRelicId}");
    }

    // ==================== 3. 轮次开始 / 回合开始 / 回合结束钩子 ====================

    /// <summary>
    /// 每轮开始时调用（StartRoundAsync 中调用）：重置 50103【剑盾挂坠】每轮首次反击计数。
    /// </summary>
    private void OnNewRelicRoundStartLocked()
    {
        _relic50103CounterUsedThisRound.Clear();
    }

    /// <summary>
    /// 玩家回合开始时调用（OnRelicTurnStartLocked 中玩家存活分支末尾调用）：
    /// - 50101 花型头饰：使手牌数最少的所有存活友方角色（含自身）获得 1 张随机卡牌；
    /// - 50102 甜点旗帜：获得 1 张巧克力蛋糕(20002)。
    /// </summary>
    private void OnNewRelicTurnStartLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (Room == null || player?.Hero == null || player.Hero.Hp <= 0 || IsMonsterActor(player)) return;
        var hero = player.Hero;

        // 50101 花型头饰：使手牌数最少的所有友方角色获得 1 张随机卡牌（允许超手牌上限）
        if (HasActiveRelic(player, RelicIdFlowerHeadwear))
        {
            var allies = Room.Players
                .Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId)
                .ToList();
            if (allies.Count > 0)
            {
                var beforeGifts = RememberHands(player);
                int minCards = allies.Min(p => p.Hero.Cards.Count);
                foreach (var ally in allies.Where(p => p.Hero.Cards.Count == minCards).ToArray())
                {
                    int beforeCount = ally.Hero.Cards.Count;
                    DrawCardsAllowOverflowLocked(ally, 1);
                    NormalizeHeroCards(ally.Hero);
                    effects.Add(BuildCardChangeEffect(ally.Id, ally.Hero));
                    // 联动 308 樱羽艾玛 PVE 被动【成长(30812)】：使其他友方获得卡牌时自身获得该卡牌的复制
                    if (ally.Id != player.Id && ally.Hero.Cards.Count > beforeCount)
                    {
                        int drawnCardId = ally.Hero.Cards[ally.Hero.Cards.Count - 1].CardId;
                        OnHero308GrantedCardToOtherLocked(player, ally, drawnCardId, effects);
                    }
                }
                CheckGrantedCardsLocked(player, beforeGifts, effects);
            }
        }

        // 50102 甜点旗帜：回合开始获得 1 张巧克力蛋糕(20002)（允许超手牌上限）
        if (HasActiveRelic(player, RelicIdDessertBanner))
        {
            hero.Cards.Add(CreateCardInfo(CardIdChocolateCake));
            NormalizeHeroCards(hero);
            effects.Add(BuildCardChangeEffect(player.Id, hero));
        }
    }

    /// <summary>
    /// 玩家回合结束时调用（OnRelicTurnEndLocked 中调用）：
    /// - 50102 甜点旗帜：清零本回合因使用巧克力蛋糕叠加的造成伤害加成，并将 5010201 的 Progress/UseTime 归零保留。
    /// </summary>
    private void OnNewRelicTurnEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        if (_relic50102TurnDmgBonus.TryGetValue(player.Id, out int cur) && cur != 0)
        {
            _relic50102TurnDmgBonus[player.Id] = 0;
            EnsureNewRelicBuffLocked(player.Hero, BuffIdRelic50102, RelicIdDessertBanner, 0, 0, 0, effects, player.Id);
        }
        else if (HasActiveRelic(player, RelicIdDessertBanner))
        {
            _relic50102TurnDmgBonus[player.Id] = 0;
        }
    }

    // ==================== 4. 转账 / 出牌 / 战斗 / 倒地 / 反击钩子 ====================

    /// <summary>
    /// 玩家给友方转移星币时调用（OnRelicAtmTransferLocked 末尾调用，商店转账与技能转账均适用）：
    /// - 50098 魔法扫帚：累计转账次数 +1，更新显式 Buff 5009801；每累计 2 次移动速度额外 +1。
    /// </summary>
    private void OnNewRelicGoldTransferLocked(Player sender, Player receiver, List<HeroAttrEffect> effects)
    {
        if (sender?.Hero == null || receiver == null || sender.Id == receiver.Id || IsMonsterActor(sender)) return;
        if (!HasActiveRelic(sender, RelicIdMagicBroom)) return;

        int nextCount = _relic50098TransferCount.GetValueOrDefault(sender.Id) + 1;
        _relic50098TransferCount[sender.Id] = nextCount;
        EnsureNewRelicBuffLocked(sender.Hero, BuffIdRelic50098, RelicIdMagicBroom, 0, nextCount, nextCount, effects, sender.Id);

        if (nextCount % 2 == 0)
        {
            AppendAddMoveSyncEffectLocked(sender, effects);
            Console.WriteLine($"[Relic/50098] {sender.Nick} 累计转账 {nextCount} 次，【魔法扫帚】移动速度额外 +1");
        }
    }

    /// <summary>
    /// 使用效果牌后调用（OnRelicAfterEffectCardLocked 末尾调用）：
    /// - 50102 甜点旗帜：使用巧克力蛋糕(20002)后，本回合出牌数 +2、本回合造成伤害 +1（可叠层）。
    /// </summary>
    private void OnNewRelicAfterEffectCardLocked(Player caster, int cardId, List<HeroAttrEffect> effects)
    {
        if (caster?.Hero == null || IsMonsterActor(caster)) return;
        if (cardId != CardIdChocolateCake || !HasActiveRelic(caster, RelicIdDessertBanner)) return;

        GrantExtraCardPlayThisTurnLocked(caster, 2, effects);
        int nextBonus = _relic50102TurnDmgBonus.GetValueOrDefault(caster.Id) + 1;
        _relic50102TurnDmgBonus[caster.Id] = nextBonus;
        EnsureNewRelicBuffLocked(caster.Hero, BuffIdRelic50102, RelicIdDessertBanner, 0, nextBonus, nextBonus, effects, caster.Id);
        Console.WriteLine($"[Relic/50102] {caster.Nick} 使用巧克力蛋糕触发【甜点旗帜】：本回合出牌 +2，造伤加成={nextBonus}");
    }

    /// <summary>
    /// 单次战斗结算完成时调用（OnRelicBattleStrikeResolvedLocked 末尾调用）：
    /// - 50099 小白鸟：每次自身发起的挑战结束后（非反击阶段），攻击力永久 +1，更新显式 Buff 5009901。
    /// </summary>
    private void OnNewRelicBattleResolvedLocked(Player attacker, Player defender, bool isFightBack, List<HeroAttrEffect> effects)
    {
        if (isFightBack || attacker?.Hero == null || defender == null || IsMonsterActor(attacker)) return;
        if (!HasActiveRelic(attacker, RelicIdLittleWhiteBird)) return;

        int nextCount = _relic50099TriggerCount.GetValueOrDefault(attacker.Id) + 1;
        _relic50099TriggerCount[attacker.Id] = nextCount;
        attacker.Hero.Attack += 1;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = attacker.Id,
            Atk = new HeroAtkChangeS2C { PlayerId = attacker.Id, CurrAtk = attacker.Hero.Attack }
        });
        EnsureNewRelicBuffLocked(attacker.Hero, BuffIdRelic50099, RelicIdLittleWhiteBird, 0, nextCount, nextCount, effects, attacker.Id);
        Console.WriteLine($"[Relic/50099] {attacker.Nick} 主动挑战结束触发【小白鸟】：攻击力永久 +1（当前={attacker.Hero.Attack}，累计={nextCount}）");
    }

    /// <summary>
    /// 角色被击倒时调用（HandleHeroKilledLocked 中非怪物角色倒地分支调用）：
    /// - 50100 仪礼剑：造成伤害额外永久 +1，并同步更新显式 Buff 5010001 的 Progress（倒地不清除）。
    /// </summary>
    private void OnNewRelicOwnerKilledLocked(Player victim, List<HeroAttrEffect> effects)
    {
        if (victim?.Hero == null || IsMonsterActor(victim)) return;
        if (!HasActiveRelic(victim, RelicIdRitualSword)) return;

        int cur = _relic50100DamageBonus.TryGetValue(victim.Id, out int stored) ? Math.Max(1, stored) : 1;
        int next = cur + 1;
        _relic50100DamageBonus[victim.Id] = next;
        int useTime = _relic50100UseTime.GetValueOrDefault(victim.Id);
        EnsureNewRelicBuffLocked(victim.Hero, BuffIdRelic50100, RelicIdRitualSword, 0, next, useTime, effects, victim.Id);
        Console.WriteLine($"[Relic/50100] {victim.Nick} 被击倒触发【仪礼剑】：造成伤害永久 +1（当前加成=+{next}）");
    }

    /// <summary>
    /// 战斗防守结算决定是否反击时调用（GameRoom.cs 计算 needFightBack 处调用）：
    /// - 50103 剑盾挂坠：每轮第一次被挑战后（非反击阶段且守方存活），强制立即反击对方（即使处于禁反击状态）。
    /// </summary>
    private bool TryApplyRelic50103ForceCounterLocked(Player defender, bool isFightBack, bool defenderAlive, bool currentNeedFightBack) =>
        TryApplyRelic50103ForceCounterWithEffectsLocked(defender, isFightBack, defenderAlive, currentNeedFightBack, null);

    /// <summary>
    /// 50103 剑盾挂坠强制反击判定（带 effects 同步）：触发后同步发送 5010301 Buff Update。
    /// </summary>
    private bool TryApplyRelic50103ForceCounterWithEffectsLocked(
        Player defender,
        bool isFightBack,
        bool defenderAlive,
        bool currentNeedFightBack,
        List<HeroAttrEffect> effects)
    {
        if (isFightBack || !defenderAlive || defender?.Hero == null || IsMonsterActor(defender))
        {
            return currentNeedFightBack;
        }
        if (!HasActiveRelic(defender, RelicIdSwordShieldPendant))
        {
            return currentNeedFightBack;
        }
        if (_relic50103CounterUsedThisRound.Add(defender.Id))
        {
            var buff = defender.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == BuffIdRelic50103);
            if (buff != null)
            {
                buff.UseTime += 1;
                if (effects != null)
                {
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = defender.Id,
                        Buff = new HeroBuffChangeS2C
                        {
                            PlayerId = defender.Id,
                            Buff = buff.Clone(),
                            Op = HeroBuffChangeS2C.Types.Oper.Update
                        }
                    });
                }
            }
            if (!currentNeedFightBack)
            {
                Console.WriteLine($"[Relic/50103] {defender.Nick} 触发【剑盾挂坠】本轮首次被挑战强制立即反击！");
            }
            return true;
        }
        return currentNeedFightBack;
    }
}
