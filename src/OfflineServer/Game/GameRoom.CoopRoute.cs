using party.model;
using party.protocol;

namespace OfflineServer.Game;
public sealed partial class GameRoom
{
    // A submitted route only influences arrow hints. Never cross an intersection without a new reply.
    private readonly Queue<int> _previewSteps = new();
    private (long actor, int round, int from) _previewOrigin;
    private void ClearMovePreview()
    {
        _previewSteps.Clear();
        _previewOrigin = default;
    }

    private int NextDirectionHint(Player p, List<int> candidates, bool fork, bool free)
    {
        if (free || _previewOrigin != (p.Id, Room.Round, p.Hero.NodeId))
            ClearMovePreview();
        if (_previewSteps.TryPeek(out int planned))
        {
            if (candidates.Contains(planned))
                return planned;
            ClearMovePreview();
        }

        return fork && !free && candidates.Count > 1 ? candidates[0] : 0;
    }

    private int SelectMoveStep(Player p, MoveC2S req, List<int> dirs)
    {
        int node = p.Hero.NodeId;
        if (dirs.Count == 0)
            return -1;
        // Direction is a scalar proto3 field. An omitted direction and a click on
        // tile 0 have the same value. A complete valid path disambiguates them.
        int start = req.Path.Count > 0 && req.Path[0] == node ? 1 : 0;
        int submitted = start < req.Path.Count ? req.Path[start] : -1;
        bool valid = submitted >= 0 && req.Path.Count - start <= _currentMoveRemaining;
        int back = p.Hero.BackNodeId, at = node;
        for (int j = start; valid && j < req.Path.Count; j++)
        {
            int n = req.Path[j];
            if (!_board.GetForwardCandidates(at, back).Contains(n))
                valid = false;
            back = at;
            at = n;
        }

        int chosen = dirs.Count == 1 ? dirs[0] : req.Direction == 0 && valid && dirs.Contains(submitted) ? submitted : dirs.Contains(req.Direction) ? req.Direction : valid && dirs.Contains(submitted) ? submitted : -1;
        if (chosen < 0)
            return -1;
        if (valid && submitted == chosen)
        {
            ClearMovePreview();
            for (int j = start; j < req.Path.Count; j++)
                _previewSteps.Enqueue(req.Path[j]);
            _previewOrigin = (p.Id, Room.Round, node);
        }
        else if (_previewOrigin != (p.Id, Room.Round, node) || !_previewSteps.TryPeek(out var f) || f != chosen)
            ClearMovePreview();
        return chosen;
    }

    private void AdvanceMovePreview(Player p, int from, int to)
    {
        if (_previewOrigin != (p.Id, Room.Round, from) || !_previewSteps.TryDequeue(out var expected) || expected != to)
            ClearMovePreview();
        else
            _previewOrigin = (p.Id, Room.Round, to);
    }
}
