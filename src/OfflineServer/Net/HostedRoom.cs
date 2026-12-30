using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf;
using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Net;

internal sealed partial class HostedRoom : GameRoom.IPushSink
{
    readonly LanNode node;
    readonly ClientSession owner;
    readonly ConfigStore configs;
    readonly SemaphoreSlim serial = new(1);
    readonly AsyncLocal<ClientSession> actor = new();
    readonly ConcurrentDictionary<long, ClientSession> seats = new();
    // A new prompt can replace the previous one with the same command during dispatch.
    // Compare references when consuming it so that the new action survives.
    sealed class Prompt(party.model.Action action, int round)
    {
        internal readonly party.model.Action Action = action;
        internal readonly int Round = round;
        internal long LastActivity = Environment.TickCount64;
        internal bool Retried;
    }
    sealed class Attempt(int command, long serial, Prompt prompt)
    {
        internal readonly int Command = command;
        internal readonly long Serial = serial;
        internal readonly Prompt Prompt = prompt;
        internal bool Accepted;
    }
    readonly AsyncLocal<Attempt> attempt = new();
    readonly ConcurrentDictionary<long, Prompt> prompts = new();
    readonly Dictionary<long, long> swaps = new();
    internal readonly GameRoom Game;
    internal volatile byte[] Summary;
    internal volatile bool Closed;
    Room State => Game.Room;
    static readonly HashSet<int> Events = typeof(CmdIds).GetFields()
        .Where(f => f.IsLiteral && f.Name.EndsWith("S2C")).Select(f => (int)f.GetRawConstantValue())
        .Where(id => id is > 1001 and < 2000).ToHashSet();
    internal static bool AllowedReply(int id) => Events.Contains(id) || ClientSession.RoomCommand(id-1) || id == CmdIds.JoinRoomS2C;

    internal HostedRoom(LanNode node, ClientSession owner, AccountStore accounts, ConfigStore configs, CreateRoomC2S req, Player host)
    {
        this.node = node;
        this.owner = owner;
        this.configs = configs;
        seats[host.Id] = owner;
        Game = new GameRoom(configs, accounts, this);
        Game.CreateRoom(req, host);
        Publish();
    }

    void Publish()
    {
        var r = State;
        Summary = Closed || r?.State != Room.Types.State.Wait ? null : new RoomShortInfo
        {
            Id = r.Id, Name = r.Players[0].Nick, MapId = r.MapId, MasterId = r.MasterId, IsPwd = r.Pwd.Length > 0,
            CreateTime = r.CreateTime, PlayerCount = r.Players.Count, MapType = r.MapType, SpeedType = r.SpeedType,
            Difficulty = r.Difficulty, UpgradePlan = r.UpgradePlan, TimePlan = r.TimePlan, RoomLabel = r.RoomLabel,
            RoomServerId = 1
        }.ToByteArray();
    }

    Room PublicRoom()
    {
        var copy = Game.SnapshotWithRemainingSteps();
        copy.Pwd = "";
        return copy;
    }

