using party.model;
using party.protocol;

namespace OfflineServer.Game;
public sealed partial class GameRoom
{
    private void ResolveAlleyFog18(Player p, List<HeroAttrEffect> fx)
    {
        if (Room.MapId != 82014 || p?.Hero?.Hp is not > 0 || IsMonsterActor(p) || IsFloating(p)) return;
        if (!Room.LandBuffs.TryGetValue(p.Hero.NodeId, out var cell) ||
            !cell.Buffs.Values.Any(t=>t.BuffId==240001)) return;
        if (HasModification(p)) HealWithOverflowLocked(p,2,fx);
        else DealEventDamageLocked(p,2,fx);
    }

    // The fixed corridor survives casts. Replace only the previous skill footprint.
    private async Task ReplaceScientistFog18(Player m)
    {
        var next=_board.Nodes.Keys.Where(n=>_board.GetDistance(m.Hero.NodeId,n)<=2).ToHashSet();
        foreach (var pair in Room.LandBuffs.ToArray())
        {
            int tile=pair.Key;
            if (tile is >=37 and <=41 || next.Contains(tile)) continue;
            var gone=pair.Value.Buffs.Values.Where(b=>b.BuffId==240001).ToArray();
            if (gone.Length==0) continue;
            foreach(var buff in gone) pair.Value.Buffs.Remove(buff.UniqueId);
            if (_landTraps.TryGetValue(tile,out var list)) list.RemoveAll(t=>t.SummonId==2400);
            await BroadcastLandBuffNodeLockedAsync(tile);
        }
        foreach (int tile in next)
            if (!Room.LandBuffs.TryGetValue(tile,out var cell) || !cell.Buffs.Values.Any(b=>b.BuffId==240001))
                await PlaceLandTrapLockedAsync(tile,2400,m.Id);
    }

    private async Task CrossForestBuilding18(Player p)
    {
        int slot=Array.IndexOf(GardenNodes,p.Hero.NodeId);
        if(slot<2 || p.Hero.Hp<=0 || !Room.Buildings.TryGetValue(slot,out int building)) return;
        var changes=new List<HeroAttrEffect>();
        bool triggered=false;
        switch(building)
        {
            case 30003:
                // 仅在持有 10711103 时移除并同步移速，避免无状态时发送冗余 AddMove
                if (HasStatus(p, 10711103)) ConsumeTag(p, changes);
                HealWithOverflowLocked(p, 2, changes);
                var healFx = changes.FirstOrDefault(e => e.Hp != null);
                if (healFx != null) healFx.Hp.DamageType = 9;
                triggered = changes.Count > 0;
                break;
            case 30006:
                // 官服实录 CD 为 0 时经过蒲公英依然推送 BuildingTrigger 演出
                ReduceHeroSkillCdLocked(p, 1, changes);
                triggered = true;
                break;
        }
        if(triggered || changes.Count>0)
        {
            // 对齐官服森秋幻境协议：附带 BuildingTrigger 播放植物触发动画，来源标记为 Building
            changes.Add(new HeroAttrEffect
            {
                PlayerId = p.Id,
                BuildingTrigger = new BuildingTriggerS2C { LandBuildingGuid = slot, PlayerId = p.Id }
            });
            await PushHeroAttrsLockedAsync(p.Id,CauseOrigin.Types.source.Building,building,changes);
        }
    }
}
