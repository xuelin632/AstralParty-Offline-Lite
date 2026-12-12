using System;
using System.Collections.Generic;
using System.Linq;
using OfflineServer.Data;

namespace OfflineServer.Game;

/// <summary>
/// 基于真实 Unity 场景提取出的棋盘节点图（UnitLand 拓扑）。
/// </summary>
public sealed class BoardMap
{
    public string AssetName { get; }
    public Dictionary<int, MapNodeData> Nodes { get; } = new();
    public List<MapNodeData> BornNodes { get; } = new();
    public List<MapNodeData> PortalNodes { get; } = new();
    public List<MapNodeData> MonsterNodes { get; } = new();

    public BoardMap(MapTopologyData topo)
    {
        AssetName = topo.AssetName;
        // Cards change terrain in this room only. ConfigStore shares its templates across matches.
        foreach (var source in topo.Nodes)
        {
            var n = new MapNodeData
            {
                Id = source.Id, LandType = source.LandType, InitDirLandId = source.InitDirLandId,
                PlayerSerialNumber = source.PlayerSerialNumber, JumpNodeId = source.JumpNodeId,
                NeighborLandIds = new List<int>(source.NeighborLandIds)
            };
            Nodes[n.Id] = n;
            if (n.LandType == (int)LandType.Born) BornNodes.Add(n);
            if (n.LandType == (int)LandType.Portal) PortalNodes.Add(n);
            if (n.LandType == (int)LandType.Monster || n.LandType == (int)LandType.MonsterPursuit) MonsterNodes.Add(n);
        }
        BornNodes.Sort((a, b) => a.PlayerSerialNumber.CompareTo(b.PlayerSerialNumber));
        // 优先排纯 Monster 格在前
        MonsterNodes.Sort((a, b) =>
        {
            int pa = a.LandType == (int)LandType.Monster ? 0 : 1;
            int pb = b.LandType == (int)LandType.Monster ? 0 : 1;
            return pa != pb ? pa.CompareTo(pb) : a.Id.CompareTo(b.Id);
        });
    }

    public MapNodeData GetNode(int nodeId)
    {
        return Nodes.TryGetValue(nodeId, out var n) ? n : null;
    }

    /// <summary>
    /// 按槽位 (0..3) 获取出生点，若地图出生点不足则循环分配。
    /// </summary>
    public MapNodeData GetBornNodeForSlot(int slot)
    {
        var exact = BornNodes.FirstOrDefault(b => b.PlayerSerialNumber == slot);
        if (exact != null) return exact;
        if (BornNodes.Count > 0) return BornNodes[slot % BornNodes.Count];
        return Nodes.Values.First();
    }

    /// <summary>
    /// 获取某个出生点的初始前向格子列表与背向（禁止回头）格子 ID。
    /// </summary>
    public (List<int> FrontIds, int BackId) GetInitialDirection(MapNodeData born)
    {
        if (born == null || born.NeighborLandIds.Count == 0)
            return (new List<int>(), -1);

        int front = born.InitDirLandId;
        if (!born.NeighborLandIds.Contains(front))
        {
            front = born.NeighborLandIds[0];
        }
        int back = born.NeighborLandIds.FirstOrDefault(x => x != front);
        if (born.NeighborLandIds.Count == 1) back = -1;
        return (new List<int> { front }, back);
    }

    /// <summary>
    /// 计算玩家当前站在 currentNodeId、从 backNodeId 走来时，所有可选的前进下一格列表。
    /// 逻辑与客户端 UnitLand.CanSelectedLandId 完全一致。
    /// </summary>
    public List<int> GetForwardCandidates(int currentNodeId, int backNodeId)
    {
        var node = GetNode(currentNodeId);
        if (node == null) return new List<int>();
        var list = node.NeighborLandIds.Where(id => id != backNodeId && Nodes.ContainsKey(id)).ToList();
        if (list.Count == 0)
        {
            // 死胡同允许原路掉头
            list = node.NeighborLandIds.Where(id => Nodes.ContainsKey(id)).ToList();
        }
        return list;
    }

    public bool IsNeedStopLand(int nodeId, int ownBornNodeId)
    {
        var node = GetNode(nodeId);
        if (node == null) return false;
        var lt = (LandType)node.LandType;
        if (lt == LandType.Born)
        {
            // 经过出生点停下可升星/结算
            return nodeId == ownBornNodeId;
        }
        return lt == LandType.FillingStation || lt == LandType.Shop || lt == LandType.Pveshop || lt == LandType.Gift || lt == LandType.Relic;
    }

    public int GetOtherPortal(int currentPortalId)
    {
        var cur = GetNode(currentPortalId);
        if (cur != null && cur.JumpNodeId > 0 && Nodes.ContainsKey(cur.JumpNodeId))
        {
            return cur.JumpNodeId;
        }
        var others = PortalNodes.Where(p => p.Id != currentPortalId).ToList();
        if (others.Count == 0) return currentPortalId;
        return others[Random.Shared.Next(others.Count)].Id;
    }

    /// <summary>
    /// 使用 BFS 计算棋盘两格子间的最短步数距离（不可达返回 999）。
    /// </summary>
    public int GetDistance(int fromId, int toId)
    {
        if (fromId == toId) return 0;
        if (!Nodes.ContainsKey(fromId) || !Nodes.ContainsKey(toId)) return 999;

        var visited = new HashSet<int> { fromId };
        var queue = new Queue<(int Id, int Dist)>();
        queue.Enqueue((fromId, 0));

        while (queue.Count > 0)
        {
            var (cur, d) = queue.Dequeue();
            if (!Nodes.TryGetValue(cur, out var node)) continue;
            foreach (int nb in node.NeighborLandIds)
            {
                if (nb == toId) return d + 1;
                if (Nodes.ContainsKey(nb) && visited.Add(nb))
                {
                    queue.Enqueue((nb, d + 1));
                }
            }
        }
        return 999;
    }

    /// <summary>
    /// 从当前格子的合法前向候选中选择离目标格最近的一步（用于怪物追击寻路）。
    /// </summary>
    public int PickStepToward(int currentNodeId, int backNodeId, int targetNodeId)
    {
        var cands = GetForwardCandidates(currentNodeId, backNodeId);
        if (cands.Count == 0) return currentNodeId;
        return cands.OrderBy(c => GetDistance(c, targetNodeId)).First();
    }
}