    internal async Task Accept(TcpClient socket, NetFrame first, CancellationToken ct)
    {
        var hello = JsonSerializer.Deserialize<SeatRequest>(first.Body);
        if (hello == null) return;
        var guest = owner.Seat(socket, hello.Id, Game);
        bool joined = false;
        try
        {
            await serial.WaitAsync(ct);
            try
            {
                bool quick = first.CmdId == CmdIds.QuickJoinRoomC2S;
                if (hello.Build != SeatRequest.CurrentBuild || Closed || node.Current != this || State.State != Room.Types.State.Wait || State.Id != hello.RoomId ||
                    hello.Password != State.Pwd || (quick && State.Pwd.Length != 0) || State.Players.Count >= GameRoom.PlayerCapacity(State.MapId) ||
                    hello.Id is < 1000000 or >= 2000000000 || seats.ContainsKey(hello.Id) ||
                    string.IsNullOrWhiteSpace(hello.Nick) || hello.Nick.Length > 48 || hello.Nick.Any(char.IsControl))
                {
                    await guest.SendAckAsync(first.CmdId + 1, first.UpSn, null, 1);
                    return;
                }
                // The guest owns their appearance. Never inherit a seat's character choices or account data.
                var player = new Player
                {
                    Level = 30, OnlineStatus = 1, GameServerId = 1, RoomServerId = 1,
                    ShowPlayer = new ShowPlayerInfo { StandingPainting = 101, IsShowData = true, IsShowFight = true },
                    BattlePass = new BattlePass { DefId = 1, Lv = 50, Gear = 1 }
                };
                foreach (var ch in configs.Character.Infos.Where(configs.IsValidPlayableHero))
                {
                    var strength = new PveHeroStrengthen { Level = configs.GetMaxPveHeroLevel() };
                    strength.Talent.AddRange(configs.GetHeroBreakIds(ch.Id));
                    player.RoleCard[ch.Id] = new RoleCard
                    {
                        DefId = ch.Id, Lv = 10, IsBreakThrough = true,
                        UseAdorn = configs.GetDefaultStandingPaintingItemId(ch.Id), PveStrengthen = strength
                    };
                }
                player.Id = hello.Id;
                player.Nick = hello.Nick.Replace("<", "〈").Replace(">", "〉");
                player.RoomReady = false;
                player.Slot = player.ChangeSlot = State.Players.Count;
                if (hello.Fashion is { Length: > 0 and < 2048 })
                {
                    var plan = FashionPlan.Parser.ParseFrom(hello.Fashion);
                    if (plan.Plan is >= 1 and <= 10 && plan.Fashion.Count <= 24)
                    {
                        player.FashionPlan.Clear();
                        player.FashionPlan.Add(plan);
                        player.UsePlan = plan.Plan;
                    }
                }
                State.Players.Add(player);
                seats[player.Id] = guest;
                joined = true;
                Publish();
                var info = PublicRoom();
                await guest.SendAckAsync(first.CmdId + 1, first.UpSn,
                    quick ? new QuickJoinRoomS2C { Room = info } : new JoinRoomS2C { Room = info });
                await Broadcast(CmdIds.JoinRoomS2C, new JoinRoomS2C { Room = info }, guest);
            }
            finally { serial.Release(); }
            long window = Environment.TickCount64;
            int count = 0;
            while (!Closed && seats.ContainsKey(guest.Id))
            {
                var packet = await NetFrame.ReadFromStreamAsync(socket.GetStream(), ct, 65536);
                if (packet == null) break;
                if (Environment.TickCount64 - window >= 1000) { window = Environment.TickCount64; count = 0; }
                if (++count > 96 || !ClientSession.RoomCommand(packet.CmdId)) break;
                await Execute(guest, packet);
            }
        }
        finally
        {
            if (joined)
            {
                await serial.WaitAsync();
                try { if (!Closed && seats.ContainsKey(guest.Id)) await Leave(guest, 0); }
                finally { serial.Release(); }
            }
        }
    }

    // A vote / relic highlight can be changed before its confirmation.
    static int PromptFor(int cmd) => cmd switch
    {
        CmdIds.VoteSelectC2S => CmdIds.VoteC2S,
        CmdIds.RelicContendSelectC2S => CmdIds.RelicContendC2S,
        CmdIds.RelicContendPkEndC2S => 0,
        _ => cmd
    };

