using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using OfflineServer.Data;
using OfflineServer.Game;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Net;

/// <summary>
/// 单个客户端 TCP 会话，负责收发 35 字节头 Protobuf 帧并路由至大厅或离线房间。
/// </summary>
public sealed partial class ClientSession : GameRoom.IPushSink
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly ConfigStore _configs;
    private readonly AccountStore _accounts;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private long _sessionId;
    private long _downSn;
    private Player _currentPlayer;
    private GameRoom _room;

    public ClientSession(TcpClient tcp, ConfigStore configs, AccountStore accounts, LanNode lan = null)
    {
        _tcp = tcp;
        _tcp.NoDelay = true;
        _stream = tcp.GetStream();
        _configs = configs;
        _accounts = accounts;
        _lan = lan;
        _playerId = lan == null ? accounts.Profile.PlayerId : System.Security.Cryptography.RandomNumberGenerator.GetInt32(1000000, 2000000000);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string ep = _tcp.Client.RemoteEndPoint?.ToString() ?? "unknown";
        Console.WriteLine($"[Net] 客户端已连接: {ep}");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                NetFrame frame = await NetFrame.ReadFromStreamAsync(_stream, ct);
                if (frame == null) break;
                if (_lan == null || !await RouteLan(frame)) await DispatchAsync(frame);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Net] 会话异常 ({ep}): {ex.Message}");
        }
        finally
        {
            await CloseLan();
            _room?.DisposeRoom();
            try { _tcp.Close(); } catch { }
            Console.WriteLine($"[Net] 客户端断开连接: {ep}");
        }
    }

    public Task SendPushAsync(int cmdId, IMessage msg)
    {
        return SendFrameAsync(cmdId, 0, msg, 0);
    }

    public Task SendAckAsync(int cmdId, long upSn, IMessage msg, short err = 0)
    {
        return SendFrameAsync(cmdId, upSn, msg, err);
    }

    private async Task SendFrameAsync(int cmdId, long upSn, IMessage msg, short err)
    {
        await WriteBody(cmdId, upSn, msg?.ToByteArray() ?? Array.Empty<byte>(), err);
    }

    private async Task WriteBody(int cmdId, long upSn, byte[] body, short err)
    {
        await _writeLock.WaitAsync();
        try
        {
            long dsn = Interlocked.Increment(ref _downSn);
            var frame = new NetFrame
            {
                SessionId = _sessionId,
                CmdId = (short)cmdId,
                Ver1 = 0,
                Ver2 = 0,
                Ver3 = 0,
                UpSn = upSn,
                DownSn = dsn,
                Err = err,
                Body = body
            };
            byte[] raw = frame.Encode();
            using var limit = new CancellationTokenSource(5000);
            await _stream.WriteAsync(raw, limit.Token);
            await _stream.FlushAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task DispatchAsync(NetFrame req)
    {
        int cmd = req.CmdId;
        long upSn = req.UpSn;

        if (cmd != CmdIds.HeartbeatC2S)
        {
            Console.WriteLine($"[RPC] C2S cmd={cmd} upSn={upSn} len={req.Length}");
        }

        try
        {
            switch (cmd)
            {
                case CmdIds.ConnectC2S:
                    await HandleConnectAsync(req);
                    break;

                case CmdIds.HeartbeatC2S:
                {
                    var hb = req.Parse(HeartbeatC2S.Parser);
                    await SendAckAsync(CmdIds.HeartbeatS2C, upSn, new HeartbeatS2C
                    {
                        Client = hb.Client,
                        Server = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                    break;
                }

                case CmdIds.GetShowPlayerC2S:
                {
                    // The lobby requests the local career with an empty message. A null
                    // ShowData throws in PlayerCareer and stalls the client's entire RPC queue.
                    var requested = req.Parse(GetShowPlayerC2S.Parser).PlayerId;
                    var id = requested == 0 ? _playerId : requested;
                    var player = id == _playerId ? _currentPlayer : _room?.Room?.Players.FirstOrDefault(p => p.Id == id);
                    var info = player?.ShowPlayer;
                    var data = new ShowPlayer
                    {
                        PlayerId = id,
                        StandingPainting = info?.StandingPainting ?? 101,
                        IsShowData = info?.IsShowData ?? false,
                        IsShowFight = info?.IsShowFight ?? false,
                        PraiseNum = info?.PraiseNum ?? 0,
                        Statistics = new ShowPlayerStatistics { RoleCardCount = player?.RoleCard.Count ?? 0 }
                    };
                    await SendAckAsync(CmdIds.GetShowPlayerS2C, upSn, new GetShowPlayerS2C { ShowData = data });
                    break;
                }

                // ===== 房间列表与建房 =====
                case CmdIds.QueryRoomC2S:
                {
                    var qResp = new QueryRoomS2C();
                    if (_room?.Room != null && _room.Room.State == Room.Types.State.Wait)
                    {
                        qResp.Items.Add(new RoomShortInfo
                        {
                            Id = _room.Room.Id,
                            Name = _room.Room.Name,
                            MapId = _room.Room.MapId,
                            MasterId = _room.Room.MasterId,
                            CreateTime = _room.Room.CreateTime,
                            PlayerCount = _room.Room.Players.Count,
                            MapType = _room.Room.MapType,
                            SpeedType = _room.Room.SpeedType,
                            Difficulty = _room.Room.Difficulty,
                            UpgradePlan = _room.Room.UpgradePlan,
                            TimePlan = _room.Room.TimePlan,
                            RoomServerId = 1
                        });
                    }
                    await SendAckAsync(CmdIds.QueryRoomS2C, upSn, qResp);
                    break;
                }

                case CmdIds.CreateRoomC2S:
                {
                    // 客户端导出新配置后热加载一次，确保数据最新
                    _configs.Reload();
                    var cr = req.Parse(CreateRoomC2S.Parser);
                    _room?.DisposeRoom();
                    _room = new GameRoom(_configs, _accounts, this);
                    var room = _room.CreateRoom(cr, _accounts.BuildRoomHostPlayer());
                    await SendAckAsync(CmdIds.CreateRoomS2C, upSn, new CreateRoomS2C { Room = room });
                    break;
                }

                case CmdIds.ChangeRoomC2S:
                {
                    var ch = req.Parse(ChangeRoomC2S.Parser);
                    var room = _room?.ChangeRoom(ch);
                    if (room == null) { await SendAckAsync(CmdIds.ChangeRoomS2C, upSn, null, 1); break; }
                    await SendAckAsync(CmdIds.ChangeRoomS2C, upSn, new ChangeRoomS2C { Room = room });
                    break;
                }

                case CmdIds.RoomReadyC2S:
                {
                    var rr = req.Parse(RoomReadyC2S.Parser);
                    if (_currentPlayer != null) _currentPlayer.RoomReady = rr.IsReady;
                    await SendAckAsync(CmdIds.RoomReadyS2C, upSn, new RoomReadyS2C
                    {
                        PlayerId = _playerId,
                        IsReady = rr.IsReady
                    });
                    break;
                }

                case CmdIds.StartGameC2S:
                {
                    var sg = req.Parse(StartGameC2S.Parser);
                    var room = _room?.StartGame(sg);
                    if (room == null) { await SendAckAsync(CmdIds.StartGameS2C, upSn, null, 1); break; }
                    await SendAckAsync(CmdIds.StartGameS2C, upSn, new StartGameS2C { Room = room });
                    _room?.ScheduleBotPreselectAfterOpen();
                    break;
                }

                case CmdIds.ChoiceHeroC2S2:
                {
                    var ch = req.Parse(ChoiceHeroC2S2.Parser);
                    if (_room != null) await _room.HandleChoiceHeroAsync(upSn, ch, _playerId);
                    else await SendAckAsync(CmdIds.ChoiceHeroS2C2, upSn, new ChoiceHeroS2C2());
                    break;
                }

                case CmdIds.ApplyChangeSlotC2S:
                {
                    var acs = req.Parse(ApplyChangeSlotC2S.Parser);
                    if (_room != null) await _room.HandleApplyChangeSlotAsync(upSn, acs, _playerId);
                    else await SendAckAsync(CmdIds.ApplyChangeSlotS2C, upSn, new ApplyChangeSlotS2C());
                    break;
                }

                case CmdIds.OpsChangeSlotC2S:
                    await SendAckAsync(CmdIds.OpsChangeSlotS2C, upSn, new OpsChangeSlotS2C());
                    break;

                case CmdIds.AffirmHeroC2S:
                {
                    var ah = req.Parse(AffirmHeroC2S.Parser);
                    if (_room != null) await _room.HandleAffirmHeroAsync(upSn, ah, _playerId);
                    else await SendAckAsync(CmdIds.AffirmHeroS2C, upSn, new AffirmHeroS2C());
                    break;
                }

                case CmdIds.ChooseSkinC2S:
                {
                    var cs = req.Parse(ChooseSkinC2S.Parser);
                    if (_room != null) await _room.HandleChooseSkinAsync(upSn, cs, _playerId);
                    else await SendAckAsync(CmdIds.ChooseSkinS2C, upSn, new ChooseSkinS2C());
                    break;
                }

                case CmdIds.RefreshRoomStateC2S:
                {
                    var rrs = req.Parse(RefreshRoomStateC2S.Parser);
                    if (_room != null) await _room.HandleRefreshRoomStateAsync(upSn, rrs, _playerId);
                    else await SendAckAsync(CmdIds.RefreshRoomStateS2C, upSn, new RefreshRoomStateS2C());
                    break;
                }

                case CmdIds.SyncRoomC2S:
                {
                    await SendAckAsync(CmdIds.SyncRoomS2C, upSn, new SyncRoomS2C { Room = _room?.Room == null ? null : _room.SnapshotWithRemainingSteps() });
                    break;
                }

                case CmdIds.ExitRoomC2S:
                {
                    long rid = _room?.RoomId ?? 0;
                    _room?.DisposeRoom();
                    _room = null;
                    // 注意：玩家主动认输退出时客户端 GiveUpGame 会在 OnFinishedOnly 回调中自行执行 ExitRunningRoom(onComplete)，
                    // 若此处回 GameFinish=true，客户端 OnExitRoomS2C 会提前调用 ClearRPC() 吞掉 onComplete，导致退回大厅后新建房间无法开始游戏！
                    await SendAckAsync(CmdIds.ExitRoomS2C, upSn, new ExitRoomS2C
                    {
                        RoomId = rid,
                        MasterId = _playerId,
                        PlayerId = _playerId,
                        Dissolve = true,
                        GameFinish = false
                    });
                    break;
                }

                // ===== 对局核心操作 =====
                case CmdIds.UseEffectCardC2S:
                {
                    var uec = req.Parse(UseEffectCardC2S.Parser);
                    if (_room != null) await _room.HandleUseEffectCardAsync(upSn, uec, _playerId);
                    break;
                }

                case CmdIds.ThrowDiceC2S:
                {
                    var td = req.Parse(ThrowDiceC2S.Parser);
                    if (_room != null) await _room.HandleThrowDiceAsync(upSn, td, _playerId);
                    break;
                }

                case CmdIds.MoveC2S:
                {
                    var mv = req.Parse(MoveC2S.Parser);
                    if (_room != null) await _room.HandleMoveAsync(upSn, mv, _playerId);
                    break;
                }

                case CmdIds.AskBattleC2S:
                {
                    var ab = req.Parse(AskBattleC2S.Parser);
                    if (_room != null) await _room.HandleAskBattleAsync(upSn, ab, _playerId);
                    break;
                }

                case CmdIds.BattleUseCardC2S:
                {
                    var buc = req.Parse(BattleUseCardC2S.Parser);
                    if (_room != null) await _room.HandleBattleUseCardAsync(upSn, buc, _playerId);
                    break;
                }

                case CmdIds.BattleThrowDiceC2S:
                {
                    var btd = req.Parse(BattleThrowDiceC2S.Parser);
                    if (_room != null) await _room.HandleBattleThrowDiceAsync(upSn, btd, _playerId);
                    break;
                }

                case CmdIds.BattleChoiceC2S:
                {
                    var bc = req.Parse(BattleChoiceC2S.Parser);
                    if (_room != null) await _room.HandleBattleChoiceAsync(upSn, bc, _playerId);
                    break;
                }

                case CmdIds.ShopBuyC2S:
                {
                    var sb = req.Parse(ShopBuyC2S.Parser);
                    if (_room != null) await _room.HandleShopBuyAsync(upSn, sb, _playerId);
                    break;
                }

                case CmdIds.PVEShopBuyC2S:
                {
                    var psb = req.Parse(PVEShopBuyC2S.Parser);
                    if (_room != null) await _room.HandlePveShopBuyAsync(upSn, psb, _playerId);
                    break;
                }

                case CmdIds.ThrowDiceResultC2S:
                {
                    var tdr = req.Parse(ThrowDiceResultC2S.Parser);
                    if (_room != null) await _room.HandleThrowDiceResultAsync(upSn, tdr, _playerId);
                    break;
                }

                case CmdIds.VoteSelectC2S:
                {
                    var vote = req.Parse(VoteSelectC2S.Parser);
                    if (_room != null) await _room.HandleBranchVoteAsync(upSn, _playerId, vote.SelectId, false);
                    break;
                }
                case CmdIds.VoteC2S:
                {
                    var vote = req.Parse(VoteC2S.Parser);
                    if (_room != null) await _room.HandleBranchVoteAsync(upSn, _playerId, 0, true, vote.Info?.Sn ?? 0);
                    break;
                }

                case CmdIds.SelectRelicC2S:
                {
                    var sr = req.Parse(SelectRelicC2S.Parser);
                    if (_room != null) await _room.HandleSelectRelicAsync(upSn, sr, _playerId);
                    break;
                }

                case CmdIds.SelectCardC2S:
                {
                    if (_room != null) await _room.HandleHero308DiscoverCardRawAsync(upSn, req.Body, _playerId);
                    break;
                }

                case CmdIds.RelicContendC2S:
                {
                    var rc = req.Parse(RelicContendC2S.Parser);
                    if (_room != null) await _room.HandleRelicContendAsync(upSn, rc, _playerId);
                    break;
                }

                case CmdIds.RelicContendSelectC2S:
                {
                    var rcs = req.Parse(RelicContendSelectC2S.Parser);
                    if (_room != null) await _room.HandleRelicContendSelectAsync(upSn, rcs, _playerId);
                    break;
                }

                case CmdIds.RelicContendPkEndC2S:
                {
                    var rpe = req.Parse(RelicContendPkEndC2S.Parser);
                    if (_room != null) await _room.HandleRelicContendPkEndAsync(upSn, rpe, _playerId);
                    break;
                }

                case CmdIds.BuyRelicC2S:
                {
                    var br = req.Parse(BuyRelicC2S.Parser);
                    if (_room != null) await _room.HandleBuyRelicAsync(upSn, br, _playerId);
                    break;
                }

                case CmdIds.MoveAgainC2S:
                {
                    var ma = req.Parse(MoveAgainC2S.Parser);
                    if (_room != null) await _room.HandleMoveAgainAsync(upSn, ma, _playerId);
                    break;
                }

                case CmdIds.MonsterPursuitC2S:
                {
                    var mp = req.Parse(MonsterPursuitC2S.Parser);
                    if (_room != null) await _room.HandleMonsterPursuitAsync(upSn, mp, _playerId);
                    break;
                }

                case CmdIds.PursuitC2S:
                {
                    var ps = req.Parse(PursuitC2S.Parser);
                    if (_room != null) await _room.HandlePursuitAsync(upSn, ps, _playerId);
                    break;
                }

                case CmdIds.LotteryChoiceC2S:
                {
                    var lc = req.Parse(LotteryChoiceC2S.Parser);
                    if (_room != null) await _room.HandleLotteryChoiceAsync(upSn, lc, _playerId);
                    break;
                }

                case CmdIds.TriggerEventC2S:
                {
                    var te = req.Parse(TriggerEventC2S.Parser);
                    if (_room != null) await _room.HandleTriggerEventAsync(upSn, te, _playerId);
                    break;
                }

                case CmdIds.SelectEventC2S:
                {
                    var se = req.Parse(SelectEventC2S.Parser);
                    if (_room != null) await _room.HandleSelectEventAsync(upSn, se, _playerId);
                    break;
                }

                case CmdIds.AbandonCardC2S:
                {
                    var ac = req.Parse(AbandonCardC2S.Parser);
                    if (_room != null) await _room.HandleAbandonCardAsync(upSn, ac, _playerId);
                    break;
                }

                case CmdIds.UseQuickCardC2S:
                {
                    var uq = req.Parse(UseQuickCardC2S.Parser);
                    if (_room != null) await _room.HandleUseQuickCardAsync(upSn, uq, _playerId);
                    break;
                }

                case CmdIds.BombThrowDiceC2S:
                {
                    var bt = req.Parse(BombThrowDiceC2S.Parser);
                    if (_room != null) await _room.HandleBombThrowDiceAsync(upSn, bt, _playerId);
                    break;
                }

                case CmdIds.RollGoldC2S:
                {
                    var rg = req.Parse(RollGoldC2S.Parser);
                    if (_room != null) await _room.HandleRollGoldAsync(upSn, rg, _playerId);
                    break;
                }

                case CmdIds.StopOrContinueC2S:
                {
                    var sc = req.Parse(StopOrContinueC2S.Parser);
                    if (_room != null) await _room.HandleStopOrContinueAsync(upSn, sc, _playerId);
                    break;
                }

                case CmdIds.TriggerHospitalC2S:
                {
                    var th = req.Parse(TriggerHospitalC2S.Parser);
                    if (_room != null) await _room.HandleTriggerHospitalAsync(upSn, th, _playerId);
                    break;
                }

                case CmdIds.LandChoiceTargetC2S:
                {
                    var lct = req.Parse(LandChoiceTargetC2S.Parser);
                    if (_room != null) await _room.HandleLandChoiceTargetAsync(upSn, lct, _playerId);
                    break;
                }

                case CmdIds.TriggerDestinyC2S:
                {
                    var td = req.Parse(TriggerDestinyC2S.Parser);
                    if (_room != null) await _room.HandleTriggerDestinyAsync(upSn, td, _playerId);
                    break;
                }

                case CmdIds.TriggerDivinationC2S:
                {
                    var tdv = req.Parse(TriggerDivinationC2S.Parser);
                    if (_room != null) await _room.HandleTriggerDivinationAsync(upSn, tdv, _playerId);
                    break;
                }

                case CmdIds.StartGambleC2S:
                {
                    var sg = req.Parse(StartGambleC2S.Parser);
                    if (_room != null) await _room.HandleStartGambleAsync(upSn, sg, _playerId);
                    break;
                }

                case CmdIds.GambleThrowDicC2S:
                {
                    var gt = req.Parse(GambleThrowDicC2S.Parser);
                    if (_room != null) await _room.HandleGambleThrowDiceAsync(upSn, gt, _playerId);
                    break;
                }

                case CmdIds.AskReviveTeammateC2S:
                {
                    var ar = req.Parse(AskReviveTeammateC2S.Parser);
                    if (_room != null) await _room.HandleAskReviveTeammateAsync(upSn, ar, _playerId);
                    break;
                }

                case CmdIds.SelectMechanismC2S:
                {
                    var sm = req.Parse(SelectMechanismC2S.Parser);
                    if (_room != null) await _room.HandleSelectMechanismAsync(upSn, sm, _playerId);
                    break;
                }

                case CmdIds.BuyPlantC2S:
                    if (_room != null) await _room.HandleBuyPlantAsync(upSn, req.Parse(BuyPlantC2S.Parser), _playerId);
                    break;
                case CmdIds.SelectRewardCardC2S:
                    if (_room != null) await _room.HandleSelectRewardCardAsync(upSn, req.Parse(SelectRewardCardC2S.Parser), _playerId);
                    break;
                case CmdIds.SelectPlantCardC2S:
                    if (_room != null) await _room.HandleSelectPlantCardAsync(upSn, req.Parse(SelectPlantCardC2S.Parser), _playerId);
                    break;
                case CmdIds.VendorBuyCardC2S:
                {
                    var vb = req.Parse(VendorBuyCardC2S.Parser);
                    if (_room != null) await _room.HandleVendorBuyCardAsync(upSn, vb, _playerId);
                    break;
                }

                case CmdIds.GetHeroInfoC2S:
                {
                    var ghi = req.Parse(GetHeroInfoC2S.Parser);
                    var info = _room?.BuildHeroInfo(ghi.PlayerId) ?? new GetHeroInfoS2C { PlayerId = ghi.PlayerId };
                    await SendAckAsync(CmdIds.GetHeroInfoS2C, upSn, info);
                    break;
                }

                case CmdIds.GetHeroRoundEffectC2S:
                    await SendAckAsync(CmdIds.GetHeroRoundEffectS2C, upSn, _room?.PreviewForSeat(_playerId) ?? new GetHeroRoundEffectS2C());
                    break;

                case CmdIds.SendChatC2S:
                {
                    var sc = req.Parse(SendChatC2S.Parser);
                    if (_room == null || !_room.ValidExpression(sc.ExpressionId))
                    {
                        await SendAckAsync(CmdIds.SendChatS2C, upSn, null, 1);
                        break;
                    }
                    if (_room != null) await _room.RecordRoomSpeechAsync(_playerId);
                    await SendAckAsync(CmdIds.SendChatS2C, upSn, new SendChatS2C
                    {
                        PlayerId = _playerId,
                        ExpressionId = sc.ExpressionId
                    });
                    break;
                }

                case CmdIds.RoomShortChatC2S:
                {
                    var rsc = req.Parse(RoomShortChatC2S.Parser);
                    if (_room == null || !_room.ValidShortChat(rsc.Index))
                    {
                        await SendAckAsync(CmdIds.RoomShortChatS2C, upSn, null, 1);
                        break;
                    }
                    if (_room != null) await _room.RecordRoomSpeechAsync(_playerId);
                    await SendAckAsync(CmdIds.RoomShortChatS2C, upSn, new RoomShortChatS2C
                    {
                        PlayerId = _playerId,
                        Index = rsc.Index
                    });
                    break;
                }

                // ===== 大厅装扮、角色皮肤与设置保存 =====
                case CmdIds.SetFashionC2S:
                {
                    var sf = req.Parse(SetFashionC2S.Parser);
                    _accounts.UpdateFashion(sf.Plan, sf.Fashion);
                    await SendAckAsync(CmdIds.SetFashionS2C, upSn, new SetFashionS2C());
                    break;
                }

                case CmdIds.SelectFashionPlanC2S:
                {
                    var sfp = req.Parse(SelectFashionPlanC2S.Parser);
                    _accounts.SelectFashionPlan(sfp.Plan);
                    await SendAckAsync(CmdIds.SelectFashionPlanS2C, upSn, new SelectFashionPlanS2C());
                    break;
                }

                case CmdIds.RoleCardChoiceResC2S:
                {
                    var rcc = req.Parse(RoleCardChoiceResC2S.Parser);
                    _accounts.UpdateHeroSkin(rcc.DefId, rcc.ItemId);
                    await SendAckAsync(CmdIds.RoleCardChoiceResS2C, upSn, new RoleCardChoiceResS2C());
                    break;
                }

                case CmdIds.PveHeroUpLvC2S:
                {
                    var up = req.Parse(PveHeroUpLvC2S.Parser);
                    int maxLv = _configs.GetMaxPveHeroLevel();
                    if (_currentPlayer != null && _currentPlayer.RoleCard.TryGetValue(up.DefId, out var rc))
                    {
                        rc.PveStrengthen ??= new PveHeroStrengthen();
                        rc.PveStrengthen.Level = maxLv;
                        rc.PveStrengthen.Exp = 0;
                    }
                    await SendAckAsync(CmdIds.PveHeroUpLvS2C, upSn, new PveHeroUpLvS2C());
                    break;
                }

                case CmdIds.PveHeroTalentUpC2S:
                {
                    var tu = req.Parse(PveHeroTalentUpC2S.Parser);
                    if (_currentPlayer != null && _currentPlayer.RoleCard.TryGetValue(tu.RoleId, out var rc))
                    {
                        rc.PveStrengthen ??= new PveHeroStrengthen { Level = _configs.GetMaxPveHeroLevel() };
                        if (tu.TalentId > 0 && !rc.PveStrengthen.Talent.Contains(tu.TalentId))
                        {
                            rc.PveStrengthen.Talent.Add(tu.TalentId);
                        }
                    }
                    await SendAckAsync(CmdIds.PveHeroTalentUpS2C, upSn, new PveHeroTalentUpS2C());
                    break;
                }

                case CmdIds.ClientDataUploadC2S:
                {
                    var cdu = req.Parse(ClientDataUploadC2S.Parser);
                    if (cdu.Data?.SettingData != null)
                    {
                        foreach (var kv in cdu.Data.SettingData)
                        {
                            _accounts.Profile.ClientSettings[kv.Key] = kv.Value;
                        }
                        _accounts.Save();
                    }
                    await SendAckAsync(CmdIds.ClientDataUploadS2C, upSn, new ClientDataUploadS2C());
                    break;
                }

                case CmdIds.ClientHarmonyC2S:
                {
                    var ch = req.Parse(ClientHarmonyC2S.Parser);
                    await SendAckAsync(CmdIds.ClientHarmonyS2C, upSn, new ClientHarmonyS2C { IsHarmony = ch.IsHarmony });
                    break;
                }

                case CmdIds.ChangeNameC2S:
                {
                    var cn = req.Parse(ChangeNameC2S.Parser);
                    _accounts.UpdateNick(cn.Nick);
                    await SendAckAsync(CmdIds.ChangeNameS2C, upSn, new ChangeNameS2C());
                    break;
                }

                default:
                    // 兜底：对于所有未单独实现的大厅商业化/社交 C2S，回传对应的 cmd+1 空成功包，绝不阻塞客户端
                    Console.WriteLine($"[RPC Fallback] 未单独处理 cmd={cmd}，自动返回空成功包 cmd={cmd + 1}");
                    await SendFrameAsync(cmd + 1, upSn, null, 0);
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[RPC Error] 处理 cmd={cmd} 异常: {ex}");
            try { await SendFrameAsync(cmd + 1, upSn, null, 0); } catch { }
        }
    }

    private async Task HandleConnectAsync(NetFrame req)
    {
        // 热重载可能刚由客户端 OfflineMod 导出的最新配置表
        _configs.Reload();

        var conn = req.Parse(ConnectC2S.Parser);
        string nick = conn.Dev?.Nick;
        _sessionId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var account = _accounts.BuildAccountInfo(nick);
        _currentPlayer = _accounts.BuildLobbyPlayer();
        account.PlayerId = _currentPlayer.Id = _playerId;

        var resp = new ConnectS2C
        {
            CipherKey = "",
            SessionId = _sessionId,
            Account = account,
            Player = _currentPlayer,
            QueueTime = 0,
            Data = $"{{\"content\":{{\"data\":{{\"userId\":\"{account.PlayerId}\"}}}}}}",
            BanTime = 0,
            NowTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        Console.WriteLine($"[Login] 玩家登录成功: Nick={account.Nick}, PlayerId={account.PlayerId}, Auth={conn.Auth}, 已解锁角色={_currentPlayer.RoleCard.Count}, 物品={_currentPlayer.BagItems.Count}");
        await SendAckAsync(CmdIds.ConnectS2C, req.UpSn, resp);
    }
}
