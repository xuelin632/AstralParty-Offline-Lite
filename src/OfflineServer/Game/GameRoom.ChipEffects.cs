using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private readonly Dictionary<long, HashSet<int>> _knownHands = new();
    private readonly HashSet<long> _loopReady = new();
    private long? _loopSelection;
    private readonly Dictionary<long, (int Attack, int Defense)> _roundChipStats = new();
    private readonly HashSet<long> _normalLinkReleasePlayers = new();

    private async Task SyncChipListAsync(Player p)
    {
        var sync = new SyncRelicsS2C { PlayerId = p.Id };
        foreach (var entry in p.Hero.SelectRelics) sync.SelectRelics[entry.Key] = entry.Value;
        await _sink.SendPushAsync(CmdIds.SyncRelicsS2C, sync);
    }

    private async Task ReviveWithWatchAsync(Player p, List<HeroAttrEffect> effects)
    {
        var h = p.Hero;
        if (h.Hp > 0 || !HasRelic(p, 50074)) return;
        h.SelectRelics[50074] = false;
        h.SelectRelics[50080] = true;
        h.ReviveRoundNum = 0;
        _timeWatchFreezeMonstersThisRound = true;
        HealWithOverflowLocked(p, h.MaxHp, effects);
        await SyncChipListAsync(p);
    }

    private async Task PromptAfterTurnEffectsAsync(Player p)
    {
        if (HasBomb(p))
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.BombThrowDiceC2S, PlayerId = p.Id };
            await PushPredictActionLockedAsync(CmdIds.BombThrowDiceC2S, p.Id, sn, new BombThrowDiceC2S());
            return;
        }
        var cards = GetUsableEffectCardIds(p.Hero);
        bool skill = CanUseActiveSkill(p);
        if (cards.Count > 0 || skill) await PromptUseEffectCardLockedAsync(p, cards, skill);
        else await PromptThrowDiceLockedAsync(p);
    }

    // 同一批效果可能包含多份手牌快照。按新增卡牌的实例编号计数，不按牌面或净手牌数计数。
    private void ApplyChipCardGains(List<HeroAttrEffect> effects)
    {
        foreach (var id in effects.Where(e => e?.Card != null).Select(e => e.PlayerId).Distinct().ToArray())
        {
            var p = GetPlayer(id);
            bool stock = IsPveRoom && p?.Hero?.HeroId == 108 && HasHeroBreak(p, 10801);
            if (p?.Hero == null) continue;
            _knownHands.TryGetValue(id, out var before);
            var added = p.Hero.Cards.Where(c => before == null || !before.Contains(c.UniqueId)).ToArray();
            int gained = added.Length;
            if (Room.RoomTerms.Contains(60009) && p.Hero.Hp > 0)
            {
                foreach (var card in added)
                    if (TryTerm60009CopyCardLocked(p, card)) gained++;
                if (gained > added.Length)
                {
                    var last = effects.Last(e => e?.Card != null && e.PlayerId == id);
                    last.Card = BuildCardChangeEffect(id, p.Hero).Card;
                    QueueHandLimitCheck(p);
                }
            }
            _knownHands[id] = p.Hero.Cards.Select(c => c.UniqueId).ToHashSet();
            if (Room.MapType == 11 && gained > 0) _pendingLuckyStar.Enqueue((p, gained));
            if (gained <= 0 || p.Hero.Hp <= 0) continue;
            if (stock)
            {
                int total = Layers(p, 1081201) + gained;
                // Keep the full count until the owner's end-of-turn discard has resolved.
                PutHeroStatus(p, 1081201, 10812, total, 0, effects);
            }
            if (HasRelic(p, 50027)) AddCureStacksLocked(p, gained, effects);
            if (HasRelic(p, 50056)) HealWithOverflowLocked(p, gained, effects);
        }
    }

    private void ApplySupportHealing(Player caster, List<HeroAttrEffect> effects)
    {
        if (!HasRelic(caster, 50041)) return;
        foreach (long id in effects.Where(e => e.Hp?.OriHp > 0 && (e.Hp.ChangeHp > 0 || e.Hp.RealChangeHp > 0))
            .Select(e => e.PlayerId).Distinct().ToArray())
        {
            var ally = GetPlayer(id);
            if (id == caster.Id || ally?.Hero?.TeamId != caster.Hero.TeamId || IsMonsterActor(ally)) continue;
            AddCureStacksLocked(caster, 2, effects);
            AddCureStacksLocked(ally, 2, effects);
        }
    }

    private void OnChipLandingLocked(Player player, LandType land, List<HeroAttrEffect> effects)
    {
        if (!HasRelic(player, 50088) || land is not (LandType.MoveAgain or LandType.MonsterPursuit)) return;
        AddEnergyStacksLocked(player, 3, effects);
        PutHeroStatus(player, 5008802, 50088, 1, 0, effects);
        AppendAddMoveSyncEffectLocked(player, effects);
    }

    private void GiveRoundStats(Player p, int attack, int defense, List<HeroAttrEffect> effects)
    {
        var old = _roundChipStats.GetValueOrDefault(p.Id);
        _roundChipStats[p.Id] = (old.Attack + attack, old.Defense + defense);
        AdjustHeroStats(p, attack, defense, effects);
    }

    private void ExpireRoundChips(List<HeroAttrEffect> effects)
    {
        foreach (var (id, gain) in _roundChipStats)
        {
            var p = GetPlayer(id);
            if (p?.Hero == null) continue;
            AdjustHeroStats(p, -gain.Attack, -gain.Defense, effects);
            RemoveBuffByIdLocked(p, 5007002, effects);
            RemoveBuffByIdLocked(p, 5008702, effects);
        }
        _roundChipStats.Clear();
        _relicGongReduction.Clear();
    }

    private void OnChipDamaged(Player p, List<HeroAttrEffect> effects)
    {
        if (p?.Hero == null || IsMonsterActor(p)) return;
        if (HasRelic(p, 50053))
        {
            _relicAnchorTempAtk[p.Id] = _relicAnchorTempAtk.GetValueOrDefault(p.Id) + 1;
            ChipProgress(p, 50053, effects, _relicAnchorTempAtk[p.Id]);
            AdjustHeroStats(p, 1, 0, effects);
        }
        if (HasRelic(p, 50060) && _relicSnakeReduction.TryAdd(p.Id, 2))
        {
            AdjustHeroStats(p, 2, 0, effects);
            ChipProgress(p, 50060, effects, 1);
        }
        if (HasRelic(p, 50086)) AddEnergyStacksLocked(p, 1, effects);
    }

    private void OnChipDeath(Player killer, Player victim, List<HeroAttrEffect> effects)
    {
        if (IsMonsterActor(victim))
        {
            if (killer?.Hero == null || IsMonsterActor(killer)) return;
            if (HasRelic(killer, 50037))
            {
                AdjustHeroStats(killer, 1, 0, effects);
                ChipProgress(killer, 50037, effects);
            }
            if (HasRelic(killer, 50072) && victim.Hero.MonsterType == Hero.Types.MonsterType.PveEliteMonster)
                ChangeMindStacksLocked(killer, 1, effects);
            return;
        }
        OnChipDamaged(victim, effects);
        // 温焰 10490101 配置为 IsDeathClear=true，倒地清除且不增加灰烬之羽净化进度
        // 50037 诅咒之剑持有者永久受青之诅咒(10091202)纠缠，倒地不移除
        foreach (int id in new[] { 10081102, 10091202, 10470101, 10490101 })
        {
            if (id == 10091202 && HasRelic(victim, 50037)) continue;
            RemoveBuffByIdLocked(victim, id, effects);
        }
        OnTridentDeathCleanupLocked(victim, effects);
        if (!HasRelic(victim, 50063)) return;
        ChipProgress(victim, 50063, effects);
        AdjustHeroStats(victim, 1, 1, effects);
        victim.Hero.MaxHp++;
        effects.Add(new HeroAttrEffect { PlayerId = victim.Id, Hp = new HeroHpChangeS2C
        {
            PlayerId = victim.Id, MaxHp = victim.Hero.MaxHp, OriHp = victim.Hero.Hp,
            CurrHp = victim.Hero.Hp, RealHp = victim.Hero.Hp
        } });
    }

    /// <summary>
    /// 50055 三叉戟：玩家倒地时清除 10250101（IsDeathClear=true）并回退临时 +1 攻击/+1 防御。
    /// 已在 OnChipDeath 的玩家倒地分支自动调用。
    /// </summary>
    private void OnTridentDeathCleanupLocked(Player victim, List<HeroAttrEffect> effects)
    {
        if (victim?.Hero == null || IsMonsterActor(victim)) return;
        if (RemoveBuffByIdLocked(victim, 10250101, effects))
        {
            AdjustHeroStats(victim, -1, -1, effects);
        }
    }

    private bool DealChipHit(Player p, Player monster, int damage, List<HeroAttrEffect> effects, List<Player> kills)
    {
        int before = monster.Hero.Hp;
        int bonus = GetNewRelicAllDamageBonusLocked(p, monster, recordUsage: true);
        ApplyHero307SkillDamageHitLocked(p, monster, damage, bonus, effects, kills);
        return monster.Hero.Hp < before;
    }

    private static bool HasModification(Player p) => Layers(p, 10009) > 0 || Layers(p, 102001) > 0;

    private void ResolveLinkContact(Player mover, List<HeroAttrEffect> effects)
    {
        if (mover?.Hero?.Hp is not > 0 || Layers(mover, 10470101) == 0) return;
        // 解除前先收集完整名单。移动者的连理被移除后，同格的其他人也应结算。
        var others = Room.Players.Where(p => p.Id != mover.Id && p.Hero?.Hp > 0 &&
            p.Hero.TeamId == mover.Hero.TeamId && p.Hero.NodeId == mover.Hero.NodeId &&
            Layers(p, 10470101) > 0).OrderBy(p => p.Slot).ToArray();
        if (others.Length == 0) return;
        var cleared = new List<Player>();
        foreach (var p in others.Prepend(mover))
        {
            _normalLinkReleasePlayers.Add(p.Id);
            try
            {
                if (RemoveBuffByIdLocked(p, 10470101, effects)) cleared.Add(p);
            }
            finally
            {
                _normalLinkReleasePlayers.Remove(p.Id);
            }
        }
        foreach (var p in cleared) HealWithOverflowLocked(p, 2, effects);
    }

    private async Task BurstCrimsonSpiritAsync(Player monster)
    {
        var effects = new List<HeroAttrEffect>();
        foreach (var p in Room.Players.Where(p => p.Hero?.Hp > 0 &&
            _board.GetDistance(p.Hero.NodeId, monster.Hero.NodeId) <= 3))
            PutHeroStatus(p, 10081102, 100811, 1, 3, effects);
        DealEventDamageLocked(monster, monster.Hero.Hp, effects);
        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 100811, effects);
    }

    private void TickChipStatuses(Player p, List<HeroAttrEffect> effects)
    {
        if (p.Hero.Hp <= 0) return;
        if (Layers(p, 10470101) > 0) AdjustHeroStats(p, -1, -1, effects);
        if (Layers(p, 10081102) > 0) DealEventDamageLocked(p, 1, effects);
        if (Room.MapId != 82014) CountDownModification(p, effects);
    }

    private void CountDownModification(Player p, List<HeroAttrEffect> effects)
    {
        int mod = Layers(p, 10009);
        if (mod <= 0 || p.Hero.Hp <= 0) return;
        if (mod > 1) PutHeroStatus(p, 10009, 103301, mod - 1, 99, effects);
        else
        {
            RemoveBuffByIdLocked(p, 10009, effects);
            DealEventDamageLocked(p, p.Hero.Hp, effects);
        }
    }

    private void ApplyModification(Player target, int amount, int source, List<HeroAttrEffect> effects)
    {
        if (target.Hero.Hp <= 0) return;
        int old = Layers(target, 10009) + Layers(target, 102001);
        RemoveBuffByIdLocked(target, 102001, effects);
        int count = old + amount + (HasRelic(target, 50062) ? 1 : 0);
        PutHeroStatus(target, 10009, source, count, 99, effects);
    }

    private void OnChipStatusRemoved(Player p, int id, List<HeroAttrEffect> effects)
    {
        if (id == 10470101 && HasRelic(p, 50068) && _normalLinkReleasePlayers.Remove(p.Id))
        {
            AdjustHeroStats(p, 1, 1, effects);
            ChipProgress(p, 50068, effects);
        }
        if (id == 5007102) AdjustHeroStats(p, -2, 0, effects);
    }

    /// <summary>
    /// 5007102 新春祝福（攻+2、速+2，CurrentAction, KeepRound=1）：在持有者行动结束时清除并同步移速。
    /// 已在 OnRelicTurnEndLocked 中自动调用。
    /// </summary>
    private void ExpireFestivalBlessingOnActionEndLocked(Player player, List<HeroAttrEffect> effects)
    {
        if (player?.Hero == null || IsMonsterActor(player)) return;
        if (RemoveBuffByIdLocked(player, 5007102, effects))
        {
            AppendAddMoveSyncEffectLocked(player, effects);
        }
    }

    // 50071 节日红包：按 Relic.json Params 配置权重与数值抽取 1~3 种不重复新春祝福
    // Params: [21009,1, 21009,3, 1,3, 1000,1000,1000, 3000,3000,3000,3000,3000,20, 6, 5007102,2,2, 3, 2, 2, 21023,1]
    private void GrantFestivalBlessings(List<HeroAttrEffect> effects)
    {
        int[] countWeights = { 1000, 1000, 1000 };
        int[] blessingIds = { 0, 1, 2, 3, 4, 5 };
        int[] blessingWeights = { 3000, 3000, 3000, 3000, 3000, 20 };

        static int PickWeightedIndex(IReadOnlyList<int> weights)
        {
            int total = 0;
            for (int i = 0; i < weights.Count; i++) total += weights[i];
            int roll = Random.Shared.Next(total);
            int acc = 0;
            for (int i = 0; i < weights.Count; i++)
            {
                acc += weights[i];
                if (roll < acc) return i;
            }
            return weights.Count - 1;
        }

        foreach (var p in Room.Players.Where(p => p.Hero?.Hp > 0))
        {
            var h = p.Hero;
            int count = PickWeightedIndex(countWeights) + 1;
            var remainingIds = new List<int>(blessingIds);
            var remainingWeights = new List<int>(blessingWeights);

            for (int n = 0; n < count && remainingIds.Count > 0; n++)
            {
                int idx = PickWeightedIndex(remainingWeights);
                int choice = remainingIds[idx];
                remainingIds.RemoveAt(idx);
                remainingWeights.RemoveAt(idx);

                switch (choice)
                {
                    case 0: // +6 星币
                        int old = h.Gold;
                        h.Gold += 6;
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = p.Id,
                            Gold = new HeroGoldChangeS2C { PlayerId = p.Id, OriGold = old, ChangeGold = 6, CurrGold = h.Gold }
                        });
                        break;
                    case 1: // 5007102（攻+2、速+2，CurrentAction, KeepRound=1）
                        if (Layers(p, 5007102) == 0) AdjustHeroStats(p, 2, 0, effects);
                        PutHeroStatus(p, 5007102, 50071, 1, 1, effects, buff_source.Types.source.Relic);
                        AppendAddMoveSyncEffectLocked(p, effects);
                        break;
                    case 2: // +3 层治愈
                        AddCureStacksLocked(p, 3, effects);
                        break;
                    case 3: // +2 层薪资
                        AddSalaryStacksLocked(p, 2, effects);
                        break;
                    case 4: // 摸 2 张随机牌（允许超手牌上限）
                        DrawCardsAllowOverflowLocked(p, 2);
                        NormalizeHeroCards(h);
                        effects.Add(BuildCardChangeEffect(p.Id, h));
                        break;
                    case 5: // 获得 1 张 21023（允许超手牌上限）
                        h.Cards.Add(CreateCardInfo(21023));
                        NormalizeHeroCards(h);
                        effects.Add(BuildCardChangeEffect(p.Id, h));
                        break;
                }
            }
        }
    }
}
