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
    private static bool ChecksPvpCardRange(int id) => id is 20001 or 20012 or 20013 or 20019 or 20025 or 20028 or 20030;
    private static bool IsTrapRangeCard(int id) => id is 20004 or 20010 or 20018 or 20033;
    private int EffectCardRange(Player actor, int card) => _configs.Card.InfoDict.TryGetValue(card, out var row) && row.Params.Count > 0 ? Math.Max(0, row.Params[0] + actor.Hero.CardDistance) : -1;
    private bool InCardRange(Player p, int card, Player t)
    {
        if (p?.Hero?.Hp is not > 0 || t?.Hero?.Hp is not > 0 || _board.GetNode(p.Hero.NodeId) == null || _board.GetNode(t.Hero.NodeId) == null || _board.GetDistance(p.Hero.NodeId, t.Hero.NodeId) > EffectCardRange(p, card))
            return false;
        if (card is 20008 or 21033)
            return !IsMonsterActor(t) && t.Hero.TeamId == p.Hero.TeamId;
        return IsMonsterActor(t) && !IsBranchAlly(t) && !IsProtectedScientist(t) && t.Hero.HeroId != 1050;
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
        if (p?.Hero?.Hp is not > 0 || req.TargetNodeIds.Count != 0 || req.TargetBuildingGuids.Count != 0 || req.TargetIds.Count != 1)
            return false;
        var target = GetActor(req.TargetIds[0]);
        if (target?.Hero?.Hp is not > 0 || target.Id == p.Id || target.Hero.TeamId == p.Hero.TeamId)
            return false;
        return _board.GetNode(p.Hero.NodeId) != null && _board.GetNode(target.Hero.NodeId) != null &&
               _board.GetDistance(p.Hero.NodeId, target.Hero.NodeId) <= EffectCardRange(p, req.CardId);
    }

    private bool ValidTrapCardTarget(Player p, UseEffectCardC2S req)
    {
        if (p?.Hero?.Hp is not > 0 || req.TargetNodeIds.Count > 1 || req.TargetBuildingGuids.Count != 0)
            return false;
        int dest = req.TargetNodeIds.Count == 0 ? p.Hero.NodeId : req.TargetNodeIds[0];
        return _board.GetNode(p.Hero.NodeId) != null && _board.GetNode(dest) != null &&
               _board.GetDistance(p.Hero.NodeId, dest) <= EffectCardRange(p, req.CardId);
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