    internal async Task Execute(ClientSession from, NetFrame request)
    {
        await serial.WaitAsync();
        int cmd = request.CmdId;
        long sn = request.UpSn;
        Task Reject() => from.SendAckAsync(cmd + 1, sn, null, 1);
        try
        {
            if (Closed || !seats.TryGetValue(from.Id, out var seat) || from != seat) { await Reject(); return; }
            actor.Value = from;
            var r = State;
            var player = r.Players.First(p => p.Id == from.Id);
            bool waiting = r.State == Room.Types.State.Wait;
            switch (cmd)
            {
                case CmdIds.ExitRoomC2S:
                    await Leave(from, sn);
                    return;
                case CmdIds.RoomKickPlayerC2S:
                    long id = request.Parse(RoomKickPlayerC2S.Parser).PlayerId;
                    if (!waiting || from != owner || !seats.TryGetValue(id, out var target) || target == owner)
                    { await Reject(); return; }
                    await from.SendAckAsync(cmd + 1, sn, new RoomKickPlayerS2C { PlayerId = id });
                    await Leave(target, 0, owner);
                    return;
                case CmdIds.ChangeRoomC2S:
                    var change = request.Parse(ChangeRoomC2S.Parser);
                    if (from != owner || !waiting) { await Reject(); return; }
                    var oldRules = (r.MapId, r.MapType, r.MapDifficultyId, r.Difficulty, r.SpeedType);
                    if (Game.ChangeRoom(change) == null) { await Reject(); return; }
                    if (oldRules != (r.MapId, r.MapType, r.MapDifficultyId, r.Difficulty, r.SpeedType))
                        foreach (var guest in r.Players.Where(p => p.Id != owner.Id && !p.IsBot))
                            guest.RoomReady = false;
                    Publish();
                    await from.SendAckAsync(cmd+1, sn, new ChangeRoomS2C { Room = r });
                    await Broadcast(cmd+1, new ChangeRoomS2C { Room = PublicRoom() }, from);
                    return;
                case CmdIds.RoomReadyC2S:
                    if (!waiting) { await Reject(); return; }
                    player.RoomReady = request.Parse(RoomReadyC2S.Parser).IsReady;
                    await SendAckAsync(cmd+1, sn, new RoomReadyS2C { PlayerId = from.Id, IsReady = player.RoomReady });
                    return;
                case CmdIds.StartGameC2S:
                    if (from != owner || !waiting || r.Players.Any(p => p.Id != owner.Id && !p.RoomReady)) { await Reject(); return; }
                    if (Game.StartGame(request.Parse(StartGameC2S.Parser)) == null) { await Reject(); return; }
                    Summary = null;
                    r.Pwd = "";
                    await SendAckAsync(cmd+1, sn, new StartGameS2C { Room = r });
                    Game.ScheduleBotPreselectAfterOpen();
                    TrackStage(Environment.TickCount64);
                    using (ExecutionContext.SuppressFlow()) _ = WatchRoomAsync();
                    return;
                case CmdIds.SyncRoomC2S:
                    await from.SendAckAsync(cmd+1, sn, new SyncRoomS2C { Room = PublicRoom() });
                    return;
                case CmdIds.SendChatC2S:
                    var sc = request.Parse(SendChatC2S.Parser);
                    if (!Game.ValidExpression(sc.ExpressionId)) { await Reject(); return; }
                    await Game.RecordRoomSpeechAsync(from.Id);
                    await SendAckAsync(cmd+1, sn, new SendChatS2C { PlayerId = from.Id, ExpressionId = sc.ExpressionId });
                    return;
                case CmdIds.RoomShortChatC2S:
                    var rsc = request.Parse(RoomShortChatC2S.Parser);
                    if (!Game.ValidShortChat(rsc.Index)) { await Reject(); return; }
                    await Game.RecordRoomSpeechAsync(from.Id);
                    await SendAckAsync(cmd+1, sn, new RoomShortChatS2C { PlayerId = from.Id, Index = rsc.Index });
                    return;
                case CmdIds.ChoiceHeroC2S2:
                    var choice = request.Parse(ChoiceHeroC2S2.Parser);
                    if (r.State != Room.Types.State.ChoiceHero || r.Box.Box[from.Id].Affirm ||
                        !configs.GetAllPlayableHeroIds().Contains(choice.HeroId) ||
                        r.Box.Box.Any(x => x.Key != from.Id && x.Value.Affirm && x.Value.HeroId == choice.HeroId))
                    { await Reject(); return; }
                    break;
                case CmdIds.AffirmHeroC2S:
                    if (r.State != Room.Types.State.ChoiceHero || r.Box.Box[from.Id].Affirm || r.Box.Box[from.Id].HeroId <= 0 ||
                        r.Box.Box.Any(x => x.Key != from.Id && x.Value.Affirm && x.Value.HeroId == r.Box.Box[from.Id].HeroId))
                    { await Reject(); return; }
                    break;
                case CmdIds.ChooseSkinC2S:
                    if (r.State is not (Room.Types.State.ChoiceHero or Room.Types.State.ChoiceSkin) || !r.Box.Box[from.Id].Affirm)
                    { await Reject(); return; }
                    break;
                case CmdIds.ApplyChangeSlotC2S:
                    if (r.State != Room.Types.State.ChoiceHero) { await Reject(); return; }
                    var apply = request.Parse(ApplyChangeSlotC2S.Parser);
                    if (!apply.IsCancel && seats.ContainsKey(apply.TargetId)) swaps[from.Id] = apply.TargetId;
                    else swaps.Remove(from.Id);
                    break;
                case CmdIds.OpsChangeSlotC2S:
                    var ops = request.Parse(OpsChangeSlotC2S.Parser);
                    if (r.State != Room.Types.State.ChoiceHero || swaps.GetValueOrDefault(ops.ApplyId) != from.Id)
                    { await Reject(); return; }
                    swaps.Remove(ops.ApplyId);
                    var other = r.Players.First(p => p.Id == ops.ApplyId);
                    if (ops.IsAgree)
                    {
                        (other.Slot,player.Slot) = (player.Slot,other.Slot);
                        other.ChangeSlot = other.Slot;
                        player.ChangeSlot = player.Slot;
                        var sorted = r.Players.OrderBy(p => p.Slot).ToArray();
                        r.Players.Clear();
                        r.Players.AddRange(sorted);
                    }
                    var result = new OpsChangeSlotS2C { IsAgree = ops.IsAgree, ApplyId = ops.ApplyId, OpsPlayerId = from.Id };
                    foreach (var p in r.Players) result.FinalSlot[p.Id] = p.Slot;
                    await SendAckAsync(cmd+1, sn, result);
                    return;
                case CmdIds.RefreshRoomStateC2S:
                    if (r.State is not (Room.Types.State.Ready1 or Room.Types.State.Running)) { await Reject(); return; }
                    break;
                case CmdIds.GetShowPlayerC2S:
                case CmdIds.GetHeroInfoC2S:
                case CmdIds.GetHeroRoundEffectC2S:
                    break;
                default:
                    int required = PromptFor(cmd);
                    if (r.State != Room.Types.State.Running || !ClientSession.RoomCommand(cmd))
                    { await Reject(); return; }
                    if (required != 0)
                    {
                        if (!prompts.TryGetValue(from.Id, out var expected) || expected.Action.Id != required)
                        { await Reject(); return; }
                        attempt.Value = new Attempt(cmd, sn, expected);
                        // 攻防掷骰可能在反击时重现。明确带旧序号的操作不能结算到新提示上。
                        if (cmd == CmdIds.BattleThrowDiceC2S || cmd == CmdIds.BattleChoiceC2S)
                        {
                            long actionSn = (cmd == CmdIds.BattleThrowDiceC2S
                                ? request.Parse(BattleThrowDiceC2S.Parser).Info?.Sn
                                : request.Parse(BattleChoiceC2S.Parser).Info?.Sn) ?? 0;
                            if (actionSn != 0 && actionSn != expected.Action.Sn)
                            {
                                IMessage response = cmd == CmdIds.BattleThrowDiceC2S
                                    ? new BattleThrowDiceS2C { PlayerId = from.Id }
                                    : new BattleChoiceS2C { PlayerId = from.Id };
                                await RetryActionAsync(cmd + 1, sn, response);
                                return;
                            }
                        }
                    }
                    break;
            }
            int priorProgress = player.Progress;
            await from.HandleGame(request);
            if (cmd == CmdIds.RefreshRoomStateC2S && r.State == Room.Types.State.Running &&
                await Game.SnapshotMissionChoicesAsync(from.Id) is { } batch)
                await Deliver(from, CmdIds.PredictActionS2C, batch);
            if (cmd is CmdIds.ChoiceHeroC2S2 or CmdIds.AffirmHeroC2S or CmdIds.ChooseSkinC2S ||
                (cmd == CmdIds.RefreshRoomStateC2S && player.Progress > priorProgress))
            {
                TrackStage(Environment.TickCount64);
                stageActivity[from.Id] = Environment.TickCount64;
            }
            var handled = attempt.Value;
            if (handled?.Accepted == true && handled.Command != handled.Prompt.Action.Id)
                handled.Prompt.LastActivity = Environment.TickCount64;
            if (handled?.Accepted == true && handled.Command == handled.Prompt.Action.Id)
                prompts.TryRemove(new KeyValuePair<long, Prompt>(from.Id, handled.Prompt));
        }
        finally { attempt.Value = null; actor.Value = null; serial.Release(); }
    }

