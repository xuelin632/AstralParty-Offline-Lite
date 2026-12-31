using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // 龙宫游乐园 (82013) 大螃蟹冲锋 (MapEvent 31006) 两条固定海岸路径
    private static readonly int[] DragonPalaceCrabPathA = { 32, 33, 34, 35, 36, 38, 39, 40, 41, 42 };
    private static readonly int[] DragonPalaceCrabPathB = { 52, 51, 53, 54, 55, 19, 20, 21, 22, 23 };

    private int[] _crabActivePath;
    private int _crabPathIndex;
    private bool _crabInitialized;

    private void ResetCrabEventState()
    {
        _crabActivePath = null;
        _crabPathIndex = 0;
        _crabInitialized = false;
    }

    /// <summary>
    /// 龙宫游乐园 (82013) 首轮开始前（R0 -> R1 RoundStart 之前）首次预告大螃蟹冲锋路径。
    /// 对应官服实录：MapEventS2C(31006) -> MapEventCrabS2C(PathA) -> RoundStartS2C(1)。
    /// </summary>
    private async Task AnnounceInitialDragonPalaceCrabLockedAsync()
    {
        if (!IsPveRoom || Room == null || Room.MapId != 82013 || Room.Round != 1 || Room.CampId != 0 || _crabInitialized)
            return;
        _crabInitialized = true;
        await AnnounceNextDragonPalaceCrabLockedAsync();
    }

    /// <summary>
    /// 龙宫游乐园 (82013) 轮末大螃蟹节拍（仅在阵营投票完成前 CampId == 0 生效）：
    /// - 若已有待结算预告路径（R1/R3/... 轮末）：冲锋造成 2 点伤害并推送 UpdateHeroAttrS2C(MapEvent:31006)（无人受伤也发空包驱动客户端播动画并清红线）；
    /// - 否则（R2/R4/... 轮末）：交替预告下一条海岸路径（MapEventS2C(31006) + MapEventCrabS2C）。
    /// </summary>
    private async Task TickDragonPalaceCrabLockedAsync()
    {
        if (!IsPveRoom || Room == null || Room.MapId != 82013 || Room.CampId != 0 || Room.State != Room.Types.State.Running)
            return;

        if (_crabActivePath != null)
        {
            var hitNodes = _crabActivePath.ToHashSet();
            _crabActivePath = null;
            var effects = new List<HeroAttrEffect>();
            foreach (var p in Room.Players.Where(x => x.Hero?.Hp > 0 && hitNodes.Contains(x.Hero.NodeId)))
            {
                int dmg = ApplyDirectDamageModsLocked(p, 2, effects);
                if (dmg <= 0) continue;
                int ori = p.Hero.Hp;
                p.Hero.Hp = Math.Max(0, ori - dmg);
                int realDmg = ori - p.Hero.Hp;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = p.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = p.Id,
                        ChangeHp = -realDmg,
                        OriHp = ori,
                        CurrHp = p.Hero.Hp,
                        RealChangeHp = -realDmg,
                        RealHp = p.Hero.Hp,
                        MaxHp = p.Hero.MaxHp,
                        DamageType = 0,
                        Killer = 0
                    }
                });
                if (p.Hero.Hp == 0) HandleHeroKilledLocked(null, p, effects);
                else if (realDmg > 0) TryTriggerDamagedPassiveLocked(p, effects);
            }

            // 即使路径上无玩家受伤，仍必须下发 Cause=MapEvent:31006 触发客户端 ActiveCrab 动画并销毁红线
            await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.MapEvent, 31006, effects);
            Console.WriteLine($"[MapEvent/31006] 龙宫大螃蟹冲锋结算完成 (命中效果数={effects.Count})");
            return;
        }

        await AnnounceNextDragonPalaceCrabLockedAsync();
    }

    private async Task AnnounceNextDragonPalaceCrabLockedAsync()
    {
        var path = (_crabPathIndex % 2 == 0) ? DragonPalaceCrabPathA : DragonPalaceCrabPathB;
        _crabPathIndex++;
        _crabActivePath = path;

        await _sink.SendPushAsync(CmdIds.MapEventS2C, new MapEventS2C { EventId = 31006 });
        var crabMsg = new MapEventCrabS2C();
        crabMsg.Path.AddRange(path);
        await _sink.SendPushAsync(CmdIds.MapEventCrabS2C, crabMsg);
        Console.WriteLine($"[MapEvent/31006] 龙宫大螃蟹预告路径: [{string.Join(",", path)}]");
    }

    /// <summary>
    /// 魔法学院 (82012) 二阶段切图：
    /// - newIndex = 1 -> Map_013 (安全官路线 / 剑盾党胜选)
    /// - newIndex = 2 -> Map_014 (代理院长路线 / 甜点党胜选)
    /// 先清理旧阶段残余活怪、重建新棋盘拓扑、清空旧场地陷阱并将全员传回新图出生点(100~103)，
    /// 再发送 MapIndexChangeS2C 让客户端安全切入新场景重建棋盘与角色模型，最后由调用方刷出二阶段怪物。
    /// </summary>
    private async Task SwitchAcademyMapIndexLockedAsync(int newIndex)
    {
        if (!IsPveRoom || Room == null || Room.MapId != 82012 || newIndex is not (1 or 2) || Room.MapIndex == newIndex)
            return;

        // 极限选举只迁移存活实体。其他难度沿用原先的清场流程。
        var oldMonsters = Room.Monsters.Where(m => m.Hero?.Hp > 0).ToList();
        if (!AcademyElection && oldMonsters.Count > 0)
        {
            var clearFx = new List<HeroAttrEffect>();
            foreach (var mon in oldMonsters)
            {
                RestoreTermPenaltyForMonsterLocked(mon, clearFx);
                ChangeMonsterHp(mon, 0, clearFx);
            }
            if (clearFx.Count > 0)
            {
                await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.Unknown, 0, clearFx);
            }
        }

        // 2. 切换房间 MapIndex / MapDataId 并重建服务端棋盘拓扑
        Room.MapIndex = newIndex;
        if (_configs.Map?.InfoDict.TryGetValue(Room.MapId, out var mapInfo) == true && newIndex < mapInfo.Mids.Count)
        {
            Room.MapDataId = mapInfo.Mids[newIndex];
        }
        _board = new BoardMap(_configs.GetMapTopology(Room.MapId, Room.MapIndex));

        // 3. 清空旧图场地陷阱与地块覆写
        var tentacles = AcademyElection
            ? _landTraps.Values.SelectMany(list => list).Where(t => t.SummonId == 12912).Select(t => t.OwnerId).ToArray()
            : Array.Empty<long>();
        _landTraps.Clear();
        Room.LandBuffs.Clear();
        Room.LandTypeOverride.Clear();
        ClearMovePreview();

        // 4. 将全部玩家传回新棋盘的 100/101/102/103 出生点与初始朝向（匹配官服实录与 BattleStart 重建）
        var placeEffects = new List<HeroAttrEffect>();
        foreach (var p in Room.Players.Where(x => x.Hero != null))
        {
            var born = _board.GetBornNodeForSlot(p.Slot);
            var (fronts, _) = _board.GetInitialDirection(born);
            p.Hero.NodeId = born.Id;
            p.Hero.BeBornNodeId = born.Id;
            p.Hero.BackNodeId = -1;
            p.Hero.FrontNodeIds.Clear();
            p.Hero.FrontNodeIds.AddRange(fronts);
            placeEffects.Add(new HeroAttrEffect
            {
                PlayerId = p.Id,
                Place = new HeroPlaceChangeS2C
                {
                    PlayerId = p.Id,
                    Place = BuildHeroPlace(p.Hero)
                }
            });
        }
        if (AcademyElection) MoveAcademySurvivors(oldMonsters, placeEffects);
        if (placeEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(0, CauseOrigin.Types.source.Unknown, 0, placeEffects);
        }

        // 5. 推送清空后的 LandBuffsS2C，再下发 MapIndexChangeS2C 通知客户端切场景
        await _sink.SendPushAsync(CmdIds.LandBuffsS2C, new LandBuffsS2C());
        await _sink.SendPushAsync(CmdIds.MapIndexChangeS2C, new MapIndexChangeS2C
        {
            MapId = Room.MapId,
            NewIndex = newIndex
        });
        await RestoreAcademyTentaclesAsync(tentacles);
        Console.WriteLine($"[Map/82012] 魔法学院二阶段切图完成 -> MapIndex={newIndex} ({_board.AssetName}, 节点数={_board.Nodes.Count})");
    }
}
