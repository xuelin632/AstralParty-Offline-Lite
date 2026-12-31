using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

public sealed partial class GameRoom
{
    private async Task GrantFirstAlleyStarAsync(Player player)
    {
        var task = Room.MapMissions.FirstOrDefault(m => m.MissionId == 320650 &&
            m.MissionState == MapMission.Types.State.Accept);
        if (task == null || !_configs.PVEMission.InfoDict.TryGetValue(task.MissionId, out var row) ||
            row.RewardParam.Count != 2 || row.RewardParam[0] != 21014 || row.RewardParam[1] != 1) return;
        task.LastProgressPlayerId = player.Id;
        task.MissionState = MapMission.Types.State.Complete;
        foreach (var target in task.Targets) target.TargetNum = 0;
        await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = task.Clone() });
        player.Hero.Cards.Add(CreateCardInfo(row.RewardParam[0]));
        await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Mission, task.MissionId,
            new[] { BuildCardChangeEffect(player.Id, player.Hero) });
    }

    // Story triggers leave their existing transformation/event timing intact. Their queued
    // relic choices join the round-end sequence at their position in the map's mission list.
    private static bool DeferObjectiveUntilRoundEnd(int id) =>
        id is not (320390 or 320400 or 320560 or 320570 or 320620 or 320630 or 320650 or 320660
            or 320880 or 321300);

    private static bool HasBossDeadline(int id) => id is 321040 or 321430 or 321530;

    // Only committed HP changes count. HP reaching the target during the allowed round is
    // latched even if another actor heals the boss before settlement.
    private async Task ObserveBossDeadlinesAsync(long actor, List<HeroAttrEffect> effects = null)
    {
        if (Room?.MapId is not (82010 or 82012) || Room.Difficulty != 4) return;
        foreach (var m in Room.MapMissions)
        {
            if (!HasBossDeadline(m.MissionId) || m.MissionState != MapMission.Types.State.Accept) continue;
            var hp = m.Targets.FirstOrDefault(t => t.TargetType == MapMissionTarget.Types.Type.BossHpChanged);
            var rounds = m.Targets.FirstOrDefault(t => t.TargetType == MapMissionTarget.Types.Type.GameRoundRange);
            if (hp?.TargetId.Count != 3 || rounds?.TargetId.Count != 2 || hp.TargetNum == 0) continue;
            if (Room.Round < rounds.TargetId[0]) continue;
            bool academy = AcademyElection && m.MissionId is 321430 or 321530;
            // 超时后保持接取态且不再接受压血，重复结算或补发选择都不会补领奖励。
            if (academy && rounds.TargetNum > 0) continue;
            if (academy && Room.Round > rounds.TargetId[1])
            {
                rounds.TargetNum = 1;
            }
            else if (Room.Round > rounds.TargetId[1])
            {
                m.MissionState = MapMission.Types.State.Failed;
            }
            else
            {
                int bossId = hp.TargetId[0], minimum = hp.TargetId[1], threshold = hp.TargetId[2];
                bool crossed = false;
                foreach (var monster in Room.Monsters)
                {
                    if (monster.Hero?.HeroId != bossId) continue;
                    if (effects == null)
                    {
                        // Use the configured lower bound in both the event and the round-end check.
                        crossed = monster.Hero.Hp >= minimum && monster.Hero.Hp < threshold;
                    }
                    else
                    {
                        crossed = effects.Any(x => x.PlayerId == monster.Id && x.Hp != null &&
                            x.Hp.CurrHp < x.Hp.OriHp && x.Hp.CurrHp >= minimum && x.Hp.CurrHp < threshold);
                    }
                    if (crossed) break;
                }
                if (!crossed) continue;
                hp.TargetNum = rounds.TargetNum = 0;
                if (Room.Players.Any(x => x.Id == actor)) m.LastProgressPlayerId = actor;
            }
            await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = m.Clone() });
        }
    }

    private static bool IsMissionReady(MapMission m) =>
        m.MissionState == MapMission.Types.State.Accept && m.Targets.Count > 0 && m.Targets.All(t => t.TargetNum <= 0);

    private async Task<bool> OfferRoundMissionRewardsLockedAsync()
    {
        if (_missionChoices.Count != 0) return true;
        if (!IsPveRoom || IsLibrary82016Room) return false;
        if (Room.MapId == 82013)
        {
            await DragonObjective(0);
            await CheckDragonHealthAsync();
        }
        await ObserveBossDeadlinesAsync(0);
        if (AcademyElection)
        {
            foreach (var m in Room.MapMissions.Where(m => m.MissionId is 321430 or 321530 &&
                m.MissionState == MapMission.Types.State.Accept))
            {
                var rounds = m.Targets.FirstOrDefault(t => t.TargetType == MapMissionTarget.Types.Type.GameRoundRange);
                if (rounds?.TargetId.Count != 2 || rounds.TargetNum != 0 || Room.Round != rounds.TargetId[1] ||
                    !m.Targets.Any(t => t.TargetType == MapMissionTarget.Types.Type.BossHpChanged && t.TargetNum > 0)) continue;
                rounds.TargetNum = 1;
                await _sink.SendPushAsync(CmdIds.MapMissionNotifyS2C, new MapMissionNotifyS2C { Mission = m.Clone() });
            }
        }
        // Some story events queue their choice immediately. The remaining missions are
        // still Accept with zero targets. Visit both in list order, resuming after each batch.
        foreach (var m in Room.MapMissions.ToArray())
        {
            int id = m.MissionId;
            if (IsMissionReady(m) && IsAcademyOpeningMission(m))
            {
                m.MissionState = MapMission.Types.State.Complete;
                await CompleteKillMissionAsync(m, notify: true);
                if (Room.State != Room.Types.State.Running) return true;
            }
            else if (IsMissionReady(m) && DeferObjectiveUntilRoundEnd(id))
            {
                m.MissionState = MapMission.Types.State.Complete;
                await CompleteKillMissionAsync(m, notify: true);
                if (Room.State != Room.Types.State.Running) return true;
                if (Room.MapId == 82008)
                {
                    var reward = _configs.PVEMission.InfoDict[id].RewardParam;
                    if (reward.Count > 0 && reward[0] > 0) _roundRelicRewards.Enqueue((id, reward[0]));
                }
            }
            if (_roundRelicRewards.Count == 0) continue;
            int tier = TakeQueuedRewardTier(id);
            if (tier > 0 && await GrantRoundMissionRelicsLockedAsync(id, tier)) return true;
        }
        // A phase transition may already have retired the old mission from Room.MapMissions.
        while (_roundRelicRewards.TryDequeue(out var queued))
            if (await GrantRoundMissionRelicsLockedAsync(queued.Mission, queued.Tier)) return true;
        if (Room.MapId == 82015 && await OfferBranchVoteAsync()) return true;
        return false;
    }

    private int TakeQueuedRewardTier(int id)
    {
        int n = _roundRelicRewards.Count, tier = 0;
        while (n-- > 0)
        {
            var next = _roundRelicRewards.Dequeue();
            if (next.Mission == id) tier = next.Tier;
            else _roundRelicRewards.Enqueue(next);
        }
        return tier;
    }

    // A pending batch has exactly one ticket per unresolved human player. The legacy
    // single pending pointer indicates the phase; it does not grant exclusive permission.
    private sealed record MissionChoice(long Sn, List<int> Offers);
    private readonly Dictionary<long, MissionChoice> _missionChoices = new();
    private int _rewardMissionId;
    // Legacy clients may omit ActionInfo.Sn. Do not let a replayed upstream ACK
    // from any earlier mission silently consume a ticket in a later batch.
    private readonly HashSet<(long Player, long UpSn)> _missionReplies = new();

    private void ClearMissionChoices()
    {
        _missionChoices.Clear();
        _rewardMissionId = 0;
        _roundMissionRelicTier = 0;
    }

    private async Task<bool> BeginMissionChoicesAsync(int missionId, int tier)
    {
        if (_missionChoices.Count != 0) return true;
        // Preserve the AI-only draw order and choose using the mission tier, never the shop guarantee.
        foreach (var p in Room.Players)
        {
            if (!p.IsBot || p.Hero == null) continue;
            int pick = PickLibraryMissionRelicForTierLocked(p, tier);
            if (pick <= 0) continue;
            await _sink.SendPushAsync(CmdIds.SelectRelicS2C, new SelectRelicS2C { PlayerId = p.Id, RelicId = pick });
            await GrantAndApplyRelicLockedAsync(p, pick);
        }
        foreach (var p in Room.Players)
        {
            if (p.IsBot || p.Hero == null) continue;
            var menu = PickLibraryRelicOffersForTierLocked(p, 3, tier, null);
            if (menu.Count > 0) _missionChoices.Add(p.Id, new MissionChoice(NextSn(), menu));
        }
        if (_missionChoices.Count == 0) return false;
        _rewardMissionId = missionId;
        _roundMissionRelicTier = tier;
        await PublishMissionChoicesAsync();
        return true;
    }

    private PredictActionS2C MissionPrompt(long playerId, MissionChoice ticket)
    {
        var data = new SelectRelicC2S { Lv = _roundMissionRelicTier };
        data.Relics.AddRange(ticket.Offers);
        return BuildPrompt(CmdIds.SelectRelicC2S, playerId, ticket.Sn, data);
    }

    private PredictActionS2C BuildMissionBatch()
    {
        var batch = new PredictActionS2C { RoomRound = Room.Round };
        // Keep outstanding prompts in issuance order. A refreshed ticket moves to the end.
        foreach (var pair in _missionChoices.OrderBy(x => x.Value.Sn))
            batch.Actions.Add(MissionPrompt(pair.Key, pair.Value).Actions[0]);
        return batch;
    }

    // A client asking for its live room state may need the outstanding batch again.
    // This does not issue new tickets, extend the host timeout or touch the random stream.
    internal async Task<PredictActionS2C> SnapshotMissionChoicesAsync(long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            return Room?.State == Room.Types.State.Running && _missionChoices.ContainsKey(playerId)
                ? BuildMissionBatch() : null;
        }
        finally { _gate.Release(); }
    }

    private async Task PublishMissionChoicesAsync()
    {
        var batch = BuildMissionBatch();
        var marker = batch.Actions[0];
        _pending = new PendingAction { CmdId = marker.Id, PlayerId = marker.PlayerId, Sn = marker.Sn, Context = $"Mission:{_rewardMissionId}" };
        await _sink.SendPushAsync(CmdIds.PredictActionS2C, batch);
    }

    private async Task ResolveMissionChoiceAsync(long upSn, SelectRelicC2S request, long playerId)
    {
        var response = new SelectRelicS2C { PlayerId = playerId };
        var player = GetPlayer(playerId);
        _missionChoices.TryGetValue(playerId, out var ticket);
        Task Retry() => _sink.RetryActionAsync(CmdIds.SelectRelicS2C, upSn, response,
            ticket == null ? null : MissionPrompt(playerId, ticket));
        if (Room?.State != Room.Types.State.Running || player?.Hero == null || ticket == null ||
            _pending?.CmdId != CmdIds.SelectRelicC2S || request == null ||
            (request.Info?.Sn is long serial && serial != 0 && serial != ticket.Sn) ||
            (upSn > 0 && (request.Info?.Sn ?? 0) == 0 && _missionReplies.Contains((playerId, upSn))) ||
            (request.Relics.Count > 0 && !request.Relics.SequenceEqual(ticket.Offers)) ||
            (!request.IsReroll && (request.Idx < 0 || request.Idx >= ticket.Offers.Count)))
        {
            await Retry();
            return;
        }

        var hero = player.Hero;
        if (HasAvailableRelicLocked(hero))
        {
            if (request.IsReroll)
            {
                if (hero.ReRollNum <= 0) { await Retry(); return; }
                var menu = PickLibraryRelicOffersForTierLocked(player, 3, _roundMissionRelicTier, ticket.Offers.ToHashSet());
                if (menu.Count == 0) { await Retry(); return; }
                _missionChoices[playerId] = new MissionChoice(NextSn(), menu);
                if (upSn > 0) _missionReplies.Add((playerId, upSn));
                hero.ReRollNum--;
                response.IsReroll = true;
                await _sink.SendAckAsync(CmdIds.SelectRelicS2C, upSn, response);
                await PushHeroAttrsLockedAsync(playerId, CauseOrigin.Types.source.Unknown, 0, new[]
                {
                    new HeroAttrEffect { PlayerId = playerId, Reroll = new HeroReRollChangeS2C { PlayerId = playerId, ReRollNum = hero.ReRollNum } }
                });
                await PublishMissionChoicesAsync();
                return;
            }
            response.RelicId = ticket.Offers[request.Idx];
        }

        if (upSn > 0) _missionReplies.Add((playerId, upSn));
        _missionChoices.Remove(playerId);
        await _sink.SendAckAsync(CmdIds.SelectRelicS2C, upSn, response);
        if (response.RelicId > 0)
        {
            await GrantAndApplyRelicLockedAsync(player, response.RelicId);
        }
        if (_missionChoices.Count != 0)
        {
            await PublishMissionChoicesAsync();
            return;
        }
        _pending = null;
        ClearMissionChoices();
        if (await CheckVictoryLockedAsync()) return;
        if (_resumeTurnAfterTermReward)
        {
            _resumeTurnAfterTermReward = false;
            _ = RunDelayedAsync(1500, StartCurrentPlayerTurnAsync);
            return;
        }
        if (IsLibrary82016Room && await ContinueLibrary82016RoundEndPipelineLockedAsync()) return;
        await BeginNextRoundLockedAsync();
    }
}
