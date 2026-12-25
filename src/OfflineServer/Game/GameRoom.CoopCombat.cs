using party.model;
using party.protocol;

namespace OfflineServer.Game;
public sealed partial class GameRoom
{
    // 10601 的视同半血和真实半血可同时成立，不改变血量或满血条件。
    private bool CountsAsHalfHealth(Player p, int? after = null)
    {
        if (p?.Hero is not { MaxHp: > 0 } h)
            return false;
        int hp = after ?? h.Hp;
        return hp > 0 && (hp * 2 <= h.MaxHp || IsPveRoom && h.HeroId == 106 && HasHeroBreak(p, 10601) && (_paparaLifestealThisRound.Contains(p.Id) || h.Buffs.Values.Any(b => b.BuffId == 1060102)));
    }

    // 这些牌的 Params[0] 是指向目标的基础距离。群伤半径、治疗量不受射程影响。
    private static bool ChecksCardRange(int id) => id is 20001 or 20008 or 20012 or 20013 or 20019 or 20025 or 20028 or 20029 or 20030 or 20031 or 21001 or 21007 or 21009 or 21012 or 21013 or 21033;
    private static bool ChecksPvpCardRange(int id) => id is 20001 or 20008 or 20012 or 20013 or 20019 or 20025 or 20028 or 20030;
    private static bool IsTrapRangeCard(int id) => id is 20004 or 20010 or 20018 or 20033;
    private int EffectCardRange(Player actor, int card) => _configs.Card.InfoDict.TryGetValue(card, out var row) && row.Params.Count > 0 ? Math.Max(0, row.Params[0] + actor.Hero.CardDistance) : -1;
    private bool InCardRange(Player p, int card, Player t)
    {
        if (p?.Hero?.Hp is not > 0 || t?.Hero?.Hp is not > 0 || _board.GetNode(p.Hero.NodeId) == null || _board.GetNode(t.Hero.NodeId) == null || _board.GetDistance(p.Hero.NodeId, t.Hero.NodeId) > EffectCardRange(p, card))
            return false;
        if (card is 20008 or 21033)
            return !IsMonsterActor(t) && t.Hero.TeamId == p.Hero.TeamId;
        return IsMonsterActor(t) && !t.Hero.NotSelect && !IsBranchAlly(t) && !IsProtectedScientist(t) && t.Hero.HeroId != 1050;
    }

    private bool InPvpCardRange(Player p, int card, Player t)
    {
        if (p?.Hero?.Hp is not > 0 || t?.Hero is not { Hp: > 0, NotSelect: false })
            return false;
        // 20008 狂暴：官方 Card.json IsContainSelf=true, IsFriendly=true, IsHostile=true, IsContainHospitalPlayer=true
        if (card != 20008 && (t.Id == p.Id || t.Hero.TeamId == p.Hero.TeamId))
            return false;
        var src = _board.GetNode(p.Hero.NodeId);
        var dst = _board.GetNode(t.Hero.NodeId);
        if (src == null || dst == null) return false;
        if (_configs.Card != null && _configs.Card.InfoDict.TryGetValue(card, out var cfg) &&
            !cfg.IsContainHospitalPlayer && dst.LandType == (int)LandType.Hospital)
            return false;
        return _board.GetDistance(p.Hero.NodeId, t.Hero.NodeId) <= EffectCardRange(p, card);
    }

    private bool ValidRangedCardTarget(Player p, UseEffectCardC2S req)
    {
        if (req.TargetNodeIds.Count != 0 || req.TargetBuildingGuids.Count != 0)
            return false;
        if (req.TargetIds.Count == 0 && req.CardId is 20008 or 21033)
            return InCardRange(p, req.CardId, p);
        return req.TargetIds.Count == 1 && InCardRange(p, req.CardId, GetActor(req.TargetIds[0]));
    }

