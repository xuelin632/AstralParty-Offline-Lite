using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private bool AdvanceCardCounter(Player p, int chip, int period, List<HeroAttrEffect> effects)
    {
        if (!HasRelic(p, chip)) return false;
        int id = chip * 100 + 1;
        int progress = (Layers(p, id) + 1) % period;
        PutHeroStatus(p, id, chip, progress, 0, effects, buff_source.Types.source.Relic);
        return progress == 0;
    }

    // 角色技能的“一轮”在持有者下次行动前结算，和全局轮次奖励分开计时。
    private readonly Dictionary<long, (int Atk, int Def)> _actionStats = new();
    private readonly Dictionary<(long Owner, long Target), int> _erosion = new();

    private void SetActionStats(Player p, int attack, int defense, List<HeroAttrEffect> effects)
    {
        var old = _actionStats.GetValueOrDefault(p.Id);
        _actionStats[p.Id] = (attack, defense);
        AdjustHeroStats(p, attack - old.Atk, defense - old.Def, effects);
    }

    private void ClearActionStats(Player p, List<HeroAttrEffect> effects)
    {
        if (_actionStats.Remove(p.Id, out var stat))
            AdjustHeroStats(p, -stat.Atk, -stat.Def, effects);
        RemoveBuffByIdLocked(p, 1201202, effects);
        RemoveBuffByIdLocked(p, 1201302, effects);
        RemoveBuffByIdLocked(p, 1240201, effects);
        RemoveBuffByIdLocked(p, 1240101, effects);
        if (_paparaLifestealThisRound.Remove(p.Id))
        {
            RemoveBuffByIdLocked(p, 1060101, effects);
            RemoveBuffByIdLocked(p, 1060102, effects);
        }
    }

    private void ExpireErosion(Player owner, List<HeroAttrEffect> effects)
    {
        foreach (var key in _erosion.Keys.Where(k => k.Owner == owner.Id).ToArray())
        {
            _erosion.Remove(key, out int count);
            if (GetActor(key.Target) is not { Hero: not null } target) continue;
            int left = Layers(target, 1291202) - count;
            if (left > 0) PutHeroStatus(target, 1291202, 12912, left, 1, effects, buff_source.Types.source.Summon);
            else RemoveBuffByIdLocked(target, 1291202, effects);
        }
    }

    private CardInfo DealCombatCard(Player p, List<HeroAttrEffect> effects)
    {
        var pool = _configs.GetPublicBattleCards(Room.MapId, Room.MapType, null);
        int index = PickPublicIndex(pool, entry => entry.Id, p.Hero);
        if (index < 0) return null;
        var c = CreateCardInfo(pool[index].Id);
        p.Hero.Cards.Add(c);
        effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
        return c;
    }

    private void StartFirewall(Player p, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom)
        {
            if (p.Hero.HeroId == 120 && p.Hero.Hp > 0 && !SkillEnemies(p).Any(x =>
                _board.GetDistance(p.Hero.NodeId, x.Hero.NodeId) <= 3))
            {
                SetActionStats(p, 1, 1, effects);
                DealCombatCard(p, effects);
            }
            return;
        }
        if (p.Hero.HeroId != 120 || p.Hero.Hp <= 0 ||
            SkillEnemies(p).Any(m => _board.GetDistance(p.Hero.NodeId, m.Hero.NodeId) <= 2)) return;
        int id = HasHeroBreak(p, 12001) ? 1201302 : 1201202;
        if (Layers(p, id) > 0) return;
        PutHeroStatus(p, id, id / 100, 1, 1, effects);
        SetActionStats(p, 2, 2, effects);
        DealCombatCard(p, effects);
    }

    private void DiscardFirewallCard(Player p, List<HeroAttrEffect> effects)
    {
        var cards = p.Hero.Cards.Where(x => _configs.Card.InfoDict.TryGetValue(x.CardId, out var cfg) &&
            cfg.CardType is CardType.Attack or CardType.Defend).ToList();
        if (cards.Count == 0) return;
        p.Hero.Cards.Remove(cards[Random.Shared.Next(cards.Count)]);
        effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
    }

    private void PrecisionStrike(Player caster, Player target, List<HeroAttrEffect> effects, List<Player> killed)
    {
        var card = DealCombatCard(caster, effects);
        if (card == null) return;
        foreach (var monster in SkillEnemies(caster).Where(m =>
            _board.GetDistance(m.Hero.NodeId, target.Hero.NodeId) <= 2).ToArray())
        {
            if (card.BattleCost > 0) DealChipHit(caster, monster, card.BattleCost, effects, killed);
            if (monster.Hero.Hp > 0) PutHeroStatus(monster, 1221202, 12212, 1, 0, effects);
        }
    }

    private static bool IsFloating(Player p) => p?.Hero?.HeroId == 305 && Layers(p, 3050101) > 0;

    private static void AddEdgeGold(Player p, int amount, List<HeroAttrEffect> effects)
    {
        int old = p.Hero.Gold;
        p.Hero.Gold += amount;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = amount, OriGold = old, CurrGold = p.Hero.Gold }
        });
    }

    private void CollectFriendVisits(Player p, List<HeroAttrEffect> effects, List<HeroAttrEffect> blessing)
    {
        foreach (var ally in Room.Players.Where(a => a.Id != p.Id && a.Hero?.Hp > 0 &&
            a.Hero.TeamId == p.Hero.TeamId && a.Hero.NodeId == p.Hero.NodeId))
        {
            AddEdgeGold(p, 1, effects);
            bool complete = Layers(p, 3051202) > 0;
            if (!complete)
            {
                int count = Layers(p, 3051201) + 1;
                if (count < 7) PutHeroStatus(p, 3051201, 30512, count, 0, effects);
                else
                {
                    PutHeroStatus(p, 3051201, 30512, 0, 0, effects);
                    PutHeroStatus(p, 3051202, 30512, 1, 0, effects);
                    complete = true;
                }
            }
            if (IsFloating(p) && p.Hero.Gold >= 3)
            {
                AddEdgeGold(p, -3, effects);
                AddEdgeGold(ally, 3, effects);
                OnRelicAtmTransferLocked(p, ally, effects);
            }
            if (complete)
            {
                PutHeroStatus(ally, 3051203, 30512, 1, 0, effects);
                AppendAddMoveSyncEffectLocked(ally, effects);
            }
            if (ally.Hero.HeroId == 306)
            {
                PutHeroStatus(ally, 3051302, 30513, 1, 0, blessing);
                SetSherryReasoningStacksLocked(ally, Layers(ally, 3061201) + 1, blessing);
                AppendAddMoveSyncEffectLocked(ally, blessing);
            }
        }
    }

    // Map 82017 uses independent building slots. The final two slots are in reverse node order.
    private static readonly int[] GardenNodes = { 0, 0, 3, 4, 5, 14, 15, 16, 22, 23, 24, 30, 31, 32, 41, 42, 49, 48 };

    private static bool CanReceiveCrimeSuspect(Hero sender, Player recipient)
        => sender != null && recipient?.Hero?.Hp > 0 && recipient.Id != sender.PlayerId &&
           !ReferenceEquals(recipient.Hero, sender) && recipient.Hero.TeamId == sender.TeamId;

    private bool ValidateSpecialCardTarget(Player p, UseEffectCardC2S req)
    {
        if (req.CardId == 21021)
            return IsPveRoom && Room.MapId == 82015 && !Room.SkipStory && req.TargetIds.Count == 1 &&
                LivingMonsters(1050).Any(a => a.Id == req.TargetIds[0]);
        if (req.CardId == Lib82016CardCrimeSuspect)
        {
            if (!IsPveRoom || !IsLibrary82016Room || p?.Hero?.Hp is not > 0 ||
                req.UseSkill || req.TargetIds.Count != 1 || req.TargetNodeIds.Count != 0 ||
                req.TargetBuildingGuids.Count != 0 || req.TargetIds[0] == p.Id)
                return false;
            return CanReceiveCrimeSuspect(p.Hero, GetPlayer(req.TargetIds[0]));
        }
        if (IsTrapRangeCard(req.CardId)) return ValidTrapCardTarget(p, req);
        if (!IsPveRoom)
        {
            if (ChecksPvpCardRange(req.CardId)) return ValidPvpRangedCardTarget(p, req);
            return ValidatePvpSpecialCardTargetLocked(p, req);
        }
        if (ChecksCardRange(req.CardId)) return ValidRangedCardTarget(p, req);
        if (req.CardId is 21008 or 21020 or 21034) return ValidCoopTransport(p, req);
        if (req.CardId is 21017 or 21018 or 21019)
        {
            var monster = GetActor(req.TargetIds.FirstOrDefault());
            if (req.TargetIds.Count != 1 || monster?.Hero is not { Hp: > 0, NotSelect: false } || !IsMonsterActor(monster)) return false;
            return SpiritCard(req) switch
            {
                21018 => monster.Hero.HeroId != 1001,
                21019 => _board.GetDistance(p.Hero.NodeId, monster.Hero.NodeId) <=
                    _configs.Card.InfoDict[21019].Params.Last() + p.Hero.CardDistance,
                _ => false
            };
        }
        if (req.CardId == 21010)
        {
            var ally = req.TargetIds.Count == 1 ? GetPlayer(req.TargetIds[0]) : null;
            return ally?.Hero?.Hp > 0 && ally.Id != p.Id && ally.Hero.TeamId == p.Hero.TeamId;
        }
        if (req.CardId == 21015)
        {
            long id = req.TargetIds.FirstOrDefault();
            var t = id == 0 ? p : GetPlayer(id);
            return t?.Hero?.Hp > 0 && HasModification(t);
        }
        if (req.CardId is < 21026 or > 21031) return true;
        if (Room.MapId != 82017)
        {
            int other = req.TargetNodeIds.FirstOrDefault();
            return other > 0 && _board.GetNode(other) != null;
        }
        if (req.TargetBuildingGuids.Count > 1 || req.TargetNodeIds.Count > 1) return false;
        int slot = req.TargetBuildingGuids.Count == 1
            ? req.TargetBuildingGuids[0] : Array.IndexOf(GardenNodes, req.TargetNodeIds.FirstOrDefault());
        if (slot < 2 || slot >= GardenNodes.Length) return false;
        int node = GardenNodes[slot];
        if (req.TargetNodeIds.Count == 1 && req.TargetNodeIds[0] != node) return false;
        if (!FreeForestPlot(node)) return false;
        if (req.TargetNodeIds.Count == 0) req.TargetNodeIds.Add(node);
        if (req.TargetBuildingGuids.Count == 0) req.TargetBuildingGuids.Add(slot);
        return true;
    }

    private bool FreeForestPlot(int node)
    {
        int slot = Array.IndexOf(GardenNodes, node);
        return Room.MapId == 82017 && slot >= 2 && _board.GetNode(node) != null &&
            !_plantedLandNodeIds.Contains(node) && !Room.Buildings.ContainsKey(slot);
    }

    private void SyncPlant(Player p, UseEffectCardC2S req, int node, List<HeroAttrEffect> effects)
    {
        if (Room.MapId != 82017) return;
        int slot = Array.IndexOf(GardenNodes, node);
        if (slot < 2) return;
        int buildId = req.CardId - 21026 + 30001;
        Room.Buildings[slot] = buildId;
        if (!Room.BuildingGuids.Contains(slot)) Room.BuildingGuids.Add(slot);
        Room.LandTypeOverride[node] = _board.GetNode(node).LandType;
        effects.Add(new HeroAttrEffect
        {
            PlayerId = p.Id,
            BuildingChange = new BuildingChangeS2C { PlayerId = p.Id, BuildId = buildId, LandBuildingGuid = slot }
        });
    }

    private void ApplyErosion(Player owner, Player target, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom || owner?.Hero?.HeroId != 129 || !IsSkillEnemy(owner, target)) return;
        var key = (owner.Id, target.Id);
        _erosion[key] = _erosion.GetValueOrDefault(key) + 1;
        PutHeroStatus(target, 1291202, 12912, Layers(target, 1291202) + 1, 1, effects, buff_source.Types.source.Summon);
    }

    private bool HasAbyssAt(int node, int summon) =>
        _landTraps.TryGetValue(node, out var traps) && traps.Any(t => t.SummonId == summon);

    private void EnterAbyss(Player monster, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom)
        {
            ApplyAbyssEntry(monster, false, effects);
            return;
        }
        if (!IsHiroEnemyMonster(monster) || monster.Hero.NotSelect || !HasAbyssAt(monster.Hero.NodeId, 12922) || Layers(monster, 1290201) > 0) return;
        int mod = _turnMoveBonus.GetValueOrDefault(monster.Id) - 2;
        _turnMoveBonus[monster.Id] = mod;
        PutHeroStatus(monster, 1290201, 12922, 1, 0, effects, buff_source.Types.source.Summon);
        SyncMonsterMove(monster, mod, effects);
    }

    private static void SyncMonsterMove(Player m, int mod, List<HeroAttrEffect> effects)
    {
        effects.Add(new HeroAttrEffect
        {
            PlayerId = m.Id,
            AddMove = new HeroAddMoveChangeS2C { PlayerId = m.Id, CurrAddMove = Math.Max(0, mod), CurrDecMove = Math.Max(0, -mod) }
        });
    }

    private async Task EnterAbyssAsync(Player monster)
    {
        if (!HasAbyssAt(monster.Hero.NodeId, 12922)) return;
        var effects = new List<HeroAttrEffect>();
        EnterAbyss(monster, effects);
        if (effects.Count > 0)
        {
            var zone = _landTraps[monster.Hero.NodeId].First(t => t.SummonId == 12922);
            await PushHeroAttrsLockedAsync(zone.OwnerId, CauseOrigin.Types.source.LandBuff, zone.BuffUid, effects);
        }
    }

    private async Task ConsumeAbyssSlowAsync(Player monster)
    {
        var effects = new List<HeroAttrEffect>();
        if (!RemoveBuffByIdLocked(monster, 1290201, effects)) return;
        if (Layers(monster, 1120301) == 0) SyncMonsterMove(monster, 0, effects);
        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 12902, effects);
    }

    private async Task FinishSlimeSlowAsync(Player monster)
    {
        if (Layers(monster, 1120301) == 0) return;
        var effects = new List<HeroAttrEffect>();
        RemoveBuffByIdLocked(monster, 1120301, effects);
        // 移动中刚踩到的深渊减速留给下一次行动。
        SyncMonsterMove(monster, _turnMoveBonus.GetValueOrDefault(monster.Id), effects);
        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 11203, effects);
    }

    private async Task ClearAbyssZonesAsync(long owner)
    {
        foreach (var (node, list) in _landTraps.ToArray())
        {
            var remove = list.Where(t => (t.SummonId is 12921 or 12922) && t.OwnerId == owner).ToList();
            if (remove.Count == 0) continue;
            foreach (var t in remove)
            {
                list.Remove(t);
                if (Room.LandBuffs.TryGetValue(node, out var arr)) arr.Buffs.Remove(t.BuffUid);
            }
            await BroadcastLandBuffNodeLockedAsync(node);
        }
    }

    private async Task ActivateTentaclesAsync(Player p, int center, int radius, List<HeroAttrEffect> effects, List<Player> killed)
    {
        foreach (int node in _landTraps.Keys.Where(id => HasAbyssAt(id, IsPveRoom ? 12912 : 12911) && _board.GetDistance(id, center) <= radius).ToArray())
        {
            var hit = IsPveRoom ? new List<HeroAttrEffect>() : effects;
            var trap = _landTraps[node].First(t => t.SummonId == (IsPveRoom ? 12912 : 12911));
            foreach (var m in SkillEnemies(p).Where(m => _board.GetDistance(node, m.Hero.NodeId) <= (IsPveRoom ? 2 : 1)).ToArray())
            {
                bool slowed = Layers(m, 1290201) > 0 || _turnMoveBonus.GetValueOrDefault(m.Id) < 0 || RoarPenalty(m) > 0;
                int bonus = GetNewRelicAllDamageBonusLocked(p, m, true);
                // Summon hits mark only slowed monsters. Direct hits are handled separately.
                ApplyHero307SkillDamageHitLocked(p, m, 1, bonus, hit, killed, isTentacle: true);
                if (IsPveRoom && slowed && m.Hero.Hp > 0)
                    ApplyErosion(p, m, hit);
            }
            if (IsPveRoom && hit.Count > 0)
                await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.LandBuff, trap.BuffUid, hit);
        }
    }

    private async Task CastAbyssAsync(Player p, int center, List<HeroAttrEffect> effects, List<Player> killed)
    {
        int radius = IsPveRoom ? 2 : 1;
        int zone = IsPveRoom ? 12922 : 12921;
        int tentacle = IsPveRoom ? 12912 : 12911;
        var nodes = _board.Nodes.Keys.Where(id => _board.GetDistance(center, id) <= radius).ToArray();
        var select = new SelectLandS2C { PlayerId = p.Id };
        select.NodeIds.Add(center);
        effects.Add(new HeroAttrEffect { PlayerId = p.Id, SelectLand = select });
        if (IsPveRoom)
        {
            await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Skill, 12902, effects);
            effects.Clear();
        }
        foreach (int node in nodes)
        {
            if (!_landTraps.TryGetValue(node, out var items) || !items.Any(t => t.SummonId == zone && t.OwnerId == p.Id))
                await PlaceLandTrapLockedAsync(node, zone, p.Id);
        }
        foreach (var m in SkillEnemies(p).Where(m => nodes.Contains(m.Hero.NodeId)))
            if (IsPveRoom) await EnterAbyssAsync(m); else EnterAbyss(m, effects);
        if (!HasAbyssAt(center, tentacle)) await PlaceLandTrapLockedAsync(center, tentacle, p.Id);
        await ActivateTentaclesAsync(p, center, radius, effects, killed);
    }

    private async Task FinishAbyssTurnAsync(Player p)
    {
        int center = p.Hero.NodeId;
        if (IsPveRoom && !HasAbyssAt(center, 12912)) await PlaceLandTrapLockedAsync(center, 12912, p.Id);
        var effects = new List<HeroAttrEffect>();
        var killed = new List<Player>();
        await ActivateTentaclesAsync(p, center, IsPveRoom ? 3 : 2, effects, killed);
        if (effects.Count != 0) await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Skill, IsPveRoom ? 12912 : 12911, effects);
        foreach (var m in killed) await OnMonsterKilledInPveLockedAsync(p, m);
    }
}
