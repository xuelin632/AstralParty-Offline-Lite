using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private readonly Dictionary<long, int> _saleDiscount = new();

    private readonly Dictionary<long, int> _paidRelicPurchases = new();

    private void RecordRelicPurchase(Player player)
    {
        if (IsPveRoom) _paidRelicPurchases[player.Id] = _paidRelicPurchases.GetValueOrDefault(player.Id) + 1;
        if (_saleDiscount.TryGetValue(player.Id, out int cnt))
        {
            if (cnt <= 1) _saleDiscount.Remove(player.Id);
            else _saleDiscount[player.Id] = cnt - 1;
        }
    }

    private int GetRelicSaleDiscountLocked(long playerId) =>
        _saleDiscount.TryGetValue(playerId, out int cnt) && cnt > 0 ? 5 * cnt : 0;

    private int RelicPriceLocked(Player player) =>
        Math.Max(0, _configs.RelicShopPrice + (IsTerm60012ShopPriceFrozen() ? 0 : 5 * _paidRelicPurchases.GetValueOrDefault(player.Id)) - GetRelicSaleDiscountLocked(player.Id));

    private void HealWithOverflowLocked(Player player, int amount, List<HeroAttrEffect> effects)
    {
        // 官服的治愈包保留原治疗量，只有结算后的血量受上限约束。
        var h = player.Hero;
        if (amount <= 0 || h.Hp <= 0) return;
        if (!IsPveRoom && h.HeroId == 110) amount += 2;
        int before = h.Hp;
        h.Hp = Math.Min(h.MaxHp, before + amount);
        effects.Add(new HeroAttrEffect { PlayerId = player.Id, Hp = new HeroHpChangeS2C
        {
            PlayerId = player.Id, ChangeHp = amount, RealChangeHp = amount,
            OriHp = before, CurrHp = h.Hp, RealHp = h.Hp, MaxHp = h.MaxHp
        } });
    }

    private void DealEventDamageLocked(Player player, int damage, List<HeroAttrEffect> effects) =>
        DealEventDamageWithKillerLocked(player, damage, effects, null);

    private void DealEventDamageWithKillerLocked(Player player, int damage, List<HeroAttrEffect> effects, Player killer)
    {
        var h = player.Hero;
        if (h.Hp <= 0) return;
        int actual = ApplyDirectDamageModsLocked(player, damage, effects);
        if (actual <= 0) return;
        int before = h.Hp;
        int committedDamage = CommitMonsterDamage(player, actual, effects);
        h.Hp = Math.Max(0, before - committedDamage);
        int realDmg = before - h.Hp;
        effects.Add(new HeroAttrEffect { PlayerId = player.Id, Hp = new HeroHpChangeS2C
        {
            PlayerId = player.Id, ChangeHp = IsPveRoom ? -committedDamage : -realDmg, RealChangeHp = -realDmg,
            OriHp = before, CurrHp = h.Hp, RealHp = h.Hp, MaxHp = h.MaxHp,
            Killer = h.Hp == 0 && killer != null ? killer.Id : 0
        } });
        if (h.Hp == 0) HandleHeroKilledLocked(killer, player, effects);
        else TryTriggerDamagedPassiveLocked(player, effects);
        if (realDmg > 0)
        {
            PropagateSoulLinkDamageLocked(player, realDmg, effects, null, killer?.Id ?? 0);
        }
    }

    private static void PublishStatus(Player p, Buff b, bool inserted, List<HeroAttrEffect> effects)
    {
        p.Hero.Buffs[b.UniqueId] = b;
        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Buff = new HeroBuffChangeS2C
        {
            PlayerId = p.Id, Buff = b.Clone(),
            Op = inserted ? HeroBuffChangeS2C.Types.Oper.Insert : HeroBuffChangeS2C.Types.Oper.Update
        } });
    }

    private bool HasMosesWeakness(Player monster, Player opponent) =>
        IsPveRoom && IsMonsterActor(monster) && opponent.Hero.HeroId == 125
            && monster.Hero.Buffs.Values.Any(b => b.BuffId == 1250201);

    private static int PrecisionStacks(Player p) =>
        p.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1251201)?.Progress ?? 0;

    private static void ChangeBattleAttack(Player p, int delta, List<HeroAttrEffect> effects)
    {
        p.Hero.Attack = Math.Max(0, p.Hero.Attack + delta);
        effects.Add(new HeroAttrEffect { PlayerId = p.Id,
            Atk = new HeroAtkChangeS2C { PlayerId = p.Id, CurrAtk = p.Hero.Attack } });
    }

    private void ChangePrecisionLocked(Player p, int delta, List<HeroAttrEffect> effects)
    {
        int old = PrecisionStacks(p);
        int next = Math.Clamp(old + delta, 0, 3);
        if (old == next) return;
        ChangeBattleAttack(p, 2 * (next - old), effects);
        if (next == 0)
        {
            RemoveBuffByIdLocked(p, 1251201, effects);
            return;
        }
        var b = p.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 1251201)
            ?? CreateBuff(1251201, 0, 0, buff_source.Types.source.Skill, 12512);
        b.Progress = next;
        PublishStatus(p, b, !p.Hero.Buffs.ContainsKey(b.UniqueId), effects);
    }

    // 记录反击初始化前已提前叠加精密技巧(1251201)的反击方，防止战后重复叠层。
    private readonly HashSet<long> _mosesCounterPrecisionApplied = new();

    private void ApplyMosesCounterPrecisionBeforeFightBackLocked(Player counterAttacker, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || counterAttacker?.Hero == null || IsMonsterActor(counterAttacker)) return;
        if (counterAttacker.Hero.HeroId != 125 || counterAttacker.Hero.Hp <= 0) return;
        if (!_mosesCounterPrecisionApplied.Add(counterAttacker.Id)) return;
        ChangePrecisionLocked(counterAttacker, 1, effects);
    }

    private void ConsumeRedHeatLocked(Player p, List<HeroAttrEffect> effects)
    {
        if (RemoveBuffByIdLocked(p, 3020201, effects)) ChangeBattleAttack(p, -5, effects);
    }

    // 破绽在一次交战中同时影响攻防，必须等反击完成后再清除。
    private void ResolveStrikeBuffsLocked(Player attacker, Player defender, bool dodged,
        bool isCounter, bool willCounter, List<HeroAttrEffect> effects)
    {
        ConsumeRedHeatLocked(attacker, effects);
        bool counterPrecisionAlreadyApplied = isCounter && _mosesCounterPrecisionApplied.Remove(attacker.Id);
        if (!IsPveRoom)
        {
            if (dodged && defender.Hero.HeroId == 125)
                PutHeroStatus(defender, 1251102, 12511, 1, 0, effects);
            if (!willCounter)
            {
                RemoveBuffByIdLocked(attacker, 1250101, effects);
                RemoveBuffByIdLocked(defender, 1250101, effects);
            }
            return;
        }
        if (dodged && defender.Hero.HeroId == 125 && defender.Hero.Hp > 0)
            ChangePrecisionLocked(defender, 1, effects);
        if (isCounter && !counterPrecisionAlreadyApplied && attacker.Hero.HeroId == 125 && attacker.Hero.Hp > 0)
            ChangePrecisionLocked(attacker, 1, effects);
        if (willCounter) return;
        if (HasMosesWeakness(attacker, defender)) RemoveBuffByIdLocked(attacker, 1250201, effects);
        if (HasMosesWeakness(defender, attacker)) RemoveBuffByIdLocked(defender, 1250201, effects);
    }

    private TriggerEventS2C BuildEventNoticeLocked(long triggerId, int eventId)
    {
        var notice = new TriggerEventS2C { PlayerId = triggerId, EventId = eventId };
        if (eventId is 30006 or 30012 or 30013)
            notice.TargetIds.AddRange(Room.Players.Where(p => p.Hero?.Hp > 0).Select(p => p.Id));
        return notice;
    }

    private void ApplyGroupEventLocked(int eventId, List<Player> living, List<HeroAttrEffect> effects)
    {
        if (eventId == 30013)
        {
            PlaceConnectedLocked(living, effects);
            return;
        }
        foreach (var p in living)
        {
            if (eventId == 30209)
            {
                _saleDiscount[p.Id] = _saleDiscount.GetValueOrDefault(p.Id) + 1;
                p.Hero.ReRollNum++;
                effects.Add(new HeroAttrEffect { PlayerId = p.Id,
                    Reroll = new HeroReRollChangeS2C { PlayerId = p.Id, ReRollNum = p.Hero.ReRollNum } });
                continue;
            }
            if (eventId == 30006)
            {
                GivePandaCounter(p, eventId, effects);
                DealEventDamageLocked(p, 1, effects);
            }
            if (p.Hero.Hp <= 0) continue;
            int rounds = eventId switch { 30202 => 0, 30006 => 2, _ => 3 };
            GrantEventStatusLocked(p, eventId, rounds, effects);
        }
    }

    private void GrantEventStatusLocked(Player p, int eventId, int rounds, List<HeroAttrEffect> effects)
    {
        int id = eventId * 100 + 1;
        var b = p.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == id);
        bool insert = b == null;
        if (insert)
        {
            b = CreateBuff(id, rounds, 0, buff_source.Types.source.Event, eventId);
            b.Priority = 100;
            b.Chain.Add(b.Source.Clone());
            if (eventId == 30202) ChangeBattleAttack(p, 5, effects);
        }
        b.KeepRound = rounds;
        PublishStatus(p, b, insert, effects);
    }

    private void PlaceConnectedLocked(List<Player> living, List<HeroAttrEffect> effects)
    {
        if (living.Count == 0 || _board == null) return;
        foreach (int start in _board.Nodes.Keys.OrderBy(_ => Random.Shared.Next()))
        {
            var group = new List<int> { start };
            while (group.Count < living.Count)
            {
                var frontier = group.SelectMany(id => _board.GetForwardCandidates(id, -1)).Except(group).ToList();
                if (frontier.Count == 0) break;
                group.Add(frontier[Random.Shared.Next(frontier.Count)]);
            }
            if (group.Count < living.Count) continue;
            var positions = group.ToArray();
            Random.Shared.Shuffle(positions);
            for (int i = 0; i < living.Count; i++)
            {
                var p = living[i];
                var h = p.Hero;
                h.NodeId = positions[i];
                h.BackNodeId = -1;
                h.FrontNodeIds.Clear();
                h.FrontNodeIds.AddRange(_board.GetForwardCandidates(h.NodeId, -1));
                effects.Add(new HeroAttrEffect { PlayerId = p.Id,
                    Place = new HeroPlaceChangeS2C { PlayerId = p.Id, Place = BuildHeroPlace(h) } });
            }
            return;
        }
    }

    // 调查隐匿与 30012 保留到轮末；30006 食品安全按 CurrentAction 改为持有者回合初扣血、行动末递减。
    private static bool IsRoundEventBuff(int id) => id is 3001201 or 1270202;

    private async Task TickRoundEventsLockedAsync()
    {
        foreach (var p in Room.Players)
        {
            var effects = new List<HeroAttrEffect>();
            foreach (var b in p.Hero.Buffs.Values.Where(b => IsRoundEventBuff(b.BuffId)).ToList())
            {
                if (--b.KeepRound <= 0) RemoveBuffByIdLocked(p, b.BuffId, effects);
                else PublishStatus(p, b, false, effects);
            }
            if (effects.Count > 0)
                await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Unknown, 0, effects);
        }
    }

    private void ApplyFoodDamageOnTurnStartLocked(Player p, List<HeroAttrEffect> effects)
    {
        if (p?.Hero?.Hp is not > 0) return;
        var b = p.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 3000601 && x.KeepRound > 0);
        if (b == null) return;
        DealEventDamageLocked(p, 1, effects);
    }

    private void DecayFoodPoisonOnActionEndLocked(Player p, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null) return;
        var b = p.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 3000601);
        if (b == null) return;
        if (--b.KeepRound <= 0) RemoveBuffByIdLocked(p, 3000601, effects);
        else PublishStatus(p, b, false, effects);
    }

    private void TransferMoneyBombLocked(Player from, Player to, List<HeroAttrEffect> effects)
    {
        if (from == to || to.Hero?.Hp <= 0) return;
        var bomb = from.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 3020801);
        if (bomb == null || to.Hero.Buffs.Values.Any(b => b.BuffId == 3020801)) return;
        RemoveBuffByIdLocked(from, 3020801, effects);
        PublishStatus(to, bomb, true, effects);
    }

    private async Task TickMoneyBombLockedAsync(Player holder)
    {
        var bomb = holder.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 3020801);
        if (bomb == null) return;
        var effects = new List<HeroAttrEffect>();
        var killed = new List<Player>();
        if (--bomb.KeepRound > 0) PublishStatus(holder, bomb, false, effects);
        else
        {
            RemoveBuffByIdLocked(holder, 3020801, effects);
            var targets = Room.Players.Concat(Room.Monsters).Where(p => p.Hero?.Hp > 0
                && _board.GetDistance(holder.Hero.NodeId, p.Hero.NodeId) <= 2).ToList();
            foreach (var p in targets)
            {
                DealEventDamageWithKillerLocked(p, 3, effects, holder);
                if (p.Hero.Hp == 0 && IsMonsterActor(p)) killed.Add(p);
            }
        }
        await PushHeroAttrsLockedAsync(holder.Id, CauseOrigin.Types.source.HeroBuff, bomb.UniqueId, effects);
        foreach (var monster in killed) await OnMonsterKilledInPveLockedAsync(holder, monster);
    }

    // 下一只怪物行动前，结算上一只怪物的行动结束效果（包含反击）。
    private long _actingMonsterId;

    private async Task FinishMonsterStatusesLockedAsync()
    {
        if (_actingMonsterId == 0) return;
        var monster = GetActor(_actingMonsterId);
        _actingMonsterId = 0;
        if (monster?.Hero == null || monster.Hero.Hp <= 0) return;
        var effects = new List<HeroAttrEffect>();
        EndMapMonster(monster,effects);
        if (AcademyElection && HasMonsterPassive(monster, 101812))
        {
            bool active = _monsterChallenges.Any(c => c.Source == monster.Id);
            if (active) _academyCurfew = monster.Id;
            await SendCurfewAsync(monster.Id, active ? 1 : 3);
        }
        if (AcademyElection && HasMonsterPassive(monster, 107711))
        {
            var heals = effects.Where(e => e.Hp != null && e.PlayerId != monster.Id).ToList();
            if (heals.Count > 0)
            {
                effects.RemoveAll(e => heals.Contains(e));
                await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 107711, heals);
            }
        }
        DecayCurrentActionMonsterAndCardStatusesOnActionEndLocked(monster, effects);
        if (monster.Hero.MarkNum > 0) AddMarkStacksLocked(monster, -1, effects);
        if (_vulnerableTargets.TryGetValue(monster.Id, out int remaining))
        {
            if (remaining <= 1) _vulnerableTargets.Remove(monster.Id);
            else _vulnerableTargets[monster.Id] = remaining - 1;
        }
        var mark = monster.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1140102);
        if (mark != null)
        {
            if (--mark.KeepRound <= 0) RemoveBuffByIdLocked(monster, mark.BuffId, effects);
            else PublishStatus(monster, mark, false, effects);
        }
        if (effects.Count > 0)
            await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Unknown, 0, effects);
    }

    // 记录每名照各自选择的降神对象，效果持续到施法者下一次行动。
    private readonly Dictionary<long, long> _descentTargets = new();

    private void ClearDescentLocked(Player caster, List<HeroAttrEffect> effects)
    {
        if (!_descentTargets.Remove(caster.Id, out long targetId)) return;
        if (!_descentTargets.ContainsValue(targetId)) RemoveBuffByIdLocked(GetActor(targetId), IsPveRoom ? 1240202 : 1240102, effects);
    }

    private void GainFoxlightLocked(Player attacker, int cost, List<HeroAttrEffect> effects)
    {
        if (cost < 2 || IsMonsterActor(attacker)) return;
        foreach (var p in Room.Players.Where(p => p.Hero?.HeroId == 124 && p.Hero.Hp > 0))
        {
            if (attacker.Id != p.Id && _descentTargets.GetValueOrDefault(p.Id) != attacker.Id) continue;
            if (!IsPveRoom)
            {
                PutHeroStatus(p, 1241101, 12411, Layers(p, 1241101) + 1, 0, effects);
                continue;
            }
            var b = p.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == 1241201)
                ?? CreateBuff(1241201, 0, 0, buff_source.Types.source.Skill, 12412);
            b.Progress++;
            PublishStatus(p, b, !p.Hero.Buffs.ContainsKey(b.UniqueId), effects);
        }
    }

    private Player FindDescentAlly(Player attacker) =>
        Room.Players.FirstOrDefault(p => p.Id != attacker.Id && p.Hero?.Hp > 0 && p.Hero.HeroId == 124
            && _descentTargets.GetValueOrDefault(p.Id) == attacker.Id
            && p.Hero.Buffs.Values.Any(b => b.BuffId == 1241201 && b.Progress > 0));

    private void SpendFoxlightLocked(Player attacker, long allyId, List<HeroAttrEffect> effects)
    {
        if (allyId == 0 || _descentTargets.GetValueOrDefault(allyId) != attacker.Id) return;
        var ally = GetPlayer(allyId);
        var b = ally?.Hero?.Buffs.Values.FirstOrDefault(x => x.BuffId == 1241201 && x.Progress > 0);
        if (b == null) return;
        b.Progress--;
        PublishStatus(ally, b, false, effects);
    }

    // 事件书页和骰点赠牌可能在同一场战斗中触发多次，只记录需要复查的玩家。
    private readonly HashSet<long> _pendingHandLimits = new();

    private void QueueHandLimitCheck(Player p)
    {
        if (!IsPveRoom && p.Hero.Cards.Count(c => !c.IsTemp) > _configs.GetHandCardLimit(Room.MapType))
            _pendingHandLimits.Add(p.Id);
    }

    private void GrantEventPages(List<HeroAttrEffect> effects)
    {
        foreach (var rin in Room.Players.Where(x => x.Hero?.HeroId == 121 && x.Hero.Hp > 0))
        {
            GrantSkillCard(rin, IsPveRoom ? 20031 : 20030, effects);
            QueueHandLimitCheck(rin);
        }
    }

    // 芬妮(102)被动 10211：事件结算后为房间内所有存活的 102 芬妮发放 +3 星币。
    private void GrantEventGoldForFannyLocked(List<HeroAttrEffect> effects)
    {
        foreach (var fanny in Room.Players.Where(x => x.Hero?.HeroId == 102 && x.Hero.Hp > 0))
        {
            int ori = fanny.Hero.Gold;
            fanny.Hero.Gold += 3;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = fanny.Id,
                Gold = new HeroGoldChangeS2C
                {
                    PlayerId = fanny.Id,
                    ChangeGold = 3,
                    OriGold = ori,
                    CurrGold = fanny.Hero.Gold
                }
            });
        }
    }

    private readonly Dictionary<long, long> _investigationOwners = new();

    private async Task ResolvePendingHandLimitsAsync(Func<Task> next)
    {
        if (!IsPveRoom && _pendingHandLimits.Count != 0)
        {
            foreach (var owner in Room.Players.Where(p => p.Hero?.Hp > 0 && _pendingHandLimits.Contains(p.Id))
                                              .OrderBy(p => p.Slot))
            {
                // 战斗期间可能已经消耗了牌，弹窗前重新计算实际超限数。
                if (await TryPromptAbandonCardIfOverflowLockedAsync(owner, () => ResolvePendingHandLimitsAsync(next)))
                    return;
            }
            _pendingHandLimits.Clear();
        }
        await next();
    }

    private int _investigationEvent = 12702;

    private Player FindBonnie() => Room.Players.FirstOrDefault(p => p.Hero?.HeroId == 127);

    private void GrantInvestigationCard(Player p, List<HeroAttrEffect> effects)
    {
        int count = p.Hero.Cards.Count;
        DrawCombatCardsIntoHero(p.Hero, 1);
        if (p.Hero.Cards.Count > count) effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
    }

    private void ApplyInvestigationLocked(int id, Player trigger, List<HeroAttrEffect> effects)
    {
        var bonnie = FindBonnie();
        if (bonnie == null) return;
        foreach (var m in SkillEnemies(bonnie))
        {
            bool boss = m.Hero.MonsterType is Hero.Types.MonsterType.PveBoss or Hero.Types.MonsterType.Boss;
            if (boss != (id == 12705)) continue;
            if (id < 12704 && _board.GetDistance(bonnie.Hero.NodeId, m.Hero.NodeId) > 6) continue;
            AddMarkStacksLocked(m, boss ? 2 : 1, effects);
        }
        foreach (var p in Room.Players.Where(p => p.Hero?.Hp > 0))
        {
            if (id != 12705 && p.Id != bonnie.Id && p.Id != trigger?.Id) continue;
            if (id >= 12703) GrantInvestigationCard(p, effects);
            var stealth = p.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1270202);
            bool insert = stealth == null;
            stealth ??= CreateBuff(1270202, 1, 0, buff_source.Types.source.Skill, 12702);
            stealth.KeepRound = 1;
            PublishStatus(p, stealth, insert, effects);
        }
    }

    private async Task ResolveInvestigationKillLockedAsync(Player killer, Player monster)
    {
        var bonnie = FindBonnie();
        if (bonnie == null) return;
        var effects = new List<HeroAttrEffect>();
        if (killer?.Id == bonnie.Id && monster.Hero.MarkNum > 0)
        {
            // 12712 kill reward creates a separate copy. 12703-12705 events
            // still use GrantInvestigationCard and consume public stock.
            int before = bonnie.Hero.Cards.Count;
            DealFromPublicPool(bonnie.Hero, _configs.GetPublicBattleCards(Room.MapId, Room.MapType),
                1, DealLimit(Room.MapType), generated: true);
            if (bonnie.Hero.Cards.Count > before)
            {
                NormalizeHeroCards(bonnie.Hero);
                effects.Add(BuildCardChangeEffect(bonnie.Id, bonnie.Hero));
            }
            if (effects.Count > 0)
                await PushHeroAttrsLockedAsync(bonnie.Id, CauseOrigin.Types.source.Skill, 12712, effects);
            effects = new List<HeroAttrEffect>();
        }
        if (!RemoveBuffByIdLocked(monster, 1270201, effects)) return;
        var trigger = killer == null || IsMonsterActor(killer) ? bonnie : killer;
        int id = _investigationEvent;
        ApplyInvestigationLocked(id, trigger, effects);
        GrantEventPages(effects);
        GrantEventGoldForFannyLocked(effects);
        _investigationEvent = Math.Min(12705, id + 1);
        await _sink.SendPushAsync(CmdIds.TriggerEventS2C, BuildEventNoticeLocked(trigger.Id, id));
        await PushHeroAttrsLockedAsync(trigger.Id, CauseOrigin.Types.source.Event, id, effects);
    }

    private int InvestigationAttackLocked(Player attacker, Player defender, bool isCounter, List<HeroAttrEffect> effects)
    {
        if (IsMonsterActor(attacker) || (IsPveRoom && !IsMonsterActor(defender))) return 0;
        int bonus = attacker.Hero.HeroId == 127 && defender.Hero.MarkNum > 0 ? 3 : 0;
        if (!isCounter && RemoveBuffByIdLocked(attacker, 1270202, effects))
            bonus += defender.Hero.MarkNum;
        return bonus;
    }
}