    internal async Task Shutdown()
    {
        await serial.WaitAsync();
        try { if (!Closed) await Leave(owner, 0); }
        finally { serial.Release(); }
    }

    async Task Leave(ClientSession player, long sn, ClientSession skip = null)
    {
        bool dissolve = player == owner || State.State is not (Room.Types.State.Wait or Room.Types.State.Finish);
        if (!dissolve && State.State == Room.Types.State.Finish) { seats.TryRemove(player.Id, out _); return; }
        var exit = new ExitRoomS2C { PlayerId = player.Id, MasterId = owner.Id, RoomId = State.Id, Dissolve = dissolve, GameFinish = dissolve && State.State == Room.Types.State.Running };
        if (sn != 0)
        {
            try { await player.SendAckAsync(CmdIds.ExitRoomS2C, sn, exit); } catch (Exception) { }
        }
        if (dissolve)
        {
            Closed = true;
            stopTimers.Cancel();
            Summary = null;
            if (node.Current == this) node.Current = null;
        }
        else
        {
            seats.TryRemove(player.Id, out _);
            State.Players.Remove(State.Players.First(p => p.Id == player.Id));
            for (int i = 0; i < State.Players.Count; i++) State.Players[i].Slot = State.Players[i].ChangeSlot = i;
            Publish();
            if (sn == 0) await Deliver(player, CmdIds.ExitRoomS2C, exit);
        }
        foreach (var p in seats.Values)
            if (p != player && p != skip) await Deliver(p, CmdIds.ExitRoomS2C, exit);
        if (dissolve)
        {
            foreach (var other in seats.Values.Where(p => p != owner)) other.Disconnect();
            seats.Clear();
            await Game.CloseSharedAsync();
        }
        else player.Disconnect();
    }

