using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    // Separate from monster skills which can challenge players outside the landing tile.
    private readonly Queue<(long Monster, long Target, int Tile)> _contactFights = new();

    private void QueueContactFights(Player monster, IEnumerable<Player> eligible, int remaining)
    {
        int tile = monster.Hero.NodeId;
        if (remaining > 0) _contactRemainder = (monster.Id, Room.Round, tile, remaining);
        foreach (var p in eligible.Where(p => p.Hero?.Hp > 0 && p.Hero.NodeId == tile && !IsFloating(p))
                                  .OrderBy(p => p.Slot).ThenBy(p => p.Id).DistinctBy(p => p.Id))
            _contactFights.Enqueue((monster.Id, p.Id, tile));
    }

    private async Task<bool> ContinueContactFightsLockedAsync()
    {
        while (_contactFights.TryDequeue(out var hit))
        {
            var m = GetActor(hit.Monster);
            var p = GetActor(hit.Target);
            if (!_inMonsterPhase || m?.Hero?.Hp is not > 0 || p?.Hero?.Hp is not > 0 ||
                m.Id != _actingMonsterId || m.Hero.NodeId != hit.Tile || p.Hero.NodeId != hit.Tile ||
                IsFloating(p) || IsAlanaIronMaidenActiveLocked(p) ||
                p.Hero.Buffs.Values.Any(b => b.BuffId == 1270202)) continue;
            if (!IsMonsterActor(p) && RequiresCrime(m) && GetActorCrimeStacksLocked(p) == 0) continue;
            await StartFightLockedAsync(m, p, allowCounter: !IsMonsterActor(p) && HasMosesWeakness(m, p));
            return true;
        }
        return false;
    }

    private bool CurrentWalker(Player p) =>
        Room?.State == Room.Types.State.Running && !_inMonsterPhase && _battle == null &&
        p?.Hero?.Hp > 0 && _currentTurnIndex >= 0 && _currentTurnIndex < Room.Players.Count &&
        Room.Players[_currentTurnIndex].Id == p.Id;

    // An extra roll has no manual choice. Hosted games already have their own timeout policy.
    private void WatchDrinkRoll(Player player)
    {
        if (player.IsBot || _sink is OfflineServer.Net.HostedRoom ||
            _pending?.CmdId != CmdIds.MoveAgainC2S || _pending.PlayerId != player.Id) return;
        long ticket = _pending.Sn;
        _ = RunDelayedAsync(15000, () => ResolveMoveAgainInputAsync(0, new MoveAgainC2S(), player.Id, ticket));
    }
}
