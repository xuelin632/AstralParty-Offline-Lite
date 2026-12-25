using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using CesiumLoader.SDK.Engine;
using CesiumLoader.SDK.Mods;
using CesiumLoader.SDK.Runtime;
using CesiumLoader.SDK.UserInterface;
using Core;
using Core.Net;
using Cysharp.Threading.Tasks;
using FairyGUI;
using GameLogic;
using Google.Protobuf;
using party.protocol;
using Tools;
using UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OfflineMod;

public sealed partial class OfflineController : ModBase
{
    private string _serverIp = "127.0.0.1";
    private int _serverPort = 8800;
    private string _playerNick = "星趴离线玩家";
    private bool _autoLogin = true;
    private bool _exportConfigs = false;
    private string _exportDir = Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, "..", "ServerData", "configs"));

    private bool _configsExported;
    private bool _hiddenMapsUnlocked;
    private bool _loginHooked;
    private bool _autoLoginTriggered;
    private bool _connecting;
    private float _loginSceneEnteredTime = -1f;
    private float _nextTickTime;
    private string _lastSceneName = "";
    private bool _rpcPumpShieldLogged;
    private readonly Dictionary<string, Delegate> _wrappedRpcCallbacks = new Dictionary<string, Delegate>();

    private static readonly string[] ConfigNamesToExport = new[]
    {
        "Character", "Skin", "Item", "Card", "Skill", "Buff",
        "Map", "MapEvent", "Monster", "Relic", "Fashion",
        "GameMode", "FixMap", "FixGameMode", "FixCharacter", "FixItem", "FixGlobal",
        "Way", "Land", "Upgrade", "Bot", "Global",
        "Event", "Destiny", "Divination", "ChoosingTimeLimit",
        "Round", "Player", "Favor", "PVEMission", "PVENurturance",
        "Mutator", "Build", "Summon", "LuckyStarBattle", "Version",
        "STRCharacter", "STRSkin", "STRMap", "STRMapEvent", "STRCard", "STRSkill",
        "STRMonster", "STRBuff", "STRRelic", "STRGameMode", "STRItem",
        "STREvent", "STRDestiny", "STRDivination", "STRPVEMission", "STRPVENurturance",
        "STRMutator", "STRSummon", "STRLand", "STRWay", "STRBot", "STRPlayer",
        "STRBuild", "STRLuckyStarBattle", "STRChoosingTimeLimit"
    };

    public override string Name => "离线单机模式重定向";
    public override string Version => "1.1.24";
    public override string Author => "AstralParty-Offline";
    public override string Description => "将游戏服务器重定向至本地离线服务端，跳过官服 SDK 校验并自动导出静态配置表。";

    public override void OnInitialize()
    {
        LoadConfig(isInitial: true);
        EnforceOfflineEndpoints();
        Log.Info($"OfflineMod 初始化完成: {_serverIp}:{_serverPort}, nick={_playerNick}, autoLogin={_autoLogin}");
    }

    public override void OnConfigChanged()
    {
        LoadConfig(isInitial: false);
        EnforceOfflineEndpoints();
        Log.Info($"OfflineMod 配置已重载: {_serverIp}:{_serverPort}, nick={_playerNick}");
    }

    private void LoadConfig(bool isInitial)
    {
        if (Config == null) return;
        _serverIp = "127.0.0.1";
        _serverPort = Config.GetInt("serverPort", _serverPort);
        if (_serverPort <= 0 || _serverPort > 65535) _serverPort = 8800;
        _playerNick = Config.GetString("playerNick", _playerNick) ?? "星趴离线玩家";
        _autoLogin = Config.GetBool("autoLogin", _autoLogin);
        _exportConfigs = Config.GetBool("exportConfigs", _exportConfigs);
        _exportDir = Config.GetString("exportDir", _exportDir) ?? _exportDir;

        if (isInitial)
        {
            Config.SetDefault("serverIp", _serverIp);
            Config.SetDefault("serverPort", _serverPort);
            Config.SetDefault("playerNick", _playerNick);
            Config.SetDefault("autoLogin", _autoLogin);
            Config.SetDefault("exportConfigs", _exportConfigs);
            Config.SetDefault("exportDir", _exportDir);
            Config.SaveIfDirty();
        }
    }

    public override void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        _lastSceneName = scene.name ?? "";
        Log.Info($"场景已加载: {_lastSceneName}");
        if (mode == LoadSceneMode.Single) ResetBattleHudOverlay();
        EnforceOfflineEndpoints();

        if (string.Equals(_lastSceneName, "Login", StringComparison.OrdinalIgnoreCase))
        {
            _noticeVisible = false;
            _loginHooked = false;
            _autoLoginTriggered = false;
            _connecting = false;
            _rpcPumpShieldLogged = false;
            _wrappedRpcCallbacks.Clear();
            _loginSceneEnteredTime = UnityTime.RealtimeSinceStartup;
        }
        else
        {
            // 进入大厅或其他场景时再次确保全部隐藏模式与隐藏地图已解锁（防止 FixGameMode 覆写）
            TryUnlockAllHiddenMapsAndModes(forceRefreshList: true);
            EnsureRpcPumpShield();
        }
    }

    public override void OnUpdate()
    {
        try { RefreshBattleExit(); }
        catch (Exception ex) { Log.Warn("局内菜单更新失败 " + ex.Message); }
        try { UpdateBattleHudOverlay(); }
        catch { }
        // 每 0.25 秒检查一次，避免每帧产生多余开销
        float now = UnityTime.RealtimeSinceStartup;
        if (now < _nextTickTime) return;
        _nextTickTime = now + 0.25f;

        try
        {
            EnforceOfflineEndpoints();
            TryExportStaticConfigs();
            TryUnlockAllHiddenMapsAndModes(forceRefreshList: false);
            EnsureRpcPumpShield();
            // The local player does not use the publisher's sign-in or online bulletin.
            // Only dismiss these overlays on loopback. Never click login or accept terms.
            if (_serverIp == "127.0.0.1" && _autoLogin && (!_autoLoginTriggered || now < _loginSceneEnteredTime + 45f))
                try { HideOnlineOverlays(); } catch (Exception ex) { Log.Warn("离线界面清理失败: " + ex.Message); }
            if (_serverIp == "127.0.0.1" && SimpleSingletonProvider<UIManager>.hasInstance &&
                SimpleSingletonProvider<UIManager>.inst.currentPanel is LoginPanel)
            {
                try
                {
                    bool visible = LoginNotice.Refresh();
                    if (visible && !_noticeVisible) Log.Info("已找到离线公告窗口");
                    _noticeVisible = visible;
                }
                catch (Exception ex)
                {
                    _noticeVisible = false;
                    Log.Warn("离线公告显示失败 " + ex.Message);
                }
            }
            TryPatchLoginScene(now);
            RouteLocalRooms(now);
        }
        catch (Exception ex)
        {
            Log.Warn("OfflineMod Tick 异常: " + ex.Message);
        }
    }

    private UISettingInBattleWindow _boundBattleMenu;
    private bool _confirmingExit;

    // OnShown reattaches the stock logout action on every open. Check before the slow polling interval.
    private void RefreshBattleExit()
    {
        if (_serverIp != "127.0.0.1" || !SimpleSingletonProvider<UIManager>.hasInstance) return;
        var stack = SimpleSingletonProvider<UIManager>.inst.propUpWindows;
        var menu = stack.Count > 0 && stack.Peek() is SettingInBattleWindow window
            ? window.contentPane as UISettingInBattleWindow : null;
        if (menu == null) { _boundBattleMenu = null; return; }
        if (ReferenceEquals(menu, _boundBattleMenu) && menu.btn_QuitGame.title == "退出游戏") return;
        foreach (var button in new[] { menu.btn_QuitGame, menu.btn_AudienceQuitGame })
        {
            if (button == null) continue;
            button.title = "退出游戏";
            button.onClick.Set(new EventCallback0(ConfirmBattleExit));
        }
        _boundBattleMenu = menu;
    }

    private void ConfirmBattleExit()
    {
        if (_confirmingExit || _serverIp != "127.0.0.1" || !SimpleSingletonProvider<UIManager>.hasInstance) return;
        _confirmingExit = true;
        SimpleSingletonProvider<UIManager>.inst.messageBox.ShowOKCancelWithTitle(
            "确定退出游戏吗？当前对局将结束，游戏窗口会关闭。", "退出游戏", "退出游戏", "取消", false,
            () => { _confirmingExit = false; UnityEngine.Application.Quit(); },
            () => _confirmingExit = false).Forget();
    }

    private UICom_CreateRoom _localCreateForm;
    private bool _creatingRoom;
    private float _createDeadline;

    private void BindLocalCreate(UICom_CreateRoom form)
    {
        if (form == _localCreateForm) return;
        if (_localCreateForm != null)
        {
            Stage.inst.onKeyDown.RemoveCapture(OnLocalCreateKey);
            FinishLocalCreate();
        }
        _localCreateForm = form;
        if (form == null) return;
        // The stock click creates a public Steam lobby before it sends 5005.
        // Both offline modes have their own room directory and use lobby ID 0.
        form.btn_CreateRoom.onClick.Set(new EventCallback0(CreateLocalRoom));
        Stage.inst.onKeyDown.AddCapture(OnLocalCreateKey);
    }

    private void OnLocalCreateKey(EventContext context)
    {
        if (context.inputEvent.keyCode != KeyCode.Return || _localCreateForm == null ||
            !(SimpleSingletonProvider<UIManager>.inst.currentPanel is RoomListPanel panel) ||
            panel.UIObject.tab.selectedIndex != 1) return;
        CreateLocalRoom();
    }

    private void Notify(string message) =>
        UiService.Notify(message, UiNotificationLevel.Info, 4f, Context);

    private void FinishLocalCreate()
    {
        if (!_creatingRoom) return;
        _creatingRoom = false;
        Stage.inst.onKeyDown.Release();
        _localCreateForm?.btn_CreateRoom?.onClick.Release();
    }

    private void CreateLocalRoom()
    {
        if (_creatingRoom || _localCreateForm == null || _serverIp != "127.0.0.1") return;
        var game = SimpleSingletonProvider<GameLogicManager>.inst;
        if (!game.account.StartGameLicense() || !game.match.CheckOperateForMatch()) return;
        var form = _localCreateForm;
        _creatingRoom = true;
        _createDeadline = UnityTime.RealtimeSinceStartup + 12f;
        try
        {
            Stage.inst.onKeyDown.Retain();
            form.btn_CreateRoom.onClick.Retain();
            var settings = form.com_RoomSetting;
            var password = settings.txtField_PSW.inputTextField.text;
            game.room.roomController.roomDefaultSetting.UpdateRoomPassword(password);
            var map = settings.GetCurrentMap();
            var mode = game.roomList.mapModeType;
            var difficulty = settings.GetCurrentDifficultyIndex();
            Log.Info($"本地建房 map={map} mode={mode} difficulty={difficulty}");
            game.room.RequestCreateC2S(game.account.GetName(), password, map, 0,
                settings.GetCurrentCondition(), settings.GetCurrentThinkTime(), 0,
                settings.GetCurrentGameSpeed(), mode, difficulty, settings.GetSkipStoryStatus(),
                settings.GetRoomLabelIndex()).OnFinished.AddOnce((RPCAsyncResult result) =>
                {
                    if (form != _localCreateForm) return;
                    FinishLocalCreate();
                    if (result.errId != 0) Notify("创建房间失败，请检查房间设置后重试。");
                });
        }
        catch (Exception ex)
        {
            FinishLocalCreate();
            Log.Warn("创建房间失败 " + ex.Message);
            Notify("创建房间失败，请重试。");
        }
    }

    private UIMatchEntrancePanel _offlineMenu;
    private int _pendingLocalMode;
    private float _localRoomDeadline;

    // The standalone server supports private rooms, not the online matchmaking queue.
    private void RouteLocalRooms(float now)
    {
        if (_serverIp != "127.0.0.1" || !SimpleSingletonProvider<UIManager>.hasInstance) return;
        var current = SimpleSingletonProvider<UIManager>.inst.currentPanel;
        BindLocalCreate(current is RoomListPanel rooms && rooms.UIObject?.tab?.selectedIndex == 1
            ? rooms.UIObject.com_CreateRoom as UICom_CreateRoom : null);
        if (_creatingRoom && now >= _createDeadline)
        {
            FinishLocalCreate();
            Notify("建房超时，请重试。");
        }
        if (_pendingLocalMode != 0 && now > _localRoomDeadline) _pendingLocalMode = 0;
        if (current is MatchEntrancePanel entrance)
        {
            var menu = entrance.UIObject;
            if (menu == null || menu == _offlineMenu || menu.btn_RoomList == null) return;
            menu.btn_MatchPVE?.onClick.Set(new EventCallback0(OpenLocalPve));
            menu.btn_MatchPVE_Short?.onClick.Set(new EventCallback0(OpenLocalPve));
            menu.btn_MatchPVP?.onClick.Set(new EventCallback0(OpenLocalPvp));
            menu.btn_MatchPVP_Short?.onClick.Set(new EventCallback0(OpenLocalPvp));
            menu.btn_MatchSportPVE?.onClick.Set(new EventCallback0(OpenLocalSport));
            _offlineMenu = menu;
            Log.Info("离线模式选择已连接本地建房");
            return;
        }
        _offlineMenu = null;
        if (_pendingLocalMode != 0 && current is RoomListPanel list && list.UIObject?.btn_OpenCreateRoom != null)
        {
            // Wait for RoomListPanel.Show to finish initializing the first tab and button events.
            if (now < _localRoomDeadline - 4f || list.UIObject.tab.selectedIndex != 0) return;
            int mode = _pendingLocalMode;
            _pendingLocalMode = 0;
            SimpleSingletonProvider<GameLogicManager>.inst.roomList.mapModeType = mode;
            var roomUi = list.UIObject;
            roomUi.btn_OpenCreateRoom.FireClick(false, true);
            if (roomUi.tab.selectedIndex == 0 && roomUi.com_CreateRoom is UICom_CreateRoom form)
            {
                roomUi.tab.selectedIndex = 1;
                form.CreateRoom_Refresh((MapModeType)mode, 0, () => roomUi.tab.selectedIndex = 0);
            }
            Log.Info("已打开本地建房，模式 " + mode);
        }
    }

    private void OpenLocalPve() => OpenLocalRoom(MapModeType.Pve);
    private void OpenLocalPvp() => OpenLocalRoom(MapModeType.Standard);
    private void OpenLocalSport() => OpenLocalRoom(MapModeType.MutatorPve);

    private void OpenLocalRoom(MapModeType mode)
    {
        if (_offlineMenu == null || _pendingLocalMode != 0) return;
        _pendingLocalMode = (int)mode;
        _localRoomDeadline = UnityTime.RealtimeSinceStartup + 5f;
        SimpleSingletonProvider<GameLogicManager>.inst.roomList.mapModeType = _pendingLocalMode;
        _offlineMenu.btn_RoomList.FireClick(false, true);
    }

    private static readonly string[] OnlineOverlays = {
        "SelectLoginCanvas(Clone)", "SelectLoginCanvas", "BulletinCanvas(Clone)", "BulletinCanvas"
    };

    private bool _noticeVisible;
    private void HideOnlineOverlays()
    {
        foreach (var name in OnlineOverlays)
        {
            var view = GameObject.Find(name);
            if (view == null || !view.activeInHierarchy) continue;
            view.SetActive(false);
            Log.Info("已关闭在线界面 " + name);
        }
    }

    private void EnforceOfflineEndpoints()
    {
        try
        {
            if (GameSettings.IP != _serverIp)
            {
                GameSettings.IP = _serverIp;
            }
            if (GameSettings.Port != _serverPort)
            {
                GameSettings.Port = _serverPort;
            }
            if (GameSettings.LogServerIP != "127.0.0.1")
            {
                GameSettings.LogServerIP = "127.0.0.1";
                GameSettings.LogSeverPort = 8801;
            }
        }
        catch
        {
            // 启动极早期 GameSettings 尚未加载时忽略
        }
    }

    private void TryPatchLoginScene(float now)
    {
        // 仅在 Login 面板激活时介入
        if (!SimpleSingletonProvider<UIManager>.hasInstance) return;
        var uiMgr = SimpleSingletonProvider<UIManager>.inst;
        if (uiMgr == null || uiMgr.currentPanel is not LoginPanel loginPanel) return;

        // 防止 BnSdk 登录失败或弹窗时永久锁死 UI 交互
        try
        {
            if (GRoot.inst != null && !GRoot.inst.touchable)
            {
                GRoot.inst.touchable = true;
            }
        }
        catch { }

        // 预填充假的 BnSdkManager 状态，避免任何路径判定未登录
        try
        {
            var bn = BnSdkManager.Instance;
            if (bn != null && string.IsNullOrEmpty(bn.Sid))
            {
                SetBackingField(bn, "<Sid>k__BackingField", "offline_sid");
                SetBackingField(bn, "<Extra>k__BackingField", "offline_extra");
                SetBackingField(bn, "<UserId>k__BackingField", "10001");
            }
        }
        catch { }

        // 接管登录面板的开始游戏按钮
        if (loginPanel.ILoginComponent is UILogin_Com_Interaction_CN cnComp && cnComp.btn_StartGame != null)
        {
            if (!_loginHooked)
            {
                _loginHooked = true;
                cnComp.btn_StartGame.title = "离线进入游戏";
                cnComp.btn_StartGame.onClick.Set(new EventCallback0(OnOfflineLoginClicked));
                if (cnComp.txt_Version != null)
                {
                    cnComp.txt_Version.text = $"{GameSettings.ShowVersion}  [离线服 {_serverIp}:{_serverPort}]";
                }
                if (cnComp.btn_Logout != null)
                {
                    cnComp.btn_Logout.visible = false;
                }
                Log.Info("已接管 Login 界面开始按钮，指向本地离线服务端。");
                UiService.Notify($"离线模式就绪 ({_serverIp}:{_serverPort})", UiNotificationLevel.Info, 4f, Context);
            }

            // 如果启用自动登录且配置表已就绪，延迟 1.2 秒后自动发起一次本地登录
            if (_autoLogin && !_noticeVisible && !_autoLoginTriggered && StaticConfigure.Character != null)
            {
                if (_loginSceneEnteredTime < 0f) _loginSceneEnteredTime = now;
                if (now - _loginSceneEnteredTime >= 1.2f)
                {
                    _autoLoginTriggered = true;
                    Log.Info("自动触发本地离线登录...");
                    OnOfflineLoginClicked();
                }
            }
        }
    }

    private void OnOfflineLoginClicked()
    {
        if (_connecting) return;
        _connecting = true;
        EnforceOfflineEndpoints();

        try
        {
            var net = MonoSingletonProvider<NetManager>.inst;
            if (net == null)
            {
                Log.Warn("NetManager 实例尚未就绪，稍后重试。");
                _connecting = false;
                return;
            }

            if (net.IsConnected)
            {
                SendDevLogin();
                return;
            }

            Log.Info($"正在连接本地离线服务端 {_serverIp}:{_serverPort} ...");
            net.Connect(_serverIp, _serverPort, true, success =>
            {
                if (success)
                {
                    Log.Info("TCP 连接离线服务端成功，发送 Dev 登录请求...");
                    SendDevLogin();
                }
                else
                {
                    _connecting = false;
                    Log.Warn($"连接离线服务端 {_serverIp}:{_serverPort} 失败，请确认离线服务端已启动。");
                    UiService.Notify($"连接离线服失败 ({_serverIp}:{_serverPort})，请先启动离线服务端", UiNotificationLevel.Warning, 5f, Context);
                }
            });
        }
        catch (Exception ex)
        {
            _connecting = false;
            Log.Error("触发离线登录失败: " + ex);
        }
    }

    private void SendDevLogin()
    {
        try
        {
            var res = LoginServiceHelper.RequestConnect(_playerNick);
            if (res != null)
            {
                res.OnFinished.AddOnce(r =>
                {
                    _connecting = false;
                    if (r != null && r.errId == 0)
                    {
                        Log.Info("离线登录成功！正在进入游戏大厅...");
                    }
                    else
                    {
                        Log.Warn($"离线登录返回错误码: {(r != null ? r.errId : -1)}");
                    }
                });
            }
            else
            {
                _connecting = false;
            }
        }
        catch (Exception ex)
        {
            _connecting = false;
            Log.Error("发送 Dev 登录请求异常: " + ex);
        }
    }

    private void TryExportStaticConfigs()
    {
        if (!_exportConfigs || _configsExported) return;
        if (StaticConfigure.Character == null || StaticConfigure.Map == null || StaticConfigure.Way == null) return;
        // 必须等待官方 StaticConfigure.InitAsync -> VerifyStaticConfig.StartFix -> StaticGlobalData.InitData 全部完成后再导出，
        // 避免 Skin/STR* 等大表尚未异步加载完成导致漏导或抢跑导出未热修数据。
        if (StaticGlobalData.GAME_INITIAL_GOLD <= 0) return;

        _configsExported = true;
        try
        {
            Directory.CreateDirectory(_exportDir);
            string marker = Path.Combine(_exportDir, ".exported_3.3.0");
            if (File.Exists(marker))
            {
                Log.Info("静态配置表已导出，跳过重复导出。");
                return;
            }

            Type scType = typeof(StaticConfigure);
            int exported = 0;
            var skipped = new List<string>();
            foreach (string name in ConfigNamesToExport)
            {
                try
                {
                    PropertyInfo prop = scType.GetProperty(name, BindingFlags.Public | BindingFlags.Static);
                    if (prop == null)
                    {
                        skipped.Add(name + "(无属性)");
                        continue;
                    }
                    object val = prop.GetValue(null, null);
                    if (val is IMessage msg)
                    {
                        byte[] bytes = msg.ToByteArray();
                        File.WriteAllBytes(Path.Combine(_exportDir, name + ".bin"), bytes);
                        exported++;
                    }
                    else
                    {
                        skipped.Add(name + "(未加载)");
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn($"导出配置表 {name} 失败: {ex.Message}");
                }
            }

            if (exported > 0)
            {
                File.WriteAllText(marker, $"Exported {exported} tables at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                string skipNote = skipped.Count > 0 ? $"；跳过 {skipped.Count} 张: {string.Join(", ", skipped)}" : "";
                Log.Info($"成功导出 {exported} 张客户端静态配置表到 {_exportDir}{skipNote}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("导出静态配置表异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 解除全部隐藏模式（超级乱斗、非对称礼物广场、幸运星大作战、异变运动会 PVE）与全部隐藏地图的时间锁与可见性限制，
    /// 并将剧情/教学/运动会/活动地图一并加入对应模式建房菜单，同时补齐缺失的 MapLevel 与中文名称，确保零报错安全进图测试。
    /// </summary>
    private void TryUnlockAllHiddenMapsAndModes(bool forceRefreshList)
    {
        var gmCfg = StaticConfigure.GameMode;
        var mapCfg = StaticConfigure.Map;
        if (gmCfg == null || mapCfg == null) return;

        // 关键：必须等待官方 LoadAssetsAsync -> VerifyStaticConfig.StartFix() -> StaticGlobalData.InitData() 全部完成后再解锁，
        // 避免在 StartFix() 执行前抢跑，导致 Map.Fix(FixMap) 与 GameMode.Fix(FixGameMode) 把极限难度与隐藏模式时间锁覆写回来！
        if (StaticGlobalData.GAME_INITIAL_GOLD <= 0) return;

        // 全面脏检查：只要任何模式、地图或难度条目（如御魂/梦想号极限难度）仍带时间锁或排序未生效，就自动重新应用补丁
        bool needPatch = !_hiddenMapsUnlocked || forceRefreshList;
        if (!needPatch)
        {
            if (gmCfg.InfoDict.TryGetValue(12, out var m12Check) &&
                (m12Check.BeginTime != null || m12Check.EndTime != null || m12Check.OrderWeight != 6))
            {
                needPatch = true;
            }
            if (!needPatch)
            {
                foreach (var ml in mapCfg.MapLevelDict.Values)
                {
                    foreach (var it in ml.MapMapLevelConfigureItems)
                    {
                        if (it.BeginTime != null || it.EndTime != null) { needPatch = true; break; }
                    }
                    if (needPatch) break;
                }
            }
            if (!needPatch)
            {
                foreach (var mi in mapCfg.Infos)
                {
                    if (mi.BeginTimeMap != null || mi.EndTimeMap != null) { needPatch = true; break; }
                }
            }
        }
        if (!needPatch) return;

        try
        {
            // 1. 解除所有地图的时间锁（含 82016 异变图书馆、81007 梦想号-上层甲板等）、补全缺失预览图与中文名
            var fallbackNames = new Dictionary<int, string>
            {
                [1001] = "隐藏图·PVE教学1",
                [1002] = "隐藏图·PVE教学2",
                [81099] = "隐藏图·新手训练场"
            };
            var fallbackImages = new Dictionary<int, string>
            {
                [101] = "UT_MapPreview_007",
                [102] = "UT_MapPreview_007",
                [103] = "UT_MapPreview_003",
                [1001] = "UT_MapPreview_007",
                [1002] = "UT_MapPreview_007",
                [81099] = "UT_MapPreview_003"
            };

            void PatchMapInfo(MapInfoConfigure mi)
            {
                if (mi == null) return;
                SetBackingField(mi, "beginTime_", null);
                SetBackingField(mi, "endTime_", null);
                SetBackingField(mi, "beginTimeMap_", null);
                SetBackingField(mi, "endTimeMap_", null);

                if (fallbackNames.TryGetValue(mi.Id, out string customName))
                {
                    int nameId = mi.MapName != 0 ? mi.MapName : mi.Id;
                    if (mi.MapName == 0) SetBackingField(mi, "mapName_", nameId);
                    EnsureStrMapName(nameId, customName);
                }
                if (string.IsNullOrEmpty(mi.MapImage) && fallbackImages.TryGetValue(mi.Id, out string img))
                {
                    SetBackingField(mi, "mapImage_", img);
                }
            }

            foreach (var mi in mapCfg.Infos) PatchMapInfo(mi);
            foreach (var mi in mapCfg.InfoDict.Values) PatchMapInfo(mi);

            // 2. 清空所有既有难度的 BeginTime/EndTime，并为 101/102/1001/1002 等缺少 MapLevel 的 PVE 隐藏图自动补齐条目
            foreach (var ml in mapCfg.MapLevels)
            {
                foreach (var it in ml.MapMapLevelConfigureItems)
                {
                    SetBackingField(it, "beginTime_", null);
                    SetBackingField(it, "endTime_", null);
                }
            }
            foreach (var ml in mapCfg.MapLevelDict.Values)
            {
                foreach (var it in ml.MapMapLevelConfigureItems)
                {
                    SetBackingField(it, "beginTime_", null);
                    SetBackingField(it, "endTime_", null);
                }
            }
            if (StaticConfigure.FixMap != null)
            {
                foreach (var fml in StaticConfigure.FixMap.MapLevels)
                {
                    foreach (var it in fml.FixMapMapLevelConfigureItems)
                    {
                        SetBackingField(it, "beginTime_", null);
                        SetBackingField(it, "endTime_", null);
                    }
                }
                foreach (var fml in StaticConfigure.FixMap.MapLevelDict.Values)
                {
                    foreach (var it in fml.FixMapMapLevelConfigureItems)
                    {
                        SetBackingField(it, "beginTime_", null);
                        SetBackingField(it, "endTime_", null);
                    }
                }
            }

            foreach (var mi in mapCfg.Infos)
            {
                if (mi.DifficultyIds.Count == 0) continue;
                int diffKey = mi.DifficultyIds[0];
                if (!mapCfg.GameDifficultyDict.TryGetValue(diffKey, out var gd) || gd.MapGameDifficultyConfigureItems.Count == 0)
                    continue;

                if (!mapCfg.MapLevelDict.TryGetValue(mi.Id, out var levelCfg) ||
                    levelCfg.MapMapLevelConfigureItems.Count < gd.MapGameDifficultyConfigureItems.Count)
                {
                    var built = new MapMapLevelConfigure();
                    SetBackingField(built, "id_", mi.Id);
                    foreach (var dItem in gd.MapGameDifficultyConfigureItems)
                    {
                        var lvItem = new MapMapLevelConfigureItem();
                        SetBackingField(lvItem, "index_", dItem.Index);
                        built.MapMapLevelConfigureItems.Add(lvItem);
                    }
                    mapCfg.MapLevelDict[mi.Id] = built;
                    int existIdx = -1;
                    for (int i = 0; i < mapCfg.MapLevels.Count; i++)
                    {
                        if (mapCfg.MapLevels[i].Id == mi.Id) { existIdx = i; break; }
                    }
                    if (existIdx >= 0) mapCfg.MapLevels[existIdx] = built.Clone();
                    else mapCfg.MapLevels.Add(built.Clone());
                }
            }

            // 3. 解除所有官方可建房模式的时间锁，并将全部具备场景资源的隐藏地图挂载进对应模式
            int[] pvpExtraMaps = { 81007, 82009, 103, 81099 };
            int[] pveExtraMaps = { 82016, 101, 102, 1001, 1002 };

            void PatchGameModeInfo(GameModeInfoConfigure gm)
            {
                if (gm == null) return;
                int modeId = (int)gm.MapModeType;
                if (modeId == 1 || modeId == 3 || modeId == 4 || modeId == 7 || modeId == 11 || modeId == 12)
                {
                    SetBackingField(gm, "isShow_", true);
                    SetBackingField(gm, "beginTime_", null);
                    SetBackingField(gm, "endTime_", null);
                }

                if (modeId == 1 || modeId == 3)
                {
                    foreach (int mid in pvpExtraMaps)
                    {
                        if (mapCfg.InfoDict.ContainsKey(mid) && !gm.MapID.Contains(mid))
                            gm.MapID.Add(mid);
                    }
                }
                else if (modeId == 4)
                {
                    foreach (int mid in pveExtraMaps)
                    {
                        if (mapCfg.InfoDict.ContainsKey(mid) && !gm.MapID.Contains(mid))
                            gm.MapID.Add(mid);
                    }
                }
                else if (modeId == 7 && !gm.MapID.Contains(82009))
                {
                    gm.MapID.Add(82009);
                }
                else if (modeId == 11 && !gm.MapID.Contains(81007))
                {
                    gm.MapID.Add(81007);
                }
                else if (modeId == 12)
                {
                    // 将异变运动会排在常规 PVE(1)/PVP(2)/乱斗(3)/非对称(4)/幸运星(5) 之后，避免抢占默认首选模式导致建房只看到 3 张运动会图
                    SetBackingField(gm, "orderWeight_", 6);
                    foreach (int mid in new[] { 83001, 83002, 83003 })
                    {
                        if (mapCfg.InfoDict.ContainsKey(mid) && !gm.MapID.Contains(mid))
                            gm.MapID.Add(mid);
                    }
                }
            }

            foreach (var gm in gmCfg.Infos) PatchGameModeInfo(gm);
            foreach (var gm in gmCfg.InfoDict.Values) PatchGameModeInfo(gm);

            if (StaticConfigure.FixGameMode != null)
            {
                foreach (var fgm in StaticConfigure.FixGameMode.Infos)
                {
                    SetBackingField(fgm, "beginTime_", null);
                    SetBackingField(fgm, "endTime_", null);
                }
                foreach (var fgm in StaticConfigure.FixGameMode.InfoDict.Values)
                {
                    SetBackingField(fgm, "beginTime_", null);
                    SetBackingField(fgm, "endTime_", null);
                }
            }

            // 4. 清空 RoomListLogic 的模式列表缓存并确保异变运动会 3 张地图全部处于已解锁状态
            if (SimpleSingletonProvider<GameLogicManager>.hasInstance)
            {
                var glm = SimpleSingletonProvider<GameLogicManager>.inst;
                if (glm?.roomList != null)
                {
                    FieldInfo f = typeof(RoomListLogic).GetField("_gameModeInfos", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (f?.GetValue(glm.roomList) is System.Collections.IList cachedList)
                    {
                        cachedList.Clear();
                    }
                }
                if (glm?.heroCard?.sportsMeetData != null)
                {
                    var sm = glm.heroCard.sportsMeetData;
                    sm.isKnockoutMatch = true;
                    sm.isFinalMatch = true;
                    foreach (int mid in new[] { 83001, 83002, 83003 })
                    {
                        if (!sm.passMapIds.Contains(mid)) sm.passMapIds.Add(mid);
                    }
                }
            }

            if (!_hiddenMapsUnlocked)
            {
                _hiddenMapsUnlocked = true;
                int d82007 = mapCfg.MapLevelDict.TryGetValue(82007, out var lv7) ? lv7.MapMapLevelConfigureItems.Count : 0;
                int d82008 = mapCfg.MapLevelDict.TryGetValue(82008, out var lv8) ? lv8.MapMapLevelConfigureItems.Count : 0;
                int d82010 = mapCfg.MapLevelDict.TryGetValue(82010, out var lv10) ? lv10.MapMapLevelConfigureItems.Count : 0;
                Log.Info($"已解锁全部隐藏模式、11 张隐藏测试地图及全地图难度（含极限难度：梦想号={d82007}档, 御魂={d82008}档, 水乡={d82010}档）！");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("解锁隐藏地图配置异常: " + ex.Message);
        }
    }

    private static void EnsureStrMapName(int strId, string cnName)
    {
        var strMap = StaticConfigure.STRMap;
        if (strMap == null || strId <= 0) return;
        if (strMap.LocalDict.TryGetValue(strId, out var existing))
        {
            SetBackingField(existing, "simplified_", cnName);
            return;
        }
        var item = new STRMapLocalConfigure();
        SetBackingField(item, "id_", strId);
        SetBackingField(item, "simplified_", cnName);
        SetBackingField(item, "traditional_", cnName);
        SetBackingField(item, "english_", cnName);
        strMap.LocalDict[strId] = item;
        strMap.Locals.Add(item.Clone());
    }

    private static void SetBackingField(object target, string fieldName, object value)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        if (field != null)
        {
            field.SetValue(target, value);
        }
    }

    // ==================== 客户端 RPC 串行消息泵异常护盾 ====================

    private void EnsureRpcPumpShield()
    {
        try
        {
            if (!MonoSingletonProvider<NetManager>.hasInstance) return;
            var rpc = MonoSingletonProvider<NetManager>.inst?.RPC;
            if (rpc == null) return;

            int wrappedCount = 0;

            bool NeedsWrap(string key, Delegate current)
            {
                if (current == null) return false;
                if (_wrappedRpcCallbacks.TryGetValue(key, out var existing) && ReferenceEquals(current, existing))
                {
                    return false;
                }
                return true;
            }

            // Stay in the local lobby. The original join/leave handlers also invoke Steam matchmaking.
            if (LanEnabled && _serverIp == "127.0.0.1")
            {
                if (rpc.JoinRoomS2C != null && NeedsWrap("JoinRoomS2C", rpc.JoinRoomS2C.OnJoinRoomS2CServerCallBackAsync))
                {
                    JoinRoomS2CRPC.OnJoinRoomS2CServerDelegate wrapped = (m,e,d) => JoinLocalRoom(m?.Room,e);
                    rpc.JoinRoomS2C.OnJoinRoomS2CServerCallBackAsync = wrapped;
                    _wrappedRpcCallbacks["JoinRoomS2C"] = wrapped;
                    wrappedCount++;
                }
                if (rpc.QuickJoinRoomS2C != null && NeedsWrap("QuickJoinRoomS2C", rpc.QuickJoinRoomS2C.OnQuickJoinRoomS2CServerCallBackAsync))
                {
                    QuickJoinRoomS2CRPC.OnQuickJoinRoomS2CServerDelegate wrapped = (m,e,d) => JoinLocalRoom(m?.Room,e);
                    rpc.QuickJoinRoomS2C.OnQuickJoinRoomS2CServerCallBackAsync = wrapped;
                    _wrappedRpcCallbacks["QuickJoinRoomS2C"] = wrapped;
                    wrappedCount++;
                }
                if (rpc.ExitRoomS2C != null && NeedsWrap("ExitRoomS2C", rpc.ExitRoomS2C.OnExitRoomS2CServerCallBackAsync))
                {
                    ExitRoomS2CRPC.OnExitRoomS2CServerDelegate wrapped = LeaveLocalRoom;
                    rpc.ExitRoomS2C.OnExitRoomS2CServerCallBackAsync = wrapped;
                    _wrappedRpcCallbacks["ExitRoomS2C"] = wrapped;
                    wrappedCount++;
                }
                if (rpc.SearchRoomS2C != null && NeedsWrap("SearchRoomS2C", rpc.SearchRoomS2C.OnSearchRoomS2CServerCallBackAsync))
                {
                    var inner = rpc.SearchRoomS2C.OnSearchRoomS2CServerCallBackAsync;
                    SearchRoomS2CRPC.OnSearchRoomS2CServerDelegate wrapped = (m,e,d) =>
                    {
                        if (e == 0) return inner(m,e,d);
                        LanMessage("没有找到房间。请确认房间号、联机版本和所选网络。");
                        return UniTask.CompletedTask;
                    };
                    rpc.SearchRoomS2C.OnSearchRoomS2CServerCallBackAsync = wrapped;
                    _wrappedRpcCallbacks["SearchRoomS2C"] = wrapped;
                    wrappedCount++;
                }
            }

            if (rpc.UpdateHeroAttrS2C != null && NeedsWrap("UpdateHeroAttrS2C", rpc.UpdateHeroAttrS2C.OnUpdateHeroAttrS2CServerCallBackAsync))
            {
                var inner = rpc.UpdateHeroAttrS2C.OnUpdateHeroAttrS2CServerCallBackAsync;
                UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeUpdateHeroAttrAsync(inner, model, errId, isDispatch);
                rpc.UpdateHeroAttrS2C.OnUpdateHeroAttrS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["UpdateHeroAttrS2C"] = wrapped;
                wrappedCount++;
            }

            // The stock receiver updates the visible progress bar only. Persist the same schedule
            // for rebuilding the panel within this room.
            if (_serverIp == "127.0.0.1" && rpc.DelayProgressMapEventS2C != null &&
                NeedsWrap("DelayProgressMapEventS2C", rpc.DelayProgressMapEventS2C.OnDelayProgressMapEventS2CServerCallBackAsync))
            {
                var inner = rpc.DelayProgressMapEventS2C.OnDelayProgressMapEventS2CServerCallBackAsync;
                DelayProgressMapEventS2CRPC.OnDelayProgressMapEventS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                {
                    if (errId == 0 && model != null && SimpleSingletonProvider<GameLogicManager>.hasInstance)
                    {
                        var room = SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo;
                        if (room?.MapId == 82012 && room.Difficulty == 4 && room.info != null)
                            foreach (var pair in model.DelayProgressMapEvent)
                                room.info.DelayProgressMapEvent[pair.Key] = pair.Value;
                    }
                    return inner(model, errId, isDispatch);
                };
                rpc.DelayProgressMapEventS2C.OnDelayProgressMapEventS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["DelayProgressMapEventS2C"] = wrapped;
                wrappedCount++;
            }

            if (_serverIp == "127.0.0.1" && rpc.S4ElectionResultS2C != null &&
                NeedsWrap("S4ElectionResultS2C", rpc.S4ElectionResultS2C.OnS4ElectionResultS2CServerCallBackAsync))
            {
                var inner = rpc.S4ElectionResultS2C.OnS4ElectionResultS2CServerCallBackAsync;
                S4ElectionResultS2CRPC.OnS4ElectionResultS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("S4ElectionResultS2C", () => FinishAcademyElectionAsync(inner, model, errId, isDispatch));
                rpc.S4ElectionResultS2C.OnS4ElectionResultS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["S4ElectionResultS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.MapEventS2C != null && NeedsWrap("MapEventS2C", rpc.MapEventS2C.OnMapEventS2CServerCallBackAsync))
            {
                var inner = rpc.MapEventS2C.OnMapEventS2CServerCallBackAsync;
                MapEventS2CRPC.OnMapEventS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("MapEventS2C", () => inner(model, errId, isDispatch));
                rpc.MapEventS2C.OnMapEventS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["MapEventS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.MonsterRefreshS2C != null && NeedsWrap("MonsterRefreshS2C", rpc.MonsterRefreshS2C.OnMonsterRefreshS2CServerCallBackAsync))
            {
                var inner = rpc.MonsterRefreshS2C.OnMonsterRefreshS2CServerCallBackAsync;
                MonsterRefreshS2CRPC.OnMonsterRefreshS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("MonsterRefreshS2C", () => inner(model, errId, isDispatch));
                rpc.MonsterRefreshS2C.OnMonsterRefreshS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["MonsterRefreshS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.GameProgressChangeS2C != null && NeedsWrap("GameProgressChangeS2C", rpc.GameProgressChangeS2C.OnGameProgressChangeS2CServerCallBackAsync))
            {
                var inner = rpc.GameProgressChangeS2C.OnGameProgressChangeS2CServerCallBackAsync;
                GameProgressChangeS2CRPC.OnGameProgressChangeS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("GameProgressChangeS2C", () => inner(model, errId, isDispatch));
                rpc.GameProgressChangeS2C.OnGameProgressChangeS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["GameProgressChangeS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.DelayProgressMapEventS2C != null && NeedsWrap("DelayProgressMapEventS2C", rpc.DelayProgressMapEventS2C.OnDelayProgressMapEventS2CServerCallBackAsync))
            {
                var inner = rpc.DelayProgressMapEventS2C.OnDelayProgressMapEventS2CServerCallBackAsync;
                DelayProgressMapEventS2CRPC.OnDelayProgressMapEventS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("DelayProgressMapEventS2C", () => inner(model, errId, isDispatch));
                rpc.DelayProgressMapEventS2C.OnDelayProgressMapEventS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["DelayProgressMapEventS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.RoomNotifyS2C != null && NeedsWrap("RoomNotifyS2C", rpc.RoomNotifyS2C.OnRoomNotifyS2CServerCallBackAsync))
            {
                var inner = rpc.RoomNotifyS2C.OnRoomNotifyS2CServerCallBackAsync;
                RoomNotifyS2CRPC.OnRoomNotifyS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    PrepareFightUiAsync(inner, model, errId, isDispatch);
                rpc.RoomNotifyS2C.OnRoomNotifyS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["RoomNotifyS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.BattleS2C != null && NeedsWrap("BattleS2C", rpc.BattleS2C.OnBattleS2CServerCallBackAsync))
            {
                var inner = rpc.BattleS2C.OnBattleS2CServerCallBackAsync;
                BattleS2CRPC.OnBattleS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("BattleS2C", () => inner(model, errId, isDispatch));
                rpc.BattleS2C.OnBattleS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["BattleS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.MoveS2C != null && NeedsWrap("MoveS2C", rpc.MoveS2C.OnMoveS2CServerCallBackAsync))
            {
                var inner = rpc.MoveS2C.OnMoveS2CServerCallBackAsync;
                MoveS2CRPC.OnMoveS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("MoveS2C", () => inner(model, errId, isDispatch));
                rpc.MoveS2C.OnMoveS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["MoveS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.ActionStartNotifyS2C != null && NeedsWrap("ActionStartNotifyS2C", rpc.ActionStartNotifyS2C.OnActionStartNotifyS2CServerCallBackAsync))
            {
                var inner = rpc.ActionStartNotifyS2C.OnActionStartNotifyS2CServerCallBackAsync;
                ActionStartNotifyS2CRPC.OnActionStartNotifyS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("ActionStartNotifyS2C", () => inner(model, errId, isDispatch));
                rpc.ActionStartNotifyS2C.OnActionStartNotifyS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["ActionStartNotifyS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.RoundStartS2C != null && NeedsWrap("RoundStartS2C", rpc.RoundStartS2C.OnRoundStartS2CServerCallBackAsync))
            {
                var inner = rpc.RoundStartS2C.OnRoundStartS2CServerCallBackAsync;
                RoundStartS2CRPC.OnRoundStartS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("RoundStartS2C", () => inner(model, errId, isDispatch));
                rpc.RoundStartS2C.OnRoundStartS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["RoundStartS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.GameRoundChangeS2C != null && NeedsWrap("GameRoundChangeS2C", rpc.GameRoundChangeS2C.OnGameRoundChangeS2CServerCallBackAsync))
            {
                var inner = rpc.GameRoundChangeS2C.OnGameRoundChangeS2CServerCallBackAsync;
                GameRoundChangeS2CRPC.OnGameRoundChangeS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("GameRoundChangeS2C", () => inner(model, errId, isDispatch));
                rpc.GameRoundChangeS2C.OnGameRoundChangeS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["GameRoundChangeS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.HeroSkillMoveEffectS2C != null && NeedsWrap("HeroSkillMoveEffectS2C", rpc.HeroSkillMoveEffectS2C.OnHeroSkillMoveEffectS2CServerCallBackAsync))
            {
                var inner = rpc.HeroSkillMoveEffectS2C.OnHeroSkillMoveEffectS2CServerCallBackAsync;
                HeroSkillMoveEffectS2CRPC.OnHeroSkillMoveEffectS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("HeroSkillMoveEffectS2C", () => inner(model, errId, isDispatch));
                rpc.HeroSkillMoveEffectS2C.OnHeroSkillMoveEffectS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["HeroSkillMoveEffectS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.ClueNotifyS2C != null && NeedsWrap("ClueNotifyS2C", rpc.ClueNotifyS2C.OnClueNotifyS2CServerCallBackAsync))
            {
                var inner = rpc.ClueNotifyS2C.OnClueNotifyS2CServerCallBackAsync;
                ClueNotifyS2CRPC.OnClueNotifyS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("ClueNotifyS2C", () => inner(model, errId, isDispatch));
                rpc.ClueNotifyS2C.OnClueNotifyS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["ClueNotifyS2C"] = wrapped;
                wrappedCount++;
            }

            if (rpc.MapMissionNotifyS2C != null && NeedsWrap("MapMissionNotifyS2C", rpc.MapMissionNotifyS2C.OnMapMissionNotifyS2CServerCallBackAsync))
            {
                var inner = rpc.MapMissionNotifyS2C.OnMapMissionNotifyS2CServerCallBackAsync;
                MapMissionNotifyS2CRPC.OnMapMissionNotifyS2CServerDelegate wrapped = (model, errId, isDispatch) =>
                    SafeInvokeRpcAsync("MapMissionNotifyS2C", () => inner(model, errId, isDispatch));
                rpc.MapMissionNotifyS2C.OnMapMissionNotifyS2CServerCallBackAsync = wrapped;
                _wrappedRpcCallbacks["MapMissionNotifyS2C"] = wrapped;
                wrappedCount++;
            }

            if (wrappedCount > 0 && !_rpcPumpShieldLogged)
            {
                _rpcPumpShieldLogged = true;
                Log.Info($"已挂载客户端 RPC 串行消息泵异常护盾 ({wrappedCount} 路回调)");
            }
        }
        catch
        {
            // 启动初期单例未就绪时忽略
        }
    }

    private async UniTask FinishAcademyElectionAsync(
        S4ElectionResultS2CRPC.OnS4ElectionResultS2CServerDelegate inner,
        S4ElectionResultS2C model, int errId, bool isDispatch)
    {
        var room = SimpleSingletonProvider<GameLogicManager>.hasInstance
            ? SimpleSingletonProvider<GameLogicManager>.inst.room?.curRoomInfo : null;
        var window = errId == 0 && room?.MapId == 82012 && room.Difficulty == 4 &&
                     SimpleSingletonProvider<UIManager>.hasInstance
            ? SimpleSingletonProvider<UIManager>.inst.Election : null;
        try
        {
            // The client awaits the cut-in, winner animation and reading time.
            await inner(model, errId, isDispatch);
        }
        finally
        {
            // TryHide refuses result mode. HideImmediately runs OnHide and restores
            // input before the next RPC. Leave the manually opened rules view alone.
            if (window != null && !window.isDisposed && window.isShowing &&
                window.contentPane is UIElectionWindow view && view.btn_Close?.visible == false)
            {
                window.HideImmediately();
                Log.Info("魔法学院开票演出结束，已关闭结果窗口");
            }
        }
    }

    // BattleShow enables its panels before FightWindow normally loads the package.
    // The panels' legacy Assets/ path cannot be used in a player build.
    private async UniTask PrepareFightUiAsync(RoomNotifyS2CRPC.OnRoomNotifyS2CServerDelegate inner,
        RoomNotifyS2C model, int errId, bool isDispatch)
    {
        if (errId == 0 && model?.Room?.State == party.model.Room.Types.State.Ready1)
        {
            try
            {
                if (UIPackage.GetByName("Fight") == null)
                {
                    var package = await UIPackage.AddPackageAsync("Fight", string.Empty)
                        .Timeout(TimeSpan.FromSeconds(4), DelayType.Realtime);
                    if (package == null) Log.Warn("Fight 界面包未注册，保留客户端默认加载流程");
                    else Log.Info("Fight 界面包和图集预加载完成");
                }
            }
            catch (Exception ex)
            {
                Log.Warn("Fight 界面预加载失败，继续加载地图 " + ex.Message);
            }
        }
        await inner(model, errId, isDispatch);
    }

    private async UniTask SafeInvokeRpcAsync(string rpcName, Func<UniTask> invoker)
    {
        try
        {
            await invoker();
        }
        catch (Exception ex)
        {
            Log.Warn($"[RPC护盾] {rpcName} 回调执行异常（已拦截以防止消息泵卡死）: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        }
    }

    private async UniTask SafeInvokeUpdateHeroAttrAsync(
        UpdateHeroAttrS2CRPC.OnUpdateHeroAttrS2CServerDelegate inner,
        UpdateHeroAttrS2C model,
        int errId,
        bool isDispatch)
    {
        // 只读诊断：若存在即将阵亡且 Animator/Controller/Clips 异常的角色，提前记录日志（不篡改 animator 引用，避免 Die()->Move->ApplyAnimatorSpeed 空引用）
        if (errId == 0 && model?.EffectDatas != null && SimpleSingletonProvider<GameLogicManager>.hasInstance)
        {
            try
            {
                var battle = SimpleSingletonProvider<GameLogicManager>.inst?.battle;
                if (battle != null)
                {
                    foreach (var eff in model.EffectDatas)
                    {
                        if (eff?.Hp == null) continue;
                        if (eff.Hp.CurrHp > 0 && eff.Hp.RealHp > 0) continue;

                        long pid = eff.Hp.PlayerId != 0 ? eff.Hp.PlayerId : eff.PlayerId;
                        var pData = battle.GetPlayerDataById(pid);
                        var charAnim = pData?.CharacterInst?.characterAnimator;
                        if (charAnim == null) continue;

                        var animField = charAnim.GetType().GetField("animator", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        object animObj = animField?.GetValue(charAnim);
                        if (!TryValidateAnimatorForDeath(animObj, out string reason))
                        {
                            int heroId = pData?.player?.Hero?.HeroId ?? 0;
                            Log.Warn($"[RPC护盾] 检测到阵亡角色 Animator 异常诊断 (PlayerId={pid}, HeroId={heroId}, 原因={reason})");
                        }
                    }
                }
            }
            catch { }
        }

        try
        {
            await inner(model, errId, isDispatch);
        }
        catch (Exception ex)
        {
            Log.Warn($"[RPC护盾] UpdateHeroAttrS2C 回调执行异常（已拦截以防消息泵卡死）: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            if (errId == 0 && model?.EffectDatas != null
                && (model.Cause == null || model.Cause.S == CauseOrigin.Types.source.Battle || model.Cause.S == CauseOrigin.Types.source.Unknown))
            {
                await TryFallbackSyncRemainingAttrsAsync(model, errId);
            }
        }
    }

    private static bool TryValidateAnimatorForDeath(object animObj, out string reason)
    {
        if (animObj == null || (animObj is UnityEngine.Object uo && uo == null))
        {
            reason = "animator为空";
            return false;
        }

        try
        {
            var animType = animObj.GetType();
            var ctrlProp = animType.GetProperty("runtimeAnimatorController", BindingFlags.Instance | BindingFlags.Public);
            object ctrlObj = ctrlProp?.GetValue(animObj);
            if (ctrlObj == null || (ctrlObj is UnityEngine.Object uCtrl && uCtrl == null))
            {
                reason = "runtimeAnimatorController为空";
                return false;
            }

            var clipsProp = ctrlObj.GetType().GetProperty("animationClips", BindingFlags.Instance | BindingFlags.Public);
            if (clipsProp?.GetValue(ctrlObj) is not Array clips)
            {
                reason = "animationClips为空";
                return false;
            }

            for (int i = 0; i < clips.Length; i++)
            {
                object clip = clips.GetValue(i);
                if (clip == null || (clip is UnityEngine.Object uClip && uClip == null))
                {
                    reason = $"animationClips[{i}]为空";
                    return false;
                }
            }

            reason = "";
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name + ":" + ex.Message;
            return false;
        }
    }

    private async UniTask TryFallbackSyncRemainingAttrsAsync(UpdateHeroAttrS2C model, int errId)
    {
        if (errId != 0 || model?.EffectDatas == null || model.EffectDatas.Count == 0) return;
        if (!SimpleSingletonProvider<GameLogicManager>.hasInstance) return;

        var glm = SimpleSingletonProvider<GameLogicManager>.inst;
        var battle = glm?.battle;
        if (battle == null) return;

        // 定位触发死亡归零的项索引（优先最后一个 Hp 归零项），避免重复应用它之前的已成功项
        int deadIdx = -1;
        long deadPid = 0;
        for (int i = 0; i < model.EffectDatas.Count; i++)
        {
            var eff = model.EffectDatas[i];
            if (eff?.Hp != null && (eff.Hp.CurrHp <= 0 || eff.Hp.RealHp <= 0))
            {
                deadIdx = i;
                deadPid = eff.Hp.PlayerId != 0 ? eff.Hp.PlayerId : eff.PlayerId;
            }
        }
        if (deadIdx < 0) return;

        try
        {
            if (deadPid != 0 && battle.signal?.deadDeal != null)
            {
                battle.signal.deadDeal.Dispatch(deadPid);
            }
        }
        catch (Exception sigEx)
        {
            Log.Warn($"[RPC护盾] 补发 deadDeal 信号失败 (PlayerId={deadPid}): {sigEx.Message}");
        }

        bool isFight = model.Cause?.S == CauseOrigin.Types.source.Battle;
        for (int i = deadIdx + 1; i < model.EffectDatas.Count; i++)
        {
            var attr = model.EffectDatas[i];
            if (attr == null) continue;
            if (attr.Hp != null && (attr.Hp.CurrHp <= 0 || attr.Hp.RealHp <= 0)) continue;

            var pData = battle.GetPlayerDataById(attr.PlayerId);
            if (pData == null) continue;

            try
            {
                await battle.UpdateBaseAttr(pData, attr, isFight: isFight);
            }
            catch (Exception subEx)
            {
                Log.Warn($"[RPC护盾] 补同步后续属性项[{i}]失败 (PlayerId={attr.PlayerId}): {subEx.Message}");
            }
        }
    }
}




