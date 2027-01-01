using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using OfflineServer.Data;
using OfflineServer.Protocol;
using party.model;
using party.protocol;

namespace OfflineServer.Game;

/// <summary>
/// 单个离线房间与完整对局状态机（支持局域网多人和本地 Bot）。
/// 支持：建房/改房/选人/选皮肤/加载进图 -> 回合轮转 -> 出牌 -> 掷骰 -> 选路移动 ->
/// 遭遇战攻防拼点与反击 -> 各类地块结算 -> 升星胜利与对局结算回大厅。
/// </summary>
public sealed partial class GameRoom
{
    public interface IPushSink
    {
        Task SendPushAsync(int cmdId, IMessage msg);
        Task SendAckAsync(int cmdId, long upSn, IMessage msg, short err = 0);
        // Solo has one recipient. A LAN room retries only on the originating seat.
        async Task RetryActionAsync(int reply, long upSn, IMessage response, PredictActionS2C prompt = null)
        {
            await SendAckAsync(reply, upSn, response, 1);
            if (prompt != null) await SendPushAsync(CmdIds.PredictActionS2C, prompt);
        }
    }

    private sealed class PendingAction
    {
        public long Sn;
        public int CmdId;
        public long PlayerId;
        public object Context;
    }

    private sealed class ActiveBattle
    {
        public Battle Proto;
        public Player AttackerPlayer;
        public Player DefenderPlayer;
        public bool IsFightBackPhase;
        public bool AllowCounter = true;
        public bool InCardPhase;
        public bool AttackerCardFinished;
        public bool DefenderCardFinished;
        public bool DicePhaseStarted;
        public long AttackerCardActionSn;
        public long DefenderCardActionSn;
        public int AttackerCardBonusTotal;
        public int DefenderCardBonusTotal;
        public int PowerAttackPercentBonus;
        public int PowerAttackBonusIndex = -1;
        public List<(int Index, int Percent)> PowerAttacks = new();
        public int RemainingStepsAfterBattle;
        public int ContinueFromNodeId;
        public int ContinueBackNodeId;
        public int PendingDamage;
        public bool DodgeSucceeded;
        public int PendingChainDamage;
        public long PendingChainAllyId;
        public bool PendingNeedFightBack;
    }

    private readonly ConfigStore _configs;
    private readonly AccountStore _accounts;
    private readonly IPushSink _sink;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static long _nextRoomId = 100000;
    private long _nextSn = 1000;
    private int _nextCardUid = 1;
    private long _nextBattleId = 1;

    public Room Room { get; private set; }
    private BoardMap _board;
    private PendingAction _pending;
    private ActiveBattle _battle;
    private int _currentTurnIndex;
    private int _currentMoveRemaining;
    private long? _freeMoveSeat;
    private int _currentWinStarTarget = 3;
    private readonly Dictionary<long, int> _playerKills = new();
    private readonly Dictionary<long, int> _playerDeaths = new();
    private readonly Dictionary<long, int> _playerDamage = new();
    private readonly Dictionary<long, int> _playerShopCardPrices = new();
    // A purchase can exceed the regular hand limit until the buyer finishes the turn.
    private readonly HashSet<long> _shopOverflowUntilTurnEnd = new();
    private List<int> _currentShopOffers = new();
    private readonly HashSet<int> _currentShopBought = new();
    private long _currentShopAssistPlayer;
    private CancellationTokenSource _roomCts = new();

    public long RoomId => Room?.Id ?? 0;

    public GameRoom(ConfigStore configs, AccountStore accounts, IPushSink sink)
    {
        _configs = configs;
        _accounts = accounts;
        _sink = sink;
    }

    public void DisposeRoom()
    {
        try { _roomCts.Cancel(); } catch { }
        _roomCts = new CancellationTokenSource();
        Room = null;
        _pending = null;
        _battle = null;
        ClearMovementEncountersLocked();
        ResetPveAndSkillStateLocked();
    }

    // ==================== 房间大厅阶段 ====================

    // 运动会的第 4 席由客户端配置的裁判艾米占用。她只在 Monsters 中行动。
    private static bool IsSportsMap(int mapId) => mapId is 83001 or 83002 or 83003;
    internal static int PlayerCapacity(int mapId) => IsSportsMap(mapId) ? 3 : 4;
    private static int ResolveRoomMode(int mapId, int mode) =>
        IsSportsMap(mapId) ? 12 : mode == 12 ? 4 : mode;

    public Room CreateRoom(CreateRoomC2S req, Player hostPlayer)
    {
        DisposeRoom();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int mapId = req.MapId > 0 ? req.MapId : req.Mode == 12 ? 83001 : 81003;
        int mapType = ResolveRoomMode(mapId, req.Mode > 0 ? req.Mode : 1);

        hostPlayer.Slot = 0;
        hostPlayer.ChangeSlot = 0;
        hostPlayer.RoomReady = true;
        hostPlayer.Progress = 0;

        int diff = Math.Max(0, req.Difficulty);
        int mapDiffId = _configs.GetDefaultMapDifficultyId(mapId, diff);
        bool isPve = _configs.IsPveMode(mapType);
        var diffItem = isPve ? _configs.GetMapDifficultyItem(mapId, mapDiffId, diff) : null;
        int progressLimit = isPve ? Math.Max(6, diffItem?.ProgressLimit > 0 ? diffItem.ProgressLimit : 10) : 0;
        _pveProgressLimit = progressLimit;

        int mapDataId = (_configs.Map != null && _configs.Map.InfoDict.TryGetValue(mapId, out var initMapCfg) && initMapCfg.Mids.Count > 0)
            ? initMapCfg.Mids[0]
            : mapId;
        Room = new Room
        {
            Id = _sink is OfflineServer.Net.HostedRoom ? System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000) : Interlocked.Increment(ref _nextRoomId),
            Name = string.IsNullOrWhiteSpace(req.Name) ? "星趴离线房间" : req.Name,
            Pwd = req.Pwd ?? "",
            MaxTime = req.MaxTime > 0 ? req.MaxTime : 30,
            MapId = mapId,
            MapDataId = mapDataId,
            MasterId = hostPlayer.Id,
            CreateTime = now,
            UpdateTime = now,
            State = Room.Types.State.Wait,
            Round = 0,
            UpgradePlan = req.UpgradePlan > 0 ? req.UpgradePlan : _configs.GetDefaultUpgradePlanForRoom(mapType, diff),
            TimePlan = req.TimePlan > 0 ? req.TimePlan : 1,
            MapType = mapType,
            SteamLobbyId = req.LobbyId,
            SpeedType = req.SpeedType > 0 ? req.SpeedType : 1,
            Difficulty = diff,
            MapDifficultyId = mapDiffId,
            GameProgress = 0,
            GameMaxProgress = isPve ? 1 : 0,
            SkipStory = true,
            RoomLabel = req.RoomLabel,
            RoomServerId = 1,
            Box = new HeroBarBox(),
            VictoryCondition = new VictoryCondition()
        };
        if (diffItem != null)
        {
            Room.MapEventIds.AddRange(diffItem.ProgressEvents);
        }
        Room.Players.Add(hostPlayer);

