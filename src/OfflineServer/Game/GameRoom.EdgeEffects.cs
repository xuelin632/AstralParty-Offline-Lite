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

    private void ExpireEdgeStatuses(List<HeroAttrEffect> effects)
    {
        foreach (var p in Room.Players)
        {
            RemoveBuffByIdLocked(p, 1201202, effects);
            RemoveBuffByIdLocked(p, 1201302, effects);
        }
        foreach (var m in Room.Monsters)
            RemoveBuffByIdLocked(m, 1291202, effects);
    }

    private CardInfo DealCombatCard(Player p, List<HeroAttrEffect> effects)
    {
        var pool = _configs.GetPublicBattleCards(Room.MapId, Room.MapType, null);
        if (pool.Count == 0) return null;
        var c = CreateCardInfo(pool[Random.Shared.Next(pool.Count)].Id);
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
                GiveRoundStats(p, 1, 1, effects);
                DealCombatCard(p, effects);
            }
            return;
        }
        if (p.Hero.HeroId != 120 || p.Hero.Hp <= 0 ||
            Room.Monsters.Any(m => m.Hero?.Hp > 0 && _board.GetDistance(p.Hero.NodeId, m.Hero.NodeId) <= 2)) return;
        int id = HasHeroBreak(p, 12001) ? 1201302 : 1201202;
        if (Layers(p, id) > 0) return;
        PutHeroStatus(p, id, id / 100, 1, 1, effects);
        GiveRoundStats(p, 2, 2, effects);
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
        foreach (var monster in Room.Monsters.Where(m => m.Hero?.Hp > 0 &&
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

    private async Task PassFriendsAsync(Player p)
    {
        var effects = new List<HeroAttrEffect>();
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
                    RemoveBuffByIdLocked(p, 3051201, effects);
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
            int boosts = (complete ? 1 : 0) + (ally.Hero.HeroId == 306 ? 1 : 0);
            if (boosts > 0)
            {
                PutHeroStatus(ally, 3051302, ally.Hero.HeroId == 306 ? 30513 : 30512,
                    Layers(ally, 3051302) + boosts, 0, effects);
                AppendAddMoveSyncEffectLocked(ally, effects);
            }
            if (ally.Hero.HeroId == 306)
                SetSherryReasoningStacksLocked(ally, Layers(ally, 3061201) + 1, effects);
        }
        if (effects.Count != 0) await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Skill, 30512, effects);
    }

    // Map 82017 uses independent building slots. The final two slots are in reverse node order.
    private static readonly int[] GardenNodes = { 0, 0, 3, 4, 5, 14, 15, 16, 22, 23, 24, 30, 31, 32, 41, 42, 49, 48 };

    private bool ValidateSpecialCardTarget(Player p, UseEffectCardC2S req)
    {
        if (!IsPveRoom) return true;
        if (req.CardId is 21017 or 21018 or 21019)
        {
            var monster = GetActor(req.TargetIds.FirstOrDefault());
            if (req.TargetIds.Count != 1 || monster?.Hero?.Hp is not > 0 || !IsMonsterActor(monster)) return false;
            return SpiritCard(req) switch
            {
                21018 => monster.Hero.HeroId != 1001,
                21019 => _board.GetDistance(p.Hero.NodeId, monster.Hero.NodeId) <=
                    _configs.Card.InfoDict[21019].Params.Last() + p.Hero.CardDistance,
                _ => false
            };
        }
        if (req.CardId == 21015)
        {
            long id = req.TargetIds.FirstOrDefault();
            var t = id == 0 ? p : GetPlayer(id);
            return t?.Hero?.Hp > 0 && HasModification(t);
        }
        if (req.CardId is < 21026 or > 21031) return true;
        int slot = req.TargetBuildingGuids.FirstOrDefault();
        int node = req.TargetNodeIds.FirstOrDefault();
        if (slot != 0 && Room.MapId == 82017)
        {
            if (slot < 2 || slot >= GardenNodes.Length) return false;
            int mapped = GardenNodes[slot];
            if (node != 0 && mapped != node) return false;
            if (node == 0) req.TargetNodeIds.Add(mapped);
            node = mapped;
        }
        return node > 0 && _board.GetNode(node) != null;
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
        if (!IsPveRoom || owner?.Hero?.HeroId != 129 || target?.Hero?.Hp is not > 0 || !IsMonsterActor(target)) return;
        PutHeroStatus(target, 1291202, 12912, Layers(target, 1291202) + 1, 1, effects);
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
        if (monster.Hero.Hp <= 0 || !HasAbyssAt(monster.Hero.NodeId, 12922) || Layers(monster, 1290201) > 0) return;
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
            await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 12902, effects);
    }

    private async Task ConsumeAbyssSlowAsync(Player monster)
    {
        if (Layers(monster, 1290201) == 0) return;
        var effects = new List<HeroAttrEffect>();
        RemoveBuffByIdLocked(monster, 1290201, effects);
        SyncMonsterMove(monster, 0, effects);
        await PushHeroAttrsLockedAsync(monster.Id, CauseOrigin.Types.source.Skill, 12902, effects);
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

    private void ActivateTentacles(Player p, int center, int radius, List<HeroAttrEffect> effects, List<Player> killed)
    {
        foreach (int node in _landTraps.Keys.Where(id => HasAbyssAt(id, IsPveRoom ? 12912 : 12911) && _board.GetDistance(id, center) <= radius).ToArray())
        {
            foreach (var m in SkillEnemies(p).Where(m => _board.GetDistance(node, m.Hero.NodeId) <= (IsPveRoom ? 2 : 1)).ToArray())
            {
                bool slowed = _turnMoveBonus.GetValueOrDefault(m.Id) < 0 || RoarPenalty(m) > 0;
                int bonus = GetNewRelicAllDamageBonusLocked(p, m, true);
                // Summon hits mark only slowed monsters. Direct hits are handled separately.
                ApplyHero307SkillDamageHitLocked(p, m, 1, bonus, effects, killed, isTentacle: true);
                if (IsPveRoom && slowed && m.Hero.Hp > 0)
                    PutHeroStatus(m, 1291202, 12912, Layers(m, 1291202) + 1, 1, effects, buff_source.Types.source.Summon);
            }
        }
    }

    private async Task CastAbyssAsync(Player p, int center, List<HeroAttrEffect> effects, List<Player> killed)
    {
        int radius = IsPveRoom ? 2 : 1;
        int zone = IsPveRoom ? 12922 : 12921;
        int tentacle = IsPveRoom ? 12912 : 12911;
        var nodes = _board.Nodes.Keys.Where(id => _board.GetDistance(center, id) <= radius).ToArray();
        var select = new SelectLandS2C { PlayerId = p.Id };
        select.NodeIds.AddRange(nodes);
        effects.Add(new HeroAttrEffect { PlayerId = p.Id, SelectLand = select });
        foreach (int node in nodes)
        {
            if (!_landTraps.TryGetValue(node, out var items) || !items.Any(t => t.SummonId == zone && t.OwnerId == p.Id))
                await PlaceLandTrapLockedAsync(node, zone, p.Id);
        }
        foreach (var m in SkillEnemies(p).Where(m => nodes.Contains(m.Hero.NodeId)))
            EnterAbyss(m, effects);
        if (!HasAbyssAt(center, tentacle)) await PlaceLandTrapLockedAsync(center, tentacle, p.Id);
        ActivateTentacles(p, center, radius, effects, killed);
    }

    private async Task FinishAbyssTurnAsync(Player p)
    {
        int center = p.Hero.NodeId;
        if (IsPveRoom && !HasAbyssAt(center, 12912)) await PlaceLandTrapLockedAsync(center, 12912, p.Id);
        var effects = new List<HeroAttrEffect>();
        var killed = new List<Player>();
        ActivateTentacles(p, center, IsPveRoom ? 3 : 2, effects, killed);
        if (effects.Count != 0) await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Skill, IsPveRoom ? 12912 : 12911, effects);
        foreach (var m in killed) await OnMonsterKilledInPveLockedAsync(p, m);
    }
}
