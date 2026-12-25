using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private static bool HasStatus(Player p, int id) =>
        p?.Hero?.Buffs.Values.Any(b => b.BuffId == id) == true;

    private int _forestSupplyRound = -1;
    private int _lastSwordPulse = -1;

    private void InitializeForest()
    {
        _forestSupplyRound = _lastSwordPulse = -1;
        Room.BuildingGuids.Clear();
        Room.Buildings.Clear();
        Room.SwordMissions.Clear();
        Room.BuildBuffIndex.Clear();
        if (!IsPveRoom || Room.MapId != 82017) return;
        Room.BuildingGuids.AddRange(Enumerable.Range(1, GardenNodes.Length - 1));
        Room.Buildings[1] = 30000;
        foreach (var (id, count) in new[] { (1001, 6), (1002, 10) })
            Room.SwordMissions.Add(new SwordMission
            {
                SwordMissionId = id, Guid = 1, State = SwordMission.Types.State.Accept,
                Targets = { new MapMissionTarget { TargetType = MapMissionTarget.Types.Type.BuildBuilding, TargetNum = count } }
            });
    }

    private int PlantCount() => Room.Buildings.Values.Count(b => b is >= 30001 and <= 30006);

    private async Task UpdateSwordMissionsAsync(Player builder)
    {
        if (Room.MapId != 82017) return;
        int built = PlantCount();
        foreach (var mission in Room.SwordMissions)
        {
            if (mission.State != SwordMission.Types.State.Accept || mission.Targets.Count == 0) continue;
            int goal = mission.SwordMissionId switch
            {
                1001 => 6,
                1002 => 10,
                _ => -1
            };
            if (goal < 0) continue;
            int remaining = Math.Max(0, goal - built);
            bool changed = mission.Targets[0].TargetNum != remaining;
            mission.Targets[0].TargetNum = remaining;
            if (remaining == 0)
            {
                mission.State = SwordMission.Types.State.Complete;
            }
            else if (!changed)
            {
                continue;
            }
            await _sink.SendPushAsync(CmdIds.SwordMissionNotifyS2C,
                new SwordMissionNotifyS2C { Mission = mission.Clone(), PlayerId = builder.Id });
            if (remaining != 0 || mission.SwordMissionId != 1002) continue;
            var fx = new List<HeroAttrEffect>();
            PutHeroStatus(builder, 8000002, 30000, 0, 0, fx, buff_source.Types.source.Build);
            await PushHeroAttrsLockedAsync(builder.Id, CauseOrigin.Types.source.Building, 30000, fx);
        }
    }

    private static void TriggerBuilding(Player p, int slot, List<HeroAttrEffect> fx) =>
        fx.Add(new HeroAttrEffect { PlayerId = p.Id, BuildingTrigger = new BuildingTriggerS2C
            { PlayerId = p.Id, LandBuildingGuid = slot } });

    private async Task ForestLandingAsync(Player p)
    {
        if (Room.MapId != 82017 || p.Hero.Hp <= 0) return;
        int slot = Array.IndexOf(GardenNodes, p.Hero.NodeId);
        if (slot < 2 || !Room.Buildings.TryGetValue(slot, out int build)) return;
        var fx = new List<HeroAttrEffect>();
        switch (build)
        {
            case 30001:
                PutHeroStatus(p, 8000101, build, 0, 0, fx, buff_source.Types.source.Build);
                AppendAddMoveSyncEffectLocked(p, fx);
                break;
            case 30002:
                var h = p.Hero;
                int before = h.Hp;
                h.MaxHp++;
                h.Hp++;
                fx.Add(new HeroAttrEffect { PlayerId = p.Id, Hp = new HeroHpChangeS2C
                    { PlayerId = p.Id, OriHp = before, CurrHp = h.Hp, RealHp = h.Hp, MaxHp = h.MaxHp,
                      ChangeHp = 1, RealChangeHp = 1 } });
                break;
            case 30005:
                AddCounterStacksLocked(p, 1, fx);
                PutHeroStatus(p, 8000501, build, 0, 0, fx, buff_source.Types.source.Build);
                break;
            default: return;
        }
        TriggerBuilding(p, slot, fx);
        await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Building, build, fx);
    }

    private async Task EndForestGuardAsync()
    {
        var fx = new List<HeroAttrEffect>();
        foreach (var p in Room.Players)
            if (RemoveBuffByIdLocked(p, 8000001, fx)) AdjustHeroStats(p, -2, 0, fx);
        if (fx.Count > 0) await PushHeroAttrsLockedAsync(fx[0].PlayerId, CauseOrigin.Types.source.Building, 30000, fx);
    }

    private async Task ForestRoundAsync()
    {
        if (Room.MapId != 82017 || !IsPveRoom || _forestSupplyRound == Room.Round) return;
        _forestSupplyRound = Room.Round;
        await EndForestGuardAsync();
        var live = Room.Players.Where(p => p.Hero?.Hp > 0).OrderBy(p => p.Slot).ToList();
        var fx = new List<HeroAttrEffect>();
        var guard = live.MinBy(p => p.Hero.Hp);
        if (guard != null && Room.SwordMissions.Any(m => m.SwordMissionId == 1001 && m.State == SwordMission.Types.State.Complete))
        {
            AdjustHeroStats(guard, 2, 0, fx);
            PutHeroStatus(guard, 8000001, 30000, 0, 1, fx, buff_source.Types.source.Build);
        }
        if (fx.Count != 0) await PushHeroAttrsLockedAsync(guard?.Id ?? fx[0].PlayerId, CauseOrigin.Types.source.Building, 30000, fx);

        foreach (var (slot, build) in Room.Buildings)
        {
            if (build != 30004 || slot < 2 || slot >= GardenNodes.Length) continue;
            var gold = new List<HeroAttrEffect>();
            foreach (var p in live)
            {
                int distance = _board.GetDistance(GardenNodes[slot], p.Hero.NodeId);
                if (distance < 0 || distance > 5) continue;
                int old = p.Hero.Gold;
                p.Hero.Gold += 3;
                gold.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C
                    { PlayerId = p.Id, OriGold = old, ChangeGold = 3, CurrGold = p.Hero.Gold } });
                TriggerBuilding(p, slot, gold);
            }
            if (gold.Count > 0) await PushHeroAttrsLockedAsync(gold[0].PlayerId, CauseOrigin.Types.source.Building, build, gold);
        }
    }

    // 圣剑英雄专用伤害路径：不附带侵蚀，伤害类型对齐官服实录 DamageType=8
    private void DealSwordHeroHitLocked(Player caster, Player victim, int baseDamage, List<HeroAttrEffect> effects, List<Player> killedMonsters)
    {
        if (victim?.Hero == null || victim.Hero.Hp <= 0 || baseDamage <= 0) return;
        int extraBonus = GetNewRelicAllDamageBonusLocked(caster, victim, recordUsage: true);
        int dmg = baseDamage + GetHero308CourageDamageBonusLocked(caster) + extraBonus;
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
                ChangeHp = IsPveRoom ? -committedDamage : -dmg,
                OriHp = ori,
                CurrHp = victim.Hero.Hp,
                RealChangeHp = -realDmg,
                RealHp = victim.Hero.Hp,
                MaxHp = victim.Hero.MaxHp,
                DamageType = 8,
                Killer = caster.Id
            }
        });

        if (victim.Hero.Hp == 0)
        {
            HandleHeroKilledLocked(caster, victim, effects);
            if (IsMonsterActor(victim) && !killedMonsters.Contains(victim))
            {
                killedMonsters.Add(victim);
            }
        }
        else if (realDmg > 0)
        {
            TryTriggerDamagedPassiveLocked(victim, effects);
        }
    }

    private async Task SwordHeroEndAsync(Player p)
    {
        if (Room.MapId != 82017 || p.Hero?.Hp is not > 0 || _lastSwordPulse == Room.Round) return;
        var sword = p.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 8000002);
        if (sword == null) return;
        _lastSwordPulse = Room.Round;
        int amount = PlantCount();
        var fx = new List<HeroAttrEffect>();
        var killed = new List<Player>();
        foreach (var m in LivingMonsters().Where(m => Distance(p, m) is >= 0 and <= 4).ToArray())
            DealSwordHeroHitLocked(p, m, amount, fx, killed);
        if (fx.Count > 0) await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.HeroBuff, sword.UniqueId, fx);
        foreach (var m in killed.Distinct()) await OnMonsterKilledInPveLockedAsync(p, m);
    }
}
