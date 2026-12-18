using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private async Task RefreshDangoAsync()
    {
        if (Room.MapId != 81005 || IsPveRoom || Room.Round < 1 ||
            !_configs.MapEvent.InfoDict.TryGetValue(31004, out var cfg) ||
            cfg.Triggerparams.Count < 2 || cfg.Params1.Count == 0 ||
            (Room.Round-1) % Math.Max(1, cfg.Triggerparams[1]) != 0) return;
        // Only replace festival pickups. Other traps on the same cell stay in place.
        foreach (var (node, list) in _landTraps.ToArray())
        {
            var previous = list.Where(t => t.SummonId is >= 2007 and <= 2011).ToArray();
            if (previous.Length == 0) continue;
            foreach (var pickup in previous)
            {
                list.Remove(pickup);
                if (Room.LandBuffs.TryGetValue(node, out var bag)) bag.Buffs.Remove(pickup.BuffUid);
            }
            await BroadcastLandBuffNodeLockedAsync(node);
        }
        var pool = new List<int>();
        foreach (var row in cfg.Params3.Split('|'))
        {
            var entry = row.Split('#');
            if (entry.Length == 2 && int.TryParse(entry[0],out int id) && id is >= 2007 and <= 2011 &&
                int.TryParse(entry[1],out int weight) && weight > 0)
                pool.AddRange(Enumerable.Repeat(id,weight));
        }
        if (pool.Count == 0) return;
        await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = 31004 });
        foreach (int tile in PickFreeMonsterSpawnNodes(cfg.Params1[0]))
            await PlaceLandTrapLockedAsync(tile, pool[Random.Shared.Next(pool.Count)], 0);
    }

    private async Task<bool> CollectDangoAsync(Player p, List<HeroAttrEffect> fx)
    {
        int node = p.Hero.NodeId;
        if (IsPveRoom || !_landTraps.TryGetValue(node,out var list)) return false;
        var item = list.FirstOrDefault(t => t.SummonId is >= 2007 and <= 2011);
        if (item.SummonId == 0) return false;
        list.Remove(item);
        if (Room.LandBuffs.TryGetValue(node,out var bag)) bag.Buffs.Remove(item.BuffUid);
        await BroadcastLandBuffNodeLockedAsync(node);
        switch (item.SummonId)
        {
            case 2007:
                var hospital = _board.Nodes.Values.FirstOrDefault(n => n.LandType == (int)LandType.Hospital);
                if (hospital == null) break;
                SyncSkillPlace(p,hospital.Id,-1,hospital.NeighborLandIds,fx);
                return true;
            case 2008:
                AddEdgeGold(p,5,fx);
                break;
            case 2009:
                HealWithOverflowLocked(p,3,fx);
                break;
            case 2010:
                int n = Layers(p,201002);
                if (n >= 3) break;
                PutHeroStatus(p,201002,2010,n+1,0,fx,buff_source.Types.source.Summon);
                AdjustHeroStats(p,1,0,fx);
                break;
            case 2011:
                PutHeroStatus(p,201102,2011,1,0,fx,buff_source.Types.source.Summon);
                AppendAddMoveSyncEffectLocked(p,fx);
                break;
        }
        return false;
    }

    private void ConsumeDangoAttack(Player p, List<HeroAttrEffect> fx)
    {
        int n = Layers(p,201002);
        if (n > 0 && RemoveBuffByIdLocked(p,201002,fx)) AdjustHeroStats(p,-n,0,fx);
    }

    private void ClearSpentCardEffects(Player p, List<HeroAttrEffect> fx)
    {
        ConsumeDangoAttack(p,fx);
        _nextBlockMove.Remove(p.Id);
        _destinyNextDmgMod.Remove(p.Id);
        _turnDoubleDice.Remove(p.Id);
        if (_madnessNextAttack.Remove(p.Id)) AdjustHeroStats(p,-5,0,fx);
        if (RemoveBuffByIdLocked(p,8000001,fx)) AdjustHeroStats(p,-2,0,fx);
        bool move = false;
        foreach (int id in new[] {201102,210102,8000101,6015102}) move |= RemoveBuffByIdLocked(p,id,fx);
        foreach (int id in new[] {4000301,4000401,3000201,2002001,8000501}) RemoveBuffByIdLocked(p,id,fx);
        if (move) AppendAddMoveSyncEffectLocked(p,fx);
    }
}
