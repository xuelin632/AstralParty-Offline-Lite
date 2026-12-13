using System;
using Tools;
using Core;
using Core.Net;
using Cysharp.Threading.Tasks;
using GameLogic;
using party.protocol;
using UI;

namespace OfflineMod;

public sealed partial class OfflineController
{
    private static readonly bool LanEnabled = Environment.GetEnvironmentVariable("AP_LAN_GAME") == "1";

    private static void LanMessage(string message)
    {
        var ui = SimpleSingletonProvider<UIManager>.inst;
        if (!ui.existMessageBox || !ui.messageBox.isShowing)
            ui.messageBox.ShowOKCancelWithTitle(message, "局域网联机", "确定", "关闭", false, () => { }, () => { }).Forget();
    }

    private static async UniTask JoinLocalRoom(party.model.Room snapshot, int error)
    {
        if (error != 0 || snapshot == null)
        {
            LanMessage("未能加入房间。请检查密码、空位和网络，刷新列表后再试。");
            return;
        }
        var room = SimpleSingletonProvider<GameLogicManager>.inst.room;
        if (room.IsInRoom && room.curRoomInfo.Id == snapshot.Id)
        {
            room.roomController.UpdateRoomByJoin(snapshot);
            room.signal.roomPlayerChange.Dispatch();
            return;
        }
        room.roomController.CreateRoom(snapshot);
        await SimpleSingletonProvider<UIManager>.inst.OpenPanel(UIPanelType.RoomWait);
    }

    private static UniTask LeaveLocalRoom(ExitRoomS2C model, int error, bool dispatch)
    {
        var game = SimpleSingletonProvider<GameLogicManager>.inst;
        var room = game.room;
        if (error == 0 && model != null && room.IsInRoom && room.curRoomInfo.Id == model.RoomId)
        {
            room.roomController.UpdateRoomByExit(model.MasterId, model.PlayerId, model.Dissolve);
            if (model.Dissolve || game.account.IsSelf(model.PlayerId)) room.ClearRoomInfo();
            if (model.GameFinish) room.ExitRunningRoom(null);
        }
        return UniTask.CompletedTask;
    }
}
