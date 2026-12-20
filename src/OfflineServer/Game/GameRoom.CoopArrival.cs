using Google.Protobuf;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;
public sealed partial class GameRoom
{
    // Manual co-op only. Movement is animated per segment. The server never receives
    // a render-complete message. Cap the estimated pause, including on long routes.
    // Keep ordinary HUD messages behind the path, preserving their original order.
    private const int StepAnimationMs = 110;
    private sealed class WalkDispatch
    {
        public readonly List<(int cmd, IMessage data)> pending = new();
        public readonly List<int> path;
        public readonly Player walker;
        public bool pathSent;
        public WalkDispatch(Player p, List<int> nodes)
        {
            walker = p;
            path = nodes;
        }
    }

    private WalkDispatch _activeWalk;
    private Task PushOnArrivalAsync(int cmd, IMessage msg)
    {
        if (_activeWalk is not { } stage)
            return _sink.SendPushAsync(cmd, msg);
        // The room may mutate/reuse a protobuf before the rest of this walk finishes.
        stage.pending.Add((cmd, msg.Descriptor.Parser.ParseFrom(msg.ToByteArray())));
        return Task.CompletedTask;
    }

    private async Task FlushWalkAsync(WalkDispatch stage)
    {
        if (stage == null || !ReferenceEquals(stage, _activeWalk))
            return;
        _activeWalk = null;
        // A charge may end the match during the loop. The final step still belongs
        // to the path. Do not strand the pawn at its pre-charge location.
        if (!stage.pathSent && stage.path.Count != 0)
        {
            var stopped = new MoveS2C
            {
                PlayerId = stage.walker.Id,
                End = true
            };
            stopped.NodeIds.AddRange(stage.path);
            await _sink.SendPushAsync(CmdIds.MoveS2C, stopped);
        }

        var ct = _roomCts.Token;
        if (stage.pending.Count != 0 && stage.path.Count != 0 && !ct.IsCancellationRequested)
        {
            int ms = StepAnimationMs * Math.Min(3, stage.path.Count);
            try
            {
                await Task.Delay(ms, ct);
            }
            catch (OperationCanceledException)when (ct.IsCancellationRequested)
            {
                return;
            }
        }

        foreach (var(cmd, msg)in stage.pending)
            await _sink.SendPushAsync(cmd, msg);
        stage.pending.Clear();
    }

    private void ProjectMovePoints(Room copy)
    {
        if (!IsPveRoom || copy == null)
            return;
        foreach (var p in copy.Players)
        {
            if (p.Hero == null)
                continue;
            bool active = copy.State == Room.Types.State.Running && !_inMonsterPhase && _currentTurnIndex >= 0 && _currentTurnIndex < copy.Players.Count && copy.Players[_currentTurnIndex].Id == p.Id && p.Hero.Hp > 0;
            p.Hero.MovePoint = active ? Math.Max(0, _currentMoveRemaining) : 0;
        }
    }

    internal Room SnapshotWithRemainingSteps()
    {
        var room = Room.Clone();
        ProjectMovePoints(room);
        return room;
    }
}
