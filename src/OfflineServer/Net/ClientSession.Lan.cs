using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Net;

internal record SeatRequest(long RoomId, string Password, long Id, string Nick, byte[] Fashion, string Build)
{
    public const string CurrentBuild = "1.1.30";
}

public sealed partial class ClientSession
{
    readonly LanNode _lan;
    long _playerId;
    TcpClient _uplink;
    HostedRoom _host;
    List<LanNode.Listing> _known = new();
    long _seen;

    internal long Id => _playerId;
    internal void Disconnect() => _tcp.Close();
    internal Task HandleGame(NetFrame frame) => DispatchAsync(frame);
    internal ClientSession Seat(TcpClient tcp, long id, GameRoom game) =>
        new ClientSession(tcp, _configs, _accounts) { _playerId = id, _room = game };

    internal static bool RoomCommand(int cmd) => cmd is
        CmdIds.GetShowPlayerC2S or CmdIds.ChangeRoomC2S or CmdIds.RoomReadyC2S or CmdIds.StartGameC2S or
        CmdIds.ChoiceHeroC2S2 or CmdIds.ApplyChangeSlotC2S or CmdIds.OpsChangeSlotC2S or
        CmdIds.AffirmHeroC2S or CmdIds.ChooseSkinC2S or CmdIds.RefreshRoomStateC2S or
        CmdIds.SyncRoomC2S or CmdIds.ExitRoomC2S or CmdIds.UseEffectCardC2S or
        CmdIds.ThrowDiceC2S or CmdIds.MoveC2S or CmdIds.AskBattleC2S or
        CmdIds.BattleUseCardC2S or CmdIds.BattleThrowDiceC2S or CmdIds.BattleChoiceC2S or
        CmdIds.ShopBuyC2S or CmdIds.PVEShopBuyC2S or CmdIds.ThrowDiceResultC2S or
        CmdIds.VoteSelectC2S or CmdIds.VoteC2S or CmdIds.SelectRelicC2S or
        CmdIds.SelectCardC2S or CmdIds.RelicContendC2S or CmdIds.RelicContendSelectC2S or
        CmdIds.RelicContendPkEndC2S or CmdIds.BuyRelicC2S or CmdIds.MoveAgainC2S or
        CmdIds.MonsterPursuitC2S or CmdIds.PursuitC2S or CmdIds.LotteryChoiceC2S or
        CmdIds.TriggerEventC2S or CmdIds.SelectEventC2S or CmdIds.AbandonCardC2S or
        CmdIds.UseQuickCardC2S or CmdIds.BombThrowDiceC2S or CmdIds.RollGoldC2S or
        CmdIds.StopOrContinueC2S or CmdIds.TriggerHospitalC2S or CmdIds.LandChoiceTargetC2S or
        CmdIds.TriggerDestinyC2S or CmdIds.TriggerDivinationC2S or CmdIds.StartGambleC2S or
        CmdIds.GambleThrowDicC2S or CmdIds.AskReviveTeammateC2S or CmdIds.SelectMechanismC2S or
        CmdIds.VendorBuyCardC2S or CmdIds.BuyPlantC2S or CmdIds.SelectRewardCardC2S or CmdIds.SelectPlantCardC2S or CmdIds.GetHeroInfoC2S or CmdIds.GetHeroRoundEffectC2S or
        CmdIds.SendChatC2S or CmdIds.RoomShortChatC2S or CmdIds.RoomKickPlayerC2S;

    async Task CloseLan()
    {
        Interlocked.Exchange(ref _uplink, null)?.Dispose();
        if (_host != null)
        {
            await _host.Shutdown();
            _host = null;
            _room = null;
        }
    }

