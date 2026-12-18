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
        h.SelectRelics.Remove(50074);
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
            if (!stock && !HasRelic(p, 50027) && !HasRelic(p, 50056)) continue;
            var hand = p.Hero.Cards.Select(c => c.UniqueId).ToHashSet();
            int gained = _knownHands.TryGetValue(id, out var before) ? hand.Count(uid => !before.Contains(uid)) : hand.Count;
            _knownHands[id] = hand;
            if (gained <= 0 || p.Hero.Hp <= 0) continue;
            if (stock)
            {
                int total = Layers(p, 1081201) + gained;
                PutHeroStatus(p, 1081201, 10812, total % 25, 0, effects);
                for (int j = 25; j <= total; j += 25) _stockRewards.Enqueue(p);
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
        foreach (int id in new[] { 10081102, 10091202, 10470101, 10490101 })
            RemoveBuffByIdLocked(victim, id, effects);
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
            if (RemoveBuffByIdLocked(p, 10470101, effects)) cleared.Add(p);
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
        if (id == 10470101 && HasRelic(p, 50068))
        {
            AdjustHeroStats(p, 1, 1, effects);
            ChipProgress(p, 50068, effects);
        }
        if (id == 5007102) AdjustHeroStats(p, -2, 0, effects);
    }

    // 红包的随机组合按本地配置的奖励参数近似，未确认各档在官服的权重。
    private void GrantFestivalBlessings(List<HeroAttrEffect> effects)
    {
        foreach (var p in Room.Players.Where(p => p.Hero?.Hp > 0))
        {
            var h = p.Hero;
            var choices = new[] { 0, 1, 2, 3, 4, 5 };
            Random.Shared.Shuffle(choices);
            int count = Random.Shared.Next(1, 4);
            foreach (int choice in choices.Take(count))
            {
                switch (choice)
                {
                    case 0:
                        int old = h.Gold;
                        h.Gold += 6;
                        effects.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C
                            { PlayerId = p.Id, OriGold = old, ChangeGold = 6, CurrGold = h.Gold } });
                        break;
                    case 1:
                        HealWithOverflowLocked(p, 2, effects);
                        break;
                    case 2:
                        if (Layers(p, 5007102) == 0) AdjustHeroStats(p, 2, 0, effects);
                        PutHeroStatus(p, 5007102, 50071, 1, 1, effects, buff_source.Types.source.Relic);
                        break;
                    case 3:
                        AddSalaryStacksLocked(p, 2, effects);
                        break;
                    case 4:
                        ReduceHeroSkillCdLocked(p, 2, effects);
                        break;
                    case 5:
                        if (h.Cards.Count < _configs.GetHandCardLimit(Room.MapType))
                        {
                            h.Cards.Add(CreateCardInfo(Random.Shared.Next(1000) == 0 ? 21023 : 21009));
                            effects.Add(BuildCardChangeEffect(p.Id, h));
                        }
                        break;
                }
            }
        }
    }
}