        _board = new BoardMap(_configs.GetMapTopology(mapId, 0));
        Console.WriteLine($"[Room] 创建房间 Id={Room.Id}, MapId={mapId}({_board.AssetName}), Mode={mapType}(PVE={isPve}), Diff={Room.Difficulty}, MapDiffId={Room.MapDifficultyId}, ProgressLimit={progressLimit}");
        return Room;
    }

    public Room ChangeRoom(ChangeRoomC2S req)
    {
        if (Room == null) return null;
        int nextMap = req.MapId > 0 ? req.MapId : Room.MapId;
        // 先拒绝超员换图，保留原地图、密码和准备状态。
        if (Room.Players.Count > PlayerCapacity(nextMap)) return null;
        int nextMode = ResolveRoomMode(nextMap, req.Mode > 0 ? req.Mode : Room.MapType);
        if (req.MapId > 0)
        {
            Room.MapId = req.MapId;
            Room.MapIndex = 0;
            Room.MapDataId = (_configs.Map != null && _configs.Map.InfoDict.TryGetValue(req.MapId, out var chMapCfg) && chMapCfg.Mids.Count > 0)
                ? chMapCfg.Mids[0]
                : req.MapId;
            _board = new BoardMap(_configs.GetMapTopology(req.MapId, 0));
        }
        bool modeOrDiffChanged = nextMode != Room.MapType || (req.Difficulty >= 0 && req.Difficulty != Room.Difficulty);
        Room.MapType = nextMode;
        if (req.TimePlan > 0) Room.TimePlan = req.TimePlan;
        if (req.SpeedType > 0) Room.SpeedType = req.SpeedType;
        if (req.Difficulty >= 0) Room.Difficulty = req.Difficulty;
        if (req.UpgradePlan > 0) Room.UpgradePlan = req.UpgradePlan;
        else if (modeOrDiffChanged || req.MapId > 0) Room.UpgradePlan = _configs.GetDefaultUpgradePlanForRoom(Room.MapType, Room.Difficulty);
        Room.MapDifficultyId = _configs.GetDefaultMapDifficultyId(Room.MapId, Room.Difficulty);
        if (IsPveRoom)
        {
            var diffItem = _configs.GetMapDifficultyItem(Room.MapId, Room.MapDifficultyId, Room.Difficulty);
            _pveProgressLimit = Math.Max(6, diffItem?.ProgressLimit > 0 ? diffItem.ProgressLimit : 10);
            Room.GameProgress = 0;
            Room.GameMaxProgress = 1;
            Room.MapEventIds.Clear();
            if (_configs.Map != null && _configs.Map.InfoDict.TryGetValue(Room.MapId, out var pveMapEvt) && pveMapEvt.MapeventIDs.Count > 0)
                Room.MapEventIds.AddRange(pveMapEvt.MapeventIDs.Distinct());
            if (diffItem != null)
            {
                foreach (int pe in diffItem.ProgressEvents)
                    if (!Room.MapEventIds.Contains(pe)) Room.MapEventIds.Add(pe);
            }
        }
        else
        {
            _pveProgressLimit = 0;
            Room.GameProgress = 0;
            Room.GameMaxProgress = 0;
            Room.MapEventIds.Clear();
            if (_configs.Map != null && _configs.Map.InfoDict.TryGetValue(Room.MapId, out var pvpMapEvt) && pvpMapEvt.MapeventIDs.Count > 0)
                Room.MapEventIds.AddRange(pvpMapEvt.MapeventIDs.Distinct());
        }
        Room.Pwd = req.Pwd ?? "";
        Room.SkipStory = req.SkipStory;
        Room.RoomLabel = req.RoomLabel;
        Room.UpdateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Room;
    }

    public Room StartGame(StartGameC2S req)
    {
        if (Room == null) return null;

        int maxPlayers = PlayerCapacity(Room.MapId);
        if (Room.Players.Count > maxPlayers) return null;
        Room.MapType = ResolveRoomMode(Room.MapId, Room.MapType);
        int botIdx = 1;
        while (Room.Players.Count < maxPlayers)
        {
            int slot = Room.Players.Count;
            Room.Players.Add(_accounts.BuildBotPlayer(slot, botIdx++));
        }

        // 选人前公开本局词条。仅在新局抽取，锁定英雄和加载不重抽。
        if (AcademyElection && (Room.State != Room.Types.State.ChoiceHero || Room.RoomTerms.Count == 0))
            SelectInitialRoomTermsByComposeLocked();
        Room.State = Room.Types.State.ChoiceHero;
        Room.Box = new HeroBarBox();

        // 开局选人初始所有角色 HeroId 均置为 0，避免 UIRoomHero_Com_Player.InitData 在尚未收到 HeroBarBoxChangeS2C 更新立绘前访问 null standingPainting
        for (int i = 0; i < Room.Players.Count; i++)
        {
            var p = Room.Players[i];
            p.Slot = i;
            p.ChangeSlot = i;
            p.Progress = p.IsBot ? 100 : 0;

            Room.Box.Box[p.Id] = new HeroBar
            {
                PlayerId = p.Id,
                HeroId = 0,
                Affirm = false,
                UseAdorn = 0,
                PveLevel = _configs.GetMaxPveHeroLevel(),
                PveTalentId = 0,
                AffirmedSkin = false
            };
        }

        Console.WriteLine($"[Room] 进入选人阶段 (玩家数={Room.Players.Count}, 地图={_board?.AssetName})");
        return Room;
    }

    /// <summary>
    /// 在客户端收到 StartGameS2C 打开 RoomHeroPanel 后，延时广播一次 HeroBarBoxChangeS2C，
    /// 安全触发客户端 UpdateStandingPainting 并展示 Bot 预选。
    /// </summary>
    public void ScheduleBotPreselectAfterOpen()
    {
        _ = RunDelayedAsync(450, async () =>
        {
            await _gate.WaitAsync();
            try
            {
                if (Room == null || Room.State != Room.Types.State.ChoiceHero) return;
                AssignBotHeroesLocked(affirmBots: false);
                var filtered = new HeroBarBox();
                foreach (var kv in Room.Box.Box)
                {
                    if (kv.Value.HeroId > 0)
                    {
                        filtered.Box[kv.Key] = kv.Value;
                    }
                }
                if (filtered.Box.Count > 0)
                {
                    await _sink.SendPushAsync(CmdIds.HeroBarBoxChangeS2C, new HeroBarBoxChangeS2C { Box = filtered });
                }
            }
            finally { _gate.Release(); }
        });
    }

    private void AssignBotHeroesLocked(bool affirmBots)
    {
        var allHeroes = _configs.GetAllPlayableHeroIds();
        var used = new HashSet<int>();
        foreach (var p in Room.Players.Where(x => !x.IsBot))
        {
            if (Room.Box.Box.TryGetValue(p.Id, out var hb) && hb.HeroId > 0)
            {
                used.Add(hb.HeroId);
            }
        }

        foreach (var p in Room.Players.Where(x => x.IsBot))
        {
            var bbar = Room.Box.Box[p.Id];
            if (bbar.HeroId == 0 || used.Contains(bbar.HeroId))
            {
                int pick = allHeroes.FirstOrDefault(h => !used.Contains(h));
                if (pick == 0) pick = allHeroes[0];
                bbar.HeroId = pick;
                bbar.UseAdorn = _configs.GetDefaultStandingPaintingItemId(pick);
            }
            used.Add(bbar.HeroId);
            bbar.PveLevel = IsPveRoom ? _configs.GetMaxPveHeroLevel() : 0;
            bbar.PveTalentId = IsPveRoom ? _configs.GetHeroBreakIds(bbar.HeroId).FirstOrDefault() : 0;
            if (affirmBots)
            {
                bbar.Affirm = true;
                bbar.AffirmedSkin = true;
            }
        }
    }

    public async Task HandleChoiceHeroAsync(long upSn, ChoiceHeroC2S2 req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || !Room.Box.Box.TryGetValue(playerId, out var bar))
            {
                await _sink.SendAckAsync(CmdIds.ChoiceHeroS2C2, upSn, new ChoiceHeroS2C2());
                return;
            }
            bar.HeroId = req.HeroId;
            bar.UseAdorn = req.UseAdorn == 0
                ? GetPlayerPreferredAdorn(GetPlayer(playerId), req.HeroId)
                : _accounts.VisibleSkin(req.HeroId, req.UseAdorn);
            bar.PveLevel = IsPveRoom ? Math.Max(req.PveLevel, _configs.GetMaxPveHeroLevel()) : 0;
            // 客户端 ChoiceHeroC2S2 通常不携带 PveTalentId（为 0），仅 PVE 模式装配潜能突破，严禁污染 PVP（CORE-23）
            bar.PveTalentId = !IsPveRoom
                ? 0
                : (req.PveTalentId > 0 ? req.PveTalentId : _configs.GetHeroBreakIds(req.HeroId).FirstOrDefault());
            bar.SkinPendant = _accounts.ExtendedAppearance ? req.SkinPendant : 0;

            // 若玩家所选英雄与某 Bot 预选冲突，自动为 Bot 换选其他英雄
            AssignBotHeroesLocked(affirmBots: false);

            await _sink.SendAckAsync(CmdIds.ChoiceHeroS2C2, upSn, new ChoiceHeroS2C2());
            await _sink.SendPushAsync(CmdIds.HeroBarBoxChangeS2C, new HeroBarBoxChangeS2C { Box = Room.Box });
        }
        finally { _gate.Release(); }
    }

    public async Task HandleApplyChangeSlotAsync(long upSn, ApplyChangeSlotC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            await _sink.SendAckAsync(CmdIds.ApplyChangeSlotS2C, upSn, new ApplyChangeSlotS2C
            {
                PlayerId = playerId,
                TargetId = req.TargetId,
                IsCancel = req.IsCancel
            });

            if (Room == null || req.IsCancel) return;
            var self = GetPlayer(playerId);
            var target = GetPlayer(req.TargetId);
            if (self == null || target == null || !target.IsBot) return;

            // Bot 直接同意换位，并按 Slot 升序重排 Room.Players 确保开局出手顺序严格按 1~4 号位！
            int oldSelfSlot = self.Slot;
            self.Slot = target.Slot;
            self.ChangeSlot = target.Slot;
            target.Slot = oldSelfSlot;
            target.ChangeSlot = oldSelfSlot;

            var orderedPlayers = Room.Players.OrderBy(p => p.Slot).ToList();
            Room.Players.Clear();
            Room.Players.AddRange(orderedPlayers);

            var ops = new OpsChangeSlotS2C
            {
                IsAgree = true,
                ApplyId = playerId,
                OpsPlayerId = target.Id
            };
            foreach (var p in Room.Players)
            {
                ops.FinalSlot[p.Id] = p.Slot;
            }
            await _sink.SendPushAsync(CmdIds.OpsChangeSlotS2C, ops);
        }
        finally { _gate.Release(); }
    }

    public async Task HandleAffirmHeroAsync(long upSn, AffirmHeroC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || !Room.Box.Box.TryGetValue(playerId, out var bar))
            {
                await _sink.SendAckAsync(CmdIds.AffirmHeroS2C, upSn, new AffirmHeroS2C());
                return;
            }

            var allHeroes = _configs.GetAllPlayableHeroIds();
            if (bar.HeroId == 0)
            {
                bar.HeroId = allHeroes[0];
            }
            if (bar.UseAdorn == 0)
            {
                bar.UseAdorn = GetPlayerPreferredAdorn(GetPlayer(playerId), bar.HeroId);
            }
            bar.Affirm = true;

            // 先给所有 Bot 分配与玩家不重复的英雄并锁定
            bool allLocked = Room.Players.Where(x => !x.IsBot).All(x => Room.Box.Box[x.Id].Affirm);
            AssignBotHeroesLocked(affirmBots: allLocked);

            await _sink.SendAckAsync(CmdIds.AffirmHeroS2C, upSn, new AffirmHeroS2C
            {
                HeroId = bar.HeroId,
                HasChoice = false,
                PlayerId = playerId,
                UseAdorn = bar.UseAdorn
            });

            if (!allLocked)
            {
                await _sink.SendPushAsync(CmdIds.HeroBarBoxChangeS2C, new HeroBarBoxChangeS2C { Box = Room.Box });
                return;
            }
            // 广播 Bot 选人锁定与 HeroBarBox 刷新
            await _sink.SendPushAsync(CmdIds.HeroBarBoxChangeS2C, new HeroBarBoxChangeS2C { Box = Room.Box });
            foreach (var p in Room.Players.Where(x => x.IsBot))
            {
                var bbar = Room.Box.Box[p.Id];
                await _sink.SendPushAsync(CmdIds.AffirmHeroS2C, new AffirmHeroS2C
                {
                    HeroId = bbar.HeroId,
                    HasChoice = false,
                    PlayerId = p.Id,
                    UseAdorn = bbar.UseAdorn
                });
            }

            Room.State = Room.Types.State.ChoiceSkin;
            Console.WriteLine($"[Room] 玩家锁定英雄 HeroId={bar.HeroId}({_configs.GetHeroName(bar.HeroId)})，进入皮肤确认");
        }
        finally { _gate.Release(); }
    }

    public async Task HandleChooseSkinAsync(long upSn, ChooseSkinC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || !Room.Box.Box.TryGetValue(playerId, out var bar))
            {
                await _sink.SendAckAsync(CmdIds.ChooseSkinS2C, upSn, new ChooseSkinS2C());
                return;
            }

            if (req.UseAdorn != 0)
            {
                bar.UseAdorn = _accounts.VisibleSkin(bar.HeroId, req.UseAdorn);
                if (playerId == Room.MasterId) _accounts.UpdateHeroSkin(bar.HeroId, req.UseAdorn);
            }
            if (req.SkinPendant != 0) bar.SkinPendant = _accounts.ExtendedAppearance ? req.SkinPendant : 0;
            bar.AffirmedSkin = req.Affirmed;

            await _sink.SendAckAsync(CmdIds.ChooseSkinS2C, upSn, new ChooseSkinS2C
            {
                PlayerId = playerId,
                HeroId = bar.HeroId,
                UseAdorn = bar.UseAdorn,
                Affirmed = req.Affirmed
            });
            await _sink.SendPushAsync(CmdIds.HeroBarBoxChangeS2C, new HeroBarBoxChangeS2C { Box = Room.Box });

            if (req.Affirmed && Room.State == Room.Types.State.ChoiceSkin && Room.Box.Box.Values.All(x => x.Affirm && x.AffirmedSkin))
            {
                await EnterReadyLoadingStateLockedAsync();
            }
        }
        finally { _gate.Release(); }
    }

    private async Task EnterReadyLoadingStateLockedAsync()
    {
        Room.MapIndex = 0;
        PickRoomWaveRoute();
        _board = new BoardMap(_configs.GetMapTopology(Room.MapId, Room.MapIndex));
        Room.State = Room.Types.State.Ready1;
        Room.Round = 1;
        Room.StartTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _playerKills.Clear();
        _playerDeaths.Clear();
        _playerDamage.Clear();

        // 开局前再次按 Slot 升序排列玩家列表，保证 1 号位先手、2/3/4 号位依次行动
        var sortedBySlot = Room.Players.OrderBy(p => p.Slot).ToList();
        Room.Players.Clear();
        Room.Players.AddRange(sortedBySlot);

        // 为 4 名玩家初始化真实棋盘上的 Hero 数据、出生点、初始朝向、血量攻防、初始手牌与初始星币
        for (int i = 0; i < Room.Players.Count; i++)
        {
            var p = Room.Players[i];
            var bar = Room.Box.Box[p.Id];
            var ch = _configs.Character?.InfoDict.GetValueOrDefault(bar.HeroId);
            var born = _board.GetBornNodeForSlot(p.Slot);
            var (fronts, back) = _board.GetInitialDirection(born);

            int hp = ch?.Blood > 0 ? ch.Blood : 10;
            int atk = ch?.Attack ?? 1;
            int def = ch?.Defense ?? 1;

            var pveStrengthen = BuildHeroPveStrengthen(bar);
            int pveLv = IsPveRoom ? pveStrengthen.Level : 0;
            // 严格按官方 PVENurturance.bin + STRPVENurturance.bin 解析该角色专属局外养成（例：帕露南/米米/芬妮等 Lv3 为初始星币+6，阿兰娜等输出位 Lv3 为2星攻+2、开局保持 6 星币）
            var nurtProfile = IsPveRoom ? _configs.GetHeroPveNurturanceProfile(bar.HeroId, pveLv) : null;
            int initGold = _configs.InitialGold + (nurtProfile?.InitGoldBonus ?? 0);
            int initReRoll = nurtProfile?.InitReRollBonus ?? 0;
            var hero = new Hero
            {
                PlayerId = p.Id,
                HeroId = bar.HeroId,
                NodeId = born.Id,
                BeBornNodeId = born.Id,
                BackNodeId = back,
                Round = 1,
                Gold = initGold,
                Hp = hp,
                MaxHp = hp,
                Attack = atk,
                Defense = def,
                Lv = 0,
                StandingPainting = bar.UseAdorn,
                SkinPendant = bar.SkinPendant,
                TeamId = IsPveRoom ? 10 : (10 + i), // PVE 全玩家同队(10)，PVP 各自为战，怪物固定 0
                UseCardMaxNum = _configs.GetBaseUseCardMaxNum(Room.MapType), // 官方 GameMode.bin：Standard/PVE 为 1，Ultra 乱斗为 2
                CardDistance = 0, // CardDistance 为额外射程加成（初始为 0，仅在获得筹码或技能增益时增加）
                CanCounter = true,
                ReRollNum = initReRoll,
                PveHeroStrengthen = pveStrengthen
            };
            hero.FrontNodeIds.AddRange(fronts);

            // 初始化角色主动技能冷却为 0（若装备了潜能突破且有替换主动技，则同步初始化突破后技能）
            int activeSkillId = _configs.GetHeroActiveSkillId(bar.HeroId, IsPveRoom, bar.PveTalentId);
            if (activeSkillId > 0)
            {
                hero.SkillCds[activeSkillId] = 0;
            }

            // 角色开局专属被动初始化：
            if (IsPveRoom && hero.HeroId == 107 && activeSkillId == 10703)
            {
                // CORE-06: 107 恋 PVE 10703 形态开局携带鼠鼠护盾 1071101（来源 10712）及一次伤害免疫
                _turnDamageShield[p.Id] = 99;
                var b107 = CreateBuff(1071101, 0, 0, buff_source.Types.source.Skill, 10712);
                hero.Buffs[b107.UniqueId] = b107;
            }
            if (Room.MapType == 3 && hero.HeroId == 108)
            {
                // CORE-07: 108 米米激战模式应用 10850 攻防修正 (-1 / -1)
                hero.Attack = Math.Max(0, hero.Attack - 1);
                hero.Defense = Math.Max(0, hero.Defense - 1);
                var b10850 = CreateBuff(1085001, 0, 0, buff_source.Types.source.Skill, 10850);
                hero.Buffs[b10850.UniqueId] = b10850;
            }
            if (IsPveRoom && hero.HeroId == 113)
            {
                // CORE-09: 113 姬梦枫 PVE 开局自带 1 层养精蓄锐 1131201 及 +2 攻防
                hero.Attack += 2;
                hero.Defense += 2;
                var b113 = CreateBuff(1131201, 0, 1, buff_source.Types.source.Skill, 11312);
                hero.Buffs[b113.UniqueId] = b113;
            }
            if (hero.HeroId == 101)
            {
                var b101 = CreateBuff(1011101, 0, 0, buff_source.Types.source.Skill, 10111);
                hero.Buffs[b101.UniqueId] = b101;
            }
            if (hero.HeroId == 304)
            {
                var warmth = CreateBuff(IsPveRoom ? 3041201 : 3041101, 0, 0, buff_source.Types.source.Skill, IsPveRoom ? 30412 : 30411);
                hero.Buffs[warmth.UniqueId] = warmth;
            }
            // 1) 美咲(115) 装备潜能突破 11501 时挂载名刀减费被动 Buff 1151201
            if (hero.HeroId == 115 && pveStrengthen?.Talent?.Contains(11501) == true)
            {
                var b115 = CreateBuff(1151201, 0, 0, buff_source.Types.source.Skill, 11512);
                hero.Buffs[b115.UniqueId] = b115;
            }
            // 2) 主播女孩(302) 开局自带 2 层「无法承受的爱」(3021101)，KeepRound=0、Progress=2
            if (hero.HeroId == 302)
            {
                _streamerLoveStacks[p.Id] = 2;
                _loveDefensePenalty[p.Id] = Math.Min(hero.Defense, 2);
                hero.Attack += 2;
                hero.Defense -= _loveDefensePenalty[p.Id];
                var b302 = CreateBuff(3021101, 0, 2, buff_source.Types.source.Skill, 30211);
                hero.Buffs[b302.UniqueId] = b302;
            }
            // 3) 茉莉(117) 开局挂载被动「移动充能」(1171101)，KeepRound=0、Progress=0（每累计 13 点移动点数交替永久加攻/加防）
            if (hero.HeroId == 117)
            {
                _mollyMoveChargePoints[p.Id] = 0;
                _mollyChargeTriggerCount[p.Id] = 0;
                var b117 = CreateBuff(1171101, 0, 0, buff_source.Types.source.Skill, 11711);
                hero.Buffs[b117.UniqueId] = b117;
            }
            // 4) 苍鲤(130) 与真梦梓(126) 开局挂载被动（苍鲤 PVP: 1301101 / PVE: 1301201 + 1301301；真梦梓 PVE: 1261301）
            if (IsPveRoom && hero.HeroId == 121)
                AttachInitialMonsterBuffLocked(hero, 1211201, 12112);
            if (IsPveRoom && hero.HeroId == 126)
                AttachInitialMonsterBuffLocked(hero, 1261301, 12613);
            InitCangliPassivesOnMatchStartLocked(p);

            // 按官方 Global.bin 规则从当前模式公共牌池发初始手牌：2 张效果牌 + 2 张战斗牌 = 4 张（严格不含角色专属/条件卡）
            DrawCardsIntoHero(hero, _configs.InitialEffectCardCount, CardType.Effect);
            DrawCombatCardsIntoHero(hero, _configs.InitialCombatCardCount);
            if (IsPveRoom && hero.HeroId == 128)
                for (int n = 0; n < 2 && hero.Cards.Count < _configs.GetHandCardLimit(Room.MapType); n++)
                    hero.Cards.Add(CreateCardInfo(20033));

            p.Hero = hero;
            _knownHands[p.Id] = hero.Cards.Select(c => c.UniqueId).ToHashSet();
            p.Progress = p.IsBot ? 100 : 0;
            _baseMaxHpSnapshot[p.Id] = hero.MaxHp;
            _playerKills[p.Id] = 0;
            _playerDeaths[p.Id] = 0;
            _playerDamage[p.Id] = 0;
        }

        // 若为 PVE 房间，初始化开局地图任务、地图进度上限与首批怪物
        InitializeForest();
        if (!AcademyElection) Room.RoomTerms.Clear();
        _academyOpeningPending = AcademyElection;
        InitPveMissionsAndMonstersLocked();
        // 初始化隐藏模式专属规则（非对称 1v3 / 幸运星 / 异变运动会词条）
        InitSpecialModeRulesOnMatchStartLocked();
        if (AcademyElection) AttachAcademyPlayerTerms();
        // 初始化 307 二阶堂希罗 / 308 樱羽艾玛开局被动与羁绊
        InitHero307And308PassivesOnMatchStartLocked();

        Console.WriteLine($"[Room] 全员就绪！推送 RoomNotifyS2C 加载地图 {_board.AssetName} (PVE={IsPveRoom}, 怪物={Room.Monsters.Count}, 任务={Room.MapMissions.Count})，出生点: {string.Join(", ", Room.Players.Select(x => $"{x.Nick}@{x.Hero.NodeId}"))}");
        await _sink.SendPushAsync(CmdIds.RoomNotifyS2C, new RoomNotifyS2C { Room = Room });
    }

    internal GetHeroRoundEffectS2C BuildRoundAwardPreview()
    {
        if (Room == null) return new GetHeroRoundEffectS2C();
        var (gold, cards) = _configs.GetRoundDistributeReward(Room.MapType, Room.Round, Room.Difficulty);
        if (gold > 0) gold += GetRelicRoundBonusGoldAllLocked();
        return new GetHeroRoundEffectS2C { Gold = gold, CardNum = cards };
    }

    // RoundStart shows this seat's next payout. Only the configured payout rounds grant resources.
    internal GetHeroRoundEffectS2C PreviewForSeat(long id)
    {
        if (!IsPveRoom) return BuildRoundAwardPreview();
        int interval = _configs.GameMode?.InfoDict.TryGetValue(Room.MapType, out var mode) == true
            && mode.DistributeResources.Count >= 8 ? Math.Max(1, mode.DistributeResources[0]) : 3;
        int round = Math.Max(1, Room.Round);
        int next = round + (interval - round % interval) % interval;
        var (gold, cards) = _configs.GetRoundDistributeReward(Room.MapType, next, Room.Difficulty);
        return new GetHeroRoundEffectS2C
        {
            Gold = gold + GetRelicRoundBonusGoldAllLocked() + _actorSalaryStacks.GetValueOrDefault(id),
            CardNum = cards
        };
    }

    private async Task SendCoopRoundBonusesAsync(bool payGold, bool payCards)
    {
        foreach (var owner in Room.Players.Where(p => payGold && HasRelic(p, 50017)))
        {
            var fx = new List<HeroAttrEffect>();
            foreach (var p in Room.Players)
            {
                int before = p.Hero.Gold;
                p.Hero.Gold += 3;
                fx.Add(new HeroAttrEffect { PlayerId = p.Id, Gold = new HeroGoldChangeS2C
                    { PlayerId = p.Id, ChangeGold = 3, OriGold = before, CurrGold = p.Hero.Gold } });
            }
            await PushHeroAttrsLockedAsync(owner.Id, CauseOrigin.Types.source.SelectRelic, 50017, fx);
        }
        foreach (var p in Room.Players.Where(p => payCards && HasRelic(p, 50026)))
        {
            DrawCardsAllowOverflowLocked(p, 1);
            NormalizeHeroCards(p.Hero);
            await PushHeroAttrsLockedAsync(p.Id, CauseOrigin.Types.source.SelectRelic, 50026,
                new[] { BuildCardChangeEffect(p.Id, p.Hero) });
        }
    }

    public async Task HandleRefreshRoomStateAsync(long upSn, RefreshRoomStateC2S req, long playerId)
    {
        bool shouldStartBattle = false;
        await _gate.WaitAsync();
        try
        {
            if (Room == null)
            {
                await _sink.SendAckAsync(CmdIds.RefreshRoomStateS2C, upSn, new RefreshRoomStateS2C());
                return;
            }

            var p = GetPlayer(playerId);
            if (p != null) p.Progress = Math.Max(p.Progress, Math.Clamp(req.Progress, 0, 100));

            var resp = new RefreshRoomStateS2C
            {
                RoomId = Room.Id,
                PlayerId = playerId,
                Progress = p?.Progress ?? 0,
                State = Room.State
            };
            resp.PlayerIds.AddRange(Room.Players.Select(x => x.Id));
            await _sink.SendAckAsync(CmdIds.RefreshRoomStateS2C, upSn, resp);

            if (Room.State == Room.Types.State.Ready1 && p?.Progress >= 100 && Room.Players.All(x => x.Progress >= 100))
            {
                Room.State = Room.Types.State.Running;
                Room.Round = 1;
                Room.PlayerIdx = 0;
                _currentTurnIndex = 0;
                await _sink.SendPushAsync(CmdIds.RunningGameS2C, new RunningGameS2C { Room = Room });
                shouldStartBattle = true;
                Console.WriteLine($"[Battle] 加载 100%，推送 RunningGameS2C 正式开局！");
            }
            else if (Room.State == Room.Types.State.Ready1 && _sink is not OfflineServer.Net.HostedRoom)
            {
                await _sink.SendPushAsync(CmdIds.RunningGameS2C, new RunningGameS2C { Room = Room });
            }
        }
        finally { _gate.Release(); }

        if (shouldStartBattle)
        {
            // 等待客户端播完入场 Debut 动画（约 2.8 秒）后开启第 1 回合
            _ = RunDelayedAsync(2800, StartRoundAsync);
        }
    }

    // ==================== 对局核心循环 ====================

    private async Task StartRoundAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;

            var human = Room.Players.FirstOrDefault(p => !p.IsBot);
            // Count the base award and later gains against the same three-copy cap.
            _term60009CopiesThisRound.Clear();
            var preview = PreviewForSeat(human?.Id ?? Room.Players[0].Id);
            var (rewardGold, rewardCards) = _configs.GetRoundDistributeRewardForSeat(Room.MapType, Room.Round, Room.Difficulty, 0);
            if (!IsPveRoom) rewardGold = preview.Gold;
            int humanCardMax = GetPlayerUseCardMaxNum(human ?? Room.Players[0]);

            var roundStart = new RoundStartS2C
            {
                Round = Room.Round,
                Gold = preview.Gold,
                CardNum = preview.CardNum,
                PlayerId = human?.Id ?? Room.Players[0].Id,
                UseCardMaxNum = humanCardMax
            };

            // 额外星币和摸牌仅随地图的轮次奖励发放。
            OnNewRelicRoundStartLocked();
            var awardEffects = new List<HeroAttrEffect>();
            RestoreWaterCounters(awardEffects);
            _abyssStopped.Clear();
            if (!IsPveRoom && Room.Round == 1)
                foreach (var owner in Room.Players.Where(p => p.Hero?.HeroId == 129))
                    foreach (var node in _board.Nodes.Keys.Where(id => !HasAbyssAt(id, 12911)).OrderBy(_ => Random.Shared.Next()).Take(5))
                        await PlaceLandTrapLockedAsync(node, 12911, owner.Id);
            ExpireRoundChips(awardEffects);
            ExpireMonsterStatusesLocked(awardEffects);
            await UpdateShadowsLockedAsync(0, false);
            int handLimit = DealLimit(Room.MapType);
            foreach (var p in Room.Players)
            {
                var h = p.Hero;
                await ReviveWithWatchAsync(p, awardEffects);
                h.Round = Room.Round;
                h.UseCardMaxNum = GetPlayerUseCardMaxNum(p);
                foreach (var key in h.SkillCds.Keys.ToList())
                {
                    if (h.SkillCds[key] > 0) h.SkillCds[key]--;
                }
                int activeSk = GetPlayerActiveSkillId(p);
                if (activeSk > 0 && !h.SkillCds.ContainsKey(activeSk))
                {
                    h.SkillCds[activeSk] = 0;
                }
                // The current client indexes cooldowns by seat, even for duplicate heroes.
                var perPlayer = new HeroSkillCds { PlayerId = p.Id };
                perPlayer.SkillCds.Add(h.SkillCds);
                roundStart.PlayerSkillCds.Add(perPlayer);
                // Keep the legacy map for older clients.
                foreach (var kv in h.SkillCds)
                {
                    roundStart.SkillCds[kv.Key] = kv.Value;
                }
                if (rewardGold > 0)
                {
                    int ori = h.Gold;
                    int personalReward = rewardGold + _actorSalaryStacks.GetValueOrDefault(p.Id);
                    h.Gold += personalReward;
                    awardEffects.Add(new HeroAttrEffect
                    {
                        PlayerId = p.Id,
                        Gold = new HeroGoldChangeS2C { PlayerId = p.Id, ChangeGold = personalReward, OriGold = ori, CurrGold = h.Gold }
                    });
                }
                int pDrawCards = rewardCards + (!IsPveRoom && rewardCards > 0 && HasRelic(p, 50026) ? 1 : 0);
                if (pDrawCards > 0)
                {
                    if (!IsPveRoom && h.HeroId == 128)
                    {
                        DrawCardsAllowOverflowLocked(p, pDrawCards);
                        awardEffects.Add(BuildCardChangeEffect(p.Id, h));
                        QueueHandLimitCheck(p);
                    }
                    else if (h.Cards.Count < handLimit)
                    {
                        int canDraw = Math.Min(pDrawCards, handLimit - h.Cards.Count);
                        if (IsPveRoom && Room.RoomTerms.Contains(60153))
                        {
                            for (int n = 0; n < canDraw; n++) _roundRewards.Enqueue(p.Id);
                        }
                        else
                        {
                            DrawCardsIntoHero(h, canDraw, null);
                            awardEffects.Add(BuildCardChangeEffect(p.Id, h));
                        }
                    }
                }
                if (!IsPveRoom && h.HeroId == 128 && (rewardGold > 0 || rewardCards > 0))
                {
                    GrantSkillCard(p, 20010, awardEffects);
                    QueueHandLimitCheck(p);
                }
            }

            Console.WriteLine($"[Battle] === 第 {Room.Round} 回合开始 ===");
            if (IsPveRoom)
            {
                if (awardEffects.Count > 0)
                    await PushHeroAttrsLockedAsync(Room.Players[0].Id, CauseOrigin.Types.source.RoundAward, 0, awardEffects);
                await SendCoopRoundBonusesAsync(rewardGold > 0, rewardCards > 0);
            }
            await AnnounceInitialDragonPalaceCrabLockedAsync();
            await _sink.SendPushAsync(CmdIds.RoundStartS2C, roundStart);
            await ForestRoundAsync();
            await RefreshDangoAsync();
            if (!IsPveRoom && awardEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(Room.Players[0].Id, CauseOrigin.Types.source.RoundAward, 0, awardEffects);
            }

            if (await CheckVictoryLockedAsync()) return;

            // 隐藏模式轮初钩子（Mode 7 守卫补给与第 7 轮冲刺、Mode 11 幸运星轮初任务）
            await TryTriggerAsymmetricalSpeedRoundLockedAsync();
            await GrantAsymmetricalGuardRoundSupplyLockedAsync();
            await CheckLuckyStarRoundStartMissionsLockedAsync();
            await ResolveThunderCloudsOnRoundStartLockedAsync();
            if (!IsPveRoom)
            {
                await ProcessPvpMapEventsOnRoundStartLockedAsync();
                await UpdateBountyStarChosenLockedAsync();
            }
            if (Room.State == Room.Types.State.Finish) return;

            // PVE 房间每回合同步进度/任务并动态补怪
            // 学院的轮初授盾和副手先于进度波次，避免把普通首波列入首轮授盾候选。
            if (AcademyElection)
            {
                await MapRoundAsync();
                await BranchRoundStartAsync();
            }
            await MaintainPveMonstersOnRoundStartLockedAsync();
            if (Room.State == Room.Types.State.Finish) return;
            await FestivalRoundStartLockedAsync();
            if (!AcademyElection) await BranchRoundStartAsync();
            await FuseLionAsync();
            if (!AcademyElection) await MapRoundAsync();

            _currentTurnIndex = 0;
            if (await OfferRoundRewardsLockedAsync()) return;
        }
        finally { _gate.Release(); }

        await RunDelayedAsync(1500, StartCurrentPlayerTurnAsync);
    }

    private async Task StartCurrentPlayerTurnAsync()
    {
        bool isBotTurn = false;
        long turnPlayerId = 0;

        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;
            if (IsLibrary82016Room && _libPendingDeathProgressDelta > 0 && await CheckVictoryLockedAsync()) return;
            if (_currentTurnIndex >= Room.Players.Count)
            {
                // 本大回合全部玩家行动完毕：PVE 模式或 PVP 场上存在存活敌对怪物时进入怪物行动阶段
                if (IsPveRoom || Room.Monsters.Any(m => m.Hero?.Hp > 0))
                {
                    await StartMonsterPhaseLockedAsync();
                }
                else
                {
                    await BeginNextRoundLockedAsync();
                }
                return;
            }

            Room.PlayerIdx = _currentTurnIndex;
            var player = Room.Players[_currentTurnIndex];
            var hero = player.Hero;
            turnPlayerId = player.Id;
            isBotTurn = player.IsBot;
            _shopOpenedBySkill = false;
            _turnCardUsedCount[player.Id] = 0;
            hero.UseCardMaxNum = GetPlayerUseCardMaxNum(player);


            // 处理医院格留院观察停回合（Hospital 5093）
            if (hero.Hp > 0 && _hospitalSkipTurns.TryGetValue(player.Id, out int hospSkip) && hospSkip > 0)
            {
                if (hospSkip <= 1) _hospitalSkipTurns.Remove(player.Id);
                else _hospitalSkipTurns[player.Id] = hospSkip - 1;
                Console.WriteLine($"[Land/Hospital] {player.Nick} 正在住院修养，跳过本回合行动");
                await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C, new ActionStartNotifyS2C
                {
                    PlayerId = player.Id,
                    IsDie = false,
                    IsHospital = true,
                    IsStopRound = true
                });
                _currentTurnIndex++;
                _ = RunDelayedAsync(1600, StartCurrentPlayerTurnAsync);
                return;
            }

            // 处理 307 二阶堂希罗倒地回合开始消耗 1 层原地满血复活
            if (hero.Hp <= 0)
            {
                await TryReviveHero307OnTurnStartLockedAsync(player);
            }

            // 处理阵亡复活倒计时
            if (hero.Hp <= 0)
            {
                if (hero.ReviveRoundNum > 1)
                {
                    hero.ReviveRoundNum--;
                    Console.WriteLine($"[Battle] {player.Nick} 住院复活倒计时剩余 {hero.ReviveRoundNum} 回合，跳过行动");
                    await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C, new ActionStartNotifyS2C
                    {
                        PlayerId = player.Id,
                        IsDie = true,
                        IsHospital = false,
                        IsStopRound = true
                    });
                    _currentTurnIndex++;
                    _ = RunDelayedAsync(1800, StartCurrentPlayerTurnAsync);
                    return;
                }
                else
                {
                    // 与官服一致：倒地原地满血复活，保留当前格子与朝向，避免服务端改回保障点导致客户端模型漂移
                    hero.ReviveRoundNum = 0;
                    int oriHp = hero.Hp;
                    hero.Hp = hero.MaxHp;
                    if (_board.GetNode(hero.NodeId) == null)
                    {
                        var born = _board.GetNode(hero.BeBornNodeId) ?? _board.GetBornNodeForSlot(player.Slot);
                        if (born != null)
                        {
                            var (fronts, back) = _board.GetInitialDirection(born);
                            hero.NodeId = born.Id;
                            hero.BackNodeId = back;
                            hero.FrontNodeIds.Clear();
                            hero.FrontNodeIds.AddRange(fronts);
                        }
                    }
                    await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 0, new[]
                    {
                        new HeroAttrEffect
                        {
                            PlayerId = player.Id,
                            Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = hero.MaxHp - oriHp, OriHp = oriHp, CurrHp = hero.Hp, RealChangeHp = hero.MaxHp - oriHp, RealHp = hero.Hp, MaxHp = hero.MaxHp }
                        }
                    });
                }
            }

            Console.WriteLine($"[Battle] 轮到 {player.Nick} (Id={player.Id}, IsBot={player.IsBot}, Node={hero.NodeId}, HP={hero.Hp}/{hero.MaxHp}, Gold={hero.Gold}, Star={hero.Lv})");
            await _sink.SendPushAsync(CmdIds.ActionStartNotifyS2C, new ActionStartNotifyS2C
            {
                PlayerId = player.Id,
                IsDie = false,
                IsHospital = false,
                IsStopRound = false
            });

            // 结算回合开始类层数与限时 Buff（如史莱姆赋予的治愈层数回血、以毒攻毒、过期便当、多回合攻防 Buff、全量筹码钩子）
            if (Room.RoomTerms.Contains(60004))
            {
                var t60004Fx = new List<HeroAttrEffect>();
                OnTerm60004TurnStartLocked(player, t60004Fx);
                if (t60004Fx.Count > 0)
                    await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.RoomTerms, 60004, t60004Fx);
            }
            await ProcessTurnStartBuffsLockedAsync(player);
            await FlushGardenEggPickupsLockedAsync();
            if (await CheckVictoryLockedAsync()) return;
            if (hero.Hp <= 0)
            {
                // 若在回合开始阶段被过期便当或传递炸弹击倒，直接跳过本回合行动
                _currentTurnIndex++;
                _ = RunDelayedAsync(1500, StartCurrentPlayerTurnAsync);
                return;
            }

            if (_loopReady.Remove(player.Id))
            {
                if (isBotTurn)
                {
                    int picked = ChooseBotRelic(player, DrawRelicOffers(player, 3, CurrentRelicTier(player), false, null));
                    if (picked > 0) await GrantAndApplyRelicLockedAsync(player, picked);
                }
                else
                {
                    _loopSelection = player.Id;
                    if (await PushRelicSelectionPromptLockedAsync(player)) return;
                    _loopSelection = null;
                }
            }
            if (!isBotTurn) await PromptAfterTurnEffectsAsync(player);
        }
        finally { _gate.Release(); }

        if (isBotTurn)
        {
            _ = RunDelayedAsync(1200, () => ExecuteBotTurnAsync(turnPlayerId));
        }
    }

    private async Task PromptUseEffectCardLockedAsync(Player player, List<int> usableCardIds, bool canUseSkill)
    {
        long sn = NextSn();
        var data = new UseEffectCardC2S { NotMove = false, NotUseSkill = !canUseSkill };
        data.CanUseCardIds.AddRange(usableCardIds);
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.UseEffectCardC2S, PlayerId = player.Id };

        // 客户端收到 5055 后会把 playerAction 设为 CARD，NotUseSkill=false 时右下角「发动技能」按钮高亮可用；
        // 玩家若直接点移动骰子按钮，客户端会发 UseEffectCardC2S(CardId=0) 再由服务端无缝衔接到 5021 掷骰。
        await PushPredictActionLockedAsync(CmdIds.UseEffectCardC2S, player.Id, sn, data);
    }

    private async Task PromptThrowDiceLockedAsync(Player player, bool moveNow = false)
    {
        long sn = NextSn();
        var data = new ThrowDiceC2S { IsNoOper = false, IsMoveNow = moveNow };
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.ThrowDiceC2S, PlayerId = player.Id };
        await PushPredictActionLockedAsync(CmdIds.ThrowDiceC2S, player.Id, sn, data);
    }

    private async Task PromptMoveDirectionLockedAsync(Player player)
    {
        long sn = NextSn();
        var exits = _board.GetForwardCandidates(player.Hero.NodeId, player.Hero.BackNodeId);
        var data = new MoveC2S
        {
            ForceDir = _freeMoveSeat == player.Id,
            Direction = NextDirectionHint(player, exits, exits.Count > 1, _freeMoveSeat == player.Id)
        };
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.MoveC2S, PlayerId = player.Id };
        await PushPredictActionLockedAsync(CmdIds.MoveC2S, player.Id, sn, data);
    }

    // ==================== 人类操作处理 ====================

    // 选牌等操作会再次进入同一出牌阶段。只核对明确回传的序号，兼容旧客户端和超时代操作。
    private bool IsStaleTurnPrompt(int cmd, long playerId, long? sn) =>
        sn.HasValue && sn.Value != 0 && _pending?.CmdId == cmd &&
        _pending.PlayerId == playerId && sn.Value != _pending.Sn;

    public async Task HandleUseEffectCardAsync(long upSn, UseEffectCardC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.UseEffectCardS2C, upSn, new UseEffectCardS2C { PlayerId = playerId });
                return;
            }
            var player = GetPlayer(playerId);
            var hero = player?.Hero;
            if (hero == null) return;

            if (IsStaleTurnPrompt(CmdIds.UseEffectCardC2S, playerId, req.Info?.Sn) || IsHeldOnlyCard(req.CardId))
            {
                await _sink.RetryActionAsync(CmdIds.UseEffectCardS2C, upSn, new UseEffectCardS2C { PlayerId = player.Id });
                return;
            }

            // 主动技能释放分支
            if (req.UseSkill)
            {
                if (!AcceptActiveRequest(player, req))
                {
                    var rejected = new UseEffectCardS2C { PlayerId = player.Id };
                    foreach (var kv in hero.SkillCds) rejected.SkillCds[kv.Key] = kv.Value;
                    PredictActionS2C retry = null;
                    if (_pending?.CmdId == CmdIds.UseEffectCardC2S && _pending.PlayerId == playerId)
                    {
                        var choices = new UseEffectCardC2S { NotUseSkill = !CanUseActiveSkill(player) };
                        if (_turnCardUsedCount.GetValueOrDefault(playerId) < hero.UseCardMaxNum)
                            choices.CanUseCardIds.AddRange(GetUsableEffectCardIds(hero));
                        retry = BuildPrompt(CmdIds.UseEffectCardC2S, playerId, _pending.Sn, choices);
                    }
                    await _sink.RetryActionAsync(CmdIds.UseEffectCardS2C, upSn, rejected, retry);
                    return;
                }
                bool tookOver = await ResolveActiveSkillLockedAsync(player, req, upSn);
                if (tookOver) return;

                await PromptCardsOrDiceLockedAsync(player, afterSkill: true, checkSkill: false);
                return;
            }

            // Reject stale input before consuming cards or triggering any on-play hooks.
            if (_battle != null || _inMonsterPhase || hero.Hp <= 0 ||
                _currentTurnIndex < 0 || _currentTurnIndex >= Room.Players.Count || Room.Players[_currentTurnIndex].Id != player.Id ||
                (req.CardId != 0 && (_turnCardUsedCount.GetValueOrDefault(player.Id) >= hero.UseCardMaxNum ||
                    !GetUsableEffectCardIds(hero).Contains(req.CardId))))
            {
                await _sink.RetryActionAsync(CmdIds.UseEffectCardS2C, upSn, new UseEffectCardS2C { PlayerId = player.Id });
                return;
            }
            if (!ValidateSpecialCardTarget(player, req))
            {
                await _sink.RetryActionAsync(CmdIds.UseEffectCardS2C, upSn, new UseEffectCardS2C { PlayerId = player.Id });
                return;
            }
            // 预判目标是否持有反制牌（20003/20015/20017），以在 UseEffectCardS2C 中同步 EnterReverse
            long preTargetId = req.TargetIds.FirstOrDefault();
            var preTarget = preTargetId > 0 ? GetActor(preTargetId) : null;
            bool willEnterReverse = req.CardId > 0 && CanTargetCounterCardLocked(player, preTarget, req.CardId);

            var s2c = new UseEffectCardS2C
            {
                PlayerId = playerId,
                CardId = req.CardId,
                UseSkill = false,
                SkillId = 0,
                EnterReverse = willEnterReverse
            };
            s2c.TargetIds.AddRange(req.TargetIds);
            s2c.TargetNodeIds.AddRange(req.TargetNodeIds);

            await _sink.SendAckAsync(CmdIds.UseEffectCardS2C, upSn, s2c);

            // 若玩家选择不出牌（CardId == 0），直接设置 IsMoveNow=true 让客户端顺滑自动掷骰子，无需再点第二下
            if (req.CardId == 0)
            {
                await PromptThrowDiceLockedAsync(player, moveNow: true);
                return;
            }

            int newUsed = _turnCardUsedCount.GetValueOrDefault(player.Id) + 1;
            _turnCardUsedCount[player.Id] = newUsed;

            // 执行全部官方公共/专属/建筑效果卡结算；返回 true 表示需等待客户端二次交互（反制牌/遥控骰子/超上限弃牌/远程开战）
            bool waitingFollowup = await ResolveEffectCardLockedAsync(player, req, skipQuickCardCheck: false, alreadySentEnterReverse: willEnterReverse);
            if (Room == null || Room.State != Room.Types.State.Running) return;

            if (waitingFollowup)
            {
                return;
            }

            await PromptPostEffectCardNextActionLockedAsync(player);
        }
        finally { _gate.Release(); }
    }

    private Task<bool> ResolveEffectCardLockedAsync(
        Player caster,
        UseEffectCardC2S req,
        bool skipQuickCardCheck = false,
        bool alreadySentEnterReverse = false) =>
        ResolveCardInstanceAsync(caster, req, skipQuickCardCheck, alreadySentEnterReverse, null, null);

    private async Task<bool> ResolveCardInstanceAsync(Player caster, UseEffectCardC2S req,
        bool skipQuickCardCheck, bool alreadySentEnterReverse, CardInfo cardItem, int? originalCount)
    {
        var hero = caster.Hero;
        var effects = new List<HeroAttrEffect>();
        // 同时拦截跳过普通出牌提示的内部调用，禁止打出持有生效牌
        if (IsHeldOnlyCard(req.CardId)) return false;
        if (IsPveRoom && ChecksCardRange(req.CardId) && !ValidRangedCardTarget(caster, req)) return false;
        if (!skipQuickCardCheck && !IsPveRoom && ChecksPvpCardRange(req.CardId) && !ValidPvpRangedCardTarget(caster, req)) return false;
        if (!skipQuickCardCheck && !IsPveRoom && !ValidatePvpSpecialCardTargetLocked(caster, req)) return false;
        if (!skipQuickCardCheck && IsTrapRangeCard(req.CardId) && !ValidTrapCardTarget(caster, req)) return false;
        if (IsPveRoom && (req.CardId is 21008 or 21020 or 21034) && !ValidCoopTransport(caster, req))
            return false;
        // Validate again before payment, including replays and delayed card continuations.
        if (Room.MapId == 82017 && req.CardId is >= 21026 and <= 21031 &&
            !ValidateSpecialCardTarget(caster, req)) return false;
        // An invalid transfer must not consume a card or fall back to the caster.
        if (req.CardId == Lib82016CardCrimeSuspect &&
            (!ValidateSpecialCardTarget(caster, req) ||
             (!skipQuickCardCheck && !hero.Cards.Any(c => c.CardId == req.CardId))))
            return false;
        var priorHands = RememberHands(caster);
        int preHandCount = originalCount ?? hero.Cards.Count;
        if (!skipQuickCardCheck)
        {
            // 仅首次出牌时扣除手牌（反制放行/反弹回调复用原已扣除的手牌，不重复扣第二张）
            cardItem = hero.Cards.FirstOrDefault(c => c.CardId == req.CardId);
            if (cardItem != null) hero.Cards.Remove(cardItem);
            // The client derives animation targets from EffectDatas. Consuming the
            // card is a separate, neutral update, even if a counter cancels the hit.
            await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.Unknown, 0, new[]
            {
                BuildCardChangeEffect(caster.Id, hero),
                new HeroAttrEffect
                {
                    PlayerId = caster.Id,
                    UseCardNum = new HeroUseCardNumChangeS2C
                    {
                        PlayerId = caster.Id,
                        UseCardNum = Math.Max(0, hero.UseCardMaxNum - _turnCardUsedCount.GetValueOrDefault(caster.Id)),
                        UseCardMaxNum = hero.UseCardMaxNum
                    }
                }
            });
        }

        var cfg = _configs.Card?.InfoDict.GetValueOrDefault(req.CardId);
        int handLimit = DealLimit(Room.MapType);
        bool waitingFollowup = false;

        long targetId = req.TargetIds.FirstOrDefault();
        if (targetId == 0) targetId = caster.Id;
        var targetPlayer = GetActor(targetId) ?? caster;
        var th = targetPlayer.Hero;
        var killedMonsters = new List<Player>();

        // 反制牌拦截窗口（20003 保护屏障 / 20015 以牙还牙 / 20017 错误的目标）
        if (!skipQuickCardCheck && await TryInterceptWithQuickCardLockedAsync(caster, targetPlayer, req, cardItem, preHandCount,
            returnToCasterTurnPrompt: !caster.IsBot, alreadySentEnterReverse: alreadySentEnterReverse))
            return true;

        // 反制放行只到达此处一次。学院普通效果牌先扣手牌，再结算词条，最后执行牌面。
        if (AcademyElection && cfg?.CardType == CardType.Effect)
            await ApplyAcademyCardTermsAsync(caster, req.CardId, preHandCount, cardItem);

        bool startQuickFight = false;
        Player quickFightMonster = null;

        void ApplyCardDamage(Player victim, int dmg)
        {
            if (victim?.Hero == null || victim.Hero.Hp <= 0 || dmg <= 0) return;
            if (victim.Id != caster.Id)
            {
                dmg += GetRelicCardDamageBonus(caster, victim);
                dmg += GetHero308CourageDamageBonusLocked(caster);
                if (!IsMonsterActor(caster) && caster.Hero.HeroId == 104)
                {
                    dmg += _komachiEffectDmgBonus.GetValueOrDefault(caster.Id, 0);
                }
            }
            if (req.CardId == 21010) dmg = 1;
            dmg = ApplyDirectDamageModsLocked(victim, dmg, effects);
            if (dmg <= 0) return;
            int ori = victim.Hero.Hp;
            int committedDamage = CommitMonsterDamage(victim, dmg, effects);
            victim.Hero.Hp = Math.Max(0, ori - committedDamage);
            int realDmg = ori - victim.Hero.Hp;
            if (victim.Id != caster.Id)
            {
                _playerDamage[caster.Id] = _playerDamage.GetValueOrDefault(caster.Id) + realDmg;
            }
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Hp = new HeroHpChangeS2C
                {
                    PlayerId = victim.Id,
                    ChangeHp = IsPveRoom ? -committedDamage : -realDmg,
                    OriHp = ori,
                    CurrHp = victim.Hero.Hp,
                    RealChangeHp = -realDmg,
                    RealHp = victim.Hero.Hp,
                    MaxHp = victim.Hero.MaxHp,
                    DamageType = 2,
                    Killer = victim.Hero.Hp == 0 ? caster.Id : 0
                }
            });
            ApplyErosion(caster, victim, effects);
            if (victim.Hero.Hp == 0)
            {
                HandleHeroKilledLocked(caster, victim, effects);
                if (IsMonsterActor(victim)) killedMonsters.Add(victim);
            }
            else if (realDmg > 0)
            {
                TryTriggerDamagedPassiveLocked(victim, effects);
            }
            if (realDmg > 0)
            {
                PropagateSoulLinkDamageLocked(victim, realDmg, effects, killedMonsters, caster.Id);
            }
        }

        void ApplyCardHeal(Player target, int amount)
        {
            if (target?.Hero == null || target.Hero.Hp <= 0 || amount <= 0) return;
            HealWithOverflowLocked(target, amount, effects);
            effects[^1].Hp.DamageType = 2;
        }

        void ApplyTimedAtkDef(Player target, int dAtk, int dDef, int keepRounds)
        {
            if (target?.Hero == null) return;
            if (!_timedStatBuffs.TryGetValue(target.Id, out var list))
            {
                list = new List<(int, int, int)>();
                _timedStatBuffs[target.Id] = list;
            }
            int actualAtk = 0;
            int actualDef = 0;
            if (dAtk != 0)
            {
                int oriAtk = target.Hero.Attack;
                int nextAtk = Math.Max(0, oriAtk + dAtk);
                actualAtk = nextAtk - oriAtk;
                target.Hero.Attack = nextAtk;
                effects.Add(new HeroAttrEffect { PlayerId = target.Id, Atk = new HeroAtkChangeS2C { PlayerId = target.Id, CurrAtk = target.Hero.Attack } });
            }
            if (dDef != 0)
            {
                int oriDef = target.Hero.Defense;
                int nextDef = Math.Max(0, oriDef + dDef);
                actualDef = nextDef - oriDef;
                target.Hero.Defense = nextDef;
                effects.Add(new HeroAttrEffect { PlayerId = target.Id, Def = new HeroDefChangeS2C { PlayerId = target.Id, CurrDef = target.Hero.Defense } });
            }
            if (actualAtk != 0 || actualDef != 0)
            {
                list.Add((actualAtk, actualDef, Math.Max(1, keepRounds)));
            }
        }

        void AttachCardVisualBuff(Player target, int buffId, int keepRound)
        {
            if (buffId <= 0 || target?.Hero == null) return;
            var buff = CreateBuff(buffId, keepRound, 1, buff_source.Types.source.Card, req.CardId);
            target.Hero.Buffs[buff.UniqueId] = buff;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Buff = new HeroBuffChangeS2C { PlayerId = target.Id, Buff = buff, Op = HeroBuffChangeS2C.Types.Oper.Insert }
            });
        }

        void TeleportActorToNode(Player target, int destNodeId)
        {
            if (target?.Hero == null) return;
            var dest = _board.GetNode(destNodeId);
            if (dest == null) return;
            target.Hero.NodeId = dest.Id;
            target.Hero.BackNodeId = -1;
            target.Hero.FrontNodeIds.Clear();
            target.Hero.FrontNodeIds.AddRange(dest.NeighborLandIds);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = target.Id,
                Place = new HeroPlaceChangeS2C { PlayerId = target.Id, Place = BuildHeroPlace(target.Hero) }
            });
        }

        // 50047 魔法箭袋：每回合一次，对已有标记的存活怪物使用效果牌时，在伤害与卡牌特效结算前先 +1 标记（含 AOE 20009/21007 溅射探测）
        List<Player> aoePreTargets = null;
        if (IsPveRoom && req.CardId == 20009)
        {
            aoePreTargets = Room.Monsters.Where(m => m.Hero != null && m.Hero.Hp > 0 && !m.Hero.NotSelect && !SkipBranchEncounter(m) && !IsProtectedScientist(m) && m.Hero.HeroId != 1050 && _board.GetDistance(hero.NodeId, m.Hero.NodeId) <= 5).ToList();
        }
        else if (IsPveRoom && req.CardId == 21007 && targetPlayer.Id != caster.Id && th != null)
        {
            aoePreTargets = Room.Monsters.Where(m => m.Hero != null && m.Hero.Hp > 0 && !m.Hero.NotSelect && !SkipBranchEncounter(m) && !IsProtectedScientist(m) && m.Hero.HeroId != 1050 && _board.GetDistance(th.NodeId, m.Hero.NodeId) <= 2).ToList();
            if (!aoePreTargets.Any(m => m.Id == targetPlayer.Id) && IsMonsterActor(targetPlayer) && targetPlayer.Hero.Hp > 0) aoePreTargets.Add(targetPlayer);
        }
        bool quiverTriggered = aoePreTargets != null
            ? TryApplyQuiverPreMarkLocked(caster, aoePreTargets, effects)
            : TryApplyQuiverPreMarkLocked(caster, targetPlayer, effects);

        // CORE-05: 小町(104) 被动「复制忍者」(10411/10412) 在有效效果牌伤害结算之前计数、复制并同步突破增伤，使第 3 张效果牌自身吃到新 +1 增伤。
        if (!IsMonsterActor(caster) && hero.HeroId == 104 && cfg?.CardType == CardType.Effect && req.CardId != 21010)
        {
            var komachiEffects = new List<HeroAttrEffect>();
            int usedEf = _komachiEffectCardCount.GetValueOrDefault(caster.Id, 0) + 1;
            _komachiEffectCardCount[caster.Id] = usedEf;
            PutHeroStatus(caster, 1041101, 10411, usedEf % 3, 0, komachiEffects);
            if (usedEf % 3 == 0)
            {
                if (hero.Cards.Count < handLimit)
                {
                    hero.Cards.Add(CreateGeneratedCard(req.CardId));
                    komachiEffects.Add(BuildCardChangeEffect(caster.Id, hero));
                }
                if (HasHeroBreak(caster, 10401))
                {
                    ReduceHeroSkillCdLocked(caster, 1, komachiEffects);
                    _komachiEffectDmgBonus[caster.Id] = _komachiEffectDmgBonus.GetValueOrDefault(caster.Id, 0) + 1;
                    if (_configs.Buff.InfoDict.ContainsKey(1041201))
                        PutHeroStatus(caster, 1041201, 10412, _komachiEffectDmgBonus[caster.Id], 0, komachiEffects);
                    SyncCardAttack(caster, komachiEffects);
                }
                Console.WriteLine($"[Passive/104] {caster.Nick} 累计使用 {usedEf} 张效果牌，复制效果牌 {req.CardId} 入手 (突破伤害加成={_komachiEffectDmgBonus.GetValueOrDefault(caster.Id, 0)})");
            }
            if (komachiEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(caster.Id, CauseOrigin.Types.source.Skill, HasHeroBreak(caster, 10401) ? 10412 : 10411, komachiEffects);
            }
        }

        // 读取官方卡牌配置的默认视觉 Buff（如 21003 加急加快 -> 3000201）
        int primaryBuffId = (cfg != null && cfg.BuffIds.Count > 0) ? cfg.BuffIds[0] : 0;

        switch (req.CardId)
        {
            case 20005: // 遥控骰子：推送 5067 ThrowDiceResultC2S 弹出 1~6 步数选择轮盘！
                if (!caster.IsBot)
                {
                    waitingFollowup = true;
                }
                else
                {
                    _turnFixedDice[caster.Id] = Random.Shared.Next(1, 7);
                }
                break;

            case 20002: // 巧克力蛋糕：恢复自身 2 点生命值（潘大猛 PVE 被动回复 5 格内其他友方 2 血，突破 +1 反击）
            case 20014: // 汉堡：恢复自身 4 点生命值（潘大猛 PVE 被动先回复其他友方 2 血、本人 4 血，突破 +1 反击且独立 MaxHp/Hp+2）
            {
                bool isBurger = req.CardId == 20014;
                bool isPvePanda = IsPveRoom && !IsMonsterActor(caster) && hero.HeroId == 110;
                if (isPvePanda)
                {
                    ApplyPandaFoodAllyHealLocked(caster, effects);
                }
                ApplyCardHeal(caster, isBurger ? 4 : 2);
                if (isPvePanda && hero.Hp > 0)
                {
                    GivePandaCounter(caster, req.CardId, effects);
                }
                break;
            }

            case 20006: // 以毒攻毒：自身立刻失去 2 点生命，回合开始恢复 3 点生命值，持续 2 回合
                ApplyCardDamage(caster, 2);
                if (hero.Hp > 0)
                {
                    _poisonHealHot.Add((caster.Id, 2, 3));
                    AttachCardVisualBuff(caster, primaryBuffId, 2);
                }
                break;

            case 20007: // 灵魂链接：指定两个角色建立伤害传导，持续 3 轮
            {
                long aId = req.TargetIds.Count >= 1 ? req.TargetIds[0] : caster.Id;
                long bId = req.TargetIds.Count >= 2 ? req.TargetIds[1] : (targetPlayer.Id != caster.Id ? targetPlayer.Id : caster.Id);
                if (aId != bId)
                {
                    var pa = GetActor(aId);
                    var pb = GetActor(bId);
                    if (pa?.Hero == null || pb?.Hero == null) break;
                    _soulLinks.Add((aId, bId, 3, AddTimedCardStatus(pa, primaryBuffId, 20007, 3, effects),
                        AddTimedCardStatus(pb, primaryBuffId, 20007, 3, effects)));
                    Console.WriteLine($"[Card/20007] 灵魂链接建立: {pa?.Nick} <-> {pb?.Nick} (3 轮)");
                }
                break;
            }

            case 20008: // 狂暴：指定角色攻击力 +3，受到伤害 +1，持续 2 回合
                ApplyTimedAtkDef(targetPlayer, +3, 0, keepRounds: 2);
                AttachCardVisualBuff(targetPlayer, primaryBuffId, 2);
                break;

            case 20009: // 自爆：对自身造成 3 点伤害，对 5 格内的敌对角色造成 5 点伤害
            {
                ApplyCardDamage(caster, 3);
                var enemies = IsPveRoom
                    ? Room.Monsters.Where(m => m.Hero != null && m.Hero.Hp > 0 && !m.Hero.NotSelect && !SkipBranchEncounter(m) && !IsProtectedScientist(m) && m.Hero.HeroId != 1050 && _board.GetDistance(hero.NodeId, m.Hero.NodeId) <= 5).ToList()
                    : Room.Players.Where(p => p.Id != caster.Id && p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId != hero.TeamId && _board.GetDistance(hero.NodeId, p.Hero.NodeId) <= 5).ToList();
                foreach (var enemy in enemies)
                {
                    ApplyCardDamage(enemy, 5);
                }
                break;
            }

            case 20004: // 钓鱼执法：指定 3 格内目标地块放置 2001 陷阱，停留的角色支付给放置者 5 星币
            {
                int trapNode = req.TargetNodeIds.FirstOrDefault();
                if (trapNode <= 0 || _board.GetNode(trapNode) == null) trapNode = hero.NodeId;
                await PlaceLandTrapLockedAsync(trapNode, 2001, caster.Id);
                break;
            }

            case 20010: // 路障：指定 10 格内目标地块放置 2100 路障，经过的角色会停止移动
            {
                int trapNode = req.TargetNodeIds.FirstOrDefault();
                if (trapNode <= 0 || _board.GetNode(trapNode) == null) trapNode = hero.NodeId;
                await PlaceLandTrapLockedAsync(trapNode, 2100, caster.Id);
                break;
            }

            case 20018: // 爆破专家：指定 3 格内目标地块放置 2002 陷阱，停留的角色受到 3 点伤害
            {
                int trapNode = req.TargetNodeIds.FirstOrDefault();
                if (trapNode <= 0 || _board.GetNode(trapNode) == null) trapNode = hero.NodeId;
                await PlaceLandTrapLockedAsync(trapNode, 2002, caster.Id);
                break;
            }

            case 20011: // 方向抉择：自由选择移动方向（清除 BackNodeId，开放所有相邻格为前进候选并允许本次自由选向）
            {
                var curNode = _board.GetNode(hero.NodeId);
                hero.BackNodeId = -1;
                hero.FrontNodeIds.Clear();
                if (curNode != null) hero.FrontNodeIds.AddRange(curNode.NeighborLandIds);
                _supportFreeRoll.Add(caster.Id);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = caster.Id,
                    Place = new HeroPlaceChangeS2C { PlayerId = caster.Id, Place = BuildHeroPlace(hero) }
                });
                break;
            }

            case 20019: // 过期便当：造成 2 点伤害，目标回合开始受到 2 点伤害持续 2 回合，移除后在脚下放 2005 陷阱（扣 3 血）
                if (targetPlayer.Id != caster.Id)
                {
                    ApplyCardDamage(targetPlayer, 2);
                    if (targetPlayer.Hero != null && targetPlayer.Hero.Hp > 0)
                    {
                        _expiredBentoDot.Add((targetPlayer.Id, 2, 2, caster.Id));
                        AttachCardVisualBuff(targetPlayer, primaryBuffId, 2);
                    }
                }
                break;

            case 20020: // 丧心病狂：自身攻击力 +5（持续 1 次攻击），下次战斗敌方无法闪避，未击倒则自己被击倒
                if (_madnessNextAttack.Add(caster.Id))
                {
                    hero.Attack += 5;
                    effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Atk = new HeroAtkChangeS2C { PlayerId = caster.Id, CurrAtk = hero.Attack } });
                    AttachCardVisualBuff(caster, primaryBuffId, 0);
                }
                break;

            case 20021: // 传递炸弹：给下一位存活角色放置炸弹
            {
                var nextPlayer = FindNextAlivePlayer(caster.Id);
                if (nextPlayer != null)
                    PassBomb(nextPlayer, new Bomb { OnwerPlayerId = caster.Id, CardId = 20021 }, effects);
                break;
            }

            case 20022: // 抢夺：指定一名敌方角色，夺取 5 星币
                if (targetPlayer.Id != caster.Id && th != null)
                {
                    int steal = Math.Min(5, th.Gold);
                    if (steal > 0)
                    {
                        int tOri = th.Gold;
                        int cOri = hero.Gold;
                        th.Gold -= steal;
                        hero.Gold += steal;
                        effects.Add(new HeroAttrEffect { PlayerId = targetPlayer.Id, Gold = new HeroGoldChangeS2C { PlayerId = targetPlayer.Id, ChangeGold = -steal, OriGold = tOri, CurrGold = th.Gold } });
                        effects.Add(new HeroAttrEffect { PlayerId = caster.Id, Gold = new HeroGoldChangeS2C { PlayerId = caster.Id, ChangeGold = steal, OriGold = cOri, CurrGold = hero.Gold } });
                    }
                }
                break;

            case 20023: // 拾荒：拾取 3 格内全部掉落的地面星币(2200)
            {
                CollectGroundCoinsInRangeLocked(caster, 3, effects, out var coinNodes);
                foreach (int cn in coinNodes)
                {
                    await BroadcastLandBuffNodeLockedAsync(cn);
                }
                break;
            }

            case 20024: // 随机传送门：传送到随机【传送】地块上
            {
                var portals = _board.PortalNodes.Where(n => n.Id != hero.NodeId).ToList();
                if (portals.Count == 0) portals = _board.PortalNodes.ToList();
                if (portals.Count > 0)
                {
                    var dest = portals[Random.Shared.Next(portals.Count)];
                    if (IsPveRoom) TransportByHeading(caster, dest.Id, effects);
                    else TeleportActorToNode(caster, dest.Id);
                }
                break;
            }

            case 21002: // 你有我有：指定一个友方角色，自身和目标各获得 1 张卡牌
            {
                var ally = (targetPlayer.Id != caster.Id && targetPlayer.Hero?.TeamId == hero.TeamId) ? targetPlayer : null;
                if (hero.Cards.Count < handLimit)
                {
                    DrawCardsIntoHero(hero, 1, null);
                    effects.Add(BuildCardChangeEffect(caster.Id, hero));
                }
                if (ally != null && ally.Hero.Cards.Count < handLimit)
                {
                    int beforeAllyCnt = ally.Hero.Cards.Count;
                    DrawCardsIntoHero(ally.Hero, 1, null);
                    effects.Add(BuildCardChangeEffect(ally.Id, ally.Hero));
                    if (ally.Hero.Cards.Count > beforeAllyCnt)
                    {
                        int drawnId = ally.Hero.Cards[ally.Hero.Cards.Count - 1].CardId;
                        OnHero308GrantedCardToOtherLocked(caster, ally, drawnId, effects);
                    }
                }
                break;
            }

            case 21003: // 加急加快：指定一个友方角色，目标移动时投掷 2 枚骰子，生效一次
            {
                var ally = (targetPlayer.Hero != null && targetPlayer.Hero.TeamId == hero.TeamId) ? targetPlayer : caster;
                SetDoubleDice(ally, false, effects);
                Console.WriteLine($"[Card/21003] 加急加快生效: {ally.Nick} 下次移动投掷 2 枚骰子");
                break;
            }

            case 21004: // 王之力：自身受到 4 点伤害，攻击力 +5，持续 3 次自身行动结束（CORE-33 CurrentAction）
                ApplyCardDamage(caster, 4);
                if (hero.Hp > 0)
                {
                    ApplyKingPowerLocked(caster, +5, 3, primaryBuffId, effects);
                }
                break;

            case 21005: // 岿然不动：自身防御力 +6，持续 2 轮
                ApplyTimedAtkDef(caster, 0, +6, keepRounds: 2);
                AttachCardVisualBuff(caster, primaryBuffId, 2);
                break;

            case 21006: // 奢华大餐：指定友方，对目标及附近 3 格内所有友方角色恢复 3 点生命值
            {
                var anchor = (targetPlayer.Hero != null && targetPlayer.Hero.TeamId == hero.TeamId) ? targetPlayer : caster;
                var allies = Room.Players.Where(p => p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId == hero.TeamId &&
                                                     _board.GetDistance(anchor.Hero.NodeId, p.Hero.NodeId) <= 3).ToList();
                foreach (var ally in allies)
                {
                    ApplyCardHeal(ally, 3);
                }
                break;
            }

            case 21007: // 定向爆破：指定 6 格内的一个怪物，对目标及附近 2 格内的所有敌方怪物造成 4 点伤害
                if (targetPlayer.Id != caster.Id && th != null)
                {
                    int centerNode = th.NodeId;
                    var targets = Room.Monsters
                        .Where(m => m.Hero != null && m.Hero.Hp > 0 && !m.Hero.NotSelect && !SkipBranchEncounter(m) && !IsProtectedScientist(m) && m.Hero.HeroId != 1050 && _board.GetDistance(centerNode, m.Hero.NodeId) <= 2)
                        .ToList();
                    if (!targets.Any(m => m.Id == targetPlayer.Id) && targetPlayer.Hero.Hp > 0) targets.Add(targetPlayer);
                    foreach (var m in targets)
                    {
                        ApplyCardDamage(m, 4);
                    }
                }
                break;

            case 21008: // 支援：指定一个其他角色，传送到目标当前的位置
                if (targetPlayer.Id != caster.Id && th != null)
                {
                    if (IsPveRoom) FollowCoopActor(caster, targetPlayer, effects, support: true);
                    else TeleportActorToNode(caster, th.NodeId);
                    Console.WriteLine($"[Card/21008] {caster.Nick} 支援传送至 {targetPlayer.Nick} 所在格子 {th.NodeId}");
                }
                break;

            case 20001: // 激光：3 点伤害
            case 20012: // 皮筋弹弓：2 点伤害
            case 20013: // 板砖：5 点伤害
            case 21001: // 轨道炮：6 点伤害
            case 21012: // 对怪激光：3 点伤害
            case 21013: // 对怪板砖：5 点伤害
            {
                int dmg = req.CardId switch
                {
                    21001 => 6,
                    20013 => 5,
                    21013 => 5,
                    20001 => 3,
                    21012 => 3,
                    20012 => 2,
                    _ => (cfg != null && cfg.Params.Count >= 3) ? Math.Clamp(Math.Abs(cfg.Params[2]), 1, 6) : 3
                };
                if (targetPlayer.Id != caster.Id)
                {
                    ApplyCardDamage(targetPlayer, dmg);
                }
                break;
            }

            default:
            {
                // 优先走 12.08 图书馆新卡引擎（21032/21033/21034），其次走 23 张专属/活动/诅咒/建筑效果牌完整引擎（20025~21031）
                if (!TryApplyLibraryEffectCardLocked(
                        caster,
                        targetPlayer,
                        req,
                        effects,
                        ApplyCardHeal,
                        TeleportActorToNode,
                        ref startQuickFight,
                        ref quickFightMonster)
                    && !TryApplySpecialEffectCardLocked(
                    caster,
                    targetPlayer,
                    req,
                    cfg,
                    effects,
                    ApplyCardDamage,
                    ApplyCardHeal,
                    TeleportActorToNode,
                    ApplyTimedAtkDef,
                    ref waitingFollowup,
                    ref startQuickFight,
                    ref quickFightMonster))
                {
                    int p0 = (cfg != null && cfg.Params.Count > 0) ? Math.Max(1, Math.Abs(cfg.Params[0])) : 2;
                    if (cfg != null && cfg.IsHostile && targetPlayer.Id != caster.Id)
                    {
                        ApplyCardDamage(targetPlayer, Math.Clamp(p0, 1, 4));
                    }
                    else if (cfg != null && (cfg.IsFriendly || cfg.IsContainSelf))
                    {
                        var friendlyTarget = (targetPlayer.Hero != null && targetPlayer.Hero.TeamId == hero.TeamId) ? targetPlayer : caster;
                        ApplyCardHeal(friendlyTarget, Math.Clamp(p0, 1, 3));
                    }
                }
                break;
            }
        }

        await FlushPendingTrapTasksLockedAsync();
        if (!AcademyElection && cfg?.CardType == CardType.Effect)
        {
            OnTerm60007EffectCardUsedLocked(caster, effects);
            OnTerm60155EffectCardUsedLocked(caster, req.CardId, preHandCount, effects, cardItem);
        }

        // Keep passive/relic rewards and secondary hits out of the original animation.
        int cardEffectCount = effects.Count;

        if (IsPveRoom && req.CardId == 21010
            && targetPlayer != null && targetPlayer.Id != caster.Id && !IsMonsterActor(targetPlayer)
            && Room.Monsters.FirstOrDefault(m => m.Hero?.Hp > 0 && HasMonsterPassive(m, 101811)) is Player officer)
        {
            int count = ++_reportsPlayed % 3;
            PutHeroStatus(officer, 10181101, 101811, count, 0, effects);
            if (count == 0)
            {
                AdjustHeroStats(officer, 1, 0, effects);
                await SpawnMonstersBatchLockedAsync(new List<(int MonsterId, int Count)> { (1021, 1) }, "101811");
            }
        }

        // 触发所有「使用效果牌后」筹码钩子（魔法秘典/白鸽羽毛/小猪存钱罐/火焰纹章等）
        if (req.CardId is 21006 or 21014 or 21015 or 21016 or 21033)
            GivePandaCounter(caster, req.CardId, effects);
        if (IsPveRoom && hero.HeroId == 122 && HasHeroBreak(caster, 12201) && req.CardId == 21001 && IsMonsterActor(targetPlayer))
            PrecisionStrike(caster, targetPlayer, effects, killedMonsters);
        if (!IsPveRoom && hero.HeroId == 109 && req.CardId is 20019 or 20014 or 20002 or 20006)
            await PlaceLandTrapLockedAsync(hero.NodeId, 2005, caster.Id);
        ApplySupportHealing(caster, effects);
        int priorRelics = hero.SelectRelics.Count;
        if (req.CardId != 21010 && req.CardId != Lib82016CardCrimeSuspect) OnRelicAfterEffectCardLocked(caster, req.CardId, cfg, targetPlayer, effects, quiverTriggered, cardItem);
        if (HasRelic(caster, 50032))
        {
            foreach (var id in effects.Where(e => e.Hp?.CurrHp < e.Hp?.OriHp).Select(e => e.PlayerId).Distinct().ToArray())
            {
                var victim = GetActor(id);
                if (victim?.Hero?.Hp > 0 && IsMonsterActor(victim)) AddMarkStacksLocked(victim, 1, effects);
            }
        }
        CheckGrantedCardsLocked(caster, priorHands, effects);

        await PushEffectCardResultLockedAsync(caster.Id, req.CardId, effects, cardEffectCount);
        if (effects.Any(e => e.BuildingChange != null))
            await UpdateSwordMissionsAsync(caster);
        if (hero.SelectRelics.Count != priorRelics) await SyncChipListAsync(caster);
        await FlushLibrary82016PendingDeathProgressLockedAsync();
        await FlushGardenEggPickupsLockedAsync();
        await FlushPendingBonniePvpInvestigationsLockedAsync();
        if (Room == null || Room.State != Room.Types.State.Running) return true;

        foreach (var km in killedMonsters)
        {
            await OnMonsterKilledInPveLockedAsync(caster, km);
        }
        if (killedMonsters.Count > 0 && await CheckVictoryLockedAsync())
        {
            return true;
        }

        if (hero.Hp <= 0)
        {
            if (await CheckVictoryLockedAsync()) return true;
            await EndCurrentTurnLockedAsync();
            return true;
        }
        // 21014/21018/21034 速战牌：21034 对人类下发 AskBattleC2S(IsPursuit=true)，其余/Bot 直接发起战斗
        if (startQuickFight && quickFightMonster != null && Room != null && Room.State == Room.Types.State.Running)
        {
            if (SpiritCard(req) == 21018)
            {
                _blueSoulAttacker = quickFightMonster.Id;
                _returnToPreMovePhaseAfterRemoteBattle = true;
                await StartFightLockedAsync(quickFightMonster, caster, allowCounter: true);
            }
            else if (req.CardId == Lib82016CardAssaultChallenge && !caster.IsBot)
            {
                _skipLandingAfterBattle = true;
                await PromptPursuitEncounterLockedAsync(caster, quickFightMonster);
            }
            else
            {
                _skipLandingAfterBattle = true;
                await StartFightLockedAsync(caster, quickFightMonster, allowCounter: true);
            }
            return true;
        }

        // 20005 遥控骰子 / 20032 命运的指引：推送 5067 ThrowDiceResultC2S，让客户端打开 1~6 步数选择轮盘！
        if (waitingFollowup && caster.IsBot && req.CardId == 20032)
        {
            _turnFixedDice[caster.Id] = Random.Shared.Next(1, 7);
            waitingFollowup = false;
        }
        if (waitingFollowup && Room != null && Room.State == Room.Types.State.Running)
        {
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.ThrowDiceResultC2S, PlayerId = caster.Id };
            await PushPredictActionLockedAsync(CmdIds.ThrowDiceResultC2S, caster.Id, sn, new ThrowDiceResultC2S { MaxPoint = 6 });
            return true;
        }

        // 若手牌因抽牌类效果超上限，弹出 5075 AbandonCard 选牌弃置
        bool canContinuePlanting = HasRelic(caster, 50094) && req.CardId is >= 21026 and <= 21031 &&
            _turnCardUsedCount.GetValueOrDefault(caster.Id) < hero.UseCardMaxNum && GetUsableEffectCardIds(hero).Count > 0;
        if (!canContinuePlanting && await TryPromptAbandonCardIfOverflowLockedAsync(caster, () => PromptPostEffectCardNextActionLockedAsync(caster)))
        {
            return true;
        }

        return false;
    }

    // PVE 移动骰独立于战斗骰、遥控骰和事件判定。双骰分别调用两次。
    private int RollMovementDie() => Random.Shared.Next(1, IsPveRoom ? 11 : 7);

    // 无可阻挡使用技能自己的六面骰。普通移动、疾走和加急加快沿用移动骰。
    private void RollDoubleMove(Player player, List<int> rolls)
    {
        bool skillDice = _lukaDice.Remove(player.Id);
        for (int i = 0; i < 2; i++)
            rolls.Add(skillDice ? Random.Shared.Next(1, 7) : RollMovementDie());
    }

    // 难度 3 官服样本拟合，200 个等概率区间对应权重 43/43/43/43/24/4。
    private static int MonsterBattleFace(int ticket) => ticket switch
    {
        < 0 or >= 200 => throw new ArgumentOutOfRangeException(nameof(ticket)),
        < 43 => 1,
        < 86 => 2,
        < 129 => 3,
        < 172 => 4,
        < 196 => 5,
        _ => 6
    };

    private int RollBattleDie(Player actor, Player opponent)
    {
        if (!IsPveRoom || !IsMonsterActor(actor)) return Random.Shared.Next(1, 7);
        if (HasMosesWeakness(actor, opponent))
            return 0;
        return MonsterBattleFace(Random.Shared.Next(200));
    }

    public async Task HandleThrowDiceAsync(long upSn, ThrowDiceC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.ThrowDiceS2C, upSn, new ThrowDiceS2C { PlayerId = playerId });
                return;
            }
            var player = GetPlayer(playerId);
            if (player?.Hero == null) return;

            if (IsStaleTurnPrompt(CmdIds.ThrowDiceC2S, playerId, req.Info?.Sn))
            {
                await _sink.RetryActionAsync(CmdIds.ThrowDiceS2C, upSn, new ThrowDiceS2C { PlayerId = playerId });
                return;
            }
            if (IsPveRoom && !CurrentWalker(player))
            {
                if (upSn != 0) await _sink.SendAckAsync(CmdIds.ThrowDiceS2C, upSn, new ThrowDiceS2C { PlayerId = playerId }, 1);
                return;
            }
            var rolls = new List<int>();
            bool isControlled = false;
            bool usedDoubleDice = false;
            bool forceDir = ConsumeFreeRoll(player);
            bool charging = _charges.TryGetValue(playerId, out var charge);
            if (charging)
            {
                rolls.Add(charge.Points);
                isControlled = true;
                _turnFixedDice.Remove(playerId);
                if (IsPveRoom) CollectChargeMonsters(player, charge);
            }
            else if (_sink is not OfflineServer.Net.HostedRoom && req.DevPoint >= 1 && req.DevPoint <= 6
                     && (!IsPveRoom || !_turnFixedDice.ContainsKey(playerId)))
            {
                rolls.Add(req.DevPoint);
            }
            else if (_turnFixedDice.Remove(playerId, out int fixedPoint))
            {
                rolls.Add(Math.Clamp(fixedPoint, 1, 6));
                isControlled = true;
                _lukaDice.Remove(playerId);
            }
            else if ((_turnDoubleDice.Remove(playerId, out bool dbl) && dbl) || _lukaDice.Contains(playerId))
            {
                RollDoubleMove(player, rolls);
                usedDoubleDice = true;
            }
            else
            {
                rolls.Add(RollMovementDie());
            }

            if (usedDoubleDice)
            {
                var buffEffects = new List<HeroAttrEffect>();
                if (RemoveBuffByIdLocked(player, 3000201, buffEffects) && buffEffects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 21003, buffEffects);
                }
            }

            int moveBonus = charging || (isControlled && IsPveRoom) ? 0 : await ConsumeMoveBonusAsync(player);
            int totalMove = Math.Max(1, rolls.Sum() + moveBonus);
            if (!player.IsBot)
            {
                ClearMovePreview();
                _freeMoveSeat = forceDir ? player.Id : null;
            }
            player.Hero.MovePoint = totalMove;
            _currentMoveRemaining = totalMove;

            var s2c = new ThrowDiceS2C
            {
                PlayerId = playerId,
                MovePoint = totalMove,
                ForceDir = forceDir,
                IsControlMovePoint = isControlled
            };
            s2c.Vals.AddRange(rolls);

            Console.WriteLine($"[Battle] {player.Nick} 掷出骰子: [{string.Join("+", rolls)}]{(moveBonus != 0 ? $" + 技能加成({moveBonus})" : "")} = {totalMove} 步");
            await _sink.SendAckAsync(CmdIds.ThrowDiceS2C, upSn, s2c);
            await GrantDiceCardsAsync(player, rolls);
            foreach (int rv in rolls) await OnLuckyStarDiceRolledLockedAsync(player, rv);
            await OnPlayerMoveDiceRolledLockedAsync(player, totalMove);

            // 客户端 RPCMsgManager 串行 await ThrowDiceS2C 动画，双骰仅留轻快缓冲即可无缝开始移动
            if (usedDoubleDice)
            {
                var pRef = player;
                _ = RunDelayedAsync(250, async () =>
                {
                    await _gate.WaitAsync();
                    try
                    {
                        if (Room == null || Room.State != Room.Types.State.Running) return;
                        await AdvanceMovementAfterDiceLockedAsync(pRef);
                    }
                    finally { _gate.Release(); }
                });
            }
            else
            {
                // 掷完骰子后推进移动（人类玩家统一先下发 MoveC2S 预期动作以驱动客户端生成蓝圈与路线预览）
                await AdvanceMovementAfterDiceLockedAsync(player);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task AdvanceMovementAfterDiceLockedAsync(Player player)
    {
        var hero = player.Hero;
        var candidates = _board.GetForwardCandidates(hero.NodeId, hero.BackNodeId);
        if (candidates.Count > 0 && !player.IsBot)
        {
            // 与官服一致：无论单出口还是分叉口，先推送 MoveC2S 预期动作驱动客户端生成蓝圈和路线预览；
            // 单出口时客户端自动确认唯一方向回传 MoveC2S，分叉口时由玩家选择方向（点击蓝圈后对应箭头会高亮/变淡提示）。
            await PromptMoveDirectionLockedAsync(player);
            return;
        }

        int nextDir = hero.NodeId;
        if (candidates.Count > 0)
        {
            if (player.IsBot)
            {
                nextDir = PickBotNextDirection(hero, candidates);
            }
            else
            {
                nextDir = candidates[0];
            }
        }

        await ExecuteMoveStepsLockedAsync(player, nextDir);
    }

    private int PickBotNextDirection(Hero hero, List<int> candidates)
    {
        // PVE 模式下 Bot 优先走向最近的存活怪物，积极协作清怪推进任务
        if (IsPveRoom)
        {
            var targetMonster = Room.Monsters
                .Where(m => m.Hero != null && m.Hero.Hp > 0)
                .OrderBy(m => _board.GetDistance(hero.NodeId, m.Hero.NodeId))
                .FirstOrDefault();
            if (targetMonster != null)
            {
                int best = _board.PickStepToward(hero.NodeId, hero.BackNodeId, targetMonster.Hero.NodeId);
                if (candidates.Contains(best)) return best;
            }
        }
        return candidates[Random.Shared.Next(candidates.Count)];
    }

    public async Task HandleMoveAsync(long upSn, MoveC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.MoveS2C, upSn, new MoveS2C { PlayerId = playerId, End = true });
                return;
            }
            var player = GetPlayer(playerId);
            if (player?.Hero == null) return;

            if ((IsPveRoom && (!CurrentWalker(player) || _currentMoveRemaining <= 0 ||
                (_pending != null && _pending.CmdId != CmdIds.MoveC2S && _pending.CmdId != CmdIds.ThrowDiceC2S))) ||
                (!IsPveRoom && _currentMoveRemaining <= 0))
            {
                if (upSn != 0) await _sink.SendAckAsync(CmdIds.MoveS2C, upSn, new MoveS2C { PlayerId = playerId, End = true }, 1);
                return;
            }
            var candidates = _board.GetForwardCandidates(player.Hero.NodeId, player.Hero.BackNodeId);
            bool stale = IsPveRoom && req.Info?.Sn is > 0 && _pending != null && req.Info.Sn != _pending.Sn;
            int chosenDir = stale ? -1 : IsPveRoom
                ? SelectMoveStep(player, req, candidates)
                : candidates.Contains(req.Direction) ? req.Direction : candidates.FirstOrDefault(req.Direction);
            if (IsPveRoom && chosenDir < 0)
            {
                var retry = _pending?.CmdId == CmdIds.MoveC2S
                    ? BuildPrompt(CmdIds.MoveC2S, playerId, _pending.Sn, new MoveC2S
                    {
                        ForceDir = _freeMoveSeat == playerId,
                        Direction = NextDirectionHint(player, candidates, candidates.Count > 1, _freeMoveSeat == playerId)
                    })
                    : null;
                await _sink.RetryActionAsync(CmdIds.MoveS2C, upSn, new MoveS2C(), retry);
                return;
            }
            if (_pending?.CmdId == CmdIds.MoveC2S && _pending.PlayerId == playerId)
            {
                _pending = null;
            }
            if (IsPveRoom)
            {
                _freeMoveSeat = null;
            }
            await _sink.SendAckAsync(CmdIds.MoveS2C, upSn, IsPveRoom ? new MoveS2C() : new MoveS2C { PlayerId = playerId });

            await ExecuteMoveStepsLockedAsync(player, chosenDir);
        }
        finally { _gate.Release(); }
    }

    // A fight or rescue interrupts the step before its passing interaction.
    private (long PlayerId, int NodeId)? _deferredPass;

    private bool NeedsPassPrompt(Hero hero) =>
        _board.IsNeedStopLand(hero.NodeId, hero.BeBornNodeId) ||
        (IsPveRoom && (LandType)_board.GetNode(hero.NodeId).LandType is LandType.PlantBuildingShop or LandType.Vendor);

    private async Task ExecuteMoveStepsLockedAsync(Player player, int firstNextNodeId)
    {
        _deferredPass = null;
        ClearMovementEncountersLocked();
        var path = new List<int>();
        var stage = IsPveRoom && !player.IsBot ? new WalkDispatch(player, path) : null;
        if (stage != null) _freeMoveSeat = null;
        if (stage != null) _activeWalk = stage;
        try { await SendMoveSegmentAsync(player, firstNextNodeId, path, stage); }
        finally { if (stage != null) await FlushWalkAsync(stage); }
    }

    private async Task SendMoveSegmentAsync(Player player, int firstNextNodeId, List<int> path, WalkDispatch stage)
    {
        var hero = player.Hero;
        Player encounteredEnemy = null;
        var visits = IsPveRoom && hero.HeroId == 304 ? new HeroSkillMoveEffectS2C { PlayerId = player.Id } : null;
        var visitStats = visits == null ? null : new List<HeroAttrEffect>();
        var contactEffects = new List<HeroAttrEffect>();
        var blessings = new List<HeroAttrEffect>();
        bool stoppedAtFork = false;
        bool stoppedByRoadblock = false;
        bool stoppedAtPassableLand = false;
        int? cangliDrinkNodeId = null;

        _charges.TryGetValue(player.Id, out var charge);
        if (IsPveRoom && charge != null) CollectChargeMonsters(player, charge);
        int nextId = firstNextNodeId;
        while (_currentMoveRemaining > 0)
        {
            int prev = hero.NodeId;
            hero.BackNodeId = prev;
            hero.NodeId = nextId;
            if (IsPveRoom && !player.IsBot) AdvanceMovePreview(player, prev, nextId);
            if (IsPveRoom && hero.HeroId == 305) CollectFriendVisits(player, contactEffects, blessings);
            if (IsPveRoom) await CollectMiniSlimesAsync(player);
            path.Add(nextId);
            _currentMoveRemaining--;
            await CollectGroundCoinsOnPassLockedAsync(player, hero.NodeId);
            if (Room.RoomTerms.Contains(60158) &&
                Room.Players.Any(a => a.Id != player.Id && a.Hero?.Hp > 0 && a.Hero.TeamId == hero.TeamId && a.Hero.NodeId == hero.NodeId))
            {
                var termPassFx = new List<HeroAttrEffect>();
                OnTerm60158PassAllyLocked(player, termPassFx);
                if (termPassFx.Count > 0) await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.RoomTerms, 60158, termPassFx);
                if (hero.Hp <= 0)
                {
                    _currentMoveRemaining = 0;
                    break;
                }
            }
            if (Layers(player, 10470101) > 0)
            {
                var linkEffects = new List<HeroAttrEffect>();
                ResolveLinkContact(player, linkEffects);
                if (linkEffects.Count > 0) await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, 104701, linkEffects);
            }
            var nextCandidates = _board.GetForwardCandidates(hero.NodeId, hero.BackNodeId);
            hero.FrontNodeIds.Clear();
            hero.FrontNodeIds.AddRange(nextCandidates);
            if (Room.MapId == 81005 && await CollectDangoAsync(player, contactEffects))
            {
                _currentMoveRemaining = 0;
                break;
            }

            // 星魅琉华(119) 被动「蓄势待发」：每回合 1 次，仅保障点触发，出生点不消耗次数
            if (!IsMonsterActor(player) && hero.HeroId == 119 && !_hero119CdReducedThisTurn.Contains(player.Id))
            {
                var steppedNode = _board.GetNode(hero.NodeId);
                if (steppedNode?.LandType == (int)LandType.FillingStation)
                {
                    _hero119CdReducedThisTurn.Add(player.Id);
                    int skId = GetPlayerActiveSkillId(player);
                    if (skId > 0 && hero.SkillCds.TryGetValue(skId, out int curCd) && curCd > 0)
                    {
                        hero.SkillCds[skId] = Math.Max(0, curCd - 2);
                        await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, !IsPveRoom ? 11911 : skId == 11903 ? 11913 : 11912, new[]
                        {
                            new HeroAttrEffect { PlayerId = player.Id, Cd = new HeroCdChangeS2C { PlayerId = player.Id, Cd = hero.SkillCds[skId] } }
                        });
                    }
                }
            }

            // 检查是否经过 20010 路障（SummonId=2100）：撞上路障立刻停止移动并移除路障（阿兰娜铁处女免疫）
            if (Room.MapId == 82015) await CollectGardenEggAsync(player);
            if (visits != null) CollectDorothyVisits(player, visits, visitStats);
            if (charge != null) CollectChargeMonsters(player, charge);
            if (!IsPveRoom)
            {
                var crossing = new List<HeroAttrEffect>();
                if (hero.HeroId == 101)
            {
                var b101 = CreateBuff(1011101, 0, 0, buff_source.Types.source.Skill, 10111);
                hero.Buffs[b101.UniqueId] = b101;
            }
            if (hero.HeroId == 304) VisitOpponents(player, contactEffects);
                bool stopped = ApplyAbyssEntry(player, true, crossing);
                if (crossing.Count > 0) await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 0, crossing);
                if (stopped)
                {
                    _currentMoveRemaining = 0;
                    stoppedByRoadblock = true;
                    break;
                }
            }
            if (!IsFloating(player) && !IsAlanaIronMaidenActiveLocked(player) && await CrossRoadblockLockedAsync(player, charge))
            {
                _currentMoveRemaining = 0;
                stoppedByRoadblock = true;
                break;
            }

            // 苍鲤(130) 葫芦饮/仙酿 (13011/13012/13013)：任意玩家角色经过时强制停步，同格若有怪物仍继续结算
            if (Room == null || Room.State != Room.Types.State.Running) return;
            if (Room.MapId==82017 && !IsMonsterActor(player))
                await CrossForestBuilding18(player);
            if (!IsMonsterActor(player) && HasCangliDrinkAtNodeLocked(hero.NodeId))
            {
                cangliDrinkNodeId = hero.NodeId;
                _currentMoveRemaining = 0;
                stoppedByRoadblock = true;
            }

            // 模式 7（礼物大作战）捣蛋鬼路过同格倒地队友时触发施救询问（普通 PVE 绝不启用）
            if (Room.MapType == 7 && hero.TeamId == 10 && !IsMonsterActor(player))
            {
                var downedAlly = Room.Players.FirstOrDefault(p => p.Id != player.Id && p.Hero != null && p.Hero.Hp <= 0 && p.Hero.TeamId == hero.TeamId && p.Hero.NodeId == hero.NodeId);
                if (downedAlly != null)
                {
                    await TriggerAskReviveTeammateLockedAsync(player, downedAlly);
                    return;
                }
            }

            // 检查是否路过可开战敌方（PVE 遭遇存活怪物；PVP 遭遇异队未开启铁处女的玩家或场上存活敌对怪物如 1003 嘎呜/1001 小偷）
            Player enemy;
            if (IsPveRoom)
            {
                enemy = EncounterOrderAt(hero.NodeId).FirstOrDefault();
            }
            else
            {
                enemy = Room.Players.FirstOrDefault(p => p.Id != player.Id && p.Hero != null && p.Hero.Hp > 0 && p.Hero.TeamId != hero.TeamId && p.Hero.NodeId == hero.NodeId && !IsAlanaIronMaidenActiveLocked(p) && !IsFloating(p))
                     ?? Room.Monsters.FirstOrDefault(m => m.Hero != null && m.Hero.Hp > 0 && !m.Hero.NotSelect && m.Hero.NodeId == hero.NodeId && m.Hero.HeroId is 1001 or 1003);
            }
            if (charge == null && _turnUnstoppable.Contains(player.Id))
            {
                var ramTargets = SkillEnemies(player).Where(x => x.Hero.NodeId == hero.NodeId &&
                    !IsAlanaIronMaidenActiveLocked(x) && !IsFloating(x) &&
                    (!IsMonsterActor(x) || !SkipBranchEncounter(x))).ToArray();
                foreach (var ramTarget in ramTargets)
                {
                    await ApplyUnstoppableMovementHitLockedAsync(player, ramTarget);
                    if (Room == null || Room.State != Room.Types.State.Running) return;
                }
            }
            else if (charge == null && enemy != null)
            {
                PrepareMovementEncountersLocked(player, enemy);
                encounteredEnemy = enemy;
                break;
            }

            // 如果还有剩余步数，检查是否路过特殊互动格（自己出生点/商店/筹码商店）或方向分叉口：
            // 路过特殊互动格绝对不清空 _currentMoveRemaining，互动完成后自动继续走完剩余步数！
            if (_currentMoveRemaining > 0)
            {
                if (NeedsPassPrompt(hero))
                {
                    stoppedAtPassableLand = true;
                    break;
                }
                if (nextCandidates.Count > 1)
                {
                    stoppedAtFork = true;
                    break;
                }
                if (nextCandidates.Count == 1)
                {
                    nextId = nextCandidates[0];
                }
                else
                {
                    break;
                }
            }
        }

        if (encounteredEnemy != null && _currentMoveRemaining > 0
            && !stoppedByRoadblock && NeedsPassPrompt(hero))
            _deferredPass = (player.Id, hero.NodeId);

        bool isMoveFinished = _currentMoveRemaining <= 0 || stoppedByRoadblock;
        if (charge != null && isMoveFinished)
        {
            encounteredEnemy = await FinishChargeLockedAsync(player, charge);
        }
        var moveBroadcast = new MoveS2C
        {
            PlayerId = player.Id,
            End = (IsPveRoom && stoppedByRoadblock) ||
                (isMoveFinished && encounteredEnemy == null && !stoppedAtFork && !stoppedAtPassableLand)
        };
        moveBroadcast.NodeIds.AddRange(path);

        Console.WriteLine($"[Battle] {player.Nick} 移动路径: [{string.Join(" -> ", path)}] (剩余步数={_currentMoveRemaining}, 遭遇={encounteredEnemy?.Nick ?? "无"}, 路过格={stoppedAtPassableLand})");
        // 注意：必须以 UPSN = 0 推送广播（客户端 OnMoveS2CServerCallBack 检查 isDispatch == (upsn == 0)）！
        if (visits?.EffectData.Count > 0)
            await _sink.SendPushAsync(CmdIds.HeroSkillMoveEffectS2C, visits);
        if (stage != null)
        {
            if (Room?.State != Room.Types.State.Running) return;
            stage.pathSent = true;
        }
        await _sink.SendPushAsync(CmdIds.MoveS2C, moveBroadcast);
        if (stage != null) await FlushWalkAsync(stage);
        if (contactEffects.Count > 0)
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, IsPveRoom ? 30512 : 30411, contactEffects);
        if (blessings.Count > 0)
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, 30513, blessings);
        if (visitStats?.Count > 0)
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, 30412, visitStats);

        if (cangliDrinkNodeId is int landedDrink)
        {
            await ResolveCangliDrinksOnNodeLockedAsync(player, landedDrink);
        }

        // 事件 30018 口袋漏了：本次移动结束后掉落等同于实际移动步数的地面星币(2200)
        if (isMoveFinished && !IsMonsterActor(player) && hero.Hp > 0 && HasStatus(player, 3001801))
        {
            var leakFx = new List<HeroAttrEffect>();
            RemoveBuffByIdLocked(player, 3001801, leakFx);
            int dropSteps = Math.Max(path.Count, _lastMovePointByPlayer.GetValueOrDefault(player.Id));
            int leakAmt = Math.Min(dropSteps, Math.Max(0, hero.Gold));
            if (leakAmt > 0)
            {
                int ori = hero.Gold;
                hero.Gold -= leakAmt;
                leakFx.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -leakAmt, OriGold = ori, CurrGold = hero.Gold } });
                await PlaceGroundCoinsLockedAsync(hero.NodeId, leakAmt);
            }
            if (leakFx.Count > 0)
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Event, 30018, leakFx);
        }

        // FinishWalk has paced the player's segment. Keep the old bot and non-coop timers.
        int settle = path.Count > 1 ? 80 : 40;
        int interactWaitMs = player.IsBot ? 250 : stage != null ? settle : 80;
        int landWaitMs = player.IsBot ? 300 : stage != null ? settle : 120;

        if (encounteredEnemy != null)
        {
            var enemyRef = encounteredEnemy;
            _ = RunDelayedAsync(interactWaitMs, () => TriggerEncounterAsync(player, enemyRef));
            return;
        }

        if (stoppedAtPassableLand && _currentMoveRemaining > 0)
        {
            // 路过商店/筹码商店/出生点：保留剩余步数，先结算路过交互再继续前进
            _ = RunDelayedAsync(interactWaitMs, () => ResolvePassingLandAsync(player));
            return;
        }

        if (stoppedAtFork && _currentMoveRemaining > 0)
        {
            if (player.IsBot)
            {
                var cands = _board.GetForwardCandidates(hero.NodeId, hero.BackNodeId);
                int botPick = PickBotNextDirection(hero, cands);
                _ = RunDelayedAsync(interactWaitMs, async () =>
                {
                    await _gate.WaitAsync();
                    try { await ExecuteMoveStepsLockedAsync(player, botPick); }
                    finally { _gate.Release(); }
                });
            }
            else
            {
                int forkNode = hero.NodeId, forkMoves = _currentMoveRemaining;
                _ = RunDelayedAsync(interactWaitMs, async () =>
                {
                    await _gate.WaitAsync();
                    try
                    {
                        if (CurrentWalker(player) && hero.NodeId == forkNode && _currentMoveRemaining == forkMoves)
                            await PromptMoveDirectionLockedAsync(player);
                    }
                    finally { _gate.Release(); }
                });
            }
            return;
        }

        // 真正走完所有步数（或撞路障停步），结算落脚格子效果
        _currentMoveRemaining = 0;
        _ = RunDelayedAsync(landWaitMs, () => ResolveLandingNodeAsync(player));
    }

    private async Task ResolvePassingLandAsync(Player player)
    {
        await _gate.WaitAsync();
        try { await ResolvePassingLandLockedAsync(player); }
        finally { _gate.Release(); }
    }

    private async Task ResolvePassingLandLockedAsync(Player player)
    {
        if (Room == null || Room.State != Room.Types.State.Running) return;
        var hero = player.Hero;
        var node = _board.GetNode(hero.NodeId);
        if (node == null)
        {
            await ResumeMovementOrLandLockedAsync(player);
            return;
        }

        var lt = (LandType)node.LandType;
        Console.WriteLine($"[Land/Pass] {player.Nick} 路过特殊格 {node.Id} ({lt})，保留剩余步数={_currentMoveRemaining}");

        switch (lt)
        {
            case LandType.PlantBuildingShop:
                await PromptPlantShopAsync(player);
                break;
            case LandType.Vendor:
                await TriggerVendorLandLockedAsync(player, node);
                break;
            case LandType.Born:
            case LandType.FillingStation:
            case LandType.Gift:
                await TriggerStopOrContinuePassLockedAsync(player, node);
                break;

            case LandType.Shop:
            case LandType.Pveshop:
                if (!player.IsBot)
                {
                    // 路过商店不送停留免费牌，关店后继续走完剩余步数
                    await OpenShopForPlayerLockedAsync(player);
                }
                else
                {
                    await AdvanceMovementAfterDiceLockedAsync(player);
                }
                break;

            case LandType.Relic:
                await TriggerRelicLandLockedAsync(player);
                break;

            default:
                await AdvanceMovementAfterDiceLockedAsync(player);
                break;
        }
    }

    // ==================== 遭遇战斗系统 (PVP/PVE 拼点 + 反击) ====================

    private async Task TriggerEncounterAsync(Player attacker, Player defender)
    {
        await _gate.WaitAsync();
        try
        {
            await TriggerEncounterLockedAsync(attacker, defender);
        }
        finally { _gate.Release(); }
    }

    private async Task TriggerEncounterLockedAsync(Player attacker, Player defender)
    {
        if (Room == null || Room.State != Room.Types.State.Running) return;
        if (attacker?.Hero == null || attacker.Hero.Hp <= 0) return;
        if (defender?.Hero == null || defender.Hero.Hp <= 0 || defender.Hero.NodeId != attacker.Hero.NodeId
            || IsAlanaIronMaidenActiveLocked(defender))
        {
            await ResumeMovementOrLandLockedAsync(attacker);
            return;
        }

        if (attacker.IsBot)
        {
            // PVE 模式下 Bot 85% 概率主动清怪，PVP 55% 概率开战
            int fightChance = IsPveRoom ? 85 : 55;
            bool wantFight = MustHero307ForceBattleLocked(attacker, defender) || Random.Shared.Next(100) < fightChance;
            if (!wantFight)
            {
                await DeclineEncounterLockedAsync(attacker, defender);
                return;
            }
            await StartFightLockedAsync(attacker, defender);
            return;
        }

        await PromptEncounterLockedAsync(attacker, defender);
    }

    private async Task PromptEncounterLockedAsync(Player attacker, Player defender, long skillPlayerId = 0)
    {
        long sn = NextSn();
        var ask = new AskBattleC2S
        {
            AskPlayerId = defender.Id,
            // 官服 5047 仅询问，是否开战由 5048 回包确认（含希罗强制挑战）。
            IsBattle = false,
            FightBack = false,
            SkillPlayerId = skillPlayerId
        };
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.AskBattleC2S, PlayerId = attacker.Id, Context = defender };
        await PushPredictActionLockedAsync(CmdIds.AskBattleC2S, attacker.Id, sn, ask);
    }

    private async Task PromptPursuitEncounterLockedAsync(Player attacker, Player defender)
    {
        long sn = NextSn();
        var ask = new AskBattleC2S
        {
            AskPlayerId = defender.Id,
            IsBattle = false,
            IsPursuit = true,
            FightBack = false
        };
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.AskBattleC2S, PlayerId = attacker.Id, Context = defender };
        await PushPredictActionLockedAsync(CmdIds.AskBattleC2S, attacker.Id, sn, ask);
    }

    public async Task HandleAskBattleAsync(long upSn, AskBattleC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.AskBattleS2C, upSn, new AskBattleS2C { PlayerId = playerId });
                return;
            }
            var attacker = GetActor(playerId);
            if (attacker?.Hero == null || _pending?.CmdId != CmdIds.AskBattleC2S ||
                _pending.PlayerId != playerId || _pending.Context is not Player defender ||
                IsStaleTurnPrompt(CmdIds.AskBattleC2S, playerId, req.Info?.Sn) ||
                (req.AskPlayerId != 0 && req.AskPlayerId != defender.Id))
            {
                await _sink.RetryActionAsync(CmdIds.AskBattleS2C, upSn, new AskBattleS2C { PlayerId = playerId });
                return;
            }
            _pending = null;

            bool isBattle = req.IsBattle || MustHero307ForceBattleLocked(attacker, defender);
            await _sink.SendAckAsync(CmdIds.AskBattleS2C, upSn, new AskBattleS2C
            {
                PlayerId = playerId,
                AskPlayerId = defender.Id,
                IsBattle = isBattle
            });

            if (isBattle)
            {
                await StartFightLockedAsync(attacker, defender);
            }
            else
            {
                await DeclineEncounterLockedAsync(attacker, defender);
            }
        }
        finally { _gate.Release(); }
    }

    private async Task DeclineEncounterLockedAsync(Player attacker, Player defender)
    {
        if (IsMonsterActor(defender))
        {
            var spareEffects = new List<HeroAttrEffect>();
            if (HasMonsterPassive(defender,107712)) PutHeroStatus(attacker,2101001,107712,1,0,spareEffects);
            var spareKilled = new List<Player>();
            if (IsPveRoom && attacker.Hero.HeroId == 113 && HasHeroBreak(attacker, 11301))
                ChangeFocus(attacker, 2, spareEffects);
            OnRelicSpareMonsterLocked(attacker, defender, spareEffects, spareKilled);
            if (spareEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(attacker.Id, CauseOrigin.Types.source.Unknown, 0, spareEffects);
            }
            foreach (var km in spareKilled)
            {
                await OnMonsterKilledInPveLockedAsync(attacker, km);
            }
            if (spareKilled.Count > 0 && await CheckVictoryLockedAsync()) return;
        }
        if (_libAssaultChallengeReturnToTurnPrompt)
        {
            _libAssaultChallengeReturnToTurnPrompt = false;
            _skipLandingAfterBattle = false;
            await PromptPostEffectCardNextActionLockedAsync(attacker);
            return;
        }
        if (!await TryResumeAfterHero307RemoteBattleLockedAsync(attacker))
            await ResumeMovementOrLandLockedAsync(attacker);
    }

    private async Task StartFightLockedAsync(Player attacker, Player defender, bool isFightBack = false, bool allowCounter = true, int inheritedRemainingSteps = -1)
    {
        var ah = attacker.Hero;
        var dh = defender.Hero;
        long bid = Interlocked.Increment(ref _nextBattleId);
        int Budget(Player owner)
        {
            int basic = _configs.GetBattleCost(Room.MapType);
            if (!IsPveRoom || IsMonsterActor(owner) || owner.Hero.Lv <= 0 || _configs.Upgrade == null)
                return basic;
            int planId = Room.UpgradePlan > 0 ? Room.UpgradePlan : _configs.GetDefaultUpgradePlan(Room.MapType);
            if (!_configs.Upgrade.DataDict.TryGetValue(planId, out var plan)) return basic;
            var level = plan.UpgradeDataConfigureItems.FirstOrDefault(entry => entry.Star == owner.Hero.Lv);
            return basic + Math.Max(0, level?.CostEnhance ?? 0);
        }
        int attackerBudget = Budget(attacker);
        int defenderBudget = Budget(defender);

        // 战斗期全量筹码属性加成与战前特效（包含全部 93 筹码开战加成、标记/充能/薪资/反击等层数）
        var preEffects = new List<HeroAttrEffect>();
        if (!isFightBack && ah.HeroId == 113) _challengedThisTurn.Add(attacker.Id);
        // CORE-16: 125 摩西反击前先叠加精密技巧层数与面板攻击，确保反击 InitAtk 读取最新攻击力。
        if (isFightBack) ApplyMosesCounterPrecisionBeforeFightBackLocked(attacker, preEffects);
        // CORE-12: 116 娜蒂斯「威压」攻击时按手牌差将增攻写入面板并挂 1161101，持续至本回合结束。
        ApplyNadisCoercionAtAttackLocked(attacker, defender, preEffects);
        int precision = !IsPveRoom && ah.HeroId == 125 && RemoveBuffByIdLocked(attacker, 1251102, preEffects) ? 4 : 0;
        ChallengeMonster(attacker, defender, isFightBack, preEffects);
        int fanBonus = MarkFanAtBattle(attacker, defender, preEffects);
        var (atkRelicBonus, defRelicBonus, relicNoCounter) = ComputeRelicBattleStartBonusesLocked(attacker, defender, isFightBack, preEffects);
        int libAtkBonus = OnLibrary82016BattleStartLocked(attacker, defender);
        int investigationBonus = InvestigationAttackLocked(attacker, defender, isFightBack, preEffects);
        // 战前同步帕帕拉(106)半血被动「可爱即正义」，保证面板 Attack 与战斗 InitAtk 一致且不重复叠加
        if (!IsMonsterActor(attacker)) SyncPaparaLowHpPassiveLocked(attacker, preEffects);
        if (!IsMonsterActor(defender)) SyncPaparaLowHpPassiveLocked(defender, preEffects);
        if (preEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(attacker.Id, CauseOrigin.Types.source.Battle, 0, preEffects);
        }

        int initAtk = precision + ah.Attack + atkRelicBonus + libAtkBonus + investigationBonus + GetHero307IncorrectAtkBonusLocked(attacker, defender);
        initAtk = Math.Max(0, initAtk + fanBonus);
        if (isFightBack && _pandaRetaliation.Remove(attacker.Id, out int bonus)) initAtk += bonus;
        int initDef = dh.Defense + defRelicBonus;
        BattleMonsterStats(attacker, defender, ref initAtk, ref initDef);
        if (_blueSoulAttacker != 0)
        {
            if (attacker.Id == _blueSoulAttacker) initAtk = Math.Max(0, initAtk - 3);
            if (defender.Id == _blueSoulAttacker) initDef = Math.Max(0, initDef - 3);
        }
        if (ExtremeFestival)
        {
            if (!isFightBack && dh.HeroId == 1041) initDef += 3;
            if (isFightBack && ah.HeroId == 1041) initAtk += 3;
        }

        // 角色战斗被动增攻：娜蒂斯(116)「威压」已提前在 preEffects 中写入面板攻击与 1161101，此处不再重复叠加。

        var proto = new Battle
        {
            BattleId = bid,
            IsEnd = false,
            FightBack = isFightBack,
            Attacker = new BattleRole
            {
                PlayerId = attacker.Id,
                HeroId = ah.HeroId,
                Atk = initAtk,
                Def = ah.Defense,
                InitAtk = initAtk,
                InitDef = ah.Defense,
                MaxAtk = initAtk,
                MaxDef = ah.Defense,
                MinAtk = initAtk,
                MinDef = ah.Defense,
                Cost = attackerBudget,
                MaxCost = attackerBudget
            },
            Defender = new BattleRole
            {
                PlayerId = defender.Id,
                HeroId = dh.HeroId,
                Atk = dh.Attack,
                Def = initDef,
                InitAtk = dh.Attack,
                InitDef = initDef,
                MaxAtk = dh.Attack,
                MaxDef = initDef,
                MinAtk = dh.Attack,
                MinDef = initDef,
                Cost = defenderBudget,
                MaxCost = defenderBudget
            }
        };

        _battle = new ActiveBattle
        {
            Proto = proto,
            AttackerPlayer = attacker,
            DefenderPlayer = defender,
            IsFightBackPhase = isFightBack,
            AllowCounter = (allowCounter || (IsPveRoom && IsMonsterActor(attacker) && dh.CounterNum > 0))
                && !isFightBack && !relicNoCounter && !IsAlanaDamageImmuneLocked(attacker),
            RemainingStepsAfterBattle = inheritedRemainingSteps >= 0 ? inheritedRemainingSteps : _currentMoveRemaining,
            ContinueFromNodeId = ah.NodeId,
            ContinueBackNodeId = ah.BackNodeId
        };
        _currentMoveRemaining = 0;

        Console.WriteLine($"[Fight] {(isFightBack ? "反击开始" : "战斗开始")}: {attacker.Nick}(HP {ah.Hp}, ATK {initAtk}) vs {defender.Nick}(HP {dh.Hp}, DEF {initDef}), BattleCost={attackerBudget}/{defenderBudget}");

        await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = proto });

        if (isFightBack)
        {
            // 反击阶段在更新完 fightData 后立即推送 AskBattleS2C(IsBattle=true)，
            // 触发客户端 FightWindow.ReadyFight(新攻方, 新守方) -> ActiveBattlePlatform，把左右站位、双方血条与选牌费用 UI 干净互换！
            await _sink.SendPushAsync(CmdIds.AskBattleS2C, new AskBattleS2C
            {
                PlayerId = attacker.Id,
                AskPlayerId = defender.Id,
                IsBattle = true
            });
        }

        // 客户端 RPCMsgManager 会先串行 await AskBattleS2C/BattleS2C 的 ReadyFight 开场转场视频，
        // 播完后立刻消费排在后面的 PredictAction(5035 BattleUseCardC2S)，无需干等 2000ms，60ms 极速排入即可实现 0 僵直进出牌！
        _ = RunDelayedAsync(60, () => StartBattleUseCardPhaseAsync(bid));
    }

    private int GetEffectiveBattleCardCostLocked(Player player, CardInfo cardInfo)
    {
        if (cardInfo == null) return int.MaxValue;
        int cfgCost = _configs.Card != null && _configs.Card.InfoDict.TryGetValue(cardInfo.CardId, out var c) ? c.Cost : 1;
        int baseCost = cardInfo.BattleCost >= 0 ? cardInfo.BattleCost : cfgCost;

        // 兼容 10007 名刀：嘎呜切 与 115 角色突破被动 11512（Buff 1151201 或潜能 11501），确保减 1 费但不重复扣减
        if (cardInfo.CardId == 10007 && player?.Hero != null)
        {
            bool hasBladeDiscount = HasHeroBreak(player, 11501)
                || player.Hero.Buffs.Values.Any(b => b.BuffId == 1151201);
            if (hasBladeDiscount)
            {
                baseCost = Math.Min(baseCost, Math.Max(0, cfgCost - 1));
            }
        }
        return Math.Max(0, baseCost);
    }

    private bool IsValidBattleCardForRole(CardInfoConfigure cfg, bool isAttacker)
    {
        if (cfg == null) return false;
        return isAttacker
            ? (cfg.CardType == CardType.Attack || cfg.EffectType == EffectType.Attack)
            : (cfg.CardType == CardType.Defend || cfg.EffectType == EffectType.Defense);
    }

    private List<CardInfo> GetPlayableBattleCardsLocked(Player player, bool isAttacker, int remainingCost)
    {
        var result = new List<CardInfo>();
        if (player?.Hero == null || _configs.Card == null || IsMonsterActor(player)) return result;
        foreach (var c in player.Hero.Cards)
        {
            if (!_configs.Card.InfoDict.TryGetValue(c.CardId, out var cfg)) continue;
            if (!IsValidBattleCardForRole(cfg, isAttacker)) continue;
            if (GetEffectiveBattleCardCostLocked(player, c) <= remainingCost)
            {
                result.Add(c);
            }
        }
        return result;
    }

    private async Task StartBattleUseCardPhaseAsync(long battleId)
    {
        long botAtkId = 0;
        long botDefId = 0;

        await _gate.WaitAsync();
        try
        {
            if (_battle == null || _battle.Proto.BattleId != battleId || Room == null || Room.State != Room.Types.State.Running)
                return;
            if (_battle.InCardPhase || _battle.DicePhaseStarted) return;

            _battle.InCardPhase = true;
            var curAtk = _battle.AttackerPlayer;
            var curDef = _battle.DefenderPlayer;
            var atkRole = _battle.Proto.Attacker;
            var defRole = _battle.Proto.Defender;

            // 分别初始化攻方和守方的出牌状态
            bool atkNeedsBot = false;
            bool defNeedsBot = false;

            if (IsMonsterActor(curAtk))
            {
                _battle.AttackerCardFinished = true;
                _battle.Proto.CardUseState[curAtk.Id] = true;
            }
            else if (!curAtk.IsBot)
            {
                // 人类玩家作为攻方时，无论手里是否有可用战斗牌，始终推送 5035 BattleUseCardC2S，
                // 让客户端正常显示出牌确认面板与「攻击/确定」按钮（5037 在 3.3.0 客户端会自动掷骰，没有按钮！）
                var playable = GetPlayableBattleCardsLocked(curAtk, isAttacker: true, atkRole.Cost);
                await PromptHumanBattleCardLockedAsync(curAtk.Id, isAttacker: true);
                Console.WriteLine($"[Fight] 等待攻方 {curAtk.Nick} 确认战斗出牌/点击攻击 (可用 {playable.Count} 张, 剩余费用 {atkRole.Cost})");
            }
            else
            {
                var playable = GetPlayableBattleCardsLocked(curAtk, isAttacker: true, atkRole.Cost);
                if (playable.Count > 0)
                {
                    atkNeedsBot = true;
                    botAtkId = curAtk.Id;
                }
                else
                {
                    _battle.AttackerCardFinished = true;
                    _battle.Proto.CardUseState[curAtk.Id] = true;
                    await _sink.SendPushAsync(CmdIds.BattleUseCardS2C, new BattleUseCardS2C { PlayerId = curAtk.Id, CardId = 0, NoCard = true });
                }
            }

            if (IsMonsterActor(curDef))
            {
                _battle.DefenderCardFinished = true;
                _battle.Proto.CardUseState[curDef.Id] = true;
            }
            else if (!curDef.IsBot)
            {
                // 人类玩家作为守方时，同样始终推送 5035 让玩家确认准备/选择防御战斗牌
                var playable = GetPlayableBattleCardsLocked(curDef, isAttacker: false, defRole.Cost);
                await PromptHumanBattleCardLockedAsync(curDef.Id, isAttacker: false);
                Console.WriteLine($"[Fight] 等待守方 {curDef.Nick} 确认防守出牌 (可用 {playable.Count} 张, 剩余费用 {defRole.Cost})");
            }
            else
            {
                var playable = GetPlayableBattleCardsLocked(curDef, isAttacker: false, defRole.Cost);
                if (playable.Count > 0)
                {
                    defNeedsBot = true;
                    botDefId = curDef.Id;
                }
                else
                {
                    _battle.DefenderCardFinished = true;
                    _battle.Proto.CardUseState[curDef.Id] = true;
                    await _sink.SendPushAsync(CmdIds.BattleUseCardS2C, new BattleUseCardS2C { PlayerId = curDef.Id, CardId = 0, NoCard = true });
                }
            }

            // 如果任一方被立即标记 Ready，先同步一次 BattleS2C 的 CardUseState
            if (_battle.AttackerCardFinished || _battle.DefenderCardFinished)
            {
                await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = _battle.Proto });
            }

            if (_battle.AttackerCardFinished && _battle.DefenderCardFinished)
            {
                TryScheduleAdvanceToAttackDiceLocked(battleId, 40);
            }
            else
            {
                if (!atkNeedsBot) botAtkId = 0;
                if (!defNeedsBot) botDefId = 0;
            }
        }
        finally { _gate.Release(); }

        if (botAtkId != 0)
        {
            _ = RunDelayedAsync(200, () => ExecuteBotBattleUseCardsAsync(battleId, botAtkId, isAttacker: true));
        }
        if (botDefId != 0)
        {
            _ = RunDelayedAsync(250, () => ExecuteBotBattleUseCardsAsync(battleId, botDefId, isAttacker: false));
        }
    }

    private async Task ExecuteBotBattleUseCardsAsync(long battleId, long botPlayerId, bool isAttacker)
    {
        await _gate.WaitAsync();
        try
        {
            if (_battle == null || _battle.Proto.BattleId != battleId || _battle.DicePhaseStarted || Room == null || Room.State != Room.Types.State.Running)
                return;

            var player = isAttacker ? _battle.AttackerPlayer : _battle.DefenderPlayer;
            var opponent = isAttacker ? _battle.DefenderPlayer : _battle.AttackerPlayer;
            var role = isAttacker ? _battle.Proto.Attacker : _battle.Proto.Defender;
            var oppRole = isAttacker ? _battle.Proto.Defender : _battle.Proto.Attacker;
            if (player.Id != botPlayerId) return;

            bool alreadyFinished = isAttacker ? _battle.AttackerCardFinished : _battle.DefenderCardFinished;
            if (alreadyFinished) return;

            // Bot 优先打一张费用最高且负担得起的对应战斗牌
            var playable = GetPlayableBattleCardsLocked(player, isAttacker, role.Cost);
            // Optional bot policy. Never change the card or block a human choice.
            if (isAttacker && IsPveRoom && _battle.IsFightBackPhase && player.IsBot)
                playable.RemoveAll(c => c.CardId == 10008);
            if (playable.Count > 0)
            {
                var chosen = playable
                    .OrderByDescending(c => GetEffectiveBattleCardCostLocked(player, c))
                    .First();
                var cfg = _configs.Card.InfoDict[chosen.CardId];
                int cost = GetEffectiveBattleCardCostLocked(player, chosen);
                var extraEffects = new List<HeroAttrEffect>();
                ApplyBattleCardEffectLocked(player, opponent, role, oppRole, isAttacker, chosen, cfg, cost, extraEffects);

                await _sink.SendPushAsync(CmdIds.BattleUseCardS2C, new BattleUseCardS2C
                {
                    PlayerId = player.Id,
                    CardId = IsPveRoom ? chosen.UniqueId : chosen.CardId,
                    NoCard = false
                });
                await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = _battle.Proto });

                var effects = new List<HeroAttrEffect> { BuildCardChangeEffect(player.Id, player.Hero) };
                effects.AddRange(extraEffects);
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Card, chosen.CardId, effects);
            }

            if (isAttacker) _battle.AttackerCardFinished = true;
            else _battle.DefenderCardFinished = true;
            _battle.Proto.CardUseState[player.Id] = true;

            await _sink.SendPushAsync(CmdIds.BattleUseCardS2C, new BattleUseCardS2C
            {
                PlayerId = player.Id,
                CardId = 0,
                NoCard = true
            });
            await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = _battle.Proto });

            if (_battle.AttackerCardFinished && _battle.DefenderCardFinished)
            {
                TryScheduleAdvanceToAttackDiceLocked(battleId, 40);
            }
        }
        finally { _gate.Release(); }
    }

    private void ApplyBattleCardEffectLocked(
        Player player,
        Player opponent,
        BattleRole role,
        BattleRole oppRole,
        bool isAttacker,
        CardInfo cardInfo,
        CardInfoConfigure cfg,
        int cost,
        List<HeroAttrEffect> extraEffects)
    {
        if (isAttacker) GainFoxlightLocked(player, cost, extraEffects);
        if (TryApplyLibraryBattleCardLocked(player, role, isAttacker, cardInfo, cost, extraEffects)) return;

        int p0 = cfg.Params.Count > 0 ? cfg.Params[0] : 0;
        int p1 = cfg.Params.Count > 1 ? cfg.Params[1] : p0;
        int minBonus = Math.Min(p0, p1);
        int maxBonus = Math.Max(p0, p1);
        int rolledBonus = minBonus == maxBonus ? minBonus : Random.Shared.Next(minBonus, maxBonus + 1);

        // 10012 撕咬：获得 1 层觉醒(1261201)，根据觉醒层数最多增加 4 点攻击力，且本次攻击无法被反击（CORE-17 同步面板 1261202 与 7->8 觉醒快照）
        if (cardInfo.CardId == 10012 && isAttacker && IsPveRoom && player.Hero.HeroId == 126)
        {
            _battle.AllowCounter = false;
            player.Hero.Cards.Remove(cardInfo);
            var (stacks, _) = AwakenDragonWithBattleSyncLocked(player, 1, role, extraEffects);
            int cap = cfg.Params.Count > 6 ? cfg.Params[6] : 4;
            minBonus = maxBonus = rolledBonus = Math.Clamp(stacks, 1, cap);
            ApplyBiteAttackBuffLocked(player, rolledBonus, extraEffects);
        }
        else if (cardInfo.CardId == 10012 && isAttacker)
        {
            int stacks = 1;
            var awakeBuff = player.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 1261201);
            if (awakeBuff != null)
            {
                awakeBuff.Progress += 1;
                stacks = awakeBuff.Progress;
                extraEffects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = awakeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                });
            }
            else
            {
                awakeBuff = CreateBuff(1261201, 0, 1, buff_source.Types.source.Card, 10012);
                player.Hero.Buffs[awakeBuff.UniqueId] = awakeBuff;
                extraEffects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Buff = new HeroBuffChangeS2C { PlayerId = player.Id, Buff = awakeBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Insert }
                });
            }
            int cap = cfg.Params.Count > 6 ? cfg.Params[6] : 4;
            minBonus = maxBonus = rolledBonus = Math.Clamp(stacks, 1, cap);
            _battle.AllowCounter = false;
        }

        if (isAttacker)
        {
            role.MinAtk += minBonus;
            role.MaxAtk += maxBonus;
            role.Atk += rolledBonus;
            _battle.AttackerCardBonusTotal += rolledBonus;
        }
        else
        {
            role.MinDef += minBonus;
            role.MaxDef += maxBonus;
            role.Def += rolledBonus;
            _battle.DefenderCardBonusTotal += rolledBonus;
        }

        role.Cost = Math.Max(0, role.Cost - cost);
        role.UseCards.Add(cardInfo.UniqueId);
        int bonusIdx = role.CardCombatBonus.Count;
        role.CardCombatBonus.Add(new cardCombat
        {
            CardId = cardInfo.CardId,
            CardBonus = rolledBonus
        });

        // 特殊战斗牌机制处理
        switch (cardInfo.CardId)
        {
            case 10008: // 暗影突袭：攻击力 +3，本次攻击无法被反击
                if (isAttacker) _battle.AllowCounter = false;
                break;

            case 10009: // 蓄力：攻击力 +5，添加一张 10010 全力攻击 到手牌中
            {
                int derivedCardId = cfg.Params.Count > 2 ? cfg.Params[2] : 10010;
                // 先在下方移除 10009，再补加 10010，此处先记录到后面统一添加
                int limit = DealLimit(Room?.MapType ?? 1);
                player.Hero.Cards.Remove(cardInfo);
                if (player.Hero.Cards.Count < limit)
                {
                    player.Hero.Cards.Add(CreateCardInfo(derivedCardId));
                }
                Console.WriteLine($"[Fight] {player.Nick} 使用【蓄力】(Cost={cost}) ATK+{rolledBonus}，并获得衍生牌 {derivedCardId}");
                return;
            }

            case 10010: // 全力攻击：攻击力 +6，本次攻击最终攻击力 +50%（SYS-109 逐张独立记录索引）
                if (isAttacker)
                {
                    int pct = cfg.Params.Count > 2 ? cfg.Params[2] : 50;
                    _battle.PowerAttackPercentBonus += pct;
                    _battle.PowerAttackBonusIndex = bonusIdx;
                    _battle.PowerAttacks.Add((bonusIdx, pct));
                }
                break;

            case 10011: // 毒牙：移除目标 2 层【金鳞】(10271101)，本次攻击无法被反击
                if (isAttacker)
                {
                    _battle.AllowCounter = false;
                    int buffId = cfg.Params.Count > 3 ? cfg.Params[3] : 10271101;
                    int rm = cfg.Params.Count > 4 ? cfg.Params[4] : 2;
                    var scaleBuff = opponent?.Hero?.Buffs.Values.FirstOrDefault(b => b.BuffId == buffId);
                    if (scaleBuff != null)
                    {
                        int removed = Math.Min(scaleBuff.Progress, Math.Max(0, rm));
                        scaleBuff.Progress -= removed;
                        // ScaleUp adds both stats permanently. Do not subtract more than was present.
                        if (buffId == 10271101 && removed > 0)
                        {
                            int priorDefense = opponent.Hero.Defense;
                            AdjustHeroStats(opponent, -removed, -removed, extraEffects);
                            int defenseLoss = Math.Max(0, priorDefense - opponent.Hero.Defense);
                            oppRole.InitDef = Math.Max(0, oppRole.InitDef - defenseLoss);
                            oppRole.MinDef = Math.Max(0, oppRole.MinDef - defenseLoss);
                            oppRole.MaxDef = Math.Max(0, oppRole.MaxDef - defenseLoss);
                            oppRole.Def = Math.Max(0, oppRole.Def - defenseLoss);
                        }
                        if (scaleBuff.Progress <= 0)
                        {
                            opponent.Hero.Buffs.Remove(scaleBuff.UniqueId);
                            extraEffects.Add(new HeroAttrEffect
                            {
                                PlayerId = opponent.Id,
                                Buff = new HeroBuffChangeS2C { PlayerId = opponent.Id, Buff = scaleBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Delete }
                            });
                        }
                        else
                        {
                            extraEffects.Add(new HeroAttrEffect
                            {
                                PlayerId = opponent.Id,
                                Buff = new HeroBuffChangeS2C { PlayerId = opponent.Id, Buff = scaleBuff.Clone(), Op = HeroBuffChangeS2C.Types.Oper.Update }
                            });
                        }
                    }
                }
                break;

            case 10013: // 龙之咆哮：攻击力 +3，本次攻击无法被反击，目标防御力 -3
                if (isAttacker)
                {
                    _battle.AllowCounter = false;
                    ApplyRoarLocked(opponent, extraEffects);
                    int defDelta = cfg.Params.Count > 5 ? cfg.Params[5] : -3;
                    oppRole.InitDef = Math.Max(0, oppRole.InitDef + defDelta);
                    oppRole.MinDef = Math.Max(0, oppRole.MinDef + defDelta);
                    oppRole.MaxDef = Math.Max(0, oppRole.MaxDef + defDelta);
                    oppRole.Def = Math.Max(0, oppRole.Def + defDelta);
                }
                break;
        }

        // 从手牌扣除已打出的战斗牌（客户端 CardContainer._HandCardData 仍保留历史 CardGuid 映射，故不影响 GetCardCost 查询）
        player.Hero.Cards.Remove(cardInfo);
        Console.WriteLine($"[Fight] {player.Nick}({(isAttacker ? "攻" : "守")}) 使用战斗牌 {cardInfo.CardId} (Uid={cardInfo.UniqueId}, Cost={cost}) -> +{rolledBonus} (区间 {minBonus}~{maxBonus}, 剩余费用 {role.Cost})");
    }

    private void TryScheduleAdvanceToAttackDiceLocked(long battleId, int delayMs)
    {
        if (_battle == null || _battle.Proto.BattleId != battleId || _battle.DicePhaseStarted) return;
        _battle.DicePhaseStarted = true;
        _battle.InCardPhase = false;
        _ = RunDelayedAsync(delayMs, () => PromptFightAttackDiceAsync(battleId));
    }

    private async Task PromptFightAttackDiceAsync(long expectedBattleId = 0)
    {
        bool isBotAttacker = false;
        long attackerId = 0;

        await _gate.WaitAsync();
        try
        {
            if (_battle == null || Room == null || Room.State != Room.Types.State.Running) return;
            if (expectedBattleId != 0 && _battle.Proto.BattleId != expectedBattleId) return;
            var curAtk = _battle.AttackerPlayer;
            attackerId = curAtk.Id;
            isBotAttacker = curAtk.IsBot;

            // 关键：无论攻击方是人类、Bot 还是怪物，都必须下发 PredictAction(BattleThrowDiceC2S)！
            // 客户端 FightLogic.ReadyFightThrowDice 收到此包后才会执行 directorManager.CloseReadyLabel() 与 PlayDetachDirect() 把双方从中间拉开到左/右两侧正确站位！
            long sn = NextSn();
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.BattleThrowDiceC2S, PlayerId = curAtk.Id };
            await PushPredictActionLockedAsync(CmdIds.BattleThrowDiceC2S, curAtk.Id, sn, new BattleThrowDiceC2S());
        }
        finally { _gate.Release(); }

        if (isBotAttacker)
        {
            _ = RunDelayedAsync(250, () => ExecuteBattleAttackDiceAsync(0, attackerId, 0));
        }
    }

    public async Task HandleBattleUseCardAsync(long upSn, BattleUseCardC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            if (_battle == null || Room == null || Room.State != Room.Types.State.Running)
            {
                await _sink.SendAckAsync(CmdIds.BattleUseCardS2C, upSn, new BattleUseCardS2C
                {
                    PlayerId = playerId,
                    CardId = 0,
                    NoCard = true
                });
                return;
            }

            bool isAttacker = _battle.AttackerPlayer.Id == playerId;
            bool isDefender = _battle.DefenderPlayer.Id == playerId;
            if ((!isAttacker && !isDefender) || _battle.DicePhaseStarted)
            {
                await _sink.SendAckAsync(CmdIds.BattleUseCardS2C, upSn, new BattleUseCardS2C
                {
                    PlayerId = playerId,
                    CardId = 0,
                    NoCard = true
                });
                return;
            }

            bool alreadyFinished = isAttacker ? _battle.AttackerCardFinished : _battle.DefenderCardFinished;
            if (alreadyFinished)
            {
                await _sink.SendAckAsync(CmdIds.BattleUseCardS2C, upSn, new BattleUseCardS2C
                {
                    PlayerId = playerId,
                    CardId = 0,
                    NoCard = true
                });
                return;
            }

            long battleId = _battle.Proto.BattleId;
            var player = isAttacker ? _battle.AttackerPlayer : _battle.DefenderPlayer;
            var opponent = isAttacker ? _battle.DefenderPlayer : _battle.AttackerPlayer;
            var role = isAttacker ? _battle.Proto.Attacker : _battle.Proto.Defender;
            var oppRole = isAttacker ? _battle.Proto.Defender : _battle.Proto.Attacker;

            long expectedSn = isAttacker ? _battle.AttackerCardActionSn : _battle.DefenderCardActionSn;
            if (!_battle.InCardPhase || expectedSn == 0 || req.Info?.Sn != expectedSn)
            {
                await _sink.RetryActionAsync(CmdIds.BattleUseCardS2C, upSn, new BattleUseCardS2C { PlayerId = playerId });
                return;
            }

            // 1. CardUid == 0 表示玩家点击「确定/结束出牌」
            if (req.CardUid == 0)
            {
                if (isAttacker) _battle.AttackerCardFinished = true;
                else _battle.DefenderCardFinished = true;
                _battle.Proto.CardUseState[playerId] = true;

                await _sink.SendAckAsync(CmdIds.BattleUseCardS2C, upSn, new BattleUseCardS2C
                {
                    PlayerId = playerId,
                    CardId = 0,
                    NoCard = false
                });
                await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = _battle.Proto });
                Console.WriteLine($"[Fight] {player.Nick}({(isAttacker ? "攻" : "守")}) 结束战斗出牌");

                if (_battle.AttackerCardFinished && _battle.DefenderCardFinished)
                {
                    TryScheduleAdvanceToAttackDiceLocked(battleId, 40);
                }
                return;
            }

            // 2. CardUid > 0：校验并打出指定的战斗牌
            var cardInfo = player.Hero.Cards.FirstOrDefault(c => c.UniqueId == req.CardUid);
            CardInfoConfigure cfg = null;
            bool valid = cardInfo != null
                && _configs.Card != null
                && _configs.Card.InfoDict.TryGetValue(cardInfo.CardId, out cfg)
                && IsValidBattleCardForRole(cfg, isAttacker);

            int cost = valid ? GetEffectiveBattleCardCostLocked(player, cardInfo) : int.MaxValue;
            if (!valid || cost > role.Cost)
            {
                Console.WriteLine($"[Fight] 拒绝无效战斗牌操作: player={player.Nick}, cardUid={req.CardUid}, valid={valid}, cost={cost}, residue={role.Cost}");
                await _sink.SendAckAsync(CmdIds.BattleUseCardS2C, upSn, new BattleUseCardS2C
                {
                    PlayerId = playerId,
                    CardId = -1,
                    NoCard = false
                });
                await PromptHumanBattleCardLockedAsync(playerId, isAttacker);
                return;
            }

            // 3. 生效战斗牌并严格按官方顺序同步协议：BattleUseCardS2C ACK -> BattleS2C -> UpdateHeroAttrS2C
            int playedCardId = cardInfo.CardId;
            var extraEffects = new List<HeroAttrEffect>();
            ApplyBattleCardEffectLocked(player, opponent, role, oppRole, isAttacker, cardInfo, cfg, cost, extraEffects);

            await _sink.SendAckAsync(CmdIds.BattleUseCardS2C, upSn, new BattleUseCardS2C
            {
                PlayerId = playerId,
                CardId = IsPveRoom ? cardInfo.UniqueId : playedCardId,
                NoCard = false
            });
            await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = _battle.Proto });

            var attrEffects = new List<HeroAttrEffect> { BuildCardChangeEffect(playerId, player.Hero) };
            attrEffects.AddRange(extraEffects);
            await PushHeroAttrsLockedAsync(playerId, CauseOrigin.Types.source.Card, playedCardId, attrEffects);

            await PromptHumanBattleCardLockedAsync(playerId, isAttacker);
        }
        finally { _gate.Release(); }
    }

    // 官服即使剩余费用为 0 也会再发 5035。真人用 CardUid = 0 确认后才能进入自动掷骰阶段。
    private Task PromptHumanBattleCardLockedAsync(long playerId, bool isAttacker)
    {
        long sn = NextSn();
        if (isAttacker) _battle.AttackerCardActionSn = sn;
        else _battle.DefenderCardActionSn = sn;
        _pending = new PendingAction { Sn = sn, CmdId = CmdIds.BattleUseCardC2S, PlayerId = playerId };
        return PushPredictActionLockedAsync(CmdIds.BattleUseCardC2S, playerId, sn, new BattleUseCardC2S());
    }

    public Task HandleBattleThrowDiceAsync(long upSn, BattleThrowDiceC2S req, long playerId)
    {
        return ExecuteBattleAttackDiceAsync(upSn, playerId, req.DevPoint);
    }

    private async Task ExecuteBattleAttackDiceAsync(long upSn, long playerId, int devPoint)
    {
        bool isBotDefender = false;
        long defenderId = 0;

        await _gate.WaitAsync();
        try
        {
            if (_battle == null || Room == null) return;
            var curAtk = _battle.AttackerPlayer;
            var curDef = _battle.DefenderPlayer;
            var atkRole = _battle.Proto.Attacker;

            int dice;
            if (_sink is not OfflineServer.Net.HostedRoom && devPoint >= 1 && devPoint <= 6)
            {
                dice = devPoint;
            }
            else if (!IsMonsterActor(curAtk) && curAtk.Hero.HeroId == 105 && _padmanNextAtkDiceSix.Remove(curAtk.Id))
            {
                dice = 6;
                var spent = new List<HeroAttrEffect>();
                if (RemoveBuffByIdLocked(curAtk, 1051201, spent))
                    await PushHeroAttrsLockedAsync(curAtk.Id, CauseOrigin.Types.source.Skill, 10512, spent);
            }
            else if (!IsMonsterActor(curAtk) && HasRelic(curAtk, 50059))
            {
                dice = 6; // 50059 交错双鲤：攻击骰点恒为 6
            }
            else if (!IsMonsterActor(curAtk) && HasRelic(curAtk, 50057))
            {
                dice = Random.Shared.Next(2) == 0 ? 1 : 6; // 50057 迷幻海鲜汤：战斗骰点只出 1 或 6
            }
            else
            {
                dice = RollBattleDie(curAtk, curDef);
            }
            if (HasMonsterPassive(curAtk,106311) && dice > 0) dice = Mind(curDef)==0 ? 6 : Math.Max(3,dice);
            dice = LimitWeaknessDie(curAtk, dice);
            await GrantDiceCardsAsync(curAtk, new[] { dice });
            int baseTotalAtk = Math.Max(1, dice + atkRole.InitAtk + _battle.AttackerCardBonusTotal);
            int totalAtk = baseTotalAtk;

            // 10010 全力攻击：逐张独立计算并写回对应 CardCombatBonus，避免多张并算覆盖前张索引（SYS-109）
            if (_battle.PowerAttacks.Count > 0)
            {
                int totalExtraPctAtk = 0;
                foreach (var (idx, pct) in _battle.PowerAttacks)
                {
                    if (idx < 0 || idx >= atkRole.CardCombatBonus.Count || pct <= 0) continue;
                    int eachExtra = Math.Max(1, (int)Math.Round(baseTotalAtk * (pct / 100.0), MidpointRounding.AwayFromZero));
                    atkRole.CardCombatBonus[idx].CardBonus += eachExtra;
                    totalExtraPctAtk += eachExtra;
                }
                _battle.AttackerCardBonusTotal += totalExtraPctAtk;
                totalAtk = baseTotalAtk + totalExtraPctAtk;
            }
            else if (_battle.PowerAttackPercentBonus > 0 && _battle.PowerAttackBonusIndex >= 0 && _battle.PowerAttackBonusIndex < atkRole.CardCombatBonus.Count)
            {
                int extraPctAtk = Math.Max(1, (int)Math.Round(baseTotalAtk * (_battle.PowerAttackPercentBonus / 100.0), MidpointRounding.AwayFromZero));
                atkRole.CardCombatBonus[_battle.PowerAttackBonusIndex].CardBonus += extraPctAtk;
                _battle.AttackerCardBonusTotal += extraPctAtk;
                totalAtk = baseTotalAtk + extraPctAtk;
            }

            // 严格对齐客户端 BattleShowDirector.GetPointInfos 语义：
            // Point = 纯骰子点数(摩西弱点为 0，通常为 1~6)，Atk = 骰点 + 初始攻击力 + 卡牌加成后的最终总攻击力
            atkRole.Point = dice;
            atkRole.Atk = totalAtk;

            var s2c = new BattleThrowDiceS2C { PlayerId = curAtk.Id, Val = dice };
            if (upSn != 0)
                await _sink.SendAckAsync(CmdIds.BattleThrowDiceS2C, upSn, s2c);
            else
                await _sink.SendPushAsync(CmdIds.BattleThrowDiceS2C, s2c);

            // 多刺在攻击骰落定后生效，初始防御只对这一击归零，不改角色本身的防御。
            if (HasStatus(curAtk, 8000501))
            {
                _battle.Proto.Defender.InitDef = 0;
                _battle.Proto.Defender.Def = 0;
                _battle.Proto.Defender.MaxDef = 0;
                _battle.Proto.Defender.MinDef = 0;
                var spent = new List<HeroAttrEffect>();
                RemoveBuffByIdLocked(curAtk, 8000501, spent);
                await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = _battle.Proto.Clone() });
                await PushHeroAttrsLockedAsync(curAtk.Id, CauseOrigin.Types.source.Building, 30005, spent);
            }

            Console.WriteLine($"[Fight] {curAtk.Nick} 攻击骰={dice} + ATK({atkRole.InitAtk}) + 卡牌({_battle.AttackerCardBonusTotal}) = {totalAtk}");

            defenderId = curDef.Id;
            isBotDefender = curDef.IsBot;
        }
        finally { _gate.Release(); }

        // 客户端 OnBattleThrowDiceS2CServerCallBack 会自行 await 攻击骰动画，排在队列后的 BattleChoiceC2S 会在落定瞬间无缝弹出
        _ = RunDelayedAsync(60, async () =>
        {
            await _gate.WaitAsync();
            try
            {
                if (_battle == null || Room == null || Room.State != Room.Types.State.Running) return;
                long sn = NextSn();
                bool noDodge = !_battle.IsFightBackPhase && _madnessNextAttack.Contains(_battle.AttackerPlayer.Id);
                _pending = new PendingAction { Sn = sn, CmdId = CmdIds.BattleChoiceC2S, PlayerId = defenderId };
                await PushPredictActionLockedAsync(CmdIds.BattleChoiceC2S, defenderId, sn, new BattleChoiceC2S { NoDodge = noDodge });
            }
            finally { _gate.Release(); }

            if (isBotDefender)
            {
                _ = RunDelayedAsync(250, () => ExecuteBattleDefendChoiceAsync(0, defenderId, false, 0));
            }
        });
    }

    public Task HandleBattleChoiceAsync(long upSn, BattleChoiceC2S req, long playerId)
    {
        return ExecuteBattleDefendChoiceAsync(upSn, playerId, req.Dodge, req.DevPoint);
    }

    private async Task ExecuteBattleDefendChoiceAsync(long upSn, long playerId, bool dodge, int devPoint)
    {
        await _gate.WaitAsync();
        try
        {
            if (_battle == null || Room == null) return;
            var curAtk = _battle.AttackerPlayer;
            var curDef = _battle.DefenderPlayer;
            var atkRole = _battle.Proto.Attacker;
            var defRole = _battle.Proto.Defender;

            // These monsters normally choose dodge. Keep explicit no-dodge effects authoritative.
            if (IsPveRoom && IsMonsterActor(curDef) && curDef.Hero.HeroId is 1030 or 1040)
                dodge = !(!_battle.IsFightBackPhase && _madnessNextAttack.Contains(curAtk.Id));
            int dice;
            if (dodge && HasMonsterPassive(curDef,104011)) dice = 4;
            else if (_sink is not OfflineServer.Net.HostedRoom && devPoint >= 1 && devPoint <= 6)
            {
                dice = devPoint;
            }
            else if (!IsMonsterActor(curDef) && HasRelic(curDef, 50057))
            {
                dice = Random.Shared.Next(2) == 0 ? 1 : 6;
            }
            else
            {
                dice = RollBattleDie(curDef, curAtk);
            if (dodge && IsPveRoom && curDef.Hero.HeroId == 125)
                    dice = Math.Max(dice, 1 + PrecisionStacks(curDef));
            }

            if (!dodge) dice = LimitWeaknessDie(curDef, dice);
            await GrantDiceCardsAsync(curDef, new[] { dice });
            int damage;
            if (dodge)
            {
                // 严格对齐客户端 BattleShowDirector.DefendDiceSuccess() 规则：
                // 攻方骰出 6 时需守方同样骰出 6 才能闪避，否则守方骰点严格大于攻方骰点即闪避成功
                defRole.Point = dice;
                defRole.Def = 0;
                _battle.DodgeSucceeded = EvaluateLibraryDodgeSuccessLocked(atkRole.Point, dice);
                damage = _battle.DodgeSucceeded ? 0 : atkRole.Atk;
            }
            else
            {
                // 防御判定：Point = 纯骰子点数，Def = 骰点 + 初始防御力 + 防御战斗牌加成，至少承受 1 点伤害
                // 派德曼(105) 突破 10501：攻击骰出 6 时无视对方防御力
                bool padmanIgnoreDef = !IsMonsterActor(curAtk) && curAtk.Hero.HeroId == 105 && HasHeroBreak(curAtk, 10501) && atkRole.Point == 6;
                int defense = defRole.InitDef;
                int totalDef = padmanIgnoreDef ? 0 : Math.Max(0, dice + defense + _battle.DefenderCardBonusTotal);
                defRole.Point = dice;
                defRole.Def = totalDef;
                damage = Math.Max(1, atkRole.Atk - totalDef);
            }

            // SYS-113: 预览帧仅计算增伤不提前消耗新筹码次数，真正扣次延后至 FinalizeSingleStrikeAndNextAsync 提交阶段
            var extraDefEffects = new List<HeroAttrEffect>();
            if (damage > 0)
            {
                damage += GetNewRelicAllDamageBonusLocked(curAtk, curDef, recordUsage: false);
                damage += GetHero308CourageDamageBonusLocked(curAtk);
            }
            if (damage > 0 && IsMonsterActor(curAtk) && Layers(curDef, 1201302) > 0 &&
                _board.GetDistance(curAtk.Hero.NodeId, curDef.Hero.NodeId) > 2) damage = Math.Max(1, damage - 1);
            if (damage > 0)
            {
                damage = ApplyIncomingDamageLocked(curDef, damage, extraDefEffects, battle:true);
            }
            if (extraDefEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(curDef.Id, CauseOrigin.Types.source.Battle, 0, extraDefEffects);
            }

            // 连携仍独立计算并结算；展示合并为本次受击，避免客户端连携动画提前退出后遗留战斗窗口。
            var (chainAllyId, chainDmg) = TryResolvePveChainAttackLocked(curAtk, curDef, damage);
            defRole.Dodge = dodge;
            damage = LimitBranchDamage(curDef, damage);
            chainDmg = Math.Min(chainDmg, Math.Max(0, LimitBranchDamage(curDef, damage + chainDmg) - damage));
            int finalAmount = PreviewMonsterDamage(curDef, damage + chainDmg);
            chainDmg = Math.Min(finalAmount, chainDmg);
            damage = finalAmount - chainDmg;
            defRole.IncHp = -(damage + chainDmg);
            defRole.ChainAttacker = 0;
            defRole.ChainAttackDamage = 0;

            int totalPreviewDmg = damage + chainDmg;
            int newHp = Math.Max(0, curDef.Hero.Hp - totalPreviewDmg);
            bool defAlive = newHp > 0;
            bool mayReply = curDef.Hero.CanCounter;
            if (HasMonsterPassive(curDef, 107112))
                mayReply = newHp * 10 <= curDef.Hero.MaxHp * 6;
            bool needFightBack = !_battle.IsFightBackPhase && defAlive && mayReply && _battle.AllowCounter;
            if (_blueSoulAttacker == curAtk.Id && !_battle.IsFightBackPhase && defAlive) needFightBack = true;
            var counterRelicFx = new List<HeroAttrEffect>();
            needFightBack = TryApplyRelic50103ForceCounterWithEffectsLocked(curDef, _battle.IsFightBackPhase, defAlive, needFightBack, counterRelicFx);
            if (counterRelicFx.Count > 0)
                await PushHeroAttrsLockedAsync(curDef.Id, CauseOrigin.Types.source.SelectRelic, 50103, counterRelicFx);
            if (!needFightBack && ShouldEnableCounterFrom10014PreviewLocked(dodge && _battle.DodgeSucceeded, defAlive))
            {
                needFightBack = true;
            }
            if (!needFightBack && mayReply && ShouldEnableCounterFromTerm60010PreviewLocked(curAtk, curDef, dodge && _battle.DodgeSucceeded, defAlive))
            {
                needFightBack = true;
            }

            _battle.PendingDamage = damage;
            _battle.PendingChainDamage = chainDmg;
            _battle.PendingChainAllyId = chainAllyId;
            _battle.PendingNeedFightBack = needFightBack;

            Console.WriteLine($"[Fight] {curDef.Nick} 选择{(dodge ? "闪避" : "防御")} 骰={dice} + DEF({defRole.InitDef}) + 卡牌({_battle.DefenderCardBonusTotal}) = {defRole.Def}，预计伤害={damage}{(chainDmg > 0 ? $"+连携{chainDmg}" : "")}，剩余HP={newHp}/{curDef.Hero.MaxHp}，反击={needFightBack}");

            // 1. 先下发 BattleChoiceS2C（触发客户端防守骰显示 + PlayApproach 冲刺）
            var s2c = new BattleChoiceS2C
            {
                PlayerId = curDef.Id,
                Val = dice,
                Dodge = dodge,
                ExistFightBack = needFightBack
            };
            if (upSn != 0)
                await _sink.SendAckAsync(CmdIds.BattleChoiceS2C, upSn, s2c);
            else
                await _sink.SendPushAsync(CmdIds.BattleChoiceS2C, s2c);
        }
        finally { _gate.Release(); }

        // 2. 客户端 OnBattleChoiceS2CServerCallBack 串行 await 防守骰+冲刺，150ms 后推 BattleS2C(IsEnd = true) 即可无缝衔接挥砍演出
        //    （注意：仍在 UpdateHeroAttrS2C 真正扣血之前发，客户端串行播完 PlayBattleResult 后才扣血，绝不重复扣血！）
        _ = RunDelayedAsync(150, SendBattleStrikeResultAsync);
    }

    private async Task SendBattleStrikeResultAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_battle == null || Room == null || Room.State != Room.Types.State.Running) return;
            _battle.Proto.IsEnd = true;
            await _sink.SendPushAsync(CmdIds.BattleS2C, new BattleS2C { Battle = _battle.Proto });
        }
        finally { _gate.Release(); }

        // 3. 客户端 OnBattleS2CServerCallBack(IsEnd=true) 会自行串行 await PlayBattleResult() 全程演出，350ms 后推正式血量与退战续走即可实现 0 僵直退场
        _ = RunDelayedAsync(350, FinalizeSingleStrikeAndNextAsync);
    }

    private async Task FinalizeSingleStrikeAndNextAsync()
    {
        bool startFightBack = false;
        Player nextAtk = null;
        Player nextDef = null;
        int fightBackInheritedSteps = 0;

        await _gate.WaitAsync();
        try
        {
            if (_battle == null || Room == null) return;
            var curAtk = _battle.AttackerPlayer;
            var curDef = _battle.DefenderPlayer;
            int damage = _battle.PendingDamage + _battle.PendingChainDamage;
            bool dodgedSuccess = _battle.Proto.Defender.Dodge && _battle.DodgeSucceeded;
            bool needFightBack = _battle.PendingNeedFightBack;

            int oriHp = curDef.Hero.Hp;
            var sharedHp = new List<HeroAttrEffect>();
            damage = CommitMonsterDamage(curDef, damage, sharedHp, previewed: true);
            int minBattleHp = HasMonsterPassive(curAtk, 100312) && oriHp > 1 ? 1 : 0;
            curDef.Hero.Hp = Math.Max(minBattleHp, oriHp - damage);
            int realDmg = oriHp - curDef.Hero.Hp;
            if (realDmg > 0 && curAtk.Hero.HeroId == 111 && !IsMonsterActor(curAtk))
                await PlaceLandTrapLockedAsync(curAtk.Hero.NodeId, 11111, curAtk.Id);
            _playerDamage[curAtk.Id] = _playerDamage.GetValueOrDefault(curAtk.Id) + realDmg;
            bool defAlive = curDef.Hero.Hp > 0;

            var effects = new List<HeroAttrEffect>
            {
                new HeroAttrEffect
                {
                    PlayerId = curDef.Id,
                    Hp = new HeroHpChangeS2C
                    {
                        PlayerId = curDef.Id,
                        ChangeHp = IsPveRoom ? -damage : -realDmg,
                        OriHp = oriHp,
                        CurrHp = curDef.Hero.Hp,
                        RealChangeHp = -realDmg,
                        RealHp = curDef.Hero.Hp,
                        MaxHp = curDef.Hero.MaxHp,
                        Killer = !defAlive ? curAtk.Id : 0
                    }
                }
            };

            effects.AddRange(sharedHp);
            ConsumeDangoAttack(curAtk, effects);
            MonsterAfterStrike(curAtk, curDef, _battle.IsFightBackPhase, realDmg, effects);
            var linkedKilledMonsters = new List<Player>();
            if (realDmg > 0)
            {
                // SYS-113: 实际伤害提交时记录新筹码增伤使用次数，避免预览帧提前耗尽
                GetNewRelicAllDamageBonusLocked(curAtk, curDef, recordUsage: true);
                if (HasMonsterPassive(curAtk, 101311))
                {
                    PutHeroStatus(curAtk, 10131101, 101311, Layers(curAtk, 10131101) + 2, 0, effects);
                    AdjustHeroStats(curAtk, 2, 0, effects);
                }
                ApplyErosion(curAtk, curDef, effects);
                OnMonsterDamagedPlayerForHero307Locked(curAtk, curDef, realDmg, effects);
            }
            if (realDmg > 0) OnAsymmetricalBattleResolvedLocked(curAtk, curDef, !defAlive, effects);
            if (!_battle.IsFightBackPhase && defAlive && IsMonsterActor(curAtk))
                OnTerm60103DeanAttackedProblemStudentLocked(curAtk, curDef, effects);
            if (!defAlive)
            {
                int drop = HandleHeroKilledLocked(curAtk, curDef, effects);
                _battle.Proto.Defender.DropGold = drop;
            }
            else if (realDmg > 0)
            {
                TryTriggerDamagedPassiveLocked(curDef, effects);
            }
            var term60010Fx = new List<HeroAttrEffect>();
            if (dodgedSuccess)
            {
                OnTerm60010DodgeSucceededLocked(curDef, term60010Fx);
                if (term60010Fx.Count > 0 && !needFightBack &&
                    ShouldEnableCounterFromTerm60010PreviewLocked(curAtk, curDef, dodgedSuccess, defAlive))
                {
                    needFightBack = true;
                }
            }
            if (realDmg > 0 && !IsMonsterActor(curAtk)) await OnLuckyStarPlayerDamagedLockedAsync(curAtk, realDmg);
            if (realDmg > 0)
            {
                PropagateSoulLinkDamageLocked(curDef, realDmg, effects, linkedKilledMonsters, curAtk.Id);
            }

            // 50040 缓冲盾牌：受击结算完成后发放（倒地时仅给星币不给治愈）
            ApplyBufferShieldAfterHitLocked(curDef, effects);
            // 结算全部战后命中/闪避/击杀筹码（手电筒/孔雀扇/电流剑/小风车/能量饮料等）
            OnRelicBattleStrikeResolvedLocked(curAtk, curDef, realDmg, dodgedSuccess, !defAlive, effects, linkedKilledMonsters);
            if (defAlive && curDef.Hero.Hp <= 0)
            {
                defAlive = false;
                linkedKilledMonsters.Remove(curDef);
            }
            OnNewRelicBattleResolvedLocked(curAtk, curDef, _battle.IsFightBackPhase, effects);
            var splash = new List<HeroAttrEffect>();
            if (curAtk.Hero.HeroId == 113 && !dodgedSuccess && _battle.PendingDamage > 0)
                ResolveFocusStrike(curAtk, curDef, _battle.PendingDamage, splash, linkedKilledMonsters);
            SpendFoxlightLocked(curAtk, _battle.PendingChainAllyId, effects);
            OnLibraryBattleStrikeResolvedLocked(curAtk, curDef, dodgedSuccess, effects, ref needFightBack);
            if (!defAlive) needFightBack = false;
            ResolveStrikeBuffsLocked(curAtk, curDef, dodgedSuccess, _battle.IsFightBackPhase,
                needFightBack && defAlive && curAtk.Hero.Hp > 0, effects);

            // 角色战后被动结算：
            // 1) 美咲(115) 剑气叠层：自身攻击命中(realDmg>0)或闪避成功(dodgedSuccess)时获得 1 层剑气（上限 3 层）
            if (!IsMonsterActor(curAtk) && curAtk.Hero.HeroId == 115 && curAtk.Hero.Hp > 0 && realDmg > 0)
            {
                int curQi = _misakiSwordQiStacks.GetValueOrDefault(curAtk.Id, 0);
                SetMisakiSwordQiLocked(curAtk, curQi + 1, effects);
            }
            if (!IsMonsterActor(curDef) && curDef.Hero.HeroId == 115 && curDef.Hero.Hp > 0 && dodgedSuccess)
            {
                int curQi = _misakiSwordQiStacks.GetValueOrDefault(curDef.Id, 0);
                SetMisakiSwordQiLocked(curDef, curQi + 1, effects);
            }
            // 2) 帕帕拉(106) 嘬你一口：战斗造成伤害后回复伤害量 50% 的生命值
            if (!IsMonsterActor(curAtk) && curAtk.Hero.HeroId == 106 && curAtk.Hero.Hp > 0 && realDmg > 0
                && (_paparaLifestealThisRound.Contains(curAtk.Id) || curAtk.Hero.Buffs.Values.Any(b => b.BuffId == 1060101)))
            {
                int lifesteal = Math.Max(1, (int)Math.Ceiling(realDmg * 0.5));
                HealWithOverflowLocked(curAtk, lifesteal, effects);
                SyncPaparaLowHpPassiveLocked(curAtk, effects);
            }

            // 20020 丧心病狂结算：主动攻击结束退回 +5 ATK，若未击倒目标则自己被击倒
            if (!_battle.IsFightBackPhase && _madnessNextAttack.Remove(curAtk.Id))
            {
                curAtk.Hero.Attack -= 5;
                RemoveBuffByIdLocked(curAtk, 2002001, effects);
                effects.Add(new HeroAttrEffect { PlayerId = curAtk.Id, Atk = new HeroAtkChangeS2C { PlayerId = curAtk.Id, CurrAtk = curAtk.Hero.Attack } });
                if (defAlive && curAtk.Hero.Hp > 0)
                {
                    int atkOri = curAtk.Hero.Hp;
                    curAtk.Hero.Hp = 0;
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = curAtk.Id,
                        Hp = new HeroHpChangeS2C { PlayerId = curAtk.Id, ChangeHp = -atkOri, OriHp = atkOri, CurrHp = 0, RealChangeHp = -atkOri, RealHp = 0, MaxHp = curAtk.Hero.MaxHp }
                    });
                HandleHeroKilledLocked(null, curAtk, effects);
                }
            }

            bool finished = !needFightBack || !defAlive || curAtk.Hero.Hp <= 0;
            // 21018 同样会回到移动前阶段，结算会清掉这张牌的标记。
            bool fromBlueSoul = _blueSoulAttacker != 0;
            if (finished) EndFestivalBattle(curAtk, curDef, effects);
            await PushHeroAttrsLockedAsync(curAtk.Id, CauseOrigin.Types.source.Battle, 0, effects);
            if (term60010Fx.Count > 0)
            {
                var agilityBuff = curDef.Hero.Buffs.Values.FirstOrDefault(b => b.BuffId == 6001001);
                await PushHeroAttrsLockedAsync(curDef.Id,
                    agilityBuff != null ? CauseOrigin.Types.source.HeroBuff : CauseOrigin.Types.source.RoomTerms,
                    agilityBuff?.UniqueId ?? 60010L, term60010Fx);
            }
            if (splash.Count > 0)
                await PushHeroAttrsLockedAsync(curAtk.Id, CauseOrigin.Types.source.Skill, 11314, splash);
            if (finished)
                await FinishChallengeAsync(_battle.IsFightBackPhase ? curDef : curAtk, _battle.IsFightBackPhase ? curAtk : curDef);
            int deathEventSpawned = await FlushLibrary82016PendingDeathProgressLockedAsync();
            await FlushGardenEggPickupsLockedAsync();
            await FlushPendingBonniePvpInvestigationsLockedAsync();
            if (Room == null || Room.State != Room.Types.State.Running)
            {
                _battle = null;
                return;
            }

            if (!defAlive && IsMonsterActor(curDef))
            {
                await OnMonsterKilledInPveLockedAsync(curAtk, curDef);
            }
            foreach (var km in linkedKilledMonsters)
            {
                await OnMonsterKilledInPveLockedAsync(curAtk, km);
            }

            if (await CheckVictoryLockedAsync())
            {
                _battle = null;
                return;
            }

            if (needFightBack && defAlive && curAtk.Hero.Hp > 0)
            {
                if (IsPveRoom && curDef.Hero.HeroId == 110 && HasHeroBreak(curDef, 11001))
                    _pandaRetaliation[curDef.Id] = realDmg;
                await OnDefenderCounterAttackTriggeredLockedAsync(curDef);
                startFightBack = true;
                nextAtk = curDef;
                nextDef = curAtk;
                fightBackInheritedSteps = _battle.RemainingStepsAfterBattle;
            }
            else
            {
                // 找到当前行动回合的玩家（无论战局结束于主动击还是反击阶段）
                var turnOwner = (_currentTurnIndex >= 0 && _currentTurnIndex < Room.Players.Count)
                    ? Room.Players[_currentTurnIndex]
                    : curAtk;
                int remainSteps = _battle.RemainingStepsAfterBattle;
                _battle = null;
                // 正反击全部结束后再处理弃牌，怪物阶段也不能把超限手牌带到下一轮。
                await ResolvePendingHandLimitsAsync(ContinueAfterBattleAsync);

                async Task ContinueAfterBattleAsync()
                {
                    if (_inMonsterPhase)
                    {
                        // 怪物行动阶段触发的战斗结束后，若刚触发了进度刷怪事件则多留出客户端演出余量
                        int nextDelayMs = deathEventSpawned > 0 ? 1800 : 700;
                        _ = RunDelayedAsync(nextDelayMs, ExecuteNextMonsterTurnAsync);
                    }
                    else if (await TryResumeAfterHero307RemoteBattleLockedAsync(turnOwner, afterSkill: !fromBlueSoul))
                    {
                        return;
                    }
                    else if (await TryResumeAfterAssaultChallengeBattleLockedAsync(turnOwner))
                    {
                        return;
                    }
                    else if (turnOwner?.Hero != null && turnOwner.Hero.Hp > 0 && !_skipLandingAfterBattle)
                    {
                        // 玩家遭遇战结束且仍存活：恢复战前剩余步数继续走完，步数为 0 再结算最终落脚格！
                        _currentMoveRemaining = remainSteps;
                        Console.WriteLine($"[Fight] 战斗结束，{turnOwner.Nick} 恢复剩余步数={_currentMoveRemaining}");
                        await ResumeMovementOrLandLockedAsync(turnOwner);
                    }
                    else
                    {
                        _skipLandingAfterBattle = false;
                        await EndCurrentTurnLockedAsync();
                    }
                }
            }
        }
        finally { _gate.Release(); }

        if (startFightBack && nextAtk != null && nextDef != null)
        {
            int inherited = fightBackInheritedSteps;
            _ = RunDelayedAsync(120, async () =>
            {
                await _gate.WaitAsync();
                try
                {
                    if (Room == null || Room.State != Room.Types.State.Running) return;
                    await StartFightLockedAsync(nextAtk, nextDef, isFightBack: true, allowCounter: false, inheritedRemainingSteps: inherited);
                }
                finally { _gate.Release(); }
            });
        }
    }

    private async Task ResumeMovementOrLandLockedAsync(Player player)
    {
        if (_skipLandingAfterBattle)
        {
            ClearMovementEncountersLocked();
            _skipLandingAfterBattle = false;
            await EndCurrentTurnLockedAsync();
            return;
        }
        if (await TryContinueMovementEncountersLockedAsync(player)) return;
        var pass = _deferredPass;
        _deferredPass = null;
        if (player?.Hero == null || player.Hero.Hp <= 0)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }
        if (_currentMoveRemaining > 0 && pass == (player.Id, player.Hero.NodeId)
            && NeedsPassPrompt(player.Hero))
        {
            await ResolvePassingLandLockedAsync(player);
            return;
        }
        if (_currentMoveRemaining > 0)
        {
            await AdvanceMovementAfterDiceLockedAsync(player);
        }
        else
        {
            await ResolveLandingNodeLockedAsync(player);
        }
    }

    // ==================== 落脚地块结算 ====================

    private async Task ResolveLandingNodeAsync(Player player)
    {
        await _gate.WaitAsync();
        try
        {
            await ResolveLandingNodeLockedAsync(player);
        }
        finally { _gate.Release(); }
    }

    private async Task ResolveLandingNodeLockedAsync(Player player)
    {
        if (Room == null || Room.State != Room.Types.State.Running) return;
        var hero = player.Hero;
        var node = _board.GetNode(hero.NodeId);
        if (node == null)
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        var lt = (LandType)node.LandType;
        if (IsPveRoom && (Room.MapId == 82013 || Room.RoomTerms.Contains(60107)) && HasGourdAt(node.Id))
        {
            await GatherGourdAsync(player);
            if (Room.State != Room.Types.State.Running || await CheckVictoryLockedAsync()) return;
        }
        Console.WriteLine($"[Land] {player.Nick} 落在格子 {node.Id} ({lt})");

        // 落脚效果与投骰累计分开，避免分段移动重复计数。
        var moveRelicEffects = new List<HeroAttrEffect>();
        // Both voluntary and final-step station stops settle in ResolveStopOrContinueLandingLockedAsync.
        if (lt != LandType.FillingStation) await ForestLandingAsync(player);
        OnChipLandingLocked(player, lt, moveRelicEffects);
        ResolveAlleyFog18(player, moveRelicEffects);
        ResolveTerm60013StayLocked(player, moveRelicEffects);
        if (moveRelicEffects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 0, moveRelicEffects);
        }

        // 优先结算该格放置的停留陷阱（2001 钓鱼执法 / 2002 爆破专家 / 2005 便当陷阱）
        if (hero.Hp <= 0 || !IsFloating(player) && await TriggerLandTrapsOnStayLockedAsync(player, node))
        {
            await EndCurrentTurnLockedAsync();
            return;
        }

        switch (lt)
        {
            case LandType.Born:
                if (await ResolveBornUpgradeLockedAsync(player, node)) return;
                if (await CheckVictoryLockedAsync()) return;
                await EndCurrentTurnLockedAsync();
                break;

            case LandType.FillingStation:
            case LandType.Gift:
                await ResolveStopOrContinueLandingLockedAsync(player, node);
                break;

            case LandType.RollGold:
                await TriggerRollGoldLandLockedAsync(player, node);
                break;

            case LandType.DrawCard:
            {
                var drawParams = _configs.GetLandParams(LandType.DrawCard);
                int drawCount = drawParams.Count > 0 ? drawParams[0] : 2;
                if (IsPveRoom) DealLandingCards(player, false);
                else DrawCardsAllowOverflowLocked(player, drawCount, null);
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, new[]
                {
                    BuildCardChangeEffect(player.Id, hero)
                });
                if (!await TryPromptAbandonCardIfOverflowLockedAsync(player, EndCurrentTurnLockedAsync))
                {
                    await EndCurrentTurnLockedAsync();
                }
                break;
            }

            case LandType.Heal:
            {
                if (IsTerm60003RecoveryConverted())
                {
                    var dmgFx = new List<HeroAttrEffect>();
                    DealEventDamageLocked(player, 2, dmgFx);
                    if (dmgFx.Count > 0)
                        await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, dmgFx);
                    await OnTerm60003BadLandLandedLockedAsync();
                    if (await CheckVictoryLockedAsync()) return;
                    await EndCurrentTurnLockedAsync();
                    break;
                }
                var heals = new List<HeroAttrEffect>();
                HealWithOverflowLocked(player, 2, heals);
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, heals);
                await EndCurrentTurnLockedAsync();
                break;
            }

            case LandType.Hospital:
                await TriggerHospitalLandLockedAsync(player, node);
                break;

            case LandType.Pursuit:
                await TriggerPursuitLandLockedAsync(player, node);
                break;

            case LandType.MonsterPursuit:
                await TriggerMonsterPursuitLandLockedAsync(player, node);
                break;

            case LandType.Battery:
                await TriggerBatteryLandLockedAsync(player, node);
                break;

            case LandType.Destiny:
                await TriggerDestinyLandLockedAsync(player, node);
                break;

            case LandType.Lottery:
                await TriggerLotteryLandLockedAsync(player, node);
                break;

            case LandType.Gamble:
                await TriggerGambleLandLockedAsync(player, node);
                break;

            case LandType.Divination:
                await TriggerDivinationLandLockedAsync(player, node);
                break;

            case LandType.PlantBuildingShop:
                await PromptPlantShopAsync(player);
                break;
            case LandType.Vendor:
                await TriggerVendorLandLockedAsync(player, node);
                break;

            case LandType.Gimmick:
                await TriggerGimmickLandLockedAsync(player, node);
                break;

            case LandType.MindTraining:
                await TriggerMindTrainingLandLockedAsync(player, node);
                break;

            case LandType.BloodLoss:
            {
                var effects = new List<HeroAttrEffect>();
                int dmg = ApplyDirectDamageModsLocked(player, 2, effects);
                if (dmg > 0)
                {
                    int ori = hero.Hp;
                    hero.Hp = Math.Max(0, hero.Hp - dmg);
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = IsPveRoom ? -dmg : hero.Hp - ori, OriHp = ori, CurrHp = hero.Hp, RealChangeHp = hero.Hp - ori, RealHp = hero.Hp, MaxHp = hero.MaxHp }
                    });
                    if (hero.Hp == 0) HandleHeroKilledLocked(null, player, effects);
                    else if (hero.Hp < ori) TryTriggerDamagedPassiveLocked(player, effects);
                }
                if (effects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, effects);
                }
                await OnTerm60003BadLandLandedLockedAsync();
                await OnLuckyStarTrapOrBadLandHitLockedAsync(player);
                if (await CheckVictoryLockedAsync()) return;
                await EndCurrentTurnLockedAsync();
                break;
            }

            case LandType.Portal:
            case LandType.Jump:
            {
                int targetPortal = _board.GetOtherPortal(node.Id);
                if (targetPortal != node.Id && _board.GetNode(targetPortal) is { } dest)
                {
                    bool portal = IsPveRoom && lt == LandType.Portal;
                    var effects = new List<HeroAttrEffect>();
                    if (portal) TransportByHeading(player, targetPortal, effects);
                    else SyncSkillPlace(player, dest.Id, -1, dest.NeighborLandIds, effects);
                    await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land,
                        portal ? targetPortal : node.Id, effects);
                }
                await EndCurrentTurnLockedAsync();
                break;
            }

            case LandType.MoveAgain:
            {
                // 仙酿疾行不可与疾行格叠加：停在疾行格上只触发 1 次疾行
                bool drinkOnDash = _pendingXianNiangMoveAgain.Remove(player.Id);
                // 官方疾行格协议：人类推 PredictAction(5043 MoveAgainC2S) 由客户端自动拉起再投骰子（无需手动点移动！）
                await TriggerMoveAgainLandLockedAsync(player);
                if (drinkOnDash) WatchDrinkRoll(player);
                break;
            }

            case LandType.Event:
            {
                // 全员事件格：触发官方 Event.bin 随机事件弹窗与全员结算！
                await TriggerEventLandLockedAsync(player);
                break;
            }

            case LandType.Monster:
            {
                // 怪物格：严格按官方难度 MonsterIds 权重池（如海盗图小偷/海盗鲨鱼）刷出 1 只怪物！
                await TriggerMonsterLandLockedAsync(player, node);
                break;
            }

            case LandType.Shop:
            case LandType.Pveshop:
            {
                // 官方规则 GAME_LAND_SHOP_FREECARDNUMB=1：踩停商店格时先免费抽赠 1 张牌
                int handLimit = DealLimit(Room.MapType);
                int freeCards = IsPveRoom ? DealLandingCards(player, true) : Math.Min(_configs.ShopFreeCardCount, Math.Max(0, handLimit - hero.Cards.Count));
                if (freeCards > 0)
                {
                    if (!IsPveRoom) DrawCardsIntoHero(hero, freeCards, null);
                    await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.ShopOpen, node.Id, new[]
                    {
                        BuildCardChangeEffect(player.Id, hero)
                    });
                }

                if (!player.IsBot)
                {
                    await OpenShopForPlayerLockedAsync(player);
                }
                else
                {
                    // Bot 在商店顺手买 1 张卡（受筹码折扣影响）
                    int price = GetRelicShopCardPriceLocked(player);
                    if (hero.Gold >= price && hero.Cards.Count < handLimit)
                    {
                        int ori = hero.Gold;
                        hero.Gold -= price;
                        DrawCardsIntoHero(hero, 1, null);
                        await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.ShopBuy, node.Id, new[]
                        {
                            new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -price, OriGold = ori, CurrGold = hero.Gold } },
                            BuildCardChangeEffect(player.Id, hero)
                        });
                    }
                    await EndCurrentTurnLockedAsync();
                }
                break;
            }

            case LandType.Relic:
            {
                // 官方筹码商店协议：推送 5249 BuyRelicC2S 弹出筹码商店 -> 购买后进入 5211 筹码三选一！
                await TriggerRelicLandLockedAsync(player);
                break;
            }

            default:
            {
                // 其余未定义格保底发放少量星币，防止任何新地图格卡回合
                int bonus = Random.Shared.Next(1, 5);
                int ori = hero.Gold;
                hero.Gold += bonus;
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Unknown, 0, new[]
                {
                    new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = bonus, OriGold = ori, CurrGold = hero.Gold }
                    }
                });
                await EndCurrentTurnLockedAsync();
                break;
            }
        }
    }

    /// <summary>
    /// 处理出生点/加油站回血与升星。若 PVE 升星后向人类玩家弹出了筹码三选一（等待客户端响应），返回 true 暂停后续回合结束流程。
    /// </summary>
    private async Task<bool> ResolveBornUpgradeLockedAsync(Player player, MapNodeData node)
    {
        var hero = player.Hero;
        var effects = new List<HeroAttrEffect>();
        bool didUpgrade = false;

        // 非对称 1v3 (Mode=7)：挑战方带礼物回到出生点即刻交付计分
        if (Room.MapType == 7 && hero.TeamId == 10 && hero.SpecialScore > 0)
        {
            int delivered = hero.SpecialScore;
            _asymmetricalDeliveredGifts += delivered;
            await _sink.SendPushAsync(CmdIds.GameScoreChangeS2C, new GameScoreChangeS2C
                { TeamId = 10, SpecialScore = _asymmetricalDeliveredGifts });
            int oriScore = hero.SpecialScore;
            hero.SpecialScore = 0;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                SpecialScore = new HeroSpecialScoreChangeS2C { PlayerId = player.Id, ChangeScore = -delivered, OriScore = oriScore, CurrScore = 0 }
            });
            var (winGiftTarget, _, _, _) = GetAsymmetricalWinConfig();
            Console.WriteLine($"[Mode/Asym] {player.Nick} 交付了 {delivered} 份礼物！(总交付={_asymmetricalDeliveredGifts}/{winGiftTarget})");
        }

        // 读取官方 Land.bin[1] 出生点回血值（默认 2 点）与 Upgrade.bin 官方升星门槛/实际扣费
        var bornParams = _configs.GetLandParams(LandType.Born);
        int healVal = bornParams.Count > 0 ? Math.Max(1, bornParams[0]) : 2;
        int needGold = _configs.GetUpgradeGoldNeed(Room.UpgradePlan, hero.Lv);
        int costGold = _configs.GetUpgradeGoldCost(Room.UpgradePlan, hero.Lv);

        HealWithOverflowLocked(player, healVal, effects);

        if (hero.Gold >= needGold && hero.Lv < _currentWinStarTarget)
        {
            if (costGold > 0)
            {
                int oriGold = hero.Gold;
                hero.Gold = Math.Max(0, hero.Gold - costGold);
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = player.Id,
                    Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = hero.Gold - oriGold, OriGold = oriGold, CurrGold = hero.Gold }
                });
            }
            hero.Lv++;
            didUpgrade = true;
            effects.Add(new HeroAttrEffect
            {
                PlayerId = player.Id,
                Lv = new HeroUpLvS2C { PlayerId = player.Id, CurrLv = hero.Lv }
            });
            // PVE 局内升星严格按官方 PVENurturance.bin + STRPVENurturance.bin 兑现该角色当前星级的专属强化
            if (IsPveRoom)
            {
                int pveLv = hero.PveHeroStrengthen?.Level ?? 0;
                var nurtProfile = _configs.GetHeroPveNurturanceProfile(hero.HeroId, pveLv);
                if (nurtProfile.StarBonuses.TryGetValue(hero.Lv, out var sb))
                {
                    if (sb.MoveSpeed != 0) AppendAddMoveSyncEffectLocked(player, effects);
                    if (sb.Gold > 0)
                    {
                        int gOri = hero.Gold;
                        hero.Gold += sb.Gold;
                        effects.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = sb.Gold, OriGold = gOri, CurrGold = hero.Gold } });
                    }
                    if (sb.MaxHp > 0)
                    {
                        int oriHp = hero.Hp;
                        hero.MaxHp += sb.MaxHp;
                        hero.Hp = Math.Min(hero.MaxHp, hero.Hp + sb.MaxHp);
                        effects.Add(new HeroAttrEffect
                        {
                            PlayerId = player.Id,
                            Hp = new HeroHpChangeS2C { PlayerId = player.Id, ChangeHp = hero.Hp - oriHp, OriHp = oriHp, CurrHp = hero.Hp, RealChangeHp = hero.Hp - oriHp, RealHp = hero.Hp, MaxHp = hero.MaxHp }
                        });
                    }
                    if (sb.Atk > 0)
                    {
                        hero.Attack += sb.Atk;
                        effects.Add(new HeroAttrEffect { PlayerId = player.Id, Atk = new HeroAtkChangeS2C { PlayerId = player.Id, CurrAtk = hero.Attack } });
                    }
                    if (sb.Def > 0)
                    {
                        hero.Defense += sb.Def;
                        effects.Add(new HeroAttrEffect { PlayerId = player.Id, Def = new HeroDefChangeS2C { PlayerId = player.Id, CurrDef = hero.Defense } });
                    }
                }
                if (nurtProfile.ReRollPerStar > 0)
                {
                    hero.ReRollNum += nurtProfile.ReRollPerStar;
                    effects.Add(new HeroAttrEffect { PlayerId = player.Id, Reroll = new HeroReRollChangeS2C { PlayerId = player.Id, ReRollNum = hero.ReRollNum } });
                }
            }
            if (Room.MapId == 82014 && hero.Lv == 1) await GrantFirstAlleyStarAsync(player);
            AdvanceNonKillMissionsLocked(MapMissionTarget.Types.Type.RisingStar, 1, player.Id);
            if (Room.MapType == 11) await AdvanceLuckyStarMissionLockedAsync(player, 41001, 1);
            Console.WriteLine($"[Upgrade] {player.Nick} 门槛 {needGold}/实扣 {costGold} 星币(Plan={Room.UpgradePlan}) 升星成功！当前星级={hero.Lv}/{_currentWinStarTarget}");
        }

        if (effects.Count > 0)
        {
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Land, node.Id, effects);
        }

        if (didUpgrade)
        {
            await OnLibrary82016PlayerStarUpgradedLockedAsync();
        }

        // PVE 升星奖励：每升 1 星触发一次「强化筹码三选一」（人类弹窗选择，Bot 自动按体系挑最优筹码）
        if (didUpgrade && IsPveRoom)
        {
            if (!player.IsBot)
            {
                return await PushRelicSelectionPromptLockedAsync(player, forUpgradeStar: true);
            }
            else
            {
                var botOffers = PickRelicOffers(player, 3, forUpgradeStar: true);
                if (botOffers.Count > 0)
                {
                    await GrantAndApplyRelicLockedAsync(player, ChooseBotRelic(player, botOffers));
                }
            }
        }
        return false;
    }

    private async Task OpenShopForPlayerLockedAsync(Player player)
    {
        var effectPool = _configs.GetPublicEffectCards(Room?.MapId ?? 0, Room?.MapType ?? 1);
        var battlePool = _configs.GetPublicBattleCards(Room?.MapId ?? 0, Room?.MapType ?? 1);
        _currentShopOffers = new List<int>();
        _currentShopBought.Clear();
        _playerShopCardPrices.Clear();
        _currentShopAssistPlayer = 0;

        int unitPrice = GetRelicShopCardPriceLocked(player); // 会员推荐信折扣

        // 商店货架严格从官方公共牌池刷新：2 张效果牌 + 1 张战斗牌（帕露南被动战斗牌 +1）
        if (player.Hero.HeroId == 101 && !_shopOpenedBySkill)
        {
            var reward = new List<HeroAttrEffect>();
            AddEdgeGold(player, 1, reward);
            await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.Skill, 10111, reward);
        }
        bool saleTalent = IsPveRoom && Room.Players.Any(p => p.Hero?.HeroId == 101 && HasHeroBreak(p, 10101));
        void AddOfferFrom(List<CardInfoConfigure> src)
        {
            if (src.Count == 0) return;
            int selected = PickPublicIndex(src, c => c.Id, reserveShelf: true);
            if (selected < 0) return;
            _currentShopOffers.Add(src[selected].Id);
            _playerShopCardPrices[_currentShopOffers.Count - 1] = saleTalent && Random.Shared.Next(10) == 0 ? 1 : unitPrice;
        }

        bool sale = player.Hero.Buffs.Values.Any(b => b.BuffId == 3001201);
        bool merchant = saleTalent || player.Hero.HeroId == 101;
        AddOfferFrom(effectPool);
        AddOfferFrom(effectPool);
        if (sale) AddOfferFrom(effectPool);
        AddOfferFrom(battlePool);
        if (sale) AddOfferFrom(battlePool);
        if (merchant && !sale) AddOfferFrom(battlePool);

        await PushCurrentShopPromptLockedAsync(player);
    }

    private async Task PushCurrentShopPromptLockedAsync(Player player)
    {
        int unitPrice = _configs.ShopCardPrice;
        long sn = NextSn();

        if (IsPveRoom)
        {
            var pveShop = new PVEShopBuyC2S
            {
                Gold = unitPrice,
                DisCountGold = unitPrice - GetRelicShopCardPriceLocked(player),
                AssistGold = 5,
                AssistPlayer = _currentShopAssistPlayer,
                IsRemote = _shopOpenedBySkill
            };
            pveShop.Cards.AddRange(_currentShopOffers);
            for (int i = 0; i < _currentShopOffers.Count; i++)
            {
                pveShop.TalentSkillFreeCard.Add(_playerShopCardPrices.GetValueOrDefault(i, unitPrice) == 1);
                pveShop.Alreadys.Add(_currentShopBought.Contains(i));
            }
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.PVEShopBuyC2S, PlayerId = player.Id };
            await PushPredictActionLockedAsync(CmdIds.PVEShopBuyC2S, player.Id, sn, pveShop);
        }
        else
        {
            var pvpShop = new ShopBuyC2S
            {
                Gold = unitPrice,
                IsRemote = _shopOpenedBySkill
            };
            pvpShop.Cards.AddRange(_currentShopOffers);
            for (int i = 0; i < _currentShopOffers.Count; i++)
            {
                pvpShop.Alreadys.Add(_currentShopBought.Contains(i));
            }
            _pending = new PendingAction { Sn = sn, CmdId = CmdIds.ShopBuyC2S, PlayerId = player.Id };
            await PushPredictActionLockedAsync(CmdIds.ShopBuyC2S, player.Id, sn, pvpShop);
        }
    }

    private int ResolveShopOfferIndex(int rawBuyEntry)
    {
        if (rawBuyEntry >= 0 && rawBuyEntry < _currentShopOffers.Count)
        {
            return rawBuyEntry;
        }
        // 兼容直接传 CardId 的测试客户端
        for (int i = 0; i < _currentShopOffers.Count; i++)
        {
            if (_currentShopOffers[i] == rawBuyEntry && !_currentShopBought.Contains(i))
            {
                return i;
            }
        }
        return -1;
    }

    private async Task FinishShopAndContinueLockedAsync(Player player)
    {
        var hero = player.Hero;
        if (Room != null && Room.RoomTerms.Contains(60253) && _currentShopBought.Count == 0 && hero != null)
        {
            var feeFx = new List<HeroAttrEffect>();
            OnTerm60253LeaveShopLocked(player, boughtCard: false, feeFx);
            if (feeFx.Count > 0)
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.RoomTerms, 60253, feeFx);
        }
        if (_shopOpenedBySkill)
        {
            _shopOpenedBySkill = false;
            await PromptCardsOrDiceLockedAsync(player, afterSkill: true, checkSkill: false);
            return;
        }

        if (_currentMoveRemaining > 0)
        {
            // 路过商店关店后继续走完剩余步数！
            await AdvanceMovementAfterDiceLockedAsync(player);
            return;
        }

        await EndCurrentTurnLockedAsync();
    }

    public async Task HandleShopBuyAsync(long upSn, ShopBuyC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            if (player?.Hero == null || Room == null)
            {
                await _sink.SendAckAsync(CmdIds.ShopBuyS2C, upSn, new ShopBuyS2C { PlayerId = playerId });
                return;
            }
            var hero = player.Hero;
            int handLimit = _configs.GetHandCardLimit(Room.MapType);
            int unitPrice = GetRelicShopCardPriceLocked(player);
            var boughtIndices = new List<int>();
            var effects = new List<HeroAttrEffect>();

            foreach (int raw in req.BuyCards)
            {
                int idx = ResolveShopOfferIndex(raw);
                if (idx < 0 || _currentShopBought.Contains(idx)) continue;
                int cardId = _currentShopOffers[idx];
                if (hero.Gold >= unitPrice && hero.Cards.Count < handLimit)
                {
                    int ori = hero.Gold;
                    hero.Gold -= unitPrice;
                    hero.Cards.Add(CreateCardInfo(cardId));
                    _currentShopBought.Add(idx);
                    boughtIndices.Add(idx);
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -unitPrice, OriGold = ori, CurrGold = hero.Gold }
                    });
                }
            }
            if (boughtIndices.Count > 0)
            {
                effects.Add(BuildCardChangeEffect(player.Id, hero));
            }

            var s2c = new ShopBuyS2C { PlayerId = playerId };
            s2c.BuyCards.AddRange(boughtIndices);
            s2c.Cards.AddRange(_currentShopOffers);
            for (int i = 0; i < _currentShopOffers.Count; i++)
            {
                s2c.Alreadys.Add(_currentShopBought.Contains(i));
            }
            await _sink.SendAckAsync(CmdIds.ShopBuyS2C, upSn, s2c);

            if (effects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.ShopBuy, 0, effects);
            }

            await FinishShopAndContinueLockedAsync(player);
        }
        finally { _gate.Release(); }
    }

    public async Task HandlePveShopBuyAsync(long upSn, PVEShopBuyC2S req, long playerId)
    {
        await _gate.WaitAsync();
        try
        {
            var player = GetPlayer(playerId);
            if (player?.Hero == null || Room == null || _pending?.CmdId != CmdIds.PVEShopBuyC2S ||
                _pending.PlayerId != playerId || IsStaleTurnPrompt(CmdIds.PVEShopBuyC2S, playerId, req.Info?.Sn))
            {
                // 错误的关店成功回包会清掉房间的待操作记录，使合法购买和超时接管都无法继续。
                await _sink.RetryActionAsync(CmdIds.PVEShopBuyS2C, upSn, new PVEShopBuyS2C { PlayerId = playerId });
                return;
            }
            var hero = player.Hero;
            int handLimit = _configs.GetHandCardLimit(Room.MapType);
            int unitPrice = GetRelicShopCardPriceLocked(player);
            var boughtIndices = new List<int>();
            var effects = new List<HeroAttrEffect>();

            long transferredTo = 0;
            // 1. PVE 商店 ATM 转账给队友
            if (req.AssistPlayer > 0 && req.AssistPlayer != player.Id && _currentShopAssistPlayer == 0)
            {
                var ally = GetPlayer(req.AssistPlayer);
                int transfer = 5;
                if (ally?.Hero != null && hero.Gold >= transfer)
                {
                    transferredTo = _currentShopAssistPlayer = ally.Id;
                    int myOri = hero.Gold;
                    int allyOri = ally.Hero.Gold;
                    hero.Gold -= transfer;
                    ally.Hero.Gold += transfer;
                    effects.Add(new HeroAttrEffect { PlayerId = player.Id, Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -transfer, OriGold = myOri, CurrGold = hero.Gold } });
                    effects.Add(new HeroAttrEffect { PlayerId = ally.Id, Gold = new HeroGoldChangeS2C { PlayerId = ally.Id, ChangeGold = transfer, OriGold = allyOri, CurrGold = ally.Hero.Gold } });
                    OnRelicAtmTransferLocked(player, ally, effects);
                    OnTerm60154TransferLocked(player, effects);
                if (player.Hero.HeroId == 101 && HasHeroBreak(player, 10101))
                {
                    var eligible = Enumerable.Range(0, _currentShopOffers.Count)
                        .Where(i => !_currentShopBought.Contains(i) && _playerShopCardPrices.GetValueOrDefault(i, unitPrice) > 1).ToArray();
                    if (eligible.Length > 0) _playerShopCardPrices[eligible[Random.Shared.Next(eligible.Length)]] = 1;
                }
                }
            }

            // 2. 购买选中的商品索引（默认 3 星币，50045 会员卡折后 1 星币）
            foreach (int raw in req.BuyCards)
            {
                int idx = ResolveShopOfferIndex(raw);
                if (idx < 0 || _currentShopBought.Contains(idx)) continue;
                int cardId = _currentShopOffers[idx];
                if (!PublicCardAvailable(cardId, hero, false, false)) continue;
                int price = _playerShopCardPrices.GetValueOrDefault(idx, unitPrice) == 1
                    ? Math.Max(0, 1 - (_configs.ShopCardPrice - unitPrice)) : unitPrice;
                bool openPveShop = IsPveRoom && _pending?.CmdId == CmdIds.PVEShopBuyC2S
                    && _pending.PlayerId == player.Id;
                if (hero.Gold >= price && (openPveShop || hero.Cards.Count < handLimit))
                {
                    int ori = hero.Gold;
                    hero.Gold -= price;
                    hero.Cards.Add(CreateCardInfo(cardId));
                    NormalizeHeroCards(hero);
                    if (openPveShop && hero.Cards.Count(c => !c.IsTemp) > handLimit)
                        _shopOverflowUntilTurnEnd.Add(player.Id);
                    _currentShopBought.Add(idx);
                    boughtIndices.Add(idx);
                    effects.Add(new HeroAttrEffect
                    {
                        PlayerId = player.Id,
                        Gold = new HeroGoldChangeS2C { PlayerId = player.Id, ChangeGold = -price, OriGold = ori, CurrGold = hero.Gold }
                    });
                }
            }
            if (boughtIndices.Count > 0)
            {
                effects.Add(BuildCardChangeEffect(player.Id, hero));
            }

            // 售罄后仍可转账，等玩家主动关店。
            bool closeShop = req.IsClose;

            var s2c = new PVEShopBuyS2C
            {
                PlayerId = playerId,
                AssistPlayer = closeShop ? _currentShopAssistPlayer : transferredTo,
                IsClose = closeShop
            };
            s2c.BuyCards.AddRange(boughtIndices);
            s2c.Cards.AddRange(_currentShopOffers);
            for (int i = 0; i < _currentShopOffers.Count; i++)
            {
                s2c.Alreadys.Add(_currentShopBought.Contains(i));
            }
            await _sink.SendAckAsync(CmdIds.PVEShopBuyS2C, upSn, s2c);

            if (effects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(player.Id, CauseOrigin.Types.source.ShopBuy, 0, effects);
            }

            if (closeShop)
            {
                await FinishShopAndContinueLockedAsync(player);
            }
            else
            {
                // 玩家买了部分牌尚未点“返回”，继续推最新商店货架状态让其可继续买或点返回
                await PushCurrentShopPromptLockedAsync(player);
            }
        }
        finally { _gate.Release(); }
    }

    // ==================== 通用辅助弹窗响应（防止任何地块操作卡死） ====================

    public async Task HandleGenericActionCloseAsync(int s2cCmdId, long upSn, IMessage resp)
    {
        await _gate.WaitAsync();
        try
        {
            await _sink.SendAckAsync(s2cCmdId, upSn, resp);
            if (Room != null && Room.State == Room.Types.State.Running)
            {
                await EndCurrentTurnLockedAsync();
            }
        }
        finally { _gate.Release(); }
    }

    // ==================== Bot 自动行动 ====================

    private async Task ExecuteBotTurnAsync(long botId)
    {
        await _gate.WaitAsync();
        try
        {
            if (Room == null || Room.State != Room.Types.State.Running) return;
            var bot = GetPlayer(botId);
            if (bot?.Hero == null) return;

            var rolls = new List<int>();
            await BotEncourageAsync(bot);
            bool forceDir = ConsumeFreeRoll(bot);
            bool charging = _charges.TryGetValue(bot.Id, out var charge);
            bool controlled = _turnFixedDice.Remove(bot.Id, out int fixedPoint) || charging;
            bool usedDouble = !controlled && ((_turnDoubleDice.Remove(bot.Id, out bool dbl) && dbl) || _lukaDice.Contains(bot.Id));
            if (controlled)
            {
                _lukaDice.Remove(bot.Id);
                rolls.Add(charging ? charge.Points : Math.Clamp(fixedPoint, 1, 6));
                if (charging && IsPveRoom) CollectChargeMonsters(bot, charge);
            }
            else if (usedDouble)
            {
                RollDoubleMove(bot, rolls);
                var buffEffects = new List<HeroAttrEffect>();
                if (RemoveBuffByIdLocked(bot, 3000201, buffEffects) && buffEffects.Count > 0)
                {
                    await PushHeroAttrsLockedAsync(bot.Id, CauseOrigin.Types.source.Unknown, 21003, buffEffects);
                }
            }
            else
            {
                rolls.Add(RollMovementDie());
            }
            int moveBonus = charging || (controlled && IsPveRoom) ? 0 : await ConsumeMoveBonusAsync(bot);
            int totalMove = Math.Max(1, rolls.Sum() + moveBonus);
            bot.Hero.MovePoint = totalMove;
            _currentMoveRemaining = totalMove;

            var s2c = new ThrowDiceS2C { PlayerId = bot.Id, MovePoint = totalMove, IsControlMovePoint = controlled, ForceDir = forceDir };
            s2c.Vals.AddRange(rolls);
            Console.WriteLine($"[Bot] {bot.Nick} 掷出 [{string.Join("+", rolls)}]{(moveBonus != 0 ? $"+{moveBonus}" : "")} = {totalMove} 点");
            await _sink.SendPushAsync(CmdIds.ThrowDiceS2C, s2c);
            await GrantDiceCardsAsync(bot, rolls);
            await OnPlayerMoveDiceRolledLockedAsync(bot, totalMove);
        }
        finally { _gate.Release(); }

        await RunDelayedAsync(450, async () =>
        {
            await _gate.WaitAsync();
            try
            {
                var bot = GetPlayer(botId);
                if (bot?.Hero == null || Room == null || Room.State != Room.Types.State.Running) return;
                await AdvanceMovementAfterDiceLockedAsync(bot);
            }
            finally { _gate.Release(); }
        });
    }

    // ==================== 胜负与回合切换 ====================

    private Task EndCurrentTurnLockedAsync() => EndTurnWithDropsAsync(false);

    private async Task EndTurnWithDropsAsync(bool resumedAfterDiscard)
    {
        if (!IsPveRoom && _pendingHandLimits.Count != 0 && Room?.State == Room.Types.State.Running)
        {
            await ResolvePendingHandLimitsAsync(EndCurrentTurnLockedAsync);
            return;
        }
        _deferredPass = null;
        ClearMovementEncountersLocked();
        if (Room != null && Room.State == Room.Types.State.Running && _currentTurnIndex >= 0 && _currentTurnIndex < Room.Players.Count)
        {
            var curPlayer = Room.Players[_currentTurnIndex];
            if (IsPveRoom && curPlayer.Hero != null)
            {
                _currentMoveRemaining = 0;
                _freeMoveSeat = null;
                ClearMovePreview();
            }
            if (_pendingXianNiangMoveAgain.Remove(curPlayer.Id) && curPlayer.Hero != null && curPlayer.Hero.Hp > 0)
            {
                await TriggerMoveAgainLandLockedAsync(curPlayer, fromLand: false);
                WatchDrinkRoll(curPlayer);
                return;
            }
            if (_turnExtraEvent.Remove(curPlayer.Id) && curPlayer.Hero?.Hp > 0)
            {
                if (!await CheckVictoryLockedAsync()) await TriggerEventLandLockedAsync(curPlayer);
                return;
            }
            bool purchasedExcess = _shopOverflowUntilTurnEnd.Remove(curPlayer.Id);
            if (!IsPveRoom && (purchasedExcess || (curPlayer.Hero?.Hp > 0 && HasRelic(curPlayer, 50094))) &&
                await ResolveHandOverflowAsync(curPlayer, EndCurrentTurnLockedAsync)) return;
            if (!resumedAfterDiscard && curPlayer.Hero?.HeroId == 129 && curPlayer.Hero.Hp > 0)
            {
                await FinishAbyssTurnAsync(curPlayer);
                if (Room.State != Room.Types.State.Running || await CheckVictoryLockedAsync()) return;
            }
            if (Room.MapId == 82015 && !Room.SkipStory && LivingMonsters(1050).Any(m => HasStatus(m, 2102101)))
            {
                _bossDefeated = true;
                if (await CheckVictoryLockedAsync()) return;
            }
            if (!resumedAfterDiscard && Room.MapId == 82017)
            {
                await SwordHeroEndAsync(curPlayer);
                if (Room.State != Room.Types.State.Running || await CheckVictoryLockedAsync()) return;
            }
            // End strikes can themselves grant cards. A human reply must not repeat the strikes.
            if (IsPveRoom && !resumedAfterDiscard && curPlayer.Hero?.Hp > 0 &&
                await ResolveHandOverflowAsync(curPlayer, () => EndTurnWithDropsAsync(true))) return;
            if (curPlayer.Hero?.Hp > 0 && await OfferRestockAsync(curPlayer)) return;
            // 结算回合末诅咒手牌与回合末筹码钩子
            await ResolveEndOfTurnCurseCardsLockedAsync(curPlayer);
            var endEffects = new List<HeroAttrEffect>();
            if (Room.MapId == 82014 && curPlayer.Hero?.Hp > 0)
                CountDownModification(curPlayer, endEffects);
            if (curPlayer.Hero?.Hp > 0 && Layers(curPlayer, 10490101) > 0)
                DealEventDamageLocked(curPlayer, 2, endEffects);
            DecayFoodPoisonOnActionEndLocked(curPlayer, endEffects);
            DecayLanDestinyOnActionEndLocked(curPlayer, endEffects);
            DecayKingPowerOnActionEndLocked(curPlayer, endEffects);
            DecayCurrentActionMonsterAndCardStatusesOnActionEndLocked(curPlayer, endEffects);
            if (curPlayer.Hero?.Hp > 0 && curPlayer.Hero.MarkNum > 0)
                AddMarkStacksLocked(curPlayer, -1, endEffects);
            OnRelicTurnEndLocked(curPlayer, endEffects);
            OnTerm60156TurnEndLocked(curPlayer, endEffects);
            var pursuit = _academyPursuit;
            _academyPursuit = null;
            if (_lastMovePointByPlayer.Remove(curPlayer.Id, out int movedSteps) && ShouldPlaceTerm60014Trap(movedSteps) && curPlayer.Hero?.Hp > 0)
            {
                int tile = curPlayer.Hero.NodeId;
                if (!AcademyElection || pursuit != (curPlayer.Id, tile) ||
                    !_landTraps.TryGetValue(tile, out var traps) || !traps.Any(t => t.SummonId == 2005))
                    await PlaceLandTrapLockedAsync(tile, 2005, curPlayer.Id);
            }
            if (endEffects.Count > 0)
            {
                await PushHeroAttrsLockedAsync(curPlayer.Id, CauseOrigin.Types.source.Unknown, 0, endEffects);
            }
            await FlushGardenEggPickupsLockedAsync();
            await ClearTurnTempBonusesLockedAsync(curPlayer.Id);
            await TickMoneyBombLockedAsync(curPlayer);
            await FlushGardenEggPickupsLockedAsync();
            if (await CheckVictoryLockedAsync()) return;
        }
        _pending = null;
        _currentTurnIndex++;
        _ = RunDelayedAsync(350, StartCurrentPlayerTurnAsync);
    }

    private int HandleHeroKilledLocked(Player killer, Player victim, List<HeroAttrEffect> effects)
    {
        bool victimIsMonster = IsMonsterActor(victim);
        if (victimIsMonster) FestivalDefeat(killer, victim, effects);
        OnChipDeath(killer, victim, effects);
        ClearDefeatedSkillEffects(killer, victim, effects);
        if (!victimIsMonster) ClearSpentCardEffects(victim, effects);
        if (!victimIsMonster)
        {
            victim.Hero.ReviveRoundNum = 2;
            if (victim.Hero.MarkNum > 0)
                AddMarkStacksLocked(victim, -victim.Hero.MarkNum, effects);
            if (!IsPveRoom)
            {
                if (_vulnerableCaster.Remove(victim.Id, out long ownerId))
                {
                    RemoveBuffByIdLocked(victim, 1140101, effects);
                    if (GetPlayer(ownerId) is { } owner) AddEdgeGold(owner, 4, effects);
                }
                if (victim.Hero.HeroId == 301)
                {
                    RemoveBuffByIdLocked(victim, 3010101, effects);
                    foreach (var other in Room.Players.Concat(Room.Monsters).Where(x => x.Hero != null))
                        RemoveBuffByIdLocked(other, 3010102, effects);
                }
                ClearDescentLocked(victim, effects);
            }
            if (IsPveRoom)
            {
                ClearDescentLocked(victim, effects);
                AddCureStacksLocked(victim, -victim.Hero.CureNum, effects);
                ConsumeRedHeatLocked(victim, effects);
                DropGardenEggsOnPlayerDeathLocked(victim, effects);
            }
            // 美咲(115) 被击倒后清除所有剑气层数与剑气攻击加成
            if (victim.Hero.HeroId == 115)
            {
                SetMisakiSwordQiLocked(victim, 0, effects);
            }
            // 帕帕拉(106) 倒地后清除半血增攻被动与图标
            else if (victim.Hero.HeroId == 106)
            {
                SyncPaparaLowHpPassiveLocked(victim, effects);
            }
            // 阿兰娜(103) 倒地后清除鼓起勇气被动并记为受过伤
            else if (victim.Hero.HeroId == 103)
            {
                _alanaDamagedSinceLastTurn.Add(victim.Id);
                SetAlanaCourageLocked(victim, false, effects);
            }
            SyncRelicPanel(victim, effects);
            ClearCangliDrinkBuffsOnDeathLocked(victim, effects);
            OnLibrary82016PlayerKilledLocked(victim, effects);
            OnNewRelicOwnerKilledLocked(victim, effects);
        }
        OnActorKilledForHero307And308Locked(killer, victim, effects);
        if (!victimIsMonster)
        {
            if (Room.MapType == 7)
            {
                OnAsymmetricalPlayerKilledLocked(killer, victim, effects);
            }
            if (Room.MapType == 11) _pendingLuckyStar.Enqueue((victim, 0));
            if (Room.MapType == 11 && killer?.Hero != null && !IsMonsterActor(killer) && killer.Hero.TeamId != victim.Hero.TeamId)
            {
                AdvanceLuckyStarScoreLocked(killer, 1);
            }
            if (!IsPveRoom && victim.Id == _bountyStarChosenId)
            {
                _bountyStarChosenId = 0;
                RemoveBuffByIdLocked(victim, 10002, effects);
                if (killer?.Hero != null && !IsMonsterActor(killer) && killer.Id != victim.Id)
                {
                    int kOri = killer.Hero.Gold;
                    killer.Hero.Gold += 6;
                    effects.Add(new HeroAttrEffect { PlayerId = killer.Id, Gold = new HeroGoldChangeS2C { PlayerId = killer.Id, ChangeGold = 6, OriGold = kOri, CurrGold = killer.Hero.Gold } });
                }
            }
        }
        if (killer != null)
        {
            _playerKills[killer.Id] = _playerKills.GetValueOrDefault(killer.Id) + 1;
        }
        _playerDeaths[victim.Id] = _playerDeaths.GetValueOrDefault(victim.Id) + 1;

        // Keep death progression, kill counters and on-death chips, but no PvP wallet transfer.
        if (IsPveRoom && !victimIsMonster) return 0;
        int drop = victimIsMonster ? Math.Max(0, victim.Hero.Gold) : Math.Max(1, victim.Hero.Gold / 2);
        if (victim.Hero.Gold > 0)
        {
            int vOri = victim.Hero.Gold;
            victim.Hero.Gold = Math.Max(0, victim.Hero.Gold - drop);
            effects.Add(new HeroAttrEffect
            {
                PlayerId = victim.Id,
                Gold = new HeroGoldChangeS2C { PlayerId = victim.Id, ChangeGold = -drop, OriGold = vOri, CurrGold = victim.Hero.Gold }
            });
            if (killer?.Hero != null)
            {
                int kOri = killer.Hero.Gold;
                killer.Hero.Gold += drop;
                effects.Add(new HeroAttrEffect
                {
                    PlayerId = killer.Id,
                    Gold = new HeroGoldChangeS2C { PlayerId = killer.Id, ChangeGold = drop, OriGold = kOri, CurrGold = killer.Hero.Gold }
                });
            }
        }
        return drop;
    }

    private async Task<bool> CheckVictoryLockedAsync()
    {
        if (Room == null || Room.State != Room.Types.State.Running) return false;

        if (IsPveRoom)
        {
            // PVE 仅按进度/回合耗尽（或地图专属失败条件）判负，全员倒地不直接判负，等待下一轮复活倒计时/怀表/希罗【从头开始】
            if ((HasProgressClock || IsLibrary82016Room) && _libPendingDeathProgressDelta > 0)
            {
                await FlushLibrary82016PendingDeathProgressLockedAsync();
                if (Room.State == Room.Types.State.Finish) return true;
            }
            if (Room.MapId == 82013) await UpdateDragonObjectiveProgressAsync();
            if (!_bossDefeated) return false;
            var mvp = Room.Players
                .OrderByDescending(p => _playerDamage.GetValueOrDefault(p.Id))
                .ThenByDescending(p => p.Hero.Gold)
                .First();
            await FinishGameLockedAsync(mvp.Id);
            return true;
        }

        // 非对称 1v3 (Mode=7)：按官方 AsymmetricalBattle 配置判定交付 7 份/全员倒地/达到守卫胜轮次
        if (Room.MapType == 7)
        {
            var (winGifts, defenderWinRound, _, _) = GetAsymmetricalWinConfig();
            if (_asymmetricalDeliveredGifts >= winGifts)
            {
                var winChallenger = Room.Players.FirstOrDefault(p => p.Hero?.TeamId == 10) ?? Room.Players[0];
                await FinishGameLockedAsync(winChallenger.Id);
                return true;
            }
            bool allAttackersDown = Room.Players.Any(p => p.Hero != null && p.Hero.TeamId == 10) &&
                Room.Players.Where(p => p.Hero != null && p.Hero.TeamId == 10).All(p => p.Hero.Hp <= 0);
            if (allAttackersDown || Room.Round >= defenderWinRound)
            {
                var winDefender = Room.Players.FirstOrDefault(p => p.Hero?.TeamId == 20) ?? Room.Players[0];
                await FinishGameLockedAsync(winDefender.Id);
                return true;
            }
            return false;
        }

        // 幸运星模式 (Mode=11)：按官方 LuckyStarBattle.bin 集满 7 颗幸运星获胜
        if (Room.MapType == 11)
        {
            int winStars = GetLuckyStarWinScore();
            var winTeam = Room.GameLuckyStar.FirstOrDefault(kv => kv.Value >= winStars);
            if (winTeam.Value >= winStars)
            {
                var luckyWinner = Room.Players.FirstOrDefault(p => p.Hero != null && p.Hero.TeamId == winTeam.Key) ?? Room.Players[0];
                await FinishGameLockedAsync(luckyWinner.Id);
                return true;
            }
            return false;
        }

        var winner = Room.Players.FirstOrDefault(p => p.Hero.Lv >= _currentWinStarTarget);
        if (winner == null) return false;
        await FinishGameLockedAsync(winner.Id);
        return true;
    }

    private Task FinishGameByScoreLockedAsync()
    {
        var winner = Room.Players
            .OrderByDescending(p => p.Hero.Lv)
            .ThenByDescending(p => p.Hero.Gold)
            .First();
        return FinishGameLockedAsync(winner.Id);
    }

    private async Task FinishGameLockedAsync(long winnerId)
    {
        if (_activeWalk != null) await FlushWalkAsync(_activeWalk);
        if (Room == null || Room.State == Room.Types.State.Finish) return;
        Room.State = Room.Types.State.Finish;

        var ranked = Room.Players
            .OrderByDescending(p => p.Id == winnerId ? 1 : 0)
            .ThenByDescending(p => p.Hero.Lv)
            .ThenByDescending(p => p.Hero.Gold)
            .ToList();

        var finish = new GameFinishS2C
        {
            RoomId = Room.Id,
            Winer = winnerId,
            FinishTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            MapType = Room.MapType,
            Version = "3.3.0"
        };
        for (int i = 0; i < ranked.Count; i++)
        {
            finish.Rank[ranked[i].Id] = i + 1;
        }

        Console.WriteLine($"[Battle] 对局结束！胜者={GetPlayer(winnerId)?.Nick} (Id={winnerId})");
        await _sink.SendPushAsync(CmdIds.GameFinishS2C, finish);
    }

    public GetHeroInfoS2C BuildHeroInfo(long targetPlayerId)
    {
        var actor = GetActor(targetPlayerId);
        int cd = 0;
        if (actor?.Hero != null)
        {
            int sk = GetPlayerActiveSkillId(actor);
            if (sk > 0) cd = actor.Hero.SkillCds.GetValueOrDefault(sk, 0);
        }
        return new GetHeroInfoS2C
        {
            PlayerId = targetPlayerId,
            KillCount = _playerKills.GetValueOrDefault(targetPlayerId),
            TotalDie = _playerDeaths.GetValueOrDefault(targetPlayerId),
            TotalDamage = _playerDamage.GetValueOrDefault(targetPlayerId),
            TotalInjured = 0,
            TreatmentScore = 0,
            Cd = cd
        };
    }

    // ==================== 内部工具方法 ====================

    private long NextSn() => Interlocked.Increment(ref _nextSn);

    private Player GetPlayer(long id) => Room?.Players.FirstOrDefault(p => p.Id == id);

    private int GetPlayerPreferredAdorn(Player p, int heroId)
    {
        if (p != null && p.RoleCard.TryGetValue(heroId, out var rc) && rc.UseAdorn != 0)
            return rc.UseAdorn;
        return _configs.GetDefaultStandingPaintingItemId(heroId);
    }

    private CardInfo CreateCardInfo(int cardId)
    {
        var cfg = _configs.Card?.InfoDict.GetValueOrDefault(cardId);
        return new CardInfo
        {
            UniqueId = Interlocked.Increment(ref _nextCardUid),
            CardId = cardId,
            BattleCost = cfg?.Cost ?? 1
        };
    }

    private void DrawCardsIntoHero(Hero hero, int count, CardType? filterType)
    {
        int mapId = Room?.MapId ?? 0;
        int mapType = Room?.MapType ?? 1;
        int limit = DealLimit(mapType);
        var pool = _configs.GetPublicDeckCards(mapId, mapType, filterType);
        if (pool.Count == 0) pool = _configs.GetPublicDeckCards(mapId, mapType, null);
        if (pool.Count == 0) return;

        DealFromPublicPool(hero, pool, count, limit);
        if (IsPveRoom) NormalizeHeroCards(hero);
    }

    private void DrawCombatCardsIntoHero(Hero hero, int count)
    {
        int mapId = Room?.MapId ?? 0;
        int mapType = Room?.MapType ?? 1;
        int limit = DealLimit(mapType);
        var pool = _configs.GetPublicBattleCards(mapId, mapType, null);
        if (pool.Count == 0) return;

        DealFromPublicPool(hero, pool, count, limit);
        if (IsPveRoom) NormalizeHeroCards(hero);
    }

    private static bool IsHeldOnlyCard(int id) => id == 21022;

    private List<int> GetUsableEffectCardIds(Hero hero)
    {
        var result = new List<int>();
        if (hero == null || _configs.Card == null) return result;
        var caster = GetPlayer(hero.PlayerId) ?? Room?.Players.FirstOrDefault(p => ReferenceEquals(p.Hero, hero));
        if (caster == null) return result;
        foreach (var c in hero.Cards)
        {
            if (HasPlayableTargetForCard(caster, c.CardId))
            {
                result.Add(c.CardId);
            }
        }
        return result.Distinct().ToList();
    }

    private HeroAttrEffect BuildCardChangeEffect(long playerId, Hero hero)
    {
        if (IsPveRoom) NormalizeHeroCards(hero);
        var cc = new HeroCardChangeS2C { PlayerId = playerId };
        cc.Cards.AddRange(hero.Cards);
        return new HeroAttrEffect { PlayerId = playerId, Card = cc };
    }

    private static HeroPlace BuildHeroPlace(Hero hero)
    {
        var hp = new HeroPlace { NodeId = hero.NodeId, BackNodeId = hero.BackNodeId };
        hp.FrontNodeIds.AddRange(hero.FrontNodeIds);
        return hp;
    }

    private Task PushPredictActionLockedAsync(int actionCmdId, long playerId, long sn, IMessage data)
    {
        Task Send() => _sink.SendPushAsync(CmdIds.PredictActionS2C, BuildPrompt(actionCmdId, playerId, sn, data));
        if (IsPveRoom || _pendingHandLimits.Count == 0 || actionCmdId == CmdIds.AbandonCardC2S || _battle != null) return Send();

        // 击杀触发的调查可能发生在战斗中。等到下一次操作前再插入弃牌，随后恢复原请求和序号。
        var pending = _pending;
        return ResolvePendingHandLimitsAsync(() =>
        {
            _pending = pending;
            return Send();
        });
    }

    private PredictActionS2C BuildPrompt(int actionCmdId, long playerId, long sn, IMessage data)
    {
        var pa = new PredictActionS2C { RoomRound = Room?.Round ?? 1 };
        pa.Actions.Add(new party.model.Action
        {
            Id = actionCmdId,
            PlayerId = playerId,
            Sn = sn,
            Data = ByteString.CopyFrom(data.ToByteArray()),
            NotBro = false
        });
        return pa;
    }

    private Buff CreateBuff(int buffId, int keepRound, int progress, buff_source.Types.source sourceType = buff_source.Types.source.Unknown, int sourceId = 0)
    {
        return new Buff
        {
            UniqueId = Interlocked.Increment(ref _nextBuffUid),
            BuffId = buffId,
            KeepRound = keepRound,
            Progress = progress,
            Source = new buff_source { S = sourceType, Id = sourceId }
        };
    }

    // CardShowAction uses Cause.Id to select the stock animation. Some cards
    // have a visual even without an immediate attribute change (e.g. double dice).
    private async Task PushEffectCardResultLockedAsync(long casterId, int cardId, List<HeroAttrEffect> effects, int cardEffectCount)
    {
        PrepareHeroAttrsLocked(cardId, effects);
        var visual = new List<HeroAttrEffect>();
        var followUp = new List<HeroAttrEffect>();
        for (int i = 0; i < effects.Count; i++)
        {
            var e = effects[i];
            bool primary = i < cardEffectCount && cardId switch
            {
                // Only direct hits, not a kill reward, linked damage or a reactive buff.
                20001 or 20012 or 20013 or 20031 or 21001 or 21007 or 21012 or 21013 => e.Hp?.DamageType == 2,
                21002 => e.Card != null && e.PlayerId != casterId,
                21003 => false,
                20008 or 21005 => e.Atk != null || e.Def != null,
                20006 or 21004 => e.Hp != null || e.Atk != null,
                _ => true
            };
            (primary ? visual : followUp).Add(e);
        }
        await SendHeroAttrsAsync(casterId, CauseOrigin.Types.source.Card, cardId, visual);
        if (followUp.Count != 0)
            await SendHeroAttrsAsync(casterId, CauseOrigin.Types.source.Unknown, 0, followUp);
    }

    private async Task PushHeroAttrsLockedAsync(long playerId, CauseOrigin.Types.source source, long causeId, IEnumerable<HeroAttrEffect> effects)
    {
        var effList = effects.ToList();
        PrepareHeroAttrsLocked(causeId, effList);
        await SendHeroAttrsAsync(playerId, source, causeId, effList);
    }

    private void PrepareHeroAttrsLocked(long causeId, List<HeroAttrEffect> effList)
    {
        if (!IsPveRoom)
            foreach (long id in effList.Where(x => x?.Gold?.ChangeGold > 0).Select(x => x.PlayerId).Distinct().ToArray())
            {
                var p = GetPlayer(id);
                if (p?.Hero?.HeroId == 118 && p.Hero.Hp > 0) SetActionStats(p, 2, 1, effList);
            }
        ApplyChipCardGains(effList);
        if (Room.RoomTerms.Contains(60102))
            foreach (var id in effList.Where(e => e?.Buff?.Buff?.BuffId == 2101001).Select(e => e.PlayerId).Distinct().ToArray())
                AppendAddMoveSyncEffectLocked(GetPlayer(id), effList);
        foreach (var id in effList.Where(e => e?.Place != null).Select(e => e.PlayerId).Distinct().ToArray())
        {
            var placed = GetActor(id);
            ResolveLinkContact(GetPlayer(id), effList);
            if (placed?.Hero != null && (!IsPveRoom || IsMonsterActor(placed))) EnterAbyss(placed, effList);
        }
        // Starfruit increases capacity and current HP together. Only the station itself heals.
        if (causeId != 30002 || !effList.Any(e => e.BuildingTrigger != null))
            OnHealingLocked(effList, causeId);
        SyncRelicChanges(effList);
        // 安全兜底：确保所有推送给客户端的 Buff 都带有非空 Source，防止客户端 DestroyBuffEffect 读取 Buff.Source.S 报 NullReferenceException
        foreach (var eff in effList)
        {
            if (eff?.Buff?.Buff != null && eff.Buff.Buff.Source == null)
            {
                eff.Buff.Buff.Source = new buff_source { S = buff_source.Types.source.Unknown, Id = 0 };
            }
        }
    }

    private async Task SendHeroAttrsAsync(long playerId, CauseOrigin.Types.source source, long causeId, List<HeroAttrEffect> effList)
    {
        var msg = new UpdateHeroAttrS2C
        {
            PlayerId = playerId,
            Cause = new CauseOrigin { S = source, Id = causeId }
        };
        AppendReportedEffects(msg, effList);
        await PushOnArrivalAsync(CmdIds.UpdateHeroAttrS2C, msg);
        await FlushLuckyStarEventsLockedAsync();
        if (Room?.Difficulty == 4 && Room.MapId is 82010 or 82012 && effList.Any(x => x.Hp != null))
        {
            await ObserveAcademyHpFloorAsync(effList);
            await ObserveBossDeadlinesAsync(playerId, effList);
        }
    }

    private async Task RunDelayedAsync(int delayMs, Func<Task> action)
    {
        var ct = _roomCts.Token;
        try
        {
            await Task.Delay(delayMs, ct);
            if (!ct.IsCancellationRequested)
            {
                await action();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Room] 延迟调度异常: {ex}");
        }
    }
}
