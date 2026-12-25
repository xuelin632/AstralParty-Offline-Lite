using System;
using System.Reflection;
using FairyGUI;
using Tools;
using UI;
using UnityEngine;

namespace OfflineMod;

public sealed partial class OfflineController
{
    private const double HudOverlayDurationSeconds = 5.0;
    private const double HudOverlayFadeSeconds = 0.8;
    private const float HudOverlayAlpha = 0.42f;
    private const int HudLeadSize = 15;
    private const int HudTailSize = 9;

    private static readonly FieldInfo CachedExpressionWindowField =
        typeof(UIManager).GetField("_cachedExpressionWindow", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo ExpressionButtonField =
        typeof(ExpressionWindow).GetField("_btn_OpenExpr", BindingFlags.Instance | BindingFlags.NonPublic);

    private bool _hudOverlayShown;
    private GComponent _hudOverlayRoot;
    private GTextField _hudOverlayLead;
    private GTextField _hudOverlayTail;
    private DateTime _hudOverlayStartUtc;
    private DateTime _hudOverlayNextPollUtc;

    private void ResetBattleHudOverlay()
    {
        DisposeBattleHudOverlay();
        _hudOverlayShown = false;
        _hudOverlayStartUtc = default;
        _hudOverlayNextPollUtc = default;
    }

    private void DisposeBattleHudOverlay()
    {
        try
        {
            if (_hudOverlayRoot != null && !_hudOverlayRoot.isDisposed)
            {
                _hudOverlayRoot.RemoveFromParent();
                _hudOverlayRoot.Dispose();
            }
        }
        catch { }

        _hudOverlayRoot = null;
        _hudOverlayLead = null;
        _hudOverlayTail = null;
    }

    private static bool IsInBattleHud(out BattleInfoPanel battlePanel)
    {
        battlePanel = null;
        if (!SimpleSingletonProvider<UIManager>.hasInstance) return false;
        var uiMgr = SimpleSingletonProvider<UIManager>.inst;
        if (uiMgr == null) return false;

        if (uiMgr.backgroundPanel is BattleInfoPanel bgBattle) battlePanel = bgBattle;
        else if (uiMgr.currentPanel is BattleInfoPanel curBattle) battlePanel = curBattle;

        if (battlePanel != null) return true;
        return uiMgr.currentPanel is HandCardPanel;
    }

    private void UpdateBattleHudOverlay()
    {
        DateTime nowUtc = DateTime.UtcNow;

        if (_hudOverlayRoot != null)
        {
            if (_hudOverlayRoot.isDisposed || !IsInBattleHud(out _))
            {
                ResetBattleHudOverlay();
                return;
            }

            double elapsed = (nowUtc - _hudOverlayStartUtc).TotalSeconds;
            if (elapsed >= HudOverlayDurationSeconds)
            {
                DisposeBattleHudOverlay();
                return;
            }

            double fadeStart = HudOverlayDurationSeconds - HudOverlayFadeSeconds;
            if (elapsed > fadeStart)
            {
                float t = Mathf.Clamp01((float)((elapsed - fadeStart) / HudOverlayFadeSeconds));
                _hudOverlayRoot.alpha = HudOverlayAlpha * (1f - t);
            }
            else
            {
                _hudOverlayRoot.alpha = HudOverlayAlpha;
            }

            if (TryFindHudAnchor(out var exprWin, out var anchorBtn))
            {
                PositionBattleHudOverlay(exprWin, anchorBtn);
            }
            return;
        }

        if (nowUtc < _hudOverlayNextPollUtc) return;
        _hudOverlayNextPollUtc = nowUtc.AddMilliseconds(250);

        if (!IsInBattleHud(out var battlePanel))
        {
            _hudOverlayShown = false;
            return;
        }

        if (_hudOverlayShown) return;
        if (GRoot.inst == null) return;
        if (!TryFindHudAnchor(out var window, out var btn)) return;

        ShowBattleHudOverlay(battlePanel, window, btn, nowUtc);
    }

    private static bool TryFindHudAnchor(out ExpressionWindow exprWindow, out GObject anchorButton)
    {
        exprWindow = null;
        anchorButton = null;

        if (CachedExpressionWindowField != null && SimpleSingletonProvider<UIManager>.hasInstance)
        {
            exprWindow = CachedExpressionWindowField.GetValue(SimpleSingletonProvider<UIManager>.inst) as ExpressionWindow;
            if (exprWindow != null && exprWindow.isShowing && !exprWindow.isDisposed)
            {
                GObject candidate = ExtractHudAnchor(exprWindow);
                if (IsVisibleOnStage(candidate))
                {
                    anchorButton = candidate;
                    return true;
                }
            }
        }

        if (GRoot.inst == null) return false;
        int count = GRoot.inst.numChildren;
        for (int i = count - 1; i >= 0; i--)
        {
            GObject child = GRoot.inst.GetChildAt(i);
            if (child == null || child.isDisposed || !child.visible) continue;

            if (child is ExpressionWindow ew && ew.isShowing)
            {
                GObject candidate = ExtractHudAnchor(ew);
                if (IsVisibleOnStage(candidate))
                {
                    exprWindow = ew;
                    anchorButton = candidate;
                    return true;
                }
            }

            if (child is GComponent comp)
            {
                GObject found = FindChildByName(comp, "btn_OpenExpr", 4);
                if (IsVisibleOnStage(found))
                {
                    anchorButton = found;
                    return true;
                }
            }
        }

        return false;
    }

    private static GObject ExtractHudAnchor(ExpressionWindow exprWindow)
    {
        if (ExpressionButtonField != null)
        {
            if (ExpressionButtonField.GetValue(exprWindow) is GButton directBtn && IsVisibleOnStage(directBtn))
                return directBtn;
        }

        if (exprWindow.contentPane is UIExpressionWindow uiExpr)
        {
            if (uiExpr.com_Interact_PC != null && uiExpr.com_Interact_PC.visible && uiExpr.com_Interact_PC.onStage &&
                IsVisibleOnStage(uiExpr.com_Interact_PC.btn_OpenExpr))
                return uiExpr.com_Interact_PC.btn_OpenExpr;

            if (uiExpr.com_Interact_Mobile != null && uiExpr.com_Interact_Mobile.visible && uiExpr.com_Interact_Mobile.onStage &&
                IsVisibleOnStage(uiExpr.com_Interact_Mobile.btn_OpenExpr))
                return uiExpr.com_Interact_Mobile.btn_OpenExpr;
        }

        return exprWindow.contentPane != null ? FindChildByName(exprWindow.contentPane, "btn_OpenExpr", 3) : null;
    }

    private static GObject FindChildByName(GComponent parent, string targetName, int maxDepth)
    {
        if (parent == null || parent.isDisposed || !parent.visible || maxDepth <= 0) return null;
        int n = parent.numChildren;
        for (int i = 0; i < n; i++)
        {
            GObject c = parent.GetChildAt(i);
            if (c == null || c.isDisposed || !c.visible) continue;
            if (string.Equals(c.name, targetName, StringComparison.Ordinal)) return c;
            if (maxDepth > 1 && c is GComponent sub)
            {
                GObject hit = FindChildByName(sub, targetName, maxDepth - 1);
                if (hit != null) return hit;
            }
        }
        return null;
    }

    private static bool IsVisibleOnStage(GObject obj) =>
        obj != null && !obj.isDisposed && obj.visible && obj.onStage && obj.width > 1f && obj.height > 1f;

    private void ShowBattleHudOverlay(BattleInfoPanel battlePanel, ExpressionWindow exprWindow, GObject anchorButton, DateTime nowUtc)
    {
        DisposeBattleHudOverlay();

        string fontName = ResolveBattleFont(battlePanel);

        var root = new GComponent
        {
            name = "BattleHudOverlay",
            touchable = false,
            alpha = HudOverlayAlpha
        };

        var lead = CreateHudOverlayText("X", HudLeadSize, fontName);
        var tail = CreateHudOverlayText("uelin632", HudTailSize, fontName);

        root.AddChild(lead);
        root.AddChild(tail);
        GRoot.inst.AddChild(root);

        _hudOverlayShown = true;
        _hudOverlayRoot = root;
        _hudOverlayLead = lead;
        _hudOverlayTail = tail;
        _hudOverlayStartUtc = nowUtc;

        PositionBattleHudOverlay(exprWindow, anchorButton);
    }

    private static GTextField CreateHudOverlayText(string content, int fontSize, string fontName)
    {
        var label = new GTextField
        {
            touchable = false,
            autoSize = AutoSizeType.Both,
            singleLine = true,
            UBBEnabled = false
        };

        var fmt = label.textFormat;
        if (!string.IsNullOrEmpty(fontName)) fmt.font = fontName;
        fmt.size = fontSize;
        fmt.color = new Color(0.96f, 0.97f, 1f, 1f);
        fmt.bold = false;
        fmt.outline = 1f;
        fmt.outlineColor = new Color(0.06f, 0.08f, 0.12f, 0.65f);
        label.textFormat = fmt;

        label.stroke = 1f;
        label.strokeColor = new Color(0.06f, 0.08f, 0.12f, 0.65f);
        label.text = content;
        return label;
    }

    private static string ResolveBattleFont(BattleInfoPanel battlePanel)
    {
        try
        {
            var ui = battlePanel?.UIObject;
            if (ui != null)
            {
                string f = ui.txt_ATK?.textFormat?.font;
                if (!string.IsNullOrEmpty(f)) return f;
                f = ui.txt_BuffTitle?.textFormat?.font;
                if (!string.IsNullOrEmpty(f)) return f;
                f = ui.txt_DicePoint?.textFormat?.font;
                if (!string.IsNullOrEmpty(f)) return f;
            }
        }
        catch { }

        return UIConfig.defaultFont;
    }

    private void PositionBattleHudOverlay(ExpressionWindow exprWindow, GObject anchorButton)
    {
        if (_hudOverlayRoot == null || _hudOverlayLead == null || _hudOverlayTail == null || GRoot.inst == null) return;

        float leadW = _hudOverlayLead.textWidth > 0f ? _hudOverlayLead.textWidth : _hudOverlayLead.width;
        float leadH = _hudOverlayLead.textHeight > 0f ? _hudOverlayLead.textHeight : _hudOverlayLead.height;
        float tailW = _hudOverlayTail.textWidth > 0f ? _hudOverlayTail.textWidth : _hudOverlayTail.width;
        float tailH = _hudOverlayTail.textHeight > 0f ? _hudOverlayTail.textHeight : _hudOverlayTail.height;

        _hudOverlayLead.SetXY(0f, 0f);
        _hudOverlayTail.SetXY(Mathf.Max(0f, leadW - 1f), Mathf.Max(0f, leadH - tailH - 1.5f));

        float totalW = Mathf.Max(1f, leadW + tailW - 1f);
        float totalH = Mathf.Max(leadH, tailH);
        _hudOverlayRoot.SetSize(totalW, totalH);

        Vector2 topLeft = GRoot.inst.GlobalToLocal(anchorButton.LocalToGlobal(Vector2.zero));
        Vector2 bottomRight = GRoot.inst.GlobalToLocal(anchorButton.LocalToGlobal(new Vector2(anchorButton.width, anchorButton.height)));

        float centerX = (topLeft.x + bottomRight.x) * 0.5f;
        float x = Mathf.Clamp(centerX - totalW * 0.5f, 4f, Mathf.Max(4f, GRoot.inst.width - totalW - 4f));

        float y = topLeft.y >= totalH + 2f
            ? (topLeft.y - totalH) * 0.5f
            : Mathf.Max(1f, topLeft.y - totalH);

        _hudOverlayRoot.SetXY(x, y);
        int baseOrder = exprWindow != null ? exprWindow.sortingOrder : 100;
        _hudOverlayRoot.sortingOrder = Math.Max(baseOrder + 1, 100);
    }
}
