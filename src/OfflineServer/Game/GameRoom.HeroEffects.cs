using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // These effects have different expiry clocks: owner turn, full round, or next movement.
    private readonly Dictionary<long, (int Atk, int Def, int Move)> _padmanRolls = new();
    private readonly Dictionary<long, int> _loveDefensePenalty = new();
    private readonly Dictionary<long, long> _tauntedBy = new();
    private readonly Dictionary<long, int> _pandaRetaliation = new();
    private readonly HashSet<long> _nextBlockMove = new();
    private readonly HashSet<long> _ironGuard = new();
    private readonly Dictionary<long, HashSet<long>> _dorothyVisits = new();
    private readonly HashSet<long> _fanWeakened = new();
    private readonly Dictionary<long, ChargePlan> _charges = new();
    private readonly Dictionary<(long Actor, int Buff), (int Due, int Atk, int Def)> _roundStats = new();
    private readonly Dictionary<long, int> _biteTempAtk = new();

    private void ResetHeroEffectsLocked()
    {
        _padmanRolls.Clear();
        _loveDefensePenalty.Clear();
        _tauntedBy.Clear();
        _pandaRetaliation.Clear();
        _ironGuard.Clear();
        _nextBlockMove.Clear();
        _dorothyVisits.Clear();
        _fanWeakened.Clear();
        _charges.Clear();
        _roundStats.Clear();
        _biteTempAtk.Clear();
        ResetPendingBonniePvpInvestigationsLocked();
    }

    private static int Layers(Player p, int id) =>
        p?.Hero?.Buffs.Values.FirstOrDefault(b => b.BuffId == id)?.Progress ?? 0;

    private Buff PutHeroStatus(Player p, int id, int source, int stacks, int rounds, List<HeroAttrEffect> effects, buff_source.Types.source kind = buff_source.Types.source.Skill)
    {
        var b = p.Hero.Buffs.Values.FirstOrDefault(x => x.BuffId == id);
        bool insert = b == null;
        if (insert)
        {
            b = CreateBuff(id, rounds, stacks, kind, source);
            p.Hero.Buffs[b.UniqueId] = b;
        }
        b.Progress = stacks;
        if (id == 10009) SyncModification(p, stacks, effects, !insert && stacks < p.Hero.ModityNum);
        if (id == 1131201) b.CanRangeDamage = IsPveRoom && HasHeroBreak(p, 11301) && stacks >= 5;
        b.KeepRound = rounds;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            Buff = new HeroBuffChangeS2C
            {
                PlayerId = p.Id,
                Buff = b.Clone(),
                Op = insert ? HeroBuffChangeS2C.Types.Oper.Insert : HeroBuffChangeS2C.Types.Oper.Update
            }
        });
        return b;
    }

    private static void AdjustHeroStats(Player p, int atk, int def, List<HeroAttrEffect> effects)
    {
        var h = p.Hero;
        if (atk != 0)
        {
            h.Attack = Math.Max(0, h.Attack + atk);
            effects.Add(new HeroAttrEffect { PlayerId = p.Id, Atk = new HeroAtkChangeS2C { PlayerId = p.Id, CurrAtk = h.Attack } });
        }
        if (def != 0)
        {
            h.Defense = Math.Max(0, h.Defense + def);
            effects.Add(new HeroAttrEffect { PlayerId = p.Id, Def = new HeroDefChangeS2C { PlayerId = p.Id, CurrDef = h.Defense } });
        }
    }

    private static void SyncSkillPlace(Player p, int node, int back, IEnumerable<int> fronts, List<HeroAttrEffect> effects)
    {
        var h = p.Hero;
        h.NodeId = node;
        h.BackNodeId = back;
        h.FrontNodeIds.Clear();
        h.FrontNodeIds.AddRange(fronts);
        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Place = new HeroPlaceChangeS2C { PlayerId = p.Id, Place = BuildHeroPlace(h) } });
    }

    private void SetPadmanRoll(Player p, bool maximum, List<HeroAttrEffect> effects)
    {
        int Roll() => maximum ? 2 : Random.Shared.Next(-2, 3);
        var prior = _padmanRolls.GetValueOrDefault(p.Id);
        int atk = Math.Max(Roll(), prior.Atk - p.Hero.Attack);
        int def = Math.Max(Roll(), prior.Def - p.Hero.Defense);
        int speed = Roll();
        AdjustHeroStats(p, atk - prior.Atk, def - prior.Def, effects);
        _padmanRolls[p.Id] = (atk, def, speed);
        AppendAddMoveSyncEffectLocked(p, effects);
    }

    // Love changes attack and defence even when the active skill isn't used.
    private void AdjustLoveStats(Player p, int previous, int next, List<HeroAttrEffect> effects)
    {
        int oldPenalty = _loveDefensePenalty.GetValueOrDefault(p.Id);
        int penalty = Math.Min(next, p.Hero.Defense + oldPenalty);
        AdjustHeroStats(p, next - previous, oldPenalty - penalty, effects);
        _loveDefensePenalty[p.Id] = penalty;
    }

    // 3041201 persists through a conversion, including at zero stacks. Capped heals still count.
    private void GainWarmth(Player p, List<HeroAttrEffect> effects)
    {
        if (p?.Hero?.HeroId != 304 || p.Hero.Hp <= 0) return;
        int id = IsPveRoom ? 3041201 : 3041101;
        int count = Layers(p, id);
        if (count >= 5) return;
        PutHeroStatus(p, id, id / 100, count + 1, 0, effects);
        AdjustHeroStats(p, 0, 1, effects);
    }

    private void OnHealingLocked(List<HeroAttrEffect> changes, long causeId)
    {
        // The extra HP from a biscuit or a star upgrade is a change of capacity.
        if (causeId is 50007 or 50008 or 50009) return;
        for (int i = 0, n = changes.Count; i < n; i++)
        {
            var change = changes[i];
            if (change?.Hp is not { OriHp: > 0 } hp) continue;
            bool atCap = hp.ChangeHp > 0 && hp.RealChangeHp == 0 && hp.OriHp == hp.MaxHp && hp.CurrHp == hp.MaxHp;
            if (hp.RealChangeHp <= 0 && !atCap) continue;
            var p = GetActor(change.PlayerId);
            if (p?.Hero == null) continue;
            if (IsMonsterActor(p))
            {
                if (IsPveRoom && p.Hero.Hp > 0 && Room.MapId == 82015 && HasStatus(p, 10460101) && LivingMonsters(1046).Any())
                    PutHeroStatus(p, 10460101, 104601, Layers(p, 10460101) + 1, 0, changes);
                continue;
            }
            if (changes.Take(i).Any(e => e.PlayerId == p.Id && e.Lv != null)) continue;
            int overflow = Math.Max(0, hp.OriHp + Math.Max(hp.ChangeHp, hp.RealChangeHp) - hp.MaxHp);
            if (overflow > 0 && change.Hp.MaxHp > 0)
            {
                if (!IsPveRoom && p.Hero.Buffs.Values.Any(b => b.BuffId == 1230101))
                    AddEdgeGold(p, overflow, changes);
                if (IsPveRoom && p.Hero.Buffs.Values.Any(b => b.BuffId == 1230201))
                {
                    AdjustHeroStats(p, overflow, 0, changes);
                    _turnTempAtk[p.Id] = _turnTempAtk.GetValueOrDefault(p.Id) + overflow;
                }
            }
            if (IsPveRoom && p.Hero.Hp > 0)
            {
                if (Room.MapId == 82015 && HasStatus(p, 10460101) && LivingMonsters(1046).Any())
                    PutHeroStatus(p, 10460101, 104601, Layers(p, 10460101) + 1, 0, changes);
                if (SpendWarmth(p, 1, changes)) GiveRoundStats(p, 1, 0, changes);
            }
            if (p.Hero.HeroId == 304) GainWarmth(p, changes);
        }
    }

    private IEnumerable<Player> DorothyAllies(Player mover) =>
        Room.Players.Where(x => x.Id != mover.Id && x.Hero?.Hp > 0 &&
            x.Hero.NodeId == mover.Hero.NodeId && x.Hero.TeamId == mover.Hero.TeamId);

    private void HealDorothyPair(Player mover, Player ally, List<HeroAttrEffect> effects)
    {
        HealWithOverflowLocked(mover, 1, effects);
        HealWithOverflowLocked(ally, 1, effects);
        SyncPaparaLowHpPassiveLocked(ally, effects);
    }

    private void GrantVisitAttack(Player mover, Player ally, List<HeroAttrEffect> effects)
    {
        if (!_dorothyVisits.TryGetValue(mover.Id, out var visited)) return;
        foreach (var p in new[] { ally, mover })
        {
            if (!visited.Add(p.Id) || p.Hero.Buffs.Values.Any(b => b.BuffId == 3040202)) continue;
            PutHeroStatus(p, 3040202, 30402, 0, 1, effects);
            AdjustHeroStats(p, 1, 0, effects);
        }
    }

    private async Task StartDorothyVisitLockedAsync(Player mover, Player target, List<HeroAttrEffect> effects)
    {
        bool charged = Layers(mover, 3041201) >= 5;
        // Keep the target's forward routes for server pathfinding. A teleport has no incoming edge.
        SyncSkillPlace(mover, target.Hero.NodeId, target.Hero.BackNodeId, target.Hero.FrontNodeIds, effects);
        effects[^1].Place.Place.BackNodeId = -1;
        _dorothyVisits.TryAdd(mover.Id, new());
        PutHeroStatus(mover, 3040201, 30402, 0, 1, effects);
        await PushHeroAttrsLockedAsync(mover.Id, CauseOrigin.Types.source.Skill, 30402, effects);
        effects.Clear();

        var allies = DorothyAllies(mover).ToArray();
        foreach (var ally in allies)
        {
            var heal = new List<HeroAttrEffect>();
            HealDorothyPair(mover, ally, heal);
            ApplySupportHealing(mover, heal);
            await PushHeroAttrsLockedAsync(mover.Id, CauseOrigin.Types.source.Skill, 30412, heal);
        }
        if (charged)
        {
            int power = mover.Hero.Defense;
            PutHeroStatus(mover, 3040203, 30402, 0, 1, effects);
            AdjustHeroStats(mover, power, 0, effects);
            _turnTempAtk[mover.Id] = _turnTempAtk.GetValueOrDefault(mover.Id) + power;
            PutHeroStatus(mover, 3041201, 30412, 0, 0, effects);
            AdjustHeroStats(mover, 0, -5, effects);
        }
        foreach (var ally in allies) GrantVisitAttack(mover, ally, effects);
    }

    // Group contacts by crossed tile for the client. Follow-up stats are sent after MoveS2C.
    private void CollectDorothyVisits(Player mover, HeroSkillMoveEffectS2C movement, List<HeroAttrEffect> followUp)
    {
        int node = mover.Hero.NodeId;
        void Append(int skill, long actor, List<HeroAttrEffect> effects)
        {
            if (effects.Count == 0) return;
            if (!movement.EffectData.TryGetValue(node, out var tile))
                movement.EffectData[node] = tile = new HeroSkillMoveEffect();
            var msg = new UpdateHeroAttrS2C
            {
                PlayerId = actor,
                Cause = new CauseOrigin { S = CauseOrigin.Types.source.Skill, Id = skill }
            };
            msg.EffectDatas.AddRange(effects);
            tile.Effects.Add(msg);
        }

        foreach (var ally in DorothyAllies(mover))
        {
            var heal = new List<HeroAttrEffect>();
            HealDorothyPair(mover, ally, heal);
            Append(30412, mover.Id, heal);
            int beforeHealing = heal.Count;
            OnHealingLocked(heal, 30412);
            ApplySupportHealing(mover, heal);
            followUp.AddRange(heal.Skip(beforeHealing));
            var attack = new List<HeroAttrEffect>();
            GrantVisitAttack(mover, ally, attack);
            Append(30402, ally.Id, attack);
        }
    }

    private void FinishVisitLocked(Player p, List<HeroAttrEffect> effects)
    {
        _dorothyVisits.Remove(p.Id);
        if (RemoveBuffByIdLocked(p, 3040202, effects))
            AdjustHeroStats(p, -1, 0, effects);
        RemoveBuffByIdLocked(p, 3040201, effects);
        RemoveBuffByIdLocked(p, 3040203, effects);
    }


    // 潘大猛(110) PVE 被动 11012：使用蛋糕/汉堡后仅回复 5 格内所有其他存活友方 2 点生命（不包含潘大猛本人）。
    private void ApplyPandaFoodAllyHealLocked(Player caster, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || caster?.Hero == null || IsMonsterActor(caster) || caster.Hero.HeroId != 110)
            return;
        var hero = caster.Hero;
        foreach (var ally in Room.Players.Where(p => p.Id != caster.Id && p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 5))
        {
            HealWithOverflowLocked(ally, 2, effects);
            if (effects.Count > 0 && effects[^1].PlayerId == ally.Id && effects[^1].Hp != null)
                effects[^1].Hp.DamageType = 1;
        }
    }

    private void GivePandaCounter(Player p, int food, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || p?.Hero?.HeroId != 110 || !HasHeroBreak(p, 11001))
            return;
        int old = p.Hero.CounterNum++;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            CounterNum = new HeroCounterNumChangeS2C
            {
                PlayerId = p.Id,
                OriNum = old,
                CurrNum = old + 1,
                ChangeNum = 1
            }
        });
        if (food != 20014 || p.Hero.Hp <= 0)
            return;
        var h = p.Hero;
        int oriHp = h.Hp;
        h.MaxHp += 2;
        h.Hp = Math.Min(h.MaxHp, h.Hp + 2);
        int delta = h.Hp - oriHp;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            Hp = new HeroHpChangeS2C
            {
                PlayerId = p.Id,
                ChangeHp = delta,
                OriHp = oriHp,
                CurrHp = h.Hp,
                RealChangeHp = delta,
                MaxHp = h.MaxHp,
                RealHp = h.Hp,
                DamageType = 0
            }
        });
    }

    private void ApplyPandaTaunt(Player p, IEnumerable<Player> targets, List<HeroAttrEffect> effects)
    {
        if (!HasHeroBreak(p, 11001))
            return;
        foreach (var m in targets)
        {
            _tauntedBy[m.Id] = p.Id;
            PutHeroStatus(m, 10011, 11013, 1, 1, effects);
        }
    }

    private void FilterTauntedTargetsLocked(Player m, List<Player> candidates)
    {
        if (!_tauntedBy.TryGetValue(m.Id, out var owner) || Layers(m, 10011) == 0)
            return;
        if (candidates.Any(p => p.Id == owner && p.Hero.Hp > 0))
            candidates.RemoveAll(p => p.Id != owner);
    }

    private void ExpireMonsterStatusesLocked(List<HeroAttrEffect> effects)
    {
        foreach (long id in _tauntedBy.Keys)
        {
            var m = GetActor(id);
            if (m?.Hero != null)
                RemoveBuffByIdLocked(m, 10011, effects);
        }
        _tauntedBy.Clear();
        foreach (var (key, stat) in _roundStats.ToArray())
        {
            var p = GetActor(key.Actor);
            int left = stat.Due - Room.Round;
            if (p?.Hero != null && left > 0)
            {
                PutHeroStatus(p, key.Buff, key.Buff == 1261203 ? 10013 : 12802, 1, left, effects);
                continue;
            }
            _roundStats.Remove(key);
            if (p?.Hero == null)
                continue;
            if (key.Buff == 1261203)
                effects.Add(new HeroAttrEffect { PlayerId = p.Id, AddMove = new HeroAddMoveChangeS2C { PlayerId = p.Id } });
            AdjustHeroStats(p, -stat.Atk, -stat.Def, effects);
            RemoveBuffByIdLocked(p, key.Buff, effects);
        }
    }

    // Skill 30113 references 302's love parameters, 30213 references 301's fan state.
    // Only the paired passives are shared; no free opening stacks or breakthrough talents.
    private bool HasAngelPartner(Player p, int partner) =>
        IsPveRoom && Room.Players.Any(x => x.Id != p.Id && x.Hero?.HeroId == partner && x.Hero.TeamId == p.Hero.TeamId);

    private int MarkFanAtBattle(Player attacker, Player defender, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom)
        {
            bool vsStar = defender.Hero.HeroId == 301;
            if (!vsStar && attacker.Hero.HeroId != 301) return 0;
            var fan = vsStar ? attacker : defender;
            if (Layers(fan, 3010102) == 0)
            {
                PutHeroStatus(fan, 3010102, 30111, 1, 0, effects);
                var owner = vsStar ? defender : attacker;
                PutHeroStatus(owner, 3010101, 30111, Layers(owner, 3010101) + 1, 0, effects);
            }
            return vsStar ? -1 : 0;
        }
        bool attacking = IsMonsterActor(attacker);
        var m = attacking ? attacker : defender;
        var star = attacking ? defender : attacker;
        if (!IsMonsterActor(m) || (star.Hero.HeroId != 301 && !(star.Hero.HeroId == 302 && HasAngelPartner(star, 301))))
            return 0;
        if (Layers(m, 3011202) == 0)
        {
            PutHeroStatus(m, 3011202, star.Hero.HeroId == 302 ? 30213 : HasHeroBreak(star, 30101) ? 30114 : 30112, 1, 0, effects);
            foreach (var owner in Room.Players.Where(x => x.Hero?.HeroId == 301 && x.Hero.TeamId == star.Hero.TeamId))
                PutHeroStatus(owner, 3011201, 30112, Layers(owner, 3011201) + 1, 0, effects);
        }
        return attacking ? -1 : 0;
    }

    private void NormalizeHeroCards(Hero h)
    {
        if (h.HeroId != 128 && h.HeroId != 126)
            return;
        bool dragon = h.HeroId == 126 && h.Buffs.Values.Any(b => b.BuffId == 1261204);
        foreach (var c in h.Cards)
        {
            if (h.HeroId == 128 && c.CardId == 20010)
                c.CardId = 20033;
            if (dragon && c.CardId == 10012)
            {
                c.CardId = 10013;
                c.BattleCost = _configs.Card.InfoDict[10013].Cost;
            }
        }
    }

    private int AwakenDragonLocked(Player p, int amount, List<HeroAttrEffect> effects)
    {
        if (HasStatus(p, 1261204))
            return 8;
        int stacks = Math.Min(8, Layers(p, 1261201) + amount);
        if (stacks < 8)
            PutHeroStatus(p, 1261201, 12612, stacks, 0, effects);
        else
        {
            // 与官服实录一致：满 8 层觉醒时保留 1261201 并把进度归零，同时插入 Progress=0 的 1261204 变身状态
            PutHeroStatus(p, 1261201, 12612, 0, 0, effects);
            PutHeroStatus(p, 1261204, 12612, 0, 0, effects);
            AdjustHeroStats(p, 4, 0, effects);
            NormalizeHeroCards(p.Hero);
            effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
        }
        return stacks;
    }

    // 126 战斗中触发觉醒（7->8）时返回本次新增的永久攻击力（+4，其余情况为 0），供战斗快照同步 InitAtk 避免双计。
    private (int Stacks, int AwakenedAtkDelta) AwakenDragonWithBattleSyncLocked(Player p, int amount, BattleRole role, List<HeroAttrEffect> effects)
    {
        bool wasDragon = HasStatus(p, 1261204);
        int stacks = AwakenDragonLocked(p, amount, effects);
        int atkDelta = !wasDragon && HasStatus(p, 1261204) ? 4 : 0;
        if (atkDelta > 0 && role != null)
        {
            role.InitAtk += atkDelta;
            role.Atk += atkDelta;
            role.MinAtk += atkDelta;
            role.MaxAtk += atkDelta;
        }
        return (stacks, atkDelta);
    }

    // 126 撕咬(10012) 临时增攻写入面板攻击并挂 1261202（CurrentAction, K=1），战后/倒地精确撤销。
    private void ApplyBiteAttackBuffLocked(Player p, int bonus, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || bonus <= 0) return;
        PutHeroStatus(p, 1261202, 10012, 0, 1, effects, buff_source.Types.source.Card);
        AdjustHeroStats(p, bonus, 0, effects);
        _biteTempAtk[p.Id] = _biteTempAtk.GetValueOrDefault(p.Id) + bonus;
    }

    private void RevertBiteAttackBuffLocked(Player p, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null) return;
        if (_biteTempAtk.Remove(p.Id, out int delta) && delta != 0)
            AdjustHeroStats(p, -delta, 0, effects);
        while (RemoveBuffByIdLocked(p, 1261202, effects)) { }
    }

    // 记录发牌前其他角色的手牌快照，用于按实际新增手牌张数推进被动计数。
    private Dictionary<long, HashSet<int>> RememberHands(Player p)
    {
        if (!IsPveRoom || p.Hero.HeroId is not (118 or 126) || HasStatus(p, 1261204))
            return null;
        return Room.Players.Where(x => x != p && x.Hero != null).ToDictionary(
            x => x.Id, x => x.Hero.Cards.Select(c => c.UniqueId).ToHashSet());
    }

    private void CheckGrantedCardsLocked(Player p, Dictionary<long, HashSet<int>> before, List<HeroAttrEffect> effects)
    {
        if (before == null)
            return;
        if (p.Hero.HeroId == 118)
        {
            foreach (var ally in Room.Players.Where(x => x.Hero?.TeamId == p.Hero.TeamId &&
                before.TryGetValue(x.Id, out var ids) && x.Hero.Cards.Any(c => !ids.Contains(c.UniqueId))))
            {
                int count = ally.Hero.Cards.Count(c => !before[ally.Id].Contains(c.UniqueId));
                PutHeroStatus(p, 1181201, 11812, Layers(p, 1181201) + count, 0, effects);
                AddSalaryStacksLocked(ally, 1, effects);
                AddSalaryStacksLocked(p, 1, effects);
            }
            return;
        }
        int n = Room.Players.Sum(x => before.TryGetValue(x.Id, out var ids)
            ? x.Hero.Cards.Count(c => !ids.Contains(c.UniqueId))
            : 0);
        if (n > 0)
            AwakenDragonLocked(p, n, effects);
    }

    private sealed class ChargePlan
    {
        public int Points;
        public bool Powered;
        public readonly List<long> Captured = new();
    }

    private void CollectChargeMonsters(Player mover, ChargePlan plan)
    {
        foreach (var m in SkillEnemies(mover).Where(m => m.Hero.NodeId == mover.Hero.NodeId &&
            !IsAlanaIronMaidenActiveLocked(m) && !IsFloating(m)))
            if (!plan.Captured.Contains(m.Id))
                plan.Captured.Add(m.Id);
    }

    private void ApplyRoarLocked(Player opponent, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || !IsMonsterActor(opponent))
            return;
        var key = (opponent.Id, 1261203);
        if (!_roundStats.ContainsKey(key))
        {
            int def = -Math.Min(opponent.Hero.Defense, 3);
            AdjustHeroStats(opponent, 0, def, effects);
            _roundStats[key] = (Room.Round + 1, 0, def);
        }
        PutHeroStatus(opponent, 1261203, 10013, 1, 1, effects, buff_source.Types.source.Card);
        effects.Add(new HeroAttrEffect
        {
            PlayerId = opponent.Id,
            AddMove = new HeroAddMoveChangeS2C
            {
                PlayerId = opponent.Id,
                CurrDecMove = 9
            }
        });
    }

    private int RoarPenalty(Player monster) => Layers(monster, 1261203) > 0 ? 9 : 0;

    private void ApplyChargeStat(Player p, int id, int atk, int def, List<HeroAttrEffect> effects)
    {
        var key = (p.Id, id);
        if (_roundStats.TryGetValue(key, out var old))
        {
            atk = old.Atk;
            def = old.Def;
        }
        else
        {
            def = Math.Max(def, -p.Hero.Defense);
            AdjustHeroStats(p, atk, def, effects);
        }
        int rounds = IsPveRoom ? 2 : 1;
        _roundStats[key] = (Room.Round + rounds, atk, def);
        PutHeroStatus(p, id, IsPveRoom ? 12802 : 12801, 1, rounds, effects);
    }

    private async Task<bool> CrossRoadblockLockedAsync(Player mover, ChargePlan plan)
    {
        int node = mover.Hero.NodeId;
        if (!_landTraps.TryGetValue(node, out var list))
            return false;
        var item = list.FirstOrDefault(x => x.SummonId is 2100 or 2101);
        if (item.SummonId == 0)
            return false;
        if (item.SummonId == 2100 && !IsPveRoom && mover.Hero.HeroId == 128)
        {
            var effects = new List<HeroAttrEffect>();
            ReduceHeroSkillCdLocked(mover, 2, effects);
            PutHeroStatus(mover, 1281102, 12811, 1, 0, effects);
            AppendAddMoveSyncEffectLocked(mover, effects);
            await PushHeroAttrsLockedAsync(mover.Id, CauseOrigin.Types.source.Skill, 12811, effects);
        }
        if (item.SummonId == 2100 && (!IsPveRoom || mover.Hero.HeroId != 128))
            return await TryConsumeRoadblockOnNodeLockedAsync(node);
        list.Remove(item);
        if (Room.LandBuffs.TryGetValue(node, out var arr))
            arr.Buffs.Remove(item.BuffUid);
        await BroadcastLandBuffNodeLockedAsync(node);
        bool stopMove = true;
        if (IsPveRoom && mover.Hero.HeroId == 128)
        {
            if (item.SummonId == 2100 && mover.Hero.Cards.Count < DealLimit(Room.MapType))
            {
                mover.Hero.Cards.Add(CreateCardInfo(20033));
                await PushHeroAttrsLockedAsync(mover.Id, CauseOrigin.Types.source.Skill, 12812,
                    new[] { BuildCardChangeEffect(mover.Id, mover.Hero) });
            }
            if (plan != null)
            {
                if (item.SummonId == 2101)
                    plan.Powered = true;
                stopMove = false;
            }
        }
        if (item.SummonId == 2101 && _nextBlockMove.Add(mover.Id))
        {
            var fx = new List<HeroAttrEffect>();
            PutHeroStatus(mover, 210102, 2101, 1, 0, fx, buff_source.Types.source.Summon);
            AppendAddMoveSyncEffectLocked(mover, fx);
            await PushHeroAttrsLockedAsync(mover.Id, CauseOrigin.Types.source.LandBuff, 2101, fx);
        }
        return stopMove;
    }

    private async Task<Player> FinishChargeLockedAsync(Player mover, ChargePlan plan)
    {
        _charges.Remove(mover.Id);
        var effects = new List<HeroAttrEffect>();
        RemoveBuffByIdLocked(mover, IsPveRoom ? 1280203 : 1280102, effects);
        var h = mover.Hero;
        if (plan.Powered)
            ApplyChargeStat(mover, 1280202, 2, 0, effects);
        var captured = plan.Captured.Select(GetActor).Where(m => m?.Hero?.Hp > 0).ToList();
        foreach (var m in captured)
        {
            SyncSkillPlace(m, h.NodeId, h.BackNodeId, h.FrontNodeIds, effects);
            if (!IsPveRoom)
                ApplyChargeStat(m, 1280101, 0, -3, effects);
            else if (plan.Powered)
                ApplyChargeStat(m, 1280201, 0, -2, effects);
        }
        if (effects.Count > 0)
            await PushHeroAttrsLockedAsync(mover.Id, CauseOrigin.Types.source.Skill, IsPveRoom ? 12802 : 12801, effects);
        if (captured.Count == 0)
            return null;
        _movementEncounterPlayerId = mover.Id;
        _movementEncounterNodeId = h.NodeId;
        foreach (var m in captured.Skip(1))
            _movementEncounterQueue.Enqueue(m.Id);
        return captured[0];
    }

    private bool HasShadow(Player p, int node) =>
        _landTraps.TryGetValue(node, out var list) && list.Any(x => x.OwnerId == p.Id && x.SummonId == 11111);

    private async Task<int> UpdateShadowsLockedAsync(long owner, bool absorb)
    {
        int count = 0;
        foreach (var (node, list) in _landTraps.ToArray())
        {
            if (!Room.LandBuffs.TryGetValue(node, out var arr))
                continue;
            bool changed = false;
            foreach (var item in list.Where(x => x.SummonId == 11111 && (absorb ? x.OwnerId == owner : true)).ToArray())
            {
                if (!arr.Buffs.TryGetValue(item.BuffUid, out var b))
                {
                    list.Remove(item);
                    continue;
                }
                changed = true;
                if (!absorb && --b.KeepRound > 0)
                    continue;
                list.Remove(item);
                arr.Buffs.Remove(item.BuffUid);
                count++;
            }
            if (changed)
                await BroadcastLandBuffNodeLockedAsync(node);
        }
        return count;
    }

    private async Task<bool> ResolveShadowStopLockedAsync(Player monster)
    {
        if (!_landTraps.TryGetValue(monster.Hero.NodeId, out var list))
            return false;
        foreach (var item in list.Where(x => x.SummonId == 11111).ToArray())
        {
            var owner = GetPlayer(item.OwnerId);
            if (owner?.Hero == null)
                continue;
            var effects = new List<HeroAttrEffect>();
            var killed = new List<Player>();
            ApplyHero307SkillDamageHitLocked(owner, monster, 1, GetNewRelicAllDamageBonusLocked(owner, monster, true), effects, killed);
            if (effects.Count > 0)
                await PushHeroAttrsLockedAsync(owner.Id, CauseOrigin.Types.source.Skill, 11111, effects);
            if (killed.Count == 0)
                continue;
            await OnMonsterKilledInPveLockedAsync(owner, monster);
            if (!await CheckVictoryLockedAsync())
                _ = RunDelayedAsync(450, ExecuteNextMonsterTurnAsync);
            return true;
        }
        return false;
    }

    private bool AcceptActiveRequest(Player p, UseEffectCardC2S req)
    {
        if (!CanUseActiveSkill(p) || _battle != null || _inMonsterPhase ||
            _currentTurnIndex < 0 || _currentTurnIndex >= Room.Players.Count || Room.Players[_currentTurnIndex].Id != p.Id)
            return false;
        int expected = GetPlayerActiveSkillId(p);
        int requested = req.SkillId > 0 ? req.SkillId : expected;
        // Some clients send the base skill even when the selected talent replaces it.
        if (requested != expected && requested != _configs.GetHeroActiveSkillId(p.Hero.HeroId, IsPveRoom))
            return false;
        req.SkillId = expected;
        return ValidSkillSelection(p, req);
    }
}