    private bool ValidPvpRangedCardTarget(Player p, UseEffectCardC2S req)
    {
        if (req.TargetNodeIds.Count != 0 || req.TargetBuildingGuids.Count != 0)
            return false;
        if (req.TargetIds.Count == 0 && req.CardId == 20008)
            return InPvpCardRange(p, req.CardId, p);
        return req.TargetIds.Count == 1 && InPvpCardRange(p, req.CardId, GetActor(req.TargetIds[0]));
    }

    private bool ValidatePvpSpecialCardTargetLocked(Player p, UseEffectCardC2S req)
    {
        if (p?.Hero?.Hp is not > 0 || req == null) return false;
        if (req.CardId == 20007) // 灵魂链接：双目标均存活、可选且非同一人
        {
            if (req.TargetNodeIds.Count != 0 || req.TargetBuildingGuids.Count != 0 || req.TargetIds.Count != 2)
                return false;
            if (req.TargetIds[0] == req.TargetIds[1]) return false;
            var a = GetActor(req.TargetIds[0]);
            var b = GetActor(req.TargetIds[1]);
            return a?.Hero is { Hp: > 0, NotSelect: false } && b?.Hero is { Hp: > 0, NotSelect: false };
        }
        if (req.CardId == 20022) // 抢夺：单一存活可选敌方角色
        {
            if (req.TargetNodeIds.Count != 0 || req.TargetBuildingGuids.Count != 0 || req.TargetIds.Count != 1)
                return false;
            var t = GetActor(req.TargetIds[0]);
            return t?.Hero is { Hp: > 0, NotSelect: false } && t.Id != p.Id && t.Hero.TeamId != p.Hero.TeamId;
        }
        return true;
    }

    private bool ValidTrapCardTarget(Player p, UseEffectCardC2S req)
    {
        if (p?.Hero?.Hp is not > 0 || req.TargetNodeIds.Count > 1 || req.TargetBuildingGuids.Count != 0)
            return false;
        int dest = req.TargetNodeIds.Count == 0 ? p.Hero.NodeId : req.TargetNodeIds[0];
        var srcNode = _board.GetNode(p.Hero.NodeId);
        var destNode = _board.GetNode(dest);
        if (srcNode == null || destNode == null || destNode.LandType == (int)LandType.Hospital)
            return false;
        return _board.GetDistance(p.Hero.NodeId, dest) <= EffectCardRange(p, req.CardId);
    }