    async Task<bool> RouteLan(NetFrame req)
    {
        var cmd = req.CmdId;
        try
        {
            if (_currentPlayer == null)
            {
                if (cmd is CmdIds.ConnectC2S or CmdIds.HeartbeatC2S) return false;
                throw new InvalidOperationException("Login required");
            }
            if (_host?.Closed == true) { _room = null; _host = null; }
            if (cmd is CmdIds.QueryRoomC2S or CmdIds.SearchRoomC2S or CmdIds.JoinRoomC2S or CmdIds.QuickJoinRoomC2S)
            {
                // 房主刚重建房间时，旧列表里可能只有上一个房间号。
                var join = cmd == CmdIds.JoinRoomC2S ? req.Parse(JoinRoomC2S.Parser) : null;
                if (join == null || Environment.TickCount64 - _seen > 15000 || !_known.Any(x => x.Info.Id == join.RoomId))
                {
                    _known = await _lan.Find();
                    _seen = Environment.TickCount64;
                }
                if (cmd == CmdIds.QueryRoomC2S)
                {
                    var mode = req.Parse(QueryRoomC2S.Parser).MapMod;
                    var list = new QueryRoomS2C();
                    list.Items.AddRange(_known.Select(x => x.Info).Where(x => mode == 0 || mode == x.MapType));
                    await SendAckAsync(CmdIds.QueryRoomS2C, req.UpSn, list);
                    return true;
                }
                if (cmd == CmdIds.SearchRoomC2S)
                {
                    long id = req.Parse(SearchRoomC2S.Parser).RoomId;
                    var info = _known.FirstOrDefault(x => x.Info.Id == id)?.Info;
                    if (info == null) throw new InvalidOperationException("Room not found");
                    await SendAckAsync(CmdIds.SearchRoomS2C, req.UpSn, new SearchRoomS2C
                        { RoomId = id, RoomServerId = info.RoomServerId, IsPwd = info.IsPwd });
                    return true;
                }
                if (_host?.Game.Room?.State == Room.Types.State.Finish) await CloseLan();
                if (_uplink != null || _host != null) throw new InvalidOperationException("Already in a room");
                var quick = join == null ? req.Parse(QuickJoinRoomC2S.Parser) : null;
                var target = _known.FirstOrDefault(x => join != null ? x.Info.Id == join.RoomId :
                    !x.Info.IsPwd && x.Info.PlayerCount < GameRoom.PlayerCapacity(x.Info.MapId) &&
                    (quick.MapMod == 0 || quick.MapMod == x.Info.MapType) &&
                    (quick.Difficulty.Count == 0 || quick.Difficulty.Contains(x.Info.Difficulty)));
                if (target == null) throw new InvalidOperationException("No matching room");
                await Join(target, req, join?.Pwd ?? "");
                return true;
            }
            if (cmd == CmdIds.CreateRoomC2S)
            {
                if (_uplink != null || (_host != null && _host.Game.Room.State != Room.Types.State.Finish)
                    || (_lan.Current != null && _lan.Current != _host))
                    throw new InvalidOperationException("Already in a room");
                var create = req.Parse(CreateRoomC2S.Parser);
                await CloseLan();
                _configs.Reload();
                var player = _accounts.BuildRoomHostPlayer();
                player.Id = _playerId;
                _host = new HostedRoom(_lan, this, _accounts, _configs, create, player);
                _room = _host.Game;
                await SendAckAsync(CmdIds.CreateRoomS2C, req.UpSn, new CreateRoomS2C { Room = _room.Room });
                _lan.Current = _host;
                return true;
            }
            if (!RoomCommand(cmd)) return false;
            if (cmd == CmdIds.GetShowPlayerC2S)
            {
                long targetId = req.Parse(GetShowPlayerC2S.Parser).PlayerId;
                if (_uplink == null || targetId == 0 || targetId == _playerId) return false;
            }
            var link = _uplink;
            if (link != null)
            {
                req.SessionId = req.DownSn = 0;
                using var limit = new CancellationTokenSource(5000);
                await link.GetStream().WriteAsync(req.Encode(), limit.Token);
                return true;
            }
            if (_host == null)
            {
                if (cmd == CmdIds.ExitRoomC2S) return false;
                throw new InvalidOperationException("No LAN room");
            }
            await _host.Execute(this, req);
            if (_host.Closed) { _host = null; _room = null; }
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"[LAN] cmd={cmd}: {e.Message}");
            await SendAckAsync(cmd + 1, req.UpSn, null, 1);
            return true;
        }
    }

    async Task Join(LanNode.Listing target, NetFrame request, string password)
    {
        using var limit = new CancellationTokenSource(7500);
        var link = await _lan.Dial(target, limit.Token);
        try
        {
            var avatar = _accounts.BuildRoomHostPlayer();
            var hello = new SeatRequest(target.Info.Id, password, _playerId, avatar.Nick,
                avatar.FashionPlan.FirstOrDefault()?.ToByteArray(), SeatRequest.CurrentBuild);
            var packet = new NetFrame { CmdId = request.CmdId, UpSn = request.UpSn, Body = JsonSerializer.SerializeToUtf8Bytes(hello) };
            var stream = link.GetStream();
            await stream.WriteAsync(packet.Encode(), limit.Token);
            var reply = await NetFrame.ReadFromStreamAsync(stream, limit.Token);
            if (reply == null || reply.CmdId != request.CmdId + 1 || reply.UpSn != request.UpSn)
                throw new InvalidDataException("No join response");
            if (reply.Err != 0)
            {
                link.Close();
                await WriteBody(reply.CmdId, request.UpSn, reply.Body, reply.Err);
                return;
            }
            var room = reply.CmdId == CmdIds.JoinRoomS2C ? reply.Parse(JoinRoomS2C.Parser).Room : reply.Parse(QuickJoinRoomS2C.Parser).Room;
            if (room?.Id != target.Info.Id || !room.Players.Any(p => p.Id == _playerId) || room.MasterId != target.Info.MasterId)
                throw new InvalidDataException("Unexpected seat");
            _uplink = link;
            await WriteBody(reply.CmdId, request.UpSn, reply.Body, 0);
            _ = ReceiveHost(link, room.Id);
        }
        catch { Interlocked.CompareExchange(ref _uplink, null, link); link.Dispose(); throw; }
    }

    async Task ReceiveHost(TcpClient link, long id)
    {
        bool inGame = false;
        try
        {
            while (_uplink == link)
            {
                var frame = await NetFrame.ReadFromStreamAsync(link.GetStream(), default, 4 * 1024 * 1024);
                if (frame == null || _uplink != link) break;
                if (!HostedRoom.AllowedReply(frame.CmdId)) throw new InvalidDataException("Unexpected LAN command");
                bool leaving = false;
                if (frame.CmdId == CmdIds.ExitRoomS2C && frame.Err == 0)
                {
                    var exit = frame.Parse(ExitRoomS2C.Parser);
                    leaving = exit.Dissolve || exit.PlayerId == _playerId;
                }
                if (frame.CmdId == CmdIds.RunningGameS2C) inGame = true;
                if (frame.CmdId == CmdIds.GameFinishS2C) { inGame = false; leaving = true; }
                if (leaving) Interlocked.CompareExchange(ref _uplink, null, link);
                await WriteBody(frame.CmdId, frame.UpSn, frame.Body, frame.Err);
                if (leaving) break;
            }
        }
        catch (Exception e) { Console.WriteLine("[LAN] room connection: " + e.Message); }
        finally
        {
            link.Dispose();
            if (Interlocked.CompareExchange(ref _uplink, null, link) == link)
            {
                try { await SendPushAsync(CmdIds.ExitRoomS2C, new ExitRoomS2C
                    { RoomId = id, PlayerId = _playerId, Dissolve = true, GameFinish = inGame }); } catch (IOException) { }
            }
        }
    }
}