    async Task Deliver(ClientSession session, int cmd, IMessage msg)
    {
        try
        {
            if (msg is RoundStartS2C start)
            {
                var own = start.Clone();
                own.PlayerId = session.Id;
                var preview = Game.PreviewForSeat(session.Id);
                own.Gold = preview.Gold;
                own.CardNum = preview.CardNum;
                var hero = State?.Players.FirstOrDefault(p => p.Id == session.Id)?.Hero;
                if (hero != null)
                {
                    own.UseCardMaxNum = hero.UseCardMaxNum;
                    own.SkillCds.Clear();
                    own.SkillCds.Add(hero.SkillCds);
                }
                msg = own;
            }
            await session.SendPushAsync(cmd, msg);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        { session.Disconnect(); }
    }

    Task Broadcast(int id, IMessage message, ClientSession except = null) =>
        Task.WhenAll(seats.Values.Where(s => s != except).Select(s => Deliver(s, id, message)));

    public Task SendPushAsync(int cmdId, IMessage msg)
    {
        if (Closed) return Task.CompletedTask;
        if (msg is ActionStartNotifyS2C) prompts.Clear();
        if (msg is PredictActionS2C action)
        {
            foreach (var item in action.Actions)
            {
                // A reroll must not restart another seat's timeout or invalidate its in-flight reply.
                if (item.Id == CmdIds.SelectRelicC2S && prompts.TryGetValue(item.PlayerId, out var previous) &&
                    previous.Action.Id == item.Id && previous.Action.Sn == item.Sn && previous.Round == action.RoomRound) continue;
                prompts[item.PlayerId] = new Prompt(item.Clone(), action.RoomRound);
            }
            // RollGold automatically submits on receipt. Only its result belongs on every client.
            if (action.Actions.Any(a => a.Id == CmdIds.RollGoldC2S))
                return Task.WhenAll(seats.Values.Select(session =>
                {
                    var visible = action.Clone();
                    for (int i = visible.Actions.Count - 1; i >= 0; i--)
                        if (visible.Actions[i].Id == CmdIds.RollGoldC2S && visible.Actions[i].PlayerId != session.Id)
                            visible.Actions.RemoveAt(i);
                    return visible.Actions.Count == 0 ? Task.CompletedTask : Deliver(session, cmdId, visible);
                }));
        }
        return Broadcast(cmdId, msg);
    }

    public async Task RetryActionAsync(int reply, long upSn, IMessage response, PredictActionS2C prompt = null)
    {
        var from = actor.Value;
        if (from == null || Closed) return;
        // Do not publish a rejected action or another player's vote to observers.
        await from.SendAckAsync(reply, upSn, response, 1);
        var previous = attempt.Value?.Prompt;
        if (previous == null || !prompts.TryGetValue(from.Id, out var current) || previous != current) return;
        if (current.Action.Id == CmdIds.VoteC2S && prompt == null) return;
        // Allow one fresh decision window, but repeated invalid requests cannot stall the room.
        if (!current.Retried)
        {
            current.Retried = true;
            current.LastActivity = Environment.TickCount64;
        }
        await Deliver(from, CmdIds.PredictActionS2C, prompt ?? new PredictActionS2C
        {
            RoomRound = current.Round, Actions = { current.Action.Clone() }
        });
    }

    public async Task SendAckAsync(int cmdId, long upSn, IMessage msg, short err = 0)
    {
        var from = actor.Value;
        if (Closed) return;
        if (from == null || upSn == 0)
        {
            // The move handler sends a separate authoritative push after its local ACK.
            if (cmdId != CmdIds.MoveS2C) await Broadcast(cmdId, msg);
            return;
        }
        var pending = attempt.Value;
        if (pending != null && pending.Serial == upSn && pending.Command + 1 == cmdId)
            pending.Accepted = err == 0;
        await from.SendAckAsync(cmdId, upSn, msg, err);
        // Move has a second, authoritative push. Acknowledgements retain the
        // request serial only on the originating socket, even for identical serials.
        if (err == 0 && cmdId is not (CmdIds.MoveS2C or CmdIds.ChoiceHeroS2C2))
            await Broadcast(cmdId, msg, from);
    }
}