    // 统一判定当前手牌是否具备合法目标与有效射程，避免客户端对无法打出的效果牌显示金边。
    private bool HasPlayableTargetForCard(Player caster, int cardId)
    {
        if (caster?.Hero is not { Hp: > 0 } hero || _board == null || _configs.Card == null)
            return false;
        if (IsHeldOnlyCard(cardId)) return false;

        if (cardId == Lib82016CardCrimeSuspect)
        {
            return IsPveRoom && IsLibrary82016Room &&
                   Room.Players.Any(a => CanReceiveCrimeSuspect(hero, a));
        }
        if (cardId == 21021)
        {
            return IsPveRoom && !Room.SkipStory && Room.MapId == 82015 && LivingMonsters(1050).Any();
        }
        if (cardId == 21010)
        {
            return IsPveRoom && Room.MapId is 82012 or 83001 or 83002 &&
                   Room.Players.Any(a => a.Id != caster.Id && a.Hero is { Hp: > 0 } && a.Hero.TeamId == hero.TeamId);
        }

        if (!_configs.Card.InfoDict.TryGetValue(cardId, out var cfg)) return false;
        if (cfg.CardType != CardType.Effect && !(IsPveRoom && cfg.CardType == CardType.Build))
            return false;

        if (IsTrapRangeCard(cardId))
        {
            return _board.GetNode(hero.NodeId) != null && EffectCardRange(caster, cardId) >= 0;
        }

        if (!IsPveRoom)
        {
            if (ChecksPvpCardRange(cardId))
                return Room.Players.Any(t => InPvpCardRange(caster, cardId, t));
            if (cardId == 20007)
                return Room.Players.Count(t => t.Hero is { Hp: > 0, NotSelect: false }) >= 2;
            if (cardId == 20021)
                return FindNextAlivePlayer(caster.Id) != null;
            if (cardId == 20022)
                return Room.Players.Any(t => t.Id != caster.Id && t.Hero is { Hp: > 0, NotSelect: false } && t.Hero.TeamId != hero.TeamId);
            if (cardId == 21008)
                return Room.Players.Any(t => t.Id != caster.Id && t.Hero is { Hp: > 0, NotSelect: false });
            if (cardId == 21002)
                return Room.Players.Any(t => t.Id != caster.Id && t.Hero is { Hp: > 0, NotSelect: false } && t.Hero.TeamId == hero.TeamId);
            return true;
        }

        if (ChecksCardRange(cardId))
        {
            if (cardId is 20008 or 21033)
                return Room.Players.Any(t => InCardRange(caster, cardId, t));
            return Room.Monsters.Any(m => InCardRange(caster, cardId, m));
        }
        if (cardId == 21034)
        {
            int range = TransportRange(caster, 21034);
            return _board.GetNode(hero.NodeId) != null && Room.Monsters.Any(m =>
                m.Hero is { Hp: > 0, NotSelect: false } &&
                _board.GetNode(m.Hero.NodeId) != null &&
                !SkipBranchEncounter(m) &&
                _board.GetDistance(hero.NodeId, m.Hero.NodeId) <= range);
        }
        if (cardId == 21008)
        {
            return Room.Players.Any(t =>
                t.Id != caster.Id && t.Hero is { Hp: > 0, NotSelect: false } &&
                _board.GetNode(t.Hero.NodeId) != null && t.Hero.TeamId == hero.TeamId);
        }
        if (cardId == 21020)
        {
            return _board.GetNode(hero.NodeId) != null && TransportRange(caster, 21020) >= 0;
        }
        if (cardId == 21002)
        {
            return Room.Players.Any(t =>
                t.Id != caster.Id && t.Hero is { Hp: > 0, NotSelect: false } && t.Hero.TeamId == hero.TeamId);
        }
        if (cardId == 21015)
        {
            return Room.Players.Any(a => a.Hero?.Hp > 0 && HasModification(a));
        }
        if (cardId is 21017 or 21018 or 21019)
        {
            bool ValidSpiritMonster(Player m) =>
                m.Hero is { Hp: > 0, NotSelect: false } && !SkipBranchEncounter(m) && !IsProtectedScientist(m) && m.Hero.HeroId != 1050;
            bool canBlue = Room.Monsters.Any(m => ValidSpiritMonster(m) && m.Hero.HeroId != 1001);
            bool canRed = _board.GetNode(hero.NodeId) != null &&
                          _configs.Card.InfoDict.TryGetValue(21019, out var redCfg) &&
                          redCfg.Params.Count > 0 &&
                          Room.Monsters.Any(m =>
                              ValidSpiritMonster(m) &&
                              _board.GetNode(m.Hero.NodeId) != null &&
                              _board.GetDistance(hero.NodeId, m.Hero.NodeId) <= redCfg.Params.Last() + hero.CardDistance);
            return cardId switch
            {
                21018 => canBlue,
                21019 => canRed,
                _ => canBlue || canRed
            };
        }
        if (cardId is >= 21026 and <= 21031)
        {
            return Room.MapId != 82017 || GardenNodes.Skip(2).Any(FreeForestPlot);
        }

        return true;
    }

    // 结算内部仍按血条实际损失记伤、吸血和被动。仅输出时保留含溢出部分的数值。
    private void AppendReportedEffects(UpdateHeroAttrS2C msg, List<HeroAttrEffect> effects)
    {
        if (!IsPveRoom)
        {
            msg.EffectDatas.AddRange(effects);
            return;
        }

        foreach (var item in effects)
        {
            var outgoing = item;
            if (item?.Hp is { CurrHp: 0, OriHp: > 0, RealChangeHp: < 0 } hp && hp.ChangeHp < -hp.OriHp)
            {
                outgoing = item.Clone();
                outgoing.Hp.RealChangeHp = hp.ChangeHp;
            }

            msg.EffectDatas.Add(outgoing);
        }
    }
}
