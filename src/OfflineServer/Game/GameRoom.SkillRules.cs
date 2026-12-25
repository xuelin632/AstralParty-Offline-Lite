using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{

    // Validate the entire human selection before acknowledging, consuming a card or starting cooldown.
    private bool ValidSkillSelection(Player p, UseEffectCardC2S req)
    {
        var h = p.Hero;
        int id = h.HeroId;
        var t = req.TargetIds.Count == 1 ? GetActor(req.TargetIds[0]) : null;
        bool alive = t?.Hero?.Hp > 0;
        bool person = alive && !IsMonsterActor(t);
        bool ally = person && t.Hero.TeamId == h.TeamId;
        bool enemy = IsSkillEnemy(p, t);
        int range = alive ? _board.GetDistance(h.NodeId, t.Hero.NodeId) : int.MaxValue;
        bool Node(int max) => req.TargetNodeIds.Count == 1 && _board.GetNode(req.TargetNodeIds[0]) != null
            && _board.GetDistance(h.NodeId, req.TargetNodeIds[0]) <= max;
        var cards = req.CardUniqueIds;
        if (id is 118 or 119 or 303)
        {
            if (cards.Distinct().Count() != cards.Count || cards.Any(uid => !h.Cards.Any(c => c.UniqueId == uid)))
                return false;
            if (id == 303 && cards.Count != 3) return false;
            if (id == 118 && (cards.Count is < 1 or > 3 || !person || t == p)) return false;
            if (id == 119 && cards.Count > 0 && (req.SkillId != 11903 || cards.Count != 1 ||
                !IsCombatCard(h.Cards.First(c => c.UniqueId == cards[0])))) return false;
        }
        if (id == 111 && IsPveRoom)
        {
            if (req.LandBuffUniqueIds.Count != 0)
            {
                if (req.LandBuffUniqueIds.Count != 1) return false;
                long uid = req.LandBuffUniqueIds[0];
                int node = _landTraps.Where(kv => kv.Value.Any(b =>
                    b.BuffUid == uid && b.SummonId == 11111 && b.OwnerId == p.Id)).Select(kv => kv.Key).FirstOrDefault(-1);
                if (node < 0 || req.TargetNodeIds.Any(x => x != node)) return false;
                req.TargetNodeIds.Clear();
                req.TargetNodeIds.Add(node);
            }
            return req.TargetNodeIds.Count == 1 && HasShadow(p, req.TargetNodeIds[0]);
        }
        return id switch
        {
            107 => IsPveRoom ? ally : enemy && range <= 8 && t.Hero.Cards.Count > 0,
            109 => enemy && range <= 7,
            112 => (IsPveRoom ? ally : enemy) && (req.SkillId == 11203 || range <= 10),
            114 => IsPveRoom ? enemy : person,
            115 => enemy && range <= (req.SkillId == 11503 ? 6 : 4),
            118 => IsPveRoom ? ally : enemy,
            120 => enemy && (IsPveRoom || range > 6 && !IsAlanaIronMaidenActiveLocked(t)),
            122 => req.SkillId == 12203 ? req.TargetNodeIds.Count == 0 || Node(3)
                : h.Cards.Count >= 2 && SkillEnemies(p).Any(x => !IsPveRoom || _board.GetDistance(h.NodeId, x.Hero.NodeId) <= 6),
            126 => IsPveRoom || SkillEnemies(p).Any(x => _board.GetDistance(h.NodeId, x.Hero.NodeId) <= 4),
            123 or 303 or 308 => !IsPveRoom || ally,
            124 => person && t != p,
            125 or 127 => enemy,
            128 => req.DicePoint >= 1 && req.DicePoint <= (IsPveRoom ? 7 : 5),
            129 => Node(4),
            130 => Node(IsPveRoom ? 10 : 5),
            304 => !IsPveRoom || ally && t != p,
            306 => Node(IsPveRoom ? 7 : 5) && SkillEnemies(p).Any(x =>
                _board.GetDistance(h.NodeId, x.Hero.NodeId) <= (IsPveRoom ? 3 : 2)),
            307 => IsHiroSkillTarget(p, t),
            _ => true
        };
    }

    private bool IsCombatCard(CardInfo c) => _configs.Card.InfoDict.TryGetValue(c.CardId, out var cfg)
        && cfg.CardType is CardType.Attack or CardType.Defend;

    private bool IsSkillEnemy(Player caster, Player target)
    {
        if (target?.Hero is not { Hp: > 0, NotSelect: false } || target.Id == caster.Id ||
            IsBranchAlly(target) || IsProtectedScientist(target)) return false;
        if (IsPveRoom) return IsMonsterActor(target);
        return (IsMonsterActor(target) || target.Hero.TeamId != caster.Hero.TeamId) &&
            _board.GetNode(target.Hero.NodeId)?.LandType != (int)LandType.Hospital;
    }

    private IEnumerable<Player> SkillEnemies(Player p) =>
        (IsPveRoom ? Room.Monsters.AsEnumerable() : Room.Players.Concat(Room.Monsters))
            .Where(x => IsSkillEnemy(p, x));

    private async Task OfferSkillBattleAsync(Player p, Player target)
    {
        _returnToPreMovePhaseAfterRemoteBattle = true;
        if (p.IsBot)
        {
            await StartFightLockedAsync(p, target);
            return;
        }
        await PromptEncounterLockedAsync(p, target, p.Id);
    }

    private long? _stockSelection;

    private async Task<bool> OfferRestockAsync(Player p)
    {
        if (!IsPveRoom || p.Hero.HeroId != 108 || !HasHeroBreak(p, 10801)) return false;
        while (p.Hero.Hp > 0 && Layers(p, 1081201) >= 25)
        {
            var fx = new List<HeroAttrEffect>();
            var counter = PutHeroStatus(p, 1081201, 10812, Layers(p, 1081201) - 25, 0, fx);
            await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.HeroBuff, counter.UniqueId, fx);
            var offers = PickRelicOffers(p, 3);
            if (offers.Count == 0) continue;
            if (p.IsBot)
            {
                await GrantAndApplyRelicLockedAsync(p, ChooseBotRelic(p, offers));
                continue;
            }
            _stockSelection = p.Id;
            if (await PushRelicSelectionPromptLockedAsync(p, prepared: offers)) return true;
            _stockSelection = null;
        }
        return false;
    }

    private void GrantSkillCard(Player p, int id, List<HeroAttrEffect> effects)
    {
        p.Hero.Cards.Add(CreateCardInfo(id));
        effects.Add(BuildCardChangeEffect(p.Id, p.Hero));
    }

    private async Task GrantDiceCardsAsync(Player p, IEnumerable<int> rolls)
    {
        if (p.Hero.HeroId == 105 && HasHeroBreak(p, 10501) && rolls.Any(n => n < 2) && _padmanNextAtkDiceSix.Add(p.Id))
        {
            var charge = new List<HeroAttrEffect>();
            PutHeroStatus(p, 1051201, 10512, 1, 0, charge);
            await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Skill, 10512, charge);
        }
        if (p.Hero.HeroId != 123) return;
        var effects = new List<HeroAttrEffect>();
        foreach (int n in rolls)
            if (n is 1 or 6) GrantSkillCard(p, n == 6 ? 20027 : IsPveRoom ? 20029 : 20028, effects);
        if (effects.Count > 0)
        {
            QueueHandLimitCheck(p);
            await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.Skill, IsPveRoom ? 12312 : 12311, effects);
        }
    }


    private readonly HashSet<long> _challengedThisTurn = new();
    private readonly Dictionary<long, long> _vulnerableCaster = new();

    private void ChangeFocus(Player p, int delta, List<HeroAttrEffect> effects)
    {
        int before = Layers(p, 1131201);
        int next = Math.Clamp(before + delta, 0, IsPveRoom && HasHeroBreak(p, 11301) ? 5 : 1);
        if (next == before) return;
        if (next == 0) RemoveBuffByIdLocked(p, 1131201, effects);
        else PutHeroStatus(p, 1131201, 11312, next, 0, effects);
        // The basic stat bonus is active while at least one stack remains.
        if (before == 0 || next == 0)
        {
            int amount = next > 0 ? 2 : -2;
            AdjustHeroStats(p, amount, amount, effects);
        }
    }

    private void ResolveFocusStrike(Player p, Player primary, int damage, List<HeroAttrEffect> effects, List<Player> killed)
    {
        if (damage > 0 && IsPveRoom && HasHeroBreak(p, 11301) && Layers(p, 1131201) == 5)
        {
            ChangeFocus(p, -2, effects);
            foreach (var m in SkillEnemies(p).Where(m => m.Id != primary.Id &&
                _board.GetDistance(p.Hero.NodeId, m.Hero.NodeId) <= 2).ToArray())
                ApplyHero307SkillDamageHitLocked(p, m, (int)Math.Round(damage * 0.88, MidpointRounding.AwayFromZero), 0, effects, killed);
        }
    }

    private int LimitWeaknessDie(Player p, int value) =>
        !IsPveRoom && p.Hero.Buffs.Values.Any(b => b.BuffId == 1250101) ? Math.Min(3, value) : value;

    private readonly HashSet<long> _abyssStopped = new();

    private bool ApplyAbyssEntry(Player p, bool walking, List<HeroAttrEffect> effects)
    {
        if (p.Hero.Hp <= 0 || !_landTraps.TryGetValue(p.Hero.NodeId, out var list)) return false;
        foreach (var zone in list.Where(t => t.SummonId == 12921))
        {
            var owner = GetPlayer(zone.OwnerId);
            if (owner?.Hero == null || owner.Hero.TeamId == p.Hero.TeamId) continue;
            if (Layers(p, 1290101) == 0)
            {
                PutHeroStatus(p, 1290101, 12921, 1, 0, effects, buff_source.Types.source.Summon);
                AppendAddMoveSyncEffectLocked(p, effects);
            }
            if (walking && _abyssStopped.Add(owner.Id)) return true;
        }
        return false;
    }

    private void VisitOpponents(Player p, List<HeroAttrEffect> effects)
    {
        foreach (var other in Room.Players.Where(o => o.Id != p.Id && o.Hero?.Hp > 0 && o.Hero.NodeId == p.Hero.NodeId))
        {
            HealWithOverflowLocked(p, 1, effects);
            HealWithOverflowLocked(other, 1, effects);
            if (other.Hero.Gold <= 0) continue;
            AddEdgeGold(other, -1, effects);
            AddEdgeGold(p, 1, effects);
        }
    }
}
