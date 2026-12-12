using System;
using System.Collections;
using System.Reflection;
using UnityEngine;

namespace OfflineMod;

// The launcher's UGUI assembly is supplied by the installed client, not shipped with Lite.
internal static class LoginNotice
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static Type _windowType;
    private static Component _window;
    private static object _body;
    private static bool _initialized;

    private static object Field(object obj, string name) =>
        obj.GetType().GetField(name, Members)?.GetValue(obj);

    private static bool SetText(object label, string text)
    {
        if (label == null) return false;
        var property = label.GetType().GetProperty("text", Members);
        if (property?.CanWrite != true) return false;
        if (!Equals(property.GetValue(label), text)) property.SetValue(label, text);
        return true;
    }

    internal static bool Refresh()
    {
        if (_windowType == null)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                _windowType = assembly.GetType("UGUINoticeWindow", false);
                if (_windowType != null) break;
            }
        }
        Component current = null;
        if (_windowType != null)
            current = UnityEngine.Object.FindObjectOfType(_windowType) as Component;
        if (current == null && _windowType == null)
        {
            foreach (var candidate in UnityEngine.Object.FindObjectsOfType(typeof(MonoBehaviour)))
            {
                if (candidate == null || candidate.GetType().Name != "UGUINoticeWindow") continue;
                current = (Component)candidate;
                _windowType = candidate.GetType();
                break;
            }
        }
        if (current == null || !current.gameObject.activeInHierarchy)
        {
            _window = null;
            _body = null;
            _initialized = false;
            return false;
        }
        if (current != _window)
        {
            _window = current;
            _body = null;
            _initialized = false;
        }
        SetText(Field(current, "txt_NoticeTitle"), ProjectNotice.Title);
        // Reuse the client's native text control and hyperlink handler, including on reopen.
        var items = Field(current, "_contentItems") as IList;
        if (_body is UnityEngine.Object old && old == null) _body = null;
        if (items != null && items.Count == 0 && _initialized) _body = null;
        if (_body == null)
        {
            if (items != null && items.Count > 0)
            {
                var first = items[0];
                if (first?.GetType().GetProperty("text", Members) != null) _body = first;
            }
            if (_body == null)
                _body = current.GetType().GetMethod("AddTextContent", Members, null, Type.EmptyTypes, null)?.Invoke(current, null);
        }
        if (_body != null)
        {
            bool links = _body.GetType().Name == "HyperlinkText";
            SetText(_body, links ? ProjectNotice.RichBody : ProjectNotice.PlainBody);
            _initialized = true;
        }
        return true;
    }
}
