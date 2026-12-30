using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // A contact interrupts a single roll. Skill challenges use _resumeMonsterMove before the roll.
    private (long Monster, int Round, int Tile, int Steps)? _contactRemainder;

    // Red, blue. YouBaoWW's junction observations, checked against the local scene graphs.
    // Map_007 / 35 for example has neighbors [34,36,39] but its blue arrow leads to 39.
    private static (int Red, int Blue) MonsterArrows(string scene, int tile) => (scene, tile) switch
    {
        ("Map_007", 5) => (4, 6),
        ("Map_007", 11) => (10, 12),
        ("Map_007", 17) => (16, 18),
        ("Map_007", 25) => (24, 26),
        ("Map_007", 29) => (28, 30),
        ("Map_007", 33) => (32, 34),
        ("Map_007", 35) => (34, 39),
        ("Map_007", 51) => (50, 52),
        ("Map_008", 4) => (3, 5),
        ("Map_008", 12) => (11, 13),
        ("Map_008", 28) => (27, 29),
        ("Map_008", 36) => (35, 37),
        ("Map_008", 50) => (51, 54),
        ("Map_008", 58) => (57, 62),
        ("Map_010", 1) => (0, 2),
        ("Map_010", 4) => (3, 5),
        ("Map_010", 6) => (5, 7),
        ("Map_010", 9) => (8, 10),
        ("Map_010", 11) => (10, 12),
        ("Map_010", 14) => (13, 29),
        ("Map_010", 16) => (15, 17),
        ("Map_010", 19) => (18, 0),
        ("Map_012", 7) => (8, 22),
        ("Map_012", 19) => (20, 18),
        ("Map_012", 26) => (25, 27),
        ("Map_012", 30) => (29, 47),
        ("Map_013", 0) => (1, 20),
        ("Map_013", 9) => (8, 47),
        ("Map_013", 14) => (13, 32),
        ("Map_013", 28) => (33, 27),
        ("Map_014", 0) => (1, 20),
        ("Map_014", 11) => (12, 8),
        ("Map_014", 14) => (13, 32),
        ("Map_014", 30) => (31, 27),
        ("Map_015", 6) => (7, 37),
        ("Map_015", 15) => (18, 14),
        ("Map_015", 19) => (20, 55),
        ("Map_015", 36) => (35, 37),
        ("Map_016", 12) => (11, 36),
        ("Map_016", 22) => (41, 23),
        ("Map_016", 32) => (31, 33),
        ("Map_016", 35) => (36, 34),
        ("Map_017", 17) => (46, 35),
        ("Map_017", 18) => (45, 36),
        ("Map_017", 21) => (33, 29),
        ("Map_017", 22) => (34, 30),
        ("Map_023", 8) => (7, 9),
        ("Map_023", 15) => (14, 16),
        ("Map_023", 27) => (26, 28),
        ("Map_023", 31) => (30, 32),
        ("Map_024", 11) => (10, 52),
        ("Map_024", 23) => (22, 55),
        ("Map_024", 35) => (34, 36),
        ("Map_024", 45) => (46, 44),
        _ => (-1, -1)
    };

    private List<Player> MonsterTargets(Player monster)
    {
        if (CanBranchAllyInitiateAttack(monster))
        {
            return Room.Monsters.Where(m => m.Hero?.Hp > 0 && m.Id != monster.Id &&
                !IsBranchAlly(m) && !SkipBranchEncounter(m) && !m.Hero.NotSelect).ToList();
        }
        var alive = Room.Players.Where(p => p.Hero?.Hp > 0 && !IsAlanaIronMaidenActiveLocked(p)
            && !p.Hero.Buffs.Values.Any(b => b.BuffId == 1270202)).ToList();
        FilterTauntedTargetsLocked(monster, alive);
        if (monster.Hero.HeroId is 3002 or 1019 && IsTerm60103DeanPrefersProblemStudent()
            && alive.Any(p => Layers(p, 2101001) > 0))
            alive.RemoveAll(p => Layers(p, 2101001) == 0);
        return alive;
    }

    private bool RequiresCrime(Player monster) => IsLibrary82016Room &&
        (monster.Hero.HeroId == Lib82016MonsterWarden && !_libCulpritRevealed ||
         monster.Hero.HeroId == Lib82016MonsterGuard &&
         !monster.Hero.Buffs.Values.Any(b => b.BuffId == Lib82016BuffGuardUnrestricted));

    private int ChooseMonsterStep(Player monster, List<Player> targets, bool starting)
    {
        var h = monster.Hero;
        int here = h.NodeId, back = h.BackNodeId;
        // A live taunt can override the stored heading, including the back edge.
        if (Layers(monster, 10011) > 0 && _tauntedBy.TryGetValue(monster.Id, out var taunter) &&
            targets.FirstOrDefault(p => p.Id == taunter && p.Hero?.Hp > 0) is { } ownerPlayer &&
            ownerPlayer.Hero.NodeId != here)
            return _board.PickStepToward(here, -1, ownerPlayer.Hero.NodeId);
        // A marked mandarin duck may turn around to follow its partner.
        if (HasMonsterPassive(monster, 104711))
        {
            var linked = targets.Where(p => p.Hero.Hp > 0 && Layers(p,10470101) > 0)
                .OrderBy(p => _board.GetDistance(here, p.Hero.NodeId)).ThenBy(p => p.Slot).FirstOrDefault();
            if (linked != null && linked.Hero.NodeId != here)
                return _board.PickStepToward(here, -1, linked.Hero.NodeId);
        }
        var exits = _board.GetForwardCandidates(here, back);
        if (exits.Count == 0) return here;
        if (exits.Count == 1) return exits[0];
        bool forced = _tauntedBy.TryGetValue(monster.Id, out var owner) && Layers(monster,10011) > 0
            && targets.Any(p => p.Id == owner && p.Hero.Hp > 0);
        if (starting && back < 0 && !forced && h.FrontNodeIds.Count == 1 && exits.Contains(h.FrontNodeIds[0]))
            return h.FrontNodeIds[0];

        var (red, blue) = MonsterArrows(_board.AssetName, here);
        int arrow = exits.Contains(red) ? red : exits.Contains(blue) ? blue : -1;
        if (starting && back >= 0 && arrow >= 0 && !forced) return arrow;

        // 32004 恐怖追击：优先追击绑定的随机目标（仍受嘲讽覆盖）。
        if (!forced && Room.MapId == 82007 && h.HeroId == 1004 && _pirateBossChaseTargetId != 0 &&
            targets.FirstOrDefault(p => p.Id == _pirateBossChaseTargetId && p.Hero?.Hp > 0) is { } chaseTarget &&
            chaseTarget.Hero.NodeId != here)
        {
            return _board.PickStepToward(here, back, chaseTarget.Hero.NodeId);
        }

        // On the way through a fork, ignore targets whose shortest approach requires a U-turn.
        // Without a verified arrow, retain nearest-exit routing for unknown scene variants.
        int preferred = arrow >= 0 ? arrow : exits[0];
        int best = int.MaxValue, bestSlot = int.MaxValue, chosen = preferred;
        foreach (var p in targets)
        {
            if (p.Hero.Hp <= 0 || p.Hero.NodeId == here) continue;
            int goal = p.Hero.NodeId;
            int via = int.MaxValue, next = preferred;
            foreach (int exit in exits)
            {
                int distance = _board.GetDistance(exit, goal);
                if (distance < via || distance == via && exit == preferred)
                    (via, next) = (distance, exit);
            }
            if (!forced && arrow >= 0 && via + 1 != _board.GetDistance(here, goal)) continue;
            if (via < best || via == best && p.Slot < bestSlot)
                (best, bestSlot, chosen) = (via, p.Slot, next);
        }
        return chosen;
    }

    private async Task<bool> WalkMonsterStepAsync(Player monster, List<Player> targets, List<int> path)
    {
        var h = monster.Hero;
        int next = ChooseMonsterStep(monster, targets, path.Count == 0);
        if (next == h.NodeId) return false;
        h.BackNodeId = h.NodeId;
        h.NodeId = next;
        path.Add(next);
        await EnterAbyssAsync(monster);
        if (Room.MapId == 82015) await CollectGardenEggAsync(monster);
        h.FrontNodeIds.Clear();
        h.FrontNodeIds.AddRange(_board.GetForwardCandidates(next, h.BackNodeId));
        return true;
    }

    private async Task PushMonsterPathAsync(Player monster, List<int> path)
    {
        if (path.Count == 0) return;
        // Monster segments, including the last, have End=false in online matches.
        var msg = new MoveS2C { PlayerId = monster.Id, End = false };
        msg.NodeIds.AddRange(path);
        await _sink.SendPushAsync(CmdIds.MoveS2C, msg);
    }

    private async Task<bool> ResumeContactWalkAsync()
    {
        if (_contactRemainder is not { } pending) return false;
        _contactRemainder = null;
        var m = GetActor(pending.Monster);
        if (!_inMonsterPhase || Room.Round != pending.Round || _actingMonsterId != pending.Monster ||
            m?.Hero?.Hp is not > 0 || m.Hero.NodeId != pending.Tile) return false;
        if (await CheckVictoryLockedAsync()) return true;
        var targets = MonsterTargets(m);
        if (targets.Count == 0 && Room.Players.Any(p => p.Hero?.Hp > 0)) return false;
        if (RequiresCrime(m) && targets.Any(p => GetActorCrimeStacksLocked(p) > 0))
            targets.RemoveAll(p => GetActorCrimeStacksLocked(p) <= 0);

        // Only the first contact tile triggers combat. Resolve all its defenders before resuming.
        var path = new List<int>();
        for (int i = 0; i < pending.Steps; i++)
            if (!await WalkMonsterStepAsync(m, targets, path)) break;
        if (path.Count == 0) return false;
        await PushMonsterPathAsync(m, path);
        await ResolveMonsterCloudStopAsync(m);
        if (!await ResolveShadowStopLockedAsync(m))
            _ = RunDelayedAsync(path.Count * 360 + 350, ExecuteNextMonsterTurnAsync);
        return true;
    }
}
