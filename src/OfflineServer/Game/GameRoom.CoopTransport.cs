using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // 支援到达时沿用队友的显示朝向。下一次掷骰才给本人开放所有出口。
    private readonly HashSet<long> _supportFreeRoll = new();

    private bool ConsumeFreeRoll(Player player)
    {
        bool skill = _lukaForceDir.Remove(player.Id);
        if (!_supportFreeRoll.Remove(player.Id)) return skill;

        var h = player.Hero;
        h.BackNodeId = -1;
        h.FrontNodeIds.Clear();
        h.FrontNodeIds.AddRange(_board.GetForwardCandidates(h.NodeId, -1));
        return true;
    }

    private int TransportRange(Player p, int cardId) =>
        _configs.Card.InfoDict[cardId].Params[0] + p.Hero.CardDistance;

    private bool ValidCoopTransport(Player player, UseEffectCardC2S req)
    {
        if (player?.Hero?.Hp is not > 0) return false;
        if (req.CardId == 21020)
        {
            // 沿用原引擎未指定落点时原地使用的约定。0 是合法地块。
            if (req.TargetNodeIds.Count > 1) return false;
            int dest = req.TargetNodeIds.Count == 0 ? player.Hero.NodeId : req.TargetNodeIds[0];
            int range = TransportRange(player, req.CardId);
            return _board.GetNode(dest) != null && _board.GetDistance(player.Hero.NodeId, dest) <= range;
        }

        if (req.TargetIds.Count != 1) return false;
        var target = GetActor(req.TargetIds[0]);
        if (target?.Hero?.Hp is not > 0 || target.Id == player.Id || _board.GetNode(target.Hero.NodeId) == null)
            return false;
        if (req.CardId == 21008)
            return !IsMonsterActor(target) && target.Hero.TeamId == player.Hero.TeamId;
        return req.CardId == 21034 && IsMonsterActor(target) && !target.Hero.NotSelect && !SkipBranchEncounter(target)
            && _board.GetDistance(player.Hero.NodeId, target.Hero.NodeId) <= TransportRange(player, req.CardId);
    }

    // 传送没有真实来路，消息 BackNodeId 为 -1。双出口跟随目标时，服务端
    // 单独保存受限的反向边，供自动直行、手动选向和 Bot 共用。
    private void PlaceCoopActor(Player player, int dest, List<int> shown, List<HeroAttrEffect> effects)
    {
        var exits = _board.GetNode(dest).NeighborLandIds;
        int blocked = exits.Count == 2 && shown.Count == 1 ? exits.First(n => n != shown[0]) : -1;
        if (effects != null)
        {
            SyncSkillPlace(player, dest, blocked, shown, effects);
            effects[^1].Place.Place.BackNodeId = -1;
            return;
        }

        // 突击门单独发送 MonsterPursuitS2C，避免重复发送位置变更。
        var h = player.Hero;
        h.NodeId = dest;
        h.BackNodeId = blocked;
        h.FrontNodeIds.Clear();
        h.FrontNodeIds.AddRange(shown);
    }

    private List<int> FollowCoopActor(Player player, Player target, List<HeroAttrEffect> effects, bool support)
    {
        var h = target.Hero;
        var exits = _board.GetNode(h.NodeId).NeighborLandIds;
        // 刚生成的怪物可能只有一个有效前方，没有上一格。
        var shown = h.FrontNodeIds.Where(n => n != h.BackNodeId && exits.Contains(n)).Distinct().ToList();
        if (shown.Count == 0) shown = _board.GetForwardCandidates(h.NodeId, h.BackNodeId);
        if (!support && exits.Count >= 3) shown = exits.ToList();
        PlaceCoopActor(player, h.NodeId, shown, effects);
        if (support) _supportFreeRoll.Add(player.Id);
        return shown;
    }
}
