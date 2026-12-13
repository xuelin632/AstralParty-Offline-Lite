using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Net;

internal sealed partial class HostedRoom
{
    // Use real elapsed time on the host. The game client has its own countdown
    // and may still be playing queued animations when it receives a prompt.
    readonly Dictionary<long, long> stageActivity = new();
    Room.Types.State timedStage;
    readonly CancellationTokenSource stopTimers = new();

    int DecisionSeconds(int cmd)
    {
        var limit = configs.ChoosingTime?.InfoDict.GetValueOrDefault(State.TimePlan);
        bool card = cmd is CmdIds.BattleUseCardC2S or CmdIds.UseEffectCardC2S;
        int seconds = (card ? limit?.ChoosingCardTimeLimit : limit?.OtherTimeLimit)
            ?? (State.TimePlan switch { 1 => card ? 15 : 10, 3 => card ? 60 : 40, _ => card ? 30 : 20 });
        int grace = cmd is CmdIds.VoteC2S or CmdIds.RelicContendC2S or CmdIds.SelectRelicC2S ? 30 : 15;
        return Math.Max(10, seconds + (limit?.ExtraTime ?? 0)) + grace;
    }

    void TrackStage(long now)
    {
        if (timedStage == State.State) return;
        timedStage = State.State;
        stageActivity.Clear();
        foreach (long id in seats.Keys) stageActivity[id] = now;
    }

    async Task WatchRoomAsync()
    {
        var ct = stopTimers.Token;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await serial.WaitAsync(ct);
                try
                {
                    if (Closed || State == null || State.State == Room.Types.State.Finish) return;
                    await CheckTimeoutsLockedAsync(Environment.TickCount64);
                }
                catch (Exception ex) { Console.WriteLine($"[LAN] 超时处理失败：{ex.Message}"); }
                finally { serial.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // Called under the very same lock as Execute. Never set a human's IsBot flag.
    async Task CheckTimeoutsLockedAsync(long now)
    {
        if (Closed || State == null) return;
        TrackStage(now);
        var stage = timedStage;
        foreach (var seat in seats.Values.ToArray())
        {
            if (Closed || State.State != stage) return;
            long id = seat.Id;
            long idle = now - stageActivity.GetValueOrDefault(id, now);
            if (stage == Room.Types.State.ChoiceHero && idle >= 90000)
            {
                var bar = State.Box.Box[id];
                if (bar.Affirm) continue;
                stageActivity[id] = now;
                var reserved = State.Box.Box.Where(x => x.Key != id && x.Value.Affirm)
                    .Select(x => x.Value.HeroId).ToHashSet();
                var choices = configs.GetAllPlayableHeroIds();
                if (!choices.Contains(bar.HeroId) || reserved.Contains(bar.HeroId))
                {
                    var used = State.Box.Box.Values.Select(b => b.HeroId).ToHashSet();
                    int pick = choices.FirstOrDefault(h => !used.Contains(h));
                    if (pick == 0) pick = choices.FirstOrDefault(h => !reserved.Contains(h));
                    if (pick == 0) continue;
                    await Game.HandleChoiceHeroAsync(0, new ChoiceHeroC2S2 { HeroId = pick }, id);
                }
                await Game.HandleAffirmHeroAsync(0, new AffirmHeroC2S(), id);
                Console.WriteLine($"[LAN] 超时代选角色 seat={id}");
            }
            else if (stage == Room.Types.State.ChoiceSkin && idle >= 60000)
            {
                if (State.Box.Box[id].AffirmedSkin) continue;
                stageActivity[id] = now;
                await Game.HandleChooseSkinAsync(0, new ChooseSkinC2S { Affirmed = true }, id);
                Console.WriteLine($"[LAN] 超时确认当前装扮 seat={id}");
            }
            else if (stage == Room.Types.State.Ready1 && idle >= 120000)
            {
                if (State.Players.First(p => p.Id == id).Progress >= 100) continue;
                // Loading is not a choice. Retry the loading notification only for
                // the stalled client and keep the real 100% barrier.
                stageActivity[id] = now;
                await Deliver(seat, CmdIds.RoomNotifyS2C, new RoomNotifyS2C { Room = PublicRoom() });
            }
            else if (stage == Room.Types.State.Running && prompts.TryGetValue(id, out var captured))
            {
                var action = captured.Action;
                if (now - captured.LastActivity < 1000L * DecisionSeconds(action.Id)) continue;
                captured.LastActivity = now;
                if (!await Game.TryBotDecisionAsync(action)) continue;
                prompts.TryRemove(new KeyValuePair<long, Prompt>(id, captured));
                Console.WriteLine($"[LAN] 超时代操作 seat={id} cmd={action.Id} sn={action.Sn}");
            }
        }
        if (!Closed) TrackStage(now);
    }
}
